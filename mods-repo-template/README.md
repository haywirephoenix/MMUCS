# A mods repository for MMUCS

A GitHub Pages site that lists mods for MMUCS's Mods view to install. MMUCS reads `mods.json`; `index.html` shows the same list to people browsing.

```
mods.json                     the list MMUCS reads
index.html                    the page people see
mods/<id>/                    each mod's folder, as it goes in _mods
zips/<id>-<version>.zip       each mod's folder, zipped (deploy.py writes these)
tester/<id>/                  tester versions, never committed (deploy.py encrypts them)
tester.json.enc               the tester versions' list, encrypted
zips/tester/<hash>.bin        each tester version's zip, encrypted
deploy.py                     publishes the mods under mods/ and tester/
.gitignore                    keeps tester/ and .tester-key out of git
.nojekyll                     serve the files as they are
```

## Start your own

1. Make a new repository on GitHub and copy this folder's files into it. Call it `<you>.github.io` for the site to be at `https://<you>.github.io/`; any other name serves it at `https://<you>.github.io/<name>/`.
2. In the repository's **Settings ▸ Pages**, serve from the main branch's root folder.
3. In MMUCS: open the game window, press **Mods**, and in **Settings** set the repository to `https://<you>.github.io/<name>/mods.json`. **Test** reads it.

## Add or update a mod

Mods are folders under `_mods` beside the game, each with a `mod.json` (see "Mods" in MMUCS's `tools/mprobe/README.md`). This repository keeps them under `mods/<id>/`, laid out as they go in `_mods`, and `deploy.py` publishes them. Give the `mod.json` what the list shows:

```json
{ "enabled": true, "name": "Wide screen", "version": "1.1.0", "category": "Images",
  "description": [
    "Haggis' caber reaches past the edge of the 640 screen.",
    "Each line of the array is joined to the next with a space;\n\n",
    "a line ending in \\n ends there, so this one starts a paragraph."
  ] }
```

`description` may be a plain string too.

Bring a mod in from the game, without the game's own art or music, then publish it:

```bash
mprobe mods --strip WideScreenMod --out shared   # from MMUCS's source: a copy without the game's art or music
./deploy.py import shared/WideScreenMod          # into mods/WideScreenMod, leaving out audio and pictures
./deploy.py --dry-run                            # what would be packed
./deploy.py                                      # pack, commit, push, and wait for Pages to serve it
```

After that, edit the mod in `mods/<id>/`, raise its `version` and run `./deploy.py` again. MMUCS offers an update only when a mod's `version` is newer than the installed one, so `deploy.py` refuses a changed mod whose version isn't raised. `--force` replaces a changed mod at its version, for a change players needn't be offered, such as a description; mods that haven't changed are left alone. It packs only the mods whose files differ from their published zip, writes `zips/<id>-<version>.zip` and its `mods.json` entry with the zip's SHA-256 and size, and removes the old zip. `--no-push` stops after the commit, `-m` gives the commit message, and `--prune` takes out the mods that no longer have a folder.

- **Empty folders** (a music mod's `music/` that players fill, a hi-res mod's rooms) get a `.gitkeep`, since git keeps no empty folders. The zip leaves it out and holds the folder itself, so it's made on install.
- **Audio** is never published. **Pictures**, image packs (`images.mmpack`) included, are published only with `--allow-pictures`: check they're your own work. `mprobe mods --strip` turns object images and costume cels into overlays drawn over the player's own game, so the zips hold only your work. It leaves out a hi-res mod's pictures, which are the game's art upscaled: share how you made those instead.

## Tester versions

Put a mod for testers in `tester/<id>/` (laid out like `mods/<id>/`; it may share a public mod's id) and the tester key in `.tester-key` (or `MMUCS_TESTER_KEY`), then run `./deploy.py`. It zips and encrypts each one into `zips/tester/`, lists them in `tester.json.enc` (encrypted too), and points `mods.json` at that with `"tester"`. Testers type the key in the Mods view's **Settings ▸ Tester key**: the tester versions then show in the list (as *Tester*), in place of public ones unless those are newer. Without the key nothing of them shows, not even their names.

`tester/` and `.tester-key` stay out of git (`.gitignore`); deploy.py won't run tester mods unless `tester/` is ignored. To change the key, run `./deploy.py --new-tester-key` with the new one, and give testers the new key.

Each `mods.json` entry has the zip's SHA-256, and MMUCS checks every download against it. `mprobe mods --pack shared --to <repo>` packs into a repository too, without `mods/` or the version check.

## mods.json

```json
{ "name": "My MMUCS mods",
  "mods": [
    { "id": "WideScreenMod", "name": "Wide screen", "category": "Images", "version": "1.1.0",
      "description": "…", "zip": "zips/WideScreenMod-1.1.0.zip", "sha256": "…", "size": 114845 } ] }
```

- `id` is the mod's folder under `_mods`.
- `zip` is relative to `mods.json`, or a full address (a GitHub release's asset, say).
- `category` is `Widescreen`, `Music`, `Images`, `Hi-res` or `Other`, or several joined by ", ". A widescreen mod has `"widescreen": true` in its `mod.json`.

A zip may hold the mod's folder (`WideScreenMod/mod.json`, …) or just its files. Installing replaces the folder that's there. A mod that's off stays off.
