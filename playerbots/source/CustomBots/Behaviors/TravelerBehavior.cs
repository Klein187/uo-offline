// =========================================================================
// TravelerBehavior.cs — Bots that traverse Britannia using a waypoint graph.
//
// Architecture:
//   - Bot has a final destination (a node name from the WaypointGraph)
//   - On spawn (or after arrival), bot finds the nearest waypoint to its
//     current location, then runs Dijkstra in the graph to get a path
//     of waypoint names from there to the destination
//   - Bot walks each leg with PathFollower. Each leg is ≤38 tiles so A*
//     succeeds.
//   - On reaching the next waypoint, advances to the leg after it.
//   - Stuck recovery: if a leg fails repeatedly, recompute from current
//     location. If recompute also fails, pick a new destination.
//
// Step timer: same pattern as Adventurer — fires every WalkFootDelay,
// calls PathFollower.Follow() once per fire.
// =========================================================================

using System;
using System.Collections.Generic;
using Server;
using Server.Mobiles;
using MoveDelays = Server.Movement.Movement;

namespace Server.CustomBots
{
    public enum ArrivalStyle
    {
        Linger,
        Wait,
        Wander,
    }

    public class TravelerBehavior : PlayerBotBehavior
    {
        public override string SerializableName => "Traveler";

        // This Traveler is not the bot's behaviour — it is being driven as a
        // sub-behaviour by one that is (PKBehavior._patrol). It may steer the
        // feet and nothing else.
        //
        // Every "bot.Behavior = ..." below assumes this object IS the bot's
        // brain and that swapping it merely detaches this instance. Driven as
        // a subordinate, those lines instead throw away the OWNER's brain. A
        // red prowling the roads would be attacked and become a defender, or
        // reach a destination and become a Visitor, or step into a dungeon
        // and become a crawler — and in every case stop being a PK, keeping
        // its murder counts. That is where repaired reds kept going, and it
        // is why the same names came back to the lifecycle repair over and
        // over. The owner handles all of it; a subordinate just walks.
        public bool Subordinate { get; set; }

        // ---- Diagnostics ----
        // When true, log state transitions to the server console so you can
        // watch bots' navigation decisions live via tail -f modernuo.log.
        // Toggle with [SetBotVerbose true/false  (see TravelerVerboseCommand).
        public static bool Verbose = true;

        private static void Log(PlayerBot bot, string msg)
        {
            if (!Verbose) return;
            Console.WriteLine($"[Bot {bot.Name}] {msg}");
        }

        // ---- Tunables ----
        public int SightRange { get; set; } = 8;
        public double RetreatHpFraction { get; set; } = 0.30;
        public int LegArrivalRange { get; set; } = 3;

        // Final-leg arrival is more forgiving than mid-route legs. The
        // destination tile may sit inside a building (Stratics-scraped
        // destinations often do); a bot routing from the street can't
        // reach the inner tile and would grind the outer wall until
        // v66's give-up abandoned the trip. 8 tiles is "on the building's
        // doorstep" — close enough that the visit behavior (Shopper /
        // BankSitter) can take over and drift inside cosmetically.
        public int FinalLegArrivalRange { get; set; } = 8;

        // If a bot is farther than this from the nearest graph node when
        // planning, we consider them "lost" and teleport-rescue them onto
        // the graph. Larger than PathFollower's 38-tile A* range, with
        // buffer for terrain irregularities.
        // The A* search window, minus a little slack for the fact that the
        // bot keeps moving while this is being decided. NOT a free choice:
        // BitmapAStarAlgorithm.CheckCondition refuses to even attempt a
        // path beyond WaypointGraph.MaxLegDistance tiles, so a bot further
        // out than this cannot be routed at all.
        //
        // This was 50, under a comment that already said the limit was 38.
        // A bot sitting 39-50 tiles from the nearest node therefore fell in
        // the gap: too close to be rescued, too far for A* to answer. Every
        // one of those got the blind fallback in PathFollower.Follow, which
        // steps straight at the goal when it has no path — into whatever
        // wall is in the way, then the stuck ladder repicks, it turns
        // around, comes back, and repeats. That is the bouncing.
        public int MaxApproachDistance { get; set; } = WaypointGraph.MaxLegDistance - 2;

        // ---- State ----
        public string DestinationName { get; set; }

        // A Recall/Gate DelayCall sequence is in flight — the bot is about
        // to teleport and attach a fresh Traveler. Group formation must
        // not build a convoy around a leader that's mid-teleport.
        public bool MagicTravelPending => _magicTravelPending;

        // Read-only view of the current leg waypoint (the waypoint the
        // bot is currently walking toward). Returns null if the bot has
        // arrived or hasn't planned a path yet. Used by [BotInfo for
        // diagnostics.
        public string CurrentLegWaypoint
        {
            get
            {
                if (_plannedPath == null) return null;
                if (_legIndex < 0 || _legIndex >= _plannedPath.Count) return null;
                return _plannedPath[_legIndex];
            }
        }

        // How many legs into the planned path the bot currently is.
        // 1-based for human readability. Returns "n/m" via the formatter,
        // not raw indices.
        public string LegProgress
        {
            get
            {
                if (_plannedPath == null || _plannedPath.Count == 0) return "—";
                return $"{_legIndex + 1}/{_plannedPath.Count}";
            }
        }
        public ArrivalStyle Arrival { get; set; } = ArrivalStyle.Linger;

        public override string GetStatusLine(PlayerBot bot)
        {
            if (string.IsNullOrEmpty(DestinationName))
            {
                return "picking a destination";
            }

            var verb = bot.HaulPending ? "hauling goods → " : "→ ";
            var leg = CurrentLegWaypoint;
            if (_hasArrived && !_isDrifting && !_dungeonEntryWalking)
                return $"at {DestinationName}";
            return leg == null
                ? $"{verb}{DestinationName} · arriving"
                : $"{verb}{DestinationName} · leg {LegProgress} via {leg}";
        }

        // Planned path through the graph (sequence of node names). Index
        // _legIndex is the current leg target.
        private List<string> _plannedPath = new();
        private int _legIndex = 0;
        private Point3D _planOrigin;
        private int _planMoveSequence;
        private bool _recheckedDeparture;

        // Read-only exposure for the live map view (LiveMapSnapshot draws a
        // selected bot's planned route). Names are resolved to coordinates
        // via WaypointRegistry at snapshot time.
        public IReadOnlyList<string> PlannedPath => _plannedPath;
        public int LegIndex => _legIndex;

        // Per-bot offset applied ONLY to the final leg's target. Avoids
        // stacking when multiple bots arrive at the same waypoint — each
        // aims for a slightly different spot within a small radius.
        // Rolled fresh each time a new path is planned. Used only when
        // routing to a bare waypoint (no Destination object).
        private int _finalOffsetX;
        private int _finalOffsetY;

        // When DestinationName resolves to a real BotDestination, this
        // holds the actual final coord (the destination's Location). The
        // final leg of the path retargets to this coord instead of the
        // last waypoint's tile. Null means "use the waypoint coord with
        // the per-bot offset above" (legacy / fallback path).
        private Point3D? _finalCoord;

        // Where the feet are actually headed this beat, for the fleet-wide
        // nav watchdog (BotNavWatch). The PathFollower's own goal is the
        // truest answer there is — it is the tile the next step aims at,
        // whether that is a leg waypoint, the post-arrival drift, or a
        // dungeon entrance pad. Null once arrived, or while a Recall/gate
        // sequence owns the bot, because standing still is correct then.
        public override Point3D? NavGoal(PlayerBot bot)
        {
            if (_hasArrived || _magicTravelPending || _moongateTripPending ||
                _follower == null)
            {
                return null;
            }
            return _follower.GetGoalLocation();
        }

        // The leg walker: the engine PathFollower, or a ZoneFollower when
        // this bot walks the painted mesh and the leg lies inside it.
        private ILegFollower _follower;
        private List<string> _walkingPlan;
        private int _walkingIndex = -1;
        private Point3D? _lastWalkTile;

        // Per-bot override for zone walking. Null follows the fleet mode
        // ([zonenav off|half|on). The test rig sets true.
        public bool? UseZones { get; set; }

        // For [NavPath: the zone follower in use this leg, if any.
        public ZoneFollower ActiveZoneFollower => _follower as ZoneFollower;
        public override ILegFollower ActiveLegFollower => _follower;

        // A crawler that just climbed out stands on the drawn entrance. Do
        // not turn it straight back into a crawler.
        public DateTime DungeonZoneGraceUntil { get; set; } = DateTime.MinValue;
        private bool _running;
        // Last known mount state — combined with _running to decide if the
        // step timer needs to restart at a different rate.
        private bool _wasMounted;
        private bool _hasArrived;
        private DateTime _arrivedAt;

        // Post-arrival drift: after a bot reaches its final waypoint and
        // marks arrived, they continue walking toward the actual destination
        // coord for a short time. Lets a bot heading to "Etheral Goods"
        // actually step inside the shop after reaching "Etheral Goods Door"
        // waypoint. Drift is purely cosmetic — _hasArrived is already true,
        // so the lifecycle is happy. If drift fails (can't path, stuck,
        // times out) the bot just stops wherever they ended up.
        private bool _isDrifting;
        // Field-based final approach: when the destination has a
        // precomputed DistanceField and the bot is inside its coverage,
        // we ride the field's gradient straight to the destination tile
        // instead of drifting via PathFollower. Deterministic; never
        // gets stuck on the doorway. Falls back to drift when no field.
        private bool _isApproaching;
        private DateTime _driftStartedAt;
        private int _driftBestDist = int.MaxValue;
        private DateTime _driftLastProgress;
        // Drift gives up after 6 seconds total, or 3 seconds without
        // progress, or once within 2 tiles of the destination coord.
        // The zone walker drifts THROUGH a doorway link into a drawn area,
        // which is a real short route, not a nudge onto a tile. Give it time.
        private TimeSpan DriftMaxDuration =>
            _follower is ZoneFollower { OnMesh: true } ? TimeSpan.FromSeconds(20) : TimeSpan.FromSeconds(6);
        private TimeSpan DriftStuckTimeout => TimeSpan.FromSeconds(3);
        private const int DriftArriveRange = 2;

        // How far outside a painted work site a gatherer may clock in and
        // walk the rest of the way itself (GathererBehavior.TickWalkIn).
        // Beyond this it was never really routed to that site.
        private const int GatherWalkInRange = 45;

        // Stuck detection at the leg level.
        private Point3D _lastLoc;
        private DateTime _lastProgressAt;
        // Counts how many FULL escalation cycles have completed on the
        // current leg. One cycle = stuck → repath → nudge+repath → nudge
        // again (the existing 3-step escalation). After this many cycles
        // on the same leg with no real progress, the bot abandons the
        // destination entirely and picks a new one — the wall/obstacle
        // is genuinely blocking the route and bouncing further won't fix
        // it. Reset when the bot makes progress (legDist drops).
        private int _legCyclesSpent;
        private const int MaxLegCycles = 3;
        private int _legAttempts;
        // Best (smallest) distance to current leg target the bot has achieved.
        // Used as the "made progress" test instead of "any movement" — a bot
        // jiggling around a lightpost moves but doesn't get closer to goal.
        private int _bestDistToLeg = int.MaxValue;
        private static readonly TimeSpan StuckTimeout = TimeSpan.FromMilliseconds(1200);
        private const int MaxLegAttempts = 3;

        private DateTime _pauseUntil = DateTime.MinValue;

        // The way out of a building to the first leg's waypoint, when the
        // trip starts somewhere the waypoints can't be walked to directly.
        private List<Point3D> _exitTiles;
        private string _exitNode;

        private Timer _stepTimer;

        // Last position recorded at the bottom of StepOnce. If we tick
        // again and bot.Location == _lastStepLoc, the Follow() call made
        // no progress — likely a wall or another bot blocking. Used by
        // the fast-path wall-detect to nudge immediately instead of
        // waiting for the StuckTimeout.
        private Point3D _lastStepLoc;
        private int _stuckStepCount;

        private static readonly string[] AmbientChat = { "traveling", "small_talk" };
        private static readonly string[] CombatChat  = { "combat_actions" };
        private static readonly string[] GhostChat   = { "ghost" };

        // Chat categories used while the bot is AT a destination, lingering.
        // Picked by the destination's DestinationType so a bot at a bank
        // talks shop, a bot at a tavern banters, etc. Falls back to small
        // talk for anything unmapped. Reuses existing chat files — when we
        // add dedicated "tavern" / "shopping" files later these can be
        // pointed at richer content.
        private static string[] ArrivalChatFor(DestinationType type)
        {
            switch (type)
            {
                case DestinationType.Bank:
                    // "wts" dropped: a bot stopping at a bank is holding
                    // nothing to sell. Only a stocked hawker advertises
                    // now, and it does it from its pack (see BotShop).
                    return new[] { "bank_actions", "wtb", "small_talk" };
                case DestinationType.Tavern:
                case DestinationType.Inn:
                    return new[] { "small_talk", "lfg" };
                case DestinationType.VendorSmith:
                case DestinationType.VendorMage:
                case DestinationType.VendorTailor:
                case DestinationType.VendorCarpenter:
                case DestinationType.VendorBowyer:
                case DestinationType.VendorAlchemist:
                case DestinationType.VendorWeaponer:
                case DestinationType.VendorTavern:
                case DestinationType.VendorProvisioner:
                    return new[] { "wtb", "small_talk" };
                case DestinationType.Dungeon:
                    return new[] { "lfg", "combat_actions" };
                case DestinationType.Healer:
                case DestinationType.Graveyard:
                case DestinationType.Library:
                default:
                    return new[] { "small_talk" };
            }
        }

        // Resolved destination Type for the CURRENT destination. Set when a
        // path is planned (from the DestinationCatalog entry). Used to pick
        // arrival chatter. Defaults to CityCenter (-> small talk) for bare
        // waypoint routes with no catalog entry.
        private DestinationType _destType = DestinationType.CityCenter;

        // When lingering at a destination, occasionally turn to face a new
        // direction so the bot doesn't read as a frozen statue. Tracked so
        // we only turn every few seconds, not every tick.
        private DateTime _nextIdleTurn = DateTime.MinValue;

        // Whether we've already rolled the "hand off to a destination
        // behavior" decision for this arrival. Rolled once, the first time
        // HandleArrival runs after arriving. Prevents re-rolling every tick.
        private bool _handoffRolled;

        // Set true when a moongate trip has been scheduled. MoongateTravel
        // teleports the bot and swaps its behavior after a short delay; in
        // the meantime this Traveler must do NOTHING — not linger, not
        // wander, not pick a new destination — or it could walk the bot
        // off the gate before the teleport fires.
        private bool _moongateTripPending;

        // ---- Dungeon entry (walk-onto-a-real-teleporter) ----
        // A dungeon entrance is an ORDINARY destination the bot walks to,
        // whose arrival tile is placed on a real in-game Teleporter item.
        // The bot walks onto the pad and the GAME teleports it inside (via
        // Teleporter.OnMoveOver) — there is no custom teleport here, unlike
        // moongates. When the bot vanishes into the dungeon we convert it to
        // a DungeonCrawler.
        //
        //   _dungeonEntry      — current destination is such an entrance.
        //   _dungeonEntryTile  — the teleporter tile (the arrival coord).
        //   _dungeonEntryArmed — bot has reached the pad's vicinity; a sudden
        //                        jump away from it now means "teleported in".
        //   _dungeonEntryWalking — final approach is driving the bot straight
        //                        onto the exact pad tile (range 0).
        private bool _dungeonEntry;
        private Point3D _dungeonEntryTile;
        private bool _dungeonEntryArmed;
        private DateTime _dungeonEntryArmedAt;
        private bool _dungeonEntryWalking;
        private DateTime _padProgressAt;
        private int _padBest;
        // Busy entrances queue: another bot standing ON the pad tile keeps
        // this one from stepping onto it. Extend the timeout a few times
        // while that's the case instead of abandoning the whole trip.
        private int _dungeonEntryWaits;
        private const int DungeonEntryMaxWaits = 3;

        // A single Move can step at most one tile; a jump larger than this in
        // one move/tick can only be the teleporter firing.
        private const int DungeonEntryJump = 20;
        private const int DungeonEntryArmRange = 3;
        // If the bot reaches the pad but never gets teleported (inactive
        // teleporter, or a CanTeleport gate like combat/criminal), give up
        // after this long rather than loiter on the tile forever.
        private static readonly TimeSpan DungeonEntryTimeout = TimeSpan.FromSeconds(20);

        // Magic travel (Recall / Gate Travel) — true while the cast +
        // teleport sequence runs. The Traveler freezes and waits; the
        // sequence ends by attaching a fresh Traveler on the far side,
        // which detaches this one.
        private bool _magicTravelPending;

        // The trip's REAL destination while the route is temporarily aimed
        // at a moongate (island escape, long-haul shortcut, marooned
        // rescue). At the gate the bot ALWAYS steps through, exits at the
        // gate nearest this destination, and the far-side Traveler resumes
        // toward it. Null = the current DestinationName is the real trip.
        private string _gateResumeDestination;
        internal bool FromPublicGate { get; set; }
        // Bank and pier outlines can extend far beyond their approach tiles.
        // Finish the selected arrival after a crossing, even if we clipped
        // the edge of the area while walking past.
        private bool GateApproach => FromPublicGate &&
            _destType is DestinationType.Bank or DestinationType.Dock;
        private bool OnGateRoute => FromPublicGate ||
            (_gateResumeDestination != null &&
             DestinationCatalog.GetByName(_gateResumeDestination) is { } resume &&
             !resume.Type.ToString().StartsWith("Dungeon"));

        // Pack-animal logistics (gatherers). The stables is the beast's
        // real anchor: a miner/lumberjack heading to a shift detours to
        // the stables nearest the SITE first, leads the beast out, and
        // walks on with it; after the delivery it walks the beast back
        // and stables it. _stablePickupResume holds the site to continue
        // to after the pickup; _stableDropoff marks the walk back.
        private string _stablePickupResume;
        private bool _stableDropoff;
        private const int StablesMaxDetour = 300;

        // One-shot override for the next destination pick. Mid-arrival
        // redirects (stables pickup/drop-off) must go through the FULL
        // PickNewDestination reset — hand-planting DestinationName +
        // PlanPath leaves the arrival/loiter state armed, and the loiter
        // timer re-picks over the redirect seconds later.
        private string _forcedNextDestination;

        // Re-entrancy guard for PlanPath's salvage retries (unreachable
        // destination -> pick a reachable one -> re-plan). One level only.
        private int _planDepth;

        // Long-haul gate shortcut: walking trips at least this long
        // (straight-line tiles) consider the moongate network instead...
        private const int GateShortcutMinDistance = 200;
        // ...and this fraction of them actually take it (the rest walk,
        // keeping some long-haul foot traffic on the roads).
        private const double GateShortcutChance = 0.8;

        public TravelerBehavior()
        {
            ChatCategories  = AmbientChat;
            ChatChance      = 0.10;
            MinChatCooldown = TimeSpan.FromSeconds(30);
            MaxChatCooldown = TimeSpan.FromSeconds(90);
        }

        public override void OnAttached(PlayerBot bot)
        {
            base.OnAttached(bot);

            // Pick a destination if none was set. Use the class-weighted
            // destination catalog. If catalog is empty (no destinations.json
            // loaded), fall back to a random waypoint name so the bot still
            // does something.
            if (string.IsNullOrEmpty(DestinationName))
            {
                DestinationName = PickNewDestinationName(bot);
            }

            // Roll arrival style: 45% Linger / 45% Wait / 10% Wander.
            double r = Utility.RandomDouble();
            Arrival = r < 0.45 ? ArrivalStyle.Linger
                    : r < 0.90 ? ArrivalStyle.Wait
                    : ArrivalStyle.Wander;

            _lastLoc        = bot.Location;
            _lastProgressAt = Core.Now;

            // Plan the initial path.
            PlanPath(bot);

            // A mage with the skill and mana may skip the walk entirely.
            TryMagicTravel(bot);
        }

        // -------------------------------------------------------------------
        // TryMagicTravel — called whenever a NEW trip has just been
        // planned. Rolls whether this bot Recalls / Gates to the
        // destination instead of walking (MagicTravel gates on Magery,
        // mana, trip length, and chance). On success the Traveler freezes;
        // the sequence attaches a fresh Traveler at the far end.
        // -------------------------------------------------------------------
        private void TryMagicTravel(PlayerBot bot)
        {
            if (_hasArrived || _magicTravelPending) return;

            // Ghosts walk. (A dead Traveler is a ghost on its way to a
            // healer — Recall needs words, and the dead have none.)
            if (!bot.Alive) return;

            // A party leader walks — Recalling out from under three bots
            // mid-march would strand the group. (Members aren't Travelers,
            // but the check is cheap and future-proof.) The exception is a
            // hunt bound for a dungeon it cannot walk to: the leader
            // recalls and the party lands with it.
            bool partyRecall = BotPartyManager.RecallsForParty(bot, DestinationName);
            if (BotPartyManager.IsInParty(bot) && !partyRecall) return;

            // The route may be temporarily aimed at a moongate (island
            // escape / long-haul shortcut). A caster doesn't need the gate
            // dance — Recall goes straight to the trip's REAL destination,
            // ocean or no ocean.
            string destName = DestinationName;
            Point3D? coord = _finalCoord;
            var destType = _destType;
            if (_gateResumeDestination != null)
            {
                var resumeObj = DestinationCatalog.GetByName(_gateResumeDestination);
                if (resumeObj != null)
                {
                    destName = _gateResumeDestination;
                    coord    = resumeObj.ArrivalPoint ?? resumeObj.Location;
                    destType = resumeObj.Type;
                }
            }

            if (!coord.HasValue) return;

            if (MagicTravel.TryBeginTrip(bot, destName, coord.Value, destType, required: partyRecall))
            {
                _magicTravelPending = true;
                StopStepTimer();
                Log(bot, $"Traveling to '{destName}' by magic");
            }
        }

        // -------------------------------------------------------------------
        // Pick a destination name for this bot, weighted by their class.
        //
        // Prefer DestinationCatalog (real places of interest). If catalog
        // is empty, fall back to a random waypoint name. The fallback
        // also lets older save data continue to work — TravelerBehavior
        // can still route to a bare waypoint if no destinations exist.
        // -------------------------------------------------------------------
        // Set by outlaw brains (PKBehavior's patrol): never pick a town
        // destination, never cross water for one (the ferry piers and
        // moongates that carry cross-water trips sit in guard zones), and
        // rescue to wilderness instead of a moongate. A red that walks
        // into Britain is a dead red.
        public bool AvoidTowns { get; set; }

        private string PickNewDestinationName(PlayerBot bot)
        {
            // A mid-arrival redirect (stables pickup resume / beast
            // drop-off walk) owns the next trip outright — before even
            // the supply errand; the shopping can wait one leg.
            if (_forcedNextDestination != null)
            {
                var forced = _forcedNextDestination;
                _forcedNextDestination = null;
                if (DestinationCatalog.GetByName(forced) != null)
                {
                    return forced;
                }
            }

            // Low on arrows / reagents / bandages / recall scrolls? Real
            // players stopped what they were doing and went SHOPPING —
            // the errand overrides the leisure roll, and the arrival
            // handoff does the actual buying. PK patrols handle their own trips
            // to Buccaneer's Den.
            if (!AvoidTowns &&
                BotSupplies.PickErrandDestination(bot) is string errand)
            {
                return errand;
            }

            // A fighter with gold now and then goes to see what the vendor
            // houses have in weapons.
            if (!AvoidTowns && BotHouseShopping.PickBrowseTrip(bot) is string browse)
            {
                return browse;
            }

            var botNode = NearestReachableNode(bot);

            // Is this trip a dungeon run? Decided first, with a set chance
            // per class, then which dungeon. Left to the place roll, eleven
            // entrances against two hundred shops came up one trip in
            // twenty.
            if (!AvoidTowns && BotDungeonRuns.WantsRun(bot))
            {
                for (int attempt = 0; attempt < 4; attempt++)
                {
                    var dng = BotDungeonRuns.PickEntrance(bot);
                    if (dng == null)
                    {
                        break;
                    }
                    if (botNode == null || !IsStrandedIsland(dng, botNode.Name) ||
                        MagicTravel.CanTravel(bot))
                    {
                        return MaybeStableFirst(bot, dng.Name);
                    }
                }
            }

            // Reroll picks that land on a gateless island (e.g. Buccaneer's
            // Den): no moongate arrives in that waypoint component, so a bot
            // elsewhere can never reach them — it just gate-hops forever
            // chasing a trip that can't complete. A bot ALREADY on such an
            // island may still pick local spots.
            string lastPick = null;
            for (int attempt = 0; attempt < (AvoidTowns ? 16 : 8); attempt++)
            {
                var dest = DestinationCatalog.PickWeighted(bot);
                if (dest == null)
                {
                    break;
                }
                if (AvoidTowns && !IsWildernessPick(dest, botNode))
                {
                    continue;
                }
                lastPick = dest.Name;
                // A gateless island is only "stranded" for a bot that
                // can't Recall — anyone with the magery or a scroll goes
                // anyway (PlanPath's no-road branch casts the trip). This
                // is what keeps Valor and Humility on the pilgrimage map.
                if (botNode == null || !IsStrandedIsland(dest, botNode.Name) ||
                    MagicTravel.CanTravel(bot))
                {
                    return MaybeStableFirst(bot, dest.Name);
                }
            }
            if (lastPick != null)
            {
                return MaybeStableFirst(bot, lastPick);
            }
            if (AvoidTowns)
            {
                var wild = PickWildRescueSpot(bot);
                if (wild != null)
                {
                    return wild.Name;
                }
            }
            return WaypointRegistry.Graph.PickRandomName();
        }

        // A destination an outlaw can visit: no city tag, a wilderness
        // type, and on the SAME landmass (a cross-water pick routes the
        // bot through a guarded ferry pier or moongate).
        private static bool IsWildernessPick(BotDestination dest, WaypointNode botNode)
        {
            if (!string.IsNullOrEmpty(dest.City))
            {
                return false;
            }
            switch (dest.Type)
            {
                case DestinationType.GatherSpot:
                case DestinationType.MiningSpot:
                case DestinationType.LumberSpot:
                case DestinationType.TreasureSite:
                case DestinationType.Shrine:
                case DestinationType.Graveyard:
                case DestinationType.AdventureArea:
                case DestinationType.Crossroads:
                case DestinationType.Bridge:
                case DestinationType.Dungeon:
                case DestinationType.DungeonEntrance:
                    break;
                default:
                    return false;
            }
            if (botNode == null || string.IsNullOrEmpty(dest.NearestWaypoint))
            {
                return true;
            }
            var graph = WaypointRegistry.Graph;
            return graph.ComponentOf(botNode.Name) ==
                   graph.ComponentOf(dest.NearestWaypoint);
        }

        // Somewhere wild on the bot's own landmass � the outlaw's rescue
        // target and last-resort destination.
        //
        // "Dig sites are rural by construction" was an assumption, not a
        // fact: the generator's city test measured to shop POINTS, and one
        // site came out in the fields of east Britain. Every outlaw that
        // picked it walked into a guarded region, where a T2A town guard
        // does not negotiate. TreasureSites now rejects anything within
        // reach of a guarded region, which is what makes this pool safe �
        // if that filter ever loosens, this picker starts feeding the
        // guards again.
        private BotDestination PickWildRescueSpot(PlayerBot bot)
        {
            var graph = WaypointRegistry.Graph;
            var botNode = NearestReachableNode(bot);
            int myComp = botNode != null ? graph.ComponentOf(botNode.Name) : -1;

            BotDestination fallback = null;
            var pool = new List<BotDestination>();
            foreach (var d in DestinationCatalog.All)
            {
                if (d.Type != DestinationType.GatherSpot &&
                    d.Type != DestinationType.TreasureSite)
                {
                    continue;
                }
                // "Wild" is not the same as "safe for a red": a dig site
                // can sit inside a town's watch, and a rescue that drops a
                // murderer there is an execution. Four died on one tile.
                if (RedTerritory.IsRed(bot) && RedTerritory.IsGuardedPlace(d, bot.Map))
                {
                    continue;
                }
                fallback ??= d;
                if (myComp >= 0 && !string.IsNullOrEmpty(d.NearestWaypoint) &&
                    graph.ComponentOf(d.NearestWaypoint) == myComp)
                {
                    pool.Add(d);
                }
            }
            if (pool.Count > 0)
            {
                return pool[Utility.Random(pool.Count)];
            }
            return fallback;
        }

        // -------------------------------------------------------------------
        // NearestReachableNode — plug the bot into the graph at a node it
        // can actually WALK to. Plain nearest-by-distance can pick a node
        // across a river or wall (straight-line distance is blind to
        // terrain), and every downstream decision then inherits the lie:
        // empty plans, bogus island reroutes, MAROONED rescues. Probe the
        // closest few candidates with a real A* check and take the first
        // that resolves; fall back to the plain nearest so behavior never
        // degrades below the old lookup.
        // -------------------------------------------------------------------
        private static WaypointNode NearestReachableNode(PlayerBot bot) =>
            NearestReachableNode(bot, out _);

        private static WaypointNode NearestReachableNode(PlayerBot bot, out bool reachable)
        {
            reachable = false;
            var graph = WaypointRegistry.Graph;
            var candidates = new List<WaypointNode>(4);
            graph.FindNearestNodes(bot.Location, 4, candidates);
            if (candidates.Count == 0)
            {
                return null;
            }

            foreach (var n in candidates)
            {
                int d = Math.Max(Math.Abs(n.Location.X - bot.X),
                                 Math.Abs(n.Location.Y - bot.Y));
                if (d <= 2 && Math.Abs(n.Location.Z - bot.Z) <= 16)
                {
                    reachable = true;
                    return n; // effectively standing on it
                }
                if (d > WaypointGraph.MaxLegDistance)
                {
                    break; // beyond A*'s search box — probes can't verify
                }
                if (new MovementPath(bot, n.Location).Success)
                {
                    reachable = true;
                    return n;
                }
            }
            return candidates[0];
        }

        // -------------------------------------------------------------------
        // A gatherer heading out to a work site without its beast detours
        // to the stables nearest the SITE first (that's where the animal
        // lives): the pick becomes a stables trip, and the arrival handoff
        // leads the beast out and continues to the remembered site. Sites
        // with no stables in reach keep the old spawn-at-clock-in fallback.
        // -------------------------------------------------------------------
        private string MaybeStableFirst(PlayerBot bot, string destName)
        {
            if (destName == null)
            {
                return destName;
            }

            // Who needs a stable stop? A gatherer without its pack beast
            // heading to a work site — or a TAMER without its fighting pet
            // heading somewhere there's fighting to do. Pets come out of
            // the pens, they don't appear in the field.
            bool gatherNeed = BotClassHelper.IsGatherer(bot.Class) &&
                              bot.PackAnimal is not { Deleted: false };
            bool tamerNeed = bot.Class == BotClass.Tamer &&
                             bot.CombatPet is not { Deleted: false, Alive: true } &&
                             bot.Skills[SkillName.AnimalTaming].Base >= 50.0;
            if (!gatherNeed && !tamerNeed)
            {
                return destName;
            }

            var dest = DestinationCatalog.GetByName(destName);
            if (dest == null)
            {
                return destName;
            }

            bool wants = gatherNeed
                ? dest.Type is DestinationType.GatherSpot
                    or DestinationType.MiningSpot or DestinationType.LumberSpot
                : dest.Type is DestinationType.Graveyard
                    or DestinationType.DungeonEntrance or DestinationType.AdventureArea;
            if (!wants)
            {
                return destName;
            }

            var stables = NearestStables(dest.Location, StablesMaxDetour);
            if (stables == null)
            {
                return destName;
            }

            _stablePickupResume = destName;
            Log(bot, gatherNeed
                ? $"Fetching the pack animal from '{stables.Name}' before " +
                  $"the shift at '{destName}'"
                : $"Claiming the pet from '{stables.Name}' before " +
                  $"the hunt at '{destName}'");
            return stables.Name;
        }

        // Nearest Stables destination to a point, or null when none is
        // within maxDist (Chebyshev).
        private static BotDestination NearestStables(Point3D from, int maxDist)
        {
            BotDestination best = null;
            int bd = maxDist + 1;
            foreach (var d in DestinationCatalog.All)
            {
                if (d.Type != DestinationType.Stables)
                {
                    continue;
                }
                int dist = Math.Max(Math.Abs(d.Location.X - from.X),
                                    Math.Abs(d.Location.Y - from.Y));
                if (dist < bd)
                {
                    bd = dist;
                    best = d;
                }
            }
            return best;
        }

        // -------------------------------------------------------------------
        // True when `dest` sits in a waypoint component that (a) the bot is
        // not in, and (b) contains no moongate — unreachable on foot AND by
        // gate. Dungeon interiors match too (their components hold no gates),
        // which is correct: Travelers enter dungeons via DungeonEntrance
        // points on the surface, never by targeting interior points.
        // -------------------------------------------------------------------
        private static bool IsStrandedIsland(BotDestination dest, string botNodeName)
        {
            var graph = WaypointRegistry.Graph;

            var destWp = dest.NearestWaypoint;
            if (string.IsNullOrEmpty(destWp) || graph.Get(destWp) == null)
            {
                destWp = graph.FindNearestNode(dest.Location)?.Name;
            }
            if (destWp == null)
            {
                return false; // no graph data — let PlanPath's salvage handle it
            }

            int destComp = graph.ComponentOf(destWp);
            if (destComp < 0 || destComp == graph.ComponentOf(botNodeName))
            {
                return false;
            }

            foreach (var mg in DestinationCatalog.All)
            {
                if (mg.Type != DestinationType.Moongate)
                {
                    continue;
                }
                if (graph.ComponentOf(mg.NearestWaypoint) == destComp)
                {
                    return false;
                }
            }
            return true;
        }

        public override void OnDetached(PlayerBot bot)
        {
            StopStepTimer();
            base.OnDetached(bot);
        }

        // -------------------------------------------------------------------
        // Decision tick
        // -------------------------------------------------------------------
        public override void Tick(PlayerBot bot)
        {
            if (bot.Map == null || bot.Map == Map.Internal || bot.Deleted)
            {
                StopStepTimer();
                return;
            }

            // A spell can hold a walker still for several retry cycles.
            // Preserve the leg and resume its progress clock on release.
            if (bot.Paralyzed || bot.Frozen)
            {
                _lastProgressAt = _frozenAnchorAt = Core.Now;
                return;
            }

            // -- Frozen-position watchdog (catch-all) --
            // MUST run before the pending-flag early returns below: a
            // Recall/gate/ferry whose delayed sequence died leaves its
            // flag set forever, and this is the only path that can still
            // reach such a bot.
            if (CheckFrozenWatchdog(bot))
            {
                return;
            }

            // Standing on a hand-drawn dungeon floor: this bot is a crawler
            // now. The zone carries the dungeon name and floor when the
            // mapper filled them in; otherwise the crawler works them out
            // from the nearest authored point.
            if (Core.Now >= DungeonZoneGraceUntil && !_dungeonEntry && !_magicTravelPending &&
                !Subordinate && !RedTerritory.IsRed(bot) &&
                ZoneRegistry.DungeonZoneAt(bot.Location) is { } dungeonZone)
            {
                Log(bot, $"Walked into '{dungeonZone.Name}' — becoming a crawler");
                StopStepTimer();
                bot.Behavior = new DungeonCrawlerBehavior
                {
                    DungeonName = dungeonZone.Dungeon ?? "",
                    Level = dungeonZone.Level ?? 0,
                };
                return;
            }

            // Mid-Recall/Gate — hold still, the words are spoken. The
            // DelayCall sequence moves the bot and swaps in a fresh
            // Traveler; this one just has to not wander off the spot.
            if (_magicTravelPending) return;

            // A murderer under the watch is dead in seconds, and this is
            // the only brain that reliably notices. The PK patrol has its
            // own get-out-of-town check, but while a trip is being walked
            // it is THIS tick that runs, and reds walked "WP 55, WP 49,
            // WP 48" into Britain and were cut down at the gate — eight of
            // one soak's thirty-one deaths were reds under guards.
            if (bot.Alive && RedTerritory.IsRed(bot) && RedTerritory.IsUnderGuards(bot))
            {
                RedTownBailout(bot);
                return;
            }

            // -- Trip progress watchdog --
            // The stuck-recovery ladder can starve forever: a hard-blocked
            // bot repaths, instantly "reaches" hop-0 (the node it's already
            // standing at), the cycle counter resets, and it paces at 'cycle
            // 1/3' for the rest of its session — 12k such events in one
            // soak. Plans lie; DISTANCE doesn't: if the bot hasn't gotten
            // meaningfully closer to its destination in TripStallLimit, the
            // trip is dead — give it up. Three dead trips without progress
            // from the same spot → rescue-teleport to the nearest moongate
            // (same precedent as the MAROONED rescue).
            if (!_hasArrived && !_moongateTripPending && bot.Alive &&
                !bot.CorpseRunPending && _finalCoord.HasValue)
            {
                int dNow = Math.Max(Math.Abs(bot.X - _finalCoord.Value.X),
                                    Math.Abs(bot.Y - _finalCoord.Value.Y));
                if (_tripBestDist == int.MaxValue)
                {
                    // Baseline for a fresh trip. Deliberately does NOT
                    // clear the stall streak � every new trip records a
                    // "best" on its first tick, and clearing here made the
                    // streak permanently unreachable (the same reset-
                    // starvation bug this watchdog exists to fix).
                    _tripStartDist = dNow;
                    _tripBestDist = dNow;
                    _tripBestAt = Core.Now;
                }
                else if (dNow + TripProgressTiles <= _tripBestDist)
                {
                    _tripBestDist = dNow;
                    _tripBestAt = Core.Now;
                    if (_tripStartDist - dNow >= 30)
                    {
                        _tripStalls = 0; // genuine travel � not a jam streak
                    }
                }
                else if (_tripBestAt != DateTime.MinValue &&
                         Core.Now - _tripBestAt > TripStallLimit)
                {
                    _tripStalls++;
                    if (_tripStalls >= 2)
                    {
                        _tripStalls = 0;
                        if (TeleportJamEscape(bot,
                                "STALLED 2 trips running", "trip_rescue"))
                        {
                            return; // escape handled replan/recall itself
                        }
                    }
                    else
                    {
                        Log(bot, $"No progress toward '{DestinationName}' in " +
                                 $"{(int)TripStallLimit.TotalMinutes} min " +
                                 $"(stall {_tripStalls}/3) — giving up the trip");
                        StuckTelemetry.Record(bot, "trip_stall",
                            $"toward '{DestinationName}'");
                    }
                    PickNewDestination(bot);
                    return;
                }
            }

            // Dungeon entry: if the bot just stepped onto the entrance
            // teleporter, the game whisked it inside — convert it to a crawler
            // before doing anything else.
            if (DungeonEntryCheck(bot)) return;

            // A ghost mid-walk that passes an ankh, or bumps into one of
            // the wandering healers who really do roam Felucca, is raised
            // right there — it doesn't march past a res to reach the one
            // it picked.
            if (!bot.Alive)
            {
                var how = BotDeathManager.ResurrectorInReach(bot);
                if (how != null)
                {
                    StopStepTimer();
                    BotDeathManager.ResurrectBot(bot, how);
                    return; // behavior swapped to the corpse run
                }
            }

            // Ghost overdue for its res (wedged route, blocked gate...) —
            // carried to the nearest res point and raised there. Bounded
            // death story.
            if (!bot.Alive && BotDeathManager.CheckGhostRescue(bot))
            {
                return; // resurrected; behavior swapped to the corpse run
            }

            // Corpse run: once the body is close, stop riding waypoints
            // and walk straight at it.
            if (bot.Alive && bot.CorpseRunPending &&
                BotDeathManager.TryCorpseApproach(bot))
            {
                return; // behavior swapped to CorpseReclaim
            }

            // Ambient/combat chatter while traveling. When the bot has
            // ARRIVED, chat is handled by DoArrivalActivity instead (with
            // destination-appropriate categories), so skip it here to
            // avoid a traveling bot saying "still on the road" while
            // standing in a bank. A DEAD traveler is a ghost walking to a
            // healer — it moans instead (the client garbles ghost speech
            // for the living, which is exactly the effect).
            if (!_hasArrived)
            {
                ChatCategories = !bot.Alive ? GhostChat
                    : bot.Combatant != null ? CombatChat
                    : AmbientChat;
                TrySpeak(bot);
            }

            // -- 1. Combat / threat response --
            //
            // A Traveler doesn't fight inline. The moment it has a
            // combatant OR spots a hostile nearby, it hands off to an
            // Adventurer in DEFENDER mode — which has the good combat
            // (surround, chase-fleeing-monsters) and, crucially, swaps the
            // bot back to a Traveler the instant the fight is over so the
            // trip resumes. Defenders also retreat sooner than hunters.
            //
            // Ghosts have no quarrels — a dead Traveler (a ghost walking
            // to its res) never acquires a threat, so the whole defender
            // machinery is skipped while dead.
            var combatant = bot.Alive ? bot.Combatant : null;
            Mobile threat = combatant as Mobile;
            if (bot.Alive && (threat == null || threat.Deleted || !threat.Alive))
                threat = FindNearbyEnemy(bot);

            // A foe we've already proven unreachable (e.g. a giant rat walled
            // inside a building hitting us through the wall) must NOT trigger a
            // defender swap — that just makes the bot pile on the wall, give
            // up, revert, and get re-hit in an endless loop. Drop it and keep
            // traveling. (The bot-level ignore survives the behavior swap, so
            // this stays sticky across the revert.)
            if (threat != null && bot.IsUnreachable(threat))
            {
                if (bot.Combatant == threat)
                    bot.Combatant = null;
                threat = null;
            }

            if (threat != null && !threat.Deleted && threat.Alive)
            {
                // Artisans are tradespeople — they have no combat training
                // and shouldn't be fighting monsters. Their version of
                // fleeing is to abandon the route and RUN somewhere else.
                // Replans are cooldown-limited: the old every-tick abandon
                // made a glued attacker into a treadmill — the bot stood
                // in its teeth replanning every 2s instead of moving.
                if (BotClassHelper.IsArtisan(bot.Class) || bot.Class == BotClass.Crafter)
                {
                    if (ArtisanThreatResponse(bot, threat))
                    {
                        return;
                    }
                    // Replan on cooldown — sprint the current plan (the
                    // pause rolls and walk pace below are overridden while
                    // _forceRunUntil is live) instead of standing still.
                }
                else if (bot.CorpseRunPending && !CombatAid.Armed(bot))
                {
                    // Raised with nothing, and everything it owns is on the
                    // body it is running to. There is no fight to stop for.
                    bot.Combatant = null;
                    _forceRunUntil = Core.Now + TimeSpan.FromSeconds(20);
                }
                else
                {
                    Log(bot, $"Attacked while traveling — switching to defender");
                    StopStepTimer();

                    var defender = new AdventurerBehavior
                    {
                        DefenderMode = true,
                        DefenderRetreatHpFraction = 0.40,
                        // Resume the REAL trip, not the portal we were routed
                        // through: after an island reroute DestinationName is
                        // the gate/ferry dock, and resuming at the portal
                        // "arrives" there with the through-trip forgotten.
                        ResumeDestination = _gateResumeDestination ?? DestinationName,
                    };
                    bot.Combatant = threat;
                    if (Subordinate)
                    {
                        // The owner fights its own fights. Combatant is set;
                        // leave the brain alone.
                        return;
                    }
                    // Swapping Behavior detaches this Traveler. Return at once.
                    bot.Behavior = defender;
                    return;
                }
            }

            // -- 3. Arrived? --
            if (_hasArrived)
            {
                // Dungeon entrance: never linger or hand off. Keep walking the
                // last tiles straight onto the teleporter pad; the game does
                // the rest (DungeonEntryCheck converts us once it fires).
                if (_dungeonEntry)
                {
                    WalkOntoEntrance(bot);
                    return;
                }

                // While drifting toward the destination, tick the drift
                // logic. Drift ends naturally when close enough, stuck,
                // or timed out — then HandleArrival takes over.
                if (_isApproaching)
                {
                    var apField = DestinationFieldCache.Get(DestinationName);
                    var apResult = FieldApproach.Step(
                        bot, apField,
                        _finalCoord ?? bot.Location, DriftArriveRange);
                    switch (apResult)
                    {
                        case ApproachResult.Stepped:
                            return;
                        case ApproachResult.Arrived:
                        case ApproachResult.Blocked:
                        case ApproachResult.NoField:
                            _isApproaching = false;
                            StopStepTimer();
                            HandleArrival(bot);
                            return;
                    }
                }
                if (_isDrifting)
                {
                    TickDrift(bot);
                    return;
                }
                HandleArrival(bot);
                return;
            }

            // -- 4. Stuck check --
            //
            // "Made progress" means the bot got CLOSER to its current leg
            // target than it ever has on this leg, not just that it moved.
            // A bot pinned against a lightpost might jiggle around without
            // ever closing the gap.
            //
            // Retry with a tile detour, then nudge. Only a closer tile or
            // a completed leg clears the retry budget.
            int legDist = int.MaxValue;
            Point3D? curLegLoc = null;
            if (_plannedPath.Count > 0 && _legIndex < _plannedPath.Count)
            {
                var legNode = WaypointRegistry.Graph.Get(_plannedPath[_legIndex]);
                if (legNode != null)
                {
                    curLegLoc = legNode.Location;
                    int dxL = bot.X - legNode.Location.X;
                    int dyL = bot.Y - legNode.Location.Y;
                    legDist = (int)Math.Sqrt(dxL * dxL + dyL * dyL);
                }
            }

            if (_follower is ExitPathFollower exitF && exitF.Remaining >= 0)
            {
                legDist = exitF.Remaining;
            }

            if (legDist < _bestDistToLeg)
            {
                _bestDistToLeg = legDist;
                _lastProgressAt = Core.Now;
                _lastLoc = bot.Location;
                _legAttempts = 0;
                _legCyclesSpent = 0;  // genuine progress — reset the cycle counter too
            }
            else if (Core.Now >= _pauseUntil && Core.Now - _lastProgressAt > StuckTimeout)
            {
                _legAttempts++;
                _lastProgressAt = Core.Now;

                if (_legAttempts == 1 && _follower is ZoneFollower mesh && CurrentLegWaypoint is string waypoint)
                {
                    int tolerance = WaypointRegistry.Graph.Get(waypoint)?.ArrivalRange ?? 0;
                    int range = tolerance > 0 ? tolerance : LegArrivalRange;
                    if (!mesh.TryDetour(range) && !OnGateRoute && !_dungeonEntry && !AvoidTowns)
                        mesh.RetrySurfaceLeg(range);
                }

                if (_legAttempts >= MaxLegAttempts)
                {
                    // A full escalation cycle just completed (repath ->
                    // nudge+repath -> nudge). Count it.
                    _legCyclesSpent++;

                    // If we've burned too many cycles without making real
                    // progress, the bot is genuinely blocked — there's a
                    // wall or geometry the planner can't get around. Stop
                    // grinding on this destination and pick another one.
                    if (_legCyclesSpent >= MaxLegCycles)
                    {
                        string stuckLeg = (_plannedPath.Count > 0 && _legIndex < _plannedPath.Count)
                            ? _plannedPath[_legIndex] : "?";
                        bool stuckOnFinalLeg = (_legIndex == _plannedPath.Count - 1);
                        string flag = stuckOnFinalLeg ? " (FINAL leg — bad destination coord?)" : "";
                        Log(bot, $"GIVING UP on '{DestinationName}' at leg {_legIndex + 1}/{_plannedPath.Count} " +
                                 $"({stuckLeg}){flag} after {_legCyclesSpent} stuck cycles — picking new destination");
                        StuckTelemetry.Record(bot, "leg_giveup",
                            $"'{DestinationName}' leg {_legIndex + 1}/{_plannedPath.Count} at {stuckLeg}{flag}");
                        // The whole nudge/repath ladder failed to cross this
                        // edge — give it a strike so the fleet detours around
                        // it for a while (and it shows up in the report).
                        if (_legIndex > 0 && _legIndex < _plannedPath.Count)
                        {
                            NavEdgeHealth.ReportFailure(
                                _plannedPath[_legIndex - 1], _plannedPath[_legIndex]);
                        }
                        PickNewDestination(bot);
                        return;
                    }

                    // The first anchor may be across a wall from the bot.
                    // Once per trip let the exit flood find a walkable road
                    // before spending two more cycles on that same anchor.
                    if (!_recheckedDeparture && _legIndex == 0 && _plannedPath.Count > 1 &&
                        bot.Map == Map.Felucca && bot.X < 5120 && !OnGateRoute && !AvoidTowns)
                    {
                        _recheckedDeparture = true;
                        _legAttempts = 0;
                        StopStepTimer();
                        PlanPath(bot);
                        return;
                    }

                    // Otherwise: nudge + repath, reset counter for the
                    // next cycle.
                    Log(bot, $"STUCK x{_legAttempts} on '{(_plannedPath.Count > 0 ? _plannedPath[_legIndex] : "?")}' " +
                             $"({legDist} tiles, cycle {_legCyclesSpent}/{MaxLegCycles}) — nudging + repath" +
                             $" [diag at {bot.Location} from '{(_legIndex > 0 && _legIndex < _plannedPath.Count ? _plannedPath[_legIndex - 1] : "-")}'" +
                             $" leg {curLegLoc} paused={Core.Now < _pauseUntil} run={Core.Now < _forceRunUntil}" +
                             $" follower={(_follower == null ? "none" : _follower.GetType().Name)}]");
                    // A fresh tile route from here can still reach the
                    // original leg. Preserve the retry budget and destination.
                    var retryNode = CurrentLegWaypoint is string name ? WaypointRegistry.Graph.Get(name) : null;
                    if (_follower is not ZoneFollower retry || retryNode == null ||
                        OnGateRoute || _dungeonEntry || AvoidTowns ||
                        !retry.RetrySurfaceLeg(retryNode.ArrivalRange > 0 ? retryNode.ArrivalRange : LegArrivalRange))
                    {
                        NudgeAway(bot);
                        _follower?.ForceRepath();
                    }
                    _legAttempts = 0;
                }
                else if (_follower is ZoneFollower { Detouring: true })
                {
                    // A nudge would invalidate a multi-tick search's start.
                }
                else if (_legAttempts == 2)
                {
                    // Mid-escalation: force a repath AND nudge the bot one
                    // tile in a random direction. The nudge breaks them out
                    // of a corner/post wedge so the next repath has a
                    // different starting position.
                    Log(bot, $"stuck on leg (attempt {_legAttempts}/{MaxLegAttempts}) — nudge + repath");
                    NudgeAway(bot);
                    _follower?.ForceRepath();
                }
                else
                {
                    // First failure: just force repath. PathFollower's A*
                    // may simply have stale cached info; recomputing often
                    // shakes loose terrain that looked unreachable.
                    Log(bot, $"stuck on leg (attempt {_legAttempts}/{MaxLegAttempts}) — repath");
                    _follower?.ForceRepath();
                }
            }

            // -- 5. Pause occasionally -- (never mid-sprint: a fleeing
            //       artisan doesn't stop to admire the scenery)
            if (Core.Now >= _forceRunUntil)
            {
                if (Core.Now < _pauseUntil)
                {
                    StopStepTimer();
                    return;
                }
                if (Utility.RandomDouble() < 0.03)
                {
                    _pauseUntil = Core.Now + TimeSpan.FromSeconds(Utility.RandomMinMax(2, 4));
                    StopStepTimer();
                    return;
                }
            }

            // -- 6. Make sure we're walking/running the current leg.
            //       StartCurrentLeg auto-picks based on leg distance.
            StartCurrentLeg(bot, forceRunning: Core.Now < _forceRunUntil);
        }

        // -------------------------------------------------------------------
        // PlanPath — find nearest graph node from current position, then
        // Dijkstra to the destination. Stores the result in _plannedPath.
        // -------------------------------------------------------------------
        // How many times this trip has had to be pulled back out of a town.
        private int _townBailouts;

        // Get a red back out from under the guards, teach the graph which
        // leg led it in, and plan again. The boot-time sweep flags only a
        // waypoint's own tile, so a road that merely CROSSES the watch
        // between two wilderness nodes is invisible to it — the ends of the
        // leg being walked are named guarded here so the next plan detours.
        // A trip that keeps leading back in is not worth the walk: after a
        // few of these the destination is dropped for another.
        private void RedTownBailout(PlayerBot bot)
        {
            StopStepTimer();

            if (_plannedPath != null && _plannedPath.Count > 0)
            {
                int to = Math.Clamp(_legIndex, 0, _plannedPath.Count - 1);
                RedTerritory.MarkGuardedWaypoint(_plannedPath[to]);
                if (to > 0)
                {
                    RedTerritory.MarkGuardedWaypoint(_plannedPath[to - 1]);
                }
            }

            // What a real murderer does when the watch turns out: Kal Ort
            // Por, now. The trip continues from wherever the rune lands.
            if (_finalCoord.HasValue && !BotPartyManager.IsInParty(bot) &&
                MagicTravel.TryBeginTrip(bot, DestinationName, _finalCoord.Value, _destType))
            {
                _magicTravelPending = true;
                Log(bot, $"red under guards at ({bot.X},{bot.Y}) — recalling out");
                return;
            }

            // No recall — run. Two steps a tick is a stroll and a guard
            // teleports; this is a burst, out to the probe distance.
            var outDir = RedTerritory.FindUnguardedDirection(bot);
            if (outDir.HasValue)
            {
                if (bot.Direction != outDir.Value) bot.Direction = outDir.Value;
                for (int i = 0; i < 6 && bot.Move(outDir.Value); i++)
                {
                }
            }

            _townBailouts++;
            if (_townBailouts >= 3)
            {
                Log(bot, "under guards for the third time this trip — " +
                         "giving up the destination");
                _townBailouts = 0;
                PickNewDestination(bot);
                return;
            }

            Log(bot, $"red under guards at ({bot.X},{bot.Y}) — backing out and " +
                     $"replanning around the town (bailout {_townBailouts}/3)");
            PlanPath(bot);
        }

        private void PlanPath(PlayerBot bot)
        {
            var graph = WaypointRegistry.Graph;
            if (graph.NodeCount == 0)
            {
                // No graph data — nothing to do. Mark arrived so the bot
                // doesn't get stuck in a non-functioning state.
                _hasArrived = true;
                _arrivedAt  = Core.Now;
                _plannedPath = new List<string>();
                StopStepTimer();
                return;
            }

            var nearest = NearestReachableNode(bot, out bool reachable);
            _exitTiles = null;
            _exitNode = null;
            // A short engine path can look reachable from the wrong floor.
            // After an actual failed first leg, verify an exit on foot.
            bool retryExit = _legIndex == 0 && _legCyclesSpent > 0 &&
                bot.Map == Map.Felucca && bot.X < 5120 && !OnGateRoute && (!_dungeonEntry || _recheckedDeparture) && !AvoidTowns;
            if (nearest != null && (!reachable || retryExit) && !string.IsNullOrEmpty(DestinationName))
            {
                // None of the nearest waypoints can be walked to: the bot
                // is inside somewhere whose door faces away from them. Find
                // the way out first.
                var way = ExitWalk.FindWayOut(bot, bot.Location, out var exitNode, out bool sealedIn,
                    out int flooded);
                // A thin strip along a town wall can run well past the
                // local search box. Check its full extent before committing
                // the bot to a first leg on the opposite side of the wall.
                bool overland = bot.Map == Map.Felucca && bot.X < 5120 && !OnGateRoute && !AvoidTowns;
                if (way == null && !sealedIn && overland && (flooded < 7000 || retryExit))
                    way = ExitWalk.FindWayOut(bot, bot.Location, out exitNode, out sealedIn, out _, extended: true);
                // Some legacy spawn centers are below the terrain. Prefer
                // restoring the same column over jumping to a distant road.
                if (way == null && sealedIn && bot.Map == Map.Felucca && bot.X < 5120)
                {
                    int ground = bot.Map.GetAverageZ(bot.X, bot.Y);
                    // A whole spawn group can share the same invalid center.
                    // Keep each recovery on a free, connected surface nearby.
                    int probes = 0;
                    for (int radius = 0; ground - bot.Z >= 16 && radius <= 3 && way == null; radius++)
                    for (int dx = -radius; dx <= radius && way == null; dx++)
                    for (int dy = -radius; dy <= radius && way == null; dy++)
                    {
                        if (Math.Max(Math.Abs(dx), Math.Abs(dy)) != radius || probes >= 8) continue;
                        int x = bot.X + dx, y = bot.Y + dy;
                        int z = bot.Map.GetAverageZ(x, y);
                        var surface = new Point3D(x, y, z);
                        // The painted mesh may load after spawners. Use the
                        // same engine checks as CheckTravelerSpawn at boot.
                        if (Math.Abs(z - ground) > 2 || !bot.Map.CanFit(x, y, z, 16, true, true) ||
                            ZoneFollower.HasTrigger(bot.Map, surface)) continue;
                        probes++;
                        way = ExitWalk.FindWayOut(bot, surface, out exitNode, out _, out _);
                        if (way != null)
                        {
                            StuckTelemetry.Record(bot, "surface_recovery", $"to {surface} near {exitNode.Name}");
                            bot.MoveToWorld(surface, bot.Map);
                            _lastLoc = surface;
                            _lastProgressAt = Core.Now;
                        }
                    }
                }
                // Only when the entire component has no road: favor a
                // short recovery to an open tile over a jump to the road.
                if (way == null && sealedIn && overland && (!reachable || _legCyclesSpent >= MaxLegCycles))
                {
                    int probes = 0;
                    for (int radius = 1; radius <= 8 && way == null && probes < 24; radius++)
                    for (int dx = -radius; dx <= radius && way == null && probes < 24; dx++)
                    for (int dy = -radius; dy <= radius && way == null && probes < 24; dy++)
                    {
                        if (Math.Max(Math.Abs(dx), Math.Abs(dy)) != radius) continue;
                        int x = bot.X + dx, y = bot.Y + dy;
                        int z = bot.Map.GetAverageZ(x, y);
                        var landing = new Point3D(x, y, z);
                        if (Math.Abs(z - bot.Z) > 3 || !bot.Map.CanFit(x, y, z, 16, true, true) ||
                            ZoneRegistry.MeshZoneAt(landing) == null || ZoneFollower.HasTrigger(bot.Map, landing)) continue;
                        probes++;
                        var path = ExitWalk.FindWayOut(bot, landing, out var road, out _, out _);
                        if (path == null || path.Exists(p => ZoneFollower.HasTrigger(bot.Map, p))) continue;
                        StuckTelemetry.Record(bot, "road_recovery", $"to {landing} near {road.Name}");
                        bot.MoveToWorld(landing, bot.Map);
                        _lastLoc = landing;
                        _lastProgressAt = Core.Now;
                        way = path;
                        exitNode = road;
                    }
                }
                if (way != null)
                {
                    nearest = exitNode;
                    _exitTiles = way;
                    _exitNode = exitNode.Name;
                    Log(bot, $"inside at ({bot.X},{bot.Y},{bot.Z}) — walking out to '{exitNode.Name}' ({way.Count} steps)");
                }
                else if (sealedIn && (!reachable || (retryExit && _legCyclesSpent >= MaxLegCycles)))
                {
                    // No way out on foot at all: a roof, a sealed room. Only
                    // a bad landing or spawn puts anyone there.
                    Log(bot, $"BOXED IN at ({bot.X},{bot.Y},{bot.Z}) — no way out on foot; moving to '{nearest.Name}'");
                    StuckTelemetry.Record(bot, "boxed_in", $"({bot.X},{bot.Y},{bot.Z}) near '{nearest.Name}'");
                    var to = nearest.Location;
                    Walkable.TryFindSeedZ(bot.Map, to.X, to.Y, to.Z, out var toZ);
                    bot.MoveToWorld(new Point3D(to.X, to.Y, toZ), bot.Map);
                    _lastLoc = bot.Location;
                    _lastProgressAt = Core.Now;
                    _lastLoggedLeg = null;
                }
            }
            if (nearest == null || string.IsNullOrEmpty(DestinationName))
            {
                _hasArrived = true;
                _arrivedAt  = Core.Now;
                _plannedPath = new List<string>();
                StopStepTimer();
                return;
            }

            // Rescue if too far from the nearest graph node — PathFollower's
            // A* has a 38-tile search radius, so anything beyond that is
            // unreachable. The bot is "lost"; teleport them onto the graph
            // at the nearest waypoint and continue planning from there.
            // Chebyshev, because that is the metric the thing we are
            // guarding against uses (Utility.InRange). Euclidean disagreed
            // with A* on every diagonal — (30,30) is 30 tiles to A* and 42
            // here — so the two never quite meant the same thing.
            int rdx = Math.Abs(bot.X - nearest.Location.X);
            int rdy = Math.Abs(bot.Y - nearest.Location.Y);
            int rDist = Math.Max(rdx, rdy);
            if (rDist > MaxApproachDistance && _exitTiles == null)
            {
                Log(bot, $"LOST — {rDist} tiles from nearest waypoint '{nearest.Name}'; teleporting to rescue");
                StuckTelemetry.Record(bot, "lost_rescue",
                    $"{rDist} tiles from '{nearest.Name}'");
                bot.MoveToWorld(nearest.Location, bot.Map);
                _lastLoc = bot.Location;
                _lastProgressAt = Core.Now;
                _lastLoggedLeg = null;
                // 'nearest' is now also our position. Fall through and
                // recompute the path from this point.
            }

            // Resolve DestinationName. It might be either:
            //   - A real destination (from DestinationCatalog)
            //   - A bare waypoint name (legacy / fallback)
            //
            // Real destination wins: we route to its NearestWaypoint and
            // remember the destination's actual coord as the final stop.
            // Otherwise treat DestinationName as a waypoint name directly.
            string routeTargetWaypoint = DestinationName;
            _finalCoord = null;
            _destType = DestinationType.CityCenter;  // default for bare waypoints

            var destObj = DestinationCatalog.GetByName(DestinationName);
            // A blue traveler cannot continue through the pirate gate.
            // Decline an externally assigned cross-water trip before leaving
            // the departure town. Use the current node for a local pause.
            if (destObj != null && RedTerritory.ShouldAvoid(bot, destObj) &&
                !RedTerritory.Contains(bot.Location) && !destObj.Type.ToString().StartsWith("Dungeon"))
            {
                Log(bot, $"No permitted crossing to '{DestinationName}' - staying local");
                _gateResumeDestination = null;
                DestinationName = routeTargetWaypoint = nearest.Name;
                destObj = null;
            }
            if (destObj != null)
            {
                routeTargetWaypoint = destObj.NearestWaypoint;
                _finalCoord = destObj.ArrivalPoint ?? destObj.Location;
                _destType = destObj.Type;
                // Multi-arrival: pick a spot to stand at + its best waypoint.
                var pickedWp = ApplyArrival(destObj);
                if (pickedWp != null) routeTargetWaypoint = pickedWp;
            }
            else if (graph.Get(DestinationName) == null)
            {
                // Neither a known destination nor a known waypoint. Re-roll.
                DestinationName = PickNewDestinationName(bot);
                destObj = DestinationCatalog.GetByName(DestinationName);
                if (destObj != null)
                {
                    routeTargetWaypoint = destObj.NearestWaypoint;
                    _finalCoord = destObj.ArrivalPoint ?? destObj.Location;
                    _destType = destObj.Type;
                    var pickedWp2 = ApplyArrival(destObj);
                    if (pickedWp2 != null) routeTargetWaypoint = pickedWp2;
                }
                else
                {
                    routeTargetWaypoint = DestinationName;
                }
            }

            // Final safety — if the route target waypoint doesn't exist
            // in the graph, pick a random one we know.
            // Resolve the route target defensively. The stored NearestWaypoint
            // can be MISSING (node removed) or STALE — pointing at a waypoint
            // far from the destination's actual coordinates (observed: 220
            // tiles after remaps). Either way, recompute the nearest node to
            // the destination coord dynamically. Newly [MarkWay'd waypoints
            // are picked up automatically — no JSON editing needed.
            var targetNode = graph.Get(routeTargetWaypoint);
            if (_finalCoord.HasValue)
            {
                // A linked waypoint is authoritative: only recompute when the
                // linked node is genuinely MISSING (deleted from the graph),
                // not merely far. This honors deliberate hand-links that route
                // AROUND walls (farther than the wrong-but-near node through one).
                bool stale = targetNode == null;
                if (stale)
                {
                    var better = graph.FindNearestNode(_finalCoord.Value);
                    if (better != null && better.Name != routeTargetWaypoint)
                    {
                        Log(bot, $"Route target '{routeTargetWaypoint}' is " +
                                 (targetNode == null ? "missing" : "far from") +
                                 $" '{DestinationName}' — using nearest node '{better.Name}'");
                        routeTargetWaypoint = better.Name;
                        targetNode = better;
                    }
                }
            }
            if (targetNode == null && graph.Get(routeTargetWaypoint) == null)
            {
                // Last resort (no destination coord to recompute from):
                // a random node beats a null-route crash, barely.
                routeTargetWaypoint = graph.PickRandomName();
            }

            _plannedPath = graph.FindPath(nearest.Name, routeTargetWaypoint,
                RedTerritory.RouteCost(bot));

            // For a murderer, a road through a town is no road. The cost
            // above buys a detour when the graph has one; when it does not
            // (Britain straddles the only south-to-west road) the plan is
            // dropped here and the water logic below takes over — recall if
            // it can, otherwise somewhere else.
            if (_plannedPath != null && _plannedPath.Count > 0 &&
                RedTerritory.IsRed(bot) && RedTerritory.PathCrossesGuards(_plannedPath))
            {
                // Recall over it if the bot can. Otherwise pick somewhere a
                // red can actually walk to — the salvage below already
                // knows a town road does not count — rather than dropping
                // into the island logic, which ends with the bot declaring
                // itself "already at" a place it never reached.
                if (_planDepth == 0 && _finalCoord.HasValue &&
                    !BotPartyManager.IsInParty(bot) &&
                    MagicTravel.TryBeginTrip(bot, DestinationName, _finalCoord.Value, _destType))
                {
                    _magicTravelPending = true;
                    StopStepTimer();
                    _plannedPath = new List<string>();
                    Log(bot, $"the only road to '{DestinationName}' runs under guards — " +
                             "recalling instead");
                    return;
                }

                var elsewhere = _planDepth == 0 ? PickReachableDestination(bot, nearest.Name) : null;
                if (elsewhere != null && elsewhere != DestinationName)
                {
                    Log(bot, $"the only road to '{DestinationName}' runs under guards — " +
                             $"going to '{elsewhere}' instead");
                    DestinationName = elsewhere;
                    _gateResumeDestination = null;
                    _planDepth++;
                    PlanPath(bot);
                    _planDepth--;
                    return;
                }

                Log(bot, $"the only road to '{DestinationName}' runs under guards — " +
                         "not walking it");
                _plannedPath = new List<string>();
            }

            // ----- island reroute (WaypointGraph-based) -------------------
            // If FindPath to the destination came back empty, the bot and its
            // destination are on disconnected landmasses (e.g. Skara Brae
            // island -> mainland) — it can't walk there. Route instead to the
            // nearest moongate the bot CAN reach (non-empty FindPath = same
            // landmass); the gate's step-through carries it off-island and
            // CONTINUES the trip: the exit gate is chosen nearest the real
            // destination and the far-side Traveler stays aimed at it.
            if (_plannedPath == null || _plannedPath.Count == 0)
            {
                // Across water, and the bot can Recall (cast or scroll)?
                // Kal Ort Por straight to the destination — that's how
                // players crossed water. For a GATELESS island (Valor,
                // Humility, Dagger/Fire Isle) magic is the ONLY way, so a
                // capable bot always casts (`required`); for gated islands
                // (Skara, Jhelom, Moonglow) the distance-scaled roll
                // applies, and the moongate network below keeps its share
                // of the traffic. Party members excepted — a leader
                // recalling out from under its convoy strands the group.
                bool destGateless = destObj != null &&
                    IsStrandedIsland(destObj, nearest.Name);

                // A hunt leader bound for a dungeon over the water is the
                // exception: it recalls, and its party lands beside it.
                bool partyRecall = BotPartyManager.RecallsForParty(bot, DestinationName);
                if (_planDepth == 0 && _finalCoord.HasValue &&
                    (!BotPartyManager.IsInParty(bot) || partyRecall) &&
                    MagicTravel.TryBeginTrip(
                        bot, DestinationName, _finalCoord.Value, _destType,
                        required: destGateless || partyRecall))
                {
                    _magicTravelPending = true;
                    StopStepTimer();
                    _plannedPath = new List<string>();
                    Log(bot, $"No road to '{DestinationName}' — traveling by magic");
                    return;
                }

                string bestGate = null; string bestGateName = null;
                int bestDist = int.MaxValue;
                foreach (var mg in DestinationCatalog.All)
                {
                    if (mg.Type != DestinationType.Moongate) continue;
                    // The destination itself may BE an unreachable gate —
                    // don't "reroute" to the place we can't reach.
                    if (string.Equals(mg.Name, DestinationName,
                            StringComparison.OrdinalIgnoreCase)) continue;
                    if (string.IsNullOrEmpty(mg.NearestWaypoint)) continue;
                    var gatePath = graph.FindPath(nearest.Name, mg.NearestWaypoint,
                        RedTerritory.RouteCost(bot));
                    if (gatePath == null || gatePath.Count == 0) continue; // unreachable gate
                    int d = Math.Max(Math.Abs(mg.Location.X - bot.X),
                                     Math.Abs(mg.Location.Y - bot.Y));
                    if (d < bestDist)
                    { bestDist = d; bestGate = mg.NearestWaypoint; bestGateName = mg.Name; }
                }

                // (Ferries removed — not a T2A thing. Cross-water trips go
                // through the moongate network or Recall.) A GATELESS
                // destination never takes the gate route — no exit lands
                // on its island, so the trip would churn gate-to-gate
                // forever; a bot that couldn't recall above falls through
                // to the salvage instead and goes somewhere reachable.
                // A red cannot step out of a public moongate and live, so
                // the gate network is not available to carry its trip. Fall
                // through to the salvage below instead.
                if (!RedTerritory.MayUseMoongates(bot))
                {
                    bestGate = null;
                }

                if (bestGate != null && !destGateless)
                {
                    Log(bot, $"Destination '{DestinationName}' unreachable by foot " +
                             $"(across water) — routing to moongate '{bestGateName}' " +
                             $"(wp '{bestGate}') to gate toward it");
                    // Become a moongate-bound bot: retarget the route AND the
                    // destination identity, so on arrival the Moongate step-
                    // through branch fires instead of a stale Healer/vendor
                    // handoff — but REMEMBER the real trip so the gate
                    // continues it instead of scattering the bot randomly.
                    _gateResumeDestination = DestinationName;
                    DestinationName = bestGateName;
                    _destType = DestinationType.Moongate;
                    routeTargetWaypoint = bestGate;
                    var gateObj = DestinationCatalog.GetByName(bestGateName);
                    _finalCoord = gateObj != null
                        ? (gateObj.ArrivalPoint ?? gateObj.Location)
                        : (Point3D?)null;
                    _plannedPath = graph.FindPath(nearest.Name, routeTargetWaypoint,
                        RedTerritory.RouteCost(bot));
                }
                else if (_planDepth == 0)
                {
                    // No reachable gate either — the BOT's side is the
                    // gateless one (a crawler that climbed out onto Dagger
                    // Isle, say). The earlier magic attempt may have
                    // declined by CHANCE; with no gate it's mandatory now —
                    // a bot holding a recall scroll doesn't wade home.
                    if (_finalCoord.HasValue &&
                        (!BotPartyManager.IsInParty(bot) || BotPartyManager.RecallsForParty(bot, DestinationName)) &&
                        MagicTravel.TryBeginTrip(
                            bot, DestinationName, _finalCoord.Value, _destType,
                            required: true))
                    {
                        _magicTravelPending = true;
                        StopStepTimer();
                        _plannedPath = new List<string>();
                        Log(bot, $"Stranded with no gate — recalling to '{DestinationName}'");
                        return;
                    }

                    // A hunt leader whose party is waiting on its Recall
                    // does not wander off to a shop when the cast can't
                    // start this moment (just fought, criminal, hands
                    // full): it holds still and tries again shortly.
                    if (BotPartyManager.RecallsForParty(bot, DestinationName))
                    {
                        Log(bot, $"can't recall to '{DestinationName}' right now — the party waits and tries again");
                        StopStepTimer();
                        _plannedPath = new List<string>();
                        _magicTravelPending = true;
                        var self = this;
                        var dest = DestinationName;
                        Timer.DelayCall(TimeSpan.FromSeconds(20), () =>
                        {
                            if (!bot.Deleted && bot.Alive && bot.Behavior == self &&
                                BotPartyManager.RecallsForParty(bot, dest))
                            {
                                bot.Behavior = new TravelerBehavior { DestinationName = dest };
                            }
                        });
                        return;
                    }

                    // Salvage 1: pick a destination we CAN walk to and
                    // re-plan toward that instead.
                    var salvage = PickReachableDestination(bot, nearest.Name);
                    if (salvage != null)
                    {
                        Log(bot, $"Destination '{DestinationName}' unreachable and no " +
                                 $"gate in reach — retargeting to reachable '{salvage}'");
                        DestinationName = salvage;
                        _gateResumeDestination = null;
                        _planDepth++;
                        PlanPath(bot);
                        _planDepth--;
                        return;
                    }

                    // Salvage 2: truly marooned (a waypoint pocket with no
                    // gate and no reachable destination — a data hole).
                    // Rescue-teleport to the nearest moongate and let the
                    // gate network carry the trip on; matches the existing
                    // LOST-rescue precedent above.
                    // Every public moongate stands in a guarded town, so a
                    // red rescued to one is dead on arrival. AvoidTowns alone
                    // was not enough: it is set by the PK patrol brain, and a
                    // bot that is simply a murderer never carries it.
                    var rescueGate = AvoidTowns || !RedTerritory.MayUseMoongates(bot)
                        ? PickWildRescueSpot(bot)
                        : NearestMoongate(bot);
                    if (rescueGate != null)
                    {
                        Log(bot, $"MAROONED — no reachable destination or gate from here; " +
                                 $"rescue-teleporting to moongate '{rescueGate.Name}'");
                        StuckTelemetry.Record(bot, "marooned_rescue",
                            $"toward '{DestinationName}' → {rescueGate.Name}");
                        _gateResumeDestination = DestinationName;
                        // On the floor, not the stored Z: Moongate 150 is
                        // stored at Z 0, under the floor of its dais, and
                        // a bot put there can't take a step.
                        var gateAt = rescueGate.ArrivalPoint ?? rescueGate.Location;
                        Walkable.TryFindSeedZ(bot.Map, gateAt.X, gateAt.Y, gateAt.Z, out var gateZ);
                        bot.MoveToWorld(new Point3D(gateAt.X, gateAt.Y, gateZ), bot.Map);
                        DestinationName = rescueGate.Name;
                        _planDepth++;
                        PlanPath(bot);
                        _planDepth--;
                        return;
                    }
                    // No moongates authored at all — fall through to the
                    // legacy empty-path handling below.
                }
            }

            // ----- long-haul gate shortcut --------------------------------
            // Even when a walking path EXISTS, a very long haul goes faster
            // through the moongate network: walk to the nearest reachable
            // gate, step through to the gate nearest the destination, and
            // walk the last stretch. Only taken when the two gate legs are
            // together much shorter than the direct walk.
            //
            // Never for a red. Every public gate stands in its own guard
            // zone, and this was the one gate route that forgot it: the
            // water reroute above and the rescues already keep reds off the
            // gates, but this branch swapped in a fresh path to the gate
            // AFTER the guard-crossing check had passed the old one. Any
            // long walk was an 80% roll to march straight into the watch.
            // The Compassion and Sacrifice reds' nearest gate is Minoc's, so
            // every few minutes one came up WP 1295 into WP 1296, the
            // dead-end waypoint inside the gate's guard square, from the
            // west, and died there. A player waiting at the gate got the
            // loot every time.
            if (_plannedPath != null && _plannedPath.Count > 0 &&
                _destType != DestinationType.Moongate &&
                _gateResumeDestination == null && _finalCoord.HasValue &&
                !AvoidTowns && RedTerritory.MayUseMoongates(bot) &&
                !BotPartyManager.IsInParty(bot)) // party leaders march on foot
            {
                int walkDist = Math.Max(Math.Abs(_finalCoord.Value.X - bot.X),
                                        Math.Abs(_finalCoord.Value.Y - bot.Y));
                if (walkDist >= GateShortcutMinDistance &&
                    Utility.RandomDouble() < GateShortcutChance)
                {
                    BotDestination entry = null, exit = null;
                    int entryDist = int.MaxValue, exitDist = int.MaxValue;
                    foreach (var mg in DestinationCatalog.All)
                    {
                        if (mg.Type != DestinationType.Moongate) continue;
                        if (string.IsNullOrEmpty(mg.NearestWaypoint)) continue;

                        int dDest = Math.Max(Math.Abs(mg.Location.X - _finalCoord.Value.X),
                                             Math.Abs(mg.Location.Y - _finalCoord.Value.Y));
                        if (dDest < exitDist)
                        {
                            exitDist = dDest;
                            exit = mg;
                        }

                        int dMe = Math.Max(Math.Abs(mg.Location.X - bot.X),
                                           Math.Abs(mg.Location.Y - bot.Y));
                        if (dMe < entryDist)
                        {
                            var gp = graph.FindPath(nearest.Name, mg.NearestWaypoint,
                                RedTerritory.RouteCost(bot));
                            if (gp != null && gp.Count > 0)
                            {
                                entryDist = dMe;
                                entry = mg;
                            }
                        }
                    }

                    if (entry != null && exit != null && entry != exit &&
                        entryDist + exitDist < walkDist / 2)
                    {
                        Log(bot, $"Long haul to '{DestinationName}' ({walkDist} tiles) — " +
                                 $"taking the moongate at '{entry.Name}' instead " +
                                 $"(gate legs {entryDist}+{exitDist} tiles)");
                        _gateResumeDestination = DestinationName;
                        DestinationName = entry.Name;
                        _destType = DestinationType.Moongate;
                        routeTargetWaypoint = entry.NearestWaypoint;
                        _finalCoord = entry.ArrivalPoint ?? entry.Location;
                        _plannedPath = graph.FindPath(nearest.Name, routeTargetWaypoint,
                            RedTerritory.RouteCost(bot));
                    }
                }
            }
            // Dungeon entrance: a normal destination the bot walks to, whose
            // arrival tile sits on a real in-game Teleporter. The bot walks
            // onto the pad and the GAME teleports it inside (no custom
            // teleport); DungeonEntryCheck then converts it to a crawler.
            _dungeonEntry        = false;
            _dungeonEntryArmed   = false;
            _dungeonEntryWalking = false;
            if ((_destType == DestinationType.DungeonEntrance ||
                 _destType == DestinationType.Dungeon) && _finalCoord.HasValue)
            {
                var de = DestinationCatalog.GetByName(DestinationName);
                if (de != null && !string.IsNullOrEmpty(de.Dungeon))
                {
                    _dungeonEntry     = true;
                    _dungeonEntryTile = _finalCoord.Value;
                }
            }

            _legIndex = 0;
            _planOrigin = bot.Location;
            _planMoveSequence = bot.WorldMoveSequence;
            // Fresh path, fresh best-distance tracker. NOTE: the stuck
            // cycle counter is deliberately NOT reset here; stuck recovery
            // ends every cycle in a repath that lands back in PlanPath, and
            // wiping the counter each time made the 3-cycle give-up
            // unreachable (bots paced forever at 'cycle 1/3'). It resets
            // only on REAL progress: a leg actually reached.
            _bestDistToLeg = int.MaxValue;

            // Roll a small offset for the final leg target so multiple
            // bots arriving at the same waypoint/destination don't pile
            // up on the same exact tile. -5..+5 in each axis keeps them
            // within an 11x11 cluster around the destination — enough
            // spread to visually distinguish individual bots while keeping
            // them recognizably "at the same place".
            _finalOffsetX = Utility.RandomMinMax(-5, 5);
            _finalOffsetY = Utility.RandomMinMax(-5, 5);

            // If we're already at the route's target node, mark arrived.
            // Also drift toward the destination coord if we're not on it
            // yet — same as the normal arrival flow.
            if (_plannedPath.Count == 0 ||
                (_plannedPath.Count == 1 && nearest.Name == routeTargetWaypoint &&
                 bot.InRange(nearest.Location, LegArrivalRange)))
            {
                _hasArrived = true;
                _arrivedAt  = Core.Now;
                Log(bot, $"Already at destination '{DestinationName}'");

                if (_finalCoord.HasValue &&
                    !bot.InRange(_finalCoord.Value, DriftArriveRange))
                {
                    BeginFinalApproach(bot);
                }
                else
                {
                    StopStepTimer();
                }
                return;
            }

            if (_plannedPath.Count == 0)
            {
                Log(bot, $"NO PATH from '{nearest.Name}' to '{routeTargetWaypoint}' (destination '{DestinationName}')");
            }
            else
            {
                Log(bot, $"Plan ({_plannedPath.Count} legs): {string.Join(" -> ", _plannedPath)}");
            }
        }

        // -------------------------------------------------------------------
        // PickReachableDestination — roll the class-weighted catalog a few
        // times and return the first candidate with a walkable path from
        // fromNode. Null if nothing reachable turned up (marooned).
        // -------------------------------------------------------------------
        private string PickReachableDestination(PlayerBot bot, string fromNode)
        {
            var graph = WaypointRegistry.Graph;

            for (int i = 0; i < 8; i++)
            {
                var cand = PickNewDestinationName(bot);
                if (string.IsNullOrEmpty(cand) ||
                    string.Equals(cand, DestinationName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string wp = null;
                var cObj = DestinationCatalog.GetByName(cand);
                if (cObj != null)
                {
                    wp = cObj.NearestWaypoint;
                    if (string.IsNullOrEmpty(wp) || graph.Get(wp) == null)
                    {
                        var n = graph.FindNearestNode(cObj.ArrivalPoint ?? cObj.Location);
                        wp = n?.Name;
                    }
                }
                else if (graph.Get(cand) != null)
                {
                    wp = cand;   // bare waypoint destination
                }

                if (wp == null) continue;

                var path = graph.FindPath(fromNode, wp,
                    RedTerritory.RouteCost(bot));
                // Walkable is not enough for a murderer: a road through a
                // town is a road to the gallows, and salvaging onto one just
                // repeats the block that sent us here.
                if (path != null && path.Count > 0 &&
                    !(RedTerritory.IsRed(bot) && RedTerritory.PathCrossesGuards(path)))
                {
                    return cand;
                }
            }

            return null;
        }

        // Nearest moongate destination by straight-line distance.
        // Reachability deliberately NOT required — this is the marooned
        // rescue, where nothing is reachable by definition.
        private static BotDestination NearestMoongate(PlayerBot bot)
        {
            BotDestination best = null;
            int bestDist = int.MaxValue;
            foreach (var mg in DestinationCatalog.All)
            {
                if (mg.Type != DestinationType.Moongate) continue;
                int d = Math.Max(Math.Abs(mg.Location.X - bot.X),
                                 Math.Abs(mg.Location.Y - bot.Y));
                if (d < bestDist)
                {
                    bestDist = d;
                    best = mg;
                }
            }
            return best;
        }

        // Track the last leg name we logged so we don't spam every tick.
        private string _lastLoggedLeg;

        // Long legs (> this many tiles) trigger running automatically.
        // Short hops between adjacent waypoints walk for a more natural
        // look. Retreating from combat always overrides to running.
        private const int RunThresholdTiles = 25;

        // -------------------------------------------------------------------
        // StartCurrentLeg — ensure PathFollower is targeted at the current
        // leg's waypoint and the step timer is running. Auto-picks walk vs
        // run based on the leg distance (longer legs run). Pass
        // forceRunning=true to override (used by combat retreat).
        // -------------------------------------------------------------------
        private void StartCurrentLeg(PlayerBot bot, bool forceRunning = false)
        {
            if (_plannedPath.Count == 0 || _legIndex >= _plannedPath.Count)
            {
                _hasArrived = true;
                _arrivedAt  = Core.Now;
                StopStepTimer();
                return;
            }

            var graph = WaypointRegistry.Graph;
            var node = graph.Get(_plannedPath[_legIndex]);
            if (node == null)
            {
                // Graph mutated — replan.
                PlanPath(bot);
                return;
            }

            // A delayed recall can land after a walking plan was made
            // at the old dungeon entrance. Re-anchor from the landing,
            // retaining the destination rather than walking back across
            // the mainland to reach the first waypoint of a stale plan.
            if (_legIndex == 0 && !OnGateRoute && bot.Map == Map.Felucca &&
                bot.X < 5120 && _planOrigin.X < 5120 && bot.WorldMoveSequence != _planMoveSequence &&
                !bot.InRange(_planOrigin, 120) && !bot.InRange(node.Location, 120))
            {
                Log(bot, $"Replanning first leg after relocation from {_planOrigin} to {bot.Location}");
                StopStepTimer();
                _lastProgressAt = Core.Now;
                _legAttempts = 0;
                PlanPath(bot);
                return;
            }

            // Arrival check is against the WAYPOINT location (with per-bot
            // offset on the final leg for visual spread). The destination
            // coord is intentionally NOT used for arrival — it's
            // informational only. See the long comment in StartCurrentLeg.
            bool isFinalLegCheck = _legIndex == _plannedPath.Count - 1;
            Point3D arrivalCheckLoc;
            if (isFinalLegCheck)
            {
                arrivalCheckLoc = new Point3D(
                    node.Location.X + _finalOffsetX,
                    node.Location.Y + _finalOffsetY,
                    node.Location.Z
                );
            }
            else
            {
                arrivalCheckLoc = node.Location;
            }

            // Per-node arrival tolerance: door/entrance waypoints with
            // ArrivalRange > 0 in JSON override the default (LegArrivalRange).
            // This lets us tighten tolerance on Z=27 doors etc. where the
            // bot must actually step onto the exact tile.
            //
            // FINAL leg gets a wider tolerance. Destinations are often
            // marked at a tile INSIDE a building (the shop center, the
            // vendor stand). A bot routing from the street can't reach
            // that exact tile through the wall; it would grind the outside
            // until v66's give-up abandoned the trip. So on the final leg
            // we accept "close enough" — being on the building's doorstep
            // counts as arrived. The visit behavior (Shopper, BankSitter)
            // can drift inside cosmetically from there.
            int effectiveRange = node.ArrivalRange > 0 ? node.ArrivalRange : LegArrivalRange;
            // ZONE-ENTRY ARRIVAL: if the destination has a painted Area
            // and the bot has physically stepped inside it mid-route, it is
            // THERE. Don't finish remaining legs, don't drift toward the
            // exact NPC coordinate behind the counter — a bank-bound bot
            // becomes a BankSitter the moment it walks into the bank.
            if (_finalCoord.HasValue)
            {
                var areaZone = ZoneRegistry.AreaForDestination(DestinationName, _finalCoord.Value);
                if (!GateApproach && areaZone != null && areaZone.Contains(bot.X, bot.Y))
                {
                    Log(bot, $"Entered '{areaZone.Name}' — arrived at '{DestinationName}'");
                    _hasArrived = true;
                    _arrivedAt  = Core.Now;
                    _isDrifting = false;
                    StopStepTimer();
                    return;
                }
            }

            if (isFinalLegCheck)
            {
                effectiveRange = Math.Max(effectiveRange, FinalLegArrivalRange);
            }

            if (bot.InRange(arrivalCheckLoc, effectiveRange))
            {
                Log(bot, $"Reached leg {_legIndex + 1}/{_plannedPath.Count}: {node.Name}");
                _legCyclesSpent = 0;   // real progress clears the stuck ladder
                _legIndex++;
                if (_legIndex >= _plannedPath.Count)
                {
                    _hasArrived = true;
                    _arrivedAt  = Core.Now;
                    Log(bot, $"ARRIVED at destination '{DestinationName}'");

                    // If we have a destination coord that's distinct from
                    // where we landed, drift toward it for a few seconds
                    // so the bot visibly walks into the shop / onto the
                    // exact destination tile. Purely cosmetic — arrival
                    // is already recorded. If drift can't reach, no harm.
                    if (_finalCoord.HasValue &&
                        !bot.InRange(_finalCoord.Value, DriftArriveRange))
                    {
                        BeginFinalApproach(bot);
                    }
                    else
                    {
                        StopStepTimer();
                    }
                    return;
                }
                node = graph.Get(_plannedPath[_legIndex]);
                if (node == null) { PlanPath(bot); return; }
            }

            // Decision ticks run during a leg too. Keep the search frontier,
            // confirmed steps and blocked edges until the plan actually changes.
            bool continuing = _walkingPlan == _plannedPath && _walkingIndex == _legIndex &&
                              _follower is ZoneFollower { Failed: false };
            ZoneFollower shortcut = null;
            if (_walkingPlan != _plannedPath) _lastWalkTile = null;
            if (!continuing && !AvoidTowns && !OnGateRoute && !_dungeonEntry &&
                ZoneNav.WantsZones(bot, UseZones))
            {
                shortcut = ZoneFollower.LookAhead(bot, graph, _plannedPath, _legIndex, LegArrivalRange,
                    out int target, _lastWalkTile);
                if (shortcut != null)
                {
                    var next = graph.Get(_plannedPath[target]);
                    Log(bot, $"Zone walk past {node.Name} to {next.Name} from {bot.Location} (skipped {target - _legIndex})");
                    node = next;
                    _legIndex = target;
                }
            }

            // Compute leg distance — used for both the log message and the
            // walk/run decision.
            int dx = bot.X - node.Location.X;
            int dy = bot.Y - node.Location.Y;
            int dist = (int)Math.Sqrt(dx * dx + dy * dy);

            // Run when: forced (e.g. combat retreat), or the leg is long
            // enough that walking would feel tedious. Short hops keep
            // walking for a more natural look.
            bool running = forceRunning || dist > RunThresholdTiles;
            if (continuing)
            {
                EnsureStepTimer(bot, running);
                return;
            }
            _walkingPlan = _plannedPath;
            _walkingIndex = _legIndex;

            // Log when we actually start a new leg (not every tick).
            if (_lastLoggedLeg != node.Name)
            {
                string mode = running ? "Running" : "Walking";
                Log(bot, $"{mode} leg {_legIndex + 1}/{_plannedPath.Count}: {node.Name} ({dist} tiles away)");
                _lastLoggedLeg = node.Name;
                // Reset best-distance tracker for the new leg.
                _bestDistToLeg = int.MaxValue;
                // Crossing into a new leg means the previous leg's
                // troubles are behind us — start the cycle counter fresh.
                _legCyclesSpent = 0;
            }

            // Target this leg's waypoint with PathFollower.
            //
            // IMPORTANT: even on the FINAL leg, we target the waypoint
            // location (with per-bot offset for spread), NOT the destination
            // coord. The destination is where the bot conceptually "wants
            // to go" but the waypoint is the actual physical reachable
            // tile. Pathfinding directly to destination coords frequently
            // fails because destinations are often interior tiles (Z=27
            // for shop upstairs, behind doors, etc) that A* can't reach
            // from a street tile. The waypoint should always be a known-
            // walkable position that bots actually reach.
            //
            // The destination's NearestWaypoint should be placed AT or
            // very near the destination's accessible entrance so a bot
            // standing on the waypoint LOOKS LIKE they arrived at the
            // destination.
            Point3D legTarget = new Point3D(
                node.Location.X + (_legIndex == _plannedPath.Count - 1 ? _finalOffsetX : 0),
                node.Location.Y + (_legIndex == _plannedPath.Count - 1 ? _finalOffsetY : 0),
                node.Location.Z
            );
            if (shortcut == null && _legIndex > 0 && _legIndex + 1 < _plannedPath.Count &&
                !AvoidTowns && !OnGateRoute && !_dungeonEntry && node.ArrivalRange == 0 &&
                node.Name.StartsWith("WP ", StringComparison.Ordinal) && ZoneNav.WantsZones(bot, UseZones))
                shortcut = ZoneFollower.TryOpenGround(bot, legTarget, LegArrivalRange, _lastWalkTile);
            _follower = _exitTiles != null && _legIndex == 0 && node.Name == _exitNode
                ? new ExitPathFollower(bot, _exitTiles, legTarget)
                : shortcut ?? LegFollowers.Create(bot, legTarget, UseZones);
            if (_follower is ZoneFollower walker && OnGateRoute)
                walker.PlanLocalApproach();
            // A short leg without a clear line can run into a dead end before
            // steering discovers the obstacle. Plan from the junction instead.
            if (_follower is ZoneFollower local && !OnGateRoute &&
                !AvoidTowns && !_dungeonEntry && _legIndex > 0 && bot.X < 5120 &&
                ZoneFollower.Ordinary(node) && LegArrivalRange >= 2)
            {
                if (shortcut == null) local.PlanOutdoorApproach(_lastWalkTile);
                var onward = _legIndex + 1 < _plannedPath.Count ? graph.Get(_plannedPath[_legIndex + 1]) : null;
                if (ZoneFollower.Ordinary(onward)) local.PreviewExit(onward.Location);
            }
            // Carry heading along named roads and the overland portion
            // of an entrance trip. Leave the first leg to the normal
            // building exit logic. Retain every target on these legs.
            else if (_legIndex > 0 && _follower is ZoneFollower approach && !OnGateRoute && !AvoidTowns &&
                bot.X < 5120 && legTarget.X < 5120 && node.ArrivalRange == 0 &&
                LegArrivalRange >= 2 && (!_dungeonEntry || _legIndex + 1 < _plannedPath.Count) &&
                ZoneRegistry.MeshZoneAt(bot.Location)?.IsWalk == true &&
                ZoneRegistry.MeshZoneAt(legTarget)?.IsWalk == true)
                approach.PlanOutdoorApproach(_lastWalkTile);
            EnsureStepTimer(bot, running);
        }

        // -------------------------------------------------------------------
        // Post-arrival drift
        //
        // After the bot reaches its final waypoint and marks arrived, drift
        // walks them the last few tiles toward the actual destination coord.
        // For shop destinations this means stepping into the building from
        // the door waypoint.
        //
        // _hasArrived is ALREADY true when drift starts — so the lifecycle
        // is happy regardless of whether the bot makes it the last few
        // tiles. Drift is a pure visual flourish.
        //
        // Ends when: within DriftArriveRange of destination, OR 6 seconds
        // total elapsed, OR 3 seconds without progress (likely wedged).
        // -------------------------------------------------------------------
        // Try field-based final approach first; fall back to drift.
        // Called wherever the bot used to StartDrift directly.
        private void BeginFinalApproach(PlayerBot bot)
        {
            // Dungeon entrances don't drift to "near" the coord — they must
            // step exactly ONTO the teleporter pad. WalkOntoEntrance (driven
            // from the arrived branch in Tick) handles that; don't start the
            // ordinary drift/field approach here.
            if (_dungeonEntry) { StopStepTimer(); return; }

            if (!_finalCoord.HasValue) { StopStepTimer(); return; }

            // A drawn Area with a zone-walking bot: drift, so the zone
            // walker routes through the doorway link and the bot ends up
            // INSIDE the shop. The distance field aims at the coordinate
            // and stopped bots on the doorstep, outside the polygon.
            if (GateApproach && ZoneNav.WantsZones(bot, UseZones) &&
                ZoneNav.CoversBoth(bot.Map, bot.Location, _finalCoord.Value))
            {
                StartDrift(bot);
                return;
            }
            var drawn = ZoneRegistry.AreaForDestination(DestinationName, _finalCoord.Value);
            if (drawn != null && drawn.IsMesh && !drawn.Contains(bot.X, bot.Y) &&
                ZoneNav.WantsZones(bot, UseZones) && ZoneRegistry.MeshZoneAt(bot.Location) != null)
            {
                StartDrift(bot);
                return;
            }

            var field = DestinationFieldCache.Get(DestinationName);
            if (field != null && field.Covers(bot.X, bot.Y))
            {
                _isApproaching = true;
                _isDrifting = false;
                EnsureStepTimer(bot, running: false);
                Log(bot, "Final approach via distance field");
                return;
            }
            // No field / not in coverage — use the legacy drift.
            StartDrift(bot);
        }

        private void StartDrift(PlayerBot bot)
        {
            if (!_finalCoord.HasValue) { StopStepTimer(); return; }

            _isDrifting = true;
            _driftStartedAt = Core.Now;
            _driftLastProgress = Core.Now;
            int dx = bot.X - _finalCoord.Value.X;
            int dy = bot.Y - _finalCoord.Value.Y;
            _driftBestDist = (int)Math.Sqrt(dx * dx + dy * dy);

            // Two-stage goal: if a portal serves this area and we haven't
            // reached it yet, aim at the PORTAL first so A* heads for the
            // doorway gap; once we're at/through it, aim at the area CENTER
            // so we walk on inside. The portal is a threshold to pass
            // through — arrival only fires INSIDE the area (see ZoneArrival).
            Point3D driftGoal = _finalCoord.Value;
            var areaZone = ZoneRegistry.AreaForDestination(DestinationName, _finalCoord.Value);
            if (!GateApproach && areaZone != null)
            {
                driftGoal = new Point3D(areaZone.CenterX, areaZone.CenterY, _finalCoord.Value.Z);
                var portal = ZoneRegistry.NearestPortalTo(_finalCoord.Value, 20);
                if (portal != null && !areaZone.Contains(bot.X, bot.Y))
                {
                    int toPortal = System.Math.Max(System.Math.Abs(bot.X - portal.CenterX),
                                                   System.Math.Abs(bot.Y - portal.CenterY));
                    if (toPortal > 1)
                        driftGoal = new Point3D(portal.CenterX, portal.CenterY, _finalCoord.Value.Z);
                }
            }
            _follower = LegFollowers.Create(bot, driftGoal, UseZones);
            if (GateApproach && _follower is ZoneFollower walker)
                walker.PlanLocalApproach();
            EnsureStepTimer(bot, running: false);  // walk into shops, don't run
            Log(bot, $"Drifting toward destination coord ({_driftBestDist} tiles)");
        }

        private void TickDrift(PlayerBot bot)
        {
            if (!_finalCoord.HasValue) { EndDrift(bot, "no coord"); return; }

            // Painted area? Walk WELL INSIDE before stopping — don't end
            // the moment the polygon edge is touched (that left bots loitering
            // at the threshold). Keep drifting toward the area center; end
            // only when close to center. If the follower stalls inside the
            // area, the stuck/timeout paths below still end it gracefully,
            // and arrival accepts anywhere inside.
            var az = ZoneRegistry.AreaForDestination(DestinationName, _finalCoord.Value);
            if (!GateApproach && az != null && az.Contains(bot.X, bot.Y))
            {
                int cdx = bot.X - az.CenterX, cdy = bot.Y - az.CenterY;
                int cdist = System.Math.Max(System.Math.Abs(cdx), System.Math.Abs(cdy));
                if (cdist <= 2) { EndDrift(bot, "well inside the area"); return; }
                // inside but not yet central — let the follower keep walking
                // toward center; refresh progress so it isn't called "stuck"
                // merely for being inside.
                _driftLastProgress = Core.Now;
            }

            // Close enough?
            int dx = bot.X - _finalCoord.Value.X;
            int dy = bot.Y - _finalCoord.Value.Y;
            int dist = (int)Math.Sqrt(dx * dx + dy * dy);
            if (dist <= DriftArriveRange)
            {
                EndDrift(bot, "reached coord");
                return;
            }

            // Timed out?
            if (Core.Now - _driftStartedAt > DriftMaxDuration)
            {
                EndDrift(bot, "timeout");
                return;
            }

            // Stuck (no closer-progress in N seconds)?
            if (dist < _driftBestDist)
            {
                _driftBestDist = dist;
                _driftLastProgress = Core.Now;
            }
            else if (Core.Now - _driftLastProgress > (GateApproach ? TimeSpan.FromSeconds(8) : DriftStuckTimeout))
            {
                EndDrift(bot, "stuck");
                return;
            }
            // Otherwise the existing step timer keeps walking via
            // _follower toward _finalCoord. No action needed here.
        }

        private void EndDrift(PlayerBot bot, string reason)
        {
            _isDrifting = false;
            StopStepTimer();
            Log(bot, $"Drift ended ({reason})");
        }

        // -------------------------------------------------------------------
        // Arrival
        //
        // When a bot reaches its destination, the FIRST tick after arrival
        // rolls a chance to HAND OFF to a behavior that matches the place:
        //
        //   Bank      -> chance to become a BankSitter (stands, chats)
        //   Graveyard -> chance to become an Adventurer (fights the undead)
        //
        // A handoff behavior is a TIMED VISIT (VisitExpiresAt set 5-15 min
        // out) — when the visit ends, the behavior returns the bot to
        // traveling automatically.
        //
        // If no handoff is rolled (or the destination type has no handoff
        // yet — vendors, taverns), the bot does the light "arrival
        // activity": destination-appropriate chatter and idle turning, for
        // the linger window, then moves on.
        //
        // Arrival styles still apply for the no-handoff path:
        //   Linger — light activity 60-120s, then new destination.
        //   Wait   — light activity 3-6 min, then new destination.
        //   Wander — leave again immediately.
        // -------------------------------------------------------------------
        private void HandleArrival(PlayerBot bot)
        {
            // A ghost completing its walk to a healer/shrine: resurrect
            // here and start the corpse run. (Only the death flow ever
            // creates a dead Traveler.)
            if (!bot.Alive)
            {
                StopStepTimer();
                BotDeathManager.OnTravelerArrival(bot);
                return;
            }

            // A moongate trip is scheduled — MoongateTravel will teleport
            // the bot and swap its behavior shortly. Do nothing until then;
            // any movement here could carry the bot off the gate.
            if (_moongateTripPending)
            {
                StopStepTimer();
                return;
            }

            // First tick after arriving: roll the handoff decision once —
            // but WAIT for the final-approach drift to finish first. The
            // handoff gates measure distance to the destination coord, and
            // the drift is what closes that distance; rolling at the street
            // waypoint (pre-drift) made the gates reject nearly everyone.
            if (!_handoffRolled)
            {
                if (_isDrifting)
                {
                    return;   // drift timer is walking us in; roll when done
                }
                _handoffRolled = true;

                // End of the road on a corpse run, and the body is still out
                // of sight of it. Walk straight there. It used to travel on
                // to somewhere else, unarmed, until the body rotted.
                if (bot.CorpseRunPending && bot.Behavior == this)
                {
                    StopStepTimer();
                    bot.Behavior = new CorpseReclaimBehavior();
                    return;
                }
                // Handoffs only when this Traveler IS the bot's active
                // behavior. An INTERNAL traveler (PKBehavior's patrol
                // drives one) must never swap the bot's brain — a red
                // arriving at a graveyard was retiring into a friendly
                // Adventurer, and a dig-site arrival made it a treasure
                // hunter mid-prowl.
                if (bot.Behavior == this && TryHandoffToDestinationBehavior(bot))
                {
                    // Behavior swapped — THIS Traveler is detached. Stop.
                    return;
                }

                // No handoff. For destinations where loitering as a
                // Traveler is wrong (dangerous areas, vendor shops),
                // leave immediately and pick another destination instead
                // of standing around doing nothing.
                if (IsLeaveImmediately(_destType))
                {
                    Log(bot, $"Not handing off at '{DestinationName}' " +
                             $"({_destType}) — leaving immediately");
                    PickNewDestination(bot);
                    return;
                }
            }

            switch (Arrival)
            {
                case ArrivalStyle.Linger:
                    var linger = TimeSpan.FromSeconds(Utility.RandomMinMax(180, 360));
                    if (Core.Now - _arrivedAt > linger)
                    {
                        PickNewDestination(bot);
                    }
                    else
                    {
                        DoArrivalActivity(bot);
                    }
                    break;

                case ArrivalStyle.Wait:
                    // "Indefinitely until the lifecycle moves it" in
                    // practice parked 40% of arrivals at '· arriving' for
                    // entire sessions — the status page read as a stuck-bot
                    // epidemic. Wait is now just a LONG linger.
                    var wait = TimeSpan.FromSeconds(Utility.RandomMinMax(360, 720));
                    if (Core.Now - _arrivedAt > wait)
                    {
                        PickNewDestination(bot);
                    }
                    else
                    {
                        DoArrivalActivity(bot);
                    }
                    break;

                case ArrivalStyle.Wander:
                    PickNewDestination(bot);
                    break;
            }
        }

        // Destinations where a bot that DOESN'T commit to a handoff
        // should leave immediately rather than loiter as a Traveler.
        // Two kinds:
        //   - Dangerous (graveyard, dungeon): standing as a Traveler
        //     means getting chewed on by monsters.
        //   - Vendor shops: a Traveler standing at the smith doing
        //     nothing makes no sense — they came to shop or they didn't,
        //     and if they didn't, they shouldn't be here.
        private static bool IsLeaveImmediately(DestinationType type)
        {
            return type == DestinationType.Graveyard
                || type == DestinationType.AdventureArea
                || type == DestinationType.Home
                || type == DestinationType.Architect
                || type == DestinationType.HouseShop
                || type == DestinationType.Dungeon
                || type == DestinationType.Landmark     // came to look; short of it, move on
                || type == DestinationType.GatherSpot   // wilderness work site — nothing to loiter for
                || type == DestinationType.MiningSpot
                || type == DestinationType.LumberSpot
                || type == DestinationType.TreasureSite // dig site — dig or leave
                || type == DestinationType.VendorSmith
                || type == DestinationType.VendorMage
                || type == DestinationType.VendorTailor
                || type == DestinationType.VendorCarpenter
                || type == DestinationType.VendorBowyer
                || type == DestinationType.VendorAlchemist
                || type == DestinationType.VendorWeaponer
                || type == DestinationType.VendorTavern
                || type == DestinationType.VendorProvisioner;
        }

        // Roll whether to hand off to a destination-appropriate behavior.
        // Returns true if a handoff happened (bot.Behavior was swapped —
        // caller must return immediately).
        //
        // Only Bank and Graveyard have handoffs wired up so far. Other
        // types (vendors, taverns) fall through to the light arrival
        // activity until their dedicated behaviors are built.
        // Zone-aware arrival: a painted Area outline defines the place.
        // Inside it = arrived. Standing at a portal that serves it = arrived
        // (the doorstep, for doored buildings Travelers can't enter — the
        // visit behavior crosses the threshold). No zone painted = fall
        // back to the plain distance gate, so unpainted destinations keep
        // working exactly as before.
// PURE ZONE ARRIVAL: a painted Area defines the place. Inside it,
// or standing at a portal that serves it (doorstep for doored
// buildings), counts as arrived. NO Area painted = NOT arrived for
// handoff purposes — the destination point is only a routing guide
// now and has no bearing on becoming a Shopper/BankSitter.
        // Choose a route waypoint for an arrival spot: the spot's listed
        // waypoint whose graph node is nearest the spot. Returns null if the
        // spot lists none that exist (caller falls back to dynamic nearest).
        private string BestWaypointForSpot(ArrivalSpot spot)
        {
            if (spot == null || spot.Waypoints == null) return null;
            var graph = WaypointRegistry.Graph;
            if (graph == null) return null;
            string best = null; int bd = int.MaxValue;
            foreach (var wn in spot.Waypoints)
            {
                var node = graph.Get(wn);
                if (node == null) continue;
                int d = Math.Max(Math.Abs(node.Location.X - spot.Point.X),
                                 Math.Abs(node.Location.Y - spot.Point.Y));
                if (d < bd) { bd = d; best = wn; }
            }
            return best;
        }

        // Apply a picked arrival spot to the current route state. Sets
        // _finalCoord to the spot and returns the chosen route waypoint
        // (best of the spot's options), or null to use the existing target.
        private string ApplyArrival(BotDestination destObj)
        {
            var spot = destObj.PickArrival();
            if (spot == null) return null;
            _finalCoord = spot.Point;
            return BestWaypointForSpot(spot);
        }



// Outside a drawn shop floor but close to it: the trip ends on the street
// or at the closed door, and a Traveler does not open doors. The Shopper
// does, and is handed the shop's floor to walk in to.
private bool ShopDoorstepArrival(PlayerBot bot)
{
    if (!_finalCoord.HasValue)
    {
        return false;
    }
    var area = ZoneRegistry.AreaForDestination(DestinationName, _finalCoord.Value);
    return area != null &&
        bot.X >= area.MinX - 15 && bot.X <= area.MaxX + 15 &&
        bot.Y >= area.MinY - 15 && bot.Y <= area.MaxY + 15;
}

// A shop nobody has drawn a floor for: ZoneArrival never says yes there,
// and the bot used to turn round at the door, pick somewhere new and often
// Recall straight off. Within a few tiles of the shop is arrival enough; the
// Shopper stands and browses and buys from the vendor nearest it.
private bool UndrawnShopArrival(PlayerBot bot)
{
    if (!_finalCoord.HasValue || ZoneRegistry.AreaForDestination(DestinationName, _finalCoord.Value) != null)
    {
        return false;
    }
    var dObj = DestinationCatalog.GetByName(DestinationName);
    if (dObj != null && dObj.ArrivalPoint.HasValue)
    {
        return false;
    }
    return bot.InRange(_finalCoord.Value, 8);
}

private bool ZoneArrival(PlayerBot bot, int fallbackRange)
{
    if (!_finalCoord.HasValue) return false;

    var zone = ZoneRegistry.AreaForDestination(DestinationName, _finalCoord.Value);
    // Standing inside the drawn floor is arrival, whatever the arrival
    // spot says: the zone walker brings bots in through the door and
    // leaves them well inside, often more than 3 tiles from the spot.
    if (zone != null && zone.Contains(bot.X, bot.Y)) return true;

    // Arrival-point destinations: reaching the placed arrival tile IS
    // arrival — no painted area required (the go-to-a-spot path).
    var dObj = DestinationCatalog.GetByName(DestinationName);
    if (dObj != null && dObj.ArrivalPoint.HasValue)
        return bot.InRange(dObj.ArrivalPoint.Value, 3);  // ArrivalPoint reached = arrived
    if (zone == null) return false;            // unpainted: never hand off
    // Arrival = INSIDE the area only. The portal is a threshold to pass
    // THROUGH on the way in, never a place to stop and hand off — that
    // made bots turn into Shoppers standing on the portal tile.
    if (zone.Contains(bot.X, bot.Y)) return true;
    return false;
}

        private bool TryHandoffToDestinationBehavior(PlayerBot bot)
        {
            // A house, a building plot or an Architect: BotHomes sent this
            // bot here and takes it from the front step.
            if (_destType is DestinationType.Home or DestinationType.Architect)
            {
                return BotHomes.OnArrived(bot, DestinationName);
            }
            // A shop owner on a stock run, at the NPC shop it came to buy from.
            if (BotVendorHouses.OnArrivedAt(bot, DestinationName))
            {
                return true;
            }
            // A player vendor's house: up to the vendor to shop.
            if (_destType == DestinationType.HouseShop)
            {
                return BotHouseShopping.OnArrived(bot, DestinationName);
            }

            // Moongate: a bot arriving at a moongate has a chance to step
            // through it and emerge at a random other moongate — this is
            // how bots spread between cities. Handled before the switch
            // because it's not a behavior-registry handoff; MoongateTravel
            // teleports the bot and attaches a fresh Traveler itself.
            if (_destType == DestinationType.Moongate)
            {
                // A bot that was ROUTED here to continue a longer trip
                // (island escape, long-haul shortcut) ALWAYS steps through
                // — the gate is the whole reason it came. A bot that
                // picked the gate as a destination in its own right
                // usually steps through, sometimes just has a look.
                double useChance = _gateResumeDestination != null ? 1.0 : 0.80;
                if (Utility.RandomDouble() < useChance)
                {
                    if (MoongateTravel.BeginTrip(bot, DestinationName,
                            _gateResumeDestination))
                    {
                        Log(bot, $"Stepping through the moongate at " +
                                 $"'{DestinationName}'" +
                                 (_gateResumeDestination != null
                                     ? $" toward '{_gateResumeDestination}'"
                                     : ""));
                        // BeginTrip teleports + swaps behavior after a
                        // short delay. Until then, freeze this Traveler so
                        // it doesn't walk the bot off the gate.
                        _moongateTripPending = true;
                        return true;
                    }
                }

                // Gate travel couldn't start (single-gate world). A routed
                // bot must not camp a gate that goes nowhere — drop the
                // resume and start a fresh trip instead.
                if (_gateResumeDestination != null)
                {
                    Log(bot, $"Moongate at '{DestinationName}' goes nowhere — " +
                             $"abandoning trip to '{_gateResumeDestination}'");
                    _gateResumeDestination = null;
                    PickNewDestination(bot);
                    return true;
                }

                // Didn't roll the chance, or only one gate exists — fall
                // through; the bot just lingers at the gate like any other
                // non-handoff destination.
                return false;
            }

            // (Ferry boarding removed — docks are just piers now: fisherman
            // stations and scenery, exactly what a T2A dock was.)

            // Stables: the pack animal's anchor. A gatherer passing
            // through on the way to a shift leads its beast out and walks
            // on; one returning from a delivery stables the beast here.
            if (_destType == DestinationType.Stables)
            {
                if (_stableDropoff)
                {
                    _stableDropoff = false;
                    if (bot.PackAnimal is { Deleted: false } dropBeast)
                    {
                        // The era ritual, commands only — park the beast,
                        // then say it to the stablemaster. It stands
                        // through the exchange and goes into the pens.
                        BotScene.Play(
                            (0.0, bot, $"{dropBeast.Name} stay"),
                            (1.8, bot, "vendor stable"));
                        Timer.DelayCall(TimeSpan.FromSeconds(3.0),
                            () => BotPackAnimals.Release(bot));
                        Log(bot, "Pack animal stabled after the haul");
                    }
                    // fall through — linger at the stables like any stop
                }

                // Tamers live at the stables counter. FIRST priority is the
                // FIGHTING pet: a petless tamer claims it here whether this
                // stop was a deliberate detour or a passing visit — recall
                // and gate hops attach fresh Travelers and can strand the
                // detour's resume state, so the counter itself is the
                // source of truth. Otherwise the old horse ritual rolls.
                if (bot.Class == BotClass.Tamer && !_stableDropoff)
                {
                    if (bot.CombatPet is not { Deleted: false, Alive: true } &&
                        bot.Skills[SkillName.AnimalTaming].Base >= 50.0)
                    {
                        BotScene.Play((0.0, bot, "vendor claim"));
                        Timer.DelayCall(TimeSpan.FromSeconds(1.8), () =>
                        {
                            if (!bot.Deleted && bot.Alive)
                            {
                                BotCombatPets.ClaimAt(bot);
                            }
                        });
                    }
                    else if (_stablePickupResume == null &&
                             bot.Mounted && Utility.RandomDouble() < 0.40)
                    {
                        BotScene.Play((0.0, bot, "vendor stable"));
                        Timer.DelayCall(TimeSpan.FromSeconds(1.8),
                            () => BotMountHelper.DismountAndDelete(bot));
                    }
                    else if (_stablePickupResume == null &&
                             !bot.Mounted && Utility.RandomDouble() < 0.60)
                    {
                        BotScene.Play((0.0, bot, "vendor claim"));
                        Timer.DelayCall(TimeSpan.FromSeconds(1.8),
                            () => BotMountHelper.TryMountRandom(bot));
                    }
                }

                if (_stablePickupResume != null)
                {
                    var resume = _stablePickupResume;
                    _stablePickupResume = null;
                    if (DestinationCatalog.GetByName(resume) != null)
                    {
                        // Say it to the stablemaster FIRST — the beast
                        // comes out of the pens and the follow order
                        // ("Bessie follow me" / "all follow me") lands
                        // right after. Tamers claim their fighting pet;
                        // gatherers their pack animal.
                        BotScene.Play((0.0, bot, "vendor claim"));
                        bool inTow = bot.Class == BotClass.Tamer
                            ? BotCombatPets.ClaimAt(bot) != null
                            : BotPackAnimals.SpawnFor(bot) != null;
                        if (inTow)
                        {
                            Log(bot, $"Beast in tow — on to '{resume}'");
                            _forcedNextDestination = resume;
                            PickNewDestination(bot);
                            return true; // trip continues; no visit at the stables
                        }
                    }
                    // beast or site fell through — carry on as a normal stop
                }
            }

            // Dungeon entrances are no longer handled here. A dungeon entrance
            // is an ordinary destination whose arrival tile sits on a real
            // teleporter; the bot walks onto it, the game teleports it inside,
            // and DungeonEntryCheck converts it to a crawler. There is no
            // custom teleport/freeze to roll for at arrival.

            string targetBehavior = null;
            double chance = 0.0;
            int visitMinMinutes = 5;
            int visitMaxMinutes = 15;

            // Artisan at its own station: a Smith/Tailor/Fisherman that has
            // arrived at the destination type it works (Smith->Forge,
            // Tailor->VendorTailor, Fisherman->Dock) settles in to "work"
            // there. High chance and a long visit — an artisan stays at its
            // station, it doesn't just pass through. Only the matching class
            // converts, so a fisherman never "works" a forge and nobody but
            // an artisan ever becomes a crafter. Set the handoff variables
            // and let the shared build block below construct the behavior.
            // A loaded gatherer arriving in town: deliver the haul first
            // (scene at a crafter if one's working nearby, else a bank
            // deposit) — then fall through to the ordinary handoff rolls.
            if (bot.HaulPending && BotClassHelper.IsGatherer(bot.Class) &&
                _destType is DestinationType.Bank or DestinationType.Forge
                          or DestinationType.VendorSmith
                          or DestinationType.VendorCarpenter)
            {
                BotEconomy.DeliverMaterials(bot, _destType);

                // The unloaded beast goes back where it lives: walk it to
                // the stables and put it away. Only when no stables is in
                // reach does it get turned loose offscreen like before.
                if (bot.PackAnimal is { Deleted: false } beast)
                {
                    var stables = NearestStables(bot.Location, StablesMaxDetour);
                    if (stables != null)
                    {
                        _stableDropoff = true;
                        Log(bot, $"Leading the pack animal back to '{stables.Name}'");
                        _forcedNextDestination = stables.Name;
                        PickNewDestination(bot);
                        return true; // the walk to the stables is the next trip
                    }

                    bot.PackAnimal = null;
                    Timer.DelayCall(TimeSpan.FromSeconds(8), () =>
                    {
                        if (!beast.Deleted)
                        {
                            beast.Delete();
                        }
                    });
                }
            }

            // The PK patrol handles its own supply stops without changing brains.
            if (!Subordinate)
            {
                BotSupplies.TryRestockAtArrival(bot, DestinationCatalog.GetByName(DestinationName));
            }

            // A dig site is a destination for two different reasons, and
            // only one of them ends in a shovel.
            //
            // The treasure-hunt manager sends a hunter here holding a map
            // (weight 0 in the roll, so nobody arrives by accident) — that
            // one digs. But PickWildRescueSpot ALSO hands out dig sites as
            // hideouts to town-avoiding outlaws, and a blanket handoff put
            // every one of those on a shovel too: a full guardian pack per
            // arrival, outside the manager's cadence and its cap of two.
            // Six hunts landed on one site inside seven minutes that way.
            // The map in the pack is what tells the two apart.
            if (_destType == DestinationType.TreasureSite &&
                BotTreasureHunts.FindCarriedMap(bot) != null)
            {
                targetBehavior  = "TreasureHunter";
                chance          = 1.0;
                visitMinMinutes = 10;
                visitMaxMinutes = 12; // the behavior restamps its own window
            }
            // A gatherer arriving at a wilderness work site clocks in.
            // (Typed sites only ever attract their own class — the weight
            // table zeroes the cross-class roll.)
            //
            // The last-leg drift is short and a wilderness waypoint sits on
            // the road, so this handoff routinely fires OUTSIDE the painted
            // site. That's fine — GathererBehavior walks itself in and swings
            // nothing until it's inside — but a bot that stopped half a map
            // away was never really routed here, so it doesn't clock in.
            else if (BotClassHelper.IsGatherer(bot.Class) &&
                _destType is DestinationType.GatherSpot or DestinationType.MiningSpot
                          or DestinationType.LumberSpot)
            {
                var site = ZoneRegistry.AreaForDestination(
                    DestinationName, _finalCoord ?? bot.Location);
                if (site != null && !site.Contains(bot.X, bot.Y) &&
                    !bot.InRange(new Point3D(site.CenterX, site.CenterY, bot.Z), GatherWalkInRange))
                {
                    Log(bot, $"No Gatherer handoff at '{DestinationName}' — stopped " +
                             $"outside the site and too far to walk in");
                    return false;
                }
                targetBehavior  = "Gatherer";
                chance          = 0.95;
                visitMinMinutes = 4;
                visitMaxMinutes = 8;
            }
            else if (BotClassHelper.IsArtisan(bot.Class) &&
                BotClassHelper.StationFor(bot.Class) == _destType)
            {
                targetBehavior  = "Crafter";
                chance          = 0.95;
                // Crafters live at their station — they don't "visit" it,
                // they work there. Long sessions (3-6 hours of in-game
                // time) so a crafter is at the forge / dock / vendor for
                // the overwhelming majority of their life, and only
                // briefly elsewhere (bank/shop errands between bouts).
                // The visit eventually expires, the bot picks a short
                // destination, then a fresh roll usually sends them back
                // to their station — netting ~90% station time as
                // requested.
                visitMinMinutes = 180;
                visitMaxMinutes = 360;
            }
            // A thief arriving anywhere people stand around with full packs
            // goes to work. Banks, taverns and inns are the beats; a shop
            // doorstep or the healer will do. Same arrival test as the bank
            // sitter, so a thief that stopped down the street does not work
            // the cobblestones.
            else if (bot.Class == BotClass.Thief &&
                     _destType is DestinationType.Bank or DestinationType.Tavern
                               or DestinationType.Inn or DestinationType.Healer
                               or DestinationType.Moongate
                               or DestinationType.VendorMage or DestinationType.VendorProvisioner
                               or DestinationType.VendorSmith or DestinationType.VendorTailor &&
                     ZoneArrival(bot, 15))
            {
                targetBehavior  = "Thief";
                // Carrying a take: the bank is the point of the trip.
                chance          = ThiefBehavior.HasHaul(bot) ? 1.0 : 0.85;
                visitMinMinutes = 8;
                visitMaxMinutes = 20;
            }
            else
            {
                switch (_destType)
                {
                case DestinationType.Bank:
                    // Only genuine bank-reachers sit. A bot that "arrived"
                    // via a waypoint gap 20 tiles down the street must not
                    // become a BankSitter on the cobblestones.
                    if (!ZoneArrival(bot, 15))
                    {
                        Log(bot, $"No BankSitter handoff at '{DestinationName}' — " +
                                 $"{(_finalCoord.HasValue ? bot.GetDistanceToSqrt(_finalCoord.Value).ToString("0") : "?")} tiles from the bank proper");
                        return false;
                    }
                    // Mostly ordinary sitters, but every bank develops its
                    // street life: the beggar and the lost newbie (IDEAS
                    // 1.5) are rare arrival outcomes of the same roll.
                    double who = Utility.RandomDouble();
                    targetBehavior = who < 0.08 ? "Beggar"
                                   : who < 0.15 ? "Newbie"
                                   : "BankSitter";
                    chance = 0.60;  // plenty pass through, more stay a while
                    break;

                case DestinationType.Graveyard:
                    targetBehavior = "Adventurer";
                    chance = 0.75;  // you go to a graveyard to fight
                    break;

                case DestinationType.Landmark:
                    // Come to see it: a stroll around, then on. Only at the
                    // landmark itself: a walk that stalled across the moat
                    // from Blackthorn's castle used to start the visit on
                    // the far shore.
                    if (!ZoneArrival(bot, 15) &&
                        !(_finalCoord.HasValue && bot.InRange(_finalCoord.Value, 6)))
                    {
                        Log(bot, $"No Visitor handoff at '{DestinationName}' — " +
                                 $"{(_finalCoord.HasValue ? bot.GetDistanceToSqrt(_finalCoord.Value).ToString("0") : "?")} tiles from it (leaving)");
                        return false;
                    }
                    targetBehavior  = "Visitor";
                    chance          = 0.9;
                    visitMinMinutes = 3;
                    visitMaxMinutes = 8;
                    break;

                case DestinationType.AdventureArea:
                    // A hunting ground: nobody comes here for the view.
                    targetBehavior  = "Adventurer";
                    chance          = 1.0;
                    visitMinMinutes = 15;
                    visitMaxMinutes = 30;
                    break;

                case DestinationType.VendorSmith:
                case DestinationType.VendorMage:
                case DestinationType.VendorTailor:
                case DestinationType.VendorCarpenter:
                case DestinationType.VendorBowyer:
                case DestinationType.VendorAlchemist:
                case DestinationType.VendorWeaponer:
                case DestinationType.VendorTavern:
                case DestinationType.VendorProvisioner:
                    // The doorstep is a genuine arrival: Travelers can't
                    // open doors, so they deliver to the doorway and the
                    // SHOPPER walks in to the counter (it opens doors).
                    // 8 tiles accepts doorsteps, rejects street-stallers.
                    if (!ZoneArrival(bot, 15) && !UndrawnShopArrival(bot) && !ShopDoorstepArrival(bot))
                    {
                        Log(bot, $"No Shopper handoff at '{DestinationName}' — " +
                                 $"{(_finalCoord.HasValue ? bot.GetDistanceToSqrt(_finalCoord.Value).ToString("0") : "?")} tiles from the vendor (leaving)");
                        return false;
                    }
                    targetBehavior = "Shopper";
                    // High chance — if the bot walked to a shop, it should
                    // shop. The leftover 20% LEAVE the destination (handled
                    // by IsLeaveImmediately below), they don't loiter as
                    // Travelers in a vendor's room.
                    chance = 0.80;
                    // Players browsed, compared prices and chatted at the
                    // counter. 1-3 minutes made every bot a drive-by and
                    // sent it off on another trip (and often a Recall).
                    visitMinMinutes = 4;
                    visitMaxMinutes = 10;
                    break;

                case DestinationType.Healer:
                case DestinationType.Inn:
                case DestinationType.Stables:
                case DestinationType.Shrine:
                case DestinationType.Tavern:
                    // Non-vendor stops used to fall through with nothing to
                    // do � bots stood at healers/stables looking broken.
                    // Now they VISIT: themed lines/actions for a short
                    // window (shrines chant their virtue mantra), then on.
                    targetBehavior  = "Visitor";
                    chance          = 0.85;
                    // An inn or a tavern is somewhere to sit a while; a
                    // healer, a stable or a shrine is a shorter stop.
                    if (_destType is DestinationType.Inn or DestinationType.Tavern)
                    {
                        visitMinMinutes = 6;
                        visitMaxMinutes = 15;
                    }
                    else
                    {
                        visitMinMinutes = 3;
                        visitMaxMinutes = 8;
                    }
                    break;

                default:
                    return false;
                }
            }

            if (targetBehavior == null) return false;
            if (Utility.RandomDouble() > chance) return false;

            // Build the visit behavior and stamp its expiry.
            var visit = BehaviorRegistry.Create(targetBehavior);
            if (visit == null) return false;
            if (visit is VisitorBehavior vb)
            {
                vb.ConfigureFor(_destType, DestinationName);
                if (_destType == DestinationType.Landmark && _finalCoord.HasValue)
                {
                    vb.Area = ZoneRegistry.AreaForDestination(DestinationName, _finalCoord.Value);
                }
            }
            // The gatherer needs to know WHICH site it was sent to: the
            // painted polygon is the mine, and it only works inside it.
            if (visit is GathererBehavior gb)
            {
                gb.SiteName = DestinationName;
            }
            // The crafter looks for its anvil or wheel around the station
            // it was sent to, not wherever the walk happened to stop.
            if (visit is CrafterBehavior cb)
            {
                cb.StationPoint = DestinationCatalog.GetByName(DestinationName)?.Location ?? _finalCoord;
            }
            // The shopper is handed the shop's own floor, so one that
            // arrives at the door (not yet inside) still walks in to it.
            if (visit is ShopperBehavior sb && _finalCoord.HasValue)
            {
                sb.ShopArea = ZoneRegistry.AreaForDestination(DestinationName, _finalCoord.Value);
            }
            // A hunter at a drawn hunting ground patrols inside its shape.
            if (visit is AdventurerBehavior ab && _destType == DestinationType.AdventureArea &&
                _finalCoord.HasValue)
            {
                ab.HuntArea = ZoneRegistry.AreaForDestination(DestinationName, _finalCoord.Value);
            }
            visit.VisitExpiresAt = Core.Now + TimeSpan.FromMinutes(
                Utility.RandomMinMax(visitMinMinutes, visitMaxMinutes));

            Log(bot, $"Destination handoff: becoming {targetBehavior} " +
                     $"at '{DestinationName}' " +
                     $"(visit ends in {visitMinMinutes}-{visitMaxMinutes} min)");

            if (Subordinate)
            {
                // A prowling red does not stop to visit the inn. Report "no
                // handoff" so the caller rolls another destination and the
                // owner keeps its brain.
                return false;
            }

            // Swapping Behavior detaches this Traveler. Caller returns.
            bot.Behavior = visit;
            return true;
        }

        // The "I'm here, doing something" loop. Lightweight — chat from
        // destination-appropriate categories and small idle turning. The
        // step timer stays stopped (the bot isn't walking anywhere) but the
        // bot is no longer a frozen statue.
        private void DoArrivalActivity(PlayerBot bot)
        {
            StopStepTimer();  // not walking — but the tick still runs

            if (bot.Map == null || bot.Map == Map.Internal) return;

            // Chat from categories that match the destination type. A bot
            // at a bank talks shop; a bot at a tavern banters; etc.
            ChatCategories = ArrivalChatFor(_destType);
            TrySpeak(bot);

            // Occasionally turn to face a new direction so the bot reads as
            // awake. Every 4-9 seconds, not every tick.
            if (Core.Now >= _nextIdleTurn)
            {
                bot.Direction = (Direction)Utility.Random(8);
                _nextIdleTurn = Core.Now +
                    TimeSpan.FromSeconds(Utility.RandomMinMax(4, 9));
            }
        }

        // -------------------------------------------------------------------
        // Dungeon entry (walk-onto-a-real-teleporter)
        //
        // Called from both the decision tick and the step timer. Once the bot
        // is in the entrance pad's vicinity it "arms"; a subsequent sudden
        // jump away from the pad means the game's Teleporter just carried it
        // inside, so we convert it to a DungeonCrawler. A safety timeout gives
        // up if the pad never fires (inactive, or a CanTeleport gate).
        //
        // Returns true if it handled the bot (converted or bailed) and the
        // caller must return immediately.
        // -------------------------------------------------------------------
        private bool DungeonEntryCheck(PlayerBot bot)
        {
            if (!_dungeonEntry) return false;

            int dist = (int)bot.GetDistanceToSqrt(_dungeonEntryTile);

            if (!_dungeonEntryArmed)
            {
                if (dist <= DungeonEntryArmRange)
                {
                    _dungeonEntryArmed   = true;
                    _dungeonEntryArmedAt = Core.Now;
                    _dungeonEntryWaits   = 0;
                }
                return false;
            }

            // Armed and now far from the pad in a single move/tick → the
            // teleporter fired and moved us into the dungeon.
            if (dist > DungeonEntryJump)
            {
                EnterDungeonAsCrawler(bot);
                return true;
            }

            // On/near the pad but it never teleported us — don't loiter.
            if (Core.Now - _dungeonEntryArmedAt > DungeonEntryTimeout)
            {
                // Someone else is standing ON the pad tile (boot cohorts pile
                // up at popular entrances) — wait our turn a few rounds
                // before writing the pad off.
                if (_dungeonEntryWaits < DungeonEntryMaxWaits &&
                    PadOccupiedByOther(bot, _dungeonEntryTile))
                {
                    _dungeonEntryWaits++;
                    _dungeonEntryArmedAt = Core.Now;
                    Log(bot, $"Dungeon entrance '{DestinationName}' pad is occupied — " +
                             $"waiting ({_dungeonEntryWaits}/{DungeonEntryMaxWaits})");
                    return false;
                }

                Log(bot, $"Dungeon entrance '{DestinationName}' didn't teleport " +
                         $"(inactive pad?) — picking a new destination");
                StuckTelemetry.Record(bot, "entry_timeout", DestinationName);
                PickNewDestination(bot);
                return true;
            }

            return false;
        }

        // Is a different live mobile standing exactly on the teleporter tile?
        internal static bool PadOccupiedByOther(PlayerBot bot, Point3D pad)
        {
            if (bot?.Map == null || bot.Map == Map.Internal)
            {
                return false;
            }
            foreach (var m in bot.Map.GetMobilesInRange(pad, 0))
            {
                if (m != bot && !m.Deleted && m.Alive)
                {
                    return true;
                }
            }
            return false;
        }

        // Drive the bot the last few tiles straight onto the teleporter pad.
        // The follower targets the exact tile (range applied in StepOnce); the
        // game teleports the bot the instant it steps on.
        private void WalkOntoEntrance(PlayerBot bot)
        {
            // A displaced traveler can still have an "arrived" plan.
            // The ordinary pad timeout starts only within arm range.
            int distance = Math.Max(Math.Abs(bot.X - _dungeonEntryTile.X),
                Math.Abs(bot.Y - _dungeonEntryTile.Y));
            if (!_dungeonEntryArmed && !_magicTravelPending && !_moongateTripPending)
            {
                if (!_dungeonEntryWalking || distance < _padBest)
                {
                    _padBest = distance;
                    _padProgressAt = Core.Now;
                }
                if (distance > WaypointGraph.MaxLegDistance ||
                    Core.Now - _padProgressAt > DungeonEntryTimeout)
                {
                    StopStepTimer();
                    _follower = null;
                    _hasArrived = _dungeonEntryWalking = _dungeonEntry = false;
                    StuckTelemetry.Record(bot, "approach_replan", $"{DestinationName} ({distance} tiles)");
                    PlanPath(bot);
                    return;
                }
            }
            if (!_dungeonEntryWalking || _follower == null)
            {
                _follower = new DungeonPadFollower(bot, _dungeonEntryTile);
                _dungeonEntryWalking = true;
            }
            EnsureStepTimer(bot, running: false);
        }

        // The teleporter carried the bot into the dungeon. Hand off to a
        // DungeonCrawler with no preset context: it derives its dungeon +
        // level from the nearest interior point where it landed (see
        // DungeonCrawlerBehavior.TryRecoverContext), and falls back to an
        // ordinary wilderness hunter if it landed somewhere unmapped.
        private void EnterDungeonAsCrawler(PlayerBot bot)
        {
            StopStepTimer();

            // A red does not become a monster hunter for walking through a
            // door. This is where repaired reds were being broken again:
            // PKBehavior drives one of these Travelers internally for its
            // patrol, so a red put back on the PK brain would prowl to a
            // dungeon, come through the entrance, and have its brain
            // overwritten here — and the lifecycle would repair it, and it
            // would walk in again. Hunting a dungeon is what a dungeon PK is
            // FOR; it camps the hall it lands in.
            if (Subordinate)
            {
                // The owner already routes itself once it is underground
                // (PKBehavior.TickPatrol camps the hall it lands in).
                Log(bot, $"Entered a dungeon via '{DestinationName}' — owner keeps the brain");
                return;
            }

            if (RedTerritory.IsRed(bot))
            {
                Log(bot, $"Entered a dungeon via '{DestinationName}' — staying a red");
                bot.Behavior = BehaviorRegistry.Create("PK");
                return;
            }

            // A thief does not crawl. It works the floor it landed on,
            // hidden, and leaves by the stairs.
            if (bot.Class == BotClass.Thief)
            {
                Log(bot, $"Teleported into a dungeon via '{DestinationName}' — a thief, going to work");
                bot.Behavior = new ThiefBehavior
                {
                    InDungeon = true,
                    VisitExpiresAt = Core.Now + TimeSpan.FromMinutes(Utility.RandomMinMax(6, 12)),
                };
                return;
            }

            Log(bot, $"Teleported into a dungeon via '{DestinationName}' — becoming a crawler");
            bot.Behavior = new DungeonCrawlerBehavior();
        }

        private void PickNewDestination(PlayerBot bot)
        {
            var graph = WaypointRegistry.Graph;
            if (graph.NodeCount == 0) return;

            // Prefer DestinationCatalog (class-weighted). Try a few times
            // to avoid picking the same destination we just left. If
            // catalog is empty, fall back to a random waypoint.
            string next = DestinationName;
            for (int i = 0; i < 5 && next == DestinationName; i++)
            {
                next = PickNewDestinationName(bot);
            }

            Log(bot, $"Picking new destination: '{next}' (was '{DestinationName}')");
            DestinationName = next;
            FromPublicGate = false;
            _hasArrived = false;
            _isDrifting = false;
            _handoffRolled = false;
            _moongateTripPending = false;
            _magicTravelPending = false;
            // Fresh trip, fresh progress watchdog (the stall STREAK counter
            // deliberately survives — three dead trips in a row from the
            // same wedge is what triggers the gate rescue).
            _recheckedDeparture = false;
            _tripBestDist = int.MaxValue;
            _tripBestAt = Core.Now;
            _gateResumeDestination = null;
            _dungeonEntry = false;
            _dungeonEntryArmed = false;
            _dungeonEntryWalking = false;
            _nextIdleTurn = DateTime.MinValue;
            _lastLoggedLeg = null;
            PlanPath(bot);

            // A fresh trip is another chance to Recall/Gate instead of walk.
            TryMagicTravel(bot);
        }

        // -------------------------------------------------------------------
        // Enemy detection (same as Adventurer).
        // -------------------------------------------------------------------
        // -------------------------------------------------------------------
        // FindNearbyEnemy
        //
        // Only attack ACTUAL hostile monsters. The naive filter
        // (AlwaysAttackable OR FightMode != None) included wildlife (rabbits,
        // kingfishers, deer) and town NPCs. Wildlife defends itself if
        // attacked (FightMode.Aggressor), so they passed the filter — and
        // bots would attack them. Birds and similar inside buildings
        // (visible but unreachable) caused bots to get wedged against walls
        // trying to engage.
        //
        // Correct filter:
        //   - Skip controlled pets and summons.
        //   - Skip anything with Karma >= 0. Real monsters are deeply
        //     negative (-1000 to -10000); wildlife is 0 or slightly
        //     positive; town NPCs are positive.
        //   - Require FightMode != None as a final sanity check.
        //
        // Note: bots WILL fight monsters in guarded zones if zombies or
        // similar invade a town. The Karma filter alone handles this —
        // guards/townsfolk are Karma >= 0 so bots ignore them; invading
        // monsters are Karma < 0 so bots engage. This makes the "town
        // gets invaded by zombies" event work naturally.
        // -------------------------------------------------------------------
        // -------------------------------------------------------------------
        // NudgeAway
        //
        // Try to move the bot 2-3 tiles away from where they're stuck.
        // Picks a random direction; if blocked, tries the next. Continues
        // moving in the SAME direction once one works (so we get a clean
        // multi-tile shift rather than a zigzag dance). If a chosen
        // direction stops working partway, falls back to any walkable
        // direction for the remaining steps.
        // -------------------------------------------------------------------
        // Consecutive NudgeAway calls where not one of the 8 directions
        // produced a step — the physically-wedged detector.
        private int _hopelessNudges;

        // Trip progress watchdog (see Tick): closest the bot has been to
        // _finalCoord this trip, when that record was set, and how many
        // trips in a row died without progress.
        private static readonly TimeSpan TripStallLimit = TimeSpan.FromMinutes(3);
        private const int TripProgressTiles = 5;
        private int _tripBestDist = int.MaxValue;
        private int _tripStartDist = int.MaxValue;
        private DateTime _tripBestAt = DateTime.MinValue;
        private int _tripStalls;

        // Frozen-position watchdog (see Tick): the catch-all beneath every
        // other rescue in this file. Trip/leg watchdogs all watch TRIP
        // state, and each has holes — a Recall/gate/ferry whose DelayCall
        // sequence dies leaves its pending flag set forever, and a
        // bare-waypoint trip has no _finalCoord so the trip watchdog never
        // arms. Position can't lie: a live bot that hasn't moved more than
        // FrozenMoveTiles from its anchor in FrozenLimit gets every hold
        // flag cleared and a fresh destination; still rooted a full window
        // later → teleport rescue.
        private static readonly TimeSpan FrozenLimit = TimeSpan.FromSeconds(60);
        private const int FrozenMoveTiles = 2;
        private Point3D _frozenAnchor;
        private DateTime _frozenAnchorAt = DateTime.MinValue;
        private bool _frozenRepicked;

        // Sprint override (set by the artisan threat response): while live,
        // pause rolls are skipped and legs run regardless of length.
        private DateTime _forceRunUntil = DateTime.MinValue;


        // Artisan threat response state — how many times in a row the route
        // was abandoned under attack (streak forgiven after 90s of calm),
        // and the replan cooldown that forces MOVEMENT between abandons.
        private int _artisanAbandonStreak;
        private DateTime _artisanCalmAt = DateTime.MinValue;
        private DateTime _artisanNextReplan = DateTime.MinValue;

        // Returns true if it acted (repicked or teleported) and Tick must
        // return immediately.
        private bool CheckFrozenWatchdog(PlayerBot bot)
        {
            int moved = Math.Max(Math.Abs(bot.X - _frozenAnchor.X),
                                 Math.Abs(bot.Y - _frozenAnchor.Y));
            if (_frozenAnchorAt == DateTime.MinValue || moved > FrozenMoveTiles)
            {
                _frozenAnchor = bot.Location;
                _frozenAnchorAt = Core.Now;
                _frozenRepicked = false;
                return false;
            }

            // Standing still is legitimate while dead (ghost rescue owns
            // that), on a corpse run (death manager owns that), or in the
            // post-arrival linger/wait activity (HandleArrival bounds it).
            // Keep the timer parked so a legit stand doesn't count toward
            // the frozen window.
            if (!bot.Alive || bot.CorpseRunPending ||
                (_hasArrived && !_moongateTripPending && !_magicTravelPending &&
                 !_dungeonEntry && !_isApproaching && !_isDrifting))
            {
                _frozenAnchorAt = Core.Now;
                return false;
            }

            if (Core.Now - _frozenAnchorAt <= FrozenLimit)
            {
                return false;
            }

            if (!_frozenRepicked)
            {
                _frozenRepicked = true;
                _frozenAnchorAt = Core.Now; // fresh window for stage 2
                Log(bot, $"FROZEN {(int)FrozenLimit.TotalSeconds}s at {bot.Location} " +
                         $"(dest '{DestinationName}', arrived={_hasArrived}, " +
                         $"magic={_magicTravelPending}, gate={_moongateTripPending}, " +
                         $"entry={_dungeonEntry}) — clearing holds, picking a new destination");
                StuckTelemetry.Record(bot, "frozen_repick",
                    $"dest '{DestinationName}' arrived={_hasArrived} " +
                    $"magic={_magicTravelPending} gate={_moongateTripPending}");
                StopStepTimer();
                _isApproaching = false;
                _isDrifting = false;
                // PickNewDestination clears _magicTravelPending,
                // _moongateTripPending, _dungeonEntry and plans fresh.
                PickNewDestination(bot);
                return true;
            }

            // A full second window without a single step even after the
            // forced repick — the spot itself is the problem. Recall out
            // (or teleport, for a bot with no magic and no scroll; wilds
            // for outlaws, random gate for everyone else).
            _frozenAnchor = bot.Location;
            _frozenAnchorAt = Core.Now;
            _frozenRepicked = false;
            StopStepTimer();
            if (!TeleportJamEscape(bot, "STILL frozen after forced repick", "frozen_rescue"))
            {
                PickNewDestination(bot);
            }
            return true;
        }

        // -------------------------------------------------------------------
        // TeleportJamEscape — the shared jam escape under the trip-stall,
        // frozen-watchdog and artisan-pinned rescues. Outlaws go to the
        // wilds (gates sit in guard zones and a teleported-in red dies
        // there); everyone else to a RANDOM gate, since the nearest gate
        // re-jams a bot that is stuck AT a gate.
        //
        // The era-true exit comes first: a bot that can Recall (cast or
        // scroll) casts its way out — mantra, flash, gone — which is
        // exactly what a wedged player did. Only a bot with no magic and
        // no scroll gets the silent teleport. FULLY SELF-CONTAINED: the
        // recall path hands off a fresh Traveler by itself, the silent
        // path replans here — callers must NOT PickNewDestination after a
        // true return (a second plan would race the pending recall).
        // Returns false only when nothing is authored to rescue to.
        // -------------------------------------------------------------------
        private bool TeleportJamEscape(PlayerBot bot, string reason, string kind)
        {
            // A murderer on any brain is an outlaw here, not only the PK
            // patrol that sets AvoidTowns. Same rule as the MAROONED rescue.
            bool outlaw = AvoidTowns || !RedTerritory.MayUseMoongates(bot);
            var rescue = outlaw ? PickWildRescueSpot(bot) : null;
            if (rescue == null && !outlaw)
            {
                var gates = MoongateTravel.AllMoongates();
                rescue = gates.Count > 0 ? gates[Utility.Random(gates.Count)] : null;
            }
            if (rescue == null)
            {
                return false;
            }

            // Record BEFORE the move so the hotspot is the jam, not the exit.
            if (MagicTravel.EmergencyEscape(bot, rescue))
            {
                Log(bot, $"{reason} — recalling out toward '{rescue.Name}'");
                StuckTelemetry.Record(bot, kind, $"{reason} → {rescue.Name} (recall)");
                _magicTravelPending = true;
                StopStepTimer();
                return true;
            }

            Log(bot, $"{reason} — rescue-teleporting to '{rescue.Name}'");
            StuckTelemetry.Record(bot, kind, $"{reason} → {rescue.Name}");
            bot.MoveToWorld(rescue.ArrivalPoint ?? rescue.Location, bot.Map);
            PickNewDestination(bot);
            return true;
        }

        // -------------------------------------------------------------------
        // ArtisanThreatResponse — an artisan under threat abandons the route
        // and RUNS. Replans are cooldown-limited so a glued attacker can't
        // turn this into a stand-still replan treadmill (between replans the
        // bot keeps moving, at a sprint), and three abandons without a calm
        // spell in between mean the attacker is pinned to us — teleport-
        // escape, same precedent as the trip-stall rescue. Returns true when
        // it consumed the tick (replanned or teleported).
        // -------------------------------------------------------------------
        private bool ArtisanThreatResponse(PlayerBot bot, Mobile threat)
        {
            bot.Combatant = null;
            _forceRunUntil = Core.Now + TimeSpan.FromSeconds(20);

            if (Core.Now > _artisanCalmAt)
            {
                _artisanAbandonStreak = 0; // left alone for a while — forgiven
            }
            _artisanCalmAt = Core.Now + TimeSpan.FromSeconds(90);

            if (Core.Now < _artisanNextReplan)
            {
                return false; // keep running the current plan
            }
            _artisanNextReplan = Core.Now + TimeSpan.FromSeconds(15);
            _artisanAbandonStreak++;

            if (_artisanAbandonStreak >= 3)
            {
                _artisanAbandonStreak = 0;
                if (TeleportJamEscape(bot,
                        $"Artisan pinned by '{threat.Name}'", "artisan_pinned"))
                {
                    return true; // escape handled replan/recall itself
                }
            }

            Log(bot, $"Artisan attacked by '{threat.Name}' while traveling — " +
                     $"abandoning route and running");
            StuckTelemetry.Record(bot, "artisan_flee", threat.Name);
            PickNewDestination(bot);
            return true;
        }

        private void NudgeAway(PlayerBot bot)
        {
            const int NudgeTiles = 3;

            var dirs = new Direction[]
            {
                Direction.North, Direction.East, Direction.South, Direction.West,
                Direction.Up,    Direction.Down, Direction.Left,  Direction.Right,
            };
            // Shuffle.
            for (int i = dirs.Length - 1; i > 0; i--)
            {
                int j = Utility.Random(i + 1);
                (dirs[i], dirs[j]) = (dirs[j], dirs[i]);
            }

            // Find a direction that works for the first step.
            Direction? lockedDir = null;
            foreach (var d in dirs)
            {
                bot.SetDirection(d);
                var before = bot.Location;
                bot.Move(d);
                if (bot.Location != before) { lockedDir = d; break; }
            }
            if (lockedDir == null)
            {
                // Hopelessly walled in this tick. Once is often a transient
                // crowd; twice in a row means the bot is physically WEDGED —
                // teleported into rock (bad magic landing), boxed in by a
                // bank crowd, or trapped by decor. Extract it to the nearest
                // engine-valid tile; nothing else can ever free it.
                if (++_hopelessNudges >= 2)
                {
                    _hopelessNudges = 0;
                    if (BotStuckEscape.TryExtract(bot, "traveler"))
                    {
                        _follower?.ForceRepath();
                    }
                }
                return;
            }
            _hopelessNudges = 0;

            // Continue in the locked direction for additional steps; if a
            // step fails, try any walkable direction for the rest.
            int stepsLeft = NudgeTiles - 1;
            while (stepsLeft-- > 0)
            {
                if (bot.Move(lockedDir.Value)) continue;
                // Locked direction now blocked — try any.
                bool moved = false;
                foreach (var d in dirs)
                {
                    if (d == lockedDir.Value) continue;
                    bot.SetDirection(d);
                    var before = bot.Location;
                    bot.Move(d);
                    if (bot.Location != before) { moved = true; break; }
                }
                if (!moved) return;
            }
        }

        private Mobile FindNearbyEnemy(PlayerBot bot)
        {
            Mobile best = null;
            int bestDistSq = int.MaxValue;

            foreach (var m in bot.Map.GetMobilesInRange(bot.Location, SightRange))
            {
                if (m == bot || m.Deleted || !m.Alive) continue;
                if (m is not BaseCreature bc) continue;

                // Skip players' pets and summoned creatures.
                if (bc.ControlMaster != null || bc.Summoned) continue;

                // Skip foes already proven unreachable (walled-in critters
                // attacking through a wall) so we don't pick one as the next
                // threat over a foe we could actually fight.
                if (bot.IsUnreachable(bc)) continue;

                // Skip anything that isn't actually hostile.
                if (bc.FightMode == FightMode.None) continue;
                // Aggressor-only animals (notably pier rats) have negative
                // karma but do not attack passers-by. Actual combatants are
                // handled before this scan.
                if (OnGateRoute &&
                    bc.FightMode == FightMode.Aggressor && bc.Combatant != bot)
                    continue;

                // Karma test: real monsters are deeply negative. Wildlife
                // and NPCs are at 0 or positive. This is the key filter
                // that keeps bots from chasing rabbits or attacking guards.
                if (bc.Karma >= 0) continue;

                int dx = bc.X - bot.X;
                int dy = bc.Y - bot.Y;
                int distSq = dx * dx + dy * dy;
                if (distSq < bestDistSq)
                {
                    bestDistSq = distSq;
                    best = bc;
                }
            }
            return best;
        }

        // -------------------------------------------------------------------
        // Step timer
        // -------------------------------------------------------------------
        private void EnsureStepTimer(PlayerBot bot, bool running)
        {
            bool mounted = bot.Mounted;
            if (_stepTimer != null && _running == running && _wasMounted == mounted)
                return;

            StopStepTimer();
            _running = running;
            _wasMounted = mounted;

            // ModernUO ships separate delays for foot and mount movement.
            // Mount delays are roughly half of foot delays — a mounted bot
            // covers ground at the usual UO mounted speed.
            int delayMs;
            if (mounted)
            {
                delayMs = running ? MoveDelays.RunMountDelay : MoveDelays.WalkMountDelay;
            }
            else
            {
                delayMs = running ? MoveDelays.RunFootDelay : MoveDelays.WalkFootDelay;
            }

            var interval = TimeSpan.FromMilliseconds(delayMs);
            _stepTimer = Timer.DelayCall(interval, interval, () => StepOnce(bot));
        }

        private void StopStepTimer()
        {
            if (_stepTimer != null)
            {
                _stepTimer.Stop();
                _stepTimer = null;
            }
        }

        private void StepOnce(PlayerBot bot)
        {
            // NOT gated on Alive. A dead Traveler is a ghost walking to a
            // healer, and this gate is why none of them ever arrived: the
            // whole leg machinery ran, the ghost never took a step, and
            // ten minutes later the rescue net stood it up wherever it was
            // standing. Every "sets off for a healer" in the soak log ended
            // that way.
            if (bot.Deleted || bot.Map == null || bot.Map == Map.Internal)
            {
                StopStepTimer();
                return;
            }

            if (_follower == null)
            {
                StopStepTimer();
                return;
            }

            // Per-node arrival tolerance (door/entrance waypoints can set a
            // tighter ArrivalRange in JSON). A dungeon-entry walk aims for the
            // exact pad tile (range 0) so the bot actually steps ON the
            // teleporter rather than stopping a few tiles short.
            int followRange = LegArrivalRange;
            if (_dungeonEntryWalking)
            {
                followRange = 0;
            }
            else if (_plannedPath.Count > 0 && _legIndex < _plannedPath.Count)
            {
                var curNode = WaypointRegistry.Graph.Get(_plannedPath[_legIndex]);
                if (curNode != null && curNode.ArrivalRange > 0)
                {
                    followRange = curNode.ArrivalRange;
                }
            }

            if (_isDrifting && GateApproach)
                followRange = DriftArriveRange;

            if (bot.Paralyzed || bot.Frozen) return;
            var detourSteps = (_follower as ZoneFollower)?.DetourSteps ?? 0;
            var stepFrom = bot.Location;
            if (bot.TravelCapacity < 0) bot.BalanceHaul();
            // Exhausted travelers can walk while stamina regenerates.
            bool arrivedLeg = _follower.Follow(_running && bot.Stam > 0, followRange);
            if (StuckTelemetry.Tracing)
                StuckTelemetry.Trace(bot, stepFrom, _isDrifting ? "drift" : _dungeonEntryWalking ? "pad" :
                    OnGateRoute ? "gate" : _follower is ZoneFollower zf && zf.OnMesh ? "mesh" : "engine",
                    CurrentLegWaypoint, DestinationName);
            if (bot.Location != stepFrom) _lastWalkTile = stepFrom;
            // Following a detour may increase straight-line distance for several ticks.
            if (_follower is ZoneFollower walker && walker.DetourSteps != detourSteps)
            {
                _lastProgressAt = Core.Now;
                _legAttempts = 0;
            }

            // Did that step carry us onto the entrance teleporter? If so the
            // game already moved us inside — convert and stop.
            if (DungeonEntryCheck(bot)) return;

            // While walking onto the pad, skip the ordinary leg-advance/arrival
            // machinery. If we reached the tile without teleporting (inactive
            // pad), the timeout in DungeonEntryCheck eventually gives up.
            if (_dungeonEntryWalking)
            {
                if (arrivedLeg) StopStepTimer();
                _lastStepLoc = bot.Location;
                return;
            }

            ZoneFollower cutCorner = !arrivedLeg && !_isDrifting && !_hasArrived &&
                _walkingPlan == _plannedPath && _walkingIndex == _legIndex &&
                _legIndex + 1 < _plannedPath.Count && !OnGateRoute && !AvoidTowns && !_dungeonEntry &&
                (_legIndex + 2 < _plannedPath.Count || (_finalOffsetX == 0 && _finalOffsetY == 0)) &&
                _follower is ZoneFollower corner ? corner.TryCutCorner(_lastWalkTile, followRange) : null;
            if (!arrivedLeg && cutCorner == null)
            {
                // Wall-detect fast path: if Follow() didn't move the bot
                // at all this tick (same Location as last tick), it's
                // pressing against a wall, an item, or another bot. After
                // two consecutive frozen ticks, sidestep — try a single
                // step in any walkable direction. This breaks the bot out
                // of wall-loiter quickly, well before StuckTimeout (1.2s)
                // and the heavier nudge+repath escalation would fire.
                if (bot.Location == _lastStepLoc && _follower is not ZoneFollower { Detouring: true })
                {
                    _stuckStepCount++;
                    if (_stuckStepCount >= 2)
                    {
                        // A closed door is the most common "wall" — open it
                        // like a player would before resorting to sidesteps,
                        // so post-visit travelers can LEAVE buildings instead
                        // of grinding the interior walls forever.
                        if (!DoorHelper.TryOpenAdjacent(bot))
                            BotStuckEscape.SidestepAny(bot);
                        _stuckStepCount = 0;
                    }
                }
                else
                {
                    _stuckStepCount = 0;
                }
                _lastStepLoc = bot.Location;
                return;  // still walking this leg
            }
            _lastStepLoc = bot.Location;
            _stuckStepCount = 0;

            // Reached the current leg's waypoint. Instead of stopping and
            // waiting up to 2s for the decision tick to advance the leg
            // (which made the bot freeze at EVERY waypoint — the stop-start
            // the route looked like), advance the leg RIGHT HERE and keep
            // the timer running so the bot flows straight through.
            if (_isDrifting)
            {
                // Drift uses its own follower/logic — leave it to the
                // decision tick; just stop here.
                StopStepTimer();
                return;
            }

            if (_hasArrived)
            {
                // Already arrived (field approach in progress — it steps
                // from the decision tick). The step timer must NOT keep
                // advancing legs past the end of the path: doing so
                // re-logged ARRIVED and re-armed the final approach every
                // tick (the ARRIVED/approach ping-pong; leg counters like
                // 183/7), pacing bots in place at their destination.
                StopStepTimer();
                return;
            }

            _legCyclesSpent = 0;       // real progress clears the stuck ladder
            _legIndex++;

            if (_legIndex >= _plannedPath.Count)
            {
                // That was the final leg — arrived at the destination.
                _hasArrived = true;
                _arrivedAt  = Core.Now;
                Log(bot, $"ARRIVED at destination '{DestinationName}'");

                // Cosmetic drift onto the exact destination tile, if the
                // destination coord differs from where we landed.
                if (_finalCoord.HasValue &&
                    !bot.InRange(_finalCoord.Value, DriftArriveRange))
                {
                    BeginFinalApproach(bot);
                }
                else
                {
                    StopStepTimer();
                }
                return;
            }

            // More legs to go — re-aim the follower at the NEXT waypoint
            // immediately. StartCurrentLeg builds the new PathFollower and
            // keeps the step timer running, so there's no pause: the bot
            // rounds the waypoint and continues without stopping.
            _legAttempts = 0;
            if (cutCorner != null)
            {
                // Keep the proven continuation when StartCurrentLeg refreshes
                // arrival checks and speed. Never skip the destination itself.
                _follower = cutCorner;
                _walkingIndex = _legIndex;
                var graph = WaypointRegistry.Graph;
                if (_legIndex + 1 < _plannedPath.Count &&
                    graph.Get(_plannedPath[_legIndex + 1]) is { } next && ZoneFollower.Ordinary(next))
                    cutCorner.PreviewExit(next.Location);
            }
            StartCurrentLeg(bot);
        }
    }
}
