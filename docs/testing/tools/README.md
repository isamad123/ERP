# Making a chapter of the functionality document: note for the next test session

Written after two chapters: self-service with the phone app (SSP-) and recruitment and onboarding (REC-).
Still to do: performance, learning and planning (PRF-, `performance`); employee relations, helpdesk, announcements and surveys (REL-, `relations`).

## Rules that are easy to break

- This repository is public. An access or security fault, or data shown to the wrong person, is written nowhere here and not in the chapter: only in the message to the coordinator.
- Commit only `docs/testing/*`, with `[skip ci]`. No product code, no pull request.
- Never call a tax, notice or other legal value right. Everything in the sample company is invented.
- Say what was seen in the running product, what only in the code or its tests, and what not at all.

## Run the product (about 15 minutes the first time, scripts in `run/`)

```
export TEST_DIR=/srv/erp-test CODE=sample
sudo service postgresql start
sudo -u postgres psql -c "alter user postgres password 'postgres'" -c "alter system set max_connections = 300" && sudo service postgresql restart
apt-get install -y qpdf poppler-utils                                  # QPDF protects payslips
build/release/package.sh --version 1.0.0 --out $TEST_DIR/release        # several minutes: in the background
docs/testing/tools/run/install.sh                                       # API on 127.0.0.1:5180
docs/testing/tools/run/tenant.sh                                        # the customer, http://sample.localhost:5180
python3 docs/testing/tools/run/seed.py                                  # people, employees, leave, roster, pay, November paid (20 seconds)
docs/testing/tools/run/restart.sh                                       # after the machine slept: PostgreSQL and the hosts are gone, the data is not
```

`tenant.sh`, `seed.py`, `restart.sh` and the helpers below were run as they stand here on 28 December 2026. `install.sh` holds the commands that made that installation, with the folder and the password as settings; in this form it was only checked for syntax.

Everybody signs in as `<name>@$CODE.test` with the password in `$TEST_DIR/password`. A second `CODE` gives a second, clean customer in the same installation in half a minute: use it when a test spoiled the data.

| Who | Role |
| --- | --- |
| tariq, danish | tenant administrators (a sensitive change of one waits for the other) |
| sana, omar | HR administrators, also employees |
| hamza (Production), rabia (Sales) | line managers |
| ayesha, bilal, nadia, usman | employees of hamza |
| kiran | recruiter, employee of sana |
| farah, faisal, imran | payroll manager, payroll approver, executive; no employee record |

Zara is an employee without a sign-in. The dates in `seed.py` are December 2026.

Helpers (run them from a script in the folder `run/`, with the same two variables set; do not commit your scripts):

- `company.py`: `Company().tryc('ayesha','GET',path)` gives (status, answer); `tasks` and `decide` work the approvals; `c.setting(key, value)`; `c.sql(...)` to look, never to change.
- `browser.mjs`: `as('ayesha', {lang:'ur', width:390, scale:2})`, `go`, `txt` (the words on the page), `pick` (choose in a list), `dlg` (read a dialog), `shot`.
- `phone.py`: the requests the phone app sends (sign-in with a device, commands with their key and time).
- `candidate.py`: the careers page as a candidate, with the code read from the test mailbox `$TEST_DIR/inst/mails`.

## Traps

- **Give everybody the role `business_user` too** (`seed.py` does). Without it the bell and the general pages fail, and you report a fault that is none.
- **The licence draft "enterprise" leaves out** recruitment, field tasks, employee relations and the phone app. `tenant.sh` adds them. A page that says "not in your licence" is a missing key, not a missing page.
- **The hosts run as the user `erp`.** A folder under `/root` or a scratchpad cannot be read by them: use `/srv`.
- The link of the first administrator is printed by `tenant.sh`, all others are e-mailed. The second administrator comes from an operator command (`second-admin.sh`): alone, the first one can give no sensitive role.
- Nobody links, pays or changes their own record: let `omar` do it for `sana`.
- Payroll needs a bank with a prefix, a pay group on every person and "go-live" of HR; otherwise a run stops with a list of reasons.
- Settings come into force after about a second. Access tokens live five minutes; the helpers sign in again.
- Nightly jobs: ask for them in the job centre as `tariq` (Administration > Background jobs) instead of waiting.
- Too many wrong passwords in a row lock an account for a while. Keep one browser page per person open instead of signing in for every picture.
- Do several people at the same moment with threads, five times or more. Once proves nothing.
- Commands longer than two minutes are cut off: run them in the background, or a namespace at a time.

## What the automatic tests do not tell

They pass while a role is stuck, because they put rows directly into the database, give one person several roles, or feed the page made-up answers. The serious differences were all found this way:

1. Do the whole way on the pages, as the shipped role, with nothing prepared in the database.
2. After every "Save", read the thing again as the next person in the chain.
3. Look for lists that are empty without a message and buttons that stay grey, and ask the server the same as that person.
4. Look for something the server can do and no page offers, and the other way round.
5. Type what people type: capitals, "60,000", yesterday, an empty field.

When something looks wrong, check the code or the server's answer before it becomes a difference, and check it again at the end.

## Make the cases

1. `python3 docs/testing/tools/test_index.py --out index.json` lists all automatic tests with the requirements in their names. Search there; the names in `auto=[...]` must be exact.
2. Copy `source/recruitment.py` to `source/<chapter>.py`: `NAME`, `PREFIX`, `TITLE`, `CHAPTER`, the cases with `c(function, requirements, title, role, preparation, steps, expected, via=, area=, prio=, auto=)`, then `GAPS`, `PARTIAL`, `EXPECTED_FAIL`, `HOWTO`.
3. `python3 docs/testing/tools/make_cases.py docs/testing/tools/source/<chapter>.py --check`, then without `--check`. It refuses unknown requirements and test names and writes `cases/<chapter>.xlsx` and `.csv` (needs `pip install openpyxl==3.1.5`).

A case says what the product should do. It may fail today; then its number stands in `EXPECTED_FAIL` with the difference. Requirements come from `docs/registers/requirements.csv` (column release 1.0 or 1.1). A business rule (BR-) has no row there: count it with its requirement.

Requirements to start from: FR-HRM-PRF (11), -LND (10) and -WFP (3) for performance, learning and planning; FR-HRM-ERL (8), MOB-102, MOB-140, NTF-13 and WSP-17 for employee relations. Search the register for more, read `docs/release/release-1-findings.csv`, and leave out what the product owner moved to Release 1.3 (say so in the chapter).

## Make the document

- A Claude Doc named "Release 1 functionality: <chapter>". Make the outline first with a waiting block per section, then fill one block at a time (about ten functions each).
- Every function has the same headings: Purpose, Who uses it, Where, Steps, Rules and limits, Approvals, Notices, Settings, Effect on other modules, What it does not do, Requirements.
- Then: Differences between plan and product (tables A, B, C, D), Works as built but good to know, Each requirement at a glance, What we could not check, Test cases for this chapter.
- **Fix the numbers of the differences before writing**, in the case file. The document, the cases and the report use the same numbers.
- Pictures last: page width 1240, `scale: 2`, cut to the part that matters, a caption that says what to see. Look at each one before it goes in. The upload takes files only from the session's scratchpad.
- Short sentences, the words of the screen in quotation marks, no code names. Compare the counts in the text with the output of `make_cases.py` at the end.
