<# Quarantine-apply for curated dedupe verdicts. DRY-RUN by default: prints and
   returns the move plan; -Apply performs Move-Item into the quarantine mirror.
   NEVER deletes. Idempotent: already-quarantined losers report
   skip-already-moved. Verdicts are key-keyed, paths re-rooted from
   -ManifestRoot to -Root, so one curated sidecar replays against any tree that
   holds the same content (a test copy first, then the real library).

   Manifest shape (pinned contract): groups[{key, tier, members[{path, keeper?}]}].
   key is opaque group identity (exact: 16-hex sha256 prefix; probable: opaque
   composite string) — never re-derive it. Exactly one member per group carries
   keeper:true; unknown fields are ignored (tolerant reader).

   Plan-entry action vocabulary (each plan object is {key;from;to;action}):
     move                  - loser present in root, planned/executed move to quarantine
     skip-already-moved    - loser already in quarantine (or absent both places); nothing to do
     skip-keeper-missing   - resolve verdict but the keeper path isn't on disk; group skipped
     skip-keeper-not-in-group - the keeper is on disk but is not one of the group's copies, so nothing
                             says it holds the same audio; group skipped
     skip-file-changed     - the manifest says the file changed since its analysis (fileState
                             'updated') or could not be read ('error'), so it may no longer be a
                             copy. The keeper: group skipped. Another copy: that copy stays
     skip-single-copy      - fewer than 2 copies present in root and no loser in quarantine
     conflict-dest-exists  - quarantine destination already occupied by a different file;
                             move is REFUSED to avoid clobbering it (from=root path, to=quarantine path)
     skip-unknown-verdict  - sidecar verdict is neither null, 'resolve', nor 'expected' (e.g. a typo);
                             the user's intent could not be honored, surfaced instead of silently dropped #>
param(
    [Parameter(Mandatory=$true)][string]$Manifest,
    [Parameter(Mandatory=$true)][string]$Verdicts,
    [Parameter(Mandatory=$true)][string]$ManifestRoot,
    [Parameter(Mandatory=$true)][string]$Root,
    [string]$QuarantineRoot,
    [switch]$Apply,
    [string]$LogCsv
)
$ErrorActionPreference = 'Stop'
if (-not $QuarantineRoot) {
    # The quarantine goes beside the root. A whole drive or share has nothing beside it: 'D:' + '-quarantine' is a path
    # inside the current folder of drive D, and '\\server\share-quarantine' is another share.
    $rootFull = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Root)
    if ([IO.Path]::GetPathRoot($rootFull).TrimEnd('\') -eq $rootFull.TrimEnd('\')) {
        throw "apply-dedupe-verdicts: -Root $Root is a whole drive or share, so there is no folder beside it for the quarantine. Name one with -QuarantineRoot."
    }
    $QuarantineRoot = $Root.TrimEnd('\') + '-quarantine'
}
# A manifest path under -ManifestRoot, as the same file under -Root. The path is resolved before it is compared: one that
# climbs out of the root with '..' is not a file of this library, and gets no plan row.
function Re-Root([string]$path) {
    $mr = $ManifestRoot.TrimEnd('\') + '\'
    if (-not $path.StartsWith($mr, [System.StringComparison]::OrdinalIgnoreCase)) { return $null }
    try { $resolved = [IO.Path]::GetFullPath($path); $resolvedRoot = [IO.Path]::GetFullPath($mr) } catch { return $null }
    if (-not $resolved.StartsWith($resolvedRoot, [System.StringComparison]::OrdinalIgnoreCase)) { return $null }
    return (Join-Path $Root $path.Substring($mr.Length))
}
$m = Get-Content -LiteralPath $Manifest -Raw -Encoding UTF8 | ConvertFrom-Json
$v = Get-Content -LiteralPath $Verdicts -Raw -Encoding UTF8 | ConvertFrom-Json
$changedStates = @('updated', 'error')
$byKey = @{}; foreach ($e in $v.verdicts) { $byKey[$e.key] = $e }
$plan = New-Object System.Collections.ArrayList
$mode = 'DRY-RUN'; if ($Apply) { $mode = 'APPLY' }
$stamp = (Get-Date).ToUniversalTime().ToString('o')
if ($LogCsv) {
    $logDir = Split-Path -Parent $LogCsv
    if ($logDir -and -not (Test-Path -LiteralPath $logDir)) { New-Item -ItemType Directory -Path $logDir -Force | Out-Null }
}
# One plan row, written to the log at once: a run that stops part way has every move it made on record.
function Add-Plan($key, $from, $to, [string]$action) {
    $row = [pscustomobject]@{ key=$key; from=$from; to=$to; action=$action }
    [void]$plan.Add($row)
    if ($LogCsv) {
        $row | Select-Object @{n='timestampUtc';e={$stamp}}, @{n='mode';e={$mode}}, key, from, to, action |
            Export-Csv -LiteralPath $LogCsv -NoTypeInformation -Append -Encoding UTF8
    }
}
$stats = @{ resolve=0; expected=0; uncurated=0; moves=0; skipped=0; conflicts=0; unknownVerdicts=0 }
foreach ($g in $m.groups) {
    $e = $byKey[$g.key]
    if ($null -eq $e -or $null -eq $e.verdict) { $stats.uncurated++; continue }
    if ($e.verdict -eq 'expected') { $stats.expected++; continue }
    if ($e.verdict -ne 'resolve') {
        Write-Warning ("apply-dedupe-verdicts: unknown verdict '{0}' for key {1} - this edit is ignored" -f $e.verdict, $g.key)
        $stats.unknownVerdicts++
        Add-Plan $g.key $null $null 'skip-unknown-verdict'
        continue
    }
    $stats.resolve++
    $keep = Re-Root $e.keepPath
    if (-not $keep -or -not (Test-Path -LiteralPath $keep)) {
        Add-Plan $g.key $e.keepPath $null 'skip-keeper-missing'
        $stats.skipped++; continue
    }
    $keeperMember = @($g.members | Where-Object { (Re-Root $_.path) -eq $keep })
    if ($keeperMember.Count -eq 0) {
        Add-Plan $g.key $e.keepPath $null 'skip-keeper-not-in-group'
        $stats.skipped++; continue
    }
    if ($changedStates -contains $keeperMember[0].fileState) {
        Add-Plan $g.key $e.keepPath $null 'skip-file-changed'
        $stats.skipped++; continue
    }

    # Classify every member in the group (including keeper) independently -
    # presentInRoot / inQuarantine / absentBoth - so partial quarantine state
    # (some losers already moved, others still sitting in root) never masks
    # a loser that still needs to move.
    $presentInRootCount = 0
    $anyLoserInQuarantine = $false
    $classified = New-Object System.Collections.ArrayList
    foreach ($mem in $g.members) {
        $tp = Re-Root $mem.path
        if (-not $tp) { continue }
        $isKeep = ($tp -eq $keep)
        $inRoot = Test-Path -LiteralPath $tp
        if ($inRoot) { $presentInRootCount++ }
        $qp = $null; $inQuarantine = $false
        if (-not $isKeep) {
            $rel = $tp.Substring(($Root.TrimEnd('\') + '\').Length)
            $qp = Join-Path $QuarantineRoot $rel
            $inQuarantine = Test-Path -LiteralPath $qp
            if ($inQuarantine) { $anyLoserInQuarantine = $true }
        }
        [void]$classified.Add([pscustomobject]@{ tp=$tp; isKeep=$isKeep; inRoot=$inRoot; qp=$qp; inQuarantine=$inQuarantine; changed=($changedStates -contains $mem.fileState) })
    }

    if ($presentInRootCount -lt 2 -and -not $anyLoserInQuarantine) {
        Add-Plan $g.key $keep $null 'skip-single-copy'
        $stats.skipped++; continue
    }

    foreach ($c in $classified) {
        if ($c.isKeep) { continue }
        if ($c.inRoot) {
            if ($c.changed) {
                Add-Plan $g.key $c.tp $null 'skip-file-changed'
                $stats.skipped++
                continue
            }
            if (Test-Path -LiteralPath $c.qp) {
                # Quarantine destination is already occupied (e.g. loser was
                # quarantined on a prior run and a different file has since
                # reappeared at the same root path). Never overwrite it -
                # refuse the move and surface the conflict for the user.
                Add-Plan $g.key $c.tp $c.qp 'conflict-dest-exists'
                $stats.conflicts++
                continue
            }
            # The move first, then its row: the log never holds a move that failed.
            if ($Apply) {
                [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($c.qp)) | Out-Null
                Move-Item -LiteralPath $c.tp -Destination $c.qp
            }
            Add-Plan $g.key $c.tp $c.qp 'move'
            $stats.moves++
        } else {
            # inQuarantine or absentBoth - either way there's nothing left in
            # root to move; log it as already-moved to keep the audit trail.
            Add-Plan $g.key $c.tp $c.qp 'skip-already-moved'
            $stats.skipped++
        }
    }
}
$summary = ("apply-dedupe-verdicts [{0}]: groups={1} resolve={2} expected={3} uncurated={4} moves={5} skipped={6} conflicts={7}" -f `
    $mode, $m.groups.Count, $stats.resolve, $stats.expected, $stats.uncurated, $stats.moves, $stats.skipped, $stats.conflicts)
if ($stats.unknownVerdicts -gt 0) { $summary += (" unknownVerdicts={0}" -f $stats.unknownVerdicts) }
Write-Host $summary
$plan
