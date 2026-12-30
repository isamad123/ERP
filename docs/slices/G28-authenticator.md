# G28 The authenticator app as a tick box of each user (CR-243, Release 1)
Status: **APPROVED** (standing ruling CR-083; the plan is R-3260 and the product owner's answer R-3417). Register numbers R-3450 to R-3459.
Release: 1.        Class: **B** (sign-in, rights, approvals). A fresh review before the merge.        Model: **Opus, high effort**.
Requirements: FR-ADM-USR-20, FR-ADM-USR-21, FR-ADM-USR-02, FR-ADM-USR-09, FR-ADM-ROL-04, FR-KRN-IAM-02, FR-KRN-IAM-14, FR-ADM-SEC-01, FR-XM-32.
Builds on: S1.05 and S1.11b2 (sign-in, second step), S1.06 (roles, second person), S1.12d (approvals of changes), S1.13a (users), S1.16a (import), S1.94 (reach of an account), G1 (shipped roles).
Lines: B112, then B111.

## Goal (plain language)
Whether a person needs an authenticator app is a tick box of that person. It starts ticked for people with powerful roles and not ticked for ordinary employees. The role Employee is an ordinary role: it is given at once,
and its holders choose an ordinary password. Where giving roles still waits for a second administrator, many gifts are approved in one step, each one shown and each one checked.

## The questions of R-3417 and their answers
1. **What is powerful?** (R-3450) A role is powerful when it holds a sensitive right beyond what the shipped role Employee gives with the same reach: the same rights over one's own records alone are not. The measure is
   the role as shipped, never the customer's edited copy: `migrate` writes it on each right (`iam.permissions.everyday_scope`). "Own records" by itself is not enough, because some rights are not about records at all (deciding
   changes, managing roles): such a right stays powerful whatever reach the role has. One rule in one place serves the longer password, the start of the box, the second person for giving a role or changing an
   e-mail address, the security page and the alert "new administrator".
2. **What does the box start with?** (R-3451) A box nobody touched follows the start value: ticked while the person holds a powerful role (`iam.mfa.required_for_privileged`), or a role whose setting asks it, or the
   customer asks it of everybody (`iam.mfa.required`); otherwise not ticked. So it is right by whatever way somebody gets a role, also through a group or from a later day. The user's page says why it is ticked.
   These settings keep their values; they now say what the box starts with. The value for one user that a setting could hold becomes the box itself.
3. **Ticking** is in force at once. The person signs in as before and is told until which day the app must be set up (`iam.mfa.grace_days`, 7, counted from the ticking); after that the sign-in leads through the set-up.
   No session ends. (R-3454)
4. **Unticking** loosens a control (R-1251): it waits for a second person who may decide changes and reset second steps for every company the account reaches. Nobody unticks their own box and nobody decides about their own. Where nobody
   else could decide, the only administrator unticks for somebody else alone, as for the security settings (R-3343). (R-3452)
5. **What an unticked box holds against:** the reasons that stood when it was unticked. A reason that comes later (a powerful role the person did not have, the customer now asking everybody) ticks it again, so an approval about an
   employee never covers an administrator. (R-3452)
6. **Who already has an app** keeps it and is asked for its code until they remove it themselves in My account. The box never removes anything.
7. **At the upgrade** (R-3453) `migrate` turns the values of single users into ticked boxes, and names how many boxes are ticked, how many people were asked until now only because of the role Employee and are asked no longer,
   and how many of them keep an app. It says so once.
8. **Not touched:** the vendor's console (always an authenticator) and the step that asks again before one's own pay is shown on the phone.

## Build
### B112
1. Data design: `iam.permissions.everyday_scope`; `iam.users.mfa_required` (true: ticked by an administrator; false: unticked with approval; empty: the start value), `mfa_decided_at`, `mfa_waived_for` (the reasons it was unticked
   against). Generator slice `S1.128-r1`. The generated user API takes `mfaRequired` only when a user is made, and only as true: anything else is the start value.
2. `AccessDb.PowerfulSql`, the one rule; every reader of "holds a sensitive right" about a role or a person uses it. A change of a role is judged before and after it (rights and reach).
3. `AuthenticatorDemand`: one query for the demand, its start and its reasons, for one person (sign-in) and for lists.
4. `POST /api/iam/users/{id}/authenticator` {required, reason}: right `iam.users.reset_mfa`, for every company the account reaches. Held kind `iam.user.authenticator_off`. Events `iam.mfa_demand_set`, `iam.mfa_demand_ended`
   (warning) in the security log and in the user's history.
5. The box on the form of a new user, on the user's page (tab "Sign-in steps") with its reasons and what waits, in the list, in the import (`authenticator_required`), in the export and for many people at once.
6. `migrate` and provisioning set the start values and say what they did. Security page: people asked for an app who have none.
### B111
7. The role Employee is given at once. Other ready-made roles still wait.
8. `POST /api/iam/maker-checker-requests/approve-together` {ids, confirmedCount, reason}: gifts of one kind (a role to a person, a role to a group, a person to a group), at most 200. Each request is decided by the very
   code of a single approval, in a transaction of its own, one after the other; the answer names each request with its outcome. Page: gifts of one kind are chosen in "Approvals of changes", the window shows every single one before the
   button and every answer after it. (R-3455)

## Consequences to know (R-3456)
- The e-mail address of somebody with ordinary roles only changes without a second person, as before R-3417 it did for everybody without such a role; who may change it and who is told stays.
- A browser may be remembered for ordinary employees where the customer allows it; never for people with powerful roles.
- A person with a powerful role whose box is unticked still needs the longer password.
- Line managers hold sensitive rights over their team: their role stays powerful.

## Tests
Unit: the rule over every shipped role. Integration: Identity (demand, start values, grace, reasons that come later, app kept), Access (gifts, second person, own box, reach, one administrator, approval together with refused ones in
between), ImportCentre, upgrade of a customer with the old values, isolation of the new addresses. Web: form, page, list, approvals with real answers of the server; browser: the box and the approval together.
