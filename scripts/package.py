"""Packages the plugin for a Jellyfin plugin repository.

Writes <out>/jellyfin-share_<version>.zip (the plugin DLL) and <out>/manifest.json: the previous manifest, if
given, with this version added or replaced. Metadata comes from build.yaml. Jellyfin checks the zip against
the manifest's MD5 checksum and writes the plugin's meta.json itself when it installs the zip.

    python3 scripts/package.py --dll <path> --tag v0.3.0.0 --base-url <release download URL> \
        [--previous manifest.json] --out <dir>
"""
import argparse
import datetime
import hashlib
import json
import os
import re
import sys
import zipfile

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))


def read_build_yaml(path):
    """Reads the flat keys of build.yaml: plain or quoted scalars, and folded (>) blocks. Lists are skipped."""
    values = {}
    lines = open(path, encoding="utf-8").read().splitlines()
    i = 0
    while i < len(lines):
        match = re.match(r"^([A-Za-z]+):\s*(.*)$", lines[i])
        i += 1
        if not match:
            continue
        key, value = match.groups()
        if value == ">":
            block = []
            while i < len(lines) and (lines[i].startswith(" ") or not lines[i].strip()):
                block.append(lines[i].strip())
                i += 1
            values[key] = " ".join(part for part in block if part)
        elif value:
            values[key] = value.strip().strip('"')
    return values


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--dll", required=True)
    parser.add_argument("--tag", required=True, help="release tag, v<version>")
    parser.add_argument("--base-url", required=True, help="URL the zip is downloaded from, without the file name")
    parser.add_argument("--previous", help="manifest.json of the previous release")
    parser.add_argument("--out", required=True)
    args = parser.parse_args()

    meta = read_build_yaml(os.path.join(ROOT, "build.yaml"))
    version = meta["version"]
    if args.tag != "v" + version:
        sys.exit(f"Tag {args.tag} does not match version {version} in build.yaml")
    csproj = open(os.path.join(ROOT, "Jellyfin.Plugin.JellyfinShare", "Jellyfin.Plugin.JellyfinShare.csproj"), encoding="utf-8").read()
    if f"<AssemblyVersion>{version}</AssemblyVersion>" not in csproj:
        sys.exit(f"AssemblyVersion in the project file is not {version}")

    os.makedirs(args.out, exist_ok=True)
    zip_name = f"jellyfin-share_{version}.zip"
    zip_path = os.path.join(args.out, zip_name)
    with zipfile.ZipFile(zip_path, "w", zipfile.ZIP_DEFLATED) as archive:
        archive.write(args.dll, os.path.basename(args.dll))
    checksum = hashlib.md5(open(zip_path, "rb").read()).hexdigest()

    entry = {
        "version": version,
        "changelog": meta.get("changelog", ""),
        "targetAbi": meta["targetAbi"],
        "sourceUrl": f"{args.base_url.rstrip('/')}/{zip_name}",
        "checksum": checksum,
        "timestamp": datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
    }
    versions = []
    if args.previous and os.path.exists(args.previous):
        for package in json.load(open(args.previous, encoding="utf-8")):
            if package.get("guid") == meta["guid"]:
                versions = [v for v in package.get("versions", []) if v.get("version") != version]
    versions.append(entry)
    versions.sort(key=lambda v: tuple(int(part) for part in v["version"].split(".")), reverse=True)

    manifest = [{
        "guid": meta["guid"],
        "name": meta["name"],
        "description": meta.get("description", ""),
        "overview": meta.get("overview", ""),
        "owner": meta.get("owner", ""),
        "category": meta.get("category", "General"),
        "imageUrl": meta.get("imageUrl", ""),
        "versions": versions,
    }]
    with open(os.path.join(args.out, "manifest.json"), "w", encoding="utf-8") as f:
        json.dump(manifest, f, indent=2)
        f.write("\n")
    print(f"{zip_path} (md5 {checksum}), manifest with {len(versions)} version(s)")


if __name__ == "__main__":
    main()
