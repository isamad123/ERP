# Releasing the Android app (slice S1.65c item 20; FR-HRM-MOB-06, ROA-01 to ROA-04; R-773, R-772, R-916)

The app is built from `mobile/` (React Native with Expo). One code base gives two packages: the **store** build and the **private** package. Nobody's signing key, store password or Firebase file is ever in the repository.

## 1. What a release is
- **Version:** `mobile/apps/app/app.json` `expo.version` (shown in Settings and sent at sign-in) and `expo.android.versionCode` (a whole number that only goes up). The server compares the version with `itg.mobile.min_version.android` and the current version of the mobile policy (S1.61): below the minimum the app shows the update screen and the server answers 426.
- **Package name:** `com.miworx.erpplatform.mobile` (R-773). It never changes after the first store publication.
- **Variants:** `ERP_DISTRIBUTION=store` (default) or `ERP_DISTRIBUTION=private` at build time. The only difference is the update text: the store build says to update from the store; the private build says to ask IT for the new package. The app never installs an update by itself.
- **Functions of a private package (S1.78c item 8, R-1416):** a private build may carry fewer functions: `ERP_DISTRIBUTION=private ERP_FEATURES=attendance,leave,profile,documents pnpm build:android` (codes: `attendance`, `leave`, `tasks`, `profile`, `documents`, `pay`, `learning`, `performance`, `jobs`, `benefits`). `scripts/features.mjs` (run by `prepare-sources`) writes the module list `apps/app/src/features/chosen.g.ts`; the functions not named are not in the package at all. Nothing else changes: the licence check at run time is the same, and a function the licence offers but the package does not carry shows "not available", never a blank page. A store build always carries every function (a list there is refused), and so does a private build without `ERP_FEATURES`. Use it only for a customer who wants a smaller package; the licence, not the package, decides what a person may use.
- **Texts (S1.78c item 6, R-1414):** the English and Urdu texts are two asset files of the package (`en.catalog`, `ur.catalog`, about 22 KB and 26 KB compressed), read at start, not part of the JavaScript bundle. Nothing to do at release; `pnpm budget` fails if a text is ever compiled back into the bundle.

## 2. Builds (from the repository root)
1. `cd mobile && pnpm install --frozen-lockfile && pnpm lint && pnpm typecheck && pnpm test && pnpm contrast && pnpm gates && pnpm bundle && pnpm budget`.
2. `python3 build/licence-gate.py --npm mobile` and `python3 build/i18n-gate.py` (the app's texts are covered).
3. `pnpm build:android` builds the release APK with **debug signing only** (CI does the same, part `mobile-build`) and writes `apps/app/android/native-dependencies.txt`; `node scripts/native-check.mjs apps/app/android/native-dependencies.txt` must pass (a library group nobody reviewed fails it).
4. **The production package is signed outside the repository**, on the vendor's build machine, with the vendor's upload key (store build) or the customer-agreed key (private package). The keystore and its passwords are kept by the vendor's key owners in the vendor's secret store; `scripts/gates.mjs` and gitleaks fail the build if one is committed.

## 3. Push (Firebase Cloud Messaging, R-772)
Push needs the company's Firebase project file (`google-services.json`). It is **supplied at build time, never committed**:
1. The product owner creates two Firebase projects (test and real) under the company's own Google account (two or more named owners) and registers the Android app with the package name above.
2. The file is handed to the build through the secure credential flow of the build environment and named by `ERP_GOOGLE_SERVICES_FILE` (an absolute path on the build machine).
3. Without the variable the build still succeeds, and the app reports "notifications are not enabled by your company". With it, `app.config.js` adds the file to the Android project.
4. The server side (the provider adapter, R-716, and the vendor relay for on-premises customers, R-728) is separate and must be set up before push works end to end.
The exception to D-09 covers push messaging only (Firebase Cloud Messaging and the Google Play services it needs). Analytics, Crashlytics, ML Kit and every other Google service stay refused by `native-check.mjs`.

## 4. Store steps (the owner's, not built here)
Create the store developer account and the app listing; fill in the privacy questions with the tables below; upload the signed bundle to the internal test track first; promote after the checks in section 6. Listing text and screenshots are the owner's.

**What to declare (R-1808; check it again whenever a function is added).** A wrong answer here is a false statement to the store and to employees.

How to read the table (Google's help page "Provide information for Google Play's Data safety section", read on 2026-12-24; read it again when you fill in the form):
- Google calls data **collected** when the app **sends it off the phone**. The first table is what the app sends: declare every row. The second table is what the app only receives and shows: the form does not count it as collected, but the privacy notice for employees must name it.
- **Required** means that the person cannot use the app, or cannot do what their company asks, without giving it. **Choice** means that everybody can use the app without giving it.
- Nothing is "processed ephemerally": the employer's server keeps it.
- An app that is only offered privately to one organisation does not need the form. Use the tables for that customer's privacy notice.

**1. What the app sends (declare as collected)**

| Data | Type in the form | Required or choice | What it is for |
| --- | --- | --- | --- |
| Position, precise and approximate, with its accuracy and whether the phone says it is simulated. Only while the app is open, one position at each punch or task step the company set up for it, after the person has seen the company's notice; never in the background (the work-time trail in the next row is the one exception). Companies can leave it off | Location: precise location, approximate location | Required (a company may refuse a punch without it) | App functionality; fraud prevention, security and compliance |
| **Work-time trail** (only a company that licenses it and switched it on, only people it chose who accepted its notice): the position every few minutes between check-in and check-out, also while the app is not on the screen, always with a standing notification; when recording was interrupted and why | Location: precise location | Choice (the person may decline or take the yes back at any time) | App functionality |
| User name or e-mail at sign-in | Personal info: user IDs, e-mail address | Required | App functionality; account management |
| Telephone and e-mail the person changes in their profile | Personal info: phone number, e-mail address | Choice | App functionality |
| **Home address** the person changes in their profile | Personal info: address | Choice | App functionality |
| **Marital status** the person changes in their profile | Personal info: other info | Choice | App functionality |
| **Other people's data:** the name, relation and telephone of dependants and emergency contacts, and the date of birth of dependants, typed by the person | Personal info: name, phone number, other info | Choice | App functionality |
| **Proof files of a leave request, which can be medical papers** | Health info; files and docs; photos | Choice (a company may ask for proof for some kinds of leave) | App functionality |
| Photographs and files the person takes or picks: profile picture, documents for the employee file, proof for a correction, task evidence, handover evidence | Photos; files and docs | Choice | App functionality |
| Name and signature of the person who receives a delivery or a finished task, where the task asks for it | Personal info: name; photos | Choice | App functionality |
| **Attendance:** punches with their time, and corrections with the reason | Personal info: other info; app activity: other user-generated content | Required | App functionality |
| **Leave** requests with dates and reason; an approver's decisions and comments | the same | Choice | App functionality |
| **Performance:** progress on goals, review answers about oneself and about colleagues, comments. **Learning:** enrolments. **Job applications** inside the company with the answers given. Votes and survey answers. Assets confirmed or returned | the same | Choice | App functionality |
| Requests, helpdesk tickets and their messages, task comments, a grievance, a resignation and the exit interview | Messages: other in-app messages; app activity: other user-generated content | Choice | App functionality |
| Words typed into the search and the staff directory | App activity: in-app search history | Choice | App functionality |
| A random installation number and the push address (Google Firebase Cloud Messaging) | Device or other IDs | Required | App functionality; fraud prevention, security and compliance |
| **Phone model, Android version, app version, and whether the phone looks rooted or is an emulator**, at every sign-in and renewal of the sign-in. The server also records the internet address | Device or other IDs (the form has no closer type) | Required | Fraud prevention, security and compliance |

**The foreground service (R-2260; Google's "Foreground service" declaration in the console).** The package declares one service of type `location`. Say: "While an employee who accepted their employer's notice is at work, between check-in and check-out, the app records their route for their employer's field-work records. The employee starts it by checking in and ends it by checking out, can pause it where the employer allows, and sees a notification the whole time." The console also asks for a short video of the check-in, the notification and the check-out. The app does not ask for background location, so that declaration is not needed. The privacy policy of the listing must name the trail. **If the store refuses the service**, build with `ERP_WITHOUT_TRAILS=1`: the function, the service and its location permission are then not in the package, and customers who want trails get the private build (CR-199 section 5 item 10).

**2. What the app only receives and shows (name it in the privacy notice)**

| Data | Kept on the phone |
| --- | --- |
| Employee number, job, manager, qualifications, **date of birth, gender, marital status, nationality**, identity numbers (last four digits), home address, dependants and emergency contacts | No; a change the person could not send yet waits as a draft |
| Pay, payslips, salary history, loans, claims, tax certificates and benefits; bank account (masked until the person asks to see it) | No, unless the company allows a pay summary to be kept for some minutes. A payslip file is never written to the phone |
| Attendance months, tasks, announcements, learning, colleagues in the staff directory (name, job title, unit, work contacts) | Yes, in the encrypted store |
| The person's own documents and letters from the employer | Only a file the person marks to keep on the phone, where the company allows it; in the encrypted store |
| For managers and HR: the names, attendance, leave and requests of their team; for executives: totals | The executive totals only, for a limited time |

**3. The other questions**

| Question | Answer |
| --- | --- |
| Fingerprint, face, the phone's own contacts, calendar and messages, browsing, advertising number | Not read |
| Crash reports, analytics, advertising | None |
| Sent to whom | The employer's own ERP server (hosted by the vendor for a cloud customer). Google receives the push address and, with each push, a title key, a link and a language; for an on-premises customer these pass through the vendor's push relay, which keeps none of them. Setting up by company code asks the vendor's lookup for the server's address |
| Is data "shared" | Google does not count a service provider that works on the developer's instructions as sharing. **The owner confirms with counsel** how to answer for a customer that runs its own server: there the employer, not the vendor, receives the data |
| Kept on the phone | A grievance, an exit form and a survey answer never. What the person entered and the app could not send yet (punches, requests, drafts, task photographs) waits in the encrypted store, as does everything in table 2 marked as kept |
| Encrypted in transit; can the person ask for deletion | Yes; through the employer (privacy tools, S1.53a), who must keep some records by law. Signing out erases the phone's copy |

## 5. Private package
The signed APK or AAB is hosted by the customer's IT or by the vendor on a link the customer controls. Steps for IT: download, check the SHA-256 shown next to the file, install through their device manager, and set the managed configuration (`docs/runbooks/mobile-setup.md`, keys `tenant_host` and `tenant_code`). A new version is installed over the old one with the same signing key; the data on the phone stays. The app tells the person to install the new package when the server's policy asks for it (prompt or forced).

## 6. Minimum-version rollout
1. Publish the new version (store track or private link).
2. Wait until the people who matter have it (the Phones tab of the user record and the sync health page show app versions).
3. Raise `itg.mobile.min_version.android` only after most phones have the new version; a phone below it is refused with the update screen on its next request. Raise the "current version" first to get the soft prompt.
4. Never raise the minimum past a version not yet published to the customer's channel.

### Before the first customer switches work-time trails on: what only a real phone can prove (S1.81e; review `docs/reviews/S1.81e-review.md`)
No test here or in CI shows these; the emulator runs only the service in a small test app. One working day on two phones of different makers, with the release package, each line ticked with phone, Android version and result:
- [ ] The whole app: sign in, check in, record, lock, swipe the app away, open it again, check out. Every screen opened once, because a release leaves out parts of React Native.
- [ ] Check out without a connection, lock, connect, unlock: the notification does not come back.
- [ ] Withdraw without a connection after the app was closed and opened again: the notification goes at once, and the company sees the answer once there is a connection.
- [ ] The maker's battery saver (Samsung, Xiaomi, Oppo, Vivo, Infinix, Tecno) lets the service live through a day; where it does not, the day shows the gap "the app was stopped".
- [ ] How often a place is really taken, indoors and outdoors (a five-minute rule may give one every seven and a half), and how much battery a day costs.
- [ ] The notification swiped away on Android 14 and later (it comes back), switched off by its channel (recording stops and the app says so), and on the lock screen.
- [ ] The location allowed "only this time", and the permission taken back while recording.
- [ ] The phone asleep at the latest end and at the end of a pause (nothing recorded after either), a restart during a session, and one phone each of Android 8 to 13 where customers have them.
- [ ] A full phone: recording stops, the app stays open, and the gap is shown later.

## 7. Release gates (ROA-01 to ROA-04)
- The **previous-version contract test** passes: the pinned previous client in `tests/Mobile/previous` runs the baseline scenarios against the current server (`MobileContractTests`, ROA-02). At each release the pin is replaced by the released client layer.
- The **frozen calls** of every released app get the answers they got (`tests/Contracts/mobile`, S1.76a); at each release the new version is frozen with `pnpm contract:record --release <version>`.
- `pnpm assurance` (offline matrix and replay, `docs/runbooks/mobile-assurance.md`) is green on the release candidate, and the `offline` job of `mobile-device-test.yml` on API levels 26 and 34.
- All required checks of the pull request are green: `build-and-test`, `web`, `tenant-isolation`, and for mobile files `mobile-checks` and `mobile-build`.
- **No open severity-1 or severity-2 defect** and **no open privacy or security review finding** (ROA-04) on the release's list; the owner signs the list.
- Emulator run (manual workflow `mobile-device-test.yml`, never required) on the lowest supported Android version and the newest: sign-in, lock, wipe, offline capture and sync (R-814).
- The supported Android versions are reviewed (`docs/runbooks/mobile-support.md`); until the owner supplies a device survey the floor is the placeholder Android 8 (API 26).
- Nothing of the app is copied to a cloud backup or to a new phone: after building, `pnpm build:android` reads the package's merged manifest and the rules file it was built from (`res/xml/erp_no_transfer.xml`), not the finished package, and fails when they are weaker (R-1803). It builds the APK only: for a store bundle (AAB) look at the rules inside the bundle by hand.
- Firebase file present for the real build, absent for CI builds.
- The release checklist `docs/release/release-checklist-1.1.md` is complete.
