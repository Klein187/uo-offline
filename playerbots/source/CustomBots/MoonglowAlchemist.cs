using System;
using Server.Engines.Spawners;
using Server.Mobiles;

namespace Server.CustomBots
{
    // UOClassic puts the Moonglow guild's alchemist on the sales floor.
    // Older saves can have the same spawner's vendor stranded on the roof.
    public static class MoonglowAlchemist
    {
        private static readonly Point3D Shop = new(4448, 1090, 0);

        public static void Initialize() => Timer.DelayCall(TimeSpan.FromSeconds(5), CheckShop);

        private static void CheckShop()
        {
            var map = Map.Felucca;
            var shop = DestinationCatalog.GetByName("Moonglow Alchemist 3");
            if (shop?.Type != DestinationType.VendorAlchemist || shop.Location != Shop)
                return;

            foreach (var item in map.GetItemsInRange(Shop, 0))
            {
                if (item is not Spawner spawner || item.Location != Shop ||
                    spawner.Entries?.Count != 1 ||
                    !string.Equals(spawner.Entries[0].SpawnedName, nameof(Alchemist),
                        StringComparison.OrdinalIgnoreCase))
                    continue;

                // Keep the existing horizontal footprint and prevent roof respawns.
                var bounds = spawner.SpawnBounds;
                if (bounds.Start.Z <= Shop.Z && bounds.End.Z >= 20 &&
                    bounds.Width > 0 && bounds.Height > 0)
                    spawner.SpawnBounds = new Rectangle3D(bounds.Start.X, bounds.Start.Y,
                        Shop.Z, bounds.Width, bounds.Height, 1);

                foreach (var m in map.GetMobilesInRange(Shop, 3))
                {
                    if (m is not Alchemist vendor || !vendor.Alive || vendor.Deleted ||
                        vendor.Spawner != spawner || vendor.Z != 20)
                        continue;

                    var floor = new Point3D(vendor.X, vendor.Y, Shop.Z);
                    if (!map.CanSpawnMobile(floor.X, floor.Y, floor.Z))
                        floor = Shop;
                    if (!map.CanSpawnMobile(floor.X, floor.Y, floor.Z))
                        continue;

                    vendor.Home = Shop;
                    vendor.MoveToWorld(floor, map);
                    break;
                }
            }
        }
    }
}

