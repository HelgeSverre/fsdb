# Key order, REPLACE and durable functional keys

[Issue reported in PR 114](https://github.com/HelgeSverre/fsdb/pull/114)
described a foreign-key index that appeared before a later unique key.
Here is a small example from the MySQL 8.4.11 comparison.

```sql
CREATE TABLE parent (id INT PRIMARY KEY);
CREATE TABLE child (
    id INT PRIMARY KEY,
    parent_id INT,
    n INT,
    FOREIGN KEY (parent_id) REFERENCES parent(id)
);
ALTER TABLE child ADD UNIQUE KEY un(n);
SHOW INDEX FROM child;
SHOW CREATE TABLE child;
```

MySQL lists `PRIMARY`, `un`, `parent_id`. Fsdb at `7d7c248d` listed
`parent_id` before `un`. The two SHOW commands now use the same stable
ordering. The catalog retains creation order for ties.

1. The primary key comes first.
2. Unique keys with only non-nullable parts precede nullable ones.
   Within each group full keys precede prefixes, then simple parts
   precede functional parts for keys with the same prefix status.
3. Ordinary and spatial keys follow, with functional indexes after
   plain indexes.
4. Full-text keys come last.

A prefix spanning the declared width counts as a full part. An expression
uses the nullability of its result. For example, with non-nullable
inputs, MySQL reports an empty `Null` field for `ABS(n)` and `YES` for
`LOWER(s)`. The [metadata regression](../../tests/Fsdb.Tests/InformationSchemaTests.fs)
also checks `INFORMATION_SCHEMA.STATISTICS.NULLABLE`. Use an explicit
`ORDER BY` when reading that catalog as a relation.

## Affected rows

Key order has a visible effect on an identical replacement. Run the
following statements in order.

```sql
CREATE TABLE pairs (a INT UNIQUE, b INT UNIQUE);
INSERT INTO pairs VALUES (1, NULL), (NULL, 2);
REPLACE INTO pairs VALUES (1, NULL);
REPLACE INTO pairs VALUES (NULL, 2);
```

The first replacement reports **2**. Its conflict is on the earlier
unique key. The second reports **1** because the only conflict is on
the final unique key and the row is identical. A conflicting primary
key followed by a second unique key also reports 2, even if the second
key contains NULL. Two conflicts with the same row displace it once.

Incoming foreign keys and DELETE triggers require the delete path.
An AFTER INSERT trigger still runs for an unchanged replacement.
The [executor tests](../../tests/Fsdb.Tests/ExecutorTests.fs) and
[trigger tests](../../tests/Fsdb.Tests/TriggerTests.fs) cover the
counts. The [global lock schedules](2026-12-15-global-read-commit.md)
show why a successful replacement still needs commit access.

The comparison covered six replacement forms for each of 16 table,
trigger and view configurations. It also distinguished a byte-identical
string from a case change, a trailing space and NULL. The observed
counts matched MySQL in memory and with WAL. In three additional
ordering probes MySQL accepted `UNIQUE ufx ((b + 1))`. Fsdb still
returns 1235 for that expression. Those probes cannot compare key
order. The view cases here cover single-table views.

## Durable functional keys

The metadata replay exposed a separate failure. Logging a table with
`KEY ix_year ((YEAR(dt)))` terminated the durable server because the
WAL encoder had no tag for the transform. Eight new tags cover YEAR,
MONTH, DAY, QUARTER, DAYOFYEAR, DAYOFWEEK, WEEKDAY and DATE. All
previously assigned tags keep their existing bytes.

The [persistence regression](../../tests/Fsdb.Tests/PersistenceTests.fs)
enumerates all 44 direct built-ins and checks the source column,
transform and descending direction after both WAL and snapshot reloads.
A separate server restart verified all eight lookups on a leap-day
DATETIME. After moving that row to November 2025, each old key returned
an empty result, matching MySQL. This exercise covers the supported
[DATE and DATETIME keys](2026-10-14-calendar-part-functional-index.md).
