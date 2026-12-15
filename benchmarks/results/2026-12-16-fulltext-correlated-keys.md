# Full-text joins with alternative keys and correlated lookups

The [previous benchmark](2026-12-15-fulltext-outer-joins.md) included
a slow control with `d.owner_id=o.id OR d.id=43`. On the same data,
combining the two index lookups reduced its median from 174.360 ms to
5.947 ms. The arithmetic control still has to search broadly.

## Join results

Each time includes the round trip and fetching all ordered rows. The
filtered queries also require the projected `MATCH` expression in `WHERE`.
The builds were `f20e1106` and `4a3f2bd1`.

| Query | Rows | Before (ms) | After (ms) | Before / after |
|---|---:|---:|---:|---:|
| Equality | 302 | 5.073 | 4.997 | 1.02× |
| Equality, filtered | 300 | 5.789 | 6.259 | 0.92× |
| Alternative keys | 303 | 174.360 | 5.947 | 29.32× |
| Alternative keys, filtered | 303 | 134.310 | 5.695 | 23.58× |
| Reversed right joins | 303 | 140.154 | 5.905 | 23.73× |
| Reversed right joins, filtered | 302 | 116.876 | 6.168 | 18.95× |
| Grouped left joins | 303 | 142.605 | 5.690 | 25.06× |
| Grouped left joins, filtered | 302 | 123.560 | 6.245 | 19.79× |
| Inner and cross join, alternative keys in WHERE | 302 | 57.347 | 3.467 | 16.54× |
| Alternative keys and three OR conditions on the root | 303 | 160.542 | 5.835 | 27.51× |
| Arithmetic control | 303 | 185.438 | 180.183 | 1.03× |

```sql
SELECT r.id, d.id,
       ROUND(MATCH(d.body,d.title) AGAINST('生日' IN BOOLEAN MODE),6)
FROM roots r
LEFT JOIN owners o ON o.id=r.id
LEFT JOIN docs d ON d.owner_id=o.id OR d.id=43
WHERE r.id IN (42,999,1000)
ORDER BY r.id,d.id;
```

The equality control omits `OR d.id=43`. The arithmetic control substitutes
`OR d.id+1=44`. The grouped and reversed queries put the document fallback
inside the optional owner, leaving root 1000 with a zero score. See the
[SQL examples and expected results](../../torture/findings/2026-12-16-fulltext-correlated-keys.md).
The filtered equality median increased by 0.470 ms in this run.

## Correlated results

The original build returned error 1191 for these counts. Their baseline
is the first correct build, `63f8ed3a`, which resolved the index but still
prepared matches across the corpus. The `SUM` baseline is `f20e1106`.
Each query returns six rows.

| Inner expression | Key | Before (ms) | After (ms) | Before / after |
|---|---|---:|---:|---:|
| COUNT(*) | `d.owner_id=r.id` | 191.424 | 5.067 | 37.78× |
| COUNT(*) | `(d.owner_id=r.id OR d.id=43)` | 213.537 | 5.781 | 36.94× |
| COUNT(*) | `d.id=r.id` | 191.952 | 3.098 | 61.96× |
| SUM(d.id) | `d.owner_id=r.id` | 264.720 | 5.298 | 49.97× |

```sql
SELECT r.id,
       (SELECT COUNT(*) FROM docs d WHERE d.owner_id=r.id
        AND MATCH(d.body,d.title) AGAINST('生日' IN BOOLEAN MODE))
FROM roots r ORDER BY r.id;
```

## Method

The [30,000-document fixture](2026-12-15-fulltext-outer-joins.md#workload)
has 24,000 matches, with 300 for owner 42. The native Fsdb Release servers
ran in memory on an Apple M2 Max, macOS 15.6, .NET 10.0.12. Each build
used a persistent PyMySQL loopback connection. After three warmups per
query and build, 20 pairs alternated which build ran first. The tables
report medians. These are selective queries on one host.

The [pinned MySQL 8.4.11 server](../../torture/compose.yaml) supplied
expected results. Its initial sample estimated 30,084 rows, producing
0.009628 for a hit. Raising the sample to 1,024 pages on the disposable
server and repeating `ANALYZE TABLE docs` gave 30,000 rows and 0.009392.
Every timed execution matched those ordered rows and six-place scores.
The same queries were checked again after the row lookup and ranking changes.
