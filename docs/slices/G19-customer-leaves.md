# G19 A customer who leaves: the full copy with files and forms, closing and deleting
Status: **APPROVED** (CR-083; the recommendations below stand). Change request CR-238, register numbers R-3370 to R-3379.
Release: 1.        Class: **B** (deleting data, keys, what leaves in a copy).        Model: **Opus, high effort**; a fresh Opus review before the merge.
Requirements: FR-ADM-DAT-09, FR-ADM-PLT-11, FR-KRN-TEN-01, FR-KRN-TEN-06, FR-KRN-TEN-09, FR-KRN-TEN-10 (its deletion with waiting time and certificate).
Lines of the gap list: C157, C159 (`docs/release/release-1-gaps.md`, decided by R-3367).
Builds on: S1.74b2 (copy of all data), S1.17b (requests of the console), S1.63b and G31 (test copies, narrow logins), S1.74a2 (move, addresses), S1.11c1 (file store).

## Goal (plain language)
A customer who leaves takes everything with them, the attached files and filled-in forms included. The vendor then closes the customer and, after a waiting time and with two people,
deletes everything that belongs to them, and gives them a certificate that says what was destroyed, what is kept and why.

## Rulings
**R-3370 Files in the copy.** The copy holds the files themselves, every clean version, under `files/`, with an index (record, name, kind, size, SHA-256). Who may take a file is asked of the record it belongs to, as at a
download, for the person who asked for the copy. It fails closed twice: a kind of record nobody decided about stays out, and a record without an owner stays out. Never in a copy: files of employee-relations cases, personal data
copies made for one person, ID card prints (they carry the check code), old exports, imported source files, print jobs and the archives of the change log. The copy names what it lacks, by kind and reason; a file whose content is
missing or damaged in the store is named one by one and never passed over.

**R-3371 Filled-in forms.** They leave with the right to design forms (`hrm.form_definitions.design`, HR), held for everybody, because that right shows all sections on the page too. The answers of performance reviews and of exit
interviews stay out for everybody, as ruled before (R-1742, R-1756).

**R-3372 Two steps, two people each.** Provisioning asks for the **closing** with a reason and a contact at the customer; a platform administrator approves. From then on the customer is locked: sign-in, licence page and the copy of all data.
Nothing is deleted. Later provisioning asks for the **deletion**; another platform administrator approves; only then an administrator starts it by typing the customer's code. Until it is started everything can be taken back: "resume" (two people) opens the customer again.
The approval of a deletion alone deletes nothing. Starting it needs a right of its own, `platform.tenants.delete`, which only platform administrators hold.

**R-3373 The waiting time.** The first possible day of a deletion is the latest of: 30 full days after the closing (a fixed rule of the platform; nobody can shorten it), the legal period for keeping data after the closing, and a day agreed with the customer.
**The legal period is a host setting without a default, `Platform:Offboarding:LegalKeepDays`: while it is not set, no deletion can be asked for or started.** What it must be is question D9 of the lawyer in the go-live checklist. Resuming ends the closing; a new closing starts the time again.

**R-3374 The copy was handed over or declined.** No deletion without it. The customer's administrator says on the page of the copy either "we have received it" (only for a copy made after the closing, whose files were all downloaded, and after ticking that they
have read what it does not hold) or "we do not want a copy" with a reason. When the customer cannot do it, the vendor records it with who, when and how (a letter, a disk); the person who approves the deletion reads those words. A statement changed after the deletion was asked for voids the request.

**R-3375 Legal hold.** A customer on legal hold is not closed for deletion: asking, approving and starting are refused, and setting the hold ends a waiting or approved deletion. When it is lifted the deletion is asked for and approved anew.
Files the customer's own people put on hold are counted; the request must say that this was settled with the customer, and one more since then stops the start.

**R-3376 What is deleted, in this order.** First everything is looked at and nothing is touched (servers, stores and backup folder reachable, every backup file readable); a problem here leaves the customer as they are. Then: addresses, test copies, databases (also those a move or a
rollback left behind, on every server), logins, files, the exchange folder, backups in the backup folder, keys and secrets, personal details in the vendor's own registry (test recipients, masking reports). Last, everything is looked for again; the customer counts as deleted only when nothing is found.
A deletion that was interrupted is started again and goes on; it cannot be taken back once it began.

**R-3377 What is kept and why.** The customer's code, name and country, so that the code and the addresses are never given to somebody else; contract and licence history and usage figures (proof of what was sold and billed); the daily anchors of the change log (hashes only: they prove whether
a copy shown later is genuine); the vendor's own log, requests and support visits; the closing with its contact, and the certificate. None of it is personal data of the customer's employees. How long the vendor keeps these is question D10 of the lawyer.

**R-3378 Backups elsewhere.** The product can destroy only the backups in its own backup folder. The daily backup of the whole machine keeps 14 days, 8 weeks and 12 months and cannot drop one customer. So the request names the last day on which such a copy still exists, or says that there is none; the
certificate states it, and a person confirms afterwards that they are gone. Without the customer's keys, which are destroyed, sealed values and files in such a copy cannot be read unless the key store of the same backup is restored with it: the runbook says to do the deletion again after any restore from before it.
The signed certificate is then the proof that lets it be done without a new waiting time.

**R-3379 Certificate and move.** The certificate has a number, states customer, dates, the two people of each step, what was destroyed with counts, what is kept and why, and copies elsewhere; it is signed with a key of the platform, shown and printed in English and Urdu, saved as a file, and sent to the contact by e-mail.
Moving a customer to another server (the last sentence of C159) gets its page: ask, approve, start, state, and recovery of a move that was cut off. The move itself is the one of S1.74a2; it is ended only when nobody runs it (R-3720).

Refused: a customer without a database here (an on-premises licence record), and an installation at the customer (`Deployment:Mode` `on_prem`): there the customer owns the machine; removing it is `docs/runbooks/single-server-ubuntu.md`.

## After the fresh review (R-3720 to R-3729, `docs/reviews/G19-review.md`)
A deletion works only on stores that carry the mark of this installation, and looks at every file of the backup folder; an approval is good for 7 days; what a full copy needs is said before the closing, and the role for it can still be given after it; who was suspended is suspended again when they stay;
the certificate says what nobody could look at; the copy fetches a few files side by side. Each protection has a test of its own. Rulings in `docs/registers/risks-and-changes.md`.

## Data design (D-35)
`cp.tenant_offboardings` (control plane, std): `tenant_id`, `close_request_id`, `status` (`closed`, `deleting`, `deleted`, `cancelled`), `status_before` (`active`, `suspended`), `closed_at`, `reason`, `contact_name`, `contact_email`, `agreed_until`, `notice_sent_at`; the copy: `copy_state` (`received`, `declined`), `copy_stated_via` (`customer`, `vendor`),
`copy_stated_by`, `copy_statement`, `copy_stated_at`, `copy_export_id`, `copy_manifest_sha256`; the deletion: `delete_request_id`, `legal_keep_days`, `outside_copies_until`, `outside_copies_note`, `outside_confirmed_at`, `outside_confirmed_by`, `deletion_started_at`, `deletion_started_by`, `progress`, `error_code`, `deleted_at`, `cancelled_at`,
`certificate_no`, `certificate`, `certificate_signature`, `certificate_key_id`, `repeats_certificate_no` (R-3378). `cp.tenant_databases.files_held`: files the customer's own people put on hold, as last counted. Migration `V202612240515__controlplane__design_s1_138.sql`. One open row per customer. New request kinds `tenant_close`, `tenant_delete`. Rights: `cp_console` select, insert, update; `cp_api` select and update of the copy columns only (the customer's statement); `cp_worker` none.

## Build
1. The copy: files and index, forms, left-out list; the page of the copy says it.
2. Pure rules `OffboardingRules` (dates, gates, who).
3. Closing, resume, statement of the copy (customer and vendor), legal hold voids a deletion, notice by e-mail.
4. Deletion: look first, steps, resume after a stop, look again, certificate.
5. Console: the "Leaving" tab of a customer (gates with the reason, steps, certificate), the move; customer page: the closing panel on the copy page.
6. Runbook `docs/runbooks/customer-leaves.md`, go-live checklist (D9, D10, setting), scope ledger, contracts.

## Acceptance
- A copy of an HR administrator holds the contract file and the identity paper of an employee, byte for byte as uploaded, and a filled-in form; a tenant administrator's copy holds neither and says so; a case file, a review answer and an exit interview are in nobody's.
- A new kind of file owner that nobody decided about fails a test until somebody decides.
- One person alone never closes or deletes; every gate refuses by itself with its own words (time, legal period not set, hold, copy, holds of the customer, running move or release).
- After a deletion: no database, login, file, backup, secret or address of the customer is left, another customer whose code begins alike lost nothing, and the certificate verifies.
- A deletion that is stopped after any step goes on and ends the same way.
- The whole path runs with the two narrow logins of an installation (G31).

## Not in this part
A shorter waiting time for anybody. Deleting the vendor's own records of a customer. Finding copies outside the product's reach. A customer's own web address on a page (G17).
