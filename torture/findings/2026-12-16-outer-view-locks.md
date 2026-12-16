# Locking a joined update through an outer view

MySQL 8.4.11 can update either input of a left or right join view when
the update joins the view to another table. Which rows the statement
visits matters even when only one table changes. An early read of a
missing partner can change the value written to the preserved row.

## Reproduction

Use a fresh schema on the [pinned MySQL server](../compose.yaml) and on
fsdb. Run the fixture once per example. Both connections use the same
schema.

```sql
CREATE TABLE a(tenant INT, id INT, x INT, PRIMARY KEY(tenant,id));
CREATE TABLE b(tenant INT, id INT, y INT, PRIMARY KEY(id,tenant));
CREATE TABLE steps(tenant INT, id INT, delta INT, PRIMARY KEY(tenant,id));
INSERT INTO a VALUES (1,10,10),(1,20,20),(2,10,30),(2,20,40),(3,10,50);
INSERT INTO b VALUES (1,10,100),(1,20,200),(2,10,300),(2,20,400),(4,10,600);
INSERT INTO steps VALUES
  (1,10,1),(1,20,2),(2,10,3),(2,20,4),(3,10,5),(4,10,6);
CREATE VIEW pairs AS
  SELECT a.tenant,a.id,x,y FROM a
  LEFT JOIN b ON b.id=a.id AND a.tenant=b.tenant;
```

## A row that is still missing

In session A, leave the transaction open.

```sql
START TRANSACTION;
INSERT INTO b VALUES (3,10,500);
```

Run this update in session B.

```sql
SET SESSION TRANSACTION ISOLATION LEVEL READ COMMITTED;
UPDATE pairs v JOIN steps s ON v.tenant=s.tenant AND s.id=v.id
SET v.x=v.x+COALESCE(v.y,10)+s.delta
WHERE v.tenant=3 AND v.id=10;
```

Session B waits. Issue `COMMIT` or `ROLLBACK` in A, then inspect
`SELECT x FROM a WHERE tenant=3 AND id=10` in B.

| Change held in A | End of A | Value of x |
|---|---|---:|
| Insert the missing row | Commit | 555 |
| Insert the missing row | Roll back | 65 |
| Move the row from tenant 4 to 3 | Commit | 655 |
| Update the row for tenant 2, ID 10 | Commit | 65, without waiting |

The same observations hold at `REPEATABLE READ`. Both parts of the key
matter. Table `b` stores them in the opposite order from `a`. When B
assigns to `v.y` instead, the insert that rolls back leaves zero rows
to change. An open update that finds no partner protects the insertion
gap at `REPEATABLE READ`. At `READ COMMITTED` a later insert can proceed.

## One lookup per driver row

With the original fixture, hold a change to the second adjustment in A.

```sql
START TRANSACTION;
UPDATE steps SET delta=delta+7 WHERE tenant=1 AND id=20;
```

In B, omit the ID from the filter.

```sql
UPDATE pairs v JOIN steps s ON v.tenant=s.tenant AND s.id=v.id
SET v.x=v.x+COALESCE(v.y,10)+s.delta
WHERE v.tenant=1;
```

MySQL's `EXPLAIN` reports `ref` on the leading column of the primary key
of `a`, then `eq_ref` lookups on `s` and `b`. B waits for A. After A
commits, the two rows for tenant 1 have `x=111` and `x=229`, ordered
by ID. Reading the old adjustment would give 222 for the second row.

Changing the view join to `ON b.id=a.id` and filtering B to tenant 1,
ID 10 visits the three rows of `b` with ID 10. A writer holding ID 20
can proceed independently. Adding
`AND (b.tenant=a.tenant OR b.tenant=2)` restricts the lookup to tenants
1 and 2. Assigning to `v.y` changes three rows in the first case and
two in the second.

The input order matters for an uncommitted insert. For
`WHERE v.tenant=4`, an insert of `(4,10,46)` into `a` makes B wait at
`REPEATABLE READ`. A commit gives `x=652`. At `READ COMMITTED`, B
finishes with zero changes before A commits. A pending insert into a
matching prefix of the optional input can make B wait at either level.

## Coverage and limits

The [transaction tests](../../tests/Fsdb.Tests/TransactionTests.fs)
observe the wait graph and check the stored rows after the owner ends.

```sh
just test --filter-test-list 'outer view waits' --sequenced --no-spinner
```

The two-session comparison uses the MySQL 8.4.11 image pinned in
`torture/compose.yaml`. It compares wait decisions, affected rows and
the ordered contents of all three tables. The baseline is `5653713c`.
Counts are schedules, including variants of the same query. A schedule
can disagree on both waits and results.

| Group | Schedules | Baseline wait differences | Baseline result differences |
|---|---:|---:|---:|
| Index order, join direction, aliases and projections | 204 | 94 | 0 |
| Key types and literal values | 176 | 48 | 0 |
| Changes in progress and locks held after the statement | 96 | 32 | 7 |
| Partial keys, alternatives and residual predicates | 341 | 96 | 20 |
| Inserts, deletes and key moves during a scan | 152 | 72 | 37 |
| **Total** | **969** | **342** | **64** |

The baseline waits unnecessarily in 212 schedules and misses 130 waits.
All 64 result differences occur among those missed waits. The Release
build at `1b737c5d` matches MySQL in all 969 schedules both in memory
and with the WAL enabled.

Two runs against MySQL reproduce the same results. MySQL exposes waits
in `performance_schema.data_lock_waits`. The fsdb comparison checks
whether the second client is still pending before releasing the first.
A separate in-memory run keeps the first transaction open and sets
`innodb_lock_wait_timeout=1` on the second connection. All 428 expected
waits return 1205 and the other 541 statements complete with the expected
affected-row count.

The point cases include signed and unsigned integers, decimals, dates,
text with matching collations and binary strings. The partial scans
cover direct integer primary keys. A [follow-up comparison](2026-12-16-outer-view-prefixes.md)
covers partial text and other typed keys, including a second wait after a
key move. A materialized input can require a wider scan. Competing
secondary indexes, deeper joins and other isolation levels remain open.
