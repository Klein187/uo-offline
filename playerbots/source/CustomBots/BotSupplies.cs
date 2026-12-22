using System;
using System.Collections.Generic;
using Server;
using Server.Items;

namespace Server.CustomBots
{
    public enum SupplyNeed
    {
        None, Ammo, Bandages, Reagents, Scrolls, PetFood, Potions, Pouches
    }

    public static class BotSupplies
    {
        private static readonly TimeSpan ErrandCooldown = TimeSpan.FromMinutes(10);
        private static readonly TimeSpan DepositCooldown = TimeSpan.FromMinutes(30);
        private const int LooseTripMinimum = 8;
        private const int BulkTripMinimum = 50;
        private static readonly Type[] Reagents =
        {
            typeof(BlackPearl), typeof(Bloodmoss), typeof(MandrakeRoot), typeof(Garlic),
            typeof(Ginseng), typeof(Nightshade), typeof(SpidersSilk), typeof(SulfurousAsh)
        };

        internal readonly record struct Supply(Type Type, SupplyNeed Need, int Low, int Target, int Price);

        private static bool Caster(BotClass cls) =>
            cls is BotClass.Mage or BotClass.Healer or BotClass.Tamer or BotClass.TreasureHunter or BotClass.Bard;

        private static bool Fighter(BotClass cls, BotSkillTier tier) =>
            cls is BotClass.Archer or BotClass.Ranger or BotClass.Warrior or BotClass.Fencer ||
            cls == BotClass.Lumberjack && BotSkillTierHelper.Rank(tier) >= 3;

        public static bool BurnsReagents(PlayerBot bot) =>
            Caster(bot.Class) || bot.Skills[SkillName.Magery].Base >= MagicTravel.BookMinMagery;

        public static bool BurnsScrolls(PlayerBot bot) =>
            Caster(bot.Class) || Fighter(bot.Class, bot.SkillTier) ||
            bot.Skills[SkillName.Magery].Base >= MagicTravel.ScrollMinMagery &&
            bot.Skills[SkillName.Magery].Base < MagicTravel.ScrollPreferredBelowMagery &&
            BotSkillTierHelper.Rank(bot.SkillTier) >= 2;

        // Stable rolls by serial keep each bot's shopping targets equal to its
        // starting quantities across behavior changes, re-equips and restarts.
        internal static List<Supply> Kit(PlayerBot bot, BotClass cls, BotSkillTier tier)
        {
            var kit = new List<Supply>(20);
            var roll = new System.Random(unchecked((int)bot.Serial.Value));
            bool caster = Caster(cls);
            bool fighter = Fighter(cls, tier);
            bool combat = caster || fighter;
            double magery = bot.Skills[SkillName.Magery].Base;
            int ammo = roll.Next(60, 91);
            if (cls is BotClass.Archer or BotClass.Ranger)
            {
                var weapon = bot.FindItemOnLayer(Layer.TwoHanded);
                if (weapon is Crossbow or HeavyCrossbow)
                {
                    kit.Add(new(typeof(Bolt), SupplyNeed.Ammo, 25, ammo, 2));
                }
                else if (cls == BotClass.Archer || weapon is Bow || bot.Backpack?.FindItemByType<Bow>() != null)
                {
                    kit.Add(new(typeof(Arrow), SupplyNeed.Ammo, 25, ammo, 1));
                }
            }

            if (fighter || cls is BotClass.Healer or BotClass.Tamer)
            {
                kit.Add(new(typeof(Bandage), SupplyNeed.Bandages, 8, roll.Next(20, 36), 1));
            }

            if (cls == BotClass.Tamer)
            {
                int food = (int)Math.Round(roll.Next(15, 26) * (0.4 + 0.1 * BotSkillTierHelper.Rank(tier)));
                kit.Add(new(typeof(RawRibs), SupplyNeed.PetFood, 5, food, 1));
            }

            if (combat)
            {
                kit.Add(new(typeof(GreaterHealPotion), SupplyNeed.Potions, 2, roll.Next(3, 6), 30));
                kit.Add(new(caster ? typeof(GreaterCurePotion) : typeof(CurePotion), SupplyNeed.Potions, 2, roll.Next(2, 5), caster ? 30 : 15));
                kit.Add(new(caster ? typeof(TotalRefreshPotion) : typeof(RefreshPotion), SupplyNeed.Potions, 1, roll.Next(2, 4), caster ? 25 : 15));
                kit.Add(new(typeof(GreaterExplosionPotion), SupplyNeed.Potions, 1, roll.Next(1, 3), 35));
                kit.Add(new(typeof(StrengthPotion), SupplyNeed.Potions, 1, 1, 15));
                kit.Add(new(typeof(AgilityPotion), SupplyNeed.Potions, 1, 1, 15));
                kit.Add(new(typeof(Pouch), SupplyNeed.Pouches, 1, roll.Next(1, 3), 20));
            }

            // Full casters, weapon hybrids and utility casters use different subsets.
            int kinds = caster || fighter && magery >= 50 ? 8 : fighter ? 5 : BurnsReagents(bot) ? 3 : 0;
            for (int i = 0; i < kinds; i++)
            {
                int min = caster ? 30 : magery >= 50 ? 10 : i < 3 && magery >= MagicTravel.BookMinMagery ? 8 : 5;
                int target = roll.Next(min, caster ? 46 : 16);
                kit.Add(new(Reagents[i], SupplyNeed.Reagents, Math.Min(8, target), target, 2));
            }
            if (combat || BurnsScrolls(bot))
            {
                // Never depart just because a round trip used one scroll.
                kit.Add(new(typeof(RecallScroll), SupplyNeed.Scrolls, 1, 2, 18));
            }
            return kit;
        }

        internal static bool Matches(Item item, Type type) =>
            item.GetType() == type && (type != typeof(Pouch) ||
                item is Pouch { TrapType: TrapType.MagicTrap, TrapPower: > 0 });

        internal static bool FitsLot(PlayerBot bot, Item item, Type type, int target) =>
            Matches(item, type) && (item is not Pouch p || p.Items.Count == 0) &&
            item.Amount <= target - Count(bot.Backpack, type);

        internal static int Count(Container pack, Type type)
        {
            if (type != typeof(Pouch))
            {
                return pack.GetAmount(type);
            }
            int count = 0;
            foreach (var item in pack.FindItemsByType(type, true))
            {
                if (Matches(item, type))
                {
                    count++;
                }
            }
            return count;
        }

        internal static int Give(PlayerBot bot, Type type, int quantity)
        {
            int added = 0;
            while (added < quantity)
            {
                var item = BotItemFactory.Create(type.FullName);
                if (item == null)
                {
                    break;
                }
                if (item is Pouch pouch)
                {
                    pouch.TrapType = TrapType.MagicTrap;
                    pouch.TrapPower = 1;
                    pouch.TrapLevel = 0;
                }
                int amount = item.Stackable ? quantity - added : 1;
                item.Amount = amount;
                if (!bot.PlaceInBackpack(item))
                {
                    item.Delete();
                    break;
                }
                added += amount;
            }
            return added;
        }

        // Optional supplies must never abort a dungeon run or split up a party.
        public static SupplyNeed FirstFightNeed(PlayerBot bot) => CheckNeeds(bot, true);
        public static SupplyNeed FirstNeed(PlayerBot bot) => CheckNeeds(bot, false);

        private static SupplyNeed CheckNeeds(PlayerBot bot, bool fighting)
        {
            if (bot?.Backpack == null || bot.Deleted)
            {
                return SupplyNeed.None;
            }
            foreach (var s in Kit(bot, bot.Class, bot.SkillTier))
            {
                if (fighting && s.Need is SupplyNeed.Potions or SupplyNeed.Pouches or SupplyNeed.Scrolls)
                {
                    continue;
                }
                if (Count(bot.Backpack, s.Type) < s.Low)
                {
                    return s.Need;
                }
            }
            return SupplyNeed.None;
        }

        // At an actual stop fill deficits, including partial stacks. The
        // low-water marks above only decide when to make a special trip.
        public static List<(Type type, int target)> WantedStacks(PlayerBot bot)
        {
            var list = new List<(Type, int)>();
            if (bot?.Backpack != null && !bot.Deleted)
            {
                foreach (var s in Kit(bot, bot.Class, bot.SkillTier))
                {
                    if (Count(bot.Backpack, s.Type) < s.Target)
                    {
                        list.Add((s.Type, s.Target));
                    }
                }
            }
            return list;
        }

        // A shop never substitutes for an actual trip to the bank. Once the
        // reserve has been withdrawn, vendors can sell the remaining shortfall.
        internal static List<(Type type, int target)> ShoppingList(PlayerBot bot)
        {
            var list = WantedStacks(bot);
            var box = bot.FindBankNoCreate();
            if (box != null)
            {
                for (int i = list.Count - 1; i >= 0; i--)
                {
                    if (Reserve(box, list[i].type) != null)
                    {
                        list.RemoveAt(i);
                    }
                }
            }
            return list;
        }

        private static bool Sells(DestinationType at, SupplyNeed need, bool red) =>
            red && at == DestinationType.VendorProvisioner || need switch
            {
                SupplyNeed.Ammo => at is DestinationType.VendorBowyer or DestinationType.VendorProvisioner,
                SupplyNeed.Bandages => at is DestinationType.VendorProvisioner or DestinationType.Healer,
                SupplyNeed.Reagents => at is DestinationType.VendorMage or DestinationType.VendorAlchemist,
                SupplyNeed.Scrolls => at == DestinationType.VendorMage,
                SupplyNeed.PetFood => at == DestinationType.VendorProvisioner,
                SupplyNeed.Potions => at is DestinationType.VendorAlchemist or DestinationType.VendorMage,
                SupplyNeed.Pouches => at is DestinationType.VendorProvisioner or DestinationType.VendorMage,
                _ => false
            };

        internal static bool Allowed(PlayerBot bot, BotDestination stop)
        {
            if (stop == null || !RedTerritory.MayGoTo(bot, stop))
            {
                return false;
            }
            if (!RedTerritory.IsRed(bot))
            {
                return true;
            }
            return RedTerritory.Contains(stop) && RedTerritory.Contains(stop.Location) &&
                !RedTerritory.IsUnderGuardsAt(stop.Location, bot.Map) &&
                !RedTerritory.IsUnderGuardsAt(stop.ArrivalPoint ?? stop.Location, bot.Map);
        }

        internal static bool AtStop(PlayerBot bot, BotDestination stop)
        {
            if (!Allowed(bot, stop) || RedTerritory.IsRed(bot) &&
                (!RedTerritory.Contains(bot.Location) || RedTerritory.IsUnderGuards(bot)))
            {
                return false;
            }
            if (bot.InRange(stop.ArrivalPoint ?? stop.Location, 8))
            {
                return true;
            }
            foreach (var spot in stop.Arrivals)
            {
                if (bot.InRange(spot.Point, 8))
                {
                    return true;
                }
            }
            return false;
        }

        private static Item Reserve(Container box, Type type)
        {
            if (box != null)
            {
                foreach (var item in box.FindItemsByType(type, true))
                {
                    if (item.Movable && Matches(item, type) && (item is not Pouch p || p.Items.Count == 0))
                    {
                        return item;
                    }
                }
            }
            return null;
        }

        // Count each type across the entire backpack, including looted bags.
        // Combat supplies outside this template (e.g. bolts on a bow user)
        // have a carry target of zero. Leave civilian trade goods alone.
        private static Dictionary<Type, int> Surplus(PlayerBot bot)
        {
            var amounts = new Dictionary<Type, int>();
            bool combat = Caster(bot.Class) || Fighter(bot.Class, bot.SkillTier);
            foreach (var s in Kit(bot, bot.Class, bot.SkillTier))
            {
                amounts[s.Type] = -s.Target;
            }
            foreach (var item in bot.Backpack.FindItems())
            {
                var type = item.GetType();
                if (!amounts.TryGetValue(type, out int balance) &&
                    (!combat || item is not (BasePotion or Arrow or Bolt or Bandage or RecallScroll or RawRibs) &&
                     Array.IndexOf(Reagents, type) < 0))
                {
                    continue;
                }
                if (Matches(item, type))
                {
                    amounts[type] = balance + item.Amount;
                }
            }
            return amounts;
        }

        private static bool DepositDue(PlayerBot bot)
        {
            if (Core.Now < bot.NextSupplyDepositAt)
            {
                return false;
            }
            var box = bot.FindBankNoCreate();
            if (box != null && box.MaxItems > 0 && box.TotalItems >= box.MaxItems)
            {
                return false;
            }
            int loose = 0, bulk = 0;
            foreach (var (type, extra) in Surplus(bot))
            {
                if (extra <= 0)
                {
                    continue;
                }
                if (type == typeof(Pouch) || typeof(BasePotion).IsAssignableFrom(type))
                {
                    loose += extra;
                }
                else
                {
                    bulk += extra;
                }
            }
            return loose >= LooseTripMinimum || bulk >= BulkTripMinimum || BotGear.DepositDue(bot);
        }

        // Move real items in either direction. A partial transfer splits
        // the existing stack and restores it if the destination is full.
        private static int Transfer(PlayerBot bot, Container from, Container to, Type type, int quantity)
        {
            int moved = 0;
            while (moved < quantity && Reserve(from, type) is Item item)
            {
                int amount = Math.Min(item.Amount, quantity - moved);
                Item remainder = null;
                if (amount < item.Amount)
                {
                    remainder = Mobile.LiftItemDupe(item, amount);
                    if (remainder == null)
                    {
                        break;
                    }
                }
                if (!to.TryDropItem(bot, item, false))
                {
                    if (remainder != null)
                    {
                        item.Amount += remainder.Amount;
                        remainder.Delete();
                    }
                    break;
                }
                moved += amount;
            }
            return moved;
        }

        internal static int VisitBank(PlayerBot bot, BotDestination bank)
        {
            if (bank?.Type != DestinationType.Bank || bot?.Backpack == null ||
                bot.Deleted || !bot.Alive || !AtStop(bot, bank))
            {
                return 0;
            }

            bot.NextSupplyDepositAt = Core.Now + DepositCooldown;
            int stored = 0, taken = 0;
            var box = bot.FindBankNoCreate();
            // Recover real equipment first, freeing bank space for the haul.
            BotGear.Reequip(bot, box);
            int pieces = BotGear.Deposit(bot);
            stored += pieces;
            // The threshold only controls special journeys. At the counter,
            // bank even one extra and free backpack space before withdrawing.
            foreach (var (type, extra) in Surplus(bot))
            {
                if (extra > 0)
                {
                    box ??= bot.BankBox;
                    stored += Transfer(bot, bot.Backpack, box, type, extra);
                }
            }
            if (box != null)
            {
                foreach (var (type, target) in WantedStacks(bot))
                {
                    taken += Transfer(bot, box, bot.Backpack, type, target - Count(bot.Backpack, type));
                }
            }
            if (stored > 0 || taken > 0)
            {
                Console.WriteLine($"[supplies] {bot.Name} banked {stored} and withdrew {taken} units at {bank.Name}");
            }
            return taken;
        }

        public static int VisitNearbyBank(PlayerBot bot)
        {
            foreach (var d in DestinationCatalog.All)
            {
                if (d.Type == DestinationType.Bank && AtStop(bot, d))
                {
                    return VisitBank(bot, d);
                }
            }
            return 0;
        }

        internal static BotDestination PickStop(PlayerBot bot, bool vendorsOnly = false)
        {
            if (bot?.Backpack == null || bot.Deleted)
            {
                return null;
            }
            bool red = RedTerritory.IsRed(bot);
            var need = FirstNeed(bot);
            bool regear = !vendorsOnly && bot.ReplacementGear != null;
            bool deposit = !vendorsOnly && (regear || DepositDue(bot));
            if (need == SupplyNeed.None && !deposit && !vendorsOnly)
            {
                return null;
            }
            bool bank = deposit;
            if (!bank && !vendorsOnly && bot.FindBankNoCreate() is Container box)
            {
                foreach (var (type, _) in WantedStacks(bot))
                {
                    if (Reserve(box, type) != null)
                    {
                        bank = true;
                        break;
                    }
                }
            }

            var graph = WaypointRegistry.Graph;
            var node = graph?.FindNearestNode(bot.Location);
            int component = node == null ? -1 : graph.ComponentOf(node.Name);
            BotDestination best = null;
            int bestScore = int.MaxValue;
            foreach (var d in DestinationCatalog.All)
            {
                bool isBank = d.Type == DestinationType.Bank;
                bool vendor = red ? d.Type == DestinationType.VendorProvisioner : Sells(d.Type, need, false);
                if (isBank ? !bank : !vendor || need == SupplyNeed.None)
                {
                    continue;
                }
                if (!Allowed(bot, d))
                {
                    continue;
                }
                int score = Math.Max(Math.Abs(d.Location.X - bot.X), Math.Abs(d.Location.Y - bot.Y));
                if (component >= 0 && !string.IsNullOrEmpty(d.NearestWaypoint) &&
                    graph.ComponentOf(d.NearestWaypoint) != component)
                {
                    score += 20000;
                }
                if (!isBank && bank)
                {
                    // A reachable bank with stock takes priority over a closer shop.
                    score += 50000;
                }
                if (score < bestScore)
                {
                    bestScore = score;
                    best = d;
                }
            }
            if (deposit && best?.Type == DestinationType.Bank)
            {
                // Also throttle failed or interrupted deposit trips.
                bot.NextSupplyDepositAt = Core.Now + DepositCooldown;
            }
            return best;
        }

        public static string PickErrandDestination(PlayerBot bot)
        {
            if (bot == null || Core.Now < bot.NextSupplyErrandAt)
            {
                return null;
            }
            var stop = PickStop(bot);
            string name = stop?.Name;
            if (!RedTerritory.IsRed(bot) && stop?.Type != DestinationType.Bank &&
                (stop != null || FirstNeed(bot) != SupplyNeed.None))
            {
                int distance = stop == null ? int.MaxValue / 2 :
                    Math.Max(Math.Abs(stop.Location.X - bot.X), Math.Abs(stop.Location.Y - bot.Y));
                name = BotHouseShopping.ShopForSupplies(bot, distance) ?? name;
            }
            if (name != null)
            {
                bot.NextSupplyErrandAt = Core.Now + ErrandCooldown;
                Console.WriteLine($"[supplies] {bot.Name} heading to {name}");
            }
            return name;
        }

        // Use the paid counter for undrawn shops and supplies missing
        // from the vendor's catalog. Never bypass a sold-out listing.
        internal static int Buy(PlayerBot bot, DestinationType at, HashSet<Type> listed = null)
        {
            var pack = bot.Backpack;
            bool red = RedTerritory.IsRed(bot);
            if (pack == null || !bot.Alive || at == DestinationType.Bank ||
                red && (!RedTerritory.Contains(bot.Location) || RedTerritory.IsUnderGuards(bot)))
            {
                return 0;
            }
            var box = bot.FindBankNoCreate();
            int gold = pack.GetAmount(typeof(Gold));
            int spent = 0;
            foreach (var s in Kit(bot, bot.Class, bot.SkillTier))
            {
                if (!Sells(at, s.Need, red) ||
                    listed != null && listed.Contains(s.Type))
                {
                    continue;
                }
                int qty = Math.Min(s.Target - Count(pack, s.Type), (gold - spent) / s.Price);
                if (qty > 0 && Reserve(box, s.Type) == null)
                {
                    spent += Give(bot, s.Type, qty) * s.Price;
                }
            }
            if (spent > 0)
            {
                pack.ConsumeTotal(typeof(Gold), spent);
                Console.WriteLine($"[supplies] {bot.Name} spent {spent}gp at {at}");
            }
            return spent;
        }

        public static void TryRestockAtArrival(PlayerBot bot, BotDestination stop)
        {
            if (bot?.Backpack == null || bot.Deleted || !bot.Alive || stop == null ||
                (stop.Type != DestinationType.Bank && stop.Type != DestinationType.Healer &&
                 stop.Type != DestinationType.VendorMage && stop.Type != DestinationType.VendorAlchemist &&
                 stop.Type != DestinationType.VendorBowyer && stop.Type != DestinationType.VendorProvisioner) ||
                !AtStop(bot, stop))
            {
                return;
            }
            if (stop.Type == DestinationType.Bank)
            {
                VisitBank(bot, stop);
            }
            else if (RedTerritory.IsRed(bot))
            {
                // PKs keep their patrol behavior rather than becoming a Shopper.
                var area = ZoneRegistry.AreaForDestination(stop.Name, stop.Location);
                if (area?.IsVendorArea == true &&
                    BotVendorPurchase.FindVendor(area, bot.Map) is { } vendor &&
                    bot.InRange(vendor.Location, 8) && RedTerritory.Contains(vendor.Location) &&
                    !RedTerritory.IsUnderGuards(vendor))
                {
                    BotVendorPurchase.TryBuy(bot, vendor, area);
                }
                else
                {
                    Buy(bot, stop.Type);
                }
            }
            else if (!BotVendorPurchase.HasDrawnVendorArea(stop.Name))
            {
                Buy(bot, stop.Type);
            }
        }
    }
}
