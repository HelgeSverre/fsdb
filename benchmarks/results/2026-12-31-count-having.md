# Correlated EXISTS with HAVING COUNT

On a table with 8,640 children and 192 parent probes, adding `GROUP BY c.k`
to a count test used to make Fsdb scan every child for each parent and
once more during preparation. The grouped query below now examines
20,240 rows instead of 1,667,712. Its median time fell from 1,080 ms to
4.51 ms. MySQL 8.4.11 supplied the expected rows. The timings compare two
Fsdb builds.

## Workload

Use the [parent and child fixture](2026-12-30-exists-offset.md#workload)
with indexes on `k` and `(k, n)`. Each parent key occurs four times.
Eight keys have no children. The index locates the start of the range
for each key. Checking `active` still requires reading candidates.

```sql
SELECT p.id, EXISTS(
    SELECT 1 FROM c
    WHERE c.k = p.k AND c.n >= 64 AND c.active = 1
    GROUP BY c.k HAVING COUNT(*) BETWEEN 50 AND 60
) AS hit
FROM p ORDER BY p.id;
```

For each parent, all matching children have the same `k`. The 61st
qualifying child rules out a match even if many more children follow.
With 50 to 60 qualifying children the probe must reach the end to
confirm the match. If no children qualify, there is no group. Without
`GROUP BY`, an empty aggregate still has a count of zero and can satisfy
`HAVING COUNT(*) = 0`.

## Median time to fetch all 192 rows

Replace the entire `GROUP BY … HAVING …` line with each clause below.
The last two controls also omit the indicated filters. Rows examined
include the parent scan and candidates rejected by the extra filter.

| Clause | True results | Before (ms) | After (ms) | Before / after | Rows examined before → after |
|---|---:|---:|---:|---:|---:|
| `HAVING COUNT(*) >= 3` | 152 | 78.646 | 2.596 | 30.30× | 34,752 → 1,272 |
| `HAVING COUNT(*) >= 51` | 80 | 78.973 | 3.917 | 20.16× | 34,752 → 18,048 |
| `HAVING COUNT(*) = 0` | 36 | 77.725 | 2.399 | 32.40× | 34,752 → 348 |
| `GROUP BY c.k HAVING COUNT(*) BETWEEN 50 AND 60` | 20 | 1,079.726 | 4.511 | 239.33× | 1,667,712 → 20,240 |
| `HAVING COUNT(*) >= 401` | 0 | 79.171 | 4.536 | 17.46× | 34,752 → 24,528 |
| `HAVING COUNT(*) IN (2,4,6) OR 10 = COUNT(*)` | 12 | 82.596 | 3.071 | 26.89× | 34,752 → 4,788 |
| `LIMIT 1 OFFSET 50` | 80 | 4.570 | 3.963 | 1.15× | 18,048 → 18,048 |
| `HAVING COUNT(*) >= 51`, omit `active` | 132 | 2.127 | 1.904 | 1.12× | 192 → 192 |
| `HAVING COUNT(*) >= 51`, only `c.k = p.k` | 160 | 10.676 | 9.799 | 1.09× | 192 → 192 |

The first six statements were faster in every measured pair. The middle
half of the grouped samples spanned 1,052–1,131 ms before and 3.96–4.79 ms
after. The three controls examined the same number of rows in both
builds. Treat their smaller timing changes cautiously.

Even the impossible threshold of 401 benefits from the narrower index
range. It still has to check every candidate in that range. Nullable
arguments need their own non-null counts. Where different grouping keys
could produce different answers, Fsdb still evaluates the groups.
Expressions that can emit warnings or have side effects can also require
ordinary evaluation.

## Measurement

- Native Release builds `d8282649` and `fd736d8e` ran in memory on the
  same 12-core Apple M2 Max with 32 GiB RAM, macOS 15.6 and .NET SDK
  10.0.401. These numbers describe single-client reads.
- PyMySQL 1.2.4 used one persistent loopback TCP connection per build.
  Execute the two builds serially in shuffled order for each statement
  (seed 2401). Discard three warm-ups, then time 35 pairs. Include the
  round trip and fetching every row. Exclude setup and verification.
- Every ordered result, including the warm-ups, matched the pinned
  MySQL 8.4.11 image. One additional execution per build supplied
  `rows_examined` from `mysql.slow_log` with `long_query_time = 0`.
  Slow logging was off during timing.

## Behavior checks

A separate comparison covered 5,967 statements including repeated SQL,
prepared statements and session checks. All returned rows and captured
error numbers and messages agreed with MySQL after the changes. Of 494
initial differences, 387 disappeared. The remaining 107 were unchanged
warning differences. They involved division and conversion in filters
(105) or numeric conversion of `VERSION()` (2). No new differences
appeared. See the [review and wider contract checks](../../docs/code-cleanup.md#grouped-exists-and-filtered-counts).
