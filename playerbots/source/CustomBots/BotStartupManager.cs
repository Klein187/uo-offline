// =========================================================================
// BotStartupManager.cs — rebuilds the bot population when the world loads.
//
// WHY THIS EXISTS
// ---------------
// PlayerBot extends PlayerMobile. ModernUO's world save persists player
// characters via their ACCOUNT, not as free-standing world mobiles — so
// accountless PlayerBots are NOT written to the world save and do NOT
// survive a restart. (This is why bots "vanished": the save genuinely
// never contained them.)
//
// The fix: treat bots as TRANSIENT. What persists is the PlayerBotSpawner
// items (those are Items, saved correctly in Items.bin). On every server
// startup, after the world has loaded, this manager's Initialize() hook:
//
//   1. PURGES any stale PlayerBots that somehow came through the load
//      (orphans on Map.Internal, half-states) so nothing accumulates.
//   2. RESPAWNS every PlayerBotSpawner so the live bot population is
//      rebuilt immediately — instead of waiting up to 15 minutes for each
//      spawner's natural timer tick.
//
// Net effect: bots are always present after a restart, the world feels
// populated, and there's no orphan accumulation in the save file.
// =========================================================================

using System;
using System.Collections.Generic;
using Server;

namespace Server.CustomBots
{
    public static class BotStartupManager
    {
        // ModernUO calls static Configure() methods BEFORE the world loads
        // and static Initialize() methods AFTER it has loaded. We need the
        // post-load hook — the spawners and any stale bots only exist once
        // the world is in memory — so the work goes in Initialize().
        //
        // (Configure() is intentionally empty/absent here; using it would
        // run before the world exists and find nothing.)
        private static readonly bool LegacyStartupEnabled = true;

        public static void Initialize()
        {
            int purged = PurgeStaleBots();

            // Stage Manager population has replaced the legacy physical-bot
            // world: no spawner respawn, no 43s field build, no HPA build.
            // Flip to true to bring the old system back.
            if (!LegacyStartupEnabled)
            {
                Console.WriteLine($"[BotStartupManager] purged {purged} stale bot(s); " +
                    "legacy startup skipped (Stage Manager active).");
                return;
            }

            // The pirate town has no watch. Asserted before any bot rolls a
            // destination, because who may go where is built on it.
            RedTerritory.EnsureUnguarded();

            // Synthetic wilderness gather spots must exist before any
            // gatherer bot rolls its first destination. (Idempotent;
            // GatherSpots.Initialize also runs it, order unspecified.)
            GatherSpots.EnsureRegistered();

            // If the world has no spawners at all, lay down the default
            // set so it isn't empty. (No-op if spawners already exist.)
            GenerateBotsCommand.EnsurePopulation();

            // Force every spawner to fill its bot population now, rather
            // than waiting up to 15 minutes for its natural timer tick.
            // Reds look up their hunting ground the moment they appear.
            PKSpawnData.Load();
            int spawners = RespawnAllSpawners();

            // Build local approach fields for every destination, so the
            // Traveler can walk bots into destination tiles without the
            // waypoint-drift code. Reads DestinationCatalog (loaded in the
            // pre-load Configure() pass, before this Initialize()).
            var (fieldsBuilt, fieldTiles, fieldMs) = DestinationFieldCache.BuildAll();
            Console.WriteLine(
                $"[BotStartupManager] Built {fieldsBuilt} approach field(s), " +
                $"{fieldTiles:n0} tiles, in {fieldMs:0} ms.");
            // HPA load disabled — waypoint Traveler doesn't use it; loading the
            // 60k-node graph only cost RAM. Re-enable if HPA routing returns.
            // Console.WriteLine("[BotStartupManager] " + HpaGraph.EnsureBuilt(Map.Felucca));


        }

        // -------------------------------------------------------------------
        // Remove any PlayerBot still in the world at load time. Bots don't
        // persist by design; any that appear in a fresh load are stale
        // remnants and must be cleared so they don't accumulate.
        // -------------------------------------------------------------------
        private static int PurgeStaleBots()
        {
            var stale = new List<PlayerBot>();
            int kept = 0;
            foreach (var m in World.Mobiles.Values)
            {
                if (m is not PlayerBot bot || bot.Deleted)
                {
                    continue;
                }
                // Members of a player's guild stay. They are the one kind
                // of bot that is meant to be there after a restart.
                if (bot.IsPermanent)
                {
                    BringBackOnline(bot);
                    kept++;
                    continue;
                }
                // Regulars stay logged out until the session manager
                // brings them back over the next minutes.
                if (bot.Regular)
                {
                    BotRegulars.AdoptAtBoot(bot);
                    kept++;
                    continue;
                }
                // Reds keep their place in their crew. RespawnAllSpawners
                // puts them back in the world.
                if (BotRegulars.InCrew(bot))
                {
                    kept++;
                    continue;
                }
                stale.Add(bot);
            }
            foreach (var bot in stale)
            {
                try { bot.Delete(); } catch { }
            }
            if (kept > 0)
            {
                Console.WriteLine($"[Startup] kept {kept} guild-bound bot(s), regular(s) and red(s) through the purge");
            }
            return stale.Count;
        }

        // The engine parks every player character on the internal map when
        // the world loads (Mobile.Deserialize stores LogoutLocation/LogoutMap)
        // and puts it back when that player logs in. A bot never logs in, so
        // a kept guild bot sat on the internal map for good, skipped by every
        // tick manager. This is that login: put it back where it logged out.
        private static void BringBackOnline(PlayerBot bot)
        {
            if (bot.Map != null && bot.Map != Map.Internal)
            {
                return;
            }

            var map = bot.LogoutMap;
            var loc = bot.LogoutLocation;
            if (map == null || map == Map.Internal || loc == Point3D.Zero)
            {
                // No logout spot on record: Britain bank steps.
                map = Map.Felucca;
                loc = new Point3D(1434, 1699, map.GetAverageZ(1434, 1699));
            }

            bot.LoggingOut = false;
            bot.SessionEndsAt = DateTime.MinValue;
            bot.MoveToWorld(loc, map);
            Console.WriteLine($"[Startup] {bot.Name} logged back in at {loc} ({map})");
        }

        // -------------------------------------------------------------------
        // Find every PlayerBotSpawner and force an immediate Respawn() so
        // the bot population is rebuilt now, not on the spawner's next
        // natural timer tick (which can be up to 15 minutes away).
        //
        // Stops once the live bot count reaches BotPopulation.StartupCap —
        // a runaway brake that sits ABOVE the configured target, so it
        // never limits a legitimate population, only catches a genuine
        // spawner-pile runaway.
        // -------------------------------------------------------------------
        private static int RespawnAllSpawners()
        {
            var spawners = new List<PlayerBotSpawner>();
            foreach (var item in World.Items.Values)
            {
                if (item is PlayerBotSpawner sp && !sp.Deleted)
                    spawners.Add(sp);
            }

            int cap = BotPopulation.StartupCap;
            int respawned = 0;
            foreach (var sp in spawners)
            {
                if (CountBots() >= cap)
                {
                    Console.WriteLine(
                        $"[BotStartupManager] runaway brake hit ({cap} bots) — " +
                        $"skipping {spawners.Count - respawned} remaining spawner(s). " +
                        $"You likely have stacked spawners; use [ClearSpawners then " +
                        $"[GenerateBots for a clean set.");
                    break;
                }
                try
                {
                    sp.Refresh();
                    respawned++;
                }
                catch (Exception ex)
                {
                    Console.WriteLine(
                        $"[BotStartupManager] respawn failed for spawner " +
                        $"{sp.Serial}: {ex.Message}");
                }
            }
            return respawned;
        }

        // Count live PlayerBots in the world.
        private static int CountBots()
        {
            int n = 0;
            foreach (var m in World.Mobiles.Values)
            {
                // Logged-out regulars wait on the internal map; they are
                // not in the world.
                if (m is PlayerBot bot && !bot.Deleted && bot.Map != Map.Internal)
                    n++;
            }
            return n;
        }
    }
}
