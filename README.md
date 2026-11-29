# Pixeldrain Downloader for Windows

Windows port of [pixeldrain-downloader](https://github.com/m-borg/pixeldrain-downloader) with automatic speed-limit bypass and mirror switching.

## Features

- Paste, drag-and-drop, or auto-detect Pixeldrain file, album, and folder links from clipboard
- Automatic bypass routing and slow-mirror switching (configurable in Settings `Ctrl+,`)
- Download albums and folders as individual files or a ZIP archive
- Standalone `PixeldrainDownloader.exe` with `aria2c` bundled and adaptive Windows 11 Dark/Light theme

## Install (Windows 10 / 11 x64)

1. Download `pixeldrain-downloader-v1.0.0.exe` from [Releases](../../releases).
2. Double-click to run (requires [.NET 9 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/9.0) if not already installed).
3. If SmartScreen warns on first launch, click **More info** → **Run anyway**.

## Build from Source

Requires the .NET 9 SDK and `aria2`:

```powershell
winget install aria2.aria2
.\scripts\build_app.ps1
```

For a self-contained single `.exe` (no .NET runtime needed):

```powershell
.\scripts\build_app.ps1 -SelfContained
```

Run tests:

```powershell
dotnet test PixeldrainDownloader.sln
```
