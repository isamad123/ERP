# G21 A PIN at the attendance kiosk, switched on by each company (CR-241, Release 1)

Model: Opus, high effort (class B: a secret of a person). A fresh Opus review before the merge.
Status: APPROVED by the standing ruling (CR-083). Ruled by the product owner in R-3401. Rulings R-3403 to R-3409. Key of the generated files: `S1.89d` (G21).
Requirement (Release 1): FR-HRM-ATT-01 (kiosk mode).
Builds on S1.27a (kiosk), S1.27b (numbers of people), G10 (the attendance pages) and X1 (`Attendance/KioskGuard.cs`, the limit on wrong numbers per screen, R-3331). X1 (#517) is joined into this branch: it is merged first.

## In plain language
Today the shared check-in screen knows a person by their number alone, so anybody who knows a colleague's number can check them in. A company can now switch on a PIN. Each person chooses their own; nobody else, HR included, can read it. A company that does not switch it on sees
no change at all.

## Build
1. **Table `hrm.kiosk_pins`** (one row per employment) and the pure rules `KioskPinRules` (length, easy PINs, changeover).
2. **The kiosk asks for the PIN** while the company's switch is on: `POST /api/hrm/attendance/kiosk/punch` takes `pin`; `GET /api/hrm/attendance/kiosk` tells the screen whether it is needed; `POST /api/hrm/attendance/kiosk/pin` lets a person choose a PIN with a start code from HR.
3. **The person's own page**: a card on *My attendance* (`GET`, `POST /api/hrm/attendance/my-kiosk-pin`).
4. **HR**: a tab "Kiosk PINs" on *Attendance devices*: who has one, who waits, who has none; giving start codes to one person or up to 200 at once (`GET /api/hrm/attendance/kiosk-pins`, `POST /api/hrm/attendance/kiosk-pins/start-codes`).
5. **Settings** `hrm.att.kiosk_pin_enabled` (off), `kiosk_pin_changeover_days` (14), `kiosk_pin_min_length` (6), `kiosk_pin_wrong_limit` (5), `kiosk_pin_pause_minutes` (15).
6. **Copies of the data**: test copies, support, portable export, erasure, change log (R-3409).

### Data (D-35, expand only)
`hrm.kiosk_pins`: `employment_id` (unique), `pin_hash`, `hash_algorithm`, `set_at`, `set_via` (own_page, shared_screen), `start_code_hash`, `start_code_until`, `start_code_by`. No generated address. New permission `hrm.kiosk_pins.manage` (shipped to `hr_admin`). Nothing existing changes.

## Rulings (recommendations, CR-083)
- **R-3403 Who sets it, who resets it.** The person chooses the PIN, on their own page after signing in. HR never sees, chooses or changes a PIN; HR can only end it and hand out a **start code**: eight digits made by the server, shown once, valid for seven days, good for one thing only: choosing a PIN at
  the shared screen. It registers no time. This also serves the many people who use the kiosk because they have no sign-in. Nobody gives a start code to themselves (they use their own page), and no code is taken at a screen signed in as the person who gave it. A person with a sign-in is told when a code was given out and when a PIN was chosen at a shared screen, because whoever holds the code could choose the PIN; neither notice can be muted (R-3827).
  No old PIN is asked on the own page: the sign-in is the stronger proof, and somebody who forgot the PIN needs the page most.
- **R-3404 How it is kept.** A PIN has few possible values, so a slow hash alone would not protect a stolen database. The PIN and the employment are first keyed with the customer's own key (`BlindIndex`), then hashed with Argon2id like passwords. Without the customer's key the stored value cannot be
  tried out, and a row copied to another person does not fit. The start code is random and short-lived and is kept as a keyed hash. PIN and code never stand in a log, an event, a security event, an error, a title, an address or browser storage; on the pages they live in the state of the open form
  only, never in a query or mutation. The field does not invite the browser to save it (`autocomplete="one-time-code"`).
- **R-3405 Length and easy PINs.** Digits only. The company sets the shortest length, 4 to 12, shipped 6; the longest is 12. A longer minimum counts for PINs chosen from then on; earlier ones go on until they are changed (otherwise a setting would shut everybody out at once). Refused: one digit repeated,
  a constant step up or down (also over 9 and 0), a short group repeated (1212, 123123), every digit doubled (112233), the same read backwards (123321), lines of the keypad (147258), one digit and zeros (100000), four digits that read as a year (R-3832), and the person's own kiosk number. A birthday is not checked: the refusal would tell whoever holds a start code a date of birth; the text advises against it.
- **R-3406 Wrong tries.** Two limits. *Per screen* that of X1 (10 in 5 minutes, then the screen stops); a wrong PIN counts there like a wrong number. *Per person and screen*: after 5 wrong PINs within 15 minutes that person's number takes no PIN **on that screen** until the first of them is 15 minutes old. It
  is never a lasting lock: a stranger can hold up a few people on one screen for some minutes, not everybody, and not on other screens. The person gets in again by waiting, at another screen, on their own page (a newly chosen PIN starts afresh) or with a start code. The right PIN clears the person's
  count and takes the person's own slips off the screen's count, never anybody else's; tries for a number that is already stopped do not count for the screen (R-3830), so one forgetful person never stops it. The person is told and a security event is written, once per stop. **One answer for everything that does not fit**: unknown number, somebody who left, wrong PIN, no PIN, a stopped number, a wrong or expired start code: same status, same words, the same work done (a PIN is
  hashed also when there is none to compare). A PIN left out altogether is asked for before anything is looked up.
- **R-3407 Switching on and off.** Switching on starts a **changeover** of 14 days (the company's number, 0 to 90). During it the screen asks everybody who has a PIN for it and still takes the number alone from people who never had one (a start code that ended a PIN does not bring that back, R-3828), and tells each of them after their check-in that they have none yet and the day from
  which it is needed; *My attendance* says the same. From that day the number alone is not enough. Whoever has none by then gets a start code from HR on the spot, or checks in on their own page, with the phone or the QR code. The first day follows from the recorded history of the setting, so nobody types a date and nobody can skip the notice by accident; 0 days is for a company that begins with the
  kiosk. **Switching off works at once** and needs no second person: it returns to the shipped behaviour, and people must be able to register their time. PINs are kept and count again when it is switched on again, which starts a new changeover.
- **R-3408 What HR sees.** For the people whose number works at the kiosk: employee number, kiosk number, and "has a PIN since", "start code until" or "none yet", with the three counts. Never the PIN, its length, or how often it was typed wrong. Reading the list and giving codes is one permission,
  `hrm.kiosk_pins.manage`, asked for each person's record; for people out of reach the answer is "not found", as for nobody. It does not end in `.read`, so the shipped auditor and support do not hold it.
- **R-3409 Copies and the change log.** The table is a secret, treated like passwords. *Test copies*: emptied. *Support grants*: unreachable. *Portable export*: left out as a security table. *Change log*: no value is written there; security events (which also stand in the person's history) say who chose a PIN, who gave a code and when a number was
  stopped. *A person's data*: the copy says that a PIN was set and when; an erasure removes the row with the identity, and so does leaving (R-3834).

## Acceptance
- Off: the kiosk's answers and page are what they are today (test).
- On: every kind of wrong try gives the same status and body; a stopped number answers the same to the right PIN; another screen still takes it.
- PIN and start code are found nowhere: rows, change log, security events, outbox, captured log lines, browser storage, query cache (tests).
- English and Urdu, both directions, keyboard, 360 pixels, axe; pages fed with the server's real answers (R-3441). The start page does not grow; attendance stays within its 135 KB.

## Not in this slice
A PIN on fingerprint devices, choosing the PIN in the phone app (the own page works in the phone's browser), printing slips with a template, noting on a punch whether a PIN was given.
