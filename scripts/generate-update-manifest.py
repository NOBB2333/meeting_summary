#!/usr/bin/env python3
"""Generate update.json for an OpenCap GitHub Release.

Mirrors the clean update.json schema used by Octopus:
  {
    "schema": 1,
    "version": "3.0.0",
    "channel": "stable",
    "publishedAt": "2026-12-27T03:00:00Z",
    "notesUrl": "https://github.com/NOBB2333/meeting_summary/releases/tag/v3.0.0",
    "assets": {
      "osx-arm64": { "name": "...", "url": "...", "size": 123, "sha256": "..." },
      "osx-x64":   { ... },
      "win-x64":   { ... },
      "win-arm64": { ... }
    }
  }

Usage:
  python3 scripts/generate-update-manifest.py --tag v3.0.0 --dist release-assets --repo NOBB2333/meeting_summary
"""
import argparse
import datetime
import hashlib
import json
import os
import re
import sys

SEMVER = re.compile(r"^v?(\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?)$")
ASSET_RE = re.compile(
    r"^OpenCap-(?P<ver>[^-]+(?:-[0-9A-Za-z.]+)*)-(?P<rid>(?:osx|win)-(?:arm64|x64))(?P<ext>\.dmg|\.zip)$"
)


def sha256_file(path: str) -> str:
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for chunk in iter(lambda: f.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    parser.add_argument("--tag", required=True, help="Release tag (e.g. v3.0.0)")
    parser.add_argument("--dist", required=True, help="Directory holding OpenCap-*.dmg / OpenCap-*.zip")
    parser.add_argument("--out", default=None, help="Output file path (default: <dist>/update.json)")
    parser.add_argument("--repo", default="NOBB2333/meeting_summary", help="GitHub owner/repo")
    parser.add_argument("--published-at", default=None, help="ISO-8601 UTC timestamp")
    args = parser.parse_args()

    m = SEMVER.match(args.tag.strip())
    if not m:
        print(f"Invalid tag/version: {args.tag}", file=sys.stderr)
        return 2

    version = m.group(1)
    tag = f"v{version}"
    channel = "preview" if "-" in version else "stable"
    base_url = f"https://github.com/{args.repo}/releases/download/{tag}"

    # Pick preferred package per target: .dmg for macOS users, .zip for Windows
    picked: dict[str, tuple[int, str]] = {}
    for name in sorted(os.listdir(args.dist)):
        full = os.path.join(args.dist, name)
        if not os.path.isfile(full):
            continue
        if not name.startswith(f"OpenCap-{version}-"):
            continue
        am = ASSET_RE.match(name)
        if not am:
            continue
        rid = am.group("rid")
        ext = am.group("ext")
        priority = 0 if (rid.startswith("osx-") and ext == ".dmg") or (rid.startswith("win-") and ext == ".zip") else 1
        if rid not in picked or priority < picked[rid][0]:
            picked[rid] = (priority, name)

    if not picked:
        print(f"No OpenCap-{version}-* packages found in {args.dist}", file=sys.stderr)
        return 1

    assets = {}
    for rid in sorted(picked):
        name = picked[rid][1]
        full = os.path.join(args.dist, name)
        assets[rid] = {
            "name": name,
            "url": f"{base_url}/{name}",
            "size": os.path.getsize(full),
            "sha256": sha256_file(full),
        }

    published_at = args.published_at or (
        datetime.datetime.now(datetime.timezone.utc).replace(microsecond=0).isoformat().replace("+00:00", "Z")
    )
    manifest = {
        "schema": 1,
        "version": version,
        "channel": channel,
        "publishedAt": published_at,
        "notesUrl": f"https://github.com/{args.repo}/releases/tag/{tag}",
        "assets": assets,
    }

    out_path = args.out or os.path.join(args.dist, "update.json")
    os.makedirs(os.path.dirname(os.path.abspath(out_path)), exist_ok=True)
    with open(out_path, "w", encoding="utf-8", newline="\n") as f:
        json.dump(manifest, f, indent=2, ensure_ascii=False)
        f.write("\n")

    print(f"Generated {out_path} (v{version}, {channel}) with targets: {', '.join(sorted(assets))}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
