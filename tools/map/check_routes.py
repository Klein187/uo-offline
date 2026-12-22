"""Check an appended terrain layer against a shard's surveyed tiles."""
import argparse
import json
from pathlib import Path

import numpy as np

from draw_routes import CELL, ROOT, SHAPE, SIDE, paint, raster, read_inputs


def check(original, proposed, destinations, atlas, waypoints):
    if proposed[:len(original)] != original:
        raise ValueError("An existing drawing changed")
    names = set()
    for row in proposed:
        name = row["Name"].casefold()
        if name in names:
            raise ValueError(f"Duplicate zone name {name}")
        names.add(name)
    covered = raster(original, destinations)
    surveyed = atlas != 0
    before = np.count_nonzero(covered & surveyed)
    for row in proposed[len(original):]:
        points = row["Points"]
        name = row["Name"]
        if row["Kind"] != "Walk" or row["Tag"] != "terrain":
            raise ValueError(f"Unexpected addition {name}")
        if len(points) < 4 or len(set(map(tuple, points))) != len(points):
            raise ValueError(f"Invalid boundary {name}")
        x, y = map(min, zip(*points))
        u, v = map(max, zip(*points))
        if not (0 <= x < u <= SHAPE[1] and 0 <= y < v <= SHAPE[0]):
            raise ValueError(f"Outside map {name}")
        if max(u-x, v-y) > CELL*SIDE:
            raise ValueError(f"Excessive flood size {name}")
        mask = np.zeros((v-y, u-x), bool)
        paint(mask, [[a-x, b-y] for a,b in points])
        if not (mask & surveyed[y:v, x:u]).any():
            raise ValueError(f"No surveyed ground in {name}")
        covered[y:v, x:u] |= mask

    # Waypoints are used only to report coverage away from known routes.
    remote = np.ones_like(surveyed)
    for wp in waypoints:
        x, y = wp["X"], wp["Y"]
        remote[max(0,y-64):y+65, max(0,x-64):x+65] = False
    count = np.count_nonzero
    print("Previously covered", before)
    for label, tiles in (("All surveyed", surveyed), ("Over 64 tiles from waypoints", surveyed & remote)):
        print(label, count(covered & tiles), "of", count(tiles))
    missing = surveyed & ~covered
    if missing.any():
        y, x = np.unravel_index(missing.argmax(), SHAPE)
        raise ValueError(f"Uncovered ground at ({x}, {y})")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    for option in ("source", "proposed", "atlas"):
        parser.add_argument("--" + option, type=Path, required=True)
    args = parser.parse_args()
    original, dest = read_inputs(args.source)
    proposed, _ = read_inputs(args.proposed)
    waypoints = json.loads((ROOT/"Waypoints/waypoints.json").read_text(encoding="utf8"))
    check(original, proposed, dest, np.load(args.atlas), waypoints["Waypoints"])
