# Review of X1: attendance and location rules (pull request #517, CR-247)

Fresh review, class B, high effort. Reviewed head `3475441a314e232e823facb7b3087660cb4a727a` against `claude/pensive-thompson-5rhpe1` (`951f31a8`): only the commits named "X1". Numbers R-3599 to R-3607.
Measured against `docs/slices/X1-attendance-rules.md`, R-3330 to R-3335 and the rules of S1.64 and S1.81.
**Run** means reproduced with throwaway tests on the real API host, the real worker and PostgreSQL 16 with the shipped roles. **Read** means from the code alone. No product code was changed; the throwaway tests are not in the repository.

**The latest verdict is at the end of this page: MERGE `77bc4339b893742a591e089c53481ac23876c795`.**

**Verdict of the first round: DO NOT MERGE YET.** High 0, Medium 3, Low 6. R-3599 and R-3600 are to be repaired first. R-3601 lies outside this part and does not hold it up; it needs an owner.

## Findings

| No | Severity | What |
|---|---|---|
| **R-3599** | Medium, run | Details with the coordinator (R-2640). |
| **R-3600** | Medium, run | Details with the coordinator (R-2640). |
| **R-3601** | Medium, run; older than X1, outside its scope | Details with the coordinator (R-2640). |
| **R-3602** | Low, run | Details with the coordinator (R-2640). |
| **R-3603** | Low, run | Details with the coordinator (R-2640). |
| **R-3604** | Low, read | Details with the coordinator (R-2640). |
| **R-3605** | Low, read | Details with the coordinator (R-2640). |
| **R-3606** | Low, read | Details with the coordinator (R-2640). |
| **R-3607** | Low, run | A new test counts the assignments of the whole test customer ("1 assignment(s)"). It passes alone and with today's tests, and fails when another test leaves such an assignment behind. Count the test's own company. |

## Evidence

| Check | Result |
|---|---|
| Build | no warnings, no errors |
| Unit / architecture tests | 2,931 / 102 passed |
| Integration: attendance, rosters, location, sites, trails | 99, 22, 60, 12 and 25 passed (without the size and speed tests) |
| Security alerts, task map, phone addresses and gate, report clone, phone attendance contract | 35 of 36; the one failure names only addresses of the field task pages (#511), not of X1 |
| Tenant isolation: attendance; sites, locations and trails; the other addresses touched | 65, 54 and 24 passed |
| Web: types, and the tests of the pages touched | clean, 99 passed |
| Generator, Urdu texts, licence gate, shard list | no drift, all clean |
| Joined locally with #506 (`a79b6498`, not pushed) | no conflict, builds without warnings; capture and browser check-in 24, rosters 15 passed |

**Faults put in on purpose:** 14. The tests of X1 noticed 10 of them, one of these not in every run. The other four are part of R-3600.

**Not run:** the whole integration and isolation suites, the browser tests, the phone's own tests, the year simulation, the size and speed tests.

## Scope
One's own punches and roster days are not in the reviewed head: they come with #506 (R-3239). They were looked at on the local join only; see R-3601.

# Re-check of the repairs

Head `f457bac50f698e90f80fca2a70a5143d29285ae1`, `main` (`32c6e2ef`) joined. Looked at: the repairs (`a7be86b0`, rulings R-3336 to R-3339) and what they touch. R-3601 was left out on the coordinator's word.

**Verdict: DO NOT MERGE YET.** R-3599 is repaired in the main and still open in two ways. Everything else that held the merge is repaired.

| No | State |
|---|---|
| **R-3599** | Medium, run. Repaired for a further assignment, a lower number, a hire, a move and a check-in that arrives late. Two ways remain; details with the coordinator (R-2640). |
| **R-3600** | Repaired. The four faults of the first round were put in again, one at a time; the tests noticed each. |
| **R-3602** | Repaired but for one case (Low, run); details with the coordinator (R-2640). |
| **R-3603** | Repaired. |
| **R-3604** | Repaired. |
| **R-3605** | Repaired. |
| **R-3606** | Repaired for the ordinary batch: with 10,000 people it reads nobody else, about 90 ms on the test machine. Three rarer steps still read the whole company (Low, for later): details with the coordinator. |
| **R-3607** | Repaired. |

**Faults put in on purpose:** 14, one at a time. The tests noticed 12; the other two are Low and for later, details with the coordinator.

| Check | Result |
|---|---|
| Build, generator, scope ledger, Urdu texts, shard list | no warnings, no drift, clean |
| Unit / architecture tests | 2,970 / 102 passed |
| Trails / location | 32 / 61 passed |
| Capture, alerts, organisation units, phone gate, worker registration | 50 passed |
| Employments / the import of employees | 71 / 3 passed |
| Tenant isolation of the addresses touched | 39 passed |

**Not run:** the whole integration and isolation suites, web, browser and phone tests (the repairs change no page), the rest of the import centre (stopped before its end, no failure until then), the year simulation, the size and speed tests.

# Second re-check

Head `77bc4339b893742a591e089c53481ac23876c795`. Looked at: the repairs (`8c299b1a`) and what they touch. The rest of what the head joins from the coordinator's branch was not reviewed here.

**Verdict: MERGE**, once the full CI run is green. High 0, Medium 0 open in X1.

| No | State |
|---|---|
| **R-3599** | Repaired. Both cases of the first re-check hold, also with six further set-ups of my own on the real API host and worker. |
| **R-3602** | Repaired. |
| **R-3606** | The rest is recorded as R-3805 (Low, follow-up). A change that can touch nobody no longer reads the whole company (read; not measured). |
| **R-3601** | Outside this part, needs an owner. |

**Faults put in on purpose:** 6, one at a time. The tests noticed 4; for the other two a test is worth adding later (Low), details with the coordinator.

| Check | Result |
|---|---|
| Build, generator, scope ledger, Urdu texts, shard list | no warnings, no drift, clean |
| Unit / architecture tests | 3,075 / 102 passed |
| Trails / location / organisation and positions | 40 / 61 / 51 passed |
| Capture, alerts, worker login and registration, employments, import of employees | 57 passed |
| Tenant isolation of trails and organisation units | 33 passed |

**Not run:** the whole integration and isolation suites, web, browser and phone tests (the repairs change no page), the year simulation, the size and speed tests.
