# Full-text search through outer joins and views

On MySQL 8.4.11 a missing document in an outer join has a null primary key
and a `MATCH` score of zero. At `96b256a5`, Fsdb could return a null score
inside a grouped join. The same mistake in a joined `DELETE` could remove
the row on the preserved side of the join.

## Missing documents

The [oracle fixture](../scripts/fulltext-outer-join-oracle.py) has three
people. Person 1 has a matching story, person 2 has a story in Japanese,
and person 3 has no story. A fourth story belongs to no person and still
counts towards relevance.

```sql
SELECT t.id, d.id, ROUND(MATCH(d.body, d.title)
       AGAINST('生日' IN BOOLEAN MODE), 6) AS score
FROM teams t
JOIN (people p LEFT JOIN stories d ON p.id = d.pid) ON t.id = p.id
ORDER BY t.id;
```

| Team | Story | Score |
|---:|---:|---:|
| 1 | 11 | 0.031008 |
| 2 | 22 | 0 |
| 3 | NULL | 0 |

With this join, `WHERE MATCH(...) AGAINST(...) IS NULL` selects no teams.
Use `WHERE d.id IS NULL` to find team 3. Filtering for a score of zero
selects teams 2 and 3. Swapping the operands and using a right join gives
the same results. Reads, assignments and delete predicates share this rule.

## Restricting the search

Consider `roots r LEFT JOIN owners o ON o.id = r.id LEFT JOIN docs d
ON d.owner_id = o.id`. A real document requires both equalities to hold.
For `WHERE r.id IN (42, 999, 1000)`, the planner can restrict document
preparation to those owner IDs. It keeps unmatched roots and uses the
whole index to calculate relevance.

A subsequent `LEFT JOIN maps m ON m.id = d.owner_id AND d.owner_id = 43`
only restricts matches in `maps`. Applying that bound to `docs` would lose
documents for owner 42. Fsdb follows equalities only when a real document
requires them. It also checks which aliases each `ON` can see and whether
the columns compare in the same domain. An equality inside an `OR` cannot
establish a required bound on its own.

The [planner regression](../../tests/Fsdb.Tests/FullTextExecutorTests.fs)
counts virtual column evaluations for 1,000 documents. The left join
above took 2,000 evaluations before the change. The test requires fewer
than 30 for the ten matching documents, with and without a score filter.
The [30,000-document benchmark](../../benchmarks/results/2026-12-15-fulltext-outer-joins.md)
measures the effect on query latency and includes an `OR` case that was
unbounded in that build. Fsdb can now [combine independent bounds for
both alternatives](2026-12-16-fulltext-correlated-keys.md#alternative-join-keys).

## Searching exposed view columns

A mergeable view can filter and rename indexed columns. Fsdb resolves
the names visible to the caller before rewriting a write to the base
table. This preserves the view filter, the original document identity
and the base index's relevance scores. A hidden column previously allowed
some writes to match the same name in the underlying table.

| Search argument in the tested view | MySQL result |
|---|---|
| Direct projection, including an alias through another view | Uses the underlying index |
| Hidden field | 1054, unknown column |
| Computed field such as `UPPER(body)` | 1210, incorrect arguments to MATCH |
| Read through a materialized view | 1214, full-text index unavailable |

MySQL also counts repeated arguments when choosing an index. In the
fixture, `MATCH(body, body)` can use the two-column index on `(body, title)`.
The single argument `MATCH(body)` gets error 1191.

## Updating an outer-join view

For a view over two physical tables joined by `LEFT JOIN ... ON` or
`RIGHT JOIN ... ON`, MySQL reports `IS_UPDATABLE = 'NO'`. A standalone
`UPDATE` or `DELETE` fails with 1288. A joined update can still modify
one component of the view.

```sql
CREATE VIEW lp AS
    SELECT s.id, s.body, s.title, s.pid AS team
    FROM stories s LEFT JOIN people p ON s.pid = p.id;

UPDATE teams t LEFT JOIN lp d ON d.team = t.id
SET d.title = 'new'
WHERE MATCH(d.body, d.title) AGAINST('生日' IN BOOLEAN MODE);
```

This changes stories 11 and 44. If the view instead preserves people and
projects `p.id AS team`, only story 11 changes. Story 44 has no person,
and person 3 has no story to update. The corresponding right joins agree.
This exception does not extend to deleting from a join view or updating
multiple components of the same view.
See [merged view keys](2026-12-15-joined-outer-view-keys.md) for
`USING`, `NATURAL`, derived inputs and nested views.

## Waiting for an indexed row

Two sessions used separate connections. The first held a change to story
11. The second tried to increment a marker on that row where the document
matched `生日`. After a wait, the second writer sees current row values.
Its search still uses the documents visible at the start of the statement.

| First writer's action | Second writer after release |
|---|---|
| Commit a marker change from 0 to 7 | Updates the marker to 8 |
| Change the title and roll back | Updates the marker to 1 |
| Commit a changed title, keeping the search term in the body | Skips the replacement document |
| Commit a body change that introduces the term | Skips the new match |

Another probe locked story 22, which initially did not match. With a
one-second lock timeout, MySQL's `EXPLAIN` showed `fulltext` access for
a joined update driven by a single positive, qualified `MATCH` on the
preserved target. That statement finished while 22 was locked. A standalone
update, a target on the nullable side, and a predicate that also required
`d.id = 22` waited and returned 1205. Fsdb limits this optimization to
eligible joined updates. These observations do not predict every access
plan or lock taken by InnoDB.

## Reproduction and scope

Run the oracle with MySQL 8.4.11 binaries on `PATH`. It creates a temporary
server using a private socket. The [transaction tests](../../tests/Fsdb.Tests/TransactionTests.fs)
observe lock waits directly.

```sh
uv run python -B torture/scripts/fulltext-outer-join-oracle.py
just test --filter-test-list 'outer MATCH scores' --sequenced --no-spinner
just test --filter-test-case 'ngram bounds follow' --sequenced --no-spinner
just test --filter-test-list 'fulltext write waits' --sequenced --no-spinner
```

The wider comparison used the [pinned MySQL 8.4.11 image](../compose.yaml)
and Release builds of Fsdb. The first two MySQL runs agreed. The table counts
differences per storage mode. Memory and WAL produced the same counts on
each revision. Several cases exercise the same behavior.

| Probe | Cases | Differences at `96b256a5` | Differences at `594815c8` |
|---|---:|---:|---:|
| Generated three- and four-relation joins | 2,214 | 54 | 0 |
| Nullable branches, score expressions and joined writes | 124 | 75 | 0 |
| View definitions, aliases and qualified or bare names | 246 | 187 | 0 |
| View metadata, update direction and filters | 338 | 233 | 0 |
| Concurrent edits, commits, rollbacks and timeouts | 98 | 69 | 0 |
| **Total** | **3,020** | **618** | **0** |

The probes compared ordered rows where requested, row multisets for
unordered joins, scores to six decimals, numeric errors, affected rows
and selected post-write values. The scheduling probes also compared
whether the second statement finished before release.

On a separate replay immediately after loading 1,000 documents, MySQL
returned 0.009224 for a score previously measured at 0.009392. In 20
fresh loads, one reported 997 estimated rows and scored 0.009140.
After `ANALYZE TABLE docs`, all 20 reported 1,000 rows and scored 0.009392.
The same 33 rows appeared before and after each refresh. Fsdb uses the
committed document count. The [statistics difference](2026-10-07-fulltext-transaction-visibility.md#relevance-and-implementation-boundary)
remains observable when MySQL's row estimate drifts.
