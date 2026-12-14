# ADR mobile stack: React Native with Expo for the Android app

Status: **PROPOSED. MD-01 is not decided.** "Proposed" becomes "decided" only when the product owner confirms in the pull request of S1.65a (S1.65 item 1, D-39). This record is the spike's result (slice S1.65a, CR-142, R-810 to R-819), written by a coding session that has **no phone and no hardware-accelerated emulator**: the evidence it can give is stated plainly in section 3.

## 1. Context
MD-01 (spec 06a): cross-platform with shared code, **confirmed by a spike on four capabilities**: an encrypted local database, background sync, camera capture and secure storage. The architecture reference already names React Native (Expo) for the mobile client. Android only for 1.1 (R-622); no iOS code and no iOS-only dependency is introduced. D-09: permissive licences only. FR-HRM-MOB-02: the app holds no business rule the server does not enforce. FR-HRM-MOB-05 and document 13 section 22 / FR-UX-MOB-09: cold start under 3 seconds, transitions under 300 ms, 60 frames per second on a mid-range Android phone.

## 2. Decision proposed
**React Native 0.88 with Expo SDK 58 (managed workflow with prebuild), TypeScript 6 strict, Hermes**, in a pnpm workspace `mobile/` beside `web/`. Chosen because it passes the licence rule (MIT throughout), reuses what the web already has as data (design tokens, message catalogues, the API contract) and the team's TypeScript skills, builds a release package without Android Studio (Gradle in CI), and every capability the spike needed exists as a maintained module. The alternative that remains if the device proof fails is native Kotlin (Jetpack Compose); it is not proposed.

| Capability (MD-01) | Package (licence) | What the spike proves |
| --- | --- | --- |
| Encrypted local database | `expo-sqlite` 58.0.19 (MIT) built with `useSQLCipher: true`: SQLCipher Community Edition (BSD-style, Zetetic) over SQLite (public domain), OpenSSL 3.3.2 through `io.github.ronickg:openssl` (Apache-2.0, see 4) | `databaseProbe`: write and read back with a 256-bit key, then open the same file with a wrong key and require the refusal (OFF-02). Unit tested with an in-memory model of both an encrypting and a non-encrypting engine; the real engine is in the release package (`libexpo-sqlite.so`, `libcrypto.so`). |
| Secure storage | `expo-secure-store` 58.0.4 (MIT): values encrypted with a key in the Android Keystore | `secureStoreProbe`: store, read back, delete, confirm gone. |
| Camera capture | `expo-camera` 58.0.15 (MIT) over CameraX (Apache-2.0), **barcode and document scanning switched off** | `cameraProbe` (permission) and a live preview in the spike screen. |
| Background sync | `expo-background-task` 58.0.14 and `expo-task-manager` 58.0.15 (MIT) over AndroidX WorkManager (Apache-2.0) | `backgroundProbe`: the system's status is "available" and the task registers. The platform schedules the run (at best every 15 minutes, never exact): the sync engine of S1.65c must not depend on it for anything the person is waiting for. |
| Biometric unlock (S1.65b) | `expo-local-authentication` 58.0.3 (MIT) over AndroidX Biometric | present in the build (permission `USE_BIOMETRIC`); used in S1.65b. |

Also in the build: `expo-crypto` (random keys), `expo-localization`, `expo-file-system`, `expo-build-properties`, `expo-status-bar` (all MIT). **Not in the build, on purpose:** `expo-notifications` (it carries Firebase and Google Play services, see 4); any Google ML Kit; any plain-storage package (the lint rules refuse them).

## 3. Evidence, and what is still missing
**Measured in this session** (arm64-v8a release package, debug signing, Expo SDK 58, `minSdkVersion` 26, `compileSdk` 37, `targetSdk` 36; numbers in `docs/performance/S1.65-mobile.md`):
- The release package builds from a clean checkout in about 3.5 minutes after the first download (`pnpm build:android`; CI part `mobile-build`).
- Package size, native libraries, permissions and the Hermes bundle are in the performance note; the size budgets are proposals (R-815) because document 13 gives none.
- 20 unit tests of the client layer, the probes and the lint rules (Jest), and **16 contract tests** (eight scenarios, each with the current and the previous client) of the client layer against a real host and database (`MobileContractTests`).

**Not measured, not proven, and said so (R-814):** the four probes have **not yet run on an Android emulator or phone**; start time, memory and idle battery on a low-end profile are **not measured**. This container has no KVM and no device. The manual workflow `.github/workflows/mobile-device-test.yml` (script `mobile/scripts/device-spike.sh`) installs the package on an emulator image of a chosen API level and hardware profile, starts the app cold three times, runs the four checks through the screen (it fails unless the screen reports all four as passed), and uploads start times, memory, package size and a screenshot. **MD-01 should be confirmed only after that workflow, or a real low-end phone, has passed.** If any capability fails there, this ADR must be amended to recommend the alternative and the slice stops for the product owner (S1.65 finding 1).

## 4. Findings that need a decision or confirmation
1. **Google components against D-09 (R-813, decision needed before S1.65c).** With the library defaults, the spike's first release build contained Google Play services, Firebase and ML Kit (from expo-camera's barcode and document scanners and from expo-notifications). Those are Google-licensed binaries, not permissive open-source licences. This slice removes them (scanners off, `expo-notifications` left out) and `scripts/native-check.mjs` fails the build if they return. Push through Firebase Cloud Messaging (R-716) needs them on the phone: the product owner must choose (a) a named exception treating them as the device vendor's platform, (b) a push channel without Google components for the private build (for example UnifiedPush, Apache-2.0), or (c) no push in 1.1. Recommendation: (a) for the store build, (b) for the private build.
2. **OpenSSL packaging licence (R-812).** The Maven artifact that supplies OpenSSL 3.3.2 to SQLCipher declares "Dual OpenSSL and SSLeay License" in its POM, but its bundled `LICENSE.txt` is Apache-2.0, which is what OpenSSL 3 upstream is. Recorded as Apache-2.0 on that evidence; to be confirmed before the first release.
3. **Expo SDK 58 requires Android API 37 to compile** (R-819). The floor stays Android 8 (API 26) as a placeholder until the pilot device survey (`docs/runbooks/mobile-support.md`).
4. **QR setup without ML Kit.** The tenant endpoint may be given by a scanned QR code (S1.65 finding 7). With barcode scanning off, S1.65b decodes the QR from a captured photo with a permissive library (candidates: `jsqr`, Apache-2.0; `zxing-wasm`, MIT, already used by the web). **Chosen in S1.65b (R-852):** `jsqr` 1.4.0 (Apache-2.0) over `jpeg-js` 0.4.4 (BSD-3-Clause), both pure JavaScript; `zxing-wasm` was not taken because Hermes runs no WebAssembly. The stack did not change: S1.65b added only a local Kotlin module of the app (`apps/app/modules/erp-security`) and pure JavaScript packages.

## 5. Consequences
- `mobile/` is a workspace of its own (R-811): web's lockfile, gates and CI are untouched; tokens and catalogues are shared as data.
- The API client layer is plain TypeScript with injected ports (transport, clock, token store, key-value store, hash), so the same code runs in the app and in the contract tests under Node (R-817). The app holds no endpoint logic of its own.
- CI gains two path-filtered parts and the contract tests join the integration shards (R-816). Every package and every native library is licence checked; a new native group fails the build until reviewed.
- Hermes bytecode and the small spike keep the start path light; the real start-time budget is checked on the device workflow.

## 6. What the product owner is asked to do
Confirm or refuse MD-01 in the pull request (after the device workflow has run, or say you accept the proposal on the build evidence alone); rule on the Google components (finding 1); supply the Android device survey and, if one exists, a low-end phone for the measurements.
