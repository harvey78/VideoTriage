# VideoTriage

A lightweight, self-contained Windows desktop application (**C# .NET 10 WPF + LibVLCSharp**) for **rapid button-driven video triage** and **heuristic duplicate / similar video detection** — with **zero external CLI dependencies** (no `ffmpeg.exe` or `ffprobe.exe` required).

---

## Features

### 1. Fast Recursive Scanning & Persistent SQLite Cache
- Select a **Root Folder** (saved automatically to `settings.ini` for subsequent launches).
- Recursively scans all supported video formats (`.mp4`, `.mkv`, `.avi`, `.mov`, `.webm`, `.wmv`, `.flv`, `.m4v`, `.mpg`, `.mpeg`, `.ts`, `.m2ts`, `.3gp`, `.ogv`).
- **Ultra-fast metadata extraction:** pure-C# parallel ISO BMFF (`MP4`/`M4V`/`MOV`) header reader (`< 0.3 ms/file`) with automatic **LibVLCSharp** fallback for all other containers.
- **Persistent SQLite cache (`video_cache.db`, WAL mode):**
  - Preloads cached entries in a single query on startup.
  - Checkpoints progress in batches every 25 files (and on cancel/exit) so interrupted scans resume right where they left off.
  - Stores partial SHA-256 hashes, technical metadata, perceptual hashes (`pHash`), and 50%-mark thumbnails.

### 2. Two-Level Heuristic Deduplication
- **Level 1 (Exact duplicates):** matches identical file size + fast partial SHA-256 hash (length + first 1 MB + last 1 MB).
- **Level 2 (Visually similar videos across resolutions/codecs/bitrates):**
  - Extracts 5 sampled frames (`15%`, `30%`, `50%`, `70%`, `85%`) in-process via headless LibVLC (`32×32` grayscale) and computes **64-bit DCT perceptual hashes (`pHash`)**.
  - Smart duration pre-filter skips unique-duration files automatically to maximize speed.
  - Clusters matches using a duration sliding window (`±2–5%`, configurable) + average Hamming distance threshold + **Union-Find**.
  - Side-by-side comparison cards display cached 50% static thumbnails, resolution, bitrate, codec, duration, file size, full path, and a **Best Version** recommendation.
  - All deletions go safely to the **Windows Recycle Bin** (`SHFileOperationW`, never hard-delete).

### 3. Integrated VLC Player & Rapid Triage
- Native Win32 `HwndHost` video surface powered by **LibVLCSharp** (supports Windows long paths `> 260` characters via 8.3 short paths / `StreamMediaInput`).
- Essential controls: Play/Pause, seek bar, `±5s` skip, volume/mute, playback speed (`x1` – `x5`), automatic loop replay on end, and mouse-wheel **±10% (1/10 of total duration)** fast scrubbing anywhere on the window.
- **Oldest-first root queue:** queues root-level videos ordered by `LastWriteTimeUtc` ascending.
- **Dynamic 1st-level subfolder buttons:** automatically generated from the Root Folder's subdirectories, with configurable keyboard shortcuts (`1–9`) and one-click subfolder creation.
- **Safe Windows file-lock handling:** stops and releases LibVLC handles before moving or recycling files, prevents filename collisions (`name (1).ext`), updates the SQLite cache path, and supports in-session **Undo (`Ctrl+Z`)**.

### 4. Multi-Language Interface
Automatically starts in the **Windows system language** (falling back to English) and switches live in Settings without restarting:
- Italiano (`it`)
- English (`en`)
- Français (`fr`)
- Deutsch (`de`)
- Español (`es`)
- Português (`pt`)

---

## Keyboard & Mouse Shortcuts (Player & Triage)

| Input | Action |
|---|---|
| `1` – `9` | Move current video to the mapped subfolder & load next oldest |
| `Space` | Play / Pause |
| `←` / `→` | Seek `-5s` / `+5s` |
| `Mouse Wheel` (anywhere on window) | Scrub `±10%` (`1/10` of total duration) |
| `Ctrl + Z` | Undo last move (restores file to Root & reloads it) |
| `Delete` | Send current video to Windows Recycle Bin |

---

## Requirements & Build

### Prerequisites
- Windows 10/11 (x64)
- [.NET 10 SDK](https://dotnet.microsoft.com/) (or newer SDK with `net10.0-windows` support)

### Build & Run
```powershell
git clone <your-repo-url>
cd VLC_splitter_AI
dotnet restore VideoTriage.sln
dotnet build VideoTriage.sln -c Release
dotnet run -c Release
```

The native `libvlc` binaries (`VideoLAN.LibVLC.Windows`) are bundled automatically into the output directory — no system VLC, `ffmpeg`, or `ffprobe` installation is required.

---

## Project Structure

```text
├── Assets/              # Multi-resolution application icon (app.ico)
├── Configuration/       # Zero-dependency settings.ini reader/writer
├── Controls/            # Native Win32 black-brush HwndHost for LibVLC
├── Converters/          # WPF value converters (thumbnails, file sizes, durations)
├── Deduplication/       # 64-bit pHash, headless LibVLC frame/thumbnail extractor, Union-Find clustering
├── FileOperations/      # Safe anti-collision move, Win32 Recycle Bin, long-path helper, Undo stack
├── Localization/        # Runtime multi-language localization service
├── Models/              # Domain models & settings
├── Persistence/         # SQLite WAL cache with bulk preload & batch checkpointing
├── Scanning/            # Recursive scanner, fast MP4/MOV header reader, LibVLC metadata fallback, partial SHA-256
├── Services/            # LibVLC player controller & shared headless LibVLC provider
├── ViewModels/          # MVVM ViewModels (CommunityToolkit.Mvvm)
└── Views/               # Dark-theme WPF views & dialogs
```
