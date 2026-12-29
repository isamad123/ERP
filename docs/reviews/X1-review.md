# Review of X1: attendance and location rules (pull request #517, CR-247)

Fresh review, class B, high effort. Reviewed head `3475441a314e232e823facb7b3087660cb4a727a` against `claude/pensive-thompson-5rhpe1` (`951f31a8`): only the commits named "X1". Numbers R-3599 to R-3607.
Measured against `docs/slices/X1-attendance-rules.md`, R-3330 to R-3335 and the rules of S1.64 and S1.81.
**Run** means reproduced with throwaway tests on the real API host, the real worker and PostgreSQL 16 with the shipped roles. **Read** means from the code alone. No product code was changed; the throwaway tests are not in the repository.

**Verdict: DO NOT MERGE YET.** High 0, Medium 3, Low 6. R-3599 and R-3600 are to be repaired first. R-3601 lies outside this part and does not hold it up; it needs an owner.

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
