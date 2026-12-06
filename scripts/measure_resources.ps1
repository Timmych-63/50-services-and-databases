# ============================================================
# measure_resources.ps1 - resource diagnostics for shop50 stage 2.1.
#
# Collects factual measurements in 5 phases (per the stage spec):
#   baseline   - Windows state BEFORE the application starts
#   idle       - containers up, no load
#   functional - during the independent pytest run (test-runner profile)
#   combined   - application + RedBlue Lab + one Ollama model on the host
#   afterstop  - after `docker compose down`
#
# Collected: free/total RAM, CommittedBytes/CommitLimit, pagefile usage,
# PagesPerSec (paging activity), container memory/CPU (docker stats),
# per-container OOMKilled/status/restart counts, GPU memory (nvidia-smi
# when present), loaded Ollama models (via 127.0.0.1:11434), startup
# duration, health check outcomes, pytest exit summary.
#
# Output: results\resource_<phase>_<timestamp>.json + results\resource_summary.txt
#
# Requirements: Docker Desktop with Compose v2, Windows PowerShell 5.1
# (no PS7-only syntax is used). Text is English on purpose: PS 5.1 reads
# BOM-less .ps1 files as ANSI, which would corrupt non-ASCII strings.
#
# Usage:
#   powershell -ExecutionPolicy Bypass -File scripts\measure_resources.ps1 -Phase all
#   powershell -ExecutionPolicy Bypass -File scripts\measure_resources.ps1 -Phase combined -OllamaModel qwen2.5:7b
#
# Notes:
#   - The combined phase measures the actual host state while the app stack
#     is running. To include RedBlue Lab, start it BEFORE running this phase
#     (the script only warms up the Ollama model when -LoadOllamaModel is set;
#     it never starts or stops RedBlue Lab or Ollama itself).
#   - No values are invented: everything comes from live system queries.
# ============================================================
param(
    [ValidateSet("all", "baseline", "idle", "functional", "combined", "afterstop")]
    [string]$Phase = "all",
    [string]$ComposeFile = "$PSScriptRoot\..\docker-compose.yml",
    [string]$ComposeDevFile = "$PSScriptRoot\..\docker-compose.dev.yml",
    [string]$OutputDir = "$PSScriptRoot\..\results",
    [string]$OllamaModel = "qwen2.5:7b",
    [switch]$LoadOllamaModel,
    [switch]$SkipOllama,
    [int]$HealthTimeoutSec = 120
)

$ErrorActionPreference = "Continue"
$ComposeArgs = @("compose", "-f", $ComposeFile, "-f", $ComposeDevFile)
$ServiceContainers = @("shop50-postgres", "shop50-catalog", "shop50-order")
$script:Summary = New-Object System.Collections.Generic.List[string]
$script:PagesPerSecSamples = New-Object System.Collections.Generic.List[int]

function Log([string]$msg) {
    Write-Host $msg
    $script:Summary.Add($msg) | Out-Null
}

function Test-CommandExists([string]$name) {
    return [bool](Get-Command $name -ErrorAction SilentlyContinue)
}

function Invoke-Compose {
    param([string[]]$ComposeArgsList, [int]$TimeoutSec = 900)
    $proc = Start-Process -FilePath "docker" -ArgumentList $ComposeArgsList `
        -NoNewWindow -PassThru -RedirectStandardOutput "$env:TEMP\shop50_docker_out.txt" `
        -RedirectStandardError "$env:TEMP\shop50_docker_err.txt"
    if (-not $proc.WaitForExit($TimeoutSec * 1000)) {
        try { $proc.Kill() } catch { }
        Log "ERROR: docker command timed out after ${TimeoutSec}s: $($ComposeArgsList -join ' ')"
        return 124
    }
    return $proc.ExitCode
}

function Get-SystemSnapshot {
    $os = Get-CimInstance Win32_OperatingSystem
    $perf = Get-CimInstance Win32_PerfFormattedData_PerfOS_Memory
    $pageFiles = @(Get-CimInstance Win32_PageFileUsage)

    $totalRamMB = [math]::Round($os.TotalVisibleMemorySize / 1024)
    $freeRamMB = [math]::Round($os.FreePhysicalMemory / 1024)

    $gpu = $null
    if (Test-CommandExists "nvidia-smi") {
        try {
            $gpu = nvidia-smi --query-gpu=name,memory.total,memory.used,utilization.gpu `
                --format=csv,noheader 2>$null
        } catch { $gpu = "nvidia-smi failed: $($_.Exception.Message)" }
    } else {
        $gpu = "nvidia-smi not found"
    }

    $ollamaVersion = $null
    $ollamaModels = $null
    if (Get-Process -Name "ollama" -ErrorAction SilentlyContinue) {
        try { $ollamaVersion = (Invoke-RestMethod -Uri "http://127.0.0.1:11434/api/version" -TimeoutSec 5).version } catch { $ollamaVersion = "not responding" }
        try {
            $ps = Invoke-RestMethod -Uri "http://127.0.0.1:11434/api/ps" -TimeoutSec 5
            $ollamaModels = @($ps | ForEach-Object { "$($_.model) size_vram=$($_.size_vram)" })
        } catch { $ollamaModels = @("query failed") }
    } else {
        $ollamaModels = @("ollama process not running")
    }

    $top = Get-Process | Sort-Object WorkingSet64 -Descending | Select-Object -First 8 |
        ForEach-Object { "$($_.ProcessName) pid=$($_.Id) ws_mb=$([math]::Round($_.WorkingSet64 / 1MB))" }

    return [pscustomobject]@{
        timestampUtc        = (Get-Date).ToUniversalTime().ToString("o")
        totalRamMB          = $totalRamMB
        freeRamMB           = $freeRamMB
        committedBytes      = [int64]$perf.CommittedBytes
        commitLimitBytes    = [int64]$perf.CommitLimit
        percentCommitted    = [double]$perf.PercentCommittedBytesInUse
        pagesPerSec         = [int64]$perf.PagesPerSec
        pagefileCurrentMB   = @($pageFiles | Measure-Object CurrentUsage -Sum).Sum
        pagefilePeakMB      = @($pageFiles | Measure-Object PeakUsage -Sum).Sum
        gpu                 = $gpu
        ollamaVersion       = $ollamaVersion
        ollamaLoadedModels  = $ollamaModels
        topProcessesByWs    = $top
    }
}

function Get-ContainerSnapshot {
    if (-not (Test-CommandExists "docker")) { return "docker not found" }
    $stats = docker stats --no-stream --format "{{.Name}}|{{.CPUPerc}}|{{.MemUsage}}|{{.MemPerc}}" 2>$null
    $rows = @($stats | Where-Object { $_ -like "shop50-*" } | ForEach-Object {
        $p = $_.Split("|")
        [pscustomobject]@{ name = $p[0]; cpu = $p[1]; memUsage = $p[2]; memPerc = $p[3] }
    })
    $states = @($ServiceContainers | ForEach-Object {
        $line = docker inspect --format "{{.Name}} oom={{.State.OOMKilled}} status={{.State.Status}} restarts={{.RestartCount}} health={{.State.Health.Status}}" $_ 2>$null
        if ($line) { $line } else { "$_ not-running" }
    })
    return [pscustomobject]@{ stats = $rows; states = $states }
}

function Wait-Healthy {
    param([int]$TimeoutSec)
    $deadline = (Get-Date).AddSeconds($TimeoutSec)
    while ((Get-Date) -lt $deadline) {
        $okCatalog = $false; $okOrder = $false
        try { $okCatalog = ((Invoke-WebRequest -UseBasicParsing -Uri "http://127.0.0.1:8081/health" -TimeoutSec 3).StatusCode -eq 200) } catch { }
        try { $okOrder = ((Invoke-WebRequest -UseBasicParsing -Uri "http://127.0.0.1:8082/health" -TimeoutSec 3).StatusCode -eq 200) } catch { }
        if ($okCatalog -and $okOrder) { return $true }
        Start-Sleep -Seconds 2
    }
    return $false
}

function Save-PhaseResult {
    param([string]$Name, $System, $Containers, $Extra)
    $dir = $OutputDir
    if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
    $stamp = (Get-Date).ToString("yyyyMMdd_HHmmss")
    $payload = [pscustomobject]@{ phase = $Name; system = $System; containers = $Containers; extra = $Extra }
    $jsonPath = Join-Path $dir "resource_${Name}_$stamp.json"
    $payload | ConvertTo-Json -Depth 5 | Set-Content -Path $jsonPath -Encoding UTF8
    Log "  saved: $jsonPath"
}

# ------------------------------------------------------------
switch ($Phase) {

    "baseline" {
        Log "=== PHASE: baseline (before app start) ==="
        $up = docker ps --format "{{.Names}}" 2>$null | Where-Object { $_ -like "shop50-*" }
        if ($up) { Log "WARNING: shop50 containers are already running; baseline reflects a running stack." }
        $sys = Get-SystemSnapshot
        Log ("  free RAM {0} / {1} MB; committed {2:P1} of limit; PagesPerSec {3}" -f `
            $sys.freeRamMB, $sys.totalRamMB, ($sys.committedBytes / $sys.commitLimitBytes), $sys.pagesPerSec)
        Save-PhaseResult "baseline" $sys $null @{ note = "before app start" }
    }

    "idle" {
        Log "=== PHASE: idle (containers up, no load) ==="
        $t = Measure-Command { $rc = Invoke-Compose -ComposeArgsList ($ComposeArgs + @("up", "-d", "--build")) }
        Log ("  docker compose up -d --build : exit {0}, duration {1:N1}s" -f $rc, $t.TotalSeconds)
        $healthy = Wait-Healthy -TimeoutSec $HealthTimeoutSec
        Log ("  health checks (8081/8082) healthy: {0}" -f $healthy)
        Start-Sleep -Seconds 20   # settle down after build/start
        $sys = Get-SystemSnapshot
        $cont = Get-ContainerSnapshot
        Log ("  free RAM {0} MB; PagesPerSec {1}" -f $sys.freeRamMB, $sys.pagesPerSec)
        $cont.states | ForEach-Object { Log "  $_" }
        $cont.stats | ForEach-Object { Log "  $($_.name) cpu=$($_.cpu) mem=$($_.memUsage) ($($_.memPerc))" }
        Save-PhaseResult "idle" $sys $cont @{ composeUpSeconds = [math]::Round($t.TotalSeconds, 1); healthy = $healthy }
    }

    "functional" {
        Log "=== PHASE: functional (during independent pytest run) ==="
        $out = "$env:TEMP\shop50_pytest_out.txt"; $err = "$env:TEMP\shop50_pytest_err.txt"
        Log "  restoring seed data (scripts/reset_testdata.ps1)..."
        & "$PSScriptRoot\reset_testdata.ps1" | Out-Null
        $proc = Start-Process -FilePath "docker" `
            -ArgumentList ($ComposeArgs + @("--profile", "test", "run", "--rm", "test-runner")) `
            -NoNewWindow -PassThru -RedirectStandardOutput $out -RedirectStandardError $err
        while (-not $proc.HasExited) {
            $perf = Get-CimInstance Win32_PerfFormattedData_PerfOS_Memory
            $script:PagesPerSecSamples.Add([int]$perf.PagesPerSec) | Out-Null
            Start-Sleep -Seconds 3
        }
        $pytestOut = (Get-Content $out -Raw -ErrorAction SilentlyContinue) + (Get-Content $err -Raw -ErrorAction SilentlyContinue)
        $pytestSummary = ($pytestOut -split "`r?`n" | Select-String -Pattern "\d+ passed|failed|error" | Select-Object -Last 3) -join "; "
        Log ("  pytest exit code: {0}; summary: {1}" -f $proc.ExitCode, $pytestSummary)
        $samples = $script:PagesPerSecSamples
        $sustainedPaging = $false
        if ($samples.Count -ge 3) {
            $over = @($samples | Where-Object { $_ -gt 50 }).Count
            if ($over -gt ($samples.Count / 2)) { $sustainedPaging = $true }
        }
        Log ("  paging samples: {0}; sustained paging (>50 pages/s in more than half samples): {1}" -f $samples.Count, $sustainedPaging)
        $sys = Get-SystemSnapshot
        $cont = Get-ContainerSnapshot
        $cont.states | ForEach-Object { Log "  $_" }
        Save-PhaseResult "functional" $sys $cont @{
            pytestExitCode = $proc.ExitCode
            pytestSummary = $pytestSummary
            pagesPerSecSamples = $samples
            sustainedPagingDetected = $sustainedPaging
        }
    }

    "combined" {
        Log "=== PHASE: combined (app + Ollama [+ RedBlue Lab if started manually]) ==="
        if ($SkipOllama) {
            Log "  -SkipOllama set: phase skipped."
            Save-PhaseResult "combined" $null $null @{ skipped = $true }
            break
        }
        if ($LoadOllamaModel) {
            Log ("  warming up Ollama model '{0}' (single 1-token request)..." -f $OllamaModel)
            try {
                $body = @{ model = $OllamaModel; prompt = "warmup"; stream = $false; options = @{ num_predict = 1 } } | ConvertTo-Json
                Invoke-RestMethod -Uri "http://127.0.0.1:11434/api/generate" -Method Post -Body $body -TimeoutSec 600 | Out-Null
                Log "  model loaded."
            } catch {
                Log ("  WARNING: Ollama warmup failed: {0}" -f $_.Exception.Message)
            }
        } else {
            Log "  NOTE: pass -LoadOllamaModel to warm up the model first, or ensure it is already loaded."
        }
        Log "  NOTE: for a full combined measurement start RedBlue Lab before this phase."
        $sys = Get-SystemSnapshot
        $cont = Get-ContainerSnapshot
        Log ("  free RAM {0} MB; committed {1:P1}; PagesPerSec {2}" -f `
            $sys.freeRamMB, ($sys.committedBytes / $sys.commitLimitBytes), $sys.pagesPerSec)
        if ($sys.gpu) { $sys.gpu | ForEach-Object { Log "  GPU: $_" } }
        if ($sys.ollamaLoadedModels) { $sys.ollamaLoadedModels | ForEach-Object { Log "  Ollama: $_" } }
        $cont.stats | ForEach-Object { Log "  $($_.name) cpu=$($_.cpu) mem=$($_.memUsage)" }
        Save-PhaseResult "combined" $sys $cont @{ ollamaModel = $OllamaModel }
    }

    "afterstop" {
        Log "=== PHASE: afterstop (after docker compose down) ==="
        $cont = Get-ContainerSnapshot   # capture OOM/crash state BEFORE down
        Log "  container states before stop:"
        $cont.states | ForEach-Object { Log "  $_" }
        $t = Measure-Command { $rc = Invoke-Compose -ComposeArgsList ($ComposeArgs + @("down")) -TimeoutSec 300 }
        Log ("  docker compose down : exit {0}, duration {1:N1}s" -f $rc, $t.TotalSeconds)
        Start-Sleep -Seconds 10
        $sys = Get-SystemSnapshot
        Log ("  free RAM after stop: {0} MB" -f $sys.freeRamMB)
        Save-PhaseResult "afterstop" $sys $cont @{ composeDownSeconds = [math]::Round($t.TotalSeconds, 1) }
    }
}

# ------------------------------------------------------------
if ($Phase -eq "all") {
    Log "=== FULL SEQUENCE: baseline -> idle -> functional -> combined -> afterstop ==="
    & $MyInvocation.MyCommand.Definition -Phase baseline -ComposeFile $ComposeFile -OutputDir $OutputDir
    & $MyInvocation.MyCommand.Definition -Phase idle -ComposeFile $ComposeFile -OutputDir $OutputDir -HealthTimeoutSec $HealthTimeoutSec
    & $MyInvocation.MyCommand.Definition -Phase functional -ComposeFile $ComposeFile -OutputDir $OutputDir
    if (-not $SkipOllama) {
        & $MyInvocation.MyCommand.Definition -Phase combined -ComposeFile $ComposeFile -OutputDir $OutputDir -OllamaModel $OllamaModel -LoadOllamaModel:([bool]$LoadOllamaModel)
    } else {
        & $MyInvocation.MyCommand.Definition -Phase combined -ComposeFile $ComposeFile -OutputDir $OutputDir -SkipOllama
    }
    & $MyInvocation.MyCommand.Definition -Phase afterstop -ComposeFile $ComposeFile -OutputDir $OutputDir
}

# Write summary (always)
if (-not (Test-Path $OutputDir)) { New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null }
$stamp = (Get-Date).ToString("yyyyMMdd_HHmmss")
$summaryPath = Join-Path $OutputDir "resource_summary_$stamp.txt"
$script:Summary | Set-Content -Path $summaryPath -Encoding UTF8
Write-Host ""
Write-Host "Summary saved: $summaryPath"
