using System;
using System.Collections.Generic;
using Server.Items;
using Server.Mobiles;
using Server.Spells;
using Server.Spells.First;
using Server.Spells.Fourth;
using Server.Spells.Second;

namespace Server.CustomBots
{
    // A brief opportunity before joining combat, never a replacement combat target.
    internal static class CombatAid
    {
        private enum Care { None, Cure, Heal, GreaterHeal }

        private static readonly HashSet<PlayerBot> _helping = new();
        private static readonly HashSet<Mobile> _patients = new();
        private static readonly HashSet<PlayerBot> _recovering = new();

        // BeginHeal replaces the healer's existing bandage, even when the
        // patient changes. The engine tracks it across behavior swaps.
        internal static bool TryBandage(PlayerBot healer, Mobile patient)
        {
            if (BandageContext.GetContext(healer) != null)
            {
                return false;
            }
            var bandage = healer.Backpack?.FindItemByType<Bandage>();
            if (bandage == null || BandageContext.BeginHeal(healer, patient) == null)
            {
                return false;
            }
            bandage.Consume(1);
            return true;
        }

        internal static bool Busy(PlayerBot bot) =>
            _helping.Contains(bot) && bot.Combatant == null &&
            (bot.Behavior is not PKBehavior pk || pk.FreeToAid(bot));

        internal static bool RedCaster(PlayerBot bot) =>
            bot.Class == BotClass.Mage || AdventurerBehavior.IsMageHybrid(bot);

        private static bool Available(PlayerBot bot)
        {
            if (bot.Combatant != null || bot.Spell != null || bot.Target != null ||
                bot.LoggingOut || bot.Paralyzed || bot.Frozen || bot.Poisoned || bot.Hidden ||
                bot.Map == null || bot.Map == Map.Internal || bot.Mana < 4 ||
                Core.TickCount - bot.NextSpellTime < 0)
            {
                return false;
            }
            if (bot.Behavior is PKBehavior pk)
            {
                return bot.Alive && !bot.Deleted && !bot.Blessed &&
                       RedCaster(bot) && pk.FreeToAid(bot);
            }
            if (!BlueAid.Available(bot))
            {
                return false;
            }
            return bot.Class is BotClass.Mage or BotClass.Healer or BotClass.TreasureHunter ||
                   bot.Behavior is AdventurerBehavior { SpellcasterMode: true } ||
                   AdventurerBehavior.IsMageHybrid(bot);
        }

        private static Care Needed(bool poisoned, int hits, int max, int mana, double magery)
        {
            if (poisoned)
            {
                return mana >= 6 ? Care.Cure : Care.None;
            }
            if (max <= 0 || hits >= max * 0.65 || mana < 4)
            {
                return Care.None;
            }
            return hits < max * 0.40 && mana >= 11 && magery >= 65 ? Care.GreaterHeal : Care.Heal;
        }

        private static bool InReach(PlayerBot bot, Mobile patient) =>
            bot != patient && patient != null && patient.Map == bot.Map &&
            (bot.Behavior is PKBehavior
                ? patient is PlayerBot red && red.Alive && !red.Deleted && !red.Blessed &&
                  !red.LoggingOut && RedTerritory.IsRed(red) && !RedTerritory.IsUnderGuards(red)
                : BotGrayWatch.Blue(bot) && BotGrayWatch.Blue(patient)) &&
            bot.InRange(patient.Location, Core.T2A ? 10 : 12) && bot.CanSee(patient) &&
            bot.InLOS(patient) && bot.CanBeBeneficial(patient, false);

        internal static bool Monster(Mobile m) =>
            m is BaseCreature { Alive: true, Deleted: false, ControlMaster: null, Summoned: false };

        private static (Mobile patient, Care care) Choose(PlayerBot bot)
        {
            Mobile best = null;
            var care = Care.None;
            double bestScore = -1;
            var pk = bot.Behavior as PKBehavior;

            void Consider(Mobile patient, bool priority)
            {
                if (patient == null || patient == bot || patient == best || !patient.Player ||
                    _patients.Contains(patient))
                {
                    return;
                }
                var need = Needed(patient.Poisoned, patient.Hits, patient.HitsMax,
                                  bot.Mana, bot.Skills[SkillName.Magery].Base);
                if (need == Care.None || !InReach(bot, patient))
                {
                    return;
                }
                // Gang or party first, then poison, then lowest health fraction.
                double score = (priority ? 4 : 0) + (patient.Poisoned ? 2 : 0) +
                               1.0 - (double)patient.Hits / Math.Max(1, patient.HitsMax);
                if (score > bestScore)
                {
                    bestScore = score;
                    best = patient;
                    care = need;
                }
            }

            foreach (var m in bot.GetMobilesInRange(Core.GlobalUpdateRange))
            {
                if (m == bot || m.Deleted || !m.Alive)
                {
                    continue;
                }
                if (m.Combatant == bot && (m.Player || Monster(m)))
                {
                    return default;
                }
                if (pk == null)
                {
                    var patient = BlueAid.Patient(bot, m, out bool party);
                    Consider(patient, party);
                }
                else if (BotGrayWatch.Blue(m) && bot.CanSee(m))
                {
                    Consider(m.Combatant, pk.GangMate(m.Combatant));
                    // A blue mage may drop its target before spell damage lands.
                    foreach (var hit in m.Aggressed)
                    {
                        if (Core.Now - hit.LastCombatTime <= TimeSpan.FromSeconds(5))
                        {
                            Consider(hit.Defender, pk.GangMate(hit.Defender));
                        }
                    }
                }
            }
            return (best, care);
        }

        internal static bool TryHelp(PlayerBot bot)
        {
            if (Busy(bot))
            {
                return true;
            }
            if (_recovering.Contains(bot) || !Available(bot))
            {
                return false;
            }
            var (patient, care) = Choose(bot);
            if (patient == null || !Begin(bot, patient, care))
            {
                return false;
            }
            _helping.Add(bot);
            _patients.Add(patient);
            return true;
        }

        private static bool Begin(PlayerBot bot, Mobile patient, Care care)
        {
            var spell = StartCareSpell(bot, care);
            if (spell == null)
            {
                return false;
            }
            Timer.DelayCall(spell.GetCastDelay() + TimeSpan.FromMilliseconds(50),
                () => Resolve(bot, patient, spell));
            return true;
        }

        // Self-care shares spell selection and supplies with ally care. It
        // never reserves a patient or replaces the caster's combat target.
        internal static Spell StartSelfCare(PlayerBot bot, bool inSwingRange)
        {
            var care = Needed(bot.Poisoned, bot.Hits, bot.HitsMax, bot.Mana, bot.Skills[SkillName.Magery].Base);
            if (care == Care.None || (inSwingRange && care == Care.Cure))
            {
                return null;
            }
            // Only first-circle Heal can reliably finish under melee pressure.
            return StartCareSpell(bot, inSwingRange ? Care.Heal : care);
        }

        private static Spell StartCareSpell(PlayerBot bot, Care care)
        {
            Spell spell = care switch
            {
                Care.Cure => new CureSpell(bot),
                Care.GreaterHeal => new GreaterHealSpell(bot),
                _ => new HealSpell(bot)
            };
            // The engine normally checks reagents at the end of the cast.
            // Don't spend the opening of a fight on a known failed cast.
            if (care == Care.GreaterHeal && !Supplied(bot, spell))
            {
                spell = new HealSpell(bot);
            }
            return Supplied(bot, spell) && spell.Cast() ? spell : null;
        }

        // ---- Something to fight with -------------------------------------
        // The engine only looks for reagents once a spell is finished, so a
        // caster without any chants on and on and nothing ever lands.
        private static readonly Dictionary<string, SpellInfo> _spells = new();

        internal static bool Supplied(PlayerBot bot, string spellName)
        {
            if (!_spells.TryGetValue(spellName, out var info))
            {
                _spells[spellName] = info = AdventurerBehavior.CreateSpell(spellName, bot)?.Info;
            }
            return info != null && Supplied(bot, info);
        }

        internal static bool CanAttackWithMagic(PlayerBot bot)
        {
            double magery = bot.Skills[SkillName.Magery].Base;
            return magery >= 50 && Supplied(bot, "Server.Spells.Third.FireballSpell") ||
                magery >= 55 && Supplied(bot, "Server.Spells.Fourth.LightningSpell") ||
                magery >= 80 && (Supplied(bot, "Server.Spells.Sixth.EnergyBoltSpell") ||
                                 Supplied(bot, "Server.Spells.Sixth.ExplosionSpell"));
        }

        // The weapon in hand, or the one it would draw: casting pockets it.
        internal static BaseWeapon Weapon(PlayerBot bot)
        {
            var held = bot.FindItemOnLayer(Layer.TwoHanded) as BaseWeapon ??
                       bot.FindItemOnLayer(Layer.OneHanded) as BaseWeapon;
            if (held != null || bot.Backpack == null)
            {
                return held;
            }
            foreach (var item in bot.Backpack.Items)
            {
                if (item is BaseWeapon w && w.Skill != SkillName.Wrestling &&
                    bot.Skills[w.Skill].Base >= BotSkillTemplates.TankWeaponSkillMin)
                {
                    return w;
                }
            }
            return null;
        }

        // Casting pockets the weapon but leaves the spellbook in hand. A
        // two-handed weapon will not go on past the book, and even with both
        // in hand the engine looks at the book first and swings bare fists.
        internal static void Draw(PlayerBot bot, BaseWeapon weapon)
        {
            if (weapon.Layer == Layer.TwoHanded && bot.FindItemOnLayer(Layer.OneHanded) is Spellbook book)
            {
                bot.PlaceInBackpack(book);
            }
            if (weapon.Parent != bot)
            {
                bot.EquipItem(weapon);
            }
        }

        // A bow is only a weapon with something to shoot.
        internal static bool Usable(PlayerBot bot, BaseWeapon weapon) =>
            weapon != null && (weapon is not BaseRanged bow || bot.Backpack?.GetAmount(bow.AmmoType) > 0);

        internal static bool Armed(PlayerBot bot) =>
            Usable(bot, Weapon(bot)) || CanAttackWithMagic(bot);

        private static bool Supplied(PlayerBot bot, Spell spell) => Supplied(bot, spell.Info);

        private static bool Supplied(PlayerBot bot, SpellInfo spell)
        {
            var pack = bot.Backpack;
            if (pack == null)
            {
                return false;
            }
            for (int i = 0; i < spell.Reagents.Length; i++)
            {
                if (pack.GetAmount(spell.Reagents[i]) < spell.Amounts[i])
                {
                    return false;
                }
            }
            return true;
        }

        private static void Resolve(PlayerBot bot, Mobile patient, Spell spell)
        {
            bool followUp = false;
            try
            {
                if (bot.Spell != spell || bot.Target is not SpellTarget<Mobile> cursor ||
                    !ReferenceEquals(cursor.Spell, spell))
                {
                    return;
                }
                if (!bot.Alive || bot.Deleted || bot.LoggingOut || bot.Combatant != null ||
                    (bot.Behavior is PKBehavior pk && !pk.FreeToAid(bot)) ||
                    !InReach(bot, patient) || patient.Poisoned != (spell is CureSpell) ||
                    (!patient.Poisoned && patient.Hits >= patient.HitsMax))
                {
                    Server.Targeting.Target.Cancel(bot);
                    return;
                }
                cursor.Invoke(bot, patient);
                // Only a successful cure gets a second cast. Recheck that the
                // caster is still free after the normal spell recovery delay.
                if (spell is CureSpell && !patient.Poisoned && patient.Hits < patient.HitsMax * 0.65)
                {
                    var delay = Math.Max(0L, bot.NextSpellTime - Core.TickCount) + 25;
                    Timer.DelayCall(TimeSpan.FromMilliseconds(delay), () => AfterCure(bot, patient));
                    followUp = true;
                }
            }
            finally
            {
                if (!followUp)
                {
                    Release(bot, patient);
                }
            }
        }

        private static void AfterCure(PlayerBot bot, Mobile patient)
        {
            bool started = false;
            try
            {
                if (Available(bot) && InReach(bot, patient) && !patient.Poisoned)
                {
                    var need = Needed(false, patient.Hits, patient.HitsMax, bot.Mana, bot.Skills[SkillName.Magery].Base);
                    started = need != Care.None && Begin(bot, patient, need);
                }
            }
            finally
            {
                if (!started)
                {
                    Release(bot, patient);
                }
            }
        }

        private static void Release(PlayerBot bot, Mobile patient)
        {
            _helping.Remove(bot);
            _patients.Remove(patient);
            // Let normal combat selection run before another support cycle.
            _recovering.Add(bot);
            Timer.DelayCall(TimeSpan.FromSeconds(4), () => _recovering.Remove(bot));
        }
    }
}
