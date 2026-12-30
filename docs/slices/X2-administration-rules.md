# X2 Rules of the kernel's administration (CR-249, Release 1)
Status: **APPROVED** (standing ruling CR-083; assignment of the coordinator of 2026-12-29). Register numbers R-3340 to R-3345 and R-3477 to R-3489.
Release: 1.        Class: **B** (credentials, sessions, permissions, confidential cases). A fresh review before the merge.        Model: **Opus, high effort**.
Requirements: FR-KRN-TEN-03, FR-KRN-IAM-04, FR-KRN-IAM-12, FR-KRN-IAM-14, FR-ADM-SET-04, FR-ADM-SEC-05, FR-ADM-USR-01, FR-ADM-OPS-04, GHR-06, FR-HRM-MOB-28, FR-HRM-ONB-01, FR-HRM-ERL-01, FR-HRM-ERL-03, FR-HRM-ERL-05, BR-14,
FR-HRM-EXP-02, FR-HRM-ATT-06, FR-HRM-WFP-01, FR-HRM-PRF-02.
Builds on: S1.03 and S1.53b (installation, control plane), S1.74a1 (R-1251), S1.94 and S1.94b, S1.61a (phones), S1.72 (cases, helpdesk), S1.25a (checklists), CR-229 (several installations on one machine).

## Goal (plain language)
The people who administer an installation, a customer or one company see and change what belongs to their work, and each rule holds everywhere in the same way: in lists, records, exports, on every server.

## Build
1. **The database administrator's credential is the operator's** (R-3340). It stands in a store of its own under a key of its own, which only the operator program opens, as root. The API and the worker have another store. For the
   console's customer actions each database server has a login of the console: no superuser, may create customer databases and logins, reaches the logins of the customers of that server only. `migrate` arranges both at its end, `cluster add`
   and the new command `cluster credentials` repair them. `install.sh` makes the key and the store by itself, also at an upgrade; the settings files of the hosts name neither. Several installations on one machine: each has its own, compared like
   the other keys, in the files for the vault, and the operator program works on a copy in a folder of an unknown name.
2. **Notices are one's own; confidential messages name nobody** (R-3341). Design key `own_only`: the generated list, record and export answer the caller's rows only, whatever the role. A message of a confidential request type or a
   confidential event (`"confidential": true` in `workflow.json` or `notification-events.json`) carries that mark: the message log says that it was sent or not, without recipient, subject, link or error; no filter finds it by a person; the plain
   list, record and export of the queue leave it out; the change log keeps its result without the person.
3. **A session ends with the account** (R-3342): every request asks whether the account is open and the session lives, in one read, on every server.
4. **Security settings of the whole customer** (R-3343): `SecurityFloors` says for each which way it loosens. Tightening is in force at once; loosening waits for a second administrator of all companies while there is one. The only administrator
   of a small customer decides alone. A new security setting fails a test until it is decided.
5. **A phone's block stands** (R-3344): it ends the waiting requests to trust the phone, and a request older than the last decision about the phone is refused.
6. **People of the companies a right covers** (R-3345): user list, record, access, sessions, person search, group members, inactive people and every table located only by a user. A user belongs to a company by the default company or a role for
   it; a role for all companies counts unless it is one of the shipped roles for ordinary people and the user has a default company. Whoever gives roles finds somebody of another company by the **whole** user name or e-mail address and gives
   them a role for the own company; more than the name is not shown before.
7. **Checklists** (R-3477, R-3478): waiving a task asks the right for the checklist's company. The window where a reason is written says that the person of the checklist can read it.
8. **Helpdesk** (R-3479): on a request of one's own everybody is the requester; internal notes are read and written by the others only.
9. **Grievances** (R-3480): who raises one can say that it is about somebody of HR and choose the person. The person named is a party: never on the team, never told; the next of the intake takes it in, or a designated auditor of cases when
   nobody of the intake may. Any colleague is found in the staff directory (G1).
10. **Four small ones**: the draft of a claim keeps the quantity and the rate the person is not shown (R-3486); the answers about a shift follow the customer's classes and a new version keeps what was not shown (R-3487); a headcount plan has one
    line for a post (R-3488); a goal without a target is shown as one measured by its completion (R-3489).

11. **After the review** (`docs/reviews/X2-review.md`, R-3770 to R-3779): whatever works in a customer's database (restore, comparison, copy, masking, reading a restored copy, the backup and the restore of a whole installation) works
    with a login of that customer or with the rights of the database's owner, and the login of the server works on the server only (R-3771); the automatic lock after wrong passwords leaves the person at work (R-3770); a decision about a phone
    and an approval lock in one order (R-3772); the second administrator is asked for with the waiting time of a request in view, and one whose account is closed is told by e-mail (R-3773); every action on an account is for the people of
    the companies the right covers (R-3774, R-3777); the logs follow the rule for parties of a case (R-3775); `cluster credentials` keeps the credential the server takes, and a store keeps its owner and group (R-3778).
12. **With the packages of #538**: closing and deleting a customer, moving one on the console and going back to a chosen moment follow the same rules; one database server registered under two names is one server for all of them.

## Rules
- The hosts never open the operator's store; a new host setting never names it. Nothing a role gives by itself is widened.
- Texts in English and Urdu in the same change. No size allowance is raised here.

## Acceptance
- `ClusterCredentialTests`, `WorkerLoginTests`; install test on premises and SaaS with the upgrade of an older installation; upgrade test; two installations on one machine.
- `OwnWork` in the tests of restore, move, copy and rollback; `CustomerDatabaseLoginTests` (architecture).
- `AdministrationRuleTests` with the shipped roles; `SecurityFloorTests`; `X2_…` cases in `DeviceTests`, `ChecklistTests`, `HelpdeskTests`, `CaseTests`, `ClosedDraftTests`, `PlanningTests`.
- Tenant isolation of the new read; unit, architecture, web checks, i18n gate, endpoint pages, scope ledger.
