[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Cli,
    [Parameter(Mandatory)][string]$OutputDirectory
)

$ErrorActionPreference = 'Stop'
$cliPath = (Resolve-Path -LiteralPath $Cli).Path
$output = [System.IO.Path]::GetFullPath($OutputDirectory)
$state = Join-Path $output ('gate-state-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $output | Out-Null
$jobFile = Join-Path $state 'job.json'
$jobId = [guid]::NewGuid().ToString('D')
function Invoke-Ctm {
    param([string[]]$Arguments)
    $json = & $cliPath @Arguments --state-dir $state
    if ($LASTEXITCODE -ne 0) { throw "CTM returned $LASTEXITCODE for $($Arguments[0]): $json" }
    return ($json | ConvertFrom-Json)
}

$quota = Invoke-Ctm -Arguments @('quota')
$bucketNames = @($quota.buckets.PSObject.Properties.Name)
if ($quota.status -ne 'ok' -or $bucketNames.Count -ne 1) {
    throw 'This acceptance test requires an available live quota snapshot and one bucket.'
}
$bucket = $quota.buckets.PSObject.Properties[$bucketNames[0]].Value
if ($null -eq $bucket.primary -or $null -eq $bucket.secondary -or
    ($bucket.primary.usedPercent -le 0 -and $bucket.secondary.usedPercent -le 0)) {
    throw 'This no-model acceptance test requires two known windows and at least one with nonzero usage.'
}

$base = Get-Date
$ahead = if ($base.Second -lt 43) { 1 } else { 2 }
$start = $base.AddMinutes($ahead).ToString('yyyy-MM-ddTHH:mm')
$job = @{
    id = $jobId; name = 'CTM acceptance gate (live)'; cwd = $output
    prompt = 'This is a gated acceptance fixture. Reply CTM_GATE_MUST_NOT_RUN.'
    triggerMode = 'schedule_with_quota_gate'; approvalPolicy = 'never'; sandbox = 'read-only'; timeoutSec = 120
    schedule = @{kind='once';localStart=$start;catchUpSec=900}
    quota = @{limitId=$bucketNames[0];kind='remaining_at_least';window='both';remainingPercent=100;maxWaitSec=60}
}
$job | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $jobFile -Encoding utf8
$gateSeen = $false
$run = $null
try {
    $saved = Invoke-Ctm -Arguments @('jobs','save','--file',$jobFile)
    if ($saved.schedulerState -ne 'registered') { throw "Schedule registration failed: $($saved.schedulerError)" }
    $report = Invoke-Ctm -Arguments @('scheduler','status')
    Write-Host "Waiting for the live gate at $start in $($report.folder)"
    $deadline = ([datetime]$start).AddSeconds(145)
    while ((Get-Date) -lt $deadline) {
        if (!$gateSeen) {
            $gates = & python -c "import sqlite3,sys; from pathlib import Path; c=sqlite3.connect(Path(sys.argv[1]).as_uri()+'?mode=ro',uri=True); print(c.execute('select count(*) from gates').fetchone()[0])" (Join-Path $state 'state.db')
            if ($LASTEXITCODE -ne 0) { throw 'Failed to read gate test evidence.' }
            if ([int]$gates -eq 1) {
                $gateSeen = $true
                Write-Host 'Observed the waiting gate before creation of a run record.'
            }
        }
        $run = Invoke-Ctm -Arguments @('runs','list','--job',$jobId)
        if ($run) { break }
        Start-Sleep -Seconds 4
    }
    if (!$gateSeen -or @($run).Count -ne 1 -or $run.status -ne 'skipped_quota' -or
        $run.threadId -or $run.turnId -or $run.error -ne 'gate_wait_expired') {
        throw 'The live gate did not produce the expected terminal skip.'
    }
    [ordered]@{
        passed=$true; state=$state; taskFolder=$report.folder; scheduledLocal=$start
        gateObserved=$gateSeen; runId=$run.id; source=$run.source; slotEpoch=$run.slotEpoch
        status=$run.status; modelInvoked=$false
    } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $output 'live-gate-evidence.json') -Encoding utf8
    Write-Host 'PASS live quota gate: wait observed, one original-slot skip, no Codex thread.'
}
finally {
    Invoke-Ctm -Arguments @('scheduler','uninstall') | ConvertTo-Json -Depth 5 |
        Set-Content -LiteralPath (Join-Path $output 'live-gate-cleanup.json') -Encoding utf8
}
