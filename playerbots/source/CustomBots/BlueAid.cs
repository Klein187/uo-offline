using Server.Engines.PartySystem;

namespace Server.CustomBots
{
    internal static class BlueAid
    {
        internal static bool Available(PlayerBot bot) =>
            BotGrayWatch.Blue(bot) && bot.Behavior is not DuelistBehavior &&
            bot.Behavior is (AdventurerBehavior or TravelerBehavior or VisitorBehavior or GathererBehavior) &&
            (bot.Behavior is not AdventurerBehavior adv || adv.FreeToAid(bot));

        private static bool PartyMate(PlayerBot bot, Mobile patient) =>
            (bot.Party is Party party && patient.Party == party) ||
            (patient is PlayerBot mate && BotPartyManager.PartyOf(bot) is { } team &&
             BotPartyManager.PartyOf(mate) == team);

        internal static Mobile Patient(PlayerBot bot, Mobile m, out bool party)
        {
            bool redAttack = m.Murderer && BotGrayWatch.FairGame(m) && bot.CanSee(m);
            Mobile patient = null;
            if (redAttack)
            {
                patient = BotGrayWatch.BlueVictim(m);
            }
            else if (CombatAid.Monster(m))
            {
                patient = m.Combatant;
            }
            else if (m.Player && (CombatAid.Monster(m.Combatant) || m.Combatant is { Murderer: true }))
            {
                patient = m;
            }
            party = patient != null && patient.Player && PartyMate(bot, patient);
            return party || redAttack ? patient : null;
        }
    }
}
