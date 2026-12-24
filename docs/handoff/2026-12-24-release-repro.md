# Handoff: release package rehearsal fixed (CR-196, R-1880 to R-1882)

- **Problem:** `release.yml` run 51530796171 (1.1.0-rehearsal): the two archives differed; `install-test` had never run on `main`.
- **Causes:** (1) the .NET logging generator writes `[LoggerMessage]` classes in a random order (R-1880); (2) the second build reused the first one's output, so it
  compared little (R-1881); (3) Source Link wrote the clone's remote address into every debug file (R-1882).
- **Fix:** one generator class per project (others use `LoggerMessage.Define`, same ids, names, levels, texts); second build from a fresh clone; Source Link off.
- **Evidence:** four clean rebuilds before the fix gave three different kernel libraries; after it, three local rounds (build, fresh clone, build) gave identical
  archives. Run https://github.com/isamad123/ERP/actions/runs/51546279830 (head `447fd4d`): package (archives identical) and install-test `onprem` and `saas`
  passed, `0 check(s) failed`. Architecture tests 58 of 58; the new guard fails on the old sources.
- **Not done:** container images are still not reproducible (by design, runbook); the release signature used a throw-away key (no vendor key in the repository).
