using System;
using System.Collections.Generic;
using Server.Items;
using Steps = Server.Movement.Movement;

namespace Server.CustomBots
{
    // Plan the short, exact approach separately. The engine can cut across
    // another trigger in a bank of stairs, including one on a different route.
    public sealed class DungeonPadFollower : ILegFollower
    {
        private readonly PlayerBot _bot;
        private readonly Point3D _goal;
        private readonly Stack<Point3D> _path = new();
        private Point3D _expected;
        private Point3D? _blocked;
        private DateTime _retryAt;

        public DungeonPadFollower(PlayerBot bot, Point3D goal)
        {
            _bot = bot;
            _goal = goal;
        }

        public Point3D GetGoalLocation() => _goal;

        // Landing on a return pad does not fire OnMoveOver. Only when
        // starting a new crossing there, find a reversible step off it.
        public bool TryLeaveLanding() => TryReversibleStep(true);

        internal bool TryReversibleStep(bool landing = false)
        {
            var map = _bot.Map;
            if (map == null || map == Map.Internal || _bot.Location != _goal) return false;
            for (int i = 0; i < 8; i++)
            {
                var dir = (Direction)i;
                if (!Steps.CheckMovement(_bot, map, _goal, dir, out int z)) continue;
                int x = _goal.X, y = _goal.Y;
                Steps.Offset(dir, ref x, ref y);
                var next = new Point3D(x, y, z);
                if (ZoneFollower.HasTrigger(map, next) || !map.CanSpawnMobile(x, y, z) ||
                    !Steps.CheckMovement(_bot, map, next, (Direction)(i ^ 4), out int back) ||
                    // Wrong's return step is at Z0 under a Z5 trigger.
                    // Test the actual active pad at the return elevation.
                    (landing ? !TriggersGoal(new Point3D(_goal.X, _goal.Y, back))
                             : back != _goal.Z)) continue;
                _bot.Direction = dir;
                if (_bot.Move(dir)) return true;
                if (_bot.Location != _goal) break;
            }
            return false;
        }
        public void ForceRepath()
        {
            _retryAt = default;
            _path.Clear();
        }

        public bool Follow(bool run, int range)
        {
            var start = _bot.Location;
            if (_bot.Map == null || _bot.Map == Map.Internal) return false;
            if (start == _goal) return true;
            if (start != _expected) ForceRepath();
            if (_path.Count == 0)
            {
                if (Core.Now < _retryAt) return false;
                bool found = Plan(start) || TryDirectStep(start);
                _blocked = null;
                if (!found)
                {
                    _expected = start;
                    _retryAt = Core.Now + TimeSpan.FromSeconds(2);
                    return false;
                }
            }
            _expected = _path.Pop();
            var dir = _bot.GetDirectionTo(_expected);
            _bot.Direction = dir;
            // A mobile can occupy a step that passed the terrain check.
            // Route around that square on the next beat, then allow retries.
            if (!_bot.Move(run ? dir | Direction.Running : dir))
                _blocked = _expected;
            return _bot.Location == _goal;
        }

        // A closed door can hide the entire route from CheckMovement.
        // PlayerBot.Move can open it. Never use this fallback through a
        // different trigger, including one on a parallel stair.
        private bool TryDirectStep(Point3D start)
        {
            // A roof can share the pad's X/Y. After the full search fails,
            // asking for a direction to our own tile sends us away and back
            // indefinitely. Only try the direct fallback on the same floor.
            if ((start.X == _goal.X && start.Y == _goal.Y) ||
                (Math.Abs(start.Z - _goal.Z) > 16 &&
                 Math.Max(Math.Abs(start.X - _goal.X), Math.Abs(start.Y - _goal.Y)) <= 1)) return false;
            int x = start.X, y = start.Y;
            Steps.Offset(_bot.GetDirectionTo(_goal), ref x, ref y);
            var step = new Point3D(x, y, start.Z);
            if (_blocked.HasValue && _blocked.Value == step) return false;
            foreach (var pad in _bot.Map.GetItemsInRange<Teleporter>(step, 0))
                if (pad.Active && pad.Location != _goal) return false;
            _path.Push(step);
            return true;
        }

        private bool Plan(Point3D start)
        {
            var open = new PriorityQueue<Point3D, int>();
            var parent = new Dictionary<Point3D, Point3D> { [start] = start };
            var cost = new Dictionary<Point3D, int> { [start] = 0 };
            open.Enqueue(start, 0);
            while (open.TryDequeue(out var p, out _) && parent.Count < 2048)
            {
                int next = cost[p] + 1;
                for (int i = 0; i < 8; ++i)
                {
                    int x = p.X, y = p.Y;
                    var dir = (Direction)i;
                    Steps.Offset(dir, ref x, ref y);
                    if (!Steps.CheckMovement(_bot, _bot.Map, p, dir, out int z)) continue;
                    var tile = new Point3D(x, y, z);
                    if (cost.TryGetValue(tile, out int old) && old <= next) continue;
                    int distance = Math.Max(Math.Abs(x - _goal.X), Math.Abs(y - _goal.Y));
                    if (distance == 0 && TriggersGoal(tile))
                    {
                        _path.Push(tile);
                        for (; p != start; p = parent[p]) _path.Push(p);
                        return true;
                    }
                    if ((_blocked.HasValue && tile == _blocked.Value) || IsTrigger(tile)) continue;
                    parent[tile] = p;
                    cost[tile] = next;
                    open.Enqueue(tile, next + distance);
                }
            }
            return false;
        }

        private static bool Fires(Teleporter pad, int z) =>
            pad.Active && (pad.Z == z || (pad.Z + pad.ItemData.Height > z && z + 15 > pad.Z));

        private bool TriggersGoal(Point3D tile)
        {
            foreach (var pad in _bot.Map.GetItemsInRange<Teleporter>(tile, 0))
                if (pad.Location == _goal && Fires(pad, tile.Z)) return true;
            return false;
        }

        private bool IsTrigger(Point3D tile)
        {
            foreach (var pad in _bot.Map.GetItemsInRange<Teleporter>(tile, 0))
                if (Fires(pad, tile.Z)) return true;
            return false;
        }
    }
}
