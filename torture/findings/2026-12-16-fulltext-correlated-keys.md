# Full-text joins, correlated counts and relevance cutoffs

Run the [SQL fixture](2026-12-16-fulltext-correlated-keys.sql) in an empty
`utf8mb4` database with autocommit on and the default two-character
ngram parser. The reference server was [MySQL 8.4.11](../compose.yaml).

## Alternative join keys

Suppose every root can see its owner's documents and document 43.

```sql
FROM roots r
LEFT JOIN owners o ON o.id=r.id
LEFT JOIN docs d ON d.owner_id=o.id OR d.id=43
WHERE r.id IN (42,43,999,1000)
```

The fixture has no owner 1000. Root 1000 still sees document 43 because
the second join can succeed when `o.id` is NULL. Grouping the two tables
on the right changes that result.

```sql
FROM roots r
LEFT JOIN (owners o LEFT JOIN docs d ON d.owner_id=o.id OR d.id=43)
       ON o.id=r.id
```

| Root | First query, document IDs | Grouped query, document IDs |
|---:|---|---|
| 42 | 42, 43, 142, 242 | 42, 43, 142, 242 |
| 43 | 43 | 43 |
| 999 | 43 | 43 |
| 1000 | 43 | NULL |

Fsdb follows the required equalities separately for each alternative.
It combines the candidate row IDs before scoring, so document 43 appears
once for owner 43. An alternative without a safe bound leaves that
disjunction unrestricted. The planner also stops expanding a disjunction
if it would exceed 64 combinations. Other required conditions can still
restrict the search. The original predicates decide which rows survive.

## Correlated counts

At `f20e1106`, a correlated count could evaluate a raw `MATCH` against
an index row and report error 1191 even when the full-text index existed.
Fsdb now resolves the index and prepares relevance before counting.

```sql
SELECT r.id,
       (SELECT COUNT(*) FROM docs d
        WHERE d.owner_id=r.id
          AND MATCH(d.body,d.title) AGAINST('生日' IN BOOLEAN MODE)) AS hits
FROM roots r ORDER BY r.id;
```

| Root | Hits | Hits with a non-NULL title | Hits including document 43 |
|---:|---:|---:|---:|
| 42 | 3 | 2 | 4 |
| 43 | 1 | 1 | 1 |
| 45 | 0 | 0 | 1 |
| 999 | 0 | 0 | 1 |
| 1000 | 0 | 0 | 1 |

For a single physical table, a comparison with a compatible outer column
can constrain an index lookup. The score still uses the complete corpus.
The [executor tests](../../tests/Fsdb.Tests/FullTextExecutorTests.fs)
count virtual column evaluations to catch full scans even when all results
are correct. See the [30,000-document timings](../../benchmarks/results/2026-12-16-fulltext-correlated-keys.md).

## Correlated join keys

The filter can name the owner even when only the documents have a
full-text index. In the [fixture](2026-12-16-fulltext-correlated-keys.sql),
`d.owner_id=o.id` makes the outer value `r.id` usable as a lookup key for
`docs.owner_id`. MySQL accepts `CROSS JOIN ... ON` here as an inner join.

```sql
SELECT r.id,
       (SELECT COUNT(*) FROM docs d CROSS JOIN owners o ON o.id=d.owner_id
        WHERE o.id=r.id
          AND MATCH(d.body,d.title) AGAINST('生日' IN BOOLEAN MODE)) AS hits
FROM roots r ORDER BY r.id;
```

| Root | `o.id=r.id` | `o.id IN (r.id,43,NULL)` | `o.id BETWEEN r.id AND 45` |
|---:|---:|---:|---:|
| 42 | 3 | 4 | 4 |
| 43 | 1 | 1 | 1 |
| 45 | 0 | 1 | 0 |
| 999 | 0 | 1 | 0 |
| 1000 | 0 | 1 | 0 |

For root 43 the repeated key contributes one document. A NULL element
cannot make a positive `IN` condition true. The remaining keys can still
match. Fsdb checks the original predicate after probing and uses the full
index for relevance. Local names take precedence over outer names. A text
value such as `'042'` compared with an integer owner key can still require
scoring across the index. The [joined lookup benchmark](../../benchmarks/results/2026-12-16-fulltext-joined-probes.md)
compares timings and generated column evaluations for both cases.

## Join diagnostics

The following query contains three invalid references. MySQL 8.4.11
reports the ambiguous `id` in the field list first (1052).

```sql
SELECT id FROM owners o JOIN docs d ON d.owner_id=o.bad WHERE d.missing=1;
```

Qualifying the projection as `o.id` exposes `d.missing` in the WHERE
clause (1054). Removing the WHERE clause then exposes `o.bad` in the ON
clause (1054). An invalid `USING` column fails earlier, while the server
determines the output columns of the join. Each ON condition sees only
the tables in its operands and any enclosing query scopes. The
[join regressions](../../tests/Fsdb.Tests/ExecutorJoinTests.fs) check direct
execution and SQL `PREPARE`, including grouped and right joins.

## Score cutoffs

In the second corpus, four rows contain `生日` and all five contain `東京`.
MySQL returns the single-precision rank as a double. Keeping extra digits
until display can change comparisons, totals and which rows a write affects.
The fixture updates rows 1–4 and deletes row 5. The earlier build changed
no rows.

| Search term | Row | MySQL rank | Predicate |
|---|---:|---:|---|
| 生日 | 1–4 | 0.009391550906002522 | `> 0.0093915508` |
| 東京 | 5 | 9.42964195616014e-9 | `> 0.0000000094296417` |

The [ranking test](../../tests/Fsdb.Tests/FullTextTests.fs) also compares
two terms in 12,000 documents. One occurrence of a term present in every
document scores 1.885928302414186e-9. A term present in 11,999 documents
scores 1.3099126228155455e-9. The special weight applies only at equal
frequencies. Sampled table statistics can still change MySQL's scores.

## Remaining difference with dependent searches

The final query repeats owner 42 five times. MySQL's `EXPLAIN FORMAT=TREE`
shows a dependent full-text index search with a one-row limit for each
subquery. These are the observed results on that plan.

| Expression | MySQL 8.4.11 | Fsdb |
|---|---|---|
| `COUNT(*)` | 3, 3, 3, 3, 3 | 3, 3, 3, 3, 3 |
| `ORDER BY d.id LIMIT 1` | 42, 42, 42, 42, 42 | 42, 42, 42, 42, 42 |
| `LIMIT 1` without ordering | 42, 142, 242, NULL, 42 | 42, 42, 42, 42, 42 |
| `EXISTS` | 1, 1, 1, 0, 1 | 1, 1, 1, 1, 1 |

The choice of document is unspecified without ordering. The fourth
`EXISTS` result differs even though the owner still has three matches.
Fsdb evaluates each outer row independently. To select a specific document,
order by a unique key. For membership, `COUNT(*) > 0` gives stable results
on this fixture. These cases remain open in [GAPS.md](../../GAPS.md#11-full-text-search).
