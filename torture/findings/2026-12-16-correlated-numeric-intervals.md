# Quoted ranges in correlated subqueries

A decimal index can exclude a row that satisfies the same predicate in
a scan. Run the [SQL fixture](2026-12-16-correlated-numeric-bounds.sql)
in an empty database. Its last four queries cover intervals. For owner 1,
marks 1, 2 and 4 identify the adjacent keys 9007199254740992,
9007199254740993 and 9007199254740994. Summing the marks reveals exactly
which rows contributed.

| Owner 1 predicate and access path | Fsdb before | MySQL 8.4.11 and Fsdb after |
| --- | ---: | ---: |
| `d BETWEEN '9007199254740993' AND '9007199254740994'`, force `by_d` | 7 | 6 |
| Same predicate, ignore `by_d` | 7 | 7 |
| `k BETWEEN '9007199254740993.1' AND '9007199254740993.10'`, force `by_k` | NULL | NULL |
| Same predicate, ignore `by_k` | NULL | 4 |
| `k BETWEEN '9007199254740993.00000000000001' AND '9007199254740994.01'`, scan | 6 | 4 |
| Same bounds with `NOT BETWEEN`, scan | 1 | 3 |

## How the bounds work

The decimal index starts at the stored key 9007199254740993. Only the
second and third rows reach the comparison. A scan compares all three
keys as `DOUBLE`, where the first two values round to the same number.

A stored `BIGINT` can use exact integer comparisons when both quoted
bounds convert to integer keys and round-trip to the original `DOUBLE`
values. If either conversion fails, the whole interval compares as
`DOUBLE`. The two fractional strings ending in `.1` and `.10` both
round to 9007199254740994 as doubles. The stored integer range contains
no keys, so only the scan finds mark 4.

For `NOT BETWEEN`, the two exterior ranges can overlap. Fsdb visits
each candidate once. An upper bound below the unsigned key space can
make the entire predicate true for every non-NULL value. The fixture's
reversed unsigned interval therefore includes all of owner 2's marks,
which sum to 120.

## When conversions warn

The forced index query with `k NOT BETWEEN '1x' AND '3.1y'` emits 15
warnings. Converting the two keys produces two warnings. Preparing the
index range converts the fractional bound again. Each of the two outer
rows then visits six candidates before checking the owner, adding twelve
more warnings. The last query returns no rows but still warns twice when
preparing the aggregate's `BIGINT` bounds.

The [regression tests](../../tests/Fsdb.Tests/QueryHandlerDiagnosticsTests.fs)
also cover a ten-row table with two exterior ranges. MySQL's optimizer
trace estimated a scan cost of 3.35. Eight candidates cost 3.31 and
used the index, producing 19 warnings. Nine candidates cost 3.66 and
used a scan, producing 14 warnings. Fsdb uses these small-table cost
estimates for this non-covering access path. Different data, statistics or
available indexes can change the choice.

## Differential checks

The reference was [MySQL 8.4.11](../compose.yaml). The baseline was
`69b49a5e`. The behavior change in `b047cce9` and the extraction in
`e6b3185f` produced identical observations. Each new case compares ordered
results, field names, type codes, widths, scales, unsigned flags and
ordered warnings. The last column uses a second MySQL run for the
aggregate variants.

| Cases | Observations | Before | After | After with repeat |
| --- | ---: | ---: | ---: | ---: |
| Six access paths, six operands, two predicates and 24 pairs of bounds | 1,728 | 640 | 1,728 | 1,728 |
| Smaller signed and unsigned values and `DECIMAL(9,2)` | 552 | 252 | 552 | 552 |
| Forced and ignored indexes and aggregate inputs | 104 | 39 | 104 | 104 |
| Aggregate variants, repeated owners, NULLs and empty inputs | 2,880 | 1,482 | 2,826 | 2,836 |

All 5,264 new cases returned the same rows and field metadata as MySQL.
The two MySQL runs differed on ten warning counts for an automatically
chosen index with identical fractional bounds under `NOT BETWEEN`.
The data and query text were unchanged.

The other 44 differences were stable. When a primary key selects one
outer row, MySQL can replace the correlated owner with a constant. In
`i.owner = o.id AND i.owner BETWEEN '1x' AND '3x'`, MySQL warns twice
even if that owner has no inner rows. Fsdb warns for each matching row,
so five matches produce ten warnings and an absent owner produces none.

Replaying the [earlier 7,821 cases](2026-12-16-correlated-numeric-bounds.md)
increased exact matches from 7,233 to 7,266. The fixes covered 13 positive
ranges, 18 negated ranges and two joined queries with warning differences.
The remaining 555 differences include standalone expressions, extreme
numeric bounds, joined diagnostics and strict updates. No previously matching case
regressed in either comparison. Memory and WAL runs agreed throughout.
The groups overlap and target known boundaries, so these counts do not
estimate general SQL compatibility.

All four generated torture scenarios passed. In a separate compatibility
run, the baseline and final builds had the same nine differences in
19,207 steps. The SQL, classifications and details matched after replacing
generated database names. Both engines restored their state for every case.
