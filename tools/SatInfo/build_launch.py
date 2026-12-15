"""Builds src/SDRCrew.Web/Services/Satellite/Data/sat_launch.json from CelesTrak's public SATCAT (satcat.csv).
Usage: python -I build_launch.py <satcat.csv> <sat_info.json> <output.json>
Only the NORAD numbers that sat_info.json describes are kept (launch date, launch-site code, owner code, designator, decay date, status)."""
import csv, json, sys
satcat, info, out = sys.argv[1:4]
ids = {e["n"] for e in json.load(open(info, encoding="utf-8"))["satellites"]}
res = {}
for r in csv.DictReader(open(satcat, encoding="utf-8")):
    n = int(r["NORAD_CAT_ID"])
    if n in ids:
        res[str(n)] = {"id": r["OBJECT_ID"], "name": r["OBJECT_NAME"], "owner": r["OWNER"], "date": r["LAUNCH_DATE"], "site": r["LAUNCH_SITE"], "decay": r["DECAY_DATE"], "ops": r["OPS_STATUS_CODE"]}
json.dump({"source": "CelesTrak SATCAT (celestrak.org/satcat)", "satellites": res}, open(out, "w", encoding="utf-8"), ensure_ascii=False, indent=0)
print(len(res), "of", len(ids))
