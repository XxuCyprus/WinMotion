#requires -Version 5.1
<#
.SYNOPSIS
    End-to-end proof of the dock-click restore: minimize a real window, click its REAL
    taskbar button with synthesised input, then assert the window is back on screen
    *and* that it got there through WinMotion's own flight.

.DESCRIPTION
    Two generations of this harness lied, and both lies looked identical to a pass:

    1. It asserted only "the window is visible at the end". A landing that bails still
       logs a perfect flight, and so does a restore performed by Windows itself — so the
       final state proves nothing about the code under test.
    2. It drove the click with SendInput while the low-level hook ignored every event
       carrying LLMHF_INJECTED. Every click was therefore dropped by the hook, fell
       through to Explorer, and was restored NATIVELY. Six versions of restore
       regressions were "verified" this way. The hook now filters on a private
       dwExtraInfo marker instead, so a SendInput click is indistinguishable from a real
       one — which is exactly what a test needs.

    The pass criteria are now: (a) WinMotion logged its own `restore anim` for this
    hwnd, (b) the window is visible and not iconic at the end, (c) the click was
    actually consumed by the hook rather than reaching the shell first.

    Exit 0 = PASS, 1 = FAIL (behaviour wrong), 2 = INVALID (the test could not exercise
    the code — treat this as a failure, never as a pass).

    Process hygiene: this script never kills by name. It asks an existing instance to
    exit (single-instance lock) and aborts if it will not; it kills only the PIDs it
    started itself.
#>
[CmdletBinding()]
param(
    [switch]$SkipBuild,
    [string]$ProcessName = 'WinMotionDemo',
    # rapid dock clicks: an odd count from an iconic window must leave it VISIBLE,
    # an even count must leave it minimized
    [int]$Clicks = 1,
    [int]$GapMs = 230,
    # The script has always asked the running instance to exit. That is convenient for
    # an unattended run and terrible for a user who started it while using the app, so
    # it now requires an explicit opt-in and refuses otherwise.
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
    if ($LASTEXITCODE -ne 0) { Pop-Location; Write-Output 'E2E-INVALID: the app did not build'; exit 2 }
    & $dotnet build 'tools\ClickProbe\ClickProbe.csproj' -c Release -v q --nologo | Out-Null
    if ($LASTEXITCODE -ne 0) { Pop-Location; Write-Output 'E2E-INVALID: ClickProbe did not build'; exit 2 }
    Pop-Location
}

# Ask, never kill: a running instance owns the single-instance lock, and running the
# test against it would silently test whatever binary that instance was built from.
if (Get-Process WinMotion -ErrorAction SilentlyContinue) {
    if (-not $QuitRunning) {
        Write-Output 'E2E-INVALID: a WinMotion instance is already running — pass -QuitRunning to ask it to exit'
        exit 2
    }
    & $exe --quit 2>$null | Out-Null
    for ($i = 0; $i -lt 40; $i++) {
        if (-not (Get-Process WinMotion -ErrorAction SilentlyContinue)) { break }
        Start-Sleep -Milliseconds 100
    }
    if (Get-Process WinMotion -ErrorAction SilentlyContinue) {
        Write-Output 'E2E-INVALID: a WinMotion instance is running and did not exit — close it and retry'
        exit 2
    }
}

if (-not (Test-Path $exe)) { Write-Output "E2E-INVALID: missing $exe"; exit 2 }
$declared = ([xml](Get-Content $project -Raw)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
$actual = (Get-Item $exe).VersionInfo.ProductVersion
Write-Output "under test: $exe  version=$actual  csproj=$declared"
if ($declared -and ($actual -notlike "$declared*")) {
    Write-Output "E2E-INVALID: binary version '$actual' does not match csproj '$declared'"
    exit 2
}
if (-not (Test-Path $log)) { New-Item -ItemType Directory -Force -Path $stateDir | Out-Null }
$mark = if (Test-Path $log) { (Get-Item $log).Length } else { 0 }

$script:instance = Start-Process $exe -PassThru
Start-Sleep -Seconds 2
$script:target = Start-Process $demo -PassThru
$hwnd = [IntPtr]::Zero
for ($i = 0; $i -lt 60 -and $hwnd -eq [IntPtr]::Zero; $i++) {
    Start-Sleep -Milliseconds 100
    $script:target.Refresh()
    if ($script:target.HasExited) { break }
    if ($script:target.MainWindowHandle -ne 0) { $hwnd = $script:target.MainWindowHandle }
}
if ($hwnd -eq [IntPtr]::Zero) { Write-Output 'E2E-FAIL: no demo window'; Stop-All; exit 1 }
Write-Output ("target hwnd 0x{0:X}" -f $hwnd.ToInt64())
Start-Sleep -Milliseconds 800

# the button has to be resolved while the window is still visible: the dump pairs
# buttons with windows by title/process
& $exe --taskbar-dump | Out-Null
$line = Get-Content $dump | Where-Object { $_ -match 'TaskListButton' -and $_ -match $ProcessName } | Select-Object -First 1
if (-not $line) { Write-Output "E2E-FAIL: no taskbar button for $ProcessName"; Stop-All; exit 1 }
if ($line -notmatch '\((\d+),(\d+) (\d+)x(\d+)\)') { Write-Output "E2E-FAIL: cannot parse '$line'"; Stop-All; exit 1 }
$bx = [int]$Matches[1]; $by = [int]$Matches[2]; $bw = [int]$Matches[3]; $bh = [int]$Matches[4]
$cx = $bx + [int]($bw / 2); $cy = $by + [int]($bh / 2)
Write-Output ("taskbar button ({0},{1} {2}x{3}) -> click at {4},{5}" -f $bx, $by, $bw, $bh, $cx, $cy)

# MINIMIZE through the shell's own path so the record's Minimized flag is set exactly
# as it is in the user's session
& $probe min ("0x{0:X}" -f $hwnd.ToInt64())
Start-Sleep -Milliseconds 1500
Write-Output '--- after minimize ---'
& $probe state ("0x{0:X}" -f $hwnd.ToInt64())

Write-Output '--- click the dock icon (synthesised, but the hook cannot tell it from a real one) ---'
if ($Clicks -le 1) {
    & $probe clickwatch ("0x{0:X}" -f $hwnd.ToInt64()) $cx $cy 2600
} else {
    Write-Output ("clicks={0} gap={1}ms" -f $Clicks, $GapMs)
    & $probe multiclick ("0x{0:X}" -f $hwnd.ToInt64()) $cx $cy $Clicks $GapMs (1800 + $Clicks * $GapMs)
}

$final = & $probe state ("0x{0:X}" -f $hwnd.ToInt64())
Write-Output '--- final ---'
$final

# QUIT FIRST, then read. Log lines from the hook thread go through a background
# writer, so reading before --quit (which flushes) silently drops exactly the lines
# that explain a click — this harness spent an hour "proving" the hook never fired
# when it had fired and the evidence was still in the queue.
& $exe --quit | Out-Null
Stop-All
Start-Sleep -Milliseconds 250

$fs = [System.IO.File]::Open($log, 'Open', 'Read', 'ReadWrite')
# The log rotates at 2 MB. If that happened during this run, $mark points past the end
# of the NEW file and the slice would be empty — which this harness would report as
# "the click was never consumed", i.e. a harness bug dressed as a product failure.
# (Measured: a passing rapid-click run with `restore anim 44f 370ms` in the log was
# reported INVALID for exactly this reason.)
if ($fs.Length -lt $mark) { $mark = 0 }
$fs.Seek($mark, 'Begin') | Out-Null
$reader = New-Object System.IO.StreamReader($fs, [System.Text.Encoding]::UTF8)
$slice = $reader.ReadToEnd(); $reader.Dispose()
$allLines = @($slice -split "`r?`n" | Where-Object { $_ -ne '' })
$lines = @($allLines | Where-Object { $_ -match 'gesture |claim |activate |raise |restore anim|flight |landing |reveal|watchdog|anim skip|open native' })
Write-Output '--- log ---'
$lines | Select-Object -Last 30 | ForEach-Object { Write-Output $_ }

# Evidence that WinMotion, not Windows, performed the gesture. `own restore` is logged
# the moment the hook consumes a press; `restore anim` when the flight starts.
$ownRestore = @($allLines | Where-Object { $_ -match 'gesture .*click#|restore anim|flight (open|min|restore)' })
if ($ownRestore.Count -eq 0) {
    Write-Output 'E2E-INVALID: the click was never consumed by WinMotion — no gesture/restore log lines'
    exit 2
}
Write-Output ("flight evidence: {0} line(s)" -f $ownRestore.Count)

# Per-click accounting (owned toggle state machine): every click must produce one
# gesture line and one desired flip; a swallowed click that produced nothing shows up
# here even when the final state happens to match.
$hwndHex = ("{0:X}" -f $hwnd.ToInt64())
$gestures = @($allLines | Where-Object { $_ -match ("gesture 0x{0}: click#" -f $hwndHex) })
Write-Output ("gesture lines for target: {0} (expected {1})" -f $gestures.Count, $Clicks)
if ($gestures.Count -ne $Clicks) {
    Write-Output 'E2E-FAIL: a swallowed click did not produce a state flip'
    exit 1
}
if ($gestures.Count -gt 0) {
    $want = if ($gestures[0] -match 'desired=Visible') { 'Visible' } else { 'Minimized' }
    $bad = 0
    foreach ($g in $gestures) {
        if ($g -notmatch ("desired={0}" -f $want)) { $bad++ }
        $want = if ($want -eq 'Visible') { 'Minimized' } else { 'Visible' }
    }
    if ($bad -gt 0) {
        Write-Output ("E2E-FAIL: {0} click(s) did not alternate the desired state" -f $bad)
        exit 1
    }
}

# The landing owns the DWM transition flag and hands it back 160ms after the reveal.
# If the 1s watchdog had to do it, the landing's ownership test is broken again — and
# every window in that state spent 244-836ms unable to play its OWN minimize/restore
# animation, which the user feels as the next dock click being a hard cut. That
# regression ran at 11/11 landings while every other assertion here was green, so it
# gets an assertion of its own.
$summary = @($allLines | Where-Object { $_ -match 'open summary:' })
if ($summary.Count -eq 0) {
    Write-Output 'E2E-INVALID: no exit summary in the log — this run cannot be judged'
    exit 2
}
if ($summary[-1] -match 'transitions-lifted-by-watchdog=(\d+)' -and [int]$Matches[1] -ne 0) {
    Write-Output ("E2E-FAIL: the watchdog lifted the transition suppression {0} time(s) — the landing never handed it back" -f $Matches[1])
    exit 1
}
if ($summary[-1] -match 'rearm-count=(\d+)' -and [int]$Matches[1] -ne 0) {
    Write-Output ("E2E-FAIL: the click hook re-armed {0} time(s) during the run" -f $Matches[1])
    exit 1
}
if ($summary[-1] -match 'late-dim-after-show=(\d+)' -and [int]$Matches[1] -ne 0) {
    Write-Output ("E2E-FAIL: late-dim-after-show={0}" -f $Matches[1])
    exit 1
}
if ($summary[-1] -match 'landing-rescue-stuck=(\d+)' -and [int]$Matches[1] -ne 0) {
    Write-Output ("E2E-FAIL: landing rescue got stuck {0} time(s)" -f $Matches[1])
    exit 1
}
if ($summary[-1] -notmatch 'open-landed=' -or $summary[-1] -notmatch 'dim-ledger-failed=') {
    Write-Output 'E2E-INVALID: summary is missing the required diagnostic fields'
    exit 2
}

$expectedVisible = ($Clicks % 2) -eq 1
if ($expectedVisible) {
    if ($final -match 'iconic=False visible=True') { Write-Output 'E2E-PASS'; exit 0 }
    Write-Output 'E2E-FAIL: the window is not back on screen'
} else {
    if ($final -match 'iconic=True') { Write-Output 'E2E-PASS (left minimized, as clicked)'; exit 0 }
    Write-Output 'E2E-FAIL: expected the window to stay minimized after an even click count'
}
exit 1
