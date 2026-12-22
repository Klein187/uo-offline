# Terrain surveys and walk zones

The terrain layer comes from ModernUO's Felucca movement survey. It does not use the waypoint graph. The graph still supplies long-distance travel plans. Roads cost 0.7 per tile and terrain costs 1.0, so travel can favor a road when one is available. A terrain zone alone does not qualify a site for a bot house.

## Drawing a new layer

Use an isolated server copy with a separate save, Data directory and localhost port. Start with the original drawings and destination polygons. Retain dungeon ledges and any manual edits. To regenerate a layer, use the saved input from before that layer was generated. The tool only adds polygons to uncovered ground. Never strip terrain tags indiscriminately because editors can use them too.

Run from the repository root with Python, NumPy and SciPy. Players need none of these packages. Keep the server running for the first command. Use a fresh output path each time. Do not request other map strips at the same time.

```powershell
python tools/map/draw_routes.py --live "$dist/Data/Live" --atlas survey.npy
python tools/map/draw_routes.py --atlas survey.npy --source original.json --output proposed.json
python tools/map/check_routes.py --atlas survey.npy --source original.json --proposed proposed.json
```

The survey samples one standing height per tile. The generator groups ground in four-tile cells, follows connected outlines, and splits them at most every 96 tiles for the server's local searches. Small obstacles can lie inside an outline. ModernUO still checks every step, including trees, cliffs, walls and doors. At overlaps, manual drawings take priority. A blocked tile on the survey date can become available later if an obstruction disappears.

## Testing a batch

1. Check that the original records are unchanged. The checker also measures coverage more than 64 tiles from every waypoint and fails if any surveyed tile is uncovered.
2. Load the proposed file in the test server. Allow for the first mesh build. Inspect the zone count, crossings, isolated zones and split ground in the log. A small island may legitimately have no land link. A link alone does not establish travel between every point.
3. Check the same known waypoint pairs before and after loading the new shapes. Check dungeon transitions separately with the pad audit.
4. Exercise strict ZoneFollower walks across borders away from the waypoint graph. Run the bots at timed intervals after startup. Tight loops in a single game tick do not advance the retry timer. Record the start, destination, last position and steps outside the mesh.
5. For town checks, write a unique token and stops such as `83 Bank 131 | Minoc Weaponer | Bank 131` to Data/Live/meshtrip_request.txt. Wait for a terminal result with the same token in meshtrip_ack.json. A missing free bot means the trip did not start.

## Dungeon transitions

The [latest crossing map](dungeon-recheck.html) opens on the 22 previously unverified triggers. [Individual results](dungeon-recheck.csv) pair the original and new coordinates. The full survey went from 403 to 411 verified tiles out of 425. The separate waypoint run passed 107 of 108 routes. These sets overlap.

- Hythloth's east stair moved from the blockers at X 5920 to the tread at X 5922, Z 6. The three returns land at X 5923, Z 1. The west stair stays at X 5919.
- Khaldun's three western exits moved one tile west to X 5399. Both matching entrances passed. The three decoration copies at X 5403 are still behind solid terrain. The two glowing runes and their triggers moved down to the corridor floor.
- Four offshore tiles are near Serpent Pillars. Both directions on each pair passed a separate trial with a small boat and rider. The incorrect word had no effect. The correct word carried both into the corresponding destination rectangle. The four offshore tiles remain unverified on foot.
- Seven links depend on absent terrain. Three lead to missing landings and four begin in empty space. No new floors or alternate shortcuts were added.

The earlier [interactive dungeon map](dungeon-crossings.html) and [before and after positions](dungeon-crossings.csv) cover 108 local approaches and a separate survey of 425 Felucca triggers. The two sets overlap. The survey includes parallel tiles, Lost Lands links, one skill gate and two speech gates. Select **World tiles** to inspect individual triggers. **Approach** and **Landing** zoom to the two ends of a trip.

Each local test places a PlayerBot on a standable tile near the linked waypoint in an isolated world. It walks up to 50 steps, checks the relocation and exact XYZ, then attempts a real step off onto a non-trigger tile. The test advances movement calls directly. It does not simulate the journey to the waypoint, the full behavior timer or combat. The tile survey tries adjacent floors at multiple heights and tests speech gates from inside their configured range.

DungeonPadFollower handles the final steps for entrances, crawler stairs and ghost stair approaches. It plans around other triggers and checks the height of the floor against the target item. The Shame level 3 platform and Fire's second exit passage have standalone waypoint anchors. They have no walking edges through the separating terrain. The Shame test starts on the platform and does not establish access to it from the surrounding room.

Run `[AuditPads` as a game master after world setup. For a headless test write a fresh numeric token to `Data/Live/padaudit_request.txt` and check for that token in `Data/Live/padaudit_report.json`. The probe steps from an adjacent, standable tile and checks the exact landing including height. Entrances use traveler arrivals. Interior stairs use the crawler's destination tile. These checks do not measure the approach from a distant waypoint.

The earlier [route results](dungeon-teleports.csv) and [physical survey](teleporter-survey.csv) are historical snapshots. The survey includes Felucca teleporters with either endpoint at X ≥ 5000, including unrelated travel links. A tile without a verified step can be part of a wider strip, blocked by scenery, or inaccessible from a non-pad neighbor.

Fire's short two-way crossing changes height by 26 units. Test each direction as a teleport. A walking path across the height gap is not expected. Hythloth's stock stair at (6040, 194) triggers at Z 16. Startup and First Time Setup correct the buried Z 12 pair only when the original endpoints match.

The separate Hythloth level 3 branch at (6026, 197, 25) lands at (6987, 805, 24). On the tested map the bot cannot step off that landing. The audit retains the record and reports the failure. The bot selector skips that target for both exploration and exit decisions. PlayerBot also refuses accidental steps onto both stock tiles leading there and the unsupported link from (5304, 676, -20) to (7109, 1097, 18). DungeonPadFix also disables these three stock items for everyone when the target is blank land tile 580 and the surrounding 3 by 3 area has no usable floor within 16 Z units. The inactive state persists in world saves. An inactive finding for that branch is expected. If a future map supplies the missing landings, verify walk-off and return access before reactivating those items and reviewing the exclusions in `DungeonRegistry.IsBlockedLanding` and `PlayerBot.StepsOntoUnwantedPad`.
