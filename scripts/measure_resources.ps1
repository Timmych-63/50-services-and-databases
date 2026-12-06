# Windows PowerShell 5.1. Only the dedicated acceptance project is started/stopped.
# Default: complete acceptance, including SEC UI + one neutral Ollama generation.
# -Phase isolated: no Ollama or SEC requirement; combined is explicitly NOT TESTED.
param(
    [ValidateSet("all","isolated")][string]$Phase = "all",
    [string]$OutputDir = "",
    [string]$SecUrl = "http://127.0.0.1:8766",
    [string]$OllamaModel = "qwen2.5:7b"
)
$ErrorActionPreference = "Stop"
$root = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$project = "shop50-acceptance"
if (-not $OutputDir) { $OutputDir = Join-Path $root ("results\acceptance-" + (Get-Date -Format "yyyyMMdd-HHmmss")) }
New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null
$OutputDir = (Resolve-Path $OutputDir).Path
$compose = @("compose","--project-name",$project,"-f",(Join-Path $root "docker-compose.yml"))
$samples = New-Object System.Collections.Generic.List[object]
$steps = New-Object System.Collections.Generic.List[object]
$state = "FAIL"; $combined = "NOT_TESTED"; $owned = $false; $job = $null
$failure = ""; $phaseName = "baseline"; $startupSeconds = $null

function Record-Step($name, $code) {
    $steps.Add([pscustomobject]@{name=$name;exitCode=$code}) | Out-Null
    Write-Host ("{0}: exit {1}" -f $name,$code)
}
function Check-Docker([string]$name,[string[]]$argList) {
    # Direct invocation preserves each argument, including filenames with spaces.
    $oldPref = $ErrorActionPreference
    try {
        $ErrorActionPreference = "Continue"
        $lines = & docker @argList 2>&1
        $code = $LASTEXITCODE
    } finally { $ErrorActionPreference = $oldPref }
    $lines | Out-File (Join-Path $OutputDir ($name + ".log")) -Encoding utf8
    Record-Step $name $code
    if ($code -ne 0) { throw "$name failed; see log" }
    return $lines
}
function Get-ModelState {
    try { return @((Invoke-RestMethod "http://127.0.0.1:11434/api/ps" -TimeoutSec 4).models) }
    catch { return @() }
}
function Get-Sample([string]$phase) {
    $m = Get-CimInstance Win32_PerfFormattedData_PerfOS_Memory
    $pf = @(Get-CimInstance Win32_PageFileUsage)
    $gpu = $null
    if (Get-Command nvidia-smi -ErrorAction SilentlyContinue) {
        $gpu = @(& nvidia-smi --query-gpu=memory.total,memory.used,utilization.gpu --format=csv,noheader,nounits 2>$null)
    }
    $stats = @(& docker stats --no-stream --format "{{json .}}" 2>$null |
        ForEach-Object { try { $_ | ConvertFrom-Json } catch {} })
    $models = @(Get-ModelState | ForEach-Object {
        [pscustomobject]@{name=$_.name;model=$_.model;size=$_.size;size_vram=$_.size_vram;context_length=$_.context_length}
    })
    $sec = $null
    try {
        $s = Invoke-RestMethod ($SecUrl.TrimEnd("/") + "/api/state") -TimeoutSec 4
        $sec = @{running=$s.running;status=$s.status;provider=$s.config.provider;context=$s.config.llm.num_ctx}
    } catch {}
    $fixtureBytes = 0.0
    foreach ($row in @($stats | Where-Object { $_.Name -like "$project-*" })) {
        $used = ($row.MemUsage -split "/")[0].Trim()
        if ($used -match '^([0-9.]+)\s*(B|KiB|MiB|GiB|kB|MB|GB)$') {
            $v = [double]::Parse($Matches[1],[Globalization.CultureInfo]::InvariantCulture)
            $mult = @{"B"=1;"KiB"=1024;"MiB"=1048576;"GiB"=1073741824;"kB"=1000;"MB"=1000000;"GB"=1000000000}
            $fixtureBytes += $v * $mult[$Matches[2]]
        }
    }
    $gpuUsedMiB = $null
    if ($gpu -and $gpu[0] -match '^\s*\d+\s*,\s*(\d+)') { $gpuUsedMiB = [int]$Matches[1] }
    $entry = [pscustomobject]@{
        time=(Get-Date).ToString("o");phase=$phase;freeRAMMiB=[int]$m.AvailableMBytes
        commitBytes=[int64]$m.CommittedBytes;commitLimit=[int64]$m.CommitLimit
        pagesIn=[int64]$m.PagesInputPersec;pagesOut=[int64]$m.PagesOutputPersec
        pagefileMB=($pf | Measure-Object CurrentUsage -Sum).Sum
        gpu=$gpu;gpuUsedMiB=$gpuUsedMiB;fixtureMemoryMiB=[math]::Round($fixtureBytes/1MB,2);models=$models;sec=$sec;containers=$stats
    }
    $samples.Add($entry) | Out-Null
    $entry | ConvertTo-Json -Depth 8 -Compress | Add-Content (Join-Path $OutputDir "samples.jsonl") -Encoding UTF8
    Write-Host ("{0}: free={1} MiB commit={2:P0} page-in={3}" -f $phase,$entry.freeRAMMiB,($entry.commitBytes/[math]::Max([long]1,[long]$entry.commitLimit)),$entry.pagesIn)
}
function Run-Monitored([string]$name,[string[]]$argList,[int]$timeoutSec) {
    $out = Join-Path $OutputDir ($name + ".stdout.log")
    $err = Join-Path $OutputDir ($name + ".stderr.log")
    # Start-Process joins ArgumentList on Windows; quote every argument explicitly.
    if (@($argList | Where-Object { $_.Contains('"') }).Count) { throw "Unexpected quote in Docker argument" }
    $argString = ($argList | ForEach-Object { '"' + $_ + '"' }) -join ' '
    $p = Start-Process -FilePath "docker" -ArgumentList $argString -NoNewWindow -PassThru -RedirectStandardOutput $out -RedirectStandardError $err
    $null = $p.Handle
    $until = (Get-Date).AddSeconds($timeoutSec)
    try {
        do {
            Get-Sample $name
            if ((Get-Date) -gt $until) { throw "$name timed out" }
            if (-not $p.HasExited) { Start-Sleep -Seconds 2 }
        } while (-not $p.HasExited)
        $p.WaitForExit()
        Record-Step $name $p.ExitCode
        if ($p.ExitCode -ne 0) { throw "$name failed; see $out and $err" }
    } finally {
        if (-not $p.HasExited) { try { $p.Kill() } catch {} }
        $p.Dispose()
    }
}
function Check-Stack {
    foreach ($svc in @("postgres","catalog","order")) {
        $id = (Check-Docker ("id-"+$svc) ($compose+@("ps","-q",$svc)) | Select-Object -Last 1).ToString().Trim()
        if (-not $id) { throw "$svc container missing" }
        $raw = Check-Docker ("inspect-"+$svc) @("inspect",$id)
        $c = @((($raw -join "`n") | ConvertFrom-Json))[0]
        if ($c.State.Status -ne "running" -or $c.State.Health.Status -ne "healthy" -or $c.State.OOMKilled -or $c.RestartCount -ne 0) { throw "$svc unhealthy, OOM or restarted" }
        if ($c.HostConfig.Memory -le 0 -or ($c.HostConfig.NanoCpus -le 0 -and $c.HostConfig.CpuQuota -le 0)) { throw "$svc resource limits missing" }
        if ($c.HostConfig.PortBindings -and @($c.HostConfig.PortBindings.PSObject.Properties).Count -gt 0) { throw "$svc unexpected published ports" }
        $nets = @($c.NetworkSettings.Networks.PSObject.Properties.Name)
        if ($nets.Count -ne 1 -or $nets[0] -ne ($project+"_shopnet")) { throw "$svc unexpected network attachment" }
    }
    $net = Check-Docker "inspect-network" @("network","inspect",($project+"_shopnet"))
    $n = @(($net -join "`n" | ConvertFrom-Json))[0]
    if (-not $n.Internal) { throw "Network is not internal" }
}
function Test-Normal([string]$name) {
    Run-Monitored $name ($compose+@("--profile","test","run","--rm","--no-deps","test-runner")) 180
}
function Collect-ServiceLogs {
    $lines = Check-Docker "service-logs" ($compose+@("logs","--no-color","catalog","order","postgres"))
    # Application/test assertions detect failures directly; logs are retained for review.
}
try {
    if (-not (Get-Command docker -ErrorAction SilentlyContinue)) { throw "Docker CLI not found" }
    Check-Docker "docker-version" @("info","--format","{{.ServerVersion}}") | Out-Null
    $existing = Check-Docker "existing" @("ps","-aq","--filter","label=com.docker.compose.project=$project")
    if (@($existing | Where-Object { $_.ToString().Trim() }).Count) { throw "Acceptance project already has containers; inspect them before running again" }
    $ordinary = Check-Docker "ordinary-project" @("ps","-q","--filter","label=com.docker.compose.project=shop50")
    if (@($ordinary | Where-Object { $_.ToString().Trim() }).Count) { throw "Stop the ordinary shop50 stack before acceptance (no duplicate fixture instances)" }
    if ($Phase -eq "all") {
        $sec = Invoke-RestMethod ($SecUrl.TrimEnd("/")+"/api/state") -TimeoutSec 5
        if ($sec.running) { throw "Stop the current SEC run first; do not run two LLM requests concurrently" }
        $available = @((Invoke-RestMethod "http://127.0.0.1:11434/api/tags" -TimeoutSec 5).models)
        if (-not ($available | Where-Object { $_.name -eq $OllamaModel -or $_.model -eq $OllamaModel })) { throw "Required Ollama model not installed: $OllamaModel" }
        $loaded = @(Get-ModelState)
        if ($loaded.Count -ne 0) { throw "Unload models before the build; leave the SEC web UI running" }
    }
    Get-Sample "baseline"
    $phaseName = "build"
    Check-Docker "compose-config" ($compose+@("--profile","test","config")) | Out-Null
    # Build all images serially; no LLM is loaded during this part.
    foreach ($svc in @("catalog","order","test-runner")) {
        Check-Docker ("build-"+$svc) ($compose+@("--profile","test","build","--pull",$svc)) | Out-Null
    }
    $owned = $true
    $phaseName = "idle"
    $t = Measure-Command { Check-Docker "start" ($compose+@("up","-d","--wait","--wait-timeout","120")) | Out-Null }
    $startupSeconds = [math]::Round($t.TotalSeconds,2)
    Write-Host ("Startup seconds: {0:N1}" -f $startupSeconds)
    Check-Stack
    1..3 | ForEach-Object { Get-Sample "idle"; Start-Sleep 2 }
    $phaseName = "functional"
    Check-Docker "runner-isolation" ($compose+@("--profile","test","run","--rm","--no-deps","test-runner","python","scenarios/check_isolation.py")) | Out-Null
    Test-Normal "functional"
    # Isolated outage: the outer runner controls lifecycle; test container has no Docker socket.
    Check-Docker "stop-catalog" ($compose+@("stop","catalog")) | Out-Null
    try {
        Run-Monitored "catalog-outage" ($compose+@("--profile","test","run","--rm","--no-deps","-e","TEST_DB_ADMIN_DSN=","test-runner","pytest","-v","scenarios/catalog_outage.py")) 120
    } finally {
        Check-Docker "restart-catalog" ($compose+@("up","-d","--wait","--wait-timeout","120","catalog")) | Out-Null
    }
    Check-Stack
    Test-Normal "baseline-after-outage"
    if ($Phase -eq "all") {
        $phaseName = "combined"
        $sec = Invoke-RestMethod ($SecUrl.TrimEnd("/")+"/api/state") -TimeoutSec 5
        if ($sec.running) { throw "SEC started an active run; combined test would compete for LLM" }
        $job = Start-Job -ArgumentList $OllamaModel -ScriptBlock {
            param($model)
            $ErrorActionPreference = "Stop"
            $body = @{model=$model;prompt="Write a numbered list of 120 short neutral facts about basic arithmetic and geometry.";stream=$false;keep_alive="10m";options=@{num_ctx=8192;num_predict=1700;temperature=0.2}} | ConvertTo-Json -Depth 5
            $r = Invoke-RestMethod "http://127.0.0.1:11434/api/generate" -Method Post -ContentType "application/json" -Body $body -TimeoutSec 360
            if (-not $r.done -or -not $r.response) { throw "Neutral inference failed" }
            [pscustomobject]@{done=$r.done;reason=$r.done_reason;tokens=$r.eval_count;seconds=$r.total_duration/1e9}
        }
        $deadline = (Get-Date).AddSeconds(120)
        do {
            Get-Sample "combined-load"
            $loaded = @(Get-ModelState)
            if ($loaded.Count -gt 1 -or @($loaded | Where-Object { $_.name -ne $OllamaModel -and $_.model -ne $OllamaModel }).Count) { throw "Unexpected additional model loaded" }
            if ($loaded.Count -eq 1) { break }
            if ($job.State -ne "Running" -or (Get-Date) -gt $deadline) { throw "Model loading not confirmed" }
            Start-Sleep 2
        } while ($true)
        if ($job.State -ne "Running") { throw "Inference completed before overlap; combined test must be repeated" }
        Test-Normal "combined-functional"
        $until = (Get-Date).AddSeconds(360)
        while ($job.State -eq "Running") {
            Get-Sample "combined-inference"
            if ((Get-Date) -gt $until) { throw "Neutral inference timed out" }
            Start-Sleep 2
        }
        if ($job.State -ne "Completed") { throw "Neutral inference did not complete" }
        Receive-Job $job -ErrorAction Stop | ConvertTo-Json -Depth 4 | Set-Content (Join-Path $OutputDir "inference.json") -Encoding UTF8
        Remove-Job $job; $job = $null
        Get-Sample "combined-end"
        Check-Stack
        $combinedSamples = @($samples | Where-Object { $_.phase -like "combined*" })
        if (@($combinedSamples | Where-Object { $_.fixtureMemoryMiB -gt 1536 }).Count) { throw "Fixture exceeded 1.5 GiB memory budget" }
        if (@($combinedSamples | Where-Object { $null -eq $_.sec -or $_.sec.running }).Count) { throw "SEC UI availability or idle state was not maintained" }
        if (@($combinedSamples | Where-Object { $_.commitBytes -ge (0.90*$_.commitLimit) -or $_.freeRAMMiB -lt 1024 }).Count) { throw "Insufficient memory headroom during combined test" }
        if (@($combinedSamples | Where-Object { @($_.models).Count -gt 1 }).Count) { throw "More than one loaded model observed" }
        $highPaging = @($combinedSamples | Where-Object { $_.pagesIn -gt 1000 }).Count
        if ($highPaging -ge 3 -and $highPaging -gt ($combinedSamples.Count/2)) { throw "Sustained high page input; see raw samples (not proof of pagefile alone)" }
        $confirmed = @($combinedSamples | ForEach-Object { $_.models } | Where-Object { $_.context_length -eq 8192 })
        if (-not $confirmed.Count) { throw "Ollama did not expose the expected 8192 context; verify ollama ps" }
        $combined = "PASS (SEC UI + independent tests + neutral Ollama request, NOT a full SEC experiment)"
    }
    Check-Stack
    Collect-ServiceLogs
    $activeSamples = @($samples | Where-Object { $_.phase -ne "baseline" -and $_.phase -ne "afterstop" })
    if (-not @($activeSamples | Where-Object { $_.fixtureMemoryMiB -gt 0 }).Count) { throw "No fixture memory observations captured" }
    if (@($activeSamples | Where-Object { $_.fixtureMemoryMiB -gt 1536 }).Count) { throw "Fixture exceeded 1.5 GiB memory budget" }
    $state = "PASS"
} catch {
    $failure = $_.Exception.Message
    Write-Host "FAIL at $phaseName : $failure" -ForegroundColor Red
} finally {
    if ($job) { Stop-Job $job -ErrorAction SilentlyContinue; Remove-Job $job -Force -ErrorAction SilentlyContinue }
    if ($owned) {
        try { Check-Docker "final-logs" ($compose+@("logs","--no-color")) | Out-Null } catch {}
        try { Check-Docker "down" ($compose+@("down","--remove-orphans")) | Out-Null } catch { $state="FAIL"; $failure += "; cleanup failed: "+$_.Exception.Message }
        try { Get-Sample "afterstop" } catch { $state="FAIL"; $failure += "; afterstop sampling failed" }
    }
    $paging = @($samples | Where-Object { $_.phase -like "combined*" -and $_.pagesIn -gt 1000 }).Count
    $summary = [pscustomobject]@{verdict=$state;combined=$combined;failure=$failure;phase=$phaseName;startupSeconds=$startupSeconds;minFreeRAMMiB=($samples | Measure-Object freeRAMMiB -Minimum).Minimum;peakCommitBytes=($samples | Measure-Object commitBytes -Maximum).Maximum;peakFixtureMiB=($samples | Measure-Object fixtureMemoryMiB -Maximum).Maximum;peakGpuMiB=($samples | Measure-Object gpuUsedMiB -Maximum).Maximum;combinedHighPageInSamples=$paging;steps=$steps;samples=@($samples.ToArray())}
    $summary | ConvertTo-Json -Depth 10 | Set-Content (Join-Path $OutputDir "summary.json") -Encoding UTF8
    @("VERDICT: $state","COMBINED: $combined","FAILURE: $failure","OUTPUT: $OutputDir","MIN FREE RAM MiB: $($summary.minFreeRAMMiB)","PEAK COMMIT bytes: $($summary.peakCommitBytes)","PEAK FIXTURE MiB: $($summary.peakFixtureMiB)","PEAK GPU MiB: $($summary.peakGpuMiB)") | Set-Content (Join-Path $OutputDir "resource_summary.txt") -Encoding UTF8
    Write-Host "Results: $OutputDir"
    Write-Host "VERDICT: $state; COMBINED: $combined"
}
if ($state -ne "PASS") { exit 1 }
exit 0
