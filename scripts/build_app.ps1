param(
    [switch]$SelfContained = $false,
    [string]$Runtime = "win-x64"
)

$ErrorActionPreference = "Stop"

$RootDir = Split-Path -Parent $PSScriptRoot
Push-Location $RootDir

$EmbeddedDir = Join-Path $RootDir "PixeldrainDownloader\Resources"
$EmbeddedAria2Gz = Join-Path $EmbeddedDir "aria2c.exe.gz"

try {
    $DistDir = Join-Path $RootDir "dist"
    $StageDir = Join-Path $DistDir "_stage"
    $OutputExe = Join-Path $DistDir "PixeldrainDownloader.exe"

    Write-Host "==> Running unit tests..."
    dotnet test PixeldrainDownloader.sln -c Release --nologo
    if ($LASTEXITCODE -ne 0) { throw "Tests failed." }

    # Locate aria2c.exe and gzip-compress it to embed directly inside the single .exe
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
        Write-Host "==> Embedding compressed aria2c.exe from $aria2Path..."
        New-Item -ItemType Directory -Force -Path $EmbeddedDir | Out-Null
        $inStream = [System.IO.File]::OpenRead($aria2Path)
        $outStream = [System.IO.File]::Create($EmbeddedAria2Gz)
        try {
            $gzip = New-Object System.IO.Compression.GZipStream($outStream, [System.IO.Compression.CompressionLevel]::Optimal)
            try {
                $inStream.CopyTo($gzip)
            } finally {
                $gzip.Dispose()
            }
        } finally {
            $outStream.Dispose()
            $inStream.Dispose()
        }
        $gzSizeMB = [Math]::Round((Get-Item $EmbeddedAria2Gz).Length / 1MB, 2)
        Write-Host "    Compressed aria2c.exe -> $gzSizeMB MB"
    } else {
        Write-Warning "aria2c.exe not found on PATH or WinGet; app will locate system aria2c.exe at runtime."
    }

    if (Test-Path $StageDir) { Remove-Item -Recurse -Force $StageDir }
    if (Test-Path $OutputExe) { Remove-Item -Force $OutputExe }
    New-Item -ItemType Directory -Force -Path $DistDir | Out-Null

    Write-Host "==> Publishing single-file PixeldrainDownloader.exe ($Runtime, SelfContained=$SelfContained)..."
    $publishArgs = @(
        "publish",
        "PixeldrainDownloader\PixeldrainDownloader.csproj",
        "-c", "Release",
        "-r", $Runtime,
        "--self-contained", ($SelfContained.ToString().ToLowerInvariant()),
        "-p:PublishSingleFile=true",
        "-p:IncludeNativeLibrariesForSelfExtract=true",
        "-p:DebugType=none",
        "-p:DebugSymbols=false",
        "-o", $StageDir,
        "--nologo"
    )
    if ($SelfContained) {
        $publishArgs += "-p:EnableCompressionInSingleFile=true"
    }
    dotnet @publishArgs
    if ($LASTEXITCODE -ne 0) { throw "Publish failed." }

    Move-Item -Force (Join-Path $StageDir "PixeldrainDownloader.exe") $OutputExe
    Remove-Item -Recurse -Force $StageDir

    $exeSizeMB = [Math]::Round((Get-Item $OutputExe).Length / 1MB, 2)
    Write-Host ""
    Write-Host "Built: $OutputExe ($exeSizeMB MB)"
}
finally {
    if (Test-Path $EmbeddedAria2Gz) {
        Remove-Item -Force $EmbeddedAria2Gz -ErrorAction SilentlyContinue
    }
    Pop-Location
}
