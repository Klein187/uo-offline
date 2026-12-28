// =========================================================================
// PlayerBotSpawner.cs — Spawner subclass that creates PlayerBots and
// configures their behavior.
//
// Inherits from Spawner (not BaseSpawner directly) because Spawner is the
// concrete class that implements the abstract SpawnBounds property. Behavior
// assignment happens via PlayerBot.OnAfterSpawn() reading this.BehaviorName.
//
// Serialization uses ModernUO's source generator. The "partial" keyword is
// required for the generator to emit Serialize/Deserialize methods.
// =========================================================================

using System;
using System.Collections.Generic;
using ModernUO.Serialization;
using Server;
using Server.Engines.Spawners;

namespace Server.CustomBots
{
    [SerializationGenerator(0)]
    public partial class PlayerBotSpawner : Spawner
    {
        // Which behavior the bots this spawner creates should have.
        // Stored as a string (looked up via BehaviorRegistry at spawn
        // time) so renaming a behavior class doesn't break old saves.
        [SerializableField(0)]
        [SerializedCommandProperty(AccessLevel.GameMaster)]
        private string _behaviorName = "Idle";

        // ---------------- Constructors ----------------

        // Default constructor required by the source generator and the
        // [add command. Sets PlayerBot as the spawned type.
        [Constructible(AccessLevel.GameMaster)]
        public PlayerBotSpawner() : base("PlayerBot")
        {
            Name = "PlayerBot Spawner";
        }

        // Convenience constructor used by [GenerateBots.
        [Constructible(AccessLevel.GameMaster)]
        public PlayerBotSpawner(
            string behaviorName,
            int amount,
            TimeSpan minDelay,
            TimeSpan maxDelay
        ) : base(
            amount,
            minDelay,
            maxDelay,
            team: 0,
            spawnBounds: default,
            spawnedNames: "PlayerBot"
        )
        {
            _behaviorName = behaviorName ?? "Idle";
            Name = $"PlayerBot Spawner ({_behaviorName})";
        }

        // ---------------- Session-curve gate ----------------

        // Every refill asks the session layer first. This is how the
        // daily population curve shapes the way UP: after the 5am trough,
        // spawners are allowed to backfill only as the curve target
        // climbs through the morning.
        //
        // PK spawners are EXEMPT: PKs are a separate outlaw population
        // (see GeneratePKsCommand), not part of the town login fiction —
        // gating them meant a world sitting at its curve target silently
        // spawned zero PKs. Fixed-role spawners are exempt too (see the
        // override): fixtures are furniture, not sessions — the bank
        // crowd exists at 5am like it exists at noon.
        protected virtual bool CurveGated => true;

        public override void Spawn()
        {
            if (CurveGated && _behaviorName != "PK" && !BotSessionManager.AllowSpawn())
            {
                return;
            }
            base.Spawn();
        }

        // Boot. A town crowd is replaced by a new one. A red crew is the
        // same crew as before, topped up where somebody is missing.
        public void Refresh()
        {
            if (_behaviorName != "PK")
            {
                Respawn();
                return;
            }
            Defrag();
            foreach (var member in new List<ISpawnable>(Spawned.Keys))
            {
                if (member is PlayerBot bot)
                {
                    BotRegulars.ReturnToCrew(bot);
                }
            }
            for (int i = Spawned.Count; i < Count; i++)
            {
                Spawn();
            }
            DoTimer();
        }
    }
}
