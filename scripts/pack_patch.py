#!/usr/bin/env python3
"""Build a lightweight Windows patch zip (MuseLauncher-win-x64-v<ver>-patch.zip)
from a self-contained dotnet publish directory.

Includes only MuseLauncher.* and non-runtimepack NuGet assets listed in
MuseLauncher.deps.json, plus an update-manifest.json with SHA-256 checksums.
"""
from __future__ import annotations

import hashlib
import json
import sys
import zipfile
from pathlib import Path

BASE_APP_FILES = [
    "MuseLauncher.exe",
    "MuseLauncher.dll",
    "MuseLauncher.Core.dll",
    "MuseLauncher.deps.json",
    "MuseLauncher.runtimeconfig.json",
    "MuseLauncher.pdb",
    "MuseLauncher.Core.pdb",
]


def select_patch_files(publish_dir: Path) -> list[str]:
    selected: dict[str, str] = {name.lower(): name for name in BASE_APP_FILES}
    deps_path = publish_dir / "MuseLauncher.deps.json"
    if deps_path.is_file():
        deps = json.loads(deps_path.read_text(encoding="utf-8"))
        for target_pkgs in (deps.get("targets") or {}).values():
            if not isinstance(target_pkgs, dict):
                continue
            for pkg_name, pkg_val in target_pkgs.items():
                if pkg_name.lower().startswith("runtimepack.") or not isinstance(pkg_val, dict):
                    continue
                for section in ("runtime", "native"):
                    assets = pkg_val.get(section)
                    if not isinstance(assets, dict):
                        continue
                    for asset_path in assets.keys():
                        leaf = Path(asset_path.replace("\\", "/")).name
                        if leaf:
                            selected.setdefault(leaf.lower(), leaf)
    return sorted(selected.values(), key=str.lower)


def sha256_file(path: Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as f:
        for chunk in iter(lambda: f.read(65536), b""):
            h.update(chunk)
    return h.hexdigest()


def build_patch(publish_dir: Path, version: str, output_zip: Path, runtime_framework: str = "net8.0") -> None:
    if not publish_dir.is_dir():
        raise SystemExit(f"Publish directory not found: {publish_dir}")

    version = version.lstrip("vV").strip()
    candidates = select_patch_files(publish_dir)
    manifest_files: list[dict[str, object]] = []
    files_to_pack: list[tuple[str, Path]] = []

    for name in candidates:
        full_path = publish_dir / name
        if not full_path.is_file():
            continue
        manifest_files.append({
            "path": name,
            "sha256": sha256_file(full_path),
            "size": full_path.stat().st_size,
        })
        files_to_pack.append((name, full_path))

    if not manifest_files:
        raise SystemExit(f"No patch payload files found in {publish_dir}")

    manifest = {
        "schemaVersion": 1,
        "kind": "patch",
        "version": version,
        "runtimeFramework": runtime_framework,
        "entryExecutable": "MuseLauncher.exe",
        "files": manifest_files,
    }

    output_zip.parent.mkdir(parents=True, exist_ok=True)
    with zipfile.ZipFile(output_zip, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=9) as zf:
        for rel_name, full_path in files_to_pack:
            zf.write(full_path, arcname=rel_name)
        zf.writestr("update-manifest.json", json.dumps(manifest, indent=2) + "\n")

    size_mb = output_zip.stat().st_size / (1024 * 1024)
    print(f"Created patch package: {output_zip} ({len(manifest_files)} files, {size_mb:.2f} MB)")


def main(argv: list[str]) -> int:
    if len(argv) < 3:
        print("Usage: pack_patch.py <publish_dir> <version> [output_zip]", file=sys.stderr)
        return 2
    publish_dir = Path(argv[1])
    version = argv[2].lstrip("vV").strip()
    output_zip = Path(argv[3]) if len(argv) >= 4 else publish_dir.parent / f"MuseLauncher-win-x64-v{version}-patch.zip"
    build_patch(publish_dir, version, output_zip)
    return 0


if __name__ == "__main__":
    raise SystemExit(main(sys.argv))
