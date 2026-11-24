#!/usr/bin/env bash
# Sends a signed sample WhatsApp Cloud API webhook to the relay.
# Usage: APP_SECRET=dev-whatsapp-app-secret ./scripts/send-whatsapp.sh [base-url]
set -euo pipefail
BASE=${1:-http://localhost:8080}
SECRET=${APP_SECRET:-dev-whatsapp-app-secret}
ID="wamid.demo.$(date +%s)"
BODY=$(cat <<JSON
{"object":"whatsapp_business_account","entry":[{"id":"WABA_ID","changes":[{"field":"messages","value":{"messaging_product":"whatsapp","metadata":{"display_phone_number":"15550000000","phone_number_id":"PHONE_ID"},"contacts":[{"profile":{"name":"Demo User"},"wa_id":"15551234567"}],"messages":[{"from":"15551234567","id":"$ID","timestamp":"$(date +%s)","type":"text","text":{"body":"Hi, is my order shipped?"}}]}}]}]}
JSON
)
SIG="sha256=$(printf '%s' "$BODY" | openssl dgst -sha256 -hmac "$SECRET" -hex | awk '{print $NF}')"
curl -sS -X POST "$BASE/webhooks/whatsapp" -H 'Content-Type: application/json' -H "X-Hub-Signature-256: $SIG" -d "$BODY"; echo
