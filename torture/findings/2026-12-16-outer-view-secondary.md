# Secondary index lookups in joined view updates

A joined UPDATE can find a row by one key and change it by another. When
the row is still being inserted, its primary key may be unknown to the
updating session. Checking only the currently visible rows can give the
right affected count and still store the wrong value.

## Pending insert on the optional side

Start with two connections to the same empty database. Use REPEATABLE READ
and leave autocommit enabled outside the explicit transaction.

```sql
CREATE TABLE a(tenant INT, id INT, x INT, PRIMARY KEY(tenant,id));
CREATE TABLE b(
    pk INT PRIMARY KEY, tenant INT NOT NULL, id INT NOT NULL, y INT,
    UNIQUE KEY partner(id,tenant)
);
CREATE TABLE steps(tenant INT, id INT, delta INT, PRIMARY KEY(tenant,id));
INSERT INTO a VALUES (1,10,10),(1,20,20),(2,10,30),(3,10,50);
INSERT INTO b VALUES (11,1,10,100),(12,1,20,200),(21,2,10,300),
                     (22,2,20,400),(41,4,10,600);
INSERT INTO steps VALUES (1,10,1),(1,20,2),(2,10,3),(3,10,5),(4,10,6);
CREATE VIEW pairs AS
    SELECT a.tenant,a.id,x,y FROM a
    LEFT JOIN b ON a.tenant=b.tenant AND a.id=b.id;
```

In session A, leave the new row uncommitted.

```sql
BEGIN;
INSERT INTO b VALUES (31,3,10,77);
```

Start the update in B.

```sql
UPDATE pairs v JOIN steps s ON s.tenant=v.tenant AND s.id=v.id
SET v.x=v.x+COALESCE(v.y,10)+s.delta
WHERE v.tenant=3 AND v.id=10;
```

Commit A while B waits. Both MySQL 8.4.11 and fsdb change one row in B.
The value of `a.x` is 132 (50 + 77 + 5). At `fbca7c53`, fsdb skipped the
wait and stored 65 (50 + 10 + 5). If A rolls back, 65 is correct.

The updating statement can also wait on the preserved side of the view
or on `steps`. After a key move it must bind the surviving rows again.
A nonunique secondary key can lead to several primary keys. Each matching
target row changes once. A missing partner holds its insertion gap at
REPEATABLE READ, while READ COMMITTED allows the insert after the update
statement finishes.

## What the comparison measured

The pinned MySQL 8.4.11 container returned identical observations twice.
Native .NET 10 Release builds at `fbca7c53` and `a75c9f36` ran in memory
and with a fresh WAL directory. Both modes agreed at each revision.
The 1,130 schedules include 1,106 distinct combinations of setup, statements,
isolation and transaction outcome. They exercise both write targets, left
and right joins, reversed and descending keys, partial matches, duplicates,
key moves, rollback and the locks held after the joined update.

| Differences from MySQL | Before | After |
| --- | ---: | ---: |
| Wait decision | 441 | 0 |
| Affected count of the second statement | 83 | 0 |
| Affected count or final data | 139 | 29 |
| Any observed difference | 452 | 29 |
| First transaction rejected at commit with 1205 | 13 | 29 |

The rows overlap. Each schedule compares the contents of all three tables.
MySQL waits come from `performance_schema.data_lock_waits`. The fsdb
client checks whether the statement finishes while the owner is still
open. A longer first-query window avoids counting startup time as a lock.
In a separate check the owner stayed open for the waiter's one-second
lock timeout. Both final builds and MySQL returned 1205 on the same 12
of 20 schedules. The other eight completed with matching counts and data.
The in-process regressions in `TransactionTests.fs` also observe the lock
graph directly.

## Remaining SERIALIZABLE conflicts

[Follow-up at `4257d7e5`](2026-12-16-serializable-commits.md) resolves the
29 commit differences described here for the tested schedules.

At `a75c9f36` all remaining differences involved commit validation. In a separate
run of all 96 SERIALIZABLE schedules, B finished or timed out before A was
allowed to commit or roll back. MySQL and both fsdb modes timed out on
the same 48 statements in B. Only fsdb rejected commits in A.

To reproduce one, use the initial fixture with both connections set to SERIALIZABLE.
In A, run `BEGIN` and `UPDATE b SET y=y+7 WHERE pk=12`. In B, run the
joined update above with `v.tenant=1 AND v.id=10`. Commit A after B finishes.

B uses `pk=11` and can finish immediately. MySQL commits A as well, leaving
`y=207` at `pk=12`. At `a75c9f36`, the intervening commit invalidated A's
whole-catalog snapshot. A got 1205 and its change was absent after rollback.
The original plan made B wait unnecessarily for A. Narrower locking exposed
18 new commit conflicts and resolved two earlier ones. In total 128
schedules gained correct counts or data and 18 lost correct final data.

Relaxing validation requires tracking reads outside the keys locked by a
write. In particular, concurrent transactions that both count an empty
table and insert different keys must still guard against write skew.

The secondary cursor covers visible whole-column integer and decimal keys
on tables with a supported primary key. The comparison does not establish
plan parity for text secondary keys, small-table scan choices, arbitrary
join trees or other index combinations.
