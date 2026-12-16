// =========================================================================
// EraFollowers.cs — a T2A-sized follower limit for players.
//
// Stock ModernUO gives every character five follower slots, whatever the
// era. That is the Age of Shadows rule. In T2A a tamer could keep as many
// pets as it could control and feed, and the stables full of dragons and
// the tamers walking a dozen pets down the road were part of the game.
//
// T2A had no limit at all. An unlimited count would let one character
// fill the server with pets, so the limit is set high instead: 30 slots.
// That is ten dragons, or thirty horses. Taming, the stables, buying an
// animal and the summoning spells all read this one number, so the new
// limit covers summons too.
//
// It is stored on each character in the save, so it is set again every
// time a player logs in. A new character gets it on its first login, and
// an old one is raised the next time it logs in. Bots keep the stock five:
// their pet systems keep their own small counts and never need more.
//
// To change the limit, change PlayerFollowersMax and rebuild. Set it to 5
// for the stock AoS rule. Players who already have more followers than the
// new limit keep them, but cannot tame or claim more until they are under it.
// =========================================================================

using ModernUO.CodeGeneratedEvents;
using Server.Mobiles;

namespace Server.CustomBots
{
    public static class EraFollowers
    {
        public const int PlayerFollowersMax = 30;

        [OnEvent(nameof(PlayerMobile.PlayerLoginEvent))]
        public static void OnLogin(PlayerMobile pm)
        {
            if (pm == null || pm is PlayerBot || pm.FollowersMax == PlayerFollowersMax)
            {
                return;
            }

            pm.FollowersMax = PlayerFollowersMax;
        }
    }
}
