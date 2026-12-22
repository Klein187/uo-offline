#!/usr/bin/env python3
"""
Map server v2: live data + ZONE EDITING.
  GET  /map.html, /uomap.png      static viewer
  GET  /mapdata.json              live dests/wps/edges/zones from game files
  POST /zones                     save the full zones list -> zones.json
                                  (written into the game's Data folder so
                                   [ReloadZones picks it up)
Run:  python3 ~/uo-map/serve_map.py    open http://localhost:8777/map.html
"""
import json, os
from http.server import HTTPServer, SimpleHTTPRequestHandler

# Where things live.
#
# The installer can put the shard anywhere now, so both roots are read from
# the environment when set. The old hardcoded locations remain the defaults,
# so running this by hand out of a checkout still works with no setup.
MAP_DIR = os.environ.get("UO_MAP_DIR") or os.path.expanduser("~/uo-map")
SHARD_ROOT = os.environ.get("UO_SHARD_ROOT") or os.path.expanduser("~/uo-modernuo")
SERVER_DATA = os.environ.get("UO_SERVER_DATA") or os.path.join(SHARD_ROOT, "ModernUO", "Distribution", "Data")


def _data(rel):
    """A path under the shard's Distribution/Data, from a '/'-joined tail."""
    return os.path.join(SERVER_DATA, *rel.split("/"))

DEST_JSON = _data("Destinations/destinations.json")
GEN_JSON = _data("Destinations/destinations_generated.json")
WP_JSON = _data("Waypoints/waypoints.json")
ZONES_JSON = _data("Zones/zones.json")
SPAWNS_JSON = _data("CustomSpawns/spawns.json")
# Phase 2 live view: snapshot written by the game's [LiveMap command.
LIVE_JSON = _data("Live/entities.json")
# "Reload in game" bridge: editor bumps a token, EditorReloadWatcher acts on it.
RELOAD_REQ = _data("Live/reload_request.txt")
RELOAD_ACK = _data("Live/reload_ack.json")
# "Regenerate bots" bridge (= [GenerateBots): re-lay the whole bot population.
GENBOTS_REQ = _data("Live/genbots_request.txt")
GENBOTS_ACK = _data("Live/genbots_ack.json")
# Living-shard event journal (logins, deaths, duels, trades...). The bot
# inspector's "recent history" feed greps this by actor name.
JOURNAL_JSONL = _data("Live/event-journal.jsonl")
# LiveMap on/off bridge: the editor's Live checkbox starts/stops the game's
# snapshot timer directly (file content: "token seconds"; seconds<=0 = off).
LIVEMAP_REQ = _data("Live/livemap_request.txt")
LIVEMAP_ACK = _data("Live/livemap_ack.json")
# Synthetic wilderness work sites, exported by the game at boot (GatherSpots).
GATHER_JSON = _data("Live/gather_spots.json")
# "Spawn road PKs" bridge (= [GeneratePKs): place the born-red hunter set.
PKS_REQ = _data("Live/pks_request.txt")
PKS_ACK = _data("Live/pks_ack.json")
# Editor-authored PK spawns + hunt-area polygons (read by PKSpawnData).
PK_SPAWNS_JSON = _data("CustomSpawns/pk_spawns.json")
# Vendor-house hot spots: polygon + how many vendor houses (BotVendorHouses).
HOUSE_SPOTS_JSON = _data("CustomSpawns/house_spots.json")
# "Place vendor houses" bridge: BotHomes reads "token vendors".
HOMES_REQ = _data("Live/homes_request.txt")
HOMES_ACK = _data("Live/homes_ack.json")

# Buildable ground (BotBuildMap.cs writes these, P5 PGM, 255 = a small house
# can stand here). The editor draws them as a see-through green PNG.
BUILD_STATUS = _data("Live/build_map.json")
BUILD_PGMS = {"full": _data("Live/build_map.pgm"), "small": _data("Live/build_map_small.pgm")}
_build_png = {}

def build_png(which):
    """The PGM as a palette PNG, kept until the game writes a newer one."""
    import struct, zlib
    path = BUILD_PGMS[which]
    mtime = os.path.getmtime(path)
    got = _build_png.get(which)
    if got and got[0] == mtime:
        return got[1]
    data = open(path, "rb").read()
    parts = data.split(b"\n", 3)
    w, h = map(int, parts[1].split())
    px = parts[3].translate(bytes([0] + [1] * 255))
    raw = b"".join(b"\0" + px[y * w:(y + 1) * w] for y in range(h))
    def chunk(tag, body):
        return (struct.pack(">I", len(body)) + tag + body +
                struct.pack(">I", zlib.crc32(tag + body) & 0xffffffff))
    png = (b"\x89PNG\r\n\x1a\n" +
           chunk(b"IHDR", struct.pack(">IIBBBBB", w, h, 8, 3, 0, 0, 0)) +
           chunk(b"PLTE", bytes([0, 0, 0, 60, 255, 90])) +
           chunk(b"tRNS", bytes([0, 255])) +
           chunk(b"IDAT", zlib.compress(raw, 6)) +
           chunk(b"IEND", b""))
    _build_png[which] = (mtime, png)
    return png

# Walk atlas (tools/walkmap_atlas.py output, P5 PGM, 255 = standable). The
# editor shades unwalkable tiles red while a zone is drawn or selected.
# Read lazily; the first candidate that exists wins.
_HERE = os.path.dirname(os.path.abspath(__file__))
ATLAS_CANDIDATES = [os.path.join(MAP_DIR, "walk_atlas.pgm"),
                    os.path.join(_HERE, "walk_atlas.pgm"),
                    os.path.expanduser("~/uo-offline/tools/map/walk_atlas.pgm")]
_atlas = None

def atlas_window(x0, y0, x1, y1):
    """Rows of '1'/'0' for the tile box, or None when no atlas is present."""
    global _atlas
    if _atlas is None:
        path = next((p for p in ATLAS_CANDIDATES if os.path.exists(p)), None)
        if not path: return None
        with open(path, "rb") as f: data = f.read()
        if not data.startswith(b"P5"): return None
        parts = data.split(b"\n", 3)
        w, h = map(int, parts[1].split())
        _atlas = (w, h, parts[3])
    w, h, px = _atlas
    x0 = max(0, x0); y0 = max(0, y0); x1 = min(w - 1, x1); y1 = min(h - 1, y1)
    if x1 < x0 or y1 < y0:
        return {"x0": x0, "y0": y0, "w": 0, "h": 0, "rows": []}
    rows = []
    for y in range(y0, y1 + 1):
        seg = px[y * w + x0: y * w + x1 + 1]
        rows.append("".join("1" if b == 255 else "0" for b in seg))
    return {"x0": x0, "y0": y0, "w": x1 - x0 + 1, "h": y1 - y0 + 1, "rows": rows}

# Valid Kind values for a spawn record (drives generator type + filter layer).
SPAWN_KINDS = {"Monster", "NPC", "Vendor", "PlayerBotFixed", "PlayerBotLifecycle"}

# UO client data dir (for map0.mul: true Z + road-tile snapping).
# The mul sometimes lives one version-folder deeper, so resolve to the first
# candidate that actually contains map0.mul (an empty allowlist silently breaks
# waypoint placing/moving, since both snap to road tiles read from the mul).
def _resolve_uo_dir():
    base = os.environ.get("UO_GAME_DATA") or os.path.join(SHARD_ROOT, "UOData", "7.0.23.1")
    candidates = [base, os.path.join(base, "7.0.23.1")]
    for c in candidates:
        if os.path.exists(os.path.join(c, "map0.mul")):
            return c
    return base  # fall back to configured path; land_at() callers tolerate failure
UO_DIR = _resolve_uo_dir()

def jload(p): return json.loads(open(p, encoding="utf-8-sig").read())

# ---- map0.mul land access ----------------------------------------------------
import struct
_map_f = None
_map_wb = None
def _map_open():
    global _map_f, _map_wb
    if _map_f is None:
        p = os.path.join(UO_DIR, "map0.mul")
        _map_f = open(p, "rb")
        _map_wb = os.path.getsize(p) // (196 * 512)
    return _map_f

def land_at(x, y):
    """(tileID, z) of the land tile at x,y."""
    f = _map_open()
    block = (x // 8) * 512 + (y // 8)
    cell = (y % 8) * 8 + (x % 8)
    f.seek(block * 196 + 4 + cell * 3)
    b = f.read(3)
    tid = b[0] | (b[1] << 8)
    z = b[2] - 256 if b[2] > 127 else b[2]
    return tid, z

def wp_file():
    w = jload(WP_JSON)
    key = next(k for k, v in w.items()
               if isinstance(v, list) and v and isinstance(v[0], dict) and "Connects" in v[0])
    return w, key

def save_wp(w):
    import shutil
    shutil.copy(WP_JSON, WP_JSON + ".bak-mapedit")
    open(WP_JSON, "w", encoding="utf-8").write(json.dumps(w, indent=2))

def _arrivals_view(d):
    """Read-only arrivals list for mapdata: real Arrivals[] if present, else
    a synthesized single from legacy flat fields. Does NOT modify d."""
    arr = d.get("Arrivals")
    if isinstance(arr, list):
        return [{"x": a.get("X"), "y": a.get("Y"), "z": a.get("Z"),
                 "wps": a.get("Waypoints", [])} for a in arr]
    if d.get("ArrivalX") is not None and d.get("ArrivalY") is not None:
        wps = []
        if d.get("NearestWaypoint"): wps = [d["NearestWaypoint"]]
        return [{"x": d["ArrivalX"], "y": d["ArrivalY"],
                 "z": d.get("ArrivalZ"), "wps": wps}]
    return []

def ensure_arrivals(hit, z_default=0):
    """Return hit['Arrivals'] as a list, migrating legacy flat ArrivalX/Y/Z
    (+ NearestWaypoint) into a single spot the first time. Option-2 shape:
    every arrival lives in Arrivals[]."""
    arr = hit.get("Arrivals")
    if isinstance(arr, list):
        return arr
    arr = []
    if hit.get("ArrivalX") is not None and hit.get("ArrivalY") is not None:
        spot = {"X": hit["ArrivalX"], "Y": hit["ArrivalY"],
                "Z": hit.get("ArrivalZ", z_default), "Waypoints": []}
        nw = hit.get("NearestWaypoint")
        if nw: spot["Waypoints"].append(nw)
        arr.append(spot)
    for k in ("ArrivalX", "ArrivalY", "ArrivalZ"):
        hit.pop(k, None)
    hit["Arrivals"] = arr
    return arr

def road_allowlist(nodes):
    """Tile IDs under existing waypoints = 'tiles waypoints live on'."""
    ids = set()
    for n in nodes:
        try: ids.add(land_at(int(n["X"]), int(n["Y"]))[0])
        except Exception: pass
    return ids

def snap_to_road(x, y, allow):
    """Nearest allowed tile within 4 (euclidean-best), else None."""
    if land_at(x, y)[0] in allow: return x, y
    best, bd = None, 1e9
    for dx in range(-4, 5):
        for dy in range(-4, 5):
            if dx == 0 and dy == 0: continue
            try:
                if land_at(x + dx, y + dy)[0] in allow:
                    d = dx * dx + dy * dy
                    if d < bd: bd, best = d, (x + dx, y + dy)
            except Exception:
                pass
    return best

def road_flood_connect(x, y, allow, nodes, max_steps=38, max_links=4):
    """BFS along allowed road tiles; returns names of nodes reached, nearest first."""
    from collections import deque
    pos = {(int(n["X"]), int(n["Y"])): n["Name"] for n in nodes}
    seen = {(x, y)}
    q = deque([(x, y, 0)])
    found = []
    while q:
        cx, cy, d = q.popleft()
        if (cx, cy) in pos and (cx, cy) != (x, y):
            found.append((pos[(cx, cy)], d))
        if d >= max_steps: continue
        for dx in (-1, 0, 1):
            for dy in (-1, 0, 1):
                if dx == 0 and dy == 0: continue
                nx, ny = cx + dx, cy + dy
                if (nx, ny) in seen: continue
                seen.add((nx, ny))
                try:
                    if land_at(nx, ny)[0] in allow:
                        q.append((nx, ny, d + 1))
                except Exception:
                    pass
    found.sort(key=lambda t: t[1])
    return [n for n, _ in found[:max_links]]


def load_zones():
    if not os.path.exists(ZONES_JSON): return []
    try: return jload(ZONES_JSON).get("Zones", [])
    except Exception: return []

def save_zones(zones):
    os.makedirs(os.path.dirname(ZONES_JSON), exist_ok=True)
    if os.path.exists(ZONES_JSON):
        import shutil; shutil.copy(ZONES_JSON, ZONES_JSON + ".bak")
    open(ZONES_JSON, "w").write(json.dumps({"Zones": zones}, indent=2))

# ---- spawns (the spawn editor) ----------------------------------------------
def load_spawns():
    if not os.path.exists(SPAWNS_JSON): return []
    try: return jload(SPAWNS_JSON).get("Spawns", [])
    except Exception: return []

def save_spawns(spawns):
    os.makedirs(os.path.dirname(SPAWNS_JSON), exist_ok=True)
    if os.path.exists(SPAWNS_JSON):
        import shutil; shutil.copy(SPAWNS_JSON, SPAWNS_JSON + ".bak")
    open(SPAWNS_JSON, "w", encoding="utf-8").write(
        json.dumps({"Spawns": spawns}, indent=2))

def next_spawn_id(spawns):
    """Stable integer id, max existing + 1 (survives move/edit)."""
    return (max((int(s.get("Id", 0)) for s in spawns), default=0) + 1)

def build_data():
    dests, seen = [], set()
    for path, src in ((DEST_JSON, "active"), (GEN_JSON, "generated")):
        if not os.path.exists(path): continue
        for d in jload(path).get("Destinations", []):
            k = (d.get("Name") or "").lower()
            if k in seen: continue
            seen.add(k)
            dests.append({"n": d.get("Name"), "x": d.get("X"), "y": d.get("Y"),
                          "z": d.get("Z"), "t": d.get("Type"), "c": d.get("City"),
                          "w": d.get("NearestWaypoint"), "s": src,
                          "poly": d.get("Polygon"),
                          # dungeon scoping + teleporter target (None unless authored)
                          "dng": d.get("Dungeon"), "lvl": d.get("Level"),
                          "tx": d.get("TargetX"), "ty": d.get("TargetY"),
                          "tz": d.get("TargetZ"), "tl": d.get("TargetLevel"),
                          "arrivals": _arrivals_view(d)})
    wdata = jload(WP_JSON)
    key = next(k for k, v in wdata.items()
               if isinstance(v, list) and v and isinstance(v[0], dict) and "Connects" in v[0])
    wps, edges, done = [], [], set()
    for n in wdata[key]:
        wps.append({"n": n.get("Name"), "x": n.get("X"), "y": n.get("Y"),
                    "z": n.get("Z"), "ar": n.get("ArrivalRange", 0),
                    "co": n.get("Connects") or []})
    names = {w["n"] for w in wps}
    for w in wps:
        for c in w["co"]:
            if c in names and (c, w["n"]) not in done:
                edges.append([w["n"], c]); done.add((w["n"], c))
    gather = []
    if os.path.exists(GATHER_JSON):
        try: gather = jload(GATHER_JSON).get("spots", [])
        except Exception: gather = []
    pkspawns = []
    if os.path.exists(PK_SPAWNS_JSON):
        try: pkspawns = jload(PK_SPAWNS_JSON).get("Spawns", [])
        except Exception: pkspawns = []
    housespots = []
    if os.path.exists(HOUSE_SPOTS_JSON):
        try: housespots = jload(HOUSE_SPOTS_JSON).get("Spots", [])
        except Exception: housespots = []
    return {"dests": dests, "wps": wps, "edges": edges,
            "zones": load_zones(), "spawns": load_spawns(), "gather": gather,
            "pkspawns": pkspawns, "housespots": housespots}

class Handler(SimpleHTTPRequestHandler):
    def __init__(self, *a, **kw):
        super().__init__(*a, directory=MAP_DIR, **kw)
    def log_message(self, *a, **kw):
        # Default logging writes to sys.stderr, which is None under pythonw.exe
        # (windowless launch). That write happens inside send_response BEFORE any
        # bytes go out, so it crashes every request with an empty reply. Swallow it.
        pass
    def end_headers(self):
        # HTML must revalidate on every load — a browser-cached map.html
        # silently hides new features while the JSON endpoints keep working.
        if self.path.split("?")[0].endswith((".html", "/")):
            self.send_header("Cache-Control", "no-cache")
        super().end_headers()
    def _json(self, code, obj):
        body = json.dumps(obj).encode()
        self.send_response(code)
        self.send_header("Content-Type", "application/json")
        self.send_header("Cache-Control", "no-store")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)
    def do_GET(self):
        if self.path.split("?")[0] == "/build_status":
            # How far the game has got with the buildable ground map.
            try: st = jload(BUILD_STATUS)
            except Exception: st = {}
            st["ready"] = all(os.path.exists(p) for p in BUILD_PGMS.values())
            st["version"] = int(os.path.getmtime(BUILD_PGMS["full"])) if st["ready"] else 0
            self._json(200, st)
            return
        if self.path.split("?")[0] in ("/buildable.png", "/buildable_small.png"):
            try:
                body = build_png("small" if "small" in self.path.split("?")[0] else "full")
                self.send_response(200)
                self.send_header("Content-Type", "image/png")
                self.send_header("Content-Length", str(len(body)))
                self.end_headers()
                self.wfile.write(body)
            except FileNotFoundError:
                self.send_error(404, "no buildable ground map yet")
            except Exception as ex:
                self.send_error(500, str(ex))
            return
        if self.path.split("?")[0] == "/walk":
            # /walk?x0=&y0=&x1=&y1=  -> walkability rows for the red shading
            from urllib.parse import urlparse, parse_qs
            try:
                q = parse_qs(urlparse(self.path).query)
                x0, y0, x1, y1 = (int(q[k][0]) for k in ("x0", "y0", "x1", "y1"))
                if x1 - x0 > 400 or y1 - y0 > 400: raise ValueError("box too big (max 400)")
                win = atlas_window(x0, y0, x1, y1)
                if win is None:
                    self._json(404, {"ok": False, "error": "no walk_atlas.pgm"}); return
                win["ok"] = True
                self._json(200, win)
            except Exception as ex:
                self._json(400, {"ok": False, "error": str(ex)})
            return
        if self.path.split("?")[0] == "/mapdata.json":
            try: self._json(200, build_data())
            except Exception as ex: self.send_error(500, str(ex))
            return
        if self.path.split("?")[0] == "/live.json":
            # The game's [LiveMap timer writes this; serve it fresh (no cache).
            # Empty/absent -> an empty snapshot so the editor polls happily.
            try:
                if os.path.exists(LIVE_JSON):
                    body = open(LIVE_JSON, "rb").read()
                else:
                    body = b'{"map":null,"count":0,"entities":[]}'
                self.send_response(200)
                self.send_header("Content-Type", "application/json")
                self.send_header("Cache-Control", "no-store")
                self.send_header("Content-Length", str(len(body)))
                self.end_headers()
                self.wfile.write(body)
            except Exception as ex:
                self.send_error(500, str(ex))
            return
        if self.path.split("?")[0] == "/journal":
            # Recent journal events for one bot: /journal?bot=Name&n=12
            # Tails the last chunk of event-journal.jsonl and keeps lines
            # where the bot is the actor or the other party.
            try:
                from urllib.parse import urlparse, parse_qs
                q = parse_qs(urlparse(self.path).query)
                bot = (q.get("bot", [""])[0] or "").strip().lower()
                n = max(1, min(50, int(q.get("n", ["12"])[0])))
                events = []
                if os.path.exists(JOURNAL_JSONL):
                    with open(JOURNAL_JSONL, "rb") as f:
                        f.seek(0, 2)
                        size = f.tell()
                        f.seek(max(0, size - 512 * 1024))
                        chunk = f.read().decode("utf-8", "replace")
                    for line in chunk.splitlines():
                        try:
                            ev = json.loads(line)
                        except Exception:
                            continue
                        # no bot filter -> the ticker's "everything" feed
                        if (not bot or ev.get("actor", "").lower() == bot or
                                ev.get("other", "").lower() == bot):
                            events.append(ev)
                    events = events[-n:]
                self._json(200, {"ok": True, "events": events})
            except Exception as ex:
                self._json(500, {"ok": False, "error": str(ex)})
            return
        if self.path.split("?")[0] in ("/reload_status", "/genbots_status",
                                       "/livemap_status", "/genpks_status",
                                       "/genvendors_status"):
            # The game's EditorReloadWatcher (and BotHomes) write these acks.
            which = self.path.split("?")[0]
            ack = (RELOAD_ACK if which == "/reload_status"
                   else GENBOTS_ACK if which == "/genbots_status"
                   else PKS_ACK if which == "/genpks_status"
                   else HOMES_ACK if which == "/genvendors_status"
                   else LIVEMAP_ACK)
            try:
                body = open(ack, "rb").read() if os.path.exists(ack) else b"{}"
                self.send_response(200)
                self.send_header("Content-Type", "application/json")
                self.send_header("Cache-Control", "no-store")
                self.send_header("Content-Length", str(len(body)))
                self.end_headers()
                self.wfile.write(body)
            except Exception as ex:
                self.send_error(500, str(ex))
            return
        super().do_GET()
    def do_POST(self):
        if self.path.split("?")[0] == "/pk_save":
            # Body: {name, x, y, z, amount, hunt:[[x,y],...]}. Appends a PK
            # spawn (with optional hunt polygon) to pk_spawns.json.
            try:
                n = int(self.headers.get("Content-Length", 0))
                p = json.loads(self.rfile.read(n))
                rec = {
                    "name": p.get("name") or f"PK {int(p['x'])},{int(p['y'])}",
                    "x": int(p["x"]), "y": int(p["y"]), "z": int(p.get("z", 0)),
                    "amount": max(1, int(p.get("amount", 3))),
                }
                hunt = p.get("hunt") or []
                if len(hunt) >= 3:
                    rec["hunt"] = [[int(a), int(b)] for a, b in hunt]
                data = {"Spawns": []}
                if os.path.exists(PK_SPAWNS_JSON):
                    try: data = jload(PK_SPAWNS_JSON)
                    except Exception: data = {"Spawns": []}
                data.setdefault("Spawns", [])
                data["Spawns"] = [e for e in data["Spawns"]
                                  if (e.get("name") or "").lower() != rec["name"].lower()]
                data["Spawns"].append(rec)
                os.makedirs(os.path.dirname(PK_SPAWNS_JSON), exist_ok=True)
                if os.path.exists(PK_SPAWNS_JSON):
                    import shutil; shutil.copy(PK_SPAWNS_JSON, PK_SPAWNS_JSON + ".bak")
                open(PK_SPAWNS_JSON, "w", encoding="utf-8").write(
                    json.dumps(data, indent=2))
                self._json(200, {"ok": True, "name": rec["name"],
                                 "count": len(data["Spawns"])})
            except Exception as ex:
                self._json(400, {"ok": False, "error": str(ex)})
            return
        if self.path.split("?")[0] in ("/hs_save", "/hs_del"):
            # Vendor-house hot spots in house_spots.json.
            #   /hs_save {name, poly:[[x,y],...]}  add or replace by name; the
            #            game sets the number of houses from the area
            #   /hs_del  {name}                           remove
            try:
                n = int(self.headers.get("Content-Length", 0))
                p = json.loads(self.rfile.read(n))
                name = (p.get("name") or "").strip()
                if not name: raise ValueError("a spot needs a name")
                data = {"Spots": []}
                if os.path.exists(HOUSE_SPOTS_JSON):
                    try: data = jload(HOUSE_SPOTS_JSON)
                    except Exception: data = {"Spots": []}
                data.setdefault("Spots", [])
                before = len(data["Spots"])
                data["Spots"] = [e for e in data["Spots"]
                                 if (e.get("name") or "").lower() != name.lower()]
                if self.path.split("?")[0] == "/hs_save":
                    poly = [[int(a), int(b)] for a, b in (p.get("poly") or [])]
                    if len(poly) < 3: raise ValueError("need >=3 corners")
                    data["Spots"].append({"name": name, "poly": poly})
                os.makedirs(os.path.dirname(HOUSE_SPOTS_JSON), exist_ok=True)
                if os.path.exists(HOUSE_SPOTS_JSON):
                    import shutil; shutil.copy(HOUSE_SPOTS_JSON, HOUSE_SPOTS_JSON + ".bak")
                open(HOUSE_SPOTS_JSON, "w", encoding="utf-8").write(json.dumps(data, indent=2))
                self._json(200, {"ok": True, "name": name, "count": len(data["Spots"]),
                                 "removed": before - len(data["Spots"])
                                 if self.path.split("?")[0] == "/hs_del" else 0})
            except Exception as ex:
                self._json(400, {"ok": False, "error": str(ex)})
            return
        if self.path.split("?")[0] == "/genvendors":
            # Bump homes_request.txt with "token vendors"; BotHomes fills the
            # drawn hot spots in game and acks in homes_ack.json.
            try:
                os.makedirs(os.path.dirname(HOMES_REQ), exist_ok=True)
                tok = 0
                if os.path.exists(HOMES_REQ):
                    try: tok = int((open(HOMES_REQ).read().split() or ["0"])[0])
                    except Exception: tok = 0
                tok += 1
                open(HOMES_REQ, "w").write(f"{tok} vendors")
                self._json(200, {"ok": True, "token": tok})
            except Exception as ex:
                self._json(400, {"ok": False, "error": str(ex)})
            return
        if self.path.split("?")[0] == "/pk_del":
            # Body: {name}. Removes a PK spawn from pk_spawns.json.
            try:
                n = int(self.headers.get("Content-Length", 0))
                p = json.loads(self.rfile.read(n))
                name = (p.get("name") or "").lower()
                data = {"Spawns": []}
                if os.path.exists(PK_SPAWNS_JSON):
                    try: data = jload(PK_SPAWNS_JSON)
                    except Exception: data = {"Spawns": []}
                before = len(data.get("Spawns", []))
                data["Spawns"] = [e for e in data.get("Spawns", [])
                                  if (e.get("name") or "").lower() != name]
                import shutil
                if os.path.exists(PK_SPAWNS_JSON):
                    shutil.copy(PK_SPAWNS_JSON, PK_SPAWNS_JSON + ".bak")
                open(PK_SPAWNS_JSON, "w", encoding="utf-8").write(
                    json.dumps(data, indent=2))
                self._json(200, {"ok": True,
                                 "removed": before - len(data["Spawns"])})
            except Exception as ex:
                self._json(400, {"ok": False, "error": str(ex)})
            return
        if self.path.split("?")[0] == "/zone_dest":
            try:
                n = int(self.headers.get("Content-Length", 0))
                p = json.loads(self.rfile.read(n))
                pts = [[int(a), int(b)] for a, b in p["points"]]
                if len(pts) < 3: raise ValueError("need >=3 points")
                d = jload(DEST_JSON)
                arr = d.get("Destinations", [])

                def inside(x, y):
                    ins = False
                    for i in range(len(pts)):
                        x1, y1 = pts[i]; x2, y2 = pts[i - 1]
                        if (y1 > y) != (y2 > y) and                            x < (x2 - x1) * (y - y1) / (y2 - y1) + x1:
                            ins = not ins
                    return ins

                hit = next((e for e in arr if inside(e.get("X", -1), e.get("Y", -1))), None)
                import shutil
                if hit is not None:
                    # ABSORB: the shape becomes this destination's outline.
                    hit["Polygon"] = pts
                    shutil.copy(DEST_JSON, DEST_JSON + ".bak-zonedest")
                    open(DEST_JSON, "w", encoding="utf-8").write(json.dumps(d, indent=2))
                    self._json(200, {"ok": True, "mode": "absorbed", "name": hit["Name"],
                                     "type": hit.get("Type")})
                    return
                # CREATE: new zone-destination.
                cx = round(sum(q[0] for q in pts) / len(pts))
                cy = round(sum(q[1] for q in pts) / len(pts))
                try: z = land_at(cx, cy)[1]
                except Exception: z = 0
                cities = [("Britain",1434,1690),("Vesper",2899,676),("Minoc",2466,437),
                          ("Trinsic",1900,2780),("Yew",632,858),("Skara Brae",596,2138),
                          ("Moonglow",4442,1172),("Jhelom",1383,3815),("Nujel'm",3732,1279),
                          ("Magincia",3714,2220),("Cove",2230,1200),("Buccaneer's Den",2706,2150)]
                city = min(cities, key=lambda c: (c[1]-cx)**2 + (c[2]-cy)**2)[0]
                w, key = wp_file()
                nodes = w[key]
                nw, nd = "", 10**9
                for nd_ in nodes:
                    dd = max(abs(int(nd_["X"]) - cx), abs(int(nd_["Y"]) - cy))
                    if dd < nd: nd, nw = dd, nd_["Name"]
                name = p.get("name") or f"{p.get('type','Spot')} at {cx},{cy}"
                if any((e.get("Name") or "").lower() == name.lower() for e in arr):
                    self._json(400, {"ok": False, "error": f"'{name}' already exists"}); return
                entry = {"Name": name, "X": cx, "Y": cy, "Z": z,
                         "Type": p.get("type", "CityCenter"), "City": city,
                         "NearestWaypoint": nw, "Polygon": pts}
                # A dungeon room outline drawn where no point existed: scope
                # it like a dungeon-editor point so crawlers can roll it.
                if p.get("dungeon"):
                    entry["Dungeon"] = str(p["dungeon"])
                    try: entry["Level"] = int(p.get("level", 1))
                    except Exception: entry["Level"] = 1
                arr.append(entry)
                shutil.copy(DEST_JSON, DEST_JSON + ".bak-zonedest")
                open(DEST_JSON, "w", encoding="utf-8").write(json.dumps(d, indent=2))
                self._json(200, {"ok": True, "mode": "created", "name": name,
                                 "x": cx, "y": cy, "z": z, "city": city,
                                 "nearest_wp": nw, "wp_dist": nd,
                                 "gap": nd > 38})
            except Exception as ex:
                self._json(400, {"ok": False, "error": str(ex)})
            return
        if self.path.split("?")[0] == "/dest_poly":
            # Reshape a destination's painted outline (corner drag in the editor).
            try:
                n = int(self.headers.get("Content-Length", 0))
                p = json.loads(self.rfile.read(n))
                pts = [[int(a), int(b)] for a, b in p["points"]]
                if len(pts) < 3: raise ValueError("need >=3 points")
                d = jload(DEST_JSON)
                want = (p.get("name") or "").lower()
                hit = next((e for e in d.get("Destinations", [])
                            if (e.get("Name") or "").lower() == want), None)
                if hit is None: raise ValueError("no such destination")
                hit["Polygon"] = pts
                import shutil
                shutil.copy(DEST_JSON, DEST_JSON + ".bak-zonedest")
                open(DEST_JSON, "w", encoding="utf-8").write(json.dumps(d, indent=2))
                self._json(200, {"ok": True, "name": hit["Name"]})
            except Exception as ex:
                self._json(400, {"ok": False, "error": str(ex)})
            return
        if self.path.split("?")[0] == "/dest_activate":
            try:
                n = int(self.headers.get("Content-Length", 0))
                p = json.loads(self.rfile.read(n))
                name = p["name"]
                act = jload(DEST_JSON)
                if any((e.get("Name") or "").lower() == name.lower()
                       for e in act.get("Destinations", [])):
                    self._json(400, {"ok": False, "error": f"'{name}' already active"}); return
                gen = jload(GEN_JSON) if os.path.exists(GEN_JSON) else {"Destinations": []}
                rec = next((e for e in gen.get("Destinations", [])
                            if (e.get("Name") or "").lower() == name.lower()), None)
                if rec is None:
                    self._json(404, {"ok": False, "error": f"'{name}' not in generated catalog"}); return
                clean = {k: rec[k] for k in
                         ("Name", "X", "Y", "Z", "Type", "City", "NearestWaypoint")
                         if k in rec}
                act.setdefault("Destinations", []).append(clean)
                import shutil
                shutil.copy(DEST_JSON, DEST_JSON + ".bak-activate")
                open(DEST_JSON, "w", encoding="utf-8").write(json.dumps(act, indent=2))
                self._json(200, {"ok": True, "name": name,
                                 "active": len(act["Destinations"])})
            except Exception as ex:
                self._json(400, {"ok": False, "error": str(ex)})
            return
        if self.path.split("?")[0] == "/dest_deactivate":
            try:
                n = int(self.headers.get("Content-Length", 0))
                p = json.loads(self.rfile.read(n))
                name = p["name"]
                act = jload(DEST_JSON)
                arr = act.get("Destinations", [])
                before = len(arr)
                arr[:] = [e for e in arr if (e.get("Name") or "").lower() != name.lower()]
                if len(arr) == before:
                    self._json(404, {"ok": False, "error": f"'{name}' not active"}); return
                import shutil
                shutil.copy(DEST_JSON, DEST_JSON + ".bak-deactivate")
                open(DEST_JSON, "w", encoding="utf-8").write(json.dumps(act, indent=2))
                self._json(200, {"ok": True, "name": name, "active": len(arr)})
            except Exception as ex:
                self._json(400, {"ok": False, "error": str(ex)})
            return
        if self.path.split("?")[0] == "/dest_arrival_add":
            try:
                n = int(self.headers.get("Content-Length", 0))
                p = json.loads(self.rfile.read(n))
                name, x, y = p["name"], int(p["x"]), int(p["y"])
                d = jload(DEST_JSON)
                hit = next((e for e in d.get("Destinations", [])
                            if (e.get("Name") or "").lower() == name.lower()), None)
                if hit is None:
                    self._json(404, {"ok": False, "error": f"'{name}' not active"}); return
                # exact clicked tile (interior floors valid); land Z.
                try: az = land_at(x, y)[1]
                except Exception: az = hit.get("Z", 0)
                arr = ensure_arrivals(hit, hit.get("Z", 0))
                arr.append({"X": x, "Y": y, "Z": az, "Waypoints": []})
                import shutil
                shutil.copy(DEST_JSON, DEST_JSON + ".bak-arrival")
                open(DEST_JSON, "w", encoding="utf-8").write(json.dumps(d, indent=2))
                self._json(200, {"ok": True, "name": name, "index": len(arr) - 1,
                                 "x": x, "y": y, "z": az})
            except Exception as ex:
                self._json(400, {"ok": False, "error": str(ex)})
            return
        if self.path.split("?")[0] == "/dest_arrival_move":
            try:
                n = int(self.headers.get("Content-Length", 0))
                p = json.loads(self.rfile.read(n))
                name, i, x, y = p["name"], int(p["index"]), int(p["x"]), int(p["y"])
                d = jload(DEST_JSON)
                hit = next((e for e in d.get("Destinations", [])
                            if (e.get("Name") or "").lower() == name.lower()), None)
                if hit is None: self._json(404, {"ok": False, "error": "dest not found"}); return
                arr = ensure_arrivals(hit, hit.get("Z", 0))
                if i < 0 or i >= len(arr): self._json(404, {"ok": False, "error": "bad index"}); return
                try: az = land_at(x, y)[1]
                except Exception: az = arr[i].get("Z", 0)
                arr[i]["X"], arr[i]["Y"], arr[i]["Z"] = x, y, az
                import shutil
                shutil.copy(DEST_JSON, DEST_JSON + ".bak-arrival")
                open(DEST_JSON, "w", encoding="utf-8").write(json.dumps(d, indent=2))
                self._json(200, {"ok": True, "name": name, "index": i, "x": x, "y": y, "z": az})
            except Exception as ex:
                self._json(400, {"ok": False, "error": str(ex)})
            return
        if self.path.split("?")[0] == "/dest_arrival_del":
            try:
                n = int(self.headers.get("Content-Length", 0))
                p = json.loads(self.rfile.read(n))
                name, i = p["name"], int(p["index"])
                d = jload(DEST_JSON)
                hit = next((e for e in d.get("Destinations", [])
                            if (e.get("Name") or "").lower() == name.lower()), None)
                if hit is None: self._json(404, {"ok": False, "error": "dest not found"}); return
                arr = ensure_arrivals(hit, hit.get("Z", 0))
                if i < 0 or i >= len(arr): self._json(404, {"ok": False, "error": "bad index"}); return
                arr.pop(i)
                import shutil
                shutil.copy(DEST_JSON, DEST_JSON + ".bak-arrival")
                open(DEST_JSON, "w", encoding="utf-8").write(json.dumps(d, indent=2))
                self._json(200, {"ok": True, "name": name, "remaining": len(arr)})
            except Exception as ex:
                self._json(400, {"ok": False, "error": str(ex)})
            return
        if self.path.split("?")[0] == "/dest_arrival_wp":
            try:
                n = int(self.headers.get("Content-Length", 0))
                p = json.loads(self.rfile.read(n))
                name, i, wp = p["name"], int(p["index"]), p["wp"]
                d = jload(DEST_JSON)
                hit = next((e for e in d.get("Destinations", [])
                            if (e.get("Name") or "").lower() == name.lower()), None)
                if hit is None: self._json(404, {"ok": False, "error": "dest not found"}); return
                w, key = wp_file()
                if not any((nd.get("Name") or "") == wp for nd in w[key]):
                    self._json(404, {"ok": False, "error": f"waypoint '{wp}' not found"}); return
                arr = ensure_arrivals(hit, hit.get("Z", 0))
                if i < 0 or i >= len(arr): self._json(404, {"ok": False, "error": "bad index"}); return
                wps = arr[i].setdefault("Waypoints", [])
                if wp in wps:
                    wps.remove(wp); action = "unlinked"
                else:
                    wps.append(wp); action = "linked"
                import shutil
                shutil.copy(DEST_JSON, DEST_JSON + ".bak-arrival")
                open(DEST_JSON, "w", encoding="utf-8").write(json.dumps(d, indent=2))
                self._json(200, {"ok": True, "name": name, "index": i, "wp": wp,
                                 "action": action, "waypoints": wps})
            except Exception as ex:
                self._json(400, {"ok": False, "error": str(ex)})
            return
        if self.path.split("?")[0] == "/dest_del":
            try:
                n = int(self.headers.get("Content-Length", 0))
                p = json.loads(self.rfile.read(n))
                name = p["name"]
                d = jload(DEST_JSON)
                arr = d.get("Destinations", [])
                before = len(arr)
                arr[:] = [e for e in arr if (e.get("Name") or "").lower() != name.lower()]
                if len(arr) == before:
                    self._json(404, {"ok": False, "error": f"'{name}' not in active catalog"})
                    return
                import shutil
                shutil.copy(DEST_JSON, DEST_JSON + ".bak-del")
                open(DEST_JSON, "w", encoding="utf-8").write(json.dumps(d, indent=2))
                self._json(200, {"ok": True, "name": name, "remaining": len(arr)})
            except Exception as ex:
                self._json(400, {"ok": False, "error": str(ex)})
            return
        if self.path.split("?")[0] == "/dest_rename":
            # Body: {name, newName}. Renames a place in whichever catalog it
            # lives in. The generated names are machine-made ("Graveyard 62",
            # "Despise lvl1 L1 Room") and there was no way to give them a
            # real one without hand-editing JSON.
            #
            # Safe to rename: nothing points AT a destination by name. The
            # arrows run the other way — a destination names its
            # NearestWaypoint and its Arrivals' Waypoints, so it is WAYPOINT
            # names that other records depend on. Bots only hold a
            # destination name for the length of one trip.
            try:
                n = int(self.headers.get("Content-Length", 0))
                p = json.loads(self.rfile.read(n))
                old = (p.get("name") or "").strip()
                new = (p.get("newName") or "").strip()

                if not old or not new:
                    self._json(400, {"ok": False, "error": "need a name and a new name"})
                    return
                if new == old:
                    self._json(200, {"ok": True, "name": new, "unchanged": True})
                    return

                # Find it, in either catalog.
                target, path_used, doc = None, None, None
                for path in (DEST_JSON, GEN_JSON):
                    if not os.path.exists(path):
                        continue
                    d = jload(path)
                    hit = next((e for e in d.get("Destinations", [])
                                if (e.get("Name") or "").lower() == old.lower()), None)
                    if hit is not None:
                        target, path_used, doc = hit, path, d
                        break

                if target is None:
                    self._json(404, {"ok": False, "error": f"'{old}' not found"})
                    return

                # Names are the lookup key (DestinationCatalog.GetByName), so
                # a duplicate would shadow whichever loaded second. Check
                # BOTH catalogs, or enabling an archived one later collides.
                for path in (DEST_JSON, GEN_JSON):
                    if not os.path.exists(path):
                        continue
                    for e in jload(path).get("Destinations", []):
                        if e is not target and (e.get("Name") or "").lower() == new.lower():
                            self._json(409, {"ok": False,
                                             "error": f"'{new}' is already used"})
                            return

                target["Name"] = new
                import shutil
                shutil.copy(path_used, path_used + ".bak-rename")
                open(path_used, "w", encoding="utf-8").write(json.dumps(doc, indent=2))
                self._json(200, {"ok": True, "from": old, "name": new,
                                 "catalog": "active" if path_used == DEST_JSON
                                            else "generated"})
            except Exception as ex:
                self._json(400, {"ok": False, "error": str(ex)})
            return
        if self.path.split("?")[0] == "/dest_move":
            try:
                n = int(self.headers.get("Content-Length", 0))
                p = json.loads(self.rfile.read(n))
                name, x, y = p["name"], int(p["x"]), int(p["y"])
                d = jload(DEST_JSON)
                hit = next((e for e in d.get("Destinations", [])
                            if (e.get("Name") or "").lower() == name.lower()), None)
                if hit is None:
                    self._json(404, {"ok": False, "error": f"'{name}' not in active catalog"})
                    return
                old_xy = (hit["X"], hit["Y"])
                hit["X"], hit["Y"] = x, y         # Z deliberately unchanged
                import shutil
                shutil.copy(DEST_JSON, DEST_JSON + ".bak-move")
                open(DEST_JSON, "w", encoding="utf-8").write(json.dumps(d, indent=2))
                self._json(200, {"ok": True, "name": name,
                                 "from": old_xy, "to": [x, y], "z": hit.get("Z")})
            except Exception as ex:
                self._json(400, {"ok": False, "error": str(ex)})
            return
        if self.path.split("?")[0] == "/dungeon_add":
            # Place a dungeon point: a destination tagged with a Dungeon name
            # + Level, of a dungeon Type. Entrances are real Traveler
            # destinations (they get an arrival spot on the teleporter tile so
            # the entry handoff fires); interior points need none — the crawler
            # walks straight to their Location.
            try:
                n = int(self.headers.get("Content-Length", 0))
                p = json.loads(self.rfile.read(n))
                dungeon = (p.get("dungeon") or "").strip()
                if not dungeon:
                    self._json(400, {"ok": False, "error": "dungeon name required"}); return
                level = int(p.get("level", 0))
                dtype = p.get("type", "DungeonRoom")
                x, y = int(p["x"]), int(p["y"])
                valid = ("DungeonEntrance", "DungeonRoom", "DungeonDescend", "DungeonAscend")
                if dtype not in valid:
                    self._json(400, {"ok": False, "error": f"bad type '{dtype}'"}); return
                try: z = land_at(x, y)[1]
                except Exception: z = 0
                d = jload(DEST_JSON)
                arr = d.setdefault("Destinations", [])
                short = {"DungeonEntrance": "Entrance", "DungeonRoom": "Room",
                         "DungeonDescend": "Descend", "DungeonAscend": "Ascend"}[dtype]
                existing = {(e.get("Name") or "").lower() for e in arr}
                base = f"{dungeon} L{level} {short}"
                name, k = base, 1
                while name.lower() in existing:
                    k += 1; name = f"{base} {k}"
                # nearest waypoint + city (entrances route via the graph;
                # harmless metadata for interior points)
                w, key = wp_file(); nodes = w[key]
                nw, nd = "", 10**9
                for nd_ in nodes:
                    dd = max(abs(int(nd_["X"]) - x), abs(int(nd_["Y"]) - y))
                    if dd < nd: nd, nw = dd, nd_["Name"]
                cities = [("Britain",1434,1690),("Vesper",2899,676),("Minoc",2466,437),
                          ("Trinsic",1900,2780),("Yew",632,858),("Skara Brae",596,2138),
                          ("Moonglow",4442,1172),("Jhelom",1383,3815),("Nujel'm",3732,1279),
                          ("Magincia",3714,2220),("Cove",2230,1200),("Buccaneer's Den",2706,2150)]
                city = min(cities, key=lambda c: (c[1]-x)**2 + (c[2]-y)**2)[0]
                rec = {"Name": name, "X": x, "Y": y, "Z": z, "Type": dtype,
                       "City": city, "NearestWaypoint": nw,
                       "Dungeon": dungeon, "Level": level}
                if dtype == "DungeonEntrance":
                    rec["ArrivalX"], rec["ArrivalY"], rec["ArrivalZ"] = x, y, z
                    rec["Arrivals"] = [{"X": x, "Y": y, "Z": z,
                                        "Waypoints": ([nw] if nw else [])}]
                arr.append(rec)
                import shutil
                shutil.copy(DEST_JSON, DEST_JSON + ".bak-dungeon")
                open(DEST_JSON, "w", encoding="utf-8").write(json.dumps(d, indent=2))
                self._json(200, {"ok": True, "name": name, "x": x, "y": y, "z": z,
                                 "type": dtype, "dungeon": dungeon, "level": level,
                                 "nearest_wp": nw, "wp_dist": nd,
                                 "gap": (dtype == "DungeonEntrance" and nd > 38)})
            except Exception as ex:
                self._json(400, {"ok": False, "error": str(ex)})
            return
        if self.path.split("?")[0] == "/dungeon_target":
            # Set where a teleporter point deposits a bot: TargetX/Y/Z +
            # TargetLevel. Entrance -> interior landing; Descend/Ascend ->
            # the next level's landing (or the surface, TargetLevel 0).
            try:
                n = int(self.headers.get("Content-Length", 0))
                p = json.loads(self.rfile.read(n))
                name = p["name"]; tx, ty = int(p["x"]), int(p["y"])
                tl = int(p.get("targetlevel", 0))
                d = jload(DEST_JSON)
                hit = next((e for e in d.get("Destinations", [])
                            if (e.get("Name") or "").lower() == name.lower()), None)
                if hit is None:
                    self._json(404, {"ok": False, "error": f"'{name}' not active"}); return
                try: tz = land_at(tx, ty)[1]
                except Exception: tz = hit.get("Z", 0)
                hit["TargetX"], hit["TargetY"], hit["TargetZ"] = tx, ty, tz
                hit["TargetLevel"] = tl
                import shutil
                shutil.copy(DEST_JSON, DEST_JSON + ".bak-dungeon")
                open(DEST_JSON, "w", encoding="utf-8").write(json.dumps(d, indent=2))
                self._json(200, {"ok": True, "name": name,
                                 "tx": tx, "ty": ty, "tz": tz, "targetlevel": tl})
            except Exception as ex:
                self._json(400, {"ok": False, "error": str(ex)})
            return
        if self.path.split("?")[0] == "/wp_add":
            try:
                n = int(self.headers.get("Content-Length", 0))
                p = json.loads(self.rfile.read(n))
                name, x, y = p["name"], int(p["x"]), int(p["y"])
                w, key = wp_file()
                nodes = w[key]
                if any((nd.get("Name") or "").lower() == name.lower() for nd in nodes):
                    self._json(400, {"ok": False, "error": f"'{name}' already exists"}); return
                allow = road_allowlist(nodes)
                snapped = snap_to_road(x, y, allow)
                if snapped is None:
                    self._json(400, {"ok": False,
                        "error": "not on a road tile (no waypoint-style tile within 4) — "
                                 "click ON the road, or [MarkWay in game for off-road"}); return
                sx, sy = snapped
                _, z = land_at(sx, sy)
                links = road_flood_connect(sx, sy, allow, nodes)
                nodes.append({"Name": name, "X": sx, "Y": sy, "Z": z, "Connects": links})
                save_wp(w)
                self._json(200, {"ok": True, "name": name, "x": sx, "y": sy, "z": z,
                                 "snapped": (sx, sy) != (x, y), "connects": links})
            except Exception as ex:
                self._json(400, {"ok": False, "error": str(ex)})
            return
        if self.path.split("?")[0] == "/wp_move":
            try:
                n = int(self.headers.get("Content-Length", 0))
                p = json.loads(self.rfile.read(n))
                name, x, y = p["name"], int(p["x"]), int(p["y"])
                w, key = wp_file()
                nodes = w[key]
                hit = next((nd for nd in nodes
                            if (nd.get("Name") or "").lower() == name.lower()), None)
                if hit is None:
                    self._json(404, {"ok": False, "error": f"'{name}' not found"}); return
                allow = road_allowlist(nodes)
                snapped = snap_to_road(x, y, allow)
                if snapped is None:
                    self._json(400, {"ok": False, "error": "not on a road tile"}); return
                hit["X"], hit["Y"] = snapped
                hit["Z"] = land_at(*snapped)[1]
                save_wp(w)
                self._json(200, {"ok": True, "name": name,
                                 "x": snapped[0], "y": snapped[1], "z": hit["Z"]})
            except Exception as ex:
                self._json(400, {"ok": False, "error": str(ex)})
            return
        if self.path.split("?")[0] == "/wp_del":
            try:
                n = int(self.headers.get("Content-Length", 0))
                p = json.loads(self.rfile.read(n))
                name = p["name"]
                w, key = wp_file()
                nodes = w[key]
                before = len(nodes)
                nodes[:] = [nd for nd in nodes
                            if (nd.get("Name") or "").lower() != name.lower()]
                if len(nodes) == before:
                    self._json(404, {"ok": False, "error": f"'{name}' not found"}); return
                for nd in nodes:
                    c = nd.get("Connects") or []
                    nd["Connects"] = [v for v in c if v.lower() != name.lower()]
                save_wp(w)
                self._json(200, {"ok": True, "name": name})
            except Exception as ex:
                self._json(400, {"ok": False, "error": str(ex)})
            return
        if self.path.split("?")[0] == "/wp_edge":
            try:
                n = int(self.headers.get("Content-Length", 0))
                p = json.loads(self.rfile.read(n))
                a, b = p["a"], p["b"]
                w, key = wp_file()
                nodes = w[key]
                na = next((nd for nd in nodes if nd["Name"].lower() == a.lower()), None)
                nb = next((nd for nd in nodes if nd["Name"].lower() == b.lower()), None)
                if not na or not nb:
                    self._json(404, {"ok": False, "error": "node not found"}); return
                ca = na.setdefault("Connects", [])
                cb = nb.setdefault("Connects", [])
                linked = any(v.lower() == b.lower() for v in ca) or                          any(v.lower() == a.lower() for v in cb)
                if linked:   # sever both directions
                    na["Connects"] = [v for v in ca if v.lower() != b.lower()]
                    nb["Connects"] = [v for v in cb if v.lower() != a.lower()]
                    action = "severed"
                else:        # one-sided add; loader makes it bidirectional
                    ca.append(nb["Name"])
                    action = "linked"
                save_wp(w)
                self._json(200, {"ok": True, "action": action, "a": a, "b": b})
            except Exception as ex:
                self._json(400, {"ok": False, "error": str(ex)})
            return
        if self.path.split("?")[0] == "/zones":
            try:
                n = int(self.headers.get("Content-Length", 0))
                payload = json.loads(self.rfile.read(n))
                zones = payload.get("zones", [])
                # light validation: name + >=3 integer points
                for z in zones:
                    assert z.get("Name") and isinstance(z.get("Points"), list) \
                           and len(z["Points"]) >= 3, "bad zone"
                    z["Points"] = [[int(p[0]), int(p[1])] for p in z["Points"]]
                    z.setdefault("Kind", "Portal")
                    if "Cost" in z:
                        try: z["Cost"] = float(z["Cost"])
                        except Exception: z.pop("Cost", None)
                save_zones(zones)
                self._json(200, {"ok": True, "count": len(zones)})
            except Exception as ex:
                self._json(400, {"ok": False, "error": str(ex)})
            return
        if self.path.split("?")[0] in ("/reload", "/genbots", "/genpks"):
            # Bump a token; EditorReloadWatcher in-game acts on the change.
            #   /reload  -> reload waypoints + destinations(+arrivals) + zones
            #   /genbots -> re-lay the whole bot population ([GenerateBots)
            #   /genpks  -> place the road-PK spawner set ([GeneratePKs)
            which = self.path.split("?")[0]
            req = (RELOAD_REQ if which == "/reload"
                   else PKS_REQ if which == "/genpks"
                   else GENBOTS_REQ)
            try:
                os.makedirs(os.path.dirname(req), exist_ok=True)
                tok = 0
                if os.path.exists(req):
                    try: tok = int((open(req).read().strip() or "0"))
                    except Exception: tok = 0
                tok += 1
                open(req, "w").write(str(tok))
                self._json(200, {"ok": True, "token": tok})
            except Exception as ex:
                self._json(400, {"ok": False, "error": str(ex)})
            return
        if self.path.split("?")[0] == "/livemap":
            # {"on": true, "seconds": 3} -> bump livemap_request.txt.
            # EditorReloadWatcher starts/stops the snapshot timer in-game.
            try:
                n = int(self.headers.get("Content-Length", 0))
                p = json.loads(self.rfile.read(n)) if n else {}
                on = bool(p.get("on", True))
                secs = float(p.get("seconds", 3)) if on else 0
                os.makedirs(os.path.dirname(LIVEMAP_REQ), exist_ok=True)
                tok = 0
                if os.path.exists(LIVEMAP_REQ):
                    try:
                        tok = int(open(LIVEMAP_REQ).read().split()[0])
                    except Exception:
                        tok = 0
                tok += 1
                open(LIVEMAP_REQ, "w").write(f"{tok} {secs:g}")
                self._json(200, {"ok": True, "token": tok, "on": on, "seconds": secs})
            except Exception as ex:
                self._json(400, {"ok": False, "error": str(ex)})
            return
        if self.path.split("?")[0] == "/spawn_add":
            try:
                n = int(self.headers.get("Content-Length", 0))
                p = json.loads(self.rfile.read(n))
                kind = p.get("kind")
                if kind not in SPAWN_KINDS:
                    self._json(400, {"ok": False,
                        "error": f"bad kind '{kind}'"}); return
                x, y = int(p["x"]), int(p["y"])
                what = p.get("what", [])
                if isinstance(what, str): what = [what]
                what = [w for w in (s.strip() for s in what) if w]
                # bot-lifecycle seeds may legitimately have no 'what'
                if not what and kind != "PlayerBotLifecycle":
                    self._json(400, {"ok": False,
                        "error": "need at least one type/behavior"}); return
                try: z = land_at(x, y)[1]
                except Exception: z = int(p.get("z", 0))
                spawns = load_spawns()
                rec = {
                    "Id": next_spawn_id(spawns),
                    "Kind": kind,
                    "Map": p.get("map", "Felucca"),
                    "X": x, "Y": y, "Z": z,
                    "What": what,
                    "Count": max(1, int(p.get("count", 1))),
                    "Range": max(0, int(p.get("range", 5))),
                    "MinDelay": float(p.get("mindelay", 5)),
                    "MaxDelay": float(p.get("maxdelay", 15)),
                    "Source": "custom",
                }
                spawns.append(rec)
                save_spawns(spawns)
                self._json(200, {"ok": True, "spawn": rec})
            except Exception as ex:
                self._json(400, {"ok": False, "error": str(ex)})
            return
        if self.path.split("?")[0] == "/spawn_move":
            try:
                n = int(self.headers.get("Content-Length", 0))
                p = json.loads(self.rfile.read(n))
                sid, x, y = int(p["id"]), int(p["x"]), int(p["y"])
                spawns = load_spawns()
                hit = next((s for s in spawns if int(s.get("Id", -1)) == sid), None)
                if hit is None:
                    self._json(404, {"ok": False, "error": "spawn not found"}); return
                try: z = land_at(x, y)[1]
                except Exception: z = hit.get("Z", 0)
                hit["X"], hit["Y"], hit["Z"] = x, y, z
                save_spawns(spawns)
                self._json(200, {"ok": True, "id": sid, "x": x, "y": y, "z": z})
            except Exception as ex:
                self._json(400, {"ok": False, "error": str(ex)})
            return
        if self.path.split("?")[0] == "/spawn_del":
            try:
                n = int(self.headers.get("Content-Length", 0))
                p = json.loads(self.rfile.read(n))
                sid = int(p["id"])
                spawns = load_spawns()
                before = len(spawns)
                spawns[:] = [s for s in spawns if int(s.get("Id", -1)) != sid]
                if len(spawns) == before:
                    self._json(404, {"ok": False, "error": "spawn not found"}); return
                save_spawns(spawns)
                self._json(200, {"ok": True, "id": sid, "remaining": len(spawns)})
            except Exception as ex:
                self._json(400, {"ok": False, "error": str(ex)})
            return
        if self.path.split("?")[0] == "/spawn_edit":
            try:
                n = int(self.headers.get("Content-Length", 0))
                p = json.loads(self.rfile.read(n))
                sid = int(p["id"])
                spawns = load_spawns()
                hit = next((s for s in spawns if int(s.get("Id", -1)) == sid), None)
                if hit is None:
                    self._json(404, {"ok": False, "error": "spawn not found"}); return
                if "kind" in p:
                    if p["kind"] not in SPAWN_KINDS:
                        self._json(400, {"ok": False, "error": "bad kind"}); return
                    hit["Kind"] = p["kind"]
                if "what" in p:
                    what = p["what"]
                    if isinstance(what, str): what = [what]
                    hit["What"] = [w for w in (s.strip() for s in what) if w]
                if "count" in p:    hit["Count"] = max(1, int(p["count"]))
                if "range" in p:    hit["Range"] = max(0, int(p["range"]))
                if "mindelay" in p: hit["MinDelay"] = float(p["mindelay"])
                if "maxdelay" in p: hit["MaxDelay"] = float(p["maxdelay"])
                save_spawns(spawns)
                self._json(200, {"ok": True, "spawn": hit})
            except Exception as ex:
                self._json(400, {"ok": False, "error": str(ex)})
            return
        self.send_error(404)

if __name__ == "__main__":
    print("Serving map at http://localhost:8777/map.html  (Ctrl+C to stop)")
    HTTPServer(("127.0.0.1", 8777), Handler).serve_forever()
