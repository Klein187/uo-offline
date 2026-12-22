using Server.Items;

namespace Server.CustomBots
{
    public static class DungeonPadFix
    {
        // Run against the actual items at startup and again after TelGen.
        public static void Initialize() => Apply();

        public static void Apply()
        {
            for (int y = 168; y <= 170; y++) FixEastStair(y);
            for (int y = 1288; y <= 1290; y++) FixKhaldunExit(y);
            FixRune(5451, 5435);
            FixRune(5453, 5436);

            var absent = new Point3D(6987, 805, 24);
            DisableVoidLink(new Point3D(6026, 196, 22), absent);
            DisableVoidLink(new Point3D(6026, 197, 25), absent);
            DisableVoidLink(new Point3D(5304, 676, -20), new Point3D(7109, 1097, 18));

            // TelGen's other Hythloth pair puts the trigger under a stair.
            var map = Map.Felucca;
            var buried = new Point3D(6040, 194, 12);
            var stair = new Point3D(6040, 194, 16);
            var landing = new Point3D(6059, 90, 24);
            var down = SinglePad(buried);
            var up = SinglePad(landing);
            if (down == null || up == null || down.Location != buried || up.Location != landing ||
                down.PointDest != landing || up.PointDest != buried)
            {
                return;
            }

            down.MoveToWorld(stair, map);
            up.PointDest = stair;
            System.Console.WriteLine("[DungeonPads] Corrected the Hythloth stair and return landing.");
        }

        private static bool Floor(Point3D p) =>
            Map.Felucca.CanFit(p.X, p.Y, p.Z, 16, checkMobiles: false);

        private static bool Clear(Point3D p)
        {
            foreach (var item in Map.Felucca.GetItemsInRange<Teleporter>(p, 0))
            {
                return false;
            }
            return true;
        }

        private static bool Matches(Teleporter pad, Point3D source, Point3D target) =>
            pad != null && pad.Location == source && pad.PointDest == target;

        // The east row is inside patch blockers. Preserve the west stair at
        // X 5919. Use the first full-width tread reachable from the east.
        private static void FixEastStair(int y)
        {
            var buried = new Point3D(5920, y, 16);
            var step = new Point3D(5922, y, 6);
            var landing = new Point3D(5923, y, 1);
            var lower = new Point3D(6083, y - 24, -20);
            var up = SinglePad(lower);
            if (!Matches(up, lower, new Point3D(5920, y, 22)) ||
                Floor(buried) || !Floor(step) || !Floor(landing) || !Clear(landing))
            {
                return;
            }

            // TelGen can restore the old return landing after the outbound
            // item has already been moved. Never stack or replace pads.
            if (!Matches(SinglePad(step), step, lower))
            {
                var down = SinglePad(buried);
                if (!Matches(down, buried, lower) || !Clear(step)) return;
                down.MoveToWorld(step, Map.Felucca);
            }
            up.PointDest = landing;
        }

        private static void FixKhaldunExit(int y)
        {
            var wall = new Point3D(5400, y, 0);
            var step = new Point3D(5399, y, 0);
            var exit = SinglePad(wall);
            if (Matches(exit, wall, new Point3D(5879, y == 1290 ? 3818 : 3817, 0)) &&
                !Floor(wall) && Floor(step) && Clear(step))
            {
                exit.MoveToWorld(step, Map.Felucca);
            }
        }

        // The two glowing runes and their triggers float above a flat
        // corridor. Move only the stock decoration and trigger together.
        private static void FixRune(int x, int targetX)
        {
            var high = new Point3D(x, 1360, 5);
            var pad = SinglePad(high);
            if (!Matches(pad, high, new Point3D(targetX, 1341, 0)) ||
                !Floor(new Point3D(x, 1361, 0))) return;

            Item rune = null;
            foreach (var item in Map.Felucca.GetItemsInRange<Item>(high, 0))
            {
                if (item.Location != high || item.ItemID != 0xE68) continue;
                if (rune != null || item.Movable || item.GetType() != typeof(Static)) return;
                rune = item;
            }
            if (rune == null) return;
            rune.Z = 0;
            if (!Floor(new Point3D(x, 1360, 0)))
            {
                rune.Z = high.Z;
                return;
            }
            pad.Z = 0;
        }

        // These expansion links have no destination floor on the classic
        // map. Leave custom targets, disabled pads and populated maps alone.
        private static void DisableVoidLink(Point3D source, Point3D target)
        {
            var pad = SinglePad(source);
            var map = Map.Felucca;
            if (pad == null || pad.Location != source || pad.PointDest != target ||
                map.Tiles.GetLandTile(target.X, target.Y).ID != 580)
            {
                return;
            }

            for (int x = target.X - 1; x <= target.X + 1; x++)
            for (int y = target.Y - 1; y <= target.Y + 1; y++)
            for (int z = target.Z - 16; z <= target.Z + 16; z++)
            {
                if (map.CanFit(x, y, z, 16, checkMobiles: false)) return;
            }
            pad.Active = false;
            System.Console.WriteLine($"[DungeonPads] Disabled unsupported link {source} to {target}.");
        }

        private static Teleporter SinglePad(Point3D point)
        {
            Teleporter result = null;
            foreach (var pad in Map.Felucca.GetItemsInRange<Teleporter>(point, 0))
            {
                if (result != null || pad.GetType() != typeof(Teleporter) ||
                    !pad.Active || pad.MapDest != Map.Felucca || pad.Delay != System.TimeSpan.Zero)
                {
                    return null;
                }
                result = pad;
            }
            return result;
        }
    }
}
