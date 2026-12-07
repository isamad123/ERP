# API versioning policy (S1.53b, NFR-15, FR-KRN-INT-11, FR-HRM-API-01)

## The rule
- The API has one **major version number** for the whole product (kernel and every module together). Release 1.0 is **version 1**, the first.
- A client may name the version it was written for in the request header `Api-Version: 1`. Without the header the newest version answers.
- Every answer under `/api` carries `Api-Version` (the version that answered) and `Api-Supported-Versions` (every version this host serves, for example `1` today,
  `1, 2` once version 2 exists).
- A version the host does not serve (`2` today, `0`, `1.1`, `v1`, two different headers) is refused with **400** and the problem title
  `errors.api.version_unsupported`, with the served versions in `supported`. The refusal comes before tenant resolution, sign-in and any database work.
- `/health` and the web application's pages are not API answers and carry no version.

Code: `src/Platform/Erp.Kernel.Api/ApiVersioning.cs` (`UseErpApiVersion`, called early in `ApiHost`); tests `tests/Erp.IntegrationTests/Api/ApiVersionTests.cs`.

## What is a breaking change (needs a new major version)
Removing or renaming an endpoint, a field of an answer or a parameter; changing a field's type or meaning; making an optional request field required;
changing an error key a client is told to read; tightening a status code (for example 200 to 409 for the same request). Adding an endpoint, an optional
request field, a field to an answer, a new error key for a new case, or a new value to a list that clients are told may grow is **not** breaking and stays
in the same major version (the contract register `docs/registers/contracts.md` records each such addition as a minor contract version).

## Support window (NFR-15)
- When version `N+1` ships, version `N` stays served, unchanged, for **at least one further release**. `Api-Supported-Versions` then lists both.
- An endpoint whose behaviour differs between versions reads `ApiVersioning.RequestedVersion(context)` and answers in the asked version; one that does not
  differ needs no change.
- Removal of version `N` is announced in the release notes of the release before, and the minimum supported version moves up in `ApiVersioning.Supported`.
- Integrations (API keys, S1.27c) and the mobile application (Release 1.1, FR-HRM-MOB-08: a minimum application version enforced by the server) should
  always send `Api-Version`, so they keep their behaviour across an upgrade.

## Operator check after an upgrade
`curl -sI https://<customer host>/api/kernel/branding | grep -i api-` shows `Api-Version` and `Api-Supported-Versions` of the deployed build.
