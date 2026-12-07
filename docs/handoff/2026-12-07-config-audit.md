# Configuration audit: can everything be changed from the web front end? (CR-131, R-580)

Session `claude/r10-config-audit`, Sonnet 5.5. Ruling recorded as R-580 (product owner, 2026-12-07, ruling 5: "everything must be configurable and editable from the frontend, not code").
Method: read the screens, API clients, endpoints, permissions and tests of each item. Nothing below was changed unless it is marked **built**.

## Result in plain words

Four of the five items can already be changed by a person with the right role, from a screen, without code or SQL. Two things cannot, and one small thing was missing and is now built:

| # | Gap | Status |
|---|-----|--------|
| G1 | The pack manager did not show which objects of an installed pack carry a validation record. | **Built** (this branch) |
| G2 | Return and tax-certificate **template objects** (kind `return` / `certificate`) have no screen and no customer write endpoint; they arrive only inside a pack. | Not built: needs a ruling |
| G3 | A bank's **reply layout** (how to read the bank's answer file) is typed in again for every import; it cannot be saved per bank. | Not built: needs a data design change |
| G4 | Building, signing and publishing a **pack** (where a professional's validation record enters) is an operator command line, not a screen. The customer's side (install, upgrade, review, validation gate) is fully on screen. | Not built: vendor-side, needs a ruling |

## Evidence per item

### 1. Returns and tax certificates (R-560, R-191)
| Part | Screen | Endpoint | Permission | Test |
|---|---|---|---|---|
| Layout of the printed return or certificate (a document template, kinds `certificate`, `report`) | `/settings/document-templates` (`admin/doctemplates*.tsx`, kinds listed in `api/templates.ts`) | `/api/doc/templates*` | `doc.templates.*` | `admin/doctemplates.test.tsx`, `Documents` integration tests |
| Generate a return, bulk tax certificates, an employee's own certificate | `/payroll/compliance` tabs Returns and Tax certificates; `/me/tax` | `ReturnEndpoints.cs` under `/api/hrm/compliance/returns`, `/tax-certificates` | `ReturnPermissions` | `Compliance/ReturnTests.cs`, `compliance-returns.test.tsx` |
| Pick which template to use | the same Returns tab (select of active templates) | `GET /api/hrm/compliance/templates?kind=return` | `hrm.statutory_return_templates.read` | `ReturnTests.cs` |
| **Return template object** (code, authority, file type, `layout.documentTemplate`, `fieldSources`) | **none** | create, change and retire accept **registers only** (`ReturnTemplateService.cs`: kind other than `register` is refused with `KindInvalid`); the object is loaded by the pack type `statutory_return_template` | `hrm.statutory_return_templates.create|update|delete` (exist, apply to registers) | `Packs/ReturnTemplatePackTests.cs` |
| Register templates (muster roll, wage register) and their columns | `/payroll/compliance` Registers tab (`compliance-registers.tsx`) | `/api/hrm/compliance/templates` | as above | `Compliance/RegisterTests.cs` |

**G2 (not built, ruling needed).** Ruling (1) says each official layout arrives as a validated signed pack, and R-550 and R-560 say a layout is loaded as pack data, never typed in by the customer. A customer-side editor for return objects would let a customer create an unvalidated layout beside the pack route, so the validation gate (`cfg.packs.require_validation`) would not cover it. That reads as a change to R-550/R-560, so I did not build it. Recommendation if the product owner wants it anyway: a read-only list of the loaded return and certificate template objects with their source (pack or customer), version and validation record, plus an editor limited to a customer's own copy of a pack object (the installer already keeps customer changes), and the same second-person approval as pack changes. Say "yes, G2" and the coordinator can schedule it.

### 2. Pack validation and its setting
| Part | Screen | Endpoint | Permission | Test |
|---|---|---|---|---|
| Turn the gate on or off (`cfg.packs.require_validation`, default off; a change waits for a second person) | `/settings` (generic settings centre) | `PUT /api/cfg/settings/cfg.packs.require_validation` | `cfg.setting_values.update` | `Packs/PackTests.cs` `R_460_S1_54d_...` |
| See what an install or upgrade would add, and how many objects are unvalidated | `/payroll/compliance` Pack releases tab; pack manager `/settings/packs` | `GET /api/cfg/packs/{id}/impact` | `cfg.installed_packs.read` | `PackTests.cs`, `compliance.test.tsx` |
| Install, upgrade, approve a held change, take the pack value | `/settings/packs` (`admin/packs.tsx`) | `/api/cfg/packs/install|upgrade|items/{id}/take-pack-value` | `cfg.installed_packs.*`, pack approval | `PackTests.cs`, `PackReviewTests.cs`, `packs.test.tsx` |
| **See each object's validation record (reviewer, qualification, date, source)** | `/settings/packs` object table, new column "Validation" | `GET /api/cfg/packs/{id}/items` now carries `validation` | `cfg.installed_packs.read` | `PackTests.cs` (R-580 assertion), `packs.test.tsx` (R-580) |

**G1 built.** `PackItemView` got a trailing optional `Validation` member (additive; nothing else changed), the object list shows "Validated" with the record, or "Not validated", English and Urdu.
**G4 (not built).** The record lives inside the signed pack by design (R-511), so a professional's check becomes a record only when the vendor publishes a pack version that carries it. Publishing is `pack build|sign|publish` (`docs/runbooks/tenant-operations.md`). There is no platform-console screen for it. Adding one is a change to the platform console scope (S1.17), so it is listed for a ruling, not built. For the first customer the operator command is enough: it is the vendor's own staff, not the customer.

### 3. Bank file and reply layouts (R-177, R-178)
| Part | Screen | Endpoint | Permission | Test |
|---|---|---|---|---|
| Bank **file** layout (document template kind `bank_file`, entity `hrm.payment_batches`, Scriban text, csv or fixed width, field list and preview) | `/settings/document-templates` (new, edit, versions, publish, preview) | `/api/doc/templates*` | `doc.templates.*` | `doctemplates.test.tsx`, `Payments` tests (`PaymentRig`, TEST fixed-width layout) |
| The company's bank accounts, batches, download, validation | `/payroll/runs/:id/payments` | `PaymentEndpoints.cs` | `hrm.payment_batches.*`, `hrm.pay.bankfile.download` | `Payments/*`, `payments.test.tsx` |
| Bank **reply** layout (delimiter, header, reference, status, paid and failed words, bank reference, reason, date and format) | same page, "Use my own layout" in the reply part | `POST /api/hrm/payment-batches/{id}/status-import` takes the mapping in the request | `hrm.pay.payment_status.import` | `Payments` tests, `payments.test.tsx` |

**G3 (not built).** The reply layout is editable on screen, but it is typed again for each import and is not stored per bank. Storing it needs a new table (or a column on the company bank account), which is a change to the approved data design (D-35), so I did not build it. For a small pilot batch this is workable (one layout, a few imports); the brief asks the bank contact for the layout so staff can type it once. Recommendation: after the pilot, a change request adds `hrm.payment_reply_layouts` (company bank account, name, mapping), expand-only, with a select in the reply part.

### 4. Pakistan statutory values and their "confirm" flags (R-460)
| Part | Screen | Endpoint | Permission | Test |
|---|---|---|---|---|
| Slab, surcharge, minimum wage, EOBI and social security tables, their rows and descriptions (where "confirm" is written) | `/payroll/tax` tab Tables (new version with rows, English and Urdu description; a version in force is fixed, a correction is a new version from a later date) | `GET/POST /api/hrm/pay/tax/tables` (held for a second person) | `hrm.statutory_tables.read|create` | `Packs/PakistanStatutoryPackTests.cs`, `tax.test.tsx`, `StatutoryTablePackTests.cs` |
| Tax rule, contribution schemes, gratuity, company funds as policies (versions, assignments) | `/hr/policies/*` | `/api/hrm/policies*` | `hrm.policies.*` | `Policies` tests, `PakistanStatutoryPackTests.cs` |
| Preview a new table or rule over a calculated run before using it | `/payroll/tax` tab Preview; `/payroll/contributions` | `/api/hrm/pay/tax/preview`, `/pay/contributions/preview` | `hrm.pay.tax.preview` | `TaxCalculatorTests.cs`, `ContributionTests.cs` |
| Worked-example check of the values | the worked examples of `PakistanStatutoryPackTests.cs` are the starting point for the professional's 5 to 10 examples | | | |

No gap. Note for the professional: a "confirm" is plain text in a table description, so clearing it means a new table version with the corrected description. The Tables tab does not filter by the word "confirm"; the professional's list (`docs/handoff/2026-12-02-S1.54a.md`, section "UNSURE cells loaded with confirm") names every one.

### 5. Urdu texts (S1.19c, R-517, R-522, R-062)
| Part | Screen | Endpoint | Permission | Test |
|---|---|---|---|---|
| The customer's own wording of every shipped web, server and label text, English and Urdu, with "reviewed on" date, export and import of a sheet | `/settings/languages` tab "Our wording" | `/api/cfg/texts*` | `cfg.text_overrides.read|update|approve` | `Texts/*`, `language-texts.test.tsx`, `e2e/language-texts.spec.ts` |
| Printed payslip and letters in Urdu (document templates per language) | `/settings/document-templates` (one template per code and language) | `/api/doc/templates*` | `doc.templates.*` | `Documents/UrduDocumentTests.cs`, `Payslips` tests |
| Notification texts in Urdu | `/settings/notification-texts` | `/api/ntf/*` | notification permissions | `Notifications` tests |

No gap. The shipped catalogue itself (`ur.json`) stays vendor-side and is corrected by the round trip `tools/i18n-review` (reviewer sheet, never by hand).

## Built in this change
G1 only (about 40 lines): `PackItemView.Validation`, `PackManager.ItemsAsync`, the object table column, two Urdu and English texts, one integration assertion and one web test. No migration, no new endpoint (the items endpoint already existed and its tenant-isolation probe is unchanged), no decision, contract version, data design or FR-XM rule changed.

## Needs a ruling from the product owner
1. G2: customer-side editing of return and certificate template objects, or keep pack-only (recommended: keep pack-only for 1.0, add the read-only list).
2. G3: a saved reply layout per bank account (a data design change; recommended after the pilot batch).
3. G4: pack publishing screen in the platform console (recommended: no, the operator command suffices for the first customer).
