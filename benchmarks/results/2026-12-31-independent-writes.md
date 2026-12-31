# Independent durable writes

Fsdb allocated fewer bytes when two writers changed different rows in
one table. Neither throughput comparison showed a narrower gap to
native MySQL 8.4.11 by median rate. At 16 writers the new build reached
32% of MySQL in the original benchmark and 40% when rotating servers
after each case. It won two of six paired passes in each comparison.

Other builds and tests were running on the same Mac. MySQL's 16-writer
rate varied fourfold within the original benchmark. Treat the lower
Fsdb medians as a possible regression. These runs cannot reliably
separate the effect of the change from differences in system load.

## Original benchmark

| Rows | Writers | Before | After | MySQL | Change | Share of MySQL | Faster passes |
|---|---:|---:|---:|---:|---:|---:|---:|
| Disjoint | 1 | 3,924 | 3,385 | 8,226 | −13.7% | 47.7% → 41.2% | 4/6 |
| Disjoint | 8 | 13,071 | 11,394 | 21,733 | −12.8% | 60.1% → 52.4% | 5/6 |
| Disjoint | 16 | 13,756 | 9,922 | 30,854 | −27.9% | 44.6% → 32.2% | 2/6 |
| Same | 1 | 3,903 | 4,587 | 8,795 | +17.5% | 44.4% → 52.2% | 3/6 |
| Same | 8 | 10,225 | 9,490 | 13,558 | −7.2% | 75.4% → 70.0% | 5/6 |
| Same | 16 | 10,114 | 7,266 | 15,517 | −28.2% | 65.2% → 46.8% | 3/6 |

Throughput is the median of six runs in updates per second. Shares
and changes use the unrounded medians. Each paired comparison uses
the same pass number. At eight disjoint writers the median paired
change was +4.3% even though median throughput fell 12.8%. The
middle two rates came from passes two and five. A 26% loss in pass
five outweighed a 1% gain in pass two. At 16 writers the new build
won two passes, with a median paired change of −22.4%.

### Range of rates in updates per second

| Rows | Writers | Before | After | MySQL |
|---|---:|---:|---:|---:|
| Disjoint | 1 | 843–5,333 | 968–7,032 | 679–12,375 |
| Disjoint | 8 | 2,548–17,687 | 4,264–18,404 | 2,781–31,182 |
| Disjoint | 16 | 3,128–20,599 | 2,300–19,773 | 11,240–45,108 |
| Same | 1 | 610–6,626 | 1,069–6,777 | 656–12,530 |
| Same | 8 | 3,919–16,581 | 4,780–17,548 | 3,832–19,074 |
| Same | 16 | 2,433–13,447 | 1,650–14,104 | 5,666–22,197 |

### Median p99 latency in milliseconds

| Rows | Writers | Before | After | MySQL |
|---|---:|---:|---:|---:|
| Disjoint | 1 | 2.330 | 3.109 | 0.648 |
| Disjoint | 8 | 8.430 | 8.935 | 4.053 |
| Disjoint | 16 | 13.468 | 18.855 | 2.651 |
| Same | 1 | 2.343 | 1.174 | 0.461 |
| Same | 8 | 9.439 | 9.144 | 6.512 |
| Same | 16 | 10.333 | 21.988 | 5.268 |

Each cell is the median of six per-run 99th percentiles.

## Rotating servers after each case

This comparison reduces the time between samples on different engines.
Each server handled the same disjoint updates with the same warmup and
measurement interval. The processes stayed running between passes.

| Rows | Writers | Before | After | MySQL | Change | Share of MySQL | Faster passes |
|---|---:|---:|---:|---:|---:|---:|---:|
| Disjoint | 8 | 6,370 | 4,455 | 13,666 | −30.1% | 46.6% → 32.6% | 4/6 |
| Disjoint | 16 | 5,302 | 4,800 | 12,145 | −9.5% | 43.7% → 39.5% | 2/6 |

The median paired changes were +12.1% and −4.5% for eight and 16
writers respectively. Even in this shorter rotation the relative
standard deviation of the six rates ranged from 35% to 85% across
the six combinations of engine and writer count.

### Median server CPU time per update in microseconds

| Writers | Before | After | MySQL | Change |
|---:|---:|---:|---:|---:|
| 8 | 385.1 | 391.6 | 95.6 | +1.7% |
| 16 | 401.8 | 380.2 | 90.2 | −5.4% |

With 16 writers the new build used less server CPU per update in
five of six passes. The remaining gap includes waiting for the
database lock and the write-ahead log (WAL). CPU measurements alone
cannot account for either wait.

## Why independent writers wait

A writer prepares its new row and index entries against a snapshot of
the database. While it is working, a different writer can publish
another row. The first writer then has to merge its changes into the
newer table while holding the database lock. Replacing the table with
its original snapshot would lose the other writer's update.

In an eight-second .NET contention trace on the old build with 16
disjoint writers, the first Fsdb frame for 19.92 of 21.20 cumulative
seconds of managed monitor waits was `publishInto` or
`withPointUpdateDatabase`. Only 35 ms were attributed to acquiring row
lock stripes. Waits on different threads overlap. These figures
locate monitor waits. They cannot establish a percentage of query time.

In a separate instrumented run, about 17,300 of 30,100 publications
needed a merge. The merge used 1.36 of 1.86 seconds inside the database
lock. The counters were sampled while other writers were running.
Waiting for the WAL also mattered. Writers accumulated about 25.6
seconds waiting for acknowledgments outside the lock.

The allocation profile showed repeated index resolution and foreign key
scans. The parser also built failure messages while checking ordinary
SQL for blank statements. Fsdb now reuses resolved index definitions while both
the column and index lists are unchanged. Each version of a table still
owns its index contents. The catalog checks avoid constructing temporary
sets and lists. The parser can classify nonempty SQL without formatting
a failure and skips rewriting text with no possible comment opener.
Row locks, publication order and the durability policy are unchanged.

## Allocation check

The [allocation probe](../scripts/independent-write-allocations.fsx)
runs in memory on one thread. In the direct case it updates two
different rows in sequence. To force a merge it publishes the second
row during evaluation of the first. The SQL case runs one statement
through the query handler. The larger catalog adds 63 empty tables.

Each case warms up for 2,000 iterations, measures the next 2,000 with
`GC.GetAllocatedBytesForCurrentThread()` and checks the cumulative sum.
Compare the two builds within each case. The table and parser caches
carry over between cases. These are bytes per iteration on the calling thread.
This test excludes network, disk and scheduling costs.

```sh
dotnet build src/Fsdb.Cli -c Release
dotnet fsi --lib:src/Fsdb.Cli/bin/Release/net10.0 benchmarks/scripts/independent-write-allocations.fsx
```

[Raw allocation totals](2026-12-31-independent-writes-allocations.csv)

| Tables | Work per iteration | Before | After | Change |
|---:|---|---:|---:|---:|
| 1 | Two updates in sequence | 104,194 | 83,846 | −19.5% |
| 1 | Two updates with a forced merge | 124,115 | 104,145 | −16.1% |
| 1 | One SQL update | 215,121 | 201,458 | −6.4% |
| 64 | Two updates in sequence | 131,754 | 102,421 | −22.3% |
| 64 | Two updates with a forced merge | 218,308 | 132,773 | −39.2% |
| 64 | One SQL update | 169,954 | 150,349 | −11.5% |

A [repeat](2026-12-31-independent-writes-allocations-repeat.csv) also reduced allocations
in all six cases. Two updates with a forced merge allocated 15.7%
less with one table and 39.2% less with 64.

## Correctness checks

All workers made progress. Warmup and timed acknowledgment counts
matched the changes in `SUM(age)` in every case. The two normal-priority
comparisons recorded 6,906,759 and 1,783,722 timed updates respectively,
with zero retries.

A separate 16-client test mixed 8,192 increments including 256 upserts
with 16 deletions. Both MySQL and Fsdb returned the expected 17 rows
and passed three secondary index lookups. After terminating the Fsdb
process without a graceful shutdown, a restart from the same directory
passed the same checks.

An earlier background run used nice 5 for all three servers. A connection
timeout at the start of pass six cut that run short. Its
[90 completed cases](2026-12-31-independent-writes-background.csv) passed the sum
and progress checks. They are excluded from both comparisons. The
full benchmark restarted from pass one at normal priority (nice 0).

## Reproduce the measurements

[Raw benchmark](2026-12-31-independent-writes.csv) and
[rotating comparison](2026-12-31-independent-writes-crossover.csv).
The baseline `8ce4557e` includes the
[earlier scheduling change](2026-12-31-write-scheduling.md). The new
build `dddf65e3` includes the storage and parser changes. Both used
Release builds of `src/Fsdb.Cli`, SDK 10.0.401, .NET 10.0.12,
`DOTNET_gcServer=1` and a fresh `--data-dir` with POSIX `fsync`.

The native MySQL 8.4.11 process used InnoDB, a dedicated data directory,
`--no-defaults --skip-log-bin --innodb-flush-log-at-trx-commit=1` and
`--innodb-buffer-pool-size=256M`. All measurements ran on the same
12-core M2 Max with 32 GiB RAM and macOS 15.6. Other processes shared
its CPU and disk. No CPU or memory limits were applied.

The [unchanged client](../scripts/native-write-contention.fsx) uses
MySqlConnector 2.6.2 over loopback TCP with TLS and pooling disabled.
Each writer has one connection and one statement in flight, in
autocommit mode at READ COMMITTED. The client seeds 10,000 rows
with age zero, warms up each case for 1.5 seconds and measures it for
six seconds. Rates include time to finish the last in-flight updates.

```sql
CREATE TABLE users (id INT PRIMARY KEY, age INT NOT NULL, KEY ix_age(age));
UPDATE users SET age = age + 1 WHERE id = 1;
```

For disjoint writes each worker picks random IDs in its own 500-row
range using seed 9348 plus its worker number. The shared-row control
always uses ID 1. Both update the indexed column.

Run against disposable servers with engine labels `base`, `candidate`
and `mysql`. Start one server at a time, with a fresh process per pass.
The script creates and drops a database.

```sh
dotnet fsi benchmarks/scripts/native-write-contention.fsx -- "$engine" "$port" "$pass" scheduling
```

Use the [same six engine orders](2026-12-31-write-scheduling.md) as
the earlier test. Odd passes run 1, 8 and 16 writers, disjoint then
shared, and even passes reverse the sequence. The rotating comparison
keeps all three processes warm but drives only one at a time. Each pass
starts with a fresh table on each server. Rotate engines in that pass's
order after every disjoint case. Run eight writers first on odd passes
and 16 first on even passes. CPU time is the change in server process
CPU time during the timed phase divided by acknowledged updates.
