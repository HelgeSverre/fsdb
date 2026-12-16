# Geographic predicates for point collections and line endpoints

Wrapping a point in a geometry collection used to raise error 1235
when testing it against a geographic line or polygon. The query below
now returns `1, 1, 0` on fsdb and MySQL 8.4.11. The point sits on
[the equatorial edge of a hole](2026-12-16-geographic-ring-position.md).

```sql
SELECT ST_Intersects(q, p), ST_Touches(q, p), ST_Within(q, p)
FROM (
  SELECT ST_GeomFromText('GEOMETRYCOLLECTION(POINT(0 2))', 4326) AS q,
         ST_GeomFromText(
           'POLYGON((-3 0,-3 4,1 4,1 0,-3 0),(-2 1,0 1,0 3,-2 3,-2 1))',
           4326
         ) AS p
) AS shapes;
```

The geographic predicates now read nested points and multipoints in
input order and skip empty members. A collection made entirely of empty
members follows the empty-input rules. Any line or polygon member prevents
the point-only conversion. Mixed collections still have separate rules
for [equality and overlays](2026-11-25-geographic-point-overlays.md).

## Why order matters

The middle longitude below compares equal to both neighbours at MySQL's
angular precision. The two neighbours compare unequal to each other.
The collection keeps the first representative and drops both neighbours.
The literal multipoint keeps its original members. Both MySQL builds
and fsdb return `1, 0`.

```sql
SELECT ST_Within(c, p), ST_Within(m, p)
FROM (
  SELECT ST_GeomFromText(
           'GEOMETRYCOLLECTION(POINT(0 2.00000000000001),MULTIPOINT((0 2),(0 2.00000000000002)))',
           4326
         ) AS c,
         ST_GeomFromText('MULTIPOINT((0 2.00000000000001),(0 2),(0 2.00000000000002))', 4326) AS m,
         ST_GeomFromText('POINT(0 2)', 4326) AS p
) AS shapes;
```

## Endpoints of a directed line

The first line extends east and the second extends west. Even at this
small offset, only the first line touches the point. Both engines return
`1, 0`.

```sql
SELECT ST_Touches(q, a), ST_Touches(q, b)
FROM (
  SELECT ST_GeomFromText('POINT(0 124.00000000000001)', 4326) AS q,
         ST_GeomFromText('LINESTRING(0 124,1 128)', 4326) AS a,
         ST_GeomFromText('LINESTRING(0 124,1 120)', 4326) AS b
) AS shapes;
```

The winding calculation selects the edge before comparing its endpoints
with the query point. Once a line has contact, an odd count of matching
endpoints makes the point part of the boundary. Two lines meeting at the
same endpoint contribute two matches, so their shared endpoint lies in
the interior of the multiline. Turn and overlay calculations still test
segment alignment from both ends.

## Comparison with MySQL 8.4.11

Each case tests both operand orders for `ST_Intersects`, `ST_Disjoint`,
`ST_Touches`, `ST_Within`, `ST_Contains`, `ST_Crosses`, `ST_Overlaps`
and `ST_Equals`. The table counts cases with any difference, including
errors and SQL `NULL`. Each group uses the build immediately preceding
the relevant fix as its baseline. The last column in each comparison
uses `39594e4b`.

| Sample | Cases per platform | Baseline | Linux ARM64 | macOS ARM64 |
|---|---:|---|---:|---:|
| 49 point sets, four input forms and six other geometries | 1,176 | `cd1cac94` | 882 → 0 | 882 → 0 |
| Nested, duplicate and empty members | 84 | `cd1cac94` | 66 → 0 | 66 → 0 |
| Near-equal chains in all six orders | 990 | `cd1cac94` | 864 → 0 | 867 → 9 |
| Six line shapes around four endpoints | 1,584 | `fd43a170` | 504 → 0 | 504 → 0 |
| 150 generated segments, both directions and 12 points, seed 512859 | 3,600 | `fd43a170` | 1,074 → 0 | 1,076 → 0 |
| Adjacent floating-point longitudes near ten meridians | 216 | `adfbff33` | 60 → 0 | 60 → 0 |

The [pinned Linux server](../compose.yaml) and fsdb agree on all
7,650 cases. On macOS the nine remaining differences are confined to
both directions of `ST_Equals` on near-equal multipoint chains. For
example, the query below returns 1 on Linux MySQL and fsdb and 0 on
native macOS MySQL. See the [ordered membership checks](2026-11-25-geographic-point-overlays.md#point-set-predicates).

```sql
SELECT ST_Equals(
  ST_GeomFromText('MULTIPOINT((0 2.00000000000002),(0 2.00000000000001),(0 2))', 4326),
  ST_GeomFromText('MULTIPOINT((0 2),(0 2.00000000000002))', 4326)
);
```

Replaying the [7,304 ring and line cases](2026-12-16-geographic-ring-position.md#scope-of-the-comparison)
on both ARM64 platforms preserved every scored predicate. The separate
diagnostic columns in the 252-case meridian group include point/line
tests. Comparing all 11 columns reduced differing rows from 149 to 80
on each platform. Run `just test --filter-test-case geographic` for the
focused SQL regressions.
