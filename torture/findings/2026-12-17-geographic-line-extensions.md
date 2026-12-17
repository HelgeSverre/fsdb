# Geographic lines extending past a polygon edge

A line on a nearby meridian can pass both corners of a polygon without
touching it. MySQL 8.4.11 returns four zeros for this example. Fsdb used
to report an intersection and a touch. EPSG 4326 puts latitude first.

```sql
SELECT ST_Intersects(l, p), ST_Touches(l, p), ST_Within(l, p), ST_Crosses(l, p)
FROM (
  SELECT ST_GeomFromText(
           'LINESTRING(61.75 2.999999999999999,64.25 2.999999999999999)', 4326
         ) AS l,
         ST_GeomFromText('POLYGON((62 3,64 3,64 5,62 5,62 3))', 4326) AS p
) AS shapes;
```

Moving the line to the other side of the edge also makes its direction
matter. Both engines now return the following results.

| Longitude | Latitude order | Intersects | Touches | Within | Crosses |
|---|---|---:|---:|---:|---:|
| 2.999999999999999 | Either | 0 | 0 | 0 | 0 |
| 3 | Either | 1 | 1 | 0 | 0 |
| 3.000000000000001 | 61.75 to 64.25 | 1 | 0 | 1 | 0 |
| 3.000000000000001 | 64.25 to 61.75 | 1 | 0 | 0 | 1 |

## Why the result changed

The [earlier turn check](2026-12-16-geographic-meridian-turns.md)
required a continuous chain of polygon edges to cover the whole line.
Longer lines fell back to sampling. A sample can round onto a nearby
edge even when neither corner produces a turn.

Fsdb now considers overlapping latitude ranges. It orders contacts from
the start of the line and tracks which intervals are inside, outside
or on the boundary. An exit and a continuation at the same point leave
no space for a crossing. A separate exit and reentry produce a crossing.
In the query below MySQL and fsdb return 0. Changing both longitudes
to `1.000000000000002` gives 1.

```sql
SELECT ST_Crosses(
  ST_GeomFromText('LINESTRING(59.75 1.0000000000000002,62.25 1.0000000000000002)', 4326),
  ST_GeomFromText('POLYGON((59 0,59 6,63 6,63 0,59 0),(60 1,62 1,62 5,60 5,60 1))', 4326)
);
```

For a sloping edge, the initial spherical estimate now computes sine
and cosine together. A one-bit change in the tangent can put a computed
intersection on the opposite side of an endpoint. The coordinate
tolerance is unchanged.

The directed check applies to one segment and one polygon. All nearby
edges must meet the candidate meridian. If an unrelated hole or notch
could intersect the line, fsdb uses the general polygon test.

## Comparison with MySQL 8.4.11

Each cell counts queries with at least one differing result before and
after the change, from `433f39ed` to `d0dbd0ed`. Linux ARM64 used
[the pinned image](../compose.yaml). macOS ARM64 used a private native
server. Each fsdb build ran against the reference for its own platform.
The sample deliberately repeats controls at very small offsets.

| Cases | Queries per platform | Linux ARM64 | macOS ARM64 |
|---|---:|---:|---:|
| [Previous samples](2026-12-16-geographic-meridian-turns.md#comparison-with-mysql-8411) | 43,416 | 384 → 0 | 397 → 0 |
| Lines extending past both ends | 4,608 | 224 → 0 | 213 → 0 |
| Lines extending past one end | 9,216 | 1,999 → 0 | 1,990 → 0 |
| Lines spanning the edge or inset from its ends | 9,216 | 10 → 0 | 10 → 0 |
| Fixed coordinates with whole and split edges | 2,200 | 775 → 0 | 791 → 0 |
| **Total** | **68,656** | **3,392 → 0** | **3,401 → 0** |

The first row keeps the point controls and scores the line–polygon
predicates separately from the line–line diagnostics. The new cases check
the four predicates in the first query, then disjointness, touches,
contains and crosses with the operands reversed. They include the SQL
`NULL` for `ST_Crosses(p,l)`. The generated cases use SRIDs 4326, 4258
and 4267. No previously matching predicate regressed.

The first refactor (`5edf4ae0`) preserved every recorded column in the
previous 43,416 cases. The final cleanup after `8b8300d5` preserved every
column across all 68,656 cases on each platform.

Run `just test --filter-test-case "geographic lines passing"` for the
focused SQL regressions. The [edge comparison](../scripts/geographic-edge-oracle.py)
also checked 448 fixed and 5,000 seeded relations in each direction,
plus 7,168 overlay results per platform. The [endpoint checks](../probes/geographic-endpoints/README.md)
covered line pairs and ring and polygon validity.

## Remaining differences

The 252 meridian queries in the original sample include seven additional
diagnostic columns. At `c2490167`, 66 rows on each platform differed in
one of those columns, `ST_Touches` between two lines. MySQL returned 1
and fsdb returned 0 for this pair.

```sql
SELECT ST_Touches(
  ST_GeomFromText('LINESTRING(0.5 0.500000000000001,2 0.500000000000001)', 4326),
  ST_GeomFromText('LINESTRING(0.5 0.5,3.5 0.5)', 4326)
);
```

The [short GRS 1980 distance](2026-12-16-geographic-linux-distances.md#remaining-differences)
also differed on macOS ARM64. The [line contact follow-up](2026-12-17-geographic-line-contacts.md)
matches all 66 diagnostic rows and returns zero for that distance on
both ARM64 platforms.
