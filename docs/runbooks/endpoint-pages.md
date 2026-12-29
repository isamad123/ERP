# Every endpoint has a page, or a reason (S1.98), and every page works for the roles that open it (G1)
Requirement: R-2308 (product owner, 2026-12-27). Slice `docs/slices/S1.98-security-admin-pages.md`, rulings R-2966 and R-2968.

The check compares every endpoint of the server with the requests the web pages make. It runs in the CI part `dotnet-checks` ("Every endpoint has a page or a reviewed reason") and takes twenty to forty-five seconds.

## Run it
From the repository root, with `web/` installed (`pnpm install --frozen-lockfile`) and the solution built:
```
ERP_ENDPOINTS_OUT=/tmp/endpoints.txt ERP_ROLES_OUT=/tmp/roles.txt dotnet test --project tests/Erp.IntegrationTests --no-build --filter-class "Erp.IntegrationTests.Tenancy.Isolation.EndpointPagesTests"
node build/endpoint-pages.mjs --endpoints /tmp/endpoints.txt --roles /tmp/roles.txt   # add --calls to print every request that was found and where
node build/endpoint-pages.mjs --self-test && node build/role-pages.mjs --self-test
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

## Does every ready-made role do the work of the pages it opens? (G1, R-3254, R-3267)
The same reading of the pages is compared with what each shipped role holds (`build/role-pages.mjs`). A role "opens" a page when it holds the right the menu names for it; the tiles of the home page and the frame around every page (the bell, the menu of the person) count as pages.
Browser tests give their people Business User as well, so they never showed that a ready-made role alone had no notices; this check does.

| It says | Do this |
| --- | --- |
| `page "…": the role … opens it but may not GET …, which needs …` | First ask whether the role needs it for the work of the page. If yes: give the right in `baseline-roles.json` (and its code under `announced`, so `migrate` names edited roles that lack it), or, where the data is sensitive, let the answer the page already reads carry the names. If no: the page must not ask, or the line goes to `build/role-pages-reviewed.txt` under the reason that fits. |
| `… no longer lacks …: take the role off the line` | Remove the role from the line, or the line. |

The reasons: `holders` (the page asks for the right itself and leaves the part out), `server` (the service answers these roles too), `behind` (only behind another right they lack), `one-of` (one place in the source stands for several requests), `employee-role` (about oneself; the role Employee has it), `administrator`, `elsewhere` (another part closes it), `open` (found and not closed: name it in the hand-off).
A part a role needs for its own work never goes under `holders`: the missing bell was such a part. `--findings` prints every missing right, the reviewed ones too.
What it cannot know: data scopes. A role with a right and a scope that shows nothing passes here; `tests/Erp.IntegrationTests/Access/ShippedRoleWorkTests.cs` tries those.
