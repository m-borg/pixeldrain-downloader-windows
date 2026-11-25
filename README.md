# Pixeldrain Downloader for Windows

A native Windows (.NET 9 WPF) port of [m-borg/pixeldrain-downloader](https://github.com/m-borg/pixeldrain-downloader), combining automatic Pixeldrain bypass proxy routing (`pixeldrain-bypass.cybar.to`) with the CDN mirror-cycling `aria2c` download engine.

## Features

- **Paste, drag-and-drop, or auto-detect from clipboard** any normal Pixeldrain link (`/u/ID`, `/api/file/ID`, `/l/ID` albums/galleries, or `/d/ID` directories across `pixeldrain.com`, `.net`, `.dev`, `pixeldra.in`, and `cdnXX.pixeldrain.eu.cc`)
- **Automatic proper filename & size resolution** via `/api/file/{id}/info`, `/api/list/{id}`, `window.initial_node` parsing, and `Content-Disposition` headers
- **Automatic bypass proxy routing + CDN fallback** using `pixeldrain-bypass.cybar.to/api/proxy.json` (cached 24h) followed by `cdn01`–`cdn48` mirrors via `aria2c` (`-x8 -s8 -k1M --stream-piece-selector=inorder --continue=true`)
- **Album & directory support**: download all individual files with their original names into a subfolder, or download as a ZIP archive
- **Slow-mirror detection & switching** (switches automatically below `3.0 MB/s` after a `20s` warm-up, configurable in Settings `Ctrl+,`)
- **Live progress bar, speed, ETA, Pause/Resume, Show in Explorer, native Windows file icons, and per-download `aria2c` log viewer**
- **Adaptive Windows 11 Dark / Light theme** following your system theme, with Windows Job Object cleanup so no orphaned `aria2c.exe` processes remain on exit
- **Portable Windows build** with `aria2c.exe` bundled inside `Helpers\`

## Install (Windows 10 / 11 x64)

1. Download `Pixeldrain-Downloader-Windows-x64.zip` from [Releases](../../releases).
2. Unzip to a folder of your choice and run `PixeldrainDownloader.exe` (self-contained — `.NET 9` runtime and `aria2c.exe` are bundled).
3. If Windows SmartScreen warns about the unsigned app on first launch, click **More info** → **Run anyway**.

## Build from Source

Requires the .NET 9 SDK and `aria2` (optional for bundling):

```powershell
winget install aria2.aria2
.\scripts\build_app.ps1
```

To build a fully self-contained portable package (no .NET runtime required on target PC):

```powershell
.\scripts\build_app.ps1 -SelfContained
```

Outputs:
- `dist\PixeldrainDownloader\PixeldrainDownloader.exe`
- `dist\Pixeldrain-Downloader-Windows-x64.zip`

## Run Tests

```powershell
dotnet test PixeldrainDownloader.sln
```
