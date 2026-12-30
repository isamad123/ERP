# Review of G34: performance and learning, from the goal to the result (pull request #537)

Fresh review, class B, high effort. Reviewed head `437a6004fcf4357855d9ad6e562a85b987a25df7`, only the commits named G34 (`05be14dd` to `437a6004`). What the branch carries of #532 and #510 was reviewed by others and is not judged here. Numbers R-3880 to R-3889.
Measured against `docs/slices/G34-performance-learning.md`, R-3556, R-3557, R-3867 to R-3876, FR-HRM-PRF-01, -02, -04, -05, -09, -11, FR-HRM-LND-02, -03, -04, -06, FR-HRM-CMP-02, FR-XM-32.
**Run** means reproduced with throwaway tests on the real API host, the real worker and PostgreSQL 16. **Read** means from the code alone. No product code was changed; the throwaway tests are not in the repository.

**The latest verdict is at the end of this page: MERGE `81655768b359a42b53bbf9e47822f39bcaae77f6`.**

**Verdict of the first round (`437a6004`): DO NOT MERGE YET.** High 1, Medium 3, Low 3. R-3880 to R-3883 are to be repaired first; the lows may wait.

## Findings

| No | Severity | Where | What happens | Proposed repair |
|---|---|---|---|---|
| **R-3880** | High, run | | Details with the coordinator (R-2640). | |
| **R-3881** | Medium, run | `TrainingEngine.NextRoundsAsync`, `TrainingRules.NewestFirst`; the unique key of `hrm.training_requirements` (rule, employment, due date) | **The defect that stopped the daily training job (R-3875) is repaired for one case and still there for two.** (a) *Same due date.* The next round may be due on the very day the first one was; the database allows one round per person, rule and due date, so saving fails. Tried: a rule with 12 months to finish and a repeat every 12 months, and a person trained on the day the rule began: the run fails. With a longer time to finish than the repeat there is one such day for everybody (180 days and 3 months: whoever finishes on the day that is 3 months before the first due date). (b) *Trained on the first day, then the renewal done as well.* Both rounds then begin on the same day and both are completed, and `NewestFirst` puts the one with the later due date first, which is the old one. The engine makes the second round again. Tried with 180 days and 3 months: the first run succeeds, every run after the renewal fails. In both cases the job ends at that company. Nothing is made, reminded or marked overdue there and in the companies after it, no certificate reminder goes out and no ended bond is closed, every day until somebody changes the data. The same refresh runs when a rule is saved or applied. | Put rounds in the order they were made (the time of making, or a round number), not by dates that can be equal. Let two rounds have the same due date (for example a round number in the unique key, expand only), or never make a round whose due date is taken. Tests: both cases above, three runs each, and a second person whose reminder still goes out. |
| **R-3882** | Medium, run | `IncrementService.ProposalsAsync` (`ratingInForce`), `IncrementRatingConsumer` | **Somebody who may not read review outcomes now reads everybody's rating on the raise list.** The pull request says a round made without that right gets proposals without ratings, "as before". Tried with a role that makes raise rounds and holds no right to outcomes (`GET .../outcomes` answers 403): the new line has `rating` empty, as before, and `ratingInForce` **"4"**. After a calibration to 3 the consumer writes `rating` **"3"** and `suggestedPercent` **5** into it for good. In `main` both stay empty. With the shipped roles nobody is in this position: only `hr_admin` makes rounds and it holds the right. A customer's own role is, and the field `rating` is open unless a role closes it. The page also says "Now 4" beside an empty rating, as if it had changed. | Show `ratingInForce` only where the proposal already has a rating, and let the consumer leave a proposal alone that was made without one. A review signed off after the round was made is then taken by making the proposal again, or by a rule of its own; say which. A test with a maker without the right, before and after a calibration. |
| **R-3883** | Medium, run; the rows are older than G34, the promise is new | `TrainingService.ComplianceReportAsync` | **People who left count for ever.** Tried: two people, one trained, the other left with the training still open. 40 days later the report says 1 trained, **1 overdue, 50 %**. The engine goes on marking the open round of somebody who left as overdue, and the report counts every person who ever had a round. So after the first person who leaves with something open, the acceptance line "everybody trained: 100 %" cannot be reached any more, and somebody trained who left years ago raises the share. R-3875 says "where they stand today". | Count only people who work here today (active or on notice), in the rows and in the total, and say so on the page. The rounds themselves stay. Test: one trained, one who left with an open round: 100 %. |
| **R-3884** | Low, run | `LearningService.Records.cs`, results of a session | **HR can replace what a participant said.** The address that records results still takes a `feedback` for each person and writes it over the participant's own. Tried: a participant gave 1 and "Poor"; HR recorded the results with 5 and "Excellent"; the participant's own page now says 5 and "Excellent". Our page never sends it. | Take the field away from the results, or keep the participant's own when there is one. |
| **R-3885** | Low, read | `PerformanceService.Cycles.TellOpenedAsync`, `PhaseReminderJob.ReviewsAsync` | **Three small points of the notices.** (a) Somebody added late reads "has opened. Goals are due by ..." with a day that has passed. (b) Reviewers are told of and reminded about the review of somebody who has left, until HR takes that person out of the round. (c) Whoever gets a new review on the day an older one is reminded gets two notices; R-3868 says one a day. | (a) Another text, or no date, once the day has passed. (b) Leave out participants who no longer work here. (c) Accept, or say it in the ruling. |
| **R-3886** | Low, run | tests | **Three rules can be broken without a test noticing** (second round below): a customer's rule in the database never reaches a private notice, reviewers are not told before the round can be answered, and the *newest* of two approved calibrations counts. The code is right today. | One case each. The third matters most: raises follow it. |

R-3887 and R-3888 are in the re-check below.

## What was tried and holds

- **Peers and 360.** The event names neither the person reviewed nor the review; the job's log and the change log say nothing; no message of any other channel exists; no rule can be made for these notices. Declined, cancelled and sent requests are never announced or reminded. A moved deadline moves an anonymous review without an entry or a new version number. The copy of a person's data does not say who was asked about them.
- **Rating in force.** One reader for calibration, the person's page, outcomes and raises. The review's own rating stays. A waiting calibration counts for nothing. The person sees both ratings as soon as the calibration is approved, never the reason. A role that hides ratings (the shipped auditor) sees neither. A recommended raise keeps what was decided on; no amount is changed by the consumer. No other report or view reads the review's own rating as if it were the one in force (the talent grid reads the score, as the slice says).
- **Goals with a figure.** A bare percentage changes nothing and gives a key the installed app has words for. The app of before reads the longer list of rounds without failing: its reader takes a round without a participant (read), and 54 phone contract cases pass.
- **Goals of the company and of units** follow the right to run rounds and to manage goals; the server refuses the rest again when the goal is saved.
- **Nominating and certificates.** A manager finds and reaches only the own team; HR the company; nobody enters a certificate for themselves without a role that covers them.
- **Feedback on a course.** Only the participant gives it. Line managers, lists, files and the change log do not show it; a test copy masks it; HR reads it on the roster with the name, as the form says.
- **Bonds.** One field rule for one table. The shipped HR role reads and enters bond amounts and no other amount of a salary; each look is in the access log. The upgrade rehearsal already expects changed field rules of shipped roles.
- **Dates.** Reminders, training rounds and bonds use the company's day.
- **Migration.** Two optional columns, expand only.

## Would the tests notice?

**Yes, for the rules that were built.** In a copy of the source eight rules were broken at once and the 12 server cases of G34 were run: 9 failed, and each of the eight faults was noticed. Broken were: no e-mail for a private notice, no reminder to somebody who has sent, no change-log entry for an anonymous review, the refusal of a bare percentage, a recommended raise stays, feedback only for who runs the courses, the log of a look at a bond, the order of training rounds.

**Not for all of them.** A second round broke four more rules. The offer of company goals to people who do not run rounds was noticed. Three were not, by none of the 55 tests of performance and talent and the 32 of notifications (R-3886).

**No, for the findings above.** No case has a round due on the day of another, two completed rounds of one day, a maker of raises without the right to outcomes, or somebody who left.

## Run here

- Solution build: 0 warnings. Unit 3,131: passed.
- Server: performance and talent 55, learning and notifications 59, raises and compensation 41, phone contract 54, roles, own pay on a phone, change-log coverage, privacy and worker registration 313: all passed.
- Tenant isolation of the addresses touched: learning 38, performance, raises and notices 91: all passed.
- Phone: types and 774 tests passed. Web: 2,468 tests; 13 ran into their 5-second limit while the server suites used the whole machine, and their ten files passed when run again by themselves (108).

Not run here: browser scenarios, the size budgets, the full server and isolation suites, CI.

# Re-check of `81655768b359a42b53bbf9e47822f39bcaae77f6`

**VERDICT: MERGE `81655768b359a42b53bbf9e47822f39bcaae77f6`.** All seven findings are repaired. Two new low points may wait (R-3887, R-3888).

Reviewed: the repair `ed0137ef` line by line and the wording commit `81655768`. The merge of `main` between them (`7b9771e6`, #532) is not judged here.

| No | Now |
|---|---|
| R-3880 | Repaired. Details with the coordinator (R-2640). |
| R-3881 | Repaired. Rounds have a number, and nothing else orders them. Both cases run three times without a failure, and somebody else's reminder goes out. |
| R-3882 | Repaired. A proposal made without a rating shows none and gets none from a calibration. It takes one only when somebody who may read outcomes adds people again. |
| R-3883 | Repaired. Only people who are active or on notice count, in the rows and in the total, and the page says so. |
| R-3884 | Repaired. The participant's own words stay when results bring others. |
| R-3885 | Repaired: no date once it has passed, no notice about somebody who has left; the ruling now says one notice for each piece of news. |
| R-3886 | Repaired. All three rules now have a case that fails when the rule is broken. |

## The numbering of existing rounds

**Run** on a small PostgreSQL database with the old key and thirteen rounds of six people, both migration files twice. The order is right for ordinary rounds, for two rounds made in one run, for a person trained on the first day, and for a waived renewal. The second run changes nothing. A row without a number gets the next one, two rounds may be due on one day, and the same number twice is refused.
One order comes out the other way round: two rounds made in the same run and both met on the same day by two records, with less time to finish than the repeat. It has no effect: both rounds are completed on that day, so the next one starts and is due as it should be.

## New, both low

| No | Severity | What happens | Proposed repair |
|---|---|---|---|
| **R-3887** | Low, read | **The page does not say that ratings were taken.** Adding people again may give ratings to proposals that had none; the server answers how many (`rated`), but the message still reads "Proposals made: 0", and the preview says nobody would be added. | Say the number in both messages. |
| **R-3888** | Low, read | **An old host on an upgraded database can make a round too many.** Databases are upgraded first and hosts after. Where the time to finish is longer than the repeat, the old program makes the renewal again; until now the old key refused it and the job failed, now it is saved, once for each run until the host is upgraded. The extra round stays open in the list; the report counts the person once. | Upgrade the hosts before the next nightly run, as a line in the release notes. |

R-3889 is not used.

## Run here

- Build of the whole solution: 0 warnings. Generator: nothing to write. Merged migrations unchanged. Texts: 0 failures. Architecture 103: passed.
- Server, all passed: notices of reviews, raises, talent, anonymity, training and learning 51; notifications and export centre 47; change-log coverage, test copies, privacy and the phone gate 302; tenant isolation of the addresses touched 15.
- Web: training, learning, raises and the check of page texts, 114 passed.
- **Would the tests notice?** Nine repaired rules were broken in a copy, and every one was noticed.

Not run here: browser scenarios, the upgrade rehearsal, the full suites, CI.
