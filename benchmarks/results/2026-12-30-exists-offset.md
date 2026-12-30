# Correlated EXISTS with a literal offset

A complete index count can answer whether a subquery has more than
`OFFSET` matching rows. On this fixture the equality query took 11.29 ms
and the integer interval took 2.74 ms. The extra `active` filter still
requires checking rows. The [filtered comparison](2026-12-30-filtered-exists.md)
measures how early the reader can stop. See the [MySQL examples](../../torture/findings/2026-12-30-exists-offset.md)
for the treatment of duplicates and groups.

## Median time to fetch all 192 rows

| Predicate and offset | True results | Before (ms) | After (ms) | Before / after |
|---|---:|---:|---:|---:|
| Equality, skip 191 | 92 | 42.403 | 11.285 | 3.76× |
| Equality and integer interval, skip 127 | 92 | 84.119 | 2.742 | 30.68× |
| Integer range and filter on `active`, skip 50 | 80 | 71.939 | 72.685 | 0.99× |
| Equality without an offset | 160 | 11.660 | 11.263 | 1.04× |

For the filtered query the middle half of timings spanned 70.21–74.10 ms
before and 71.61–76.32 ms after. For equality without an offset the
corresponding spans were 11.06–11.98 ms and 11.08–11.67 ms. Neither
control showed a clear speedup.

## Workload

```sql
CREATE TABLE p (id INT PRIMARY KEY, k INT);
CREATE TABLE c (
  id INT PRIMARY KEY, k INT NOT NULL, n INT NOT NULL, active INT,
  KEY by_key (k), KEY by_key_n (k, n)
);
```

Parent IDs run from 1 through 192 with `k = id % 48`. For each child
key from 0 through 39, insert `60 + 8 * k` rows with consecutive `n`
starting at zero. Use `active = (n % 3 = 1)` and consecutive IDs starting
at 1 in `(k, n)` order. This gives 8,640 child rows, repeated parent
keys and eight keys without children.

```sql
SELECT p.id, EXISTS(
    SELECT 1 FROM c WHERE c.k=p.k LIMIT 1 OFFSET 191
) AS hit FROM p ORDER BY p.id;

SELECT p.id, EXISTS(
    SELECT 1 FROM c WHERE c.k=p.k AND c.n BETWEEN 64 AND 280
    LIMIT 1 OFFSET 127
) AS hit FROM p ORDER BY p.id;

SELECT p.id, EXISTS(
    SELECT 1 FROM c WHERE c.k=p.k AND c.n>=64 AND c.active=1
    LIMIT 1 OFFSET 50
) AS hit FROM p ORDER BY p.id;

SELECT p.id, EXISTS(
    SELECT 1 FROM c WHERE c.k=p.k LIMIT 1
) AS hit FROM p ORDER BY p.id;
```

## Measurement

- Native Fsdb Release builds `1e0e62e3` and `341d9149`, in memory on
  the same Apple M2 Max with 12 cores and 32 GiB, macOS 15.6 and
  .NET SDK 10.0.401. No CPU or memory limits were set for either server.
- One local TCP connection per build. For each query, run both builds
  serially in shuffled order with seed 2401. Discard three warm-ups
  and time 25 executions per query per build. Times include the client
  round trip and fetching all rows. Setup and result validation are
  outside the timed interval.
- Each ordered result matched MySQL 8.4.11. Only the two Fsdb builds
  were timed for this comparison. The numbers describe this read
  workload and do not measure durable writes or concurrent throughput.
