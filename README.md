# Webhook Publishing & Verification Platform

A .NET 10 transactional webhook publishing platform and HMAC-SHA256 receiver, built around a 4-stage asynchronous pipeline for high throughput, durability, idempotency, and resilient delivery.

## Architecture & Flow Visualizer

Open the interactive diagrams generated with Archify to inspect the full architecture and end-to-end flow:

- **[Webhook Platform & Cloud Push Architecture](.archify/architecture-webhook-platform-20261202-203330/webhook-architecture.html)**
- **[Webhook Publisher & HMAC-SHA256 Receiver Sequence](.archify/sequence-webhook-flow-20261202-171930/webhook-flow.html)**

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
| `Program.cs` | Primary Cloud host (`:5213`): bounded `Channel<WebhookQueueItem>`, SQLite startup migrations, CORS, static dashboard hosting, and `/api/subscriptions`, `/api/orders/checkout`, `/api/receive-webhook`, `/api/devices/telemetry-upload`, `/api/partner/telemetry-batches/{batchId}`, `/api/dashboard/state`. |
| `WebhookPublisher.cs` | Stage 1 producer: serializes the event payload with an `IdempotencyKey` and writes to `ChannelWriter<WebhookQueueItem>`. |
| `WebhookChannelIngestor.cs` | Stage 2 background service: drains `ChannelReader<WebhookQueueItem>` and writes deduplicated `WebhookOutbox` rows to SQLite. |
| `WebhookEngine.cs` | EF Core entities (`WebhookSubscription`, `WebhookOutbox` with `NextAttemptAt`, `WearableBatch`) and `WebhookDbContext` with unique `(IdempotencyKey, TargetUrl)` index. |
| `WebhookProcessingWorker.cs` | Stage 3 background service: polls `Pending` outbox rows (respecting `NextAttemptAt`), signs payloads with HMAC-SHA256, and dispatches with per-host Polly exponential backoff + jitter, circuit breaker, and `429` delayed delivery. |
| `WebhookReceiver/` | Stage 4 Partner AI Cloud listener (`:5214`): verifies `X-Webhook-Signature` using `CryptographicOperations.FixedTimeEquals`, pulls full wearable telemetry batches backend-to-backend on `wearable_update`, runs AI trend analysis, and exposes `GET /api/partner/insights`. |
| `wwwroot/index.html` | Live Cloud Push Dashboard (`http://localhost:5213/` or `file:///c:/webhook/wwwroot/index.html`) with interactive phone upload simulator, 4-stage pipeline counters, outbox table, and Partner AI Coach insights. |
| `verify-webhook-flow.ps1` | End-to-end PowerShell verification script that tests `order.created` delivery and HMAC-SHA256 verification against `WebhookReceiver` and `webhook.site`. |
| `simulate-cloud-push.ps1` | End-to-end Cloud Push simulation script (`-KeepRunning` / `--KeepRunning` supported) that simulates a phone wearable telemetry upload, lightweight webhook delivery, backend-to-backend batch fetch, and AI trend analysis. |
| `.archify/architecture-webhook-platform-20261202-203330/` | Archify architecture diagram (`candidate.json`), standalone HTML (`webhook-architecture.html`), and validation receipts. |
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

### Run End-to-End Verification & Cloud Push Simulation

Verify `order.created` delivery and HMAC-SHA256 signatures:

```powershell
powershell -ExecutionPolicy Bypass -File .\verify-webhook-flow.ps1
```

Simulate the **Cloud Push Pattern** (Phone upload → Lightweight `wearable_update` webhook → Partner backend-to-backend batch fetch → Wearable AI Coach):

```powershell
powershell -ExecutionPolicy Bypass -File .\simulate-cloud-push.ps1 -KeepRunning
```

Then open the **Live Dashboard** at `http://localhost:5213/` (or `wwwroot/index.html` directly).

## API Endpoints

### Primary Cloud (`:5213`)
- `POST /api/subscriptions` — Register a webhook subscriber (`eventType`, `targetUrl`, `secretKey`, `isActive`).
- `POST /api/orders/checkout` — Simulated order checkout that queues an `order.created` event into the Channel (supports optional `X-Idempotency-Key` header).
- `POST /api/devices/telemetry-upload` — Simulates a phone uploading a 12-reading wearable telemetry batch (`userId`, `scenario`: `steady` | `peak` | `rest`), stores it in SQLite, and fires a lightweight `wearable_update` webhook so the phone can sleep immediately (`202 Accepted`).
- `GET /api/partner/telemetry-batches/{batchId}` — Backend-to-backend endpoint used by the Partner Cloud to pull the full wearable batch.
- `GET /api/dashboard/state` — Returns live outbox rows, batches, subscriptions, and summary counts for the dashboard.
- `POST /api/receive-webhook` — Local receiver test endpoint validating `X-Webhook-Signature` against the raw request body.

### Partner AI Cloud (`:5214`)
- `POST /api/receive-webhook` — Verifies `X-Webhook-Signature` in constant time, returns `200 OK` immediately, and triggers background batch fetch + AI wearable trend analysis for `wearable_update` events.
- `GET /api/partner/insights` — Returns recent Wearable AI Coach trend analyses.

## Configuration

Both `appsettings.json` and `WebhookReceiver/appsettings.json` read the receiver verification secret from:

```json
"Webhook": {
  "SecretKey": "my_super_secret_key"
}
```

> **Production Note:** Override `Webhook:SecretKey` via environment variables (`Webhook__SecretKey`), user secrets, or a secret manager before deploying.
