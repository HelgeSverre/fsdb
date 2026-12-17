# Correlated equality lookups across an index change

A query can use an index that did not exist when its transaction established
a consistent snapshot. In the example below MySQL 8.4.11 reports 1412 for
the dependent lookup. The same reader can ignore that key and see the old
row. Looking only at the outer table or the first outer value misses this
distinction.

## Two connections

Run the setup in an empty test database. Use InnoDB and REPEATABLE READ.

```sql
CREATE TABLE t(id INT PRIMARY KEY, k INT, payload INT, KEY ix(k));
INSERT INTO t VALUES (1,10,100), (2,20,200), (3,NULL,100), (4,99,400);
CREATE TABLE o(pk INT PRIMARY KEY, tenant INT, owner INT, flag INT);
INSERT INTO o VALUES (1,1,10,100), (2,1,20,200), (3,1,NULL,300);

-- Reader
START TRANSACTION WITH CONSISTENT SNAPSHOT;

-- Writer, with autocommit enabled
UPDATE o SET flag=109 WHERE pk=1;
ALTER TABLE o ADD UNIQUE KEY u(owner), ALGORITHM=INPLACE;

-- Reader
SELECT t.id, (SELECT o.flag FROM o WHERE o.owner=t.k) FROM t;
SELECT (SELECT o.flag FROM o IGNORE INDEX(u) WHERE o.owner=t.k)
FROM t WHERE id=1;
ROLLBACK;
```

The first SELECT fails with 1412. The second returns 100. A prepared
statement can name `u` in a hint even while the snapshot is open.
Execution checks the selected key again for each parameter value.
The [session regressions](../../tests/Fsdb.Tests/QueryHandlerTests.fs)
also exercise a missing parent between two executions that fail.

## When the inner key matters

- With a variable parent, the first row's value cannot choose the access
  path for every subsequent probe. This includes a NULL in the first row.
- A lookup of one parent by its primary key can turn outer values into
  constants. A unique inner lookup can then open a key even in a skipped
  `IF` branch. A rejected parent row can avoid the projection altogether.
- A small table can favor a scan over a nonunique lookup. A forced key,
  a covering index or a full unique equality can still require that key.
  An existing primary lookup can also win over a newer secondary key.
- An invalid ungrouped HAVING reference raises 1054 before the inner
  read. [Column-binding tests](../../tests/Fsdb.Tests/ExecutorTests.fs)
  distinguish direct projections, aliases, stars and columns used only
  inside a projected expression.

## Reading EXPLAIN

For a two-column key `(tenant, id)`, the order of predicates need not
match the order of the values supplied to the index.

```sql
CREATE TABLE child(tenant INT NOT NULL, id INT NOT NULL, flag INT,
                   PRIMARY KEY(tenant, id));
INSERT INTO child VALUES (10,1,1), (10,2,0), (20,2,2),
                         (100,3,4), (20,4,8), (200,4,4);
EXPLAIN SELECT p.id,
    (SELECT COUNT(*) FROM child c WHERE c.id=p.id AND c.tenant=10)
FROM t p;
```

The dependent row uses `eq_ref`, key `PRIMARY`, key length 8 and references
`const,<database>.p.id`. A predicate only on `c.tenant=p.id` uses the first
four bytes and reports `ref`. The implicit primary suffix can cover the
outer `id` while the secondary key supplies `k`. Coverage describes which
columns the index can supply. Fsdb can still use the in-memory row store.

## Differential checks

The [pinned MySQL image](../compose.yaml) was MySQL 8.4.11. The baseline
was the engine at `cdb9038e`, unchanged since `364f273a`. Both final
modes exercised the Release source through `a34f3605`. Each count below is
a recorded scenario, including repeated controls across sets. A prepared
sequence counts once even when it contains several executions.

| Result or error checks | Scenarios | Baseline differences | In memory | WAL |
| --- | ---: | ---: | ---: | ---: |
| Dependent lookups across an index addition | 720 | 423 | 0 | 0 |
| NULLs, limits, hints and parent cardinality | 1,440 | 346 | 0 | 0 |
| Targeted examples and competing keys | 724 | 108 | 0 | 0 |
| Filtering, branch evaluation and clause placement | 294 | 44 | 0 | 0 |
| HAVING visibility, invalid names and projections | 334 | 129 | 0 | 0 |
| Prepared sequences, metadata and direct point reads | 274 | 64 | 0 | 0 |
| **Total** | **3,786** | **1,114** | **0** | **0** |

Separately, 1,806 ordinary correlated queries matched on row contents and
warnings before and after the changes. This comparison sorted the rows.
It does not certify ordering. The separate 30-query clause check retained
the observed order for its ORDER BY examples. The 16 differences in its
outer access and Extra fields fell to zero.

| Diagnostic comparison | Baseline differences | Final differences in both modes |
| --- | ---: | ---: |
| All plan fields, 1,806 queries | 1,788 | 518 |
| All fields except `filtered`, same queries | 1,535 | 113 |
| Access type, possible and chosen keys, lengths and references | 1,517 | 96 |
| All plan fields, 720 index-addition controls | 720 | 570 |
| All fields except `filtered`, same controls | 532 | 0 |
| [Earlier plan suite](2026-12-17-covering-scans.md), 127 queries | 39 | 35 |

The plan checks overlap. The 518 remaining differences include 405 where
only `filtered` differs. The 96 access-field differences include 42 cases
where MySQL renders a projected HAVING reference as `func` and 54 where
local references, including shadowed names, leave different scan choices.
Other differences include residual filters and ordered prefixes. These
results cover the listed shapes and table sizes. They do not establish
optimizer cost parity or a performance improvement for application traffic.
