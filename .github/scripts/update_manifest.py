import hashlib, json, sys
from datetime import datetime, timezone

version, zip_path, source_url = sys.argv[1], sys.argv[2], sys.argv[3]
checksum = hashlib.md5(open(zip_path, "rb").read()).hexdigest()

with open("manifest.json", encoding="utf-8") as f:
    manifest = json.load(f)

versions = [v for v in manifest[0]["versions"] if v["version"] != version]
versions.insert(0, {
    "version": version,
    "changelog": f"Version {version}",
    "targetAbi": "12.0.0.0",
    "sourceUrl": source_url,
    "checksum": checksum,
    "timestamp": datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
})
manifest[0]["versions"] = versions

with open("manifest.json", "w", encoding="utf-8") as f:
    json.dump(manifest, f, indent=2, ensure_ascii=False)
    f.write("\n")
