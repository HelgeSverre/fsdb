# Durable transfers with global commit access

The [global read lock fix](../../torture/findings/2026-12-15-global-read-commit.md)
adds a reservation when a writing transaction commits. This check measures
ordinary transactions with no global reader. It looks for extra work on
the normal commit path.

I ran the [external transfer workload](../scripts/external-multidb-write.py)
against two native Release builds on the same host. Each run started a
fresh WAL-backed server and ran three phases with 8, 64 and 8 hot accounts.
Each phase used eight databases with 64 accounts each, 16 clients per
database and 30 transactions per client. The seed was 204. Every seventh
transaction rolled back.

Each phase verified balances, account versions and the set of committed
ledger IDs. Each database had 412 commits and 68 rollbacks per phase.
Across the four runs that gives 39,552 commits and 6,528 rollbacks.

| Run | Build | 8 hot | 64 hot | 8 replay | Total wall | Total server CPU |
|---|---|---:|---:|---:|---:|---:|
| 1 | `7d7c248d` | 11.339 | 12.223 | 10.859 | 34.421 | 114.17 |
| 2 | `13be8a6b` | 11.715 | 11.891 | 10.866 | 34.472 | 109.55 |
| 3 | `13be8a6b` | 10.277 | 12.125 | 10.517 | 32.919 | 104.15 |
| 4 | `7d7c248d` | 11.069 | 11.861 | 10.533 | 33.463 | 106.01 |

All times are in seconds. Wall times cover the transfer phases, excluding
setup and verification. The server CPU totals sum work across threads.

Mean wall time fell from 33.94 to 33.70 seconds per run, a difference of
0.73%. Mean server CPU fell from 110.09 to 106.85 seconds. Both changes
fit within run-to-run variation. With two samples per build on a shared
machine, this check found no clear throughput change.

The host was a Mac14,6 with 12 logical CPUs, 32 GiB of RAM, macOS 15.6
and .NET SDK 10.0.401. The data volume had about 8 GiB free at the
start. The one-minute load averages at launch were 7.59, 13.82, 20.88
and 20.39. Each server used a separate temporary data directory on the
same local volume.

Run these commands at each revision to repeat the workload.

```sh
dotnet build src/Fsdb.Cli -c Release
uv run --with pymysql python benchmarks/scripts/external-multidb-write.py --hot-accounts 8 64 8
```
