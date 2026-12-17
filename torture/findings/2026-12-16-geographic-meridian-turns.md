# Geographic lines beside a meridian

MySQL 8.4.11 can distinguish the two directions of a line beside a
north–south polygon edge. In this example the longitude differs from the
edge by less than 10⁻¹⁵ degrees. EPSG 4326 uses latitude first here.

```sql
SELECT ST_Intersects(l, p), ST_Touches(l, p), ST_Within(l, p), ST_Crosses(l, p)
FROM (
  SELECT ST_GeomFromText(
           'LINESTRING(62.25 2.999999999999999,63.75 2.999999999999999)', 4326
         ) AS l,
         ST_GeomFromText('POLYGON((62 3,64 3,64 5,62 5,62 3))', 4326) AS p
) AS shapes;
```

MySQL and fsdb now agree in both directions. The earlier fsdb result
was a touch in both directions.

| Latitude order | Intersects | Touches | Within | Crosses |
|---|---:|---:|---:|---:|
| 62.25 to 63.75 | 1 | 0 | 1 | 0 |
| 63.75 to 62.25 | 1 | 1 | 0 | 0 |

## How fsdb classifies the line

At this separation the computed distance to a corner can round to zero
while its bearing still places it behind the start of the segment.
Fsdb measures sides from the southern endpoint, then uses the input
direction to decide whether the line enters, follows or leaves the
polygon. When there are no turns, the position of the first point
determines the result. Winding and turn classification now share the
same bearing calculation.

This comparison covered a single segment beside a single polygon. At
the time, a chain of edges on the same longitude had to span the segment,
even if the ring started midway along the chain. Fsdb checks the edges
at both ends. If another boundary could intersect the line, fsdb uses
the general polygon test so that a narrow hole or notch can still
produce a crossing.

## Comparison with MySQL 8.4.11

The table counts queries with at least one differing predicate, from
`02406adf` to `c7c496a6`. Linux ARM64 used the [pinned MySQL image](../compose.yaml).
macOS ARM64 used a private native MySQL server. Each fsdb build was
compared with MySQL on the same platform. The sample concentrates on
very small offsets and repeats controls in both directions. It does
not estimate error rates in application queries.

| Sample | Queries per platform | Linux ARM64 | macOS ARM64 |
|---|---:|---:|---:|
| [Original ring sample](2026-12-16-geographic-ring-position.md#scope-of-the-comparison) | 7,304 | 685 → 12 | 685 → 12 |
| Fixed offsets and generated rectangles | 2,672 | 743 → 0 | 719 → 0 |
| Sloping edges in SRIDs 4326, 4258 and 4267 | 9,216 | 2,777 → 0 | 2,718 → 0 |
| Longitude offsets from 10⁻⁶ to 10⁻¹⁵ degrees | 9,600 | 1,097 → 0 | 1,046 → 0 |
| Narrow holes, notches and controls | 1,120 | 56 → 0 | 56 → 0 |
| Split edges and longer chains | 8,160 | 3,476 → 0 | 3,456 → 0 |
| Lines extending beyond both ends of the edge | 5,344 | 372 → 372 | 385 → 385 |
| **Total** | **43,416** | **9,206 → 384** | **9,065 → 397** |

The additional samples check the four columns above and the reverse
argument order for disjointness, touches, contains and crosses, including
the `NULL` result of `ST_Crosses(p,l)`. No previously agreeing predicate
value changed away from MySQL. The [earlier regressions](2026-12-16-geographic-ring-position.md#remaining-differences)
are resolved, including the 151 Linux and 154 macOS predicate values
lost in the earlier comparison. The emulated Linux x64 replay of the
original 7,304 cases also went from 685 differences to 12 against its
recorded MySQL results. The separate cleanup from `f6be2995` to
`c7c496a6` preserved every recorded column on both ARM64 platforms.

Run `just test --filter-test-case geographic` to exercise the SQL
regressions. The [edge comparison](../scripts/geographic-edge-oracle.py)
matched MySQL for 448 fixed and 5,000 seeded relations in each direction
on both ARM64 platforms. All 7,168 overlay results per platform agreed
at the probe's coordinate tolerance. The default, polygon, line-pair
and crossing [endpoint checks](../probes/geographic-endpoints/README.md)
also passed. The [7,650 point predicate cases](2026-12-16-geographic-point-predicates.md#comparison-with-mysql-8411)
were unchanged on both ARM64 platforms, including the nine known
macOS multipoint equality differences.

## Remaining differences

All remaining disagreements in the table involve lines extending
beyond both ends of the nearby edge. In the example above replace the
line with `LINESTRING(61.75 2.999999999999999,64.25 2.999999999999999)`.
MySQL returned `0, 0, 0, 0`. Fsdb returned `1, 1, 0, 0`. The
[extended line comparison](2026-12-17-geographic-line-extensions.md)
now matches this example and the other line/polygon cases in the table.

The original 252-case meridian group also records seven diagnostic
columns outside its line/polygon score. Comparing all 11 columns reduced
the number of differing rows from 80 to 66 on each platform. All 66
involve `ST_Touches` between **two lines**. For example, MySQL reports
a touch between `LINESTRING(0.5 0.500000000000001,2 0.500000000000001)`
and `LINESTRING(0.5 0.5,3.5 0.5)` in SRID 4326. Fsdb previously missed
that touch. The [line contact follow-up](2026-12-17-geographic-line-contacts.md)
matches all 11 columns for all 252 queries on both ARM64 platforms.
