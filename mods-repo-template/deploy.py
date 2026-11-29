#!/usr/bin/env python3
"""Deploys the mods under mods/ to this repository's GitHub Pages site, where MMUCS's Mods view installs them from.

    ./deploy.py                 pack each changed mod, commit, push and wait for Pages to serve it
    ./deploy.py --dry-run       say what would be packed, change nothing
    ./deploy.py --no-push       pack and commit, don't push
    ./deploy.py import DIR...   copy mod folders (mprobe mods --strip's output, or _mods/<id>) into mods/

Each mods/<id>/ is a mod folder as it goes in _mods beside the game, with its mod.json. A mod is packed into
zips/<id>-<version>.zip, and its entry in mods.json gets the zip's SHA-256 and size, when its files differ from
the zip already published for it. Its "version" must then be newer than the published one, since the Mods view
offers an update only when it is (--force replaces a version as it is). The old zip is removed.

An empty folder (music/ that players fill, a hi-res mod's rooms) keeps a .gitkeep, since git keeps no empty
folders; the zip leaves it out and holds the folder itself. Audio files are never published, and pictures only
with --allow-pictures: check they're your own work and not the game's art (mprobe mods --strip makes overlays).

"description" in a mod.json may be a string or an array of lines, joined with a space; a line ending in "\\n"
ends there. mods.json gets the joined text.
"""

import argparse
import hashlib
import io
import json
import re
import shutil
import subprocess
import sys
import time
import urllib.request
import zipfile
from pathlib import Path

ROOT = Path(__file__).resolve().parent
MODS = ROOT / "mods"
ZIPS = ROOT / "zips"
INDEX = ROOT / "mods.json"
KEEP = ".gitkeep"
AUDIO = {".flac", ".wav", ".ogg", ".mp3", ".opus"}
PICTURES = {".png", ".jpg", ".jpeg", ".webp", ".bmp"}
STAMP = (1980, 1, 1, 0, 0, 0)  # every entry's date, so a zip of the same files is the same bytes


def fail(message):
    print(f"deploy: {message}", file=sys.stderr)
    sys.exit(1)


def is_folder_name(name):
    """As MMUCS's ModRepository.IsFolderName: a plain name a folder under _mods can have."""
    return (bool(name.strip()) and len(name) <= 100 and not name.startswith(".")
            and not re.search(r'[/\\:<>"|?*\x00-\x1f]', name))


def description(mod):
    """As MMUCS's ModRepository.Description: a string, or lines joined with a space, a line ending in \\n ending there."""
    d = mod.get("description")
    if isinstance(d, str):
        return d
    if not isinstance(d, list):
        return ""
    text = ""
    for line in d:
        if not isinstance(line, str) or not line.strip(" \t"):
            continue
        if text and not text.endswith("\n"):
            text += " "
        text += line.strip(" \t")
    return text.rstrip()


def category(mod, folder):
    """As MMUCS's ModRepository.CategoryOf, unless mod.json gives one."""
    if isinstance(mod.get("category"), str) and mod["category"]:
        return mod["category"]
    kinds = []
    if mod.get("widescreen") is True:
        kinds.append("Widescreen")
    scale = mod.get("scale")
    if isinstance(scale, (int, float)) and scale > 1:
        kinds.append("Hi-res")
    else:
        if "tracks" in mod:
            kinds.append("Music")
        if (folder / "rooms").is_dir():
            kinds.append("Images")
    return ", ".join(kinds) or "Other"


def version_key(v):
    parts = v.lstrip("v").split(".")
    return tuple(int(p) for p in parts) if all(p.isdigit() for p in parts) else None


def is_newer(available, installed):
    """As MMUCS's ModRepository.IsNewer."""
    if not available:
        return False
    if not installed:
        return True
    a, b = version_key(available), version_key(installed)
    return a > b if a is not None and b is not None else available.lower() != installed.lower()


def contents(folder):
    """The mod's folders and files as they go in its zip, by path under the mod's folder: None for a folder, else its bytes."""
    found = {}
    for path in sorted(folder.rglob("*")):
        rel = path.relative_to(folder).as_posix()
        if path.is_dir():
            found[rel + "/"] = None
        elif path.name != KEEP:
            found[rel] = path.read_bytes()
    return found


def zip_contents(file):
    with zipfile.ZipFile(file) as z:
        names = z.namelist()
        prefix = "" if "mod.json" in names else next((n[: -len("mod.json")] for n in names if n.endswith("/mod.json") and n.count("/") == 1), "")
        return {n[len(prefix):]: (None if n.endswith("/") else z.read(n)) for n in names if n.startswith(prefix) and n != prefix}


def make_zip(mod_id, found):
    buffer = io.BytesIO()
    with zipfile.ZipFile(buffer, "w") as z:
        for rel, data in sorted(found.items(), key=lambda kv: (kv[1] is not None, kv[0])):
            info = zipfile.ZipInfo(f"{mod_id}/{rel}", STAMP)
            if data is None:
                info.external_attr = (0o40755 << 16) | 0x10
                z.writestr(info, b"")
            else:
                info.external_attr = 0o644 << 16
                info.compress_type = zipfile.ZIP_DEFLATED
                z.writestr(info, data, compresslevel=9)
    return buffer.getvalue()


def keep_empty_folders(folder, dry_run):
    """A .gitkeep in each empty folder, so git keeps it."""
    for d in [folder, *sorted(p for p in folder.rglob("*") if p.is_dir())]:
        if not any(d.iterdir()):
            print(f"  {d.relative_to(ROOT)}/: empty, given a {KEEP}")
            if not dry_run:
                (d / KEEP).touch()


def git(*args, check=True):
    return subprocess.run(["git", "-C", str(ROOT), *args], check=check, text=True, capture_output=True).stdout


def pages_url():
    remote = git("remote", "get-url", "origin", check=False).strip()
    m = re.search(r"github\.com[:/]([^/]+)/([^/]+?)(?:\.git)?$", remote)
    if not m:
        return None
    owner, repo = m.groups()
    return f"https://{owner}.github.io/" if repo.lower() == f"{owner.lower()}.github.io" else f"https://{owner}.github.io/{repo}/"


def wait_for_pages(expect):
    """Polls the live mods.json until it lists each packed mod at its new version."""
    base = pages_url()
    if not base:
        print("no GitHub remote: not waiting for Pages")
        return
    url = base + "mods.json"
    print(f"waiting for {url} (Ctrl+C stops waiting; the push is done)")
    deadline = time.time() + 600
    while time.time() < deadline:
        try:
            req = urllib.request.Request(f"{url}?t={int(time.time())}", headers={"Cache-Control": "no-cache"})
            with urllib.request.urlopen(req, timeout=20) as r:
                live = {m.get("id"): m.get("version") for m in json.load(r).get("mods", [])}
            behind = {i: v for i, v in expect.items() if live.get(i) != v}
            if not behind:
                print("live: " + ", ".join(f"{i} {v}" for i, v in expect.items()))
                return
        except Exception as ex:  # a first deploy 404s for a while
            behind = {"": str(ex)}
        time.sleep(10)
    fail(f"Pages still doesn't serve {', '.join(f'{i} {v}' for i, v in expect.items())} after 10 minutes; "
         "see gh run list, or the repository's Settings ▸ Pages")


def deploy(args):
    if not MODS.is_dir():
        fail(f"no {MODS.relative_to(ROOT)}/ folder: ./deploy.py import <mod folder> first")
    index = json.loads(INDEX.read_text(encoding="utf-8")) if INDEX.exists() else {"name": "MMUCS mods", "mods": []}
    entries = {m["id"]: m for m in index.get("mods", []) if isinstance(m, dict) and "id" in m}
    changed, problems, removed = [], [], []
    writes, deletes = [], []  # done once every mod has passed, so a problem leaves the repository as it was

    folders = sorted((p for p in MODS.iterdir() if p.is_dir()), key=lambda p: p.name.lower())
    for folder in folders:
        mod_id = folder.name
        file = folder / "mod.json"
        if not file.exists():
            print(f"{mod_id}: no mod.json: left out")
            continue
        if not is_folder_name(mod_id):
            problems.append(f"{mod_id}: not a name a mod folder can have")
            continue
        try:
            mod = json.loads(file.read_text(encoding="utf-8"))
        except json.JSONDecodeError as ex:
            problems.append(f"{mod_id}/mod.json: {ex}")
            continue
        version = mod.get("version") if isinstance(mod.get("version"), str) and mod["version"] else "1.0.0"
        keep_empty_folders(folder, args.dry_run)  # only adds .gitkeeps, which the zips leave out
        found = contents(folder)
        audio = [r for r, d in found.items() if d is not None and Path(r).suffix.lower() in AUDIO]
        if audio:
            problems.append(f"{mod_id}: audio files aren't published (players add their own): {', '.join(audio)}")
            continue
        old = entries.get(mod_id)
        entry = {
            "id": mod_id,
            "name": mod["name"] if isinstance(mod.get("name"), str) and mod["name"] else mod_id,
            "category": category(mod, folder),
            "version": version,
            "description": description(mod),
        }
        for field in ("name", "description"):
            if field not in mod:
                print(f"{mod_id}: no \"{field}\" in mod.json, the list shows {'the folder name' if field == 'name' else 'nothing'}")
        old_zip = ROOT / old["zip"] if old and isinstance(old.get("zip"), str) and "://" not in old["zip"] else None
        same_files = old_zip is not None and old_zip.exists() and zip_contents(old_zip) == found
        if old and old.get("version") == version and same_files and not args.force:
            listing = {k: old.get(k) for k in entry}
            if listing != entry:
                print(f"{mod_id} {version}: files as published; its listing changes ({', '.join(k for k in entry if listing[k] != entry[k])})")
                old.update(entry)
                changed.append((mod_id, version, "listing"))
            else:
                print(f"{mod_id} {version}: as published")
            continue
        if old and not args.force and not is_newer(version, old.get("version", "")):
            problems.append(f"{mod_id}: changed since {old.get('version')} was published; raise \"version\" in "
                            f"mods/{mod_id}/mod.json (or --force to replace {version} as it is)")
            continue
        pictures = [r for r, d in found.items() if d is not None and Path(r).suffix.lower() in PICTURES]
        if pictures and not args.allow_pictures:
            problems.append(f"{mod_id}: {len(pictures)} pictures ({', '.join(pictures[:3])}{', …' if len(pictures) > 3 else ''}); "
                            "check they're your own work, not the game's art, then pass --allow-pictures")
            continue
        data = make_zip(mod_id, found)
        zip_rel = f"zips/{mod_id}-{version}.zip"
        entry.update({"zip": zip_rel, "sha256": hashlib.sha256(data).hexdigest(), "size": len(data)})
        files = sum(1 for d in found.values() if d is not None)
        was = f" (was {old.get('version')})" if old else " (new)"
        print(f"{mod_id} {version}{was}: {zip_rel}, {files} files, {len(found) - files} folders, {len(data) / 1024:.1f} KB, {entry['category']}")
        writes.append((ROOT / zip_rel, data))
        if old_zip is not None and old_zip.exists() and old_zip.resolve() != (ROOT / zip_rel).resolve():
            deletes.append(old_zip)
            print(f"  removes {old_zip.relative_to(ROOT)}")
        entries[mod_id] = entry
        changed.append((mod_id, version, "zip"))

    ids = {f.name for f in folders if (f / "mod.json").exists()}
    for mod_id in sorted(set(entries) - ids, key=str.lower):
        if args.prune:
            gone = entries.pop(mod_id)
            print(f"{mod_id}: no folder under mods/: taken out of mods.json")
            if isinstance(gone.get("zip"), str) and (ROOT / gone["zip"]).exists():
                deletes.append(ROOT / gone["zip"])
            removed.append(mod_id)
        else:
            print(f"{mod_id}: in mods.json without a folder under mods/: kept (--prune takes it out)")

    if problems:
        for p in problems:
            print(f"problem: {p}", file=sys.stderr)
        fail("nothing written; fix these and run it again")
    if not changed and not removed:
        print("nothing to deploy")
        return
    index["mods"] = sorted(entries.values(), key=lambda m: m["id"].lower())
    if args.dry_run:
        print("dry run: nothing written")
        return
    ZIPS.mkdir(exist_ok=True)
    for file, data in writes:
        file.write_bytes(data)
    for file in deletes:
        file.unlink()
    INDEX.write_text(json.dumps(index, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")

    git("add", "-A", "--", "mods", "zips", "mods.json")
    if not git("diff", "--cached", "--name-only").strip():
        print("nothing to commit")
        return
    message = args.message or "mods: " + ", ".join(
        [f"{i} {v}" + (" listing" if kind == "listing" else "") for i, v, kind in changed] + [f"{i} taken down" for i in removed])
    git("commit", "-q", "-m", message)
    print(f"committed: {message}")
    if args.no_push:
        print("not pushed (--no-push): git push, then the Mods view sees it once Pages has rebuilt")
        return
    subprocess.run(["git", "-C", str(ROOT), "push", "-q"], check=True)
    print("pushed")
    if not args.no_wait:
        wait_for_pages({i: v for i, v, _ in changed})


def import_mods(args):
    """Copies mod folders into mods/<id>, replacing what's there, without audio and (unless allowed) pictures."""
    for src in map(Path, args.folders):
        src = src.expanduser().resolve()
        if not (src / "mod.json").exists():
            fail(f"{src}: no mod.json, not a mod folder")
        if not is_folder_name(src.name):
            fail(f"{src.name}: not a name a mod folder can have")
        dest = MODS / src.name
        left_out = {"audio": 0, "pictures": 0}
        print(f"{src} -> {dest.relative_to(ROOT)}")
        if args.dry_run:
            continue
        if dest.exists():
            shutil.rmtree(dest)
        dest.mkdir(parents=True)
        for path in sorted(src.rglob("*")):
            to = dest / path.relative_to(src)
            if path.is_dir():
                to.mkdir(parents=True, exist_ok=True)
            elif path.suffix.lower() in AUDIO:
                left_out["audio"] += 1
            elif path.suffix.lower() in PICTURES and not args.allow_pictures:
                left_out["pictures"] += 1
            else:
                shutil.copy2(path, to)
        for kind, n in left_out.items():
            if n:
                print(f"  left out {n} {kind}" + (" (--allow-pictures keeps them)" if kind == "pictures" else ""))
        keep_empty_folders(dest, False)


def main():
    parser = argparse.ArgumentParser(description=__doc__.split("\n\n")[0], formatter_class=argparse.RawDescriptionHelpFormatter,
                                     epilog="\n\n".join(__doc__.split("\n\n")[1:]))
    parser.add_argument("--dry-run", action="store_true", help="say what would happen, change nothing")
    parser.add_argument("--allow-pictures", action="store_true", help="publish (or import) PNGs and JPEGs")
    sub = parser.add_subparsers(dest="command")
    imp = sub.add_parser("import", help="copy mod folders into mods/")
    imp.add_argument("folders", nargs="+")
    imp.add_argument("--dry-run", action="store_true", default=argparse.SUPPRESS)
    imp.add_argument("--allow-pictures", action="store_true", default=argparse.SUPPRESS)
    parser.add_argument("--no-push", action="store_true", help="commit, don't push")
    parser.add_argument("--no-wait", action="store_true", help="don't wait for Pages to serve it")
    parser.add_argument("--force", action="store_true", help="repack mods whose version isn't raised")
    parser.add_argument("--prune", action="store_true", help="take mods without a folder under mods/ out of mods.json")
    parser.add_argument("-m", "--message", help="the commit message (default: mods: <id> <version>, …)")
    args = parser.parse_args()
    if args.command == "import":
        import_mods(args)
    else:
        deploy(args)


if __name__ == "__main__":
    main()
