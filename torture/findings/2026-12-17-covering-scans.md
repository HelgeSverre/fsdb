# Covering index scans and concurrent writes

A shared lock on a secondary index can prevent an insertion while allowing
another transaction to update a column outside that index. The
[earlier scalar subquery comparison](2026-12-16-serializable-reads.md#covering-index-controls)
exposed the difference. Fsdb missed the insertion wait. Locking every
primary record would also have blocked the unrelated update.

## Reproduce the difference

Use two connections to the same disposable database. Create the fixture once.

```sql
CREATE TABLE items (
    id INT PRIMARY KEY,
    k INT NOT NULL,
    x INT,
    KEY by_k (k)
);
INSERT INTO items VALUES (1,101,10),(2,102,20);
```

In connection A, start a transaction and leave it open.

```sql
SET SESSION TRANSACTION ISOLATION LEVEL SERIALIZABLE;
BEGIN;
SELECT k FROM items;
```

In B, begin a transaction and run one statement per trial. Roll back A
to release any waiter, then roll back B. Start a fresh transaction in each
connection for the next trial.

| Statement in B | Result while A stays open | Reason |
| --- | --- | --- |
| `UPDATE items SET x=88 WHERE id=1` | Completes | The primary lookup leaves the entry in `by_k` unchanged. |
| `UPDATE items SET x=88 WHERE k=101` | Waits | The update uses the locked secondary record to find its row. |
| `UPDATE items SET k=111 WHERE id=1` | Waits | The entry moves. |
| `UPDATE items SET id=8 WHERE id=1` | Waits | The primary key is part of the secondary record. |
| `DELETE FROM items WHERE id=1` | Waits | The entry disappears. |
| `INSERT INTO items VALUES(3,103,30)` | Waits | The scan protects insertions across the index. |
| `REPLACE INTO items VALUES(1,101,87)` | Completes | The primary key is the only unique key, so the entry can stay in place. |

Adding a unique constraint can change the last result. With
`UNIQUE KEY by_k(k)`, the same replacement waits. A covering
`FOR UPDATE` scan also locks the primary records. At READ COMMITTED,
`FOR SHARE` protects existing records but allows the insertion.

Reverse the order to check the result after waiting. In B, start a transaction
and insert `(3,103,30)`. In A, begin a SERIALIZABLE transaction and run
`SELECT SUM(k) FROM items`. A waits for B. If B commits, A returns `306`.
If B rolls back, A returns `203`. The old result after a commit was `203`.

A timeout can leave earlier records locked. Let B update `x` through
`by_k` for `k=102` and keep the transaction open. A starts a transaction
and runs `SELECT k FROM items FOR SHARE` with a one-second lock timeout.
After A receives error 1205, roll back B. A new update through `by_k`
for `k=101` still waits until A rolls back.

## Planning and visibility

For a supported full scan the planner considers visible B-tree indexes
permitted by the hints. It compares declared lengths after checking which
columns are needed, including outer references in scalar subqueries. The
implicit primary suffix supplies columns without increasing the declared
key length. The locking cursor currently handles whole integer or decimal
key parts with a supported primary key.

`EXPLAIN SELECT k FROM items` reports `type=index`, `key=by_k`,
`key_len=4` and `Extra=Using index`. The query has no search condition,
so `possible_keys` is NULL. A covered lookup can name a search key in
`possible_keys` as well. The full scan describes the chosen access and lock
scope. Fsdb can still fetch values from its in-memory row store.

The transaction's read view must allow the chosen index. For example, start
a consistent snapshot before another connection adds `by_k` in place.
A subsequent `SELECT id FROM items FORCE INDEX(by_k) FOR UPDATE` fails
with error 1412. Forcing the existing primary key avoids that index.
The same check applies when the new key wins automatically over an older,
wider key.

A subquery can change that decision without changing the selected columns.
For example, with a lookup table `o(id, flag)`, the following filter needs
the outer row's `x` even though the result contains only `id`.

```sql
SELECT items.id FROM items
HAVING (SELECT flag FROM o WHERE o.id = items.x);
```

The new index on `k` cannot supply `x`, so this scan can read the earlier
row versions. Replacing `items.x` with `items.k` makes the index eligible
and can trigger 1412. The same distinction matters for scalar subqueries
in a projection, filter or sort expression.

## Differential results

The reference was [MySQL 8.4.11](../compose.yaml). The baseline used the
Release engine from `ae91c95f`. Both final modes used the engine changes
through `364f273a`.
Each entry counts a schedule once if any observation differed. The checks
compare waits, both statements' replies, transaction outcomes and final rows.
Rows are compared without an ordering requirement when SQL does not specify one.

| Scenarios | Cases | Baseline differences | In memory | WAL |
| --- | ---: | ---: | ---: | ---: |
| Projections and concurrent changes | 156 | 93 | 0 | 0 |
| Pending writes before reads | 96 | 44 | 0 | 0 |
| Index hints, lock strength and isolation | 136 | 52 | 0 | 0 |
| Empty tables, nullability, visibility and competing keys | 252 | 145 | 0 | 0 |
| Aggregates and competing key widths | 152 | 60 | 0 | 0 |
| Pending writes before sums | 80 | 36 | 0 | 0 |
| Explicit transactions with replacements and upserts | 120 | 66 | 0 | 0 |
| Autocommit writes and locking reads | 288 | 160 | 0 | 0 |
| **Total** | **1,280** | **656** | **0** | **0** |

The baseline missed 542 waits and introduced 114 unnecessary waits. In 26
of the missed waits the reader also returned stale data. MySQL waits were
observed through `performance_schema.data_lock_waits`. The external Fsdb
probe treated a pending operation after 180 ms as a wait, allowing one
second on first use. This timing check can misclassify a slow response.
The [transaction regressions](../../tests/Fsdb.Tests/TransactionTests.fs)
inspect the wait graph directly.

The following checks overlap with the main comparison.

- The [earlier shared-read schedules](2026-12-16-serializable-reads.md#differential-checks)
  went from 13 differences to zero across 609 cases. The two missing
  insertion waits and the 11 plan discrepancies all matched on rerun.
  Both modes also matched the archived MySQL observations for 258 other
  transaction checks and 1,130 [joined-view schedules](2026-12-16-outer-view-secondary.md).
- All 12 original index controls matched on the plans and concurrent behavior.
  The [read-view tests](../../tests/Fsdb.Tests/QueryHandlerTests.fs) cover
  index visibility. The separate 160-case schema-change comparison went
  from 12 differences to zero. A further 30 cases with scalar subqueries
  went from 13 differences to zero on rows and errors. Sixteen of these
  queries still had different diagnostic plans. The [dependent index
  follow-up](2026-12-17-dependent-indexes.md) closed those outer-plan
  differences and the four correlated inner lookups listed below.
- Five index layouts retained the same results after replacements, rollbacks,
  replay of the live WAL and restart after a clean shutdown.
- All 127 plan field descriptions and 12 binary prepared-execution samples
  matched. Preparation itself returned no result columns. The
  [plan regressions](../../tests/Fsdb.Tests/ExecutorTests.fs) check
  covered lookups and ranges separately from the protocol descriptors.
- All four torture workloads passed. Both contract runs exited with code 2
  on the same nine identifier-case differences in 19,207 steps, after
  normalizing disposable database names.

## Remaining differences

Of 127 `EXPLAIN` queries, 88 matched on the returned plan rows, up from one
when numeric fields arrived as strings. Of the 39 remaining differences,
22 involve range plans or estimates, ten involve `MIN`, four involve
correlated inner lookups, and one each involves a join, a union and tree
formatting. Additional controls showed differences in index condition
pushdown, estimated cardinality and the list of possible keys. A binary
connection still reports a different `@@collation_connection` value.

These results cover specific schedules. Filtered secondary scans, grouped
queries, locking reads with limits, complex nested expressions and
`NOWAIT` or `SKIP LOCKED` require separate checks.
