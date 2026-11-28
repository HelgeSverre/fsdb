WITH cases AS (
  SELECT 1 AS id, 'touch and start' AS fixture,
    ST_GeomFromText('POLYGON((4.23 -0.40,3.63 2.50,0.73 1.20,4.23 -0.40))',4326,'axis-order=long-lat') AS a,
    ST_GeomFromText('POLYGON((5.23 -0.65,4.33 2.10,2.53 1.70,5.23 -0.65))',4326,'axis-order=long-lat') AS b
  UNION ALL SELECT 2, 'rounded quadrilaterals',
    ST_GeomFromText('POLYGON((1.233 -0.500,4.233 -0.400,3.633 2.500,0.733 1.200,1.233 -0.500))',4326,'axis-order=long-lat'),
    ST_GeomFromText('POLYGON((2.633 0.800,5.233 -0.650,4.333 2.100,2.533 1.700,2.633 0.800))',4326,'axis-order=long-lat')
  UNION ALL SELECT 3, 'near-tangent lobes',
    ST_GeomFromText('POLYGON((1.23267894 -0.49950635,4.23267894 -0.39950635,3.63267894 2.50049365,0.73267894 1.20049365,1.23267894 -0.49950635))',4326,'axis-order=long-lat'),
    ST_GeomFromText('POLYGON((2.63267894 0.80049365,5.23267894 -0.64950635,4.33267894 2.10049365,2.53267894 1.70049365,2.63267894 0.80049365))',4326,'axis-order=long-lat')
), pieces AS (
  SELECT id, fixture, a, b, ST_Difference(a,b) AS ab, ST_Difference(b,a) AS ba FROM cases
), results AS (
  SELECT id, fixture, 1 AS n, 'A minus B' AS operation, ab AS g FROM pieces
  UNION ALL SELECT id, fixture, 2, 'B minus A', ba FROM pieces
  UNION ALL SELECT id, fixture, 3, 'XOR A, B', ST_SymDifference(a,b) FROM pieces
  UNION ALL SELECT id, fixture, 4, 'XOR B, A', ST_SymDifference(b,a) FROM pieces
  UNION ALL SELECT id, fixture, 5, 'Union AB, BA', ST_Union(ab,ba) FROM pieces
  UNION ALL SELECT id, fixture, 6, 'Union BA, AB', ST_Union(ba,ab) FROM pieces
)
SELECT fixture, operation, ST_GeometryType(g) AS geometry_type, ROUND(ST_Area(g)) AS area_m2, ST_IsValid(g) AS valid
FROM results ORDER BY id, n;
