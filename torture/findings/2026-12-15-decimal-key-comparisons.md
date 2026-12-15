# DECIMAL keys near the DOUBLE precision boundary

The [joined-view lock probe](2026-11-26-joined-view-primary-key-gaps.md#exact-decimal-keys)
exposed an update that changed extra rows when its key was written in
scientific notation. A single table reproduces the underlying comparison.
The examples use the [pinned MySQL 8.4.11 image](../compose.yaml).

## Three keys, one DOUBLE

```sql
CREATE TABLE prices (k DECIMAL(23,5) PRIMARY KEY, n INT);
INSERT INTO prices VALUES
  (9007199254740993.00004, 1),
  (9007199254740994,       2),
  (9007199254740994.00001, 3);

SELECT n, k = 9007199254740993.00004e0 AS same FROM prices ORDER BY n;
SELECT n FROM prices WHERE k = 9007199254740993.00004e0;
SELECT n FROM prices WHERE k = 9007199254740993.00004;
```

The projection returns `same = 1` for all three rows. All three keys map
to the same binary64 value. The first filter returns row 2, even with
`IGNORE INDEX(PRIMARY)`. MySQL parses the exponent literal as DOUBLE, then
[folds its shortest round-trip spelling](https://github.com/mysql/mysql-server/blob/mysql-8.4.11/sql/sql_const_folding.cc#L455-L597),
`9007199254740994`, into a DECIMAL
comparison. The last filter uses the exact decimal spelling and returns row 1.

Other comparisons depend on how the server accesses the table. In the
following probes, `b` stands for the SQL literal `9007199254740993.00004e0`
and `o.k` is a DOUBLE column holding that value in an outer query.

| Predicate | Primary index available | `IGNORE INDEX(PRIMARY)` |
|---|---|---|
| `k = b`, `b <=> k`, `k IN (b)`, `k BETWEEN b AND b` | 2 | 2 |
| `k = (SELECT b)` | 2 | 2 |
| `k = (SELECT b FROM gate LIMIT 1)` with a nonempty `gate` | 2 | 1, 2, 3 |
| `k = b + 0`, `k IN (b, -1)` | 2 | 1, 2, 3 |
| `k BETWEEN b AND 1e17` | 2, 3 | 1, 2, 3 |
| `k + 0 = b` | 1, 2, 3 | 1, 2, 3 |
| Correlated `COUNT(*)` with `k = o.k` or `k = (SELECT o.k)` | 1 match | 3 matches |

Fsdb can use a scalar subquery's cached DOUBLE result to select an index
key. This path accepts a stable, unfiltered read of a literal or column
from one physical table when the query can return at most one row. The
original predicate still checks each candidate. An empty source yields
NULL. Without a limit, two rows raise error 1242. A missing table raises
error 1146.

MySQL also folds a range boundary that loses its sign when truncated to
the column scale. For `DECIMAL(8,2)`, zero satisfies `d < -0.0001` and
fails `d < -0.01`. The same holds for unsigned columns. The
[predicate regressions](../../tests/Fsdb.Tests/ExecutorSubqueryTests.fs)
exercise index and scan paths separately.

## Conversion and overflow

Converting a DOUBLE directly to a CLR decimal dropped significant digits.
For example, inserting `9007199254740993e0` and `9007199254740993.00004e0`
into a DECIMAL primary key caused a duplicate-key error. The round-trip
spellings keep the two stored values distinct at `9007199254740992` and
`9007199254740994`.

For a `DECIMAL(5,2)` column, `999.995e0` rounds past the maximum.
Strict writes return error 1264 with the input row number and roll back
the failed statement. Earlier writes in the transaction can still commit.
`INSERT IGNORE` stores `999.99` and reports warning 1264. The input
`999.991e0` rounds to `999.99` with note 1265. The
[query handler tests](../../tests/Fsdb.Tests/QueryHandlerTests.fs) also cover
`INSERT … SELECT`, both upsert branches and restoring strict behavior on the
next statement. Exact limit checks cover declared precisions through 28 digits.

## Joined-view locks

Use the three keys above in `parent(id,n)`, `partner(id,seq)` and
`gate(id,delta)`. The primary keys are `id`, `(id,seq)` and `id` respectively.
Set each `seq` to 20 and each `delta` to 100.

```sql
CREATE VIEW active AS
  SELECT p.id, p.n, s.seq FROM parent p JOIN partner s ON p.id = s.id;

UPDATE active a
JOIN (SELECT id AS gate_id, delta FROM gate) g ON g.gate_id = a.id
SET a.n = a.n + g.delta
WHERE a.seq BETWEEN 20 AND 22 AND a.id = 9007199254740993.00004e0;
```

The update changes only `n = 2` to `102`. At both REPEATABLE READ and
READ COMMITTED a competing update to that key waits in all three tables.
The lower neighboring key remains writable. Removing the matching gate
row leaves a protected gap at REPEATABLE READ and allows an insert at
READ COMMITTED. If a second session has already inserted the missing key
and holds the transaction open, the update waits. Commit makes one row
eligible and rollback leaves zero. The [transaction tests](../../tests/Fsdb.Tests/TransactionTests.fs)
observe the wait before releasing the owner.

## Differential results

Each observation compares one ordered query result, affected-row count,
diagnostic list or error with MySQL. The focused comparison repeats positive
and negative bounds, both operand orders, index hints and NULL outer values.
The separate two-session checks cover lock waits and final rows.

| Observations matching MySQL | Fsdb `fde8c9b7` | In memory | WAL |
|---|---:|---:|---:|
| Projections and filters | 24/112 | 112/112 | 112/112 |
| Correlated counts | 5/10 | 10/10 | 10/10 |
| Casts and warnings | 8/16 | 16/16 | 16/16 |
| Writes and diagnostics | 5/9 | 9/9 | 9/9 |
| Joined updates and final rows | 0/4 | 4/4 | 4/4 |
| **Total** | **42/151** | **151/151** | **151/151** |

An additional 51 scalar checks with zero, one and two source rows match
MySQL in both storage modes. The separate [joined-view schedule
oracle](../scripts/joined-view-primary-gap-oracle.py) passed the 635 checks
at the time on MySQL and in both Fsdb modes. The [later commit
checks](2026-12-15-global-read-commit.md) bring that suite to 654.

These measurements cover the selected precision boundary. Wider DECIMAL
values, other optimizer choices and arbitrary materialized subqueries
remain outside this comparison.
