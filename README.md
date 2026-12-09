# Debra MIDI Studio

A clean, portable Windows MIDI player for **Where Winds Meet** and **Final Fantasy XIV**. Play `.mid` / `.midi` files directly in-game, browse the Discord and Community catalogues, and organize your own playlists and queue.

![Debra MIDI Studio](assets/preview.jpg)

## Features

- **Catalogue & Community:** Browse synced Discord MIDI tracks and community songs with filters, search, and custom cover art.
- **Queue & Playlists:** Build playlists, add tracks to the queue, reorder (`▲` / `▼`), or remove tracks on the fly.
- **In-Game Playback Controls:** Smart Transpose, octave shift, playback speed, QWERTY / QWERTZ / AZERTY presets, and a visual key-layout editor.
- **Customization & Profile:** Switch themes, customize your local profile avatar/name, and enjoy smooth UI transitions.
- **Portable App:** Runs from a single folder with no separate .NET install required.

## Quick Start

1. Download **`Debramidi_.zip`** from [Release 0.1](https://github.com/DevlopTecy/Midi/releases/tag/v0.1).
2. Extract the entire `Debramidi_` folder.
3. Open your game and enter instrument / performance mode.
4. Run `Debramidi_.exe` (keep `Assets` and `discord-catalogue.json` in the same folder).

## Build from Source

Requires **Windows** and the **.NET 8 SDK**:

```powershell
dotnet publish src/WhereWindsMeetMidiPlayer/WhereWindsMeetMidiPlayer.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o Debramidi_
```
