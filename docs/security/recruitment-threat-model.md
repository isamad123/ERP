# Recruitment threat model: the public careers surface (slice S1.66a)

Scope: the anonymous endpoints under `/api/public/careers` and the pages `/careers`, `/careers/:publicId` and `/careers/account` (slice S1.66 Build items 3 to 5, "Rules and checks"),
and the staff reads of what candidates send. It is the first unauthenticated entry to a customer's data besides sign-in. Rulings R-690 to R-709 (`docs/registers/risks-and-changes.md`).
The fresh review is `docs/reviews/S1.66-review.md`.

## Assets
Candidate personal data (names, e-mail, phone, city, the sealed national identifier, answers, resume files), the customer's postings before they are published, the customer's other data
(nothing of it is reachable from these endpoints), the customer's e-mail reputation (codes and confirmations are sent from its relay), and the database's capacity.

## Who might attack
An anonymous person or script on the internet; another customer's user trying to reach this customer; a candidate trying to reach another candidate's application; a staff user with
less access than they want.

## Threats and what stops them

| Threat | Control | Test |
|---|---|---|
| **Customer confusion** (reading or writing another customer's data) | The customer comes from the host name only (D-02); no endpoint reads a customer, company or user id from input, only the posting's public id. Every endpoint is in the reviewed `CareersPublic` list and probed by `CareersProbe` from another customer's host. | `TenantIsolationSuiteTests` (CareersPublic cases), `CareersProbe` |
| **Posting enumeration** (finding drafts, internal or closed postings, or customers) | The public id is 128 random bits. An unknown, draft, closed, expired or internal posting, a closed page and an unlicensed customer give the same 404 and body. | `FR_HRM_REC_03_every_posting_the_page_does_not_show_answers_the_same_not_found` |
| **Stored XSS** in a posting description | `RichText.Sanitize` (allow-list of tags, no attributes but a safe `href`, script and style content dropped) on every write and every public output; the page renders through a second allow-list into React elements, never raw HTML; CSP unchanged (no inline script). | Unit tests of the sanitiser, `RecruitmentTests` (architecture), `CareersTests` sanitising case, `recruitment.test.tsx` |
| **XSS through candidate fields shown to staff** | Candidate names, answers and file names are text: React escapes them; file names are reduced to safe characters (`ResumeFiles.SafeName`); downloads go through the kernel file service with its content type and `Content-Disposition: attachment`, and the staff screen saves a candidate's file, never opens it in the application's origin (review S1.66 L6). | `CareersTests` (file name), web tests |
| **CSRF on the candidate account** | No cookie: the session is a keyed token in the header `X-Candidate-Session`, held in the page's memory only; requests are sent with `credentials: 'omit'`. Another site cannot add the header. | `recruitment.test.tsx` (no storage, no cookie), `careers.spec.ts` |
| **E-mail enumeration** | A code request answers 202 `{received:true}` for every address, known or not, and writes a code row for an unknown address too (never e-mailed), so the hourly limit answers 429 at the sixth request alike; wrong sign-in codes are counted per address, account or not, and the limit answers the same 400 as a wrong code (review S1.66 M1). | `CareersTests` (known and unknown address, six calls each, identical answers) |
| **Brute force of codes** | 6 random digits, 15 minutes, 5 attempts per code taken in one statement before the comparison (parallel guesses cannot exceed it), at most 5 codes an hour per address; 5 wrong sign-in codes refuse the address for the rest of the quarter hour, without locking the account or ending its open session (so nobody can keep a candidate out); every call counts against the per-address (IPv6 by /64) and per-customer windows. | `CareersTests` (address lock, session goes on), unit tests |
| **Replay** | A code is consumed on use; a form token is bound to its form and valid 3 s to 2 h; a session expires after 30 minutes and sign-out raises the epoch, ending all sessions. Offer acceptance links are part c. | `CareersTests`, unit tests of the token formats |
| **Bots and floods** | Signed, time-limited form token (no third-party captcha), honeypot field `website` (a filled one gets the normal answer and nothing is stored), per-address and per-customer calls per minute (`hrm.public_rate_windows`, keyed hashes, 429 with `Retry-After`), payload caps (JSON 16 KB; an application at most 6 × the upload limit + 64 KB, 6 files, data 64 KB), the switch, the limits and the posting checked before the body is read (review S1.66 M2), the abuse switch `hrm.rec.careers_enabled`. The form token slows scripts; it does not stop them. Residual risk R-706. | `CareersTests` (honeypot, rate limit, switch) |
| **Content-type confusion and malware in uploads** | Only pdf, doc and docx, checked by name and first bytes (the sent content type is ignored); size limit setting; stored as sensitive; scanned before anyone can read it; an infected file is destroyed and the application refused (a file the scanner could only check later stays quarantined, R-701); staff downloads are attachments with `nosniff`. No file is parsed in part a. | `CareersTests` (infected, disguised, oversized) |
| **Stored before consent** | The application, candidate, answers and files are stored only after the e-mailed code checks and with consent to the notice version in force; a stale notice version is refused. | `CareersTests` (first case) |
| **Personal data in logs and e-mails** | Services log no personal value; the address is stored only as a keyed hash; the confirmation e-mail names only the posting title; the code e-mail only the code. | `CareersTests` (confirmation text) |
| **Over-reading by staff** | Staff reads go through `CandidateService` (no generated API, R-690): permission, company and requisition scope, field security on personal and restricted classes decided per application by the roles whose scope covers it (review S1.66 M3), the access log; the national identifier is sealed and only revealed by `hrm.candidates.reveal_id`, logged, and behind the phone device gate (review S1.66 M4). The four masked baseline roles of R-534 get no candidate permission. | `RecruitmentTests`, `HrmProbe` recruitment cases |
| **Caching of personal pages** | Only the posting list and a posting are `public, max-age=60`; every other answer is `no-store`. | `CareersTests` (headers) |
| **Approval abuse** | Requisition approval: nobody approves their own request (creator, hiring manager and recruiter are subjects, FR-XM-32); no auto-approval (FR-XM-30). | Workflow tests, `RecruitmentTests` |

## Part c additions (slice S1.66c; CR-160, R-1170 to R-1189): the offer page, the candidate's own data
New anonymous endpoints (all on the reviewed list `EndpointInventory.CareersPublic`, all through the careers gate, none reads a customer, company or user id): `GET /offers/{token}`, `POST /offers/{token}/code`,
`POST /offers/{token}/decision`, and with a candidate session `POST /me/reference-consent`, `GET /me/data`, `POST /me/erasure`.

| Threat | Control | Test |
|---|---|---|
| **Guessing an offer link** | The token is 128 random bits (32 hexadecimal characters), stored only as a keyed hash (`hrm.offers.token_hash`, never the token); a malformed or unknown token answers the same "not found" as an ended one; asking for a code on any token answers 202 whether or not the link is good, and sends nothing for a bad one. | `OfferTests`, `CareersProbe` |
| **Replay of an acceptance** | The link answers once: the hash is cleared in the transaction that records the answer (the offer row is locked first), and the code is spent in the same transaction; a second try finds nothing. A replaced, withdrawn or expired offer clears its hash too. | `OfferTests` (answers once, new version ends the link) |
| **Acceptance by someone who has only the link** (a forwarded e-mail) | The answer needs a six-digit code e-mailed to the candidate's own address on file (the caller never names the address), five tries per code (taken in one statement before the comparison), five codes an hour, plus the typed word of consent; the honeypot field gets the normal refusal. | `OfferTests` (wrong codes, words, honeypot) |
| **Acceptance of a changed offer** | The offer's terms and lines are fixed once sent (database rule `ck_offers_rules`, `ck_offer_lines_rules`); a change is a new version and ends the old link; the SHA-256 of the canonical text and lines is stored when it is sent and again in the evidence of the acceptance. | `OfferTests` (database refusals) |
| **Acceptance after the date** | The date is checked on the page, in the decision and by the hourly job; an expired offer answers 410 and is marked expired. | `OfferTests` (expired) |
| **Personal data in the evidence** | The caller's address is stored in the evidence (restricted class, masked in test copies, cleared by erasure); no cookie, no storage; nothing is logged. | masking and erasure tests |
| **Reading another candidate's offer or data** | An offer is found by its token only; `/me/data` and `/me/erasure` act on the candidate of the session (a keyed token with an epoch), and another customer's host answers "not found" or 401 (cross-customer probe). | `CareersProbe` |
| **Erasure used to destroy evidence** | Refused while an offer is open or accepted and not hired, and after a hire; refused while any file of the candidate is under legal hold; consents and scores are kept; the change log's values for the candidate are made unreadable by destroying the subject key, not deleted (the chain still verifies). | `RetentionTests` |
| **Denial of service through erasure** | A candidate can only erase themself after a code-checked sign-in; the staff endpoint needs `hrm.candidates.erase`. | `RetentionTests` |

## Residual risks
R-1186 (the stage history's free-text reason is append-only and is kept after anonymisation), R-1185 (no browser tests of the new pages yet), R-1187 (compensation after a hire is a second step).
R-706 (database cost of public traffic). R-702 is closed by part c: retention and erasure exist (R-1175); the privacy notice may now promise removal as the settings `hrm.rec.retention_days_after_close` and `hrm.rec.pool_default_months` say.
