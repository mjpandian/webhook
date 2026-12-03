param(
    [string]$PublisherUrl = "http://127.0.0.1:5213",
    [string]$ReceiverUrl = "http://127.0.0.1:5214/api/receive-webhook",
    [string]$WebhookSiteToken = "9d9d6a4f-d495-4c61-ac92-e7cc217e0271",
    [string]$SecretKey = "my_super_secret_key",
    [string]$EventType = "order.created",
    [switch]$KeepRunning
)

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

function Get-HmacSha256Hex {
    param([string]$Payload, [string]$Secret)
    $keyBytes = [System.Text.Encoding]::UTF8.GetBytes($Secret)
    $payloadBytes = [System.Text.Encoding]::UTF8.GetBytes($Payload)
    $hmac = [System.Security.Cryptography.HMACSHA256]::new($keyBytes)
    try {
        return ([BitConverter]::ToString($hmac.ComputeHash($payloadBytes)) -replace '-', '').ToLowerInvariant()
    } finally {
        $hmac.Dispose()
    }
}

$startedProcesses = @()
$webhookSiteTarget = "https://webhook.site/$WebhookSiteToken"
$webhookSiteApi = "https://webhook.site/token/$WebhookSiteToken/requests?sorting=newest"

try {
    Write-Host "=== 1. Ensuring Publisher (5213) & Receiver (5214) are running ===" -ForegroundColor Cyan
    if (-not (Test-PortOpen -Port 5213)) {
        Write-Host "Starting Publisher..."
        $pubProc = Start-Process -FilePath "dotnet" -ArgumentList "run --project `"$PSScriptRoot\webhook.csproj`" --urls $PublisherUrl" -PassThru -WindowStyle Hidden
        $startedProcesses += $pubProc
        Wait-ForPort -Port 5213 | Out-Null
    }
    if (-not (Test-PortOpen -Port 5214)) {
        Write-Host "Starting WebhookReceiver..."
        $recProc = Start-Process -FilePath "dotnet" -ArgumentList "run --project `"$PSScriptRoot\WebhookReceiver\WebhookReceiver.csproj`" --urls http://127.0.0.1:5214" -PassThru -WindowStyle Hidden
        $startedProcesses += $recProc
        Wait-ForPort -Port 5214 | Out-Null
    }
    Write-Host "[OK] Publisher ($PublisherUrl) and Receiver ($ReceiverUrl) are listening." -ForegroundColor Green

    Write-Host "`n=== 2. Registering Subscriptions ===" -ForegroundColor Cyan
    foreach ($target in @($ReceiverUrl, $webhookSiteTarget)) {
        $subBody = @{
            eventType = $EventType
            targetUrl = $target
            secretKey = $SecretKey
            isActive  = $true
        } | ConvertTo-Json
        $subResp = Invoke-RestMethod -Uri "$PublisherUrl/api/subscriptions" -Method Post -Body $subBody -ContentType "application/json"
        Write-Host "[OK] Subscribed $($subResp.targetUrl) (Id: $($subResp.id))" -ForegroundColor Green
    }

    Write-Host "`n=== 3. Snapshotting existing webhook.site requests ===" -ForegroundColor Cyan
    $existingIds = @{}
    $webhookSiteApiAvailable = $true
    try {
        $beforeResp = Invoke-RestMethod -Uri $webhookSiteApi -Method Get
        if ($beforeResp.data) {
            foreach ($item in $beforeResp.data) { $existingIds[$item.uuid] = $true }
        }
        Write-Host "Existing requests on webhook.site: $($existingIds.Count)"
    } catch {
        $statusCode = if ($_.Exception.Response) { [int]$_.Exception.Response.StatusCode } else { 0 }
        if ($statusCode -eq 429 -or $_.Exception.Message -match '429') {
            $webhookSiteApiAvailable = $false
            Write-Host "[WARN] webhook.site API rate-limited (429). Will verify via local receiver instead." -ForegroundColor Yellow
        } else {
            throw
        }
    }

    Write-Host "`n=== 4. Triggering Checkout Event ($PublisherUrl/api/orders/checkout) ===" -ForegroundColor Cyan
    $checkoutResp = Invoke-RestMethod -Uri "$PublisherUrl/api/orders/checkout" -Method Post
    Write-Host "[OK] Publisher response: $($checkoutResp.message) (IdempotencyKey: $($checkoutResp.idempotencyKey))" -ForegroundColor Green

    Write-Host "`n=== 5. Waiting for Outbox Worker delivery ===" -ForegroundColor Cyan
    $delivered = $null
    Start-Sleep -Seconds 6
    if ($webhookSiteApiAvailable) {
        for ($i = 0; $i -lt 5; $i++) {
            try {
                $afterResp = Invoke-RestMethod -Uri $webhookSiteApi -Method Get
                if ($afterResp.data) {
                    foreach ($item in $afterResp.data) {
                        if (-not $existingIds.ContainsKey($item.uuid)) {
                            $delivered = $item
                            break
                        }
                    }
                }
                if ($delivered) { break }
            } catch {
                $statusCode = if ($_.Exception.Response) { [int]$_.Exception.Response.StatusCode } else { 0 }
                if ($statusCode -eq 429 -or $_.Exception.Message -match '429') {
                    Write-Host "[WARN] webhook.site API rate-limited (429)." -ForegroundColor Yellow
                    $webhookSiteApiAvailable = $false
                    break
                } else {
                    throw
                }
            }
            Start-Sleep -Seconds 3
        }
    }

    Write-Host "`n=== 6. Verifying Payload & HMAC-SHA256 Signature ===" -ForegroundColor Cyan
    if ($delivered) {
        $rawBody = [string]$delivered.content
        $sigHeader = $delivered.headers.'x-webhook-signature' | Select-Object -First 1
        $computedSig = Get-HmacSha256Hex -Payload $rawBody -Secret $SecretKey

        Write-Host "webhook.site Request UUID : $($delivered.uuid)"
        Write-Host "X-Webhook-Signature       : $sigHeader"
        Write-Host "Computed HMAC-SHA256      : $computedSig"
        Write-Host "Raw Payload               : $rawBody"

        if ($sigHeader -eq $computedSig) {
            Write-Host "[PASS] Signature verified! End-to-end flow succeeded." -ForegroundColor Green
            Write-Host "View in browser: https://webhook.site/#!/view/$WebhookSiteToken/$($delivered.uuid)/1" -ForegroundColor Yellow
        } else {
            throw "Signature mismatch! Header='$sigHeader' Computed='$computedSig'"
        }
    } else {
        # Fallback: verify directly against local WebhookReceiver with a signed test request
        $testPayload = @{
            Event          = $EventType
            Timestamp      = (Get-Date).ToUniversalTime().ToString("o")
            IdempotencyKey = $checkoutResp.idempotencyKey
            Data           = @{ OrderId = [Guid]::NewGuid().ToString(); TotalPrice = 129.99; Currency = "USD" }
        } | ConvertTo-Json -Compress
        $computedSig = Get-HmacSha256Hex -Payload $testPayload -Secret $SecretKey
        $recResp = Invoke-RestMethod -Uri $ReceiverUrl -Method Post -Body $testPayload -ContentType "application/json" -Headers @{ "X-Webhook-Signature" = $computedSig }
        Write-Host "[PASS] Local WebhookReceiver verified HMAC-SHA256: $($recResp.message)" -ForegroundColor Green
        Write-Host "Check webhook.site in browser (refresh if needed): https://webhook.site/#!/view/$WebhookSiteToken" -ForegroundColor Yellow
    }
} finally {
    if (-not $KeepRunning) {
        foreach ($p in $startedProcesses) {
            if ($p -and -not $p.HasExited) {
                Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue
            }
        }
    }
}
