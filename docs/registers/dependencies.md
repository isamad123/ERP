# Dependency register

Only permissive licences (MIT, Apache-2.0, BSD, ISC, PostgreSQL, Zlib). Anything else needs a decision.

| Package | Version | Licence | Used by | Added in slice |
| --- | --- | --- | --- | --- |
| xunit.v3 | 4.0.3 | Apache-2.0 | all test projects (test framework) | S1.01 |
| Microsoft.Testing.Extensions.HangDump | 2.5.2 | MIT | Erp.IntegrationTests (names a test that stops answering and ends the run, R-1697; same version as the test platform xunit.v3 brings); brings Microsoft.Diagnostics.NETCore.Client 0.2.607501 (MIT); test only, never shipped | CI, R-1697 |
| NetArchTest.Rules | 1.3.2 | MIT (no licence in package metadata; verified from repository LICENSE, recorded as gate override) | Erp.ArchitectureTests | S1.01 |
| Mono.Cecil | 0.11.6 | MIT | Erp.ArchitectureTests (IL scan for clock calls and tenant_id members) | S1.01 |
| Npgsql | 10.0.3 | PostgreSQL | Erp.IntegrationTests; tools/Erp.CodeGen (`dictionary` command reads the live database; S1.02, recorded by CR-052) | S1.01 |
| Testcontainers.PostgreSql | 4.16.0 | MIT | Erp.IntegrationTests (used only when ERP_TEST_PG is unset) | S1.01 |
| Npgsql.EntityFrameworkCore.PostgreSQL | 10.0.3 | PostgreSQL | Erp.BuildingBlocks.Infrastructure (EF Core mapping of generated entities); brings Microsoft.EntityFrameworkCore, .Relational, .Abstractions, .Analyzers 10.0.4 (MIT) and Microsoft.Extensions.* 10.0.4 (MIT) | S1.02 |
| YamlDotNet | 18.1.2 | MIT | tools/Erp.CodeGen (reads docs/data-design/*.yaml) | S1.02 |
| Microsoft.AspNetCore.TestHost | 10.0.4 | MIT | Erp.IntegrationTests (in-process API tests of the generated endpoints) | S1.02 |
| Microsoft.AspNetCore.Authentication.JwtBearer | 10.0.4 | MIT | Erp.Host.Api (validates signed tokens; the token's customer must match the host, FR-KRN-TEN-04); brings Microsoft.IdentityModel.* and System.IdentityModel.Tokens.Jwt 8.0.1 (MIT) | S1.03 |
| NSec.Cryptography | 26.4.0 | MIT | Erp.Kernel.Infrastructure (Argon2id password and recovery-code hashing, S1.05 build item 1); brings libsodium 1.0.22 (ISC, native library) | S1.05 |
| Microsoft.IdentityModel.JsonWebTokens | 8.0.1 | MIT | Erp.Kernel.Infrastructure (issues ES256 access tokens, S1.05); same version JwtBearer already brought in S1.03 | S1.05 |
| MailKit | 4.18.2 | MIT | Erp.Kernel.Infrastructure (SMTP adapter of e-mail notifications and IMAP reading of the bounce mailbox, S1.11b2, ruling Q10); brings MimeKit 4.18.2 (MIT), BouncyCastle.Cryptography 2.7.0 (MIT) and System.Security.Cryptography.Pkcs 10.0.13 (MIT) | S1.11b2 |
| SSH.NET | 2026.0.0 | MIT | Erp.Kernel.Infrastructure (SFTP adapter of the scheduled file exchange, S1.74d, R-1520); uses BouncyCastle.Cryptography 2.7.0 (MIT, already brought by MailKit). Was test-only before (Testcontainers) | S1.74d |
| OpenSSH server `sshd` (test machines only, run as a process) | any current | BSD | The real SFTP server of `tests/Erp.IntegrationTests/FileExchange`; never shipped | S1.74d |
| AWSSDK.S3 | 4.1.0 | Apache-2.0 | Erp.Kernel.Infrastructure (S3-compatible file store, S1.11c1, ruling Q20); brings AWSSDK.Core (Apache-2.0) | S1.11c1 |
| Sylvan.Data.Csv | 1.4.4 | MIT | Erp.Kernel.Infrastructure (streaming CSV read and write for imports and exports, S1.16a, ruling Q3) | S1.16a |
| Sylvan.Data.Excel | 0.5.8 | MIT | Erp.Kernel.Infrastructure (streaming .xlsx read and write for imports and exports, S1.16a, ruling Q3) | S1.16a |
| Scriban | 7.6.1 | BSD-2-Clause | Erp.Kernel.Infrastructure (sandboxed document templates, S1.11c2, KRN-DOC-05); no dependencies | S1.11c2 |
| PuppeteerSharp | 25.18.1 | MIT | Erp.Kernel.Infrastructure (drives the server's headless Chromium to print HTML to PDF, S1.11c2, ruling Q17); brings Microsoft.Bcl.AsyncInterfaces and Microsoft.Extensions.Logging.Abstractions (MIT) | S1.11c2 |
| PdfPig | 0.1.16 | Apache-2.0 | Erp.Hrm.Infrastructure (reads the text of a candidate's PDF resume for the local resume reader, S1.66b item 10, R-935); no dependencies | S1.66b |
| QRCoder | 1.8.1 | MIT | Erp.Kernel.Infrastructure (QR codes in documents as SVG, S1.11c2); no dependencies | S1.11c2 |
| Noto Sans, Noto Nastaliq Urdu (font files) | 2017-2022 releases | SIL OFL 1.1 | Embedded in Erp.Kernel.Infrastructure for PDF output (S1.11c2, ruling Q18, CR-045: OFL allowed for fonts only); licence text beside the files | S1.11c2 |
| Chromium (server tool, not a package) | any current stable | BSD-3-Clause with bundled open licences | Installed on API and worker servers like pg_dump; not built into the product (S1.11c2, ruling Q17; `docs/runbooks/pdf-rendering.md`) | S1.11c2 |
| nginx 1.24, certbot 2.9, restic 0.16 (server tools of the single-server runbook, not packages) | Ubuntu 24.04's | BSD-2-Clause, Apache-2.0, BSD-2-Clause | Installed by `deploy/server/machine.sh` on a machine with several installations; run as programs, nothing of them is in the product (CR-229, R-3213, R-3214) |
| Google Chrome (server tool on that machine, not a package) | current stable | Google's terms (free of charge, not open source) | Used instead of Ubuntu's `chromium`, which is a snap and does not run in a service; nothing of it is shipped (CR-229) |
| QPDF 11 (server tool, not a package) | 11.x | Apache-2.0 | Installed on API hosts like Chromium and pg_dump, run as a process to make the password-protected copy of a payslip PDF (AES-256); not built into the product (S1.40b, ruling Q3, D-09; `docs/runbooks/payslips.md`) | S1.40b |
| pypdf, cryptography (Python packages, test machines only) | 7.2.0, 50.0.2 | BSD-3-Clause; Apache-2.0 or BSD-3-Clause | The test PDF reader that opens a protected payslip with its password (`tests/Erp.IntegrationTests/Payslips`), installed in a virtual environment by the CI job `dotnet-integration`; never shipped or linked | S1.40b |
| poppler-utils `pdftotext` (test machines only, run as a process) | 24.x (Ubuntu package) | GPL-2.0-or-later | The test PDF text reader of the Urdu document checks (`tests/Erp.IntegrationTests/Documents/UrduDocumentTests.cs`): pypdf and pdfminer.six (MIT) cannot map the Nastaliq font's joined glyphs back to letters, poppler can. Installed by the CI job `dotnet-integration`; never shipped, linked or called by the product. **Copyleft exception to D-09 for a test tool: the approved by the product owner 2026-12-07 ("yes to all"): test-only exception, never shipped.** | S1.19b |
| TypeScript (npm `typescript`) | 6.0.2 | Apache-2.0 | CI only: type-checks web/generated (`npx --yes typescript@6.0.2 tsc`); not shipped | S1.02 |
| gitleaks | 8.28.0 | MIT | CI only: secret scan (`.github/workflows/ci.yml`, config `.gitleaks.toml`); downloaded as a release binary and verified by sha256; not shipped | S1.11f1 |

Transitive packages (S1.01, all test-only; full list printed by `build/licence-gate.py`): xunit.v3.* and xunit.analyzers
(Apache-2.0); Microsoft.Testing.Platform, .MSBuild, .Extensions.Telemetry, .Extensions.TrxReport.Abstractions, Microsoft.ApplicationInsights,
Microsoft.Bcl.AsyncInterfaces, Microsoft.Extensions.*.Abstractions, Microsoft.Win32.Registry, System.Security.AccessControl,
Testcontainers, Docker.DotNet.Enhanced.*, BouncyCastle.Cryptography, SSH.NET, SharpZipLib (all MIT). Test-platform
telemetry is switched off in CI with `TESTINGPLATFORM_TELEMETRY_OPTOUT=1`.

Product projects use only Npgsql.EntityFrameworkCore.PostgreSQL and its dependencies (S1.02), Microsoft.AspNetCore.Authentication.JwtBearer
and its dependencies (S1.03), NSec.Cryptography and Microsoft.IdentityModel.JsonWebTokens (S1.05), MailKit (S1.11b2), SSH.NET (S1.74d), AWSSDK.S3 (S1.11c1), Scriban, PuppeteerSharp and QRCoder (S1.11c2), plus the shared .NET and ASP.NET Core frameworks (MIT). Encryption and signatures (AES-GCM, ECDSA P-256) use
the .NET base library only. Backups call the PostgreSQL client tools pg_dump and pg_restore (PostgreSQL licence) installed on the server. The Api projects reference the ASP.NET Core shared framework for minimal APIs.

## Web packages (slice S1.12a; product owner 2026-11-20, rulings Q1 and Q20, CR-064)
Pinned exactly in `web/package.json` files and `web/pnpm-lock.yaml`; versions are the newest release at least 14 days old
on 2026-11-20 unless the note says otherwise. The npm licence gate (`python3 build/licence-gate.py --npm web`) checks every
package, transitive ones included: packages shipped to browsers against the D-09 list, development-only packages against
the D-09 list, each with only the exceptions named below.

| Package | Version | Licence | Use | Shipped to browsers |
| --- | --- | --- | --- | --- |
| react, react-dom | 19.3.1 | MIT | Web framework | Yes |
| react-router | 8.5.1 | MIT | Screens and addresses | Yes |
| @tanstack/react-query (with @tanstack/query-core) | 5.107.1 (newest at least two weeks old on 2026-11-21; approved in S1.12 Q1) | MIT | Server data and caching of the web shell (S1.12b): session context, capabilities, bell, notification centre | Yes |
| @tanstack/react-virtual (with @tanstack/virtual-core 3.19.11) | 3.14.26 (newest at least two weeks old on 2026-11-22; approved in S1.12 Q1) | MIT | Row virtualisation of the grid (S1.12c, `web/packages/engine`): only the rows in view are drawn from 100 rows on | Yes |
| react-aria-components | 1.22.1 | Apache-2.0 | Accessible primitives (brings react-aria, react-stately, @internationalized/* , Apache-2.0) | Yes |
| @internationalized/date | 3.12.4 | Apache-2.0 | Date fields | Yes |
| react-intl | 12.1.6 | BSD-3-Clause | ICU message catalogues (brings @formatjs/*, MIT, and intl-messageformat, BSD-3-Clause) | Yes |
| lucide-react | 1.70.0 | ISC | Icons | Yes |
| uqr | 0.1.3 | MIT | QR code of authenticator enrolment (approved 2026-11-20) | Yes |
| @fontsource/inter, @fontsource/noto-naskh-arabic, @fontsource/noto-nastaliq-urdu | 5.3.0 | OFL-1.1 (fonts only, CR-045; named in the gate) | Screen fonts, WOFF2 split by script: Inter for English and numbers, Naskh for Urdu, Nastaliq only for the Urdu sign-in heading (S1.79a, CR-195; replaces @fontsource/noto-sans) | Yes |
| @expo-google-fonts/inter, @expo-google-fonts/noto-naskh-arabic, @expo-google-fonts/noto-nastaliq-urdu; expo-font | 0.4.3, 0.4.5, 0.4.2; 58.0.12 | MIT AND OFL-1.1 (the fonts OFL only, CR-045; named in the gate); MIT | Phone app's faces as TTF files put into the Android package by expo-font's build plugin (no code of theirs runs in the app): Inter for English and numbers, Naskh for Urdu, Nastaliq for the Urdu sign-in heading (S1.79d, CR-195) | Yes |
| tslib | 2.9.1 (transitive, React Aria) | 0BSD (CR-064, named in the gate) | Helper of React Aria | Yes |
| vite | 8.3.6 | MIT | Build (brings lightningcss, MPL-2.0, named in the gate) | No |
| @vitejs/plugin-react | 6.2.1 | MIT | Build | No |
| typescript | 6.0.3 (not 7.0.2: typescript-eslint supports up to 6.0; approved 2026-11-20) | Apache-2.0 | Type check | No |
| pnpm | 10.34.9 | MIT | Package manager (`packageManager` field, through corepack) | No |
| vitest | 5.1.0 | MIT | Unit and component tests | No |
| jsdom | 31.0.0 | MIT | Test DOM | No |
| @testing-library/react, @testing-library/dom, @testing-library/user-event | 16.3.3, 10.4.2, 14.6.8 | MIT | Component tests (@testing-library/dom approved 2026-11-20) | No |
| @playwright/test | 1.63.0 (not 1.65.0: must match the browser on the build machine; approved 2026-11-20) | Apache-2.0 | Browser end-to-end tests and screenshots | No |
| eslint, @eslint/js | 9.39.5 (not 10: eslint-plugin-jsx-a11y supports up to 9; approved 2026-11-20) | MIT | Lint (brings argparse, Python-2.0 / PSF-2.0, named in the gate, CR-064) | No |
| typescript-eslint | 8.72.1 | MIT | Lint | No |
| eslint-plugin-jsx-a11y | 6.10.2 | MIT | Accessibility lint | No |
| eslint-plugin-react-hooks | 7.1.1 | MIT | Lint | No |
| globals | 17.14.0 | MIT | Lint configuration (approved 2026-11-20) | No |
| stylelint | 18.0.0 | MIT | Style lint (brings @csstools/* MIT-0, lru-cache and minimatch BlueOak-1.0.0, mdn-data CC0-1.0, named in the gate, CR-064) | No |
| @types/react, @types/react-dom | 19.3.0 | MIT | Type definitions (approved 2026-11-20) | No |
| @types/node | 22.20.5 | MIT | Type definitions (approved 2026-11-20) | No |
| axe-core, @axe-core/playwright | 4.14.0 | MPL-2.0 (development only, S1.12 Q20; named in the gate) | Accessibility checks in browser tests | No |
| caniuse-lite (transitive) | lockfile | CC-BY-4.0 (data, development only, Q20; named in the gate) | Browser support data of build tools | No |
| language-subtag-registry (transitive) | lockfile | CC0-1.0 (data, development only, Q20; named in the gate) | Data of the accessibility lint | No |

Approved but not used yet (added with their part): @tanstack/react-table,
@tanstack/react-virtual, react-hook-form, zod, @hookform/resolvers (S1.12c); all MIT.

S1.12c note (2026-11-22, deviation r of CR-063): of the packages approved in ruling Q1, `@tanstack/react-table`, `react-hook-form`,
`zod` and `@hookform/resolvers` are not added. Sorting and filtering are done by the server, so the grid keeps its own
column state (order, width, shown) in about a hundred lines; the newest TanStack Table at least two weeks old is a new
major version (9). The form engine checks values straight from the generated validation schema
(`web/generated/validation/<table>.json`), so there is no second schema language to keep in step. Either can still be
added later under the Q1 approval.


S1.27a (2026-11-23, CR-088): `qrcode-generator` 2.0.4, MIT, runtime (browser), zero dependencies. Draws the rotating QR code of a location on the gate screen (`/time/qr`); loaded only with that screen. The npm licence gate passes.

S1.19a (2026-12-02, CR-075): `openpyxl` 3.1.5, MIT, development tool only (not shipped, not in any product build). Reads and writes the reviewer's spreadsheet in `tools/i18n-review/i18n_review.py` (export and import of the Urdu texts) and is installed with pip in the CI step that runs the tool's self-test. Pure Python with one small dependency of its own (`et-xmlfile`, MIT). The gate `build/i18n-gate.py` and `build/i18n_lib.py` use the standard library only.

S1.53b (2026-12-07, CR-129 detail b): no package added to any project. The container images of the release (`build/release/containers/Dockerfile`, built from the release folder, not linked into the product) contain server tools the hosts call as separate programs: Debian 13 (trixie-slim, base system), Chromium (BSD-3-Clause, Debian package; PDFs, as `docs/runbooks/pdf-rendering.md` already required on servers), QPDF (Apache-2.0; protected payslips), the PostgreSQL 16 client (PostgreSQL licence, from apt.postgresql.org; backups), and the .NET runtime copied from `mcr.microsoft.com/dotnet/aspnet:10.0-noble` (MIT). Fonts are not installed: the product embeds its own (S1.11c2).

S1.65a (2026-12-14, CR-142, R-810 to R-819): the mobile workspace `mobile/` (lockfile `mobile/pnpm-lock.yaml`; gate `python3 build/licence-gate.py --npm mobile`; native libraries `mobile/native-dependencies.json` checked by `mobile/scripts/native-check.mjs` against the resolved Gradle list). Added, all exact versions:
- **Runtime of the app (MIT):** `expo` 58.1.3, `react-native` 0.88.2 (Hermes, MIT), `react` 19.3.0, `expo-sqlite` 58.0.19 (built with SQLCipher), `expo-secure-store` 58.0.4, `expo-camera` 58.0.15 (barcode and document scanning off), `expo-background-task` 58.0.14, `expo-task-manager` 58.0.15, `expo-local-authentication` 58.0.3, `expo-localization` 58.0.5, `expo-file-system` 58.0.18, `expo-crypto` 58.0.9, `expo-build-properties` 58.0.12, `expo-status-bar` 58.0.6, and since S1.68c `expo-document-picker` 58.0.5 (the system's file chooser; the person picks the file, no storage permission) and `expo-sharing` 58.0.24 (the share sheet, only where the company allows a file type; build-time config plugins only beyond Expo itself), both MIT.
- **Native libraries behind them:** SQLite (public domain), SQLCipher Community Edition (BSD-3-Clause style, Zetetic), OpenSSL 3.3.2 as `io.github.ronickg:openssl` (Apache-2.0 on the evidence of the LICENSE file inside the package; its POM declares the old dual OpenSSL/SSLeay licence: **to be confirmed**, R-812), AndroidX, CameraX, WorkManager, Biometric (Apache-2.0), React Native, Hermes, Fresco, Yoga (MIT), OkHttp and Okio (Apache-2.0), Kotlin (Apache-2.0). 66 Gradle groups in all, each with its evidence in `native-dependencies.json`.
- **Development only (MIT unless stated):** `jest` 30.5.2, `jest-expo` 58.0.16, `@testing-library/react-native` 14.1.1, `react-test-renderer` 19.3.0, `babel-preset-expo` 58.0.30, `@babel/core` 7.29.19 (the Expo preset does not load with Babel 8), `eslint` 9.39.5, `typescript-eslint` 8.72.1, `eslint-plugin-jsx-a11y`, `eslint-plugin-react-hooks`, `typescript` 6.0.3 (Apache-2.0), `@types/*`.
- **NOT added, on purpose (R-813):** `expo-notifications` (Firebase and Google Play services), Google ML Kit (barcode and document scanners): not permissive open-source licences. Whether push may use Firebase Cloud Messaging is a decision for the product owner before S1.65c.
- **Named licence exceptions** (`build/licence-allowlist.json`; the `shipped` group of a mobile workspace is every production dependency, which includes the Expo build tooling; none of these reaches the app except what Metro bundles): BlueOak-1.0.0 (permissive): `@isaacs/nonrecursive-glob-match`, `graceful-fs`, `minimatch`, `sax`, and for development `glob`, `jackspeak`, `minipass`, `package-json-from-dist`, `path-scurry`; Python-2.0: `argparse`; Unlicense: `big-integer`, `stream-buffers`; 0BSD: `jsc-safe-url`; CC-BY-4.0: `caniuse-lite` (browser support data); MPL-2.0: `lightningcss` and `lightningcss-linux-x64-gnu` (build-time CSS tooling of the Expo CLI, as already excepted for web); MIT-0 (development): `@csstools/color-helpers`. `pnpm.overrides` pins `minimatch` 11.0.13 under `@expo/fingerprint` (known vulnerabilities of the older versions); `pnpm audit --prod` is clean.

S1.65b (2026-12-14, CR-144, R-850 to R-869): added to `mobile/apps/app`, all exact versions, all pure JavaScript (no native library, so `mobile/native-dependencies.json` is unchanged):
- `@noble/ciphers` 1.3.0 (MIT; audited AES-GCM in TypeScript, no dependencies): seals the refresh token under the biometric wrapping key (R-856).
- `jsqr` 1.4.0 (Apache-2.0) and `jpeg-js` 0.4.4 (BSD-3-Clause; 0.4.4 is the release with the decoder memory limits): read the setup QR code from a photo, because the camera's own barcode scanner brings Google ML Kit (ADR-mobile-stack finding 4, R-852).
- `expo-constants` 58.0.16 (MIT; already in the package through `expo`, now named): the build's lookup host from `app.json` `extra`.
- The app's own native module `apps/app/modules/erp-security` (Kotlin, no third-party library: managed configuration, secure window, risk signals, an HTTP client that follows no redirect; R-854, R-860, R-861).

S1.65c (2026-12-14, CR-147, R-910 to R-923): added to `mobile/apps/app`, exact version:
- `expo-notifications` 58.1.11 (MIT): asks the platform for the push address and shows alerts. Brings Firebase Cloud Messaging on Android under the **named exception R-772** (product owner, 2026-12-14; replaces the "NOT added" note of S1.65a and R-813): `com.google.firebase` (Apache-2.0, Firebase Android SDK), `com.google.android.gms` (Google Play services client libraries, Android Software Development Kit License, a device-vendor platform component, recorded like the web fonts) and `com.google.android.datatransport` (Apache-2.0), each limited to the artefacts push needs (`mobile/native-dependencies.json`). **Not allowed and refused by `scripts/native-check.mjs`:** Firebase Analytics, Crashlytics, Performance, Remote Config, ML Kit and every other Google service. The setup QR code is still read by `jsqr`; camera barcode scanning stays off. The first CI `mobile-build` printed the resolved list (213 libraries in 76 groups): beyond the guessed artefacts it added `firebase-annotations` and `firebase-encoders-proto` (Apache-2.0) and the group `com.google.errorprone` (`error_prone_annotations`, Apache-2.0, compile-time annotations); all three added. The Apache-2.0 licences are from the projects' own LICENSE files; the owner's/counsel's licence confirmation (as for R-812) is still open.
- No other package: the outbox, the offline store, the sync coordinator, the ICU subset formatter, the navigation and the screens are the project's own code. `node:sqlite` (built into Node 22.13 and later) is used only by the tests.
- `pnpm audit --prod` and `python3 build/licence-gate.py --npm mobile` pass with the addition (52 lines of lockfile, no new licence class).
- Second CI list (S1.65c): `androidx.datastore`, `androidx.legacy`, `androidx.localbroadcastmanager`, `androidx.print` (Apache-2.0) and `me.leolin` (ShortcutBadger 1.1.22, Apache-2.0) added from expo-notifications. **`com.android.installreferrer`** (Google Play Install Referrer, brought by `expo-application`) is a Google component OUTSIDE the R-772 exception and is **not added**: the config plugin `apps/app/plugins/no-install-referrer.js` leaves it out of every runtime classpath (the app never asks for an install referrer) and `native-check.mjs` fails if it returns. Package size measured by CI: release APK arm64-v8a 29,356,503 bytes, Hermes bundle 2,343,606 bytes.

S1.78c (2026-12-18, CR-171, R-1413 to R-1429): the app diet. No new licence class; `python3 build/licence-gate.py --npm mobile` passes.
- `expo-asset` 58.0.21 (MIT) is now named in `mobile/apps/app/package.json`. It was already shipped inside the app through `expo` (same version in the lockfile); the app now calls it directly to read the text catalogues, which are asset files instead of modules compiled into the Hermes bundle (R-1414).
- `jsqr` 1.4.0 (Apache-2.0) is shipped **modified** through a pnpm patch (`mobile/patches/jsqr@1.4.0.patch`, `pnpm.patchedDependencies` in `mobile/package.json`): the Shift_JIS-to-Unicode table of Kanji mode (about 7,000 entries) is removed and Kanji-mode characters decode as U+FFFD. The modified file carries a notice of the change as Apache-2.0 section 4(b) requires; the licence file is unchanged. The app reads only its own ASCII setup code (`erp-setup:1;…`), which never uses Kanji mode (R-1415).

S1.76b (2026-12-26, CR-191 part b, R-1804, R-2310): no dependency added; three Android libraries that others bring in are raised. New gates of the mobile workspace, all in the existing CI parts:
- **Known vulnerabilities of the Android libraries:** `mobile/scripts/native-audit.mjs` (part `mobile-build`) looks every library Gradle resolved up in the public OSV database, and the C library compiled into one of them
  (`nativeSources` in `mobile/native-dependencies.json`; Gradle does not list its carrier, so the build file that names it is checked). Any advisory fails the build unless `acceptedAdvisories` names it with a reason, a register number and a last day. When a library moves, update its `nativeSources` entry.
- **Raised to a version without a known vulnerability** (`mobile/apps/app/plugins/fixed-libraries.js`, a lowest version, never a downgrade; all Apache-2.0 as before): `commons-io` 2.6 → 2.14.0
  (CVE-2024-47554, CVE-2021-29425), `com.google.code.gson:gson` 2.8.6 → 2.8.9 (CVE-2022-25647), `com.google.guava:guava` 33.3.1-android → 33.7.2-android (CVE-2026-102554). Remove a line once the library that brings it asks for a newer version.
- **Accepted now:** one point, low, until 2027-03-31 (R-1804).
- **Packages that may never enter the lockfile:** `DENIED_PACKAGES` in `mobile/scripts/security.mjs` (plain storage, code from the network, crash reporting and analytics, web views, location libraries).
