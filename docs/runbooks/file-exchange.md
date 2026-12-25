# Scheduled file exchange and SFTP servers (FR-KRN-INT-06, FR-ADM-INT-03, FR-ADM-LOC-03; S1.74d)

An administrator with `itg.file_exchanges.manage` sets up jobs that take files from a folder into the import centre, take exchange rates, or deliver an export to a folder. There is no screen (the manager screen is Later): the API is `/api/itg/file-exchanges`.

## Setting up a place (operator)
**Shared folder.** Set `FileExchange:Root` (environment `FileExchange__Root`, a full path) on the **worker** host, then make one folder per customer by its code, for example `/srv/exchange/acme`, and the subfolders to be used. The product never makes the customer's folder. The worker's account needs read, write and rename there; give nobody else more than their own customer's folder. Without the setting every shared-folder exchange fails with "no shared folder".

**SFTP server.** On the server that holds the secret store:
1. Get the server's key fingerprint **from its owner**, not only from the network: `ssh-keygen -l -f <host key>.pub` prints `SHA256:...`.
2. `ERP_SFTP_PASSWORD=... connector sftp-set --tenant acme --connector bank --name "Bank server" --host sftp.bank.example --username acme --fingerprint SHA256:... --auth password`; or `--auth key` with `ERP_SFTP_KEY_FILE=<private key without a passphrase>`.
3. Ask for a check: `POST /api/itg/connector-catalogue/sftp/check?connectorId=...`, then `GET .../sftp/events?connectorId=...`.

Address, user, fingerprint and credential are always set together. A row changed any other way is ignored (`connector list` says so) until the command sets it again. `connector sftp-clear` switches a server off and empties its credential.

## How it runs
- `kernel.file_exchange` runs every 5 minutes; each step (`kernel.file_exchange_run`) acts as the **owner**, the person who last saved the exchange, with that person's rights. Saving an exchange takes it over.
- **Inbound:** finished `.csv` and `.xlsx` files that fit the pattern, at most 50 a run. Senders should write under a name ending in `.part` or `.tmp` and rename. Every file is scanned and checked by the import centre. It is written without a person only when the exchange says `autoCommit` and no row is wrong; otherwise the owner gets a notice and finishes it in the import centre. The original moves to `archive` in the same folder. The same content is taken once by one exchange. When two exchanges look at the same folder and a file fits both, the one that comes first takes it.
- **Exchange rates:** content `exchange_rates`, the columns of the rate import (`rate_type, from, to, date, rate`); written whole or not at all. Refused rows are named in the job's log.
- **Outbound:** an export of the export centre, delivered as `<name>-<yyyyMMdd-HHmm>-<id>.csv`, first under `.part`. An export that needs a reason or an approval, or holds sensitive fields, is refused. When the server cannot be reached the delivery is tried again after 5, 30 and 120 minutes.
- Three failed runs in a row pause the exchange and tell the owner; `POST /{id}/resume` starts it again.
- A test copy exchanges nothing: its exchanges are paused and its servers switched off when it is made.

## When something is wrong
| Error | What to do |
| --- | --- |
| `host_key_changed` | Nothing was sent. Ask the server's owner whether they changed the key. If yes, run `sftp-set` with the new fingerprint. If they did not, treat it as an attack. |
| `server_not_set` | The server is switched off, has no credential, or its row was changed outside the command: run `sftp-set` again. |
| `sign_in_refused` | The password or key is no longer accepted. |
| `server_unreachable`, `server_paused` | Network or outage; after repeated failures the server is left alone for up to 30 minutes. |
| `folder_missing`, `folder_invalid` | The folder does not exist, or a link leads out of it. |
| `owner_inactive`, `owner_forbidden`, `errors.access.forbidden` | The owner left or lost a right: another person saves the exchange. |
| `owner_changed` | Somebody took the exchange over while a file was on its way; it was not sent. The next run sends a new one. |

## To know
The copies in the file store are deleted after 90 days (R-2085; setting `itg.file_exchange.archive_days`, job `kernel.export_expire`, daily 03:40); a copy on legal hold stays. Lengthening the time waits for a second administrator, shortening applies at once and also to copies already kept (R-2086): check the number before you lower it, a deleted copy cannot be brought back. When a deletion fails, the job fails with the count and the next run tries those copies again. **The copies in the customer's own shared folder or on their server (`archive`) are the customer's to delete:** the product never deletes there, and the same 90 days is the advice. If the law asks for longer for some files, set the number with the customer's payroll and tax professional.
