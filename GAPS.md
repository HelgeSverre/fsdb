# MySQL 8.4 feature gaps

The open differences between fsdb and MySQL 8.4. Real MySQL 8.4 is the oracle
for every row.

This file lists only what still differs. Supported behavior is described in the
[compatibility guide](docs/compatibility.md) and [README](README.md). Evidence
for resolved work stays in `torture/findings/` and `benchmarks/results/`.

When a fix lands, remove or narrow its row in the same commit. Do not replace it
with a description of what now works.

## How to read this document

Impact measures disruption to the primary consumers: Laravel/PDO applications,
the `mysql` CLI, and `mysqldump` restore paths.

- **high**: breaks or silently corrupts common client workflows.
- **medium**: missing or divergent; a workaround usually exists.
- **low**: rarely exercised.

Class says how the gap shows itself:

- **refusal**: the statement fails with an error.
- **divergence**: it succeeds but behaves differently from MySQL.
- **partial**: some forms work and others do not.

"Audited" means compared with MySQL for specific cases. Forms outside those
cases are unverified and may or may not differ.

## Contents

- [Most important gaps](#most-important-gaps)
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
- [15. Performance](#15-performance)
- [16. Deliberate divergences](#16-deliberate-divergences-accepted-not-targeted-for-parity)

## Most important gaps

Ranked by expected disruption, not by effort:

1. Silent wrong results: mixed-type `GREATEST`, `LEAST` and `BETWEEN` ([#217](https://github.com/HelgeSverre/fsdb/issues/217)),
   and unnormalized JSON columns ([#218](https://github.com/HelgeSverre/fsdb/issues/218)).
2. Moving data in and out: `mysqldump` ([#219](https://github.com/HelgeSverre/fsdb/issues/219)) and trigger definers ([#220](https://github.com/HelgeSverre/fsdb/issues/220)).
3. Performance that degrades with table size: deletes ([#208](https://github.com/HelgeSverre/fsdb/issues/208)), outer-join
   filters ([#209](https://github.com/HelgeSverre/fsdb/issues/209)), WAL rotation ([#210](https://github.com/HelgeSverre/fsdb/issues/210)) and recovery ([#211](https://github.com/HelgeSverre/fsdb/issues/211)).
4. Client compatibility: upsert row aliases ([#221](https://github.com/HelgeSverre/fsdb/issues/221)), `KILL QUERY` ([#222](https://github.com/HelgeSverre/fsdb/issues/222)) and
   system variables ([#226](https://github.com/HelgeSverre/fsdb/issues/226)).
5. Durable write throughput with concurrent writers.
6. Memory-bound datasets ([#216](https://github.com/HelgeSverre/fsdb/issues/216)).
7. Replication ([#227](https://github.com/HelgeSverre/fsdb/issues/227)).

## 1. SQL statements and parser

| Gap | Difference from MySQL 8.4 | Impact | Class |
|---|---|---|---|
| Upsert row alias | `INSERT ... AS new ON DUPLICATE KEY UPDATE` returns 1064 ([#221](https://github.com/HelgeSverre/fsdb/issues/221)) | high | refusal |
| Partitioning | `RANGE`, `LIST` and `KEY` partitions return 1064 ([#223](https://github.com/HelgeSverre/fsdb/issues/223)). `HASH` and `LINEAR HASH` definitions work, without physical placement or pruning ([oracle](torture/findings/2026-10-07-hash-partition-reorganization.md)) | medium | refusal |
| `FLUSH` | `FLUSH` forms act on fsdb state, not InnoDB internals | low | divergence |
| `CHECKSUM TABLE` | Returns fsdb's own row checksum, so values differ from MySQL's | low | divergence |
| `ALTER TABLE` execution | Changes publish one new table root. InnoDB's physical algorithms and lock durations do not exist | low | divergence |
| Storage engines | Known engine names are accepted, but every table uses the InnoDB-shaped row store and reports `InnoDB`. `DATA DIRECTORY` and `INDEX DIRECTORY` are rejected unless `NO_DIR_IN_CREATE` discards them | low | divergence |
| Identifier case | Fixed at `lower_case_table_names=2` behavior. Modes 0 and 1 cannot be selected, and Linux MySQL defaults to 0 ([mode-matched full wire run](torture/findings/2026-10-09-identifier-case-policy.md)) | low | partial |
| Administrative statements | `IMPORT TABLE`, `INSTALL PLUGIN`, `INSTALL COMPONENT`, `ALTER INSTANCE`, `CACHE INDEX`, `LOAD INDEX INTO CACHE`, resource groups and tablespace statements return 1064 | low | refusal |
| Grouped join operands | Some correlated-source and metadata combinations inside nested join groups remain unverified ([oracle](torture/findings/2026-10-07-grouped-joins.md)) | medium | partial |
| `DELETE IGNORE` | Ignored error classes beyond [audited delete cases](torture/findings/2026-10-08-delete-ignore.md) are unverified | low | partial |

## 2. Query execution

| Gap | Difference from MySQL 8.4 | Impact | Class |
|---|---|---|---|
| Outer-join filters | A `WHERE` filter is applied after a `LEFT` or `RIGHT JOIN` is built, except for some null-rejecting two-table forms ([#209](https://github.com/HelgeSverre/fsdb/issues/209)) | high (scale) | divergence |
| Cost-based planning | No general cost model. Access paths come from query shape and observed candidate counts. Outer and lateral join reordering, ambiguous bare references and plans that need persisted statistics stay conservative | medium | divergence |
| Ordering and grouping by index | Arbitrary expression ordering and many grouping shapes scan or sort | high (scale) | divergence |
| Correlated subqueries | Forms containing variables, nondeterministic calls, `LATERAL`, `JSON_TABLE` or unsupported expressions run again for every outer row. Malformed string bounds and non-finite floating-point lookups also scan | medium (scale) | divergence |
| `EXISTS` shapes | Nonzero or expression offsets, expression limits, unfixed grouping keys, several nullable counts and other `HAVING` predicates use ordinary per-row evaluation | medium (scale) | divergence |
| Optimizer hints | Incomplete for `USE INDEX` range costs, multi-source `ORDER BY`/`GROUP BY`, broader joins, some mutation forms, stored programs and hint combinations. `optimizer_switch` is absent ([SELECT cases](torture/findings/2026-10-08-hint-families.md), [mutation cases](torture/findings/2026-10-08-mutation-hints.md)) | medium | divergence |
| Mixed-type join filters | Numeric `IN` conditions on text keys can match different rows depending on join order. [Two-source text equalities](torture/findings/2026-12-15-numeric-join-order.md) are handled; wider join graphs, other predicate shapes and load-dependent InnoDB estimates are not | medium (result membership) | divergence |
| `DECIMAL`/`DOUBLE` comparisons | MySQL's result near `2^53` depends on its plan. The [DECIMAL/DOUBLE bounds](torture/findings/2026-10-15-correlated-decimal-inequality.md#double-bounds-against-decimal-keys) and [Scientific-notation filters on DECIMAL keys](torture/findings/2026-12-15-decimal-key-comparisons.md) findings cover audited forms; other plans can differ | low | divergence |
| Conversion-warning counts | Counts can differ for `BETWEEN`, mixed `IN` lists, join filter order, unindexed casts and `EXPLAIN` ([correlated range boundary audit](torture/findings/2026-11-17-correlated-range-boundaries.md)) | low | divergence |
| `EXPLAIN` | No MySQL costs, per-iterator timings or optimizer trace. Estimates, filters and some access types differ, for example with [a leading wildcard with a prefix index](torture/findings/2026-12-17-having-and-filtered-scans.md#a-covering-key-can-scan-every-entry) | low | divergence |
| Reopened temporary tables | A query that uses one temporary table twice succeeds instead of returning 1137 | low | divergence |

## 3. Built-in functions

| Gap | Difference from MySQL 8.4 | Impact | Class |
|---|---|---|---|
| Mixed-type comparison | `GREATEST`, `LEAST` and `BETWEEN` return wrong values or rows when strings and numbers are mixed ([#217](https://github.com/HelgeSverre/fsdb/issues/217)) | high | divergence |
| `DECIMAL` scale | Aggregates over some mixed expressions lose scale: `SUM(COALESCE(CAST(NULL AS DECIMAL(8,2)),0))` prints `0` instead of `0.00` | low | divergence |
| `WEIGHT_STRING()` | Returns host ICU sort keys for most collations, not MySQL's weights | low | divergence |
| `CHAR()` diagnostics | JSON values from broader view shapes and user-defined functions, and some expression overflows, are unverified. Warnings from joins count output rows, while MySQL's row counter can restart per probe ([`CHAR()`](torture/findings/2026-10-12-char-byte-assembly.md)) | low | divergence |
| Integer conversion contexts | `HEX` over conditional, set-operation and scalar-subquery shapes outside the audited set is unverified | low | partial |
| Leap-second time zones | Named zones with `Use_leap_seconds = Y` are unsupported | low | refusal |

### Spatial

| Gap | Difference from MySQL 8.4 | Impact | Class |
|---|---|---|---|
| Reference systems | Only the audited EPSG subset exists: 4326, 4030, 4258, 4267, 4269, 3857, 3395 and the WGS 84, ETRS89, NAD83 and NAD27 UTM zones. Others return 3548. SRID 4030 cannot be transformed | low | refusal |
| Geographic relations | Near-tangent crossings, near-coincident multipart paths and other non-point topology are only partly covered | low | partial |
| Geographic validity | Very thin rings, rounded contacts and some three-component results can differ | low | divergence |
| Geographic overlays | Near contacts away from the equator and meridians, polar and half-turn segments, multipart results and some mixed-latitude cases differ. Member order can too ([Linux crossing and coverage audit](torture/findings/2026-11-06-geographic-residual-vertex-audit.md#clipped-segment-coverage-and-crossing-arithmetic-on-linux), [symmetric difference lobes](torture/findings/2026-11-28-spatial-area.md#where-symmetric-difference-diverges)) | low | divergence |
| Cartesian overlays | WKT member order, ring starts and segmentation can differ for mixed collections | low | divergence |
| Rounding | Small geographic differences remain in `ST_Area`, `ST_FrechetDistance` and `ST_HausdorffDistance` | low | divergence |
| Type inference | `CREATE TABLE ... AS SELECT POINT(1,2)` creates a `geometry` column instead of `point` | low | divergence |
| `ST_MakeEnvelope` | Predicate pushdown and shared or delayed materialization are incomplete for CTEs ([`ST_MakeEnvelope`](torture/findings/2026-11-27-spatial-make-envelope.md)) | low | divergence |
| Diagnostics | Numeric coercion warnings and empty-pattern `REGEXP` errors on geometry operands differ | low | divergence |
| Planning | No spatial cost estimates | low | divergence |

## 4. Data types and values

| Gap | Difference from MySQL 8.4 | Impact | Class |
|---|---|---|---|
| JSON storage | Columns keep the input text. Duplicate keys then make functions fail with 1105, and key order, spacing and number format differ ([#218](https://github.com/HelgeSverre/fsdb/issues/218)) | high | divergence |
| Wide `DECIMAL` | Values beyond .NET `decimal` precision (about 28 digits) are rejected with 1264, although `DECIMAL(65)` can be declared | medium | refusal |
| Constant negation | Some constant functions do not promote integers to `DECIMAL` as MySQL does ([oracle](torture/findings/2026-10-06-prepared-parameter-repreparation.md#constant-negation-and-mixed-integer-results)) | low | divergence |
| Bit and hex literals | Numeric interpretation is incomplete for broader constant functions | low | divergence |
| Result descriptors | Declared width and scale can differ for less common scalar functions | low | divergence |

## 5. Constraints and indexes

| Gap | Difference from MySQL 8.4 | Impact | Class |
|---|---|---|---|
| Multi-valued indexes | `CAST(... AS type ARRAY)` index parts return 1064 ([#224](https://github.com/HelgeSverre/fsdb/issues/224)) | medium | refusal |
| Unique expression indexes | Expressions outside the [supported functional keys](README.md#indexes-and-joins) return 1235. Examples are arithmetic, multi-column expressions and `IF` over `BIGINT UNSIGNED` | medium | refusal |
| Other expression indexes | Non-unique unsupported expressions keep their metadata but are not used for lookups | medium (scale) | divergence |
| `TIMESTAMP` calendar keys | `YEAR(ts)` and similar key parts return 3757 | low | refusal |
| Mixed-charset fallback keys | Text `NULLIF`, `COALESCE`, `IFNULL` and `IF` keys cover only audited charset pairs | low | partial |
| Foreign-key column changes | Some temporal key types and rare `ALTER` combinations are unverified. Invalid packed `DECIMAL` cascade values lose their raw bytes ([DECIMAL FK probes](torture/findings/2026-10-09-foreign-key-column-changes.md)) | low | partial |
| Temporary table sharing a parent's name | `DROP TEMPORARY TABLE` returns 3730 when a permanent foreign key references a table with the same name | low | refusal |

## 6. Charsets and collations

| Gap | Difference from MySQL 8.4 | Impact | Class |
|---|---|---|---|
| Collation weights | Most collations use ICU's CLDR ordering. Chinese and Japanese UCA 9.0 use MySQL's weights. Elsewhere tie-breaks and some substring expansions can differ | low | divergence |
| Missing collations | Many language collations are absent, for example `latin1_german2_ci`. The `eucjpms` charset is refused | low | refusal |
| Regular expressions | Runs on .NET regex, not ICU. Other scripts and properties, for example `\p{Script=Hebrew}`, return 3685. Word boundaries, supplementary characters in brackets and some error codes can differ | low | partial |
| `REGEXP` on binary columns | A text pattern against a `BLOB` column returns 3995 where MySQL matches. MySQL returns 3995 for `'abc' REGEXP BINARY 'ab'`, which fsdb accepts ([evidence](torture/findings/2026-11-26-tableplus-compatibility.md#filtering-binary-log-text)) | low | divergence |

## 7. Transactions and concurrency

| Gap | Difference from MySQL 8.4 | Impact | Class |
|---|---|---|---|
| Locking reads | Exact row and next-key locks cover audited primary-key and numeric secondary-index reads. Joins and scan-shaped reads lock every row in each named table. Competing access paths, other key types and covering `FOR SHARE` reads are unverified | medium | divergence |
| `SERIALIZABLE` | Filtered and limited secondary scans are unverified. Grouped reads without lock coverage can move error 1205 from the competing statement to the first writer's commit | low | divergence |
| Overlapping writes | CTE writes without a clear physical target and some multi-table writes rely on optimistic merge, and can fail with 1205 where MySQL waits | medium | divergence |
| Limited, joined and view writes | Wait and rebase behavior outside the audited shapes is unverified. This covers composite keys with an earlier text part, competing secondary indexes, small-table plans and wider join trees | low | partial |
| Metadata locks | Some rejected writes keep extra claims through a savepoint rollback, and wider lock ordering is unverified ([Audited table DDL waits and queue order](torture/findings/2026-11-26-joined-view-primary-key-gaps.md#table-metadata-locks)) | medium | partial |
| Reads after concurrent DDL | Broader access plans, joined writes, prepared statements and `EXPLAIN` can differ when a table changes after the read view opens | low | divergence |

## 8. Persistence and durability

| Gap | Difference from MySQL 8.4 | Impact | Class |
|---|---|---|---|
| Durability default | Data is in memory unless `--data-dir` is set | medium (deployment) | divergence |
| Dataset size | All rows and indexes must fit in memory ([#216](https://github.com/HelgeSverre/fsdb/issues/216)) | high (scale) | divergence |
| Online backup | None. The server must be stopped to copy the data directory, and `mysqldump` does not work ([#219](https://github.com/HelgeSverre/fsdb/issues/219)) | high | refusal |
| Space reclamation | Deleted rows are compacted in the foreground and can scan one table root. MySQL purges in the background | low | divergence |
| Old WAL files | Records written before `ALLOW_INVALID_DATES` was stored can replay invalid-date DDL differently. Take a snapshot before upgrading | low | divergence |

## 9. Views and triggers

| Gap | Difference from MySQL 8.4 | Impact | Class |
|---|---|---|---|
| Trigger definer | `CREATE DEFINER=... TRIGGER` returns 1064, which stops MySQL dumps from restoring ([#220](https://github.com/HelgeSverre/fsdb/issues/220)) | high | refusal |
| Updatable views | Direct, nested and many joined views are writable. Other source orders, CTE and set-operation compositions, expression shapes and layered security contexts are unverified ([checked layers](torture/findings/2026-10-17-checked-layered-join-view.md), [joined sources](torture/findings/2026-10-17-nested-joined-view-source.md), [outer joins](torture/findings/2026-12-15-joined-outer-view-keys.md)) | medium | partial |
| Joined updates through views | Wider outer-join trees, nested groups and multi-target shapes are unverified | low | partial |
| View algorithms | General read-time `MERGE` or `TEMPTABLE` choice, and hints on repeated view references, can differ | low | divergence |
| `EXPLAIN DELETE` through views | Some JSON fields, subquery plans and binding messages differ ([EXPLAIN DELETE](torture/findings/2026-11-27-saved-view-self-reads.md#explain-delete-through-merged-views)) | low | divergence |

## 10. Stored routines, events, schedulers

No confirmed gap is recorded. See the
[compatibility guide](docs/compatibility.md) for the supported boundary.

## 11. Full-text search

| Gap | Difference from MySQL 8.4 | Impact | Class |
|---|---|---|---|
| `MATCH` planning | Mixed comparison domains, unbounded alternatives, more than 64 combined key alternatives and complex view plans can score the full index | medium (scale) | divergence |
| Dependent searches | MySQL can skip hits on repeated outer keys with a one-row limit. fsdb evaluates each key, so `EXISTS` and unordered `LIMIT 1` can differ ([Repeated probes](torture/findings/2026-12-16-fulltext-correlated-keys.md#remaining-difference-with-dependent-searches)) | medium | divergence |
| MeCab parser | Unavailable. The pinned MySQL 8.4.11 build also lacks it and returns the same error, 1128 | medium (CJK) | refusal |
| CJK and Unicode coverage | Ngram searches match MySQL for the audited blocks, collations and token sizes. Unaudited blocks, cross-form equivalences, mixed-script text and exact legacy weight bytes can differ | low | partial |
| `utf8mb3_unicode_ci` width | Ordinary equality between fullwidth and halfwidth forms differs | low | divergence |
| Cached index history | Ranks can differ when deletions remove segment boundaries from older checkpoints | low | divergence |

Ranking also differs from MySQL's stale row estimates by design. See
[section 16](#16-deliberate-divergences-accepted-not-targeted-for-parity).

## 12. Wire protocol and prepared statements

| Gap | Difference from MySQL 8.4 | Impact | Class |
|---|---|---|---|
| `KILL QUERY` | Closes the connection and rolls back its transaction. MySQL interrupts only the statement ([#222](https://github.com/HelgeSverre/fsdb/issues/222)) | high | divergence |
| System variables | Many documented variables return 1193, including `hostname`, `server_id`, `sort_buffer_size` and `optimizer_switch`. `SET PERSIST` returns 1064 ([#226](https://github.com/HelgeSverre/fsdb/issues/226)) | high | refusal |
| `sql_safe_updates` | Optimizer-dependent join forms are unverified | low | partial |
| `max_execution_time` | Broader hint contexts and very long durations are unverified ([native timeout contract](torture/findings/2026-10-08-select-timeout.md)) | low | partial |
| Prepared variable types | Some mutation shapes and expression families do not keep the user-variable type from preparation ([evidence](torture/findings/2026-10-06-prepared-parameter-repreparation.md#direct-user-variable-references)) | medium | divergence |
| Literal and expression charsets | Stored-program binding, other conversion contexts, non-Unicode byte handling and inferred charsets are incomplete ([native contracts and boundaries](torture/findings/2026-10-08-text-literal-charsets.md)) | low | divergence |
| `CAST` and `CONVERT` | Broader source expressions, time delimiter grammar and binary-derived warnings are unverified | low | partial |
| Warnings | Broader conversion contexts, `ALTER` on temporary tables, and nested conditional division by zero can report different warnings | low | divergence |
| Large cursors | Cursor rows stay in session memory. MySQL spills to disk | low | divergence |
| TLS certificates | Loaded once at startup. No live reload or revocation checks | low | partial |
| Session tracking | No GTID tracker | low | partial |

## 13. Authentication and privileges

| Gap | Difference from MySQL 8.4 | Impact | Class |
|---|---|---|---|
| External authentication | No LDAP, Kerberos, WebAuthn, socket or other external plugins | low | refusal |
| Proxy users | Proxy grants are stored, but no login can map to a proxied account | low | refusal |
| Hostname accounts | Accounts match numeric addresses and `localhost`, not DNS names | low | divergence |
| System tables | `mysql.*` schemas exist, but help, log, GTID, InnoDB statistics, procedure-grant, NDB and replication rows are empty or differ | low | divergence |

## 14. Metadata, server administration, logging, replication

| Gap | Difference from MySQL 8.4 | Impact | Class |
|---|---|---|---|
| `mysqldump` | Stops before writing any table ([#219](https://github.com/HelgeSverre/fsdb/issues/219)) | high | refusal |
| Routine status filters | `SHOW FUNCTION STATUS` and `SHOW PROCEDURE STATUS` ignore `LIKE` and `WHERE` ([#219](https://github.com/HelgeSverre/fsdb/issues/219)) | medium | divergence |
| `performance_schema` and `sys` | Neither schema exists ([#225](https://github.com/HelgeSverre/fsdb/issues/225)) | medium | refusal |
| Replication | No binlog, GTID, or source and replica channels. The WAL is not a binlog ([#227](https://github.com/HelgeSverre/fsdb/issues/227)) | architectural | refusal |
| `INFORMATION_SCHEMA` | InnoDB memory, tablespace, compression and metrics fields are zero, NULL or empty. Spatial systems list only the supported subset | low | divergence |
| Table statistics | Sizes and row counts are estimates that do not model InnoDB pages or sampling ([Table-size metadata](torture/findings/2026-10-11-table-size-metadata.md)) | low | divergence |
| Optimizer costs | `mysql.server_cost` and `mysql.engine_cost` can be edited but do not affect plans | low | divergence |
| Status counters | Most engine, handler and latency counters are absent | low | divergence |
| Log files | `log_output=FILE` cannot be used for the general or slow log, and there is no error-log file | low | refusal |
| Log contents | Some wire commands are missing from the general log. The slow log reports zero lock time, and its examined-row counts are incomplete for broader joins, full-text aggregates and mutations ([general-log oracle](torture/findings/2026-10-11-general-log-baseline.md), [slow-log oracle](torture/findings/2026-10-11-slow-log-baseline.md)) | low | partial |

## 15. Performance

Benchmark results are kept in `benchmarks/results/`. Link the current artifact
here instead of copying a history of runs.

| Area | Current state |
|---|---|
| Deletes | Cost grows with table size, even by primary key ([#208](https://github.com/HelgeSverre/fsdb/issues/208)) |
| Outer joins | Filters on the preserved table do not narrow the join ([#209](https://github.com/HelgeSverre/fsdb/issues/209)) |
| WAL rotation | Blocks all writes while indexes are rebuilt ([#210](https://github.com/HelgeSverre/fsdb/issues/210)) |
| Recovery | Builds secondary indexes three times ([#211](https://github.com/HelgeSverre/fsdb/issues/211)) |
| Bulk `INSERT` and `UPDATE` | Per-row index and expression work dominates ([#212](https://github.com/HelgeSverre/fsdb/issues/212), [#213](https://github.com/HelgeSverre/fsdb/issues/213)) |
| Non-binary `LIKE` | Compares every character through ICU ([#214](https://github.com/HelgeSverre/fsdb/issues/214)) |
| Grouping | Rewrites expressions for every group ([#215](https://github.com/HelgeSverre/fsdb/issues/215)) |
| Durable concurrent writes | About 0.50× MySQL's throughput with one writer and 0.28× with eight ([November 4 durability-matched checkpoint](benchmarks/results/2026-11-04-durable-keyless-current.md)). The cause has not been isolated |
| Many databases with many writers | Throughput falls below the serial projection at 8 databases × 16 writers. The shared statement-access monitor and live WAL mirror are the leading suspects ([Direct statement-access counters](benchmarks/results/2026-11-06-statement-access-monitor-trial.md), [replay sub-stage control](benchmarks/results/2026-11-06-external-multidb-write-profile.md#replay-sub-stage-and-unchanged-key-control)) |
| Point queries | Fixed statement setup costs several times MySQL's whole lookup |
| Correlated subqueries | General multi-scope correlation, computed projections and filtered scalar subqueries still do per-row work |
| Windows and numeric aggregates | Text-to-number conversion, `DISTINCT` input and stored-function arguments remain expensive |

## 16. Deliberate divergences (accepted, not targeted for parity)

- The `VECTOR` type and functions, ported from MySQL 9.
- Live statistics instead of `ANALYZE`-dependent estimates. Full-text ranking
  uses the committed row count, not InnoDB's estimate
  ([evidence](torture/findings/2026-10-07-fulltext-transaction-visibility.md#relevance-and-implementation-boundary)).
- ICU CLDR collation tailoring.
- `CHECK OPTION` validates every join partner in a
  [joined-view INSERT with an order-dependent MySQL result and no source handler reads](torture/findings/2026-11-04-joined-view-insert-check-order.md#source-buffer-follow-up).
- An out-of-domain `ENUM` cascade keeps fsdb's index consistent where MySQL's
  index misses the row.
- A recovered prepared XA branch keeps its pending ngram postings, which MySQL
  8.4.11 can lose
  ([oracle and regression](torture/findings/2026-10-07-ngram-xa-recovery.md)).
- `KILL` on another user's connection requires `SUPER`.
- A session can lower `cte_max_recursion_depth` below the global value but not
  raise it above it.
- WAL rotation settings are not reported as MySQL variables.
- The data directory is trusted. CRCs detect corruption, not tampering.
