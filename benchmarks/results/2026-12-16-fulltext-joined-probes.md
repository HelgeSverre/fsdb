# Correlated full-text lookups through joined keys

On 30,000 documents, the median time for five owner lookups fell from
251.818 ms to 7.309 ms. The old plan scored matches across the index for
each lookup. Fsdb can use the owner's ID to probe the document index
before scoring. Relevance still uses the entire corpus.

```sql
SELECT (SELECT COUNT(*)
        FROM cjk_docs d JOIN owners o ON o.id=d.owner_id
        WHERE o.id=r.id
          AND MATCH(d.body,d.title) AGAINST('生日' IN BOOLEAN MODE)) AS found
FROM probes r ORDER BY r.pos;
```

## Timings

Each sample includes the loopback round trip and fetching all results.
The columns compare native, in-memory Fsdb Release builds.

| Query | 5a32af3c (ms) | 3a78f5d0 (ms) | Before / after |
|---|---:|---:|---:|
| Joined owner, as above | 251.818 | 7.309 | 34.45× |
| `o.id IN (r.id,43)` | 253.201 | 14.187 | 17.85× |
| `o.id BETWEEN r.id AND r.high_id` | 253.377 | 14.137 | 17.92× |
| `(o.id=r.id OR d.id=43)` | 262.382 | 8.084 | 32.46× |
| Left join with `o.id=r.id` in `ON` | 200.622 | 6.913 | 29.02× |
| Left join with projected sum of scores | 209.061 | 7.326 | 28.54× |
| Documents alone, `d.id BETWEEN r.id AND r.high_id` | 268.675 | 4.092 | 65.65× |
| Documents alone, `d.owner_id=r.id` | 6.113 | 6.538 | 0.94× |
| Joined owner with a text key, `o.id=r.str_id` | 257.529 | 241.562 | 1.07× |
| Ordinary join on two small tables | 0.216 | 0.223 | 0.97× |
| Primary-key lookup on one small table | 0.181 | 0.177 | 1.02× |

The left joins start with `owners o LEFT JOIN cjk_docs d ON o.id=d.owner_id`.
The first adds the correlated condition to `ON` and filters by `MATCH`.
The second filters by `o.id=r.id` and projects `ROUND(SUM(MATCH(...)),6)`.
The [smaller SQL fixture](../../torture/findings/2026-12-16-fulltext-correlated-keys.md#correlated-join-keys)
shows the same key relationships.

All seven newly bounded queries ran faster in every pair. The existing
single-table equality path was 0.425 ms slower by median, with the new
build faster in 11 of 20 pairs. The ordinary join added 0.007 ms by median.
Small differences on these controls may vary across runs.

## Work per query

In a separate 1,000-document fixture, a virtual column calls a counting
function on evaluation. Counts include query preparation. They measure
generated-value evaluations, which can exceed the number of rows.

| Condition | Before | After |
|---|---:|---:|
| Joined owner | 4,800 | 20 |
| Joined `IN` | 4,800 | 70 |
| Joined `BETWEEN` | 4,800 | 70 |
| Joined `OR` | 4,800 | 25 |
| Document ID range | 4,800 | 8 |
| Direct owner equality | 20 | 20 |
| Joined integer and text keys | 4,800 | 4,800 |

The mixed-type comparison still takes the broad path. A separate
[regression](../../tests/Fsdb.Tests/FullTextExecutorTests.fs) projects
the virtual column for the ten matches of owner 42. Reusing the value
prepared for each document reduced calls from 20 to 10.

## Method

The host was an Apple M2 Max running macOS 15.6 and .NET 10.0.12. Each
server used a persistent PyMySQL connection. Three warmups per query and
build preceded 20 measured pairs with alternating execution order. The
two small controls used 100 warmups and 500 pairs. Times exclude server
startup and loading. These measurements cover selective reads on one host.

Document IDs run from 1 to 30,000. The indexed owner ID is the document
ID modulo 100. Every fifth body is `日本語` and all others are `生日快乐`.
Each title is `祝福`. A two-character ngram index covers body and title.
The owners are 42, 43, 45, 97 and 999. The five probes use 42, 43, 45,
999 and NULL, with an upper bound two larger and corresponding text
keys `'042'`, `'43'`, `'045'`, `'999'` and NULL. The query above returns
300, 300, 0, 0 and 0.

The [pinned MySQL 8.4.11 server](../../torture/compose.yaml) supplied
expected results. A 1,024-page statistics sample and `ANALYZE TABLE`
gave a 30,000-row estimate. Every timed execution matched the MySQL
rows, including the sums rounded to six decimal places.
