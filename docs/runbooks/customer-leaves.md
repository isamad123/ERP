# Runbook: a customer who leaves (G19, CR-238, R-3370 to R-3379; FR-ADM-PLT-11, FR-KRN-TEN-10)

A customer who leaves takes a copy of everything with them. Then the vendor closes them and, after a waiting time and with two people, deletes everything that is theirs. Nothing is deleted by one person, before the waiting time is over, or for a
customer who neither has their copy nor said that they want none.

## Once, before the first customer leaves
1. **The legal period.** The lawyer says how many full days the data must be kept (go-live checklist, D9). Put the number into `ERP_LEGAL_KEEP_DAYS` of the settings file and run `install.sh` again (it becomes `Platform__Offboarding__LegalKeepDays` of the
   API host). There is no default: without it a customer can be closed, never deleted. The platform's own floor of 30 full days stands beside it and cannot be shortened.
2. **The exchange folder.** Where customers exchange files through a shared folder, the API host needs `FileExchange__Root` as the worker has it, and the right to delete there.
3. **An S3 bucket that keeps old versions:** the key of the file store needs the rights to list and to delete versions (`s3:ListBucketVersions`, `s3:DeleteObjectVersion`), else the deletion stops before it begins. With an object lock on the bucket nothing can be
   destroyed before the lock ends.
4. Try it once with a customer made for it, to the certificate.

## The steps
| | Who | Where | What happens |
| --- | --- | --- | --- |
| 1 | `provisioning` | Customer, tab **Leaving**, "Ask to close the customer": reason, contact with e-mail, a later agreed day if there is one | A request |
| 2 | another person, `platform_admin` | Requests | The customer is closed: their people are locked out; their administrator still signs in and takes the copy. The contact gets an e-mail in English and Urdu. If the page says "Not sent", tell them yourself |
| 3 | the customer's administrator | their page "Copy of all company data" | A copy made **now**, every file of it downloaded, "We have this copy" (or "We do not want a copy") |
| 4 | `provisioning` | Leaving, "Count now" | Counts the files the customer's own people put on hold. Settle with the contact that nothing on hold is still needed, files or cases |
| 5 | `provisioning` | Leaving, once nothing is listed any more: "Ask to delete everything" | Asks for the last day on which a copy elsewhere still exists (below) |
| 6 | another `platform_admin` | Requests | Reads who said what about the copy, then approves. **Still nothing is deleted** |
| 7 | a `platform_admin` | Leaving, "Delete everything now", typing the customer's code. An approval is good for 7 days | The deletion runs on the server; the page shows each step |
| 8 | anybody of the console | Leaving | The certificate: print it, save the file. The contact gets it by e-mail |
| 9 | `provisioning`, after the last day named in step 5 | Leaving, "Confirm that the other copies are gone" | Noted beside the certificate |

**The customer stays after all:** "The customer stays: ask to open it again", approved by another person, at any time until step 7. The waiting time ends; a later closing starts it anew.

**When the customer cannot say it themselves** (step 3; nobody signs in there any more, the copy was handed over on a disk): "Record what the customer said". Write who said it, when and how, and keep the letter or the receipt. The approver of step 6 decides on these words.
**A new word about the copy ends a deletion that was already asked for.** So does a legal hold.

**Legal hold** (tab Overview, a platform admin): while it is on, nothing is asked for, approved or started, and a deletion that runs stops before its next step.

## Copies outside the product
The deletion destroys the backups in the product's own backup folder, whatever they are called: whose a backup is stands encrypted inside it. It cannot reach the backup of the whole machine (`single-server-ubuntu.md` keeps 14 days, 8 weeks and 12 months), a copy on another
server, or what an operator put aside. Name the last day of the longest one in step 5: today plus 12 months for the machine backup. The certificate says it. Without the customer's keys, which are destroyed, sealed values and files in such a copy cannot be read, unless the key store of the
same day is restored with it.

## When the page says that the deletion stopped
**"Nothing was touched"**: it looked at everything first and found something in the way. The page names it and where:
- *A database server did not answer*: bring it back. A server that is gone for good: `cluster status --name <name> --status retired`. A retired server that does not answer is passed over **and named on the certificate**: look there yourself.
- *A database carries this customer's name but belongs to somebody else*: somebody made it by hand. Find out what it is, then drop or rename it.
- *Nobody can say whose backup these files are*: a file in the backup folder that is damaged or was made with another key. Move it away or delete it, and then start again.
- *A folder this server does not know*: `FileExchange__Root` is missing on the API host, or the share is not mounted.
- *More files on hold*, *something changed*: the list above says what; ask again.

**"It stopped on the way"**: it cannot be taken back any more. Remove the cause and press "Go on with the deletion"; it does what is left. If the server was stopped in the middle, the page says so after its start.

## After it
- **Restart the hosts** at the next quiet moment. A running host keeps customers' keys in memory; they are in no file any more, but in its memory until it ends.
- Remove the customer's web address and certificate from the proxy if you enter addresses by hand (`proxy.sh` does it by itself on the next run), and their account at your mail provider.
- What stays, and why, stands on the certificate: code, name and country (never given to somebody else), contract, licence and usage figures, the daily check values of the change log, the vendor's own log, the closing with its contact, the certificate. How long is question D10 of the lawyer.

## After a restore
Any restore of the control database, or of the whole machine, from **before** a deletion brings the customer back. For every certificate issued since the day of that backup:
1. Look whether the customer is there again. If so, do not wait: nobody may work in it.
2. Leaving, "Ask to close the customer", tick "This customer was deleted before and came back with a restored backup", and choose the certificate file. With a genuine certificate of this very customer no new waiting time runs, and neither the copy nor the holds are asked for again; a legal hold still stops it.
3. Approve, ask for the deletion, approve, start, as above. A new certificate names the old one.

Keep the certificate files outside this machine: after a restore the control database no longer knows them. The key that signed them is in the key store and is never renewed; a key store from before the first certificate cannot check one.

## Checking a certificate without the product
The file holds the words (`certificate`), the very bytes that were signed (`signed`), the signature and the public key:
```
jq -r .signed D-20310815-ABCD1234.json     | base64 -d > words.json
jq -r .signature D-20310815-ABCD1234.json  | base64 -d > signature.bin
jq -r .public_key D-20310815-ABCD1234.json | base64 -d | openssl pkey -pubin -inform DER -out key.pem
openssl dgst -sha256 -verify key.pem -signature signature.bin words.json     # Verified OK
```
Read `words.json`: that is what was signed. That the key is the vendor's is known by comparing `public_key` with the one the vendor names on another way (every certificate of this vendor carries the same).

## An installation at the customer
There the customer owns the machine: the console refuses (`errors.platform.offboarding.on_prem`). Their own IT takes the installation off (databases, file store, key store, backups, programs); `deploy/server/remove.sh` does it for a **test** installation only (`docs/runbooks/single-server-ubuntu.md`).
