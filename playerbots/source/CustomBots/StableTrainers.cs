using System;
using Server.Engines.Spawners;
using Server.Mobiles;

namespace Server.CustomBots
{
    // Older offline saves lack trainers at some catalogued stables.
    // Only seed explicitly marked sites, and respect existing spawners
    // even while their trainer is waiting to respawn.
    public static class StableTrainers
    {
        public static void Initialize() => Timer.DelayCall(TimeSpan.FromSeconds(5), EnsureTrainers);

        public static void EnsureTrainers()
        {
            var map = Map.Felucca;
            foreach (var site in DestinationCatalog.All)
            {
                if (site.Type != DestinationType.Stables || !site.EnsureTrainer)
                    continue;

                var p = site.Location;
                if (HasTrainer(map, p) || !map.CanFit(p.X, p.Y, p.Z, 16, false, false, true))
                    continue;

                var spawner = new Spawner(1, TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10),
                    0, spawnedNames: new[] { nameof(AnimalTrainer) })
                {
                    Name = $"Stable trainer at {site.Name}"
                };
                spawner.MoveToWorld(p, map);
                spawner.HomeRange = 2;
                spawner.Respawn();
            }
        }

        private static bool HasTrainer(Map map, Point3D p)
        {
            foreach (var m in map.GetMobilesInRange(p, 12))
                if (m is AnimalTrainer && !m.Deleted && Math.Abs(m.Z - p.Z) < 16)
                    return true;

            foreach (var item in map.GetItemsInRange(p, 12))
            {
                if (item is not BaseSpawner spawner || spawner.Entries == null ||
                    Math.Abs(item.Z - p.Z) >= 16)
                    continue;

                foreach (var entry in spawner.Entries)
                    if (string.Equals(entry.SpawnedName, nameof(AnimalTrainer), StringComparison.OrdinalIgnoreCase))
                        return true;
            }
            return false;
        }
    }
}
