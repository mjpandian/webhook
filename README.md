# Webhook Publishing & Verification Platform

A .NET 10 transactional webhook publishing platform and HMAC-SHA256 receiver, built around a 4-stage asynchronous pipeline for high throughput, durability, idempotency, and resilient delivery.

## Architecture & Flow Visualizer

Open the interactive sequence diagram generated with Archify to inspect the full end-to-end flow:

- **[Webhook Publisher & HMAC-SHA256 Receiver Flow](.archify/sequence-webhook-flow-20261202-171930/webhook-flow.html)**

### 4-Stage Pipeline

```text
Your App Logic (POST /api/orders/checkout)
  │  (Publish Event + IdempotencyKey)
  ▼
1. System Channel (Bounded System.Threading.Channels in-memory queue)
  │  (WebhookChannelIngestor BackgroundService)
  ▼
2. Outbox Database Pattern (SQLite webhooks.db + unique (IdempotencyKey, TargetUrl))
  │  (WebhookProcessingWorker)
  ▼
3. Resilient HTTP Worker (Polly v8 Exponential Backoff + Jitter + HMAC-SHA256)
  │  (X-Webhook-Signature + X-Webhook-Idempotency-Key)
  ▼
4. Recipient Server (WebhookReceiver / external webhook.site)
```

## Workspace Structure

| Path | Purpose |
| :--- | :--- |
| `Program.cs` | Publisher host, bounded `Channel<WebhookQueueItem>` setup, SQLite startup migration, and `/api/subscriptions`, `/api/orders/checkout`, `/api/receive-webhook` endpoints. |
| `WebhookPublisher.cs` | Stage 1 producer: serializes the event payload with an `IdempotencyKey` and writes to `ChannelWriter<WebhookQueueItem>`. |
| `WebhookChannelIngestor.cs` | Stage 2 background service: drains `ChannelReader<WebhookQueueItem>` and writes deduplicated `WebhookOutbox` rows to SQLite. |
| `WebhookEngine.cs` | EF Core entities (`WebhookSubscription`, `WebhookOutbox`) and `WebhookDbContext` with unique `(IdempotencyKey, TargetUrl)` index. |
| `WebhookProcessingWorker.cs` | Stage 3 background service: polls `Pending` outbox rows, signs payloads with HMAC-SHA256, and dispatches with Polly exponential backoff + jitter. |
| `WebhookReceiver/` | Stage 4 standalone ASP.NET Core listener (`http://localhost:5214`) that buffers the raw body and verifies `X-Webhook-Signature` using `CryptographicOperations.FixedTimeEquals`. |
| `verify-webhook-flow.ps1` | End-to-end PowerShell verification script that starts both apps, registers subscriptions, triggers checkout, and verifies HMAC-SHA256 delivery. |
| `.archify/sequence-webhook-flow-20261202-171930/` | Archify sequence diagram source (`candidate.json`), standalone HTML (`webhook-flow.html`), and validation receipts. |

## Getting Started

### Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/download)
- PowerShell 5.1+ (for `verify-webhook-flow.ps1`)

### Run Locally

Start the **Publisher** (`http://localhost:5213`):

```powershell
dotnet run --project webhook.csproj
```

Start the **WebhookReceiver** (`http://localhost:5214`):

```powershell
dotnet run --project WebhookReceiver\WebhookReceiver.csproj
```

### Run End-to-End Verification

```powershell
powershell -ExecutionPolicy Bypass -File .\verify-webhook-flow.ps1
```

The script ensures both services are running, subscribes `http://localhost:5214/api/receive-webhook` and your `webhook.site` endpoint to `order.created`, triggers `POST /api/orders/checkout`, and verifies that `X-Webhook-Signature` matches the locally computed HMAC-SHA256 digest of the raw JSON body.

## API Endpoints

- `POST /api/subscriptions` — Register a webhook subscriber (`eventType`, `targetUrl`, `secretKey`, `isActive`).
- `POST /api/orders/checkout` — Simulated order checkout that queues an `order.created` event into the Channel (supports optional `X-Idempotency-Key` header).
- `POST /api/receive-webhook` — Secure receiver endpoint (available on both `WebhookReceiver` `:5214` and Publisher `:5213` for local testing) that validates `X-Webhook-Signature` against the raw request body.

## Configuration

Both `appsettings.json` and `WebhookReceiver/appsettings.json` read the receiver verification secret from:

```json
"Webhook": {
  "SecretKey": "my_super_secret_key"
}
```

> **Production Note:** Override `Webhook:SecretKey` via environment variables (`Webhook__SecretKey`), user secrets, or a secret manager before deploying.
