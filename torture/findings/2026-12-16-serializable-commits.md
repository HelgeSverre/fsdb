# SERIALIZABLE commits with retained row and gap locks

A disjoint write used to invalidate a SERIALIZABLE writer's entire snapshot.
The first transaction could get error 1205 at `COMMIT` even when neither
statement had waited. At `4257d7e5`, Fsdb merges disjoint writes when it can
account for every read using locks held through commit. A read outside those
paths keeps the full snapshot check for the rest of the transaction.

## Joined view updates

Run only the setup block from the
[pairs fixture](2026-12-16-outer-view-secondary.md#pending-insert-on-the-optional-side)
and set both connections to SERIALIZABLE. Start the update in connection A.

```sql
BEGIN;
UPDATE b SET y = y + 7 WHERE pk = 12;
```

Leave A open. In autocommit connection B, run

```sql
UPDATE pairs v JOIN steps s ON s.tenant = v.tenant AND s.id = v.id
SET v.x = v.x + COALESCE(v.y, 10) + s.delta
WHERE v.tenant = 1 AND v.id = 10;
```

B reads partner 11, so it finishes immediately. Commit A. Both changes
survive. The driver has `x = 111` and partner 12 has `y = 207`. Reversing
the two updates gives the same result.

The lock owner carries the read history across snapshot refreshes. A point
lookup must still own the row or protect the missing key. After a wait, the
handler checks the final secondary lookups against the cursors it actually
opened. The executor requires distinct physical inputs and accounts for each
one. A list of matching rows alone cannot exclude a concurrent insert.

## Ordered ranges

In a separate database, start a SERIALIZABLE transaction after setup.

```sql
CREATE TABLE items(id INT PRIMARY KEY, k INT NOT NULL, x INT, UNIQUE KEY by_k(k));
INSERT INTO items VALUES (10,101,10),(20,102,21),(30,103,18),(40,104,40),(50,105,50);
SET SESSION TRANSACTION ISOLATION LEVEL SERIALIZABLE;
BEGIN;
SELECT id AS seq, x FROM items WHERE id BETWEEN 20 AND 30 ORDER BY seq;
```

The ascending primary scan locks rows 20 and 30 and blocks an insert at 25.
With `ORDER BY 1 DESC`, the reverse cursor also checks row 10 and protects
the gaps at 15 and 35. A sort on the non-key column `x` reads the complete
range in physical order before sorting. The comparisons include both
ascending and descending primary indexes.

## Savepoints

Start a transaction and update a row before setting a savepoint. Read a
missing primary key at SERIALIZABLE, then roll back to the savepoint. An
insert into the gap still waits. If the savepoint precedes any engine
access, rolling back to it releases the gap. The same distinction applies
to the tested `FOR SHARE` and `FOR UPDATE` reads at REPEATABLE READ.

## Comparison

The reference is the digest-pinned MySQL 8.4.11 image in
[`compose.yaml`](../compose.yaml). Each row counts schedules with at least
one difference from MySQL. The checks overlap. The 96 SERIALIZABLE cases
also occur in the larger [joined-view comparison](2026-12-16-outer-view-secondary.md#what-the-comparison-measured).
In the separate replay the second connection had to finish or reach its
one-second lock timeout before the first transaction could end.

| Check | Schedules | Before `3c24d7d1` | After `4257d7e5` in memory | After with WAL |
| --- | ---: | ---: | ---: | ---: |
| Joined-view races | 1,130 | 29 | 0 | 0 |
| Joined-view timeout controls | 20 | 0 | 0 | 0 |
| SERIALIZABLE joined-view replay | 96 | 29 | 0 | 0 |
| Direct reads and writes | 58 | 52 | 0 | 0 |
| Ordered ranges without LIMIT | 72 | 34 | 0 | 0 |
| Read gaps across savepoints | 32 | 24 | 0 | 0 |
| Additional read paths and controls | 16 | 15 | 13 | 13 |

MySQL and both Fsdb modes timed out on the same 48 competing statements
and accepted the same commits in the 96-case replay.
A fresh WAL process recovered both disjoint changes and excluded a rejected
transaction. The Expecto cases in
[`TransactionTests.fs`](../../tests/Fsdb.Tests/TransactionTests.fs) also
check waits using the lock graph and verify the final rows.

## Remaining differences

The [shared read follow-up](2026-12-16-serializable-reads.md) resolves all
13 differences recorded here. The results below describe `4257d7e5`.

The remaining 13 schedules use an aggregate, a subquery in `SET`, `SELECT`
or `UPDATE`, or a trigger. For example, A reads `SELECT COUNT(*) FROM other`
inside a writing transaction and B inserts into `other`. MySQL blocks B and
commits A. Fsdb lets B commit and rejects A with 1205. Both transactions
cannot commit, but the winning writer and final data differ.

These cases need locks at the point of the read. Dropping validation for
them would allow write skew. XA, more complex joins and other access paths
still need separate coverage.
