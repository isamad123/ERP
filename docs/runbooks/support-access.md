# Vendor support access (S1.63b)

The vendor's support staff can look at a customer's system **only** when the customer's administrator approves a request, only **read only**, only
the **areas** asked for, only for a **limited time**, and never salary or restricted fields, files, exports, payslips or anybody's own pages
(FR-KRN-TEN-12, FR-ADM-SEC-09; CR-139, rulings R-760 to R-767). Every page the support person opens is recorded in the customer's audit log and in the
platform audit.

## For the vendor's support person (console)
1. **Support access → Ask for access**: customer code, which database (production, or the UAT or sandbox copy), areas (Configuration; Human
   resources), the reason the customer will read, and the length in minutes (at least 15; the customer sets the most it allows, 8 hours unless changed).
2. The customer's administrators get a notice. Until one approves, nothing is open. You can **withdraw** the request (or an open grant) at any time.
3. When the status is **Open**, press **Open**: a read-only session of the customer's address opens in a new tab. It lasts at most 30 minutes or until
   the grant ends; press Open again for more time while the grant lasts. The session's token is in that tab's memory only: closing the tab ends it.
4. The banner on every page says that you are reading under a support grant and until when. Buttons that change anything are hidden, and the server
   refuses every change, every file and the accounts area anyway.

Only people with the platform role **support** can ask and open; platform admins can see every grant and its use.

## For the customer's administrator
- **Administration → Vendor support access** (`/settings/support-access`): each request with the vendor person, areas, reason and length.
- **Approve**: the access starts now and ends after the length asked. **Reject**: nothing opens. **Revoke**: an open access ends at once (the next page
  the vendor opens is refused). Revoke works whatever the licence state.
- A request whose signed instruction cannot be checked cannot be approved: reject it and ask the vendor to request again.
- Nobody can approve a request made by a vendor person who signs in with their own e-mail address.
- Notices: a new request, an approval, the vendor's first use, and 30 minutes before the end.
- Every use is in the audit log (security events "support.grant.used" with the page and the answer, never a value).
- The longest grant is the setting `iam.support.grant_max_hours` (1 to 72 hours, default 8).

## What a grant can read
| Area | Reads | Never |
| --- | --- | --- |
| Configuration | settings, organisation, workflows and routes, templates, notification rules, reference lists, jobs, imports (their non-sensitive read permissions) | accounts, roles and sessions (`/api/iam`), exports, attachments and files |
| Human resources | HR records through their non-sensitive read permissions, personal fields read only | salary-class and restricted fields, every salary-class table (their read permissions are sensitive), payslips, people's own pages |

## Troubleshooting
| What the support person sees | Why |
| --- | --- |
| "This support access has ended or was revoked" (401) | the customer revoked it, it ended, or the vendor person was disabled |
| "Support access does not reach this page" (403) | the page is outside the areas, or never open to support (accounts, files, exports, payslips) |
| "Support access is read only" (403) | any change is refused |
| "This grant is not open" on the console | it waits for the customer, was rejected or has ended |
| "The customer's system could not be reached" | the customer's database is down or in maintenance; try later |
