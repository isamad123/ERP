# Employee-relations threat model: the public anonymous-report surface (slice S1.72b)

Scope: the anonymous endpoints under `/api/public/relations` (slice S1.72 Build item 10, finding 5) and the staff paths that read and answer what reporters send
(`POST /api/hrm/cases/{id}/reporter-messages`, the case reads of S1.72a). It is the second unauthenticated entry to a customer's data besides sign-in and the careers page
(`docs/security/recruitment-threat-model.md`), and the first whose users must stay unidentifiable. Rulings R-1290 to R-1309 (`docs/registers/risks-and-changes.md`, CR-166).
The fresh review is `docs/reviews/S1.72-review.md`, part b. The page itself (the reporter's screens) is part S1.72e; this part is the API only (R-1290).

## The four endpoints
| Endpoint | What it does | Answers |
|---|---|---|
| `GET /api/public/relations` (`?lang=ur`) | The notice, a fresh form token and the case types that take anonymous reports (id, name, kind, company name). | 200; 404 while closed |
| `POST /api/public/relations/reports` | `{typeId, summary, formToken, website}`: opens a case; answers the follow-up code once. | 202 `{code, status}`; 400 form, text or type; 404 closed; 429 |
| `POST /api/public/relations/reports/status` | `{code}`: the status word, whether a reply is possible, a fresh form token and the words exchanged with the team. | 200; 404 for any code that leads nowhere |
| `POST /api/public/relations/reports/messages` | `{code, text, formToken, website}`: the reporter's answer, added to the case's sealed note chain. | 202; 400; 404; 409 report closed; 429 |

## Assets
The reporter's identity (the thing to protect most: nothing that could name them may exist anywhere), what they report (sealed in the case's summary and note chain), the
case team's questions to them, the customer's other case data (nothing of it is reachable from these endpoints), the customer's database capacity.

## Who might attack
An anonymous person or script on the internet; another customer's user trying to reach this customer's reports; a case team member, an administrator or an operator trying to
find out who reported (by addresses, browsers, times, logs or codes); a person who learned or guessed someone else's code; an insider flooding the team with false reports.

## Threats and what stops them

| Threat | Control | Test |
|---|---|---|
| **Identifying the reporter from stored data** | No address, browser string, account, session, cookie or device is read into any table. The per-address call limit lives only in the serving host's memory for one minute, as a SHA-256 of the customer's code and the address (an IPv6 address by its /64), never written (R-1292). The per-customer limit is a database counter under one fixed key for the whole customer, never one per address. The endpoints carry the kernel metadata `WithheldClientAddressMetadata` (additive), so the request's audit context forgets the address before anything is written: the change log, the access log and the security events of these calls hold no address. The case has no opener (`opened_by` empty, a database check ties it to source `anonymous`), no party and no creator but the system. The last time a code was used is a **date** (`last_checked_on`), never a time, so a visit cannot be matched with an office's door or VPN records. | `AnonymousReportTests` (searches the change log, its values and the security events for the address and the browser string; a staff call from a named address in the same test is recorded, the control that the search would find it), `FR_HRM_ERL_03_the_call_limits_…` (one counter key for the customer) |
| **Identifying the reporter through a signed-in session** | Every call runs as the system whatever token is sent (`http.User` is replaced, `PublicRequestActor`); the token is never read. | `FR_HRM_ERL_03_the_team_writes_to_the_reporter_only_on_an_anonymous_case_and_a_caller_with_a_token_is_still_anonymous` (no opener, no change-log row of the employee, the employee cannot read the case) |
| **Identifying the reporter through what the team sees** | The team reads the case like any other (membership, declaration of no conflict, access log); the status page shows the reporter only the words exchanged with them ("team" or "you"), never who on the team wrote them or any internal note. What the reporter writes can name them; the notice says so (customer text). | `AnonymousReportTests` (internal note never shown, no author) |
| **Customer confusion** | The customer comes from the host name only (D-02); no endpoint reads a customer, company or user id; a type id of another customer, a form token made with another customer's key and another customer's code are refused (400 or 404). Every endpoint is in the reviewed list `EndpointInventory.RelationsPublic` (kind `RelationsPublic`, HR endpoint kind `relations_public`) and probed by `RelationsPublicProbe` from the other customer's host, with and without headers and query naming the first customer. | `TenantIsolationSuiteTests` (RelationsPublic cases), `RelationsPublicProbe` |
| **Guessing or enumerating codes** | A code is 128 random bits (26 Crockford base32 characters in groups of five), shown once, stored only as a keyed hash with the customer's key (purpose `hrm.case_anonymous_reporters.code_hash`, unique); 128 bits make guessing pointless, so no slow hash is needed (R-1293). A malformed, unknown, closed-page or purged code answers the same 404 as the closed page. No reference number is shown that could tie a report to a case number staff see. | `AnonymousReportTests` (wrong code, code typed in lower case without dashes), unit tests of `AnonymousCodes` |
| **Reading or answering someone else's report** | The code is the only key and travels in the body, never in the address, so proxies and server logs never hold it; there is no route that takes it in the path or query. | `FR_HRM_ERL_03_an_invalid_body_…` |
| **Bots and floods** | The switch `hrm.erl.anonymous_reporting_enabled` (off by default) plus both call limits and the English notice must be set or the page answers 404; a signed form token valid from 3 seconds to 2 hours (no cookie, nothing stored, R-700's pattern); honeypot field `website` (a filled one gets the normal answer and a code that leads nowhere, and nothing is stored); calls per address per minute (memory, at most 1,000) and per customer per minute (database, at most 10,000), 429 with `Retry-After`; JSON bodies of at most 16 KB, texts of at most 5,000 characters. The form token slows scripts; it does not stop them (residual risk R-1306). | `AnonymousReportTests` (young token, honeypot, both limits, next minute) |
| **Malware in uploads** | The public page takes text only: no file is accepted, so nothing reaches the scanner or the file store from it (R-1291). The team's files on the case follow S1.72a (sensitive, clean only). | by construction (no multipart route); review |
| **Search engines and referrers** | Every answer is `no-store`, `X-Robots-Tag: noindex, nofollow`, `Referrer-Policy: no-referrer`, `nosniff`. | `AnonymousReportTests` (headers) |
| **A report lost because nobody can take it** | The type's intake must name someone with a current employment who is not conflicted; when nobody can take it, the report is refused (`errors.hrm.relations.unavailable`), never stored unowned (R-1207's rule). | `RelationsPublicProbe` material, review |
| **A party or their manager on the team of an anonymous case** | S1.72a's rule that a party is never a member, and (sensitive cases) S1.72b's refusal of a manager of a party and of anyone who declared a conflict before (R-1298). | `CaseDisciplineTests` |
| **The team writing to a named case as if anonymous** | `reporter-messages` is refused on a case whose source is not `anonymous`. | `FR_HRM_ERL_03_the_team_writes_…` |
| **Reports kept for ever** | A closed or withdrawn anonymous case is purged like any other after `hrm.erl.closed_case_retention_months` (no default; 0 = kept) unless on legal hold; the purge deletes the reporter's code row, so the code then leads nowhere. | `GHR_05_item_12_a_closed_case_is_purged_…` |
| **Over-reading by administrators or support** | S1.72a: membership only, 404 for everyone else (HR administrators included), support grants never reach `/api/hrm/cases`, test copies clear the case tables and `hrm.case_anonymous_reporters`. | S1.72a tests, masking-profile coverage test |

## Residual risks
- R-1306: the form token and the honeypot slow scripts but do not stop a determined flood; the per-customer limit then closes the page for everyone for the rest of the
  minute. A customer that sees abuse switches the page off (`hrm.erl.anonymous_reporting_enabled`).
- What a reporter writes may identify them; the customer's notice must say so (the settings' help text says it too).
- A reverse proxy in front of the API host may keep its own access log of the caller's address. The runbook (`docs/runbooks/employee-relations.md`) asks the operator
  not to log `/api/public/relations` addresses at the proxy; the product cannot enforce it.
- The per-address limit is per host process: with several API hosts a single address gets that many calls per host. The per-customer limit is shared.
