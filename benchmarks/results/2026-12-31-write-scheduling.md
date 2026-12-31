# Concurrent durable updates on one row

With eight clients incrementing the same indexed counter, Fsdb went from
7,394 to 15,859 updates per second. That closes 62% of the previous
throughput gap to MySQL. With 16 clients it closed 42% of the gap.
The new build finished ahead of the old build in all six passes at both
writer counts. Latency at the 99th percentile still exceeds MySQL's.

## Median updates per second

| Rows | Writers | Fsdb before | Fsdb after | MySQL 8.4.11 | Change | Share of MySQL before → after |
|---|---:|---:|---:|---:|---:|---:|
| Same | 1 | 5,449 | 5,103 | 11,282 | −6.4% | 48.3% → 45.2% |
| Same | 8 | 7,394 | 15,859 | 21,117 | +114.5% | 35.0% → 75.1% |
| Same | 16 | 6,297 | 11,830 | 19,321 | +87.9% | 32.6% → 61.2% |
| Disjoint | 1 | 5,175 | 4,853 | 11,887 | −6.2% | 43.5% → 40.8% |
| Disjoint | 8 | 11,939 | 15,822 | 32,133 | +32.5% | 37.2% → 49.2% |
| Disjoint | 16 | 14,356 | 16,956 | 40,812 | +18.1% | 35.2% → 41.5% |

## Median p99 latency in milliseconds

| Rows | Writers | Fsdb before | Fsdb after | MySQL |
|---|---:|---:|---:|---:|
| Same | 1 | 0.349 | 0.598 | 0.237 |
| Same | 8 | 7.713 | 5.641 | 1.322 |
| Same | 16 | 14.114 | 8.999 | 3.373 |
| Disjoint | 1 | 0.395 | 0.477 | 0.188 |
| Disjoint | 8 | 8.854 | 6.331 | 0.524 |
| Disjoint | 16 | 12.931 | 10.431 | 0.967 |

## What changed

An autocommit writer used to hold the row and destination key locks while
it waited for the write-ahead log (WAL) to flush. A second writer for
that row had to wait before joining the queue. This often left the queue
with only one update to flush.

Fsdb now publishes the row and enqueues its WAL event in order under the
locks, then releases the autocommit locks before waiting for durability.
The next writer can use the new row and queue its change. Each client
still waits for the flush covering its own event. Explicit transactions
retain their existing lock lifetime.

To check what the queue actually did, a separate diagnostic build counted
flushes in `Persistence.appendBatch` for 16,384 increments from 16 clients
on one row. The old build took 16,384 flushes in each of three runs.
The new build took 15,816, 15,649 and 16,045. The largest batch went
from one update to 15. The flush count fell by only 2–4.5%. The change
also lets writers prepare the next update during a flush. The timings
above used builds without these counters and cannot isolate the exact
contribution of each effect.

## How much to trust the difference

* On one shared row the gain in paired passes ranged from 33% to 148%
  with eight writers and from 59% to 130% with 16. The slowest writer
  in the new build completed at least 95% as many updates as the fastest
  writer in every one of those runs.
* For disjoint rows the new build won four of six passes at each
  concurrent writer count. With eight writers the old build ranged
  from 3,780 to 18,500 updates/s and the new build from 5,383 to 18,965.
  Background CPU use spiked in several runs. All passes are included.
  The results do not establish a repeatable speedup on independent rows.
* Both single-writer medians fell about 6%. A [separate check](2026-12-31-write-scheduling-single.csv)
  kept both Fsdb processes warm and alternated which ran first over
  eight pairs on one row. Each sample had a 1.5-second warmup and a
  4-second measurement. Median rates were 5,965 before and 6,200 after.
  Each build won four pairs and the median paired change was −0.1%.
  Two consecutive samples of the new build fell below 1,200 updates/s.
  The single-writer effect remains uncertain.
* The workload exercises indexed autocommit updates. It does not measure
  [keyless inserts](2026-11-04-durable-keyless-current.md), multi-statement
  transactions or scaling across databases.

## Correctness checks

Each operation had to affect one row. A separate connection checked
`SUM(age)` after every warmup and timed interval. All 9,123,345 timed
increments and 2,213,476 warmup increments across the three servers
matched. Every worker made progress, with zero lock timeouts or deadlock
retries.

The [storage regression](../../tests/Fsdb.Tests/StorageTests.fs) pauses
the first flush and requires the second SQL session to enqueue an update
to the same row. Neither client can finish during the pause. The emitted
row images must advance in order from 0 to 1 to 2. This test failed
against the old assembly and passed against the new one.

A separate 16-client check compared the same write sequence on MySQL and
Fsdb. Each client incremented a shared row 256 times and its own row
256 times, using 16 upserts among its own increments, then deleted a
separate row. Both servers produced the expected 17 rows, 8,192 total
increments and matching secondary-index results. Fsdb returned the same
data after a forced process kill and restart on the same WAL.

The prepared-transaction stress test matched the pinned MySQL 8.4.11
image with 64 workers (5,819 commits and 581 rollbacks), and four
databases each preserved their independent ledgers. The crash harness
used 16 workers, a rotation threshold of 16 WAL entries and 24 restarts
per run. It recovered all 1,401 acknowledged transactions with seed 101
and all 1,395 with seed 203. Ten more transactions across the two runs
had committed before the crash interrupted the reply. Both runs verified
automatic checkpoints, the WAL tail, schema recovery and torn-tail repair.
These checks are separate from the native performance measurements.

## How to reproduce

The two Fsdb builds use `2c46c145` (before) and `6bb4e3b4` (after).
Build `src/Fsdb.Cli` in Release for each revision. Run one native server
at a time on loopback TCP, with a fresh Fsdb data directory per run.
The host was an Apple M2 Max with 12 cores, 32 GiB RAM and macOS 15.6,
with no CPU or memory limits. The host also ran other work during the
measurements.

* Fsdb used .NET 10.0.12, SDK 10.0.401, `DOTNET_gcServer=1` and
  `--data-dir`. The WAL calls POSIX `fsync`. The queue settings and
  flush policy are identical in both builds.
* Native MySQL 8.4.11 used InnoDB and a dedicated data directory with
  `--no-defaults`, `--skip-log-bin`, `--innodb-flush-log-at-trx-commit=1`
  and `--innodb-buffer-pool-size=256M`. Each run starts a new process and
  creates a fresh schema.
* The [client](../scripts/native-write-contention.fsx) used MySqlConnector
  2.6.2, with TLS and pooling disabled. Each writer had one connection,
  one statement in flight, autocommit enabled and READ COMMITTED isolation.
  The writers start each interval together. Each case gets 1.5 seconds
  to warm up and 6 seconds to measure. Rates include the time to finish
  the last in-flight operations.

```sql
CREATE TABLE users (id INT PRIMARY KEY, age INT NOT NULL, KEY ix_age(age));
-- Seed ids 1 through 10000 with age 0.
UPDATE users SET age = age + 1 WHERE id = 1;
```

The shared-row case always uses ID 1. In the disjoint case, each writer
picks random IDs in its own range of 500 using seed 9348 plus its
zero-based worker number. Both cases maintain the secondary index.
Run the same script from the reporting revision against all three servers.
It creates and drops a test database, so use disposable instances.

```sh
dotnet fsi benchmarks/scripts/native-write-contention.fsx -- "$engine" "$port" "$pass" scheduling
```

The [raw CSV](2026-12-31-write-scheduling.csv) follows execution order.
`base` identifies the old build and `candidate` the new one.

| Pass | First | Second | Third |
|---:|:---:|:---:|:---:|
| 1 | base | candidate | mysql |
| 2 | candidate | mysql | base |
| 3 | mysql | base | candidate |
| 4 | mysql | candidate | base |
| 5 | base | mysql | candidate |
| 6 | candidate | base | mysql |

Odd passes run 1, 8 and 16 writers in that order, disjoint then shared.
Even passes reverse all six cases. Each cell reports the median of the
six runs. Percentage changes and shares of MySQL use the unrounded
medians. The p99 values are medians of the per-run 99th percentiles.
