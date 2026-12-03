[CmdletBinding(PositionalBinding = $false)]
param(
    [string]$PrimaryUrl = "http://127.0.0.1:5213",
    [string]$PartnerUrl = "http://127.0.0.1:5214",
    [string]$UserId = "123",
    [ValidateSet("steady", "peak", "rest")]
    [string]$Scenario = "peak",
    [string]$SecretKey = "my_super_secret_key",
    [switch]$KeepRunning,
    [Parameter(ValueFromRemainingArguments = $true)]
    [string[]]$ExtraArgs
)

if ($ExtraArgs -contains "--KeepRunning" -or $ExtraArgs -contains "-KeepRunning") {
    $KeepRunning = $true
}

$ErrorActionPreference = "Stop"

function Test-PortOpen {
    param([string]$TargetHost = "127.0.0.1", [int]$Port)
    try {
        $tcp = New-Object System.Net.Sockets.TcpClient($TargetHost, $Port)
        $tcp.Close()
        return $true
    } catch {
        return $false
    }
}

function Wait-ForPort {
    param([int]$Port, [int]$TimeoutSeconds = 20)
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        if (Test-PortOpen -Port $Port) { return $true }
        Start-Sleep -Milliseconds 300
    }
    throw "Timed out waiting for port $Port."
}

$startedProcesses = @()

try {
    Write-Host "=== 1. Ensuring Primary Cloud (:5213) & Partner AI Cloud (:5214) are running ===" -ForegroundColor Cyan
    if (-not (Test-PortOpen -Port 5213)) {
        Write-Host "Starting Primary Cloud..."
        $pubProc = Start-Process -FilePath "dotnet" -ArgumentList "run --project `"$PSScriptRoot\webhook.csproj`" --no-build --urls $PrimaryUrl" -PassThru -WindowStyle Hidden
        $startedProcesses += $pubProc
        Wait-ForPort -Port 5213 | Out-Null
    }
    if (-not (Test-PortOpen -Port 5214)) {
        Write-Host "Starting Partner AI Cloud..."
        $recProc = Start-Process -FilePath "dotnet" -ArgumentList "run --project `"$PSScriptRoot\WebhookReceiver\WebhookReceiver.csproj`" --no-build --urls $PartnerUrl" -PassThru -WindowStyle Hidden
        $startedProcesses += $recProc
        Wait-ForPort -Port 5214 | Out-Null
    }
    Write-Host "[OK] Primary Cloud ($PrimaryUrl) & Partner AI Cloud ($PartnerUrl) are listening." -ForegroundColor Green

    Write-Host "`n=== 2. Ensuring wearable_update subscription to Partner Cloud ===" -ForegroundColor Cyan
    $state = Invoke-RestMethod -Uri "$PrimaryUrl/api/dashboard/state" -Method Get
    $partnerWebhook = "$PartnerUrl/api/receive-webhook"
    $exists = $state.subscriptions | Where-Object { $_.eventType -eq "wearable_update" -and $_.targetUrl -eq $partnerWebhook }
    if (-not $exists) {
        $subBody = @{
            eventType = "wearable_update"
            targetUrl = $partnerWebhook
            secretKey = $SecretKey
            isActive  = $true
        } | ConvertTo-Json
        $sub = Invoke-RestMethod -Uri "$PrimaryUrl/api/subscriptions" -Method Post -Body $subBody -ContentType "application/json"
        Write-Host "[OK] Subscribed $partnerWebhook (Id: $($sub.id))" -ForegroundColor Green
    } else {
        Write-Host "[OK] Subscription already active for $partnerWebhook" -ForegroundColor Green
    }

    Write-Host "`n=== 3. Simulating Phone Wearable Upload (UserId=$UserId, Scenario=$Scenario) ===" -ForegroundColor Cyan
    $uploadBody = @{ userId = $UserId; scenario = $Scenario } | ConvertTo-Json
    $uploadResp = Invoke-RestMethod -Uri "$PrimaryUrl/api/devices/telemetry-upload" -Method Post -Body $uploadBody -ContentType "application/json"
    Write-Host "[OK] $($uploadResp.message)" -ForegroundColor Green
    Write-Host "     BatchId: $($uploadResp.batchId) | Readings: $($uploadResp.readingCount) | IdempotencyKey: $($uploadResp.idempotencyKey)"
    Write-Host "     Phone has dropped out of the chain!" -ForegroundColor DarkGray

    Write-Host "`n=== 4. Waiting for Lightweight Webhook -> Partner Backend Fetch -> AI Analysis ===" -ForegroundColor Cyan
    $insight = $null
    for ($i = 0; $i -lt 15; $i++) {
        Start-Sleep -Seconds 1
        $insights = Invoke-RestMethod -Uri "$PartnerUrl/api/partner/insights" -Method Get
        $insight = $insights | Where-Object { $_.batchId -eq $uploadResp.batchId } | Select-Object -First 1
        if ($insight) { break }
    }

    if (-not $insight) {
        throw "Timed out waiting for Partner AI Cloud to analyze batch $($uploadResp.batchId)."
    }

    Write-Host "[PASS] Partner Cloud verified HMAC, pulled batch $($insight.batchId), and ran AI Coach:" -ForegroundColor Green
    Write-Host "       UserId   : $($insight.userId)"
    Write-Host "       Avg/Range: $($insight.avgValue) bpm (Min $($insight.minValue), Max $($insight.maxValue))"
    Write-Host "       Trend    : $($insight.trend) (Peak=$($insight.peakDetected), Low=$($insight.lowDetected))"
    Write-Host "       AI Coach : $($insight.coachingTip)" -ForegroundColor Yellow
    Write-Host "`nLive Dashboard: $PrimaryUrl/" -ForegroundColor Cyan
} finally {
    if (-not $KeepRunning) {
        foreach ($p in $startedProcesses) {
            if ($p -and -not $p.HasExited) {
                Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue
            }
        }
    }
}
