# Every endpoint has a page, or a reason (S1.98)
Requirement: R-2308 (product owner, 2026-12-27). Slice `docs/slices/S1.98-security-admin-pages.md`, rulings R-2966 and R-2968.

The check compares every endpoint of the server with the requests the web pages make. It runs in the CI part `dotnet-checks` ("Every endpoint has a page or a reviewed reason") and takes twenty to forty-five seconds.

## Run it
From the repository root, with `web/` installed (`pnpm install --frozen-lockfile`) and the solution built:
```
ERP_ENDPOINTS_OUT=/tmp/endpoints.txt dotnet test --project tests/Erp.IntegrationTests --no-build --filter-class "Erp.IntegrationTests.Tenancy.Isolation.EndpointPagesTests"
node build/endpoint-pages.mjs --endpoints /tmp/endpoints.txt          # add --calls to print every request that was found and where
node build/endpoint-pages.mjs --self-test
```

## What a finding means and what to do
| It says | Do this |
| --- | --- |
| `…: no page calls it` | Give the function its page. If it needs none, add the line to `build/endpoints-without-page.txt` under the reason that fits. A client function in `web/apps/web/src/api` that no page uses does not count. |
| `… is on the list, but a page calls it now` | Remove the line. While a slice that is building pages stands on the list (`[S1.95]`) this is only a note, so that the slices merge in any order; who merges last removes these groups and what was noted. |
| `… the server has no such endpoint any more` | Remove the line. |
| `… is not an address of the server` | The page asks for something that does not exist: a mistake in the address or the method. |
| `… cannot read the address` | Write the address so that its beginning stands in the source: a constant, a template, a parameter whose callers pass one. Never put a whole address together from data. |
| `… links to an address of the server` | A link or a picture carries no session. Fetch the file with `saveFile` (`api/exports.ts`). |

## The reasons
`machine`, `public`, `phone` (checked: the phone app must call it), `generated` (only generated reads), `related` (a page does it through another address), `no-provider` (it asks a service that does not ship), `1.3` (R-2308), a slice that is building the page, `undecided` (the product owner is asked).
A new line is a decision a reviewer sees in the pull request. A function people need and cannot reach goes to `undecided`, never to `related`.

## How it reads the source
With the TypeScript compiler, starting at the entries of the application, never by searching for text. It follows a request from `fetch` back through helper functions, constants, maps, parameters and props, and counts only code that an entry reaches.
The list and form engine is known to it: `ListPage` reads the list of its table, `FormPage` reads, creates, changes and deletes one record, except what the page itself rules out in writing (`canDelete={false}`). A new way to reach the server (another client, another engine component) is added to `webApplication()` in the script.
A link to the server is found in `href`, `src` and `action`, in `window.open` and in `location.assign`, also when the address comes from a constant or a helper. It is not seen when a component of ours takes it under another name.
What it cannot know: whether a button is shown to anybody, and whether the page works. That is what the browser tests are for.
