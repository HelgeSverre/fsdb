module Fsdb.Tests.FullTextExecutorTests

open Expecto
open Fsdb.Value
open Fsdb.Storage
open Fsdb.Functions
open Fsdb.Executor
open Fsdb.FullText

let private run = TestSupport.Sql.executeDefault

/// The manual's `articles` corpus behind a `(title, body)` FULLTEXT index —
/// expected row sets and orderings all read off a live MySQL 8.4.11.
let private setup () : Store =
    let store = create ()

    run
        store
        "CREATE TABLE articles (id INT UNSIGNED AUTO_INCREMENT NOT NULL PRIMARY KEY, title VARCHAR(200), body TEXT, FULLTEXT (title,body))"
    |> ignore

    run
        store
        "INSERT INTO articles (title,body) VALUES
         ('MySQL Tutorial','DBMS stands for DataBase Management System ...'),
         ('How To Use MySQL Well','After you went through a ...'),
         ('Optimizing MySQL','In this tutorial, we show ...'),
         ('1001 MySQL Tricks','1. Never run mysqld as root. 2. ...'),
         ('MySQL vs. YourSQL','In the following database comparison ...'),
         ('MySQL Security','When configured properly, MySQL ...')"
    |> ignore

    store

let private ids (result: QueryResult) : string list =
    match result with
    | ResultSet(_, rows) -> rows |> List.map (fun r -> r.[0] |> Option.defaultValue "NULL")
    | other -> failtestf "expected a resultset, got %A" other

let private outerScoreTests =
    let fixture () =
        let store = create ()
        for sql in
            [ "CREATE TABLE teams(id INT PRIMARY KEY, flag INT)"
              "CREATE TABLE people(id INT PRIMARY KEY)"
              "CREATE TABLE stories(id INT PRIMARY KEY, pid INT, body TEXT, title TEXT, KEY(pid), FULLTEXT KEY ft(body,title) WITH PARSER ngram)"
              "INSERT INTO teams VALUES(1,NULL),(2,NULL),(3,NULL),(4,NULL)"
              "INSERT INTO people VALUES(1),(2),(3)"
              "INSERT INTO stories VALUES(11,1,'生日快乐','祝福'),(22,2,'日本語','旅行'),(44,4,'生日快乐','祝福')"
              "CREATE VIEW eligible AS SELECT id,flag FROM teams WHERE id<=3"
              "CREATE VIEW paired AS SELECT t.id,t.flag,p.id AS pid FROM teams t JOIN people p ON t.id=p.id" ] do
            TestSupport.Sql.expectOk (run store sql) sql
        store

    let score = "MATCH(d.body,d.title) AGAINST('生日' IN BOOLEAN MODE)"
    let grouped =
        [ "teams t JOIN (people p LEFT JOIN stories d ON p.id=d.pid) ON t.id=p.id"
          "teams t JOIN (stories d RIGHT JOIN people p ON p.id=d.pid) ON t.id=p.id" ]

    let withViews () =
        let store = fixture ()
        for sql in
            [ "CREATE VIEW visible AS SELECT id,pid,body AS text_body,title AS caption FROM stories WHERE pid<>4"
              "CREATE VIEW filtered(doc_id,parent_id,b,t) AS SELECT * FROM visible WHERE id>=11"
              "CREATE VIEW linked AS SELECT d.id,d.pid,d.body,d.title FROM stories d JOIN people p ON d.pid=p.id"
              "CREATE VIEW outer_docs AS SELECT p.id AS pid,d.id,d.body,d.title FROM people p LEFT JOIN stories d ON d.pid=p.id" ] do
            TestSupport.Sql.expectOk (run store sql) sql
        store

    let filteredScore = "MATCH(d.b,d.t) AGAINST('生日' IN BOOLEAN MODE)"
    let filteredJoin = "teams t LEFT JOIN filtered d ON t.id=d.parent_id"

    testList "outer MATCH scores" [
        testCase "nested aliases preserve corpus scores, visible columns and filters" <| fun _ ->
            let rows = TestSupport.Sql.rows (withViews ())
            let expected =
                [ [ Some "1"; Some "11"; Some "0.031008" ]
                  [ Some "2"; Some "22"; Some "0" ]
                  [ Some "3"; None; Some "0" ]
                  [ Some "4"; None; Some "0" ] ]
            Expect.equal (rows $"SELECT t.id,d.doc_id,ROUND({filteredScore},6) FROM {filteredJoin} ORDER BY t.id") expected filteredJoin
            Expect.equal (rows $"SELECT d.* FROM {filteredJoin} WHERE {filteredScore}")
                [ [ Some "11"; Some "1"; Some "生日快乐"; Some "祝福" ] ] "only view columns"
            Expect.equal (rows $"SELECT COUNT(*) FROM filtered d WHERE {filteredScore}") [ [ Some "1" ] ] "direct view"
            for view in [ "linked"; "outer_docs" ] do
                let source = $"teams t LEFT JOIN {view} d ON t.id=d.pid"
                Expect.equal (rows $"SELECT t.id,d.id,ROUND({score},6) FROM {source} ORDER BY t.id") expected view

        testCase "joined view writes keep document identity and do not change filtered rows" <| fun _ ->
            let store = withViews ()
            let execute = run store
            Expect.equal (execute $"UPDATE {filteredJoin} SET t.flag={filteredScore}>0") (Affected 4UL) "assign score"
            Expect.equal (ids (execute "SELECT flag FROM teams ORDER BY id")) [ "1"; "0"; "0"; "0" ] "team flags"
            Expect.equal (execute $"DELETE d FROM {filteredJoin} WHERE {filteredScore}") (Affected 1UL) "delete via view"
            Expect.equal (ids (execute "SELECT id FROM stories ORDER BY id")) [ "22"; "44" ] "filtered document remains"
            Expect.equal (execute $"DELETE t FROM teams t LEFT JOIN linked d ON t.id=d.pid WHERE NOT {score}") (Affected 4UL) "read join view"

        testCase "a joined UPDATE can target either physical side of an outer-join view" <| fun _ ->
            for source, team, expected in
                [ "stories s LEFT JOIN people p", "s.pid", [ "11"; "12"; "44" ]
                  "people p RIGHT JOIN stories s", "s.pid", [ "11"; "12"; "44" ]
                  "people p LEFT JOIN stories s", "p.id", [ "11"; "12" ]
                  "stories s RIGHT JOIN people p", "p.id", [ "11"; "12" ] ] do
                let execute = run (fixture ())
                TestSupport.Sql.expectOk (execute "INSERT INTO stories VALUES(12,1,'生日快乐','聚会')") "second document"
                let create = $"CREATE VIEW docs AS SELECT s.id,s.body,s.title,{team} AS team,p.id AS person FROM {source} ON s.pid=p.id"
                TestSupport.Sql.expectOk (execute create) source
                TestSupport.Sql.expectError 1288 (execute "UPDATE docs SET title='standalone'") source
                TestSupport.Sql.expectError 1288 (execute "DELETE FROM docs") source
                let joined = "teams t LEFT JOIN docs d ON d.team=t.id"
                let change = execute $"UPDATE {joined} SET d.title='new' WHERE {score}"
                Expect.equal change (Affected(uint64 expected.Length)) source
                Expect.equal (ids (execute "SELECT id FROM stories WHERE title='new' ORDER BY id")) expected source
                Expect.equal (execute $"UPDATE {joined} SET d.title='missing' WHERE d.id IS NULL") (Affected 0UL) source

        testCase "MATCH respects hidden, computed and materialized view columns" <| fun _ ->
            let store = fixture ()
            for view, definition, code in
                [ "hidden", "SELECT id,pid,body FROM stories", 1054
                  "uppercased", "SELECT id,pid,UPPER(body) AS body,title FROM stories", 1210
                  "folded", "SELECT * FROM uppercased", 1210
                  "limited", "SELECT * FROM stories LIMIT 1", 1214 ] do
                TestSupport.Sql.expectOk (run store $"CREATE VIEW {view} AS {definition}") view
                for sql in
                    [ $"SELECT COUNT(*) FROM {view} d WHERE {score}"
                      $"SELECT {score} FROM teams t LEFT JOIN {view} d ON t.id=d.pid"
                      $"UPDATE teams t LEFT JOIN {view} d ON t.id=d.pid SET t.flag=1 WHERE {score}"
                      $"UPDATE {view} d JOIN teams t ON t.id=d.pid SET d.title='changed' WHERE {score}"
                      $"DELETE t FROM teams t LEFT JOIN {view} d ON t.id=d.pid WHERE {score}" ] do
                    TestSupport.Sql.expectError code (run store sql) sql
                if code <> 1214 then
                    for sql in
                        [ $"UPDATE {view} d SET d.pid=0 WHERE {score}"
                          $"DELETE FROM {view} AS d WHERE {score}" ] do
                        TestSupport.Sql.expectError code (run store sql) sql
            Expect.equal (ids (run store "SELECT id FROM stories ORDER BY id")) [ "11"; "22"; "44" ] "invalid writes leave rows intact"

        testCase "repeated projected fields retain their argument count when selecting a full-text index" <| fun _ ->
            let store = fixture ()
            let execute = run store
            TestSupport.Sql.expectOk (execute "CREATE VIEW repeated AS SELECT id,pid,body,body AS title FROM stories") "repeat field"
            Expect.equal (ids (execute $"SELECT d.id FROM repeated d WHERE {score} ORDER BY d.id")) [ "11"; "44" ] "view"
            Expect.equal (ids (execute "SELECT id FROM stories WHERE MATCH(title,title) AGAINST('生日' IN BOOLEAN MODE) ORDER BY id"))
                [ "11"; "44" ] "the two-column corpus"
            TestSupport.Sql.expectError 1191 (execute "SELECT id FROM stories WHERE MATCH(title) AGAINST('生日')") "single argument"

        testCase "a procedure parameter shadowing a join key cannot restrict documents" <| fun _ ->
            let store = fixture ()
            let parameter =
                match scan store defaultDatabase "stories" with
                | Ok(columns, _) -> { Column = columns |> List.find (fun column -> column.Name = "pid"); Value = VInt 1L }
                | Error error -> failtestf "missing stories fixture: %A" error
            let sql = $"SELECT t.id,d.id,{score}>0 FROM teams t LEFT JOIN people p ON t.id=p.id LEFT JOIN stories d ON d.pid=p.id WHERE pid=1 ORDER BY t.id"
            let rows = withRoutineVariables (Map.ofList [ "pid", parameter ]) (fun () -> TestSupport.Sql.rows store sql)
            Expect.equal rows
                [ [ Some "1"; Some "11"; Some "1" ]
                  [ Some "2"; Some "22"; Some "0" ]
                  [ Some "3"; None; Some "0" ]
                  [ Some "4"; None; Some "0" ] ]
                sql

        testCase "a missing document inside a grouped operand contributes zero" <| fun _ ->
            let rows = TestSupport.Sql.rows (fixture ())
            for source in grouped do
                Expect.equal
                    (rows $"SELECT t.id,d.id,ROUND({score},6) FROM {source} ORDER BY t.id")
                    [ [ Some "1"; Some "11"; Some "0.031008" ]
                      [ Some "2"; Some "22"; Some "0" ]
                      [ Some "3"; None; Some "0" ] ]
                    source
                Expect.equal (rows $"SELECT COUNT({score}),COUNT(d.id) FROM {source}") [ [ Some "3"; Some "2" ] ] source
                Expect.equal (rows $"SELECT t.id FROM {source} AND {score}=0 ORDER BY t.id") [ [ Some "2" ]; [ Some "3" ] ] source

        testCase "joined assignments and view predicates use the same zero score" <| fun _ ->
            for source in grouped @ [ "eligible t LEFT JOIN stories d ON d.pid=t.id"; "paired t LEFT JOIN stories d ON d.pid=t.pid" ] do
                let store = fixture ()
                Expect.equal (run store $"UPDATE {source} SET t.flag={score}>0") (Affected 3UL) source
                Expect.equal (run store $"UPDATE {source} SET t.flag=7 WHERE {score}=0") (Affected 2UL) source
                Expect.equal
                    (TestSupport.Sql.rows store "SELECT flag FROM teams ORDER BY id")
                    [ [ Some "1" ]; [ Some "7" ]; [ Some "7" ]; [ None ] ]
                    source

        testCase "joined deletes distinguish a zero score from a null column" <| fun _ ->
            for source in grouped @ [ "stories d RIGHT JOIN teams t ON d.pid=t.id"; "eligible t LEFT JOIN stories d ON d.pid=t.id" ] do
                let store = fixture ()
                Expect.equal (run store $"DELETE t FROM {source} WHERE {score} IS NULL") (Affected 0UL) source
                Expect.equal (run store $"DELETE t FROM {source} WHERE NOT {score}") (Affected 2UL) source
                Expect.equal (ids (run store "SELECT id FROM teams ORDER BY id")) [ "1"; "4" ] source
    ]

let private observeVirtualRows observe =
    let registry =
        builtins
        |> registerScalar "TOUCH" (fun values ->
            observe ()
            values.Head)
    TestSupport.Sql.execute (create ()) registry

let private seedCjkDocuments execute extraColumns =
    let seed sql = TestSupport.Sql.expectOk (execute sql) sql
    let definitions =
        [ "id INT PRIMARY KEY"; "owner_id INT"; "body TEXT"; "title TEXT" ]
        @ extraColumns
        @ [ "KEY(owner_id)"; "FULLTEXT KEY ft(body,title) WITH PARSER ngram" ]
    seed ("CREATE TABLE cjk_docs(" + String.concat "," definitions + ")")
    [ 1..1000 ]
    |> List.map (fun id -> sprintf "(%d,%d,'%s','祝福')" id (id % 100) (if id % 5 = 0 then "日本語" else "生日快乐"))
    |> String.concat ","
    |> fun values -> seed ("INSERT INTO cjk_docs(id,owner_id,body,title) VALUES " + values)

let private seedObservedCjkDocuments execute =
    seedCjkDocuments execute [ "observed INT AS (TOUCH(id)) VIRTUAL" ]

let private seedCjkProbes execute =
    seedObservedCjkDocuments execute
    for sql in
        [ "CREATE TABLE probes(pos INT PRIMARY KEY,id INT,high_id INT,ref INT,str_id VARCHAR(14))"
          "INSERT INTO probes VALUES (1,42,44,42,'042'),(2,43,45,43,'43'),(3,45,47,45,'045'),(4,999,1001,999,'999'),(5,NULL,NULL,NULL,NULL)" ] do
        TestSupport.Sql.expectOk (execute sql) sql

let private relevanceCutoffs =
    testCase "ngram reads and writes compare the same relevance as MySQL" <| fun _ ->
        let execute = run (create ())
        for sql in
            [ "CREATE TABLE notes(id INT PRIMARY KEY,body TEXT,flag INT DEFAULT 0,FULLTEXT(body) WITH PARSER ngram)"
              "INSERT INTO notes(id,body) VALUES(1,'生日 東京'),(2,'生日 東京'),(3,'生日 東京'),(4,'生日 東京'),(5,'東京 東京 東京 東京 東京')" ] do
            TestSupport.Sql.expectOk (execute sql) sql

        // Each cutoff separates the double-precision calculation from the
        // rank MySQL exposes. Every document contains the second term.
        let score = "MATCH(body) AGAINST('生日' IN BOOLEAN MODE)"
        let birthday = score + " > 0.0093915508"
        let tokyo = "MATCH(body) AGAINST('東京') > 0.0000000094296417"
        let matching predicate = ids (execute $"SELECT id FROM notes WHERE {predicate} ORDER BY id")
        Expect.equal (matching birthday) [ "1"; "2"; "3"; "4" ] birthday
        Expect.equal (matching tokyo) [ "5" ] tokyo
        Expect.equal (ids (execute $"SELECT ROUND(SUM({score})*1000000000) FROM notes")) [ "37566204" ] score
        Expect.equal (execute $"UPDATE notes SET flag=1 WHERE {birthday}") (Affected 4UL) birthday
        Expect.equal (execute $"DELETE FROM notes WHERE {tokyo}") (Affected 1UL) tokyo
        Expect.equal (matching "flag=1") [ "1"; "2"; "3"; "4" ] "updated documents survive"

let private correlatedCounts =
    testCase "correlated counts resolve ngram predicates before testing candidates" <| fun _ ->
        let execute = run (create ())
        seedCjkDocuments execute []
        for sql in
            [ "CREATE TABLE roots(id INT PRIMARY KEY)"
              "INSERT INTO roots VALUES(42),(43),(45),(98),(999),(1000)" ] do
            TestSupport.Sql.expectOk (execute sql) sql

        let score = "MATCH(d.body,d.title) AGAINST('生日' IN BOOLEAN MODE)"
        let query argument predicate =
            $"SELECT (SELECT COUNT({argument}) FROM cjk_docs d WHERE {predicate}) FROM roots r ORDER BY r.id"
        let check argument predicate expected =
            let sql = query argument predicate
            Expect.equal (ids (execute sql)) (List.map string expected) sql

        for argument in [ "*"; "d.id"; "d.title" ] do
            check argument $"d.owner_id=r.id AND {score}" [ 10; 10; 0; 10; 0; 0 ]
        check "*" $"(d.owner_id=r.id OR d.id=43) AND {score}" [ 11; 10; 1; 11; 1; 1 ]
        check "*" $"d.owner_id=r.id AND ({score} OR d.id=45)" [ 10; 10; 1; 10; 0; 0 ]
        check "*" $"d.id>=r.id AND d.id<r.id+5 AND {score}" [ 4; 4; 4; 4; 1; 0 ]
        check "*" $"d.id=r.id AND {score}" [ 1; 1; 0; 1; 1; 0 ]
        for column, code in [ "d.body", 1191; "d.missing", 1054 ] do
            let sql = query "*" $"d.owner_id=r.id AND MATCH({column}) AGAINST('生日')"
            TestSupport.Sql.expectError code (execute sql) sql

let private correlatedBounds =
    testCase "ngram probes bind each outer key without shadowing local columns" <| fun _ ->
        let mutable calls = 0
        let execute = observeVirtualRows (fun () -> calls <- calls + 1)
        seedCjkProbes execute

        let score = "MATCH(d.body,d.title) AGAINST('生日' IN BOOLEAN MODE)"
        let verify key expected =
            let sql = $"SELECT (SELECT COUNT(*) FROM cjk_docs d WHERE {key} AND {score}) FROM probes r ORDER BY r.pos"
            calls <- 0
            Expect.equal (ids (execute sql)) (List.map string expected) sql
        let check key expected =
            verify key expected
            Expect.isLessThan calls 100 key

        let counts = [ 10; 10; 0; 0; 0 ]
        for key in [ "d.owner_id=r.id"; "r.id=d.owner_id"; "owner_id=ref" ] do
            check key counts
        check "(d.owner_id=r.id OR d.id=43)" [ 11; 10; 1; 1; 1 ]
        check "d.id>=r.id AND d.id<=r.high_id" [ 3; 2; 2; 1; 0 ]
        check "d.owner_id IN (42,r.id,r.id,NULL)" [ 10; 20; 10; 10; 10 ]
        check "d.owner_id IN (r.id,r.high_id)" [ 20; 10; 10; 0; 0 ]
        check "d.id BETWEEN r.id AND r.high_id" [ 3; 2; 2; 1; 0 ]
        check "d.owner_id BETWEEN r.id AND 44" [ 30; 20; 0; 0; 0 ]
        verify "owner_id=id" [ 80; 80; 80; 80; 80 ]
        verify "d.owner_id=r.str_id" counts
        verify "(d.owner_id=r.id OR d.id+0=43)" [ 11; 10; 1; 1; 1 ]

let private correlatedJoinBounds =
    testCase "correlated ngram joins narrow documents through the owner key" <| fun _ ->
        let mutable calls = 0
        let execute = observeVirtualRows (fun () -> calls <- calls + 1)
        seedCjkProbes execute
        for sql in
            [ "CREATE TABLE owners(id INT PRIMARY KEY)"
              "INSERT INTO owners VALUES(42),(43),(45),(97),(999)"
              "CREATE TABLE maps(id INT PRIMARY KEY,ref INT)"
              "INSERT INTO maps VALUES(42,43),(43,42),(45,45),(97,43),(98,99)" ] do
            TestSupport.Sql.expectOk (execute sql) sql

        let score = "MATCH(d.body,d.title) AGAINST('生日' IN BOOLEAN MODE)"
        let inner = "cjk_docs d JOIN owners o ON o.id=d.owner_id"
        let optional = "owners o LEFT JOIN cjk_docs d ON d.owner_id=o.id"
        let verify source predicate expected =
            let sql = $"SELECT (SELECT COUNT(*) FROM {source} WHERE ({predicate}) AND {score}) FROM probes r ORDER BY r.pos"
            calls <- 0
            Expect.equal (ids (execute sql)) (List.map string expected) sql
        let check source predicate expected =
            verify source predicate expected
            Expect.isLessThan calls 100 (source + " WHERE " + predicate)

        let hits = [ 10; 10; 0; 0; 0 ]
        check "cjk_docs d CROSS JOIN owners o ON o.id=d.owner_id" "o.id=r.id" hits
        for source in [ inner; optional; "cjk_docs d RIGHT JOIN owners o ON d.owner_id=o.id" ] do
            check source "o.id=r.id" hits
        check inner "r.id=o.id" hits
        check inner "o.id=ref" hits
        check inner "d.id>=r.id AND d.id<=r.high_id" [ 2; 1; 0; 0; 0 ]
        check inner "o.id IN (r.id,43)" [ 20; 10; 10; 10; 10 ]
        check inner "o.id BETWEEN r.id AND r.high_id" [ 20; 10; 0; 0; 0 ]
        check optional "d.owner_id BETWEEN r.id AND r.high_id OR d.id=43" [ 20; 10; 1; 1; 1 ]
        check inner "o.id=r.id OR d.id=43" [ 11; 10; 1; 1; 1 ]
        check (optional + " OR d.id=43") "o.id=r.id" [ 11; 10; 1; 1; 0 ]
        check (optional + " AND o.id=r.id") "TRUE" hits

        verify inner "o.id=r.str_id" hits
        verify inner "o.id=r.id OR d.id+0=43" [ 11; 10; 1; 1; 1 ]
        verify (inner + " JOIN maps m ON m.id=43") "d.owner_id=ref AND r.pos>0" [ 10; 10; 10; 10; 10 ]
        verify "cjk_docs d JOIN owners r ON d.owner_id=r.id" "d.owner_id=r.id" [ 30; 30; 30; 30; 30 ]

let private outerJoinBounds =
    testCase "ngram bounds follow only the required matches of a join graph" <| fun _ ->
        let mutable calls = 0
        let execute = observeVirtualRows (fun () -> calls <- calls + 1)
        seedObservedCjkDocuments execute
        for sql in
            [ "CREATE TABLE roots(id INT PRIMARY KEY)"
              "INSERT INTO roots VALUES (42),(43),(999),(1000)"
              "CREATE TABLE owners(id INT PRIMARY KEY)"
              "INSERT INTO owners VALUES (42),(43),(999)" ] do
            TestSupport.Sql.expectOk (execute sql) sql

        let score = "MATCH(d.body,d.title) AGAINST('生日' IN BOOLEAN MODE)"
        let hit owner id = [ Some(string owner); Some(string id); Some "0.009392" ]
        let matches = [ for id in 42..100..942 -> hit 42 id ]
        let unmatched id = [ Some id; None; Some "0" ]
        let projected = matches @ [ unmatched "999"; unmatched "1000" ]
        let verify source filter expected =
            calls <- 0
            let sql = $"SELECT r.id,d.id,ROUND({score},6) FROM {source} WHERE {filter} ORDER BY r.id,d.id"
            match execute sql with
            | ResultSet(_, rows) -> Expect.equal rows expected sql
            | other -> failtestf "%s returned %A" sql other
        let check source filter expected =
            verify source filter expected
            Expect.isLessThan calls 30 (source + " WHERE " + filter)

        let selected = "r.id IN(42,999,1000)"
        let chain = "roots r LEFT JOIN owners o ON o.id=r.id LEFT JOIN cjk_docs d ON d.owner_id=o.id"
        for source in
            [ chain
              "cjk_docs d RIGHT JOIN owners o ON d.owner_id=o.id RIGHT JOIN roots r ON r.id=o.id"
              "owners o LEFT JOIN cjk_docs d ON d.owner_id=o.id RIGHT JOIN roots r ON r.id=o.id"
              "roots r LEFT JOIN (owners o JOIN cjk_docs d ON o.id=d.owner_id) ON r.id=o.id"
              "roots r LEFT JOIN (cjk_docs d RIGHT JOIN owners o ON o.id=d.owner_id) ON r.id=o.id"
              chain + " LEFT JOIN owners s ON s.id=d.owner_id AND d.owner_id=43" ] do
            check source selected projected
            check source (selected + " AND " + score) matches

        check "roots r JOIN (owners o LEFT JOIN cjk_docs d ON o.id=d.owner_id) ON r.id=o.id"
              selected (matches @ [ unmatched "999" ])
        check "roots r LEFT JOIN owners o ON o.id=r.id AND r.id=42 LEFT JOIN cjk_docs d ON d.owner_id=o.id"
              "r.id BETWEEN 42 AND 43" (matches @ [ unmatched "43" ])

        let withFallback = [ hit 42 42; hit 42 43 ] @ [ for id in 142..100..942 -> hit 42 id ] @ [ hit 999 43 ]
        let allRoots = withFallback @ [ hit 1000 43 ]
        let either = "d.owner_id=o.id OR d.id=43"
        let direct = chain + " OR d.id=43"
        let inner = "roots r JOIN owners o ON o.id=r.id CROSS JOIN cjk_docs d"
        let grouped = $"roots r LEFT JOIN (owners o LEFT JOIN cjk_docs d ON {either}) ON o.id=r.id"
        let reversed = $"cjk_docs d RIGHT JOIN owners o ON ({either}) RIGHT JOIN roots r ON r.id=o.id"
        for bound in [ selected; "(r.id=42 OR r.id=999 OR r.id=1000)" ] do
            check direct bound allRoots
            check direct (bound + " AND " + score) allRoots
            check inner $"({either}) AND {bound}" withFallback
            for source in [ grouped; reversed ] do
                check source bound (withFallback @ [ unmatched "1000" ])
                check source (bound + " AND " + score) withFallback

        check direct "r.id=43" [ for id in 43..100..943 -> hit 43 id ]
        check chain "r.id=42 AND (d.id=43 OR d.id IS NULL)" []
        verify (chain + " OR d.id+1=44") selected allRoots
        let manyChoices = [ for id in 1..70 -> $"r.id={id}" ] @ [ "r.id=999" ] |> String.concat " OR "
        verify chain $"({manyChoices}) AND r.id<>43" (matches @ [ unmatched "999" ])

let tests =
    testList
        "fulltext executor"
        [ outerScoreTests
          relevanceCutoffs
          outerJoinBounds
          correlatedCounts
          correlatedBounds
          correlatedJoinBounds

          testCase "equality join bounds restrict fulltext row preparation"
          <| fun _ ->
              let mutable calls = 0
              let execute = observeVirtualRows (fun () -> calls <- calls + 1)
              execute "CREATE TABLE owners(id INT PRIMARY KEY)" |> ignore
              execute "INSERT INTO owners VALUES(42)" |> ignore
              Expect.equal
                  (execute "CREATE TABLE docs(id INT PRIMARY KEY, owner_id INT, body TEXT, observed INT AS (TOUCH(id)) VIRTUAL, KEY(owner_id), FULLTEXT(body))")
                  (Affected 0UL)
                  "generated column measures prepared candidates"
              let values =
                  [ 1..1000 ]
                  |> List.map (fun id -> sprintf "(%d,%d,'%s')" id (id % 100) (if id % 5 = 0 then "ordinary" else "needle"))
                  |> String.concat ","
              execute ("INSERT INTO docs(id,owner_id,body) VALUES " + values) |> ignore
              execute "CREATE TABLE bounds(id INT PRIMARY KEY)" |> ignore
              execute "INSERT INTO bounds VALUES(42)" |> ignore
              execute "CREATE TABLE limits(chosen_owner INT PRIMARY KEY)" |> ignore
              execute "INSERT INTO limits VALUES(42)" |> ignore
              execute "CREATE TABLE shadow(owner_id INT PRIMARY KEY)" |> ignore
              execute "INSERT INTO shadow VALUES(42)" |> ignore
              for joins, bound in
                  [ "JOIN owners o ON o.id=d.owner_id", "o.id=42"
                    "STRAIGHT_JOIN owners o ON o.id=d.owner_id", "o.id=42"
                    "JOIN owners o ON o.id=d.owner_id JOIN bounds b ON b.id=o.id", "42=b.id"
                    "JOIN owners o ON o.id=d.owner_id AND 42=o.id", "TRUE"
                    "CROSS JOIN owners o", "o.id=d.owner_id AND o.id=42"
                    "JOIN owners o ON o.id=owner_id", "o.id=42"
                    "JOIN owners o ON o.id=owner_id JOIN limits b ON chosen_owner=o.id", "chosen_owner=42"
                    "JOIN owners o ON o.id=owner_id JOIN limits b ON chosen_owner=o.id JOIN shadow s ON s.owner_id=o.id", "chosen_owner=42" ] do
                  let query redundant =
                      "SELECT d.id, ROUND(MATCH(d.body) AGAINST('needle'),6) FROM docs d "
                      + joins + " WHERE " + bound + " AND MATCH(d.body) AGAINST('needle')"
                      + redundant + " ORDER BY d.id"
                  let control = execute (query " AND d.owner_id=42")
                  calls <- 0
                  let actual = execute (query "")
                  Expect.equal (ids actual) ([ 42..100..942 ] |> List.map string) "MySQL 8.4 matching IDs"
                  Expect.equal actual control "the bound preserves scores from the complete corpus"
                  Expect.isLessThan calls 30 "only the ten matching candidates need virtual values"

              seedObservedCjkDocuments execute
              let cjkScore = "ROUND(MATCH(d.body,d.title) AGAINST('生日' IN BOOLEAN MODE),6)"
              let cjkDirect =
                  "SELECT d.id," + cjkScore + " FROM cjk_docs d WHERE d.owner_id=42"
                  + " AND MATCH(d.body,d.title) AGAINST('生日' IN BOOLEAN MODE) ORDER BY d.id"
              let cjkJoined =
                  "SELECT d.id," + cjkScore + " FROM cjk_docs d JOIN owners o ON o.id=d.owner_id"
                  + " WHERE o.id=42 AND MATCH(d.body,d.title) AGAINST('生日' IN BOOLEAN MODE) ORDER BY d.id"
              let cjkControl = execute cjkDirect
              calls <- 0
              let cjkActual = execute cjkJoined
              Expect.equal (ids cjkActual) ([ 42..100..942 ] |> List.map string) "MySQL 8.4 ngram join IDs"
              Expect.equal cjkActual cjkControl "ngram join bound preserves complete-corpus relevance"
              match cjkActual with
              | ResultSet(_, rows) ->
                  rows |> List.iter (fun row -> Expect.equal row.[1] (Some "0.009392") "MySQL 8.4 ngram relevance")
              | other -> failtestf "expected scored CJK join rows, got %A" other
              Expect.isLessThan calls 30 "only the ten CJK join candidates need virtual values"

              execute "INSERT INTO owners VALUES(43),(97)" |> ignore
              let cjkLeftJoined =
                  "SELECT d.id," + cjkScore + " FROM owners o LEFT JOIN cjk_docs d"
                  + " ON d.owner_id=o.id AND d.owner_id=42 WHERE o.id IN(42,43)"
                  + " AND MATCH(d.body,d.title) AGAINST('生日' IN BOOLEAN MODE) ORDER BY d.id"
              calls <- 0
              let cjkLeftActual = execute cjkLeftJoined
              Expect.equal cjkLeftActual cjkControl "MySQL 8.4 ngram left-join ON bound preserves results and scores"
              Expect.isLessThan calls 30 "the right-side ON bound restricts CJK candidate preparation"
              let cjkLeftTransitive =
                  "SELECT d.observed AS id," + cjkScore + " FROM owners o LEFT JOIN cjk_docs d"
                  + " ON d.owner_id=o.id WHERE o.id=42"
                  + " AND MATCH(d.body,d.title) AGAINST('生日' IN BOOLEAN MODE) ORDER BY d.id"
              calls <- 0
              Expect.equal (execute cjkLeftTransitive) cjkControl "preserved owner equality retains CJK scores"
              Expect.equal calls 10 "the join reuses each document's prepared virtual value"
              let cjkLeftOnOwner =
                  "SELECT d.id," + cjkScore + " FROM owners o LEFT JOIN cjk_docs d"
                  + " ON d.owner_id=o.id AND o.id=42 WHERE o.id IN(42,43)"
                  + " AND MATCH(d.body,d.title) AGAINST('生日' IN BOOLEAN MODE) ORDER BY d.id"
              calls <- 0
              Expect.equal (execute cjkLeftOnOwner) cjkControl "preserved ON bound retains CJK scores"
              Expect.isLessThan calls 30 "the preserved ON literal narrows nullable CJK scoring"
              let cjkPreserved =
                  "SELECT o.id,d.id," + cjkScore + " FROM owners o LEFT JOIN cjk_docs d"
                  + " ON d.owner_id=o.id AND d.owner_id=42 WHERE o.id IN(42,43)"
                  + " ORDER BY o.id,d.id"
              match execute cjkPreserved, cjkControl with
              | ResultSet(_, rows), ResultSet(_, controlRows) ->
                  Expect.equal (List.length rows) 11 "the unmatched owner remains visible"
                  Expect.sequenceEqual
                      (rows |> List.take 10 |> List.map (fun row -> row.[1], row.[2]))
                      (controlRows |> List.map (fun row -> row.[0], row.[1]))
                      "matching CJK rows retain MySQL relevance"
                  Expect.equal (List.last rows) [ Some "43"; None; Some "0" ] "MySQL 8.4 null-extended score"
              | actual, _ -> failtestf "expected left-join CJK rows, got %A" actual
              execute "INSERT INTO owners VALUES(999)" |> ignore
              let cjkTransitivePreserved =
                  "SELECT o.id,d.id," + cjkScore + " FROM owners o LEFT JOIN cjk_docs d"
                  + " ON d.owner_id=o.id WHERE o.id IN(42,999) ORDER BY o.id,d.id"
              calls <- 0
              let cjkTransitiveActual = execute cjkTransitivePreserved
              match cjkTransitiveActual, cjkControl with
              | ResultSet(_, rows), ResultSet(_, controlRows) ->
                  Expect.sequenceEqual
                      (rows |> List.take 10 |> List.map (fun row -> row.[1], row.[2]))
                      (controlRows |> List.map (fun row -> row.[0], row.[1]))
                      "an IN bound retains complete-corpus CJK scores"
                  Expect.equal (List.last rows) [ Some "999"; None; Some "0" ] "unmatched owner keeps its zero score"
              | actual, _ -> failtestf "expected transitive left-join CJK rows, got %A" actual
              Expect.isLessThan calls 30 "the preserved IN bound narrows nullable CJK scoring"
              let cjkRightTransitivePreserved =
                  "SELECT o.id,d.id," + cjkScore + " FROM cjk_docs d RIGHT JOIN owners o"
                  + " ON d.owner_id=o.id WHERE o.id IN(42,999) ORDER BY o.id,d.id"
              calls <- 0
              Expect.equal (execute cjkRightTransitivePreserved) cjkTransitiveActual "right join retains the same unmatched owner"
              Expect.isLessThan calls 30 "the right-join IN bound narrows nullable CJK scoring"
              execute "DELETE FROM owners WHERE id=999" |> ignore
              let cjkRightPreserved =
                  "SELECT o.id,d.id," + cjkScore + " FROM cjk_docs d RIGHT JOIN owners o"
                  + " ON d.owner_id=o.id AND d.owner_id=42 WHERE o.id IN(42,43)"
                  + " ORDER BY o.id,d.id"
              Expect.equal (execute cjkRightPreserved) (execute cjkPreserved) "nullable CJK scores match across join orientation"
              let cjkRightJoined =
                  "SELECT d.id," + cjkScore + " FROM cjk_docs d RIGHT JOIN owners o"
                  + " ON d.owner_id=o.id AND d.owner_id=42 WHERE o.id IN(42,43)"
                  + " AND MATCH(d.body,d.title) AGAINST('生日' IN BOOLEAN MODE) ORDER BY d.id"
              calls <- 0
              Expect.equal (execute cjkRightJoined) cjkControl "MySQL 8.4 ngram right-join ON bound preserves results and scores"
              Expect.isLessThan calls 30 "the left-side ON bound restricts CJK candidate preparation"
              let cjkRightTransitive =
                  "SELECT d.id," + cjkScore + " FROM cjk_docs d RIGHT JOIN owners o"
                  + " ON d.owner_id=o.id WHERE o.id=42"
                  + " AND MATCH(d.body,d.title) AGAINST('生日' IN BOOLEAN MODE) ORDER BY d.id"
              calls <- 0
              Expect.equal (execute cjkRightTransitive) cjkControl "preserved right-join equality retains scores"
              Expect.isLessThan calls 30 "the right-join owner key narrows nullable CJK scoring"
              let cjkChainedRightJoined =
                  "SELECT d.id," + cjkScore + " FROM owners p JOIN cjk_docs d ON d.owner_id=p.id"
                  + " RIGHT JOIN owners o ON d.owner_id=o.id AND d.owner_id=42 WHERE o.id IN(42,43)"
                  + " AND MATCH(d.body,d.title) AGAINST('生日' IN BOOLEAN MODE) ORDER BY d.id"
              calls <- 0
              Expect.equal (execute cjkChainedRightJoined) cjkControl "MySQL 8.4 chained right-join scores"
              Expect.isLessThan calls 30 "a preceding scored source receives its local right-join ON bound"

              for bound, selected in
                  [ "o.id BETWEEN 42 AND 43", "42,43"
                    "o.id IN (42,97,NULL)", "42,97" ] do
                  let joined =
                      "SELECT d.id," + cjkScore + " FROM cjk_docs d JOIN owners o ON o.id=d.owner_id"
                      + " WHERE " + bound + " AND MATCH(d.body,d.title) AGAINST('生日' IN BOOLEAN MODE) ORDER BY d.id"
                  let direct =
                      "SELECT d.id," + cjkScore + " FROM cjk_docs d WHERE d.owner_id IN (" + selected + ")"
                      + " AND MATCH(d.body,d.title) AGAINST('生日' IN BOOLEAN MODE) ORDER BY d.id"
                  let control = execute direct
                  calls <- 0
                  let actual = execute joined
                  Expect.equal actual control (sprintf "ngram %s preserves complete-corpus relevance" bound)
                  Expect.equal (ids actual).Length 20 (sprintf "ngram %s selects two owner groups" bound)
                  Expect.isLessThan calls 50 (sprintf "ngram %s prepares only selected candidates" bound)

              for bound, selected in
                  [ "o.id BETWEEN 42 AND 43", [ 42; 43 ]
                    "o.id>=42 AND o.id<44", [ 42; 43 ]
                    "44>o.id AND 42<=o.id", [ 42; 43 ]
                    "o.id IN (42,97)", [ 42; 97 ]
                    "o.id IN (42,97,NULL)", [ 42; 97 ] ] do
                  let query redundant =
                      "SELECT d.id, ROUND(MATCH(d.body) AGAINST('needle'),6) FROM docs d JOIN owners o ON o.id=d.owner_id WHERE "
                      + bound + " AND MATCH(d.body) AGAINST('needle')" + redundant + " ORDER BY d.id"
                  let control = execute (query (" AND " + bound.Replace("o.id", "d.owner_id")))
                  calls <- 0
                  let actual = execute (query "")
                  let expected = [ 1..1000 ] |> List.filter (fun id -> List.contains (id % 100) selected) |> List.map string
                  Expect.equal (ids actual) expected "MySQL range and membership IDs"
                  Expect.equal actual control "propagated filters preserve full-corpus scores"
                  Expect.isLessThan calls 50 "only bounded candidates need virtual values"

          testCase "fulltext bound inference preserves ambiguous and forward reference errors"
          <| fun _ ->
              let store = create ()
              run store "CREATE TABLE docs(id INT PRIMARY KEY,owner_id INT,body TEXT,KEY(owner_id),FULLTEXT(body))" |> ignore
              run store "INSERT INTO docs VALUES(1,42,'needle'),(2,43,'ordinary')" |> ignore
              run store "CREATE TABLE owners(id INT PRIMARY KEY)" |> ignore
              run store "INSERT INTO owners VALUES(42)" |> ignore
              run store "CREATE TABLE limits(chosen_owner INT PRIMARY KEY)" |> ignore
              run store "INSERT INTO limits VALUES(42)" |> ignore
              for joins, predicate, expected in
                  [ "JOIN owners o ON o.id=d.owner_id", "id=42", 1052
                    "JOIN owners o ON id=d.owner_id", "o.id=42", 1052
                    "JOIN owners o ON o.id=chosen_owner JOIN limits b ON b.chosen_owner=d.owner_id", "b.chosen_owner=42", 1054 ] do
                  match run store ("SELECT d.id FROM docs d " + joins + " WHERE " + predicate + " AND MATCH(d.body) AGAINST('needle')") with
                  | Err(code, _) -> Expect.equal code expected "MySQL name-resolution error"
                  | other -> failtestf "expected name-resolution error, got %A" other

          testCase "fulltext join bounds preserve text coercion and optional predicates"
          <| fun _ ->
              let store = create ()
              run store "CREATE TABLE names(id INT PRIMARY KEY,k VARCHAR(20) COLLATE utf8mb4_0900_ai_ci,body TEXT,KEY(k),FULLTEXT(body))" |> ignore
              run store "CREATE TABLE labels(k VARCHAR(20) COLLATE utf8mb4_0900_ai_ci)" |> ignore
              run store "INSERT INTO names VALUES(1,'①','needle'),(2,'1','needle'),(3,'other','ordinary'),(4,'missing','needle')" |> ignore
              run store "INSERT INTO labels VALUES('1')" |> ignore
              let check expected joins predicate =
                  run store ("SELECT d.id FROM names d " + joins + " WHERE " + predicate + " AND MATCH(d.body) AGAINST('needle') ORDER BY d.id")
                  |> ids
                  |> fun actual -> Expect.equal actual expected predicate
              check [ "1"; "2" ] "JOIN labels o ON o.k=d.k" "o.k=1"
              check [ "2" ] "JOIN labels o ON o.k=d.k" "o.k=1 AND d.k=1"
              check [ "1"; "2" ] "JOIN labels o ON o.k=d.k" "o.k BETWEEN 1 AND 1"
              check [ "1"; "2" ] "JOIN labels o ON o.k=d.k" "o.k='1'"
              check [ "1"; "2"; "4" ] "LEFT JOIN labels o ON o.k=d.k AND o.k='1'" "TRUE"
              check [ "1"; "2"; "4" ] "CROSS JOIN labels o" "(o.k=d.k OR d.id=4) AND o.k='1'"

          testCase "fulltext document replacement survives transaction publication with concurrent writes"
          <| fun _ ->
              let table store =
                  match tableSnapshot store defaultDatabase "docs" with
                  | Ok table -> table
                  | Error error -> failtestf "table snapshot: %A" error
              for parser, original, replacement in [ "", "orchard", "cobalt"; " WITH PARSER ngram", "生日", "中文" ] do
                  for restoreOriginal in [ false; true ] do
                      let store = create ()
                      run store ("CREATE TABLE docs(id INT PRIMARY KEY, body TEXT, FULLTEXT KEY ft(body)" + parser + ")") |> ignore
                      run store ($"INSERT INTO docs VALUES(1,'{original}'),(2,'{original}')") |> ignore
                      let before = table store
                      let rowId id (table: Table) =
                          table.RowsArray.Indexed |> Seq.find (fun (_, row) -> row.[0] = VInt id) |> fst
                      let firstId, secondId = rowId 1L before, rowId 2L before
                      let baseCatalog, branch = beginTransactionSnapshotWithBase store
                      run branch ($"UPDATE docs SET body='{replacement}' WHERE id=1") |> ignore
                      if restoreOriginal then
                          run branch ($"UPDATE docs SET body='{original}' WHERE id=1") |> ignore
                      let pending = table branch
                      run store ($"UPDATE docs SET body='{replacement}' WHERE id=2") |> ignore
                      let concurrent = table store
                      commitCatalogInto store baseCatalog branch
                      let committed = table store
                      Expect.isTrue (sameDocument firstId pending.FullTextIndexes.["ft"] committed.FullTextIndexes.["ft"]) "publication retains the branch document"
                      Expect.isFalse (sameDocument firstId before.FullTextIndexes.["ft"] committed.FullTextIndexes.["ft"]) "restoring field values does not restore document identity"
                      Expect.isTrue (sameDocument secondId concurrent.FullTextIndexes.["ft"] committed.FullTextIndexes.["ft"]) "concurrent documents retain their identity"
                      let term = if restoreOriginal then original else replacement
                      let expected = if restoreOriginal then [ "1" ] else [ "1"; "2" ]
                      Expect.equal (ids (run store ($"SELECT id FROM docs WHERE MATCH(body) AGAINST('{term}' IN BOOLEAN MODE) ORDER BY id"))) expected "published postings match the merged rows"

          testCase "cached ngram prefixes rank in cache lookup order"
          <| fun _ ->
              let store = create ()
              run store "CREATE TABLE docs(id INT PRIMARY KEY, body TEXT, FULLTEXT KEY ft(body) WITH PARSER ngram) COLLATE=utf8mb4_bin" |> ignore
              let insert sql = run store ("INSERT INTO docs VALUES" + sql) |> ignore
              let score () =
                  let table = store.Catalog.[defaultDatabase].["docs"]
                  let id = table.RowsArray.Indexed |> Seq.find (fun (_, row) -> row.[0] = VInt 1L) |> fst
                  booleanScores table.FullTextIndexes.["ft"] "東*" |> Map.find id
              insert "(1,'東京 東北 東京'),(2,'東海'),(4,'札幌'),(3,'大阪')"
              Expect.floatClose Accuracy.high (score ()) 0.015609688125550747 "the fresh cache visits 東北 before 東京"
              run store "TRUNCATE TABLE docs" |> ignore
              insert "(1,'東京 東北 東京'),(3,'大阪'),(2,'東海'),(4,'札幌')"
              run store "DELETE FROM docs WHERE id=3" |> ignore
              insert "(3,'大阪')"
              Expect.floatClose Accuracy.high (score ()) 0.031219376251101494 "the cached term from a deleted row preserves its tree position"

          testCase "ngram prefixes after a phrase skip cached postings until flushed"
          <| fun _ ->
              let store = create ()
              run store "CREATE TABLE docs(id INT PRIMARY KEY, body TEXT, FULLTEXT KEY ft(body) WITH PARSER ngram) COLLATE=utf8mb4_bin" |> ignore
              run store "INSERT INTO docs VALUES(1,'東京'),(2,'東海'),(3,'大阪')" |> ignore
              let search terms = run store ($"SELECT id FROM docs WHERE MATCH(body) AGAINST('{terms}' IN BOOLEAN MODE) ORDER BY id") |> ids
              Expect.equal (search "東京 東*") [ "1" ] "an optional prefix skips the cache"
              Expect.equal (search "東* 東京") [ "1"; "2" ] "a prefix before the phrase reads the cache"
              Expect.equal (search "東京 +東*") [ "1"; "2" ] "a required prefix reads the cache"
              Expect.equal (search "東京 -東*") [ "1" ] "an exclusion after the phrase skips the cache"
              let session = Fsdb.Session.create 1 store
              Fsdb.QueryHandler.handle session "SET GLOBAL innodb_optimize_fulltext_only=ON" |> ignore
              Fsdb.QueryHandler.handle session "OPTIMIZE TABLE docs" |> ignore
              Expect.equal (search "東京 東*") [ "1"; "2" ] "the prefix reaches flushed postings"
              run store "INSERT INTO docs VALUES(4,'東北'),(5,'東京 東海 東海')" |> ignore
              Expect.equal (search "東京 東*") [ "1"; "2"; "5" ] "the phrase sees its cached match but the prefix uses disk"
              Expect.equal (search "東京 -東*") [ "5" ] "the exclusion visits only disk postings"

          testCase "ngram fulltext indexes distinguish natural unions and boolean phrases"
          <| fun _ ->
              let store = create ()
              Expect.equal
                  (run store "CREATE TABLE docs(id INT PRIMARY KEY, body TEXT, FULLTEXT KEY ft(body) WITH PARSER ngram)")
                  (Affected 0UL)
                  "ngram index creation"
              run store "INSERT INTO docs VALUES (1,'生日快乐'),(2,'生日'),(3,'快乐'),(4,'生 日'),(5,'生日 开心'),(6,'abc'),(7,'ab bc'),(8,'a,b'),(9,'dbms'),(10,'mysql'),(11,'日本語'),(12,'日本 語'),(13,'한국어'),(14,'한국 어'),(15,'🙂生日'),(16,'生🙂日'),(17,'生'),(18,''),(19,NULL),(20,'生日生日'),(21,'生日!快乐'),(22,'日快')"
              |> ignore
              for term, mode, expected in
                  [ "生日快乐", "IN NATURAL LANGUAGE MODE", [ "1"; "2"; "3"; "5"; "15"; "20"; "21"; "22" ]
                    "生日快乐", "IN BOOLEAN MODE", [ "1" ]
                    "生", "IN NATURAL LANGUAGE MODE", []
                    "生*", "IN BOOLEAN MODE", [ "1"; "2"; "5"; "15"; "16"; "20"; "21" ]
                    "生日快乐*", "IN BOOLEAN MODE", [ "1" ]
                    "\"生日 快乐\"", "IN BOOLEAN MODE", [ "21" ]
                    "+生日 +快乐", "IN BOOLEAN MODE", [ "1"; "21" ]
                    "生日 -快乐", "IN BOOLEAN MODE", [ "2"; "5"; "15"; "20" ]
                    "日本語", "IN NATURAL LANGUAGE MODE", [ "11"; "12" ]
                    "日本語", "IN BOOLEAN MODE", [ "11" ]
                    "한국어", "IN NATURAL LANGUAGE MODE", [ "13"; "14" ]
                    "한국어", "IN BOOLEAN MODE", [ "13" ]
                    "abc", "IN BOOLEAN MODE", [ "6"; "7" ]
                    "ab", "IN NATURAL LANGUAGE MODE", []
                    "🙂生", "IN NATURAL LANGUAGE MODE", [ "15" ]
                    "🙂生", "IN BOOLEAN MODE", [] ] do
                  let sql = sprintf "SELECT id FROM docs WHERE MATCH(body) AGAINST('%s' %s) ORDER BY id" term mode
                  Expect.equal (ids (run store sql)) expected sql
              match run store "SELECT MATCH(body) AGAINST('生日快乐') FROM docs WHERE id=1" with
              | ResultSet(_, [ [ Some score ] ]) ->
                  Expect.isTrue (abs (float score - 2.1516475677490234) < 0.000001) "ngram relevance"
              | other -> failtestf "expected ngram relevance, got %A" other

          testCase "ngram searches fold halfwidth katakana under the default collation"
          <| fun _ ->
              let store = create ()
              run store "CREATE TABLE kana_docs(id INT PRIMARY KEY,body TEXT,FULLTEXT KEY ft(body) WITH PARSER ngram)" |> ignore
              run store "INSERT INTO kana_docs VALUES(1,'カタカナ'),(2,'ｶﾀｶﾅ'),(3,'日本語カタカナ'),(4,'生日快乐'),(5,'abc')" |> ignore
              for term in [ "カタカナ"; "ｶﾀｶﾅ" ] do
                  for mode in [ "IN NATURAL LANGUAGE MODE"; "IN BOOLEAN MODE" ] do
                      let sql = $"SELECT id FROM kana_docs WHERE MATCH(body) AGAINST('{term}' {mode}) ORDER BY id"
                      Expect.equal (ids (run store sql)) [ "1"; "2"; "3" ] sql
                  match run store ($"SELECT id,MATCH(body) AGAINST('{term}' IN NATURAL LANGUAGE MODE) FROM kana_docs WHERE MATCH(body) AGAINST('{term}' IN NATURAL LANGUAGE MODE) ORDER BY id") with
                  | ResultSet(_, rows) ->
                      for row in rows do
                          let score = row.[1] |> Option.defaultWith (fun () -> failtest "missing relevance")
                          Expect.isLessThan (abs (float score - 0.1476505994796753)) 0.000001 "MySQL 8.4 relevance"
                  | other -> failtestf "expected ngram results, got %A" other

          testCase "repeated collation keys in a voiced ngram phrase contribute once with query frequency"
          <| fun _ ->
              let store = create ()
              run store "CREATE TABLE kana_scores(id INT PRIMARY KEY,body TEXT,FULLTEXT KEY ft(body) WITH PARSER ngram)" |> ignore
              run store "INSERT INTO kana_scores VALUES(1,'ﾊﾟﾋﾟﾌﾟﾍﾟﾎﾟ')" |> ignore
              for mode in [ "IN BOOLEAN MODE"; "IN NATURAL LANGUAGE MODE" ] do
                  match run store ($"SELECT id,MATCH(body) AGAINST('ﾊﾟﾋﾟﾌﾟﾍﾟﾎﾟ' {mode}) FROM kana_scores") with
                  | ResultSet(_, [ [ Some "1"; Some score ] ]) ->
                      Expect.isLessThan (abs (float score - 0.7249524593353271)) 0.000001 ("MySQL 8.4 " + mode)
                  | other -> failtestf "expected one scored ngram row, got %A" other

          testCase "single-character ngrams share hiragana and katakana postings"
          <| fun _ ->
              let store = create ()
              configureNgramTokenSize 1 store
              run store "CREATE TABLE kana_script(id INT PRIMARY KEY,body TEXT,FULLTEXT KEY ft(body) WITH PARSER ngram)" |> ignore
              run store "INSERT INTO kana_script VALUES(1,'ば'),(2,'パ'),(3,'ｽ'),(4,'abc')" |> ignore
              for term in [ "ば"; "パ" ] do
                  let sql = $"SELECT id FROM kana_script WHERE MATCH(body) AGAINST('{term}' IN NATURAL LANGUAGE MODE) ORDER BY id"
                  Expect.equal (ids (run store sql)) [ "1"; "2" ] sql

          testCase "single-character ngrams share MySQL comma presentation forms"
          <| fun _ ->
              let store = create ()
              configureNgramTokenSize 1 store
              run store "CREATE TABLE comma_docs(id INT PRIMARY KEY,body TEXT,FULLTEXT KEY ft(body) WITH PARSER ngram)" |> ignore
              run store "INSERT INTO comma_docs VALUES(1,'，'),(2,'︐'),(3,'﹐'),(4,'、'),(5,'︑'),(6,'﹅'),(7,'中文︐標點')" |> ignore
              for term in [ "，"; "︐"; "﹐" ] do
                  let sql = $"SELECT id FROM comma_docs WHERE MATCH(body) AGAINST('{term}' IN NATURAL LANGUAGE MODE) ORDER BY id"
                  Expect.equal (ids (run store sql)) [ "1"; "2"; "3"; "7" ] sql
              for term in [ "、"; "︑" ] do
                  let sql = $"SELECT id FROM comma_docs WHERE MATCH(body) AGAINST('{term}' IN NATURAL LANGUAGE MODE) ORDER BY id"
                  Expect.equal (ids (run store sql)) [ "4"; "5" ] sql

          testCase "legacy Unicode ngrams distinguish vertical punctuation"
          <| fun _ ->
              let store = create ()
              run store "CREATE TABLE legacy_commas(id INT PRIMARY KEY,body TEXT COLLATE utf8mb4_unicode_ci,FULLTEXT KEY ft(body) WITH PARSER ngram)" |> ignore
              run store "INSERT INTO legacy_commas VALUES(1,'中、文'),(2,'中︑文'),(3,'中﹑文'),(4,'中。文'),(5,'中︒文')" |> ignore
              let search term =
                  let sql = $"SELECT id FROM legacy_commas WHERE MATCH(body) AGAINST('{term}' IN NATURAL LANGUAGE MODE) ORDER BY id"
                  ids (run store sql)
              Expect.equal (search "中、") [ "1"; "3" ] "the small form retains the ordinary comma's weight"
              Expect.equal (search "中︑") [ "2" ] "the vertical form has a distinct UCA 4.0 weight"
              Expect.equal (search "中。") [ "4" ] "the ordinary period does not match its vertical form"
              Expect.equal (search "中︒") [ "5" ] "the vertical period keeps its implicit UCA 4.0 weight"

          testCase "legacy Unicode ngrams share fullwidth ASCII posting keys"
          <| fun _ ->
              let store = create ()
              for charset, collation in
                  [ "utf8mb4", "utf8mb4_unicode_520_ci"; "utf8mb3", "utf8mb3_unicode_ci" ] do
                  let table = charset + "_width_docs"
                  run store ($"CREATE TABLE {table}(id INT PRIMARY KEY,body TEXT,title TEXT,FULLTEXT KEY ft(body,title) WITH PARSER ngram) COLLATE={collation}") |> ignore
                  run store ($"INSERT INTO {table} VALUES (1,'0中文',''),(2,'','０中文'),(3,'a中文',''),(4,'á中文',''),(5,'','Ａ中文'),(6,'別の文字',''),(7,'_中文',''),(8,'','＿中文'),(9,'＠中',''),(10,'@中','')") |> ignore
                  for term, mode, expected in
                      [ "0中", "IN NATURAL LANGUAGE MODE", [ "1"; "2" ]
                        "\"０中文\"", "IN BOOLEAN MODE", [ "1"; "2" ]
                        "a中", "IN NATURAL LANGUAGE MODE", [ "4"; "5" ]
                        "a中", "IN BOOLEAN MODE", []
                        "Ａ中", "IN BOOLEAN MODE", [ "4"; "5" ]
                        "＿中", "IN NATURAL LANGUAGE MODE", [ "7"; "8" ]
                        "＠中", "IN NATURAL LANGUAGE MODE", [ "9" ]
                        "@中", "IN NATURAL LANGUAGE MODE", []
                        "＠中", "IN BOOLEAN MODE", [] ] do
                      let sql = $"SELECT id FROM {table} WHERE MATCH(body,title) AGAINST('{term}' {mode}) ORDER BY id"
                      Expect.equal (ids (run store sql)) expected sql

          testCase "short ngram wildcards can end inside a collation expansion"
          <| fun _ ->
              let store = create ()
              let session = Fsdb.Session.create 1 store
              for collation, latin, hangul in
                  [ "utf8mb4_0900_ai_ci", [ "1"; "2"; "3"; "14" ], [ "10"; "11" ]
                    "utf8mb4_unicode_520_ci", [ "1"; "2"; "3"; "14" ], []
                    "utf8mb4_unicode_ci", [ "3" ], []
                    "utf8mb4_bin", [], [] ] do
                  run store ($"CREATE TABLE docs(id INT PRIMARY KEY, body TEXT, FULLTEXT KEY ft(body) WITH PARSER ngram) COLLATE={collation}") |> ignore
                  run store "INSERT INTO docs VALUES (1,'æ中'),(2,'ǽ中'),(3,'Ａ中'),(4,'a中'),(5,'ß中'),(6,'ﬃ中'),(7,'㍿中'),(8,'㌔中'),(9,'⑩中'),(10,'한글'),(11,'하늘'),(12,'㈱中'),(13,'別の語'),(14,'æ日'),(15,'㋿中')" |> ignore
                  let search term =
                      run store ($"SELECT id FROM docs WHERE MATCH(body) AGAINST('{term}' IN BOOLEAN MODE) ORDER BY id") |> ids
                  let expanded id = if collation = "utf8mb4_bin" then [] else [ id ]
                  let verify state =
                      for term, expected in
                          [ "a*", latin; "ᄒ*", hangul; "株*", expanded "7"; "キ*", expanded "8"
                            "f*", expanded "6"; "1*", expanded "9"; "令*", []; "a中", [] ] do
                          Expect.equal (search term) expected $"{collation}, {state}, {term}"
                  verify "cached"
                  Fsdb.QueryHandler.handle session "SET GLOBAL innodb_optimize_fulltext_only=ON" |> ignore
                  Fsdb.QueryHandler.handle session "OPTIMIZE TABLE docs" |> ignore
                  verify "flushed"
                  run store "DROP TABLE docs" |> ignore

          testCase "Unicode 5.2 ngrams keep supplementary ideographic symbols distinct"
          <| fun _ ->
              let store = create ()
              configureNgramTokenSize 1 store
              run store "CREATE TABLE ideographic_symbols(id INT PRIMARY KEY,body TEXT COLLATE utf8mb4_unicode_520_ci,FULLTEXT KEY ft(body) WITH PARSER ngram)" |> ignore
              run store "INSERT INTO ideographic_symbols VALUES(1,'中𖿤文'),(2,'中𖿰文'),(3,'中𖿱文')" |> ignore
              let search term =
                  let sql = $"SELECT id FROM ideographic_symbols WHERE MATCH(body) AGAINST('{term}' IN NATURAL LANGUAGE MODE) ORDER BY id"
                  ids (run store sql)
              Expect.equal (search "𖿤") [ "1" ] "the assigned symbol retains its own implicit posting"
              Expect.equal (search "𖿰") [ "2" ] "the next symbol retains its own posting"
              Expect.equal (search "𖿱") [ "3" ] "adjacent symbols do not share a posting"

          testCase "Unicode 5.2 ngrams keep implicit enclosed alphanumerics distinct"
          <| fun _ ->
              let store = create ()
              run store "CREATE TABLE enclosed_520(id INT PRIMARY KEY,body TEXT COLLATE utf8mb4_unicode_520_ci,FULLTEXT KEY ft(body) WITH PARSER ngram)" |> ignore
              run store "INSERT INTO enclosed_520 VALUES(1,'中🄋文'),(2,'中🄌文'),(3,'中🄰文'),(4,'中🅰文')" |> ignore
              let search term =
                  let sql = $"SELECT id FROM enclosed_520 WHERE MATCH(body) AGAINST('{term}' IN NATURAL LANGUAGE MODE) ORDER BY id"
                  ids (run store sql)
              Expect.equal (search "中🄋") [ "1" ] "the first implicit weight finds only its own posting"
              Expect.equal (search "中🄌") [ "2" ] "adjacent implicit weights remain separate"
              Expect.equal (search "中🄰") [ "3" ] "implicit A does not collapse into another enclosed A"
              Expect.equal (search "中🅰") [ "4" ] "the other enclosed A has its own posting"

          testCase "legacy Unicode ngrams retain small comma token boundaries"
          <| fun _ ->
              let store = create ()
              run store "CREATE TABLE small_commas(id INT PRIMARY KEY,body TEXT COLLATE utf8mb4_unicode_ci,FULLTEXT KEY ft(body) WITH PARSER ngram)" |> ignore
              run store "INSERT INTO small_commas VALUES(1,'中,文'),(2,'中，文'),(3,'中﹐文')" |> ignore
              let search term =
                  let sql = $"SELECT id FROM small_commas WHERE MATCH(body) AGAINST('{term}' IN NATURAL LANGUAGE MODE) ORDER BY id"
                  ids (run store sql)
              Expect.equal (search "中,") [] "ASCII punctuation splits the ngram token"
              Expect.equal (search "中，") [ "2"; "3" ] "fullwidth and small comma tokens share a key"
              Expect.equal (search "中﹐") [ "2"; "3" ] "small comma finds both token forms"

          testCase "legacy Unicode ngrams keep implicit enclosed CJK forms distinct"
          <| fun _ ->
              let store = create ()
              run store "CREATE TABLE enclosed_docs(id INT PRIMARY KEY,body TEXT COLLATE utf8mb4_unicode_ci,FULLTEXT KEY ft(body) WITH PARSER ngram)" |> ignore
              run store "INSERT INTO enclosed_docs VALUES(1,'中㉆文'),(2,'中㊥文'),(3,'中㉊文'),(4,'中㉚文'),(5,'中㉋文'),(6,'中㊵文'),(7,'中㉌文'),(8,'中㊿文')" |> ignore
              let search term mode =
                  let sql = $"SELECT id FROM enclosed_docs WHERE MATCH(body) AGAINST('{term}' {mode}) ORDER BY id"
                  ids (run store sql)
              for mode in [ "IN NATURAL LANGUAGE MODE"; "WITH QUERY EXPANSION" ] do
                  for id, term in [ "1", "中㉆"; "2", "中㊥"; "3", "中㉊"; "4", "中㉚"
                                    "5", "中㉋"; "6", "中㊵"; "7", "中㉌"; "8", "中㊿" ] do
                      Expect.equal (search term mode) [ id ] (mode + " " + term)
              for id, term in [ "4", "中㉚"; "6", "中㊵"; "8", "中㊿" ] do
                  Expect.equal (search term "IN BOOLEAN MODE") [ id ] ("Boolean " + term)
              for term in [ "中㉆"; "中㊥"; "中㉊"; "中㉋"; "中㉌" ] do
                  Expect.equal (search term "IN BOOLEAN MODE") [] ("Boolean Unicode boundary " + term)

          testCase "legacy Unicode ngrams retain historical letterlike case distinctions"
          <| fun _ ->
              let store = create ()
              run store "CREATE TABLE symbol_docs(id INT PRIMARY KEY,body TEXT COLLATE utf8mb4_unicode_ci,FULLTEXT KEY ft(body) WITH PARSER ngram)" |> ignore
              run store "INSERT INTO symbol_docs VALUES(1,'中Ⅎ文'),(2,'中ⅎ文'),(3,'中Ↄ文'),(4,'中ↄ文')" |> ignore
              let search term mode =
                  let sql = $"SELECT id FROM symbol_docs WHERE MATCH(body) AGAINST('{term}' {mode}) ORDER BY id"
                  ids (run store sql)
              for id, term in [ "1", "中Ⅎ"; "2", "中ⅎ"; "3", "中Ↄ"; "4", "中ↄ" ] do
                  for mode in [ "IN NATURAL LANGUAGE MODE"; "IN BOOLEAN MODE" ] do
                      Expect.equal (search term mode) [ id ] (term + " keeps its own " + mode + " posting")

          testCase "legacy Unicode ngrams fold kana extensions and keep Bopomofo distinctions"
          <| fun _ ->
              let store = create ()
              run store "CREATE TABLE kana_ligatures(id INT PRIMARY KEY,body TEXT COLLATE utf8mb4_unicode_ci,FULLTEXT KEY ft(body) WITH PARSER ngram)" |> ignore
              run store "INSERT INTO kana_ligatures VALUES(1,'中ゟ文'),(2,'中ヿ文'),(3,'中より文'),(4,'中コト文'),(5,'中ㇰ文'),(6,'中ク文'),(7,'中ㄮ文'),(8,'中ㄜ文'),(9,'中ㆻ文'),(10,'中ㄍ文'),(11,'中ㆣ文')" |> ignore
              let search term mode =
                  let sql = $"SELECT id FROM kana_ligatures WHERE MATCH(body) AGAINST('{term}' {mode}) ORDER BY id"
                  ids (run store sql)
              for mode in [ "IN NATURAL LANGUAGE MODE"; "IN BOOLEAN MODE" ] do
                  Expect.equal (search "中ゟ" mode) [ "1" ] (mode + " ligature posting")
                  Expect.equal (search "中ヿ" mode) [ "2" ] (mode + " katakana ligature posting")
                  Expect.equal (search "中ㇰ" mode) [ "5"; "6" ] (mode + " small katakana folds")
                  Expect.equal (search "中ㄍ" mode) [ "10"; "11" ] (mode + " older velar forms remain equal")
              Expect.equal (search "中ㄮ" "IN NATURAL LANGUAGE MODE") [ "7" ] "Bopomofo extension stays distinct"
              Expect.equal (search "中ㆻ" "IN NATURAL LANGUAGE MODE") [ "9" ] "newer Bopomofo stays distinct"
              Expect.equal (search "中ㄮ" "IN BOOLEAN MODE") [] "historical Boolean word table excludes ㄮ"
              Expect.equal (search "中ㆻ" "IN BOOLEAN MODE") [] "historical Boolean word table excludes ㆻ"

          testCase "Unicode 520 ngrams keep Bopomofo extension postings distinct"
          <| fun _ ->
              let store = create ()
              run store "CREATE TABLE unicode520_bopomofo(id INT PRIMARY KEY,body TEXT COLLATE utf8mb4_unicode_520_ci,FULLTEXT KEY ft(body) WITH PARSER ngram)" |> ignore
              run store "INSERT INTO unicode520_bopomofo VALUES(1,'中ㄜ文'),(2,'中ㄮ文'),(3,'中ㄍ文'),(4,'中ㆣ文'),(5,'中ㆻ文')" |> ignore
              let search term mode =
                  let sql = $"SELECT id FROM unicode520_bopomofo WHERE MATCH(body) AGAINST('{term}' {mode}) ORDER BY id"
                  ids (run store sql)
              for mode in [ "IN NATURAL LANGUAGE MODE"; "IN BOOLEAN MODE" ] do
                  Expect.equal (search "中ㄜ" mode) [ "1" ] (mode + " preserves ㄜ")
                  Expect.equal (search "中ㄍ" mode) [ "3"; "4" ] (mode + " preserves the older velar class")
              Expect.equal (search "中ㄮ" "IN NATURAL LANGUAGE MODE") [ "2" ] "ㄮ has a distinct natural posting"
              Expect.equal (search "中ㆻ" "IN NATURAL LANGUAGE MODE") [ "5" ] "ㆻ has a distinct natural posting"

          testCase "Unicode 5.2 and 9.0 ngrams distinguish archaic WU scripts"
          <| fun _ ->
              for collation in [ "utf8mb4_unicode_520_ci"; "utf8mb4_0900_ai_ci"; "utf8mb4_0900_as_ci" ] do
                  let store = create ()
                  run store
                      ("CREATE TABLE archaic_wu_docs(id INT PRIMARY KEY,body TEXT COLLATE " + collation
                       + ",FULLTEXT KEY ft(body) WITH PARSER ngram)")
                  |> ignore
                  run store "INSERT INTO archaic_wu_docs VALUES(1,'中𛄟文'),(2,'中𛄢文')" |> ignore
                  let search term mode =
                      let sql = $"SELECT id FROM archaic_wu_docs WHERE MATCH(body) AGAINST('{term}' {mode}) ORDER BY id"
                      ids (run store sql)
                  for mode in [ "IN NATURAL LANGUAGE MODE"; "WITH QUERY EXPANSION" ] do
                      Expect.equal (search "中𛄟" mode) [ "1" ] (collation + " Hiragana WU")
                      Expect.equal (search "中𛄢" mode) [ "2" ] (collation + " Katakana WU")

          testCase "Unicode 5.2 and 9.0 ngrams distinguish Kana Extended-B small letters"
          <| fun _ ->
              for collation in [ "utf8mb4_unicode_520_ci"; "utf8mb4_0900_ai_ci" ] do
                  let store = create ()
                  run store
                      ("CREATE TABLE extended_kana_docs(id INT PRIMARY KEY,body TEXT COLLATE " + collation
                       + ",FULLTEXT KEY ft(body) WITH PARSER ngram)")
                  |> ignore
                  run store "INSERT INTO extended_kana_docs VALUES(1,'中𛄲文'),(2,'中𛅕文')" |> ignore
                  let search term mode =
                      let sql = $"SELECT id FROM extended_kana_docs WHERE MATCH(body) AGAINST('{term}' {mode}) ORDER BY id"
                      ids (run store sql)
                  for mode in [ "IN NATURAL LANGUAGE MODE"; "WITH QUERY EXPANSION" ] do
                      Expect.equal (search "中𛄲" mode) [ "1" ] (collation + " Hiragana small KO")
                      Expect.equal (search "中𛅕" mode) [ "2" ] (collation + " Katakana small KO")

          testCase "legacy Unicode ngrams keep later BMP ideographs distinct and share supplementary keys"
          <| fun _ ->
              let store = create ()
              run store "CREATE TABLE compatibility_docs(id INT PRIMARY KEY,body TEXT COLLATE utf8mb4_unicode_ci,FULLTEXT KEY ft(body) WITH PARSER ngram)" |> ignore
              run store "INSERT INTO compatibility_docs VALUES(1,'中郞文'),(2,'中郞文'),(3,'中並文'),(4,'中並文'),(5,'中丽文'),(6,'中丸文'),(7,'中𠀀文')" |> ignore
              let search term =
                  let sql = $"SELECT id FROM compatibility_docs WHERE MATCH(body) AGAINST('{term}' IN NATURAL LANGUAGE MODE) ORDER BY id"
                  ids (run store sql)
              Expect.equal (search "中郞") [ "1" ] "later BMP form keeps its implicit key"
              Expect.equal (search "中並") [ "3" ] "second BMP form stays distinct from its base"
              Expect.equal (search "中丽") [ "5"; "6"; "7" ] "supplementary forms share MySQL's fallback key"

          testCase "general Unicode ngrams share supplementary posting keys"
          <| fun _ ->
              let store = create ()
              run store "CREATE TABLE general_docs(id INT PRIMARY KEY,body TEXT COLLATE utf8mb4_general_ci,FULLTEXT KEY ft(body) WITH PARSER ngram)" |> ignore
              run store "INSERT INTO general_docs VALUES(1,'中𠮷文'),(2,'中🙂文'),(3,'中𠀀文'),(4,'中生文')" |> ignore
              let search term =
                  let sql = $"SELECT id FROM general_docs WHERE MATCH(body) AGAINST('{term}' IN NATURAL LANGUAGE MODE) ORDER BY id"
                  ids (run store sql)
              Expect.equal (search "中𠮷") [ "1"; "2"; "3" ] "supplementary query shares fallback postings"
              Expect.equal (search "中生") [ "4" ] "BMP Han remains a distinct posting"

          testCase "general Unicode single-character ngrams count compatibility ideographs separately"
          <| fun _ ->
              let store = create ()
              configureNgramTokenSize 1 store
              run store "CREATE TABLE compatibility_scores(id INT PRIMARY KEY,body TEXT COLLATE utf8mb4_general_ci,title TEXT COLLATE utf8mb4_general_ci,FULLTEXT KEY ft(body,title) WITH PARSER ngram)" |> ignore
              run store "INSERT INTO compatibility_scores VALUES(38,'神神社','神社')" |> ignore
              let score term mode =
                  match run store ($"SELECT id,MATCH(body,title) AGAINST('{term}' {mode}) FROM compatibility_scores") with
                  | ResultSet(_, [ [ Some "38"; Some value ] ]) -> float value
                  | other -> failtestf "expected one scored compatibility row, got %A" other
              for mode in [ "IN NATURAL LANGUAGE MODE"; "IN BOOLEAN MODE" ] do
                  let compatibility = score "神" mode
                  let unified = score "神" mode
                  Expect.isLessThan (abs (unified / compatibility - 2.0)) 0.00001 ("MySQL 8.4 " + mode)

          testCase "general Unicode square-unit ngrams retain their written symbols"
          <| fun _ ->
              let store = create ()
              run store "CREATE TABLE square_units(id INT PRIMARY KEY,body TEXT COLLATE utf8mb4_general_ci,FULLTEXT KEY ft(body) WITH PARSER ngram)" |> ignore
              run store "INSERT INTO square_units VALUES(1,'中㎞文'),(2,'中㏎文')" |> ignore
              let search term =
                  ids (run store ($"SELECT id FROM square_units WHERE MATCH(body) AGAINST('{term}' IN NATURAL LANGUAGE MODE) ORDER BY id"))
              Expect.equal (search "中㎞") [ "1" ] "square kilometer keeps its own posting"
              Expect.equal (search "中㏎") [ "2" ] "square uppercase kilometer keeps its own posting"

          testCase "general Unicode enclosed-number ngrams retain their written symbols"
          <| fun _ ->
              let store = create ()
              configureNgramTokenSize 1 store
              run store "CREATE TABLE enclosed_docs(id INT PRIMARY KEY,body TEXT COLLATE utf8mb4_general_ci,FULLTEXT KEY ft(body) WITH PARSER ngram)" |> ignore
              run store "INSERT INTO enclosed_docs VALUES(1,'中①文'),(2,'中⓵文'),(3,'中Ⓐ文'),(4,'中ⓐ文')" |> ignore
              let search term =
                  ids (run store ($"SELECT id FROM enclosed_docs WHERE MATCH(body) AGAINST('{term}' IN NATURAL LANGUAGE MODE) ORDER BY id"))
              Expect.equal (search "①") [ "1" ] "circled one keeps its own posting"
              Expect.equal (search "⓵") [ "2" ] "double-circled one keeps its own posting"
              Expect.equal (search "Ⓐ") [ "3"; "4" ] "circled letter case remains insensitive"

          testCase "general Unicode CJK symbol ngrams retain their written marks"
          <| fun _ ->
              let store = create ()
              configureNgramTokenSize 1 store
              run store "CREATE TABLE symbol_docs(id INT PRIMARY KEY,body TEXT COLLATE utf8mb4_general_ci,FULLTEXT KEY ft(body) WITH PARSER ngram)" |> ignore
              run store "INSERT INTO symbol_docs VALUES(1,'中〒文'),(2,'中〶文'),(3,'中〝文'),(4,'中〞文')" |> ignore
              let search term =
                  ids (run store ($"SELECT id FROM symbol_docs WHERE MATCH(body) AGAINST('{term}' IN NATURAL LANGUAGE MODE) ORDER BY id"))
              Expect.equal (search "〒") [ "1" ] "postal mark keeps its own posting"
              Expect.equal (search "〶") [ "2" ] "circled postal mark keeps its own posting"
              Expect.equal (search "〝") [ "3" ] "opening quote keeps its own posting"
              Expect.equal (search "〞") [ "4" ] "closing quote keeps its own posting"

          testCase "general Unicode letterlike ngrams retain distinct postings"
          <| fun _ ->
              let store = create ()
              configureNgramTokenSize 1 store
              run store "CREATE TABLE letterlike_docs(id INT PRIMARY KEY,body TEXT COLLATE utf8mb4_general_ci,FULLTEXT KEY ft(body) WITH PARSER ngram)" |> ignore
              run store "INSERT INTO letterlike_docs VALUES(1,'中℁文'),(2,'中⅍文'),(3,'中ℂ文'),(4,'中ℭ文'),(5,'中Ⅎ文'),(6,'中ⅎ文'),(7,'中Ↄ文'),(8,'中ↄ文'),(9,'中Ⅰ文'),(10,'中ⅰ文')" |> ignore
              let search term =
                  ids (run store ($"SELECT id FROM letterlike_docs WHERE MATCH(body) AGAINST('{term}' IN NATURAL LANGUAGE MODE) ORDER BY id"))
              Expect.equal (search "℁") [ "1" ] "care-of sign keeps its own posting"
              Expect.equal (search "⅍") [ "2" ] "aktieselskab sign keeps its own posting"
              Expect.equal (search "ℂ") [ "3" ] "double-struck C keeps its own posting"
              Expect.equal (search "ℭ") [ "4" ] "black-letter C keeps its own posting"
              Expect.equal (search "Ⅎ") [ "5" ] "turned capital F keeps its own posting"
              Expect.equal (search "ⅎ") [ "6" ] "turned small F keeps its own posting"
              Expect.equal (search "Ↄ") [ "7" ] "reversed capital C keeps its own posting"
              Expect.equal (search "ↄ") [ "8" ] "reversed small C keeps its own posting"
              Expect.equal (search "Ⅰ") [ "9"; "10" ] "Roman numeral case shares postings"

          testCase "general Unicode mathematical ngrams retain distinct postings"
          <| fun _ ->
              let store = create ()
              configureNgramTokenSize 1 store
              run store "CREATE TABLE operator_docs(id INT PRIMARY KEY,body TEXT COLLATE utf8mb4_general_ci,FULLTEXT KEY ft(body) WITH PARSER ngram)" |> ignore
              run store "INSERT INTO operator_docs VALUES(1,'中∃文'),(2,'中∄文'),(3,'中∈文'),(4,'中∉文'),(5,'中∣文'),(6,'中∤文')" |> ignore
              let search term =
                  ids (run store ($"SELECT id FROM operator_docs WHERE MATCH(body) AGAINST('{term}' IN NATURAL LANGUAGE MODE) ORDER BY id"))
              for term, expected in [ "∃", "1"; "∄", "2"; "∈", "3"; "∉", "4"; "∣", "5"; "∤", "6" ] do
                  Expect.equal (search term) [ expected ] (term + " keeps its own posting")

          testCase "general Unicode dingbat and supplemental ngrams retain distinct postings"
          <| fun _ ->
              let store = create ()
              configureNgramTokenSize 1 store
              run store "CREATE TABLE later_symbol_docs(id INT PRIMARY KEY,body TEXT COLLATE utf8mb4_general_ci,FULLTEXT KEY ft(body) WITH PARSER ngram)" |> ignore
              run store "INSERT INTO later_symbol_docs VALUES(1,'中❶文'),(2,'中➀文'),(3,'中➊文'),(4,'中⫝̸文'),(5,'中⫝文')" |> ignore
              let search term =
                  ids (run store ($"SELECT id FROM later_symbol_docs WHERE MATCH(body) AGAINST('{term}' IN NATURAL LANGUAGE MODE) ORDER BY id"))
              for term, expected in [ "❶", "1"; "➀", "2"; "➊", "3"; "⫝̸", "4"; "⫝", "5" ] do
                  Expect.equal (search term) [ expected ] (term + " keeps its own posting")

          testCase "Japanese kana-sensitive ngrams separate hiragana and katakana"
          <| fun _ ->
              let store = create ()
              configureNgramTokenSize 1 store
              run store "CREATE TABLE japanese_docs(id INT PRIMARY KEY,body TEXT COLLATE utf8mb4_ja_0900_as_cs_ks,FULLTEXT KEY ft(body) WITH PARSER ngram)" |> ignore
              run store "INSERT INTO japanese_docs VALUES(1,'こ'),(2,'コ'),(3,'カ'),(4,'ｶ')" |> ignore
              let search term =
                  ids (run store ($"SELECT id FROM japanese_docs WHERE MATCH(body) AGAINST('{term}' IN NATURAL LANGUAGE MODE) ORDER BY id"))
              Expect.equal (search "こ") [ "1" ] "hiragana posting remains separate"
              Expect.equal (search "コ") [ "2" ] "katakana posting remains separate"
              Expect.equal (search "カ") [ "3"; "4" ] "unvoiced width forms share a posting"
              run store "CREATE TABLE japanese_mixed_docs(id INT PRIMARY KEY,body TEXT COLLATE utf8mb4_ja_0900_as_cs_ks,FULLTEXT KEY ft(body) WITH PARSER ngram)" |> ignore
              run store "INSERT INTO japanese_mixed_docs VALUES(1,'がらす'),(2,'ガラス'),(3,'ｶﾞﾗｽ')" |> ignore
              Expect.equal
                  (ids (run store "SELECT id FROM japanese_mixed_docs WHERE MATCH(body) AGAINST('ｶﾞﾗｽ' IN NATURAL LANGUAGE MODE) ORDER BY id"))
                  [ "2"; "3" ]
                  "halfwidth query excludes decomposed hiragana"
              Expect.equal
                  (ids (run store "SELECT id FROM japanese_mixed_docs WHERE MATCH(body) AGAINST('ｶﾞﾗｽ' IN BOOLEAN MODE) ORDER BY id"))
                  [ "3" ]
                  "short Boolean tokens retain the native halfwidth boundary"
              run store "CREATE TABLE japanese_pair_docs(id INT PRIMARY KEY,body TEXT COLLATE utf8mb4_ja_0900_as_cs_ks,title TEXT COLLATE utf8mb4_ja_0900_as_cs_ks,FULLTEXT KEY ft(body,title) WITH PARSER ngram)" |> ignore
              run store "INSERT INTO japanese_pair_docs VALUES(1,'ｶﾞｯｺｳ',''),(2,'ガラス','がらす')" |> ignore
              Expect.equal
                  (ids (run store "SELECT id FROM japanese_pair_docs WHERE MATCH(body,title) AGAINST('ｶﾞｯｺｳ' IN NATURAL LANGUAGE MODE) ORDER BY id"))
                  [ "1" ]
                  "mixed-script columns do not gain a false halfwidth posting"

          testCase "Japanese three-level ngram prefixes use MySQL voicing boundaries"
          <| fun _ ->
              let store = create ()
              configureNgramTokenSize 2 store
              run store "CREATE TABLE kana_prefix(id INT PRIMARY KEY,body TEXT COLLATE utf8mb4_ja_0900_as_cs,FULLTEXT KEY ft(body) WITH PARSER ngram)" |> ignore
              run store "INSERT INTO kana_prefix VALUES (1,'かな'),(2,'がな'),(3,'がな'),(4,'ｶﾅ'),(5,'カナ'),(6,'かナ'),(7,'ｶﾞﾅ'),(8,'ガナ'),(9,'かた'),(10,'漢字'),(11,'東京'),(12,'カル')" |> ignore

              let search term =
                  ids (run store $"SELECT id FROM kana_prefix WHERE MATCH(body) AGAINST('{term}' IN BOOLEAN MODE) ORDER BY id")
              for term in [ "か*"; "カ*"; "ｶ*" ] do
                  Expect.equal (search term) ([1 .. 9] @ [12] |> List.map string) term
              for term in [ "が*"; "ガ*" ] do
                  Expect.equal (search term) [ "2"; "8" ] term
              Expect.equal (search "が*") [ "3" ] "the decomposed input retains its own token boundary"
              Expect.equal (search "かな") [ "1"; "4"; "5"; "6" ] "exact keys retain voicing distinctions"

              let session = Fsdb.Session.create 1 store
              Fsdb.QueryHandler.handle session "SET GLOBAL innodb_optimize_fulltext_only=ON" |> ignore
              Fsdb.QueryHandler.handle session "OPTIMIZE TABLE kana_prefix" |> ignore
              Expect.equal (search "が*") [ "3" ] "the flushed cursor starts at the decomposed posting"
              run store "INSERT INTO kana_prefix VALUES (13,'がた'),(14,'かた'),(15,'がた'),(16,'漢文')" |> ignore
              Expect.equal (search "が*") [ "3"; "13" ] "mixed cached and flushed postings"
              run store "DELETE FROM kana_prefix WHERE id IN (2,7,13)" |> ignore
              Expect.equal (search "が*") [ "3" ] "deleted postings leave the result"
              Fsdb.QueryHandler.handle session "OPTIMIZE TABLE kana_prefix" |> ignore
              Expect.equal (search "が*") [ "3"; "15" ] "optimize makes the later decomposed posting visible"

          testCase "Japanese kana-sensitive order and indexed range follow MySQL script and voicing levels"
          <| fun _ ->
              let store = create ()
              run store "CREATE TABLE japanese_order_docs(id INT PRIMARY KEY,body TEXT COLLATE utf8mb4_ja_0900_as_cs_ks,KEY ix_body(body(20)))" |> ignore
              run store "INSERT INTO japanese_order_docs VALUES(1,'ゝ文'),(2,'ヽ文'),(3,'ゞ文'),(4,'ヾ文'),(5,'あ文'),(6,'ア文')" |> ignore
              Expect.equal
                  (ids (run store "SELECT id FROM japanese_order_docs ORDER BY body,id"))
                  [ "1"; "2"; "3"; "4"; "5"; "6" ]
                  "pinned MySQL 8.4.11 kana order"
              Expect.equal
                  (ids (run store "SELECT id FROM japanese_order_docs FORCE INDEX(ix_body) WHERE body < 'ヽ文' ORDER BY id"))
                  [ "1" ]
                  "indexed range uses the same collation order"

          testCase "Japanese SQL collations distinguish tailored ideographs in indexed ranges"
          <| fun _ ->
              for collation in [ "utf8mb4_ja_0900_as_cs"; "utf8mb4_ja_0900_as_cs_ks" ] do
                  let store = create ()
                  run store $"CREATE TABLE japanese_keys(id INT PRIMARY KEY,s VARCHAR(20) COLLATE {collation},KEY ix(s))" |> ignore
                  run store "INSERT INTO japanese_keys VALUES (1,'神'),(2,'駅'),(3,'神'),(4,'丑')" |> ignore
                  Expect.equal
                      (ids (run store "SELECT id FROM japanese_keys FORCE INDEX(ix) WHERE s='神' ORDER BY id"))
                      [ "3" ] collation
                  Expect.equal
                      (ids (run store "SELECT id FROM japanese_keys FORCE INDEX(ix) WHERE s<'神' ORDER BY s,id"))
                      [ "4"; "2" ] collation
                  Expect.equal
                      (ids (run store "SELECT HEX(WEIGHT_STRING(s)) FROM japanese_keys WHERE id=1"))
                      [ "FB40F95E0000002000000002" ] collation
                  let markWeight = "1C0D1FBC000000200037002000370000000E00010021000E0002"
                  let expected = if collation.EndsWith("_ks") then markWeight + "000000020002" else markWeight
                  Expect.equal (ids (run store $"SELECT HEX(WEIGHT_STRING('ゝが' COLLATE {collation}))")) [ expected ] "the leading mark sees the final kana at later levels"
                  Expect.equal (ids (run store $"SELECT 'カ' COLLATE {collation} LIKE 'か'")) [ "1" ] "LIKE uses the three-level character comparison"

          testCase "Japanese kana-sensitive ngrams distinguish compatibility ideographs"
          <| fun _ ->
              let store = create ()
              configureNgramTokenSize 1 store
              run store "CREATE TABLE japanese_ideographs(id INT PRIMARY KEY,body TEXT COLLATE utf8mb4_ja_0900_as_cs_ks,FULLTEXT KEY ft(body) WITH PARSER ngram)" |> ignore
              run store "INSERT INTO japanese_ideographs VALUES(1,'神'),(2,'神')" |> ignore
              let search term mode =
                  ids (run store ($"SELECT id FROM japanese_ideographs WHERE MATCH(body) AGAINST('{term}' {mode}) ORDER BY id"))
              for mode in [ "IN NATURAL LANGUAGE MODE"; "IN BOOLEAN MODE" ] do
                  Expect.equal (search "神" mode) [ "1" ] (mode + " keeps the compatibility ideograph distinct")
                  Expect.equal (search "神" mode) [ "2" ] (mode + " keeps the unified ideograph distinct")
          testCase "general Unicode Glagolitic and Coptic ngrams retain distinct postings"
          <| fun _ ->
              let store = create ()
              configureNgramTokenSize 1 store
              run store "CREATE TABLE coptic_docs(id INT PRIMARY KEY,body TEXT COLLATE utf8mb4_general_ci,FULLTEXT KEY ft(body) WITH PARSER ngram)" |> ignore
              run store "INSERT INTO coptic_docs VALUES(1,'中Ⰰ文'),(2,'中ⰰ文'),(3,'中⳯文'),(4,'中⳰文')" |> ignore
              let search term =
                  ids (run store ($"SELECT id FROM coptic_docs WHERE MATCH(body) AGAINST('{term}' IN NATURAL LANGUAGE MODE) ORDER BY id"))
              for term, expected in [ "Ⰰ", "1"; "ⰰ", "2"; "⳯", "3"; "⳰", "4" ] do
                  Expect.equal (search term) [ expected ] (term + " keeps its own posting")

          testCase "general Unicode Bopomofo extension ngrams retain distinct postings"
          <| fun _ ->
              let store = create ()
              configureNgramTokenSize 1 store
              run store "CREATE TABLE bopomofo_docs(id INT PRIMARY KEY,body TEXT COLLATE utf8mb4_general_ci,FULLTEXT KEY ft(body) WITH PARSER ngram)" |> ignore
              run store "INSERT INTO bopomofo_docs VALUES(1,'中ㆣ文'),(2,'中ㆻ文'),(3,'中ㆤ文'),(4,'中ㆥ文')" |> ignore
              let search term =
                  ids (run store ($"SELECT id FROM bopomofo_docs WHERE MATCH(body) AGAINST('{term}' IN NATURAL LANGUAGE MODE) ORDER BY id"))
              for term, expected in [ "ㆣ", "1"; "ㆻ", "2"; "ㆤ", "3"; "ㆥ", "4" ] do
                  Expect.equal (search term) [ expected ] (term + " keeps its own posting")

          testCase "general Unicode Bopomofo base ngrams retain distinct postings"
          <| fun _ ->
              let store = create ()
              configureNgramTokenSize 1 store
              run store "CREATE TABLE bopomofo_base_docs(id INT PRIMARY KEY,body TEXT COLLATE utf8mb4_general_ci,FULLTEXT KEY ft(body) WITH PARSER ngram)" |> ignore
              run store "INSERT INTO bopomofo_base_docs VALUES(1,'中ㄜ文'),(2,'中ㄮ文')" |> ignore
              let search term =
                  ids (run store ($"SELECT id FROM bopomofo_base_docs WHERE MATCH(body) AGAINST('{term}' IN NATURAL LANGUAGE MODE) ORDER BY id"))
              Expect.equal (search "ㄜ") [ "1" ] "the older letter keeps its own posting"
              Expect.equal (search "ㄮ") [ "2" ] "the extended base letter keeps its own posting"

          testCase "general Unicode extended combining-mark ngrams retain distinct postings"
          <| fun _ ->
              let store = create ()
              configureNgramTokenSize 1 store
              run store "CREATE TABLE extended_mark_docs(id INT PRIMARY KEY,body TEXT COLLATE utf8mb4_general_ci,FULLTEXT KEY ft(body) WITH PARSER ngram)" |> ignore
              run store "INSERT INTO extended_mark_docs VALUES(1,'中᪰文'),(2,'中᪱文'),(3,'中᷀文'),(4,'中᷁文'),(5,'中⃐文'),(6,'中⃑文')" |> ignore
              let search term =
                  ids (run store ($"SELECT id FROM extended_mark_docs WHERE MATCH(body) AGAINST('{term}' IN NATURAL LANGUAGE MODE) ORDER BY id"))
              Expect.equal (search "᪰") [ "1" ] "the first mark keeps its own posting"
              Expect.equal (search "᪱") [ "2" ] "the next mark keeps its own posting"
              Expect.equal (search "᷀") [ "3" ] "a supplemental mark keeps its own posting"
              Expect.equal (search "᷁") [ "4" ] "the next supplemental mark keeps its own posting"
              Expect.equal (search "⃐") [ "5" ] "a symbol mark keeps its own posting"
              Expect.equal (search "⃑") [ "6" ] "the next symbol mark keeps its own posting"

          testCase "general Unicode variation-selector ngrams retain distinct postings"
          <| fun _ ->
              let store = create ()
              configureNgramTokenSize 1 store
              run store "CREATE TABLE variation_docs(id INT PRIMARY KEY,body TEXT COLLATE utf8mb4_general_ci,FULLTEXT KEY ft(body) WITH PARSER ngram)" |> ignore
              run store "INSERT INTO variation_docs VALUES(1,'中\uFE00文'),(2,'中\uFE01文'),(3,'中\uFE0E文'),(4,'中\uFE0F文')" |> ignore
              let search term =
                  ids (run store ($"SELECT id FROM variation_docs WHERE MATCH(body) AGAINST('{term}' IN NATURAL LANGUAGE MODE) ORDER BY id"))
              Expect.equal (search "\uFE00") [ "1" ] "the first selector keeps its own posting"
              Expect.equal (search "\uFE01") [ "2" ] "the next selector keeps its own posting"
              Expect.equal (search "\uFE0E") [ "3" ] "the penultimate selector keeps its own posting"
              Expect.equal (search "\uFE0F") [ "4" ] "the final selector keeps its own posting"

          testCase "ngram Boolean lexer uses MySQL's historical Unicode word characters"
          <| fun _ ->
              let store = create ()
              run store "CREATE TABLE unicode_words(id INT PRIMARY KEY,body TEXT,FULLTEXT KEY ft(body) WITH PARSER ngram)" |> ignore
              run store "INSERT INTO unicode_words VALUES(1,'中㉎文'),(2,'中①文'),(3,'中\u4DBC文'),(4,'中\u9FA6文')" |> ignore
              let search term mode =
                  let sql = $"SELECT id FROM unicode_words WHERE MATCH(body) AGAINST('{term}' {mode}) ORDER BY id"
                  ids (run store sql)
              Expect.equal (search "中㉎" "IN NATURAL LANGUAGE MODE") [ "1" ] "ngram postings retain newer numeric symbols"
              Expect.equal (search "中㉎" "IN BOOLEAN MODE") [] "Unicode 5 draft excludes U+324E from Boolean terms"
              Expect.equal (search "\"中㉎\"" "IN BOOLEAN MODE") [] "quoted Boolean terms use the same boundary"
              Expect.equal (search "中①" "IN BOOLEAN MODE") [ "2" ] "older circled digits remain Boolean terms"
              Expect.equal (search "中\u4DBC" "IN BOOLEAN MODE") [] "later-assigned ideographs are not Boolean terms"
              Expect.equal (search "中\u9FA6" "IN BOOLEAN MODE") [] "draft/final Unicode 5 exception is excluded"

          testCase "legacy Unicode ngrams share width-folded punctuation keys"
          <| fun _ ->
              let store = create ()
              run store "CREATE TABLE width_forms(id INT PRIMARY KEY,body TEXT COLLATE utf8mb4_unicode_ci,FULLTEXT KEY ft(body) WITH PARSER ngram)" |> ignore
              run store "INSERT INTO width_forms VALUES(1,'中︵文'),(2,'中﹙文'),(3,'中（文'),(4,'中﹡文'),(5,'中＊文')" |> ignore
              let search term =
                  let sql = $"SELECT id FROM width_forms WHERE MATCH(body) AGAINST('{term}' IN NATURAL LANGUAGE MODE) ORDER BY id"
                  ids (run store sql)
              Expect.equal (search "中︵") [ "1"; "2"; "3" ] "vertical, small, and fullwidth parentheses share a key"
              Expect.equal (search "中＊") [ "4"; "5" ] "small and fullwidth stars share a key"
              let booleanSearch term =
                  let sql = $"SELECT id FROM width_forms WHERE MATCH(body) AGAINST('{term}' IN BOOLEAN MODE) ORDER BY id"
                  ids (run store sql)
              Expect.equal (booleanSearch "中(") [] "an unclosed Boolean group rejects the query"
              Expect.equal (booleanSearch "中)") [] "a stray Boolean close rejects the query"

          testCase "legacy Unicode ngrams fold small kana and separate quote forms"
          <| fun _ ->
              let store = create ()
              run store "CREATE TABLE kana_quote_docs(id INT PRIMARY KEY,body TEXT COLLATE utf8mb4_unicode_ci,FULLTEXT KEY ft(body) WITH PARSER ngram)" |> ignore
              run store "INSERT INTO kana_quote_docs VALUES(1,'中＂文'),(2,'中〝文'),(3,'中〞文'),(4,'中〟文'),(5,'中ｧ文'),(6,'中ｱ文'),(7,'中ァ文'),(8,'中ア文'),(9,'中‘文'),(10,'中’文'),(11,'中‚文'),(12,'中‛文'),(13,'中“文'),(14,'中”文'),(15,'中„文'),(16,'中‟文')" |> ignore
              let search term =
                  let sql = $"SELECT id FROM kana_quote_docs WHERE MATCH(body) AGAINST('{term}' IN NATURAL LANGUAGE MODE) ORDER BY id"
                  ids (run store sql)
              Expect.equal (search "中＂") [ "1" ] "the fullwidth quote stays separate from three CJK quotes"
              Expect.equal (search "中〝") [ "2" ] "the opening CJK quote keeps its own posting"
              Expect.equal (search "中〞") [ "3" ] "the closing CJK quote keeps its own posting"
              Expect.equal (search "中〟") [ "4" ] "the low CJK quote keeps its own posting"
              Expect.equal (search "中ｧ") [ "5"; "6"; "7"; "8" ] "small and regular kana share a posting"
              Expect.equal (search "中ア") [ "5"; "6"; "7"; "8" ] "fullwidth kana finds the same corpus"
              for id, quote in List.zip [ 9..16 ] [ "‘"; "’"; "‚"; "‛"; "“"; "”"; "„"; "‟" ] do
                  Expect.equal (search ("中" + quote)) [ string id ] "each curly quote keeps its own posting"

          testCase "single-character ngram scores count repeated query tokens"
          <| fun _ ->
              let store = create ()
              configureNgramTokenSize 1 store
              run store "CREATE TABLE ngram_scores(id INT PRIMARY KEY,body TEXT,FULLTEXT KEY ft(body) WITH PARSER ngram)" |> ignore
              run store "INSERT INTO ngram_scores VALUES(1,'生日快乐'),(2,'日本語'),(3,'生日 日本語'),(4,'中文')" |> ignore

              let check term mode expected =
                  match run store ($"SELECT id,MATCH(body) AGAINST('{term}' {mode}) FROM ngram_scores ORDER BY id") with
                  | ResultSet(_, rows) ->
                      for id, score in expected do
                          let actual = rows |> List.find (fun row -> row.[0] = Some(string id))
                          let actualScore = actual.[1] |> Option.defaultWith (fun () -> failtestf "missing score for row %d" id)
                          Expect.isLessThan (abs (float actualScore - score)) 0.00001 $"MySQL 8.4 ngram score for row {id}"
                  | other -> failtestf "expected ngram scores, got %A" other

              check "生日 日本語" "IN NATURAL LANGUAGE MODE" [ 1, 0.1216271892; 2, 0.2122462392; 3, 0.3338734508 ]
              check "生日 日本語" "IN BOOLEAN MODE" [ 1, 0.1216271892; 2, 0.2122462392; 3, 0.3338734508 ]
              check "+生日 -日本語" "IN BOOLEAN MODE" [ 1, 0.1216271892 ]
              check "生日 日本語" "WITH QUERY EXPANSION" [ 1, 0.8465796709; 2, 0.2122462392; 3, 0.3338734508 ]

          testCase "ngram phrases retain stopped positions and split quoted words"
          <| fun _ ->
              let store = create ()
              run store "CREATE TABLE ngram_boundaries(id INT PRIMARY KEY, body TEXT, FULLTEXT KEY ft(body) WITH PARSER ngram)" |> ignore
              run store "INSERT INTO ngram_boundaries VALUES(1,'cdabef'),(2,'cd ab ef'),(3,'cdef'),(4,'cd xx ef'),(5,'cdaef'),(6,'ab生日'),(7,'生日ab快乐'),(8,'生日xx快乐'),(9,'生日 快乐'),(10,'生日　快乐'),(11,'生日，快乐'),(12,'生😀日'),(13,'𠮷野家'),(14,'b,c'),(15,'b_c'),(16,'b''c'),(17,'b-c'),(18,'b.c'),(19,'bc'),(20,'áb'),(21,'生日a快乐'),(22,'生日abc快乐')" |> ignore
              for sql, expected in
                  [
                    "SELECT id FROM ngram_boundaries WHERE MATCH(body) AGAINST('cdabef' IN NATURAL LANGUAGE MODE) ORDER BY id", [ "1"; "2"; "3"; "4"; "5"; "20" ]
                    "SELECT id FROM ngram_boundaries WHERE MATCH(body) AGAINST('\"cdabef\"' IN NATURAL LANGUAGE MODE) ORDER BY id", [ "1"; "2"; "3"; "4"; "5"; "20" ]
                    "SELECT id FROM ngram_boundaries WHERE MATCH(body) AGAINST('cdabef' IN BOOLEAN MODE) ORDER BY id", [ "1" ]
                    "SELECT id FROM ngram_boundaries WHERE MATCH(body) AGAINST('\"cdabef\"' IN BOOLEAN MODE) ORDER BY id", [ "1" ]
                    "SELECT id FROM ngram_boundaries WHERE MATCH(body) AGAINST('\"cd ef\"' IN BOOLEAN MODE) ORDER BY id", [  ]
                    "SELECT id FROM ngram_boundaries WHERE MATCH(body) AGAINST('cdef' IN BOOLEAN MODE) ORDER BY id", [ "3" ]
                    "SELECT id FROM ngram_boundaries WHERE MATCH(body) AGAINST('生日a快乐' IN BOOLEAN MODE) ORDER BY id", [ "21" ]
                    "SELECT id FROM ngram_boundaries WHERE MATCH(body) AGAINST('\"生日 快乐\"' IN BOOLEAN MODE) ORDER BY id", [ "9" ]
                    "SELECT id FROM ngram_boundaries WHERE MATCH(body) AGAINST('\"生日，快乐\"' IN BOOLEAN MODE) ORDER BY id", [ "9" ]
                    "SELECT id FROM ngram_boundaries WHERE MATCH(body) AGAINST('\"生日 快乐\" @2' IN BOOLEAN MODE) ORDER BY id", [ "9" ]
                    "SELECT id FROM ngram_boundaries WHERE MATCH(body) AGAINST('\"生日 快乐\" @3' IN BOOLEAN MODE) ORDER BY id", [ "9" ]
                    "SELECT id FROM ngram_boundaries WHERE MATCH(body) AGAINST('+\"生日 快乐\"' IN BOOLEAN MODE) ORDER BY id", [ "9" ]
                  ] do
                  Expect.equal (ids (run store sql)) expected sql

          testCase "ngram quoted phrases retain explicit short words"
          <| fun _ ->
              let store = create ()
              run store "CREATE TABLE docs(id INT PRIMARY KEY, body TEXT, FULLTEXT KEY ft(body) WITH PARSER ngram)" |> ignore
              run store "INSERT INTO docs VALUES(1,'生日 快乐'),(2,'生日 生 快乐'),(3,'生日 x 快乐'),(4,'生日 a 快乐')" |> ignore
              for term, expected in
                  [ "\"生日 快乐\"", [ "1"; "2"; "3"; "4" ]
                    "\"生 生日\"", []
                    "\"生日 生\"", []
                    "\"生日 生 快乐\"", []
                    "\"生日 x 快乐\"", []
                    "\"a 生日\"", [ "1"; "2"; "3"; "4" ] ] do
                  let sql = sprintf "SELECT id FROM docs WHERE MATCH(body) AGAINST('%s' IN BOOLEAN MODE) ORDER BY id" term
                  Expect.equal (ids (run store sql)) expected sql

          testCase "ngram quoted phrases leave terms after an at sign searchable"
          <| fun _ ->
              let store = create ()
              for statement in
                  [ "CREATE TABLE docs(id INT PRIMARY KEY, body TEXT, FULLTEXT(body) WITH PARSER ngram) COLLATE utf8mb4_0900_ai_ci"
                    "INSERT INTO docs VALUES (1,'東京駅'),(2,'東京'),(3,'2東京'),(4,'22'),(5,'北京'),(6,'東京駅 22'),(7,'東京駅 北京'),(8,'0東京'),(9,'２０東京')" ] do
                  TestSupport.Sql.expectOk (run store statement) statement

              let search query =
                  let score = $"MATCH(body) AGAINST('{query}' IN BOOLEAN MODE)"
                  run store $"SELECT id, ROUND({score},6) AS score FROM docs WHERE {score} ORDER BY id"

              for query, control, expectedIds in
                  [ "\"東京駅\" @2東京", "\"東京駅\" 2東京", [ "1"; "3"; "6"; "7" ]
                    "\"東京駅\"@22", "\"東京駅\" 22", [ "1"; "4"; "6"; "7" ]
                    "\"東京駅\" @２０東京", "\"東京駅\" 20東京", [ "1"; "6"; "7"; "9" ]
                    "+\"東京駅\" @22", "+\"東京駅\" 22", [ "1"; "6"; "7" ]
                    "(\"東京駅\"@22 -北京)", "(\"東京駅\" 22 -北京)", [ "1"; "4"; "6" ] ] do
                  let actual = search query
                  Expect.equal (ids actual) expectedIds query
                  Expect.equal actual (search control) $"the at sign preserves term relevance in {query}"

              match search "\"東京駅\" @２０東京" with
              | ResultSet(_, rows) ->
                  Expect.equal (List.last rows) [ Some "9"; Some "1.374085" ] "fullwidth ０東 shares the ASCII 0東 frequency"
              | other -> failtestf "expected phrase scores, got %A" other

              for query, expectedScore in
                  [ "\"東京駅\" @8東京", "0.239557"
                    "\"東京駅\" @東京8", "0.264465"
                    "\"東京駅\" @東京8東京", "0.264465"
                    "\"東京駅\" @8東京駅", "0.239557" ] do
                  match search query with
                  | ResultSet(_, [ [ Some "1"; Some score ]; [ Some "6"; _ ]; [ Some "7"; _ ] ]) ->
                      Expect.equal score expectedScore $"postings after the missing gram do not affect {query}"
                  | other -> failtestf "expected phrase rows 1, 6, and 7, got %A" other

          testCase "fulltext exact phrases stay within indexed columns"
          <| fun _ ->
              for parser, first, second in [ " WITH PARSER ngram", "生日", "快乐"; "", "mysql", "security" ] do
                  let store = create ()
                  run store ("CREATE TABLE docs(id INT PRIMARY KEY,a TEXT,b TEXT,FULLTEXT(a,b)" + parser + ")") |> ignore
                  run store (sprintf "INSERT INTO docs VALUES(1,'%s','%s'),(2,'%s %s',''),(3,'%s%s',NULL),(5,'other','%s %s')" first second first second first second first second) |> ignore
                  let phrase = sprintf "\"%s %s\"" first second
                  let query suffix = sprintf "SELECT id FROM docs WHERE MATCH(a,b) AGAINST('%s%s' IN BOOLEAN MODE) ORDER BY id" phrase suffix
                  Expect.equal (ids (run store (query ""))) [ "2"; "5" ] "exact phrase respects fields"
                  if parser = "" then
                      Expect.equal (ids (run store (query " @100"))) [ "1"; "2"; "5" ] "word proximity can cross fields"

          testCase "natural-language phrases preserve words and column boundaries"
          <| fun _ ->
              let store = create ()
              run store "CREATE TABLE docs(id INT PRIMARY KEY,a TEXT,b TEXT,FULLTEXT(a,b))" |> ignore
              run store "INSERT INTO docs VALUES(1,'mysql','security'),(2,'mysql security',''),(3,'mysqlsecurity',NULL),(4,'my','sql'),(5,'sql','mysql security'),(6,'mysql extra security',''),(7,'security mysql',''),(8,'database',''),(9,'mysql the security',''),(10,'mysql x security','')" |> ignore
              for term, natural, expanded in
                  [ "\"mysql security\"", [ "2"; "5" ], [ "2"; "4"; "5" ]
                    "\"mysql security\" database", [ "2"; "5"; "8" ], [ "2"; "4"; "5"; "8" ]
                    "\"mysql security\" \"security mysql\"", [ "2"; "5"; "7" ], [ "2"; "4"; "5"; "7" ]
                    "\"mysql the security\"", [ "9" ], [ "9" ]
                    "\"mysql x security\"", [ "10" ], [ "10" ]
                    "\"mysql mysql\"", [], [] ] do
                  for mode, expected in [ "IN NATURAL LANGUAGE MODE", natural; "WITH QUERY EXPANSION", expanded ] do
                      let sql = sprintf "SELECT id FROM docs WHERE MATCH(a,b) AGAINST('%s' %s) ORDER BY id" term mode
                      Expect.equal (ids (run store sql)) expected sql

              for term, row, expected in
                  [ "\"mysql security\"", 2, 0.04798923433
                    "\"mysql security\" mysql", 1, 0.02135340311
                    "\"mysql security\" mysql", 2, 0.04534801841
                    "mysql mysql", 1, 0.02135340311
                    "\"mysql security\" \"mysql security\"", 2, 0.04270680621 ] do
                  let sql = sprintf "SELECT MATCH(a,b) AGAINST('%s') FROM docs WHERE id=%d" term row
                  match run store sql with
                  | ResultSet(_, [ [ Some score ] ]) ->
                      Expect.isTrue (abs (float score - expected) < 0.000001) sql
                  | other -> failtestf "expected phrase relevance, got %A" other

          testCase "ngram indexes maintain postings through DDL and rollback"
          <| fun _ ->
              for definition in
                  [ [ "CREATE TABLE docs(id INT PRIMARY KEY, body TEXT, FULLTEXT KEY ft(body) WITH PARSER ngram)" ]
                    [ "CREATE TABLE docs(id INT PRIMARY KEY, body TEXT)"
                      "CREATE FULLTEXT INDEX ft ON docs(body) WITH PARSER ngram" ]
                    [ "CREATE TABLE docs(id INT PRIMARY KEY, body TEXT)"
                      "ALTER TABLE docs ADD FULLTEXT KEY ft(body) WITH PARSER ngram" ] ] do
                  let mutable session = Fsdb.Session.create 1 (create ())
                  let execute sql =
                      let next, result = Fsdb.QueryHandler.handle session sql
                      session <- next
                      result
                  for ddl in definition do Expect.equal (execute ddl) (Affected 0UL) ddl
                  Expect.equal (execute "INSERT INTO docs VALUES(1,'生日快乐'),(2,'生日')") (Affected 2UL) "insert"
                  Expect.equal (execute "UPDATE docs SET body='中文检索' WHERE id=1") (Affected 1UL) "update"
                  Expect.equal (execute "DELETE FROM docs WHERE id=2") (Affected 1UL) "delete"
                  Expect.equal (execute "INSERT INTO docs VALUES(3,'生日')") (Affected 1UL) "insert after removal"
                  for sql in [ "START TRANSACTION"; "UPDATE docs SET body='中文' WHERE id=3"; "ROLLBACK" ] do
                      execute sql |> ignore
                  let query = "SELECT id FROM docs WHERE MATCH(body) AGAINST('生日') ORDER BY id"
                  Expect.equal (ids (execute query)) [ "3" ] "rollback preserves postings"
                  Expect.equal (execute "CREATE TABLE copied LIKE docs") (Affected 0UL) "copy definition"
                  Expect.equal (execute "INSERT INTO copied SELECT * FROM docs") (Affected 2UL) "copy rows"
                  Expect.equal (ids (execute (query.Replace("docs", "copied")))) [ "3" ] "copied parser"
                  match execute "SHOW CREATE TABLE docs" with
                  | ResultSet(_, [ [ _; Some ddl ] ]) ->
                      Expect.stringContains ddl "/*!50100 WITH PARSER `ngram` */" "parser survives introspection"
                  | other -> failtestf "expected table DDL, got %A" other
                  Expect.equal
                      (execute "CREATE FULLTEXT INDEX missing ON docs(body) WITH PARSER missing_parser")
                      (Err(1128, "Function 'missing_parser' is not defined"))
                      "unknown parser"
                  Expect.equal
                      (execute "CREATE FULLTEXT INDEX mecab ON docs(body) WITH PARSER mecab")
                      (Err(1128, "Function 'mecab' is not defined"))
                      "MeCab is unavailable on the pinned MySQL build"
                  match execute "CREATE INDEX ordinary ON docs(body(10)) WITH PARSER ngram" with
                  | Err(1064, _) -> ()
                  | other -> failtestf "expected non-fulltext syntax rejection, got %A" other

          testCase "natural fulltext predicates permit aggregate queries without explicit grouping"
          <| fun _ ->
              let connection = Fsdb.Db.create () |> Fsdb.Db.connect
              connection.Query "CREATE TABLE docs(id INT PRIMARY KEY,body TEXT,FULLTEXT ft(body))" |> ignore
              connection.Query "INSERT INTO docs VALUES(1,'database concurrency'),(2,'storage transactions')" |> ignore
              for sql, expected in
                  [ "SELECT COUNT(*) AS n FROM docs WHERE MATCH(body) AGAINST('database')", "1"
                    "SELECT SUM(id)+COUNT(*) AS n FROM docs WHERE MATCH(body) AGAINST('database')", "2"
                    "SELECT 1 AS n FROM docs WHERE MATCH(body) AGAINST('database') HAVING COUNT(*)>0", "1"
                    "SELECT COUNT(*) AS n FROM docs WHERE MATCH(body) AGAINST('absent')", "0"
                    "SELECT COUNT(*) AS n FROM docs WHERE MATCH(body) AGAINST('database') LIMIT 1", "1"
                    "SELECT SUM(COUNT(*)) OVER() AS n FROM docs WHERE MATCH(body) AGAINST('database')", "1" ] do
                  Expect.equal (connection.Query sql) (ResultSet([ "n" ], [ [ Some expected ] ])) sql

          testCase "natural-language WHERE keeps matching rows and orders by relevance implicitly"
          <| fun _ ->
              let store = setup ()

              // Oracle: 'MySQL Security' matches all six (mysql's epsilon),
              // the security article first.
              Expect.equal
                  (ids (run store "SELECT id FROM articles WHERE MATCH (title,body) AGAINST ('MySQL Security')"))
                  [ "6"; "1"; "2"; "3"; "4"; "5" ]
                  "relevance-descending, ties in row order"

              // 'database': only the two documents containing it.
              Expect.equal
                  (ids (run store "SELECT id FROM articles WHERE MATCH (title,body) AGAINST ('database' IN NATURAL LANGUAGE MODE) ORDER BY id"))
                  [ "1"; "5" ]
                  "an explicit ORDER BY wins over the implicit one"

          testCase "the relevance score projects, dedupes with the WHERE copy, and labels like MySQL"
          <| fun _ ->
              let store = setup ()

              match run store "SELECT id, MATCH (title,body) AGAINST ('Tutorial') AS score FROM articles WHERE id = 1" with
              | ResultSet([ _; "score" ], [ [ Some "1"; Some s ] ]) ->
                  Expect.isTrue (abs (float s - 0.22764469683170319) < 1e-6) "the oracle's TF×IDF² value"
              | other -> failtestf "expected the scored row, got %A" other

              match run store "SELECT MATCH (title,body) AGAINST ('Tutorial') FROM articles WHERE id = 2" with
              | ResultSet([ label ], [ [ Some "0" ] ]) ->
                  Expect.equal label "MATCH (title,body) AGAINST ('Tutorial')" "original expression header"
              | other -> failtestf "expected the zero score, got %A" other

          testCase "SELECT * never leaks the synthetic score column"
          <| fun _ ->
              let store = setup ()

              match run store "SELECT * FROM articles WHERE MATCH (title,body) AGAINST ('database')" with
              | ResultSet(cols, _) -> Expect.equal cols [ "id"; "title"; "body" ] "only real columns"
              | other -> failtestf "expected a resultset, got %A" other

          testCase "boolean mode filters without implicit ordering"
          <| fun _ ->
              let store = setup ()

              Expect.equal
                  (ids (run store "SELECT id FROM articles WHERE MATCH (title,body) AGAINST ('+MySQL -YourSQL' IN BOOLEAN MODE)"))
                  [ "1"; "2"; "3"; "4"; "6" ]
                  "the YourSQL row excluded, row order preserved"

              Expect.equal
                  (ids (run store "SELECT id FROM articles WHERE MATCH (title,body) AGAINST ('\"database comparison\"' IN BOOLEAN MODE)"))
                  [ "5" ]
                  "phrase search"

          testCase "boolean proximity uses strict unordered windows"
          <| fun _ ->
              let store = create ()

              [ "CREATE TABLE docs (id INT PRIMARY KEY, body TEXT, FULLTEXT(body))"
                "INSERT INTO docs VALUES
                 (1, 'database concurrency'),
                 (2, 'database x concurrency'),
                 (3, 'database x y concurrency'),
                 (4, 'concurrency x database')" ]
              |> List.iter (run store >> ignore)

              Expect.equal
                  (ids (run store "SELECT id FROM docs WHERE MATCH(body) AGAINST ('\"database concurrency\" @1' IN BOOLEAN MODE) ORDER BY id"))
                  []
                  "a distance of one excludes adjacent distinct words"

              Expect.equal
                  (ids (run store "SELECT id FROM docs WHERE MATCH(body) AGAINST ('\"database concurrency\" @2' IN BOOLEAN MODE) ORDER BY id"))
                  [ "1" ]
                  "adjacent words span one position"

              Expect.equal
                  (ids (run store "SELECT id FROM docs WHERE MATCH(body) AGAINST ('\"database concurrency\" @3' IN BOOLEAN MODE) ORDER BY id"))
                  [ "1"; "2"; "4" ]
                  "proximity ignores word order"

          testCase "query expansion reaches documents sharing seed terms"
          <| fun _ ->
              let store = setup ()

              let rows =
                  ids (run store "SELECT id FROM articles WHERE MATCH (title,body) AGAINST ('database' WITH QUERY EXPANSION)")

              Expect.equal rows.Length 6 "expansion pulls in every article (oracle-verified)"
              Expect.equal (List.item 0 rows) "1" "direct match ranks first"
              Expect.equal (List.item 1 rows) "5" "other direct match second"

          testCase "a reversed column list matches the index; a subset is 1191"
          <| fun _ ->
              let store = setup ()

              Expect.equal
                  (ids (run store "SELECT id FROM articles WHERE MATCH (body,title) AGAINST ('database') ORDER BY id"))
                  [ "1"; "5" ]
                  "order-insensitive column list"

              match run store "SELECT id FROM articles WHERE MATCH (title) AGAINST ('database')" with
              | Err(1191, _) -> ()
              | other -> failtestf "expected 1191, got %A" other

          testCase "a non-constant AGAINST argument is 1210"
          <| fun _ ->
              let store = setup ()

              match run store "SELECT id FROM articles WHERE MATCH (title,body) AGAINST (title)" with
              | Err(1210, _) -> ()
              | other -> failtestf "expected 1210, got %A" other

          testCase "FULLTEXT matching follows the indexed column collation"
          <| fun _ ->
              let store = create ()

              [ "CREATE TABLE ft_ai (id INT, body VARCHAR(100) COLLATE utf8mb4_0900_ai_ci, FULLTEXT(body))"
                "CREATE TABLE ft_as (id INT, body VARCHAR(100) COLLATE utf8mb4_0900_as_ci, FULLTEXT(body))"
                "CREATE TABLE ft_bin (id INT, body VARCHAR(100) COLLATE utf8mb4_bin, FULLTEXT(body))"
                "INSERT INTO ft_ai VALUES (1, 'résumé'), (2, 'Resume'), (3, 'CAFÉ')"
                "INSERT INTO ft_as VALUES (1, 'résumé'), (2, 'Resume'), (3, 'CAFÉ')"
                "INSERT INTO ft_bin VALUES (1, 'résumé'), (2, 'Resume'), (3, 'CAFÉ')" ]
              |> List.iter (run store >> ignore)

              Expect.equal
                  (ids (run store "SELECT id FROM ft_ai WHERE MATCH(body) AGAINST('resume') ORDER BY id"))
                  [ "1"; "2" ]
                  "ai_ci folds accents"

              Expect.equal
                  (ids (run store "SELECT id FROM ft_ai WHERE MATCH(body) AGAINST('cafe')"))
                  [ "3" ]
                  "ai_ci folds accents and case"

              Expect.equal
                  (ids (run store "SELECT id FROM ft_as WHERE MATCH(body) AGAINST('resume')"))
                  [ "2" ]
                  "as_ci preserves accents"

              Expect.equal
                  (ids (run store "SELECT id FROM ft_as WHERE MATCH(body) AGAINST('cafe')"))
                  []
                  "as_ci rejects accent differences"

              Expect.equal
                  (ids (run store "SELECT id FROM ft_bin WHERE MATCH(body) AGAINST('Resume')"))
                  [ "2" ]
                  "binary exact match"

              Expect.equal
                  (ids (run store "SELECT id FROM ft_bin WHERE MATCH(body) AGAINST('resume')"))
                  []
                  "binary preserves case"

              match
                  run
                      store
                      "CREATE TABLE mixed_ft (a VARCHAR(100) COLLATE utf8mb4_0900_ai_ci, b VARCHAR(100) COLLATE utf8mb4_bin, FULLTEXT(a,b))"
              with
              | Err(1283, "Column 'b' cannot be part of FULLTEXT index") -> ()
              | other -> failtestf "expected mixed-collation FULLTEXT rejection, got %A" other

              run
                  store
                  "CREATE TABLE mixed_ft_alter (a VARCHAR(100) COLLATE utf8mb4_0900_ai_ci, b VARCHAR(100) COLLATE utf8mb4_0900_as_ci)"
              |> ignore

              match run store "ALTER TABLE mixed_ft_alter ADD FULLTEXT(a,b)" with
              | Err(1283, "Column 'b' cannot be part of FULLTEXT index") -> ()
              | other -> failtestf "expected mixed-collation ALTER rejection, got %A" other

          testCase "FULLTEXT over a non-text column is 1283, at CREATE and at ALTER"
          <| fun _ ->
              let store = setup ()

              match run store "CREATE TABLE bad (n INT, FULLTEXT (n))" with
              | Err(1283, msg) -> Expect.stringContains msg "cannot be part of FULLTEXT index" "MySQL's message"
              | other -> failtestf "expected 1283, got %A" other

              match run store "ALTER TABLE articles ADD FULLTEXT KEY ft_id (id)" with
              | Err(1283, _) -> ()
              | other -> failtestf "expected 1283 on ALTER, got %A" other

          testCase "CREATE FULLTEXT INDEX works and introspection reports FULLTEXT"
          <| fun _ ->
              let store = setup ()

              match run store "CREATE FULLTEXT INDEX ft_title ON articles (title) INVISIBLE" with
              | Affected 0UL -> ()
              | other -> failtestf "expected OK, got %A" other

              match run store "SELECT id FROM articles WHERE MATCH (title) AGAINST ('tutorial')" with
              | Err(1191, _) -> ()
              | other -> failtestf "expected the invisible FULLTEXT index to stay out of the plan, got %A" other

              Expect.equal
                  (run store "ALTER TABLE articles ALTER INDEX ft_title VISIBLE")
                  (Affected 0UL)
                  "the FULLTEXT index becomes visible"

              Expect.equal
                  (ids (run store "SELECT id FROM articles WHERE MATCH (title) AGAINST ('tutorial') ORDER BY id"))
                  [ "1" ]
                  "the single-column index now serves MATCH (title)"

              match run store "SELECT index_name, index_type, collation FROM information_schema.statistics WHERE table_name = 'articles' AND index_name = 'ft_title'" with
              | ResultSet(_, [ [ Some "ft_title"; Some "FULLTEXT"; None ] ]) -> ()
              | other -> failtestf "expected the FULLTEXT statistics row, got %A" other

          testCase "FULLTEXT postings follow inserts, updates, deletes, upserts, and replacements"
          <| fun _ ->
              let store = create ()

              [ "CREATE TABLE docs (id INT PRIMARY KEY, body TEXT, FULLTEXT(body))"
                "INSERT INTO docs VALUES (1, 'alpha original'), (2, 'beta original')"
                "UPDATE docs SET body = 'gamma revised' WHERE id = 1"
                "DELETE FROM docs WHERE id = 2"
                "INSERT INTO docs VALUES (1, 'delta upserted') ON DUPLICATE KEY UPDATE body = VALUES(body)"
                "REPLACE INTO docs VALUES (1, 'epsilon replaced')"
                "INSERT INTO docs VALUES (3, 'zeta inserted')" ]
              |> List.iter (run store >> ignore)

              let matching term =
                  ids (run store (sprintf "SELECT id FROM docs WHERE MATCH(body) AGAINST('%s') ORDER BY id" term))

              for removed in [ "alpha"; "beta"; "gamma"; "delta" ] do
                  Expect.isEmpty (matching removed) (sprintf "%s was removed from the postings" removed)

              Expect.equal (matching "epsilon") [ "1" ] "REPLACE publishes the replacement document"
              Expect.equal (matching "zeta") [ "3" ] "INSERT publishes the new document"

          testCase "a MATCH conjunct narrows the residual predicate to posting candidates"
          <| fun _ ->
              let store = create ()
              run store "CREATE TABLE docs (id INT PRIMARY KEY, body TEXT, FULLTEXT(body))" |> ignore

              [ 1..100 ]
              |> List.map (fun id ->
                  let body =
                      match id with
                      | 37 -> "needle alpha"
                      | 82 -> "needle needle beta"
                      | _ -> "ordinary"

                  sprintf "(%d, '%s')" id body)
              |> String.concat ","
              |> sprintf "INSERT INTO docs VALUES %s"
              |> run store
              |> ignore

              let mutable calls = 0
              let registry =
                  builtins
                  |> registerScalar "TOUCH" (fun values ->
                      calls <- calls + 1
                      values |> List.tryHead |> Option.defaultValue VNull)

              let result =
                  TestSupport.Sql.execute
                      store
                      registry
                      "SELECT id FROM docs WHERE MATCH(body) AGAINST('needle') AND TOUCH(id) = id ORDER BY id"

              Expect.equal (ids result) [ "37"; "82" ] "the residual predicate retains the matching rows"
              Expect.equal calls 3 "only the metadata probe and posting candidates enter the residual pipeline"

              calls <- 0

              let pointIntersection =
                  TestSupport.Sql.execute
                      store
                      registry
                      "SELECT id FROM docs WHERE MATCH(body) AGAINST('needle') AND TOUCH(id) = id AND id = 37"

              Expect.equal (ids pointIntersection) [ "37" ] "the point lookup intersects the postings"
              Expect.equal calls 2 "only the metadata probe and shared candidate enter the residual pipeline"

              calls <- 0

              let intersected =
                  TestSupport.Sql.execute
                      store
                      registry
                      "SELECT id FROM docs WHERE MATCH(body) AGAINST('needle') AND MATCH(body) AGAINST('alpha') AND TOUCH(id) = id"

              Expect.equal (ids intersected) [ "37" ] "multiple MATCH conjuncts intersect their candidates"
              Expect.equal calls 2 "only the metadata probe and intersected candidate enter the residual pipeline"

              calls <- 0

              let unioned =
                  TestSupport.Sql.execute
                      store
                      registry
                      "SELECT id FROM docs WHERE (MATCH(body) AGAINST('alpha') OR MATCH(body) AGAINST('beta')) AND TOUCH(id) = id ORDER BY id"

              Expect.equal (ids unioned) [ "37"; "82" ] "bounded MATCH alternatives union their candidates"
              Expect.equal calls 3 "only the metadata probe and unioned candidates enter the residual pipeline"

              calls <- 0

              let projected =
                  TestSupport.Sql.execute
                      store
                      registry
                      "SELECT MATCH(body) AGAINST('needle') FROM docs WHERE id = 37 AND TOUCH(id) = id"

              match projected with
              | ResultSet(_, [ [ Some score ] ]) -> Expect.isGreaterThan (float score) 0.0 "the projected score is retained"
              | other -> failtestf "expected one projected score, got %A" other

              Expect.equal calls 2 "projection-only MATCH retains ordinary point narrowing"

              run store "CREATE TABLE owners (id INT PRIMARY KEY)" |> ignore
              run store "INSERT INTO owners VALUES (37), (82)" |> ignore
              calls <- 0

              let joinedPointIntersection =
                  TestSupport.Sql.execute
                      store
                      registry
                      "SELECT d.id FROM docs d JOIN owners o ON o.id = d.id WHERE MATCH(d.body) AGAINST('needle') AND TOUCH(d.id) = d.id AND d.id = 37"

              Expect.equal (ids joinedPointIntersection) [ "37" ] "the joined point lookup retains the matching row"
              Expect.equal calls 2 "the joined full-text plan scores only the shared physical candidate"

              calls <- 0

              let limitedJoinedSearch =
                  TestSupport.Sql.execute
                      store
                      registry
                      "SELECT d.id, TOUCH(o.id) FROM docs d JOIN owners o ON o.id = d.id WHERE MATCH(d.body) AGAINST('needle') LIMIT 1"

              match limitedJoinedSearch with
              | ResultSet(_, [ [ Some id; Some touched ] ]) ->
                  Expect.equal id "82" "the unique join preserves relevance order"
                  Expect.equal id touched "the unique join retains the full-text row"
              | other -> failtestf "expected one joined full-text row, got %A" other

              Expect.equal calls 2 "the relevance-ordered unique join stops after the requested row"

              calls <- 0

              let reversedJoinedSearch =
                  TestSupport.Sql.execute
                      store
                      registry
                      "SELECT d.id, TOUCH(o.id) FROM owners o JOIN docs d ON d.id = o.id WHERE MATCH(d.body) AGAINST('needle') AND TOUCH(o.id) = d.id LIMIT 1"

              match reversedJoinedSearch with
              | ResultSet(_, [ [ Some id; Some touched ] ]) ->
                  Expect.equal id "82" "the full-text source drives a reorderable inner join"
                  Expect.equal id touched "the reordered join retains the written projection"
              | other -> failtestf "expected one reordered full-text row, got %A" other

              Expect.equal calls 4 "the reordered unique join evaluates only the surviving row"
              let reorderedCalls = calls

              for query in
                  [ "SELECT STRAIGHT_JOIN d.id, TOUCH(o.id) FROM owners o JOIN docs d ON d.id = o.id WHERE MATCH(d.body) AGAINST('needle') AND TOUCH(o.id) = d.id LIMIT 1"
                    "SELECT d.id, TOUCH(o.id) FROM owners o STRAIGHT_JOIN docs d ON d.id = o.id WHERE MATCH(d.body) AGAINST('needle') AND TOUCH(o.id) = d.id LIMIT 1" ] do
                  calls <- 0
                  let pinnedJoinedSearch = TestSupport.Sql.execute store registry query
                  Expect.equal (ids pinnedJoinedSearch) [ "82" ] "STRAIGHT_JOIN preserves the result"
                  Expect.isGreaterThan calls reorderedCalls "STRAIGHT_JOIN retains the written source order"

              run store "DELETE FROM owners WHERE id = 82" |> ignore
              calls <- 0

              let limitedJoinedSurvivor =
                  TestSupport.Sql.execute
                      store
                      registry
                      "SELECT d.id, TOUCH(o.id) FROM docs d JOIN owners o ON o.id = d.id WHERE MATCH(d.body) AGAINST('needle') LIMIT 1"

              match limitedJoinedSurvivor with
              | ResultSet(_, [ [ Some id; Some touched ] ]) ->
                  Expect.equal id "37" "the stream continues past an unmatched higher score"
                  Expect.equal id touched "the surviving unique join retains its row"
              | other -> failtestf "expected the next joined full-text row, got %A" other

              Expect.equal calls 2 "an unmatched score is skipped before projection"

              run store "CREATE TABLE owner_duplicates (id INT)" |> ignore
              run store "INSERT INTO owner_duplicates VALUES (37), (37), (82)" |> ignore
              calls <- 0

              let limitedOneToMany =
                  TestSupport.Sql.execute
                      store
                      registry
                      "SELECT d.id, TOUCH(o.id) FROM docs d JOIN owner_duplicates o ON o.id = d.id WHERE MATCH(d.body) AGAINST('needle') LIMIT 1"

              match limitedOneToMany with
              | ResultSet(_, [ _ ]) -> ()
              | other -> failtestf "expected one limited one-to-many row, got %A" other

              Expect.equal calls 4 "a one-to-many join evaluates every candidate before the relevance limit"

          testCase "captured table roots retain their full-text snapshot"
          <| fun _ ->
              let store = create ()
              run store "CREATE TABLE docs (id INT PRIMARY KEY, body TEXT, FULLTEXT(body))" |> ignore
              run store "INSERT INTO docs VALUES (1, 'alpha original')" |> ignore

              let before = tableSnapshot store defaultDatabase "docs" |> Result.toOption |> Option.get
              run store "UPDATE docs SET body = 'gamma revised' WHERE id = 1" |> ignore
              let after = tableSnapshot store defaultDatabase "docs" |> Result.toOption |> Option.get
              let index table = table.FullTextIndexes |> Map.toSeq |> Seq.head |> snd

              Expect.equal (naturalScores (index before) "alpha").Count 1 "the captured root keeps its posting"
              Expect.equal (naturalScores (index after) "alpha").Count 0 "the published root removes the old posting"
              Expect.equal (naturalScores (index after) "gamma").Count 1 "the published root adds the new posting"

          testCase "single-table UPDATE and DELETE consume full-text candidates"
          <| fun _ ->
              let store = create ()

              [ "CREATE TABLE docs (id INT PRIMARY KEY, body TEXT, FULLTEXT(body))"
                "INSERT INTO docs VALUES (1, 'needle alpha'), (2, 'needle beta'), (3, 'ordinary')" ]
              |> List.iter (run store >> ignore)

              Expect.equal
                  (run store "UPDATE docs SET body = 'archived alpha' WHERE MATCH(body) AGAINST('needle') AND id = 1")
                  (Affected 1UL)
                  "UPDATE applies its residual predicate to MATCH candidates"

              Expect.equal
                  (ids (run store "SELECT id FROM docs WHERE MATCH(body) AGAINST('needle')"))
                  [ "2" ]
                  "the updated document leaves its old posting"

              Expect.equal
                  (run store "DELETE FROM docs WHERE MATCH(body) AGAINST('needle') OR MATCH(body) AGAINST('ordinary')")
                  (Affected 2UL)
                  "DELETE unions bounded MATCH alternatives"

              Expect.equal
                  (ids (run store "SELECT id FROM docs ORDER BY id"))
                  [ "1" ]
                  "only documents selected by the full-text predicate are deleted"

              match run store "UPDATE docs SET body = 'x' WHERE MATCH(id) AGAINST('1')" with
              | Err(1191, _) -> ()
              | other -> failtestf "expected an unmatched UPDATE index to remain 1191, got %A" other

              match run store "DELETE FROM docs WHERE MATCH(body) AGAINST(body)" with
              | Err(1210, _) -> ()
              | other -> failtestf "expected an invalid DELETE query argument to remain 1210, got %A" other

          testCase "multi-table UPDATE evaluates MATCH in joins predicates and assignments"
          <| fun _ ->
              let store = create ()

              [ "CREATE TABLE articles (id INT PRIMARY KEY, body TEXT, flag INT DEFAULT 0, FULLTEXT(body))"
                "CREATE TABLE notes (article_id INT PRIMARY KEY, body TEXT, tag INT DEFAULT 0, FULLTEXT(body))"
                "INSERT INTO articles VALUES (1, 'database security', 0), (2, 'ordinary article', 0), (3, 'database tutorial', 0), (4, 'ordinary fourth', 0)"
                "INSERT INTO notes VALUES (1, 'release note', 0), (2, 'security note', 0), (3, 'ordinary note', 0), (4, 'security memo', 0)" ]
              |> List.iter (run store >> ignore)

              Expect.equal
                  (run
                      store
                      "UPDATE articles a JOIN notes n ON n.article_id = a.id SET a.flag = 10, n.tag = 20 WHERE MATCH(a.body) AGAINST('database') AND MATCH(n.body) AGAINST('note')")
                  (Affected 4UL)
                  "each matched physical row is updated once"

              Expect.equal
                  (run store "UPDATE articles a JOIN notes n ON n.article_id = a.id AND MATCH(n.body) AGAINST('security') SET a.flag = 30")
                  (Affected 2UL)
                  "MATCH filters a multi-table join condition"

              Expect.equal
                  (run store "UPDATE articles a JOIN notes n ON n.article_id = a.id SET a.flag = MATCH(n.body) AGAINST('security') > 0")
                  (Affected 4UL)
                  "MATCH scores remain available to assignment expressions"

              match run store "SELECT a.id, a.flag, n.tag FROM articles a JOIN notes n ON n.article_id = a.id ORDER BY a.id" with
              | ResultSet(_, rows) ->
                  Expect.equal
                      rows
                      [ [ Some "1"; Some "0"; Some "20" ]
                        [ Some "2"; Some "1"; Some "0" ]
                        [ Some "3"; Some "0"; Some "20" ]
                        [ Some "4"; Some "1"; Some "0" ] ]
                      "WHERE ON and SET use the owning full-text corpus"
              | other -> failtestf "expected updated joined rows, got %A" other

              match run store "UPDATE articles a JOIN notes n ON n.article_id = a.id SET a.flag = 1 WHERE MATCH(body) AGAINST('security')" with
              | Err(1052, _) -> ()
              | other -> failtestf "expected an ambiguous unqualified MATCH column, got %A" other

          testCase "multi-table DELETE evaluates MATCH for every target"
          <| fun _ ->
              let store = create ()

              [ "CREATE TABLE articles (id INT PRIMARY KEY, body TEXT, FULLTEXT(body))"
                "CREATE TABLE notes (article_id INT PRIMARY KEY, body TEXT, FULLTEXT(body))"
                "INSERT INTO articles VALUES (1, 'database security'), (2, 'ordinary article'), (3, 'database tutorial'), (4, 'ordinary fourth')"
                "INSERT INTO notes VALUES (1, 'release note'), (2, 'security note'), (3, 'ordinary note'), (4, 'security memo')" ]
              |> List.iter (run store >> ignore)

              Expect.equal
                  (run
                      store
                      "DELETE a, n FROM articles a JOIN notes n ON n.article_id = a.id WHERE MATCH(a.body) AGAINST('database') AND MATCH(n.body) AGAINST('note')")
                  (Affected 4UL)
                  "both physical targets use their own full-text scores"

              Expect.equal
                  (run store "DELETE a FROM articles a JOIN notes n ON n.article_id = a.id AND MATCH(n.body) AGAINST('security') WHERE a.id = 2")
                  (Affected 1UL)
                  "MATCH filters a multi-table DELETE join condition"

              Expect.equal (ids (run store "SELECT id FROM articles ORDER BY id")) [ "4" ] "only unmatched articles remain"
              Expect.equal
                  (ids (run store "SELECT article_id FROM notes ORDER BY article_id"))
                  [ "2"; "4" ]
                  "single-target deletion leaves joined rows intact"

          testCase "MATCH scores physical sources before joining"
          <| fun _ ->
              let store = create ()

              [ "CREATE TABLE articles (id INT PRIMARY KEY, body TEXT, FULLTEXT(body))"
                "CREATE TABLE notes (article_id INT, body TEXT, KEY ix_article_id (article_id), FULLTEXT(body))"
                "INSERT INTO articles VALUES (1, 'database security'), (2, 'ordinary article'), (3, 'database tutorial')"
                "INSERT INTO notes VALUES (1, 'release note'), (2, 'security note'), (3, 'ordinary note')" ]
              |> List.iter (run store >> ignore)

              Expect.equal
                  (ids (
                      run
                          store
                          "SELECT a.id FROM articles a JOIN notes n ON n.article_id = a.id WHERE MATCH(a.body) AGAINST('database') AND MATCH(n.body) AGAINST('note') ORDER BY a.id"
                  ))
                  [ "1"; "3" ]
                  "each MATCH reads the corpus and row identity of its owning source"

              let mutable calls = 0
              let registry =
                  builtins
                  |> registerScalar "TOUCH" (fun values ->
                      calls <- calls + 1
                      values |> List.tryHead |> Option.defaultValue VNull)

              let joinedSourceIntersection =
                  TestSupport.Sql.execute
                      store
                      registry
                      "SELECT a.id FROM articles a JOIN notes n ON n.article_id = a.id WHERE MATCH(n.body) AGAINST('note') AND TOUCH(n.article_id) = n.article_id AND n.article_id = 2"

              Expect.equal (ids joinedSourceIntersection) [ "2" ] "the joined source retains its matching point candidate"
              Expect.equal calls 2 "the joined source scores only the shared physical candidate"

              match
                  run
                      store
                      "SELECT a.id, MATCH(n.body) AGAINST('security') AS score FROM articles a JOIN notes n ON n.article_id = a.id WHERE MATCH(n.body) AGAINST('security')"
              with
              | ResultSet([ "id"; "score" ], [ [ Some "2"; Some score ] ]) ->
                  Expect.isGreaterThan (float score) 0.0 "a joined-source score projects"
              | other -> failtestf "expected one scored join row, got %A" other

              match
                  run
                      store
                      "SELECT a.*, n.* FROM articles a JOIN notes n ON n.article_id = a.id WHERE MATCH(a.body) AGAINST('database') ORDER BY a.id"
              with
              | ResultSet(columns, rows) ->
                  Expect.equal columns [ "id"; "body"; "article_id"; "body" ] "synthetic score columns remain private"
                  Expect.equal rows.Length 2 "the joined rows remain intact"
              | other -> failtestf "expected joined rows, got %A" other

              Expect.equal
                  (ids (
                      run
                          store
                          "SELECT a.id FROM articles a JOIN notes n ON n.article_id = a.id AND MATCH(n.body) AGAINST('security') ORDER BY a.id"
                  ))
                  [ "2" ]
                  "MATCH is valid in a join condition"

              match run store "SELECT a.id FROM articles a JOIN notes n ON n.article_id = a.id WHERE MATCH(body) AGAINST('security')" with
              | Err(1052, _) -> ()
              | other -> failtestf "expected an unqualified joined MATCH column to remain ambiguous, got %A" other

          testCase "SHOW CREATE TABLE renders FULLTEXT KEY in MySQL's format"
          <| fun _ ->
              let store = setup ()
              let session = Fsdb.Session.create 999950 store

              match Fsdb.QueryHandler.handle session "SHOW CREATE TABLE articles" |> snd with
              | ResultSet(_, [ [ _; Some ddl ] ]) ->
                  Expect.stringContains ddl "FULLTEXT KEY `title` (`title`,`body`)" "the dump-compatible rendering"
              | other -> failtestf "expected the DDL row, got %A" other

          testCase "a FULLTEXT index survives the persistence round-trip"
          <| fun _ ->
              TestSupport.withDirectory "fulltext" (fun dir ->
                  let store = Fsdb.Persistence.load dir
                  Fsdb.Persistence.attach dir store

                  run store "CREATE TABLE docs (id INT PRIMARY KEY, body TEXT, FULLTEXT KEY ft_body (body))" |> ignore
                  run store "INSERT INTO docs VALUES (1, 'database tutorial'), (2, 'nothing here')" |> ignore
                  Fsdb.Persistence.snapshotNow dir store
                  run store "UPDATE docs SET body = 'revised tutorial' WHERE id = 1" |> ignore
                  run store "INSERT INTO docs VALUES (3, 'database security')" |> ignore

                  let reloaded = Fsdb.Persistence.load dir

                  match run reloaded "SELECT id FROM docs WHERE MATCH (body) AGAINST ('database')" with
                  | ResultSet(_, [ [ Some "3" ] ]) -> ()
                  | other -> failtestf "expected the rebuilt fulltext index to include the WAL tail, got %A" other) ]
