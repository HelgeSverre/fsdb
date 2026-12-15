# Missing primary-key probes in joined updates

MySQL 8.4.11 and Fsdb ran on separate disposable
loopback servers. The [schedule oracle](../scripts/joined-view-primary-gap-oracle.py)
creates its own schema with two target rows, their joined partners,
and a separate `gate` table. The update probes `gate.id=3` while
writing through a joined view. The key is absent, and the update
affects zero rows.

Fsdb progressed from 37 to 58 matches on the original 58 checks.
The earlier differences were insertions and key moves that succeeded
on Fsdb while MySQL returned lock wait timeout 1205. The oracle
rolls back each test insert so the next attempt sees the same data.
Both engines now match the 69 checks for these primary-key gaps,
including explicit read-view controls and both predecessor-purge cases.

## Isolation and transaction lifetime

With gate keys `-5, 1, 5, 9`, the missing key protects the open
interval from `1` to `5` at REPEATABLE READ and SERIALIZABLE.
Inserts at `2`, `3`, and `4` time out. Inserts at `0`
and `6` succeed. READ UNCOMMITTED and READ COMMITTED allow all
five inserts.

With fresh tables, a missing probe before the first key protects the
lower open-ended interval. A probe after the last key protects the
upper interval. A missing probe into an empty table blocks every
tested insertion. The oracle truncates the gate table between these
cases to give each lookup a fresh index.

Moving the existing key `5` to `4` times out. Changing its
non-key value succeeds. Two transactions can hold the same gap
when their updates use separate writable parent rows. An insert
stays blocked after the first holder rolls back and succeeds
after the second rolls back. Rolling back to a savepoint from
before the missing-key lookup releases the gap in this fixture.
[InnoDB gap and insertion-intention locks](https://dev.mysql.com/doc/refman/8.4/en/innodb-locking.html#innodb-gap-locks).

In a separate two-session cycle, the gap holder waited for a row
held by the transaction trying to insert into the gap. Both engines
aborted one transaction with 1213 and let the other proceed. MySQL
aborted the insert, and Fsdb aborted the row update.

The autocommit probes waited about one second before returning 1205
for both an insert into the gap and a key move into it, using
`innodb_lock_wait_timeout=1` in the contender session.

## Changes to neighboring keys

| Gate change while the missing lookup is protected | Observed MySQL behavior |
| --- | --- |
| Delete the lower record at `1` while a read view retains it | Inserts at `0` and `1` succeed. Inserts at `2`, `3`, and `4` still time out. Later probes can observe a wider gap after the reader ends and purge runs. |
| Delete the upper record at `5` | Inserts at `2` through `6` time out as protection reaches the next record at `9`. |
| Insert `6` before the lookup and keep the insertion pending, starting from keys `0` and `10` | The missing-key lookup proceeds. Inserts at `2` and `4` time out, and an insert at `7` succeeds. |
| Commit the pending `6` | The insert at `7` still succeeds. |
| Roll back the pending `6` | The insert at `7` now times out. |
| Insert `2` before the lookup and keep the insertion pending, starting from keys `0` and `10` | The missing-key lookup proceeds. Inserts at `3` and `5` time out, and an insert at `1` succeeds. |
| Commit the pending `2` | The insert at `1` still succeeds. |
| Roll back the pending `2` | The insert at `1` now times out. |

A pending insertion can bound the gap on either side. When it rolls
back, protection extends to the next surviving record on that side.
Fsdb coordinates missing-key interval claims and primary-key writes
under the same table monitor. The signed composite-key probes also
matched MySQL with both ascending and descending order on the
second key part.

### Consistent read views

A consistent read view opened before the deletion of the upper record
at `5` delays the change in the gap. With that view open, an insert at
`4` times out and an insert at `6` succeeds after the deletion commits.
This holds when the gap holder owns the read view and when an independent
session owns it. After the independent session ends, the insert at `6`
eventually times out while the gap holder stays open. The oracle allows
purge time after the reader ends.
[InnoDB multi-versioning and purge](https://dev.mysql.com/doc/refman/8.4/en/innodb-multi-versioning.html).

The lower boundary can also widen after purge. With a lookup for `3`
and a lower record at `2`, a separate snapshot can keep `2` in place
after its deletion. Inserting `1` succeeds while that snapshot is
open. In MySQL, the insert of `1` eventually waits after the reader
ends. This also applies when the lower record was pending at lookup
time and committed before deletion. Fsdb widens the gap on the next
affected write once the read view ends. MySQL widens it when its
background purge removes the deleted record.

## Cross-schema foreign keys

With a qualified foreign key from `gate.id` to a key in another
database, both engines return 1205 for a direct move of `gate.id`
into the protected gap and for a parent key update that moves it
via `ON UPDATE CASCADE`. Both allow the moves after the holder
rolls back. All 75 schedule checks match on both engines.

An autocommit cascade also waited while another connection
committed disjoint rows in both databases. Both engines published
the cascade after the gap holder rolled back and preserved the
disjoint rows. In a cycle between the cascade's parent row lock
and the destination gap, both engines returned 1213 to one
transaction and allowed the other to proceed. MySQL aborted
the row update, and Fsdb aborted the cascade.

With Fsdb WAL enabled, a timed-out cascade left both keys at
`5`. The subsequent successful cascade moved both to `4`.
The committed values survived both a clean restart and a forced stop.

## Unsigned primary keys

The digest-pinned MySQL 8.4.11 image and Fsdb agree on direct and
projected `BIGINT UNSIGNED` probes above the signed range, including a
gap whose upper boundary is `18446744073709551615`. The planner carries
exact integer equality bounds through same-typed join columns.
Storage reads both signed and unsigned components from the existing
numeric lock-key encoding before comparing the ordered key.
[MySQL integer ranges](https://dev.mysql.com/doc/refman/8.4/en/integer-types.html).

The maintained oracle matches all 99 schedules in both Fsdb modes,
including the original 75 signed-key checks.

At REPEATABLE READ and SERIALIZABLE, an insert or key move into the
missing interval returns 1205 while an exterior insert succeeds.
READ UNCOMMITTED and READ COMMITTED allow both writes. A pending
predecessor bounds the interval until rollback, after which the
interval widens. Contradictory predicates leave the interval free.
When the looked-up row exists, the update reads its current value and
retains a shared row lock. A derived-table probe with a small integer
literal also gives the same gap behavior as MySQL.

A concurrent insert at the exact unsigned probe key makes the
joined update wait. After commit, the update sees the published row
and affects one target. After rollback, it affects zero targets.

A separate composite check used an unsigned leading key above
`Int64.MaxValue` and a signed trailing key, in both ASC and DESC
order. Both engines blocked inserts and key moves between the
neighbors and allowed inserts outside that interval.

## Exact decimal keys

Joined updates can use an exact `DECIMAL` equality to claim an outer
physical primary key, including through a derived table or CTE that
renames the key. The planner keeps fractional precision above `2^53`. An integer
literal takes the decimal key type before storage checks whether the
value fits the declared precision and scale. Equivalent exact numeric
literals such as `9007199254740994` and `9007199254740994.0` agree.

With a `DECIMAL(23,5)` partner key, the pinned MySQL 8.4.11 image and
Fsdb both protect a missing key's interval at REPEATABLE READ and allow
insertions there at READ COMMITTED. An existing key retains a shared
row lock at both levels. Conflicting equalities and a fractional value
that exceeds the stored scale leave the audited interval free. Both
engines also wait for a pending insert of the exact fractional key.
After commit, the update sees the new row and changes its target.
After rollback, it affects zero rows.

All twelve exact-number checks match through both derived and CTE
projections. The four pending-insert schedules also match.
The [scientific-notation control](2026-12-15-decimal-key-comparisons.md#joined-view-locks)
also targets a single row. The view filter and the outer read both use
the key obtained from the DOUBLE's round-trip digits. A pending insert
of that key blocks the update until its owner finishes.

## Binary, text, and date keys

Exact joined probes also cover `VARBINARY` with binary literals,
`VARCHAR` with a shared character set and collation, and ordinary `DATE`
keys with typed date literals. The date lock key uses a day number so
its neighbors retain calendar order. The text probe uses the column's
collation, including case and accent equivalence, when checking bounds.

The pinned MySQL 8.4.11 schedules match for `_binary` and quoted hex
literals, accent-insensitive text, and typed dates. Existing partner rows
keep a shared lock at READ COMMITTED and REPEATABLE READ. Missing keys
protect the interval at REPEATABLE READ. Exterior inserts and the
READ COMMITTED missing-key probes stay free. Collation pairs rejected
by MySQL still return 1267 in Fsdb.

When the outer key uses `utf8mb4_bin` and the view key uses
`utf8mb4_0900_ai_ci`, MySQL can retain a shared lock on a matching row.
With the equality on the view column, the audited missing interval
stays free in both engines. An equality directly on the outer key now
locks the existing row in both engines even if the join returns zero
rows. At REPEATABLE READ it protects an interval for an absent outer key
too. Pending inserts of the explicit key also wait and follow the owner's
commit or rollback in both engines.

The planner keeps each explicit bound on its original side of a mixed
comparison. For an inner join with a single-column primary key on the
writable view source and a binary primary key on the outer operand, both
engines lock the driver before reading its stored spelling. A view-side
literal such as `'g'` can select a row that stores `'G'`. The partner probe
uses the spelling published after a wait, including after a pending driver
insert or a replacement row. The same lookup works through an unfiltered
projection that renames the outer key.

An initially missing partner leaves its gap free. At REPEATABLE READ, a
partner observed before a lock wait protects its gap if the row disappears
during that wait. An absent driver also protects its own primary-key gap
at REPEATABLE READ. At READ COMMITTED that driver gap stays free.

## Prepared XA and restart

A branch with only the zero-row update allows gap inserts after
`XA PREPARE`. A branch that also changes `parent.id=3` retains
the gap until the branch commits or rolls back in MySQL and Fsdb.
In-memory Fsdb now uses the transaction's recorded row rollback work
to detect surviving writes when no event stream has been buffered.
A matched no-op update or rollback to a savepoint before the only
write still lets prepare release the locks.
[MySQL XA transaction states](https://dev.mysql.com/doc/refman/8.4/en/xa-states.html).

In-memory Fsdb and MySQL also keep row locks for writing branches at
READ UNCOMMITTED and READ COMMITTED, with the gap free at both levels.
At REPEATABLE READ and SERIALIZABLE, a writing branch keeps the row
and gap locks. An in-memory SERIALIZABLE branch can still commit
after another connection updates a disjoint row in the same table.
The WAL-backed SERIALIZABLE branch currently returns 1205 in that
separate control because its commit validates the full snapshot.

A two-row CJK ngram control also agrees with MySQL in memory mode.
The prepared row and its posting stay invisible to other sessions
while a duplicate-key insert waits. Commit publishes both the row and
posting. Rollback leaves the original row and posting visible.

Separate row-lock checks at REPEATABLE READ and SERIALIZABLE matched
on MySQL and Fsdb. A locking read and a matched no-op update both
released their row locks at prepare. A branch that changed the row
kept its lock. All six branches remained visible in `XA RECOVER`
and completed successfully.

Separate runs prepared the writing branch, confirmed both waits,
and reopened the same MySQL data directory after SIGTERM and
after SIGKILL. `XA RECOVER` listed the branch after both restarts.

| Probe | Before restart | After either restart |
| --- | --- | --- |
| `INSERT INTO gate VALUES (2,0)` | 1205 | One row inserted |
| `UPDATE parent SET n=99 WHERE id=3` | 1205 | 1205 |

Fsdb matched both restart checks. The recovered branch retains its
written-row protection. The gap from the read probe has process
lifetime in this fixture.

## Serializable point reads

The digest-pinned MySQL 8.4.11 image takes a shared row lock for a
plain exact primary-key `SELECT` in an open `SERIALIZABLE`
transaction. A missing key protects its gap. Fsdb previously allowed
both the competing row update and the gap insertion. Both now wait
and return 1205 at the contender's lock-wait timeout. A neighboring
row remains writable. The checks cover local and XA transactions,
explicit read-only transactions, and autocommit disabled. A standalone
autocommit read and the audited `REPEATABLE READ` reads leave both
writes free. [MySQL transaction isolation levels](https://dev.mysql.com/doc/refman/8.4/en/innodb-transaction-isolation-levels.html).

The point-read round matched all 114 checks in both Fsdb modes.

A point read waits for an owner already updating, inserting, or
deleting the looked-up key. After publication it reads the committed
value, or protects the newly missing gap after a deletion. If the
logical key moves to a different row identity, Fsdb rechecks the key
before returning the row. Prepared statements also acquire the row
and gap locks for bound keys. The lock releases with the transaction.
Preparing a read-only XA branch releases both locks.

The point path proves a complete integer primary-key equality on one
physical table. In WAL-backed XA, conservative snapshot validation can
still reject a commit after disjoint writes.

### Limits and ordering

An exact integer lookup still protects its existing row or missing gap
with a positive `LIMIT` and direct-column `ORDER BY`. An `OFFSET` can
discard the result after the key is sought. Ordinary `LIMIT 0` leaves
the row and gap free. `SQL_CALC_FOUND_ROWS` still seeks the key with
`LIMIT 0` and reports one found row for the hit and zero for the miss.
[MySQL LIMIT optimization](https://dev.mysql.com/doc/refman/8.4/en/limit-optimization.html).

SQL-prepared statements with bound keys, limits, and offsets follow
these rules. An unqualified predicate name can bind to a routine
parameter before it binds to a table column. For a procedure parameter
`id` set to `99`, the predicate `WHERE id=20` is false, and the physical
row with key `20` stays writable. MySQL and both Fsdb modes matched all
177 checks in the expanded schedule oracle.

## Serializable primary-key ranges

For a plain query on one physical table, an ascending single-column
integer primary-key range now shares the qualifying rows and protects
the gaps it crosses. An absent endpoint expands protection to the next
record on that side. An existing endpoint defines the gap boundary,
and its inclusive or exclusive predicate determines whether the row
itself is locked. Open-ended scans can protect the gap past the final
row or before the first one.
[InnoDB next-key locking](https://dev.mysql.com/doc/refman/8.4/en/innodb-next-key-locking.html).

The digest-pinned MySQL 8.4.11 comparison uses keys `10, 20, 30, 40`
and forces the primary index. With `BETWEEN 12 AND 28`, the query reads
and locks row `20` and blocks inserts at `11` and `29`. Rows `10` and
`30` remain writable. With `BETWEEN 12 AND 18`, the query returns zero
rows and protects the single gap containing the range. A contradictory
range leaves the sampled rows and gaps writable.

Both Fsdb modes matched all 138 checks in the initial range oracle.

A pending insertion in the predicate range makes the read wait.
Once the owner commits, the returned row set includes the new key.
The audited pending insertions outside the predicate do not delay
the read. A separate unsigned XA fixture above `Int64.MaxValue`
matches the gap boundaries and releases the locks when the read-only
branch prepares.

The expanded path follows physical index order for descending columns
and composite keys. A leading equality prefix can stand alone or be
followed by a bounded range on the next column. On the sampled descending
single-column scans, an inclusive stopping row protected the remaining
gap when it was the last physical record. With a following record, the
same stopping row left that gap open. Both Fsdb modes and MySQL matched
all 152 checks in the expanded schedule oracle.
[MySQL descending indexes](https://dev.mysql.com/doc/refman/8.4/en/descending-indexes.html).

Wider scans and dependent predicates remain outside this path. MySQL
can choose a full scan without an index hint, which can hold wider locks.

### Forward ordered limits

A range can now stop at the last row consumed by a positive `LIMIT`
when the query explicitly follows the primary index's physical order.
`OFFSET` counts toward the rows visited. The audited scans cover
ascending and descending primary keys, aliases and ordinal ordering,
and a mixed-direction composite index with a leading equality. An
exact inclusive start can take a record-only lock. If the scan runs
out of matching rows, it protects the predicate's ending gap.

With keys `10, 20, 30, 40`, `id BETWEEN 12 AND 39 ORDER BY id LIMIT 1`
protects row `20` and the preceding gap. A pending insertion at `15`
makes it wait and return `15` after commit. Another pending insertion
at `18` stays beyond the new stopping row. Pending insertions at `11`
or `25` leave the read free to return `20`. If the pending writer
deletes `20`, the reader waits and returns `30` after commit.
MySQL and both Fsdb modes matched all 207 checks in the expanded oracle.
[InnoDB next-key locking](https://dev.mysql.com/doc/refman/8.4/en/innodb-next-key-locking.html).

### Unordered primary scans with LIMIT

When MySQL 8.4.11 chooses a clustered primary-key scan, an unordered
`LIMIT` stops after reading the skipped and returned rows. Fsdb now
uses physical primary-key order for both locking and result evaluation
on the supported integer-key scans. This applies to a primary-key range,
an equality prefix, and a primary scan without a predicate. It covers
`FORCE INDEX (PRIMARY)` and tables without a competing visible B-tree.

With `(a ASC,b DESC)`, `a BETWEEN 1 AND 3 LIMIT 1 OFFSET 1` can visit
`(1,40)` first and return `(1,10)`. Both records and their visited gaps
are locked. Inserting `(1,5)` and locking `(2,40)` still succeed. Before
the fix, Fsdb returned `(1,40)` for the fixture and left the visited
rows unlocked. If a pending insert becomes the stopping row after
commit, the read can return while a later insertion remains pending.

If the table is replaced after the transaction reads a different table,
the limited locking read plans against the new primary key. In the
replacement fixture, renaming the key from `a` to `b` lets the read
return the row for `b=20` and prevents a concurrent transaction from
taking an exclusive lock on that row.

An expanded comparison covered 40 scans and matched 620 result,
record-lock, and gap checks. It included SERIALIZABLE reads and
explicit locks under REPEATABLE READ. MySQL and both Fsdb modes passed
the 635 schedule checks then in the suite. Queries with competing access
paths can visit different records. [MySQL LIMIT optimization](https://dev.mysql.com/doc/refman/8.4/en/limit-optimization.html).

### Reverse ordered limits

The reverse path covers an ordered limit over a single-column integer
primary key, in either physical index direction. The seek protects the
gap before its physical successor. Each row consumed by the scan,
including rows skipped by `OFFSET`, protects the preceding gap. If the
scan runs out of matches, it also locks the first record it visits
outside the predicate, when one exists.

With keys `10, 20, 30, 40`, `id BETWEEN 20 AND 30 ORDER BY id DESC
LIMIT 1` locks row `30` and both adjacent gaps. A writer can still
insert `15`. In the empty range `id BETWEEN 12 AND 19`, the same
ordering visits and locks row `10`. A pending insertion at `11` makes
that empty read wait, while a pending `5` lies past its stopping point.
When two pending inserts at `37` and `35` precede the first result in
reverse order, the reader can return `37` as soon as that writer commits.

MySQL and both Fsdb modes matched all 252 checks in the expanded oracle.
A separate 48-case comparison matched 404 checks. It compared row
results, record locks, and sampled gap locks through competing statements
against MySQL's `performance_schema.data_locks` on both index directions.

#### Composite equality prefixes

Reverse scans also cover composite integer primary keys when the WHERE
clause fixes a leading prefix by equality and ORDER BY reverses the
remaining key columns. For `(a ASC,b DESC)`, `a=2 ORDER BY b ASC LIMIT 1`
locks the lowest matching `b` and its preceding gap. It also protects
the gap before the first physical key after the prefix. An exhausted
scan extends the lock to the first rejected predecessor when one exists.

With no rows at `a=3`, MySQL and Fsdb protect the gap before the prefix
and the gap before its physical predecessor. A second transaction can
still lock that predecessor row. A pending insertion outside the
prefix can position the gap without delaying the read. A pending
insertion inside the prefix delays the read and can become its result.

MySQL and both Fsdb modes matched all 283 checks in the expanded oracle.
The two- and three-column comparisons matched 1,690 row, record-lock,
and gap checks across 92 scans in both physical index directions. They
included a three-column key with two varying ORDER BY columns and
separate cases with two leading equalities. Seven additional
pending-writer schedules also matched.

#### Composite ordered ranges

The audited reverse-order queries now distinguish an actual backward
scan from a range scan followed by filesort. For `a=2 AND b BETWEEN 20
AND 30`, `(a ASC,b ASC)` ordered by `b DESC` stops at `30` with `LIMIT 1`.
It locks row `30` and both adjacent gaps. On `(a ASC,b DESC)` ordered by
`b ASC`, MySQL scans the entire range before sorting. It returns `20`
and locks rows `20` and `30`, with only the gap between them locked.

The audited cases include ranges on the leading key, ranges after one
or two equalities, and both physical directions. MySQL compares the
ordered parts with the first index part's direction when deciding
whether to use a backward range scan. A differently ordered interior
equality-bound part can be skipped. A single `BETWEEN` with identical
integer endpoints can extend the equality prefix. Separate inequalities
that collapse to a partial key can use different scans. The suffix sort
case is covered below. Access paths whose index scan choice depends on
cost remain open.
[MySQL 8.4.11 optimizer source](https://github.com/mysql/mysql-server/blob/mysql-8.4.11/sql/sql_optimizer.cc#L1706-L1804).

MySQL and both Fsdb modes matched all 328 maintained schedule checks.
Another 3,558 row, record-lock, and sampled gap checks matched across
208 two- and three-column scans.

#### Collapsed ranges sorted by the remaining key

On a primary key `(a,b)`, MySQL 8.4.11 uses a range scan and filesort for
`WHERE a>=2 AND a<=2 ORDER BY b DESC LIMIT 1`. The inequalities bound
`a` to `2` but the optimizer still treats `a` as a range key for ordering.
The scan locks every row with `a=2` and the gaps through the prefix,
including the gap to its physical successor. An absent prefix protects
its containing gap and leaves neighboring records writable.

With rows `(2,10)` through `(2,40)`, the query returns `(2,40)`. A
concurrent `UPDATE` through a joined view that targets `(2,10)` gets lock
timeout 1205 while the reader is open, and succeeds after rollback.
The prior Fsdb plan returned `(2,40)` without the range locks, so the
update succeeded during the read transaction. Fsdb now uses the same
full-range lock path as the other audited filesorts. The maintained
oracle covers both index directions, a projected ORDER BY alias with
OFFSET, and an empty prefix. MySQL, in-memory Fsdb, and durable Fsdb
each passed all 606 maintained schedule checks.

An expanded comparison matched all 364 result, record-lock, and gap
checks across 24 two- and three-column scans. It covered implicit
SERIALIZABLE reads and explicit `FOR SHARE` and `FOR UPDATE` reads
under REPEATABLE READ. With two qualifying inserts pending, both
engines waited for the second writer even after the first committed.

#### Table replacement with a live snapshot

A separate schedule held a repeatable-read transaction open after
reading a sibling table. A second connection dropped `gate`, whose
primary key was `(a)`, and recreated it with `(a,b DESC)`. A third
connection began a serializable transaction and read the new table with
`WHERE a=2 ORDER BY b DESC LIMIT 2`. MySQL returned `40, 30`. Before the
fix, Fsdb returned 1105 and logged a primary-index key width mismatch.
The older transaction had read the sibling only, leaving it free of a
MySQL metadata lock on `gate`.

The same schedule shortened a gap lock when the primary key stayed
`(a,b)`. The old table had `(2,35)`. The replacement had `(2,30)` and
`(2,40)` with no key between them. A backward scan returned `30` on
both engines. MySQL blocked inserts at `(2,34)` and `(2,36)`. Fsdb
blocked `(2,34)` and allowed `(2,36)`.

Fsdb now gives new table schema versions process-unique revisions. A
replacement gets a fresh revision through `CREATE TABLE` or
`TRUNCATE TABLE`, so a snapshot of the previous table cannot contribute
records to the replacement's lock bounds. Updates to rows keep their
table's revision, so existing transactions still protect gaps that
older snapshots can see. Snapshot recovery keeps its existing baseline
revision so separately decoded prepared XA catalogs can recognize the
same table version. Subsequent DDL uses fresh revisions, and the
persistence format stays the same.
MySQL and both Fsdb modes passed all 340 maintained schedule checks,
including replacement with a wider key, replacement with the same key,
and `TRUNCATE`. A separate run checked the gap after loading a snapshot.

#### Table metadata locks

An ordinary transaction now retains shared metadata access to the
tables it successfully reads or writes. `DROP`, `TRUNCATE`, `ALTER`,
and `RENAME` wait for these claims before taking database publication
locks. Both engines let a disjoint `DROP TABLE` proceed during the
wait, and the original DDL completes after commit. The schedule covers
READ COMMITTED, REPEATABLE READ, and SERIALIZABLE.

`lock_wait_timeout` controls how long the DDL waits. With a one-second
timeout, a drop against a table updated in an open transaction returns
1205. The drop succeeds after rollback. An earlier consistent snapshot
of a sibling leaves the target free for DDL.
Reads through a view, including a CTE over the view, held the base
table until the connection ended. A prepared SELECT acquired the same
claim and released it on rollback.

MySQL and both Fsdb storage modes passed all 390 maintained checks.

XA and other metadata-lock modes remain open.

#### Metadata locks after statement failures

Both engines retain table metadata after the audited column and routine
resolution errors, constraint errors, and safe-update rejection. They
allow DDL after the tested syntax errors, duplicate aliases, incomplete
table resolution, and writes rejected by a read-only transaction.
The audited failures through a stored view hold both the view and its
base table when the sources exist. `DROP VIEW` takes an exclusive claim
on the view name.

A timed-out row write and a `FOR UPDATE NOWAIT` failure retain table
metadata after the competing writer commits. The failed transaction's
rollback releases that claim. The audited column binding failure also
releases its claim when the transaction rolls back to an earlier
savepoint that permits release.

The 21-case comparison matched every metadata-lock outcome. Two SQL
diagnostics differ. The aggregate in `WHERE` returned 1305 on Fsdb and
1111 on MySQL. With `sql_safe_updates=1`, updating an unknown column
without a key predicate returned 1175 on Fsdb and 1054 on MySQL.

Savepoint rollback still differs when Fsdb acquires write locks before
rejecting certain writes. In the audited `NOT NULL` and unknown update
column failures, MySQL let a second session drop the affected table
after rollback to a savepoint. Fsdb retained the claim. The audited
duplicate-key failures matched, including savepoint rollback.

MySQL and both Fsdb storage modes matched all 471 maintained checks.

#### Metadata locks at savepoints

Both engines release metadata claims acquired after a savepoint when
the storage engine has no locks to preserve. Claims the transaction
already held at the savepoint survive. A savepoint established before
the first storage-engine access can also roll back the engine work
that followed. In that case a subsequent `REPEATABLE READ` statement
gets a fresh read view. A view established before the savepoint stays
in use.

An ordinary read can enlist the engine even when it has `LIMIT 0` or
finds no rows. An empty locking read and a no-op update can hold engine
locks in an already active transaction. The audited savepoint rollback
keeps the later metadata claims in those cases.
[MySQL 8.4.11 savepoint implementation](https://github.com/mysql/mysql-server/blob/mysql-8.4.11/storage/innobase/handler/ha_innodb.cc#L6306-L6321).

MySQL and both Fsdb storage modes matched all 434 maintained checks.
A separate matrix matched 55 savepoint schedules. A WAL restart
confirmed the later commit survived and the rolled-back rows stayed absent.

#### XA metadata lifetime

Table DDL waits after an XA branch reads, locks, or writes a table. A
matched no-op update and a duplicate-key failure also keep their metadata.
`XA END` preserves those claims. `XA PREPARE` transfers them to the branch,
including the view and base table opened by a view read. Closing or reusing
the original connection leaves the prepared claims in place. Completing
one branch releases its claims while another prepared branch on the same
table keeps DDL waiting. A branch with no table access never blocks table DDL.

An XA savepoint made before the first engine access can release the table
claims and roll back a later write. After the engine is active, rolling back
an ordinary read can release its claim, while a later locking read can keep
its claim. One-phase commit and rollback of an ended branch release their
remaining claims.

After restart, MySQL restores table metadata for tables the prepared branch
changed. A table that the branch only read, even with `FOR UPDATE`, can be
dropped. The same holds for a view that the branch only read. Fsdb rebuilds
these claims from durable row changes in WAL and checkpoint recovery. In the
tested read-only, locking-read-only, no-op, and duplicate-key-only cases,
MySQL stopped reporting the XIDs after restart. Fsdb continues to report them
with no recovered table metadata claims.

#### Explicit locks and transaction metadata

An ordinary `SELECT` or `SELECT ... FOR SHARE` holds shared read metadata.
`LOCK TABLES ... READ` and `READ LOCAL` can acquire alongside it. A
`SELECT ... FOR UPDATE`, a no-op update, and a duplicate-key failure
hold write-intent metadata and block both read-lock forms. `LOCK TABLES
... WRITE` waits behind either kind of transaction claim. A detached
XA branch preserves the same compatibility rules. These waits use
`lock_wait_timeout`.

After a restart with a prepared branch, both engines refused `READ` and
`WRITE` table locks on its changed table until `XA COMMIT`. An independent
`WRITE` table lock succeeded on the table the branch had only read with
`FOR UPDATE`.

A queued explicit writer blocks late access to the requested table.
A transaction already holding read metadata can reread its table.
Attempting to upgrade that claim for an update can create a cycle.
Both engines return 1213 to the upgrading transaction and then grant
the writer's `LOCK TABLES` request. A queued multi-table write-lock list
also blocks a late update to its first table while it waits for the second.

A writer blocked by `FLUSH TABLES WITH READ LOCK` waits at the global
gate. Ordinary reads and explicit read locks can still proceed. Once
the writer has passed that gate and queued for its table, a later global
read-lock request waits behind it.

The [commit schedules](2026-12-15-global-read-commit.md) also cover a
global lock granted after a joined-view update finishes. The next
`COMMIT`, `BEGIN` or `SET autocommit=1` waits to publish the update.
After a timeout the ordinary write is discarded. A prepared XA branch
remains available for another session to complete.

`FOR UPDATE OF` marks the named source with write-intent metadata and
leaves `FOR SHARE OF` sources in read mode. A joined `UPDATE` opens the
audited physical source with write intent even when that source supplies
only values. `EXPLAIN SELECT ... FOR UPDATE` holds read metadata.

When concurrent DDL wins, both engines reopen queued explicit locks
against the resulting catalog. A drop or rename away from the requested
name returns 1146 and releases the entire list. A replacement that takes
the same name yields the replacement's rows. An explicit lock on a view
whose base table disappears returns 1356. Named `FLUSH TABLES ... WITH
READ LOCK` also reopens its names and returns 1347 for a view.

If a queued `LOCK TABLES` request opens a replaced view, it locks the
new source even while a different transaction still writes the old one.
`CREATE OR REPLACE VIEW` reserves the view name and opens the new
definition's sources. Fsdb rebuilds a queued dependency list when the
stored definitions change and keeps the original wait budget.

#### Metadata queue order

Both engines queue a new reader behind a waiting `DROP TABLE` and let
the original transaction reread the table. After that transaction
commits, the drop completes and the late reader receives 1146. A read
blocked by this queue uses `lock_wait_timeout`.

For `DROP TABLE z,a`, the drop reserves `a` before requesting `z`. If
another transaction holds `a`, that transaction can still read `z`
before the drop reaches it. If the transaction holds `z` and then
requests the already reserved `a`, the read receives 1213. Both engines
roll back the victim's transaction and release its earlier claims so
the drop can finish. Timeout and cancellation release reservations
acquired before the blocked name. A second DDL request waits behind
an existing reservation.
[MySQL metadata lock victim selection](https://github.com/mysql/mysql-server/blob/mysql-8.4.11/sql/mdl.cc#L1689-L1727).

The original 414 checks matched in all three runs. The December 15
expansion adds 19 commit checks, bringing the total to 654. Both Fsdb
storage modes passed all 654. The [MySQL reruns](2026-12-15-global-read-commit.md#verification)
also passed all 654 after four initial differences in reverse scans.

Run the live schedules against disposable servers. Use `--data-dir`
to run Fsdb with WAL. Omit `FSDB_PORT` for the MySQL reference alone.

```sh
MYSQL_PORT=3316 FSDB_PORT=3307 uv run --with pymysql python torture/scripts/joined-view-primary-gap-oracle.py
```
