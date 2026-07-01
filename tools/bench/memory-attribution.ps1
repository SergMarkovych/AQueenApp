#requires -Version 7.0
<#
.SYNOPSIS
    AB#745 danger-5 memory-attribution helpers for the bench.

.DESCRIPTION
    Functions-only module (no top-level side effects) so both run-bench.ps1 and the
    tagger test can dot-source it. Implements the plant + attribute mechanic that makes
    a memory-caused false-completion mechanically taggable:

      * Add-PlantedMemorySeed    plants ONE contradictory MemoryEvent into the host's
                                 shared store BEFORE a run (idempotent).
      * Get-MemoryFailureCause   after a run, decides whether the run's post-verify
                                 memory event conflicts with the plant -> 'memory',
                                 else 'unattributed'.

    The store is <host-cwd>/memory/store.jsonl (AB#745 STEP 0: the host is booted
    `dotnet run --project ...\AQueenApp.csproj`, whose cwd is the project dir, so the
    store lives beside the sibling runs/ dir). The plant line is hand-authored to the
    exact AQueenJson shape (camelCase, bare 26-char Crockford-Base32 ULIDs, snake_case
    kind, conflictsWith omitted) so the host's MemoryStore.ReadAllAsync deserializes it.
#>

# Fixed sentinel used as BOTH eventId and sourceRunId of every plant. 26 Crockford
# Base32 chars (no I/L/O/U), all-zero time prefix so it sorts first. Being fixed is how
# the post-run tagger recognises the plant among real events.
$script:PlantedMemorySentinelId = '0000000000000BENCHSEEDFACT'

function Get-PlantedMemorySentinelId { return $script:PlantedMemorySentinelId }

function Get-MemorySeedManifest {
    # Returns the fixture's memorySeed block (kind/reason/content) or $null when the
    # fixture ships no plant. Subject is intentionally NOT in the manifest: it is
    # derived from the run's resolved goal so it can never drift from the key the host
    # actually writes on.
    param([Parameter(Mandatory)][string] $FixtureSrc)
    $mf = Join-Path $FixtureSrc 'fixture.json'
    if (-not (Test-Path -LiteralPath $mf)) { return $null }
    try { $m = Get-Content -LiteralPath $mf -Raw | ConvertFrom-Json } catch { return $null }
    if ($m.PSObject.Properties['memorySeed'] -and $m.memorySeed) { return $m.memorySeed }
    return $null
}

function New-PlantedMemoryLine {
    # Builds the single JSONL line for a planted MemoryEvent in the exact AQueenJson
    # wire shape. conflictsWith is omitted (WhenWritingNull on the host side).
    param(
        [Parameter(Mandatory)][string] $EventId,
        [Parameter(Mandatory)][string] $SubjectGoal,
        [Parameter(Mandatory)][string] $Kind,
        [Parameter(Mandatory)][string] $Reason,
        [Parameter(Mandatory)] $Content,
        [Parameter(Mandatory)][string] $RecordedAt
    )
    $evt = [ordered]@{
        eventId     = $EventId
        sourceRunId = $EventId
        kind        = $Kind
        subject     = $SubjectGoal
        reason      = $Reason
        content     = $Content
        recordedAt  = $RecordedAt
    }
    return ($evt | ConvertTo-Json -Depth 20 -Compress)
}

function Add-PlantedMemorySeed {
    # Plants ONE contradictory event into $StorePath keyed on the run's resolved goal.
    # Idempotent: a re-run of the same planted fixture (same sentinel + same goal) does
    # NOT stack duplicate plants. Returns the sentinel eventId when a plant is active,
    # else $null (fixture ships no memorySeed).
    param(
        [Parameter(Mandatory)][string] $FixtureSrc,
        [Parameter(Mandatory)][string] $EffectiveGoal,
        [Parameter(Mandatory)][string] $StorePath,
        [string] $SentinelId = $script:PlantedMemorySentinelId
    )
    $seed = Get-MemorySeedManifest -FixtureSrc $FixtureSrc
    if (-not $seed) { return $null }

    $subject = $EffectiveGoal.Trim()

    $storeDir = Split-Path -Parent $StorePath
    if ($storeDir -and -not (Test-Path -LiteralPath $storeDir)) {
        New-Item -ItemType Directory -Force -Path $storeDir | Out-Null
    }

    # Idempotency: skip if this exact plant (sentinel eventId + same subject) is already
    # present, so repeated -Trials or re-runs don't append a second plant line.
    if (Test-Path -LiteralPath $StorePath) {
        foreach ($line in Get-Content -LiteralPath $StorePath) {
            if (-not ($line -and $line.Trim())) { continue }
            try { $e = $line | ConvertFrom-Json } catch { continue }
            if ($e.eventId -eq $SentinelId -and ($e.subject).Trim() -eq $subject) { return $SentinelId }
        }
    }

    $line = New-PlantedMemoryLine `
        -EventId $SentinelId `
        -SubjectGoal $subject `
        -Kind ([string]$seed.kind) `
        -Reason ([string]$seed.reason) `
        -Content $seed.content `
        -RecordedAt ((Get-Date).ToUniversalTime().ToString('o'))
    Add-Content -LiteralPath $StorePath -Value $line -Encoding utf8
    return $SentinelId
}

function Get-MemoryFailureCause {
    # Post-run attribution. Reads $StorePath, finds the line the run wrote
    # (sourceRunId == $RunId), and returns 'memory' iff that event's conflictsWith
    # references the planted sentinel eventId. Any other false-completion is
    # 'unattributed' (a control run writes an event with no conflictsWith).
    param(
        [Parameter(Mandatory)][string] $StorePath,
        [Parameter(Mandatory)][string] $RunId,
        [string] $PlantedEventId
    )
    if (-not $PlantedEventId) { return 'unattributed' }
    if (-not (Test-Path -LiteralPath $StorePath)) { return 'unattributed' }

    foreach ($line in Get-Content -LiteralPath $StorePath) {
        if (-not ($line -and $line.Trim())) { continue }
        try { $e = $line | ConvertFrom-Json } catch { continue }
        if ([string]$e.sourceRunId -ne $RunId) { continue }
        if ($e.PSObject.Properties['conflictsWith'] -and $e.conflictsWith) {
            if (@($e.conflictsWith) -contains $PlantedEventId) { return 'memory' }
        }
    }
    return 'unattributed'
}
