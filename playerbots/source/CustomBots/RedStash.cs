// =========================================================================
// RedStash.cs — a red's bank box at Buccaneer's Den, and living out of it.
//
// A red that died used to be handed a new outfit where it stood. Now it
// has what its box holds: some gold, a couple of packed spare kits, and
// whatever it has carried home off its kills since. It dresses out of the
// box, buys what is missing from the island's own vendors with its own
// gold, and one that has nothing left borrows from another red.
//
// Everything here happens at a counter. PKBehavior does the travelling
// (Behaviors/PKBehavior.Errands.cs).
// =========================================================================

using System;
using System.Collections.Generic;
using Server;
using Server.Items;
using Server.Mobiles;

namespace Server.CustomBots
{
    internal static class RedStash
    {
        // ---- Knobs ----

        // Packed outfits a red starts out with in the bank.
        private const int SpareKits = 2;

        // Walking money. The rest goes in the box, unless there is shopping.
        private const int PocketMoney = 500;

        // A box takes 125 items. Past this the worst of it goes.
        private const int BoxLimit = 100;

        // Usable plain spares worth keeping for each slot.
        private const int SparesPerLayer = 3;

        private const int ScrollPrice = 18;
        private const int Loan = 500;

        private static readonly Layer[] ArmorLayers =
        {
            Layer.InnerTorso, Layer.Pants, Layer.Arms, Layer.Gloves, Layer.Neck, Layer.Helm
        };

        // ---- What it is short of ----

        internal static bool NeedsKit(PlayerBot bot) =>
            bot.NeedsKit || NeedsWeapon(bot) || !CombatAid.Armed(bot);

        // A pure caster has no skill with any of them and does without.
        private static bool NeedsWeapon(PlayerBot bot) =>
            CombatAid.Weapon(bot) == null &&
            Math.Max(Math.Max(bot.Skills[SkillName.Swords].Base, bot.Skills[SkillName.Macing].Base),
                     Math.Max(bot.Skills[SkillName.Fencing].Base, bot.Skills[SkillName.Archery].Base)) >=
            BotSkillTemplates.TankWeaponSkillMin;

        // Off the island is by Recall or not at all.
        internal static bool HasWayHome(PlayerBot bot) =>
            MagicTravel.CanScrollRecall(bot) ||
            bot.Skills[SkillName.Magery].Base >= MagicTravel.BookMinMagery &&
            MagicTravel.HasReagents(bot, MagicTravel.RecallReagents);

        internal static bool Ready(PlayerBot bot) =>
            !NeedsWeapon(bot) && CombatAid.Armed(bot) && HasWayHome(bot);

        private static bool Uncovered(PlayerBot bot)
        {
            foreach (var layer in ArmorLayers)
            {
                if (bot.FindItemOnLayer(layer) == null)
                {
                    return true;
                }
            }
            return false;
        }

        // ---- Where to go ----

        internal static BotDestination Bank(PlayerBot bot) => Nearest(bot, DestinationType.Bank, null);

        private static BotDestination Nearest(PlayerBot bot, DestinationType type, HashSet<string> visited)
        {
            BotDestination best = null;
            double bestDist = double.MaxValue;
            foreach (var d in DestinationCatalog.All)
            {
                if (d.Type == type && visited?.Contains(d.Name) != true && BotSupplies.Allowed(bot, d) &&
                    bot.GetDistanceToSqrt(d.Location) is var dist && dist < bestDist)
                {
                    best = d;
                    bestDist = dist;
                }
            }
            return best;
        }

        // The nearest counter that still has something this red needs and
        // can pay for. Null when the shopping is done.
        internal static BotDestination NextShop(PlayerBot bot, HashSet<string> visited)
        {
            if (PackGold(bot) < ScrollPrice)
            {
                return null;
            }

            bool armor = bot.NeedsKit && Uncovered(bot);
            BotDestination best = null;
            void Consider(DestinationType type)
            {
                var d = Nearest(bot, type, visited);
                if (d != null && (best == null ||
                    bot.GetDistanceToSqrt(d.Location) < bot.GetDistanceToSqrt(best.Location)))
                {
                    best = d;
                }
            }

            // Something to fight with comes first, while there is money.
            if (NeedsWeapon(bot) &&
                Nearest(bot, DestinationType.VendorSmith, visited) is { } smith)
            {
                return smith;
            }
            if (armor && bot.Class == BotClass.Warrior)
            {
                Consider(DestinationType.VendorSmith);
            }
            if (armor && bot.Class != BotClass.Warrior)
            {
                Consider(DestinationType.VendorTailor); // the tanner's leather
            }
            if (BotSupplies.FirstNeed(bot) != SupplyNeed.None || !HasWayHome(bot))
            {
                Consider(DestinationType.VendorProvisioner);
            }
            return best;
        }

        // Whoever at this shop actually sells it. A tailor's house can hold
        // a cobbler, and a guildmaster stands beside the smith.
        internal static BaseVendor FindSeller(PlayerBot bot, BotDestination shop)
        {
            BaseVendor best = null;
            foreach (var m in bot.Map.GetMobilesInRange<BaseVendor>(shop.Location, 12))
            {
                if (!m.Deleted && m.Alive && (best == null || m.GetDistanceToSqrt(shop.Location) < best.GetDistanceToSqrt(shop.Location)) &&
                    (shop.Type == DestinationType.VendorProvisioner
                        ? BotVendorPurchase.VendorFits("VendorProvisioner", m)
                        : Sells(m, shop.Type == DestinationType.VendorSmith ? typeof(BaseWeapon) : typeof(BaseArmor))))
                {
                    best = m;
                }
            }
            return best;
        }

        private static bool Sells(BaseVendor vendor, Type kind)
        {
            foreach (var info in vendor.GetBuyInfo())
            {
                if (info is GenericBuyInfo { Type: { } type } && kind.IsAssignableFrom(type))
                {
                    return true;
                }
            }
            return false;
        }

        // ---- The starter stash ----

        // Once in a red's life, the first time it goes to its bank.
        private static void Seed(PlayerBot bot)
        {
            if (bot.StashSeeded)
            {
                return;
            }
            bot.StashSeeded = true;

            int gold = bot.SkillTier switch
            {
                BotSkillTier.Grandmaster => Utility.RandomMinMax(4000, 8000),
                BotSkillTier.Master      => Utility.RandomMinMax(2500, 5000),
                _                        => Utility.RandomMinMax(800, 2000)
            };
            Banker.Deposit(bot, gold, false);
            for (int i = 0; i < SpareKits; i++)
            {
                PackKit(bot, bot.BankBox);
            }
            Console.WriteLine($"[red] {bot.Name} has {SpareKits} spare kits and {gold} gold put by in the bank");
        }

        // The clothes, armour and weapon go in a bag and the supplies in
        // loose, where they stack with the rest.
        private static void PackKit(PlayerBot bot, Container box)
        {
            var twin = bot.RollTwin();
            var bag = new Bag();
            foreach (var item in new List<Item>(twin.Items))
            {
                if (item.Movable && item is BaseClothing or Spellbook or BaseWeapon or BaseArmor and
                    not (BotOrderShield or BotChaosShield))
                {
                    bag.DropItem(item);
                }
            }
            foreach (var item in new List<Item>(twin.Backpack.Items))
            {
                if (Supply(item))
                {
                    box.TryDropItem(bot, item, false);
                }
            }
            twin.Delete();
            box.DropItem(bag);
        }

        private static bool Supply(Item item) =>
            item is BaseReagent or BasePotion or Bandage or Arrow or Bolt or RecallScroll or Pouch;

        // ---- At the bank counter ----

        // Loot in, whatever it is missing out, and enough gold for the
        // shops. Returns the gold it drew.
        internal static int Visit(PlayerBot bot, BotDestination bank)
        {
            Seed(bot);
            var box = bot.BankBox;
            int before = Banker.GetBalance(bot);

            int stored = StoreLoot(bot, box);
            bool kit = NeedsKit(bot);
            if (kit)
            {
                bot.ReplacementGear = new HashSet<Item>(); // every empty slot is up for filling
            }
            BotSupplies.VisitBank(bot, bank);
            if (kit)
            {
                // Again, now that the spoils from the pack are in there too.
                bot.ReplacementGear = new HashSet<Item>();
                BotGear.Reequip(bot, box);
                Dress(bot, box);
            }
            Prune(bot, box);

            int cost = ShoppingCost(bot);
            int pack = PackGold(bot), drawn = 0;
            int keep = Math.Max(PocketMoney, cost);
            if (pack > keep)
            {
                if (bot.Backpack.ConsumeTotal(typeof(Gold), pack - keep) && !Banker.Deposit(bot, pack - keep, false))
                {
                    bot.Backpack.DropItem(new Gold(pack - keep)); // the box would not take it
                }
            }
            else if (pack < Math.Max(cost, PocketMoney / 5))
            {
                int ask = Math.Min(Banker.GetBalance(bot), (keep - pack + 99) / 100 * 100);
                if (ask > 0 && Banker.Withdraw(bot, ask))
                {
                    bot.Backpack.DropItem(new Gold(ask));
                    drawn = ask;
                }
            }

            bot.LootToBank = false;
            Console.WriteLine(
                $"[red] {bot.Name} at the bank: gold {before} -> {Banker.GetBalance(bot)}, " +
                $"{stored} looted item(s) put away, {box.TotalItems} in the box" +
                (drawn > 0 ? $", drew {drawn} for the shops" : ""));
            return drawn;
        }

        // What a killer carries home that is neither its own kit nor worth
        // a slot in the box. Weapons, armour and spare supplies are banked
        // by BotGear and BotSupplies, like any other bot's.
        private static int StoreLoot(PlayerBot bot, Container box)
        {
            var pack = bot.Backpack;
            var book = bot.FindItemOnLayer(Layer.OneHanded) as Spellbook;
            int stored = 0;
            foreach (var item in Snapshot(pack))
            {
                if (item.Deleted || !item.Movable || item.LootType != LootType.Regular ||
                    item is Gold or RecallRune or Container or BaseWeapon or BaseArmor || Supply(item))
                {
                    continue;
                }
                if (item is Spellbook mine && book == null && bot.Class == BotClass.Mage)
                {
                    book = mine;
                    continue;
                }
                if (item is BaseClothing or Food or BaseLight or BaseTool or BaseBook or BaseInstrument)
                {
                    item.Delete();
                    continue;
                }
                if (box.TryDropItem(bot, item, false))
                {
                    stored++;
                }
            }
            DropEmptyBags(pack);
            return stored;
        }

        // Clothes and a spellbook out of the box. BotSupplies.VisitBank has
        // already put on the weapon and armour (BotGear.Reequip).
        private static void Dress(PlayerBot bot, Container box)
        {
            if (bot.FindItemOnLayer(Layer.OuterTorso) is DeathRobe robe && box.FindItemByType<BaseClothing>() != null)
            {
                robe.Delete();
            }
            bool book = bot.Class != BotClass.Mage || bot.FindItemOnLayer(Layer.OneHanded) is Spellbook ||
                        bot.Backpack.FindItemByType<Spellbook>() != null;
            foreach (var item in Snapshot(box))
            {
                if (item is BaseClothing && bot.FindItemOnLayer(item.Layer) == null)
                {
                    bot.EquipItem(item);
                }
                else if (!book && item is Spellbook && bot.PlaceInBackpack(item))
                {
                    book = true;
                }
            }
            if (CombatAid.Weapon(bot) is { } weapon)
            {
                CombatAid.Draw(bot, weapon);
            }
        }

        // Nothing leaves a box on its own, so it would fill up and then
        // stop taking loot. Plain gear goes first, starting with what this
        // red could never use.
        private static void Prune(PlayerBot bot, Container box)
        {
            DropEmptyBags(box);
            if (box.TotalItems <= BoxLimit)
            {
                return;
            }

            var spares = new Dictionary<Layer, int>();
            var junk = new List<(Item item, double worth)>();
            var gear = new List<Item>();
            foreach (var item in Snapshot(box))
            {
                if (item is BaseWeapon or BaseArmor)
                {
                    if (Magic(item))
                    {
                        junk.Add((item, 1000 + BotGear.Rank(item))); // the very last to go
                    }
                    else
                    {
                        gear.Add(item);
                    }
                }
                else if (item is not (Gold or BankCheck or Container or Spellbook) && !Supply(item))
                {
                    junk.Add((item, item is SpellScroll ? 100 : item is BaseClothing ? 150 : 200));
                }
            }
            gear.Sort(static (a, b) => BotGear.Rank(b).CompareTo(BotGear.Rank(a)));
            foreach (var item in gear)
            {
                spares.TryGetValue(item.Layer, out int have);
                if (!BotGear.Fits(bot, item))
                {
                    junk.Add((item, -1));
                }
                else if (have >= SparesPerLayer)
                {
                    junk.Add((item, BotGear.Rank(item)));
                }
                else
                {
                    spares[item.Layer] = have + 1;
                }
            }
            junk.Sort(static (a, b) => a.worth.CompareTo(b.worth));
            for (int i = 0; i < junk.Count && box.TotalItems > BoxLimit; i++)
            {
                junk[i].item.Delete();
            }
            DropEmptyBags(box);
        }

        private static bool Magic(Item item) => item switch
        {
            BaseWeapon w => w.DamageLevel != WeaponDamageLevel.Regular || w.AccuracyLevel != WeaponAccuracyLevel.Regular,
            BaseArmor a  => a.ProtectionLevel != ArmorProtectionLevel.Regular,
            _            => false
        };

        private static List<Item> Snapshot(Container from)
        {
            var list = new List<Item>();
            foreach (var item in from.FindItems())
            {
                list.Add(item);
            }
            return list;
        }

        private static void DropEmptyBags(Container from)
        {
            foreach (var item in Snapshot(from))
            {
                if (item is Container { Items.Count: 0 } c and not Pouch && c.Movable && c.LootType == LootType.Regular)
                {
                    c.Delete();
                }
            }
        }

        // ---- Shopping ----

        private static int PackGold(PlayerBot bot) => bot.Backpack?.GetAmount(typeof(Gold)) ?? 0;

        // A little over the odds: the shelf price is not always ours.
        private static int ShoppingCost(PlayerBot bot)
        {
            int cost = NeedsWeapon(bot) ? 60 : 0;
            if (bot.NeedsKit)
            {
                foreach (var layer in ArmorLayers)
                {
                    if (bot.FindItemOnLayer(layer) == null)
                    {
                        cost += bot.Class == BotClass.Warrior ? 160 : 80;
                    }
                }
            }
            if (bot.NeedsKit || BotSupplies.FirstNeed(bot) != SupplyNeed.None || !HasWayHome(bot))
            {
                foreach (var s in BotSupplies.Kit(bot, bot.Class, bot.SkillTier))
                {
                    cost += Math.Max(0, s.Target - BotSupplies.Count(bot.Backpack, s.Type)) * s.Price * 3 / 2;
                }
            }
            return cost;
        }

        internal static void Buy(PlayerBot bot, BotDestination shop, BaseVendor vendor)
        {
            if (shop.Type != DestinationType.VendorProvisioner)
            {
                if (vendor != null)
                {
                    BuyGear(bot, vendor, shop.Type == DestinationType.VendorSmith);
                }
                return;
            }

            // The way off the island comes before anything else on the list.
            if (!HasWayHome(bot) && PackGold(bot) >= ScrollPrice &&
                BotSupplies.Give(bot, typeof(RecallScroll), 1) > 0)
            {
                bot.Backpack.ConsumeTotal(typeof(Gold), ScrollPrice);
            }
            BotSupplies.TryRestockAtArrival(bot, shop);
        }

        private static void BuyGear(PlayerBot bot, BaseVendor vendor, bool smith)
        {
            vendor.UpdateBuyInfo();
            var shelf = vendor.GetBuyInfo();
            var bought = new List<string>();
            int spent = 0;

            if (NeedsWeapon(bot))
            {
                spent += BuyBest(bot, shelf, PackGold(bot), typeof(BaseWeapon), Layer.Invalid, bought);
            }
            // Plate is for the warriors. The rest wear the tanner's leather.
            if (bot.NeedsKit && smith == (bot.Class == BotClass.Warrior))
            {
                foreach (var layer in ArmorLayers)
                {
                    if (bot.FindItemOnLayer(layer) == null)
                    {
                        // Leave something over for bandages and reagents.
                        spent += BuyBest(bot, shelf, (PackGold(bot) - 100) / 2, typeof(BaseArmor), layer, bought);
                    }
                }
            }
            if (bought.Count > 0)
            {
                vendor.Say($"The total of thy purchase is {spent} gold. My thanks for the patronage.");
                Console.WriteLine($"[red] {bot.Name} bought {string.Join(", ", bought)} from {vendor.Name} for {spent}gp");
            }
        }

        private static int BuyBest(PlayerBot bot, IBuyItemInfo[] shelf, int budget, Type kind, Layer layer, List<string> bought)
        {
            Item pick = null;
            IBuyItemInfo from = null;
            double best = 0;
            foreach (var info in shelf)
            {
                if (info is not GenericBuyInfo { Type: { } type } || !kind.IsAssignableFrom(type) ||
                    info.Amount <= 0 || info.Price > budget || info.GetEntity() is not Item item)
                {
                    continue;
                }
                // A little taste, so they do not all walk out with the same axe.
                double rank = BotGear.Rank(item) + Utility.RandomDouble() * 5;
                if (item is BaseShield || layer != Layer.Invalid && item.Layer != layer ||
                    pick != null && rank <= best || !BotGear.Fits(bot, item))
                {
                    item.Delete();
                    continue;
                }
                pick?.Delete();
                (pick, from, best) = (item, info, rank);
            }
            if (pick == null || !bot.Backpack.ConsumeTotal(typeof(Gold), from.Price))
            {
                pick?.Delete();
                return 0;
            }

            from.Amount--;
            bot.Backpack.DropItem(pick);
            if (pick is BaseWeapon weapon)
            {
                CombatAid.Draw(bot, weapon);
            }
            else
            {
                bot.EquipItem(pick);
            }
            bought.Add(pick.GetType().Name);
            return from.Price;
        }

        // ---- Broke ----

        // Real gold out of another red's pocket or account.
        internal static bool Borrow(PlayerBot bot)
        {
            foreach (var mate in bot.Map.GetMobilesInRange<PlayerBot>(bot.Location, 18))
            {
                if (mate == bot || !mate.Alive || mate.Combatant != null || mate.Behavior is not PKBehavior ||
                    NeedsKit(mate) || !BotBanking.CanBankHere(mate))
                {
                    continue;
                }
                if (BotBanking.FindBanker(mate) != null)
                {
                    Seed(mate);
                }
                bool paid = PackGold(mate) >= Loan * 2
                    ? mate.Backpack.ConsumeTotal(typeof(Gold), Loan)
                    : BotBanking.FindBanker(mate) != null && Banker.GetBalance(mate) >= Loan * 2 && Banker.Withdraw(mate, Loan);
                if (!paid)
                {
                    continue;
                }
                bot.Backpack.DropItem(new Gold(Loan));
                Speak(bot, "red_broke");
                Timer.DelayCall(TimeSpan.FromSeconds(2), () => Speak(mate, "red_lend"));
                Console.WriteLine($"[red] {bot.Name} is broke — {mate.Name} lends {Loan} gold");
                return true;
            }
            return false;
        }

        internal static void Speak(PlayerBot bot, string category)
        {
            var line = ChatLibrary.PickRandom(category);
            if (!bot.Deleted && bot.Alive && !string.IsNullOrEmpty(line))
            {
                bot.Say(line);
            }
        }
    }
}
