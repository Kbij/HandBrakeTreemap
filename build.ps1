<#
.SYNOPSIS
    Bouwt HandBrake Treemap.

.DESCRIPTION
    Standaard: Release-build en een self-contained single-file .exe (win-x64) in .\publish\.
    HandBrakeCLI.exe uit de projectmap wordt mee gekopieerd, zodat de app hem naast zich vindt.

.EXAMPLE
    .\build.ps1                 # Release publish naar .\publish
    .\build.ps1 -Run            # idem en daarna starten
    .\build.ps1 -Dev -Run        # snelle Debug-build (dotnet build) en starten
    .\build.ps1 -Clean          # bin/obj/publish eerst opruimen
    .\build.ps1 -Zip            # publish + zip met datum/commit in de naam
    .\build.ps1 -NoPause        # niet wachten op een toets op het einde (voor automatisatie)
#>
[CmdletBinding()]
param(
    [switch]$Dev,
    [switch]$Run,
    [switch]$Clean,
    [switch]$Zip,
    [string]$Runtime = 'win-x64',
    [string]$OutDir  = 'publish',
    [switch]$NoPause
)

$ErrorActionPreference = 'Stop'
$exitCode = 0

try {
    Set-Location -LiteralPath $PSScriptRoot

    $project = Join-Path $PSScriptRoot 'HandBrakeTreemap.csproj'
    $outPath = Join-Path $PSScriptRoot $OutDir

    function Step($text) { Write-Host "==> $text" -ForegroundColor Cyan }

    if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
        throw "dotnet niet gevonden. Installeer de .NET 8 SDK (winget install Microsoft.DotNet.SDK.8)."
    }

    # The app locks its own exe while running; a build would then fail half-way. Only instances
    # started from this project folder (bin\..., publish\...) matter: a copy elsewhere locks nothing here.
    $root = [IO.Path]::GetFullPath($PSScriptRoot).TrimEnd('\') + '\'
    $all = @(Get-Process -Name 'HandBrakeTreemap' -ErrorAction SilentlyContinue)
    $running = @($all | Where-Object {
        $_.Path -and [IO.Path]::GetFullPath($_.Path).StartsWith($root, [StringComparison]::OrdinalIgnoreCase)
    })
    $elsewhere = @($all | Where-Object { $running -notcontains $_ })
    if ($elsewhere) {
        Write-Host "HandBrake Treemap draait ook buiten deze map (PID $($elsewhere.Id -join ', ')); die wordt niet aangeraakt." -ForegroundColor DarkGray
    }
    if ($running) {
        Write-Warning "HandBrake Treemap draait nog (PID $($running.Id -join ', ')). Sluit het eerst."
        $answer = Read-Host "Nu afsluiten? (j/N)"
        if ($answer -match '^[jJyY]') { $running | Stop-Process -Force; Start-Sleep -Milliseconds 500 }
        else { throw "Build afgebroken: sluit HandBrake Treemap eerst." }
    }

    if ($Clean) {
        Step "Opruimen (bin, obj, $OutDir)"
        foreach ($d in 'bin', 'obj', $OutDir) {
            $p = Join-Path $PSScriptRoot $d
            if (Test-Path $p) { Remove-Item $p -Recurse -Force }
        }
    }

    $sw = [Diagnostics.Stopwatch]::StartNew()

    if ($Dev) {
        Step "dotnet build (Debug)"
        dotnet build $project -c Debug --nologo
        if ($LASTEXITCODE -ne 0) { throw "Build mislukt (exit $LASTEXITCODE)." }
        $exe = Join-Path $PSScriptRoot 'bin\Debug\net8.0\HandBrakeTreemap.exe'
        $exeDir = Split-Path $exe
    }
    else {
        Step "dotnet publish (Release, $Runtime, self-contained single file) -> $OutDir"
        dotnet publish $project -c Release -r $Runtime --self-contained true `
            -p:PublishSingleFile=true `
            -p:IncludeNativeLibrariesForSelfExtract=true `
            -p:DebugType=none `
            -o $outPath --nologo
        if ($LASTEXITCODE -ne 0) { throw "Publish mislukt (exit $LASTEXITCODE)." }
        $exe = Join-Path $outPath 'HandBrakeTreemap.exe'
        $exeDir = $outPath
    }

    # HandBrakeCLI next to the app (the app looks there first).
    $cli = Join-Path $PSScriptRoot 'HandBrakeCLI.exe'
    if (Test-Path $cli) {
        $dest = Join-Path $exeDir 'HandBrakeCLI.exe'
        if (-not (Test-Path $dest) -or (Get-Item $cli).LastWriteTime -gt (Get-Item $dest).LastWriteTime) {
            Step "HandBrakeCLI.exe kopiëren naar $exeDir"
            Copy-Item $cli $dest -Force
        }
    }
    else {
        Write-Warning "Geen HandBrakeCLI.exe in de projectmap; de app zoekt hem dan zelf (PATH / Program Files / winget)."
    }

    # Optional: ffmpeg.exe in the project folder is copied too (used by "Normaliseer audio").
    $ff = Join-Path $PSScriptRoot 'ffmpeg.exe'
    if (Test-Path $ff) {
        $ffDest = Join-Path $exeDir 'ffmpeg.exe'
        if (-not (Test-Path $ffDest) -or (Get-Item $ff).LastWriteTime -gt (Get-Item $ffDest).LastWriteTime) {
            Step "ffmpeg.exe kopiëren naar $exeDir"
            Copy-Item $ff $ffDest -Force
        }
    }

    $sw.Stop()
    $size = '{0:N1} MB' -f ((Get-Item $exe).Length / 1MB)
    Write-Host ""
    Write-Host "Klaar in $([int]$sw.Elapsed.TotalSeconds) s: $exe ($size)" -ForegroundColor Green

    if ($Zip -and -not $Dev) {
        $stamp = Get-Date -Format 'yyyyMMdd'
        $commit = ''
        if (Get-Command git -ErrorAction SilentlyContinue) {
            $commit = (git rev-parse --short HEAD 2>$null)
            if ($commit) { $commit = "-$commit" }
        }
        $zipPath = Join-Path $PSScriptRoot "HandBrakeTreemap-$stamp$commit.zip"
        Step "Zippen -> $zipPath"
        if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
        Compress-Archive -Path (Join-Path $exeDir '*') -DestinationPath $zipPath
    }

    if ($Run) {
        Step "Starten"
        Start-Process -FilePath $exe -WorkingDirectory $exeDir
    }
}
catch {
    $exitCode = 1
    Write-Host ""
    Write-Host "FOUT: $($_.Exception.Message)" -ForegroundColor Red
}
finally {
    # Keep the window open (e.g. when started by double-click / 'Run with PowerShell').
    if (-not $NoPause) {
        Write-Host ""
        Write-Host "Druk op een toets om te sluiten..." -ForegroundColor DarkGray
        try { [void][Console]::ReadKey($true) } catch { [void](Read-Host) }
    }
}
exit $exitCode
