// =========================================================================
// DungeonCrawlerBehavior.cs — a bot crawling a dungeon.
//
// It subclasses AdventurerBehavior to inherit ALL the working combat and
// navigation (enemy acquisition, melee/ranged/spell combat, flee/retreat,
// stuck recovery, pathfinding). The crawler adds only what's dungeon-
// specific, exactly as the design intends ("build the crawl loop on
// working nav + crude fighting"):
//
//   - Goal selection is scoped to the points on ITS walkable floor
//     (SelectPatrolGoal → DungeonRegistry.RollPoint). Skill-weighted
//     descent makes depth emerge: low-tier bots stay shallow, high-tier
//     bots go deep. The bot is dumb and local; depth is not planned.
//   - Travel BETWEEN points rides the waypoint graph: a rolled target is
//     reached via graph hops, each short enough for PathFollower's A*
//     (38-tile search box). Without this, most points on a floor are
//     simply unreachable and the bot mills around one room forever.
//   - ROOM CLEARING: on reaching a room the crawler lingers a while,
//     fighting whatever's there (combat always preempts patrol). When
//     the linger expires and no more monsters are on it, it moves on —
//     preferring rooms it hasn't cleared yet, so it sweeps the floor.
//   - CAMPERS: a small minority (~15%) settle at the first room they
//     reach and farm the respawns there for their whole run instead of
//     sweeping. Everyone still leaves when the run timer expires.
//   - A Descend/Ascend point sits ON a real in-game Teleporter item,
//     exactly like a dungeon entrance: on reaching one, the crawler walks
//     straight onto the pad and the GAME teleports it (Teleporter.
//     OnMoveOver). The landing spot decides what happened — near a known
//     interior point → same crawler re-scoped to that level; nowhere near
//     one → the surface, revert to a Traveler.
//   - A run timer flips the crawler into EXIT MODE: it then seeks THIS
//     level's up-teleporter, climbs one floor, repeats — a per-level reflex
//     with no whole-journey awareness. The full climb-out emerges from it.
//
// LOOP-BREAKER: a crawler stays a crawler the entire time it's inside,
// including the climb out. It never runs the "entered a dungeon → become a
// crawler" entry handoff (only Travelers do), so walking back through a
// landing/entry area never re-grabs it. De-conversion to Traveler happens
// only on the surface (ResolveLanding, no interior point near the landing).
// =========================================================================

using System;
using System.Collections.Generic;
using Server;
using Server.Items;
using Server.Mobiles;

namespace Server.CustomBots
{
    public class DungeonCrawlerBehavior : AdventurerBehavior
    {
        public override string SerializableName => "DungeonCrawler";

        // On the way out you defend yourself — you don't clear rooms.
        // (See AdventurerBehavior.WantsFreshFights; foes already on us or
        // on a friend still register.) This is what makes the climb-out
        // read as LEAVING instead of a second crawl, and it's why exit
        // mode stopped killing bots on the last flight of stairs.
        protected override bool WantsFreshFights => !ExitMode;

        // Idle chatter down here is nervier — whispers in the dark, loot
        // squabbles — not bank-plaza LFG spam.
        private static readonly string[] DungeonChat =
            { "dungeon_whispers", "small_talk" };
        protected override string[] AmbientChatCategories => DungeonChat;

        // Which dungeon + floor this crawler is scoped to. Set on entry, and
        // re-derived from position if a server reload wakes a contextless
        // crawler (see TryRecoverContext).
        public string DungeonName { get; set; } = "";
        public int    Level       { get; set; }

        // Exit-mode: seek this level's up-teleporter and climb out.
        public bool ExitMode { get; private set; }

        // Start in exit mode. A thief with no stairs it can route to hands
        // itself to a crawler this way and lets the exit machinery, which
        // knows the mislabeled stairs and the watchdog, carry it out.
        public void ExitNow()
        {
            ExitMode = true;
            _exitModeSince = Core.Now;
            _lingering = false;
            _route = null;
            _targetPoint = null;
        }

        // Camper: farms the first room it reaches for the whole run
        // instead of sweeping the floor. Rolled once per crawl.
        public bool Camper { get; private set; }
        private bool _camperRolled;
        private const double CamperChance = 0.15;

        // How long the crawl lasts before exit-mode kicks in. Real (wall-
        // clock) minutes — the crawler tick runs on the same clock as the
        // rest of bot life.
        public int RunMinMinutes { get; set; } = 20;
        public int RunMaxMinutes { get; set; } = 45;

        public override string GetStatusLine(PlayerBot bot)
        {
            var where = string.IsNullOrEmpty(DungeonName)
                ? "a dungeon"
                : $"{DungeonName} L{Level}";
            if (bot.Combatant is Mobile foe && !foe.Deleted && foe.Alive)
            {
                return $"fighting {foe.Name} in {where}";
            }
            if (ExitMode)
            {
                return $"climbing out of {where}";
            }
            return Camper
                ? $"camping a room in {where}"
                : $"crawling {where}";
        }

        // For the fleet-wide nav watchdog (BotNavWatch). A crawler that is
        // lingering in a room, camping, mid-pad-transition or fighting is
        // standing still on purpose and answers null; one that is riding a
        // route hands over the hop it is walking to.
        public override Point3D? NavGoal(PlayerBot bot)
        {
            if (_lingering || _transitionPending || bot.Combatant != null)
            {
                return null;
            }
            if (_route != null && _routeIndex < _route.Count)
            {
                return _route[_routeIndex];
            }
            return _targetPoint?.Location;
        }

        private DateTime _runExpiresAt = DateTime.MinValue;

        // Exit-mode progress watchdog. If a whole ExitRescueAfter window
        // passes in exit mode WITHOUT a floor transition (no ascend
        // authored/reachable — e.g. an unauthored side area), the bot
        // "finds its own way out": it's moved to its dungeon's surface
        // entrance and resumes traveling. Reset on every floor change so
        // a legitimate multi-floor climb never trips it.
        private DateTime _exitModeSince = DateTime.MinValue;
        private static readonly TimeSpan ExitRescueAfter = TimeSpan.FromMinutes(6);

        // ---- Level transition (walk-onto-a-real-teleporter) ----
        // Mirrors TravelerBehavior's dungeon-entry approach: a fast pad
        // timer drives the bot the last tiles straight onto the exact
        // Descend/Ascend tile (range 0); the game's Teleporter carries it
        // to the other floor.
        //
        // While _transitionPending the decision tick must do nothing — any
        // combat/patrol movement would carry the bot off the pad.
        private bool _transitionPending;
        private Point3D _padTile;
        private DateTime _padStartedAt;
        private DateTime _lastPadCheck;
        private DungeonPadFollower _padFollower;
        private bool _startingOnPad;
        private Timer _padTimer;
        // Busy stairs queue: another bot parked ON the pad tile blocks the
        // final step. Extend the timeout a few rounds instead of writing
        // the pad off (see TravelerBehavior's entrance version).
        private int _padWaits;
        private const int PadMaxWaits = 3;

        private int _padStartSequence;
        // Reached the pad but never teleported (missing or inactive
        // Teleporter item) — give up rather than stand on it forever.
        private static readonly TimeSpan PadTimeout = TimeSpan.FromSeconds(20);
        // Pad-walk step cadence — a walking pace, like the entrance approach.
        private static readonly TimeSpan PadStepInterval = TimeSpan.FromMilliseconds(400);

        // Floor-transition history for the revolving-door breaker. A stair
        // landing usually sits within a step of the pad going the other
        // way, so a bot can ping-pong A→B→A→B forever — and because every
        // transition used to reset the exit watchdog, the 6-minute rescue
        // never fired for exactly the bots that needed it most. Landing on
        // the floor we were on two transitions ago counts as a bounce;
        // bounces never refresh the exit window, and two in a row in exit
        // mode go straight to the surface rescue.
        private string _floorPrev;     // floor before the latest transition
        private string _floorPrev2;    // floor before that
        private int _floorBounces;

        // Many ordinary running steps fit between decisions. Only a
        // world move requires re-resolving the floor, even for short hops.
        private Point3D _lastTickLoc;
        private Map _lastTickMap;
        private int _lastWorldMove;

        // The stuck handler has already logged this extraction. Consume
        // only that one move, never a pending stair or an earlier jump.
        internal void NoteLocalRecovery(PlayerBot bot, Point3D origin, int previousSequence)
        {
            if (_transitionPending || _lastTickMap != bot.Map ||
                _lastWorldMove != previousSequence || bot.WorldMoveSequence != previousSequence + 1 ||
                bot.Z != origin.Z) return;
            // An adjacent extraction can cross the edge of a painted
            // outline. Require the same floor for longer extractions.
            int distance = Dist(origin, bot.Location);
            if (distance > 10 || (distance > 1 &&
                (ZoneRegistry.DungeonZoneAt(origin) is not { } floor ||
                 ZoneRegistry.DungeonZoneAt(bot.Location) != floor))) return;
            _lastWorldMove = bot.WorldMoveSequence;
            _lastTickLoc = bot.Location;
        }

        // The dungeon point currently being roamed to — remembered so
        // OnPatrolGoalReached knows whether the reached goal was a teleporter.
        private BotDestination _targetPoint;

        // Route to _targetPoint as waypoint-graph hops (last entry is the
        // target itself). Each leg is short enough for PathFollower's A*;
        // without the hops most of a floor is out of its 38-tile box.
        private List<Point3D> _route;
        private int _routeIndex;

        // If a fight dragged the bot this far off its next hop, replan the
        // route from where it now stands.
        private const int RouteDriftMax = 35;

        // Room-clearing linger. While set, patrol goals are small shuffles
        // around the room point; combat preempts as usual. A camper's
        // linger never expires (only exit mode ends it).
        private bool _lingering;
        private Point3D _lingerAnchor;
        private DateTime _lingerUntil = DateTime.MinValue;
        private const int LingerMinSeconds = 20;
        private const int LingerMaxSeconds = 45;
        private const int LingerShuffleRadius = 4;

        // Rooms already cleared this run — unvisited rooms are strongly
        // preferred by RollPoint, so the crawl sweeps the floor. Cleared
        // when the bot changes floors.
        // Rooms the bot backed out of, and when they may be rolled again.
        // Visited only lowers a room's odds; a room full of ghouls has to be
        // off the table outright for a while.
        private readonly Dictionary<string, DateTime> _tooHot = new();
        private static readonly TimeSpan TooHotFor = TimeSpan.FromMinutes(4);

        private readonly HashSet<string> _visited =
            new(StringComparer.OrdinalIgnoreCase);

        // Log only once when a level has no exit authored, to avoid spamming.
        private bool _warnedNoExit;

        // One-shot note when exit mode has to try a Descend-labeled pad
        // (no ascend authored — mislabeled stairs). Reset per floor.
        private bool _notedWrongWayPad;

        // ---- Corpse looting ----
        // Clearing a room means TAKING ITS STUFF — that's why anyone
        // crawls a dungeon. During the room linger the crawler steers to
        // each monster corpse it hasn't picked over and pockets the gold
        // (bow animation, occasional emote). The gold rides home in the
        // pack and feeds the economy loop.
        private readonly HashSet<Serial> _looted = new();
        private DateTime _nextLootAt = DateTime.MinValue;
        private const int LootSteerRange = 8;
        private const int LootReachRange = 2;

        // Coarse position watchdog — the crawler's own last resort. The
        // inherited patrol stuck-check re-picks goals and can sidestep/
        // extract a rooted bot, but a crawler whose every goal is
        // unreachable (fell off its waypoint component, pit, unauthored
        // pocket) paces a few tiles forever — for up to the whole run
        // timer (20-90 min) before exit mode's rescue finally moves it.
        // No ground gained in HardStuckAfter → surface rescue now.
        // Fighting, lingering (campers linger the whole run) and pad
        // transitions legitimately hold one spot, so they park the clock.
        private Point3D _hardStuckAnchor;
        private DateTime _hardStuckAnchorAt = DateTime.MinValue;
        private static readonly TimeSpan HardStuckAfter = TimeSpan.FromMinutes(5);
        private const int HardStuckMoveTiles = 6;

        // How often the crawler checks whether its supplies ran dry and
        // the run should end early (see Tick).
        private DateTime _nextSupplyThink = DateTime.MinValue;

        // -------------------------------------------------------------------
        public override void OnAttached(PlayerBot bot)
        {
            base.OnAttached(bot);

            // Crawlers retreat a little less eagerly than a road defender —
            // they came here to fight. (Base default RetreatHpFraction 0.55
            // is fine; left as-is.)

            if (_runExpiresAt == DateTime.MinValue)
            {
                _runExpiresAt = Core.Now +
                    TimeSpan.FromMinutes(Utility.RandomMinMax(RunMinMinutes, RunMaxMinutes));
            }

            // A minority of crawlers are campers: they settle at the first
            // room they reach and farm its respawns for the whole run —
            // and they came to farm, so their run lasts longer.
            if (!_camperRolled)
            {
                _camperRolled = true;
                Camper = Utility.RandomDouble() < CamperChance;
                if (Camper)
                {
                    _runExpiresAt += TimeSpan.FromMinutes(
                        Utility.RandomMinMax(RunMinMinutes, RunMaxMinutes));
                }
            }

            // Dungeons are dark — a crawler with a free off-hand lights a
            // torch from its pack (the odds-and-ends kit carries them).
            // Shield users, archers and two-hander fighters keep their
            // hands; mages lose theirs to the first cast's clear-hands.
            // The subset that CAN carries fire, which is exactly how a
            // real group walked in.
            LightTorch(bot);

            // Bard arts (Provocation / Peacemaking) are inherited from
            // AdventurerBehavior — EnsureInstrument and TryBardArts run
            // from the base attach/tick, so a bard crawler farms brawls
            // down here with the same brain it uses on the surface.
        }

        // -------------------------------------------------------------------
        // Decision tick. Gate on the transition freeze and dungeon context,
        // then defer to the inherited Adventurer tick (combat + patrol). The
        // patrol step calls our SelectPatrolGoal / OnPatrolGoalReached.
        // -------------------------------------------------------------------
        public override void OnDetached(PlayerBot bot)
        {
            StopPadTimer();
            _padFollower = null;
            DouseTorch(bot);
            base.OnDetached(bot);
        }

        // ---- Torch kit ----
        private static void LightTorch(PlayerBot bot)
        {
            if (bot == null || bot.Deleted || bot.Backpack == null)
            {
                return;
            }
            if (bot.FindItemOnLayer(Layer.TwoHanded) != null)
            {
                return; // shield / bow / two-hander — hands are full
            }
            if (bot.Backpack.FindItemByType(typeof(Torch)) is Torch torch &&
                bot.EquipItem(torch))
            {
                torch.Ignite();
            }
        }

        private static void DouseTorch(PlayerBot bot)
        {
            if (bot == null || bot.Deleted)
            {
                return;
            }
            if (bot.FindItemOnLayer(Layer.TwoHanded) is Torch torch)
            {
                torch.Douse();
                bot.Backpack?.DropItem(torch);
            }
        }

        // ---- Corpse looting ----

        // Nearest monster corpse within range that this crawler hasn't
        // picked over yet. Monster corpses only — bot/player corpses
        // belong to the death system (and looting them is PK business).
        private Corpse FindLootableCorpse(PlayerBot bot, int range)
        {
            Corpse best = null;
            int bestDist = range + 1;
            foreach (var c in bot.Map.GetItemsInRange<Corpse>(bot.Location, range))
            {
                if (c.Deleted || _looted.Contains(c.Serial))
                {
                    continue;
                }
                if (c.Owner is not BaseCreature)
                {
                    continue;
                }
                int d = Dist(bot.Location, c.Location);
                if (d < bestDist)
                {
                    bestDist = d;
                    best = c;
                }
            }
            return best;
        }

        // Adjacent to an unlooted corpse and not fighting — pick it OVER.
        // Gold, gems, scrolls and reagents all ride home (that's why
        // anyone crawls), and a MAGIC weapon or armor piece is the run's
        // real payday: the crawler brags out loud and the find hits the
        // event journal, so the bank gossip mill retells it. One corpse
        // per beat so a pile of kills reads as the bot working through
        // them, not hoovering the room in a tick.
        private void TryLootNearby(PlayerBot bot)
        {
            if (Core.Now < _nextLootAt)
            {
                return;
            }
            var corpse = FindLootableCorpse(bot, LootReachRange);
            if (corpse == null)
            {
                return;
            }

            _looted.Add(corpse.Serial);
            if (_looted.Count > 96)
            {
                _looted.Clear(); // stale serials — corpses decay anyway
            }
            _nextLootAt = Core.Now + TimeSpan.FromSeconds(2.5);

            int gold = 0, trinkets = 0;
            string find = null;
            var items = corpse.Items;
            for (int i = items.Count - 1; i >= 0; i--)
            {
                var item = items[i];
                if (!bot.CanCarry(item))
                {
                    continue; // full up; the bank run empties the pack
                }
                switch (item)
                {
                    case Gold g:
                        gold += g.Amount;
                        bot.Backpack?.DropItem(g);
                        break;

                    case SpellScroll:
                    case BaseReagent:
                        trinkets++;
                        bot.Backpack?.DropItem(item);
                        break;

                    case BaseWeapon w when
                        w.DamageLevel != WeaponDamageLevel.Regular ||
                        w.AccuracyLevel != WeaponAccuracyLevel.Regular:
                        w.Identified = true;
                        find = DescribeFind(w);
                        bot.Backpack?.DropItem(w);
                        break;

                    case BaseArmor a when
                        a.ProtectionLevel != ArmorProtectionLevel.Regular:
                        a.Identified = true;
                        find = $"a {a.ItemData.Name} of " +
                               $"{a.ProtectionLevel.ToString().ToLowerInvariant()}";
                        bot.Backpack?.DropItem(a);
                        break;

                    default:
                        if (Array.IndexOf(Loot.GemTypes, item.GetType()) >= 0)
                        {
                            trinkets++;
                            bot.Backpack?.DropItem(item);
                        }
                        break;
                }
            }

            bot.Animate(32, 5, 1, true, false, 0); // bend over the body

            if (find != null)
            {
                var line = ChatLibrary.PickRandom("dungeon_find");
                if (!string.IsNullOrEmpty(line))
                {
                    bot.Say(line);
                }
                BotEventJournal.Record("find", bot, find);
                Console.WriteLine(
                    $"[DungeonCrawler] {bot.Name}: found {find} in " +
                    $"{DungeonName} L{Level}");
            }
            else if (CombatDebug && (gold > 0 || trinkets > 0))
            {
                Console.WriteLine(
                    $"[DungeonCrawler] {bot.Name}: looted {gold}gp + " +
                    $"{trinkets} trinket(s) in {DungeonName} L{Level}");
            }
        }

        // "a halberd of vanquishing" — the name every 1999 player dreamed
        // of seeing on a corpse.
        private static string DescribeFind(BaseWeapon w)
        {
            string name = w.ItemData.Name ?? "weapon";
            string power = w.DamageLevel switch
            {
                WeaponDamageLevel.Ruin  => "ruin",
                WeaponDamageLevel.Might => "might",
                WeaponDamageLevel.Force => "force",
                WeaponDamageLevel.Power => "power",
                WeaponDamageLevel.Vanq  => "vanquishing",
                _                       => null,
            };
            return power != null
                ? $"a {name} of {power}"
                : $"an accurate {name}";
        }

        public override void Tick(PlayerBot bot)
        {
            if (bot == null || bot.Deleted) return;

            // Mid-transition: walking onto the pad / waiting for it to fire.
            // The pad timer drives the steps; this is just the slow-tick
            // backstop for the jump/timeout checks.
            if (_transitionPending)
            {
                PadCheck(bot);
                return;
            }

            // A planned crossing is consumed by PadCheck above.
            var prevLoc = _lastTickLoc;
            var prevMap = _lastTickMap;
            var relocated = _lastWorldMove != bot.WorldMoveSequence;
            _lastWorldMove = bot.WorldMoveSequence;
            _lastTickLoc = bot.Location;
            _lastTickMap = bot.Map;
            if (prevMap != null && relocated)
            {
                Console.WriteLine(
                    $"[DungeonCrawler] {bot.Name}: unplanned world move " +
                    $"({prevLoc} -> {bot.Location}) — resolving landing");
                ResolveLanding(bot);
                return;
            }

            // No dungeon context (e.g. server reloaded and rebuilt us from
            // the saved name alone) — re-derive it from where we're standing.
            if (string.IsNullOrEmpty(DungeonName))
            {
                if (!TryRecoverContext(bot))
                {
                    // No authored points reachable from here. If we're
                    // still physically inside a dungeon (e.g. a teleporter
                    // dropped us on an unauthored floor), STAY a crawler —
                    // swapping to Adventurer just makes the dungeon rule
                    // convert us right back next lifecycle tick. Scope to
                    // the region name and hunt locally; the run timer and
                    // exit rescue still bound the stay.
                    if (DungeonRegistry.IsInDungeon(bot))
                    {
                        var regionName = bot.Region?.Name;
                        DungeonName = string.IsNullOrEmpty(regionName)
                            ? "Unknown Dungeon"
                            : regionName;
                        Level = 0;
                        Console.WriteLine(
                            $"[DungeonCrawler] {bot.Name}: unauthored floor — " +
                            $"hunting locally in {DungeonName}");
                    }
                    else
                    {
                        // Genuinely not in a dungeon — wilderness hunter.
                        bot.Behavior = new AdventurerBehavior();
                        return;
                    }
                }
            }

            // Physically OUTSIDE the dungeon with no transition in flight —
            // an exit teleporter caught us mid-walk (at Despise the entry
            // landing tiles double as the out-pads, so a wrong step ejects
            // the bot without ResolveLanding ever running). The crawl is
            // over; resume traveling from the surface.
            if (!string.IsNullOrEmpty(DungeonName) &&
                !DungeonRegistry.IsInDungeon(bot))
            {
                Console.WriteLine(
                    $"[DungeonCrawler] {bot.Name}: outside {DungeonName} — resuming travel");
                // Walked out alive: that's a survived run. Three of these
                // buy a visible gear upgrade at the next bank visit
                // (IDEAS 4.3).
                bot.DungeonRunsSurvived++;
                bot.Behavior = new TravelerBehavior { DungeonZoneGraceUntil = Core.Now + TimeSpan.FromMinutes(3) };
                return;
            }

            // Run timer → exit mode. A crawler in exit mode keeps fighting,
            // but its goal selection now seeks the up-teleporter.
            if (!ExitMode && Core.Now >= _runExpiresAt)
            {
                ExitMode = true;
                _exitModeSince = Core.Now;
                // Drop whatever the crawl was doing — camping, lingering,
                // mid-route — and let goal selection seek the way up.
                _lingering = false;
                _route = null;
                _targetPoint = null;
                Console.WriteLine(
                    $"[DungeonCrawler] {bot.Name}: run over — exiting {DungeonName} from L{Level}");
            }

            // Out of supplies (arrows spent, reagents burned, bandage pile
            // gone)? The run ends EARLY — "oor, heading up" is the most
            // era-true sentence a dungeon ever heard. The surface Traveler
            // then runs the shopping errand.
            if (!ExitMode && Core.Now >= _nextSupplyThink)
            {
                _nextSupplyThink = Core.Now + TimeSpan.FromMinutes(2);
                if (BotSupplies.FirstFightNeed(bot) != SupplyNeed.None)
                {
                    ExitMode = true;
                    _exitModeSince = Core.Now;
                    _lingering = false;
                    _route = null;
                    _targetPoint = null;
                    Console.WriteLine(
                        $"[DungeonCrawler] {bot.Name}: out of supplies — cutting " +
                        $"the {DungeonName} run short");
                }
            }

            // Exit-mode watchdog: a long stretch with no floor transition
            // means there's no reachable way up from here — walk out
            // "off-screen" rather than wander this floor forever.
            if (ExitMode && Core.Now - _exitModeSince > ExitRescueAfter)
            {
                if (RescueToSurface(bot, "exit watchdog")) return;
                _exitModeSince = Core.Now; // no entrance known — retry later
            }

            if (CheckHardStuck(bot)) return;

            // Between fights, pick over anything lying at our feet.
            if (bot.Alive && bot.Combatant == null)
            {
                TryLootNearby(bot);
            }

            base.Tick(bot);
        }

        // -------------------------------------------------------------------
        // Coarse position watchdog (see the field comment). Returns true
        // when it rescued the bot (behavior swapped — caller must return).
        // -------------------------------------------------------------------
        private bool CheckHardStuck(PlayerBot bot)
        {
            if (!bot.Alive || bot.Combatant != null || _lingering || _transitionPending)
            {
                _hardStuckAnchor = bot.Location;
                _hardStuckAnchorAt = Core.Now;
                return false;
            }

            if (_hardStuckAnchorAt == DateTime.MinValue ||
                Dist(bot.Location, _hardStuckAnchor) > HardStuckMoveTiles)
            {
                _hardStuckAnchor = bot.Location;
                _hardStuckAnchorAt = Core.Now;
                return false;
            }

            if (Core.Now - _hardStuckAnchorAt <= HardStuckAfter)
            {
                return false;
            }

            Console.WriteLine(
                $"[DungeonCrawler] {bot.Name}: hard-stuck at {bot.Location} in " +
                $"{DungeonName} L{Level} ({(int)HardStuckAfter.TotalMinutes} min " +
                $"without ground gained) — rescuing to the surface");
            if (RescueToSurface(bot, "hard-stuck"))
            {
                return true;
            }
            _hardStuckAnchorAt = Core.Now; // nothing to rescue to — re-arm
            return false;
        }

        // -------------------------------------------------------------------
        // Goal selection — the crawl's brain.
        //
        //   1. Lingering at a room → small shuffles around it. A camper
        //      lingers until exit mode; everyone else until the timer runs
        //      out (combat preempts patrol, so a room with monsters gets
        //      cleared regardless — the timer only gates MOVING ON).
        //   2. Mid-route → the next waypoint hop (replanned if a fight
        //      dragged the bot too far off the line).
        //   3. Otherwise roll the next point on this floor (skill-weighted
        //      descent, unvisited rooms preferred; nearest ascend in exit
        //      mode) and plan a graph route to it.
        //
        // Null → base falls back to local wandering (e.g. a floor with no
        // points authored), so the bot is never frozen.
        // -------------------------------------------------------------------
        // Small isolated patches can be inside a perfectly valid floor
        // outline. Only move a stalled crawler if the entire patch was
        // examined and has neither an exit nor a usable transition.
        private static HashSet<Point3D> Explore(PlayerBot bot, Point3D start, int limit, out bool pad)
        {
            pad = false;
            var seen = new HashSet<Point3D> { start };
            var pending = new Queue<Point3D>();
            pending.Enqueue(start);
            while (pending.Count > 0 && seen.Count < limit)
            {
                var here = pending.Dequeue();
                if (ZoneFollower.HasTrigger(bot.Map, here))
                {
                    pad = true;
                    continue;
                }
                for (int i = 0; i < 8; i++)
                {
                    int x = here.X, y = here.Y;
                    var dir = (Direction)i;
                    Server.Movement.Movement.Offset(dir, ref x, ref y);
                    if (!Server.Movement.Movement.CheckMovement(bot, bot.Map, here, dir, out int z))
                    {
                        if (!Walkable.ClosedDoorAt(bot.Map, x, y, here.Z)) continue;
                        z = here.Z;
                    }
                    var next = new Point3D(x, y, z);
                    if (seen.Add(next)) pending.Enqueue(next);
                }
            }
            return seen;
        }

        internal static bool RecoverPocket(PlayerBot bot)
        {
            if (bot.Map != Map.Felucca || bot.X < 5120 || !bot.Alive || bot.Frozen || bot.Paralyzed ||
                bot.Combatant != null || ZoneRegistry.DungeonZoneAt(bot.Location) is not { } floor) return false;

            var patch = Explore(bot, bot.Location, 25, out bool pad);
            if (pad || patch.Count >= 25) return false;
            int probes = 0;
            for (int r = 1; r <= 6; r++)
            for (int dx = -r; dx <= r; dx++)
            for (int dy = -r; dy <= r; dy++)
            {
                if (Math.Max(Math.Abs(dx), Math.Abs(dy)) != r) continue;
                var p = new Point3D(bot.X + dx, bot.Y + dy, bot.Z);
                if (patch.Contains(p) || ZoneRegistry.DungeonZoneAt(p) != floor ||
                    !bot.Map.CanSpawnMobile(p.X, p.Y, p.Z) || ZoneFollower.HasTrigger(bot.Map, p)) continue;
                if (++probes > 32) return false;
                var open = Explore(bot, p, 96, out _);
                if (open.Count < 96) continue;
                StuckTelemetry.Record(bot, "pocket_recovery", $"{floor.Name} · {patch.Count} tiles to {p}");
                bot.MoveToWorld(p, bot.Map);
                return true;
            }
            return false;
        }

        // The base watchdog drops its follower. Drop our cached room
        // route as well or the next patrol tick submits the same blocked hop.
        protected override void OnPatrolBlocked(PlayerBot bot, Point3D goal)
        {
            if (!_lingering && RecoverPocket(bot))
            {
                _lastTickLoc = bot.Location;
                _lastWorldMove = bot.WorldMoveSequence;
                _hardStuckAnchor = bot.Location;
                _hardStuckAnchorAt = Core.Now;
                _route = null;
                _targetPoint = null;
                return;
            }
            // On a crowded landing several crawlers can all have the
            // same first step. Take a reversible step off the queue before
            // replanning, without walking over a neighbouring stair.
            if (!_lingering && !_transitionPending && bot.Alive && !bot.Frozen &&
                !bot.Paralyzed && bot.Combatant == null && bot.Map == Map.Felucca &&
                bot.X >= 5120 && !ZoneFollower.HasTrigger(bot.Map, bot.Location))
            {
                foreach (var other in bot.GetMobilesInRange(1))
                {
                    if (other == bot || !other.Alive || Math.Abs(other.Z - bot.Z) > 8) continue;
                    new DungeonPadFollower(bot, bot.Location).TryReversibleStep();
                    break;
                }
            }

            // The base patrol has dropped its follower. A blocked stair
            // hop must not keep resubmitting the same cached route either.
            if (_lingering || _targetPoint == null || _transitionPending) return;
            if (_route != null && (_routeIndex >= _route.Count || _route[_routeIndex] != goal)) return;
            if (ExitMode)
            {
                _route = null;
                _targetPoint = null;
                return;
            }
            _tooHot[_targetPoint.Name] = Core.Now + TooHotFor;
            _visited.Add(_targetPoint.Name);
            _route = null;
            _targetPoint = null;
        }

        // A random offset from a room marker can be on the wrong side of
        // a wall, on a trigger, or above the floor. Choose among tiles the
        // server can reach from the bot, including after combat drift.
        private Point3D RoomStep(PlayerBot bot)
        {
            var room = ZoneRegistry.AreaAt(_lingerAnchor.X, _lingerAnchor.Y);
            var loot = FindLootableCorpse(bot, LootSteerRange);
            int distance = Dist(bot.Location, _lingerAnchor);
            int choices = 0;
            var chosen = bot.Location;
            var nearest = distance;
            foreach (var p in Explore(bot, bot.Location, 128, out _))
            {
                if (Dist(bot.Location, p) <= ArrivalRange ||
                    ZoneFollower.HasTrigger(bot.Map, p) || !bot.Map.CanSpawnMobile(p.X, p.Y, p.Z))
                    continue;
                if (loot != null && Dist(loot.Location, p) <= 1 && Math.Abs(loot.Z - p.Z) <= 5)
                    return p;

                var d = Dist(p, _lingerAnchor);
                bool inside = room is { IsDungeonRoom: true }
                    ? room.Contains(p.X, p.Y) : d <= LingerShuffleRadius;
                if (inside)
                {
                    if (Utility.Random(++choices) == 0) chosen = p;
                }
                else if (choices == 0 && d < nearest && distance > LingerShuffleRadius)
                {
                    nearest = d;
                    chosen = p;
                }
            }
            return chosen;
        }

        protected override Point3D? SelectPatrolGoal(PlayerBot bot)
        {
            // -- 1. Room linger --
            if (_lingering)
            {
                if (Camper || Core.Now < _lingerUntil)
                {
                    return RoomStep(bot);
                }
                _lingering = false; // cleared the room — move on
            }

            // -- 2. Route in progress --
            if (_route != null)
            {
                if (_routeIndex >= _route.Count)
                {
                    _route = null;
                }
                else
                {
                    // Combat can carry the bot well off the route. If the
                    // next hop is out of A*'s reach, replan from here.
                    if (Dist(bot.Location, _route[_routeIndex]) > RouteDriftMax &&
                        !PlanRoute(bot, _targetPoint))
                    {
                        _route = null;
                        _targetPoint = null;
                    }
                    if (_route != null)
                    {
                        return _route[_routeIndex];
                    }
                }
            }

            // -- 3. Roll the next point on this floor --
            var p = DungeonRegistry.RollPoint(
                DungeonName, Level, bot.SkillTier, ExitMode, bot.Location, _visited);

            // Not back into the room it just ran out of. A few re-rolls
            // are enough; a floor with one room is a floor with one room.
            for (int tries = 0; tries < 3 && !ExitMode && p != null && IsTooHot(p.Name); tries++)
            {
                p = DungeonRegistry.RollPoint(
                    DungeonName, Level, bot.SkillTier, ExitMode, bot.Location, _visited);
            }
            _targetPoint = p;

            if (p == null)
            {
                if (ExitMode && !_warnedNoExit)
                {
                    _warnedNoExit = true;
                    Console.WriteLine(
                        $"[DungeonCrawler] {bot.Name}: no exit point on " +
                        $"{DungeonName} L{Level} — wandering until one is reachable");
                }
                return null;
            }

            // Exit mode fell back to a Descend-labeled pad (no ascend on
            // this floor — mislabeled stairs). Note it once; the landing
            // decides what the pad really was.
            if (ExitMode && p.Type == DestinationType.DungeonDescend &&
                !_notedWrongWayPad)
            {
                _notedWrongWayPad = true;
                Console.WriteLine(
                    $"[DungeonCrawler] {bot.Name}: no ascend on {DungeonName} " +
                    $"L{Level} — trying pad '{p.Name}' (mislabeled up-stair?)");
            }

            if (PlanRoute(bot, p))
            {
                return _route[_routeIndex];
            }

            // No graph coverage here — head straight at it and let A* /
            // stuck-recovery cope (the old behavior, kept as fallback).
            return p.Type == DestinationType.DungeonRoom ? p.ArrivalPoint ?? p.Location : p.Location;
        }

        // -------------------------------------------------------------------
        // Reached the current goal.
        //   Mid-route hop      → advance; base asks for the next hop.
        //   Level teleporter   → start the pad walk (the game teleports).
        //   Room point         → settle in to clear it: mark visited and
        //                        start the linger (a camper's never ends).
        //   Linger shuffle     → not claimed; base rolls the next shuffle.
        // -------------------------------------------------------------------
        private string _earlyArrivalLogged;

        // Combat and looting can temporarily replace the movement goal.
        // Rejoin the current hop before reporting a room or starting the
        // pad timer. Reaching a combat position does not finish a patrol leg.
        protected override bool PatrolGoalStale(PlayerBot bot, Point3D goal) =>
            !_lingering && !_transitionPending && _route != null &&
            _routeIndex < _route.Count && _route[_routeIndex] != goal;

        // Heading for a room drawn as an Area: stepping inside the outline
        // is arrival, the same rule the Traveler uses for a drawn shop.
        protected override bool PatrolGoalReachedEarly(PlayerBot bot, Point3D goal)
        {
            if (_roomPassage != null || _targetPoint == null || _route == null || _routeIndex != _route.Count - 1 ||
                _targetPoint.Type != DestinationType.DungeonRoom)
            {
                return false;
            }
            var area = ZoneRegistry.AreaForDestination(_targetPoint.Name, _targetPoint.Location);
            if (area is { IsDungeonRoom: true } && area.Contains(bot.X, bot.Y))
            {
                if (_earlyArrivalLogged != _targetPoint.Name)
                {
                    _earlyArrivalLogged = _targetPoint.Name;
                    Console.WriteLine($"[DungeonCrawler] {bot.Name}: inside '{area.Name}' — at the room");
                }
                return true;
            }
            return false;
        }

        // Inside a drawn dungeon floor every patrol leg walks the mesh.
        protected override bool? ZoneWalkOverride(PlayerBot bot, Point3D goal) =>
            ZoneRegistry.DungeonZoneAt(bot.Location) != null ||
            ZoneRegistry.DungeonZoneAt(goal) != null ? true : null;

        protected override bool OnPatrolGoalReached(PlayerBot bot)
        {
            if (_route != null && _routeIndex < _route.Count &&
                Dist(bot.Location, _route[_routeIndex]) > ArrivalRange &&
                !PatrolGoalReachedEarly(bot, _route[_routeIndex]))
                return false;

            if (_route != null && _routeIndex < _route.Count - 1)
            {
                _routeIndex++;
                // Densely-placed waypoints can leave the next hop(s) already
                // within arrival range — skip them now rather than burning a
                // 2s decision tick on each.
                while (_routeIndex < _route.Count - 1 &&
                       Dist(bot.Location, _route[_routeIndex]) <= ArrivalRange)
                {
                    _routeIndex++;
                }
                return false;
            }

            var p = _targetPoint;
            _route = null;
            if (p == null) return false;
            _targetPoint = null;

            if (p.Type == DestinationType.DungeonRoom && _roomPassage != null)
            {
                _roomAfterPad = p;
                BeginPadWalk(bot, _roomPassage.Location);
                return true;
            }

            if (p.Type == DestinationType.DungeonDescend ||
                p.Type == DestinationType.DungeonAscend)
            {
                if (DungeonRegistry.BelowKeepRoof(bot.Location, p.Location)) return false;
                BeginPadWalk(bot, p.Location);
                return true;
            }

            // A walk-in entrance reached on the way out: keep walking to the
            // tile. Once the bot stands outside the drawn dungeon floor the
            // "outside the dungeon" check hands it back to the road.
            if (p.Type == DestinationType.DungeonEntrance)
            {
                return false;
            }

            _visited.Add(p.Name);
            _lingering = true;
            _lingerAnchor = p.Type == DestinationType.DungeonRoom ? p.ArrivalPoint ?? p.Location : p.Location;
            _lingerUntil = Core.Now +
                TimeSpan.FromSeconds(Utility.RandomMinMax(LingerMinSeconds, LingerMaxSeconds));

            if (Camper)
            {
                Console.WriteLine(
                    $"[DungeonCrawler] {bot.Name}: camping {p.Name} in {DungeonName}");
            }

            return false;
        }

        private bool IsTooHot(string room) =>
            room != null && _tooHot.TryGetValue(room, out var until) && Core.Now < until;

        // Backed out of a room. Whatever the patrol was doing with that room
        // is over: the linger ends, the route to it is dropped, and it stays
        // off the roll for a while. The base behavior's flee carries the bot
        // out; the next patrol pick goes somewhere else.
        protected override void OnWithdrew(PlayerBot bot, Point3D room)
        {
            string name = _lingering
                ? DungeonRegistry.NearestPointOnFloor(room, 12)?.Name
                : _targetPoint?.Name;
            if (name != null)
            {
                _tooHot[name] = Core.Now + TooHotFor;
                _visited.Add(name);
                Console.WriteLine(
                    $"[DungeonCrawler] {bot.Name}: '{name}' is too hot, moving on");
            }
            _lingering = false;
            _route = null;
            _targetPoint = null;
        }

        // -------------------------------------------------------------------
        // Plan a waypoint-graph route from the bot to `target`, storing it
        // in _route (graph hops, then the target itself). Each hop is one
        // graph edge — short enough for PathFollower's 38-tile A* box.
        // False when the graph doesn't cover both ends (unauthored floor,
        // bot far off the graph, or disconnected components).
        // -------------------------------------------------------------------
        // Only bridge two distinct floor outlines via an authored stair
        // with a live trigger and a matching landing. Never infer a walk
        // through the rock from XY proximity, or chain automatic transfers.
        private BotDestination _roomPassage;
        private BotDestination _roomAfterPad;

        internal static BotDestination RoomPassage(PlayerBot bot, Point3D goal)
        {
            if (bot.Map != Map.Felucca || bot.X < 5120 || goal.X < 5120 ||
                ZoneRegistry.DungeonZoneAt(bot.Location) is not { } from ||
                ZoneRegistry.DungeonZoneAt(goal) is not { } to || from == to) return null;

            foreach (var stair in DestinationCatalog.All)
            {
                if (stair.Type is not (DestinationType.DungeonAscend or DestinationType.DungeonDescend) ||
                    stair.Target is not Point3D landing || Dist(bot.Location, stair.Location) > 160 ||
                    ZoneRegistry.DungeonZoneAt(stair.Location) != from ||
                    ZoneRegistry.DungeonZoneAt(landing) != to) continue;
                foreach (var pad in bot.Map.GetItemsInRange<Teleporter>(stair.Location, 0))
                    if (pad.Active && pad.Location == stair.Location && (pad.MapDest == null || pad.MapDest == bot.Map) &&
                        Dist(pad.PointDest, landing) <= 2 && Math.Abs(pad.PointDest.Z - landing.Z) <= 5)
                        return stair;
            }
            return null;
        }

        private bool PlanRoute(PlayerBot bot, BotDestination target)
        {
            _route = null;
            _routeIndex = 0;
            _roomPassage = null;
            if (target == null) return false;
            var goal = target.Type == DestinationType.DungeonRoom
                ? target.ArrivalPoint ?? target.Location : target.Location;
            if (!ExitMode && target.Type == DestinationType.DungeonRoom)
            {
                var surface = DungeonRegistry.RoomSurface(bot.Map, goal);
                // Keep the original range check centered on the authored XY.
                if (surface.X == goal.X && surface.Y == goal.Y) goal = surface;
                _roomPassage = RoomPassage(bot, surface);
                if (_roomPassage != null)
                {
                    // On a small landing the painted ledge may end before
                    // the pad. Let the exact stair walker handle the last
                    // few tiles, including the narrow approach.
                    _route = new List<Point3D> { Dist(bot.Location, _roomPassage.Location) <= 6
                        ? bot.Location : _roomPassage.Location };
                    return true;
                }
            }

            // A verified surface on this drawn floor can be reached by
            // corridor search even if a legacy graph anchor is at Z zero.
            if ((target.Type == DestinationType.DungeonRoom ||
                 target.Type == DestinationType.DungeonDescend || target.Type == DestinationType.DungeonAscend) &&
                ((ZoneRegistry.DungeonZoneAt(bot.Location) is { } here && ZoneRegistry.DungeonZoneAt(goal) == here) ||
                 (target.Dungeon == DungeonName && ZoneFollower.NeedsFloorApproach(bot, goal))))
            {
                _route = new List<Point3D> { goal };
                return true;
            }

            // Drawn dungeon floor with no waypoints under it: the zone
            // walker routes the whole way through the links, one hop.
            // Where the graph covers the floor the hops stay, because a
            // hop-long leg is what the engine fallback can still path if
            // the zone walker gives up; each hop walks the zones anyway.
            bool onDrawnFloor = ZoneRegistry.DungeonZoneAt(bot.Location) != null;
            bool zoneRoute = onDrawnFloor &&
                             ZoneRegistry.ZoneConnected(bot.Location, goal);

            var graph = WaypointRegistry.Graph;
            var start = graph?.NodeCount > 0 ? graph.FindNearestNode(bot.Location) : null;
            var end   = graph?.NodeCount > 0 ? graph.FindNearestNode(goal) : null;
            bool graphCovers = start != null && end != null &&
                               Dist(bot.Location, start.Location) <= RouteDriftMax &&
                               Dist(goal, end.Location) <= RouteDriftMax;
            // On a drawn floor a waypoint through the rock is not a way in:
            // the anchors must be reachable on the mesh too.
            if (graphCovers && onDrawnFloor &&
                (!ZoneRegistry.ZoneConnected(bot.Location, start.Location) ||
                 !ZoneRegistry.ZoneConnected(goal, end.Location)))
            {
                graphCovers = false;
            }
            // A short zone route beats hops; a long one keeps the hops so the
            // engine fallback still has legs it can path.
            if (zoneRoute && (!graphCovers || Dist(bot.Location, goal) <= 60))
            {
                _route = new List<Point3D> { goal };
                _routeIndex = 0;
                return true;
            }
            var names = graphCovers ? graph.FindPath(start.Name, end.Name) : null;

            if (names == null || names.Count == 0)
            {
                if (zoneRoute)
                {
                    _route = new List<Point3D> { goal };
                    _routeIndex = 0;
                    return true;
                }
                return false;
            }

            var route = new List<Point3D>(names.Count + 1);
            foreach (var name in names)
            {
                var node = graph.Get(name);
                if (node != null)
                {
                    route.Add(node.Location);
                }
            }
            route.Add(goal);

            _route = route;
            _routeIndex = 0;

            // Skip leading hops already within arrival range — the first
            // hop is the NEAREST node to the bot, so it's usually satisfied
            // the moment the route is planned. Without the skip, a bot that
            // lands on top of its anchor waypoint starts its route on a
            // no-op hop.
            while (_routeIndex < route.Count - 1 &&
                   Dist(bot.Location, route[_routeIndex]) <= ArrivalRange)
            {
                _routeIndex++;
            }

            return true;
        }

        private static int Dist(Point3D a, Point3D b)
        {
            int dx = a.X - b.X; if (dx < 0) dx = -dx;
            int dy = a.Y - b.Y; if (dy < 0) dy = -dy;
            return dx > dy ? dx : dy;
        }

        // -------------------------------------------------------------------
        // Start the walk onto a Descend/Ascend teleporter pad. Freezes the
        // decision tick and hands the last few tiles to a fast pad timer so
        // the bot steps exactly ONTO the tile (patrol arrival stops 2 short).
        // -------------------------------------------------------------------
        private void BeginPadWalk(PlayerBot bot, Point3D pad)
        {
            _transitionPending = true;
            HaltMovement();

            _padStartSequence = bot.WorldMoveSequence;
            _padTile      = pad;
            _lastPadCheck = _padStartedAt = Core.Now;
            _padWaits     = 0;
            _padFollower  = new DungeonPadFollower(bot, pad);
            _startingOnPad = bot.Location == pad;

            StopPadTimer();
            _padTimer = Timer.DelayCall(PadStepInterval, PadStepInterval, () => PadStep(bot));
        }

        // One beat of the pad walk: detect the teleport, otherwise take a
        // step toward the exact pad tile (range 0).
        private void PadStep(PlayerBot bot)
        {
            if (bot == null || bot.Deleted || !bot.Alive ||
                bot.Map == null || bot.Map == Map.Internal)
            {
                StopPadTimer();
                return;
            }

            if (PadCheck(bot)) return;

            _padFollower ??= new DungeonPadFollower(bot, _padTile);
            if (_startingOnPad && bot.Location == _padTile)
            {
                if (_padFollower.TryLeaveLanding()) _startingOnPad = false;
                return;
            }
            _startingOnPad = false;
            _padFollower.Follow(false, 0);

            // The teleporter fires DURING the move (OnMoveOver) — check
            // again right away so the landing resolves this beat.
            PadCheck(bot);
        }

        // What is actually at the pad tile: the teleporter (its Z and
        // whether it is on) and anyone standing on it.
        private string PadItemsNote(PlayerBot bot)
        {
            var map = bot.Map;
            if (map == null)
            {
                return "no map";
            }
            var parts = new List<string>();
            foreach (var t in map.GetItemsInRange<Teleporter>(_padTile, 0))
            {
                parts.Add($"teleporter z {t.Z}{(t.Active ? "" : " OFF")}");
            }
            foreach (var m in map.GetMobilesInRange(_padTile, 0))
            {
                if (m != bot)
                {
                    parts.Add($"{m.Name} on it");
                }
            }
            return parts.Count == 0 ? "no teleporter on the tile" : string.Join(", ", parts);
        }

        // A step onto a teleporter is only taken on purpose: the pad this
        // crawler is walking onto right now. Anything else (a stair tile on
        // the way across a room, the exit pad beside a fight) is refused,
        // so a crawler doesn't fall down a level or out of the dungeon by
        // accident.
        // A stair is often a strip of teleporter tiles, and the way to the
        // chosen one can cross its neighbours, so any tile of the same
        // stair (within two of it) is fine.
        public bool MayStepOnto(Point3D tile) =>
            _transitionPending && Dist(tile, _padTile) <= 2;

        // Jump/timeout check, run every pad-timer beat and (as a backstop)
        // every decision tick while a transition is pending. Returns true if
        // it handled the bot (landed or gave up).
        private bool PadCheck(PlayerBot bot)
        {
            // A relocation while approaching the stair requires landing
            // resolution, even on a short hop or a change of elevation.
            if (bot.WorldMoveSequence != _padStartSequence)
            {
                ResolveLanding(bot);
                return true;
            }

            // During world load the timer queue can stop for longer than
            // the entire approach window. Count at most two missed beats
            // per check so the bot still gets a chance to move.
            var elapsed = Core.Now - _lastPadCheck;
            _lastPadCheck = Core.Now;
            var allowance = PadStepInterval + PadStepInterval;
            if (elapsed > allowance) _padStartedAt += elapsed - allowance;

            // On/near the pad but nothing happened — missing or inactive
            // Teleporter item. Resume the crawl rather than loiter forever.
            if (Core.Now - _padStartedAt > PadTimeout)
            {
                // Another bot is parked on the stair tile — wait our turn a
                // few rounds before giving up on the pad.
                if (_padWaits < PadMaxWaits &&
                    TravelerBehavior.PadOccupiedByOther(bot, _padTile))
                {
                    _padWaits++;
                    _padStartedAt = Core.Now;
                    return false;
                }

                Console.WriteLine(
                    $"[DungeonCrawler] {bot.Name}: teleporter at {_padTile} " +
                    $"({DungeonName} L{Level}) never fired — resuming crawl " +
                    $"[standing {bot.Location}, {Dist(bot.Location, _padTile)} tiles off, " +
                    $"{(bot.Combatant != null ? "in a fight" : "no fight")}, {PadItemsNote(bot)}]");
                StuckTelemetry.Record(bot, "pad_timeout",
                    $"{DungeonName} L{Level} pad {_padTile}");
                AbortTransition();
                return true;
            }

            return false;
        }

        // -------------------------------------------------------------------
        // The teleporter carried the bot somewhere. Where it landed decides
        // the outcome:
        //   near a known interior point → SAME crawler instance, re-scoped
        //     to that dungeon+level (run timer + exit mode preserved);
        //   nowhere near one → the surface: the crawl is over, revert to a
        //     Traveler (the loop-breaker's only de-conversion point).
        // -------------------------------------------------------------------
        private void ResolveLanding(PlayerBot bot)
        {
            StopPadTimer();
            _padFollower = null;

            var pendingRoom = _roomAfterPad;
            var expected = _roomPassage?.Target;
            _roomAfterPad = _roomPassage = null;
            // The jump is handled here. Without this the next tick still
            // compared against where the bot stood before the stair walk,
            // called a deliberate transition a stray, and resolved the
            // same landing twice.
            _lastTickLoc = bot.Location;
            _lastTickMap = bot.Map;
            _lastWorldMove = bot.WorldMoveSequence;

            // If an explicit crossing still takes us out to an isolated
            // entrance, walk back via its actual return stair
            // before a surface traveler can rescue to an unrelated road.
            if (_transitionPending && bot.Map == Map.Felucca &&
                DungeonRegistry.IsRemoteExit(bot.Location))
            {
                Point3D? back = null;
                foreach (var stair in bot.Map.GetItemsInRange<Teleporter>(bot.Location, 2))
                {
                    if (!stair.Active || stair.MapDest != bot.Map ||
                        Dist(stair.PointDest, _padTile) > 2 ||
                        Math.Abs(stair.PointDest.Z - _padTile.Z) > 8 ||
                        Math.Abs(stair.Z - bot.Z) > 8) continue;
                    if (!back.HasValue || Dist(bot.Location, stair.Location) < Dist(bot.Location, back.Value))
                        back = stair.Location;
                }
                if (back.HasValue)
                {
                    BeginPadWalk(bot, back.Value);
                    return;
                }
            }

            // Same-floor first: levels sit side by side on the map, so the
            // 2D-nearest point can be through a wall on another floor.
            var p = DungeonRegistry.NearestPointOnFloor(bot.Location, 30)
                    ?? DungeonRegistry.NearestPoint(bot.Location, 30);

            // No point within 30 tiles — but interior points reachable ON
            // FOOT from here mean we landed on another dungeon floor (the
            // surface graph is a separate component with no interior
            // points, so this can't false-positive on a real climb-out).
            if (p == null)
            {
                var pool = DungeonRegistry.ReachablePoints(bot.Location);
                if (pool.Count > 0)
                {
                    p = pool[0];
                }
            }

            if (p != null)
            {
                string from = $"{DungeonName}|{Level}";
                string to = $"{p.Dungeon}|{p.Level}";

                // Revolving door: back on the floor we left one transition
                // ago (A→B→A). Bounces don't count as climb progress, and
                // two straight in exit mode mean the stairs are a trap —
                // walk out "off-screen" instead of spinning forever.
                bool bounce = string.Equals(to, _floorPrev2, StringComparison.OrdinalIgnoreCase);
                _floorBounces = bounce ? _floorBounces + 1 : 0;
                _floorPrev2 = from;
                _floorPrev = to;

                DungeonName = p.Dungeon;
                ResumeAfterTransition(p.Level, refreshExitWindow: !bounce);
                Console.WriteLine(
                    $"[DungeonCrawler] {bot.Name}: now on L{Level} of {DungeonName}" +
                    (bounce ? $" (bounce {_floorBounces})" : ""));

                if (!ExitMode && pendingRoom != null && expected is Point3D landing &&
                    bot.Map == Map.Felucca && Dist(bot.Location, landing) <= 2 &&
                    Math.Abs(bot.Z - landing.Z) <= 5)
                {
                    _targetPoint = pendingRoom;
                    var marker = pendingRoom.ArrivalPoint ?? pendingRoom.Location;
                    var surface = DungeonRegistry.RoomSurface(bot.Map, marker);
                    _route = new List<Point3D> { Dist(surface, marker) == 0 ? surface : marker };
                    _routeIndex = 0;
                }
                if (ExitMode && _floorBounces >= 2)
                {
                    Console.WriteLine(
                        $"[DungeonCrawler] {bot.Name}: revolving door on the way out of " +
                        $"{DungeonName} — rescuing to the surface");
                    _floorBounces = 0;
                    RescueToSurface(bot, "revolving door");
                }
            }
            else if (DungeonRegistry.IsInDungeon(bot))
            {
                // Nothing authored near the landing but we're still inside a
                // dungeon region — an unauthored floor, not the surface.
                // Reverting to Traveler here strands it (no waypoints to plan
                // with → MAROONED rescue to a random moongate). Stay a
                // crawler scoped to the region and hunt locally; the run
                // timer and exit rescue still bound the stay.
                var regionName = bot.Region?.Name;
                DungeonName = string.IsNullOrEmpty(regionName)
                    ? "Unknown Dungeon"
                    : regionName;
                ResumeAfterTransition(0);
                Console.WriteLine(
                    $"[DungeonCrawler] {bot.Name}: landed on an unauthored floor — " +
                    $"hunting locally in {DungeonName}");
                StuckTelemetry.Record(bot, "unauthored_floor", DungeonName);
            }
            else
            {
                bot.Behavior = new TravelerBehavior { DungeonZoneGraceUntil = Core.Now + TimeSpan.FromMinutes(3) };
                Console.WriteLine(
                    $"[DungeonCrawler] {bot.Name}: climbed out to the surface");
            }
        }

        // Re-scope the same crawler instance to the floor it landed on —
        // run timer + exit mode preserved. Only a NON-bounce transition
        // refreshes the exit watchdog; a ping-pong pair of stairs used to
        // reset it every trip and starve the rescue.
        private void ResumeAfterTransition(int newLevel, bool refreshExitWindow = true)
        {
            Level = newLevel;
            _targetPoint = null;
            _route = null;
            _lingering = false;
            _visited.Clear();       // new floor, fresh sweep
            _looted.Clear();        // last floor's corpses are behind us
            _warnedNoExit = false;
            _notedWrongWayPad = false;
            _transitionPending = false;
            if (ExitMode && refreshExitWindow)
            {
                _exitModeSince = Core.Now; // made floor progress — fresh window
            }
            HaltMovement(); // start fresh on the new floor next tick
        }

        // -------------------------------------------------------------------
        // Dead end: no way out was found (exit watchdog, revolving door,
        // hard-stuck — `why` says which). Move the bot to its dungeon's
        // surface entrance (matched by Dungeon tag prefix — "Despise lvl1"
        // finds the "Despise" entrance) and hand it back to a Traveler.
        // Mirrors Traveler's own LOST rescue. Returns false when there is
        // nowhere at all to rescue to.
        // -------------------------------------------------------------------
        private bool RescueToSurface(PlayerBot bot, string why)
        {
            BotDestination entrance = null;
            foreach (var d in DestinationCatalog.All)
            {
                if (d.Type != DestinationType.DungeonEntrance) continue;
                if (string.IsNullOrEmpty(d.Dungeon)) continue;
                if (DungeonName.StartsWith(d.Dungeon, StringComparison.OrdinalIgnoreCase))
                {
                    entrance = d;
                    break;
                }
            }

            if (entrance == null)
            {
                // No entrance authored for this dungeon (Khaldun, Terathan
                // Keep — reached via passages, no surface record). Take the
                // long way home instead of wandering forever: a random
                // moongate, same precedent as the Traveler's MAROONED rescue.
                var gates = MoongateTravel.AllMoongates();
                if (gates.Count == 0) return false;
                var gate = gates[Utility.Random(gates.Count)];

                // Era-true first: recall out of the dungeon — the single
                // most iconic escape in UO ("kal ort por" from three
                // levels down). Silent teleport only for a bot with no
                // magic and no scroll.
                if (MagicTravel.EmergencyEscape(bot, gate))
                {
                    Console.WriteLine(
                        $"[DungeonCrawler] {bot.Name}: no way up from {DungeonName} " +
                        $"L{Level} — recalling out");
                    StuckTelemetry.Record(bot, "exit_gate_rescue",
                        $"{why} — {DungeonName} L{Level} → {gate.Name} (recall)");
                    HaltMovement();
                    // The crawler keeps ticking through the cast beat —
                    // re-arm both watchdogs so they can't fire a second
                    // recall (and burn a second scroll) mid-mantra.
                    _exitModeSince = Core.Now;
                    _hardStuckAnchorAt = Core.Now;
                    return true; // the recall sequence attaches the fresh Traveler
                }

                Console.WriteLine(
                    $"[DungeonCrawler] {bot.Name}: no way up from {DungeonName} " +
                    $"L{Level} and no entrance authored — emerging at moongate " +
                    $"'{gate.Name}'");
                StuckTelemetry.Record(bot, "exit_gate_rescue",
                    $"{why} — {DungeonName} L{Level} → {gate.Name}");
                HaltMovement();
                bot.MoveToWorld(gate.ArrivalPoint ?? gate.Location, bot.Map);
                bot.Behavior = new TravelerBehavior { DungeonZoneGraceUntil = Core.Now + TimeSpan.FromMinutes(3) };
                return true;
            }

            if (MagicTravel.EmergencyEscape(bot, entrance))
            {
                Console.WriteLine(
                    $"[DungeonCrawler] {bot.Name}: no way up from {DungeonName} " +
                    $"L{Level} — recalling out");
                StuckTelemetry.Record(bot, "exit_rescue",
                    $"{why} — {DungeonName} L{Level} → {entrance.Name} (recall)");
                HaltMovement();
                _exitModeSince = Core.Now;
                _hardStuckAnchorAt = Core.Now;
                return true;
            }

            Console.WriteLine(
                $"[DungeonCrawler] {bot.Name}: no way up from {DungeonName} " +
                $"L{Level} — emerging at {entrance.Name}");
            StuckTelemetry.Record(bot, "exit_rescue",
                $"{why} — {DungeonName} L{Level} → {entrance.Name}");
            HaltMovement();
            bot.MoveToWorld(entrance.Location, bot.Map);
            bot.Behavior = new TravelerBehavior { DungeonZoneGraceUntil = Core.Now + TimeSpan.FromMinutes(3) };
            return true;
        }

        // Clear the transition freeze without moving — used when the pad
        // never teleported the bot.
        private void AbortTransition()
        {
            _roomAfterPad = _roomPassage = null;
            StopPadTimer();
            _padFollower = null;
            _transitionPending = false;
            _targetPoint = null;
            _route = null;
        }

        private void StopPadTimer()
        {
            if (_padTimer != null)
            {
                _padTimer.Stop();
                _padTimer = null;
            }
        }

        // -------------------------------------------------------------------
        // Re-derive dungeon + level from the nearest interior point. This is
        // the proximity form of the design's "entered-area re-scope" — it
        // recovers a crawler that was rebuilt from its saved name alone.
        // -------------------------------------------------------------------
        private bool TryRecoverContext(PlayerBot bot)
        {
            var p = DungeonRegistry.NearestPointOnFloor(bot.Location, 30)
                    ?? DungeonRegistry.NearestPoint(bot.Location, 30);

            // Nothing close by — adopt any point on this walkable floor
            // (the entry landing can be a fair walk from the first room).
            if (p == null)
            {
                var pool = DungeonRegistry.ReachablePoints(bot.Location);
                if (pool.Count > 0)
                {
                    p = pool[0];
                }
            }

            if (p == null) return false;
            DungeonName = p.Dungeon;
            Level = p.Level;
            Console.WriteLine(
                $"[DungeonCrawler] {bot.Name}: recovered context → {DungeonName} L{Level}");
            return true;
        }
    }
}
