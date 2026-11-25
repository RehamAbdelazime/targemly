# Targemly | ترجملي

**Live game subtitle translation** for Windows, with Egyptian Arabic dialogue, OCR, capture-card and OBS support. This is the clean application source (v1.1.1); it is **not** a prebuilt EXE.

## Project layout

- `src/Targemly.App` — WPF desktop UI, live capture and localization (Arabic / English).
- `src/Targemly.Core` — OCR pipeline, subtitle timing, cache, archive and OBS overlay.
- `src/Targemly.Translation` — Gemini translation, prompt management and optional local fallback.
- `src/Targemly.Shell` — orchestration and settings.
- `prompts` — editable translation instructions, character information and game selection.
- `scripts` — portable builder and safe updater.
- `Targemly.slnx` — solution for .NET 10.

## Build

On **Windows x64** with **.NET 10 SDK**, run `Build-Portable.cmd` in this folder. Or use the GitHub Actions workflow. The self-contained, Windows x64 portable distribution is written to `dist/Targemly-Portable-win-x64.zip`. Unzip it and run `Targemly.exe`.

## Settings and user data

Change language from the top-right **العربية / English** selector; the setting is saved. Live gameplay subtitles and history are not run through the UI translation dictionary. The **old app-data folder name remains unchanged intentionally** so previously saved encrypted credentials, history and SQLite cache are still accessible. For a portable install, data stays beside the EXE under `data/`; never overwrite this folder when upgrading. The safe updater included in the portable distribution preserves it.

The files `prompts/gemini-system.txt`, `prompts/gemini-system.default.txt` and `prompts/active-game.txt` are required runtime configuration, **not obsolete text notes**. The embedded `english-words.txt.gz` is an OCR resource. The original license and third-party notices must be retained. A retired macOS/Remote Play/TV translation catalog and all standalone test suites were removed; the WPF interface catalog is kept in `src/Targemly.App/Assets/ui-text.json`.

## Licensing / release status

See `LICENSE` and `NOTICE` for AGPL-3.0 and upstream credits. The existing Release 1 (v1.0.0) stays unchanged. Removing tests from this clean source **does not mean the application has passed its earlier failed C# regression suite**. This refactor requires a new Windows build and practical OBS/capture-card QA before a stable release can be claimed.
