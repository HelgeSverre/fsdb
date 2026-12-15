# Global read locks and transaction completion

Fsdb at `7d7c248d` stopped new writes under `FLUSH TABLES WITH READ LOCK`
but let a transaction publish earlier changes. MySQL 8.4.11 let the
global reader acquire its lock between statements, then delayed the
writer's commit. This matters when a client reads several tables under
one global lock.

## Reproduction

Start three connections to the same disposable database. Run these
statements in order, switching connections at each comment.

```sql
-- Writer
CREATE TABLE gate (id INT PRIMARY KEY, n INT);
INSERT INTO gate VALUES (1, 10);
SET SESSION lock_wait_timeout = 3;
BEGIN;
UPDATE gate SET n = n + 1 WHERE id = 1;

-- Holder
FLUSH TABLES WITH READ LOCK;

-- Writer, leave this command pending
COMMIT;

-- Observer, returns 10
SELECT n FROM gate WHERE id = 1;

-- Holder, before the three-second timeout
UNLOCK TABLES;

-- Observer, after the commit returns, reads 11
SELECT n FROM gate WHERE id = 1;
```

The [live schedule](../scripts/joined-view-primary-gap-oracle.py) uses an
update through a joined view with an additional physical table. The
observer sees 10 during the wait and 20 after release. Starting another
transaction or enabling autocommit also waits to publish the old one.

## What waits

| Work before the global lock | Completion under a different session's lock |
|---|---|
| Changed permanent rows | Waits, including after a second change restores the original value |
| An ignored duplicate, unchanged upsert or identical replacement | Waits even when the row image stays the same |
| An empty INSERT SELECT, rejected insert, unchanged UPDATE or unmatched DELETE in a fresh transaction | Finishes |
| Reads including FOR UPDATE, or temporary-table writes alone | Finishes |
| Ordinary rollback | Finishes and releases the row claims |

The distinction also survives a rollback to a savepoint made after a
table read. A savepoint taken before the first table access behaved
differently. Rolling back to it let the commit finish immediately.

A waiting global reader stops new write statements. A transaction that
already holds a row can still commit to unblock a running writer. Once
the global lock is granted it stops other sessions from publishing.
Fsdb reserves access while publishing and releases it even if publication
fails. The table-lock monitor is free during the actual commit.

## Timeout and retry

With `lock_wait_timeout=1` and `innodb_lock_wait_timeout=4`, the global
wait ends after about one second. Both servers report 1205. For ordinary
commits the pending changes disappear, and a retry cannot resurrect them.
The same test covered `COMMIT AND CHAIN`, `BEGIN`, switching autocommit
on and implicit commits before DDL.

| XA command under another session's global lock | Additional diagnostic after 1205 | What survives |
|---|---:|---|
| PREPARE or a writing COMMIT ONE PHASE | 1402 | Branch rolled back |
| ROLLBACK of an idle branch | 1401 | Idle branch still available to its owner |
| COMMIT or ROLLBACK of a prepared branch | 3197 | Prepared branch still listed by XA RECOVER |

A read-only one-phase commit finished immediately. Preparing a read-only
branch waited. A session holding the sole global lock could finish a
prepared branch, but another global holder blocked it. An unknown XID
still returned 1397.

After a timed-out prepared commit, a WAL restart recovered one branch
and the old value 10. Retrying the commit made 11 visible. An ordinary
commit then timed out. A second restart showed 11 and no prepared branches.

## Verification

The [transaction tests](../../tests/Fsdb.Tests/TransactionTests.fs) cover
commit access, exception cleanup, timeouts and XA diagnostics. The live
suite adds 19 assertions. Fsdb passed all 654 checks in memory and with
WAL. The pinned MySQL 8.4.11 server passed the new assertions on every run.

The first MySQL run matched 650 of 654. Four older reverse-range checks
saw additional blocking around the successor key. Ninety isolated probes
across three scans, before and after ANALYZE, showed the expected gap
locks. Both a traced and a plain rerun matched all 654. The cause of the
first result remains open. The reverse-range expectations are unchanged.

## Concurrent visibility

Six clients each incremented a separate row in 180 transactions. A
seventh client took the global lock 100 times. It read all six counters
in primary-key order twice, three milliseconds apart, before unlocking.
Each storage mode ran three times per build. A change between reads
means a writer published while the global lock was held.

| Storage | Changed pairs at `7d7c248d` | Changed pairs with commit access |
|---|---:|---:|
| Memory | 140 / 300 | 0 / 300 |
| WAL | 74 / 300 | 0 / 300 |

An independent repeat of the same workload found 235 changes in 600
locked intervals on the baseline and zero in 600 on the updated build.
All runs completed 1,080 commits and ended with six counters at 180.
Checking only the final balances would have missed the bug. The number
of opportunities to observe a racing commit depends on scheduling.
