// =========================================================================
// PKBehavior.Errands.cs — a red's trip to Buccaneer's Den.
//
// Recall in, walk up to a banker, say "bank", put the loot away and take
// out what is missing. Then the shops, if there is anything to buy, and
// Recall back to where it was hunting.
//
// The trip belongs to the PK brain, so a Recall cannot replace its gang,
// hunt area or combat behaviour with a fresh travel brain. It has no
// clock on it: it is over when the red has done what it came for. A fight
// interrupts it and it carries on afterwards, and a red that stops getting
// closer to a counter tries another way there.
// =========================================================================

using System;
using System.Collections.Generic;
using Server;
using Server.Mobiles;
using Server.Spells;

namespace Server.CustomBots
{
    public partial class PKBehavior
    {
        private enum Errand
        {
            None,
            Leaving,  // off the mainland, by Recall or a mate's gate
            ToBank,
            AtBank,   // said "bank", box opening
            Deciding, // done at a counter; what next?
            ToShop,
            Buying,
            Home
        }

        private Errand _errand;
        private BotDestination _supplyStop;
        private Point3D _supplyOrigin;
        private Map _supplyMap;
        private bool _backToSpawn;
        private DateTime _nextErrandTry, _nextSupplyCast, _pauseUntil, _nextPlea;
        private int _pleas, _refusals;
        private readonly HashSet<string> _shopped = new();

        private static readonly TimeSpan ErrandRest = TimeSpan.FromMinutes(10);
        private static readonly TimeSpan CastPace = TimeSpan.FromSeconds(6);
        private static readonly TimeSpan PleaPace = TimeSpan.FromSeconds(15);

        internal bool CanFinishSupplyCast(PlayerBot bot) =>
            _errand != Errand.None && bot.Behavior == this && bot.Map == _supplyMap &&
            _phase == Phase.Patrol && bot.Combatant == null && _pursuers.Count == 0;

        private string ErrandStatus => _errand switch
        {
            Errand.Leaving or Errand.ToBank => "heading to the bank",
            Errand.AtBank                   => "at the bank",
            Errand.Home                     => "heading back out",
            _                               => "shopping"
        };

        // The crowd at the island's bank (BankFixtures). It stays there, and
        // it is who the others borrow from and call on for a gate.
        private static bool HoldsBank(PlayerBot bot) =>
            bot.Spawner is FixedRoleBotSpawner { Deleted: false } post && RedTerritory.Contains(post.Location);

        private static void Pause(out DateTime until, int min, int max) =>
            until = Core.Now + TimeSpan.FromMilliseconds(Utility.RandomMinMax(min, max));

        // Loot and an empty weapon hand do not wait for the shopping timer.
        private bool WantsErrand(PlayerBot bot)
        {
            if (Core.Now < _nextErrandTry || _patrol?.MagicTravelPending == true || IsGuarded(bot))
            {
                return false;
            }
            _nextErrandTry = Core.Now + TimeSpan.FromSeconds(4);

            // The engine lets nobody Recall fresh from a crime or a fight.
            bool home = RedTerritory.Contains(bot.Location);
            if (!home && (bot.Criminal || SpellHelper.CheckCombat(bot)))
            {
                return false;
            }
            // One that has run out of ways to Recall asks for a gate.
            if (bot.LootToBank || RedStash.NeedsKit(bot) || !home && (!RedStash.HasWayHome(bot) || HoldsBank(bot)))
            {
                return true;
            }
            if (Core.Now < bot.NextSupplyErrandAt)
            {
                return false;
            }
            bot.NextSupplyErrandAt = Core.Now + TimeSpan.FromSeconds(30);
            return (home || MagicTravel.CanTravel(bot)) && BotSupplies.PickStop(bot) != null;
        }

        private void EndErrand(PlayerBot bot)
        {
            StopErrandWalk();
            _errand = Errand.None;
            _supplyStop = null;
            _supplyMap = null;
            bot.NextSupplyErrandAt = Core.Now + ErrandRest;
            if (_backToSpawn)
            {
                // Raised at some shrine, now back on its own ground.
                _hunt = PKSpawnData.HuntAreaFor(bot.Location);
                _camp = HoldsBank(bot) ? _supplyOrigin : bot.Location;
            }
            BackToProwling(bot);
        }

        // A leashed red and a dungeon red walk their ground without a patrol.
        private void BackToProwling(PlayerBot bot)
        {
            if (_hunt == null && !DungeonRegistry.IsInDungeon(bot))
            {
                ClearAmbush(bot);
            }
        }

        // Returns true when this tick belongs to the errand.
        private bool TickSupplies(PlayerBot bot)
        {
            if (_pursuers.Count > 0 || bot.Spell != null || bot.Target != null || bot.Combatant != null)
            {
                return _errand != Errand.None;
            }

            if (_errand == Errand.None)
            {
                if (!WantsErrand(bot) || RedStash.Bank(bot) is not { } bank)
                {
                    return false;
                }
                _supplyStop = bank;
                _supplyMap = bot.Map;
                _supplyOrigin = bot.Location;
                _backToSpawn = (bot.NeedsKit || HoldsBank(bot)) &&
                               bot.Spawner is PlayerBotSpawner { Deleted: false } home && home.Map == bot.Map;
                if (_backToSpawn)
                {
                    _supplyOrigin = ((PlayerBotSpawner)bot.Spawner).Location;
                }
                _shopped.Clear();
                _pleas = _refusals = _detours = 0;
                _nextSupplyCast = _nextPlea = Core.Now;
                _patrol?.OnDetached(bot);
                _errand = Errand.Leaving;
                Console.WriteLine($"[supplies] {bot.Name} heading to {bank.Name}" +
                                  (bot.LootToBank ? " with loot" : RedStash.NeedsKit(bot) ? " to re-gear" : ""));
            }

            if (bot.Map != _supplyMap)
            {
                EndErrand(bot);
                return true;
            }

            // Carried off the island halfway through. It cannot walk back.
            if (!RedTerritory.Contains(bot.Location) && _errand != Errand.Leaving &&
                (_errand != Errand.Home || RedTerritory.Contains(_supplyOrigin)))
            {
                StopErrandWalk();
                _supplyStop = RedStash.Bank(bot) ?? _supplyStop;
                _pleas = 0;
                _errand = Errand.Leaving;
            }

            switch (_errand)
            {
                case Errand.Leaving:  TickLeaving(bot);  break;
                case Errand.ToBank:   TickToBank(bot);   break;
                case Errand.AtBank:   TickAtBank(bot);   break;
                case Errand.Deciding: TickDeciding(bot); break;
                case Errand.ToShop:   TickToShop(bot);   break;
                case Errand.Buying:   TickBuying(bot);   break;
                case Errand.Home:     TickHome(bot);     break;
            }
            return true;
        }

        private void TickLeaving(PlayerBot bot)
        {
            if (RedTerritory.Contains(bot.Location))
            {
                _errand = Errand.ToBank;
                TickToBank(bot);
                return;
            }
            if (bot.Criminal || SpellHelper.CheckCombat(bot))
            {
                // A fight came first. Back to prowling until it can Recall,
                // not standing around for it.
                _errand = Errand.None;
                _supplyStop = null;
                BackToProwling(bot);
                return;
            }
            if (!RedStash.HasWayHome(bot))
            {
                CallForGate(bot);
                return;
            }
            if (Core.Now >= _nextSupplyCast)
            {
                _nextSupplyCast = Core.Now + CastPace;
                MagicTravel.TrySupplyRecall(bot, this, _supplyStop, _supplyStop.ArrivalPoint ?? _supplyStop.Location);
            }
        }

        // No scroll, no reagents, and the island cannot be walked to. Ask
        // for a gate, the way anybody did.
        private void CallForGate(PlayerBot bot)
        {
            if (Core.Now < _nextPlea)
            {
                return;
            }
            _nextPlea = Core.Now + PleaPace;
            if (_pleas++ % 4 == 0)
            {
                RedStash.Speak(bot, "red_gate_ask");
                return; // give somebody time to answer
            }

            PlayerBot caster = null;
            foreach (var m in World.Mobiles.Values)
            {
                if (m is PlayerBot { Alive: true, Deleted: false, Combatant: null, Spell: null } mate && mate != bot &&
                    mate.Map == bot.Map && (RedTerritory.Contains(mate.Location) || mate.InRange(bot, 18)) && mate.Behavior is PKBehavior { _phase: Phase.Patrol, _errand: not Errand.Home and not Errand.Leaving } &&
                    MagicTravel.CanGate(mate) && !IsGuarded(mate) &&
                    (caster == null || RedTerritory.Contains(mate.Location) && !RedTerritory.Contains(caster.Location)))
                {
                    caster = mate;
                }
            }
            if (caster != null)
            {
                Console.WriteLine($"[red] {caster.Name} opens a gate for {bot.Name}, who has no way to the bank");
                RedStash.Speak(caster, "red_gate_give");
                MagicTravel.GateFor(caster, bot, this, _supplyStop);
            }
            else if (_pleas > 6 && PlayerNear(bot.Map, bot.Location))
            {
                // No good standing here unarmed in front of somebody. Walk
                // on and ask again somewhere else.
                _errand = Errand.None;
                _supplyStop = null;
                _nextErrandTry = Core.Now + TimeSpan.FromSeconds(45);
                BackToProwling(bot);
            }
            else if (_pleas > 6)
            {
                // Nobody left who can cast it. Somebody with a boat, then,
                // as long as no player is there to see it was not one.
                var shore = MagicTravel.LandingNear(bot, _supplyStop);
                if (!PlayerNear(bot.Map, shore))
                {
                    Console.WriteLine($"[red] {bot.Name} found nobody to open a gate and took a boat to the island");
                    bot.MoveToWorld(shore, bot.Map);
                }
            }
        }

        private static bool PlayerNear(Map map, Point3D spot)
        {
            foreach (var m in map.GetMobilesInRange(spot, SightRange + 6))
            {
                if (m.Player && m is not PlayerBot)
                {
                    return true;
                }
            }
            return false;
        }

        private void TickToBank(PlayerBot bot)
        {
            // Walk up to somebody and do business with them, not with the
            // tile the Recall happened to land on.
            var banker = BotBanking.FindBanker(bot);
            var goal = banker?.Location ?? _supplyStop.ArrivalPoint ?? _supplyStop.Location;
            if (!WalkTo(bot, goal, _supplyStop, 3))
            {
                return;
            }
            if (banker != null)
            {
                bot.Direction = bot.GetDirectionTo(banker);
            }
            bot.Say("bank");
            Console.WriteLine($"[red] {bot.Name} says 'bank' at ({bot.X},{bot.Y})");
            _errand = Errand.AtBank;
            Pause(out _pauseUntil, 2500, 5000);
        }

        private void TickAtBank(PlayerBot bot)
        {
            // "I will not do business with a criminal!"
            if (Core.Now < _pauseUntil || bot.Criminal)
            {
                return;
            }
            int drawn = RedStash.Visit(bot, _supplyStop);
            if (drawn > 0)
            {
                bot.Say($"withdraw {drawn}");
            }
            TakeStock(bot);
            _errand = Errand.Deciding;
            Pause(out _pauseUntil, 4000, 9000);
        }

        private void TickDeciding(PlayerBot bot)
        {
            if (Core.Now < _pauseUntil)
            {
                return;
            }
            if (RedStash.NextShop(bot, _shopped) is { } shop)
            {
                _supplyStop = shop;
                _detours = 0;
                _errand = Errand.ToShop;
                return;
            }
            if (!RedStash.Ready(bot))
            {
                // Broke, or the shelf was bare. Back to the bank, where the
                // others are, and around again.
                _supplyStop = RedStash.Bank(bot);
                if (_supplyStop == null)
                {
                    EndErrand(bot);
                }
                else if (WalkTo(bot, BotBanking.FindBanker(bot)?.Location ?? _supplyStop.ArrivalPoint ?? _supplyStop.Location, _supplyStop, 4))
                {
                    bool lent = RedStash.Borrow(bot);
                    _shopped.Clear();
                    Pause(out _pauseUntil, lent ? 3000 : 20000, lent ? 5000 : 40000);
                }
                return;
            }

            bot.NeedsKit = false;
            TakeStock(bot);
            if (RedTerritory.Contains(_supplyOrigin) && !HoldsBank(bot))
            {
                EndErrand(bot); // was only passing through
                return;
            }
            _errand = Errand.Home;
            _nextSupplyCast = Core.Now;
        }

        private void TickToShop(PlayerBot bot)
        {
            var seller = RedStash.FindSeller(bot, _supplyStop);
            var goal = seller?.Location ?? _supplyStop.ArrivalPoint ?? _supplyStop.Location;
            if (WalkTo(bot, goal, _supplyStop, 3))
            {
                if (seller != null)
                {
                    bot.Direction = bot.GetDirectionTo(seller);
                    bot.Say("vendor buy");
                }
                _errand = Errand.Buying;
                Pause(out _pauseUntil, 2000, 4000);
            }
        }

        private void TickBuying(PlayerBot bot)
        {
            if (Core.Now < _pauseUntil)
            {
                return;
            }
            RedStash.Buy(bot, _supplyStop, RedStash.FindSeller(bot, _supplyStop));
            _shopped.Add(_supplyStop.Name);
            TakeStock(bot);
            _errand = Errand.Deciding;
            Pause(out _pauseUntil, 1500, 3500);
        }

        private void TickHome(PlayerBot bot)
        {
            // One of the bank crowd walks back to its spot.
            if (bot.InRange(_supplyOrigin, 8) ||
                RedTerritory.Contains(_supplyOrigin) && WalkTo(bot, _supplyOrigin, RedStash.Bank(bot), 8))
            {
                EndErrand(bot);
                return;
            }
            if (RedTerritory.Contains(_supplyOrigin))
            {
                return;
            }
            if (Core.Now < _nextSupplyCast)
            {
                return;
            }
            _nextSupplyCast = Core.Now + CastPace;
            if (!RedStash.HasWayHome(bot))
            {
                _errand = Errand.Deciding; // fizzled the last of it away: buy more
                _shopped.Clear();
                return;
            }
            if (MagicTravel.CanTravel(bot) && !SpellHelper.CheckCombat(bot) && !bot.Criminal &&
                !MagicTravel.TrySupplyRecall(bot, this, null, _supplyOrigin) && ++_refusals >= 5)
            {
                Console.WriteLine($"[supplies] {bot.Name} cannot land back at {_supplyOrigin} — going elsewhere");
                _refusals = 0;
                if (!_backToSpawn && bot.Spawner is PlayerBotSpawner { Deleted: false } home && home.Map == bot.Map)
                {
                    _backToSpawn = true; // to its crew, then
                    _supplyOrigin = home.Location;
                    return;
                }
                // Its hunting ground is out of reach. The patrol finds a way off.
                _backToSpawn = false;
                _hunt = null;
                EndErrand(bot);
            }
        }

        // ---- Walking the island ------------------------------------------
        // The decision tick is two seconds wide, so the feet get a timer of
        // their own. Short hops are walked straight; anything farther than
        // the path finder can see goes from waypoint to waypoint.
        private const int StraightWalk = 16;
        private static readonly TimeSpan NoCloser = TimeSpan.FromSeconds(8);

        private readonly Queue<Point3D> _road = new();
        private readonly Queue<Point3D> _wayOut = new();
        private PathFollower _walk;
        private Timer _walkTimer;
        private Point3D _walkGoal;
        private int _walkRange, _walkLeft, _detours;
        private DateTime _walkCloserAt;

        private static int Tiles(Point3D a, Point3D b) => Math.Max(Math.Abs(a.X - b.X), Math.Abs(a.Y - b.Y));

        // True once the bot is at the goal, or as near as anybody gets.
        private bool WalkTo(PlayerBot bot, Point3D goal, BotDestination stop, int range)
        {
            int tiles = Tiles(goal, bot.Location);
            if (tiles <= range && Math.Abs(goal.Z - bot.Z) < 16)
            {
                StopErrandWalk();
                return true;
            }

            _walkRange = range;
            if (Tiles(goal, _walkGoal) > 2)
            {
                SetOff(bot, goal, tiles > StraightWalk);
            }

            int left = _road.Count * 100 + Tiles(bot.Location, _road.Count > 0 ? _road.Peek() : goal);
            if (left < _walkLeft)
            {
                _walkLeft = left;
                _walkCloserAt = Core.Now;
            }
            else if (Core.Now - _walkCloserAt > NoCloser)
            {
                if (tiles <= range + 5 && bot.InLOS(goal))
                {
                    StopErrandWalk(); // across the counter
                    return true;
                }
                _detours++;
                Console.WriteLine($"[red] {bot.Name} is stuck at {bot.Location}, {tiles} tiles short of {stop.Name} — trying another way");
                if (_detours % 3 == 0 && MagicTravel.CanTravel(bot))
                {
                    StopErrandWalk();
                    MagicTravel.TrySupplyRecall(bot, this, stop, stop.ArrivalPoint ?? stop.Location);
                    return false;
                }
                SetOff(bot, goal, _road.Count == 0);
            }

            if (_walkTimer == null)
            {
                var pace = TimeSpan.FromMilliseconds(bot.ComputeMovementSpeed(Direction.Running, false));
                _walkTimer = Timer.DelayCall(pace, pace, () => ErrandStep(bot));
            }
            return false;
        }

        private void SetOff(PlayerBot bot, Point3D goal, bool byRoad)
        {
            _walk = null;
            _walkGoal = goal;
            _walkLeft = int.MaxValue;
            _walkCloserAt = Core.Now;
            _road.Clear();
            _wayOut.Clear();

            var graph = WaypointRegistry.Graph;
            if (!byRoad || graph?.FindNearestNode(bot.Location) is not { } from || graph.FindNearestNode(goal) is not { } to ||
                graph.FindPath(from.Name, to.Name) is not { } path)
            {
                return;
            }
            foreach (var name in path)
            {
                _road.Enqueue(graph.Get(name).Location);
            }
        }

        private void ErrandStep(PlayerBot bot)
        {
            if (bot.Deleted || !bot.Alive || bot.Behavior != this || _phase != Phase.Patrol ||
                _errand == Errand.None || bot.Combatant != null || bot.Spell != null)
            {
                StopErrandWalk();
                return;
            }
            if (bot.Frozen || bot.Paralyzed)
            {
                return;
            }
            if (_wayOut.Count > 0)
            {
                SqueezeOut(bot);
                return;
            }
            while (_road.Count > 0 && bot.InRange(_road.Peek(), 3))
            {
                _road.Dequeue();
                _walk = null;
            }
            if (_road.Count == 0 && bot.InRange(_walkGoal, _walkRange))
            {
                return;
            }
            if (_walk == null)
            {
                var next = _road.Count > 0 ? _road.Peek() : _walkGoal;
                _walk = new PathFollower(bot, next);
                // The path finder takes anybody standing in a doorway for a
                // wall. The bank's door is one tile wide and the banker
                // likes to stand in it, so push past the way a player does.
                if (_road.Count > 0 && !new MovementPath(bot, next).Success &&
                    ExitWalk.FindWayOut(bot, out _, out _) is { } way)
                {
                    foreach (var step in way)
                    {
                        _wayOut.Enqueue(step);
                    }
                    return;
                }
            }
            _walk.Follow(run: true, range: 1);
        }

        private void SqueezeOut(PlayerBot bot)
        {
            var step = _wayOut.Peek();
            if (Tiles(bot.Location, step) <= 1)
            {
                bot.Move(bot.GetDirectionTo(step) | Direction.Running);
                if (bot.X != step.X || bot.Y != step.Y)
                {
                    return; // shoving takes a full breath. Try again.
                }
                _wayOut.Dequeue();
                if (_wayOut.Count > 0)
                {
                    return;
                }
            }
            SetOff(bot, _walkGoal, true); // out, or knocked off course
        }

        private void StopErrandWalk()
        {
            _walkTimer?.Stop();
            _walkTimer = null;
            _walk = null;
            _walkGoal = Point3D.Zero;
            _road.Clear();
            _wayOut.Clear();
        }
    }
}
