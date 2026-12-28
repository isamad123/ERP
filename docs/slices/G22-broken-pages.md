# G22 Pages that break or lock people out (CR-242, Release 1)
Status: **APPROVED** (standing ruling CR-083; part G22 of `docs/slices/release-1-gaps-parts.md`, lines A18, A22, A23 and, added by the coordinator on 2026-12-28, A28). Register numbers R-3440 to R-3449.
Release: 1.        Class: **B** (one line is about who may use a phone). A fresh review before the merge.        Model: **Opus, high effort**.
Requirements: FR-HRM-ATT-07, FR-KRN-SYN-01, FR-KRN-SYN-12, FR-HRM-MOB-25, FR-HRM-MOB-28, FR-HRM-SSP-01, FR-HRM-SSP-09, FR-HRM-MOB-40, FR-HRM-ONB-01, FR-HRM-ONB-04.
Builds on: S1.28a and S1.28b (rosters), S1.61a (phones), S1.27a (punches), S1.30a (corrections), S1.64b (punches from the phone).

## Goal (plain language)
Three pages stop somebody today. HR opens a roster also when its checks find something, and reads what they found. An administrator approves a waiting phone and lets a blocked one in again. An employee who checked in with the phone sees "My attendance".
All three had passed their tests, because the tests used answers made up for them. So the tests of this part use the real answer of the server.

## Cause
1. **A18.** The page prints `detail` of a finding as text; the server sends an object (`otherRosterId`; `restMinutes` and `minimumMinutes`).
2. **A22.** `DeviceService` looks a phone's waiting request up in a list of ids that has no "none": a phone without a request gets the empty id, and the page takes any id for a waiting request.
3. **A23.** The page asks for the text `att.source.<source>`; `mobile` and `regularization` have none, and a missing text breaks the whole page.
4. **A28.** HR asks for all tasks of somebody's checklist with `mine=false`; the web client leaves out every value that is false, and without it the server answers the caller's own tasks only.

## Build
0. **Checklist tasks (A28)**: the client sends the false. The other clients that leave a false out are looked through against the server's defaults.
1. **Roster checks in words**: "10 hours of rest, the policy asks for 11 hours"; "also in the roster Week 10", with a link when the person may read that roster, "also in another roster" when not. No change of the server.
2. **Phones**: the server says "none" (`null`) where no request waits. The rule who may approve a phone stays as it is: nobody approves their own, and a second administrator where the customer asks for one.
3. **Texts** of the two sources, English and Urdu.
4. **Real answers.** One file per answer in `tests/WebAnswers`. The integration test compares the real answer with the file (same fields, same kinds of value, same words); the web test feeds the page with that file. A change of the server's answer fails the first test, a page that cannot show it fails the second.
5. **Every word has a text**: one test over the closed lists of words the server can send to these pages (sources and directions of a punch, kinds of a roster finding, states and risk signals of a phone) and to the neighbours repaired here, in English and Urdu. The lists are read from the code, so a new word without a text fails.
6. **Neighbouring pages**: look for the same three mistakes; repair what is equally small, list the rest here.

## Rules
- The names of another roster are read with the reader's own rights, never sent along with the check.
- No size allowance is raised (R-1820).

## Acceptance
- A roster with a short rest and one with a second shift open, say what was found, and can be corrected.
- A waiting phone and a blocked one offer "Trust"; a phone whose request waits does not and says so.
- "My attendance" opens after a punch from the phone and after an approved correction.
- HR sees every task of somebody else's checklist and can set each open one aside.
- The web tests of A18, A23 and A28 and the server test of A22 fail on the code of before.
