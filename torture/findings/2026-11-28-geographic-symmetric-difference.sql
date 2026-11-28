SET @a = ST_GeomFromText('POLYGON((1.2 -0.5,3.6 2.5,0.7 1.2,1.2 -0.5))',4326,'axis-order=long-lat');
SET @b = ST_GeomFromText('POLYGON((5.2 -0.6,4.3 2.1,2.5 1.7,5.2 -0.6))',4326,'axis-order=long-lat');
SET @ab = ST_Difference(@a,@b);
SET @ba = ST_Difference(@b,@a);

WITH results AS (
  SELECT 1 AS n, 'A minus B' AS operation, @ab AS g
  UNION ALL SELECT 2, 'B minus A', @ba
  UNION ALL SELECT 3, 'XOR A, B', ST_SymDifference(@a,@b)
  UNION ALL SELECT 4, 'XOR B, A', ST_SymDifference(@b,@a)
  UNION ALL SELECT 5, 'Union AB, BA', ST_Union(@ab,@ba)
  UNION ALL SELECT 6, 'Union BA, AB', ST_Union(@ba,@ab)
)
SELECT operation, ST_GeometryType(g) AS geometry_type, ROUND(ST_Area(g)) AS area_m2, ST_IsValid(g) AS valid
FROM results ORDER BY n;
