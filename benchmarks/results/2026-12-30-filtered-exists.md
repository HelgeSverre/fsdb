# Correlated EXISTS with a filter outside the index

The [literal offset benchmark](2026-12-30-exists-offset.md) left one
expensive case. The index on `(k, n)` finds a range, but the extra
condition on `active` can reject rows. With a skip of 50, Fsdb needs
the 51st qualifying row. It can stop there even when the subquery
specifies a sort order, provided the ordering expressions can be skipped
without hiding errors.

```sql
SELECT p.id, EXISTS(
    SELECT 1 FROM c
    WHERE c.k=p.k AND c.n>=64 AND c.active=1
    LIMIT 1 OFFSET 50
) AS hit FROM p ORDER BY p.id;
```

## Same-host comparison

The builds were `f0a7c069` and `802ce28d`. Times are medians in
milliseconds for the entire result. Each run returned 192 rows.
The last two columns count examined rows for one execution, including
the parent table, from a separate Fsdb slow-log run.

| Query | True | Before (ms) | After (ms) | Before / after | Examined before | Examined after |
|---|---:|---:|---:|---:|---:|---:|
| Filter, skip 50 | 80 | 69.941 | 4.157 | 16.82× | 28,272 | 18,048 |
| Filter, skip 2 | 152 | 56.853 | 2.696 | 21.09× | 11,496 | 1,272 |
| Filter, skip 400 | 0 | 75.121 | 4.941 | 15.20× | 34,752 | 24,528 |
| Filter, skip 50, order by `c.id DESC` | 80 | 76.977 | 4.519 | 17.03× | 34,752 | 18,048 |
| `c.active IN (1,NULL)`, skip 50 | 80 | 77.973 | 4.364 | 17.87× | 28,272 | 18,048 |
| Equality, skip 191 | 92 | 10.940 | 10.998 | 0.99× | 192 | 192 |
| Covered interval, skip 127 | 92 | 2.562 | 2.389 | 1.07× | 192 | 192 |
| Equality without offset | 160 | 10.783 | 10.923 | 0.99× | 192 | 192 |

All five filtered queries were faster in every measured pair. At
offset 400 no parent has enough matches. The executor still benefits
from restricting the search to the indexed interval and applying the
integer predicate directly. The middle half of the timings overlapped
for each of the three controls.

## Reproduction

Use the [same schema, rows and control queries](2026-12-30-exists-offset.md#workload).
For the first five rows of the table, use the SQL above and vary only
the indicated offset, ordering or `active` predicate. Insert the ordering
immediately before `LIMIT`. The data contains 8,640 children. Each
parent key repeats four times.

Both Release builds ran natively in memory on one Apple M2 Max with
12 cores and 32 GiB, macOS 15.6 and .NET SDK 10.0.401. No CPU or
memory caps were set on either server. A PyMySQL client used one
persistent loopback TCP connection per build. For each query it ran
the builds serially in shuffled order with seed 2401. Each build had
three warm-ups and 35 timed runs per query. The timer included fetching
every row. All results, including warm-ups, matched the ordered rows
from MySQL 8.4.11. MySQL provided expected results only.

These measurements cover reads on this data distribution. They say
little about concurrent workloads, writes or the cost of more complex
predicates. See the [binding and filter checks](../../torture/findings/2026-12-30-exists-offset.md#filters-outside-the-index).
