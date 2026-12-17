# HAVING visibility and filtered covering scans

Compared `04712595` with `f5190c09` using the [pinned MySQL 8.4.11
image](../compose.yaml). Both Fsdb builds ran in memory and with a
fresh WAL directory. The [earlier planner comparison](2026-12-17-dependent-indexes.md)
identified two clues. A projected outer reference could have the wrong
label in EXPLAIN, and a local comparison could suggest an outer lookup.

## What a HAVING subquery can see

```sql
CREATE TABLE t(id INT PRIMARY KEY, k INT);
INSERT INTO t VALUES (1,10),(2,20),(3,NULL),(4,20);
CREATE TABLE h(f INT PRIMARY KEY);
INSERT INTO h VALUES (1),(2),(20);

SELECT p.id + 1 AS x FROM t p GROUP BY p.id
HAVING (SELECT COUNT(*) FROM h c WHERE c.f=x);

SELECT p.id FROM t p GROUP BY p.id
HAVING (SELECT COUNT(*) FROM h c WHERE c.f=p.k);
```

The first query returns one row with `x=2`. Neither source defines `x`,
so the subquery falls back to the projected expression. A matching
source column takes precedence. An aggregate alias in that position
raises 1247 and a window alias raises 3594.

The second query fails with 1054 and SQLSTATE `42S22` in the inner
WHERE clause. Although `p.id` determines `p.k`, the group exposes only
`p.id`. Selecting `p.k` directly or grouping by it makes it available.
This binding check also applies on an empty table and with
`ONLY_FULL_GROUP_BY` disabled. An aggregate such as `MAX(p.k)` that
belongs to the outer group can still read its input.

```sql
SELECT ROW_NUMBER() OVER (ORDER BY p.id) AS n FROM t p
HAVING (SELECT COUNT(*) FROM h c WHERE c.f=p.k);

SELECT ROW_NUMBER() OVER () AS n FROM t p
HAVING (SELECT MAX(p.k)) > 0;
```

The first query keeps IDs 2 and 4. MySQL assigns them row numbers 1 and 2.
The second query forms a single group because the nested aggregate
belongs to the outer query. It returns one row with `n=1`. A window key
that breaks the grouping rule now identifies its own window in the error.

## When a filtered scan takes locks

Use two sessions in the same database with default REPEATABLE READ.
In session B, create the table before session A starts its transaction.

```sql
CREATE TABLE o(pk INT PRIMARY KEY, owner INT, tenant INT NOT NULL, flag INT);
INSERT INTO o VALUES (1,10,10,10),(2,11,10,20),(3,20,20,30),
                     (4,99,30,40),(5,NULL,50,50);

-- A
START TRANSACTION WITH CONSISTENT SNAPSHOT;

-- B
UPDATE o SET flag=109 WHERE pk=1;
ALTER TABLE o ADD INDEX u(owner), ALGORITHM=INPLACE;

-- A
SELECT COUNT(*) FROM o WHERE owner=owner;
SELECT COUNT(*) FROM o IGNORE INDEX(u) WHERE owner=owner;
SELECT COUNT(*) FROM o WHERE pk>0 FOR SHARE;
```

In this fixture, both the self-comparison and the full primary range
can use the new covering index. They raise 1412 (`HY000`) because the
index was created after A's read view. Ignoring the index returns 4
because `owner=owner` excludes the NULL row.

With A still in its transaction, B can acquire `FOR UPDATE NOWAIT`
on either primary key 1 or 3. Use a new transaction for each probe and
roll it back immediately. Then run the selective control in A.

```sql
SELECT COUNT(*) FROM o WHERE pk>=2 FOR SHARE;
```

A returns 4. B can still lock key 1, while key 3 now fails with 3572.
Roll back A after the probes. The old implementation locked both keys
on the rejected scan. The fix checks key availability before acquiring
the primary range locks.

For a forced index starting with `tenant`, predicates such as
`tenant=owner AND owner=10` can supply a bound on the leading key.
An additional `tenant=12` makes that conjunction impossible. The
[regressions](../../tests/Fsdb.Tests/QueryHandlerTests.fs) also cover
reversed comparisons, selective ranges, invalid columns and zero limits.

## A covering key can scan every entry

The [binary LIKE regression](../../tests/Fsdb.Tests/ExecutorTests.fs)
uses 33 rows and a `VARCHAR(20) COLLATE utf8mb4_0900_bin` column.
For `SELECT id FROM like_indexed WHERE v LIKE '%ab'`, MySQL reports
`possible_keys=NULL`, `type=index`, `key=ix_v` and `Using where; Using index`.
The leading wildcard prevents a range lookup. The full index still
supplies the requested columns. With only a two-character prefix index
or no secondary key, the same predicate uses `ALL`.

In a separate 18-query check, all rows and warning counts matched.
Access fields differed in four cases before the change and one afterward.
For `LIKE '_b%'` on the two-character prefix index, MySQL reports
a covering index scan and Fsdb reports `ALL`. Estimates also differ.

## Results

The new checks compare result values and warning counts on success,
or the error number, SQLSTATE and message on failure. They sort result
rows, so a match establishes the returned values, including assigned
window numbers. It does not establish result ordering. Five two-session
checks also compare lock probes and transaction status. The counts
include overlapping controls across fixtures.

| Comparison | Cases | Differences before | Differences after, each mode |
| --- | ---: | ---: | ---: |
| Filtered reads, hints and limits | 3,456 | 417 | 0 |
| Local comparisons and aggregate scans | 2,304 | 354 | 0 |
| Direct and nested count controls | 34 | 22 | 0 |
| Forced bounds and lock probes | 545 | 80 | 0 |
| Reversed inequalities | 140 | 30 | 0 |
| Aliases and qualification | 1,246 | 296 | 0 |
| Grouped visibility and expressions | 1,397 | 496 | 0 |
| Implicit and explicit grouping with windows | 270 | 154 | 0 |

The [earlier 1,806-query set](2026-12-17-dependent-indexes.md) retained
matching results and warnings. Differences in access type, possible keys,
chosen key, key length and references fell from 96 to zero. A grouped or
projected HAVING reference can now appear as `func` in key order.
Full plan differences fell from 518 to 429. Of those, 416 differ only in
`filtered` and 13 also differ in `Extra` or row estimates.

The new checks extend beyond those 1,806 queries. Of 9,387 EXPLAIN
comparisons in the new checks, 5,355 still differ, down from 7,124.
These include alternative scans, estimates and subquery rendering.
The other five cases test locks without collecting a plan. For snapshot
checks, the second session collected plans against the current schema.
The snapshot session's actual result or error determines read behavior.

Two earlier regression sets were replayed against saved MySQL responses.
The 3,786 result checks from the dependent index comparison still matched.
So did the [covering scan and replacement checks](2026-12-17-covering-scans.md),
including waits and replies from 1,280 two-session schedules and 160
schema-change controls. These observations cover the tested interleavings.
They do not establish equivalence under every concurrent workload.
