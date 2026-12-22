using System;
using System.Collections.Generic;
using Moves = Server.Movement.Movement;

namespace Server.CustomBots
{
    // A zone link is a useful shortcut, but its chosen crossing can be
    // inaccessible from this side of a building. Search the actual drawn
    // tiles across zone boundaries, preserving the floor on every step.
    internal sealed class MeshDetour
    {
        private readonly Point3D _start, _goal;
        private readonly int _range;
        private readonly bool _allowPrefix;
        private readonly bool _outdoor;
        private readonly bool _climb;
        private readonly bool _corridor;
        private readonly Point3D? _previous;
        private readonly int _arc;
        private readonly int _dx, _dy, _span;
        private readonly PriorityQueue<Point3D, int> _open = new();
        private readonly Dictionary<Point3D, (Point3D parent, int cost)> _seen = new();
        private readonly HashSet<Point3D> _closed = new();
        private Point3D _closest;

        internal static bool UnwantedPad(Map map, Point3D step, Point3D goal)
        {
            if (step.X < 5120 || (step.X == goal.X && step.Y == goal.Y)) return false;
            foreach (var pad in map.GetItemsInRange<Server.Items.Teleporter>(step, 0))
                if (pad.Active && Math.Abs(pad.Z - step.Z) <= 16) return true;
            return false;
        }

        private int Remaining(Point3D p) =>
            Math.Max(Math.Abs(p.X - _goal.X), Math.Abs(p.Y - _goal.Y));

        public MeshDetour(Point3D start, Point3D goal, int range, bool allowPrefix, int arc = 0,
            bool outdoor = false, Point3D? previous = null, bool climb = false, bool corridor = false)
        {
            _climb = climb;
            _corridor = corridor;
            _outdoor = outdoor;
            if (previous is Point3D tile && Math.Max(Math.Abs(tile.X - start.X), Math.Abs(tile.Y - start.Y)) == 1)
                _previous = tile;
            _arc = arc;
            _dx = goal.X - start.X;
            _dy = goal.Y - start.Y;
            _span = Math.Max(1, Math.Max(Math.Abs(_dx), Math.Abs(_dy)));
            _allowPrefix = allowPrefix;
            _start = start;
            _closest = start;
            _goal = goal;
            _range = range;
            _seen[start] = (start, 0);
            _open.Enqueue(start, 0);
        }

        internal static bool Sharp(Point3D prev, Point3D here, int x, int y) =>
            (here.X - prev.X) * (x - here.X) + (here.Y - prev.Y) * (y - here.Y) <= 0;

        // For optional outdoor shortcuts, favor one side of the direct
        // line for the whole leg, easing back toward the target. A finite
        // preference allows trees and narrow crossings to override it.
        private int ArcPenalty(int x, int y)
        {
            double t = Math.Clamp(1.0 - (double)Math.Max(Math.Abs(x - _goal.X),
                Math.Abs(y - _goal.Y)) / _span, 0, 1);
            double lateral = (double)(_dx * (y - _start.Y) - _dy * (x - _start.X)) / _span;
            return (int)Math.Min(48, Math.Abs(lateral - _arc * 4 * t * (1 - t)) * 6);
        }

        // Spread difficult trips across movement ticks. A null path after
        // completion means the search exhausted its budget or ran out of tiles.
        public bool Advance(PlayerBot bot, HashSet<(Point3D from, Point3D to)> blocked,
                            out Stack<Point3D> path) => Search(bot, blocked, out path, 256, false);

        // A preview starts at a prospective arrival. It never moves the bot
        // or advances the waypoint cursor, and must finish in one small slice.
        internal Stack<Point3D> Preview(PlayerBot bot) =>
            Search(bot, null, out var path, 96, true) ? path : null;

        private bool Search(PlayerBot bot, HashSet<(Point3D from, Point3D to)> blocked,
                            out Stack<Point3D> path, int budget, bool preview)
        {
            path = null;
            var map = bot.Map;
            if ((!preview && bot.Location != _start) || map != ZoneRegistry.MeshMap)
                return true;

            for (; budget > 0; budget--)
            {
                // A distant leg may cross several walled towns. Keep a
                // verified prefix only if it advances at least 48 tiles.
                // An exhausted frontier means there is no connected path.
                if (!_open.TryDequeue(out var here, out _)) return true;
                if (!_closed.Add(here)) continue;
                if (Remaining(here) < Remaining(_closest)) _closest = here;
                bool reached = PathFollower.Check(here, _goal, _range);
                // The follower stops at the first in-range tile. A shortcut
                // that runs underneath a landing would finish too early.
                if (_climb && reached && here.Z != _goal.Z) continue;
                if (reached || _closed.Count >= 24000)
                {
                    if (!reached && (!_allowPrefix || Remaining(_closest) > Remaining(_start) - 48))
                        return true;
                    path = new Stack<Point3D>();
                    for (var p = reached ? here : _closest; p != _start; p = _seen[p].parent)
                        path.Push(p);
                    return true;
                }

                int cost = _seen[here].cost;
                for (int i = 0; i < 8; i++)
                {
                    var dir = (Direction)i;
                    int x = here.X, y = here.Y;
                    Moves.Offset(dir, ref x, ref y);
                    if (!Moves.CheckMovement(bot, map, here, dir, out int z))
                    {
                        if (!Walkable.ClosedDoorAt(map, x, y, here.Z)) continue;
                        z = here.Z;
                    }
                    var next = new Point3D(x, y, z);
                    if (_climb && (z < here.Z || z > _goal.Z || z - here.Z > 7)) continue;
                    if (_closed.Contains(next) || blocked?.Contains((here, next)) == true) continue;
                    int g = cost + ((i & 1) == 0 ? 10 : 14);
                    // Carry the incoming direction across leg boundaries. Costs
                    // are soft so a tight passage can still force a sharp turn.
                    if (_arc != 0 || _outdoor)
                    {
                        var prev = here == _start ? _previous : _seen[here].parent;
                        if (prev is Point3D p && Sharp(p, here, x, y))
                            g += next == p ? 64 : 24;
                        // Start veering before the last tile against a wall.
                        // The diagonal at the wall can close during travel.
                        if (_outdoor && (i & 1) != 0 && prev is Point3D from &&
                            (from.X == here.X || from.Y == here.Y) &&
                            !Moves.CheckMovement(bot, map, here,
                                Utility.GetDirection(from.X, from.Y, here.X, here.Y), out _))
                            g += 18;
                    }
                    if (_seen.TryGetValue(next, out var old) && old.cost <= g) continue;
                    // In the dungeon strip, a doorway or narrow passage can be
                    // missing from the painted outline. The movement check above
                    // still applies, and no intermediate teleporter is allowed.
                    if ((_corridor ? x < 5120 : ZoneRegistry.MeshZoneAt(next) == null) ||
                        UnwantedPad(map, next, _goal)) continue;
                    if (_outdoor && ZoneFollower.HasTrigger(map, next)) continue;
                    _seen[next] = (here, g);
                    int dx = Math.Abs(x - _goal.X), dy = Math.Abs(y - _goal.Y);
                    // Weight progress toward distant goals over exploring
                    // every equally short path through open terrain.
                    int priority = g + 16 * Math.Max(dx, dy) + 6 * Math.Min(dx, dy);
                    if (_climb) priority += 4 * (_goal.Z - z);
                    if (_arc != 0)
                    {
                        priority += ArcPenalty(x, y);
                        var parent = _seen[here].parent;
                        if (here != _start && (here.X - parent.X != x - here.X ||
                            here.Y - parent.Y != y - here.Y)) priority += 3;
                    }
                    _open.Enqueue(next, priority);
                }
            }
            return false;
        }
    }
}
