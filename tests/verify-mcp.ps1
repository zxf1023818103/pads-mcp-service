param(
    [Parameter(Mandatory = $true)]
    [string]$ExePath,
    [int]$Port = 18768
)
$ErrorActionPreference = "Stop"

if (-not (Test-Path $ExePath)) { throw "Executable not found: $ExePath" }
$base = "http://127.0.0.1:$Port"

function Parse-McpResponse([string]$raw) {
    $trimmed = $raw.Trim()
    if ($trimmed.StartsWith("{")) { return $trimmed | ConvertFrom-Json }
    $dataLines = @($trimmed -split "`r?`n" | Where-Object { $_.StartsWith("data:") } | ForEach-Object { $_.Substring(5).Trim() })
    if ($dataLines.Count -gt 0) { return ($dataLines[-1] | ConvertFrom-Json) }
    throw "Unrecognized MCP response format: $trimmed"
}

function Call-Mcp([int]$id, [string]$method, $paramsObj) {
    $payload = @{ jsonrpc = "2.0"; id = $id; method = $method; params = $paramsObj } | ConvertTo-Json -Depth 10 -Compress
    $headers = @{ Accept = "application/json, text/event-stream" }
    $resp = Invoke-WebRequest -Uri "$base/mcp" -Method Post -ContentType "application/json" -Headers $headers -Body $payload -TimeoutSec 30
    return Parse-McpResponse $resp.Content
}

Write-Host "=== Starting PadsMcpService console smoke test on port $Port ===" -ForegroundColor Cyan
$proc = Start-Process -FilePath $ExePath -ArgumentList "--console --port $Port" -PassThru -WindowStyle Hidden
try {
    $health = $null
    for ($i = 0; $i -lt 40; $i++) {
        Start-Sleep -Milliseconds 250
        try {
            $h = Invoke-RestMethod -Uri "$base/health" -Method Get -TimeoutSec 2
            if ($h.status -eq "ok") { $health = $h; break }
        } catch {}
    }
    if (-not $health) { throw "Server failed to respond healthy on $base/health" }
    Write-Host "[PASS] /health: version=$($health.version) sdk=$($health.sdk) staThreadId=$($health.staThreadId) coInit=$($health.coInitStatus)" -ForegroundColor Green

    if ($health.staThreadId -le 0) { throw "Invalid staThreadId: $($health.staThreadId)" }
    if ($health.coInitStatus -notmatch "STA|COINIT_APARTMENTTHREADED") { throw "Unexpected coInitStatus: $($health.coInitStatus)" }

    $init = Call-Mcp 1 "initialize" @{
        protocolVersion = "2025-03-26"
        capabilities = @{}
        clientInfo = @{ name = "ci-smoke-test"; version = "1.0" }
    }
    if ($init.result.serverInfo.name -ne "pads-mcp") { throw "Unexpected serverInfo.name: $($init.result.serverInfo.name)" }
    Write-Host "[PASS] initialize: protocol=$($init.result.protocolVersion) server=$($init.result.serverInfo.name) v$($init.result.serverInfo.version)" -ForegroundColor Green

    $toolsResp = Call-Mcp 2 "tools/list" @{}
    $toolNames = @($toolsResp.result.tools | ForEach-Object { $_.name })
    $expected = @(
        "pads_status", "pads_layout_get_summary", "pads_layout_remove_refdes",
        "pads_layout_move_components", "pads_layout_select", "pads_layout_save",
        "pads_layout_open", "pads_layout_run_vbs", "pads_designer_run_vbs",
        "pads_capture_screenshot", "pads_read_output"
    )
    foreach ($e in $expected) {
        if ($toolNames -notcontains $e) { throw "Missing expected MCP tool: $e" }
    }
    Write-Host "[PASS] tools/list: $($toolNames.Count) tools verified" -ForegroundColor Green

    # Concurrency test: 3 parallel async pads_status calls must serialize onto the single STA thread
    $client = [System.Net.Http.HttpClient]::new()
    $client.Timeout = [TimeSpan]::FromSeconds(30)
    $tasks = @()
    for ($k = 1; $k -le 3; $k++) {
        $req = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::Post, "$base/mcp")
        $req.Headers.Add("Accept", "application/json, text/event-stream")
        $body = (@{ jsonrpc = "2.0"; id = (10 + $k); method = "tools/call"; params = @{ name = "pads_status"; arguments = @{} } } | ConvertTo-Json -Depth 6 -Compress)
        $req.Content = [System.Net.Http.StringContent]::new($body, [System.Text.Encoding]::UTF8, "application/json")
        $tasks += $client.SendAsync($req)
    }
    [System.Threading.Tasks.Task]::WaitAll($tasks)
    $tids = @()
    foreach ($t in $tasks) {
        $rawStr = $t.Result.Content.ReadAsStringAsync().GetAwaiter().GetResult()
        $parsed = Parse-McpResponse $rawStr
        if ($parsed.result.isError) { throw "pads_status returned isError=true: $rawStr" }
        $j = $parsed.result.content[0].text | ConvertFrom-Json
        $tids += $j.staDispatcher.staThreadId
    }
    $client.Dispose()
    $uniq = @($tids | Select-Object -Unique)
    if ($uniq.Count -ne 1 -or $uniq[0] -ne $health.staThreadId) {
        throw "Concurrent STA serialization failed! Expected all on $($health.staThreadId), got ($($tids -join ','))"
    }
    Write-Host "[PASS] 3x concurrent pads_status serialized on single STA thread ($($tids -join ','))" -ForegroundColor Green

    # Graceful pads_read_output check (must succeed cleanly even on CI runner without PADS installed)
    $ro = Call-Mcp 20 "tools/call" @{
        name = "pads_read_output"
        arguments = @{ target = "layout"; include_drc_errors = $true; include_ui_output = $true; include_log_files = $true }
    }
    if ($ro.result.isError) { throw "pads_read_output returned isError=true" }
    $roJson = $ro.result.content[0].text | ConvertFrom-Json
    if (-not $roJson.ok -or -not $roJson.ui.ok) { throw "pads_read_output payload invalid" }
    Write-Host "[PASS] pads_read_output graceful check: ok=$($roJson.ok) staThreadId=$($roJson.staThreadId)" -ForegroundColor Green

    $h2 = Invoke-RestMethod -Uri "$base/health" -Method Get -TimeoutSec 2
    if ($h2.staCompletedJobs -lt 4) { throw "Expected staCompletedJobs >= 4, got $($h2.staCompletedJobs)" }
    Write-Host "[PASS] Post-test /health: staCompletedJobs=$($h2.staCompletedJobs) pending=$($h2.staPendingQueue)" -ForegroundColor Green
}
finally {
    if ($proc -and -not $proc.HasExited) {
        Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue
        $proc.WaitForExit(3000) | Out-Null
    }
}
Write-Host "=== MCP Smoke Tests PASSED ===" -ForegroundColor Green
