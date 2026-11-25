#!/usr/bin/env bash
# Usage: ./release.sh <Plugin>
# Builds the plugin, updates its repo.json entry, and puts the zip in dist/ ready for
#   gh release create <Plugin>-v<version> dist/<Plugin>.zip
set -euo pipefail
cd "$(dirname "$0")"
plugin="${1:?usage: ./release.sh <Plugin>}"

./build.sh "$plugin"
mkdir -p dist
cp "$plugin/bin/Release/$plugin/latest.zip" "dist/$plugin.zip"

python3 - "$plugin" <<'PY'
import json, sys, time

plugin = sys.argv[1]
with open(f"{plugin}/bin/Release/{plugin}/{plugin}.json", encoding="utf-8-sig") as f:
    built = json.load(f)
with open("repo.json", encoding="utf-8") as f:
    repo = json.load(f)

entry = next((e for e in repo if e["InternalName"] == plugin), None)
if entry is None:
    entry = {"InternalName": plugin}
    repo.append(entry)
for key in ("Author", "Name", "InternalName", "AssemblyVersion", "Punchline", "Description",
            "ApplicableVersion", "RepoUrl", "Tags", "DalamudApiLevel"):
    if key in built:
        entry[key] = built[key]
version = ".".join(built["AssemblyVersion"].split(".")[:3])
url = f"https://github.com/JustTaio/taiotools/releases/download/{plugin}-v{version}/{plugin}.zip"
entry.update(LoadPriority=0, IsHide=False, IsTestingExclusive=False, AcceptsFeedback=False,
             LastUpdate=int(time.time()),
             DownloadLinkInstall=url, DownloadLinkUpdate=url, DownloadLinkTesting=url)

with open("repo.json", "w", encoding="utf-8") as f:
    json.dump(repo, f, indent=2, ensure_ascii=False)
    f.write("\n")
print(f"repo.json -> {entry['Name']} {version}; tag {plugin}-v{version}")
PY
