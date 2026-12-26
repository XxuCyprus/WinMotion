#requires -Version 5.1
<#
.SYNOPSIS
    The gesture the user actually complains about: a VISIBLE window, minimize it by
    clicking its dock icon (not the caption button).

.DESCRIPTION
    Every previous harness tested "click the icon of a MINIMIZED window" (restore). The
    minimize-by-dock-click path was never exercised, and it is the one that reports "it
    just flashes, there is no animation" — because the caption button and the dock button
    reach the same MINIMIZESTART event through DIFFERENT pre-arm states.

    Asserts: a `flight min` line exists for this hwnd after the click. No flight = FAIL,
    regardless of the window having minimized (Explorer does that part either way).
#>
[CmdletBinding()]
param(
    [switch]$SkipBuild,
    [string]$ProcessName = 'WinMotionDemo',
    # Never kill or replace a user's running instance unless asked to release it.
    [switch]$QuitRunning
)

$ErrorActionPreference = 'Continue'
$repo = Split-Path -Parent $PSScriptRoot
$project = Join-Path $repo 'src\WinMotion\WinMotion.csproj'
# Private harness output: never rebuild over the deployed bin\Release binaries.
$exeDir = Join-Path $repo 'artifacts\e2e'
$exe = Join-Path $exeDir 'WinMotion.exe'
$demo = Join-Path $exeDir "$ProcessName.exe"
$probe = Join-Path $repo 'tools\ClickProbe\bin\Release\net10.0-windows\ClickProbe.exe'
$stateDir = Join-Path $env:LOCALAPPDATA 'WinMotion'
$log = Join-Path $stateDir 'winmotion.log'
$dump = Join-Path $stateDir 'probe.log'

$script:instance = $null
$script:target = $null

function Stop-All {
    foreach ($p in @($script:target, $script:instance)) {
        if ($null -eq $p) { continue }
        try { if (-not $p.HasExited) { $p.Kill(); $p.WaitForExit(2000) | Out-Null } } catch { }
    }
    Start-Sleep -Milliseconds 300
}

$dotnet = Join-Path $env:LOCALAPPDATA 'dotnet\dotnet.exe'
if (-not (Test-Path -LiteralPath $dotnet)) { $dotnet = 'dotnet' }

if (-not $SkipBuild) {
    Push-Location $repo
    & $dotnet build $project -c Release -o $exeDir -v q --nologo | Out-Null
    if ($LASTEXITCODE -ne 0) { Pop-Location; Write-Output 'MIN-FAIL: build failed'; exit 2 }
    Pop-Location
}

if (Get-Process WinMotion -ErrorAction SilentlyContinue) {
    if (-not $QuitRunning) {
        Write-Output 'MIN-INVALID: a WinMotion instance is already running — pass -QuitRunning to ask it to exit'
        exit 2
    }
    & $exe --quit 2>$null | Out-Null
    for ($i = 0; $i -lt 40; $i++) {
        if (-not (Get-Process WinMotion -ErrorAction SilentlyContinue)) { break }
        Start-Sleep -Milliseconds 100
    }
    if (Get-Process WinMotion -ErrorAction SilentlyContinue) {
        Write-Output 'MIN-INVALID: a WinMotion instance is running and did not exit'
        exit 2
    }
}

if (-not (Test-Path $exe)) { Write-Output "MIN-INVALID: missing $exe"; exit 2 }
$declared = ([xml](Get-Content $project -Raw)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
$actual = (Get-Item $exe).VersionInfo.ProductVersion
Write-Output "under test: $exe  version=$actual  csproj=$declared"
if ($declared -and ($actual -notlike "$declared*")) {
    Write-Output "MIN-INVALID: binary version '$actual' does not match csproj '$declared'"
    exit 2
}
if (-not (Test-Path $log)) { New-Item -ItemType Directory -Force -Path $stateDir | Out-Null }
$mark = if (Test-Path $log) { (Get-Item $log).Length } else { 0 }

$script:instance = Start-Process $exe -ArgumentList '--verbose' -PassThru
Start-Sleep -Seconds 2
$script:target = Start-Process $demo -PassThru
$hwnd = [IntPtr]::Zero
for ($i = 0; $i -lt 60 -and $hwnd -eq [IntPtr]::Zero; $i++) {
    Start-Sleep -Milliseconds 100
    $script:target.Refresh()
    if ($script:target.HasExited) { break }
    if ($script:target.MainWindowHandle -ne 0) { $hwnd = $script:target.MainWindowHandle }
}
if ($hwnd -eq [IntPtr]::Zero) { Write-Output 'MIN-FAIL: no demo window'; Stop-All; exit 1 }
Start-Sleep -Milliseconds 1500      # let the open flight finish
# A taskbar click on a BACKGROUND window activates it; only a click on the FOREGROUND
# window minimises — so this path is ONLY meaningful once the target really is foreground.
# SetForegroundWindow is refused for a background process even with AttachThreadInput;
# a real click inside the window is what hands it the foreground, and even that lands
# late sometimes, so retry and refuse to draw a conclusion without it.
$hs = "0x{0:X}" -f $hwnd.ToInt64()
$focused = $false
for ($k = 0; $k -lt 4 -and -not $focused; $k++) {
    & $probe focus $hs | Out-Null               # raise above whatever covers it
    Start-Sleep -Milliseconds 150
    & $probe click 1453 936 60 | Out-Null      # then click it, like a user would
    Start-Sleep -Milliseconds 450
    if ((& $probe state $hs) -match 'fg=True') { $focused = $true }
}
if (-not $focused) { Write-Output 'MIN-INVALID: could not give the target foreground (environment)'; Stop-All; exit 2 }
Write-Output ("target 0x{0:X}  state: {1}" -f $hwnd.ToInt64(), (& $probe state ("0x{0:X}" -f $hwnd.ToInt64())))

& $exe --taskbar-dump | Out-Null
$line = Get-Content $dump | Where-Object { $_ -match 'TaskListButton' -and $_ -match $ProcessName } | Select-Object -First 1
if (-not $line) { Write-Output "MIN-FAIL: no taskbar button for $ProcessName"; Stop-All; exit 1 }
if ($line -notmatch '\((\d+),(\d+) (\d+)x(\d+)\)') { Write-Output "MIN-FAIL: cannot parse '$line'"; Stop-All; exit 1 }
$cx = [int]$Matches[1] + [int]([int]$Matches[3] / 2)
$cy = [int]$Matches[2] + [int]([int]$Matches[4] / 2)
Write-Output ("dock button -> click {0},{1}" -f $cx, $cy)

Write-Output '--- click the dock icon of a VISIBLE window (minimize) ---'
& $probe clickwatch ("0x{0:X}" -f $hwnd.ToInt64()) $cx $cy 2400

$final = & $probe state ("0x{0:X}" -f $hwnd.ToInt64())
Write-Output '--- final ---'
$final

& $exe --quit | Out-Null
Stop-All
Start-Sleep -Milliseconds 250

$fs = [System.IO.File]::Open($log, 'Open', 'Read', 'ReadWrite')
# 2 MB rotation: a rotation during the run leaves $mark past the end of the new file,
# and an empty slice reads as "the hook never fired" — a harness lie, not a product one.
if ($fs.Length -lt $mark) { $mark = 0 }
$fs.Seek($mark, 'Begin') | Out-Null
$reader = New-Object System.IO.StreamReader($fs, [System.Text.Encoding]::UTF8)
$slice = $reader.ReadToEnd(); $reader.Dispose()
$allLines = @($slice -split "`r?`n" | Where-Object { $_ -ne '' })
$lines = @($allLines | Where-Object { $_ -match 'hook: saw|click |minimize|flight |anim skip|pre-arm|transitions' })
Write-Output '--- log ---'
$lines | Select-Object -Last 24 | ForEach-Object { Write-Output $_ }

$flights = @($allLines | Where-Object { $_ -match 'flight min|minimize anim' })
if ($flights.Count -eq 0) {
    Write-Output 'MIN-FAIL: the window minimized with NO WinMotion flight — the dock-click minimize is not animated'
    exit 1
}
Write-Output ("flight evidence: {0} line(s)" -f $flights.Count)
if ($final -match 'iconic=True') { Write-Output 'MIN-PASS'; exit 0 }
Write-Output 'MIN-FAIL: the window did not minimize'
exit 1
