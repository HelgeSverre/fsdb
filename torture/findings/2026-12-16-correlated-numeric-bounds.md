# Quoted numeric bounds in correlated subqueries

A string ending in a tiny fractional part can change which row matches
a correlated predicate. A row count can hide the error. The
[SQL fixture](2026-12-16-correlated-numeric-bounds.sql) gives each row a
different power of two and sums the marks. For owner 1, marks 1, 2 and 4
identify the consecutive keys 9007199254740992, 9007199254740993 and
9007199254740994. A sum of 3 means the first two rows matched.

Run the fixture in an empty database. The [pinned MySQL 8.4.11
image](../compose.yaml) and both Fsdb storage modes return these sums
for owner 1. Owner 2 has no matches in the first two queries.

| Predicate | Fsdb before | MySQL and Fsdb after |
| --- | ---: | ---: |
| `k = '9007199254740993.00000000000001'` | 2 | 4 |
| `d = '9007199254740993.00000000000001'` | 2 | NULL |
| `k + 0 = '9007199254740993'` on the materialized input | 2 | 3 |
| `d IN ('9007199254740993', '10')` with `FORCE INDEX (by_d)` | 3 | 2 |
| Same predicate with `IGNORE INDEX (by_d)` | 3 | 3 |
| `k IN ('9007199254740993.1', '10')` with `FORCE INDEX (by_k)` | 4 | NULL |
| Same predicate with `IGNORE INDEX (by_k)` | 4 | 4 |

## Why the rows differ

For a stored `BIGINT`, MySQL tries to convert the literal to an integer
key. It keeps that key if converting it back to `DOUBLE` gives the same
value as converting the original string. The first bound fails that
check. Its `DOUBLE` value is 9007199254740994. A `DECIMAL` comparison
can still see the fractional part, so none of the stored integers equals
the second bound. Fsdb now checks the significant digits when a literal
would otherwise tie after conversion to a .NET decimal.

Arithmetic changes the comparison. In the third example the first two
integers round to the same `DOUBLE`. The lookup over the materialized
rows must keep both candidates. A single quoted `IN` element and a
positive `BETWEEN` filter with identical quoted endpoints use equality
in the tested correlated predicates.

A multi-value list can compare in `DOUBLE` even when the index stores
exact numbers. For the decimal example, MySQL's `EXPLAIN FORMAT=TREE`
shows an index range scan over 10.000 and 9007199254740993.000. Only
the second key exists. Ignoring that index allows both neighbors to
pass the comparison. For the integer example the index probes
9007199254740993, then the list comparison rejects it. A scan can see
the adjacent key that passes. Fsdb keeps the original predicate after
looking up the rounded index keys.

## Warnings

The two queries with `i.k = '1.1x'` warn once when MySQL converts the
string to an integer key at setup. Falling back to `DOUBLE` warns again
when the subquery runs. With `WHERE 0` on the outer query only the
setup warning remains. Both warnings have code 1292. Constant
multi-value lists convert at setup, even when the outer result is empty.

## Differential results

The columns count cases matching MySQL. The baseline was `03945d58`.
The fix in `d7bb73cb` and the cleanup in `599d623a` produced identical
observations. The cleaned-up engine also agreed in memory and with a
fresh WAL directory.

| Group | Cases | Before | After |
| --- | ---: | ---: | ---: |
| No index on the inner table | 875 | 560 | 875 |
| Composite indexes starting with the owner | 875 | 560 | 875 |
| Separate indexes on the numeric fields | 875 | 546 | 875 |
| Materialized derived table | 875 | 516 | 875 |
| Fractional and out-of-range bounds with varied outer inputs | 672 | 489 | 672 |
| Two quoted values with automatic, forced and ignored indexes | 792 | 442 | 792 |
| [Earlier joined aggregate and conversion checks](2026-12-15-correlated-joined-aggregates.md) | 1,497 | 1,412 | 1,434 |
| Smaller correlated controls | 525 | 328 | 525 |
| Same predicates without correlation | 525 | 153 | 153 |
| Additional precision, exponent and interval limits | 310 | 126 | 157 |

Each of the first four groups crosses five operands, 25 bounds and seven
predicates. The operands are signed and unsigned `BIGINT`, `DECIMAL(23,3)`,
`k + 0` and `d + 0`. The tests include repeated owners, a NULL input and
an owner with no rows. They compare ordered rows and warnings. The four
groups and the list checks also compare field names, types, widths, scales
and unsigned flags. The [Expecto regressions](../../tests/Fsdb.Tests/QueryHandlerDiagnosticsTests.fs)
cover individual examples.

These groups deliberately overlap. They measure specific predicates,
so their match rate cannot estimate general MySQL compatibility. No
previously matching case diverged. All four generated torture scenarios
passed. The separate compatibility run retained the same nine differences
over 19,207 steps, including identifier casing. The failing SQL,
classifications and details matched after replacing generated database names.

## Differences at the time of this comparison

The [interval follow-up](2026-12-16-correlated-numeric-intervals.md)
replays these cases and resolves the unequal endpoints and negated
ranges in this sample. The last four queries in the SQL fixture demonstrate
the follow-up.

- The earlier fixture had 60 differences in warning counts and three
  strict updates that reported success with no changes where MySQL
  raised 1292. Final table contents matched.
- Standalone comparisons still differ in 372 of the 525 smaller controls.
  The correlated conversion rules do not cover all ordinary expressions.
- The additional boundary checks had 153 differences. They included
  standalone projections, exponents too large for a signed 64-bit integer,
  unequal endpoints and `NOT BETWEEN`. For example, on the three adjacent
  integer keys, `k BETWEEN '9007199254740993.00000000000001' AND
  '9007199254740994.01'` returned mark 4 on MySQL and marks 2 and 4 on
  Fsdb at `599d623a`. Both now return mark 4.
- MySQL can choose another plan for different data or statistics.
  The forced and ignored index examples isolate the two behaviors.
