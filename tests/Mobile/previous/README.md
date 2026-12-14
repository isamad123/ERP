# Previous released client (ROA-02)

`api-client/src` is a pinned copy of `mobile/packages/api-client/src` **as released in the previous release** (S1.65a seeds it with the 1.1.0 baseline: the first
release has no earlier one, so the copy equals the current layer). `tests/Erp.IntegrationTests/Mobile/MobileContractTests.cs` runs every contract scenario
twice, once with the current client and once with this copy, against the current server: a server change that breaks an installed app fails there before it ships.

**At each release** (docs/runbooks/mobile-release.md, release checklist): replace this folder's `src` with the client layer of the release that is being
superseded (the tagged source, never the working tree), leaving unit tests out, and say so in the release notes. Never edit these files by hand to make a test pass.
