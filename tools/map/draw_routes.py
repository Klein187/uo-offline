"""Draw terrain from the game survey, independent of any travel graph.

Run with Python, numpy and scipy. Survey with --live pointing to a disposable
running shard's Data/Live, then pass --atlas, --source and --output to draw.
The atlas stores the bridge's encoded standing Z (0 means no ground).
"""
import argparse
import json
import math
from pathlib import Path
import time

import numpy as np
from scipy import ndimage as nd

from draw_shop_floors import outline

ROOT = Path(__file__).resolve().parents[2] / "playerbots/data"
SHAPE = (4096, 7168)


def survey(live, atlas):
    result = np.zeros(SHAPE, np.uint8)
    reply = live / "walkmap_z.pgm"
    for x in range(0, SHAPE[1], 512):
        for y in range(0, SHAPE[0], 512):
            stamp = reply.stat().st_mtime_ns if reply.exists() else None
            req = live / "walkmap_request.txt"
            tmp = req.with_suffix(".tmp")
            tmp.write_text(f"{time.time_ns()} {x} {y} {x+511} {y+511}")
            tmp.replace(req)
            for _ in range(2400):
                time.sleep(.1)
                if reply.exists() and reply.stat().st_mtime_ns != stamp:
                    raw = reply.read_bytes()
                    if raw.startswith(b"P5\n512 512\n255\n") and len(raw) == 512**2 + 15:
                        result[y:y+512, x:x+512] = np.frombuffer(raw[-512**2:], np.uint8).reshape(512,512)
                        break
            else:
                raise TimeoutError((x, y))
    np.save(atlas, result)


def paint(mask, pts):
    """Tile scanlines matching PaintedZone.Contains (integer test points)."""
    for y in range(min(p[1] for p in pts), max(p[1] for p in pts)):
        xs = sorted(math.ceil(x + (u-x)*(y-v)/(w-v))
                    for (x,v),(u,w) in zip(pts,pts[1:]+pts[:1]) if (v>y)!=(w>y))
        for a,b in zip(xs[::2],xs[1::2]):
            mask[y,a:b] = True


# A survey cell can contain tree trunks, rocks or furniture. Keep the
# surrounding ground in the same zone. Actual steps are checked by ModernUO.
CELL = 4
SIDE = 24  # 96 tiles, well within the server flood limit


def raster(zones, destinations):
    covered = np.zeros(SHAPE, bool)
    for zone in zones:
        if zone["Kind"] != "Portal":
            paint(covered, zone["Points"])
    for dest in destinations:
        if dest.get("Polygon"):
            paint(covered, dest["Polygon"])
    return covered


def outlines(mask, left, top):
    """Follow connected terrain. Split complex coastlines and large holes."""
    parts, _ = nd.label(mask)
    for number, box in enumerate(nd.find_objects(parts), 1):
        patch = parts[box] == number
        x, y = left + box[1].start, top + box[0].start
        rows, cols = patch.shape
        if patch.all():
            loop = [(0, 0), (cols, 0), (cols, rows), (0, rows)]
        else:
            yy, xx = np.where(patch)
            loop = outline(zip(xx.tolist(), yy.tolist()))
            area = abs(sum(a*d - b*c for (a,b), (c,d) in
                           zip(loop, loop[1:] + loop[:1]))) / 2
            # A Walk polygon cannot express holes. Avoid filling lakes,
            # mountain ranges or islands of existing artwork.
            if area > patch.sum() + 4 or len(set(map(tuple, loop))) < len(loop):
                if rows >= cols:
                    mid = rows // 2
                    yield from outlines(patch[:mid], x, y)
                    yield from outlines(patch[mid:], x, y + mid)
                else:
                    mid = cols // 2
                    yield from outlines(patch[:, :mid], x, y)
                    yield from outlines(patch[:, mid:], x + mid, y)
                continue
        yield [[(x+u)*CELL, (y+v)*CELL] for u,v in loop]


def generate(heights, zones, destinations):
    if heights.shape != SHAPE or heights.dtype != np.uint8:
        raise ValueError("Expected 4096 x 7168 encoded heights")
    occupied = raster(zones, destinations)
    open_tiles = (heights != 0) & ~occupied
    rows, cols = SHAPE
    def cells(mask):
        return mask.reshape(rows//CELL, CELL, cols//CELL, CELL).any(axis=(1, 3))
    seed = cells(open_tiles)
    # Close narrow holes made by obstructions, without eroding the map edge.
    mask = seed | (nd.binary_closing(seed, np.ones((3, 3))) & ~cells(occupied))
    result = []
    for y in range(0, mask.shape[0], SIDE):
        for x in range(0, mask.shape[1], SIDE):
            block = mask[y:y+SIDE, x:x+SIDE]
            if not seed[y:y+SIDE, x:x+SIDE].any():
                continue
            for pts in outlines(block, x, y):
                a,b = map(min, zip(*pts))
                u,v = map(max, zip(*pts))
                inner = np.zeros((v-b, u-a), bool)
                paint(inner, [[px-a, py-b] for px,py in pts])
                valid = inner & open_tiles[b:v,a:u]
                if not valid.any():
                    continue
                j,i = np.unravel_index(valid.argmax(), valid.shape)
                result.append(dict(Name=f"Terrain {a+i}-{b+j}", Kind="Walk",
                                   Tag="terrain", Cost=1.0, Points=pts))
    return result


def read_inputs(source):
    zones = json.loads(source.read_text(encoding="utf8"))["Zones"]
    dest = ROOT / "Destinations/destinations.json"
    return zones, json.loads(dest.read_text(encoding="utf8"))["Destinations"]


def append(source, output, additions):
    text = source.read_text(encoding="utf8")
    if not additions:
        raise ValueError("No uncovered ground")
    prefix, suffix = text.rsplit("]", 1)
    data = prefix.rstrip() + ",\n" + ",\n".join(
        "    " + json.dumps(row, separators=(",", ":")) for row in additions
    ) + "\n  ]" + suffix
    with output.open("x", encoding="utf8") as stream:
        stream.write(data)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--atlas", type=Path, required=True)
    parser.add_argument("--live", type=Path)
    parser.add_argument("--source", type=Path, default=ROOT/"Zones/zones.json")
    parser.add_argument("--output", type=Path)
    args = parser.parse_args()
    if args.live:
        if args.atlas.suffix != ".npy" or args.atlas.exists():
            parser.error("Choose a new .npy file")
        survey(args.live, args.atlas)
    if args.output:
        original, destinations = read_inputs(args.source)
        batch = generate(np.load(args.atlas), original, destinations)
        print(len(batch), "zones,", sum(len(r["Points"]) for r in batch), "corners")
        append(args.source, args.output, batch)
    elif not args.live:
        parser.error("Specify --live for survey or --output for drawing")
