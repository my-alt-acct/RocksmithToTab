# RocksmithToTab v2.0

RocksmithToTab converts Rocksmith 2014 arrangements from `.psarc` archives (or individual `.xml` arrangement files) into Guitar Pro tabs:
- **`.gp` (Guitar Pro 8 + Embedded Audio, `gp+a`)** — embeds the decoded song audio (`.wem` → Ogg Vorbis with exact granule sync) inside the `.gp` archive, locked measure-by-measure via 44.1 kHz `<SyncPoint>` automations
- **`.gp` (Guitar Pro 8 tab only, `gp`)**
- **`.gp5` (Guitar Pro 5 / TuxGuitar)**
- **`.gpx` / `.gpif` (Guitar Pro 6)**

Built on SDK-style **.NET 10** with a cross-platform **Avalonia UI** desktop app and a shared in-process conversion library (`RocksmithToTabLib`).

## What's New in v2.0

- **Native Guitar Pro 8 (`.gp`) exporter** (`Gp8Exporter`) with standard ZIP packaging (`VERSION`, `Content/score.gpif`, `PartConfiguration`, `LayoutConfiguration`, `BinaryStylesheet`) and O(N) XML deduplication.
- **Pure-C# Guitar Pro 8 embedded backing audio (`gp+a`)**: parses Wwise `.bnk` (`DIDX`/`HIRC`) inside `.psarc` archives, converts `.wem` Wwise Vorbis to seekable revorbed `.ogg` natively (using embedded aoTuV 6.03 / standard codebooks — zero external executables required), and emits per-bar `<SyncPoint>` markers + `<BackingTrack>` `FramePadding` from Rocksmith's beat map and `SongOffset`.
- **Redesigned Avalonia desktop GUI**:
  - **Individual file selection** (`Add Files...` for `.psarc` or `.xml`) and **drag-and-drop** anywhere onto the window — no Rocksmith installation or `songs.psarc` required.
  - **Folder scan** (`Add Folder...`) and updated **Detect Rocksmith** (reads modern Steam `libraryfolders.vdf` on Windows, macOS, and Linux).
  - **Searchable song & arrangement browser** with checkboxes for individual songs, Lead/Rhythm/Bass filtering, and conversion quality toggles.
  - **In-process conversion** with real-time progress bar, cancel button, and live log (no CLI process scraping).
- **Upgraded conversion engine**:
  - Beat-coherent rhythm quantization (`RhythmDetector`) that eliminates stray isolated triplets on humanized straight passages while preserving true triplets.
  - Configurable per-bar tempo jitter smoothing (±4 BPM default) without disturbing exact bar timestamps used for GP8 audio sync.
  - Rest & explicit sustain preservation (stops stretching unsustained notes across barlines).
  - Left-hand fingering inference from Rocksmith hand-position `Anchors`.
  - Bug fixes: bass tuning detection (`Arrangement` instead of song `Title`), split-slide start timestamps, negative capo chord diagram frets (GP7/8 import fix), non-recursive directory scans, `IDisposable` stream cleanup on `PsarcBrowser`/`PSARC`, and null-safe manifest parsing.

## Requirements

- .NET 10 SDK (to build/run from source)

## Build & Test

```bash
dotnet build RocksmithToTab.sln -c Release
dotnet test RocksmithToTab.sln -c Release
```

## Publish Standalone Windows `.exe`

```bash
dotnet publish RocksmithToTabGUI/RocksmithToTabGUI.csproj \
  -c Release -r win-x64 --self-contained true \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
  -p:DebugType=None -p:DebugSymbols=false -o ./publish/win-x64
```

Prebuilt single-file Windows (`win-x64`) and Linux (`linux-x64`) packages are also built automatically by GitHub Actions (`.github/workflows/release.yml`) on every push and attached to tagged releases.

## Run

### Desktop GUI

```bash
dotnet run --project RocksmithToTabGUI/
```

### Command Line

```bash
# Convert a single .psarc to Guitar Pro 8 with embedded backing audio
dotnet run --project RocksmithToTab/ -- path/to/song_p.psarc -f gp+a -o ./tabs

# Convert a single .psarc to Guitar Pro 8 (tab only)
dotnet run --project RocksmithToTab/ -- path/to/song_p.psarc -f gp -o ./tabs

# List songs and arrangements inside an archive
dotnet run --project RocksmithToTab/ -- path/to/song_p.psarc -l

# Batch-convert a folder recursively with split arrangements
dotnet run --project RocksmithToTab/ -- path/to/dlc -r -t -f gp+a -o ./tabs
```

### CLI Options

| Flag | Description |
|---|---|
| `-f, --format` | `gp` (default, GP8), `gp+a` (GP8 + embedded audio), `gp5`, `gpx`, `gpif` |
| `-o, --outdir` | Output directory (default: `rocksmith_tabs`) |
| `-n, --name` | Output filename template (default: `{artist} - {title}`) |
| `-l, --list` | List songs and arrangements without converting |
| `-s, --songs` | Comma-separated song identifiers to include |
| `-a, --arr` | Comma-separated arrangements to include (e.g. `lead,bass`) |
| `-t, --split` | Write a separate file per arrangement |
| `-d, --diff` | Difficulty level (default: `255` = max) |
| `-x, --xml` | Treat inputs as Rocksmith XML arrangement files |
| `-r, --recursive` | Scan subdirectories recursively |
| `-i, --incremental` | Only convert archives modified since the last run |
| `--no-smooth-tempo` | Disable per-bar BPM jitter smoothing |
| `--tempo-threshold` | Minimum BPM delta to emit a tempo marker (default: `4`) |
| `--no-rests` | Legacy note-stretching behavior across barlines |
| `--no-anchor-fingering` | Disable fingering inference from Rocksmith anchors |

## License

BSD-2-Clause (see [LICENSE.md](LICENSE.md) and [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)).
