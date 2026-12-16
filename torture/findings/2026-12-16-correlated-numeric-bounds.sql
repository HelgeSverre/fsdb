-- Run in an empty database. Each mark identifies one row in a SUM.
CREATE TABLE o (id INT PRIMARY KEY);
INSERT INTO o VALUES (1), (2);
CREATE TABLE i (
    owner INT, mark INT, k BIGINT, d DECIMAL(23,3), u BIGINT UNSIGNED,
    KEY by_k (k), KEY by_d (d), KEY by_u (u)
);
INSERT INTO i VALUES
    (1, 1, 9007199254740992, 9007199254740992, 9007199254740992),
    (1, 2, 9007199254740993, 9007199254740993, 9007199254740993),
    (1, 4, 9007199254740994, 9007199254740994, 9007199254740994),
    (2, 8, 1, 1, 1), (2, 16, 0, 0, 0),
    (2, 32, -1, -1, 18446744073709551615),
    (2, 64, -2, -2, 18446744073709551614);

SELECT o.id,
    (SELECT SUM(i.mark) FROM i WHERE i.owner = o.id
        AND i.k = '9007199254740993.00000000000001') AS integer_key,
    (SELECT SUM(i.mark) FROM i WHERE i.owner = o.id
        AND i.d = '9007199254740993.00000000000001') AS decimal_key,
    (SELECT SUM(i.mark) FROM (SELECT * FROM i LIMIT 999) i WHERE i.owner = o.id
        AND i.k + 0 = '9007199254740993') AS computed_key
FROM o ORDER BY o.id;

SELECT o.id,
    (SELECT SUM(i.mark) FROM i FORCE INDEX (by_d)
        WHERE i.owner = o.id AND i.d IN ('9007199254740993', '10')) AS indexed_decimal,
    (SELECT SUM(i.mark) FROM i IGNORE INDEX (by_d)
        WHERE i.owner = o.id AND i.d IN ('9007199254740993', '10')) AS scanned_decimal,
    (SELECT SUM(i.mark) FROM i FORCE INDEX (by_k)
        WHERE i.owner = o.id AND i.k IN ('9007199254740993.1', '10')) AS indexed_integer,
    (SELECT SUM(i.mark) FROM i IGNORE INDEX (by_k)
        WHERE i.owner = o.id AND i.k IN ('9007199254740993.1', '10')) AS scanned_integer
FROM o ORDER BY o.id;

SELECT (SELECT SUM(i.mark) FROM i
        WHERE i.owner = o.id AND i.k = '1.1x') AS n
FROM o ORDER BY o.id;
SHOW WARNINGS;

SELECT (SELECT SUM(i.mark) FROM i
        WHERE i.owner = o.id AND i.k = '1.1x') AS n
FROM o WHERE 0;
SHOW WARNINGS;

-- Compare adjacent keys with and without a stored index range.
SELECT o.id,
    (SELECT SUM(i.mark) FROM i FORCE INDEX (by_d)
        WHERE i.owner = o.id AND i.d BETWEEN '9007199254740993' AND '9007199254740994') AS indexed_decimal,
    (SELECT SUM(i.mark) FROM i IGNORE INDEX (by_d)
        WHERE i.owner = o.id AND i.d BETWEEN '9007199254740993' AND '9007199254740994') AS scanned_decimal,
    (SELECT SUM(i.mark) FROM i FORCE INDEX (by_k)
        WHERE i.owner = o.id AND i.k BETWEEN '9007199254740993.1' AND '9007199254740993.10') AS indexed_integer,
    (SELECT SUM(i.mark) FROM i IGNORE INDEX (by_k)
        WHERE i.owner = o.id AND i.k BETWEEN '9007199254740993.1' AND '9007199254740993.10') AS scanned_integer
FROM o ORDER BY o.id;

SELECT o.id,
    (SELECT SUM(i.mark) FROM i IGNORE INDEX (by_k)
        WHERE i.owner = o.id AND i.k BETWEEN '9007199254740993.00000000000001' AND '9007199254740994.01') AS inside_range,
    (SELECT SUM(i.mark) FROM i IGNORE INDEX (by_k)
        WHERE i.owner = o.id AND i.k NOT BETWEEN '9007199254740993.00000000000001' AND '9007199254740994.01') AS outside_range,
    (SELECT SUM(i.mark) FROM i FORCE INDEX (by_u)
        WHERE i.owner = o.id AND i.u NOT BETWEEN '2.9' AND '-1.3') AS reversed_range
FROM o ORDER BY o.id;

SELECT (SELECT SUM(i.mark) FROM i FORCE INDEX (by_k)
        WHERE i.owner = o.id AND i.k NOT BETWEEN '1x' AND '3.1y') AS n
FROM o ORDER BY o.id;
SHOW WARNINGS;

SELECT (SELECT SUM(i.k BETWEEN '1.1x' AND '3y') FROM i WHERE i.owner = o.id) AS n
FROM o WHERE 0;
SHOW WARNINGS;
