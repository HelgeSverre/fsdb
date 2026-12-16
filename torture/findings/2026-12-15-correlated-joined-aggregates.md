# Joined aggregates in correlated subqueries

Fsdb used to execute a joined `SUM` for each outer row, even if hundreds
of rows asked for the same key. It also inferred some result types from
only one input to the join. A client could receive the wrong decimal
scale before reading the first row.

The [SQL fixture](2026-12-15-correlated-joined-aggregates.sql) uses eight owners,
nine charges and four prices. Run it in an empty UTF-8 database. MySQL
8.4.11 from the [pinned image](../compose.yaml) produced these results
for the first query.

| Owner | SUM | AVG(DISTINCT amount) | COUNT(DISTINCT units) |
| --- | ---: | ---: | ---: |
| 1, 2 | 11.25 | 3.375000 | 2 |
| 3 | -1.25 | -1.250000 | 1 |
| 4 | 17.50 | 3.750000 | 2 |
| 5, 6, 7, 8 | NULL | NULL | 0 |

Owners 1 and 2 share a key under `utf8mb4_unicode_ci`. Two prices match
the 4.50 charge, so it contributes twice to the sum and once to the
distinct average. Owner 3 matches a NULL tag via `<=>`. The NULL tenant
of owner 5 cannot match via `=`. Owner 7 has an all-NULL group. Owner 8
has no matching price and recovers a total of 6.25 with a left join.

## Plan and result types

The planner extracts qualified equality keys from `WHERE` and eligible
inner join conditions. It evaluates the original aggregate grouped by
the inner keys and looks up the typed result for each outer key. Each
subquery owns its own groups for the duration of the statement. A missing
key gives zero for counts and NULL for the other aggregates.

Eligible inputs include exact numeric fields, bounded integer expressions
and selected conditional and distinct forms. The planner leaves groups
with a `LIMIT`, unsafe expressions or incompatible key comparisons to
ordinary evaluation. If a speculative pass emits a diagnostic, Fsdb
discards that pass and its warning history before evaluating the original
query.

The first query returns decimal widths and scales of (34, 2) and (16, 6).
Fsdb now binds columns from all join inputs before inferring aggregate
metadata. A missing or ambiguous column produces 1054 or 1052 before
predicate conversion. Integer `ABS` reports `BIGINT`, which accommodates
the magnitude of the minimum signed `INT`.

## Numeric conversion

A comparison against a computed numeric expression converts a quoted
bound on first use. In the last query the first comparison emits a
`DECIMAL` warning for `'3x'` and the second emits a `DOUBLE` warning for
`'1x'`. Both have code 1292. The returned sums are 4 and 2.

An integral string bound on a stored `BIGINT` can distinguish adjacent
keys above 2^53. A computed integer expression can instead compare as
`DOUBLE`. With a decimal operand, one quoted `IN` candidate keeps exact
equality while a constant list of two quoted candidates compares as
`DOUBLE`. The [diagnostics tests](../../tests/Fsdb.Tests/QueryHandlerDiagnosticsTests.fs)
also cover a strict update. A malformed decimal comparison used to change
two rows. MySQL and both Fsdb modes reject it with 1292 and preserve all
three original values.

## Differential results

The same inputs ran on MySQL and on native Fsdb in memory and with a
fresh WAL directory. Both Fsdb modes agreed. The columns below count
cases matching MySQL. The suites overlap and measure different things.

| Suite | Cases | Before `b350a11e` | After `9a9e29a6` |
| --- | ---: | ---: | ---: |
| Joined aggregates | 480 | 80 | 480 |
| Focused metadata, binding, values and warnings | 18 | 1 | 18 |
| Joined conversion warnings | 192 | 67 | 148 |
| Joined and standalone predicate controls | 69 | 21 | 53 |
| Direct numeric comparisons and membership | 132 | 104 | 130 |
| Empty and nullable field controls | 81 | 30 | 81 |
| Field comparisons on large numbers | 60 | 3 | 54 |
| Counts for adjacent large values | 225 | 86 | 221 |
| Adjacent large values identified by row | 225 | 75 | 215 |
| Strict updates, including no-op statements | 15 | 11 | 12 |

The 480 queries cross ten join shapes, two choices of equality for each
of two keys, six sets of aggregates and a version with or without
`LIMIT 1`. That limit disables grouping while preserving the single
aggregate row. Checks compare ordered results, field names, type codes,
widths, scales, unsigned flags and warnings. The earlier discrepancies
include decimal formatting. The [wire tests](../../tests/Fsdb.Tests/QueryHandlerTests.fs)
check prepared and ordinary descriptors on empty and populated results.

## Work and latency

Adding 200 copies of the first key to the fixture gives 208 outer rows.
The [executor regression](../../tests/Fsdb.Tests/ExecutorSubqueryTests.fs)
checks each query separately. Each of the seven newly grouped projections
went from 2,716 to 232 examined rows. The existing `COUNT(*)` control
went from 244 to 232.

The timings use a separate, larger fixture. Both revisions ran as
native Release builds in memory on an Apple M2 Max with 12 cores, 32 GiB
RAM, macOS 15.6, .NET SDK 10.0.401 and runtime 10.0.12, with no process
limits. The client used PyMySQL 1.2.4 over loopback. Each sample includes
fetching all 240 rows. After three warm-ups, 12 pairs alternated which
build ran first. Every result was checked against MySQL outside the timed
interval. MySQL supplied the reference rows only.

Use the fixture schema and prices. For IDs `i` from 1 through 240 on
both sides, set the tenant to `i % 3`, the owner tag to `k` followed by
`i % 41` and the charge tag to `K` followed by `i % 37`. Each charge
has amount `i + 0.25`, units `i % 12` and SKU `1 + i % 2`. Select the
owner ID and one scalar aggregate at a time using the first query's
join and filters. Order by owner ID.

| Projection | Before median (ms) | After median (ms) | Speedup |
| --- | ---: | ---: | ---: |
| `SUM(c.amount)` | 128.286 | 3.964 | 32.4× |
| `AVG(DISTINCT c.amount)` | 125.908 | 4.406 | 28.6× |
| `MIN(units)` | 121.025 | 2.933 | 41.3× |
| `MAX(p.price)` | 128.466 | 2.898 | 44.3× |
| `COUNT(DISTINCT c.units)` | 121.895 | 4.012 | 30.4× |
| `SUM(c.units*p.price)` | 124.271 | 3.208 | 38.7× |
| `SUM(IF(p.price>4,c.units,NULL))` | 126.197 | 4.731 | 26.7× |
| `COUNT(*)` | 2.612 | 1.970 | 1.3× |

## Remaining differences

- All 192 joined warning probes returned the expected rows. Warning
  counts differed in 44 cases. Thirty depended on join filter order,
  twelve used `BETWEEN` and two combined Boolean predicates. For example,
  with `o.id IN (6,7)`, MySQL's `EXPLAIN FORMAT=TREE` places
  `CAST(c.units AS DOUBLE) < '3x'` below the hash join and the tenant
  and tag checks above it. This emits one warning even though neither
  owner gets a non-NULL sum. With only `o.id=6`, MySQL substitutes that
  owner's tenant and tag and tests them before the cast. No warning is
  emitted in either engine for the single-owner query.
- The direct comparison controls differed on warnings for decimal
  strings with extreme exponents. A fractional bound such as
  `'9007199254740993.1x'` on a stored `BIGINT` can produce two warnings
  on MySQL and one on Fsdb. The wider row-identity controls still
  disagree on `'9007199254740993.00000000000001'`. The fractional tail
  can disappear when the literal is rounded to fit a .NET decimal.
  The [follow-up on quoted bounds](2026-12-16-correlated-numeric-bounds.md)
  resolved those differences in the original direct, large-number and
  row-identity checks.
- Three strict updates returned success with zero changed rows where
  MySQL reported 1292. Two used an owner with no matching charge. The
  third used a constant `IN` list and selected no owners. All 15 final
  table states matched MySQL.
- The general compatibility suite returned the same ten differences
  across 19,170 steps before and after. The failing SQL, classifications
  and details matched after normalizing generated database names. These
  include identifier casing and a mixed-type join with `IN (1,NULL)`.
  The [subsequent join-order change](2026-12-15-numeric-join-order.md)
  resolved that join case on the compatibility suite.
