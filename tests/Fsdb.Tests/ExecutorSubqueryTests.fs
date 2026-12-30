module Fsdb.Tests.ExecutorSubqueryTests

open Expecto
open Fsdb.Ast
open Fsdb.Value
open Fsdb.Storage
open Fsdb.Functions
open Fsdb.Executor

let private run = TestSupport.Sql.execute
let private runDefault = TestSupport.Sql.executeDefault
let private newStore () = create ()

let private offsetTables () =
    let store = newStore ()
    let execute sql = TestSupport.Sql.expectOk (runDefault store sql) sql
    execute "CREATE TABLE parent(id INT PRIMARY KEY,k INT)"
    execute "CREATE TABLE child(id INT PRIMARY KEY,k INT,n INT,active INT,KEY by_key(k),KEY by_key_n(k,n))"
    execute "INSERT INTO parent VALUES(0,0),(1,1),(2,2),(3,3),(4,2),(5,NULL)"
    execute "INSERT INTO child VALUES(10,1,1,1),(20,2,2,1),(21,2,2,0),(30,3,1,1),(31,3,2,1),(32,3,3,1),(40,NULL,1,0),(41,NULL,2,1)"
    store

let private filteredOffsetTables () =
    let store = offsetTables ()
    let children =
        [ 100..399 ]
        |> List.map (fun id -> $"({id},2,{id},{1 - id % 2})")
        |> String.concat ","
    let insert = "INSERT INTO child VALUES " + children
    TestSupport.Sql.expectOk (runDefault store insert) insert
    store

let private offsetQuery projection hint clause =
    $"SELECT p.id,EXISTS(SELECT {projection} FROM child c {hint} WHERE c.k=p.k {clause}) AS hit FROM parent p ORDER BY p.id"

let private expectOffsetHits store sql matchingIds =
    let rows =
        [ 0..5 ]
        |> List.map (fun id -> [ Some(string id); Some(if List.contains id matchingIds then "1" else "0") ])
    Expect.equal (runDefault store sql) (ResultSet([ "id"; "hit" ], rows)) sql

let private decimalPrices () =
    let store = newStore ()
    let execute sql = TestSupport.Sql.expectOk (runDefault store sql) sql
    execute "CREATE TABLE prices(k DECIMAL(23,5) PRIMARY KEY,n INT)"
    execute "INSERT INTO prices VALUES(9007199254740993.00004,1),(9007199254740994,2),(9007199254740994.00001,3)"
    store, execute, "9007199254740993.00004e0"

let private seedOrderedTenantEvents store =
    for sql in
        [ "CREATE TABLE digit(d INT PRIMARY KEY)"
          "INSERT INTO digit VALUES (0),(1),(2),(3),(4),(5),(6),(7),(8),(9)"
          "CREATE TABLE requests(id INT PRIMARY KEY, tenant INT, cutoff INT)"
          "INSERT INTO requests VALUES (1,1,94),(2,2,44),(3,3,100),(4,NULL,100)"
          "CREATE TABLE events(id INT PRIMARY KEY, tenant INT, state INT, stamp INT, KEY recent(tenant,state,stamp DESC,id))"
          "INSERT INTO events SELECT t.d*100+x.d*10+y.d,t.d,1,x.d*10+y.d FROM digit t CROSS JOIN digit x CROSS JOIN digit y" ] do
        TestSupport.Sql.expectOk (runDefault store sql) sql

let tests =
    testList
        "correlated subqueries"
        [ testCase "correlated top-N streams the ordered index through renamed derived columns"
          <| fun _ ->
              let store = newStore ()
              for sql in
                  [ "CREATE TABLE digit(n INT PRIMARY KEY)"
                    "INSERT INTO digit VALUES(0),(1),(2),(3),(4),(5),(6),(7),(8),(9)"
                    "CREATE TABLE requests(id INT PRIMARY KEY,k INT)"
                    "INSERT INTO requests SELECT n,n FROM digit"
                    "CREATE TABLE events(id INT PRIMARY KEY,k INT,stamp INT,visible INT,KEY recent(k,stamp DESC,id))"
                    "INSERT INTO events SELECT a.n*100+b.n*10+c.n,a.n,b.n*10+c.n,c.n%3 FROM digit a CROSS JOIN digit b CROSS JOIN digit c" ] do
                  runDefault store sql |> fun result -> TestSupport.Sql.expectOk result sql

              let query hint =
                  "SELECT o.id,(SELECT d.event_id FROM (SELECT e.id event_id,e.k tenant,e.stamp tick FROM events e "
                  + hint + " WHERE e.visible>0) d WHERE d.tenant=k ORDER BY d.tick DESC,d.event_id LIMIT 1 OFFSET 1) AS chosen "
                  + "FROM requests o ORDER BY o.id"
              let result, examined = withExaminedRows (fun () -> runDefault store (query ""))
              let expected = [ for id in 0..9 -> [ Some(string id); Some(string (id * 100 + 97)) ] ]
              Expect.equal result (ResultSet([ "id"; "chosen" ], expected)) "inner filter applies before offset"
              Expect.equal (runDefault store (query "IGNORE INDEX (recent)")) result "the scan agrees"
              Expect.isLessThan examined 100L "the physical suffix streams through the projection"
              let plan = runDefault store ("EXPLAIN " + query "") |> TestSupport.Sql.explainRows
              let access = plan |> List.find (fun row -> row.Table = Some "e")
              Expect.equal (access.SelectType, access.AccessType, access.Key, access.Reference)
                  (Some "DEPENDENT SUBQUERY", Some "ref", Some "recent", Some "fsdb.o.k") "the plan binds the bare outer key"
              match runDefault store ("EXPLAIN ANALYZE " + query "") with
              | ResultSet(_, rows) ->
                  let analyzed = rows |> List.choose (List.tryHead >> Option.flatten) |> String.concat "\n"
                  Expect.stringContains analyzed "Ordered index lookup on e using recent (actual rows=3.00 loops=10)" "the physical reads include rejected rows"
                  Expect.isFalse (analyzed.Contains "ALL on e") "execution never materialized the source"
              | other -> failtestf "expected an analyzed plan, got %A" other

          testCase "correlated top-N seeks a computed signed integer prefix"
          <| fun _ ->
              let store = newStore ()
              seedOrderedTenantEvents store

              let query predicate hint =
                  "SELECT o.id,(SELECT e.id FROM events e " + hint
                  + " WHERE " + predicate + " AND e.state=1 AND e.stamp<=o.cutoff "
                  + "ORDER BY e.stamp DESC,e.id LIMIT 1 OFFSET 1) AS chosen FROM requests o ORDER BY o.id"
              let computed = query "e.tenant=o.tenant+1"
              let expected = [ [ Some "1"; Some "293" ]; [ Some "2"; Some "343" ]; [ Some "3"; Some "498" ]; [ Some "4"; None ] ]
              let result, rows = withExaminedRows (fun () -> runDefault store (computed ""))
              Expect.equal result (ResultSet([ "id"; "chosen" ], expected)) "the ordered slice matches MySQL"
              Expect.equal (runDefault store (computed "IGNORE INDEX (recent)")) result "the scan agrees"
              let plan = runDefault store ("EXPLAIN " + computed "") |> TestSupport.Sql.explainRows
              let access = plan |> List.find (fun row -> row.Table = Some "e")
              Expect.equal (access.AccessType, access.Key, access.Reference)
                  (Some "ref", Some "recent", Some "func,const") "the plan reports an expression key"
              Expect.isLessThan rows 30L "only a short part of each matching index slice is read"

              for sql in
                  [ "INSERT INTO requests VALUES (5,2147483647,100),(6,-2147483648,100)"
                    "INSERT INTO events VALUES (1000,NULL,1,96),(1001,NULL,1,97),(1002,-2147483647,1,96),(1003,-2147483647,1,97)" ] do
                  TestSupport.Sql.expectOk (runDefault store sql) sql

              let expected = expected @ [ [ Some "5"; None ]; [ Some "6"; Some "1002" ] ]
              Expect.equal (runDefault store (computed "")) (ResultSet([ "id"; "chosen" ], expected))
                  "the expression uses BIGINT arithmetic at the INT boundary"
              let nullSafe = query "e.tenant<=>(2+o.tenant-1)" ""
              let expectedNullSafe = expected |> List.updateAt 3 [ Some "4"; Some "1000" ]
              Expect.equal (runDefault store nullSafe) (ResultSet([ "id"; "chosen" ], expectedNullSafe))
                  "a NULL-safe computed equality reads matching NULL keys"

          testCase "correlated top-N seeks a shifted signed integer suffix"
          <| fun _ ->
              let store = newStore ()
              seedOrderedTenantEvents store

              let query predicate hint =
                  "SELECT o.id,(SELECT e.id FROM events e " + hint
                  + " WHERE e.tenant=o.tenant AND e.state=1 AND " + predicate
                  + " ORDER BY e.stamp DESC,e.id LIMIT 1 OFFSET 1) AS chosen FROM requests o ORDER BY o.id"
              let check expected predicate =
                  let result, rows = withExaminedRows (fun () -> runDefault store (query predicate ""))
                  Expect.equal result (ResultSet([ "id"; "chosen" ], expected)) "the ordered slice matches MySQL"
                  Expect.equal (runDefault store (query predicate "IGNORE INDEX (recent)")) result "the scan agrees"
                  Expect.isLessThan rows 30L "the lookup starts at the translated range boundary"

              let expected = [ [ Some "1"; Some "192" ]; [ Some "2"; Some "242" ]; [ Some "3"; Some "398" ]; [ Some "4"; None ] ]
              for predicate in
                  [ "e.stamp+1<=o.cutoff"
                    "o.cutoff-1>=e.stamp+0"
                    "100-e.stamp>=101-o.cutoff"
                    "e.stamp-1 BETWEEN -1 AND o.cutoff-2" ] do
                  check expected predicate

              let plan = runDefault store ("EXPLAIN " + query "e.stamp+1<=o.cutoff" "") |> TestSupport.Sql.explainRows
              let access = plan |> List.find (fun row -> row.Table = Some "e")
              Expect.equal (access.AccessType, access.Key, access.Reference)
                  (Some "ref", Some "recent", Some "fsdb.o.tenant,const") "the shifted range keeps the equality prefix"

              for sql in
                  [ "TRUNCATE TABLE requests"
                    "ALTER TABLE requests MODIFY cutoff BIGINT"
                    "INSERT INTO requests VALUES (1,1,9223372036854775807),(2,1,-9223372036854775808),(3,1,NULL)"
                    "INSERT INTO events VALUES (1000,1,1,NULL)" ] do
                  TestSupport.Sql.expectOk (runDefault store sql) sql

              check [ [ Some "1"; Some "198" ]; [ Some "2"; None ]; [ Some "3"; None ] ] "e.stamp-1<o.cutoff"
              check [ [ Some "1"; None ]; [ Some "2"; Some "198" ]; [ Some "3"; None ] ] "e.stamp+1>o.cutoff"
              match runDefault store (query "e.stamp+9223372036854775807<=o.cutoff" "") with
              | Err(1690, _) -> ()
              | result -> failtestf "expected signed overflow from the original predicate, got %A" result

          testCase "correlated top-N seeks on a leading signed integer range"
          <| fun _ ->
              let store = newStore ()
              seedOrderedTenantEvents store
              TestSupport.Sql.expectOk (runDefault store "ALTER TABLE events ADD KEY edge(stamp DESC,id)") "leading index"
              TestSupport.Sql.expectOk (runDefault store "INSERT INTO requests VALUES (5,1,NULL)") "nullable outer bound"

              let query predicate hint =
                  "SELECT o.id,(SELECT e.id FROM events e " + hint
                  + " WHERE " + predicate + " ORDER BY e.stamp DESC,e.id LIMIT 1 OFFSET 1) AS chosen FROM requests o ORDER BY o.id"
              let check predicate expected =
                  let result, rows = withExaminedRows (fun () -> runDefault store (query predicate ""))
                  let expected =
                      (expected |> List.mapi (fun index id -> [ Some(string (index + 1)); Some(string id) ]))
                      @ [ [ Some "5"; None ] ]
                  Expect.equal result (ResultSet([ "id"; "chosen" ], expected)) "the slice matches pinned MySQL"
                  Expect.equal (runDefault store (query predicate "IGNORE INDEX (edge)")) result "the scan agrees"
                  Expect.isLessThan rows 30L "each loop seeks directly to the cutoff"
              check "e.stamp<=o.cutoff" [ 194; 144; 199; 199 ]
              check "e.stamp+1<=o.cutoff" [ 193; 143; 199; 199 ]
              check "e.stamp BETWEEN o.cutoff-9 AND o.cutoff" [ 194; 144; 199; 199 ]
              match runDefault store ("EXPLAIN ANALYZE " + query "e.stamp<=o.cutoff" "") with
              | ResultSet(_, rows) ->
                  let analyzed = rows |> List.choose (List.tryHead >> Option.flatten) |> String.concat "\n"
                  Expect.stringContains analyzed "Ordered index lookup on e using edge" "the observed lookup uses the leading key"
              | other -> failtestf "expected an analyzed plan, got %A" other

          testCase "correlated top-N keeps index order with an unindexed equality filter"
          <| fun _ ->
              let store = newStore ()
              for sql in
                  [ "CREATE TABLE requests(id INT PRIMARY KEY, cutoff INT)"
                    "INSERT INTO requests VALUES (1,0),(2,NULL)"
                    "CREATE TABLE events(id INT PRIMARY KEY, stamp BIGINT, state INT, KEY edge(stamp DESC,id))"
                    "INSERT INTO events VALUES (1,-9223372036854775808,1),(2,10,1),(3,9,0),(4,8,1),(5,7,1)" ] do
                  TestSupport.Sql.expectOk (runDefault store sql) sql

              let query hint outer =
                  "SELECT o.id,(SELECT e.id FROM events e " + hint
                  + " WHERE e.state=1 AND o.cutoff<=e.stamp-1 ORDER BY e.stamp DESC,e.id LIMIT 1 OFFSET 1) AS chosen "
                  + "FROM requests o " + outer
              let expected = ResultSet([ "id"; "chosen" ], [ [ Some "1"; Some "4" ] ])
              Expect.equal (runDefault store (query "" "WHERE o.id=1")) expected "ordered access reaches LIMIT before the overflowing row"
              Expect.equal (runDefault store (query "FORCE INDEX (edge)" "WHERE o.id=1")) expected "the forced ordered read agrees"
              Expect.equal (runDefault store (query "" "ORDER BY o.id"))
                  (ResultSet([ "id"; "chosen" ], [ [ Some "1"; Some "4" ]; [ Some "2"; None ] ])) "each request keeps its own cutoff"
              TestSupport.Sql.expectError 1690 (runDefault store (query "IGNORE INDEX (edge)" "WHERE o.id=1"))
                  "an unordered read still evaluates the overflowing row"

              let filler = [ 100..199 ] |> List.map (fun id -> $"({id},{id},0)") |> String.concat ","
              TestSupport.Sql.expectOk (runDefault store ("INSERT INTO events VALUES " + filler)) "make the equality selective"
              let result, rows = withExaminedRows (fun () -> runDefault store (query "" "WHERE o.id=1"))
              Expect.equal result expected "the sparse candidates keep the index order"
              Expect.isLessThan rows 30L "the sparse lookup avoids reading the leading nonmatches"
              let ascending = (query "" "WHERE o.id=1").Replace("e.stamp DESC,e.id", "e.stamp,e.id DESC")
              TestSupport.Sql.expectError 1690 (runDefault store ascending) "backward traversal encounters the overflowing row first"
              TestSupport.Sql.expectOk (runDefault store "UPDATE events SET state=0 WHERE id=1") "put the overflowing row outside the equality bucket"
              let lateGuard = ascending.Replace("e.state=1 AND o.cutoff<=e.stamp-1", "o.cutoff<=e.stamp-1 AND e.state=1")
              Expect.equal (runDefault store lateGuard) expected "MySQL can apply an exact equality before another integer comparison"

          testCase "correlated top-N seeks exact decimal keys before applying its limit"
          <| fun _ ->
              let store = newStore ()
              for sql in
                  [ "CREATE TABLE digit(d INT PRIMARY KEY)"
                    "INSERT INTO digit VALUES(0),(1),(2),(3),(4),(5),(6),(7),(8),(9)"
                    "CREATE TABLE requests(id INT PRIMARY KEY,k DECIMAL(24,3),cutoff INT)"
                    "INSERT INTO requests VALUES(1,9007199254740992.010,19),(2,9007199254740992.020,19),(3,NULL,19),(4,9007199254740992.011,19)"
                    "CREATE TABLE events(id INT PRIMARY KEY,k DECIMAL(23,2),stamp INT,amount DECIMAL(9,2),KEY recent(k,stamp DESC,id))"
                    "INSERT INTO events SELECT t.d*100+x.d*10+y.d,CASE t.d WHEN 0 THEN 9007199254740992.01 WHEN 1 THEN 9007199254740992.02 WHEN 2 THEN NULL ELSE t.d END,x.d*10+y.d,y.d/10 FROM digit t CROSS JOIN digit x CROSS JOIN digit y" ] do
                  match runDefault store sql with
                  | Affected _ -> ()
                  | other -> failtestf "%s: %A" sql other

              let lateral hint =
                  "SELECT o.id,q.id,q.stamp FROM requests o LEFT JOIN LATERAL (SELECT e.id,e.stamp FROM events e "
                  + hint + " WHERE e.k<=>o.k AND e.stamp<=o.cutoff AND e.amount>=0.20 "
                  + "ORDER BY e.stamp DESC,e.id LIMIT 2 OFFSET 1) q ON TRUE ORDER BY o.id,q.stamp DESC,q.id"
              let expected =
                  [ [ 1; 18; 18 ]; [ 1; 17; 17 ]; [ 2; 118; 18 ]; [ 2; 117; 17 ]; [ 3; 218; 18 ]; [ 3; 217; 17 ] ]
                  |> List.map (List.map (string >> Some))
                  |> fun rows -> rows @ [ [ Some "4"; None; None ] ]
              let indexed, examined = withExaminedRows (fun () -> runDefault store (lateral ""))
              Expect.equal indexed (ResultSet([ "id"; "id"; "stamp" ], expected)) "MySQL results above the DOUBLE precision boundary"
              Expect.equal (runDefault store (lateral "IGNORE INDEX (recent)")) indexed "scan results agree"
              Expect.isLessThan examined 100L "exact prefix hits and a fractional miss avoid full scans"

              let scalar =
                  "SELECT o.id,(SELECT e.id FROM events e WHERE e.k<=>o.k AND e.stamp<=o.cutoff AND e.amount>=0.20 "
                  + "ORDER BY e.stamp DESC,e.id LIMIT 1 OFFSET 1) FROM requests o ORDER BY o.id"
              let access =
                  runDefault store ("EXPLAIN " + scalar)
                  |> TestSupport.Sql.explainRows
                  |> List.find (fun row -> row.Table = Some "e")
              Expect.equal (access.SelectType, access.AccessType) (Some "DEPENDENT SUBQUERY", Some "ref") "dependent prefix lookup"
              Expect.equal (access.Key, access.KeyLength, access.Reference) (Some "recent", Some "12", Some "fsdb.o.k") "packed DECIMAL prefix metadata"

          testCase "correlated top-N seeks temporal keys without rounding the outer bounds"
          <| fun _ ->
              let store = newStore ()
              for sql in
                  [ "CREATE TABLE digit(n INT PRIMARY KEY)"
                    "INSERT INTO digit VALUES(0),(1),(2),(3),(4),(5),(6),(7),(8),(9)"
                    "CREATE TABLE requests(id INT PRIMARY KEY,d DATE,dt DATETIME(6),clock TIME(6),cutoff TIME(6))"
                    "INSERT INTO requests VALUES (1,'2026-11-02','2026-11-02 00:00:00','01:00:00.12','00:00:09.550500'),"
                    + "(2,NULL,NULL,NULL,'00:00:09.550500'),(3,'2026-11-03','2026-11-03 00:00:00.000001','02:00:00.120001','00:00:08.100001'),"
                    + "(4,'2026-11-08','2026-11-08 00:00:00','-12:00:00.12','00:00:00.850001'),"
                    + "(5,'2026-12-01','2026-12-01 00:00:00','23:00:00.12','00:00:09.550500')"
                    "CREATE TABLE events(id INT PRIMARY KEY, day_key DATE, civil_key DATETIME(2), clock_key TIME(2), stamp TIME(2), visible INT,"
                    + " KEY by_day(day_key,stamp DESC,id), KEY by_civil(civil_key,stamp DESC,id), KEY by_clock(clock_key,stamp DESC,id))"
                    "INSERT INTO events SELECT g.n*100+x.n*10+y.n, IF(g.n=0,NULL,DATE_ADD('2026-11-01',INTERVAL g.n DAY)),"
                    + " IF(g.n=0,NULL,DATE_ADD('2026-11-01',INTERVAL g.n DAY)),"
                    + " CASE g.n WHEN 0 THEN NULL WHEN 7 THEN '-12:00:00.12' ELSE SEC_TO_TIME(g.n*3600+0.12) END,"
                    + " SEC_TO_TIME((x.n*10+y.n)/10), MOD(y.n,3) FROM digit g CROSS JOIN digit x CROSS JOIN digit y" ] do
                  runDefault store sql |> fun result -> TestSupport.Sql.expectOk result sql

              for column, index, comparison, outerColumn, keyLength, expected in
                  [ "day_key", "by_day", "<=>", "d", "4", [ Some 194; Some 94; Some 278; Some 707; None ]
                    "civil_key", "by_civil", "<=>", "dt", "7", [ Some 194; Some 94; None; Some 707; None ]
                    "clock_key", "by_clock", "<=>", "clock", "5", [ Some 194; Some 94; None; Some 707; None ]
                    "day_key", "by_day", "<=>", "dt", "4", [ Some 194; Some 94; None; Some 707; None ]
                    "civil_key", "by_civil", "<=>", "d", "7", [ Some 194; Some 94; Some 278; Some 707; None ]
                    "day_key", "by_day", "=", "d", "4", [ Some 194; None; Some 278; Some 707; None ] ] do
                  let query hint =
                      $"SELECT r.id,(SELECT e.id FROM events e {hint} WHERE e.{column}{comparison}r.{outerColumn} "
                      + "AND e.stamp<=r.cutoff AND e.visible>0 ORDER BY e.stamp DESC,e.id LIMIT 1 OFFSET 1) AS chosen FROM requests r ORDER BY r.id"
                  let rows = expected |> List.mapi (fun index chosen -> [ Some(string (index + 1)); Option.map string chosen ])
                  let indexed, examined = withExaminedRows (fun () -> runDefault store (query $"FORCE INDEX ({index})"))
                  let scanned = runDefault store (query "IGNORE INDEX (by_day,by_civil,by_clock)")
                  Expect.equal indexed (ResultSet([ "id"; "chosen" ], rows)) "MySQL rows with fractional misses and cutoffs"
                  Expect.equal scanned indexed "ignoring the indexes gives the same rows"
                  Expect.isLessThan examined 50L "the range seek and residual stop before scanning each key group"
                  let access =
                      runDefault store ("EXPLAIN " + query $"FORCE INDEX ({index})")
                      |> TestSupport.Sql.explainRows
                      |> List.find (fun row -> row.Table = Some "e")
                  Expect.equal (access.SelectType, access.AccessType, access.Key, access.KeyLength, access.Reference)
                      (Some "DEPENDENT SUBQUERY", Some "ref", Some index, Some keyLength, Some $"fsdb.r.{outerColumn}")
                      "the inner ref lookup describes the temporal prefix"

          testCase "correlated top-N streams a composite index slice before applying its limit"
          <| fun _ ->
              let store = newStore ()
              for setup in
                  [ "CREATE TABLE digit(d INT PRIMARY KEY)"
                    "INSERT INTO digit VALUES(0),(1),(2),(3),(4),(5),(6),(7),(8),(9)"
                    "CREATE TABLE outer_row(id INT PRIMARY KEY,tenant BIGINT UNSIGNED,cutoff INT NOT NULL)"
                    "INSERT INTO outer_row VALUES(1,1,95),(2,2,105),(3,3,140),(4,1,95),(5,NULL,95),(6,99,95)"
                    "CREATE TABLE evt(id INT PRIMARY KEY,tenant BIGINT UNSIGNED,state INT,stamp INT,visible INT,KEY recent(tenant,state,stamp DESC,id ASC))"
                    "INSERT INTO evt SELECT t.d*1000+h.d*100+x.d*10+y.d,t.d+1,1,h.d*50+x.d*5+FLOOR(y.d/2),y.d%3 "
                    + "FROM digit t CROSS JOIN digit h CROSS JOIN digit x CROSS JOIN digit y WHERE t.d<5 AND h.d<4"
                    "INSERT INTO evt VALUES(10000,NULL,1,300,1),(10001,1,2,300,1),(10002,1,1,NULL,1)" ] do
                  match runDefault store setup with
                  | Affected _ -> ()
                  | other -> failtestf "%s: %A" setup other

              let query hint =
                  "SELECT o.id,q.id,q.stamp FROM outer_row o LEFT JOIN LATERAL (SELECT e.id,e.stamp FROM evt e " + hint
                  + " WHERE e.tenant=o.tenant AND e.state=1 AND e.stamp<=o.cutoff AND e.visible=1 "
                  + "ORDER BY e.stamp DESC,e.id LIMIT 2 OFFSET 1) q ON TRUE ORDER BY o.id,q.stamp DESC,q.id"
              let expected =
                  [ [ 1; 187; 93 ]; [ 1; 184; 92 ]; [ 2; 1207; 103 ]; [ 2; 1204; 102 ]
                    [ 3; 2277; 138 ]; [ 3; 2274; 137 ]; [ 4; 187; 93 ]; [ 4; 184; 92 ] ]
                  |> List.map (List.map (string >> Some))
                  |> fun rows -> rows @ [ [ Some "5"; None; None ]; [ Some "6"; None; None ] ]
              let indexed, examined = withExaminedRows (fun () -> runDefault store (query ""))
              Expect.equal indexed (ResultSet([ "id"; "id"; "stamp" ], expected)) "MySQL top-N after residual filtering and OFFSET"
              let scanned, scanExamined = withExaminedRows (fun () -> runDefault store (query "IGNORE INDEX (recent)"))
              Expect.equal scanned indexed "ignoring the index produces the same rows"
              Expect.isLessThan examined 100L "each invocation reads a bounded part of its index slice"
              Expect.isGreaterThan scanExamined (10L * examined) "IGNORE INDEX prevents the ordered seek"

          testCase "correlated top-N merges collation-equal index prefixes in suffix order"
          <| fun _ ->
              let store = newStore ()
              for sql in
                  [ "CREATE TABLE outer_row(id INT PRIMARY KEY,tenant VARCHAR(12) COLLATE utf8mb4_0900_ai_ci,cutoff INT)"
                    "INSERT INTO outer_row VALUES (1,'café',98),(2,'CAFE',100),(3,'別',100),(4,NULL,100),(5,'missing',100)"
                    "CREATE TABLE evt(id INT PRIMARY KEY,tenant VARCHAR(12) COLLATE utf8mb4_0900_ai_ci,state INT,stamp INT,visible INT,KEY recent(tenant,state,stamp DESC,id))"
                    "CREATE TABLE digit(d INT PRIMARY KEY)"
                    "INSERT INTO digit VALUES (0),(1),(2),(3),(4),(5),(6),(7),(8),(9)"
                    "INSERT INTO evt SELECT t.d*100+x.d*10+y.d,ELT(t.d+1,'Cafe','CAFÉ','café','別','noise','other'),1,x.d*10+y.d,MOD(y.d,3) FROM digit t CROSS JOIN digit x CROSS JOIN digit y WHERE t.d<6"
                    "INSERT INTO evt VALUES (1000,'Cafe',2,99,1),(1001,NULL,1,97,1)" ] do
                  match runDefault store sql with
                  | Affected _ -> ()
                  | other -> failtestf "%s: %A" sql other

              let query hint =
                  "SELECT o.id,q.id,q.stamp FROM outer_row o LEFT JOIN LATERAL (SELECT e.id,e.stamp FROM evt e " + hint
                  + " WHERE e.tenant=o.tenant AND e.state=1 AND e.stamp<=o.cutoff AND e.visible=1 "
                  + "ORDER BY e.stamp DESC,e.id LIMIT 2 OFFSET 1) q ON TRUE ORDER BY o.id,q.stamp DESC,q.id"
              let expected =
                  [ [ 1; 197; 97 ]; [ 1; 297; 97 ]; [ 2; 197; 97 ]; [ 2; 297; 97 ]; [ 3; 394; 94 ]; [ 3; 391; 91 ] ]
                  |> List.map (List.map (string >> Some))
                  |> fun rows -> rows @ [ [ Some "4"; None; None ]; [ Some "5"; None; None ] ]
              let indexed, examined = withExaminedRows (fun () -> runDefault store (query ""))
              let scanned, scanExamined = withExaminedRows (fun () -> runDefault store (query "IGNORE INDEX (recent)"))
              Expect.equal indexed (ResultSet([ "id"; "id"; "stamp" ], expected)) "MySQL merges equal spellings before applying OFFSET"
              Expect.equal scanned indexed "ignoring the index returns the same rows"
              Expect.isLessThan examined 100L "the query streams the merged suffixes"
              Expect.isGreaterThan scanExamined (10L * examined) "the unrestricted scan visits the full input"

              let reverse =
                  "SELECT o.id,(SELECT e.id FROM evt e WHERE o.tenant=e.tenant AND e.state=1 AND e.stamp<=o.cutoff AND e.visible=1 "
                  + "ORDER BY e.stamp,e.id DESC LIMIT 1 OFFSET 1) AS chosen FROM outer_row o ORDER BY o.id"
              let reverseRows =
                  [ [ Some "1"; Some "101" ]; [ Some "2"; Some "101" ]; [ Some "3"; Some "304" ]; [ Some "4"; None ]; [ Some "5"; None ] ]
              let scalar, scalarExamined = withExaminedRows (fun () -> runDefault store reverse)
              Expect.equal scalar (ResultSet([ "id"; "chosen" ], reverseRows)) "the scalar subquery merges descending index traversal"
              Expect.isLessThan scalarExamined 100L "reverse traversal stops at its offset and limit"

              let planLines query =
                  match runDefault store ("EXPLAIN ANALYZE " + query) with
                  | ResultSet([ "EXPLAIN" ], rows) -> rows |> List.choose (List.tryHead >> Option.flatten)
                  | other -> failtestf "expected an analyzed plan, got %A" other

              for sql in [ query ""; reverse ] do
                  let plan = planLines sql |> String.concat "\n"
                  Expect.stringContains plan "Ordered index lookup on e using recent" "the correlated block reports its observed index"
                  Expect.stringContains plan "loops=4" "the index opened only for the four non-NULL outer keys"
                  Expect.stringContains plan "other access loops=1" "the NULL-key invocation used the fallback path"

              let mixed =
                  "SELECT o.id,"
                  + "(SELECT e.id FROM evt e WHERE e.tenant=o.tenant AND e.state=1 ORDER BY e.stamp DESC,e.id LIMIT 1),"
                  + "(SELECT e.id FROM evt e IGNORE INDEX (recent) WHERE e.tenant=o.tenant AND e.state=1 ORDER BY e.stamp DESC,e.id LIMIT 1) "
                  + "FROM outer_row o WHERE o.tenant IS NOT NULL ORDER BY o.id"
              let mixedPlan = planLines mixed
              let indexedBlocks = mixedPlan |> List.filter (fun line -> line.Contains "Ordered index lookup on e using recent")
              Expect.hasLength indexedBlocks 1 "the index observation belongs only to the block that used it"
              Expect.isTrue (mixedPlan |> List.exists (fun line -> line.Contains "ALL on e")) "the hinted sibling retains its scan"

              let staticAccess sql =
                  match runDefault store ("EXPLAIN " + sql) with
                  | ResultSet(_, rows) ->
                      rows
                      |> List.choose (function
                          | _ :: kind :: Some "e" :: _ :: access :: _ :: key :: _ :: reference :: _ ->
                              Some(kind, access, key, reference)
                          | _ -> None)
                  | other -> failtestf "expected a static plan, got %A" other

              let indexedAccess (kind: string) =
                  Some kind, Some "ref", Some "recent", Some "fsdb.o.tenant,const"

              Expect.equal (staticAccess (query "")) [ indexedAccess "DEPENDENT DERIVED" ] "the lateral plan binds the index prefix"
              Expect.equal (staticAccess reverse) [ indexedAccess "DEPENDENT SUBQUERY" ] "the scalar plan binds the same index prefix"
              Expect.containsAll (staticAccess mixed)
                  [ indexedAccess "DEPENDENT SUBQUERY"; Some "DEPENDENT SUBQUERY", Some "ALL", None, None ]
                  "the hinted sibling retains its scan in the static plan"
              Expect.equal (staticAccess (query "IGNORE INDEX FOR JOIN (recent)"))
                  [ Some "DEPENDENT DERIVED", Some "ALL", None, None ] "a join-scoped hint rules out the ordered lookup"

              match runDefault store ("EXPLAIN FORMAT=JSON " + query "") with
              | ResultSet([ "EXPLAIN" ], [ [ Some json ] ]) ->
                  let root = (System.Text.Json.Nodes.JsonNode.Parse json).["query_block"]
                  let child = root.["nested_loop"].[1].["table"].["materialized_from_subquery"]
                  let inner = child.["query_block"].["table"]
                  Expect.isTrue (child.["dependent"].GetValue<bool>()) "the lateral plan is a dependent source"
                  Expect.isTrue (child.["cacheable"].GetValue<bool>()) "the lateral materialization retains its cacheable flag"
                  Expect.equal (inner.["key"].GetValue<string>()) "recent" "the index is in the lateral block"
                  let references = inner.["ref"].AsArray() |> Seq.map (fun value -> value.GetValue<string>()) |> Seq.toList
                  Expect.equal references [ "fsdb.o.tenant"; "const" ] "JSON renders each key-part reference separately"
              | other -> failtestf "expected a JSON plan, got %A" other

              match runDefault store ("EXPLAIN FORMAT=TREE " + reverse) with
              | ResultSet([ "EXPLAIN" ], rows) ->
                  let plan = rows |> List.choose (List.tryHead >> Option.flatten) |> String.concat "\n"
                  Expect.stringContains plan "ref on e using recent (fsdb.o.tenant,const)" "the tree names the selected index"
              | other -> failtestf "expected a tree plan, got %A" other

              Expect.equal (runDefault store "ALTER TABLE evt ADD UNIQUE KEY preferred(tenant,state,stamp DESC,id)")
                  (Affected 0UL) "add a competing ordered index"
              Expect.equal (staticAccess reverse)
                  [ Some "DEPENDENT SUBQUERY", Some "ref", Some "preferred", Some "fsdb.o.tenant,const" ]
                  "the static plan uses storage's preferred index"
              let competing = planLines reverse |> String.concat "\n"
              Expect.stringContains competing "Ordered index lookup on e using preferred" "execution chose the same index"
              Expect.equal (runDefault store "ALTER TABLE evt DROP INDEX preferred") (Affected 0UL) "remove the competing index"

              match runDefault store "DELETE FROM outer_row" with
              | Affected _ -> ()
              | other -> failtestf "could not empty the outer source: %A" other
              Expect.equal (staticAccess (query "")) [ indexedAccess "DEPENDENT DERIVED" ] "static planning needs no outer data"
              let emptyPlan = planLines (query "") |> String.concat "\n"
              Expect.stringContains emptyPlan "rows=0 loops=1" "the root returns no rows"
              Expect.isFalse (emptyPlan.Contains "Ordered index lookup") "binding an empty lateral source does not record a lookup"

          testCase "correlated top-N explains references to materialized derived columns"
          <| fun _ ->
              let store = newStore ()
              for sql in
                  [ "CREATE TABLE owners(id INT PRIMARY KEY,tenant INT)"
                    "CREATE TABLE events(id INT PRIMARY KEY,tenant INT,state INT,stamp INT,KEY recent(tenant,state,stamp DESC,id))"
                    "INSERT INTO owners VALUES(1,1),(2,2),(3,5)"
                    "INSERT INTO events VALUES(1,1,1,2),(2,1,1,1),(3,2,1,8),(4,2,2,99)" ] do
                  match runDefault store sql with
                  | Affected _ -> ()
                  | other -> failtestf "%s: %A" sql other

              let lookup bound hint =
                  "SELECT e.id FROM events e " + hint + " WHERE e.tenant=" + bound
                  + " AND e.state=1 ORDER BY e.stamp DESC,e.id LIMIT 1"

              for from, bound, column in
                  [ "(SELECT id,tenant FROM owners LIMIT 2) o", "o.tenant", "tenant"
                    "(SELECT id,tenant+1 AS outer_key FROM owners LIMIT 2) o", "outer_key", "outer_key"
                    "(SELECT id,tenant FROM owners WHERE id=1 UNION ALL SELECT id,tenant FROM owners WHERE id=2) o", "o.tenant", "tenant"
                    "owners p JOIN LATERAL (SELECT p.id,p.tenant AS outer_key LIMIT 1) o ON TRUE", "o.outer_key", "outer_key" ] do
                  let query = lookup bound "FORCE INDEX(recent)"
                  let expected selectType =
                      [ Some selectType, Some "ref", Some "recent", Some "10", Some("o." + column + ",const") ]
                  let innerAccess sql =
                      match runDefault store ("EXPLAIN " + sql) with
                      | ResultSet(_, rows) ->
                          rows |> List.choose (function
                              | _ :: kind :: Some "e" :: _ :: access :: _ :: key :: length :: reference :: _ ->
                                  Some(kind, access, key, length, reference)
                              | _ -> None)
                      | other -> failtestf "expected a static plan, got %A" other

                  Expect.equal
                      (innerAccess ("SELECT o.id,(" + query + ") FROM " + from))
                      (expected "DEPENDENT SUBQUERY") from
                  Expect.equal
                      (innerAccess ("SELECT o.id,q.id FROM " + from + " LEFT JOIN LATERAL (" + query + ") q ON TRUE"))
                      (expected "DEPENDENT DERIVED") from
                  let ignored = lookup bound "IGNORE INDEX(recent)"
                  Expect.equal
                      (innerAccess ("SELECT o.id,(" + ignored + ") FROM " + from))
                      [ Some "DEPENDENT SUBQUERY", Some "ALL", None, None, None ] from
                  Expect.equal
                      (innerAccess ("SELECT o.id,q.id FROM " + from + " LEFT JOIN LATERAL (" + ignored + ") q ON TRUE"))
                      [ Some "DEPENDENT DERIVED", Some "ALL", None, None, None ] from

          testCase "EXPLAIN resolves materialized CTEs in correlated scopes"
          <| fun _ ->
              let store = newStore ()
              for sql in
                  [ "CREATE TABLE owners(id INT PRIMARY KEY,tenant INT)"
                    "CREATE TABLE events(id INT PRIMARY KEY,tenant INT,state INT,stamp INT,KEY recent(tenant,state,stamp DESC,id))"
                    "INSERT INTO owners VALUES(1,1),(2,2),(3,5)"
                    "INSERT INTO events VALUES(1,1,1,2),(2,1,1,1),(3,2,1,8),(4,2,2,99)" ] do
                  match runDefault store sql with
                  | Affected _ -> ()
                  | other -> failtestf "%s: %A" sql other

              let withNamed = "WITH o(id,k) AS (SELECT id,tenant FROM owners ORDER BY id LIMIT 2) "
              let lookup = "SELECT e.id FROM events e FORCE INDEX(recent) WHERE e.tenant=p.k AND e.state=1 ORDER BY e.stamp DESC,e.id LIMIT 1"
              let scalar = "SELECT p.id,(" + lookup + ") FROM o p"
              let lateral = "SELECT p.id,q.id FROM o p LEFT JOIN LATERAL (" + lookup + ") q ON TRUE"
              let chained = "WITH a AS (SELECT id,tenant FROM owners LIMIT 2),o AS (SELECT id,tenant AS k FROM a LIMIT 2) "
              for sql, kind in
                  [ withNamed + scalar, "DEPENDENT SUBQUERY"
                    withNamed + lateral, "DEPENDENT DERIVED"
                    chained + scalar, "DEPENDENT SUBQUERY" ] do
                  match runDefault store ("EXPLAIN " + sql) with
                  | ResultSet(_, rows) ->
                      let access = rows |> List.choose (function
                          | _ :: subType :: Some "e" :: _ :: access :: _ :: key :: length :: reference :: _ ->
                              Some(subType, access, key, length, reference)
                          | _ -> None)
                      Expect.equal access [ Some kind, Some "ref", Some "recent", Some "10", Some "p.k,const" ] sql
                      let owners = rows |> List.filter (fun row -> row.[1] = Some "DERIVED" && row.[2] = Some "owners")
                      Expect.hasLength owners 1 "explain the CTE definition once"
                  | other -> failtestf "expected a static CTE plan, got %A" other

              match runDefault store ("EXPLAIN ANALYZE " + withNamed + scalar) with
              | ResultSet(_, rows) ->
                  let plan = rows |> List.choose (List.tryHead >> Option.flatten) |> String.concat "\n"
                  Expect.stringContains plan "Ordered index lookup on e using recent" "the original CTE execution is observed"
                  Expect.stringContains plan "loops=2" "both CTE rows open the lookup"
              | other -> failtestf "expected an analyzed CTE plan, got %A" other

              match runDefault store ("EXPLAIN " + withNamed + "SELECT p.id,q.id FROM o p JOIN o q ON TRUE") with
              | ResultSet(_, rows) ->
                  let sources = rows |> List.filter (fun row -> row.[1] = Some "PRIMARY")
                  Expect.equal (sources |> List.map (fun row -> row.[2])) [ Some "<derived2>"; Some "<derived2>" ]
                      "both references point to one materialization block"
                  Expect.hasLength (rows |> List.filter (fun row -> row.[1] = Some "DERIVED")) 1 "emit the body once"
              | other -> failtestf "expected a CTE reuse plan, got %A" other

              let unionBody = withNamed + "SELECT id FROM o UNION ALL SELECT id FROM o"
              for sql, sharedBlock in
                  [ unionBody, "<derived2>"
                    "SELECT u.id FROM (" + unionBody + ") u", "<derived3>"
                    "WITH a AS (" + unionBody + ") SELECT id FROM a", "<derived3>"
                    "SELECT p.id,q.id FROM owners p JOIN LATERAL (" + unionBody + ") q ON TRUE", "<derived3>" ] do
                  match runDefault store ("EXPLAIN " + sql) with
                  | ResultSet(_, rows) ->
                      let users = rows |> List.filter (fun row -> row.[2] = Some sharedBlock)
                      Expect.hasLength users 2 "both UNION branches reference the shared CTE"
                      let definition = rows |> List.filter (fun row -> row.[1] = Some "DERIVED" && row.[2] = Some "owners")
                      Expect.hasLength definition 1 "emit the definition once across the UNION"
                  | other -> failtestf "expected a UNION plan for %s, got %A" sql other

              match runDefault store ("EXPLAIN " + withNamed + scalar + " UNION ALL " + scalar) with
              | ResultSet(_, rows) ->
                  let references = rows |> List.choose (function
                      | _ :: Some "DEPENDENT SUBQUERY" :: Some "e" :: _ :: Some "ref" :: _ :: Some "recent" :: _ :: reference :: _ -> reference
                      | _ -> None)
                  Expect.equal references [ "p.k,const"; "p.k,const" ] "both branches bind the declared CTE column"
              | other -> failtestf "expected correlated lookups in the UNION plan, got %A" other

              match runDefault store ("EXPLAIN FORMAT=JSON " + withNamed + "SELECT p.id FROM o p UNION ALL SELECT q.id FROM o q") with
              | ResultSet(_, [ [ Some json ] ]) ->
                  let root = System.Text.Json.Nodes.JsonNode.Parse json
                  let branches = root.["query_block"].["union_result"].["query_specifications"].AsArray()
                  let materialization (index: int) =
                      branches.[index].["query_block"].["table"].["materialized_from_subquery"]
                  Expect.equal ((materialization 0).["query_block"].["select_id"].GetValue<int>()) 2 "the first reference describes the CTE"
                  Expect.equal ((materialization 1).["sharing_temporary_table_with"].["select_id"].GetValue<int>()) 2
                      "the second JSON branch links to the same CTE"
              | other -> failtestf "expected JSON for the shared UNION materialization, got %A" other

          testCase "correlated top-N seeks nullable equality prefixes"
          <| fun _ ->
              let store = newStore ()
              for sql in
                  [ "CREATE TABLE outer_row(id INT PRIMARY KEY,tenant INT,tag VARCHAR(12) COLLATE utf8mb4_0900_ai_ci,cutoff INT)"
                    "INSERT INTO outer_row VALUES (1,1,'café',98),(2,NULL,'CAFE',100),(3,1,NULL,100),(4,NULL,NULL,100),(5,9,'missing',100)"
                    "CREATE TABLE evt(id INT PRIMARY KEY,tenant INT,tag VARCHAR(12) COLLATE utf8mb4_0900_ai_ci,state INT,stamp INT,visible INT,KEY recent(tenant,tag,state,stamp DESC,id))"
                    "CREATE TABLE digit(d INT PRIMARY KEY)"
                    "INSERT INTO digit VALUES (0),(1),(2),(3),(4),(5),(6),(7),(8),(9)"
                    "INSERT INTO evt SELECT t.d*100+n.d*10+x.d,IF(t.d<4,NULL,1),ELT(MOD(t.d,4)+1,'Cafe','CAFÉ','café',NULL),NULL,n.d*10+x.d,MOD(x.d,3) FROM digit t CROSS JOIN digit n CROSS JOIN digit x WHERE t.d<8"
                    "INSERT INTO evt VALUES (1000,1,'Cafe',1,100,1),(1001,NULL,NULL,1,100,1),(1002,NULL,NULL,NULL,NULL,1)" ] do
                  match runDefault store sql with
                  | Affected _ -> ()
                  | other -> failtestf "%s: %A" sql other

              let query hint =
                  "SELECT o.id,q.id,q.stamp FROM outer_row o LEFT JOIN LATERAL (SELECT e.id,e.stamp FROM evt e " + hint
                  + " WHERE e.tenant <=> o.tenant AND e.tag <=> o.tag AND e.state IS NULL AND e.stamp<=o.cutoff AND e.visible=1 "
                  + "ORDER BY e.stamp DESC,e.id LIMIT 2 OFFSET 1) q ON TRUE ORDER BY o.id,q.stamp DESC,q.id"
              let expected =
                  [ [ 1; 597; 97 ]; [ 1; 697; 97 ]; [ 2; 197; 97 ]; [ 2; 297; 97 ]
                    [ 3; 794; 94 ]; [ 3; 791; 91 ]; [ 4; 394; 94 ]; [ 4; 391; 91 ] ]
                  |> List.map (List.map (string >> Some))
                  |> fun rows -> rows @ [ [ Some "5"; None; None ] ]
              let indexed, examined = withExaminedRows (fun () -> runDefault store (query ""))
              let scanned, scanExamined = withExaminedRows (fun () -> runDefault store (query "IGNORE INDEX (recent)"))
              Expect.equal indexed (ResultSet([ "id"; "id"; "stamp" ], expected)) "MySQL chooses rows after filtering and offset"
              Expect.equal scanned indexed "scan and ordered paths agree"
              Expect.isLessThan examined 100L "the lookup stops after a few candidates per outer row"
              Expect.isGreaterThan scanExamined (10L * examined) "ignoring the index reads the larger input"

              match runDefault store ("EXPLAIN ANALYZE " + query "") with
              | ResultSet(_, rows) ->
                  let plan = rows |> List.choose (List.tryHead >> Option.flatten) |> String.concat "\n"
                  Expect.stringContains plan "Ordered index lookup on e using recent" "the nullable key prefix is used"
                  Expect.stringContains plan "loops=5" "all outer keys open the ordered lookup"
              | other -> failtestf "expected an analyzed plan, got %A" other

          testCase "correlated top-N seeks collation-equivalent constant text prefixes"
          <| fun _ ->
              let store = newStore ()
              for setup in
                  [ "CREATE TABLE digit(d INT PRIMARY KEY)"
                    "INSERT INTO digit VALUES (0),(1),(2),(3),(4),(5),(6),(7),(8),(9)"
                    "CREATE TABLE owners(id INT PRIMARY KEY, tenant INT, cutoff INT NOT NULL)"
                    "INSERT INTO owners VALUES (1,1,98),(2,2,91),(3,NULL,100),(4,9,100)"
                    "CREATE TABLE events(id INT PRIMARY KEY, tenant INT, state VARCHAR(12) COLLATE utf8mb4_0900_ai_ci, stamp INT, visible INT, KEY recent(tenant,state,stamp DESC,id))"
                    "INSERT INTO events SELECT t.d*100+n.d*10+x.d, IF(t.d<4,1,2), ELT(t.d+1,'Active','ÁCTIVE','active','archived','active','archived'), n.d*10+x.d, MOD(x.d,3) FROM digit t CROSS JOIN digit n CROSS JOIN digit x WHERE t.d<6" ] do
                  match runDefault store setup with
                  | Affected _ -> ()
                  | other -> failtestf "%s: %A" setup other

              let query hint state =
                  "SELECT o.id,q.id,q.stamp FROM owners o LEFT JOIN LATERAL (SELECT e.id,e.stamp FROM events e " + hint
                  + " WHERE e.tenant=o.tenant AND " + state + " AND e.stamp<=o.cutoff AND e.visible=1 "
                  + "ORDER BY e.stamp DESC,e.id LIMIT 2 OFFSET 1) q ON TRUE ORDER BY o.id,q.stamp DESC,q.id"
              let expected =
                  [ [ 1; 197; 97 ]; [ 1; 297; 97 ]; [ 2; 487; 87 ]; [ 2; 484; 84 ] ]
                  |> List.map (List.map (string >> Some))
                  |> fun rows -> rows @ [ [ Some "3"; None; None ]; [ Some "4"; None; None ] ]

              for predicate in [ "e.state='ACTIVE'"; "'ACTIVE' <=> e.state" ] do
                  let indexed, examined = withExaminedRows (fun () -> runDefault store (query "" predicate))
                  let scanned, scanExamined = withExaminedRows (fun () -> runDefault store (query "IGNORE INDEX (recent)" predicate))
                  Expect.equal indexed (ResultSet([ "id"; "id"; "stamp" ], expected)) "MySQL merges equivalent spellings before OFFSET"
                  Expect.equal scanned indexed "the hinted scan returns the same rows"
                  Expect.isLessThan examined 100L "the pinned prefix reads only the ordered candidates"
                  Expect.isGreaterThan scanExamined (10L * examined) "ignoring the index prevents the seek"

              let differentCollation = "e.state='active' COLLATE utf8mb4_0900_as_cs"
              let fallback = runDefault store (query "" differentCollation)
              Expect.equal fallback (runDefault store (query "IGNORE INDEX (recent)" differentCollation)) "a different comparison collation uses the same predicate as the scan"
              let caseSensitiveRows =
                  [ [ 1; 294; 94 ]; [ 1; 291; 91 ]; [ 2; 487; 87 ]; [ 2; 484; 84 ] ]
                  |> List.map (List.map (string >> Some))
                  |> fun rows -> rows @ [ [ Some "3"; None; None ]; [ Some "4"; None; None ] ]
              Expect.equal fallback (ResultSet([ "id"; "id"; "stamp" ], caseSensitiveRows)) "the explicit collation distinguishes spellings"

          testCase "ORDER BY uses the next key for collation-equal text"
          <| fun _ ->
              let store = newStore ()
              for setup in
                  [ "CREATE TABLE owners (id INT PRIMARY KEY)"
                    "INSERT INTO owners VALUES (1)"
                    "CREATE TABLE events(id INT PRIMARY KEY,tenant INT,state VARCHAR(8) COLLATE utf8mb4_0900_ai_ci,KEY recent(tenant,state,id))"
                    "INSERT INTO events VALUES (1,1,'active'),(2,1,'ACTIVE'),(3,1,'áctive'),(4,1,'Active'),(5,1,'archived')" ] do
                  match runDefault store setup with
                  | Affected _ -> ()
                  | other -> failtestf "%s: %A" setup other

              let rows expected = expected |> List.map (List.map Some)
              let sorted = rows [ [ "1"; "active" ]; [ "2"; "ACTIVE" ]; [ "3"; "áctive" ] ]
              let reversed = rows [ [ "5"; "archived" ]; [ "4"; "Active" ]; [ "3"; "áctive" ] ]
              for hint in [ ""; " IGNORE INDEX(recent)" ] do
                  for order, expected in [ "state,id", sorted; "state DESC,id DESC", reversed ] do
                      let query = "SELECT id,state FROM events" + hint + " WHERE tenant=1 ORDER BY " + order + " LIMIT 3"
                      Expect.equal (runDefault store query) (ResultSet([ "id"; "state" ], expected)) query

              let lateral =
                  "SELECT q.id,q.state FROM owners o JOIN LATERAL (SELECT e.id,e.state FROM events e "
                  + "WHERE e.tenant=o.id ORDER BY e.state,e.id LIMIT 3) q ON TRUE ORDER BY q.id"
              Expect.equal (runDefault store lateral) (ResultSet([ "id"; "state" ], sorted)) "lateral top-N uses the numeric tie-breaker"

              let scalar =
                  "SELECT (SELECT e.id FROM events e WHERE e.tenant=o.id ORDER BY e.state,e.id LIMIT 1 OFFSET 1) AS chosen FROM owners o"
              Expect.equal (runDefault store scalar) (ResultSet([ "chosen" ], rows [ [ "2" ] ])) "scalar offset uses the numeric tie-breaker"
              match runDefault store ("EXPLAIN ANALYZE " + scalar) with
              | ResultSet(_, lines) ->
                  let plan = lines |> List.choose (List.tryHead >> Option.flatten) |> String.concat "\n"
                  Expect.stringContains plan "Ordered index lookup on e using recent" "the collation-equal suffix can stream"
              | other -> failtestf "expected an analyzed plan, got %A" other

              let window = "SELECT id,RANK() OVER(ORDER BY state) AS ranked,ROW_NUMBER() OVER(ORDER BY state,id) AS numbered FROM events ORDER BY id"
              let ranks = rows [ [ "1"; "1"; "1" ]; [ "2"; "1"; "2" ]; [ "3"; "1"; "3" ]; [ "4"; "1"; "4" ]; [ "5"; "5"; "5" ] ]
              Expect.equal (runDefault store window) (ResultSet([ "id"; "ranked"; "numbered" ], ranks)) "window peers share the collation rank"

              for setup in
                  [ "CREATE TABLE binary_events(id INT PRIMARY KEY,tenant INT,state VARCHAR(8) COLLATE utf8mb4_0900_bin,KEY recent(tenant,state,id))"
                    "INSERT INTO binary_events SELECT * FROM events" ] do
                  match runDefault store setup with
                  | Affected _ -> ()
                  | other -> failtestf "%s: %A" setup other
              let binary = scalar.Replace("FROM events e", "FROM binary_events e").Replace(" OFFSET 1", "")
              Expect.equal (runDefault store binary) (ResultSet([ "chosen" ], rows [ [ "2" ] ])) "the binary collation sorts uppercase first"
              match runDefault store ("EXPLAIN ANALYZE " + binary) with
              | ResultSet(_, lines) ->
                  let plan = lines |> List.choose (List.tryHead >> Option.flatten) |> String.concat "\n"
                  Expect.stringContains plan "Ordered index lookup on e using recent" "the binary suffix can stream"
              | other -> failtestf "expected an analyzed plan, got %A" other

          testCase "correlated top-N merges spelling runs at multiple sort keys"
          <| fun _ ->
              let store = newStore ()
              for sql in
                  [ "CREATE TABLE owners (id INT PRIMARY KEY,tenant VARCHAR(8) COLLATE utf8mb4_0900_ai_ci)"
                    "INSERT INTO owners VALUES (1,'café'),(2,'CAFÉ'),(3,'other')"
                    "CREATE TABLE events(id INT PRIMARY KEY,tenant VARCHAR(8) COLLATE utf8mb4_0900_ai_ci,state VARCHAR(8) COLLATE utf8mb4_0900_ai_ci,tag VARCHAR(8) COLLATE utf8mb4_0900_ai_ci,stamp INT,visible INT,KEY recent(tenant,stamp DESC,state,tag DESC,id))"
                    "INSERT INTO events VALUES (1,'café','active','Z',4,1),(2,'CAFE','Active','z',4,1),(3,'café','Active','X',4,1),(4,'CAFE','áctive','z',4,0),(5,'café','archive','z',4,1),(6,'café',NULL,'z',4,1),(7,'CAFE','active','Z',4,1),(8,'café','archive','x',5,1),(9,'CAFE','active','x',3,1),(10,'other','active','z',4,1),(11,'CAFE','active','z',5,1),(12,'CAFE','active',NULL,4,1)" ] do
                  match runDefault store sql with
                  | Affected _ -> ()
                  | other -> failtestf "%s: %A" sql other

              let source = " FROM events e WHERE e.tenant=o.tenant AND e.stamp<=4 AND e.visible=1"
              let lateral =
                  "SELECT o.id,q.id FROM owners o LEFT JOIN LATERAL (SELECT e.id" + source
                  + " ORDER BY e.stamp DESC,e.state,e.tag DESC,e.id LIMIT 4 OFFSET 2) q ON TRUE ORDER BY o.id,q.id"
              let scalar =
                  "SELECT o.id,(SELECT e.id" + source
                  + " ORDER BY e.stamp,e.state DESC,e.tag,e.id DESC LIMIT 1 OFFSET 2) AS picked FROM owners o ORDER BY o.id"
              let pairs ids =
                  [ for owner in [ "1"; "2" ] do
                        for id in ids do
                            yield [ Some owner; Some id ]
                    yield [ Some "3"; None ] ]
              for sql, expected in
                  [ lateral, ResultSet([ "id"; "id" ], pairs [ "2"; "3"; "7"; "12" ])
                    scalar, ResultSet([ "id"; "picked" ], pairs [ "12" ]) ] do
                  Expect.equal (runDefault store sql) expected "the index preserves the MySQL order through offset and residual filtering"
                  let scan = sql.Replace("FROM events e WHERE", "FROM events e IGNORE INDEX(recent) WHERE")
                  Expect.equal (runDefault store scan) expected "the hinted scan has the same result"
                  match runDefault store ("EXPLAIN ANALYZE " + sql) with
                  | ResultSet(_, lines) ->
                      let plan = lines |> List.choose (List.tryHead >> Option.flatten) |> String.concat "\n"
                      Expect.stringContains plan "Ordered index lookup on e using recent" "the multi-key suffix streams"
                  | other -> failtestf "expected an analyzed plan, got %A" other

          testCase "GROUP BY keeps collation-equal text and its following key together"
          <| fun _ ->
              let store = newStore ()
              for setup in
                  [ "CREATE TABLE events(id INT PRIMARY KEY,state VARCHAR(8) COLLATE utf8mb4_0900_ai_ci,stamp INT,KEY recent(state,stamp,id))"
                    "INSERT INTO events VALUES (1,'active',1),(2,'active',2),(3,'ACTIVE',1),(4,'Active',2),(5,'archived',1)" ] do
                  match runDefault store setup with
                  | Affected _ -> ()
                  | other -> failtestf "%s: %A" setup other

              let expected =
                  [ [ "active"; "1"; "2" ]; [ "active"; "2"; "2" ]; [ "archived"; "1"; "1" ] ]
                  |> List.map (List.map Some)
                  |> fun rows -> ResultSet([ "label"; "stamp"; "total" ], rows)
              for hint in [ ""; " IGNORE INDEX (recent)" ] do
                  let query =
                      "SELECT LOWER(e.state) AS label,e.stamp,COUNT(*) AS total FROM events e"
                      + hint + " GROUP BY e.state,e.stamp ORDER BY label,e.stamp"
                  Expect.equal (runDefault store query) expected query

          testList
              "joined correlated COUNT and EXISTS"
              [ let joinedStore () =
                    let store = newStore ()
                    runDefault store "CREATE TABLE cat (id BIGINT UNSIGNED PRIMARY KEY, name VARCHAR(10), parent_id BIGINT UNSIGNED NULL)" |> ignore
                    runDefault store "CREATE TABLE sys (id BIGINT UNSIGNED PRIMARY KEY, status VARCHAR(10) NOT NULL, created_at TIMESTAMP NULL)" |> ignore
                    runDefault store "CREATE TABLE cat_sys (id BIGINT UNSIGNED PRIMARY KEY, cat_id BIGINT UNSIGNED NULL, sys_id BIGINT UNSIGNED NOT NULL, KEY (sys_id, cat_id))" |> ignore
                    runDefault store "INSERT INTO cat VALUES (1, 'crm', NULL), (2, 'erp', NULL), (3, 'empty', NULL), (4, 'child', 1)" |> ignore
                    runDefault store "INSERT INTO sys VALUES (10, 'published', NULL), (11, 'published', NULL), (12, 'draft', NULL), (13, 'published', NULL)" |> ignore
                    runDefault store "INSERT INTO cat_sys VALUES (1, 1, 10), (2, 1, 11), (3, 1, 12), (4, 2, 12), (5, 2, 13), (6, NULL, 10), (7, 4, 13)" |> ignore
                    store

                let countSql =
                    "SELECT cat.name, (SELECT COUNT(*) FROM sys INNER JOIN cat_sys ON sys.id = cat_sys.sys_id WHERE cat.id = cat_sys.cat_id AND status = 'published') AS systems_count FROM cat"

                testCase "per-row counts cover matches, misses, NULL inner keys, and residual filters"
                <| fun _ ->
                    match runDefault (joinedStore ()) (countSql + " ORDER BY systems_count DESC, cat.id") with
                    | ResultSet([ "name"; "systems_count" ], rows) ->
                        Expect.equal
                            rows
                            [ [ Some "crm"; Some "2" ]; [ Some "erp"; Some "1" ]; [ Some "child"; Some "1" ]; [ Some "empty"; Some "0" ] ]
                            "draft systems and NULL category keys are excluded; empty categories count zero"
                    | other -> failtestf "expected joined correlated counts, got %A" other

                testCase "a NULL outer key counts zero"
                <| fun _ ->
                    match runDefault (joinedStore ()) "SELECT cat.id, (SELECT COUNT(*) FROM sys INNER JOIN cat_sys ON sys.id = cat_sys.sys_id WHERE cat.parent_id = cat_sys.cat_id) AS c FROM cat ORDER BY cat.id" with
                    | ResultSet(_, rows) ->
                        Expect.equal rows [ [ Some "1"; Some "0" ]; [ Some "2"; Some "0" ]; [ Some "3"; Some "0" ]; [ Some "4"; Some "3" ] ] "NULL never equals a category key"
                    | other -> failtestf "expected parent counts, got %A" other

                testCase "non-NULL constant COUNT uses joined keys while COUNT(NULL) stays zero"
                <| fun _ ->
                    let store = joinedStore ()
                    let expected = runDefault store (countSql + " ORDER BY cat.id")
                    for argument in [ "1"; "0"; "'x'" ] do
                        let sql = countSql.Replace("COUNT(*)", "COUNT(" + argument + ")") + " ORDER BY cat.id"
                        Expect.equal (runDefault store sql) expected ("COUNT(" + argument + ") counts every matched row")
                    let nullSql = countSql.Replace("COUNT(*)", "COUNT(NULL)") + " ORDER BY cat.id"
                    match runDefault store nullSql with
                    | ResultSet(_, rows) ->
                        Expect.equal (rows |> List.map List.last) [ Some "0"; Some "0"; Some "0"; Some "0" ] "COUNT(NULL) counts no rows"
                    | other -> failtestf "expected NULL counts, got %A" other
                    let values = [ 100 .. 299 ] |> List.map (sprintf "(%d, 'bulk', NULL)") |> String.concat ","
                    runDefault store ("INSERT INTO cat VALUES " + values) |> ignore
                    let sql = countSql.Replace("COUNT(*)", "COUNT(1)")
                    let _, examined = withExaminedRows (fun () -> runDefault store sql)
                    Expect.isLessThan examined 400L "COUNT(1) groups joined keys once instead of rescanning for outer rows"

                testCase "non-NULL physical COUNT columns use joined keys without assuming outer-join columns are present"
                <| fun _ ->
                    let store = joinedStore ()
                    let expected = runDefault store (countSql + " ORDER BY cat.id")
                    for column in [ "sys.id"; "sys.status"; "cat_sys.id"; "cat_sys.sys_id" ] do
                        let sql = countSql.Replace("COUNT(*)", "COUNT(" + column + ")") + " ORDER BY cat.id"
                        Expect.equal (runDefault store sql) expected (column + " is non-NULL in the inner join")
                    let values = [ 100 .. 299 ] |> List.map (sprintf "(%d, 'bulk', NULL)") |> String.concat ","
                    runDefault store ("INSERT INTO cat VALUES " + values) |> ignore
                    let sql = countSql.Replace("COUNT(*)", "COUNT(cat_sys.id)")
                    let _, examined = withExaminedRows (fun () -> runDefault store sql)
                    Expect.isLessThan examined 400L "COUNT of a joined primary key groups once"

                    for statement in
                        [ "CREATE TABLE count_owner(id INT PRIMARY KEY)"
                          "CREATE TABLE count_marker(id INT PRIMARY KEY)"
                          "CREATE TABLE count_item(id INT PRIMARY KEY,owner_id INT,optional INT NULL)"
                          "INSERT INTO count_owner VALUES(1),(2)"
                          "INSERT INTO count_marker VALUES(1)"
                          "INSERT INTO count_item VALUES(10,1,NULL)" ] do
                        runDefault store statement |> ignore
                    let outerJoin =
                        "SELECT o.id,(SELECT COUNT(i.id) FROM count_marker m LEFT JOIN count_item i ON i.owner_id=o.id WHERE m.id=1) c FROM count_owner o ORDER BY o.id"
                    Expect.equal
                        (runDefault store outerJoin)
                        (ResultSet([ "id"; "c" ], [ [ Some "1"; Some "1" ]; [ Some "2"; Some "0" ] ]))
                        "a padded right-side primary key does not count"
                    let rightJoin =
                        "SELECT o.id,(SELECT COUNT(i.id) FROM count_item i RIGHT JOIN count_marker m ON i.owner_id=o.id WHERE m.id=1) c FROM count_owner o ORDER BY o.id"
                    Expect.equal
                        (runDefault store rightJoin)
                        (ResultSet([ "id"; "c" ], [ [ Some "1"; Some "1" ]; [ Some "2"; Some "0" ] ]))
                        "a padded left-side primary key does not count"
                    let preserved = outerJoin.Replace("COUNT(i.id)", "COUNT(m.id)")
                    Expect.equal
                        (runDefault store preserved)
                        (ResultSet([ "id"; "c" ], [ [ Some "1"; Some "1" ]; [ Some "2"; Some "1" ] ]))
                        "the preserved marker primary key counts its row"
                    match runDefault store "SELECT COUNT(i.id),COUNT(m.id) FROM count_marker m LEFT JOIN count_item i ON i.owner_id=2" with
                    | ResultSet(_, [ [ Some "0"; Some "1" ] ]) -> ()
                    | other -> failtestf "direct aggregate must count only the preserved primary key, got %A" other
                    runDefault store "CREATE TABLE count_shadow(id INT PRIMARY KEY)" |> ignore
                    runDefault store "INSERT INTO count_shadow VALUES(1)" |> ignore
                    match runDefault store "WITH count_shadow AS (SELECT CAST(NULL AS SIGNED) id) SELECT (SELECT COUNT(s.id) FROM count_shadow s)" with
                    | ResultSet(_, [ [ Some "0" ] ]) -> ()
                    | other -> failtestf "CTE shadowing must not inherit the physical non-NULL proof, got %A" other
                    let nullable =
                        "SELECT o.id,(SELECT COUNT(i.optional) FROM count_item i WHERE i.owner_id=o.id) c FROM count_owner o ORDER BY o.id"
                    Expect.equal
                        (runDefault store nullable)
                        (ResultSet([ "id"; "c" ], [ [ Some "1"; Some "0" ]; [ Some "2"; Some "0" ] ]))
                        "a declared nullable column retains ordinary COUNT semantics"

                testCase "nullable physical COUNT columns use joined keys without counting NULL rows"
                <| fun _ ->
                    let store = joinedStore ()
                    runDefault store "UPDATE sys SET created_at='2024-01-02 03:04:05' WHERE id=10" |> ignore
                    let sql =
                        "SELECT cat.id,(SELECT COUNT(sys.created_at) FROM sys INNER JOIN cat_sys ON sys.id=cat_sys.sys_id WHERE cat.id=cat_sys.cat_id AND status='published') c FROM cat ORDER BY cat.id"
                    Expect.equal
                        (runDefault store sql)
                        (ResultSet([ "id"; "c" ], [ [ Some "1"; Some "1" ]; [ Some "2"; Some "0" ]; [ Some "3"; Some "0" ]; [ Some "4"; Some "0" ] ]))
                        "the joined count excludes NULL timestamps"
                    let values = [ 100 .. 299 ] |> List.map (sprintf "(%d, 'bulk', NULL)") |> String.concat ","
                    runDefault store ("INSERT INTO cat VALUES " + values) |> ignore
                    let _, examined = withExaminedRows (fun () -> runDefault store sql)
                    Expect.isLessThan examined 400L "the nullable count groups joined keys once"

                testCase "joined nullable COUNT HAVING reuses grouped inner keys"
                <| fun _ ->
                    let store = joinedStore ()
                    runDefault store "UPDATE sys SET created_at='2024-01-02 03:04:05' WHERE id=10" |> ignore
                    let sql =
                        "SELECT cat.id,EXISTS(SELECT 1 FROM sys JOIN cat_sys l ON sys.id=l.sys_id WHERE cat.id=l.cat_id AND status='published' HAVING COUNT(sys.created_at)=0) AS empty_count,"
                        + "EXISTS(SELECT 1 FROM sys JOIN cat_sys l ON sys.id=l.sys_id WHERE cat.id=l.cat_id AND status='published' HAVING COUNT(sys.created_at)=0 AND COUNT(*)>0) AS has_rows "
                        + "FROM cat ORDER BY cat.id"
                    Expect.equal
                        (runDefault store sql)
                        (ResultSet(
                            [ "id"; "empty_count"; "has_rows" ],
                            [ [ Some "1"; Some "0"; Some "0" ]
                              [ Some "2"; Some "1"; Some "1" ]
                              [ Some "3"; Some "1"; Some "0" ]
                              [ Some "4"; Some "1"; Some "1" ] ]))
                        "pinned MySQL 8.4.11 joined nullable count membership"
                    let groupedSql =
                        "SELECT cat.id,EXISTS(SELECT 1 FROM sys JOIN cat_sys l ON sys.id=l.sys_id WHERE cat.id=l.cat_id AND status='published' GROUP BY l.cat_id HAVING COUNT(sys.created_at)=0) AS fixed_group,"
                        + "EXISTS(SELECT 1 FROM sys JOIN cat_sys l ON sys.id=l.sys_id WHERE cat.id=l.cat_id AND status='published' GROUP BY l.cat_id HAVING COUNT(sys.created_at)=0 AND COUNT(*)>0) AS mixed_group,"
                        + "EXISTS(SELECT 1 FROM sys JOIN cat_sys l ON sys.id=l.sys_id WHERE cat.id=l.cat_id AND status='published' GROUP BY sys.id HAVING COUNT(sys.created_at)=0) AS independent_group FROM cat ORDER BY cat.id"
                    Expect.equal
                        (runDefault store groupedSql)
                        (ResultSet(
                            [ "id"; "fixed_group"; "mixed_group"; "independent_group" ],
                            [ [ Some "1"; Some "0"; Some "0"; Some "1" ]
                              [ Some "2"; Some "1"; Some "1"; Some "1" ]
                              [ Some "3"; Some "0"; Some "0"; Some "0" ]
                              [ Some "4"; Some "1"; Some "1"; Some "1" ] ]))
                        "pinned MySQL 8.4.11 fixed and independent joined groups"
                    let extra = [ 100 .. 299 ] |> List.map (sprintf "(%d, 'bulk', NULL)") |> String.concat ","
                    runDefault store ("INSERT INTO cat VALUES " + extra) |> ignore
                    let _, examined = withExaminedRows (fun () -> runDefault store sql)
                    Expect.isLessThan examined 400L "joined nullable COUNT HAVING groups inner rows once"
                    let fixedGroupSql =
                        "SELECT cat.id,EXISTS(SELECT 1 FROM sys JOIN cat_sys l ON sys.id=l.sys_id WHERE cat.id=l.cat_id AND status='published' GROUP BY l.cat_id HAVING COUNT(sys.created_at)=0) FROM cat"
                    let _, groupedExamined = withExaminedRows (fun () -> runDefault store fixedGroupSql)
                    Expect.isLessThan groupedExamined 400L "fixed joined group reuses nullable counts"

                testCase "the joined inner side is read once per statement rather than once per outer row"
                <| fun _ ->
                    let store = joinedStore ()
                    let values = [ 100 .. 299 ] |> List.map (sprintf "(%d, 'bulk', NULL)") |> String.concat ","
                    runDefault store ("INSERT INTO cat VALUES " + values) |> ignore
                    let _, examined = withExaminedRows (fun () -> runDefault store countSql)
                    Expect.isLessThan examined 400L "204 outer rows plus one pass over 4 systems and 7 links"

                testCase "two integer correlation keys share one joined inner pass"
                <| fun _ ->
                    let store = newStore ()
                    runDefault store "CREATE TABLE outer_pair (a BIGINT UNSIGNED, b BIGINT UNSIGNED)" |> ignore
                    runDefault store "CREATE TABLE inner_pair (a BIGINT UNSIGNED, b BIGINT UNSIGNED, v INT)" |> ignore
                    runDefault store "CREATE TABLE marker (id INT PRIMARY KEY)" |> ignore
                    runDefault store "INSERT INTO marker VALUES (1)" |> ignore
                    runDefault store "INSERT INTO outer_pair VALUES (1,1),(1,2),(2,1),(2,2),(NULL,1)" |> ignore
                    runDefault store "INSERT INTO inner_pair VALUES (1,1,7),(1,1,8),(1,2,9),(2,1,10),(NULL,1,11)" |> ignore
                    let sql = "SELECT o.a,o.b,(SELECT COUNT(*) FROM inner_pair i JOIN marker m ON m.id=1 WHERE i.a=o.a AND i.b=o.b) c FROM outer_pair o ORDER BY o.a IS NULL,o.a,o.b"
                    let result, examined = withExaminedRows (fun () -> runDefault store sql)
                    Expect.equal result (ResultSet([ "a"; "b"; "c" ], [ [ Some "1"; Some "1"; Some "2" ]; [ Some "1"; Some "2"; Some "1" ]; [ Some "2"; Some "1"; Some "1" ]; [ Some "2"; Some "2"; Some "0" ]; [ None; Some "1"; Some "0" ] ])) "pinned MySQL 8.4.11 rows"
                    Expect.isLessThan examined 25L "joined inner rows are grouped once by the pair"
                    Expect.equal
                        (runDefault store "SELECT o.a,o.b FROM outer_pair o WHERE EXISTS (SELECT 1 FROM inner_pair i JOIN marker m ON m.id=1 WHERE i.a=o.a AND i.b=o.b) ORDER BY o.a,o.b")
                        (ResultSet([ "a"; "b" ], [ [ Some "1"; Some "1" ]; [ Some "1"; Some "2" ]; [ Some "2"; Some "1" ] ]))
                        "EXISTS uses the same pair membership"
                    let extra = [ 100 .. 299 ] |> List.map (sprintf "(%d,1)") |> String.concat ","
                    runDefault store ("INSERT INTO outer_pair VALUES " + extra) |> ignore
                    let bulkResult, bulkExamined = withExaminedRows (fun () -> runDefault store sql)
                    match bulkResult with
                    | ResultSet(_, rows) -> Expect.equal rows.Length 205 "all outer rows remain visible"
                    | other -> failtestf "expected pair counts, got %A" other
                    Expect.isLessThan bulkExamined 250L "200 misses do not rescan the joined inner side"

                testCase "correlated equalities in inner JOIN ON share one pass"
                <| fun _ ->
                    let store = newStore ()
                    for sql in
                        [ "CREATE TABLE on_outer (a BIGINT UNSIGNED,b BIGINT UNSIGNED)"
                          "CREATE TABLE on_inner (a BIGINT UNSIGNED,b BIGINT UNSIGNED)"
                          "CREATE TABLE on_marker (id INT PRIMARY KEY)"
                          "INSERT INTO on_outer VALUES(1,1),(1,2),(2,1),(2,2),(NULL,1)"
                          "INSERT INTO on_inner VALUES(1,1),(1,1),(1,2),(2,1),(NULL,1)"
                          "INSERT INTO on_marker VALUES(1)" ] do
                        runDefault store sql |> ignore
                    let sql = "SELECT o.a,o.b,(SELECT COUNT(*) FROM on_inner i JOIN on_marker m ON m.id=1 AND i.a=o.a AND i.b=o.b) c FROM on_outer o ORDER BY o.a IS NULL,o.a,o.b"
                    let result, examined = withExaminedRows (fun () -> runDefault store sql)
                    Expect.equal result (ResultSet([ "a"; "b"; "c" ], [ [ Some "1"; Some "1"; Some "2" ]; [ Some "1"; Some "2"; Some "1" ]; [ Some "2"; Some "1"; Some "1" ]; [ Some "2"; Some "2"; Some "0" ]; [ None; Some "1"; Some "0" ] ])) "pinned MySQL 8.4.11 rows"
                    Expect.isLessThan examined 25L "the ON equality uses a statement-local pair key"
                    Expect.equal
                        (runDefault store "SELECT o.a,o.b FROM on_outer o WHERE EXISTS(SELECT 1 FROM on_inner i JOIN on_marker m ON m.id=1 AND i.a=o.a AND i.b=o.b) ORDER BY o.a,o.b")
                        (ResultSet([ "a"; "b" ], [ [ Some "1"; Some "1" ]; [ Some "1"; Some "2" ]; [ Some "2"; Some "1" ] ]))
                        "ON-correlated EXISTS membership"
                    Expect.equal
                        (runDefault store "SELECT o.a,o.b,(SELECT COUNT(*) FROM on_inner i JOIN on_marker m ON m.id=1 AND i.a=o.a WHERE i.b=o.b) c FROM on_outer o ORDER BY o.a IS NULL,o.a,o.b")
                        result
                        "WHERE and ON keys combine into one tuple"
                    Expect.equal
                        (runDefault store "SELECT o.a,o.b,(SELECT COUNT(*) FROM on_inner i LEFT JOIN on_marker m ON m.id=1 AND i.a=o.a AND i.b=o.b) c FROM on_outer o ORDER BY o.a IS NULL,o.a,o.b")
                        (ResultSet([ "a"; "b"; "c" ], [ [ Some "1"; Some "1"; Some "5" ]; [ Some "1"; Some "2"; Some "5" ]; [ Some "2"; Some "1"; Some "5" ]; [ Some "2"; Some "2"; Some "5" ]; [ None; Some "1"; Some "5" ] ]))
                        "LEFT JOIN ON correlation cannot filter preserved inner rows"
                    match runDefault store "SELECT (SELECT COUNT(*) FROM on_inner i JOIN on_marker m ON future.a=o.a JOIN on_inner future ON future.a=i.a) FROM on_outer o" with
                    | Err(1054, _) -> ()
                    | other -> failtestf "a future JOIN alias is unavailable in an earlier ON clause, got %A" other
                    let extra = [ 100 .. 299 ] |> List.map (sprintf "(%d,1)") |> String.concat ","
                    runDefault store ("INSERT INTO on_outer VALUES " + extra) |> ignore
                    let _, bulkExamined = withExaminedRows (fun () -> runDefault store sql)
                    Expect.isLessThan bulkExamined 250L "ON correlation does not rescan for 200 misses"

                testCase "EXISTS and NOT EXISTS over a join follow the same keys"
                <| fun _ ->
                    let existsSql negate =
                        sprintf
                            "SELECT name FROM cat WHERE %sEXISTS (SELECT * FROM sys INNER JOIN cat_sys ON sys.id = cat_sys.sys_id WHERE cat.id = cat_sys.cat_id AND status = 'published') ORDER BY id"
                            negate

                    match runDefault (joinedStore ()) (existsSql "") with
                    | ResultSet(_, rows) -> Expect.equal rows [ [ Some "crm" ]; [ Some "erp" ]; [ Some "child" ] ] "categories with a published system"
                    | other -> failtestf "expected EXISTS rows, got %A" other

                    match runDefault (joinedStore ()) (existsSql "NOT ") with
                    | ResultSet(_, rows) -> Expect.equal rows [ [ Some "empty" ] ] "categories without a published system"
                    | other -> failtestf "expected NOT EXISTS rows, got %A" other

                testCase "decorrelated EXISTS still validates its projected columns"
                <| fun _ ->
                    let store = joinedStore ()
                    for invalidSql in
                        [ "SELECT EXISTS (SELECT missing_column FROM sys INNER JOIN cat_sys ON sys.id = cat_sys.sys_id WHERE cat.id = cat_sys.cat_id) FROM cat"
                          "SELECT EXISTS (SELECT 1 FROM sys INNER JOIN cat_sys ON sys.id = cat_sys.sys_id WHERE cat.id = cat_sys.cat_id ORDER BY missing_column) FROM cat" ] do
                        match runDefault store invalidSql with
                        | Err(1054, _) -> ()
                        | other -> failtestf "an invalid EXISTS column must retain MySQL error 1054, got %A" other

                testCase "non-integer outer keys keep exact per-row equality"
                <| fun _ ->
                    let store = joinedStore ()
                    runDefault store "CREATE TABLE probe (k DECIMAL(5,1), s VARCHAR(5))" |> ignore
                    runDefault store "INSERT INTO probe VALUES (1.0, '1'), (1.5, '2'), (NULL, 'x')" |> ignore

                    match runDefault store "SELECT k, (SELECT COUNT(*) FROM sys INNER JOIN cat_sys ON sys.id = cat_sys.sys_id WHERE probe.k = cat_sys.cat_id) AS by_decimal, (SELECT COUNT(*) FROM sys INNER JOIN cat_sys ON sys.id = cat_sys.sys_id WHERE probe.s = cat_sys.cat_id) AS by_text FROM probe ORDER BY k IS NULL, k" with
                    | ResultSet(_, rows) ->
                        Expect.equal
                            rows
                            [ [ Some "1.0"; Some "3"; Some "3" ]; [ Some "1.5"; Some "0"; Some "2" ]; [ None; Some "0"; Some "0" ] ]
                            "decimal and string outer keys compare numerically, row by row"
                    | other -> failtestf "expected coerced correlated counts, got %A" other ]

          testCase "joined aggregates reuse exact results per correlated key"
          <| fun _ ->
              let store = newStore ()
              let execute = runDefault store
              for sql in
                  [ "CREATE TABLE owners(id INT PRIMARY KEY, tenant INT, tag VARCHAR(12) COLLATE utf8mb4_unicode_ci)"
                    "CREATE TABLE charges(id INT PRIMARY KEY,tenant INT,tag VARCHAR(12) COLLATE utf8mb4_unicode_ci,amount DECIMAL(10,2),units INT,sku INT)"
                    "CREATE TABLE prices(id INT PRIMARY KEY,sku INT,price INT,active INT)"
                    "INSERT INTO owners VALUES(1,1,'École'),(2,1,'ecole '),(3,1,NULL),(4,2,'上海'),(5,NULL,'École'),(6,2,'empty'),(7,1,'nulls'),(8,3,'orphan')"
                    "INSERT INTO charges VALUES(11,1,'ecole',4.50,2,1),(12,1,'ÉCOLE ',2.25,3,2),(13,1,'école',NULL,NULL,3),(14,1,NULL,-1.25,7,2),(15,2,'上海',10.00,4,1),(16,NULL,'ecole',3.50,1,2),(17,1,'nulls',NULL,NULL,2),(18,3,'orphan',6.25,6,4),(19,2,'上海',-2.50,2,2)"
                    "INSERT INTO prices VALUES(1,1,5,1),(2,1,6,1),(3,2,4,1),(4,3,2,0)" ] do
                  TestSupport.Sql.expectOk (execute sql) sql

              let source = "charges c JOIN prices p ON c.sku=p.sku AND c.tenant=o.tenant WHERE c.tag<=>o.tag AND p.active=1"
              let extra = [ 100 .. 299 ] |> List.map (sprintf "(%d,1,'ecole')") |> String.concat ","
              TestSupport.Sql.expectOk (execute ("INSERT INTO owners VALUES" + extra)) "repeated outer keys"
              for aggregate, first, third, fourth, seventh, absent in
                  [ "SUM(c.amount)", "11.25", Some "-1.25", "17.50", None, None
                    "AVG(DISTINCT c.amount)", "3.375000", Some "-1.250000", "3.750000", None, None
                    "MIN(units)", "2", Some "7", "2", None, None
                    "MAX(p.price)", "6", Some "4", "6", Some "4", None
                    "COUNT(DISTINCT c.units)", "2", Some "1", "2", Some "0", Some "0"
                    "SUM(c.units*p.price)", "34", Some "28", "52", None, None
                    "SUM(IF(p.price>4,c.units,NULL))", "4", None, "8", None, None ] do
                  let sql = $"SELECT (SELECT {aggregate} FROM {source}) AS a FROM owners o ORDER BY o.id"
                  let result, examined = withExaminedRows (fun () -> execute sql)
                  let expected =
                      [ Some first; Some first; third; Some fourth; absent; absent; seventh; absent ]
                      @ List.replicate 200 (Some first)
                  Expect.equal result (ResultSet([ "a" ], List.map List.singleton expected)) aggregate
                  Expect.isLessThan examined 350L (aggregate + " groups the inner rows once")

          testCase "joined correlated text and integer keys share one inner pass"
          <| fun _ ->
              let store = newStore ()
              for sql in
                  [ "CREATE TABLE owners(id INT PRIMARY KEY, tenant INT, tag VARCHAR(24) COLLATE utf8mb4_unicode_ci)"
                    "CREATE TABLE items(id INT PRIMARY KEY, tenant INT, tag VARCHAR(24) COLLATE utf8mb4_unicode_ci, payload INT, number DOUBLE)"
                    "CREATE TABLE marker(id INT PRIMARY KEY)"
                    "INSERT INTO owners VALUES(1,10,'École'),(2,10,'上海'),(3,10,NULL),(4,20,'ecole'),(5,10,'absent'),(6,NULL,'École')"
                    "INSERT INTO items VALUES(1,10,'ecole',3,4),(2,10,'ÉCOLE ',NULL,2),(3,10,'上海',5,4),(4,10,NULL,4,5),(5,20,'École',5,6),(6,NULL,'École',6,6),(7,10,'unrelated',7,6)"
                    "INSERT INTO marker VALUES(1)" ] do
                  runDefault store sql |> ignore

              let query =
                  "SELECT o.id,(SELECT COUNT(i.payload) FROM items i JOIN marker m ON m.id=1 AND i.tenant=o.tenant WHERE i.tag<=>o.tag) c,EXISTS(SELECT 1 FROM items i JOIN marker m ON m.id=1 AND i.tenant=o.tenant WHERE i.tag=o.tag) e FROM owners o ORDER BY o.id"
              let expected =
                  [ [ Some "1"; Some "1"; Some "1" ]; [ Some "2"; Some "1"; Some "1" ]
                    [ Some "3"; Some "1"; Some "0" ]; [ Some "4"; Some "1"; Some "1" ]
                    [ Some "5"; Some "0"; Some "0" ]; [ Some "6"; Some "0"; Some "0" ] ]
              Expect.equal (runDefault store query) (ResultSet([ "id"; "c"; "e" ], expected)) "MySQL folds accents, case, and padding on both sides of the text key"

              let noisy =
                  "SELECT o.id,(SELECT COUNT(*) FROM items i JOIN marker m ON m.id=1 WHERE i.tag=o.tag AND i.number<'3x') c FROM owners o WHERE o.id IN(1,4) ORDER BY o.id"
              let noisyResult, warnings = Fsdb.Diagnostics.capture (fun () -> runDefault store noisy)
              Expect.equal noisyResult (ResultSet([ "id"; "c" ], [ [ Some "1"; Some "1" ]; [ Some "4"; Some "1" ] ])) "coercive predicates preserve the correlated result"
              Expect.equal (warnings |> List.map _.Code) [ 1292 ] "falling back preserves the statement's DOUBLE conversion warning"

              let extra = [ 100 .. 299 ] |> List.map (sprintf "(%d,10,'absent')") |> String.concat ","
              runDefault store ("INSERT INTO owners VALUES " + extra) |> ignore
              let result, examined = withExaminedRows (fun () -> runDefault store query)
              match result with
              | ResultSet(_, rows) -> Expect.equal rows.Length 206 "all outer rows are returned"
              | other -> failtestf "expected correlated COUNT and EXISTS results, got %A" other
              Expect.isLessThan examined 330L "the joined inner source is grouped once per subquery"

          testCase "joined correlated decimal and unsigned keys compare exactly"
          <| fun _ ->
              let store = newStore ()
              for sql in
                  [ "CREATE TABLE numeric_outer (k DECIMAL(21,1))"
                    "CREATE TABLE numeric_inner (k BIGINT UNSIGNED)"
                    "CREATE TABLE numeric_marker (id INT PRIMARY KEY)"
                    "INSERT INTO numeric_outer VALUES (-1.0),(9007199254740992.0),(9007199254740993.0),(18446744073709551615.0)"
                    "INSERT INTO numeric_inner VALUES (9007199254740992),(9007199254740993),(18446744073709551615)"
                    "INSERT INTO numeric_marker VALUES (1)" ] do
                  runDefault store sql |> ignore
              let query =
                  "SELECT o.k,(SELECT COUNT(*) FROM numeric_inner i JOIN numeric_marker m ON m.id=1 WHERE i.k=o.k) c FROM numeric_outer o ORDER BY o.k"
              Expect.equal
                  (runDefault store query)
                  (ResultSet([ "k"; "c" ], [ [ Some "-1.0"; Some "0" ]; [ Some "9007199254740992.0"; Some "1" ]; [ Some "9007199254740993.0"; Some "1" ]; [ Some "18446744073709551615.0"; Some "1" ] ]))
                  "pinned MySQL 8.4.11 rows"
              let extra = [ 100 .. 299 ] |> List.map (sprintf "(%d.0)") |> String.concat ","
              runDefault store ("INSERT INTO numeric_outer VALUES " + extra) |> ignore
              let _, examined = withExaminedRows (fun () -> runDefault store query)
              Expect.isLessThan examined 250L "decimal outer misses share one grouped inner pass"

          testCase "joined correlated NULL-safe key tuples share one inner pass"
          <| fun _ ->
              let store = newStore ()
              for sql in
                  [ "CREATE TABLE nullsafe_join_outer (a BIGINT UNSIGNED NULL,b DECIMAL(10,1) NULL)"
                    "CREATE TABLE nullsafe_join_inner (a BIGINT UNSIGNED NULL,b DECIMAL(10,1) NULL)"
                    "CREATE TABLE nullsafe_join_marker (id INT PRIMARY KEY)"
                    "INSERT INTO nullsafe_join_outer VALUES(NULL,NULL),(1,NULL),(NULL,2.0),(1,2.0),(2,2.0)"
                    "INSERT INTO nullsafe_join_inner VALUES(NULL,NULL),(NULL,NULL),(1,NULL),(NULL,2.0),(1,2.0),(1,2.0),(2,NULL)"
                    "INSERT INTO nullsafe_join_marker VALUES(1)" ] do
                  runDefault store sql |> ignore
              let query comparison =
                  sprintf "SELECT o.a,o.b,(SELECT COUNT(*) FROM nullsafe_join_inner i JOIN nullsafe_join_marker m ON m.id=1 WHERE i.a %s o.a AND i.b <=> o.b) c FROM nullsafe_join_outer o ORDER BY o.a IS NOT NULL,o.a,o.b IS NOT NULL,o.b" comparison
              Expect.equal
                  (runDefault store (query "<=>"))
                  (ResultSet([ "a"; "b"; "c" ], [ [ None; None; Some "2" ]; [ None; Some "2.0"; Some "1" ]; [ Some "1"; None; Some "1" ]; [ Some "1"; Some "2.0"; Some "2" ]; [ Some "2"; Some "2.0"; Some "0" ] ]))
                  "two NULL-safe keys match the pinned MySQL oracle"
              Expect.equal
                  (runDefault store (query "="))
                  (ResultSet([ "a"; "b"; "c" ], [ [ None; None; Some "0" ]; [ None; Some "2.0"; Some "0" ]; [ Some "1"; None; Some "1" ]; [ Some "1"; Some "2.0"; Some "2" ]; [ Some "2"; Some "2.0"; Some "0" ] ]))
                  "ordinary equality still rejects NULL on its key"
              let extra = [ 100 .. 299 ] |> List.map (sprintf "(%d,2.0)") |> String.concat ","
              runDefault store ("INSERT INTO nullsafe_join_outer VALUES " + extra) |> ignore
              let _, examined = withExaminedRows (fun () -> runDefault store (query "<=>"))
              Expect.isLessThan examined 260L "NULL-safe misses do not rescan the inner join"

          testCase "numeric aggregate metadata retains binary numeric coercibility"
          <| fun _ ->
              Expect.equal
                  (runDefault (newStore ()) "SELECT COERCIBILITY(SUM('1')) AS s,COERCIBILITY(AVG('1')) AS a,COERCIBILITY(COUNT(*)) AS c,COLLATION(SUM('1')) AS col,CHARSET(AVG('1')) AS ch")
                  (ResultSet([ "s"; "a"; "c"; "col"; "ch" ], [ [ Some "5"; Some "5"; Some "5"; Some "binary"; Some "binary" ] ]))
                  "Metadata-only aggregate expressions retain their result domain"

          testCase "grouped aggregate inputs retain source-row evaluation order"
          <| fun _ ->
              let connection = Fsdb.Db.create () |> Fsdb.Db.connect
              let execute sql = connection.Query sql
              execute "CREATE TABLE aggregate_input(v INT)" |> ignore
              execute "INSERT INTO aggregate_input VALUES(2),(1),(2)" |> ignore
              execute "SET @n=0" |> ignore
              Expect.equal
                  (execute "SELECT v,SUM(@n:=@n+1) AS s FROM aggregate_input GROUP BY v ORDER BY v")
                  (ResultSet([ "v"; "s" ], [ [ Some "1"; Some "2" ]; [ Some "2"; Some "4" ] ]))
                  "Interleaved groups accumulate values at their source-row positions"
              Expect.equal (execute "SELECT @n") (ResultSet([ "@n" ], [ [ Some "3" ] ])) "Each input evaluates once"

              for sql, names, rows, count in
                  [ "SELECT COERCIBILITY(SUM(@n:=@n+1)) AS c FROM aggregate_input GROUP BY v ORDER BY v", [ "c" ], [ [ Some "5" ]; [ Some "5" ] ], "3"
                    "SELECT v,SUM(@n:=@n+1) AS s FROM aggregate_input GROUP BY v HAVING SUM(@n:=@n+1)>0 ORDER BY v", [ "v"; "s" ], [ [ Some "1"; Some "4" ]; [ Some "2"; Some "8" ] ], "6"
                    "SELECT SUM(@n:=@n+1) AS s FROM aggregate_input GROUP BY v ORDER BY SUM(@n:=@n+1)", [ "s" ], [ [ Some "2" ]; [ Some "4" ] ], "3"
                    "SELECT SUM(@n:=@n+1) AS s FROM aggregate_input GROUP BY v ORDER BY ABS(SUM(@n:=@n+1))", [ "s" ], [ [ Some "4" ]; [ Some "8" ] ], "6"
                    "SELECT SUM(@n:=@n+1) AS a,SUM(@n:=@n+1) AS b FROM aggregate_input GROUP BY v ORDER BY ABS(SUM(@n:=@n+1))", [ "a"; "b" ], [ [ Some "5"; Some "6" ]; [ Some "10"; Some "12" ] ], "9" ] do
                  execute "SET @n=0" |> ignore
                  Expect.equal (execute sql) (ResultSet(names, rows)) sql
                  Expect.equal (execute "SELECT @n") (ResultSet([ "@n" ], [ [ Some count ] ])) "Each aggregate occurrence retains its input values"

          testCase "aggregate families select grouping input evaluation order"
          <| fun _ ->
              let connection = Fsdb.Db.create () |> Fsdb.Db.connect
              let execute sql = connection.Query sql
              execute "CREATE TABLE group_plan(id INT PRIMARY KEY,g INT,v INT)" |> ignore
              execute "INSERT INTO group_plan VALUES(1,2,10),(2,1,20),(3,2,30)" |> ignore
              for sql, names, rows in
                  [ "SELECT g,SUM(@n:=@n+1) AS s, MIN(DISTINCT v) AS other FROM group_plan GROUP BY g ORDER BY g", [ "g"; "s"; "other" ], [ [ Some "1"; Some "2"; Some "20" ]; [ Some "2"; Some "4"; Some "10" ] ]
                    "SELECT g,SUM(@n:=@n+1) AS s, MAX(DISTINCT v) AS other FROM group_plan GROUP BY g ORDER BY g", [ "g"; "s"; "other" ], [ [ Some "1"; Some "2"; Some "20" ]; [ Some "2"; Some "4"; Some "30" ] ]
                    "SELECT g,SUM(@n:=@n+1) AS s, COUNT(DISTINCT 1) AS other FROM group_plan GROUP BY g ORDER BY g", [ "g"; "s"; "other" ], [ [ Some "1"; Some "1"; Some "1" ]; [ Some "2"; Some "5"; Some "1" ] ]
                    "SELECT g,SUM(@n:=@n+1) AS s, SUM(DISTINCT 1) AS other FROM group_plan GROUP BY g ORDER BY g", [ "g"; "s"; "other" ], [ [ Some "1"; Some "1"; Some "1" ]; [ Some "2"; Some "5"; Some "1" ] ]
                    "SELECT g,SUM(@n:=@n+1) AS s, AVG(DISTINCT 1) AS other FROM group_plan GROUP BY g ORDER BY g", [ "g"; "s"; "other" ], [ [ Some "1"; Some "1"; Some "1.0000" ]; [ Some "2"; Some "5"; Some "1.0000" ] ]
                    "SELECT g,SUM(@n:=@n+1) AS s, COUNT(DISTINCT v) AS other FROM group_plan GROUP BY g ORDER BY g", [ "g"; "s"; "other" ], [ [ Some "1"; Some "1"; Some "1" ]; [ Some "2"; Some "5"; Some "2" ] ]
                    "SELECT g,SUM(@n:=@n+1) AS s, SUM(DISTINCT v) AS other FROM group_plan GROUP BY g ORDER BY g", [ "g"; "s"; "other" ], [ [ Some "1"; Some "1"; Some "20" ]; [ Some "2"; Some "5"; Some "40" ] ]
                    "SELECT g,SUM(@n:=@n+1) AS s, AVG(DISTINCT v) AS other FROM group_plan GROUP BY g ORDER BY g", [ "g"; "s"; "other" ], [ [ Some "1"; Some "1"; Some "20.0000" ]; [ Some "2"; Some "5"; Some "20.0000" ] ]
                    "SELECT g,SUM(@n:=@n+1) AS s, MIN(v) AS other FROM group_plan GROUP BY g ORDER BY g", [ "g"; "s"; "other" ], [ [ Some "1"; Some "2"; Some "20" ]; [ Some "2"; Some "4"; Some "10" ] ]
                    "SELECT g,SUM(@n:=@n+1) AS s, MAX(v) AS other FROM group_plan GROUP BY g ORDER BY g", [ "g"; "s"; "other" ], [ [ Some "1"; Some "2"; Some "20" ]; [ Some "2"; Some "4"; Some "30" ] ]
                    "SELECT g,SUM(@n:=@n+1) AS s, GROUP_CONCAT(v) AS other FROM group_plan GROUP BY g ORDER BY g", [ "g"; "s"; "other" ], [ [ Some "1"; Some "1"; Some "20" ]; [ Some "2"; Some "5"; Some "10,30" ] ]
                    "SELECT g,SUM(@n:=@n+1) AS s, GROUP_CONCAT(DISTINCT v) AS other FROM group_plan GROUP BY g ORDER BY g", [ "g"; "s"; "other" ], [ [ Some "1"; Some "1"; Some "20" ]; [ Some "2"; Some "5"; Some "10,30" ] ]
                    "SELECT g,SUM(@n:=@n+1) AS s, JSON_ARRAYAGG(v) AS other FROM group_plan GROUP BY g ORDER BY g", [ "g"; "s"; "other" ], [ [ Some "1"; Some "1"; Some "[20]" ]; [ Some "2"; Some "5"; Some "[10, 30]" ] ]
                    "SELECT g,SUM(@n:=@n+1) AS s, JSON_OBJECTAGG(id,v) AS other FROM group_plan GROUP BY g ORDER BY g", [ "g"; "s"; "other" ], [ [ Some "1"; Some "1"; Some "{\"2\": 20}" ]; [ Some "2"; Some "5"; Some "{\"1\": 10, \"3\": 30}" ] ]
                    "SELECT g,SUM(@n:=@n+1) AS s, BIT_AND(v) AS other FROM group_plan GROUP BY g ORDER BY g", [ "g"; "s"; "other" ], [ [ Some "1"; Some "2"; Some "20" ]; [ Some "2"; Some "4"; Some "10" ] ]
                    "SELECT g,SUM(@n:=@n+1) AS s FROM group_plan GROUP BY g ORDER BY g", [ "g"; "s" ], [ [ Some "1"; Some "2" ]; [ Some "2"; Some "4" ] ]
                    "SELECT g AS x,SUM(@n:=@n+1) AS s,COUNT(DISTINCT v) AS other FROM group_plan GROUP BY g ORDER BY x DESC", [ "x"; "s"; "other" ], [ [ Some "2"; Some "3"; Some "2" ]; [ Some "1"; Some "3"; Some "1" ] ]
                    "SELECT g AS x,SUM(@n:=@n+1) AS s,COUNT(DISTINCT v) AS other FROM group_plan GROUP BY g ORDER BY g DESC,s", [ "x"; "s"; "other" ], [ [ Some "2"; Some "5"; Some "2" ]; [ Some "1"; Some "1"; Some "1" ] ] ] do
                  execute "SET @n=0" |> ignore
                  Expect.equal (execute sql) (ResultSet(names, rows)) sql
                  Expect.equal (execute "SELECT @n") (ResultSet([ "@n" ], [ [ Some "3" ] ])) "Each source row evaluates once"

          testCase "grouping input reuses only matching order prefixes"
          <| fun _ ->
              let connection = Fsdb.Db.create () |> Fsdb.Db.connect
              let execute sql = connection.Query sql
              execute "CREATE TABLE group_plan(id INT PRIMARY KEY,g INT,h INT,v INT)" |> ignore
              execute "INSERT INTO group_plan VALUES(1,2,2,10),(2,1,1,20),(3,2,1,30),(4,1,2,40)" |> ignore
              for sql, rows in
                  [ "SELECT g,h,SUM(@n:=@n+1) AS s,COUNT(DISTINCT v) AS other FROM group_plan GROUP BY g,h ORDER BY g DESC,h ASC", [ [ Some "2"; Some "1"; Some "1"; Some "1" ]; [ Some "2"; Some "2"; Some "2"; Some "1" ]; [ Some "1"; Some "1"; Some "3"; Some "1" ]; [ Some "1"; Some "2"; Some "4"; Some "1" ] ]
                    "SELECT g,h,SUM(@n:=@n+1) AS s,COUNT(DISTINCT v) AS other FROM group_plan GROUP BY g,h ORDER BY h DESC,g ASC", [ [ Some "1"; Some "2"; Some "2"; Some "1" ]; [ Some "2"; Some "2"; Some "4"; Some "1" ]; [ Some "1"; Some "1"; Some "1"; Some "1" ]; [ Some "2"; Some "1"; Some "3"; Some "1" ] ]
                    "SELECT g,h,SUM(@n:=@n+1) AS s,COUNT(DISTINCT v) AS other FROM group_plan GROUP BY g,h ORDER BY g DESC,h DESC,s", [ [ Some "2"; Some "2"; Some "4"; Some "1" ]; [ Some "2"; Some "1"; Some "3"; Some "1" ]; [ Some "1"; Some "2"; Some "2"; Some "1" ]; [ Some "1"; Some "1"; Some "1"; Some "1" ] ] ] do
                  execute "SET @n=0" |> ignore
                  Expect.equal (execute sql) (ResultSet([ "g"; "h"; "s"; "other" ], rows)) sql
                  Expect.equal (execute "SELECT @n") (ResultSet([ "@n" ], [ [ Some "4" ] ])) "Each source row evaluates once"

          testCase "ROLLUP evaluates aggregate levels only as demanded"
          <| fun _ ->
              let connection = Fsdb.Db.create () |> Fsdb.Db.connect
              let execute sql = connection.Query sql
              execute "CREATE TABLE rollup_input(id INT PRIMARY KEY,g INT,h INT)" |> ignore
              execute "INSERT INTO rollup_input VALUES(1,2,2),(2,1,1),(3,2,1),(4,1,2),(5,2,1)" |> ignore
              for sql, expected, counter in
                  [ "SELECT g,SUM(@n:=@n+1) AS s FROM rollup_input GROUP BY g WITH ROLLUP", [ [ Some "1"; Some "6" ]; [ Some "2"; Some "24" ]; [ None; Some "25" ] ], "10"
                    "SELECT g,h,SUM(@n:=@n+1) AS s FROM rollup_input GROUP BY g,h WITH ROLLUP", [ [ Some "1"; Some "1"; Some "3" ]; [ Some "1"; Some "2"; Some "6" ]; [ Some "1"; None; Some "7" ]; [ Some "2"; Some "1"; Some "21" ]; [ Some "2"; Some "2"; Some "15" ]; [ Some "2"; None; Some "33" ]; [ None; None; Some "35" ] ], "15"
                    "SELECT g,h,SUM(@n:=@n+1) AS a,SUM(@n:=@n+1) AS b FROM rollup_input GROUP BY g,h WITH ROLLUP", [ [ Some "1"; Some "1"; Some "3"; Some "6" ]; [ Some "1"; Some "2"; Some "9"; Some "12" ]; [ Some "1"; None; Some "10"; Some "16" ]; [ Some "2"; Some "1"; Some "36"; Some "42" ]; [ Some "2"; Some "2"; Some "27"; Some "30" ]; [ Some "2"; None; Some "60"; Some "69" ]; [ None; None; Some "65"; Some "80" ] ], "30"
                    "SELECT g,h,SUM(@n:=@n+1) AS s FROM rollup_input GROUP BY g,h WITH ROLLUP ORDER BY g DESC,h DESC", [ [ Some "2"; Some "2"; Some "3" ]; [ Some "2"; Some "1"; Some "15" ]; [ Some "2"; None; Some "15" ]; [ Some "1"; Some "2"; Some "12" ]; [ Some "1"; Some "1"; Some "15" ]; [ Some "1"; None; Some "25" ]; [ None; None; Some "35" ] ], "15"
                    "SELECT g,h,SUM(@n:=@n+1) AS s FROM rollup_input GROUP BY g,h WITH ROLLUP HAVING GROUPING(g,h)=0", [ [ Some "1"; Some "1"; Some "3" ]; [ Some "1"; Some "2"; Some "6" ]; [ Some "2"; Some "1"; Some "21" ]; [ Some "2"; Some "2"; Some "15" ] ], "15"
                    "SELECT g,h,SUM(@n:=@n+1) AS s FROM rollup_input GROUP BY g,h WITH ROLLUP LIMIT 1", [ [ Some "1"; Some "1"; Some "3" ] ], "3"
                    "SELECT g,h,SUM(@n:=@n+1) AS s FROM rollup_input GROUP BY g,h WITH ROLLUP LIMIT 0", [  ], "0"
                    "SELECT g,h,COUNT(DISTINCT (@n:=@n+1)) AS s FROM rollup_input GROUP BY g,h WITH ROLLUP", [ [ Some "1"; Some "1"; Some "1" ]; [ Some "1"; Some "2"; Some "1" ]; [ Some "1"; None; Some "2" ]; [ Some "2"; Some "1"; Some "2" ]; [ Some "2"; Some "2"; Some "1" ]; [ Some "2"; None; Some "3" ]; [ None; None; Some "5" ] ], "5"
                    "SELECT g,h,GROUP_CONCAT(@n:=@n+1) AS s FROM rollup_input GROUP BY g,h WITH ROLLUP", [ [ Some "1"; Some "1"; Some "1" ]; [ Some "1"; Some "2"; Some "2" ]; [ Some "1"; None; Some "1,2" ]; [ Some "2"; Some "1"; Some "3,4" ]; [ Some "2"; Some "2"; Some "5" ]; [ Some "2"; None; Some "3,4,5" ]; [ None; None; Some "1,2,3,4,5" ] ], "5"
                    "SELECT g,h,JSON_ARRAYAGG(@n:=@n+1) AS s FROM rollup_input GROUP BY g,h WITH ROLLUP", [ [ Some "1"; Some "1"; Some "[3]" ]; [ Some "1"; Some "2"; Some "[6]" ]; [ Some "1"; None; Some "[2, 5]" ]; [ Some "2"; Some "1"; Some "[9, 12]" ]; [ Some "2"; Some "2"; Some "[15]" ]; [ Some "2"; None; Some "[8, 11, 14]" ]; [ None; None; Some "[1, 4, 7, 10, 13]" ] ], "15"
                    "SELECT g,h,SUM(@n:=@n+1) AS s FROM rollup_input WHERE FALSE GROUP BY g,h WITH ROLLUP", [  ], "0"
                    "SELECT g,h,SUM(DISTINCT (@n:=@n+1)) AS s FROM rollup_input GROUP BY g,h WITH ROLLUP", [ [ Some "1"; Some "1"; Some "3" ]; [ Some "1"; Some "2"; Some "6" ]; [ Some "1"; None; Some "7" ]; [ Some "2"; Some "1"; Some "21" ]; [ Some "2"; Some "2"; Some "15" ]; [ Some "2"; None; Some "33" ]; [ None; None; Some "35" ] ], "15"
                    "SELECT g,h,MIN(@n:=@n+1) AS lo,MAX(@n:=@n+1) AS hi FROM rollup_input GROUP BY g,h WITH ROLLUP", [ [ Some "1"; Some "1"; Some "3"; Some "6" ]; [ Some "1"; Some "2"; Some "9"; Some "12" ]; [ Some "1"; None; Some "2"; Some "11" ]; [ Some "2"; Some "1"; Some "15"; Some "24" ]; [ Some "2"; Some "2"; Some "27"; Some "30" ]; [ Some "2"; None; Some "14"; Some "29" ]; [ None; None; Some "1"; Some "28" ] ], "30"
                    "SELECT g,h,SUM(@n:=@n+1) AS s,COUNT(DISTINCT (@n:=@n+1)) AS n FROM rollup_input GROUP BY g,h WITH ROLLUP", [ [ Some "1"; Some "1"; Some "3"; Some "1" ]; [ Some "1"; Some "2"; Some "7"; Some "1" ]; [ Some "1"; None; Some "8"; Some "2" ]; [ Some "2"; Some "1"; Some "26"; Some "2" ]; [ Some "2"; Some "2"; Some "19"; Some "1" ]; [ Some "2"; None; Some "42"; Some "3" ]; [ None; None; Some "45"; Some "5" ] ], "20"
                    "SELECT g,h,SUM(@n:=@n+1) AS s,GROUP_CONCAT(@n:=@n+1) AS c FROM rollup_input GROUP BY g,h WITH ROLLUP", [ [ Some "1"; Some "1"; Some "3"; Some "4" ]; [ Some "1"; Some "2"; Some "7"; Some "8" ]; [ Some "1"; None; Some "8"; Some "4,8" ]; [ Some "2"; Some "1"; Some "26"; Some "12,16" ]; [ Some "2"; Some "2"; Some "19"; Some "20" ]; [ Some "2"; None; Some "42"; Some "12,16,20" ]; [ None; None; Some "45"; Some "4,8,12,16,20" ] ], "20"
                    "SELECT g,h,SUM(@n:=@n+1) AS s FROM rollup_input GROUP BY g,h WITH ROLLUP ORDER BY g DESC,h DESC LIMIT 1", [ [ Some "2"; Some "2"; Some "3" ] ], "15"
                    "SELECT g,h,SUM(@n:=@n+1) AS s FROM rollup_input GROUP BY g,h WITH ROLLUP ORDER BY s DESC LIMIT 1", [ [ None; None; Some "35" ] ], "15"
                    "SELECT g,h,SUM(@n:=@n+1) AS s FROM rollup_input GROUP BY g,h WITH ROLLUP LIMIT 1 OFFSET 2", [ [ Some "1"; None; Some "7" ] ], "6"
                    "SELECT g,h,SUM(@n:=@n+1) AS s FROM rollup_input GROUP BY g,h WITH ROLLUP HAVING GROUPING(g,h)=3 LIMIT 1", [ [ None; None; Some "35" ] ], "15" ] do
                  execute "SET @n=0" |> ignore
                  match execute sql with
                  | ResultSet(_, rows) -> Expect.equal rows expected sql
                  | result -> failtestf "Expected ROLLUP rows, got %A" result
                  Expect.equal (execute "SELECT @n") (ResultSet([ "@n" ], [ [ Some counter ] ])) sql

          testCase "grouped projections restore returned root assignments"
          <| fun _ ->
              let connection = Fsdb.Db.create () |> Fsdb.Db.connect
              let execute sql = connection.Query sql
              execute "CREATE TABLE replay_input(v INT)" |> ignore
              execute "INSERT INTO replay_input VALUES(2),(1),(3)" |> ignore
              for sql, expected, variables in
                  [ "SELECT (@n:=@n+1) AS a,(@n:=@n+1) AS b,v FROM replay_input GROUP BY v ORDER BY IF(a=b,v,-v)", [ [ Some "9"; Some "10"; Some "3" ]; [ Some "1"; Some "2"; Some "2" ]; [ Some "5"; Some "6"; Some "1" ] ], [ Some "6"; Some "0" ]
                    "SELECT (@n:=@n+1) AS a,(@n:=@n+1) AS b,v FROM replay_input GROUP BY v ORDER BY IF(a=b,v,-v) LIMIT 1", [ [ Some "9"; Some "10"; Some "3" ] ], [ Some "10"; Some "0" ]
                    "SELECT (@n:=@n+1) AS a,(@n:=@n+1) AS b,v FROM replay_input GROUP BY v ORDER BY IF(a=b,v,-v) LIMIT 1 OFFSET 1", [ [ Some "1"; Some "2"; Some "2" ] ], [ Some "2"; Some "0" ]
                    "SELECT (@n:=@n+1) AS a,(@n:=@n+1) AS b,v FROM replay_input GROUP BY v ORDER BY IF(a=b,v,-v) LIMIT 0", [  ], [ Some "0"; Some "0" ]
                    "SELECT (@n:=@n+1) AS a,(@n:=@n+1) AS b,v FROM replay_input GROUP BY v ORDER BY IF(a=b,v,-v) LIMIT 1 OFFSET 10", [  ], [ Some "12"; Some "0" ]
                    "SELECT 100+(@n:=@n+1) AS a,100+(@n:=@n+1) AS b,v FROM replay_input GROUP BY v ORDER BY IF(a=b,v,-v)", [ [ Some "109"; Some "110"; Some "3" ]; [ Some "101"; Some "102"; Some "2" ]; [ Some "105"; Some "106"; Some "1" ] ], [ Some "12"; Some "0" ]
                    "SELECT 100+(@n:=@n+1) AS a,100+(@n:=@n+1) AS b,v FROM replay_input GROUP BY v ORDER BY IF(a=b,v,-v) LIMIT 1", [ [ Some "109"; Some "110"; Some "3" ] ], [ Some "12"; Some "0" ]
                    "SELECT 100+(@n:=@n+1) AS a,100+(@n:=@n+1) AS b,v FROM replay_input GROUP BY v ORDER BY IF(a=b,v,-v) LIMIT 1 OFFSET 1", [ [ Some "101"; Some "102"; Some "2" ] ], [ Some "12"; Some "0" ]
                    "SELECT 100+(@n:=@n+1) AS a,100+(@n:=@n+1) AS b,v FROM replay_input GROUP BY v ORDER BY IF(a=b,v,-v) LIMIT 0", [  ], [ Some "0"; Some "0" ]
                    "SELECT 100+(@n:=@n+1) AS a,100+(@n:=@n+1) AS b,v FROM replay_input GROUP BY v ORDER BY IF(a=b,v,-v) LIMIT 1 OFFSET 10", [  ], [ Some "12"; Some "0" ]
                    "SELECT (@n:=100+(@m:=@m+1)) AS a,(@n:=100+(@m:=@m+1)) AS b,v FROM replay_input GROUP BY v ORDER BY IF(a=b,v,-v)", [ [ Some "109"; Some "110"; Some "3" ]; [ Some "101"; Some "102"; Some "2" ]; [ Some "105"; Some "106"; Some "1" ] ], [ Some "106"; Some "12" ]
                    "SELECT (@n:=100+(@m:=@m+1)) AS a,(@n:=100+(@m:=@m+1)) AS b,v FROM replay_input GROUP BY v ORDER BY IF(a=b,v,-v) LIMIT 1", [ [ Some "109"; Some "110"; Some "3" ] ], [ Some "110"; Some "12" ]
                    "SELECT (@n:=100+(@m:=@m+1)) AS a,(@n:=100+(@m:=@m+1)) AS b,v FROM replay_input GROUP BY v ORDER BY IF(a=b,v,-v) LIMIT 1 OFFSET 1", [ [ Some "101"; Some "102"; Some "2" ] ], [ Some "102"; Some "12" ]
                    "SELECT (@n:=100+(@m:=@m+1)) AS a,(@n:=100+(@m:=@m+1)) AS b,v FROM replay_input GROUP BY v ORDER BY IF(a=b,v,-v) LIMIT 0", [  ], [ Some "0"; Some "0" ]
                    "SELECT (@n:=100+(@m:=@m+1)) AS a,(@n:=100+(@m:=@m+1)) AS b,v FROM replay_input GROUP BY v ORDER BY IF(a=b,v,-v) LIMIT 1 OFFSET 10", [  ], [ Some "112"; Some "12" ]
                    "SELECT (@n:=@n+1) AS a,@n AS b,v FROM replay_input GROUP BY v ORDER BY IF(a=b,v,-v)", [ [ Some "3"; Some "3"; Some "1" ]; [ Some "1"; Some "1"; Some "2" ]; [ Some "5"; Some "5"; Some "3" ] ], [ Some "5"; Some "0" ]
                    "SELECT (@n:=@n+1) AS a,@n AS b,v FROM replay_input GROUP BY v ORDER BY IF(a=b,v,-v) LIMIT 1", [ [ Some "3"; Some "3"; Some "1" ] ], [ Some "3"; Some "0" ]
                    "SELECT (@n:=@n+1) AS a,@n AS b,v FROM replay_input GROUP BY v ORDER BY IF(a=b,v,-v) LIMIT 1 OFFSET 1", [ [ Some "1"; Some "1"; Some "2" ] ], [ Some "1"; Some "0" ]
                    "SELECT (@n:=@n+1) AS a,@n AS b,v FROM replay_input GROUP BY v ORDER BY IF(a=b,v,-v) LIMIT 0", [  ], [ Some "0"; Some "0" ]
                    "SELECT (@n:=@n+1) AS a,@n AS b,v FROM replay_input GROUP BY v ORDER BY IF(a=b,v,-v) LIMIT 1 OFFSET 10", [  ], [ Some "6"; Some "0" ]
                    "SELECT (@n:=@n+1) AS a,(@m:=@n) AS b,v FROM replay_input GROUP BY v ORDER BY IF(a=b,v,-v)", [ [ Some "3"; Some "3"; Some "1" ]; [ Some "1"; Some "1"; Some "2" ]; [ Some "5"; Some "5"; Some "3" ] ], [ Some "5"; Some "5" ]
                    "SELECT (@n:=@n+1) AS a,(@m:=@n) AS b,v FROM replay_input GROUP BY v ORDER BY IF(a=b,v,-v) LIMIT 1", [ [ Some "3"; Some "3"; Some "1" ] ], [ Some "3"; Some "3" ]
                    "SELECT (@n:=@n+1) AS a,(@m:=@n) AS b,v FROM replay_input GROUP BY v ORDER BY IF(a=b,v,-v) LIMIT 1 OFFSET 1", [ [ Some "1"; Some "1"; Some "2" ] ], [ Some "1"; Some "1" ]
                    "SELECT (@n:=@n+1) AS a,(@m:=@n) AS b,v FROM replay_input GROUP BY v ORDER BY IF(a=b,v,-v) LIMIT 0", [  ], [ Some "0"; Some "0" ]
                    "SELECT (@n:=@n+1) AS a,(@m:=@n) AS b,v FROM replay_input GROUP BY v ORDER BY IF(a=b,v,-v) LIMIT 1 OFFSET 10", [  ], [ Some "6"; Some "6" ]
                    "SELECT (@n:=@n+1) AS a,(@n:=@n+1) AS b,v FROM replay_input ORDER BY IF(a=b,v,-v)", [ [ Some "9"; Some "10"; Some "3" ]; [ Some "1"; Some "2"; Some "2" ]; [ Some "5"; Some "6"; Some "1" ] ], [ Some "12"; Some "0" ]
                    "SELECT (@n:=@n+1) AS a,(@n:=@n+1) AS b,v FROM replay_input GROUP BY v ORDER BY (@m:=v) DESC LIMIT 1", [ [ Some "5"; Some "6"; Some "3" ] ], [ Some "6"; Some "3" ]
                    "SELECT (@n:=@n+1) AS a,(@n:=@n+1) AS b,v FROM replay_input GROUP BY v HAVING v>1 ORDER BY IF(a=b,v,-v) LIMIT 1", [ [ Some "9"; Some "10"; Some "3" ] ], [ Some "10"; Some "0" ]
                    "SELECT (@n:=@n+1) AS a,(@n:=@n+1) AS b,v FROM replay_input WHERE v>1 GROUP BY v ORDER BY IF(a=b,v,-v) LIMIT 1", [ [ Some "5"; Some "6"; Some "3" ] ], [ Some "6"; Some "0" ]
                    "SELECT (@n:=@n+1) AS a,(@n:=@n+1) AS b,v FROM replay_input GROUP BY v HAVING v>1", [ [ Some "1"; Some "2"; Some "2" ]; [ Some "5"; Some "6"; Some "3" ] ], [ Some "6"; Some "0" ]
                    "SELECT (@n:=@n+1) AS a,(@n:=@n+1) AS b,v FROM replay_input GROUP BY v HAVING v>1 ORDER BY v", [ [ Some "1"; Some "2"; Some "2" ]; [ Some "5"; Some "6"; Some "3" ] ], [ Some "6"; Some "0" ]
                    "SELECT (@n:=@n+1) AS a,(@n:=@n+1) AS b,v FROM replay_input GROUP BY v HAVING v>1 ORDER BY IF(a=b,v,-v)", [ [ Some "9"; Some "10"; Some "3" ]; [ Some "1"; Some "2"; Some "2" ] ], [ Some "2"; Some "0" ]
                    "SELECT (@n:=@n+1) AS a,(@n:=@n+1) AS b,v FROM replay_input GROUP BY v ORDER BY IF(a=b,v,-v) LIMIT 1 OFFSET 2", [ [ Some "5"; Some "6"; Some "1" ] ], [ Some "6"; Some "0" ]
                    "SELECT SQL_CALC_FOUND_ROWS (@n:=@n+1) AS a,(@n:=@n+1) AS b,v FROM replay_input GROUP BY v ORDER BY IF(a=b,v,-v) LIMIT 0", [  ], [ Some "12"; Some "0" ]
                    "SELECT (@n:=@n+1) AS a,(@n:=@n+1) AS b,v,COUNT(DISTINCT v) AS c FROM replay_input GROUP BY v ORDER BY IF(a=b,v,-v) LIMIT 1", [ [ Some "9"; Some "10"; Some "3"; Some "1" ] ], [ Some "10"; Some "0" ]
                    "SELECT (@n:=@n+1) AS a,(@n:=@n+1) AS b,v,COUNT(DISTINCT v) AS c FROM replay_input GROUP BY v HAVING v>1 ORDER BY IF(a=b,v,-v) LIMIT 1", [ [ Some "9"; Some "10"; Some "3"; Some "1" ] ], [ Some "10"; Some "0" ]
                    "SELECT (@n:=@n+1) AS a,(@n:=@n+1) AS b,v,SUM(v) AS c FROM replay_input GROUP BY v ORDER BY IF(a=b,v,-v) LIMIT 1", [ [ Some "5"; Some "6"; Some "3"; Some "3" ] ], [ Some "6"; Some "0" ]
                    "SELECT (@n:=@n+1) AS a,(@n:=@n+1) AS b,v,SUM(v) AS c FROM replay_input GROUP BY v HAVING v>1 ORDER BY IF(a=b,v,-v) LIMIT 1", [ [ Some "5"; Some "6"; Some "3"; Some "3" ] ], [ Some "6"; Some "0" ]
                    "SELECT (@n:=@n+1) AS a,(@n:=@n+1) AS b,v FROM replay_input GROUP BY v WITH ROLLUP ORDER BY IF(a=b,v,-v) LIMIT 1", [ [ Some "13"; Some "14"; None ] ], [ Some "14"; Some "0" ]
                    "SELECT (@n:=@n+1) AS a,(@n:=@n+1) AS b,v FROM replay_input GROUP BY v HAVING a>2 ORDER BY v", [ [ Some "3"; Some "4"; Some "1" ]; [ Some "5"; Some "6"; Some "3" ] ], [ Some "6"; Some "0" ]
                    "SELECT (@n:=@n+1) AS a,v FROM replay_input GROUP BY v HAVING FALSE ORDER BY a+0", [  ], [ Some "0"; Some "0" ]
                    "SELECT (@n:=@n+1) AS a,v FROM replay_input GROUP BY v HAVING 1=0 ORDER BY a+0", [  ], [ Some "0"; Some "0" ]
                    "SELECT (@n:=@n+1) AS a,v FROM replay_input GROUP BY v HAVING v<0 ORDER BY a+0", [  ], [ Some "6"; Some "0" ]
                    "SELECT (@n:=@n+1) AS a,v FROM replay_input GROUP BY v HAVING TRUE ORDER BY a+0", [ [ Some "1"; Some "2" ]; [ Some "3"; Some "1" ]; [ Some "5"; Some "3" ] ], [ Some "5"; Some "0" ] ] do
                  execute "SET @n=0,@m=0" |> ignore
                  match execute sql with
                  | ResultSet(_, rows) -> Expect.equal rows expected sql
                  | result -> failtestf "Expected grouped projection rows, got %A" result
                  Expect.equal (execute "SELECT @n,@m") (ResultSet([ "@n"; "@m" ], [ variables ])) sql

          testCase "window key bindings report their own clauses before execution"
          <| fun _ ->
              let connection = Fsdb.Db.create () |> Fsdb.Db.connect
              let execute sql = connection.Query sql
              execute "CREATE TABLE window_clause(v INT)" |> ignore
              execute "INSERT INTO window_clause VALUES(2),(1)" |> ignore
              for sql, message in
                  [ "SELECT v AS a FROM window_clause ORDER BY ROW_NUMBER() OVER (ORDER BY a)", "Unknown column 'a' in 'window order by'"
                    "SELECT ROW_NUMBER() OVER (ORDER BY missing) FROM window_clause", "Unknown column 'missing' in 'window order by'"
                    "SELECT ROW_NUMBER() OVER (PARTITION BY missing) FROM window_clause", "Unknown column 'missing' in 'window partition by'"
                    "SELECT ROW_NUMBER() OVER w FROM window_clause WINDOW w AS (ORDER BY missing)", "Unknown column 'missing' in 'window order by'"
                    "SELECT ROW_NUMBER() OVER (ORDER BY missing) FROM window_clause WHERE FALSE", "Unknown column 'missing' in 'window order by'"
                    "SELECT ROW_NUMBER() OVER (ORDER BY missing) FROM window_clause LIMIT 0", "Unknown column 'missing' in 'window order by'"
                    "SELECT SUM(v) OVER (ORDER BY missing RANGE BETWEEN 1 PRECEDING AND CURRENT ROW) FROM window_clause", "Unknown column 'missing' in 'window order by'"
                    "SELECT ROW_NUMBER() OVER (ORDER BY absent.v) FROM window_clause", "Unknown column 'absent.v' in 'window order by'"
                    "SELECT ROW_NUMBER() OVER (PARTITION BY absent.v) FROM window_clause", "Unknown column 'absent.v' in 'window partition by'" ] do
                  Expect.equal (execute sql) (Err(1054, message)) sql
                  let prepared = "PREPARE window_binding FROM '" + sql.Replace("'", "''") + "'"
                  Expect.equal (execute prepared) (Err(1054, message)) prepared

          testCase "window binding validates unused declarations and respects where precedence"
          <| fun _ ->
              let connection = Fsdb.Db.create () |> Fsdb.Db.connect
              let execute sql = connection.Query sql
              execute "CREATE TABLE window_clause(v INT)" |> ignore
              execute "INSERT INTO window_clause VALUES(2),(1)" |> ignore
              for sql, (code, message) in
                  [
                    "SELECT 1 FROM window_clause WINDOW w AS (ORDER BY missing)", (1054, "Unknown column 'missing' in 'window order by'")
                    "SELECT ROW_NUMBER() OVER (ORDER BY absent.v)", (1109, "Unknown table 'absent' in window order by")
                    "SELECT ROW_NUMBER() OVER (PARTITION BY absent.v)", (1109, "Unknown table 'absent' in window partition by")
                    "SELECT ROW_NUMBER() OVER (ORDER BY missing) FROM window_clause WHERE absent=1", (1054, "Unknown column 'absent' in 'where clause'")
                    "SELECT v AS a,ROW_NUMBER() OVER (PARTITION BY a) FROM window_clause", (1054, "Unknown column 'a' in 'window partition by'")
                    "SELECT ROW_NUMBER() OVER child FROM window_clause WINDOW parent AS (ORDER BY missing),child AS (parent)", (1054, "Unknown column 'missing' in 'window order by'") ] do
                  Expect.equal (execute sql) (Err(code, message)) sql
                  let prepared = "PREPARE window_binding FROM '" + sql.Replace("'", "''") + "'"
                  Expect.equal (execute prepared) (Err(code, message)) prepared

          testCase "ordering aggregates cannot introduce an implicit group"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE aggregate_order(v INT)" |> ignore
              runDefault store "INSERT INTO aggregate_order VALUES(2),(1)" |> ignore
              let session = Fsdb.Session.create 1 store
              for sql, ordinal in
                  [ "SELECT v FROM aggregate_order ORDER BY SUM(v)", 1
                    "SELECT v AS a FROM aggregate_order ORDER BY SUM(a)", 1
                    "SELECT 1 ORDER BY SUM(1)", 1
                    "SELECT v FROM aggregate_order ORDER BY v,SUM(v)", 2
                    "SELECT v FROM aggregate_order WHERE FALSE ORDER BY SUM(v)", 1
                    "SELECT v FROM aggregate_order ORDER BY SUM(v) LIMIT 0", 1
                    "SELECT v FROM aggregate_order HAVING TRUE ORDER BY SUM(v)", 1
                    "SELECT ROW_NUMBER() OVER (ORDER BY v) FROM aggregate_order ORDER BY SUM(v)", 1
                    "SELECT v FROM aggregate_order ORDER BY (SELECT SUM(v))", 1
                    "SELECT v FROM aggregate_order ORDER BY (SELECT SUM((SELECT v)))", 1
                    "SELECT DISTINCT v FROM aggregate_order ORDER BY ABS(SUM(v))", 1 ] do
                  let message = sprintf "Expression #%d of ORDER BY contains aggregate function and applies to the result of a non-aggregated query" ordinal
                  Expect.equal (runDefault store sql) (Err(3029, message)) sql
                  match Fsdb.QueryHandler.prepareStatementForSession session sql with
                  | Error(code, actual) -> Expect.equal (code, actual) (3029, message) sql
                  | result -> failtestf "Expected preparation error 3029, got %A" result

              for sql, expected in
                  [ "SELECT v FROM aggregate_order ORDER BY missing,SUM(v)", 1054
                    "SELECT v FROM aggregate_order ORDER BY SUM(v),missing", 3029
                    "SELECT v FROM aggregate_order ORDER BY ABS(missing),SUM(v)", 1054
                    "SELECT (SELECT missing) FROM aggregate_order ORDER BY SUM(v)", 1054
                    "SELECT v FROM aggregate_order HAVING missing ORDER BY SUM(v)", 1054
                    "SELECT v AS a FROM aggregate_order ORDER BY a,SUM(v)", 3029 ] do
                  match runDefault store sql with
                  | Err(code, _) -> Expect.equal code expected sql
                  | result -> failtestf "Expected error %d, got %A" expected result
                  match Fsdb.QueryHandler.prepareStatementForSession session sql with
                  | Error(code, _) -> Expect.equal code expected sql
                  | result -> failtestf "Expected preparation error %d, got %A" expected result
              Fsdb.Storage.setOnlyFullGroupBy store false
              match runDefault store "SELECT v FROM aggregate_order ORDER BY SUM(v)" with
              | Err(code, _) -> Expect.equal code 3029 "Query classification does not depend on ONLY_FULL_GROUP_BY"
              | result -> failtestf "Expected error 3029, got %A" result

          testCase "aggregate arguments bind a scalar subquery total to the outer source"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE aggregate_order(v INT)" |> ignore
              runDefault store "INSERT INTO aggregate_order VALUES(2),(1)" |> ignore
              Expect.equal
                  (runDefault store "SELECT (SELECT SUM(v)) AS total FROM aggregate_order")
                  (ResultSet([ "total" ], [ [ Some "3" ] ]))
                  "Outer-owned aggregation produces one total, not a total per source row"
              Expect.equal
                  (runDefault store "SELECT v FROM aggregate_order ORDER BY (SELECT SUM(i.v+aggregate_order.v) FROM aggregate_order i)")
                  (ResultSet([ "v" ], [ [ Some "1" ]; [ Some "2" ] ]))
                  "An inner input keeps a mixed aggregate in the inner query"
              for sql, names, rows in
                  [ "SELECT (SELECT SUM(v)) AS total,ROW_NUMBER() OVER () AS rn FROM aggregate_order", [ "total"; "rn" ], [ [ Some "3"; Some "1" ] ]
                    "SELECT v,(SELECT SUM(v)) AS total,ROW_NUMBER() OVER (ORDER BY v) AS rn FROM aggregate_order GROUP BY v ORDER BY v", [ "v"; "total"; "rn" ], [ [ Some "1"; Some "1"; Some "1" ]; [ Some "2"; Some "2"; Some "2" ] ]
                    "SELECT (SELECT SUM(v)) AS total FROM aggregate_order WHERE FALSE", [ "total" ], [ [ None ] ]
                    "SELECT (SELECT SUM(v) WHERE FALSE) AS total FROM aggregate_order", [ "total" ], [ [ None ] ]
                    "SELECT (SELECT (SELECT SUM(v))) AS total FROM aggregate_order", [ "total" ], [ [ Some "3" ] ]
                    "SELECT (SELECT COUNT(v)) AS total FROM aggregate_order", [ "total" ], [ [ Some "2" ] ]
                    "SELECT v,(SELECT SUM(v)) AS total FROM aggregate_order GROUP BY v ORDER BY v", [ "v"; "total" ], [ [ Some "1"; Some "1" ]; [ Some "2"; Some "2" ] ] ] do
                  Expect.equal (runDefault store sql) (ResultSet(names, rows)) sql
              for sql in
                  [ "SELECT 3 IN (SELECT SUM(v)) AS hit FROM aggregate_order"
                    "SELECT 3=ANY(SELECT SUM(v)) AS hit FROM aggregate_order"
                    "SELECT EXISTS(SELECT SUM(v)) AS hit FROM aggregate_order" ] do
                  Expect.equal (runDefault store sql) (ResultSet([ "hit" ], [ [ Some "1" ] ])) sql
              match runDefault store "SELECT (SELECT SUM(aggregate_order.v) FROM aggregate_order i) AS total FROM aggregate_order" with
              | Err(code, _) -> Expect.equal code 1242 "A correlated aggregate does not remove the inner source rows"
              | result -> failtestf "Expected error 1242, got %A" result
              match runDefault store "SELECT (SELECT v) AS value,(SELECT SUM(v)) AS total FROM aggregate_order" with
              | Err(code, _) -> Expect.equal code 1140 "A correlated nonaggregate is still subject to ONLY_FULL_GROUP_BY"
              | result -> failtestf "Expected error 1140, got %A" result
              for sql in
                  [ "SELECT ANY_VALUE((SELECT v)) AS value,(SELECT SUM(v)) AS total FROM aggregate_order"
                    "SELECT (SELECT ANY_VALUE(v)) AS value,(SELECT SUM(v)) AS total FROM aggregate_order" ] do
                  Expect.equal (runDefault store sql) (ResultSet([ "value"; "total" ], [ [ Some "2"; Some "3" ] ])) sql
              let session = Fsdb.Session.create 1 store
              match Fsdb.QueryHandler.prepareStatementForSession session "SELECT (SELECT v) AS value,(SELECT SUM(v)) AS total FROM aggregate_order" with
              | Error(code, _) -> Expect.equal code 1140 "Preparation applies the enclosing grouping rule"
              | result -> failtestf "Expected preparation error 1140, got %A" result

          testCase "correlated EXISTS: WHERE EXISTS (... referencing the outer row) — the Eloquent whereHas() shape"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE users (id INT, name VARCHAR(10))" |> ignore
              runDefault store "CREATE TABLE posts (id INT, user_id INT)" |> ignore
              runDefault store "INSERT INTO users VALUES (1, 'alice'), (2, 'bob')" |> ignore
              // only alice has a post.
              runDefault store "INSERT INTO posts VALUES (1, 1)" |> ignore

              let sql = "SELECT name FROM users WHERE EXISTS (SELECT 1 FROM posts WHERE posts.user_id = users.id)"

              match runDefault store sql with
              | ResultSet([ "name" ], [ [ Some "alice" ] ]) -> ()
              | other -> failtestf "expected only alice (who has a post), got %A" other

          testCase "correlated NOT EXISTS"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE users (id INT, name VARCHAR(10))" |> ignore
              runDefault store "CREATE TABLE posts (id INT, user_id INT)" |> ignore
              runDefault store "INSERT INTO users VALUES (1, 'alice'), (2, 'bob')" |> ignore
              runDefault store "INSERT INTO posts VALUES (1, 1)" |> ignore

              let sql = "SELECT name FROM users WHERE NOT EXISTS (SELECT 1 FROM posts WHERE posts.user_id = users.id)"

              match runDefault store sql with
              | ResultSet([ "name" ], [ [ Some "bob" ] ]) -> ()
              | other -> failtestf "expected only bob (who has no post), got %A" other

          testCase "nullable COUNT HAVING uses grouped keys and preserves the empty aggregate group"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE count_outer(id INT PRIMARY KEY)" |> ignore
              runDefault store "CREATE TABLE count_inner(id INT PRIMARY KEY,outer_id INT,optional INT NULL,KEY ix_outer_id(outer_id))" |> ignore
              runDefault store "INSERT INTO count_outer VALUES(0),(1),(2),(3)" |> ignore
              runDefault store "INSERT INTO count_inner VALUES(1,1,NULL),(2,2,NULL),(3,2,5),(4,3,NULL),(5,3,NULL)" |> ignore
              let sql =
                  "SELECT o.id,EXISTS(SELECT 1 FROM count_inner i WHERE i.outer_id=o.id HAVING COUNT(i.optional)=0) AS ungrouped_zero,"
                  + "EXISTS(SELECT 1 FROM count_inner i WHERE i.outer_id=o.id GROUP BY i.outer_id HAVING COUNT(i.optional)=0) AS grouped_zero,"
                  + "EXISTS(SELECT 1 FROM count_inner i WHERE i.outer_id=o.id HAVING COUNT(i.optional)>0) AS positive "
                  + "FROM count_outer o ORDER BY o.id"
              Expect.equal
                  (runDefault store sql)
                  (ResultSet(
                      [ "id"; "ungrouped_zero"; "grouped_zero"; "positive" ],
                      [ [ Some "0"; Some "1"; Some "0"; Some "0" ]
                        [ Some "1"; Some "1"; Some "1"; Some "0" ]
                        [ Some "2"; Some "0"; Some "0"; Some "1" ]
                        [ Some "3"; Some "1"; Some "1"; Some "0" ] ]))
                  "pinned MySQL 8.4.11 nullable COUNT membership"
              Expect.equal
                  (runDefault store
                      "SELECT o.id,EXISTS(SELECT 1 FROM count_inner i WHERE i.outer_id=o.id HAVING COUNT(i.optional)=0 AND COUNT(*)>0) AS hit FROM count_outer o ORDER BY o.id")
                  (ResultSet(
                      [ "id"; "hit" ],
                      [ [ Some "0"; Some "0" ]
                        [ Some "1"; Some "1" ]
                        [ Some "2"; Some "0" ]
                        [ Some "3"; Some "1" ] ]))
                  "mixed COUNT arguments retain separate matched-row and non-NULL counts"
              Expect.equal
                  (runDefault store
                      "SELECT o.id,EXISTS(SELECT 1 FROM count_inner i WHERE i.outer_id=o.id HAVING COUNT(i.optional)=0 OR COUNT(*)=0) AS ungrouped_hit,EXISTS(SELECT 1 FROM count_inner i WHERE i.outer_id=o.id GROUP BY i.outer_id HAVING COUNT(i.optional)=0 OR COUNT(*)=0) AS grouped_hit FROM count_outer o ORDER BY o.id")
                  (ResultSet(
                      [ "id"; "ungrouped_hit"; "grouped_hit" ],
                      [ [ Some "0"; Some "1"; Some "0" ]
                        [ Some "1"; Some "1"; Some "1" ]
                        [ Some "2"; Some "0"; Some "0" ]
                        [ Some "3"; Some "1"; Some "1" ] ]))
                  "MySQL 8.4.11 OR control distinguishes the empty aggregate group"
              Expect.equal
                  (runDefault store
                      "SELECT o.id,EXISTS(SELECT 1 FROM count_inner i WHERE i.outer_id=o.id GROUP BY i.id HAVING COUNT(i.optional)=0) AS hit FROM count_outer o ORDER BY o.id")
                  (ResultSet(
                      [ "id"; "hit" ],
                      [ [ Some "0"; Some "0" ]
                        [ Some "1"; Some "1" ]
                        [ Some "2"; Some "1" ]
                        [ Some "3"; Some "1" ] ]))
                  "an unfixed grouping key retains per-group HAVING semantics"
              let extra = [ 100 .. 299 ] |> List.map (sprintf "(%d)") |> String.concat ","
              runDefault store ("INSERT INTO count_outer VALUES " + extra) |> ignore
              let _, examined =
                  withExaminedRows (fun () ->
                      runDefault store
                          "SELECT o.id,EXISTS(SELECT 1 FROM count_inner i WHERE i.outer_id=o.id HAVING COUNT(i.optional)=0) FROM count_outer o")
              Expect.isLessThan examined 400L "nullable COUNT HAVING groups the inner rows once"
              let _, groupedExamined =
                  withExaminedRows (fun () ->
                      runDefault store
                          "SELECT o.id,EXISTS(SELECT 1 FROM count_inner i WHERE i.outer_id=o.id GROUP BY i.outer_id HAVING COUNT(i.optional)=0) FROM count_outer o")
              Expect.isLessThan groupedExamined 400L "fixed-key grouped nullable COUNT checks group presence by index"
              for groupClause in [ ""; " GROUP BY i.outer_id" ] do
                  for presentArgument in [ "*"; "i.id" ] do
                      let query =
                          "SELECT o.id,EXISTS(SELECT 1 FROM count_inner i WHERE i.outer_id=o.id"
                          + groupClause
                          + " HAVING COUNT(i.optional)=0 AND COUNT(" + presentArgument + ")>0) FROM count_outer o"
                      let _, mixedExamined = withExaminedRows (fun () -> runDefault store query)
                      Expect.isLessThan mixedExamined 400L "mixed nullable and matched-row counts share planned work"

          testCase "correlated EXISTS counts indexed matches for integer HAVING thresholds"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE count_outer(id INT PRIMARY KEY)" |> ignore
              runDefault store "CREATE TABLE count_inner(id INT PRIMARY KEY,outer_id INT,KEY ix_outer_id(outer_id))" |> ignore
              runDefault store "INSERT INTO count_outer VALUES(0),(1),(2),(3)" |> ignore
              runDefault store "INSERT INTO count_inner VALUES(1,1),(2,2),(3,2),(4,3),(5,3),(6,3)" |> ignore
              for grouped in [ false; true ] do
                  let groupClause = if grouped then " GROUP BY i.outer_id" else ""
                  for having, predicate in
                      [ "COUNT(*)>1", (fun count -> count > 1)
                        "2<=COUNT(*)", (fun count -> 2 <= count)
                        "COUNT(*)=2", (fun count -> count = 2)
                        "3<>COUNT(*)", (fun count -> count <> 3)
                        "COUNT(*)<2", (fun count -> count < 2)
                        "1>=COUNT(*)", (fun count -> 1 >= count) ] do
                      let sql =
                          "SELECT o.id,EXISTS(SELECT 1 FROM count_inner i WHERE i.outer_id=o.id"
                          + groupClause + " HAVING " + having + ") AS hit FROM count_outer o ORDER BY o.id"
                      let result, examined = withExaminedRows (fun () -> runDefault store sql)
                      let expected =
                          [ 0..3 ]
                          |> List.map (fun count ->
                              [ Some(string count)
                                Some(if (not grouped || count > 0) && predicate count then "1" else "0") ])
                      match result with
                      | ResultSet(_, rows) -> Expect.equal rows expected sql
                      | other -> failtestf "%s returned %A" sql other
                      Expect.isLessThan examined 30L "constant-key integer COUNT HAVING uses indexed equality counts"
                  for argument in [ "1"; "0"; "'x'"; "i.id" ] do
                      for having, predicate in
                          [ "COUNT(ARG)>1", (fun count -> count > 1)
                            "COUNT(ARG)=0", (fun count -> count = 0)
                            "COUNT(ARG) IN (1,3)", (fun count -> count = 1 || count = 3) ] do
                          let clause = having.Replace("ARG", argument)
                          let sql =
                              "SELECT o.id,EXISTS(SELECT 1 FROM count_inner i WHERE i.outer_id=o.id"
                              + groupClause + " HAVING " + clause + ") AS hit FROM count_outer o ORDER BY o.id"
                          let result, examined = withExaminedRows (fun () -> runDefault store sql)
                          let expected =
                              [ 0..3 ]
                              |> List.map (fun count ->
                                  [ Some(string count)
                                    Some(if (not grouped || count > 0) && predicate count then "1" else "0") ])
                          match result with
                          | ResultSet(_, rows) -> Expect.equal rows expected sql
                          | other -> failtestf "%s returned %A" sql other
                          Expect.isLessThan examined 30L "constant COUNT HAVING uses indexed membership"
              for having, singleRowMatches in
                  [ "COUNT(*)>1", false; "COUNT(*)=1", true; "COUNT(*)<>1", false ] do
                  let sql =
                      "SELECT o.id,EXISTS(SELECT 1 FROM count_inner i WHERE i.outer_id=o.id"
                      + " GROUP BY i.id HAVING " + having + ") AS hit FROM count_outer o ORDER BY o.id"
                  let expected =
                      [ 0..3 ]
                      |> List.map (fun count ->
                          [ Some(string count); Some(if count > 0 && singleRowMatches then "1" else "0") ])
                  match runDefault store sql with
                  | ResultSet(_, rows) -> Expect.equal rows expected sql
                  | other -> failtestf "%s returned %A" sql other
              for grouped in [ false; true ] do
                  let grouping = if grouped then " GROUP BY i.outer_id" else ""
                  for having, predicate in
                      [ "COUNT(*)>1 AND COUNT(*)<3", (fun count -> count > 1 && count < 3)
                        "COUNT(*)=0 OR COUNT(*)=3", (fun count -> count = 0 || count = 3)
                        "NOT (COUNT(*)<=1 OR COUNT(*)>=3)", (fun count -> not (count <= 1 || count >= 3))
                        "COUNT(*) BETWEEN 1 AND 2", (fun count -> count >= 1 && count <= 2)
                        "COUNT(*) NOT BETWEEN 1 AND 2", (fun count -> not (count >= 1 && count <= 2))
                        "COUNT(*) IN (0,2)", (fun count -> count = 0 || count = 2)
                        "COUNT(*) NOT IN (0,2)", (fun count -> count <> 0 && count <> 2)
                        "COUNT(*) IS TRUE", (fun count -> count > 0)
                        "COUNT(*) IS FALSE", (fun count -> count = 0) ] do
                      let sql =
                          "SELECT o.id,EXISTS(SELECT 1 FROM count_inner i WHERE i.outer_id=o.id"
                          + grouping + " HAVING " + having + ") AS hit FROM count_outer o ORDER BY o.id"
                      let expected =
                          [ 0..3 ]
                          |> List.map (fun count ->
                              [ Some(string count)
                                Some(if (not grouped || count > 0) && predicate count then "1" else "0") ])
                      match runDefault store sql with
                      | ResultSet(_, rows) -> Expect.equal rows expected sql
                      | other -> failtestf "%s returned %A" sql other

          testCase "EXISTS offset counts input rows before redundant DISTINCT and grouping"
          <| fun _ ->
              let store = offsetTables ()
              for hint in [ ""; "IGNORE INDEX (by_key, by_key_n)" ] do
                  for projection, clause in
                      [ "DISTINCT 1", ""
                        "DISTINCT c.n", "ORDER BY c.n"
                        "1", "GROUP BY c.k"
                        "c.id", "GROUP BY c.n"
                        "c.n AS item", "GROUP BY item"
                        "1", "GROUP BY c.n+0"
                        "1", "GROUP BY 1" ] do
                      let query tail = offsetQuery projection hint (clause + " " + tail)
                      expectOffsetHits store (query "LIMIT 1 OFFSET 1") [ 2; 3; 4 ]
                      expectOffsetHits store (query "LIMIT 2,3") [ 3 ]

          testCase "EXISTS grouping is redundant on a scan even without an offset"
          <| fun _ ->
              let store = offsetTables ()
              for hint in [ ""; "IGNORE INDEX (by_key, by_key_n)" ] do
                  for limit, hits in [ "", [ 1; 2; 3; 4 ]; " LIMIT 0", []; " LIMIT 3 OFFSET 0", [ 1; 2; 3; 4 ] ] do
                      let sql = offsetQuery "c.id" hint ("GROUP BY c.n" + limit)
                      expectOffsetHits store sql hits

          testCase "EXISTS offset retains grouping required by aggregates, HAVING, windows and rollup"
          <| fun _ ->
              let store = offsetTables ()
              for projection, clause, hits in
                  [ "COUNT(*)", "", []
                    "COUNT(*)", "GROUP BY c.n", [ 3 ]
                    "1", "GROUP BY c.k ORDER BY MAX(c.n)", []
                    "1", "GROUP BY c.n HAVING 1", [ 3 ]
                    "DISTINCT 1", "GROUP BY c.n HAVING COUNT(*)>0", [ 3 ]
                    "ROW_NUMBER() OVER (ORDER BY c.k)", "GROUP BY c.k", []
                    "1", "GROUP BY c.k WITH ROLLUP", [ 1; 2; 3; 4 ] ] do
                  expectOffsetHits store (offsetQuery projection "" (clause + " LIMIT 1 OFFSET 1")) hits

          testCase "EXISTS offset validates discarded column references and positions"
          <| fun _ ->
              let store = offsetTables ()
              for clause, name, location in
                  [ "GROUP BY c.missing", "c.missing", "group statement"
                    "GROUP BY 0", "0", "group statement"
                    "GROUP BY 2", "2", "group statement"
                    "ORDER BY 2", "2", "order clause"
                    "GROUP BY c.k ORDER BY c.missing", "c.missing", "order clause" ] do
                  let sql = offsetQuery "1" "" (clause + " LIMIT 1 OFFSET 1")
                  Expect.equal (runDefault store sql) (Err(1054, $"Unknown column '{name}' in '{location}'")) sql

          testCase "EXISTS counts each wildcard as one position unless HAVING needs its columns"
          <| fun _ ->
              let store = offsetTables ()
              for projection in [ "*"; "c.*"; "other.*" ] do
                  for clause, location in [ "GROUP BY", "group statement"; "ORDER BY", "order clause" ] do
                      let sql = offsetQuery projection "" $"{clause} 2 LIMIT 1 OFFSET 1"
                      Expect.equal (runDefault store sql) (Err(1054, $"Unknown column '2' in '{location}'")) sql
                      expectOffsetHits store (offsetQuery projection "" $"{clause} 1 LIMIT 1 OFFSET 1") [ 2; 3; 4 ]
              expectOffsetHits store (offsetQuery "c.*,c.id" "" "GROUP BY 2 LIMIT 1 OFFSET 1") [ 2; 3; 4 ]
              expectOffsetHits store (offsetQuery "c.*" "" "HAVING 1 ORDER BY 2 LIMIT 1 OFFSET 1") [ 2; 3; 4 ]

          testCase "EXISTS binds grouping keys before dropping them or checking ORDER BY positions"
          <| fun _ ->
              let store = offsetTables ()
              for projection, clause, expected in
                  [ "1", "ROW_NUMBER() OVER (ORDER BY c.n)", Err(3593, "You cannot use the window function 'row_number' in this context.'")
                    "1", "(c.n,p.id)", Err(1241, "Operand should contain 1 column(s)")
                    "1", "(SELECT c.n,c.id)", Err(1241, "Operand should contain 1 column(s)")
                    "1", "MAX(c.n)", Err(1111, "Invalid use of group function")
                    "1", "c.missing ORDER BY 2", Err(1054, "Unknown column 'c.missing' in 'group statement'")
                    "1", "c.missing,2", Err(1054, "Unknown column 'c.missing' in 'group statement'")
                    "missing", "2", Err(1054, "Unknown column 'missing' in 'field list'")
                    "c.n AS x,c.id AS x", "x", Err(1052, "Column 'x' in group statement is ambiguous") ] do
                  let sql = offsetQuery projection "" $"GROUP BY {clause} LIMIT 1 OFFSET 1"
                  Expect.equal (runDefault store sql) expected sql
              let aliases = offsetQuery "c.n AS x,c.n AS x" "" "GROUP BY x LIMIT 1 OFFSET 1"
              expectOffsetHits store aliases [ 2; 3; 4 ]

          testCase "EXISTS validates GREATEST and LEAST even when an index can answer by count"
          <| fun _ ->
              let session = Fsdb.Session.create 1 (offsetTables ())
              for name in [ "GREATEST"; "LEAST" ] do
                  let expected = Err(1582, $"Incorrect parameter count in the call to native function '{name}'")
                  for hint in [ ""; "IGNORE INDEX (by_key, by_key_n)" ] do
                      for projection, clause in [ name + "()", ""; "1", "GROUP BY " + name + "(1)"; "1", "ORDER BY " + name + "(NULL)" ] do
                          let sql = offsetQuery projection hint (clause + " LIMIT 1 OFFSET 1")
                          Expect.equal (Fsdb.QueryHandler.handle session sql |> snd) expected sql

          testCase "EXISTS offset compares a complete key or interval count with the literal skip"
          <| fun _ ->
              let store = offsetTables ()
              for clause, hits in
                  [ "LIMIT 1 OFFSET 1", [ 2; 3; 4 ]
                    "ORDER BY c.n DESC LIMIT 2,1", [ 3 ]
                    "AND c.n BETWEEN 2 AND 3 LIMIT 1 OFFSET 1", [ 2; 3; 4 ]
                    "LIMIT 18446744073709551615 OFFSET 18446744073709551615", []
                    "LIMIT 0 OFFSET 1", []
                    "AND c.active=1 LIMIT 1 OFFSET 1", [ 3 ] ] do
                  expectOffsetHits store (offsetQuery "1" "" clause) hits
              let duplicates = [ 100..399 ] |> List.map (sprintf "(%d,2,2,1)") |> String.concat ","
              let insert = "INSERT INTO child VALUES " + duplicates
              TestSupport.Sql.expectOk (runDefault store insert) insert
              for clause in [ ""; "AND c.n BETWEEN 2 AND 3" ] do
                  let sql = offsetQuery "1" "" (clause + " LIMIT 1 OFFSET 301")
                  let _, examined = withExaminedRows (fun () -> expectOffsetHits store sql [ 2; 4 ])
                  Expect.isLessThan examined 60L sql

          testCase "COUNT in HAVING accepts a projected key fixed by the outer row"
          <| fun _ ->
              let store = offsetTables ()
              let query projection condition grouping =
                  $"SELECT p.id,EXISTS(SELECT {projection} FROM child c WHERE {condition} {grouping} HAVING COUNT(*)>0) AS hit FROM parent p ORDER BY p.id"
              for grouping, code in [ "", 1140; "GROUP BY c.n", 1055 ] do
                  for condition in [ "c.k=p.k"; "p.k=c.k"; "c.k=p.k+0" ] do
                      expectOffsetHits store (query "c.k" condition grouping) [ 1; 2; 3; 4 ]
                  for condition in [ "c.k=c.active"; "c.k=RAND()"; "c.k=p.k OR c.k=1"; "c.k<=>p.k" ] do
                      let sql = query "c.k" condition grouping
                      TestSupport.Sql.expectError code (runDefault store sql) sql
                  let missing = query "c.k" "c.k=p.missing" grouping
                  TestSupport.Sql.expectError 1054 (runDefault store missing) missing

          testCase "grouped EXISTS binds WHERE and ORDER BY before discarding the sort"
          <| fun _ ->
              let store = offsetTables ()
              let ordered order =
                  offsetQuery "1" "" $"AND c.n>=2 AND c.active=1 GROUP BY c.n HAVING COUNT(*)>0 ORDER BY {order} LIMIT 1 OFFSET 1"
              for key in
                  [ "c.id DESC"; "c.id+SUM(c.n)"; "c.id DESC,c.k"
                    "(SELECT x.id FROM child x)"; "(c.n,c.id)=(1,2)"; "(c.n,c.id) IN ((1,2),(3,4))"
                    "((c.n,c.id),c.n)=((1,2),3)" ] do
                  expectOffsetHits store (ordered key) [ 3 ]
              let _, warnings = Fsdb.Diagnostics.capture (fun () -> expectOffsetHits store (ordered "1/0") [ 3 ])
              Expect.isEmpty warnings "MySQL does not evaluate the discarded sort key"
              for key, code in
                  [ "c.missing", 1054; "2", 1054; "bad_func(c.id)", 1305; "SUM(SUM(c.id))", 1111
                    "(c.id,c.n)", 1241; "(c.n,c.id)+1", 1241; "(SELECT x.id,x.n FROM child x)", 1241 ] do
                  TestSupport.Sql.expectError code (runDefault store (ordered key)) key
              for key in [ "(c.n,c.id)=(1,2,3)"; "(c.n,c.id) IN (1,2)"; "((c.n,c.id),1)=(1,2)" ] do
                  Expect.equal (runDefault store (ordered key)) (Err(1241, "Operand should contain 2 column(s)")) key
              let missing = offsetQuery "c.active" "" "AND c.k=p.missing GROUP BY c.n HAVING COUNT(*)>0"
              TestSupport.Sql.expectError 1054 (runDefault store missing) missing

          testCase "filtered EXISTS stops after the first match past the offset"
          <| fun _ ->
              let store = filteredOffsetTables ()
              let query filter skip =
                  offsetQuery "1" "" $"AND c.n>=2 AND {filter} ORDER BY c.id DESC LIMIT 1 OFFSET {skip}"
              for filter in [ "c.active=1"; "c.active IN (1)"; "c.active>0"; "c.active=p.k-1" ] do
                  expectOffsetHits store (query filter 150) [ 2; 4 ]
                  expectOffsetHits store (query filter 151) []
                  let sql = query filter 2
                  let _, examined = withExaminedRows (fun () -> expectOffsetHits store sql [ 2; 4 ])
                  Expect.isGreaterThan examined 6L "the slow log includes the inner candidates"
                  Expect.isLessThan examined 60L sql

          testCase "filtered EXISTS stops once more rows cannot change HAVING COUNT"
          <| fun _ ->
              let store = filteredOffsetTables ()
              let query grouping predicate =
                  offsetQuery "1" "" $"AND c.n>=2 AND c.active=1 {grouping} HAVING {predicate}"
              for grouping, emptyHits in [ "", [ 0; 1; 5 ]; "GROUP BY c.k", [] ] do
                  for predicate, hits in
                      [ "COUNT(*)>=3", [ 2; 4 ]
                        "3<=COUNT(*)", [ 2; 4 ]
                        "COUNT(*)=2", [ 3 ]
                        "COUNT(*)<=>2", [ 3 ]
                        "2<=>COUNT(*)", [ 3 ]
                        "COUNT(*)", [ 2; 3; 4 ]
                        "NOT COUNT(*)", emptyHits
                        "COUNT(*) IS NULL", []
                        "COUNT(*) IS NOT NULL", List.sort (emptyHits @ [ 2; 3; 4 ])
                        "COUNT(*) BETWEEN 2 AND 4", [ 3 ]
                        "COUNT(*)=2 AND COUNT(*)<=3", [ 3 ]
                        "COUNT(*)=0 OR COUNT(*)>=3", List.sort (emptyHits @ [ 2; 4 ])
                        "COUNT(*) IN (0,1,3)", emptyHits
                        "COUNT(*)=0", emptyHits ] do
                      let sql = query grouping predicate
                      let _, examined = withExaminedRows (fun () -> expectOffsetHits store sql hits)
                      Expect.isGreaterThan examined 6L "count the candidates examined before the cutoff"
                      Expect.isLessThan examined 60L sql
                  expectOffsetHits store (query grouping "COUNT(*)=151") [ 2; 4 ]
                  expectOffsetHits store (query grouping "COUNT(*)=150") []
              expectOffsetHits store (query "GROUP BY c.n" "COUNT(*)>=3") []

          testCase "filtered EXISTS preserves a collated text prefix and skips NULL equality keys"
          <| fun _ ->
              let store = newStore ()
              let execute sql = TestSupport.Sql.expectOk (runDefault store sql) sql
              execute "CREATE TABLE roots(id INT PRIMARY KEY,label VARCHAR(16) COLLATE utf8mb4_0900_ai_ci)"
              execute "CREATE TABLE items(id INT PRIMARY KEY,label VARCHAR(16) COLLATE utf8mb4_0900_ai_ci,n INT,active INT,KEY by_label(label,n))"
              execute "INSERT INTO roots VALUES(1,'blue'),(2,'green'),(3,NULL)"
              execute "INSERT INTO items VALUES(1,'green',1,1),(2,'green',2,NULL),(3,'green',3,1)"
              let child id =
                  let label = if id % 2 = 0 then "BLUE" else "blüe"
                  let active = if id % 3 = 0 then "NULL" else string (id % 2)
                  $"({id},'{label}',{id},{active})"
              execute ("INSERT INTO items VALUES " + ([ 10..309 ] |> List.map child |> String.concat ","))

              execute "INSERT INTO items VALUES(400,NULL,3,1),(401,NULL,3,1),(402,NULL,3,1),(403,NULL,3,0)"
              let check comparison active skip blueHit nullHit =
                  let sql =
                      $"SELECT p.id,EXISTS(SELECT 1 FROM items c WHERE c.label{comparison}p.label AND c.n>=1 AND c.active={active} ORDER BY c.id DESC LIMIT 1 OFFSET {skip}) AS hit FROM roots p ORDER BY p.id"
                  let actual, examined = withExaminedRows (fun () -> runDefault store sql)
                  let expected = [ [ Some "1"; Some blueHit ]; [ Some "2"; Some "0" ]; [ Some "3"; Some nullHit ] ]
                  Expect.equal actual (ResultSet([ "id"; "hit" ], expected)) sql
                  examined

              // The two spellings occupy separate index slices. Only the
              // second slice has active rows, and each slice has 150 entries.
              Expect.isLessThan (check "=" 0 2 "1" "0") 40L "stop inside the first slice"
              Expect.isLessThan (check "=" 1 2 "1" "0") 190L "continue to the second slice"
              check "=" 1 99 "1" "0" |> ignore
              check "=" 1 100 "0" "0" |> ignore
              check "<=>" 1 2 "1" "1" |> ignore

          testCase "correlated EXISTS uses a complete inner equality key"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE exists_outer (id INT PRIMARY KEY)" |> ignore
              runDefault store "CREATE TABLE exists_inner (id INT PRIMARY KEY, outer_id INT, KEY ix_outer_id (outer_id))" |> ignore
              runDefault store ("INSERT INTO exists_outer VALUES " + ([ 1..50 ] |> List.map (sprintf "(%d)") |> String.concat ",")) |> ignore
              runDefault store ("INSERT INTO exists_inner VALUES " + ([ 1..500 ] |> List.map (fun id -> sprintf "(%d,%d)" id (((id - 1) % 25) + 1)) |> String.concat ",")) |> ignore

              let result, examined =
                  withExaminedRows (fun () ->
                      runDefault store "SELECT o.id, EXISTS(SELECT 1 FROM exists_inner i WHERE i.outer_id=o.id) AS hit FROM exists_outer o ORDER BY o.id")
              match result with
              | ResultSet(_, rows) ->
                  Expect.equal rows.Length 50 "every outer row is returned"
                  Expect.isTrue (rows |> List.mapi (fun index row -> row.[1] = Some(if index < 25 then "1" else "0")) |> List.forall id) "only the first 25 keys have matches"
              | other -> failtestf "expected correlated EXISTS rows, got %A" other
              Expect.isLessThan examined 200L "the indexed EXISTS path does not group or scan all inner rows"
              let distinctResult, distinctExamined =
                  withExaminedRows (fun () ->
                      runDefault store "SELECT o.id, EXISTS(SELECT DISTINCT i.id+0 FROM exists_inner i WHERE i.outer_id=o.id) AS hit FROM exists_outer o ORDER BY o.id")
              Expect.equal distinctResult result "DISTINCT preserves EXISTS membership"
              Expect.isLessThan distinctExamined 200L "DISTINCT EXISTS uses indexed membership"
              for groupClause in [ "GROUP BY i.outer_id"; "GROUP BY outer_id LIMIT 1"
                                   "GROUP BY (i.outer_id IS NULL)"; "GROUP BY (outer_id IS NOT NULL) LIMIT 1"
                                   "GROUP BY NOT (i.outer_id IS NULL)"
                                   "GROUP BY (i.outer_id <=> NULL)"
                                   "GROUP BY (NULL <=> outer_id) LIMIT 1"
                                   "GROUP BY NOT (i.outer_id <=> NULL) OR (i.id IS NOT NULL)"
                                   "GROUP BY (i.outer_id IS NULL) OR (i.id IS NOT NULL)"
                                   "GROUP BY (i.outer_id IS NOT NULL) AND NOT (i.id IS NULL) LIMIT 1" ] do
                  let groupedResult, groupedExamined =
                      withExaminedRows (fun () ->
                          runDefault store ("SELECT o.id, EXISTS(SELECT 1 FROM exists_inner i WHERE i.outer_id=o.id " + groupClause + ") AS hit FROM exists_outer o ORDER BY o.id"))
                  Expect.equal groupedResult result "grouped EXISTS preserves membership"
                  Expect.isLessThan groupedExamined 200L "grouped EXISTS uses indexed membership"
              let coercedResult, coercedExamined =
                  withExaminedRows (fun () ->
                      runDefault store "SELECT o.id, EXISTS(SELECT 1 FROM exists_inner i WHERE i.outer_id=o.id GROUP BY NOT i.outer_id) AS hit FROM exists_outer o ORDER BY o.id")
              Expect.equal coercedResult result "raw-column Boolean coercion preserves membership"
              Expect.isGreaterThan coercedExamined 500L "coercing a raw column retains normal evaluation"
              for projection in [ "i.outer_id AS group_key"; "i.outer_id IS NULL AS group_key" ] do
                  let aliasedResult, aliasedExamined =
                      withExaminedRows (fun () ->
                          runDefault store ("SELECT o.id, EXISTS(SELECT " + projection + " FROM exists_inner i WHERE i.outer_id=o.id GROUP BY group_key) AS hit FROM exists_outer o ORDER BY o.id"))
                  Expect.equal aliasedResult result "a safe projection alias preserves grouped EXISTS membership"
                  Expect.isLessThan aliasedExamined 200L "an inner-only grouping alias uses indexed membership"
              let coercingAlias, coercingAliasExamined =
                  withExaminedRows (fun () ->
                      runDefault store "SELECT o.id, EXISTS(SELECT NOT i.outer_id AS group_key FROM exists_inner i WHERE i.outer_id=o.id GROUP BY group_key) AS hit FROM exists_outer o ORDER BY o.id")
              Expect.equal coercingAlias result "a coercing grouping alias preserves membership"
              Expect.isGreaterThan coercingAliasExamined 500L "a coercing grouping alias retains normal evaluation"
              for havingClause in
                  [ "HAVING COUNT(*)>0"; "HAVING 0<COUNT(*)"
                    "GROUP BY i.outer_id HAVING COUNT(*)>=1"
                    "GROUP BY i.outer_id HAVING 1<=COUNT(*)"
                    "HAVING COUNT(*)<>0"; "GROUP BY i.outer_id HAVING 0!=COUNT(*)" ] do
                  let havingResult, havingExamined =
                      withExaminedRows (fun () ->
                          runDefault store ("SELECT o.id, EXISTS(SELECT 1 FROM exists_inner i WHERE i.outer_id=o.id " + havingClause + ") AS hit FROM exists_outer o ORDER BY o.id"))
                  Expect.equal havingResult result "positive COUNT HAVING preserves EXISTS membership"
                  Expect.isLessThan havingExamined 200L "positive COUNT HAVING uses indexed membership"
              let zeroCountResult, zeroCountExamined =
                  withExaminedRows (fun () ->
                      runDefault store "SELECT o.id, EXISTS(SELECT 1 FROM exists_inner i WHERE i.outer_id=o.id HAVING COUNT(*)=0) AS hit FROM exists_outer o ORDER BY o.id")
              match zeroCountResult with
              | ResultSet(_, rows) ->
                  Expect.isTrue (rows |> List.mapi (fun index row -> row.[1] = Some(if index < 25 then "0" else "1")) |> List.forall id) "zero-count HAVING reverses membership"
              | other -> failtestf "expected zero-count HAVING rows, got %A" other
              Expect.isLessThan zeroCountExamined 200L "zero-count HAVING uses indexed membership"
              for havingClause in
                  [ "HAVING 0=COUNT(*)"; "HAVING COUNT(*)<1"; "HAVING 1>COUNT(*)"
                    "HAVING COUNT(*)<=0"; "HAVING 0>=COUNT(*)"
                    "GROUP BY i.outer_id HAVING COUNT(*)=0"
                    "GROUP BY i.outer_id HAVING COUNT(*)<1"
                    "GROUP BY i.outer_id HAVING 0>=COUNT(*)" ] do
                  let zeroResult, examined =
                      withExaminedRows (fun () ->
                          runDefault store ("SELECT o.id, EXISTS(SELECT 1 FROM exists_inner i WHERE i.outer_id=o.id " + havingClause + ") AS hit FROM exists_outer o ORDER BY o.id"))
                  match zeroResult with
                  | ResultSet(_, rows) ->
                      Expect.isTrue
                          (rows
                           |> List.mapi (fun index row ->
                               row.[1] = Some(if havingClause.StartsWith("GROUP BY") then "0" elif index < 25 then "0" else "1"))
                           |> List.forall id)
                          "zero-count HAVING preserves grouped or ungrouped membership"
                  | other -> failtestf "expected zero-count HAVING rows, got %A" other
                  Expect.isLessThan examined 200L "zero-count HAVING uses indexed count"
              for having, matches in [ "COUNT(*)>19", true; "COUNT(*)=20", true
                                       "20<=COUNT(*)", true; "COUNT(*)<>20", false ] do
                  let sql =
                      "SELECT o.id,EXISTS(SELECT 1 FROM exists_inner i WHERE i.outer_id=o.id"
                      + " GROUP BY i.outer_id HAVING " + having + ") AS hit FROM exists_outer o ORDER BY o.id"
                  let thresholdResult, examined = withExaminedRows (fun () -> runDefault store sql)
                  match thresholdResult with
                  | ResultSet(_, rows) ->
                      Expect.isTrue
                          (rows
                           |> List.mapi (fun index row ->
                               row.[1] = Some(if index < 25 && matches then "1" else "0"))
                           |> List.forall id)
                          sql
                  | other -> failtestf "%s returned %A" sql other
                  Expect.isLessThan examined 200L "fixed grouping key uses indexed COUNT threshold"
              let combinedSql =
                  "SELECT o.id,EXISTS(SELECT 1 FROM exists_inner i WHERE i.outer_id=o.id"
                  + " HAVING COUNT(*)>19 AND COUNT(*)<21) AS hit FROM exists_outer o ORDER BY o.id"
              let combinedResult, combinedExamined = withExaminedRows (fun () -> runDefault store combinedSql)
              match combinedResult with
              | ResultSet(_, rows) ->
                  Expect.isTrue
                      (rows
                       |> List.mapi (fun index row -> row.[1] = Some(if index < 25 then "1" else "0"))
                       |> List.forall id)
                      "the combined COUNT bounds preserve membership"
              | other -> failtestf "expected combined COUNT HAVING rows, got %A" other
              Expect.isLessThan combinedExamined 200L "combined COUNT bounds use indexed counts"
              for grouping in [ ""; " GROUP BY i.outer_id" ] do
                  let negatedSql =
                      "SELECT o.id,EXISTS(SELECT 1 FROM exists_inner i WHERE i.outer_id=o.id"
                      + grouping
                      + " HAVING NOT (COUNT(*)<=19 OR COUNT(*)>=21)) AS hit FROM exists_outer o ORDER BY o.id"
                  let negatedResult, negatedExamined = withExaminedRows (fun () -> runDefault store negatedSql)
                  Expect.equal negatedResult combinedResult "negated COUNT bounds preserve membership"
                  Expect.isLessThan negatedExamined 200L "negated COUNT bounds use indexed counts"
                  let betweenSql =
                      "SELECT o.id,EXISTS(SELECT 1 FROM exists_inner i WHERE i.outer_id=o.id"
                      + grouping
                      + " HAVING COUNT(*) BETWEEN 19 AND 21) AS hit FROM exists_outer o ORDER BY o.id"
                  let betweenResult, betweenExamined = withExaminedRows (fun () -> runDefault store betweenSql)
                  Expect.equal betweenResult combinedResult "BETWEEN COUNT bounds preserve membership"
                  Expect.isLessThan betweenExamined 200L "BETWEEN COUNT bounds use indexed counts"
                  let inSql =
                      "SELECT o.id,EXISTS(SELECT 1 FROM exists_inner i WHERE i.outer_id=o.id"
                      + grouping
                      + " HAVING COUNT(*) IN (19,20,21)) AS hit FROM exists_outer o ORDER BY o.id"
                  let inResult, inExamined = withExaminedRows (fun () -> runDefault store inSql)
                  Expect.equal inResult combinedResult "IN COUNT bounds preserve membership"
                  Expect.isLessThan inExamined 200L "IN COUNT bounds use indexed counts"
                  let truthSql =
                      "SELECT o.id,EXISTS(SELECT 1 FROM exists_inner i WHERE i.outer_id=o.id"
                      + grouping + " HAVING COUNT(*) IS TRUE) AS hit FROM exists_outer o ORDER BY o.id"
                  let truthResult, truthExamined = withExaminedRows (fun () -> runDefault store truthSql)
                  Expect.equal truthResult result "COUNT truth test preserves membership"
                  Expect.isLessThan truthExamined 200L "COUNT truth test uses indexed counts"
              for projection in [ "i.id"; "i.outer_id"; "i.*"; "*"
                                  "i.outer_id IS NULL"; "i.outer_id IS NOT NULL"
                                  "i.outer_id <=> NULL"; "NOT (i.outer_id IS NULL)" ] do
                  let projectedResult, projectedExamined =
                      withExaminedRows (fun () ->
                          runDefault store ("SELECT o.id, EXISTS(SELECT " + projection + " FROM exists_inner i WHERE i.outer_id=o.id GROUP BY i.outer_id) AS hit FROM exists_outer o ORDER BY o.id"))
                  Expect.equal projectedResult result "grouped EXISTS ignores a plain inner projection"
                  Expect.isLessThan projectedExamined 200L "grouped projected EXISTS uses indexed membership"
              let coercedProjection, coercedProjectionExamined =
                  withExaminedRows (fun () ->
                      runDefault store "SELECT o.id, EXISTS(SELECT NOT i.outer_id FROM exists_inner i WHERE i.outer_id=o.id GROUP BY i.outer_id) AS hit FROM exists_outer o ORDER BY o.id")
              Expect.equal coercedProjection result "a coercing grouped projection preserves membership"
              Expect.isGreaterThan coercedProjectionExamined 500L "coercing grouped projections retain normal evaluation"
              match runDefault store "SELECT EXISTS(SELECT i.missing IS NULL FROM exists_inner i WHERE i.outer_id=1 GROUP BY i.outer_id)" with
              | Err(1054, _) -> ()
              | other -> failtestf "expected unknown grouped EXISTS projection column, got %A" other
              match runDefault store "SELECT EXISTS(SELECT 1 FROM exists_inner i WHERE i.outer_id=1 GROUP BY i.missing)" with
              | Err(1054, _) -> ()
              | other -> failtestf "expected unknown GROUP BY column in EXISTS, got %A" other
              let orderedResult, orderedExamined =
                  withExaminedRows (fun () ->
                      runDefault store "SELECT o.id, EXISTS(SELECT 1 FROM exists_inner i WHERE i.outer_id=o.id ORDER BY i.id DESC) AS hit FROM exists_outer o ORDER BY o.id")
              Expect.equal orderedResult result "ORDER BY does not change EXISTS membership"
              Expect.isLessThan orderedExamined 200L "ordered EXISTS uses indexed membership"
              for orderClause in [ "ORDER BY outer_id DESC"; "ORDER BY i.id DESC,outer_id"
                                   "ORDER BY i.id+1 DESC"; "ORDER BY ABS(i.id) DESC,outer_id+1" ] do
                  let bareResult, bareExamined =
                      withExaminedRows (fun () ->
                          runDefault store ("SELECT o.id, EXISTS(SELECT 1 FROM exists_inner i WHERE i.outer_id=o.id " + orderClause + ") AS hit FROM exists_outer o ORDER BY o.id"))
                  Expect.equal bareResult result "inner-column ordering preserves EXISTS membership"
                  Expect.isLessThan bareExamined 200L "inner-column ordering uses indexed membership"
              Expect.equal
                  (runDefault store "SELECT o.id, EXISTS(SELECT 1 AS outer_id FROM exists_inner i WHERE i.outer_id=o.id ORDER BY outer_id) AS hit FROM exists_outer o ORDER BY o.id")
                  result
                  "projection aliases retain their normal ORDER BY binding"
              Expect.equal
                  (runDefault store "SELECT o.id, EXISTS(SELECT 1 AS outer_id FROM exists_inner i WHERE i.outer_id=o.id ORDER BY outer_id+1) AS hit FROM exists_outer o ORDER BY o.id")
                  result
                  "computed projection aliases retain their normal ORDER BY binding"
              let orderedLimitedResult, orderedLimitedExamined =
                  withExaminedRows (fun () ->
                      runDefault store "SELECT o.id, EXISTS(SELECT 1 FROM exists_inner i WHERE i.outer_id=o.id ORDER BY i.id DESC LIMIT 1) AS hit FROM exists_outer o ORDER BY o.id")
              Expect.equal orderedLimitedResult result "ORDER BY with LIMIT 1 preserves EXISTS membership"
              Expect.isLessThan orderedLimitedExamined 200L "ordered limited EXISTS uses indexed membership"
              match runDefault store "SELECT EXISTS(SELECT 1 FROM exists_inner i WHERE i.outer_id=1 ORDER BY i.missing)" with
              | Err(1054, _) -> ()
              | other -> failtestf "expected unknown ORDER BY column in EXISTS, got %A" other
              for limitClause in [ "LIMIT 1 OFFSET 0"; "LIMIT 0, 1" ] do
                  let result, examined =
                      withExaminedRows (fun () ->
                          runDefault store ("SELECT o.id, EXISTS(SELECT 1 FROM exists_inner i WHERE i.outer_id=o.id " + limitClause + ") AS hit FROM exists_outer o ORDER BY o.id"))
                  match result with
                  | ResultSet(_, rows) ->
                      Expect.equal rows.Length 50 "zero-offset EXISTS retains every outer row"
                      Expect.isTrue (rows |> List.mapi (fun index row -> row.[1] = Some(if index < 25 then "1" else "0")) |> List.forall id) "zero-offset EXISTS preserves membership"
                  | other -> failtestf "expected zero-offset EXISTS rows, got %A" other
                  Expect.isLessThan examined 200L "literal zero offset uses indexed EXISTS membership"
              Expect.equal
                  (runDefault store "SELECT o.id FROM exists_outer o WHERE EXISTS(SELECT 1 FROM exists_inner i WHERE i.outer_id=o.id LIMIT 0)")
                  (ResultSet([ "id" ], []))
                  "LIMIT 0 still uses ordinary EXISTS semantics"
              Expect.equal
                  (runDefault store "SELECT o.id,EXISTS(SELECT i.id FROM exists_inner i WHERE i.outer_id=o.id) AS hit FROM exists_outer o WHERE o.id IN (1,50) ORDER BY o.id")
                  (ResultSet([ "id"; "hit" ], [ [ Some "1"; Some "1" ]; [ Some "50"; Some "0" ] ]))
                  "a qualified column projection does not require reading its value for EXISTS"
              let bareResult, bareExamined =
                  withExaminedRows (fun () ->
                      runDefault store "SELECT o.id,EXISTS(SELECT id FROM exists_inner i WHERE i.outer_id=o.id) AS hit FROM exists_outer o ORDER BY o.id")
              match bareResult with
              | ResultSet(_, rows) ->
                  Expect.equal rows.Length 50 "bare projected column preserves outer rows"
                  Expect.isTrue (rows |> List.mapi (fun index row -> row.[1] = Some(if index < 25 then "1" else "0")) |> List.forall id) "bare projection preserves EXISTS values"
              | other -> failtestf "expected bare-column EXISTS rows, got %A" other
              Expect.isLessThan bareExamined 200L "bare inner projection uses the indexed EXISTS path"
              let expressionResult, expressionExamined =
                  withExaminedRows (fun () ->
                      runDefault store "SELECT o.id,EXISTS(SELECT i.id+0 FROM exists_inner i WHERE i.outer_id=o.id) AS hit FROM exists_outer o ORDER BY o.id")
              match expressionResult with
              | ResultSet(_, rows) ->
                  Expect.equal rows.Length 50 "expression projection preserves outer rows"
                  Expect.isTrue (rows |> List.mapi (fun index row -> row.[1] = Some(if index < 25 then "1" else "0")) |> List.forall id) "expression projection preserves EXISTS values"
              | other -> failtestf "expected expression-projection EXISTS rows, got %A" other
              Expect.isLessThan expressionExamined 200L "validated expression projection uses the indexed EXISTS path"
              match runDefault store "SELECT EXISTS(SELECT 1/0 FROM exists_inner i WHERE i.outer_id=1)" with
              | ResultSet(_, [ [ Some "1" ] ]) -> ()
              | other -> failtestf "expected a true EXISTS without evaluating division, got %A" other
              match runDefault store "SELECT EXISTS(SELECT DISTINCT 1/0 FROM exists_inner i WHERE i.outer_id=1)" with
              | ResultSet(_, [ [ Some "1" ] ]) -> ()
              | other -> failtestf "expected a true DISTINCT EXISTS without evaluating division, got %A" other
              Expect.equal
                  (runDefault store "SELECT o.id,EXISTS(SELECT o.id FROM exists_inner i WHERE i.outer_id=o.id) AS hit FROM exists_outer o WHERE o.id IN (1,50) ORDER BY o.id")
                  (ResultSet([ "id"; "hit" ], [ [ Some "1"; Some "1" ]; [ Some "50"; Some "0" ] ]))
                  "an outer-qualified projection keeps ordinary correlated binding"
              Expect.equal
                  (runDefault store "SELECT o.id,EXISTS(SELECT o.id+1 FROM exists_inner i WHERE i.outer_id=o.id) AS hit FROM exists_outer o WHERE o.id IN (1,50) ORDER BY o.id")
                  (ResultSet([ "id"; "hit" ], [ [ Some "1"; Some "1" ]; [ Some "50"; Some "0" ] ]))
                  "an outer-dependent expression projection keeps ordinary correlated binding"
              match runDefault store "SELECT EXISTS(SELECT i.missing FROM exists_inner i WHERE i.outer_id=1)" with
              | Err(1054, _) -> ()
              | other -> failtestf "expected unknown EXISTS projection column, got %A" other
              match runDefault store "SELECT EXISTS(SELECT DISTINCT i.missing FROM exists_inner i WHERE i.outer_id=1)" with
              | Err(1054, _) -> ()
              | other -> failtestf "expected unknown DISTINCT EXISTS projection column, got %A" other
              match runDefault store "SELECT EXISTS(SELECT missing FROM exists_inner i WHERE i.outer_id=1)" with
              | Err(1054, _) -> ()
              | other -> failtestf "expected unknown bare EXISTS projection column, got %A" other
              match runDefault store "SELECT EXISTS(SELECT i.missing+0 FROM exists_inner i WHERE i.outer_id=1)" with
              | Err(1054, _) -> ()
              | other -> failtestf "expected unknown EXISTS expression column, got %A" other
              Expect.equal
                  (runDefault store "SELECT o.id FROM exists_outer o WHERE o.id=50 AND EXISTS(SELECT COUNT(*) FROM exists_inner i WHERE i.outer_id=o.id)")
                  (ResultSet([ "id" ], [ [ Some "50" ] ]))
                  "aggregate EXISTS remains true even when its source has no matching rows"

          testCase "source-free correlated scalar projection keeps SELECT boundaries"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE scalar_outer (id INT PRIMARY KEY, label VARCHAR(10) NULL)" |> ignore
              runDefault store "INSERT INTO scalar_outer VALUES (1,'one'),(2,NULL)" |> ignore
              Expect.equal
                  (runDefault store "SELECT o.id,(SELECT o.id+0) AS numeric_value,(SELECT o.label) AS text_value,(SELECT o.id LIMIT 0) AS limited,(SELECT o.id WHERE 0) AS filtered FROM scalar_outer o ORDER BY o.id")
                  (ResultSet(
                      [ "id"; "numeric_value"; "text_value"; "limited"; "filtered" ],
                      [ [ Some "1"; Some "1"; Some "one"; Some "1"; None ]
                        [ Some "2"; Some "2"; None; Some "2"; None ] ]))
                  "direct evaluation preserves per-row values and MySQL's reduced LIMIT boundary"
              Expect.equal
                  (runDefault store "SELECT (SELECT COUNT(*)) AS total")
                  (ResultSet([ "total" ], [ [ Some "1" ] ]))
                  "source-free aggregate still materializes"
              Expect.equal
                  (runDefault store "SELECT o.id,(SELECT o.id+0 WHERE o.id % 2 = 0) AS filtered FROM scalar_outer o ORDER BY o.id")
                  (ResultSet([ "id"; "filtered" ], [ [ Some "1"; None ]; [ Some "2"; Some "2" ] ]))
                  "filtered source-free scalar evaluates against each outer row"
              Expect.equal
                  (runDefault store "SELECT o.id,(SELECT 1 WHERE o.id % 2 = 0) AS filtered FROM scalar_outer o ORDER BY o.id")
                  (ResultSet([ "id"; "filtered" ], [ [ Some "1"; None ]; [ Some "2"; Some "1" ] ]))
                  "filtered literal scalar keeps its row-dependent empty result"
              match runDefault store "SELECT (SELECT 1 WHERE o.missing=0) FROM scalar_outer o" with
              | Err(1054, _) -> ()
              | other -> failtestf "expected unknown filtered source-free condition, got %A" other
              match runDefault store "SELECT (SELECT o.missing WHERE o.id=0) FROM scalar_outer o" with
              | Err(1054, _) -> ()
              | other -> failtestf "expected unknown filtered source-free projection, got %A" other
              match runDefault store "SELECT (SELECT o.missing) FROM scalar_outer o" with
              | Err(1054, _) -> ()
              | other -> failtestf "expected unknown source-free scalar column, got %A" other
              runDefault store "CREATE TABLE scalar_inner (id INT PRIMARY KEY, parent_id INT)" |> ignore
              runDefault store "INSERT INTO scalar_inner VALUES (1,1),(2,1),(3,2),(4,2)" |> ignore
              Expect.equal
                  (runDefault store "SELECT o.id,(SELECT COUNT(*) FROM scalar_inner i WHERE i.parent_id=o.id AND (SELECT i.id+o.id WHERE i.id % 2 = 0) IS NOT NULL) AS n FROM scalar_outer o ORDER BY o.id")
                  (ResultSet([ "id"; "n" ], [ [ Some "1"; Some "1" ]; [ Some "2"; Some "1" ] ]))
                  "nested filtered scalar binds the immediate and ancestor rows"
              Expect.equal
                  (runDefault store "SELECT o.id,q.n FROM scalar_outer o JOIN LATERAL (SELECT COUNT(*) AS n FROM scalar_inner i WHERE i.parent_id=o.id AND (SELECT i.id+o.id WHERE i.id % 2 = 0) IS NOT NULL) q ON TRUE ORDER BY o.id")
                  (ResultSet([ "id"; "n" ], [ [ Some "1"; Some "1" ]; [ Some "2"; Some "1" ] ]))
                  "repeated lateral evaluation preserves both outer bindings"
              Expect.equal
                  (runDefault store "SELECT o.id,(SELECT COUNT(*) FROM scalar_inner i WHERE i.parent_id=o.id AND (SELECT 1 WHERE (SELECT i.id+o.id WHERE i.id % 2 = 0) IS NOT NULL) IS NOT NULL) AS n FROM scalar_outer o ORDER BY o.id")
                  (ResultSet([ "id"; "n" ], [ [ Some "1"; Some "1" ]; [ Some "2"; Some "1" ] ]))
                  "three-level filtered scalar preserves ancestor bindings"
              for literal in [ "'matched'"; "1.5" ] do
                  let sql =
                      "SELECT o.id,(SELECT COUNT(*) FROM scalar_inner i WHERE i.parent_id=o.id "
                      + "AND (SELECT " + literal + " WHERE (SELECT i.id+o.id WHERE i.id % 2 = 0) IS NOT NULL) IS NOT NULL) AS n "
                      + "FROM scalar_outer o ORDER BY o.id"
                  Expect.equal
                      (runDefault store sql)
                      (ResultSet([ "id"; "n" ], [ [ Some "1"; Some "1" ]; [ Some "2"; Some "1" ] ]))
                      $"three-level {literal} projection preserves ancestor bindings"
              Expect.equal
                  (runDefault store "SELECT o.id,q.n FROM scalar_outer o JOIN LATERAL (SELECT COUNT(*) AS n FROM scalar_inner i WHERE i.parent_id=o.id AND (SELECT 1 WHERE (SELECT i.id+o.id WHERE i.id % 2 = 0) IS NOT NULL) IS NOT NULL) q ON TRUE ORDER BY o.id")
                  (ResultSet([ "id"; "n" ], [ [ Some "1"; Some "1" ]; [ Some "2"; Some "1" ] ]))
                  "repeated three-level lateral evaluation retains ancestor bindings"
              match runDefault store "SELECT o.id,(SELECT COUNT(*) FROM scalar_inner i WHERE i.parent_id=o.id AND (SELECT 1 WHERE (SELECT i.missing) IS NOT NULL) IS NOT NULL) FROM scalar_outer o" with
              | Err(1054, _) -> ()
              | other -> failtestf "expected unknown three-level scalar condition column, got %A" other
              match runDefault store "SELECT o.id,(SELECT COUNT(*) FROM scalar_inner i WHERE i.parent_id=o.id AND (SELECT i.missing WHERE i.id=0) IS NOT NULL) FROM scalar_outer o" with
              | Err(1054, _) -> ()
              | other -> failtestf "expected unknown nested filtered scalar column, got %A" other

          testCase "IN and NOT IN over BIGINT UNSIGNED candidates match across signedness"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE u_candidates (id BIGINT UNSIGNED)" |> ignore
              runDefault store "CREATE TABLE u_probes (label VARCHAR(5), u BIGINT UNSIGNED, s BIGINT)" |> ignore
              runDefault store "INSERT INTO u_candidates VALUES (1), (9223372036854775808), (18446744073709551615)" |> ignore
              runDefault store "INSERT INTO u_probes VALUES ('one', 1, 1), ('big', 9223372036854775808, -1), ('max', 18446744073709551615, NULL), ('miss', 2, 2)" |> ignore

              match runDefault store "SELECT label, u IN (SELECT id FROM u_candidates) AS by_u, s IN (SELECT id FROM u_candidates) AS by_s, s NOT IN (SELECT id FROM u_candidates) AS not_s FROM u_probes ORDER BY label" with
              | ResultSet(_, rows) ->
                  Expect.equal
                      rows
                      [ [ Some "big"; Some "1"; Some "0"; Some "1" ]
                        [ Some "max"; Some "1"; None; None ]
                        [ Some "miss"; Some "0"; Some "0"; Some "1" ]
                        [ Some "one"; Some "1"; Some "1"; Some "0" ] ]
                      "signed 1 matches unsigned 1, -1 never matches the unsigned maximum, and NULL stays unknown"
              | other -> failtestf "expected unsigned IN results, got %A" other

          testCase "IN (SELECT ...): a non-correlated subquery's first column is the candidate set"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE users (id INT, name VARCHAR(10))" |> ignore
              runDefault store "CREATE TABLE posts (user_id INT)" |> ignore
              runDefault store "INSERT INTO users VALUES (1, 'alice'), (2, 'bob')" |> ignore
              runDefault store "INSERT INTO posts VALUES (1)" |> ignore

              match runDefault store "SELECT name FROM users WHERE id IN (SELECT user_id FROM posts)" with
              | ResultSet([ "name" ], [ [ Some "alice" ] ]) -> ()
              | other -> failtestf "expected only alice, got %A" other

          testCase "IN rejects a subquery that returns more than one column"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE t (a INT, b INT)" |> ignore
              runDefault store "INSERT INTO t VALUES (1, 2)" |> ignore

              match runDefault store "SELECT 1 IN (SELECT a, b FROM t)" with
              | Err(1241, "Operand should contain 1 column(s)") -> ()
              | other -> failtestf "expected MySQL error 1241, got %A" other

          testCase "NOT IN (SELECT ...)"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE users (id INT, name VARCHAR(10))" |> ignore
              runDefault store "CREATE TABLE posts (user_id INT)" |> ignore
              runDefault store "INSERT INTO users VALUES (1, 'alice'), (2, 'bob')" |> ignore
              runDefault store "INSERT INTO posts VALUES (1)" |> ignore

              match runDefault store "SELECT name FROM users WHERE id NOT IN (SELECT user_id FROM posts)" with
              | ResultSet([ "name" ], [ [ Some "bob" ] ]) -> ()
              | other -> failtestf "expected only bob, got %A" other

          testCase "NULL NOT IN (SELECT ...) survives when the subquery has no rows"
          <| fun _ ->
              // `NULL IN (<empty set>)` is FALSE, not UNKNOWN, so
              // `NOT IN` against an empty subquery must be TRUE
              // regardless of `v`'s own NULL-ness — the subquery has
              // to run before any NULL short-circuit.
              let store = newStore ()
              runDefault store "CREATE TABLE t (id INT, v INT)" |> ignore
              runDefault store "CREATE TABLE empty_t (id INT)" |> ignore
              runDefault store "INSERT INTO t VALUES (1, NULL), (2, 5)" |> ignore

              match runDefault store "SELECT id FROM t WHERE v NOT IN (SELECT id FROM empty_t) ORDER BY id" with
              | ResultSet([ "id" ], rows) -> Expect.equal rows [ [ Some "1" ]; [ Some "2" ] ] "both rows survive against an empty candidate set"
              | other -> failtestf "expected both rows to survive NOT IN against an empty subquery, got %A" other

          testCase "quantified comparisons fold empty inputs and NULLs with MySQL's three-valued logic"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE empty_values (n INT)" |> ignore
              runDefault store "CREATE TABLE values_with_null (n INT)" |> ignore
              runDefault store "INSERT INTO values_with_null VALUES (NULL), (5)" |> ignore

              match
                  runDefault
                      store
                      "SELECT 5 = ANY (SELECT n FROM empty_values), 5 = ALL (SELECT n FROM empty_values), NULL = ANY (SELECT n FROM empty_values), NULL = ALL (SELECT n FROM empty_values)"
              with
              | ResultSet(_, [ [ Some "0"; Some "1"; Some "0"; Some "1" ] ]) -> ()
              | other -> failtestf "expected quantified empty-set identities, got %A" other

              match
                  runDefault
                      store
                      "SELECT 5 = SOME (SELECT n FROM values_with_null), 5 = ALL (SELECT n FROM values_with_null), 5 <> ANY (SELECT n FROM values_with_null), 5 <> ALL (SELECT n FROM values_with_null)"
              with
              | ResultSet(_, [ [ Some "1"; None; None; Some "0" ] ]) -> ()
              | other -> failtestf "expected quantified NULL propagation, got %A" other

          testCase "quantified comparisons preserve correlation, coercion, collation, and the one-column requirement"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE outer_rows (id INT)" |> ignore
              runDefault store "CREATE TABLE inner_rows (owner_id INT, value INT)" |> ignore
              runDefault store "INSERT INTO outer_rows VALUES (1), (2), (3)" |> ignore
              runDefault store "INSERT INTO inner_rows VALUES (1, 1), (1, 2), (2, NULL), (2, 3)" |> ignore
              runDefault store "CREATE TABLE binary_text (s VARCHAR(10) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin)" |> ignore
              runDefault store "INSERT INTO binary_text VALUES ('A'), ('a')" |> ignore
              runDefault store "CREATE TABLE enum_text (s ENUM('red', 'blue'))" |> ignore
              runDefault store "INSERT INTO enum_text VALUES ('red')" |> ignore
              runDefault store "CREATE TABLE pairs (a INT, b INT)" |> ignore
              runDefault store "INSERT INTO pairs VALUES (1, 2)" |> ignore

              match
                  runDefault
                      store
                      "SELECT id, id = ANY (SELECT value FROM inner_rows WHERE owner_id = outer_rows.id), id < ALL (SELECT value FROM inner_rows WHERE owner_id = outer_rows.id) FROM outer_rows ORDER BY id"
              with
              | ResultSet(_, rows) ->
                  Expect.equal rows [ [ Some "1"; Some "1"; Some "0" ]; [ Some "2"; None; None ]; [ Some "3"; Some "0"; Some "1" ] ] "each outer row evaluates its own candidate set"
              | other -> failtestf "expected correlated quantified results, got %A" other

              match runDefault store "SELECT s, s = ANY (SELECT 'a') FROM binary_text ORDER BY s" with
              | ResultSet(_, [ [ Some "A"; Some "0" ]; [ Some "a"; Some "1" ] ]) -> ()
              | other -> failtestf "expected the left column collation to govern equality, got %A" other

              match runDefault store "SELECT 'A' = ANY (SELECT s FROM binary_text WHERE s = 'a'), 'A' < ANY (SELECT s FROM binary_text WHERE s = 'a')" with
              | ResultSet(_, [ [ Some "0"; Some "1" ] ]) -> ()
              | other -> failtestf "expected the subquery column collation to govern comparison, got %A" other

              match runDefault store "SELECT 'A' = ANY (SELECT s COLLATE utf8mb4_0900_ai_ci FROM binary_text WHERE s = 'a')" with
              | ResultSet(_, [ [ Some "1" ] ]) -> ()
              | other -> failtestf "expected the projected COLLATE to override the subquery column collation, got %A" other

              match runDefault store "SELECT 1 = ANY (SELECT s FROM enum_text)" with
              | ResultSet(_, [ [ Some "1" ] ]) -> ()
              | other -> failtestf "expected an ENUM subquery result to retain its ordinal comparison, got %A" other

              match runDefault store "SELECT 'A' = ANY (SELECT s FROM (SELECT s FROM binary_text WHERE s = 'a') AS derived_binary), 1 = ANY (SELECT s FROM (SELECT s FROM enum_text) AS derived_enum)" with
              | ResultSet(_, [ [ Some "0"; Some "1" ] ]) -> ()
              | other -> failtestf "expected derived subquery columns to retain collation and ENUM metadata, got %A" other

              match runDefault store "SELECT 'A' = ANY (SELECT d FROM (SELECT s COLLATE utf8mb4_0900_ai_ci AS d FROM binary_text WHERE s = 'a') AS derived_collated)" with
              | ResultSet(_, [ [ Some "1" ] ]) -> ()
              | other -> failtestf "expected a derived projected COLLATE to govern comparison, got %A" other

              runDefault store "CREATE VIEW binary_view AS SELECT s FROM binary_text WHERE s = 'a'" |> ignore
              runDefault store "CREATE VIEW enum_view AS SELECT s FROM enum_text" |> ignore
              runDefault store "CREATE VIEW collated_binary_view AS SELECT s COLLATE utf8mb4_0900_ai_ci AS d FROM binary_text WHERE s = 'a'" |> ignore

              match runDefault store "SELECT 'A' = ANY (SELECT s FROM binary_view), 1 = ANY (SELECT s FROM enum_view)" with
              | ResultSet(_, [ [ Some "0"; Some "1" ] ]) -> ()
              | other -> failtestf "expected view subquery columns to retain collation and ENUM metadata, got %A" other

              match runDefault store "SELECT 'A' = ANY (SELECT d FROM collated_binary_view)" with
              | ResultSet(_, [ [ Some "1" ] ]) -> ()
              | other -> failtestf "expected a view projected COLLATE to govern comparison, got %A" other

              match runDefault store "WITH binary_cte AS (SELECT s FROM binary_text WHERE s = 'a'), enum_cte AS (SELECT s FROM enum_text) SELECT 'A' = ANY (SELECT s FROM binary_cte), 1 = ANY (SELECT s FROM enum_cte)" with
              | ResultSet(_, [ [ Some "0"; Some "1" ] ]) -> ()
              | other -> failtestf "expected CTE subquery columns to retain collation and ENUM metadata, got %A" other

              match runDefault store "WITH collated_cte AS (SELECT s COLLATE utf8mb4_0900_ai_ci AS d FROM binary_text WHERE s = 'a') SELECT 'A' = ANY (SELECT d FROM collated_cte)" with
              | ResultSet(_, [ [ Some "1" ] ]) -> ()
              | other -> failtestf "expected a CTE projected COLLATE to govern comparison, got %A" other

              match runDefault store "SELECT 2 = ANY (SELECT '2')" with
              | ResultSet(_, [ [ Some "1" ] ]) -> ()
              | other -> failtestf "expected numeric coercion to match, got %A" other

              match runDefault store "SELECT 1 = ANY (SELECT a, b FROM pairs)" with
              | Err(1241, "Operand should contain 1 column(s)") -> ()
              | other -> failtestf "expected MySQL error 1241, got %A" other

              match runDefault store "CREATE TABLE generated_quantified (n INT, q INT GENERATED ALWAYS AS (n = ANY (SELECT n FROM outer_rows)))" with
              | Err(3102, "Expression of generated column 'q' contains a disallowed function.") -> ()
              | other -> failtestf "expected MySQL error 3102, got %A" other

          testCase "quantified comparisons support every ordered comparison operator"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE values_to_compare (n INT)" |> ignore
              runDefault store "INSERT INTO values_to_compare VALUES (1), (2), (3)" |> ignore

              match
                  runDefault
                      store
                      "SELECT 2 = ANY (SELECT n FROM values_to_compare), 2 <> ALL (SELECT n FROM values_to_compare), 2 < ANY (SELECT n FROM values_to_compare), 2 <= ALL (SELECT n FROM values_to_compare WHERE n >= 2), 2 > SOME (SELECT n FROM values_to_compare), 2 >= ALL (SELECT n FROM values_to_compare WHERE n <= 2)"
              with
              | ResultSet(_, [ [ Some "1"; Some "0"; Some "1"; Some "1"; Some "1"; Some "1" ] ]) -> ()
              | other -> failtestf "expected every quantified comparison operator to agree with MySQL, got %A" other

          testCase "typed equality quantifiers preserve exact values and NULL dominance"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE typed_values (i BIGINT, d DECIMAL(30,10), s VARCHAR(10) COLLATE utf8mb4_bin)" |> ignore

              runDefault
                  store
                  "INSERT INTO typed_values VALUES (9007199254740992, 1.0000000001, 'A'), (9007199254740993, 1.0000000002, 'a'), (NULL, NULL, NULL)"
              |> ignore

              match
                  runDefault
                      store
                      ("SELECT 9007199254740992 = ALL (SELECT i FROM typed_values), "
                       + "9007199254740992 <> ANY (SELECT i FROM typed_values), "
                       + "9007199254740992 <> ALL (SELECT i FROM typed_values), "
                       + "CAST(1.0000000001 AS DECIMAL(30,10)) = ALL (SELECT d FROM typed_values WHERE d IS NOT NULL), "
                       + "'A' <> ANY (SELECT s FROM typed_values), "
                       + "'A' = ALL (SELECT s FROM typed_values WHERE s = 'A')")
              with
              | ResultSet(_, [ [ Some "0"; Some "1"; Some "0"; Some "0"; Some "1"; Some "1" ] ]) -> ()
              | other -> failtestf "expected typed quantified equality semantics, got %A" other

          testCase "scalar subquery: (SELECT ...) used as a value, zero rows is NULL, one row is that value"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE users (id INT, name VARCHAR(10))" |> ignore
              runDefault store "CREATE TABLE posts (id INT, user_id INT)" |> ignore
              runDefault store "INSERT INTO users VALUES (1, 'alice'), (2, 'bob')" |> ignore
              runDefault store "INSERT INTO posts VALUES (1, 1), (2, 1)" |> ignore

              let sql = "SELECT name, (SELECT COUNT(*) FROM posts WHERE posts.user_id = users.id) AS n FROM users ORDER BY name"

              match runDefault store sql with
              | ResultSet([ "name"; "n" ], rows) ->
                  Expect.equal rows [ [ Some "alice"; Some "2" ]; [ Some "bob"; Some "0" ] ] "correlated scalar subquery per row"
              | other -> failtestf "expected a per-row correlated count, got %A" other

          testCase "correlated COUNT rechecks residual predicates and empty inputs"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE users (id INT PRIMARY KEY)" |> ignore
              runDefault store "CREATE TABLE posts (id INT PRIMARY KEY, user_id INT, KEY ix_user (user_id))" |> ignore
              runDefault store "INSERT INTO users VALUES (1), (2), (3)" |> ignore
              runDefault store "INSERT INTO posts VALUES (1, 1), (2, 1), (3, 2)" |> ignore

              match
                  runDefault
                      store
                      "SELECT u.id, (SELECT COUNT(*) FROM posts p WHERE p.user_id = u.id AND p.id >= 2) FROM users u ORDER BY u.id"
              with
              | ResultSet(_, rows) ->
                  Expect.equal rows [ [ Some "1"; Some "1" ]; [ Some "2"; Some "1" ]; [ Some "3"; Some "0" ] ] "the complete predicate determines each count"
              | other -> failtestf "expected correlated counts, got %A" other

              match
                  runDefault
                      store
                      "SELECT (SELECT COUNT(*) FROM posts p WHERE p.user_id = u.id AND missing = 1) FROM users u WHERE u.id = 3"
              with
              | Err(1054, _) -> ()
              | other -> failtestf "expected an unknown-column error for an empty correlated input, got %A" other

          testCase "correlated materialized lookups preserve binary collation and NULL equality"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE outer_labels (id INT, label VARCHAR(10) COLLATE utf8mb4_bin)" |> ignore
              runDefault store "CREATE TABLE inner_labels (label VARCHAR(10) COLLATE utf8mb4_bin, KEY ix_label (label))" |> ignore
              runDefault store "INSERT INTO outer_labels VALUES (1, 'A'), (2, 'a'), (3, NULL)" |> ignore
              runDefault store "INSERT INTO inner_labels VALUES ('a'), (NULL)" |> ignore

              let expected = [ [ Some "1"; Some "0" ]; [ Some "2"; Some "1" ]; [ Some "3"; Some "0" ] ]

              let assertRows sql =
                  match runDefault store sql with
                  | ResultSet(_, rows) -> Expect.equal rows expected sql
                  | other -> failtestf "expected correlated materialized results, got %A" other

              assertRows
                  "SELECT o.id, EXISTS (SELECT 1 FROM (SELECT label AS candidate FROM inner_labels) d WHERE d.candidate = o.label) FROM outer_labels o ORDER BY o.id"

              assertRows
                  "WITH labels AS (SELECT label FROM inner_labels) SELECT o.id, EXISTS (SELECT 1 FROM labels d WHERE d.label = o.label) FROM outer_labels o ORDER BY o.id"

              assertRows
                  ("SELECT o.id, EXISTS (SELECT 1 FROM "
                   + "(SELECT candidate AS nested_candidate FROM "
                   + "(SELECT label AS candidate FROM inner_labels WHERE label IS NOT NULL) first) d "
                   + "WHERE d.nested_candidate = o.label) FROM outer_labels o ORDER BY o.id")

              assertRows
                  ("WITH first(candidate) AS (SELECT label FROM inner_labels WHERE label IS NOT NULL), "
                   + "labels(label) AS (SELECT candidate FROM first) "
                   + "SELECT o.id, EXISTS (SELECT 1 FROM labels d WHERE d.label = o.label) FROM outer_labels o ORDER BY o.id")

              match
                  runDefault
                      store
                      "SELECT o.id, (WITH labels AS (SELECT o.label AS label) SELECT COUNT(*) FROM labels d WHERE d.label = o.label) FROM outer_labels o ORDER BY o.id"
              with
              | ResultSet(_, rows) ->
                  Expect.equal
                      rows
                      [ [ Some "1"; Some "1" ]; [ Some "2"; Some "1" ]; [ Some "3"; Some "0" ] ]
                      "an outer-dependent CTE is rebuilt for each outer row"
              | other -> failtestf "expected correlated CTE results, got %A" other

          testCase "materialized correlated equality respects the effective collation"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE outer_labels (id INT PRIMARY KEY, label VARCHAR(10) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci)" |> ignore
              runDefault store "CREATE TABLE inner_labels (label VARCHAR(10) CHARACTER SET latin1 COLLATE latin1_bin)" |> ignore
              runDefault store "INSERT INTO outer_labels VALUES (1, 'A'), (2, 'B')" |> ignore
              runDefault store "INSERT INTO inner_labels VALUES ('a')" |> ignore

              for source in [ "(SELECT label FROM inner_labels) d"; "labels d" ] do
                  let prefix =
                      if source = "labels d" then
                          "WITH labels AS (SELECT label FROM inner_labels) "
                      else
                          ""
                  let sql =
                      prefix + "SELECT o.id, (SELECT COUNT(*) FROM " + source
                      + " WHERE d.label = o.label) FROM outer_labels o ORDER BY o.id"
                  match runDefault store sql with
                  | ResultSet(_, [ [ Some "1"; Some "1" ]; [ Some "2"; Some "0" ] ]) -> ()
                  | other -> failtestf "expected Unicode comparison collation for %s, got %A" source other

          testCase "correlated materialized lookup combines equality columns"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE outer_pairs (id INT, a INT, b VARCHAR(10) COLLATE utf8mb4_bin)" |> ignore
              runDefault store "CREATE TABLE inner_pairs (a INT, b VARCHAR(10) COLLATE utf8mb4_bin, active INT)" |> ignore
              runDefault store "INSERT INTO outer_pairs VALUES (1, 1, 'A'), (2, 1, 'a'), (3, 2, 'a'), (4, 1, NULL)" |> ignore
              runDefault store "INSERT INTO inner_pairs VALUES (1, 'A', 0), (1, 'a', 1), (2, 'a', 1), (1, NULL, 1)" |> ignore

              let expected = [ [ Some "1"; Some "0" ]; [ Some "2"; Some "1" ]; [ Some "3"; Some "1" ]; [ Some "4"; Some "0" ] ]

              for source in [ "(SELECT a, b, active FROM inner_pairs) d"; "pairs d" ] do
                  let prefix =
                      if source = "pairs d" then
                          "WITH pairs AS (SELECT a, b, active FROM inner_pairs) "
                      else
                          ""

                  let sql =
                      prefix
                      + "SELECT o.id, EXISTS (SELECT 1 FROM " + source
                      + " WHERE d.a = o.a AND d.b = o.b AND d.active = 1) "
                      + "FROM outer_pairs o ORDER BY o.id"

                  match runDefault store sql with
                  | ResultSet(_, rows) -> Expect.equal rows expected sql
                  | other -> failtestf "expected composite correlated results, got %A" other

          testCase "composite materialized probes avoid evaluating unrelated rows"
          <| fun _ ->
              let mutable touches = 0

              let touch values =
                  touches <- touches + 1
                  List.head values

              let registry = registerScalar "TOUCH" touch builtins
              let store = newStore ()
              runDefault store "CREATE TABLE outer_key (a INT, b INT)" |> ignore
              runDefault store "CREATE TABLE inner_keys (a INT, b INT, active INT)" |> ignore
              runDefault store "INSERT INTO outer_key VALUES (1, 99)" |> ignore

              [ 0 .. 99 ]
              |> List.map (fun b -> sprintf "(1, %d, 1)" b)
              |> String.concat ", "
              |> fun values -> runDefault store ("INSERT INTO inner_keys VALUES " + values)
              |> ignore

              let sql =
                  "SELECT EXISTS (SELECT 1 FROM "
                  + "(SELECT a, b, MAX(active) AS active FROM inner_keys GROUP BY a, b) d "
                  + "WHERE TOUCH(d.active) = 1 AND d.a = o.a AND d.b = o.b) FROM outer_key o"

              match run store registry sql with
              | ResultSet(_, [ [ Some "1" ] ]) -> ()
              | other -> failtestf "expected the matching pair, got %A" other

              Expect.isLessThan touches 10 "the residual predicate avoids the other 99 materialized rows"

          testCase "correlated numeric range narrows a grouped materialized source"
          <| fun _ ->
              let mutable touches = 0

              let touch values =
                  touches <- touches + 1
                  List.head values

              let registry = registerScalar "TOUCH" touch builtins
              let store = newStore ()
              runDefault store "CREATE TABLE outer_bound (min_b INT)" |> ignore
              runDefault store "CREATE TABLE inner_values (b INT, active INT)" |> ignore
              runDefault store "INSERT INTO outer_bound VALUES (99)" |> ignore

              [ 0 .. 99 ]
              |> List.map (fun b -> sprintf "(%d, 1)" b)
              |> String.concat ", "
              |> fun values -> runDefault store ("INSERT INTO inner_values VALUES " + values)
              |> ignore

              for prefix, source in
                  [ "", "(SELECT b, MAX(active) AS active FROM inner_values GROUP BY b) d"
                    "WITH grouped AS (SELECT b, MAX(active) AS active FROM inner_values GROUP BY b) ", "grouped d" ] do
                  touches <- 0

                  let sql =
                      prefix + "SELECT EXISTS (SELECT 1 FROM " + source
                      + " WHERE TOUCH(d.active) = 1 AND d.b >= o.min_b) FROM outer_bound o"

                  match run store registry sql with
                  | ResultSet(_, [ [ Some "1" ] ]) -> ()
                  | other -> failtestf "expected the matching numeric bound, got %A" other

                  Expect.isLessThan touches 10 "the residual predicate avoids lower materialized keys"

          testCase "materialized correlated IS NULL probes avoid unrelated rows"
          <| fun _ ->
              let mutable touches = 0
              let registry =
                  registerScalar "TOUCH" (fun values ->
                      touches <- touches + 1
                      List.head values) builtins
              let store = newStore ()
              runDefault store "CREATE TABLE null_outer(id INT PRIMARY KEY,a INT)" |> ignore
              runDefault store "CREATE TABLE null_inner(id INT PRIMARY KEY,a INT,k INT)" |> ignore
              runDefault store "INSERT INTO null_outer VALUES(1,1),(2,2),(3,3)" |> ignore
              [ 1..1000 ]
              |> List.map (fun id ->
                  sprintf "(%d,%d,%s)" id (if id <= 500 then 1 else 2) (if id % 100 = 0 then "NULL" else string id))
              |> String.concat ","
              |> sprintf "INSERT INTO null_inner VALUES %s"
              |> runDefault store
              |> ignore

              for prefix, source in
                  [ "", "(SELECT id+0 AS id,a+0 AS a,k+0 AS k FROM null_inner LIMIT 1000) d"
                    "WITH materialized AS (SELECT id+0 AS id,a+0 AS a,k+0 AS k FROM null_inner LIMIT 1000) ", "materialized d" ] do
                  touches <- 0
                  let sql =
                      prefix + "SELECT o.id,(SELECT COUNT(*) FROM " + source
                      + " WHERE TOUCH(d.id)=d.id AND d.k IS NULL AND d.a=o.a)"
                      + " FROM null_outer o ORDER BY o.id"
                  match run store registry sql with
                  | ResultSet(_, [ [ Some "1"; Some "5" ]; [ Some "2"; Some "5" ]; [ Some "3"; Some "0" ] ]) -> ()
                  | other -> failtestf "expected MySQL's nullable correlated counts, got %A" other
                  Expect.isLessThan touches 30 "the residual sees only NULL-bucket candidates"

                  touches <- 0
                  let withOr =
                      prefix + "SELECT o.id,(SELECT COUNT(*) FROM " + source
                      + " WHERE TOUCH(d.id)=d.id AND (d.k IS NULL OR d.id=o.id))"
                      + " FROM null_outer o ORDER BY o.id"
                  match run store registry withOr with
                  | ResultSet(_, [ [ Some "1"; Some "11" ]; [ Some "2"; Some "11" ]; [ Some "3"; Some "11" ] ]) -> ()
                  | other -> failtestf "expected MySQL's NULL-or-equality counts, got %A" other
                  Expect.isLessThan touches 50 "both OR branches narrow before residual evaluation"

          testCase "materialized correlated IS NOT NULL probes avoid NULL rows"
          <| fun _ ->
              let mutable touches = 0
              let registry =
                  registerScalar "TOUCH" (fun values ->
                      touches <- touches + 1
                      List.head values) builtins
              let store = newStore ()
              runDefault store "CREATE TABLE nonnull_outer(id INT PRIMARY KEY,a INT)" |> ignore
              runDefault store "CREATE TABLE nonnull_inner(id INT PRIMARY KEY,a INT,k INT)" |> ignore
              runDefault store "INSERT INTO nonnull_outer VALUES(1,1),(2,2),(3,3)" |> ignore
              [ 1..1000 ]
              |> List.map (fun id ->
                  sprintf "(%d,%d,%s)" id (if id <= 500 then 1 else 2) (if id % 100 = 0 then string id else "NULL"))
              |> String.concat ","
              |> sprintf "INSERT INTO nonnull_inner VALUES %s"
              |> runDefault store
              |> ignore

              for prefix, source in
                  [ "", "(SELECT id+0 AS id,a+0 AS a,k+0 AS k FROM nonnull_inner LIMIT 1000) d"
                    "WITH materialized AS (SELECT id+0 AS id,a+0 AS a,k+0 AS k FROM nonnull_inner LIMIT 1000) ", "materialized d" ] do
                  touches <- 0
                  let sql =
                      prefix + "SELECT o.id,(SELECT COUNT(*) FROM " + source
                      + " WHERE TOUCH(d.id)=d.id AND d.k IS NOT NULL AND d.a=o.a)"
                      + " FROM nonnull_outer o ORDER BY o.id"
                  match run store registry sql with
                  | ResultSet(_, [ [ Some "1"; Some "5" ]; [ Some "2"; Some "5" ]; [ Some "3"; Some "0" ] ]) -> ()
                  | other -> failtestf "expected MySQL's non-NULL correlated counts, got %A" other
                  Expect.isLessThan touches 30 "the residual sees only non-NULL candidates"

                  touches <- 0
                  let withOr =
                      prefix + "SELECT o.id,(SELECT COUNT(*) FROM " + source
                      + " WHERE TOUCH(d.id)=d.id AND (d.k IS NOT NULL OR d.id=o.id))"
                      + " FROM nonnull_outer o ORDER BY o.id"
                  match run store registry withOr with
                  | ResultSet(_, [ [ Some "1"; Some "11" ]; [ Some "2"; Some "11" ]; [ Some "3"; Some "11" ] ]) -> ()
                  | other -> failtestf "expected MySQL's non-NULL-or-equality counts, got %A" other
                  Expect.isLessThan touches 50 "both OR branches narrow before residual evaluation"

          testCase "physical IS NULL probes use secondary candidates"
          <| fun _ ->
              let mutable touches = 0
              let registry =
                  registerScalar "TOUCH" (fun values ->
                      touches <- touches + 1
                      List.head values) builtins
              let store = newStore ()
              runDefault store "CREATE TABLE physical_null_outer(id INT PRIMARY KEY,a INT)" |> ignore
              runDefault store "CREATE TABLE physical_null_inner(id INT PRIMARY KEY,a INT,k INT,KEY ix_a(a),KEY ix_k(k))" |> ignore
              runDefault store "INSERT INTO physical_null_outer VALUES(1,1),(2,2),(3,3)" |> ignore
              [ 1..1000 ]
              |> List.map (fun id ->
                  sprintf "(%d,%d,%s)" id (if id <= 500 then 1 else 2) (if id % 100 = 0 then "NULL" else string id))
              |> String.concat ","
              |> sprintf "INSERT INTO physical_null_inner VALUES %s"
              |> runDefault store
              |> ignore

              for prefix, source in
                  [ "", "physical_null_inner d"
                    "", "(SELECT id,a,k FROM physical_null_inner) d"
                    "WITH passed AS (SELECT id,a,k FROM physical_null_inner) ", "passed d" ] do
                  touches <- 0
                  let sql =
                      prefix + "SELECT o.id,(SELECT COUNT(*) FROM " + source
                      + " WHERE TOUCH(d.id)=d.id AND d.k IS NULL AND d.a=o.a)"
                      + " FROM physical_null_outer o ORDER BY o.id"
                  match run store registry sql with
                  | ResultSet(_, [ [ Some "1"; Some "5" ]; [ Some "2"; Some "5" ]; [ Some "3"; Some "0" ] ]) -> ()
                  | other -> failtestf "expected MySQL's nullable correlated counts, got %A" other
                  Expect.isLessThan touches 30 "the NULL index and equality probe intersect before the residual"

                  touches <- 0
                  let withOr =
                      prefix + "SELECT o.id,(SELECT COUNT(*) FROM " + source
                      + " WHERE TOUCH(d.id)=d.id AND (d.k IS NULL OR d.id=o.id))"
                      + " FROM physical_null_outer o ORDER BY o.id"
                  match run store registry withOr with
                  | ResultSet(_, [ [ Some "1"; Some "11" ]; [ Some "2"; Some "11" ]; [ Some "3"; Some "11" ] ]) -> ()
                  | other -> failtestf "expected MySQL's NULL-or-equality counts, got %A" other
                  Expect.isLessThan touches 50 "both indexed OR branches narrow before the residual"

              touches <- 0
              let ignored =
                  "SELECT o.id,(SELECT COUNT(*) FROM physical_null_inner d IGNORE INDEX (ix_k)"
                  + " WHERE TOUCH(d.id)=d.id AND d.k IS NULL AND d.a=o.a)"
                  + " FROM physical_null_outer o ORDER BY o.id"
              match run store registry ignored with
              | ResultSet(_, [ [ Some "1"; Some "5" ]; [ Some "2"; Some "5" ]; [ Some "3"; Some "0" ] ]) -> ()
              | other -> failtestf "expected ignored-index NULL counts, got %A" other
              Expect.isGreaterThan touches 1000 "IGNORE INDEX excludes the NULL bucket"

              runDefault store "CREATE TABLE leading_null_inner(id INT PRIMARY KEY,a INT,k INT,UNIQUE KEY uq_k(k),KEY ix_ka(k,a))" |> ignore
              [ 1..1000 ]
              |> List.map (fun id ->
                  sprintf "(%d,%d,%s)" id (if id <= 500 then 1 else 2) (if id % 100 = 0 then "NULL" else string id))
              |> String.concat ","
              |> sprintf "INSERT INTO leading_null_inner VALUES %s"
              |> runDefault store
              |> ignore

              for hint in [ "IGNORE INDEX (ix_ka)"; "IGNORE INDEX (uq_k)" ] do
                  touches <- 0
                  let sql =
                      "SELECT o.id,(SELECT COUNT(*) FROM leading_null_inner d " + hint
                      + " WHERE TOUCH(d.id)=d.id AND d.k IS NULL AND d.a=o.a)"
                      + " FROM physical_null_outer o ORDER BY o.id"
                  match run store registry sql with
                  | ResultSet(_, [ [ Some "1"; Some "5" ]; [ Some "2"; Some "5" ]; [ Some "3"; Some "0" ] ]) -> ()
                  | other -> failtestf "expected MySQL's nullable unique/composite counts, got %A" other
                  Expect.isLessThan touches 30 (sprintf "%s leaves one usable NULL prefix" hint)

              touches <- 0
              let ignoredLeading =
                  "SELECT o.id,(SELECT COUNT(*) FROM leading_null_inner d IGNORE INDEX (uq_k,ix_ka)"
                  + " WHERE TOUCH(d.id)=d.id AND d.k IS NULL AND d.a=o.a)"
                  + " FROM physical_null_outer o ORDER BY o.id"
              match run store registry ignoredLeading with
              | ResultSet(_, [ [ Some "1"; Some "5" ]; [ Some "2"; Some "5" ]; [ Some "3"; Some "0" ] ]) -> ()
              | other -> failtestf "expected the fully ignored NULL counts, got %A" other
              Expect.isGreaterThan touches 1000 "ignoring both NULL-capable keys restores the scan"

              runDefault store "CREATE TABLE later_null_inner(id INT PRIMARY KEY,a INT,k INT,KEY ix_ak(a,k))" |> ignore
              [ 1..1000 ]
              |> List.map (fun id ->
                  sprintf "(%d,%d,%s)" id (if id <= 500 then 1 else 2) (if id % 100 = 0 then "NULL" else string id))
              |> String.concat ","
              |> sprintf "INSERT INTO later_null_inner VALUES %s"
              |> runDefault store
              |> ignore

              for hint in [ ""; "IGNORE INDEX (ix_ak)" ] do
                  touches <- 0
                  let sql =
                      "SELECT o.id,(SELECT COUNT(*) FROM later_null_inner d " + hint
                      + " WHERE TOUCH(d.id)=d.id AND d.a=o.a AND d.k IS NULL)"
                      + " FROM physical_null_outer o ORDER BY o.id"
                  match run store registry sql with
                  | ResultSet(_, [ [ Some "1"; Some "5" ]; [ Some "2"; Some "5" ]; [ Some "3"; Some "0" ] ]) -> ()
                  | other -> failtestf "expected MySQL's later composite NULL counts, got %A" other
                  if hint = "" then
                      Expect.isLessThan touches 30 "the bound prefix narrows to its NULL slice"
                  else
                      Expect.isGreaterThan touches 1000 "ignoring the composite key restores the scan"

              for hint in [ "IGNORE INDEX (ix_ka)"; "IGNORE INDEX (uq_k)"; "IGNORE INDEX (uq_k,ix_ka)" ] do
                  touches <- 0
                  let sql =
                      "SELECT COUNT(*) FROM leading_null_inner d " + hint
                      + " WHERE TOUCH(d.id)=d.id AND d.k IS NULL"
                  match run store registry sql with
                  | ResultSet(_, [ [ Some "10" ] ]) -> ()
                  | other -> failtestf "expected ten direct NULL rows, got %A" other
                  if hint = "IGNORE INDEX (uq_k,ix_ka)" then
                      Expect.isGreaterThan touches 900 "ignoring both keys restores the direct scan"
                  else
                      Expect.isLessThan touches 20 "a direct NULL read uses its remaining key"

              touches <- 0
              match run store registry "SELECT COUNT(*) FROM later_null_inner d WHERE TOUCH(d.id)=d.id AND d.a=1 AND d.k IS NULL" with
              | ResultSet(_, [ [ Some "5" ] ]) -> ()
              | other -> failtestf "expected five direct composite-prefix NULL rows, got %A" other
              Expect.isLessThan touches 10 "direct reads use the bound composite NULL slice"

          testCase "physical IS NOT NULL probes use ordered index candidates"
          <| fun _ ->
              let mutable touches = 0
              let registry =
                  registerScalar "TOUCH" (fun values ->
                      touches <- touches + 1
                      List.head values) builtins
              let store = newStore ()
              runDefault store "CREATE TABLE nonnull_outer(id INT PRIMARY KEY,a INT)" |> ignore
              runDefault store "CREATE TABLE physical_nonnull(id INT PRIMARY KEY,a INT,k INT,KEY ix_a(a),KEY ix_k(k DESC))" |> ignore
              runDefault store "INSERT INTO nonnull_outer VALUES(1,1),(2,2),(3,3)" |> ignore
              [ 1..1000 ]
              |> List.map (fun id ->
                  sprintf "(%d,%d,%s)" id (if id <= 500 then 1 else 2) (if id % 100 = 0 then string id else "NULL"))
              |> String.concat ","
              |> sprintf "INSERT INTO physical_nonnull VALUES %s"
              |> runDefault store
              |> ignore

              for prefix, source in
                  [ "", "physical_nonnull d"
                    "", "(SELECT id,a,k FROM physical_nonnull) d"
                    "WITH passed AS (SELECT id,a,k FROM physical_nonnull) ", "passed d" ] do
                  touches <- 0
                  let sql =
                      prefix + "SELECT o.id,(SELECT COUNT(*) FROM " + source
                      + " WHERE TOUCH(d.id)=d.id AND d.k IS NOT NULL AND d.a=o.a)"
                      + " FROM nonnull_outer o ORDER BY o.id"
                  match run store registry sql with
                  | ResultSet(_, [ [ Some "1"; Some "5" ]; [ Some "2"; Some "5" ]; [ Some "3"; Some "0" ] ]) -> ()
                  | other -> failtestf "expected MySQL's non-NULL counts, got %A" other
                  Expect.isLessThan touches 30 "the non-NULL index narrows before the residual"

                  touches <- 0
                  let withOr =
                      prefix + "SELECT o.id,(SELECT COUNT(*) FROM " + source
                      + " WHERE TOUCH(d.id)=d.id AND (d.k IS NOT NULL OR d.id=o.id))"
                      + " FROM nonnull_outer o ORDER BY o.id"
                  match run store registry withOr with
                  | ResultSet(_, [ [ Some "1"; Some "11" ]; [ Some "2"; Some "11" ]; [ Some "3"; Some "11" ] ]) -> ()
                  | other -> failtestf "expected MySQL's non-NULL OR counts, got %A" other
                  Expect.isLessThan touches 50 "both OR branches narrow before the residual"

              touches <- 0
              let ignored =
                  "SELECT o.id,(SELECT COUNT(*) FROM physical_nonnull d IGNORE INDEX (ix_k)"
                  + " WHERE TOUCH(d.id)=d.id AND d.k IS NOT NULL AND d.a=o.a)"
                  + " FROM nonnull_outer o ORDER BY o.id"
              match run store registry ignored with
              | ResultSet(_, [ [ Some "1"; Some "5" ]; [ Some "2"; Some "5" ]; [ Some "3"; Some "0" ] ]) -> ()
              | other -> failtestf "expected ignored-index non-NULL counts, got %A" other
              Expect.isGreaterThan touches 1000 "ignoring the non-NULL key restores the scan"

              runDefault store "CREATE TABLE composite_nonnull(id INT PRIMARY KEY,a INT,k INT,KEY ix_ak(a,k DESC))" |> ignore
              [ 1..1000 ]
              |> List.map (fun id ->
                  sprintf "(%d,%d,%s)" id (if id <= 500 then 1 else 2) (if id % 100 = 0 then string id else "NULL"))
              |> String.concat ","
              |> sprintf "INSERT INTO composite_nonnull VALUES %s"
              |> runDefault store
              |> ignore

              for hint in [ ""; "IGNORE INDEX (ix_ak)" ] do
                  touches <- 0
                  let sql =
                      "SELECT o.id,(SELECT COUNT(*) FROM composite_nonnull d " + hint
                      + " WHERE TOUCH(d.id)=d.id AND d.a=o.a AND d.k IS NOT NULL)"
                      + " FROM nonnull_outer o ORDER BY o.id"
                  match run store registry sql with
                  | ResultSet(_, [ [ Some "1"; Some "5" ]; [ Some "2"; Some "5" ]; [ Some "3"; Some "0" ] ]) -> ()
                  | other -> failtestf "expected MySQL's composite non-NULL counts, got %A" other
                  if hint = "" then
                      Expect.isLessThan touches 30 "the bound composite prefix narrows to its non-NULL slice"
                  else
                      Expect.isGreaterThan touches 1000 "ignoring the composite key restores the scan"

          testCase "broad physical IS NOT NULL falls back to a scan unless forced"
          <| fun _ ->
              let mutable touches = 0
              let registry =
                  registerScalar "TOUCH" (fun values ->
                      touches <- touches + 1
                      List.head values) builtins
              let store = newStore ()
              runDefault store "CREATE TABLE dense_nonnull(id INT PRIMARY KEY,k INT,KEY ix_k(k))" |> ignore
              [ 1..1000 ]
              |> List.map (fun id -> sprintf "(%d,%s)" id (if id % 100 = 0 then "NULL" else string id))
              |> String.concat ","
              |> sprintf "INSERT INTO dense_nonnull VALUES %s"
              |> runDefault store
              |> ignore

              for hint, forced in [ "", false; "FORCE INDEX (ix_k)", true ] do
                  touches <- 0
                  let sql =
                      "SELECT COUNT(*) FROM dense_nonnull d " + hint
                      + " WHERE TOUCH(d.id)=d.id AND d.k IS NOT NULL"
                  match run store registry sql with
                  | ResultSet(_, [ [ Some "990" ] ]) -> ()
                  | other -> failtestf "expected 990 non-NULL rows, got %A" other
                  if forced then
                      Expect.isLessThan touches 995 "the forced path evaluates only non-NULL candidates"
                  else
                      Expect.isGreaterThan touches 999 "the broad slice is less useful than a scan"

          testCase "materialized correlated IN probes avoid unrelated rows"
          <| fun _ ->
              let mutable touches = 0
              let touch values =
                  touches <- touches + 1
                  List.head values
              let registry = registerScalar "TOUCH" touch builtins
              let store = newStore ()
              runDefault store "CREATE TABLE in_outer(id INT PRIMARY KEY, lo INT, hi INT)" |> ignore
              runDefault store "CREATE TABLE in_inner(id INT PRIMARY KEY, k INT)" |> ignore
              runDefault store "INSERT INTO in_outer VALUES(1,1,999),(2,2,NULL),(3,NULL,NULL),(4,1,1)" |> ignore
              [ 1..1000 ]
              |> List.map (fun id -> sprintf "(%d,%d)" id id)
              |> String.concat ","
              |> sprintf "INSERT INTO in_inner VALUES %s"
              |> runDefault store
              |> ignore
              runDefault store "INSERT INTO in_inner VALUES(1001,NULL)" |> ignore

              for prefix, source in
                  [ "", "(SELECT id+0 AS id,k+0 AS k FROM in_inner LIMIT 1001) d"
                    "WITH materialized AS (SELECT id+0 AS id,k+0 AS k FROM in_inner LIMIT 1001) ", "materialized d" ] do
                  for predicate, expected in
                      [ "d.k IN(o.lo,o.hi)", [ "2"; "1"; "0"; "1" ]
                        "d.k IN(o.lo,999)", [ "2"; "2"; "1"; "2" ]
                        "(d.k IN(o.lo,o.hi) OR d.k=o.hi+1)", [ "3"; "1"; "0"; "2" ] ] do
                      touches <- 0
                      let sql =
                          prefix + "SELECT o.id,(SELECT COUNT(*) FROM " + source
                          + " WHERE " + predicate + " AND TOUCH(d.id)=d.id)"
                          + " FROM in_outer o ORDER BY o.id"
                      match run store registry sql with
                      | ResultSet(_, rows) ->
                          Expect.equal rows
                              (expected |> List.mapi (fun index count -> [ Some(string (index + 1)); Some count ])) sql
                      | other -> failtestf "expected correlated IN counts, got %A" other
                      Expect.isLessThan touches 25 "the residual sees only indexed IN candidates"

                  let mixed =
                      prefix + "SELECT o.id,(SELECT COUNT(*) FROM " + source
                      + " WHERE d.k IN(o.lo,'999')) FROM in_outer o ORDER BY o.id"
                  match runDefault store mixed with
                  | ResultSet(_, rows) ->
                      Expect.equal rows
                          [ [ Some "1"; Some "2" ]; [ Some "2"; Some "2" ]
                            [ Some "3"; Some "1" ]; [ Some "4"; Some "2" ] ]
                          "mixed numeric/string IN comparison retains MySQL membership"
                  | other -> failtestf "expected mixed IN counts, got %A" other

          testCase "materialized correlated IN predicates intersect candidate rows"
          <| fun _ ->
              let mutable touches = 0
              let touch values =
                  touches <- touches + 1
                  List.head values
              let registry = registerScalar "TOUCH" touch builtins
              let store = newStore ()
              runDefault store "CREATE TABLE in_bounds(a1 INT,a2 INT,b1 INT,b2 INT)" |> ignore
              runDefault store "CREATE TABLE in_pairs(id INT PRIMARY KEY,a INT,b INT)" |> ignore
              runDefault store "INSERT INTO in_bounds VALUES(1,999,1,999)" |> ignore
              [ 1..1000 ]
              |> List.map (fun id ->
                  let a = if id <= 500 then 1 else 1000 + id
                  let b = if id >= 499 && id <= 898 then 1 else 2000 + id
                  sprintf "(%d,%d,%d)" id a b)
              |> String.concat ","
              |> sprintf "INSERT INTO in_pairs VALUES %s"
              |> runDefault store
              |> ignore

              for prefix, source in
                  [ "", "(SELECT id+0 AS id,a+0 AS a,b+0 AS b FROM in_pairs LIMIT 1000) d"
                    "WITH materialized AS (SELECT id+0 AS id,a+0 AS a,b+0 AS b FROM in_pairs LIMIT 1000) ", "materialized d" ] do
                  touches <- 0
                  let sql =
                      prefix + "SELECT (SELECT COUNT(*) FROM " + source
                      + " WHERE TOUCH(d.id)=d.id AND d.a IN(o.a1,o.a2) AND d.b IN(o.b1,o.b2))"
                      + " FROM in_bounds o"
                  match run store registry sql with
                  | ResultSet(_, [ [ Some "2" ] ]) -> ()
                  | other -> failtestf "expected the two MySQL 8.4 matches, got %A" other
                  Expect.isLessThan touches 20 "both IN groups narrow before residual evaluation"

          testCase "materialized correlated row IN probes use composite keys"
          <| fun _ ->
              let mutable touches = 0
              let registry =
                  registerScalar "TOUCH" (fun values ->
                      touches <- touches + 1
                      List.head values) builtins
              let store = newStore ()
              runDefault store "CREATE TABLE row_in_outer(id INT PRIMARY KEY,a INT,b INT,c INT,d INT)" |> ignore
              runDefault store "CREATE TABLE row_in_inner(id INT PRIMARY KEY,x INT,y INT)" |> ignore
              runDefault store "INSERT INTO row_in_outer VALUES(1,1,10,2,20),(2,1,NULL,3,30),(3,NULL,10,2,20)" |> ignore
              runDefault store "INSERT INTO row_in_inner VALUES(1,1,10),(2,2,20),(3,3,30),(4,NULL,10)" |> ignore
              [ 5..1004 ]
              |> List.map (fun id -> sprintf "(%d,%d,%d)" id (id + 1000) (id + 2000))
              |> String.concat ","
              |> sprintf "INSERT INTO row_in_inner VALUES %s"
              |> runDefault store
              |> ignore

              for prefix, source in
                  [ "", "(SELECT id,x,y FROM row_in_inner LIMIT 1004) d"
                    "WITH materialized AS (SELECT id,x,y FROM row_in_inner LIMIT 1004) ", "materialized d" ] do
                  touches <- 0
                  let sql =
                      prefix + "SELECT o.id,(SELECT COUNT(*) FROM " + source
                      + " WHERE TOUCH(d.id)=d.id AND (d.x,d.y) IN ((o.a,o.b),(o.c,o.d)))"
                      + " FROM row_in_outer o ORDER BY o.id"
                  match run store registry sql with
                  | ResultSet(_, rows) ->
                      Expect.equal rows
                          [ [ Some "1"; Some "2" ]; [ Some "2"; Some "1" ]; [ Some "3"; Some "1" ] ]
                          "MySQL 8.4 ignores NULL row components while matching exact pairs"
                  | other -> failtestf "expected correlated row IN counts, got %A" other
                  Expect.isLessThan touches 20 "the composite lookup avoids scanning unrelated materialized rows"

          testCase "materialized correlated IN probes accept stable outer arithmetic bounds"
          <| fun _ ->
              let mutable touches = 0
              let registry =
                  registerScalar "TOUCH" (fun values ->
                      touches <- touches + 1
                      List.head values) builtins
              let store = newStore ()
              runDefault store "CREATE TABLE arithmetic_outer(id INT PRIMARY KEY,a INT,b INT)" |> ignore
              runDefault store "CREATE TABLE arithmetic_inner(id INT PRIMARY KEY,k INT)" |> ignore
              runDefault store "INSERT INTO arithmetic_outer VALUES(1,1,3),(2,2,NULL),(3,NULL,1)" |> ignore
              [ 1..1000 ]
              |> List.map (fun id -> sprintf "(%d,%d)" id id)
              |> String.concat ","
              |> sprintf "INSERT INTO arithmetic_inner VALUES %s"
              |> runDefault store
              |> ignore

              for prefix, source in
                  [ "", "(SELECT id+0 AS id,k+0 AS k FROM arithmetic_inner LIMIT 1000) d"
                    "WITH materialized AS (SELECT id+0 AS id,k+0 AS k FROM arithmetic_inner LIMIT 1000) ",
                    "materialized d" ] do
                  touches <- 0
                  let sql =
                      prefix + "SELECT o.id,(SELECT COUNT(*) FROM " + source
                      + " WHERE TOUCH(d.id)=d.id AND d.k IN(o.a+0,o.b+0)) "
                      + "FROM arithmetic_outer o ORDER BY o.id"
                  match run store registry sql with
                  | ResultSet(_, rows) ->
                      Expect.equal rows
                          [ [ Some "1"; Some "2" ]; [ Some "2"; Some "1" ]; [ Some "3"; Some "1" ] ]
                          "MySQL 8.4 returns the matching rows for stable outer expressions"
                  | other -> failtestf "expected correlated counts, got %A" other
                  Expect.isLessThan touches 20 "the materialized lookup narrows before residual evaluation"

          testCase "physical correlated IN probes use a maintained key through pass-through sources"
          <| fun _ ->
              let mutable touches = 0
              let registry =
                  registerScalar "TOUCH" (fun values ->
                      touches <- touches + 1
                      List.head values) builtins
              let store = newStore ()
              runDefault store "CREATE TABLE indexed_outer(id INT PRIMARY KEY,a INT,b INT)" |> ignore
              runDefault store "CREATE TABLE indexed_inner(id INT PRIMARY KEY,k INT,KEY ix_k(k))" |> ignore
              runDefault store "INSERT INTO indexed_outer VALUES(1,1,3),(2,2,NULL),(3,NULL,1)" |> ignore
              [ 1..1000 ]
              |> List.map (fun id -> sprintf "(%d,%d)" id id)
              |> String.concat ","
              |> sprintf "INSERT INTO indexed_inner VALUES %s"
              |> runDefault store
              |> ignore

              for prefix, source in
                  [ "", "indexed_inner d"
                    "", "(SELECT id,k FROM indexed_inner) d"
                    "WITH passed AS (SELECT id,k FROM indexed_inner) ", "passed d" ] do
                  touches <- 0
                  let sql =
                      prefix + "SELECT o.id,(SELECT COUNT(*) FROM " + source
                      + " WHERE TOUCH(d.id)=d.id AND d.k IN(o.a+0,o.b+0))"
                      + " FROM indexed_outer o ORDER BY o.id"
                  match run store registry sql with
                  | ResultSet(_, rows) ->
                      Expect.equal rows
                          [ [ Some "1"; Some "2" ]; [ Some "2"; Some "1" ]; [ Some "3"; Some "1" ] ]
                          "MySQL 8.4 correlated membership"
                  | other -> failtestf "expected indexed correlated counts, got %A" other
                  Expect.isLessThan touches 20 "indexed membership narrows before residual evaluation"

              touches <- 0
              let ignored =
                  "SELECT o.id,(SELECT COUNT(*) FROM indexed_inner d IGNORE INDEX (ix_k) "
                  + "WHERE TOUCH(d.id)=d.id AND d.k IN(o.a+0,o.b+0))"
                  + " FROM indexed_outer o ORDER BY o.id"
              match run store registry ignored with
              | ResultSet(_, rows) ->
                  Expect.equal rows
                      [ [ Some "1"; Some "2" ]; [ Some "2"; Some "1" ]; [ Some "3"; Some "1" ] ]
                      "ignoring the key preserves membership results"
              | other -> failtestf "expected ignored-index correlated counts, got %A" other
              Expect.isGreaterThan touches 1000 "IGNORE INDEX prevents the correlated key lookup"

          testCase "physical correlated IN groups intersect indexed row identities"
          <| fun _ ->
              let mutable touches = 0
              let registry =
                  registerScalar "TOUCH" (fun values ->
                      touches <- touches + 1
                      List.head values) builtins
              let store = newStore ()
              runDefault store "CREATE TABLE indexed_bounds(a1 INT,a2 INT,b1 INT,b2 INT)" |> ignore
              runDefault store "CREATE TABLE indexed_pairs(id INT PRIMARY KEY,a INT,b INT,KEY ix_a(a),KEY ix_b(b))" |> ignore
              runDefault store "INSERT INTO indexed_bounds VALUES(1,999,1,999)" |> ignore
              [ 1..1000 ]
              |> List.map (fun id ->
                  let a = if id <= 500 then 1 else 1000 + id
                  let b = if id >= 499 && id <= 898 then 1 else 2000 + id
                  sprintf "(%d,%d,%d)" id a b)
              |> String.concat ","
              |> sprintf "INSERT INTO indexed_pairs VALUES %s"
              |> runDefault store
              |> ignore

              let sql =
                  "SELECT (SELECT COUNT(*) FROM indexed_pairs d "
                  + "WHERE TOUCH(d.id)=d.id AND d.a IN(o.a1,o.a2) AND d.b IN(o.b1,o.b2)) "
                  + "FROM indexed_bounds o"
              match run store registry sql with
              | ResultSet(_, [ [ Some "2" ] ]) -> ()
              | other -> failtestf "expected MySQL's two indexed matches, got %A" other
              Expect.isLessThan touches 20 "both maintained keys narrow before residual evaluation"

          testCase "physical correlated IN and range probes intersect indexed row identities"
          <| fun _ ->
              let mutable touches = 0
              let registry =
                  registerScalar "TOUCH" (fun values ->
                      touches <- touches + 1
                      List.head values) builtins
              let store = newStore ()
              runDefault store "CREATE TABLE mixed_bounds(a1 INT,a2 INT,lo INT,hi INT)" |> ignore
              runDefault store "CREATE TABLE mixed_rows(id INT PRIMARY KEY,a INT,KEY ix_a(a))" |> ignore
              runDefault store "INSERT INTO mixed_bounds VALUES(1,999,499,1000)" |> ignore
              [ 1..1000 ]
              |> List.map (fun id -> sprintf "(%d,%d)" id (if id <= 500 then 1 else id + 1000))
              |> String.concat ","
              |> sprintf "INSERT INTO mixed_rows VALUES %s"
              |> runDefault store
              |> ignore

              for prefix, source in
                  [ "", "mixed_rows d"
                    "", "(SELECT id,a FROM mixed_rows) d"
                    "WITH passed AS (SELECT id,a FROM mixed_rows) ", "passed d" ] do
                  touches <- 0
                  let sql =
                      prefix + "SELECT (SELECT COUNT(*) FROM " + source
                      + " WHERE TOUCH(d.id)=d.id AND d.a IN(o.a1,o.a2)"
                      + " AND d.id BETWEEN o.lo AND o.hi) FROM mixed_bounds o"
                  match run store registry sql with
                  | ResultSet(_, [ [ Some "2" ] ]) -> ()
                  | other -> failtestf "expected MySQL's two mixed indexed matches, got %A" other
                  Expect.isLessThan touches 20 (sprintf "membership and range intersect before residual evaluation for %s" source)

              touches <- 0
              let ignored =
                  "SELECT (SELECT COUNT(*) FROM mixed_rows d IGNORE INDEX (PRIMARY, ix_a)"
                  + " WHERE TOUCH(d.id)=d.id AND d.a IN(o.a1,o.a2)"
                  + " AND d.id BETWEEN o.lo AND o.hi) FROM mixed_bounds o"
              match run store registry ignored with
              | ResultSet(_, [ [ Some "2" ] ]) -> ()
              | other -> failtestf "expected the ignored-index query to retain MySQL's count, got %A" other
              Expect.isGreaterThan touches 1000 "ignored keys do not narrow the mixed correlated probe"

          testCase "physical correlated OR branches union indexed IN candidates"
          <| fun _ ->
              let mutable touches = 0
              let registry =
                  registerScalar "TOUCH" (fun values ->
                      touches <- touches + 1
                      List.head values) builtins
              let store = newStore ()
              runDefault store "CREATE TABLE or_bounds(a1 INT,a2 INT,b1 INT,b2 INT)" |> ignore
              runDefault store "CREATE TABLE or_rows(id INT PRIMARY KEY,a INT,b INT,KEY ix_a(a),KEY ix_b(b))" |> ignore
              runDefault store "INSERT INTO or_bounds VALUES(1,2,1500,1501)" |> ignore
              [ 1..1000 ]
              |> List.map (fun id -> sprintf "(%d,%d,%d)" id id (id + 1000))
              |> String.concat ","
              |> sprintf "INSERT INTO or_rows VALUES %s"
              |> runDefault store
              |> ignore

              for prefix, source in
                  [ "", "or_rows d"
                    "", "(SELECT id,a,b FROM or_rows) d"
                    "WITH passed AS (SELECT id,a,b FROM or_rows) ", "passed d" ] do
                  touches <- 0
                  let sql =
                      prefix + "SELECT (SELECT COUNT(*) FROM " + source
                      + " WHERE TOUCH(d.id)=d.id AND (d.a IN(o.a1,o.a2)"
                      + " OR d.b IN(o.b1,o.b2))) FROM or_bounds o"
                  match run store registry sql with
                  | ResultSet(_, [ [ Some "4" ] ]) -> ()
                  | other -> failtestf "expected MySQL's four indexed matches, got %A" other
                  Expect.isLessThan touches 20 (sprintf "OR union narrows before residual evaluation for %s" source)

              touches <- 0
              let uncovered =
                  "SELECT (SELECT COUNT(*) FROM or_rows d WHERE TOUCH(d.id)=d.id"
                  + " AND (d.a IN(o.a1,o.a2) OR MOD(d.id,2)=0)) FROM or_bounds o"
              match run store registry uncovered with
              | ResultSet(_, [ [ Some "501" ] ]) -> ()
              | other -> failtestf "expected the uncovered OR branch to retain all matches, got %A" other
              Expect.isGreaterThan touches 1000 "an uncovered OR branch keeps the scan path"

              touches <- 0
              let ignored =
                  "SELECT (SELECT COUNT(*) FROM or_rows d IGNORE INDEX (ix_a,ix_b)"
                  + " WHERE TOUCH(d.id)=d.id AND (d.a IN(o.a1,o.a2)"
                  + " OR d.b IN(o.b1,o.b2))) FROM or_bounds o"
              match run store registry ignored with
              | ResultSet(_, [ [ Some "4" ] ]) -> ()
              | other -> failtestf "expected ignored indexes to preserve the OR result, got %A" other
              Expect.isGreaterThan touches 1000 "ignored indexes cannot narrow OR branches"

          testCase "correlated NOT BETWEEN unions indexed range candidates"
          <| fun _ ->
              let mutable touches = 0
              let registry =
                  registerScalar "TOUCH" (fun values ->
                      touches <- touches + 1
                      List.head values) builtins
              let store = newStore ()
              match run store registry
                        "SELECT 5 BETWEEN NULL AND 3,5 BETWEEN 10 AND NULL,5 BETWEEN NULL AND 10,5 NOT BETWEEN NULL AND 3,5 NOT BETWEEN 10 AND NULL,5 NOT BETWEEN NULL AND 10" with
              | ResultSet(_, [ [ Some "0"; Some "0"; None; Some "1"; Some "1"; None ] ]) -> ()
              | other -> failtestf "expected MySQL's three-valued BETWEEN results, got %A" other
              runDefault store "CREATE TABLE outside_bounds(id INT PRIMARY KEY,lo INT,hi INT)" |> ignore
              runDefault store "CREATE TABLE outside_rows(id INT PRIMARY KEY)" |> ignore
              runDefault store "INSERT INTO outside_bounds VALUES(1,10,990),(2,NULL,990),(3,10,NULL)" |> ignore
              [ 1..1000 ]
              |> List.map (sprintf "(%d)")
              |> String.concat ","
              |> sprintf "INSERT INTO outside_rows VALUES %s"
              |> runDefault store
              |> ignore

              for prefix, source in
                  [ "", "outside_rows d"
                    "", "(SELECT id FROM outside_rows) d"
                    "WITH passed AS (SELECT id FROM outside_rows) ", "passed d"
                    "", "(SELECT id+0 AS id FROM outside_rows LIMIT 1000) d"
                    "WITH passed AS (SELECT id+0 AS id FROM outside_rows LIMIT 1000) ", "passed d" ] do
                  touches <- 0
                  let sql =
                      prefix + "SELECT o.id,(SELECT COUNT(*) FROM " + source
                      + " WHERE TOUCH(d.id)=d.id AND d.id NOT BETWEEN o.lo AND o.hi)"
                      + " FROM outside_bounds o ORDER BY o.id"
                  match run store registry sql with
                  | ResultSet(_, [ [ Some "1"; Some "19" ]; [ Some "2"; Some "10" ]; [ Some "3"; Some "9" ] ]) -> ()
                  | other -> failtestf "expected MySQL's null-sensitive outside counts, got %A" other
                  Expect.isLessThan touches 80 (sprintf "both outside ranges narrow %s before residual evaluation" source)

              touches <- 0
              let combined =
                  "SELECT o.id,(SELECT COUNT(*) FROM outside_rows d"
                  + " WHERE TOUCH(d.id)=d.id AND (d.id NOT BETWEEN o.lo AND o.hi OR d.id=500))"
                  + " FROM outside_bounds o ORDER BY o.id"
              match run store registry combined with
              | ResultSet(_, [ [ Some "1"; Some "20" ]; [ Some "2"; Some "11" ]; [ Some "3"; Some "10" ] ]) -> ()
              | other -> failtestf "expected the extra OR branch to retain MySQL's rows, got %A" other
              Expect.isLessThan touches 80 "the larger OR unions the outside ranges and equality"

              touches <- 0
              let ignored =
                  "SELECT o.id,(SELECT COUNT(*) FROM outside_rows d IGNORE INDEX (PRIMARY)"
                  + " WHERE TOUCH(d.id)=d.id AND d.id NOT BETWEEN o.lo AND o.hi)"
                  + " FROM outside_bounds o ORDER BY o.id"
              match run store registry ignored with
              | ResultSet(_, [ [ Some "1"; Some "19" ]; [ Some "2"; Some "10" ]; [ Some "3"; Some "9" ] ]) -> ()
              | other -> failtestf "expected ignored-index counts to match MySQL, got %A" other
              Expect.isGreaterThan touches 1000 "ignored primary key keeps the scan path"

          testCase "correlated numeric inequality unions selective indexed ranges"
          <| fun _ ->
              let mutable touches = 0
              let registry =
                  registerScalar "TOUCH" (fun values ->
                      touches <- touches + 1
                      List.head values) builtins
              let store = newStore ()
              runDefault store "CREATE TABLE inequality_bounds(id INT PRIMARY KEY,k INT)" |> ignore
              runDefault store "CREATE TABLE inequality_selective(k INT)" |> ignore
              runDefault store "CREATE TABLE inequality_rows(id INT PRIMARY KEY,k INT,KEY ix_k(k))" |> ignore
              runDefault store "INSERT INTO inequality_bounds VALUES(1,1),(2,NULL),(3,51)" |> ignore
              runDefault store "INSERT INTO inequality_selective VALUES(1)" |> ignore
              [ 1..1000 ]
              |> List.map (fun id -> sprintf "(%d,%d)" id (if id <= 950 then 1 else id - 949))
              |> String.concat ","
              |> sprintf "INSERT INTO inequality_rows VALUES %s"
              |> runDefault store
              |> ignore

              for prefix, source in
                  [ "", "inequality_rows d"
                    "", "(SELECT id,k FROM inequality_rows) d"
                    "WITH passed AS (SELECT id,k FROM inequality_rows) ", "passed d"
                    "", "(SELECT id+0 AS id,k+0 AS k FROM inequality_rows LIMIT 1000) d"
                    "WITH materialized AS (SELECT id+0 AS id,k+0 AS k FROM inequality_rows LIMIT 1000) ", "materialized d" ] do
                  touches <- 0
                  let sql =
                      prefix + "SELECT (SELECT COUNT(*) FROM " + source
                      + " WHERE TOUCH(d.id)=d.id AND d.k <> o.k)"
                      + " FROM inequality_selective o"
                  match run store registry sql with
                  | ResultSet(_, [ [ Some "50" ] ]) -> ()
                  | other -> failtestf "expected MySQL's selective inequality count, got %A" other
                  Expect.isLessThan touches 80 (sprintf "strict range union narrows %s" source)

                  touches <- 0
                  let withOr =
                      prefix + "SELECT (SELECT COUNT(*) FROM " + source
                      + " WHERE TOUCH(d.id)=d.id AND (d.k <> o.k OR d.id=500))"
                      + " FROM inequality_selective o"
                  match run store registry withOr with
                  | ResultSet(_, [ [ Some "51" ] ]) -> ()
                  | other -> failtestf "expected MySQL's inequality OR count, got %A" other
                  Expect.isLessThan touches 80 (sprintf "the extra OR branch stays indexed for %s" source)

              for predicate, expected in
                  [ "d.k <> o.k", [ [ Some "50" ]; [ Some "0" ]; [ Some "999" ] ]
                    "NOT (d.k = o.k)", [ [ Some "50" ]; [ Some "0" ]; [ Some "999" ] ]
                    "d.k <> o.k OR d.id=500", [ [ Some "51" ]; [ Some "1" ]; [ Some "999" ] ] ] do
                  let sql =
                      "SELECT (SELECT COUNT(*) FROM inequality_rows d WHERE " + predicate
                      + ") FROM inequality_bounds o ORDER BY o.id"
                  match run store registry sql with
                  | ResultSet(_, rows) when rows = expected -> ()
                  | other -> failtestf "expected MySQL's NULL-aware inequality counts for %s, got %A" predicate other

              touches <- 0
              let ignored =
                  "SELECT (SELECT COUNT(*) FROM inequality_rows d IGNORE INDEX (ix_k)"
                  + " WHERE TOUCH(d.id)=d.id AND d.k <> o.k)"
                  + " FROM inequality_selective o"
              match run store registry ignored with
              | ResultSet(_, [ [ Some "50" ] ]) -> ()
              | other -> failtestf "expected ignored-index inequality count, got %A" other
              Expect.isGreaterThan touches 900 "ignoring the indexed key restores the scan"

          testCase "correlated decimal inequality unions selective indexed ranges"
          <| fun _ ->
              let mutable touches = 0
              let registry =
                  registerScalar "TOUCH" (fun values ->
                      touches <- touches + 1
                      List.head values) builtins
              let store = newStore ()
              runDefault store "CREATE TABLE decimal_bounds(id INT PRIMARY KEY,k DECIMAL(10,2))" |> ignore
              runDefault store "CREATE TABLE decimal_selective(k DECIMAL(10,2))" |> ignore
              runDefault store "CREATE TABLE decimal_rows(id INT PRIMARY KEY,k DECIMAL(10,2),KEY ix_k(k))" |> ignore
              runDefault store "INSERT INTO decimal_bounds VALUES(1,1.25),(2,NULL),(3,51.25)" |> ignore
              runDefault store "INSERT INTO decimal_selective VALUES(1.25)" |> ignore
              [ 1..1000 ]
              |> List.map (fun id -> sprintf "(%d,%d.25)" id (if id <= 950 then 1 else id - 949))
              |> String.concat ","
              |> sprintf "INSERT INTO decimal_rows VALUES %s"
              |> runDefault store
              |> ignore

              for source in
                  [ "decimal_rows d"
                    "(SELECT id,k FROM decimal_rows) d"
                    "(SELECT id+0 AS id,k+0 AS k FROM decimal_rows LIMIT 1000) d" ] do
                  touches <- 0
                  let sql =
                      "SELECT (SELECT COUNT(*) FROM " + source
                      + " WHERE TOUCH(d.id)=d.id AND d.k <> o.k)"
                      + " FROM decimal_selective o"
                  match run store registry sql with
                  | ResultSet(_, [ [ Some "50" ] ]) -> ()
                  | other -> failtestf "expected MySQL's selective decimal count, got %A" other
                  Expect.isLessThan touches 80 (sprintf "decimal range union narrows %s" source)

                  touches <- 0
                  let withOr =
                      "SELECT (SELECT COUNT(*) FROM " + source
                      + " WHERE TOUCH(d.id)=d.id AND (d.k <> o.k OR d.id=500))"
                      + " FROM decimal_selective o"
                  match run store registry withOr with
                  | ResultSet(_, [ [ Some "51" ] ]) -> ()
                  | other -> failtestf "expected MySQL's decimal OR count, got %A" other
                  Expect.isLessThan touches 80 (sprintf "decimal OR branch stays indexed for %s" source)

              for predicate, expected in
                  [ "d.k <> o.k", [ [ Some "50" ]; [ Some "0" ]; [ Some "999" ] ]
                    "NOT (d.k = o.k)", [ [ Some "50" ]; [ Some "0" ]; [ Some "999" ] ]
                    "d.k <> o.k OR d.id=500", [ [ Some "51" ]; [ Some "1" ]; [ Some "999" ] ] ] do
                  let sql =
                      "SELECT (SELECT COUNT(*) FROM decimal_rows d WHERE " + predicate
                      + ") FROM decimal_bounds o ORDER BY o.id"
                  match run store registry sql with
                  | ResultSet(_, rows) when rows = expected -> ()
                  | other -> failtestf "expected MySQL's NULL-aware decimal counts for %s, got %A" predicate other

              touches <- 0
              let nullBound =
                  "SELECT (SELECT COUNT(*) FROM decimal_rows d"
                  + " WHERE TOUCH(d.id)=d.id AND d.k <> o.k)"
                  + " FROM decimal_bounds o WHERE o.id=2"
              match run store registry nullBound with
              | ResultSet(_, [ [ Some "0" ] ]) -> ()
              | other -> failtestf "expected MySQL's NULL decimal-bound count, got %A" other
              Expect.isLessThan touches 80 "a NULL decimal bound has no indexed candidates"

              touches <- 0
              let ignored =
                  "SELECT (SELECT COUNT(*) FROM decimal_rows d IGNORE INDEX (ix_k)"
                  + " WHERE TOUCH(d.id)=d.id AND d.k <> o.k)"
                  + " FROM decimal_selective o"
              match run store registry ignored with
              | ResultSet(_, [ [ Some "50" ] ]) -> ()
              | other -> failtestf "expected ignored-index decimal count, got %A" other
              Expect.isGreaterThan touches 900 "ignoring the decimal key restores the scan"

          testCase "DECIMAL filters distinguish DOUBLE literals from row and expression bounds"
          <| fun _ ->
              let store, execute, bound = decimalPrices ()
              execute "CREATE TABLE bounds(k DOUBLE)"
              execute $"INSERT INTO bounds VALUES({bound})"
              let check sql expected =
                  Expect.equal (TestSupport.Sql.rows store sql) (expected |> List.map (fun value -> [ Some value ])) sql
              let all = [ "1"; "2"; "3" ]
              check $"SELECT k={bound} FROM prices ORDER BY n" [ "1"; "1"; "1" ]
              check $"SELECT n FROM prices WHERE k={bound}" [ "2" ]
              check $"SELECT n FROM prices WHERE {bound}<=>k" [ "2" ]
              check $"SELECT n FROM prices IGNORE INDEX(PRIMARY) WHERE {bound}>k" [ "1" ]
              check $"SELECT n FROM prices WHERE k IN ({bound})" [ "2" ]
              check $"SELECT n FROM prices WHERE k BETWEEN {bound} AND {bound}" [ "2" ]
              for predicate, indexed in
                  [ $"k IN ({bound},-1)", [ "2" ]
                    $"k={bound}+0", [ "2" ]
                    $"k=CAST({bound} AS DOUBLE)", [ "2" ]
                    $"k BETWEEN {bound} AND 1e17", [ "2"; "3" ]
                    $"k BETWEEN 2e0 AND {bound}", [ "1"; "2" ] ] do
                  check $"SELECT n FROM prices WHERE {predicate} ORDER BY n" indexed
                  check $"SELECT n FROM prices IGNORE INDEX(PRIMARY) WHERE {predicate} ORDER BY n" all
              check $"SELECT n FROM prices IGNORE INDEX(PRIMARY) WHERE k=(SELECT {bound})" [ "2" ]
              check $"SELECT n FROM prices IGNORE INDEX(PRIMARY) WHERE k=(SELECT {bound} FROM bounds LIMIT 1) ORDER BY n" all
              check $"SELECT n FROM prices WHERE k+0={bound} ORDER BY n" all
              check $"SELECT (SELECT COUNT(*) FROM prices p WHERE p.k={bound} AND p.k=o.k) FROM bounds o" [ "1" ]
              check "SELECT (SELECT COUNT(*) FROM prices p WHERE p.k=o.k) FROM bounds o" [ "1" ]
              check "SELECT (SELECT COUNT(*) FROM prices p WHERE p.k=(SELECT o.k)) FROM bounds o" [ "1" ]
              check "SELECT (SELECT COUNT(*) FROM prices p IGNORE INDEX(PRIMARY) WHERE p.k=o.k) FROM bounds o" [ "3" ]
              check "SELECT (SELECT COUNT(*) FROM prices p IGNORE INDEX(PRIMARY) WHERE p.k=(SELECT o.k)) FROM bounds o" [ "3" ]
              execute "UPDATE prices SET k=-k"
              check $"SELECT n FROM prices WHERE -{bound}=k" [ "2" ]

          testCase "DECIMAL probes retain the scalar subquery's cardinality and index hints"
          <| fun _ ->
              let store, execute, bound = decimalPrices ()
              execute "CREATE TABLE gate(k DOUBLE)"
              let check predicate expected =
                  let sql = $"SELECT n FROM prices WHERE {predicate} ORDER BY n"
                  Expect.equal (TestSupport.Sql.rows store sql) expected sql
              let lookup = $"k=(SELECT {bound} FROM gate LIMIT 1)"
              check lookup []
              execute $"INSERT INTO gate VALUES({bound})"
              let one = [ [ Some "2" ] ]
              check lookup one
              check $"(SELECT {bound} FROM gate LIMIT 1)=k" one
              check "k=(SELECT k FROM gate)" one
              let scan = $"SELECT n FROM prices IGNORE INDEX(PRIMARY) WHERE {lookup} ORDER BY n"
              Expect.equal (TestSupport.Sql.rows store scan) [ [ Some "1" ]; [ Some "2" ]; [ Some "3" ] ] scan
              execute $"INSERT INTO gate VALUES({bound})"
              check lookup one
              check "k=(SELECT k FROM gate LIMIT 0)" []
              TestSupport.Sql.expectError 1242 (runDefault store "SELECT n FROM prices WHERE k=(SELECT k FROM gate)") "multiple rows"
              TestSupport.Sql.expectError 1146 (runDefault store $"SELECT n FROM prices WHERE k=(SELECT {bound} FROM absent LIMIT 1)") "missing source"

          testCase "DECIMAL range folding loses the sign of a bound truncated to zero"
          <| fun _ ->
              for kind in [ "DECIMAL(8,2)"; "DECIMAL(8,2) UNSIGNED" ] do
                  let store = newStore ()
                  for sql in [ $"CREATE TABLE t(d {kind} PRIMARY KEY)"; "INSERT INTO t VALUES (0),(1)" ] do
                      TestSupport.Sql.expectOk (runDefault store sql) sql
                  for hint in [ "FORCE INDEX(PRIMARY)"; "IGNORE INDEX(PRIMARY)" ] do
                      let check predicate expected =
                          let sql = $"SELECT d FROM t {hint} WHERE {predicate} ORDER BY d"
                          Expect.equal (TestSupport.Sql.rows store sql) expected sql
                      check "d < -0.0001" [ [ Some "0.00" ] ]
                      check "-1e-4 <= d" [ [ Some "1.00" ] ]
                      check "d <= -1e-29" [ [ Some "0.00" ] ]
                      check "d = -1e-29" []
                      check "d < -0.01" []

          testCase "correlated double bounds narrow indexed decimal ranges"
          <| fun _ ->
              let mutable touches = 0
              let registry =
                  registerScalar "TOUCH" (fun values ->
                      touches <- touches + 1
                      List.head values) builtins
              let store = newStore ()
              for sql in
                  [ "CREATE TABLE decimal_double_rows(id INT PRIMARY KEY,k DECIMAL(10,2),KEY ix_k(k))"
                    "CREATE TABLE decimal_double_bounds(k DOUBLE)"
                    "INSERT INTO decimal_double_bounds VALUES(1.5)" ] do
                  runDefault store sql |> ignore
              [ 1..1000 ]
              |> List.map (fun id -> sprintf "(%d,%d.25)" id (if id <= 950 then 1 else id - 949))
              |> String.concat ","
              |> sprintf "INSERT INTO decimal_double_rows VALUES %s"
              |> runDefault store
              |> ignore

              for source in
                  [ "decimal_double_rows d"
                    "(SELECT id,k FROM decimal_double_rows) d"
                    "(SELECT id+0 AS id,k+0 AS k FROM decimal_double_rows LIMIT 1000) d" ] do
                  touches <- 0
                  let sql =
                      "SELECT (SELECT COUNT(*) FROM " + source
                      + " WHERE TOUCH(d.id)=d.id AND d.k > o.k) FROM decimal_double_bounds o"
                  match run store registry sql with
                  | ResultSet(_, [ [ Some "50" ] ]) -> ()
                  | other -> failtestf "expected MySQL's DECIMAL/DOUBLE count, got %A" other
                  Expect.isLessThan touches 80 (sprintf "DOUBLE bound narrows %s" source)

                  touches <- 0
                  let withOr =
                      "SELECT (SELECT COUNT(*) FROM " + source
                      + " WHERE TOUCH(d.id)=d.id AND (d.k > o.k OR d.id=500)) FROM decimal_double_bounds o"
                  match run store registry withOr with
                  | ResultSet(_, [ [ Some "51" ] ]) -> ()
                  | other -> failtestf "expected MySQL's DECIMAL/DOUBLE OR count, got %A" other
                  Expect.isLessThan touches 80 (sprintf "DOUBLE bound OR narrows %s" source)

              touches <- 0
              let ignored =
                  "SELECT (SELECT COUNT(*) FROM decimal_double_rows d IGNORE INDEX (ix_k)"
                  + " WHERE TOUCH(d.id)=d.id AND d.k > o.k) FROM decimal_double_bounds o"
              match run store registry ignored with
              | ResultSet(_, [ [ Some "50" ] ]) -> ()
              | other -> failtestf "expected MySQL's ignored-index DECIMAL/DOUBLE count, got %A" other
              Expect.isGreaterThan touches 900 "ignoring the decimal key restores the scan"

              for sql in
                  [ "CREATE TABLE precise_decimal_rows(id INT PRIMARY KEY,k DECIMAL(20,2),KEY ix_k(k))"
                    "CREATE TABLE precise_double_bound(id INT PRIMARY KEY,k DOUBLE)"
                    "INSERT INTO precise_decimal_rows VALUES(1,9007199254740991.99),(2,9007199254740992.00),(3,9007199254740992.01),(4,9007199254740993.00),(5,9007199254740994.00)"
                    "INSERT INTO precise_double_bound VALUES(1,9007199254740992e0)" ] do
                  runDefault store sql |> ignore
              let ids (rows: string option list list) =
                  rows |> List.map (fun row -> row.[0] |> Option.defaultValue "")
              let joinSources =
                  [ "precise_decimal_rows d JOIN precise_double_bound o"
                    "precise_double_bound o JOIN precise_decimal_rows d" ]
              for predicate, expectedIndexed, expectedScanned in
                  [ "d.k > o.k", [ "5" ], [ "5" ]
                    "d.k >= o.k", [ "2"; "3"; "4"; "5" ], [ "1"; "2"; "3"; "4"; "5" ]
                    "d.k < o.k", [], []
                    "d.k <= o.k", [ "1"; "2" ], [ "1"; "2"; "3"; "4" ] ] do
                  let query hint =
                      "SELECT d.id FROM precise_decimal_rows d" + hint
                      + " JOIN precise_double_bound o ON " + predicate + " ORDER BY d.id"
                  match run store registry (query ""), run store registry (query " IGNORE INDEX (ix_k)") with
                  | ResultSet(_, indexed), ResultSet(_, scanned) ->
                      Expect.equal (ids indexed) expectedIndexed (sprintf "indexed precise DECIMAL/DOUBLE %s" predicate)
                      Expect.equal (ids scanned) expectedScanned (sprintf "scanned precise DECIMAL/DOUBLE %s" predicate)
                  | indexed, scanned ->
                      failtestf "expected precise DECIMAL/DOUBLE rows for %s, got %A and %A" predicate indexed scanned

                  let reversedQuery hint =
                      "SELECT d.id FROM precise_double_bound o JOIN precise_decimal_rows d" + hint
                      + " ON " + predicate + " ORDER BY d.id"
                  match run store registry (reversedQuery ""), run store registry (reversedQuery " IGNORE INDEX (ix_k)") with
                  | ResultSet(_, indexed), ResultSet(_, scanned) ->
                      Expect.equal (ids indexed) expectedIndexed (sprintf "right-indexed precise DECIMAL/DOUBLE %s" predicate)
                      Expect.equal (ids scanned) expectedScanned (sprintf "right-scanned precise DECIMAL/DOUBLE %s" predicate)
                  | indexed, scanned ->
                      failtestf "expected right-side DECIMAL/DOUBLE rows for %s, got %A and %A" predicate indexed scanned

              for clause in
                  [ "ON d.k >= o.k AND d.id=1"
                    "ON d.k >= o.k WHERE d.id=1" ] do
                  for sources in joinSources do
                      let sql = "SELECT d.id FROM " + sources + " " + clause
                      match run store registry sql with
                      | ResultSet(_, [ [ Some "1" ] ]) -> ()
                      | other -> failtestf "expected MySQL's primary-key filtered join for %s, got %A" sql other

              runDefault store "INSERT INTO precise_double_bound VALUES(2,9007199254740994e0)" |> ignore
              for sources in joinSources do
                  let sql =
                      "SELECT o.id,d.id FROM " + sources
                      + " ON o.k <= d.k ORDER BY o.id,d.id"
                  match run store registry sql with
                  | ResultSet(_, rows) ->
                      Expect.equal
                          (rows |> List.map (List.map (Option.defaultValue "")))
                          [ [ "1"; "2" ]; [ "1"; "3" ]; [ "1"; "4" ]; [ "1"; "5" ]; [ "2"; "5" ] ]
                          ("each DOUBLE bound probes the DECIMAL range in " + sources)
                  | other -> failtestf "expected two-bound DECIMAL/DOUBLE join rows for %s, got %A" sources other

          testCase "correlated mixed numeric bounds use indexed ranges"
          <| fun _ ->
              let mutable touches = 0
              let registry =
                  registerScalar "TOUCH" (fun values ->
                      touches <- touches + 1
                      List.head values) builtins
              let store = newStore ()
              for sql in
                  [ "CREATE TABLE mixed_integer_bounds(id INT PRIMARY KEY,k INT)"
                    "CREATE TABLE mixed_decimal_bounds(id INT PRIMARY KEY,k DECIMAL(10,2))"
                    "CREATE TABLE mixed_fractional_bounds(id INT PRIMARY KEY,k DECIMAL(10,2))"
                    "CREATE TABLE mixed_double_bounds(id INT PRIMARY KEY,k DOUBLE)"
                    "CREATE TABLE mixed_integer_selective(k INT)"
                    "CREATE TABLE mixed_decimal_selective(k DECIMAL(10,2))"
                    "CREATE TABLE mixed_fractional_selective(k DECIMAL(10,2))"
                    "CREATE TABLE mixed_double_selective(k DOUBLE)"
                    "CREATE TABLE mixed_integer_rows(id INT PRIMARY KEY,k INT,KEY ix_k(k))"
                    "CREATE TABLE mixed_decimal_rows(id INT PRIMARY KEY,k DECIMAL(10,2),KEY ix_k(k))"
                    "INSERT INTO mixed_integer_bounds VALUES(1,1),(2,NULL),(3,51)"
                    "INSERT INTO mixed_decimal_bounds VALUES(1,1.00),(2,NULL),(3,51.00)"
                    "INSERT INTO mixed_fractional_bounds VALUES(1,1.50),(2,NULL),(3,51.50)"
                    "INSERT INTO mixed_double_bounds VALUES(1,1.50),(2,NULL),(3,51.50)"
                    "INSERT INTO mixed_integer_selective VALUES(1)"
                    "INSERT INTO mixed_decimal_selective VALUES(1.00)"
                    "INSERT INTO mixed_fractional_selective VALUES(1.50)"
                    "INSERT INTO mixed_double_selective VALUES(1.50)" ] do
                  runDefault store sql |> ignore
              let values =
                  [ 1..1000 ]
                  |> List.map (fun id -> id, if id <= 950 then 1 else id - 949)
              values
              |> List.map (fun (id, key) -> sprintf "(%d,%d)" id key)
              |> String.concat ","
              |> sprintf "INSERT INTO mixed_integer_rows VALUES %s"
              |> runDefault store
              |> ignore
              values
              |> List.map (fun (id, key) -> sprintf "(%d,%d.00)" id key)
              |> String.concat ","
              |> sprintf "INSERT INTO mixed_decimal_rows VALUES %s"
              |> runDefault store
              |> ignore

              for rowTable, selectiveTable, boundsTable in
                  [ "mixed_decimal_rows", "mixed_integer_selective", "mixed_integer_bounds"
                    "mixed_integer_rows", "mixed_decimal_selective", "mixed_decimal_bounds" ] do
                  for source in
                      [ sprintf "%s d" rowTable
                        sprintf "(SELECT id,k FROM %s) d" rowTable
                        sprintf "(SELECT id+0 AS id,k+0 AS k FROM %s LIMIT 1000) d" rowTable ] do
                      touches <- 0
                      let query predicate outer =
                          "SELECT (SELECT COUNT(*) FROM " + source
                          + " WHERE TOUCH(d.id)=d.id AND " + predicate + ") FROM " + outer + " o"
                      match run store registry (query "d.k <> o.k" selectiveTable) with
                      | ResultSet(_, [ [ Some "50" ] ]) -> ()
                      | other -> failtestf "expected MySQL's selective mixed count, got %A" other
                      Expect.isLessThan touches 80 (sprintf "mixed range union narrows %s" source)

                      touches <- 0
                      match run store registry (query "(d.k <> o.k OR d.id=500)" selectiveTable) with
                      | ResultSet(_, [ [ Some "51" ] ]) -> ()
                      | other -> failtestf "expected MySQL's mixed OR count, got %A" other
                      Expect.isLessThan touches 80 (sprintf "mixed OR branch stays indexed for %s" source)

                  for predicate, expected in
                      [ "d.k <> o.k", [ [ Some "50" ]; [ Some "0" ]; [ Some "999" ] ]
                        "NOT (d.k = o.k)", [ [ Some "50" ]; [ Some "0" ]; [ Some "999" ] ]
                        "d.k <> o.k OR d.id=500", [ [ Some "51" ]; [ Some "1" ]; [ Some "999" ] ] ] do
                      let sql =
                          sprintf "SELECT (SELECT COUNT(*) FROM %s d WHERE %s) FROM %s o ORDER BY o.id"
                              rowTable predicate boundsTable
                      match run store registry sql with
                      | ResultSet(_, rows) when rows = expected -> ()
                      | other -> failtestf "expected MySQL's mixed counts for %s, got %A" predicate other

                  touches <- 0
                  let nullBound =
                      sprintf "SELECT (SELECT COUNT(*) FROM %s d WHERE TOUCH(d.id)=d.id AND d.k <> o.k) FROM %s o WHERE o.id=2"
                          rowTable boundsTable
                  match run store registry nullBound with
                  | ResultSet(_, [ [ Some "0" ] ]) -> ()
                  | other -> failtestf "expected MySQL's NULL mixed-bound count, got %A" other
                  Expect.isLessThan touches 80 "a NULL mixed bound has no indexed candidates"

                  touches <- 0
                  let ignored =
                      sprintf "SELECT (SELECT COUNT(*) FROM %s d IGNORE INDEX (ix_k) WHERE TOUCH(d.id)=d.id AND d.k <> o.k) FROM %s o"
                          rowTable selectiveTable
                  match run store registry ignored with
                  | ResultSet(_, [ [ Some "50" ] ]) -> ()
                  | other -> failtestf "expected ignored-index mixed count, got %A" other
                  Expect.isGreaterThan touches 900 "ignoring the mixed numeric key restores the scan"

              for source in
                  [ "mixed_integer_rows d"
                    "(SELECT id,k FROM mixed_integer_rows) d"
                    "(SELECT id+0 AS id,k+0 AS k FROM mixed_integer_rows LIMIT 1000) d" ] do
                  for selectiveTable in [ "mixed_fractional_selective"; "mixed_double_selective" ] do
                      touches <- 0
                      let sql =
                          "SELECT (SELECT COUNT(*) FROM " + source
                          + " WHERE TOUCH(d.id)=d.id AND d.k > o.k)"
                          + " FROM " + selectiveTable + " o"
                      match run store registry sql with
                      | ResultSet(_, [ [ Some "50" ] ]) -> ()
                      | other -> failtestf "expected MySQL's selective fractional-bound count, got %A" other
                      Expect.isLessThan touches 80 (sprintf "%s narrows %s" selectiveTable source)

                      touches <- 0
                      let withOr =
                          "SELECT (SELECT COUNT(*) FROM " + source
                          + " WHERE TOUCH(d.id)=d.id AND (d.k > o.k OR d.id=500))"
                          + " FROM " + selectiveTable + " o"
                      match run store registry withOr with
                      | ResultSet(_, [ [ Some "51" ] ]) -> ()
                      | other -> failtestf "expected MySQL's fractional-bound OR count, got %A" other
                      Expect.isLessThan touches 80 (sprintf "%s OR branch narrows %s" selectiveTable source)

              for selectiveTable in [ "mixed_fractional_selective"; "mixed_double_selective" ] do
                  touches <- 0
                  let ignoredFractional =
                      "SELECT (SELECT COUNT(*) FROM mixed_integer_rows d IGNORE INDEX (ix_k)"
                      + " WHERE TOUCH(d.id)=d.id AND d.k > o.k)"
                      + " FROM " + selectiveTable + " o"
                  match run store registry ignoredFractional with
                  | ResultSet(_, [ [ Some "50" ] ]) -> ()
                  | other -> failtestf "expected ignored-index %s count, got %A" selectiveTable other
                  Expect.isGreaterThan touches 900 (sprintf "ignoring the integer key restores the %s scan" selectiveTable)

              for predicate, expected in
                  [ "d.k > o.k", [ [ Some "50" ]; [ Some "0" ]; [ Some "0" ] ]
                    "d.k >= o.k", [ [ Some "50" ]; [ Some "0" ]; [ Some "0" ] ]
                    "d.k < o.k", [ [ Some "950" ]; [ Some "0" ]; [ Some "1000" ] ]
                    "d.k <= o.k", [ [ Some "950" ]; [ Some "0" ]; [ Some "1000" ] ]
                    "d.k > o.k OR d.id=500", [ [ Some "51" ]; [ Some "1" ]; [ Some "1" ] ] ] do
                  for boundsTable in [ "mixed_fractional_bounds"; "mixed_double_bounds" ] do
                      let sql =
                          "SELECT (SELECT COUNT(*) FROM mixed_integer_rows d WHERE " + predicate
                          + ") FROM " + boundsTable + " o ORDER BY o.id"
                      match run store registry sql with
                      | ResultSet(_, rows) when rows = expected -> ()
                      | other -> failtestf "expected MySQL's %s counts for %s, got %A" boundsTable predicate other

              for sql in
                  [ "CREATE TABLE mixed_double_edge_rows(k INT,KEY ix_k(k))"
                    "CREATE TABLE mixed_double_edge_bounds(id INT PRIMARY KEY,k DOUBLE)"
                    "INSERT INTO mixed_double_edge_rows VALUES(-2147483648),(-2),(-1),(0),(1),(2147483647)"
                    "INSERT INTO mixed_double_edge_bounds VALUES(1,-1.5),(2,2147483646.5),(3,2147483647.5)" ] do
                  runDefault store sql |> ignore
              for predicate, expected in
                  [ "d.k > o.k", [ [ Some "4" ]; [ Some "1" ]; [ Some "0" ] ]
                    "d.k < o.k", [ [ Some "2" ]; [ Some "5" ]; [ Some "6" ] ] ] do
                  let sql =
                      "SELECT (SELECT COUNT(*) FROM mixed_double_edge_rows d WHERE " + predicate
                      + ") FROM mixed_double_edge_bounds o ORDER BY o.id"
                  match run store registry sql with
                  | ResultSet(_, rows) when rows = expected -> ()
                  | other -> failtestf "expected MySQL's INT-domain DOUBLE-bound counts for %s, got %A" predicate other

              for sql in
                  [ "CREATE TABLE mixed_big_double_rows(id INT PRIMARY KEY,k BIGINT,KEY ix_k(k))"
                    "CREATE TABLE mixed_big_double_bounds(id INT PRIMARY KEY,k DOUBLE)"
                    "INSERT INTO mixed_big_double_rows VALUES(1,-9223372036854775808),(2,-9007199254740993),(3,-9007199254740992),(4,-1),(5,0),(6,9007199254740991),(7,9007199254740992),(8,9007199254740993),(9,9223372036854775807)"
                    "INSERT INTO mixed_big_double_bounds VALUES(1,9007199254740992e0),(2,-9007199254740992e0),(3,1.5)" ] do
                  runDefault store sql |> ignore
              for predicate, expected in
                  [ "d.k > o.k", [ [ Some "1" ]; [ Some "6" ]; [ Some "4" ] ]
                    "d.k < o.k", [ [ Some "6" ]; [ Some "1" ]; [ Some "5" ] ] ] do
                  for hint in [ ""; " IGNORE INDEX (ix_k)" ] do
                      let sql =
                          "SELECT (SELECT COUNT(*) FROM mixed_big_double_rows d" + hint
                          + " WHERE " + predicate + ") FROM mixed_big_double_bounds o ORDER BY o.id"
                      match run store registry sql with
                      | ResultSet(_, rows) when rows = expected -> ()
                      | other -> failtestf "expected MySQL's BIGINT/DOUBLE counts for %s%s, got %A" predicate hint other
              for hint in [ ""; " IGNORE INDEX (ix_k)" ] do
                  let sql =
                      "SELECT id FROM mixed_big_double_rows" + hint
                      + " WHERE k > 9007199254740992e0 ORDER BY id"
                  match run store registry sql with
                  | ResultSet(_, [ [ Some "8" ]; [ Some "9" ] ]) -> ()
                  | other -> failtestf "expected MySQL's exact BIGINT/DOUBLE literal range%s, got %A" hint other

              runDefault store "CREATE TABLE mixed_big_double_selective(k DOUBLE)" |> ignore
              runDefault store "CREATE TABLE mixed_big_double_many(id INT PRIMARY KEY,k BIGINT,KEY ix_k(k))" |> ignore
              runDefault store "INSERT INTO mixed_big_double_selective VALUES(9007199254740992e0)" |> ignore
              [ 1..1000 ]
              |> List.map (fun id -> sprintf "(%d,%d)" id (9007199254740992L + int64 (if id <= 950 then 0 else id - 950)))
              |> String.concat ","
              |> sprintf "INSERT INTO mixed_big_double_many VALUES %s"
              |> runDefault store
              |> ignore
              for source in
                  [ "mixed_big_double_many d"
                    "(SELECT id,k FROM mixed_big_double_many) d"
                    "(SELECT id+0 AS id,k+0 AS k FROM mixed_big_double_many LIMIT 1000) d" ] do
                  touches <- 0
                  let sql =
                      "SELECT (SELECT COUNT(*) FROM " + source
                      + " WHERE TOUCH(d.id)=d.id AND d.k > o.k) FROM mixed_big_double_selective o"
                  match run store registry sql with
                  | ResultSet(_, [ [ Some "49" ] ]) -> ()
                  | other -> failtestf "expected MySQL's approximate BIGINT/DOUBLE column count, got %A" other
                  Expect.isLessThan touches 80 (sprintf "BIGINT/DOUBLE column bound narrows %s" source)
                  touches <- 0
                  let withOr =
                      "SELECT (SELECT COUNT(*) FROM " + source
                      + " WHERE TOUCH(d.id)=d.id AND (d.k > o.k OR d.id=500)) FROM mixed_big_double_selective o"
                  match run store registry withOr with
                  | ResultSet(_, [ [ Some "50" ] ]) -> ()
                  | other -> failtestf "expected MySQL's BIGINT/DOUBLE OR count, got %A" other
                  Expect.isLessThan touches 80 (sprintf "BIGINT/DOUBLE OR branch narrows %s" source)
              touches <- 0
              let ignoredBig =
                  "SELECT (SELECT COUNT(*) FROM mixed_big_double_many d IGNORE INDEX (ix_k)"
                  + " WHERE TOUCH(d.id)=d.id AND d.k > o.k) FROM mixed_big_double_selective o"
              match run store registry ignoredBig with
              | ResultSet(_, [ [ Some "49" ] ]) -> ()
              | other -> failtestf "expected ignored-index BIGINT/DOUBLE count, got %A" other
              Expect.isGreaterThan touches 900 "ignoring the BIGINT key restores the scan"
              touches <- 0
              match run store registry "SELECT COUNT(*) FROM mixed_big_double_many d WHERE TOUCH(d.id)=d.id AND d.k > 9007199254740992e0" with
              | ResultSet(_, [ [ Some "50" ] ]) -> ()
              | other -> failtestf "expected MySQL's exact BIGINT/DOUBLE literal count, got %A" other
              Expect.isLessThan touches 80 "BIGINT/DOUBLE literal bound also narrows without losing the adjacent row"

              runDefault store "CREATE TABLE mixed_unsigned_double_rows(id INT PRIMARY KEY,k BIGINT UNSIGNED,KEY ix_k(k))" |> ignore
              runDefault store "INSERT INTO mixed_unsigned_double_rows VALUES(1,9007199254740992),(2,9007199254740993),(3,18446744073709551615)" |> ignore
              for hint in [ ""; " IGNORE INDEX (ix_k)" ] do
                  let correlated =
                      "SELECT (SELECT COUNT(*) FROM mixed_unsigned_double_rows d" + hint
                      + " WHERE d.k > o.k) FROM mixed_big_double_selective o"
                  match run store registry correlated with
                  | ResultSet(_, [ [ Some "1" ] ]) -> ()
                  | other -> failtestf "expected MySQL's unsigned correlated count%s, got %A" hint other
                  let literal =
                      "SELECT id FROM mixed_unsigned_double_rows" + hint
                      + " WHERE k > 9007199254740992e0 ORDER BY id"
                  match run store registry literal with
                  | ResultSet(_, [ [ Some "2" ]; [ Some "3" ] ]) -> ()
                  | other -> failtestf "expected MySQL's unsigned literal rows%s, got %A" hint other

          testCase "correlated OR branches intersect broad IN and range candidates"
          <| fun _ ->
              let mutable touches = 0
              let registry =
                  registerScalar "TOUCH" (fun values ->
                      touches <- touches + 1
                      List.head values) builtins
              let store = newStore ()
              runDefault store "CREATE TABLE branch_bounds(a1 INT,a2 INT,b1 INT,b2 INT,lo1 INT,hi1 INT,lo2 INT,hi2 INT)" |> ignore
              runDefault store "CREATE TABLE branch_rows(id INT PRIMARY KEY,a INT,b INT,KEY ix_a(a),KEY ix_b(b))" |> ignore
              runDefault store "INSERT INTO branch_bounds VALUES(1,999,1,999,499,1000,899,1000)" |> ignore
              [ 1..1000 ]
              |> List.map (fun id ->
                  let a = if id <= 500 then 1 else id + 1000
                  let b = if id >= 501 && id <= 900 then 1 else id + 2000
                  sprintf "(%d,%d,%d)" id a b)
              |> String.concat ","
              |> sprintf "INSERT INTO branch_rows VALUES %s"
              |> runDefault store
              |> ignore

              for prefix, source in
                  [ "", "branch_rows d"
                    "", "(SELECT id,a,b FROM branch_rows) d"
                    "WITH passed AS (SELECT id,a,b FROM branch_rows) ", "passed d" ] do
                  touches <- 0
                  let sql =
                      prefix + "SELECT (SELECT COUNT(*) FROM " + source
                      + " WHERE TOUCH(d.id)=d.id AND ((d.a IN(o.a1,o.a2) AND d.id BETWEEN o.lo1 AND o.hi1)"
                      + " OR (d.b IN(o.b1,o.b2) AND d.id BETWEEN o.lo2 AND o.hi2))) FROM branch_bounds o"
                  match run store registry sql with
                  | ResultSet(_, [ [ Some "4" ] ]) -> ()
                  | other -> failtestf "expected MySQL's four overlapping branch matches, got %A" other
                  Expect.isLessThan touches 20 (sprintf "joint branch bounds narrow before residual evaluation for %s" source)

              touches <- 0
              let ignored =
                  "SELECT (SELECT COUNT(*) FROM branch_rows d IGNORE INDEX (PRIMARY,ix_a,ix_b)"
                  + " WHERE TOUCH(d.id)=d.id AND ((d.a IN(o.a1,o.a2) AND d.id BETWEEN o.lo1 AND o.hi1)"
                  + " OR (d.b IN(o.b1,o.b2) AND d.id BETWEEN o.lo2 AND o.hi2))) FROM branch_bounds o"
              match run store registry ignored with
              | ResultSet(_, [ [ Some "4" ] ]) -> ()
              | other -> failtestf "expected ignored keys to retain the joint branch result, got %A" other
              Expect.isGreaterThan touches 1000 "ignored keys prevent both membership and range narrowing"

          testCase "physical correlated text IN respects effective comparison collation"
          <| fun _ ->
              let mutable touches = 0
              let registry =
                  registerScalar "TOUCH" (fun values ->
                      touches <- touches + 1
                      List.head values) builtins
              let store = newStore ()
              runDefault store "CREATE TABLE indexed_ci_inner(id INT PRIMARY KEY,k VARCHAR(20) COLLATE utf8mb4_0900_ai_ci,KEY ix_k(k))" |> ignore
              runDefault store "CREATE TABLE indexed_ci_outer(k VARCHAR(20) COLLATE utf8mb4_0900_ai_ci)" |> ignore
              runDefault store "CREATE TABLE indexed_bin_outer(k VARCHAR(20) COLLATE utf8mb4_bin)" |> ignore
              runDefault store "INSERT INTO indexed_ci_outer VALUES('ALPHA')" |> ignore
              runDefault store "INSERT INTO indexed_bin_outer VALUES('ALPHA')" |> ignore
              runDefault store "INSERT INTO indexed_ci_inner VALUES(1,'alpha'),(2,'ALPHA'),(3,'beta')" |> ignore
              [ 4..103 ]
              |> List.map (fun id -> sprintf "(%d,'filler%03d')" id id)
              |> String.concat ","
              |> sprintf "INSERT INTO indexed_ci_inner VALUES %s"
              |> runDefault store
              |> ignore

              let countFrom outerTable =
                  sprintf
                      "SELECT (SELECT COUNT(*) FROM indexed_ci_inner d WHERE TOUCH(d.id)=d.id AND d.k IN(o.k)) FROM %s o"
                      outerTable
                  |> run store registry
              match countFrom "indexed_ci_outer" with
              | ResultSet(_, [ [ Some "2" ] ]) -> ()
              | other -> failtestf "expected two case-insensitive matches, got %A" other
              Expect.isLessThan touches 20 "matching collation uses the maintained text key"
              match countFrom "indexed_bin_outer" with
              | ResultSet(_, [ [ Some "1" ] ]) -> ()
              | other -> failtestf "expected one binary comparison match, got %A" other

          testCase "correlated NULL-safe equality narrows non-NULL and NULL probes"
          <| fun _ ->
              let mutable touches = 0
              let registry =
                  registerScalar "TOUCH" (fun values ->
                      touches <- touches + 1
                      List.head values) builtins
              let store = newStore ()
              runDefault store "CREATE TABLE nullsafe_inner(id INT PRIMARY KEY,k INT,KEY ix_k(k))" |> ignore
              runDefault store "CREATE TABLE nullsafe_outer(id INT PRIMARY KEY,k INT)" |> ignore
              runDefault store "INSERT INTO nullsafe_outer VALUES(1,2),(2,NULL)" |> ignore
              [ 1..1000 ]
              |> List.map (fun id ->
                  let key = if id <= 20 then "NULL" elif id <= 970 then "1" else string (id - 969)
                  sprintf "(%d,%s)" id key)
              |> String.concat ","
              |> sprintf "INSERT INTO nullsafe_inner VALUES %s"
              |> runDefault store
              |> ignore

              for source in
                  [ "nullsafe_inner d"
                    "(SELECT id,k FROM nullsafe_inner) d"
                    "(SELECT id+0 AS id,k+0 AS k FROM nullsafe_inner LIMIT 1000) d" ] do
                  for outerId, expected, expectedOr in [ 1, "1", "2"; 2, "20", "21" ] do
                      for predicate, count in [ "d.k <=> o.k", expected; "(d.k <=> o.k OR d.id=500)", expectedOr ] do
                          touches <- 0
                          let sql =
                              sprintf
                                  "SELECT (SELECT COUNT(*) FROM %s WHERE TOUCH(d.id)=d.id AND %s) FROM nullsafe_outer o WHERE o.id=%d"
                                  source predicate outerId
                          match run store registry sql with
                          | ResultSet(_, [ [ Some actual ] ]) when actual = count -> ()
                          | other -> failtestf "expected MySQL count %s for %s, got %A" count sql other
                          Expect.isLessThan touches 80 (sprintf "NULL-safe probe narrows %s" sql)

              touches <- 0
              match run store registry
                        "SELECT (SELECT COUNT(*) FROM nullsafe_inner d IGNORE INDEX (ix_k) WHERE TOUCH(d.id)=d.id AND d.k <=> o.k) FROM nullsafe_outer o WHERE o.id=1" with
              | ResultSet(_, [ [ Some "1" ] ]) -> ()
              | other -> failtestf "expected ignored-index NULL-safe count, got %A" other
              Expect.isGreaterThan touches 900 "ignoring the key restores the scan"

          testCase "materialized correlated byte equality uses exact byte keys"
          <| fun _ ->
              let mutable touches = 0
              let registry =
                  registerScalar "TOUCH" (fun values ->
                      touches <- touches + 1
                      List.head values) builtins
              let store = newStore ()
              runDefault store "CREATE TABLE byte_inner(id INT PRIMARY KEY,k VARBINARY(8))" |> ignore
              runDefault store "CREATE TABLE byte_outer(id INT PRIMARY KEY,k VARBINARY(8))" |> ignore
              runDefault store "INSERT INTO byte_outer VALUES(1,X'0001'),(2,X'03E8'),(3,NULL),(4,X'FFFF')" |> ignore
              [ 1..1000 ]
              |> List.map (fun id -> sprintf "(%d,X'%04X')" id id)
              |> String.concat ","
              |> sprintf "INSERT INTO byte_inner VALUES %s"
              |> runDefault store
              |> ignore

              let sql =
                  "SELECT o.id,(SELECT COUNT(*) FROM (SELECT DISTINCT id,k FROM byte_inner) d "
                  + "WHERE TOUCH(d.id)=d.id AND d.k=o.k) FROM byte_outer o ORDER BY o.id"
              match run store registry sql with
              | ResultSet(_, rows) ->
                  Expect.equal rows
                      [ [ Some "1"; Some "1" ]; [ Some "2"; Some "1" ]
                        [ Some "3"; Some "0" ]; [ Some "4"; Some "0" ] ]
                      "byte equality preserves exact values and NULL behavior"
              | other -> failtestf "expected MySQL byte equality counts, got %A" other
              Expect.isLessThan touches 30 "two matching byte keys avoid scanning 1,000 materialized rows per outer row"

              runDefault store "CREATE TABLE byte_text_outer(id INT PRIMARY KEY,k VARCHAR(8))" |> ignore
              runDefault store "INSERT INTO byte_text_outer VALUES(1,'A'),(2,NULL)" |> ignore
              runDefault store "INSERT INTO byte_inner VALUES(1001,X'41')" |> ignore
              touches <- 0
              let mixedSql =
                  "SELECT o.id,(SELECT COUNT(*) FROM (SELECT DISTINCT id,k FROM byte_inner) d "
                  + "WHERE TOUCH(d.id)=d.id AND d.k=o.k) FROM byte_text_outer o ORDER BY o.id"
              match run store registry mixedSql with
              | ResultSet(_, [ [ Some "1"; Some "1" ]; [ Some "2"; Some "0" ] ]) -> ()
              | other -> failtestf "expected byte/string comparison fallback, got %A" other
              Expect.isGreaterThan touches 900 "mixed byte/string coercion retains the residual scan"

          testCase "materialized correlated decimal IN probes preserve exact keys"
          <| fun _ ->
              let mutable touches = 0
              let registry =
                  registerScalar "TOUCH" (fun values ->
                      touches <- touches + 1
                      List.head values) builtins
              let store = newStore ()
              runDefault store "CREATE TABLE decimal_outer(id INT PRIMARY KEY,lo DECIMAL(10,2),hi DECIMAL(10,2))" |> ignore
              runDefault store "CREATE TABLE decimal_inner(id INT PRIMARY KEY,k DECIMAL(10,2))" |> ignore
              runDefault store "INSERT INTO decimal_outer VALUES(1,1.10,3.30),(2,2.20,NULL),(3,NULL,NULL)" |> ignore
              runDefault store "INSERT INTO decimal_inner VALUES(1,1.10),(2,2.20),(3,3.30),(4,NULL)" |> ignore
              [ 5..24 ]
              |> List.map (fun id -> sprintf "(%d,%d.50)" id id)
              |> String.concat ","
              |> sprintf "INSERT INTO decimal_inner VALUES %s"
              |> runDefault store
              |> ignore
              match run store registry
                  "SELECT o.id,(SELECT COUNT(*) FROM (SELECT id,k FROM decimal_inner LIMIT 100) d WHERE d.k IN(o.lo,o.hi) AND TOUCH(d.id)=d.id) FROM decimal_outer o ORDER BY o.id" with
              | ResultSet(_, rows) ->
                  Expect.equal rows
                      [ [ Some "1"; Some "2" ]; [ Some "2"; Some "1" ]; [ Some "3"; Some "0" ] ]
                      "decimal membership follows MySQL 8.4"
              | other -> failtestf "expected decimal IN counts, got %A" other
              Expect.isLessThan touches 10 "the decimal lookup avoids unrelated materialized rows"

          testCase "materialized correlated text IN probes retain their source collation"
          <| fun _ ->
              let mutable touches = 0
              let registry =
                  registerScalar "TOUCH" (fun values ->
                      touches <- touches + 1
                      List.head values) builtins
              let store = newStore ()
              for suffix, collation, outerRows, innerRows, expected, literal, literalExpected in
                  [ "ci", "utf8mb4_0900_ai_ci",
                    "(1,'ALPHA','beta'),(2,'ALPHA',NULL),(3,NULL,NULL)",
                    "(1,'alpha'),(2,'ALPHA'),(3,'BETA'),(4,'gamma'),(5,NULL)",
                    [ "3"; "2"; "0" ], "BETA", [ "3"; "3"; "1" ]
                    "bin", "utf8mb4_bin",
                    "(1,'ALPHA','beta'),(2,'alpha',NULL),(3,NULL,NULL)",
                    "(1,'alpha'),(2,'ALPHA'),(3,'BETA'),(4,'beta'),(5,NULL)",
                    [ "2"; "1"; "0" ], "beta", [ "2"; "2"; "1" ] ] do
                  let outerTable, innerTable = suffix + "_text_outer", suffix + "_text_inner"
                  runDefault store (sprintf "CREATE TABLE %s(id INT PRIMARY KEY,lo VARCHAR(20) COLLATE %s,hi VARCHAR(20) COLLATE %s)" outerTable collation collation) |> ignore
                  runDefault store (sprintf "CREATE TABLE %s(id INT PRIMARY KEY,k VARCHAR(20) COLLATE %s)" innerTable collation) |> ignore
                  runDefault store (sprintf "INSERT INTO %s VALUES %s" outerTable outerRows) |> ignore
                  runDefault store (sprintf "INSERT INTO %s VALUES %s" innerTable innerRows) |> ignore
                  [ 6..105 ]
                  |> List.map (fun id -> sprintf "(%d,'filler%03d')" id id)
                  |> String.concat ","
                  |> sprintf "INSERT INTO %s VALUES %s" innerTable
                  |> runDefault store
                  |> ignore
                  touches <- 0
                  let sql =
                      sprintf
                          "SELECT o.id,(SELECT COUNT(*) FROM (SELECT id,k FROM %s LIMIT 200) d WHERE d.k IN(o.lo,o.hi) AND TOUCH(d.id)=d.id) FROM %s o ORDER BY o.id"
                          innerTable outerTable
                  match run store registry sql with
                  | ResultSet(_, rows) ->
                      Expect.equal rows
                          (expected |> List.mapi (fun index count -> [ Some(string (index + 1)); Some count ])) sql
                  | other -> failtestf "expected text IN counts, got %A" other
                  Expect.isLessThan touches 20 "matching-collation text lookup avoids unrelated rows"

                  touches <- 0
                  let literalSql =
                      sprintf
                          "SELECT o.id,(SELECT COUNT(*) FROM (SELECT id,k FROM %s LIMIT 200) d WHERE d.k IN(o.lo,'%s') AND TOUCH(d.id)=d.id) FROM %s o ORDER BY o.id"
                          innerTable literal outerTable
                  match run store registry literalSql with
                  | ResultSet(_, rows) ->
                      Expect.equal rows
                          (literalExpected |> List.mapi (fun index count -> [ Some(string (index + 1)); Some count ])) literalSql
                  | other -> failtestf "expected text literal IN counts, got %A" other
                  Expect.isLessThan touches 20 "text literal uses the stored collation lookup"

              touches <- 0
              match run store registry
                  "SELECT o.id,(SELECT COUNT(*) FROM (SELECT id,k FROM ci_text_inner LIMIT 200) d WHERE d.k IN(o.lo,o.hi) AND TOUCH(d.id)=d.id) FROM bin_text_outer o ORDER BY o.id" with
              | ResultSet(_, rows) ->
                  Expect.equal rows
                      [ [ Some "1"; Some "1" ]; [ Some "2"; Some "1" ]; [ Some "3"; Some "0" ] ]
                      "a binary comparison cannot narrow through an accent-insensitive key"
              | other -> failtestf "expected mixed-collation IN counts, got %A" other

          testCase "materialized correlated ranges preserve strict bounds and NULLs"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE outer_bounds (id INT, b INT)" |> ignore
              runDefault store "CREATE TABLE inner_values (b INT)" |> ignore
              runDefault store "INSERT INTO outer_bounds VALUES (1, 1), (2, NULL)" |> ignore
              runDefault store "INSERT INTO inner_values VALUES (0), (1), (2), (NULL)" |> ignore

              let sql =
                  "WITH grouped AS (SELECT b, COUNT(*) AS n FROM inner_values GROUP BY b) "
                  + "SELECT o.id, "
                  + "(SELECT COUNT(*) FROM grouped d WHERE d.b > o.b), "
                  + "(SELECT COUNT(*) FROM grouped d WHERE d.b >= o.b), "
                  + "(SELECT COUNT(*) FROM grouped d WHERE d.b < o.b), "
                  + "(SELECT COUNT(*) FROM grouped d WHERE d.b <= o.b), "
                  + "(SELECT COUNT(*) FROM grouped d WHERE d.b BETWEEN o.b AND 2) "
                  + "FROM outer_bounds o ORDER BY o.id"

              match runDefault store sql with
              | ResultSet(_, rows) ->
                  Expect.equal
                      rows
                      [ [ Some "1"; Some "1"; Some "2"; Some "1"; Some "2"; Some "2" ]
                        [ Some "2"; Some "0"; Some "0"; Some "0"; Some "0"; Some "0" ] ]
                      "MySQL 8.4 range counts"
              | other -> failtestf "expected correlated range counts, got %A" other

          testCase "materialized correlated DATE ranges bound residual work"
          <| fun _ ->
              let mutable touches = 0
              let touch values =
                  touches <- touches + 1
                  List.head values
              let registry = registerScalar "TOUCH" touch builtins
              let store = newStore ()
              runDefault store "CREATE TABLE outer_date_bounds(id INT PRIMARY KEY,min_d DATE,max_d DATE)" |> ignore
              runDefault store "CREATE TABLE inner_date_values(id INT PRIMARY KEY,d DATE,active INT)" |> ignore
              runDefault store "INSERT INTO outer_date_bounds VALUES(1,'2026-12-20','2026-12-22'),(2,NULL,NULL)" |> ignore
              let start = System.DateOnly(2026, 1, 1)
              [ 0 .. 364 ]
              |> List.map (fun day ->
                  sprintf "(%d,'%s',1)" (day + 1) (start.AddDays(day).ToString("yyyy-MM-dd")))
              |> String.concat ","
              |> fun rows -> runDefault store ("INSERT INTO inner_date_values VALUES" + rows)
              |> ignore

              for predicate, firstCount, secondCount in
                  [ "d.d>=o.min_d", "12", "0"
                    "d.d>o.min_d", "11", "0"
                    "d.d BETWEEN o.min_d AND o.max_d", "3", "0"
                    "d.d BETWEEN o.min_d AND '2026-12-22'", "3", "0"
                    "d.d>=o.min_d OR d.id=1", "13", "1" ] do
                  touches <- 0
                  let sql =
                      "WITH grouped AS (SELECT id,d,MAX(active) AS active FROM inner_date_values GROUP BY id,d) "
                      + "SELECT o.id,(SELECT COUNT(*) FROM grouped d "
                      + "WHERE TOUCH(d.active)=1 AND (" + predicate + ")) "
                      + "FROM outer_date_bounds o ORDER BY o.id"
                  match run store registry sql with
                  | ResultSet(_, rows) ->
                      Expect.equal rows
                          [ [ Some "1"; Some firstCount ]; [ Some "2"; Some secondCount ] ]
                          ("MySQL DATE range counts for " + predicate)
                  | other -> failtestf "expected correlated DATE range counts for %s, got %A" predicate other
                  Expect.isLessThan touches 30 ("DATE range should narrow materialized candidates for " + predicate)

          testCase "materialized correlated DATETIME and TIMESTAMP ranges bound residual work"
          <| fun _ ->
              for temporalType in [ "DATETIME(6)"; "TIMESTAMP(6)" ] do
                  let mutable touches = 0
                  let touch values =
                      touches <- touches + 1
                      List.head values
                  let registry = registerScalar "TOUCH" touch builtins
                  let store = newStore ()
                  runDefault store ("CREATE TABLE outer_temporal_bounds(id INT PRIMARY KEY,min_d " + temporalType + ",max_d " + temporalType + ")") |> ignore
                  runDefault store ("CREATE TABLE inner_temporal_values(id INT PRIMARY KEY,d " + temporalType + ",active INT)") |> ignore
                  runDefault store "INSERT INTO outer_temporal_bounds VALUES(1,'2026-12-20 12:34:56.123456','2026-12-22 12:34:56.123456'),(2,NULL,NULL)" |> ignore
                  let start = System.DateTime(2026, 1, 1, 12, 34, 56, 123).AddTicks(4560L)
                  [ 0 .. 364 ]
                  |> List.map (fun day ->
                      sprintf "(%d,'%s',1)" (day + 1) (start.AddDays(float day).ToString("yyyy-MM-dd HH:mm:ss.ffffff")))
                  |> String.concat ","
                  |> fun rows -> runDefault store ("INSERT INTO inner_temporal_values VALUES" + rows)
                  |> ignore

                  for predicate, firstCount, secondCount in
                      [ "d.d>=o.min_d", "12", "0"
                        "d.d>o.min_d", "11", "0"
                        "d.d BETWEEN o.min_d AND o.max_d", "3", "0"
                        "d.d BETWEEN o.min_d AND '2026-12-22 12:34:56.123456'", "3", "0"
                        "d.d>='2026-12-30'", "2", "2"
                        "d.d>=o.min_d OR d.id=1", "13", "1" ] do
                      touches <- 0
                      let sql =
                          "WITH grouped AS (SELECT id,d,MAX(active) AS active FROM inner_temporal_values GROUP BY id,d) "
                          + "SELECT o.id,(SELECT COUNT(*) FROM grouped d "
                          + "WHERE TOUCH(d.active)=1 AND (" + predicate + ")) "
                          + "FROM outer_temporal_bounds o ORDER BY o.id"
                      match run store registry sql with
                      | ResultSet(_, rows) ->
                          Expect.equal rows
                              [ [ Some "1"; Some firstCount ]; [ Some "2"; Some secondCount ] ]
                              (temporalType + " MySQL range counts for " + predicate)
                      | other -> failtestf "expected correlated %s range counts for %s, got %A" temporalType predicate other
                      Expect.isLessThan touches 30 (temporalType + " range should narrow materialized candidates for " + predicate)

          testCase "materialized correlated TIME ranges bound residual work"
          <| fun _ ->
              let mutable touches = 0
              let touch values =
                  touches <- touches + 1
                  List.head values
              let registry = registerScalar "TOUCH" touch builtins
              let store = newStore ()
              runDefault store "CREATE TABLE outer_time_bounds(id INT PRIMARY KEY,min_d TIME(6),max_d TIME(6))" |> ignore
              runDefault store "CREATE TABLE inner_time_values(id INT PRIMARY KEY,d TIME(6),active INT)" |> ignore
              runDefault store "INSERT INTO outer_time_bounds VALUES(1,'350:12:34.123456','352:12:34.123456'),(2,NULL,NULL)" |> ignore
              let values =
                  [ "(1,'-12:12:34.123456',1)"
                    yield! [ 0 .. 364 ] |> List.map (fun hour -> sprintf "(%d,'%d:12:34.123456',1)" (hour + 2) hour) ]
                  |> String.concat ","
              runDefault store ("INSERT INTO inner_time_values VALUES" + values) |> ignore

              for predicate, firstCount, secondCount in
                  [ "d.d>=o.min_d", "15", "0"
                    "d.d>o.min_d", "14", "0"
                    "d.d BETWEEN o.min_d AND o.max_d", "3", "0"
                    "d.d BETWEEN o.min_d AND '352:12:34.123456'", "3", "0"
                    "d.d>=o.min_d OR d.id=1", "16", "1" ] do
                  touches <- 0
                  let sql =
                      "WITH grouped AS (SELECT id,d,MAX(active) AS active FROM inner_time_values GROUP BY id,d) "
                      + "SELECT o.id,(SELECT COUNT(*) FROM grouped d "
                      + "WHERE TOUCH(d.active)=1 AND (" + predicate + ")) "
                      + "FROM outer_time_bounds o ORDER BY o.id"
                  match run store registry sql with
                  | ResultSet(_, rows) ->
                      Expect.equal rows
                          [ [ Some "1"; Some firstCount ]; [ Some "2"; Some secondCount ] ]
                          ("MySQL TIME range counts for " + predicate)
                  | other -> failtestf "expected correlated TIME range counts for %s, got %A" predicate other
                  Expect.isLessThan touches 30 ("TIME range should narrow materialized candidates for " + predicate)

          testCase "materialized correlated probes choose the narrower access path"
          <| fun _ ->
              let mutable touches = 0

              let touch values =
                  touches <- touches + 1
                  List.head values

              let registry = registerScalar "TOUCH" touch builtins
              let store = newStore ()
              runDefault store "CREATE TABLE outer_bound (min_b INT)" |> ignore
              runDefault store "CREATE TABLE inner_values (a INT, b INT, active INT)" |> ignore
              runDefault store "INSERT INTO outer_bound VALUES (99)" |> ignore

              [ 0 .. 99 ]
              |> List.map (fun b -> sprintf "(1, %d, 1)" b)
              |> String.concat ", "
              |> fun values -> runDefault store ("INSERT INTO inner_values VALUES " + values)
              |> ignore

              for prefix, source in
                  [ "", "(SELECT a, b, MAX(active) AS active FROM inner_values GROUP BY a, b) d"
                    "WITH grouped AS (SELECT a, b, MAX(active) AS active FROM inner_values GROUP BY a, b) ", "grouped d" ] do
                  touches <- 0

                  let sql =
                      prefix + "SELECT EXISTS (SELECT 1 FROM " + source
                      + " WHERE TOUCH(d.active) = 1 AND d.a = 1 AND d.b >= o.min_b) FROM outer_bound o"

                  match run store registry sql with
                  | ResultSet(_, [ [ Some "1" ] ]) -> ()
                  | other -> failtestf "expected the matching row, got %A" other

                  Expect.isLessThan touches 10 "the numeric bound is narrower than the equality key"

          testCase "correlated indexed ranges respect the comparison collation"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE outer_bound (bound VARCHAR(10) COLLATE utf8mb4_bin)" |> ignore
              runDefault store "CREATE TABLE inner_values (value VARCHAR(10) COLLATE utf8mb4_0900_ai_ci, KEY ix_value(value))" |> ignore
              runDefault store "INSERT INTO outer_bound VALUES ('a')" |> ignore
              runDefault store "INSERT INTO inner_values VALUES ('Z'), ('b')" |> ignore

              for source in [ "inner_values i"; "(SELECT value FROM inner_values) i" ] do
                  let sql =
                      "SELECT (SELECT COUNT(*) FROM " + source
                      + " WHERE i.value < o.bound) FROM outer_bound o"
                  match runDefault store sql with
                  | ResultSet(_, [ [ Some "1" ] ]) -> ()
                  | other -> failtestf "expected binary comparison ordering for %s, got %A" source other

          testCase "correlated text ranges use the materialized source collation"
          <| fun _ ->
              let mutable touches = 0

              let touch values =
                  touches <- touches + 1
                  List.head values

              let registry = registerScalar "TOUCH" touch builtins
              let store = newStore ()
              runDefault store "CREATE TABLE outer_bound (min_label VARCHAR(20) COLLATE utf8mb4_0900_ai_ci)" |> ignore
              runDefault store "CREATE TABLE inner_values (label VARCHAR(20) COLLATE utf8mb4_0900_ai_ci, active INT)" |> ignore
              runDefault store "INSERT INTO outer_bound VALUES ('WORD099')" |> ignore

              [ 0 .. 99 ]
              |> List.map (fun index -> sprintf "('word%03d', 1)" index)
              |> String.concat ", "
              |> fun values -> runDefault store ("INSERT INTO inner_values VALUES " + values)
              |> ignore

              for prefix, source in
                  [ "", "(SELECT label, MAX(active) AS active FROM inner_values GROUP BY label) d"
                    "WITH grouped AS (SELECT label, MAX(active) AS active FROM inner_values GROUP BY label) ", "grouped d" ] do
                  touches <- 0

                  let sql =
                      prefix + "SELECT EXISTS (SELECT 1 FROM " + source
                      + " WHERE TOUCH(d.active) = 1 AND d.label >= o.min_label) FROM outer_bound o"

                  match run store registry sql with
                  | ResultSet(_, [ [ Some "1" ] ]) -> ()
                  | other -> failtestf "expected the case-insensitive text bound, got %A" other

                  Expect.isLessThan touches 10 "the text bound excludes lower materialized keys"

          testCase "materialized text ranges retain a stronger bound collation"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE outer_bound (min_label VARCHAR(20) COLLATE utf8mb4_bin)" |> ignore
              runDefault store "CREATE TABLE inner_values (label VARCHAR(20) COLLATE utf8mb4_0900_ai_ci)" |> ignore
              runDefault store "INSERT INTO outer_bound VALUES ('WORD099')" |> ignore
              runDefault store "INSERT INTO inner_values VALUES ('word000'), ('word099')" |> ignore

              let sql =
                  "SELECT (SELECT COUNT(*) FROM "
                  + "(SELECT label FROM inner_values GROUP BY label) d "
                  + "WHERE d.label >= o.min_label) FROM outer_bound o"

              match runDefault store sql with
              | ResultSet(_, [ [ Some "2" ] ]) -> ()
              | other -> failtestf "expected binary-bound comparison over both labels, got %A" other

          testCase "scalar subquery returning more than one row is MySQL error 1242"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE t (n INT)" |> ignore
              runDefault store "INSERT INTO t VALUES (1), (2)" |> ignore

              match runDefault store "SELECT (SELECT n FROM t) AS x" with
              | Err(1242, _) -> ()
              | other -> failtestf "expected error 1242, got %A" other

          testCase "statement-stable IN and scalar subqueries run once across outer rows"
          <| fun _ ->
              let mutable touches = 0

              let touch (values: Value list) : Value =
                  touches <- touches + 1
                  List.head values

              let registry =
                  builtins
                  |> registerScalar "TOUCH" touch
                  |> registerExtension (ScalarFunction.create "TOUCH" (fun _ values -> touch values))
              let store = newStore ()
              runDefault store "CREATE TABLE outer_rows (id INT)" |> ignore
              runDefault store "CREATE TABLE inner_rows (id INT)" |> ignore
              runDefault store "INSERT INTO outer_rows VALUES (1), (2), (3)" |> ignore
              runDefault store "INSERT INTO inner_rows VALUES (1), (2)" |> ignore

              touches <- 0

              match run store registry "SELECT id FROM outer_rows WHERE id IN (SELECT TOUCH(id) FROM inner_rows) ORDER BY id" with
              | ResultSet(_, rows) -> Expect.equal rows [ [ Some "1" ]; [ Some "2" ] ] "IN retains matching rows"
              | other -> failtestf "expected a resultset, got %A" other

              let inTouches = touches
              Expect.isLessThan inTouches 5 "the IN subquery is evaluated once, not once per outer row"

              touches <- 0

              match run store registry "SELECT id, (SELECT TOUCH(7)) AS probe FROM outer_rows ORDER BY id" with
              | ResultSet(_, rows) ->
                  Expect.equal rows [ [ Some "1"; Some "7" ]; [ Some "2"; Some "7" ]; [ Some "3"; Some "7" ] ] "scalar result is shared"
              | other -> failtestf "expected a resultset, got %A" other

              let scalarTouches = touches
              Expect.isLessThan scalarTouches 3 "the scalar subquery is evaluated once, not once per outer row"

              touches <- 0

              match run store registry "SELECT id, (SELECT TOUCH(outer_rows.id)) AS probe FROM outer_rows ORDER BY id" with
              | ResultSet(_, rows) ->
                  Expect.equal rows [ [ Some "1"; Some "1" ]; [ Some "2"; Some "2" ]; [ Some "3"; Some "3" ] ] "correlation stays per-row"
              | other -> failtestf "expected a resultset, got %A" other

              Expect.isGreaterThan touches scalarTouches "a correlated scalar subquery remains per-row"

              touches <- 0

              match run store registry "SELECT id FROM outer_rows WHERE id = ANY (SELECT TOUCH(id) FROM inner_rows) ORDER BY id" with
              | ResultSet(_, rows) -> Expect.equal rows [ [ Some "1" ]; [ Some "2" ] ] "ANY retains matching rows"
              | other -> failtestf "expected a resultset, got %A" other

              let anyTouches = touches
              Expect.isLessThan anyTouches 5 "an uncorrelated ANY subquery runs once"

              touches <- 0

              match run store registry "SELECT id FROM outer_rows WHERE id <= ALL (SELECT TOUCH(id) FROM inner_rows) ORDER BY id" with
              | ResultSet(_, rows) -> Expect.equal rows [ [ Some "1" ] ] "ALL retains only the universal match"
              | other -> failtestf "expected a resultset, got %A" other

              let allTouches = touches
              Expect.isLessThan allTouches 5 "an uncorrelated ALL subquery runs once"

              touches <- 0

              match
                  run
                      store
                      registry
                      "SELECT id FROM outer_rows WHERE id = ANY (SELECT TOUCH(id) FROM inner_rows WHERE outer_rows.id >= 0) ORDER BY id"
              with
              | ResultSet(_, rows) -> Expect.equal rows [ [ Some "1" ]; [ Some "2" ] ] "the correlated comparison still matches"
              | other -> failtestf "expected a resultset, got %A" other

              Expect.isGreaterThan touches allTouches "a correlated quantified subquery runs for every outer row"

          testCase "memoized integer IN preserves NULL and empty-set semantics"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE outer_rows (id INT)" |> ignore
              runDefault store "CREATE TABLE inner_rows (id INT)" |> ignore
              runDefault store "INSERT INTO outer_rows VALUES (1), (2), (NULL)" |> ignore
              runDefault store "INSERT INTO inner_rows VALUES (2), (NULL)" |> ignore

              match
                  runDefault
                      store
                      "SELECT id, id IN (SELECT id FROM inner_rows), id IN (SELECT id FROM inner_rows WHERE FALSE) FROM outer_rows ORDER BY id"
              with
              | ResultSet(_, rows) ->
                  Expect.equal
                      rows
                      [ [ None; None; Some "0" ]; [ Some "1"; None; Some "0" ]; [ Some "2"; Some "1"; Some "0" ] ]
                      "memoized membership retains three-valued IN behavior"
              | other -> failtestf "expected a resultset, got %A" other

          testCase "memoized string and decimal IN preserves collation and NULL semantics"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE ci_values (v VARCHAR(20) COLLATE utf8mb4_0900_ai_ci)" |> ignore
              runDefault store "CREATE TABLE bin_values (v VARCHAR(20) COLLATE utf8mb4_bin)" |> ignore
              runDefault store "CREATE TABLE decimals (v DECIMAL(10,2))" |> ignore
              runDefault store "INSERT INTO ci_values VALUES ('alpha'), (NULL)" |> ignore
              runDefault store "INSERT INTO bin_values VALUES ('alpha'), (NULL)" |> ignore
              runDefault store "INSERT INTO decimals VALUES (1.20), (NULL)" |> ignore

              match
                  runDefault
                      store
                      "SELECT 'ALPHA' IN (SELECT v FROM ci_values), 'ALPHA' IN (SELECT v FROM bin_values), 1.2 IN (SELECT v FROM decimals), 2.0 IN (SELECT v FROM decimals)"
              with
              | ResultSet(_, [ row ]) ->
                  Expect.equal row [ Some "1"; None; Some "1"; None ] "typed membership follows comparison semantics"
              | other -> failtestf "expected one typed-membership row, got %A" other

          testCase "stable integer IN narrows an indexed outer table"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE outer_rows (id INT PRIMARY KEY, label VARCHAR(10))" |> ignore
              runDefault store "CREATE TABLE inner_rows (id INT)" |> ignore
              runDefault store "INSERT INTO outer_rows VALUES (1, 'one'), (2, 'two'), (3, 'three')" |> ignore
              runDefault store "INSERT INTO inner_rows VALUES (3), (1), (1), (NULL)" |> ignore

              match runDefault store "SELECT id, label FROM outer_rows WHERE id IN (SELECT id FROM inner_rows) ORDER BY id" with
              | ResultSet(_, rows) ->
                  Expect.equal rows [ [ Some "1"; Some "one" ]; [ Some "3"; Some "three" ] ] "outer index candidates retain set semantics"
              | other -> failtestf "expected a resultset, got %A" other

          testCase "duplicate IN-subquery keys do not multiply non-unique index candidates"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE duplicate_outer (id INT PRIMARY KEY, k INT, INDEX ix_k (k))" |> ignore
              runDefault store "CREATE TABLE duplicate_inner (k INT)" |> ignore

              [ 1..200 ]
              |> List.map (fun id -> sprintf "(%d,1)" id)
              |> String.concat ","
              |> sprintf "INSERT INTO duplicate_outer VALUES %s"
              |> runDefault store
              |> ignore

              String.replicate 199 "(1)," + "(1)"
              |> sprintf "INSERT INTO duplicate_inner VALUES %s"
              |> runDefault store
              |> ignore

              match runDefault store "SELECT COUNT(*) FROM duplicate_outer WHERE k IN (SELECT k FROM duplicate_inner)" with
              | ResultSet(_, [ [ Some "200" ] ]) -> ()
              | other -> failtestf "expected each outer row once, got %A" other

          testCase "stable string and decimal IN subqueries narrow indexed outer rows"
          <| fun _ ->
              let mutable touches = 0

              let touch values =
                  touches <- touches + 1
                  List.head values

              let registry = registerScalar "TOUCH" touch builtins
              let store = newStore ()

              runDefault
                  store
                  "CREATE TABLE outer_rows (id INT PRIMARY KEY, code VARCHAR(20) COLLATE utf8mb4_bin, amount DECIMAL(10,2), INDEX ix_code (code), INDEX ix_amount (amount))"
              |> ignore

              runDefault
                  store
                  "CREATE TABLE inner_rows (code VARCHAR(20) COLLATE utf8mb4_bin, amount DECIMAL(10,2))"
              |> ignore

              [ 1 .. 100 ]
              |> List.map (fun id -> sprintf "(%d, 'code-%03d', %d.25)" id id id)
              |> String.concat ", "
              |> sprintf "INSERT INTO outer_rows VALUES %s"
              |> runDefault store
              |> ignore

              runDefault store "INSERT INTO inner_rows VALUES ('code-007', 81.25), ('code-081', 7.25), (NULL, NULL)" |> ignore

              match
                  run
                      store
                      registry
                      "SELECT id FROM outer_rows WHERE code IN (SELECT code FROM inner_rows) AND TOUCH(id) = id ORDER BY id"
              with
              | ResultSet(_, rows) -> Expect.equal rows [ [ Some "7" ]; [ Some "81" ] ] "string candidates match"
              | other -> failtestf "expected indexed string matches, got %A" other

              Expect.isLessThan touches 5 "the string index avoids evaluating every outer row"
              touches <- 0

              match
                  run
                      store
                      registry
                      "SELECT id FROM outer_rows WHERE code = ANY (SELECT code FROM inner_rows) AND TOUCH(id) = id ORDER BY id"
              with
              | ResultSet(_, rows) -> Expect.equal rows [ [ Some "7" ]; [ Some "81" ] ] "ANY candidates match"
              | other -> failtestf "expected indexed ANY matches, got %A" other

              Expect.isLessThan touches 5 "ANY shares the string index probe"
              touches <- 0

              match
                  run
                      store
                      registry
                      "SELECT id FROM outer_rows WHERE amount IN (SELECT amount FROM inner_rows) AND TOUCH(id) = id ORDER BY id"
              with
              | ResultSet(_, rows) -> Expect.equal rows [ [ Some "7" ]; [ Some "81" ] ] "decimal candidates match"
              | other -> failtestf "expected indexed decimal matches, got %A" other

              Expect.isLessThan touches 5 "the decimal index avoids evaluating every outer row"

          testCase "indexed string IN rechecks prefix collisions"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE outer_rows (id INT PRIMARY KEY, code VARCHAR(20), INDEX ix_code (code(2)))" |> ignore
              runDefault store "CREATE TABLE inner_rows (code VARCHAR(20))" |> ignore
              runDefault store "INSERT INTO outer_rows VALUES (1, 'ab-target'), (2, 'ab-other'), (3, 'different')" |> ignore
              runDefault store "INSERT INTO inner_rows VALUES ('ab-target')" |> ignore

              match runDefault store "SELECT id FROM outer_rows WHERE code IN (SELECT code FROM inner_rows) ORDER BY id" with
              | ResultSet(_, rows) -> Expect.equal rows [ [ Some "1" ] ] "the full IN predicate filters prefix candidates"
              | other -> failtestf "expected only the full string match, got %A" other

          testCase "stable row IN subqueries narrow composite indexes"
          <| fun _ ->
              let mutable touches = 0

              let touch values =
                  touches <- touches + 1
                  List.head values

              let registry = registerScalar "TOUCH" touch builtins
              let store = newStore ()

              runDefault
                  store
                  "CREATE TABLE outer_rows (id INT PRIMARY KEY, tenant_id INT, status VARCHAR(20), INDEX ix_tenant_status (tenant_id, status))"
              |> ignore

              runDefault store "CREATE TABLE inner_rows (tenant_id INT, status VARCHAR(20))" |> ignore

              [ 1 .. 100 ]
              |> List.map (fun id -> sprintf "(%d, %d, 'status-%03d')" id (id % 5) id)
              |> String.concat ", "
              |> sprintf "INSERT INTO outer_rows VALUES %s"
              |> runDefault store
              |> ignore

              runDefault
                  store
                  "INSERT INTO inner_rows VALUES (2, 'status-007'), (1, 'status-081'), (2, 'status-007'), (NULL, 'status-010'), (0, NULL)"
              |> ignore

              match
                  run
                      store
                      registry
                      "SELECT id FROM outer_rows WHERE (status, tenant_id) IN (SELECT status, tenant_id FROM inner_rows) AND TOUCH(id) = id ORDER BY id"
              with
              | ResultSet(_, rows) -> Expect.equal rows [ [ Some "7" ]; [ Some "81" ] ] "composite candidates match"
              | other -> failtestf "expected indexed composite matches, got %A" other

              Expect.isLessThan touches 5 "the composite index avoids evaluating every outer row"

          testCase "EXISTS stops after its first matching row"
          <| fun _ ->
              let mutable touches = 0

              let touch (values: Value list) : Value =
                  touches <- touches + 1
                  List.head values

              let registry = registerScalar "TOUCH" touch builtins
              let store = newStore ()
              runDefault store "CREATE TABLE inner_rows (id INT)" |> ignore
              let values = [ for id in 1 .. 100 -> sprintf "(%d)" id ] |> String.concat ", "
              runDefault store (sprintf "INSERT INTO inner_rows VALUES %s" values) |> ignore

              match run store registry "SELECT EXISTS (SELECT 1 FROM inner_rows WHERE TOUCH(id) > 0) AS present" with
              | ResultSet(_, [ [ Some "1" ] ]) -> ()
              | other -> failtestf "expected exists=1, got %A" other

              Expect.isLessThan touches 5 "EXISTS stops after its first matching row"

          testCase "derived table: FROM (SELECT ...) AS t"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE t (n INT)" |> ignore
              runDefault store "INSERT INTO t VALUES (1), (2), (3)" |> ignore

              match runDefault store "SELECT doubled FROM (SELECT n * 2 AS doubled FROM t) AS d WHERE doubled > 2 ORDER BY doubled" with
              | ResultSet([ "doubled" ], rows) -> Expect.equal rows [ [ Some "4" ]; [ Some "6" ] ] "derived table filtered and projected"
              | other -> failtestf "expected a derived-table resultset, got %A" other

          testCase "a derived table's columns compare numerically, not as re-wrapped text"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE nums (n INT)" |> ignore
              runDefault store "INSERT INTO nums VALUES (2), (10), (9)" |> ignore

              match runDefault store "SELECT MAX(y.n) AS m FROM (SELECT n FROM nums) y" with
              | ResultSet([ "m" ], [ [ Some "10" ] ]) -> ()
              | other -> failtestf "expected MAX to compare numerically (10), got %A" other

              match runDefault store "SELECT y.n FROM (SELECT n FROM nums) y ORDER BY y.n" with
              | ResultSet([ "n" ], rows) ->
                  Expect.equal rows [ [ Some "2" ]; [ Some "9" ]; [ Some "10" ] ] "ORDER BY sorts numerically, not lexicographically"
              | other -> failtestf "expected a numerically-sorted resultset, got %A" other

          testCase "LEFT JOIN (SELECT ...) AS t ON ... — a derived table as a JOIN target, not just the leading FROM"
          <| fun _ ->
              // Eloquent's leftJoinSub/joinSub send exactly this shape.
              let store = newStore ()
              runDefault store "CREATE TABLE users (id INT, name VARCHAR(20))" |> ignore
              runDefault store "CREATE TABLE orders (user_id INT, total INT)" |> ignore
              runDefault store "INSERT INTO users VALUES (1, 'alice'), (2, 'bob')" |> ignore
              runDefault store "INSERT INTO orders VALUES (1, 10), (1, 5)" |> ignore

              match
                  runDefault
                      store
                      "SELECT users.name, o.total_spent FROM users LEFT JOIN (SELECT user_id, SUM(total) AS total_spent FROM orders GROUP BY user_id) AS o ON users.id = o.user_id ORDER BY users.id"
              with
              | ResultSet([ "name"; "total_spent" ], rows) ->
                  Expect.equal rows [ [ Some "alice"; Some "15" ]; [ Some "bob"; None ] ] "bob has no orders, padded with NULL"
              | other -> failtestf "expected a joined-against-subquery resultset, got %A" other

          testCase "derived joins filter multi-table UPDATE and DELETE targets"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE t1 (id INT, n INT)" |> ignore
              runDefault store "CREATE TABLE source (id INT, n INT)" |> ignore
              runDefault store "INSERT INTO t1 VALUES (1, 10), (2, 20), (3, 30)" |> ignore
              runDefault store "INSERT INTO source VALUES (1, 5), (2, 0), (3, 7)" |> ignore

              match runDefault store "UPDATE t1 JOIN (SELECT id, n FROM source WHERE n > 0) dt ON t1.id = dt.id SET t1.n = dt.n" with
              | Affected 2UL -> ()
              | other -> failtestf "expected two updated rows, got %A" other

              match runDefault store "SELECT id, n FROM t1 ORDER BY id" with
              | ResultSet(_, rows) ->
                  Expect.equal rows [ [ Some "1"; Some "5" ]; [ Some "2"; Some "20" ]; [ Some "3"; Some "7" ] ] "the derived rows supply update values"
              | other -> failtestf "expected updated rows, got %A" other

              match runDefault store "DELETE t1 FROM t1 JOIN (SELECT id FROM source WHERE n = 0) dt ON t1.id = dt.id" with
              | Affected 1UL -> ()
              | other -> failtestf "expected one deleted row, got %A" other

              match runDefault store "SELECT id FROM t1 ORDER BY id" with
              | ResultSet(_, rows) -> Expect.equal rows [ [ Some "1" ]; [ Some "3" ] ] "only the physical target is deleted"
              | other -> failtestf "expected surviving rows, got %A" other

              match runDefault store "UPDATE t1 JOIN (SELECT id FROM source) dt ON t1.id = dt.id SET dt.id = 9" with
              | Err(1288, _) -> ()
              | other -> failtestf "expected a non-updatable derived target error, got %A" other

              match runDefault store "EXPLAIN UPDATE t1 JOIN (SELECT id FROM source) dt ON t1.id = dt.id SET t1.n = 1" with
              | ResultSet _ -> ()
              | other -> failtestf "expected a derived UPDATE plan, got %A" other

          testCase "a scalar subquery's comparison is numeric, not lexicographic text"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE nums (n INT)" |> ignore
              runDefault store "INSERT INTO nums VALUES (2), (10), (9)" |> ignore

              match runDefault store "SELECT (SELECT MAX(n) FROM nums) > (SELECT MIN(n) FROM nums) AS r" with
              | ResultSet([ "r" ], [ [ Some "1" ] ]) -> ()
              | other -> failtestf "expected 10 > 2 to be true, got %A" other ]
