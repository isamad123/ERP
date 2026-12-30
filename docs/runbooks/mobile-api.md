# Mobile API conventions (slice S1.61b; FR-KRN-INT-11, FR-HRM-API-01 to -10, -13, -14)

This page is the contract between the server and the mobile app (S1.65 and later). The app uses the **same API** as browsers and other approved clients
(FR-HRM-API-14): business actions are the modules' ordinary endpoints. Only the device endpoints (S1.61a) and the sync endpoints below are new.

## 1. Every request
- **Customer** from the host name only (the app is given its tenant endpoint by code or managed configuration, R-622). Never a header or body field.
- **Token**: the device-bound access token from sign-in (claim `did`). Every request is checked against the device registry (S1.61a): revoked 401
  `errors.iam.device.wipe_required` (a refresh with the phone's last refresh token and its `device.installId` gets it too when that session had ended before the removal, R-3124), blocked 403 `errors.iam.device.blocked`, below the lowest app version 426 `errors.iam.device.update_required` (with `minVersion`),
  no mobile licence 403 `errors.iam.device.not_licensed`.
- **Version**: `Api-Version: 1` (S1.53b, `docs/runbooks/api-versioning.md`). Every answer names the served versions in `Api-Supported-Versions`; from the next
  major version on, the previous one stays served for at least one release (FR-HRM-API-01, SYN-09).
  A recorded refusal of a command carries both headers too (S1.76a, R-1796). The answers of Release 1.1 are frozen and replayed (`tests/Contracts/mobile/README.md`).
- **Errors**: problem details (`application/problem+json`) whose `title` is a stable localization key (section 7); validation errors list field keys in `errors`.
- **Rate limits** (FR-HRM-API-07, MSEC-08): per phone `itg.mobile.rate_per_minute.device` (300), per person `itg.mobile.rate_per_minute.user` (600), per customer
  `itg.mobile.tenant_rate_per_minute` (30000), fixed one-minute windows counted on each API host (R-715). Over a limit: 429 `errors.api.rate_limited` with
  `Retry-After` (seconds) and `limit` (`device`, `user`, `tenant` or `busy`). The app waits and retries. **Failed sign-ins** (S1.76b, R-1801): after 60 refused answers of one
  sign-in step from one address in a minute (host setting), that address gets the same 429 with `limit` `address` until the next minute; a phone that sends the installation identifier it was registered with is still answered, for its own person (R-2321).
- **Phone writes take turns** (S1.76c, R-1812): on each API host a customer's phones run a quarter of its connection pool (`Tenancy:MaxPoolSizePerTenant`, 20: five) commands and upload
  completions at a time; the others wait up to 30 seconds without holding a connection, then get the same 429 with `limit` = `busy`. The action was not looked at: the same key is sent again.
  The end of an upload takes at most three of the five. The wait does not count as a difference of the phone's clock: `receivedAt` is the arrival.
- **Conditional reads** (FR-HRM-API-08): every 200 JSON answer to a phone's GET carries a weak `ETag`; send it back in `If-None-Match` and an unchanged answer is
  304 with no body. Files and downloads stream through without a tag (range requests work), as does a JSON answer over 4 MB (R-719). Lists keep their keyset paging (`after` and `limit`, the `next` of the answer).
- **Nothing sensitive in logs** (FR-HRM-API-13): the server never logs tokens, installation identifiers, idempotency keys, push tokens or file content; refusals
  log only the command code.

## 2. Idempotent writes (FR-HRM-API-03, API-04, OFF-03, OFF-06, OFF-08, OFF-14; Build item 7)
A module marks an endpoint as a **mobile command** (`MobileCommandMetadata`, declared in its `Access/mobile-commands.json`). The phone sends:

| Header | Meaning |
| --- | --- |
| `Idempotency-Key` | 8 to 100 visible ASCII characters, unique per action on this phone (a UUID is fine). Required to queue or retry. |
| `X-Captured-At` | When the person did it, ISO 8601 with offset (`2026-12-13T08:15:00Z`). Optional; absent means now. |
| `X-Device-Time` | The phone's clock when sending, same format. The server records the difference (`clock_skew_seconds`) and judges the capture by its own time. |
| `If-Match` | The version (`"7"`) of the record the phone read, for the entity's conflict rule (section 4). |

Rules:
- The same key with the same request answers **the first result** again, with `Idempotent-Replayed: true`; ten copies in parallel make one result.
- The same key with a different request (method, path or body) is 422 `errors.sync.idempotency_key_reused`.
- A key on an endpoint that is not a mobile command is 400 `errors.sync.idempotency_not_supported` (never silently ignored). A key from a browser or API key is
  400 `errors.sync.device_required` (R-711).
- A command answers a **receipt**: `key`, `command`, `outcome` (`accepted`, `rejected`, `in_review`, `duplicate`, `conflict`), `resultRef` (what it made or
  changed), `errorCode`, `receivedAt` (server), `capturedAt`, `deviceTime` (as sent), `clockFlagged`, `conflictRule` and `choices` for a conflict, `replayed`.
  The answer also carries `X-Received-At`. A refusal is problem details with the same status every time and the receipt in `receipt`.
- A refusal (4xx) is recorded and repeated; a server failure (5xx) is not recorded, so a retry runs again.
- Copies of one key sent at once make one result: the server holds no connection while a command runs, the copy that records second is rolled back and answered
  the first copy's receipt (`Idempotent-Replayed: true`). 409 `errors.sync.in_progress` means another copy is still being decided: retry later with the same key.
- **Module authors:** keep every effect of a command in its transaction (events through the outbox) and let `ClientActionSupersededException` from
  `IClientActions.RecordAsync` pass (never catch it, never commit after it). A command that answers success without recording gets 500 and its committed
  action may run again on the retry: always record (R-710).
- **A request turned away before the server looked at the action** has no receipt and says nothing about the action: `errors.tenant.*` and `errors.licence.*` (customer suspended, licence locked, read-only, not found; R-1970),
  426 `errors.iam.device.update_required`, 403 `errors.iam.device.blocked` and `errors.iam.device.not_licensed` (R-1977). Keep the action and the files it carries, and send it later with the same key. Any other 4xx without a
  receipt, except 401, 408, 409 and 429, is final. A plain 403 or 404 to an upload (no problem body: a firewall, or a company without a licence for the app, for whom the address does not exist) is no word about the record: try again later, never send the action without its files (R-1978).
- **`errors.tenant.*` and `errors.licence.*` never end a session** (R-1976): keep the tokens and go on as when offline, within the policy's offline limit. A password cannot be checked meanwhile, so that lock stays closed.
  **A read-only customer takes the step-up** as it takes a sign-in (since S1.76b, R-1979), so a password unlock works; a locked or suspended one refuses it. A server from before answers `errors.tenant.read_only`: the app then asks for a new sign-in, and the queue stays for the same person.
- Lost answer: `GET /api/sync/receipts?key=…&key=…` (up to 100) gives the receipts of the phone's own keys.
- Receipts are kept for the backdating window plus `itg.sync.receipt_margin_hours` (24), then purged (job `kernel.client_action_purge`, R-712). An action captured
  earlier than that is rejected even where late actions go to review (R-727).

## 3. Offline validation (FR-HRM-OFF-04, OFF-08, FR-KRN-SYN-06; Build item 8)
Each module's `Access/mobile-commands.json`:
```json
{ "module": "hrm",
  "commands": [ { "code": "hrm.attendance.punch", "kind": "capture", "offline": true, "review": true, "requiresEmployment": true, "entity": null } ],
  "entities": [ { "code": "hrm.my_tasks", "conflict": "merge_fields", "fields": ["note"] } ] }
```
- `kind`: `capture`, `request` may be offline; `approval` and `money` never (the host refuses to start with such a manifest).
- **Offline is off until the customer sets `itg.mobile.max_offline_hours`.** Until then, and for every command with `offline: false`, an action whose corrected
  capture time is more than 5 minutes old is 422 `errors.sync.online_only`.
- A corrected capture time later than the receipt (more than 60 s) is 422 `errors.sync.capture_in_future`.
- Older than `itg.mobile.backdating_hours` (72): 422 `errors.sync.outside_backdating_window`, or, when `itg.sync.backdating_action` is `review` and the command
  says `review: true`, the command runs with `ICurrentClientAction.LateForReview` and must keep the action for review and record `in_review`.
- `requiresEmployment: true`: the person must have an employment on the capture date (kernel `IWorkforceDirectory`), else 422 `errors.sync.not_employed_at_capture`.
- **Authority at capture time**: the request's permissions, data scope and field rules are those valid on the capture date (the access engine's date is set to it
  before the first check). A person who lost a permission after capturing is still judged by the permission they had.

## 4. Conflicts (FR-KRN-SYN-04, FR-HRM-OFF-07)
A command that changes a synced record calls `IClientActions.ResolveConflict(entity, currentVersion, changedFields, serverChangedFields)`; the entity's declared rule
decides: `server_wins` (default) and `manual` are conflicts; `merge_fields` applies listed fields the server did not change; `last_write_wins` applies listed
low-risk fields. A conflict is recorded with outcome `conflict` (409 `errors.sync.conflict`, `choices: ["keep_server", "resubmit"]`); the app shows the server's
version and lets the person resubmit with a new key.

## 5. Delta sync (FR-KRN-SYN-02, SYN-05, SYN-11, FR-HRM-API-09; Build item 9)
- `GET /api/sync/entities`: the entities modules offer (`entity`, `conflict`, `allowed`, `pageSize`).
- `GET /api/sync/{entity}?token=…&limit=…` (send `Accept-Encoding: gzip`): `{entity, reset, rows: [{id, changedAt, removed, data}], token, hasMore, serverTime}`.
  Start without a token; keep calling with the returned token while `hasMore`; later calls with the last token give only what changed.
  `reset: true` means drop the entity's local copy first (the token was older than `itg.sync.max_age_days`, or what the person may hold changed).
- Rows carry only the declared columns the person may read in full: hidden and masked fields are never sent (unless the module allows a masked form).
- A token of another person, phone or entity is 400 `errors.sync.token_invalid`; the app starts again without a token.
- The phone's `last_sync_at` is set by every page.
- **Rows may repeat.** The last page of a call (`hasMore` false) holds its position back by `itg.sync.settle_seconds` (120), so a change whose transaction
  committed after a later change was sent still arrives; the app applies a row it already has (same `id`) as that row, keeping the later `changedAt`. A source
  stamps a row's change time within that overlap of its commit (short transactions for synced records).

## 6. Chunked uploads (FR-KRN-SYN-07, FR-KRN-DOC-13, FR-HRM-OFF-13; Build item 10)
1. `POST /api/sync/uploads` (a mobile command: send `Idempotency-Key`) with `{ownerType, ownerId, fileName, documentType, isSensitive, size, sha256}` → 201 receipt,
   `resultRef` = upload id. The person must be allowed to attach files to the record; the size must fit the attachment limit.
2. `PUT /api/sync/uploads/{id}/chunks/{n}` (n from 0) with the raw bytes and `X-Chunk-Sha256`; every piece but the last is exactly
   `itg.upload.chunk_bytes` (the policy answer's `sync.uploadChunkBytes`). Sending a piece again with the same checksum changes nothing; with another one is 409.
3. `GET /api/sync/uploads/{id}` lists `missing` pieces: resume from the first.
4. `POST /api/sync/uploads/{id}/complete`: size and SHA-256 are checked, the file goes through the attachment service (kind, size, scan, sensitive-file rules);
   `fileId` is the attachment. Completing again answers the same file. A damaged file is 422 `errors.sync.upload.checksum_mismatch` and the upload ends.
5. Unfinished uploads expire after `itg.upload.expiry_hours` (24; job `kernel.upload_expiry`). Pieces are kept sealed with the customer's key until then.
   **For a bad network (S1.76a):** save the idempotency key *before* the open is sent and use it again until an answer arrives, else each lost answer leaves an open upload behind (R-1791). When `GET` answers a status other
   than `open` or `complete`, or 404, or a piece is refused 409 `errors.sync.upload.closed`, the server has ended the upload: start a new one from the first piece (R-1790).
6. A phone keeps at most `itg.upload.max_open_per_device` (10) uploads open; another open is 429 `errors.sync.upload.too_many_open` (recorded for that key: finish
   or cancel one, then open again with a new key).

## 7. Push tokens (FR-KRN-NTF-08, FR-HRM-NTF-15; Build item 11)
- `PUT /api/ntf/push-tokens` `{provider, token}` registers or replaces the phone's token; `GET` lists them (never the token); `DELETE /api/ntf/push-tokens/{provider}`.
- The provider is an adapter (`IPushProvider`) registered by the host; **none ships** (R-716): until one is configured the answer is 400
  `errors.ntf.push.provider_unknown`. Ruled (R-716): the provider is Firebase Cloud Messaging under the company's account (server adapter built with S1.77a, R-777); on-premises servers push through the vendor's relay (R-728, release 1.1), otherwise not at all.
- Revoking or blocking the phone, and signing out on it, end its tokens; a provider's "invalid" or "unregistered" answer ends a token. Each registration and
  ending is a security event on the phone's history (`ntf.push_token.registered`, `ntf.push_token.ended` with the reason; never the token).
- A push carries only `titleKey` (`notifications.push.<event code>`), `link` and `language`: never text, amounts or personal data. A catalogue event with
  `"push": true` pushes to the people it names; a customer's rule may add the channel `push`.
- **Provider settings (S1.77a, R-777).** A host sends push only when `Push:Provider` is `fcm` (API and worker hosts alike; any other value stops the start).
  The FCM adapter needs every one of these host settings, none has a default (NFR-21: no outside address is in product code):
  `Push:Fcm:ProjectId` (the Firebase project, test or real), `Push:Fcm:CredentialRef` (the secret-store reference of the service-account key, e.g.
  `push/fcm-service-account`), `Push:Fcm:TokenEndpoint` = `https://oauth2.googleapis.com/token`, `Push:Fcm:ApiBaseAddress` = `https://fcm.googleapis.com`,
  `Push:Fcm:Scope` = `https://www.googleapis.com/auth/firebase.messaging`. The service-account key (JSON) goes into the secret store only, through the secure
  credential process (R-772): never in a setting, a file in the repository or a chat. The adapter reads the key again every 5 minutes, so a rotated key is used
  without a restart (add the new key in Google, put it in the secret store, wait 5 minutes, then delete the old key in Google). On-premises installations never
  hold this key: they set `Push:Provider=relay` and send through the vendor's relay (S1.77b, `docs/runbooks/push-relay.md`).

- **Titles (part G12, R-3642).** Besides `notifications.push.<event code>` the server sends one of five general titles: `notifications.push.approval|request|task|attendance|pay`.
- **Choices (R-3640).** `GET /api/ntf/centre/preferences` has a row per group and channel `push` and the group names (`groupNames`); `PUT` `{preferences: [{eventGroup, channel: "push", enabled}]}`. A switched-off group and quiet hours hold the alert; mandatory notices ignore both.
- **Page of notices.** `GET /api/ntf/centre/items?limit=20&offset=`, `POST .../items/{id}/read`, `POST .../items/read-all`. Online only; link `erpmobile://home.notices[/<id>]`.

## 8. Stable error codes the app maps to text
Texts in `src/Platform/Erp.Kernel.Contracts/Sync/Localization/sync.{en,ur}.json` and `Identity/Localization/identity.{en,ur}.json`:
`errors.sync.device_required`, `errors.sync.idempotency_key_invalid`, `errors.sync.idempotency_key_reused`, `errors.sync.idempotency_not_supported`, `errors.sync.in_progress`,
`errors.sync.header_invalid`, `errors.sync.capture_in_future`, `errors.sync.outside_backdating_window`, `errors.sync.online_only`, `errors.sync.not_employed_at_capture`,
`errors.sync.conflict`, `errors.sync.not_recorded`, `errors.sync.entity_unknown`, `errors.sync.token_invalid`, `errors.api.rate_limited`, `errors.sync.upload.invalid`,
`errors.sync.upload.too_large`, `errors.sync.upload.too_many_open`, `errors.sync.upload.closed`, `errors.sync.upload.chunk_out_of_range`, `errors.sync.upload.chunk_length`, `errors.sync.upload.chunk_mismatch`,
`errors.sync.upload.incomplete`, `errors.sync.upload.checksum_mismatch`, `errors.ntf.push.provider_unknown`, `errors.ntf.push.token_invalid`, and the device refusals
`errors.iam.device.*`, `errors.iam.session.ended`, `errors.iam.step_up.required` of S1.61a.

## 9. Sync health (FR-KRN-SYN-08)
`GET /api/jobs/sync-health` (permission `job.runs.read`): receipts by outcome and the commonest refusal codes over `itg.sync.health_stale_days` (7), phones behind
(no sync), not seen, unconfirmed wipes, uploads open and expired, push waiting and failed, tokens ended by the provider, and up to 100 phones with a problem. The phones (which name people) are listed only for a caller with `iam.devices.read`, within that
grant's data scope; otherwise `deviceDetails` is false and the list is empty (R-722).

## 10. Phone punch with location (S1.64b, CR-145; FR-HRM-ATT-36 to -66, -79, OFF-04, OFF-08, PRV-06)
- Before the first punch: `GET /api/hrm/attendance/location-notice?companyId&language` answers `locationEnabled`, the current notice in the asked language (else
  English) and whether the person acknowledged it; `POST /api/hrm/attendance/location-notice/acknowledge` {companyId, versionNo, language} (201; a version that is
  not the current one is 409 `errors.hrm.location_notice.not_current`). With `locationEnabled` false the app sends no position (the server keeps time and device only).
- The punch is the command `hrm.attendance.mobile_punch`: `POST /api/hrm/attendance/mobile-punches` with `Idempotency-Key`, `X-Captured-At` and `X-Device-Time` as in
  section 2, body {companyId, direction in|out|break_out|break_in, locationStatus ok|unavailable|services_disabled, latitude, longitude, accuracyM (with ok only),
  mockLocation, offline, reason}. It may be queued offline. Answers: 201 accepted (also accepted with a flag: `punch.flagged`, `punch.exceptionKind`, `punch.review`),
  202 in review (a late punch held for HR: counts once accepted), 200 a replay of the same key, 400 refused with `result`, `distanceM` and `mode` (never a position),
  409 `errors.hrm.location.notice_missing` or `.notice_not_acknowledged`, 403 `errors.hrm.location.phone_only` without a phone session. The body is the receipt
  plus `punch` {eventId, direction, capturedAt, receivedAt, locationChecked, result, distanceM, siteId, flagged, exceptionId, exceptionKind, review}.
- The server decides whether a punch was sent later (review S1.64b M3, R-874): the body's `offline`, or a receipt more than `itg.sync.clock_skew_flag_seconds` after the
  corrected capture time, makes it offline for the policy. A punch sent later is judged by the notice in force when it was captured (M2, R-872): a version published
  while the phone was offline does not refuse it. A notice refusal (409) is the final answer of its key: once the person has acknowledged, send the punch again under
  a **new** key (the same key answers the same 409).
- The switch is judged as at capture for a punch sent later (S1.64c, review S1.64b L5, R-981): a punch the phone held while it was told `locationEnabled` false, sent
  with no position after location was switched on, is accepted as time and device only (`punch.locationChecked` false) when the switch was off at its capture (judged by
  its value then, review S1.64c M1, R-989). A punch with a position, or one held while the switch was on, is judged by today's policy as usual.
- The receipt keeps a keyed hash of the request (S1.64c, R-970); nothing changes for the app: the same key with the same body answers the same receipt.
- The person may not withdraw the review of their own flagged punch (`POST /api/wf/instances/{id}/withdraw` answers 400 `errors.hrm.location.review_not_withdrawable`).
- The person's own view: `GET /api/hrm/attendance/my-locations?from&to` (own position while it is kept), `GET /my-location-exceptions`, and the answer to a returned
  review `POST /location-exceptions/{id}/resubmit` {reason, rowVersion} (proof files are attached to the exception first through `/api/doc/attachments`, owner type `hrm.attendance_exceptions`).
- Codes: `errors.hrm.location.outside`, `.accuracy_insufficient`, `.unrecognized_location`, `.location_unavailable`, `.services_disabled`, `.mock_blocked`,
  `.event_type_not_allowed`, `.offline_not_allowed`, `.sequence`, `.reason_required`, `.reason_too_long`, `.position_invalid`, `.accuracy_invalid`, `.status_invalid`,
  `.key_required`, `.exception_not_returned`, `.notice_missing`, `.notice_not_acknowledged`, `.phone_only`, `.review_not_withdrawable`; texts in
  `src/Modules/Hrm/Erp.Hrm.Contracts/Attendance/Localization/location.{en,ur}.json`.

## 11. Field tasks (S1.67a, CR-151; FR-HRM-TFA-26 to -44, SYN-06, OFF-01, OFF-07)
- The person's tasks: `GET /api/hrm/my/tasks` (filters `status`, `overdue`, `typeCode`, `search`, `limit`, `offset`), one task `GET /api/hrm/tasks/{id}` (with its
  checkpoints, the location events its type asks for, `overdue` and `rowVersion`) and its history `GET /api/hrm/tasks/{id}/history` (the reviewers' notes are not shown
  to the assignee).
- The assignee's actions are commands with `Idempotency-Key`, `X-Captured-At` and `X-Device-Time` as in section 2 and no `If-Match` (a task
  command meets a conflict by the task's status and assignment, not its version, so a chain of queued actions on one task replays in order):
  `POST /api/hrm/tasks/{id}/acknowledge`, `/start` {location}, `/progress` {comment, workMinutes, answers, location}, `/checkpoints/{checkpointId}/complete`
  {note, location}, `/submit` {summary, workMinutes, answers, fileIds, signatureFileId, recipientName, location}, `/cannot-perform` {blocker, comment}, `/rework`
  {comment} may be queued offline; `/hold` {reason} and `/resume` need the server. Review decisions, assignment, reassignment, cancel and reopen are never phone commands.
- `location` is {status ok|unavailable|services_disabled, latitude, longitude, accuracyM, mockLocation, reason}. Send it only for the events the task's `locationEvents`
  lists and only while `locationEnabled` (section 10) is true; the person acknowledges the location notice of section 10 first. Outside the assigned place a type
  may refuse (400 `errors.hrm.task.location.outside` with `distanceM`, never a position), ask a reason (`errors.hrm.task.location.reason_required`) or accept it unchecked.
- Evidence: photographs, documents and the recipient's signature are attachments of the task (owner type `hrm.tasks`, document types `task_photo`, `task_document`,
  `task_signature`), uploaded first through `/api/doc/attachments` or the chunked uploads of section 6, then named in `submit`. The server removes the photographs'
  metadata (the position lives only in the task's location event) and keeps every file sensitive. A photograph is a JPEG or PNG; the stored size and checksum are
  those of the cleaned picture, not what the phone declared; a picture the server cannot read for certain is refused `errors.document.invalid`. Once a submission names a
  file it is on legal hold and can no longer be deleted or replaced. Submit is refused 400 `errors.hrm.task.submission_incomplete` with the missing checkpoints and
  evidence, the same on a queued replay.
- A queued command sends no `rowVersion` (a stale one answers `errors.data.concurrency`, which keeps no text); the task's status and assignment decide a conflict.
- A queued action that meets a task cancelled, reassigned or otherwise moved while the phone was offline answers 409 `errors.hrm.task.changed` with `status`,
  `closureReason`, `rowVersion`, `keptAsComment` and the receipt (outcome `conflict`): the server's version wins, and a queued progress text is kept as a comment.
  A person taken off the task gets this answer for their queued actions but can no longer read the task (404).
- Codes: `errors.hrm.task.*` (among them `.not_an_assignee`, `.transition_not_allowed`, `.reason_required`, `.comment_required`, `.dependency_open`,
  `.checkpoint_out_of_order`, `.checkpoint_done`, `.evidence_file_invalid`, `.recipient_name_required`, `.blocker_invalid`, `.location.required`, `.location.outside`,
  `.location.reason_required`, `.location.phone_only`, `.location.not_captured_for_event`, `.changed`); texts in `src/Modules/Hrm/Erp.Hrm.Contracts/Tasks/Localization/tasks.{en,ur}.json`.
## 12. The person's own attendance and corrections (S1.68a, CR-152; FR-HRM-MOB-41, -42, ATT-56, -63, -79)
- `GET /api/hrm/me/attendance/month?month=yyyy-MM` (absent: the company's current month): one answer per screen. Every day of the month up to the company's today with the
  stored result (`null` = not worked out yet, never "absent"), first in, last out, worked, late, early and overtime minutes, shift (`code`, `name` per language, `start`,
  `end`) and `flags` (`exception_open`, `request_pending`, `locked`); the month's `exceptions` and correction `requests` (each `null` without its own read permission);
  `cacheMonths` (setting `hrm.mobile.attendance_cache_months`, default 3): how many months the app may keep in its encrypted store for viewing offline.
  Refusals: `errors.hrm.attendance.my.month_invalid`, `.month_future`; another person's employment is 404.
- `GET /api/hrm/me/attendance/days/{date}`: the day's result and explanation, its punches (time, receipt time, direction, source, location result, duplicate, correction;
  never the network address or a position), exceptions and requests, and `locked`. The person's own positions stay the access-logged `GET /api/hrm/attendance/my-locations`.
- G25: a punch at the place of a field duty of the day carries `atFieldDuty: true` beside its verdict, in the answer to the punch, in the day's events and in `/my-locations`; the app then shows "at your field duty place"
  instead of the verdict, and no distance. `GET /api/hrm/shifts/planned` answers the plan of the next 28 days (tab "My shifts", online only, nothing kept). The link of a published roster, `/me/shifts/<employment>/<day>`, opens that tab.
- A correction (`POST /api/hrm/attendance/regularization-requests`: `workDate` or `exceptionId`, `requestedInTime`/`requestedOutTime` `HH:mm`, `requestedOutDayOffset` 1 for the
  next morning, `reason`) is the mobile command `hrm.attendance.regularization`: it may be queued offline and sent with `Idempotency-Key`; the answer is the receipt (202,
  outcome `accepted`, `resultRef` = request id) plus `request`; a replay of the key answers the stored receipt only (no `request`): rely on `resultRef`. Refused with
  its receipt: `errors.hrm.attendance.request.period_locked` (FR-XM-26), `.already_pending`, `.employment_closed`, and a field refusal titled with its first field key
  (`.times_required`, `.times_order`, `.time_off_day`, `.future`, `.exception_mismatch`, `.reason_too_long`, `errors.data.required`; review S1.68 M1; the web's call keeps
  `errors.data.invalid_request` with the field errors). It never changes the day by itself: the approval route decides. Every correction needs a time in or a time out.
- The `location-notice` answer also names `accuracyThresholdM` (the accuracy the person's location policy of today asks for, null without one; review S1.68 M5): the app
  listens for a fix until it reaches the smaller of it and 20 m (5 m when unknown), at most 20 seconds, and keeps no coordinate after the server answered.
- A punch on a locked day is kept (a late event for HR, S1.31) and does not change the locked result.
## 13. The person's own leave (S1.68b, CR-155; FR-HRM-MOB-50 to -52, LVE-04 to -06, LVE-17)
- `GET /api/hrm/me/leave/summary`: one answer per screen. Each leave type of the company that is active or was used: `unit` (`day`, `half_day`, `hour`: the step; the balance is in days, or in hours for `hour`),
  `balance` of the leave year in force today (the ledger's sum, as the web's balances), `pending` (requests waiting for a decision that start in the year; `null` without `hrm.leave_requests.read`),
  `expiring` (open lots with a last day this leave year), `policy` (`code`, `version`, `model`) or `noPolicy` (`reason`: `type_not_in_policy`, `policy_invalid`, `no_policy`: the server then refuses a request),
  `requiresDocument`; and `holidays` (the employment's calendar for the year; `null` when not readable). Balances are the company's number now: the app never keeps them (R-1078).
- `GET /api/hrm/me/leave/requests`: the person's own requests, newest first, filters `status`, `leaveTypeId`, `from`, `to`, page `limit` (20, at most 100) and `offset`; each row has `chip` (`pending` for a waiting request,
  `cancel_pending` for approved leave whose cancellation waits) and `actions`, what the web offers on that row now. `errors.hrm.leave.my.status_invalid` and `.range_invalid` are 400 with the field.
- Everything else is the S1.32b, S1.33a and workflow endpoints unchanged and **online only** (no Idempotency-Key, no queue): `POST /api/hrm/leave-requests/preview` (balance before and after, each day's counting
  reason `hrm.leave.day.*`, `allowed` false with `error` or `errors` when refused), `POST /api/hrm/leave-requests` with `submit` true or false, `PUT .../{id}/draft`, `POST .../{id}/submit|cancel|change`,
  `GET .../{id}/details`, `GET .../{id}/coverage`, `POST /api/wf/instances/{id}/withdraw`, and for an approver `GET /api/wf/tasks/{id}` and `POST /api/wf/tasks/{id}/approve|reject|return`. The approvers' comments on
  the person's own request are `tasks[].comment` of `GET /api/wf/instances/{id}` (R-1073). `context.leftOut` of a task names, by its labels, what the request keeps back because it would tell one person's pay (R-2693); the phone says so in words, and the document's page in a browser has it. `context.phoneCheck` {function, error, fields} names the amounts of pay that come only after the check (R-2684): with `errors.iam.step_up.required` the app asks for the password (`POST /api/iam/step-up`) and reads the task again; with `errors.iam.device.not_trusted` it says so. A person's own request is refused to them as approver (FR-XM-32); the server's reason is shown in plain words.
- Refusal codes the app maps to text (`lv.reason.*`): `errors.hrm.leave.request.*` (overlap, notice, longest, probation, tenure, gender, combined, half_not_allowed, hours_*, document_required, not_draft, not_cancellable,
  change_open, withdraw, …), `errors.hrm.leave.below_allowed`, `.no_policy`, `.period_locked`, `errors.workflow.sod_conflict` (own request); unknown codes show the generic text, never the code.
- Deep links: the workflow's own link `/time/leave/requests/<id>` opens that request in the leave tab; `erpmobile://leave.decision/<taskId>` opens the approver's page.

## 14. The person's own profile, pay account, photo, documents and letters (S1.68c, CR-157; FR-HRM-MOB-60 to -63, -70 to -73, EMP-08, DOC-01 to -05, GHR-02)
- `GET /api/hrm/me/profile/summary[?employmentId]` (permission `hrm.persons.read`; own employment only): the job in force today (unit, branch and location named in each language, position, grade, manager), the person's qualifications and skills,
  the photo in use (`fileId`, the `mode` a new one follows (`approval` while `hrm.ssp.photo_requires_approval` is on, the default; `direct` when off), `waiting`, the person's id) and `mobile` (the phone settings below). The profile itself is the web's
  `GET /api/hrm/me/profile`, unchanged; identifiers stay masked to the last digits.
- `GET /api/hrm/me/bank-accounts` (the person's own accounts in force today, masked) and `GET /api/hrm/me/bank-accounts/{id}/reveal` (the full number or IBAN). The reveal is behind the kernel's device gate `hrm.bank_account.reveal`: a phone session needs a
  fresh step-up (`403 errors.iam.step_up.required`; the app asks for the password, sends `POST /api/iam/step-up`, and asks again), a browser session passes. Every reveal is written to the access log before the answer; another person's account is `404`. The
  app shows the value for `hrm.mobile.bank_reveal_seconds` (default 15), never copies it and never keeps it. The list also says whether the person may ask for a change (`mayAsk`), the first day it may start and their last request.
- `POST /api/hrm/me/bank-accounts/requests` {changes} (G4, R-3620 to R-3627; permission `hrm.change_requests.create`): the person asks for another account, a change of one or its end. It wants the same fresh step-up as the reveal, is **online only** (nothing typed
  is kept on the phone, no draft, no outbox) and always answers `202`: a second person decides, never the person. One request waits at a time; `POST .../requests/{id}/withdraw` takes it back. Refusals are `errors.hrm.bank_account.*`, in the app `pf.reason.bank_*`.
  Without an answer the app says that it does not know and asks the person to look before sending again. After `errors.data.concurrency_conflict` it says that the account changed and reads the list again (R-3714). A request approved late starts on the day of the approval (R-3715). The setting `hrm.ssp.bank_account_requests` closes it for a company (`mayAsk` false).
- **Change requests** are the S1.26a endpoints unchanged (`GET /api/hrm/me/change-rules`, `GET|POST /api/hrm/me/change-requests`, withdrawing through `POST /api/wf/instances/{id}/withdraw`) and are **online only**: the phone keeps a draft of the form values when
  there is no connection and nothing else. The new kind `photo` takes `proposed {fileId}`: the picture is uploaded first (`POST /api/sync/uploads` with owner type `hrm.person_photos`, owner id = the person, `isSensitive` false; the server strips the
  camera's metadata and the scanner decides whether it is kept), then the request names the returned file. Refusals on field `fileId`: `errors.hrm.ssp.photo_file_missing|photo_file_refused|photo_not_image`. A manager cannot send one for somebody else.
- **Documents and letters** use the S1.24 endpoints unchanged: `GET /api/hrm/documents?mine=true`, `GET /api/hrm/document-types`, `POST /api/hrm/documents` (own entry), files to `hrm.employee_documents` (`isSensitive` true) through the resumable upload,
  `POST /api/hrm/documents/{id}/submit`; `GET /api/hrm/letters?mine=true`, `GET /api/hrm/letter-types` (self-service ones), `POST /api/hrm/letters/requests`, `POST /api/hrm/letters/{id}/acknowledge`; a file is read through
  `GET /api/doc/attachments?ownerType&ownerId` and `/api/doc/attachments/{id}/content` (the letter's own `/api/hrm/letters/{id}/preview` when no file is stored). The app opens a file in memory only; a document of class personal or restricted and a letter that holds a
  salary open in the secure window and are never kept or handed on.
- **Phone settings** (company layer, read through the summary): `hrm.mobile.documents_cache_allowed` (default off: the person may keep non-sensitive files on the phone, at most 10 files of 2,000,000 bytes, in the encrypted store, erased at sign-out, revoke and wipe),
  `hrm.mobile.download_allowed_types` (default none; pdf, jpeg, png: types that may also be handed to another app), `hrm.mobile.bank_reveal_seconds` (default 15).
- **Proof files** (R-1020, R-1072): a submitted correction takes files at `hrm.regularization_requests`/{request}; a draft leave request at `hrm.leave_requests`/{request} (sent as sensitive); a location review the reviewer returned is answered with
  `POST /api/hrm/attendance/location-exceptions/{id}/resubmit {reason, rowVersion}` (the open ones with `reviewStatus` returned are in `GET /api/hrm/attendance/my-location-exceptions`) and files at `hrm.attendance_exceptions`/{exception}.
- Links of the notices: `/me/requests` opens the profile function, `/me/documents?paper=<id>` documents, `/me/letters?letter=<id>` the letters tab. The notice texts carry types, numbers and dates only.
- Contract tests: `mobile/tests/contract/profile.ts` with `tests/Erp.IntegrationTests/Mobile/ProfileContractTests.cs`. On a phone the PDF renderer is Android's `PdfRenderer` through the `erp-security` module, the file chooser is the system's, and the camera screen is in the app.

## 15. The person's own field tasks on the phone (S1.70a, CR-163; FR-HRM-TFA-25 to -28, -30, -32, -33, -36, MOB-90, OFF-01, OFF-03, OFF-05, OFF-07, ONB-15)
- **No new server route.** The app uses the S1.67a routes of section 11 as they are: `GET /api/hrm/my/tasks` (own tasks, `limit` 200), `GET /api/hrm/tasks/{id}`, `GET /api/hrm/tasks/{id}/history`, `GET /api/hrm/task-blockers` and the seven commands (acknowledge, start, progress, checkpoint, submit, cannot-perform, rework), and for the leaver's own handover tasks `GET /api/hrm/checklist-tasks?mine=true` and `POST /api/hrm/checklist-tasks/{id}/claim|done` (S1.25a). There is no sync source for tasks: the phone reads the list and keeps a copy (R-1230).
- **The answer of a task command** is the task with the receipt inside it as `receipt` (section 2's receipt, nested); a conflict or refusal is the problem details carrying `receipt`. The app's outbox settles an item from `body.receipt` when the body has no `outcome` (R-1233) and keeps none of the rest. A conflict (`errors.hrm.task.changed`) carries `status` (the task's status word), `closureReason`, `rowVersion` and `keptAsComment`; the outbox keeps `status` when it is a word and drops the HTTP number (R-1241).
- **A queued chain replays in order.** Accept, start, checkpoint and submit are captured with strictly increasing capture times and sent oldest first, one at a time, each with its own `Idempotency-Key`; a replay of a key answers the first result. A command that does not fit the task's status when it arrives (a start before the accept, a task cancelled meanwhile) is the conflict above: the server's version wins, the text is kept as a comment, and the item is not retried.
- **A refused field** of a queued command arrives as `errors.data.invalid_request` (the phone keeps only the title and the receipt of a refusal, review S1.68 M1); the app shows the general "could not accept" text and checks the fields before queuing (R-1238).
- **Not sent by this part:** a position (`location`), a file (`signatureFileId`, `recipientName`): S1.70b, section 17.
- **Texts** `mobile/packages/i18n/messages/tasks.{en,ur}.json` (`tf.*`); the plain-language map of server codes is `taskReasonCode` in `mobile/packages/api-client/src/tasks.ts`.

## 16. The person's own pay (S1.68d, CR-162; FR-HRM-MOB-80 to -82, PAY-40, MSEC-09, MSEC-10, MD-27)
- `GET /api/hrm/me/pay/summary[?employmentId&payslipId]` (permission `hrm.pay_results.read`, licence `hrm.payroll`): one answer per screen with the 24 newest payslips of every own employment (each row names its employment; `employments` lists them when there are several), the breakdown and year to date of one (the latest, or `payslipId`), the salary history
  (only with `hrm.pay.compensation.read`), loans and advances, expense claims, tax certificates and `mobile {cachePayrollMinutes, idleMaskSeconds, downloadAllowed}`. Own employment only; another person's employment or payslip is `404`. Amounts follow field
  security (the salary class): a hidden one is absent and `amountsHidden` is true; the app shows "not shown to you", never zero. Money members are decimals: the app reads them as text (`exactJson`) and shows them with `formatMoney`.
- **Step-up.** The summary, `GET /api/hrm/payslips/{id}[/file]`, `GET /api/hrm/my/payslips`, the tax-certificate reads and the other own pay reads (R-1224: rewards, provident fund, benefits, settlement, tax declarations and explanation, loan and claim detail) are behind the device gate `hrm.payslip.view`: a phone session needs a step-up younger than `iam.step_up.minutes` (default 5),
  otherwise `403 errors.iam.step_up.required`; the app asks for the password, sends `POST /api/iam/step-up` once, and asks the read again. A revoked phone gets `401 errors.iam.device.wipe_required` and keeps nothing.
  Since S1.76b (R-2318) the same holds for every address and file that shows a person's pay, a letter that states the salary (`GET /api/hrm/letters/{id}[/preview]`, `containsSalary` in the list) included, and for `POST /api/doc/templates/generate`, `/api/hrm/loans` and `/api/hrm/loans/preview`. A sign-in body is at most 16 KB (else 413). Files follow the same rule (R-2626): an export or a kept copy that holds pay, every part of a copy of all data, and the problem file of an import with pay or identity numbers. A total behind which fewer than two people may stand counts as pay (R-2683, R-2690, R-2691): its pages ask, and an approval request leaves it out. Since CR-214 every page of HR follows it, whatever role opens it; the addresses the app uses for the workspaces are not affected.
- **Files.** The app opens the stored payslip PDF (`/api/hrm/payslips/{id}/file`) in memory in its own viewer with the secure window; it is never written to the phone. Where the company's `hrm.mobile.download_allowed_types` holds `pdf`, the person may hand the
  password-protected copy (`?protected=true`, the slip password of S1.40b) to another app through the share sheet; the copy for it is deleted after. Every file read is in the access log (server).
- **Nothing kept by default (MD-27).** `hrm.mobile.cache_payroll_minutes` (tenant; default 0 = never, at most 60): with a value the app keeps the latest summary's text in its encrypted store under `hrm.pay.summary` for those minutes and shows it without a
  connection with the time it was read; it is removed when the minutes pass, on a 401 or 403, at sign-out and at wipe. Another payslip's breakdown and every file are never kept.
- **Masking.** Pay screens hold the secure-window flag (no screenshot, blank in recent apps). Amounts hide when the app leaves the foreground and after `hrm.mobile.payroll_idle_mask_seconds` without a touch (tenant and company; 0 = not set; 30 is the suggestion);
  a tap shows them again.
- **Notice.** `hrm.payslip.available` is pushed: `titleKey` `notifications.push.hrm.payslip.available`, `link` `/me/payslips?slip=<payslip id>`, `language`; never an amount, period or name. The app opens the payslips function with that payslip.
- Not on the phone (R-1217): sending an expense claim or a loan request (FR-HRM-MOB-83: out of Release 1.1, R-1222); the web does both.
- Contract tests: `mobile/tests/contract/pay.ts` with `tests/Erp.IntegrationTests/Mobile/PayContractTests.cs`.

## 17. Evidence, signatures, location events and the task map on the phone (S1.70b, CR-172; FR-HRM-MOB-91 to -93, TFA-29, -31, -35, -37 to -43, OFF-05, OFF-13, ONB-15)
- **Location of a task event** (R-1432). Only at the events of the task's `locationEvents`. First the notice of section 10 for the task's `companyId` (`GET /api/hrm/attendance/location-notice?companyId&language`); with `locationEnabled` false nothing is sent; an unaccepted notice is shown and accepted before any position is taken. Then one foreground fix and `location` {status ok|unavailable|services_disabled, latitude, longitude, accuracyM (ok only), mockLocation, reason} in the command's body (section 11). The phone's copy drops `location` once answered and keeps the answer's `location` {result, flagged, distanceM} (outbox `keepFromAnswer`). A position sent before the notice was accepted is refused `409 errors.hrm.location.notice_not_acknowledged` (a final answer of its key: accept, then capture again under a new key). Outside the assigned place: `400 errors.hrm.task.location.outside` (type `block`) or `errors.hrm.task.location.reason_required` (type `flag`) with `result` and `distanceM`, never a position; the step is captured again with `location.reason`.
- **Evidence** (R-1433, R-1434). Photographs (`task_photo`, JPEG from the in-app camera), documents (`task_document`, PDF, JPEG or PNG) and the recipient's signature (`task_signature`, a 1-bit PNG of 600 × 240) are uploaded through the chunked uploads of section 6 with `ownerType` `hrm.tasks`, `ownerId` the task, `isSensitive` true and the document type, just before the action that carries them (progress, a checkpoint or the submission; the signature only with the submission). The submission sends `signatureFileId` and `recipientName` and **no `fileIds`**: the server counts every clean evidence file the assignees attached to the task. The server removes a photograph's metadata; the stored size and checksum are those of the cleaned picture.
- **Order and record refusals** (review S1.70b M1, M2): one task's queued actions go strictly in capture order even after a retryable failure (the outbox's ordering group); an upload refused because the task no longer takes the person's files (403 or 404) sends the action without its files, so the server's `errors.hrm.task.changed` reaches the phone with the text kept.
- **The person's own points of a task** (R-1430): `GET /api/hrm/tasks/{id}/my-locations` (`hrm.tasks.update`; an active assignee only, else 404) answers `{taskId, items:[{eventId, eventKind, capturedAt, receivedAt, syncedLater, locationStatus, result, distanceM, position}]}`, `position` {latitude, longitude, accuracyM} only while the company keeps positions; every answer that shows one is written to the access log. The app reads it when the person asks and keeps nothing.
- **Evidence on a handover or clearance task** (R-1441): files through `/api/doc/attachments` (or the chunked uploads) with `ownerType` `hrm.checklist_items` and the checklist task's id, while the task is pending and the person may complete it; sensitive, photographs cleaned.
- **Codes**: `errors.document.invalid|type_not_allowed|too_large|empty|storage_full`, `errors.sync.upload.*` (section 6); a file that left the phone without reaching the server refuses the action on the phone with `errors.client.evidence_missing`. Texts `mobile/packages/i18n/messages/tasks.{en,ur}.json` (`tf.ev.*`, `tf.sig.*`, `tf.loc.*`, `tf.map.*`).
- Contract tests: `mobile/tests/contract/tasks.ts` (`tasks_location_events_notice_and_out_of_area_reason`, `tasks_evidence_upload_resumes_and_the_photo_reaches_the_server_without_its_position`) with `tests/Erp.IntegrationTests/Mobile/TaskContractTests.cs`.

## 18. Learning, performance, internal jobs, benefits and tax declarations on the phone (S1.71b, CR-176; FR-HRM-MOB-110, -111, -120, -130, -131, LND-10, PRF-11, CMP-05, OFF-01)
No new endpoint, table, setting or permission: the app is a client of the web's own services. Each call is the person's own (the employment comes from the token's user, never from input).
- **Learning** (R-1491): `GET /api/hrm/learning/my` (enrolments with `canWithdraw`, records), `/my/requirements`, `/my/certifications`, `/catalogue?search=`, `/sessions/{id}/enrolment-check`, `POST /learning/enrolments` {sessionId} (202 `nominated` while the route waits, else `enrolled` or `waitlisted`), `POST /learning/enrolments/{id}/withdraw`, `POST /learning/enrolments/{id}/feedback` {rating 1..5, comment} while the seat says `canGiveFeedback` (G34; online only). The last read of the three lists is kept in the encrypted store (`erp.learning.lastRead`, no files) for reading offline and is removed on 401/403.
- **Performance** (R-1493, R-1494): `GET /api/hrm/performance/my`, `/goals?cycleId&view=mine`, `POST /goals/{id}/progress` {actual, comment} for a goal with a target figure, {progress 0..1, comment} for one without (G34, R-3870: a bare percentage for a goal with a figure is refused with a key ending in `required`, which an older app says as "A required answer is missing."; the typed text stays), `GET /my-reviews`, `/assignments/{id}/form`, `PUT /assignments/{id}/answers` {answers, rowVersion}, `POST /assignments/{id}/submit|decline`, `GET /participants/{id}/results`, `POST /participants/{id}/acknowledge`. Typed answers are kept under `erp.performance.draft.<assignment id>` until sent. The form blocks (`section, text, long_text, choice, multi_choice, yes_no, number, rating, competency`) are the server's; a block of another kind is not shown.
- **Internal jobs** (R-1496): `GET /api/hrm/me/internal-jobs?page&pageSize`, `/me/internal-jobs/{id}`, `POST .../apply` {noticeVersion, consent, answers[{questionId, value}]}, `GET /me/internal-applications`, `POST .../{id}/withdraw`. No resume file.
- **Benefits and tax** (R-1497 to R-1499): `GET /api/hrm/my/benefits`, `GET /api/hrm/me/tax-declarations`, `POST /api/hrm/me/tax-declarations/{year}/submit?employmentId=`. All behind the device gate of pay (trusted function `payslip`); the server answers `errors.iam.step_up.required` and the app asks for the password and sends it once to `/api/iam/step-up`. Money is read as exact decimal text; the screens hold the secure window.
- **Offline matrix** (OFF-01): learning read, last read kept; performance draft of a review full, the rest online only; jobs, benefits and tax online only.
- Contract tests: `mobile/tests/contract/work.ts` (`learning_catalogue_check_request_approve_and_withdraw`, `performance_reads_of_a_person_in_no_cycle`) with `tests/Erp.IntegrationTests/Mobile/WorkContractTests.cs`.

## 19. Requests, announcements, directory and search on the phone (S1.71a, CR-185; FR-HRM-MOB-100, -101, -140, -141, NTF-13, MUX-10, -11)
- **Queueable commands** (R-1661): `hrm.service.request` = `POST /api/hrm/me/service-requests` {kind, note, language} and `hrm.helpdesk.ticket` = `POST /api/hrm/helpdesk/tickets` {categoryId, subject, body, channel "mobile"}. Both need an employment. The answer is the receipt with the made record under `request`. A letter kind sent with an `Idempotency-Key` is `errors.sync.online_only` (a letter is made with a connection). Everything else (ticket messages, cancel, rating) needs the server.
- **Requests**: `GET /api/hrm/me/service-kinds`, `/me/service-requests`, `POST .../{id}/cancel`; helpdesk `GET /api/hrm/helpdesk/categories|my-tickets|tickets/{id}`, `POST .../{id}/messages|rating`. No files: no attachment owner exists for either (CR-185).
- **Announcements**: `GET /api/hrm/engagement/my/announcements|polls|surveys`, `POST .../acknowledge|vote|respond`; policies `GET /api/hrm/policy-publications/mine`, `POST .../{id}/acknowledge`, file through `/api/doc/attachments`. A survey or poll answer is never kept, queued or logged on the phone.
- **Directory**: `GET /api/hrm/directory?search&limit=25`. Who sees it and which details are the server's answer (R-1651, R-1660).
- **Search** (R-1664): `GET /api/hrm/me/search?q=` (2 to 60 characters) answers `{q, groups:[{kind, items:[{id, title, detail, status}]}]}`, kinds `people, tasks, requests, helpdesk, documents, letters`, at most 10 each, each from the list the person already has (its permission, scope, licence and field rules); exact and prefix match; document content is never searched. Recent searches stay in the encrypted store.
- **Links** (MUX-10): `/announcements/{id}`, `/polls/{id}`, `/surveys/{id}`, `/helpdesk/{id}`, `/me/letters?policy={id}`.
- **Offline**: announcements and the last directory list readable; a request or ticket is queued; acknowledging, voting, answering and search need a connection.
- Contract tests: `mobile/tests/contract/engage.ts` with `tests/Erp.IntegrationTests/Mobile/EngageContractTests.cs`.

## 20. Leaving the company, own grievances and own assets on the phone (S1.71c, CR-189; FR-HRM-MOB-150, ONB-05, ONB-14 to -17, ERL-08, BR-14, AST-06)
- **Everything here needs a connection.** None of it is a mobile command, none of it is offered by `/api/sync`, and the app keeps nothing of it (R-1744).
- **Exit**: `GET /api/hrm/me/exit` is the page (R-1743); `?lastDay=YYYY-MM-DD` asks what the notice would be for that day and saves nothing. Resign with `POST /api/hrm/separations` {kind "resignation", requestedLastDay, exitReasonCode, note} and no employment id; take it back while it waits with `POST /api/wf/instances/{withdrawInstanceId}/withdraw`. Reasons: `GET /api/hrm/separation-catalogue`. An exit HR recorded is absent until it is accepted (R-1748); a resignation while one waits is refused with 409 `errors.hrm.separations.contact_hr`, and the app then only says to speak to HR. The exit notice links to `/people/separations/<id>`: the app opens the person's own exit, and for any other id says there is nothing to show (R-1758).
- **Exit interview**: a `meeting` item is confirmed with `POST /api/hrm/checklist-tasks/{itemId}/done`; a `form` item is opened with `POST .../{itemId}/start-form`, then `GET /api/hrm/form-responses/{id}/detail`, `PUT .../answers` {answers, rowVersion} and `POST .../submit`. After the submit the detail has no answers and no questions (R-1742).
- **Handover**: section 15's checklist endpoints, shared with the field tasks.
- **Own grievances** (licence `hrm.relations`): `GET /api/hrm/case-types/raisable`, `GET /api/hrm/my/cases` (number, kind, status, stage only), `POST /api/hrm/my/cases` {typeId, employmentId, summary, respondentEmploymentId?}. The app never calls `/api/hrm/cases` (R-1740). Raising is not repeatable by key: after a lost answer look at the list first.
- **Own assets** (licence `hrm.relations`): `GET /api/hrm/assets/my`, `POST .../{id}/acknowledge`, `POST .../{id}/return-request` {note} (R-1745).
- **Links** (MUX-10): `/me/assets`, `/me/separation`, `/me/settlement`, `/me/cases`; `/cases/{id}` opens Home.
- Contract tests: `mobile/tests/contract/exit.ts` with `tests/Erp.IntegrationTests/Mobile/ExitContractTests.cs`.

## 21. The person's own field journey (S1.81a, CR-199 Part A, R-1923; Release 1.2; the app screen is a later part)
- `GET /api/hrm/attendance/my-journey?date=YYYY-MM-DD` (today when left out; `companyId` only for somebody with two employments; permission `hrm.attendance.punch`) answers `{employmentId, date, assigned, assignedUntil, truncated, sites: [{siteId, code, name}], stops: [{eventId, kind: punch|task, event, workDate, capturedAt, result, siteId, syncedLater, taskNo, taskTitle, distanceM, latitude, longitude, accuracyM, cell}]}`.
- `assigned` false: no assignment covers the person that day and `stops` is empty, whatever they recorded (their punches are in `my-locations`). `assignedUntil` is the last day, empty while none is set.
- `event` is `in`, `out`, `break_out`, `break_in` or `unknown` for a punch and `start`, `progress`, `checkpoint`, `submission` or `other` for a task. A position is empty when none was kept or it was cleared.
- Nothing new is recorded, asked or sent by the phone. The app must not draw a line between stops, must not work out a distance, and must keep no position outside the encrypted store.

## 22. Work-time trails (S1.81b, CR-199 Part B; the phone's part S1.81e; R-1935 to R-1939, R-2260 to R-2272)
(Section 21 is the field journey of S1.81a.) Licence `hrm.field_trails`; without it the routes are not there (404). **The phone records only while the server gave it an open session, and it decides nothing itself.**
- **May this person be recorded?** `GET /api/hrm/trails/my?companyId&language` answers {employmentId, companyId, asOf (the server's time of the answer), recorded, why `off`|`not_assigned`|`not_answered`|`declined`|`withdrawn`|null, assigned, assignedUntil (last day), notice {versionNo, language, title, body, whoSees {en, ur}, publishedAt}, viewers [{role, reach, periods, route, times, text {en, ur}}], decision, decidedAt, rules, session {sessionId, openedAt, mustCloseAt, thisPhone}}. **Record only when `session.thisPhone` is true** (the session belongs to the phone that checked in), for `mustCloseAt - asOf` and no longer, counted on a clock the person cannot set (R-2264, R-2270). Show the notice when `why` is `not_answered`, **always with `whoSees` in the person's language directly under the body (line breaks kept)**: it names the roles that can see the trail and is part of what is accepted (R-1949). `viewers` is the same by the rules in force now, for the trail page. `session` is null whenever nothing may be taken now, also while one is still open: stop then. Ask again at every start of the app and before every check-in.
- **The answer:** `POST /api/hrm/trails/my/decision` {companyId, versionNo, language, decision `accepted`|`declined`|`withdrawn`}: online only, no mobile command. 409 `errors.hrm.trail.notice.not_current` carries the current `versionNo`: load and show it. After `withdrawn` stop at once and delete every point still on the phone.
- **Rules** (`rules`): sampleIntervalMinutes, minMovementM, accuracyCeilingM, maxPointsPerDay, maxMinutesPerDay, retentionDays, batteryFloorPercent (null: none), pauseAllowed, pausesPerDay, pauseMaxMinutes. While a session runs they are the session's own, whatever the company changes meanwhile.
- **A session starts only in the answer to a check-in** (section 10, `POST /api/hrm/attendance/mobile-punches`, direction `in`): `trail` {sessionId, openedAt, mustCloseAt, closedAt}. No `trail`: record nothing. A check-in made offline has no session until it is answered: points taken before that are not kept, and a check-in from a time the company did not record gets none. Stop at `mustCloseAt` whatever happens, at check-out, sign-out, wipe, and when the permission is taken away.
- **Sending:** mobile command `hrm.trail.points`, `POST /api/hrm/trails/points` {companyId, sessionId, points [{at, latitude, longitude, accuracyM, mock}] (≤ 500), gaps [{kind, from, to}] (≤ 100)} with `Idempotency-Key`, `X-Device-Time` and, when queued, `X-Captured-At`; the times in the body are the phone's own clock, the server takes its difference out. A batch may be queued offline (R-2270; a row of `mobile/tests/offline/matrix.json`); `companyId` may be left out. Send what is left before the check-out is forgotten: points of a closed session are taken as long as they lie inside it.
- **Gap kinds:** `pause` (the person's own, never shown as such to the manager), `no_signal`, `permission_off` (ends the session at `from`), `location_off`, `battery`, `device_off`, `app_stopped`. Report a gap; never fill one.
- **Answer 200:** the receipt and `trail` {sessionId, stored, refused {reason: count}, open, mustCloseAt, closedAt, closeReason}. Refused points are final: delete them. **Each point is judged by its own time (R-2150):** what was captured while the company did not record, or between wider rules and the person's new yes, is refused also when it arrives later. Reasons: `future`, `outside_session`, `off`, `not_allowed`, `break`, `pause`, `expired`, `accuracy`, `duplicate`, `too_soon`, `daily_limit`, `not_moved`, `pause_not_allowed`. `open` false: stop.
- **Answer 409 with a receipt:** `errors.hrm.trail.off` (the company does not record now) or `errors.hrm.trail.no_consent`: stop and delete what is held. 409 `errors.hrm.trail.session_unknown`: not this person's or phone's session: the same. **404 on any of these routes while a session runs (the licence is gone): the same as `errors.hrm.trail.off`: stop and delete what is held; never keep it for when the licence returns (R-2150).** 400 `errors.hrm.trail.batch_invalid` or `batch_too_large`: a fault of the app; no value is repeated in the answer.
- **The person's own trail:** `GET /api/hrm/trails/my/day?companyId&date` {sessions [{openedAt, closedAt, closeReason, pointsCount, refusedCount, points, gaps}], map}: at once, also while it runs. Hold the secure window; keep nothing of it on the phone.
- **How the app does it (S1.81e).** Native module `mobile/apps/app/modules/erp-trail`: `TrailRecorder.kt` holds the rules (no Android in it; checked on the JVM by `checks/`, run by `scripts/build-android.mjs`), `TrailService.kt` the visible foreground service, `TrailBox` the sealed file. App `apps/app/src/trails/`: `controller.ts` is the only caller of `begin`. **Order of a synchronisation (R-2275, R-2276): a withdrawal the server has not heard, then the queue, then `GET my`, then what the service holds, in batches of one session.** The phone begins nothing while a check-out of its own is unsent, or no later check-in was taken, whatever `GET my` says; a refusal only for coming late (`errors.sync.*`, `errors.hrm.location.offline_not_allowed`) does not undo the check-out. `session: null` with a `why` does not mean that the session is over: it is hidden while a new notice waits or the company is switched off, and comes back (contract scenario `trail_late_check_out_is_refused_and_a_hidden_session_comes_back`). 400, 401, 426, `errors.iam.device.blocked` and `.not_licensed` stop the recording and keep what is held; 403 and 404 delete it; `errors.tenant.*`, `errors.licence.*`, 429, 5xx and no connection change nothing. An owed withdrawal and an own check-out stand in the secure store under `erp.trail.notes` by person and outlive the sign-out (a wipe keeps only the withdrawal); the last answer of `GET my` stands in the encrypted store for the page without a connection (R-2277). Client `packages/api-client/src/trails.ts`.
- No position, session or gap may go into a push, a log or a crash report.

## 23. An approver's question and the requester's answer (S1.71d, CR-226; FR-KRN-WFL-07)
Online only, existing addresses: `GET /api/wf/my-requests?openQuestion=true` (the person's requests with `questions[]`; the app also filters, so a server without the parameter works),
`POST /api/wf/instances/{id}/answer` {`answer`} (one answer goes to every waiting approver; 409 `errors.workflow.no_question`, `request_not_running`), `GET /api/wf/instances/{id}`
(`history[]` events `info_requested` `details.question` and `info_answered` `details.answer`; read after a lost reply), and for the person who decides
`POST /api/wf/tasks/{id}/ask` {`question`}, offered when the task's `context.actions` has `ask` (409 `errors.workflow.info_pending`). Link `/sent-requests/<id>` opens the answer page.
