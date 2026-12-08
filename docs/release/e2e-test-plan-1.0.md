# Release 1.0 end-to-end test: plan and running results

Branch `claude/release-1-0-e2e-testing-asq2z9`, commit base `531a519`. Results are added as each phase finishes.

## Phases
0 baseline gates; 1 requirements traceability; 2 install from the release package; 3 cross-module browser journeys (10); 4 cross-cutting checks (isolation, access matrix, immutability, accessibility, 2,000-employee load, resilience); 5 product-owner acceptance script; 6 defects and exit report.

## Phase 0: baseline gates (clean build of `531a519`)
| Gate | Result |
| --- | --- |
| `dotnet build Erp.sln` (warnings are errors) | pass, 0 warnings, 0 errors |
| Generator drift (`CodeGen generate`) | pass, 0 files changed |
| Unit tests | 1,634 passed, 0 failed |
| Architecture tests | 30 passed, 0 failed |
| Licence gate (NuGet, npm) | pass; 75 and 392 packages, 0 refused |
| i18n gate | pass; 15,041 texts, Urdu present for all; 3 glossary warnings (`تنخواہ رن` vs glossary `پے رن`) |
| CI shard-list checks (e2e, integration) | pass |
| Web lint, types, unit (1,359), contrast, `build:e2e` | pass |
| Secret scan (gitleaks) | not run: tool not installed in this container |
| Integration tests (4 shards, 4 PostgreSQL servers, includes invariants 3, 5, 6, 8, 9, 10) | 2,053 run: 179 + 152 + 416 + 1,306; 2,050 passed first time, 3 reruns below all pass |
| Tenant isolation (6 shards) | 1,238 endpoint cases passed (142, 172, 149, 449, 249, 77), 0 failed |
| Browser tests (5 shards, real Chromium, 41 spec files) | all pass; 1 scenario timed out under load and passes alone |
| Performance and load suites | not in this phase (phase 4) |

Reruns, all explained: (1) `WorkflowS110bReviewFixTests.FR_KRN_WFL_07_review_finding_6` hit a real database deadlock under four-way CPU load and passes alone (it tests deadlock retry; load-sensitive). (2) `PayslipTests.S140b_FR_HRM_PAY_28` failed because QPDF was not installed here (`protector_unavailable`; runbook lists QPDF as a required server tool); passes with it installed. (3) `access.spec.ts` "access console in English and Urdu" exceeded its 3-minute limit while four shards shared four cores and passes alone. No product defect found so far.

Integration note: a first single-server serial run reached 1,805 passed. Its failures were environmental: one test server allows at most 160 customer databases per control-plane cluster, so 27 tests failed with "does not accept new databases" after about 1h40m. CI avoids this by giving each shard its own server. Two earlier failures (`PayCompensationTests.FR_HRM_PAY_02_a…`, `LetterTests.S124b_FR_HRM_DOC_05…`) are count assertions on shared state and must be re-checked in a clean sharded run. The run is repeated with four separate PostgreSQL clusters, one per CI shard.

## Phase 1: requirements traceability (first pass)
`docs/registers/requirements.csv` has 368 requirements for release 1.0 and its `tests` column is empty for all of them. A text search of the test code for each requirement id finds a citing test file for 335; 33 have none (`e2e-traceability-1.0.csv` lists every requirement and its files). A citation is not proof of coverage. The 33 are mostly broad or non-functional statements (NFR-03, 05, 06, 08, 18 to 22; notifications NTF-02 to 05, 08, 14, 16; kernel integration INT-01, 05, 09, 12; data DAT-05, 07; privacy PRV-05, 07, 12; documents DOC-04, 08; SSP-09, 14; ADM-INT-07). Each needs a decision: tested under another name, covered by a later phase, or a real gap.

## Phase 2: release package and install from scratch
Built with `build/release/package.sh --version 1.0.0-e2e` (throw-away signing key, so this proves the signed path, not the vendor's real key). Then `build/release/test/install-test.sh` for each profile on a brand-new PostgreSQL 16 server.

| Check | on-premises | SaaS |
| --- | --- | --- |
| Signature of `SHA256SUMS` checked with openssl before unpacking | Verified OK | Verified OK |
| Archive checksum | OK | OK |
| Every file against `release-manifest.json` | 852 files verified | 852 files verified |
| Install, control plane, platform admin activation, invitation e-mail, customer provisioning | pass | pass |
| Smoke suite (health, unknown host 404, console only on console host, CSP, frames refused, API version header, customer branding and sign-in, data needs sign-in) | 13 of 13 ok | 13 of 13 ok |
| Worker runs the customer's first scheduled jobs | 2 jobs ran | 2 jobs ran |
| Install time | 38 s | 57 s |

Two false starts were mistakes in my own set-up and are not product findings: the service user could not read a work folder under the session's private temp directory, and mail catchers left over from the first attempt held the test ports. Not done here: the "package twice and compare bytes" reproducibility check and the container images (the manual `release.yml` workflow does both on a clean runner).

Observation to rule on (not a defect found by a failing test): `PlatformMailer.SendAsync` returns false without writing any log line when the relay is unset or unreachable (`PlatformMailer.cs` lines 33 to 48). The caller records "link not sent" in the platform audit, so an operator can find it, but a failed relay leaves nothing in the host log.
