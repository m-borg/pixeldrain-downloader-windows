param(
    [switch]$SelfContained = $false,
    [string]$Runtime = "win-x64"
)

$ErrorActionPreference = "Stop"

$RootDir = Split-Path -Parent $PSScriptRoot
Push-Location $RootDir

try {
    $DistDir = Join-Path $RootDir "dist"
    $AppOutDir = Join-Path $DistDir "PixeldrainDownloader"
    $HelpersDir = Join-Path $AppOutDir "Helpers"
    $ArchName = $Runtime -replace '^win-', ''
    $ZipPath = Join-Path $DistDir "Pixeldrain-Downloader-Windows-$ArchName.zip"

    Write-Host "==> Running unit tests..."
    dotnet test PixeldrainDownloader.sln -c Release --nologo
    if ($LASTEXITCODE -ne 0) { throw "Tests failed." }

    if (Test-Path $AppOutDir) { Remove-Item -Recurse -Force $AppOutDir }
    if (Test-Path $ZipPath) { Remove-Item -Force $ZipPath }
    New-Item -ItemType Directory -Force -Path $AppOutDir | Out-Null

    Write-Host "==> Publishing PixeldrainDownloader ($Runtime, SelfContained=$SelfContained)..."
    $publishArgs = @(
        "publish",
        "PixeldrainDownloader\PixeldrainDownloader.csproj",
        "-c", "Release",
        "-r", $Runtime,
        "--self-contained", ($SelfContained.ToString().ToLowerInvariant()),
        "-o", $AppOutDir,
        "--nologo"
    )
    dotnet @publishArgs
    if ($LASTEXITCODE -ne 0) { throw "Publish failed." }

    # Locate aria2c.exe to bundle into Helpers\
    $aria2Path = $null
    $cmd = Get-Command aria2c.exe -ErrorAction SilentlyContinue
    if ($cmd) {
        $aria2Path = $cmd.Source
    } else {
        $wingetPackages = Join-Path $env:LOCALAPPDATA "Microsoft\WinGet\Packages"
        if (Test-Path $wingetPackages) {
            $found = Get-ChildItem -Path $wingetPackages -Filter "aria2c.exe" -Recurse -ErrorAction SilentlyContinue | Select-Object -First 1
            if ($found) { $aria2Path = $found.FullName }
        }
    }

    if ($aria2Path -and (Test-Path $aria2Path)) {
        Write-Host "==> Bundling aria2c.exe from $aria2Path..."
        New-Item -ItemType Directory -Force -Path $HelpersDir | Out-Null
        Copy-Item -Force $aria2Path (Join-Path $HelpersDir "aria2c.exe")

        Write-Host "==> Verifying bundled aria2c.exe..."
        & (Join-Path $HelpersDir "aria2c.exe") --version | Select-Object -First 2
    } else {
        Write-Warning "aria2c.exe not found on PATH or WinGet; app will locate system aria2c.exe at runtime."
    }

    Write-Host "==> Creating portable archive $ZipPath..."
    Compress-Archive -Path "$AppOutDir\*" -DestinationPath $ZipPath -Force

    Write-Host ""
    Write-Host "Built:   $AppOutDir\PixeldrainDownloader.exe"
    Write-Host "Archive: $ZipPath"
}
finally {
    Pop-Location
}
