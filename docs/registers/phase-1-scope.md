# Phase 1 release scope (approved 15 November 2026)

## Release split (D-48, D-49 and scope reductions of 15 November 2026)

The `release` column in `requirements.csv` is authoritative. Status: **approved by the product owner on 15 November 2026** (D-34).
The table shows that day. Since then 1.0, 1.1 and 1.2 are one Release 1 (R-1990), and what is called "Later" below is Release 1.3 (R-2503).

| Source | 1.0 | 1.1 | Later | Not planned |
| --- | --- | --- | --- | --- |
| Kernel | 82 | 57 | 92 | 5 |
| Admin console | 67 | 33 | 75 | 0 |
| HRMIS | 211 | 396 | 64 | 4 |
| Cross-module rules | 8 | 0 | 24 | 0 |
| **Total** | **368** | **486** | **255** | **9** |

Admin console counts corrected by CR-052: FR-ADM-ORG-05 and FR-ADM-SEC-09 moved from 1.0 to 1.1 during the data
design check (15 November 2026, "for consistency with TEN-12 / ORG-05"); the csv was changed but this table was not.
CR-082 (2026-11-22): FR-HRM-PAY-35 moved from 1.0 to 1.1 (parallel-run tool).

## Totals

| Source | R | L | X | R? |
| --- | --- | --- | --- | --- |
| Kernel (spec 02) | 137 | 94 | 5 | 0 |
| Admin console (spec 04) | 101 | 74 | 0 | 0 |
| HRMIS (spec 06a v0.3.1) | 350 | 314 | 4 | 7 |
| Cross-module rules (spec 16) | 8 | 24 | 0 | 0 |
| **Total** | **596** | **506** | **9** | **7** |

## By area

| Source | Area | R | L | X | R? |
| --- | --- | --- | --- | --- | --- |
| 06a | POL | 6 | 1 | 0 | 0 |
| 06a | EMP | 17 | 2 | 0 | 0 |
| 06a | POS | 9 | 0 | 0 | 0 |
| 06a | DOC | 8 | 0 | 0 | 0 |
| 06a | ATT | 24 | 56 | 2 | 0 |
| 06a | TFA | 0 | 69 | 1 | 0 |
| 06a | LVE | 17 | 0 | 0 | 0 |
| 06a | ONB | 12 | 2 | 0 | 0 |
| 06a | SSP | 13 | 1 | 0 | 0 |
| 06a | MOB | 51 | 17 | 0 | 0 |
| 06a | WSP | 0 | 28 | 0 | 0 |
| 06a | NTF | 13 | 3 | 0 | 0 |
| 06a | OFF | 15 | 1 | 0 | 0 |
| 06a | MSEC | 12 | 6 | 1 | 0 |
| 06a | MUX | 10 | 3 | 0 | 0 |
| 06a | API | 13 | 1 | 0 | 0 |
| 06a | RPT | 6 | 4 | 0 | 0 |
| 06a | PAY | 40 | 0 | 0 | 0 |
| 06a | LON | 6 | 1 | 0 | 0 |
| 06a | EXP | 8 | 0 | 0 | 0 |
| 06a | CMP | 0 | 0 | 0 | 7 |
| 06a | CPL | 5 | 0 | 0 | 0 |
| 06a | REC | 0 | 15 | 0 | 0 |
| 06a | PRF | 0 | 11 | 0 | 0 |
| 06a | LND | 0 | 10 | 0 | 0 |
| 06a | ERL | 0 | 8 | 0 | 0 |
| 06a | AST | 0 | 6 | 0 | 0 |
| 06a | WFP | 0 | 3 | 0 | 0 |
| 06a | KSA | 0 | 13 | 0 | 0 |
| 06a | USD | 0 | 5 | 0 | 0 |
| 06a | USL | 0 | 6 | 0 | 0 |
| 06a | USP | 0 | 8 | 0 | 0 |
| 06a | USB | 0 | 7 | 0 | 0 |
| 06a | USC | 0 | 7 | 0 | 0 |
| 06a | USS | 0 | 5 | 0 | 0 |
| 06a | ANA | 0 | 4 | 0 | 0 |
| 06a | AIA | 0 | 6 | 0 | 0 |
| 06a | EXT | 0 | 1 | 0 | 0 |
| 06a | DAT | 7 | 0 | 0 | 0 |
| 06a | ROL | 6 | 0 | 0 | 0 |
| 06a | PRV | 11 | 3 | 0 | 0 |
| 06a | ROA | 3 | 1 | 0 | 0 |
| 06a | GHR | 16 | 0 | 0 | 0 |
| 06a | NFR | 22 | 0 | 0 | 0 |
| 02 | TEN | 11 | 1 | 5 | 0 |
| 02 | ORG | 7 | 1 | 0 | 0 |
| 02 | IAM | 13 | 3 | 0 | 0 |
| 02 | SET | 6 | 0 | 0 | 0 |
| 02 | AUD | 7 | 0 | 0 | 0 |
| 02 | NUM | 5 | 1 | 0 | 0 |
| 02 | PTY | 0 | 9 | 0 | 0 |
| 02 | CAT | 0 | 9 | 0 | 0 |
| 02 | TAX | 0 | 7 | 0 | 0 |
| 02 | LOC | 8 | 0 | 0 | 0 |
| 02 | MET | 6 | 7 | 0 | 0 |
| 02 | WFL | 11 | 2 | 0 | 0 |
| 02 | RUL | 0 | 9 | 0 | 0 |
| 02 | NTF | 7 | 1 | 0 | 0 |
| 02 | DOC | 11 | 2 | 0 | 0 |
| 02 | INT | 12 | 0 | 0 | 0 |
| 02 | JOB | 6 | 0 | 0 | 0 |
| 02 | ENT | 11 | 0 | 0 | 0 |
| 02 | CFG | 4 | 3 | 0 | 0 |
| 02 | AIG | 0 | 12 | 0 | 0 |
| 02 | PRT | 0 | 10 | 0 | 0 |
| 02 | SYN | 11 | 1 | 0 | 0 |
| 02 | SRC | 0 | 8 | 0 | 0 |
| 02 | COL | 0 | 7 | 0 | 0 |
| 02 | GEO | 1 | 1 | 0 | 0 |
| 04 | NAV | 7 | 1 | 0 | 0 |
| 04 | ONB | 4 | 2 | 0 | 0 |
| 04 | USR | 13 | 5 | 0 | 0 |
| 04 | ROL | 11 | 1 | 0 | 0 |
| 04 | SEC | 9 | 0 | 0 | 0 |
| 04 | ORG | 7 | 0 | 0 | 0 |
| 04 | STU | 2 | 31 | 0 | 0 |
| 04 | SET | 7 | 2 | 0 | 0 |
| 04 | LOC | 5 | 1 | 0 | 0 |
| 04 | INT | 3 | 4 | 0 | 0 |
| 04 | DAT | 4 | 5 | 0 | 0 |
| 04 | OPS | 8 | 3 | 0 | 0 |
| 04 | PKG | 2 | 4 | 0 | 0 |
| 04 | AIC | 0 | 7 | 0 | 0 |
| 04 | PLT | 11 | 1 | 0 | 0 |
| 04 | UXA | 8 | 0 | 0 | 0 |
| 04 | EXT | 0 | 7 | 0 | 0 |
| 16 | XM | 8 | 24 | 0 | 0 |

## Rules used

- HRMIS areas in Phase 1 (D-42): POL, EMP, POS, DOC, ATT-01 to ATT-26 (including one circular office fence), LVE, ONB, SSP, RPT basic, PAY, LON, EXP, CPL, the Android M1 groups (MOB, NTF, OFF, MSEC, MUX, API), ROL, DAT, PRV, ROA, and all GHR and NFR items. Must-have items in these areas are R; Should and Could items are L; Won't-have items are X.
- Inside Phase 1 areas, items that depend on field tasks, maps, polygon fences, helpdesk, recruitment, learning, executive workspaces, device risk signals or iOS are L.
- HRMIS areas after Phase 1: TFA, WSP, full geo-attendance (ATT-27 onward), REC, PRF, LND, ERL, AST, WFP, KSA, US, ANA, AIA, EXT.
- Kernel: the minimum kernel of D-42 is R; parties, catalog and kernel tax are L (Phase 2); rules engine, AI gateway, portal, search, collaboration, metadata designer and configuration packages are L; pooled-tenancy requirements TEN-13 to TEN-17 are X (D-47).
- Admin console: user, role, security, organization, settings, localization, operations, platform console and admin experience essentials are R; the configuration studio (except custom fields), AI controls and extensions are L.
- Cross-module rules: FR-XM-05, 06, 26 to 30 and 32 are R; the rest need Finance or later modules.

The tagging was done by rule and then spot-checked by hand; individual tags can be changed by any reviewer before approval.

CR-088 Q2 (2026-11-22): the selfie and geo-fence validation parts of FR-HRM-ATT-01 move to release 1.1 with geo-attendance; the requirement stays tagged 1.0 for web, kiosk, QR and biometric-device capture.
