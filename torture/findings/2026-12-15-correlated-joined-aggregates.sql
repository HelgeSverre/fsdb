-- Run in an empty utf8mb4 schema. Connection and table text must preserve accents.
CREATE TABLE owners (
    id INT PRIMARY KEY, tenant INT, tag VARCHAR(12) COLLATE utf8mb4_unicode_ci
);
CREATE TABLE charges (
    id INT PRIMARY KEY, tenant INT, tag VARCHAR(12) COLLATE utf8mb4_unicode_ci,
    amount DECIMAL(10,2), units INT, sku INT
);
CREATE TABLE prices (id INT PRIMARY KEY, sku INT, price INT, active INT);

INSERT INTO owners VALUES
    (1,1,'École'), (2,1,'ecole '), (3,1,NULL), (4,2,'上海'),
    (5,NULL,'École'), (6,2,'empty'), (7,1,'nulls'), (8,3,'orphan');
INSERT INTO charges VALUES
    (11,1,'ecole',4.50,2,1), (12,1,'ÉCOLE ',2.25,3,2), (13,1,'école',NULL,NULL,3),
    (14,1,NULL,-1.25,7,2), (15,2,'上海',10.00,4,1), (16,NULL,'ecole',3.50,1,2),
    (17,1,'nulls',NULL,NULL,2), (18,3,'orphan',6.25,6,4), (19,2,'上海',-2.50,2,2);
INSERT INTO prices VALUES (1,1,5,1), (2,1,6,1), (3,2,4,1), (4,3,2,0);

-- The duplicate price affects SUM. DISTINCT and COUNT each have their own NULL rules.
SELECT o.id,
       (SELECT SUM(c.amount) FROM charges c
        JOIN prices p ON c.sku=p.sku AND c.tenant=o.tenant
        WHERE c.tag<=>o.tag AND p.active=1) AS total,
       (SELECT AVG(DISTINCT c.amount) FROM charges c
        JOIN prices p ON c.sku=p.sku AND c.tenant=o.tenant
        WHERE c.tag<=>o.tag AND p.active=1) AS mean_amount,
       (SELECT COUNT(DISTINCT c.units) FROM charges c
        JOIN prices p ON c.sku=p.sku AND c.tenant=o.tenant
        WHERE c.tag<=>o.tag AND p.active=1) AS unit_counts
FROM owners o ORDER BY o.id;

-- The unmatched charge for owner 8 survives the outer join.
SELECT o.id,
       (SELECT SUM(c.amount) FROM charges c LEFT JOIN prices p ON c.sku=p.sku
        WHERE c.tenant=o.tenant AND c.tag<=>o.tag) AS total,
       (SELECT MAX(ABS(p.price)) FROM charges c LEFT JOIN prices p ON c.sku=p.sku
        WHERE c.tenant=o.tenant AND c.tag<=>o.tag) AS peak
FROM owners o WHERE o.id IN (7,8) ORDER BY o.id;

-- One conversion per comparison site across the entire statement.
SELECT o.id,
       (SELECT SUM(c.units) FROM charges c
        JOIN prices p ON c.sku=p.sku AND c.tenant=o.tenant
        WHERE c.tag<=>o.tag AND p.active=1
          AND CAST(c.units AS DECIMAL(10,2)) < '3x' AND c.units+0 > '1x') AS units
FROM owners o WHERE o.id IN (1,4) ORDER BY o.id;
SHOW WARNINGS;
