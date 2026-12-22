// =========================================================================
// BotVendorPurchase.cs — a bot buys something real from a real vendor.
//
// A bot has no client, so the buy gump is not an option. This does what
// the gump does on the server: read the vendor's live buy list, pick what
// the bot actually wants, take the gold out of its pack, take the stock
// off the vendor, put the item in the pack. A bot with no gold buys
// nothing. Prices are the vendor's own, town tax included.
//
// What a bot wants here:
//   - the supplies it is short of (arrows, bandages, reagents, recall
//     scrolls, ribs for a pet), from any vendor that stocks them
//   - at a weaponsmith or blacksmith, a better weapon for its best
//     fighting skill than the one it holds
//
// Shops with a drawn vendor Area use this instead of the old invisible
// restock in BotSupplies. Shops without one keep the old behaviour.
// =========================================================================

using System;
using System.Collections.Generic;
using System.Linq;
using Server;
using Server.Items;
using Server.Mobiles;

namespace Server.CustomBots
{
    public static class BotVendorPurchase
    {
        public static int PurchaseCount { get; private set; }

        private static readonly List<string> _recent = new();
        private const int RecentCap = 20;
        public static IReadOnlyList<string> Recent => _recent;

        private static void Remember(string line)
        {
            PurchaseCount++;
            _recent.Insert(0, $"{Core.Now:HH:mm:ss} {line}");
            if (_recent.Count > RecentCap)
            {
                _recent.RemoveAt(_recent.Count - 1);
            }
            Console.WriteLine($"[vendor] {line}");
        }

        // A destination whose shop floor has been drawn as a vendor Area.
        public static bool HasDrawnVendorArea(string destName)
        {
            if (string.IsNullOrEmpty(destName))
            {
                return false;
            }
            var area = ZoneRegistry.AreaForDestination(destName, Point3D.Zero);
            return area != null && area.IsVendorArea;
        }

        // Which NPC classes run a shop of this area type. Anything else
        // that is a BaseVendor standing inside the polygon is the fallback.
        internal static bool VendorFits(string areaType, BaseVendor v) => (areaType ?? "") switch
        {
            "VendorTavern"     => v is TavernKeeper,
            "VendorWeaponer"   => v is Weaponsmith,
            "VendorSmith"      => v is Blacksmith or Armorer or Weaponsmith or BlacksmithGuildmaster,
            "VendorMage"       => v is Mage or Scribe,
            "VendorTailor"     => v is Tailor or Weaver or Cobbler or Furtrader or Tanner,
            "VendorCarpenter"  => v is Carpenter,
            "VendorBowyer"     => v is Bowyer,
            "VendorAlchemist"  => v is Alchemist or Herbalist,
            // DestinationTools groups these specialist shops under provisions.
            "VendorProvisioner"=> v is Provisioner or Baker or Butcher or Cook or Farmer
                                      or Jeweler or Tinker or Mapmaker or Scribe,
            _                  => true,
        };

        private static Point3D? ServicePoint(PaintedZone area) =>
            string.IsNullOrEmpty(area.LinkedDest) ? null : DestinationCatalog.GetByName(area.LinkedDest)?.Counter;

        private static bool CanServe(BaseVendor vendor, Point3D tile) =>
            Math.Abs(vendor.X - tile.X) <= 3 && Math.Abs(vendor.Y - tile.Y) <= 3 &&
            Math.Abs(vendor.Z - tile.Z) < 16 && ZoneRegistry.MeshZoneAt(tile) != null &&
            Walkable.TryFindStandZ(vendor.Map, tile.X, tile.Y, tile.Z, out var z) && z == tile.Z &&
            vendor.Map.LineOfSight(new Point3D(tile.X, tile.Y, z + 14),
                                   new Point3D(vendor.X, vendor.Y, vendor.Z + 14));

        // The vendor that serves this area: a matching class inside or
        // just outside the polygon first, else any vendor inside it.
        public static BaseVendor FindVendor(PaintedZone area, Map map)
        {
            if (area == null || map == null)
            {
                return null;
            }
            if (ServicePoint(area) is Point3D counter)
            {
                foreach (var m in map.GetMobilesInRange(counter, 3))
                    if (m is BaseVendor clerk && !clerk.Deleted && clerk.Alive &&
                        VendorFits(area.Type, clerk) && CanServe(clerk, counter))
                        return clerk;
            }
            int half = Math.Max(area.MaxX - area.MinX, area.MaxY - area.MinY) / 2 + 4;
            var center = new Point3D(area.CenterX, area.CenterY, 0);
            BaseVendor best = null, any = null;
            int bestD = int.MaxValue, anyD = int.MaxValue;
            foreach (var m in map.GetMobilesInRange(center, half))
            {
                if (m is not BaseVendor v || v.Deleted || !v.Alive)
                {
                    continue;
                }
                bool inside = area.Contains(v.X, v.Y);
                bool near = inside || area.ContainsGrown(v.X, v.Y) ||
                            (v.X >= area.MinX - 3 && v.X <= area.MaxX + 3 &&
                             v.Y >= area.MinY - 3 && v.Y <= area.MaxY + 3);
                if (!near)
                {
                    continue;
                }
                int d = Math.Max(Math.Abs(v.X - area.CenterX), Math.Abs(v.Y - area.CenterY));
                // A roof and the sales floor can have identical XY. Prefer
                // merchants on the shop floor, including selling guildmasters.
                if (!area.ZCompatible(v.Z)) d += half * 2;
                if (VendorFits(area.Type, v) && d < bestD)
                {
                    bestD = d;
                    best = v;
                }
                if (inside && d < anyD)
                {
                    anyD = d;
                    any = v;
                }
            }
            return best ?? any;
        }

        // A shop may overlap a smaller walkway. The selected mesh zone
        // need not be the shop, but the tile must still be inside its outline.
        public static Point3D? CounterTile(PaintedZone area, BaseVendor vendor)
        {
            if (ServicePoint(area) is Point3D counter && CanServe(vendor, counter))
                return counter;
            var map = vendor.Map;
            var target = new Point3D(vendor.X, vendor.Y, vendor.Z + 14);
            Point3D? best = null;
            int score = int.MaxValue;
            for (int x = vendor.X - 3; x <= vendor.X + 3; x++)
            for (int y = vendor.Y - 3; y <= vendor.Y + 3; y++)
            {
                int distance = Math.Max(Math.Abs(x - vendor.X), Math.Abs(y - vendor.Y));
                if (distance == 0 || !area.Contains(x, y) ||
                    !Walkable.TryFindStandZ(map, x, y, vendor.Z, out int z) ||
                    ZoneRegistry.MeshZoneAt(x, y, z) == null ||
                    !map.LineOfSight(new Point3D(x, y, z + 14), target)) continue;
                int cost = distance * 10 + Math.Abs(z - vendor.Z);
                if (cost >= score) continue;
                best = new Point3D(x, y, z);
                score = cost;
            }
            return best;
        }

        // -----------------------------------------------------------------
        // The purchase. Returns what was bought, or null for nothing.
        // -----------------------------------------------------------------

        public static string TryBuy(PlayerBot bot, BaseVendor vendor, PaintedZone area)
        {
            var pack = bot?.Backpack;
            if (pack == null || bot.Deleted || vendor == null || vendor.Deleted)
            {
                return null;
            }

            if (RedTerritory.IsRed(bot) && (!RedTerritory.Contains(bot.Location) ||
                !RedTerritory.Contains(vendor.Location) || RedTerritory.IsUnderGuards(bot) ||
                RedTerritory.IsUnderGuards(vendor)))
            {
                return null;
            }

            IBuyItemInfo[] infos;
            try
            {
                vendor.UpdateBuyInfo();
                infos = vendor.GetBuyInfo();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[vendor] {vendor.Name} buy list failed: {ex.Message}");
                return null;
            }
            if (infos == null || infos.Length == 0)
            {
                return null;
            }

            int gold = pack.GetAmount(typeof(Gold));
            int spent = 0;
            var bought = new List<string>();

            // 1. Supplies the bot is short of, from this vendor's real shelf.
            foreach (var (type, target) in BotSupplies.ShoppingList(bot))
            {
                var bi = infos.FirstOrDefault(i => i is GenericBuyInfo g && g.Type == type && i.Amount > 0);
                if (bi == null)
                {
                    continue;
                }
                // A plain vendor pouch does not break paralysis.
                if (type == typeof(Pouch))
                {
                    continue;
                }
                int have = BotSupplies.Count(pack, type);
                int want = Math.Min(target - have, bi.Amount);
                int price = Math.Max(1, bi.Price);
                int canAfford = (gold - spent) / price;
                int qty = Math.Min(want, canAfford);
                if (qty <= 0)
                {
                    continue;
                }
                int received = 0;
                while (received < qty && bi.GetEntity() is Item item)
                {
                    int amount = item.Stackable ? qty - received : 1;
                    item.Amount = amount;
                    if (!bot.PlaceInBackpack(item))
                    {
                        item.Delete();
                        break;
                    }
                    received += amount;
                    bi.Amount -= amount;
                    spent += amount * price;
                    bought.Add($"{amount} {Noun(item, bi)}");
                }
            }

            // 2. A better weapon, at a smith's.
            if (area != null && area.Type is "VendorWeaponer" or "VendorSmith")
            {
                var line = TryBuyWeapon(bot, pack, infos, gold - spent, out int weaponCost);
                if (line != null)
                {
                    spent += weaponCost;
                    bought.Add(line);
                }
            }

            if (spent > 0)
            {
                pack.ConsumeTotal(typeof(Gold), spent);
            }
            if (area != null && Enum.TryParse<DestinationType>(area.Type, out var shop))
            {
                var listed = new HashSet<Type>();
                foreach (var info in infos)
                {
                    if (info is GenericBuyInfo entry && entry.Type != typeof(Pouch))
                    {
                        listed.Add(entry.Type);
                    }
                }
                int extra = BotSupplies.Buy(bot, shop, listed);
                if (extra > 0)
                {
                    spent += extra;
                    bought.Add("additional supplies");
                }
            }
            if (bought.Count == 0)
            {
                return null;
            }

            string what = string.Join(", ", bought);
            try
            {
                vendor.Say($"The total of thy purchase is {spent} gold. My thanks for the patronage.");
            }
            catch { }
            Remember($"{bot.Name} bought {what} from {vendor.Name} for {spent}gp" +
                     (area != null ? $" at {area.Name}" : ""));
            return what;
        }

        // Test trips only: buy the single cheapest thing on the shelf the
        // bot can afford, so a visit always ends in a real sale even when
        // the bot is short of nothing.
        public static string TryBuyCheapest(PlayerBot bot, BaseVendor vendor)
        {
            var pack = bot?.Backpack;
            if (pack == null || vendor == null || vendor.Deleted)
            {
                return null;
            }
            IBuyItemInfo[] infos;
            try
            {
                vendor.UpdateBuyInfo();
                infos = vendor.GetBuyInfo();
            }
            catch
            {
                return null;
            }
            int gold = pack.GetAmount(typeof(Gold));
            IBuyItemInfo pick = null;
            foreach (var bi in infos ?? Array.Empty<IBuyItemInfo>())
            {
                if (bi is GenericBuyInfo && bi.Amount > 0 && bi.Price <= gold &&
                    (pick == null || bi.Price < pick.Price))
                {
                    pick = bi;
                }
            }
            if (pick?.GetEntity() is not Item item)
            {
                return null;
            }
            int price = Math.Max(1, pick.Price);
            if (item.Stackable)
            {
                item.Amount = 1;
            }
            pack.DropItem(item);
            pick.Amount--;
            pack.ConsumeTotal(typeof(Gold), price);
            string what = $"1 {Noun(item, pick)}";
            try
            {
                vendor.Say($"The total of thy purchase is {price} gold. My thanks for the patronage.");
            }
            catch { }
            Remember($"{bot.Name} bought {what} from {vendor.Name} for {price}gp");
            return what;
        }

        private static string Noun(Item item, IBuyItemInfo bi)
        {
            string n = !string.IsNullOrEmpty(bi.Name) ? bi.Name
                     : !string.IsNullOrEmpty(item.Name) ? item.Name
                     : item.GetType().Name;
            // Shop lists name most stock by cliloc number ("1025044"). The
            // tile name is the same word without the client's text file.
            if (int.TryParse(n, out _))
            {
                var tile = TileData.ItemTable[item.ItemID & TileData.MaxItemValue].Name;
                n = !string.IsNullOrEmpty(tile) ? tile : item.GetType().Name;
            }
            return n.ToLowerInvariant();
        }

        // The skill the bot fights with, if it fights at all.
        private static SkillName? WeaponSkillOf(PlayerBot bot)
        {
            SkillName best = SkillName.Swords;
            double bestVal = 0;
            foreach (var s in new[] { SkillName.Swords, SkillName.Fencing, SkillName.Macing, SkillName.Archery })
            {
                double v = bot.Skills[s].Base;
                if (v > bestVal)
                {
                    bestVal = v;
                    best = s;
                }
            }
            return bestVal >= 30 ? best : null;
        }

        private static BaseWeapon HeldWeapon(PlayerBot bot) =>
            bot.FindItemOnLayer(Layer.OneHanded) as BaseWeapon ??
            bot.FindItemOnLayer(Layer.TwoHanded) as BaseWeapon;

        private static string TryBuyWeapon(PlayerBot bot, Container pack, IBuyItemInfo[] infos,
                                           int budget, out int cost)
        {
            cost = 0;
            var skill = WeaponSkillOf(bot);
            if (skill == null || budget <= 0)
            {
                return null;
            }
            var held = HeldWeapon(bot);
            int heldMax = held?.MaxDamage ?? 0;
            bool hasShield = bot.FindItemOnLayer(Layer.TwoHanded) is BaseShield;

            BaseWeapon pick = null;
            IBuyItemInfo pickInfo = null;
            foreach (var bi in infos)
            {
                if (bi is not GenericBuyInfo g || g.Type == null || bi.Amount <= 0 ||
                    !typeof(BaseWeapon).IsAssignableFrom(g.Type) || bi.Price > budget)
                {
                    continue;
                }
                BaseWeapon w;
                try
                {
                    w = bi.GetEntity() as BaseWeapon;
                }
                catch
                {
                    continue;
                }
                if (w == null)
                {
                    continue;
                }
                bool fits = w.Skill == skill.Value &&
                            w.MaxDamage > heldMax &&
                            !(hasShield && w.Layer == Layer.TwoHanded) &&
                            (pick == null || w.MaxDamage > pick.MaxDamage);
                if (fits)
                {
                    pick?.Delete();
                    pick = w;
                    pickInfo = bi;
                }
                else
                {
                    w.Delete();
                }
            }

            if (pick == null)
            {
                return null;
            }

            cost = Math.Max(1, pickInfo.Price);
            pickInfo.Amount -= 1;

            // Wear it like a player would: the old weapon goes in the pack.
            if (held != null)
            {
                pack.DropItem(held);
            }
            if (!bot.EquipItem(pick))
            {
                pack.DropItem(pick);
            }
            string name = pick.Name ?? pick.GetType().Name;
            return $"a {name.ToLowerInvariant()} (equipped)";
        }
    }
}
