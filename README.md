# dotnet-webhook-relay

[![CI](https://github.com/AhmedElbashier/dotnet-webhook-relay/actions/workflows/ci.yml/badge.svg)](https://github.com/AhmedElbashier/dotnet-webhook-relay/actions/workflows/ci.yml)
![.NET 8](https://img.shields.io/badge/.NET-8.0-512BD4)
![License: MIT](https://img.shields.io/badge/license-MIT-green)

An **ASP.NET Core 8** service that sits between webhook providers and your internal services.
It receives **WhatsApp Cloud API** and **HubSpot** webhooks, verifies each provider's real signature
scheme, de-duplicates retries, stores every event in a durable outbox, and delivers it to one or more
internal targets with **retries, exponential backoff, dead-lettering and replay**.

Why a relay? Providers retry aggressively, expect a fast `200`, and stop sending (or disable your
subscription) if your endpoint keeps failing. Your CRM sync or inbox service may be slow or down. The
relay answers the provider immediately and takes over the job of getting the event delivered.

| Concern | How it is handled |
|---|---|
| WhatsApp authenticity | `X-Hub-Signature-256` = HMAC-SHA256 of the **raw body** with the Meta app secret, constant-time compare. `GET` `hub.challenge` handshake for callback registration |
| HubSpot authenticity | `X-HubSpot-Signature-v3` = base64 HMAC-SHA256 of `method + URI + body + timestamp`; requests older than 5 min are rejected (replay protection). The URI is normalized the way HubSpot signs it (`%3A`, `%2F`, `%40`, … decoded). `PublicBaseUrl` setting for running behind a proxy |
| Provider retries | Events are unique per `(provider, event key)`: WhatsApp `wamid` (plus status for sent/delivered/read), HubSpot `eventId`. A re-sent webhook returns `200` with `duplicates: n` and creates no new deliveries |
| Batching | One WhatsApp or HubSpot POST can carry many events; each becomes its own event and delivery |
| Durability | SQLite outbox (WAL). Events and their deliveries are written in one transaction before the `200` |
| Delivery | Background dispatcher with lease-based claiming (a crash mid-send = re-delivery after the lease, i.e. at-least-once) |
| Retries | 408/425/429/5xx/network errors retried with exponential backoff + jitter, `Retry-After` honoured, capped; other 4xx dead-lettered immediately |
| Dead letters | `GET /api/deliveries?status=DeadLettered`, `POST /api/deliveries/{id}/replay`; `/health/ready` reports **Degraded** while any exist |
| Target trust | Optional per-target `X-Relay-Signature` (HMAC of `timestamp.body`) so targets can verify the relay |
| Routing | Per target: provider filter and event-type prefix filter (e.g. only `message.received`) |
| Ops | OpenAPI/Swagger UI, `/health/live`, `/health/ready`, ProblemDetails errors, multi-stage Dockerfile, non-root container |

## Architecture

```mermaid
flowchart LR
    WA[WhatsApp Cloud API] -- "POST /webhooks/whatsapp<br/>X-Hub-Signature-256" --> V
    HS[HubSpot] -- "POST /webhooks/hubspot<br/>X-HubSpot-Signature-v3" --> V

    subgraph Relay [dotnet-webhook-relay]
        V[Verify signature] --> P[Parse + split batch]
        P --> D{Seen<br/>provider + key?}
        D -- yes --> R200[200 duplicates++]
        D -- no --> O[(SQLite outbox<br/>events + deliveries)]
        O --> W[Dispatcher<br/>lease, send, classify]
        W -- "5xx / 429 / timeout" --> B[Backoff + jitter<br/>Retry-After] --> O
        W -- "4xx or max attempts" --> DL[Dead letter]
        A[Admin API<br/>list / replay] --> O
    end

    W -- "POST + X-Relay-Signature" --> T1[CRM sync service]
    W --> T2[Inbox / ticketing service]
```

```mermaid
sequenceDiagram
    participant P as Provider
    participant R as Relay
    participant DB as SQLite outbox
    participant T as Target
    P->>R: POST webhook (signed)
    R->>R: verify HMAC (+ timestamp for HubSpot)
    R->>DB: INSERT events ON CONFLICT DO NOTHING + deliveries (1 tx)
    R-->>P: 200 {accepted, duplicates, deliveries}
    loop until success, permanent failure or MaxAttempts
        R->>DB: claim due deliveries (lease)
        R->>T: POST payload + X-Relay-* headers
        alt 2xx
            R->>DB: Succeeded
        else 408 / 429 / 5xx / network
            R->>DB: Pending, next_attempt_at = now + backoff
        else other 4xx or last attempt
            R->>DB: DeadLettered
        end
    end
```

## Quickstart

Requirements: .NET 8 SDK (or Docker).

```bash
dotnet run --project src/WebhookRelay      # Development profile, http://localhost:8080/swagger
```

The Development profile ships with **placeholder** secrets and two built-in fake targets under `/dev/target/*`
(`crm-sync` always succeeds and is signed; `inbox` fails twice and then succeeds, to show retries).
In another terminal:

```bash
./scripts/send-whatsapp.sh       # signs a sample message with the dev app secret
./scripts/send-hubspot.sh        # signs a sample contact.creation batch (v3 signature)
curl -s -H 'X-Api-Key: dev-admin-key' localhost:8080/api/deliveries | jq
```

Captured output of exactly this run is in [`docs/smoke-run.txt`](docs/smoke-run.txt): the `inbox`
delivery succeeds on attempt 3 after two `503`s, the bad signature gets a `401`.

### Docker

```bash
docker build -t webhook-relay .
docker run -p 8080:8080 -v relay-data:/data \
  -e Providers__WhatsApp__AppSecret=... -e Providers__WhatsApp__VerifyToken=... \
  -e Providers__HubSpot__ClientSecret=... -e Providers__HubSpot__PublicBaseUrl=https://relay.example.com \
  -e Relay__AdminApiKey=... \
  -e Relay__Targets__0__Name=crm -e Relay__Targets__0__Url=https://crm.internal/hooks \
  -e Relay__Targets__0__SigningSecret=... \
  webhook-relay
```

## Configuration

| Key | Default | |
|---|---|---|
| `Providers:WhatsApp:AppSecret` | – | Meta app secret. Empty = endpoint returns `503` (fails closed) |
| `Providers:WhatsApp:VerifyToken` | – | Token you type into the Meta dashboard when registering the callback |
| `Providers:HubSpot:ClientSecret` | – | HubSpot app client secret |
| `Providers:HubSpot:PublicBaseUrl` | request URL | External URL HubSpot calls; needed behind a reverse proxy because the signature covers the URI |
| `Relay:Targets[n]` | – | `Name`, `Url`, optional `Providers[]`, `EventTypes[]` (prefixes), `SigningSecret` |
| `Relay:MaxAttempts` | `6` | Attempts before dead-lettering |
| `Relay:BaseDelaySeconds` / `MaxDelaySeconds` | `5` / `900` | Backoff base and cap |
| `Relay:AdminApiKey` | – | Required as `X-Api-Key` for `/api/deliveries`. Empty = admin API always `401` |
| `Relay:ConnectionString` | `Data Source=relay.db` | SQLite file (`/data/relay.db` in the container) |

What targets receive: the normalized event JSON as the body plus `X-Relay-Delivery-Id`, `X-Relay-Event-Id`,
`X-Relay-Provider`, `X-Relay-Event-Type`, `X-Relay-Attempt`, and, when a signing secret is set,
`X-Relay-Timestamp` + `X-Relay-Signature: sha256=hex(HMAC(secret, "{timestamp}.{body}"))`.
Delivery is **at-least-once**, so targets should de-duplicate on `X-Relay-Event-Id`.

## Tests

```bash
dotnet test
```

51 xUnit tests (run on every push by CI): signature verification for both providers (valid, tampered body,
wrong secret, malformed headers, stale HubSpot timestamp, URI binding, HubSpot URI normalization), payload parsing (batched messages,
status transitions, unknown payloads), retry classification and backoff bounds, and end-to-end tests through
`WebApplicationFactory` with a fake clock (`FakeTimeProvider`) and fake target handler: dedupe, routing,
retry-then-succeed, `Retry-After`, dead-letter + replay, lease recovery, admin auth, health and OpenAPI.

CI also builds the Docker image, starts it, and sends signed WhatsApp and HubSpot webhooks to the container.

## Project layout

```
src/WebhookRelay/
  Program.cs                   DI, options validation, health checks, Swagger
  Providers/                   signature verification + WhatsApp/HubSpot parsers
  Storage/                     IDeliveryStore + SQLite outbox (dedupe, leasing, replay)
  Delivery/                    dispatcher, retry policy, routing, background loop
  Endpoints/                   webhooks, admin API, dev-only fake targets
tests/WebhookRelay.Tests/      xUnit
scripts/                       send signed sample webhooks with openssl
```

## Limits and next steps

- SQLite and one dispatcher per instance. For several replicas, swap `IDeliveryStore` for PostgreSQL
  (`SELECT … FOR UPDATE SKIP LOCKED`) — the interface is the seam for that.
- Payload retention is unbounded; add a cleanup job for succeeded deliveries older than N days.
- Other providers (Stripe, Twilio, Slack) are a new verifier + parser each.

## License

MIT © Ahmed Elbashier
