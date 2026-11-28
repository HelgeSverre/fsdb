# EXPLAIN ANALYZE for correlated top-N

Fsdb's execution plan now names the index used by a correlated ordered
lookup and reports how many times it opened and how many rows it yielded
per loop. The row count comes from the index stream before the residual
filter. In a query that also takes a fallback path for some outer rows,
the plan reports those invocations separately. Observations belong to
the query block, even when two blocks reuse the same table alias.
[MySQL EXPLAIN ANALYZE](https://dev.mysql.com/doc/refman/8.4/en/explain.html#explain-analyze)

In the [SQL fixture](2026-11-27-explain-analyze-correlated-top-n.sql),
MySQL 8.4.11 identifies the `recent` index in the lateral and scalar
queries, a table scan in the sibling with `IGNORE INDEX`, and the
unexecuted lateral input when the outer table is empty. Fsdb previously
showed all three populated inner accesses as `ALL`. Both Fsdb storage
modes now identify the observed index in the lateral and scalar cases,
keep the ignored sibling's scan estimate, and record no lookup for the
empty outer input. The SQL PREPARE control records the index for a bound
limit of one and records no lookup for a bound limit of zero. Fsdb
still shows an estimate for the empty inner input and the nested zero
limit.

| Fsdb access on the fixture | Index rows per loop | Index loops | Other loops |
| --- | ---: | ---: | ---: |
| Lateral with cutoff and offset | 6.00 | 4 | 1 |
| Reverse scalar with cutoff and offset | 3.75 | 4 | 1 |
| Indexed scalar beside an ignored sibling | 0.75 | 4 | 0 |

MySQL sorts the observed inner matches in this fixture. Fsdb reads them
in the requested index suffix order, so the two engines can report
different inner row and loop counts. Runtime details for other access
paths and MySQL's full iterator tree remain open.

## Static EXPLAIN

Replace `EXPLAIN ANALYZE` with `EXPLAIN` in the same SQL fixture to see
the selected index and the leading key parts bound by the outer query.
Fsdb reports `ref`, `recent`, and the references `o.tenant,const` with
the outer table's schema name. The lateral input is a dependent derived
block, including when an index hint forces it to scan. The scalar
queries keep their own plans when they reuse the same alias.

Both Fsdb storage modes matched MySQL 8.4.11 on the inner select type,
access type, key, key length, and references for all 192 variants, up from
64 matches at `45030f74`. These
varied signed and unsigned integer keys, binary and case-insensitive text
keys, scalar and lateral blocks, empty outer inputs, qualified and bare
outer references across schemas, forward and reverse index order, and
index hints.

JSON renders the references as separate entries and shows the access under
the dependent lateral input. TREE names the selected key. The runtime plan
remains responsible for reporting how many invocations seek or fall back for
individual values. Estimates for those probes and nested zero-limit prepared
plan details remain open. [MySQL EXPLAIN output](https://dev.mysql.com/doc/refman/8.4/en/explain-output.html)

### Materialized derived sources

Static `EXPLAIN` binds correlated keys from the output column definitions
of a derived source. A lateral source's output columns can depend on
preceding sources. The reference label uses the derived alias and
output column, such as `o.tenant`, and retains the schema prefix for a
physical source. A bare reference in the inner filter marks the
subquery dependent when only the outer scope supplies the column,
including when `IGNORE INDEX` forces an inner scan.

The wire comparison matched pinned MySQL 8.4.11 on select type, access
type, key, key length, and references in all 192 cases in memory and
with WAL. The baseline at `b977850b` matched 24. The cases combined
integer and collated text keys, scalar and lateral subqueries, bare
and qualified outer names, both index directions, and force and ignore
hints. Outer sources were limited projections, computed projections,
unions, nested derived tables, grouped queries, or a preceding
lateral source. JSON and TREE named the derived reference, and
ANALYZE reported the actual ordered lookups.

### Materialized common table expressions

`EXPLAIN WITH` resolves a CTE in its declaration scope and emits a
derived block for its definition. Repeated references reuse that block.
An unqualified CTE name shadows a physical table, while a schema-qualified
reference still names the physical table. Correlated probes use the
CTE's declared output columns and the alias at the point of reference.

All 192 indexed and ignored-index variants match MySQL 8.4.11 on
inner select type, access type, key, key length, and references in
memory and with WAL. The cases combine direct, renamed, unioned,
chained, and grouped CTEs or lateral projections that read a CTE,
with integer and text keys, scalar and lateral probes, bare and
qualified names, and both index directions. All 192 returned error
1146 at `1ebb8c6e`. The earlier derived-source comparison still
matches all 192 cases. JSON reports the CTE alias and its nested
body. ANALYZE records the observed ordered lookup for each CTE row.
MySQL's CTE merging, automatic temporary indexes, estimates, and
recursive plan details remain open.

### CTE scope across UNION branches

The `WITH` clause applies to every branch of a `UNION`. Validation
uses the same scope as execution. The plan collector shares CTE blocks
across top-level unions, derived and lateral union sources, and unions
inside CTE definitions. When JSON renders a second reference to the
same materialization, it emits `sharing_temporary_table_with` and the
original select ID.

The pinned MySQL 8.4.11 comparison reused the 192 CTE variants in
three forms. Each query used the same CTE in both branches of a
top-level union, a derived union, or a CTE whose body is a union.
All 576 returned error 1146 at `3e9f8ea1`. Both Fsdb storage modes
now match MySQL on the two inner select types, access types, keys,
key lengths, and references in every case. The 192 single-query
CTE comparisons still match. Ordinary missing tables in later
branches still report error 1146. Full plan estimates and the
select ID of a zero-limit UNION result can differ.

### Computed signed-integer prefixes

For `e.tenant = o.tenant + 1`, the pinned MySQL 8.4.11 plan uses the
`recent(tenant,state,stamp DESC,id)` index. Its key reference is
`func,const` when `state` is fixed. Fsdb now binds the outer expression
as an ordered equality key when the declared signed column ranges prove
that addition or subtraction stays within BIGINT. The original predicate
still decides row membership. NULL-safe equality can seek a NULL key,
and ordinary equality with a NULL bound returns no inner row.

On the 10,000-event, 50-request fixture, Fsdb's plan changed from `ALL`
to an ordered lookup that examined two inner rows per outer row. All 50
results matched between Release builds before and after the change. On
native macOS with both servers in memory, the median of seven alternating
query pairs fell from 34.84 ms to 8.76 ms. Each server ran three warm-up
queries before timing.

The pinned oracle also agrees on reversed equality, nested arithmetic,
INT boundaries, NULL-safe equality, repeated bounds, inner column names
shadowing outer names, and the ignored-index controls.

### Shifted signed-integer suffixes

For `e.tenant = o.tenant AND e.state = 1 AND e.stamp + 1 <= o.cutoff`,
MySQL 8.4.11 uses the equality prefix of `recent(tenant,state,stamp DESC,id)`
and sorts the matches. Fsdb previously scanned and sorted. It now seeks to
`stamp <= cutoff - 1` and reads in index order. It translates the bounds
of inequalities and `BETWEEN` when the column's signed type proves that
each addition or subtraction fits in BIGINT. A subtraction such as
`100 - stamp` reverses the inequality on the stored key. Bounds beyond
BIGINT are represented exactly to preserve empty and open-ended slices.
Execution still checks the original predicate before OFFSET and LIMIT.

The pinned comparison matched 74 observations covering both order
directions, index hints, NULL and BIGINT boundaries, arithmetic overflow,
derived aliases, and lateral queries. Expressions that may overflow keep
their ordinary evaluation path. A seeded comparison matched another 300
queries across all five signed integer widths, with duplicate sort keys,
NULLs, long offsets, and either index direction.

On the 10,000-event, 50-request fixture, `EXPLAIN ANALYZE` changed from
`ALL` to an ordered lookup that read two inner rows per request. All
50 results matched. On native macOS, the median elapsed time across
seven alternating query pairs was 32.86 ms before and 12.57 ms after.
Both Release builds ran in memory with three warm-up queries each.

### Leading signed-integer ranges

With `edge(stamp DESC,id)`, a correlated cutoff can now seek on `stamp`
without an equality prefix. The planner accepts direct comparisons,
`BETWEEN`, and bounded signed offsets on either side. A NULL comparison
rejects the slice before any rows are read. The original SQL still
filters rows before OFFSET and LIMIT.

On the 10,000-event, 50-request fixture, `EXPLAIN ANALYZE` now reports
two inner rows per request on `edge`. All 50 results matched between
Release builds. On native macOS, in memory, the median over seven
alternating query pairs fell from 262.16 ms to 3.41 ms after three
warm-up queries per build.

The pinned MySQL 8.4.11 comparison matched all 74 targeted observations,
including derived and lateral reads. In 300 seeded comparisons, both
Fsdb revisions matched 299. The remaining case uses a subtraction that
can overflow. MySQL's ordered read stops at LIMIT before reaching the
overflowing row. When the cutoff is NULL on the left, MySQL skips the
subtraction even in the ignored-index scan. Both Fsdb revisions evaluate
that right operand and return error 1690. Reversing the comparison, or
scanning with a non-NULL cutoff, produces 1690 in both engines.

### Signed BIGINT overflow and empty reads

SQL addition and subtraction over signed BIGINT now raise error 1690
on overflow. The exact DECIMAL and unsigned controls retain their own
arithmetic domains. Integer equality contradictions and constant-false
filters can eliminate a read while still validating column and function
references. A standalone overflowing constant in WHERE can still fail
during condition evaluation.

For the audited correlated equality, an eligible ref lookup evaluates
the overflowing outer key before reading the inner rows. A competing
independent index with no matching key can finish the query first.
Ignoring the ref index also lets an exact local equality reject every
inner row on the scan. A local range predicate retains the error in
the corresponding control.

Projection and sort expressions can overflow on the synthetic row used
to describe an empty result. Fsdb now validates those expressions
in that row's binding scope and defers the error to evaluation on
actual result rows. The pinned MySQL 8.4.11 replay matched all 89
observations, including grouped and windowed empty reads, prepared
limits, wire column types, FOUND_ROWS, and writes.

### NULL left scalar comparisons

The six ordinary scalar comparison operators return NULL when the left
operand is NULL. Binding still checks names, registered function arities,
and scalar subquery width. Runtime evaluation skips a row-dependent right
operand, including a subquery that would otherwise produce an overflow or
multiple rows. NULL-safe equality still evaluates both operands.

MySQL can convert a closed bound before comparison with an integer or
temporal field. That conversion can raise an error, emit warnings, or
assign a session variable. The scalar path preserves those effects for the
audited bounds. Correlated ref lookup can also evaluate the computed key
before reading a row. Row comparisons, constant-sort elimination, and some
conversion diagnostics still differ.

The pinned MySQL replay matches 89 of 105 evaluation cases, up from 32.
The separate closed-bound matrix matches 130 of 135 observations. The
isolated correlated query returns NULL for a NULL left operand, including
with the index ignored. In the larger seeded query, non-NULL cutoffs can
still reach the overflowing row where MySQL stops at LIMIT. `FORCE INDEX
(edge)` preserves the ordered read in that fixture and returns the same
rows as MySQL.

### Transient equality with ordered LIMIT

An unindexed equality such as `e.state = 1` could build a transient key
map and send its rows to filesort. On the audited correlated query that
evaluated an overflowing subtraction beyond the requested slice. Fsdb
now keeps the maintained index order when it can serve the bounded read.
For a sparse exact integer equality it can sort the matching subset by
the stored index key, including its tie-break and traversal direction,
and apply the remaining predicates lazily.

In the reduced MySQL fixture, both the automatic and forced ordered reads
return the second qualifying row. Ignoring the index still raises 1690
on the unordered read. The seeded 300-query replay now matches MySQL.
The 42-case guard comparison agrees in 41 cases, including late integer
equalities, backward traversal, and named-index hints. The existing
forced-index difference with a NULL outer equality key remains.

With 10,000 events and 50 requests, the median in-memory query time fell
from 236.46 ms to 12.20 ms when one third of the events passed the equality.
With four matching events it was 12.44 ms before and 11.46 ms after. Both
native macOS Release builds returned the same rows in seven alternating
query pairs after three warm-up queries each.
