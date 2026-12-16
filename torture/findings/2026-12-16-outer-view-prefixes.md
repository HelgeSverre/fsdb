# Joined updates with a partial primary key

A tenant filter can select several rows of a view. Each row can lead to
a different partner and a different adjustment in a third table. MySQL
8.4.11 follows those keys even when the stored tenant names differ in
case or accents. It can also wait twice if a writer changes a key while
the update is in progress.

## Two spellings of the same tenant

Use a fresh schema with UTF-8 connections on the [pinned server](../compose.yaml)
and on fsdb. All sessions use the same schema.

```sql
CREATE TABLE a (
  tenant VARCHAR(12) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci,
  id INT, x INT, PRIMARY KEY (tenant,id)
);
CREATE TABLE b (
  tenant VARCHAR(12) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci,
  id INT, y INT, PRIMARY KEY (id,tenant)
);
CREATE TABLE steps (
  tenant VARCHAR(12) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci,
  id INT, delta INT, PRIMARY KEY (tenant,id)
);
INSERT INTO a VALUES ('Café',10,10),('cafe',20,20),('delta',10,30),
  ('delta',20,40),('echo',10,50);
INSERT INTO b VALUES ('Café',10,100),('cafe',20,200),('delta',10,300),
  ('delta',20,400),('foxtrot',10,600);
INSERT INTO steps VALUES ('Café',10,1),('cafe',20,2),('delta',10,3),
  ('delta',20,4),('echo',10,5),('foxtrot',10,6);
CREATE VIEW pairs AS
  SELECT a.tenant,a.id,x,y FROM a
  LEFT JOIN b ON b.id=a.id AND b.tenant=a.tenant;
```

In session A, leave this change open.

```sql
BEGIN;
UPDATE steps SET delta=delta+7 WHERE tenant='Café' AND id=20;
```

Run the joined update in session B.

```sql
UPDATE pairs v JOIN steps s ON v.tenant=s.tenant AND s.id=v.id
SET v.x=v.x+COALESCE(v.y,10)+s.delta
WHERE v.tenant='CAFE';
```

Session B waits. Commit A, then check the two affected rows in B.

```sql
SELECT id,x FROM a WHERE tenant='CAFE' ORDER BY id;
```

The first row has `x = 111`. The second has `x = 229` because its new
delta is 9. Before the fix, fsdb could finish before A committed and
write 222. A writer changing only the `delta` tenant at the same ID
does not block this indexed lookup.

## When the driving key moves

Start again with the original fixture. Change the view to match on
`id` alone and add an adjustment for ID 30.

```sql
DROP VIEW pairs;
CREATE VIEW pairs AS SELECT a.tenant,a.id,x,y FROM a LEFT JOIN b ON a.id=b.id;
INSERT INTO steps VALUES ('cafe',30,8);
```

In session A, move the row whose original ID is 20.

```sql
BEGIN;
UPDATE a SET id=30 WHERE tenant='cafe' AND id=20;
```

In session B, insert a row at the new ID. Leave both transactions open.

```sql
BEGIN;
INSERT INTO b VALUES ('xxx',30,80);
```

In session C, update the optional side of the view.

```sql
UPDATE pairs v JOIN steps s ON v.tenant=s.tenant AND s.id=v.id
SET v.y=v.y+COALESCE(v.x,10)+s.delta
WHERE v.tenant='CAFE';
```

Session C waits for A. Finish A first, then commit B. Both
`REPEATABLE READ` and `READ COMMITTED` give these results.

| Session A | Does C wait for B? | Rows changed by C | Final y at ('xxx',30) |
|---|---|---:|---:|
| Commit | Yes | 4 | 108 |
| Roll back | No | 5 | 80 |

The committed move makes 30 a lookup prefix for `b`. When the move
rolls back, C updates the partners at 10 and 20 instead. A pending
insert into the driving table behaves differently from a move.
In the tested plans, `READ COMMITTED` starts with visible driver rows,
while `REPEATABLE READ` also waits for inserts into the selected prefix.

## Scope of the comparison

The [earlier comparison](2026-12-16-outer-view-locks.md) covers integer
prefixes and complete keys. This follow-up compares the same statement
under different keys, collations, join directions and transaction outcomes.
Each schedule checks waiting, affected rows and the final contents of
`a`, `b` and `steps`. A schedule can differ on both waiting and results.

| Group | Schedules | Wait differences at `95bf71b7` | Result differences at `95bf71b7` |
|---|---:|---:|---:|
| Equivalent spellings and missing rows | 22 | 13 | 8 |
| Collations, join direction and write target | 384 | 192 | 72 |
| Index direction and locks held after the update | 384 | 96 | 24 |
| Inserts, moves, deletes and rollbacks | 88 | 48 | 21 |
| Binary, decimal, date and unsigned keys | 160 | 55 | 24 |
| Multiple partner prefixes and residual conditions | 360 | 144 | 80 |
| Two pending writers and one joined update | 32 | 21 | 12 |
| **Total** | **1,430** | **569** | **241** |

Two runs on the pinned MySQL 8.4.11 image agreed on all observations.
At `9b4c66de` the Release build matched both runs in memory and with
the WAL enabled. The earlier 969 schedules also matched in memory.

MySQL exposes waits through `performance_schema.data_lock_waits`. For
fsdb we checked whether the statement had finished before releasing
each writer. A separate in-memory run held the locks until the update
finished or reached `innodb_lock_wait_timeout=1`. The three-session
cases checked both before and after releasing the first writer. All
667 expected waits returned 1205. The other 795 checks returned the
expected affected-row count. The [transaction tests](../../tests/Fsdb.Tests/TransactionTests.fs)
also check the identities of the two blockers in the key-move example.

## Where the plan matters

The last two groups add 15 unrelated rows to `b` and run `ANALYZE TABLE b`.
The SQL example above uses the smaller fixture. To check how size affects
the plan, we also ran the 360 partner cases five times with only the five
original rows in `b`. Each run matched on affected rows and final data.
The number of wait differences was 6, 10, 1, 1 and 3. These runs are
separate from the table above.

In the last three runs, `EXPLAIN FOR CONNECTION` showed an `ALL` scan of
`b` during each extra wait. For example, MySQL waited for a write to
`('delta',20)` while selecting the `CAFE` tenant. The indexed lookup in
fsdb skipped that row. The comparison leaves plan selection on small
tables, competing secondary indexes, deeper joins and other isolation
levels open.
