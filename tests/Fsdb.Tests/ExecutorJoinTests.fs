module Fsdb.Tests.ExecutorJoinTests

open Expecto
open Fsdb.Ast
open Fsdb.Value
open Fsdb.Storage
open Fsdb.Functions
open Fsdb.Executor
open TestSupport.SqlCommentMutation

let private run = TestSupport.Sql.execute
let private runDefault = TestSupport.Sql.executeDefault
let private newStore () = create ()

let tests =
    testList
        "JOIN"
        [ testCase "WHERE narrows a source that no outer join can null-extend"
          <| fun _ ->
              let store = newStore ()
              for sql in
                  [ "CREATE TABLE u (id INT PRIMARY KEY, k INT)"
                    "CREATE TABLE o (id INT PRIMARY KEY, uid INT, v INT, KEY(uid))"
                    "INSERT INTO u VALUES (1,10),(2,20),(3,30)"
                    "INSERT INTO o VALUES (1,1,5),(2,1,6),(3,3,7),(4,9,8)" ] do
                  runDefault store sql |> ignore

              let accessTypes sql =
                  match runDefault store ("EXPLAIN " + sql) with
                  | ResultSet(columns, rows) ->
                      let column = List.findIndex ((=) "type") columns
                      rows |> List.map (List.item column)
                  | other -> failtestf "%s returned %A" sql other

              let expect sql types rows =
                  Expect.equal (accessTypes sql) (types |> List.map Some) ("EXPLAIN " + sql)
                  match runDefault store sql with
                  | ResultSet(_, actual) -> Expect.equal (List.sort actual) (List.sort rows) sql
                  | other -> failtestf "%s returned %A" sql other

              expect "SELECT u.id,o.v FROM u LEFT JOIN o ON o.uid=u.id WHERE u.id=1" [ "const"; "ref" ] [ [ Some "1"; Some "5" ]; [ Some "1"; Some "6" ] ]
              expect "SELECT u.id,o.v FROM u LEFT JOIN o ON o.uid=u.id WHERE u.id=2" [ "const"; "ref" ] [ [ Some "2"; None ] ]

              // Predicates on a null-extended source still run after the join.
              for sql, rows in
                  [ "SELECT u.id FROM u LEFT JOIN o ON o.uid=u.id WHERE o.v IS NULL", [ [ Some "2" ] ]
                    "SELECT o.id,u.id FROM u RIGHT JOIN o ON o.uid=u.id WHERE u.id IS NULL", [ [ Some "4"; None ] ]
                    "SELECT o.id,u.id FROM u RIGHT JOIN o ON o.uid=u.id WHERE o.id=4", [ [ Some "4"; None ] ]
                    "SELECT u.id,o.id,x.id FROM u JOIN o ON o.uid=u.id RIGHT JOIN u x ON x.id=u.id WHERE x.id=2 AND u.id IS NULL", [ [ None; None; Some "2" ] ]
                    "SELECT u.id,x.id FROM u LEFT JOIN o ON o.uid=u.id JOIN u x ON x.k=30 WHERE x.id=3 AND u.id=2", [ [ Some "2"; Some "3" ] ] ] do
                  match runDefault store sql with
                  | ResultSet(_, actual) -> Expect.equal actual rows sql
                  | other -> failtestf "%s returned %A" sql other

          testCase "outer-join grouping only propagates dependencies toward the nullable side"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE fd_parent (id INT PRIMARY KEY, grp INT, label VARCHAR(20))" |> ignore
              runDefault store "CREATE TABLE fd_child (grp INT NOT NULL UNIQUE, label VARCHAR(20))" |> ignore
              runDefault store "CREATE TABLE fd_empty_child (parent_id INT)" |> ignore
              runDefault store "INSERT INTO fd_parent VALUES (1,7,'a'),(2,7,'b')" |> ignore
              runDefault store "INSERT INTO fd_child VALUES (7,'hit')" |> ignore

              let rejected =
                  [ "SELECT c.parent_id,p.label,COUNT(*) FROM fd_parent p LEFT JOIN fd_empty_child c ON c.parent_id=p.id GROUP BY c.parent_id"
                    "SELECT c.parent_id,p.label,COUNT(*) FROM fd_empty_child c RIGHT JOIN fd_parent p ON c.parent_id=p.id GROUP BY c.parent_id"
                    "SELECT c.grp,p.label,COUNT(*) FROM fd_parent p LEFT JOIN fd_child c ON p.grp=c.grp GROUP BY c.grp"
                    "SELECT p.grp,c.label,COUNT(*) FROM fd_parent p LEFT JOIN fd_child c ON p.grp=c.grp AND p.id=1 GROUP BY p.grp"
                    "SELECT c.grp,p.label,COUNT(*) FROM fd_child c RIGHT JOIN fd_parent p ON p.grp=c.grp GROUP BY c.grp"
                    "SELECT p.grp,c.label,COUNT(*) FROM fd_child c RIGHT JOIN fd_parent p ON p.grp=c.grp AND p.id=1 GROUP BY p.grp" ]

              for sql in rejected do
                  match runDefault store sql with
                  | Err(1055, _) -> ()
                  | other -> failtestf "expected ONLY_FULL_GROUP_BY error for %s, got %A" sql other

              match runDefault store "SELECT p.grp,c.label,COUNT(*) FROM fd_parent p LEFT JOIN fd_child c ON p.grp=c.grp GROUP BY p.grp" with
              | ResultSet(_, [ [ Some "7"; Some "hit"; Some "2" ] ]) -> ()
              | other -> failtestf "preserved-side group should determine unique child label, got %A" other

              match runDefault store "SELECT p.id,c.label,COUNT(*) FROM fd_parent p LEFT JOIN fd_child c ON p.grp=c.grp GROUP BY p.id ORDER BY p.id" with
              | ResultSet(_, [ [ Some "1"; Some "hit"; Some "1" ]; [ Some "2"; Some "hit"; Some "1" ] ]) -> ()
              | other -> failtestf "a preserved primary key should determine its joined child, got %A" other

              match runDefault store "SELECT p.grp,c.label,COUNT(*) FROM fd_child c RIGHT JOIN fd_parent p ON p.grp=c.grp GROUP BY p.grp" with
              | ResultSet(_, [ [ Some "7"; Some "hit"; Some "2" ] ]) -> ()
              | other -> failtestf "RIGHT JOIN should preserve the same dependency direction, got %A" other

          testCase "nullable unique join keys determine outer-joined rows only when ON rejects their NULLs"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE fd_parent (id INT PRIMARY KEY, grp INT)" |> ignore
              runDefault store "CREATE TABLE fd_child (grp INT UNIQUE, label VARCHAR(20), other INT)" |> ignore
              runDefault store "INSERT INTO fd_parent VALUES (1,7),(2,7),(3,NULL)" |> ignore
              runDefault store "INSERT INTO fd_child VALUES (7,'hit',1),(NULL,'orphan1',2),(NULL,'orphan2',3)" |> ignore

              let accepted =
                  [ "SELECT p.grp,c.label,COUNT(*) FROM fd_parent p LEFT JOIN fd_child c ON p.grp=c.grp GROUP BY p.grp ORDER BY p.grp"
                    "SELECT c.grp,c.label,COUNT(*) FROM fd_parent p LEFT JOIN fd_child c ON p.grp=c.grp GROUP BY c.grp ORDER BY c.grp"
                    "SELECT p.grp,c.label,COUNT(*) FROM fd_child c RIGHT JOIN fd_parent p ON p.grp=c.grp GROUP BY p.grp ORDER BY p.grp" ]

              for sql in accepted do
                  match runDefault store sql with
                  | ResultSet(_, [ [ None; None; Some "1" ]; [ Some "7"; Some "hit"; Some "2" ] ]) -> ()
                  | other -> failtestf "nullable unique outer-join key should determine the child for %s, got %A" sql other

              for sql in
                  [ "SELECT c.grp,c.label,COUNT(*) FROM fd_child c GROUP BY c.grp"
                    "SELECT c.grp,c.label,COUNT(*) FROM fd_parent p LEFT JOIN fd_child c ON p.id=c.other GROUP BY c.grp"
                    "SELECT p.grp,c.label,COUNT(*) FROM fd_parent p LEFT JOIN fd_child c ON p.grp=c.grp AND p.id=1 GROUP BY p.grp" ] do
                  match runDefault store sql with
                  | Err(1055, _) -> ()
                  | other -> failtestf "nullable key should not overdetermine %s, got %A" sql other

          testCase "USING and NATURAL outer joins expose their key equalities to grouping validation"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE fd_parent (id INT PRIMARY KEY, label VARCHAR(20))" |> ignore
              runDefault store "CREATE TABLE fd_child (id INT NOT NULL UNIQUE, tag VARCHAR(20))" |> ignore
              runDefault store "INSERT INTO fd_parent VALUES (1,'a'),(2,'b')" |> ignore
              runDefault store "INSERT INTO fd_child VALUES (1,'hit')" |> ignore

              for sql in
                  [ "SELECT p.id,c.tag,COUNT(*) FROM fd_parent p LEFT JOIN fd_child c USING(id) GROUP BY p.id ORDER BY p.id"
                    "SELECT id,c.tag,COUNT(*) FROM fd_parent p LEFT JOIN fd_child c USING(id) GROUP BY id ORDER BY id"
                    "SELECT p.id,c.tag,COUNT(*) FROM fd_parent p NATURAL LEFT JOIN fd_child c GROUP BY p.id ORDER BY p.id"
                    "SELECT p.id,c.tag,COUNT(*) FROM fd_child c RIGHT JOIN fd_parent p USING(id) GROUP BY p.id ORDER BY p.id" ] do
                  match runDefault store sql with
                  | ResultSet(_, [ [ Some "1"; Some "hit"; Some "1" ]; [ Some "2"; None; Some "1" ] ]) -> ()
                  | other -> failtestf "joined key should determine the unique child for %s, got %A" sql other

              match runDefault store "SELECT c.id,p.label,COUNT(*) FROM fd_parent p LEFT JOIN fd_child c USING(id) GROUP BY c.id" with
              | Err(1055, _) -> ()
              | other -> failtestf "nullable-side key must not determine the parent, got %A" other

          testCase "grouped join operands retain physical unique keys for outer-join grouping"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE fd_parent (id INT PRIMARY KEY, label VARCHAR(20))" |> ignore
              runDefault store "CREATE TABLE fd_child (id INT PRIMARY KEY, pid INT UNIQUE, label VARCHAR(20))" |> ignore
              runDefault store "CREATE TABLE fd_grandchild (cid INT, tag VARCHAR(20))" |> ignore
              runDefault store "INSERT INTO fd_parent VALUES (1,'a'),(2,'b')" |> ignore
              runDefault store "INSERT INTO fd_child VALUES (10,1,'child')" |> ignore
              runDefault store "INSERT INTO fd_grandchild VALUES (10,'x'),(10,'y')" |> ignore

              let joined =
                  "FROM fd_parent p LEFT JOIN (fd_child c JOIN fd_grandchild d ON c.id=d.cid) ON p.id=c.pid"

              match runDefault store ("SELECT p.id,c.label,COUNT(*) " + joined + " GROUP BY p.id ORDER BY p.id") with
              | ResultSet(_, [ [ Some "1"; Some "child"; Some "2" ]; [ Some "2"; None; Some "1" ] ]) -> ()
              | other -> failtestf "the grouped child retains its unique key, got %A" other

              for sql in
                  [ "SELECT c.pid,p.label,COUNT(*) " + joined + " GROUP BY c.pid"
                    "SELECT p.id,d.tag,COUNT(*) " + joined + " GROUP BY p.id" ] do
                  match runDefault store sql with
                  | Err(1055, _) -> ()
                  | other -> failtestf "grouped source must not infer an unrelated label for %s, got %A" sql other

          testCase "INNER JOIN matches rows across two aliased instances of the same table"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE crud (id INT, name VARCHAR(10), qty INT)" |> ignore
              runDefault store "INSERT INTO crud VALUES (1, 'widget', 5), (2, 'gadget', 9)" |> ignore

              match runDefault store "SELECT c.name, d.qty FROM crud AS c INNER JOIN crud AS d ON c.id = d.id ORDER BY c.id" with
              | ResultSet([ "name"; "qty" ], rows) ->
                  Expect.equal rows [ [ Some "widget"; Some "5" ]; [ Some "gadget"; Some "9" ] ] "each row joined to itself"
              | other -> failtestf "expected a joined resultset, got %A" other

          testCase "TIMESTAMP payload columns keep equality joins off the nested-loop path"
          <| fun _ ->
              for indexed in [ false; true ] do
                  let store = newStore ()
                  runDefault store "CREATE TABLE ts_owner (id BIGINT UNSIGNED PRIMARY KEY, created_at TIMESTAMP NULL)" |> ignore
                  let ownerIndex = if indexed then ", KEY (owner_id)" else ""
                  runDefault store (sprintf "CREATE TABLE ts_item (id BIGINT UNSIGNED PRIMARY KEY, owner_id BIGINT UNSIGNED NOT NULL, created_at TIMESTAMP NULL%s)" ownerIndex) |> ignore
                  let owners = [ 1 .. 100 ] |> List.map (sprintf "(%d, '2026-01-02 03:04:05')") |> String.concat ","
                  let items = [ 1 .. 200 ] |> List.map (fun id -> sprintf "(%d, %d, '2026-02-03 04:05:06')" id ((id % 100) + 1)) |> String.concat ","
                  runDefault store ("INSERT INTO ts_owner VALUES " + owners) |> ignore
                  runDefault store ("INSERT INTO ts_item VALUES " + items) |> ignore

                  let mutable evaluated = 0
                  let countCandidate _ =
                      evaluated <- evaluated + 1
                      VInt 1L
                  let registry = builtins |> registerScalar "COUNT_CANDIDATE" countCandidate

                  let sql =
                      "SELECT COUNT(*), MIN(o.created_at), MAX(i.created_at) FROM ts_owner o JOIN ts_item i ON COUNT_CANDIDATE(i.id) = 1 AND o.id = i.owner_id"

                  match run store registry sql with
                  | ResultSet(_, [ [ Some "200"; Some "2026-01-02 03:04:05"; Some "2026-02-03 04:05:06" ] ]) -> ()
                  | other -> failtestf "expected 200 joined rows with readable timestamps (indexed=%b), got %A" indexed other

                  Expect.equal evaluated 200 (sprintf "only key-matched pairs reach the residual (indexed=%b)" indexed)

          testCase "unsigned hash-join keys match exactly across the full BIGINT UNSIGNED range"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE u_left (k BIGINT UNSIGNED, label VARCHAR(5))" |> ignore
              runDefault store "CREATE TABLE u_right (k BIGINT UNSIGNED, s BIGINT)" |> ignore
              runDefault store "INSERT INTO u_left VALUES (18446744073709551615, 'max'), (18446744073709551614, 'max-1'), (9223372036854775808, 'mid'), (1, 'one'), (NULL, 'null')" |> ignore
              runDefault store "INSERT INTO u_right VALUES (18446744073709551615, -1), (9223372036854775808, 0), (1, 1), (NULL, NULL)" |> ignore

              match runDefault store "SELECT l.label FROM u_left l JOIN u_right r ON l.k = r.k ORDER BY l.label" with
              | ResultSet(_, rows) ->
                  Expect.equal rows [ [ Some "max" ]; [ Some "mid" ]; [ Some "one" ] ] "neighbouring large keys share a double bucket but stay distinct"
              | other -> failtestf "expected an unsigned-key resultset, got %A" other

              match runDefault store "SELECT l.label FROM u_left l JOIN u_right r ON l.k = r.s ORDER BY l.label" with
              | ResultSet(_, rows) -> Expect.equal rows [ [ Some "one" ] ] "a signed -1 never equals an unsigned maximum"
              | other -> failtestf "expected a mixed-sign resultset, got %A" other

          testCase "TIMESTAMP join keys still compare their stored instants"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE ts_left (at TIMESTAMP NULL, label VARCHAR(5))" |> ignore
              runDefault store "CREATE TABLE ts_right (at TIMESTAMP NULL, KEY (at))" |> ignore
              runDefault store "INSERT INTO ts_left VALUES ('2026-01-01 00:00:00', 'a'), ('2026-01-02 00:00:00', 'b'), (NULL, 'n')" |> ignore
              runDefault store "INSERT INTO ts_right VALUES ('2026-01-02 00:00:00'), (NULL)" |> ignore

              match runDefault store "SELECT l.label, r.at FROM ts_left l JOIN ts_right r ON l.at = r.at" with
              | ResultSet(_, [ [ Some "b"; Some "2026-01-02 00:00:00" ] ]) -> ()
              | other -> failtestf "expected only the equal instant to match, got %A" other

          testCase "joins may inspect over a million rejected candidate pairs"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE cap_a(n INT)" |> ignore
              runDefault store "CREATE TABLE cap_b(n INT)" |> ignore
              let values = [ 0 .. 1000 ] |> List.map (sprintf "(%d)") |> String.concat ","
              runDefault store ("INSERT INTO cap_a VALUES" + values) |> ignore
              runDefault store "INSERT INTO cap_b SELECT * FROM cap_a" |> ignore
              for kind, expected in [ "JOIN", "0"; "LEFT JOIN", "1001"; "RIGHT JOIN", "1001" ] do
                  let sql = "SELECT COUNT(*) AS n FROM cap_a a " + kind + " cap_b b ON a.n+b.n<0"
                  Expect.equal (runDefault store sql)
                      (ResultSet([ "n" ], [ [ Some expected ] ])) kind
              use cancellation = new System.Threading.CancellationTokenSource()
              let mutable inspected = 0
              let rejectAndCancel _ =
                  inspected <- inspected + 1
                  if inspected = 1_000_001 then cancellation.Cancel()
                  VInt 0L
              let registry = builtins |> registerScalar "REJECT_AND_CANCEL" rejectAndCancel
              Fsdb.Limits.queryCancellation.Value <- cancellation.Token
              try
                  Expect.throwsT<System.OperationCanceledException>
                      (fun () -> run store registry "SELECT COUNT(*) FROM cap_a a JOIN cap_b b ON REJECT_AND_CANCEL(a.n+b.n)=1" |> ignore)
                      "joins remain cancellable beyond the former candidate ceiling"
                  Expect.isGreaterThan inspected 1_000_000 "cancellation occurs after the former ceiling"
              finally
                  Fsdb.Limits.queryCancellation.Value <- System.Threading.CancellationToken.None

          testCase "equality joins with residuals accept over a million candidates"
          <| fun _ ->
              for indexed in [ false; true ] do
                  let store = newStore ()
                  let index = if indexed then ",KEY(k)" else ""
                  runDefault store ("CREATE TABLE cap_keys(n INT,k INT" + index + ")") |> ignore
                  let values = [ 0 .. 1000 ] |> List.map (sprintf "(%d,1)") |> String.concat ","
                  runDefault store ("INSERT INTO cap_keys VALUES" + values) |> ignore
                  for kind, expected in [ "JOIN", "0"; "LEFT JOIN", "1001"; "RIGHT JOIN", "1001" ] do
                      let sql = "SELECT COUNT(*) AS n FROM cap_keys a " + kind + " cap_keys b ON a.k=b.k AND a.n+b.n<0"
                      Expect.equal (runDefault store sql)
                          (ResultSet([ "n" ], [ [ Some expected ] ])) sql
                  let limited = "SELECT 1 AS n FROM cap_keys a JOIN cap_keys b ON a.k=b.k AND a.n+b.n<0 LIMIT 1"
                  Expect.equal (runDefault store limited) (ResultSet([ "n" ], [])) limited

          testCase "table STRAIGHT_JOIN supports reads, views, and joined mutations"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE straight_left(id INT PRIMARY KEY,v INT)" |> ignore
              runDefault store "CREATE TABLE straight_right(id INT PRIMARY KEY)" |> ignore
              runDefault store "INSERT INTO straight_left VALUES(1,10),(2,20),(3,30)" |> ignore
              runDefault store "INSERT INTO straight_right VALUES(2),(3)" |> ignore
              let expectRows sql expected =
                  match runDefault store sql with
                  | ResultSet(_, rows) -> Expect.equal rows expected sql
                  | other -> failtestf "expected rows, got %A" other
              expectRows "SELECT COUNT(*) FROM straight_left a STRAIGHT_JOIN straight_right b" [ [ Some "6" ] ]
              expectRows "SELECT id FROM straight_left a STRAIGHT_JOIN straight_right b USING(id) ORDER BY id" [ [ Some "2" ]; [ Some "3" ] ]
              Expect.equal
                  (runDefault store "CREATE VIEW straight_view AS SELECT a.id,a.v FROM straight_left a STRAIGHT_JOIN straight_right b ON a.id=b.id")
                  (Affected 0UL)
                  "the join constraint survives a view definition"
              expectRows "SELECT IS_UPDATABLE FROM information_schema.views WHERE TABLE_NAME='straight_view'" [ [ Some "YES" ] ]
              for sql in
                  [ "UPDATE straight_view SET v=v+1 WHERE id=2"
                    "UPDATE straight_left a STRAIGHT_JOIN straight_right b ON a.id=b.id SET a.v=a.v+1 WHERE b.id=3"
                    "DELETE a FROM straight_left a STRAIGHT_JOIN straight_right b ON a.id=b.id WHERE b.id=3" ] do
                  Expect.equal (runDefault store sql) (Affected 1UL) "one matching row changes"
              expectRows "SELECT id,v FROM straight_left ORDER BY id" [ [ Some "1"; Some "10" ]; [ Some "2"; Some "21" ] ]
              expectRows
                  "SELECT a.id,x.n FROM straight_left a STRAIGHT_JOIN LATERAL (SELECT a.v+1 AS n) x ON TRUE ORDER BY a.id"
                  [ [ Some "1"; Some "11" ]; [ Some "2"; Some "22" ] ]
              expectRows
                  "SELECT a.id,j.n FROM straight_left a STRAIGHT_JOIN JSON_TABLE(JSON_ARRAY(a.v),'$[*]' COLUMNS(n INT PATH '$')) j ON TRUE ORDER BY a.id"
                  [ [ Some "1"; Some "10" ]; [ Some "2"; Some "21" ] ]

          testCase "inner joins respect global and local STRAIGHT_JOIN constraints"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE base_rows (id INT PRIMARY KEY, marker INT)" |> ignore
              runDefault store "CREATE TABLE large_rows (id INT PRIMARY KEY, base_id INT, future_key INT, INDEX ix_large_base (base_id))" |> ignore
              runDefault store "CREATE TABLE small_rows (id INT PRIMARY KEY, base_id INT, INDEX ix_small_base (base_id))" |> ignore
              runDefault store "INSERT INTO base_rows VALUES (1, 7), (2, 8)" |> ignore

              [ 1..100 ]
              |> List.map (fun id -> sprintf "(%d, %d, %d)" id (if id = 1 then 7 else 8) id)
              |> String.concat ","
              |> sprintf "INSERT INTO large_rows VALUES %s"
              |> runDefault store
              |> ignore

              runDefault store "INSERT INTO small_rows VALUES (1, 7)" |> ignore

              let sql =
                  "SELECT marker FROM base_rows "
                  + "JOIN large_rows ON large_rows.base_id = marker "
                  + "JOIN small_rows ON small_rows.base_id = marker"

              let explainedTables query =
                  runDefault store ("EXPLAIN " + query)
                  |> TestSupport.Sql.explainRows
                  |> List.choose _.Table

              Expect.equal
                  (explainedTables sql)
                  [ "base_rows"; "small_rows"; "large_rows" ]
                  "the smaller ready indexed source runs first"

              Expect.equal
                  (explainedTables (sql.Replace("SELECT ", "SELECT STRAIGHT_JOIN ")))
                  [ "base_rows"; "large_rows"; "small_rows" ]
                  "STRAIGHT_JOIN preserves source order"

              Expect.equal
                  (explainedTables (sql.Replace("JOIN large_rows", "STRAIGHT_JOIN large_rows")))
                  [ "base_rows"; "small_rows"; "large_rows" ]
                  "the selective join may move before a straight join whose predecessor is already bound"

              for constrained in
                  [ sql.Replace("JOIN small_rows", "STRAIGHT_JOIN small_rows")
                    sql.Replace("JOIN ", "STRAIGHT_JOIN ") ] do
                  Expect.equal
                      (explainedTables constrained)
                      [ "base_rows"; "large_rows"; "small_rows" ]
                      "a straight join waits for every source in its written left prefix"

              Expect.equal
                  (explainedTables (sql.Replace("SELECT marker", "SELECT *")))
                  [ "base_rows"; "large_rows"; "small_rows" ]
                  "an unqualified star preserves result-column order"

              Expect.equal
                  (explainedTables (sql.Replace("SELECT marker", "SELECT base_rows.id AS chosen") + " ORDER BY chosen"))
                  [ "base_rows"; "large_rows"; "small_rows" ]
                  "a projection alias is not mistaken for a source column"

              match
                  runDefault
                      store
                      ("SELECT base_rows.id FROM base_rows "
                       + "JOIN small_rows ON small_rows.base_id = future_key "
                       + "JOIN large_rows ON large_rows.base_id = base_rows.marker")
              with
              | Err(1054, _) -> ()
              | other -> failtestf "expected a forward bare reference to remain out of scope, got %A" other

              for query in [ sql; sql.Replace("JOIN large_rows", "STRAIGHT_JOIN large_rows"); sql.Replace("JOIN small_rows", "STRAIGHT_JOIN small_rows") ] do
                  match runDefault store (query + " ORDER BY base_rows.id") with
                  | ResultSet(_, rows) -> Expect.equal rows [ [ Some "7" ] ] "reordering preserves the bare-column result"
                  | other -> failtestf "expected joined rows, got %A" other

          testCase "join ordering recognizes composite equality probes"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE base_pairs (tenant_id INT, code INT)" |> ignore
              runDefault store "CREATE TABLE large_single (id INT PRIMARY KEY, tenant_id INT, KEY ix_tenant (tenant_id))" |> ignore

              runDefault
                  store
                  "CREATE TABLE small_composite (id INT PRIMARY KEY, tenant_id INT, code INT, KEY ix_pair (tenant_id, code))"
              |> ignore

              runDefault store "INSERT INTO base_pairs VALUES (1, 10)" |> ignore

              [ 1..100 ]
              |> List.map (fun id -> sprintf "(%d,1)" id)
              |> String.concat ","
              |> fun rows -> runDefault store ("INSERT INTO large_single VALUES " + rows)
              |> ignore

              runDefault store "INSERT INTO small_composite VALUES (1, 1, 10)" |> ignore

              let sql =
                  "SELECT b.tenant_id FROM base_pairs b "
                  + "JOIN large_single l ON l.tenant_id = b.tenant_id "
                  + "JOIN small_composite s ON s.tenant_id = b.tenant_id AND s.code = b.code"

              let tables =
                  runDefault store ("EXPLAIN " + sql)
                  |> TestSupport.Sql.explainRows
                  |> List.choose _.Table

              Expect.equal tables [ "b"; "s"; "l" ] "the smaller composite-index source runs first"

              match runDefault store sql with
              | ResultSet(_, rows) -> Expect.equal rows.Length 100 "join reordering preserves all matches"
              | other -> failtestf "expected composite join rows, got %A" other

          testCase "a qualified base-table range narrows before joining"
          <| fun _ ->
              let mutable calls = 0

              let registry =
                  builtins
                  |> registerScalar "TOUCH" (fun values ->
                      calls <- calls + 1
                      values.Head)

              let store = newStore ()
              runDefault store "CREATE TABLE base_rows (id INT PRIMARY KEY)" |> ignore
              runDefault store "CREATE TABLE singleton (id INT PRIMARY KEY)" |> ignore
              runDefault store ("INSERT INTO base_rows VALUES " + ([ 1..1000 ] |> List.map (sprintf "(%d)") |> String.concat ",")) |> ignore
              runDefault store "INSERT INTO singleton VALUES (1)" |> ignore

              match
                  run
                      store
                      registry
                      "SELECT base_rows.id FROM base_rows JOIN singleton ON singleton.id = singleton.id WHERE base_rows.id >= 995 AND TOUCH(base_rows.id) = base_rows.id ORDER BY base_rows.id"
              with
              | ResultSet(_, rows) -> Expect.equal rows.Length 6 "the range returns the final six rows"
              | other -> failtestf "expected joined rows, got %A" other

              Expect.isLessThan calls 20 "the residual sees the qualified range candidates, not the full base table"

          testCase "INNER JOIN between two different tables, and it drops unmatched rows"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE users (id INT, name VARCHAR(10))" |> ignore
              runDefault store "CREATE TABLE posts (id INT, user_id INT, title VARCHAR(20))" |> ignore
              runDefault store "INSERT INTO users VALUES (1, 'alice'), (2, 'bob')" |> ignore
              // bob (user_id 2) has no post; alice has two.
              runDefault store "INSERT INTO posts VALUES (1, 1, 'first'), (2, 1, 'second')" |> ignore

              match runDefault store "SELECT users.name, posts.title FROM users JOIN posts ON users.id = posts.user_id ORDER BY posts.id" with
              | ResultSet([ "name"; "title" ], rows) ->
                  Expect.equal rows [ [ Some "alice"; Some "first" ]; [ Some "alice"; Some "second" ] ] "only alice's matching posts"
              | other -> failtestf "expected a joined resultset, got %A" other

          testCase "LEFT JOIN keeps an unmatched left row, padding the right side with NULL"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE users (id INT, name VARCHAR(10))" |> ignore
              runDefault store "CREATE TABLE posts (id INT, user_id INT, title VARCHAR(20))" |> ignore
              runDefault store "INSERT INTO users VALUES (1, 'alice'), (2, 'bob')" |> ignore
              runDefault store "INSERT INTO posts VALUES (1, 1, 'first')" |> ignore

              match runDefault store "SELECT users.name, posts.title FROM users LEFT JOIN posts ON users.id = posts.user_id ORDER BY users.id" with
              | ResultSet([ "name"; "title" ], rows) ->
                  Expect.equal rows [ [ Some "alice"; Some "first" ]; [ Some "bob"; None ] ] "bob survives with a NULL title"
              | other -> failtestf "expected a joined resultset, got %A" other

          testCase "integer equality hash join preserves duplicate matches and never matches NULL keys"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE lhs (id INT NULL)" |> ignore
              runDefault store "CREATE TABLE rhs (owner_id INT NULL, label VARCHAR(10))" |> ignore
              runDefault store "INSERT INTO lhs VALUES (1), (NULL), (2)" |> ignore
              runDefault store "INSERT INTO rhs VALUES (1, 'a'), (1, 'b'), (NULL, 'null-key')" |> ignore

              match runDefault store "SELECT lhs.id, rhs.label FROM lhs LEFT JOIN rhs ON lhs.id = rhs.owner_id ORDER BY lhs.id, rhs.label" with
              | ResultSet([ "id"; "label" ], rows) ->
                  Expect.equal
                      rows
                      [ [ None; None ]; [ Some "1"; Some "a" ]; [ Some "1"; Some "b" ]; [ Some "2"; None ] ]
                      "NULL does not equal NULL, duplicate right keys preserve both matches, and unmatched left rows are padded"
              | other -> failtestf "expected a duplicate-preserving left join resultset, got %A" other

          testCase "RIGHT JOIN keeps an unmatched right row, padding the left side with NULL"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE users (id INT, name VARCHAR(10))" |> ignore
              runDefault store "CREATE TABLE posts (id INT, user_id INT, title VARCHAR(20))" |> ignore
              runDefault store "INSERT INTO users VALUES (1, 'alice')" |> ignore
              // post 2's user_id (99) matches no user.
              runDefault store "INSERT INTO posts VALUES (1, 1, 'first'), (2, 99, 'orphan')" |> ignore

              match runDefault store "SELECT users.name, posts.title FROM users RIGHT JOIN posts ON users.id = posts.user_id ORDER BY posts.id" with
              | ResultSet([ "name"; "title" ], rows) ->
                  Expect.equal rows [ [ Some "alice"; Some "first" ]; [ None; Some "orphan" ] ] "the orphaned post survives with a NULL name"
              | other -> failtestf "expected a joined resultset, got %A" other

          testCase "CROSS JOIN with ON or USING restricts rows in views and joined writes"
          <| fun _ ->
              for condition in [ "ON o.id=m.id"; "USING(id)" ] do
                  let store = newStore ()
                  let execute = runDefault store
                  let rows = TestSupport.Sql.rows store
                  let source = $"owners o CROSS JOIN maps m {condition}"
                  for sql in
                      [ "CREATE TABLE owners(id INT PRIMARY KEY)"
                        "INSERT INTO owners VALUES(42),(43),(45),(97),(999)"
                        "CREATE TABLE maps(id INT PRIMARY KEY, ref INT)"
                        "INSERT INTO maps VALUES(42,43),(43,42),(45,45),(97,43),(98,99)"
                        $"CREATE VIEW joined AS SELECT o.id,m.ref FROM {source}" ] do
                      TestSupport.Sql.expectOk (execute sql) sql

                  let pairs = [ [ Some "42"; Some "43" ]; [ Some "43"; Some "42" ]; [ Some "45"; Some "45" ]; [ Some "97"; Some "43" ] ]
                  Expect.equal (rows "SELECT * FROM joined ORDER BY id") pairs condition
                  Expect.equal (rows $"SELECT o.id,m.ref FROM owners o CROSS JOIN (SELECT id,ref FROM maps) m {condition} ORDER BY o.id") pairs condition
                  Expect.equal (execute $"UPDATE {source} SET m.ref=100 WHERE o.id=42") (Affected 1UL) condition
                  Expect.equal (rows "SELECT ref FROM joined WHERE id=42") [ [ Some "100" ] ] condition
                  Expect.equal (execute $"DELETE m FROM {source} WHERE o.id=97") (Affected 1UL) condition
                  Expect.equal (rows "SELECT id FROM maps ORDER BY id") [ [ Some "42" ]; [ Some "43" ]; [ Some "45" ]; [ Some "98" ] ] condition

          testCase "CROSS JOIN produces the full Cartesian product"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE a (x INT)" |> ignore
              runDefault store "CREATE TABLE b (y INT)" |> ignore
              runDefault store "INSERT INTO a VALUES (1), (2)" |> ignore
              runDefault store "INSERT INTO b VALUES (10), (20)" |> ignore

              match runDefault store "SELECT x, y FROM a CROSS JOIN b ORDER BY x, y" with
              | ResultSet([ "x"; "y" ], rows) ->
                  Expect.equal
                      rows
                      [ [ Some "1"; Some "10" ]; [ Some "1"; Some "20" ]; [ Some "2"; Some "10" ]; [ Some "2"; Some "20" ] ]
                      "every combination"
              | other -> failtestf "expected a 2x2 Cartesian product, got %A" other

          testCase "INNER JOIN without a condition produces the full Cartesian product"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE a (x INT)" |> ignore
              runDefault store "CREATE TABLE b (y INT)" |> ignore
              runDefault store "INSERT INTO a VALUES (1), (2)" |> ignore
              runDefault store "INSERT INTO b VALUES (10), (20)" |> ignore

              match runDefault store "SELECT x, y FROM a JOIN b ORDER BY x, y" with
              | ResultSet([ "x"; "y" ], rows) -> Expect.equal rows.Length 4 "every combination"
              | other -> failtestf "expected a 2x2 Cartesian product, got %A" other

          testCase "FROM t1, t2 (comma/implicit join) works the same as an explicit CROSS JOIN"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE a (x INT)" |> ignore
              runDefault store "CREATE TABLE b (y INT)" |> ignore
              runDefault store "INSERT INTO a VALUES (1), (2)" |> ignore
              runDefault store "INSERT INTO b VALUES (10), (20)" |> ignore

              match runDefault store "SELECT x, y FROM a, b ORDER BY x, y" with
              | ResultSet([ "x"; "y" ], rows) ->
                  Expect.equal
                      rows
                      [ [ Some "1"; Some "10" ]; [ Some "1"; Some "20" ]; [ Some "2"; Some "10" ]; [ Some "2"; Some "20" ] ]
                      "every combination, same as CROSS JOIN"
              | other -> failtestf "expected a 2x2 Cartesian product, got %A" other

          testCase "UPDATE t1, t2 SET ... WHERE ... (comma join) updates matched rows"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE t1 (id INT, x INT)" |> ignore
              runDefault store "CREATE TABLE t2 (t1id INT, y INT)" |> ignore
              runDefault store "INSERT INTO t1 VALUES (1, 0)" |> ignore
              runDefault store "INSERT INTO t2 VALUES (1, 5)" |> ignore

              match runDefault store "UPDATE t1, t2 SET t1.x = t2.y WHERE t1.id = t2.t1id" with
              | Affected 1UL -> ()
              | other -> failtestf "expected 1 row affected, got %A" other

              match runDefault store "SELECT x FROM t1" with
              | ResultSet(_, [ [ Some "5" ] ]) -> ()
              | other -> failtestf "expected t1.x set from t2.y, got %A" other

          testCase "DELETE t1 FROM t1, t2 WHERE ... (comma join) deletes matched rows"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE t1 (id INT)" |> ignore
              runDefault store "CREATE TABLE t2 (t1id INT, y INT)" |> ignore
              runDefault store "INSERT INTO t1 VALUES (1), (2)" |> ignore
              runDefault store "INSERT INTO t2 VALUES (1, 7)" |> ignore

              match runDefault store "DELETE t1 FROM t1, t2 WHERE t1.id = t2.t1id AND t2.y > 6" with
              | Affected 1UL -> ()
              | other -> failtestf "expected 1 row deleted, got %A" other

              match runDefault store "SELECT id FROM t1 ORDER BY id" with
              | ResultSet(_, [ [ Some "2" ] ]) -> ()
              | other -> failtestf "expected only id=2 left, got %A" other

          testCase "qualified t.* in a JOIN expands only that table's own columns, not every joined column"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE teams (id INT, name VARCHAR(10))" |> ignore
              runDefault store "CREATE TABLE team_user (id INT, team_id INT, role VARCHAR(10))" |> ignore
              runDefault store "INSERT INTO teams VALUES (1, 'acme')" |> ignore
              // team_user.id (99) differs from teams.id (1), so a
              // qualifier-dropping expansion is visible in the result.
              runDefault store "INSERT INTO team_user VALUES (99, 1, 'admin')" |> ignore

              match
                  runDefault
                      store
                      "SELECT teams.*, team_user.role AS pivot_role FROM teams JOIN team_user ON teams.id = team_user.team_id"
              with
              | ResultSet([ "id"; "name"; "pivot_role" ], [ [ Some "1"; Some "acme"; Some "admin" ] ]) -> ()
              | other -> failtestf "expected teams' own id (1), not team_user's (99), got %A" other

          // Every expectation below was verified against a real MySQL
          // 8.4 with the identical schema/data (torture-style
          // differential probe) — the exact rows, not just shapes.
          testCase "self-join through two aliases pairs rows with a shared key"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE b (id INT, aid INT, tag VARCHAR(10))" |> ignore
              runDefault store "INSERT INTO b VALUES (10, 1, 'x'), (11, 1, 'y'), (12, 2, 'z'), (13, 4, 'w')" |> ignore

              match
                  runDefault store "SELECT x.id, y.id, y.tag FROM b x INNER JOIN b y ON y.aid = x.aid AND y.id <> x.id ORDER BY x.id, y.id"
              with
              | ResultSet(_, rows) ->
                  Expect.equal rows [ [ Some "10"; Some "11"; Some "y" ]; [ Some "11"; Some "10"; Some "x" ] ] "aid=1 pairs, each excluding itself"
              | other -> failtestf "expected the self-join pairs, got %A" other

          testCase "a three-table INNER chain keeps only rows matching through every link"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE a (id INT, name VARCHAR(10))" |> ignore
              runDefault store "CREATE TABLE b (id INT, aid INT, tag VARCHAR(10))" |> ignore
              runDefault store "CREATE TABLE c (id INT, bid INT, note VARCHAR(10))" |> ignore
              runDefault store "INSERT INTO a VALUES (1,'alice'),(2,'bob'),(3,'carol')" |> ignore
              runDefault store "INSERT INTO b VALUES (10,1,'x'),(11,1,'y'),(12,2,'z'),(13,4,'w')" |> ignore
              runDefault store "INSERT INTO c VALUES (100,10,'n1'),(101,12,'n2'),(102,99,'n3')" |> ignore

              match
                  runDefault store "SELECT a.id, b.id, c.id, c.note FROM a INNER JOIN b ON b.aid = a.id INNER JOIN c ON c.bid = b.id ORDER BY a.id, b.id, c.id"
              with
              | ResultSet(_, rows) ->
                  Expect.equal rows [ [ Some "1"; Some "10"; Some "100"; Some "n1" ]; [ Some "2"; Some "12"; Some "101"; Some "n2" ] ] "rows surviving both links"
              | other -> failtestf "expected the chained matches, got %A" other

          testCase "a LEFT chain pads NULLs at whichever link first fails"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE a (id INT)" |> ignore
              runDefault store "CREATE TABLE b (id INT, aid INT)" |> ignore
              runDefault store "CREATE TABLE c (id INT, bid INT)" |> ignore
              runDefault store "INSERT INTO a VALUES (1), (2), (3)" |> ignore
              runDefault store "INSERT INTO b VALUES (10, 1), (11, 1), (12, 2), (13, 4)" |> ignore
              runDefault store "INSERT INTO c VALUES (100, 10), (101, 12), (102, 99)" |> ignore

              match runDefault store "SELECT a.id, b.id, c.id FROM a LEFT JOIN b ON b.aid = a.id LEFT JOIN c ON c.bid = b.id ORDER BY a.id, b.id, c.id" with
              | ResultSet(_, rows) ->
                  Expect.equal
                      rows
                      [ [ Some "1"; Some "10"; Some "100" ]
                        [ Some "1"; Some "11"; None ]
                        [ Some "2"; Some "12"; Some "101" ]
                        [ Some "3"; None; None ] ]
                      "each link pads only the side past its failure point"
              | other -> failtestf "expected the chained LEFT matches, got %A" other

          testCase "WHERE on the joined table filters LEFT JOIN rows exactly like MySQL (matched vs padded)"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE a (id INT)" |> ignore
              runDefault store "CREATE TABLE b (id INT, aid INT, tag VARCHAR(10))" |> ignore
              runDefault store "INSERT INTO a VALUES (1), (2), (3)" |> ignore
              runDefault store "INSERT INTO b VALUES (10, 1, 'x'), (11, 1, 'y'), (12, 2, 'z'), (13, 4, 'w')" |> ignore

              match runDefault store "SELECT a.id, b.id, b.tag FROM a LEFT JOIN b ON b.aid = a.id WHERE b.tag IS NOT NULL ORDER BY a.id, b.id" with
              | ResultSet(_, rows) ->
                  Expect.equal rows [ [ Some "1"; Some "10"; Some "x" ]; [ Some "1"; Some "11"; Some "y" ]; [ Some "2"; Some "12"; Some "z" ] ] "WHERE on the right side drops padded rows"
              | other -> failtestf "expected only matched rows, got %A" other

              match runDefault store "SELECT a.id, b.id, b.tag FROM a LEFT JOIN b ON b.aid = a.id WHERE b.tag IS NULL ORDER BY a.id" with
              | ResultSet(_, rows) -> Expect.equal rows [ [ Some "3"; None; None ] ] "only the unmatched left row survives"
              | other -> failtestf "expected only the padded row, got %A" other

          testCase "aggregates over a LEFT JOIN count/SUM per group, NULLs included"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE a (id INT)" |> ignore
              runDefault store "CREATE TABLE b (id INT, aid INT)" |> ignore
              runDefault store "INSERT INTO a VALUES (1), (2), (3)" |> ignore
              runDefault store "INSERT INTO b VALUES (10, 1), (11, 1), (12, 2), (13, 4)" |> ignore

              match
                  runDefault
                      store
                      "SELECT a.id, COUNT(b.id), COALESCE(SUM(b.id), 0) FROM a LEFT JOIN b ON b.aid = a.id GROUP BY a.id ORDER BY a.id"
              with
              | ResultSet(_, rows) ->
                  Expect.equal rows [ [ Some "1"; Some "2"; Some "21" ]; [ Some "2"; Some "1"; Some "12" ]; [ Some "3"; Some "0"; Some "0" ] ] "per-group counts and sums"
              | other -> failtestf "expected grouped aggregates, got %A" other

          testCase "a multi-key ON keeps equi-key matches and filters by the residual conjunct"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE a (id INT)" |> ignore
              runDefault store "CREATE TABLE b (id INT, aid INT, tag VARCHAR(10))" |> ignore
              runDefault store "INSERT INTO a VALUES (1), (2), (3)" |> ignore
              runDefault store "INSERT INTO b VALUES (10, 1, 'x'), (11, 1, 'y'), (12, 2, 'z'), (13, 4, 'w')" |> ignore

              match runDefault store "SELECT a.id, b.id, b.tag FROM a LEFT JOIN b ON b.aid = a.id AND b.tag = 'x' ORDER BY a.id, b.id" with
              | ResultSet(_, rows) ->
                  Expect.equal rows [ [ Some "1"; Some "10"; Some "x" ]; [ Some "2"; None; None ]; [ Some "3"; None; None ] ] "only the x-tagged b row matches a=1"
              | other -> failtestf "expected the filtered multi-key matches, got %A" other

          testCase "a non-equi ON falls back to nested loop, same matches as MySQL"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE a (id INT)" |> ignore
              runDefault store "CREATE TABLE b (id INT, aid INT)" |> ignore
              runDefault store "INSERT INTO a VALUES (1), (2), (3)" |> ignore
              runDefault store "INSERT INTO b VALUES (10, 1), (11, 1), (12, 2), (13, 4)" |> ignore

              match runDefault store "SELECT a.id, b.id FROM a INNER JOIN b ON a.id < b.aid ORDER BY a.id, b.id" with
              | ResultSet(_, rows) ->
                  Expect.equal
                      rows
                      [ [ Some "1"; Some "12" ]
                        [ Some "1"; Some "13" ]
                        [ Some "2"; Some "13" ]
                        [ Some "3"; Some "13" ] ]
                      "every a.id < b.aid pair"
              | other -> failtestf "expected the range-join pairs, got %A" other

          testCase "an equi-key on a string-cast column still hash-matches (key class coercion)"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE a (id INT, name VARCHAR(10))" |> ignore
              runDefault store "CREATE TABLE b (id INT, aid INT, tag VARCHAR(10))" |> ignore
              runDefault store "INSERT INTO a VALUES (1,'alice'),(2,'bob'),(3,'carol')" |> ignore
              runDefault store "INSERT INTO b VALUES (10,1,'x'),(11,1,'y'),(12,2,'z'),(13,4,'w')" |> ignore

              match runDefault store "SELECT a.id, b.id, b.tag FROM a INNER JOIN b ON b.aid = CAST(a.id AS CHAR) ORDER BY a.id, b.id" with
              | ResultSet(_, rows) ->
                  Expect.equal rows [ [ Some "1"; Some "10"; Some "x" ]; [ Some "1"; Some "11"; Some "y" ]; [ Some "2"; Some "12"; Some "z" ] ] "same matches as the uncast equi-join"
              | other -> failtestf "expected the coerced-key matches, got %A" other

          testCase "chaining RIGHT JOIN then LEFT JOIN pads each outer side independently"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE a (id INT)" |> ignore
              runDefault store "CREATE TABLE b (id INT, aid INT)" |> ignore
              runDefault store "CREATE TABLE c (id INT, bid INT)" |> ignore
              runDefault store "INSERT INTO a VALUES (1), (2), (3)" |> ignore
              runDefault store "INSERT INTO b VALUES (10, 1), (11, 1), (12, 2), (13, 4)" |> ignore
              runDefault store "INSERT INTO c VALUES (100, 10), (101, 12), (102, 99)" |> ignore

              match runDefault store "SELECT a.id, b.id, c.id FROM a RIGHT JOIN b ON b.aid = a.id LEFT JOIN c ON c.bid = b.id ORDER BY b.id, a.id, c.id" with
              | ResultSet(_, rows) ->
                  Expect.equal
                      rows
                      [ [ Some "1"; Some "10"; Some "100" ]
                        [ Some "1"; Some "11"; None ]
                        [ Some "2"; Some "12"; Some "101" ]
                        [ None; Some "13"; None ] ]
                      "b=13 is RIGHT-padded on a, then LEFT-padded on c"
              | other -> failtestf "expected the mixed RIGHT+LEFT chain, got %A" other

          testCase "joining against an aggregate derived table matches MySQL's grouped results"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE a (id INT)" |> ignore
              runDefault store "CREATE TABLE b (id INT, aid INT, tag VARCHAR(10))" |> ignore
              runDefault store "INSERT INTO a VALUES (1), (2), (3)" |> ignore
              runDefault store "INSERT INTO b VALUES (10, 1, 'x'), (11, 1, 'y'), (12, 2, 'z'), (13, 4, 'w')" |> ignore

              match
                  runDefault
                      store
                      "SELECT a.id, q2.tag FROM a INNER JOIN (SELECT aid, MAX(tag) tag FROM b GROUP BY aid) q2 ON q2.aid = a.id ORDER BY a.id"
              with
              | ResultSet(_, rows) -> Expect.equal rows [ [ Some "1"; Some "y" ]; [ Some "2"; Some "z" ] ] "max tag per joined group"
              | other -> failtestf "expected the derived-table join, got %A" other

          testCase "nested CTEs and mixed comments preserve a composed join result"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE customers (id INT PRIMARY KEY, name VARCHAR(10), active INT)" |> ignore
              runDefault store "CREATE TABLE orders (id INT PRIMARY KEY, customer_id INT, amount INT)" |> ignore
              runDefault store "INSERT INTO customers VALUES (1,'alice',1),(2,'bob',1),(3,'carol',0),(4,'dana',1)" |> ignore
              runDefault store "INSERT INTO orders VALUES (1,1,10),(2,1,15),(3,2,7),(4,3,99)" |> ignore

              let baseline =
                  "WITH RECURSIVE limits(n) AS ("
                  + "SELECT 1 UNION ALL SELECT n + 1 FROM limits WHERE n < 4), "
                  + "filtered AS ("
                  + "SELECT o.id, o.customer_id, o.amount FROM orders AS o "
                  + "JOIN limits AS l ON l.n = o.id "
                  + "WHERE EXISTS (SELECT 1 FROM customers AS present WHERE present.id = o.customer_id)), "
                  + "totals AS ("
                  + "SELECT customer_id, SUM(amount) AS total, COUNT(*) AS count FROM filtered GROUP BY customer_id), "
                  + "ranked AS ("
                  + "SELECT customer_id, total, count, "
                  + "ROW_NUMBER() OVER (ORDER BY total DESC, customer_id) AS row_rank FROM totals) "
                  + "SELECT c.id, c.name, COALESCE(r.total, 0), r.row_rank, "
                  + "(SELECT COUNT(*) FROM filtered AS again WHERE again.customer_id = c.id) "
                  + "FROM customers AS c LEFT JOIN ranked AS r ON r.customer_id = c.id "
                  + "LEFT JOIN (SELECT customer_id, MAX(amount) AS biggest FROM filtered GROUP BY customer_id) AS maxima "
                  + "ON maxima.customer_id = c.id "
                  + "WHERE c.active = 1 AND (r.customer_id IS NULL OR maxima.biggest >= 10) ORDER BY c.id"

              let commented =
                  "WITH/* lead */RECURSIVE limits/* name */(n) AS ("
                  + "SELECT /*!80400 SQL_NO_CACHE */ 1 UNION/* branch */ALL SELECT n/* lhs */+/* rhs */1 "
                  + "FROM limits WHERE n < 4),# next cte\n"
                  + "filtered AS (SELECT o/* qualifier */.id, o.customer_id, o.amount FROM orders AS o "
                  + "JOIN/* source */limits AS l ON l.n = o.id -- correlated filter\n"
                  + "WHERE EXISTS/* call */(SELECT 1 FROM customers AS present WHERE present.id = o.customer_id)), "
                  + "totals AS (SELECT customer_id, SUM(/* argument */amount) AS total, COUNT(/* star */*) AS count "
                  + "FROM filtered GROUP BY customer_id),/* ranked rows */"
                  + "ranked AS (SELECT customer_id, total, count, ROW_NUMBER(/* empty */) OVER ("
                  + "ORDER BY total DESC, customer_id) AS row_rank FROM totals) "
                  + "SELECT c.id, c.name, COALESCE(/* argument */r.total, 0), r.row_rank, "
                  + "(SELECT COUNT(*) FROM filtered AS again WHERE again.customer_id = c.id) "
                  + "FROM customers AS c LEFT/* outer */JOIN ranked AS r ON r.customer_id = c.id "
                  + "LEFT JOIN (SELECT customer_id, MAX(amount) AS biggest FROM filtered GROUP BY customer_id) AS maxima "
                  + "ON maxima.customer_id = c.id WHERE c.active = 1 "
                  + "AND (r.customer_id IS NULL OR maxima.biggest >= 10) ORDER/* final */BY c.id"

              let expected =
                  [ [ Some "1"; Some "alice"; Some "25"; Some "2"; Some "2" ]
                    [ Some "4"; Some "dana"; Some "0"; None; Some "0" ] ]

              for sql in [ baseline; commented ] do
                  match runDefault store sql with
                  | ResultSet(_, rows) -> Expect.equal rows expected sql
                  | other -> failtestf "expected the composed resultset, got %A from %s" other sql

          testCase "a branching CTE graph preserves every path through dense comments"
          <| fun _ ->
              let definitions =
                  "c0 AS (SELECT 1 AS n)"
                  :: [ for level in 1..12 ->
                           sprintf
                               "c%d/* name */AS (SELECT n/* left */+/* one */1 AS n FROM c%d UNION/* branch */ALL SELECT n + 2 FROM c%d)"
                               level
                               (level - 1)
                               (level - 1) ]

              let sql =
                  "WITH/* graph */"
                  + String.concat ",# next level\n" definitions
                  + " SELECT COUNT(/* paths */*), MIN(n), MAX(n), SUM(n) FROM c12"

              match runDefault (newStore ()) sql with
              | ResultSet(_, [ [ Some "4096"; Some "13"; Some "25"; Some "77824" ] ]) -> ()
              | other -> failtestf "expected all branching CTE paths, got %A" other

          testCase "a long commented join chain preserves dependency order and outer padding"
          <| fun _ ->
              let joins =
                  [ 1..23 ]
                  |> List.map (fun level ->
                      sprintf
                          "JOIN/* edge %d */tagged AS t%d ON t%d.n = t%d.n + 1"
                          level
                          level
                          level
                          (level - 1))
                  |> String.concat " "

              let sql =
                  "WITH/* seed */RECURSIVE nums(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM nums WHERE n < 32), "
                  + "tagged AS (SELECT n, n MOD 3 AS bucket FROM nums) "
                  + "SELECT COUNT(*), SUM(t0/* qualifier */.n), COUNT(t23.n), COUNT(missing.n) "
                  + "FROM tagged AS t0 "
                  + joins
                  + " LEFT/* padded */JOIN tagged AS missing ON missing.n = t0.n + 100"

              match runDefault (newStore ()) sql with
              | ResultSet(_, [ [ Some "9"; Some "45"; Some "9"; Some "0" ] ]) -> ()
              | other -> failtestf "expected the long join chain aggregate, got %A" other

          testCase "deep correlated and derived subqueries retain every enclosing scope"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE numbers (n INT PRIMARY KEY)" |> ignore
              runDefault store "INSERT INTO numbers VALUES (1),(2),(3),(4)" |> ignore

              let correlated =
                  [ 12 .. -1 .. 1 ]
                  |> List.fold
                      (fun inner level ->
                          sprintf
                              "EXISTS/* level %d */(SELECT 1 FROM numbers AS e%d WHERE e%d/* qualifier */.n = root.n AND %s)"
                              level
                              level
                              level
                              inner)
                      "TRUE"

              let correlatedSql = sprintf "SELECT root.n FROM numbers AS root WHERE %s ORDER BY root.n" correlated

              match runDefault store correlatedSql with
              | ResultSet(_, rows) ->
                  Expect.equal rows [ [ Some "1" ]; [ Some "2" ]; [ Some "3" ]; [ Some "4" ] ] correlatedSql
              | other -> failtestf "expected deeply correlated rows, got %A" other

              let derived =
                  [ 1..28 ]
                  |> List.fold
                      (fun inner level ->
                          sprintf
                              "SELECT d%d.n/* arithmetic */+1 AS n FROM (/* layer %d */%s) AS d%d"
                              (level - 1)
                              level
                              inner
                              (level - 1))
                      "SELECT 1 AS n"

              let derivedSql = sprintf "WITH seed AS (SELECT 1) SELECT final.n FROM (/* outer */%s) AS final" derived

              match runDefault store derivedSql with
              | ResultSet(_, [ [ Some "29" ] ]) -> ()
              | other -> failtestf "expected the deeply derived value, got %A" other

          testCase "recursive, lateral, JSON, values, window, and quantified sources compose"
          <| fun _ ->
              let sql =
                  "WITH RECURSIVE nums(n) AS ("
                  + "SELECT 1 UNION ALL SELECT n + 1 FROM nums WHERE n < 4), "
                  + "windowed AS (SELECT n, SUM(n) OVER (ORDER BY n) AS running FROM nums) "
                  + "SELECT labels.label, source.n, doubled.twice, jt.v, windowed.running, "
                  + "(SELECT COUNT(*) FROM nums AS probe WHERE probe.n <= source.n) "
                  + "FROM nums AS source "
                  + "JOIN (VALUES ROW(1,'one'),ROW(2,'two'),ROW(3,'three'),ROW(4,'four')) AS labels(id,label) "
                  + "ON labels.id = source.n "
                  + "JOIN LATERAL (SELECT source.n * 2 AS twice WHERE source.n MOD 2 = 0) AS doubled ON TRUE "
                  + "JOIN JSON_TABLE('[4,8]', '$[*]' COLUMNS(v INT PATH '$')) AS jt ON jt.v = doubled.twice "
                  + "LEFT JOIN windowed ON windowed.n = source.n "
                  + "WHERE source.n = ANY (SELECT n FROM nums WHERE n >= 2) ORDER BY source.n"

              let expected =
                  [ [ Some "two"; Some "2"; Some "4"; Some "4"; Some "3"; Some "2" ]
                    [ Some "four"; Some "4"; Some "8"; Some "8"; Some "10"; Some "4" ] ]

              let mutations =
                  whitespaceRuns sql
                  |> Array.indexed
                  |> Array.collect (fun (index, run) ->
                      let block = injectAt sql run "/* execution boundary */"

                      if index % 4 = 0 then
                          [| block
                             injectAt sql run "# execution boundary\n"
                             injectAt sql run "-- execution boundary\n"
                             injectAt sql run " /*!99999 ignored_tokens */ " |]
                      else
                          [| block |])
                  |> Array.toList

              Expect.isGreaterThan mutations.Length 100 "many independent comment placements execute"

              let store = newStore ()

              for candidate in sql :: mutations do
                  match runDefault store candidate with
                  | ResultSet(_, rows) -> Expect.equal rows expected candidate
                  | other -> failtestf "expected every composed source to agree, got %A from %s" other candidate

          // NATURAL/USING expectations below were verified against a
          // real MySQL 8.4 (same schema/data, differential probe) —
          // column order, coalesced values, and padding all match.
          testCase "NATURAL JOIN matches on every common column and coalesces SELECT *"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE t1 (i INT, j INT, m INT)" |> ignore
              runDefault store "CREATE TABLE t2 (k INT, j INT, m INT)" |> ignore
              runDefault store "INSERT INTO t1 VALUES (1,10,100),(2,20,200),(3,30,300)" |> ignore
              runDefault store "INSERT INTO t2 VALUES (11,10,100),(22,20,999),(33,99,333)" |> ignore

              // only the row where BOTH j and m match survives; SELECT
              // * order is the coalesced commons, then left-rest, then
              // right-rest.
              match runDefault store "SELECT * FROM t1 NATURAL JOIN t2" with
              | ResultSet([ "j"; "m"; "i"; "k" ], [ [ Some "10"; Some "100"; Some "1"; Some "11" ] ]) -> ()
              | other -> failtestf "expected the coalesced commons-first row, got %A" other

          testCase "NATURAL LEFT/RIGHT JOIN pad with the preserved side's coalesced values"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE t1 (i INT, j INT, m INT)" |> ignore
              runDefault store "CREATE TABLE t2 (k INT, j INT, m INT)" |> ignore
              runDefault store "INSERT INTO t1 VALUES (1,10,100),(2,20,200),(3,30,300)" |> ignore
              runDefault store "INSERT INTO t2 VALUES (11,10,100),(22,20,999),(33,99,333)" |> ignore

              match runDefault store "SELECT j, m, i, k FROM t1 NATURAL LEFT JOIN t2 ORDER BY i" with
              | ResultSet(_, rows) ->
                  Expect.equal
                      rows
                      [ [ Some "10"; Some "100"; Some "1"; Some "11" ]
                        [ Some "20"; Some "200"; Some "2"; None ]
                        [ Some "30"; Some "300"; Some "3"; None ] ]
                      "left rows keep their own j/m when unmatched"
              | other -> failtestf "expected LEFT-padded coalesced rows, got %A" other

              // RIGHT puts the right table's remaining columns before
              // the left's, and unmatched right rows keep their values.
              match runDefault store "SELECT j, m, k, i FROM t1 NATURAL RIGHT JOIN t2 ORDER BY k" with
              | ResultSet(_, rows) ->
                  Expect.equal
                      rows
                      [ [ Some "10"; Some "100"; Some "11"; Some "1" ]
                        [ Some "20"; Some "999"; Some "22"; None ]
                        [ Some "99"; Some "333"; Some "33"; None ] ]
                      "right rows keep their own j/m when unmatched"
              | other -> failtestf "expected RIGHT-padded coalesced rows, got %A" other

          testCase "JOIN ... USING coalesces the listed column and keeps both sides' other columns"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE t1 (i INT, j INT, m INT)" |> ignore
              runDefault store "CREATE TABLE t2 (k INT, j INT, m INT)" |> ignore
              runDefault store "INSERT INTO t1 VALUES (1,10,100),(2,20,200),(3,30,300)" |> ignore
              runDefault store "INSERT INTO t2 VALUES (11,10,100),(22,20,999),(33,99,333)" |> ignore

              // j coalesced once, both m's survive (t1.m then t2.m).
              match runDefault store "SELECT j, i, t1.m, k, t2.m FROM t1 JOIN t2 USING (j) ORDER BY j" with
              | ResultSet(_, rows) ->
                  Expect.equal
                      rows
                      [ [ Some "10"; Some "1"; Some "100"; Some "11"; Some "100" ]
                        [ Some "20"; Some "2"; Some "200"; Some "22"; Some "999" ] ]
                      "coalesced j, both m's in place"
              | other -> failtestf "expected the USING-joined rows, got %A" other

          testCase "a USING column missing from either side is MySQL's 1054 from-clause error"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE t1 (i INT)" |> ignore
              runDefault store "CREATE TABLE t2 (k INT)" |> ignore

              match runDefault store "SELECT * FROM t1 JOIN t2 USING (nope)" with
              | Err(1054, msg) -> Expect.stringContains msg "from clause" "message names the from clause"
              | other -> failtestf "expected 1054 for a missing USING column, got %A" other

          testCase "NATURAL JOIN with no common columns is the Cartesian product"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE n1 (a INT, b INT)" |> ignore
              runDefault store "CREATE TABLE n2 (c INT, d INT)" |> ignore
              runDefault store "INSERT INTO n1 VALUES (1,2)" |> ignore
              runDefault store "INSERT INTO n2 VALUES (3,4)" |> ignore

              match runDefault store "SELECT a, b, c, d FROM n1 NATURAL JOIN n2" with
              | ResultSet(_, rows) -> Expect.equal rows [ [ Some "1"; Some "2"; Some "3"; Some "4" ] ] "every pair, no coalescing"
              | other -> failtestf "expected the Cartesian product, got %A" other

          testCase "chained NATURAL/USING joins fold left to right, commons first each step"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE t1 (i INT, j INT, m INT)" |> ignore
              runDefault store "CREATE TABLE t2 (k INT, j INT, m INT)" |> ignore
              runDefault store "CREATE TABLE t3 (j INT, n INT)" |> ignore
              runDefault store "INSERT INTO t1 VALUES (1,10,100),(2,20,200),(3,30,300)" |> ignore
              runDefault store "INSERT INTO t2 VALUES (11,10,100),(22,20,999),(33,99,333)" |> ignore
              runDefault store "INSERT INTO t3 VALUES (10, 7), (20, 8)" |> ignore

              // t1 NATURAL t2 coalesces (j, m); then NATURAL t3 moves
              // j to the front again: j, m, i, k, n.
              match runDefault store "SELECT j, m, i, k, n FROM t1 NATURAL JOIN t2 NATURAL JOIN t3 ORDER BY j" with
              | ResultSet(_, rows) ->
                  Expect.equal rows [ [ Some "10"; Some "100"; Some "1"; Some "11"; Some "7" ] ] "second join's common j first, rest preserved"
              | other -> failtestf "expected the chained natural join, got %A" other

              // t1 JOIN t2 USING (j) coalesces j; NATURAL t3 finds only
              // j again: j, i, t1.m, k, t2.m, n.
              match runDefault store "SELECT j, i, t1.m, k, t2.m, n FROM t1 JOIN t2 USING (j) NATURAL JOIN t3 ORDER BY j" with
              | ResultSet(_, rows) ->
                  Expect.equal
                      rows
                      [ [ Some "10"; Some "1"; Some "100"; Some "11"; Some "100"; Some "7" ]
                        [ Some "20"; Some "2"; Some "200"; Some "22"; Some "999"; Some "8" ] ]
                      "mixed USING-then-NATURAL chain"
              | other -> failtestf "expected the mixed chain, got %A" other

          testCase "unqualified references to a coalesced column see the COALESCE, and qualified stars stay untouched"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE t1 (i INT, j INT, m INT)" |> ignore
              runDefault store "CREATE TABLE t2 (k INT, j INT, m INT)" |> ignore
              runDefault store "INSERT INTO t1 VALUES (1,10,100),(2,20,200),(3,30,300)" |> ignore
              runDefault store "INSERT INTO t2 VALUES (11,10,100),(22,20,999),(33,99,333)" |> ignore

              // unqualified j in WHERE resolves to the coalesced column
              match runDefault store "SELECT i FROM t1 NATURAL LEFT JOIN t2 WHERE j IS NOT NULL ORDER BY i" with
              | ResultSet(_, rows) -> Expect.equal rows [ [ Some "1" ]; [ Some "2" ]; [ Some "3" ] ] "every left row has a coalesced j"
              | other -> failtestf "expected unqualified j to resolve, got %A" other

              // t1.* keeps t1's own columns, common ones included
              match runDefault store "SELECT t1.* FROM t1 NATURAL JOIN t2" with
              | ResultSet([ "i"; "j"; "m" ], [ [ Some "1"; Some "10"; Some "100" ] ]) -> ()
              | other -> failtestf "expected t1's own full column list, got %A" other

          testCase "an unqualified column present in two joined tables is error 1052, not a silent pick"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE u (id INT, name VARCHAR(10))" |> ignore
              runDefault store "CREATE TABLE p (id INT, uid INT, title VARCHAR(10))" |> ignore
              runDefault store "INSERT INTO u VALUES (1, 'alice')" |> ignore
              runDefault store "INSERT INTO p VALUES (10, 1, 'first')" |> ignore

              match runDefault store "SELECT id FROM u JOIN p ON p.uid = u.id" with
              | Err(1052, _) -> ()
              | other -> failtestf "expected error 1052 (ambiguous column), got %A" other

          testCase "ORDER BY resolves a bare name against SELECT's output columns before FROM-tables (Laravel's belongsToMany-through shape)"
          <| fun _ ->
              // Both `chat_sessions` and `chatbots` have `created_at`,
              // but the projection only outputs one of them (via
              // `chat_sessions.*`) — real MySQL resolves the bare
              // `ORDER BY created_at` against that single output
              // column, not against the two ambiguous FROM-table ones
              // (verified against a live MySQL 8 instance).
              let store = newStore ()
              runDefault store "CREATE TABLE chat_sessions (id INT, chatbot_id INT, created_at VARCHAR(20))" |> ignore
              runDefault store "CREATE TABLE chatbots (id INT, team_id INT, created_at VARCHAR(20))" |> ignore
              runDefault store "INSERT INTO chatbots VALUES (1, 1, '2020-01-01')" |> ignore
              runDefault store "INSERT INTO chat_sessions VALUES (1, 1, '2021-01-01')" |> ignore
              runDefault store "INSERT INTO chat_sessions VALUES (2, 1, '2019-01-01')" |> ignore

              match
                  runDefault
                      store
                      "select chat_sessions.*, chatbots.team_id as laravel_through_key from chat_sessions inner join chatbots on chatbots.id = chat_sessions.chatbot_id where chatbots.team_id = 1 order by created_at desc limit 5"
              with
              | ResultSet([ "id"; "chatbot_id"; "created_at"; "laravel_through_key" ], rows) ->
                  Expect.equal
                      (rows |> List.map (fun r -> r.[0]))
                      [ Some "1"; Some "2" ]
                      "expected chat_sessions sorted by its own created_at, descending"
              | other -> failtestf "expected a resultset, got %A" other

          testCase "SELECT * FROM two joined tables, ORDER BY a column both have, is error 1052 in the order clause"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE chat_sessions (id INT, chatbot_id INT, created_at VARCHAR(20))" |> ignore
              runDefault store "CREATE TABLE chatbots (id INT, team_id INT, created_at VARCHAR(20))" |> ignore
              runDefault store "INSERT INTO chatbots VALUES (1, 1, '2020-01-01')" |> ignore
              runDefault store "INSERT INTO chat_sessions VALUES (1, 1, '2021-01-01')" |> ignore

              match
                  runDefault
                      store
                      "SELECT * FROM chat_sessions INNER JOIN chatbots ON chatbots.id = chat_sessions.chatbot_id ORDER BY created_at"
              with
              | Err(1052, msg) -> Expect.stringContains msg "order clause" "expected the order-clause wording"
              | other -> failtestf "expected error 1052 (ambiguous ORDER BY), got %A" other

          testCase "ORDER BY a name that's a duplicate SELECT alias is error 1052 in the order clause"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE chat_sessions (id INT, chatbot_id INT, created_at VARCHAR(20))" |> ignore
              runDefault store "CREATE TABLE chatbots (id INT, team_id INT, created_at VARCHAR(20))" |> ignore
              runDefault store "INSERT INTO chatbots VALUES (1, 1, '2020-01-01')" |> ignore
              runDefault store "INSERT INTO chat_sessions VALUES (1, 1, '2021-01-01')" |> ignore

              match
                  runDefault
                      store
                      "SELECT chat_sessions.created_at AS x, chatbots.created_at AS x FROM chat_sessions JOIN chatbots ON chatbots.id = chat_sessions.chatbot_id ORDER BY x"
              with
              | Err(1052, msg) -> Expect.stringContains msg "order clause" "expected the order-clause wording"
              | other -> failtestf "expected error 1052 (ambiguous duplicate alias), got %A" other

          testCase "joined queries bind projections and WHERE before ON in direct and prepared statements"
          <| fun _ ->
              let connection = Fsdb.Db.create () |> Fsdb.Db.connect
              let execute sql = connection.Query sql
              for sql in
                  [ "CREATE TABLE owners(id INT PRIMARY KEY)"
                    "CREATE TABLE maps(id INT PRIMARY KEY,ref INT)"
                    "CREATE TABLE cjk_docs(id INT PRIMARY KEY,owner_id INT,body TEXT,title TEXT,FULLTEXT(body,title) WITH PARSER ngram)"
                    "CREATE TABLE probes(pos INT PRIMARY KEY,id INT)"
                    "INSERT INTO probes VALUES(1,42)" ] do
                  TestSupport.Sql.expectOk (execute sql) sql

              let invalid = "owners o JOIN cjk_docs d ON d.owner_id=o.bad"
              let nested = "owners o LEFT JOIN (maps m JOIN cjk_docs d ON d.owner_id=m.id AND o.id=m.ref) ON m.id=o.id"
              let score = "MATCH(d.body,d.title) AGAINST('生日' IN BOOLEAN MODE)"
              let ambiguous clause = Err(1052, $"Column 'id' in {clause} is ambiguous")
              let unknown name clause = Err(1054, $"Unknown column '{name}' in '{clause}'")
              for sql, expected in
                  [ $"SELECT id FROM {invalid} WHERE d.missing=1", ambiguous "field list"
                    $"SELECT o.not_here FROM {invalid} WHERE id=4", unknown "o.not_here" "field list"
                    $"SELECT MATCH(d.invalid) AGAINST('生日') FROM {invalid} WHERE id=42", unknown "d.invalid" "field list"
                    $"SELECT 1 FROM {invalid} WHERE id=42 LIMIT 0", ambiguous "where clause"
                    $"SELECT COUNT(*) FROM {invalid} GROUP BY o.miss", unknown "o.bad" "on clause"
                    $"SELECT COUNT(*) FROM {nested} WHERE d.id=42", unknown "o.id" "on clause"
                    $"SELECT (SELECT COUNT(*) FROM {nested} WHERE id=r.id AND {score}) FROM probes r", ambiguous "where clause"
                    $"SELECT (SELECT COUNT(*) FROM {nested} WHERE d.owner_id=r.missing AND {score}) FROM probes r", unknown "r.missing" "where clause"
                    "SELECT 1 FROM owners o JOIN maps m ON m.id=o.first_bad JOIN cjk_docs d ON d.id=o.last_bad", unknown "o.last_bad" "on clause"
                    "SELECT 1 FROM owners a JOIN owners b ON a.p=b.id RIGHT JOIN owners c ON b.q=c.id", unknown "a.p" "on clause"
                    "SELECT 1 FROM owners o LEFT JOIN (maps m JOIN cjk_docs d ON d.owner_id=m.first_bad) ON m.id=o.last_bad", unknown "m.first_bad" "on clause"
                    "SELECT id FROM owners o LEFT JOIN cjk_docs d USING(no_col) WHERE id=42", unknown "no_col" "from clause" ] do
                  Expect.equal (execute sql) expected sql
                  let prepared = "PREPARE binding_order FROM '" + sql.Replace("'", "''") + "'"
                  Expect.equal (execute prepared) expected prepared

          testCase "WHERE a bare ambiguous column is error 1052 in the where clause"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE chat_sessions (id INT, chatbot_id INT, created_at VARCHAR(20))" |> ignore
              runDefault store "CREATE TABLE chatbots (id INT, team_id INT, created_at VARCHAR(20))" |> ignore
              runDefault store "INSERT INTO chatbots VALUES (1, 1, '2020-01-01')" |> ignore
              runDefault store "INSERT INTO chat_sessions VALUES (1, 1, '2021-01-01')" |> ignore

              match
                  runDefault
                      store
                      "SELECT chat_sessions.* FROM chat_sessions INNER JOIN chatbots ON chatbots.id = chat_sessions.chatbot_id WHERE created_at > '2020-01-01'"
              with
              | Err(1052, msg) -> Expect.stringContains msg "where clause" "expected the where-clause wording"
              | other -> failtestf "expected error 1052 (ambiguous WHERE), got %A" other

          testCase "ORDER BY a name absent from the output but unique across FROM-tables still resolves"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE chat_sessions (id INT, chatbot_id INT, created_at VARCHAR(20))" |> ignore
              runDefault store "CREATE TABLE chatbots (id INT, team_id INT)" |> ignore
              runDefault store "INSERT INTO chatbots VALUES (1, 1)" |> ignore
              runDefault store "INSERT INTO chat_sessions VALUES (2, 1, 'b')" |> ignore
              runDefault store "INSERT INTO chat_sessions VALUES (1, 1, 'a')" |> ignore

              match
                  runDefault
                      store
                      "SELECT chat_sessions.id FROM chat_sessions JOIN chatbots ON chatbots.id = chat_sessions.chatbot_id ORDER BY chatbot_id"
              with
              | ResultSet([ "id" ], rows) -> Expect.equal rows [ [ Some "2" ]; [ Some "1" ] ] "expected both rows, chatbot_id ties broken by (stable) scan/insertion order"
              | other -> failtestf "expected a resultset, got %A" other

          testCase "ORDER BY a name absent from the output and ambiguous across FROM-tables is error 1052"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE chat_sessions (id INT, chatbot_id INT, created_at VARCHAR(20))" |> ignore
              runDefault store "CREATE TABLE chatbots (id INT, team_id INT, created_at VARCHAR(20))" |> ignore
              runDefault store "INSERT INTO chatbots VALUES (1, 1, '2020-01-01')" |> ignore
              runDefault store "INSERT INTO chat_sessions VALUES (1, 1, '2021-01-01')" |> ignore

              match
                  runDefault
                      store
                      "SELECT chat_sessions.id FROM chat_sessions JOIN chatbots ON chatbots.id = chat_sessions.chatbot_id ORDER BY created_at"
              with
              | Err(1052, msg) -> Expect.stringContains msg "order clause" "expected the order-clause wording"
              | other -> failtestf "expected error 1052 (ambiguous ORDER BY fallback), got %A" other

          testCase "hash join set-equals a reference nested-loop join, over randomized tables (pure equi, equi+residual, and a non-extractable arithmetic ON that must fall back)"
          <| fun _ ->
              let rnd = System.Random(20260817)

              let readRows (store: Store) (sql: string) : (int64 * int64 * int64 * int64) list =
                  match runDefault store sql with
                  | ResultSet(_, rows) ->
                      rows
                      |> List.map (function
                          | [ Some a; Some b; Some c; Some d ] -> int64 a, int64 b, int64 c, int64 d
                          | other -> failtestf "expected 4 non-null columns, got %A" other)
                  | other -> failtestf "expected a resultset for %s, got %A" sql other

              for _ in 1 .. 30 do
                  let store = newStore ()
                  runDefault store "CREATE TABLE l (k INT, x INT)" |> ignore
                  runDefault store "CREATE TABLE r (k INT, y INT)" |> ignore

                  // Small key range (0..3) on purpose, so most runs
                  // produce duplicate keys on both sides — exercising
                  // the hash join's one-key-to-many-rows bucket, not
                  // just a 1:1 lookup.
                  let leftRows = [ for _ in 1 .. rnd.Next(1, 8) -> int64 (rnd.Next(0, 4)), int64 (rnd.Next(0, 10)) ]
                  let rightRows = [ for _ in 1 .. rnd.Next(1, 8) -> int64 (rnd.Next(0, 4)), int64 (rnd.Next(0, 10)) ]
                  let valuesOf (rows: (int64 * int64) list) = rows |> List.map (fun (a, b) -> sprintf "(%d, %d)" a b) |> String.concat ", "

                  runDefault store (sprintf "INSERT INTO l VALUES %s" (valuesOf leftRows)) |> ignore
                  runDefault store (sprintf "INSERT INTO r VALUES %s" (valuesOf rightRows)) |> ignore

                  // Pure equi ON — extractEquiKeys finds one key pair
                  // and no residual, so this is the hash path end to
                  // end.
                  let referenceEqui = [ for lk, lx in leftRows do for rk, ry in rightRows do if lk = rk then yield lk, lx, rk, ry ]

                  Expect.equal
                      (readRows store "SELECT l.k, l.x, r.k, r.y FROM l JOIN r ON l.k = r.k" |> List.sort)
                      (referenceEqui |> List.sort)
                      "pure equi-join hash path"

                  // Equi + residual ON — the equi key still drives the
                  // hash probe; `l.x > 1` is the leftover conjunct
                  // applied per matched candidate.
                  let referenceResidual = referenceEqui |> List.filter (fun (_, lx, _, _) -> lx > 1L)

                  Expect.equal
                      (readRows store "SELECT l.k, l.x, r.k, r.y FROM l JOIN r ON l.k = r.k AND l.x > 1" |> List.sort)
                      (referenceResidual |> List.sort)
                      "equi-plus-residual ON"

                  // `l.k + 1 = r.k` has no `QualifiedCol = QualifiedCol`
                  // conjunct at all, so `extractEquiKeys` reports no
                  // keys and this falls back to the lazy nested loop
                  // entirely — still has to come out correct.
                  let referenceArithmetic = [ for lk, lx in leftRows do for rk, ry in rightRows do if lk + 1L = rk then yield lk, lx, rk, ry ]

                  Expect.equal
                      (readRows store "SELECT l.k, l.x, r.k, r.y FROM l JOIN r ON l.k + 1 = r.k" |> List.sort)
                      (referenceArithmetic |> List.sort)
                      "non-extractable arithmetic ON falls back to the nested loop and stays correct"

          testCase "a low-selectivity non-equi JOIN returns only matched rows"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE l (n INT)" |> ignore
              runDefault store "CREATE TABLE r (n INT)" |> ignore

              let n = 800
              let values = [ for i in 1 .. n -> sprintf "(%d)" i ] |> String.concat ", "
              runDefault store (sprintf "INSERT INTO l VALUES %s" values) |> ignore
              runDefault store (sprintf "INSERT INTO r VALUES %s" values) |> ignore

              let sql = "SELECT l.n, r.n FROM l JOIN r ON l.n + 1 = r.n"
              let result = runDefault store sql

              match result with
              | ResultSet(_, rows) -> Expect.equal (List.length rows) (n - 1) "one match per row except the last"
              | other -> failtestf "expected a resultset, got %A" other

          testCase "a non-equi JOIN beyond one million candidate pairs obeys LIMIT"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE numbers (n INT)" |> ignore
              let values = [ 1..1_001 ] |> List.map (sprintf "(%d)") |> String.concat ","
              runDefault store ("INSERT INTO numbers VALUES " + values) |> ignore

              match runDefault store "SELECT 1 AS n FROM numbers a JOIN numbers b ON a.n + b.n > 0 LIMIT 1" with
              | ResultSet([ "n" ], [ [ Some "1" ] ]) -> ()
              | other -> failtestf "expected one limited result, got %A" other

          testCase "a chain of Cartesian joins streams into LIMIT"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE numbers (n INT)" |> ignore
              let values = [ 1..100 ] |> List.map (sprintf "(%d)") |> String.concat ","
              runDefault store ("INSERT INTO numbers VALUES " + values) |> ignore

              match runDefault store "SELECT a.n FROM numbers a JOIN numbers b ON 1=1 JOIN numbers c ON 1=1 JOIN numbers d ON 1=1 LIMIT 1" with
              | ResultSet(_, [ [ Some "1" ] ]) -> ()
              | other -> failtestf "expected LIMIT to consume one Cartesian row, got %A" other

          testCase "hash join on string keys matches case-insensitively, and trailing spaces stay distinct (NO PAD)"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE l (name VARCHAR(20))" |> ignore
              runDefault store "CREATE TABLE r (name VARCHAR(20), tag VARCHAR(20))" |> ignore
              runDefault store "INSERT INTO l VALUES ('Alice'), ('bob  '), ('Carol')" |> ignore
              runDefault store "INSERT INTO r VALUES ('alice', 'x'), ('BOB', 'y'), ('dave', 'z')" |> ignore

              match runDefault store "SELECT l.name, r.tag FROM l JOIN r ON l.name = r.name ORDER BY l.name" with
              | ResultSet(_, rows) ->
                  Expect.equal
                      rows
                      [ [ Some "Alice"; Some "x" ] ]
                      "utf8mb4_0900_ai_ci folds case but not trailing spaces: 'Alice'/'alice' join, 'bob  '/'BOB' don't"
              | other -> failtestf "expected case-insensitive-only matches, got %A" other

          testCase "UPDATE ... JOIN hash-matches string keys case-insensitively, trailing spaces distinct"
          <| fun _ ->
              let store = newStore ()
              runDefault store "CREATE TABLE accounts2 (name VARCHAR(20), balance INT)" |> ignore
              runDefault store "CREATE TABLE rates (name VARCHAR(20), bonus INT)" |> ignore
              runDefault store "INSERT INTO accounts2 VALUES ('Alice', 0), ('bob  ', 0)" |> ignore
              runDefault store "INSERT INTO rates VALUES ('alice', 10), ('BOB', 20)" |> ignore

              match runDefault store "UPDATE accounts2 a JOIN rates r ON a.name = r.name SET a.balance = r.bonus" with
              | Affected 1UL -> ()
              | other -> failtestf "expected only 'Alice'/'alice' to match, got %A" other

              match runDefault store "SELECT name, balance FROM accounts2 ORDER BY name" with
              | ResultSet(_, rows) ->
                  Expect.equal rows [ [ Some "Alice"; Some "10" ]; [ Some "bob  "; Some "0" ] ] "'bob  ' vs 'BOB' doesn't match under NO PAD"
              | other -> failtestf "expected a resultset, got %A" other ]
