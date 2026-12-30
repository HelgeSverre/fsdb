# Which rows count toward OFFSET inside EXISTS?

Two matching rows can satisfy `EXISTS(... LIMIT 1 OFFSET 1)` even when both
project the same value. In MySQL 8.4.11, a redundant `DISTINCT` or
`GROUP BY` disappears before the offset is applied. A group consumed by
`HAVING` survives.

Run this example in an empty database.

```sql
CREATE TABLE parent (id INT PRIMARY KEY, k INT);
CREATE TABLE child (
  id INT PRIMARY KEY, k INT, n INT, active INT,
  KEY by_key (k), KEY by_key_n (k, n)
);
INSERT INTO parent VALUES (0,0),(1,1),(2,2),(3,3),(4,2),(5,NULL);
INSERT INTO child VALUES
  (10,1,1,1),(20,2,2,1),(21,2,2,0),
  (30,3,1,1),(31,3,2,1),(32,3,3,1),(40,NULL,1,0),(41,NULL,2,1);

SELECT p.id,
       EXISTS(SELECT DISTINCT 1 FROM child c WHERE c.k=p.k
              LIMIT 1 OFFSET 1) AS two_rows,
       EXISTS(SELECT c.id FROM child c WHERE c.k=p.k
              GROUP BY c.n LIMIT 1 OFFSET 1) AS unused_groups,
       EXISTS(SELECT 1 FROM child c WHERE c.k=p.k
              GROUP BY c.n HAVING 1 LIMIT 1 OFFSET 1) AS two_groups
FROM parent p ORDER BY p.id;
```

| id | two_rows | unused_groups | two_groups |
|---:|---:|---:|---:|
| 0 | 0 | 0 | 0 |
| 1 | 0 | 0 | 0 |
| 2 | 1 | 1 | 0 |
| 3 | 1 | 1 | 1 |
| 4 | 1 | 1 | 0 |
| 5 | 0 | 0 | 0 |

For parents 2 and 4 both rows have `n = 2`. The third subquery produces
only one group, so the offset exhausts it. Parent 5 has a null key and
ordinary equality finds no rows. Forcing a scan with
`IGNORE INDEX (by_key, by_key_n)` preserves the answers.

## Binding still matters

- MySQL checks the fields, then grouping keys, then ordering positions.
  In `SELECT 1 ... GROUP BY c.missing ORDER BY 2`, error 1054 identifies
  `c.missing` in the group statement.
- In `EXISTS` without `HAVING`, each wildcard occupies one position.
  `SELECT c.* ... GROUP BY 2` fails with 1054. Adding a second select
  item makes position 2 valid. With `HAVING 1 ORDER BY 2`, the second
  column of `c.*` is visible.
- An aggregate in the projection or ordering, a window function,
  `HAVING` or `WITH ROLLUP` can require the groups. Invalid window
  functions and multi-column operands in a grouping key still fail.

## When an index can answer

For a positive literal limit, a complete equality lookup or a fully
covered integer interval can answer by comparing the number of matches
with the offset. Equality at the boundary means false. An uncovered
predicate such as `AND c.active = 1` still needs evaluation. The index
alone would give parents 2 and 4 a false positive.

The [index count timings](../../benchmarks/results/2026-12-30-exists-offset.md)
show the effect of using a count directly. The [filtered query timings](../../benchmarks/results/2026-12-30-filtered-exists.md)
measure the cost of checking rows within the selected range.

## Filters outside the index

For a predicate such as `c.k=p.k AND c.n>=2 AND c.active=1`, the index
on `(k,n)` narrows the search. When Fsdb can evaluate every remaining
condition as a side-effect-free integer filter, it skips only the rows
that pass that filter and stops at the next match. Duplicates count.
Queries with a `HAVING` condition may need the full group count. If
a comparison requires a conversion or an unsupported expression, the
ordinary predicate evaluator remains responsible for the result.

For text keys the equality prefix must use the stored collation.
Under `utf8mb4_0900_ai_ci`, a lookup for `blue` can find both `BLUE`
and `blüe` in different parts of the index. In the
[regression fixture](../../tests/Fsdb.Tests/ExecutorSubqueryTests.fs)
only the second spelling has active rows. With offset 2, the search for
inactive rows examines 10 rows in total and the search for active rows
examines 160. A null outer key cannot match ordinary equality. The
null-safe comparison `<=>` can match stored nulls.

The `802ce28d` build agreed with MySQL 8.4.11 on 3,420 combinations of
bounds, filters, aggregate functions, derived sources and index hints,
49 offset boundary cases, 132 text prefix cases and 540 additional
text and null comparisons. Replaying the earlier SQL and prepared
statement checks below also produced no differences.

## Differential checks

The pinned [MySQL image](../compose.yaml) ran 8.4.11. Fsdb ran over the
wire at `1e0e62e3` and `341d9149`. Comparisons included ordered rows,
numeric error codes and messages, and `SHOW WARNINGS`. Cases overlap
between sets. The 3,050 distinct standalone statements had 643 mismatches
before and zero after.

| Set | Cases | Mismatches before | Mismatches after |
|---|---:|---:|---:|
| Offset boundaries | 70 | 6 | 0 |
| Aggregates, grouping and ordering | 34 | 16 | 0 |
| Index hints, filters, joins, limits and negation | 2,200 | 387 | 0 |
| Binding and diagnostic precedence | 29 | 15 | 0 |
| Wildcards and ordinal positions | 120 | 101 | 0 |
| Seeded combinations of predicates and limits | 600 | 120 | 0 |
| SQL-text prepared executions, four statements with five bindings each | 20 | 6 | 0 |

A separate set of 100 statements tested `GREATEST` and `LEAST` in ordinary
queries, subqueries and prepared statements. Both functions require at
least two arguments, even if the only argument is `NULL` or an index can
answer the surrounding `EXISTS` without evaluating the expression. The
62 differences in this set fell to zero.

The full compatibility run retained nine of the original eleven differences
in 19,207 steps. The two corrected steps were `GREATEST()` and `LEAST()`.
The remaining differences concern identifier case, quoted names and an
optimizer hint warning. The scalar, relational, commerce and volume
scenarios all passed.
