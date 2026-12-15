"""Merges the translated chunks in out/ into src/SDRCrew.Web/Services/SigId/sigid_it.json.
Usage: python merge.py <path to data.sqlite of the Artemis-DB version that was translated>
Each entry: name -> {"h": sha1(english)[:12], "t": italian}. The program shows the Italian text only while the hash still matches."""
import glob, hashlib, json, os, sqlite3, sys

here = os.path.dirname(os.path.abspath(__file__))
db = sqlite3.connect(sys.argv[1])
english = dict(db.execute("select NAME, DESCRIPTION from signals"))
out, missing = {}, 0
for f in sorted(glob.glob(os.path.join(here, "out", "part*.json"))):
    for e in json.load(open(f, encoding="utf-8")):
        en = english.get(e["name"])
        if en is None or not e["it"].strip():
            missing += 1
            continue
        out[e["name"]] = {"h": hashlib.sha1(en.encode("utf-8")).hexdigest()[:12].lower(), "t": e["it"]}
print(len(out), "translated,", len(english) - len(out), "left in English,", missing, "skipped")
dest = os.path.join(here, "..", "..", "src", "SDRCrew.Web", "Services", "SigId", "sigid_it.json")
json.dump(out, open(dest, "w", encoding="utf-8"), ensure_ascii=False, separators=(",", ":"))
print(os.path.getsize(dest), "bytes")
