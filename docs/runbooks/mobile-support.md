# Supported Android versions and devices (slice S1.65a; MD-03, FR-HRM-MOB-05)

## The rule (recommendation of S1.65, finding 4; per CR-083 it stands as the ruling)
**A rolling window of the last five Android major versions at the time of each release, reviewed at every release.** The window is written into the release
notes of every release. A release never drops a version that is still inside the window; a version leaves the window only at a release.

## The floor today: a placeholder, not a decision
Until the product owner supplies a pilot device survey, the floor is **Android 8.0 (API 26)**. This is a **placeholder** recorded as such in the release notes
(S1.65 finding 4); it is the minimum the technology stack supports (`minSdkVersion` 26 in `mobile/apps/app/app.json`), not a measured choice. Today's rolling
window of five major versions (Android 12 to 16, dated 2026-12) is *narrower* than this floor; the two are reconciled at the first release from the survey:
the floor is the lower of "oldest version in the window" and "oldest version the survey says the customers' staff still carry", never below API 26.

## What the product owner supplies
1. A short **device survey** from the pilot customers: Android versions and device models of the people who will use the app (a list or a spreadsheet is enough).
2. The **reference low-end device** for the measurements of `docs/performance/S1.65-mobile.md` (a real phone, if one exists; the emulator profile is used until then).

## What the server enforces
The lowest and current **app** versions are settings (`itg.mobile.min_version.android`, `itg.mobile.current_version.android`, `itg.mobile.update_mode`; S1.61a/b):
below the lowest, every request is answered 426 and the app shows the update screen. The operating-system floor is the package's `minSdkVersion`: a phone below it
cannot install the package. Changing the floor is a code release (a new package), never a setting.

## Review at each release (checklist line in `docs/release/`)
- [ ] The window of five major versions is recomputed and written in the release notes.
- [ ] The floor is compared with the survey and the placeholder note is removed or kept.
- [ ] The reference device list and the measurements are refreshed (`docs/performance/S1.65-mobile.md`).
- [ ] `minSdkVersion` in `mobile/apps/app/app.json` matches the written floor.
