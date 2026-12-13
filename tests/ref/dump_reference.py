"""Dumps the ORIGINAL hoshi.py's filter graphs and ffmpeg commands as JSON, so the C# port
can be compared against it. Usage: python3 dump_reference.py /path/to/hoshi.py out.json"""
import importlib.util, json, sys, types
from pathlib import Path

# hoshi.py exits at import if tqdm is missing; a stub is enough because only pure functions are used.
sys.modules.setdefault("tqdm", types.SimpleNamespace(tqdm=object))
spec = importlib.util.spec_from_file_location("hoshi", sys.argv[1])
h = importlib.util.module_from_spec(spec)
spec.loader.exec_module(h)

out = {"graphs": [], "cmds": []}
for name in h.PROFILES:
    for ch in (3, 4, 5, 6, 8):
        for want21 in (True, False):
            g, o20, o21 = h.build_filter_graph(name, "[0:1]", ch, "", 9.0, want21)
            out["graphs"].append({"profile": name, "ch": ch, "want21": want21, "graph": g, "o20": o20, "o21": o21})
            g2, _, _ = h.build_filter_graph(name, "[s2]", ch, "p2_", 6.5, want21)
            out["graphs"].append({"profile": name, "ch": ch, "want21": want21, "prefix": "p2_", "src": "[s2]",
                                  "depth": 6.5, "graph": g2})

orig_sets = {
    "plain":  [{"index": 1, "channels": 6, "language": "eng", "title": "", "generated": False}],
    "multi":  [{"index": 1, "channels": 8, "language": None, "title": "", "generated": False},
               {"index": 2, "channels": 2, "language": "eng", "title": "Commentary", "generated": False}],
}
for prof in h.PROFILES:
    for sname, originals in orig_sets.items():
        for outname, subs, cover in (("o.mkv", [], ()), ("o.mkv", ["mov_text", "subrip"], (1,)), ("o.mp4", [], ())):
            cmd = h.build_cmd(Path("in.mp4"), Path(outname), originals, prof, 9.0, "eng", subs, cover)
            out["cmds"].append({"profile": prof, "set": sname, "out": outname, "subs": subs, "cover": list(cover), "cmd": cmd})
json.dump(out, open(sys.argv[2], "w"))
print(len(out["graphs"]), "graphs,", len(out["cmds"]), "commands")
