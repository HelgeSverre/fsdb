# Correlated planner cleanup

This sweep covers the correlated `COUNT` and `EXISTS` planner after the
nullable `HAVING` changes. The later geographic cleanup is recorded below.

## Scope and baseline

- Repository: `fsdb`; target: the .NET 10 `Fsdb` library and its SQL executor.
- Baseline: `ec42b62756dc5c5b10429d8b416ce3148213ee4e`, clean worktree before
  this document was added. The release-only commit `eef1ef37` changed versions
  and documentation; the diagnostics tests and this file are task-owned edits.
- Included: `src/Fsdb/Engine/Executor.fs` statement memo, correlated membership,
  grouped key count planning, `src/Fsdb/Foundation/Diagnostics.fs` suppression,
  and first-party tests in `tests/Fsdb.Tests/QueryHandlerDiagnosticsTests.fs`.
- Excluded: wire authentication and transaction scheduling, spatial and
  full-text algorithms, storage internals except interfaces called by this
  planner, and public library API compatibility. The touched planner helpers
  are private and existed before this cleanup.

## Validation matrix

| Gate | Source | Snapshot and artifact | Platform/mode | Command | Current outcome |
| --- | --- | --- | --- | --- | --- |
| Local build and regression | `justfile` | baseline `ec42b627`, Debug `Fsdb.Tests.dll` SHA-256 `6df64458bb6cce9a93d9f930850f4b51ef35dda4d525370c0bb9e9075095106b` | macOS, .NET SDK 10.0.401, Debug | `just check` | passed: 3,932 tests, zero warnings/errors |
| Package consumer | `justfile`, CI | baseline `ec42b627`, Release `Fsdb.dll` SHA-256 `bfbfa7172e830f4b1c12d9e03d5df73001a31281391abad17abbea0202c4d830` | macOS, Release | `just package-check` | passed: `Fsdb.0.1.2` package and symbols; consumer returned 42 |
| CI package build and consumer | `.github/workflows/ci.yml` | baseline `ec42b627` | Ubuntu, .NET 10, Release | `dotnet build Fsdb.slnx -c Release`; `scripts/verify-package.sh` | passed; [run 42497999050](https://github.com/HelgeSverre/fsdb/actions/runs/42497999050) |
| CI regression and branch coverage | `.github/workflows/ci.yml` | release-only `eef1ef37` (same production source) | Ubuntu, .NET 10, Release regression and Debug coverage | workflow jobs | all jobs passed; [run 42499510017](https://github.com/HelgeSverre/fsdb/actions/runs/42499510017) |
| Changed-head local regression | `justfile` | uncommitted source on `eef1ef37`; Debug `Fsdb.Tests.dll` SHA-256 `a8080d35576c5c3d1d948848b3465d0ac06ddd5e6a5efe0cec1c01d8d8dd26db` | macOS, .NET SDK 10.0.401, Debug | `just check` | passed: 3,946 tests, zero warnings/errors |
| Changed-head package consumer | `justfile` | changed source on `eef1ef37`; Release `Fsdb.dll` SHA-256 `9c6574f09dff52170b8887929085c24dc07965df4ddf77265a9059a62044e9b7` | macOS, .NET SDK 10.0.401, Release | `just package-check` | passed: `Fsdb.0.1.3` package and symbols; consumer returned 42 |

The shipped package is the `Fsdb` library; no CLI executable behavior changes
are in scope. A green baseline gate does not validate later source edits.

## Sweep A: state-machine correctness

| Machine | Owner and representation | Entry points and linked machines | Current disposition |
| --- | --- | --- | --- |
| A1 statement memo and warning ledger | `Executor.StatementMemo` in `AsyncLocal`; reference-keyed dictionaries, including count shapes and grouped results, plus one `Pending`/`Reported` warning state | statement reset/current memo; correlated evaluation; A2 and A3 | changed and locally verified |
| A2 count shape | `tryCorrelatedExists` classifies nullable/always-present counts, grouped safety, and literal projection binding | `evalExpr Exists`; A1, A3 | inspected in discovery |
| A3 grouped key result | `tryDecorrelatedKeyShape`, `decorrelatedKeyCounts`, and `tryDecorrelatedMatchCount` cache exact numeric key counts or no plan | scalar subquery and `EXISTS`; A1, A2 | changed and locally verified |

Invariant A1: a cached plan or count belongs to the current statement's store,
catalog, scope and SQL expression. Invariant A2: a shortcut preserves binding
errors, NULL counting, empty aggregate groups and all grouped `HAVING` results.
Invariant A3: only exact compatible correlation keys may use the precomputed
dictionary; other values follow ordinary evaluation.

| From | Event and guard | Owner/effect | To | Failure or fallback | Evidence |
| --- | --- | --- | --- | --- | --- |
| no statement memo | statement starts | install fresh `StatementMemo` | empty caches | no reuse across statements | `resetStatementMemo`, `currentStatementMemo` |
| count shapes absent | eligible nullable `HAVING` seen | derive nullable and matched `SELECT`s and fixed-group proof | shapes cached by select identity | ineligible shape follows ordinary executor | `tryCorrelatedExists` |
| grouped result absent | stable shape and actual exact numeric outer key, outside metadata/suppression | execute grouped inner query once, collect counts | `Some` dictionary cached | non-exact/NULL key or probe defers without caching; grouped failure caches `None` and falls back | `tryDecorrelatedMatchCount`, `decorrelatedKeyCounts` |
| grouped result cached | outer row arrives | evaluate outer key and look up count | result for that row | coercive key or evaluation error follows fallback/error path | `tryDecorrelatedMatchCount` |
| numeric conversion absent | malformed finite DOUBLE string bound reached in correlated execution | normalize bound; defer during metadata/suppression or emit once in runtime | `Pending(text)` or `Reported` | source-free/inner `LIMIT 0` discard scope; nested derived child can report before outer limit | `recordCorrelatedNumericWarning`, `runSelectStmt` |
| numeric conversion pending | SELECT completes outside metadata/suppression | emit once and retain text | `Reported` | zero-limit rolls back only new pending entries | `flushCorrelatedNumericWarnings`, `rollbackCorrelatedNumericWarnings` |

### Discovery findings

| ID | Priority / impact | Trace and invariant | Current status / next check |
| --- | --- | --- | --- |
| A-01 | confirmed, warning count | With numeric outer keys `(1),(1),(2)` and two inner rows, correlated `COUNT(i.payload)` with residual `i.k='12.5x'` returns three correct counts. MySQL 8.4.11 emits one 1292 warning; baseline fsdb's grouped path emits zero. A trial that skips decorrelation during metadata probing emitted two, so probe caching explains loss but is not a complete fix. | Fixed and locally verified in changed batch: usable outer keys precede materialization; metadata/suppression cannot populate grouped counts; the correlated constant conversion reports once. Exact `=`, `IN`, nullable `HAVING`, NULL-safe, grouped, empty-outer, nested-derived, NULL-then-numeric and zero-limit controls passed in the 3,946-test suite. CI pending. |
| A-03 | confirmed, warning count | The same query with scalar subquery `LIMIT 1` follows ordinary correlated evaluation: MySQL 8.4.11 emits one 1292 warning, baseline fsdb three. | Fixed in same batch by the statement-local conversion owner; focused and full-suite tests passed. CI pending. |
| A-04 | confirmed, warning count | For indexed `i.k BETWEEN '12.5x' AND '13x'` with the same repeated outer rows and two inner rows, pinned MySQL emits 14 warnings for both ordinary `LIMIT 1` and decorrelated query; fsdb emits 6 and 4 respectively. Without the index, MySQL emits 6 in both correlated forms and fsdb emits 6 ordinary / 4 grouped. See the linked GAPS finding. | Unresolved: `BETWEEN` has access-path-sensitive warning cardinality beyond the constant-bound rule. Investigate predicate order and candidate scans before adding a committed exact regression. |
| A-02 | confirmed and fixed | Unknown qualified aggregate arguments emitted conversion warning 1292 before binding error 1054; `COUNT(DISTINCT ...)` with a valid argument and two nullable counts already matched MySQL. | Missing physical arguments and derived-source aggregate arguments bind before correlated predicate evaluation; focused oracle controls cover direct `COUNT`, `COUNT(DISTINCT ...)`, `SUM`, derived `COUNT`, and valid fallbacks. |

The first candidate for A-01 predicted duplicate warnings when an outer key was
textual and rejected by the planner. A pinned MySQL 8.4.11 check and the new
focused test both return one warning, so that prediction was falsified. The
numeric-key and ordinary-path cases above are separate confirmed findings.
Further oracle probes show that a direct unhinted `DOUBLE = '12.5x'` query
warns once with or without a matching row, whereas a direct `IGNORE INDEX`
scan warns once per evaluated row. The correlated `IGNORE INDEX` query still
warns once. Warning cardinality is access-path sensitive, so a global
deduplication rule is not justified by these observations.
The new scoped conversion owner also matches MySQL for `IN('12.5x')`: one
warning for the repeated-key fixture. A correlated inner `LIMIT 0` reports
none; a nonzero correlated query whose outer filter returns no rows reports
one. These controls are in `QueryHandlerDiagnosticsTests.fs`.

The lifecycle and SQL-consumer discovery lenses found no confirmed stale memo
or binding bug at the baseline. Nested trigger DML can reset the async-local
memo, but no semantic failure was established; it remains a performance
hypothesis outside this planner cluster.

## Sweep B: module depth

| Cluster and callers | Current caller knowledge | Deletion test and owner decision | Disposition |
| --- | --- | --- | --- |
| `tryCorrelatedExists` and `evalExpr Exists` | dispatch order, count classification, grouped safety and projection binding | retain membership owner and existing nullable-HAVING fixed-group proof; sharing a cross-call plan requires CTE-scope identity | retained with reason |
| `tryDecorrelatedKeyShape` / `decorrelatedKeyCounts` / `tryDecorrelatedMatchCount` | first actual key previously triggered shape derivation twice | pass the checked shape directly to materialization; retain cache recheck for reentrancy | changed and verified; no cross-call plan cache added because CTE bindings can change |
| `StatementMemo` count and warning caches | SELECT wrapper previously coordinated two warning collections | one private `Pending`/`Reported` ledger owns warning transitions; SELECT takes a checkpoint only when a LIMIT exists | changed and verified; `Diagnostics.isSuppressed` is internal |

## Round log

- Sweep A Discover: three read-only reviewers assigned lifecycle, concurrency,
  and SQL consumer/coverage lenses at baseline `ec42b627`. Pinned MySQL and
  focused fsdb tests confirmed A-01 and A-03, and falsified the initial
  duplicate-warning prediction. A-02 was closed by a later focused oracle
  control and binding-order fix.
- Sweep A Challenge: three reviewers independently traced suppressed metadata
  cache contamination and the separate ordinary-path conversion count. They
  rejected a global warning deduplication rule.
- Sweep A Verify on an intermediate patch found a grouped SELECT finalization
  hole and prompted finalization at the shared `runSelectStmt` boundary. A
  later full suite passed 3,944 tests.
- Sweep B Discover: three reviewers inventoried the warning state, SELECT
  finalization, and grouped count plan. They proposed one warning state owner,
  a lazy zero-limit checkpoint, and an explicit fallback/planned/materialized
  decorrelation plan.
- Sweep B Challenge rejected a cross-call plan cache without CTE-scope identity
  and an early `rowCount` check that could change error order. The coordinator
  combined warning states and passed the same shape through one actual call.
- Sweep B Verify was repeated on the later source snapshots. Three reviewers
  found no concrete regression in the warning ledger, SELECT finalization, or
  shape carry-through. Their mixed NULL-then-numeric control and nested derived
  `LIMIT 0` control passed against pinned MySQL and in the final 3,946-test
  local suite. The Release package consumer also passed.

## Residual work

CI on `4d6b49d2` passed all three jobs. The focused [performance
comparison](../benchmarks/results/4d6b49d2-correlated-warning-comparison.md)
found no material regression in the repeat run, although machine drift in the
first run limits the claim. A-04 is an open compatibility gap. No broad concurrency safety claim is inferred from the
bounded suite.

## Geographic validity cleanup

This pass starts at `9f4a2a0b` (`v0.1.9`), with a clean worktree. It reviews the
geographic polygon and intersection changes and indexed key comparison since
`v0.1.8`. The source changes are confined to geographic validation in
`GeometryOperations.fs`. Planar validity, public API, persistence, and wire
handling are outside this pass.

| Path | Invariant and transitions | Disposition |
| --- | --- | --- |
| Ring and polygon validity | A ring with equal neighbors drops the zero-length edges before adjacency checks. A malformed or self-intersecting ring rejects the polygon. A valid ring is oriented counterclockwise before contact and containment checks. A crossing, shared boundary interval, misplaced hole, or ring/contact cycle rejects the polygon. Union-find state belongs to one polygon check. | Preparation now returns accepted rings and stops preparing parts on the first failure. |
| Multipolygon validity | Every component must be valid before comparing boundaries and filled interiors. Polar holes keep their hole winding role when checking fill. | Reuse `ValidGeographicPolygon` from `tryValidateGeographicPolygon`. The shell is required by the type, so component checks no longer retrieve it with a partial list operation or repeat normalization. |
| Boundary contacts | Both segment directions and pair order feed the existing crossing and shared-interval tests. Only accepted vertex contacts enter the contact graph. | Stream segment and ring pairs. Rejected pairs stop further geometric checks at that level. |
| Intersection convergence | The numerical solver tries Newton, then its bounded fallback when required. The topology caller checks that the resulting point is strictly inside both segments. | Retained. The solver and its SQL topology caller have distinct responsibilities. |
| Indexed key comparison | The first unequal value decides ordering, while the full traversal still checks component widths. | Retained. The existing private walk owns both rules and avoids temporary lists. |

Three reviewers inspected the baseline, challenged the patch, and reviewed its
final form. The challenge found that an intermediate draft normalized all rings
before rejecting an invalid early ring. The final preparation loop stops on the
first failure and is shared by ring and component validation. Winding runs only
after every ring in the polygon passes its simple-ring check.

The release baseline passed its [GitHub checks](https://github.com/HelgeSverre/fsdb/actions/runs/44183256721).
A local baseline run used the Debug CLI with SDK 10.0.401 on macOS and matched
pinned MySQL 8.4.11 on all 1,169 seed 9176 polygon cases for SRID 4326.

The final source patch (`a47c8ede8365` SHA-256 prefix) passed these checks on
macOS with .NET SDK 10.0.401:

| Gate | Tested artifact | Result |
| --- | --- | --- |
| `just check` | Debug `Fsdb.Tests.dll` (`9f2b3ab0a87b`) | 3,957 tests passed, zero build warnings or errors. |
| [Geographic oracle](../torture/probes/geographic-endpoints/README.md) | Debug CLI and `Fsdb.dll` (`4fc2666b9d06`) | Zero differences against pinned MySQL 8.4.11 for 3,507 polygon checks across SRIDs 4326, 4258, and 4267, plus 4,000 endpoint and ring controls and all eight long-edge crossing orderings. The SRID 4326 report is identical to the baseline. |
| `just package-check` | Release library (`b9f5a2df6f517`) | Package and symbols verified, and the isolated consumer returned 42. |

## Transaction control cleanup

The baseline is `1b4c1bb6`. The working changes add explicit consistent
snapshots and correct chained transaction isolation. This pass covers
transaction starts and completions, read-view ownership, XA resolution, and
SQL and wire preparation.

| Owner | Event | Transition and invariant | Evidence |
| --- | --- | --- | --- |
| Query handler | `START TRANSACTION` | The old transaction ends before the new owner is installed. The new owner consumes the pending isolation and access settings. | Snapshot command matrix |
| Query handler and storage | `WITH CONSISTENT SNAPSHOT` | At REPEATABLE READ, the new owner pins its seeded catalog before the command returns. Other levels report warning 138 and use their regular visibility rules. | Visibility schedules and embedded regression |
| Storage | Commit, rollback, disconnect | Ending the owning transaction releases its read view with its locks. | Lifecycle and concurrency review |
| Query handler | `COMMIT` or `ROLLBACK` with chaining | End the old transaction first. The successor keeps isolation and access mode and opens its own read view. | Isolation and wire-tracking matrices |
| Query handler | Prepare a start command | SQL and binary prepare reject transaction starts with 1295. Text execution continues to support them. | Pinned MySQL commands and `PreparedStatementTests.fs` |
| Query handler | Local XA terminal command | Successful prepare, one-phase commit, and rollback clear the owning session's transaction state in the same response. XA END and failed completions retain it. | XA wire controls and `QueryHandlerTests.fs` |
| Query handler | Resolve detached XA | A resolver with an active local transaction receives 1399. Its own transaction and the detached branch survive. | Two-session MySQL control and detach regression |
| Query handler | Fatal execution error | Discard temporary and permanent transaction writes, clear cursors, and release locks and tracking. Explicit rollback follows the same cleanup path and preserves its existing allocation publication. | Temporary-row rollback regression and source review |

The previous server-focused test expected prepared `START TRANSACTION` to
succeed. The exact SQL and binary MySQL 8.4.11 probes both reject it. The
regression now checks that error and retains the acceptance checks for
supported text-probed commands.

Ordinary commit and rollback now share one handler for XA rejection, state
capture, and chain or release directives. XA operations keep their own
ownership rules. `endLocalTransaction` owns cursor and tracker teardown,
and `discardTransaction` owns the cleanup shared by rollback and fatal
execution errors. The explicit rollback path still publishes allocation
advances through its own callback.

One-shot embedded `Connection.Execute` retains direct transaction starts.
Reusable preparation shares the MySQL restriction across the wire, SQL,
and embedding. The preparation owner selects the rule while keeping
parameter binding and diagnostics shared.

The three independent reviewers used lifecycle, concurrency, and consumer
lenses. The correctness pass traced XA termination and detached resolution
and reproduced temporary writes surviving a fatal abort. The module pass
checked the shared completion and discard paths and verified the only
immediate-preparation caller.

The final macOS run used .NET SDK 10.0.401. `just check` passed all 4,294
tests (Debug test assembly `a492b0541372`). The 151 MySQL 8.4.11 contract
cases reproduced the same ten normalized differences. The additional
wire controls matched for ordinary completion, snapshot replay, XA
terminal state, and detached resolution. `just package-check` passed
with the Release library `fd0b5b69cacd`.

Embedded cancellation now updates the host connection's session when it
discards a transaction. A barrier-controlled regression covers text, one-shot
bound, and reusable prepared commands, including temporary-row rollback and
release of a conflicting key. Cancellation before dispatch keeps the open
transaction intact.

## Secondary keys in joined view updates

This review starts at clean commit `fbca7c53` in the .NET 10 Fsdb library.
It follows a joined UPDATE through a view with a single outer join, from
`Executor.transactionWriteReadClaims` to `QueryHandler.prepareTransactionWrite`
and the ordered secondary cursor in `Storage`. The new index descriptions
and prefix cases are internal. No public API or on-disk format changes.
The scope excludes general optimizer costs, standalone updates, unrelated
isolation policies, and XA recovery.

| Transition | Owner and invariant | Evidence |
| --- | --- | --- |
| Bind the driver | The executor uses a required equality to bind the preserved side. An optional ON condition alone cannot eliminate a driver. Unusable plans fall back to the general claims. | A2 |
| Enumerate a prefix | Storage returns the declared key and clustered primary key of the same record. The first binds the join. The second identifies the row to change. Duplicate secondary values can name different rows. | A1, A2, A4 |
| Wait and reopen | The ordered cursor waits for a conflicting row or pending key. On release it refreshes the snapshot. The wire handler replans the partner lookups from the surviving drivers before applying the update. | A1–A3 |
| Retain or release | The written table needs update locks and the other tables need shared locks. A missing key protects its gap at REPEATABLE READ. READ COMMITTED allows a concurrent insert after the statement. Transaction completion releases retained locks. | A4 |
| Publish | A SERIALIZABLE writer can merge disjoint changes if locks cover its entire read history. Other writers validate the snapshot. A rejected commit leaves the writer's changes unpublished. | A5 |

| ID | Reproduction and impact | Disposition |
| --- | --- | --- |
| A1 | An insert at the optional secondary key commits while the update starts. The old statement used the default and stored 65 instead of 132. | Fixed in `0313ec71`. |
| A2 | A pending insert on the preserved side supplies a new join key. The old update changed zero rows. | Fixed in `2a1af375`. The partner ends at 694. |
| A3 | A second joined table supplies a delta by secondary key. The old update skipped an insert or used a row that moved out. | Fixed in `1ac59b05`. Commit and rollback have distinct assertions. |
| A4 | A shorter competing index blocked unrelated rows. Missing keys failed to protect the insertion gap. | Covered in `7f5ae776`, including three matching primary keys in one secondary lookup. |
| A5 | A disjoint commit invalidated the first SERIALIZABLE writer's snapshot even when all reads held locks. | Fixed for [the audited joined-view schedules](../torture/findings/2026-12-16-serializable-commits.md) in `4257d7e5`. [Shared input locks](../torture/findings/2026-12-16-serializable-reads.md) now cover the COUNT and SET cases. Grouped reads still test the fallback. |

The three discovery reviews at `2a1af375` followed key identity, lock
reopening and test coverage. They prompted explicit checks for nonunique
keys, moves and competing indexes. The focused Debug run at `7f5ae776`
passed all 23 tests in `outer view waits`. Each of A1–A3 failed first in
its own focused run.

The challenge at `7f5ae776` compared the SQL records, the third-table
reopen path and the claims to that model. Verification at `5d044aa2`
added the single-index control to A4. A first-query delay initially looked
like a wait. The waiter completed while the owner stayed open in the
one-second timeout check. The wait graph regression and the 220-schedule
repeat with a longer first-query window confirm that result.

### Module boundaries

| Component and callers | Decision in `a75c9f36` |
| --- | --- |
| Storage and its executor callers | Keep declared secondary terms separate from the cursor's implicit primary suffix. Hide column positions in `SecondaryLockIndex`. `JoinedKeyRow` names the two sets of values that the initial implementation returned as an anonymous pair. |
| Executor and its read and write planners | Keep physical bound resolution separate from view alias mapping. Both use `viewAccessOrder` to rank exact unique lookups before longer prefixes. The private probe names its primary points explicitly. |
| Wire handler and storage | The handler owns snapshot refresh and the order of driver and partner scans. `lockJoinedSecondaryPrefix` owns the ordered cursor's range, wait and offset arguments. The general SELECT cursor still needs its other modes. |
| Transaction tests | Keep the shared schema and wait graph fixture. Test the same query with one composite index and with an additional shorter index. |

The module review started at `5d044aa2`. Three reviews of `a75c9f36`
checked the ranking rule, cursor arguments and remaining callers. The
verification at `bbb5e1a3` also checked the table above. The SELECT path
and its direct storage test still use the general ordered cursor. No
joined-view caller reads raw index positions or unpacks a pair of key
lists.

### Local verification

The original secondary lookup sweep ended at `a75c9f36`. The
[commit validation follow-up](../torture/findings/2026-12-16-serializable-commits.md)
covers A5 separately.
These results use .NET SDK 10.0.401 on macOS 15.6 arm64. Artifact IDs are
SHA-256 prefixes.

| Check | Artifact | Result |
| --- | --- | --- |
| `just test --filter-test-list 'outer view waits' --sequenced --no-spinner` and `just check` | Debug Fsdb.Tests.dll `510f2c86f40a` | 23 focused tests and 4,444 total passed. No build warnings or errors. |
| `just package-check` | Release Fsdb.dll `15a83e1e2cf4` at `bbb5e1a3` | Package and symbols built. The package consumer returned 42. |
| [Joined updates](../torture/findings/2026-12-16-outer-view-secondary.md) against MySQL 8.4.11 | Release CLI with Fsdb.dll `591e86edb9a1` before and `8a5cf3dff575` after | In memory and with WAL, 452 differences fell to 29 in 1,130 schedules. All remaining differences are A5. A separate timeout run confirmed the same 29 rejected commits. |
| Earlier primary-key fixtures | Final in-memory CLI | All 969 point and 1,430 prefix schedules matched their archived MySQL results. |
| Torture `suite` and `contracts` | Release Fsdb.Torture with the same library hashes as the CLI comparison | The suite passed. Contracts exited 2 on both revisions with the same nine normalized identifier-case differences across 153 cases and 19,207 steps. Both servers restored state for every case. |

## Covering reads and replacement writes

The review starts at clean `504f5440` and covers the change through
`ed030fcd` in the Fsdb engine, wire handler and first-party tests. The
[reproduction and comparison](../torture/findings/2026-12-17-covering-scans.md)
give the SQL and measured differences. Spatial and full-text execution,
authentication, general join costing, public client APIs and the on-disk
format are outside this review. The runs use local disposable data.

### State and ownership

| State | Event and guard | Owner, transition and recovery |
| --- | --- | --- |
| M1. Candidate prepared | A unique key matches a live row | Storage checks all conflicting identities. A single last-key conflict can retain the row when foreign keys and delete triggers allow it. A matching value reports one affected row. A changed retained row reports two and emits a row update. Displaced rows follow the delete and insert path. |
| M1. Private changes staged | Commit, error, rollback or restart | The prepared executor checks view visibility and runs triggers. Storage changes row and index entries together. Commit publishes the batch. A failed or rolled-back statement leaves no published replacement. Replay uses the existing row update and insertion events. |
| M2. Covering read planned | An earlier writer owns an insertion or move on the selected key | Storage inspects pending destinations and admits a protected scan under the key-cache monitor. It drops the monitor before waiting. The reader retries admission after the writer commits or rolls back. |
| M2. Admitted | A row changes while the reader waits | The cursor refreshes its snapshot, claims entries by index and stable row ID, and refreshes again. A repeated scan reuses its interval. An exclusive read also requests primary records. A timeout can leave already acquired records locked until the transaction ends. |
| M2. Entries held | A concurrent write seeks, moves or removes an entry | The write must claim the same record. A primary lookup changing only a different column can proceed. Transaction completion releases retained locks. At READ COMMITTED a shared read leaves the insertion interval open. |
| M3. Statement bound | A visible, permitted index covers the required columns | Executor compares declared widths and includes outer scalar references. A read view that predates the selected key routes to the existing definition check and can return 1412. `LIMIT 0` without an offset or a request for found rows can bypass it. A retry in a new transaction binds again. |
| M4. Plan requested | Prepare or execute `EXPLAIN` | Preparation has no result columns. Execution describes the chosen key separately from possible search keys. The wire handler applies the connection character width to text fields only. An error bypasses result-set metadata. |

### Issues and regressions

| ID | Observable failure and repair | Evidence |
| --- | --- | --- |
| C1 | A pending insertion let a sum return stale data. A shared scan could also block an unrelated update. Secondary record and insertion claims in `293dac4c` cover both writer orders. | R1 |
| C2 | An autocommit update could bypass a secondary seek. An explicit replacement could unnecessarily remove an unchanged entry. `293dac4c` shares the lookup claims and candidate publication algorithm. | R1, R2 |
| C3 | A new cursor could silently open an index created after the snapshot. `eb75632d` validates the same index the planner selects. | R3 |
| C4 | Plans described a table scan and numeric fields arrived as strings. `c17e3ce6` shares the access choice and descriptor definitions. `7fbf81e3` checks the composite lookup and folded range against MySQL. | R4 |
| C5 | During review, `HAVING` with an outer reference to an unindexed payload incorrectly returned 1412. `364f273a` includes columns from the entire block when choosing or rejecting the index. | R7 |

### Module decisions

| Owner | Before and after | Decision and checks |
| --- | --- | --- |
| Storage lock manager | The primary and secondary cursors repeated weak-key lookup and cleanup. Both now share `keyLockStripes` and the gap ownership check. Inserts claim ordered destinations. Updates and deletes use stable record identities for existing entries. | Keep ordered destinations separate from stable records. A key move needs both. `lockCoveringRead` owns admission and claims so callers cannot refresh between checking for a writer and registering a gap. R1, R3. |
| Storage and Executor replacement paths | Direct and prepared replacements had different ways to handle an existing row. Both use `replacementPlan` and `writeInsertCandidate`. | Replace the unchanged-row special case with retain or displace. Storage owns index changes and the event type. The prepared executor still coordinates triggers, views and statement failure. R2, R5. |
| Executor scan planning | Selection, read-view checks and plan reporting used different lists of expressions and indexes. `scanExpressions` expands outer references, `indexCoversExpressions` checks availability of column values, and `fullScanAccess` ranks permitted keys. | Share the rules. Keep join conditions separate from clauses local to one block. Keep the snapshot check so callers cannot omit the subquery dependencies. R3, R4, R7. |
| QueryHandler | Transactional and scalar reads assumed a primary cursor. `tryLockingRead` and `openLockingRead` handle each plan. `singleWriteAccess` distinguishes a secondary lookup from an unindexed scan before autocommit chooses a path. | Keep session timeout, refresh and strength as inputs. Storage cannot infer them from a key. Retire the primary-only dispatch and the old unindexed write probe. R1, R2. |
| ExplainRendering and Value | One list of names represented both chosen and possible keys. The renderer now owns both lists and the schema shared by the executor and wire handler. | Keep `ExplainInput` to identify the statement, and keep typed fields together. Only the handler knows the connection settings. The shared `TypeMediumBlob` protocol constant is additive. R4. |
| First-party tests and consumers | Transaction and query-handler tests use the SQL entry points. Executor tests check selected and possible keys independently. | Keep the wait graph, row results, plan and packet assertions separate. Each catches a distinct failure. The package consumer needs no migration. R1–R7. |

The renamed and removed helpers were internal or private at the baseline.
The new plan and lock types are internal implementation details. The public
library entry points, CLI options and WAL formats remain available. The
locking change spans the reader and its competing writes in one commit
because the two sides must name the same record. The key-cache extraction
and subsequent expression and key-encoding cleanup are separate commits.

### Evidence

Release and Debug checks ran on macOS 15.6 arm64 with .NET SDK 10.0.401.
The baseline Release DLL was built at `ae91c95f` with SHA-256 prefix
`fe845a5b7844`. Only documentation changed through `504f5440`.
The first Release comparison used `eb75632d` (`68fb60f73ab4`). The
second Release CLI and torture runner both used the engine changes from
`364f273a` (`6f2705b0384d`). Only a timeout test changed in `ed030fcd`.
The Release package check ran at `ed030fcd` (`845915b1a294`). The full
Debug run and the four focused reruns used `652ab4c6`, with Fsdb.dll
`0e518769afe4` and Fsdb.Tests.dll `06e1b01ce9d6`.

| ID | Checks | Result |
| --- | --- | --- |
| R1 | `just test --filter-test-list 'shared read waits' --sequenced --no-spinner` and wire comparisons with MySQL 8.4.11 | Three failing tests before the scan change. The expanded group passed 15 tests, including the timeout and rollback control in `ed030fcd`. All 1,280 schedules matched in memory and with a WAL. |
| R2 | Explicit and autocommit replacement controls, rollback, WAL replay and shutdown | The explicit replacement initially failed after direct replacements were fixed. Both paths passed. Five layouts retained the expected rows and index lookups across both restart paths. |
| R3 | `just test --filter-test-case 'read view' --sequenced --no-spinner` | Two failures before the visibility fix, then six passes. R7 extends this group. All 160 DDL probes matched in both modes. |
| R4 | `just test --filter-test-case EXPLAIN --sequenced --no-spinner` and the `Equality-index lookup paths` list | Both new tests failed initially. All 44 plan tests and 168 index tests passed after checking the changed expectations against MySQL. Plan metadata matched on 127 inputs. The 39 remaining plan-row differences are listed by category in the linked comparison. |
| R5 | `just package-check` and Release torture `suite` and `contracts` | Consumer returned 42. Four workloads passed. Both contract runs exited 2 with the same nine case differences after normalizing temporary database names. |
| R6 | `just check` with the final source and assertions | 4,467 passed, none ignored or failed. The build reported no warnings or errors. |
| R7 | Read-view group and 30 additional MySQL probes across projection, filter, lookup, HAVING and ordering | The new test failed with 1412 on `e5c535df`. All seven tests passed on the fix. SQL reply differences fell from 13 at baseline to nine in the first build and zero in both final modes. Sixteen diagnostic plans still differed. |

### Review coverage

Three reviewers rotated assignments on each round. They traced source,
tests and callers. The execution results above come from separate runs.

| Round | Snapshot | Areas reviewed in rotation | Outcome |
| --- | --- | --- | --- |
| State discovery | `d97e723f` | Replacement, scan admission, read views and plans | The C1–C4 review raised the question of scalar dependencies outside projections. |
| State challenge | `e5c535df` | Lock failures, plan consumers, replacement rollback | The MySQL probe confirmed C5. It also confirmed that an earlier lock can survive a later timeout. The zero-limit description needed an offset qualification. |
| State verification | `652ab4c6` | Planner, replacement, timeout and rollback | Traced C5 through the locking and ordinary read paths and checked C1–C4 against the updated tests. |
| Module discovery | `652ab4c6` | Planner, protocol and tests, storage | The module decisions above retain the separate trigger, session and storage responsibilities. |
| Module challenge | `0172fc28` | Storage behavior, planner callers, wire boundaries | Clarified that new insertions claim destinations before an entry exists. |
| Module verification | `c5b7706c` | Protocol and tests, storage, planner | Verified the revised boundaries and the migration of first-party callers. |

C1–C5 passed their local regression checks. The source and tests stayed
unchanged after `652ab4c6`. A repository search checked the retired cursor,
expression, index-coverage and write helpers against the baseline and
found no remaining uses. The [main workflow](../.github/workflows/ci.yml)
checks Linux Release tests, package consumption and Debug branch coverage
for each pushed revision. R5 and the [remaining plan differences](../torture/findings/2026-12-17-covering-scans.md#remaining-differences)
limit the scope of this result. The concurrency tests exercise selected
interleavings.

## Dependent index selection

This review starts at `cdb9038e` with a clean tree. It covers direct
single-table equality subqueries in [Executor](../src/Fsdb/Engine/Executor.fs)
plus prepared binding in [QueryHandler](../src/Fsdb/Wire/QueryHandler.fs)
and the SQL and plan tests in [QueryHandlerTests](../tests/Fsdb.Tests/QueryHandlerTests.fs).
The SQL, public facade, key catalog, statement memo and wire formats already
existed. The new private planning helpers belong to this change. Storage
publication, write scheduling, joined and ordered lookups, spatial and
full-text algorithms, public package APIs and release configuration stay
outside this review.

### Transitions and ownership

| State and entry point | Guard and effect | Outcome and recovery | Checks |
| --- | --- | --- | --- |
| D1. An indexed subquery binds a predicate | Resolve the inner table first. Match supported equalities against visible, permitted keys by uniqueness, matched width and full-key coverage and bind values in key order. | A full unique match may accept multiple NULLs under `<=>`. A missing leading part can leave only a covering scan. A literal-only key keeps the ordinary access path. | P1, P2 |
| D2. A reader pins a consistent snapshot, then a writer adds a key | The table identity and column names own the statement's cached key candidates. Each probe supplies its own outer values. | An unavailable selected key raises 1412. The reader can retry with another permitted key or roll back. Metadata probes and zero limits without offsets skip the check. | P1, P3 |
| D3. A unique parent lookup supplies constants | Resolve the output and apply WHERE, check HAVING subqueries, then apply HAVING before checking projection and sort subqueries. A unique inner key can open even in a skipped branch. | A missing parent or failed filter opens no inner key. A binding error retains priority. An ordinary variable parent leaves the branch lazy. | P1, P3 |
| D7. A single-table query binds ungrouped HAVING | Resolve its column references and aliases against the expanded projection. Leave nested SELECT scopes to their own binder. | A missing reference returns 1054 before D3, including on empty input. | P1, P3 |
| D4. EXPLAIN consumes a dependent access | Render ordered references, key width, residual filters and coverage independently of the outer access. | Producing a plan reads no outer values. The statement discards the memo on completion. | P2, P3 |
| D5. A prepared statement binds its dependencies | PREPARE resolves current definitions under the temporary catalog. It does not pin a new snapshot. EXECUTE binds parameters and checks the selected key against any existing snapshot. | Rebinding after a column or key change refreshes dependencies. Retrying on the same snapshot repeats the check. | P1, P3 |
| D6. A small table offers a point lookup | A complete unique equality retains its key. A forced NULL probe can still require a secondary key. | A partial or nonunique lookup can fall back to a scan. Ignored indexes remain ineligible. | P1, P3 |

There is no new background work, persistent state, lock acquisition or
retry loop. The executor uses the existing statement boundary. Read errors
leave the transaction open.

### Findings

| ID | Reachable behavior | Owner and treatment | Evidence |
| --- | --- | --- | --- |
| D1–D2 | A writer added an index after a snapshot. The reader returned stale rows through a dependent probe where MySQL returned 1412. Competing primary keys and excluded indexes must remain usable. | Match keys before evaluating the first outer value. Separate a genuine constant lookup from a row that happens to contain NULL. | P1, P3 |
| D3 | The first constant-parent implementation could check the inner key before rejecting the parent or reporting an unknown field. | Check the actual qualifying row at projection time. | P1, P3 |
| D7 | An ungrouped HAVING could read an unprojected column or open a unique key before reporting an unknown name. | Bind direct output columns and aliases in the metadata pass, including when no parent rows qualify. The previous per-row test used an invalid MySQL query. It now tests row filtering and the 1054 error separately. | P1, P3 |
| D4 | A scalar predicate, sort or HAVING could hide a covering scan. The inner lookup appeared as a table scan. | Share the selected key with EXPLAIN and preserve the existing behavior for unrelated secondary lookups. | P2, P3 |
| D5 | PREPARE rejected a known late index with 1176. | Bind preparation and dependency capture to the same current catalog as consistent reads, without recording a first read. | P1, P3 |
| D6 | The small-table fallback dropped unique equalities and missed forced NULL probes. | Check the selected point key independently of the table size. | P1, P3 |

### Checks and review snapshots

| Evidence | Scope | Baseline | Candidate |
| --- | --- | --- | --- |
| P1 | Native Release CLI, MySQL 8.4.11, two independent connections and an in-place index build | Engine through `364f273a`, unchanged through the baseline, DLL SHA-256 prefix `6f2705b0384d` | Rows and error replies for direct lookups, NULL bounds, competing keys, expression order and skipped branches |
| P2 | Same CLI, ordinary queries and EXPLAIN | Compare rows and warnings separately from estimates and access details | Correlated equality, partial and composite keys, hints, direct and aliased columns |
| P3 | Expecto Debug and CI | The three new SQL regressions failed against baseline source. Additional failing assertions reproduced early rejection in the first draft. | `just test` with the `read view`, `EXPLAIN` and `correlated` filters, then `just check` |

| Round | Snapshot | Three review areas | Outcome |
| --- | --- | --- | --- |
| State discovery | `74724faf` plus patch SHA-256 prefix `639c7ccd` | Snapshot lifecycle, memo and transaction scope, plan consumers | The review suggested duplicate bindings and constant parents in additional clauses. New probes exposed D3. An existing secondary lookup test caught an overly broad D4 change. |
| State challenge | `cf10da12` plus patch `be773524`, code committed in `70451751` | Clause timing, prepared dependencies and retries, consumer coverage | Confirmed D3 on a rejected projected HAVING condition. Clarified key preference in D1. The two outstanding prepared controls matched after D6. |
| State verification | `70451751` plus patch `abfe593a`, code committed in `c6546d63` | D3 execution, retry and failure ordering, coverage | The projected HAVING controls matched. A challenge to invalid-column precedence reproduced D7 and triggered another review. |
| State verification after D7 | `089ed921` | Single-table visibility, metadata effects, caller coverage | Reviewed the D7 delta against D3. The 13 HAVING and 10 read-view tests passed. Projection, invalid-column and clause controls all matched the oracle. |
| Module discovery | `854e05fb` | Equality and key order, prepared stores, HAVING and snapshot consumers | The shared key-ordering map runs once per outer row. Measure it before adding another branch. Retain separate binding and evaluation steps. |
| Module challenge | `854e05fb` plus patch `5d24c79d`, code committed in `a34f3605` | Equality semantics, dependency callers and tests, module boundaries | Preserved operand order and name normalization. Verified separate cardinality and declared uniqueness, the shared test setup and the removal of the session-only prepared store call. |
| Module verification | `33a6a011` (code `a34f3605`) | Behavior and allocations, callers and retired paths, module boundaries | All three reviews found no outstanding changes. The allocation check passed with its existing threshold. The planner and read view share the key choice and keep row values out of the memo. |

### Module decisions

All changed implementation surfaces are private to the library. SQL, the
public F# API and serialized storage retain their existing formats.

| Cluster | Before | Decision and callers | Evidence |
| --- | --- | --- | --- |
| Equality and key order | Probes and counts classified both operand orders separately. Each scope built a list and an immutable tree of normalized names. | `tryEqualityBinding` matches both directions once. The probe scope constructs a read-only name set and owns normalization. Keep the statement memo for key candidates and keep row values outside it. `orderedValuesForColumns` also serves write targets. A single-column special case saved no allocations in the measured workload and was discarded. | P1–P3, P4 |
| Plan and read view | Ordinary probes, snapshot checks and EXPLAIN each had only part of the key-selection rule. | Keep `tryDependentAccess` as the common key and coverage decision. `AtMostOneRow` distinguishes a nullable null-safe lookup from a declared unique key. Direct NULL probes and the small-table filter handle separate decisions. | P1, P2 |
| Parent and clause lifetime | Binding, row eligibility and projection were separate phases without constant-source information. | Keep one per-context marker for the resolved parent. `validateUngroupedHaving` owns output visibility and `resolveHavingRef` still expands expressions. The projected-column check cannot wait for row evaluation. | P1, P3 |
| Prepared statements | The old session-only store and independent dependency lookup could use stale definitions. | `preparedStore` needs the statement for access discovery. Validation, initial types, parameter binding and metadata all use it. Creation and execution give that same store to `preparedDependencies`. Keep the helper for already computed accesses so execution does not walk the statement twice. | P1, P3 |
| SQL fixtures | Each late-index test opened the same snapshot and changed an owner row. | `readerBeforeOwnerIndex` owns setup. Key-specific checks and rollback stay in each test. The direct point assertions specify the expected automatic lookup for each predicate. | P3 |

### Verification of D1–D7

The [MySQL comparison](../torture/findings/2026-12-17-dependent-indexes.md)
includes reproducible SQL and the limits of each check. The implementation
and tests were unchanged after `a34f3605`. The Release CLI used the engine
with SHA-256 prefix `57507685ac72`. The local Debug suite used
`828ec702c498` on macOS arm64 with .NET SDK 10.0.401.

| Check | Result |
| --- | --- |
| P1. Results and failures | Differences from MySQL fell from 1,114 to zero across 3,786 scenarios in both memory and WAL runs. These include repeated controls. The client recorded error numbers and messages. |
| P2. Plans | All 1,806 ordinary result and warning comparisons still matched. Differences in access fields fell from 1,517 to 96. Full plan differences fell from 1,788 to 518, including 405 confined to `filtered`. |
| P3. Regression tests | The independent filters passed for read views (10), EXPLAIN (46), correlated queries (153), prepared statements (113) and HAVING (13). These sets overlap. `just check` passed all 4,472 tests. |
| P4. Allocations | The first call fell from 4,018,944 to 3,961,272 bytes. The next five calls each fell from 3,990,168 to 3,932,568 bytes. The isolated Expecto case passed its unchanged 4,000,000-byte limit. |
| P5. Earlier scan behavior | Replaying 1,280 concurrency schedules and 160 schema-change cases against archived MySQL replies matched in both modes. The wait observations cover selected interleavings and depend on timing. |
| P6. Torture and packaging | All four `suite` fixtures and the local package consumer passed. The separate `contracts` run exited 2 on both builds. The same nine name-case differences remained across 153 cases and 19,207 steps after normalizing generated database names. All cases restored session state on both systems. |

P4 compares the implementation after the behavior fixes (`089ed921`) with
the final refactor (`a34f3605`). Each run started a fresh Debug F# Interactive
process and counted bytes allocated on the current thread for a correlated
composite range with 100 parents and 4,000 children. Each query returned
300. This check isolates the cost of the last refactor.

## HAVING and filtered scans

The [SQL comparisons](../torture/findings/2026-12-17-having-and-filtered-scans.md) cover
`04712595` through `f5190c09`. The changes are private to the executor
and its tests. They leave the embedding API and disk format unchanged.

### Binding and execution

- `equivalentKeys` follows equality chains for both full-text join bounds
  and integer scan bounds. The callers decide which comparisons can
  establish equality. The original predicate still decides which rows pass.
- `snapshotScanIndexes` checks the access path before a locking read can
  acquire primary row locks. A full primary range can use a covering
  secondary key. A selective range can use the existing primary key.
- `correlatedProjectionBindings` resolves output names for both HAVING and
  ORDER BY. A deferred alias belongs to one row. An already projected
  value can be reused. Grouped and ungrouped queries share the calculation
  of visible column positions with EXPLAIN.
- `prepareRowHaving` shares predicate evaluation across ordinary and
  windowed queries. The grouped pass keeps the original output names when
  it produces intermediate columns for a window. The window consumes the
  surviving groups even if the only aggregate appears in HAVING.

### What caught regressions

| Check | Outcome |
| --- | --- |
| Clause traversal refactor at `211d9c7b` | The saved rows, errors and plans for 788 grouping and visibility cases were byte-identical before and after. |
| Window and fixture cleanup at `0ca4964f` | The same comparison held across 2,850 cases. The broader test suite then caught two cases outside that sample. |
| Grouped expression validation | MySQL accepts `HAVING n>0` and `ORDER BY n+1` when `n` names a grouped expression. Repeating that expression inside a larger SELECT or ORDER BY expression can raise 1055. The corrected binder distinguishes a reference to the original projection. All 63 expression checks matched. |
| Duplicate aliases | Projecting a bare ORDER BY alias into the intermediate window input caused 1054. The normal and prepared tests caught it. The corrected input collector leaves that alias to the final output. |
| Host callbacks | An overridden scalar function made EXPLAIN report a covering key. The local predicate check now shares `callsCustomFunction` with write planning. The override tests assert scan access and zero host calls during planning. |
| Leading wildcards | MySQL scans the full covering key for `LIKE '%ab'`. The old assertion expected no key. The replacement checks the access type, possible keys, chosen key, Extra and result with a full, truncated and absent index. |
| Allocations | The existing renamed composite range test kept its 4,000,000-byte limit. In a fresh Debug F# Interactive process the first call allocated 3,960,416 bytes, followed by five calls at 3,932,248 bytes. Each returned 300. |
| Local regression suite | `just check` passed all 4,482 tests with no skips or build warnings. The final engine replayed the earlier result and concurrency fixtures in memory and with a fresh WAL directory. |
| Packages and contracts | The local package consumer returned 42. All four torture scenarios passed. The contracts command exited 2 on both builds with the same nine identifier-case differences in 19,207 steps after generated schema names were normalized. |

## Grouped EXISTS and filtered counts

This review starts at clean `d8282649`. It covers the private SQL
executor in `src/Fsdb/Engine/Executor.fs` and the SQL regressions in
`tests/Fsdb.Tests/ExecutorSubqueryTests.fs`. The observable interfaces
are SQL rows, errors, warnings and rows examined. Transactions, index
storage, other aggregates, wire metadata and public .NET APIs are
unchanged. The [baseline checks](https://github.com/HelgeSverre/fsdb/actions/runs/52858855514)
passed. A clean local build passed the correlated tests before edits.

### Binding and membership

| State and owner | Input and guard | Effect and next state | Evidence |
| --- | --- | --- | --- |
| B1. Group validation | A conjunct equates a local column to a constant or an expression with an outer reference | The column can appear outside an aggregate. A variable or volatile function alone cannot establish the dependency. A disjunction or null-safe equality cannot establish it either. | Projected key regression |
| B2. Scan binding | A correlated EXISTS with HAVING needs the general executor | Resolve projections and WHERE before the group checks. Bind sort keys and match nested operands before removing an irrelevant grouped sort. Keep windows and rollups on the general path. Only a successful preparation enters the statement memo. | Grouped sort regression |
| C1. Count planning | A supported integer comparison over COUNT has a literal bound | At the cutoff, adding rows cannot change the result. Strict and inclusive comparisons differ by one. Negation preserves the cutoff and a compound predicate takes the larger cutoff. | Count boundary matrix |
| C2. Range evaluation | A probe for this outer row supplies an exact count, silently filtered candidates or a predicate requiring ordinary evaluation | Use the exact count, consume qualifying rows up to C1's cutoff, or fall back respectively. A null equality key cannot match. Range endpoints retain their separate null rule. | Filtered count regression and slow log |
| C3. Group existence | The positive group sizes agree, or an equality pins the grouping key | An empty grouped input never passes. An ungrouped aggregate tests zero. Nullable counts still need the separate non-null count. Multiple variable groups keep full evaluation. | Grouped and ungrouped predicates, nullable and varying-key controls |

Each iterator belongs to one probe. It counts examined candidates before
filtering, checks cancellation while reading and releases the enumerator
on completion or early exit. No partial count enters the statement memo.
A repeated key receives a new iterator. Existing read-view and locking
guards still select the ordinary executor.

### Findings and checks

| Case | Reproduction and impact | Resolution |
| --- | --- | --- |
| B1 | A projected `c.k` with `c.k=p.k` and `HAVING COUNT(*)>0` raised 1140 or 1055. A comparison to RAND() incorrectly passed. | `eb4d465c` corrects grouping eligibility. The first regression failed with 1140 before the change. |
| B2 | Grouping by `c.n` and sorting on `c.id` raised 1055. The query can test membership without ordering. | `de236ecd` validates before dropping the sort. The regression failed with 1055 before the change. |
| C1–C3 | `HAVING COUNT(*)>=3` examined 614 rows. Even after bounding the count, a null integer key and a metadata probe each scanned all 308 children for the grouped variant. | `524fea48` cuts both queries to 18 reads. `77671f07` also handles boolean and null-safe tests on COUNT. |
| B2, operand shape | `ORDER BY (c.n,c.id)=(1,2)` raised 1055. Comparing nested tuples with different inner widths requires 1241. | `2ab01bf2` matches MySQL on 25 flat and 24 nested cases and 162 commands checking effects. Division, casts, assignments and multirow scalar subqueries in discarded sort keys are not executed. |

The correctness review covered binding, range execution and SQL consumers
at `d8282649`. Checks at `524fea48` prompted the sort-effect and operand
shape comparisons. At `2ab01bf2`, `just test --filter-test-list 'correlated subqueries' --sequenced --no-spinner`
passed all 127 cases in Debug on macOS arm64, SDK 10.0.401. The compiled
`Fsdb.dll` had SHA-256 `80865ed98935cfe6c4e6fc6ef192080bcc6de981097521f63f1edf6692ddf99c`.

### Ownership and review

The final correctness review at `84f16427` covered predicate boundaries,
grouped name binding, unevaluated operand shapes, cancellation and repeated
probes against the same 127-test snapshot. It retained the 3,150 comparison
matrix and the width and effects evidence above.

| Private owner | Caller knowledge and decision |
| --- | --- |
| `resolveBoundOrderExpression` | `fd736d8e` shares ordinal and alias resolution between the new discarded sort and the existing timestamp join planner. Removing it would duplicate binding. Group direction selection already receives bound expressions and keeps its narrower resolver. |
| `tryCompileCountCondition` | `fd736d8e` replaces the local COUNT recognition, argument checks and repeated expression matching in `tryCountedExists`. Each leaf chooses the matched or non-null input. The compiler owns the predicate and cutoff. The caller owns group existence and can defer the matched-row check to the nullable path. |
| `tryCorrelatedIntegerRangeAccess` | Existing range coverage still distinguishes complete counts, filtered rows and candidates. The filtered iterator owns cancellation. Full scalar counts retain their own loop because they can also consume unfiltered index rows. |
| `validateUnevaluatedOperand` | Nested shape matching is shared by the existing group-key and null-comparison validators and the new discarded sort. The shape check is independent of row values. The statement memo retains binding results only for the prepared scan. |

All changes are private to the executor. No public symbol, stored format
or configuration needs migration.

Three reviewers rotated across discovery, challenge and verification in
each sweep. The module review started at `84f16427` and checked the new
private helpers and their callers at `e8dbed3b` (code `fd736d8e`). It
found no remaining copy of the retired resolvers, extra count adapter
or lost fallback. No consumer outside the executor needed an edit.

### Verification of B1–B2 and C1–C3

The local builds used .NET SDK 10.0.401 on macOS 15.6 arm64. The
[benchmark](../benchmarks/results/2026-12-31-count-having.md) uses the
same two Release assemblies as the contract comparison. The SHA-256
digests identify the loaded engine even when the harness ran at a later
documentation revision.

| Local artifact | `Fsdb.dll` SHA-256 |
| --- | --- |
| Release before, `d8282649` | `a6ea41e51c319a50618020186596eb18f43bc389fe4d7fa77f854087ab96fcb9` |
| Release after, `fd736d8e` | `e2bf6b56fa0dd92a715165b89a63ab0f2ef5cead481cb9c5975f7306bdb02612` |
| Debug integration, `e8dbed3b` | `3b014d00f6e59f813de1089da7335516af0408939526e7d3a5ae31d3ce0e97b4` |

| Check | Result |
| --- | --- |
| `just check` | All 4,542 Debug tests passed, with no skips or build warnings. |
| `just package-check` | The Release package consumer returned 42. |
| B1–B2 and C1–C3 SQL replay | All 5,967 captured outcomes, including warnings and 545 expected errors, agreed between the Debug build before the refactor and Release after it. The 104 slow-log probes also returned identical row counts. The focused grouped case dropped from 2,162 rows examined at baseline to 18. |
| MySQL 8.4.11 replay | The same statements had 494 differences on the baseline. The remaining 107 concern filter and `VERSION()` warnings. No rows or captured errors differed. These comparisons include repeated commands and do not cover all protocol metadata. |
| Release torture `suite`, 30-second timeout | All four generated scenarios passed, including 356 probes and 102 DML cases. |
| Release torture `contracts`, 30-second timeout | Both builds exited 2 on the same MySQL instance. All 19,207 steps in 153 cases had the same outcome after normalizing generated schema names. Both engines restored state for every case. |

The nine contract differences that remain cover identifier case, quoted
names and a warning for an unresolved optimizer hint. An earlier run on
another instance of the same image had three additional differences in
[`mixed-type-join-in`](../torture/findings/2026-12-15-numeric-join-order.md).
Only the MySQL rows changed in those steps. Fsdb returned identical
results on all three runs. No entries were added to the known-gaps
ledger.
