# MySQL 8.4 feature gaps

A map of where fsdb diverges from or lacks MySQL 8.4 functionality. Oracle for
every row is real MySQL 8.4, never sqlite. Evidence comes from source review,
compatibility and torture records, benchmark artifacts, and adversarial parser,
wire, privilege, logging, and persistence tests.

Evidence anchors name files and definitions instead of line numbers so routine
refactors do not silently make them misleading.

This is an open ledger: remove resolved rows, and narrow partially resolved
rows to only the behavior that still differs in the same commit as the fix.

## How to read this document

Impact grades measure disruption to the primary consumers: Laravel/PDO
applications, the `mysql` CLI, and `mysqldump` restore paths.

- **high** — breaks or silently corrupts common client workflows.
- **medium** — feature missing or divergent; a workaround usually exists.
- **low** — rarely exercised surface; parity nicety.

fsdb's stated policy is to refuse rather than answer wrongly. Refusals are
still gaps (the statement does not work), but they are safer than silent
divergences; rows marked *refusal* fail loudly, rows marked *divergence*
behave differently from MySQL without erroring.

The torture ledger `torture/support/known-gaps.json` is hand-reviewed. This
document also covers deliberate implementation ceilings and findings recorded
under `torture/findings/`.

## Contents

- [Summary by area](#summary-by-area)
- [1. SQL statements and parser](#1-sql-statements-and-parser)
- [2. Query execution](#2-query-execution)
- [3. Built-in functions](#3-built-in-functions)
- [4. Data types and values](#4-data-types-and-values)
- [5. Constraints and indexes](#5-constraints-and-indexes)
- [6. Charsets and collations](#6-charsets-and-collations)
- [7. Transactions and concurrency](#7-transactions-and-concurrency)
- [8. Persistence and durability](#8-persistence-and-durability)
- [9. Views and triggers](#9-views-and-triggers)
- [10. Stored routines, events, schedulers](#10-stored-routines-events-schedulers)
- [11. Full-text search](#11-full-text-search)
- [12. Wire protocol and prepared statements](#12-wire-protocol-and-prepared-statements)
- [13. Authentication and privileges](#13-authentication-and-privileges)
- [14. Metadata, administration, logging, replication](#14-metadata-server-administration-logging-replication)
- [15. Differential-testing and performance tails](#15-differential-testing-and-performance-tails)
- [16. Deliberate divergences](#16-deliberate-divergences-accepted-not-targeted-for-parity)
- [17. Relative severity view](#17-relative-severity-view)

## Summary by area

| Area | Current boundary | Largest remaining gap |
|---|---|---|
| [SQL statements](#1-sql-statements-and-parser) | Application-facing DML and DDL are broad | Replication and administrative SQL |
| [Query execution](#2-query-execution) | Common index, join, subquery, ordering, and grouping paths have dedicated plans | General cost-based planning and broader correlated forms |
| [Built-in functions](#3-built-in-functions) | Broad scalar, aggregate, JSON, temporal, planar geometry, and geographic distance/length coverage | Non-point geographic distance/topology and broader SRS definitions |
| [Data types](#4-data-types-and-values) | Common scalar, temporal, JSON, and OGC geometry values | Binary JSON representation |
| [Constraints and indexes](#5-constraints-and-indexes) | Constraints and common equality, range, ordering, grouping, join, and spatial probes | Arbitrary expression ordering and broader grouping paths |
| [Charsets and collations](#6-charsets-and-collations) | ICU-backed charset and collation registry | Exact MySQL UCA weight tables |
| [Transactions](#7-transactions-and-concurrency) | Supported isolation levels, row ownership, optimistic merge, and XA | Remaining coarse write shapes |
| [Persistence](#8-persistence-and-durability) | Opt-in WAL, snapshots, recovery, rotation, and group commit | Foreground rather than background row reclamation |
| [Views and triggers](#9-views-and-triggers) | Single-table, nested, and restricted join views; ordered compound triggers | Complex updatable views |
| [Routines and events](#10-stored-routines-events-schedulers) | Procedures, functions, and scheduled events are persisted and executable | No confirmed gap currently recorded |
| [Full-text](#11-full-text-search) | Maintained inverted indexes and MySQL-shaped scoring | CJK parsing and remaining plan combinations |
| [Wire protocol](#12-wire-protocol-and-prepared-statements) | Prepared statements, TLS, compression, LOCAL INFILE, and multi-results | GTID state tracking and live TLS certificate reload |
| [Authentication](#13-authentication-and-privileges) | Host accounts, caching-SHA2/SHA-256/native credentials, grants, roles, proxy grants, and account policy | Pluggable identity and proxy-user selection |
| [Metadata and administration](#14-metadata-server-administration-logging-replication) | Broad metadata catalogs and live command/session state | Engine-owned contents, logging, and replication |

## 1. SQL statements and parser

Quoted table targets preserve literal dots and escaped backticks through the
[audited DDL, DML, view-write, and cross-database rename paths](torture/findings/2026-10-09-quoted-table-names.md).
The same audit covers CREATE DATABASE affected counts and empty SHOW INDEX
result types, including text collations paired with binary metadata flags.

The application-facing DML surface includes `INSERT`/`REPLACE ... SET`, ODKU,
`IGNORE`, and multi-table forms. `DELETE IGNORE` covers the
[audited conversion-warning policy](torture/findings/2026-10-08-mutation-conversion.md)
and foreign-key row skipping with ordered LIMIT, single-target joined deletion,
and trigger rollback. The [audited delete cases](torture/findings/2026-10-08-delete-ignore.md)
include local trigger-warning lifetimes, multi-target foreign-key blocking,
selected-child identity through CASCADE and SET NULL in either target order,
and the original selected child image in DELETE triggers after those actions;
other ignored-delete error classes and combinations
require further native coverage. `SELECT` covers joins, derived and lateral
sources, `JSON_TABLE`, expression subqueries, set operations, windows, rollups,
and ordinary or recursive query-scoped CTEs. CTEs can lead UPDATE or DELETE and
appear within set-operation branches.

An [identical REPLACE](torture/findings/2026-12-15-replace-key-order.md#affected-rows)
can report one affected row when the conflict is on the last unique key.
Earlier unique keys, incoming foreign keys and DELETE triggers require
the delete path. An AFTER INSERT trigger still runs in either case.

The SELECT modifier pins the complete join order; table-level `STRAIGHT_JOIN`
preserves its left-prefix dependencies while allowing independent inner joins
to move earlier. The table form accepts ON, USING, or no condition and works in reads,
joined mutations, and updatable views. Parentheses around the left FROM chain
preserve its association and allow rendered join definitions to parse back
([oracle and regressions](torture/findings/2026-10-07-straight-joins.md)).
[Comma-separated join operands](torture/findings/2026-11-26-comma-join-scope.md)
retain MySQL's precedence in SELECT, UPDATE, and DELETE. An explicit join's
ON clause sees its own operands even when one is empty. A lateral source can
still reach earlier comma operands where MySQL permits the dependency.
[Left-hand lateral sources in right joins](torture/findings/2026-11-26-left-lateral-right-join.md)
can read the preserved operand in the audited SELECT and joined-write forms.
The join retains MySQL's NULL padding and column order, including `USING`
and `NATURAL RIGHT JOIN`. Prepared parameter types follow the preserved
operands, and result nullability follows the joined column's scope.

DDL covers databases, tables, indexes, views, triggers, users, grants,
`CREATE TABLE ... AS SELECT`, temporary tables, `TRUNCATE`, and `RENAME TABLE`.
Multi-pair renames resolve from left to right and publish atomically. Base
tables retain their data, generated constraint names, and foreign-key
relationships across supported moves. As in MySQL, a triggered table and a
view cannot cross a database boundary.

`EXPLAIN` supports traditional, JSON, and ANALYZE forms. Transaction control,
`SET`, `SHOW`, `USE`, `KILL`, and `DESCRIBE` are text-probed before the grammar
by `QueryHandler.dispatch`.

XA supports start, end, prepare, one- and two-phase commit, rollback, detached
recovery, byte-exact raw and converted transaction identifiers, and durable
prepared branches.

`LOCK TABLES` enforces READ/WRITE ownership, aliases, atomic lock lists,
temporary-table exemptions, transaction boundaries, and implicit view/trigger
dependencies; `UNLOCK TABLE[S]` and disconnect release ownership.

`HANDLER` supports session-local table aliases, natural and named-index
navigation, prefix comparisons, WHERE/LIMIT filtering, temporary tables,
live row roots, declared result metadata, and DDL invalidation; MySQL likewise
refuses it through the prepared-statement protocol.
`CREATE SERVER`, `ALTER SERVER`, and `DROP SERVER` maintain the persisted
`mysql.servers` catalog with MySQL's patch and privilege semantics.

### Statement-level gaps

| Area | Remaining difference | Impact | Class |
|---|---|---|---|
| Identifier case policy | fsdb implements and advertises MySQL's `lower_case_table_names=2` behavior for table lookup, hint aliases, generated foreign-key prefixes, and audited diagnostics; the [mode-matched full wire run](torture/findings/2026-10-09-identifier-case-policy.md) passes. MySQL fixes this setting at initialization; fsdb cannot select modes 0 or 1, so the pinned Linux server's default mode 0 differs. | low | subset |
| Server-side files | `IMPORT TABLE` is unsupported | low | refusal |
| Table maintenance | `CHECKSUM TABLE` uses a stable fsdb row checksum rather than MySQL's engine-specific value; its [missing-object and view diagnostics, temporary-table lookup, and numeric result metadata](torture/findings/2026-10-10-checksum-table-diagnostics.md) match in the audited modes. Supported `FLUSH` forms operate on fsdb state rather than InnoDB internals | low | divergence |
| ALTER execution | Accepted changes publish one immutable root; [audited algorithm selection and COPY affected-row counts](torture/findings/2026-10-08-alter-copy-counts.md) match, including populated foreign-key additions, charset conversions, and length-prefix changes; InnoDB physical algorithms and lock durations do not exist, while [audited expression-default binlog conditions](torture/findings/2026-10-08-alter-defaults.md) match | low | divergence |
| Storage engines | Known engine names still use fsdb's shared InnoDB-shaped row store; physical DATA/INDEX DIRECTORY placement is rejected unless `NO_DIR_IN_CREATE` discards it | low | divergence |
| HASH partitions | Named HASH/LINEAR HASH definitions, comments, and reorganization use the shared row store; InnoDB engine clauses and default inference are validated, and row hints, node groups, and file-per-table declarations are retained; physical partition pruning and placement remain absent ([oracle](torture/findings/2026-10-07-hash-partition-reorganization.md)) | low | divergence/refusal |
| Administration and replication | Replication source, binlog purge/reset, plugin/component installation, instance, and tablespace statements are unsupported | low | refusal |
| EXPLAIN | JSON/TREE expose the logical plan without MySQL's cost model; ANALYZE reports aggregate rather than per-iterator observations | low | divergence |

### SELECT-level syntax gaps

| Gap | MySQL 8.4 | fsdb | Impact | Class |
|---|---|---|---|---|
| Grouped join operands | nested table references preserve join association and inner ON scope | association, merged-column ownership, scoped binding, mutations, locks, and source metadata are covered; grouped LATERAL/JSON_TABLE sources receive preceding rows, and direct and grouped dependent mutations retain target identities; nested derived sources retain enclosing query context; broader correlated-source/metadata combinations remain ([oracle](torture/findings/2026-10-07-grouped-joins.md)) | medium | partial |
| Locking-read granularity | row and next-key locks over the selected access path | [Audited integer primary-key locking reads](torture/findings/2026-11-26-explicit-primary-locking-reads.md) hold row and gap locks under REPEATABLE READ and SERIALIZABLE, including ordered limits and a single-source `OF` clause. [Waits on existing rows](torture/findings/2026-11-26-explicit-primary-locking-reads.md#inserts-during-a-wait-on-an-existing-row) and [pending inserts](torture/findings/2026-11-26-explicit-primary-locking-reads.md#waits-on-pending-inserts) keep the earlier scan locks, allow inserts beyond the blocked key, and reopen the range on wake. Audited forward and reverse timeouts retain visited locks. Other `FOR UPDATE`, `FOR SHARE`, `LOCK IN SHARE MODE`, `NOWAIT`, and `SKIP LOCKED` reads hold shared or exclusive row-stripe ownership. Joins and scan-shaped reads conservatively lock every row in each named physical source, including [grouped join operands](torture/findings/2026-10-17-grouped-locking-read.md). Timeouts after a completed batch is reselected and other read shapes remain open | low | divergence |
The expression grammar includes:

- comparison, logical, and arithmetic operators, including `<=>`, `XOR`, and
  three-valued logic;
- scalar and nested row comparisons, row `IN`, both `CASE` forms, and
  `CAST`/`CONVERT`;
- `EXISTS`, `IN`, `ANY`/`SOME`, `ALL`, `BETWEEN`, `LIKE ... ESCAPE`, and
  regular expressions;
- JSON `->`/`->>` operators, charset introducers, hex and typed temporal
  literals, intervals, `MATCH ... AGAINST`, and postfix collations;
- MySQL version-comment splicing (`/*!NNNNN ... */`) and the single-row
  `FROM DUAL` source.

## 2. Query execution

Equi-joins use collation-folded hash keys; other joins use lazy nested loops.
Physical join targets can use single-column keys, complete composite keys, or
ordered composite-key prefixes. Qualified inner-join ordering recognizes those
access paths. An indexed join whose runtime probe cannot be represented by the
index scans and checks its full `ON` condition before returning or padding rows,
including `USING` and `NATURAL` joins. Full-result plans compare the prefix's
observed candidate count with one hash build, while remaining equality
conditions stay residual
predicates. `ORDER BY ... LIMIT` uses a bounded top-N sort.

Direct single-table equality predicates likewise use complete keys or safe
left prefixes for reads and mutations. Literal probes and conservative
row-independent numeric expressions share that path across equality, scalar
or row-value membership, direct numeric ranges, and `BETWEEN`. Their observed
candidate count chooses between the index slice and a row-store scan. When
several supported access families apply, the narrowest observed candidate set
is used consistently by reads, mutations, locking reads, and `EXPLAIN`.
Fully covered `OR` branches union their equality, membership, range, or spatial
candidates. One uncovered branch keeps the whole disjunction on the scan path.
Compatible `AND` branches intersect physical candidates for exact mutation and
locking scopes. Reads build the intersection only for broad inputs with a
strong observed reduction; otherwise the narrowest single index remains
cheaper in the in-memory row store.
Compatible `ORDER BY` suffixes continue streaming the same composite slice
rather than sorting the narrowed rows again.
[Indexed text ranges](torture/findings/2026-10-17-text-range-primary-boundaries.md)
include every member of a folded collation equivalence class at their bounds,
including `BETWEEN` and supported text-result functional indexes.

Statement-stable scalar, `EXISTS`, `IN`, `ANY`, `SOME`, and `ALL` subqueries
materialize once per statement. Compatible scalar and row-value membership
tests reuse typed sets and can narrow a directly indexed outer table.
Compatible direct-column scalar lists use the same statement-scoped membership
representation.

Correlated equality probes use single keys, complete composite keys, or safe
ordered left prefixes through direct tables and pass-through derived tables or
CTEs. Materialized derived tables and stable CTEs build statement-local composite
equality keys from their usable correlated predicates. Outer values and literals
may bind different key parts. [Exact byte equality](torture/findings/2026-10-16-correlated-materialized-byte-equality.md)
now keys materialized `BINARY`, `VARBINARY`, and `BLOB` values while mixed
byte/string probes retain their scan fallback. Numeric and matching-collation
text ranges over materialized sources use statement-local ordered lookups. Numeric and
matching-collation text `IN` lists bound to direct outer columns or literals
reuse statement-local equality keys. [Multiple compatible materialized `IN`
predicates](torture/findings/2026-10-15-correlated-materialized-in-intersection.md)
intersect their candidate rows before residual evaluation.

[Dependent equality plans](torture/findings/2026-12-17-dependent-indexes.md)
report outer and literal references in key order for direct scalar subqueries.
A complete unique equality can use `eq_ref`. A leading prefix or a nullable
key that can match several NULLs uses `ref`. The [HAVING and filtered scan
checks](torture/findings/2026-12-17-having-and-filtered-scans.md) now match all five access
fields in the earlier 1,806-query sample. Estimates, residual filters and
competing access paths still differ. For example, [a leading wildcard
with a prefix index](torture/findings/2026-12-17-having-and-filtered-scans.md#a-covering-key-can-scan-every-entry)
can produce a different plan. With `LIKE '_b%'` on the audited binary
collation and a two-character key prefix, MySQL reports a covering scan
and Fsdb reports `ALL`. Both return the same rows.

On a single table, `HAVING` can name output aliases, directly selected
columns and group keys. A subquery inside `HAVING` checks source columns
before falling back to output aliases. In a grouped query it cannot read
an unexposed outer column just because the group key determines its value.
Window functions run on the rows or groups that survive `HAVING`.

[Routine-variable shadowing](torture/findings/2026-10-17-routine-variable-index-probes.md)
now keeps bare names out of physical index pins and pass-through derived
projections when a stored-routine parameter or local has that name; qualified
column references remain eligible.
[Composite left-prefix text joins](torture/findings/2026-10-17-folded-composite-join.md)
retain folded-equal leading keys and check later bound key parts, including
descending indexes.
The [correlated `COUNT(*)` shortcut](torture/findings/2026-10-17-correlated-count-coverage.md)
reads index cardinality only when distinct, complete stored key parts cover
every equality; prefix collisions and uncovered predicates retain row filtering.
[Correlated counts with MATCH](torture/findings/2026-12-16-fulltext-correlated-keys.md#correlated-counts)
bind the full-text index before filtering. A single-table search can use
compatible outer keys to restrict scoring while retaining corpus-wide relevance.
Joined correlated `COUNT(*)`, `EXISTS` and eligible [scalar aggregates](torture/findings/2026-12-15-correlated-joined-aggregates.md)
group inner rows once per subquery. Equality keys can combine exact integers,
decimals and [text with matching collations](torture/findings/2026-11-26-correlated-text-keys.md).
Nullable tuples retain `=` versus `<=>` semantics. Mixed collations, approximate
numeric keys and speculative passes that produce diagnostics keep ordinary
row evaluation. Decimal and unsigned keys retain their precision above 2^53.
Joined aggregate arguments bind before predicate conversion, even when the
outer query returns no rows. A missing column reports 1054 and an ambiguous
one reports 1052 before a local comparison can emit warning 1292. Computed
numeric comparisons in correlated subqueries now report a truncated literal
once per comparison site in the audited cases. Join filter order, mixed
`IN` lists and `BETWEEN` can still change warning counts.
The audited `COUNT(DISTINCT nullable_col)` and `HAVING` predicate with two
nullable counts retain one warning on the ordinary path. [Numeric string
bounds](torture/findings/2026-12-16-correlated-numeric-bounds.md)
can compare differently on a stored `BIGINT`, a decimal and a computed
integer. The adjacent-key checks now agree for the tested fractional
tails, equal quoted endpoints and indexed lists. [Quoted intervals](torture/findings/2026-12-16-correlated-numeric-intervals.md)
now use one comparison domain for both bounds of `BETWEEN` and
`NOT BETWEEN`. A secondary index can narrow the rows before comparison.
The audited rows match on scans, forced and ignored indexes and materialized
inputs. Warning counts can still differ when MySQL substitutes a constant
owner or chooses another plan. Standalone expressions and extreme exponents
also have gaps.
[Correlated `BETWEEN` conversion warnings](torture/findings/2026-11-08-correlated-between-warning-cardinality.md)
now match for the audited selective indexed `DOUBLE` range. The no-index
repeated-key nullable count now retains MySQL 8.4.11's six per-outer-row
warnings by taking the ordinary correlated scan. An oracle follow-up
identifies separate indexed range-setup and per-outer-row warnings; even an
empty outer result retains two indexed warnings. A selective direct DOUBLE
`BETWEEN` range now accepts finite truncated string bounds and matches MySQL's
range-setup plus candidate warning count. The audited selective correlated
range now also reports setup once and evaluates range candidates before the
owner filter, matching fourteen warnings for three outer rows and six for
one. Metadata planning retains two setup warnings when the outer query
returns no rows. Broader correlated range shapes and specialized multi-index
intersections still need diagnostic parity validation.
An expanded [correlated range boundary audit](torture/findings/2026-11-17-correlated-range-boundaries.md)
now covers the ordinary full-key owner-index versus range choice, including
empty inner tables. Estimated ref cardinality selects the audited range and
retains both initial and recheck setup diagnostics. Correlated equality probes honor forced range
versus owner indexes in the audited nonempty fixture; broad forced ranges
also retain their range access, and the forced empty-inner setup is covered.
The outer LIMIT 0 metadata
probe now suppresses candidate diagnostics, matching the oracle's zero warnings.
[Exactly representable numeric DOUBLE bounds](torture/findings/2026-11-17-numeric-double-range-bounds.md)
also form range cuts across integer, unsigned integer, and DECIMAL literal
cases. Bounds that lose precision retain the conservative fallback. Oracle
controls show that the ordinary owner-versus-range choice can change after
ANALYZE TABLE; broader optimizer statistics parity remains open.
[Correlated `ABS` equality over stable materialized sources](torture/findings/2026-10-15-correlated-materialized-abs.md)
uses the two inverse signed keys for `TINYINT` through `INT`, including complete
OR branches and exact `INT` minimum magnitude, while other operand types retain
residual evaluation.
[Indexed physical and pass-through sources](torture/findings/2026-10-15-correlated-physical-abs.md)
now probe the same signed keys through maintained equality indexes, including
complete OR branches and declared-type boundaries. [Scaled `ABS` equalities](torture/findings/2026-11-04-correlated-scaled-abs.md)
also invert a bounded nonzero integer factor across physical, pass-through,
and stable materialized sources, including complete OR branches.
[Correlated affine equality over stable materialized sources](torture/findings/2026-10-15-correlated-materialized-affine.md)
uses one inverse equality key for bounded signed integer additions and
subtractions in either operand order, including complete OR branches; other
arithmetic forms retain residual evaluation.
[Indexed physical and pass-through sources](torture/findings/2026-10-15-correlated-physical-affine.md)
now use the same inverse key, treating keys outside the signed column's
declared range as empty candidate sets. [Nonzero signed-integer multiplication](torture/findings/2026-11-04-correlated-signed-multiplication.md)
also uses exact inverse keys across physical, pass-through, and stable
materialized sources, including complete OR branches; other arithmetic forms
remain open.
[Correlated NULL-safe equality](torture/findings/2026-10-15-correlated-null-safe-equality.md)
uses the same equality keys for stable non-NULL bounds and indexed NULL
buckets for NULL bounds on direct, pass-through, and stable materialized
sources, including complete OR branches. The original `<=>` predicate still
decides row membership.
Matching-collation [correlated binary `LIKE` prefixes over direct and
pass-through physical sources](torture/findings/2026-10-15-correlated-physical-like-prefix.md)
now use maintained ordered indexes, including complete OR branches and stable
NULL patterns. A leading-residual probe distinguishes candidate narrowing
from short-circuit filtering.
[Stable byte-valued correlated `LIKE` patterns](torture/findings/2026-10-15-correlated-physical-like-prefix.md#byte-valued-correlated-patterns)
also use maintained ordered ranges on physical sources and statement-local
byte-ordered ranges on materialized sources, including complete OR branches.
[Stable text patterns against byte-valued keys](torture/findings/2026-10-15-correlated-physical-like-prefix.md#text-patterns-against-byte-keys)
use the pattern expression's charset before the same correlated range lookup.
Binary-collated [correlated `LIKE` prefixes over stable materialized derived
sources and CTEs](torture/findings/2026-10-15-correlated-materialized-like-prefix.md)
now use statement-local ordered ranges for matching
`utf8mb4_bin` or `utf8mb4_0900_bin` comparisons. A NULL outer pattern in a
conjunct yields an empty candidate set, including during metadata probing;
complete OR branches union their bounded candidates and retain other matches.
The original residual
probe evaluated 2,024 rows for two selective prefixes and a NULL pattern;
the focused regression now bounds residual work while checking the same rows.
[Binary-collated `LIKE` prefixes over stable materialized text expressions](torture/findings/2026-10-18-correlated-materialized-text-expression-like.md)
also use statement-local expression ranges for audited function expressions,
including complete OR branches. NULL outer patterns yield empty candidates;
the original predicate still checks rows in each candidate range.
[Direct materialized `IS NULL` and `IS NOT NULL` predicates](torture/findings/2026-10-15-correlated-materialized-null.md)
reuse statement-local NULL or non-NULL buckets, including complete OR unions.
[Physical and pass-through correlated `IS NULL` and `IS NOT NULL` predicates](torture/findings/2026-10-15-correlated-physical-null.md)
use visible secondary-index NULL or non-NULL slices and intersect them with
other safe row-ID candidates.
Competing equality and range probes choose the narrower observed candidate
set, including direct physical and pass-through projected sources
([oracle and residual probe](torture/findings/2026-10-14-correlated-physical-range-choice.md)).
Direct and pass-through projected physical sources also intersect compatible
equality and range candidates by stored row identity before projection and
residual evaluation. Both source shapes can likewise intersect multiple
correlated range candidates, [mixed ordinary/functional equality candidates](torture/findings/2026-10-14-correlated-physical-range-choice.md),
and [multiple functional equality or range candidates](torture/findings/2026-10-14-correlated-functional-or-union.md).
They also intersect [correlated physical `IN` and range candidates](torture/findings/2026-10-15-correlated-physical-in-range-intersection.md)
by stored row identity before residual evaluation, including broad numeric
ranges that are useful only in combination with a membership probe.
The intersection requires physical reads to preserve stored row identity;
other projected access families still choose one slice. Complete [functional and mixed plain/functional equality and text-range OR branches](torture/findings/2026-10-14-correlated-functional-or-union.md)
over direct and pass-through physical sources intersect compatible candidates
within each branch, then union stored row identities before projection and
residual evaluation. Complete [correlated physical `IN` OR branches](torture/findings/2026-10-15-correlated-physical-in-or-union.md)
use the same row-identity union, including direct, pass-through derived, and
stable CTE sources; compatible broad numeric ranges can intersect an `IN`
probe within each branch, while an uncovered branch retains the scan path.
Correlated [numeric `NOT BETWEEN` predicates](torture/findings/2026-10-15-correlated-not-between.md)
also union the two strict indexed ranges on physical, pass-through, and stable
materialized sources while retaining the original row filter and MySQL's
NULL-bound results.
[Matching-collation text `NOT BETWEEN` predicates](torture/findings/2026-10-15-correlated-text-not-between.md)
now use the same candidate union when one bound is a stable outer value and
the other is a literal, including NULL-bound cases and statement-local
materialized lookups. The same mixed-bound form over a compatible `LOWER`
functional index now uses strict range candidates on physical and pass-through
sources.
[Correlated `NOT IN` over clean numeric bounds](torture/findings/2026-10-17-correlated-physical-double-string.md)
uses the narrowest member's strict-range union for direct and pass-through
physical sources, retaining the full predicate for multi-member and NULL-list
semantics. A complete OR can also union that exclusion with another safe
branch lookup. Bounds that cannot be compared safely keep the scan path.
[Matching-collation correlated text `NOT IN` bounds](torture/findings/2026-10-18-correlated-text-not-in.md)
now also use the narrowest strict-range union on indexed direct and
pass-through physical sources and stable materialized sources, including
NULL lists and complete OR branches;
the original predicate remains the membership filter. [Audited `LOWER` functional
text keys](torture/findings/2026-10-18-correlated-text-not-in.md#functional-text-key-follow-up)
now use the same strict-range union on physical, pass-through, and stable
materialized expression sources. A mismatched collation declines the physical
key, while derived sources can build a statement-local range in the comparison
collation. Other functional expression shapes remain unaudited.
[Correlated integer inequality predicates](torture/findings/2026-10-15-correlated-integer-inequality.md)
likewise union strict ranges for a stable integer bound, including complete OR
branches. [Exact DECIMAL inequalities](torture/findings/2026-10-15-correlated-decimal-inequality.md)
now use the same union for a stable decimal bound, including exact
integer/decimal pairs in either key direction. [Fractional DECIMAL bounds
against integer keys](torture/findings/2026-10-15-correlated-decimal-inequality.md#fractional-bounds-against-integer-keys)
now use exact ordered range probes when selective, including complete OR
branches.
Finite `DOUBLE` bounds against indexed `TINYINT`, `SMALLINT`, `MEDIUMINT`,
and `INT` keys also use their original fractional value as an ordered range
boundary; [the MySQL oracle and residual probe](torture/findings/2026-10-15-correlated-decimal-inequality.md#finite-double-bounds-against-integer-keys)
cover direct, pass-through, and materialized sources. [BIGINT/DOUBLE bounds](torture/findings/2026-10-15-correlated-decimal-inequality.md#bigint-and-double-bound-provenance)
also use exact index ordering and residual filtering so a DOUBLE outer column
and the same DOUBLE literal retain their different results above `2^53`.
[DECIMAL/DOUBLE bounds](torture/findings/2026-10-15-correlated-decimal-inequality.md#double-bounds-against-decimal-keys)
use a conservative ordered candidate range on direct, pass-through, and
materialized correlated sources. The audited two-table inner join with a
selective DECIMAL index and a smaller DOUBLE-bound table uses MySQL's exact
index cut in either written join order, including the plan-dependent
`DECIMAL(20,2)` comparisons near `2^53`; other join plans and shapes remain open.
[Scientific-notation filters on DECIMAL keys](torture/findings/2026-12-15-decimal-key-comparisons.md)
fold a direct DOUBLE literal to its round-trip digits. An indexed correlated
equality can pick a single key where an unindexed comparison with the same
outer DOUBLE matches several rows. A stable scalar read of a literal or
column from one unfiltered table can supply that key when it returns at
most one row. The audited primary-key ranges also use stored precision for
broad slices. Secondary-index cost estimates and more complex scalar
subqueries can still change the chosen plan.
Signed `BIGINT` multiplication retains the correlated scan path so overflow
on nonmatching rows remains observable; [the native overflow probe](torture/findings/2026-11-04-correlated-signed-multiplication.md#bigint-overflow-boundary)
now matches error 1690 in literal, scan, and correlated evaluation. Bounded
exact decimal factors over signed TINYINT through INT keys now use
inverse lookups for multiplication and scaled ABS, including decimal outer
bounds ([oracle and residual probe](torture/findings/2026-11-04-correlated-signed-multiplication.md#exact-decimal-factors)).
Literal zero factors skip inner rows for nonzero or NULL exact bounds and
retain the scan when the bound is zero. Approximate numeric combinations,
text, and functional-expression bounds
retain their prior paths.
Correlated forms preserve MySQL NULL and multi-column error semantics.
[Side-effecting correlated function calls](torture/findings/2026-10-17-correlated-function-stability.md)
remain row-by-row: stored SQL functions and unannotated custom scalars do not
become index probe keys, while known-pure built-ins and deterministic
extensions retain their compatible indexed paths.

[Grouped outer-join functional dependencies](torture/findings/2026-10-17-outer-join-group-dependencies.md)
now follow LEFT/RIGHT join direction, including `USING` and `NATURAL`
equalities. A nullable unique key on the null-complemented side contributes a
dependency when an `ON` equality rules out NULL in matched rows; extra
preserved-side `ON` inputs must be fixed by the group before dependencies
cross the join. Physical unique keys inside parenthesized joined operands also
participate in this inference.

Execution also covers `WITH ROLLUP`, numeric and temporal window frames,
multi-column `COUNT(DISTINCT ...)`, the `GROUP_CONCAT` byte ceiling,
statement-atomic multi-table DML, and exact ODKU affected-row counts. Row
comparisons retain null-safe behavior and MySQL's 1241 error for invalid
multi-column subqueries, including empty row-IN results; empty-group bit
aggregates retain their identities.

Row-local recursive CTE members prepare their invariant predicate, projection,
and type coercions once; members needing joins, grouping, windows, full-text,
or locking retain the general SELECT pipeline.

| Gap | MySQL 8.4 | fsdb | Impact | Class |
|---|---|---|---|---|
| Secondary-index access paths | ref/eq_ref/range/index-merge scans feed joins, DML, ORDER BY, GROUP BY | common complete-key and safe left-prefix equality, literal membership, direct and negated-comparison ranges, join, ordering, grouping, supported unary functional compositions, compatible functional-result ranges, [audited binary-collated `CHAR`, `VARCHAR`, and `TEXT` family and byte-valued `BINARY`, `VARBINARY`, and `BLOB` family `LIKE` prefixes, including Unicode, escapes, exact, safe constant expression patterns, and matching explicit binary collations](torture/findings/2026-10-12-like-prefix-range.md), fully covered OR unions, and cost-effective AND intersections use maintained indexes; arbitrary expression ordering and broader grouping still scan or sort. [MySQL 8.4.11 also omits collation-expansion matches through a truncated text prefix key](torture/findings/2026-10-17-prefix-collation-expansion-oracle.md), while a forced scan finds them; this is a reference-server indexed-versus-scan behavior, not an fsdb parity gap | high (scale) | divergence |
| Optimizer | pushdown, constant folding, join reordering, cost model, statistics | physical inner joins with qualified or unambiguous bare references and source-local predicates use shape- and cardinality-driven choices; competing access families, complete OR unions, and selective AND intersections use observed cardinalities; literal numeric arithmetic, original indexed built-ins, literal `COALESCE`, `IFNULL`, `IF`, `NULLIF`, `GREATEST`, `LEAST`, and `CASE` bounds, and [audited `MOD`, `TRUNCATE`, `POW`, `POWER`, `BIT_COUNT`, `CRC32`, and nested `PI()` bounds](torture/findings/2026-10-10-numeric-constant-bounds.md) with literal comparisons and Boolean tests use maintained indexes; [pure constant numeric functional bounds](torture/findings/2026-10-10-numeric-functional-bounds.md) serve equality and `IN` through exact, rounded, and double-result keys; local STRAIGHT_JOIN constraints permit independent selective joins to move earlier; audited two-table left joins with indexed null-rejecting WHERE filters, including safe OR and integer-inequality unions, literal IN, BETWEEN, and negated range bounds, become inner joins driven by the selective side; broader expression folding, outer/lateral join reordering, ambiguous bare references, and plans needing persisted statistics retain conservative execution | medium | divergence |
| Optimizer hints | query-block, table, and index target resolution with ordered diagnostics and plan controls | shared ordered syntax parsing, audited timeout/geometry effects and nested SET_VAR precedence, SELECT and audited mutation table/query-block/index resolution, family conflicts, audited CTE instantiation, lexical scope and repeated syntax warnings, diagnostic ordering, preparation warning lifetimes, and audited bound-query join-hint elimination and [merged/materialized source warning ownership](torture/findings/2026-10-08-join-hint-merging.md) work; table `USE`/`FORCE`/`IGNORE INDEX` now controls simple JOIN-scope equality, membership, range, and index-merge access, including alternate eligible keys, single-source ORDER/GROUP index selection, and direct joined-table equality probes (and the [measured `IGNORE INDEX` case](benchmarks/results/2026-10-10-functional-bound-pipeline.md)); unknown named keys return 1176 for SELECT/EXPLAIN on physical tables, views, and metadata tables, single-table UPDATE, and joined UPDATE/DELETE; `USE INDEX` range cost decisions, multi-source ORDER/GROUP plans, broader join access, other mutation forms, optimizer_switch configuration, broader hint combinations, stored-program contexts, and other physical plan controls remain incomplete ([SELECT cases](torture/findings/2026-10-08-hint-families.md), [mutation cases](torture/findings/2026-10-08-mutation-hints.md)) | medium | divergence |
| Mixed-type join filters | numeric `IN` conditions can move between collation-equivalent text keys as join order changes | [Two-source text equalities](torture/findings/2026-12-15-numeric-join-order.md) account for filtering, index density and sorting. The three-by-three case matches on the creating and second connections. [Forced join order and MATCH](torture/findings/2026-10-07-fulltext-join-bounds.md#mixed-type-in-across-equality-joins) also affect placement. Load-dependent InnoDB estimates can still change membership. Broader join graphs, other predicate shapes and physical-plan reporting remain open. | medium (result membership) | divergence |
| EXPLAIN fidelity | type ∈ system/const/eq_ref/ref/range/index/index_merge/ALL; FORMAT=JSON/TREE; ANALYZE; optimizer_trace | access types cover compatible direct bounds/orderings, index unions and intersections, and source-local join probes; JSON/TREE plans and aggregate ANALYZE observations work, while per-iterator timing/costs and optimizer trace rows remain absent | low | divergence |
| Subquery strategies | semi-join/materialization/early-exit transformations | stable subqueries materialize once; common correlated equality/range shapes and compatible functional probes over physical or pass-through projected sources use maintained indexes; [complete correlated equality and numeric-range OR branches](torture/findings/2026-10-14-correlated-or-union.md) on physical, pass-through projected, and stable materialized sources use deduplicated candidate unions; [functional and mixed plain/functional OR branches](torture/findings/2026-10-14-correlated-functional-or-union.md) also union equality and text-range candidates on physical and pass-through sources; [direct, physical, and pass-through NULL-test candidates](torture/findings/2026-10-15-correlated-physical-null.md) use visible, allowed single-column or composite ordered keys, including later NULL or non-NULL parts after exact equality bounds; stable materialized sources use statement-local composite equality, numeric range, matching-collation text range, [direct IS NULL/non-NULL buckets](torture/findings/2026-10-15-correlated-materialized-null.md), and [numeric](torture/findings/2026-10-14-correlated-materialized-in.md) and [matching-collation text](torture/findings/2026-10-14-correlated-materialized-text-in.md) outer-bound IN lookups, including complete OR unions; variable-bearing, nondeterministic, lateral, JSON_TABLE, and more complex correlated forms re-execute | medium (scale) | divergence |

Stable materialized text expressions also use a [comparison-collation-aware
correlated IN lookup](torture/findings/2026-10-18-correlated-materialized-text-expression-in.md)
for audited string and NULL lists, including complete OR branches. The
original predicate still decides row membership after candidate narrowing.
[Stable materialized temporal ranges](torture/findings/2026-10-20-correlated-materialized-date-range.md)
now use a statement-local ordered lookup for audited correlated DATE,
DATETIME(6), TIMESTAMP(6), and TIME(6) bounds, including valid ISO date/time
or parseable TIME literals, BETWEEN, and complete OR branches. Zero/invalid
date values, other bound spellings, and broader temporal expressions retain
the scan fallback or remain open.

[A compound `ON` equality](torture/findings/2026-10-07-fulltext-join-bounds.md#costed-source-choice-with-compound-on)
now also participates in the audited costed mixed-type join source choice;
the remaining `ON` conjunct still filters the joined rows.

Numeric `CAST` constants now participate in indexed equality and range
bounds, including an exact positive unsigned probe against a signed integer
key. [Warning-producing numeric CAST bounds](torture/findings/2026-10-10-numeric-constant-bounds.md#numeric-cast-bounds)
match the audited indexed SELECT result and warning count. Unindexed and
EXPLAIN warning lifetimes remain open.

Stable materialized correlated sources now [intersect usable equality and range
candidate lists](torture/findings/2026-10-14-correlated-materialized-intersection.md)
before residual evaluation, including [compatible bounds within each complete
OR branch](torture/findings/2026-10-14-correlated-materialized-or-intersection.md)
before branch union. They also intersect [multiple outer-bound `IN` candidate
groups](torture/findings/2026-10-15-correlated-materialized-in-intersection.md).
Stable arithmetic expressions over outer columns can also bind materialized
`IN` probes for derived tables and CTEs
([oracle and residual probe](torture/findings/2026-10-15-correlated-materialized-expression-in.md)).
Stable materialized sources also use [composite equality keys for correlated
row-valued `IN` tuples](torture/findings/2026-10-15-correlated-materialized-row-in.md),
including NULL-bearing outer bounds that cannot produce a WHERE-true match.
Indexed physical tables and pass-through sources also use compatible
outer-bound `IN` probes, intersecting multiple groups by stored row identity
before projection ([oracle and residual probe](torture/findings/2026-10-15-correlated-physical-in.md)).
More complex correlated expressions without a
compatible statement-local lookup still re-execute or scan. The [materialized
functional-equality profile](torture/findings/2026-10-15-correlated-materialized-functional-equality.md)
now shows six residual calls for both an exposed-column equality and its
supported signed-integer `ABS` form. [A statement-local integer-expression key](torture/findings/2026-10-15-correlated-materialized-functional-equality.md#statement-local-integer-expression-lookup)
reduces `ABS(d.k)+0=o.x` from 4,004 to six calls on the same profile.
[Integer `BIT_COUNT` over stable materialized rows](torture/findings/2026-10-15-correlated-materialized-functional-equality.md#integer-bit_count-results)
uses that key too, reducing the audited five-bound residual from 6,018 calls
to fewer than 100 without changing row counts.
[Integer `COALESCE` and `IFNULL` expressions](torture/findings/2026-10-15-correlated-materialized-functional-equality.md#integer-coalesce-and-ifnull-results)
also use it for stable materialized rows, including a NULL fallback and complete
OR branches.
Positive [`IN` over stable integer expressions](torture/findings/2026-10-15-correlated-materialized-functional-equality.md#statement-local-integer-expression-lookup)
now unions exact integer and audited DECIMAL-bound candidates from that same
key, including fractional DECIMAL misses, NULL, duplicates, and complete OR
branches. Finite DOUBLE bounds use a second key in the approximate comparison
domain, including large integers that round to the same DOUBLE; string bounds
retain the scan.
The [matched in-memory timing](benchmarks/results/2026-10-15-materialized-integer-expression-lookup.md)
confirms a repeated-query speedup for this shape. [Text expression keys](torture/findings/2026-10-15-correlated-materialized-functional-equality.md#statement-local-text-expression-lookup)
use the effective comparison collation and reduce the audited `LOWER(d.k)=o.x`
profile from 4,004 to six residual calls. [Ordered text-expression ranges](torture/findings/2026-10-15-correlated-materialized-functional-equality.md#statement-local-text-expression-ranges)
also reduce the audited selective `LOWER(d.k)>=o.x` probe from 4,004 to 15
residual calls, using the comparison collation. [Exact decimal expression keys](torture/findings/2026-10-15-correlated-materialized-functional-equality.md#statement-local-decimal-expression-lookup)
reduce `d.k+0.00=o.x` from 5,005 to seven calls. Positive `IN` lists over
exact DECIMAL and integer outer bounds now union candidates from that key.
Finite DOUBLE equality and mixed exact/DOUBLE `IN` members use the ordered
DECIMAL-expression lookup with per-member cuts. [Ordered DECIMAL-expression ranges](torture/findings/2026-10-15-correlated-materialized-functional-equality.md#statement-local-decimal-expression-ranges)
also narrow correlated inequalities and `BETWEEN` with exact DECIMAL or
integer bounds, finite DOUBLE bounds, and audited row-derived VARCHAR bounds,
while preserving source order and residual comparison. Fully numeric finite
VARCHAR bounds use approximate cuts; malformed strings retain the scan.
Literal strings keep MySQL's separate exact DECIMAL comparison behavior.
[Finite DOUBLE-domain keys](torture/findings/2026-10-15-correlated-materialized-functional-equality.md#statement-local-finite-double-expression-lookup)
[Exact integer `COALESCE` and `IFNULL` expressions](torture/findings/2026-10-16-correlated-integer-fallback-lookup.md)
also reuse that key over stable materialized rows, including NULL fallback
and multi-argument `COALESCE`; the audited profile uses six residual calls.
The [matched in-memory timing](benchmarks/results/2026-10-15-materialized-integer-expression-lookup.md)
confirms a repeated-query speedup for this shape. [Text expression keys](torture/findings/2026-10-15-correlated-materialized-functional-equality.md#statement-local-text-expression-lookup)
use the effective comparison collation and reduce the audited `LOWER(d.k)=o.x`
profile from 4,004 to six residual calls.
Stable materialized [text-expression ranges](torture/findings/2026-10-17-correlated-materialized-text-range.md)
now use ordered statement-local cuts under the effective comparison
collation for inequalities and BETWEEN, including complete OR branches;
the selective 1,004-row fixture reduces a residual from 6,030 calls to
fewer than 80. [Exact decimal expression keys](torture/findings/2026-10-15-correlated-materialized-functional-equality.md#statement-local-decimal-expression-lookup)
reduce `d.k+0.00=o.x` from 5,005 to seven calls. [Finite DOUBLE-domain keys](torture/findings/2026-10-15-correlated-materialized-functional-equality.md#statement-local-finite-double-expression-lookup)
now reduce `d.k+0e0=o.x` from 5,005 to seven calls too. DECIMAL and integer
bounds and fully numeric finite strings use the same approximate comparison
key; [positive `IN` lists](torture/findings/2026-10-15-correlated-materialized-functional-equality.md#correlated-double-expression-in-candidates)
of compatible stable outer bounds now union those keys. Malformed strings
and non-finite floating lookups remain open. The
audited BIGINT/DOUBLE expression-provenance comparison at 2⁵³ now matches MySQL.
[Finite DOUBLE-expression ranges](torture/findings/2026-10-15-correlated-materialized-functional-equality.md#statement-local-finite-double-expression-ranges)
now use ordered statement-local cuts for numeric correlated inequalities and
BETWEEN, including complete OR branches; the narrow 1,000-row profile uses
11 residual calls across four outer rows. The audited decimal-to-DOUBLE
halfway bound at 2⁵³+1 also follows MySQL's single rounding. Fully numeric
finite string bounds use the same cuts; malformed strings and non-finite
range bounds still scan. The audited [materialized DOUBLE `NOT BETWEEN`
complement](torture/findings/2026-10-15-correlated-materialized-functional-equality.md#statement-local-finite-double-expression-ranges)
uses the existing two-range union and preserves decisive comparisons with a
NULL opposite bound.
[Indexed physical and pass-through DOUBLE columns](torture/findings/2026-10-17-correlated-physical-double-string.md)
also use fully numeric finite correlated string bounds for equality,
narrow ranges, and [positive `IN` lists](torture/findings/2026-10-17-correlated-physical-double-string.md#correlated-positive-in-bounds),
leaving the original predicate to decide row membership.
The [indexed malformed and overflowing string comparison follow-up](torture/findings/2026-10-17-correlated-physical-double-string.md#numeric-conversion-warnings-and-indexed-malformed-bounds)
also matches audited plan-dependent warning counts and maximum-DOUBLE row
membership for equality and positive `IN`; ambiguous overflow text and non-finite ranges retain
the conservative scan path.

## 3. Built-in functions

`Functions.builtins` covers these broad families:

- string search, transformation, weighting, regular expressions, phonetics,
  quoting, base64 conversion, and MySQL aliases;
- exact and approximate rounding, base conversion, CRC32, bit counting,
  logarithms, exponentials, and trigonometry;
- date and time arithmetic, formatting, parsing, extraction, week modes,
  day-number conversion, and Unix timestamps;
- JSON extraction, mutation, search, schema validation, aggregation, and
  `JSON_TABLE`;
- AES encryption and decryption across MySQL block modes, HKDF, PBKDF2-HMAC,
  hashing, and UUIDs;
- IPv4 and IPv6 conversion and predicates;
- NULL-selection, comparison, and session identity functions;
- OGC geometry construction, serialization, inspection, coordinate swapping,
  line interpolation, and member access,
  including typed text/binary constructors, line endpoints and indexing,
  polygon rings, multi-geometry members, closure checks, and planar
  `ST_Crosses`/`ST_Overlaps` with MySQL's dimension-dependent NULL results.

[`CHAR()`](torture/findings/2026-10-12-char-byte-assembly.md) now assembles
integer arguments as binary bytes instead of Unicode characters, including
audited 32-bit wrap, half rounding, NULL skipping, and downstream high-byte
TIME warnings. Audited text arguments use an integer prefix, preserve
argument-order warnings, and clamp signed/unsigned overflow. `CHAR(... USING
charset)` now interprets those bytes in the selected charset, retaining its
coercibility and audited invalid-byte diagnostics. Binary-string integer
warnings now escape high bytes and NUL, while decoded text warnings stop at
NUL. Audited 64-bit BIT, large floating and DECIMAL, and temporal arguments
now preserve their MySQL byte values. Stored DOUBLE overflow emits the audited
integer warning while a direct large literal stays quiet; audited computed
DOUBLE overflows now raise MySQL error 1690, while audited IF, CASE, and
NULLIF pass-through values stay quiet and the stored signed boundary retains
its warning. JSON argument values and diagnostics now match the audited
scalar, array, object, and overflow
expressions. Stored JSON values and warning row numbers match the audited
full, filtered, descending, bounded, and grouped projections; audited
JSON_EXTRACT, JSON_SET, JSON_MERGE_PATCH, JSON_KEYS, audited JSON mutation and
search functions, and JSON_SCHEMA_VALIDATION_REPORT origins also match. Every
registered JSON-returning builtin has at least one audited `CHAR()` source
case. Simple derived sources, JSON/NULL CTE UNIONs, and audited direct,
renamed, nested expression, single-source plain or mixed `SELECT *`, and UNION
views preserve JSON values and warning names; broader view shapes,
user-defined JSON origins, and other expression-origin overflow cases remain
open. Audited joined view references retain the JSON warning source. MySQL's
join warning row counter can reset to 1 for each probe, and projection order
changes which subsequent expressions see that reset. Fsdb still counts final
output rows; joined diagnostic row provenance remains open.
Audited mergeable pass-through and renamed derived sources over a view or
physical table retain the defining column or JSON function warning source;
limited derived sources and limited or `TEMPTABLE` views use the exposed alias.

| Missing family | Functions | Impact |
|---|---|---|
| Remaining spatial behavior | Geographic point sets use member positions for crossing. Audited predicates cover [line/line](torture/findings/2026-10-11-geographic-line-topology-oracle.md), [line/polygon](torture/findings/2026-10-11-geographic-line-polygon-topology.md) and [polygon/polygon](torture/findings/2026-10-11-geographic-polygon-topology.md) pairs. [Nearby meridians](torture/findings/2026-12-17-geographic-line-contacts.md) can be disjoint at zero distance. The two-vertex sample now agrees with MySQL. Coverage remains partial for near-tangent crossings, geodesic paths, non-point topology and other reference systems. | low |

The [November 26 geographic relation recheck](torture/findings/2026-11-06-geographic-residual-vertex-audit.md#november-26-line-relation-recheck)
matches all 448 original near-edge line/polygon cases and all 5,000
seeded cases in each direction. The earlier eleven relation mismatches
no longer reproduce in that fixture. Overlay coordinates and member
ordering require their own checks.
[Geographic point-set overlays](torture/findings/2026-11-25-geographic-point-overlays.md)
cover all four set operations for points and multipoints, including
combinations with geographic lines and polygons.
[Geographic point-set predicates](torture/findings/2026-11-25-geographic-point-overlays.md#point-set-predicates)
follow the audited radian tolerance and empty-input semantics. Multipoint
equality and overlap also account for the oracle's ordered lookup when
near-equal coordinates form a chain.
[Point-only collection predicates and directed line endpoints](torture/findings/2026-12-16-geographic-point-predicates.md)
match the 7,650-case Linux ARM64 sample. Native macOS MySQL differs on
nine near-equal multipoint equality cases.

The [December 16 geographic comparison](torture/findings/2026-12-16-geographic-linux-distances.md)
checks each platform against its own MySQL 8.4.11 build. The 189 near-hole
points now agree on both relations and distances on Linux ARM64, Linux x64
and macOS ARM64. The [earlier distance counts](torture/findings/2026-11-06-geographic-residual-vertex-audit.md#reduced-length-operation-order)
describe intermediate revisions. The [polar ring controls](torture/findings/2026-11-04-geographic-cross-track-trial.md#polar-ring-role-control)
and [geographic strategy comparison](torture/findings/2026-10-14-geographic-edge-topology-audit.md#geographic-strategy-follow-up)
show why a rounded distance of zero cannot decide intersection.

The [meridian turn comparison](torture/findings/2026-12-16-geographic-meridian-turns.md)
matches the 2,808 directed line/polygon cases and 1,080 point cases in
the [ring sample](torture/findings/2026-12-16-geographic-ring-position.md)
on Linux and macOS ARM64. The [extended line comparison](torture/findings/2026-12-17-geographic-line-extensions.md)
also matches lines that pass one or both ends of a nearby polygon edge.
The [line contact comparison](torture/findings/2026-12-17-geographic-line-contacts.md#comparison-with-mysql-8411)
now matches all 66 earlier `ST_Touches` differences and all nine outputs
for 62,684 two-vertex line pairs on each ARM64 platform. All 13,784
earlier distance cases and 10,287 additional point-to-line cases agree
within a centimetre. Near-coincident multipart paths need separate checks.

[`ST_DISTANCE_SPHERE` with a large finite radius](torture/findings/2026-10-17-spherical-radius-overflow.md)
now retains finite and zero point-set distances and reports MySQL error 3049
when the final distance overflows; the native oracle covers the numeric edge.
A deterministic 319-case WGS 84 sweep and twelve SRID 0/4030/4258/4269
polar and near-antipodal cases also match the audited precision tolerance.

[`ST_FrechetDistance`](torture/findings/2026-11-26-frechet-distance.md)
compares ordered vertices of two lines in Cartesian, projected, and geographic
reference systems. The audited MySQL cases cover binary geometry arguments,
unit conversion, NULL and error precedence, and prepared metadata. Geographic
point distances now return zero for coincident coordinates and use the
meridian arc when applicable. Small geographic rounding differences remain.

[`ST_HausdorffDistance`](torture/findings/2026-11-26-hausdorff-distance.md)
matches MySQL's directed vertex comparisons and component-by-component
multiline comparisons for the supported point and line types. The audited
cases cover units, spatial diagnostics, and prepared metadata. Small
geographic rounding differences remain.

[`ST_Simplify`](torture/findings/2026-11-27-spatial-simplify.md) uses
Douglas–Peucker simplification for SRID 0 and projected geometries.
It preserves the audited ring and component order, drops collapsed
components, and reports MySQL's geographic-SRS and argument errors.

[`ST_Area`](torture/findings/2026-11-28-spatial-area.md) measures polygon
and multipolygon area in Cartesian, projected, and supported geographic
systems, including holes and polar rings. The audited result types and
diagnostics match MySQL. Geographic rounding differences remain on
some small polygons.

[`ST_Centroid`](torture/findings/2026-11-28-spatial-centroid.md) returns a
nullable point in the input's Cartesian or projected SRS. Collections
use only their highest-dimensional members. The audited cases include
polygon holes, degenerate linework, binary inputs, and prepared metadata.

[Spatial geohash functions](torture/findings/2026-11-28-spatial-geohash.md)
encode longitude and latitude or points and decode hashes into coordinates
or a point with an explicit SRID. Prepared statements distinguish the two
encoding signatures and validate argument types before reading rows.

[`ST_Collect`](torture/findings/2026-11-27-spatial-collect.md) supports
grouped and window aggregation, including `DISTINCT` spatial equality.
Unions of geometry and bare NULL retain geometry values for downstream
spatial functions.

[`ST_MakeEnvelope`](torture/findings/2026-11-27-spatial-make-envelope.md)
constructs points, segments, and rectangles from Cartesian point pairs,
including projected inputs. Text and prepared execution, geometry
diagnostics, and table creation from the result are covered. Constant
envelopes built from point constructors or geometry literals can probe
the spatial index. Structurally materialized derived tables, CTEs, and
`ALGORITHM=TEMPTABLE` views enforce the declared polygon subtype.
`NO_MERGE` also enforces the subtype for derived tables and individual
CTE references. [Numeric predicates](torture/findings/2026-11-27-spatial-make-envelope.md#conditions-on-a-materialized-cte)
on direct columns and bounded signed integer arithmetic can filter a singly
referenced hinted CTE before subtype validation. Single-table [grouped and
aggregate CTEs](torture/findings/2026-11-27-spatial-make-envelope.md#filters-on-grouped-ctes)
can also push eligible filters without a materialization hint.
[Set-operation CTEs](torture/findings/2026-11-27-spatial-make-envelope.md#filters-on-set-operation-ctes)
push compatible exact numeric filters through their branches and retain the
declared decimal scale when a branch is filtered out.
Broader predicate pushdown, delayed shared materialization, and materialization
through `optimizer_switch` remain open.

[`ST_Validate`](torture/findings/2026-11-27-spatial-validate.md) preserves
valid geometry and shares topology checks with `ST_IsValid`. The
planar checks distinguish single-point ring contacts from disconnected
interiors. Geographic SQL results and `HEX(geometry)` emit longitude
first. Successful validation preserves raw big-endian and mixed-endian
WKB. Geometry storage rejects those encodings. Equality against binary
operands and binary casts use the same bytes as SQL result output.
Scalar ordering, `BETWEEN`, `LIKE`, and extrema reject typed geometry
operands during binding. Geometry equality advertises the audited prepared
metadata and accepts BLOB bindings. Numeric coercion warnings and
empty-pattern `REGEXP` diagnostics still differ.

[`ST_IsSimple`](torture/findings/2026-11-27-spatial-simplicity.md) checks
repeated coordinates, line intersections, and collection member
interiors in audited Cartesian and geographic reference systems.
Polygon simplicity follows MySQL's ring coordinate rules separately
from validity.

[`ST_X`, `ST_Y`, `ST_Latitude`, and `ST_Longitude`](torture/findings/2026-11-27-point-coordinates.md)
read and replace point coordinates using the audited SRS axis orders.
Setters preserve the SRID and return geometry, and geographic arguments
follow MySQL's input and replacement range checks.
[`POINT(x,y)`](torture/findings/2026-11-27-point-constructor.md) constructs
SRID-0 points from SQL coordinates and supplies spatial index bounds for
audited numeric literals. Type inference in `CREATE TABLE AS SELECT`
and quoted function name resolution still differ.

`CONVERT_TZ` and the session `time_zone` resolve numeric offsets, `SYSTEM`,
and named zones populated in `mysql.time_zone*`. Leap-second-aware named zones
(`Use_leap_seconds = Y`) remain unsupported.
[Interval arithmetic on TIME](torture/findings/2026-10-11-interval-arithmetic-metadata.md)
retains signed, greater-than-24-hour TIME results for subday units and uses
DATETIME for day-or-larger units, with MySQL's overflow warning.
HEX preserves audited decimal rounding and [expression-sensitive DOUBLE
conversion](torture/findings/2026-10-09-hex-expression.md), including selected
conditional branches, stored-column warnings, and the declared text or binary
result of audited mixed-type scalar subqueries. Mixed UNION, INTERSECT, and
EXCEPT scalar results and UTF-16 computed-result bytes are covered. Broader
integer-conversion contexts and scalar-subquery shapes remain unaudited.
`WEIGHT_STRING()` returns host-ICU sort-key bytes for textual collations, not
MySQL's UCA weight-table bytes.
SUM and AVG convert text before accumulation, including single-row windows;
their DISTINCT forms compare converted numbers while COUNT retains text
collation equality. Text and binary-string conversions emit numeric-prefix
warnings; DISTINCT suppresses those conversion warnings. Window aggregates
materialize each argument once per input, including volatile expressions.
Growing ROWS and RANGE frames accumulate SUM/AVG incrementally; bounded sliding
frames retain repeated conversion warnings. Offset RANGE frames preserve NULL
peers at unbounded edges.

MySQL Enterprise Encryption is not a Community Server compatibility gap. Its
asymmetric key-management functions belong to the separately installed
`component_enterprise_encryption` component. A disposable MySQL Community
8.4.11 oracle returned `1305` for `asymmetric_decrypt`, `asymmetric_derive`,
`asymmetric_encrypt`, `asymmetric_sign`, `asymmetric_verify`,
`create_asymmetric_priv_key`, `create_asymmetric_pub_key`,
`create_dh_parameters`, and `create_digest`; fsdb returns the same
unknown-function error without that component.

## 4. Data types and values

Numeric values cover signed and unsigned integers, fixed-point decimals,
floating-point exponent rendering, numeric display widths, `ZEROFILL`, and
`BIT(1)` through `BIT(64)`. Wire metadata preserves the declared shapes.

Text and binary values cover the CHAR, VARCHAR, TEXT, BINARY, VARBINARY, BLOB,
ENUM, and SET families with per-column charset and collation metadata.

Temporal values cover DATE, YEAR, and microsecond-precision DATETIME,
TIMESTAMP, and signed TIME durations. Fractional values round half-up unless
`TIME_TRUNCATE_FRACTIONAL` applies. SQL modes control zero-date acceptance and
bounded invalid day-of-month combinations; TIMESTAMP always retains full
calendar validation. Temporal scalar functions apply the session's six-digit
rounding or truncation policy to string inputs, including TIME hour carry,
range clamping, and one warning per clamped argument; trigger and stored-routine
scalar parsing uses the object's captured SQL mode
([native oracle](torture/findings/2026-10-09-time-part-fractional.md)).
`SEC_TO_TIME` and `MAKETIME` overflow warnings retain the source value and
seconds precision ([native oracle](torture/findings/2026-10-09-time-constructor-warnings.md)).
`ADDTIME`, `SUBTIME`, and `TIMEDIFF` report overflowing TIME results with
their function-specific warning precision and clamp invalid TIME operands
before arithmetic in the audited combinations. A fresh native probe confirmed
that MySQL also emits both warnings when an invalid `ADDTIME` operand and its
overflowing result have identical warning text
([native oracle](torture/findings/2026-10-09-time-arithmetic-warnings.md)).

Numeric offsets appended to DATETIME and TIMESTAMP inputs are converted into
the session `time_zone`. TIMESTAMP values then retain the UTC instant and
follow later session-zone changes; DATETIME values retain the converted
wall-clock fields. TIMESTAMP range validation happens after conversion,
including MySQL's reserved epoch zero and 2038 upper boundary.

JSON, functional defaults, virtual generated columns, normalized comments,
and OGC WKB geometry values also persist through the regular value and wire
metadata paths. Virtual generated values are recomputed when queried.

Integer literals and Boolean expressions retain MySQL's BIGINT result family
and expression widths. Arithmetic, DIV, and integer MOD derive widths from
operand precision and signedness; prepared results retain those descriptors.
Bare binary literals contribute byte-capacity precision but do not make an
arithmetic result unsigned. Integer user variables reserve their declared width independently
of the current value ([oracle](torture/findings/2026-10-06-prepared-parameter-repreparation.md#integer-expression-descriptors)).


Approximate arithmetic and conditional results derive width and scale from their
operands, independently of stored FLOAT/DOUBLE column widths. Unary numeric
functions, rounding, and floating-point casts retain their expression descriptors
through PREPARE. Fixed-scale numeric text preserves shortest meaningful digits
and pads to the declared scale; binary SELECT rows retain computed doubles,
while UNION materialization rounds to its combined scale
([oracle](torture/findings/2026-10-06-prepared-parameter-repreparation.md#approximate-expression-descriptors)).

FLOOR/CEILING choose BIGINT or scale-zero DECIMAL from the declared input
precision and preserve large DOUBLE values. ROUND/TRUNCATE use shared bounded
digit-count coercion, infer constant precision expressions, and retain exact
BIGINT values. Runtime precision keeps its declared metadata boundary
([oracle](torture/findings/2026-10-06-prepared-parameter-repreparation.md#rounding-precision-and-exact-values)).

| Gap | MySQL 8.4 | fsdb | Impact | Class |
|---|---|---|---|---|
| Spatial indexes and operations | R-tree indexes and geographic SRS rules | maintained immutable MBR indexes narrow audited planar and geographic probes for `MBRINTERSECTS`, `MBRWITHIN`, `MBRCONTAINS`, `MBREQUALS`, `MBRDISJOINT`, `MBROVERLAPS`, and `MBRTOUCHES`; planar overlays, geometry property/member accessors, and independently configurable square/circle point, flat/round end, and miter/round join buffer strategies work; EPSG 4326 constructors and text/binary serializers honor MySQL axis options and coordinate domains, point/[multipoint distance](torture/findings/2026-10-11-geographic-multipoint-distance.md) and line length use MySQL's Andoyer strategy and linear-unit registry, and `ST_DISTANCE_SPHERE` supports point and multipoint inputs with MySQL's default, SRS-derived, or explicit radius; [geographic point-set topology](torture/findings/2026-10-11-geographic-point-set-topology.md) follows coordinate membership, and [point/polygon topology](torture/findings/2026-10-11-geographic-point-polygon-topology.md) covers containment and ring boundaries; [point/line topology](torture/findings/2026-10-11-geographic-point-line-topology.md) covers geographic segment membership and endpoint boundaries; [line interpolation](torture/findings/2026-10-10-line-interpolation.md) works across supported SRSs; [EPSG 3857 projected constructors, metadata, planar distance/length, envelope, and spherical-distance refusal](torture/findings/2026-10-10-epsg-3857.md) are covered, as are [EPSG 3395 projected metadata, planar operations, and transforms among 4326/3857/3395](torture/findings/2026-10-10-world-mercator.md); [WGS 84 UTM zones](torture/findings/2026-10-11-wgs84-utm-zones.md), [ETRS89 UTM zones 28N–37N](torture/findings/2026-10-11-etrs89-utm-zones.md), and [NAD83 UTM zones 1N–23N](torture/findings/2026-10-11-nad83-utm-zones.md) and [NAD27 UTM zones 1N–22N](torture/findings/2026-10-11-nad27-utm-zones.md) add projected transforms; [NAD27 geography](torture/findings/2026-10-11-nad27-helmert-oracle.md) adds Clarke 1866 and a seven-parameter datum shift; [EPSG 4030](torture/findings/2026-10-11-unspecified-wgs84-datum.md) supports ellipsoidal operations while refusing unavailable datum transforms; geographic point-to-line, audited line-to-line, [point-to-polygon](torture/findings/2026-10-11-geographic-point-polygon-distance.md), [line-to-polygon](torture/findings/2026-10-11-geographic-line-polygon-distance.md), and [polygon-to-polygon distance](torture/findings/2026-10-11-geographic-polygon-polygon-distance.md) are covered, with near-boundary sampling limits; audited geographic line/line crossing, touching, overlap, containment, and equality plus line/polygon crossing, touching, and containment and polygon/polygon overlap, containment, touching, and equality are covered; audited geographic overlays also cover selected point, line, polygon, and mixed collections; other topology, numerical boundary cases, and most SRS definitions remain open; the spatial index uses an augmented interval tree internally | low | subset |
| Constant unary negation inference | constant integer expressions can promote to DECIMAL; runtime BIGINT operands retain overflow checks | casts, arithmetic, CASE, and audited original builtin constants support promotion through the shared evaluator; unaudited constant functions remain incomplete. Mixed signed/unsigned BIGINT conditional results use DECIMAL throughout arithmetic; column and parameter expressions whose result remains BIGINT retain runtime overflow checks ([oracle](torture/findings/2026-10-06-prepared-parameter-repreparation.md#constant-negation-and-mixed-integer-results)) | low | divergence/refusal |
| Binary-literal expression boundaries | context-dependent numeric interpretation and expression descriptors | bare bit/hex literals retain numeric origin through arithmetic, casts, aggregates, IF/CASE, and source-free scalar subqueries with absent or supported constant-true conditions; variables, derived columns, and non-reduced scalar subqueries erase it. Conditional reduction shares execution semantics for literal operators and audited original builtins, and preserves runtime variable/parameter boundaries. NOT and IF condition simplification follow MySQL’s three-valued logic boundaries; ordinary comparisons, casts, and COALESCE retain runtime operands. Broader constant-function reduction remains incomplete ([oracle](torture/findings/2026-10-06-prepared-parameter-repreparation.md#binary-literal-context-boundaries)) | low | divergence |
| Numeric expression descriptors | widths and scales depend on expression family and literal spelling | common exact and approximate arithmetic, conditionals, numeric rounding, casts, and aggregates retain operand-derived descriptors; scientific literal spelling survives projections, views, and CTAS. Broader scalar/function descriptors remain incomplete ([oracle](torture/findings/2026-10-06-prepared-parameter-repreparation.md#rounding-precision-and-exact-values)) | low | divergence |
| JSON representation | binary DOM, member-of/path ops on it | `Value.VJson` stores raw text, re-parsed per operation | low (perf) | divergence |

## 5. Constraints and indexes

Composite primary and unique keys use collation-aware encodings and MySQL NULL
semantics. Index maintenance is incremental, supports mixed ascending and
descending keys, and keeps invisible constraint indexes out of ordinary plans.

Foreign keys use unique parent probes, cycle-safe cascade, set-null, and
restrict actions, qualified cross-database targets, and the session
`foreign_key_checks` gate. [Audited candidate validation and diagnostics](torture/findings/2026-10-09-foreign-key-validation.md)
cover self-references, missing parents, and changes to supporting index records.
Native audits cover [ignored updates](torture/findings/2026-10-09-update-ignore.md),
[constraint numbering](torture/findings/2026-10-09-foreign-key-names.md),
[supporting indexes](torture/findings/2026-10-09-foreign-key-indexes.md), and
[collision diagnostics](torture/findings/2026-10-09-foreign-key-collisions.md).
[Required-index protection](torture/findings/2026-10-09-foreign-key-lifecycle.md),
[generated-index lifecycle](torture/findings/2026-10-09-foreign-key-index-origin.md),
[rename collisions](torture/findings/2026-10-09-foreign-key-rename.md), and
[combined definition changes](torture/findings/2026-10-09-foreign-key-alter.md)
also match the tested cases. [Column-change probes](torture/findings/2026-10-09-foreign-key-column-changes.md)
cover compatible type families, incompatible type and collation changes, and
drop/re-add actions. Differing-width BIT keys compare their stored bytes;
audited cascades retain out-of-range child values and subsequent referential
actions. Stored BIT values and bit literals retain MySQL's distinct `HEX()`
formatting. [Temporal FK probes](torture/findings/2026-10-09-year-column-values.md)
now distinguish the fractional storage-byte tiers within `TIME`, `DATETIME`,
and `TIMESTAMP`, including equal displayed values that must not match across
tiers. [DECIMAL FK probes](torture/findings/2026-10-09-foreign-key-column-changes.md)
compare packed groups across different precisions and scales, including
byte-equal keys whose numeric values differ; invalid packed cascade groups
still need a row representation that retains their raw bytes.

Named CHECK constraints support enforcement state
and `ALTER` validation, and ENUM or SET values enforce membership. Adding a
unique key over colliding data returns 1062 without publishing a corrupt index.
[Repeated plain columns in one index](torture/findings/2026-10-17-duplicate-index-parts.md)
are rejected with MySQL's 1060 diagnostic across CREATE and ALTER forms;
distinct functional parts remain permitted.

| Gap | MySQL 8.4 | fsdb | Impact | Class |
|---|---|---|---|---|
| Remaining foreign-key column changes | preserves constraint validity through column changes | tested compatible type and nullability changes, rejected incompatible changes, disabled-checks behavior, [combined ADD/DROP FOREIGN KEY with MODIFY or CHANGE in both orders, atomic rejection, final-column renames, `BIT`/binary and differing-width `BIT` byte-key lookups and cascades, `ENUM`/`SET` storage widths and physical-key actions including out-of-domain cascade ordinals, constrained-column layout changes, `SET NULL` action nullability, and stored generated-column action limits](torture/findings/2026-10-09-foreign-key-column-changes.md), virtual generated-column FK rejection, [YEAR/unsigned-tinyint physical keys and cascades, and audited TIME/DATETIME/TIMESTAMP declaration, nonmatch, both directions of same-tier mixed-precision cascade, and SET NULL cases](torture/findings/2026-10-09-year-column-values.md) now match; fsdb deliberately keeps its index consistent where MySQL's index misses an out-of-domain ENUM cascade row, while other temporal physical-key cases and rare ALTER-action combinations remain open | low | divergence/unverified |
| Non-unique secondary indexes | physical structures serving lookups/ordering | separate immutable equality and ordered structures cover common complete-key and left-prefix probes, joins, ranges, ordering, grouping, and supported unary functional compositions; unsupported expression orderings and grouping shapes retain scan/sort fallback | high (scale) | divergence |
| Expression indexes | functional key parts participate in physical access and uniqueness | the [supported functional keys](README.md#indexes-and-joins), now including [calendar-part and date-result functional keys on `DATE`/`DATETIME`](torture/findings/2026-10-14-calendar-part-functional-index.md), charset-aware `ASCII` and `ORD`, text-result `HEX`, `MD5`, and `SHA1`/`SHA`, binary-result `UNHEX`, `ABS`, `ISNULL`, `SIGN`, [numeric, text, and binary `BIT_COUNT`](torture/findings/2026-10-10-bit-count-functional-indexes.md), [byte-aware `CRC32`](torture/findings/2026-10-10-crc32-functional-indexes.md), `FLOOR`, `CEIL`/`CEILING`, `ROUND`, [double-result `SQRT` and numeric unary compositions](torture/findings/2026-10-10-sqrt-functional-indexes.md), [double-result `EXP`](torture/findings/2026-10-10-exp-functional-indexes.md), [indexed `SIN`, `COS`, `TAN`, `ASIN`, `ACOS`, unary `ATAN`/`ATAN2`, `COT`, `DEGREES`, and `RADIANS`](torture/findings/2026-10-10-trigonometric-functional-indexes.md), and [indexed `LOG`, `LN`, `LOG2`, and `LOG10`](torture/findings/2026-10-10-logarithm-functional-indexes.md), have physical equality, uniqueness, ordering, and grouping paths; [integer `COALESCE(column, literal)`](torture/findings/2026-10-12-coalesce-functional-index.md) has audited signed, unsigned, literal-width, strict-range, equality, uniqueness, grouping, and recovery paths; [integer `IFNULL(column, literal)`](torture/findings/2026-10-12-ifnull-functional-index.md) has distinct MySQL result types, equality, and uniqueness paths; [fitting text `COALESCE` and `IFNULL` fallbacks on `VARCHAR`](torture/findings/2026-10-12-text-null-fallback-functional-index.md) use charset-resolved physical equality and unique keys, including equivalent cross-charset probes under `utf8mb4_0900_ai_ci`; [integer and matching-charset `CHAR`/`VARCHAR` text `NULLIF(column, literal)`](torture/findings/2026-10-12-nullif-functional-index.md) have nullable physical keys, collation-aware equality, and uniqueness paths; equivalent cross-charset probes on `utf8mb4_0900_ai_ci` can use the text `NULLIF` key, while broader mixed-charset forms remain open; [integer and fitting `VARCHAR` text `IF` NULL-branch forms](torture/findings/2026-10-12-if-null-branch-functional-index.md) have distinct expression identities, audited nullable key widths for BOOLEAN through signed BIGINT and text `VARCHAR`, equivalent cross-charset text-fallback probes under `utf8mb4_0900_ai_ci`, literal-width promotion, equality, uniqueness, and strict overflow paths; BIGINT UNSIGNED, unsigned fallback literals beyond signed BIGINT, and other branch results remain open; other non-unique expressions retain DDL and metadata but scan, while unsupported unique expressions are refused; calendar parts over `TIMESTAMP` remain unsupported as physical keys because MySQL's indexed result can diverge from a time-zone-adjusted projection | low | divergence/refusal |

## 6. Charsets and collations

The ICU-backed registry covers the utf8mb4 0900 attribute matrix, legacy and
language-tailored Unicode collations, and common Windows, DOS, CJK, ISO Latin,
KOI8, and Mac codecs. Catalog metadata uses MySQL collation IDs and sort lengths.

DDL, write coercion, introducers, `LOAD DATA`, `CONVERT`, binary keys, and byte
functions are charset-aware. Comparisons apply PAD SPACE semantics, connection
collations, and symmetric MySQL coercibility precedence across scalar, row,
subquery, quantified, conditional, pattern, and join expressions.
[`CREATE DATABASE` and `ALTER DATABASE`](torture/findings/2026-11-27-database-character-defaults.md)
persist charset and collation defaults for new tables, report them in
schema metadata, and keep the settings of existing columns.

String-result policies live beside their scalar implementations. The executor
composes them through aggregates, subqueries, windows, fixed-binary values, and
JSON without maintaining a second builtin-name list.

| Gap | MySQL 8.4 | fsdb | Impact | Class |
|---|---|---|---|---|
| Weight tables | UCA 9.0/5.2/4.0 weight tables per collation | `Collation` generally uses ICU CLDR tailoring. The Chinese and both Japanese UCA 9.0 collations use pinned MySQL weights for comparison and `WEIGHT_STRING()`. Elsewhere, tie-break order and textual `WEIGHT_STRING()` bytes can differ. Some uncommon substring expansions also differ. | low | divergence |
| Advanced REGEXP grammar | ICU regular expressions and Unicode properties | bounded .NET regex with all fourteen POSIX class names, negated forms, positive and mixed-negated class combinations, common Unicode general-category names and `gc=`/`General_Category=` forms, `White_Space`, [ASCII and Basic Latin property aliases](torture/findings/2026-10-11-regexp-ascii-property.md), [ASCII hex digit aliases](torture/findings/2026-10-12-regexp-ascii-hex-digit.md), [Unicode hex-digit aliases](torture/findings/2026-10-12-regexp-unicode-hex-digit.md), [join-control aliases](torture/findings/2026-10-12-regexp-join-control.md), [bidi-control aliases](torture/findings/2026-10-12-regexp-bidi-control.md), [supplementary regional-indicator and emoji-modifier properties](torture/findings/2026-10-12-regexp-supplementary-properties.md), [the variation-selector property with complete scalar membership](torture/findings/2026-10-12-regexp-variation-selector.md), [Greek Script and Script_Extensions aliases with complete scalar membership](torture/findings/2026-10-12-regexp-greek-script.md), [Han Script and Script_Extensions aliases with pinned-image scalar membership](torture/findings/2026-10-12-regexp-han-script.md), [Latin Script and Script_Extensions aliases with pinned-image scalar membership](torture/findings/2026-10-12-regexp-latin-script.md), [Cyrillic Script and Script_Extensions aliases with pinned-image scalar membership](torture/findings/2026-10-12-regexp-cyrillic-script.md), [Arabic and Devanagari Script and Script_Extensions aliases with pinned-image scalar membership](torture/findings/2026-10-12-regexp-arabic-devanagari-script.md), scalar-aware dot and audited emoji matches for negated POSIX classes, `\P{ASCII}`, `\W`, `\H`, and `\V`, plus `\w`, bracket-local `\b`/`\B`, horizontal/vertical/`\R` line breaks, and `\Q...\E` literal quoting with quoted-interval diagnostics ([POSIX and Unicode class evidence](torture/findings/2026-10-09-regexp-posix-classes.md)), plus [audited malformed-pattern diagnostics](torture/findings/2026-10-11-regexp-diagnostics.md), [possessive quantifiers](torture/findings/2026-10-11-regexp-possessive-quantifiers.md), [audited letter escapes](torture/findings/2026-10-11-regexp-letter-escapes.md), and the [scalar-aware Any property](torture/findings/2026-10-11-regexp-any-property.md); other ICU script and binary properties, other Script_Extensions values, broader supplementary-scalar bracket/property matching, broader word boundaries, other grammar, and error-code distinctions can differ | low | divergence |
| REGEXP on binary columns | tested MEDIUMBLOB columns match text patterns while binary literals raise 3995 | both tested forms raise 3995, including a general-log filter run from TablePlus ([evidence](torture/findings/2026-11-26-tableplus-compatibility.md#filtering-binary-log-text)) | low | refusal |
| Remaining charset catalog | every bundled charset and collation | eucjpms remains refused because its Microsoft EUC-JP extensions differ from the standard .NET codecs; expanded families register their default and binary collations rather than every legacy language collation | low | refusal |

## 7. Transactions and concurrency

Transactions use private snapshots and three-way optimistic merge. Disjoint
point writes have a fast path; indexed point and range updates or deletes, and
single-table full-scan writes, claim row ownership before applying changes.
Full scans conservatively claim the rows visible when the statement begins,
then refresh and recheck selected row identities after a wait
([MySQL 8.4 oracle and regressions](torture/findings/2026-10-14-full-scan-write-scheduling.md)).
Keyless limited filesort writes additionally observe pending ordered secondary
inserts on [audited integer, text, DATE, TIME, DATETIME, and TIMESTAMP index shapes](torture/findings/2026-10-16-limited-ordered-write-rebase.md#keyless-filesort-writes),
and [DECIMAL secondary keys](torture/findings/2026-11-04-decimal-ordered-write.md).
[FLOAT and DOUBLE secondary keys](torture/findings/2026-11-04-floating-ordered-write.md)
now follow the same audited wait and indexed-range exclusion rules.
[YEAR secondary keys](torture/findings/2026-11-04-year-ordered-write.md)
also wait and reselect for audited pending ascending and descending `LIMIT 1`
inserts on keyless tables.
[ENUM primary and secondary keys](torture/findings/2026-11-04-enum-ordered-write.md)
now use declaration ordinals for audited waits and reselection, while
[SET primary and secondary keys](torture/findings/2026-11-04-set-ordered-write.md)
use member bitmasks, including multi-member values. Both cover the audited
two-part shapes with an integer suffix.
[Unindexed single-table UPDATE and DELETE](torture/findings/2026-10-14-full-scan-write-scheduling.md#insertion-gaps-and-pending-inserts)
now protect the scanned gaps at REPEATABLE READ and SERIALIZABLE, including
an empty table. Audited pending inserts are rechecked after their owners
finish. At READ COMMITTED an UPDATE can skip the pending insert, while a
DELETE waits and sees the committed row. Limited, joined, and other scan
shapes have separate locking rules. A [focused unindexed-write load probe](benchmarks/results/92b019ff-full-scan-write-load.md)
records the worker-scaling slope. Unique-key claims, incremental index
validation, and merged-result foreign-key validation protect publication.

Savepoints follow MySQL establishment order. [Partial rollback](torture/findings/2026-12-16-serializable-commits.md#savepoints)
retains read gaps when the engine was active at the savepoint. Autocommit
uses implicit transactions. Consistent reads leave writers free, and unrelated
databases use independent roots. Whole-catalog consumers sample those roots
under the brief publication boundary, so a multi-database commit appears as
one coherent catalog. Row-stripe ownership coordinates finer-grained writes.
Redo-backed AUTO_INCREMENT reservations survive rollback and restart.

`READ UNCOMMITTED` composes the immutable deltas of active transactions into a
fresh statement view without publishing them; rolled-back deltas disappear on
the next statement, while stronger isolation levels never consult that view.

At `SERIALIZABLE`, [writers with fully locked reads](torture/findings/2026-12-16-serializable-commits.md)
can commit disjoint changes. Other writers still validate the whole snapshot.
In open transactions, audited [integer primary-key point
reads](torture/findings/2026-11-26-joined-view-primary-key-gaps.md#serializable-point-reads)
and [integer primary-key ranges](torture/findings/2026-11-26-joined-view-primary-key-gaps.md#serializable-primary-key-ranges)
hold shared row locks and protect the relevant gaps. Supported
[aggregates and scalar subqueries](torture/findings/2026-12-16-serializable-reads.md)
also lock their inputs, including reads inside assignments and simple triggers.
A [covering secondary scan](torture/findings/2026-12-17-covering-scans.md)
can protect insertions and key changes while a primary lookup updates a
column outside the scanned index.

Queued table writers close the reader gate until acquisition and release,
preventing later readers from starving them.

Row- and key-stripe waits participate in a shared wait-for graph; the request
with the least held ownership aborts with MySQL error 1213/SQLSTATE 40001;
equal-cost cycles choose the newest participant.

`FLUSH TABLES WITH READ LOCK` leaves temporary-only writes available but
blocks [mixed temporary/permanent writes](torture/findings/2026-10-17-temporary-global-read-lock.md)
until `UNLOCK TABLES`, including permanent writes whose SELECT source is
temporary. The lock owner receives 1223 for the same mixed write.

The [global read lock also delays publication](torture/findings/2026-12-15-global-read-commit.md)
of earlier permanent writes, including joined-view updates. Ordinary commit
timeouts discard those writes. A timed-out prepared XA completion remains
recoverable. These waits use `lock_wait_timeout`. A queued global reader
allows transactions to finish so an active writer can obtain its row lock.

For a [joined update through an outer view](torture/findings/2026-12-15-joined-outer-view-keys.md#which-rows-wait),
either input can be the write target. [Composite primary keys](torture/findings/2026-12-16-outer-view-locks.md)
can have different column orders. The audited [primary-key prefix scans](torture/findings/2026-12-16-outer-view-prefixes.md)
include text, binary, integer, decimal and date keys. Equivalent spellings
can lead to different suffixes. Each matching driver row supplies its own
lookups, including after a key move. The isolation level determines whether
the initial scan waits for incoming driver rows.

[Secondary index lookups](torture/findings/2026-12-16-outer-view-secondary.md)
can also wait on either input or on a table joined to the view. The tested
integer keys include duplicate values and competing prefixes. The audited
[disjoint SERIALIZABLE updates](torture/findings/2026-12-16-serializable-commits.md#joined-view-updates)
can commit in either order. Plan-dependent waits on small tables, other
competing indexes and wider join trees remain open.

XA branches use the same private snapshots and conflict validation. Prepared
branches detach from their sessions, survive WAL recovery, and remain invisible
until completion. Preparing a branch with no changes releases its row locks
while keeping its XID recoverable. Prepared writing branches retain their
shared row, exclusive row, and unique-key claims after restart. A checkpoint
can preserve prepared branches and truncate the WAL. Live prepared branches
hold table metadata until completion. Recovery reconstructs metadata for
tables with durable row changes.

| Gap | MySQL 8.4 | fsdb | Impact | Class |
|---|---|---|---|---|
| SERIALIZABLE locking behavior | predicate/gap locks and blocking reads | audited integer primary-key point and range reads take row or gap locks in open transactions, including descending indexes and composite indexes with leading equalities. [Exact lookups with LIMIT or direct-column ordering](torture/findings/2026-11-26-joined-view-primary-key-gaps.md#limits-and-ordering) use the same locks when they seek the key. [Forward ordered ranges with LIMIT](torture/findings/2026-11-26-joined-view-primary-key-gaps.md#forward-ordered-limits) lock the visited prefix. [Reverse ordered limits](torture/findings/2026-11-26-joined-view-primary-key-gaps.md#reverse-ordered-limits) protect the seek gap and visited rows. Audited composite ranges that filesort before the limit protect the entire matching range. [Collapsed inequality ranges ordered on the key suffix](torture/findings/2026-11-26-joined-view-primary-key-gaps.md#collapsed-ranges-sorted-by-the-remaining-key) lock the full prefix before sorting. [Unordered integer-key primary scans with LIMIT](torture/findings/2026-11-26-joined-view-primary-key-gaps.md#unordered-primary-scans-with-limit) lock and evaluate the visited prefix in physical key order. [Ordered ranges without LIMIT](torture/findings/2026-12-16-serializable-commits.md#ordered-ranges) include the extra probe on an exhausted reverse scan. [Full covering scans](torture/findings/2026-12-17-covering-scans.md) protect secondary entries and insertions on supported numeric keys. Filtered and limited secondary scans still need separate validation. Unprotected grouped reads can shift error 1205 from the competing statement to the first writer's commit | low | divergence |
| Transaction-held table metadata locks | table DDL and incompatible `LOCK TABLES` requests wait for transactions that accessed the target and observe `lock_wait_timeout` | [Audited table DDL waits and queue order](torture/findings/2026-11-26-joined-view-primary-key-gaps.md#table-metadata-locks) cover ordinary transactions, late readers, a multi-table metadata deadlock, eligible savepoint rollback, and failed statements that opened their tables. [Explicit table locks](torture/findings/2026-11-26-joined-view-primary-key-gaps.md#explicit-locks-and-transaction-metadata) distinguish read and write intent, participate in metadata deadlock detection, and reopen queued lock lists after concurrent table and view DDL. [XA branches](torture/findings/2026-11-26-joined-view-primary-key-gaps.md#xa-metadata-lifetime) hold metadata when active, ended, or detached. Recovery restores written-table claims. Some rejected writes retain extra claims through savepoint rollback, and broader metadata-lock ordering remains open | medium | partial |
| Write parallelism within a database | row-lock concurrency | indexed and single-table full-scan UPDATE/DELETE paths coordinate row stripes, and [audited unindexed scans](torture/findings/2026-10-14-full-scan-write-scheduling.md#insertion-gaps-and-pending-inserts) also protect gaps at higher isolation; insert, upsert, and replacement candidates are prepared once, then claim supplied, generated, or defaulted unique keys and refresh existing duplicate rows before publication, including SELECT sources; [unique-key locks use exact keys](torture/findings/2026-10-15-exact-key-locks.md), so unrelated keys no longer wait because their old hash stripes collided; AUTO_INCREMENT identities are reserved across transaction snapshots; joined writes claim [physical targets inside nested join groups](torture/findings/2026-10-14-grouped-joined-write-rebase.md) and [bare assignments beside derived sources](torture/findings/2026-10-14-derived-joined-write-rebase.md); independent [keyless inserts](benchmarks/results/2026-10-12-keyless-insert-load.md), CTE writes without inferable physical targets, and other multi-table writes still rely on optimistic merge; publishing a new immutable database root remains one brief per-database critical section, and durable commit events are sequenced; a [durability-matched keyless-insert run](benchmarks/results/2026-10-14-durable-keyless-scale.md) confirms the worker-scaling gap but does not isolate its cause | medium (throughput) | partial |
| Multi-database scaling | near-linear with connections | database roots and row-lock stripes are sharded; qualified foreign keys deliberately serialize catalog-wide referential actions, and recorded campaigns show CPU saturation limiting higher worker counts | medium | partial |

[Explicit primary-key locking reads](torture/findings/2026-11-26-explicit-primary-locking-reads.md)
now protect missing keys and the visited range under REPEATABLE READ
and SERIALIZABLE. [Full primary scans](torture/findings/2026-11-26-explicit-primary-locking-reads.md#full-primary-scans)
also protect the final insertion gap when `PRIMARY` is forced or the
eligible secondary indexes cannot cover the projection. [Filtered primary scans](torture/findings/2026-11-26-explicit-primary-locking-reads.md#filtered-primary-scans)
hold the same gaps for audited predicates that require a clustered scan.
Predicates MySQL rules out during planning take neither row nor gap locks.
[Exact primary-key locking reads](torture/findings/2026-11-27-missing-primary-write-gaps.md#exact-primary-key-locking-reads)
also protect gaps for audited collated text, decimal, and binary keys.
READ COMMITTED retains row-only locking for the audited reads.
[Exact `NOWAIT` and `SKIP LOCKED` reads](torture/findings/2026-11-27-missing-primary-write-gaps.md#exact-nowait-and-skip-locked-reads)
check pending inserts at the requested key and protect the audited gaps
under REPEATABLE READ and SERIALIZABLE.
[Nonblocking primary ranges with unrelated secondary indexes](torture/findings/2026-11-26-explicit-primary-locking-reads.md#nonblocking-ranges-with-secondary-indexes)
take the primary cursor when no eligible secondary covers the projection
or bounds the scan.
[Ordered integer primary-key `NOWAIT` ranges with `LIMIT`](torture/findings/2026-11-27-missing-primary-write-gaps.md#ordered-range-limits)
stop at the limit and keep the visited locks after a conflict. The
corresponding `SKIP LOCKED` ranges count unlocked rows toward the limit
and preserve the gaps at the records they visit successfully.
[Ordered exact-numeric secondary seeks](torture/findings/2026-11-27-ordered-secondary-locking.md)
also check pending insertion order before filling OFFSET and LIMIT.
[Implicit primary-key suffixes and leading ranges](torture/findings/2026-11-27-ordered-secondary-locking.md#implicit-primary-key-suffixes-and-leading-ranges)
extend those checks to whole numeric secondary keys, including unhinted
covered seeks and audited composite primary keys.
[Secondary next-key locks](torture/findings/2026-11-27-ordered-secondary-locking.md#next-key-locks)
protect the visited gaps on audited exact-numeric indexes. The gaps block
inserts and key moves from UPDATE and ON DUPLICATE KEY UPDATE, including
audited upserts through checked views and cascaded moves to a child table.
Lower isolation retains row-only locking and can release OFFSET rows.
[Audited secondary filesorts](torture/findings/2026-11-27-ordered-secondary-locking.md#locking-through-a-secondary-filesort)
lock the covered numeric range before applying OFFSET and LIMIT, including
unreturned matching rows at READ COMMITTED. Competing access paths, residual
predicates, other key types, and covering FOR SHARE ownership remain open.
The [blocking form](torture/findings/2026-11-27-ordered-secondary-locking.md#blocking-reads)
waits for a pending insert or row lock before the limit and reopens the
seek after the blocker resolves. Audited timeouts retain the visited
prefix. A [rolled-back secondary-key change](torture/findings/2026-11-27-ordered-secondary-locking.md#rolled-back-key-changes-at-offset)
now releases the skipped READ COMMITTED OFFSET record in the audited
scans, while payload-only updates keep their waited-on lock.
[Locking reads with `LIMIT 0` and no offset](torture/findings/2026-11-27-missing-primary-write-gaps.md#locking-reads-with-limit-0)
validate the statement and retain table metadata without claiming rows,
including when the locking read is inside a subquery, CTE, or UNION.
[Offset accounting](torture/findings/2026-11-27-missing-primary-write-gaps.md#found_rows-and-offset)
counts consumed rows in `FOUND_ROWS()`. An ordered primary-key locking
scan also honors a positive offset when its limit is zero.
[User-variable assignments in projections](torture/findings/2026-11-27-missing-primary-write-gaps.md#ordered-projection-assignments)
run on the output rows for audited scans with independent sort keys,
including when `SQL_CALC_FOUND_ROWS` counts the rest of the result.

[Unique secondary-key moves](torture/findings/2026-11-27-unique-secondary-key-moves.md)
now hold the destination key through commit or rollback, including in a
cross-database cascade. An ordinary UPDATE waiting for a pending insert
rechecks the destination after the wait and returns 1062 if the insert
committed. [Batched UPDATE IGNORE](torture/findings/2026-11-27-ignored-update-key-waits.md)
keeps unrelated updates after the wait. [Wrapped autocommit updates](torture/findings/2026-11-27-joined-update-key-waits.md)
now do the same for audited joins, CTEs and correlated filters.
[Primary and unique upsert destinations](torture/findings/2026-11-27-ordered-secondary-locking.md#primary-and-unique-upsert-destinations)
honor audited primary-key gaps and wait for a transaction entering a
unique key. The upsert rechecks the key when the owner ends. INSERT
IGNORE warns per rejected candidate after a late collision and keeps
independent changes in the batch. Later candidates can still match
the rejected row's original key. A fatal timeout rolls back the batch.
The audited path covers VALUES and SELECT from permanent or temporary
sources, including writes through checked views. A wait refreshes the
permanent rows while leaving session-local sources visible to the upsert.
[Occupied secondary unique keys](torture/findings/2026-11-27-ordered-secondary-locking.md#occupied-keys-being-released)
now stay locked through a cascaded delete, so a plain INSERT waits for
the holder before deciding whether the key is available. UPDATE,
UPDATE IGNORE, and both upsert forms recheck occupied secondary
destinations without repeating assignments. Upserts defer locks on
later input rows until the preceding candidate has finished. Plain
INSERT can still wait on primary-only row locks.
[Joins through temporary sources](torture/findings/2026-11-27-joined-update-key-waits.md#session-local-join-sources)
also refresh permanent keys after a wait, including when a temporary
table shadows a permanent source. [Batched warning retention](torture/findings/2026-11-27-ignored-update-key-waits.md#warning-order-and-retention)
now combines duplicates from before and after a wait in row order.
[`UPDATE IGNORE` assignment coercion](torture/findings/2026-11-27-ignored-update-coercions.md)
now matches MySQL for the audited invalid values, warning order, and
NULL handling before and after BEFORE triggers.
[Wrapped autocommit upserts](torture/findings/2026-11-27-checked-join-upserts.md#waiting-for-a-duplicate-row)
also refresh the duplicate row after a wait, including checked join views.
[Repeatable reads after a write refresh](torture/findings/2026-11-27-repeatable-read-after-write-refresh.md)
retain the first committed read view and overlay only the transaction's own
changes. The audited queries include a checked upsert after a lock wait,
UNION, and a join to a session temporary table.
[`WITH CONSISTENT SNAPSHOT`](torture/findings/2026-11-27-repeatable-read-after-write-refresh.md#explicit-consistent-snapshots)
opens that view at transaction start under REPEATABLE READ. A chained
transaction retains its isolation and access mode and opens a fresh view
on its first consistent read.
[DDL after a read view opens](torture/findings/2026-11-27-repeatable-read-after-write-refresh.md#table-definitions-created-after-the-read-view)
now binds current table and column names for audited consistent SELECTs.
Consistent and locking reads that open replaced layouts return 1412
without ending the transaction. A plan that eliminates the read can
still return an empty result.
Audited single-table SELECTs now distinguish inherited B-tree keys from
new keys, including renames, covering scans, point misses, and ordered
limits. For [dependent subqueries](torture/findings/2026-12-17-dependent-indexes.md),
a constant parent can make an inner unique lookup eligible before deciding
which projection branch to evaluate. Prepared hints can name a new key.
Execution still checks whether the snapshot permits the chosen access.
Single-table locking reads check the selected key before acquiring row
locks. The [filtered covering scan checks](torture/findings/2026-12-17-having-and-filtered-scans.md)
include self-comparisons, forced integer bounds and primary ranges.
A rejected scan leaves the reader's transaction active without locking
the primary rows it would have visited. Clustered locking reads still use
current row versions. Direct UPDATE and DELETE bind current index hints and reject
unavailable access paths before taking row locks. Values-based inserts
bind current target definitions. Upsert and REPLACE check the duplicate
key they use to open an existing row. Audited INSERT and REPLACE SELECT
sources read current rows under REPEATABLE READ and protect visited
primary gaps. [Temporary-table overlays](torture/findings/2026-11-27-repeatable-read-after-write-refresh.md#temporary-table-source-overlays)
preserve session-local sources and keep writes to permanent destinations
inside the transaction for the audited INSERT and REPLACE SELECT forms.
[Joined updates and deletes](torture/findings/2026-11-27-repeatable-read-after-write-refresh.md#joined-updates-deletes-and-writable-views)
also reject rebuilt layouts and forced probes through new keys in the audited
plans, including writes through mergeable views. [Audited plain joins on
integer primary keys](torture/findings/2026-11-27-repeatable-read-after-write-refresh.md#plain-joined-read-partners)
wait on matching partner rows and read their committed versions after a wait.
[Audited multi-target updates on distinct base tables](torture/findings/2026-11-27-repeatable-read-after-write-refresh.md#multi-target-assignment-order)
apply the driving row immediately when the access path permits it. Later
target expressions can see that row's new values, including trigger changes.
Broader access plans, joined write scheduling, and prepared or EXPLAIN paths
still differ.
[Point UPDATE and DELETE](torture/findings/2026-11-27-current-point-writes.md)
can seek an exact unique key absent from the transaction's old write
view. The audited writes wait for a pending key or its current row and
refresh before evaluating the mutation. [Missing integer primary-key
writes](torture/findings/2026-11-27-missing-primary-write-gaps.md) also
retain the surrounding gap under REPEATABLE READ and SERIALIZABLE.
[Decimal and binary primary-key misses](torture/findings/2026-11-27-missing-primary-write-gaps.md#decimal-and-binary-primary-keys)
use the same gap boundaries, including mixed keys with descending parts.
[Text primary-key misses](torture/findings/2026-11-27-missing-primary-write-gaps.md#text-primary-keys)
follow collation order and compare later key parts across equivalent spellings.

A [current write-path control](benchmarks/results/2026-10-14-write-path-control.md)
measures keyless inserts at one, four, and eight writers with WAL-backed and
in-memory fsdb on the same host. Durability lowers throughput, but both modes
retain a weaker worker-scaling slope than durable MySQL; the sampled trace
does not isolate a lock or group-commit cause.
A [wire scheduling control](benchmarks/results/2026-10-14-wire-write-scheduling-profile.md)
finds statement dispatch dominating measured per-connection wire time and no
throughput recovery from doubling writers beyond eight. The timing includes
waits and does not yet isolate publication or WAL completion.
A [table-lock admission profile](benchmarks/results/2026-10-15-table-lock-admission-profile.md)
measured roughly 6–9 µs of admission and release per write at eight writers;
it does not explain the hundreds of microseconds observed in the handler and
WAL path. Its temporary probe was removed.
A [post-preview.11 durability-matched checkpoint](benchmarks/results/2026-10-15-preview-11-write-checkpoint.md)
again measures about 0.43× MySQL throughput at one writer and 0.27× at eight;
the recent correctness and planning merges did not change the wire-write
scaling gap.
A [current-head repeat](benchmarks/results/2026-10-17-keyless-write-scaling-checkpoint.md)
measures 0.39× and 0.25× at one and eight writers. Its in-memory control has
the same weak worker-scaling slope, so WAL work alone is not the full cause.
A [same-run stage profile](benchmarks/results/2026-10-17-keyless-write-handler-stage-profile.md)
locates eight-writer growth in both durable acknowledgement and execution work
outside that acknowledgement; it does not yet isolate the latter's cause.
A [November 4 durability-matched checkpoint](benchmarks/results/2026-11-04-durable-keyless-current.md)
measures 0.50× MySQL with one writer and 0.28× with eight, leaving the
eight-writer scaling ratio unchanged from the October 15 run.

## 8. Persistence and durability

Persistence is opt-in through `--data-dir`. The WAL uses length- and CRC-framed
commit records with torn-tail truncation; snapshots are self-delimiting and
CRC-protected. A durable flush precedes acknowledgement, and fatal flush failure
terminates the process rather than claiming a commit.

Snapshot replacement verifies the `.new` file before preferring it and syncs
the containing directory after rename on Unix. Snapshots retain stable row
identities.

Current update and delete WAL records address those identities and verify their
before-images, falling back to the image only when a concurrent transaction
rebase has reassigned a private row identity. Replay applies the ordered
changes without re-entering checked write paths and maintains derived indexes
incrementally. Older image-only WAL and snapshot formats remain readable.
New DDL WAL records retain the originating `ALLOW_INVALID_DATES` setting so
replay preserves both accepted invalid calendar dates and intentional
non-strict coercion ([recovery regression](torture/findings/2026-10-09-invalid-date-ddl-replay.md)).

Group commit, ordered checkpoint barriers, lock-step rotation, shutdown
rotation, decode-depth limits, generated-expression codecs, and durable XA
records share the same persistence path. XA records retain logical lock claims
so startup can rebuild their row/key ownership. Snapshots include prepared
branches' recovery bases, events, and lock claims, so checkpoint rotation can
truncate the WAL while branches remain prepared.

The durability campaign forces repeated automatic rotations, appends a
WAL-only commit, crashes the server, and verifies the recovered transaction
sets before and after a graceful snapshot restart.

| Gap | MySQL 8.4 | fsdb | Impact | Class |
|---|---|---|---|---|
| Durability default | durable unless configured otherwise | in-memory unless `--data-dir` passed; process death loses everything | medium (deployment) | divergence |
| Legacy invalid-date DDL WAL | DDL recovery retains accepted temporal values | older WAL records without the originating `ALLOW_INVALID_DATES` flag remain readable but can replay ambiguous invalid-date defaults or ALTER coercions differently; a snapshot taken before upgrading avoids this ambiguity | low (legacy recovery) | subset |
| Prepared XA ngram recovery | MySQL 8.4.11 can commit a recovered row without restoring its pending ngram posting | fsdb preserves recorded document tokenizers and postings through live commit, WAL replay, and snapshots ([oracle and regression](torture/findings/2026-10-07-ngram-xa-recovery.md)) | low (edge-case parity) | divergence |
| Space reclamation | purge threads reclaim deleted rows | Delete-heavy tables compact immutable row roots after at least 256 tombstones occupy one quarter of physical slots; reclamation is foreground and occasionally scans one table root | low | divergence |

## 9. Views and triggers

**Views.** Creation and alteration preserve explicit column lists, algorithms,
host-qualified definers, and SQL security. Definitions may reference other
views; recursive references return 1462. Definer privileges are checked when a
view is read, so later revocation takes effect. Definitions persist through the
WAL and snapshots and appear in `SHOW CREATE VIEW` and `I_S.VIEWS`.

[Invalid stored-view dependencies](torture/findings/2026-10-10-view-dependency-errors.md)
now report MySQL's 1356 view diagnostic after a base table or referenced
projection/predicate column is removed, including direct views that would
otherwise merge into the outer query. Nested invalid dependencies name the
outer view requested by the client. A
[focused direct-view benchmark](benchmarks/results/2026-10-10-view-binding-check.md)
found no supported regression from the added binding check in a short run.

Single-table and nested views accept updates and deletes through direct columns,
including predicates over computed projections. Insertable views also accept
the supported INSERT, REPLACE, and ODKU forms with required, repeated, exposed,
and privilege checks. A saved `ORDER BY` retains updateability, inherits through
direct nesting, and supplies the order for limited updates and deletes unless
the outer statement overrides it. `LOCAL` and `CASCADED CHECK OPTION` predicates
persist and compose through nested views.

[Subqueries in UPDATE and DELETE](torture/findings/2026-11-27-mutation-subquery-target.md)
now reject references that read the same physical table being written,
including through a nested or joined view. Ordinary derived and materialized
view reads remain available, as do reads of unwritten join components.
[Subqueries in saved view definitions](torture/findings/2026-11-27-saved-view-self-reads.md)
now distinguish catalog updateability and CHECK OPTION eligibility from
the individual UPDATE, DELETE, and INSERT decisions. A direct joined UPDATE
also checks the expressions of a merged read-side view against the physical
assignment targets. Saved joined-view writes preserve qualified and audited
bare correlations when a component is renamed, including through CTEs
with resolvable output columns. Saved `EXISTS` predicates discard their
outer `LIMIT` and `OFFSET`, preserving bounds on inner relations and set
branches. Joined DELETE checks target reads that remain in a merged
view's subqueries after semijoin resolution. Some nested view definition
cases and optimizer controls still differ.
[Unused top-level WITH declarations](torture/findings/2026-11-27-saved-view-self-reads.md#unused-top-level-ctes)
now leave saved views writable. The stored definition remains intact and
view analysis follows live dependencies through nested scopes.

Uncorrelated scalar projection subqueries can leave direct columns writable
while preventing insertion. Dependent projection subqueries refuse writes.
Eligible subqueries inside view predicates lower with the base-table write.
[Read-only derived and CTE sources](torture/findings/2026-10-17-derived-source-view-metadata.md)
now follow MySQL's permissive outer-view `IS_UPDATABLE` metadata, including a
recursive-only view that reports `YES` but still rejects UPDATE with 1288.
[CHECK OPTION eligibility](torture/findings/2026-11-27-saved-view-self-reads.md#check-option-over-read-only-sources)
also follows the outer view for direct projections and inner joins over read-only
sources.
[DELETE on merged join views](torture/findings/2026-11-27-saved-view-self-reads.md#delete-from-merged-join-views)
reports the join-view error when a physical table remains writable, including
when no projected column belongs to it.
[Nested TEMPTABLE views](torture/findings/2026-11-27-saved-view-self-reads.md#nested-temptable-views)
reject writes through outer layers. Execution, PREPARE, and EXPLAIN
agree on the audited target diagnostics, including assignment to a
materialized component of a mixed view.
[DELETE through computed-only projections](torture/findings/2026-11-27-saved-view-self-reads.md#delete-through-computed-projections)
locates physical rows in audited merged single-table views, including nested
layers and when the view is a target of a joined DELETE. UPDATE and INSERT
return different diagnostics for the same projections.
[EXPLAIN DELETE](torture/findings/2026-11-27-saved-view-self-reads.md#explain-delete-through-merged-views)
shows the base table and mutation index for audited standalone deletes through
merged views. Some JSON fields, subquery plans, and binding messages still differ.
[Audited `UNION DISTINCT` derived and CTE read sources](torture/findings/2026-11-04-union-distinct-updatable-view.md)
also precede a writable physical target in an inner joined view, including
duplicate elimination, ordered limited sources, one target write, and cascaded
CHECK OPTION rejection.
[A dependent `LATERAL` UNION read source](torture/findings/2026-11-04-lateral-union-updatable-view.md)
also precedes a writable physical target; duplicate elimination is local to
each lateral invocation, and the audited joined write changes the target once.

Direct physical inner-join views can update one component table per statement
and insert through explicit target columns into one insertable component.
This includes [audited `INSERT ... SET`, `INSERT IGNORE ... SET`, and ODKU
forms](torture/findings/2026-10-14-joined-view-insert-set-check-option.md);
an implicit-column `VALUES` insert still returns MySQL error 1394.
Writable join views also cover `CROSS JOIN`, `JOIN ... USING`, and `NATURAL JOIN`;
merged `USING` and natural columns bind to the left input when a view write
references them. An [ordered join view](torture/findings/2026-10-14-ordered-join-view.md)
retains MySQL's updatable metadata and explicit-column insertion through outer
layers, while UPDATE returns 1221 because its saved `ORDER BY` cannot be used
with the joined write.
Direct inner-join views with `WITH CHECK OPTION` validate inserted and updated
rows against the join and view predicate. Updates retain their originally
matched join partners; finding a different partner after a key change does not
satisfy the check. [Multiple derived-source partners](torture/findings/2026-10-15-duplicate-derived-join-view-check.md)
must each remain joined and satisfy `CHECK OPTION`, even though an ordinary
joined UPDATE writes the physical target once. Explicit-column INSERT checks
the audited resulting join rows, while `ON`-excluded rows do not participate;
an [isolated keyless-source order case](torture/findings/2026-11-04-joined-view-insert-check-order.md)
exposes an order-dependent MySQL INSERT decision without handler reads during
the INSERT, consistent with retained source record-buffer state. Fsdb retains
all-partner validation for this case. Outer
view layers inherit the restriction.
Mergeable component views and simple outer layers preserve the same behavior,
including inherited CHECK OPTION predicates, when the nested security identity
is unchanged.
[Duplicate-key writes through checked join views](torture/findings/2026-11-27-checked-join-upserts.md)
now accept no-op and valid changed rows. Changed duplicates retain the proposed
insert's partners. `INSERT IGNORE` warns and skips a failed check. The
source-buffer limitation for joins with several read-side rows still applies.
Mergeable [outer layers over an inner-join view](torture/findings/2026-10-14-layered-join-view-security.md) now also retain writable metadata
and authorize UPDATE at each definer or invoker boundary, including renamed
columns and column-level grants through three layers. Explicit-column INSERT
checks the corresponding layered grants; a missing grant invalidates the outer
view with MySQL's 1356 error in the audited cases.
[Layered views now distinguish missing join-key reads from invalid view
projections](torture/findings/2026-10-15-layered-view-grant-diagnostics.md):
direct views return 1356 for revoked intermediate or inner base grants, while
audited joined views return 1143 for the first denied join column and 1356
when only a projected column remains denied; an inner INVOKER view under an
outer DEFINER layer uses the outer definer's base grants. Broader grant
ordering across multi-source layers remains open.
MySQL also checks UPDATE on the first physical source of an updatable join
view, even when the assignment writes a later table. Fsdb now enforces this
for direct and layered views; the target-first control needs only SELECT on
its joined read source. A grant on any one leading-source column suffices.
The MySQL 8.4.11 oracle and regression cover a
source-first join and a dependent LATERAL UNION read source.
The three-source control also confirms that UPDATE on a second read source
does not replace the leading-source grant, and that SELECT alone suffices
for that later source once the leading grant is present.
[Aggregate-derived read sources in a layered writable join](torture/findings/2026-10-15-layered-derived-view-grants.md)
now report 1356 for revoked source grants before a physical target join-key
denial; a revoked target read alone still reports 1143. An audited
parenthesized inner-join operand containing a derived and physical source is
also writable and preserves their distinct 1356/1143 grant diagnostics.
Target-first and aggregate-derived-first dependent `LATERAL` sources under two
definers also remain writable. The latter reports 1356 for a revoked read on
either source and 1143 for a revoked writable-target read. Other derived,
lateral, and grouped grant paths remain unaudited.
Joined UPDATE also reaches a mergeable component view with a distinct definer.
The outer definer must retain access to the component view, while that view's
definer must retain SELECT on its base tables and UPDATE on the written target;
revoked grants invalidate the joined write as in MySQL 8.4
([oracle and regression](torture/findings/2026-10-14-nested-join-view-security.md)).
Renamed columns retain the component view's column identity for authorization,
including column-level grants when two aliases reach the same base column.
An [audited distinct-definer component CHECK OPTION](torture/findings/2026-10-14-joined-view-insert-set-check-option.md)
also rejects invalid joined UPDATE and `INSERT ... SET` rows with error 1369,
while allowing a valid insert.
[Explicit-column INSERT and INSERT SELECT](torture/findings/2026-10-14-nested-join-view-insert.md)
also reach a distinct-definer component in a joined view. The outer definer's
component INSERT grants are checked by exposed column, and the inner definer's
base-table INSERT grant remains necessary.
An [audited third definer layer](torture/findings/2026-10-14-deep-joined-view-insert.md)
also preserves the intermediate view's column grant: `INSERT(metric)` reaches
the base table, while writing an ungranted `id` fails with 1356. ODKU through
that layer follows MySQL's distinct intermediate UPDATE-grant validity rule
and resolves assignment references against the physical row. Renamed columns
are authorized using each intermediate view's exposed names.

An inner join may also use a nonmergeable aggregate or UNION view as a
read-only row source while updating another mergeable component; INSERT still
requires every component to be mergeable.
An explicit-column derived source, or an audited `SELECT *`/qualified-star
source over one relation, can supply read-only join rows while UPDATE writes a
physical component, including derived-first and three-source inner joins.
Invoker views still require read access to the derived source's tables.
Grouped derived-star sources now preserve their logical `USING`/natural
columns and allow an outer joined view to update its physical component
([MySQL oracle and regression](torture/findings/2026-10-14-grouped-derived-star-view.md)).
[Multiple leading read-only derived sources](torture/findings/2026-10-15-multiple-derived-join-view.md)
now also precede a writable physical target in audited inner-join views;
the moved target predicate is applied after all its source aliases are bound.
[Independent CTE sources](torture/findings/2026-10-15-cte-joined-view-writes.md)
now follow that path for audited aggregate, pass-through, and limited bodies,
including two leading CTEs, explicit CTE column names, and a CTE body joining
physical read sources. Repeated references to one CTE share a statement-local
rowset, including volatile projected values, while duplicate join matches
update the physical target once and retain CHECK OPTION and INSERT rules.
[Independent CTE bodies with nested read-only derived sources](torture/findings/2026-10-15-derived-cte-joined-view-writes.md)
also preserve writable target metadata and UPDATE behavior through audited
simple, grouped, and two-level derived bodies. Explicitly named CTE columns
now also expand audited `SELECT *`, qualified-star, and mixed-star projections
over independent physical or nested-derived read sources, including ordinary,
`USING`, and `NATURAL` joins with their merged-column order and ownership.
[Recursive and dependent CTE read sources](torture/findings/2026-10-16-recursive-cte-joined-view.md)
also leave a joined physical component updatable in 48 audited layouts,
including inferred and dependent-star column names, a parenthesized operand,
aggregate and repeated recursive sources, nested derived CTE bodies, and
direct dependent `LATERAL` and `JSON_TABLE` sources, including a nested
derived source, shared recursive CTE re-reads through nested derived and
expression subqueries, independent scalar and `EXISTS` subqueries, and
local CTE chains with plain or ordered/limited UNION bodies, including scalar
order subqueries that re-read the outer recursive CTE, plain or UNION derived
sources that read the outer binding without a direct outer reference,
including a dependent local CTE, and a source-free
local CTE shadowing the recursive name after earlier local CTEs re-read the
outer binding, and local recursive CTEs that either shadow or differ from the
outer binding inside a lateral body, including an earlier local CTE that
re-reads the outer binding before a recursive shadow takes effect; CHECK OPTION still
rejects invalid target rows. An audited
dependent-CTE UPDATE waits and rebases on its physical row under contention.
Broader recursive compositions, layered security, and
other concurrent write shapes remain open.
An [independent CTE followed by two natural-joined writable views](torture/findings/2026-11-05-cte-natural-two-view-write.md)
also matches MySQL for direct and parenthesized layouts, with a two-target
write that waits for independently held physical rows and rebases both changes.
Recursive-only views also report MySQL's audited `IS_UPDATABLE=YES` metadata
for direct, joined, and nested-derived CTE projections, while UPDATE still
returns 1288. Computed, distinct, and grouped *outer* projections report `NO`;
grouping or DISTINCT inside a nested derived source still reports `YES`.
An explicit TEMPTABLE algorithm reports `NO`, including through a direct outer
view, while MERGE and UNDEFINED retain the audited `YES` metadata.
[Audited `STRAIGHT_JOIN` edges](torture/findings/2026-10-15-multiple-derived-straight-view.md)
between those derived sources or at the physical target retain the same
writable metadata and target-predicate filtering.
[Derived-first `USING` chains](torture/findings/2026-10-15-derived-using-view.md)
also retain writable metadata and update a physical target, including a merged
key projection; multiple leading derived sources now preserve the original
left operand of each `USING` key even when the chain merges different keys.
[Derived-first `NATURAL JOIN` views](torture/findings/2026-10-15-derived-natural-view.md)
also update a physical target; moved joins retain the original shared-column
ownership even when the target has another same-named column.
An [audited composition of aggregate derived sources and merged `NATURAL`
keys, or a leading `JSON_TABLE` joined with `USING`](torture/findings/2026-10-15-composed-join-view-writes.md)
also preserves updateability and `CHECK OPTION` rejection while refusing
joined-view INSERT and DELETE with MySQL's audited errors.
An aggregate derived source feeding a dependent `JSON_TABLE` before a physical
target also retains those write and rejection rules in the same oracle matrix,
including when the dependent read-only pair forms a parenthesized join operand.
[Target-first joins with a dependent lateral source](torture/findings/2026-10-15-lateral-join-view.md)
also update the physical component and enforce invoker read grants on the
lateral source. [Audited lateral sources before the physical target](torture/findings/2026-10-15-lateral-before-target-view.md)
also preserve writable metadata and target identity through a two-source
dependency chain. [Aggregate-derived sources followed by one or two dependent
`LATERAL` projections](torture/findings/2026-10-15-composed-join-view-writes.md#aggregate-source-followed-by-dependent-lateral-sources)
also retain writable metadata, target identity, and CHECK OPTION behavior
when the physical target is last. A [two-layer lateral/aggregate checked view](torture/findings/2026-10-15-composed-join-view-writes.md#layered-lateral-and-aggregate-checks)
also updates a renamed target and enforces both CASCADED predicates.
[JSON_TABLE joined views](torture/findings/2026-10-15-json-table-joined-view.md)
also update a physical component when the table function follows or precedes
it, including dependent table-function chains; JSON_TABLE columns remain
read-only. An [independent `LATERAL` first source](torture/findings/2026-10-15-composed-join-view-writes.md#independent-lateral-source-first)
also precedes a writable target, directly or through a dependent `JSON_TABLE`.
[Two dependent `JSON_TABLE` sources under distinct definer layers](torture/findings/2026-10-15-layered-json-chain-view-grants.md)
retain writable metadata and target identity with the physical target either
last or between the functions, including MySQL's 1143 join-key and 1356
write-grant denials. Broader join-source reorderings and layered
authorization for those chains remain open. [Native MySQL 8.4.11 reports
audited left- and right-outer-join views as non-updatable](torture/findings/2026-10-15-outer-join-view-updateability.md),
even when the projection exposes only columns from the preserved side.
[Grouped derived sources with a HAVING aggregate whose argument shares an
output alias](torture/findings/2026-10-16-having-aggregate-shadow-view.md)
now retain MySQL's source-column binding, view rows, and physical-target
UPDATE behavior.

Multi-component writes, standalone outer-join view writes, and join-view
DELETE/REPLACE are refused with MySQL-compatible errors for the audited
shapes. A [joined UPDATE can still change one component](torture/findings/2026-12-15-fulltext-outer-joins.md#updating-an-outer-join-view)
of a LEFT or RIGHT JOIN view that reports `IS_UPDATABLE=NO`. This covers
`ON`, `USING` and `NATURAL` joins. The [merged key belongs to the preserved
input](torture/findings/2026-12-15-joined-outer-view-keys.md#which-column-is-writable),
including through a renamed projection. A read-only key stays read-only.
An inner join to another table can make the enclosing view updatable.
An enclosing outer join retains unmatched rows when the nested view filters
its own input.
For [updates that read a third table](torture/findings/2026-12-16-outer-view-locks.md#one-lookup-per-driver-row),
the audited primary-key lookups use the values visible after a lock wait.
A [change to the driving key](torture/findings/2026-12-16-outer-view-prefixes.md#when-the-driving-key-moves)
can make the same statement wait for a second writer on the optional input.

An UPDATE that targets a single-table updatable view as its
first joined mutation source rewrites to its base table and waits on the physical
row under contention; renamed exposed columns and CHECK OPTION match the
[MySQL oracle](torture/findings/2026-10-15-joined-view-mutation-source.md).
Audited [inner joined views used as the first source of another joined
mutation](torture/findings/2026-10-15-nested-joined-view-mutation-source.md)
also update the physical target with either internal source order, retain
CHECK OPTION, and wait under contention. The [nested mutation oracle](torture/scripts/joined-view-nested-mutation-oracle.py)
also covers a writable view in the second or third position of an inner UPDATE
join; its physical row is claimed before the statement, and outer-table read
grants still apply. Uniquely owned bare view-target assignments also work;
ambiguous bare columns return 1052. [Audited two-target UPDATEs](torture/findings/2026-10-15-nested-joined-view-mutation-source.md#a-physical-target-beside-the-writable-view)
write a separate physical join source beside the view, wait and rebase under
contention, enforce CHECK OPTION atomically, and keep caller and layered
definer grants separate; a bare assignment to a uniquely exposed outer column
also resolves to that physical source, even if a hidden view base column shares
its name. Audited two-source LEFT/RIGHT joins also update the view and the
preserving physical table together: a missing or filtered-out nullable view
row leaves that target untouched while the preserving row can still change;
view predicates remain in the join condition and CHECK OPTION rolls back an
invalid two-target write. Audited three-source outer chains preserve the
first target when an intermediate row is absent and reject CHECK OPTION
changes atomically. A later right-preserving joined view also stays writable
after a preceding LEFT JOIN, including when its companion row is absent.
An audited fourth physical source after that view can be optional under
`LEFT JOIN`, or preserve its own row under `RIGHT JOIN` when the view is absent;
both retain MySQL's matched-target affected counts. A [fifth right-preserving
physical source](torture/findings/2026-10-15-nested-joined-view-mutation-source.md)
also keeps the view and optional targets writable when matched, or updates
itself alone without a view match. A fully matched five-source chain also
rejects a `CASCADED CHECK OPTION` violation atomically across all four
physical targets; the three combinations with missing optional targets
likewise preserve every present row.
[Contended writes across the view and outer physical targets](torture/findings/2026-10-15-nested-joined-view-mutation-source.md#contended-multi-target-outer-writes)
now claim every assigned table before rebasing the audited four- and
five-source outer joins.
The [six-source two-view LEFT JOIN audit](torture/findings/2026-10-18-two-joined-view-outer-writes.md)
also matches MySQL when both views, only the first view, or only the second
view supplies a writable row and covers held-row waits and rebases on either
physical view target, both held by one transaction, or each held by a
different transaction. Other wider outer-join trees,
multi-target shapes, and broader security-layer combinations remain open.
[A parenthesized first outer-join operand](torture/findings/2026-10-18-two-joined-view-outer-writes.md#parenthesized-outer-join-source)
now reaches two writable joined views with MySQL-matched affected rows on
matched and one-sided rows.
[Audited grouped right operands containing the second writable view](torture/findings/2026-10-18-two-joined-view-outer-writes.md#grouped-right-operand-with-a-writable-view)
now preserve the outer-join association and update both physical targets,
including groups with an independent derived read source or a group-local
`JSON_TABLE` input or a group-local `LATERAL` projection with at most one
local read table;
[grouped `USING` joins](torture/findings/2026-10-18-two-joined-view-outer-writes.md#grouped-using-joins)
also update both physical targets under LEFT/RIGHT joins, preserve bare merged
keys, and wait for two independently held rows. Broader nested trees remain open.
[Two writable joined views](torture/findings/2026-10-15-nested-joined-view-mutation-source.md#two-writable-views-with-shared-internal-aliases)
now update both physical targets even when their read-side internal table
aliases, writable physical target aliases, or independent derived read-source
aliases match; [dependent `LATERAL` and `JSON_TABLE` read aliases](torture/findings/2026-10-15-nested-joined-view-mutation-source.md#two-writable-views-with-shared-internal-aliases)
also remain scoped across both writable views in audited two-target UPDATEs.
The [joined-view source oracle](torture/findings/2026-10-18-two-joined-view-outer-writes.md)
now also matches MySQL for 76 UPDATE cases, including LEFT/RIGHT joins with matched or
missing view rows, shared internal aliases, grouped lateral read sources,
atomic `CHECK OPTION` rejection, a
[three-view grouped-source case](torture/findings/2026-10-18-two-joined-view-outer-writes.md#third-writable-view-after-a-grouped-source),
and 53 contended rebases, including a three-target write whose physical
rows are held by separate transactions and one-sided two-target writes
held by independent owners. The
[two-view NATURAL JOIN follow-up](torture/findings/2026-11-05-two-view-natural-rebase.md)
claims both physical targets for uniquely owned bare assignments before a
contended rebase, including a CTE read source ahead of both views and dependent
`LATERAL` or `JSON_TABLE` sources between them. Joined updates
also handle an [independent recursive CTE before both writable views](torture/findings/2026-11-05-cte-natural-two-view-write.md#recursive-cte-follow-up)
under NATURAL JOIN, including two independently held physical rows. They
now claim every assigned writable view's physical target before taking their
transaction snapshot, including a right-only row that previously failed
COMMIT with 1205 after the holder released its lock.
When only a later view owns a uniquely named bare assignment, the source
rewrite now brings it first instead of treating it as a base table (1146).
The same rewrite applies when the first source is an unassigned aggregate
view, while preserving CTE name shadowing.
It also crosses an independent aggregate or unassigned writable inner-joined
view before a later assigned view, including an aggregate-first two-target
outer UPDATE. A CTE-first update also reaches a later assigned view: source
reordering runs before the mutation wrapper removes CTE declarations, and
later passes recognize the active CTE binding while reaching a second assigned
view. Both physical targets wait and rebase under contention. Audited CTE-first
outer joins preserve missing view rows and a second-view-only assignment.
Dependent `LATERAL` and `JSON_TABLE` sources between two writable views now
retain references to the first view's exposed columns during expansion; a
local lateral alias with the same name still shadows the outer view.
Grouped derived aliases and dependent `LATERAL` aliases now also stay scoped
across both writable views, including an atomic CHECK OPTION rejection and a
contended two-target rebase. A grouped derived table can also lead an UPDATE
before an inner-joined writable view, followed by a grouped or scalar LATERAL
source and a second writable view under INNER or LEFT JOIN. The leading derived
source also works under LEFT and RIGHT joins to the first view, including a
missing optional row and a later second writable view under LEFT JOIN; two
such two-target updates also match MySQL while waiting and rebasing. Broader
grouped dependency trees remain unaudited.
`LOAD DATA` into an inner-join view is also refused with MySQL error 1288
before a local upload or server-side file read; ordinary inserts remain
available through their supported forms.

View projections appear in I_S.COLUMNS, DESCRIBE, SHOW COLUMNS, and SHOW TABLE
STATUS. SHOW CREATE VIEW reports the algorithm, host-qualified definer,
security mode, explicit column list, and check option. Metadata is derived
from the saved query without evaluating it.

Direct single-table projections with a static predicate merge into the outer
SELECT so physical equality, range, and ordered-limit paths remain available;
other view shapes materialize once per statement.

**Triggers.** Multiple `BEFORE` and `AFTER` triggers run in declared
`FOLLOWS`/`PRECEDES` order for INSERT, UPDATE, and DELETE. Bodies can use OLD and
NEW row images, `SET NEW`, DML, local declarations, branches, labeled loops,
condition handling, and nested procedure calls with typed output targets.

Single- and multi-table writes fire row triggers atomically. Error 1442 protects
every target and joined table in the invoking statement. Each fire uses the
definer's privileges and restores the creation-time SQL mode, client charset,
and connection collation. Definitions follow their table lifecycle and appear
in `SHOW TRIGGERS` and `I_S.TRIGGERS`.

Generated row-image columns and illegal OLD/NEW images are rejected when the
trigger is created.

| Gap | MySQL 8.4 | fsdb | Impact | Class |
|---|---|---|---|---|
| Updatable-view breadth | MySQL decides which projected columns remain writable through nested views and checks each definer's permissions | Joined updates and explicit-column inserts can reach one mergeable component. Audited cases include `INSERT ... SELECT`, `INSERT ... SET`, `IGNORE`, ODKU, `CHECK OPTION`, renamed grants and inherited or overridden `ORDER BY`. See [checked layers](torture/findings/2026-10-17-checked-layered-join-view.md), [joined sources](torture/findings/2026-10-17-nested-joined-view-source.md), [window CTEs with merged keys](torture/findings/2026-11-08-window-cte-nested-view-write.md), [recursive and dependent CTEs](torture/findings/2026-10-16-recursive-cte-joined-view.md) and [outer joins](torture/findings/2026-12-15-joined-outer-view-keys.md). Read-only inputs can include aggregates, unions, `JSON_TABLE` and `LATERAL`. Additional source orders, security contexts, CTE combinations and expression shapes remain open | medium | subset |
| View algorithm strategy | MERGE and TEMPTABLE select distinct execution strategies | declarations and ALTER retain the effective algorithm, incompatible MERGE shapes become UNDEFINED with warning 1354, and TEMPTABLE views are non-updatable; audited [writes that assign user variables](torture/findings/2026-11-26-view-merge-variable-assignments.md) honor the statement-local merge decision and reject materialized targets before taking base-row locks in ordinary transactions; general read-time planning and per-occurrence hints for repeated view references stay open | low | divergence |

[DISTINCT and windowed derived read sources](torture/findings/2026-11-06-distinct-window-joined-view.md)
can precede a writable physical target in an inner joined view. The
audited UPDATE changes that target once, and cascaded CHECK OPTION
rejection is atomic in both fsdb and MySQL 8.4.11.

[Duplicate-key writes through nested single-table views](torture/findings/2026-11-27-nested-view-duplicate-writes.md)
distinguish an upsert from a replacement delete. Upserts may update a
hidden conflict and check changed rows after coercion. REPLACE
returns 3059 for a hidden conflict and rolls back the statement.
Prepared duplicate-key assignments bind `VALUES(column)` to the
view's exposed columns.
[`INSERT IGNORE` through a checked view](torture/findings/2026-11-27-ignored-upsert-view-checks.md)
skips failed candidate and duplicate-update checks with warning 1369
in audited batches. Checked upserts defer allocation until a candidate
passes CHECK OPTION and retain reserved IDs across WAL recovery.
[VALUES batches](torture/findings/2026-11-27-checked-upsert-auto-ids.md)
use the row count for the first reservation. [INSERT SELECT batches](torture/findings/2026-11-27-checked-upsert-select-auto-ids.md)
reserve IDs in growing intervals. [Generated candidate ID reuse](torture/findings/2026-11-27-checked-upsert-reused-auto-ids.md)
matches the audited secondary-key duplicate updates and checks whether
an explicit assignment uses the generated ID or another reserved ID.
[Windowed `NATURAL JOIN` read sources](torture/findings/2026-11-06-window-natural-joined-view.md)
also leave the physical target writable with either source order or a CTE
input; duplicate joined rows still update that target once.
A [dependent window-then-DISTINCT CTE chain](torture/findings/2026-11-06-dependent-window-distinct-cte-view.md)
also remains a read source beside the writable physical target; its
inferred CTE outputs and binding scope now survive the view rewrite.
Repeated references to that dependent CTE, including an upstream
`RAND()` projection joined on its generated value, retain one source
rowset and one physical-target update in the audited MySQL and fsdb cases.
An UPDATE through the same window-then-DISTINCT joined view also waits
for a concurrent writer of its physical target, then rebases its increment
after the first transaction commits in both fsdb and MySQL 8.4.11.
[Dependent UNION CTE chains](torture/findings/2026-11-06-dependent-union-cte-view.md)
also retain a writable joined target when both UNION branches read an
earlier windowed or recursive CTE, including an ordered and limited UNION
body. The audited rows, metadata, single target update, CHECK OPTION, and
INSERT/DELETE refusals agree with MySQL 8.4.11.
A [chained `EXCEPT`/`INTERSECT` CTE read side](torture/findings/2026-11-06-set-operation-joined-view.md)
also leaves its joined physical target writable. The audited rows,
`IS_UPDATABLE`, UPDATE, and cascaded CHECK OPTION agree with MySQL 8.4.11;
the [`EXCEPT ALL`/`INTERSECT ALL` multiset follow-up](torture/findings/2026-11-06-set-operation-joined-view.md#multiset-follow-up)
also preserves duplicate read rows while updating the physical target once.
Other set-operation compositions and layered security contexts remain open.

[Multi-table DELETE with a joined view](torture/findings/2026-11-25-joined-delete-view-targets.md)
now requires SELECT on the view when it serves as a read source. Naming a
join view as a delete target returns 1395, and naming a read-only view
returns 1288. A leading CTE now remains bound, including when it shadows
a stored relation. [Target binding](torture/findings/2026-11-26-joined-delete-binding.md)
now rejects invalid targets before binding the outer `ON`, `USING`, and
WHERE clauses, while preserving earlier source errors.
[Mergeable single-table view targets](torture/findings/2026-11-25-joined-delete-view-targets.md#writable-target-follow-up)
now carry physical row identity through nested projections, computed
columns, and multiple targets. The audited delete waits for a competing
base-row writer and rechecks view visibility after the wait. A view layer
now retains its [physical ngram index scores](torture/findings/2026-11-25-joined-delete-view-targets.md#indexed-match-follow-up)
through joined DELETE, including when an outer view filters a projected
score. A [bound integer primary key](torture/findings/2026-11-25-joined-delete-view-targets.md#primary-key-locking-follow-up)
now avoids locking disjoint base rows. The audited cases cover a literal on
the view column and an equality propagated from its joined table. Missing
keys still claim existing rows to wait for primary-key moves.
[Joined DELETE across a temporary shadow](torture/findings/2026-11-26-joined-delete-binding.md#temporary-shadow-follow-up)
now preserves the permanent view target and the session's temporary target
as separate tables, including when both contain the same key. The audited
cases cover statement failure, transaction rollback, and rechecking view
visibility after a lock wait. [Joined UPDATE across a temporary shadow](torture/findings/2026-11-26-joined-update-shadow.md)
now carries the permanent binding through multiple writable views,
correlated view predicates, and indexed ngram MATCH. [Mixed joined writes](torture/findings/2026-11-26-joined-update-shadow.md#primary-key-locking-follow-up)
can lock just the permanent row when integer equalities identify its
complete primary key. Missing and unproven keys still use broader claims.
[INSERT and REPLACE through a view whose base table is shadowed](torture/findings/2026-11-27-ordered-secondary-locking.md#inserting-through-a-shadowed-view-target)
write to the permanent base table while evaluating caller expressions
and SELECT sources against the session's visible tables.
[Joined DELETE with a leading derived source](torture/findings/2026-11-26-joined-delete-binding.md#leading-derived-sources)
supports both target-list forms, grouped and outer joins to writable
views, CTE-backed sources, and prepared execution.
[Standalone view UPDATE](torture/findings/2026-11-26-joined-update-shadow.md#standalone-update-follow-up)
now resolves qualified and unqualified outer references from caller
subqueries against the view's output columns. The audited prepared writes
still target the permanent table. [Caller subqueries in joined UPDATE](torture/findings/2026-11-26-joined-update-shadow.md#caller-subqueries-in-joined-update)
also see the other joined sources and the audited USING and NATURAL
merged columns. [Correlations through merged columns in SELECT and joined writes](torture/findings/2026-11-26-joined-delete-binding.md#correlated-merged-columns)
also work in the audited USING and NATURAL cases, including a later ON
clause and right-side keys without a left match. Reopening one temporary table
can diverge from MySQL's error 1137. DROP TEMPORARY TABLE
can also fail when a permanent foreign key references the same name.

A [UNION ALL derived source before a writable joined component](torture/findings/2026-11-04-union-derived-updatable-view.md)
now has a native MySQL contract and fsdb regression: duplicate derived rows
update the physical target once, and a cascaded check rejects a value that
fails for any joined row.
An [independent UNION ALL CTE before that component](torture/findings/2026-11-04-union-cte-updatable-view.md)
now has the same audited metadata, single-update, and CHECK OPTION behavior.
Ordered and limited UNION bodies, including OFFSET and explicit output-column
renaming, are covered. Duplicate first-branch names with an explicit CTE
column list work without internal ORDER BY; with positional internal ORDER BY,
writable metadata and UPDATE error 1052 match MySQL. Expression ordering such
as `ORDER BY 1+0`, and a positional order on a distinct third output, remain
writable. Other CTE compositions remain open.

## 10. Stored routines, events, schedulers

The implemented routine and event boundary is summarized in the
[compatibility guide](docs/compatibility.md#stored-routines-and-events).
In stored programs, user-variable SET supports local expressions, sequential
assignments, and CONTINUE handler resumption; assignments remain visible to callers after
nested calls and errors ([oracle](torture/findings/2026-10-07-stored-function-set.md)).
ALTER PROCEDURE/FUNCTION retain comments, security and data-access characteristics,
alteration metadata, and persisted definitions. Current routine diagnostics and
connection-local timeout-hint loading warnings follow the audited native lifecycle
([oracle](torture/findings/2026-10-08-select-timeout.md#audited-routine-lifecycle-and-alter-support)).

[Audited stored-function writes during UPDATE](torture/findings/2026-10-09-routine-update-writes.md)
share the invoking statement's snapshot. Assignment, WHERE, and JOIN calls
retain their writes on success and roll them back on statement failure.
COMMIT, ROLLBACK, isolation-level visibility, and durable recovery are covered.
No additional confirmed gaps are currently recorded for this area.

## 11. Full-text search

Natural-language, boolean, and query-expansion modes use MySQL 8.4's
TF × IDF² scoring and built-in stopword list. Terms in every document
receive a small positive weight. Terms missing from even one document
can score lower. Word stopwords are filtered when indexing. Ordinary queries can still
match surviving collation-equivalent or historical postings
([oracle evidence](torture/findings/2026-10-07-fulltext-word-stopword-postings.md)). Boolean syntax covers
`+ - > < ~ word* "phrases" @N proximity ()` with depth cap; [unbalanced
word-parser groups](torture/findings/2026-10-17-word-boolean-group-syntax.md)
raise MySQL error 1064 while ngram groups return no matches; blind
relevance-feedback expansion and bare WHERE-MATCH relevance ordering are also
supported.

FULLTEXT DDL, introspection, column validation, and indexed-column collation
semantics share immutable term-frequency and position postings. Nonbinary
full-text tokens fold case, including under case-sensitive collations, while
retaining the indexed collation's accent sensitivity
([oracle](torture/findings/2026-10-07-fulltext-case-folding.md)). DML maintains
the postings incrementally, while recovery rebuilds them once. Direct
WHERE-MATCH candidates stream by stable row identity.

Flat boolean word expressions score directly from exact or prefix postings.
Required terms begin with the smallest posting; optional, excluded, raised,
lowered, and soft terms probe a smaller upstream candidate set or accumulate
only touched rows. Phrase and proximity conditions intersect their word
postings, retain per-word relevance, and check candidate documents with
ordered matching or a linear sliding window.

Natural-language word queries preserve quoted phrases within each indexed
column, including internal short words and stopwords. Mixed terms and phrases
are alternatives; repeated query words retain MySQL's relevance calculation.
Query expansion preserves phrase conditions while adding seed terms
([oracle evidence](torture/findings/2026-10-07-fulltext-natural-phrases.md)). Binary exact
phrases retain case-sensitive candidate postings and verify lowercased
document text at original anchor positions; single-token and proximity
queries retain their distinct lookup rules
([oracle](torture/findings/2026-10-07-fulltext-case-folding.md#binary-phrase-verification)).

The grouped evaluator begins with the smallest required child and probes the
other required children; without one, only positive children seed candidates.
Bounded AND/OR predicate trees intersect or union MATCH candidates before
residual evaluation.

Single-table reads and writes intersect compatible equality, indexed `IN`,
range, and spatial candidates before scoring. Inner joins also propagate compatible
bounds through equality chains without shrinking the relevance corpus. Multi-table
UPDATE/DELETE score each physical source before evaluating joins, predicates,
and assignments.
[Boolean exclusion terms](torture/findings/2026-10-17-negative-fulltext-candidates.md)
now skip posting traversal when no positive term or candidate can match,
including the repeated CJK ngram path; mixed-term exclusions scan the smaller
of their posting and matched rows.

| Gap | MySQL 8.4 | fsdb | Impact | Class |
|---|---|---|---|---|
| MATCH planning | full-text access can interact with other access paths | Equality, indexed `IN`, range and spatial bounds can restrict scoring. A qualified inner join with an exact unique probe can follow relevance order from either side. [Inner and cross joins](torture/findings/2026-10-07-fulltext-join-bounds.md) and [eligible outer joins](torture/findings/2026-12-15-fulltext-outer-joins.md) propagate [bounded alternatives](torture/findings/2026-12-16-fulltext-correlated-keys.md#alternative-join-keys) and [correlated equality, IN and BETWEEN conditions](torture/findings/2026-12-16-fulltext-correlated-keys.md#correlated-join-keys). Mixed comparison domains and unbounded alternatives can still require the full index. | medium (scale) | divergence |
| Dependent full-text searches | a dependent full-text index scan with a one-row limit can skip hits on repeated outer keys | Fsdb evaluates each key independently. [Repeated probes](torture/findings/2026-12-16-fulltext-correlated-keys.md#remaining-difference-with-dependent-searches) can differ for `EXISTS` and unordered `LIMIT 1`. Counts and ordered lookups agree on the fixture. | medium | divergence |
| Transaction relevance | MySQL uses an approximate global table-row estimate for ranking | visibility cases agree; fsdb uses the committed corpus count rather than estimates that remain changed after rollback until ANALYZE ([controlled oracle](torture/findings/2026-10-07-fulltext-transaction-visibility.md#relevance-and-implementation-boundary)); follows the deliberate statistics policy in section 16 | high (relevance correctness) | deliberate divergence |
| CJK | ngram and mecab parsers, WITH PARSER clause | ngram DDL, search modes, stopword and phrase boundaries, mutation, startup token sizes, and preserved postings across WAL/snapshot recovery are implemented; common metadata-only MODIFY/CHANGE column definitions also preserve historical postings ([recovery oracle](torture/findings/2026-10-07-ngram-startup-sizing.md)); [multi-column searches and relevance at startup sizes 1–10](torture/findings/2026-10-07-ngram-fulltext.md) match the audited default-collation MySQL corpus, including Unicode formatting and zero-width controls, combining-mark boundaries, decomposed and voiced kana, width and script variants, compatibility ideographs, ideographic variation selectors, CJK punctuation presentation forms, and numeric symbols, within score tolerance; [legacy `utf8mb4_unicode_ci` punctuation](torture/findings/2026-10-15-legacy-ngram-punctuation.md), [enclosed CJK forms](torture/findings/2026-10-17-enclosed-cjk-legacy-ngram.md), and [U+2100–U+21FF letterlike symbols](torture/findings/2026-10-17-letterlike-legacy-ngram.md), and [U+3000–U+31FF kana and Bopomofo forms](torture/findings/2026-10-17-kana-extension-legacy-ngram.md) match their audited MySQL ngram and equality cases; [later compatibility ideographs and sampled supplementary scalars](torture/findings/2026-10-17-compatibility-ideograph-audit.md) now match their audited native-MySQL cases; the pinned MySQL 8.4.11 build has no MeCab plugin and rejects `WITH PARSER mecab` with error 1128, which fsdb matches; exact legacy weight bytes, broader legacy-collation behavior, and MeCab on plugin-enabled servers remain open | medium (for CJK) | partial |

[Embedded NUL in UTF-8 full-text queries](torture/findings/2026-11-26-fulltext-nul-query.md)
now follows MySQL's collation-specific input boundary in natural language,
Boolean mode, and query expansion. [Boolean exact ngrams and wildcard
prefixes that share a collation key](torture/findings/2026-11-26-ngram-shared-relevance.md)
now share relevance. All 8,787 searches in the audited bigram corpus
match MySQL across the binary, UCA 9.0, and UCA 5.2 test collations.

[Ngram stopword filtering during writes](torture/findings/2026-11-27-ngram-stopword-first-spelling.md)
now checks the first collation-equivalent spelling for each document
posting. Bulk index builds filter individual occurrences. Snapshots
preserve the rule used by each document. [Bulk full-text builds](torture/findings/2026-11-27-fulltext-bulk-spelling.md)
check the original spelling against stopwords and store lowercase postings
for both parsers, including under binary collations. Phrase anchors use
retained posting positions and query expansion reads the document spelling.
[Dotted and dotless I in both legacy general collations](torture/findings/2026-11-27-fulltext-bulk-spelling.md#dotted-and-dotless-i)
now share a full-text posting key. Recovery syncs historical cache streams
when their keys merge. [Default-parser Boolean wildcard relevance](torture/findings/2026-11-27-fulltext-bulk-spelling.md#boolean-wildcard-relevance)
now counts matching word postings and uses the first visited posting's
frequency for each row, including write-cache order. Repeated exact
and wildcard visits to the same key share one relevance contribution.
Soft wildcard terms only adjust rows already selected within their
group. [Parenthesized word queries](torture/findings/2026-11-27-fulltext-bulk-spelling.md#parenthesized-word-queries)
respect the default parser's visitation order, including required
terms and exclusions before a group and posting bounds that carry between
groups. [Case-sensitive Unicode 9.0 wildcards](torture/findings/2026-11-27-fulltext-bulk-spelling.md#case-sensitive-unicode-90-prefixes)
use MySQL's three weight levels in the cache and flushed cursors for
both parsers, including audited mixed-width postings. Broader collation
and index-history cases remain open.

[Exact legacy `WEIGHT_STRING` bytes](torture/findings/2026-11-04-extension-a-exact-weights.md#implicit-ideograph-encoder-follow-up)
now match all 137,910 adjacent-pair oracle cases across Extension A and the
unified-ideograph range under five `utf8mb3`/`utf8mb4` collations. Printable
ASCII alone and mixed with a BMP ideograph also matches all 95
oracle cases in each of those five collations, including tested ASCII pairing,
`AS CHAR` truncation, and padding. The Unicode collations use MySQL's UCA 4.0
and 5.2 ASCII primary weights. [Audited supplementary unified ideograph
weights](torture/findings/2026-11-04-extension-a-exact-weights.md#supplementary-unified-ideographs)
now match the three `utf8mb4` legacy collations: UCA 4.0 and general use
replacement weights, while UCA 5.2 uses implicit weights. [All 544
supplementary compatibility ideographs](torture/findings/2026-11-04-extension-a-exact-weights.md#supplementary-compatibility-ideographs)
also match under those collations. [All 512 BMP compatibility ideographs](torture/findings/2026-11-04-extension-a-exact-weights.md#bmp-compatibility-ideographs)
now match under all five audited collations. [Supplementary compatibility
forms wrapped with ASCII or Han](torture/findings/2026-11-04-extension-a-exact-weights.md#mixed-supplementary-compatibility-strings)
also match equality and exact weights under all three legacy `utf8mb4`
collations. Other mixed text and exact legacy weights remain open.

The [remaining supplementary compatibility-ideograph block](torture/findings/2026-10-17-compatibility-ideograph-audit.md)
also matches 1,716 native-MySQL ngram searches at each of startup sizes 1–10.
An [Extension A U+3500–U+35FF audit](torture/findings/2026-10-21-extension-a-ngram-audit.md)
matches 15,360 two-column searches across five collations at ngram sizes 1
and 2, including membership and relevance. The [next U+3600–U+36FF block](torture/findings/2026-10-21-extension-a-3600-ngram-audit.md)
matches 39,936 searches across those collations and audited token sizes; a
combined U+3400–U+36FF corpus adds 18,432 matching searches at sizes 1 and 2
under `utf8mb4_general_ci` and `utf8mb4_unicode_ci`. Other Extension A blocks
and exact legacy weight bytes remain unaudited.
The [U+3700–U+37FF follow-up](torture/findings/2026-10-21-extension-a-3700-ngram-audit.md)
matches another 39,936 searches across the same five collations and token
sizes. A combined U+3400–U+37FF index matches 24,576 searches at sizes 1–2
under general and legacy Unicode collations; later Extension A blocks and
exact weight bytes remain open.
The [U+3800–U+38FF follow-up](torture/findings/2026-11-04-extension-a-3800-ngram-audit.md)
matches 39,936 standalone searches across five collations and audited token
sizes, plus 15,360 searches on a combined U+3400–U+38FF index under legacy
Unicode collation at sizes 1–2. Later Extension A blocks, cross-form
equivalences, exact weight bytes, and MeCab remain open.
The [U+3900–U+39FF follow-up](torture/findings/2026-11-04-extension-a-3900-ngram-audit.md)
matches 39,936 standalone searches across five collations and audited token
sizes, plus 18,432 searches on a combined U+3400–U+39FF index under legacy
Unicode collation at sizes 1–2. Later Extension A blocks, cross-form
equivalences, exact weight bytes, and MeCab remain open.
The [U+3A00–U+3AFF follow-up](torture/findings/2026-11-04-extension-a-3a00-ngram-audit.md)
matches 39,936 standalone searches across five collations and audited token
sizes, plus 21,504 searches on a combined U+3400–U+3AFF index under legacy
Unicode collation at sizes 1–2. Later Extension A blocks, cross-form
equivalences, exact weight bytes, and MeCab remain open.
The [U+3B00–U+3BFF follow-up](torture/findings/2026-11-04-extension-a-3b00-ngram-audit.md)
matches 39,936 standalone searches across five collations and audited token
sizes, plus 24,576 searches on a combined U+3400–U+3BFF index under legacy
Unicode collation at sizes 1–2. Later Extension A blocks, cross-form
equivalences, exact weight bytes, and MeCab remain open.
The [U+3C00–U+3CFF follow-up](torture/findings/2026-11-05-extension-a-3c00-ngram-audit.md)
matches 39,936 standalone searches across the same five collations and token
sizes, plus 27,648 searches on a combined U+3400–U+3CFF index under legacy
Unicode collation at sizes 1–2. Later blocks, cross-form equivalences, and
MeCab remain open; exact legacy ideograph weight bytes are covered separately
above.
The [U+3D00–U+3DFF follow-up](torture/findings/2026-11-05-extension-a-3d00-ngram-audit.md)
matches 39,936 standalone searches across the same five collations and token
sizes, plus 30,720 searches on a combined U+3400–U+3DFF index under legacy
Unicode collation at sizes 1–2. Later blocks and other cross-form equivalences
remain open.
The [U+3E00–U+3EFF follow-up](torture/findings/2026-11-05-extension-a-3e00-ngram-audit.md)
matches 39,936 standalone searches across the same five collations and token
sizes, plus 33,792 searches on a combined U+3400–U+3EFF index under legacy
Unicode collation at sizes 1–2. Later blocks and other cross-form equivalences
remain open.
The [U+3F00–U+3FFF follow-up](torture/findings/2026-11-05-extension-a-3f00-ngram-audit.md)
matches 39,936 standalone searches across the same five collations and token
sizes, plus 36,864 searches on a combined U+3400–U+3FFF index under legacy
Unicode collation at sizes 1–2. Later blocks and other cross-form equivalences
remain open.
The [U+4000–U+40FF follow-up](torture/findings/2026-11-05-extension-a-4000-ngram-audit.md)
matches 39,936 standalone searches across the same five collations and token
sizes, plus 39,936 searches on a combined U+3400–U+40FF index under legacy
Unicode collation at sizes 1–2. Later blocks and other cross-form equivalences
remain open.
The [U+4100–U+41FF follow-up](torture/findings/2026-11-05-extension-a-4100-ngram-audit.md)
matches another 39,936 standalone searches across the five collations and
audited token sizes, plus 3,072 targeted searches for the new block on a
combined U+3400–U+41FF index. Broader combined-range and exact-weight
behavior remain open.
The [U+4200–U+42FF follow-up](torture/findings/2026-11-05-extension-a-4200-ngram-audit.md)
matches another 39,936 standalone searches across the same collations and
token sizes, plus 3,072 targeted searches on a combined U+3400–U+42FF index.
Later blocks, broader combined-range behavior, and cross-form equivalences
remain open.
The [U+4300–U+43FF follow-up](torture/findings/2026-11-05-extension-a-4300-ngram-audit.md)
matches 39,936 standalone searches across the same collations and token sizes,
plus 3,072 targeted searches on a combined U+3400–U+43FF index.
The [U+4400–U+44FF follow-up](torture/findings/2026-11-05-extension-a-4400-ngram-audit.md)
matches another 39,936 standalone searches across the same collations and
token sizes, plus 3,072 targeted searches on a combined U+3400–U+44FF index.
The [U+4500–U+45FF follow-up](torture/findings/2026-11-05-extension-a-4500-ngram-audit.md)
matches another 39,936 standalone searches and 3,072 targeted searches on a
combined U+3400–U+45FF index. Later blocks, broader combined-range behavior,
and cross-form equivalences remain open.
The [U+4600–U+46FF follow-up](torture/findings/2026-11-06-extension-a-4600-ngram-audit.md)
matches 39,936 standalone searches across five collations and audited token
sizes, plus 3,072 targeted searches on a combined U+3400–U+46FF index.
Later blocks and broader combined-range or cross-form behavior remain open.
The [U+4700–U+49FF follow-up](torture/findings/2026-11-08-extension-a-4700-49ff-ngram-audit.md)
matches 27,648 standalone searches at token sizes 1 and 2 across two legacy
collations and the default 0900 collation. Both legacy collations also match
3,072 exact singleton weight checks. The default collation's raw
`WEIGHT_STRING` bytes still differ, as described in section 6.
The [U+4A00–U+4DBF follow-up](torture/findings/2026-11-08-extension-a-4700-49ff-ngram-audit.md#u4a00u4dbf-follow-up)
matches 46,080 searches across four collations at sizes 1 and 2,
including the Extension A tail, and 5,760 exact legacy singleton weights.
An [exact-byte differential probe](torture/findings/2026-11-04-extension-a-exact-weights.md)
originally found that all 256 single-character U+3B00–U+3BFF `WEIGHT_STRING`
values differed from MySQL in each of three legacy collations. The later
implicit-ideograph encoder follow-up in that report resolved the audited
ideograph cases; other mixed text and legacy weight families remain open.
A [legacy-collation selector and CJK punctuation audit](torture/findings/2026-10-18-legacy-cjk-selector-audit.md)
found no membership or relevance differences across 4,800 additional
two-column ngram queries at token sizes 1–10. This narrows the sampled
legacy-collation gap; MeCab and unsampled weight families remain open.
The [U+FE10–U+FE6F legacy vertical-form audit](torture/findings/2026-10-18-legacy-vertical-half-mark-ngram.md)
also now matches 504 MySQL searches per token size at sizes 1–10, after
preserving UCA 4.0's distinct U+FE1A–U+FE1F and U+FE24–U+FE2F weights.
The [U+FE10–U+FE2F exact-weight follow-up](torture/findings/2026-11-06-vertical-punctuation-legacy-weights.md)
matches singleton and adjacent-pair bytes in five legacy collations and
two-column ngram searches at sizes 1–10 in three `utf8mb4` collations.

The [Nüshu U+1B170–U+1B2FF audit](torture/findings/2026-10-18-nushu-ngram-audit.md)
finds no two-column membership or relevance differences in 7,128 general-ci
searches at token sizes 1–3 or 2,376 searches each for Unicode 5.2 and 9.0
at size 1. MeCab and other untested Unicode ranges remain open.
The [exact Nüshu weight follow-up](torture/findings/2026-11-06-nushu-legacy-weights.md)
matches all 400 singleton and 399 adjacent-pair bytes in three legacy
`utf8mb4` collations; Unicode 4.0 ngrams match at sizes 1–3, and Unicode
5.2 ngrams now match at sizes 1–3. A [current-head Unicode 9.0 rerun](torture/findings/2026-11-06-cjk-current-head-ngram-rerun.md)
also matches all 2,376 searches at each of sizes 2–3.
The [Tangut ngram audit](torture/findings/2026-10-20-tangut-ngram-audit.md)
finds no membership or relevance differences in 82,956 general-ci searches
across the ideograph, Components, and sampled Supplement ranges at sizes 1–2;
representative pages also match legacy Unicode, Unicode 5.2, Unicode 9.0,
and Japanese 9.0 collations. MeCab and the untested token-size, collation,
and query-shape combinations remain open.
The [Tangut exact-weight follow-up](torture/findings/2026-11-06-tangut-legacy-weights.md)
matches all 6,144 singleton and 6,143 internal adjacent-pair bytes under
three legacy `utf8mb4` collations; the U+16FFF/U+17000 boundary is pinned.
The same audit also matches all 1,536 singleton and 1,535 adjacent-pair
bytes from U+18800–U+18DFF, including Tangut Components, Khitan Small Script,
Tangut Supplement, and Tangut Components Supplement.
The [Khitan Small Script ngram audit](torture/findings/2026-10-20-khitan-ngram-audit.md)
finds no two-column membership or relevance differences across the printable
U+18B00–U+18CFF scalars under general and legacy Unicode collations at token
sizes 1–2. Representative first-page Unicode 5.2, Unicode 9.0, and Japanese
9.0 searches also agree; MeCab and other combinations remain open.
The [CJK Extension I audit](torture/findings/2026-11-04-cjk-extension-i-ngram.md)
finds no two-column membership or relevance differences across the printable
U+2EBF0–U+2EE5F scalars under Unicode 9.0 and legacy Unicode collations at
token sizes 1–10, plus Japanese kana-sensitive collation at sizes 1–10. A
later full-block `utf8mb4_general_ci` and `utf8mb4_unicode_520_ci` replays
include all 624 scalars and each match 37,440 two-column searches at sizes
1–10. Other collations and MeCab
remain open. Exact legacy `WEIGHT_STRING` bytes now match
all 624 singletons and 623 adjacent pairs under general, Unicode 4.0, and
Unicode 5.2 `utf8mb4` collations.
The [plane-two implicit-weight follow-up](torture/findings/2026-11-06-plane-two-legacy-weights.md)
now matches all 65,536 singleton and 65,535 internal adjacent-pair bytes
under those three collations, preserving the CJK compatibility-ideograph
mapping. Its two boundary ngram samples match 3,456 searches at sizes 1–3.
The [full U+2FF00–U+2FFFF unassigned-tail corpus](torture/findings/2026-11-06-plane-two-unassigned-tail-ngram.md)
also matches 46,080 searches at sizes 1–10 across the three legacy collations.
The [Extension J and plane-three exact-weight audit](torture/findings/2026-11-06-extension-j-plane-three-legacy-weights.md)
matches all 65,536 singletons and 65,535 internal adjacent pairs in
U+30000–U+3FFFF under those three legacy collations. First, middle, and
final Extension J pages also match 41,472 two-column ngram searches at
sizes 1–3. [Whole-block bigrams](torture/findings/2026-11-06-extension-j-plane-three-legacy-weights.md#whole-block-bigrams)
match under `utf8mb4_general_ci`, legacy Unicode 4.0, legacy Unicode 5.2,
and accent-insensitive Unicode 9.0.
[Whole-block unigrams and trigrams](torture/findings/2026-11-06-extension-j-plane-three-legacy-weights.md#whole-block-unigrams-and-trigrams)
match under legacy Unicode 5.2. Trigrams also match under legacy
Unicode 4.0 and `utf8mb4_general_ci`.
Other full-block token sizes, collations, and MeCab remain open.
[Ideographic-space composition](torture/findings/2026-11-05-ideographic-space-legacy-weight.md)
now matches 1,280 Extension A plus U+3000 pairs across five legacy collations;
the [complete U+3000–U+303F weight audit](torture/findings/2026-11-05-cjk-symbol-legacy-weights.md)
also matches 1,147 singleton, paired, and padded exact-byte comparisons.
Other mixed CJK punctuation blocks remain open.
The [Supplemental Punctuation U+2E00–U+2E7F audit](torture/findings/2026-11-06-supplemental-punctuation-legacy-weights.md)
now matches exact singleton and adjacent-pair weight bytes across the full
block in three legacy `utf8mb4` collations. Its two-column ngram corpus
matches 564 searches at each startup size 1–10 under those collations.
The [supplementary U+16FE0–U+16FFF audit](torture/findings/2026-11-06-ideographic-symbols-legacy-weights.md)
matches exact singleton and mixed-pair bytes across three legacy `utf8mb4`
collations. Unicode 5.2 ngram postings now stay distinct; the audited
two-column corpus matches 42 searches per size at sizes 1–10 in all three.
The [complete Hiragana and Katakana exact-weight audit](torture/findings/2026-11-06-kana-exact-legacy-weights.md)
now matches 3,835 singleton, adjacent, mixed-ideograph, and padded byte
comparisons over U+3040–U+30FF in five legacy collations. Other CJK blocks
and mixed-script weight combinations remain open.
The [Bopomofo U+3100–U+312F exact-weight audit](torture/findings/2026-11-06-bopomofo-exact-legacy-weights.md)
now matches 955 such byte comparisons across five legacy collations.
The [Bopomofo extension and CJK-stroke audit](torture/findings/2026-11-06-bopomofo-extension-stroke-legacy-weights.md)
adds 1,920 exact singleton, adjacent-pair, mixed-ideograph, and padded
byte matches over U+31A0–U+31FF across those collations.
The adjacent U+3190–U+319F Kanbun follow-up adds 320 more exact-byte
checks across the same five collations.
The [Hangul Compatibility Jamo U+3130–U+318F audit](torture/findings/2026-11-06-compatibility-jamo-exact-legacy-weights.md)
adds 1,915 exact-byte matches across the same collations. Other CJK blocks
and mixed-script compositions remain open.
The [enclosed Hangul U+3260–U+327F audit](torture/findings/2026-11-06-legacy-enclosed-hangul-weights.md)
adds 96 exact singleton-weight matches across three legacy Unicode collations.
The [parenthesized Hangul U+3200–U+321F audit](torture/findings/2026-11-06-legacy-parenthesized-hangul-weights.md)
adds another 96 exact singleton-weight matches across those collations.
The [enclosed CJK U+3220–U+325F audit](torture/findings/2026-11-06-legacy-enclosed-cjk-weights.md)
adds 192 exact singleton and 192 adjacent-pair weight matches across them.
The [circled CJK U+3280–U+32FF audit](torture/findings/2026-11-06-legacy-circled-cjk-weights.md)
adds 384 exact singleton and 381 within-range adjacent-pair matches.
The [squared CJK U+3300–U+33FF audit](torture/findings/2026-11-06-legacy-squared-cjk-weights.md)
adds 3,072 exact singleton, adjacent, ideograph-pair, and `AS CHAR(4)`
matches. This completes the audited U+3200–U+33FF exact-weight block under
the three legacy Unicode collations.
The U+3200–U+33FF `utf8mb4_unicode_ci` ngram and NFKC-equality corpus now
matches all 3,568 checks at each startup size 1–10. Other CJK blocks and
legacy collation search shapes remain open.
The [CJK Compatibility Forms U+FE30–U+FE4F exact-weight audit](torture/findings/2026-11-06-cjk-compatibility-forms-exact-weights.md)
adds 635 singleton, adjacent-pair, mixed-ideograph, and padded exact-byte
matches across five legacy collations. The [adjacent U+FE50–U+FE6F Small
Form Variants audit](torture/findings/2026-11-06-cjk-small-forms-exact-weights.md)
adds another 635 exact-byte matches and the cross-block U+FE4F/U+FE50
pair. The [U+FE30–U+FE6F two-column ngram and equality audit](torture/findings/2026-11-06-cjk-presentation-form-ngram-equality.md)
now matches 6,960 searches and 1,120 NFKC-equality checks across the two
legacy Unicode collations and startup sizes 1–10, including the four
U+FE49–U+FE4C overline distinctions. Other CJK presentation-form ranges
and mixed-script search shapes remain open.
The [Yi U+A000–U+A4FF audit](torture/findings/2026-10-18-yi-ngram-audit.md)
likewise finds no differences in 15,216 general-ci searches at sizes 1–2,
plus 1,464 legacy Unicode searches over its later part at size 1.

[Assigned supplementary kana in U+1B000–U+1B16F](torture/findings/2026-10-18-supplementary-kana-ngram.md)
now retain distinct Unicode 5.2 and 9.0 implicit weights for equality and
ngram postings. The audited size 1–3 corpus agrees with MySQL across natural,
Boolean, and query-expansion searches under both collations and the older
`utf8mb4_unicode_ci` fallback. The assigned U+1B130–U+1B16F extension also
matches audited size-1 through size-3 searches under Unicode 5.2 and 9.0.
The [exact legacy-weight follow-up](torture/findings/2026-11-06-supplementary-kana-legacy-weights.md)
matches all 368 singleton and 368 adjacent or boundary-pair bytes in three
legacy `utf8mb4` collations. Its two-column ngram rerun also matches 16,200
searches across those collations at sizes 1–3.
The [U+1F100–U+1F1FF enclosed alphanumeric audit](torture/findings/2026-10-18-enclosed-alphanumeric-520-ngram.md)
also preserves 193 distinct Unicode 5.2 implicit-weight scalars in
collation keys and two-column ngram postings; the maintained range oracle
checks natural, Boolean, and expansion searches across startup token sizes
1–10. Unicode 9.0 keeps its separate expansion behavior.
The [exact legacy-weight follow-up](torture/findings/2026-11-06-enclosed-alphanumeric-exact-weights.md)
matches 3,069 singleton, adjacent-pair, mixed-ideograph, and padded
byte comparisons across the three `utf8mb4` legacy collations.

The [general Unicode letterlike-symbol audit](torture/findings/2026-10-17-general-ci-letterlike-weights.md)
matches MySQL's U+2100–U+21FF primary-weight classes in two-column
ngram searches at token sizes 1–10. Broader collation and parser behavior
remains open.
The [Unicode 5.2 account-of-sign probe](torture/findings/2026-11-06-unicode-520-account-of-ngram.md)
separates `℁` from `⅍` in SQL equality and ngram postings; its U+2100–U+21FF
two-column lane now matches MySQL across 1,512 searches and 106 equality
checks at each ngram size 1–10.
The [supplementary enclosed-CJK equality probe](torture/findings/2026-11-06-unicode-520-enclosed-cjk-supplementary-equality.md)
corrects two enclosed-kana expansions and twelve written ideograph weights
under `utf8mb4_unicode_520_ci`, while preserving the audited ngram keys.
The [supplementary enclosed-CJK exact-weight audit](torture/findings/2026-11-06-supplementary-enclosed-cjk-exact-weights.md)
now matches 3,069 singleton, adjacent-pair, mixed-ideograph, and padded
byte comparisons over U+1F200–U+1F2FF across three `utf8mb4` legacy
collations.
A current-head rerun of the maintained two-column `utf8mb4_general_ci`
corpus matches MySQL 8.4.11 in all 387 searches at each of sizes 1–5;
the range-specific audits below retain their separate coverage boundaries.
The [accent-insensitive current-head check](torture/findings/2026-11-06-0900-ai-cjk-ngram-current-head.md)
found that a misplaced Unicode 5.2 U+180E weight caused 146 search
differences at ngram size 1 and 102 at size 2 under `utf8mb4_0900_ai_ci`.
The corrected 0900 path now matches all 387 searches at sizes 1–4 and
6–10. Removing a second misplaced legacy Jamo fold also resolves the size-5
Boolean case, so the same 387-search corpus now matches MySQL at all ten
ngram sizes. The supported `utf8mb4_0900_as_ci` and
`utf8mb4_0900_as_cs` collations also match all 387 searches at each size
1–10 in the maintained native oracle. Broader
UCA 9 corpora remain open.
The [Chinese 0900 collation audit](torture/findings/2026-11-06-zh-0900-han-order.md#oracle-derived-sql-weights)
now uses pinned MySQL weights for `utf8mb4_zh_0900_as_cs` SQL ordering,
equality, index keys, and `WEIGHT_STRING`. The implementation matches all
Unicode singleton weights, 6,850 mixed strings, and the 4,096-character Han
ordering and full-text reproduction. It also fixes the `LIMIT 1` title
tie-break when ngram scores match. The historical 4,096-character run had
3,721 displaced positions and 41,213 pairwise inversions. Full-text token
keys also use the pinned weights, fixing mixed-script postings for `文ſ`
and `文ꞅ`. Linguistic prefix and substring matching retain the host locale
path.
The independent CLDR 30 pinyin sequence exactly reproduces MySQL's
ranked Han order in three audited blocks (1,020, 4,092, and 4,088
characters); a fourth 4,087-character block differs by one moved
character. This is a candidate data source for a future production
tailoring, with mixed-script ordering and key consistency still unverified.
An [indexed-range tailoring probe](torture/findings/2026-11-06-zh-tailoring-weight-probe.md)
reduced a 400-value mixed corpus from 193 to 8 order inversions by permuting
Han characters into host ICU rank positions, but still left 13 of 400 indexed
ranges wrong. MySQL singleton weights compose exactly for 406 of 409 tested
strings; three tailored Chinese sequences require contraction handling.
The production key uses oracle-derived weights and contractions across
Han and other scripts.
The [general Unicode mathematical-operator audit](torture/findings/2026-10-17-general-ci-mathematical-weights.md)
also matches MySQL's distinct U+2200–U+22FF primary weights in the same
two-column ngram lane at token sizes 1–10.
The [dingbat and supplemental-operator audit](torture/findings/2026-10-17-general-ci-later-symbol-weights.md)
likewise preserves literal U+2700–U+27FF and U+2A00–U+2AFF weights, including
decorated number forms that ICU had merged.
[Japanese kana-sensitive ngrams](torture/findings/2026-10-17-ja-kana-sensitive-ngram.md)
now keep hiragana and katakana postings separate under
`utf8mb4_ja_0900_as_cs_ks`; the maintained 387-search two-column corpus
matches MySQL at all startup token sizes 1–10 after the
[full-text key regression fix](torture/findings/2026-11-06-japanese-fulltext-key-regression.md)
separated kana posting keys from SQL ordering. The range-specific probes retain
their size-one and size-two scope. The [complete U+3040–U+30FF kana order
audit](torture/findings/2026-11-06-japanese-kana-order-and-weights.md) matches
11,520 searches plus ordering and indexed ranges at sizes 1–10. The
[SQL comparison follow-up](torture/findings/2026-11-06-japanese-kana-order-and-weights.md#sql-comparison-and-index-order)
uses pinned weights for both Japanese collations and matches the audited
`WEIGHT_STRING` bytes. A MySQL `LIKE` range can omit a row that its table
scan returns. Broader Japanese collation and parser behavior remains open.

The [Boolean query Unicode character-table gap](torture/findings/2026-10-16-ngram-boolean-unicode-ctype.md)
is closed for audited cases. Boolean ngram word and phrase boundaries use
MySQL 8.4's historical Unicode 5.0-draft character set with the boundary
changes from the collation's lowercase table. Natural and query-expansion
indexing continue to find later-assigned characters.
[ASCII apostrophes in Boolean ngram queries](torture/findings/2026-10-16-ngram-boolean-unicode-ctype.md#ascii-apostrophes-in-ngram-queries)
now separate terms before ngram phrase conversion. The binary punctuation
corpus matches after MySQL full-text optimization. A newer binary punctuation
corpus also matches on fresh, flushed, mixed, and mixed-with-deletion indexes.
[Short Boolean ngram wildcard ranking](torture/findings/2026-10-16-ngram-boolean-unicode-ctype.md#short-boolean-ngram-wildcard-ranking)
now uses the first matching gram's term frequency and counts each
matching gram's postings toward document frequency on the audited
optimized MySQL indexes. Repeated terms share relevance across groups,
and audited ngram weighting operators adjust the result before each
matched term contributes its relevance.
[Adjacent ngram Boolean modifiers](torture/findings/2026-10-16-ngram-boolean-unicode-ctype.md#adjacent-boolean-modifiers)
now follow the ASCII space boundary, including repeated and opposing
modifiers and punctuation between CJK terms.
[Quoted ngram phrases and numeric terms](torture/findings/2026-11-26-ngram-at-sign.md)
retain digits after an `@` delimiter. Phrase ranking stops reading at the
first missing posting, so later grams do not change another phrase's rank.
The case-insensitive UCA 9 collations share fullwidth ASCII equality and
posting keys. [Legacy Unicode fullwidth ASCII](torture/findings/2026-11-27-legacy-fullwidth-ngram.md)
now shares posting keys under `utf8mb4_unicode_520_ci` and `utf8mb3_unicode_ci`.
Width folding follows tokenization and stopword filtering.
Ordinary `utf8mb3_unicode_ci` width equality remains open.
[Short Boolean prefixes inside collation expansions](torture/findings/2026-11-27-ngram-collation-prefixes.md)
now match the audited accent-insensitive UCA cases, including Latin
ligatures, Japanese compatibility symbols, and UCA 9 Hangul syllables.
[Kana and Jamo posting keys](torture/findings/2026-11-27-ngram-kana-and-jamo.md)
also cover the audited `utf8mb3_unicode_ci` width, script, size, voicing,
and Jamo boundaries. Short wildcards can match Kana ligatures in both
directions in the audited Unicode collations.
[Accent-sensitive CJK prefixes](torture/findings/2026-11-27-ngram-accent-sensitive-prefixes.md)
now reach the audited `utf8mb4_0900_as_ci` compatibility symbols,
Kana ligatures, and Hangul syllables. The cache tree and flushed
cursor use the pinned MySQL collation weights. The wider cached
and mixed bigram matrices match MySQL, including `花*` and `é*`.
MySQL's row-count estimates can still change full-text scores
before statistics are refreshed.
[Weighted case-sensitive wildcards](torture/findings/2026-11-27-ngram-collation-prefixes.md#weighted-prefix-posting-visits)
apply their rank adjustments only to postings the cursor actually visits.
[Circled Katakana](torture/findings/2026-11-27-ngram-collation-prefixes.md#circled-katakana-in-accent-insensitive-ngrams)
shares posting keys with ordinary Kana under `utf8mb4_0900_ai_ci`.
[Kana-sensitive Japanese wildcards](torture/findings/2026-11-06-japanese-kana-order-and-weights.md#kana-sensitive-full-text-cursors)
use MySQL's four-level posting keys for cached and flushed cursor traversal.
The expanded ngram corpus matches through mixed postings and deletions.
[Three-level Japanese wildcards](torture/findings/2026-11-06-japanese-kana-order-and-weights.md#three-level-japanese-wildcards)
now use the pinned three-level posting keys. The audited cache and disk
cursors agree on voiced and decomposed Kana. The four-collation bigram,
trigram, and query expansion runs agree on membership and relevance after
aligning row estimates. Score differences from InnoDB's estimated document
count remain.
[Boolean ngram rank cancellation](torture/findings/2026-10-16-ngram-boolean-unicode-ctype.md#boolean-rank-cancellation)
now treats a final score of zero as a nonmatch in the audited weighted
term, phrase, group, and prefix cases. [Single-precision rank accumulation](torture/findings/2026-10-16-ngram-boolean-unicode-ctype.md#single-precision-rank-accumulation)
also resolves the near-zero result in the optimized trigram corpus.
[Required prefixes in nested Boolean groups](torture/findings/2026-10-16-ngram-boolean-unicode-ctype.md#required-prefix-bounds-across-boolean-groups)
now carry the posting bounds through the rest of the query on the
audited optimized indexes, including after indexed text changes and
recovery. The [cache lifecycle oracle](torture/findings/2026-10-16-ngram-boolean-unicode-ctype.md#cached-and-flushed-prefix-postings)
now matches membership across fresh, flushed, and mixed postings.
Short prefixes after a phrase visit flushed postings unless required.
Full-text-only optimize publishes a flush position that survives
checkpoints and WAL replay. Cached prefix ranking now follows the
cache tree's term order, preserving terms from committed deletions
and discarding transient writes at commit. Required phrases apply
their document-ID bounds separately to cached and flushed postings.
An orderly CLI shutdown or durable host close flushes the cache at
the final checkpoint. Crash recovery and ordinary checkpoints
preserve the cached state. Boolean, compound natural-language, and
query-expansion ranks use retained deleted posting counts across
checkpoints and shutdown. Single-term natural-language ranks use the
live frequency. Full-text-only optimize purges the retained counts.
Per-table ngram cache pressure now publishes automatic syncs while
preserving deleted postings. The pressure probe matches membership
across two syncs and after rollback. Checkpoints preserve the active
cache budget, and WAL replay applies the recorded sync boundaries.
Server-wide pressure matches the cross-database probes with ngram
indexes alone and with both parsers. Word indexes contribute using
the byte offsets of their postings. Idle tables remain cached until
a committed indexed write requests sync for its table. Checkpoints
keep the document order even after the newest indexed rows are
deleted. Bounded Boolean phrases count only the cached posting
segments they visit and count all disk postings in the audited
mixed cases. Rank differences caused by InnoDB's table row estimate
and segment boundaries lost to deletions in older checkpoints
remain open.
The [legacy full-text case maps](torture/findings/2026-10-07-fulltext-case-folding.md#legacy-lowercase-tables)
keep later uppercase letters distinct where MySQL's older maps do, including
mixed CJK bigrams with turned H, Cherokee, and sharp S.
[Default UTF-8 word boundaries](torture/findings/2026-10-16-ngram-boolean-unicode-ctype.md#default-utf-8-word-parser)
now use the same historical character table and classify documents before
folding and queries after folding. The pinned Unicode 9 lowercase map
also preserves boundaries for later capitals. Boolean modifiers preserve the
visit order and rank adjustments of punctuation-split word lists.
[Default word-parser relevance after deletes](torture/findings/2026-11-06-japanese-kana-order-and-weights.md#kana-sensitive-full-text-cursors)
now counts retained postings for the audited modified and compound Boolean
queries. Single-term queries use live frequency for an exact match and
subtract each deleted document once for a prefix match.

The [legacy vertical-punctuation follow-up](torture/findings/2026-10-15-legacy-ngram-punctuation.md#vertical-punctuation-block-follow-up)
also distinguishes all U+FE10–U+FE19 forms under `utf8mb4_unicode_ci` and
matches the audited period/vertical-period ngram membership. Its keys retain
their relative MySQL order; exact U+FE10–U+FE2F bytes are covered by the
[later weight audit](torture/findings/2026-11-06-vertical-punctuation-legacy-weights.md).
[ASCII, fullwidth, and small comma equality](torture/findings/2026-10-15-legacy-ngram-punctuation.md#ascii-fullwidth-and-small-comma-equality)
now agrees across the audited insensitive collations while ngram tokenization
retains MySQL's ASCII punctuation boundary.
The [combined legacy width-form corpus](torture/findings/2026-10-15-legacy-ngram-punctuation.md#combined-width-form-corpus)
now matches MySQL's cross-block ngram membership and relevance across all ten
token sizes and three search modes for the audited presentation ranges. An
[expanded CJK punctuation and kana corpus](torture/findings/2026-10-15-cjk-kana-quote-ngram.md)
now covers small/full-size kana equality, distinct CJK double-quote forms, and
unbalanced ngram Boolean parentheses: 936 queries per startup token size from 1 to
10 match MySQL in membership and relevance. The [enclosed CJK legacy range](torture/findings/2026-10-17-enclosed-cjk-legacy-ngram.md)
adds U+3200–U+33FF cross-form equality and 1,533 ngram queries per token
size, matching MySQL across sizes 1–10. Exact legacy weight bytes, broader
collation behavior, and MeCab remain open.
The [legacy CJK radical corpus](torture/findings/2026-10-17-cjk-radical-ngram.md)
also matches MySQL for 1,635 searches at each token size from 1 through 10,
including cross-equivalence between Kangxi radicals and NFKC Han forms.
The [Kangxi exact-weight audit](torture/findings/2026-11-06-kangxi-radical-exact-weights.md)
also matches 4,795 singleton, adjacent-pair, mixed-ideograph, and padded
`WEIGHT_STRING` comparisons across five legacy collations over U+2F00–U+2FEF.
The [CJK Radicals Supplement exact-weight audit](torture/findings/2026-11-06-cjk-radical-supplement-exact-weights.md)
adds 2,560 matching byte comparisons across those five collations over
U+2E80–U+2EFF, including the boundary pair into Kangxi Radicals.
The [Ideographic Description Characters audit](torture/findings/2026-11-06-ideographic-description-exact-weights.md)
adds 320 exact-byte matches over U+2FF0–U+2FFF across the same collations
and 2,880 matching ngram searches at startup sizes 1–10 under three
`utf8mb4` collations.
The [legacy Unicode collation probe](torture/findings/2026-10-17-unicode-520-ngram.md)
now matches the audited spacing, format-control, and Korean Jamo ngram cases
under both `utf8mb4_unicode_ci` and `utf8mb4_unicode_520_ci`. The full
two-column corpus matches at token sizes 1–10 for each collation. Broader
collation behavior and MeCab remain open.
compatibility-ideograph searches under `utf8mb4_unicode_ci` and the full
two-column corpus under `utf8mb4_0900_as_cs` also match the audited MySQL
membership and relevance. [Curly quote forms in U+2000–U+206F](torture/findings/2026-10-17-general-punctuation-ngram.md)
now have distinct legacy ngram keys; 426 searches per token size from 1
through 10 match MySQL in membership and relevance. Broader collation
behavior and MeCab remain open.

The [Unicode 5.2 Bopomofo audit](torture/findings/2026-10-17-unicode520-bopomofo-ngram.md)
keeps the measured extension letters distinct; the U+3100–U+31FF ngram corpus
now matches MySQL at all ten token sizes under `utf8mb4_unicode_520_ci`.
The [`utf8mb4_general_ci` supplementary-key probe](torture/findings/2026-10-17-general-ci-supplementary-ngram.md)
now shares MySQL's sampled fallback weight across supplementary scalars;
broader `general_ci` ngram and relevance differences remain.
The [general-collation Jamo probe](torture/findings/2026-10-17-general-ci-jamo-ngram.md)
also preserves conjoining Jamo's distinct weights without equating
compatibility Jamo, resolving the audited size-5 Boolean short-term mismatch.
The [Hangul-syllable probe](torture/findings/2026-10-17-general-ci-hangul-syllable-ngram.md)
also matches 1,551 two-column searches per token size from 1–10 over
U+AC00–U+ACFF with decomposed and compatibility Jamo controls.
The complete U+AC00–U+D7A3 syllabary has distinct literal MySQL weights.
Additional U+AD00–U+ADFF, U+C100–U+C1FF, and U+D600–U+D6FF corpora each
match 1,536 searches per size across the same ten token sizes.
The [halfwidth voicing-mark probe](torture/findings/2026-10-17-general-ci-halfwidth-marks.md)
keeps mark positions in `utf8mb4_general_ci` keys. Its original two-column
corpus had smaller-size differences; the [current-head rerun](torture/findings/2026-11-06-cjk-current-head-ngram-rerun.md)
matches all 387 searches at each size 1–10.
The [format-control probe](torture/findings/2026-10-17-general-ci-format-controls.md)
now uses MySQL's pinned scalar weights in both legacy general full-text
collations. The measured format controls and spaces keep distinct postings,
and U+0345 shares Greek iota's posting. The maintained two-column corpus
matches at token sizes 1–10. Broader tokenizer and ranking behavior remains
open.
The [decomposed-kana probe](torture/findings/2026-10-17-general-ci-kana-marks.md)
keeps combining voicing marks distinct from precomposed kana under
`utf8mb4_general_ci`; the maintained corpus now matches at sizes 1–10.
The [radical-weight probe](torture/findings/2026-10-17-general-ci-radical-weights.md)
also preserves the distinct primary weights of assigned CJK radicals; the
maintained general-collation corpus now matches at ngram sizes 1–10.
The [combining-accent probe](torture/findings/2026-10-17-general-ci-combining-accents.md)
keeps decomposed accents in positional keys and removes the audited size-2
short Boolean false positives; kana forms and query expansion remain open.
The [kana-weight probe](torture/findings/2026-10-17-general-ci-kana-weights.md)
also preserves assigned fullwidth and halfwidth kana weights; the two-column
general-collation ngram corpus now matches all audited searches at sizes 1–10.
The four former size-1 relevance differences for `神` and `神` were closed by
the [compatibility-ideograph weights](torture/findings/2026-10-17-general-ci-compatibility-ideographs.md).
The [U+FF00–U+FFEF exact-weight audit](torture/findings/2026-11-06-fullwidth-halfwidth-general-weights.md)
now matches all 240 singleton weights in each `utf8mb4_general_ci` and
`utf8mb3_general_ci`; the U+FF00–U+FFFF legacy Unicode-collation tables now
match all 256 singleton weights across three collations. The audited
U+FF00–U+FF9F two-column ngram and NFKC-equality corpus also matches both
Unicode collations at token sizes 1 and 2.
The [compatibility-ideograph probe](torture/findings/2026-10-17-general-ci-compatibility-ideographs.md)
separates U+F900–U+FAFF from unified Han in `utf8mb4_general_ci`. The maintained
two-column corpus now matches MySQL 8.4.11 in membership and relevance for
387 searches at each ngram size 1–10; the expanded size-1 range also matches
across 2,832 searches. Other characters, collations, and search shapes remain
outside these audits.
The [enclosed-CJK and square-unit probe](torture/findings/2026-10-17-general-ci-enclosed-cjk-weights.md)
preserves MySQL's literal U+3200–U+33FF weights. Its expanded two-column lane
now matches 3,066 searches at each of ngram sizes 1 and 2; broader CJK and
full-text behavior remains to audit.
The [Unicode 5.2 enclosed-CJK equality probe](torture/findings/2026-11-06-unicode-520-enclosed-cjk-equality-ngram.md)
corrected the oracle's collation selection and closed 198 equality differences
per ngram size. The `utf8mb4_unicode_520_ci` U+3200–U+33FF lane now matches
3,066 searches and 502 equality checks at each ngram size 1–10.
The [enclosed-alphanumeric probe](torture/findings/2026-10-17-general-ci-enclosed-alphanumerics.md)
preserves U+2460–U+24FF written weights while retaining MySQL's circled-letter
case pairs; its expanded ngram lane matches at sizes 1 and 2.
The [CJK-symbol probe](torture/findings/2026-10-17-general-ci-cjk-symbol-weights.md)
preserves MySQL's distinct U+3000–U+303F weights; its expanded ngram lane
matches at sizes 1 and 2.
The [vertical and small-form punctuation probe](torture/findings/2026-10-17-general-ci-vertical-small-forms.md)
preserves distinct U+FE10–U+FE6F weights; its expanded two-column ngram lane
matches MySQL at sizes 1 and 2.
The [punctuation and script-number probe](torture/findings/2026-10-17-general-ci-punctuation-script-numbers.md)
preserves distinct dash, quote, superscript, and subscript weights that ICU
otherwise merges; the U+2000–U+20FF ngram lane matches at sizes 1 and 2.
The [general-collation punctuation and subscript equality probe](torture/findings/2026-11-06-general-ci-punctuation-subscript-equality.md)
also preserves 25 written forms that MySQL keeps distinct from their NFKC
expansions; the audited two-column ngram lane and 58 equality checks match
at sizes 1–10.
The [adjacent symbol-block audit](torture/findings/2026-10-17-general-ci-adjacent-symbol-blocks.md)
found no additional membership or relevance differences across eight
U+2300–U+2AFF blocks at sizes 1 and 2. The U+2800–U+28FF block also matches
at sizes 3–10, with literal, distinct MySQL weights throughout.
The [Glagolitic and Coptic block probe](torture/findings/2026-10-17-general-ci-glagolitic-coptic.md)
preserves MySQL's distinct U+2C00–U+2CFF weights; its expanded ngram lane
matches at sizes 1 and 2.
The [adjacent U+2D00–U+2DFF probe](torture/findings/2026-10-17-general-ci-2d00-boolean-boundary.md)
now matches at sizes 1–10. It corrected 152 Boolean-mode membership or
relevance differences at size 2 while preserving historical short postings;
adjacent U+2B00 and U+2E00 controls match at sizes 1 and 2.
The [Bopomofo and Kanbun probe](torture/findings/2026-10-17-general-ci-bopomofo-weights.md)
preserves distinct U+3100–U+31BF primary weights; the extension-block ngram
lane matches MySQL at sizes 1–10 (288 searches per size), as does the
base-block lane (822 searches per size). The adjacent U+31C0–U+31FF control
also matches (330 searches per size) without an override.
The [Han extension and Hangul Jamo audit](torture/findings/2026-10-18-general-ci-han-jamo-audit.md)
matches MySQL across 7,356 additional two-column ngram searches at sizes 1
and 2, covering sampled Extension A/B ideographs and both Jamo extension
blocks without a code override.
The [extended combining-mark probe](torture/findings/2026-10-17-general-ci-extended-combining-marks.md)
preserves distinct U+1AB0–U+1AFF, U+1DC0–U+1DFF, and U+20D0–U+20FF
weights in CJK text. The adjacent U+FE20–U+FE2F block needs no override.
Their expanded ngram lanes match MySQL at sizes 1–10 (186, 384, 198, and 96
searches per size, respectively).
For `utf8mb4_unicode_520_ci`, [combining half marks](torture/findings/2026-10-18-unicode-520-combining-half-marks.md)
retain the UCA 5.2 split between primary-ignorable U+FE20–U+FE26 and
distinct U+FE27–U+FE2F weights. The [extended mark block](torture/findings/2026-10-18-unicode-520-extended-combining-marks.md)
also keeps the 80 distinct U+1AB0–U+1AFF implicit weights. The half-mark
two-column ngram probe matches MySQL at sizes 1 and 2; the extended-mark
probe matches at sizes 1–10. The [supplemental mark block](torture/findings/2026-10-18-unicode-520-supplemental-combining-marks.md)
retains its ignorable, explicit, and implicit weight classes, including
U+1DCA's equivalence to U+036C; its expanded ngram probe also matches at
sizes 1–10. Other Unicode 5.2 blocks remain to audit.
For the older `utf8mb4_unicode_ci`, the [UCA 4.0 mark probe](torture/findings/2026-10-18-unicode-400-combining-marks.md)
keeps U+1AB0–U+1AFF and U+1DC0–U+1DFF implicit weights distinct, and
separates U+20EB–U+20F0 from the preceding ignorable marks. Its expanded
ngram corpora match MySQL at sizes 1–10.
[General Unicode variation selectors](torture/findings/2026-10-17-general-ci-variation-selectors.md)
now retain their distinct written weights across U+FE00–U+FE0F, including
U+FE0F, in equality keys and ngram postings. The two-column corpus matches
MySQL at token sizes 1–10 (96 searches per size).

An [audited two-column ngram inner join](torture/findings/2026-10-07-fulltext-join-bounds.md#oracle-and-regressions)
also propagates equality, range, and `IN` owner bounds before full-text row
preparation while preserving MySQL's complete-corpus relevance. An [audited
ngram outer join](torture/findings/2026-10-15-ngram-outer-join-scoring.md)
now applies local `ON` bounds from the nullable side of left and right joins
before scoring and returns zero for a null-extended `MATCH` score.
[Preserved-side literal bounds across one outer-join equality](torture/findings/2026-10-15-ngram-outer-transitive-bound.md)
also narrow nullable ngram scoring and row preparation for audited left and
right joins, including `IN` bounds that retain unmatched owners.
[Chained and grouped outer joins](torture/findings/2026-12-15-fulltext-outer-joins.md)
can follow required equalities through multiple aliases. A missing document
scores zero in reads and writes. Direct field aliases in mergeable views
retain the base index. [Concurrent writes](torture/findings/2026-12-15-fulltext-outer-joins.md#waiting-for-an-indexed-row)
retain the original search results only for unchanged documents and can skip
locked nonmatches when the full-text index drives a joined UPDATE.
[Alternatives in join keys](torture/findings/2026-12-16-fulltext-correlated-keys.md)
can each supply a different index bound. A disjunction with an unbounded
branch or more than 64 combinations falls back to other required conditions.
[Relevance cutoffs](torture/findings/2026-12-16-fulltext-correlated-keys.md#score-cutoffs)
use the SQL-visible rank for reads, aggregates and writes. Mixed-domain
inference, dependent early exits, more complex view plans and MeCab remain open.

## 12. Wire protocol and prepared statements

HandshakeV10 negotiates capabilities, deprecated EOF behavior, authentication,
compression, TLS, packet limits, and affected-row mode. Authentication defaults
to `caching_sha2_password`, supports cached and full exchanges over TLS or an
RSA public-key request, and can switch clients to explicit `sha256_password`
or `mysql_native_password` accounts. Both SHA-2 plugins accept configured PEM
key pairs and otherwise use a process-local key.

The command surface covers query, database selection, ping, field listing,
quit, connection reset, and the complete prepared-statement lifecycle. Prepared
statements support read-only cursors, type reuse, bounded long data, and text or
binary rows with microsecond temporal precision. Packet framing handles values
larger than one protocol packet.
`COM_FIELD_LIST` filters table and view column names by its case-insensitive
SQL wildcard; [view metadata](torture/findings/2026-10-11-field-list-views.md)
comes from the session-aware descriptor without reading rows, including the
view-specific scale for string-like columns.
The [wire mutation comparison](torture/findings/2026-10-11-wire-mutation-parity.md)
passes two 166-case MySQL 8.4 corpora, including malformed `COM_FIELD_LIST`,
restricted database selection, and comment-delimiter query boundaries.

Transport supports zlib, Zstandard, TLS 1.2 and 1.3, optional server and client
CA certificates, secure-transport enforcement, and per-account SSL, X509,
subject, issuer, or cipher requirements. Packet, connection, and
prepared-statement limits are enforced and advertised honestly. Mid-query
disconnects cancel evaluation through `Server.watchForDisconnect`.

`COM_SET_OPTION` toggles multi-statement handling for negotiated clients.
The dynamic GLOBAL `protocol_compression_algorithms` policy controls zlib,
Zstandard, and uncompressed negotiation for new connections.

`CLIENT_SESSION_TRACK` reports default-schema changes and assignments to the
configured system-variable set, including same-value assignments, plus the
generic state-change tracker and transaction state/characteristics when enabled.

Physical result columns report primary, unique, composite, and non-unique key
membership consistently across queries, prepared statements, `COM_FIELD_LIST`,
and `HANDLER`. Prepared descriptors derive schema, operator, aggregate,
overloaded scalar, temporal (including
[interval arithmetic operators](torture/findings/2026-10-11-interval-arithmetic-metadata.md)),
JSON, spatial, and registered-extension result families without evaluating the
statement. Typed numeric builtin and cast
arguments are coerced before expression evaluation for both protocol and SQL
prepared statements. `LIMIT` and `OFFSET` retain MySQL's distinct binary-
protocol and SQL user-variable validation rules.
Unaliased projection names retain source spelling through SQL modes, prepared
binding, metadata inference, and view rendering. Literal names and `NAME_CONST`
follow their value and source-specific rules
([oracle](torture/findings/2026-10-07-expression-labels.md)).

Each prepared handle retains its derived parameter types independently of the
binary protocol's cached encodings. Incompatible supplied types rederive the
whole statement, while compatible executions retain their numeric and temporal
families. NULL projections retain declared metadata; a reprepare restores a
NULL marker's original expression context.

[Prepared statement database context](torture/findings/2026-10-10-prepared-database-context.md)
now retains the selected database at preparation for unqualified table names,
mutations, metadata binding, and `DATABASE()` during both text and binary
execution, while preserving the caller's database afterward.

| Gap | MySQL 8.4 | fsdb | Impact | Class |
|---|---|---|---|---|
| TLS certificate lifecycle | live certificate/trust-store reload and CRL validation | server and client-CA certificates are loaded when the listener starts; client chains are validated without revocation checks | low (rotation requires restart) | subset |
| Prepared user-variable typing | direct references retain their prepare-time type and refresh on statement reprepare | Parsed statements, including user/system variable `SET` assignments combined with `NAMES`, retain direct variable types and refresh them when explicit parameters force reprepare. Referenced table and view definitions also refresh captured types after DDL. Table-backed projections and indexed predicates, derived tables, CTEs, scalar subqueries, UNION branches, prepared CTAS, and audited UPDATE, DELETE, and INSERT SELECT statements retain variable types across reassignment. Common decimal arithmetic, rounding, and coalescing now propagate result scales and preserve division guard digits. Common expression precision descriptors are derived from operand shapes, and SUM/AVG distinguish untyped NULL and approximate/text inputs from exact numeric inputs; other prepared mutation shapes, expression families, and values beyond System.Decimal precision remain incomplete ([evidence](torture/findings/2026-10-06-prepared-parameter-repreparation.md#direct-user-variable-references)) | medium | divergence |
| Literal and expression charset identity | literals retain their charset, collation, coercibility, and binding context | broader stored-program binding, other quoted-string conversion contexts, non-Unicode/UCS-2 byte handling, definition rendering, and expression charset inference remain incomplete; [valid binary-literal `CONVERT ... USING` decoding](torture/findings/2026-10-11-convert-binary-literal-charset.md), introduced UTF-8/16/32 and audited SJIS/CP932/Big5/GBK/EUC/GB2312/GB18030 hex/bit validation, fixed-width padding, audited ASCII/UCS-2/UTF8MB3 byte preservation, audited encoded reversal, slicing and CONCAT, derived-prefix and audited text-storage conversions (including UCS-2 surrogate code units, length limits, and ASCII diagnostics), and preparation warning lifetimes are [native-verified](torture/findings/2026-10-08-introduced-encoding.md); [audited invalid-byte `CONVERT ... USING` warnings and outputs](torture/findings/2026-10-11-convert-binary-literal-charset.md) now follow UTF-8MB3/4, UTF-16/32, ASCII, UCS-2, audited incomplete multibyte legacy sequences, and the single-byte high-byte matrix, including audited source-to-text and source-to-binary conversions for single-byte, legacy multibyte, and UTF-16/32 values and target-byte preservation for text inputs, while other contexts remain open; [audited CAST AS CHAR CHARACTER SET](torture/findings/2026-10-11-cast-char-charset.md) retains target bytes, collation, and explicit text/binary-width diagnostics; source-expression collations and coercibility now survive the audited view, derived, join, UNION, and ROLLUP paths ([native contracts and boundaries](torture/findings/2026-10-08-text-literal-charsets.md)) | low | divergence |
| Cursor storage | materialized temporary tables spill from memory to disk | read-only, forward-only cursors retain their materialized rows in session memory until exhaustion, reset, close, or commit | low (large concurrent cursors) | divergence |
| Session state tracking | schema, system-variable, generic state, transaction, and GTID trackers | schema, configured system-variable, generic state-change, transaction-characteristic, and transaction-state blocks are encoded in final OK packets; GTID blocks remain absent because fsdb has no binlog | low | subset |
| Diagnostics coverage | warnings from conversions, truncation, deprecated syntax, and storage engines | statement errors, ignored INSERT/CHECK rows, non-strict integer/ENUM/SET/charset coercions, DECIMAL scale-loss notes, declared text/binary truncation, functional-index, numeric-aggregate, and [audited Boolean-context conversion conditions](torture/findings/2026-10-08-predicate-conversion.md), conditional DDL, ignored physical-directory options, unknown-engine substitution, GROUP_CONCAT truncation, deprecated numeric displays, `utf8` aliases and explicit `utf8mb3` declarations/conversions, plus `SQL_CALC_FOUND_ROWS`, `FOUND_ROWS()`, and ODKU `VALUES()` are captured; [trigger warning lifetimes and RESIGNAL condition order](torture/findings/2026-10-08-trigger-warnings.md) are covered; [audited integer CAST and conditional warning behavior](torture/findings/2026-10-08-integer-casts.md) is covered; [audited duplicate-key messages](torture/findings/2026-10-08-key-diagnostics.md) retain the base table and key; [audited missing-object diagnostics](torture/findings/2026-10-08-missing-table.md) preserve database/table identity and distinguish 1049/1051/1146; [single-column ALTER coercion conditions](torture/findings/2026-10-08-alter-coercion.md) preserve live row ordinals and stop at the first duplicate; [audited multi-column ALTER conditions](torture/findings/2026-10-09-alter-row-order.md) follow final-column order and preserve every error from the first failing row; [audited expression-assignment deprecation warnings](torture/findings/2026-10-09-assignment-deprecation.md) preserve syntax counts and preparation timing; [audited foreign-key failure messages](torture/findings/2026-10-09-foreign-key-validation.md) include constraint details; [audited foreign-key name/index collision diagnostics](torture/findings/2026-10-09-foreign-key-collisions.md) are covered; ALTER temporary-table identities, broader conversion contexts, and other warning producers remain divergent; [constant division-by-zero warning multiplicity](torture/findings/2026-10-10-numeric-constant-bounds.md) now follows indexed, empty-indexed, scan, projection, and audited Boolean-branch predicates; deeper conditional combinations remain open; [audited eliminated WHERE branches](torture/findings/2026-10-10-elided-where-bindings.md) bind columns and functions and reject aggregate misuse even on empty tables; audited constant indexed `IF` and `CASE` bounds emit MySQL's conversion-warning counts for both hit and miss results | low | divergence |
| System variables | hundreds live | common connector, limit, transaction, password-policy, week-format, and fixed-offset, `SYSTEM`, and catalog-backed named time-zone variables are live; most others are inert or absent. `sql_safe_updates` blocks audited UPDATE and DELETE statements without an indexed predicate or LIMIT, accepts ON/OFF session settings, and covers [single-target writes filtered through indexed inner and audited outer joins, including `USING` and `NATURAL` keys, equalities in `WHERE`, source-local `ON` filters including null-rejected RIGHT JOIN writes, three-valued constant conditions, and two-target key filters](torture/findings/2026-10-10-safe-update-joined-mutations.md), including uniquely owned bare lookup columns, source-local ranges, IN, null tests, and Boolean combinations; broader optimizer-dependent join forms remain open. [`sql_select_limit`](torture/findings/2026-10-11-sql-select-limit.md) now caps top-level SELECT/UNION and audited SELECT-shaped metadata output, respects explicit LIMIT and prepared execution, and leaves mutation sources and nested subqueries unbounded; EXPLAIN SELECT now shows the implicit zero-limit plan in traditional, JSON, and TREE formats and a nonzero limit node in TREE; traditional and TREE UNION zero-limit plans now distinguish materialized DISTINCT or globally ordered results from streaming UNION ALL; the JSON `union_result` hierarchy covers plain branches, audited materialized derived SELECTs with explicit LIMIT, and simple scalar projection subqueries under their owning SELECT or UNION branch, including audited materialized derived sources, audited dependent WHERE scalars under physical or materialized sources in SELECT and UNION branches, including mixed projection/WHERE ownership, and simple dependent HAVING/ORDER BY or wrapped projection scalars under their grouping, ordering, or DISTINCT operation, including audited ordering-over-grouping, single-scalar DISTINCT-and-ordering cases using an alias or ordinal, and independent single-table HAVING/ORDER BY scalar placement, including audited ordering over indexed grouping, a duplicate-prone DISTINCT projection ordered by an independent scalar, and audited dependent scalar combinations across projection, WHERE, HAVING, and ORDER BY, including grouped four-clause plans; mergeable/lateral/derived-set, broader independent HAVING/ORDER BY, other DISTINCT/ordering and multi-clause cases, and broader expression-subquery nesting, MySQL cost details, and exact ANALYZE presentation remain open. `div_precision_increment` controls division and AVG and is retained by prepared statements ([oracle](torture/findings/2026-10-06-prepared-parameter-repreparation.md#division-precision-increment)). `max_execution_time` settings, audited SELECT deadlines, scalar interruption, and transaction preservation work; audited timeout-hint precedence, preparation diagnostics, and routine-loading warning lifetimes work, while broader hint contexts and extreme-duration parity remain open ([native timeout contract](torture/findings/2026-10-08-select-timeout.md)). `system_time_zone` retains its static bootstrap label | medium | divergence |

The [audited typed `CONVERT(expr, type)` forms](torture/findings/2026-10-11-cast-char-charset.md)
share `CAST` behavior for character targets, including charset and width, and
for `SIGNED`. Bare and explicit-width `BINARY` casts now preserve byte width,
padding, truncation warnings, and audited wire metadata; broader cast
families and source expression shapes remain open. Audited non-`CHAR`
charset clauses are rejected with MySQL's syntax code before charset lookup.
Audited `NCHAR`/`NATIONAL CHARACTER` and `CHAR ASCII`/`CHAR UNICODE` casts
retain their target bytes and syntax-specific deprecation warnings.
Audited `CHAR BINARY` combinations now retain the target charset's `_bin`
collation and report modifier warnings in source order; invalid duplicate or
conflicting modifiers still fail with MySQL's syntax code.
Oversized explicit [CHAR cast widths](torture/findings/2026-10-11-cast-char-charset.md)
now return NULL with MySQL's packet-limit warning before source evaluation,
including national, binary-attribute, and binary-charset targets.
Zero-width CHAR/NCHAR casts retain MySQL's empty result and truncation warning;
negative widths now fail as syntax instead of reaching evaluation. Explicit
CHAR and BINARY cast widths now accept the unsigned 32-bit range, return the
packet warning above `max_allowed_packet`, and reject larger widths with 1439;
multibyte character targets reject declared byte widths over the same ceiling
with 1690 before applying the packet limit.
The [audited CAST target grammar](torture/findings/2026-10-11-cast-target-grammar.md)
now rejects column-only type spellings for both CAST and typed CONVERT, while
`CHARACTER(n)` retains its width; remaining source expression shapes and
conversion diagnostics are still open. FLOAT, TIME, and DATETIME target
precision ceilings now return MySQL's early 1426 diagnostic in both forms;
audited YEAR casts now distinguish text zero from numeric zero, return NULL
with MySQL's invalid/out-of-range warnings, and warn on trailing text;
audited date/datetime/timestamp, TIME, and bare bit/hex sources retain their
distinct year and numeric-origin behavior;
audited TIME casts now return NULL with warning 1292 for invalid text and
numeric overflow, accept a valid time prefix with a truncation warning, parse
`HH:MM`, and clamp overflowing text with warning 1292; leading and trailing
space delimiters now produce MySQL's 4096 warning on audited inputs, and
the audited one- or two-space internal delimiter cases distinguish a retained
time prefix from a NULL result; bit/hex literals and stored BIT/VARBINARY
sources now parse their bytes as text and escape nonprintable warning bytes;
audited binary-result TIME warnings now escape embedded NUL and control bytes,
while text-result warnings stop at NUL; broader delimiter grammar, binary
high-byte previews, and source expressions remain open;
audited DECIMAL precision/scale limits follow MySQL's validation order and
source-expression labels, including the zero-precision default. Negative
FLOAT, TIME, DATETIME, and DECIMAL target precisions now fail as syntax in
both CAST and typed CONVERT. Audited DECIMAL CAST values now warn on invalid
or partially consumed text and clamp rounded overflow to the target precision,
using the projection's source label or alias in the range warning; larger
numeric domains beyond .NET decimal precision remain open.
[DOUBLE conversions and DECIMAL writes](torture/findings/2026-12-15-decimal-key-comparisons.md#conversion-and-overflow)
preserve distinct keys above `2^53` and check column precision after rounding.
The audited `INSERT IGNORE` paths clip overflow before duplicate-key lookup.
Audited finite text beyond .NET decimal precision, such as `1e29` cast to
`DECIMAL(10,2)`, now clamps with MySQL's range warning; audited exponents
past the 81-digit expansion boundary retain both conversion warnings before
the range warning. General wide DECIMAL values remain open.
Audited DOUBLE and FLOAT CAST text inputs now retain MySQL's numeric-prefix
warnings; overflowing DOUBLE text clamps to the signed maximum with warning
1292, while overflowing FLOAT text raises 1690. Other source types and numeric
conversion contexts remain open.
Audited numeric CAST text prefixes now use ASCII digits, matching MySQL for
mixed Unicode-digit and fullwidth-digit input.
Audited introduced binary strings and results of `CAST(... AS BINARY)` now
use numeric prefixes for DOUBLE and DECIMAL casts, with their distinct warning
behavior; broader binary-expression sources remain open.
Audited VARBINARY/BLOB column casts now retain their distinct DOUBLE and
DECIMAL warning behavior; other binary-derived expressions remain open.
Numeric CAST warning text from audited fixed-width BINARY padding and high
bytes now uses MySQL's `\xHH` byte escapes.
Audited computed binary strings now share the quiet DECIMAL truncation policy
seen with explicit binary casts; other expression producers remain open.
Audited binary `IF`, `CASE`, `NULLIF`, and source-free scalar-subquery DECIMAL casts now
retain regular truncation warnings, distinct from quiet `COALESCE`, `IFNULL`,
and byte-string functions; broader expression families remain open.
Derived-table and CTE columns now keep the distinct binary-column DECIMAL
warnings for audited literal and computed sources, while projected stored
BLOB values remain quiet; other source boundaries remain open.
Audited scalar subqueries with a `FROM` source now use quiet binary DECIMAL
and DOUBLE conversion, distinct from source-free scalar subqueries.
Audited NUL-containing text casts stop warning previews at the NUL; binary
casts retain the distinct `\x00` representation.
Audited numeric CAST warning arguments now stop after 128 encoded bytes,
including UTF-8 text cut mid-character; other source/client charset
combinations remain open.

The [audited missing-function diagnostics](torture/findings/2026-10-10-missing-function-dml.md)
now resolve unqualified calls against the selected database in common
expression-bearing reads, mutations, `DO`, and `SET`; absent database context
returns 1046 even for qualified-table mutations.
[View-definition and CTAS function binding](torture/findings/2026-10-10-view-function-binding.md)
now rejects missing functions before publication while preserving valid builtin
and stored-function calls. Cross-schema views validate an unqualified function
against the selected creation schema, then resolve it in the target schema at
read time; a missing target function produces MySQL's view error 1356.
[Existing stored functions without a selected database](torture/findings/2026-10-10-existing-function-no-database.md)
also follow MySQL's 1046 rule in the audited expression statements, while
qualified calls and qualified view reads remain valid.
Qualified stored routines now resolve their nested unqualified function calls
in the routine definition schema, including calls from a session with no
selected database or another selected schema.
[Prepared stored-function schema binding](torture/findings/2026-10-10-prepared-function-schema.md)
now validates names at preparation and retains the preparation schema across
later `USE` changes in the audited text and binary paths.

## 13. Authentication and privileges

The account catalog follows MySQL 8.4's `mysql.user` column order and includes
a root bootstrap account. New credentials use salted
`caching_sha2_password` hashes; explicit accounts can retain the deprecated
`sha256_password` or `mysql_native_password` transforms.

Account DDL covers locks, expiry, history, reuse intervals, current-password
rules, resource limits, mergeable JSON attributes or comments, and transport
policy from `REQUIRE SSL` through exact X509 subject, issuer, and cipher
attributes. Default password policies inherit live global variables, while
retained hashes use `mysql.password_history` and follow account persistence,
rename, and drop lifecycle.

Static and dynamic grants apply at global, database, table, and column scope.
Grant option is checked at the target level, unknown privileges fail closed,
and denials retain MySQL's level-specific error shapes.

Roles support admin option, transitive inheritance, default and session
activation, mandatory roles, login activation, metadata visibility, and catalog
cleanup. Proxy grants are target-specific and persist in
`mysql.proxies_priv`.

Privilege discovery recurses through subqueries, derived tables, and CTEs.
Metadata visibility, view security, PROCESS-scoped process control, and trigger
privileges use the same authorization model. Grant data persists through
ordinary row operations.

`SHOW DATABASES` and `SHOW TABLES` filter by visibility. `DROP TRIGGER` resolves
its subject table before checking the `TRIGGER` privilege.

| Gap | MySQL 8.4 | fsdb | Impact | Class |
|---|---|---|---|---|
| External authentication providers | component-provided LDAP, Kerberos, WebAuthn, socket, and service-specific identity plugins | the built-in `caching_sha2_password`, `sha256_password`, and `mysql_native_password` plugins are available; external provider loading is absent | low (specialized accounts) | refusal |
| Hostname accounts | forward-confirmed reverse DNS matching | numeric peer addresses plus the loopback `localhost` alias; DNS names are not trusted | low | divergence |
| Proxy identity selection | authentication plugins can map a login to an authorized proxied account | proxy declarations, target-specific grant-option delegation, lifecycle cleanup, persistence, and `SHOW GRANTS` lines work; fsdb's built-in plugins never return an alternate identity and there is no pluggable authentication provider | low | refusal |
| System-table coverage | mysql.* tables with engine-maintained contents | MySQL 8.4 table schemas preserve column order, types, nullability, key membership, defaults, and generated columns alongside fsdb's stored-object catalogs; stock optimizer-cost and group-replication configuration/action rows are present, but native catalog collations and engine-maintained help, log, GTID, InnoDB-statistics, procedure-grant, NDB, and replication-channel rows still differ or remain empty unless ordinary fsdb DML populates them | low | divergence |

## 14. Metadata, server administration, logging, replication

Viewer-scoped `INFORMATION_SCHEMA` surfaces cover schemas, tables, columns,
indexes, constraints, views, triggers, processes, engines, charsets, collations,
extensions, geometry, privileges, roles, dependencies, keywords, plugins, user
attributes, and the supported optimizer and physical-engine metadata shapes.

MySQL-native `mysql.*` schemas and fsdb catalogs are directly queryable. SHOW
and DESCRIBE cover object definitions, status, privileges, process state,
variables, diagnostics, and live byte accounting. Mysqldump's key toggles are
accepted as no-ops.

Server administration covers MySQL-format option files, scoped KILL checks,
and live limit reporting. `SHOW STATUS` exposes the `Com_*` registry and updates
each implemented command family, including prepared statements, XA, HANDLER,
routines, events, and administrative probes.

`SHOW CREATE TABLE` and `SHOW INDEX` share [MySQL key ordering](torture/findings/2026-12-15-replace-key-order.md).
The primary key leads, followed by unique, ordinary and full-text keys.
Within unique keys the ordering accounts for nullability, prefixes and
functional parts. Adding a unique key after a generated foreign-key index
places the unique key first. The storage order of the catalog stays intact.

[System view column labels](torture/findings/2026-12-15-joined-outer-view-keys.md#metadata-visible-to-clients)
follow MySQL's casing rules per table. Explicit aliases win.
`INFORMATION_SCHEMA.VIEWS` exposes `IS_UPDATABLE` and `CHECK_OPTION` as
enumerations in the catalog.

| Gap | MySQL 8.4 | fsdb | Impact | Class |
|---|---|---|---|---|
| INFORMATION_SCHEMA breadth | INNODB_*, KEYWORDS, PLUGINS, spatial-reference catalogs, and usage views | MySQL 8.4's catalog names are present. `INNODB_TRX` projects active transaction identity, lifecycle, isolation, checks, logical write weight, and held row stripes; fields that require InnoDB's lock-memory and scheduling internals remain zero or NULL. Other InnoDB dictionary views project live table, column, index, statistics, and virtual-column metadata; physical diagnostics return truthful empty rowsets where fsdb has no matching buffer-pool, tablespace, compression, or metrics subsystem. `ST_SPATIAL_REFERENCE_SYSTEMS` exposes SRID 0 and fsdb's audited EPSG subset rather than MySQL's full registry | low | divergence |
| Table statistics | estimates refreshed by ANALYZE TABLE | [Cached row and index-prefix estimates, session expiry, ANALYZE refresh, and recovery](torture/findings/2026-10-10-table-statistics.md) match the audited lifecycle; zero-expiry index reads can differ because InnoDB samples from state fsdb does not model. [Table-size metadata](torture/findings/2026-10-11-table-size-metadata.md) now shares a bounded-sample, page-rounded payload estimate across `INFORMATION_SCHEMA.TABLES` and `SHOW TABLE STATUS`, including the empty-table page and row-estimate-based average; it does not model InnoDB page splits or retained allocations, and exact row counts can differ from InnoDB samples. TablePlus shows a blank secondary-index size for the [audited table](torture/findings/2026-11-26-tableplus-compatibility.md#index-size-in-the-table-inspector) | low | divergence |
| Optimizer cost overrides | `mysql.server_cost` and `mysql.engine_cost` values feed plan costs after `FLUSH OPTIMIZER_COSTS` | both tables expose MySQL's bootstrap rows, generated defaults, and mutable override columns; fsdb's shape-driven planner does not consume their overrides | low | divergence |
| SHOW STATUS counters | Com_*, Innodb_*, Slow_queries, … | `Com_*` names have distinct session/global values and supported commands are live; [`Slow_queries` and fractional `long_query_time`](torture/findings/2026-10-10-slow-query-status.md) track completed text, prepared, and load statements including upload/file-read time and failed local uploads, and the global count appears in `COM_STATISTICS`, which counts itself as a question; [`Threads_running`](torture/findings/2026-10-10-running-thread-status.md) reflects active connections and the enabled scheduler; [global wire-byte totals](torture/findings/2026-10-11-global-wire-byte-status.md) include every connection while session totals remain local and `FLUSH STATUS` resets all active sessions' byte counts. [Connection attempts, aborted connection setup and established clients, the concurrent-connection high-water mark, and uptime since the last status flush](torture/findings/2026-10-11-connection-status-counters.md) now report live process values in both scopes. Wider engine/latency families remain absent ([`InformationSchema.fs`](src/Fsdb/Engine/InformationSchema.fs)) | low | divergence |
| Logging | general log, slow log, error-log file | With `log_output=TABLE`, `mysql.general_log` records text queries, SQL/binary preparation and execution, successful wire Connect/Init DB/Quit events, `Field List` requests including failed lookups, and `Statistics`/`Debug` requests independently of the issuing transaction. `mysql.slow_log` now records completed text and binary prepared statements over `long_query_time`, including failures; scalar reads, single-table scans, `INSERT … SELECT` source reads, single-table UPDATE/DELETE, audited single-table FULLTEXT posting, explicit-sort, grouped SUM/GROUP BY, and index-only COUNT(*) and non-null literal/column reads, and audited two-source full-text-to-indexed-owner joins, including Boolean first-match and selective unbounded reversed-source planning, and audited inner/outer indexed and scan-shaped joins (including simple scan-shaped left equi-joins with early LIMIT, audited indexed right-side ON filters, and indexed two-table left joins with null-rejecting WHERE filters and audited OR/IN/BETWEEN/negated-range/integer-inequality bounds) count examined candidates, while other join shapes, broader full-text joins (including complex reversed predicates and multi-source cost choices) and broader full-text aggregate expressions, and other mutations need broader accounting and lock time is currently zero. `NONE` suppresses output. FILE logging is explicitly refused when enabled; other wire commands and an error-log file remain open. Diagnostics go to credential-redacted stderr ([`Log.fs`](src/Fsdb/Foundation/Log.fs), [general-log oracle](torture/findings/2026-10-11-general-log-baseline.md), [slow-log oracle](torture/findings/2026-10-11-slow-log-baseline.md)) | low | partial/refusal |
| Native `mysqldump` startup | `net_read_timeout` and `net_write_timeout` accept session assignments | `net_write_timeout` rejects the dump preamble with 1229, leaving an empty file in both the 8.4.11 command-line client and TablePlus Backup ([evidence](torture/findings/2026-11-26-tableplus-compatibility.md#native-mysqldump-startup)) | medium | refusal |
| Restore of triggers with an explicit definer | `CREATE DEFINER=account TRIGGER` is accepted for an authorized account | the server returns 1064 for plain SQL and MySQL's dump syntax. TablePlus Restore can leave loaded rows and a placeholder view when it stops at the trigger ([evidence](torture/findings/2026-11-26-tableplus-compatibility.md#tableplus-restore-of-a-native-dump)) | medium | refusal |
| `KILL QUERY` session lifetime | interrupt the statement while retaining the connection and prior transaction work | the tested text queries close the victim connection and roll back its transaction. TablePlus Process List and the command-line client reproduce the same behavior ([evidence](torture/findings/2026-11-26-tableplus-compatibility.md#killing-a-running-query-closes-its-connection)) | medium | divergence |
| Replication | binlog, GTID, source/replica channels | no replication execution; REPLICATION privileges are vocabulary only and internal WAL is not a binlog; native catalog schemas and stock group-action configuration rows exist for metadata compatibility | architectural | refusal |

## 15. Differential-testing and performance tails

The [Laravel application compatibility probe](torture/findings/2026-10-16-real-app-compatibility.md)
ran migrations and selected feature tests from Reflow, Boatflow, Chatflow,
Spamcalls, and Sysflow against isolated fsdb databases. It exposed a
stack-overflowing prepared bulk-insert binder, now covered by a 3,000-marker
regression. An overlapping three-app run also produced a 50-second metadata
lock wait. A [focused cross-database lock-scope regression](torture/findings/2026-10-16-real-app-compatibility.md)
isolated a qualified-foreign-key validation amplifier; unrelated writes now
avoid the parent database slot, and the three application files subsequently
overlapped successfully. Broader concurrent workloads remain to measure. The
`crescat-website` migration stops at partial-index syntax rejected by both
fsdb and MySQL 8.4.

The [null-rejected OR join snapshot](benchmarks/results/2026-10-11-null-rejected-or-join.md)
compares the indexed-union handoff with its prior revision on native servers.
The focused fsdb query fell from about 4.63 ms to 0.18 ms at 1,000 users and
5,000 orders; the same-run point-select control stayed near 0.17 ms.

The [safe-update join snapshot](benchmarks/results/224915e6-safe-update-joins.md)
checks the recent joined UPDATE work on native same-host servers. Rejected
joined updates reached about 0.20 ms on fsdb and 0.05 ms on MySQL in the
last measured block; the control and mutation workloads drifted across
blocks, so the snapshot is a profiling baseline rather than a regression
claim.

The [line-interpolation wire snapshot](benchmarks/results/2026-10-10-line-interpolation.md)
compares the recent spatial functions with a simple-query control on native
fsdb and MySQL 8.4.11. Fixed overhead dominates the short cases, but the
control's variation prevents a precise relative-performance claim.

The [spatial topology wire snapshot](benchmarks/results/2026-10-11-spatial-topology-latency.md)
compares `ST_Crosses` and `ST_Overlaps` with matching `ST_Intersects` controls
on native servers. After warmup, the new predicates are near their controls;
large early drift and no pre-change baseline prevent a regression claim.

The [BIT/binary foreign-key update snapshot](benchmarks/results/2026-10-09-foreign-key-bit-binary.md)
adds a same-type control for the recently corrected byte-key path. Its short
run is too noisy to identify a lookup penalty; a durability-matched scaling
measurement remains open.

The [UPDATE IGNORE batching comparison](benchmarks/results/4ebf5f82-update-ignore-batching.md)
removes the measured per-row publication regression for updates without
triggers, incoming foreign keys, or custom-function calls. The valid 5,000-row
workloads take 73–74% less time and allocate 56–57% fewer bytes, with stable
plain-UPDATE controls. The excluded execution paths retain per-row publication
and are not claimed improved.

The remaining campaigns include planner and numeric-expression overhead.
Indexed joins, equality/`IN`, and secondary ranges retain measurable fixed
overhead compared with MySQL. The [numeric-expression snapshot](benchmarks/results/c29d188d-numeric.md)
also records higher scalar-subquery/prepared-expression latency and larger
text-to-number aggregate scan costs. Its repeatability check passes, but
between-run variation and the absence of a pre-change baseline limit it to
profiling guidance rather than a regression claim.

The [current Release point-lookup allocation comparison](benchmarks/results/2026-10-11-current-point-lookup-allocation.md)
measured about 35 KiB per pre-parsed executor call and 95–102 KiB per warmed
text or reused prepared handler call. A sampled trace ranked execution-context
and `AsyncLocal` map objects among the largest families. Moving two synchronous
execution-limit scopes to thread-local storage reduced handler allocation by
about 3.8–4.7 KiB per call on that fixture; a latency gain and the remaining
fixed-cost gap are unproven.

A [follow-up Release comparison](benchmarks/results/2026-10-11-thread-scoped-variable-context.md)
uses thread-local variable and interval-time-zone scopes for synchronous
QueryHandler execution while retaining the public asynchronous scopes.
Warmed text and reused prepared handler allocation fell by about 6.5 and
6.2 KiB per call on the fixed lookup fixture. The short latency runs still
do not establish a speedup.

The [next Release scope comparison](benchmarks/results/2026-10-11-thread-scoped-function-database.md)
uses a thread-local function-database scope for synchronous QueryHandler
execution while preserving the public asynchronous scope. Warmed text and
reused prepared handler allocation fell by about 1.4 and 3.2 KiB per call;
short-run latency remained inconclusive.

The [empty stored-function registry comparison](benchmarks/results/2026-10-11-empty-stored-function-registry.md)
then avoided temporary session records when the stored-function catalog is
empty. Warmed text and reused prepared handler allocation fell by about
1.2 and 1.0 KiB per call on the same fixture. The populated-catalog path
still decorates and restores the session; short-run latency is inconclusive.

The [synchronous trigger-executor scope comparison](benchmarks/results/2026-10-11-thread-scoped-trigger-executor.md)
replaced an internal `AsyncLocal` callback scope with an exception-restoring
thread-local one. Warmed text and reused prepared handler allocation fell by
about 1.3 and 1.7 KiB per call, with concurrent trigger sessions covered by
a regression. Short-run latency remains inconclusive.

The [synchronous division-precision scope comparison](benchmarks/results/2026-10-11-thread-scoped-division-precision.md)
then retained the public task-flowing scope while moving prepared QueryHandler
work to a thread-local scope. Reused prepared handler allocation fell by
about 1.0 KiB per call on the fixed lookup fixture; short-run latency did
not establish a change.

The [stored-function session scope comparison](benchmarks/results/2026-10-11-thread-scoped-stored-function-session.md)
moved another internal, synchronous statement scope to thread-local storage.
Warmed text and reused prepared handler allocation fell by about 1.5 and
1.3 KiB per call. Nested and concurrent function-session regressions pass;
short-run latency remains inconclusive.

A [three-run indexed constant-bound snapshot](benchmarks/results/2026-10-10-constant-index-bounds.md)
finds fsdb's fixed primary-key lookup around 220–248 µs versus MySQL's
41–43 µs. `ROUND(PI())` and `BIT_COUNT(7)` lookups fall within the run-to-run
variation of that control, so the shared lookup/query pipeline is the next
profile target rather than a proven expression-folding regression.
An [in-process decomposition](benchmarks/results/2026-10-10-point-lookup-pipeline.md)
places parsing, execution, and session handling at about 24, 12, and 85 µs
for the fixed lookup; their allocations are about 70, 39, and 254 KB per call.
The stages are measured separately; their unexplained session-path cost
motivated the next profile.

A [prepared-lookup follow-up](benchmarks/results/2026-10-11-embedded-registry-cache.md)
identified per-statement function-registry construction as a major cost. A
session-input cache reduced the independent validator's prepared typed lookup
from about 95 to 68 µs and from about 322 to 132 KB per call while preserving
changing session function values. The remaining allocation and wire-path
overhead still need profiling; this does not close the broader point-lookup
performance gap.
A [current project-backed stage profile](benchmarks/results/2026-10-11-point-lookup-pipeline.md)
puts the fixed text-handler lookup near 50 µs and 109 KiB per call on its
same-process fixture; separate parser and pre-parsed executor actions take
about 26 and 13 µs. The warmed text handler reuses a cached AST, so its
per-call cost excludes standalone parsing. Statement handling and execution,
plus a separate prepared-result profile, are the next measured targets.
A [same-fixture reused prepared profile](benchmarks/results/2026-10-11-prepared-point-lookup.md)
puts cached text and prepared handling near 50 and 47 µs per call, with about
109 and 116 KiB allocated. The small latency difference is noisy; both paths
prompted an allocation profile before changing runtime code.
An [allocation trace and exact-integer probe follow-up](benchmarks/results/2026-10-11-indexed-probe-fastpath.md)
removed warning-suppressed coercion for already in-range signed `INT` and
`BIGINT` equality probes. It saves about 3.4 KiB per call on the shared
fixture; the separate-run latency comparison is inconclusive. The larger
statement and execution allocation gap remains open.
A [single-value global-variable lookup follow-up](benchmarks/results/2026-10-11-global-variable-lookup.md)
avoids rebuilding all live defaults for each missing GLOBAL override. It
removes about 10.4 KiB per lookup call on the same fixture while preserving
live limits, store defaults, and explicit overrides. The residual allocation
and cross-process latency gap remain open.
An [unchanged SQL-mode follow-up](benchmarks/results/2026-10-11-sql-mode-reparse.md)
avoids parsing and rebuilding the current execution settings when a prepared
statement reapplies identical mode text. It saves about 1.1 KiB per call on
the shared fixture; separate-process timings do not establish a latency gain.
An [immutable planner-set follow-up](benchmarks/results/2026-10-11-planner-foldable-set.md)
shares the foldable builtin names across constant evaluators, removing about
5.1 KiB per prepared lookup on that fixture. Residual allocations remain
substantial, and separate-process timings do not establish a latency gain.
A [view-dependency lookup follow-up](benchmarks/results/2026-10-11-view-dependency-lookup.md)
avoids rebuilding the stored-view map for ordinary physical-table reads. It
saves about 1.2 KiB per cached text lookup and 1.8 KiB per prepared lookup
on the same fixture; view lock dependencies retain their tested behavior.
A [default `sql_select_limit` hot-path comparison](benchmarks/results/2026-10-11-select-limit-hotpath.md)
found that the first helper added about 152 B per cached text lookup and
120 B per reused prepared lookup on warmed process medians. A direct,
allocation-light helper reduced the measured excess to about 36 B and
52 B respectively; the short process runs do not establish a latency change.

A [same-host indexed-conjunction snapshot](benchmarks/results/6aaef020-quick.md)
on 10,000 users measures fsdb at about 0.60 ms with either two usable indexes
or one, versus 6.56 ms for the scan-shaped expression; MySQL takes about
0.15–0.16 ms on the indexed forms and 1.57 ms on the scan. Three measured
iterations and a broad confidence interval make this a profile target, not
evidence that index intersection itself improves this workload.

The [numeric aggregate decomposition](benchmarks/results/2026-10-10-numeric-aggregate-components-baseline.md)
isolates most of the 10,000-row gap to text casts feeding SUM/AVG rather than
the integer SUM or COUNT control. In an [A/B baseline](benchmarks/results/2026-10-10-numeric-cast-ab-baseline.md)
and [fixed run](benchmarks/results/2026-10-10-numeric-cast-ab-fixed.md),
skipping repeated expression-metadata inference for a direct integer column
reduces `SUM(CAST(age AS CHAR))` from about 52 to 32 milliseconds (38%). The
[combined follow-up](benchmarks/results/2026-10-10-numeric-aggregate-components-fixed.md)
falls from about 166 to 117 milliseconds (30%); the plain `SUM(age)` control
remains about 4 milliseconds. MySQL stays near 1.15 milliseconds for the
single cast aggregate and 2.25 milliseconds for the combined query, so
text-to-number conversion and aggregate execution remain large scale gaps.
The mode-matched native MySQL 8.4.11 contract run passed 123 cases and
16,517 steps after the change; the pinned Linux mode-0 run reported only its
nine previously documented identifier-case differences.

An [original-parser](benchmarks/results/2026-10-10-numeric-parser-baseline.md)
versus [whole-number fast-path](benchmarks/results/2026-10-10-numeric-parser-fast.md)
comparison did not isolate the regex as the dominant cost: the single-cast
query measured about 31 milliseconds in both runs, while the combined query's
small difference overlaps short-run variation. The fast path was discarded;
the regex was not the main remaining cost.

A server-side runtime sample instead exposed repeated storage coercion and
diagnostic-scope setup for numeric `CAST(... AS CHAR)` values. Returning the
same text directly for those values, while retaining storage coercion for
other cast inputs, reduces the [10,000-row same-host comparison](benchmarks/results/2026-10-10-numeric-char-cast-fast.md)
from roughly 31 to 13 milliseconds for the single cast aggregate and from
roughly 108 to 55 milliseconds for the combined query. The plain integer SUM
control remains near 4 milliseconds. MySQL remains around 1.1 and 2.3
milliseconds respectively, so row preparation and aggregate evaluation still
warrant profiling. The native MySQL 8.4.11 contract lane passed all 123 cases
and 16,517 steps with zero differences after this change.

The next profile found that DISTINCT numeric aggregates opened a diagnostic
suppression scope for every converted value. A quiet conversion path preserves
expression warnings while omitting only numeric-conversion warnings. In the
[same-host baseline](benchmarks/results/2026-10-10-numeric-distinct-quiet-baseline.md)
and [changed run](benchmarks/results/2026-10-10-numeric-distinct-quiet-fixed.md),
`SUM(DISTINCT CAST(age AS CHAR))` falls from about 31 to 15 milliseconds,
and the combined text-numeric query falls from about 54 to 38 milliseconds.
The ordinary cast SUM and MySQL controls remain stable; DISTINCT input
materialization and non-DISTINCT aggregate evaluation remain scale gaps. The
native MySQL 8.4.11 contract lane again passed all 123 cases and 16,517 steps
with zero differences.

The [window snapshot](benchmarks/results/01e61930-windows.md) identifies offset
RANGE boundary lookup and stored-function window inputs as profiling candidates.
Smaller-size controls exceed the repeatability threshold under competing host
load, so its raw timings do not establish a regression or speedup.

The [post-compatibility comparison](benchmarks/results/10d2a1d8-windows.md)
provides a saved fsdb baseline with alternating target order. The subsequent
[RANGE boundary search measurements](benchmarks/results/range-boundary-search.md)
show a large reduction from replacing partition scans with binary searches
for compatible key domains. Mixed domains retain the scan fallback.
[Stored-function definition caching](benchmarks/results/stored-function-definition-cache.md)
removes repeated syntax parsing and roughly halves latency in the measured
window workload with function inputs. Function execution and aggregate/expression overhead
remain substantially above MySQL; shared-host load and control drift limit
precise timing claims.

Unless an artifact header says otherwise, the linked planner profiles compare
native in-memory fsdb with native durable MySQL. They expose query-shape and
scaling differences, not deployment-equivalent write cost. Durable write claims
require the matched WAL/durable pair produced by `just bench-durable`.
A [focused matched pair](benchmarks/results/c399e5d0-durable-write-pair.md)
records two native ShortRuns of sixteen sequential autocommit inserts with
WAL-backed fsdb and durable MySQL 8.4.11; the broader gate did not complete
on the disk-constrained host.

The [composite-prefix profile](benchmarks/results/582cff7-quick.md) compares a
maintained left-prefix lookup with an expression-forced scan on the same data.
It confirms that the bounded access path removes the scan cliff while also
showing the remaining per-candidate gap to MySQL.

The [correlated composite-prefix profile](benchmarks/results/b2b0bca-quick.md)
measures the same access shape through a pass-through derived table and includes
an executor control. The follow-up
[text-prefix cardinality profile](benchmarks/results/a50142b-quick.md) shows the
fully covered `COUNT(*)` path reading a compatible index bucket directly.
Collation-changing and coercive comparisons deliberately retain row evaluation.

The [correlated planner baseline](benchmarks/results/b9a6895-quick.md) covers
nested derived tables, chained CTEs, source filters, and range predicates.
Equality probes retain a small fixed setup cost; the filtered and range shapes
already avoid the scan cliff on the recorded corpus.
The [October 14 repeat check](benchmarks/results/2026-10-14-correlated-quick-check.md)
finds the bounded derived and CTE equality queries around four times MySQL's
whole-query latency in its stable quick-run pair; a point-lookup control also
lags, so that ratio is not an isolated correlated-planner cost.
The [October 21 current-head check](benchmarks/results/2026-10-21-correlated-planner-current-check.md)
repeats those queries and the point control across three ShortRuns. Derived
equality stays near 1 ms on fsdb, while noisy MySQL and point controls still
do not isolate a correlated-planner regression or justify changing access-path
heuristics.
The [November 4 current-head check](benchmarks/results/2026-11-04-correlated-planner-current-check.md)
again measures roughly 1 ms for the derived and CTE equality shapes, versus
about 0.24 ms on MySQL; the point-key control has a larger relative latency
gap. This points the next investigation at statement setup and projection
costs before changing candidate selection.
The [zero/one/100-row control](benchmarks/results/2026-11-04-correlated-row-scaling.md)
separates roughly 189 µs of fsdb query handling with no correlated probes
from another 788 µs at 100 outer rows. Both fixed setup and row scaling need
attention; the latter should be profiled through projection, subquery dispatch,
candidate lookup, and residual evaluation.
Statement-local [equality index-match caching](benchmarks/results/2026-11-04-correlated-index-match-cache.md)
now avoids rediscovering the same index for every bound outer row. Matched
controls showed lower correlated increments for both direct and derived
`COUNT(*)` shapes; fixed query handling and other row work remain open.
An [indexed correlated `EXISTS` control](benchmarks/results/2026-11-04-correlated-exists-fast-path.md)
found that plain `EXISTS(SELECT 1 ...)` grouped the whole inner table before
probing outer rows. It now tries the complete stored equality key first;
the matched 100-row ShortRun fell from 8.93 to 0.60 ms. The same control
identified source-free scalar subquery dispatch as another row-scaling cost.
The [qualified-column `EXISTS` follow-up](benchmarks/results/2026-11-04-correlated-exists-column-fast-path.md)
extends that indexed path to a validated inner-source column projection;
its matched 100-row ShortRun fell from 4.00 to 0.72 ms while preserving
MySQL's unknown-column error. Other projection and source shapes remain open.
The [bare-column follow-up](benchmarks/results/2026-11-04-correlated-exists-bare-fast-path.md)
also resolves a unique inner-source column before taking that path; its
matched 100-row ShortRun fell from 4.23 to 0.78 ms. Outer-only and unknown
names retain normal binding and diagnostics.
A [validated-expression follow-up](benchmarks/results/2026-11-04-correlated-exists-expression-fast-path.md)
extends the indexed path to unused nonaggregate inner projections such as
`c.id+0`; its matched 100-row ShortRun fell from 4.94 to 0.97 ms. Per-row
validation and more complex projection/source shapes remain open.
Successful validation of [inner-only `EXISTS` projections](benchmarks/results/2026-11-04-correlated-exists-projection-cache-summary.md)
is now statement-scoped; the expression control measured 0.60 ms in a later
ShortRun. More complex projection and source shapes remain open.
Successful validation of [outer-bound expressions in a stable top-level scope](benchmarks/results/2026-11-04-correlated-exists-outer-expression-cache.md)
is now cached by scope identity within a statement. The matched 100-row
ShortRun fell from 1.13 to 0.64 ms; nested scopes retain per-row validation.
The [nested-scope benchmark](benchmarks/results/2026-11-04-nested-exists-projection-check.md)
exercises an intermediate outer-bound projection through two correlated
levels. A full-binding-chain cache trial did not beat baseline variation and
was reverted; this shape remains open.
The [literal-limit `EXISTS` follow-up](benchmarks/results/2026-11-06-correlated-exists-limit-one.md)
also uses the indexed membership path for `LIMIT 1`. In the matched 100-row
ShortRun, fsdb took 0.92 ms versus 4.45 ms for `LIMIT 2`, which retains the
general path in that run. A [positive-limit follow-up](benchmarks/results/2026-11-06-correlated-exists-positive-limit.md)
extends the lookup to any positive signed or unsigned literal; `LIMIT 2`
then measured 0.65 ms beside `LIMIT 1` at 0.66 ms. Literal zero offsets in
both `LIMIT 1 OFFSET 0` and `LIMIT 0, 1` now use the same indexed membership
path, with result and examined-row controls. `LIMIT 0`, nonzero or expression
offsets, and expression limits retain ordinary evaluation; broader limited
shapes remain open.
`SELECT DISTINCT` within the same plain correlated `EXISTS` shape now uses
indexed membership too; focused controls cover results, unused expressions,
unknown projected columns, and examined rows. A [qualified inner-column
`ORDER BY` follow-up](benchmarks/results/2026-11-06-correlated-exists-qualified-order.md)
also uses indexed membership, including with `LIMIT 1` and uniquely owned
bare inner-column keys; the 50-row control falls from 550 examined rows to
fewer than 200. [Validated inner-only computed order keys](benchmarks/results/2026-11-06-correlated-exists-qualified-order.md#computed-inner-order-keys)
also use the indexed path, including mixed arithmetic and built-in function
keys. [Inner-column grouped membership](benchmarks/results/2026-11-06-correlated-exists-grouped-membership.md)
now uses the indexed path when projections are literals, plain inner
columns, stars, or [validated null-check expressions](benchmarks/results/2026-11-06-correlated-exists-grouped-membership.md#null-check-projections-over-grouped-exists)
and there is no `HAVING`; its 50-row control falls from
25,550 examined rows to fewer than
200. Inner-column `IS NULL` and `IS NOT NULL` grouping keys also retain the
indexed path, as do [Boolean combinations of those checks](benchmarks/results/2026-11-06-correlated-exists-grouped-membership.md#boolean-combinations-of-null-checks).
The [null-safe equality to NULL form](benchmarks/results/2026-11-06-correlated-exists-grouped-membership.md#null-safe-equality-to-null)
also uses indexed membership, including reversed operands and Boolean
combinations, with fewer than 200 examined rows on the 50-by-500 control.
Unique [projection aliases of safe inner-only grouping expressions](benchmarks/results/2026-11-06-correlated-exists-grouped-membership.md#projection-aliases-as-grouping-keys)
also use indexed membership, with fewer than 200 examined rows; coercing
aliases retain ordinary evaluation. Other expression-grouped and more complex source
shapes remain open.
[Positive `COUNT(*)` HAVING membership](benchmarks/results/2026-11-06-correlated-exists-grouped-membership.md#positive-count-having-membership)
also uses the indexed path for literal projections and safe grouping keys;
`COUNT(*) <> 0` and `0 != COUNT(*)` now do too. The zero-count HAVING control
and its `< 1`/`<= 0` equivalent forms also use the indexed count, preserving
the difference between grouped and ungrouped empty sources. Ungrouped
integer-literal comparisons on either side of `COUNT(*)` now use that same
indexed count for audited zero-to-three-row sources, including `> 1`,
`<= 2`, `= 2`, and `<> 3`. The same shortcut covers grouped comparisons
when every grouping key is an integer inner column fixed by a correlated
equality predicate. The 50-by-500 control stays below 200 examined rows
for four such thresholds. Grouping by an unfixed key retains ordinary evaluation;
the pinned MySQL 8.4.11 oracle checks both cases. [AND/OR combinations of
integer `COUNT(*)` comparisons](benchmarks/results/2026-11-06-correlated-exists-grouped-membership.md#combined-count-bounds)
now use the indexed count when each leaf is eligible, including zero-count
ungrouped results and conservative grouped eligibility. `NOT` around eligible
comparisons and combinations also uses the indexed count. Integer-literal
`COUNT(*) BETWEEN` and `NOT BETWEEN` bounds use it as well, as do
integer-literal `COUNT(*) IN` and `NOT IN` lists and `COUNT(*) IS TRUE`/`IS FALSE`.
Other HAVING predicates remain open.
Joined correlated `COUNT(*)` and literal-projection `EXISTS` now precompute
matches for [multiple exact integer equality keys](torture/findings/2026-11-06-joined-correlated-pair-keys.md)
once per statement. The pinned MySQL rows cover duplicate inner pairs, misses,
and NULL keys. A 205-row outer control stays below 250 examined rows. Exact
decimal and matching-collation text keys can also use this plan.
[Joined scalar aggregates](torture/findings/2026-12-15-correlated-joined-aggregates.md)
reuse typed `SUM`, `AVG`, `MIN`, `MAX` and distinct counts for eligible keys.
The 208-row outer control fell from 2,716 to 232 examined rows per query.
An empty group returns zero for counts and NULL for the other aggregates.
[Non-NULL constant `COUNT` arguments](torture/findings/2026-11-06-correlated-constant-count.md)
now share the grouped key path with `COUNT(*)`; `COUNT(NULL)` retains ordinary
evaluation. The 204-row joined control stays below 400 examined rows.
Indexed correlated `EXISTS` membership also accepts these constants in
audited grouped and ungrouped `HAVING` comparisons, preserving empty-group
semantics.
[Qualified non-NULL physical columns](torture/findings/2026-11-06-correlated-nonnull-column-count.md)
now use the same count path, including indexed `EXISTS ... HAVING` membership.
The non-NULL proof tracks left and right outer-join padding and never treats
a padded column as always present. Eligible [nullable-column scalar counts](torture/findings/2026-11-06-correlated-nullable-column-count.md)
now group the original `COUNT(column)` expression once for exact numeric
correlation keys, preserving NULL counts. The 204-row joined control stays below
400 examined rows. Ungrouped `EXISTS ... HAVING COUNT(nullable_column)` now
reuses that grouped count for eligible single-table and joined exact numeric
correlations. The 204-row joined control fell from 4,714 examined rows to
under 400, including a mixed `COUNT(column)`/`COUNT(*)` predicate.
The pinned MySQL 8.4.11 control distinguishes empty input from a nonempty
all-NULL group. Grouped HAVING also uses this path when every grouping key is
fixed by the correlated equality; the grouped `COUNT(*)` establishes group
existence. This includes audited joined sources, where the 204-row fixed-key
control fell from 2,459 examined rows to under 400. Predicates combining that
count with `COUNT(*)` or another
always-present count now use both values in audited `AND`/`OR` comparisons;
ungrouped and fixed-key grouped 204-row controls stay below 400 examined rows.
Grouping by an unfixed key or counting multiple nullable columns retains
ordinary evaluation.
A [statement-scoped proof cache](benchmarks/results/2026-11-06-count-column-presence-cache.md)
avoids repeating the physical-column and join-nullability check for each
outer row; interleaved CPU-time checks show a lower primary-key overhead
relative to `COUNT(*)`, while host load limits precise latency claims.
The same [key-tuple path now accepts eligible inner-join `ON` correlations](torture/findings/2026-11-06-correlated-inner-join-on-keys.md),
including a tuple split between `ON` and `WHERE`; outer-join `ON` predicates
retain their original semantics. The 205-row control stays below 250
examined rows.
The [source-free scalar follow-up](benchmarks/results/2026-11-04-source-free-scalar-fast-path.md)
evaluates a simple correlated `SELECT expression` in its outer row context
when metadata is inferable. On the matched 100-row control, latency fell
from 1.27 to 0.58 ms; general scalar subquery dispatch and fixed query
handling still remain open.
An [A/B/A/B eligibility-cache trial](benchmarks/results/2026-11-04-source-free-shape-cache-trial.md)
did not separate a source-free scalar gain from ShortRun variation and was
reverted; the next profile should isolate eligibility and metadata work.
The [filtered source-free check](benchmarks/results/2026-11-04-filtered-source-free-check.md)
measured a direct outer-column predicate shortcut at 2.05 ms versus 1.56 ms
for the existing path, and it was reverted. Runtime-only predicates also
require MySQL's conditional materialization and coercion, so a broader
shortcut cannot simply evaluate the predicate before the projection.
A [statement-scoped validated-plan follow-up](benchmarks/results/2026-11-05-filtered-cached-plan-check.md)
reduced the matched 100-row filtered scalar control from 1.79 to 0.60 ms.
The path retains per-row predicate evaluation and caches validated metadata
for outer-bound projections in a stable top-level scope.
The [nested filtered source-free control](benchmarks/results/2026-11-05-nested-filtered-scalar-check.md)
extends direct evaluation to nested outer scopes while validating projection
and predicate bindings for every row. Its matched 100-user ShortRun fell from
10.19 to 5.34 ms. Reusing metadata across changing ancestor scopes and general
filtered scalar materialization remain open.
A [qualified-expression AST cache](benchmarks/results/2026-11-05-nested-ast-metadata-cache.md)
now reuses successful metadata and binding validation for that nested filtered
shape within one statement. Two interleaved checked in-process comparisons
completed 8.7% and 10.0% more two-scope queries than unchanged code. The
server ShortRun was noisier; other expression shapes and deeper correlation
still require per-row work.
An [A/B/A/B deeper-scope cache trial](benchmarks/results/2026-11-06-three-scope-qualified-cache-trial.md)
processed 3,112/3,325/3,163/3,139 queries in adjacent 12-second runs
for baseline/candidate/baseline/candidate. The candidate passed the
binding test but its gain did not repeat, so it was reverted.
The [three-scope filtered-literal follow-up](benchmarks/results/2026-11-05-three-scope-literal-scalar.md)
avoids materializing a middle source-free `SELECT 1 WHERE (SELECT ...)` and
reuses its successful binding validation within a statement. The matched
100-user embedded workload completed about 2.1 times as many queries across
interleaved runs, with MySQL-matched results. [Other scalar literal
types](benchmarks/results/2026-11-05-three-scope-literal-types.md) now use the
same guarded path; the string projection completed about 2.5 times as many
queries in exploratory runs and matches the native MySQL result. Computed
projections and general multi-scope correlation still use the ordinary path.
The [computed-derived control](benchmarks/results/2026-11-04-projection-miss-cache.md)
now memoizes unsuccessful physical-projection discovery within a statement;
the matched ShortRun fell from 4.68 to 3.71 ms for 100 outer rows. This is a
narrow planner improvement, not general cost-based selection.

The [correlated functional-key profile](benchmarks/results/2bb13632-quick.md)
extends that coverage to compatible unary and composed expression indexes.
Direct physical sources and pass-through projections now probe the maintained
bucket; collation-changing comparisons and embedding overrides retain ordinary
row evaluation. A [two-row correlated equality control](torture/findings/2026-10-17-correlated-functional-probe-budget.md)
skips a redundant broad functional bucket and records the remaining residual cost.

The [numeric functional-range profile](benchmarks/results/04686720-quick.md)
covers direct and correlated `ABS`/length-result bounds. The maintained ordered
slice removes fsdb's repeated-scan cliff on that corpus. MySQL's functional-key
spelling was slower than its forced-scan control in this short run, so the raw
artifact is retained without treating it as a general engine ranking.

The [text functional-range profile](benchmarks/results/ff58fd4c-quick.md)
covers direct and correlated composed string bounds. On the recorded corpus,
fsdb's maintained slice is about nine times faster than its direct scan and
about forty-four times faster than its correlated scan. MySQL strongly favors
the direct functional key but does not profit from the correlated spelling in
this short run.

The [composed-key equality and scan snapshot](benchmarks/results/2026-10-10-functional-index-baseline.md)
and [one-column primary-key control](benchmarks/results/2026-10-10-functional-index-id-pk-control.md)
use native fsdb and MySQL 8.4.11 on the same host. At 10,000 users, fsdb's
indexed lookup takes about 385 microseconds versus about 70 milliseconds for
its forced scan. The one-column control takes about 292 microseconds for a
primary-key lookup and 385 microseconds for the composed key; MySQL takes about
39 and 49 microseconds respectively. This points to both shared request cost
and additional work in the functional-query path. The short runs and differing
table shapes do not isolate which stage accounts for that additional work.

The [prepared-statement control](benchmarks/results/2026-10-10-prepared-functional-index-baseline.md)
reuses prepared commands for the same single-row primary-key and composed-key
lookups. MySQL returns the functional row in about 42 microseconds, while fsdb
takes about 49 milliseconds. A [repeat run](benchmarks/results/2026-10-10-prepared-functional-index-repeat.md)
with a first-row setup assertion still takes about 45 milliseconds on fsdb;
that assertion did not catch the incorrect extra rows. The cause was
prepared-parameter type inference: a boolean condition's integer result type
propagated into the equality's string parameter, converting `USER_250` to
integer zero.
The [fixed run](benchmarks/results/2026-10-10-prepared-functional-index-fixed.md)
reduces fsdb's prepared composed-key lookup to
about 278 microseconds, versus about 242 microseconds for its prepared
primary-key control; MySQL takes about 41 and 32 microseconds respectively.
A [targeted repeat](benchmarks/results/2026-10-10-prepared-functional-index-strict-row-check.md)
requires exactly one returned row and measures about 251 microseconds on fsdb.
The [MySQL 8.4.11 oracle probes](torture/findings/2026-10-10-prepared-comparison-inference.md)
with `lower_case_table_names=2` also return the same
single-row result for direct, conjunctive, and reversed prepared equalities,
and the expected two rows for a disjunction with a second ID; focused fsdb
regressions cover those four shapes.
The residual difference is part of the broader lookup overhead above.

A [native quick run](benchmarks/results/2026-10-10-mutation-quick-first.md)
and [repeat](benchmarks/results/36185ad2-quick.md) at `36185ad2` put the
six-column primary-key read at 437–461 microseconds for fsdb and 44–45
microseconds for MySQL 8.4.11. The same runs put single-row updates at
472–501 microseconds for fsdb and 132–135 for MySQL, and secondary-range
updates at 650–668 versus 127–137 microseconds. The write comparisons use
in-memory fsdb against durable MySQL, so they are directional latency
measurements rather than deployment write-parity claims. The stable read gap
keeps shared request and query setup worth profiling before another
micro-optimization.

The constant-expression lookup pair records the
[scan baseline](benchmarks/results/baa1b51-quick.md) and the
[indexed implementation](benchmarks/results/ede0c8e-quick.md). Safe numeric
arithmetic and untouched [functional-key built-ins](README.md#indexes-and-joins)
now use the same physical key path as a literal probe; extension overrides and
coercive text expressions retain row evaluation.

The follow-up membership-and-range pair records the
[scan baseline](benchmarks/results/36b0fa8-quick.md) and the
[indexed implementation](benchmarks/results/e1c2bbe-quick.md). It applies the
same conservative evaluator to scalar and row-value `IN`, numeric range bounds,
and compatible ordered composite suffixes.

The `BETWEEN` pair records the
[scan baseline](benchmarks/results/c54f2f0-quick.md) and the
[indexed implementation](benchmarks/results/89b9846-quick.md). Inclusive
literal and safe numeric-expression bounds now use the same range path in
reads, mutations, correlated probes, and compatible ordered composite suffixes.

The [competing-index baseline](benchmarks/results/cef5118-quick.md) and
[cardinality-arbitrated follow-up](benchmarks/results/0cc8aee-quick.md) exercise
an equality bucket and a single-row range that both satisfy one predicate. The
planner selects the narrower physical family consistently; the recorded short
run is effectively flat because parsing and wire overhead dominate this small
candidate difference.

The [indexed-disjunction profile](benchmarks/results/ba86713-quick.md) pairs a
fully covered equality-or-range union with an expression-forced scan. On the
recorded corpus, fsdb's union is an order of magnitude faster than its scan and
within the same latency order as MySQL's indexed path. This removes the
table-size cliff while leaving planner setup as the next constant-factor
target.

The [indexed-conjunction profile](benchmarks/results/9d6c895-quick.md) compares
the chosen `AND` plan with a forced single-index control and a full scan. A
naive intersection was slower than resolving the narrowest bucket and applying
the other condition as a residual. The cost gate now keeps that common query on
the single index: the two fsdb index forms are effectively level in the recorded
short run, while the forced scan remains an order of magnitude slower. Broad,
strongly reducing intersections remain available where their candidate savings
can repay the merge.

The engine already avoids several earlier cliffs:

- low-cardinality joins can push safe source-local predicates below fan-out and
  stream plain `COUNT(*)`;
- flat boolean full-text searches score from postings, while required groups
  narrow their candidate set;
- mutation scans retain matched targets only, and unordered limits stop early;
- eligible direct-column predicates bind comparison metadata once per
  statement, including literals and leaves inside `AND` and `OR` trees.
- already-materialized string operands skip output-format inference during
  text predicate evaluation ([same-host measurement](benchmarks/results/2026-10-09-regexp-wire-latency.md)).
- REGEXP expressions reuse a compiled pattern within a statement while the
  pattern, match type, and collation stay the same ([scan measurement](benchmarks/results/2026-10-09-regexp-wire-latency.md)).

A [durable concurrent-insert profile](benchmarks/results/2026-10-14-statement-admission-contention.md)
found process-wide contention in parsed-statement admission for unique literal
SQL texts. Fixed-size atomic admission slots removed that hot spot in the
audited load; full SQL and parser options still key the parsed statements.
Durable write throughput and worker scaling remain below MySQL.
A [current-head durability-matched checkpoint](benchmarks/results/2026-10-15-current-head-write-follow-up.md)
still measures about 0.27× MySQL throughput with eight wire writers; the same
WAL workload reaches about 2.65× the FSDB wire rate through the embedded API.
That comparison does not isolate a server function or scheduling lock.

An [audited correlated binary LIKE prefix](torture/findings/2026-10-15-correlated-like-prefix-audit.md)
already uses the indexed range path for actual rows. A NULL outer pattern for
`LIKE` or `NOT LIKE` now supplies an empty candidate set in both metadata
validation and execution.

Shared statement setup, computed scan predicates, phrase/proximity matching,
and broader join-shaped full-text plans remain input-sensitive. Immutable
[benchmark artifacts](benchmarks/results/) hold the measurements; this ledger
records the open shape rather than copying numbers that go stale.

## 16. Deliberate divergences (accepted, not targeted for parity)

Documented decisions that differ from MySQL intentionally:

- the additive `VECTOR` type and function family forward-ported from MySQL 9;
- live statistics rather than `ANALYZE`-stale estimates, including full-text
  ranking from the committed corpus rather than rollback-stale InnoDB row
  estimates ([evidence](torture/findings/2026-10-07-fulltext-transaction-visibility.md#relevance-and-implementation-boundary));
- ICU CLDR collation tailoring;
- all-partner CHECK OPTION validation on a [joined-view INSERT with an
  order-dependent MySQL result and no source handler reads](torture/findings/2026-11-04-joined-view-insert-check-order.md#source-buffer-follow-up);
- `SUPER` for a foreign `KILL`;
- honest limit advertising, leaving fsdb-only WAL rotation knobs unreported;
- a trusted data directory whose CRCs detect corruption but do not authenticate
  a hostile local writer.

## 17. Relative severity view

Ranked by expected disruption to the primary consumers, independent of
implementation effort:

1. General cost-based planning beyond qualified physical inner joins, plus
   correlated forms that cannot use a direct equality lookup over a physical
   or already-materialized source. Larger inputs still expose repeated scans,
   and [joined predicates](torture/findings/2026-12-15-correlated-joined-aggregates.md#remaining-differences)
   can produce different warning counts.
   A [profiled indexed-key traversal change](benchmarks/results/2026-11-17-index-key-walk.md)
   reduces allocation in the audited eligible correlated range workload;
   broader source preparation and evaluation-context costs remain open.
   In a [native peer comparison](benchmarks/results/2026-11-25-native-feature-peers.md#correlated-range-controls),
   a correlated count with an equality and an outer-dependent primary-key
   range took 512 ms versus 3 ms on MySQL. Eligible signed-integer
   correlated counts now use the equality prefix and range of a composite
   index together. The [matched rerun](benchmarks/results/2026-11-25-correlated-integer-range-count.md)
   measured 399 ms before, 12 ms after, and 1.8 ms on MySQL. The same
   ordered slice now counts [one-sided bounds](benchmarks/results/2026-11-25-correlated-integer-range-count.md#one-sided-bounds)
   and [intersections of several signed-integer bounds on the same index suffix](benchmarks/results/2026-11-25-correlated-integer-range-count.md#intersecting-bounds).
   Correlated counts with [simple signed-integer residual filters](benchmarks/results/2026-11-25-correlated-integer-range-count.md#filtering-narrowed-candidates)
   can read the smallest eligible composite slice before filtering.
   [Counts of nullable physical columns](benchmarks/results/2026-11-25-correlated-integer-range-count.md#counting-nullable-columns)
   also use that slice and count only non-NULL values.
   [Conditional and distinct counts](benchmarks/results/2026-11-25-correlated-integer-range-count.md#counting-expressions-and-distinct-values)
   pass the same narrow slice to the ordinary aggregate evaluator when
   their arguments are safe to evaluate in index order.
   [Exact numeric SUM, AVG, MIN, and MAX](benchmarks/results/2026-11-25-correlated-integer-range-count.md#exact-numeric-aggregates)
   also use the slice, including audited DISTINCT and conditional expressions.
   [Direct scalar folds](benchmarks/results/2026-11-25-correlated-integer-range-count.md#direct-folds-over-correlated-ranges)
   feed eligible ranges to the grouped aggregate evaluator and filter
   supported residual predicates on those candidates.
   [Scalar aggregate result metadata](benchmarks/results/2026-11-25-correlated-integer-range-count.md#scalar-aggregate-result-metadata)
   preserves the audited numeric type and display scale on text and
   prepared results. [Fixed-scale floating-point aggregates](benchmarks/results/2026-11-25-correlated-integer-range-count.md#fixed-scale-floating-point-aggregates)
   also preserve the audited scale through the window path.
   [MEDIUMINT result metadata](benchmarks/results/2026-11-25-correlated-integer-range-count.md#mediumint-result-metadata)
   preserves the native type on correlated extrema and reconciles it with
   other integer types in UNION results.
   [COUNT metadata and comparison warnings](benchmarks/results/2026-11-25-correlated-integer-range-count.md#count-metadata-and-comparison-warnings)
   cover scalar count descriptors and truncated narrow-integer bounds in
   the audited correlated predicates.
   [Projected composite ranges](benchmarks/results/2026-11-25-correlated-integer-range-count.md#composite-ranges-through-projections)
   follow direct column aliases through nested derived tables and
   statement-stable CTEs. Direct source null tests can filter the slice.
   [Signed-integer source filters](benchmarks/results/2026-11-26-correlated-projection-filters.md)
   now keep the same slice through nested aliases and CTEs, including
   Boolean combinations of comparisons, null tests, and `BETWEEN`.
   The three timed controls went from about 300 ms to 8–11 ms and
   matched MySQL's results.
   [Signed-integer WHERE filters](benchmarks/results/2026-11-26-correlated-range-residuals.md)
   likewise keep the slice for column comparisons, nested disjunctions,
   and scalar `IN` lists, including eligible outer integer bounds.
   The four filtered benchmark cases ran 33–41 times faster.
   [Projected aggregate wire metadata](benchmarks/results/2026-11-25-correlated-integer-range-count.md#projected-aggregate-wire-metadata)
   preserves the audited numeric descriptors for scalar aggregates over
   derived tables and CTEs. [Binding checks for projected aggregates](benchmarks/results/2026-11-25-correlated-integer-range-count.md#reuse-of-derived-aggregate-bindings)
   are reused across rows of the same enclosing scope.
   [Bounded computed payloads](benchmarks/results/2026-11-26-computed-projection-ranges.md)
   retain direct composite keys through nested derived tables and CTEs.
   They can be used in a residual filter on the index slice.
   [Shifted lookup keys](benchmarks/results/2026-11-26-offset-key-ranges.md)
   translate a bounded signed integer offset on either composite key
   part back into a stored bound. Correlated aggregate binding also
   resolves enclosing CTEs referenced by a nested derived table.
   [Direct integer key domains](benchmarks/results/2026-11-26-correlated-integer-key-domains.md)
   use the composite slice for signed and unsigned TINYINT through BIGINT.
   The three native unsigned workloads ran 4.8–5.3× faster, including a
   sum through a projected CTE.
   [Text equality prefixes with integer ranges](benchmarks/results/2026-11-26-correlated-text-key-ranges.md)
   now use the composite index when the comparison uses the stored
   collation. The lookup seeks separately within full-order spelling
   runs. The native mixed-prefix count improved 3.26× and still took
   9.24× MySQL's time.
   [Correlated `ORDER BY … LIMIT`](torture/findings/2026-11-26-correlated-index-top-n.md)
   now streams an eligible composite index slice through `LATERAL` and
   scalar queries. The filtered fixture examines 43 rows, down from 1,617.
   [Text equality prefixes](torture/findings/2026-11-27-correlated-text-index-top-n.md)
   now merge collation-equal spelling runs in suffix order before applying
   the offset and limit.
   [Constant text prefixes](torture/findings/2026-11-26-correlated-index-top-n.md#constant-text-prefixes)
   use the same merge when the literal comparison uses the stored
   collation. The filtered fixture examines 22 rows, down from 608.
   [Collation-equal sort keys](torture/findings/2026-11-26-correlated-index-top-n.md#collation-equal-sort-keys)
   now compare the following SQL key. [Correlated text suffixes](torture/findings/2026-11-26-correlated-index-top-n.md#streaming-collation-equal-suffixes)
   stream folded sort keys by merging spelling runs in SQL order.
   Index-ordered grouping still checks physical order before streaming groups.
   [NULL-safe equality prefixes](torture/findings/2026-11-27-correlated-null-safe-top-n.md)
   include nullable integer and text keys and direct `IS NULL` key parts.
   The lateral fixture examines 46 rows, down from 1,159.
   [Exact decimal prefixes and suffixes](torture/findings/2026-11-27-correlated-decimal-top-n.md)
   also stream the ordered slice for audited DECIMAL and integer comparisons.
   The lateral fixture examines 19 rows, down from 1,310.
   [Temporal prefixes and suffixes](torture/findings/2026-11-27-correlated-temporal-top-n.md)
   stream DATE, DATETIME, and TIME keys while preserving fractional outer
   bounds. The date-key fixture examines 15 rows, down from 4,105.
   [Correlated TIMESTAMP equality](torture/findings/2026-11-27-correlated-timestamp-top-n.md)
   uses session-local bounds to seek a UTC key, including the audited
   daylight-saving fold, derived sources, and filesort. The fixture
   examines 16 rows, down from 5,064. [Filesort through the same fold](torture/findings/2026-11-27-correlated-timestamp-top-n.md#sorting-the-two-occurrences)
   now uses the stored instant for direct and merged TIMESTAMP columns.
   [Audited window sorts](torture/findings/2026-11-27-correlated-timestamp-top-n.md#window-sorts-across-the-repeated-hour)
   distinguish the first input sort from later local-time sorts and peer
   comparisons. [Audited joined sorts](torture/findings/2026-11-27-correlated-timestamp-top-n.md#sorting-joined-rows)
   also distinguish a base-table sort from a sort that consumes joined rows.
   [Timestamp window partitions](torture/findings/2026-11-27-correlated-timestamp-top-n.md#window-partitions-across-the-repeated-hour)
   can split when a local key recurs after intervening UTC rows.
   [Finite temporal RANGE frames](torture/findings/2026-11-27-correlated-timestamp-top-n.md#finite-range-frames-across-the-repeated-hour)
   use the audited MySQL frame transitions for exact aggregates,
   buffered scans, and positional functions. Broader join orders and
   other window aggregate combinations still differ.
   [Correlated TIMESTAMP ranges](torture/findings/2026-11-27-correlated-timestamp-top-n.md#seeking-correlated-timestamp-ranges)
   seek in UTC with TIMESTAMP as the leading column or after a composite
   equality prefix. [Named-zone bounds](torture/findings/2026-11-27-correlated-timestamp-top-n.md#disjoint-named-zone-ranges)
   use exact slices when covering bounds can include extra instants,
   and reuse the covering seek when it is exact.
   The session-local predicate applies before OFFSET and LIMIT. System
   time zones still use a covering interval.
   [Derived projections with renamed columns](torture/findings/2026-11-27-correlated-derived-top-n.md)
   can retain the physical index order through audited filters and aliases.
   The scalar fixture examines 40 rows, down from 1,610.
   [`EXPLAIN ANALYZE`](torture/findings/2026-11-27-explain-analyze-correlated-top-n.md)
   reports the observed ordered index, rows per loop, and fallback
   invocations. [Static `EXPLAIN`](torture/findings/2026-11-27-explain-analyze-correlated-top-n.md#static-explain)
   reports the eligible correlated index and prefix references from schema metadata.
   [Computed signed-integer prefixes](torture/findings/2026-11-27-explain-analyze-correlated-top-n.md#computed-signed-integer-prefixes)
   seek the ordered slice when outer addition or subtraction stays in the
   BIGINT domain. Static plans report the computed reference as `func`.
   [Shifted signed-integer suffixes](torture/findings/2026-11-27-explain-analyze-correlated-top-n.md#shifted-signed-integer-suffixes)
   seek directly to an inner range boundary after an exact correlated prefix.
   The planner handles bounded addition and subtraction on the sort column
   and keeps the SQL predicate for row filtering.
   [Leading signed-integer ranges](torture/findings/2026-11-27-explain-analyze-correlated-top-n.md#leading-signed-integer-ranges)
   also seek without an equality prefix. NULL bounds return an empty slice.
   [Transient equality with ordered LIMIT](torture/findings/2026-11-27-explain-analyze-correlated-top-n.md#transient-equality-with-ordered-limit)
   preserves maintained index order, including when a sparse integer equality
   can prune the ordered input.
   [Signed BIGINT overflow](torture/findings/2026-11-27-explain-analyze-correlated-top-n.md#signed-bigint-overflow-and-empty-reads)
   now follows the audited evaluation order for constant-empty filters,
   ordered probes, and result metadata.
   [NULL scalar comparisons](torture/findings/2026-11-27-explain-analyze-correlated-top-n.md#null-left-scalar-comparisons)
   skip row-dependent right operands after binding and preserve conversion of
   closed bounds on the audited integer and temporal fields.
   Other computed lookup keys, residual predicates, and broader
   aggregate shapes still need work.

2. Transaction scheduling. [Readers behind waiting writers under a global
   read lock](torture/findings/2026-11-06-global-read-waiting-writer-gate.md)
   now proceed as on MySQL while the writers remain blocked, including
   independent databases; the shared statement-access monitor is still a
   high-fan-out throughput target. An [atomic fast-path trial](benchmarks/results/2026-11-06-statement-access-fast-path-trial.md)
   bypassed that monitor for ordinary statements but did not improve the
   measured 8/64/8-account throughput, so it was reverted.
   A [per-database manager trial](benchmarks/results/2026-11-06-per-database-statement-admission-trial.md)
   likewise preserved the measured ledgers but made the 64-account phase
   slower than both matched baselines; its sharded admission code was reverted.
   Indexed point/range UPDATE and DELETE statements,
   plus [ordered `LIMIT 1`–`8` UPDATE and DELETE re-selection after a contended
   first candidate stops matching, moves behind another candidate (including
   a descending secondary sort), or is
   deleted](torture/findings/2026-10-16-limited-ordered-write-rebase.md)
   with and without a secondary predicate index, including two successive owner waits, plus pending inserts across
   integer, valid `DATE`, `TIME`, `DATETIME`, `TIMESTAMP`,
   [text](torture/findings/2026-10-16-limited-ordered-write-rebase.md#text-primary-keys),
   audited two-part integer, and [text-plus-integer](torture/findings/2026-10-16-limited-ordered-write-rebase.md#composite-text-and-integer-primary-keys) primary-key order
   frontiers, plus [filesort `id+0` ordering at LIMIT 1–4, 8, 16, and 32](torture/findings/2026-10-16-limited-ordered-write-rebase.md#filesort-expression-order)
   that waits for pending primary-key inserts, plus audited joined UPDATE and DELETE statements with named
   physical targets,
   [audited single-table updatable-view UPDATE and DELETE statements and joined-view
   UPDATE statements with one writable physical target](torture/findings/2026-10-15-view-write-rebase.md),
   and joined UPDATEs with uniquely owned bare assignments, including
   [CTE-joined physical targets](torture/findings/2026-10-14-cte-joined-write-rebase.md),
   [targets inside join groups](torture/findings/2026-10-14-grouped-joined-write-rebase.md),
   [bare assignments beside derived sources](torture/findings/2026-10-14-derived-joined-write-rebase.md),
   and [bare assignments beside `LATERAL` or `JSON_TABLE` read sources](torture/findings/2026-10-14-unqualified-joined-update-rebase.md#lateral-and-json_table-read-sources),
   wait and rebase across all target tables. Audited [view-addressed INSERT
   SELECT](torture/findings/2026-10-15-view-write-rebase.md) also waits on the
   physical primary key and reports duplicate key after the owner commits.
   The audited [joined UPDATE](torture/findings/2026-10-14-joined-update-rebase.md),
   [joined DELETE](torture/findings/2026-10-14-joined-delete-rebase.md),
   [multi-target writes](torture/findings/2026-10-14-multi-target-write-rebase.md),
   and [unqualified targets](torture/findings/2026-10-14-unqualified-joined-update-rebase.md)
   already wait and rebase. A [joined UPDATE addressed to a single-table
   updatable view](torture/findings/2026-10-15-joined-view-mutation-source.md)
   now claims and rebases its physical row; [audited inner joined view
   sources](torture/findings/2026-10-15-nested-joined-view-mutation-source.md)
   do likewise, including uniquely owned bare assignments; a writable view
   in the second or third position of an inner join follows the same physical claim.
   [CTE-first `CROSS JOIN` and `STRAIGHT_JOIN` to a writable view](torture/findings/2026-11-05-cte-cross-joined-view-rebase.md)
   now also wait and rebase, including one intervening physical read source
   for the `CROSS JOIN` form.
   The [two-source CTE-first `NATURAL JOIN` form](torture/findings/2026-11-05-cte-cross-joined-view-rebase.md#natural-join-follow-up)
   also waits and rebases while retaining exposed merged-column binding;
   an [ordinary read join after that natural edge](torture/findings/2026-11-05-cte-cross-joined-view-rebase.md#later-read-source-after-the-natural-join)
   preserves the same behavior and later-column ambiguity. Natural edges
   [before the writable view, including a second natural edge to the view](torture/findings/2026-11-05-cte-cross-joined-view-rebase.md#natural-read-edge-before-the-writable-view),
   now also wait and rebase for the audited three-source CTE forms. The
   [four-source natural prefix follow-up](torture/findings/2026-11-05-cte-cross-joined-view-rebase.md#longer-natural-read-chains)
   carries successive read-source equalities into ordinary or natural view
   joins, including a shared column introduced by a later source. An
   [ordinary read join after either natural chain](torture/findings/2026-11-05-cte-cross-joined-view-rebase.md#read-source-after-the-longer-natural-chain)
   also retains MySQL's merged-column binding and later ambiguity. A
   [natural read source after the writable view](torture/findings/2026-11-05-cte-cross-joined-view-rebase.md#natural-read-source-after-the-writable-view)
   now retains the shared key across two- and three-edge natural prefixes,
   including physical-row waits, rebasing, mismatched-key exclusion, and
   ambiguity from a subsequent ordinary join. [Two writable views around an
   intervening derived read source](torture/findings/2026-11-06-mixed-natural-view-intervening-source.md)
   now match MySQL for recursive-CTE first natural left and right prefixes,
   final natural left joins, and independent physical-row waits. Missing
   second-view rows and right-preserved first-view rows also match affected
   counts and contended rebases. [Dependent `JSON_TABLE` and derived
   intervening sources](torture/findings/2026-11-06-mixed-natural-view-intervening-source.md#dependent-json_table-and-right-preserved-final-view)
   also preserve the final view through `NATURAL RIGHT JOIN`, including a
   missing first-view row, a later matched or unmatched natural read tail,
   and a physical-row wait. A [four-writable-view chain across a derived read
   source](torture/findings/2026-11-06-mixed-natural-view-intervening-source.md#four-writable-views-across-a-derived-read-source)
   now matches [305 value cases and 69 contended rebases](torture/findings/2026-11-06-mixed-natural-view-intervening-source.md#three-writable-views-in-a-nested-right-operand),
   including all eight left/right combinations across three later views,
   a dependent `JSON_TABLE`, four independent holders, a parenthesized first
   operand, a right-preserved final view, and a physical source before a
   grouped pair of writable views and a nested group of three writable views.
   The [grouped middle operand containing
   two writable views](torture/findings/2026-11-06-mixed-natural-view-intervening-source.md#grouped-natural-keys-through-a-writable-first-view)
   now also matches through a writable first view. Other intervening
   sources, unmatched arrangements, and longer mixed join chains remain open.
   [Grouped `HAVING` and `ROLLUP` derived read sources](torture/findings/2026-11-06-grouped-natural-view-read-source.md)
   also leave an inner natural-joined physical target writable; the audited
   right-outer forms remain read-only with MySQL's 1288.
   [CTE-first natural outer joins](torture/findings/2026-11-05-cte-cross-joined-view-rebase.md#cte-first-natural-outer-join-to-a-writable-view)
   to a writable view now wait and rebase, including one preceding ordinary
   read join and matched and unmatched left and right cases; duplicate `id`
   columns in that read group return MySQL's 1052. [Earlier left and right
   read joins](torture/findings/2026-11-05-cte-cross-joined-view-rebase.md#earlier-outer-read-join)
   now preserve matched waits and unmatched outer rows, including a nullable
   read-side natural key. A [later natural join after an ordinary read source](torture/findings/2026-11-05-cte-cross-joined-view-rebase.md#natural-join-after-an-ordinary-read-source)
   now matches MySQL's wait, rebase, and mismatched-key exclusion when the
   ordinary source introduces distinct columns. A duplicate `id` introduced
   by that source returns MySQL's 1052 on both engines. Other duplicate-name
   arrangements and longer outer-join chains remain to audit. One
   [two-edge mixed `LEFT`/`RIGHT` read prefix](torture/findings/2026-11-05-cte-cross-joined-view-rebase.md#earlier-outer-read-join)
   now matches MySQL's waits, rebasing, and unmatched final view preservation.
   An [earlier `USING(id)` read edge](torture/findings/2026-11-05-cte-cross-joined-view-rebase.md#using-read-edge-before-the-natural-view-edge)
   now carries its merged logical key through inner, left, and right read
   joins, including a multi-target update when the final view is unmatched.
   A [two-edge outer `USING` chain](torture/findings/2026-11-05-cte-cross-joined-view-rebase.md#using-read-edge-before-the-natural-view-edge)
   also preserves the right side's merged key, contended view writes, and an
   unmatched physical read-target update.
   A [recursive CTE with two natural left joins to writable views](torture/findings/2026-11-06-recursive-cte-mixed-natural-view-update.md)
   and a mixed natural right-then-left chain now match MySQL, including an
   independent holder on each physical target in the mixed case.
   [Decimal and binary primary-key locking reads](torture/findings/2026-11-27-missing-primary-write-gaps.md#decimal-and-binary-primary-key-ranges)
   honor ordered limits for blocking, NOWAIT, and SKIP LOCKED reads.
   Audited reverse composite filesorts acquire locks in scan order and
   apply the limit and offset after sorting. At lower isolation, a blocking
   offset scan retains a row it had to wait for. [Collated primary-key ranges](torture/findings/2026-11-27-missing-primary-write-gaps.md#collated-primary-key-ranges)
   use the column collation for endpoints and pending writes when text is
   the last key part. Ranges over composite keys with an earlier text
   part and competing secondary-index plans remain open.
   Literal equality
   on the writable physical target avoids waiting for an unrelated row, and
   generic joined writes now lock their matched rows at storage publication.
   A [joined-view UPDATE with a contended read source](torture/findings/2026-11-06-joined-view-read-source-wait.md)
   now waits, rechecks the committed source value, and keeps an unrelated
   keyed source row free to progress, including when the view participates in
   a larger `UPDATE ... JOIN` statement before or after a physical read table.
   Multi-target updates through two joined views now also claim the second
   view's read source and carry a literal key bound across both joins. A
   single inner `USING(id)` or physical `NATURAL JOIN` edge in the view now
   narrows its source-row claim without delaying a disjoint keyed update.
   Key bounds also propagate through two inner joins to narrow a read source
   beyond an intermediate table, including `USING(id)` or a physical
   `NATURAL JOIN` on the first edge. Consecutive `USING(id)` edges carry the
   merged key through three read sources without locking disjoint rows.
   A grouped derived read source now contributes its physical rows to a
   joined-view update's transaction dependencies; a contended source change
   that removes the group from the view causes the waiting update to affect
   zero rows, matching the pinned MySQL oracle. `UNION ALL` derived read
   sources now contribute each branch's physical rows too. MySQL waits for
   an unrelated keyed row while materializing the audited grouped and union
   sources, so these claims cover their full physical inputs. Broader write
   shapes remain to audit.
   A [durability-matched dependency profile](benchmarks/results/2026-10-14-write-dependency-profile.md)
   found no throughput gain from removing a trigger-metadata lazy monitor in
   the eight-writer keyless-insert path; that experiment was reverted.
   A [completion-option check](benchmarks/results/2026-10-14-write-completion-check.md)
   likewise found no eight-writer gain from changing group-commit task
   continuations; the candidate was reverted.
   A [fixed group-commit batch-window check](benchmarks/results/2026-10-17-group-commit-batch-window-check.md)
   on the retained-WAL-stream branch found a clear one-writer regression from
   a 50 microsecond leader delay. Eight-writer controls drifted, so the
   candidate was reverted without a scheduling-policy change.
   Its conditional 25 microsecond follow-up measured larger eight-writer
   batches but no throughput gain against same-run MySQL controls; it too was
   reverted.
   A [November 5 leader-yield A/B/A/B trial](benchmarks/results/2026-11-05-group-commit-yield-trial.md)
   also failed to establish a gain. Both engines' rates varied sharply on a
   busy, nearly full host, so the one-yield candidate was reverted.
   A [WAL queue and batch-stage profile](benchmarks/results/2026-10-15-wal-queue-stage-profile.md)
   found queue admission small relative to completion and measured per-batch
   file-open and flush costs. A retained-handle prototype removed the open
   cost but did not establish a stable wire-throughput gain, so it was reverted.
   A [method-resolved wire trace](benchmarks/results/2026-10-15-wire-method-trace.md)
   sampled statement execution, dependency expansion, and WAL work under
   bracketed eight-writer load. It did not isolate a causal lock or support a
   production scheduling change. [Direct timing](benchmarks/results/2026-10-15-write-dependency-timing.md)
   then measured dependency discovery and expansion at about 9–10 µs per call
   versus about 474 µs for the whole query handler; the sampled dependency
   monitor is not the dominant wire-write cost. A [one-versus-eight-writer stage
   timing](benchmarks/results/2026-10-15-wire-write-stage-timing.md) measured
   WAL completion inside the handler rising from about 53 to 273 µs per call;
   handler time outside that completion also rose from about 68 to 211 µs.
   An [async MySqlConnector control](benchmarks/results/2026-10-15-async-wire-client-control.md)
   kept FSDB near 12,000 eight-writer inserts/sec while lowering the MySQL
   control; changing the client call path did not close FSDB's wire gap.
   A [publication and queue-role profile](benchmarks/results/2026-10-15-publication-and-queue-role-profile.md)
   measured about 12 µs waiting for the database publication slot versus 261 µs
   in WAL acknowledgement at eight writers. Group-commit leaders returned about
   502 µs after their own completion signal because they continued draining
   later batches. The latter is a concrete latency cost, but no safe handoff
   implementation or repeated throughput improvement has been established.
   A [bounded leader-handoff prototype](benchmarks/results/2026-10-15-group-commit-leader-handoff-check.md)
   moved the remaining drain to one thread-pool worker. Two-trial A/B/A runs
   showed only a 1–3% eight-writer throughput difference and no material
   improvement in the FSDB/MySQL ratio; the added scheduler complexity was
   reverted.
   A [later current-head durable checkpoint](benchmarks/results/3aa41906-durable-keyless.md)
   again measured about 0.45× MySQL throughput with one writer and 0.28×
   with eight. The write-scaling gap remains open; that matched run does not
   justify changing queue ownership or WAL policy.
   A [November 5 multi-database correctness and scaling checkpoint](benchmarks/results/2026-11-05-multidb-write-checkpoint.md)
   passed all commits and rollbacks across four databases and eight writers
   per database. Its 0.63 ratio to serial-projected wall time narrowly met the
   harness threshold. An eight-database, 16-writer run also preserved every
   transaction but took 1.64 times the serial projection; high-fan-out
   scheduling and durable throughput remain open.
   A [64-worker reserve trial](benchmarks/results/2026-11-05-multidb-worker-reserve-trial.md)
   retained correctness but worsened the same 8 × 16 shape to a 2.49 ratio,
   versus 1.45–1.84 across three current-policy runs. The cap was reverted;
   synchronous wait and runnable-worker costs need more direct separation.
   A [direct row-wait and worker-pressure profile](benchmarks/results/2026-11-05-multidb-row-wait-profile.md)
   found that widening the hot account set cut row waits by about 11× while
   high-fan-out wall time stayed near 14–16 seconds. A temporary 4× worker
   reservation did not materially improve the same shape and was reverted;
   the shared client/server process still prevents attribution of pending
   work to the server alone.
   A [separate-process durable profile](benchmarks/results/2026-11-06-external-multidb-write-profile.md)
   keeps the client and fsdb server apart: at 8 databases × 16 writers,
   widening the hot account set from 8 to 64 raised server CPU and wall time
   in an A/B/A run while client CPU stayed near two seconds. Row waits alone
   do not explain the high-fan-out ceiling; the next diagnostic needs
   server-side WAL, publication, and query-stage timing in that workload.
   A temporary [server-stage follow-up](benchmarks/results/2026-11-06-external-multidb-write-profile.md#server-stage-follow-up)
   found roughly 1,400 row waits in the wide-account interval versus over
   8,000 in each hot interval, while cumulative durable acknowledgement
   time rose to about 18 seconds versus about five seconds. The sampled
   checkpoints cross phase boundaries and acknowledgement times overlap;
   group-commit queue, fsync, and leader-drain stages need separation before
   changing scheduling policy.
   A [group-commit and WAL batch follow-up](benchmarks/results/2026-11-06-external-multidb-write-profile.md#group-commit-and-wal-batch-follow-up)
   found queue admission negligible in the same external A/B/A workload.
   The wide-account interval added about 4.3 seconds of active batch work,
   with replica application the largest measured sub-stage increase;
   fsync and encoding also rose. Periodic checkpoints are approximate and
   worker waits overlap. Replay/index maintenance in the live WAL mirror is
   the next concrete optimization target.
   A [replay sub-stage control](benchmarks/results/2026-11-06-external-multidb-write-profile.md#replay-sub-stage-and-unchanged-key-control)
   found zero row-identity fallbacks and only part of the wide-account
   replay increase in reindexing. Skipping reindex work for unchanged indexed
   columns raised server CPU in a matched baseline/candidate/baseline run
   without a wall-time gain, so the trial was reverted. Row-store mutation
   and broader method-level server CPU remain to profile.
   A [single-row replay identity fast-path trial](benchmarks/results/2026-11-06-single-row-replay-identity-trial.md)
   preserved all ledgers but had no repeatable wall-time or CPU gain in a
   baseline/candidate/baseline external 8/64/8 run; it was reverted.
   A [managed-stack follow-up](benchmarks/results/2026-11-06-multidb-managed-stack-profile.md)
   sampled a separate-process wide-account run. It found substantial monitor
   and thread-pool wait time around statement execution and table access,
   but sampled thread time includes blocked workers and inlined frames obscure
   the exact lock. The next check should time statement-access manager holds
   and waits separately from row locks and catalog publication.
   [Direct statement-access counters](benchmarks/results/2026-11-06-statement-access-monitor-trial.md)
   then found roughly 67–115 cumulative seconds waiting to enter the shared
   manager monitor during the wide-account phase, versus zero measured
   statement-level table-availability waits. Skipping waiting-writer
   registration for immediately available statements preserved correctness
   but did not separate throughput from baseline variation; it was reverted.
   Per-database ordinary statement access remains a design target, subject
   to explicit-table and global-read-lock semantics.
   A [current-head 8/64/8 replay](benchmarks/results/2026-11-06-current-multidb-write-check.md)
   verified all 412 commits per database and measured 9.05/10.18/9.65 seconds;
   the wide-account phase remains within the earlier baseline variation.
   The [global commit access comparison](benchmarks/results/2026-12-15-global-commit-access.md)
   repeats that workload on both sides of the global read lock fix.
   The group-commit leader now drains successive batches iteratively. A
   continuously replenished queue previously grew one call frame per batch;
   the [focused regression and matched write check](benchmarks/results/2026-10-15-iterative-group-commit-drain.md)
   demonstrate bounded stack depth without changing ordering, checkpoint,
   failure, or backpressure semantics. This addresses sustained-drain safety,
   not the measured write-throughput gap.

3. Complex join-derived updatable views. [Bound joined-view updates](benchmarks/results/2026-11-25-bound-joined-view-update.md)
   probe fully bound physical primary keys for audited inner joins with
   signed-integer predicates. The native point-update median fell from
   5.01 ms to 3.29 ms. Two-table inner updates also use selective exact index
   prefixes while preserving source scan order. Traditional `EXPLAIN UPDATE`
   reports selected complete keys and prefixes with their key lengths.
   For two-table inner updates, signed-integer bounds on the next key part can
   narrow that prefix further and appear as `range` in the plan. `filtered`
   estimates, secondary index condition reporting, broader join shapes,
   exact JSON and TREE formatting, and the remaining wire latency are open.
   The follow-up carries a complete target key into
   write-lock selection when the filter names the join partner's key.
   The two-connection oracle agrees on disjoint progress, same-key waits,
   and visibility after a primary-key move. Joined-view updates
   use the chosen range for partner row claims, including existing rows
   moved into it by a pending transaction. Under repeatable read and
   serializable isolation, the same range detects published partner inserts
   with primary keys and waits before claiming the committed row.
   A [larger joined statement](benchmarks/results/2026-11-25-bound-joined-view-update.md#partner-ranges-inside-a-larger-joined-update)
   can also reuse the view range at these isolation levels, including
   composite bounds inferred from an outer physical relation or CTE.
   At READ COMMITTED and READ UNCOMMITTED, the audited standalone form
   uses a nonlocking partner read and retains its writable target lock.
   The [audited larger form](benchmarks/results/2026-11-25-bound-joined-view-update.md#lower-isolation-range-scans-in-larger-joined-updates)
   waits on its ordered range boundary and holds shared locks on
   qualifying partner rows. Fully bound signed-integer primary keys on
   [outer physical read operands](benchmarks/results/2026-11-25-bound-joined-view-update.md#outer-join-operand-locks)
   now wait for an owning transaction and retain a shared lock on the
   published row, including after a delete and reinsert. The same holds
   through [unfiltered derived projections and simple CTEs](benchmarks/results/2026-11-25-bound-joined-view-update.md#locks-through-projected-outer-sources),
   including renamed keys. Exact primary-key probes also support
   [unsigned integer keys](torture/findings/2026-11-26-joined-view-primary-key-gaps.md#unsigned-primary-keys),
   [decimal keys, including scientific notation](torture/findings/2026-11-26-joined-view-primary-key-gaps.md#exact-decimal-keys),
   and [binary literals, same-collation text, and typed dates](torture/findings/2026-11-26-joined-view-primary-key-gaps.md#binary-text-and-date-keys)
   on outer read operands. An explicit outer key also takes row and gap
   locks when a binary collation governs the mixed text comparison. In
   the audited inner join, a writable view row selected by its primary
   key drives the binary partner lookup using its stored spelling after
   the write lock is acquired. Other driving shapes remain open.
   [Audited materialized scans](benchmarks/results/2026-11-25-bound-joined-view-update.md#locks-through-materialized-outer-sources)
   retain shared locks according to scan order, early termination, and
   isolation. At REPEATABLE READ and SERIALIZABLE, an absent fully bound
   integer primary key now protects the interval between neighboring records
   in the audited joined-view updates. The
   [schedule oracle](torture/findings/2026-11-26-joined-view-primary-key-gaps.md)
   covers insertions, key moves, shared holders, open-ended intervals,
   changes to neighboring keys, savepoints, and the lifetime of live
   prepared XA claims with and without WAL. Both boundaries widen
   once no writer or consistent read view retains a deleted key. Direct updates and
   `ON UPDATE CASCADE` across databases also wait on the destination
   gap. Broader scans, other noninteger key types, and other join access paths
   remain open. An audited
   [nested checked view LEFT JOINed to a window CTE](torture/findings/2026-11-17-nested-window-outer-view.md)
   correctly remains read only, matching MySQL's metadata, rows, CHECK OPTION
   rejection, and mutation rejection. Procedures, functions, and triggers
   cover nested calls with local OUT/INOUT targets, typed locals, condition
   handlers, SIGNAL/RESIGNAL, branches, labeled loops, cursors, and sequential
   data-changing statements.

4. Broader spatial behavior. EPSG 4326 construction, axis order,
   coordinate domains, ellipsoidal point distance, line length, spherical
   point/multipoint distance, and linear units are covered alongside planar
   spatial indexes and operations; EPSG 3857 and 3395 projected geometry use planar
   metric operations, with `ST_Transform` among EPSG 4326, 3857, and 3395.
   [EPSG 32633 UTM zone 33N](torture/findings/2026-10-11-utm33-north.md)
   adds metre-based geometry and transforms through WGS 84;
   The [ETRS89 UTM zones 28N–37N](torture/findings/2026-10-11-etrs89-utm-zones.md)
   use the GRS 1980 ellipsoid, while the [WGS 84 UTM zone family](torture/findings/2026-10-11-wgs84-utm-zones.md)
   covers all 120 northern and southern zone definitions and transforms.
   [NAD83 UTM zones 1N–23N](torture/findings/2026-10-11-nad83-utm-zones.md)
   also preserve the NAD83-to-WGS84 datum shift. The
   [NAD27 geography](torture/findings/2026-10-11-nad27-helmert-oracle.md)
   uses Clarke 1866 and a seven-parameter datum shift;
   [NAD27 UTM zones 1N–22N](torture/findings/2026-10-11-nad27-utm-zones.md)
   use that datum's ellipsoid and direct same-datum transforms.
   `ST_SwapXY` covers all supported geometry shapes. Line interpolation and
   point-at-distance use planar segment lengths or MySQL's Andoyer/Thomas
   geographic strategy. Geographic multipoint distance is also covered;
   geographic point-set topology is covered; [ETRS89 (4258) and NAD83 (4269)](torture/findings/2026-10-11-grs1980-geographic-systems.md)
   geographic constructors, catalog rows, and distance use their GRS 1980
   ellipsoid and transform through WGS84.
   [EPSG 4030](torture/findings/2026-10-11-unspecified-wgs84-datum.md) uses
   WGS 84 ellipsoidal operations but refuses cross-SRS transforms without a
   datum shift. [Inverse projected longitude wrapping](torture/findings/2026-10-11-projected-longitude-wrap.md)
   follows MySQL across geographic and projected targets.
   Geographic [`ST_IsValid` for points, linework, polygons with holes, and multipolygons](torture/findings/2026-11-17-geographic-polygon-validity.md)
   now accepts the audited shapes, including collections of them. Validation
   uses geodesic ring contacts, containment, per-polygon interior connectivity,
   and disjoint filled interiors between components. The expanded oracle
   covers independent ring orientations, contact cycles, antimeridian and
   polar cases, and global inputs across WGS 84, GRS 1980, and Clarke 1866.
   [Rounded geographic contacts](torture/findings/2026-12-15-geographic-rounded-contacts.md)
   also account for the directions of the arcs at nearly coincident tips
   and at shared vertices with one very short edge.
   [Upper endpoints and short edges](torture/findings/2026-12-15-geographic-upper-tips.md)
   now use the bearings of the remaining arcs and require three angularly
   distinct edges in a ring. The maintained polygon probe matches across
   all three SRIDs. Very thin rings, rounded contacts and some three-component
   results still differ in the wider stress samples.
   [Global and antipodal containment counterexamples](torture/findings/2026-10-16-geographic-global-containment.md)
   now use Boost-shaped geographic winding and ring orientation; 3,600 random
   global point probes and 1,200 random, vertex, and antipodal probes matched
   MySQL 8.4.11. The [shared-endpoint correction](torture/findings/2026-11-17-geographic-shared-endpoint.md)
   and [Sjöberg intersection implementation](torture/findings/2026-11-17-geographic-intersection-fix.md)
   resolve both recorded global ring disagreements, including the missed
   crossing's 183.6 km distance error. The three-seed, 3,000-ring corpus now
   agrees with MySQL, as do 1,000 shared-endpoint triples and 3,000 independent
   line pairs across WGS 84, GRS 1980, and Clarke 1866. The
   [two-vertex line strategy](torture/findings/2026-12-17-geographic-line-contacts.md#how-fsdb-decides-contact)
   tests both directed arcs and applies geographic bounds to the predicates.
   [Geographic point-set overlays](torture/findings/2026-11-25-geographic-point-overlays.md)
   cover point membership on lines and in polygons, including hole boundaries.
   [Geographic line-string overlays](torture/findings/2026-10-11-geographic-line-topology-oracle.md#geographic-line-string-overlays)
   cover shared spans, isolated contacts, computed crossings, and audited
   zero-length operands. [Near-endpoint contacts](torture/findings/2026-10-11-geographic-line-topology-oracle.md#near-endpoint-precision)
   and [nearly contained spans](torture/findings/2026-10-11-geographic-line-topology-oracle.md#nearly-contained-spans)
   match the audited equatorial and meridional cases.
   [Multipart line overlays](torture/findings/2026-10-11-geographic-line-topology-oracle.md#multipart-line-overlays)
   preserve the tested component order, contacts, shared spans, and
   duplicate removal. Near contacts off those axes and nonzero polar
   and half-turn segments remain open.
   [Geographic line and area overlays](torture/findings/2026-11-06-geographic-residual-vertex-audit.md#geographic-line-and-area-overlays)
   split linework at geodesic polygon boundaries for all four overlay
   operations. [Isolated-contact coverage](torture/findings/2026-11-06-geographic-residual-vertex-audit.md#isolated-contacts-beside-clipped-linework)
   uses the finished clipped segments. [Contact order](torture/findings/2026-11-06-geographic-residual-vertex-audit.md#contact-order-within-monotonic-sections)
   follows monotonic sections and preserves the audited collinear turn
   order. [Spatially partitioned contacts](torture/findings/2026-11-06-geographic-residual-vertex-audit.md#contact-order-in-spatial-partitions)
   follow the audited section order across ordinary and antimeridian
   splits. [Unwrapped clipping longitudes](torture/findings/2026-11-06-geographic-residual-vertex-audit.md#unwrapped-clipping-longitudes)
   match MySQL's overlay output. [Geographic argument validation](torture/findings/2026-11-06-geographic-residual-vertex-audit.md#coordinate-ranges-in-spatial-function-arguments)
   matches the audited longitude and latitude errors, including after
   composition with extractors. [Geographic MBR predicates](torture/findings/2026-11-06-geographic-residual-vertex-audit.md#geographic-mbr-predicates)
   use geodesic, wrapped longitude, and degenerate bounds at scalar
   evaluation. The [complete scalar MBR family](torture/findings/2026-11-06-geographic-residual-vertex-audit.md#coverage-equality-overlap-disjointness-and-touch)
   also covers inclusive coverage, equality including empty bounds,
   overlap, disjointness, and touch. [SRID-restricted spatial indexes](torture/findings/2026-11-06-geographic-residual-vertex-audit.md#srid-restricted-spatial-indexes)
   accept supported projected and geographic columns. Geographic
   `MBRIntersects`, `MBRWithin`, and `MBRContains` can use geodesic
   bounds for candidate selection with a scalar recheck. [Equality, touch,
   overlap, and disjointness](torture/findings/2026-11-06-geographic-residual-vertex-audit.md#additional-mbr-index-predicates)
   can also use the spatial index. [Directed overlay turns](torture/findings/2026-11-06-geographic-residual-vertex-audit.md#november-26-overlay-interval-classification)
   classify the clipped intervals near corners. [Rounded overlay vertices](torture/findings/2026-11-06-geographic-residual-vertex-audit.md#rounded-overlay-vertices-and-source-order)
   close the remaining structured line/area differences.
   [Rounded endpoint rejection](torture/findings/2026-11-06-geographic-residual-vertex-audit.md#rejected-crossings-behind-rounded-endpoints)
   closes the remaining difference, union, and symmetric difference cases
   in the wider polar sweep. [Rounded source endpoints](torture/findings/2026-11-06-geographic-residual-vertex-audit.md#rounded-source-endpoints-in-the-point-pass)
   contribute isolated intersection points. [Coverage in solver radians](torture/findings/2026-11-06-geographic-residual-vertex-audit.md#coverage-in-solver-radians)
   closes the remaining seeded polar results against native macOS MySQL
   across WGS 84, GRS 1980, and Clarke 1866. [Geodesic bounds on rounded
   vertices](torture/findings/2026-11-06-geographic-residual-vertex-audit.md#rounded-vertices-beyond-geodesic-bounds)
   fix 72 mixed-latitude overlay results against both MySQL 8.4.11 builds.
   The [Linux crossing and coverage audit](torture/findings/2026-11-06-geographic-residual-vertex-audit.md#clipped-segment-coverage-and-crossing-arithmetic-on-linux)
   closes the structured overlay sweep and the audited polar intersections
   where both MySQL builds agreed. Other mixed-latitude and polar fixtures
   still differ against the pinned Linux image. Multipart overlay differences
   and spatial cost estimates remain open.
   [Cartesian mixed-collection overlays](torture/findings/2026-11-27-cartesian-collection-overlays.md)
   split nested members by dimension and match MySQL spatial equality in the
   audited SRID 0 and EPSG 3857 cases. Some WKT member ordering, ring starts,
   and line segmentation still differ.
   [Point-only predicates](torture/findings/2026-11-25-geographic-point-overlays.md#point-set-predicates)
   agree with the oracle for the audited near-equality, duplicate, and empty cases.
   [Nested point collections](torture/findings/2026-12-16-geographic-point-predicates.md)
   use the first representative of near-equal points in geographic predicates.
   [Point-only geometry collections](torture/findings/2026-11-25-geographic-point-overlays.md#point-only-geometry-collections)
   also participate in geographic overlays, including nested members and
   operation-specific result order. [Mixed geographic collections](torture/findings/2026-11-25-geographic-point-overlays.md#points-against-mixed-collections)
   support intersections with points and multipoints and subtraction from
   those point operands. [Geographic polygon union](torture/findings/2026-11-26-geographic-polygon-union.md)
   dissolves polygon and multipolygon boundaries, including in collections
   with lines and points. [Geographic polygon set operations](torture/findings/2026-11-26-geographic-polygon-union.md#intersection-difference-and-symmetric-difference)
   extend intersection, difference, and symmetric difference to polygon,
   multipolygon, and polygon-only collection operands. Near-degenerate
   turns still affect isolated intersection points and
   [symmetric difference lobes](torture/findings/2026-11-28-spatial-area.md#where-symmetric-difference-diverges).
   The two subtractions agree within 1 m² in the audited pairs. The final
   union's turn traversal and ring selection can change the output area
   when the operands are swapped. A [reduced triangle case](torture/findings/2026-11-28-spatial-area.md#triangle-reproduction-and-blocked-rings)
   also needs to exclude a blocked input ring that the final union did
   not traverse. [Turn classification at rounded endpoints](torture/findings/2026-11-28-spatial-area.md#turn-classification-at-rounded-endpoints)
   distinguishes the coordinate chosen for a contact from the direction
   of the boundary walk. [Touch turns](torture/findings/2026-11-28-spatial-area.md#touch-turns-and-region-switching)
   also need the connected ring region and the subtraction solver's
   coordinates for symmetric difference. Recognizing rounded endpoint contacts
   now produces valid results for ten previously rejected explicit unions
   in the sample. Seven of those still differ from MySQL in type or area.
   [Linux rounding in directed differences](torture/findings/2026-11-28-spatial-area.md#linux-rounding-in-directed-differences)
   improves exact boundary coordinates on the audited polygons.
   Shared-edge intersection now follows the source ring and preserves its
   vertices.
   [Clipping-ring start cuts](torture/findings/2026-11-26-geographic-polygon-union.md#clipping-ring-start-cuts)
   now follow MySQL's turn order inside a source edge and at straight
   source vertices. A few split decisions differ across MySQL builds.
   [Geographic difference ring starts](torture/findings/2026-11-28-spatial-area.md#ring-starts-in-geographic-differences)
   and clipped member order now follow proper crossings in the audited
   cases. [Exterior contacts](torture/findings/2026-11-28-spatial-area.md#exterior-contacts-in-geographic-differences)
   also follow the start and closing rules on retained rings.
   [Inward contacts](torture/findings/2026-11-28-spatial-area.md#inward-contacts-in-geographic-differences)
   preserve valid touching holes and order rings from the audited
   compound clips. Broader member ordering and polar endpoints remain open.
   [Geographic collection difference](torture/findings/2026-11-26-geographic-polygon-union.md#mixed-collection-difference)
   normalizes areas, lines, and points before applying the mask.
   [Geographic collection intersection](torture/findings/2026-11-26-geographic-polygon-union.md#mixed-collection-intersection)
   also clips normalized dimensions against each other and retains
   the collection's result order. [Geographic collection symmetric difference](torture/findings/2026-11-26-geographic-polygon-union.md#mixed-collection-symmetric-difference)
   applies normalized area, line, and point groups in sequence. Some
   near-boundary points, member grouping, and rounded area crossings
   still differ.
   Broader geographic polygon relation and precision rules remain open.
   Geographic [point-to-line distance](torture/findings/2026-10-11-geographic-point-line-distance.md)
   and [line-to-line distance](torture/findings/2026-10-11-geographic-line-line-distance.md)
   are covered for audited cases. [Point-to-polygon distance](torture/findings/2026-10-11-geographic-point-polygon-distance.md)
   covers audited holes, antimeridian crossings, and polar caps. [Line-to-polygon distance](torture/findings/2026-10-11-geographic-line-polygon-distance.md)
   covers audited crossings, containment, holes, and multipart shapes.
   [Polygon-to-polygon distance](torture/findings/2026-10-11-geographic-polygon-polygon-distance.md)
   covers audited overlap, containment, holes, and multipart shapes. A line
   exactly following a [geographic polygon hole edge](torture/findings/2026-10-14-geographic-hole-edge-touch.md)
   now reports boundary contact. The [offset recheck](torture/findings/2026-12-16-geographic-ring-position.md#a-line-beside-a-hole)
   matches the original seven meridians beside a hole, including
   intersection without touching, crossing or containment. Directed
   turns cover a single segment beside a chain of meridian edges,
   including [lines extending beyond the chain](torture/findings/2026-12-17-geographic-line-extensions.md).
   A separate hole or notch crossing the line still requires the general
   polygon test.
   The [point-distance decomposition](torture/findings/2026-10-14-geographic-edge-topology-audit.md#point-distance-decomposition-2026-11-04)
   traced the original 34 near-hole differences to the standalone hole line.
   [Endpoint ordering](torture/findings/2026-11-04-geographic-cross-track-trial.md#meridian-endpoint-ordering-follow-up),
   [radian refinement](torture/findings/2026-11-05-geographic-cross-track-reduced-length.md),
   and [vertex arithmetic](torture/findings/2026-11-06-geographic-residual-vertex-audit.md)
   narrowed the differences. The [winding control](torture/findings/2026-11-06-geographic-polar-hole-current-head.md)
   exposed regressions when all holes used standalone-ring orientation.
   The [platform comparison](torture/findings/2026-12-16-geographic-linux-distances.md)
   matches the original point and line distance samples. The
   [projection follow-up](torture/findings/2026-12-17-geographic-line-contacts.md#point-to-line-distance)
   resolved the short SRID 4258 distance on macOS ARM64.
   [Shared-endpoint and Sjöberg corrections](torture/findings/2026-11-17-geographic-intersection-fix.md)
   fixed two long-edge failures in the earlier 300-ring validity corpus.
   The expanded 3,000-ring corpus agrees.
   The coordinate-side line/polygon crossing candidates now retain ordered
   fractions, interpolated points, and boundary segments for the relation
   predicates. The overlay uses geodesic crossings and returns the short
   line fragments in those cases. The [directed first-turn refinement](torture/findings/2026-11-06-geographic-residual-vertex-audit.md#directed-proper-turns-in-linearea-predicates)
   closes the 11 original near-hole relation differences and four reverse-line
   differences. All 448 line/area fixtures now match in each direction.
   [Rounded endpoint rejection and paired turn azimuths](torture/findings/2026-11-06-geographic-residual-vertex-audit.md#rounded-endpoints-that-reject-a-turn)
   close the original seeded EPSG 4326 cases in both directions.
   [Rounded contact pairs](torture/findings/2026-11-06-geographic-residual-vertex-audit.md#rounded-contact-pairs-along-one-edge)
   close five cases in each direction of a wider EPSG 4326 set.
   [Directed mixed turns](torture/findings/2026-11-06-geographic-residual-vertex-audit.md#proper-turn-paired-with-a-rounded-endpoint)
   close the remaining cases in the 70-case offset sweep.
   [Reduced-latitude tangent and rounded turn rejection](torture/findings/2026-11-06-geographic-residual-vertex-audit.md#reduced-latitude-tangent-and-rounded-turn-rejection)
   close the dense offset sweep and the wider forward and reverse WGS 84
   sweeps. [Ordered proper entry and exit cuts](torture/findings/2026-11-06-geographic-residual-vertex-audit.md#interior-interval-between-two-proper-turns)
   recover the short corner crossing that sampling missed.
   [Paired trigonometry and signed cut distances](torture/findings/2026-11-06-geographic-residual-vertex-audit.md#near-coincident-endpoints-and-signed-cut-distances)
   resolve two near-vertex geometries in both directions.
   [Proper cuts and rounded polygon vertices](torture/findings/2026-11-06-geographic-residual-vertex-audit.md#proper-cuts-and-rounded-polygon-vertices)
   resolve the remaining cases in both directions of the independent holdout.
   Broader non-point topology beyond [point/line membership](torture/findings/2026-10-11-geographic-point-line-topology.md) and [point/polygon membership](torture/findings/2026-10-11-geographic-point-polygon-topology.md),
   and other reference systems remain open.

5. Extensible authentication providers. The built-in caching-SHA2, SHA-256,
   and native password exchanges are covered; external identity providers and
   proxy-user selection are not.

6. Replication, logging, broad engine counters, and the remaining metadata
   tail. Core command counters are live; replication remains architectural.
