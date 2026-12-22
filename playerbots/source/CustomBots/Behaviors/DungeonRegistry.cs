// =========================================================================
// DungeonRegistry.cs — scoped queries over the dungeon points authored in
// destinations.json (Type = DungeonRoom / DungeonDescend / DungeonAscend,
// tagged with a Dungeon name + Level).
//
// A DungeonCrawler is "dumb and local": each cycle it asks this registry
// for ONE next point among its OWN dungeon's points on its CURRENT level,
// then roams/fights toward it. Depth is EMERGENT, not planned — the only
// lever is the weight on down-teleporters, which scales with skill so
// low-tier bots rarely descend and high-tier bots often do. No global
// pathing, no target-depth.
//
//   Normal mode  — pool = rooms + descend points; weighted, skill-aware.
//   Exit mode    — pool = THIS level's ascend points; nearest one.
//
// Everything is read from DestinationCatalog, so authoring a dungeon in
// the map editor (or by hand in destinations.json) is all it takes — no
// code change to add a dungeon or a level.
// =========================================================================

using System;
using System.Collections.Generic;
using Server;
using Server.Regions;

namespace Server.CustomBots
{
    public static class DungeonRegistry
    {
        // -------------------------------------------------------------------
        // Room records often use zero even in sunken or raised caves. Keep
        // the authored XY and arrival radius. A nearby surface on the
        // painted floor beats a pit below an unstandable room marker.
        internal static Point3D RoomSurface(Map map, Point3D p)
        {
            if (map != Map.Felucca || p.X < 5120 || p.Z != 0) return p;
            var floor = ZoneRegistry.DungeonZoneAt(p);
            if (Walkable.TryFindSeedZ(map, p.X, p.Y, p.Z, out int z))
            {
                var surface = new Point3D(p.X, p.Y, z);
                if (ZoneRegistry.DungeonZoneAt(surface) != null)
                    return surface;
            }
            // A marker just outside a hand-drawn outline may still have
            // a valid approach within its two-tile room radius. At an
            // outline edge require a known floor, never arbitrary ground.
            for (int radius = 1; radius <= 2; radius++)
            for (int dx = -radius; dx <= radius; dx++)
            for (int dy = -radius; dy <= radius; dy++)
            {
                if (Math.Max(Math.Abs(dx), Math.Abs(dy)) != radius) continue;
                var q = new Point3D(p.X + dx, p.Y + dy, p.Z);
                if (ZoneRegistry.DungeonZoneAt(q) is { } adjacent && (floor == null || adjacent == floor) &&
                    map.CanFit(q.X, q.Y, q.Z, Walkable.StandHeight, true, false) &&
                    !ZoneFollower.HasTrigger(map, q)) return q;
            }
            return floor == null && Walkable.TryFindSeedZ(map, p.X, p.Y, p.Z, out int fallback)
                ? new Point3D(p.X, p.Y, fallback) : p;
        }

        // Is this mobile physically inside a dungeon? Region-based, so it
        // covers EVERY dungeon (not just ones with authored crawl points).
        // Wrapped so a missing/odd region setup fails CLOSED (not a dungeon)
        // rather than converting surface bots.
        // -------------------------------------------------------------------
        public static bool IsInDungeon(Mobile m)
        {
            if (m == null || m.Deleted || m.Map == null || m.Map == Map.Internal)
            {
                return false;
            }

            try
            {
                if (m.Region?.IsPartOf<DungeonRegion>() == true)
                {
                    return true;
                }
            }
            catch
            {
                return false;
            }

            // A hand-drawn dungeon walk zone counts as a dungeon too, so a
            // cave with no region and no teleporter still makes crawlers.
            try
            {
                return ZoneRegistry.DungeonZoneAt(m.Location) != null;
            }
            catch
            {
                return false;
            }
        }

        // Per-skill-tier weight applied to DOWN-teleporters. Indexed by
        // BotSkillTier rank (Novice=0 .. Grandmaster=6). A Novice almost
        // never rolls a descend (stays shallow); a Grandmaster rolls one
        // readily (goes deep). Room points always weigh 1.0, so these are
        // relative to that — at GM a descend is twice as likely as any
        // given room; at Novice it's a tenth as likely. This is the whole
        // "population thins with depth" mechanic.
        private static readonly double[] DescendWeightByRank =
        {
            0.10, // Novice
            0.20, // Apprentice
            0.40, // Journeyman
            0.70, // Adept
            1.00, // Expert
            1.50, // Master
            2.00, // Grandmaster
        };

        private const double RoomWeight = 1.0;

        // A room the crawler already cleared this run keeps a sliver of
        // weight so a fully-swept floor still rolls SOMETHING, but fresh
        // rooms dominate — the crawl sweeps the floor instead of ping-
        // ponging between the two nearest rooms.
        private const double VisitedRoomWeight = 0.15;

        // A point (or the bot itself) counts as "on the graph" only when
        // its nearest waypoint is within one A* search box — beyond that
        // PathFollower can't walk the connecting leg anyway.
        private const int GraphAnchorMaxDist = WaypointGraph.MaxLegDistance;

        private static bool IsInteriorPoint(DestinationType t) =>
            t == DestinationType.DungeonRoom ||
            t == DestinationType.DungeonDescend ||
            t == DestinationType.DungeonAscend;

        private static bool SameDungeon(string a, string b) =>
            !string.IsNullOrEmpty(a) &&
            string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

        // -------------------------------------------------------------------
        // All interior points for a (dungeon, level).
        // -------------------------------------------------------------------
        public static List<BotDestination> PointsFor(string dungeon, int level)
        {
            var pts = new List<BotDestination>();
            foreach (var d in DestinationCatalog.All)
            {
                if (!SameDungeon(d.Dungeon, dungeon)) continue;
                if (d.Level != level) continue;
                if (!IsInteriorPoint(d.Type)) continue;
                pts.Add(d);
            }
            return pts;
        }

        // -------------------------------------------------------------------
        // All interior points on the SAME WALKABLE FLOOR as `from`: points
        // whose nearest waypoint sits in the same connected component of
        // the waypoint graph as the bot's nearest waypoint. Dungeon floors
        // are separate components (a teleporter is not a walk edge), so
        // this pools every point the bot can physically reach — regardless
        // of how the points' Dungeon/Level tags were authored, which in
        // practice are inconsistent ("Despise lvl1 ratmen" vs "Despise
        // lvl1"). Empty when the graph doesn't cover this area; callers
        // fall back to the tag-based pool.
        // -------------------------------------------------------------------
        public static List<BotDestination> ReachablePoints(Point3D from)
        {
            var pts = new List<BotDestination>();

            // On a drawn dungeon floor the waypoint anchor must be ground the
            // bot can reach on the mesh. Dungeons sit side by side in the map
            // strip: Hythloth's landing chamber has no waypoint of its own
            // and its nearest node is Shame level 5, through solid rock.
            bool onDrawnFloor = ZoneRegistry.DungeonZoneAt(from) != null;

            var graph = WaypointRegistry.Graph;
            if (graph != null && graph.NodeCount > 0)
            {
                var anchor = graph.FindNearestNode(from);
                if (anchor != null &&
                    ChebyshevDist(from, anchor.Location) <= GraphAnchorMaxDist &&
                    (!onDrawnFloor || ZoneRegistry.ZoneConnected(from, anchor.Location)))
                {
                    var component = graph.ReachableFrom(anchor.Name);

                    foreach (var d in DestinationCatalog.All)
                    {
                        if (!IsInteriorPoint(d.Type))
                        {
                            continue;
                        }

                        // Anchor the point by proximity, not its stored
                        // NearestWaypoint — those go stale after graph edits.
                        var node = graph.FindNearestNode(d.Location);
                        if (node == null ||
                            ChebyshevDist(d.Location, node.Location) > GraphAnchorMaxDist)
                        {
                            continue;
                        }
                        if (!component.Contains(node.Name))
                        {
                            continue;
                        }

                        pts.Add(d);
                    }
                }
            }

            // Hand-drawn dungeon floors: every point inside a zone the bot's
            // zone links to is reachable, waypoints or not. Entrances count
            // here so a walk-in cave can be walked out of.
            if (onDrawnFloor)
            {
                foreach (var d in DestinationCatalog.All)
                {
                    if (!IsInteriorPoint(d.Type) && d.Type != DestinationType.DungeonEntrance)
                    {
                        continue;
                    }
                    var marker = d.Type == DestinationType.DungeonRoom ? d.ArrivalPoint ?? d.Location : d.Location;
                    if (pts.Contains(d) || !ZoneRegistry.ZoneConnected(from, marker))
                    {
                        continue;
                    }
                    pts.Add(d);
                }
            }
            return pts;
        }

        // -------------------------------------------------------------------
        // Roll the crawler's next point. Returns null if the floor has no
        // suitable points (caller falls back to local wandering).
        //
        // The pool is the bot's walkable floor (ReachablePoints); the old
        // (dungeon, level) tag pool is only a fallback for floors with no
        // waypoint coverage. `visited` (optional) is the set of room names
        // already cleared this run — unvisited rooms are strongly
        // preferred so the crawl sweeps forward.
        //
        //   exitMode == false → rooms + descend (skill-weighted descent)
        //   exitMode == true  → this floor's nearest ascend point
        // -------------------------------------------------------------------
        public static BotDestination RollPoint(
            string dungeon, int level, BotSkillTier tier, bool exitMode, Point3D from,
            HashSet<string> visited = null)
        {
            // The reachable pool first. If it holds nothing to roll (a zone
            // outline the flood fill split wrongly, a floor whose only
            // reachable point is the exit), fall back to every point on the
            // floor, which is what the crawl did before zones existed. A
            // wrong guess costs a stuck cycle; standing still costs the run.
            var pool = ReachablePoints(from);
            // One polygon can cover several numbered patrol areas. Prefer
            // rooms on the crawler's current level when represented. Keep
            // unnumbered rooms, stair pads and walk-out exits available.
            if (!exitMode && level > 0 && pool.Exists(p =>
                p.Type == DestinationType.DungeonRoom && p.Level == level))
            {
                pool.RemoveAll(p => p.Type == DestinationType.DungeonRoom &&
                    p.Level > 0 && p.Level != level);
            }
            var pick = pool.Count > 0 ? RollFrom(pool, tier, exitMode, from, visited) : null;
            if (pick == null)
            {
                var all = PointsFor(dungeon, level);
                if (all.Count > 0 && (pool.Count == 0 || all.Count > pool.Count))
                {
                    pick = RollFrom(all, tier, exitMode, from, visited);
                }
            }
            return pick;
        }

        // This stock Hythloth branch lands outside the navigable T2A floors.
        // Keep the record for audits, but never send a crawler or ghost there.
        public static bool IsBlockedLanding(BotDestination point) =>
            point.Target == new Point3D(6987, 805, 24);

        // Three Lost Lands exits lack roads. Two Covetous exits share
        // a sealed valley. Use the other mouths of those caves instead.
        internal static bool IsRemoteExit(Point3D? target) =>
            target == new Point3D(6013, 3786, 25) ||
            target == new Point3D(5758, 2908, 15) ||
            target == new Point3D(5208, 2322, 32) ||
            target is { X: 2384, Y: >= 836 and <= 838, Z: 0 } ||
            target is { X: >= 2420 and <= 2422, Y: 883, Z: 0 };

        // Fire L2 has two overlapping elevations on a single floor.
        // RoomPassage chooses the correct side for each room. Rolling the
        // stair itself as a destination can target the far end through rock.
        private static bool IsLedgePassage(BotDestination point) =>
            point.Target is Point3D other &&
            ChebyshevDist(point.Location, other) <= 8 &&
            Math.Abs(point.Location.Z - other.Z) > 16;

        // The Keep roof overlaps the ground corridor. The roof stair
        // has no connected walk from the corridor underneath it.
        internal static bool BelowKeepRoof(Point3D from, Point3D pad) =>
            pad == new Point3D(5341, 1599, 40) && from.Z < 24;

        private static BotDestination RollFrom(
            List<BotDestination> pts, BotSkillTier tier, bool exitMode, Point3D from,
            HashSet<string> visited)
        {
            if (pts.Count == 0) return null;

            if (exitMode)
            {
                // On the isolated lower ledge, go up before seeking the
                // main exit on the other side of the passage.
                foreach (var p in pts)
                {
                    if (p.Type == DestinationType.DungeonDescend && IsLedgePassage(p) &&
                        p.Target.Value.Z > p.Location.Z && ChebyshevDist(from, p.Location) <= 10 &&
                        Math.Abs(from.Z - p.Location.Z) <= 8 &&
                        ZoneRegistry.DungeonZoneAt(from) is { } here &&
                        here == ZoneRegistry.DungeonZoneAt(p.Location)) return p;
                }
                // Seek THIS level's up-teleporter. Nearest one — the climb is
                // a local reflex, not a planned route.
                BotDestination best = null;
                int bestDist = int.MaxValue;
                foreach (var p in pts)
                {
                    if (p.Type != DestinationType.DungeonAscend || IsRemoteExit(p.Target)) continue;
                    int dist = ChebyshevDist(from, p.Location);
                    if (dist < bestDist)
                    {
                        bestDist = dist;
                        best = p;
                    }
                }
                if (best != null)
                {
                    return best;
                }

                // No ascend authored on this floor. Some dungeons' up-stairs
                // are mislabeled as Descend records (Covetous / Hythloth /
                // Deceit's scrambled level numbering) — trying ANY transition
                // pad beats wandering until the exit watchdog teleports the
                // bot out: take the nearest pad and let the landing decide
                // what it was. A pad that truly goes DOWN is caught by the
                // revolving-door breaker and the exit watchdog.
                foreach (var p in pts)
                {
                    if (p.Type != DestinationType.DungeonDescend || IsBlockedLanding(p) ||
                        IsRemoteExit(p.Target) || IsLedgePassage(p) || BelowKeepRoof(from, p.Location)) continue;
                    int dist = ChebyshevDist(from, p.Location);
                    if (dist < bestDist)
                    {
                        bestDist = dist;
                        best = p;
                    }
                }
                if (best != null)
                {
                    return best;
                }

                // A walk-in dungeon: the way out is the entrance itself,
                // reached through the drawn zones. Stepping outside the
                // dungeon zone ends the crawl.
                foreach (var p in pts)
                {
                    if (p.Type != DestinationType.DungeonEntrance) continue;
                    int dist = ChebyshevDist(from, p.Location);
                    if (dist < bestDist)
                    {
                        bestDist = dist;
                        best = p;
                    }
                }
                return best; // null when the floor has no way out at all
            }

            // Normal mode: rooms + descend points, weighted. Ascend points are
            // excluded — a crawler only climbs in exit mode.
            int rank = BotSkillTierHelper.Rank(tier);
            if (rank < 0) rank = 0;
            if (rank >= DescendWeightByRank.Length) rank = DescendWeightByRank.Length - 1;
            double descendWeight = DescendWeightByRank[rank];

            double total = 0;
            var weights = new double[pts.Count];
            for (int i = 0; i < pts.Count; i++)
            {
                double w = pts[i].Type switch
                {
                    DestinationType.DungeonRoom =>
                        visited != null && visited.Contains(pts[i].Name)
                            ? VisitedRoomWeight
                            : RoomWeight,
                    DestinationType.DungeonDescend => IsBlockedLanding(pts[i]) ||
                        IsRemoteExit(pts[i].Target) || IsLedgePassage(pts[i]) ||
                        BelowKeepRoof(from, pts[i].Location) ? 0.0 : descendWeight,
                    _                              => 0.0, // ascend excluded
                };
                weights[i] = w;
                total += w;
            }

            if (total <= 0) return null;

            double r = Utility.RandomDouble() * total;
            double acc = 0;
            for (int i = 0; i < pts.Count; i++)
            {
                acc += weights[i];
                if (r <= acc && weights[i] > 0) return pts[i];
            }
            // Numeric edge — return the last positive-weight point.
            for (int i = pts.Count - 1; i >= 0; i--)
            {
                if (weights[i] > 0) return pts[i];
            }
            return null;
        }

        // -------------------------------------------------------------------
        // Nearest interior point on the bot's OWN walkable floor. Dungeon
        // levels sit side by side in the map strip, so plain 2D proximity
        // (NearestPoint) can grab a point through a wall on a DIFFERENT
        // floor and mis-scope the crawler after a stair landing. This form
        // only considers points whose waypoint component matches the bot's —
        // callers fall back to NearestPoint when the floor has no points.
        // -------------------------------------------------------------------
        public static BotDestination NearestPointOnFloor(Point3D from, int maxDist)
        {
            var pts = ReachablePoints(from);
            BotDestination best = null;
            int bestDist = maxDist + 1;
            for (int i = 0; i < pts.Count; i++)
            {
                int dist = ChebyshevDist(from, pts[i].Location);
                if (dist < bestDist)
                {
                    bestDist = dist;
                    best = pts[i];
                }
            }
            return best;
        }

        // -------------------------------------------------------------------
        // Context recovery: which dungeon/level is a bot standing in? Used
        // when a crawler wakes with no context (server reload) — it adopts
        // the nearest interior point's tag/level. This is also the design's
        // "re-scope on arrival via the level's landing area" trick, done by
        // proximity instead of a painted polygon so it works with no zone
        // data. Returns the nearest interior point within maxDist, or null.
        // -------------------------------------------------------------------
        public static BotDestination NearestPoint(Point3D from, int maxDist)
        {
            BotDestination best = null;
            int bestDist = maxDist + 1;
            foreach (var d in DestinationCatalog.All)
            {
                if (string.IsNullOrEmpty(d.Dungeon)) continue;
                if (!IsInteriorPoint(d.Type)) continue;
                int dist = ChebyshevDist(from, d.Location);
                if (dist < bestDist)
                {
                    bestDist = dist;
                    best = d;
                }
            }
            return best;
        }

        private static int ChebyshevDist(Point3D a, Point3D b)
        {
            int dx = a.X - b.X; if (dx < 0) dx = -dx;
            int dy = a.Y - b.Y; if (dy < 0) dy = -dy;
            return dx > dy ? dx : dy;
        }
    }
}
