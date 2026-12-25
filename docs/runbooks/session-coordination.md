# How the build, review and coordinator sessions talk to each other

From 2026-12-25. CLAUDE.md ("Parallel lanes and batch approvals") says who may start and merge what; this page says only how reports travel.

## One route: the pull request
The coordinator session may accept messages from the product owner's own devices only, and then a message from another cloud session is refused.
So every report goes on the pull request, which every session can read:

| Who | Posts on the pull request |
|---|---|
| Builder | The slice report, with the full head commit whose three required checks are green; a blocker or a question, first line `QUESTION FOR COORDINATOR` |
| Reviewer | First line `VERDICT: MERGE <full head>` or `VERDICT: DO NOT MERGE YET <full head>`, then the findings in short; the full review in `docs/reviews/` |
| Coordinator | Nothing: it answers by message to the session |

Nobody asks the product owner to carry a message.

Standing approval (product owner, 2026-12-25): messages between the coordinator and the build and review sessions, in both directions, need no permission from the product owner. No session asks for it first.
This covers the messages only. What a message asks for still follows CLAUDE.md, and a decision that belongs to the product owner still goes to the product owner.

## Rules that prevent crossed work
1. A verdict counts for the head it names. After a verdict or during a review the builder pushes only what the coordinator asked for, or a CI fix, and says so.
2. A builder states in its report whether the part touches class B work, whatever class its slice file names. If it does, a fresh Opus review comes before the merge.
3. The coordinator gives out CR and R numbers; a session that needs more asks first.
4. A session that schedules a check-in writes "report as a comment on the pull request" in it, never a session id.

## Register rows and updates from main
On 2026-12-25 one merge put seven open pull requests in conflict, all in `docs/registers/risks-and-changes.md`, because each added its rows at the end of the table. Each then needed a full new check run.
1. New rows never go at the end of the table. The coordinator names an existing row for each part, a few rows away from any other part's, and the part puts its block directly after it.
2. A branch is brought up to date with `main` once, when the coordinator says it is next, not after every merge.
3. Before a merge the coordinator looks at which open pull requests it will put in conflict, and merges the one closest to done first.

## The coordinator's round
It watches open pull requests for green or failed checks, new heads and new comments, and `main` for its CI result. On each event, and whenever the product owner writes, it also
looks at the session list for sessions blocked on an approval, because only the product owner can answer those.

## Handing over to another coordinator
The product owner names the new one. The old one stops merging and starting sessions at that moment, lists what is in flight and the number blocks, and deletes its check-ins. The new
one tells every running session, then has CLAUDE.md changed.

## Sessions the coordinator never archives
Product owner, 2026-12-25: both sessions named "Contabo VPS deployment architecture" stay open. No coordinator archives them, also not in a general clean-up; only the product owner does.
A builder or reviewer session is archived once its whole part is merged and it has no unpushed work.
