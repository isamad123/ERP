# Webhooks (S1.74b2, FR-KRN-INT-02)

For the person who connects another system to the customer's events.

## What a webhook is
A web address of your own system that receives a short, signed notice each time an event you chose happens. The notice names the event and carries only the fields the event declares (no names, no amounts). Only events the product marks as webhook events can be chosen: `GET /api/itg/webhooks/event-options`.

## Set up
1. `POST /api/itg/webhooks` with `name`, `url` (https, a public address) and `eventCodes`. The answer shows the signing secret **once**; keep it in your system.
2. `POST /api/itg/webhooks/{id}/test` sends a test notice (`webhook.test`, no data). Read the result in `GET /api/itg/webhooks/{id}/deliveries` and `.../deliveries/{deliveryId}/attempts`.
3. `POST .../rotate-secret` gives a new secret (shown once); the old one stops working at once, so update your system first or accept a short gap.

## What your system receives
`POST` with a JSON body `{"event","eventId","occurredAt","data"}` and the headers `X-Erp-Signature` (`v1=` and the hex HMAC-SHA-256 of `{X-Erp-Timestamp}.{body}` with your secret), `X-Erp-Timestamp` (unix seconds), `X-Erp-Event`, `X-Erp-Delivery`. Check the signature and reject a timestamp older than a few minutes. Answer with any 2xx within 10 seconds; anything else is a failure. Use `eventId` to ignore a notice you already handled (a replay repeats the same event id).

## Failures
A failed delivery is tried again after 1, 5 and 30 minutes, 2 and 6 hours; after the sixth failure it is **dead** (the dead-letter queue). `POST /api/itg/webhooks/deliveries/{deliveryId}/replay` sends a dead delivery again as a new delivery. After ten dead deliveries in a row the endpoint is switched off (`disabledReason`); `POST .../enable` switches it on and starts the count again.

## Limits and safeguards
Addresses that are not public (private, loopback, link-local) and `http` addresses are refused when you save and again when sending. A test or sandbox copy of the customer sends nothing. No salary, personal or restricted value is ever in a notice.
