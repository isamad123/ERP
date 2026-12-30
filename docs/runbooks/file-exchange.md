# Scheduled file exchange and SFTP servers (FR-KRN-INT-06, FR-ADM-INT-03, FR-ADM-LOC-03; S1.74d)

An administrator with `itg.file_exchanges.manage` **for all companies** (a folder or server belongs to no company, so a right for one company is not enough; R-2087) sets up jobs that take files from a folder into the import centre, take exchange rates, or deliver an export to a folder. The screen is **Administration, File exchange** (`/admin/file-exchanges`, FR-ADM-INT-05): set up incoming and outgoing exchanges, change, pause, resume, run now, and see what happened to each file. For an outgoing one the form offers the lists and columns the person may export (R-2208); it holds the rows of the chosen company, and any other filter is set through the API `/api/itg/file-exchanges`.

## Setting up a place (operator)
**Shared folder.** Set `FileExchange:Root` (environment `FileExchange__Root`, a full path) on the **worker** host (and on the API host, which deletes the folder of a customer who left, G19), then make one folder per customer by its code, for example `/srv/exchange/acme`, and the subfolders to be used. The product never makes the customer's folder. The worker's account needs read, write and rename there; give nobody else more than their own customer's folder. **People and programs that write there must not be able to make links** (give them SFTP without shell and without the symlink command, or a file share without links): the product checks for links before each operation, but not in the same instant as a rename (R-2089). Without the setting every shared-folder exchange fails with "no shared folder".

**SFTP server.** On the server that holds the secret store:
1. Get the server's key fingerprint **from its owner**, not only from the network: `ssh-keygen -l -f <host key>.pub` prints `SHA256:...`.
2. `ERP_SFTP_PASSWORD=... connector sftp-set --tenant acme --connector bank --name "Bank server" --host sftp.bank.example --username acme --fingerprint SHA256:... --auth password`; or `--auth key` with `ERP_SFTP_KEY_FILE=<private key without a passphrase>`.
3. Ask for a check: `POST /api/itg/connector-catalogue/sftp/check?connectorId=...`, then `GET .../sftp/events?connectorId=...`.

Address, user, fingerprint and credential are always set together. A row changed any other way is ignored (`connector list` says so) until the command sets it again. `connector sftp-clear` switches a server off and empties its credential.

## How it runs
- `kernel.file_exchange` runs every 5 minutes; each step (`kernel.file_exchange_run`) acts as the **owner**, the person who last saved the exchange, with that person's rights. Saving an exchange takes it over.
- **Inbound:** finished `.csv` and `.xlsx` files that fit the pattern, at most 50 a run. Senders should write under a name ending in `.part` or `.tmp` and rename; they may put the next file under the same name at any time. Every file is scanned and checked by the import centre. It is written without a person only when the exchange says `autoCommit` and no row is wrong; otherwise the owner gets a notice and finishes it in the import centre. While a file is being taken it is called `<name>.<12 characters>.taking`; then it moves to `archive` in the same folder. The same content is taken once by one exchange. When two exchanges look at the same folder and a file fits both, the one that comes first takes it.
- **Exchange rates:** content `exchange_rates`, the columns of the rate import (`rate_type, from, to, date, rate`); written whole or not at all. Refused rows are named in the job's log.
- **Outbound:** an export of the export centre, delivered as `<name>-<yyyyMMdd-HHmm>-<id>.csv`, first under `.part`. An export that needs a reason or an approval, or holds sensitive fields, is refused. When the server cannot be reached the delivery is tried again after 5, 30 and 120 minutes.
- **A file that was not imported:** a file that is wrong in itself (empty, too large, infected, not a CSV or Excel file, wrong header, too many rows) goes to `archive` and **its owner gets a notice**; the exchange's log says which file and why. Correct it and send it again. When the cause is not the file (the virus scanner does not answer, a lost right, a missing template) every file stays where it is and the run fails; the next run takes them.
- **The same file after an undone import, or older rates after newer ones:** known content is not written again; the owner gets a notice (`taken_before`). To write it, import the file by hand.
- Three failed runs in a row pause the exchange and tell the owner; `POST /{id}/resume` starts it again. A run counts once, however many of its files failed. When the owner left or lost the right, the notices go to everybody who holds it for all companies.
- **Pausing by hand** also stops what is under way: a checked file waits in the import centre, a finished export is not sent. After resuming, the next run sends a new one.
- A test copy exchanges nothing: its exchanges are paused and its servers switched off when it is made.

## When something is wrong
| Error | What to do |
| --- | --- |
| `host_key_changed` | Nothing was sent. Ask the server's owner whether they changed the key. If yes, run `sftp-set` with the new fingerprint. If they did not, treat it as an attack. |
| `server_not_set` | The server is switched off, has no credential, or its row was changed outside the command: run `sftp-set` again. |
| `sign_in_refused` | The password or key is no longer accepted. |
| `server_unreachable`, `server_paused` | Network or outage; after repeated failures the server is left alone for up to 30 minutes. |
| `folder_missing`, `folder_invalid` | The folder does not exist, or a link leads out of it. |
| `not_moved`, `refused` | The product may not rename in the folder or write into its `archive`. What was imported stays imported and is not imported again; allow renaming, then resume. |
| `errors.import.not_scanned` | The virus scanner did not answer. Nothing was taken; start the scanner. |
| A file named `....taking` stays behind | A worker stopped half way; the exchange goes on with it at its next run. If that exchange was changed or is paused for good, give the file its old name back. |
| `owner_inactive`, `owner_forbidden`, `errors.access.forbidden` | The owner left or lost a right: another person saves the exchange. |
| `owner_changed` | Somebody took the exchange over while a file was on its way; it was not sent. The next run sends a new one. |

## To know
**After a worker stopped at the wrong moment** (power, forced stop) one step can be done twice (R-2089): look in the import centre for a second batch of the same file that nobody committed and leave it uncommitted; and a receiver may get a delivered file again under the same name.

**Files that were refused or never imported** are not lost silently: the owner was told when it happened (or the people who hold the right, when the owner cannot act). The product keeps no copy of a refused import file; its original is in the folder's `archive`. For a file that waited in the import centre and was never committed, and for refused rates, the kept copy ends after the same 90 days.

The copies in the file store are deleted after 90 days (R-2085; setting `itg.file_exchange.archive_days`, job `kernel.export_expire`, daily 03:40); a copy on legal hold stays. To hold one, take its `archiveFileId` from `GET /api/itg/file-exchanges/{id}/runs` and set the hold with `PUT /api/doc/attachments/{archiveFileId}/legal-hold` (permission for legal holds, with a reason). Every change of the time, longer or shorter, waits for a second administrator (R-2086); a shorter time also applies to copies already kept, from the next night, and a deleted copy cannot be brought back. When a deletion fails, the job fails with the count and the next run tries those copies again. **The copies in the customer's own shared folder or on their server (`archive`) are the customer's to delete:** the product never deletes there, and the same 90 days is the advice. If the law asks for longer for some files, set the number with the customer's payroll and tax professional.

## What may go out by itself (R-2570 to R-2573)
- **One company or all:** a file holds the rows of one company only when the list can be limited to one and the exchange has that filter. The page says "All companies the owner may see" on every other exchange. A filter for a company the list does not know, or for another company than the exchange's, is refused.
- **Never:** what the copy of all data keeps in: the text of messages, pending approvals, drafts, sessions and keys, confidential cases, positions, the audit log and the job lists, and lists of which some rows are kept in or need a further right. The refusal is `errors.file_exchange.kept_in`, when saving and at every run.
- **Taking over:** whoever saves an exchange becomes its owner; the file then holds the rows that person may see.
