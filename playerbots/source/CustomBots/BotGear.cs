using System;
using System.Collections.Generic;
using Server.Items;

namespace Server.CustomBots
{
    // Equipment shares the supply bank visit and its deposit cooldown.
    internal static class BotGear
    {
        internal const int TripMinimum = 4;

        internal static bool Combatant(PlayerBot bot) =>
            bot.Class is BotClass.Warrior or BotClass.Fencer or BotClass.Archer or BotClass.Ranger
                or BotClass.Mage or BotClass.Healer or BotClass.Tamer or BotClass.TreasureHunter
                or BotClass.Bard or BotClass.Lumberjack || RedTerritory.IsRed(bot);

        private static bool Gear(Item item) =>
            item is BaseWeapon or BaseArmor && item is not (BotOrderShield or BotChaosShield or Pickaxe) &&
            item.Movable && !item.Deleted && !item.Insured && !item.QuestItem &&
            item.LootType == LootType.Regular && !BotVendorHouses.IsResale(item);

        private static BaseWeapon Held(PlayerBot bot) =>
            bot.FindItemOnLayer(Layer.OneHanded) as BaseWeapon ??
            bot.FindItemOnLayer(Layer.TwoHanded) as BaseWeapon;

        private static bool Uses(PlayerBot bot, BaseWeapon w)
        {
            if (w.MaxHitPoints > 0 && w.HitPoints <= 0 ||
                bot.Str < w.StrRequirement || bot.Dex < w.DexRequirement || bot.Int < w.IntRequirement)
            {
                return false;
            }

            return bot.Class switch
            {
                BotClass.Archer or BotClass.Ranger => w.Skill == SkillName.Archery,
                BotClass.Fencer => w.Skill == SkillName.Fencing,
                BotClass.Warrior or BotClass.Lumberjack => w.Skill == SkillName.Swords,
                BotClass.Mage => w.Layer == Layer.TwoHanded &&
                    w.Skill is SkillName.Swords or SkillName.Fencing or SkillName.Macing &&
                    bot.Skills[w.Skill].Base >= BotSkillTemplates.TankWeaponSkillMin,
                _ => false
            };
        }

        internal static double Rank(Item item) => item switch
        {
            BaseWeapon w => w.MaxDamage + w.MinDamage + 4 * (int)w.DamageLevel + (int)w.AccuracyLevel +
                (w.Quality == WeaponQuality.Exceptional ? 4 : 0),
            BaseArmor a => a.ArmorRating,
            _ => 0
        };

        // Only backpack items can become deposits. ClearHands temporarily
        // puts the actual fighting weapon there during casting and Recall.
        private static List<Item> Extras(PlayerBot bot)
        {
            var extras = new List<Item>();
            if (!Combatant(bot) || bot.Backpack == null)
            {
                return extras;
            }
            var held = Held(bot);
            var stowed = held == null && bot.LastStowedWeapon?.IsChildOf(bot.Backpack) == true
                ? bot.LastStowedWeapon : null;
            BaseWeapon backup = null;
            foreach (var item in bot.Backpack.FindItems())
            {
                if (!Gear(item) || item == stowed || bot.ReplacementGear?.Contains(item) == true)
                {
                    continue;
                }
                extras.Add(item);
                if (item is BaseWeapon w && Uses(bot, w) && (backup == null || Rank(w) > Rank(backup)))
                {
                    backup = w;
                }
            }
            if (backup != null)
            {
                extras.Remove(backup);
            }
            return extras;
        }

        internal static bool DepositDue(PlayerBot bot) => Extras(bot).Count >= TripMinimum;

        internal static int Deposit(PlayerBot bot)
        {
            int stored = 0;
            foreach (var item in Extras(bot))
            {
                if (item.IsChildOf(bot.Backpack) && bot.BankBox.TryDropItem(bot, item, false))
                {
                    stored++;
                }
            }
            return stored;
        }

        // Only pieces created by the lost-corpse fallback are replaceable.
        // Empty slots can also be filled on a partially looted corpse run.
        private static bool Available(PlayerBot bot, Layer layer)
        {
            var worn = bot.FindItemOnLayer(layer);
            return worn == null || bot.ReplacementGear.Contains(worn);
        }

        private static bool Candidate(PlayerBot bot, Item item)
        {
            if (!Gear(item) || !Available(bot, item.Layer))
            {
                return false;
            }
            if (item is BaseWeapon w)
            {
                if (!Uses(bot, w))
                {
                    return false;
                }
                var held = Held(bot);
                if (held != null && !bot.ReplacementGear.Contains(held))
                {
                    return false;
                }
                if (w.Layer == Layer.TwoHanded && !Available(bot, Layer.OneHanded) &&
                    bot.FindItemOnLayer(Layer.OneHanded) is not Spellbook)
                {
                    return false;
                }
                return true;
            }
            return (item is not BaseShield || bot.FindItemOnLayer(Layer.TwoHanded) is not BaseWeapon) && Fits(bot, item);
        }

        // Could this bot ever use it, whatever it has on now.
        internal static bool Fits(PlayerBot bot, Item item)
        {
            if (item is not BaseArmor armor)
            {
                return item is BaseWeapon w && Uses(bot, w);
            }
            return (armor.MaxHitPoints <= 0 || armor.HitPoints > 0) &&
                (bot.Female ? armor.AllowFemaleWearer : armor.AllowMaleWearer) &&
                bot.Str >= armor.StrRequirement && bot.Dex >= armor.DexRequirement && bot.Int >= armor.IntRequirement &&
                (bot.Class != BotClass.Mage || armor is not BaseShield && armor.MeditationAllowance != ArmorMeditationAllowance.None);
        }

        internal static void Request(PlayerBot bot, HashSet<Item> temporary)
        {
            bot.ReplacementGear = null;
            if (!Combatant(bot) || bot.FindBankNoCreate() is not BankBox box)
            {
                return;
            }

            bot.ReplacementGear = temporary;
            foreach (var item in box.FindItems())
            {
                if (Candidate(bot, item))
                {
                    bot.NextSupplyErrandAt = DateTime.MinValue;
                    return;
                }
            }
            bot.ReplacementGear = null;
        }

        private static bool TryWear(PlayerBot bot, Item item)
        {
            if (!Candidate(bot, item))
            {
                return false;
            }

            var previous = bot.FindItemOnLayer(item.Layer);
            var weapon = item is BaseWeapon ? Held(bot) : null;
            if (previous != null && !bot.PlaceInBackpack(previous))
            {
                return false;
            }
            if (weapon != null && weapon != previous && !bot.PlaceInBackpack(weapon))
            {
                if (previous != null)
                {
                    bot.AddItem(previous);
                }
                return false;
            }

            // A two-handed tank weapon needs the book safely in the pack.
            var book = item is BaseWeapon { Layer: Layer.TwoHanded }
                ? bot.FindItemOnLayer(Layer.OneHanded) as Spellbook : null;
            bool freeHands = book == null || bot.PlaceInBackpack(book);

            // Use the engine's real equipment checks, including gender,
            // strength, shield conflicts and any item-specific restrictions.
            if (!freeHands || !bot.EquipItem(item))
            {
                if (book != null && book.IsChildOf(bot.Backpack))
                {
                    bot.AddItem(book);
                }
                if (previous != null)
                {
                    bot.AddItem(previous);
                }
                if (weapon != null && weapon != previous)
                {
                    bot.AddItem(weapon);
                }
                return false;
            }

            // Retire only temporary pieces actually displaced. They must
            // never enter the bank and turn into a new reserve each death.
            previous?.Delete();
            if (weapon != null && weapon != previous)
            {
                weapon.Delete();
            }
            return true;
        }

        // Called only after VisitBank checks proximity and territory.
        internal static void Reequip(PlayerBot bot, Container box)
        {
            if (bot.ReplacementGear == null || box == null || bot.Spell != null || bot.Combatant != null)
            {
                return;
            }
            var choices = new List<Item>();
            foreach (var item in box.FindItems())
            {
                if (Candidate(bot, item))
                {
                    choices.Add(item);
                }
            }
            // Choose weapons before shields. A two-handed weapon needs both hands.
            choices.Sort(static (a, b) => (a is BaseWeapon) != (b is BaseWeapon)
                ? (a is BaseWeapon ? -1 : 1) : Rank(b).CompareTo(Rank(a)));
            int worn = 0;
            foreach (var item in choices)
            {
                if (item.IsChildOf(box) && TryWear(bot, item))
                {
                    worn++;
                }
            }
            bot.ReplacementGear = null;
            if (worn > 0)
            {
                Console.WriteLine($"[bank] {bot.Name} equipped {worn} banked items after a corpse loss");
            }
        }
    }
}
