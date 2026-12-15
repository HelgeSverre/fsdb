# Geographic validity at upper tips and short edges

The [earlier contact tests](2026-12-15-geographic-rounded-contacts.md)
left 166 differences in 375 multipolygons with very short edges. The
updated `ST_IsValid` leaves 71. Of those, Fsdb rejects 68 pairs that
MySQL accepts and accepts three that MySQL rejects.

## Reproduce two opposite errors

Only the longitude of the northern triangle's far vertex changes here.
MySQL 8.4.11 returns `1` for the aligned pair and `0` for the crossing.
Fsdb used to return the opposite answers. Swapping the components,
reversing either ring and changing the SRID to 4258 or 4267 preserve
these two results.

```sql
SELECT ST_IsValid(ST_GeomFromText(
  'MULTIPOLYGON(((0 0,-1 -1,1 -1,0 0)),
                 ((0.000000001 0,0.00000001 0,-1 1,0.000000001 0)))',
  4326, 'axis-order=long-lat')) AS aligned,
       ST_IsValid(ST_GeomFromText(
  'MULTIPOLYGON(((0 0,-1 -1,1 -1,0 0)),
                 ((0.000000001 0,0.00000001 0,0 1,0.000000001 0)))',
  4326, 'axis-order=long-lat')) AS crossing;
```

## How the validator decides

- **Consecutive vertices.** A closed geographic ring needs three edges
  after counting consecutive vertices at angular precision. A triangle
  can lose its third edge while a quadrilateral with the same two nearby
  vertices still encloses an area. Fsdb keeps the original coordinates.
- **Upper endpoints.** Two different endpoints can compare equal by
  angle. When both arcs approach from below, Fsdb checks the bearings
  from both lower ends. Each arc must straddle the other to prove a
  crossing. A one-bit change in the sine or cosine of a tip can reverse
  that decision. On platforms with different rounding, Fsdb computes
  those terms at higher precision for ambiguous contacts.
- **Short edges.** Distinct vertices can have a computed inverse distance
  of zero. Fsdb checks all three distances between the arriving tip and
  the ends of a short edge. It uses the remaining long arcs to check
  crossings and turns. A computed crossing at or beyond the tip can be
  an exterior touch. Both adjacent arcs must support that conclusion,
  and the component still has to pass containment checks.

The reference points for these decisions are the MySQL
[validity implementation](https://github.com/mysql/mysql-server/blob/mysql-8.4.11/sql/gis/is_valid.cc)
and Boost.Geometry's [ring checks](https://github.com/boostorg/geometry/blob/boost-1.84.0/include/boost/geometry/algorithms/detail/is_valid/ring.hpp)
and [geographic intersection strategy](https://github.com/boostorg/geometry/blob/boost-1.84.0/include/boost/geometry/strategies/geographic/intersection.hpp).
The digest-pinned MySQL 8.4.11 server supplied the expected SQL results.

## Results

Each cell counts differences from MySQL at `de4eb310` and `426a4869`.
Each platform received the same inputs. Counts include permutations of
the same geometry. The samples deliberately concentrate on borderline
contacts and cannot estimate compatibility for application traffic.

| Sample | Inputs | macOS ARM64 | Linux ARM64 | Linux x64 |
| --- | ---: | ---: | ---: | ---: |
| Tips varied by one floating-point step | 16,560 | 3,693 → 1,639 | 3,690 → 1,472 | 3,696 → 1,478 |
| Separate sample of nearby tips | 16,200 | 3,596 → 742 | 3,563 → 630 | 3,564 → 633 |
| Original short edges | 375 | 166 → 71 | 166 → 71 | 166 → 71 |
| Random short edges | 18,400 | 6,981 → 3,075 | 6,937 → 2,985 | 6,939 → 2,987 |
| Rotated triangles and quadrilaterals | 22,400 | 7,618 → 6,271 | 7,508 → 6,144 | 7,510 → 6,146 |
| Rings with nearly equal neighbors | 3,600 | 736 → 116 | 736 → 116 | 736 → 116 |
| Other contact, polar and binary geometry samples | 49,326 | 5,793 → 5,684 | 5,686 → 5,545 | 5,686 → 5,545 |
| Original polygon probe | 7,974 | 0 → 0 | 0 → 0 | 0 → 0 |
| **Total** | **134,835** | **28,583 → 17,598** | **28,286 → 16,963** | **28,297 → 16,976** |

No prior match became a mismatch on any of the three platforms. The
[expanded polygon probe](../probes/geographic-endpoints/README.md)
also passed all 8,238 checks per platform across seeds 9176 and 9177
and SRIDs 4326, 4258 and 4267. It overlaps the original probe in the
table, so the totals exclude this rerun.

## Remaining differences

Some apparent crossings still fail before the contact check can
distinguish a touch from an overlap. Very thin rings can also change
orientation under rounding. In the first 8,000 random short-edge inputs,
swapping component order changed MySQL's answer in 109 of 4,000 pairs.
Reversing both rings while keeping the original component order changed
230 of 2,000 answers. Keep the exact WKT and order when reducing a case.

This work concerns validity. The 360 identical MySQL WKB inputs still
have two differences on macOS and one on each Linux platform. Geometry
construction in `ST_SymDifference` remains a separate gap.
