# Updating a view that contains an outer join

The [pinned MySQL 8.4.11 server](../compose.yaml) reports
`IS_UPDATABLE = 'NO'` for a direct outer-join view. A standalone update
fails. An update that joins the same view to another table can change one
component of the view. The difference matters when a column name belongs
to more than one input.

## Which column is writable

Run these examples in a fresh schema.

```sql
CREATE TABLE a(id INT PRIMARY KEY, x INT);
CREATE TABLE b(id INT PRIMARY KEY, y INT);
CREATE TABLE steps(k INT PRIMARY KEY, delta INT);
INSERT INTO a VALUES (1,10),(2,20),(3,30);
INSERT INTO b VALUES (2,200),(4,400),(1,100);
INSERT INTO steps VALUES (1,1),(2,2),(3,3),(4,4);

CREATE VIEW pairs AS
  SELECT * FROM b NATURAL RIGHT JOIN a WHERE id <> 2;
CREATE VIEW derived_key AS
  SELECT id,x,y,x+y AS total
  FROM (SELECT id,x FROM a) s JOIN b USING (id);
```

`pairs` exposes one `id`. It comes from the preserved input `a`, so the
view returns keys 1 and 3 even though `b` has no row for 3. In the inner
join in `derived_key`, the left input owns the merged key. That input is
a read-only derived table, even though the view reports
`IS_UPDATABLE = 'YES'`. At `680bfaf0`, assigning to the merged key
changed keys 1 and 2 in `b` to 11 and 12. MySQL and the corrected fsdb
reject the statement and leave both tables unchanged.

| Independent statement | MySQL and fsdb |
|---|---|
| `UPDATE pairs SET x=0` | 1288, standalone target is read-only |
| `UPDATE derived_key SET id=id+10` | 1288, derived key is read-only |
| `UPDATE steps JOIN derived_key d ON d.id=k SET total=0` | 1348, computed column |
| `UPDATE pairs d JOIN steps ON d.id=k SET d.x=0,d.y=0` | 1393, two components of one view |
| `UPDATE pairs d JOIN steps ON d.id=k SET d.x=0` | Two rows in `a` |
| `UPDATE pairs d JOIN steps ON d.id=k SET d.y=0` | One row in `b` |

The [view tests](../../tests/Fsdb.Tests/ViewTests.fs) also cover
`USING`, explicit `ON`, qualified columns and renamed projections.
A physical table joined to `pairs` with an inner join can make the
enclosing view updatable. In that shape, inserting still fails with
1471 and deleting fails with 1395.

## A filter on the optional side

```sql
CREATE VIEW layered AS
  SELECT v.id,v.x,v.y,p.k,p.delta
  FROM steps p LEFT JOIN pairs v ON v.id=p.k;

UPDATE layered d JOIN steps g ON g.k=d.k
SET d.delta=0 WHERE d.id IS NULL;
```

The update changes `steps` keys 2 and 4. The view filter excludes 2
and `a` has no row for 4. Applying `id <> 2` to the final result would
lose both rows. The filter must stay inside the optional side of the join.

## Which rows wait

Start with the original fixture. Session A runs these statements and
keeps the transaction open.

```sql
START TRANSACTION;
UPDATE b SET y=y+7 WHERE id=1;
```

In session B, the update for key 3 completes. The one for key 1 waits.

```sql
SET SESSION TRANSACTION ISOLATION LEVEL READ COMMITTED;
UPDATE pairs d JOIN steps s ON s.k=d.id
SET d.x=d.x+COALESCE(d.y,10) WHERE d.id=3;
UPDATE pairs d JOIN steps s ON s.k=d.id
SET d.x=d.x+COALESCE(d.y,10) WHERE d.id=1;
```

After session A commits, session B reads the new value 107. The resulting
`x` values for keys 1, 2 and 3 are 117, 20 and 40. A missing partner can
also require a wait. Under `REPEATABLE READ`, an uncommitted insert of
`(3,300)` into `b` or a move from key 4 to 3 can supply the missing row.

The point lookup follows the preserved input to its optional partner.
The fixture uses single-column signed integer primary keys on distinct
physical tables. The [composite-key cases](2026-12-16-outer-view-locks.md)
cover reordered keys, partial lookups and additional data types. An equality
in the view's `ON` clause alone cannot identify an unmatched preserved row. A mergeable
projection can retain the point lookup. An aggregate that reads all
groups can require waiting for rows outside that point.

A simple derived `LIMIT` also needs the same scan order during locking and
execution. With keys inserted as 2, 3, 1 and no competing index, the
audited direct scan returns 1 first for an ascending primary key and 3
first for a descending key. With `PRIMARY KEY(id,y)`, `LIMIT 1 OFFSET 1`
returns key 2. Use an explicit `ORDER BY` for a guaranteed order.

## Metadata visible to clients

```sql
SELECT table_name,is_updatable
FROM information_schema.views
WHERE table_schema=DATABASE()
ORDER BY table_name;
```

Both text and prepared queries report `TABLE_NAME` and `IS_UPDATABLE`.
The latter is `enum('NO','YES')`. An explicit alias such as
`AS is_updatable` retains its spelling. A mixed-case probe selected every
column of each visible information-schema table with the case reversed.
MySQL used the declared labels on 36 tables and echoed the requested
spelling on the other 42. This check covers result labels. The
[metadata tests](../../tests/Fsdb.Tests/InformationSchemaTests.fs) check
types, nullability and collations for all ten `VIEWS` columns separately.

## Reproduction and scope

The `outer-view-update-keys` case in the
[contract suite](../src/Fsdb.Torture/Compatibility.fs) checks text and
prepared metadata, error numbers and SQLSTATE, final rows and a pending
update across two sessions. The [transaction tests](../../tests/Fsdb.Tests/TransactionTests.fs)
observe waits inside the lock manager.

```sh
just test --filter-test-case 'merged view keys' --sequenced --no-spinner
just test --filter-test-case 'a nested outer view' --sequenced --no-spinner
just test --filter-test-case 'limited view partners' --sequenced --no-spinner
just test --filter-test-list 'outer view waits' --sequenced --no-spinner
just test --filter-test-case 'system view labels' --sequenced --no-spinner
just test --filter-test-case 'VIEWS exposes' --sequenced --no-spinner
(cd torture && ./scripts/run.sh contracts --timeout-seconds 30)
```

Additional wire probes compared Release builds at `680bfaf0` and
`8cb39660` with MySQL 8.4.11. Each observation can combine several
assertions. The probes compared numeric errors, affected rows, selected
data and stored rows where recorded. The two-session probes also recorded
whether the second statement waited. They used MySQL's
`performance_schema.data_lock_waits` and a bounded pending-client check
on fsdb. A second MySQL run reproduced the same observations.

The counts below are observations that differed from MySQL. Several
queries exercise the same engine rule. For example, the baseline often
returned 1146 before reaching the requested write.

| Probe | Observations | Before, memory | Before, WAL | After, memory | After, WAL |
|---|---:|---:|---:|---:|---:|
| View metadata and mutations | 3,125 | 2,283 | 2,283 | 0 | 0 |
| Two-session schedules | 296 | 285 | 285 | 0 | 0 |
| Information-schema column labels | 724 | 361 | 361 | 0 | 0 |
| Alias and casing control queries | 11 | 6 | 6 | 0 | 0 |

The wider contract run passed all 20 steps of the new case. It retained
nine pre-existing differences across 19,207 steps. Broader combinations
of view security contexts, computed targets, index choices and lock
schedules remain outside this comparison.
