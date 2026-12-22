// =========================================================================
// BotPadAudit.cs — functional audit of every dungeon teleporter record.
//
// The nav audit validates COORDINATES against teleporters.json; this one
// validates REALITY: for each DungeonEntrance / DungeonDescend /
// DungeonAscend destination it
//   1. looks for a real, ACTIVE Teleporter item at the arrival tile
//      (records generated from teleporters.json entries that never became
//      in-world items are the "ascend to nowhere" phantoms);
//   2. cross-checks the item's PointDest against the record's Target;
//   3. walks a hidden Player-flagged probe onto the pad and confirms the
//      probe actually teleports, and lands where the record claims.
//
// Output: console lines + Data/Live/padaudit_report.json.
// Run via [AuditPads (GameMaster) or the padaudit_request.txt token.
// =========================================================================

using System;
using System.Collections.Generic;
using Server;
using Server.Commands;
using Server.Items;
using Server.Mobiles;

namespace Server.CustomBots
{
    public static class BotPadAudit
    {
        public static void Configure()
        {
            CommandSystem.Register("AuditPads", AccessLevel.GameMaster, OnCommand);
        }

        private static void OnCommand(CommandEventArgs e)
        {
            var findings = Run();
            e.Mobile.SendMessage($"Pad audit: {findings.Count} finding(s) — see console/report.");
        }

        public static List<string> Run()
        {
            var findings = new List<string>();
            var map = Map.Felucca;
            int checked_ = 0, fired = 0;

            // One probe for the whole run. A bare hidden PlayerMobile with
            // the Player flag passes Teleporter.CanTeleport exactly like a
            // PlayerBot does, without waking any bot systems.
            var probe = new PlayerMobile
            {
                Name = "pad probe",
                Body = 0x190,
                Hidden = true,
                Blessed = true,
                Player = true,
            };

            try
            {
                foreach (var d in DestinationCatalog.All)
                {
                    if (d.Type != DestinationType.DungeonEntrance &&
                        d.Type != DestinationType.DungeonDescend &&
                        d.Type != DestinationType.DungeonAscend)
                    {
                        continue;
                    }

                    // Crawlers steer at Location. Only entrances use the traveler's
                    // arrival spots. Check each configured entrance deterministically.
                    if (d.Type == DestinationType.DungeonEntrance && d.Arrivals.Count > 0)
                    {
                        foreach (var spot in d.Arrivals)
                        {
                            Check(d, spot.Point);
                        }
                    }
                    else
                    {
                        Check(d, d.Type == DestinationType.DungeonEntrance
                            ? d.ArrivalPoint ?? d.Location : d.Location);
                    }
                }
            }
            finally
            {
                probe.Delete();
            }

            void Check(BotDestination d, Point3D pad)
            {
                checked_++;
                Teleporter tele = null;
                foreach (var item in map.GetItemsInRange<Teleporter>(pad, 0))
                {
                    if (item.Location != pad) continue;
                    if (tele != null)
                    {
                        findings.Add($"DUPLICATE: '{d.Name}' at {pad}");
                        return;
                    }
                    tele = item;
                }

                if (tele == null || !tele.Active)
                {
                    findings.Add($"{(tele == null ? "NO ITEM" : "INACTIVE")}: '{d.Name}' at {pad}");
                    return;
                }
                if (tele.GetType() != typeof(Teleporter) || tele.Delay != TimeSpan.Zero ||
                    (tele.MapDest != null && tele.MapDest != Map.Internal && tele.MapDest != map))
                {
                    findings.Add($"SPECIAL PAD: '{d.Name}' at {pad} requires separate testing");
                    return;
                }
                if (d.Target != tele.PointDest)
                {
                    findings.Add($"DEST MISMATCH: '{d.Name}' at {pad} sends to {tele.PointDest}, expected {d.Target}");
                }

                bool anyStart = false;
                foreach (var start in StepOffTiles(map, tele))
                {
                    if (start == tele.PointDest) continue;
                    anyStart = true;
                    probe.MoveToWorld(start, map);
                    var dir = probe.GetDirectionTo(pad);
                    probe.Direction = dir;
                    probe.Move(dir);
                    if (probe.Map == map && probe.Location == tele.PointDest)
                    {
                        fired++;
                        if (!HasExit(probe, map))
                        {
                            string status = DungeonRegistry.IsBlockedLanding(d) ? "excluded from bot routes" : "check landing";
                            findings.Add($"NO WALK-OFF: '{d.Name}' at {tele.PointDest} ({status})");
                        }
                        return;
                    }
                }
                findings.Add($"{(anyStart ? "PAD UNUSABLE" : "NO APPROACH")}: '{d.Name}' at {pad}");
            }

            Console.WriteLine($"[AuditPads] {checked_} records checked, {fired} pads fired, " +
                              $"{findings.Count} finding(s)");
            foreach (var f in findings)
            {
                Console.WriteLine($"[AuditPads] {f}");
            }
            return findings;
        }

        private static bool HasExit(PlayerMobile probe, Map map)
        {
            for (int i = 0; i < 8; i++)
            {
                var direction = (Direction)i;
                if (!Server.Movement.Movement.CheckMovement(probe, direction, out int z)) continue;
                int x = probe.X, y = probe.Y;
                Server.Movement.Movement.Offset(direction, ref x, ref y);
                bool anotherPad = false;
                foreach (var pad in map.GetItemsInRange<Teleporter>(new Point3D(x, y, z), 0))
                {
                    if (pad.Active && (pad.Z == z || pad.Z + pad.ItemData.Height > z && z + 15 > pad.Z))
                    {
                        anotherPad = true;
                        break;
                    }
                }
                if (!anotherPad) return true;
            }
            return false;
        }

        // A single step must actually enter the tested tile. Sloped statics
        // can have arbitrary elevations, including multiple floors at one XY.
        private static IEnumerable<Point3D> StepOffTiles(Map map, Teleporter tele)
        {
            for (int dx = -1; dx <= 1; dx++)
            for (int dy = -1; dy <= 1; dy++)
            {
                if (dx == 0 && dy == 0) continue;
                int x = tele.X + dx, y = tele.Y + dy;
                for (int offset = 0; offset <= 50; offset++)
                {
                    int z = tele.Z + (offset % 2 == 0 ? offset / 2 : -(offset + 1) / 2);
                    // This is a floor test. A creature occupying the only
                    // approach must not hide it from the probe. The step
                    // onto the pad still uses normal movement checks.
                    if (!map.CanFit(x, y, z, 16, checkMobiles: false)) continue;
                    var point = new Point3D(x, y, z);
                    bool onPad = false;
                    foreach (var other in map.GetItemsInRange<Teleporter>(point, 0))
                    {
                        if (other.Active && Math.Abs(other.Z - z) < 4)
                        {
                            onPad = true;
                            break;
                        }
                    }
                    if (!onPad) yield return point;
                }
            }
        }
    }
}
