-- Run in an empty utf8mb4 schema with ngram_token_size=2 and autocommit enabled.
CREATE TABLE roots (id INT PRIMARY KEY);
CREATE TABLE owners (id INT PRIMARY KEY);
CREATE TABLE docs (
    id INT PRIMARY KEY,
    owner_id INT,
    body TEXT,
    title TEXT,
    KEY by_owner (owner_id),
    FULLTEXT KEY ft (body, title) WITH PARSER ngram
);
INSERT INTO roots VALUES (42), (43), (45), (999), (1000);
INSERT INTO owners VALUES (42), (43), (45), (999);
INSERT INTO docs VALUES
    (42, 42, '生日快乐', '祝福'),
    (43, 43, '生日快乐', '祝福'),
    (45, 45, '日本語', '祝福'),
    (142, 42, '生日快乐', NULL),
    (242, 42, '生日快乐', '祝福');
ANALYZE TABLE docs;

-- Document 43 satisfies both alternatives for owner 43.
SELECT r.id, d.id, ROUND(MATCH(d.body,d.title) AGAINST('生日' IN BOOLEAN MODE),6) AS score
FROM roots r
LEFT JOIN owners o ON o.id=r.id
LEFT JOIN docs d ON d.owner_id=o.id OR d.id=43
WHERE r.id IN (42,43,999,1000)
ORDER BY r.id,d.id;

-- Grouping moves the fallback document inside the optional owner.
SELECT r.id, d.id, ROUND(MATCH(d.body,d.title) AGAINST('生日' IN BOOLEAN MODE),6) AS score
FROM roots r
LEFT JOIN (owners o LEFT JOIN docs d ON d.owner_id=o.id OR d.id=43) ON o.id=r.id
WHERE r.id IN (42,43,999,1000)
ORDER BY r.id,d.id;

SELECT r.id,
       (SELECT COUNT(*) FROM docs d WHERE d.owner_id=r.id
        AND MATCH(d.body,d.title) AGAINST('生日' IN BOOLEAN MODE)) AS hits,
       (SELECT COUNT(d.title) FROM docs d WHERE d.owner_id=r.id
        AND MATCH(d.body,d.title) AGAINST('生日' IN BOOLEAN MODE)) AS titled,
       (SELECT COUNT(d.id) FROM docs d WHERE (d.owner_id=r.id OR d.id=43)
        AND MATCH(d.body,d.title) AGAINST('生日' IN BOOLEAN MODE)) AS with_fallback
FROM roots r ORDER BY r.id;

-- The outer key binds the owner. Only the documents have a full-text index.
SELECT r.id,
       (SELECT COUNT(*) FROM docs d CROSS JOIN owners o ON o.id=d.owner_id
        WHERE o.id=r.id AND MATCH(d.body,d.title) AGAINST('生日' IN BOOLEAN MODE)) AS exact_hits,
       (SELECT COUNT(*) FROM docs d JOIN owners o ON o.id=d.owner_id
        WHERE o.id IN (r.id,43,NULL)
          AND MATCH(d.body,d.title) AGAINST('生日' IN BOOLEAN MODE)) AS with_owner_43,
       (SELECT COUNT(*) FROM owners o LEFT JOIN docs d ON o.id=d.owner_id
        WHERE o.id BETWEEN r.id AND 45
          AND MATCH(d.body,d.title) AGAINST('生日' IN BOOLEAN MODE)) AS through_45
FROM roots r ORDER BY r.id;

-- Repeated keys distinguish a complete search from a dependent early exit.
CREATE TABLE probes (pos INT PRIMARY KEY, owner_id INT);
INSERT INTO probes VALUES (1,42), (2,42), (3,42), (4,42), (5,42);
SELECT p.pos,
       (SELECT COUNT(*) FROM docs d WHERE d.owner_id=p.owner_id
        AND MATCH(d.body,d.title) AGAINST('生日' IN BOOLEAN MODE)) AS hits,
       (SELECT d.id FROM docs d WHERE d.owner_id=p.owner_id
        AND MATCH(d.body,d.title) AGAINST('生日' IN BOOLEAN MODE) ORDER BY d.id LIMIT 1) AS first_id
FROM probes p ORDER BY p.pos;

-- The predicates below separate a rounded rank from its intermediate value.
CREATE TABLE notes (
    id INT PRIMARY KEY, body TEXT, flag INT DEFAULT 0,
    FULLTEXT (body) WITH PARSER ngram
);
INSERT INTO notes(id,body) VALUES
    (1,'生日 東京'), (2,'生日 東京'), (3,'生日 東京'), (4,'生日 東京'),
    (5,'東京 東京 東京 東京 東京');
ANALYZE TABLE notes;
SELECT id, MATCH(body) AGAINST('生日' IN BOOLEAN MODE) AS birthday,
       MATCH(body) AGAINST('東京') AS tokyo
FROM notes ORDER BY id;
UPDATE notes SET flag=1 WHERE MATCH(body) AGAINST('生日' IN BOOLEAN MODE) > 0.0093915508;
DELETE FROM notes WHERE MATCH(body) AGAINST('東京') > 0.0000000094296417;
SELECT id,flag FROM notes ORDER BY id;

-- Plan-dependent difference on MySQL 8.4.11. Inspect EXPLAIN FORMAT=TREE on MySQL.
SELECT p.pos,
       (SELECT d.id FROM docs d WHERE d.owner_id=p.owner_id
        AND MATCH(d.body,d.title) AGAINST('生日' IN BOOLEAN MODE) LIMIT 1) AS unordered_id,
       EXISTS(SELECT 1 FROM docs d WHERE d.owner_id=p.owner_id
              AND MATCH(d.body,d.title) AGAINST('生日' IN BOOLEAN MODE)) AS has_hit
FROM probes p ORDER BY p.pos;
