// =========================================================================
// ZoneFollower.cs — the leg walker for the painted walk mesh.
//
// Same three calls as the engine's PathFollower (Follow, GetGoalLocation,
// ForceRepath), so TravelerBehavior swaps one for the other and nothing
// else in it changes. LegFollowers.Create picks: a ZoneFollower when the
// bot walks zones and both ends of the leg sit inside mesh zones, else
// the engine walker wrapped in EnginePathFollower.
//
// Inside a zone the bot steps straight at its target. When the next tile
// is blocked (a lamp post, a bench, another bot) it tries a step to
// either side, and failing that runs a small A* over the tiles of the
// current and next zone only. Hand-drawn zones are not assumed clean;
// this is what makes a street drawn as one shape walkable.
//
// If routing fails or the bot stalls twice on the mesh, the leg falls
// back to the engine walker. Bots never get worse than today.
// =========================================================================

using System;
using System.Collections.Generic;
using Server;
using CalcMoves = Server.Movement.Movement;

namespace Server.CustomBots
{
    public interface ILegFollower
    {
        bool Follow(bool run, int range);
        Point3D GetGoalLocation();
        void ForceRepath();
    }

    public sealed class EnginePathFollower : ILegFollower
    {
        private readonly PathFollower _inner;
        private readonly Mobile _from;
        private MoveMethod _runStep;

        public EnginePathFollower(Mobile from, Point3D goal)
        {
            _from = from;
            _inner = new PathFollower(from, goal);
        }

        // PathFollower can drop the running bit when retrying a blocked
        // step. Only override movement on legs that requested a run.
        private MoveResult RunStep(Direction d, bool _) =>
            _from.Move(d | Direction.Running) ? MoveResult.Success : MoveResult.Blocked;

        public bool Follow(bool run, int range)
        {
            _inner.Mover = run ? (_runStep ??= RunStep) : null;
            return _inner.Follow(run, range);
        }

        public Point3D GetGoalLocation() => _inner.GetGoalLocation();
        public void ForceRepath() => _inner.ForceRepath();
    }

    public static class LegFollowers
    {
        public static ILegFollower Create(PlayerBot bot, Point3D goal, bool? useZones)
        {
            if (bot?.Map == null)
            {
                return new EnginePathFollower(bot, goal);
            }
            if (bot.Behavior is DungeonCrawlerBehavior && useZones != false &&
                ZoneFollower.NeedsFloorApproach(bot, goal))
                return new ZoneFollower(bot, goal);
            if (!ZoneNav.WantsZones(bot, useZones))
            {
                ZoneNavStats.LegNotWanted();
                return new EnginePathFollower(bot, goal);
            }
            // Some legacy dungeon nodes store zero even on raised or sunken
            // floors. Only substitute a verified surface at the same XY when
            // the placeholder is unstandable and the surface is on the mesh.
            if (goal.X >= 5120 && goal.Z == 0 && bot.Map == ZoneRegistry.MeshMap &&
                ZoneRegistry.MeshZoneAt(goal) == null &&
                Walkable.TryFindSeedZ(bot.Map, goal.X, goal.Y, 0, out int floor) && floor != 0 &&
                ZoneRegistry.MeshZoneAt(goal.X, goal.Y, floor) != null)
                goal = new Point3D(goal.X, goal.Y, floor);
            bool startOn = bot.Map == ZoneRegistry.MeshMap && ZoneRegistry.MeshZoneAt(bot.Location) != null;
            bool goalOn = bot.Map == ZoneRegistry.MeshMap && ZoneRegistry.MeshZoneAt(goal) != null;
            if (!startOn || !goalOn)
            {
                ZoneNavStats.LegOffMesh(bot.Location, startOn, goal, goalOn);
            }
            else
            {
                ZoneNavStats.LegOnMesh();
                if (ZoneNav.Verbose || useZones == true)
                {
                    Console.WriteLine($"[zones] {bot.Name} walks zones: ({bot.X},{bot.Y}) -> ({goal.X},{goal.Y})");
                }
                return new ZoneFollower(bot, goal);
            }
            return new EnginePathFollower(bot, goal);
        }
    }

    public sealed class ZoneFollower : ILegFollower
    {
        private readonly PlayerBot _bot;
        private readonly Point3D _goal;
        private readonly Map _map;

        private ZoneNav.Route _route;
        private int _idx;
        private int _replans;
        private EnginePathFollower _fallback;
        private MeshDetour _search;
        private Stack<Point3D> _detour;
        private int _detourAttempts;
        private int _lastSearchDistance = int.MaxValue;
        private bool _planApproach;
        private Point3D? _previousStep;

        // At busy gate plazas the zone route can send a short leg back
        // through the previous doorway. Request a tile path on the first step.
        internal void PlanLocalApproach() => _planApproach = true;
        private bool _outdoorApproach;
        internal void PlanOutdoorApproach(Point3D? previous)
        {
            _outdoorApproach = true;
            if (previous is Point3D tile && Cheb(tile, _bot.Location) == 1)
                _previousStep = tile;
            // A numbered leg can end on a dock or inside a smaller painted
            // zone. Try a connected tile path before coarse zone routing
            // sends the walker to the engine fallback at that boundary.
            _planApproach = true;
        }
        private HashSet<(Point3D from, Point3D to)> _blockedSteps;
        private bool _counted;
        public string FallbackReason { get; private set; }

        // Strict: never hand the leg to the engine walker. A leg the mesh
        // cannot walk stops and says why (Failed). The mesh-only test trip
        // uses this, so a pass means the drawn zones did all the walking.
        public bool Strict { get; init; }
        public bool Failed { get; private set; }
        public string FailReason { get; private set; }

        // Local detour inside the current zone.
        private List<Point3D> _local;
        private int _localIdx;
        private DateTime _nextLocalPlan = DateTime.MinValue;

        // Progress toward the current target.
        private int _bestDist = int.MaxValue;
        private DateTime _lastProgress = DateTime.MinValue;
        private static readonly TimeSpan StallAfter = TimeSpan.FromSeconds(4);
        private static readonly TimeSpan LocalPlanEvery = TimeSpan.FromMilliseconds(800);

        private const int LocalMaxExpansions = 2500;
        private const int LocalHalfBox = 48;

        private readonly bool _corridor;

        // Ice's raised gallery extends past the painted floor. For short
        // approaches at an outline edge, prove the entire walk with engine
        // movement checks. Never join two different painted floors this way.
        internal static bool NeedsFloorApproach(PlayerBot bot, Point3D goal) =>
            bot.Map == Map.Felucca && bot.Map == ZoneRegistry.MeshMap &&
            bot.X >= 5120 && goal.X >= 5120 && Cheb(bot.Location, goal) <= 96 &&
            (ZoneRegistry.DungeonZoneAt(bot.Location) == null ||
             ZoneRegistry.DungeonZoneAt(goal) == null);

        public ZoneFollower(PlayerBot bot, Point3D goal)
        {
            _bot = bot;
            _goal = goal;
            _map = bot.Map;
            _corridor = (bot.Behavior is DungeonCrawlerBehavior && NeedsFloorApproach(bot, goal)) ||
                bot.X >= 5120 && goal.X >= 5120 &&
                ZoneRegistry.DungeonZoneAt(bot.Location) is { } floor &&
                ZoneRegistry.DungeonZoneAt(goal) is { } end &&
                (floor == end ||
                 // A room area can be nested in the same dungeon floor.
                 // Follow walkable corridors to it instead of aiming at
                 // the centroid of a blocked doorway link.
                 (bot.Behavior is DungeonCrawlerBehavior && (floor.IsDungeonRoom || end.IsDungeonRoom) &&
                  ZoneRegistry.ZoneConnected(bot.Location, goal)));
            _planApproach = _corridor || Cheb(bot.Location, goal) > LocalHalfBox;
        }

        public bool OnMesh => _fallback == null;

        private const int OutdoorLimit = 112;
        internal static bool Ordinary(WaypointNode n) =>
            n is { ArrivalRange: 0 } && n.Location.X < 5120 &&
            n.Name.StartsWith("WP ", StringComparison.Ordinal) && int.TryParse(n.Name.AsSpan(3), out _);

        // Look across up to five ordinary legs. Never skip a named stop,
        // a precision waypoint, or the final arrival. Only advance the
        // traveler's cursor after a complete, executable path is in hand.
        internal static ZoneFollower LookAhead(PlayerBot bot, WaypointGraph graph,
            IReadOnlyList<string> plan, int index, int range, out int target, Point3D? incoming)
        {
            target = index;
            if (index < 1 || index + 2 >= plan.Count || bot.X >= 5120 ||
                bot.Map != ZoneRegistry.MeshMap || range < 2) return null;
            int end = index;
            var last = bot.Location;
            int length = 0;
            for (int i = index; i <= index + 4 && i < plan.Count - 1; i++)
            {
                var n = graph.Get(plan[i]);
                if (!Ordinary(n)) break;
                int gap = Cheb(last, n.Location);
                length += gap;
                if (gap > (i == index ? 41 : WaypointGraph.MaxLegDistance) ||
                    length > 148 || Math.Abs(n.Location.Z - bot.Z) > 8 ||
                    ZoneRegistry.MeshZoneAt(n.Location)?.IsWalk != true) break;
                end = i;
                last = n.Location;
            }
            if (end == index)
            {
                // A short first leg can point away from the foot of a climb.
                // Check before taking that first step into a dead end.
                var near = graph.Get(plan[index]);
                var next = graph.Get(plan[index + 1]);
                if (!Ordinary(near) || !Ordinary(next) || Cheb(bot.Location, near.Location) > range + 3 ||
                    Cheb(near.Location, next.Location) > WaypointGraph.MaxLegDistance ||
                    ZoneRegistry.MeshZoneAt(near.Location)?.IsWalk != true ||
                    !MeshDetour.Sharp(bot.Location, near.Location, next.Location.X, next.Location.Y)) return null;
                var climb = TryClimb(bot, next.Location, range, incoming);
                if (climb != null) target++;
                return climb;
            }
            if (end > index + 2 && Utility.Random(4) == 0) end--;
            // At most two longer searches plus the original short bend.
            int tries = 0;
            for (int i = end; i > index; i--)
            {
                var goal = graph.Get(plan[i]).Location;
                int d = Cheb(bot.Location, goal);
                if (d > OutdoorLimit || (i > index + 1 && (d < 20 || tries >= 2))) continue;
                tries++;
                var walk = TryOutdoorLeg(bot, goal, range, incoming);
                if (walk == null) continue;
                target = i;
                return walk;
            }
            return null;
        }

        internal static bool HasTrigger(Map map, Point3D tile)
        {
            foreach (var pad in map.GetItemsInRange<Server.Items.Teleporter>(tile, 0))
                if (pad.Active && Math.Abs(pad.Z - tile.Z) <= 16) return true;
            return false;
        }

        // Choose a single gentle arc for this leg. Each step still advances
        // along the dominant axis. Reject the entire arc at a wall, door,
        // steep drop, or edge of the outdoor drawing.
        internal static ZoneFollower TryOpenGround(PlayerBot bot, Point3D goal, int range, Point3D? incoming)
        {
            var from = bot.Location;
            int distance = Cheb(from, goal);
            if (distance < 12 || distance > OutdoorLimit || range < 2 || from.X >= 5120 || goal.X >= 5120 ||
                Math.Abs(from.Z - goal.Z) > 5 || bot.Map != ZoneRegistry.MeshMap ||
                ZoneRegistry.MeshZoneAt(from)?.IsWalk != true || ZoneRegistry.MeshZoneAt(goal)?.IsWalk != true)
                return null;

            int dx = goal.X - from.X, dy = goal.Y - from.Y;
            bool horizontal = Math.Abs(dx) >= Math.Abs(dy);
            int side = Utility.RandomBool() ? 1 : -1;
            int width = side * Utility.RandomMinMax(1, Math.Min(5, distance / 10));
            var previous = from;
            var tiles = new List<Point3D>(distance);
            for (int i = 1; i <= distance; i++)
            {
                double t = (double)i / distance;
                double offset = width * 4 * t * (1 - t);
                int x = from.X + (int)Math.Round(dx * t + (horizontal ? 0 : offset));
                int y = from.Y + (int)Math.Round(dy * t + (horizontal ? offset : 0));
                if (Math.Abs(x - previous.X) > 1 || Math.Abs(y - previous.Y) > 1) return null;
                // Let the mesh search round the corner instead of committing
                // to an otherwise clear arc that starts with a sharp turn.
                if (i == 1 && incoming is Point3D prior && Cheb(prior, from) == 1 &&
                    MeshDetour.Sharp(prior, from, x, y)) return null;
                var dir = Utility.GetDirection(previous.X, previous.Y, x, y);
                if (!CalcMoves.CheckMovement(bot, bot.Map, previous, dir, out int z) ||
                    Math.Abs(z - previous.Z) > 3 || ZoneRegistry.MeshZoneAt(x, y, z)?.IsWalk != true ||
                    Walkable.ClosedDoorAt(bot.Map, x, y, z)) return null;
                previous = new Point3D(x, y, z);
                if (HasTrigger(bot.Map, previous)) return null;
                tiles.Add(previous);
                if (PathFollower.Check(previous, goal, range) && Math.Abs(z - goal.Z) <= 5)
                {
                    tiles.Reverse();
                    return new ZoneFollower(bot, goal) { _detour = new Stack<Point3D>(tiles), _planApproach = false, _previousStep = incoming };
                }
            }
            return null;
        }

        // Round a bend between ordinary outdoor waypoints only when a
        // complete walk on the current floor fits a single search slice.
        internal static ZoneFollower TryOutdoorLeg(PlayerBot bot, Point3D goal, int range, Point3D? incoming)
        {
            int distance = Cheb(bot.Location, goal);
            if (distance < 8 || distance > OutdoorLimit || Math.Abs(bot.Z - goal.Z) > 5 ||
                !ZoneNav.CoversBoth(bot.Map, bot.Location, goal) ||
                ZoneRegistry.MeshZoneAt(bot.Location)?.IsWalk != true)
                return null;

            var open = TryOpenGround(bot, goal, range, incoming);
            if (open != null) return open;
            int arc = Utility.RandomMinMax(1, Math.Min(6, Math.Max(1, distance / 12)));
            var search = new MeshDetour(bot.Location, goal, range, allowPrefix: false,
                arc: Utility.RandomBool() ? arc : -arc, previous: incoming);
            if (!search.Advance(bot, null, out var path) || path == null ||
                path.Count == 0 || path.Count > distance + Math.Max(6, distance / 8)) return null;
            return CheckedLeg(bot, goal, path, incoming, false);
        }

        // On a short uphill exit, allow the engine's stair steps only on a
        // continuous ascent to the target elevation. Never shortcut a drop.
        private static ZoneFollower TryClimb(PlayerBot bot, Point3D goal, int range, Point3D? incoming)
        {
            int d = Cheb(bot.Location, goal);
            if (goal.Z - bot.Z is < 6 or > 16 || d is < 8 or > 32 ||
                !ZoneNav.CoversBoth(bot.Map, bot.Location, goal) ||
                ZoneRegistry.MeshZoneAt(bot.Location)?.IsWalk != true) return null;
            var search = new MeshDetour(bot.Location, goal, range, false, outdoor: true, previous: incoming, climb: true);
            if (!search.Advance(bot, null, out var path) || path == null ||
                path.Count == 0 || path.Count > d + 3) return null;
            return CheckedLeg(bot, goal, path, incoming, true);
        }

        private static ZoneFollower CheckedLeg(PlayerBot bot, Point3D goal, Stack<Point3D> path,
            Point3D? incoming, bool climb)
        {
            var previous = bot.Location;
            var prior = incoming;
            foreach (var step in path)
            {
                // A longer shortcut is optional. Prefer a nearer target if
                // the proposed crossing itself needs a hard turn.
                if (prior is Point3D p && Cheb(p, previous) == 1 &&
                    MeshDetour.Sharp(p, previous, step.X, step.Y)) return null;
                if (climb ? step.Z < previous.Z || step.Z > goal.Z || step.Z - previous.Z > 7
                          : Math.Abs(previous.Z - step.Z) > 3) return null;
                if (ZoneRegistry.MeshZoneAt(step)?.IsWalk != true ||
                    Walkable.ClosedDoorAt(bot.Map, step.X, step.Y, step.Z) || HasTrigger(bot.Map, step)) return null;
                prior = previous;
                previous = step;
            }
            if (Math.Abs(previous.Z - goal.Z) > (climb ? 0 : 5)) return null;
            return new ZoneFollower(bot, goal) { _detour = path, _planApproach = false, _previousStep = incoming };
        }
        internal bool SearchingCorridor => _corridor && _search != null;
        public bool Detouring => _search != null || _detour != null;
        public int DetourSteps { get; private set; }
        // A traveler's watchdog fires before the mesh stall timer. Give it
        // the same tile search instead of restarting the same zone route.
        public bool TryDetour(int range) =>
            OnMesh && !Failed && (Detouring || BeginDetour(range));

        // ForceRepath on an engine fallback leaves it in engine mode. A
        // long outdoor shortcut may then be outside that walker's range.
        // Retry the same goal on the mesh from the bot's current position.
        internal bool RetrySurfaceLeg(int range)
        {
            if (Strict || _bot.X >= 5120 || _goal.X >= 5120 ||
                !ZoneNav.CoversBoth(_map, _bot.Location, _goal)) return false;
            _fallback = null;
            ForceRepath();
            _replans = 0;
            _outdoorApproach = true;
            _planApproach = false;
            return BeginDetour(range);
        }
        public ZoneNav.Route Route => _route;
        public int TargetIndex => _idx;
        public ZoneLink CurrentLink =>
            _route != null && _idx < _route.Links.Count ? _route.Links[_idx] : null;

        public Point3D GetGoalLocation()
        {
            if (_detour?.Count > 0) return _detour.Peek();
            if (_search != null) return _goal;
            if (_fallback != null)
            {
                return _fallback.GetGoalLocation();
            }
            if (_route != null && _idx < _route.Targets.Count)
            {
                return _route.Targets[_idx];
            }
            return _goal;
        }

        public void ForceRepath()
        {
            _search = null;
            _detour = null;
            _detourAttempts = 0;
            _lastSearchDistance = int.MaxValue;
            _blockedSteps = null;
            _local = null;
            _nextLocalPlan = DateTime.MinValue;
            if (_fallback != null)
            {
                _fallback.ForceRepath();
                return;
            }
            _route = null;
        }

        private static int Cheb(Point3D a, Point3D b) =>
            Math.Max(Math.Abs(a.X - b.X), Math.Abs(a.Y - b.Y));

        private bool Plan()
        {
            _route = ZoneNav.FindRoute(_map, _bot.Location, _goal);
            _idx = 0;
            _local = null;
            _bestDist = int.MaxValue;
            _lastProgress = Core.Now;
            return _route != null;
        }

        private void UseFallback(string why)
        {
            if (Strict)
            {
                Failed = true;
                FailReason = why;
                _route = null;
                return;
            }
            FallbackReason = why;
            ZoneNavStats.Fallback(why);
            _fallback = new EnginePathFollower(_bot, _goal);
            _route = null;
        }

        public bool Follow(bool run, int range)
        {
            if (PathFollower.Check(_bot.Location, _goal, range))
            {
                if (!_counted)
                {
                    _counted = true;
                    ZoneNavStats.Arrived(_fallback == null);
                }
                return true;
            }
            if (Failed)
            {
                return false;
            }
            if (_fallback != null)
            {
                return _fallback.Follow(run, range);
            }
            if (_search != null || _detour != null)
            {
                return FollowDetour(run, range);
            }
            // Plan the final approach before a distant traveler walks under
            // a raised floor or drops into a pocket behind the building.
            // Start a full terrain cell out. A raised walkway can fork well
            // before the bank's walls and leave no way down on the far side.
            if (_planApproach && (_corridor || Cheb(_bot.Location, _goal) <= 96))
            {
                _planApproach = false;
                if (BeginDetour(range)) return FollowDetour(run, range);
            }
            if (_route == null)
            {
                if (!Plan())
                {
                    if (ZoneNav.Verbose)
                    {
                        Console.WriteLine($"[zones] {_bot.Name}: no zone route ({_bot.X},{_bot.Y}) -> ({_goal.X},{_goal.Y})");
                    }
                    if (BeginDetour(range)) return FollowDetour(run, range);
                    UseFallback("no zone route");
                    return !Failed && _fallback.Follow(run, range);
                }
                if (!Strict && IsDetour())
                {
                    UseFallback("zone route is a detour");
                    return _fallback.Follow(run, range);
                }
            }

            // Crossed the current link? Then aim at the next one.
            while (_idx < _route.Targets.Count - 1)
            {
                var t = _route.Targets[_idx];
                var nextZone = _route.Zones[_idx + 1];
                var curZone = _route.Zones[_idx];
                int d = Cheb(_bot.Location, t);
                bool crossed = (d <= 1 && (!nextZone.IsTerrain || nextZone.ContainsGrown(_bot.X, _bot.Y))) ||
                               (nextZone.Contains(_bot.X, _bot.Y) &&
                                (!curZone.Contains(_bot.X, _bot.Y) || d <= 3));
                if (!crossed)
                {
                    break;
                }
                _idx++;
                _local = null;
                _bestDist = int.MaxValue;
                _lastProgress = Core.Now;
            }

            var target = _route.Targets[_idx];
            var before = _bot.Location;
            StepToward(target, run, range);
            // A greedy sidestep can lead straight back to the same post.
            // Switch to a verified route on the first reversal.
            if (before != _bot.Location)
            {
                bool reversed = _previousStep == _bot.Location;
                _previousStep = before;
                if (reversed && !PathFollower.Check(_bot.Location, _goal, range))
                    BeginDetour(range);
            }

            int dist = Cheb(_bot.Location, target);
            if (dist < _bestDist)
            {
                _bestDist = dist;
                _lastProgress = Core.Now;
            }
            else if (Core.Now - _lastProgress > StallAfter)
            {
                Stall(range);
                if (Failed)
                {
                    return false;
                }
            }

            return PathFollower.Check(_bot.Location, _goal, range);
        }

        // A route that goes far out of its way when the engine walker can
        // walk the leg directly. Zones that touch at only one spot send the
        // bot round by it: the road 54 / road 55 crossing is 16 tiles south
        // of WP 517 while WP 518 is 21 tiles north, and the bots stalled at
        // the crossing (213 STUCK lines in 25 minutes, the 10/6 audit's
        // worst road spot). The zones are drawn by hand; this only declines
        // the route, it doesn't touch them.
        private bool IsDetour()
        {
            int direct = Cheb(_bot.Location, _goal);
            if (direct > WaypointGraph.MaxLegDistance)
            {
                return false;
            }
            int len = 0;
            var at = _bot.Location;
            foreach (var t in _route.Targets)
            {
                len += Cheb(at, t);
                at = t;
            }
            return len > direct * 3 / 2 + 10 && new MovementPath(_bot, _goal).Success;
        }

        private bool BeginDetour(int range)
        {
            int distance = Cheb(_bot.Location, _goal);
            if (distance <= _lastSearchDistance - LocalHalfBox)
            {
                _detourAttempts = 0;
                _replans = 0;
            }
            if (_detourAttempts >= 5 || (!_corridor && !ZoneNav.CoversBoth(_map, _bot.Location, _goal)))
                return false;
            _detourAttempts++;
            _lastSearchDistance = Math.Min(distance, _lastSearchDistance);
            // Without a zone route we need proof of a complete crossing.
            // A partial path toward an island would strand us at the shore.
            _search = new MeshDetour(_bot.Location, _goal, range, allowPrefix: _route != null,
                outdoor: _outdoorApproach, previous: _outdoorApproach ? _previousStep : null, corridor: _corridor);
            _local = null;
            return true;
        }

        private Point3D? _onward;
        internal void PreviewExit(Point3D goal) => _onward = goal;
        private bool _tightExit, _triedPass;

        // A preview can leave diagonally, but the actual next leg may head
        // due north/south or east/west. Finish diagonally when swapping the
        // last two moves accommodates both exits without adding any steps.
        private void AlignExit(int range)
        {
            if (_onward is not Point3D goal || _detour.Count < 3 || _blockedSteps != null) return;
            var path = _detour.ToArray();
            var end = path[^1];
            var mid = path[^2];
            var from = path[^3];
            if (!PathFollower.Check(end, _goal, range) || mid.X == from.X || mid.Y == from.Y ||
                (end.X != mid.X && end.Y != mid.Y) || end.Z != mid.Z || mid.Z != from.Z) return;
            int dx = goal.X - end.X, dy = goal.Y - end.Y;
            if (end.X == mid.X ? Math.Abs(dx) <= Math.Abs(dy) : Math.Abs(dy) <= Math.Abs(dx)) return;
            _tightExit = true;
            var swap = new Point3D(from.X + end.X - mid.X, from.Y + end.Y - mid.Y, from.Z);
            var prev = path.Length > 3 ? path[^4] : _bot.Location;
            if (MeshDetour.Sharp(swap, end, goal.X, goal.Y) ||
                MeshDetour.Sharp(from, swap, end.X, end.Y) ||
                MeshDetour.Sharp(prev, from, swap.X, swap.Y) ||
                PathFollower.Check(swap, _goal, range) || Array.IndexOf(path, swap) >= 0 ||
                ZoneRegistry.MeshZoneAt(swap)?.IsWalk != true || HasTrigger(_map, swap) ||
                Walkable.ClosedDoorAt(_map, swap.X, swap.Y, swap.Z)) return;
            bool Clear(Point3D a, Point3D b) =>
                CalcMoves.CheckMovement(_bot, _map, a, Utility.GetDirection(a.X, a.Y, b.X, b.Y), out int z) && z == b.Z;
            if (!Clear(from, swap) || !Clear(swap, end)) return;
            _tightExit = false;
            path[^2] = swap;
            _detour.Clear();
            for (int j = path.Length - 1; j >= 0; j--) _detour.Push(path[j]);
        }

        // The last few tiles toward an ordinary point can lead straight
        // into a wall or past a turnoff. Only cut across if a complete
        // outdoor path to the following point is available from here.
        internal ZoneFollower TryCutCorner(Point3D? incoming, int range)
        {
            if (_onward is not Point3D goal || _detour == null || _detour.Count < 1 ||
                _blockedSteps != null || Cheb(_goal, goal) > WaypointGraph.MaxLegDistance ||
                incoming is not Point3D prev || Cheb(prev, _bot.Location) != 1) return null;
            // A leg can run right past the following point, particularly
            // along a quay. Check once before we overshoot the turnoff.
            int d = Cheb(_bot.Location, goal);
            bool passing = !_triedPass && d >= 8 && d <= 12 && d + 3 <= _detour.Count;
            if (passing) _triedPass = true;
            else if (!_tightExit || _detour.Count > 5 || Cheb(_bot.Location, _goal) > range + 5) return null;
            return TryOutdoorLeg(_bot, goal, range, prev) ??
                (_tightExit && _detour.Count <= 5 ? TryClimb(_bot, goal, range, prev) : null);
        }

        // Try a short replacement around a kink. Remember heading as well as
        // position: two ways into the same tile can have very different exits.
        // Keep the original route whenever the little search runs out of room.
        private void RoundCorner(int range, bool retry = true)
        {
            if (_detour.Count < 2 || _blockedSteps != null || _detourAttempts > 1) return;
            var path = new List<Point3D>(_detour.Count + 5) { _bot.Location };
            path.AddRange(_detour);
            int end = path.Count - 1;
            // The actual next leg can choose a different shortcut than the
            // preview. Include the step into its starting tile in the check.
            bool atStart = _previousStep is Point3D incoming && Cheb(incoming, path[0]) == 1 &&
                MeshDetour.Sharp(incoming, path[0], path[1].X, path[1].Y);
            int bend = atStart ? 0 : 1;
            while (!atStart && bend < end && !MeshDetour.Sharp(path[bend-1], path[bend], path[bend+1].X, path[bend+1].Y))
                bend++;
            bool junction = bend == end;
            if (junction)
            {
                if (_onward is not Point3D goal || !PathFollower.Check(path[end], _goal, range) ||
                    Cheb(path[end], goal) > 40 || Cheb(path[end], goal) <= range) return;
                var exit = new MeshDetour(path[end], goal, range, false, outdoor: true,
                    previous: path[end-1]).Preview(_bot);
                if (exit == null || !exit.TryPeek(out var next) ||
                    !MeshDetour.Sharp(path[end-1], path[end], next.X, next.Y)) return;
                _tightExit = true;
                while (path.Count <= end + 3 && exit.TryPop(out var step)) path.Add(step);
            }
            int first = Math.Max(0, bend - 4), last = Math.Min(path.Count - 1, bend + 3);
            // Keep stairs and drops exactly as planned. Round just the flat
            // landing when a bend sits immediately after an elevation change.
            for (int i = first + 1; i <= bend; i++)
                if (Math.Abs(path[i].Z - path[i - 1].Z) > 3) first = i;
            for (int i = last; i > bend; i--)
                if (Math.Abs(path[i].Z - path[i - 1].Z) > 3) last = i - 1;
            if ((!atStart && first == bend) || last == bend) return;
            var join = path[last];
            var trail = new List<Point3D>(8) { path[first] };
            int budget = 96;
            bool Connect(Point3D? prev, Point3D here, int left, bool visited)
            {
                if (here == join)
                    return (!junction || visited) && (last + 1 == path.Count ||
                        prev is Point3D prior && !MeshDetour.Sharp(prior, here, path[last+1].X, path[last+1].Y));
                if (left == 0 || --budget < 0) return false;
                var heading = Utility.GetDirection(here.X, here.Y, join.X, join.Y);
                for (int i = 0; i < 8 && budget >= 0; i++)
                {
                    var dir = Rot(heading, (i & 1) == 0 ? i / 2 : -(i + 1) / 2);
                    int x = here.X, y = here.Y;
                    CalcMoves.Offset(dir, ref x, ref y);
                    if (Math.Max(Math.Abs(join.X-x), Math.Abs(join.Y-y)) >= left ||
                        prev is Point3D p && MeshDetour.Sharp(p, here, x, y) ||
                        !CalcMoves.CheckMovement(_bot, _map, here, dir, out int z)) continue;
                    var tile = new Point3D(x, y, z);
                    if (Math.Abs(here.Z-z) > 3 || trail.Contains(tile) ||
                        _previousStep == tile || path.IndexOf(tile, last + 1) >= 0 ||
                        path.IndexOf(tile, 0, first) >= 0 ||
                        ZoneRegistry.MeshZoneAt(tile)?.IsWalk != true ||
                        Walkable.ClosedDoorAt(_map, x, y, z) || HasTrigger(_map, tile)) continue;
                    trail.Add(tile);
                    if (Connect(here, tile, left-1, visited || PathFollower.Check(tile, _goal, range))) return true;
                    trail.RemoveAt(trail.Count-1);
                }
                return false;
            }
            if (join == path[first]) return;
            var approach = first > 0 ? path[first-1] : _previousStep;
            // Try the original step count first. Spend at most two extra
            // steps on a bend, sharing the same search budget across retries.
            int span = last - first;
            if (!Connect(approach, path[first], span, false) &&
                (junction || (!Connect(approach, path[first], span + 1, false) &&
                !Connect(approach, path[first], span + 2, false)))) return;
            path.RemoveRange(first, last-first+1);
            path.InsertRange(first, trail);
            // Only consume the current leg. Replan the actual next one normally.
            if (junction)
            {
                int arrival = path.FindIndex(first+1, p => PathFollower.Check(p, _goal, range));
                if (arrival < 0 || arrival > end || Math.Abs(path[arrival].Z-_goal.Z) > 5) return;
                path.RemoveRange(arrival+1, path.Count-arrival-1);
                _tightExit = false;
            }
            _detour.Clear();
            for (int j = path.Count-1; j > 0; j--) _detour.Push(path[j]);
            // Correcting the entry can expose another bend farther down
            // the same leg. Allow one more bounded pass before departure.
            if (retry && !junction) RoundCorner(range, false);
        }

        private bool FollowDetour(bool run, int range)
        {
            if (_search != null)
            {
                if (!_search.Advance(_bot, _blockedSteps, out _detour)) return false;
                _search = null;
                if (_detour == null)
                {
                    if (_route != null && ++_replans <= 2 && Plan()) return false;
                    UseFallback("no connected tile path within search budget");
                    return false;
                }
            }

            if (DetourSteps == 0 && (_outdoorApproach || _onward.HasValue))
            {
                RoundCorner(range);
                // Rounding can change which tile first enters arrival range.
                AlignExit(range);
            }
            if (_detour.TryPeek(out var next) && Cheb(next, _bot.Location) == 1 &&
                (_corridor || ZoneRegistry.MeshZoneAt(next) != null))
            {
                var dir = _bot.GetDirectionTo(next);
                var before = _bot.Location;
                _bot.SetDirection(dir);
                _bot.Move(run ? dir | Direction.Running : dir);
                if (_bot.Location == next)
                {
                    _detour.Pop();
                    DetourSteps++;
                    bool arrived = PathFollower.Check(next, _goal, range);
                    if (!arrived && _detour.Count == 0)
                    {
                        _detour = null;
                        if (!BeginDetour(range)) _route = null;
                    }
                    return arrived;
                }
                if (_bot.Location == before)
                    (_blockedSteps ??= new()).Add((before, next));
            }

            // A door, moving blocker or changed elevation invalidated the
            // next step. Never advance the cursor without actually moving.
            _detour = null;
            if (!BeginDetour(range) && !Plan()) UseFallback("detour blocked");
            return false;
        }

        private void Stall(int range)
        {
            var link = CurrentLink;
            if (link != null)
            {
                ZoneNav.ReportLinkFailure(link, _bot, "no progress");
            }
            else
            {
                StuckTelemetry.Record(_bot, "zone_stall", $"final approach in '{_route?.Zones[_idx]?.Name}'");
            }
            if ((_detourAttempts == 0 || Cheb(_bot.Location, _goal) <= _lastSearchDistance - 16)
                && BeginDetour(range)) return;
            _replans++;
            if (_replans <= 2 && Plan())
            {
                return;
            }
            UseFallback("stalled on the mesh");
        }

        // ---- stepping ----

        private bool TryMove(Direction d, bool run)
        {
            d = run ? d | Direction.Running : d & Direction.Mask;
            int x = _bot.X, y = _bot.Y;
            CalcMoves.Offset(d & Direction.Mask, ref x, ref y);
            if (!Allowed(x, y) || MeshDetour.UnwantedPad(_map, new Point3D(x, y, _bot.Z), _goal))
            {
                return false;
            }
            // A link beside the water can point down a one-way drop.
            // Leave those steps to a search that verifies a way out first.
            if (CalcMoves.CheckMovement(_bot, _map, _bot.Location, d & Direction.Mask, out int z) &&
                z < _bot.Z - 6 && (!CalcMoves.CheckMovement(_bot, _map, new Point3D(x, y, z), Rot(d, 4), out int backZ)
                    || backZ != _bot.Z))
                return false;
            _bot.SetDirection(d);
            return _bot.Move(d);
        }

        private static Direction Rot(Direction d, int k) =>
            (Direction)((((int)d & 7) + k + 8) % 8);

        // Stay on the mesh: the current zone, the next one, or the goal's.
        private bool Allowed(int x, int y)
        {
            if (_route == null)
            {
                return true;
            }
            if (_route.Zones[_idx].ContainsGrown(x, y))
            {
                return true;
            }
            if (_idx + 1 < _route.Zones.Count && _route.Zones[_idx + 1].ContainsGrown(x, y))
            {
                return true;
            }
            if (_route.GoalZone.ContainsGrown(x, y))
                return true;

            // A tree on a survey boundary can require stepping back into
            // the field just left. Only allow that detour near the crossing.
            if (_idx > 0 && _route.Zones[_idx].IsTerrain && _route.Zones[_idx-1].IsTerrain)
            {
                var crossing = _route.Targets[_idx-1];
                return Math.Abs(x-crossing.X) <= 12 && Math.Abs(y-crossing.Y) <= 12 &&
                       _route.Zones[_idx-1].Contains(x, y);
            }
            return false;
        }

        private void StepToward(Point3D target, bool run, int range)
        {
            // A detour in progress: keep following it.
            if (_local != null)
            {
                while (_localIdx < _local.Count &&
                       _local[_localIdx].X == _bot.X && _local[_localIdx].Y == _bot.Y)
                {
                    _localIdx++;
                }
                if (_localIdx >= _local.Count)
                {
                    _local = null;
                }
                else
                {
                    var n = _local[_localIdx];
                    if (TryMove(_bot.GetDirectionTo(n), run))
                    {
                        return;
                    }
                    _local = null;   // something new in the way; fall through
                }
            }

            var d0 = _bot.GetDirectionTo(target) & Direction.Mask;
            // Look around the obstacle before taking a step straight back
            // onto the tile just left. Keep the short walk continuous.
            if (_previousStep is Point3D prev && _bot.GetDirectionTo(prev) == d0 &&
                Cheb(_bot.Location, prev) == 1 && BeginDetour(range))
            {
                FollowDetour(run, range);
                return;
            }
            if (TryMove(d0, run))
            {
                return;
            }
            if (Cheb(_bot.Location, _goal) <= 38 && _detourAttempts == 0 && BeginDetour(range))
            {
                FollowDetour(run, range);
                return;
            }
            if (TryMove(Rot(d0, 1), run) || TryMove(Rot(d0, -1), run))
            {
                return;
            }

            if (Core.Now < _nextLocalPlan)
            {
                return;
            }
            _nextLocalPlan = Core.Now + LocalPlanEvery;
            _local = LocalPath(target);
            _localIdx = 0;
            if (_local != null && _local.Count > 0)
            {
                if (TryMove(_bot.GetDirectionTo(_local[0]), run))
                {
                    _localIdx = 1;
                    return;
                }
                _local = null;
            }
            // Nothing worked this step. The stall clock is running.
        }

        // ---- local A* over the zone's own tiles ----

        private List<Point3D> LocalPath(Point3D target)
        {
            int minX = _bot.X - LocalHalfBox, maxX = _bot.X + LocalHalfBox;
            int minY = _bot.Y - LocalHalfBox, maxY = _bot.Y + LocalHalfBox;

            var start = _bot.Location;
            var open = new PriorityQueue<(int x, int y, int z), double>();
            var g = new Dictionary<(int, int), double>();
            var came = new Dictionary<(int, int), (int, int, int)>();
            g[(start.X, start.Y)] = 0;
            open.Enqueue((start.X, start.Y, start.Z), Cheb(start, target));

            (int, int, int)? found = null;
            // A forest crossing can lie beyond the local search box.
            // Walk a detour toward it, then resume normal steering.
            int initial = Cheb(start, target);
            int bestRemaining = initial;
            (int, int, int)? partial = null;
            int expansions = 0;
            var closed = new HashSet<(int, int)>();
            // A link midpoint can itself be the blocked tile (a door, a
            // post on the border); next to it is close enough.
            int tol = Cheb(start, target) > 2 ? 1 : 0;

            while (open.Count > 0)
            {
                open.TryDequeue(out var cur, out _);
                var ck = (cur.x, cur.y);
                if (!closed.Add(ck))
                {
                    continue;
                }
                int remaining = Math.Max(Math.Abs(cur.x - target.X), Math.Abs(cur.y - target.Y));
                if (remaining <= tol)
                {
                    found = cur;
                    break;
                }
                if (initial > LocalHalfBox && remaining < bestRemaining)
                {
                    partial = cur;
                    bestRemaining = remaining;
                    if (remaining <= initial - 24)
                        break;
                }
                if (++expansions > LocalMaxExpansions)
                {
                    break;
                }

                double gc = g[ck];
                for (int di = 0; di < 8; di++)
                {
                    var d = (Direction)di;
                    int nx = cur.x, ny = cur.y;
                    CalcMoves.Offset(d, ref nx, ref ny);
                    if (nx < minX || nx > maxX || ny < minY || ny > maxY)
                    {
                        continue;
                    }
                    var nk = (nx, ny);
                    if (closed.Contains(nk) || !Allowed(nx, ny))
                    {
                        continue;
                    }
                    var loc = new Point3D(cur.x, cur.y, cur.z);
                    int nz;
                    bool ok;
                    try
                    {
                        ok = CalcMoves.CheckMovement(_bot, _map, loc, d, out nz);
                    }
                    catch
                    {
                        ok = false;
                        nz = cur.z;
                    }
                    if (!ok)
                    {
                        // A closed door is not a wall: PlayerBot.Move opens it.
                        if (Walkable.ClosedDoorAt(_map, nx, ny, cur.z))
                        {
                            nz = cur.z;
                        }
                        else
                        {
                            continue;
                        }
                    }
                    bool diag = di % 2 == 1;
                    double ng = gc + (diag ? 1.41 : 1.0);
                    if (g.TryGetValue(nk, out var old) && old <= ng)
                    {
                        continue;
                    }
                    g[nk] = ng;
                    came[nk] = (cur.x, cur.y, cur.z);
                    open.Enqueue((nx, ny, nz), ng + Math.Max(Math.Abs(nx - target.X), Math.Abs(ny - target.Y)));
                }
            }

            found ??= partial;
            if (found == null)
            {
                return null;
            }

            var path = new List<Point3D>();
            var (fx, fy, fz) = found.Value;
            var key = (fx, fy);
            path.Add(new Point3D(fx, fy, fz));
            while (came.TryGetValue(key, out var prev))
            {
                if (prev.Item1 == start.X && prev.Item2 == start.Y)
                {
                    break;
                }
                path.Add(new Point3D(prev.Item1, prev.Item2, prev.Item3));
                key = (prev.Item1, prev.Item2);
            }
            path.Reverse();
            return path;
        }
    }
}
