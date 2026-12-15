# Full-text scores across outer joins

With 30,000 documents and one selected owner with stories, the ten queries
that could follow required equalities ran 7.5–9.5 times faster. A join key
containing `OR` still required the broader search. Its timings overlapped
across builds. See the [MySQL results](../../torture/findings/2026-12-15-fulltext-outer-joins.md)
for why the planner treats those cases differently.

The table shows median milliseconds to fetch all rows, including the
round trip. Both variants project the score. The filtered variant also
requires a positive match in `WHERE`.

| Join shape | Projected at `96b256a5` | Projected at `594815c8` | Filtered at `96b256a5` | Filtered at `594815c8` |
|---|---:|---:|---:|---:|
| Two left joins | 36.964 | 4.455 | 35.460 | 4.514 |
| Reversed right joins | 45.859 | 4.823 | 42.937 | 5.196 |
| Inner join to a grouped left join | 37.740 | 4.699 | 41.456 | 5.178 |
| Optional branch after documents | 44.192 | 4.968 | 35.940 | 4.804 |
| Three left joins | 35.749 | 4.072 | 35.755 | 4.338 |
| Two left joins with an OR key | 195.950 | 188.870 | 147.378 | 147.071 |

## Workload

```sql
SELECT r.id, d.id, ROUND(MATCH(d.body, d.title)
       AGAINST('生日' IN BOOLEAN MODE), 6)
FROM roots r
LEFT JOIN owners o ON o.id = r.id
LEFT JOIN docs d ON d.owner_id = o.id
WHERE r.id IN (42, 999, 1000)
ORDER BY r.id, d.id;
```

All tables have an integer primary key `id`. The roots are 42, 43, 45,
98, 999 and 1000. Owners are 42, 43, 45, 97 and 999. Document IDs run
from 1 to 30,000. The indexed integer `owner_id` is `id % 100`.
Both text fields share a two-character ngram index. Every title is
`祝福`. Every fifth body is `日本語` and the rest are `生日快乐`.

The left join returns 300 documents and two unmatched roots. Grouping
the last join and making the first join inner drops root 1000. The
optional branch adds a left join to `maps` on `m.id = d.owner_id AND
d.owner_id = 43`. The longer chain inserts `maps` between owners and
documents on the same ID. The map IDs are 42, 43, 45, 97 and 98.
The control changes the document join to `d.owner_id = o.id OR d.id = 43`.

The client checked every ordered result. The only changed value was
the grouped projection for root 999, where the missing document's
score changed from NULL to zero.

## Measurement

Two native Fsdb Release servers ran in memory on a 12-core Apple M2 Max
with 32 GiB of RAM, macOS 15.6, .NET SDK 10.0.401 and runtime 10.0.12.
Neither process had a resource cap. PyMySQL 1.2.4 used one persistent
loopback connection per build. Each query ran three times to warm up
and 20 times for measurement, alternating which build went first per
pair. These numbers cover selective reads on this fixture. MySQL served
as the correctness reference only.
