// =========================================================================
// PKBehavior.cs — the player-killer bot.
//
// A predatory bot that patrols the roads hunting players and other bots,
// goes criminal/red as it kills, and is hunted by guards in return.
//
// LIFECYCLE
//   PATROL   — wander the waypoint graph (road-weighted) scanning for a
//              victim every step.
//   HUNT     — a victim was scored and chosen; close distance and attack.
//   FLEE     — the fight turned bad (low HP, or guards/help arrived);
//              break off and run.
//   LOOT     — victim is dead; step onto the corpse and grab gold.
//
// VICTIM SCORING — a PK is an opportunist, not an omniscient killer. It
// scores candidates and prefers the easy mark: isolated, wounded,
// lower-tier, outside a guard zone. It never targets other PKs or anything
// a guard would protect.
//
// NOTORIETY — PKs are NOT exempt from UO's criminal/murderer system.
// Attacking an innocent flags them criminal; kills accrue toward red.
// Guards handle reds in town. We don't code that — we just don't bypass it.
//
// GANGS — a PK can belong to a gang (set by the spawner). Gang members
// share aggro: nearby gang-mates join a fight and cover different
// opponents when more blues arrive.
// =========================================================================

using System;
using System.Collections.Generic;
using Server;
using Server.Items;
using Server.Mobiles;
using Server.Multis;
using Server.Spells;
using Server.Spells.Second;

namespace Server.CustomBots
{
    public partial class PKBehavior : PlayerBotBehavior
    {
        public override string SerializableName => "PK";

        // ---- Tunables ----------------------------------------------------

        // How far the PK scans for victims.
        private static int SightRange => Core.GlobalUpdateRange;

        // Flee when HP drops below this fraction of max.
        private const double FleeHealthPct = 0.35;

        // A victim is "isolated" (preferred) if fewer than this many other
        // players/bots are near them.
        private const int IsolationThreshold = 2;

        // ---- Gang --------------------------------------------------------
        // Gang id; 0 = solo. Gang-mates share the same non-zero id. Set by
        // the spawner at creation.
        public int GangId { get; set; }

        // How far a gang-mate will be pulled in to converge on a victim.
        private const int GangConvergeRange = 20;

        // ---- Pack + crowd rules ------------------------------------------
        // Solo reds and pairs take on one or two blues. Larger packs
        // will fight up to their own numbers.
        private const int PackRange = 26;         // fellow reds this close = pack
        private const int CrowdRange = 12;        // blues this close = the crowd
        private const int CrowdRetreatCount = 3;  // minimum crowd for retreat

        // The editor-drawn leash. When set, the PK prowls ONLY inside this
        // area and never walks toward a town.
        private PKSpawnDef _hunt;
        private DateTime _nextRoamPick;
        private Point3D _roamTarget;

        // ---- State -------------------------------------------------------
        private enum Phase { Patrol, Hunt, Flee, Loot }
        private Phase _phase = Phase.Patrol;

        private Mobile _victim;        // current hunt/loot target
        private Corpse _lootCorpse;    // corpse being looted
        // Where the body actually fell. NOT the victim's Location — a
        // killed bot becomes a ghost and starts drifting immediately, so
        // looking "near the victim" was looking near a ghost walking away
        // from its own corpse.
        private Point3D _killSpot;
        // A corpse we cannot reach (fell off a ledge, blocked by a door)
        // must not hold the whole brain in the Loot phase forever.
        private DateTime _lootUntil = DateTime.MinValue;
        private static readonly TimeSpan LootWalkLimit = TimeSpan.FromSeconds(25);
        private DateTime _nextScan = DateTime.MinValue;
        private readonly List<Mobile> _pursuers = new();
        private Timer _escapeTimer;
        private Direction _escapeHeading;
        private DateTime _runUntil;
        private DateTime _nextTauntAt = DateTime.MinValue;

        // ---- Combat kit (Red Mage casting, dexxer self-care) ----
        private DateTime _nextCastAt = DateTime.MinValue;

        private Server.Spells.Spell _pendingSpell;
        private Mobile _tracked;
        private Point3D _lastPosition;
        private DateTime _nextHold, _nextPoison, _nextCombo, _boltDue;
        private static int SpellRange => Core.T2A ? 10 : 12;
        private const string Explosion = "Server.Spells.Sixth.ExplosionSpell";
        private const string Bolt = "Server.Spells.Sixth.EnergyBoltSpell";
        private const string Poison = "Server.Spells.Third.PoisonSpell";
        private const string Hold = "Server.Spells.Fifth.ParalyzeSpell";
        private const string Lightning = "Server.Spells.Fourth.LightningSpell";
        private const string Fireball = "Server.Spells.Third.FireballSpell";
        private DateTime _nextCareAt = DateTime.MinValue;

        // ---- Dungeon-mouth ambush ----
        // Every so often a roaming crew walks to a dungeon entrance and
        // lurks it — jumping travelers coming out with their loot. The
        // field PK's whole reason for carrying Tracking.
        private Point3D _ambushSpot;
        private string _ambushName;
        private DateTime _ambushDeadline;   // give up if the walk drags
        private DateTime _lurkUntil;        // set on arrival
        private bool _atAmbush;
        private DateTime _nextAmbushRoll = DateTime.MinValue;

        // The patrol uses a Traveler under the hood for road navigation.
        private TravelerBehavior _patrol;

        private static readonly TimeSpan ScanInterval = TimeSpan.FromSeconds(1.5);
        private static readonly TimeSpan ClearTime = TimeSpan.FromSeconds(3);
        private static readonly TimeSpan TauntCooldown = TimeSpan.FromSeconds(8);

        public override string GetStatusLine(PlayerBot bot)
        {
            var gang = GangId != 0 ? $" (gang {GangId})" : "";
            return _phase switch
            {
                Phase.Hunt when _victim != null && !_victim.Deleted =>
                    $"PK — hunting {_victim.Name}{gang}",
                Phase.Hunt => $"PK — hunting{gang}",
                Phase.Flee => $"PK — fleeing{gang}",
                Phase.Loot => $"PK — looting a kill{gang}",
                _ when _errand != Errand.None => $"PK — {ErrandStatus}{gang}",
                _ when _atAmbush => $"PK — ambushing {_ambushName}{gang}",
                _          => $"PK — prowling for prey{gang}",
            };
        }

        public PKBehavior()
        {
            ChatCategories  = new[] { "pk_taunt" };
            ChatChance      = 0.0;   // taunts are fired explicitly, not ambient
            MinChatCooldown = TimeSpan.FromSeconds(8);
            MaxChatCooldown = TimeSpan.FromSeconds(30);
        }

        public override void OnAttached(PlayerBot bot)
        {
            StopChase();
            StopEscape();
            base.OnAttached(bot);
            // A spawned PK is a career murderer, not a first-timer: enough
            // murder counts to be RED from the start (red = Kills >= 5), so
            // the roads carry visible red hunters immediately instead of
            // greys that only redden after their first few murders.
            if (bot.Kills < 5)
            {
                bot.Kills = Utility.RandomMinMax(5, 20);
            }
            // The camp anchor: dungeon-spawned reds hold their hall.
            _camp = HoldsBank(bot) ? ((PlayerBotSpawner)bot.Spawner).Location : bot.Location;

            // Pick up the editor-drawn hunt leash for this spawn point, if
            // any — a leashed PK never uses the road patrol at all.
            _hunt = PKSpawnData.HuntAreaFor(bot.Location);

            // Patrol via an internal Traveler — reuse all the road
            // navigation, waypoint following, and fluid movement.
            //
            // Subordinate: this Traveler steers the feet and nothing else.
            // Left unmarked it reassigns bot.Behavior on its own — becoming a
            // defender when attacked, a Visitor on arrival, a crawler at a
            // dungeon mouth — and since it is NOT the bot's behaviour, each
            // of those threw away the PK brain instead of its own. That is
            // where repaired reds kept going.
            //
            // Detach first: OnAttached runs again when the backstop in
            // TickPatrol restores this brain, and a stale patrol still holds
            // a step timer that would go on driving the feet unseen.
            NewPatrol(bot);
            _phase = Phase.Patrol;
            _pendingSpell = null;
            TakeStock(bot);
        }

        // ---- Something to fight with -------------------------------------
        // Looked up once a decision. A red with no reagents fights with its
        // weapon, and one with no weapon either does not fight at all.
        private bool _armed, _casts, _shoots;

        private void TakeStock(PlayerBot bot)
        {
            var weapon = CombatAid.Weapon(bot);
            bool usable = CombatAid.Usable(bot, weapon);
            _casts = CombatAid.CanAttackWithMagic(bot);
            _shoots = usable && weapon is BaseRanged && bot.Skills[SkillName.Archery].Base >= 50.0;
            _armed = usable || _casts;
        }

        public override void OnDetached(PlayerBot bot)
        {
            StopChase();
            StopEscape();
            StopErrandWalk();
            _patrol?.OnDetached(bot);
            _pendingSpell = null;
            base.OnDetached(bot);
        }

        public override void Tick(PlayerBot bot)
        {
            if (bot.Map == null || bot.Map == Map.Internal) return;
            if (!bot.Alive) return;

            // Check before patrol retaliation, loot or helping a packmate.
            // Four blues focusing one red are dangerous even at full HP.
            RefreshPursuers(bot);
            TakeStock(bot);
            if (_phase != Phase.Flee && !MakingStand && _pursuers.Count > 0 &&
                (!_armed || _pursuers.Count >= 4 ||
                 (_pursuers.Count >= CrowdRetreatCount && _pursuers.Count > PackSize(bot)) ||
                 (bot.HitsMax > 0 && bot.Hits < bot.HitsMax * FleeHealthPct)))
            {
                BeginFlee(bot, _pursuers[0]);
                return;
            }

            // Recover between fights too, including after the opponent dies.
            if (_phase is Phase.Patrol or Phase.Loot && bot.Combatant == null &&
                (bot.Poisoned || bot.Hits < bot.HitsMax * 0.65) && CombatAid.RedCaster(bot))
            {
                TryCombatCare(bot);
                if (bot.Spell != null)
                {
                    return;
                }
            }

            switch (_phase)
            {
                case Phase.Patrol: TickPatrol(bot); break;
                case Phase.Hunt:   TickHunt(bot);   break;
                case Phase.Flee:   TickFlee(bot);   break;
                case Phase.Loot:   TickLoot(bot);   break;
            }
        }

        // Pack cohesion + dungeon camping state.
        private Point3D _camp;
        private DateTime _nextPackMove;
        private DateTime _nextCampShuffle;

        // ---- PATROL ------------------------------------------------------
        private void TickPatrol(PlayerBot bot)
        {
            // Check before camping, moving or fighting wildlife. An early
            // return from any of those activities must not hide a fight.
            if (Core.Now >= _nextScan)
            {
                _nextScan = Core.Now + ScanInterval;
                TryBeginPackHunt(bot);
                if (_phase == Phase.Hunt) return;
            }

            // Someone who hit us and then shut the door is out of the fight.
            // So is anyone a recall left far behind, and any player while
            // there is nothing to fight them with.
            if (bot.Combatant is Mobile other &&
                (Sheltered(bot, other) || !bot.InRange(other.Location, SightRange + 6) ||
                 !_armed && other is PlayerMobile))
            {
                bot.Combatant = null;
            }

            if (bot.Combatant is Mobile threat && threat.Alive &&
                !threat.Deleted && threat.Map == bot.Map)
            {
                TryCombatCare(bot);
                TryCombatMagic(bot, threat);
                if (bot.Spell != null)
                {
                    return;
                }
                RearmWeapon(bot);
                if (!bot.InRange(threat.Location, 1) &&
                    bot.Skills[SkillName.Archery].Base < 50.0)
                {
                    var td = bot.GetDirectionTo(threat);
                    if (bot.Direction != td) bot.Direction = td;
                    bot.Move(td);
                }
                return;
            }

            if (TickSupplies(bot))
            {
                return;
            }

            // Dungeon reds CAMP their hall instead of road-patrolling: the
            // patrol Traveler's surface destination rolls would churn
            // (everything is unreachable from a dungeon component) and its
            // maroon-rescue would teleport the red OUT of the dungeon.
            // Camping the spawn room and jumping whoever walks in is
            // exactly what dungeon PKs did anyway.
            // So does the crowd at the pirates' bank. On patrol it Recalled
            // away the moment it spawned and left the place empty.
            if (DungeonRegistry.IsInDungeon(bot) || HoldsBank(bot) && RedTerritory.Contains(bot.Location))
            {
                TickDungeonCamp(bot);
                return;
            }

            // Leashed to an editor-drawn hunt area: prowl inside the
            // polygon, never toward a town. Replaces the road patrol
            // entirely for these reds.
            if (_hunt != null)
            {
                TickHuntAreaRoam(bot);
                return;
            }

            // Guard-aware patrol: if the PK has wandered into a guarded
            // region (the town-spanning waypoint graph can route it
            // through Britain etc.), abandon the current route and head
            // back out to the wilds. A PK never loiters in town — that's
            // where it gets guard-whacked, and it can't hunt there anyway.
            if (IsGuarded(bot))
            {
                RetreatFromTown(bot);
                return;
            }

            // Dungeon-mouth ambush: either lurking one now (TickAmbush
            // owns the tick), walking to one (fall through — the patrol
            // Traveler is driving the trip), or rolling whether to start.
            if (_ambushSpot != Point3D.Zero)
            {
                if (TickAmbush(bot))
                {
                    return;
                }
            }
            else if (Core.Now >= _nextAmbushRoll)
            {
                _nextAmbushRoll = Core.Now +
                    TimeSpan.FromMinutes(Utility.RandomMinMax(6, 12));
                if (Utility.RandomDouble() < 0.35)
                {
                    TryBeginAmbush(bot);
                }
            }

            // Pack cohesion: reds roam in gangs. When a fellow red is
            // nearby but drifting away, close ranks instead of walking the
            // route this tick — packs stay packs, and a gang of three is a
            // lot harder for a group of blues to mob than a lone red.
            if (Core.Now >= _nextPackMove)
            {
                _nextPackMove = Core.Now + TimeSpan.FromSeconds(8);
                var mate = NearestPackmate(bot);
                if (mate != null && !bot.InRange(mate.Location, 12))
                {
                    var dir = bot.GetDirectionTo(mate.Location);
                    bot.Direction = dir;
                    bot.Move(dir);
                    bot.Move(dir);
                    return;
                }
            }

            // Drive the underlying Traveler so the PK keeps moving.
            _patrol?.Tick(bot);

            // Backstop. Subordinate stops the Traveler's own handoffs, but it
            // calls out to travel helpers that assign Behavior too, and a red
            // that quietly stops being a PK is the whole bug. If anything took
            // the brain, take it back. Cheap, and it can only fire when
            // something is actually wrong — so the line is worth reading.
            if (bot.Behavior != this)
            {
                Console.WriteLine(
                    $"[pk] {bot.Name}: patrol handed the brain to " +
                    $"'{bot.Behavior?.SerializableName ?? "none"}' — taking it back");
                bot.Behavior = this;
                return;
            }
        }

        // Prowl the editor-drawn hunt polygon: pick a random interior point
        // and walk to it, staying inside the leash. Reds bunch up (pack
        // cohesion) so a drawn area holds a gang, not scattered singles.
        private void TickHuntAreaRoam(PlayerBot bot)
        {
            // Outside the leash (spawn scatter, a knockback) — walk back in.
            if (!_hunt.Contains(bot.X, bot.Y))
            {
                var home = bot.GetDirectionTo(_hunt.Centroid());
                bot.Direction = home;
                bot.Move(home);
                bot.Move(home);
                return;
            }

            // Close ranks with a nearby packmate first.
            if (Core.Now >= _nextPackMove)
            {
                _nextPackMove = Core.Now + TimeSpan.FromSeconds(8);
                var mate = NearestPackmate(bot);
                if (mate != null && _hunt.Contains(mate.X, mate.Y) &&
                    !bot.InRange(mate.Location, 6))
                {
                    var dir = bot.GetDirectionTo(mate.Location);
                    bot.Direction = dir;
                    bot.Move(dir);
                    bot.Move(dir);
                    return;
                }
            }

            if (Core.Now >= _nextRoamPick || _roamTarget == Point3D.Zero ||
                bot.InRange(_roamTarget, 3))
            {
                _roamTarget = RandomPointInHunt(bot);
                _nextRoamPick = Core.Now +
                    TimeSpan.FromSeconds(Utility.RandomMinMax(6, 14));
            }
            if (_roamTarget != Point3D.Zero && !bot.InRange(_roamTarget, 2))
            {
                var dir = bot.GetDirectionTo(_roamTarget);
                bot.Direction = dir;
                bot.Move(dir);
            }
        }

        private Point3D RandomPointInHunt(PlayerBot bot)
        {
            if (_hunt.Hunt == null || _hunt.Hunt.Length < 3)
            {
                return _hunt.Location;
            }
            int minX = int.MaxValue, minY = int.MaxValue;
            int maxX = int.MinValue, maxY = int.MinValue;
            foreach (var p in _hunt.Hunt)
            {
                minX = Math.Min(minX, p.X); maxX = Math.Max(maxX, p.X);
                minY = Math.Min(minY, p.Y); maxY = Math.Max(maxY, p.Y);
            }
            for (int i = 0; i < 12; i++)
            {
                int x = Utility.RandomMinMax(minX, maxX);
                int y = Utility.RandomMinMax(minY, maxY);
                if (_hunt.Contains(x, y))
                {
                    return new Point3D(x, y, bot.Z);
                }
            }
            return _hunt.Centroid();
        }

        // ---- Dungeon-mouth ambush ----

        // Returns true when this tick was consumed by lurking. While the
        // crew is still WALKING to the mouth, returns false so the patrol
        // Traveler keeps driving the trip.
        private bool TickAmbush(PlayerBot bot)
        {
            if (!_atAmbush)
            {
                if (bot.InRange(_ambushSpot, 12))
                {
                    _atAmbush = true;
                    _lurkUntil = Core.Now +
                        TimeSpan.FromMinutes(Utility.RandomMinMax(4, 8));
                    Console.WriteLine(
                        $"[pk] {bot.Name} lurking the mouth of '{_ambushName}'");
                }
                else if (Core.Now >= _ambushDeadline)
                {
                    // The walk dragged (bad route, a running fight on the
                    // way) — give it up and go back to prowling.
                    ClearAmbush(bot);
                }
                return false;
            }

            if (Core.Now >= _lurkUntil)
            {
                ClearAmbush(bot);
                return false;
            }

            // Lurking the mouth: shuffle like the dungeon camp, keep
            // scanning for prey stepping out with its loot.
            if (Core.Now >= _nextCampShuffle)
            {
                _nextCampShuffle = Core.Now +
                    TimeSpan.FromSeconds(Utility.RandomMinMax(4, 10));
                if (bot.InRange(_ambushSpot, 8))
                {
                    var dir = (Direction)Utility.Random(8);
                    bot.Direction = dir;
                    bot.Move(dir);
                }
                else
                {
                    var back = bot.GetDirectionTo(_ambushSpot);
                    bot.Direction = back;
                    bot.Move(back);
                    bot.Move(back);
                }
            }

            return true;
        }

        // Pick a nearby dungeon entrance and send the crew. One red
        // initiates; same-gang mates in earshot adopt the same spot, so
        // the whole gang marches together.
        private void TryBeginAmbush(PlayerBot bot)
        {
            BotDestination pick = null;
            int bestRank = int.MaxValue;
            foreach (var d in DestinationCatalog.All)
            {
                if (d.Type != DestinationType.DungeonEntrance)
                {
                    continue;
                }
                // Some mouths stand inside a town's watch (Fire's is in
                // Serpent's Hold). Lurking one is standing under the guards.
                if (!RedTerritory.MayGoTo(bot, d))
                {
                    continue;
                }
                // Prefer near mouths, with jitter so a crew doesn't camp
                // the same one forever.
                int rank = (int)bot.GetDistanceToSqrt(d.Location) +
                           Utility.Random(400);
                if (rank < bestRank)
                {
                    bestRank = rank;
                    pick = d;
                }
            }
            if (pick == null)
            {
                return;
            }

            BeginAmbushAt(bot, pick);
            int crew = 1;
            // Copied first: sending a mate off changes what is in range
            // while the loop is still walking it.
            var near = new List<Mobile>();
            foreach (var m in bot.GetMobilesInRange(30))
            {
                near.Add(m);
            }
            foreach (var m in near)
            {
                if (m is PlayerBot mate && mate != bot &&
                    mate.Behavior is PKBehavior pk &&
                    pk.GangId == GangId && pk._phase == Phase.Patrol && pk._errand == Errand.None &&
                    pk._ambushSpot == Point3D.Zero && pk._hunt == null && !HoldsBank(mate) &&
                    !DungeonRegistry.IsInDungeon(mate))
                {
                    pk.BeginAmbushAt(mate, pick);
                    crew++;
                }
            }
            Console.WriteLine(
                $"[pk] {bot.Name} leads {crew} red(s) to ambush '{pick.Name}'");
        }

        private void BeginAmbushAt(PlayerBot bot, BotDestination dest)
        {
            _ambushSpot = dest.Location;
            _ambushName = dest.Name;
            _atAmbush = false;
            _ambushDeadline = Core.Now + TimeSpan.FromMinutes(12);

            // Re-aim the patrol at the mouth. The Traveler handles the
            // whole trip (roads, recall if it owns the magic, rescue).
            _patrol?.OnDetached(bot);
            _patrol = new TravelerBehavior
            {
                AvoidTowns = true,
                DestinationName = dest.Name,
                Subordinate = true,
            };
            _patrol.OnAttached(bot);
        }

        private void ClearAmbush(PlayerBot bot)
        {
            _ambushSpot = Point3D.Zero;
            _ambushName = null;
            _atAmbush = false;
            NewPatrol(bot);
        }

        private void NewPatrol(PlayerBot bot)
        {
            _patrol?.OnDetached(bot);
            _patrol = null;
            if (!HoldsBank(bot)) // that crowd stays put
            {
                _patrol = new TravelerBehavior { AvoidTowns = true, Subordinate = true };
                _patrol.OnAttached(bot);
            }
        }

        private static bool Outnumbered(PlayerBot bot)
        {
            int blues = BlueCrowd(bot);
            return blues >= CrowdRetreatCount && blues > PackSize(bot);
        }

        private void TryBeginPackHunt(PlayerBot bot)
        {
            var victim = FindVictim(bot);
            if (victim != null && !ShouldFlee(bot, victim))
            {
                BeginHunt(bot, victim);
            }
        }

        // Fellow reds within pack range, counting this bot.
        //
        // The test is "is this bot red", not "is this bot running the PK
        // brain". They are usually the same bots and were treated as the
        // same thing here, which is wrong in both directions: a red who
        // picked up another brain went uncounted as a packmate, and was
        // then counted as one of the BLUES below, so one broken bot both
        // shrank the pack and swelled the crowd it was measured against.
        private static int PackSize(PlayerBot bot)
        {
            int n = 1;
            foreach (var m in bot.GetMobilesInRange(PackRange))
            {
                if (m != bot && m is PlayerBot other && !other.Deleted &&
                    other.Alive && RedTerritory.IsRed(other))
                {
                    n++;
                }
            }
            return n;
        }

        // Blues (players + non-red bots) close enough to gang up.
        private static int BlueCrowd(PlayerBot bot)
        {
            int n = 0;
            foreach (var m in bot.GetMobilesInRange(CrowdRange))
            {
                if (m == bot || m.Deleted || !m.Alive)
                {
                    continue;
                }
                if (m is PlayerBot pb)
                {
                    if (!RedTerritory.IsRed(pb))
                    {
                        n++;
                    }
                }
                else if (m.Player && m is PlayerMobile && !m.Murderer)
                {
                    // A red player is not part of the crowd a red backs off
                    // from. He has the same problem this bot has.
                    n++;
                }
            }
            return n;
        }

        // Dungeon camp: shuffle around the spawn room like a bored sentry.
        // No Traveler, no destination rolls — the red owns this hall until
        // something walks in.
        private void TickDungeonCamp(PlayerBot bot)
        {
            // The halls bite: fight the room's spawn back. A red that
            // ignores the monsters gets ground down and journals
            // embarrassing self-attributed deaths. With Combatant set the
            // bot's normal auto-combat does the rest.
            if (bot.Combatant is not Mobile cur || !cur.Alive || cur.Deleted)
            {
                foreach (var m in bot.GetMobilesInRange(8))
                {
                    if (m is BaseCreature bc && bc.Alive && !bc.Deleted &&
                        bc.Combatant == bot)
                    {
                        bot.Combatant = bc;
                        break;
                    }
                }
            }

            if (Core.Now < _nextCampShuffle)
            {
                return;
            }
            _nextCampShuffle = Core.Now +
                TimeSpan.FromSeconds(Utility.RandomMinMax(4, 10));

            if (bot.InRange(_camp, 8))
            {
                var dir = (Direction)Utility.Random(8);
                bot.Direction = dir;
                bot.Move(dir);
            }
            else
            {
                var back = bot.GetDirectionTo(_camp);
                bot.Direction = back;
                bot.Move(back);
                bot.Move(back);
            }
        }

        // The nearest fellow red in sight — the gang to close ranks with.
        private static PlayerBot NearestPackmate(PlayerBot bot)
        {
            PlayerBot best = null;
            int bestD = int.MaxValue;
            foreach (var m in bot.GetMobilesInRange(30))
            {
                if (m is PlayerBot other && other != bot && !other.Deleted &&
                    other.Alive && RedTerritory.IsRed(other))
                {
                    int d = (int)bot.GetDistanceToSqrt(other.Location);
                    if (d < bestD)
                    {
                        bestD = d;
                        best = other;
                    }
                }
            }
            return best;
        }

        // PK is in a guarded region — walk straight out. Step toward the
        // nearest non-guarded tile until clear, then normal patrol resumes.
        private void RetreatFromTown(PlayerBot bot)
        {
            // Find a direction that leads out of the guarded region. Sample
            // the eight directions a few tiles out; head toward the first
            // that's unguarded.
            Direction? escape = FindUnguardedDirection(bot);
            if (escape.HasValue)
            {
                if (bot.Direction != escape.Value) bot.Direction = escape.Value;
                bot.Move(escape.Value);
                bot.Move(escape.Value);  // double-step — leave promptly
            }
            else
            {
                // Surrounded by guard zone (shouldn't happen on the road
                // graph) — just nudge the Traveler and hope it routes out.
                _patrol?.Tick(bot);
            }
        }

        private static Direction? FindUnguardedDirection(PlayerBot bot) =>
            RedTerritory.FindUnguardedDirection(bot);

        // ---- HUNT --------------------------------------------------------
        private void BeginHunt(PlayerBot bot, Mobile victim, bool alert = true)
        {
            _lootCorpse = null;
            _pursuit = null;
            _victim = victim;
            _tracked = victim;
            _lastPosition = victim.Location;
            _shelteredSince = DateTime.MinValue;
            _stallAnchor = bot.Location;
            _stallSince = Core.Now;
            _phase  = Phase.Hunt;
            bot.Combatant = victim;
            Taunt(bot);

            // Only one timer may drive movement. A subordinate Traveler
            // can otherwise keep pulling the fighter along its old route.
            _patrol?.OnDetached(bot);
            EnsureChase(bot);
            _trail.Observe(bot.Location, victim, Core.Now);
            if (alert) AlertGang(bot, victim);
        }

        private readonly PursuitTrail _trail = new();
        private Timer _chaseTimer;
        private int _chaseDelay;
        private PathFollower _pursuit;

        private void EnsureChase(PlayerBot bot)
        {
            int delay = bot.ComputeMovementSpeed(Direction.Running, false);
            if (_chaseTimer != null && _chaseDelay == delay) return;

            StopChase();
            _chaseDelay = delay;
            var interval = TimeSpan.FromMilliseconds(delay);
            _chaseTimer = Timer.DelayCall(interval, interval, () => ChaseStep(bot));
        }

        private void StopChase()
        {
            _chaseTimer?.Stop();
            _chaseTimer = null;
            _pursuit = null;
            _trail.Reset();
        }

        private static bool RunStep(PlayerBot bot, Direction direction, Mobile keepSight = null)
        {
            var step = direction & Direction.Mask;
            int x = bot.X, y = bot.Y;
            Server.Movement.Movement.Offset(step, ref x, ref y);
            var to = new Point3D(x, y, bot.Z);
            if (RedTerritory.IsUnderGuardsAt(to, bot.Map) ||
                (keepSight != null && !bot.Map.LineOfSight(to, keepSight.Location)))
                return false;

            // Move consumes a turn without stepping unless already facing it.
            if ((bot.Direction & Direction.Mask) != step) bot.Direction = step;
            return bot.Move(step | Direction.Running);
        }

        private void CloseDistance(PlayerBot bot)
        {
            if (_pursuit == null)
            {
                if (RunStep(bot, bot.GetDirectionTo(_trail.Position))) return;
                _pursuit = new PathFollower(bot, _trail)
                {
                    Mover = (dir, _) => RunStep(bot, dir) ? MoveResult.Success : MoveResult.Blocked
                };
            }
            if (_pursuit.Follow(true, 1)) _pursuit = null;
        }

        private (int min, int max) FightingRange(PlayerBot bot)
        {
            if (_shoots) return (3, 7);
            if (_casts && (bot.Class == BotClass.Mage ||
                (bot.Skills[SkillName.Magery].Base >= 65.0 && bot.Mana >= 9)))
                return (4, 8);
            return (0, 1);
        }

        private void ChaseStep(PlayerBot bot)
        {
            var victim = _victim;
            if (_phase != Phase.Hunt || bot.Behavior != this || bot.Deleted || !bot.Alive ||
                bot.Map == null || bot.Map == Map.Internal || victim == null || victim.Deleted ||
                !victim.Alive || victim.Map != bot.Map || !bot.CanSee(victim) ||
                !bot.InRange(victim.Location, SightRange + 6) || IsGuarded(bot) || IsGuarded(victim))
            {
                // TickHunt handles the kill, escape or guard handoff.
                StopChase();
                return;
            }

            // Keep observing while casting. Delay steering only, never
            // the live checks for safety, visibility or spell legality.
            var aim = _trail.Observe(bot.Location, victim, Core.Now);
            if (bot.Paralyzed || bot.Frozen || bot.Spell != null || _pendingSpell != null ||
                Core.Now < _boltDue || bot.CatchingBreath) return;

            var (min, max) = FightingRange(bot);
            if (min == 0 && (bot.InRange(victim.Location, 1) || bot.InRange(aim, 1)))
            {
                _pursuit = null;
                return;
            }
            if (!bot.InRange(aim, max) || !bot.InLOS(victim))
            {
                CloseDistance(bot);
                return;
            }

            _pursuit = null;
            if (min == 0 || !bot.InRange(aim, min - 1)) return;

            // Open space without backing through a wall or losing sight.
            int back = (int)Opposite(bot.GetDirectionTo(aim));
            foreach (int turn in (ReadOnlySpan<int>)[0, 1, -1, 2, -2])
                if (RunStep(bot, (Direction)((back + turn) & 7), victim)) return;
        }

        private void TickHunt(PlayerBot bot)
        {
            var victim = _victim;

            // Victim gone — dead, fled far, or zoned out?
            if (victim == null || victim.Deleted || victim.Map != bot.Map)
            {
                EndHunt(bot);
                return;
            }
            if (!victim.Alive)
            {
                // Kill (or someone else's kill) — go loot the corpse.
                BeginLoot(bot, victim);
                return;
            }

            // The victim made it under the guards. IsValidVictim never picks
            // a mark standing in town, but nothing stopped the chase once
            // the mark walked in, and the red followed straight into the
            // watch. A blue bound for a moongate steps into its guard
            // square every few seconds, so this is where it happened most.
            // Let this one go.
            if (!bot.CanSee(victim))
            {
                EndHunt(bot);
                return;
            }
            if (IsGuarded(victim))
            {
                Console.WriteLine(
                    $"[pk] {bot.Name} breaks off — {victim.Name} got under the guards");
                EndHunt(bot);
                return;
            }
            if (!bot.InRange(victim.Location, SightRange + 6))
            {
                // Victim escaped our sight — give up the hunt.
                EndHunt(bot);
                return;
            }
            if (CannotReach(bot, victim))
            {
                EndHunt(bot);
                return;
            }

            // Recheck even when our current opponent is attacking a red.
            // Finish a cast and its queued follow-up before changing targets.
            if (Core.Now >= _nextScan && bot.Spell == null && _pendingSpell == null &&
                Core.Now >= _boltDue)
            {
                _nextScan = Core.Now + ScanInterval;
                var next = FindVictim(bot, victim);
                if (next != null && next != victim && !ShouldFlee(bot, next))
                {
                    if (AdventurerBehavior.CombatDebug)
                        Console.WriteLine($"[pk] {bot.Name} switches from '{victim.Name}' to '{next.Name}'");
                    BeginHunt(bot, next, alert: false);
                    victim = next;
                }
            }

            if (!MakingStand && (!_armed || ShouldFlee(bot, victim)))
            {
                BeginFlee(bot, victim);
                return;
            }

            // Keep the pressure on. The engine swings the weapon at
            // Combatant on its own; the upgrades below add the rest of a
            // real killer's game.
            bot.Combatant = victim;
            if (_shelteredSince == DateTime.MinValue)
            {
                Taunt(bot);
            }

            // Check self-care before committing to another offensive spell.
            TryCombatCare(bot);

            // Keep the fast movement timer independent of spell decisions.
            // A melee fighter with utility Magery should not stop to chant
            // while still trying to get within striking distance.
            EnsureChase(bot);
            if (FightingRange(bot).min > 0 || bot.InRange(victim.Location, 1))
                TryCombatMagic(bot, victim);
            if (bot.Spell == null) RearmWeapon(bot);
        }

        // ---- Out of reach ------------------------------------------------
        // CanSee only asks whether someone is hidden, so walls meant nothing
        // to a red. It picked players out of their own houses, ran up to the
        // wall and shouted threats at it until another blue came along,
        // because nothing else ends a hunt whose victim is alive, near and
        // standing still.

        // How long a red keeps after someone who ducked indoors mid-chase.
        private static readonly TimeSpan ShelterGrace = TimeSpan.FromSeconds(6);

        // Pinned this long without a fight means there is no way through.
        private static readonly TimeSpan StallLimit = TimeSpan.FromSeconds(8);
        private static readonly TimeSpan StallIgnore = TimeSpan.FromSeconds(30);
        private const int StallMoveTiles = 2;

        private DateTime _shelteredSince;
        private Point3D _stallAnchor;
        private DateTime _stallSince;

        // Inside a house with something solid in the way. An open door or an
        // open porch still leaves a line of sight, and is still fair game.
        private static bool Sheltered(PlayerBot bot, Mobile m) =>
            BaseHouse.FindHouseAt(m) != null && !bot.InLOS(m);

        private bool CannotReach(PlayerBot bot, Mobile victim)
        {
            if (!Sheltered(bot, victim))
            {
                _shelteredSince = DateTime.MinValue;
            }
            else if (_shelteredSince == DateTime.MinValue)
            {
                _shelteredSince = Core.Now;
            }
            else if (Core.Now - _shelteredSince >= ShelterGrace)
            {
                Console.WriteLine($"[pk] {bot.Name} breaks off — {victim.Name} is safe indoors");
                return true;
            }

            // Any other wall, fence or water. Ask whether the feet moved,
            // not whether the gap closed: a long chase is not a stall.
            int reach = FightingRange(bot).min > 0 ? SpellRange : 1;
            if (bot.Paralyzed || bot.Frozen || !bot.InRange(_stallAnchor, StallMoveTiles) ||
                (bot.InRange(victim.Location, reach) && bot.InLOS(victim)))
            {
                _stallAnchor = bot.Location;
                _stallSince = Core.Now;
                return false;
            }
            if (Core.Now - _stallSince < StallLimit)
            {
                return false;
            }

            Console.WriteLine($"[pk] {bot.Name} breaks off — no way to reach {victim.Name}");
            bot.MarkUnreachable(victim, StallIgnore);
            return true;
        }

        private bool UnderPressure(PlayerBot bot, int range)
        {
            foreach (var m in bot.GetMobilesInRange(range))
            {
                if (m != bot && m.Alive && !m.Deleted && !m.Frozen && !m.Paralyzed &&
                    (m.Combatant == bot || m == bot.Combatant ||
                     (_phase == Phase.Flee && (m == _victim || _pursuers.Contains(m)))))
                {
                    return true;
                }
            }
            return false;
        }

        private void TryCombatCare(PlayerBot bot)
        {
            if (Core.Now < _nextCareAt || bot.HitsMax <= 0 || bot.Deleted || !bot.Alive ||
                (bot.Hits >= bot.HitsMax * 0.65 && !bot.Poisoned) || bot.Spell != null ||
                bot.Target != null || _pendingSpell != null || Core.Now < _boltDue)
            {
                return;
            }

            // Don't root a fleeing PK in front of its pursuers. Once clear,
            // use the same spell thresholds as a blue mage.
            if (CombatAid.RedCaster(bot) && !bot.Frozen && !bot.Paralyzed && !bot.Hidden &&
                Core.TickCount - bot.NextSpellTime >= 0 &&
                (_phase != Phase.Flee || !UnderPressure(bot, 5)))
            {
                var spell = CombatAid.StartSelfCare(bot, UnderPressure(bot, 2));
                if (spell != null)
                {
                    Timer.DelayCall(spell.GetCastDelay() + TimeSpan.FromMilliseconds(50),
                        () => ResolveSelfCare(bot, spell));
                    return;
                }
            }
            BackupCare(bot);
        }

        private void ResolveSelfCare(PlayerBot bot, Spell spell)
        {
            bool active = !bot.Deleted && bot.Alive && !bot.LoggingOut && bot.Behavior == this;
            // An interrupt can leave no cursor. Never use a different spell's
            // target or redirect an offensive cursor onto the caster.
            if (bot.Spell == spell && bot.Target is SpellTarget<Mobile> cursor &&
                ReferenceEquals(cursor.Spell, spell))
            {
                if (!active || bot.Poisoned != (spell is CureSpell) ||
                    (!bot.Poisoned && bot.Hits >= bot.HitsMax))
                {
                    Server.Targeting.Target.Cancel(bot);
                    return;
                }
                int before = bot.Hits;
                cursor.Invoke(bot, bot);
                if (spell is CureSpell ? !bot.Poisoned : bot.Hits > before)
                {
                    // A cured but wounded mage can heal on its next decision.
                    _nextCareAt = Core.Now + spell.GetCastRecovery();
                    return;
                }
            }
            if (active && bot.Spell == null && bot.Target == null)
            {
                BackupCare(bot);
            }
        }

        private void BackupCare(PlayerBot bot)
        {
            if (bot.Backpack == null || (!bot.Poisoned && bot.Hits >= bot.HitsMax * 0.65))
            {
                return;
            }
            _nextCareAt = Core.Now + TimeSpan.FromSeconds(4);
            BasePotion potion = null;
            if (bot.Poisoned)
            {
                potion = bot.Backpack.FindItemByType<BaseCurePotion>();
            }
            else if (bot.Hits < bot.HitsMax * (CombatAid.RedCaster(bot) ? 0.45 : 0.40))
            {
                potion = bot.Backpack.FindItemByType<BaseHealPotion>();
            }
            if (potion != null && potion.CanDrink(bot))
            {
                potion.Drink(bot);
                return;
            }
            if (bot.Skills[SkillName.Healing].Base >= 50.0)
            {
                CombatAid.TryBandage(bot, bot);
            }
        }

        private void TryCombatMagic(PlayerBot bot, Mobile victim)
        {
            double magery = bot.Skills[SkillName.Magery].Base;
            if (magery < 50.0) return;

            // Compare both positions from our CURRENT tile so our own
            // backpedalling never makes a stationary opponent a runner.
            bool running = _tracked == victim && victim.Location != _lastPosition &&
                bot.GetDistanceToSqrt(victim.Location) > bot.GetDistanceToSqrt(_lastPosition);
            _tracked = victim;
            _lastPosition = victim.Location;
            if (_pendingSpell != null || bot.Spell != null || bot.Target != null ||
                Core.Now < _nextCastAt || !bot.InRange(victim.Location, SpellRange) || !bot.InLOS(victim)) return;

            bool held = victim.Paralyzed || victim.Frozen;
            if (running && !held && !victim.Poisoned && magery >= 65 && bot.Mana >= 14 &&
                Core.Now >= _nextHold && CombatAid.Supplied(bot, Hold))
            {
                StartSpell(bot, victim, Hold);
                return;
            }
            // A tank mage can cast right beside a blue busy swinging at
            // someone else. Even when pinned, let real interrupts decide
            // the outcome instead of silencing the mage indefinitely.
            if (!held && bot.InRange(victim.Location, 2) && magery < 65) return;

            if (magery >= 80 && bot.Mana >= 40 && Core.Now >= _nextCombo && CombatAid.Supplied(bot, Explosion))
                StartSpell(bot, victim, Explosion);
            else if (!held && !victim.Poisoned && bot.Mana >= 9 && Core.Now >= _nextPoison &&
                     CombatAid.Supplied(bot, Poison))
                StartSpell(bot, victim, Poison);
            else if (magery >= 80 && bot.Mana >= 20 && CombatAid.Supplied(bot, Bolt))
                StartSpell(bot, victim, Bolt);
            else if (magery >= 55 && bot.Mana >= 11 && CombatAid.Supplied(bot, Lightning))
                StartSpell(bot, victim, Lightning);
            else if (bot.Mana >= 9 && CombatAid.Supplied(bot, Fireball))
                StartSpell(bot, victim, Fireball);
        }

        private bool StillFighting(PlayerBot bot, Mobile victim) =>
            bot.Behavior == this && !bot.Deleted && bot.Alive && victim.Alive && !victim.Deleted &&
            bot.Map == victim.Map && bot.InRange(victim.Location, SpellRange) && bot.InLOS(victim) &&
            bot.CanSee(victim) && !IsGuarded(bot) && !IsGuarded(victim) &&
            (_phase == Phase.Hunt ? _victim == victim :
                _phase == Phase.Patrol && bot.Combatant == victim);

        private void StartSpell(PlayerBot bot, Mobile victim, string name)
        {
            var spell = AdventurerBehavior.CreateSpell(name, bot);
            if (spell == null) return;
            bot.Direction = bot.GetDirectionTo(victim);
            if (!spell.Cast()) return;
            _pendingSpell = spell;
            if (AdventurerBehavior.CombatDebug)
                Console.WriteLine($"[pk] {bot.Name} casting {spell.GetType().Name} at '{victim.Name}'");

            // Deliver the real cursor promptly instead of waiting for the
            // next two-second decision tick. Never use another cast's cursor.
            Timer.DelayCall(spell.GetCastDelay() + TimeSpan.FromMilliseconds(50), () =>
            {
                if (bot.Spell != spell || bot.Target == null)
                {
                    if (_pendingSpell == spell)
                    {
                        _pendingSpell = null;
                        _nextCastAt = Core.Now + TimeSpan.FromSeconds(1.5);
                    }
                    return;
                }
                bool current = _pendingSpell == spell;
                if (current) _pendingSpell = null;
                if (!current || !StillFighting(bot, victim))
                {
                    Server.Targeting.Target.Cancel(bot);
                    return;
                }

                int mana = bot.Mana;
                bot.Target.Invoke(bot, victim);
                _nextCastAt = Core.Now + TimeSpan.FromSeconds(2.5 + Utility.RandomDouble() * 2);
                if (bot.Mana >= mana) return; // fizzled or refused
                if (name == Hold) _nextHold = Core.Now + TimeSpan.FromSeconds(8);
                if (name == Poison) _nextPoison = Core.Now + TimeSpan.FromSeconds(12);
                if (name != Explosion) return;

                _nextCombo = Core.Now + TimeSpan.FromSeconds(12);
                // Explosion has a delayed detonation. Start Energy Bolt at
                // the first legal recovery, locked to the same opponent.
                var wait = Math.Max(0L, bot.NextSpellTime - Core.TickCount) + 25;
                _boltDue = Core.Now + TimeSpan.FromMilliseconds(wait);
                Timer.DelayCall(TimeSpan.FromMilliseconds(wait), () =>
                {
                    if (StillFighting(bot, victim) && bot.Spell == null && bot.Target == null &&
                        bot.Mana >= 20 && CombatAid.Supplied(bot, Bolt) &&
                        (MakingStand || !ShouldFlee(bot, victim)))
                        StartSpell(bot, victim, Bolt);
                });
            });
        }

        // Casting pocketed the weapon (pre-AOS ClearHands) — put it back
        // in hand once the hands are free.
        private static void RearmWeapon(PlayerBot bot)
        {
            if (bot.Spell == null && CombatAid.Weapon(bot) is { } w)
            {
                CombatAid.Draw(bot, w);
            }
        }

        private void EndHunt(PlayerBot bot)
        {
            StopChase();
            _victim = null;
            _pendingSpell = null;
            bot.Combatant = null;
            _phase = Phase.Patrol;
        }

        // ---- FLEE --------------------------------------------------------
        private void RefreshPursuers(PlayerBot bot)
        {
            _pursuers.Clear();
            foreach (var m in bot.GetMobilesInRange(SightRange))
            {
                if (m == bot || m.Deleted || !m.Alive || m is not PlayerMobile ||
                    (m is PlayerBot pb ? RedTerritory.IsRed(pb) : !m.Player || m.Murderer))
                    continue;

                if (m.Combatant == bot)
                {
                    _pursuers.Add(m);
                    continue;
                }

                // Spell attacks can land without a persistent combatant.
                foreach (var hit in m.Aggressed)
                {
                    if (hit.Defender == bot && Core.Now - hit.LastCombatTime <= TimeSpan.FromSeconds(5))
                    {
                        _pursuers.Add(m);
                        break;
                    }
                }
            }
        }

        private void BeginFlee(PlayerBot bot, Mobile threat)
        {
            StopChase();
            _phase = Phase.Flee;
            _patrol?.OnDetached(bot); // stop the old travel step timer
            _pendingSpell = null;
            _lootCorpse = null;
            _victim = threat;
            bot.Combatant = null;
            _escapeHeading = Opposite(bot.GetDirectionTo(threat));
            _lastEscapeStep = Core.Now;
            _runUntil = Core.Now + ClearTime;
            if (AdventurerBehavior.CombatDebug)
                Console.WriteLine($"[pk] {bot.Name} sprints from {_pursuers.Count} attackers at {bot.Hits}/{bot.HitsMax} HP");

            // The decision loop runs once every two seconds. Feet run at
            // the server's normal player cadence, one real step per timer.
            int delay = bot.ComputeMovementSpeed(Direction.Running, false);
            var interval = TimeSpan.FromMilliseconds(delay);
            _escapeTimer = Timer.DelayCall(interval, interval, () => EscapeStep(bot));
            EscapeStep(bot);
        }

        private void StopEscape()
        {
            _escapeTimer?.Stop();
            _escapeTimer = null;
            _pursuers.Clear();
        }

        // ---- Last stand --------------------------------------------------
        // Fleeing drops the weapon hand and most healing, on the promise
        // that the feet will do the work. When they cannot, because the red
        // is winded, boxed in or its horse is spent, that promise left it
        // standing there to be killed. Turn on the nearest attacker with
        // everything it has, then try running again.
        private static readonly TimeSpan StandTime = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan CorneredAfter = TimeSpan.FromSeconds(2);
        private const int CaughtRange = 3;

        private DateTime _standUntil;
        private DateTime _lastEscapeStep;

        private bool MakingStand => _phase == Phase.Hunt && Core.Now < _standUntil;

        private bool Cornered(PlayerBot bot, Mobile nearest) =>
            Core.Now - _lastEscapeStep >= CorneredAfter ||
            (!bot.HasWind && bot.InRange(nearest.Location, CaughtRange));

        private Mobile NearestPursuer(PlayerBot bot)
        {
            var best = _pursuers[0];
            for (int i = 1; i < _pursuers.Count; i++)
            {
                if (bot.GetDistanceToSqrt(_pursuers[i]) < bot.GetDistanceToSqrt(best))
                {
                    best = _pursuers[i];
                }
            }
            return best;
        }

        private void TickFlee(PlayerBot bot)
        {
            bot.Combatant = null;
            TryCombatCare(bot);
            if (_pursuers.Count > 0)
            {
                var foe = NearestPursuer(bot);
                _victim = foe;
                _runUntil = Core.Now + ClearTime;
                if (Cornered(bot, foe))
                {
                    Console.WriteLine($"[pk] {bot.Name} cannot outrun {foe.Name} — turns to fight");
                    StopEscape();
                    _standUntil = Core.Now + StandTime;
                    BeginHunt(bot, foe);
                }
            }
            else if (Core.Now >= _runUntil)
            {
                StopEscape();
                _victim = null;
                _phase = Phase.Patrol;
                _nextScan = Core.Now + ClearTime;
                ClearAmbush(bot);
            }
        }

        private void EscapeStep(PlayerBot bot)
        {
            if (_phase != Phase.Flee || bot.Behavior != this || bot.Deleted || !bot.Alive ||
                bot.Map == null || bot.Map == Map.Internal)
            {
                StopEscape();
                return;
            }
            if (bot.Paralyzed || bot.Frozen || bot.Spell != null)
            {
                // Held or chanting is not cornered. A finished spell still
                // waiting for its target is, so that one keeps the clock.
                if (bot.Spell is not { IsCasting: false })
                {
                    _lastEscapeStep = Core.Now;
                }
                return;
            }
            if (bot.CatchingBreath) return;
            bot.Combatant = null;

            // Prefer the exit that opens the most space from the nearest
            // pursuer. Break ties away from the group and keep momentum
            // once clear. Try the next best exit if a wall blocks the way.
            Span<int> scores = stackalloc int[8];
            for (int i = 0; i < 8; i++)
            {
                int x = bot.X, y = bot.Y;
                Server.Movement.Movement.Offset((Direction)i, ref x, ref y);
                int nearest = int.MaxValue, total = 0;
                int count = Math.Max(1, _pursuers.Count);
                for (int j = 0; j < count; j++)
                {
                    var foe = _pursuers.Count == 0 ? _victim : _pursuers[j];
                    if (foe == null || foe.Deleted || !foe.Alive || foe.Map != bot.Map ||
                        !bot.InRange(foe.Location, SightRange)) continue;
                    int dx = x - foe.X, dy = y - foe.Y;
                    int distance = dx * dx + dy * dy;
                    nearest = Math.Min(nearest, distance);
                    total += distance;
                }
                int turn = Math.Abs(i - (int)_escapeHeading);
                scores[i] = (nearest == int.MaxValue ? 0 : nearest * 32 + total / count)
                    - Math.Min(turn, 8 - turn);
            }

            for (int attempt = 0; attempt < 8; attempt++)
            {
                int best = 0;
                for (int i = 1; i < 8; i++)
                    if (scores[i] > scores[best]) best = i;
                scores[best] = int.MinValue;
                var dir = (Direction)best;
                int x = bot.X, y = bot.Y;
                Server.Movement.Movement.Offset(dir, ref x, ref y);
                if (RedTerritory.IsUnderGuardsAt(new Point3D(x, y, bot.Z), bot.Map)) continue;
                bot.Direction = dir;
                if (bot.Move(dir | Direction.Running))
                {
                    _escapeHeading = dir;
                    _lastEscapeStep = Core.Now;
                    return;
                }
            }
        }

        // ---- LOOT --------------------------------------------------------
        //
        // The half of murder the reds were not doing. They killed, they
        // stood over the body, and they walked away with the gold and
        // nothing else — while the gossip lines had been saying "dry
        // looted too" since the day they were written.

        // Called from PlayerBot.OnDeath on the KILLER's brain, the moment
        // the corpse exists.
        //
        // The loot phase used to be reachable only out of TickHunt, which
        // meant it only ever fired for a kill the red had gone looking
        // for. Half of a PK's bodies come from the other direction — a
        // blue swings first, and TickPatrol fights it where it stands
        // without ever entering Hunt. Those kills were never looted at
        // all. Hooking the death itself catches every one: hunted,
        // ambushed, jumped, or finished off for a gang-mate.
        public void OnKill(PlayerBot bot, Mobile victim)
        {
            if (bot == null || bot.Deleted || !bot.Alive || victim == null)
            {
                return;
            }

            // Running for your life beats going through pockets.
            if (_phase == Phase.Flee)
            {
                Console.WriteLine(
                    $"[pk] {bot.Name} killed {victim.Name} mid-flight — no time to loot");
                return;
            }

            BeginLoot(bot, victim);
        }

        private void BeginLoot(PlayerBot bot, Mobile deadVictim)
        {
            StopChase();
            _phase = Phase.Loot;
            bot.Combatant = null;
            _victim = null;
            _killSpot = deadVictim.Location;
            _lootUntil = Core.Now + LootWalkLimit;
            _lootCorpse = FindCorpse(bot, deadVictim);

            if (_lootCorpse == null)
            {
                // No corpse found — nothing to loot, resume patrol.
                Console.WriteLine(
                    $"[pk] {bot.Name} killed {deadVictim.Name} but found no body " +
                    $"at ({_killSpot.X},{_killSpot.Y})");
                _phase = Phase.Patrol;
                return;
            }

            // A body that fell inside the watch stays there. A ranged kill
            // can drop a mark a step past the guard line, and walking in
            // after it ends the same way as chasing it in.
            var bodyAt = _lootCorpse.GetWorldLocation();
            if (!IsGuarded(bot) && RedTerritory.IsUnderGuardsAt(bodyAt, _lootCorpse.Map))
            {
                Console.WriteLine(
                    $"[pk] {bot.Name} killed {deadVictim.Name} — the body is under " +
                    $"the guards at ({bodyAt.X},{bodyAt.Y}), leaving it");
                _lootCorpse = null;
                _phase = Phase.Patrol;
                return;
            }

            Console.WriteLine(
                $"[pk] {bot.Name} killed {deadVictim.Name} — going through the body");
        }

        private void TickLoot(PlayerBot bot)
        {
            var corpse = _lootCorpse;
            if (corpse == null || corpse.Deleted || corpse.Map != bot.Map)
            {
                _lootCorpse = null;
                _phase = Phase.Patrol;
                return;
            }

            // Always check before taking an item, even if the last patrol
            // scan was recent or the body is already at our feet.
            var prey = FindVictim(bot);
            if (prey != null)
            {
                _lootCorpse = null;
                if (ShouldFlee(bot, prey))
                {
                    BeginFlee(bot, prey);
                }
                else
                {
                    BeginHunt(bot, prey);
                }
                return;
            }

            var loc = corpse.GetWorldLocation();

            // Walk to the corpse. Two steps a tick — the decision tick is
            // two seconds wide and a mage PK kills from range, so one step
            // a tick left it ambling toward the body long enough for the
            // corpse to be picked over by somebody else.
            if (!bot.InRange(loc, 1))
            {
                if (Core.Now > _lootUntil)
                {
                    Console.WriteLine(
                        $"[pk] {bot.Name} could not reach {corpse.Owner?.Name ?? "the"}" +
                        $" corpse at ({loc.X},{loc.Y}) — leaving it");
                    _lootCorpse = null;
                    _phase = Phase.Patrol;
                    return;
                }

                var d = bot.GetDirectionTo(loc);
                if (bot.Direction != d) bot.Direction = d;
                bot.Move(d);
                bot.Move(d);
                return;
            }

            // Standing on the body. Take what a killer takes.
            StripCorpse(bot, corpse);
            _lootCorpse = null;
            _phase = Phase.Patrol;
        }

        // ---- VICTIM SCANNING --------------------------------------------
        //
        // Count other committed reds only. The current bot may stay with
        // its opponent without counting itself against that choice.
        private static int OtherHunters(PlayerBot bot, Mobile victim)
        {
            int count = 0;
            foreach (var m in victim.Map.GetMobilesInRange(victim.Location, SightRange))
            {
                if (m != bot && m is PlayerBot { Alive: true, Deleted: false, Behavior: PKBehavior pk } &&
                    pk._phase == Phase.Hunt && pk._victim == victim)
                    count++;
            }
            return count;
        }

        private Mobile FindVictim(PlayerBot bot, Mobile current = null)
        {
            if (IsGuarded(bot) || !_armed) return null;

            Mobile best = null;
            int bestRank = int.MinValue;
            double bestScore = double.MinValue;
            foreach (var m in bot.Map.GetMobilesInRange(bot.Location, SightRange))
            {
                if (!IsValidVictim(bot, m)) continue;

                // Cover an attacker and send one backup. Additional reds
                // intercept unmarked blues, then divide the remaining work.
                int others = OtherHunters(bot, m);
                bool assist = AttackingRed(bot, m);
                int rank = assist && others < 2 ? 2 - others : -others;
                if (rank < bestRank) continue;

                // Never abandon a fight for an equally covered target.
                double score = m == current ? double.MaxValue : ScoreVictim(bot, m);
                if (rank > bestRank || score > bestScore)
                {
                    bestRank = rank;
                    bestScore = score;
                    best = m;
                }
            }
            return best;
        }

        // A hunt remains active even if the engine briefly clears Combatant.
        // Don't break off a hunt, escape, or queued bolt to cast support.
        internal bool FreeToAid(PlayerBot bot)
        {
            if (_phase is not (Phase.Patrol or Phase.Loot) || _victim != null ||
                _pendingSpell != null || Core.Now < _boltDue || bot.Combatant != null ||
                (bot.HitsMax > 0 && bot.Hits < bot.HitsMax * 0.65) || IsGuarded(bot))
            {
                return false;
            }
            RefreshPursuers(bot);
            return _pursuers.Count == 0;
        }

        internal bool GangMate(Mobile ally) =>
            GangId != 0 && ally is PlayerBot { Behavior: PKBehavior pk } && pk.GangId == GangId;

        private static bool RedInSight(PlayerBot bot, Mobile ally) =>
            ally is PlayerBot red && red != bot && red.Alive && !red.Deleted && red.Map == bot.Map &&
            RedTerritory.IsRed(red) && bot.InRange(red.Location, SightRange) && bot.CanSee(red);

        private static bool AttackingRed(PlayerBot bot, Mobile candidate)
        {
            if (RedInSight(bot, candidate.Combatant as Mobile)) return true;
            // A spell hit can leave no selected combatant. Ignore old fights.
            foreach (var attack in candidate.Aggressed)
            {
                if (Core.Now - attack.LastCombatTime <= TimeSpan.FromSeconds(5) &&
                    RedInSight(bot, attack.Defender)) return true;
            }
            return false;
        }

        private bool IsValidVictim(PlayerBot bot, Mobile m)
        {
            if (m == bot || m.Deleted || !m.Alive) return false;
            if (m.Map != bot.Map) return false;

            // Targets are players and player-bots only — not monsters,
            // not vendors/guards.
            bool isPlayerLike =
                (m is PlayerBot) || (m.Player && m is PlayerMobile);
            if (!isPlayerLike || !bot.CanSee(m)) return false;

            // Never attack another red BOT — professional courtesy, no
            // infighting. Asked of the bot's notoriety rather than its
            // brain, so a red who is running some other routine is still
            // not prey. Deliberately says nothing about red PLAYERS: a red
            // player is still hunted, because whether PKs leave a red
            // player alone is a gameplay call, not a bug fix.
            if (m is PlayerBot pb && RedTerritory.IsRed(pb)) return false;

            // Don't attack a victim standing in a guarded zone — a kill
            // there brings guards down on the PK instantly.
            if (IsGuarded(m))
            {
                return false;
            }

            // Nor one it cannot get at: behind the walls of a house, or
            // already given up on.
            return !bot.IsUnreachable(m) && !Sheltered(bot, m);
        }

        // Higher score = more attractive victim. A PK prefers the easy
        // mark: isolated, wounded, lower-tier, and close.
        private double ScoreVictim(PlayerBot bot, Mobile m)
        {
            double score = 100.0;

            // Distance — nearer is better. Up to -50 at max range.
            int dist = (int)bot.GetDistanceToSqrt(m.Location);
            score -= dist * 4.0;

            // Wounded — a hurt victim is an easy kill. Up to +60.
            if (m.HitsMax > 0)
            {
                double missingPct = 1.0 - (double)m.Hits / m.HitsMax;
                score += missingPct * 60.0;
            }

            // Isolation — a lone traveler is far better prey than someone
            // in a crowd. +40 if isolated, big penalty if surrounded.
            int nearbyAllies = CountNearbyPlayers(bot, m);
            if (nearbyAllies < IsolationThreshold) score += 40.0;
            else                                   score -= nearbyAllies * 15.0;

            // Lower-tier — a PK picks on the weak. A bot victim's SkillTier
            // tells us; real players we can't read this way, treat neutral.
            if (m is PlayerBot vb)
            {
                // Lower tier index = weaker = better prey.
                score += (5 - (int)vb.SkillTier) * 6.0;
            }

            return score;
        }

        // Count players/bots near a candidate (excludes the candidate and
        // this PK) — used for the isolation score.
        private int CountNearbyPlayers(PlayerBot bot, Mobile candidate)
        {
            int n = 0;
            foreach (var m in candidate.Map.GetMobilesInRange(
                         candidate.Location, 6))
            {
                if (m == candidate || m == bot) continue;
                if (m.Deleted || !m.Alive) continue;
                if ((m is PlayerBot) || (m.Player && m is PlayerMobile))
                    n++;
            }
            return n;
        }

        // ---- GANG --------------------------------------------------------
        // Rally once. Each red picks against the assignments already made.
        private void AlertGang(PlayerBot bot, Mobile victim)
        {
            foreach (var m in bot.Map.GetMobilesInRange(
                         bot.Location, GangConvergeRange))
            {
                if (m is not PlayerBot mate || mate == bot) continue;
                if (mate.Behavior is not PKBehavior pk) continue;
                if (pk._phase != Phase.Patrol) continue;

                bool sameGang = GangMate(mate);
                if (!mate.Alive || IsGuarded(mate) || !mate.InRange(victim.Location, SightRange) ||
                    !pk.IsValidVictim(mate, victim)) continue;
                if (sameGang || AttackingRed(mate, victim) || Utility.RandomDouble() < 0.5)
                {
                    var target = pk.FindVictim(mate);
                    // An alert can arrive before this member's own decision tick.
                    if (target != null && !ShouldFlee(mate, target) && !CombatAid.TryHelp(mate))
                    {
                        pk.BeginHunt(mate, target, alert: false);
                    }
                }
            }
        }

        // ---- HELPERS -----------------------------------------------------
        private static bool ShouldFlee(PlayerBot bot, Mobile victim)
        {
            if (bot.HitsMax > 0 && (double)bot.Hits / bot.HitsMax < FleeHealthPct)
                return true;

            // A crowd deters opportunistic hunts. A fellow red under
            // attack gets help even against a larger group.
            return Outnumbered(bot) && !AttackingRed(bot, victim);
        }

        private void Taunt(PlayerBot bot)
        {
            if (Core.Now < _nextTauntAt) return;
            _nextTauntAt = Core.Now + TauntCooldown;

            string line = ChatLibrary.PickRandom(new[] { "pk_taunt" });
            if (!string.IsNullOrEmpty(line))
            {
                bot.Say(line);
            }
        }

        // Whether the watch actually turns out here — not merely whether a
        // GuardedRegion exists, which Buccaneer's Den also is. One answer,
        // shared with the Traveler's own bailout.
        private static bool IsGuarded(Mobile m) => RedTerritory.IsUnderGuards(m);

        // The body is where the KILLER is standing, not where the victim
        // is. A killed bot rises as a ghost and drifts off at once, so
        // searching around the victim found an empty patch of ground more
        // often than it found the corpse. Search around the red, and fall
        // back to the remembered kill spot for a ranged kill.
        private Corpse FindCorpse(PlayerBot bot, Mobile deadVictim)
        {
            foreach (var item in bot.Map.GetItemsInRange(bot.Location, 6))
            {
                if (item is Corpse c && !c.Deleted && c.Owner == deadVictim)
                {
                    return c;
                }
            }

            foreach (var item in bot.Map.GetItemsInRange(_killSpot, 4))
            {
                if (item is Corpse c && !c.Deleted && c.Owner == deadVictim)
                {
                    return c;
                }
            }

            return null;
        }

        // How often a kill gets stripped to the bone rather than picked
        // over. Both happened; "dry looted" was the one people remembered,
        // and it is the one the victim's own flow already has an answer
        // for (BotDeathManager.GiveUpCorpse re-kits a bot that comes back
        // to an empty body).
        private const double DryLootChance = 0.35;

        // -------------------------------------------------------------------
        // Take what a killer takes.
        //
        // Always: the gold, and the light things anyone would fence —
        // reagents, scrolls, potions, bandages, gems and jewellery. Magic
        // weapons and armour too; those are the whole reason to be out
        // here. On a dry loot, the plain kit goes as well and the corpse is
        // left bare.
        //
        // Hair and beards are part of how a corpse looks, not loot. The
        // engine's CheckHold only asks whether the PACK has room, which is
        // more than the red can carry, so ask that too. An overloaded red
        // cannot run on foot at all, and its horse gives out after about a
        // minute. Valuables first, then whatever plain kit still fits.
        // -------------------------------------------------------------------
        private static void StripCorpse(PlayerBot bot, Corpse corpse)
        {
            var pack = bot.Backpack;
            if (pack == null)
            {
                return;
            }

            bool dryLoot = Utility.RandomDouble() < DryLootChance;
            int gold = 0, items = 0;
            string prize = null;

            // Copy first: pack.AddItem mutates corpse.Items underneath us.
            var onBody = new List<Item>(corpse.Items);

            int passes = dryLoot ? 2 : 1;
            for (int i = 0; i < onBody.Count * passes; i++)
            {
                var item = onBody[i % onBody.Count];

                if (item.Layer is Layer.Hair or Layer.FacialHair || !item.Movable ||
                    item.Parent != corpse)
                {
                    continue;
                }

                bool take = i >= onBody.Count; // second pass: the plain kit
                switch (item)
                {
                    case Gold:
                    case BaseReagent:
                    case SpellScroll:
                    case BasePotion:
                    case Bandage:
                    case BaseJewel:
                        take = true;
                        break;

                    case BaseWeapon w when
                        w.DamageLevel != WeaponDamageLevel.Regular ||
                        w.AccuracyLevel != WeaponAccuracyLevel.Regular:
                        w.Identified = true;
                        prize ??= DescribeWeapon(w);
                        take = true;
                        break;

                    case BaseArmor a when
                        a.ProtectionLevel != ArmorProtectionLevel.Regular:
                        a.Identified = true;
                        prize ??= $"a {a.ItemData.Name} of " +
                                  $"{a.ProtectionLevel.ToString().ToLowerInvariant()}";
                        take = true;
                        break;

                    default:
                        if (Array.IndexOf(Loot.GemTypes, item.GetType()) >= 0)
                        {
                            take = true;
                        }
                        break;
                }

                if (!take || !bot.CanCarry(item) ||
                    pack.CheckHold(bot, item, false, true) != true)
                {
                    continue;
                }

                if (item is Gold g)
                {
                    gold += g.Amount;
                }
                else
                {
                    items++;
                }
                pack.AddItem(item);
            }

            if (gold == 0 && items == 0)
            {
                return; // the body was already bare — nothing to crow about
            }

            // Worth carrying home. It goes in the bank as soon as the red
            // can Recall, before somebody takes it off this one.
            if (gold >= 100 || items >= 3 || prize != null)
            {
                bot.LootToBank = true;
            }

            bot.Animate(32, 5, 1, true, false, 0); // bend over the body

            var line = ChatLibrary.PickRandom(prize != null ? "pk_prize" : "pk_loot");
            if (!string.IsNullOrEmpty(line))
            {
                bot.Say(line);
            }

            Console.WriteLine(
                $"[pk] {bot.Name} looted {corpse.Owner?.Name ?? "a corpse"}" +
                $" for {gold}gp + {items} item(s)" +
                (dryLoot ? " (stripped bare)" : "") +
                (prize != null ? $" — {prize}" : ""));
        }

        // "a halberd of vanquishing" — the line off the corpse that made
        // the whole ambush worth it.
        private static string DescribeWeapon(BaseWeapon w)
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
            return power != null ? $"a {name} of {power}" : $"an accurate {name}";
        }

        private static Direction Opposite(Direction d)
        {
            return d switch
            {
                Direction.North => Direction.South,
                Direction.South => Direction.North,
                Direction.East  => Direction.West,
                Direction.West  => Direction.East,
                Direction.Up    => Direction.Down,
                Direction.Down  => Direction.Up,
                Direction.Left  => Direction.Right,
                Direction.Right => Direction.Left,
                _ => d,
            };
        }
    }
}
