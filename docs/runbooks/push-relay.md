# Runbook: the vendor push relay (slices S1.77a and S1.77b; FR-KRN-NTF-08, FR-KRN-NTF-09, FR-HRM-NTF-06; R-716, R-717, R-770, R-771, R-1090 to R-1099)

Phones are woken by Firebase Cloud Messaging (FCM). The vendor's Firebase key stays with the vendor, so a customer who runs the product **on their own servers** cannot send push
directly. The vendor runs one small service, **the relay**; the customer's server proves who it is with its **signed licence** and its **own signing key**, and asks the relay to
deliver a message. SaaS hosts send directly and never use the relay. This page is for the vendor's operations people (parts 1 to 3), for the customer's administrator (parts 4 to 7)
and for support (part 8).

What can cross: the phone's push token, a **title key** (`notifications.push.<event>`), an in-app **link** (a lower-case path, at most one `?name=<hex id>`), the **language** and a notification
id. Never a name, an amount or any personal data (R-717). The relay refuses anything else, keeps no token or title, and writes one delivery record (id, licence, time, outcome).

## 1. Where the relay runs, who is on call, what it costs (R-771)
- **Hosting:** with the SaaS hosts' operations setup and region, as **its own deployment** of the API host with `PushRelay:Enabled=true`, its own control-plane login
  `ConnectionStrings:ControlPlaneRelay` (database role `cp_relay`, rebuilt exactly by `migrate`: it can never block, unblock, revoke or raise limits) and its own secret-store entry.
  It answers only on the console host names (`Platform:HostNames`); a customer's host answers its paths as if they did not exist.
- **On call:** the SaaS platform's on-call. **The primary and the deputy are named here before the first on-premises go-live (go-live item, R-771); until then this slice is not live for any
  on-premises customer.**  Primary: ____________  Deputy: ____________  (to be filled in by the product owner; do not guess).
- **Licensing:** included with the `mobile.apps` add-on, capped by the per-licence limits, no separate price. It stops with the licence (end date, add-on removed, block).

## 2. The relay's settings (host settings, none has a default but the purge interval)
| Setting | Meaning |
| --- | --- |
| `PushRelay:Enabled` | `true` on the relay deployment only. Off: the endpoints answer 503 `errors.push_relay.not_configured`. |
| `ConnectionStrings:ControlPlaneRelay` | The relay's own login (member of `cp_relay` only). |
| `PushRelay:RatePerMinute`, `PushRelay:RatePerDay` | Limits per licence (a licence can be raised on the console). Unset: every send is refused 503 `limits_not_set`. |
| `PushRelay:NonceWindowSeconds` | Accepted clock difference, 1 to 900 seconds (300 is sensible). Unset: everything is refused. |
| `PushRelay:DeliveryRetentionDays` | How long delivery records and day counts are kept. Unset: kept. |
| `PushRelay:PurgeMinutes` | How often the purge runs (default 10). |
| `Push:Provider=fcm` and `Push:Fcm:*` | The relay's own FCM adapter: `ProjectId`, `CredentialRef`, `TokenEndpoint`, `ApiBaseAddress`, `Scope` (values in `mobile-api.md` section 7). |

## 3. Vendor operations
- **The Firebase key** is put into the relay deployment's secret store **through the secure credential process only** (R-772): never in a setting, a file in the repository or a chat.
- **Rotating the FCM key (overlap, slice ruling 6):** (1) create the new service-account key in Google; (2) put it into the secret store under the same reference; (3) wait 5 minutes (the adapter
  reads the key again every 5 minutes; both keys are valid in Google meanwhile); (4) send a test push; (5) delete the old key in Google. No restart is needed.
- **Registering an installation (a window).** A key registers with the licence alone **only through a registration window** opened on the console (`/push-relay`, licence page, "Open a
  registration window": 1 to 72 hours, a reason, audited; it admits one key and closes). Open it **only after** the customer's administrator reads out the **key fingerprint** (16 hex
  characters, from `push relay register`) over a channel you already trust (their account manager's phone, not an e-mail reply to a stranger), and check it against what the relay will show
  on the licence page after the key registers. A second key later needs no window: the current key endorses it (a rotation).
- **A stolen or lost server:** revoke its key on the console (licence page, "Revoke key"). The licence is then closed: the thief's copy of the licence file cannot register a new key
  (review S1.77 H1). The customer registers a replacement only through a new window (part 5). To stop all use at once, **block** the licence; unblocking needs a second platform admin.
- **Reading the console:** licences using the relay, today's sent and refused counts, last refusal code, keys with their state, 14 days of counts. Repeated `push_relay.registration_refused`
  entries in the platform audit on one licence are the sign that a copy of the licence file is being tried.
- **Limits:** when a customer's licence needs more, raise its limits on the console with a reason (audited).

## 4. The customer side: settings (an on-premises installation)
Set on both the API host and the worker host (environment variables, or configuration), **neither has a default**:

| Setting | Meaning |
| --- | --- |
| `Push__Provider` | `relay` (instead of `fcm`). Any other word stops the host at start. |
| `Push__Relay__BaseAddress` | The relay's `https` address, host only, no path and no query (the vendor tells the administrator the exact address). A path prefix is refused: the signature covers the path the relay sees. |
| `Push__Relay__KeyRef` | The secret-store reference where this installation's signing key is kept, e.g. `push/relay/installation`. Two more entries are kept beside it: `<ref>.next` (a key being rotated in) and `<ref>.status` (the relay state the health screen shows). None of them is ever a setting, a file in the repository or a log line. |

The installation's signing key is made on the server (P-256) and **never leaves it**; the relay holds only the public key. The same variables must be set where the commands below are run.
Tokens already registered keep working when an installation switches between the relay and direct FCM (the adapter's provider code stays `fcm`, because the tokens are FCM tokens).

## 5. Registering the installation (first time, after a revoke, and rotation)
Commands run on the customer's server with the migrator (`dotnet Erp.Host.Migrator.dll ...` or the packaged command), the same way as `licence refresh`:

1. `push relay register --tenant <customer code>` — makes the installation's key (kept *pending* until the relay accepts it), shows the **fingerprint**, and tries to register with the licence in force.
   On a first registration the relay answers `registration_closed` (state `registration_closed`): this is normal.
2. The administrator reads the **fingerprint** to the vendor (part 3). The vendor opens a window for the licence.
3. `push relay register --tenant <customer code>` again — the **same key** now registers; the output says `ok`. (Run it within the window.)
4. `push relay status` — state, key id, fingerprint, the licence version shown to the relay. Exit code 3 unless the state is `ok`.
5. **Rotation of a working key:** `push relay register --tenant <code> --new-key yes` — a new key is made and **the current key endorses it**: no window needed. The old key works for one more hour, then retires. The server uses the new key within 5 minutes.
6. **After the vendor revoked the key** (state `key_revoked`): the server **never registers by itself** (this is a rule, review S1.77 H1). First run `push relay register --tenant <code> --new-key yes` again if an earlier run of it ended without an answer (the relay may already hold the new key and need no window; the same next key is reused). Ask the vendor for a window only when the answer is `registration_closed`; then run the command again.
7. **Where the key lives:** in the secret store named by `Push__Relay__KeyRef`. On an installation with several servers every server that sends push (the worker hosts) and the one that shows the health screen must read the same secret-store entry (a shared secret store or the same entry copied), because the key is made on one server only; running the command on a second server would make a second key.

From then on every **licence refresh** (hourly in the worker, or `licence refresh`) shows the relay the licence in force with the registered key. The relay stops sending for a licence it has not seen for 7 days
(state `licence_stale`) or that has a newer version issued; the hourly refresh keeps it fresh. It never registers a key and never replaces one.

## 6. What the health screen and `push relay status` say (state words)
| State | Meaning | Who acts |
| --- | --- | --- |
| `ok` | The relay accepts this server. | — |
| `unreachable` | The relay did not answer (network, address, time-out, server error). The breaker pauses calls (1 minute, doubling to 30) and tries again by itself. | Check the network and `Push__Relay__BaseAddress`. Heals by itself. |
| `not_registered` | No key the relay accepted yet. | Part 5. |
| `registration_closed` | The relay takes this key only through a window. | Ask the vendor (part 5, step 2). |
| `key_revoked` | The vendor revoked the key. Nothing is sent. | Part 5, step 6. |
| `licence_refused` | The relay refuses the licence: no `mobile.apps`, ended, blocked, or an unusable signing key. | The vendor / the customer's account manager. |
| `licence_stale` | The relay wants a newer licence check. | Run `licence refresh` or wait for the hourly one. |
| `signature_refused` | The signature, time or key id is refused. | Check the server's clock first. |
| `rate_limited` | The licence reached its minute or day limit at the relay for now. | Heals by itself; the vendor can raise the limit. |
| `provider_unavailable` | The relay is up but its Firebase side (or its limits) is not ready. | The vendor's on-call. |

On an on-premises installation the health item is on the job centre's **System health** tab ("Push relay") and shows only the state, since when, last checked and the key fingerprint. It is updated when a push is sent and at each licence refresh.

## 7. What an outage means (and what to tell an on-premises customer)
- **Nothing is lost and nothing blocks.** A business action never waits for push. Push messages are queued rows; the worker hands them to the relay. While the relay is not reachable the breaker pauses
  calls. A run of the sender ends as soon as the relay takes no more, so only the few messages it tried follow the retry rules (tried again after 1, 2, 4 and 8 minutes, then given up as `dead`: about 15 minutes in
  all). **The others wait without losing a try and go out when the relay is back, for at most one day** (then `dead`, `expired`); a rate limit works the same way (S1.76c, R-1813). The person
  sees everything in the app when they open it (the app refreshes on opening, and in-app notifications and e-mail are separate channels and keep working).
- **Say to the customer:** "Phone alerts come through a service we run. If it is down for a while, alerts arrive late, and a few, or all older than a day, are skipped; nothing is lost in the system — the phone shows
  it when the app is opened. The server's System health page shows 'Push relay unreachable' until it is back."
- A revoked key, a licence the relay refuses or a missing registration stop push **until a person acts** (the table in part 6); everything else about the server keeps working.

## 8. Switching an installation between the relay and direct FCM
- **Relay → direct FCM** (the customer is moved to SaaS, or holds a Firebase key of their own by agreement): set `Push__Provider=fcm` and the `Push__Fcm__*` settings (`mobile-api.md` section 7) on both hosts, restart both. The key entry stays in the secret store; ask the vendor to revoke it on the console.
- **Direct FCM → relay:** part 4, then part 5. Registered phones need not re-register (same tokens).
- Never set both: the host takes one `Push__Provider`.

## 9. What is checked (for the person approving a release)
Signed requests with the key in the secret store only; exactly the five fields leave, a refused field is replaced by a fallback before sending; replay, tampering and a stale clock are refused by the relay and named in the state;
a revoked key stops sending and nothing re-registers (test `RelayClientTests`); the relay down opens the breaker and the state says `unreachable`; a licence is shown at every refresh; no token, title, link or key is in any log, status entry or answer.
