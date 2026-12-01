#requires -Version 5.1
<#
.SYNOPSIS
    Interleaved dock-click stress matrix: two applications, five cadences, 120 scenarios.

.DESCRIPTION
    Each scenario clicks 140 times following a repeating A/B pattern at a fixed interval,
    while ClickProbe samples BOTH windows for every iconic/visible flip. A scenario is
    recorded with its own click and flip counts so a failure can be attributed to a
    cadence, a pattern, or a specific application instead of "it felt wrong".

    The two windows are resolved from the taskbar dump by BUTTON NAME before every
    scenario: the taskbar re-flows whenever an application opens or closes, so a hard
    coded coordinate silently clicks the wrong icon (measured twice in this session).

.PARAMETER Scenarios
    Number of scenarios to run (the first N of the 120-entry matrix).

.PARAMETER Clicks
    Clicks per scenario.

.PARAMETER Out
    CSV output path.

.EXAMPLE
    .\duo-matrix.ps1 -Scenarios 120 -Clicks 140
#>
param(
    [int]$Scenarios = 120,
    [int]$Clicks = 140,
    [string]$Out = (Join-Path $env:LOCALAPPDATA 'WinMotion\duo-matrix.csv'),
    [string]$WinMotionExe = (Join-Path $PSScriptRoot '..\src\WinMotion\bin\Release\net10.0-windows\WinMotion.exe'),
    [string]$Probe = (Join-Path $PSScriptRoot '..\tools\ClickProbe\bin\Release\net10.0-windows\ClickProbe.exe'),
    [string]$NameA = 'WorkBuddy - ',
    [string]$NameB = 'Clash Verge - ',
    [int]$SettleMs = 1500
)

$ErrorActionPreference = 'Stop'
$probeLog = Join-Path $env:LOCALAPPDATA 'WinMotion\probe.log'

# 5 cadences x 24 patterns = 120 scenarios. Patterns are the arrangements that actually
# differ for a state machine: pure runs (all A, all B), alternation, and asymmetric
# groupings up to 5:1, which is where "the second window never gets a clean hand-over"
# would show up.
$Intervals = @(300, 500, 900, 1200, 1500)
$Patterns = @(
    'AB', 'BA', 'AAB', 'ABB', 'ABA', 'BAB',
    'AAAB', 'ABBB', 'AABB', 'ABAB', 'ABBA', 'BAAB',
    'AAAAB', 'ABBBB', 'AAABB', 'AABBB', 'AAABBB', 'AB',
    'AABAB', 'ABBAB', 'ABABA', 'BABAB', 'AAAAAB', 'ABBBBB'
)

function Resolve-Button([string]$name) {
    & $WinMotionExe --taskbar-dump | Out-Null
    Start-Sleep -Milliseconds 150
    $lines = Get-Content $probeLog
    $l = $lines | Where-Object { $_ -match [regex]::Escape($name) } | Select-Object -First 1
    if (-not $l) { return $null }
    if ($l -match '\((\d+),(\d+) (\d+)x(\d+)\)') {
        return @{
            X = [int]$matches[1] + [int]([int]$matches[3] / 2)
            Y = [int]$matches[2] + [int]([int]$matches[4] / 2)
        }
    }
    return $null
}

function Resolve-Hwnd([string]$processName) {
    $p = Get-Process -Name $processName -ErrorAction SilentlyContinue |
         Where-Object { $_.MainWindowHandle -ne 0 } | Select-Object -First 1
    if ($p) { return ('0x{0:X}' -f $p.MainWindowHandle.ToInt64()) }
    return $null
}

$outDir = Split-Path -Parent $Out
if ($outDir -and -not (Test-Path $outDir)) { New-Item -ItemType Directory -Path $outDir -Force | Out-Null }

$rows = New-Object System.Collections.Generic.List[object]
$total = [Math]::Min($Scenarios, $Intervals.Count * $Patterns.Count)
$index = 0
$started = Get-Date
Write-Host "duo-matrix: $total scenarios x $Clicks clicks, output -> $Out"

for ($i = 0; $i -lt $Intervals.Count -and $index -lt $total; $i++) {
    $gap = $Intervals[$i]
    foreach ($pat in $Patterns) {
        if ($index -ge $total) { break }
        $index++

        $hA = Resolve-Hwnd 'WorkBuddy-app'
        $hB = Resolve-Hwnd 'clash-verge'
        $bA = Resolve-Button $NameA
        $bB = Resolve-Button $NameB
        if (-not $hA -or -not $hB -or -not $bA -or -not $bB) {
            Write-Host ("[{0}/{1}] gap={2} pattern={3} SKIP (target missing: hA={4} hB={5})" -f `
                $index, $total, $gap, $pat, $hA, $hB)
            continue
        }

        # both windows start minimized, so the pattern's parity is testable
        & $Probe min $hA | Out-Null
        & $Probe min $hB | Out-Null
        Start-Sleep -Milliseconds $SettleMs

        $sw = [Diagnostics.Stopwatch]::StartNew()
        # NOT $out: PowerShell variable names are case-insensitive and $out IS the
        # -Out parameter, so assigning the probe output here rewrote the CSV path.
        $probeOut = & $Probe duo $hA $bA.X $bA.Y $hB $bB.X $bB.Y $pat $gap $Clicks 2>&1
        $sw.Stop()

        $summary = $probeOut | Where-Object { "$_" -like 'SUMMARY*' } | Select-Object -Last 1
        $row = [ordered]@{
            n         = $index
            gap_ms    = $gap
            pattern   = $pat
            clicks    = $Clicks
            secs      = [math]::Round($sw.Elapsed.TotalSeconds, 1)
            a_clicks  = $null; a_flips = $null; a_ok = $null
            b_clicks  = $null; b_flips = $null; b_ok = $null
            verdict   = 'NO-SUMMARY'
        }
        if ($summary -match 'A_clicks=(\d+) A_flips=(\d+) A_start=(\S+) A_end=(\S+) B_clicks=(\d+) B_flips=(\d+) B_start=(\S+) B_end=(\S+)') {
            $row.a_clicks = [int]$matches[1]; $row.a_flips = [int]$matches[2]
            $row.b_clicks = [int]$matches[5]; $row.b_flips = [int]$matches[6]
            # "correct" = every click on that window caused a flip
            $row.a_ok = ($row.a_flips -eq $row.a_clicks)
            $row.b_ok = ($row.b_flips -eq $row.b_clicks)
            $row.verdict = if ($row.a_ok -and $row.b_ok) { 'OK' } else { 'MISS' }
        }
        $rows.Add([pscustomobject]$row)
        Write-Host ("[{0}/{1}] gap={2,-4} pattern={3,-6} A {4}/{5}  B {6}/{7}  {8}s  {9}" -f `
            $index, $total, $gap, $pat, $row.a_flips, $row.a_clicks, $row.b_flips, $row.b_clicks, $row.secs, $row.verdict)
        $rows | Export-Csv -Path $Out -NoTypeInformation -Encoding UTF8
    }
}

$okCount = ($rows | Where-Object { $_.verdict -eq 'OK' }).Count
$miss = $rows.Count - $okCount
Write-Host ("done: {0} scenarios in {1:F1} min — OK={2} MISS={3}" -f `
    $rows.Count, ((Get-Date) - $started).TotalMinutes, $okCount, $miss)
Write-Host "csv: $Out"
