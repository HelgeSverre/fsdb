# Shared locks for aggregates and scalar subqueries

An open `SERIALIZABLE` transaction can read a table without returning any of its
rows directly. A count reads an index range. An assignment or a trigger can read
another table. The locks on those inputs determine which writer waits.

This follow-up resolves all 13 differences in the
[earlier commit checks](2026-12-16-serializable-commits.md#remaining-differences).
The example below shows why checking the final contents alone can miss a bug.

## Reproduce the conflict

Use two connections in the same disposable database. Set up the tables once.

```sql
CREATE TABLE items(id INT PRIMARY KEY, k INT NOT NULL, x INT, UNIQUE KEY by_k(k));
CREATE TABLE other(id INT PRIMARY KEY, x INT);
INSERT INTO items VALUES (1,101,10),(2,102,20),(3,103,30),(4,104,40);
INSERT INTO other VALUES (1,11),(4,44);
```

In A, leave the transaction open after the update.

```sql
SET SESSION TRANSACTION ISOLATION LEVEL SERIALIZABLE;
BEGIN;
SELECT COUNT(*) FROM other;
SELECT x FROM items WHERE id=1;
UPDATE items SET x=x+1 WHERE id=2;
```

In B, let the statement finish before committing A.

```sql
SET SESSION innodb_lock_wait_timeout=1;
INSERT INTO other VALUES (2,200);
```

MySQL 8.4.11 and Fsdb at `ae91c95f` block B until it gets error 1205. A can
commit, leaving `items.x=21` at key 2 and no new row in `other`. At `85081aba`,
B inserted the row and A got 1205 at commit. If A commits before the timeout,
B resumes and both changes persist. In that ordering, the final rows alone
cannot tell you whether B waited.

## Which inputs get locked

The following observations use explicit transactions, a single inner table
and either a primary-key equality or a count over that table. “Shared” means
an update to the matched row waits while the reader holds the transaction open.

| Statement reading `other` | SERIALIZABLE | REPEATABLE READ | READ COMMITTED |
| --- | --- | --- | --- |
| Ordinary `SELECT` or scalar projection | Shared | Consistent read | Consistent read |
| `SET @n=(SELECT ...)` | Shared | Shared | Shared |
| `UPDATE` assignment or `BEFORE UPDATE` trigger | Shared | Shared | Consistent read |

In the count cases, inserting between keys 1 and 4 also waits when the read is
shared under SERIALIZABLE or REPEATABLE READ. At READ COMMITTED the insertion
can proceed even when `SET` holds a record lock. A reader that waits for an
earlier writer sees the committed value or the original value after rollback.

- A simple `COUNT`, `SUM`, `AVG`, `MIN` or `MAX` can use the primary input scan.
  `LIMIT 1 OFFSET 1` discards the aggregate result after the scan. `LIMIT 0`
  without an offset skips it.
- On the ascending primary key, unfiltered `MIN(id)` and `MAX(id)` probe the
  corresponding ends. A simultaneous count needs the whole range. The tested
  descending key uses the full scan.
- A correlated scalar lookup binds each outer key before locking the inner
  source. The original expression still computes the result.
- `SELECT IF(FALSE,(SELECT x FROM other WHERE id=1),0)` returns zero, yet
  MySQL can resolve the constant key during planning. The matching `EXPLAIN`
  also holds that lock. An unused count over the entire table acquires no
  such lock. An assignment in `SET` or `UPDATE` reads only its chosen branch.
- With two open readers of `COUNT(*)` on an empty table, the first insert
  waits. The second insert closes the cycle and gets 1213. The first writer
  can then commit. Previously both inserts succeeded and one commit failed
  with 1205.

## Differential checks

The baseline used the Release engine from `4257d7e5` at the documentation-only
revision `85081aba`. Both final modes used the same Release assembly from
`ae91c95f`. The reference was the [pinned MySQL 8.4.11 service](../compose.yaml).
A difference counts once per schedule if any recorded observation differs.
Some controls repeat a query in a different context.

| Schedules | Cases | Baseline differences | In memory | WAL |
| --- | ---: | ---: | ---: | ---: |
| Earlier commit and timeout checks | 16 | 13 | 0 | 0 |
| Reader first, then writer | 248 | 142 | 0 | 0 |
| Writer first, then reader | 74 | 62 | 0 | 0 |
| Primary index ends and neighboring gaps | 90 | 73 | 0 | 0 |
| Empty-table deadlock | 1 | 1 | 0 | 0 |
| Conditional expressions and planning | 116 | 60 | 11 | 11 |
| Outer rows and insertion gaps | 64 | 10 | 2 | 2 |
| **Total** | **609** | **361** | **13** | **13** |

The timeout checks hold A open until B finishes. For concurrent checks, the
MySQL observer uses `performance_schema.data_lock_waits`. The Fsdb client
checks whether the competing operation remains pending after 180 ms, with
a longer first sample and 200 ms for the deadlock. This is a timing
heuristic. The [Expecto regressions](../../tests/Fsdb.Tests/TransactionTests.fs)
observe the in-process lock graph directly. The probes also compare the
available statement results, errors, commit outcomes and ordered final rows.

Both modes also matched the archived MySQL results for the 1,130
[joined-view schedules](2026-12-16-outer-view-secondary.md) and 258 earlier
checks of disjoint commits, ordered scans, savepoints and timeouts. These
groups overlap. The four torture workloads passed. The contract run exited
with code 2 on both builds, with the same nine identifier-case differences
across 19,207 steps after normalizing disposable database names.

## Remaining differences

These results describe the original comparison at `ae91c95f`. The
[covering scan follow-up](2026-12-17-covering-scans.md) resolves the two missed
insertion waits and the 11 plan differences below. The grouped-read and
trigger limitations still apply.

- In two scans of `items` with a scalar projection and no filter, MySQL blocks
  `INSERT INTO items VALUES(99,199,990)`. Fsdb lets it through. The index
  controls below isolate the difference.
- All 11 `EXPLAIN` cases agree on waits and final rows. In five, only the
  representation of numeric output differs. In six, the access path or
  `Using index` annotation differs as well.
- Grouped reads, more complex trigger bodies and other inputs that lack a
  proven lock path still require snapshot validation for a writing
  transaction. Those cases can fail at commit instead of blocking a competing
  statement. These checks do not establish general predicate-lock parity.

### Covering index controls

Run each query in A in a fresh SERIALIZABLE transaction using the original
fixture. In B, try the insert above or `UPDATE items SET x=x+1 WHERE id=1`.
Roll back A to release any waiter. Restore the fixture before each attempt.

```sql
SELECT (SELECT x FROM other WHERE id=1) FROM items;
SELECT (SELECT x FROM other WHERE id=1) FROM items FORCE INDEX(by_k);
SELECT (SELECT x FROM other WHERE id=1) FROM items FORCE INDEX(PRIMARY);
```

| Index chosen by MySQL | MySQL waits on | Fsdb waits on |
| --- | --- | --- |
| Default, `by_k` | Insert | Neither |
| Forced `by_k` | Insert | Neither |
| Forced `PRIMARY` | Insert and update | Insert and update |

Replacing the projection with `IF(FALSE,(SELECT x FROM other WHERE id=1),0)`
gives the same waits. These 12 controls overlap the main comparison and
are counted separately. A full primary scan would block an update that
the covering scan allows.
