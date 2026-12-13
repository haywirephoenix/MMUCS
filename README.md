<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="assets/icon.svg" />
    <img src="assets/generated/icon-black.svg" alt="MMUCS" width="200" height="auto" />
  </picture>
</p>

<h1 align="center">MMUCS</h1>
<h3 align="center">Modular Media Unpacker Content Studio</h3>

<p align="center"> A modular environment for exploring, playing and modding SCUMM v8 titles. </p>

<p align="center">  
  <a href="https://github.com/haywirephoenix/MMUCS/releases"> 
  <!-- <a href="https://github.com/haywirephoenix/MMUCS/issues"> <img alt="GitHub Issues" src="https://img.shields.io/github/issues/haywirephoenix/MMUCS?style=for-the-badge"> </a> -->
  <a href="https://github.com/haywirephoenix/MMUCS/blob/main/LICENSE"> <img alt="GitHub License" src="https://img.shields.io/badge/License-PolyForm_Noncommercial_1.0.0-orange?style=for-the-badge"></a>
  <a href="https://github.com/haywirephoenix/MMUCS/releases/latest">
  <img alt="Download Latest Release" src="https://img.shields.io/github/v/release/haywirephoenix/MMUCS?include_prereleases&label=Download&style=for-the-badge&color=brightgreen"/>
</a>
</a>
</p>

## Overview

MMUCS (Modular Media Unpacker Content Studio) is a native .NET desktop tool (Avalonia UI + SkiaSharp) for exploring and exporting the data of SCUMM v8 games, playing them in its own engine, and modding them.

- **Blocks, metadata and hex:** every block in the game's files, with its fields and bytes
- **Rooms:** backgrounds, objects, hotspots, walkboxes, and the costumes the room's scripts place
- **Costumes:** cels, palettes and shading, animations in 4 or 8 directions, and Play in place in the room
- **Scripts:** decompiled to readable SCUMM source with syntax colours and named variables
- **Export:** backgrounds, objects, costume cels (as sprite sheets, ready to upscale), scripts, room data, cutscenes, music, speech and fonts in bulk
- **Play:** the game runs in MMUCS's own interpreter, with its music, speech, saves and a debug console, in the editor or in MMUCS Player on its own
- **Mods:** FLAC soundtracks, hi-res backgrounds, objects and actors, widescreen and repainted art, installed from a repository in the game window
- **Modding tools:** upscale the game into a hi-res mod with Real-ESRGAN, Real-CUGAN, waifu2x or the built-in xBRZ and Trace, then pack and check it

### Why I built this

I originally built MMUCS to aid my own pursuit of modding The Curse of Monkey Island (COMI), with the ultimate goal of creating extended background art and higher-resolution sprites. MMUCS runs the game in its own engine, draws hi-res backgrounds and actors in place of the originals, and its modding tools can upscale the art and support the FLAC soundtrack. With the widescreen mod enabled, you'll be able to see and interact with the wide rooms in 16:9 aspect ratio, all that's left is to paint out those 4:3 rooms. I'll continue to upload fixes as I notice issues, please feel free to share your thoughts, findings and experience.

It will most likely not work as expected with other SCUMM versions out of the box, though adapting it is entirely possible.

## Documentation

The **[wiki](https://github.com/haywirephoenix/MMUCS/wiki)** covers everything:

| | |
|---|---|
| [Getting Started](https://github.com/haywirephoenix/MMUCS/wiki/Getting-Started) | Downloading, opening a game, and where MMUCS keeps its files |
| [Interface](https://github.com/haywirephoenix/MMUCS/wiki/Interface) | Panels, menus, layouts and keyboard shortcuts |
| [Room Viewer](https://github.com/haywirephoenix/MMUCS/wiki/Room-Viewer) · [Costume Viewer](https://github.com/haywirephoenix/MMUCS/wiki/Costume-Viewer) · [Script Viewer](https://github.com/haywirephoenix/MMUCS/wiki/Script-Viewer) | The viewers |
| [Media Player](https://github.com/haywirephoenix/MMUCS/wiki/Media-Player) | Cutscenes, subtitles, music, speech and font mods |
| [Game Window](https://github.com/haywirephoenix/MMUCS/wiki/Game-Window) | Playing the game, MMUCS Player, its options and the debug console |
| [Mods](https://github.com/haywirephoenix/MMUCS/wiki/Mods) | Installing mods, and how each kind is made |
| [Modding Tools](https://github.com/haywirephoenix/MMUCS/wiki/Modding-Tools) | Upscaling the game into a hi-res mod, packing and checking mods |
| [Publishing Mods](https://github.com/haywirephoenix/MMUCS/wiki/Publishing-Mods) | Sharing a mod without the game's art, and running a mods repository |
| [Exporting](https://github.com/haywirephoenix/MMUCS/wiki/Exporting) | The export wizard and what it writes |
| [Naming Variables](https://github.com/haywirephoenix/MMUCS/wiki/Naming-Variables) | Helping name the game's script variables, with the mscripts tool |
| [Building from Source](https://github.com/haywirephoenix/MMUCS/wiki/Building-from-Source) | Building, testing and making a release |
| [Contributing](https://github.com/haywirephoenix/MMUCS/wiki/Contributing) | Where help is most useful |

## Download

<a href="https://github.com/haywirephoenix/MMUCS/releases/latest">
  <img alt="Download Latest Release" src="https://img.shields.io/github/v/release/haywirephoenix/MMUCS?include_prereleases&label=Download&style=for-the-badge&color=brightgreen"/>
</a>

Self-contained builds for Windows, Linux and macOS, of MMUCS and of MMUCS Player (just the game window, for playing). The legacy Godot build is on the `godot` branch.

To build it yourself, you need the .NET 10 SDK or newer (Avalonia 12's source generators require Roslyn 4.14):

```bash
dotnet run --project src/MMUCS.Desktop -c Release -- "path/to/COMI.LA1"
```

## Contributing

Contributions are welcome, whether you know old formats well or design interfaces. The most open way to help is [naming the game's script variables](https://github.com/haywirephoenix/MMUCS/wiki/Naming-Variables), which needs no C#. See [Contributing](https://github.com/haywirephoenix/MMUCS/wiki/Contributing) for more.

## License

This project is licensed under the **PolyForm Noncommercial License 1.0.0** - see the [LICENSE.md](LICENSE.md) file for complete details.
