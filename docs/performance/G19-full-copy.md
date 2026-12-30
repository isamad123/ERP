# The full copy with attached files: how many, how long (G19, R-3728)

Test `G19_R_3728_…` (`PortableExportTests.Files.cs`) with `ERP_COPY_FILES` and `ERP_COPY_FILE_KB`; a store that answers each file after 40 ms, as one on the network does; four processors, PostgreSQL 16 on the same machine, other builds running beside it. The time runs from the approval to the last downloaded part.

| Files | Size of each | Together | Time | One after the other: the store's answers alone |
| --- | --- | --- | --- | --- |
| 3,000 | 100 KB | 0.3 GB | 20 s | 120 s |
| 10,000 | 100 KB | 1.0 GB | 64 s | 400 s |

Up to eight contents come side by side, at most 64 MB ahead of the part that is being written. **Measured up to 10,000 files and 1 GB.** Worked out from that, not measured: 300,000 files need about 32 minutes; the job may take 4 hours.
A copy that does not end in time fails and says so; it never passes as complete.
