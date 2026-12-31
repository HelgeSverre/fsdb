# Compatibility

How fsdb validates MySQL compatibility and where the implemented behavior has
important operational detail. This is not a blanket compatibility claim:
[GAPS.md](../GAPS.md) remains the authoritative ledger of open differences.

## Contents

- [Validation method](#validation-method)
- [Application gauntlet](#application-gauntlet)
- [Implemented surface](#implemented-surface)
- [Planning and correlated queries](#planning-and-correlated-queries)
- [Transactions and locking](#transactions-and-locking)
- [Spatial SQL](#spatial-sql)
- [Full-text search](#full-text-search)
- [GUI clients and introspection](#gui-clients-and-introspection)
- [TLS transport](#tls-transport)
- [Bulk wire commands](#bulk-wire-commands)
- [Temporal values, zones, and offsets](#temporal-values-zones-and-offsets)
- [Schema moves](#schema-moves)
- [Views and triggers](#views-and-triggers)
  - [Writable views](#writable-views)
  - [Triggers](#triggers)
- [Stored routines and events](#stored-routines-and-events)
- [ALTER execution options](#alter-execution-options)
- [HASH partitioning](#hash-partitioning)
- [Check constraints](#check-constraints)
- [Server settings](#server-settings)
- [Users, authentication, and privileges](#users-authentication-and-privileges)
  - [Catalogs and accounts](#catalogs-and-accounts)
  - [Authentication](#authentication)
  - [Grants, proxy grants, and roles](#grants-proxy-grants-and-roles)
  - [Host matching](#host-matching)
  - [Text-probed statements](#text-probed-statements)
  - [Deliberate limits](#deliberate-limits)

## Validation method

Compatibility evidence comes from focused MySQL-oracle regressions, the
differential and failure-injection harness, private Laravel application suites,
and pinned upstream applications. When another backend or an application's own
assumption differs, MySQL 8.4 decides the expected behavior.

`torture/` supplies the differential and failure-injection layers. Each lane
has a distinct contract:

| Lane | What it establishes |
|---|---|
| Differential suite | Generated SQL produces the same typed results, affected rows, and final state on fsdb and MySQL 8.4. |
| Compatibility contracts | Declarative text, prepared, error, lifecycle, and named-connection schedules match exact MySQL outcomes. |
| Syntax mutation | Valid feature statements and bounded token/comment mutations agree on acceptance, error code, and SQLSTATE. |
| Wire mutation | Authenticated command packets and client-capability profiles agree on response framing, errors, and connection survival. |
| Transaction concurrency | Prepared transactions preserve balances, ledger identity, rollback, and lock reuse under contention and disconnects. |
| Multi-database concurrency | Independent databases do not leak state and publish without an unnecessary catalog-wide bottleneck. |
| Durability | Acknowledged commits survive forced crashes; transactions remain atomic across WAL tails and snapshot rotation. |
| Capability inventory | Source-discovered statements, types, functions, and protocol flags expose every evidence axis the corpus has not yet exercised. |

Every divergence produces a replayable artifact. Exit code 0 means parity or
only hand-reviewed known gaps; 2 means a new fsdb finding. Exact commands and
artifact formats live in the [torture harness guide](../torture/README.md).

The primary differential lane uses a digest-pinned MySQL 8.4 image. Docker is
also preferred for deliberate cross-version probes: run each version as a
separate pinned campaign and record it with the evidence. A newer or older
server can identify a version boundary, but MySQL 8.4 remains fsdb's semantic
baseline.

The ordered DML battery covers every supported `REPLACE` source form in both
client affected-row modes. It includes unchanged replacements, conflicts
across unique keys, same-statement key reuse, defaults, source ordering,
composite indexes, checked views, and ordered trigger side effects.

For `INSERT ... SELECT ... ON DUPLICATE KEY UPDATE`, assignments may read
qualified columns from direct, derived, and joined SELECT sources, including
source columns omitted from the inserted projection and qualified correlations
inside assignment subqueries. `VALUES(column)` remains available for the
candidate value.

The scalar-expression battery covers numeric, string, network, temporal, JSON,
row-value, subquery, and aggregate edge behavior. Spatial comparisons use
topology rather than WKT vertex order and exercise relations, overlays, signed
default buffers, independently configured point, join, and end strategies,
typed line, polygon, multi-geometry, and collection property accessors, and
typed constructors plus geographic input/output axis-order options across text
and binary forms.

For simple full scans, `EXPLAIN` can show `type=index` and `Using index`
with a selected key and no `possible_keys`. The key supplies the requested
values even though no predicate narrows the search. The tabular format
returns numeric `id`, `rows` and `filtered` fields. Estimates and some
correlated plans can still differ from MySQL.

For [dependent equality lookups](../torture/findings/2026-12-17-dependent-indexes.md),
`ref` lists constants and outer columns in index order. A unique key can
produce `eq_ref` when at most one row can match. A partial key or a
null-safe lookup that can match several NULLs can produce `ref`.

An ungrouped single-table `HAVING` may use an output alias or a directly
selected column. For example, `SELECT id, v+1 AS x FROM t HAVING x>5`
can filter on `x`. Filtering on `v` there raises 1054 unless the projection
also exposes `v`.

A [subquery in `HAVING`](../torture/findings/2026-12-17-having-and-filtered-scans.md) can
refer to a projected alias. For example, `x` in the inner predicate below
comes from the outer projection if neither table has a column named `x`.

```sql
SELECT p.id + 1 AS x
FROM parents AS p
GROUP BY p.id
HAVING EXISTS (SELECT 1 FROM children AS c WHERE c.parent_id = x);
```

A grouped query exposes group keys and directly selected columns to that
subquery. A hidden outer column raises 1054 even on an empty table.
Referring to an aggregate alias from the subquery raises 1247. A window
alias in `HAVING` raises 3594. Window functions such as `ROW_NUMBER()`
number the rows left after filtering.

Planner regressions pair each accelerated predicate with a scan-only twin and
check the selected access through `EXPLAIN`. Literal values and the supported
row-independent numeric expressions are exercised across equality, `IN`,
comparison ranges, `BETWEEN`, ordering, and mutation paths. Overridden host
functions must remain on the ordinary execution path and are never invoked
while a plan is selected. Competing equality, membership, spatial, and range
paths are also checked for one shared cardinality choice across SELECT, DML,
locking reads, join-source narrowing, and `EXPLAIN`. Fully covered `OR`
predicates additionally verify deduplicated equality, membership, range, and
spatial unions, including a scan fallback when any branch is uncovered.
Compatible `AND` predicates verify exact candidate intersections for writes
and locks, plus the read-cost gate that retains a cheaper single-index plan
when constructing an intersection would cost more than its row reduction.
Supported unary functional-key compositions additionally run against scan
twins across equality, ordering, grouping, mutation, correlated subqueries,
numeric- and compatible text-result ranges, pass-through derived tables and
CTEs, extension overrides, and WAL recovery. Text-range controls include
folded collations and an explicit collation mismatch that must retain the scan
path.

The parser accepts MySQL's `INSERT ... SET`, singular `VALUE` and optional
`ROW` constructors, substring-based `TRIM` modes, `ALL`/`DISTINCTROW`, and
the optimizer-only SELECT modifiers without changing query results.

## Application gauntlet

Private Laravel suites exercise migrations and application behavior without
database-specific patches:

| Application | Oracle result |
|---|---|
| App A | full parity |
| App B | residual failures reproduce identically on real MySQL (app-side factory/collation bugs) |
| App C | behavioral equivalence with real MySQL (identical failure set from an app-side factory bug) |
| App D | residual failure is a sqlite-only PRAGMA introspection test that fails identically on real MySQL |
| App E | full backend-facing suite; residual failures are app-side or real-MySQL-identical, with one documented order divergence on an unordered query |

The private codebases use stable labels here. Their framework versions and
test inventories belong in captured campaign evidence rather than this
maintained overview.

The public [application smoke suite](../smoke/README.md) adds pinned Gitea,
MediaWiki, Drupal, Nextcloud, Shopware, Ghost, Moodle, WordPress, Rails, and
Magento probes across Go, PHP, Node.js, and Ruby client stacks. Failures are
classified against the same pinned project on MySQL 8.4 before they become fsdb
compatibility findings.

## Implemented surface

The implemented surface includes:

- the MySQL wire protocol, forward-only prepared cursors, and policy-controlled
  zlib or Zstandard compression;
- mysql CLI, PDO/mysqli, MySqlConnector, Doctrine DBAL, mysql2, and Active
  Record compatibility through focused or application-level probes;
- the SQL engine, Laravel migrations, multi-table DML, and `EXPLAIN`;
- the embedding API, opt-in persistence, and lazy result streaming.

Evidence comes from external clients, reference application suites, focused
MySQL-oracle regressions, the differential harness, and performance profiles.
No single lane is treated as proof of complete MySQL compatibility.

## Planning and correlated queries

- MySQL allows `CROSS JOIN` with `ON` or `USING`. These forms work like
  `INNER JOIN` in reads, views and joined writes. Without a condition,
  `CROSS JOIN` returns every pair. An `ON` inside a parenthesized join
  cannot see a sibling outside that group in the same query block.
  [Binding examples](../torture/findings/2026-12-16-fulltext-correlated-keys.md#join-diagnostics)
  show which error appears when several references are invalid.
- In simple two-table equality joins on text keys, a multi-value numeric
  `IN` can move to the driving table. For example, `'①'` and `'1'` compare
  equal under `utf8mb4_0900_ai_ci`, yet only the second converts to the
  number one. Changing `ORDER BY`, opening the indexed table from another
  connection or running `ANALYZE TABLE` can change which rows qualify.
  Fsdb uses the current index contents when sampling. MySQL's background
  statistics can differ with load order. The [join example and measurements](../torture/findings/2026-12-15-numeric-join-order.md)
  include the warning sequence and the remaining differences.
- Quoted numbers above 2^53 can match different rows in a correlated
  filter on `k` and on `k + 0`. A stored `BIGINT` can retain the exact
  key while the expression compares as `DOUBLE`. For a list of quoted
  numbers, an index can narrow the candidates before the comparison.
  The [worked example](../torture/findings/2026-12-16-correlated-numeric-bounds.md)
  shows the results with and without the index.
- In correlated `BETWEEN` and `NOT BETWEEN` predicates with two quoted
  bounds, both ends share a comparison type. For example, forcing a
  secondary index on a decimal column can exclude a neighboring key
  that a scan would round to the same `DOUBLE`. The [interval examples](../torture/findings/2026-12-16-correlated-numeric-intervals.md)
  show which rows match and when the plan changes the warning count.
- In `EXISTS`, a redundant `DISTINCT` or `GROUP BY` drops out before
  `OFFSET` counts rows. Two identical matches can therefore satisfy
  `EXISTS(SELECT DISTINCT 1 FROM child c WHERE c.k = p.k LIMIT 1 OFFSET 1)`.
  Adding `GROUP BY c.k HAVING 1` leaves a single group, so the same
  offset exhausts it. A complete index count can answer the first form.
  If an indexed range also needs a simple integer filter, Fsdb can stop
  once it finds the first qualifying row past the offset. See the
  [worked example and binding rules](../torture/findings/2026-12-30-exists-offset.md).
- In a correlated `EXISTS`, `HAVING COUNT(*) = 0` can pass when no
  children match. Adding `GROUP BY c.k` leaves no group in that case.
  If `c.k = p.k` fixes the group and the remaining filter can be checked
  without conversions or side effects, an indexed probe can stop at the
  first match. For `HAVING COUNT(*) >= 3` it can stop at the third.
  Fsdb still checks names and operand widths in a redundant grouped
  `ORDER BY` before discarding the sort. See the
  [count examples and measurements](../benchmarks/results/2026-12-31-count-having.md).
- Indexed correlated lookups include audited scalar aggregates and ordered
  `LIMIT` queries over numeric, text, and temporal keys. Composite seeks can
  use an equality prefix followed by a range. Direct projections and selected
  bounded expressions in derived tables or CTEs preserve the underlying
  access path. See the [top-N oracle](../torture/findings/2026-11-26-correlated-index-top-n.md)
  and the [derived projection cases](../torture/findings/2026-11-27-correlated-derived-top-n.md).
- Eligible correlated `TIMESTAMP` lookups can translate named-zone bounds
  into disjoint UTC ranges. This matters when a daylight-saving clock change
  repeats a local time. Comparison, sorting, and window behavior still
  depend on the SQL expression and access path. See the
  [timestamp top-N findings](../torture/findings/2026-11-27-correlated-timestamp-top-n.md).
- Selected numeric predicates push into singly referenced materialized CTEs,
  grouped CTEs, and set-operation CTEs when the pushdown preserves the
  result. `NO_MERGE` can target an individual CTE reference. Inspect
  `EXPLAIN` for the specific statement. MySQL cost estimates and additional
  plan shapes remain in the [query execution gaps](../GAPS.md#2-query-execution).
- SQL-text `PREPARE` accepts multiline statements. Audited `FOUND_ROWS()`
  cases account for a consumed offset and for `SQL_CALC_FOUND_ROWS` counting
  beyond the returned limit.

## Transactions and locking

REPEATABLE READ retains the first committed read view and overlays the
transaction's own writes after a write refresh. READ COMMITTED refreshes
each statement. In an open SERIALIZABLE transaction, ordinary table reads
use shared locking in the covered paths. A writer can commit alongside
disjoint changes when it retains locks for every read. This includes
supported primary-key reads, point writes and some joined-view updates.
See [SERIALIZABLE commit behavior](../torture/findings/2026-12-16-serializable-commits.md).

Simple aggregates lock the input rows they visit. For example, a count can
protect the entire primary range even when an offset discards its only
result. A scalar lookup can hold a lock on a second table, including in
`SET`, an `UPDATE` assignment or a simple `BEFORE UPDATE` trigger. The
[shared read examples](../torture/findings/2026-12-16-serializable-reads.md)
show which isolation levels block a competing writer. An uncovered grouped
read or a more complex trigger can still require full snapshot validation
and lead to error 1205 at commit.

Audited primary-key seeks, ranges, and clustered scans coordinate row locks
with insertion gaps. An ordered range without `LIMIT` can lock a neighboring
record when a reverse scan runs past the last match. Rolling back to a
savepoint retains read gaps if the engine was already active at that
savepoint. The covered `NOWAIT` and `SKIP LOCKED` paths account for
pending inserts. READ COMMITTED generally leaves unrelated insertions free.
An unrelated secondary index can coexist with a primary cursor when the
secondary cannot cover the projection or supply a bound. Selected ordered
secondary seeks also wait or skip in cursor order. Some range boundaries
and composite access paths still differ. See
[primary locking reads](../torture/findings/2026-11-26-explicit-primary-locking-reads.md)
and [ordered secondary locking](../torture/findings/2026-11-27-ordered-secondary-locking.md).

A [covering secondary scan](../torture/findings/2026-12-17-covering-scans.md)
can take shared locks on the index entries alone. A primary-key lookup
can then update an unindexed column, while an update using the scanned
index can wait even if it changes only that column. Supported full scans
at SERIALIZABLE and REPEATABLE READ with `FOR SHARE` also protect insertions.
`FOR UPDATE` locks the underlying primary records. A scan that times out
can keep locks on earlier entries until the transaction ends.

A consistent snapshot can reject a covering index created later with error
1412. Coverage includes outer columns needed by scalar subqueries, even
when they appear only in `WHERE`, `HAVING` or `ORDER BY`. The same check
applies to the selected inner key of a dependent lookup. A prepared query
can bind a hint naming a new index and then fail at execution if it uses
that index. Preparing the query alone does not establish a read view.

A [filtered covering scan](../torture/findings/2026-12-17-having-and-filtered-scans.md)
can also hit 1412. For example, a primary key condition that matches the
entire table can still let MySQL choose the new secondary index for
`COUNT(*)`. Fsdb checks that choice before acquiring primary row locks.
An error leaves the transaction open. A selective primary range can still
succeed and hold locks within its range.

Ordinary transactions retain metadata locks on opened permanent tables.
Conflicting DDL waits for release, and eligible locks acquired after a
savepoint can be released by rollback to that savepoint. Prepared XA
transactions retain their claims, including metadata ownership in the audited
recovery cases. Concurrent writes recheck occupied unique-key destinations
after a wait, including audited updates and upsert batches.
[Concurrency gaps](../GAPS.md#7-transactions-and-concurrency).

## Spatial SQL

For eligible single-table statements, a spatial index can narrow
`MBRIntersects`, `MBRWithin`, `MBRContains`, `MBREquals`, `MBRDisjoint`,
`MBROverlaps`, and `MBRTouches` with a suitable constant geometry operand.
The index stores bounding rectangles and execution still validates each
candidate. Supported geographic SRSs can use this path as well as planar data.
Scalar MBR predicates also include `MBRCovers` and `MBRCoveredBy`.

| Area | Implemented operations |
|---|---|
| Constructors and accessors | Numeric `POINT(x, y)`, `ST_MakeEnvelope`, point coordinate getters and setters `ST_X` and `ST_Y`, and the geohash family `ST_GeoHash`, `ST_LatFromGeoHash`, `ST_LongFromGeoHash`, and `ST_PointFromGeoHash` |
| Distance and length | `ST_Distance` for supported point, line, and polygon combinations including geographic polygons with holes, `ST_Length` for lines, and `ST_Distance_Sphere` for points and multipoints |
| Area and shape comparison | `ST_Area` for polygons and multipolygons, discrete `ST_FrechetDistance` for lines, and `ST_HausdorffDistance` for supported point and line types |
| Validation and collection | `ST_IsSimple`, `ST_Validate`, planar `ST_Simplify`, and grouped or windowed `ST_Collect` |
| Overlay | Intersection, union, difference, and symmetric difference for audited Cartesian and geographic shapes, including selected mixed collections |

With EPSG 4326, the default input order is latitude then longitude.
Geographic `ST_Distance` returns metres unless you specify a supported
linear unit. Here the point lies on the line at longitude 1, so the
distance is zero.

```sql
SELECT ST_Distance(
  ST_GeomFromText('POINT(2 1)', 4326),
  ST_GeomFromText('LINESTRING(1 1,3 1)', 4326)
) AS metres;

SELECT ST_Area(ST_GeomFromText('POLYGON((0 0,2 0,2 3,0 3,0 0))')) AS area,
       ST_GeoHash(10.75, 59.91, 8) AS geohash;
```

Use `ST_Intersects` to test intersection. A short distance can round to
zero even when the geometries are disjoint. A point on the edge of a
hole touches the polygon and has `ST_Within = 0`. At very small offsets
from an edge, [a line can intersect without touching, crossing or lying
within the polygon](../torture/findings/2026-12-16-geographic-ring-position.md#a-line-beside-a-hole).
For a line very close to a north–south edge, [reversing the line can
change the result](../torture/findings/2026-12-16-geographic-meridian-turns.md).
This also applies when the line [extends past one or both corners](../torture/findings/2026-12-17-geographic-line-extensions.md).
For [two nearby north–south lines](../torture/findings/2026-12-17-geographic-line-contacts.md),
a small shift in longitude can change a touch into a disjoint pair
while the distance stays zero. Near a hole or a segment endpoint,
[MySQL results can vary by platform](../torture/findings/2026-12-16-geographic-linux-distances.md).

For geographic predicates, [point-only collections](../torture/findings/2026-12-16-geographic-point-predicates.md)
can include nested points, multipoints and empty members. The first
representative of near-equal points is retained. A shared endpoint of
two connected lines is interior to their multiline, so a point there
can satisfy `ST_Within` and fail `ST_Touches`.
The [spatial gap ledger](../GAPS.md#3-built-in-functions) tracks the remaining
differences and the reference systems tested for each operation.

## Full-text search

Fsdb maintains `FULLTEXT` indexes for the default word parser and for
`WITH PARSER ngram`. `MATCH ... AGAINST` supports natural-language, Boolean,
and query-expansion searches in the covered combinations. The
`ngram_token_size` startup setting defaults to two characters. Configure it
before creating and populating ngram indexes.

Current CJK coverage includes pinned Chinese and Japanese collation weights
on audited SQL and posting paths, plus ngram phrase parsing, wildcard
matching, stopwords, and relevance. Results can depend on collation,
tokenization, and posting-cache state. Per-table and server-wide cache
thresholds control synchronization of cached postings and are configured
at startup. See the [ngram prefix findings](../torture/findings/2026-11-27-ngram-collation-prefixes.md)
and [full-text gaps](../GAPS.md#11-full-text-search).

```sql
CREATE TABLE documents (
    id INT PRIMARY KEY,
    body TEXT NOT NULL,
    FULLTEXT KEY by_body (body) WITH PARSER ngram
);
INSERT INTO documents VALUES (1, '東京駅'), (2, '大阪駅');
SELECT id FROM documents WHERE MATCH(body) AGAINST('東京' IN BOOLEAN MODE);
```

A mergeable view can rename an indexed column. Search the name the view
exposes. A filtered view still ranks matches against the base table's full
index. A computed expression such as `UPPER(body)` cannot stand in for the
indexed column. Materialized views cannot supply a full-text index.

In an outer join, a missing document has a `MATCH` score of zero. Use a
non-nullable document key to distinguish it from a real document with no
matching terms. The following query returns both rows, with a null
`d.id` and zero relevance for row 2.

```sql
CREATE VIEW stations AS
    SELECT id, body AS station FROM documents WHERE id = 1;

SELECT src.id, d.id, MATCH(d.station) AGAINST('東京' IN BOOLEAN MODE) AS relevance
FROM documents AS src
LEFT JOIN stations AS d ON d.id = src.id
ORDER BY src.id;
```

The [join and write examples](../torture/findings/2026-12-15-fulltext-outer-joins.md)
also cover grouped joins, search bounds and concurrent updates.

A correlated `COUNT(*)` can use an indexed owner key alongside `MATCH`.
For example, if `d.owner_id=o.id`, a condition on `o.id` can narrow the
documents scored for each outer row. This includes compatible equality,
`IN` and `BETWEEN` conditions. Relevance still depends on the whole index.
See the [example with joined owners](../torture/findings/2026-12-16-fulltext-correlated-keys.md#correlated-join-keys).

For a specific first document,
use `ORDER BY` with a unique tie-breaker before `LIMIT 1`. For membership,
`COUNT(*) > 0` avoids a [difference with repeated full-text probes](../torture/findings/2026-12-16-fulltext-correlated-keys.md#remaining-difference-with-dependent-searches)
observed with `EXISTS` on MySQL 8.4.11.

## GUI clients and introspection

The introspection surface follows queries sent by real clients. Fixtures cover
TablePlus connect, browse, and structure flows and phpMyAdmin query builders.
Supported `information_schema` descriptors are pinned against MySQL 8.4.

The [native TablePlus run](../torture/findings/2026-11-26-tableplus-compatibility.md)
also verified paging and sorting, grid edits, composite-key and keyless
tables, CSV import/export, TLS with a restricted account, schema creation,
and routine and trigger inspection. Its Backup workflow uses `mysqldump`.

MySQL 8.4's `mysqldump` with `--single-transaction --routines --triggers
--events` round-trips tables, generated columns, foreign keys, views,
triggers, routines, and events in both directions between fsdb and MySQL.
Storage options such as `ROW_FORMAT` and index comments are read but not kept.

The fixture also includes `SHOW SLAVE STATUS`, which MySQL 8.4 rejects with
1064; accepting a familiar but removed statement would be a compatibility bug.

Stored views, triggers, procedures, functions, parameters, and events populate
their corresponding catalogs. `PROCESSLIST`, `Threads_connected`, and `KILL`
operate on the live connection registry. `KILL QUERY` interrupts the running
statement with 1317 and keeps the session and its open transaction.

`information_schema.INNODB_TRX` exposes active seeded transactions, including
their isolation mode, logical write weight, and held row stripes. InnoDB-only
lock-memory and scheduling fields remain zero or NULL.

## TLS transport

Supplying `--ssl-cert` and `--ssl-key` enables TLS 1.2 and 1.3 on the MySQL
listener. The same `ssl-cert`, `ssl-key`, `ssl-ca`, and
`require-secure-transport` options work in the server sections of an option
file. `ssl-ca` requests client certificates and validates them against every
CA certificate in the PEM file.

Plaintext full authentication uses a process-local RSA key unless matching
`caching-sha2-password-private-key-path` and
`caching-sha2-password-public-key-path` settings are supplied. The equivalent
`sha256-password-*` pair configures the deprecated SHA-256 plugin. Embedding
hosts can provide either private key through `Db.withAuthenticationRsaKey`;
fsdb derives and serves its public half. `SHOW STATUS` exposes the active keys
as `Caching_sha2_password_rsa_public_key` and `Rsa_public_key`.

`--require-secure-transport` rejects plaintext handshakes with 3159. Embedding
hosts supply already-loaded `X509Certificate2` values through
`Db.withTlsCertificate` and `Db.withClientCertificateAuthority`, while
`Db.requireSecureTransport` enables the same plaintext restriction.

Accounts created with `REQUIRE SSL` reject plaintext authentication. Accounts
created with `REQUIRE X509` also require a client certificate that chains to a
configured client CA. When extended key usage is present, it must permit client
authentication.

Account-specific transport attributes use the same `CREATE USER` and `ALTER
USER` grammar as MySQL:

```sql
CREATE USER 'service'@'10.%'
  REQUIRE SUBJECT '/CN=service-client'
          ISSUER '/CN=application-ca'
          CIPHER 'TLS_AES_256_GCM_SHA384';
```

`SUBJECT`, `ISSUER`, and `CIPHER` can appear in any order, with an optional
`AND` between attributes. Repeating an attribute is rejected. Subject and
issuer policies require a client certificate that first passes CA validation;
their slash-form names and the negotiated cipher are then compared exactly.
The same values persist in `mysql.user` and appear in `SHOW CREATE USER`.
`COM_CHANGE_USER` retains the established connection's TLS identity when it
authenticates the replacement account.

## Bulk wire commands

`CLIENT_MULTI_STATEMENTS` and `CLIENT_MULTI_RESULTS` permit semicolon-separated
COM_QUERY batches. Results retain one packet sequence and mark every successful
nonfinal result with `SERVER_MORE_RESULTS_EXISTS`; an error stops the remaining
statements.

`LOAD DATA LOCAL INFILE` is disabled by default. An operator enables it with
`local_infile=ON` in configuration or `SET GLOBAL local_infile = ON`; the
client must also negotiate `CLIENT_LOCAL_FILES`. fsdb requests the named file
from the client and never resolves or opens that path on the server. Uploads
are capped by `max_load_data_bytes` (64 MiB by default), drained to their empty
packet terminator, and then rejected with 1153 when over the cap.

The supported load subset accepts utf8mb4, utf8mb3/utf8, latin1 (cp1252),
and ASCII input with string field/line delimiters, optional single-character
enclosure and escape markers, `REPLACE` or `IGNORE`, header-line skipping,
target columns or user variables, and ordered `SET` transformations.

Server-side `LOAD DATA INFILE` uses the same decoder and executor. It also
requires the global `FILE` privilege and is disabled by the default
`secure_file_priv=NULL`. Set `secure_file_priv` to an existing absolute
directory to confine reads there; path traversal and symbolic-link escapes are
refused. An empty option-file value deliberately allows every path visible to
the fsdb process. Server reads share the `max_load_data_bytes` ceiling.

`SELECT … INTO OUTFILE` and `SELECT … INTO DUMPFILE` use that same path policy
and global `FILE` privilege. `OUTFILE` supports MySQL's character set, field
terminator, enclosure, escape, line-prefix, and line-terminator options;
`DUMPFILE` writes the unformatted bytes from at most one row. Both create a new
server-owned file and refuse to replace one that already exists.

## Temporal values, zones, and offsets

The session `time_zone` accepts MySQL's numeric offsets, `SYSTEM`, and named
zones populated in `mysql.time_zone*`. It drives current-time functions, Unix
timestamp conversion, TIMESTAMP storage, and result rendering. `CONVERT_TZ`
uses the same catalog rules. Successfully loaded zones are cached until restart,
as in MySQL; load or update the tables before opening sessions that use them.
Leap-second-aware zones (`Use_leap_seconds = Y`) remain unsupported.

Repeated local times select the earlier UTC instant. Skipped local times map
to the transition boundary while retaining fractional seconds. Strict TIMESTAMP
writes reject skipped times with error 1292; non-strict writes normalize them
and report warning 1299.

DATETIME and TIMESTAMP strings may carry a numeric offset such as
`2024-01-01 10:10:10.123456+05:30`. Both are converted into the active session
zone on input. DATETIME retains that converted wall time; TIMESTAMP retains the
corresponding UTC instant and follows later session-zone changes. The same
conversion path handles typed temporal literals, casts, scalar functions,
ordinary writes, and prepared string parameters.

Offsets use MySQL's `-13:59` through `+14:00` range. The `-00:00` spelling,
named suffixes, malformed widths, and out-of-range offsets are rejected or
coerced according to the active SQL mode. Zero date parts remain invalid when
an explicit offset is present.

`ALLOW_INVALID_DATES` relaxes full calendar checking for DATE and DATETIME.
Values such as `2023-02-31` retain their written fields while month and day
must still be within 1–12 and 1–31. The rule also applies to defaults, casts,
typed temporal literals, ordinary writes, and prepared string parameters.
`NO_ZERO_DATE` and `NO_ZERO_IN_DATE` remain separate policies, and TIMESTAMP
always requires a valid calendar date.

## Schema moves

`CREATE DATABASE` and `ALTER DATABASE` persist the default charset and
collation. New tables inherit the database default unless the table or
column specifies its own. Changing the database default leaves existing
columns with their recorded settings. `SHOW CREATE DATABASE` and
`INFORMATION_SCHEMA.SCHEMATA` expose the stored default.
[Database character defaults](../torture/findings/2026-11-27-database-character-defaults.md).

`RENAME TABLE` evaluates its pairs from left to right and publishes the whole
statement atomically. This permits swaps through an intermediate name and
ensures a later missing source or occupied target leaves every earlier object
unchanged. `ALTER TABLE ... RENAME` uses the same move path and may combine the
rename with other supported alterations.

Base tables may move between databases. Rows, AUTO_INCREMENT state, generated
check and foreign-key names, outgoing references, and incoming references move
with the table. The source requires `ALTER` and `DROP`; the destination requires
`CREATE` and `INSERT`. Grants remain attached to their original object names,
matching MySQL.

Views may be renamed within their database. MySQL rejects a cross-database view
move, or a cross-database move of a table that has triggers; fsdb returns the
same errors rather than detaching those stored objects from their schema.
See MySQL 8.4's [`RENAME TABLE` reference](https://dev.mysql.com/doc/refman/8.4/en/rename-table.html)
for the corresponding object, privilege, and metadata-lock rules.

## Views and triggers

MySQL views are stored queries, not persisted materialized results. `MERGE`
rewrites a referencing statement against the underlying tables, while
`TEMPTABLE` builds a temporary result for that statement; MySQL has no
materialized-view object. See the MySQL 8.4 documentation for
[view creation](https://dev.mysql.com/doc/refman/8.4/en/create-view.html) and
[view processing algorithms](https://dev.mysql.com/doc/refman/8.4/en/view-algorithms.html).

fsdb supports stored queries broadly and a shape-checked writable surface:

- `CREATE [OR REPLACE] [ALGORITHM=...] [DEFINER=...] [SQL SECURITY ...]
  VIEW`, `ALTER VIEW`, and `DROP VIEW [IF EXISTS]`.
- Nested views, joins, unions, CTEs, grouping, windows, and the rest of the
  supported SELECT grammar inside a definition.
- Direct single-table projections with a static predicate use MERGE-like
  evaluation, allowing the base table's indexes and streaming `LIMIT` path to
  serve reads. Other shapes use one typed TEMPTABLE-like result per statement.
  A later statement always reevaluates the definition against current base
  rows.
- Definitions execute under the recorded creator's privileges; revoking the
  definer's access to an underlying table makes later reads fail.
- Persistence through the WAL and snapshots, plus `SHOW [FULL] TABLES`,
  `SHOW CREATE VIEW`, `information_schema.TABLES`, and
  `information_schema.VIEWS` metadata.
- Projection metadata in `information_schema.COLUMNS`, `DESCRIBE`, `SHOW
  COLUMNS`, and `SHOW TABLE STATUS`. This path reads the stored definition
  without running it, so empty and nondeterministic views have the same
  metadata shape as populated views.
- Numeric display widths and `ZEROFILL` survive direct view projections;
  computed expressions and unions discard them as MySQL does.

### Writable views

Single-table views and nested views over that shape accept `UPDATE` and
`DELETE`, including predicates over computed projections. A view's `ORDER BY`
guides limited updates and deletes, survives direct nesting, and yields to an
explicit outer `ORDER BY`.
Audited joined `UPDATE` and `DELETE` can use mergeable single-table views as
targets, including computed projections used as filters. Caller subqueries
resolve exposed view columns, and saved views keep their permanent base-table
bindings when a session creates a temporary table of the same name.
[Joined view writes](../torture/findings/2026-11-26-joined-update-shadow.md).

Direct physical inner-join views accept `UPDATE` against one component table
and `INSERT` with an explicit column list against one insertable component.
For views over two base tables joined by an explicit `LEFT JOIN ... ON`
or `RIGHT JOIN ... ON`, MySQL reports `IS_UPDATABLE = 'NO'` and rejects
a standalone update. A [joined `UPDATE`](../torture/findings/2026-12-15-fulltext-outer-joins.md#updating-an-outer-join-view)
can still change one component. Only existing rows are updated, even on
the nullable side. Join-view `DELETE` and `REPLACE` remain unsupported, as
do writes to multiple components of the same view in one statement.

When the update selects a [prefix of a composite primary key](../torture/findings/2026-12-16-outer-view-prefixes.md),
each matching row can supply a different key for the other tables. For
example, under `utf8mb4_0900_ai_ci`, `tenant = 'CAFE'` can reach both
`('Café', 10)` and `('cafe', 20)`. A concurrent move from 20 to 30 can
make the statement wait for a new partner at 30. The exact waits can still
differ when MySQL chooses a full scan on a small table.

A [secondary index lookup](../torture/findings/2026-12-16-outer-view-secondary.md)
can wait for an insert before the matching row is visible. After the wait,
the joined update uses the current lookup values and writes each matching
primary key once. This path covers whole-column integer and decimal indexes
with a supported numeric primary key. At SERIALIZABLE, Fsdb checks the
final lookups after a wait. The [audited disjoint writes](../torture/findings/2026-12-16-serializable-commits.md#joined-view-updates)
can commit in either order when every input remains protected.

Only direct column projections are assignable. Computed columns return 1348.
A component is insertable only when each selected projection for that
component is direct, no base column is repeated, and every required base column
is exposed.

Uncorrelated scalar subqueries in the projection keep direct columns
updatable but make the view noninsertable; a dependent projection is refused
for writes. Scalar and correlated subqueries in a view predicate remain part
of the lowered base-table write.

Mergeable component views and a simple outer view layer retain the join's
writable targets, predicates, and per-component checks when their stored
security identity is unchanged. A nested component with a different definer
or security mode remains a read-only source in the outer view.

For UPDATE, an aggregate or UNION component may remain materialized and
read-only while another component supplies the writable columns. INSERT
through a join still requires every component to be mergeable.

Single-table insertable views additionally accept `INSERT`, `INSERT ...
SELECT`, `REPLACE` in each supported source form, and `ON DUPLICATE KEY
UPDATE`. Every written or referenced column must be exposed, and the privilege
identity is checked at every nested view boundary. `LOCAL` and `CASCADED`
check predicates compose through nested views and are reported by `SHOW CREATE
VIEW` and `information_schema.VIEWS`. `SQL SECURITY DEFINER` and `SQL SECURITY
INVOKER` use their respective privilege identities.

Explicit definers require the selected account or `SUPER` authority. Missing
definers are retained with a 1449 note and fail closed when executed. `ALTER`
preserves omitted declaration options.

`TEMPTABLE` views are non-updatable. `MERGE` and `UNDEFINED` remain planner
hints over fsdb's shape-driven execution; incompatible `MERGE` definitions
become `UNDEFINED` with warning 1354. Creation validates the saved SQL grammar
but defers missing dependency and output-shape errors until the first read.
`SELECT *` follows the base table's current columns instead of freezing them at
creation.

### Triggers

Trigger execution has stronger behavioral coverage than its syntax breadth:

- Ordered `BEFORE` and `AFTER` triggers run for `INSERT`, `UPDATE`, and
  `DELETE`, including every physical target of multi-table UPDATE/DELETE.
  `FOLLOWS` and `PRECEDES` determine order within a timing/event slot.
- Bodies accept one statement or a `BEGIN ... END` sequence of `INSERT`,
  `REPLACE`, `UPDATE`, `DELETE`, local `DECLARE`/`SET`, nested
  `IF`/`ELSEIF`/`ELSE`, `CALL`, and `SET NEW` statements. Local assignments
  may read a scalar subquery. Procedure calls support nested calls and typed
  local or user-variable `OUT`/`INOUT` targets.
- `OLD.column` and `NEW.column` bind the applicable row images. A `BEFORE`
  trigger may assign `NEW.column`; generated columns cannot be referenced.
- Multi-row statements fire once per affected row. Ignored candidates do not
  fire, and the update branch of `ON DUPLICATE KEY UPDATE` uses update
  triggers.
- The source write and every trigger effect are one atomic statement. A body
  error rolls all of them back, and effects participate normally in explicit
  transaction commit or rollback.
- Trigger and called-procedure writes may fire another table's trigger. Their
  dependencies enter the invoking statement's lock plan. Cycles and writes to
  any target or joined table of the invoking statement return error 1442;
  long acyclic chains continue normally.
- Procedures cannot return result sets from a trigger, and dynamic SQL in a
  trigger call chain is rejected with the corresponding MySQL errors. Either
  failure rolls back the source row and all preceding body effects.
- Bodies run after a definer-privilege check, reject DirectOnly extension
  functions, persist through the ordinary WAL/snapshot path, and appear in
  `SHOW TRIGGERS` and `information_schema.TRIGGERS`.
- A trigger follows its subject through `RENAME TABLE`; dropping the subject
  table or its database removes the stored trigger definition.

`REPLACE` fires BEFORE INSERT, each conflicting row's DELETE pair, and AFTER
INSERT in row order; every phase rolls back together on failure. Compound
bodies support CASE and labeled loops, scoped conditions, read-only cursors,
handlers, `SIGNAL`/`RESIGNAL`, and `GET CURRENT/STACKED DIAGNOSTICS`.

The full MySQL surface is documented under
[CREATE TRIGGER](https://dev.mysql.com/doc/refman/8.4/en/create-trigger.html).

## Stored routines and events

Stored procedures support typed `IN`, `OUT`, and `INOUT` parameters; local
variables; nested branches and loops; scoped condition declarations;
`CONTINUE` and `EXIT` handlers; `SIGNAL`, `RESIGNAL`, and diagnostics; cursors;
routine variables in expressions and `LIMIT`; and multiple result sets.

Procedure recursion follows the GLOBAL and SESSION
`max_sp_recursion_depth` setting, including MySQL's per-routine counting for
mutual recursion.

Stored functions support typed parameters and return coercion, compound
control flow, handlers, cursors, subqueries, typed local `SELECT ... INTO`,
nested routine calls, user-variable SET, prepared execution, and metadata.
Routine SET assignments execute individually: later expressions see earlier
assignments, and CONTINUE handlers resume at the next assignment. User-variable
changes remain visible after return or an error. MySQL's recursion refusal and
creation-time SQL mode, charset, and collation behavior are retained.

`ALTER PROCEDURE` and `ALTER FUNCTION` update comments, SQL SECURITY, and
SQL data-access characteristics while preserving routine bodies and creation
SQL mode. Changes appear in metadata and SHOW CREATE and survive WAL and
snapshot recovery. Routine diagnostics expose the current statement's warnings;
later statements clear them, while SHOW WARNINGS preserves them.

Data-changing routine bodies share the invoking statement's transaction.
Failed data-changing statements discard row changes, and error 1442 protects
tables read or written by the invoking statement. Metadata probes do not invoke function
bodies, while function writes during `CREATE TABLE ... AS SELECT` return 1746.

One-time and recurring events retain schedules, status, body, name, definer,
metadata, persistence, and definer-context execution. Routine, execute, and
event privileges guard the corresponding operations.

## ALTER execution options

`ALTER TABLE` retains repeated `ALGORITHM` and `LOCK` clauses with MySQL's
last-option-wins rule. Unsupported algorithms and incompatible lock requests
fail before any schema change. The compatibility matrix covers ordinary and
generated columns, indexes, checks, foreign keys, primary-key replacement,
table options, and character-set conversion. The selected algorithm also controls
affected-row counts: COPY reports live rows copied, while INPLACE and INSTANT
report zero. The count comes from the published candidate table, excluding
deleted rows. VARCHAR widening respects its charset-dependent one-/two-byte
length prefix, and same-charset conversion can remain INPLACE. See the
[native ALTER count evidence](../torture/findings/2026-10-08-alter-copy-counts.md)
for the audited coverage.

Adding an unsafe expression default such as RAND follows the session binlog
settings: ROW/MIXED rejects it with 1674, STATEMENT permits it with one warning,
and disabled session logging permits it without that warning. Invalid default
expressions take precedence. These settings model compatibility diagnostics;
fsdb does not produce a MySQL binary log. See the
[native default-expression evidence](../torture/findings/2026-10-08-alter-defaults.md).

The in-memory engine publishes every accepted schema change as one immutable
database-root replacement, so InnoDB's physical COPY/INPLACE/INSTANT lock
duration does not apply.

## HASH partitioning

`PARTITION BY HASH` and `PARTITION BY LINEAR HASH` retain their expression and
partition count and optional explicit names. Generated names use `p0`…`pN`;
explicit names retain their spelling in `information_schema.PARTITIONS` and
`SHOW CREATE TABLE`, with case-insensitive `PARTITION (...)` selection.
`ALTER TABLE ... ADD PARTITION PARTITIONS n`, explicit additions such as
`ADD PARTITION (PARTITION next_name)`, and `COALESCE PARTITION n` update the
logical map while preserving surviving names. Duplicate names, including
generated-name collisions, are rejected atomically.

`REORGANIZE PARTITION old_names INTO (PARTITION new_name, ...)` replaces the
names of a consecutive set without changing its size. The no-list form
collapses the logical map to one partition, retaining its first name and all
rows. Names survive WAL replay and snapshots; older count-only files retain
their generated names.

All rows still share one immutable row store. Partition selection evaluates
the hash expression while scanning; it does not provide MySQL's physical
partition pruning or separate storage. `ANALYZE`, `CHECK`, `OPTIMIZE`, and
`REPAIR PARTITION` validate partition names and report MySQL-compatible status
rows. `TRUNCATE PARTITION` removes rows from named partitions without firing
DELETE triggers and preserves the table's AUTO_INCREMENT counter.

`COMMENT` clauses on CREATE, ADD, and REORGANIZE definitions retain up to
1,024 characters, including multibyte text. Named reorganization replaces the
comment, clearing it when omitted; no-list reorganization keeps the first
partition's comment. Metadata, rendered definitions, and recovery preserve
these values. Older name-only files load with empty comments.

`ENGINE` clauses on CREATE, ADD, and REORGANIZE accept compatible InnoDB
requests and validate explicit versus inferred defaults. Mixed engines return
1497; nonpartitionable engines return 1178 or 1572 according to engine family.
HEAP/MEMORY and MERGE/MRG_MYISAM aliases share one identity. Unknown engines follow
`NO_ENGINE_SUBSTITUTION`, including substitution warnings. ALTER cannot change
a partitioned table to a nonpartitionable engine.

`MAX_ROWS`, `MIN_ROWS`, and `NODEGROUP` survive CREATE, ADD, rendering, and
recovery. Zero row hints are omitted from rendered definitions. Node groups
retain their low 16 bits; 65535 denotes the default, while zero is explicit.
Named reorganization clears omitted options, and no-list reorganization keeps
the first partition's options. These values do not change physical storage.

`TABLESPACE=innodb_file_per_table` retains the declaring partition. Rendering
shows it on every partition while any declaration survives; named
reorganization clears omitted declarations and no-list reorganization keeps
the first partition's declaration. Shared tablespaces return 1478, missing
names return 3510, and repeated clauses use the last name. Declarations survive
recovery but do not allocate separate files or change physical placement.

`DROP PARTITION` returns MySQL's HASH-specific 1512 refusal.

## Check constraints

`CHECK` constraints follow MySQL 8.4's row semantics: an expression that is
true or unknown passes, while false returns error 3819. They are evaluated
after generated columns and before a row becomes visible for `INSERT`,
`INSERT ... SELECT`, `UPDATE`, `REPLACE`, and both branches of
`INSERT ... ON DUPLICATE KEY UPDATE`. A failing multi-row statement is atomic;
`INSERT IGNORE` skips only the violating candidates, and `UPDATE IGNORE`
leaves candidates that would violate a check unchanged.

Both column and table forms support explicit names, generated
`table_chk_N` names, and `[NOT] ENFORCED`. `ALTER TABLE` supports `ADD CHECK`,
`DROP CHECK`, and `ALTER CHECK ... [NOT] ENFORCED`; enabling a constraint
validates existing rows before changing its state. Names are unique within a
schema.

Dropping a column removes its column-owned check, while a table check that
depends on the column blocks drop or rename with error 3959. The MySQL
restriction between checked columns and foreign-key `SET NULL`/`ON UPDATE`
referential actions is enforced at DDL time.

Definitions persist through the ordinary WAL and snapshot paths and appear in
`SHOW CREATE TABLE`, `information_schema.CHECK_CONSTRAINTS`, and
`information_schema.TABLE_CONSTRAINTS`, including enforcement state. The
expression validator rejects subqueries, aggregates, window functions,
nondeterministic functions, cross-table references, auto-increment references,
and DirectOnly or nondeterministic host extensions.

Audited missing-table errors retain normalized database/table names. DROP,
TRUNCATE, and ordinary references preserve their distinct error codes and
SQLSTATEs. PREPARE and CREATE VIEW reject missing sources; SQL CREATE TABLE
rejects an absent destination database. See the
[missing-object evidence](../torture/findings/2026-10-08-missing-table.md).

Duplicate-key errors and IGNORE warnings identify the base table and index,
including through aliases and views, after table renames, and during unique-index
creation. The [native diagnostic evidence](../torture/findings/2026-10-08-key-diagnostics.md)
records the remaining dotted-identifier gap. Single-column MODIFY/CHANGE
coercions report live row ordinals and stop emitting conditions at the first
unique-key collision. Strict BINARY truncation retains 1406 / 22001, while
VARCHAR/VARBINARY narrowing uses 1265 / 01000. Multi-column condition order remains incomplete; see the
[ALTER coercion evidence](../torture/findings/2026-10-08-alter-coercion.md).

Skipped `INSERT IGNORE` rows and ignored CHECK violations appear in the
session diagnostics area and through `SHOW WARNINGS`; the OK/EOF warning count
reports the same conditions.

Audited Boolean contexts report numeric-string conversion warnings. Constant
WHERE, HAVING, and JOIN ON predicates convert once; column predicates retain
per-evaluated-row warnings and short-circuit behavior. Strict UPDATE/DELETE
conversion errors preserve table rows. Audited non-strict mutations and
UPDATE/DELETE IGNORE retain one warning per constant predicate or evaluated
column value; metadata validation does not repeat the warnings. This establishes
conversion policy for DELETE IGNORE, not complete parity for every ignored error.
Prepared numeric parameters distinguish
valid numeric strings from malformed prefixes and retain INTEGER or DECIMAL
conversion diagnostics across repeated executions. Column assignments keep
their storage conversion rules. See the [native conversion evidence](../torture/findings/2026-10-08-predicate-conversion.md)
for the bounded coverage.

Audited SIGNED/UNSIGNED text casts share integer-prefix, truncation, overflow,
and signedness-warning handling. IF, IFNULL, and COALESCE skip unused arguments
while retaining column and nested-query validation. INSERT validates its VALUES
expressions before evaluation, preserving diagnostic order. See the
[integer-cast evidence](../torture/findings/2026-10-08-integer-casts.md).

`DELETE IGNORE` skips referenced parent rows with detailed warning 1451 and
continues deleting eligible rows. LIMIT counts attempted rows. BEFORE trigger
effects survive an ignored blocker; AFTER runs only for successful deletions.
Fatal trigger errors preserve their SQLSTATE and roll back earlier deletions and
trigger writes. These behaviors cover ordered single-table and single-target
joined forms; explicit rollback and ON DELETE CASCADE are also tested.
The [delete evidence](../torture/findings/2026-10-08-delete-ignore.md) bounds broader
ignored-error combinations.

Successful triggers keep their warnings local while preserving outer-statement
warnings. Local GET DIAGNOSTICS can inspect those conditions, including the zero
ROW_COUNT of a warning SIGNAL. Unhandled failures export conditions from the
failing statement. Explicit RESIGNAL SQLSTATE adds a condition and retains the
original message unless overridden; bare and SET-only RESIGNAL replace the
active condition. See the [native trigger diagnostics evidence](../torture/findings/2026-10-08-trigger-warnings.md)
for coverage and remaining conversion/error-text differences.

## Server settings

The process-wide numeric and boolean knobs live in `Fsdb.Limits`. Standard
server option files and an explicit `--defaults-file` share the same parser and
validation path:

- connection and protocol limits: `max_allowed_packet`, `max_connections`,
  `max_prepared_stmt_count`, `local_infile`, and `max_load_data_bytes`;
- server files: `secure_file_priv`, an immutable startup policy also exposed
  by `@@secure_file_priv`;
- timeouts: `connect_timeout`, `wait_timeout`, `interactive_timeout`,
  `net_read_timeout`, `net_write_timeout`, and
  `innodb_lock_wait_timeout`;
- execution and account defaults: `cte_max_recursion_depth`,
  `default_password_lifetime`, `password_history`,
  `password_reuse_interval`, `password_require_current`,
  `default_week_format`, and `max_points_in_geometry`;
- durability controls: `wal_rotate_bytes`, `wal_rotate_entries`, and
  `wal_group_commit_queue_capacity`.

`max_load_data_bytes` and the `wal_*` controls are fsdb-only configuration;
they do not appear as invented MySQL system variables.

Variables that only tune MySQL internals, such as `sort_buffer_size`, can be
read and set within their documented scope and range but have no effect.
Variables whose other values would change behavior fsdb does not implement,
such as `sql_require_primary_key`, refuse those values with 1235.

The option-file parser follows MySQL's format rather than a generic INI
dialect. It accepts:

- `[mysqld]`, `[mysqld-8.4]`, and `[server]` groups;
- `name = value` and bare-name booleans;
- mid-line `#` and `;` comments;
- single- or double-quoted values with `\n`, `\t`, `\r`, `\b`, `\s`, and `\\`
  escapes;
- interchangeable `-` and `_` in names, plus size suffixes such as `64M`;
- `loose-`, `!include`, and `!includedir`.

Reading the real format lets `skip-name-resolve` be reported as an option fsdb
lacks instead of as a syntax error.

Groups other than `[mysqld]`, `[mysqld-8.4]`, and `[server]` are skipped, so a
shared `my.cnf` is safe to use. Within those groups, an unrecognised option is a
startup error naming the file and line. `loose-` is the escape hatch for options
that fsdb does not implement. Every bad line is reported, not only the first.

`wait_timeout` and `interactive_timeout` default to MySQL's 28800 seconds and
remain independently configurable. A client that negotiates
`CLIENT_INTERACTIVE` inherits `interactive_timeout`; other clients inherit
`wait_timeout`.

`connect_timeout` bounds greeting, TLS, and authentication exchanges before an
account exists. `net_read_timeout` governs a stalled packet after its first
byte, while `net_write_timeout` bounds a client that stops reading server
output.

`SET GLOBAL` updates the live limits used by later accepts, packet reads,
transaction conflict waits, and recursive CTEs. Session-scoped
`wait_timeout`, `net_read_timeout`, `innodb_lock_wait_timeout`, and
`cte_max_recursion_depth` are honoured. Process-wide `max_connections` and
`max_allowed_packet` reject a session-scoped `SET`. Set
`net_write_timeout` globally or in the server option file.

`max_points_in_geometry` is GLOBAL and SESSION scoped. It bounds newly created
buffer strategies without invalidating values created under an earlier limit.
The `/*+ SET_VAR(max_points_in_geometry=...) */` hint applies the same bound to
one statement, including prepared execution, without changing the session
value. Nested SELECT assignments are considered before their parent; the first
recognized assignment wins even if its value is invalid. Preparation reports
duplicate and unknown-variable hints once, while execution repeats value
validation warnings when applicable.

Optimizer hints are parsed in order. A syntax error stops later hints in that
comment while retaining accepted earlier hints. SELECT and audited mutation
hint diagnostics cover
table aliases, named query blocks, index targets, and duplicate targets,
including nested queries, CTEs, and UNION branches in the audited cases.
Audited conflict rules distinguish table-wide and per-index hints, join-order
hints, and subquery strategies. Nested query blocks contextualize their hints
before their parent; unresolved-target diagnostics follow a separate order.
INSERT SELECT and REPLACE SELECT share the first SELECT block with the target
table, and SELECT hints are considered before statement hints. Unused or
shadowed CTEs do not apply setting overrides or semantic hint warnings in the
audited cases. Each referenced CTE instance has its own hint context, including
repeated warnings and conflicts where required. Audited CTE reparsing preserves
syntax warning text, line numbers, and context ordering. Hint identifier
diagnostics honor ANSI_QUOTES. Join-order target diagnostics appear on execution,
repeat for prepared statements, and are suppressed for source-free blocks and
audited false/NULL predicates, integer equality conflicts, and LIMIT 0. Bound
parameters determine these decisions on each execution. Audited merged derived
and CTE bodies suppress join-order target warnings; materialized bodies retain
them, with source warnings before their owner and scalar-subquery warnings after
it. Parameter-dependent false WHERE conditions skip materialized child planning;
static false predicates and bound HAVING/LIMIT retain the audited child warnings.
MERGE/NO_MERGE directive precedence participates in diagnostic ownership.
optimizer_switch configuration, broader materialization interactions, and more
general predicate propagation remain incomplete.
Audited table/index target-resolution warnings appear during SQL or binary
preparation and do not repeat on execution. Recognizing a hint and resolving its
targets does not imply that its physical optimizer strategy is implemented.

An idle connection uses `wait_timeout`. Once the first packet byte arrives,
every pause in ordinary, TLS, compressed, and LOCAL INFILE traffic uses
`net_read_timeout`.

`COMMIT` and `ROLLBACK` honor `AND [NO] CHAIN`, `[NO] RELEASE`, and the
session or global `completion_type` default. `RELEASE` sends the command reply
before closing the connection.

## Users, authentication, and privileges

### Catalogs and accounts

fsdb has a real account system backed by the native MySQL 8.4 catalog schemas
plus fsdb's stored-object catalogs. Native tables use their MySQL column order,
types, nullability, key membership, defaults, and generated columns.

The optimizer cost tables include MySQL's bootstrap rows and remain writable,
although fsdb's planner does not consume their overrides. Group-action
configuration rows are present without replication execution. Engine-maintained
help, log, statistics, GTID, NDB, and replication-channel data still differ or
remain empty.

`CREATE USER`, `DROP USER`, `ALTER USER`, `SET PASSWORD`, `GRANT`, and `REVOKE`
persist through the WAL and snapshot path. Account rows retain their plugin,
credential hash, policy, grants, roles, and transport requirements.

### Authentication

New accounts default to `caching_sha2_password`. Its fast-auth cache is scoped
to the server process; a cache miss uses the full TLS or RSA-protected password
exchange and repopulates the cache after successful verification.

`sha256_password` always uses the full exchange. On plaintext connections,
clients request the matching public key and send an RSA-OAEP-SHA1 encrypted
password. The server can load persistent PEM pairs for either SHA-2 plugin, or
derive a process-local public key from a generated private key. `SHOW STATUS`
reports the active public keys.

`mysql_native_password` remains available for older clients. It does not share
the SHA-2 full-auth or key configuration paths.

Account locks, TLS requirements, password lifetimes, JSON attributes and
comments, the expired-password reset sandbox, and resource limits are
enforced.

Password history, day-based reuse intervals, and current-password rules use
the native nullable `mysql.user` policy fields. `DEFAULT` values inherit the
live `password_history`, `password_reuse_interval`, and
`password_require_current` globals. Retained hashes live in
`mysql.password_history` and follow account rename, drop, WAL, and snapshot
lifecycle.

Self-service `ALTER USER` and `SET PASSWORD` accept MySQL's `REPLACE` clause.
Missing and incorrect current passwords report 3892 and 3891; administrators
changing another account are exempt and may not supply `REPLACE`.

Statements are checked at global, database, table, and column scope with
MySQL's 1045, 1142, 1044, and 1227 error shapes.

`SHOW GRANTS [FOR user]`, `SHOW PRIVILEGES`,
`information_schema.USER_PRIVILEGES`, and the no-op `FLUSH PRIVILEGES` are
served. `DROP DATABASE mysql` returns 3552.

### Grants, proxy grants, and roles

MySQL 8.4's registered dynamic global privileges are stored in
`mysql.global_grants`, retain their individual grant options, appear in both
metadata surfaces, and participate in authorization. Static `ALL PRIVILEGES`
does not imply them.

`GRANT/REVOKE PROXY` persist relationships in `mysql.proxies_priv`, enforce
target-specific delegation, follow grantee rename/drop lifecycle, and appear
in `SHOW GRANTS`. The built-in authentication plugins do not select an
alternate proxied identity.

`CREATE SERVER`, `ALTER SERVER`, and `DROP SERVER` persist foreign-server
definitions in `mysql.servers` and require `SUPER`, matching MySQL 8.4.

Roles use `mysql.role_edges` and `mysql.default_roles`; grants, admin option,
transitive inheritance, default activation during authentication, session
`SET ROLE`, global mandatory roles, `activate_all_roles_on_login`, role-aware
metadata visibility, and `SHOW GRANTS ... USING` are enforced through the same
authorization path as direct account privileges. Mandatory roles are applicable
to every account but, as in MySQL, remain inactive after `SET ROLE NONE`.

### Host matching

Accounts select an exact peer address before CIDR/netmask, `localhost`
loopback, and `%`/`_` patterns; `CURRENT_USER()` reports the selected
account while `USER()` reports the handshake name and peer host. Accounts
without a host still default to `'%'`. Surrounding whitespace in a quoted host
part is discarded before account matching, as it is by MySQL. Hostname
accounts are not resolved: the server accepts numeric peer addresses and the
loopback `localhost` alias, avoiding unauthenticated reverse-DNS identity
claims.

### Text-probed statements

Text-probed forms carry their own privilege checks because they do not pass
through the parsed-statement authorization gate. This includes global and
scoped SET, USE and protocol database selection, SHOW metadata and server
status, table maintenance, FLUSH, KILL, and explicit table locks.

### Deliberate limits

The complete ledger lives in [GAPS.md](../GAPS.md). Deliberate authentication
and catalog limits include:

- Pluggable authentication and proxy identity selection are absent.
- Every MySQL `mysql.*` table schema is exposed, but engine-owned help, log,
  GTID, statistics, NDB, and replication-channel rows remain empty unless
  ordinary fsdb DML populates them.
