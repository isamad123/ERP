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
Create the store developer account and the app listing; fill in the privacy questions with the table below; upload the signed bundle to the internal test track first; promote after the checks in section 6. Listing text and screenshots are the owner's.

**What to declare (R-1808; check it again whenever a function is added).** A wrong answer here is a false statement to the store and to employees.

| Question | Answer |
| --- | --- |
| Precise and approximate location | **Collected**, only while the app is open and only at a punch or a task step the company set up for it, after the person has seen the company's notice; optional for the company; never in the background |
| Name, e-mail, telephone, employee number, identity number (masked) | Collected: the employer's own staff record |
| Pay, bank account (masked until revealed), claims and loans | Collected: shown to the person, not kept on the phone unless the company allows it |
| Photographs and files | Collected when the person takes or picks one (task evidence, documents, profile picture) |
| Messages and texts the person writes | Collected: requests, helpdesk tickets, task comments, survey answers, a grievance, a resignation and the exit interview. A grievance, an exit form and a survey answer are never kept on the phone |
| Device or other identifiers | A random installation number and the push address (Google Firebase Cloud Messaging) |
| Fingerprint, face, contacts, calendar, messages, browsing, advertising number | Not read |
| Crash reports, analytics, advertising | None |
| Sent to whom | The employer's own ERP server (hosted by the vendor for a cloud customer). Google receives the push address and, with each push, a title key, a link and a language; for an on-premises customer these pass through the vendor's push relay, which keeps none of them. Setting up by company code asks the vendor's lookup for the server's address |
| Encrypted in transit; can the person ask for deletion | Yes; through the employer (privacy tools, S1.53a). Signing out erases the phone's copy |

## 5. Private package
The signed APK or AAB is hosted by the customer's IT or by the vendor on a link the customer controls. Steps for IT: download, check the SHA-256 shown next to the file, install through their device manager, and set the managed configuration (`docs/runbooks/mobile-setup.md`, keys `tenant_host` and `tenant_code`). A new version is installed over the old one with the same signing key; the data on the phone stays. The app tells the person to install the new package when the server's policy asks for it (prompt or forced).

## 6. Minimum-version rollout
1. Publish the new version (store track or private link).
2. Wait until the people who matter have it (the Phones tab of the user record and the sync health page show app versions).
3. Raise `itg.mobile.min_version.android` only after most phones have the new version; a phone below it is refused with the update screen on its next request. Raise the "current version" first to get the soft prompt.
4. Never raise the minimum past a version not yet published to the customer's channel.

## 7. Release gates (ROA-01 to ROA-04)
- The **previous-version contract test** passes: the pinned previous client in `tests/Mobile/previous` runs the baseline scenarios against the current server (`MobileContractTests`, ROA-02). At each release the pin is replaced by the released client layer.
- All required checks of the pull request are green: `build-and-test`, `web`, `tenant-isolation`, and for mobile files `mobile-checks` and `mobile-build`.
- **No open severity-1 or severity-2 defect** and **no open privacy or security review finding** (ROA-04) on the release's list; the owner signs the list.
- Emulator run (manual workflow `mobile-device-test.yml`, never required) on the lowest supported Android version and the newest: sign-in, lock, wipe, offline capture and sync (R-814).
- The supported Android versions are reviewed (`docs/runbooks/mobile-support.md`); until the owner supplies a device survey the floor is the placeholder Android 8 (API 26).
- Nothing of the app is copied to a cloud backup or to a new phone: `pnpm build:android` reads the backup and transfer rules of the package itself and fails when they are weaker (R-1803).
- Firebase file present for the real build, absent for CI builds.
- The release checklist `docs/release/release-checklist-1.1.md` is complete.
