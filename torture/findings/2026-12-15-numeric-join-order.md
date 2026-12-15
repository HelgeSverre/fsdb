# When join order changes the rows returned by IN

Under `utf8mb4_0900_ai_ci`, the strings `'①'` and `'1'` compare equal.
Converting the first to a number yields zero and warning 1292. The second
converts to one. MySQL can move a multi-value `IN` condition between
equal join keys, so the choice of driving table can change the result.

## Reproduce the difference

Run this in an empty UTF-8 database on the [pinned MySQL 8.4.11 server](../compose.yaml)
or Fsdb. Use one connection for setup and the first query.

```sql
CREATE TABLE names (
    id INT PRIMARY KEY,
    k VARCHAR(20) COLLATE utf8mb4_0900_ai_ci,
    KEY (k)
);
CREATE TABLE labels (k VARCHAR(20) COLLATE utf8mb4_0900_ai_ci);
INSERT INTO names VALUES (1,'①'), (2,'1'), (3,'other');
INSERT INTO labels VALUES ('1'), ('a'), ('b');

SELECT d.id
FROM names d JOIN labels o ON o.k = d.k
WHERE d.k IN (1,NULL)
ORDER BY d.id;
SHOW WARNINGS;
```

| Action before the query | IDs | Text that produces warning 1292 |
| --- | --- | --- |
| Query immediately after loading | 1, 2 | `a`, `b` |
| Remove `ORDER BY` on the fresh tables | 2 | `①`, `other` |
| In another connection, read only `labels` or run `SHOW INDEX FROM names` | 1, 2 | `a`, `b` |
| In another connection, run `SELECT COUNT(*) FROM names` | 2 on either connection | `①`, `other` |
| Run `ANALYZE TABLE names` on fresh tables | 2 | `①`, `other` |
| After analysis, change the predicate to `o.k IN (1,NULL)` | 1, 2 | `a`, `b` |

The [wire regressions](../../tests/Fsdb.Tests/QueryHandlerTests.fs) cover
both join orders, reopening and recreating the table, and warning order
for covering, non-covering and descending scans. The
[`numeric-join-statistics` contract](../src/Fsdb.Torture/Compatibility.fs)
checks both connections against MySQL. It also checks strict update and
delete errors (1292, SQLSTATE `22007`), the unchanged rows and the effects
of `UPDATE IGNORE`.

## Why the filter moves

On MySQL, enable `SET SESSION optimizer_trace='enabled=on'` before the
ordinary query. Read `SELECT TRACE FROM information_schema.optimizer_trace`
immediately afterward. The `considered_execution_plans` entries show what
changed between the two ordinary executions. Earlier
[`EXPLAIN ANALYZE` observations](2026-10-07-fulltext-join-bounds.md#connection-sensitive-result-on-2026-10-12)
show why the displayed plan alone is insufficient.

| MySQL estimate for the ordered query | Fresh | After the second connection reads names |
| --- | ---: | ---: |
| Rows per lookup into `names.k` | 1 | 1.5 |
| Rows to sort when starting with labels | 3 | 4.5 |
| Total cost starting with labels | 4.60 | 6.25 |
| Total cost starting with names | 5.75 | 5.75 |
| Key tested by `IN` | `o.k` | `d.k` |

Fsdb now estimates both orders for a simple inner join with one compatible
text equality, a literal numeric list and qualified projections. The cost
includes filtering, scanning or probing the second input, and sorting.
The planner keeps fractional estimates until it selects the driving key.
The executor retains other `ON` conditions. `STRAIGHT_JOIN` fixes the
first source and qualified `MATCH` predicates keep their own placement rule.

An initially empty index starts with one row per probe. A second connection
opening the table samples the maintained secondary index buckets. Explicit
`ANALYZE TABLE` supplies leading-key cardinalities. Reading metadata alone
leaves the planner estimate unchanged. These estimates follow the in-memory
index definition across writes and expire when the definition is replaced.

## Differential results

The table counts **queries with different result rows** against the first
MySQL run. Both Fsdb builds used the same fixture generator. The baseline
uses the engine at `33732488` and the updated build is `15d84833`.

| Fixture | Queries | Before | After |
| --- | ---: | ---: | ---: |
| Fresh tables | 2,592 | 724 | 2 |
| Second connection reads both tables | 2,592 | 766 | 158 |
| Both tables analyzed | 2,592 | 728 | 0 |
| Duplicate-heavy keys, fresh | 960 | 200 | 0 |
| Duplicate-heavy keys, analyzed | 960 | 235 | 0 |
| **Total** | **9,696** | **2,653** | **160** |

The main sweep used 1, 2, 3, 4, 5, 8, 16, 32 or 64 names and the same
sizes up to 32 plus 101 labels. After the first two names, each additional
key was distinct. One label was `'1'`. Other labels were distinct and
unmatched. The duplicate-heavy sweep used 2, 3, 4, 6 or 10 names with
every key equal under the collation, and those sizes plus one for labels.
Both sweeps varied the two secondary indexes independently, the written
join order, the predicate owner and the presence of `ORDER BY d.id`.
The comparison retained duplicates and compared membership for unordered
queries. The updated in-memory and WAL-backed servers agreed on all rows
and warning messages. Every case with matching rows also matched the
ordered warning messages. These are selected inputs for one query family.

## Remaining differences

Across three MySQL runs, six fresh cases and 112 second-connection cases
changed results. Ten more repetitions of each of the 160 initial differences
left 58 that disagreed on every execution. Of the 160, 62 had matched the
older build, including 20 of those 58 repeatable differences.

Loading labels before names changed MySQL's results for 316 second-connection
queries. All 58 repeatable cases then matched Fsdb, but a different set of
166 second-connection queries disagreed. Fresh and explicitly analyzed
queries all matched in that reversed load. For example, with 64 unindexed
names and four indexed labels, MySQL's `mysql.innodb_index_stats` reported
zero distinct label keys in six names-first runs and four in six labels-first
runs. The resulting estimates were four rows per probe and one respectively.
Fsdb uses the keys present when sampled. It does not reproduce InnoDB's
background sampling schedule or every table-cache event.

The full compatibility run at `15d84833` covered 152 cases and 19,187 steps.
Both mixed-type join cases passed. The nine remaining differences match the
previous identifier-casing failures after normalizing generated schema names.
Wider join graphs, other predicate shapes and physical plan reporting remain
open in [GAPS.md](../../GAPS.md#2-query-execution).
