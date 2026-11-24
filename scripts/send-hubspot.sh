#!/usr/bin/env bash
# Sends a signed (v3) sample HubSpot webhook batch to the relay.
# Usage: CLIENT_SECRET=dev-hubspot-client-secret ./scripts/send-hubspot.sh [base-url]
set -euo pipefail
BASE=${1:-http://localhost:8080}
SECRET=${CLIENT_SECRET:-dev-hubspot-client-secret}
URI="$BASE/webhooks/hubspot"
TS=$(( $(date +%s) * 1000 ))
EID=$(date +%s)
BODY="[{\"eventId\":$EID,\"subscriptionId\":1,\"portalId\":1,\"occurredAt\":$TS,\"subscriptionType\":\"contact.creation\",\"objectId\":101}]"
SIG=$(printf '%s' "POST$URI$BODY$TS" | openssl dgst -sha256 -hmac "$SECRET" -binary | base64)
curl -sS -X POST "$URI" -H 'Content-Type: application/json' \
  -H "X-HubSpot-Request-Timestamp: $TS" -H "X-HubSpot-Signature-v3: $SIG" -d "$BODY"; echo
