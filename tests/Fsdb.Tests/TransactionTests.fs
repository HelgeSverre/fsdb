module Fsdb.Tests.TransactionTests

open System
open Expecto
open Fsdb.Packet
open Fsdb.Protocol
open Fsdb.Value
open Fsdb.Ast
open Fsdb.Session
open Fsdb.Executor
open Fsdb.QueryHandler

let private runConcurrentInserts store writerCount insertSql =
    use ready = new Threading.CountdownEvent(writerCount)
    use start = new Threading.ManualResetEventSlim()

    let inserts =
        Array.init writerCount (fun index ->
            Threading.Tasks.Task.Factory.StartNew(
                (fun () ->
                    ready.Signal() |> ignore
                    start.Wait()
                    handle (create (index + 2) store) (insertSql index) |> snd),
                Threading.CancellationToken.None,
                Threading.Tasks.TaskCreationOptions.LongRunning,
                Threading.Tasks.TaskScheduler.Default
            ))

    Expect.isTrue (ready.Wait(TimeSpan.FromSeconds 5.)) "every writer reached the start barrier"
    start.Set()
    let completed = Threading.Tasks.Task.WhenAll inserts
    Expect.isTrue (completed.Wait(TimeSpan.FromSeconds 10.)) "every writer completes"
    inserts |> Array.map _.Result

/// Wait for the contending task to block or finish while the owner still
/// holds its lock. Tests can distinguish a timeout from an immediate result.
let private observeLockWaitWhere (store: Fsdb.Storage.Store) (pending: Threading.Tasks.Task) (seconds: float) matches =
    let blocked () = lock store.LockWaits.SyncRoot (fun () -> store.LockWaits.Edges.Values |> Seq.exists matches)
    let observed = Threading.SpinWait.SpinUntil((fun () -> blocked () || pending.IsCompleted), TimeSpan.FromSeconds seconds)
    observed, observed && blocked ()

let private observeLockWait store pending seconds =
    observeLockWaitWhere store pending seconds (fun _ -> true)

let private globalReadLockTests =
    let run session sql expected =
        let next, result = handle session sql
        Expect.equal result expected sql
        next

    let command session sql = run session sql (Affected 0UL)
    let update = "UPDATE gate SET n=n+1 WHERE id=1"
    let read = "SELECT n FROM gate WHERE id=1"
    let value n = ResultSet([ "n" ], [ [ Some n ] ])

    let setup () =
        let store = Fsdb.Storage.create ()
        let holder = command (create 1 store) "CREATE TABLE gate(id INT PRIMARY KEY,n INT)"
        run holder "INSERT INTO gate VALUES(1,10)" (Affected 1UL) |> ignore
        let writer = command (create 2 store) "SET SESSION lock_wait_timeout=3"
        holder, writer, create 3 store

    let underReadLock holder body =
        let holder = command holder "FLUSH TABLES WITH READ LOCK"
        try body holder
        finally command holder "UNLOCK TABLES" |> ignore

    let afterUnlock holder writer observer sql =
        let pending =
            underReadLock holder (fun _ ->
                let pending = Threading.Tasks.Task.Run(fun () -> handle writer sql)
                Expect.isFalse (pending.Wait(TimeSpan.FromMilliseconds 120.)) sql
                run observer read (value "10") |> ignore
                pending)
        let next, result = pending.GetAwaiter().GetResult()
        Expect.equal result (Affected 0UL) sql
        next

    let timeout = Err(1205, "Lock wait timeout exceeded; try restarting transaction")

    testList "global read lock" [
        testCase "a global reader cannot enter during publication and a failed publisher releases access" <| fun _ ->
            let store = Fsdb.Storage.create ()
            let flush () = Fsdb.TableLocks.acquireGlobalRead TimeSpan.Zero store 1
            let publish () =
                Expect.equal (flush ()) (Error(1205, "Lock wait timeout exceeded; try restarting transaction")) "busy"
                invalidOp "publication failed"
            Expect.throwsT<InvalidOperationException>
                (fun () -> Fsdb.TableLocks.withCommitAccess TimeSpan.Zero store 2 publish |> ignore)
                "the failure propagates"
            Expect.equal (flush ()) (Ok ()) "the commit reservation is released"
            Fsdb.TableLocks.releaseGlobalRead store 1

        testCase "an identical REPLACE counts once and still waits before committing" <| fun _ ->
            let holder, writer, observer = setup ()
            let writer = command writer "BEGIN"
            let writer = run writer "REPLACE INTO gate VALUES(1,10)" (Affected 1UL)
            afterUnlock holder writer observer "COMMIT" |> ignore
            run observer read (value "10") |> ignore

        testCase "explicit and implicit commits keep changes private until unlock" <| fun _ ->
            for ending in [ "COMMIT"; "COMMIT AND CHAIN"; "BEGIN"; "SET autocommit=1"; "CREATE TABLE created(id INT)" ] do
                let holder, writer, observer = setup ()
                let writer = command writer (if ending = "SET autocommit=1" then "SET autocommit=0" else "BEGIN")
                let writer = run writer update (Affected 1UL)
                let next = afterUnlock holder writer observer ending
                Expect.equal next.Tx.IsSome (ending = "BEGIN" || ending = "COMMIT AND CHAIN") ending
                run observer read (value "11") |> ignore

        testCase "rollback, read-only, unchanged and temporary work can finish under the lock" <| fun _ ->
            let holder, writer, observer = setup ()
            let writer = command writer "CREATE TEMPORARY TABLE tmp(n INT)"
            let writer = command writer "SET SESSION lock_wait_timeout=1"
            for sql, result, finish in
                [ update, Affected 1UL, "ROLLBACK"
                  read + " FOR UPDATE", value "10", "COMMIT"
                  "UPDATE gate SET n=n WHERE id=1", Affected 0UL, "COMMIT"
                  "INSERT INTO gate SELECT * FROM gate WHERE 0", Affected 0UL, "COMMIT"
                  "INSERT INTO tmp VALUES(2)", Affected 1UL, "COMMIT" ] do
                let active = run (command writer "BEGIN") sql result
                underReadLock holder (fun _ -> command active finish |> ignore)
                run observer read (value "10") |> ignore

        testCase "commit waits after a duplicate insert or a rollback to an active engine savepoint" <| fun _ ->
            for duplicate in [ true; false ] do
                let holder, writer, observer = setup ()
                let writer = command writer "BEGIN"
                let writer =
                    if duplicate then command writer "INSERT IGNORE INTO gate VALUES(1,20)"
                    else
                        let writer = run writer read (value "10")
                        let writer = command writer "SAVEPOINT s"
                        let writer = run writer update (Affected 1UL)
                        command writer "ROLLBACK TO s"
                afterUnlock holder writer observer "COMMIT" |> ignore
                run observer read (value "10") |> ignore

        testCase "commit timeout rolls back the transaction and frees its locks" <| fun _ ->
            let holder, writer, observer = setup ()
            let writer = command writer "SET SESSION lock_wait_timeout=1"
            let writer = run (command writer "BEGIN") update (Affected 1UL)
            let ended = underReadLock holder (fun _ -> run writer "COMMIT AND CHAIN" timeout)
            Expect.isNone ended.Tx "a failed commit discards its changes and does not chain"
            run observer update (Affected 1UL) |> ignore
            run ended read (value "11") |> ignore

        testCase "XA prepare, one-phase commit and detached completion wait for unlock" <| fun _ ->
            for sql in [ "XA PREPARE 'g'"; "XA COMMIT 'g' ONE PHASE"; "XA COMMIT 'g'"; "XA ROLLBACK 'g'" ] do
                let holder, writer, observer = setup ()
                let writer = run (command writer "XA START 'g'") update (Affected 1UL)
                let writer = command writer "XA END 'g'"
                let writer =
                    if sql = "XA COMMIT 'g'" || sql = "XA ROLLBACK 'g'" then command writer "XA PREPARE 'g'"
                    else writer
                let ended = afterUnlock holder writer observer sql
                if sql = "XA PREPARE 'g'" then command ended "XA COMMIT 'g'" |> ignore
                run observer read (value (if sql = "XA ROLLBACK 'g'" then "10" else "11")) |> ignore

        testCase "XA timeout distinguishes a local branch from a prepared one" <| fun _ ->
            for sql, secondCode in [ "XA PREPARE 'g'", 1402; "XA ROLLBACK 'g'", 1401; "XA COMMIT 'g'", 3197 ] do
                let holder, writer, observer = setup ()
                let writer = command writer "SET SESSION lock_wait_timeout=1"
                let writer = run (command writer "XA START 'g'") update (Affected 1UL)
                let writer = command writer "XA END 'g'"
                let writer = if secondCode = 3197 then command writer "XA PREPARE 'g'" else writer
                let next = underReadLock holder (fun _ -> run writer sql timeout)
                Expect.equal (next.Diagnostics |> List.map _.Code) [ 1205; secondCode ] sql
                run observer read (value "10") |> ignore
                match secondCode with
                | 3197 ->
                    command observer "XA COMMIT 'g'" |> ignore
                    run observer read (value "11") |> ignore
                | 1401 -> command next "XA ROLLBACK 'g'" |> ignore
                | _ -> run next "XA ROLLBACK 'g'" (Err(1397, "XAER_NOTA: Unknown XID")) |> ignore
    ]

let private fullTextWriteWaits =
    let score = "MATCH(d.body,d.title) AGAINST('生日' IN BOOLEAN MODE)"
    let joined = "visible d JOIN owners o ON o.id=d.id"
    let run session sql =
        let next, result = handle session sql
        TestSupport.Sql.expectOk result sql
        next

    let fixture () =
        let store = Fsdb.Storage.create ()
        let admin = create 1 store
        for sql in
            [ "CREATE TABLE docs(id INT PRIMARY KEY,body TEXT,title TEXT,n INT,FULLTEXT KEY ft(body,title) WITH PARSER ngram)"
              "INSERT INTO docs VALUES(1,'生日快乐','祝福',0),(2,'日本語','旅行',0)"
              "CREATE TABLE owners(id INT PRIMARY KEY)"
              "INSERT INTO owners VALUES(1),(2)"
              "CREATE VIEW visible AS SELECT d.id,d.body,d.title,d.n FROM docs d LEFT JOIN owners o ON o.id=d.id" ] do
            run admin sql |> ignore

        let contend change finish source predicate shouldWait affected =
            let owner = run (create 2 store) "BEGIN"
            let owner = run owner ("UPDATE docs SET " + change)
            let sql = $"UPDATE {source} SET d.n=d.n+1 WHERE {predicate}"
            let writer = Threading.Tasks.Task.Run(fun () -> handle (create 3 store) sql |> snd)
            let observed, waited = observeLockWait store writer 3.0
            run owner finish |> ignore
            Expect.isTrue observed sql
            Expect.equal waited shouldWait sql
            Expect.isTrue (writer.Wait(TimeSpan.FromSeconds 5.)) "the writer resumes"
            Expect.equal writer.Result (Affected affected) (sql + " after " + change)
        admin, contend

    testList "fulltext write waits" [
        testCase "retain document identity when the row refreshes" <| fun _ ->
            let admin, contend = fixture ()
            for source in [ "docs d"; joined ] do
                for change, finish, affected, marker in
                    [ "n=7", "COMMIT", 1UL, "8"
                      "title='busy'", "ROLLBACK", 1UL, "1"
                      "title='busy'", "COMMIT", 0UL, "0" ] do
                    run admin "UPDATE docs SET title='祝福',n=0 WHERE id=1" |> ignore
                    contend (change + " WHERE id=1") finish source ("d.id=1 AND " + score) true affected
                    Expect.equal (handle admin "SELECT n FROM docs WHERE id=1" |> snd)
                        (ResultSet([ "n" ], [ [ Some marker ] ])) "only unchanged documents retain a score"

        testCase "only a fulltext-driven joined update skips a locked nonmatch" <| fun _ ->
            let _, contend = fixture ()
            let direct = "docs d JOIN owners o ON o.id=d.id"
            for source, predicate, wait, affected in
                [ direct, score, false, 1UL
                  joined, score, false, 1UL
                  "owners o JOIN docs d ON o.id=d.id", score, false, 1UL
                  "docs d LEFT JOIN owners o ON o.id=d.id", score, false, 1UL
                  "owners o LEFT JOIN docs d ON o.id=d.id", score, true, 1UL
                  direct, "d.id=2 AND " + score, true, 0UL
                  "docs d", score, true, 1UL ] do
                contend "body='生日快乐' WHERE id=2" "ROLLBACK" source predicate wait affected
    ]

let private sharedReadWaits =
    let run = TestSupport.Sql.runOk
    let fixture =
        [ "CREATE TABLE items(id INT PRIMARY KEY,x INT)"
          "CREATE TABLE other(id INT PRIMARY KEY,x INT)"
          "INSERT INTO items VALUES(1,10),(2,20)"
          "INSERT INTO other VALUES(1,11),(4,44)" ]
    let beginReader isolation session =
        [ $"SET SESSION TRANSACTION ISOLATION LEVEL {isolation}"; "SET SESSION innodb_lock_wait_timeout=4"; "BEGIN" ]
        |> List.fold run session

    let checkAffected writerSetup count isolation setup statements change shouldWait =
        let initial = TestSupport.Sql.sessionWith (fixture @ setup)
        let owner = List.fold run (beginReader isolation initial) statements
        let writer = List.fold run (create 2 initial.Store) writerSetup
        let pending = Threading.Tasks.Task.Run(fun () -> handle writer change)
        let observed, blocked = observeLockWait initial.Store pending 3.0
        let _, committed = handle owner "COMMIT"
        Expect.isTrue observed change
        Expect.equal blocked shouldWait (sprintf "%s after %A at %s" change statements isolation)
        Expect.equal committed (Affected 0UL) "the reader commits"
        Expect.isTrue (pending.Wait(TimeSpan.FromSeconds 5.0)) "commit wakes the writer"
        let writer, result = pending.Result
        Expect.equal result (Affected count) change
        if writer.Tx.IsSome then run writer "COMMIT" |> ignore
        initial.Store

    let check = checkAffected [] 1UL
    let indexed definition =
        [ $"CREATE TABLE indexed(id INT PRIMARY KEY,k INT NOT NULL,x INT,{definition})"
          "INSERT INTO indexed VALUES(1,101,10),(2,102,20)" ]

    let update = "UPDATE other SET x=x+100 WHERE id=1"
    let insert = "INSERT INTO other VALUES(2,200)"
    let write = "UPDATE items SET x=x+1 WHERE id=2"
    let point = "(SELECT x FROM other WHERE id=1)"
    let trigger = $"CREATE TRIGGER trg BEFORE UPDATE ON items FOR EACH ROW SET NEW.x={point}"

    testList "shared read waits" [
        testCase "aggregate scans lock the input range before applying output limits" <| fun _ ->
            for query, change, waits in
                [ "COUNT(*) FROM other", insert, true
                  "SUM(x) FROM other", update, true
                  "COUNT(*) FROM other LIMIT 1 OFFSET 1", insert, true
                  "COUNT(*) FROM other LIMIT 0", insert, false
                  "COUNT(*) FROM other WHERE id BETWEEN 1 AND 2", insert, true
                  "COUNT(*) FROM other WHERE id=1", insert, false ] do
                check "SERIALIZABLE" [] [ "SELECT " + query; write ] change waits |> ignore

        testCase "a covering scan locks index records and insertions independently of payload rows" <| fun _ ->
            for definition in [ "KEY by_k(k)"; "UNIQUE KEY by_k(k)"; "KEY by_k(k DESC)" ] do
                let setup = indexed definition
                for projection in [ "k"; "COUNT(*)"; point; $"IF(FALSE,{point},0)" ] do
                    for change, waits in
                        [ "INSERT INTO indexed VALUES(3,103,30)", true
                          "UPDATE indexed SET x=x+1 WHERE id=1", false
                          "UPDATE indexed SET k=111 WHERE id=1", true
                          "UPDATE indexed SET id=3 WHERE id=1", true
                          "UPDATE indexed SET x=x+1 WHERE k=101", true
                          "DELETE FROM indexed WHERE id=1", true ] do
                        check "SERIALIZABLE" setup [ $"SELECT {projection} FROM indexed" ] change waits |> ignore

        testCase "a replacement can preserve a covered entry when only the primary key conflicts" <| fun _ ->
            for definition, replacement, count, waits in
                [ "KEY by_k(k)", "(1,101,10)", 1UL, false
                  "KEY by_k(k)", "(1,101,87)", 2UL, false
                  "KEY by_k(k)", "(1,150,87)", 2UL, true
                  "KEY by_k(k,x)", "(1,101,87)", 2UL, true
                  "UNIQUE KEY by_k(k)", "(1,101,10)", 2UL, true
                  "KEY by_k(k), UNIQUE KEY by_x(x)", "(1,101,87)", 2UL, true ] do
                let change = "REPLACE INTO indexed VALUES" + replacement
                for writer in [ []; [ "BEGIN" ] ] do
                    checkAffected writer count "SERIALIZABLE" (indexed definition) [ "SELECT k FROM indexed" ] change waits |> ignore

        testCase "index choice, lock strength and isolation determine which writes can proceed" <| fun _ ->
            let setup =
                [ "CREATE TABLE indexed(id INT PRIMARY KEY,k BIGINT NOT NULL,x INT,KEY by_k(k),KEY by_x(x))"
                  "INSERT INTO indexed VALUES(1,101,10),(2,102,20)" ]
            let payload = "UPDATE indexed SET x=x+1 WHERE id=1"
            let move = "UPDATE indexed SET k=k+1 WHERE id=1"
            let add = "INSERT INTO indexed VALUES(3,103,30)"
            for isolation, query, change, waits in
                [ "SERIALIZABLE", "SELECT id FROM indexed", payload, true
                  "SERIALIZABLE", "SELECT id FROM indexed", move, false
                  "SERIALIZABLE", "SELECT id FROM indexed FORCE INDEX(by_k)", payload, false
                  "SERIALIZABLE", "SELECT id FROM indexed FORCE INDEX(PRIMARY)", payload, true
                  "SERIALIZABLE", "SELECT k FROM indexed FOR UPDATE", payload, true
                  "REPEATABLE READ", "SELECT k FROM indexed", move, false
                  "REPEATABLE READ", "SELECT k FROM indexed FOR SHARE", add, true
                  "READ COMMITTED", "SELECT k FROM indexed FOR SHARE", add, false
                  "READ COMMITTED", "SELECT k FROM indexed FOR SHARE", move, true
                  "READ COMMITTED", "SELECT k FROM indexed FOR SHARE", payload, false ] do
                check isolation setup [ query ] change waits |> ignore

        testCase "a timed-out covering scan retains the records it already locked until rollback" <| fun _ ->
            let initial = TestSupport.Sql.sessionWith (indexed "KEY by_k(k)")
            let reader = List.fold run initial [ "SET SESSION innodb_lock_wait_timeout=1"; "BEGIN" ]
            let update key = $"UPDATE indexed FORCE INDEX(by_k) SET x=x+1 WHERE k={key}"
            let writer = List.fold run (create 2 initial.Store) [ "BEGIN"; update 102 ]
            let reader, result = handle reader "SELECT k FROM indexed FOR SHARE"
            TestSupport.Sql.expectError 1205 result "the second record is locked"
            let writer = run writer "ROLLBACK"
            let pending = Threading.Tasks.Task.Run(fun () -> handle writer (update 101) |> snd)
            let _, blocked = observeLockWait initial.Store pending 3.0
            run reader "ROLLBACK" |> ignore
            Expect.isTrue blocked "the first record stays locked after the timeout"
            Expect.isTrue (pending.Wait(TimeSpan.FromSeconds 5.0)) "rollback wakes the writer"
            Expect.equal pending.Result (Affected 1UL) "the update resumes"

        testCase "a covering scan refreshes its keys when a pending writer finishes" <| fun _ ->
            for sql, expected in
                [ "INSERT INTO indexed VALUES(3,103,30)", "306"
                  "UPDATE indexed SET k=111 WHERE id=1", "213"
                  "DELETE FROM indexed WHERE id=1", "102" ] do
                for finish in [ "COMMIT"; "ROLLBACK" ] do
                    let initial = TestSupport.Sql.sessionWith (indexed "KEY by_k(k)")
                    let reader = beginReader "SERIALIZABLE" initial
                    let writer = List.fold run (create 2 initial.Store) [ "BEGIN"; sql ]
                    let pending = Threading.Tasks.Task.Run(fun () -> handle reader "SELECT SUM(k) FROM indexed")
                    let _, blocked = observeLockWait initial.Store pending 3.0
                    run writer finish |> ignore
                    let reader, result = pending.GetAwaiter().GetResult()
                    run reader "COMMIT" |> ignore
                    Expect.isTrue blocked sql
                    let total = if finish = "COMMIT" then expected else "203"
                    match result with
                    | ResultSet(_, rows) -> Expect.equal rows [ [ Some total ] ] sql
                    | other -> failtestf "%s returned %A" sql other

        testCase "index extrema protect the probed ends while a count reads the whole key" <| fun _ ->
            for expression, change, waits in
                [ "MIN(id)", insert, false
                  "MIN(id)", update, true
                  "MAX(id)", update, false
                  "MAX(id)", insert, true
                  "MIN(id),MAX(id)", "INSERT INTO other VALUES(6,60)", true
                  "COUNT(*),MAX(id)", update, true ] do
                check "SERIALIZABLE" [] [ "SELECT " + expression + " FROM other" ] change waits |> ignore

        testCase "counting an empty table prevents write skew at insertion" <| fun _ ->
            let initial = TestSupport.Sql.sessionWith [ "CREATE TABLE tx_serial (id INT PRIMARY KEY)" ]
            let reader session =
                let tx = beginReader "SERIALIZABLE" session
                run tx "SELECT COUNT(*) FROM tx_serial"
            let first, second = reader initial, reader (create 2 initial.Store)
            let pending = Threading.Tasks.Task.Run(fun () -> handle first "INSERT INTO tx_serial VALUES (1)")
            let _, blocked = observeLockWait initial.Store pending 3.0
            let victim, result = handle second "INSERT INTO tx_serial VALUES (2)"
            let survivor, insert = pending.GetAwaiter().GetResult()
            Expect.isTrue blocked "the first insert waits for the second reader's gap"
            TestSupport.Sql.expectError 1213 result "the second insert closes the cycle"
            Expect.isNone victim.Tx "the deadlock rolls back the second transaction"
            Expect.equal insert (Affected 1UL) "the first insert resumes"
            run survivor "COMMIT" |> ignore
            Expect.equal (TestSupport.Sql.rows initial.Store "SELECT id FROM tx_serial") [ [ Some "1" ] ] "one writer survives"

        testCase "nested reads respect the statement and isolation level" <| fun _ ->
            for isolation in [ "SERIALIZABLE"; "REPEATABLE READ"; "READ COMMITTED" ] do
                let lockingWrite = isolation <> "READ COMMITTED"
                for setup, sql, waits in
                    [ [], "SELECT " + point, isolation = "SERIALIZABLE"
                      [], "SET @n=" + point, true
                      [], "UPDATE items SET x=" + point + " WHERE id=1", lockingWrite
                      [ trigger ], write, lockingWrite ] do
                    check isolation setup [ sql ] update waits |> ignore

        testCase "SET subqueries lock a gap before or between protected writes" <| fun _ ->
            let query = "SET @n=(SELECT COUNT(*) FROM other)"
            for statements in [ [ query; write ]; [ write; query ]; [ write; query; write ] ] do
                check "SERIALIZABLE" [] statements insert true |> ignore

        testCase "nested lookups lock only the requested key or the missing key's gap" <| fun _ ->
            for sql, change, waits in
                [ "SELECT (SELECT x FROM other o WHERE o.id=items.id) FROM items WHERE id=1", update, true
                  "SELECT (SELECT x FROM other WHERE id=2)", insert, true
                  "UPDATE items SET x=" + point + " WHERE id=1", insert, false
                  "UPDATE items SET x=" + point + " WHERE id=88", update, false ] do
                check "SERIALIZABLE" [] [ sql ] change waits |> ignore

        testCase "planning a constant scalar key locks it even inside an unused projection branch" <| fun _ ->
            let skipped = $"IF(FALSE,{point},0)"
            let count = "(SELECT COUNT(*) FROM other)"
            let missing = "(SELECT x FROM other WHERE id=2)"
            for query, change, waits in
                [ $"SELECT {skipped}", update, true
                  $"SELECT CASE WHEN 0 THEN {missing} ELSE 0 END", insert, true
                  "SELECT COALESCE(5,(SELECT COUNT(*) FROM other WHERE id=1))", update, true
                  $"SELECT {skipped} FROM items WHERE id=1", update, true
                  $"SELECT {skipped} FROM items WHERE id=1", "UPDATE items SET x=x+1 WHERE id=1", true
                  $"SELECT {skipped} FROM items WHERE id=99", update, false
                  $"SELECT {skipped} WHERE FALSE", update, false
                  $"SELECT {skipped} LIMIT 0", update, false
                  $"SELECT IF(FALSE,{count},0)", update, false
                  $"EXPLAIN SELECT {point}", update, true
                  $"EXPLAIN SELECT {count}", update, false ] do
                check "SERIALIZABLE" [] [ query ] change waits |> ignore
            check "REPEATABLE READ" [] [ "SELECT " + skipped ] update false |> ignore

        testCase "only evaluated assignment branches contribute reads to commit validation" <| fun _ ->
            for expression, waits in
                [ $"IF(id=1,0,{point})", false
                  $"IF(id=2,0,{point})", true
                  $"COALESCE(5,{point})", false
                  $"CASE WHEN 0 THEN {point} ELSE 0 END", false ] do
                check "SERIALIZABLE" [] [ $"UPDATE items SET x={expression} WHERE id=1" ] update waits |> ignore
            check "SERIALIZABLE" [] [ write; $"SET @n=IF(FALSE,{point},0)" ] update false |> ignore

        testCase "an unprotected scalar input still requires snapshot validation" <| fun _ ->
            let initial = TestSupport.Sql.sessionWith fixture
            let owner = beginReader "SERIALIZABLE" initial
            let assignment = "UPDATE items SET x=(SELECT COUNT(*) FROM other WHERE id=1 GROUP BY id) WHERE id=1"
            let owner = run owner assignment
            run (create 2 initial.Store) update |> ignore
            let _, result = handle owner "COMMIT"
            TestSupport.Sql.expectError 1205 result "the grouping scan has no shared cursor"

        testCase "a waiting scalar read sees the committed source in SET, assignments and triggers" <| fun _ ->
            for setup, sql, select in
                [ [], "SET @n=" + point, "SELECT @n"
                  [], "UPDATE items SET x=" + point + " WHERE id=1", "SELECT x FROM items WHERE id=1"
                  [ trigger ], write, "SELECT x FROM items WHERE id=2" ] do
                let initial = TestSupport.Sql.sessionWith (fixture @ setup)
                let reader = beginReader "SERIALIZABLE" initial
                let writer = List.fold run (create 2 initial.Store) [ "BEGIN"; update ]
                let pending = Threading.Tasks.Task.Run(fun () -> handle reader sql)
                let _, waited = observeLockWait initial.Store pending 3.0
                run writer "COMMIT" |> ignore
                let reader, result = pending.GetAwaiter().GetResult()
                Expect.isTrue waited sql
                TestSupport.Sql.expectOk result sql
                let reader = run reader "COMMIT"
                match handle reader select |> snd with
                | ResultSet(_, [ [ Some "111" ] ]) -> ()
                | rows -> failtestf "%s returned %A after %s" select rows sql
    ]

let private outerViewWaits =
    let run = TestSupport.Sql.runOk

    let connection store isolation id =
        run (create id store) $"SET SESSION TRANSACTION ISOLATION LEVEL {isolation}"

    let runContended store isolation (hold, affected) finish sql =
        let owner = run (connection store isolation 2) "BEGIN"
        let owner, held = handle owner hold
        Expect.equal held (Affected affected) hold
        let waiter = connection store isolation 3
        let writer = Threading.Tasks.Task.Run(fun () -> handle waiter sql |> snd)
        let observed, waited = observeLockWait store writer 3.0
        run owner finish |> ignore
        Expect.isTrue observed sql
        Expect.isTrue (writer.Wait(TimeSpan.FromSeconds 5.)) sql
        store, waited, writer.Result

    let race definition isolation hold =
        runContended (TestSupport.Sql.joinedKeyFixture definition) isolation (hold, 1UL) "COMMIT"

    let pairFixture tenantType partnerKey definition inserts =
        [ $"CREATE TABLE a(tenant {tenantType},id INT,x INT,PRIMARY KEY(tenant,id))"
          $"CREATE TABLE b(tenant {tenantType},id INT,y INT,PRIMARY KEY({partnerKey}))"
          $"CREATE TABLE steps(tenant {tenantType},id INT,delta INT,PRIMARY KEY(tenant,id))"
          yield! inserts
          $"CREATE VIEW pairs AS {definition}" ]
        |> TestSupport.Sql.sessionWith
        |> _.Store

    let compositeWith tenantType definition =
        pairFixture tenantType "id,tenant" definition
            [ "INSERT INTO a VALUES (1,10,10),(1,20,20),(2,10,30),(2,20,40),(3,10,50)"
              "INSERT INTO b VALUES (1,10,100),(1,20,200),(2,10,300),(2,20,400),(4,10,600)"
              "INSERT INTO steps VALUES (1,10,1),(1,20,2),(2,10,3),(2,20,4),(3,10,5),(4,10,6)" ]

    let textPairs partnerKey definition =
        pairFixture "VARCHAR(12) COLLATE utf8mb4_0900_ai_ci" partnerKey definition
            [ "INSERT INTO a VALUES ('Café',10,10),('cafe',20,20),('delta',10,30),('delta',20,40),('echo',10,50)"
              "INSERT INTO b VALUES ('Café',10,100),('cafe',20,200),('delta',10,300),('delta',20,400),('foxtrot',10,600)"
              "INSERT INTO steps VALUES ('Café',10,1),('cafe',20,2),('delta',10,3),('delta',20,4),('echo',10,5),('foxtrot',10,6)" ]

    let composite = compositeWith "INT"

    let primaryDriver =
        [ "CREATE TABLE a(tenant INT,id INT,x INT,PRIMARY KEY(tenant,id))"
          "INSERT INTO a VALUES(1,10,10),(1,20,20),(2,10,30),(3,10,50)" ]

    let primarySteps =
        [ "CREATE TABLE steps(tenant INT,id INT,delta INT,PRIMARY KEY(tenant,id))"
          "INSERT INTO steps VALUES(1,10,1),(1,20,2),(2,10,3),(3,10,5),(4,10,6)" ]

    let secondaryPartner index driver steps =
        [ yield! driver
          $"CREATE TABLE b(pk INT PRIMARY KEY,tenant INT NOT NULL,id INT NOT NULL,y INT,{index})"
          "INSERT INTO b VALUES(11,1,10,100),(12,1,20,200),(21,2,10,300),(22,2,20,400),(41,4,10,600)"
          yield! steps
          "CREATE VIEW pairs AS SELECT a.tenant,a.id,x,y FROM a LEFT JOIN b ON a.tenant=b.tenant AND a.id=b.id" ]
        |> TestSupport.Sql.sessionWith
        |> _.Store

    let uniquePartner = secondaryPartner "UNIQUE KEY partner(id,tenant)"

    let updatePair column predicate =
        let amount = if column = "x" then "v.x+COALESCE(v.y,10)" else "v.y+COALESCE(v.x,10)"
        $"UPDATE pairs v JOIN steps s ON v.tenant=s.tenant AND s.id=v.id SET v.{column}={amount}+s.delta WHERE {predicate}"

    let contend definition column predicate heldKey shouldWait =
        let hold = $"UPDATE b SET y=y+7 WHERE id={heldKey}"
        let sql = $"UPDATE pairs d JOIN steps s ON d.rid=s.k SET d.{column}=d.{column}+s.delta WHERE {predicate}"
        let store, waited, result = race definition "REPEATABLE READ" hold sql
        Expect.equal result (Affected 1UL) sql
        Expect.equal waited shouldWait $"{definition}, {sql}, held key {heldKey}"
        let expected = (if heldKey = 1 then 107 else 100) + (if column = "y" then 1 else 0)
        Expect.equal (TestSupport.Sql.rows store "SELECT y FROM b WHERE id=1")
            [ [ Some(string expected) ] ] "the update observes the committed value after a wait"

    testList "outer view waits" [
        testCase "serializable writes to disjoint keys commit in either order across the view" <| fun _ ->
            let view = updatePair "x" "v.tenant=1 AND v.id=10"
            let other = "UPDATE b SET y=y+7 WHERE pk=12"
            for first, second in [ other, view; view, other ] do
                let store, waited, result =
                    runContended (uniquePartner primaryDriver primarySteps) "SERIALIZABLE"
                        (first, 1UL) "COMMIT" second
                Expect.isFalse waited second
                Expect.equal result (Affected 1UL) second
                Expect.equal (TestSupport.Sql.rows store "SELECT x FROM a WHERE tenant=1 AND id=10")
                    [ [ Some "111" ] ] "the joined update uses partner 11"
                Expect.equal (TestSupport.Sql.rows store "SELECT y FROM b WHERE pk=12")
                    [ [ Some "207" ] ] "the update to partner 12 survives both commits"

        testCase "a pending insert at the partner's unique secondary key supplies the joined value" <| fun _ ->
            let sql = updatePair "x" "v.tenant=3 AND v.id=10"
            let store, waited, result =
                runContended (uniquePartner primaryDriver primarySteps) "REPEATABLE READ"
                    ("INSERT INTO b VALUES(31,3,10,77)", 1UL) "COMMIT" sql
            Expect.equal result (Affected 1UL) sql
            Expect.equal (TestSupport.Sql.rows store "SELECT x FROM a WHERE tenant=3 AND id=10")
                [ [ Some "132" ] ] "read 77 from the committed partner"
            Expect.isTrue waited "wait for the pending (id,tenant) key"

        testCase "a secondary driver lookup opens the partner after the driver commits" <| fun _ ->
            let driver =
                [ "CREATE TABLE a(pa INT PRIMARY KEY,tenant INT NOT NULL,id INT NOT NULL,x INT,UNIQUE KEY a_lookup(tenant,id))"
                  "INSERT INTO a VALUES(101,1,10,10),(102,1,20,20),(103,2,10,30),(104,3,10,50)" ]
            let sql = updatePair "y" "v.tenant=4 AND v.id=10"
            for isolation in [ "REPEATABLE READ"; "READ COMMITTED" ] do
                let store, waited, result =
                    runContended (uniquePartner driver primarySteps) isolation
                        ("INSERT INTO a VALUES(105,4,10,88)", 1UL) "COMMIT" sql
                Expect.equal result (Affected 1UL) isolation
                Expect.isTrue waited isolation
                Expect.equal (TestSupport.Sql.rows store "SELECT y FROM b WHERE pk=41")
                    [ [ Some "694" ] ] "the new driver supplies x and the steps key"

        testCase "a secondary lookup on a table joined to the view waits for inserts and key moves" <| fun _ ->
            let steps =
                [ "CREATE TABLE steps(ps INT PRIMARY KEY,tenant INT NOT NULL,id INT NOT NULL,delta INT,UNIQUE KEY stepper(id,tenant))"
                  "INSERT INTO steps VALUES(101,1,10,1),(102,1,20,2),(103,2,10,3),(105,4,10,6)" ]
            let check isolation tenant hold finish affected expected =
                let sql = updatePair "x" $"v.tenant={tenant} AND v.id=10"
                let store, waited, result =
                    runContended (uniquePartner primaryDriver steps) isolation (hold, 1UL) finish sql
                Expect.equal result (Affected affected) hold
                Expect.isTrue waited hold
                Expect.equal (TestSupport.Sql.rows store $"SELECT x FROM a WHERE tenant={tenant} AND id=10")
                    [ [ Some expected ] ] finish

            let move = "UPDATE steps SET tenant=8 WHERE tenant=1 AND id=10"
            check "REPEATABLE READ" 3 "INSERT INTO steps VALUES(108,3,10,88)" "COMMIT" 1UL "148"
            check "READ COMMITTED" 1 move "COMMIT" 0UL "10"
            check "REPEATABLE READ" 1 move "ROLLBACK" 1UL "111"

        testCase "a secondary miss protects the insertion gap only at stronger isolation" <| fun _ ->
            let hold = updatePair "x" "v.tenant=3 AND v.id=10"
            for isolation, protectsGap in [ "REPEATABLE READ", true; "READ COMMITTED", false ] do
                let store, waited, result =
                    runContended (uniquePartner primaryDriver primarySteps) isolation
                        (hold, 1UL) "COMMIT" "INSERT INTO b VALUES(31,3,10,77)"
                Expect.equal waited protectsGap isolation
                Expect.equal result (Affected 1UL) isolation
                Expect.equal (TestSupport.Sql.rows store "SELECT x FROM a WHERE tenant=3 AND id=10")
                    [ [ Some "65" ] ] "the owner used the missing partner before the insert"

        testCase "a composite secondary lookup skips rows that only match the first column" <| fun _ ->
            let sql = updatePair "x" "v.tenant=1 AND v.id=10"
            for keys in [ "KEY by_match(id,tenant)"; "KEY by_id(id),KEY by_match(id,tenant)" ] do
                let _, waited, result =
                    runContended (secondaryPartner keys primaryDriver primarySteps) "REPEATABLE READ"
                        ("UPDATE b SET y=y+7 WHERE pk=21", 1UL) "COMMIT" sql
                Expect.equal result (Affected 1UL) sql
                Expect.isFalse waited keys

        testCase "a nonunique secondary lookup updates each matching primary key after a wait" <| fun _ ->
            let keys = "KEY partner(id DESC,tenant)"
            let steps = "INSERT INTO b VALUES(15,1,10,90)" :: primarySteps
            let sql = updatePair "y" "v.tenant=1 AND v.id=10"
            let store, waited, result =
                runContended (secondaryPartner keys primaryDriver steps) "READ COMMITTED"
                    ("INSERT INTO b VALUES(16,1,10,66)", 1UL) "COMMIT" sql
            Expect.isTrue waited "the third matching row was still pending"
            Expect.equal result (Affected 3UL) sql
            Expect.equal (TestSupport.Sql.rows store "SELECT pk,y FROM b WHERE tenant=1 AND id=10 ORDER BY pk")
                [ [ Some "11"; Some "111" ]; [ Some "15"; Some "101" ]; [ Some "16"; Some "77" ] ]
                "each stored row is updated once"

        testCase "both components use the full primary key in physical index order" <| fun _ ->
            for definition in
                [ "SELECT tenant,id,x,y FROM a LEFT JOIN b USING(tenant,id)"
                  "SELECT tenant,id,x,y FROM b NATURAL RIGHT JOIN a"
                  "SELECT a.tenant,a.id,x,y FROM a LEFT JOIN b ON b.id=a.id AND a.tenant=b.tenant" ] do
                for column in [ "x"; "y" ] do
                    for hold, wait, expected in
                        [ "UPDATE b SET y=y+7 WHERE tenant=2 AND id=10", false, "111"
                          "UPDATE a SET x=x+7 WHERE tenant=1 AND id=20", false, "111"
                          "UPDATE b SET y=y+7 WHERE tenant=1 AND id=10", true, "118" ] do
                        let sql = updatePair column "v.tenant=1 AND v.id=10"
                        let store, waited, result = runContended (composite definition) "REPEATABLE READ" (hold, 1UL) "COMMIT" sql
                        Expect.equal waited wait $"{definition}, {hold}, {sql}"
                        Expect.equal result (Affected 1UL) sql
                        let table = if column = "x" then "a" else "b"
                        Expect.equal (TestSupport.Sql.rows store $"SELECT {column} FROM {table} WHERE tenant=1 AND id=10")
                            [ [ Some expected ] ] sql

        testCase "typed keys propagate through the joining table without locking a different tenant" <| fun _ ->
            let definition = "SELECT tenant,id,x,y FROM a LEFT JOIN b USING(tenant,id)"
            for kind, first, second in
                [ "INT UNSIGNED", "1", "2"
                  "DECIMAL(8,2)", "1.00", "2.00"
                  "VARCHAR(6) COLLATE utf8mb4_bin", "'1'", "'2'"
                  "VARBINARY(6)", "X'31'", "X'32'" ] do
                for column in [ "x"; "y" ] do
                    let sql = updatePair column $"s.tenant={first} AND s.id=10"
                    for tenant, expected in [ second, false; first, true ] do
                        let hold = $"UPDATE b SET y=y+7 WHERE tenant={tenant} AND id=10"
                        let store = compositeWith kind definition
                        let _, waited, result = runContended store "REPEATABLE READ" (hold, 1UL) "COMMIT" sql
                        Expect.equal waited expected $"{kind}, {hold}, {sql}"
                        Expect.equal result (Affected 1UL) sql

        testCase "a text prefix follows every equivalent tenant spelling and refreshes its joined rows" <| fun _ ->
            let definition = "SELECT a.tenant,a.id,x,y FROM a LEFT JOIN b ON b.id=a.id AND a.tenant=b.tenant"
            let sql = updatePair "x" "v.tenant='CAFE'"
            for isolation in [ "REPEATABLE READ"; "READ COMMITTED" ] do
                for hold, wait, second in
                    [ "UPDATE steps SET delta=delta+7 WHERE tenant='Café' AND id=20", true, "229"
                      "UPDATE b SET y=y+7 WHERE tenant='Café' AND id=20", true, "229"
                      "UPDATE a SET x=x+7 WHERE tenant='delta' AND id=10", false, "222"
                      "UPDATE b SET y=y+7 WHERE tenant='delta' AND id=10", false, "222" ] do
                    let store = textPairs "id,tenant" definition
                    let _, waited, result = runContended store isolation (hold, 1UL) "COMMIT" sql
                    Expect.equal waited wait $"{isolation}, {hold}"
                    Expect.equal result (Affected 2UL) sql
                    Expect.equal (TestSupport.Sql.rows store "SELECT x FROM a WHERE tenant='CAFE' ORDER BY id")
                        [ [ Some "111" ]; [ Some second ] ] hold

        testCase "a text prefix waits for incoming rows and protects the gap up to the next tenant" <| fun _ ->
            let definition = "SELECT a.tenant,a.id,x,y FROM a LEFT JOIN b ON b.id=a.id AND a.tenant=b.tenant"
            let fixture () = textPairs "id,tenant" definition
            for isolation, wait, count, expected in
                [ "REPEATABLE READ", true, 1UL, "652"
                  "READ COMMITTED", false, 0UL, "46" ] do
                let incoming = "INSERT INTO a VALUES ('foxtrot',10,46)"
                let sql = updatePair "x" "v.tenant='foxtrot'"
                let store, waited, changed = runContended (fixture ()) isolation (incoming, 1UL) "COMMIT" sql
                Expect.equal waited wait isolation
                Expect.equal changed (Affected count) sql
                Expect.equal (TestSupport.Sql.rows store "SELECT x FROM a WHERE tenant='foxtrot'") [ [ Some expected ] ] sql

                let hold = updatePair "x" "v.tenant='CAFE'"
                for key, blocked in [ "'CAFE',15", wait; "'delta',5", wait; "'delta',15", false ] do
                    let insert = $"INSERT INTO a VALUES({key},123)"
                    let _, waited, changed = runContended (fixture ()) isolation (hold, 2UL) "COMMIT" insert
                    Expect.equal waited blocked $"{isolation}, {insert}"
                    Expect.equal changed (Affected 1UL) insert

        testCase "binary and unsigned prefixes use both parts for each dependent lookup" <| fun _ ->
            let definition = "SELECT a.tenant,a.id,x,y FROM a LEFT JOIN b ON b.id=a.id AND a.tenant=b.tenant"
            for kind, key in [ "VARBINARY(6)", "X'31'"; "INT UNSIGNED", "1" ] do
                let hold = $"UPDATE steps SET delta=delta+7 WHERE tenant={key} AND id=20"
                let sql = updatePair "x" $"s.tenant={key}"
                let store, waited, changed = runContended (compositeWith kind definition) "REPEATABLE READ" (hold, 1UL) "COMMIT" sql
                Expect.isTrue waited kind
                Expect.equal changed (Affected 2UL) sql
                Expect.equal (TestSupport.Sql.rows store $"SELECT x FROM a WHERE tenant={key} ORDER BY id")
                    [ [ Some "111" ]; [ Some "229" ] ] sql

        testCase "partial view keys probe both joined tables for each matching driver" <| fun _ ->
            let definition = "SELECT a.tenant,a.id,x,y,b.tenant AS bt FROM a LEFT JOIN b ON b.id=a.id AND a.tenant=b.tenant"
            for isolation in [ "REPEATABLE READ"; "READ COMMITTED" ] do
                for tenant, id, predicate, count, expected in
                    [ 1, 20, "v.tenant=1", 2UL, "229"
                      3, 10, "v.bt IS NULL AND v.id=10", 1UL, "72" ] do
                    let hold = $"UPDATE steps SET delta=delta+7 WHERE tenant={tenant} AND id={id}"
                    let sql = updatePair "x" predicate
                    let store, waited, result = runContended (composite definition) isolation (hold, 1UL) "COMMIT" sql
                    Expect.isTrue waited $"{isolation}, {hold}, {sql}"
                    Expect.equal result (Affected count) sql
                    Expect.equal (TestSupport.Sql.rows store $"SELECT x FROM a WHERE tenant={tenant} AND id={id}")
                        [ [ Some expected ] ] sql

                for column in [ "x"; "y" ] do
                    for tenant, expected in [ 1, true; 2, false ] do
                        let hold = $"UPDATE b SET y=y+7 WHERE tenant={tenant} AND id=10"
                        let sql = updatePair column "v.tenant=1"
                        let _, waited, result = runContended (composite definition) isolation (hold, 1UL) "COMMIT" sql
                        Expect.equal waited expected $"{isolation}, {hold}, {sql}"
                        Expect.equal result (Affected 2UL) sql

        testCase "each row of a view prefix can drive its own partial partner lookup" <| fun _ ->
            let definition = "SELECT a.tenant,a.id,x,y FROM a LEFT JOIN b ON b.id=a.id"
            let sql = updatePair "y" "v.tenant='CAFE'"
            for isolation in [ "REPEATABLE READ"; "READ COMMITTED" ] do
                for id, wait, count, expected in [ 10, true, 6UL, "91"; 20, true, 6UL, "102"; 30, false, 5UL, "80" ] do
                    let hold = $"INSERT INTO b VALUES ('xxx',{id},80)"
                    let store = textPairs "id,tenant" definition
                    let _, waited, result = runContended store isolation (hold, 1UL) "COMMIT" sql
                    Expect.equal waited wait $"{isolation}, {hold}"
                    Expect.equal result (Affected count) sql
                    Expect.equal (TestSupport.Sql.rows store "SELECT y FROM b WHERE tenant='xxx'") [ [ Some expected ] ] hold

        testCase "a moved view key waits for its new partner only after the move commits" <| fun _ ->
            let definition = "SELECT a.tenant,a.id,x,y FROM a LEFT JOIN b ON a.id=b.id"
            let sql = updatePair "y" "v.tenant='CAFE'"
            for isolation in [ "REPEATABLE READ"; "READ COMMITTED" ] do
                for finish, wait, count, expected in [ "COMMIT", true, 4UL, "108"; "ROLLBACK", false, 5UL, "80" ] do
                    let store = textPairs "id,tenant" definition
                    run (create 1 store) "INSERT INTO steps VALUES('cafe',30,8)" |> ignore
                    let beginChange id sql = run (run (create id store) "BEGIN") sql
                    let move = beginChange 2 "UPDATE a SET id=30 WHERE tenant='cafe' AND id=20"
                    let insert = beginChange 3 "INSERT INTO b VALUES('xxx',30,80)"
                    let waiter = connection store isolation 4
                    let pending = Threading.Tasks.Task.Run(fun () -> handle waiter sql |> snd)
                    let waitsFor (owner: Session) =
                        let id = owner.Tx.Value.Snapshot.TransactionLocks.Value.Owner
                        observeLockWaitWhere store pending 3.0 (fun edge -> edge.Blockers.Contains id)
                    let first = waitsFor move
                    run move finish |> ignore
                    let second = waitsFor insert
                    run insert "COMMIT" |> ignore
                    Expect.isTrue (pending.Wait(TimeSpan.FromSeconds 5.)) sql
                    Expect.equal first (true, true) $"the driver is pending at {isolation}"
                    Expect.equal second (true, wait) $"{isolation}, {finish}"
                    Expect.equal pending.Result (Affected count) sql
                    Expect.equal (TestSupport.Sql.rows store "SELECT y FROM b WHERE tenant='xxx'") [ [ Some expected ] ] finish

        testCase "partial view keys distinguish an index prefix from alternative complete keys" <| fun _ ->
            for condition, column, hold, wait, count in
                [ "b.id=a.id", "x", "UPDATE b SET y=y+7 WHERE tenant=1 AND id=10", true, 1UL
                  "b.id=a.id", "y", "UPDATE b SET y=y+7 WHERE tenant=1 AND id=20", false, 3UL
                  "b.id=a.id AND a.tenant=b.tenant+0", "y", "UPDATE a SET x=x+7 WHERE tenant=1 AND id=10", true, 1UL
                  "b.id=a.id AND (b.tenant=a.tenant OR b.tenant=2)", "y", "UPDATE b SET y=y+7 WHERE tenant=4 AND id=10", false, 2UL ] do
                let definition = $"SELECT a.tenant,a.id,x,y FROM a LEFT JOIN b ON {condition}"
                let sql = updatePair column "v.tenant=1 AND v.id=10"
                let store, waited, result = runContended (composite definition) "READ COMMITTED" (hold, 1UL) "COMMIT" sql
                Expect.equal waited wait $"{hold}, {condition}, {sql}"
                Expect.equal result (Affected count) sql
                let table = if column = "x" then "a" else "b"
                let expected = if wait then "118" else "111"
                Expect.equal (TestSupport.Sql.rows store $"SELECT {column} FROM {table} WHERE tenant=1 AND id=10")
                    [ [ Some expected ] ] sql

        testCase "a pending insert into a view prefix depends on which input drives the update" <| fun _ ->
            let direct = "SELECT a.tenant,a.id,x,y FROM a LEFT JOIN b ON b.id=a.id AND a.tenant=b.tenant"
            let prefix = "SELECT a.tenant,a.id,x,y FROM a LEFT JOIN b ON b.id=a.id"
            for isolation, wait, affected, expected in
                [ "REPEATABLE READ", true, 1UL, "652"
                  "READ COMMITTED", false, 0UL, "46" ] do
                let driver = "INSERT INTO a VALUES(4,10,46)"
                let sql = updatePair "x" "v.tenant=4"
                let store, waited, result = runContended (composite direct) isolation (driver, 1UL) "COMMIT" sql
                Expect.equal waited wait $"{isolation}, {driver}, {sql}"
                Expect.equal result (Affected affected) sql
                Expect.equal (TestSupport.Sql.rows store "SELECT x FROM a WHERE tenant=4 AND id=10")
                    [ [ Some expected ] ] sql

                let partner = "INSERT INTO b VALUES(3,10,91)"
                let sql = updatePair "y" "v.tenant=1 AND v.id=10"
                let store, waited, result = runContended (composite prefix) isolation (partner, 1UL) "COMMIT" sql
                Expect.isTrue waited $"{isolation}, {partner}, {sql}"
                Expect.equal result (Affected 4UL) sql
                Expect.equal (TestSupport.Sql.rows store "SELECT y FROM b WHERE tenant=3 AND id=10")
                    [ [ Some "102" ] ] sql

        testCase "a pending composite partner is resolved before assigning either component" <| fun _ ->
            let definition = "SELECT a.tenant,a.id,x,y FROM a LEFT JOIN b ON b.id=a.id AND a.tenant=b.tenant"
            for isolation in [ "REPEATABLE READ"; "READ COMMITTED" ] do
                for hold, finish, expectedX, expectedY in
                    [ "INSERT INTO b VALUES(3,10,500)", "COMMIT", "555", Some "555"
                      "INSERT INTO b VALUES(3,10,500)", "ROLLBACK", "65", None
                      "UPDATE b SET tenant=3 WHERE tenant=4 AND id=10", "COMMIT", "655", Some "655" ] do
                    for column in [ "x"; "y" ] do
                        let sql = updatePair column "v.tenant=3 AND v.id=10"
                        let store, waited, result = runContended (composite definition) isolation (hold, 1UL) finish sql
                        Expect.isTrue waited $"{isolation}, {hold}, {finish}, {sql}"
                        let affected = if column = "y" && expectedY.IsNone then 0UL else 1UL
                        Expect.equal result (Affected affected) sql
                        let table, expected = if column = "x" then "a", Some expectedX else "b", expectedY
                        Expect.equal (TestSupport.Sql.rows store $"SELECT {column} FROM {table} WHERE tenant=3 AND id=10")
                            (expected |> Option.toList |> List.map (fun value -> [ Some value ])) sql

        testCase "repeatable read retains the missing composite partner gap and read committed releases it" <| fun _ ->
            let definition = "SELECT a.tenant,a.id,x,y FROM a LEFT JOIN b ON b.id=a.id AND a.tenant=b.tenant"
            for column, affected in [ "x", 1UL; "y", 0UL ] do
                let hold = updatePair column "v.tenant=3 AND v.id=10"
                for isolation, id, expected in
                    [ "REPEATABLE READ", 10, true
                      "REPEATABLE READ", 20, false
                      "READ COMMITTED", 10, false ] do
                    let sql = $"INSERT INTO b VALUES(3,{id},900)"
                    let _, waited, result = runContended (composite definition) isolation (hold, affected) "COMMIT" sql
                    Expect.equal waited expected $"{isolation}, {hold}, {sql}"
                    Expect.equal result (Affected 1UL) sql

        testCase "read and write claims follow the preserved key" <| fun _ ->
            for definition in
                [ "SELECT id AS rid,x,y FROM a LEFT JOIN b USING(id)"
                  "SELECT id AS rid,x,y FROM b NATURAL RIGHT JOIN a"
                  "SELECT a.id AS rid,x,y FROM a LEFT JOIN b ON b.id=a.id" ] do
                for column in [ "x"; "y" ] do
                    contend definition column "d.rid=1" 1 true
                    contend definition column "d.rid=1" 2 false

        testCase "simple projections keep a point lookup through an external equality" <| fun _ ->
            for definition in
                [ "SELECT id AS rid,x,y FROM a LEFT JOIN (SELECT id,y FROM b WHERE y>0) s USING(id)"
                  "SELECT id AS rid,x,y FROM (SELECT id,y FROM b) s RIGHT JOIN a USING(id)"
                  "SELECT a.id AS rid,x,y FROM a LEFT JOIN (SELECT id AS bid,y FROM b) s ON a.id=s.bid" ] do
                contend definition "x" "s.k=1" 1 true
                contend definition "x" "s.k=1" 2 false

        testCase "materialization protects the input rows consumed by the derived table" <| fun _ ->
            let source select = $"SELECT id AS rid,x,y FROM a LEFT JOIN ({select}) s USING(id)"
            contend (source "SELECT id,MAX(y) AS y FROM b GROUP BY id") "x" "d.rid=1" 2 true
            contend (source "SELECT id,y FROM b LIMIT 1") "x" "d.rid=1" 1 true
            contend (source "SELECT id,y FROM b LIMIT 1") "x" "d.rid=1" 2 false

        testCase "READ COMMITTED refreshes an optional partner before reading its value" <| fun _ ->
            for source, key, shouldWait, affected, expected in
                [ "b", 1, true, 1UL, "117"
                  "(SELECT id,y FROM b) s", 1, true, 1UL, "117"
                  "b", 4, true, 0UL, "10"
                  "(SELECT id,y FROM b) s", 4, false, 0UL, "10" ] do
                let definition = $"SELECT id,x,y FROM a LEFT JOIN {source} USING(id)"
                let hold = $"UPDATE b SET y=y+7 WHERE id={key}"
                let sql = $"UPDATE pairs d JOIN steps g ON g.k=d.id SET d.x=d.x+COALESCE(d.y,10) WHERE d.id={key}"
                let store, waited, result = race definition "READ COMMITTED" hold sql
                Expect.equal waited shouldWait $"{source}, {sql}"
                Expect.equal result (Affected affected) sql
                Expect.equal (TestSupport.Sql.rows store "SELECT x FROM a WHERE id=1")
                    [ [ Some expected ] ] "only a matching driver probes the derived partner"

        testCase "a pending insert or key move can fill a missing outer partner" <| fun _ ->
            let definition = "SELECT id,x,y FROM a LEFT JOIN b USING(id)"
            let sql = "UPDATE pairs d JOIN steps g ON g.k=d.id SET d.x=d.x+COALESCE(d.y,10) WHERE d.id=3"
            for hold, expected in [ "INSERT INTO b VALUES(3,300)", "330"; "UPDATE b SET id=3 WHERE id=4", "430" ] do
                let store, waited, result = race definition "REPEATABLE READ" hold sql
                Expect.isTrue waited hold
                Expect.equal result (Affected 1UL) sql
                Expect.equal (TestSupport.Sql.rows store "SELECT x FROM a WHERE id=3")
                    [ [ Some expected ] ] "the refreshed lookup sees the incoming row"
    ]

let tests =
    testList
        "Transactions"
        [ testCase "transaction rebases retain concurrent table statistics refreshes"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let mutable writer = create 1 store
              let runWriter sql =
                  let next, result = handle writer sql
                  writer <- next
                  match result with
                  | Err(code, message) -> failtestf "%s failed: %d %s" sql code message
                  | _ -> ()

              runWriter "CREATE TABLE refreshed_stats (id BIGINT UNSIGNED AUTO_INCREMENT PRIMARY KEY)"
              runWriter "BEGIN"
              runWriter "INSERT INTO refreshed_stats VALUES (NULL)"

              let analyzer = create 2 store
              match handle analyzer "ANALYZE TABLE refreshed_stats" |> snd with
              | Err(code, message) -> failtestf "ANALYZE TABLE failed: %d %s" code message
              | _ -> ()

              let statistics () =
                  store.Catalog
                  |> Map.find Fsdb.Storage.defaultDatabase
                  |> Map.find "refreshed_stats"
                  |> _.Statistics

              let refreshed = statistics ()
              Expect.isSome refreshed "ANALYZE TABLE publishes statistics"
              runWriter "COMMIT"
              Expect.equal (statistics ()) refreshed "the transaction does not discard the concurrent refresh"

          testCase "foreign_key_checks=0 transactions keep inserting rows whose parents do not exist yet"
          <| fun _ ->
              let mutable session = create 1 (Fsdb.Storage.create ())
              let run sql =
                  let next, result = handle session sql
                  session <- next
                  result
              for sql in
                  [ "CREATE DATABASE fk_off"
                    "USE fk_off"
                    "SET foreign_key_checks = 0"
                    "CREATE TABLE parent (id BIGINT UNSIGNED PRIMARY KEY)"
                    "CREATE TABLE child (id BIGINT UNSIGNED NOT NULL AUTO_INCREMENT PRIMARY KEY, parent_id BIGINT UNSIGNED NOT NULL, CONSTRAINT child_parent FOREIGN KEY (parent_id) REFERENCES parent (id))"
                    "BEGIN"
                    "INSERT INTO child VALUES (1, 10)"
                    "INSERT INTO child VALUES (2, 20)"
                    "INSERT INTO child (parent_id) VALUES (30)"
                    "COMMIT" ] do
                  match run sql with
                  | Err(code, message) -> failtestf "%s failed: %d %s" sql code message
                  | _ -> ()

              Expect.equal (run "SELECT id, parent_id FROM child ORDER BY id")
                  (ResultSet([ "id"; "parent_id" ], [ [ Some "1"; Some "10" ]; [ Some "2"; Some "20" ]; [ Some "3"; Some "30" ] ]))
                  "MySQL accepts orphaned children while checks are off"

          testCase "a parent deleted by another session still conflicts with a pending child insert"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let mutable writer = create 1 store
              let runWriter sql =
                  let next, result = handle writer sql
                  writer <- next
                  result
              for sql in
                  [ "CREATE DATABASE fk_race"
                    "USE fk_race"
                    "CREATE TABLE parent (id BIGINT UNSIGNED PRIMARY KEY)"
                    "CREATE TABLE child (id BIGINT UNSIGNED NOT NULL AUTO_INCREMENT PRIMARY KEY, parent_id BIGINT UNSIGNED NOT NULL, CONSTRAINT child_parent FOREIGN KEY (parent_id) REFERENCES parent (id))"
                    "INSERT INTO parent VALUES (1), (2)"
                    "BEGIN"
                    "INSERT INTO child (parent_id) VALUES (1)" ] do
                  match runWriter sql with
                  | Err(code, message) -> failtestf "%s failed: %d %s" sql code message
                  | _ -> ()

              let deleter = create 2 store
              let deleter, _ = handle deleter "USE fk_race"
              match handle deleter "DELETE FROM parent WHERE id = 1" |> snd with
              | Err(code, message) -> failtestf "the parent delete failed: %d %s" code message
              | _ -> ()

              let outcomes = [ runWriter "INSERT INTO child (parent_id) VALUES (2)"; runWriter "COMMIT" ]
              Expect.isTrue
                  (outcomes |> List.exists (function Err(1205, _) -> true | _ -> false))
                  (sprintf "the orphaning merge is refused, got %A" outcomes)

          testCase "a long transaction and autocommit writers share one AUTO_INCREMENT sequence"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let mutable writer = create 1 store
              let runWriter sql =
                  match handle writer sql with
                  | _, Err(code, message) -> failtestf "%s failed: %d %s" sql code message
                  | next, result ->
                      writer <- next
                      result

              for sql in
                  [ "CREATE DATABASE seq"
                    "USE seq"
                    "CREATE TABLE parent (id BIGINT UNSIGNED PRIMARY KEY)"
                    "INSERT INTO parent VALUES (1)"
                    "CREATE TABLE item (id BIGINT UNSIGNED AUTO_INCREMENT PRIMARY KEY, parent_id BIGINT UNSIGNED NOT NULL, label VARCHAR(10) NOT NULL, UNIQUE KEY (label), CONSTRAINT item_parent FOREIGN KEY (parent_id) REFERENCES parent (id))"
                    "BEGIN" ] do
                  runWriter sql |> ignore

              // Autocommit writers run beside the open transaction; a row-lock
              // stripe they share with it only delays them until COMMIT.
              let autocommitInsert connectionId label =
                  Threading.Tasks.Task.Run(fun () ->
                      let session, _ = handle (create connectionId store) "USE seq"
                      handle session (sprintf "INSERT INTO item (parent_id, label) VALUES (1, '%s')" label) |> snd)

              let others =
                  [ for index in 1 .. 30 do
                        runWriter (sprintf "INSERT INTO item (parent_id, label) VALUES (1, 'tx%d')" index) |> ignore
                        if index % 10 = 0 then
                            let task = autocommitInsert (index + 1) (sprintf "auto%d" index)
                            task.Wait(TimeSpan.FromMilliseconds 200.) |> ignore
                            yield task ]

              runWriter "COMMIT" |> ignore

              for task in others do
                  Expect.isTrue (task.Wait(TimeSpan.FromSeconds 30.)) "every autocommit insert finishes after COMMIT"
                  Expect.equal task.Result (Affected 1UL) "autocommit insert"

              let _, counts = handle writer "SELECT COUNT(*), COUNT(DISTINCT id), MAX(id) FROM item"
              Expect.equal counts (ResultSet([ "COUNT(*)"; "COUNT(DISTINCT id)"; "MAX(id)" ], [ [ Some "33"; Some "33"; Some "33" ] ])) "33 distinct sequential ids"

              let writerAfter, inserted = handle writer "INSERT INTO item (parent_id, label) VALUES (1, 'next')"
              Expect.equal inserted (Affected 1UL) "follow-up insert"
              let _, next = handle writerAfter "SELECT id FROM item WHERE label = 'next'"
              Expect.equal next (ResultSet([ "id" ], [ [ Some "34" ] ])) "the sequence continues after every writer"

          testCase "fulltext transaction reads exclude pending document replacements"
          <| fun _ ->
              for parser, oldTerm, newTerm in [ "", "orchard", "cobalt"; " WITH PARSER ngram", "生日", "中文" ] do
                  for mutation in [ $"INSERT INTO docs VALUES(4,'{oldTerm}')"; $"UPDATE docs SET body='{newTerm}' WHERE id=1"; $"UPDATE docs SET body='{oldTerm} changed' WHERE id=1" ] do
                      let store = Fsdb.Storage.create ()
                      let mutable session = create 1 store
                      let query sql =
                          let next, result = handle session sql
                          session <- next
                          result
                      query ("CREATE TABLE docs(id INT PRIMARY KEY, body TEXT, FULLTEXT KEY ft(body)" + parser + ")") |> ignore
                      query ($"INSERT INTO docs VALUES(1,'{oldTerm}'),(2,'{oldTerm}'),(3,'{newTerm}')") |> ignore
                      query "BEGIN" |> ignore
                      query "SAVEPOINT original" |> ignore
                      query mutation |> ignore
                      let expected = if mutation.StartsWith "INSERT" then [ [ Some "1" ]; [ Some "2" ] ] else [ [ Some "2" ] ]
                      for mode in [ "IN NATURAL LANGUAGE MODE"; "IN BOOLEAN MODE"; "WITH QUERY EXPANSION" ] do
                          match query ($"SELECT id FROM docs WHERE MATCH(body) AGAINST('{oldTerm}' {mode}) ORDER BY id") with
                          | ResultSet(_, rows) -> Expect.equal rows expected (mutation + " " + mode)
                          | other -> failtestf "MATCH query: %A" other
                      query "ROLLBACK TO original" |> ignore
                      match query ($"SELECT id FROM docs WHERE MATCH(body) AGAINST('{oldTerm}' IN BOOLEAN MODE) ORDER BY id") with
                      | ResultSet(_, rows) -> Expect.equal rows [ [ Some "1" ]; [ Some "2" ] ] "savepoint restores documents"
                      | other -> failtestf "MATCH after rollback: %A" other
                      query "ROLLBACK" |> ignore

          testCase "repeatable read fulltext excludes concurrently replaced documents"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let mutable writer = create 1 store
              let write sql =
                  let next, result = handle writer sql
                  writer <- next
                  result
              write "CREATE TABLE docs(id INT PRIMARY KEY, body TEXT, FULLTEXT KEY ft(body))" |> ignore
              write "INSERT INTO docs VALUES(1,'orchard'),(2,'orchard'),(3,'cobalt')" |> ignore
              let reader, _ = handle (create 2 store) "BEGIN"
              let reader, _ = handle reader "SELECT * FROM docs"
              write "UPDATE docs SET body='cobalt' WHERE id=1" |> ignore
              match handle reader "SELECT id FROM docs WHERE MATCH(body) AGAINST('orchard' IN BOOLEAN MODE) ORDER BY id" |> snd with
              | ResultSet(_, rows) -> Expect.equal rows [ [ Some "2" ] ] "old rows cannot retain superseded postings"
              | other -> failtestf "MATCH after concurrent update: %A" other
              handle reader "ROLLBACK" |> ignore

          testCase "fulltext projections share document visibility across indexes"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let mutable session = create 1 store
              let query sql =
                  let next, result = handle session sql
                  session <- next
                  result
              query "CREATE TABLE docs(id INT PRIMARY KEY,body TEXT,other TEXT,extra INT,FULLTEXT KEY ft(body),FULLTEXT KEY other_ft(other))" |> ignore
              query "INSERT INTO docs VALUES(1,'orchard','forest',0),(2,'orchard','ocean',0),(3,'cobalt','ocean',0)" |> ignore
              query "BEGIN" |> ignore
              for mutation, expected in
                  [ "UPDATE docs SET extra=1 WHERE id=1", "1"
                    "UPDATE docs SET body=body WHERE id=1", "1"
                    "UPDATE docs SET body='cobalt' WHERE id=1", "0"
                    "UPDATE docs SET body='orchard' WHERE id=1", "0" ] do
                  query mutation |> ignore
                  match query "SELECT MATCH(other) AGAINST('forest' IN BOOLEAN MODE)>0 FROM docs WHERE id=1" with
                  | ResultSet(_, rows) -> Expect.equal rows [ [ Some expected ] ] mutation
                  | other -> failtestf "MATCH projection: %A" other
              query "ROLLBACK" |> ignore

          testCase "read uncommitted fulltext excludes another connection's pending text"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let mutable writer = create 1 store
              let write sql =
                  let next, result = handle writer sql
                  writer <- next
                  result
              write "CREATE TABLE docs(id INT PRIMARY KEY,body TEXT,FULLTEXT KEY ft(body))" |> ignore
              write "INSERT INTO docs VALUES(1,'orchard'),(2,'orchard'),(3,'cobalt')" |> ignore
              write "BEGIN" |> ignore
              write "UPDATE docs SET body='cobalt' WHERE id=1" |> ignore
              let reader, _ = handle (create 2 store) "SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED"
              let reader, _ = handle reader "BEGIN"
              match handle reader "SELECT body,MATCH(body) AGAINST('orchard' IN BOOLEAN MODE)>0,MATCH(body) AGAINST('cobalt' IN BOOLEAN MODE)>0 FROM docs WHERE id=1" |> snd with
              | ResultSet(_, rows) -> Expect.equal rows [ [ Some "cobalt"; Some "0"; Some "0" ] ] "ordinary pending text has no searchable document"
              | other -> failtestf "dirty-read MATCH: %A" other
              handle reader "ROLLBACK" |> ignore
              write "ROLLBACK" |> ignore

          testCase "fulltext write predicates exclude pending document replacements"
          <| fun _ ->
              for parser, oldTerm, newTerm in [ "", "orchard", "cobalt"; " WITH PARSER ngram", "生日", "中文" ] do
                  for mutation, expected in
                      [ $"UPDATE docs SET id=id+10 WHERE MATCH(body) AGAINST('{oldTerm}' IN BOOLEAN MODE)", [ "1"; "3"; "12" ]
                        $"DELETE FROM docs WHERE MATCH(body) AGAINST('{newTerm}' IN BOOLEAN MODE)", [ "1"; "2" ] ] do
                      let store = Fsdb.Storage.create ()
                      let mutable session = create 1 store
                      let query sql =
                          let next, result = handle session sql
                          session <- next
                          result
                      query ("CREATE TABLE docs(id INT PRIMARY KEY,body TEXT,FULLTEXT KEY ft(body)" + parser + ")") |> ignore
                      query ($"INSERT INTO docs VALUES(1,'{oldTerm}'),(2,'{oldTerm}'),(3,'{newTerm}')") |> ignore
                      query "BEGIN" |> ignore
                      query ($"UPDATE docs SET body='{newTerm} orange' WHERE id=1") |> ignore
                      query mutation |> ignore
                      match query "SELECT id FROM docs ORDER BY id" with
                      | ResultSet(_, rows) -> Expect.equal rows (expected |> List.map (fun id -> [ Some id ])) mutation
                      | other -> failtestf "rows after MATCH mutation: %A" other
                      query "ROLLBACK" |> ignore

          fullTextWriteWaits
          sharedReadWaits
          outerViewWaits

          testCase "BEGIN defers the private catalog until the first database statement"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let setup = create 1 store
              let setup, _ = handle setup "CREATE TABLE deferred_view (id INT PRIMARY KEY)"
              let reader, _ = handle (create 2 store) "BEGIN"

              match reader.Tx with
              | Some transaction ->
                  Expect.isFalse transaction.Seeded "the consistent view is still deferred"
                  Expect.isTrue (obj.ReferenceEquals(transaction.Snapshot.Databases, reader.Store.Databases)) "the provisional context shares the live catalog"
              | None -> failtest "expected an open transaction"

              handle setup "INSERT INTO deferred_view VALUES (1)" |> ignore
              let reader, result = handle reader "SELECT id FROM deferred_view"

              match result with
              | ResultSet(_, [ [ Some "1" ] ]) -> ()
              | other -> failtestf "expected the first read to capture the committed row, got %A" other

              match reader.Tx with
              | Some transaction ->
                  Expect.isTrue transaction.Seeded "the first database statement seeds the view"
                  Expect.isFalse (obj.ReferenceEquals(transaction.Snapshot.Databases, reader.Store.Databases)) "the seeded view owns private database cells"
              | None -> failtest "expected the transaction to remain open"

          testCase "a write inside BEGIN...COMMIT is invisible to another connection until commit"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let session = create 1 store
              let session, _ = handle session "CREATE TABLE tx_t (id INT)"
              let session, _ = handle session "BEGIN"
              let session, _ = handle session "INSERT INTO tx_t VALUES (1)"
              let other = create 2 store

              match handle other "SELECT id FROM tx_t" |> snd with
              | ResultSet(_, []) -> ()
              | result -> failtestf "expected no rows visible before commit, got %A" result

              let session, _ = handle session "COMMIT"
              ignore session

              match handle other "SELECT id FROM tx_t" |> snd with
              | ResultSet(_, [ [ Some "1" ] ]) -> ()
              | result -> failtestf "expected the committed row, got %A" result

          testCase "READ COMMITTED refreshes nonlocking reads and retains own writes"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let writer = create 1 store
              let writer, _ = handle writer "CREATE TABLE tx_rc (id INT PRIMARY KEY)"
              let writer, configured = handle writer "SET SESSION TRANSACTION ISOLATION LEVEL READ COMMITTED"
              Expect.equal configured (Affected 0UL) "READ COMMITTED is configured"
              let writer, started = handle writer "BEGIN"
              Expect.equal started (Affected 0UL) "the transaction starts"

              match handle writer "SELECT id FROM tx_rc ORDER BY id" |> snd with
              | ResultSet(_, []) -> ()
              | result -> failtestf "expected no rows at the first read, got %A" result

              let other = create 2 store
              let other, firstInsert = handle other "INSERT INTO tx_rc VALUES (1)"
              Expect.equal firstInsert (Affected 1UL) "the concurrent row commits"

              match handle writer "SELECT id FROM tx_rc ORDER BY id" |> snd with
              | ResultSet(_, [ [ Some "1" ] ]) -> ()
              | result -> failtestf "expected the fresh committed row, got %A" result

              let writer, ownInsert = handle writer "INSERT INTO tx_rc VALUES (2)"
              Expect.equal ownInsert (Affected 1UL) "the transaction writes privately"

              match handle other "SELECT id FROM tx_rc ORDER BY id" |> snd with
              | ResultSet(_, [ [ Some "1" ] ]) -> ()
              | result -> failtestf "expected the private row to remain hidden, got %A" result

              let other, secondInsert = handle other "INSERT INTO tx_rc VALUES (3)"
              Expect.equal secondInsert (Affected 1UL) "the second concurrent row commits"

              match handle writer "SELECT id FROM tx_rc ORDER BY id" |> snd with
              | ResultSet(_, [ [ Some "1" ]; [ Some "2" ]; [ Some "3" ] ]) -> ()
              | result -> failtestf "expected the committed rows and own write, got %A" result

              let writer, committed = handle writer "COMMIT"
              Expect.equal committed (Affected 0UL) "the transaction commits"

              match handle other "SELECT id FROM tx_rc ORDER BY id" |> snd with
              | ResultSet(_, [ [ Some "1" ]; [ Some "2" ]; [ Some "3" ] ]) -> ()
              | result -> failtestf "expected every committed row, got %A" result

          testCase "READ COMMITTED upserts serialize duplicate rows"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let setup = create 1 store
              let setup, _ = handle setup "CREATE TABLE tx_upsert (collection VARCHAR(32), name VARCHAR(32), value VARCHAR(32), PRIMARY KEY (collection, name))"
              let setup, _ = handle setup "INSERT INTO tx_upsert VALUES ('state', 'entry', 'initial')"
              let transaction, _ = handle setup "SET SESSION TRANSACTION ISOLATION LEVEL READ COMMITTED"
              let transaction, _ = handle transaction "BEGIN"
              let transaction, first = handle transaction "INSERT INTO tx_upsert VALUES ('state', 'entry', 'transaction') ON DUPLICATE KEY UPDATE value = VALUES(value)"
              Expect.equal first (Affected 2UL) "the transaction updates the duplicate row"

              use writerStarted = new Threading.ManualResetEventSlim(false)
              let writer = create 2 store

              let concurrent =
                  Threading.Tasks.Task.Run(fun () ->
                      writerStarted.Set()
                      handle writer "INSERT INTO tx_upsert VALUES ('state', 'entry', 'concurrent') ON DUPLICATE KEY UPDATE value = VALUES(value)")

              Expect.isTrue (writerStarted.Wait(TimeSpan.FromSeconds 1.0)) "the concurrent upsert started"
              Threading.Thread.Sleep 50

              let transaction, visible = handle transaction "SELECT value FROM tx_upsert WHERE collection = 'state' AND name = 'entry'"

              match visible with
              | ResultSet(_, [ [ Some "transaction" ] ]) -> ()
              | result -> failtestf "expected the transaction's row without a rebase conflict, got %A" result

              let _, committed = handle transaction "COMMIT"
              Expect.equal committed (Affected 0UL) "the transaction commits before the waiting writer"
              Expect.isTrue (concurrent.Wait(TimeSpan.FromSeconds 5.0)) "the waiting upsert completes after commit"

              match concurrent.GetAwaiter().GetResult() |> snd with
              | Affected 2UL -> ()
              | result -> failtestf "expected the waiting upsert to update the committed row, got %A" result

              match handle writer "SELECT value FROM tx_upsert WHERE collection = 'state' AND name = 'entry'" |> snd with
              | ResultSet(_, [ [ Some "concurrent" ] ]) -> ()
              | result -> failtestf "expected the later writer's value, got %A" result

          testCase "READ COMMITTED inserts serialize unique keys"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let transaction = create 1 store
              let transaction, _ = handle transaction "CREATE TABLE tx_insert_key (collection VARCHAR(32), name VARCHAR(32), value VARCHAR(32), PRIMARY KEY (collection, name))"
              let transaction, _ = handle transaction "SET SESSION TRANSACTION ISOLATION LEVEL READ COMMITTED"
              let transaction, _ = handle transaction "BEGIN"
              let transaction, inserted = handle transaction "INSERT INTO tx_insert_key VALUES ('state', 'new-entry', 'transaction')"
              Expect.equal inserted (Affected 1UL) "the transaction inserts the unique key privately"

              use writerStarted = new Threading.ManualResetEventSlim(false)
              let writer = create 2 store

              let concurrent =
                  Threading.Tasks.Task.Run(fun () ->
                      writerStarted.Set()
                      handle writer "INSERT INTO tx_insert_key VALUES ('state', 'new-entry', 'concurrent') ON DUPLICATE KEY UPDATE value = VALUES(value)")

              Expect.isTrue (writerStarted.Wait(TimeSpan.FromSeconds 1.0)) "the concurrent upsert started"
              Threading.Thread.Sleep 50

              let transaction, visible = handle transaction "SELECT value FROM tx_insert_key WHERE collection = 'state' AND name = 'new-entry'"

              match visible with
              | ResultSet(_, [ [ Some "transaction" ] ]) -> ()
              | result -> failtestf "expected the private insert without a rebase conflict, got %A" result

              let _, committed = handle transaction "COMMIT"
              Expect.equal committed (Affected 0UL) "the new key commits before the waiting writer"
              Expect.isTrue (concurrent.Wait(TimeSpan.FromSeconds 5.0)) "the waiting upsert completes after commit"

              match concurrent.GetAwaiter().GetResult() |> snd with
              | Affected 2UL -> ()
              | result -> failtestf "expected the waiting upsert to update the committed key, got %A" result

              match handle writer "SELECT value FROM tx_insert_key WHERE collection = 'state' AND name = 'new-entry'" |> snd with
              | ResultSet(_, [ [ Some "concurrent" ] ]) -> ()
              | result -> failtestf "expected the later writer's value, got %A" result

          testCase "READ COMMITTED keeps generated values and trigger effects stable across refreshes"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let writer = create 1 store
              let writer, _ = handle writer "CREATE TABLE tx_rc_generated (id INT AUTO_INCREMENT PRIMARY KEY, token VARCHAR(36))"
              let writer, _ = handle writer "CREATE TABLE tx_rc_generated_log (id INT AUTO_INCREMENT PRIMARY KEY, token VARCHAR(36))"
              let writer, _ = handle writer "CREATE TABLE tx_rc_refresh (id INT PRIMARY KEY)"

              let writer, _ =
                  handle
                      writer
                      "CREATE TRIGGER tx_rc_generated_trigger AFTER INSERT ON tx_rc_generated FOR EACH ROW INSERT INTO tx_rc_generated_log(token) VALUES (NEW.token)"

              let writer, _ = handle writer "SET SESSION TRANSACTION ISOLATION LEVEL READ COMMITTED"
              let writer, _ = handle writer "BEGIN"
              let writer, inserted = handle writer "INSERT INTO tx_rc_generated(token) VALUES (UUID())"
              Expect.equal inserted (Affected 1UL) "the generated row is inserted"

              let writer, sourceRows =
                  match handle writer "SELECT id, token FROM tx_rc_generated" with
                  | session, ResultSet(_, rows) -> session, rows
                  | _, result -> failtestf "expected the generated source row, got %A" result

              let writer, logRows =
                  match handle writer "SELECT id, token FROM tx_rc_generated_log" with
                  | session, ResultSet(_, rows) -> session, rows
                  | _, result -> failtestf "expected the trigger row, got %A" result

              let other = create 2 store
              let other, refreshed = handle other "INSERT INTO tx_rc_refresh VALUES (1)"
              Expect.equal refreshed (Affected 1UL) "the concurrent row commits"

              let writer, refreshedSourceRows =
                  match handle writer "SELECT id, token FROM tx_rc_generated" with
                  | session, ResultSet(_, rows) -> session, rows
                  | _, result -> failtestf "expected the generated source row after refresh, got %A" result

              let writer, refreshedLogRows =
                  match handle writer "SELECT id, token FROM tx_rc_generated_log" with
                  | session, ResultSet(_, rows) -> session, rows
                  | _, result -> failtestf "expected the trigger row after refresh, got %A" result

              Expect.equal refreshedSourceRows sourceRows "the generated row remains byte-for-byte stable"
              Expect.equal refreshedLogRows logRows "the trigger effect remains byte-for-byte stable"

              match handle writer "SELECT id, token FROM tx_rc_generated" |> snd with
              | ResultSet(_, rows) -> Expect.equal rows sourceRows "a second refresh keeps the generated row stable"
              | result -> failtestf "expected the generated source row after the second refresh, got %A" result

              let writer, committed = handle writer "COMMIT"
              Expect.equal committed (Affected 0UL) "the transaction commits"

              match handle other "SELECT id, token FROM tx_rc_generated" |> snd with
              | ResultSet(_, rows) -> Expect.equal rows sourceRows "the committed generated row remains stable"
              | result -> failtestf "expected the committed generated source row, got %A" result

              match handle other "SELECT id, token FROM tx_rc_generated_log" |> snd with
              | ResultSet(_, rows) -> Expect.equal rows logRows "the committed trigger effect remains stable"
              | result -> failtestf "expected the committed trigger row, got %A" result

          testCase "READ COMMITTED preserves an auto-increment identity across a refresh"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let writer = create 1 store
              let writer, _ = handle writer "CREATE TABLE tx_rc_auto (id INT AUTO_INCREMENT PRIMARY KEY, note VARCHAR(20))"
              let writer, _ = handle writer "SET SESSION TRANSACTION ISOLATION LEVEL READ COMMITTED"
              let writer, _ = handle writer "BEGIN"
              let writer, inserted = handle writer "INSERT INTO tx_rc_auto(note) VALUES ('private')"
              Expect.equal inserted (Affected 1UL) "the private row is inserted"

              let keyStripe id =
                  let targets =
                      Fsdb.Storage.tryInsertLockTargets
                          store
                          Fsdb.Storage.defaultDatabase
                          "tx_rc_auto"
                          (Some [ "id" ])
                          [ [ Some(VInt id) ] ]
                      |> Option.get

                  (StringComparer.Ordinal.GetHashCode(List.head targets.Keys) &&& Int32.MaxValue) % 4096

              // This case verifies a refresh over a disjoint write, while the
              // lock tests deliberately cover waits on a shared key stripe.
              let privateStripe = keyStripe 1L
              let externalId = [ 100L .. 200L ] |> List.find (fun id -> keyStripe id <> privateStripe)

              let other = create 2 store
              let other, external = handle other $"INSERT INTO tx_rc_auto(id, note) VALUES ({externalId}, 'external')"
              Expect.equal external (Affected 1UL) "the explicit concurrent row commits"

              match handle writer "SELECT id, note FROM tx_rc_auto ORDER BY id" |> snd with
              | ResultSet(_, [ [ Some "1"; Some "private" ]; [ Some id; Some "external" ] ]) when id = string externalId -> ()
              | result -> failtestf "expected the original private identity and external row, got %A" result

              let writer, committed = handle writer "COMMIT"
              Expect.equal committed (Affected 0UL) "the transaction commits"

              match handle other "SELECT id, note FROM tx_rc_auto ORDER BY id" |> snd with
              | ResultSet(_, [ [ Some "1"; Some "private" ]; [ Some id; Some "external" ] ]) when id = string externalId -> ()
              | result -> failtestf "expected the original private identity after commit, got %A" result

          testCase "READ COMMITTED reserves auto-increment identities across connections"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let first = create 1 store
              let first, _ = handle first "CREATE TABLE tx_rc_auto_concurrent (id INT AUTO_INCREMENT PRIMARY KEY, note VARCHAR(20))"
              let first, _ = handle first "SET SESSION TRANSACTION ISOLATION LEVEL READ COMMITTED"
              let first, _ = handle first "BEGIN"
              let first, inserted = handle first "INSERT INTO tx_rc_auto_concurrent(note) VALUES ('private')"
              Expect.equal inserted (Affected 1UL) "private insert"

              let second = create 2 store
              let second, inserted = handle second "INSERT INTO tx_rc_auto_concurrent(note) VALUES ('committed')"
              Expect.equal inserted (Affected 1UL) "concurrent insert"

              match handle first "SELECT id, note FROM tx_rc_auto_concurrent ORDER BY id" |> snd with
              | ResultSet(_, [ [ Some "1"; Some "private" ]; [ Some "2"; Some "committed" ] ]) -> ()
              | result -> failtestf "expected both reserved identities, got %A" result

          testCase "transactions reserve distinct auto-increment identities from one snapshot"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let setup = create 1 store
              let setup, _ = handle setup "CREATE TABLE tx_auto_reservations (id INT AUTO_INCREMENT PRIMARY KEY, note VARCHAR(20) UNIQUE)"

              let prepared =
                  [| 1 .. 8 |]
                  |> Array.map (fun id ->
                      let baseCatalog, snapshot = Fsdb.Storage.beginTransactionSnapshotWithBase store

                      match
                          Fsdb.Storage.insertRows
                              snapshot
                              Fsdb.Storage.defaultDatabase
                              "tx_auto_reservations"
                              (Some [ "note" ])
                              [ [ VString(sprintf "row-%d" id) ] ]
                      with
                      | Ok _ -> baseCatalog, snapshot
                      | Error error -> failtestf "expected transaction %d to insert privately, got %A" id error)

              prepared
              |> Array.iter (fun (_, snapshot) -> Fsdb.Storage.bumpAutoIncrementsInto store snapshot.Catalog)

              prepared
              |> Array.iter (fun (baseCatalog, snapshot) -> Fsdb.Storage.commitCatalogInto store baseCatalog snapshot)

              match handle setup "SELECT id, note FROM tx_auto_reservations ORDER BY id" |> snd with
              | ResultSet(_, rows) ->
                  let expected =
                      [ for id in 1 .. prepared.Length -> [ Some(string id); Some(sprintf "row-%d" id) ] ]

                  Expect.equal rows expected "each transaction retains its reserved identity"
              | result -> failtestf "expected committed auto-increment rows, got %A" result

          testCase "concurrent autocommit inserts publish every distinct row"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let setup = create 1 store
              let setup, _ = handle setup "CREATE TABLE tx_concurrent_insert (id INT AUTO_INCREMENT PRIMARY KEY, note VARCHAR(40) UNIQUE)"
              let writerCount = 16
              let inserts = runConcurrentInserts store writerCount (fun index -> $"INSERT INTO tx_concurrent_insert(note) VALUES ('row-{index}')")

              inserts
              |> Array.iter (fun result -> Expect.equal result (Affected 1UL) "each insert publishes one row")

              match handle setup "SELECT COUNT(*), COUNT(DISTINCT id), COUNT(DISTINCT note) FROM tx_concurrent_insert" |> snd with
              | ResultSet(_, [ [ count; distinctIds; distinctNotes ] ]) ->
                  let expected = Some(string writerCount)
                  Expect.equal count expected "all inserts are visible"
                  Expect.equal distinctIds expected "every insert receives a distinct identity"
                  Expect.equal distinctNotes expected "every insert retains its distinct value"
              | result -> failtestf "expected every concurrent insert exactly once, got %A" result

          testCase "concurrent keyless inserts retain every committed row"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let setup = create 1 store
              let setup, _ = handle setup "CREATE TABLE tx_keyless_insert (value INT NOT NULL)"
              let writerCount = 16
              let inserts = runConcurrentInserts store writerCount (fun index -> $"INSERT INTO tx_keyless_insert VALUES ({index})")
              inserts |> Array.iter (fun result -> Expect.equal result (Affected 1UL) "each keyless insert commits")

              match handle setup "SELECT COUNT(*), COUNT(DISTINCT value) FROM tx_keyless_insert" |> snd with
              | ResultSet(_, [ [ count; distinct ] ]) ->
                  let expected = Some(string writerCount)
                  Expect.equal count expected "all keyless inserts remain visible"
                  Expect.equal distinct expected "no keyless insert is duplicated"
              | result -> failtestf "expected every keyless insert exactly once, got %A" result

          testCase "READ COMMITTED savepoint rollback retains concurrent committed rows"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let writer = create 1 store
              let writer, _ = handle writer "CREATE TABLE tx_rc_savepoint (id INT PRIMARY KEY)"
              let writer, _ = handle writer "SET SESSION TRANSACTION ISOLATION LEVEL READ COMMITTED"
              let writer, _ = handle writer "BEGIN"
              let writer, _ = handle writer "SELECT id FROM tx_rc_savepoint"
              let writer, saved = handle writer "SAVEPOINT before_write"
              Expect.equal saved (Affected 0UL) "the savepoint is created"
              let writer, inserted = handle writer "INSERT INTO tx_rc_savepoint VALUES (1)"
              Expect.equal inserted (Affected 1UL) "the private row is inserted"

              let other = create 2 store
              let other, external = handle other "INSERT INTO tx_rc_savepoint VALUES (2)"
              Expect.equal external (Affected 1UL) "the concurrent row commits"

              let writer, rolledBack = handle writer "ROLLBACK TO SAVEPOINT before_write"
              Expect.equal rolledBack (Affected 0UL) "the private write is rolled back"

              match handle writer "SELECT id FROM tx_rc_savepoint ORDER BY id" |> snd with
              | ResultSet(_, [ [ Some "2" ] ]) -> ()
              | result -> failtestf "expected only the concurrent committed row, got %A" result

              let writer, committed = handle writer "COMMIT"
              Expect.equal committed (Affected 0UL) "the transaction commits"

              match handle other "SELECT id FROM tx_rc_savepoint ORDER BY id" |> snd with
              | ResultSet(_, [ [ Some "2" ] ]) -> ()
              | result -> failtestf "expected the concurrent row after commit, got %A" result

          testCase "an unseeded savepoint rollback does not replace the live catalog"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let setup, _ = handle (create 1 store) "CREATE TABLE tx_unseeded_savepoint (id INT PRIMARY KEY)"
              let transaction, _ = handle setup "BEGIN"
              let transaction, saved = handle transaction "SAVEPOINT before_view"
              Expect.equal saved (Affected 0UL) "the savepoint is created before a consistent view"

              match transaction.Tx with
              | Some tx -> Expect.isFalse tx.Seeded "SAVEPOINT does not establish the deferred consistent view"
              | None -> failtest "expected an open transaction"

              let other = create 2 store
              let other, inserted = handle other "INSERT INTO tx_unseeded_savepoint VALUES (1)"
              Expect.equal inserted (Affected 1UL) "the other session commits after the savepoint"

              let transaction, rolledBack = handle transaction "ROLLBACK TO SAVEPOINT before_view"
              Expect.equal rolledBack (Affected 0UL) "the unseeded rollback succeeds"

              match handle other "SELECT id FROM tx_unseeded_savepoint" |> snd with
              | ResultSet(_, [ [ Some "1" ] ]) -> ()
              | result -> failtestf "expected the concurrent commit to remain live, got %A" result

              match handle transaction "SELECT id FROM tx_unseeded_savepoint" |> snd with
              | ResultSet(_, [ [ Some "1" ] ]) -> ()
              | result -> failtestf "expected the first consistent read to include the earlier commit, got %A" result

          testCase "READ UNCOMMITTED rebases an unseeded savepoint before the first write"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let session, _ = handle (create 1 store) "CREATE TABLE tx_ru_unseeded_savepoint (id INT PRIMARY KEY)"
              let session, _ = handle session "SET SESSION TRANSACTION ISOLATION LEVEL READ UNCOMMITTED"
              let session, _ = handle session "BEGIN"
              let session, _ = handle session "SAVEPOINT before_write"
              let session, inserted = handle session "INSERT INTO tx_ru_unseeded_savepoint VALUES (1)"
              Expect.equal inserted (Affected 1UL) "the first database statement seeds and writes"
              let session, rolledBack = handle session "ROLLBACK TO SAVEPOINT before_write"
              Expect.equal rolledBack (Affected 0UL) "the rebased savepoint rolls the write back"
              let session, committed = handle session "COMMIT"
              Expect.equal committed (Affected 0UL) "the empty transaction commits"

              match handle session "SELECT id FROM tx_ru_unseeded_savepoint" |> snd with
              | ResultSet(_, []) -> ()
              | result -> failtestf "expected the post-savepoint write to be absent, got %A" result

          testCase "SERIALIZABLE retains covered reads across writes and a savepoint" <| fun _ ->
              let fixture =
                  [ "CREATE TABLE items(id INT PRIMARY KEY,k INT NOT NULL,x INT,UNIQUE KEY by_k(k))"
                    "INSERT INTO items VALUES(1,101,10),(2,102,20),(3,103,30),(4,104,40)" ]
              let run = TestSupport.Sql.runOk
              for read in
                  [ "SELECT x FROM items WHERE id=1"
                    "SELECT x FROM items WHERE id=8"
                    "SELECT x FROM items WHERE id BETWEEN 1 AND 2 ORDER BY id" ] do
                  let initial = TestSupport.Sql.sessionWith fixture
                  let owner =
                      [ "SET SESSION TRANSACTION ISOLATION LEVEL SERIALIZABLE"; "BEGIN"; read
                        "UPDATE items SET x=x+2 WHERE k=102"; "SAVEPOINT s"
                        "DELETE FROM items WHERE id=1"; "ROLLBACK TO s"
                        "INSERT INTO items VALUES(5,105,50)" ]
                      |> List.fold run initial
                  let other = run (create 2 initial.Store) "SET SESSION TRANSACTION ISOLATION LEVEL SERIALIZABLE"
                  let _, write = handle other "UPDATE items SET x=x+7 WHERE id=4"
                  Expect.equal write (Affected 1UL) "key 4 remains writable"
                  Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) read
                  Expect.equal (TestSupport.Sql.rows initial.Store "SELECT x FROM items ORDER BY id")
                      [ for x in [ "10"; "22"; "30"; "47"; "50" ] -> [ Some x ] ] read

          testCase "SERIALIZABLE validates uncovered grouped reads against write skew"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let first = create 1 store
              let first, _ = handle first "CREATE TABLE tx_serial (id INT PRIMARY KEY)"
              let first, _ = handle first "SET SESSION TRANSACTION ISOLATION LEVEL SERIALIZABLE"
              let second = create 2 store
              let second, _ = handle second "SET SESSION TRANSACTION ISOLATION LEVEL SERIALIZABLE"
              let first, _ = handle first "BEGIN"
              let second, _ = handle second "BEGIN"
              let first, _ = handle first "SELECT COUNT(*) FROM tx_serial GROUP BY id"
              let second, _ = handle second "SELECT COUNT(*) FROM tx_serial GROUP BY id"
              let first, _ = handle first "INSERT INTO tx_serial VALUES (1)"
              let second, _ = handle second "INSERT INTO tx_serial VALUES (2)"
              let _, committed = handle first "COMMIT"
              Expect.equal committed (Affected 0UL) "the first transaction commits"

              match handle second "COMMIT" |> snd with
              | Err(1205, _) -> ()
              | result -> failtestf "expected the stale serializable transaction to fail, got %A" result

              let observer = create 3 store

              match handle observer "SELECT id FROM tx_serial ORDER BY id" |> snd with
              | ResultSet(_, [ [ Some "1" ] ]) -> ()
              | result -> failtestf "expected only the serialized commit, got %A" result

          testCase "serializable point reads protect existing rows and missing integer keys"
          <| fun _ ->
              let run session sql expected =
                  let next, result = handle session sql
                  Expect.equal result expected sql
                  next

              let store = Fsdb.Storage.create ()
              let setup = run (create 1 store) "CREATE TABLE gate (id BIGINT UNSIGNED PRIMARY KEY,n INT)" (Affected 0UL)
              run setup "INSERT INTO gate VALUES (9223372036854775809,7),(9223372036854775813,13)" (Affected 2UL) |> ignore
              let probe = run (create 2 store) "SET SESSION innodb_lock_wait_timeout=1" (Affected 0UL)
              let attempt sql =
                  let transaction = run probe "START TRANSACTION" (Affected 0UL)
                  let transaction, result = handle transaction sql
                  run transaction "ROLLBACK" (Affected 0UL) |> ignore
                  result

              let replace = "UPDATE gate SET n=9 WHERE id=9223372036854775809"
              let insert = "INSERT INTO gate VALUES (9223372036854775811,0)"
              for isolation, beginSql, finish in
                  [ "SERIALIZABLE", "BEGIN", [ "ROLLBACK" ]
                    "SERIALIZABLE", "XA START 'point'", [ "XA END 'point'"; "XA ROLLBACK 'point'" ]
                    "REPEATABLE READ", "BEGIN", [ "ROLLBACK" ] ] do
                  let reader = run (create 3 store) $"SET SESSION TRANSACTION ISOLATION LEVEL {isolation}" (Affected 0UL)
                  let reader = run reader beginSql (Affected 0UL)
                  let reader = run reader "SELECT g.n FROM gate AS g WHERE g.id=9223372036854775809"
                                   (ResultSet([ "n" ], [ [ Some "7" ] ]))
                  let reader = run reader "SELECT n FROM gate WHERE id=9223372036854775811" (ResultSet([ "n" ], []))
                  try
                      for sql in [ replace; insert ] do
                          match attempt sql, isolation with
                          | Err(1205, _), "SERIALIZABLE" | Affected 1UL, "REPEATABLE READ" -> ()
                          | actual, _ -> failtestf "%s %s: unexpected concurrent result %A" isolation sql actual
                      Expect.equal (attempt "UPDATE gate SET n=0 WHERE id=9223372036854775813") (Affected 1UL) "the neighboring row stays writable"
                  finally
                      finish |> List.fold (fun state sql -> run state sql (Affected 0UL)) reader |> ignore
                  Expect.equal (attempt replace) (Affected 1UL) "completion releases the row"
                  Expect.equal (attempt insert) (Affected 1UL) "completion releases the gap"

          testCase "explicit primary-key locking reads protect gaps and stop at ordered limits"
          <| fun _ ->
              let run session sql expected =
                  let next, result = handle session sql
                  Expect.equal result expected sql
                  next

              let store = Fsdb.Storage.create ()
              let setup = run (create 1 store) "CREATE TABLE gate (id INT PRIMARY KEY,n INT)" (Affected 0UL)
              run setup "INSERT INTO gate VALUES (10,1),(20,2),(30,3),(40,4)" (Affected 4UL) |> ignore
              let writer = run (create 2 store) "SET SESSION innodb_lock_wait_timeout=1" (Affected 0UL)
              let attempt sql =
                  let transaction = run writer "BEGIN" (Affected 0UL)
                  let transaction, result = handle transaction sql
                  run transaction "ROLLBACK" (Affected 0UL) |> ignore
                  result

              let insert key = attempt $"INSERT INTO gate VALUES ({key},0)"
              let read key lockMode = attempt $"SELECT id FROM gate WHERE id={key} {lockMode} NOWAIT"
              let row key = ResultSet([ "id" ], [ [ Some(string key) ] ])
              let reader = create 3 store
              for isolation, suffix, ids, lockedRow, exclusive, blockedGap, freeGap in
                  [ "REPEATABLE READ", "WHERE id=25 FOR UPDATE", [], None, false, Some 25, 35
                    "REPEATABLE READ", "WHERE id BETWEEN 12 AND 28 FOR SHARE OF g", [ 20 ], Some 20, false, Some 25, 35
                    "REPEATABLE READ", "WHERE id BETWEEN 12 AND 38 ORDER BY id LIMIT 1 FOR UPDATE", [ 20 ], Some 20, true, Some 11, 25
                    "REPEATABLE READ", "WHERE id BETWEEN 12 AND 38 ORDER BY id DESC LIMIT 1 FOR SHARE", [ 30 ], Some 30, false, Some 35, 11
                    "READ COMMITTED", "WHERE id BETWEEN 12 AND 28 FOR UPDATE", [ 20 ], Some 20, true, None, 25
                    "SERIALIZABLE", "WHERE id BETWEEN 12 AND 28 FOR UPDATE", [ 20 ], Some 20, true, Some 25, 35 ] do
                  let reader = run reader $"SET SESSION TRANSACTION ISOLATION LEVEL {isolation}" (Affected 0UL)
                  let transaction = run reader "BEGIN" (Affected 0UL)
                  let expected = ResultSet([ "id" ], List.map (fun id -> [ Some(string id) ]) ids)
                  let transaction = run transaction ("SELECT g.id FROM gate AS g " + suffix) expected
                  try
                      for key in [ 10; 20; 30; 40 ] do
                          match read key "FOR UPDATE", lockedRow = Some key with
                          | Err(3572, _), true -> ()
                          | result, false -> Expect.equal result (row key) suffix
                          | result, true -> failtestf "%s: row %d should be locked, got %A" suffix key result
                      for key in Option.toList lockedRow do
                          match read key "FOR SHARE", exclusive with
                          | Err(3572, _), true -> ()
                          | result, false -> Expect.equal result (row key) suffix
                          | result, true -> failtestf "%s: row %d should be exclusively locked, got %A" suffix key result
                      for key in Option.toList blockedGap do
                          match insert key with
                          | Err(1205, _) -> ()
                          | result -> failtestf "%s: insert at %d should wait, got %A" suffix key result
                      Expect.equal (insert freeGap) (Affected 1UL) suffix
                  finally
                      run transaction "ROLLBACK" (Affected 0UL) |> ignore
                  for key in Option.toList blockedGap do
                      Expect.equal (insert key) (Affected 1UL) "rollback releases the gap"

          testCase "waiting primary range reads allow inserts beyond the blocked record"
          <| fun _ ->
              let run session sql expected =
                  let next, result = handle session sql
                  Expect.equal result expected sql
                  next

              for suffix, insertKey, protectedKey, expected in
                  [ "FOR UPDATE", 35, 25, [ 20; 30; 35 ]
                    "ORDER BY id LIMIT 3 FOR UPDATE", 35, 25, [ 20; 30; 35 ]
                    "ORDER BY id DESC LIMIT 3 FOR UPDATE", 15, 25, [ 30; 20; 15 ] ] do
                  let store = Fsdb.Storage.create ()
                  let admin = run (create 1 store) "CREATE TABLE gate (id INT PRIMARY KEY,n INT)" (Affected 0UL)
                  run admin "INSERT INTO gate VALUES (10,1),(20,2),(30,3),(40,4)" (Affected 4UL) |> ignore
                  let holder = run (create 2 store) "BEGIN" (Affected 0UL)
                  let holder = run holder "UPDATE gate SET n=9 WHERE id=30" (Affected 1UL)
                  let reader = run (create 3 store) "SET SESSION innodb_lock_wait_timeout=6" (Affected 0UL)
                  let reader = run reader "BEGIN" (Affected 0UL)
                  let owner = reader.Tx.Value.Snapshot.TransactionLocks.Value.Owner
                  let waiting = Threading.Tasks.Task.Run(fun () ->
                      handle reader ("SELECT id FROM gate WHERE id BETWEEN 12 AND 38 " + suffix))
                  let probe = run (create 4 store) "SET SESSION innodb_lock_wait_timeout=1" (Affected 0UL)
                  let progress =
                      try
                          let registered () = lock store.LockWaits.SyncRoot (fun () -> store.LockWaits.Edges.ContainsKey owner)
                          if Threading.SpinWait.SpinUntil(registered, TimeSpan.FromSeconds 3.0) then
                              let blocked = handle probe $"INSERT INTO gate VALUES({protectedKey},0)" |> snd
                              let inserted = handle probe $"INSERT INTO gate VALUES({insertKey},0)" |> snd
                              Some(blocked, inserted)
                          else None
                      finally
                          run holder "ROLLBACK" (Affected 0UL) |> ignore
                  Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 4.0)) "locking read resumed"
                  let reader, result = waiting.Result
                  try
                      match progress with
                      | Some(Err(1205, _), Affected 1UL) -> ()
                      | actual -> failtestf "%s: expected the current gap to wait and the later gap to allow insertion, got %A" suffix actual
                      Expect.equal result (ResultSet([ "id" ], List.map (fun key -> [ Some(string key) ]) expected)) suffix
                      let writer = run probe "BEGIN" (Affected 0UL)
                      let writer, result = handle writer $"SELECT id FROM gate WHERE id={insertKey} FOR UPDATE NOWAIT"
                      run writer "ROLLBACK" (Affected 0UL) |> ignore
                      match result with
                      | Err(3572, _) -> ()
                      | actual -> failtestf "the resumed cursor must lock the inserted row, got %A" actual
                  finally
                      run reader "ROLLBACK" (Affected 0UL) |> ignore

          testCase "timed-out primary locking reads retain only the visited rows and gaps"
          <| fun _ ->
              let run session sql expected =
                  let next, result = handle session sql
                  Expect.equal result expected sql
                  next

              let store = Fsdb.Storage.create ()
              let setup = run (create 1 store) "CREATE TABLE gate (id INT PRIMARY KEY,n INT)" (Affected 0UL)
              run setup "INSERT INTO gate VALUES (30,3),(40,4),(20,2),(10,1)" (Affected 4UL) |> ignore
              let reader = run (create 2 store) "SET SESSION innodb_lock_wait_timeout=1" (Affected 0UL)
              let probe = run (create 3 store) "SET SESSION innodb_lock_wait_timeout=1" (Affected 0UL)
              let attempt sql =
                  let transaction = run probe "BEGIN" (Affected 0UL)
                  let transaction, result = handle transaction sql
                  run transaction "ROLLBACK" (Affected 0UL) |> ignore
                  result

              for isolation, suffix, blockedRow, retainedRow, retainedGaps in
                  [ "REPEATABLE READ", "FOR UPDATE", 30, Some 20, [ 11 ]
                    "SERIALIZABLE", "", 30, Some 20, [ 11 ]
                    "REPEATABLE READ", "ORDER BY id LIMIT 2 FOR SHARE", 20, None, []
                    "REPEATABLE READ", "ORDER BY id DESC LIMIT 2 FOR UPDATE", 30, None, [ 35 ]
                    "REPEATABLE READ", "ORDER BY id DESC LIMIT 2 FOR UPDATE", 20, Some 30, [ 25; 35 ] ] do
                  let reader = run reader $"SET SESSION TRANSACTION ISOLATION LEVEL {isolation}" (Affected 0UL)
                  let owner = run (create 4 store) "BEGIN" (Affected 0UL)
                  let owner = run owner $"UPDATE gate SET n=0 WHERE id={blockedRow}" (Affected 1UL)
                  let transaction = run reader "BEGIN" (Affected 0UL)
                  let transaction, timedOut = handle transaction ("SELECT id FROM gate WHERE id BETWEEN 12 AND 38 " + suffix)
                  run owner "ROLLBACK" (Affected 0UL) |> ignore
                  try
                      match timedOut with
                      | Err(1205, _) -> ()
                      | result -> failtestf "%s: the blocking row should cause a timeout, got %A" suffix result
                      for key in [ 20; 30 ] do
                          match attempt $"SELECT id FROM gate WHERE id={key} FOR UPDATE NOWAIT", retainedRow = Some key with
                          | Err(3572, _), true -> ()
                          | result, false -> Expect.equal result (ResultSet([ "id" ], [ [ Some(string key) ] ])) suffix
                          | result, true -> failtestf "%s: row %d should remain locked, got %A" suffix key result
                      for key in [ 11; 25; 35 ] do
                          match attempt $"INSERT INTO gate VALUES ({key},0)", List.contains key retainedGaps with
                          | Err(1205, _), true -> ()
                          | result, false -> Expect.equal result (Affected 1UL) suffix
                          | result, true -> failtestf "%s: gap for %d should remain locked, got %A" suffix key result
                  finally
                      run transaction "ROLLBACK" (Affected 0UL) |> ignore
                  for key in retainedGaps do
                      Expect.equal (attempt $"INSERT INTO gate VALUES ({key},0)") (Affected 1UL) "rollback releases retained gaps"

          testCase "primary locking read timeouts at pending keys keep earlier scan locks"
          <| fun _ ->
              let run session sql expected =
                  let next, result = handle session sql
                  Expect.equal result expected sql
                  next

              let store = Fsdb.Storage.create ()
              let setup = run (create 1 store) "CREATE TABLE gate (id INT PRIMARY KEY,n INT)" (Affected 0UL)
              run setup "INSERT INTO gate VALUES (10,1),(20,2),(30,3),(40,4)" (Affected 4UL) |> ignore
              let reader = run (create 2 store) "SET SESSION innodb_lock_wait_timeout=1" (Affected 0UL)
              let probe = run (create 3 store) "SET SESSION innodb_lock_wait_timeout=1" (Affected 0UL)
              let attempt sql =
                  let transaction = run probe "BEGIN" (Affected 0UL)
                  let transaction, result = handle transaction sql
                  run transaction "ROLLBACK" (Affected 0UL) |> ignore
                  result

              for suffix, pending, retainedRow, retainedGap, freeGap in
                  [ "FOR UPDATE", 25, 20, 11, 27
                    "ORDER BY id LIMIT 2 FOR UPDATE", 25, 20, 11, 27
                    "ORDER BY id DESC LIMIT 2 FOR UPDATE", 25, 30, 35, 11 ] do
                  let writer = run (create 4 store) "BEGIN" (Affected 0UL)
                  let writer = run writer $"INSERT INTO gate VALUES ({pending},0)" (Affected 1UL)
                  let transaction = run reader "BEGIN" (Affected 0UL)
                  let transaction, timeout = handle transaction ("SELECT id FROM gate WHERE id BETWEEN 12 AND 38 " + suffix)
                  run writer "ROLLBACK" (Affected 0UL) |> ignore
                  try
                      match timeout with
                      | Err(1205, _) -> ()
                      | actual -> failtestf "%s: expected a timeout at the pending key, got %A" suffix actual
                      match attempt $"SELECT id FROM gate WHERE id={retainedRow} FOR UPDATE NOWAIT" with
                      | Err(3572, _) -> ()
                      | actual -> failtestf "%s: the earlier row must stay locked, got %A" suffix actual
                      match attempt $"INSERT INTO gate VALUES ({retainedGap},0)" with
                      | Err(1205, _) -> ()
                      | actual -> failtestf "%s: the earlier gap must stay locked, got %A" suffix actual
                      Expect.equal (attempt $"INSERT INTO gate VALUES ({freeGap},0)") (Affected 1UL) "the later gap stays writable"
                  finally
                      run transaction "ROLLBACK" (Affected 0UL) |> ignore

          testCase "serializable limited primary-key reads lock only when they seek the key"
          <| fun _ ->
              let run session sql expected =
                  let next, result = handle session sql
                  Expect.equal result expected sql
                  next

              let store = Fsdb.Storage.create ()
              let setup = run (create 1 store) "CREATE TABLE gate (id INT PRIMARY KEY,n INT)" (Affected 0UL)
              run setup "INSERT INTO gate VALUES (10,1),(20,2),(30,3)" (Affected 3UL) |> ignore
              let probe = run (create 2 store) "SET SESSION innodb_lock_wait_timeout=1" (Affected 0UL)
              let attempt sql =
                  let writer = run probe "BEGIN" (Affected 0UL)
                  let writer, result = handle writer sql
                  run writer "ROLLBACK" (Affected 0UL) |> ignore
                  result

              let reader = run (create 3 store) "SET SESSION TRANSACTION ISOLATION LEVEL SERIALIZABLE" (Affected 0UL)
              for suffix, rows, rowLocked, gapLocked in
                  [ "WHERE id=20 LIMIT 1", [ [ Some "20" ] ], true, false
                    "WHERE id=25 ORDER BY id DESC LIMIT 1", [], false, true
                    "WHERE id=20 ORDER BY n LIMIT 1 OFFSET 1", [], true, false
                    "WHERE id=20 LIMIT 0", [], false, false
                    "WHERE id=25 LIMIT 0", [], false, false ] do
                  let transaction = run reader "BEGIN" (Affected 0UL)
                  let transaction = run transaction ("SELECT id FROM gate FORCE INDEX (PRIMARY) " + suffix) (ResultSet([ "id" ], rows))
                  try
                      match attempt "SELECT id FROM gate WHERE id=20 FOR UPDATE NOWAIT", rowLocked with
                      | Err(3572, _), true | ResultSet(_, [ [ Some "20" ] ]), false -> ()
                      | actual, _ -> failtestf "%s: unexpected row lock result %A" suffix actual
                      match attempt "INSERT INTO gate VALUES (25,0)", gapLocked with
                      | Err(1205, _), true | Affected 1UL, false -> ()
                      | actual, _ -> failtestf "%s: unexpected gap lock result %A" suffix actual
                  finally
                      run transaction "ROLLBACK" (Affected 0UL) |> ignore

              let transaction = run reader "BEGIN" (Affected 0UL)
              let transaction = run transaction "SELECT SQL_CALC_FOUND_ROWS id FROM gate WHERE id=20 LIMIT 0" (ResultSet([ "id" ], []))
              try
                  match attempt "SELECT id FROM gate WHERE id=20 FOR UPDATE NOWAIT" with
                  | Err(3572, _) -> ()
                  | actual -> failtestf "counting an exact row still locks it, got %A" actual
              finally
                  run transaction "ROLLBACK" (Affected 0UL) |> ignore

              run setup "CREATE PROCEDURE pick(IN id INT) SELECT gate.id FROM gate WHERE id=20 LIMIT 1" (Affected 0UL) |> ignore
              let transaction = run reader "BEGIN" (Affected 0UL)
              let transaction, result = handle transaction "CALL pick(99)"
              try
                  match result with
                  | MultipleResults [ (ResultSet([ "id" ], []), _); (Affected 0UL, []) ] -> ()
                  | actual -> failtestf "the routine parameter makes the predicate false, got %A" actual
                  match attempt "SELECT id FROM gate WHERE id=20 FOR UPDATE NOWAIT" with
                  | ResultSet(_, [ [ Some "20" ] ]) -> ()
                  | actual -> failtestf "a shadowed key must stay writable, got %A" actual
              finally
                  run transaction "ROLLBACK" (Affected 0UL) |> ignore

          testCase "serializable primary ranges lock qualifying rows and surrounding gaps"
          <| fun _ ->
              let run session sql expected =
                  let next, result = handle session sql
                  Expect.equal result expected sql
                  next

              let store = Fsdb.Storage.create ()
              let setup = run (create 1 store) "CREATE TABLE gate (id INT PRIMARY KEY,n INT)" (Affected 0UL)
              run setup "INSERT INTO gate VALUES (10,1),(20,2),(30,3),(40,4)" (Affected 4UL) |> ignore
              let probe = run (create 2 store) "SET SESSION innodb_lock_wait_timeout=1" (Affected 0UL)
              let attempt sql =
                  let transaction = run probe "START TRANSACTION" (Affected 0UL)
                  let transaction, result = handle transaction sql
                  run transaction "ROLLBACK" (Affected 0UL) |> ignore
                  result

              let reader = run (create 3 store) "SET SESSION TRANSACTION ISOLATION LEVEL SERIALIZABLE" (Affected 0UL)
              let reader = run reader "BEGIN" (Affected 0UL)
              let reader = run reader "SELECT id FROM gate WHERE id BETWEEN 12 AND 28" (ResultSet([ "id" ], [ [ Some "20" ] ]))
              try
                  match attempt "SELECT id FROM gate WHERE id=20 FOR UPDATE NOWAIT" with
                  | Err(3572, _) -> ()
                  | actual -> failtestf "the qualifying row must be locked, got %A" actual
                  for key in [ 11; 29 ] do
                      match attempt $"INSERT INTO gate VALUES ({key},0)" with
                      | Err(1205, _) -> ()
                      | actual -> failtestf "the insert at %d must wait, got %A" key actual
                  for key in [ 10; 30 ] do
                      Expect.equal (attempt $"UPDATE gate SET n=0 WHERE id={key}") (Affected 1UL) "neighboring rows stay writable"
                  Expect.equal (attempt "INSERT INTO gate VALUES (35,0)") (Affected 1UL) "the next gap stays writable"
              finally
                  run reader "ROLLBACK" (Affected 0UL) |> ignore
              Expect.equal (attempt "INSERT INTO gate VALUES (15,0)") (Affected 1UL) "rollback releases the range"

          testCase "read gaps survive rollback to an active engine savepoint" <| fun _ ->
              for isolation, locking, prior, waits in
                  [ "SERIALIZABLE", "", [], false
                    "SERIALIZABLE", "", [ "UPDATE items SET x=x+1 WHERE id=1" ], true
                    "REPEATABLE READ", " FOR UPDATE", [ "SELECT x FROM items WHERE id=1" ], true ] do
                  let owner =
                      TestSupport.Sql.sessionWith
                          ([ "CREATE TABLE items(id INT PRIMARY KEY,x INT)"
                             "INSERT INTO items VALUES(1,10),(4,40)"
                             $"SET SESSION TRANSACTION ISOLATION LEVEL {isolation}"; "BEGIN" ]
                           @ prior @ [ "SAVEPOINT s"; $"SELECT x FROM items WHERE id=2{locking}"; "ROLLBACK TO s" ])
                  let writer = create 2 owner.Store
                  let pending = Threading.Tasks.Task.Run(fun () -> handle writer "INSERT INTO items VALUES(2,20)" |> snd)
                  let observed, blocked = observeLockWait owner.Store pending 3.0
                  TestSupport.Sql.runOk owner "COMMIT" |> ignore
                  Expect.isTrue observed isolation
                  Expect.equal blocked waits isolation
                  Expect.isTrue (pending.Wait(TimeSpan.FromSeconds 5.0)) "commit releases the gap"
                  Expect.equal pending.Result (Affected 1UL) isolation

          testCase "serializable ordered ranges without LIMIT lock the scan through its last probe" <| fun _ ->
              let run = TestSupport.Sql.runOk
              for index, order, locked in
                  [ "id", "seq", [ 20; 30 ]
                    "id", "1 DESC", [ 10; 20; 30 ]
                    "id DESC", "seq", [ 20; 30; 40 ]
                    "id DESC", "x", [ 20; 30 ] ] do
                  let initial =
                      TestSupport.Sql.sessionWith
                          [ $"CREATE TABLE gate(id INT,x INT,PRIMARY KEY({index}))"
                            "INSERT INTO gate VALUES (10,1),(20,3),(30,2),(40,4),(50,5)" ]
                  let reader =
                      [ "SET SESSION TRANSACTION ISOLATION LEVEL SERIALIZABLE"; "BEGIN"
                        $"SELECT id AS seq,x FROM gate WHERE id BETWEEN 20 AND 30 ORDER BY {order}" ]
                      |> List.fold run initial
                  try
                      for key in [ 10; 20; 30; 40; 50 ] do
                          let probe = run (create 2 initial.Store) "BEGIN"
                          let probe, result = handle probe $"SELECT id FROM gate WHERE id={key} FOR UPDATE NOWAIT"
                          run probe "ROLLBACK" |> ignore
                          match List.contains key locked, result with
                          | true, Err(3572, _) | false, ResultSet _ -> ()
                          | _ -> failtestf "PRIMARY KEY(%s) ORDER BY %s, row %d returned %A" index order key result
                  finally
                      run reader "ROLLBACK" |> ignore

          testCase "serializable ordered limits lock visited rows but leave the range tail writable"
          <| fun _ ->
              let run session sql expected =
                  let next, result = handle session sql
                  Expect.equal result expected sql
                  next

              let store = Fsdb.Storage.create ()
              let setup = run (create 1 store) "CREATE TABLE gate(id INT PRIMARY KEY)" (Affected 0UL)
              run setup "INSERT INTO gate VALUES (10),(20),(30),(40)" (Affected 4UL) |> ignore
              let probe = run (create 2 store) "SET SESSION innodb_lock_wait_timeout=1" (Affected 0UL)
              let attempt sql =
                  let transaction = run probe "BEGIN" (Affected 0UL)
                  let transaction, result = handle transaction sql
                  run transaction "ROLLBACK" (Affected 0UL) |> ignore
                  result

              let reader = run (create 3 store) "SET SESSION TRANSACTION ISOLATION LEVEL SERIALIZABLE" (Affected 0UL)
              let reader = run reader "BEGIN" (Affected 0UL)
              let reader = run reader "SELECT id FROM gate FORCE INDEX (PRIMARY) WHERE id BETWEEN 12 AND 39 ORDER BY id LIMIT 1 OFFSET 1"
                               (ResultSet([ "id" ], [ [ Some "30" ] ]))
              try
                  for key in [ 20; 30 ] do
                      match attempt $"SELECT id FROM gate WHERE id={key} FOR UPDATE NOWAIT" with
                      | Err(3572, _) -> ()
                      | actual -> failtestf "the visited key %d must be locked, got %A" key actual
                  match attempt "INSERT INTO gate VALUES (25)" with
                  | Err(1205, _) -> ()
                  | actual -> failtestf "the gap before the last visited key must be locked, got %A" actual
                  Expect.equal (attempt "INSERT INTO gate VALUES (35)") (Affected 1UL) "the unused tail stays writable"
              finally
                  run reader "ROLLBACK" (Affected 0UL) |> ignore

          testCase "serializable reverse limits keep the seek gap and stop after the visited row"
          <| fun _ ->
              let run session sql expected =
                  let next, result = handle session sql
                  Expect.equal result expected sql
                  next

              let store = Fsdb.Storage.create ()
              let setup = run (create 1 store) "CREATE TABLE gate(id INT PRIMARY KEY)" (Affected 0UL)
              run setup "INSERT INTO gate VALUES (10),(20),(30),(40)" (Affected 4UL) |> ignore
              let probe = run (create 2 store) "SET SESSION innodb_lock_wait_timeout=1" (Affected 0UL)
              let attempt sql =
                  let transaction = run probe "BEGIN" (Affected 0UL)
                  let transaction, result = handle transaction sql
                  run transaction "ROLLBACK" (Affected 0UL) |> ignore
                  result

              let reader = run (create 3 store) "SET SESSION TRANSACTION ISOLATION LEVEL SERIALIZABLE" (Affected 0UL)
              let reader = run reader "BEGIN" (Affected 0UL)
              let reader = run reader "SELECT id FROM gate FORCE INDEX (PRIMARY) WHERE id BETWEEN 20 AND 30 ORDER BY id DESC LIMIT 1"
                               (ResultSet([ "id" ], [ [ Some "30" ] ]))
              try
                  match attempt "SELECT id FROM gate WHERE id=30 FOR UPDATE NOWAIT" with
                  | Err(3572, _) -> ()
                  | actual -> failtestf "the visited row must be locked, got %A" actual
                  for key in [ 25; 35 ] do
                      match attempt $"INSERT INTO gate VALUES ({key})" with
                      | Err(1205, _) -> ()
                      | actual -> failtestf "the gap containing %d must be locked, got %A" key actual
                  Expect.equal (attempt "INSERT INTO gate VALUES (15)") (Affected 1UL) "the unvisited tail stays writable"
              finally
                  run reader "ROLLBACK" (Affected 0UL) |> ignore

          testCase "serializable reverse primary prefixes lock the seek gaps and visited rows"
          <| fun _ ->
              let run session sql expected =
                  let next, result = handle session sql
                  Expect.equal result expected sql
                  next

              let store = Fsdb.Storage.create ()
              let setup = run (create 1 store) "CREATE TABLE gate(a INT,b INT,PRIMARY KEY(a,b DESC))" (Affected 0UL)
              run setup "INSERT INTO gate VALUES (1,40),(1,10),(2,40),(2,30),(2,20),(2,10),(4,40),(4,10)" (Affected 8UL) |> ignore
              let probe = run (create 2 store) "SET SESSION innodb_lock_wait_timeout=1" (Affected 0UL)
              let attempt sql =
                  let transaction = run probe "BEGIN" (Affected 0UL)
                  let transaction, result = handle transaction sql
                  run transaction "ROLLBACK" (Affected 0UL) |> ignore
                  result

              let reader = run (create 3 store) "SET SESSION TRANSACTION ISOLATION LEVEL SERIALIZABLE" (Affected 0UL)
              let visitedRow = "SELECT b FROM gate WHERE a=2 AND b=10 FOR UPDATE NOWAIT"
              for prefix, expected in [ 2, [ [ Some "10" ] ]; 3, [] ] do
                  let transaction = run reader "BEGIN" (Affected 0UL)
                  let transaction = run transaction $"SELECT b FROM gate FORCE INDEX (PRIMARY) WHERE a={prefix} ORDER BY b ASC LIMIT 1"
                                       (ResultSet([ "b" ], expected))
                  try
                      match attempt visitedRow, prefix with
                      | Err(3572, _), 2 | ResultSet(_, [ [ Some "10" ] ]), 3 -> ()
                      | actual, _ -> failtestf "unexpected record lock for prefix %d: %A" prefix actual
                      for key in [ "(2,15)"; "(3,10)" ] do
                          match attempt $"INSERT INTO gate VALUES {key}" with
                          | Err(1205, _) -> ()
                          | actual -> failtestf "the reverse seek gap containing %s must be locked, got %A" key actual
                      Expect.equal (attempt "INSERT INTO gate VALUES (2,25)") (Affected 1UL) "the earlier gap stays writable"
                  finally
                      run transaction "ROLLBACK" (Affected 0UL) |> ignore

          testCase "serializable reverse composite suffix ranges lock what the scan visits"
          <| fun _ ->
              let run session sql expected =
                  let next, result = handle session sql
                  Expect.equal result expected sql
                  next

              for keyOrder, orderDirection, result, lockedRows, lockedGaps in
                  [ "a,b", "DESC", "30", [ 30 ], [ 25; 35 ]
                    "a,b DESC", "ASC", "20", [ 20; 30 ], [ 25 ]
                    "a DESC,b DESC", "ASC", "20", [ 20 ], [ 15; 25 ] ] do
                  let store = Fsdb.Storage.create ()
                  let setup = run (create 1 store) $"CREATE TABLE gate(a INT,b INT,PRIMARY KEY({keyOrder}))" (Affected 0UL)
                  run setup "INSERT INTO gate VALUES (1,40),(2,10),(2,20),(2,30),(2,40),(4,40)" (Affected 6UL) |> ignore
                  let probe = run (create 2 store) "SET SESSION innodb_lock_wait_timeout=1" (Affected 0UL)
                  let attempt sql =
                      let transaction = run probe "BEGIN" (Affected 0UL)
                      let transaction, result = handle transaction sql
                      run transaction "ROLLBACK" (Affected 0UL) |> ignore
                      result

                  let reader = run (create 3 store) "SET SESSION TRANSACTION ISOLATION LEVEL SERIALIZABLE" (Affected 0UL)
                  let reader = run reader "BEGIN" (Affected 0UL)
                  let sql = $"SELECT b FROM gate FORCE INDEX (PRIMARY) WHERE a=2 AND b BETWEEN 20 AND 30 ORDER BY b {orderDirection} LIMIT 1"
                  let reader = run reader sql (ResultSet([ "b" ], [ [ Some result ] ]))
                  try
                      for key in [ 20; 30; 40 ] do
                          let actual = attempt $"SELECT b FROM gate WHERE a=2 AND b={key} FOR UPDATE NOWAIT"
                          match List.contains key lockedRows, actual with
                          | true, Err(3572, _) | false, ResultSet _ -> ()
                          | _ -> failtestf "%s scan locked row %d incorrectly: %A" keyOrder key actual
                      for key in [ 15; 25; 35 ] do
                          let actual = attempt $"INSERT INTO gate VALUES (2,{key})"
                          match List.contains key lockedGaps, actual with
                          | true, Err(1205, _) | false, Affected 1UL -> ()
                          | _ -> failtestf "%s scan locked gap at %d incorrectly: %A" keyOrder key actual
                  finally
                      run reader "ROLLBACK" (Affected 0UL) |> ignore

          testCase "sorting a collapsed primary prefix locks rows outside the limit"
          <| fun _ ->
              let run session sql expected =
                  let next, result = handle session sql
                  Expect.equal result expected sql
                  next

              let store = Fsdb.Storage.create ()
              let admin = run (create 1 store) "CREATE TABLE gate(a INT,b INT,n INT DEFAULT 1,PRIMARY KEY(a,b))" (Affected 0UL)
              run admin "INSERT INTO gate(a,b) VALUES(1,40),(2,10),(2,20),(2,30),(2,40),(4,10)" (Affected 6UL) |> ignore
              run admin "CREATE TABLE tags(a INT PRIMARY KEY,delta INT)" (Affected 0UL) |> ignore
              run admin "INSERT INTO tags VALUES(2,10)" (Affected 1UL) |> ignore
              run admin "CREATE VIEW writable AS SELECT g.a,g.b,g.n,t.delta FROM gate g JOIN tags t ON t.a=g.a" (Affected 0UL) |> ignore
              let writer = run (create 2 store) "SET SESSION innodb_lock_wait_timeout=1" (Affected 0UL)
              let reader = run (create 3 store) "SET SESSION TRANSACTION ISOLATION LEVEL SERIALIZABLE" (Affected 0UL)
              let reader = run reader "BEGIN" (Affected 0UL)
              let reader = run reader "SELECT b FROM gate FORCE INDEX (PRIMARY) WHERE a>=2 AND a<=2 ORDER BY b DESC LIMIT 1"
                               (ResultSet([ "b" ], [ [ Some "40" ] ]))
              let write = "UPDATE writable SET n=n+delta WHERE a=2 AND b=10"
              try
                  for sql in [ write; "INSERT INTO gate(a,b) VALUES (3,20)" ] do
                      match handle writer sql |> snd with
                      | Err(1205, _) -> ()
                      | result -> failtestf "%s should wait on the scanned prefix, got %A" sql result
                  run writer "INSERT INTO gate(a,b) VALUES (4,50)" (Affected 1UL) |> ignore
              finally
                  run reader "ROLLBACK" (Affected 0UL) |> ignore
              run writer write (Affected 1UL) |> ignore
              run writer "SELECT n FROM gate WHERE a=2 AND b=10" (ResultSet([ "n" ], [ [ Some "11" ] ])) |> ignore

          testCase "unordered primary limits read and lock in physical key order"
          <| fun _ ->
              let run session sql expected =
                  let next, result = handle session sql
                  Expect.equal result expected sql
                  next

              let store = Fsdb.Storage.create ()
              let setup = run (create 1 store) "CREATE TABLE gate(a INT,b INT,PRIMARY KEY(a,b DESC))" (Affected 0UL)
              run setup "INSERT INTO gate VALUES (4,40),(2,30),(1,40),(2,40),(4,10),(2,10),(1,10),(2,20)" (Affected 8UL) |> ignore
              let probe = run (create 2 store) "SET SESSION innodb_lock_wait_timeout=1" (Affected 0UL)
              let attempt sql =
                  let tx = run probe "BEGIN" (Affected 0UL)
                  let tx, result = handle tx sql
                  run tx "ROLLBACK" (Affected 0UL) |> ignore
                  result

              let reader = run (create 3 store) "SET SESSION TRANSACTION ISOLATION LEVEL SERIALIZABLE" (Affected 0UL)
              for source in [ "gate g FORCE INDEX (PRIMARY) WHERE g.a BETWEEN 1 AND 3"; "gate g" ] do
                  let reader = run reader "BEGIN" (Affected 0UL)
                  try
                      run reader $"SELECT g.b AS a FROM {source} LIMIT 1 OFFSET 1" (ResultSet([ "a" ], [ [ Some "10" ] ])) |> ignore
                      for key in [ 40; 10 ] do
                          match attempt $"SELECT b FROM gate WHERE a=1 AND b={key} FOR UPDATE NOWAIT" with
                          | Err(3572, _) -> ()
                          | result -> failtestf "%s must lock the visited row (1,%d), got %A" source key result
                      match attempt "INSERT INTO gate VALUES (1,25)" with
                      | Err(1205, _) -> ()
                      | result -> failtestf "%s must lock the gap between the visited rows, got %A" source result
                      Expect.equal (attempt "INSERT INTO gate VALUES (1,5)") (Affected 1UL) "the gap after the last visited row stays writable"
                      Expect.equal (attempt "SELECT b FROM gate WHERE a=2 AND b=40 FOR UPDATE NOWAIT")
                          (ResultSet([ "b" ], [ [ Some "40" ] ])) "an unvisited row stays writable"
                  finally
                      run reader "ROLLBACK" (Affected 0UL) |> ignore

          testCase "unordered primary limits reopen a replaced table"
          <| fun _ ->
              let run session sql expected =
                  let next, result = handle session sql
                  Expect.equal result expected sql
                  next

              let store = Fsdb.Storage.create ()
              let admin = run (create 1 store) "CREATE TABLE gate(a INT PRIMARY KEY,v INT)" (Affected 0UL)
              run admin "CREATE TABLE side(id INT PRIMARY KEY)" (Affected 0UL) |> ignore
              run admin "INSERT INTO gate VALUES (7,11)" (Affected 1UL) |> ignore
              run admin "INSERT INTO side VALUES (1)" (Affected 1UL) |> ignore
              let reader = run (create 2 store) "SET SESSION TRANSACTION ISOLATION LEVEL SERIALIZABLE" (Affected 0UL)
              let reader = run reader "BEGIN" (Affected 0UL)
              try
                  let reader = run reader "SELECT id FROM side" (ResultSet([ "id" ], [ [ Some "1" ] ]))
                  run admin "DROP TABLE gate" (Affected 0UL) |> ignore
                  run admin "CREATE TABLE gate(b INT PRIMARY KEY,v INT)" (Affected 0UL) |> ignore
                  run admin "INSERT INTO gate VALUES (30,40),(20,50)" (Affected 2UL) |> ignore
                  run reader "SELECT v FROM gate LIMIT 1" (ResultSet([ "v" ], [ [ Some "50" ] ])) |> ignore
                  match handle admin "SELECT v FROM gate WHERE b=20 FOR UPDATE NOWAIT" |> snd with
                  | Err(3572, _) -> ()
                  | result -> failtestf "the reopened cursor must lock the new row, got %A" result
              finally
                  run reader "ROLLBACK" (Affected 0UL) |> ignore

          testCase "table DDL waits for a transaction that accessed its target"
          <| fun _ ->
              let run session sql expected =
                  let next, result = handle session sql
                  Expect.equal result expected sql
                  next

              let store = Fsdb.Storage.create ()
              let admin = run (create 1 store) "CREATE TABLE gate(id INT PRIMARY KEY)" (Affected 0UL)
              let admin = run admin "CREATE TABLE sibling(id INT PRIMARY KEY)" (Affected 0UL)
              let admin = run admin "INSERT INTO gate VALUES (1)" (Affected 1UL)
              let admin = run admin "SET SESSION lock_wait_timeout=1" (Affected 0UL)
              let reader = run (create 2 store) "BEGIN" (Affected 0UL)
              let reader = run reader "SELECT id FROM gate" (ResultSet([ "id" ], [ [ Some "1" ] ]))
              try
                  run admin "DROP TABLE sibling" (Affected 0UL) |> ignore
                  match handle admin "DROP TABLE gate" |> snd with
                  | Err(1205, _) -> ()
                  | actual -> failtestf "the accessed table must wait, got %A" actual
              finally
                  run reader "ROLLBACK" (Affected 0UL) |> ignore
              run admin "DROP TABLE gate" (Affected 0UL) |> ignore

          testCase "queued table DDL admits an existing holder before a new reader"
          <| fun _ ->
              let run session sql expected =
                  let next, result = handle session sql
                  Expect.equal result expected sql
                  next

              let store = Fsdb.Storage.create ()
              let admin = run (create 1 store) "CREATE TABLE gate(id INT PRIMARY KEY)" (Affected 0UL)
              run admin "INSERT INTO gate VALUES (1)" (Affected 1UL) |> ignore
              let holder = run (create 2 store) "BEGIN" (Affected 0UL)
              let rows = ResultSet([ "id" ], [ [ Some "1" ] ])
              let holder = run holder "SELECT id FROM gate" rows
              let ddlSession = run (create 3 store) "SET SESSION lock_wait_timeout=2" (Affected 0UL)
              let lateSession = run (create 4 store) "SET SESSION lock_wait_timeout=2" (Affected 0UL)
              use dispatched = new Threading.ManualResetEventSlim(false)
              let ddl = Threading.Tasks.Task.Run(fun () ->
                  dispatched.Set()
                  handle ddlSession "DROP TABLE gate" |> snd)
              let mutable newcomer = None
              try
                  Expect.isTrue (dispatched.Wait(TimeSpan.FromSeconds 2.0)) "DDL dispatched"
                  Expect.isFalse (ddl.Wait(TimeSpan.FromMilliseconds 100.0)) "DDL is waiting for the holder"
                  run holder "SELECT id FROM gate" rows |> ignore
                  let reader = Threading.Tasks.Task.Run(fun () -> handle lateSession "SELECT id FROM gate" |> snd)
                  newcomer <- Some reader
                  Expect.isFalse (reader.Wait(TimeSpan.FromMilliseconds 100.0)) "new reader is waiting behind the DDL"
              finally
                  run holder "COMMIT" (Affected 0UL) |> ignore
              Expect.isTrue (ddl.Wait(TimeSpan.FromSeconds 3.0)) "DDL completes once the holder commits"
              Expect.equal ddl.Result (Affected 0UL) "DDL completes successfully"
              let reader = Option.get newcomer
              Expect.isTrue (reader.Wait(TimeSpan.FromSeconds 3.0)) "new reader finishes after the DDL"
              match reader.Result with
              | Err(1146, _) -> ()
              | actual -> failtestf "new reader must see the drop, got %A" actual

          testCase "savepoint rollback releases only eligible table metadata claims"
          <| fun _ ->
              let run session sql expected =
                  let next, result = handle session sql
                  Expect.equal result expected sql
                  next

              for earlier, later, dropWaits in
                  [ None, "SELECT id FROM gate FOR UPDATE", false
                    Some "SELECT id FROM sibling", "SELECT id FROM gate", false
                    Some "SELECT id FROM sibling", "SELECT id FROM gate FOR UPDATE", true ] do
                  let rows = ResultSet([ "id" ], [ [ Some "1" ] ])
                  let store = Fsdb.Storage.create ()
                  let admin = run (create 1 store) "CREATE TABLE gate(id INT PRIMARY KEY)" (Affected 0UL)
                  let admin = run admin "INSERT INTO gate VALUES (1)" (Affected 1UL)
                  let admin = run admin "CREATE TABLE sibling(id INT PRIMARY KEY)" (Affected 0UL)
                  let admin = run admin "INSERT INTO sibling VALUES (1)" (Affected 1UL)
                  let admin = run admin "SET SESSION lock_wait_timeout=1" (Affected 0UL)
                  let holder = run (create 2 store) "BEGIN" (Affected 0UL)
                  let holder = earlier |> Option.map (fun sql -> run holder sql rows) |> Option.defaultValue holder
                  let holder = run holder "SAVEPOINT before_gate" (Affected 0UL)
                  let holder = run holder later rows
                  let holder = run holder "ROLLBACK TO SAVEPOINT before_gate" (Affected 0UL)
                  try
                      match dropWaits, handle admin "DROP TABLE gate" |> snd with
                      | false, Affected 0UL | true, Err(1205, _) -> ()
                      | expected, actual -> failtestf "dropWaits=%b with %A and %s: %A" expected earlier later actual
                  finally
                      run holder "ROLLBACK" (Affected 0UL) |> ignore

          testCase "failed statements retain metadata after opening their tables"
          <| fun _ ->
              let run session sql expected =
                  let next, result = handle session sql
                  Expect.equal result expected sql
                  next

              for sql, code, dropWaits in
                  [ "SELECT missing FROM gate", 1054, true
                    "INSERT INTO gate VALUES (1)", 1062, true
                    "SELECT * FROM gate, missing", 1146, false
                    "SELECT FROM gate", 1064, false ] do
                  let store = Fsdb.Storage.create ()
                  let admin = run (create 1 store) "CREATE TABLE gate(id INT PRIMARY KEY)" (Affected 0UL)
                  let admin = run admin "INSERT INTO gate VALUES (1)" (Affected 1UL)
                  let admin = run admin "SET SESSION lock_wait_timeout=1" (Affected 0UL)
                  let holder = run (create 2 store) "BEGIN" (Affected 0UL)
                  let holder, failed = handle holder sql
                  try
                      match failed with
                      | Err(actual, _) -> Expect.equal actual code sql
                      | actual -> failtestf "expected %d for %s, got %A" code sql actual
                      match dropWaits, handle admin "DROP TABLE gate" |> snd with
                      | true, Err(1205, _) | false, Affected 0UL -> ()
                      | expected, actual -> failtestf "dropWaits=%b after %s: %A" expected sql actual
                  finally
                      run holder "ROLLBACK" (Affected 0UL) |> ignore

          testCase "XA table metadata survives prepare and connection close"
          <| fun _ ->
              let run session sql expected =
                  let next, result = handle session sql
                  Expect.equal result expected sql
                  next

              let store = Fsdb.Storage.create ()
              let admin = run (create 1 store) "CREATE TABLE gate(id INT PRIMARY KEY,v INT)" (Affected 0UL)
              let admin = run admin "INSERT INTO gate VALUES(1,10)" (Affected 1UL)
              let admin = run admin "SET SESSION lock_wait_timeout=1" (Affected 0UL)
              let holder = run (create 2 store) "XA START 'metadata'" (Affected 0UL)
              let holder = run holder "UPDATE gate SET v=11 WHERE id=1" (Affected 1UL)
              let expectWait () =
                  match handle admin "DROP TABLE gate" |> snd with
                  | Err(1205, _) -> ()
                  | actual -> failtestf "DROP must wait on XA metadata, got %A" actual
              expectWait ()
              let holder = run holder "XA END 'metadata'" (Affected 0UL)
              expectWait ()
              let holder = run holder "XA PREPARE 'metadata'" (Affected 0UL)
              let holder = run holder "XA START 'reader'" (Affected 0UL)
              let holder = run holder "SELECT v FROM gate" (ResultSet([ "v" ], [ [ Some "10" ] ]))
              let holder = run holder "XA END 'reader'" (Affected 0UL)
              let holder = run holder "XA PREPARE 'reader'" (Affected 0UL)
              Fsdb.QueryHandler.closeSession holder
              expectWait ()
              let resolver = run (create 3 store) "XA COMMIT 'metadata'" (Affected 0UL)
              expectWait ()
              run resolver "XA ROLLBACK 'reader'" (Affected 0UL) |> ignore
              run admin "DROP TABLE gate" (Affected 0UL) |> ignore

          testCase "XA savepoint before table access releases metadata and unwinds the write"
          <| fun _ ->
              let run session sql expected =
                  let next, result = handle session sql
                  Expect.equal result expected sql
                  next

              let store = Fsdb.Storage.create ()
              let admin = run (create 1 store) "CREATE TABLE gate(id INT PRIMARY KEY,v INT)" (Affected 0UL)
              let admin = run admin "INSERT INTO gate VALUES(1,10)" (Affected 1UL)
              let admin = run admin "SET SESSION lock_wait_timeout=1" (Affected 0UL)
              let holder = run (create 2 store) "XA START 'metadata'" (Affected 0UL)
              let holder = run holder "SAVEPOINT boundary" (Affected 0UL)
              let holder = run holder "UPDATE gate SET v=11 WHERE id=1" (Affected 1UL)
              let holder = run holder "ROLLBACK TO SAVEPOINT boundary" (Affected 0UL)
              let admin = run admin "ALTER TABLE gate ADD COLUMN added INT" (Affected 0UL)
              // Reopening the changed table confirms both the restored read and a new claim.
              let holder = run holder "SELECT v FROM gate" (ResultSet([ "v" ], [ [ Some "10" ] ]))
              let holder = run holder "XA END 'metadata'" (Affected 0UL)
              run holder "XA COMMIT 'metadata' ONE PHASE" (Affected 0UL) |> ignore
              run admin "DROP TABLE gate" (Affected 0UL) |> ignore

          testCase "explicit table locks respect transactional read and write metadata"
          <| fun _ ->
              let run session sql expected =
                  let next, result = handle session sql
                  Expect.equal result expected sql
                  next

              let store = Fsdb.Storage.create ()
              let admin = run (create 1 store) "CREATE TABLE gate(id INT PRIMARY KEY,v INT)" (Affected 0UL)
              let admin = run admin "INSERT INTO gate VALUES(1,10)" (Affected 1UL)
              let admin = run admin "SET SESSION lock_wait_timeout=1" (Affected 0UL)
              let read = ResultSet([ "id" ], [ [ Some "1" ] ])
              let expectWait sql =
                  match handle admin sql |> snd with
                  | Err(1205, _) -> ()
                  | actual -> failtestf "%s must wait on table metadata, got %A" sql actual

              let holder = run (create 2 store) "BEGIN" (Affected 0UL)
              let holder = run holder "SELECT id FROM gate FOR SHARE" read
              let admin = run admin "LOCK TABLES gate READ" (Affected 0UL)
              run admin "UNLOCK TABLES" (Affected 0UL) |> ignore
              expectWait "LOCK TABLES gate WRITE"
              let holder = run holder "SELECT id FROM gate FOR UPDATE" read
              expectWait "LOCK TABLES gate READ"
              let holder = run holder "ROLLBACK" (Affected 0UL)

              let holder = run holder "XA START 'explicit_metadata'" (Affected 0UL)
              let holder = run holder "UPDATE gate SET v=v WHERE id=1" (Affected 0UL)
              let holder = run holder "XA END 'explicit_metadata'" (Affected 0UL)
              let holder = run holder "XA PREPARE 'explicit_metadata'" (Affected 0UL)
              Fsdb.QueryHandler.closeSession holder
              expectWait "LOCK TABLES gate READ LOCAL"
              let admin = run admin "XA ROLLBACK 'explicit_metadata'" (Affected 0UL)
              let admin = run admin "LOCK TABLES gate WRITE" (Affected 0UL)
              run admin "UNLOCK TABLES" (Affected 0UL) |> ignore

          testCase "queued explicit write lets a transaction reread but detects an upgrade cycle"
          <| fun _ ->
              let run session sql expected =
                  let next, result = handle session sql
                  Expect.equal result expected sql
                  next

              let store = Fsdb.Storage.create ()
              let setup = run (create 1 store) "CREATE TABLE gate(id INT PRIMARY KEY,v INT)" (Affected 0UL)
              run setup "INSERT INTO gate VALUES(1,10)" (Affected 1UL) |> ignore
              let holder = run (create 2 store) "SET SESSION lock_wait_timeout=1" (Affected 0UL)
              let holder = run holder "BEGIN" (Affected 0UL)
              let read = ResultSet([ "v" ], [ [ Some "10" ] ])
              let holder = run holder "SELECT v FROM gate" read
              let waiter = run (create 3 store) "SET SESSION lock_wait_timeout=4" (Affected 0UL)
              let pending = Threading.Tasks.Task.Run(fun () -> handle waiter "LOCK TABLES gate WRITE")
              try
                  Expect.isTrue
                      (Threading.SpinWait.SpinUntil(
                          (fun () -> Fsdb.TableLocks.waitingWriterCount store Fsdb.Storage.defaultDatabase "gate" = 1),
                          TimeSpan.FromSeconds 2.0))
                      "the explicit writer is queued"
                  let holder = run holder "SELECT v FROM gate" read
                  match handle holder "UPDATE gate SET v=11 WHERE id=1" |> snd with
                  | Err(1213, _) -> ()
                  | actual -> failtestf "the metadata upgrade must detect a deadlock, got %A" actual
                  Expect.isTrue (pending.Wait(TimeSpan.FromSeconds 2.0)) "the explicit writer proceeds after the victim rolls back"
              finally
                  if not pending.IsCompleted then handle holder "ROLLBACK" |> ignore
                  let acquired, result = pending.GetAwaiter().GetResult()
                  Fsdb.QueryHandler.closeSession acquired
                  Expect.equal result (Affected 0UL) "the writer acquired the table lock"

          globalReadLockTests

          testCase "an explicit writer waiting for a global read lock leaves the table readable"
          <| fun _ ->
              let run session sql expected =
                  let next, result = handle session sql
                  Expect.equal result expected sql
                  next

              let store = Fsdb.Storage.create ()
              let setup = run (create 1 store) "CREATE TABLE gate(id INT PRIMARY KEY)" (Affected 0UL)
              run setup "INSERT INTO gate VALUES(1)" (Affected 1UL) |> ignore
              let holder = run (create 2 store) "SET SESSION lock_wait_timeout=1" (Affected 0UL)
              let holder = run holder "FLUSH TABLES WITH READ LOCK" (Affected 0UL)
              let waiter = run (create 3 store) "SET SESSION lock_wait_timeout=5" (Affected 0UL)
              let pending = Threading.Tasks.Task.Run(fun () -> handle waiter "LOCK TABLES gate WRITE")
              try
                  Expect.isFalse (pending.Wait(TimeSpan.FromMilliseconds 150.0)) "the global read lock blocks the writer"
                  run holder "SELECT id FROM gate" (ResultSet([ "id" ], [ [ Some "1" ] ])) |> ignore
                  let reader = run (create 4 store) "SET SESSION lock_wait_timeout=1" (Affected 0UL)
                  let reader = run reader "LOCK TABLES gate READ" (Affected 0UL)
                  run reader "UNLOCK TABLES" (Affected 0UL) |> ignore
              finally
                  run holder "UNLOCK TABLES" (Affected 0UL) |> ignore
                  let resolved, result = pending.GetAwaiter().GetResult()
                  Fsdb.QueryHandler.closeSession resolved
                  Expect.equal result (Affected 0UL) "the writer acquires after the global read lock releases"

          testCase "serializable primary ranges ignore snapshots of replaced tables"
          <| fun _ ->
              let run session sql expected =
                  let next, result = handle session sql
                  Expect.equal result expected sql
                  next

              let composite = "CREATE TABLE gate(a INT,b INT,PRIMARY KEY(a,b))"
              for oldSchema, oldRow, replacement in
                  [ "CREATE TABLE gate(a INT PRIMARY KEY)", "(2)", [ "DROP TABLE gate"; composite ]
                    composite, "(2,35)", [ "DROP TABLE gate"; composite ]
                    composite, "(2,35)", [ "TRUNCATE TABLE gate" ] ] do
                  let store = Fsdb.Storage.create ()
                  let admin = run (create 1 store) oldSchema (Affected 0UL)
                  let admin = run admin $"INSERT INTO gate VALUES {oldRow}" (Affected 1UL)
                  let admin = run admin "CREATE TABLE sibling(id INT PRIMARY KEY)" (Affected 0UL)
                  let admin = run admin "INSERT INTO sibling VALUES (1)" (Affected 1UL)
                  let older = run (create 2 store) "SET SESSION TRANSACTION ISOLATION LEVEL REPEATABLE READ" (Affected 0UL)
                  let older = run older "BEGIN" (Affected 0UL)
                  let older = run older "SELECT id FROM sibling" (ResultSet([ "id" ], [ [ Some "1" ] ]))
                  try
                      let admin = (admin, replacement) ||> List.fold (fun session sql -> run session sql (Affected 0UL))
                      run admin "INSERT INTO gate VALUES (2,10),(2,20),(2,30),(2,40)" (Affected 4UL) |> ignore
                      let reader = run (create 3 store) "SET SESSION TRANSACTION ISOLATION LEVEL SERIALIZABLE" (Affected 0UL)
                      let reader = run reader "BEGIN" (Affected 0UL)
                      let reader = run reader "SELECT b FROM gate FORCE INDEX(PRIMARY) WHERE a=2 AND b BETWEEN 20 AND 30 ORDER BY b DESC LIMIT 1"
                                       (ResultSet([ "b" ], [ [ Some "30" ] ]))
                      try
                          let probe = run (create 4 store) "SET SESSION innodb_lock_wait_timeout=1" (Affected 0UL)
                          match handle probe "INSERT INTO gate VALUES (2,36)" |> snd with
                          | Err(1205, _) -> ()
                          | actual -> failtestf "the replacement table's gap must extend to 40, got %A" actual
                      finally
                          run reader "ROLLBACK" (Affected 0UL) |> ignore
                  finally
                      run older "ROLLBACK" (Affected 0UL) |> ignore

          testCase "serializable primary ranges follow descending and composite index order"
          <| fun _ ->
              let run session sql expected =
                  let next, result = handle session sql
                  Expect.equal result expected sql
                  next

              let store = Fsdb.Storage.create ()
              let setup = create 1 store
              run setup "CREATE TABLE descending_key (id INT, PRIMARY KEY(id DESC))" (Affected 0UL) |> ignore
              run setup "INSERT INTO descending_key VALUES (10),(20),(30),(40)" (Affected 4UL) |> ignore
              run setup "CREATE TABLE composite_key (tenant INT,id INT,PRIMARY KEY(tenant,id DESC))" (Affected 0UL) |> ignore
              run setup "INSERT INTO composite_key VALUES (1,40),(2,10),(2,20),(2,30),(2,40),(4,10)" (Affected 6UL) |> ignore
              let probe = run (create 2 store) "SET SESSION innodb_lock_wait_timeout=1" (Affected 0UL)
              let attempt sql =
                  let tx = run probe "BEGIN" (Affected 0UL)
                  let tx, result = handle tx sql
                  run tx "ROLLBACK" (Affected 0UL) |> ignore
                  result

              let reader = run (create 3 store) "SET SESSION TRANSACTION ISOLATION LEVEL SERIALIZABLE" (Affected 0UL)
              let reader = run reader "BEGIN" (Affected 0UL)
              let read reader sql count =
                  let _, result = handle reader sql
                  match result with
                  | ResultSet(_, rows) -> Expect.equal rows.Length count sql
                  | actual -> failtestf "expected a range result for %s, got %A" sql actual
              try
                  read reader "SELECT id FROM descending_key FORCE INDEX (PRIMARY) WHERE id BETWEEN 10 AND 30" 3
                  read reader "SELECT id FROM composite_key FORCE INDEX (PRIMARY) WHERE tenant=2" 4
                  for sql in [ "INSERT INTO descending_key VALUES (5)"; "INSERT INTO composite_key VALUES (3,10)" ] do
                      match attempt sql with
                      | Err(1205, _) -> ()
                      | actual -> failtestf "expected an index gap to block %s, got %A" sql actual
                  Expect.equal (attempt "INSERT INTO descending_key VALUES (35)") (Affected 1UL) "the gap above the first key is free"
                  Expect.equal (attempt "INSERT INTO composite_key VALUES (1,45)") (Affected 1UL) "the gap outside the composite prefix is free"
              finally
                  run reader "ROLLBACK" (Affected 0UL) |> ignore
              Expect.equal (attempt "INSERT INTO composite_key VALUES (3,10)") (Affected 1UL) "rollback frees the composite gap"

              run setup "INSERT INTO descending_key VALUES (5)" (Affected 1UL) |> ignore
              let reader = run (create 4 store) "SET SESSION TRANSACTION ISOLATION LEVEL SERIALIZABLE" (Affected 0UL)
              let reader = run reader "BEGIN" (Affected 0UL)
              try
                  read reader "SELECT id FROM descending_key FORCE INDEX (PRIMARY) WHERE id BETWEEN 10 AND 30" 3
                  Expect.equal (attempt "INSERT INTO descending_key VALUES (7)") (Affected 1UL) "a following index record stops the scan before the end gap"
              finally
                  run reader "ROLLBACK" (Affected 0UL) |> ignore

          testCase "SERIALIZABLE read-only transactions can commit after a disjoint write"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let reader = create 1 store
              let reader, _ = handle reader "CREATE TABLE tx_serial_read (id INT PRIMARY KEY)"
              let reader, _ = handle reader "INSERT INTO tx_serial_read VALUES (10)"
              let reader, _ = handle reader "SET SESSION TRANSACTION ISOLATION LEVEL SERIALIZABLE"
              let reader, _ = handle reader "BEGIN"
              let reader, selected = handle reader "SELECT id FROM tx_serial_read WHERE id=10"
              let matchingRow = ResultSet([ "id" ], [ [ Some "10" ] ])
              Expect.equal selected matchingRow "the read locks one existing primary key"
              let writer, _ = handle (create 2 store) "SET innodb_lock_wait_timeout=1"
              let _, inserted = handle writer "INSERT INTO tx_serial_read VALUES (20)"
              Expect.equal inserted (Affected 1UL) "the disjoint write commits"

              let reader, selected = handle reader "SELECT id FROM tx_serial_read WHERE id=10"
              Expect.equal selected matchingRow "the exact read is still repeatable"

              match handle reader "COMMIT" |> snd with
              | Affected 0UL -> ()
              | result -> failtestf "expected the read-only transaction to commit, got %A" result

          testCase "ROLLBACK discards writes made inside the transaction"
          <| fun _ ->
              let session = create 1 (Fsdb.Storage.create ())
              let session, _ = handle session "CREATE TABLE tx_r (id INT)"
              let session, _ = handle session "BEGIN"
              let session, _ = handle session "INSERT INTO tx_r VALUES (1)"
              let session, _ = handle session "ROLLBACK"

              match handle session "SELECT id FROM tx_r" |> snd with
              | ResultSet(_, []) -> ()
              | result -> failtestf "expected the insert to be rolled back, got %A" result

          testCase "ROLLBACK restores rows deleted and inserted by REPLACE"
          <| fun _ ->
              let session = create 1 (Fsdb.Storage.create ())
              let session, _ = handle session "CREATE TABLE tx_replace (id INT PRIMARY KEY, u INT UNIQUE)"
              let session, _ = handle session "INSERT INTO tx_replace VALUES (1, 10), (2, 20)"
              let session, _ = handle session "BEGIN"
              let session, _ = handle session "REPLACE INTO tx_replace VALUES (1, 20)"
              let session, _ = handle session "ROLLBACK"

              match handle session "SELECT id, u FROM tx_replace ORDER BY id" |> snd with
              | ResultSet(_, [ [ Some "1"; Some "10" ]; [ Some "2"; Some "20" ] ]) -> ()
              | result -> failtestf "expected both original rows after rollback, got %A" result

          testCase "SAVEPOINT / ROLLBACK TO SAVEPOINT undoes only the writes made after it"
          <| fun _ ->
              let session = create 1 (Fsdb.Storage.create ())
              let session, _ = handle session "CREATE TABLE tx_s (id INT)"
              let session, _ = handle session "BEGIN"
              let session, _ = handle session "INSERT INTO tx_s VALUES (1)"

              let rollbackWork session =
                  session.Tx
                  |> Option.map (fun transaction -> Fsdb.Storage.transactionRollbackWork transaction.Snapshot)
                  |> Option.defaultValue 0L

              Expect.equal (rollbackWork session) 1L "the first insert contributes one rollback row"
              let session, _ = handle session "SAVEPOINT sp1"
              let session, _ = handle session "INSERT INTO tx_s VALUES (2)"
              Expect.equal (rollbackWork session) 2L "the post-savepoint insert contributes another rollback row"
              let session, _ = handle session "ROLLBACK TO SAVEPOINT sp1"
              Expect.equal (rollbackWork session) 1L "rolling back to the savepoint restores its rollback cost"
              let session, _ = handle session "COMMIT"

              match handle session "SELECT id FROM tx_s ORDER BY id" |> snd with
              | ResultSet(_, [ [ Some "1" ] ]) -> ()
              | result -> failtestf "expected only the pre-savepoint row, got %A" result

          testCase "SET autocommit = 0 starts a transaction on the first table statement; SET autocommit = 1 commits it"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let session = create 1 store
              let session, _ = handle session "CREATE TABLE tx_ac (id INT)"
              let session, _ = handle session "SET autocommit = 0"
              Expect.isNone session.Tx "changing the mode alone does not enter a transaction"
              let session, _ = handle session "INSERT INTO tx_ac VALUES (1)"
              Expect.isSome session.Tx "the first table write enters a transaction"
              let other = create 2 store

              match handle other "SELECT id FROM tx_ac" |> snd with
              | ResultSet(_, []) -> ()
              | result -> failtestf "expected no rows visible before autocommit = 1, got %A" result

              let session, _ = handle session "SET autocommit = 1"
              ignore session

              match handle other "SELECT id FROM tx_ac" |> snd with
              | ResultSet(_, [ [ Some "1" ] ]) -> ()
              | result -> failtestf "expected the row visible once autocommit = 1 commits it, got %A" result

          testCase "DDL commits an active transaction before executing"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let session = create 1 store
              let session, _ = handle session "CREATE TABLE tx_ddl_rows (id INT PRIMARY KEY)"
              let session, _ = handle session "BEGIN"
              let session, _ = handle session "INSERT INTO tx_ddl_rows VALUES (1)"
              let session, createResult = handle session "CREATE TABLE tx_ddl_schema (id INT PRIMARY KEY)"

              Expect.equal createResult (Affected 0UL) "the DDL succeeds in its own transaction"
              Expect.isNone session.Tx "the DDL leaves no active transaction"
              let session, _ = handle session "ROLLBACK"

              match handle session "SELECT id FROM tx_ddl_rows" |> snd with
              | ResultSet(_, [ [ Some "1" ] ]) -> ()
              | result -> failtestf "expected the pre-DDL row to remain committed, got %A" result

          testCase "failed DDL still commits the preceding transaction"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let session = create 1 store
              let session, _ = handle session "CREATE TABLE tx_failed_ddl (id INT PRIMARY KEY)"
              let session, _ = handle session "BEGIN"
              let session, _ = handle session "INSERT INTO tx_failed_ddl VALUES (1)"
              let session, result = handle session "CREATE TABLE tx_failed_ddl (other INT)"

              match result with
              | Err(1050, _) -> ()
              | other -> failtestf "expected the duplicate table error, got %A" other

              Expect.isNone session.Tx "the failed DDL does not restore the old transaction"

              match handle session "SELECT id FROM tx_failed_ddl" |> snd with
              | ResultSet(_, [ [ Some "1" ] ]) -> ()
              | other -> failtestf "expected the pre-DDL write to remain committed, got %A" other

          testCase "autocommit zero starts a fresh transaction after DDL"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let session = create 1 store
              let session, _ = handle session "CREATE TABLE tx_ac_ddl (id INT PRIMARY KEY)"
              let session, _ = handle session "SET autocommit = 0"
              let session, _ = handle session "INSERT INTO tx_ac_ddl VALUES (1)"
              let session, _ = handle session "CREATE TABLE tx_ac_schema (id INT PRIMARY KEY)"
              Expect.isNone session.Tx "DDL ends the first implicit transaction"
              let session, _ = handle session "INSERT INTO tx_ac_ddl VALUES (2)"
              Expect.isSome session.Tx "the next write starts a fresh implicit transaction"
              let session, _ = handle session "ROLLBACK"

              match handle session "SELECT id FROM tx_ac_ddl ORDER BY id" |> snd with
              | ResultSet(_, [ [ Some "1" ] ]) -> ()
              | result -> failtestf "expected only the write committed by DDL, got %A" result

          testCase "temporary table DDL does not commit an active transaction"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let session = create 1 store
              let session, _ = handle session "CREATE TABLE tx_temp_rows (id INT PRIMARY KEY)"
              let session, _ = handle session "BEGIN"
              let session, _ = handle session "INSERT INTO tx_temp_rows VALUES (1)"
              let session, result = handle session "CREATE TEMPORARY TABLE tx_temp_schema (id INT PRIMARY KEY)"
              Expect.equal result (Affected 0UL) "temporary DDL succeeds"
              Expect.isSome session.Tx "temporary DDL leaves the transaction active"
              let session, _ = handle session "ROLLBACK"

              match handle session "SELECT id FROM tx_temp_rows" |> snd with
              | ResultSet(_, []) -> ()
              | result -> failtestf "expected the permanent row to roll back, got %A" result

              match handle session "SELECT COUNT(*) FROM tx_temp_schema" |> snd with
              | ResultSet(_, [ [ Some "0" ] ]) -> ()
              | result -> failtestf "expected the temporary table to survive rollback, got %A" result

          testCase "RELEASE SAVEPOINT on an unknown savepoint is a 1305 error"
          <| fun _ ->
              let session = create 1 (Fsdb.Storage.create ())
              let session, _ = handle session "BEGIN"

              match handle session "RELEASE SAVEPOINT nope" |> snd with
              | Err(1305, _) -> ()
              | result -> failtestf "expected a 1305 error, got %A" result

          testCase "COMMIT doesn't discard a concurrent write another connection made to a different table"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let session = create 1 store
              let session, _ = handle session "CREATE TABLE tx_m (id INT)"
              let session, _ = handle session "CREATE TABLE tx_other (id INT)"
              let session, _ = handle session "BEGIN"
              let session, _ = handle session "INSERT INTO tx_m VALUES (1)"

              let other = create 2 store
              use otherStarted = new Threading.ManualResetEventSlim(false)

              let otherInsert =
                  Threading.Tasks.Task.Run(fun () ->
                      otherStarted.Set()
                      handle other "INSERT INTO tx_other VALUES (99)")

              Expect.isTrue (otherStarted.Wait(TimeSpan.FromSeconds 1.0)) "the concurrent different-table writer started"

              Expect.isTrue
                  (otherInsert.Wait(TimeSpan.FromSeconds 5.0))
                  "the disjoint-table write completes before the transaction commits"

              let other, otherResult = otherInsert.GetAwaiter().GetResult()

              match otherResult with
              | Affected 1UL -> ()
              | result -> failtestf "expected the concurrent insert into a different table to succeed, got %A" result

              let session, commitResult = handle session "COMMIT"

              match commitResult with
              | Affected 0UL -> ()
              | result -> failtestf "expected the disjoint transaction to commit, got %A" result

              match handle other "SELECT id FROM tx_other" |> snd with
              | ResultSet(_, [ [ Some "99" ] ]) -> ()
              | result -> failtestf "expected the concurrent write to survive the commit, got %A" result

              match handle other "SELECT id FROM tx_m" |> snd with
              | ResultSet(_, [ [ Some "1" ] ]) -> ()
              | result -> failtestf "expected the transaction's own write to also be there, got %A" result

          testCase "concurrent transactions preserve tables created by other transactions"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let first, _ = handle (create 1 store) "BEGIN"
              let second, _ = handle (create 2 store) "BEGIN"
              let first, firstCreate = handle first "CREATE TABLE tx_created_first (id INT PRIMARY KEY)"
              let second, secondCreate = handle second "CREATE TABLE tx_created_second (id INT PRIMARY KEY)"

              Expect.equal firstCreate (Affected 0UL) "the first private catalog accepts its table"
              Expect.equal secondCreate (Affected 0UL) "the second private catalog accepts its table"
              Expect.equal (handle first "COMMIT" |> snd) (Affected 0UL) "the first catalog commits"
              Expect.equal (handle second "COMMIT" |> snd) (Affected 0UL) "the disjoint second catalog also commits"

              match handle (create 3 store) "SHOW TABLES" |> snd with
              | ResultSet(_, rows) ->
                  let names = rows |> List.choose List.tryHead |> List.choose id |> Set.ofList
                  Expect.isTrue (Set.contains "tx_created_first" names) "the first table remains visible"
                  Expect.isTrue (Set.contains "tx_created_second" names) "the second table is published"
              | result -> failtestf "expected both committed tables, got %A" result

          testCase "a qualified cross-database transaction merges a disjoint concurrent row"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              Fsdb.Storage.createDatabase store "tx_db_x" |> ignore
              Fsdb.Storage.createDatabase store "tx_db_y" |> ignore

              let a = create 1 store
              let a, _ = handle a "USE tx_db_x"
              let a, _ = handle a "CREATE TABLE tx_db_y.t (id INT PRIMARY KEY)"
              let a, _ = handle a "BEGIN"
              let a, _ = handle a "INSERT INTO tx_db_y.t VALUES (1)"

              let b = create 2 store
              let b, _ = handle b "USE tx_db_y"
              use otherStarted = new Threading.ManualResetEventSlim(false)

              let bInsert =
                  Threading.Tasks.Task.Run(fun () ->
                      otherStarted.Set()
                      handle b "INSERT INTO t VALUES (2)")

              Expect.isTrue (otherStarted.Wait(TimeSpan.FromSeconds 1.0)) "the concurrent writer to tx_db_y started"

              Expect.isTrue
                  (bInsert.Wait(TimeSpan.FromSeconds 5.0))
                  "the disjoint row write completes while the transaction remains open"

              match bInsert.GetAwaiter().GetResult() |> snd with
              | Affected 1UL -> ()
              | result -> failtestf "expected the concurrent insert to succeed, got %A" result

              let _, commitResult = handle a "COMMIT"

              match commitResult with
              | Affected 0UL -> ()
              | result -> failtestf "expected the disjoint row to merge at commit, got %A" result

              match handle b "SELECT id FROM t ORDER BY id" |> snd with
              | ResultSet(_, [ [ Some "1" ]; [ Some "2" ] ]) -> ()
              | result -> failtestf "expected both the transaction's row and the concurrent row to survive — neither lost, got %A" result

          testCase "an open transaction in one database doesn't block a write to an unrelated database"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              Fsdb.Storage.createDatabase store "tx_db_a" |> ignore
              Fsdb.Storage.createDatabase store "tx_db_b" |> ignore

              let a = create 1 store
              let a, _ = handle a "USE tx_db_a"
              let a, _ = handle a "CREATE TABLE t (id INT)"
              let a, _ = handle a "BEGIN"
              let a, _ = handle a "INSERT INTO t VALUES (1)"

              let b = create 2 store
              let b, _ = handle b "USE tx_db_b"
              let b, _ = handle b "CREATE TABLE t (id INT)"

              let bInsert = Threading.Tasks.Task.Run(fun () -> handle b "INSERT INTO t VALUES (99)")

              Expect.isTrue
                  (bInsert.Wait(TimeSpan.FromSeconds 5.0))
                  "the unrelated database's write completed without waiting for tx_db_a's still-open transaction"

              match bInsert.GetAwaiter().GetResult() |> snd with
              | Affected 1UL -> ()
              | result -> failtestf "expected the unrelated database's insert to succeed, got %A" result

              handle a "ROLLBACK" |> ignore

          testCase "a qualified foreign key doesn't serialize writes to an unrelated database"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let setup = create 1 store
              for sql in
                  [ "CREATE DATABASE fk_parent_db"
                    "CREATE DATABASE fk_child_db"
                    "CREATE DATABASE fk_unrelated_db"
                    "CREATE TABLE fk_parent_db.parent (id INT PRIMARY KEY)"
                    "CREATE TABLE fk_child_db.child (parent_id INT, FOREIGN KEY (parent_id) REFERENCES fk_parent_db.parent (id))"
                    "CREATE TABLE fk_unrelated_db.t (id INT PRIMARY KEY)"
                    "INSERT INTO fk_parent_db.parent VALUES (1)" ] do
                  match handle setup sql |> snd with
                  | Err(code, message) -> failtestf "%s failed: %d %s" sql code message
                  | _ -> ()

              let parentSlot = store.Databases.["fk_parent_db"]
              use entered = new Threading.ManualResetEventSlim(false)
              use release = new Threading.ManualResetEventSlim(false)
              let blocker =
                  Threading.Tasks.Task.Run(fun () ->
                      lock parentSlot (fun () ->
                          entered.Set()
                          release.Wait()))

              Expect.isTrue (entered.Wait(TimeSpan.FromSeconds 1.0)) "the parent slot is held"
              let writer =
                  Threading.Tasks.Task.Run(fun () ->
                      handle (create 2 store) "INSERT INTO fk_unrelated_db.t VALUES (1)" |> snd)

              let completedWhileBlocked = writer.Wait(TimeSpan.FromSeconds 1.0)
              let transaction =
                  Threading.Tasks.Task.Run(fun () ->
                      let session, _ = handle (create 3 store) "BEGIN"
                      let session, inserted = handle session "INSERT INTO fk_unrelated_db.t VALUES (2)"
                      let _, committed = handle session "COMMIT"
                      inserted, committed)
              let transactionCompletedWhileBlocked = transaction.Wait(TimeSpan.FromSeconds 1.0)
              use childStarted = new Threading.ManualResetEventSlim(false)
              let childWriter =
                  Threading.Tasks.Task.Run(fun () ->
                      childStarted.Set()
                      handle (create 4 store) "INSERT INTO fk_child_db.child VALUES (1)" |> snd)
              let childStartedWhileBlocked = childStarted.Wait(TimeSpan.FromSeconds 1.0)
              let childCompletedWhileBlocked =
                  try
                      childStartedWhileBlocked && childWriter.Wait(TimeSpan.FromMilliseconds 100.0)
                  finally
                      release.Set()
              Expect.isTrue (blocker.Wait(TimeSpan.FromSeconds 5.0)) "the blocker exits"
              Expect.isTrue (writer.Wait(TimeSpan.FromSeconds 5.0)) "the writer exits"
              Expect.isTrue (transaction.Wait(TimeSpan.FromSeconds 5.0)) "the transaction exits"
              Expect.isTrue (childWriter.Wait(TimeSpan.FromSeconds 5.0)) "the child writer exits"
              Expect.isTrue completedWhileBlocked "the unrelated write completes without the parent slot"
              Expect.isTrue transactionCompletedWhileBlocked "the unrelated transaction commits without the parent slot"
              Expect.isTrue childStartedWhileBlocked "the child write starts"
              Expect.isFalse childCompletedWhileBlocked "the child write waits for the parent slot"
              Expect.equal writer.Result (Affected 1UL) "the unrelated write succeeds"
              Expect.equal transaction.Result (Affected 1UL, Affected 0UL) "the unrelated transaction succeeds"
              Expect.equal childWriter.Result (Affected 1UL) "the child write succeeds after the parent slot releases"

          testCase "row locks in separate databases use separate namespaces"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let tableName = "t"

              let legacyStripe databaseName =
                  HashCode.Combine(
                      StringComparer.OrdinalIgnoreCase.GetHashCode databaseName,
                      StringComparer.OrdinalIgnoreCase.GetHashCode tableName
                  )
                  &&& Int32.MaxValue
                  |> fun value -> value % 4096

              let firstDatabase, secondDatabase =
                  seq { 0 .. 10000 }
                  |> Seq.map (sprintf "tx_lock_db_%d")
                  |> Seq.groupBy legacyStripe
                  |> Seq.map (snd >> Seq.truncate 2 >> Seq.toList)
                  |> Seq.find (fun names -> names.Length = 2)
                  |> function
                      | [ first; second ] -> first, second
                      | _ -> failwith "expected a pair of database names"

              for databaseName in [ firstDatabase; secondDatabase ] do
                  Fsdb.Storage.createDatabase store databaseName |> ignore
                  let setup = create 1 store
                  let setup, _ = handle setup $"USE {databaseName}"
                  let setup, _ = handle setup "CREATE TABLE t (id INT PRIMARY KEY, n INT)"
                  handle setup "INSERT INTO t VALUES (1, 0)" |> ignore

              let first = create 2 store
              let first, _ = handle first $"USE {firstDatabase}"
              let first, _ = handle first "BEGIN"
              let first, firstUpdate = handle first "UPDATE t SET n = n + 1 WHERE id = 1"
              Expect.equal firstUpdate (Affected 1UL) "the first database claims its row"

              let second = create 3 store
              let second, _ = handle second $"USE {secondDatabase}"
              let second, _ = handle second "SET innodb_lock_wait_timeout = 1"
              let second, _ = handle second "BEGIN"
              let second, secondUpdate = handle second "UPDATE t SET n = n + 1 WHERE id = 1"
              Expect.equal secondUpdate (Affected 1UL) "an unrelated database does not share the first database's row lock"

              handle second "ROLLBACK" |> ignore
              handle first "ROLLBACK" |> ignore

          testCase "a cancelled transaction statement leaves later transactions usable"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let session = create 1 store
              let session, _ = handle session "CREATE TABLE tx_cancel (id INT PRIMARY KEY, v INT)"
              let session, _ = handle session "INSERT INTO tx_cancel VALUES (1, 1)"
              let session, _ = handle session "BEGIN"

              use cts = new Threading.CancellationTokenSource()
              cts.Cancel()
              Fsdb.Storage.queryCancellation.Value <- cts.Token

              let threw =
                  try
                      handle session "UPDATE tx_cancel SET v = v + 1 WHERE id = 1" |> ignore
                      false
                  with :? OperationCanceledException ->
                      true

              Fsdb.Storage.queryCancellation.Value <- Threading.CancellationToken.None
              Expect.isTrue threw "expected the cancelled statement to throw OperationCanceledException"

              let fresh = create 2 store
              let fresh, _ = handle fresh "BEGIN"

              match handle fresh "UPDATE tx_cancel SET v = v + 1 WHERE id = 1" |> snd with
              | Affected 1UL -> ()
              | result -> failtestf "expected a later transaction to remain usable, got %A" result

          testCase "cancellation interrupts a queued row-lock wait"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let setup, _ = handle (create 1 store) "CREATE TABLE tx_queued_cancel (id INT PRIMARY KEY, v INT)"
              let _, _ = handle setup "INSERT INTO tx_queued_cancel VALUES (1, 0)"
              let owner, _ = handle (create 2 store) "BEGIN"
              let owner, _ = handle owner "UPDATE tx_queued_cancel SET v = 1 WHERE id = 1"
              let waiter, _ = handle (create 3 store) "SET innodb_lock_wait_timeout = 5"
              let waiter, _ = handle waiter "BEGIN"
              use cancellation = new Threading.CancellationTokenSource()
              use started = new Threading.ManualResetEventSlim(false)

              let waiting =
                  Threading.Tasks.Task.Run(fun () ->
                      Fsdb.Storage.queryCancellation.Value <- cancellation.Token
                      started.Set()

                      try
                          try
                              Choice1Of2(handle waiter "UPDATE tx_queued_cancel SET v = 2 WHERE id = 1")
                          with :? OperationCanceledException ->
                              Choice2Of2()
                      finally
                          Fsdb.Storage.queryCancellation.Value <- Threading.CancellationToken.None)

              Expect.isTrue (started.Wait(TimeSpan.FromSeconds 1.0)) "the competing update starts"
              Threading.Thread.Sleep 100
              cancellation.Cancel()
              let cancelledWhileQueued = waiting.Wait(TimeSpan.FromSeconds 1.0)
              handle owner "ROLLBACK" |> ignore
              Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 2.0)) "the queued update terminates"

              match waiting.Result with
              | Choice2Of2() -> ()
              | Choice1Of2(waiter, result) ->
                  handle waiter "ROLLBACK" |> ignore
                  failtestf "expected cancellation, got %A" result

              Expect.isTrue cancelledWhileQueued "cancellation wakes the row-lock waiter"

              let fresh, _ = handle (create 4 store) "BEGIN"
              let fresh, result = handle fresh "UPDATE tx_queued_cancel SET v = v + 1 WHERE id = 1"
              Expect.equal result (Affected 1UL) "the cancelled wait leaves the row lock reusable"
              Expect.equal (handle fresh "COMMIT" |> snd) (Affected 0UL) "the replacement transaction commits"

          testCase "an internal exception rolls back permanent and temporary writes"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let registry =
                  Fsdb.Functions.empty
                  |> Fsdb.Functions.registerScalar "FAIL_UNEXPECTEDLY" (fun _ -> invalidOp "injected failure")
              let session = { create 1 store with CustomFunctions = registry }
              let session, _ = handle session "CREATE TABLE tx_abort (id INT PRIMARY KEY, v INT)"
              let session, _ = handle session "INSERT INTO tx_abort VALUES (1, 1)"
              let session, _ = handle session "CREATE TEMPORARY TABLE tx_abort_temp (id INT PRIMARY KEY)"
              let session, _ = handle session "BEGIN"
              let session, firstResult = handle session "UPDATE tx_abort SET v = 2 WHERE id = 1"
              Expect.equal firstResult (Affected 1UL) "the permanent write succeeds"
              let session, temporaryWrite = handle session "INSERT INTO tx_abort_temp VALUES (1)"
              Expect.equal temporaryWrite (Affected 1UL) "the temporary write succeeds"

              let session, failure = handle session "SELECT FAIL_UNEXPECTEDLY()"
              Expect.equal failure (Err(1105, "Internal error")) "the handler contains the exception"
              Expect.isTrue session.Tx.IsNone "expected the broken statement to abort the whole transaction"
              Expect.equal
                  (handle session "SELECT id FROM tx_abort_temp" |> snd)
                  (ResultSet([ "id" ], []))
                  "the temporary table survives and its transaction writes roll back"

              let session, _ = handle session "COMMIT"
              Expect.equal (handle session "SELECT v FROM tx_abort" |> snd)
                  (ResultSet([ "v" ], [ [ Some "1" ] ])) "COMMIT cannot publish the aborted update"

          testCase "a transaction can retry after its row wait times out"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let first = create 1 store
              let first, _ = handle first "CREATE TABLE tx_hot (id INT PRIMARY KEY, n INT)"
              let first, _ = handle first "INSERT INTO tx_hot VALUES (1, 0)"
              let first, _ = handle first "BEGIN"
              let second, _ = handle (create 2 store) "SET innodb_lock_wait_timeout = 1"
              let second, _ = handle second "BEGIN"
              let first, firstUpdate = handle first "UPDATE tx_hot SET n = n + 1 WHERE id = 1"

              match firstUpdate with
              | Affected 1UL -> ()
              | result -> failtestf "expected the first increment to succeed, got %A" result

              let second, timedOut = handle second "UPDATE tx_hot SET n = n + 1 WHERE id = 1"

              match timedOut with
              | Err(1205, _) -> ()
              | result -> failtestf "expected the row wait to time out, got %A" result

              let _, firstCommit = handle first "COMMIT"
              Expect.equal firstCommit (Affected 0UL) "the first writer commits"

              let second, secondUpdate = handle second "UPDATE tx_hot SET n = n + 1 WHERE id = 1"
              Expect.equal secondUpdate (Affected 1UL) "the timed-out transaction can retry"
              Expect.equal (handle second "COMMIT" |> snd) (Affected 0UL) "the retry commits"

              match handle (create 3 store) "SELECT n FROM tx_hot WHERE id = 1" |> snd with
              | ResultSet(_, [ [ Some "2" ] ]) -> ()
              | result -> failtestf "expected both serialized increments, got %A" result

          testCase "a row-lock cycle returns 1213 and rolls back the victim"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let setup, _ = handle (create 1 store) "CREATE TABLE tx_deadlock (id INT PRIMARY KEY, n INT)"
              let _, _ = handle setup "INSERT INTO tx_deadlock VALUES (1, 0), (2, 0)"
              let first, _ = handle (create 2 store) "BEGIN"
              let second, _ = handle (create 3 store) "SET innodb_lock_wait_timeout = 1"
              let second, _ = handle second "BEGIN"
              let first, _ = handle first "UPDATE tx_deadlock SET n = 1 WHERE id = 1"
              let second, _ = handle second "UPDATE tx_deadlock SET n = 2 WHERE id = 2"

              let firstWaiting =
                  Threading.Tasks.Task.Run(fun () ->
                      handle first "UPDATE tx_deadlock SET n = 1 WHERE id = 2")

              Expect.isFalse (firstWaiting.Wait(TimeSpan.FromMilliseconds 100.0)) "the first transaction waits for row two"
              let second, deadlock = handle second "UPDATE tx_deadlock SET n = 2 WHERE id = 1"

              if second.Tx.IsSome then
                  handle second "ROLLBACK" |> ignore

              Expect.isTrue (firstWaiting.Wait(TimeSpan.FromSeconds 2.0)) "releasing the victim lets the survivor continue"
              let first, firstResult = firstWaiting.Result
              Expect.equal firstResult (Affected 1UL) "the surviving transaction acquires row two"
              Expect.equal (handle first "COMMIT" |> snd) (Affected 0UL) "the survivor commits"

              match Fsdb.Executor.errorInfo deadlock with
              | Some error when error.Code = 1213 ->
                  Expect.equal error.State "40001" "deadlocks use MySQL's transaction-rollback SQLSTATE"
                  Expect.equal error.Message "Deadlock found when trying to get lock; try restarting transaction" "deadlock message"
                  Expect.isNone second.Tx "the deadlock victim transaction is gone"
              | _ -> failtestf "expected a 1213 deadlock victim, got %A" deadlock

          testCase "deadlock detection chooses the transaction with less row ownership"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let setup, _ = handle (create 1 store) "CREATE TABLE tx_deadlock_cost (id INT PRIMARY KEY, n INT)"
              let _, _ = handle setup "INSERT INTO tx_deadlock_cost VALUES (1, 0), (2, 0), (3, 0), (4, 0)"
              let smaller, _ = handle (create 2 store) "BEGIN"
              let larger, _ = handle (create 3 store) "BEGIN"
              let smaller, _ = handle smaller "UPDATE tx_deadlock_cost SET n = 1 WHERE id = 1"
              let larger, _ = handle larger "UPDATE tx_deadlock_cost SET n = 2 WHERE id = 2"
              let larger, _ = handle larger "UPDATE tx_deadlock_cost SET n = 2 WHERE id = 3"
              let larger, _ = handle larger "UPDATE tx_deadlock_cost SET n = 2 WHERE id = 4"

              let smallerWaiting =
                  Threading.Tasks.Task.Run(fun () ->
                      handle smaller "UPDATE tx_deadlock_cost SET n = 1 WHERE id = 2")

              Expect.isFalse (smallerWaiting.Wait(TimeSpan.FromMilliseconds 100.0)) "the smaller transaction waits for row two"
              let larger, largerResult = handle larger "UPDATE tx_deadlock_cost SET n = 2 WHERE id = 1"
              Expect.isTrue (smallerWaiting.Wait(TimeSpan.FromSeconds 2.0)) "the selected victim releases its row"
              let smaller, smallerResult = smallerWaiting.Result

              if smaller.Tx.IsSome then
                  handle smaller "ROLLBACK" |> ignore

              if larger.Tx.IsSome then
                  handle larger "ROLLBACK" |> ignore

              match Fsdb.Executor.errorInfo smallerResult with
              | Some error ->
                  Expect.equal error.Code 1213 "the smaller transaction is the victim"
                  Expect.equal error.State "40001" "the selected victim keeps the deadlock SQLSTATE"
                  Expect.isNone smaller.Tx "the selected victim is rolled back"
              | None -> failtestf "expected the smaller transaction to deadlock, got %A" smallerResult

              Expect.equal largerResult (Affected 1UL) "the larger transaction survives and acquires row one"

          testCase "deadlock victim cost counts changed rows rather than lock stripes"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let setup, _ = handle (create 1 store) "CREATE TABLE tx_deadlock_collision (id INT PRIMARY KEY, n INT)"

              let seedRows =
                  [ for id in 1L .. 4097L -> [ VInt id; VInt 0L ] ]

              match
                  Fsdb.Storage.insertRows
                      store
                      Fsdb.Storage.defaultDatabase
                      "tx_deadlock_collision"
                      None
                      seedRows
              with
              | Ok outcome -> Expect.equal outcome.Affected 4097 "all collision rows are seeded"
              | Error error -> failtestf "expected collision rows to insert, got %A" error

              let smaller, _ = handle (create 2 store) "BEGIN"
              let larger, _ = handle (create 3 store) "BEGIN"
              let smaller, _ = handle smaller "UPDATE tx_deadlock_collision SET n = 1 WHERE id = 2"

              let larger, largerUpdate =
                  handle larger "UPDATE tx_deadlock_collision SET n = 2 WHERE id IN (1, 4097)"

              Expect.equal largerUpdate (Affected 2UL) "the larger transaction changes two rows on one lock stripe"

              let smallerWaiting =
                  Threading.Tasks.Task.Run(fun () ->
                      handle smaller "UPDATE tx_deadlock_collision SET n = 1 WHERE id = 1")

              Expect.isFalse (smallerWaiting.Wait(TimeSpan.FromMilliseconds 100.0)) "the smaller transaction waits"
              let larger, largerResult = handle larger "UPDATE tx_deadlock_collision SET n = 2 WHERE id = 2"
              Expect.isTrue (smallerWaiting.Wait(TimeSpan.FromSeconds 2.0)) "the selected victim releases its row"
              let smaller, smallerResult = smallerWaiting.Result

              if larger.Tx.IsSome then
                  handle larger "ROLLBACK" |> ignore

              match Fsdb.Executor.errorInfo smallerResult with
              | Some error ->
                  Expect.equal error.Code 1213 "the one-row transaction is the victim"
                  Expect.equal error.State "40001" "the selected victim keeps the deadlock SQLSTATE"
                  Expect.isNone smaller.Tx "the victim transaction is rolled back"
              | None -> failtestf "expected the smaller transaction to deadlock, got %A" smallerResult

              Expect.equal largerResult (Affected 1UL) "the two-row transaction survives despite sharing one stripe"

          testCase "deadlock detection follows cycles longer than two transactions"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let setup, _ = handle (create 1 store) "CREATE TABLE tx_deadlock_three (id INT PRIMARY KEY, n INT)"
              let _, _ = handle setup "INSERT INTO tx_deadlock_three VALUES (1, 0), (2, 0), (3, 0)"
              let first, _ = handle (create 2 store) "BEGIN"
              let second, _ = handle (create 3 store) "BEGIN"
              let third, _ = handle (create 4 store) "BEGIN"
              let first, _ = handle first "UPDATE tx_deadlock_three SET n = 1 WHERE id = 1"
              let second, _ = handle second "UPDATE tx_deadlock_three SET n = 2 WHERE id = 2"
              let third, _ = handle third "UPDATE tx_deadlock_three SET n = 3 WHERE id = 3"

              let firstWaiting =
                  Threading.Tasks.Task.Run(fun () ->
                      handle first "UPDATE tx_deadlock_three SET n = 1 WHERE id = 2")

              Expect.isFalse (firstWaiting.Wait(TimeSpan.FromMilliseconds 100.0)) "the first transaction waits for the second"

              let secondWaiting =
                  Threading.Tasks.Task.Run(fun () ->
                      handle second "UPDATE tx_deadlock_three SET n = 2 WHERE id = 3")

              Expect.isFalse (secondWaiting.Wait(TimeSpan.FromMilliseconds 100.0)) "the second transaction waits for the third"
              let third, thirdResult = handle third "UPDATE tx_deadlock_three SET n = 3 WHERE id = 1"

              match Fsdb.Executor.errorInfo thirdResult with
              | Some error -> Expect.equal error.Code 1213 "the newest equal-cost transaction closes and loses the cycle"
              | None -> failtestf "expected the third transaction to deadlock, got %A" thirdResult

              Expect.isNone third.Tx "the third transaction is rolled back"
              Expect.isTrue (secondWaiting.Wait(TimeSpan.FromSeconds 2.0)) "the second transaction continues after row three is released"
              let second, secondResult = secondWaiting.Result
              Expect.equal secondResult (Affected 1UL) "the second transaction acquires row three"
              Expect.equal (handle second "COMMIT" |> snd) (Affected 0UL) "the second transaction commits"
              Expect.isTrue (firstWaiting.Wait(TimeSpan.FromSeconds 2.0)) "the first transaction continues after row two is released"
              let first, firstResult = firstWaiting.Result
              Expect.equal firstResult (Affected 1UL) "the first transaction acquires row two"
              Expect.equal (handle first "COMMIT" |> snd) (Affected 0UL) "the first transaction commits"

          testCase "a timed-out multi-row wait releases its partial claims"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let setup = create 1 store
              let setup, _ = handle setup "CREATE TABLE tx_hot (id INT PRIMARY KEY, n INT)"
              let _, _ = handle setup "INSERT INTO tx_hot VALUES (1, 0), (2, 0)"

              let owner, _ = handle (create 2 store) "BEGIN"
              let owner, _ = handle owner "UPDATE tx_hot SET n = n + 1 WHERE id = 2"
              let waiter, _ = handle (create 3 store) "SET innodb_lock_wait_timeout = 1"
              let waiter, _ = handle waiter "BEGIN"

              match handle waiter "UPDATE tx_hot SET n = n + 1 WHERE id >= 1 AND id <= 2" |> snd with
              | Err(1205, _) -> ()
              | result -> failtestf "expected the second row claim to time out, got %A" result

              let independent, _ = handle (create 4 store) "BEGIN"

              match handle independent "UPDATE tx_hot SET n = n + 1 WHERE id = 1" with
              | independent, Affected 1UL ->
                  Expect.equal (handle independent "COMMIT" |> snd) (Affected 0UL) "the released row claim commits"
              | _, result -> failtestf "expected the partial claim on row one to be released, got %A" result

              handle waiter "ROLLBACK" |> ignore
              handle owner "ROLLBACK" |> ignore

          testCase "literal IN updates claim every indexed row before execution"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let setup, _ = handle (create 1 store) "CREATE TABLE tx_in_claims (id INT PRIMARY KEY, n INT)"
              let _, _ = handle setup "INSERT INTO tx_in_claims VALUES (1, 0), (2, 0), (3, 0)"
              let owner, _ = handle (create 2 store) "BEGIN"
              let owner, ownerUpdate = handle owner "UPDATE tx_in_claims SET n = 10 WHERE id = 2"
              Expect.equal ownerUpdate (Affected 1UL) "the owner claims row two"
              let waiter, _ = handle (create 3 store) "BEGIN"
              use started = new Threading.ManualResetEventSlim(false)

              let waiting =
                  Threading.Tasks.Task.Run(fun () ->
                      started.Set()
                      handle waiter "UPDATE tx_in_claims SET n = n + 1 WHERE id IN (1, 2)")

              Expect.isTrue (started.Wait(TimeSpan.FromSeconds 1.0)) "the competing update starts"
              let blocked = not (waiting.Wait(TimeSpan.FromMilliseconds 100.0))
              let ownerCommit = handle owner "COMMIT" |> snd
              Expect.equal ownerCommit (Affected 0UL) "the owner commits"
              Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 2.0)) "the IN update continues after row two is released"
              let waiter, waiterUpdate = waiting.Result
              let waiterCommit = handle waiter "COMMIT" |> snd

              Expect.isTrue blocked "the IN update waits before reading any claimed row"
              Expect.equal waiterUpdate (Affected 2UL) "both listed rows are updated"
              Expect.equal waiterCommit (Affected 0UL) "the serialized update commits"

              match handle (create 4 store) "SELECT id, n FROM tx_in_claims ORDER BY id" |> snd with
              | ResultSet(_, [ [ Some "1"; Some "1" ]; [ Some "2"; Some "11" ]; [ Some "3"; Some "0" ] ]) -> ()
              | result -> failtestf "expected the serialized literal-IN values, got %A" result

          testCase "concurrent transactions merge updates to different rows in the same table"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let setup = create 1 store
              let setup, _ = handle setup "CREATE TABLE tx_rows (id INT PRIMARY KEY, n INT)"
              let setup, _ = handle setup "INSERT INTO tx_rows VALUES (1, 0), (2, 0)"
              let first, _ = handle (create 2 store) "BEGIN"
              let second, _ = handle (create 3 store) "BEGIN"
              let first, firstUpdate = handle first "UPDATE tx_rows SET n = 10 WHERE id = 1"
              let second, secondUpdate = handle second "UPDATE tx_rows SET n = 20 WHERE id = 2"
              Expect.equal firstUpdate (Affected 1UL) "first snapshot updated its row"
              Expect.equal secondUpdate (Affected 1UL) "second snapshot updated its row"

              let firstCommit = Threading.Tasks.Task.Run(fun () -> handle first "COMMIT")
              let secondCommit = Threading.Tasks.Task.Run(fun () -> handle second "COMMIT")
              Threading.Tasks.Task.WaitAll [| firstCommit :> Threading.Tasks.Task; secondCommit :> Threading.Tasks.Task |]
              Expect.equal (firstCommit.Result |> snd) (Affected 0UL) "first commit succeeds"
              Expect.equal (secondCommit.Result |> snd) (Affected 0UL) "second commit succeeds"

              match handle setup "SELECT id, n FROM tx_rows ORDER BY id" |> snd with
              | ResultSet(_, [ [ Some "1"; Some "10" ]; [ Some "2"; Some "20" ] ]) -> ()
              | result -> failtestf "expected both disjoint updates to survive, got %A" result

          testCase "a full-scan update waits for a transaction changing the same row"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let setup = create 1 store
              handle setup "CREATE TABLE tx_scan_wait (id INT, n INT)" |> ignore
              handle setup "INSERT INTO tx_scan_wait VALUES (1, 0)" |> ignore
              let first, _ = handle (create 2 store) "BEGIN"
              let first, firstUpdate = handle first "UPDATE tx_scan_wait SET n = n + 1 WHERE id = 1"
              Expect.equal firstUpdate (Affected 1UL) "the first full-scan update changes its row"
              let second, _ = handle (create 3 store) "BEGIN"
              use started = new Threading.ManualResetEventSlim(false)
              let waiting =
                  Threading.Tasks.Task.Run(fun () ->
                      started.Set()
                      handle second "UPDATE tx_scan_wait SET n = n + 1 WHERE id = 1")
              Expect.isTrue (started.Wait(TimeSpan.FromSeconds 1.0)) "the competing update starts"
              let blocked = not (waiting.Wait(TimeSpan.FromMilliseconds 100.0))
              let firstCommit = handle first "COMMIT" |> snd
              Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 3.0)) "the competing update completes after commit"
              let second, secondUpdate = waiting.Result
              let secondCommit = handle second "COMMIT" |> snd
              Expect.isTrue blocked "the second full-scan writer waits for the first"
              Expect.equal firstCommit (Affected 0UL) "the first update commits"
              Expect.equal secondUpdate (Affected 1UL) "the waiting update changes one row"
              Expect.equal secondCommit (Affected 0UL) "the waiting update commits"
              match handle setup "SELECT n FROM tx_scan_wait" |> snd with
              | ResultSet(_, [ [ Some "2" ] ]) -> ()
              | result -> failtestf "expected the two increments to serialize, got %A" result

          testCase "unindexed writes protect scanned primary gaps at repeatable read and serializable"
          <| fun _ ->
              let run session statement expected =
                  let session, result = handle session statement
                  Expect.equal result (Affected expected) statement
                  session

              for isolation, sql, id, changed, shouldWait in
                  [ "REPEATABLE READ", "UPDATE gap_scan SET n=n+1 WHERE selector=1", 5, 1UL, true
                    "REPEATABLE READ", "UPDATE gap_scan SET n=n+1 WHERE selector=99", 15, 0UL, true
                    "SERIALIZABLE", "DELETE FROM gap_scan WHERE selector=1", 25, 1UL, true
                    "SERIALIZABLE", "DELETE FROM gap_scan WHERE selector=99", 35, 0UL, true
                    "READ COMMITTED", "UPDATE gap_scan SET n=n+1 WHERE selector=1", 15, 1UL, false
                    "READ COMMITTED", "DELETE FROM gap_scan WHERE selector=99", 35, 0UL, false ] do
                  let store = Fsdb.Storage.create ()
                  let setup = run (create 1 store) "CREATE TABLE gap_scan(id INT PRIMARY KEY,selector INT,n INT)" 0UL
                  run setup "INSERT INTO gap_scan VALUES (10,0,0),(20,1,0),(30,0,0)" 3UL |> ignore
                  let writer = run (create 2 store) ("SET SESSION TRANSACTION ISOLATION LEVEL " + isolation) 0UL
                  let writer = run writer "BEGIN" 0UL
                  let writer = run writer sql changed
                  let peer = run (create 3 store) "SET SESSION innodb_lock_wait_timeout=3" 0UL
                  use started = new Threading.ManualResetEventSlim(false)
                  let insert =
                      Threading.Tasks.Task.Run(fun () ->
                          started.Set()
                          handle peer (sprintf "INSERT INTO gap_scan VALUES (%d,2,0)" id) |> snd)
                  Expect.isTrue (started.Wait(TimeSpan.FromSeconds 1.0)) "the competing insert starts"
                  let completed = insert.Wait(TimeSpan.FromMilliseconds 150.0)
                  run writer "ROLLBACK" 0UL |> ignore
                  Expect.isTrue (insert.Wait(TimeSpan.FromSeconds 3.0)) "the insert completes after the writer releases its locks"
                  Expect.equal completed (not shouldWait) (isolation + " insert beside " + sql)
                  Expect.equal insert.Result (Affected 1UL) "the insert succeeds"

          testCase "unindexed writes protect the empty index scan but skip an impossible predicate"
          <| fun _ ->
              for key in [ ""; " PRIMARY KEY" ] do
                  for condition, shouldWait in [ "selector=17", true; "1=0", false ] do
                      let store = Fsdb.Storage.create ()
                      let setup = create 1 store
                      let createSql = sprintf "CREATE TABLE empty_scan(id INT%s,selector INT,n INT)" key
                      Expect.equal (handle setup createSql |> snd) (Affected 0UL) createSql
                      let writer, _ = handle (create 2 store) "BEGIN"
                      let sql = "UPDATE empty_scan SET n=1 WHERE " + condition
                      let writer, updated = handle writer sql
                      Expect.equal updated (Affected 0UL) sql
                      let peer, _ = handle (create 3 store) "SET SESSION innodb_lock_wait_timeout=1"
                      let result = handle peer "INSERT INTO empty_scan VALUES (15,1,0)" |> snd
                      Expect.equal (handle writer "ROLLBACK" |> snd) (Affected 0UL) "the scan releases its locks"
                      if shouldWait then
                          TestSupport.Sql.expectError 1205 result "the empty scan protects its final gap"
                      else
                          Expect.equal result (Affected 1UL) "an impossible filter avoids the scan"

          testCase "unindexed writes recheck a pending insert at the current scan position"
          <| fun _ ->
              let run session statement expected =
                  let session, result = handle session statement
                  Expect.equal result (Affected expected) statement
                  session

              for isolation, verb, finish, shouldWait, changed, rows in
                  [ "REPEATABLE READ", "UPDATE", "COMMIT", true, 2UL, [ "10", "0"; "15", "1"; "20", "1"; "30", "0" ]
                    "SERIALIZABLE", "DELETE", "ROLLBACK", true, 1UL, [ "10", "0"; "30", "0" ]
                    "READ COMMITTED", "UPDATE", "COMMIT", false, 1UL, [ "10", "0"; "15", "0"; "20", "1"; "30", "0" ]
                    "READ COMMITTED", "DELETE", "COMMIT", true, 2UL, [ "10", "0"; "30", "0" ] ] do
                  let store = Fsdb.Storage.create ()
                  let setup = run (create 1 store) "CREATE TABLE pending_scan(id INT PRIMARY KEY,selector INT,n INT)" 0UL
                  run setup "INSERT INTO pending_scan VALUES (10,0,0),(20,1,0),(30,0,0)" 3UL |> ignore
                  let owner = run (create 2 store) "BEGIN" 0UL
                  let owner = run owner "INSERT INTO pending_scan VALUES (15,1,0)" 1UL
                  let writer = run (create 3 store) ("SET SESSION TRANSACTION ISOLATION LEVEL " + isolation) 0UL
                  let writer = run writer "SET SESSION innodb_lock_wait_timeout=3" 0UL
                  let sql =
                      if verb = "UPDATE" then "UPDATE pending_scan SET n=n+1 WHERE selector=1"
                      else "DELETE FROM pending_scan WHERE selector=1"
                  use started = new Threading.ManualResetEventSlim(false)
                  let write =
                      Threading.Tasks.Task.Run(fun () ->
                          started.Set()
                          handle writer sql |> snd)
                  Expect.isTrue (started.Wait(TimeSpan.FromSeconds 1.0)) "the full-scan writer starts"
                  let completed = write.Wait(TimeSpan.FromMilliseconds 150.0)
                  run owner finish 0UL |> ignore
                  Expect.isTrue (write.Wait(TimeSpan.FromSeconds 3.0)) "the write completes after the insert finishes"
                  Expect.equal completed (not shouldWait) (isolation + " " + verb)
                  Expect.equal write.Result (Affected changed) "the write applies its predicate to the current rows"
                  let expected = rows |> List.map (fun (id, n) -> [ Some id; Some n ])
                  Expect.equal (handle setup "SELECT id,n FROM pending_scan ORDER BY id" |> snd)
                      (ResultSet([ "id"; "n" ], expected)) "committed row values match the scan schedule"

          testCase "unindexed write gaps survive rollback to a savepoint"
          <| fun _ ->
              for key in [ ""; " PRIMARY KEY" ] do
                  let store = Fsdb.Storage.create ()
                  let setup = create 1 store
                  let ddl = sprintf "CREATE TABLE savepoint_scan(id INT%s,selector INT,n INT)" key
                  Expect.equal (handle setup ddl |> snd) (Affected 0UL) ddl
                  Expect.equal (handle setup "INSERT INTO savepoint_scan VALUES (10,0,0)" |> snd) (Affected 1UL) "seed the scan"
                  let writer, _ = handle (create 2 store) "BEGIN"
                  let writer, _ = handle writer "SELECT * FROM savepoint_scan"
                  let writer, _ = handle writer "SAVEPOINT touched"
                  let writer, updated = handle writer "UPDATE savepoint_scan SET n=1 WHERE selector=99"
                  Expect.equal updated (Affected 0UL) "the full scan finds no matching row"
                  let writer, rolledBack = handle writer "ROLLBACK TO SAVEPOINT touched"
                  Expect.equal rolledBack (Affected 0UL) "restore the savepoint"
                  let peer, _ = handle (create 3 store) "SET SESSION innodb_lock_wait_timeout=1"
                  let result = handle peer "REPLACE INTO savepoint_scan VALUES (35,9,0)" |> snd
                  Expect.equal (handle writer "ROLLBACK" |> snd) (Affected 0UL) "release the transaction's scan claims"
                  TestSupport.Sql.expectError 1205 result "the retained gap blocks replacement insertion"

          testCase "unindexed writes with unknown columns leave insertion gaps open"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let setup = create 1 store
              Expect.equal (handle setup "CREATE TABLE invalid_scan(id INT PRIMARY KEY,selector INT,n INT)" |> snd)
                  (Affected 0UL) "create the scan target"
              Expect.equal (handle setup "INSERT INTO invalid_scan VALUES (10,0,0)" |> snd)
                  (Affected 1UL) "seed the scan target"
              for id, sql in
                  [ 15, "UPDATE invalid_scan SET missing=1 WHERE selector=9"
                    16, "UPDATE invalid_scan SET n=1 WHERE missing=9"
                    17, "DELETE FROM invalid_scan WHERE missing=9" ] do
                  let writer, _ = handle (create 2 store) "BEGIN"
                  let writer, failed = handle writer sql
                  TestSupport.Sql.expectError 1054 failed sql
                  let peer, _ = handle (create 3 store) "SET SESSION innodb_lock_wait_timeout=1"
                  let inserted = handle peer (sprintf "INSERT INTO invalid_scan VALUES (%d,0,0)" id) |> snd
                  Expect.equal (handle writer "ROLLBACK" |> snd) (Affected 0UL) "end the writer's transaction"
                  Expect.equal inserted (Affected 1UL) "binding failed before the scan could protect its gaps"

          testCase "an autocommit serializable scan tolerates commits to an independent table"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let setup = create 1 store
              for sql, count in
                  [ "CREATE TABLE isolated_scan(id INT PRIMARY KEY,selector INT,n INT)", 0UL
                    "CREATE TABLE independent_scan(id INT PRIMARY KEY)", 0UL
                    "INSERT INTO isolated_scan VALUES (1,1,0),(2,1,0),(3,1,0),(4,1,0)", 4UL ] do
                  Expect.equal (handle setup sql |> snd) (Affected count) sql
              let writer, _ = handle (create 2 store) "SET SESSION TRANSACTION ISOLATION LEVEL SERIALIZABLE"
              use started = new Threading.ManualResetEventSlim(false)
              let scan =
                  Threading.Tasks.Task.Run(fun () ->
                      started.Set()
                      handle writer "UPDATE isolated_scan SET n=n+1+SLEEP(0.1) WHERE selector=1" |> snd)
              Expect.isTrue (started.Wait(TimeSpan.FromSeconds 1.0)) "the writer starts"
              for id in 1 .. 10 do
                  Threading.Thread.Sleep 30
                  let inserted = handle setup (sprintf "INSERT INTO independent_scan VALUES (%d)" id) |> snd
                  Expect.equal inserted (Affected 1UL) "the unrelated insert commits"
              Expect.isTrue (scan.Wait(TimeSpan.FromSeconds 3.0)) "the protected scan completes"
              Expect.equal scan.Result (Affected 4UL) "independent commits do not invalidate the scan"
              Expect.equal (handle setup "SELECT SUM(n) AS total FROM isolated_scan" |> snd)
                  (ResultSet([ "total" ], [ [ Some "4" ] ])) "all four rows are committed"

          testCase "joined single-target updates rebase after a competing transaction commits"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let setup = create 1 store
              handle setup "CREATE TABLE tx_join_wait (id INT PRIMARY KEY, n INT)" |> ignore
              handle setup "CREATE TABLE tx_join_lookup (id INT PRIMARY KEY)" |> ignore
              handle setup "INSERT INTO tx_join_wait VALUES (1, 0)" |> ignore
              handle setup "INSERT INTO tx_join_lookup VALUES (1)" |> ignore
              let sql = "UPDATE tx_join_wait t JOIN tx_join_lookup l ON l.id=t.id SET t.n=t.n+1 WHERE t.id=1"
              let first, _ = handle (create 2 store) "BEGIN"
              let first, firstUpdate = handle first sql
              Expect.equal firstUpdate (Affected 1UL) "first joined update changes the row"
              let second, _ = handle (create 3 store) "BEGIN"
              use started = new Threading.ManualResetEventSlim(false)
              let waiting =
                  Threading.Tasks.Task.Run(fun () ->
                      started.Set()
                      handle second sql)
              Expect.isTrue (started.Wait(TimeSpan.FromSeconds 1.0)) "the second writer starts"
              let blocked = not (waiting.Wait(TimeSpan.FromMilliseconds 100.0))
              Expect.equal (handle first "COMMIT" |> snd) (Affected 0UL) "first writer commits"
              Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "second writer completes after commit"
              let second, secondUpdate = waiting.Result
              Expect.equal secondUpdate (Affected 1UL) "second writer updates the committed row"
              Expect.equal (handle second "COMMIT" |> snd) (Affected 0UL) "second writer commits"
              Expect.isTrue blocked "the second writer waited for the first"
              match handle setup "SELECT n FROM tx_join_wait WHERE id=1" |> snd with
              | ResultSet(_, [ [ Some "2" ] ]) -> ()
              | result -> failtestf "expected both joined increments, got %A" result

              let owner, _ = handle (create 4 store) "BEGIN"
              let owner, ownerUpdate = handle owner sql
              Expect.equal ownerUpdate (Affected 1UL) "the next transaction changes the row"
              let autocommitWriter = create 5 store
              use autocommitStarted = new Threading.ManualResetEventSlim(false)
              let autocommitUpdate =
                  Threading.Tasks.Task.Run(fun () ->
                      autocommitStarted.Set()
                      handle autocommitWriter sql |> snd)
              Expect.isTrue (autocommitStarted.Wait(TimeSpan.FromSeconds 1.0)) "autocommit writer starts"
              let autocommitBlocked = not (autocommitUpdate.Wait(TimeSpan.FromMilliseconds 100.0))
              Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "owner commits"
              Expect.isTrue (autocommitUpdate.Wait(TimeSpan.FromSeconds 5.0)) "autocommit writer resumes"
              Expect.isTrue autocommitBlocked "autocommit writer waited for the row owner"
              Expect.equal autocommitUpdate.Result (Affected 1UL) "autocommit writer commits its update"
              match handle setup "SELECT n FROM tx_join_wait WHERE id=1" |> snd with
              | ResultSet(_, [ [ Some "4" ] ]) -> ()
              | result -> failtestf "expected the autocommit increment after the owner, got %A" result

          testCase "CTE-joined update waits for its physical target and rebases"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let setup = create 1 store
              handle setup "CREATE TABLE tx_cte_target (id INT PRIMARY KEY, n INT)" |> ignore
              handle setup "INSERT INTO tx_cte_target VALUES (1, 0)" |> ignore
              let owner, _ = handle (create 2 store) "BEGIN"
              let owner, changed = handle owner "UPDATE tx_cte_target SET n=n+1 WHERE id=1"
              Expect.equal changed (Affected 1UL) "the owner changes the target row"
              let waiter, _ = handle (create 3 store) "BEGIN"
              let sql =
                  "WITH c AS (SELECT 1 AS id) "
                  + "UPDATE tx_cte_target t JOIN c ON c.id=t.id SET t.n=t.n+1 WHERE t.id=1"
              use started = new Threading.ManualResetEventSlim(false)
              let waiting =
                  Threading.Tasks.Task.Run(fun () ->
                      started.Set()
                      handle waiter sql)
              Expect.isTrue (started.Wait(TimeSpan.FromSeconds 1.0)) "the CTE writer starts"
              let blocked = not (waiting.Wait(TimeSpan.FromMilliseconds 100.0))
              Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "the owner commits"
              Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "the CTE writer resumes"
              let waiter, updated = waiting.Result
              Expect.isTrue blocked "the CTE writer waits for its physical target"
              Expect.equal updated (Affected 1UL) "the CTE writer updates the committed row"
              Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "the CTE writer commits"
              match handle setup "SELECT n FROM tx_cte_target WHERE id=1" |> snd with
              | ResultSet(_, [ [ Some "2" ] ]) -> ()
              | result -> failtestf "expected both increments after CTE write contention, got %A" result

          testCase "CTE-first joined view update waits for its physical target"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let setup = create 1 store
              handle setup "CREATE TABLE tx_cte_view_target(id INT PRIMARY KEY,n INT)" |> ignore
              handle setup "CREATE TABLE tx_cte_view_link(id INT PRIMARY KEY)" |> ignore
              handle setup "INSERT INTO tx_cte_view_target VALUES(1,0)" |> ignore
              handle setup "INSERT INTO tx_cte_view_link VALUES(1)" |> ignore
              handle setup "CREATE VIEW tx_cte_view AS SELECT t.id,t.n,l.id AS link_id FROM tx_cte_view_target t JOIN tx_cte_view_link l ON t.id=l.id" |> ignore
              let owner, _ = handle (create 2 store) "BEGIN"
              let owner, changed = handle owner "UPDATE tx_cte_view_target SET n=n+1 WHERE id=1"
              Expect.equal changed (Affected 1UL) "owner changes the physical row"
              let waiter, _ = handle (create 3 store) "BEGIN"
              let sql =
                  "WITH c AS (SELECT id FROM tx_cte_view_link) "
                  + "UPDATE c JOIN tx_cte_view v ON c.id=v.link_id SET v.n=v.n+1 WHERE c.id=1"
              use started = new Threading.ManualResetEventSlim(false)
              let waiting =
                  Threading.Tasks.Task.Run(fun () ->
                      started.Set()
                      handle waiter sql)
              Expect.isTrue (started.Wait(TimeSpan.FromSeconds 1.0)) "view writer starts"
              let blocked = not (waiting.Wait(TimeSpan.FromMilliseconds 100.0))
              Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "owner commits"
              Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "view writer resumes"
              let waiter, updated = waiting.Result
              Expect.isTrue blocked "view writer waits for physical target"
              Expect.equal updated (Affected 1UL) "view writer updates committed row"
              Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "view writer commits"
              match handle setup "SELECT n FROM tx_cte_view_target WHERE id=1" |> snd with
              | ResultSet(_, [ [ Some "2" ] ]) -> ()
              | result -> failtestf "expected both increments after view contention, got %A" result

          testCase "dependent CTE joined view update waits and rebases on its physical target"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let setup = create 1 store
              for sql in
                  [ "CREATE TABLE tx_chain_target(id INT PRIMARY KEY,n INT)"
                    "CREATE TABLE tx_chain_source(id INT,flag INT)"
                    "INSERT INTO tx_chain_target VALUES(1,0)"
                    "INSERT INTO tx_chain_source VALUES(1,7),(1,8)"
                    "CREATE VIEW tx_chain_view AS WITH ranked AS (SELECT id,ROW_NUMBER() OVER (PARTITION BY id ORDER BY flag) AS flag FROM tx_chain_source), filtered AS (SELECT DISTINCT id,flag FROM ranked) SELECT t.id,t.n,filtered.flag FROM filtered JOIN tx_chain_target t ON t.id=filtered.id WHERE t.n>=0 WITH CASCADED CHECK OPTION" ] do
                  match handle setup sql |> snd with
                  | Err(code, message) -> failtestf "%s failed: %d %s" sql code message
                  | _ -> ()
              let owner, _ = handle (create 2 store) "BEGIN"
              let owner, ownerWrite = handle owner "UPDATE tx_chain_target SET n=n+1 WHERE id=1"
              Expect.equal ownerWrite (Affected 1UL) "owner holds the physical row"
              let waiter, _ = handle (create 3 store) "BEGIN"
              use started = new Threading.ManualResetEventSlim(false)
              let waiting = Threading.Tasks.Task.Run(fun () ->
                  started.Set()
                  handle waiter "UPDATE tx_chain_view SET n=n+1 WHERE id=1")
              Expect.isTrue (started.Wait(TimeSpan.FromSeconds 1.0)) "view writer starts"
              let blocked = not (waiting.Wait(TimeSpan.FromMilliseconds 100.0))
              Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "owner commits"
              Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "view writer resumes"
              let waiter, result = waiting.Result
              Expect.isTrue blocked "dependent CTE view writer waits"
              Expect.equal result (Affected 1UL) "waiter updates the rebased row once"
              Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "waiter commits"
              match handle setup "SELECT n FROM tx_chain_target WHERE id=1" |> snd with
              | ResultSet(_, [ [ Some "2" ] ]) -> ()
              | result -> failtestf "expected both increments after dependent CTE view contention, got %A" result

          testCase "CTE-first CROSS STRAIGHT and NATURAL joined view updates wait for their physical target"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let setup = create 1 store
              handle setup "CREATE TABLE tx_cross_view_target(id INT PRIMARY KEY,n INT)" |> ignore
              handle setup "CREATE TABLE tx_cross_view_link(id INT PRIMARY KEY)" |> ignore
              handle setup "CREATE TABLE tx_cross_view_tail(k INT PRIMARY KEY)" |> ignore
              handle setup "CREATE TABLE tx_cross_natural_read(id INT PRIMARY KEY)" |> ignore
              handle setup "CREATE TABLE tx_cross_natural_next(id INT PRIMARY KEY)" |> ignore
              handle setup "INSERT INTO tx_cross_view_target VALUES(1,0)" |> ignore
              handle setup "INSERT INTO tx_cross_view_link VALUES(1)" |> ignore
              handle setup "INSERT INTO tx_cross_view_tail VALUES(1)" |> ignore
              handle setup "INSERT INTO tx_cross_natural_read VALUES(1)" |> ignore
              handle setup "INSERT INTO tx_cross_natural_next VALUES(1)" |> ignore
              handle setup "CREATE VIEW tx_cross_view AS SELECT t.id,t.n,l.id AS link_id FROM tx_cross_view_target t JOIN tx_cross_view_link l ON t.id=l.id" |> ignore
              let prefix = "WITH c AS (SELECT id FROM tx_cross_view_link) UPDATE c "
              for index, statement in
                  [ 0, "CROSS JOIN tx_cross_view v SET v.n=v.n+1 WHERE c.id=v.link_id AND c.id=1"
                    1, "CROSS JOIN tx_cross_view_link l CROSS JOIN tx_cross_view v "
                       + "SET v.n=v.n+1 WHERE c.id=l.id AND l.id=v.link_id AND c.id=1"
                    2, "STRAIGHT_JOIN tx_cross_view v ON c.id=v.link_id SET v.n=v.n+1 WHERE c.id=1"
                    3, "NATURAL JOIN tx_cross_view v SET v.n=v.n+1 WHERE c.id=1"
                    4, "NATURAL JOIN tx_cross_view v JOIN tx_cross_view_tail x ON x.k=c.id "
                       + "SET v.n=v.n+1 WHERE id=1"
                    5, "NATURAL JOIN tx_cross_natural_read r JOIN tx_cross_view v ON v.id=r.id "
                       + "SET v.n=v.n+1 WHERE c.id=1"
                    6, "NATURAL JOIN tx_cross_natural_read r NATURAL JOIN tx_cross_view v "
                       + "SET v.n=v.n+1 WHERE id=1"
                    7, "NATURAL JOIN tx_cross_natural_read r NATURAL JOIN tx_cross_natural_next s "
                       + "JOIN tx_cross_view v ON v.id=s.id SET v.n=v.n+1 WHERE c.id=1"
                    8, "NATURAL JOIN tx_cross_natural_read r NATURAL JOIN tx_cross_natural_next s "
                       + "NATURAL JOIN tx_cross_view v SET v.n=v.n+1 WHERE id=1"
                    9, "NATURAL JOIN tx_cross_natural_read r NATURAL JOIN tx_cross_view v "
                       + "JOIN tx_cross_view_tail x ON x.k=c.id SET v.n=v.n+1 WHERE id=1"
                    10, "NATURAL JOIN tx_cross_natural_read r NATURAL JOIN tx_cross_natural_next s "
                        + "NATURAL JOIN tx_cross_view v JOIN tx_cross_view_tail x ON x.k=c.id "
                        + "SET v.n=v.n+1 WHERE id=1" ] do
                  let owner, _ = handle (create (2 + index * 2) store) "BEGIN"
                  let owner, changed = handle owner "UPDATE tx_cross_view_target SET n=n+1 WHERE id=1"
                  Expect.equal changed (Affected 1UL) "owner changes the physical row"
                  let waiter, _ = handle (create (3 + index * 2) store) "BEGIN"
                  use started = new Threading.ManualResetEventSlim(false)
                  let waiting =
                      Threading.Tasks.Task.Run(fun () ->
                          started.Set()
                          handle waiter (prefix + statement))
                  Expect.isTrue (started.Wait(TimeSpan.FromSeconds 1.0)) "cross joined view writer starts"
                  let blocked = not (waiting.Wait(TimeSpan.FromMilliseconds 100.0))
                  Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "owner commits"
                  Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "cross joined view writer resumes"
                  let waiter, updated = waiting.Result
                  Expect.isTrue blocked (sprintf "joined view writer %d waits for physical target; result %A" index updated)
                  Expect.equal updated (Affected 1UL) (sprintf "joined view writer %d updates committed row" index)
                  Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "cross joined view writer commits"
                  match handle setup "SELECT n FROM tx_cross_view_target WHERE id=1" |> snd with
                  | ResultSet(_, [ [ Some value ] ]) ->
                      Expect.equal value (string ((index + 1) * 2)) "both increments persist"
                  | result -> failtestf "expected both increments after cross joined view contention, got %A" result
              let ambiguousTail =
                  "WITH c AS (SELECT id FROM tx_cross_view_link) "
                  + "UPDATE c NATURAL JOIN tx_cross_view v JOIN tx_cross_view_link l ON l.id=c.id "
                  + "SET v.n=v.n+1 WHERE id=1"
              match handle setup ambiguousTail |> snd with
              | Err(1052, _) -> ()
              | result -> failtestf "expected the later id source to make the bare filter ambiguous, got %A" result
              let ambiguousNaturalTail =
                  "WITH c AS (SELECT id FROM tx_cross_view_link) "
                  + "UPDATE c NATURAL JOIN tx_cross_natural_read r NATURAL JOIN tx_cross_view v "
                  + "JOIN tx_cross_view_link l ON l.id=c.id SET v.n=v.n+1 WHERE id=1"
              match handle setup ambiguousNaturalTail |> snd with
              | Err(1052, _) -> ()
              | result -> failtestf "expected a later id source to break the three-way merged id, got %A" result
              let mergedColumn =
                  "WITH c AS (SELECT id FROM tx_cross_view_link) "
                  + "UPDATE c NATURAL JOIN tx_cross_view v SET v.n=v.n+1 WHERE id=1"
              Expect.equal (handle setup mergedColumn |> snd) (Affected 1UL)
                  "NATURAL JOIN merges the bare id filter"
              match handle setup "SELECT n FROM tx_cross_view_target WHERE id=1" |> snd with
              | ResultSet(_, [ [ Some "23" ] ]) -> ()
              | result -> failtestf "expected the merged-column update, got %A" result
              Expect.equal (handle setup "UPDATE tx_cross_natural_read SET id=2 WHERE id=1" |> snd)
                  (Affected 1UL) "move the preceding natural source away from the view row"
              for statement in
                  [ "WITH c AS (SELECT id FROM tx_cross_view_link) UPDATE c NATURAL JOIN tx_cross_natural_read r JOIN tx_cross_view v ON v.id=r.id SET v.n=v.n+1 WHERE c.id=1"
                    "WITH c AS (SELECT id FROM tx_cross_view_link) UPDATE c NATURAL JOIN tx_cross_natural_read r NATURAL JOIN tx_cross_view v SET v.n=v.n+1 WHERE id=1" ] do
                  Expect.equal (handle setup statement |> snd) (Affected 0UL)
                      "a mismatched earlier natural key excludes the writable view row"
              match handle setup "SELECT n FROM tx_cross_view_target WHERE id=1" |> snd with
              | ResultSet(_, [ [ Some "23" ] ]) -> ()
              | result -> failtestf "a mismatched natural key changed the view row: %A" result
              Expect.equal (handle setup "UPDATE tx_cross_natural_read SET id=1 WHERE id=2" |> snd)
                  (Affected 1UL) "restore the first natural source"
              Expect.equal (handle setup "UPDATE tx_cross_natural_next SET id=2 WHERE id=1" |> snd)
                  (Affected 1UL) "move the second natural source away from the view row"
              for statement in
                  [ "WITH c AS (SELECT id FROM tx_cross_view_link) UPDATE c NATURAL JOIN tx_cross_natural_read r NATURAL JOIN tx_cross_natural_next s JOIN tx_cross_view v ON v.id=s.id SET v.n=v.n+1 WHERE c.id=1"
                    "WITH c AS (SELECT id FROM tx_cross_view_link) UPDATE c NATURAL JOIN tx_cross_natural_read r NATURAL JOIN tx_cross_natural_next s NATURAL JOIN tx_cross_view v SET v.n=v.n+1 WHERE id=1" ] do
                  Expect.equal (handle setup statement |> snd) (Affected 0UL)
                      "a mismatched key deeper in the natural chain excludes the view row"
              match handle setup "SELECT n FROM tx_cross_view_target WHERE id=1" |> snd with
              | ResultSet(_, [ [ Some "23" ] ]) -> ()
              | result -> failtestf "a mismatched later natural key changed the view row: %A" result
              handle setup "CREATE TABLE tx_cross_natural_extra(id INT PRIMARY KEY,n INT)" |> ignore
              handle setup "INSERT INTO tx_cross_natural_extra VALUES(1,23)" |> ignore
              let laterSharedColumn =
                  "WITH c AS (SELECT id FROM tx_cross_view_link) "
                  + "UPDATE c NATURAL JOIN tx_cross_natural_extra r NATURAL JOIN tx_cross_view v "
                  + "SET v.n=v.n+1 WHERE id=1"
              Expect.equal (handle setup laterSharedColumn |> snd) (Affected 1UL)
                  "view natural keys include a column introduced by a later prefix source"
              Expect.equal (handle setup laterSharedColumn |> snd) (Affected 0UL)
                  "the same natural key stops matching after the view value changes"
              let mismatchedSharedColumn =
                  "WITH c AS (SELECT id,-1 AS n FROM tx_cross_view_link) "
                  + "UPDATE c NATURAL JOIN tx_cross_view v SET v.n=v.n+1 WHERE id=1"
              Expect.equal (handle setup mismatchedSharedColumn |> snd) (Affected 0UL)
                  "all shared NATURAL JOIN columns must match"
              Expect.equal (handle setup "UPDATE tx_cross_view_target SET n=0 WHERE id=1" |> snd)
                  (Affected 1UL) "reset target for duplicate source"
              for first, second in [ 10, 20; 20, 10 ] do
                  let duplicateSource =
                      sprintf
                          "WITH c AS (SELECT 1 id,%d x UNION ALL SELECT 1,%d) UPDATE c STRAIGHT_JOIN tx_cross_view v ON c.id=v.link_id SET v.n=c.x"
                          first second
                  Expect.equal (handle setup duplicateSource |> snd) (Affected 1UL)
                      "a duplicate CTE source updates the view target once"
                  match handle setup "SELECT n FROM tx_cross_view_target WHERE id=1" |> snd with
                  | ResultSet(_, [ [ Some value ] ]) ->
                      Expect.equal value (string first) "first duplicate-source value wins"
                  | result -> failtestf "expected MySQL's first duplicate-source value, got %A" result
              handle setup "CREATE TABLE tx_cross_natural_tail(id INT PRIMARY KEY)" |> ignore
              handle setup "INSERT INTO tx_cross_natural_tail VALUES(1)" |> ignore
              handle setup "UPDATE tx_cross_view_target SET n=0 WHERE id=1" |> ignore
              let owner, _ = handle (create 50 store) "BEGIN"
              let owner, changed = handle owner "UPDATE tx_cross_view_target SET n=n+1 WHERE id=1"
              Expect.equal changed (Affected 1UL) "owner changes the later-natural target row"
              let waiter, _ = handle (create 51 store) "BEGIN"
              let sql =
                  "WITH c AS (SELECT id FROM tx_cross_view_link) "
                  + "UPDATE c NATURAL JOIN tx_cross_view v NATURAL JOIN tx_cross_natural_tail x "
                  + "SET v.n=v.n+1 WHERE id=1"
              use started = new Threading.ManualResetEventSlim(false)
              let waiting = Threading.Tasks.Task.Run(fun () -> started.Set(); handle waiter sql)
              Expect.isTrue (started.Wait(TimeSpan.FromSeconds 1.0)) "later-natural writer starts"
              let blocked = not (waiting.Wait(TimeSpan.FromMilliseconds 100.0))
              Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "later-natural owner commits"
              Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "later-natural writer resumes"
              let waiter, updated = waiting.Result
              Expect.isTrue blocked "later-natural writer waits for the physical target"
              Expect.equal updated (Affected 1UL) "later-natural writer updates the committed row"
              Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "later-natural writer commits"
              match handle setup "SELECT n FROM tx_cross_view_target WHERE id=1" |> snd with
              | ResultSet(_, [ [ Some "2" ] ]) -> ()
              | result -> failtestf "expected both later-natural increments, got %A" result
              let owner, _ = handle (create 52 store) "BEGIN"
              let owner, changed = handle owner "UPDATE tx_cross_view_target SET n=n+1 WHERE id=1"
              Expect.equal changed (Affected 1UL) "owner changes the longer natural-chain target"
              let waiter, _ = handle (create 53 store) "BEGIN"
              let sql =
                  "WITH c AS (SELECT id FROM tx_cross_view_link) "
                  + "UPDATE c NATURAL JOIN tx_cross_natural_read r NATURAL JOIN tx_cross_view v "
                  + "NATURAL JOIN tx_cross_natural_tail x SET v.n=v.n+1 WHERE id=1"
              use started = new Threading.ManualResetEventSlim(false)
              let waiting = Threading.Tasks.Task.Run(fun () -> started.Set(); handle waiter sql)
              Expect.isTrue (started.Wait(TimeSpan.FromSeconds 1.0)) "longer natural-chain writer starts"
              let blocked = not (waiting.Wait(TimeSpan.FromMilliseconds 100.0))
              Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "longer natural-chain owner commits"
              Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "longer natural-chain writer resumes"
              let waiter, updated = waiting.Result
              Expect.isTrue blocked "longer natural-chain writer waits for the physical target"
              Expect.equal updated (Affected 1UL) "longer natural-chain writer updates the committed row"
              Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "longer natural-chain writer commits"
              match handle setup "SELECT n FROM tx_cross_view_target WHERE id=1" |> snd with
              | ResultSet(_, [ [ Some "4" ] ]) -> ()
              | result -> failtestf "expected both longer natural-chain increments, got %A" result
              Expect.equal (handle setup "UPDATE tx_cross_natural_tail SET id=2 WHERE id=1" |> snd)
                  (Affected 1UL) "move the later natural source away"
              Expect.equal (handle setup sql |> snd) (Affected 0UL)
                  "a later mismatched natural key excludes the view row"
              Expect.equal (handle setup "UPDATE tx_cross_natural_tail SET id=1 WHERE id=2" |> snd)
                  (Affected 1UL) "restore the later natural source"
              let ambiguousLaterSource =
                  "WITH c AS (SELECT id FROM tx_cross_view_link) "
                  + "UPDATE c NATURAL JOIN tx_cross_natural_read r NATURAL JOIN tx_cross_view v "
                  + "NATURAL JOIN tx_cross_natural_tail x JOIN tx_cross_view_link l ON l.id=c.id "
                  + "SET v.n=v.n+1 WHERE id=1"
              match handle setup ambiguousLaterSource |> snd with
              | Err(1052, _) -> ()
              | result -> failtestf "expected an ordinary later id to be ambiguous, got %A" result
              let duplicateBeforeNatural =
                  "WITH c AS (SELECT id FROM tx_cross_view_link) "
                  + "UPDATE c NATURAL JOIN tx_cross_view v "
                  + "JOIN tx_cross_view_link l ON l.id=c.id "
                  + "NATURAL JOIN tx_cross_natural_tail t "
                  + "SET v.n=v.n+1 WHERE id=1"
              match handle setup duplicateBeforeNatural |> snd with
              | Err(1052, _) -> ()
              | result -> failtestf "expected a duplicate id before the later natural join to be ambiguous, got %A" result
              let naturalAfterOrdinary =
                  "WITH c AS (SELECT id FROM tx_cross_view_link) "
                  + "UPDATE c NATURAL JOIN tx_cross_view v "
                  + "JOIN tx_cross_view_tail x ON x.k=c.id "
                  + "NATURAL JOIN tx_cross_natural_tail t "
                  + "SET v.n=v.n+1 WHERE id=1"
              Expect.equal (handle setup naturalAfterOrdinary |> snd) (Affected 1UL)
                  "a later natural source still merges id after an ordinary join"
              Expect.equal (handle setup "UPDATE tx_cross_natural_tail SET id=2 WHERE id=1" |> snd)
                  (Affected 1UL) "move the natural source after the ordinary join away"
              Expect.equal (handle setup naturalAfterOrdinary |> snd) (Affected 0UL)
                  "a mismatched later natural key excludes the view row"
              Expect.equal (handle setup "UPDATE tx_cross_natural_tail SET id=1 WHERE id=2" |> snd)
                  (Affected 1UL) "restore the later natural key"
              let owner, _ = handle (create 54 store) "BEGIN"
              let owner, changed = handle owner "UPDATE tx_cross_view_target SET n=n+1 WHERE id=1"
              Expect.equal changed (Affected 1UL) "owner changes the physical view row"
              let waiter, _ = handle (create 55 store) "BEGIN"
              use started = new Threading.ManualResetEventSlim(false)
              let waiting = Threading.Tasks.Task.Run(fun () -> started.Set(); handle waiter naturalAfterOrdinary)
              Expect.isTrue (started.Wait(TimeSpan.FromSeconds 1.0)) "mixed-join writer starts"
              let blocked = not (waiting.Wait(TimeSpan.FromMilliseconds 100.0))
              Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "mixed-join owner commits"
              Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "mixed-join writer resumes"
              let waiter, updated = waiting.Result
              Expect.isTrue blocked "mixed-join writer waits for the physical row"
              Expect.equal updated (Affected 1UL) "mixed-join writer rebases"
              Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "mixed-join writer commits"
              match handle setup "SELECT n FROM tx_cross_view_target WHERE id=1" |> snd with
              | ResultSet(_, [ [ Some "7" ] ]) -> ()
              | result -> failtestf "expected the later-natural update to rebase, got %A" result
              let naturalLeft =
                  "WITH c AS (SELECT id FROM tx_cross_view_link) "
                  + "UPDATE c NATURAL LEFT JOIN tx_cross_view v "
                  + "SET v.n=v.n+1 WHERE id=1"
              Expect.equal (handle setup naturalLeft |> snd) (Affected 1UL)
                  "a CTE-first natural left join updates the matched view row"
              let unmatchedNaturalLeft =
                  "WITH c AS (SELECT 2 AS id) "
                  + "UPDATE c NATURAL LEFT JOIN tx_cross_view v "
                  + "SET v.n=v.n+1 WHERE id=2"
              Expect.equal (handle setup unmatchedNaturalLeft |> snd) (Affected 0UL)
                  "an unmatched natural left source does not update the view"
              let naturalRight =
                  "WITH c AS (SELECT id FROM tx_cross_view_link) "
                  + "UPDATE c NATURAL RIGHT JOIN tx_cross_view v "
                  + "SET v.n=v.n+1 WHERE id=1"
              let verifyNaturalOuterWait ownerId waiterId statement expected =
                  let owner, _ = handle (create ownerId store) "BEGIN"
                  let owner, changed = handle owner "UPDATE tx_cross_view_target SET n=n+1 WHERE id=1"
                  Expect.equal changed (Affected 1UL) "owner changes the outer-joined view row"
                  let waiter, _ = handle (create waiterId store) "BEGIN"
                  use started = new Threading.ManualResetEventSlim(false)
                  let waiting = Threading.Tasks.Task.Run(fun () -> started.Set(); handle waiter statement)
                  Expect.isTrue (started.Wait(TimeSpan.FromSeconds 1.0)) "natural outer writer starts"
                  let blocked = not (waiting.Wait(TimeSpan.FromMilliseconds 100.0))
                  Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "natural outer owner commits"
                  Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "natural outer writer resumes"
                  let waiter, updated = waiting.Result
                  Expect.isTrue blocked "natural outer writer waits for the physical row"
                  Expect.equal updated (Affected 1UL) "natural outer writer rebases"
                  Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "natural outer writer commits"
                  match handle setup "SELECT n FROM tx_cross_view_target WHERE id=1" |> snd with
                  | ResultSet(_, [ [ Some value ] ]) -> Expect.equal value (string expected) "both increments persist"
                  | result -> failtestf "expected both natural outer increments, got %A" result
              verifyNaturalOuterWait 56 57 naturalLeft 10
              verifyNaturalOuterWait 58 59 naturalRight 12
              let unmatchedNaturalRight =
                  "WITH c AS (SELECT 2 AS id) "
                  + "UPDATE c NATURAL RIGHT JOIN tx_cross_view v "
                  + "SET v.n=v.n+1 WHERE id=1"
              Expect.equal (handle setup unmatchedNaturalRight |> snd) (Affected 1UL)
                  "a natural right join can update the preserved view row without a CTE match"
              match handle setup "SELECT n FROM tx_cross_view_target WHERE id=1" |> snd with
              | ResultSet(_, [ [ Some "13" ] ]) -> ()
              | result -> failtestf "expected the unmatched natural right update, got %A" result
              let groupedNaturalLeft =
                  "WITH c AS (SELECT id FROM tx_cross_view_link) "
                  + "UPDATE c JOIN tx_cross_view_tail x ON x.k=c.id "
                  + "NATURAL LEFT JOIN tx_cross_view v SET v.n=v.n+1 WHERE id=1"
              let groupedNaturalRight =
                  "WITH c AS (SELECT id FROM tx_cross_view_link) "
                  + "UPDATE c JOIN tx_cross_view_tail x ON x.k=c.id "
                  + "NATURAL RIGHT JOIN tx_cross_view v SET v.n=v.n+1 WHERE id=1"
              verifyNaturalOuterWait 60 61 groupedNaturalLeft 15
              verifyNaturalOuterWait 62 63 groupedNaturalRight 17
              Expect.equal (handle setup "INSERT INTO tx_cross_view_tail VALUES(2)" |> snd)
                  (Affected 1UL) "add a read source without a matching view row"
              let groupedUnmatchedLeft =
                  "WITH c AS (SELECT 2 AS id) "
                  + "UPDATE c JOIN tx_cross_view_tail x ON x.k=c.id "
                  + "NATURAL LEFT JOIN tx_cross_view v SET v.n=v.n+1 WHERE id=2"
              Expect.equal (handle setup groupedUnmatchedLeft |> snd) (Affected 0UL)
                  "the unmatched grouped left source does not update the view"
              let groupedUnmatchedRight =
                  "WITH c AS (SELECT 2 AS id) "
                  + "UPDATE c JOIN tx_cross_view_tail x ON x.k=c.id "
                  + "NATURAL RIGHT JOIN tx_cross_view v SET v.n=v.n+1 WHERE id=1"
              Expect.equal (handle setup groupedUnmatchedRight |> snd) (Affected 1UL)
                  "the grouped natural right join preserves the writable view row"
              match handle setup "SELECT n FROM tx_cross_view_target WHERE id=1" |> snd with
              | ResultSet(_, [ [ Some "18" ] ]) -> ()
              | result -> failtestf "expected the unmatched grouped natural right update, got %A" result
              let leftOuterPrefix =
                  "WITH c AS (SELECT id FROM tx_cross_view_link) "
                  + "UPDATE c LEFT JOIN tx_cross_view_tail x ON x.k=c.id "
                  + "NATURAL LEFT JOIN tx_cross_view v SET v.n=v.n+1 WHERE id=1"
              let rightOuterPrefix =
                  "WITH c AS (SELECT id FROM tx_cross_view_link) "
                  + "UPDATE c LEFT JOIN tx_cross_view_tail x ON x.k=c.id "
                  + "NATURAL RIGHT JOIN tx_cross_view v SET v.n=v.n+1 WHERE id=1"
              verifyNaturalOuterWait 64 65 leftOuterPrefix 20
              verifyNaturalOuterWait 66 67 rightOuterPrefix 22
              Expect.equal
                  (handle setup "WITH c AS (SELECT 3 AS id) UPDATE c LEFT JOIN tx_cross_view_tail x ON x.k=c.id NATURAL LEFT JOIN tx_cross_view v SET v.n=v.n+1 WHERE id=3" |> snd)
                  (Affected 0UL) "an unmatched left prefix does not update the view"
              Expect.equal
                  (handle setup "WITH c AS (SELECT 3 AS id) UPDATE c LEFT JOIN tx_cross_view_tail x ON x.k=c.id NATURAL RIGHT JOIN tx_cross_view v SET v.n=v.n+1 WHERE id=1" |> snd)
                  (Affected 1UL) "the final right join preserves the view after an unmatched prefix"
              match handle setup "SELECT n FROM tx_cross_view_target WHERE id=1" |> snd with
              | ResultSet(_, [ [ Some "23" ] ]) -> ()
              | result -> failtestf "expected the outer-prefix view update, got %A" result
              handle setup "CREATE TABLE tx_cross_nullable_tail(k INT PRIMARY KEY,link_id INT)" |> ignore
              handle setup "INSERT INTO tx_cross_nullable_tail VALUES(1,1)" |> ignore
              let nullableLeft =
                  "WITH c AS (SELECT id FROM tx_cross_view_link) "
                  + "UPDATE c LEFT JOIN tx_cross_nullable_tail x ON x.k=c.id "
                  + "NATURAL LEFT JOIN tx_cross_view v SET v.n=v.n+1 WHERE id=1"
              let nullableRight =
                  "WITH c AS (SELECT id FROM tx_cross_view_link) "
                  + "UPDATE c LEFT JOIN tx_cross_nullable_tail x ON x.k=c.id "
                  + "NATURAL RIGHT JOIN tx_cross_view v SET v.n=v.n+1 WHERE id=1"
              verifyNaturalOuterWait 68 69 nullableLeft 25
              verifyNaturalOuterWait 70 71 nullableRight 27
              Expect.equal (handle setup "DELETE FROM tx_cross_nullable_tail WHERE k=1" |> snd)
                  (Affected 1UL) "remove the nullable read-side match"
              Expect.equal (handle setup nullableLeft |> snd) (Affected 0UL)
                  "a missing nullable shared key excludes the view from a left join"
              Expect.equal (handle setup nullableRight |> snd) (Affected 1UL)
                  "the final right join preserves the view without the nullable read side"
              match handle setup "SELECT n FROM tx_cross_view_target WHERE id=1" |> snd with
              | ResultSet(_, [ [ Some "28" ] ]) -> ()
              | result -> failtestf "expected the nullable-prefix view update, got %A" result
              let earlierRightLeft =
                  "WITH c AS (SELECT id FROM tx_cross_view_link) "
                  + "UPDATE c RIGHT JOIN tx_cross_view_tail x ON x.k=c.id "
                  + "NATURAL LEFT JOIN tx_cross_view v SET v.n=v.n+1 WHERE id=1"
              let earlierRightRight =
                  "WITH c AS (SELECT id FROM tx_cross_view_link) "
                  + "UPDATE c RIGHT JOIN tx_cross_view_tail x ON x.k=c.id "
                  + "NATURAL RIGHT JOIN tx_cross_view v SET v.n=v.n+1 WHERE id=1"
              verifyNaturalOuterWait 72 73 earlierRightLeft 30
              verifyNaturalOuterWait 74 75 earlierRightRight 32
              Expect.equal
                  (handle setup "WITH c AS (SELECT 3 AS id) UPDATE c RIGHT JOIN tx_cross_view_tail x ON x.k=c.id NATURAL LEFT JOIN tx_cross_view v SET v.n=v.n+1 WHERE id=1" |> snd)
                  (Affected 0UL) "a right-join prefix without a CTE match does not reach the view"
              Expect.equal
                  (handle setup "WITH c AS (SELECT 3 AS id) UPDATE c RIGHT JOIN tx_cross_view_tail x ON x.k=c.id NATURAL RIGHT JOIN tx_cross_view v SET v.n=v.n+1 WHERE id=1" |> snd)
                  (Affected 1UL) "the final right join preserves the view after an unmatched right prefix"
              match handle setup "SELECT n FROM tx_cross_view_target WHERE id=1" |> snd with
              | ResultSet(_, [ [ Some "33" ] ]) -> ()
              | result -> failtestf "expected the right-prefix view update, got %A" result
              handle setup "CREATE TABLE tx_cross_mixed_tail(k INT PRIMARY KEY,link_id INT)" |> ignore
              handle setup "INSERT INTO tx_cross_mixed_tail VALUES(1,1),(2,2)" |> ignore
              let mixedOuterPrefix =
                  "WITH c AS (SELECT id FROM tx_cross_view_link) "
                  + "UPDATE c LEFT JOIN tx_cross_view_tail x ON x.k=c.id "
                  + "RIGHT JOIN tx_cross_mixed_tail y ON y.k=c.id "
              let mixedLeft = mixedOuterPrefix + "NATURAL LEFT JOIN tx_cross_view v SET v.n=v.n+1 WHERE id=1"
              let mixedRight = mixedOuterPrefix + "NATURAL RIGHT JOIN tx_cross_view v SET v.n=v.n+1 WHERE id=1"
              verifyNaturalOuterWait 76 77 mixedLeft 35
              verifyNaturalOuterWait 78 79 mixedRight 37
              Expect.equal (handle setup "DELETE FROM tx_cross_mixed_tail WHERE k=1" |> snd)
                  (Affected 1UL) "remove the matching row from the final read source"
              Expect.equal (handle setup mixedLeft |> snd) (Affected 0UL)
                  "the mixed prefix no longer reaches the view from the left"
              Expect.equal (handle setup mixedRight |> snd) (Affected 1UL)
                  "the final right join preserves the view after the mixed prefix misses"
              match handle setup "SELECT n FROM tx_cross_view_target WHERE id=1" |> snd with
              | ResultSet(_, [ [ Some "38" ] ]) -> ()
              | result -> failtestf "expected the mixed outer-prefix view update, got %A" result
              handle setup "CREATE TABLE tx_cross_using_tail(id INT PRIMARY KEY,tag INT)" |> ignore
              handle setup "INSERT INTO tx_cross_using_tail VALUES(1,0),(2,0)" |> ignore
              for prefix, ownerId, waiterId, expected in
                  [ "JOIN", 80, 81, 40
                    "LEFT JOIN", 82, 83, 42
                    "RIGHT JOIN", 84, 85, 44 ] do
                  let usingPrefix =
                      "WITH c AS (SELECT id FROM tx_cross_view_link) "
                      + $"UPDATE c {prefix} tx_cross_using_tail x USING(id) "
                      + "NATURAL LEFT JOIN tx_cross_view v SET v.n=v.n+1 WHERE id=1"
                  verifyNaturalOuterWait ownerId waiterId usingPrefix expected
              Expect.equal
                  (handle setup "WITH c AS (SELECT 3 AS id) UPDATE c LEFT JOIN tx_cross_using_tail x USING(id) NATURAL LEFT JOIN tx_cross_view v SET v.n=v.n+1 WHERE id=3" |> snd)
                  (Affected 0UL) "an unmatched USING prefix does not update the view on the left"
              Expect.equal
                  (handle setup "WITH c AS (SELECT 3 AS id) UPDATE c LEFT JOIN tx_cross_using_tail x USING(id) NATURAL RIGHT JOIN tx_cross_view v SET v.n=v.n+1 WHERE id=1" |> snd)
                  (Affected 1UL) "the final right join preserves the view after an unmatched USING prefix"
              match handle setup "SELECT n FROM tx_cross_view_target WHERE id=1" |> snd with
              | ResultSet(_, [ [ Some "45" ] ]) -> ()
              | result -> failtestf "expected the USING-prefix view update, got %A" result
              let updateReadSide =
                  "WITH c AS (SELECT 2 AS id) UPDATE c JOIN tx_cross_using_tail x USING(id) "
                  + "NATURAL LEFT JOIN tx_cross_view v SET x.tag=x.tag+1,v.n=v.n+1 WHERE id=2"
              Expect.equal (handle setup updateReadSide |> snd) (Affected 1UL)
                  "the preserved read side remains writable when the view has no match"
              match handle setup "SELECT tag FROM tx_cross_using_tail WHERE id=2" |> snd with
              | ResultSet(_, [ [ Some "1" ] ]) -> ()
              | result -> failtestf "expected the read-side update without a view match, got %A" result
              handle setup "CREATE TABLE tx_cross_using_next(id INT PRIMARY KEY,flag INT)" |> ignore
              handle setup "INSERT INTO tx_cross_using_next VALUES(1,0),(2,0)" |> ignore
              let usingChain =
                  "WITH c AS (SELECT id FROM tx_cross_view_link) UPDATE c "
                  + "LEFT JOIN tx_cross_using_tail x USING(id) "
                  + "RIGHT JOIN tx_cross_using_next y USING(id) "
              let chainLeft = usingChain + "NATURAL LEFT JOIN tx_cross_view v SET v.n=v.n+1 WHERE id=1"
              let chainRight = usingChain + "NATURAL RIGHT JOIN tx_cross_view v SET v.n=v.n+1 WHERE id=1"
              verifyNaturalOuterWait 86 87 chainLeft 47
              verifyNaturalOuterWait 88 89 chainRight 49
              Expect.equal (handle setup "DELETE FROM tx_cross_using_next WHERE id=1" |> snd)
                  (Affected 1UL) "remove the matching row after the second USING edge"
              Expect.equal (handle setup chainLeft |> snd) (Affected 0UL)
                  "the final left edge cannot reach the view after the USING chain misses"
              Expect.equal (handle setup chainRight |> snd) (Affected 1UL)
                  "the final right edge preserves the view after the USING chain misses"
              Expect.equal
                  (handle setup (usingChain + "NATURAL LEFT JOIN tx_cross_view v SET y.flag=y.flag+1,v.n=v.n+1 WHERE id=2") |> snd)
                  (Affected 1UL) "the preserved right-side USING key selects a physical read target"
              match handle setup "SELECT flag FROM tx_cross_using_next WHERE id=2" |> snd with
              | ResultSet(_, [ [ Some "1" ] ]) -> ()
              | result -> failtestf "expected the preserved USING source to update, got %A" result
              match handle setup "SELECT n FROM tx_cross_view_target WHERE id=1" |> snd with
              | ResultSet(_, [ [ Some "50" ] ]) -> ()
              | result -> failtestf "expected the unmatched USING chain to preserve the view once, got %A" result
              for direction in [ "LEFT"; "RIGHT" ] do
                  let duplicateGroup =
                      "WITH c AS (SELECT id FROM tx_cross_view_link) "
                      + "UPDATE c JOIN tx_cross_view_link l ON l.id=c.id "
                      + $"NATURAL {direction} JOIN tx_cross_view v SET v.n=v.n+1 WHERE id=1"
                  match handle setup duplicateGroup |> snd with
                  | Err(1052, _) -> ()
                  | result -> failtestf "expected ambiguous id in the grouped natural %s join, got %A" direction result

          testCase "two joined views with bare targets rebase after independent row holders"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let setup = create 1 store
              handle setup "CREATE TABLE natural_view_a(id INT PRIMARY KEY,n INT)" |> ignore
              handle setup "CREATE TABLE natural_view_b(id INT PRIMARY KEY,bonus INT)" |> ignore
              handle setup "CREATE TABLE natural_view_link(id INT PRIMARY KEY)" |> ignore
              handle setup "INSERT INTO natural_view_a VALUES(1,0)" |> ignore
              handle setup "INSERT INTO natural_view_b VALUES(1,0)" |> ignore
              handle setup "INSERT INTO natural_view_link VALUES(1)" |> ignore
              handle setup "CREATE VIEW natural_view_va AS SELECT a.id,a.n,l.id AS link_id FROM natural_view_a a JOIN natural_view_link l ON l.id=a.id" |> ignore
              handle setup "CREATE VIEW natural_view_vb AS SELECT b.id,b.bonus,l.id AS link_id FROM natural_view_b b JOIN natural_view_link l ON l.id=b.id" |> ignore
              let cases =
                  [ "UPDATE natural_view_va va NATURAL JOIN natural_view_vb vb "
                    + "SET n=n+1,bonus=bonus+1 WHERE id=1"
                    "WITH c AS (SELECT id FROM natural_view_link) UPDATE c "
                    + "JOIN natural_view_va va ON va.link_id=c.id "
                    + "JOIN natural_view_vb vb ON vb.link_id=c.id "
                    + "SET n=n+1,bonus=bonus+1 WHERE c.id=1"
                    "UPDATE natural_view_va va "
                    + "JOIN LATERAL (SELECT va.link_id AS next_id) q ON TRUE "
                    + "JOIN natural_view_vb vb ON vb.link_id=q.next_id "
                    + "SET n=n+1,bonus=bonus+1 WHERE va.id=1"
                    "UPDATE natural_view_va va "
                    + "JOIN JSON_TABLE(JSON_ARRAY(va.link_id),'$[*]' COLUMNS(next_id INT PATH '$')) j ON TRUE "
                    + "JOIN natural_view_vb vb ON vb.link_id=j.next_id "
                    + "SET n=n+1,bonus=bonus+1 WHERE va.id=1"
                    "WITH c AS (SELECT id FROM natural_view_link) UPDATE c "
                    + "NATURAL JOIN natural_view_va va NATURAL JOIN natural_view_vb vb "
                    + "SET va.n=va.n+1,vb.bonus=vb.bonus+1 WHERE c.id=1"
                    "WITH RECURSIVE c(id) AS (SELECT 1 UNION ALL SELECT id+1 FROM c WHERE id<3) "
                    + "UPDATE c NATURAL JOIN natural_view_va va NATURAL JOIN natural_view_vb vb "
                    + "SET va.n=va.n+1,vb.bonus=vb.bonus+1 WHERE c.id=1" ]
              for index, sql in List.indexed cases do
                  let ownerA, _ = handle (create (2 + 3 * index) store) "BEGIN"
                  let ownerA, _ = handle ownerA "UPDATE natural_view_a SET n=n+10 WHERE id=1"
                  let ownerB, _ = handle (create (3 + 3 * index) store) "BEGIN"
                  let ownerB, _ = handle ownerB "UPDATE natural_view_b SET bonus=bonus+10 WHERE id=1"
                  let waiter, _ = handle (create (4 + 3 * index) store) "BEGIN"
                  use started = new Threading.ManualResetEventSlim(false)
                  let waiting = Threading.Tasks.Task.Run(fun () -> started.Set(); handle waiter sql)
                  Expect.isTrue (started.Wait(TimeSpan.FromSeconds 1.0)) "two-view writer starts"
                  Expect.isFalse (waiting.Wait(TimeSpan.FromMilliseconds 100.0)) "writer waits for first holder"
                  Expect.equal (handle ownerA "COMMIT" |> snd) (Affected 0UL) "first holder commits"
                  Expect.isFalse (waiting.Wait(TimeSpan.FromMilliseconds 100.0)) "writer waits for second holder"
                  Expect.equal (handle ownerB "COMMIT" |> snd) (Affected 0UL) "second holder commits"
                  Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "two-view writer resumes"
                  let waiter, changed = waiting.Result
                  Expect.equal changed (Affected 2UL) "both physical targets change"
                  Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "two-view writer commits"
                  let value = string ((index + 1) * 11)
                  match handle setup "SELECT (SELECT n FROM natural_view_a),(SELECT bonus FROM natural_view_b)" |> snd with
                  | ResultSet(_, [ [ Some first; Some second ] ]) when first = value && second = value -> ()
                  | result -> failtestf "expected both rebased increments for case %d, got %A" index result

          testCase "CTE-joined update with an unqualified target waits and rebases"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let setup = create 1 store
              handle setup "CREATE TABLE tx_cte_bare_target (id INT PRIMARY KEY, n INT)" |> ignore
              handle setup "INSERT INTO tx_cte_bare_target VALUES (1, 0)" |> ignore
              let owner, _ = handle (create 2 store) "BEGIN"
              let owner, changed = handle owner "UPDATE tx_cte_bare_target SET n=n+1 WHERE id=1"
              Expect.equal changed (Affected 1UL) "the owner changes the target row"
              let waiter, _ = handle (create 3 store) "BEGIN"
              let sql =
                  "WITH c AS (SELECT 1 AS id) "
                  + "UPDATE tx_cte_bare_target t JOIN c ON c.id=t.id SET n=n+1 WHERE t.id=1"
              use started = new Threading.ManualResetEventSlim(false)
              let waiting =
                  Threading.Tasks.Task.Run(fun () ->
                      started.Set()
                      handle waiter sql)
              Expect.isTrue (started.Wait(TimeSpan.FromSeconds 1.0)) "the CTE writer starts"
              let blocked = not (waiting.Wait(TimeSpan.FromMilliseconds 100.0))
              Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "the owner commits"
              Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "the CTE writer resumes"
              let waiter, updated = waiting.Result
              Expect.isTrue blocked "the CTE writer waits for its physical target"
              Expect.equal updated (Affected 1UL) "the CTE writer updates the committed row"
              Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "the CTE writer commits"
              match handle setup "SELECT n FROM tx_cte_bare_target WHERE id=1" |> snd with
              | ResultSet(_, [ [ Some "2" ] ]) -> ()
              | result -> failtestf "expected both increments after CTE write contention, got %A" result
              match handle setup "WITH c AS (SELECT 1 AS id,9 AS n) UPDATE tx_cte_bare_target t JOIN c ON c.id=t.id SET n=n+1 WHERE t.id=1" |> snd with
              | Err(1052, _) -> ()
              | result -> failtestf "expected the CTE's second n column to make the assignment ambiguous, got %A" result

          testCase "CTE-joined delete waits for its physical target"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let setup = create 1 store
              handle setup "CREATE TABLE tx_cte_delete (id INT PRIMARY KEY, n INT)" |> ignore
              handle setup "INSERT INTO tx_cte_delete VALUES (1, 0)" |> ignore
              let owner, _ = handle (create 2 store) "BEGIN"
              let owner, changed = handle owner "UPDATE tx_cte_delete SET n=n+1 WHERE id=1"
              Expect.equal changed (Affected 1UL) "the owner changes the target row"
              let waiter, _ = handle (create 3 store) "BEGIN"
              let sql =
                  "WITH c AS (SELECT 1 AS id) "
                  + "DELETE t FROM tx_cte_delete t JOIN c ON c.id=t.id WHERE t.id=1"
              use started = new Threading.ManualResetEventSlim(false)
              let waiting =
                  Threading.Tasks.Task.Run(fun () ->
                      started.Set()
                      handle waiter sql)
              Expect.isTrue (started.Wait(TimeSpan.FromSeconds 1.0)) "the CTE delete starts"
              let blocked = not (waiting.Wait(TimeSpan.FromMilliseconds 100.0))
              Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "the owner commits"
              Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "the CTE delete resumes"
              let waiter, deleted = waiting.Result
              Expect.isTrue blocked "the CTE delete waits for its physical target"
              Expect.equal deleted (Affected 1UL) "the CTE delete removes the committed row"
              Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "the CTE delete commits"
              match handle setup "SELECT id FROM tx_cte_delete" |> snd with
              | ResultSet(_, []) -> ()
              | result -> failtestf "expected no row after CTE delete contention, got %A" result

          testCase "derived joined update with an unqualified target waits and rebases"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let setup = create 1 store
              handle setup "CREATE TABLE tx_derived_bare_target (id INT PRIMARY KEY, n INT)" |> ignore
              handle setup "INSERT INTO tx_derived_bare_target VALUES (1, 0)" |> ignore
              let owner, _ = handle (create 2 store) "BEGIN"
              let owner, changed = handle owner "UPDATE tx_derived_bare_target SET n=n+1 WHERE id=1"
              Expect.equal changed (Affected 1UL) "the owner changes the target row"
              let waiter, _ = handle (create 3 store) "BEGIN"
              let sql =
                  "UPDATE tx_derived_bare_target t JOIN (SELECT 1 AS id) d ON d.id=t.id "
                  + "SET n=n+1 WHERE t.id=1"
              use started = new Threading.ManualResetEventSlim(false)
              let waiting =
                  Threading.Tasks.Task.Run(fun () ->
                      started.Set()
                      handle waiter sql)
              Expect.isTrue (started.Wait(TimeSpan.FromSeconds 1.0)) "the derived writer starts"
              let blocked = not (waiting.Wait(TimeSpan.FromMilliseconds 100.0))
              Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "the owner commits"
              Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "the derived writer resumes"
              let waiter, updated = waiting.Result
              Expect.isTrue blocked "the derived writer waits for its physical target"
              Expect.equal updated (Affected 1UL) "the derived writer updates the committed row"
              Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "the derived writer commits"
              match handle setup "SELECT n FROM tx_derived_bare_target WHERE id=1" |> snd with
              | ResultSet(_, [ [ Some "2" ] ]) -> ()
              | result -> failtestf "expected both increments after derived write contention, got %A" result
              match handle setup "UPDATE tx_derived_bare_target t JOIN (SELECT 1 AS id,9 AS n) d ON d.id=t.id SET n=n+1 WHERE t.id=1" |> snd with
              | Err(1052, _) -> ()
              | result -> failtestf "expected the derived n column to make the assignment ambiguous, got %A" result

          testCase "write targets inside a join group wait and rebase"
          <| fun _ ->
              for statement, expectedRows in
                  [ "UPDATE tx_group_a a JOIN (tx_group_b b JOIN tx_group_c c ON b.id=c.id) ON a.id=b.id SET b.n=b.n+1 WHERE a.id=1",
                    [ [ Some "1"; Some "2" ] ]
                    "UPDATE tx_group_a a JOIN (tx_group_b b JOIN tx_group_c c ON b.id=c.id) ON a.id=b.id SET n=n+1 WHERE a.id=1",
                    [ [ Some "1"; Some "2" ] ]
                    "DELETE b FROM tx_group_a a JOIN (tx_group_b b JOIN tx_group_c c ON b.id=c.id) ON a.id=b.id WHERE a.id=1",
                    [] ] do
                  let store = Fsdb.Storage.create ()
                  let setup = create 1 store
                  handle setup "CREATE TABLE tx_group_a (id INT PRIMARY KEY, flag INT)" |> ignore
                  handle setup "CREATE TABLE tx_group_b (id INT PRIMARY KEY, n INT)" |> ignore
                  handle setup "CREATE TABLE tx_group_c (id INT PRIMARY KEY)" |> ignore
                  handle setup "INSERT INTO tx_group_a VALUES (1,0)" |> ignore
                  handle setup "INSERT INTO tx_group_b VALUES (1,0)" |> ignore
                  handle setup "INSERT INTO tx_group_c VALUES (1)" |> ignore

                  let owner, _ = handle (create 2 store) "BEGIN"
                  let owner, changed = handle owner "UPDATE tx_group_b SET n=n+1 WHERE id=1"
                  Expect.equal changed (Affected 1UL) "the owner changes the grouped target"
                  let waiter, _ = handle (create 3 store) "BEGIN"
                  use started = new Threading.ManualResetEventSlim(false)
                  let waiting =
                      Threading.Tasks.Task.Run(fun () ->
                          started.Set()
                          handle waiter statement)

                  Expect.isTrue (started.Wait(TimeSpan.FromSeconds 1.0)) "the grouped writer starts"
                  let blocked = not (waiting.Wait(TimeSpan.FromMilliseconds 100.0))
                  Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "the owner commits"
                  Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "the grouped writer resumes"
                  let waiter, affected = waiting.Result
                  Expect.isTrue blocked "the grouped writer waits for its physical target"
                  Expect.equal affected (Affected 1UL) "the grouped writer changes one row"
                  Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "the grouped writer commits"

                  match handle setup "SELECT id,n FROM tx_group_b" |> snd with
                  | ResultSet(_, rows) -> Expect.equal rows expectedRows "the committed grouped target agrees with MySQL"
                  | result -> failtestf "expected grouped target rows, got %A" result

          testCase "joined DELETE through a nested view waits and rechecks visibility"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let setup = create 1 store
              for sql in
                  [ "CREATE TABLE tx_joined_view_base(id INT PRIMARY KEY,n INT)"
                    "CREATE TABLE tx_joined_view_lookup(id INT PRIMARY KEY)"
                    "INSERT INTO tx_joined_view_base VALUES(1,10)"
                    "INSERT INTO tx_joined_view_lookup VALUES(1)"
                    "CREATE VIEW tx_joined_view_inner AS SELECT id AS k,n FROM tx_joined_view_base WHERE n>0"
                    "CREATE VIEW tx_joined_view_outer AS SELECT k,n FROM tx_joined_view_inner" ] do
                  Expect.equal (handle setup sql |> snd |> errorInfo) None sql

              let owner, _ = handle (create 2 store) "BEGIN"
              let owner, changed = handle owner "UPDATE tx_joined_view_base SET n=-1 WHERE id=1"
              Expect.equal changed (Affected 1UL) "the owner changes the view predicate"
              let waiter, _ = handle (create 3 store) "BEGIN"
              use started = new Threading.ManualResetEventSlim(false)
              let waiting =
                  Threading.Tasks.Task.Run(fun () ->
                      started.Set()
                      handle waiter "DELETE v FROM tx_joined_view_lookup l JOIN tx_joined_view_outer v ON l.id=v.k WHERE l.id=1")

              Expect.isTrue (started.Wait(TimeSpan.FromSeconds 1.0)) "the delete starts"
              let blocked = not (waiting.Wait(TimeSpan.FromMilliseconds 100.0))
              Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "the owner commits"
              Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "the delete resumes"
              let waiter, deleted = waiting.GetAwaiter().GetResult()
              Expect.isTrue blocked "the delete waits for the physical owner"
              Expect.equal deleted (Affected 0UL) "the row is now hidden by the inner view"
              Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "the delete transaction commits"
              match handle setup "SELECT id,n FROM tx_joined_view_base" |> snd with
              | ResultSet(_, [ [ Some "1"; Some "-1" ] ]) -> ()
              | result -> failtestf "expected the committed row to remain, got %A" result

          testCase "joined DELETE through a view claims the bound primary key"
          <| fun _ ->
              let cases =
                  [ "v.renamed=1", "INSERT INTO tx_view_key VALUES(3,30)", [ [ Some "2"; Some "21" ] ]
                    "l.id=1", "UPDATE tx_view_key SET id=3 WHERE id=2", [] ]

              for predicate, publishKey, remaining in cases do
                  let store = Fsdb.Storage.create ()
                  let setup = create 1 store
                  for sql in
                      [ "CREATE TABLE tx_view_key(id INT PRIMARY KEY,n INT)"
                        "CREATE TABLE tx_view_lookup(id INT PRIMARY KEY)"
                        "INSERT INTO tx_view_key VALUES(1,10),(2,20)"
                        "INSERT INTO tx_view_lookup VALUES(1),(2),(3)"
                        "CREATE VIEW tx_view_key_inner AS SELECT id AS k,n FROM tx_view_key WHERE n>0"
                        "CREATE VIEW tx_view_key_outer AS SELECT k AS renamed,n FROM tx_view_key_inner" ] do
                      Expect.isNone (handle setup sql |> snd |> errorInfo) sql

                  let delete predicate = $"DELETE v FROM tx_view_lookup l JOIN tx_view_key_outer v ON l.id=v.renamed WHERE {predicate}"
                  let owner, _ = handle (create 2 store) "BEGIN"
                  let owner, changed = handle owner "UPDATE tx_view_key SET n=21 WHERE id=2"
                  Expect.equal changed (Affected 1UL) "the owner holds the disjoint row"
                  let waiter, _ = handle (create 3 store) "BEGIN"
                  let waiting = Threading.Tasks.Task.Run(fun () -> handle waiter (delete predicate))
                  let completedWhileOwned = waiting.Wait(TimeSpan.FromMilliseconds 500.0)
                  Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "the disjoint writer commits"
                  Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "the joined delete finishes"
                  let waiter, deleted = waiting.GetAwaiter().GetResult()
                  Expect.isTrue completedWhileOwned $"the delete avoids locking row 2 with {predicate}"
                  Expect.equal deleted (Affected 1UL) "the delete affects row 1"
                  Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "the delete commits"

                  let owner, _ = handle (create 4 store) "BEGIN"
                  let owner, changed = handle owner publishKey
                  Expect.equal changed (Affected 1UL) "the owner makes a matching key pending"
                  let waiter, _ = handle (create 5 store) "BEGIN"
                  use started = new Threading.ManualResetEventSlim(false)
                  let waiting =
                      Threading.Tasks.Task.Run(fun () ->
                          started.Set()
                          handle waiter (delete "l.id=3"))
                  Expect.isTrue (started.Wait(TimeSpan.FromSeconds 1.0)) "the delete starts"
                  let blocked = not (waiting.Wait(TimeSpan.FromMilliseconds 100.0))
                  Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "the key writer commits"
                  Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "the delete resumes"
                  let waiter, deleted = waiting.GetAwaiter().GetResult()
                  Expect.isTrue blocked "the delete waits for the pending key"
                  Expect.equal deleted (Affected 1UL) "the delete rechecks and removes the new row"
                  Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "the second delete commits"
                  match handle setup "SELECT id,n FROM tx_view_key" |> snd with
                  | ResultSet(_, rows) -> Expect.equal rows remaining "only unmatched rows remain"
                  | result -> failtestf "expected remaining base rows, got %A" result

          testCase "joined single-target delete waits for an updated target row"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let setup = create 1 store
              handle setup "CREATE TABLE tx_join_delete (id INT PRIMARY KEY, n INT)" |> ignore
              handle setup "CREATE TABLE tx_join_delete_lookup (id INT PRIMARY KEY)" |> ignore
              handle setup "INSERT INTO tx_join_delete VALUES (1, 0)" |> ignore
              handle setup "INSERT INTO tx_join_delete_lookup VALUES (1)" |> ignore
              let owner, _ = handle (create 2 store) "BEGIN"
              let owner, ownerUpdate = handle owner "UPDATE tx_join_delete SET n=n+1 WHERE id=1"
              Expect.equal ownerUpdate (Affected 1UL) "the owner changes the target row"
              let waiter, _ = handle (create 3 store) "BEGIN"
              let sql = "DELETE t FROM tx_join_delete t JOIN tx_join_delete_lookup l ON l.id=t.id WHERE t.id=1"
              use started = new Threading.ManualResetEventSlim(false)
              let waiting =
                  Threading.Tasks.Task.Run(fun () ->
                      started.Set()
                      handle waiter sql)
              Expect.isTrue (started.Wait(TimeSpan.FromSeconds 1.0)) "the delete starts"
              let blocked = not (waiting.Wait(TimeSpan.FromMilliseconds 100.0))
              Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "the owner commits"
              Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "the delete resumes"
              let waiter, deleted = waiting.Result
              Expect.isTrue blocked "the delete waits for the target row"
              Expect.equal deleted (Affected 1UL) "the joined delete removes the updated row"
              Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "the joined delete commits"
              match handle setup "SELECT id FROM tx_join_delete" |> snd with
              | ResultSet(_, []) -> ()
              | result -> failtestf "expected the target row to be deleted, got %A" result

              handle setup "INSERT INTO tx_join_delete VALUES (1, 0)" |> ignore
              let owner, _ = handle (create 4 store) "BEGIN"
              let owner, ownerUpdate = handle owner "UPDATE tx_join_delete SET n=n+1 WHERE id=1"
              Expect.equal ownerUpdate (Affected 1UL) "the owner changes the reinserted row"
              let autocommitWriter = create 5 store
              let usingSql =
                  "DELETE FROM tx_join_delete USING tx_join_delete JOIN tx_join_delete_lookup l ON l.id=tx_join_delete.id WHERE tx_join_delete.id=1"
              use autocommitStarted = new Threading.ManualResetEventSlim(false)
              let autocommitDelete =
                  Threading.Tasks.Task.Run(fun () ->
                      autocommitStarted.Set()
                      handle autocommitWriter usingSql |> snd)
              Expect.isTrue (autocommitStarted.Wait(TimeSpan.FromSeconds 1.0)) "autocommit delete starts"
              let autocommitBlocked = not (autocommitDelete.Wait(TimeSpan.FromMilliseconds 100.0))
              Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "the second owner commits"
              Expect.isTrue (autocommitDelete.Wait(TimeSpan.FromSeconds 5.0)) "autocommit delete resumes"
              Expect.isTrue autocommitBlocked "autocommit USING delete waits for the owner"
              Expect.equal autocommitDelete.Result (Affected 1UL) "autocommit USING delete removes the row"
              match handle setup "SELECT id FROM tx_join_delete" |> snd with
              | ResultSet(_, []) -> ()
              | result -> failtestf "expected the autocommit delete to remove the row, got %A" result

          testCase "multi-target joined update rebases both target tables"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let setup = create 1 store
              handle setup "CREATE TABLE tx_multi_a (id INT PRIMARY KEY, n INT)" |> ignore
              handle setup "CREATE TABLE tx_multi_b (id INT PRIMARY KEY, n INT)" |> ignore
              handle setup "INSERT INTO tx_multi_a VALUES (1, 0)" |> ignore
              handle setup "INSERT INTO tx_multi_b VALUES (1, 0)" |> ignore
              let owner, _ = handle (create 2 store) "BEGIN"
              let owner, ownerUpdate = handle owner "UPDATE tx_multi_a SET n=n+1 WHERE id=1"
              Expect.equal ownerUpdate (Affected 1UL) "the owner changes the first target"
              let waiter, _ = handle (create 3 store) "BEGIN"
              let sql =
                  "UPDATE tx_multi_a a JOIN tx_multi_b b ON b.id=a.id SET a.n=a.n+1,b.n=b.n+1 WHERE a.id=1"
              use started = new Threading.ManualResetEventSlim(false)
              let waiting =
                  Threading.Tasks.Task.Run(fun () ->
                      started.Set()
                      handle waiter sql)
              Expect.isTrue (started.Wait(TimeSpan.FromSeconds 1.0)) "multi-target update starts"
              let blocked = not (waiting.Wait(TimeSpan.FromMilliseconds 100.0))
              Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "the owner commits"
              Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "multi-target update resumes"
              let waiter, updated = waiting.Result
              Expect.isTrue blocked "multi-target update waits for the first target"
              Expect.equal updated (Affected 2UL) "both tables are updated"
              Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "multi-target update commits"
              match handle setup "SELECT n FROM tx_multi_a" |> snd with
              | ResultSet(_, [ [ Some "2" ] ]) -> ()
              | result -> failtestf "expected first target to include both updates, got %A" result
              match handle setup "SELECT n FROM tx_multi_b" |> snd with
              | ResultSet(_, [ [ Some "1" ] ]) -> ()
              | result -> failtestf "expected second target to be updated once, got %A" result

              let owner, _ = handle (create 4 store) "BEGIN"
              let owner, ownerUpdate = handle owner "UPDATE tx_multi_a SET n=n+1 WHERE id=1"
              Expect.equal ownerUpdate (Affected 1UL) "the owner changes the physical target"
              let waiter, _ = handle (create 5 store) "BEGIN"
              let derivedSql =
                  "UPDATE tx_multi_a a JOIN (SELECT id FROM tx_multi_b) d ON d.id=a.id SET a.n=a.n+1 WHERE a.id=1"
              use derivedStarted = new Threading.ManualResetEventSlim(false)
              let derivedWaiting =
                  Threading.Tasks.Task.Run(fun () ->
                      derivedStarted.Set()
                      handle waiter derivedSql)
              Expect.isTrue (derivedStarted.Wait(TimeSpan.FromSeconds 1.0)) "derived-source update starts"
              let derivedBlocked = not (derivedWaiting.Wait(TimeSpan.FromMilliseconds 100.0))
              Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "the owner commits again"
              Expect.isTrue (derivedWaiting.Wait(TimeSpan.FromSeconds 5.0)) "derived-source update resumes"
              let waiter, derivedUpdate = derivedWaiting.Result
              Expect.isTrue derivedBlocked "the physical target is claimed despite a derived join source"
              Expect.equal derivedUpdate (Affected 1UL) "derived-source update changes the target"
              Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "derived-source update commits"
              match handle setup "SELECT n FROM tx_multi_a" |> snd with
              | ResultSet(_, [ [ Some "4" ] ]) -> ()
              | result -> failtestf "expected the derived-source update after the owner, got %A" result

          testCase "joined deletes claim every named target table"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let setup = create 1 store
              handle setup "CREATE TABLE tx_delete_a (id INT PRIMARY KEY, n INT)" |> ignore
              handle setup "CREATE TABLE tx_delete_b (id INT PRIMARY KEY, n INT)" |> ignore
              handle setup "INSERT INTO tx_delete_a VALUES (1, 0)" |> ignore
              handle setup "INSERT INTO tx_delete_b VALUES (1, 0)" |> ignore

              let runContendedDelete ownerId waiterId sql expected =
                  let owner, _ = handle (create ownerId store) "BEGIN"
                  let owner, changed = handle owner "UPDATE tx_delete_b SET n=n+1 WHERE id=1"
                  Expect.equal changed (Affected 1UL) "the owner changes the joined target"
                  let waiter, _ = handle (create waiterId store) "BEGIN"
                  use started = new Threading.ManualResetEventSlim(false)
                  let waiting =
                      Threading.Tasks.Task.Run(fun () ->
                          started.Set()
                          handle waiter sql)
                  Expect.isTrue (started.Wait(TimeSpan.FromSeconds 1.0)) "joined delete starts"
                  let blocked = not (waiting.Wait(TimeSpan.FromMilliseconds 100.0))
                  Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "the owner commits"
                  Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "joined delete resumes"
                  let waiter, deleted = waiting.Result
                  Expect.isTrue blocked "joined delete waits for the joined target"
                  Expect.equal deleted (Affected expected) "joined delete removes the named targets"
                  Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "joined delete commits"

              runContendedDelete
                  2
                  3
                  "DELETE a,b FROM tx_delete_a a JOIN tx_delete_b b ON b.id=a.id WHERE a.id=1"
                  2UL
              match handle setup "SELECT id FROM tx_delete_a" |> snd, handle setup "SELECT id FROM tx_delete_b" |> snd with
              | ResultSet(_, []), ResultSet(_, []) -> ()
              | results -> failtestf "expected both target tables empty, got %A" results

              handle setup "INSERT INTO tx_delete_a VALUES (1, 0)" |> ignore
              handle setup "INSERT INTO tx_delete_b VALUES (1, 0)" |> ignore
              runContendedDelete
                  4
                  5
                  "DELETE b FROM tx_delete_a a JOIN tx_delete_b b ON b.id=a.id WHERE a.id=1"
                  1UL
              match handle setup "SELECT id FROM tx_delete_a" |> snd, handle setup "SELECT id FROM tx_delete_b" |> snd with
              | ResultSet(_, [ [ Some "1" ] ]), ResultSet(_, []) -> ()
              | results -> failtestf "expected only the joined target to be removed, got %A" results

          testCase "unqualified joined update claims its unique physical column owner"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let setup = create 1 store
              handle setup "CREATE TABLE tx_bare_target (id INT PRIMARY KEY, n INT)" |> ignore
              handle setup "CREATE TABLE tx_bare_lookup (id INT PRIMARY KEY, flag INT)" |> ignore
              handle setup "INSERT INTO tx_bare_target VALUES (1, 0)" |> ignore
              handle setup "INSERT INTO tx_bare_lookup VALUES (1, 1)" |> ignore
              let owner, _ = handle (create 2 store) "BEGIN"
              let owner, changed = handle owner "UPDATE tx_bare_target SET n=n+1 WHERE id=1"
              Expect.equal changed (Affected 1UL) "the owner changes the target row"
              let waiter, _ = handle (create 3 store) "BEGIN"
              let sql =
                  "UPDATE tx_bare_target t JOIN tx_bare_lookup l ON l.id=t.id SET n=n+1 WHERE t.id=1"
              use started = new Threading.ManualResetEventSlim(false)
              let waiting =
                  Threading.Tasks.Task.Run(fun () ->
                      started.Set()
                      handle waiter sql)
              Expect.isTrue (started.Wait(TimeSpan.FromSeconds 1.0)) "unqualified joined update starts"
              let blocked = not (waiting.Wait(TimeSpan.FromMilliseconds 100.0))
              Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "the owner commits"
              Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "unqualified joined update resumes"
              let waiter, updated = waiting.Result
              Expect.isTrue blocked "the inferred target waits for the owner"
              Expect.equal updated (Affected 1UL) "the unique column owner is updated"
              Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "the joined update commits"
              match handle setup "SELECT n FROM tx_bare_target" |> snd with
              | ResultSet(_, [ [ Some "2" ] ]) -> ()
              | result -> failtestf "expected both unqualified increments, got %A" result

              let owner, _ = handle (create 4 store) "BEGIN"
              let owner, changed = handle owner "UPDATE tx_bare_lookup SET flag=flag+1 WHERE id=1"
              Expect.equal changed (Affected 1UL) "the owner changes the joined table"
              let waiter, _ = handle (create 5 store) "BEGIN"
              let joinedSql =
                  "UPDATE tx_bare_target t JOIN tx_bare_lookup l ON l.id=t.id SET flag=flag+1 WHERE t.id=1"
              use joinedStarted = new Threading.ManualResetEventSlim(false)
              let joinedWaiting =
                  Threading.Tasks.Task.Run(fun () ->
                      joinedStarted.Set()
                      handle waiter joinedSql)
              Expect.isTrue (joinedStarted.Wait(TimeSpan.FromSeconds 1.0)) "joined-table update starts"
              let joinedBlocked = not (joinedWaiting.Wait(TimeSpan.FromMilliseconds 100.0))
              Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "the joined-table owner commits"
              Expect.isTrue (joinedWaiting.Wait(TimeSpan.FromSeconds 5.0)) "joined-table update resumes"
              let waiter, joinedUpdate = joinedWaiting.Result
              Expect.isTrue joinedBlocked "the inferred joined-table target waits"
              Expect.equal joinedUpdate (Affected 1UL) "the joined table is updated"
              Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "joined-table update commits"
              match handle setup "SELECT flag FROM tx_bare_lookup" |> snd with
              | ResultSet(_, [ [ Some "3" ] ]) -> ()
              | result -> failtestf "expected both joined-table increments, got %A" result

          testCase "unqualified joined updates with lateral and JSON read sources rebase"
          <| fun _ ->
              for source in
                  [ "LATERAL (SELECT 1 x) e ON e.x=t.id"
                    "JSON_TABLE('[1]','$[*]' COLUMNS(x INT PATH '$')) j ON j.x=t.id" ] do
                  let store = Fsdb.Storage.create ()
                  let setup = create 1 store
                  handle setup "CREATE TABLE tx_source_target(id INT PRIMARY KEY,n INT)" |> ignore
                  handle setup "INSERT INTO tx_source_target VALUES(1,0)" |> ignore
                  let owner, _ = handle (create 2 store) "BEGIN"
                  let owner, changed = handle owner "UPDATE tx_source_target SET n=n+1 WHERE id=1"
                  Expect.equal changed (Affected 1UL) "the owner changes the target"
                  let waiter, _ = handle (create 3 store) "BEGIN"
                  let sql = "UPDATE tx_source_target t JOIN " + source + " SET n=n+1 WHERE t.id=1"
                  use started = new Threading.ManualResetEventSlim(false)
                  let waiting =
                      Threading.Tasks.Task.Run(fun () ->
                          started.Set()
                          handle waiter sql)
                  Expect.isTrue (started.Wait(TimeSpan.FromSeconds 1.0)) "joined writer starts"
                  let blocked = not (waiting.Wait(TimeSpan.FromMilliseconds 100.0))
                  Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "the owner commits"
                  Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "joined writer resumes"
                  let waiter, updated = waiting.Result
                  Expect.isTrue blocked "the joined writer waits for the target owner"
                  Expect.equal updated (Affected 1UL) "the joined writer updates the rebased row"
                  Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "the joined writer commits"
                  match handle setup "SELECT n FROM tx_source_target" |> snd with
                  | ResultSet(_, [ [ Some "2" ] ]) -> ()
                  | result -> failtestf "expected both increments after the %s join, got %A" source result

          testCase "an autocommit full-scan update waits for a transaction changing the same row"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let setup = create 1 store
              handle setup "CREATE TABLE tx_scan_autocommit_wait (id INT, n INT)" |> ignore
              handle setup "INSERT INTO tx_scan_autocommit_wait VALUES (1, 0)" |> ignore
              let first, _ = handle (create 2 store) "BEGIN"
              let first, firstUpdate = handle first "UPDATE tx_scan_autocommit_wait SET n = n + 1 WHERE id = 1"
              Expect.equal firstUpdate (Affected 1UL) "the first writer changes the row"
              use started = new Threading.ManualResetEventSlim(false)
              let waiting =
                  Threading.Tasks.Task.Run(fun () ->
                      started.Set()
                      handle (create 3 store) "UPDATE tx_scan_autocommit_wait SET n = n + 1 WHERE id = 1" |> snd)
              Expect.isTrue (started.Wait(TimeSpan.FromSeconds 1.0)) "the autocommit writer starts"
              let blocked = not (waiting.Wait(TimeSpan.FromMilliseconds 100.0))
              Expect.equal (handle first "COMMIT" |> snd) (Affected 0UL) "the first writer commits"
              Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 3.0)) "the autocommit writer completes after commit"
              Expect.isTrue blocked "the autocommit full scan waits for the row owner"
              Expect.equal waiting.Result (Affected 1UL) "the waiting autocommit writer changes one row"
              match handle setup "SELECT n FROM tx_scan_autocommit_wait" |> snd with
              | ResultSet(_, [ [ Some "2" ] ]) -> ()
              | result -> failtestf "expected both autocommit and transaction increments, got %A" result

          testCase "limited ordered writes reselect after a contended predicate or sort key changes"
          <| fun _ ->
              for indexed in [ false; true ] do
                  for limit in [ 1 .. 8 ] do
                      for scenario in [ "predicate"; "sort_key"; "descending_sort_key" ] do
                          for verb in [ "UPDATE"; "DELETE" ] do
                              let store = Fsdb.Storage.create ()
                              let setup = create 1 store
                              let index = if indexed then ", KEY ix_n(n)" else ""
                              handle setup ("CREATE TABLE tx_limited_rebase (id INT PRIMARY KEY, n INT" + index + ")") |> ignore
                              let initialRows =
                                  [ 1 .. limit + 1 ]
                                  |> List.map (fun id ->
                                      let value =
                                          if scenario = "predicate" then 0
                                          elif scenario = "descending_sort_key" then limit + 2 - id
                                          else id - 1
                                      sprintf "(%d,%d)" id value)
                                  |> String.concat ","
                              handle setup ("INSERT INTO tx_limited_rebase VALUES " + initialRows) |> ignore
                              let owner, _ = handle (create 2 store) "BEGIN"
                              let ownerValue = if scenario <> "sort_key" then -1 else limit + 1
                              let ownerWrite = $"UPDATE tx_limited_rebase SET n={ownerValue} WHERE id=1"
                              let owner, firstWrite = handle owner ownerWrite
                              Expect.equal firstWrite (Affected 1UL) "the owner changes the first candidate"
                              let waiter, _ = handle (create 3 store) "BEGIN"
                              let ordering =
                                  if scenario = "predicate" then "id"
                                  elif scenario = "descending_sort_key" then "n DESC,id"
                                  else "n,id"
                              let action =
                                  if verb = "DELETE" then "DELETE FROM tx_limited_rebase"
                                  elif scenario = "predicate" then "UPDATE tx_limited_rebase SET n=n+1"
                                  else "UPDATE tx_limited_rebase SET n=n+10"
                              let statement = $"{action} WHERE n>=0 ORDER BY {ordering} LIMIT {limit}"
                              use started = new Threading.ManualResetEventSlim(false)
                              let waiting =
                                  Threading.Tasks.Task.Run(fun () ->
                                      started.Set()
                                      handle waiter statement)
                              Expect.isTrue (started.Wait(TimeSpan.FromSeconds 1.0)) "limited writer starts"
                              let blocked = not (waiting.Wait(TimeSpan.FromMilliseconds 100.0))
                              Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "owner commits"
                              Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "limited writer resumes"
                              let waiter, result = waiting.Result
                              Expect.isTrue blocked "limited writer waits for the first candidate"
                              Expect.equal result (Affected(uint64 limit)) "limited writer fills the rebased limit"
                              Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "limited writer commits"
                              let expectedRows =
                                  [ [ Some "1"; Some(string ownerValue) ] ]
                                  @ (if verb = "DELETE" then []
                                     else
                                         [ 2 .. limit + 1 ]
                                         |> List.map (fun id ->
                                             let value =
                                                 if scenario = "predicate" then 1
                                                 elif scenario = "descending_sort_key" then limit + 12 - id
                                                 else id + 9
                                             [ Some(string id); Some(string value) ]))
                              match handle setup "SELECT id,n FROM tx_limited_rebase ORDER BY id" |> snd with
                              | ResultSet(_, rows) -> Expect.equal rows expectedRows (statement + $" (indexed={indexed})")
                              | actual -> failtestf "expected a result set after %s, got %A" statement actual

          testCase "limited ordered writes reselect two rows after contention"
          <| fun _ ->
              let cases =
                  [ "(1,0),(2,0),(3,3)", -1, "id", "n=n+1",
                    [ [ Some "1"; Some "-1" ]; [ Some "2"; Some "1" ]; [ Some "3"; Some "4" ] ],
                    [ [ Some "1"; Some "-1" ] ]
                    "(1,0),(2,1),(3,3)", 2, "n,id", "n=n+10",
                    [ [ Some "1"; Some "12" ]; [ Some "2"; Some "11" ]; [ Some "3"; Some "3" ] ],
                    [ [ Some "3"; Some "3" ] ]
                    "(1,0),(2,1),(3,2)", 3, "n,id", "n=n+10",
                    [ [ Some "1"; Some "3" ]; [ Some "2"; Some "11" ]; [ Some "3"; Some "12" ] ],
                    [ [ Some "1"; Some "3" ] ] ]

              for indexed in [ false; true ] do
                  for initialRows, ownerValue, ordering, increment, updatedRows, remainingRows in cases do
                      for update in [ true; false ] do
                          let store = Fsdb.Storage.create ()
                          let setup = create 1 store
                          let index = if indexed then ", KEY ix_n(n)" else ""
                          handle setup ("CREATE TABLE tx_limited_rebase_two (id INT PRIMARY KEY, n INT" + index + ")") |> ignore
                          handle setup ("INSERT INTO tx_limited_rebase_two VALUES " + initialRows) |> ignore
                          let owner, _ = handle (create 2 store) "BEGIN"
                          let owner, firstWrite =
                              handle owner ($"UPDATE tx_limited_rebase_two SET n={ownerValue} WHERE id=1")
                          Expect.equal firstWrite (Affected 1UL) "the owner changes the first candidate"
                          let waiter, _ = handle (create 3 store) "BEGIN"
                          let action =
                              if update then $"UPDATE tx_limited_rebase_two SET {increment}"
                              else "DELETE FROM tx_limited_rebase_two"
                          let statement = $"{action} WHERE n>=0 ORDER BY {ordering} LIMIT 2"
                          use started = new Threading.ManualResetEventSlim(false)
                          let waiting =
                              Threading.Tasks.Task.Run(fun () ->
                                  started.Set()
                                  handle waiter statement)
                          Expect.isTrue (started.Wait(TimeSpan.FromSeconds 1.0)) "limited writer starts"
                          let blocked = not (waiting.Wait(TimeSpan.FromMilliseconds 100.0))
                          Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "owner commits"
                          Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "limited writer resumes"
                          let waiter, result = waiting.Result
                          Expect.isTrue blocked "limited writer waits for the first candidate"
                          Expect.equal result (Affected 2UL) "limited writer changes two rebased targets"
                          Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "limited writer commits"
                          match handle setup "SELECT id,n FROM tx_limited_rebase_two ORDER BY id" |> snd with
                          | ResultSet(_, rows) ->
                              Expect.equal rows (if update then updatedRows else remainingRows) (statement + $" (indexed={indexed})")
                          | actual -> failtestf "expected a result set after %s, got %A" statement actual

          testCase "limited ordered writes reselect after two owners commit"
          <| fun _ ->
              for indexed in [ false; true ] do
                  for update in [ true; false ] do
                      let store = Fsdb.Storage.create ()
                      let setup = create 1 store
                      let index = if indexed then ", KEY ix_n(n)" else ""
                      handle setup ("CREATE TABLE tx_limited_two_waits (id INT PRIMARY KEY, n INT" + index + ")") |> ignore
                      handle setup "INSERT INTO tx_limited_two_waits VALUES (1,0),(2,1),(3,2),(4,3)" |> ignore
                      let first, _ = handle (create 2 store) "BEGIN"
                      let second, _ = handle (create 3 store) "BEGIN"
                      let first, firstWrite = handle first "UPDATE tx_limited_two_waits SET n=-1 WHERE id=1"
                      Expect.equal firstWrite (Affected 1UL) "first owner changes its row"
                      let second, secondWrite = handle second "UPDATE tx_limited_two_waits SET n=-2 WHERE id=2"
                      Expect.equal secondWrite (Affected 1UL) "second owner changes its row"
                      let waiter, _ = handle (create 4 store) "BEGIN"
                      let action =
                          if update then "UPDATE tx_limited_two_waits SET n=n+10"
                          else "DELETE FROM tx_limited_two_waits"
                      let statement = $"{action} WHERE n>=0 ORDER BY id LIMIT 2"
                      use started = new Threading.ManualResetEventSlim(false)
                      let waiting =
                          Threading.Tasks.Task.Run(fun () ->
                              started.Set()
                              handle waiter statement)
                      Expect.isTrue (started.Wait(TimeSpan.FromSeconds 1.0)) "limited writer starts"
                      let firstWait = not (waiting.Wait(TimeSpan.FromMilliseconds 100.0))
                      Expect.equal (handle first "COMMIT" |> snd) (Affected 0UL) "first owner commits"
                      let secondWait = not (waiting.Wait(TimeSpan.FromMilliseconds 100.0))
                      Expect.equal (handle second "COMMIT" |> snd) (Affected 0UL) "second owner commits"
                      Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "limited writer resumes after both commits"
                      let waiter, result = waiting.Result
                      Expect.isTrue firstWait "limited writer waits for the first owner"
                      Expect.isTrue secondWait "limited writer waits for the second owner"
                      Expect.equal result (Affected 2UL) "limited writer changes two reselected rows"
                      Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "limited writer commits"
                      let expected =
                          if update then
                              [ [ Some "1"; Some "-1" ]; [ Some "2"; Some "-2" ]; [ Some "3"; Some "12" ]; [ Some "4"; Some "13" ] ]
                          else [ [ Some "1"; Some "-1" ]; [ Some "2"; Some "-2" ] ]
                      match handle setup "SELECT id,n FROM tx_limited_two_waits ORDER BY id" |> snd with
                      | ResultSet(_, rows) -> Expect.equal rows expected (statement + $" (indexed={indexed})")
                      | actual -> failtestf "expected a result set after %s, got %A" statement actual

          testCase "limited ordered writes reselect after a contended first row is deleted"
          <| fun _ ->
              for limit in [ 1 .. 8 ] do
                  for indexed in [ false; true ] do
                      for verb in [ "UPDATE"; "DELETE" ] do
                          let store = Fsdb.Storage.create ()
                          let setup = create 1 store
                          let index = if indexed then ", KEY ix_n(n)" else ""
                          handle setup ("CREATE TABLE tx_limited_deleted_candidate (id INT PRIMARY KEY,n INT" + index + ")")
                          |> ignore
                          let rows =
                              [ 1 .. limit + 1 ]
                              |> List.map (fun id -> sprintf "(%d,0)" id)
                              |> String.concat ","
                          handle setup ("INSERT INTO tx_limited_deleted_candidate VALUES " + rows) |> ignore
                          let owner, _ = handle (create 2 store) "BEGIN"
                          let owner, deleted = handle owner "DELETE FROM tx_limited_deleted_candidate WHERE id=1"
                          Expect.equal deleted (Affected 1UL) "the owner deletes the first candidate"
                          let waiter, _ = handle (create 3 store) "BEGIN"
                          let action =
                              if verb = "UPDATE" then "UPDATE tx_limited_deleted_candidate SET n=n+1"
                              else "DELETE FROM tx_limited_deleted_candidate"
                          let statement = sprintf "%s WHERE n>=0 ORDER BY id LIMIT %d" action limit
                          use started = new Threading.ManualResetEventSlim(false)
                          let waiting =
                              Threading.Tasks.Task.Run(fun () ->
                                  started.Set()
                                  handle waiter statement)
                          Expect.isTrue (started.Wait(TimeSpan.FromSeconds 1.0)) "limited writer starts"
                          let blocked = not (waiting.Wait(TimeSpan.FromMilliseconds 100.0))
                          Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "owner commits"
                          Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "limited writer resumes"
                          let waiter, result = waiting.Result
                          Expect.isTrue blocked "limited writer waits for the deleted candidate"
                          Expect.equal result (Affected(uint64 limit)) "limited writer fills the vacated result slot"
                          Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "limited writer commits"
                          let expectedRows =
                              if verb = "UPDATE" then
                                  [ 2 .. limit + 1 ]
                                  |> List.map (fun id -> [ Some(string id); Some "1" ])
                              else []
                          match handle setup "SELECT id,n FROM tx_limited_deleted_candidate ORDER BY id" |> snd with
                          | ResultSet(_, actual) ->
                              Expect.equal actual expectedRows (statement + $" (indexed={indexed})")
                          | actual -> failtestf "expected a result set after %s, got %A" statement actual

          testCase "limited ordered write waits only for inserts across its primary-key frontier"
          <| fun _ ->
              for idType, verb, direction, insertedId, shouldWait, changedIds, initialN, baseIds, limit in
                  [ for idType in [ "INT"; "BIGINT UNSIGNED" ] do
                        for verb in [ "UPDATE"; "DELETE" ] do
                            for direction, insertedId, shouldWait, changedIds, initialN, baseIds, limit in
                                [ "ASC", 0, true, [ 0 ], 0, [ 1; 2 ], 1
                                  "ASC", 100, false, [ 1 ], 0, [ 1; 2 ], 1
                                  "DESC", 100, true, [ 100 ], 0, [ 1; 2 ], 1
                                  "DESC", 0, false, [ 2 ], 0, [ 1; 2 ], 1
                                  "ASC", 100, true, [ 100 ], -1, [ 1; 2 ], 1
                                  "ASC", 0, true, [ 0; 1 ], 0, [ 1; 2; 3 ], 2
                                  "ASC", 100, false, [ 1; 2 ], 0, [ 1; 2; 3 ], 2
                                  "DESC", 100, true, [ 100; 3 ], 0, [ 1; 2; 3 ], 2
                                  "DESC", 0, false, [ 3; 2 ], 0, [ 1; 2; 3 ], 2 ] do
                                yield idType, verb, direction, insertedId, shouldWait, changedIds, initialN, baseIds, limit ] do
                  let store = Fsdb.Storage.create ()
                  let setup = create 1 store
                  handle setup (sprintf "CREATE TABLE tx_limited_insert_candidate (id %s PRIMARY KEY,n INT)" idType)
                  |> ignore
                  let initialRows =
                      baseIds
                      |> List.map (fun id -> sprintf "(%d,%d)" id initialN)
                      |> String.concat ","
                  handle setup ("INSERT INTO tx_limited_insert_candidate VALUES" + initialRows)
                  |> ignore
                  let owner, _ = handle (create 2 store) "BEGIN"
                  let owner, inserted =
                      handle owner (sprintf "INSERT INTO tx_limited_insert_candidate VALUES(%d,0)" insertedId)
                  Expect.equal inserted (Affected 1UL) "owner inserts an ordered candidate"
                  let waiter, _ = handle (create 3 store) "BEGIN"
                  use started = new Threading.ManualResetEventSlim(false)
                  let action =
                      if verb = "UPDATE" then "UPDATE tx_limited_insert_candidate SET n=n+1"
                      else "DELETE FROM tx_limited_insert_candidate"
                  let statement = sprintf "%s WHERE n>=0 ORDER BY id %s LIMIT %d" action direction limit
                  let waiting =
                      Threading.Tasks.Task.Run(fun () ->
                          started.Set()
                          handle waiter statement)
                  Expect.isTrue (started.Wait(TimeSpan.FromSeconds 1.0)) "limited writer starts"
                  let blocked = not (waiting.Wait(TimeSpan.FromMilliseconds 100.0))
                  Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "owner commits"
                  Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "limited writer completes"
                  let waiter, result = waiting.Result
                  Expect.equal blocked shouldWait (statement + " wait behavior")
                  Expect.equal result (Affected(uint64 limit)) "limited writer fills the ordered result"
                  Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "limited writer commits"
                  let expectedRows =
                      insertedId :: baseIds
                      |> List.sort
                      |> List.filter (fun id -> verb = "UPDATE" || not (List.contains id changedIds))
                      |> List.map (fun id ->
                          let n = if List.contains id changedIds then 1 elif id = insertedId then 0 else initialN
                          [ Some(string id); Some(string n) ])
                  match handle setup "SELECT id,n FROM tx_limited_insert_candidate ORDER BY id" |> snd with
                  | ResultSet(_, rows) -> Expect.equal rows expectedRows statement
                  | actual -> failtestf "expected ordered rows after %s, got %A" statement actual

          testCase "limited filesort write waits for pending inserts on either side of the frontier"
          <| fun _ ->
              for limit in [ 1; 2; 3; 4; 8; 16; 32 ] do
                  for verb in [ "UPDATE"; "DELETE" ] do
                    for insertedId in [ 0; 100 ] do
                      let store = Fsdb.Storage.create ()
                      let setup = create 1 store
                      handle setup "CREATE TABLE tx_limited_expression(id INT PRIMARY KEY,n INT)" |> ignore
                      let initialIds = [ 1 .. limit + 1 ]
                      let values = initialIds |> List.map (fun id -> sprintf "(%d,0)" id) |> String.concat ","
                      handle setup ("INSERT INTO tx_limited_expression VALUES" + values) |> ignore
                      let owner, _ = handle (create 2 store) "BEGIN"
                      let owner, inserted =
                          handle owner (sprintf "INSERT INTO tx_limited_expression VALUES(%d,0)" insertedId)
                      Expect.equal inserted (Affected 1UL) "owner inserts a pending key"
                      let waiter, _ = handle (create 3 store) "BEGIN"
                      use started = new Threading.ManualResetEventSlim(false)
                      let action =
                          if verb = "UPDATE" then "UPDATE tx_limited_expression SET n=n+1"
                          else "DELETE FROM tx_limited_expression"
                      let statement = action + sprintf " WHERE n>=0 ORDER BY id+0 LIMIT %d" limit
                      let waiting =
                          Threading.Tasks.Task.Run(fun () ->
                              started.Set()
                              handle waiter statement)
                      Expect.isTrue (started.Wait(TimeSpan.FromSeconds 1.0)) "filesort writer starts"
                      let blocked = not (waiting.Wait(TimeSpan.FromMilliseconds 100.0))
                      Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "owner commits"
                      Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "filesort writer resumes"
                      let waiter, result = waiting.Result
                      Expect.isTrue blocked (statement + " waits for the pending insert")
                      Expect.equal result (Affected(uint64 limit)) "filesort writer fills its limit"
                      Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "filesort writer commits"
                      let changedIds = insertedId :: initialIds |> List.sort |> List.take limit
                      let expected =
                          insertedId :: initialIds
                          |> List.sort
                          |> List.filter (fun id -> verb = "UPDATE" || not (List.contains id changedIds))
                          |> List.map (fun id ->
                              [ Some(string id)
                                Some(if List.contains id changedIds then "1" else "0") ])
                      match handle setup "SELECT id,n FROM tx_limited_expression ORDER BY id" |> snd with
                      | ResultSet(_, rows) -> Expect.equal rows expected statement
                      | actual -> failtestf "expected ordered rows after %s, got %A" statement actual

          TestSupport.processGlobalCase "keyless filesort write waits for pending secondary-key inserts"
          <| fun _ ->
              let numeric =
                  [ "n>=0", 0, Some "0", "", true, [ 0; 1 ]
                    "n>=0", 100, Some "100", "", true, [ 1; 2 ]
                    "rank_value>0", 0, Some "0", "", false, [ 1; 2 ]
                    "rank_value>0", 100, Some "100", "", true, [ 1; 2 ]
                    "rank_value>=0", 0, Some "0", "", true, [ 0; 1 ]
                    "rank_value<50", 100, Some "100", "", true, [ 1; 2 ] ]
              let numericUpdateOnly =
                  [ "rank_value>0", 0, Some "0", " IGNORE INDEX(ix_rank)", true, [ 1; 2 ]
                    "rank_value>0", 100, Some "100", " IGNORE INDEX(ix_rank)", true, [ 1; 2 ]
                    "n>=0", 0, None, "", true, [ 0; 1 ]
                    "rank_value>0", 0, None, "", false, [ 1; 2 ]
                    "rank_value>=0", 0, None, "", false, [ 1; 2 ]
                    "rank_value<50", 0, None, "", false, [ 1; 2 ]
                    "rank_value>0", 0, None, " IGNORE INDEX(ix_rank)", true, [ 1; 2 ] ]
              let text =
                  [ "n>=0", 0, Some "a000", "", true, [ 0; 1 ]
                    "n>=0", 100, Some "z999", "", true, [ 1; 2 ]
                    "rank_value>'a000'", 0, Some "a000", "", false, [ 1; 2 ]
                    "rank_value>'a000'", 100, Some "z999", "", true, [ 1; 2 ]
                    "rank_value>='a000'", 0, Some "a000", "", true, [ 0; 1 ]
                    "rank_value<'z000'", 100, Some "z999", "", true, [ 1; 2 ]
                    "n>=0", 0, None, "", true, [ 0; 1 ]
                    "rank_value>'a000'", 0, None, "", false, [ 1; 2 ] ]
              let textUpdateOnly =
                  [ "rank_value>'a000'", 0, Some "a000", " IGNORE INDEX(ix_rank)", true, [ 1; 2 ] ]
              let dates =
                  [ "rank_value>'2026-01-01'", 0, Some "2026-01-01", "", false, [ 1; 2 ]
                    "rank_value>='2026-01-01'", 0, Some "2026-01-01", "", true, [ 0; 1 ]
                    "rank_value>'2026-01-01'", 100, Some "2026-12-31", "", true, [ 1; 2 ]
                    "rank_value<'2026-02-01'", 100, Some "2026-12-31", "", true, [ 1; 2 ]
                    "n>=0", 0, None, "", true, [ 0; 1 ]
                    "rank_value>'2026-01-01'", 0, None, "", false, [ 1; 2 ] ]
              let dateUpdateOnly =
                  [ "rank_value>'2026-01-01'", 0, Some "2026-01-01", " IGNORE INDEX(ix_rank)", true, [ 1; 2 ] ]
              let times =
                  [ "rank_value>'-12:00:00'", 0, Some "-12:00:00", "", false, [ 1; 2 ]
                    "rank_value>='-12:00:00'", 0, Some "-12:00:00", "", true, [ 0; 1 ]
                    "rank_value>'350:00:00'", 0, Some "350:00:00", "", false, [ 1; 2 ]
                    "rank_value>='350:00:00'", 0, Some "350:00:00", "", true, [ 0; 1 ]
                    "rank_value>'350:00:00'", 100, Some "800:00:00", "", true, [ 1; 2 ]
                    "rank_value<'400:00:00'", 100, Some "800:00:00", "", true, [ 1; 2 ]
                    "n>=0", 0, None, "", true, [ 0; 1 ]
                    "rank_value>'350:00:00'", 0, None, "", false, [ 1; 2 ] ]
              let timeUpdateOnly =
                  [ "rank_value>'350:00:00'", 0, Some "350:00:00", " IGNORE INDEX(ix_rank)", true, [ 1; 2 ] ]
              let firstTimestamp = "2026-01-01 12:34:56.123456"
              let lastTimestamp = "2026-12-31 12:34:56.123456"
              let dateTimes =
                  [ sprintf "rank_value>'%s'" firstTimestamp, 0, Some firstTimestamp, "", false, [ 1; 2 ]
                    sprintf "rank_value>='%s'" firstTimestamp, 0, Some firstTimestamp, "", true, [ 0; 1 ]
                    sprintf "rank_value>'%s'" firstTimestamp, 100, Some lastTimestamp, "", true, [ 1; 2 ]
                    "rank_value<'2026-02-01 00:00:00'", 100, Some lastTimestamp, "", true, [ 1; 2 ]
                    "n>=0", 0, None, "", true, [ 0; 1 ]
                    sprintf "rank_value>'%s'" firstTimestamp, 0, None, "", false, [ 1; 2 ] ]
              let dateTimeUpdateOnly =
                  [ sprintf "rank_value>'%s'" firstTimestamp, 0, Some firstTimestamp,
                    " IGNORE INDEX(ix_rank)", true, [ 1; 2 ] ]
              let dateTimeBase =
                  [ "2026-01-02 12:34:56.123456"
                    "2026-01-03 12:34:56.123456"
                    "2026-01-04 12:34:56.123456" ]
              let crossZoneTimes =
                  [ sprintf "rank_value>'%s'" firstTimestamp, 0, Some firstTimestamp, "", false, [ 1; 2 ]
                    sprintf "rank_value>'%s'" firstTimestamp, 0, Some "2026-01-01 14:34:56.123456", "", false, [ 1; 2 ]
                    sprintf "rank_value>='%s'" firstTimestamp, 0, Some "2026-01-01 14:34:56.123456", "", true, [ 0; 1 ]
                    sprintf "rank_value>'%s'" firstTimestamp, 100, Some "2026-12-31 14:34:56.123456", "", true, [ 1; 2 ] ]
              let reverseCrossZoneTimes =
                  [ sprintf "rank_value>'%s'" firstTimestamp, 0, Some "2026-01-01 09:34:56.123456", "", false, [ 1; 2 ]
                    sprintf "rank_value>'%s'" firstTimestamp, 0, Some "2026-01-01 10:34:56.123456", "", false, [ 1; 2 ]
                    sprintf "rank_value>='%s'" firstTimestamp, 0, Some "2026-01-01 10:34:56.123456", "", true, [ 0; 1 ]
                    sprintf "rank_value>'%s'" firstTimestamp, 100, Some lastTimestamp, "", true, [ 1; 2 ] ]
              let foldedBounds scenarios =
                  scenarios
                  |> List.map (fun ((predicate: string), pendingId, pendingRank, hint, shouldWait, changedIds) ->
                      predicate.Replace("'a000'", "'A000'"), pendingId, pendingRank, hint, shouldWait, changedIds)
              for rankType, baseRanks, orderExpression, common, updateOnly, ownerTimeZone, waiterTimeZone in
                  [ "INT", [ "1"; "2"; "3" ], "rank_value+0", numeric, numericUpdateOnly, "+00:00", "+00:00"
                    "DATE", [ "2026-01-02"; "2026-01-03"; "2026-01-04" ],
                        "DAYOFYEAR(rank_value)", dates, dateUpdateOnly, "+00:00", "+00:00"
                    "TIME", [ "351:00:00"; "352:00:00"; "353:00:00" ],
                        "TIME_TO_SEC(rank_value)", times, timeUpdateOnly, "+00:00", "+00:00"
                    "DATETIME(6)", dateTimeBase,
                        "DATE_ADD(rank_value, INTERVAL 0 SECOND)", dateTimes, dateTimeUpdateOnly, "+00:00", "+00:00"
                    "TIMESTAMP(6)", dateTimeBase,
                        "DATE_ADD(rank_value, INTERVAL 0 SECOND)", dateTimes, dateTimeUpdateOnly, "+00:00", "+00:00"
                    "TIMESTAMP(6)", dateTimeBase,
                        "DATE_ADD(rank_value, INTERVAL 0 SECOND)", dateTimes, dateTimeUpdateOnly, "+02:00", "+02:00"
                    "TIMESTAMP(6)", dateTimeBase,
                        "DATE_ADD(rank_value, INTERVAL 0 SECOND)", crossZoneTimes, [], "+02:00", "+00:00"
                    "TIMESTAMP(6)", dateTimeBase,
                        "DATE_ADD(rank_value, INTERVAL 0 SECOND)", reverseCrossZoneTimes, [], "+00:00", "+02:00"
                    "VARCHAR(8) COLLATE utf8mb4_bin", [ "a001"; "a002"; "a003" ],
                        "CONCAT(rank_value,'')", text, textUpdateOnly, "+00:00", "+00:00"
                    "VARCHAR(8) COLLATE utf8mb4_0900_ai_ci", [ "a001"; "a002"; "a003" ],
                        "CONCAT(rank_value,'')", foldedBounds text, foldedBounds textUpdateOnly, "+00:00", "+00:00" ] do
                  let literal rank =
                      rank
                      |> Option.map (fun value -> if rankType = "INT" then value else "'" + value + "'")
                      |> Option.defaultValue "NULL"
                  let baseRows =
                      baseRanks
                      |> List.mapi (fun index rank -> sprintf "(%d,%s,0)" (index + 1) (literal (Some rank)))
                      |> String.concat ","
                  for verb in [ "UPDATE"; "DELETE" ] do
                      for predicate, pendingId, pendingRank, hint, shouldWait, changedIds in
                          common @ (if verb = "UPDATE" then updateOnly else []) do
                          let store = Fsdb.Storage.create ()
                          let setup, _ = handle (create 1 store) ("SET time_zone='" + ownerTimeZone + "'")
                          handle setup
                              (sprintf "CREATE TABLE tx_keyless_filesort(id INT,rank_value %s,n INT,KEY ix_rank(rank_value))" rankType)
                          |> ignore
                          handle setup ("INSERT INTO tx_keyless_filesort VALUES" + baseRows) |> ignore
                          let owner, _ = handle (create 2 store) ("SET time_zone='" + ownerTimeZone + "'")
                          let owner, _ = handle owner "BEGIN"
                          let owner, inserted =
                              handle owner
                                  (sprintf "INSERT INTO tx_keyless_filesort VALUES(%d,%s,0)" pendingId (literal pendingRank))
                          Expect.equal inserted (Affected 1UL) "owner inserts a pending secondary key"
                          let waiter, _ = handle (create 3 store) ("SET time_zone='" + waiterTimeZone + "'")
                          let waiter, _ = handle waiter "BEGIN"
                          let action =
                              if verb = "UPDATE" then "UPDATE tx_keyless_filesort" + hint + " SET n=n+1"
                              else "DELETE FROM tx_keyless_filesort" + hint
                          let statement = action + " WHERE " + predicate + " ORDER BY " + orderExpression + " LIMIT 2"
                          let case = statement + " pending " + literal pendingRank + " at " + ownerTimeZone + "/" + waiterTimeZone
                          let waiting = Threading.Tasks.Task.Run(fun () -> handle waiter statement)
                          let observed, blocked = observeLockWait store waiting 3.0
                          Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "owner commits"
                          Expect.isTrue observed (case + " keyless writer finishes or enters a lock wait")
                          Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) (case + " keyless writer resumes")
                          let waiter, result = waiting.Result
                          Expect.equal blocked shouldWait (case + " wait behavior")
                          Expect.equal result (Affected 2UL) "keyless writer fills its limit"
                          Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "keyless writer commits"
                          let expected =
                              (pendingId, pendingRank) ::
                              (baseRanks |> List.mapi (fun index rank -> index + 1, Some rank))
                              |> List.sortBy fst
                              |> List.filter (fun (id, _) ->
                                  verb = "UPDATE" || not (List.contains id changedIds))
                              |> List.map (fun (id, rank) ->
                                  let changed = List.contains id changedIds
                                  [ Some(string id); rank; Some(if changed then "1" else "0") ])
                          match handle setup "SELECT id,rank_value,n FROM tx_keyless_filesort ORDER BY rank_value,id" |> snd with
                          | ResultSet(_, rows) -> Expect.equal rows expected case
                          | actual -> failtestf "expected keyless filesort rows after %s, got %A" case actual

          testCase "keyless TIMESTAMP filesort write honors named-zone transition bounds"
          <| fun _ ->
              let scenarios =
                  [ "fold earlier strict", "2024-11-03 05:30:00", "rank_value>'2024-11-03 01:30:00'", false, [ 1; 2 ], 2UL
                    "fold earlier inclusive", "2024-11-03 05:30:00", "rank_value>='2024-11-03 01:30:00'", true, [ 0; 1 ], 2UL
                    "fold later strict", "2024-11-03 06:30:00", "rank_value>'2024-11-03 01:30:00'", true, [ 1; 2 ], 2UL
                    "fold later inclusive", "2024-11-03 06:30:00", "rank_value>='2024-11-03 01:30:00'", true, [ 0; 1 ], 2UL
                    "gap before strict", "2024-03-10 06:59:59", "rank_value>'2024-03-10 02:30:00'", false, [ 1; 2 ], 2UL
                    "gap after strict", "2024-03-10 07:00:00", "rank_value>'2024-03-10 02:30:00'", true, [ 0; 1 ], 2UL
                    "gap after inclusive", "2024-03-10 07:00:00", "rank_value>='2024-03-10 02:30:00'", true, [ 0; 1 ], 2UL
                    "gap after not equal", "2024-03-10 07:00:00", "rank_value!='2024-03-10 02:30:00'", true, [ 0; 1 ], 2UL
                    "gap after equal", "2024-03-10 07:00:00", "rank_value='2024-03-10 02:30:00'", true, [], 0UL
                    "gap after less", "2024-03-10 07:00:00", "rank_value<'2024-03-10 02:30:00'", true, [], 0UL ]
              for verb in [ "UPDATE"; "DELETE" ] do
                  for label, pendingRank, predicate, shouldWait, changedIds, expectedAffected in scenarios do
                      let store = Fsdb.Storage.create ()
                      let setup = create 1 store
                      [ "INSERT INTO mysql.time_zone (Time_zone_id,Use_leap_seconds) VALUES (900001,'N')"
                        "INSERT INTO mysql.time_zone_name VALUES ('Fsdb/Test_Eastern',900001)"
                        "INSERT INTO mysql.time_zone_transition_type (Time_zone_id,Transition_type_id,Offset,Is_DST,Abbreviation) VALUES (900001,0,-18000,0,'EST'),(900001,1,-14400,1,'EDT')"
                        "INSERT INTO mysql.time_zone_transition VALUES (900001,1710054000,1),(900001,1730613600,0)"
                        "CREATE TABLE tx_named_filesort(id INT,rank_value TIMESTAMP(6),n INT,KEY ix_rank(rank_value))"
                        "INSERT INTO tx_named_filesort VALUES(1,'2024-12-01 12:00:00',0),(2,'2024-12-02 12:00:00',0),(3,'2024-12-03 12:00:00',0)" ]
                      |> List.iter (fun sql -> handle setup sql |> ignore)
                      let owner, _ = handle (create 2 store) "SET time_zone='+00:00'"
                      let owner, _ = handle owner "BEGIN"
                      let owner, inserted = handle owner (sprintf "INSERT INTO tx_named_filesort VALUES(0,'%s',0)" pendingRank)
                      Expect.equal inserted (Affected 1UL) (label + " pending insert")
                      let waiter, _ = handle (create 3 store) "SET time_zone='Fsdb/Test_Eastern'"
                      let waiter, _ = handle waiter "BEGIN"
                      let action =
                          if verb = "UPDATE" then "UPDATE tx_named_filesort SET n=n+1"
                          else "DELETE FROM tx_named_filesort"
                      let statement = action + " WHERE " + predicate + " ORDER BY DATE_ADD(rank_value, INTERVAL 0 SECOND) LIMIT 2"
                      use started = new Threading.ManualResetEventSlim(false)
                      let waiting = Threading.Tasks.Task.Run(fun () -> started.Set(); handle waiter statement)
                      Expect.isTrue (started.Wait(TimeSpan.FromSeconds 1.0)) (label + " writer starts")
                      let blocked = not (waiting.Wait(TimeSpan.FromMilliseconds 100.0))
                      Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) (label + " owner commits")
                      Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) (label + " writer resumes")
                      let waiter, result = waiting.Result
                      Expect.equal blocked shouldWait (verb + " " + label + " wait behavior")
                      Expect.equal result (Affected expectedAffected) (verb + " " + label + " affected rows")
                      Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) (label + " writer commits")
                      let expected =
                          [ 0; 1; 2; 3 ]
                          |> List.filter (fun id -> verb = "UPDATE" || not (List.contains id changedIds))
                          |> List.map (fun id ->
                              [ Some(string id)
                                Some(if verb = "UPDATE" && List.contains id changedIds then "1" else "0") ])
                      match handle setup "SELECT id,n FROM tx_named_filesort ORDER BY id" |> snd with
                      | ResultSet(_, rows) -> Expect.equal rows expected (verb + " " + label + " final rows")
                      | actual -> failtestf "Expected %s %s rows, got %A" verb label actual

          testCase "limited ordered write respects temporal primary-key insert frontiers"
          <| fun _ ->
              for columnType, first, second, early, late in
                  [ "DATE", "2026-01-02", "2026-01-03", "2026-01-01", "2026-01-04"
                    "TIME", "10:00:00", "11:00:00", "09:00:00", "12:00:00"
                    "DATETIME", "2026-01-02 10:00:00", "2026-01-03 10:00:00", "2026-01-01 10:00:00", "2026-01-04 10:00:00"
                    "TIMESTAMP", "2026-01-02 10:00:00", "2026-01-03 10:00:00", "2026-01-01 10:00:00", "2026-01-04 10:00:00" ] do
                for verb in [ "UPDATE"; "DELETE" ] do
                    for direction, insertedId, shouldWait, changedId in
                      [ "ASC", early, true, early
                        "ASC", late, false, first
                        "DESC", late, true, late
                        "DESC", early, false, second ] do
                      let store = Fsdb.Storage.create ()
                      let setup = create 1 store
                      handle setup (sprintf "CREATE TABLE tx_date_insert_candidate(id %s PRIMARY KEY,n INT)" columnType) |> ignore
                      handle setup (sprintf "INSERT INTO tx_date_insert_candidate VALUES('%s',0),('%s',0)" first second) |> ignore
                      let owner, _ = handle (create 2 store) "BEGIN"
                      let owner, inserted = handle owner (sprintf "INSERT INTO tx_date_insert_candidate VALUES('%s',0)" insertedId)
                      Expect.equal inserted (Affected 1UL) "owner inserts a temporal key"
                      let waiter, _ = handle (create 3 store) "BEGIN"
                      let action =
                          if verb = "UPDATE" then "UPDATE tx_date_insert_candidate SET n=n+1"
                          else "DELETE FROM tx_date_insert_candidate"
                      let statement = action + " WHERE n>=0 ORDER BY id " + direction + " LIMIT 1"
                      use started = new Threading.ManualResetEventSlim(false)
                      let waiting =
                          Threading.Tasks.Task.Run(fun () ->
                              started.Set()
                              handle waiter statement)
                      Expect.isTrue (started.Wait(TimeSpan.FromSeconds 1.0)) "limited writer starts"
                      let blocked = not (waiting.Wait(TimeSpan.FromMilliseconds 100.0))
                      Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "owner commits"
                      Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "limited writer completes"
                      let waiter, result = waiting.Result
                      Expect.equal blocked shouldWait (statement + " wait behavior")
                      Expect.equal result (Affected 1UL) "the inserted row fills the first slot"
                      Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "limited writer commits"
                      let expected =
                          [ first; second; insertedId ]
                          |> List.sort
                          |> List.filter (fun id -> verb = "UPDATE" || id <> changedId)
                          |> List.map (fun id -> [ Some id; Some(if id = changedId then "1" else "0") ])
                      match handle setup "SELECT id,n FROM tx_date_insert_candidate ORDER BY id" |> snd with
                      | ResultSet(_, rows) -> Expect.equal rows expected statement
                      | actual -> failtestf "expected ordered rows after %s, got %A" statement actual

          testCase "limited ordered write respects composite primary-key insert frontiers"
          <| fun _ ->
              let baseKeys = [ 1, 1; 1, 3; 2, 1 ]
              for verb, firstDirection, secondDirection, insertedKey, shouldWait, changedKeys, limit in
                  [ for verb in [ "UPDATE"; "DELETE" ] do
                        for firstDirection, secondDirection, insertedKey, shouldWait, changedKeys, limit in
                            [ "ASC", "ASC", (1, 0), true, [ 1, 0 ], 1
                              "ASC", "ASC", (3, 1), false, [ 1, 1 ], 1
                              "DESC", "DESC", (3, 1), true, [ 3, 1 ], 1
                              "DESC", "DESC", (1, 0), false, [ 2, 1 ], 1
                              "ASC", "DESC", (1, 4), true, [ 1, 4 ], 1
                              "ASC", "DESC", (2, 0), true, [ 1, 3 ], 1
                              "DESC", "ASC", (2, 0), true, [ 2, 0 ], 1
                              "DESC", "ASC", (1, 4), true, [ 2, 1 ], 1
                              "ASC", "ASC", (1, 2), true, [ 1, 1; 1, 2 ], 2
                              "ASC", "ASC", (3, 1), false, [ 1, 1; 1, 3 ], 2
                              "DESC", "DESC", (2, 2), true, [ 2, 2; 2, 1 ], 2
                              "DESC", "DESC", (1, 0), false, [ 2, 1; 1, 3 ], 2 ] do
                            yield verb, firstDirection, secondDirection, insertedKey, shouldWait, changedKeys, limit ] do
                  let store = Fsdb.Storage.create ()
                  let setup = create 1 store
                  handle setup "CREATE TABLE tx_composite_insert_candidate(a INT,b INT,n INT,PRIMARY KEY(a,b))" |> ignore
                  handle setup "INSERT INTO tx_composite_insert_candidate VALUES(1,1,0),(1,3,0),(2,1,0)" |> ignore
                  let owner, _ = handle (create 2 store) "BEGIN"
                  let a, b = insertedKey
                  let owner, inserted =
                      handle owner (sprintf "INSERT INTO tx_composite_insert_candidate VALUES(%d,%d,0)" a b)
                  Expect.equal inserted (Affected 1UL) "owner inserts a composite key"
                  let waiter, _ = handle (create 3 store) "BEGIN"
                  let action =
                      if verb = "UPDATE" then "UPDATE tx_composite_insert_candidate SET n=n+1"
                      else "DELETE FROM tx_composite_insert_candidate"
                  let statement = action + " WHERE n>=0 ORDER BY a " + firstDirection + ",b " + secondDirection + sprintf " LIMIT %d" limit
                  use started = new Threading.ManualResetEventSlim(false)
                  let waiting =
                      Threading.Tasks.Task.Run(fun () ->
                          started.Set()
                          handle waiter statement)
                  Expect.isTrue (started.Wait(TimeSpan.FromSeconds 1.0)) "limited writer starts"
                  let blocked = not (waiting.Wait(TimeSpan.FromMilliseconds 100.0))
                  Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "owner commits"
                  Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "limited writer completes"
                  let waiter, result = waiting.Result
                  Expect.equal blocked shouldWait (statement + " wait behavior")
                  Expect.equal result (Affected(uint64 limit)) "the composite frontier fills the result"
                  Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "limited writer commits"
                  let expected =
                      insertedKey :: baseKeys
                      |> List.sort
                      |> List.filter (fun key -> verb = "UPDATE" || not (List.contains key changedKeys))
                      |> List.map (fun (a, b) ->
                          [ Some(string a); Some(string b); Some(if List.contains (a, b) changedKeys then "1" else "0") ])
                  match handle setup "SELECT a,b,n FROM tx_composite_insert_candidate ORDER BY a,b" |> snd with
                  | ResultSet(_, rows) -> Expect.equal rows expected statement
                  | actual -> failtestf "expected composite rows after %s, got %A" statement actual

          testCase "limited ordered write respects text primary-key insert frontiers"
          <| fun _ ->
              for collation in [ "utf8mb4_bin"; "utf8mb4_0900_ai_ci" ] do
                  for verb in [ "UPDATE"; "DELETE" ] do
                      let cases =
                          [ "ASC", "", true, [ "" ], 1
                            "ASC", "a", true, [ "a" ], 1
                            "ASC", "z", false, [ "b" ], 1
                            "DESC", "z", true, [ "z" ], 1
                            "DESC", "a", false, [ "d" ], 1
                            "ASC", "c", true, [ "b"; "c" ], 2
                            "ASC", "z", false, [ "b"; "d" ], 2
                            "DESC", "c", true, [ "d"; "c" ], 2
                            "DESC", "a", false, [ "d"; "b" ], 2 ]
                          @ if collation = "utf8mb4_bin" then
                                [ "ASC", "Ä", false, [ "b"; "d" ], 2
                                  "DESC", "Ä", true, [ "Ä"; "d" ], 2 ]
                            else
                                [ "ASC", "Ä", true, [ "Ä"; "b" ], 2
                                  "DESC", "Ä", false, [ "d"; "b" ], 2 ]
                      for direction, insertedId, shouldWait, changedIds, limit in cases do
                          let store = Fsdb.Storage.create ()
                          let setup = create 1 store
                          handle setup
                              (sprintf "CREATE TABLE tx_text_insert_candidate(id VARCHAR(10) COLLATE %s PRIMARY KEY,n INT)" collation)
                          |> ignore
                          handle setup "INSERT INTO tx_text_insert_candidate VALUES('b',0),('d',0)" |> ignore
                          let owner, _ = handle (create 2 store) "BEGIN"
                          let owner, inserted =
                              handle owner (sprintf "INSERT INTO tx_text_insert_candidate VALUES('%s',0)" insertedId)
                          Expect.equal inserted (Affected 1UL) "owner inserts a text key"
                          let waiter, _ = handle (create 3 store) "BEGIN"
                          let action =
                              if verb = "UPDATE" then "UPDATE tx_text_insert_candidate SET n=n+1"
                              else "DELETE FROM tx_text_insert_candidate"
                          let statement = action + " WHERE n>=0 ORDER BY id " + direction + sprintf " LIMIT %d" limit
                          use started = new Threading.ManualResetEventSlim(false)
                          let waiting =
                              Threading.Tasks.Task.Run(fun () ->
                                  started.Set()
                                  handle waiter statement)
                          Expect.isTrue (started.Wait(TimeSpan.FromSeconds 1.0)) "limited writer starts"
                          let blocked = not (waiting.Wait(TimeSpan.FromMilliseconds 100.0))
                          Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "owner commits"
                          Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "limited writer completes"
                          let waiter, result = waiting.Result
                          Expect.equal blocked shouldWait (statement + " wait behavior")
                          Expect.equal result (Affected(uint64 limit)) "the text frontier fills the result"
                          Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "limited writer commits"
                          let expected =
                              insertedId :: [ "b"; "d" ]
                              |> List.sortBy (fun id -> if collation = "utf8mb4_0900_ai_ci" && id = "Ä" then "a" else id)
                              |> List.filter (fun id -> verb = "UPDATE" || not (List.contains id changedIds))
                              |> List.map (fun id -> [ Some id; Some(if List.contains id changedIds then "1" else "0") ])
                          match handle setup "SELECT id,n FROM tx_text_insert_candidate ORDER BY id" |> snd with
                          | ResultSet(_, rows) -> Expect.equal rows expected statement
                          | actual -> failtestf "expected text rows after %s, got %A" statement actual

          testCase "limited ordered write respects composite text primary-key insert frontiers"
          <| fun _ ->
              let baseKeys = [ "b", 1; "b", 3; "d", 1 ]
              for collation in [ "utf8mb4_bin"; "utf8mb4_0900_ai_ci" ] do
                  for verb in [ "UPDATE"; "DELETE" ] do
                      let cases =
                          [ "ASC", "ASC", ("b", 0), true, [ "b", 0 ], 1
                            "ASC", "ASC", ("b", 4), false, [ "b", 1 ], 1
                            "ASC", "ASC", ("b", 2), true, [ "b", 1; "b", 2 ], 2
                            "ASC", "DESC", ("b", 2), true, [ "b", 3 ], 1
                            "DESC", "ASC", ("b", 2), true, [ "d", 1 ], 1 ]
                          @ if collation = "utf8mb4_bin" then
                                [ "ASC", "ASC", ("Ä", 0), false, [ "b", 1 ], 1
                                  "DESC", "DESC", ("Ä", 0), true, [ "Ä", 0 ], 1 ]
                            else
                                [ "ASC", "ASC", ("Ä", 0), true, [ "Ä", 0 ], 1
                                  "DESC", "DESC", ("Ä", 0), false, [ "d", 1 ], 1 ]
                      for firstDirection, secondDirection, insertedKey, shouldWait, changedKeys, limit in cases do
                          let store = Fsdb.Storage.create ()
                          let setup = create 1 store
                          handle setup
                              (sprintf "CREATE TABLE tx_text_pair_candidate(a VARCHAR(10) COLLATE %s,b INT,n INT,PRIMARY KEY(a,b))" collation)
                          |> ignore
                          handle setup "INSERT INTO tx_text_pair_candidate VALUES('b',1,0),('b',3,0),('d',1,0)" |> ignore
                          let owner, _ = handle (create 2 store) "BEGIN"
                          let a, b = insertedKey
                          let owner, inserted =
                              handle owner (sprintf "INSERT INTO tx_text_pair_candidate VALUES('%s',%d,0)" a b)
                          Expect.equal inserted (Affected 1UL) "owner inserts a composite text key"
                          let waiter, _ = handle (create 3 store) "BEGIN"
                          let action =
                              if verb = "UPDATE" then "UPDATE tx_text_pair_candidate SET n=n+1"
                              else "DELETE FROM tx_text_pair_candidate"
                          let statement =
                              action + " WHERE n>=0 ORDER BY a " + firstDirection + ",b " + secondDirection
                              + sprintf " LIMIT %d" limit
                          use started = new Threading.ManualResetEventSlim(false)
                          let waiting =
                              Threading.Tasks.Task.Run(fun () ->
                                  started.Set()
                                  handle waiter statement)
                          Expect.isTrue (started.Wait(TimeSpan.FromSeconds 1.0)) "limited writer starts"
                          let blocked = not (waiting.Wait(TimeSpan.FromMilliseconds 100.0))
                          Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "owner commits"
                          Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "limited writer completes"
                          let waiter, result = waiting.Result
                          Expect.equal blocked shouldWait (statement + " wait behavior")
                          Expect.equal result (Affected(uint64 limit)) "the composite text frontier fills the result"
                          Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "limited writer commits"
                          let expected =
                              insertedKey :: baseKeys
                              |> List.filter (fun key -> verb = "UPDATE" || not (List.contains key changedKeys))
                              |> List.map (fun (a, b) ->
                                  (a, string b), (if List.contains (a, b) changedKeys then "1" else "0"))
                              |> Map.ofList
                          match handle setup "SELECT a,b,n FROM tx_text_pair_candidate ORDER BY a,b" |> snd with
                          | ResultSet(_, rows) ->
                              let actual =
                                  rows
                                  |> List.map (function
                                      | [ Some a; Some b; Some n ] -> (a, b), n
                                      | row -> failtestf "unexpected composite text row: %A" row)
                                  |> Map.ofList
                              Expect.equal actual expected statement
                          | actual -> failtestf "expected composite text rows after %s, got %A" statement actual

          testCase "limited ordered write respects secondary-index insert frontiers"
          <| fun _ ->
              let cases =
                  [ "ASC", 0, "0", true, 0
                    "ASC", 3, "3", false, 1
                    "DESC", 3, "3", true, 3
                    "DESC", 0, "0", false, 2
                    "ASC", 0, "NULL", true, 0 ]
              for verb in [ "UPDATE"; "DELETE" ] do
                for direction, insertedId, rankSql, shouldWait, changedId in cases do
                  let store = Fsdb.Storage.create ()
                  let setup = create 1 store
                  handle setup "CREATE TABLE tx_secondary_order(id INT PRIMARY KEY,rank_value INT,n INT,KEY ix_rank(rank_value))" |> ignore
                  handle setup "INSERT INTO tx_secondary_order VALUES(1,1,0),(2,2,0)" |> ignore
                  let owner, _ = handle (create 2 store) "BEGIN"
                  let owner, inserted =
                      handle owner (sprintf "INSERT INTO tx_secondary_order VALUES(%d,%s,0)" insertedId rankSql)
                  Expect.equal inserted (Affected 1UL) "owner inserts a secondary-order candidate"
                  let waiter, _ = handle (create 3 store) "BEGIN"
                  use started = new Threading.ManualResetEventSlim(false)
                  let waiting =
                      Threading.Tasks.Task.Run(fun () ->
                          started.Set()
                          let statement =
                              (if verb = "UPDATE" then "UPDATE tx_secondary_order SET n=n+1"
                               else "DELETE FROM tx_secondary_order")
                              + " WHERE n>=0 ORDER BY rank_value " + direction + " LIMIT 1"
                          handle waiter statement)
                  Expect.isTrue (started.Wait(TimeSpan.FromSeconds 1.0)) "secondary ordered writer starts"
                  let blocked = not (waiting.Wait(TimeSpan.FromMilliseconds 100.0))
                  Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "owner commits the insert"
                  Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "secondary ordered writer completes"
                  let waiter, result = waiting.Result
                  Expect.equal blocked shouldWait "secondary-order frontier wait matches MySQL"
                  Expect.equal result (Affected 1UL) "one secondary-ordered row changes"
                  Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "writer commits"
                  match handle setup "SELECT id,n FROM tx_secondary_order ORDER BY id" |> snd with
                  | ResultSet(_, rows) ->
                      let expected =
                          ([ 1; 2; insertedId ] |> List.sort)
                          |> List.filter (fun id -> verb = "UPDATE" || id <> changedId)
                          |> List.map (fun id -> [ Some(string id); Some(if id = changedId then "1" else "0") ])
                      Expect.equal rows expected "secondary-order write reselects after the insert"
                  | other -> failtestf "expected secondary-order rows, got %A" other

          testCase "limited YEAR ordered write waits for pending indexed inserts"
          <| fun _ ->
              for verb in [ "UPDATE"; "DELETE" ] do
                  for direction, pending in [ "ASC", 2020; "DESC", 2024 ] do
                      let store = Fsdb.Storage.create ()
                      let setup = create 1 store
                      handle setup "CREATE TABLE tx_year_order(rank_year YEAR,n INT,KEY ix_year(rank_year))" |> ignore
                      handle setup "INSERT INTO tx_year_order VALUES(2021,0),(2022,0),(2023,0)" |> ignore
                      let owner, _ = handle (create 2 store) "BEGIN"
                      let owner, inserted =
                          handle owner (sprintf "INSERT INTO tx_year_order VALUES(%d,0)" pending)
                      Expect.equal inserted (Affected 1UL) "owner inserts the pending year"
                      let waiter, _ = handle (create 3 store) "BEGIN"
                      use started = new Threading.ManualResetEventSlim(false)
                      let statement =
                          (if verb = "UPDATE" then "UPDATE tx_year_order SET n=1" else "DELETE FROM tx_year_order")
                          + sprintf " ORDER BY rank_year %s LIMIT 1" direction
                      let waiting =
                          Threading.Tasks.Task.Run(fun () ->
                              started.Set()
                              handle waiter statement)
                      Expect.isTrue (started.Wait(TimeSpan.FromSeconds 1.0)) "YEAR writer starts"
                      let blocked = not (waiting.Wait(TimeSpan.FromMilliseconds 100.0))
                      Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "owner commits the year"
                      Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "YEAR writer resumes"
                      let waiter, result = waiting.Result
                      Expect.isTrue blocked (statement + " waits for the pending year")
                      Expect.equal result (Affected 1UL) "one YEAR-ordered row changes"
                      Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "writer commits"
                      let expected =
                          [ 2021; 2022; 2023; pending ]
                          |> List.sort
                          |> List.filter (fun year -> verb = "UPDATE" || year <> pending)
                          |> List.map (fun year ->
                              [ Some(string year)
                                Some(if verb = "UPDATE" && year = pending then "1" else "0") ])
                      match handle setup "SELECT rank_year,n FROM tx_year_order ORDER BY rank_year" |> snd with
                      | ResultSet(_, rows) -> Expect.equal rows expected statement
                      | other -> failtestf "expected YEAR-ordered rows, got %A" other

          testCase "limited ENUM and SET ordered writes observe pending single and composite keys"
          <| fun _ ->
              let memberCases =
                  [ "ENUM", [ "ASC", "z", [ "a"; "m" ], [ "z"; "a"; "m" ]
                              "DESC", "m", [ "z"; "a" ], [ "z"; "a"; "m" ] ]
                    "SET", [ "ASC", "z", [ "a"; "m" ], [ "z"; "a"; "m" ]
                             "DESC", "m", [ "z"; "a" ], [ "z"; "a"; "m" ]
                             "DESC", "z,a", [ "z"; "a" ], [ "z"; "a"; "z,a" ] ] ]
              for columnType, cases in memberCases do
                  for keyKind in [ "KEY ix_rank"; "PRIMARY KEY" ] do
                      for composite in [ false; true ] do
                          let keyColumns = if composite then "rank_value,id" else "rank_value"
                          let keyDefinition = sprintf "%s(%s)" keyKind keyColumns
                          let idColumn = if composite then "id INT," else ""
                          let rowValue label id =
                              if composite then sprintf "('%s',%d,0)" label id
                              else sprintf "('%s',0)" label
                          for verb in [ "UPDATE"; "DELETE" ] do
                              for direction, pending, visible, ordered in cases do
                                  let store = Fsdb.Storage.create ()
                                  let setup = create 1 store
                                  let ddl =
                                      sprintf "CREATE TABLE tx_member_order(rank_value %s('z','a','m'),%sn INT,%s)"
                                          columnType idColumn keyDefinition
                                  handle setup ddl |> ignore
                                  let visibleRows =
                                      visible
                                      |> List.mapi (fun index label -> rowValue label (index + 1))
                                      |> String.concat ","
                                  handle setup ("INSERT INTO tx_member_order VALUES" + visibleRows) |> ignore
                                  let owner, _ = handle (create 2 store) "BEGIN"
                                  let owner, inserted =
                                      handle owner ("INSERT INTO tx_member_order VALUES" + rowValue pending 9)
                                  Expect.equal inserted (Affected 1UL) "owner inserts pending member value"
                                  let waiter, _ = handle (create 3 store) "BEGIN"
                                  use started = new Threading.ManualResetEventSlim(false)
                                  let orderBy =
                                      sprintf " ORDER BY rank_value %s" direction
                                      + (if composite then sprintf ",id %s" direction else "")
                                      + " LIMIT 1"
                                  let statement =
                                      (if verb = "UPDATE" then "UPDATE tx_member_order SET n=1"
                                       else "DELETE FROM tx_member_order") + orderBy
                                  let waiting =
                                      Threading.Tasks.Task.Run(fun () ->
                                          started.Set()
                                          handle waiter statement)
                                  Expect.isTrue (started.Wait(TimeSpan.FromSeconds 1.0)) "ordered writer starts"
                                  let blocked = not (waiting.Wait(TimeSpan.FromMilliseconds 100.0))
                                  Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "owner commits"
                                  Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "ordered writer resumes"
                                  let waiter, result = waiting.Result
                                  Expect.isTrue blocked (statement + " waits for pending key")
                                  Expect.equal result (Affected 1UL) "one row changes"
                                  Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "writer commits"
                                  let expected =
                                      ordered
                                      |> List.filter (fun label -> verb = "UPDATE" || label <> pending)
                                      |> List.map (fun label ->
                                          [ Some label; Some(if verb = "UPDATE" && label = pending then "1" else "0") ])
                                  match handle setup "SELECT rank_value,n FROM tx_member_order ORDER BY rank_value" |> snd with
                                  | ResultSet(_, rows) -> Expect.equal rows expected statement
                                  | other -> failtestf "expected member-ordered rows, got %A" other

              for columnType in [ "ENUM"; "SET" ] do
                  for keyKind in [ "KEY ix_rank"; "PRIMARY KEY" ] do
                      for verb in [ "UPDATE"; "DELETE" ] do
                          let store = Fsdb.Storage.create ()
                          let setup = create 1 store
                          let ddl =
                              sprintf "CREATE TABLE tx_member_tie(rank_value %s('z','a','m'),id INT,n INT,%s(rank_value,id))"
                                  columnType keyKind
                          handle setup ddl |> ignore
                          handle setup "INSERT INTO tx_member_tie VALUES('a',1,0),('a',2,0)" |> ignore
                          let owner, _ = handle (create 2 store) "BEGIN"
                          let owner, inserted = handle owner "INSERT INTO tx_member_tie VALUES('a',0,0)"
                          Expect.equal inserted (Affected 1UL) "owner inserts the first tied key"
                          let waiter, _ = handle (create 3 store) "BEGIN"
                          let statement =
                              (if verb = "UPDATE" then "UPDATE tx_member_tie SET n=1"
                               else "DELETE FROM tx_member_tie")
                              + " ORDER BY rank_value ASC,id ASC LIMIT 1"
                          use started = new Threading.ManualResetEventSlim(false)
                          let waiting =
                              Threading.Tasks.Task.Run(fun () ->
                                  started.Set()
                                  handle waiter statement)
                          Expect.isTrue (started.Wait(TimeSpan.FromSeconds 1.0)) "tied writer starts"
                          let blocked = not (waiting.Wait(TimeSpan.FromMilliseconds 100.0))
                          Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "owner commits tie"
                          Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "tied writer resumes"
                          let waiter, result = waiting.Result
                          Expect.isTrue blocked (statement + " waits for pending suffix")
                          Expect.equal result (Affected 1UL) "one tied row changes"
                          Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "writer commits tie"
                          let expected =
                              if verb = "UPDATE" then
                                  [ [ Some "a"; Some "0"; Some "1" ]
                                    [ Some "a"; Some "1"; Some "0" ]
                                    [ Some "a"; Some "2"; Some "0" ] ]
                              else
                                  [ [ Some "a"; Some "1"; Some "0" ]
                                    [ Some "a"; Some "2"; Some "0" ] ]
                          match handle setup "SELECT rank_value,id,n FROM tx_member_tie ORDER BY rank_value,id" |> snd with
                          | ResultSet(_, rows) -> Expect.equal rows expected statement
                          | other -> failtestf "expected tied member rows, got %A" other

          testCase "limited ordered write reselects secondary-index inserts at LIMIT two"
          <| fun _ ->
              let cases =
                  [ "ASC", 0, "0", true, [ 0; 1 ]
                    "ASC", 4, "4", true, [ 1; 2 ]
                    "DESC", 4, "4", true, [ 4; 3 ]
                    "DESC", 0, "0", true, [ 3; 2 ]
                    "ASC", 0, "NULL", true, [ 0; 1 ] ]
              for verb in [ "UPDATE"; "DELETE" ] do
                for direction, insertedId, rankSql, shouldWait, changedIds in cases do
                  let store = Fsdb.Storage.create ()
                  let setup = create 1 store
                  handle setup "CREATE TABLE tx_secondary_two(id INT PRIMARY KEY,rank_value INT,n INT,KEY ix_rank(rank_value))" |> ignore
                  handle setup "INSERT INTO tx_secondary_two VALUES(1,1,0),(2,2,0),(3,3,0)" |> ignore
                  let owner, _ = handle (create 2 store) "BEGIN"
                  let owner, inserted =
                      handle owner (sprintf "INSERT INTO tx_secondary_two VALUES(%d,%s,0)" insertedId rankSql)
                  Expect.equal inserted (Affected 1UL) "owner inserts a secondary-order candidate"
                  let waiter, _ = handle (create 3 store) "BEGIN"
                  use started = new Threading.ManualResetEventSlim(false)
                  let waiting =
                      Threading.Tasks.Task.Run(fun () ->
                          started.Set()
                          let statement =
                              (if verb = "UPDATE" then "UPDATE tx_secondary_two SET n=n+1"
                               else "DELETE FROM tx_secondary_two")
                              + " WHERE n>=0 ORDER BY rank_value " + direction + " LIMIT 2"
                          handle waiter statement)
                  Expect.isTrue (started.Wait(TimeSpan.FromSeconds 1.0)) "secondary LIMIT two writer starts"
                  let blocked = not (waiting.Wait(TimeSpan.FromMilliseconds 100.0))
                  Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "owner commits the insert"
                  Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "secondary LIMIT two writer completes"
                  let waiter, result = waiting.Result
                  Expect.equal blocked shouldWait "secondary LIMIT two frontier wait"
                  Expect.equal result (Affected 2UL) "two secondary-ordered rows change"
                  Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "writer commits"
                  match handle setup "SELECT id,n FROM tx_secondary_two ORDER BY id" |> snd with
                  | ResultSet(_, rows) ->
                      let expected =
                          ([ 1; 2; 3; insertedId ] |> List.sort)
                          |> List.filter (fun id -> verb = "UPDATE" || not (List.contains id changedIds))
                          |> List.map (fun id ->
                              [ Some(string id); Some(if List.contains id changedIds then "1" else "0") ])
                      Expect.equal rows expected "secondary LIMIT two write reselects after insert"
                  | other -> failtestf "expected secondary LIMIT two rows, got %A" other

          testCase "limited ordered write reselects pending numeric secondary keys"
          <| fun _ ->
              let cases =
                  [ "ASC", "0.50", [ 4; 1 ]
                    "ASC", "4.00", [ 1; 2 ]
                    "DESC", "4.00", [ 4; 3 ]
                    "DESC", "0.50", [ 3; 2 ] ]
              for rankType, verb in
                  [ for rankType in [ "DECIMAL(10,2)"; "FLOAT"; "DOUBLE" ] do
                        for verb in [ "UPDATE"; "DELETE" ] do
                            yield rankType, verb ] do
                  for direction, pendingRank, changedIds in cases do
                      let store = Fsdb.Storage.create ()
                      let setup = create 1 store
                      handle setup (sprintf "CREATE TABLE tx_numeric_order(id INT,rank_value %s,n INT,KEY ix_rank(rank_value))" rankType) |> ignore
                      handle setup "INSERT INTO tx_numeric_order VALUES(1,1,0),(2,2,0),(3,3,0)" |> ignore
                      let owner, _ = handle (create 2 store) "BEGIN"
                      let owner, inserted =
                          handle owner (sprintf "INSERT INTO tx_numeric_order VALUES(4,%s,0)" pendingRank)
                      Expect.equal inserted (Affected 1UL) "owner inserts a numeric secondary key"
                      let waiter, _ = handle (create 3 store) "BEGIN"
                      let statement =
                          (if verb = "UPDATE" then "UPDATE tx_numeric_order SET n=n+1"
                           else "DELETE FROM tx_numeric_order")
                          + " WHERE n>=0 ORDER BY rank_value " + direction + " LIMIT 2"
                      use started = new Threading.ManualResetEventSlim(false)
                      let waiting =
                          Threading.Tasks.Task.Run(fun () ->
                              started.Set()
                              handle waiter statement)
                      Expect.isTrue (started.Wait(TimeSpan.FromSeconds 1.0)) "numeric ordered writer starts"
                      let blocked = not (waiting.Wait(TimeSpan.FromMilliseconds 100.0))
                      Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "owner commits"
                      Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "numeric ordered writer resumes"
                      let waiter, result = waiting.Result
                      let case = rankType + " " + verb + " " + direction + " pending " + pendingRank
                      Expect.equal blocked true (case + " waits for the pending key")
                      Expect.equal result (Affected 2UL) (case + " fills the limit")
                      Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "writer commits"
                      let expected =
                          [ 1; 2; 3; 4 ]
                          |> List.filter (fun id -> verb = "UPDATE" || not (List.contains id changedIds))
                          |> List.map (fun id ->
                              [ Some(string id)
                                Some(if verb = "UPDATE" && List.contains id changedIds then "1" else "0") ])
                      match handle setup "SELECT id,n FROM tx_numeric_order ORDER BY id" |> snd with
                      | ResultSet(_, rows) -> Expect.equal rows expected (case + " final rows")
                      | other -> failtestf "expected numeric-ordered rows, got %A" other

          testCase "indexed numeric range skips irrelevant pending insert"
          <| fun _ ->
              for rankType, verb in
                  [ for rankType in [ "DECIMAL(10,2)"; "FLOAT"; "DOUBLE" ] do
                        for verb in [ "UPDATE"; "DELETE" ] do
                            yield rankType, verb ] do
                  for direction, pendingRank, predicate, changedId in
                      [ "ASC", "0.50", "rank_value>2", 3
                        "DESC", "0.50", "rank_value>2", 3
                        "ASC", "4.00", "rank_value<2", 1
                        "DESC", "4.00", "rank_value<2", 1 ] do
                      let store = Fsdb.Storage.create ()
                      let setup = create 1 store
                      handle setup (sprintf "CREATE TABLE tx_numeric_range(id INT,rank_value %s,n INT,KEY ix_rank(rank_value))" rankType) |> ignore
                      handle setup "INSERT INTO tx_numeric_range VALUES(1,1,0),(2,2,0),(3,3,0)" |> ignore
                      let owner, _ = handle (create 2 store) "BEGIN"
                      let owner, inserted =
                          handle owner (sprintf "INSERT INTO tx_numeric_range VALUES(4,%s,0)" pendingRank)
                      Expect.equal inserted (Affected 1UL) "owner inserts an excluded numeric key"
                      let waiter, _ = handle (create 3 store) "BEGIN"
                      let statement =
                          (if verb = "UPDATE" then "UPDATE tx_numeric_range SET n=n+1"
                           else "DELETE FROM tx_numeric_range")
                          + " WHERE " + predicate + " ORDER BY rank_value " + direction + " LIMIT 2"
                      use started = new Threading.ManualResetEventSlim(false)
                      let waiting =
                          Threading.Tasks.Task.Run(fun () ->
                              started.Set()
                              handle waiter statement)
                      Expect.isTrue (started.Wait(TimeSpan.FromSeconds 1.0)) "numeric range writer starts"
                      let completed = waiting.Wait(TimeSpan.FromMilliseconds 500.0)
                      Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "owner commits"
                      Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "numeric range writer finishes"
                      let waiter, result = waiting.Result
                      let case = rankType + " " + verb + " " + direction + " " + predicate + " pending " + pendingRank
                      Expect.isTrue completed (case + " does not wait for an excluded key")
                      Expect.equal result (Affected 1UL) (case + " changes its one matching row")
                      Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "writer commits"
                      let expected =
                          [ 1; 2; 3; 4 ]
                          |> List.filter (fun id -> verb = "UPDATE" || id <> changedId)
                          |> List.map (fun id ->
                              [ Some(string id)
                                Some(if verb = "UPDATE" && id = changedId then "1" else "0") ])
                      match handle setup "SELECT id,n FROM tx_numeric_range ORDER BY id" |> snd with
                      | ResultSet(_, rows) -> Expect.equal rows expected (case + " final rows")
                      | other -> failtestf "expected numeric-range rows, got %A" other

          testCase "impossible NULL comparison skips pending ordered insert"
          <| fun _ ->
              for verb in [ "UPDATE"; "DELETE" ] do
                for predicate in [ "rank_value=NULL"; "rank_value<>NULL"; "NULL<rank_value" ] do
                  let store = Fsdb.Storage.create ()
                  let setup = create 1 store
                  handle setup "CREATE TABLE tx_null_order(id INT PRIMARY KEY,n INT,rank_value INT,KEY ix_rank(rank_value))" |> ignore
                  handle setup "INSERT INTO tx_null_order VALUES(1,0,1),(2,0,2),(3,0,3)" |> ignore
                  let owner, _ = handle (create 2 store) "BEGIN"
                  let owner, inserted = handle owner "INSERT INTO tx_null_order VALUES(4,0,0)"
                  Expect.equal inserted (Affected 1UL) "owner inserts an ordered candidate"
                  let waiter, _ = handle (create 3 store) "BEGIN"
                  use started = new Threading.ManualResetEventSlim(false)
                  let waiting =
                      Threading.Tasks.Task.Run(fun () ->
                          started.Set()
                          let action =
                              if verb = "UPDATE" then "UPDATE tx_null_order SET n=n+1"
                              else "DELETE FROM tx_null_order"
                          handle waiter (action + " WHERE " + predicate + " ORDER BY rank_value LIMIT 2"))
                  Expect.isTrue (started.Wait(TimeSpan.FromSeconds 1.0)) "NULL comparison writer starts"
                  let blocked = not (waiting.Wait(TimeSpan.FromMilliseconds 100.0))
                  Expect.equal (handle owner "ROLLBACK" |> snd) (Affected 0UL) "owner rolls back the insert"
                  Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "NULL comparison writer completes"
                  let waiter, result = waiting.Result
                  Expect.isFalse blocked "impossible NULL comparison must not wait"
                  Expect.equal result (Affected 0UL) "impossible NULL comparison affects no rows"
                  Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "writer commits"

          testCase "limited secondary ordered write waits through MySQL's short-table frontier"
          <| fun _ ->
              let cases =
                  [ 1, 1; 1, 2; 2, 3; 2, 4; 3, 5; 3, 6; 4, 7; 4, 8 ]
                  |> List.map (fun (limit, visibleRows) -> limit, visibleRows, " WHERE n>=0", visibleRows < 2 * limit)
              let cases = cases @ [ 2, 3, "", true; 2, 3, " WHERE id<=2", false; 2, 3, " WHERE rank_value<=2", false ]
              for limit, visibleRows, predicate, shouldWait in cases do
                  let store = Fsdb.Storage.create ()
                  let setup = create 1 store
                  handle setup "CREATE TABLE tx_secondary_short(id INT PRIMARY KEY,rank_value INT,n INT,KEY ix_rank(rank_value))" |> ignore
                  let rows =
                      [ 1 .. visibleRows ]
                      |> List.map (fun id -> sprintf "(%d,%d,0)" id id)
                      |> String.concat ","
                  handle setup ("INSERT INTO tx_secondary_short VALUES" + rows) |> ignore
                  let owner, _ = handle (create 2 store) "BEGIN"
                  let owner, inserted =
                      handle owner (sprintf "INSERT INTO tx_secondary_short VALUES(%d,%d,0)" (visibleRows + 1) (visibleRows + 1))
                  Expect.equal inserted (Affected 1UL) "owner inserts beyond the visible frontier"
                  let waiter, _ = handle (create 3 store) "BEGIN"
                  use started = new Threading.ManualResetEventSlim(false)
                  let waiting =
                      Threading.Tasks.Task.Run(fun () ->
                          started.Set()
                          handle waiter (sprintf "UPDATE tx_secondary_short SET n=n+1%s ORDER BY rank_value ASC LIMIT %d" predicate limit))
                  Expect.isTrue (started.Wait(TimeSpan.FromSeconds 1.0)) "secondary ordered writer starts"
                  let blocked = not (waiting.Wait(TimeSpan.FromMilliseconds 100.0))
                  Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "owner commits the insert"
                  Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "secondary ordered writer completes"
                  let waiter, result = waiting.Result
                  Expect.equal blocked shouldWait "short-table wait matches MySQL"
                  Expect.equal result (Affected(uint64 limit)) "writer changes limited rows"
                  Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "writer commits"
                  match handle setup "SELECT id,n FROM tx_secondary_short ORDER BY id" |> snd with
                  | ResultSet(_, rows) ->
                      let expected =
                          [ 1 .. visibleRows + 1 ]
                          |> List.map (fun id -> [ Some(string id); Some(if id <= limit then "1" else "0") ])
                      Expect.equal rows expected "short-table writer retains the selected frontier"
                  | other -> failtestf "expected secondary short-table rows, got %A" other

          testCase "indexed filters classify pending secondary keys before the ordered frontier"
          <| fun _ ->
              for verb in [ "UPDATE"; "DELETE" ] do
                for filter, shouldWait, selected in
                    [ "id<=2", false, [ 1; 2 ]
                      "id IN (1,2)", false, [ 1; 2 ]
                      "id IN (1,2,4)", true, [ 4; 1 ]
                      "id NOT IN (4,5)", false, [ 1; 2 ]
                      "rank_value IS TRUE", true, [ 1; 2 ] ] do
                  let store = Fsdb.Storage.create ()
                  let setup = create 1 store
                  handle setup "CREATE TABLE tx_filtered_frontier(id INT PRIMARY KEY,rank_value INT,n INT,KEY ix_rank(rank_value))" |> ignore
                  handle setup "INSERT INTO tx_filtered_frontier VALUES(1,1,0),(2,2,0),(3,3,0)" |> ignore
                  let owner, _ = handle (create 2 store) "BEGIN"
                  let owner, inserted = handle owner "INSERT INTO tx_filtered_frontier VALUES(4,0,0)"
                  Expect.equal inserted (Affected 1UL) "owner inserts before the ordering frontier"
                  let waiter, _ = handle (create 3 store) "BEGIN"
                  use started = new Threading.ManualResetEventSlim(false)
                  let waiting =
                      Threading.Tasks.Task.Run(fun () ->
                          started.Set()
                          let statement =
                              (if verb = "UPDATE" then "UPDATE tx_filtered_frontier SET n=n+1"
                               else "DELETE FROM tx_filtered_frontier")
                              + " WHERE " + filter + " ORDER BY rank_value ASC LIMIT 2"
                          handle waiter statement)
                  Expect.isTrue (started.Wait(TimeSpan.FromSeconds 1.0)) "filtered writer starts"
                  let completedBeforeCommit = waiting.Wait(TimeSpan.FromMilliseconds 100.0)
                  Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "owner commits the pending insert"
                  Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "filtered writer completes"
                  let waiter, result = waiting.Result
                  Expect.equal completedBeforeCommit (not shouldWait) "ordered writer wait matches MySQL"
                  Expect.equal result (Affected 2UL) "two filtered rows change"
                  Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "filtered writer commits"
                  match handle setup "SELECT id,n FROM tx_filtered_frontier ORDER BY id" |> snd with
                  | ResultSet(_, rows) ->
                      let expected =
                          [ 1 .. 4 ]
                          |> List.filter (fun id -> verb = "UPDATE" || not (List.contains id selected))
                          |> List.map (fun id ->
                              [ Some(string id)
                                Some(if List.contains id selected then "1" else "0") ])
                      Expect.equal rows expected "the indexed filter selects only its matching rows"
                  | other -> failtestf "expected filtered frontier rows, got %A" other

          testCase "indexed NULL filters and tied secondary keys schedule limited writes"
          <| fun _ ->
              let cases =
                  [ "IS NOT NULL", "ASC", "NULL", 4, false, [ 1; 2 ]
                    "IS NOT NULL", "ASC", "0", 4, true, [ 4; 1 ]
                    "IS NULL", "ASC", "NULL", 0, true, [ 0; 1 ]
                    "IS NULL", "ASC", "NULL", 4, false, [ 1; 2 ]
                    "IS NULL", "ASC", "0", 0, false, [ 1; 2 ]
                    "IS NULL", "ASC", "0", 4, false, [ 1; 2 ]
                    "IS NULL", "DESC", "0", 0, false, [ 2; 1 ]
                    "IS NULL", "DESC", "0", 4, false, [ 2; 1 ]
                    "IS NOT NULL", "ASC", "2", 0, true, [ 1; 0 ]
                    "IS NOT NULL", "ASC", "2", 4, false, [ 1; 2 ]
                    "IS NOT NULL", "DESC", "2", 0, false, [ 3; 2 ]
                    "IS NOT NULL", "DESC", "2", 4, true, [ 3; 4 ] ]
              for predicate, direction, pendingRank, pendingId, shouldWait, selected in cases do
                for verb in [ "UPDATE"; "DELETE" ] do
                  let store = Fsdb.Storage.create ()
                  let setup = create 1 store
                  handle setup "CREATE TABLE tx_null_frontier(id INT PRIMARY KEY,rank_value INT,n INT,KEY ix_rank(rank_value))" |> ignore
                  let initialRows =
                      if predicate = "IS NULL" then
                          "(1,NULL,0),(2,NULL,0),(3,3,0)"
                      else "(1,1,0),(2,2,0),(3,3,0)"
                  handle setup ("INSERT INTO tx_null_frontier VALUES" + initialRows) |> ignore
                  let owner, _ = handle (create 2 store) "BEGIN"
                  let owner, inserted =
                      handle owner (sprintf "INSERT INTO tx_null_frontier VALUES(%d,%s,0)" pendingId pendingRank)
                  Expect.equal inserted (Affected 1UL) "owner inserts a tied or filtered key"
                  let waiter, _ = handle (create 3 store) "BEGIN"
                  use started = new Threading.ManualResetEventSlim(false)
                  let waiting =
                      Threading.Tasks.Task.Run(fun () ->
                          started.Set()
                          let statement =
                              (if verb = "UPDATE" then "UPDATE tx_null_frontier SET n=n+1"
                               else "DELETE FROM tx_null_frontier")
                              + sprintf " WHERE rank_value %s ORDER BY rank_value %s LIMIT 2" predicate direction
                          handle waiter statement)
                  Expect.isTrue (started.Wait(TimeSpan.FromSeconds 1.0)) "NULL-filter writer starts"
                  let completedBeforeCommit = waiting.Wait(TimeSpan.FromMilliseconds 100.0)
                  Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "owner commits the pending insert"
                  Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "NULL-filter writer completes"
                  let waiter, result = waiting.Result
                  Expect.equal completedBeforeCommit (not shouldWait) "NULL-filter wait matches MySQL"
                  Expect.equal result (Affected 2UL) "two matching rows change"
                  Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "writer commits"
                  match handle setup "SELECT id,n FROM tx_null_frontier ORDER BY id" |> snd with
                  | ResultSet(_, rows) ->
                      let expected =
                          pendingId :: [ 1; 2; 3 ]
                          |> List.sort
                          |> List.filter (fun id -> verb = "UPDATE" || not (List.contains id selected))
                          |> List.map (fun id ->
                              [ Some(string id); Some(if List.contains id selected then "1" else "0") ])
                      Expect.equal rows expected "NULL-filter write selects the MySQL rows"
                  | other -> failtestf "expected NULL-filter rows, got %A" other

          testCase "indexed text filters classify pending secondary keys"
          <| fun _ ->
              let cases =
                  [ "utf8mb4_bin", "z", "id<='f'", false, [ "b"; "d" ]
                    "utf8mb4_bin", "a", "id<='f'", true, [ "a"; "b" ]
                    "utf8mb4_0900_ai_ci", "Ä", "id<='f'", true, [ "Ä"; "b" ]
                    "utf8mb4_bin", "Ä", "id IN ('a','b','d')", false, [ "b"; "d" ]
                    "utf8mb4_bin", "a", "id IN ('a','b','d')", true, [ "a"; "b" ]
                    "utf8mb4_0900_ai_ci", "Ä", "id IN ('a','b','d')", true, [ "Ä"; "b" ]
                    "utf8mb4_0900_ai_ci", "Ä", "id IN ('b','d','z')", false, [ "b"; "d" ] ]
              for collation, insertedId, predicate, shouldWait, selected in cases do
                  for verb in [ "UPDATE"; "DELETE" ] do
                      let store = Fsdb.Storage.create ()
                      let setup = create 1 store
                      handle setup
                          ("CREATE TABLE tx_text_filter(id VARCHAR(16) COLLATE " + collation
                           + " PRIMARY KEY,rank_value INT,n INT,KEY ix_rank(rank_value))")
                      |> ignore
                      handle setup "INSERT INTO tx_text_filter VALUES('b',1,0),('d',2,0),('f',3,0)" |> ignore
                      let owner, _ = handle (create 2 store) "BEGIN"
                      let owner, inserted =
                          handle owner ("INSERT INTO tx_text_filter VALUES('" + insertedId + "',0,0)")
                      Expect.equal inserted (Affected 1UL) "owner inserts a secondary-order candidate"
                      let waiter, _ = handle (create 3 store) "BEGIN"
                      use started = new Threading.ManualResetEventSlim(false)
                      let waiting =
                          Threading.Tasks.Task.Run(fun () ->
                              started.Set()
                              let command =
                                  if verb = "UPDATE" then "UPDATE tx_text_filter SET n=n+1"
                                  else "DELETE FROM tx_text_filter"
                              handle waiter (command + " WHERE " + predicate + " ORDER BY rank_value ASC LIMIT 2"))
                      Expect.isTrue (started.Wait(TimeSpan.FromSeconds 1.0)) "text-filter writer starts"
                      let blocked = not (waiting.Wait(TimeSpan.FromMilliseconds 100.0))
                      Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "owner commits the insert"
                      Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "text-filter writer completes"
                      let waiter, result = waiting.Result
                      Expect.equal blocked shouldWait "text primary filter wait matches MySQL"
                      Expect.equal result (Affected 2UL) "two filtered rows change"
                      Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "writer commits"
                      match handle setup "SELECT id,n FROM tx_text_filter" |> snd with
                      | ResultSet(_, rows) ->
                          let actual =
                              rows
                              |> List.map (function
                                  | [ Some id; Some n ] -> id, n
                                  | row -> failtestf "unexpected text-filter row: %A" row)
                              |> Map.ofList
                          let expected =
                              [ "b"; "d"; "f"; insertedId ]
                              |> List.filter (fun id -> verb = "UPDATE" || not (List.contains id selected))
                              |> List.map (fun id -> id, if List.contains id selected then "1" else "0")
                              |> Map.ofList
                          Expect.equal actual expected "text-filter write selects MySQL rows"
                      | other -> failtestf "expected text-filter rows, got %A" other

          testCase "equal non-unique secondary keys do not serialize inserts"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let setup = create 1 store
              handle setup "CREATE TABLE tx_equal_secondary(id INT PRIMARY KEY,rank_value INT,KEY ix_rank(rank_value))" |> ignore
              let owner, _ = handle (create 2 store) "BEGIN"
              let owner, inserted = handle owner "INSERT INTO tx_equal_secondary VALUES(1,0)"
              Expect.equal inserted (Affected 1UL) "first insert holds its ordered-key claim"
              let waiter, _ = handle (create 3 store) "BEGIN"
              use started = new Threading.ManualResetEventSlim(false)
              let waiting =
                  Threading.Tasks.Task.Run(fun () ->
                      started.Set()
                      handle waiter "INSERT INTO tx_equal_secondary VALUES(2,0)")
              Expect.isTrue (started.Wait(TimeSpan.FromSeconds 1.0)) "second insert starts"
              Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 1.0))
                  "equal non-unique secondary values do not block independent primary keys"
              let waiter, second = waiting.Result
              Expect.equal second (Affected 1UL) "second insert succeeds"
              Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "second insert commits"
              Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "first insert commits"

          testCase "an autocommit full-scan delete rechecks the row after a competing commit"
          <| fun _ ->
              for predicate, affected, remaining in
                  [ "id = 1", Affected 1UL, []
                    "n = 0", Affected 0UL, [ [ Some "1"; Some "1" ] ] ] do
                  let store = Fsdb.Storage.create ()
                  let setup = create 1 store
                  handle setup "CREATE TABLE tx_scan_delete_wait (id INT, n INT)" |> ignore
                  handle setup "INSERT INTO tx_scan_delete_wait VALUES (1, 0)" |> ignore
                  let first, _ = handle (create 2 store) "BEGIN"
                  let first, firstUpdate = handle first "UPDATE tx_scan_delete_wait SET n = 1 WHERE id = 1"
                  Expect.equal firstUpdate (Affected 1UL) "the first writer changes the row"
                  use started = new Threading.ManualResetEventSlim(false)
                  let waiting =
                      Threading.Tasks.Task.Run(fun () ->
                          started.Set()
                          handle (create 3 store) ("DELETE FROM tx_scan_delete_wait WHERE " + predicate) |> snd)
                  Expect.isTrue (started.Wait(TimeSpan.FromSeconds 1.0)) "the delete starts"
                  let blocked = not (waiting.Wait(TimeSpan.FromMilliseconds 100.0))
                  Expect.equal (handle first "COMMIT" |> snd) (Affected 0UL) "the update commits"
                  Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 3.0)) "the delete completes after commit"
                  Expect.isTrue blocked "the full-scan delete waits for the row owner"
                  Expect.equal waiting.Result affected "the delete rechecks the committed row"
                  match handle setup "SELECT id, n FROM tx_scan_delete_wait" |> snd with
                  | ResultSet(_, rows) -> Expect.equal rows remaining "the final rows match MySQL 8.4"
                  | result -> failtestf "expected final rows, got %A" result

          testCase "transaction locks on different tables never alias"
          <| fun _ ->
              let stripeCount = 4096

              let stripe name =
                  (StringComparer.OrdinalIgnoreCase.GetHashCode(name) &&& Int32.MaxValue) % stripeCount

              let firstTable, secondTable =
                  [ 0 .. stripeCount ]
                  |> Seq.map (sprintf "tx_lock_namespace_%d")
                  |> Seq.groupBy stripe
                  |> Seq.pick (fun (_, names) ->
                      match names |> Seq.truncate 2 |> Seq.toList with
                      | [ first; second ] -> Some(first, second)
                      | _ -> None)

              let store = Fsdb.Storage.create ()
              let setup = create 1 store
              let setup, _ = handle setup (sprintf "CREATE TABLE %s (id INT PRIMARY KEY)" firstTable)
              let _, _ = handle setup (sprintf "CREATE TABLE %s (id INT PRIMARY KEY)" secondTable)
              let first, _ = handle (create 2 store) "BEGIN"
              let second, _ = handle (create 3 store) "SET innodb_lock_wait_timeout = 1"
              let second, _ = handle second "BEGIN"
              let first, firstInsert = handle first (sprintf "INSERT INTO %s VALUES (1)" firstTable)
              let second, secondInsert = handle second (sprintf "INSERT INTO %s VALUES (1)" secondTable)

              Expect.equal firstInsert (Affected 1UL) "the first table accepts its key"
              Expect.equal secondInsert (Affected 1UL) "the unrelated table does not share the key lock"
              Expect.equal (handle first "COMMIT" |> snd) (Affected 0UL) "the first transaction commits"
              Expect.equal (handle second "COMMIT" |> snd) (Affected 0UL) "the second transaction commits"

          testCase "distinct unique keys with a legacy stripe collision do not block"
          <| fun _ ->
              let stripe key =
                  (StringComparer.Ordinal.GetHashCode(key) &&& Int32.MaxValue) % 4096

              let firstKey, secondKey =
                  [ 0 .. 4096 ]
                  |> Seq.map (sprintf "unique-key-%d")
                  |> Seq.groupBy stripe
                  |> Seq.pick (fun (_, keys) ->
                      match keys |> Seq.truncate 2 |> Seq.toList with
                      | [ first; second ] -> Some(first, second)
                      | _ -> None)

              let store = Fsdb.Storage.create ()
              let first = Fsdb.Storage.beginTransactionContext store
              let second = Fsdb.Storage.beginTransactionContext store

              try
                  Fsdb.Storage.acquireTransactionWriteTargets TimeSpan.Zero first "test" "items" [] [ firstKey ]
                  Fsdb.Storage.acquireTransactionWriteTargets TimeSpan.Zero second "test" "items" [] [ secondKey ]

                  Expect.throwsT<Fsdb.Storage.LockWaitTimeout>
                      (fun () ->
                          Fsdb.Storage.acquireTransactionWriteTargets TimeSpan.Zero second "test" "items" [] [ firstKey ])
                      "an already-owned exact key still blocks another transaction"
              finally
                  Fsdb.Storage.releaseTransactionLocks first
                  Fsdb.Storage.releaseTransactionLocks second

          testCase "a disjoint transaction commit maintains indexes incrementally"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let setup = create 1 store
              let setup, _ = handle setup "CREATE TABLE tx_indexed (id INT PRIMARY KEY, email VARCHAR(64) UNIQUE, category VARCHAR(20), n INT, KEY ix_category (category))"
              let setup, _ = handle setup "INSERT INTO tx_indexed VALUES (1, 'a@example.test', 'new', 0), (2, 'b@example.test', 'new', 0)"
              let first, _ = handle (create 2 store) "BEGIN"
              let second, _ = handle (create 3 store) "BEGIN"
              let first, _ = handle first "UPDATE tx_indexed SET category = 'active', n = 10 WHERE id = 1"
              let second, _ = handle second "UPDATE tx_indexed SET category = 'archived', n = 20 WHERE id = 2"
              let _, firstCommit = handle first "COMMIT"
              Expect.equal firstCommit (Affected 0UL) "the first transaction commits"

              let reindexesBefore = Fsdb.Storage.reindexCallCount ()
              let _, secondCommit = handle second "COMMIT"
              Expect.equal secondCommit (Affected 0UL) "the stale disjoint transaction commits"
              Expect.equal (Fsdb.Storage.reindexCallCount ()) reindexesBefore "the merge preserves the incremental indexes"

              match handle setup "SELECT id, email, category, n FROM tx_indexed ORDER BY id" |> snd with
              | ResultSet(_, [ [ Some "1"; Some "a@example.test"; Some "active"; Some "10" ]; [ Some "2"; Some "b@example.test"; Some "archived"; Some "20" ] ]) -> ()
              | result -> failtestf "expected both indexed rows to remain queryable, got %A" result

              match handle setup "SELECT id FROM tx_indexed WHERE category = 'archived'" |> snd with
              | ResultSet(_, [ [ Some "2" ] ]) -> ()
              | result -> failtestf "expected the merged secondary bucket, got %A" result

          testCase "concurrent transaction identity locks primary-key collations"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let setup, _ = handle (create 1 store) "CREATE TABLE tx_text_key (id VARCHAR(20) PRIMARY KEY)"
              let first, _ = handle (create 2 store) "BEGIN"
              let second, _ = handle (create 3 store) "SET innodb_lock_wait_timeout = 1"
              let second, _ = handle second "BEGIN"
              let first, firstInsert = handle first "INSERT INTO tx_text_key VALUES ('A')"
              let second, secondInsert = handle second "INSERT INTO tx_text_key VALUES ('a')"

              Expect.equal firstInsert (Affected 1UL) "the first spelling claims the collation key"

              match secondInsert with
              | Err(1205, _) -> ()
              | result -> failtestf "expected the collation-equivalent key to wait, got %A" result

              let _, firstCommit = handle first "COMMIT"
              Expect.equal firstCommit (Affected 0UL) "the first spelling commits"
              handle second "ROLLBACK" |> ignore

              match handle setup "SELECT id FROM tx_text_key" |> snd with
              | ResultSet(_, [ [ Some "A" ] ]) -> ()
              | result -> failtestf "expected only the first key to remain, got %A" result

          testCase "concurrent transactions cannot insert the same primary key"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let setup = create 1 store
              let setup, _ = handle setup "CREATE TABLE tx_unique (id INT PRIMARY KEY)"
              let first, _ = handle (create 2 store) "BEGIN"
              let second, _ = handle (create 3 store) "SET innodb_lock_wait_timeout = 1"
              let second, _ = handle second "BEGIN"
              let first, firstInsert = handle first "INSERT INTO tx_unique VALUES (1)"
              let second, secondInsert = handle second "INSERT INTO tx_unique VALUES (1)"

              Expect.equal firstInsert (Affected 1UL) "the first transaction claims the key"

              match secondInsert with
              | Err(1205, _) -> ()
              | result -> failtestf "expected the second insert to wait for the key, got %A" result

              Expect.equal (handle first "COMMIT" |> snd) (Affected 0UL) "the first transaction commits"
              handle second "ROLLBACK" |> ignore

              match handle setup "SELECT id FROM tx_unique" |> snd with
              | ResultSet(_, [ [ Some "1" ] ]) -> ()
              | result -> failtestf "expected one committed primary key, got %A" result

          testCase "a waiting literal replace rebases before it writes"
          <| fun _ ->
              [ "REPLACE INTO tx_replace VALUES (1, %d)"
                "REPLACE INTO tx_replace SET id = 1, v = %d" ]
              |> List.iter (fun replacement ->
                  let replace value = replacement.Replace("%d", string value)
                  let store = Fsdb.Storage.create ()
                  let setup = create 1 store
                  let setup, _ = handle setup "CREATE TABLE tx_replace (id INT PRIMARY KEY, v INT)"
                  let setup, _ = handle setup "INSERT INTO tx_replace VALUES (1, 0)"
                  let first, _ = handle (create 2 store) "BEGIN"
                  let second, _ = handle (create 3 store) "SET innodb_lock_wait_timeout = 5"
                  let second, _ = handle second "BEGIN"
                  let first, firstReplace = handle first (replace 10)
                  Expect.equal firstReplace (Affected 2UL) "the first replacement owns the key"

                  let waiting =
                      Threading.Tasks.Task.Run(fun () -> handle second (replace 20))

                  Expect.isFalse
                      (waiting.Wait(TimeSpan.FromMilliseconds 100.0))
                      "the second replacement waits for the key owner"

                  Expect.equal (handle first "COMMIT" |> snd) (Affected 0UL) "the first replacement commits"
                  Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "the waiting replacement resumes"

                  let second, secondReplace = waiting.GetAwaiter().GetResult()
                  Expect.equal secondReplace (Affected 2UL) "the waiter replaces the committed row"
                  Expect.equal (handle second "COMMIT" |> snd) (Affected 0UL) "the rebased replacement commits"

                  match handle setup "SELECT v FROM tx_replace WHERE id = 1" |> snd with
                  | ResultSet(_, [ [ Some "20" ] ]) -> ()
                  | result -> failtestf "expected the waiting replacement to win, got %A" result)

          testCase "updatable view writes wait and rebase on the physical row"
          <| fun _ ->
              for definition in
                  [ "SELECT id, n FROM tx_view_target"
                    "SELECT t.id, t.n FROM tx_view_target t JOIN tx_view_lookup l ON l.id = t.id" ] do
                  let store = Fsdb.Storage.create ()
                  let setup = create 1 store
                  let setup, _ = handle setup "CREATE TABLE tx_view_target (id INT PRIMARY KEY, n INT)"
                  let setup, _ = handle setup "CREATE TABLE tx_view_lookup (id INT PRIMARY KEY)"
                  let setup, _ = handle setup "INSERT INTO tx_view_target VALUES (1, 0)"
                  let setup, _ = handle setup "INSERT INTO tx_view_lookup VALUES (1)"
                  let setup, _ = handle setup ("CREATE VIEW tx_view_write AS " + definition)
                  let first, _ = handle (create 2 store) "BEGIN"
                  let second, _ = handle (create 3 store) "SET innodb_lock_wait_timeout = 5"
                  let second, _ = handle second "BEGIN"
                  let sql = "UPDATE tx_view_write SET n = n + 1 WHERE id = 1"
                  let first, firstWrite = handle first sql
                  Expect.equal firstWrite (Affected 1UL) "the first view update succeeds"

                  let waiting = Threading.Tasks.Task.Run(fun () -> handle second sql)
                  Expect.isFalse
                      (waiting.Wait(TimeSpan.FromMilliseconds 100.0))
                      "the second view update waits for the physical row owner"

                  Expect.equal (handle first "COMMIT" |> snd) (Affected 0UL) "the first view update commits"
                  Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "the second view update resumes"
                  let second, secondWrite = waiting.GetAwaiter().GetResult()
                  Expect.equal secondWrite (Affected 1UL) "the second view update sees the committed row"
                  Expect.equal (handle second "COMMIT" |> snd) (Affected 0UL) "the second view update commits"

                  match handle setup "SELECT n FROM tx_view_target WHERE id = 1" |> snd with
                  | ResultSet(_, [ [ Some "2" ] ]) -> ()
                  | result -> failtestf "both view increments should be committed, got %A" result

          testCase "joined view updates wait and rebase on the physical row"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let setup = create 1 store
              handle setup "CREATE TABLE tx_joined_view_target (id INT PRIMARY KEY, n INT)" |> ignore
              handle setup "CREATE TABLE tx_joined_view_lookup (id INT PRIMARY KEY)" |> ignore
              handle setup "INSERT INTO tx_joined_view_target VALUES (1, 0)" |> ignore
              handle setup "INSERT INTO tx_joined_view_lookup VALUES (1)" |> ignore
              handle setup "CREATE VIEW tx_joined_view AS SELECT id, n FROM tx_joined_view_target" |> ignore
              let owner, _ = handle (create 2 store) "BEGIN"
              let owner, ownerWrite = handle owner "UPDATE tx_joined_view_target SET n=n+1 WHERE id=1"
              Expect.equal ownerWrite (Affected 1UL) "the owner updates the base row"
              let waiter, _ = handle (create 3 store) "BEGIN"
              let sql =
                  "UPDATE tx_joined_view v JOIN tx_joined_view_lookup l ON l.id=v.id "
                  + "SET v.n=v.n+1 WHERE v.id=1"
              let waiting = Threading.Tasks.Task.Run(fun () -> handle waiter sql)
              Expect.isFalse (waiting.Wait(TimeSpan.FromMilliseconds 100.0)) "the joined view writer waits"
              Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "the owner commits"
              Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "the joined view writer resumes"
              let waiter, result = waiting.GetAwaiter().GetResult()
              Expect.equal result (Affected 1UL) "the joined view writer updates the rebased row"
              Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "the waiter commits"
              match handle setup "SELECT n FROM tx_joined_view_target WHERE id=1" |> snd with
              | ResultSet(_, [ [ Some "2" ] ]) -> ()
              | result -> failtestf "expected both increments, got %A" result

              handle setup
                  "CREATE VIEW tx_joined_renamed AS SELECT id AS public_id, n AS score FROM tx_joined_view_target"
              |> ignore
              let renamedSql =
                  "UPDATE tx_joined_renamed v JOIN tx_joined_view_lookup l ON l.id=v.public_id "
                  + "SET v.score=v.score+1 WHERE v.public_id=1"
              Expect.equal (handle setup renamedSql |> snd) (Affected 1UL) "renamed view columns write through"
              handle setup
                  "CREATE VIEW tx_joined_checked AS SELECT id, n FROM tx_joined_view_target WHERE n>=0 WITH CASCADED CHECK OPTION"
              |> ignore
              let rejectedSql =
                  "UPDATE tx_joined_checked v JOIN tx_joined_view_lookup l ON l.id=v.id "
                  + "SET v.n=-1 WHERE v.id=1"
              match handle setup rejectedSql |> snd with
              | Err(1369, _) -> ()
              | result -> failtestf "expected CHECK OPTION error 1369, got %A" result
              match handle setup "SELECT n FROM tx_joined_view_target WHERE id=1" |> snd with
              | ResultSet(_, [ [ Some "3" ] ]) -> ()
              | result -> failtestf "CHECK OPTION must preserve the prior value, got %A" result

              let bareSql =
                  "UPDATE tx_joined_view v JOIN tx_joined_view_lookup l ON l.id=v.id "
                  + "SET n=n+1 WHERE v.id=1"
              Expect.equal (handle setup bareSql |> snd) (Affected 1UL) "unique bare view column updates"
              handle setup "ALTER TABLE tx_joined_view_lookup ADD COLUMN n INT DEFAULT 0" |> ignore
              match handle setup bareSql |> snd with
              | Err(1052, _) -> ()
              | result -> failtestf "expected ambiguous bare target error 1052, got %A" result
              let ambiguousValueSql =
                  "UPDATE tx_joined_view v JOIN tx_joined_view_lookup l ON l.id=v.id "
                  + "SET v.n=n+1 WHERE v.id=1"
              match handle setup ambiguousValueSql |> snd with
              | Err(1052, _) -> ()
              | result -> failtestf "expected ambiguous value error 1052, got %A" result

          testCase "joined view update checks the caller's outer join reads"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let root = create 1 store
              handle root "CREATE TABLE tx_secure_view_target (id INT PRIMARY KEY, n INT)" |> ignore
              handle root "CREATE TABLE tx_secure_view_lookup (id INT PRIMARY KEY)" |> ignore
              handle root "INSERT INTO tx_secure_view_target VALUES (1, 0)" |> ignore
              handle root "INSERT INTO tx_secure_view_lookup VALUES (1)" |> ignore
              handle root "CREATE VIEW tx_secure_view AS SELECT id, n FROM tx_secure_view_target" |> ignore
              handle root "CREATE USER view_writer" |> ignore
              handle root "GRANT SELECT, UPDATE ON fsdb.tx_secure_view TO view_writer" |> ignore
              let writer = { create 2 store with User = "view_writer" }
              let sql =
                  "UPDATE tx_secure_view v JOIN tx_secure_view_lookup l ON l.id=v.id "
                  + "SET v.n=v.n+1 WHERE v.id=1"
              match handle writer sql |> snd with
              | Err(1143, _) | Err(1142, _) -> ()
              | result -> failtestf "expected denied outer join read, got %A" result
              handle root "GRANT SELECT ON fsdb.tx_secure_view_lookup TO view_writer" |> ignore
              Expect.equal (handle writer sql |> snd) (Affected 1UL) "granted lookup read permits the update"

          testCase "recursive CTE joined view updates wait and rebase on the physical row"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let setup = create 1 store
              handle setup "CREATE TABLE tx_recursive_target(id INT PRIMARY KEY,n INT)" |> ignore
              handle setup "INSERT INTO tx_recursive_target VALUES(1,0),(2,0),(3,0)" |> ignore
              handle setup
                  ("CREATE VIEW tx_recursive_view AS WITH RECURSIVE "
                   + "seq(k) AS (SELECT 1 UNION ALL SELECT k+1 FROM seq WHERE k<3), "
                   + "doubled AS (SELECT k,k*2 AS v FROM seq) "
                   + "SELECT t.id,t.n FROM doubled d JOIN tx_recursive_target t ON t.id=d.k")
              |> ignore
              let owner, _ = handle (create 2 store) "BEGIN"
              let owner, ownerWrite = handle owner "UPDATE tx_recursive_target SET n=n+1 WHERE id=2"
              Expect.equal ownerWrite (Affected 1UL) "owner updates the physical row"
              let waiter, _ = handle (create 3 store) "BEGIN"
              let waiting =
                  Threading.Tasks.Task.Run(fun () ->
                      handle waiter "UPDATE tx_recursive_view SET n=n+1 WHERE id=2")
              Expect.isFalse (waiting.Wait(TimeSpan.FromMilliseconds 100.0)) "recursive view writer waits"
              Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "owner commits"
              Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "recursive view writer resumes"
              let waiter, result = waiting.GetAwaiter().GetResult()
              Expect.equal result (Affected 1UL) "recursive view writer updates the rebased row"
              Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "waiter commits"
              match handle setup "SELECT n FROM tx_recursive_target WHERE id=2" |> snd with
              | ResultSet(_, [ [ Some "2" ] ]) -> ()
              | result -> failtestf "expected both recursive-view increments, got %A" result

          testCase "nested joined view updates wait for the physical target"
          <| fun _ ->
              for fromClause, assignment, viewPosition in
                  [ for fromClause, assignment in
                        [ "tx_nested_target t JOIN tx_nested_internal l ON l.id=t.id", "v.n=v.n+1"
                          "tx_nested_internal l JOIN tx_nested_target t ON l.id=t.id", "v.n=v.n+1"
                          "tx_nested_internal l JOIN tx_nested_target t ON l.id=t.id", "n=n+1" ] do
                        for position in 1..3 do
                            yield fromClause, assignment, position ] do
                  let store = Fsdb.Storage.create ()
                  let setup = create 1 store
                  handle setup "CREATE TABLE tx_nested_target (id INT PRIMARY KEY, n INT)" |> ignore
                  handle setup "CREATE TABLE tx_nested_internal (id INT PRIMARY KEY)" |> ignore
                  handle setup "CREATE TABLE tx_nested_outer (id INT PRIMARY KEY)" |> ignore
                  handle setup "CREATE TABLE tx_nested_other (id INT PRIMARY KEY)" |> ignore
                  handle setup "INSERT INTO tx_nested_target VALUES (1, 0)" |> ignore
                  handle setup "INSERT INTO tx_nested_internal VALUES (1)" |> ignore
                  handle setup "INSERT INTO tx_nested_outer VALUES (1)" |> ignore
                  handle setup "INSERT INTO tx_nested_other VALUES (1)" |> ignore
                  handle setup ("CREATE VIEW tx_nested_view AS SELECT t.id, t.n FROM " + fromClause)
                  |> ignore
                  let owner, _ = handle (create 2 store) "BEGIN"
                  let owner, ownerWrite = handle owner "UPDATE tx_nested_target SET n=n+1 WHERE id=1"
                  Expect.equal ownerWrite (Affected 1UL) "the owner updates the base row"
                  let waiter, _ = handle (create 3 store) "BEGIN"
                  let joinedSource viewName =
                      if viewPosition = 1 then
                          viewName + " v JOIN tx_nested_outer x ON x.id=v.id"
                      elif viewPosition = 2 then
                          "tx_nested_outer x JOIN " + viewName + " v ON x.id=v.id"
                      else
                          "tx_nested_outer x JOIN tx_nested_other y ON y.id=x.id JOIN "
                          + viewName + " v ON v.id=y.id"
                  let sql =
                      "UPDATE " + joinedSource "tx_nested_view" + " "
                      + "SET " + assignment + " WHERE v.id=1"
                  let waiting = Threading.Tasks.Task.Run(fun () -> handle waiter sql)
                  if waiting.Wait(TimeSpan.FromMilliseconds 100.0) then
                      let _, result = waiting.Result
                      failtestf "nested joined writer should wait for %s, got %A" sql result
                  Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "the owner commits"
                  Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "the joined writer resumes"
                  let waiter, result = waiting.GetAwaiter().GetResult()
                  Expect.equal result (Affected 1UL) "the joined writer updates the rebased row"
                  Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) ("the waiter commits: " + sql)
                  match handle setup "SELECT n FROM tx_nested_target WHERE id=1" |> snd with
                  | ResultSet(_, [ [ Some "2" ] ]) -> ()
                  | result -> failtestf "expected both increments, got %A" result

                  handle setup
                      ("CREATE VIEW tx_nested_checked AS SELECT t.id,t.n FROM "
                       + fromClause
                       + " WITH CASCADED CHECK OPTION")
                  |> ignore
                  let rejectedSql =
                      "UPDATE " + joinedSource "tx_nested_checked" + " "
                      + "SET v.id=2 WHERE v.id=1"
                  match handle setup rejectedSql |> snd with
                  | Err(1369, _) -> ()
                  | result -> failtestf "expected nested CHECK OPTION error 1369, got %A" result
                  match handle setup "SELECT id,n FROM tx_nested_target" |> snd with
                  | ResultSet(_, [ [ Some "1"; Some "2" ] ]) -> ()
                  | result -> failtestf "CHECK OPTION must preserve the target, got %A" result

                  if assignment = "n=n+1" then
                      handle setup "ALTER TABLE tx_nested_outer ADD COLUMN n INT DEFAULT 0" |> ignore
                      match handle setup sql |> snd with
                      | Err(1052, _) -> ()
                      | result -> failtestf "expected ambiguous bare n error 1052, got %A" result

          testCase "natural right join preserves a later view after dependent JSON_TABLE"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let session = create 1 store
              for sql in
                  [ "CREATE TABLE tx_json_a(id INT PRIMARY KEY,n INT)"
                    "CREATE TABLE tx_json_b(id INT PRIMARY KEY,n INT)"
                    "CREATE TABLE tx_json_link(id INT PRIMARY KEY)"
                    "INSERT INTO tx_json_a VALUES(1,10)"
                    "INSERT INTO tx_json_b VALUES(1,20),(3,30)"
                    "INSERT INTO tx_json_link VALUES(1),(3)"
                    "CREATE VIEW tx_json_va AS SELECT a.id,a.n,l.id AS link_id FROM tx_json_a a JOIN tx_json_link l ON a.id=l.id"
                    "CREATE VIEW tx_json_vb AS SELECT b.id,b.n AS bonus,l.id AS link_id FROM tx_json_b b JOIN tx_json_link l ON b.id=l.id" ] do
                  match handle session sql |> snd with
                  | Err(code, message) -> failtestf "setup failed: %s (%d %s)" sql code message
                  | _ -> ()
              let prefix =
                  "WITH c AS (SELECT id FROM tx_json_link) UPDATE c NATURAL LEFT JOIN tx_json_va va "
                  + "JOIN JSON_TABLE(JSON_ARRAY(va.link_id),'$[*]' COLUMNS(bridge INT PATH '$')) j "
                  + "ON j.bridge=va.link_id NATURAL RIGHT JOIN tx_json_vb vb "
                  + "SET va.n=va.n+1,vb.bonus=vb.bonus+1 "
              Expect.equal (handle session (prefix + "WHERE id=3") |> snd) (Affected 1UL)
                  "bare merged id belongs to the right-preserved view"
              match handle session "SELECT n FROM tx_json_b WHERE id=3" |> snd with
              | ResultSet(_, [ [ Some "31" ] ]) -> ()
              | result -> failtestf "expected the preserved view's physical row to change, got %A" result
              Expect.equal (handle session (prefix + "WHERE c.id=3") |> snd) (Affected 0UL)
                  "the null-extended left owner does not match"

          testCase "joined UPDATE writes two distinct updatable views"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let session = create 1 store
              handle session "CREATE TABLE tx_dual_a(id INT PRIMARY KEY,n INT)" |> ignore
              handle session "CREATE TABLE tx_dual_b(id INT PRIMARY KEY,n INT)" |> ignore
              handle session "CREATE TABLE tx_dual_link(id INT PRIMARY KEY)" |> ignore
              handle session "INSERT INTO tx_dual_a VALUES(1,10)" |> ignore
              handle session "INSERT INTO tx_dual_b VALUES(1,20)" |> ignore
              handle session "INSERT INTO tx_dual_link VALUES(1)" |> ignore
              handle session "CREATE VIEW tx_dual_va AS SELECT a.id,a.n,l.id AS link_id FROM tx_dual_a a JOIN tx_dual_link l ON a.id=l.id WHERE l.id=1" |> ignore
              handle session "CREATE VIEW tx_dual_vb AS SELECT b.id,b.n,l.id AS link_id FROM tx_dual_b b JOIN tx_dual_link l ON b.id=l.id" |> ignore
              let sql =
                  "UPDATE tx_dual_va va JOIN tx_dual_vb vb ON va.link_id=vb.link_id "
                  + "SET va.n=va.n+1,vb.n=vb.n+1"
              Expect.equal (handle session sql |> snd) (Affected 2UL) "both view targets update"
              match handle session "SELECT a.n,b.n FROM tx_dual_a a JOIN tx_dual_b b ON a.id=b.id" |> snd with
              | ResultSet(_, [ [ Some "11"; Some "21" ] ]) -> ()
              | result -> failtestf "expected both physical view targets to change, got %A" result
              Expect.equal
                  (handle session
                      ("CREATE VIEW tx_dual_vb_unique AS SELECT b.id,b.n AS bonus,l.id AS link_id "
                       + "FROM tx_dual_b b JOIN tx_dual_link l ON b.id=l.id") |> snd)
                  (Affected 0UL)
                  "second view exposes a unique bare assignment"
              let bareSecondView delta =
                  "UPDATE tx_dual_va va LEFT JOIN tx_dual_vb_unique vb ON va.link_id=vb.link_id "
                  + "SET bonus=bonus" + delta + " WHERE vb.id=1"
              Expect.equal (handle session (bareSecondView "+1") |> snd) (Affected 1UL)
                  "bare assignment updates only the second writable view"
              match handle session "SELECT n FROM tx_dual_b WHERE id=1" |> snd with
              | ResultSet(_, [ [ Some "22" ] ]) -> ()
              | result -> failtestf "expected second view's physical row to change, got %A" result
              Expect.equal (handle session (bareSecondView "-1") |> snd) (Affected 1UL)
                  "bare assignment restores second view's physical row"
              Expect.equal
                  (handle session
                      "CREATE VIEW tx_dual_read_counts AS SELECT id,COUNT(*) AS hits FROM tx_dual_link GROUP BY id" |> snd)
                  (Affected 0UL)
                  "aggregate read-only view creates"
              let aggregateFirst delta =
                  "UPDATE tx_dual_read_counts rc JOIN tx_dual_vb_unique vb ON rc.id=vb.link_id "
                  + "SET bonus=bonus" + delta + " WHERE vb.id=1"
              Expect.equal (handle session (aggregateFirst "+1") |> snd) (Affected 1UL)
                  "later writable view updates after aggregate source"
              Expect.equal (handle session (aggregateFirst "-1") |> snd) (Affected 1UL)
                  "aggregate-first update restores later view row"
              let cteFirst delta =
                  "WITH c AS (SELECT id FROM tx_dual_link) "
                  + "UPDATE c JOIN tx_dual_va va ON c.id=va.link_id "
                  + "SET va.n=va.n" + delta + " WHERE c.id=1"
              Expect.equal (handle session (cteFirst "+1") |> snd) (Affected 1UL)
                  "CTE-first update reaches the later writable view"
              Expect.equal (handle session (cteFirst "-1") |> snd) (Affected 1UL)
                  "CTE-first update restores the view row"
              let cteFirstTwoViews delta =
                  "WITH c AS (SELECT id FROM tx_dual_link) "
                  + "UPDATE c JOIN tx_dual_va va ON c.id=va.link_id "
                  + "JOIN tx_dual_vb vb ON va.link_id=vb.link_id "
                  + "SET va.n=va.n" + delta + ",vb.n=vb.n" + delta + " WHERE c.id=1"
              Expect.equal (handle session (cteFirstTwoViews "+1") |> snd) (Affected 2UL)
                  "CTE-first update reaches both later writable views"
              Expect.equal (handle session (cteFirstTwoViews "-1") |> snd) (Affected 2UL)
                  "CTE-first update restores both view rows"
              for source in
                  [ "WITH c AS (SELECT id FROM tx_dual_link) UPDATE c "
                    + "JOIN LATERAL (SELECT c.id AS link_id) q ON TRUE "
                    + "JOIN tx_dual_va va ON q.link_id=va.link_id "
                    + "JOIN LATERAL (SELECT va.link_id AS next_id) r ON TRUE "
                    + "JOIN tx_dual_vb vb ON r.next_id=vb.link_id"
                    "WITH c AS (SELECT id FROM tx_dual_link) UPDATE c "
                    + "JOIN tx_dual_va va ON c.id=va.link_id "
                    + "JOIN JSON_TABLE(JSON_ARRAY(va.link_id),'$[*]' COLUMNS(next_id INT PATH '$')) r ON TRUE "
                    + "JOIN tx_dual_vb vb ON r.next_id=vb.link_id" ] do
                  let update delta =
                      source + " SET va.n=va.n" + delta + ",vb.n=vb.n" + delta + " WHERE c.id=1"
                  Expect.equal (handle session (update "+1") |> snd) (Affected 2UL)
                      "dependent source reaches both writable views"
                  Expect.equal (handle session (update "-1") |> snd) (Affected 2UL)
                      "dependent source restores both view rows"
              let shadowedLateral =
                  "WITH c AS (SELECT id FROM tx_dual_link) UPDATE c "
                  + "JOIN tx_dual_va va ON c.id=va.link_id "
                  + "JOIN LATERAL (SELECT va.link_id AS next_id FROM (SELECT 99 AS link_id) va) r ON TRUE "
                  + "JOIN tx_dual_vb vb ON r.next_id=vb.link_id "
                  + "SET va.n=va.n+1,vb.n=vb.n+1 WHERE c.id=1"
              Expect.equal (handle session shadowedLateral |> snd) (Affected 0UL)
                  "the lateral body's local va alias shadows the writable view"
              let aggregateFirstTwoViews delta =
                  "UPDATE tx_dual_read_counts rc JOIN tx_dual_va va ON rc.id=va.link_id "
                  + "LEFT JOIN tx_dual_vb vb ON va.link_id=vb.link_id "
                  + "SET va.n=va.n" + delta + ",vb.n=vb.n" + delta + " WHERE rc.id=1"
              Expect.equal (handle session (aggregateFirstTwoViews "+1") |> snd) (Affected 2UL)
                  "aggregate-first source can update two later writable views"
              Expect.equal (handle session (aggregateFirstTwoViews "-1") |> snd) (Affected 2UL)
                  "aggregate-first two-view update restores both rows"
              let aggregateFirstOnlySecond delta =
                  "UPDATE tx_dual_read_counts rc JOIN tx_dual_va va ON rc.id=va.link_id "
                  + "LEFT JOIN tx_dual_vb vb ON va.link_id=vb.link_id "
                  + "SET vb.n=vb.n" + delta + " WHERE rc.id=1"
              Expect.equal (handle session (aggregateFirstOnlySecond "+1") |> snd) (Affected 1UL)
                  "aggregate and unassigned view precede a writable view"
              Expect.equal (handle session (aggregateFirstOnlySecond "-1") |> snd) (Affected 1UL)
                  "later writable view restores its row"
              Expect.equal
                  (handle session
                      "UPDATE tx_dual_vb vb JOIN tx_dual_va va ON va.id=vb.id SET vb.n=vb.n+1,va.n=va.n+1" |> snd)
                  (Affected 2UL)
                  "reversed view order updates both targets"
              handle session
                  ("CREATE VIEW tx_dual_checked AS SELECT a.id,a.n FROM tx_dual_a a "
                   + "JOIN tx_dual_link l ON a.id=l.id WITH CASCADED CHECK OPTION")
              |> ignore
              match handle session
                  ("UPDATE tx_dual_checked vc JOIN tx_dual_vb vb ON vc.id=vb.id "
                   + "SET vc.id=2,vb.n=vb.n+1") |> snd with
              | Err(1369, _) -> ()
              | result -> failtestf "expected joined view CHECK OPTION error, got %A" result
              match handle session "SELECT a.id,a.n,b.n FROM tx_dual_a a JOIN tx_dual_b b ON a.id=b.id" |> snd with
              | ResultSet(_, [ [ Some "1"; Some "12"; Some "22" ] ]) -> ()
              | result -> failtestf "CHECK OPTION must preserve both targets, got %A" result
              handle session
                  ("CREATE VIEW tx_dual_vb_same AS SELECT a.id,a.n FROM tx_dual_b a "
                   + "JOIN tx_dual_link lb ON a.id=lb.id")
              |> ignore
              Expect.equal
                  (handle session
                      ("UPDATE tx_dual_va va JOIN tx_dual_vb_same vb ON va.id=vb.id "
                       + "SET va.n=va.n+1,vb.n=vb.n+1") |> snd)
                  (Affected 2UL)
                  "two view-local physical targets may share alias a"
              match handle session "SELECT a.n,b.n FROM tx_dual_a a JOIN tx_dual_b b ON a.id=b.id" |> snd with
              | ResultSet(_, [ [ Some "13"; Some "23" ] ]) -> ()
              | result -> failtestf "expected both same-alias view targets to change, got %A" result
              Expect.equal
                  (handle session
                      ("UPDATE tx_dual_vb_same vb JOIN tx_dual_va va ON va.id=vb.id "
                       + "SET vb.n=vb.n+1,va.n=va.n+1") |> snd)
                  (Affected 2UL)
                  "reversed same-alias target order updates both views"
              match handle session
                  ("UPDATE tx_dual_checked vc JOIN tx_dual_vb_same vb ON vc.id=vb.id "
                   + "SET vc.id=2,vb.n=vb.n+1") |> snd with
              | Err(1369, _) -> ()
              | result -> failtestf "expected renamed target CHECK OPTION error, got %A" result
              match handle session "SELECT a.id,a.n,b.n FROM tx_dual_a a JOIN tx_dual_b b ON a.id=b.id" |> snd with
              | ResultSet(_, [ [ Some "1"; Some "14"; Some "24" ] ]) -> ()
              | result -> failtestf "renamed target CHECK OPTION must preserve both rows, got %A" result
              for sql in
                  [ "CREATE VIEW tx_dual_va_derived AS SELECT a.id,a.n,r.id AS link_id FROM tx_dual_a a JOIN (SELECT id FROM tx_dual_link) r ON a.id=r.id"
                    "CREATE VIEW tx_dual_vb_derived AS SELECT b.id,b.n,r.id AS link_id FROM tx_dual_b b JOIN (SELECT id FROM tx_dual_link) r ON b.id=r.id" ] do
                  match handle session sql |> snd with
                  | Err(code, message) -> failtestf "expected derived view creation, got %d: %s" code message
                  | _ -> ()
              for name in [ "tx_dual_va_derived"; "tx_dual_vb_derived" ] do
                  match handle session ("UPDATE " + name + " SET n=n WHERE id=1") |> snd with
                  | Err(code, message) -> failtestf "expected standalone derived view update for %s, got %d: %s" name code message
                  | _ -> ()
              Expect.equal
                  (handle session
                      ("UPDATE tx_dual_va_derived va JOIN tx_dual_vb_derived vb ON va.link_id=vb.link_id "
                       + "SET va.n=va.n+1,vb.n=vb.n+1") |> snd)
                  (Affected 2UL)
                  "two derived read sources may share view-local alias r"
              match handle session "SELECT a.n,b.n FROM tx_dual_a a JOIN tx_dual_b b ON a.id=b.id" |> snd with
              | ResultSet(_, [ [ Some "15"; Some "25" ] ]) -> ()
              | result -> failtestf "expected both derived-source view targets to change, got %A" result
              Expect.equal
                  (handle session
                      ("UPDATE tx_dual_vb_derived vb JOIN tx_dual_va_derived va ON va.id=vb.id "
                       + "SET vb.n=vb.n+1,va.n=va.n+1") |> snd)
                  (Affected 2UL)
                  "reversed derived-source view order updates both targets"
              match handle session "SELECT a.n,b.n FROM tx_dual_a a JOIN tx_dual_b b ON a.id=b.id" |> snd with
              | ResultSet(_, [ [ Some "16"; Some "26" ] ]) -> ()
              | result -> failtestf "expected reversed derived-source view targets to change, got %A" result
              for sql in
                  [ "CREATE VIEW tx_dual_va_grouped AS SELECT a.id,a.n,r.id AS link_id FROM tx_dual_a a JOIN (SELECT id,COUNT(*) AS hits FROM tx_dual_link GROUP BY id) r ON a.id=r.id"
                    "CREATE VIEW tx_dual_vb_grouped AS SELECT b.id,b.n,r.id AS link_id FROM tx_dual_b b JOIN (SELECT id,COUNT(*) AS hits FROM tx_dual_link GROUP BY id) r ON b.id=r.id" ] do
                  match handle session sql |> snd with
                  | Affected 0UL -> ()
                  | result -> failtestf "expected grouped read-source view creation, got %A" result
              for source, expected in
                  [ "tx_dual_va_grouped va JOIN tx_dual_vb_grouped vb ON va.link_id=vb.link_id", [ Some "17"; Some "27" ]
                    "tx_dual_vb_grouped vb JOIN tx_dual_va_grouped va ON va.id=vb.id", [ Some "18"; Some "28" ] ] do
                  let update = "UPDATE " + source + " SET va.n=va.n+1,vb.n=vb.n+1"
                  Expect.equal (handle session update |> snd) (Affected 2UL) "grouped read sources keep both views writable"
                  match handle session "SELECT a.n,b.n FROM tx_dual_a a JOIN tx_dual_b b ON a.id=b.id" |> snd with
                  | ResultSet(_, [ row ]) -> Expect.equal row expected "both grouped view targets update"
                  | result -> failtestf "expected grouped view target rows, got %A" result
              for sql in
                  [ "CREATE VIEW tx_dual_va_grouped_lateral AS SELECT a.id,a.n,q.link_id FROM tx_dual_a a JOIN (SELECT id,COUNT(*) AS hits FROM tx_dual_link GROUP BY id) r ON a.id=r.id JOIN LATERAL (SELECT r.id AS link_id) q ON TRUE"
                    "CREATE VIEW tx_dual_vb_grouped_lateral AS SELECT b.id,b.n,q.link_id FROM tx_dual_b b JOIN (SELECT id,COUNT(*) AS hits FROM tx_dual_link GROUP BY id) r ON b.id=r.id JOIN LATERAL (SELECT r.id AS link_id) q ON TRUE" ] do
                  match handle session sql |> snd with
                  | Affected 0UL -> ()
                  | result -> failtestf "expected grouped lateral view creation, got %A" result
              for source, expected in
                  [ "tx_dual_va_grouped_lateral va JOIN tx_dual_vb_grouped_lateral vb ON va.link_id=vb.link_id", [ Some "19"; Some "29" ]
                    "tx_dual_vb_grouped_lateral vb JOIN tx_dual_va_grouped_lateral va ON va.id=vb.id", [ Some "20"; Some "30" ] ] do
                  let update = "UPDATE " + source + " SET va.n=va.n+1,vb.n=vb.n+1"
                  Expect.equal (handle session update |> snd) (Affected 2UL) "dependent grouped sources keep both views writable"
                  match handle session "SELECT a.n,b.n FROM tx_dual_a a JOIN tx_dual_b b ON a.id=b.id" |> snd with
                  | ResultSet(_, [ row ]) -> Expect.equal row expected "both grouped lateral view targets update"
                  | result -> failtestf "expected grouped lateral target rows, got %A" result
              let checkedGrouped =
                  "CREATE VIEW tx_dual_va_grouped_checked AS SELECT a.id,a.n,q.link_id FROM tx_dual_a a "
                  + "JOIN (SELECT id,COUNT(*) AS hits FROM tx_dual_link GROUP BY id) r ON a.id=r.id "
                  + "JOIN LATERAL (SELECT r.id AS link_id) q ON TRUE "
                  + "WHERE a.id=1 WITH CASCADED CHECK OPTION"
              Expect.equal (handle session checkedGrouped |> snd) (Affected 0UL) "grouped lateral checked view creates"
              match handle session
                  ("UPDATE tx_dual_va_grouped_checked va JOIN tx_dual_vb_grouped_lateral vb "
                   + "ON va.link_id=vb.link_id SET va.id=2,vb.n=vb.n+1") |> snd with
              | Err(1369, _) -> ()
              | result -> failtestf "expected grouped lateral CHECK OPTION error, got %A" result
              match handle session "SELECT a.id,a.n,b.n FROM tx_dual_a a JOIN tx_dual_b b ON a.id=b.id" |> snd with
              | ResultSet(_, [ [ Some "1"; Some "20"; Some "30" ] ]) -> ()
              | result -> failtestf "grouped lateral CHECK OPTION must preserve both targets, got %A" result
              let owner, _ = handle (create 10 store) "BEGIN"
              let owner, held = handle owner "UPDATE tx_dual_a SET n=n+10 WHERE id=1"
              Expect.equal held (Affected 1UL) "the owner holds the first grouped view target"
              let waiter, _ = handle (create 11 store) "BEGIN"
              use started = new Threading.ManualResetEventSlim(false)
              let waiting =
                  Threading.Tasks.Task.Run(fun () ->
                      started.Set()
                      handle waiter
                          ("UPDATE tx_dual_va_grouped_lateral va JOIN tx_dual_vb_grouped_lateral vb "
                           + "ON va.link_id=vb.link_id SET va.n=va.n+1,vb.n=vb.n+1"))
              Expect.isTrue (started.Wait(TimeSpan.FromSeconds 1.0)) "grouped view writer starts"
              Expect.isFalse (waiting.Wait(TimeSpan.FromMilliseconds 100.0)) "grouped view writer waits for the held row"
              Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "the owner commits"
              Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "grouped view writer resumes"
              let waiter, result = waiting.Result
              Expect.equal result (Affected 2UL) "both grouped view targets rebase"
              Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "grouped view writer commits"
              match handle session "SELECT a.n,b.n FROM tx_dual_a a JOIN tx_dual_b b ON a.id=b.id" |> snd with
              | ResultSet(_, [ [ Some "31"; Some "31" ] ]) -> ()
              | result -> failtestf "expected both rebased grouped view values, got %A" result
              Expect.equal (handle session "INSERT INTO tx_dual_b VALUES(3,40)" |> snd) (Affected 1UL) "unmatched right view row creates"
              Expect.equal (handle session "INSERT INTO tx_dual_link VALUES(3)" |> snd) (Affected 1UL) "unmatched right view link creates"
              let rightOwner, _ = handle (create 12 store) "BEGIN"
              let rightOwner, heldRight = handle rightOwner "UPDATE tx_dual_b SET n=n+10 WHERE id=3"
              Expect.equal heldRight (Affected 1UL) "owner holds the right-only physical target"
              let rightWaiter, _ = handle (create 13 store) "BEGIN"
              use rightStarted = new Threading.ManualResetEventSlim(false)
              let rightWaiting =
                  Threading.Tasks.Task.Run(fun () ->
                      rightStarted.Set()
                      handle rightWaiter
                          ("UPDATE tx_dual_va_grouped_lateral va RIGHT JOIN tx_dual_vb_grouped_lateral vb "
                           + "ON va.link_id=vb.link_id SET va.n=va.n+1,vb.n=vb.n+1 WHERE vb.id=3"))
              Expect.isTrue (rightStarted.Wait(TimeSpan.FromSeconds 1.0)) "right-only view writer starts"
              Expect.isFalse (rightWaiting.Wait(TimeSpan.FromMilliseconds 100.0)) "right-only view writer waits for held row"
              Expect.equal (handle rightOwner "COMMIT" |> snd) (Affected 0UL) "right-row owner commits"
              Expect.isTrue (rightWaiting.Wait(TimeSpan.FromSeconds 5.0)) "right-only view writer resumes"
              let rightWaiter, rightResult = rightWaiting.Result
              Expect.equal rightResult (Affected 1UL) "right-only physical row rebases"
              Expect.equal (handle rightWaiter "COMMIT" |> snd) (Affected 0UL) "right-only view writer commits"
              match handle session "SELECT n FROM tx_dual_b WHERE id=3" |> snd with
              | ResultSet(_, [ [ Some "51" ] ]) -> ()
              | result -> failtestf "expected rebased right-only row, got %A" result
              Expect.equal (handle session "DELETE FROM tx_dual_b WHERE id=3" |> snd) (Affected 1UL) "right-only test row removes"
              Expect.equal (handle session "DELETE FROM tx_dual_link WHERE id=3" |> snd) (Affected 1UL) "right-only test link removes"
              handle session "UPDATE tx_dual_a SET n=16" |> ignore
              handle session "UPDATE tx_dual_b SET n=26" |> ignore
              for sql in
                  [ "CREATE VIEW tx_dual_va_lateral AS SELECT a.id,a.n,r.link_id FROM tx_dual_a a JOIN LATERAL (SELECT a.id AS link_id) r ON TRUE"
                    "CREATE VIEW tx_dual_vb_lateral AS SELECT b.id,b.n,r.link_id FROM tx_dual_b b JOIN LATERAL (SELECT b.id AS link_id) r ON TRUE" ] do
                  match handle session sql |> snd with
                  | Affected 0UL -> ()
                  | result -> failtestf "expected lateral view creation, got %A" result
              for name in [ "tx_dual_va_lateral"; "tx_dual_vb_lateral" ] do
                  match handle session ("SELECT id,n,link_id FROM " + name) |> snd with
                  | ResultSet(_, [ [ Some "1"; Some _; Some "1" ] ]) -> ()
                  | result -> failtestf "expected lateral view rows for %s, got %A" name result
                  match handle session ("UPDATE " + name + " SET n=n WHERE id=1") |> snd with
                  | Affected 0UL -> ()
                  | result -> failtestf "expected standalone lateral view update for %s, got %A" name result
              for source, left, right in
                  [ "tx_dual_va_lateral va JOIN tx_dual_vb_lateral vb ON va.link_id=vb.link_id", "17", "27"
                    "tx_dual_vb_lateral vb JOIN tx_dual_va_lateral va ON va.id=vb.id", "18", "28" ] do
                  Expect.equal
                      (handle session ("UPDATE " + source + " SET va.n=va.n+1,vb.n=vb.n+1") |> snd)
                      (Affected 2UL)
                      "two lateral read sources may share view-local alias r"
                  match handle session "SELECT a.n,b.n FROM tx_dual_a a JOIN tx_dual_b b ON a.id=b.id" |> snd with
                  | ResultSet(_, [ [ Some actualLeft; Some actualRight ] ]) ->
                      Expect.equal (actualLeft, actualRight) (left, right)
                          "both lateral-source view targets change"
                  | result -> failtestf "expected lateral-source view targets, got %A" result
              for sql in
                  [ "CREATE VIEW tx_dual_va_json AS SELECT a.id,a.n,r.link_id FROM tx_dual_a a JOIN JSON_TABLE(CONCAT('[',a.id,']'),'$[*]' COLUMNS(link_id INT PATH '$')) r ON TRUE"
                    "CREATE VIEW tx_dual_vb_json AS SELECT b.id,b.n,r.link_id FROM tx_dual_b b JOIN JSON_TABLE(CONCAT('[',b.id,']'),'$[*]' COLUMNS(link_id INT PATH '$')) r ON TRUE" ] do
                  match handle session sql |> snd with
                  | Affected 0UL -> ()
                  | result -> failtestf "expected JSON_TABLE view creation, got %A" result
              for source, left, right in
                  [ "tx_dual_va_json va JOIN tx_dual_vb_json vb ON va.link_id=vb.link_id", "19", "29"
                    "tx_dual_vb_json vb JOIN tx_dual_va_json va ON va.id=vb.id", "20", "30" ] do
                  Expect.equal
                      (handle session ("UPDATE " + source + " SET va.n=va.n+1,vb.n=vb.n+1") |> snd)
                      (Affected 2UL)
                      "two JSON_TABLE read sources may share view-local alias r"
                  match handle session "SELECT a.n,b.n FROM tx_dual_a a JOIN tx_dual_b b ON a.id=b.id" |> snd with
                  | ResultSet(_, [ [ Some actualLeft; Some actualRight ] ]) ->
                      Expect.equal (actualLeft, actualRight) (left, right)
                          "both JSON_TABLE-source view targets change"
                  | result -> failtestf "expected JSON_TABLE-source view targets, got %A" result
              match handle session
                  "CREATE VIEW tx_dual_vb_lateral_same AS SELECT a.id,a.n,r.link_id FROM tx_dual_b a JOIN LATERAL (SELECT a.id AS link_id) r ON TRUE"
                  |> snd with
              | Affected 0UL -> ()
              | result -> failtestf "expected same-base-alias lateral view, got %A" result
              for source, left, right in
                  [ "tx_dual_va_lateral va JOIN tx_dual_vb_lateral_same vb ON va.link_id=vb.link_id", "21", "31"
                    "tx_dual_vb_lateral_same vb JOIN tx_dual_va_lateral va ON va.id=vb.id", "22", "32" ] do
                  Expect.equal
                      (handle session ("UPDATE " + source + " SET va.n=va.n+1,vb.n=vb.n+1") |> snd)
                      (Affected 2UL)
                      "writable base and dependent lateral aliases stay view-local"
                  match handle session "SELECT a.n,b.n FROM tx_dual_a a JOIN tx_dual_b b ON a.id=b.id" |> snd with
                  | ResultSet(_, [ [ Some actualLeft; Some actualRight ] ]) ->
                      Expect.equal (actualLeft, actualRight) (left, right)
                          "both same-alias lateral targets change"
                  | result -> failtestf "expected same-alias lateral targets, got %A" result
              match handle session
                  ("CREATE VIEW tx_dual_checked_lateral AS SELECT a.id,a.n,r.link_id FROM tx_dual_a a "
                   + "JOIN LATERAL (SELECT a.id AS link_id) r ON TRUE WHERE a.id=1 "
                   + "WITH CASCADED CHECK OPTION")
                  |> snd with
              | Affected 0UL -> ()
              | result -> failtestf "expected checked lateral view creation, got %A" result
              match handle session
                  ("UPDATE tx_dual_checked_lateral va JOIN tx_dual_vb_lateral_same vb "
                   + "ON va.link_id=vb.link_id SET va.id=2,vb.n=vb.n+1") |> snd with
              | Err(1369, _) -> ()
              | result -> failtestf "expected dependent CHECK OPTION error 1369, got %A" result
              match handle session "SELECT a.id,a.n,b.n FROM tx_dual_a a JOIN tx_dual_b b ON a.id=b.id" |> snd with
              | ResultSet(_, [ [ Some "1"; Some "22"; Some "32" ] ]) -> ()
              | result -> failtestf "dependent CHECK OPTION must preserve both targets, got %A" result
              match handle session
                  ("CREATE VIEW tx_dual_vb_lateral_shadow AS SELECT a.id,a.n,r.link_id FROM tx_dual_b a "
                   + "JOIN LATERAL (SELECT a.id AS link_id FROM (SELECT 2 AS id) a) r ON TRUE")
                  |> snd with
              | Affected 0UL -> ()
              | result -> failtestf "expected locally shadowed lateral view, got %A" result
              Expect.equal
                  (handle session
                      ("UPDATE tx_dual_va_lateral va JOIN tx_dual_vb_lateral_shadow vb "
                       + "ON va.id=vb.id SET va.n=va.n+1,vb.n=vb.n+1 WHERE vb.link_id=2") |> snd)
                  (Affected 2UL)
                  "local lateral alias must not be renamed with the writable base"
              match handle session "SELECT a.n,b.n FROM tx_dual_a a JOIN tx_dual_b b ON a.id=b.id" |> snd with
              | ResultSet(_, [ [ Some "23"; Some "33" ] ]) -> ()
              | result -> failtestf "locally shadowed lateral view must update both targets, got %A" result
              Expect.equal
                  (handle session
                      ("UPDATE tx_dual_vb_lateral_shadow vb JOIN tx_dual_va_lateral va "
                       + "ON va.id=vb.id SET vb.n=vb.n+1,va.n=va.n+1 WHERE vb.link_id=2") |> snd)
                  (Affected 2UL)
                  "reversed locally shadowed lateral view updates both targets"
              match handle session "SELECT a.n,b.n FROM tx_dual_a a JOIN tx_dual_b b ON a.id=b.id" |> snd with
              | ResultSet(_, [ [ Some "24"; Some "34" ] ]) -> ()
              | result -> failtestf "reversed locally shadowed lateral view must update both targets, got %A" result
              match handle session
                  ("CREATE VIEW tx_dual_vb_lateral_nested_shadow AS SELECT a.id,a.n,r.link_id FROM tx_dual_b a "
                   + "JOIN LATERAL (SELECT (SELECT a.id FROM (SELECT 2 AS id) a) AS link_id) r ON TRUE")
                  |> snd with
              | Affected 0UL -> ()
              | result -> failtestf "expected nested lateral shadow view, got %A" result
              Expect.equal
                  (handle session
                      ("UPDATE tx_dual_vb_lateral_nested_shadow vb JOIN tx_dual_va_lateral va "
                       + "ON va.id=vb.id SET vb.n=vb.n+1,va.n=va.n+1 WHERE vb.link_id=2") |> snd)
                  (Affected 2UL)
                  "nested local lateral alias must not be renamed with the writable base"
              match handle session "SELECT a.n,b.n FROM tx_dual_a a JOIN tx_dual_b b ON a.id=b.id" |> snd with
              | ResultSet(_, [ [ Some "25"; Some "35" ] ]) -> ()
              | result -> failtestf "nested lateral shadow must update both targets, got %A" result

          testCase "joined view can supply read rows while another source is updated"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let session = create 1 store
              handle session "CREATE TABLE tx_read_view_target(id INT PRIMARY KEY,n INT,m INT DEFAULT 0)" |> ignore
              handle session "CREATE TABLE tx_read_view_link(id INT PRIMARY KEY)" |> ignore
              handle session "CREATE TABLE tx_read_view_outer(id INT PRIMARY KEY,n INT,m INT DEFAULT 0)" |> ignore
              handle session "CREATE TABLE tx_read_view_other(id INT PRIMARY KEY)" |> ignore
              handle session "INSERT INTO tx_read_view_target(id,n) VALUES(1,10)" |> ignore
              handle session "INSERT INTO tx_read_view_link VALUES(1)" |> ignore
              handle session "INSERT INTO tx_read_view_outer(id,n) VALUES(1,0)" |> ignore
              handle session "INSERT INTO tx_read_view_other VALUES(1)" |> ignore
              handle session
                  "CREATE VIEW tx_read_joined_view AS SELECT t.id,t.n FROM tx_read_view_target t JOIN tx_read_view_link l ON l.id=t.id"
              |> ignore
              for source in
                  [ "tx_read_view_outer x JOIN tx_read_joined_view v ON x.id=v.id"
                    "tx_read_joined_view v JOIN tx_read_view_outer x ON x.id=v.id"
                    "tx_read_view_outer x JOIN tx_read_view_other y ON y.id=x.id JOIN tx_read_joined_view v ON v.id=y.id" ] do
                  handle session "UPDATE tx_read_view_outer SET n=0" |> ignore
                  let sql = "UPDATE " + source + " SET x.n=x.n+1 WHERE v.id=1"
                  Expect.equal (handle session sql |> snd) (Affected 1UL) source
                  match handle session "SELECT n FROM tx_read_view_outer WHERE id=1" |> snd with
                  | ResultSet(_, [ [ Some "1" ] ]) -> ()
                  | result -> failtestf "expected outer row update through joined view read, got %A" result
                  match handle session "SELECT n FROM tx_read_view_target WHERE id=1" |> snd with
                  | ResultSet(_, [ [ Some "10" ] ]) -> ()
                  | result -> failtestf "joined view source must remain read-only, got %A" result
                  let multiSql = "UPDATE " + source + " SET x.n=x.n+1,v.n=v.n+1 WHERE v.id=1"
                  Expect.equal (handle session multiSql |> snd) (Affected 2UL) (source + " updates both targets")
                  match handle session "SELECT n FROM tx_read_view_outer WHERE id=1" |> snd with
                  | ResultSet(_, [ [ Some "2" ] ]) -> ()
                  | result -> failtestf "expected physical outer row update, got %A" result
                  match handle session "SELECT n FROM tx_read_view_target WHERE id=1" |> snd with
                  | ResultSet(_, [ [ Some "11" ] ]) -> ()
                  | result -> failtestf "expected joined view target update, got %A" result
                  handle session "UPDATE tx_read_view_outer SET m=0" |> ignore
                  let bareSql = "UPDATE " + source + " SET m=m+1,v.n=v.n+1 WHERE v.id=1"
                  Expect.equal (handle session bareSql |> snd) (Affected 2UL)
                      (source + " resolves bare m to the outer target")
                  match handle session "SELECT m FROM tx_read_view_outer WHERE id=1" |> snd with
                  | ResultSet(_, [ [ Some "1" ] ]) -> ()
                  | result -> failtestf "expected bare outer assignment, got %A" result
                  handle session "UPDATE tx_read_view_target SET n=10" |> ignore
              for source in
                  [ "tx_read_joined_view v LEFT JOIN tx_read_view_outer x ON x.id=v.id"
                    "tx_read_view_outer x LEFT JOIN tx_read_joined_view v ON v.id=x.id"
                    "tx_read_joined_view v RIGHT JOIN tx_read_view_outer x ON x.id=v.id" ] do
                  handle session "UPDATE tx_read_view_target SET n=10" |> ignore
                  let sql = "UPDATE " + source + " SET v.n=v.n+1 WHERE v.id=1"
                  Expect.equal (handle session sql |> snd) (Affected 1UL) source
                  match handle session "SELECT n FROM tx_read_view_target WHERE id=1" |> snd with
                  | ResultSet(_, [ [ Some "11" ] ]) -> ()
                  | result -> failtestf "expected view target update through outer join, got %A" result
              handle session "INSERT INTO tx_read_view_outer(id,n) VALUES(3,0)" |> ignore
              let missingViewRow =
                  "UPDATE tx_read_view_outer x LEFT JOIN tx_read_joined_view v ON v.id=x.id "
                  + "SET v.n=v.n+1 WHERE x.id=3"
              Expect.equal (handle session missingViewRow |> snd) (Affected 0UL)
                  "a nullable missing view row cannot be updated"
              handle session "UPDATE tx_read_view_outer SET n=0 WHERE id IN (1,3)" |> ignore
              handle session "UPDATE tx_read_view_target SET n=10" |> ignore
              let outerMultiSql id =
                  "UPDATE tx_read_view_outer x LEFT JOIN tx_read_joined_view v ON v.id=x.id "
                  + sprintf "SET x.n=x.n+1,v.n=v.n+1 WHERE x.id=%d" id
              Expect.equal (handle session (outerMultiSql 1) |> snd) (Affected 2UL)
                  "matched outer join updates both physical targets"
              Expect.equal (handle session (outerMultiSql 3) |> snd) (Affected 1UL)
                  "missing nullable view row leaves the preserving target writable"
              match handle session "SELECT n FROM tx_read_view_outer WHERE id=3" |> snd with
              | ResultSet(_, [ [ Some "1" ] ]) -> ()
              | result -> failtestf "expected preserving outer row update, got %A" result
              for source in
                  [ "tx_read_view_outer x LEFT JOIN tx_read_view_other y ON y.id=x.id LEFT JOIN tx_read_joined_view v ON v.id=y.id"
                    "tx_read_view_outer x LEFT JOIN tx_read_joined_view v ON v.id=x.id LEFT JOIN tx_read_view_other y ON y.id=v.id" ] do
                  handle session "UPDATE tx_read_view_outer SET n=0 WHERE id=1" |> ignore
                  handle session "UPDATE tx_read_view_target SET n=0 WHERE id=1" |> ignore
                  let sql = "UPDATE " + source + " SET x.n=x.n+1,v.n=v.n+1 WHERE x.id=1"
                  Expect.equal (handle session sql |> snd) (Affected 2UL)
                      "three-source outer join updates both matched targets"
                  match handle session "SELECT n FROM tx_read_view_outer WHERE id=1" |> snd with
                  | ResultSet(_, [ [ Some "1" ] ]) -> ()
                  | result -> failtestf "expected preserving target update, got %A" result
                  match handle session "SELECT n FROM tx_read_view_target WHERE id=1" |> snd with
                  | ResultSet(_, [ [ Some "1" ] ]) -> ()
                  | result -> failtestf "expected view target update, got %A" result
              handle session "DELETE FROM tx_read_view_other WHERE id=1" |> ignore
              handle session "UPDATE tx_read_view_outer SET n=0 WHERE id=1" |> ignore
              handle session "UPDATE tx_read_view_target SET n=0 WHERE id=1" |> ignore
              let missingIntermediate =
                  "UPDATE tx_read_view_outer x LEFT JOIN tx_read_view_other y ON y.id=x.id "
                  + "LEFT JOIN tx_read_joined_view v ON v.id=y.id "
                  + "SET x.n=x.n+1,v.n=v.n+1 WHERE x.id=1"
              Expect.equal (handle session missingIntermediate |> snd) (Affected 1UL)
                  "a missing intermediate row keeps the first target writable"
              match handle session "SELECT n FROM tx_read_view_outer WHERE id=1" |> snd with
              | ResultSet(_, [ [ Some "1" ] ]) -> ()
              | result -> failtestf "expected preserving target update, got %A" result
              match handle session "SELECT n FROM tx_read_view_target WHERE id=1" |> snd with
              | ResultSet(_, [ [ Some "0" ] ]) -> ()
              | result -> failtestf "missing intermediate row must leave the view target untouched, got %A" result
              handle session "INSERT INTO tx_read_view_other VALUES(1)" |> ignore
              handle session
                  ("CREATE VIEW tx_read_three_checked AS SELECT t.id,t.n FROM tx_read_view_target t "
                   + "JOIN tx_read_view_link l ON l.id=t.id WITH CASCADED CHECK OPTION")
              |> ignore
              let rejectedThreeSource =
                  "UPDATE tx_read_view_outer x LEFT JOIN tx_read_view_other y ON y.id=x.id "
                  + "LEFT JOIN tx_read_three_checked v ON v.id=y.id "
                  + "SET x.n=x.n+1,v.id=2 WHERE x.id=1"
              match handle session rejectedThreeSource |> snd with
              | Err(1369, _) -> ()
              | result -> failtestf "expected three-source CHECK OPTION rejection, got %A" result
              match handle session "SELECT n FROM tx_read_view_outer WHERE id=1" |> snd with
              | ResultSet(_, [ [ Some "1" ] ]) -> ()
              | result -> failtestf "CHECK OPTION must preserve the first target, got %A" result
              match handle session "SELECT id,n FROM tx_read_view_target WHERE id=1" |> snd with
              | ResultSet(_, [ [ Some "1"; Some "0" ] ]) -> ()
              | result -> failtestf "CHECK OPTION must preserve the view target, got %A" result
              let rightPreserving =
                  "UPDATE tx_read_view_outer x LEFT JOIN tx_read_view_other y ON y.id=x.id "
                  + "RIGHT JOIN tx_read_joined_view v ON v.id=y.id "
                  + "SET x.n=x.n+1,v.n=v.n+1 WHERE v.id=1"
              handle session "UPDATE tx_read_view_outer SET n=0 WHERE id=1" |> ignore
              handle session "UPDATE tx_read_view_target SET n=0 WHERE id=1" |> ignore
              Expect.equal (handle session rightPreserving |> snd) (Affected 2UL)
                  "a right-preserving view updates both matched physical targets"
              handle session "DELETE FROM tx_read_view_other WHERE id=1" |> ignore
              handle session "UPDATE tx_read_view_outer SET n=0 WHERE id=1" |> ignore
              handle session "UPDATE tx_read_view_target SET n=0 WHERE id=1" |> ignore
              Expect.equal (handle session rightPreserving |> snd) (Affected 1UL)
                  "the view target survives a missing preceding left-join row"
              match handle session "SELECT n FROM tx_read_view_outer WHERE id=1" |> snd with
              | ResultSet(_, [ [ Some "0" ] ]) -> ()
              | result -> failtestf "missing preceding row must leave the outer target unchanged, got %A" result
              match handle session "SELECT n FROM tx_read_view_target WHERE id=1" |> snd with
              | ResultSet(_, [ [ Some "1" ] ]) -> ()
              | result -> failtestf "right-preserving view row should update, got %A" result
              handle session "INSERT INTO tx_read_view_other VALUES(1)" |> ignore
              handle session "CREATE TABLE tx_read_view_last(id INT PRIMARY KEY,n INT)" |> ignore
              handle session "INSERT INTO tx_read_view_last VALUES(1,0)" |> ignore
              handle session "UPDATE tx_read_view_outer SET n=0 WHERE id=1" |> ignore
              handle session "UPDATE tx_read_view_target SET n=0 WHERE id=1" |> ignore
              let rejectedFourSource =
                  "UPDATE tx_read_view_outer x LEFT JOIN tx_read_view_other y ON y.id=x.id "
                  + "RIGHT JOIN tx_read_three_checked v ON v.id=y.id "
                  + "LEFT JOIN tx_read_view_last z ON z.id=v.id "
                  + "SET x.n=x.n+1,v.id=2,z.n=z.n+1 WHERE v.id=1"
              match handle session rejectedFourSource |> snd with
              | Err(1369, _) -> ()
              | result -> failtestf "expected four-source CHECK OPTION rejection, got %A" result
              for table, column, expected in
                  [ "tx_read_view_outer", "n", "0"
                    "tx_read_view_target", "id", "1"
                    "tx_read_view_last", "n", "0" ] do
                  match handle session (sprintf "SELECT %s FROM %s WHERE id=1" column table) |> snd with
                  | ResultSet(_, [ [ Some actual ] ]) ->
                      Expect.equal actual expected (table + "." + column + " survives CHECK OPTION")
                  | result -> failtestf "expected unchanged %s.%s, got %A" table column result
              let extendedRightPreserving =
                  "UPDATE tx_read_view_outer x LEFT JOIN tx_read_view_other y ON y.id=x.id "
                  + "RIGHT JOIN tx_read_joined_view v ON v.id=y.id "
                  + "LEFT JOIN tx_read_view_last z ON z.id=v.id "
                  + "SET x.n=x.n+1,v.n=v.n+1,z.n=z.n+1 WHERE v.id=1"
              let countIf present = if present then 1 else 0
              for hasIntermediate, hasLast in [ true, true; true, false; false, true; false, false ] do
                  handle session "DELETE FROM tx_read_view_other" |> ignore
                  handle session "DELETE FROM tx_read_view_last" |> ignore
                  if hasIntermediate then
                      handle session "INSERT INTO tx_read_view_other VALUES(1)" |> ignore
                  if hasLast then
                      handle session "INSERT INTO tx_read_view_last VALUES(1,0)" |> ignore
                  handle session "UPDATE tx_read_view_outer SET n=0 WHERE id=1" |> ignore
                  handle session "UPDATE tx_read_view_target SET n=0 WHERE id=1" |> ignore
                  let expectedCount = 1 + countIf hasIntermediate + countIf hasLast
                  Expect.equal (handle session extendedRightPreserving |> snd) (Affected(uint64 expectedCount))
                      "the wider outer tree updates only matched physical targets"
                  match handle session "SELECT n FROM tx_read_view_outer WHERE id=1" |> snd with
                  | ResultSet(_, [ [ Some value ] ]) ->
                      Expect.equal value (string (countIf hasIntermediate)) "the preceding target follows its join"
                  | result -> failtestf "expected preceding target row, got %A" result
                  match handle session "SELECT n FROM tx_read_view_target WHERE id=1" |> snd with
                  | ResultSet(_, [ [ Some "1" ] ]) -> ()
                  | result -> failtestf "expected preserved view target update, got %A" result
                  match handle session "SELECT n FROM tx_read_view_last WHERE id=1" |> snd with
                  | ResultSet(_, rows) ->
                      Expect.equal rows (if hasLast then [ [ Some "1" ] ] else [])
                          "the final target follows its optional join"
                  | result -> failtestf "expected optional target rows, got %A" result
              handle session "CREATE TABLE tx_read_view_fifth(id INT PRIMARY KEY,n INT)" |> ignore
              handle session "DELETE FROM tx_read_view_other" |> ignore
              handle session "DELETE FROM tx_read_view_last" |> ignore
              handle session "INSERT INTO tx_read_view_other VALUES(1)" |> ignore
              handle session "INSERT INTO tx_read_view_last VALUES(1,0)" |> ignore
              handle session "INSERT INTO tx_read_view_fifth VALUES(1,0)" |> ignore
              handle session "UPDATE tx_read_view_outer SET n=0 WHERE id=1" |> ignore
              handle session "UPDATE tx_read_view_target SET n=0 WHERE id=1" |> ignore
              let rejectedFiveSource =
                  "UPDATE tx_read_view_outer x LEFT JOIN tx_read_view_other y ON y.id=x.id "
                  + "RIGHT JOIN tx_read_three_checked v ON v.id=y.id "
                  + "LEFT JOIN tx_read_view_last z ON z.id=v.id "
                  + "RIGHT JOIN tx_read_view_fifth w ON w.id=v.id "
                  + "SET x.n=x.n+1,v.id=2,z.n=z.n+1,w.n=w.n+1 WHERE w.id=1"
              match handle session rejectedFiveSource |> snd with
              | Err(1369, _) -> ()
              | result -> failtestf "expected five-source CHECK OPTION rejection, got %A" result
              for table, column, expected in
                  [ "tx_read_view_outer", "n", "0"
                    "tx_read_view_target", "id", "1"
                    "tx_read_view_last", "n", "0"
                    "tx_read_view_fifth", "n", "0" ] do
                  match handle session (sprintf "SELECT %s FROM %s WHERE id=1" column table) |> snd with
                  | ResultSet(_, [ [ Some actual ] ]) ->
                      Expect.equal actual expected (table + "." + column + " survives five-source CHECK OPTION")
                  | result -> failtestf "expected unchanged %s.%s, got %A" table column result
              for hasIntermediate, hasLast in [ true, false; false, true; false, false ] do
                  handle session "DELETE FROM tx_read_view_other" |> ignore
                  handle session "DELETE FROM tx_read_view_last" |> ignore
                  if hasIntermediate then
                      handle session "INSERT INTO tx_read_view_other VALUES(1)" |> ignore
                  if hasLast then
                      handle session "INSERT INTO tx_read_view_last VALUES(1,0)" |> ignore
                  match handle session rejectedFiveSource |> snd with
                  | Err(1369, _) -> ()
                  | result -> failtestf "expected optional five-source CHECK OPTION rejection, got %A" result
                  for table, column, expected in
                      [ "tx_read_view_outer", "n", "0"
                        "tx_read_view_target", "id", "1"
                        "tx_read_view_fifth", "n", "0" ] do
                      match handle session (sprintf "SELECT %s FROM %s WHERE id=1" column table) |> snd with
                      | ResultSet(_, [ [ Some actual ] ]) ->
                          Expect.equal actual expected (table + " survives optional CHECK OPTION")
                      | result -> failtestf "expected unchanged %s.%s, got %A" table column result
                  match handle session "SELECT n FROM tx_read_view_last WHERE id=1" |> snd with
                  | ResultSet(_, rows) ->
                      Expect.equal rows (if hasLast then [ [ Some "0" ] ] else [])
                          "optional z target survives CHECK OPTION"
                  | result -> failtestf "expected optional target after CHECK OPTION, got %A" result
              let fiveSource rowId =
                  "UPDATE tx_read_view_outer x LEFT JOIN tx_read_view_other y ON y.id=x.id "
                  + "RIGHT JOIN tx_read_joined_view v ON v.id=y.id "
                  + "LEFT JOIN tx_read_view_last z ON z.id=v.id "
                  + "RIGHT JOIN tx_read_view_fifth w ON w.id=v.id "
                  + "SET x.n=x.n+1,v.n=v.n+1,z.n=z.n+1,w.n=w.n+1 "
                  + sprintf "WHERE w.id=%d" rowId
              for hasIntermediate, hasLast in [ true, true; true, false; false, true; false, false ] do
                  handle session "DELETE FROM tx_read_view_other" |> ignore
                  handle session "DELETE FROM tx_read_view_last" |> ignore
                  handle session "DELETE FROM tx_read_view_fifth" |> ignore
                  if hasIntermediate then
                      handle session "INSERT INTO tx_read_view_other VALUES(1)" |> ignore
                  if hasLast then
                      handle session "INSERT INTO tx_read_view_last VALUES(1,0)" |> ignore
                  handle session "INSERT INTO tx_read_view_fifth VALUES(1,0)" |> ignore
                  handle session "UPDATE tx_read_view_outer SET n=0 WHERE id=1" |> ignore
                  handle session "UPDATE tx_read_view_target SET n=0 WHERE id=1" |> ignore
                  let expectedCount = 2 + countIf hasIntermediate + countIf hasLast
                  Expect.equal (handle session (fiveSource 1) |> snd) (Affected(uint64 expectedCount))
                      "the fifth right join updates its matched physical targets"
                  for table, expected in
                      [ "tx_read_view_outer", countIf hasIntermediate
                        "tx_read_view_target", 1
                        "tx_read_view_fifth", 1 ] do
                      match handle session (sprintf "SELECT n FROM %s WHERE id=1" table) |> snd with
                      | ResultSet(_, [ [ Some actual ] ]) ->
                          Expect.equal actual (string expected) (table + " follows the five-source join")
                      | result -> failtestf "expected five-source result for %s, got %A" table result
                  match handle session "SELECT n FROM tx_read_view_last WHERE id=1" |> snd with
                  | ResultSet(_, rows) ->
                      Expect.equal rows (if hasLast then [ [ Some "1" ] ] else [])
                          "the optional target remains nullable in the five-source join"
                  | result -> failtestf "expected optional five-source rows, got %A" result
              handle session "DELETE FROM tx_read_view_fifth" |> ignore
              handle session "INSERT INTO tx_read_view_fifth VALUES(99,0)" |> ignore
              handle session "UPDATE tx_read_view_outer SET n=0 WHERE id=1" |> ignore
              handle session "UPDATE tx_read_view_target SET n=0 WHERE id=1" |> ignore
              Expect.equal (handle session (fiveSource 99) |> snd) (Affected 1UL)
                  "the fifth right join preserves its row without a view match"
              for table, rowId, expected in
                  [ "tx_read_view_outer", 1, "0"
                    "tx_read_view_target", 1, "0"
                    "tx_read_view_fifth", 99, "1" ] do
                  match handle session (sprintf "SELECT n FROM %s WHERE id=%d" table rowId) |> snd with
                  | ResultSet(_, [ [ Some actual ] ]) ->
                      Expect.equal actual expected (table + " preserves unmatched five-source writes")
                  | result -> failtestf "expected unmatched five-source row from %s, got %A" table result
              handle session "DELETE FROM tx_read_view_other" |> ignore
              handle session "DELETE FROM tx_read_view_last" |> ignore
              handle session "DELETE FROM tx_read_view_fifth" |> ignore
              handle session "INSERT INTO tx_read_view_other VALUES(1)" |> ignore
              handle session "INSERT INTO tx_read_view_last VALUES(1,0)" |> ignore
              handle session "INSERT INTO tx_read_view_fifth VALUES(1,0)" |> ignore
              handle session "UPDATE tx_read_view_outer SET n=0 WHERE id=1" |> ignore
              handle session "UPDATE tx_read_view_target SET n=0 WHERE id=1" |> ignore
              let owner, _ = handle (create 2 store) "BEGIN"
              let owner, held = handle owner "UPDATE tx_read_view_fifth SET n=10 WHERE id=1"
              Expect.equal held (Affected 1UL) "owner holds the fifth target"
              let waiter, _ = handle (create 3 store) "BEGIN"
              use fifthStarted = new Threading.ManualResetEventSlim(false)
              let fifthWaiting =
                  Threading.Tasks.Task.Run(fun () ->
                      fifthStarted.Set()
                      handle waiter (fiveSource 1))
              Expect.isTrue (fifthStarted.Wait(TimeSpan.FromSeconds 1.0)) "five-source writer starts"
              Expect.isFalse (fifthWaiting.Wait(TimeSpan.FromMilliseconds 100.0))
                  "the fifth target blocks the joined write"
              Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "fifth target owner commits"
              Expect.isTrue (fifthWaiting.Wait(TimeSpan.FromSeconds 5.0)) "five-source writer resumes"
              let waiter, result = fifthWaiting.Result
              Expect.equal result (Affected 4UL) "all four physical targets update after the fifth-target wait"
              Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "five-source writer commits"
              for table, expected in
                  [ "tx_read_view_outer", "1"
                    "tx_read_view_target", "1"
                    "tx_read_view_last", "1"
                    "tx_read_view_fifth", "11" ] do
                  match handle session (sprintf "SELECT n FROM %s WHERE id=1" table) |> snd with
                  | ResultSet(_, [ [ Some actual ] ]) ->
                      Expect.equal actual expected (table + " rebases after the fifth-target wait")
                  | result -> failtestf "expected rebased five-source row from %s, got %A" table result
              for heldTable in [ "tx_read_view_target"; "tx_read_view_outer"; "tx_read_view_last" ] do
                  handle session "DELETE FROM tx_read_view_other" |> ignore
                  handle session "DELETE FROM tx_read_view_last" |> ignore
                  handle session "INSERT INTO tx_read_view_other VALUES(1)" |> ignore
                  handle session "INSERT INTO tx_read_view_last VALUES(1,0)" |> ignore
                  handle session "UPDATE tx_read_view_outer SET n=0 WHERE id=1" |> ignore
                  handle session "UPDATE tx_read_view_target SET n=0 WHERE id=1" |> ignore
                  let owner, _ = handle (create 2 store) "BEGIN"
                  let owner, held = handle owner (sprintf "UPDATE %s SET n=10 WHERE id=1" heldTable)
                  Expect.equal held (Affected 1UL) "owner holds one outer-join target"
                  let waiter, _ = handle (create 3 store) "BEGIN"
                  use started = new Threading.ManualResetEventSlim(false)
                  let waiting =
                      Threading.Tasks.Task.Run(fun () ->
                          started.Set()
                          handle waiter extendedRightPreserving)
                  Expect.isTrue (started.Wait(TimeSpan.FromSeconds 1.0)) "outer joined writer starts"
                  let blocked = not (waiting.Wait(TimeSpan.FromMilliseconds 100.0))
                  Expect.isTrue blocked (heldTable + " blocks the outer joined write")
                  Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "owner commits"
                  Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "outer joined writer resumes"
                  let waiter, result = waiting.Result
                  Expect.equal result (Affected 3UL) "all three matched targets update after the wait"
                  Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) (heldTable + " outer joined writer commits")
                  for table in [ "tx_read_view_outer"; "tx_read_view_target"; "tx_read_view_last" ] do
                      let expected = if table = heldTable then "11" else "1"
                      match handle session (sprintf "SELECT n FROM %s WHERE id=1" table) |> snd with
                      | ResultSet(_, [ [ Some actual ] ]) ->
                          Expect.equal actual expected (heldTable + " rebases " + table)
                      | result -> failtestf "expected committed row from %s, got %A" table result
              handle session "UPDATE tx_read_view_outer SET n=0,m=0 WHERE id=1" |> ignore
              handle session "UPDATE tx_read_view_target SET n=0 WHERE id=1" |> ignore
              handle session "UPDATE tx_read_view_last SET n=0 WHERE id=1" |> ignore
              let owner, _ = handle (create 2 store) "BEGIN"
              let owner, held = handle owner "UPDATE tx_read_view_outer SET m=10 WHERE id=1"
              Expect.equal held (Affected 1UL) "owner holds the outer-only column"
              let waiter, _ = handle (create 3 store) "BEGIN"
              use bareStarted = new Threading.ManualResetEventSlim(false)
              let bareWaiting =
                  Threading.Tasks.Task.Run(fun () ->
                      bareStarted.Set()
                      handle waiter
                          ("UPDATE tx_read_view_outer x LEFT JOIN tx_read_view_other y ON y.id=x.id "
                           + "RIGHT JOIN tx_read_joined_view v ON v.id=y.id "
                           + "LEFT JOIN tx_read_view_last z ON z.id=v.id "
                           + "SET m=m+1,v.n=v.n+1,z.n=z.n+1 WHERE v.id=1"))
              Expect.isTrue (bareStarted.Wait(TimeSpan.FromSeconds 1.0)) "bare outer writer starts"
              Expect.isFalse (bareWaiting.Wait(TimeSpan.FromMilliseconds 100.0))
                  "bare outer-only assignment waits for its physical row"
              Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "owner commits outer-only column"
              Expect.isTrue (bareWaiting.Wait(TimeSpan.FromSeconds 5.0)) "bare outer writer resumes"
              let waiter, bareResult = bareWaiting.Result
              Expect.equal bareResult (Affected 3UL) "all three targets update after bare outer wait"
              Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "bare outer writer commits"
              for table, column, expected in
                  [ "tx_read_view_outer", "m", "11"
                    "tx_read_view_outer", "n", "0"
                    "tx_read_view_target", "n", "1"
                    "tx_read_view_last", "n", "1" ] do
                  match handle session (sprintf "SELECT %s FROM %s WHERE id=1" column table) |> snd with
                  | ResultSet(_, [ [ Some actual ] ]) ->
                      Expect.equal actual expected (table + "." + column + " rebases")
                  | result -> failtestf "expected committed %s.%s, got %A" table column result
              handle session "DELETE FROM tx_read_view_last" |> ignore
              handle session "INSERT INTO tx_read_view_last VALUES(99,0)" |> ignore
              handle session "UPDATE tx_read_view_outer SET n=0 WHERE id=1" |> ignore
              handle session "UPDATE tx_read_view_target SET n=0 WHERE id=1" |> ignore
              let finalRightPreserving =
                  "UPDATE tx_read_view_outer x LEFT JOIN tx_read_view_other y ON y.id=x.id "
                  + "RIGHT JOIN tx_read_joined_view v ON v.id=y.id "
                  + "RIGHT JOIN tx_read_view_last z ON z.id=v.id "
                  + "SET x.n=x.n+1,v.n=v.n+1,z.n=z.n+1 WHERE z.id=99"
              Expect.equal (handle session finalRightPreserving |> snd) (Affected 1UL)
                  "the final right join updates its physical row without a view match"
              match handle session "SELECT n FROM tx_read_view_outer WHERE id=1" |> snd with
              | ResultSet(_, [ [ Some "0" ] ]) -> ()
              | result -> failtestf "missing view match must leave the first target unchanged, got %A" result
              match handle session "SELECT n FROM tx_read_view_target WHERE id=1" |> snd with
              | ResultSet(_, [ [ Some "0" ] ]) -> ()
              | result -> failtestf "missing view match must leave the view target unchanged, got %A" result
              match handle session "SELECT n FROM tx_read_view_last WHERE id=99" |> snd with
              | ResultSet(_, [ [ Some "1" ] ]) -> ()
              | result -> failtestf "expected final preserving target update, got %A" result
              handle session "INSERT INTO tx_read_view_other VALUES(1)" |> ignore
              handle session
                  ("CREATE VIEW tx_read_filtered_view AS SELECT t.id,t.n FROM tx_read_view_target t "
                   + "JOIN tx_read_view_link l ON l.id=t.id WHERE t.n>0")
              |> ignore
              handle session "UPDATE tx_read_view_outer SET n=0 WHERE id IN (1,3)" |> ignore
              handle session "UPDATE tx_read_view_target SET n=0" |> ignore
              for source in
                  [ "tx_read_view_outer x LEFT JOIN tx_read_filtered_view v ON v.id=x.id"
                    "tx_read_filtered_view v RIGHT JOIN tx_read_view_outer x ON v.id=x.id" ] do
                  for id in [ 1; 3 ] do
                      handle session (sprintf "UPDATE tx_read_view_outer SET n=0 WHERE id=%d" id) |> ignore
                      let sql = "UPDATE " + source + sprintf " SET x.n=x.n+1,v.n=v.n+1 WHERE x.id=%d" id
                      Expect.equal (handle session sql |> snd) (Affected 1UL)
                          "a filtered-out or absent view row cannot suppress the preserving target"
                      match handle session (sprintf "SELECT n FROM tx_read_view_outer WHERE id=%d" id) |> snd with
                      | ResultSet(_, [ [ Some "1" ] ]) -> ()
                      | result -> failtestf "expected preserving outer row update, got %A" result
              match handle session "SELECT n FROM tx_read_view_target WHERE id=1" |> snd with
              | ResultSet(_, [ [ Some "0" ] ]) -> ()
              | result -> failtestf "filtered view target should remain unchanged, got %A" result
              handle session "UPDATE tx_read_view_target SET n=10" |> ignore
              handle session "UPDATE tx_read_view_outer SET n=0 WHERE id=1" |> ignore
              let matchedFiltered =
                  "UPDATE tx_read_view_outer x LEFT JOIN tx_read_filtered_view v ON v.id=x.id "
                  + "SET x.n=x.n+1,v.n=v.n+1 WHERE x.id=1"
              Expect.equal (handle session matchedFiltered |> snd) (Affected 2UL)
                  "a matching filtered view still updates both targets"
              handle session "UPDATE tx_read_view_outer SET n=2 WHERE id=1" |> ignore
              handle session "UPDATE tx_read_view_target SET n=10" |> ignore
              let owner, _ = handle (create 3 store) "BEGIN"
              let owner, ownerResult = handle owner "UPDATE tx_read_view_target SET n=n+1 WHERE id=1"
              Expect.equal ownerResult (Affected 1UL) "owner holds the view's physical row"
              let waiter, _ = handle (create 4 store) "BEGIN"
              let contended =
                  "UPDATE tx_read_view_outer x JOIN tx_read_joined_view v ON x.id=v.id "
                  + "SET x.n=x.n+1,v.n=v.n+1 WHERE v.id=1"
              let waiting = Threading.Tasks.Task.Run(fun () -> handle waiter contended)
              if waiting.Wait(TimeSpan.FromMilliseconds 100.0) then
                  let _, result = waiting.Result
                  failtestf "multi-target view write should wait, got %A" result
              Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "owner commits"
              Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "multi-target view write resumes"
              let waiter, result = waiting.GetAwaiter().GetResult()
              Expect.equal result (Affected 2UL) "both physical rows update after rebasing"
              Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "waiter commits"
              match handle session "SELECT n FROM tx_read_view_outer WHERE id=1" |> snd with
              | ResultSet(_, [ [ Some "3" ] ]) -> ()
              | result -> failtestf "expected rebased outer update, got %A" result
              match handle session "SELECT n FROM tx_read_view_target WHERE id=1" |> snd with
              | ResultSet(_, [ [ Some "12" ] ]) -> ()
              | result -> failtestf "expected rebased view target update, got %A" result
              handle session
                  "CREATE VIEW tx_read_checked AS SELECT t.id,t.n FROM tx_read_view_target t JOIN tx_read_view_link l ON l.id=t.id WITH CASCADED CHECK OPTION"
              |> ignore
              let rejected =
                  "UPDATE tx_read_view_outer x JOIN tx_read_checked v ON x.id=v.id "
                  + "SET x.n=x.n+1,v.id=2 WHERE v.id=1"
              match handle session rejected |> snd with
              | Err(1369, _) -> ()
              | result -> failtestf "expected multi-target CHECK OPTION rejection, got %A" result
              let rejectedOuter =
                  "UPDATE tx_read_view_outer x LEFT JOIN tx_read_checked v ON x.id=v.id "
                  + "SET x.n=x.n+1,v.id=2 WHERE x.id=1"
              match handle session rejectedOuter |> snd with
              | Err(1369, _) -> ()
              | result -> failtestf "expected outer-join CHECK OPTION rejection, got %A" result
              match handle session "SELECT id,n FROM tx_read_view_outer WHERE id=1" |> snd with
              | ResultSet(_, [ [ Some "1"; Some "3" ] ]) -> ()
              | result -> failtestf "CHECK OPTION must preserve outer target, got %A" result
              match handle session "SELECT id,n FROM tx_read_view_target WHERE id=1" |> snd with
              | ResultSet(_, [ [ Some "1"; Some "12" ] ]) -> ()
              | result -> failtestf "CHECK OPTION must preserve view target, got %A" result
              handle session "CREATE USER tx_read_limited_definer" |> ignore
              handle session "GRANT SELECT, UPDATE ON fsdb.tx_read_view_target TO tx_read_limited_definer" |> ignore
              handle session "GRANT SELECT ON fsdb.tx_read_view_link TO tx_read_limited_definer" |> ignore
              handle session
                  "CREATE DEFINER='tx_read_limited_definer'@'%' SQL SECURITY DEFINER VIEW tx_read_limited_view AS SELECT t.id,t.n FROM tx_read_view_target t JOIN tx_read_view_link l ON l.id=t.id"
              |> ignore
              let limited =
                  "UPDATE tx_read_view_outer x JOIN tx_read_limited_view v ON x.id=v.id "
                  + "SET x.n=x.n+1,v.n=v.n+1 WHERE v.id=1"
              Expect.equal (handle session limited |> snd) (Affected 2UL)
                  "the caller updates the outer target even when the view definer lacks its grant"
              handle session "ALTER TABLE tx_read_view_outer ADD COLUMN who VARCHAR(100)" |> ignore
              let callerIdentity =
                  match handle session "SELECT CURRENT_USER()" |> snd with
                  | ResultSet(_, [ [ Some value ] ]) -> value
                  | result -> failtestf "expected caller identity, got %A" result
              let identityWrite =
                  "UPDATE tx_read_view_outer x JOIN tx_read_limited_view v ON x.id=v.id "
                  + "SET x.who=CURRENT_USER(),v.n=v.n+1 WHERE v.id=1"
              Expect.equal (handle session identityWrite |> snd) (Affected 2UL)
                  "the outer assignment uses the caller identity"
              match handle session "SELECT who FROM tx_read_view_outer WHERE id=1" |> snd with
              | ResultSet(_, [ [ Some value ] ]) -> Expect.equal value callerIdentity "outer CURRENT_USER is the caller"
              | result -> failtestf "expected outer CURRENT_USER value, got %A" result
              handle session "CREATE USER tx_read_outer_definer" |> ignore
              handle session "GRANT SELECT, UPDATE ON fsdb.tx_read_limited_view TO tx_read_outer_definer" |> ignore
              handle session
                  "CREATE DEFINER='tx_read_outer_definer'@'%' SQL SECURITY DEFINER VIEW tx_read_outer_view AS SELECT id,n FROM tx_read_limited_view"
              |> ignore
              let layered =
                  "UPDATE tx_read_view_outer x JOIN tx_read_outer_view v ON x.id=v.id "
                  + "SET x.n=x.n+1,v.n=v.n+1 WHERE v.id=1"
              Expect.equal (handle session layered |> snd) (Affected 2UL)
                  "layered view write retains the separate outer target"
              handle session "CREATE USER tx_read_view_writer" |> ignore
              handle session "GRANT SELECT, UPDATE ON fsdb.tx_read_joined_view TO tx_read_view_writer" |> ignore
              handle session "GRANT SELECT ON fsdb.tx_read_view_outer TO tx_read_view_writer" |> ignore
              let writer = { create 2 store with User = "tx_read_view_writer" }
              let denied =
                  "UPDATE tx_read_view_outer x JOIN tx_read_joined_view v ON x.id=v.id "
                  + "SET x.n=x.n+1,v.n=v.n+1 WHERE v.id=1"
              match handle writer denied |> snd with
              | Err(1143, _) -> ()
              | result -> failtestf "expected missing outer UPDATE column grant, got %A" result

          testCase "nested joined view update checks the caller's outer join reads"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let root = create 1 store
              handle root "CREATE TABLE tx_nested_secure_target (id INT PRIMARY KEY, n INT)" |> ignore
              handle root "CREATE TABLE tx_nested_secure_inner (id INT PRIMARY KEY)" |> ignore
              handle root "CREATE TABLE tx_nested_secure_outer (id INT PRIMARY KEY)" |> ignore
              handle root "CREATE TABLE tx_nested_secure_other (id INT PRIMARY KEY)" |> ignore
              handle root "INSERT INTO tx_nested_secure_target VALUES (1, 0)" |> ignore
              handle root "INSERT INTO tx_nested_secure_inner VALUES (1)" |> ignore
              handle root "INSERT INTO tx_nested_secure_outer VALUES (1)" |> ignore
              handle root "INSERT INTO tx_nested_secure_other VALUES (1)" |> ignore
              handle root
                  "CREATE VIEW tx_nested_secure_view AS SELECT t.id,t.n FROM tx_nested_secure_target t JOIN tx_nested_secure_inner l ON l.id=t.id"
              |> ignore
              handle root "CREATE USER nested_writer" |> ignore
              handle root "GRANT SELECT, UPDATE ON fsdb.tx_nested_secure_view TO nested_writer" |> ignore
              let writer = { create 2 store with User = "nested_writer" }
              let sources =
                  [ "tx_nested_secure_view v JOIN tx_nested_secure_outer x ON x.id=v.id"
                    "tx_nested_secure_outer x JOIN tx_nested_secure_view v ON x.id=v.id"
                    "tx_nested_secure_outer x JOIN tx_nested_secure_other y ON y.id=x.id JOIN tx_nested_secure_view v ON v.id=y.id" ]
              let sql source = "UPDATE " + source + " SET v.n=v.n+1 WHERE v.id=1"
              for source in sources do
                  match handle writer (sql source) |> snd with
                  | Err(1143, _) | Err(1142, _) -> ()
                  | result -> failtestf "expected denied outer join read, got %A" result
              handle root "GRANT SELECT ON fsdb.tx_nested_secure_outer TO nested_writer" |> ignore
              for source in sources |> List.take 2 do
                  Expect.equal (handle writer (sql source) |> snd) (Affected 1UL) "granted lookup read permits the update"
              match handle writer (sql sources.[2]) |> snd with
              | Err(1143, _) | Err(1142, _) -> ()
              | result -> failtestf "expected denied second lookup read, got %A" result
              handle root "GRANT SELECT ON fsdb.tx_nested_secure_other TO nested_writer" |> ignore
              Expect.equal (handle writer (sql sources.[2]) |> snd) (Affected 1UL) "both lookup reads permit the update"

          testCase "disjoint joined view updates do not wait for another physical row"
          <| fun _ ->
              for fromClause in
                  [ "tx_disjoint_target t JOIN tx_disjoint_inner l ON l.id=t.id"
                    "tx_disjoint_inner l JOIN tx_disjoint_target t ON l.id=t.id" ] do
                  let store = Fsdb.Storage.create ()
                  let setup = create 1 store
                  handle setup "CREATE TABLE tx_disjoint_target (id INT PRIMARY KEY, n INT)" |> ignore
                  handle setup "CREATE TABLE tx_disjoint_inner (id INT PRIMARY KEY)" |> ignore
                  handle setup "CREATE TABLE tx_disjoint_outer (id INT PRIMARY KEY)" |> ignore
                  handle setup "INSERT INTO tx_disjoint_target VALUES (1,0),(2,0)" |> ignore
                  handle setup "INSERT INTO tx_disjoint_inner VALUES (1),(2)" |> ignore
                  handle setup "INSERT INTO tx_disjoint_outer VALUES (1),(2)" |> ignore
                  handle setup ("CREATE VIEW tx_disjoint_view AS SELECT t.id,t.n FROM " + fromClause)
                  |> ignore
                  let owner, _ = handle (create 2 store) "BEGIN"
                  let owner, owned = handle owner "UPDATE tx_disjoint_target SET n=n+1 WHERE id=2"
                  Expect.equal owned (Affected 1UL) "the owner holds row 2"
                  let waiter, _ = handle (create 3 store) "BEGIN"
                  let sql =
                      "UPDATE tx_disjoint_view v JOIN tx_disjoint_outer x ON x.id=v.id "
                      + "SET v.n=v.n+1 WHERE v.id=1"
                  let waiting = Threading.Tasks.Task.Run(fun () -> handle waiter sql)
                  let completedBeforeOwnerCommit = waiting.Wait(TimeSpan.FromMilliseconds 500.0)
                  let ownerCommit = handle owner "COMMIT" |> snd
                  Expect.equal ownerCommit (Affected 0UL) "the owner commits"
                  Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "the view writer completes"
                  Expect.isTrue completedBeforeOwnerCommit "row 1 does not wait for the owner of row 2"
                  let waiter, result = waiting.GetAwaiter().GetResult()
                  Expect.equal result (Affected 1UL) "the view writer changes row 1"
                  Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "the view writer commits"
                  match handle setup "SELECT id,n FROM tx_disjoint_target ORDER BY id" |> snd with
                  | ResultSet(_, [ [ Some "1"; Some "1" ]; [ Some "2"; Some "1" ] ]) -> ()
                  | result -> failtestf "expected both disjoint writes, got %A" result

          testCase "a joined view update bound through its partner locks the target key"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let setup = create 1 store
              for sql in
                  [ "CREATE TABLE tx_bound_target (tenant INT, id INT, n INT, PRIMARY KEY (tenant,id))"
                    "CREATE TABLE tx_bound_partner (tenant INT, id INT, enabled INT, PRIMARY KEY (tenant,id))"
                    "INSERT INTO tx_bound_target VALUES (1,1,10),(1,2,20),(2,1,30)"
                    "INSERT INTO tx_bound_partner VALUES (1,1,1),(1,2,1),(2,1,1)"
                    "CREATE VIEW tx_bound_positive AS SELECT tenant,id,n FROM tx_bound_target WHERE n>0 WITH CASCADED CHECK OPTION"
                    "CREATE VIEW tx_bound_view AS SELECT t.tenant,t.id,t.n,p.id AS partner_id FROM tx_bound_positive t JOIN tx_bound_partner p ON t.id=p.id AND t.tenant=p.tenant WHERE p.enabled=1" ] do
                  match handle setup sql |> snd with
                  | Affected _ -> ()
                  | result -> failtestf "setup failed for %s: %A" sql result

              let runWithHeldRow ownerId writerId holderSql writerSql expectEarly =
                  let owner, _ = handle (create ownerId store) "BEGIN"
                  let owner, changed = handle owner holderSql
                  Expect.equal changed (Affected 1UL) "the owner holds its target row"
                  let writer, _ = handle (create writerId store) "BEGIN"
                  use started = new Threading.ManualResetEventSlim(false)
                  let pending =
                      Threading.Tasks.Task.Run(fun () ->
                          started.Set()
                          handle writer writerSql)
                  let writerStarted = started.Wait(TimeSpan.FromSeconds 5.0)
                  let completedWhileHeld = writerStarted && pending.Wait(TimeSpan.FromMilliseconds 500.0)
                  Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "the owner commits"
                  Expect.isTrue (pending.Wait(TimeSpan.FromSeconds 5.0)) "the writer finishes after the owner commits"
                  let writer, result = pending.GetAwaiter().GetResult()
                  Expect.equal result (Affected 1UL) "the view updates its bound target"
                  Expect.equal (handle writer "COMMIT" |> snd) (Affected 0UL) "the writer commits"
                  Expect.isTrue writerStarted "the view writer started"
                  Expect.equal completedWhileHeld expectEarly "only a conflicting physical row should block the writer"

              let viewUpdate = "UPDATE tx_bound_view SET n=n+1 WHERE tenant=1 AND partner_id=1"
              let physicalUpdate =
                  "UPDATE tx_bound_target t JOIN tx_bound_partner p ON t.id=p.id AND t.tenant=p.tenant SET t.n=t.n+1 WHERE p.tenant=1 AND p.id=1"

              runWithHeldRow 2 3 "UPDATE tx_bound_target SET n=n+1 WHERE tenant=1 AND id=2" viewUpdate true
              runWithHeldRow 4 5 "UPDATE tx_bound_target SET n=n+1 WHERE tenant=1 AND id=1" viewUpdate false
              runWithHeldRow 6 7 "UPDATE tx_bound_target SET n=n+1 WHERE tenant=1 AND id=2" physicalUpdate true

              match handle setup "SELECT tenant,id,n FROM tx_bound_target ORDER BY tenant,id" |> snd with
              | ResultSet(_, [ [ Some "1"; Some "1"; Some "14" ]; [ Some "1"; Some "2"; Some "22" ]; [ Some "2"; Some "1"; Some "30" ] ]) -> ()
              | result -> failtestf "expected all increments on the original rows, got %A" result

              Expect.equal (handle setup "DELETE FROM tx_bound_target WHERE tenant=1 AND id=1" |> snd) (Affected 1UL) "the bound key is absent"
              runWithHeldRow 8 9 "UPDATE tx_bound_target SET id=1 WHERE tenant=1 AND id=2" viewUpdate false
              match handle setup "SELECT tenant,id,n FROM tx_bound_target ORDER BY tenant,id" |> snd with
              | ResultSet(_, [ [ Some "1"; Some "1"; Some "23" ]; [ Some "2"; Some "1"; Some "30" ] ]) -> ()
              | result -> failtestf "expected the writer to update the row moved into the bound key, got %A" result

          testCase "disjoint physical joined updates lock only their matched row"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let setup = create 1 store
              handle setup "CREATE TABLE tx_direct_disjoint (id INT PRIMARY KEY, n INT)" |> ignore
              handle setup "CREATE TABLE tx_direct_lookup (id INT PRIMARY KEY)" |> ignore
              handle setup "INSERT INTO tx_direct_disjoint VALUES (1,0),(2,0)" |> ignore
              handle setup "INSERT INTO tx_direct_lookup VALUES (1),(2)" |> ignore
              let owner, _ = handle (create 2 store) "BEGIN"
              let owner, owned = handle owner "UPDATE tx_direct_disjoint SET n=n+1 WHERE id=2"
              Expect.equal owned (Affected 1UL) "the owner holds row 2"
              let waiter, _ = handle (create 3 store) "BEGIN"
              let sql =
                  "UPDATE tx_direct_disjoint t JOIN tx_direct_lookup l ON l.id=t.id "
                  + "SET t.n=t.n+1 WHERE t.id=1"
              let waiting = Threading.Tasks.Task.Run(fun () -> handle waiter sql)
              let completedBeforeOwnerCommit = waiting.Wait(TimeSpan.FromMilliseconds 500.0)
              Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "the owner commits"
              Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "the joined writer completes"
              Expect.isTrue completedBeforeOwnerCommit "the joined writer does not wait on row 2"
              let waiter, result = waiting.GetAwaiter().GetResult()
              Expect.equal result (Affected 1UL) "the joined writer changes row 1"
              Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "the joined writer commits"

          testCase "updatable view delete waits and rechecks the physical row"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let setup = create 1 store
              let setup, _ = handle setup "CREATE TABLE tx_delete_view_target (id INT PRIMARY KEY, n INT)"
              let setup, _ = handle setup "INSERT INTO tx_delete_view_target VALUES (1, 0)"
              let setup, _ = handle setup "CREATE VIEW tx_delete_view AS SELECT id, n FROM tx_delete_view_target"
              let first, _ = handle (create 2 store) "BEGIN"
              let second, _ = handle (create 3 store) "SET innodb_lock_wait_timeout = 5"
              let second, _ = handle second "BEGIN"
              let sql = "DELETE FROM tx_delete_view WHERE id = 1"
              let first, firstDelete = handle first sql
              Expect.equal firstDelete (Affected 1UL) "the first view delete succeeds"

              let waiting = Threading.Tasks.Task.Run(fun () -> handle second sql)
              Expect.isFalse
                  (waiting.Wait(TimeSpan.FromMilliseconds 100.0))
                  "the second view delete waits for the physical row owner"

              Expect.equal (handle first "COMMIT" |> snd) (Affected 0UL) "the first view delete commits"
              Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "the second view delete resumes"
              let second, secondDelete = waiting.GetAwaiter().GetResult()
              Expect.equal secondDelete (Affected 0UL) "the second delete sees the committed absence"
              Expect.equal (handle second "COMMIT" |> snd) (Affected 0UL) "the second view delete commits"

              match handle setup "SELECT id FROM tx_delete_view_target" |> snd with
              | ResultSet(_, []) -> ()
              | result -> failtestf "the physical row should be absent, got %A" result

          testCase "grouped derived view update waits for its physical read source"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let setup = create 1 store
              handle setup "CREATE TABLE tx_group_target (id INT PRIMARY KEY, n INT)" |> ignore
              handle setup "CREATE TABLE tx_group_source (id INT PRIMARY KEY, flag INT)" |> ignore
              handle setup "INSERT INTO tx_group_target VALUES (1, 0)" |> ignore
              handle setup "INSERT INTO tx_group_source VALUES (1, 7)" |> ignore
              handle setup
                  "CREATE VIEW tx_group_view AS SELECT a.id,a.n,d.s FROM (SELECT id,SUM(flag) s FROM tx_group_source GROUP BY id HAVING s>0) d JOIN tx_group_target a ON a.id=d.id"
              |> ignore
              let owner, _ = handle (create 2 store) "BEGIN"
              let owner, changed = handle owner "UPDATE tx_group_source SET flag=-1 WHERE id=1"
              Expect.equal changed (Affected 1UL) "the owner changes the grouped source"
              let waiter, _ = handle (create 3 store) "SET innodb_lock_wait_timeout = 5"
              let waiter, _ = handle waiter "BEGIN"
              let waiting =
                  Threading.Tasks.Task.Run(fun () ->
                      handle waiter "UPDATE tx_group_view SET n=n+1 WHERE id=1")
              let blocked = not (waiting.Wait(TimeSpan.FromMilliseconds 100.0))
              Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "the source owner commits"
              Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "the view writer resumes"
              Expect.isTrue blocked "the view writer waits for the grouped physical source"
              let waiter, result = waiting.GetAwaiter().GetResult()
              Expect.equal result (Affected 0UL) "the committed source excludes the view row"
              Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "the view writer commits"
              match handle setup "SELECT n FROM tx_group_target WHERE id=1" |> snd with
              | ResultSet(_, [ [ Some "0" ] ]) -> ()
              | actual -> failtestf "the target should stay unchanged, got %A" actual

              handle setup "UPDATE tx_group_source SET flag=1 WHERE id=1" |> ignore
              handle setup "INSERT INTO tx_group_source VALUES (2, 1)" |> ignore
              let owner, _ = handle (create 4 store) "BEGIN"
              let owner, changed = handle owner "UPDATE tx_group_source SET flag=0 WHERE id=2"
              Expect.equal changed (Affected 1UL) "the owner holds another grouped source row"
              let waiter, _ = handle (create 5 store) "BEGIN"
              let waiting =
                  Threading.Tasks.Task.Run(fun () ->
                      handle waiter "UPDATE tx_group_view SET n=n+1 WHERE id=1")
              let blocked = not (waiting.Wait(TimeSpan.FromMilliseconds 100.0))
              Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "the other source owner commits"
              Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "the grouped writer resumes"
              Expect.isTrue blocked "MySQL's grouping also waits for the other source row"
              let waiter, result = waiting.GetAwaiter().GetResult()
              Expect.equal result (Affected 1UL) "the view row remains visible"
              Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "the grouped writer commits"

          testCase "union derived view update waits for its physical read source"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let setup = create 1 store
              handle setup "CREATE TABLE tx_union_target (id INT PRIMARY KEY, n INT)" |> ignore
              handle setup "CREATE TABLE tx_union_left (id INT PRIMARY KEY, flag INT)" |> ignore
              handle setup "CREATE TABLE tx_union_right (id INT PRIMARY KEY, flag INT)" |> ignore
              handle setup "INSERT INTO tx_union_target VALUES (1, 0)" |> ignore
              handle setup "INSERT INTO tx_union_left VALUES (1, 1)" |> ignore
              handle setup
                  "CREATE VIEW tx_union_view AS SELECT a.id,a.n,d.flag FROM (SELECT id,flag FROM tx_union_left UNION ALL SELECT id,flag FROM tx_union_right) d JOIN tx_union_target a ON a.id=d.id"
              |> ignore
              let owner, _ = handle (create 2 store) "BEGIN"
              let owner, changed = handle owner "UPDATE tx_union_left SET flag=0 WHERE id=1"
              Expect.equal changed (Affected 1UL) "the owner changes the union source"
              let waiter, _ = handle (create 3 store) "SET innodb_lock_wait_timeout = 5"
              let waiter, _ = handle waiter "BEGIN"
              let waiting =
                  Threading.Tasks.Task.Run(fun () ->
                      handle waiter "UPDATE tx_union_view SET n=n+1 WHERE id=1 AND flag=1")
              let blocked = not (waiting.Wait(TimeSpan.FromMilliseconds 100.0))
              Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "the source owner commits"
              Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "the view writer resumes"
              Expect.isTrue blocked "the view writer waits for the union physical source"
              let waiter, result = waiting.GetAwaiter().GetResult()
              Expect.equal result (Affected 0UL) "the committed source excludes the view row"
              Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "the view writer commits"
              match handle setup "SELECT n FROM tx_union_target WHERE id=1" |> snd with
              | ResultSet(_, [ [ Some "0" ] ]) -> ()
              | actual -> failtestf "the target should stay unchanged, got %A" actual

              handle setup "UPDATE tx_union_left SET flag=1 WHERE id=1" |> ignore
              handle setup "INSERT INTO tx_union_left VALUES (2, 1)" |> ignore
              let owner, _ = handle (create 4 store) "BEGIN"
              let owner, changed = handle owner "UPDATE tx_union_left SET flag=0 WHERE id=2"
              Expect.equal changed (Affected 1UL) "the owner holds an unrelated union row"
              let waiter, _ = handle (create 5 store) "BEGIN"
              let waiting =
                  Threading.Tasks.Task.Run(fun () ->
                      handle waiter "UPDATE tx_union_view SET n=n+1 WHERE id=1 AND flag=1")
              let blocked = not (waiting.Wait(TimeSpan.FromMilliseconds 100.0))
              Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "the unrelated owner commits"
              Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "the view writer resumes after materializing the union"
              Expect.isTrue blocked "MySQL's union materialization also waits for the other source row"
              let waiter, result = waiting.GetAwaiter().GetResult()
              Expect.equal result (Affected 1UL) "the matching view row updates"
              Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "the view writer commits"

          testCase "a joined view range waits only for relevant partner rows and key moves"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let setup = create 1 store
              let run session sql expected =
                  let next, result = handle session sql
                  Expect.equal result expected sql
                  next

              for sql, count in
                  [ "CREATE TABLE parent (id INT PRIMARY KEY,n INT)", 0UL
                    "CREATE TABLE partner (id INT,seq INT,delta INT,PRIMARY KEY(id,seq))", 0UL
                    "INSERT INTO parent VALUES (1,10),(2,20)", 2UL
                    "INSERT INTO partner VALUES (1,20,3),(1,100,7),(1,1000,9),(2,100,11)", 4UL
                    "CREATE VIEW active AS SELECT p.id,p.n,s.delta,s.seq FROM parent p JOIN partner s ON p.id=s.id", 0UL ] do
                  run setup sql (Affected count) |> ignore

              let owner = run (create 2 store) "BEGIN" (Affected 0UL)
              let owner = run owner "UPDATE partner SET delta=99 WHERE id=1 AND seq=100" (Affected 1UL)
              let waiter = run (create 3 store) "SET innodb_lock_wait_timeout=1" (Affected 0UL)
              let update = "UPDATE active SET n=n+delta WHERE id=1 AND seq>=20 AND seq<=21"
              let _, disjoint = handle waiter update
              run owner "ROLLBACK" (Affected 0UL) |> ignore
              Expect.equal disjoint (Affected 1UL) "the next out-of-range row does not block the writer"

              for ownerSql in
                  [ "UPDATE partner SET delta=99 WHERE id=1 AND seq=20"
                    "UPDATE partner SET seq=21 WHERE id=1 AND seq=100" ] do
                  let owner = run (create 2 store) "BEGIN" (Affected 0UL)
                  let owner = run owner ownerSql (Affected 1UL)
                  let _, result = handle waiter update
                  run owner "ROLLBACK" (Affected 0UL) |> ignore
                  match result with
                  | Err(1205, _) -> ()
                  | other -> failtestf "expected lock wait for %s, got %A" ownerSql other

              let owner = run (create 2 store) "BEGIN" (Affected 0UL)
              let owner = run owner "UPDATE partner SET id=1,seq=21 WHERE id=2 AND seq=100" (Affected 1UL)
              let waiter = run (create 3 store) "SET innodb_lock_wait_timeout=5" (Affected 0UL)
              let waiting =
                  Threading.Tasks.Task.Run(fun () ->
                      handle waiter "UPDATE active SET n=n+delta WHERE id=1 AND seq>=21 AND seq<=22")
              let blocked = not (waiting.Wait(TimeSpan.FromMilliseconds 100.0))
              run owner "COMMIT" (Affected 0UL) |> ignore
              Expect.isTrue blocked "the initially empty range waits for the pending key"
              Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "the view writer resumes after the move"
              Expect.equal (waiting.GetAwaiter().GetResult() |> snd) (Affected 1UL) "the writer reads the new partner key"

              match handle setup "SELECT n FROM parent WHERE id=1" |> snd with
              | ResultSet(_, [ [ Some "24" ] ]) -> ()
              | result -> failtestf "expected both committed updates, got %A" result

          testCase "a joined view update waits for a pending insert in its partner range"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let setup = create 1 store
              let run session sql expected =
                  let next, result = handle session sql
                  Expect.equal result expected sql
                  next

              for sql, count in
                  [ "CREATE TABLE parent (id INT PRIMARY KEY,n INT)", 0UL
                    "CREATE TABLE partner (id INT,seq INT,delta INT,PRIMARY KEY(id,seq))", 0UL
                    "INSERT INTO parent VALUES (1,10)", 1UL
                    "CREATE VIEW active AS SELECT p.id,p.n,s.delta,s.seq FROM parent p JOIN partner s ON p.id=s.id", 0UL ] do
                  run setup sql (Affected count) |> ignore

              for isolation, slot, resolution, blocked, changed in
                  [ "REPEATABLE READ", 21, "COMMIT", true, 1UL
                    "REPEATABLE READ", 21, "ROLLBACK", true, 0UL
                    "REPEATABLE READ", 1000, "COMMIT", false, 0UL
                    "READ COMMITTED", 21, "COMMIT", false, 0UL
                    "SERIALIZABLE", 21, "COMMIT", true, 1UL ] do
                  handle setup "DELETE FROM partner" |> ignore
                  handle setup "UPDATE parent SET n=10 WHERE id=1" |> ignore
                  let owner = run (create 2 store) "BEGIN" (Affected 0UL)
                  let owner = run owner $"INSERT INTO partner VALUES (1,{slot},7)" (Affected 1UL)
                  let waiter = run (create 3 store) $"SET SESSION TRANSACTION ISOLATION LEVEL {isolation}" (Affected 0UL)
                  let waiter = run waiter "SET innodb_lock_wait_timeout=5" (Affected 0UL)
                  let waiter = run waiter "BEGIN" (Affected 0UL)
                  let pending =
                      Threading.Tasks.Task.Run(fun () ->
                          handle waiter "UPDATE active SET n=n+delta WHERE id=1 AND seq>=20 AND seq<=22")
                  let waited = not (pending.Wait(TimeSpan.FromMilliseconds 200.0))
                  run owner resolution (Affected 0UL) |> ignore
                  Expect.isTrue (pending.Wait(TimeSpan.FromSeconds 5.0)) "the writer completes when the insert resolves"
                  let waiter, result = pending.GetAwaiter().GetResult()
                  Expect.equal waited blocked $"{isolation} waits only for a qualifying pending key"
                  Expect.equal result (Affected changed) $"{resolution} determines whether the inserted row is visible"
                  if changed = 1UL then
                      let contender = run (create 4 store) "SET innodb_lock_wait_timeout=5" (Affected 0UL)
                      let contender = run contender "BEGIN" (Affected 0UL)
                      let held = Threading.Tasks.Task.Run(fun () -> handle contender "UPDATE partner SET delta=99 WHERE id=1 AND seq=21")
                      let readLockHeld = not (held.Wait(TimeSpan.FromMilliseconds 200.0))
                      run waiter "COMMIT" (Affected 0UL) |> ignore
                      Expect.isTrue (held.Wait(TimeSpan.FromSeconds 5.0)) "the contender resumes when the view writer commits"
                      let contender, result = held.GetAwaiter().GetResult()
                      Expect.isTrue readLockHeld "the view writer holds a read lock on the newly committed partner row"
                      Expect.equal result (Affected 1UL) "the contender updates the partner once the lock is released"
                      run contender "ROLLBACK" (Affected 0UL) |> ignore
                  else
                      run waiter "COMMIT" (Affected 0UL) |> ignore
                  match handle setup "SELECT n FROM parent WHERE id=1" |> snd with
                  | ResultSet(_, [ [ Some value ] ]) -> Expect.equal value (if changed = 1UL then "17" else "10") "committed target value"
                  | actual -> failtestf "expected the committed parent row, got %A" actual

          testCase "a larger joined update reuses its writable view's partner range"
          <| fun _ ->
              let run session sql expected =
                  let next, result = handle session sql
                  Expect.equal result expected sql
                  next

              for update in
                  [ "UPDATE active a JOIN gate g ON g.id=a.id AND g.tenant=a.tenant SET a.n=a.n+a.delta WHERE a.id=1 AND a.tenant=1 AND a.seq BETWEEN 20 AND 22"
                    "WITH gate_rows AS (SELECT tenant,id FROM gate) UPDATE gate_rows g JOIN active a ON g.id=a.id AND g.tenant=a.tenant SET a.n=a.n+a.delta WHERE g.id=1 AND g.tenant=1 AND a.seq BETWEEN 20 AND 22" ] do
                  let store = Fsdb.Storage.create ()
                  let setup = create 1 store
                  for sql, count in
                      [ "CREATE TABLE parent (tenant INT,id INT,n INT,PRIMARY KEY(tenant,id))", 0UL
                        "CREATE TABLE partner (tenant INT,id INT,seq INT,delta INT,PRIMARY KEY(tenant,id,seq))", 0UL
                        "CREATE TABLE gate (tenant INT,id INT,PRIMARY KEY(tenant,id))", 0UL
                        "INSERT INTO parent VALUES (1,1,10),(2,1,30)", 2UL
                        "INSERT INTO partner VALUES (1,1,20,3),(1,1,100,7),(1,1,1000,9),(2,1,20,12)", 4UL
                        "INSERT INTO gate VALUES (1,1),(2,1)", 2UL
                        "CREATE VIEW positive AS SELECT tenant,id,n FROM parent WHERE n>0 WITH CASCADED CHECK OPTION", 0UL
                        "CREATE VIEW active AS SELECT p.tenant,p.id,p.n,s.delta,s.seq FROM positive p JOIN partner s ON p.id=s.id AND p.tenant=s.tenant", 0UL ] do
                      run setup sql (Affected count) |> ignore

                  let owner = run (create 2 store) "BEGIN" (Affected 0UL)
                  let owner = run owner "UPDATE partner SET delta=99 WHERE tenant=1 AND id=1 AND seq=100" (Affected 1UL)
                  let waiter = run (create 3 store) "SET innodb_lock_wait_timeout=1" (Affected 0UL)
                  let _, disjoint = handle waiter update
                  run owner "ROLLBACK" (Affected 0UL) |> ignore
                  Expect.equal disjoint (Affected 1UL) "the partner row outside the view range remains free to progress"

                  run setup "DELETE FROM partner WHERE tenant=1 AND id=1 AND seq=20" (Affected 1UL) |> ignore
                  let owner = run (create 4 store) "BEGIN" (Affected 0UL)
                  let owner = run owner "INSERT INTO partner VALUES (1,1,21,7)" (Affected 1UL)
                  let waiter = run (create 5 store) "SET innodb_lock_wait_timeout=5" (Affected 0UL)
                  let pending = Threading.Tasks.Task.Run(fun () -> handle waiter update)
                  let waited = not (pending.Wait(TimeSpan.FromMilliseconds 200.0))
                  run owner "COMMIT" (Affected 0UL) |> ignore
                  Expect.isTrue (pending.Wait(TimeSpan.FromSeconds 5.0)) "the joined update resumes after the insert commits"
                  Expect.isTrue waited "the joined update waits for the pending partner key"
                  Expect.equal (pending.GetAwaiter().GetResult() |> snd) (Affected 1UL) "the joined update reads the inserted partner"

                  match handle setup "SELECT n FROM parent ORDER BY tenant,id" |> snd with
                  | ResultSet(_, [ [ Some "20" ]; [ Some "30" ] ]) -> ()
                  | result -> failtestf "expected only the selected parent to change, got %A" result

          testCase "a joined view update retains the outer primary-key read lock"
          <| fun _ ->
              let run session sql expected =
                  let next, result = handle session sql
                  Expect.equal result expected sql
                  next

              let store = Fsdb.Storage.create ()
              let setup = create 1 store
              for sql, count in
                  [ "CREATE TABLE parent (id INT PRIMARY KEY,n INT)", 0UL
                    "CREATE TABLE partner (id INT,seq INT,delta INT,PRIMARY KEY(id,seq))", 0UL
                    "CREATE TABLE gate (id INT PRIMARY KEY,delta INT)", 0UL
                    "INSERT INTO parent VALUES (1,10)", 1UL
                    "INSERT INTO partner VALUES (1,20,3)", 1UL
                    "INSERT INTO gate VALUES (1,7),(2,13)", 2UL
                    "CREATE VIEW active AS SELECT p.id,p.n,s.seq,s.delta FROM parent p JOIN partner s ON p.id=s.id", 0UL ] do
                  run setup sql (Affected count) |> ignore

              let innerUpdate =
                  "UPDATE active a JOIN gate g ON g.id=a.id SET a.n=a.n+a.delta+g.delta WHERE a.id=1 AND a.seq BETWEEN 20 AND 22"

              let outerUpdate =
                  "UPDATE active a LEFT JOIN gate g ON g.id=a.id SET n=a.n+a.delta+g.delta WHERE a.id=1 AND a.seq BETWEEN 20 AND 22"

              let derivedUpdate =
                  "UPDATE active a JOIN (SELECT delta,id AS gate_id FROM gate) g ON g.gate_id=a.id SET a.n=a.n+a.delta+g.delta WHERE a.id=1 AND a.seq BETWEEN 20 AND 22"

              let cteUpdate =
                  "WITH gate_rows(gate_id,amount) AS (SELECT id,delta FROM gate) UPDATE active a JOIN gate_rows g ON g.gate_id=a.id SET a.n=a.n+a.delta+g.amount WHERE a.id=1 AND a.seq BETWEEN 20 AND 22"

              for index, isolation in [ "READ UNCOMMITTED"; "READ COMMITTED"; "REPEATABLE READ"; "SERIALIZABLE" ] |> List.indexed do
                  let writer = run (create (2 + index * 3) store) $"SET SESSION TRANSACTION ISOLATION LEVEL {isolation}" (Affected 0UL)
                  let contender = create (3 + index * 3) store

                  for update, count, retains in
                      [ innerUpdate, 1UL, true
                        innerUpdate + " AND g.delta>=10", 0UL, true
                        innerUpdate + " AND a.delta>=10", 0UL, true
                        innerUpdate + " AND g.id=2", 0UL, false
                        outerUpdate, 1UL, true
                        derivedUpdate, 1UL, true
                        cteUpdate, 1UL, true ] do
                      let writing = run writer "BEGIN" (Affected 0UL)
                      let writing = run writing update (Affected count)

                      let reading = run contender "BEGIN" (Affected 0UL)
                      let reading, shared = handle reading "SELECT id FROM gate WHERE id=1 FOR SHARE NOWAIT"
                      let reading = run reading "ROLLBACK" (Affected 0UL)
                      let reading = run reading "BEGIN" (Affected 0UL)
                      let reading, exclusive = handle reading "SELECT id FROM gate WHERE id=1 FOR UPDATE NOWAIT"
                      let reading, disjoint = handle reading "SELECT id FROM gate WHERE id=2 FOR UPDATE NOWAIT"
                      run reading "ROLLBACK" (Affected 0UL) |> ignore
                      run writing "ROLLBACK" (Affected 0UL) |> ignore

                      match shared, exclusive, disjoint, retains with
                      | ResultSet(_, [ [ Some "1" ] ]), Err(3572, _), ResultSet(_, [ [ Some "2" ] ]), true
                      | ResultSet(_, [ [ Some "1" ] ]), ResultSet(_, [ [ Some "1" ] ]), ResultSet(_, [ [ Some "2" ] ]), false -> ()
                      | _ -> failtestf "%s: unexpected locks for %s, got %A, %A and %A" isolation update shared exclusive disjoint

                  for replacesExisting, update in [ false, innerUpdate; true, innerUpdate; false, derivedUpdate; true, cteUpdate ] do
                      if not replacesExisting then run setup "DELETE FROM gate WHERE id=1" (Affected 1UL) |> ignore
                      let owner = run (create (4 + index * 3) store) "BEGIN" (Affected 0UL)
                      let owner =
                          if replacesExisting then run owner "DELETE FROM gate WHERE id=1" (Affected 1UL)
                          else owner
                      let owner = run owner "INSERT INTO gate VALUES (1,19)" (Affected 1UL)
                      let writing = run writer "BEGIN" (Affected 0UL)
                      let pending = Threading.Tasks.Task.Run(fun () -> handle writing update)
                      let waited = not (pending.Wait(TimeSpan.FromMilliseconds 100.0))
                      run owner "COMMIT" (Affected 0UL) |> ignore
                      Expect.isTrue (pending.Wait(TimeSpan.FromSeconds 5.0)) "the outer read resumes after the insert commits"
                      Expect.isTrue waited "the outer read waits for the competing insert"
                      let writing, result = pending.GetAwaiter().GetResult()
                      Expect.equal result (Affected 1UL) "the outer read uses the published row"
                      match handle writing "SELECT n FROM parent WHERE id=1" |> snd with
                      | ResultSet(_, [ [ Some "32" ] ]) -> ()
                      | actual -> failtestf "expected the published delta to give n=32 at %s, got %A" isolation actual

                      let reading = run contender "BEGIN" (Affected 0UL)
                      let reading, exclusive = handle reading "SELECT id FROM gate WHERE id=1 FOR UPDATE NOWAIT"
                      run reading "ROLLBACK" (Affected 0UL) |> ignore
                      run writing "ROLLBACK" (Affected 0UL) |> ignore
                      match exclusive with
                      | Err(3572, _) -> ()
                      | actual -> failtestf "%s should retain the published row lock (replacing=%b), got %A" isolation replacesExisting actual
                      run setup "UPDATE gate SET delta=7 WHERE id=1" (Affected 1UL) |> ignore

          testCase "prepared in-memory XA retains locks for surviving writes"
          <| fun _ ->
              let run session sql expected =
                  let next, result = handle session sql
                  Expect.equal result (Affected expected) sql
                  next

              let store = Fsdb.Storage.create ()
              let setup = create 1 store
              for sql, count in
                  [ "CREATE TABLE parent (id INT PRIMARY KEY,n INT)", 0UL
                    "CREATE TABLE partner (id INT,seq INT,PRIMARY KEY(id,seq))", 0UL
                    "CREATE TABLE gate (id INT PRIMARY KEY,delta INT)", 0UL
                    "INSERT INTO parent VALUES (3,10),(4,10)", 2UL
                    "INSERT INTO partner VALUES (3,20)", 1UL
                    "INSERT INTO gate VALUES (1,7),(5,13)", 2UL
                    "CREATE VIEW active AS SELECT p.id,p.n,s.seq FROM parent p JOIN partner s ON p.id=s.id", 0UL ] do
                  run setup sql count |> ignore

              let probe = run (create 3 store) "SET SESSION innodb_lock_wait_timeout=1" 0UL
              let update =
                  "UPDATE active a JOIN gate g ON g.id=a.id SET a.n=a.n+g.delta WHERE a.id=3 AND a.seq BETWEEN 20 AND 22"

              for isolation, change, retainRow, retainGap, completion in
                  [ "REPEATABLE READ", "write", true, true, "COMMIT"
                    "READ COMMITTED", "write", true, false, "COMMIT"
                    "READ UNCOMMITTED", "write", true, false, "ROLLBACK"
                    "SERIALIZABLE", "write", true, true, "COMMIT"
                    "REPEATABLE READ", "no-op", false, false, "COMMIT"
                    "REPEATABLE READ", "savepoint", false, false, "COMMIT" ] do
                  let writer = run (create 2 store) $"SET SESSION TRANSACTION ISOLATION LEVEL {isolation}" 0UL
                  let writer = run writer "XA START 'branch'" 0UL
                  let writer = run writer "SAVEPOINT before_write" 0UL
                  let writer =
                      if change = "no-op" then run writer "UPDATE parent SET n=n WHERE id=3" 0UL
                      else run writer "UPDATE parent SET n=20 WHERE id=3" 1UL
                  let writer =
                      if change = "savepoint" then run writer "ROLLBACK TO SAVEPOINT before_write" 0UL
                      else writer
                  let writer = run writer update 0UL
                  let writer = run writer "XA END 'branch'" 0UL
                  run writer "XA PREPARE 'branch'" 0UL |> ignore

                  let attempt sql =
                      let transaction = run probe "START TRANSACTION" 0UL
                      let transaction, result = handle transaction sql
                      run transaction "ROLLBACK" 0UL |> ignore
                      result

                  let expectParent expected =
                      match handle probe "SELECT n FROM parent WHERE id=3" |> snd with
                      | ResultSet(_, [ [ Some n ] ]) -> Expect.equal n expected "the visible parent value"
                      | actual -> failtestf "expected one parent row, got %A" actual

                  try
                      expectParent "10"
                      match attempt "SELECT id FROM parent WHERE id=3 FOR UPDATE NOWAIT", retainRow with
                      | Err(3572, _), true | ResultSet(_, [ [ Some "3" ] ]), false -> ()
                      | actual, _ -> failtestf "%s %s: unexpected row lock result %A" isolation change actual

                      match attempt "INSERT INTO gate VALUES (3,0)", retainGap with
                      | Err(1205, _), true | Affected 1UL, false -> ()
                      | actual, _ -> failtestf "%s %s: unexpected gap lock result %A" isolation change actual

                      if isolation = "SERIALIZABLE" then
                          run probe "UPDATE parent SET n=99 WHERE id=4" 1UL |> ignore
                  finally
                      run probe $"XA {completion} 'branch'" 0UL |> ignore

                  let n = if retainRow && completion = "COMMIT" then "20" else "10"
                  expectParent n
                  if isolation = "SERIALIZABLE" then
                      match handle probe "SELECT n FROM parent WHERE id=4" |> snd with
                      | ResultSet(_, [ [ Some "99" ] ]) -> ()
                      | actual -> failtestf "the XA commit should preserve the disjoint write, got %A" actual
                  Expect.equal (attempt "INSERT INTO gate VALUES (3,0)") (Affected 1UL) "completion releases the gap"
                  if n = "20" then run setup "UPDATE parent SET n=10 WHERE id=3" 1UL |> ignore

          testCase "joined updates protect gaps in unsigned primary keys"
          <| fun _ ->
              let run session sql expected =
                  let next, result = handle session sql
                  Expect.equal result (Affected expected) sql
                  next

              let store = Fsdb.Storage.create ()
              let setup = create 1 store
              for sql, count in
                  [ "CREATE TABLE parent (id BIGINT UNSIGNED PRIMARY KEY,n INT)", 0UL
                    "CREATE TABLE partner (id BIGINT UNSIGNED,seq INT,PRIMARY KEY(id,seq))", 0UL
                    "CREATE TABLE gate (id BIGINT UNSIGNED PRIMARY KEY,delta INT)", 0UL
                    "INSERT INTO parent VALUES (9223372036854775811,10)", 1UL
                    "INSERT INTO partner VALUES (9223372036854775811,20)", 1UL
                    "INSERT INTO gate VALUES (9223372036854775809,7),(9223372036854775813,13)", 2UL
                    "CREATE VIEW active AS SELECT p.id,p.n,s.seq FROM parent p JOIN partner s ON p.id=s.id", 0UL ] do
                  run setup sql count |> ignore

              let writer = run (create 2 store) "SET SESSION TRANSACTION ISOLATION LEVEL REPEATABLE READ" 0UL
              let writer = run writer "START TRANSACTION" 0UL
              let update =
                  "UPDATE active a JOIN (SELECT id AS gate_id,delta FROM gate) g ON g.gate_id=a.id SET a.n=a.n+g.delta WHERE a.id=9223372036854775811 AND a.seq BETWEEN 20 AND 22"
              let writer = run writer update 0UL
              let contender = run (create 3 store) "SET SESSION innodb_lock_wait_timeout=1" 0UL

              try
                  run contender "INSERT INTO gate VALUES (9223372036854775808,0)" 1UL |> ignore
                  for sql in
                      [ "INSERT INTO gate VALUES (9223372036854775812,0)"
                        "UPDATE gate SET id=9223372036854775810 WHERE id=9223372036854775813" ] do
                      match handle contender sql |> snd with
                      | Err(1205, _) -> ()
                      | actual -> failtestf "expected a lock wait for %s, got %A" sql actual
              finally
                  run writer "ROLLBACK" 0UL |> ignore

              run contender "INSERT INTO gate VALUES (9223372036854775811,0)" 1UL |> ignore

          testCase "joined-view updates lock exact decimal partner keys and gaps"
          <| fun _ ->
              let run session sql expected =
                  let next, result = handle session sql
                  Expect.equal result (Affected expected) sql
                  next

              let store = Fsdb.Storage.create ()
              let setup = create 1 store
              for sql in
                  [ "CREATE TABLE parent (id DECIMAL(23,5) PRIMARY KEY,n INT)"
                    "CREATE TABLE partner (id DECIMAL(23,5),seq INT,PRIMARY KEY(id,seq))"
                    "CREATE TABLE gate (id DECIMAL(23,5) PRIMARY KEY,delta INT)"
                    "INSERT INTO parent VALUES (9007199254740993.00004,10),(9007199254740993,10),(9007199254740994,10)"
                    "INSERT INTO partner VALUES (9007199254740993.00004,20),(9007199254740993,20),(9007199254740994,20)"
                    "INSERT INTO gate VALUES (9007199254740993.00001,7),(9007199254740993.00009,13),(9007199254740994,19)"
                    "CREATE VIEW active AS SELECT p.id,p.n,s.seq FROM parent p JOIN partner s ON p.id=s.id" ] do
                  TestSupport.Sql.expectOk (handle setup sql |> snd) sql

              let contender = run (create 3 store) "SET SESSION innodb_lock_wait_timeout=1" 0UL
              let probe sql =
                  let transaction = run contender "START TRANSACTION" 0UL
                  let transaction, result = handle transaction sql
                  run transaction "ROLLBACK" 0UL |> ignore
                  result

              let update predicate =
                  "UPDATE active a JOIN (SELECT id AS gate_id,delta FROM gate) g ON g.gate_id=a.id "
                  + "SET a.n=a.n+g.delta WHERE a.seq BETWEEN 20 AND 22 AND " + predicate

              for isolation, predicate, affected, competing, waits in
                  [ "REPEATABLE READ", "a.id=9007199254740993.00004", 0UL, "INSERT INTO gate VALUES (9007199254740993.00005,0)", true
                    "READ COMMITTED", "a.id=9007199254740993.00004", 0UL, "INSERT INTO gate VALUES (9007199254740993.00005,0)", false
                    "REPEATABLE READ", "a.id=9007199254740993", 0UL, "INSERT INTO gate VALUES (9007199254740993,0)", true
                    "READ COMMITTED", "a.id=9007199254740994 AND a.id=9007199254740994.0", 1UL, "UPDATE gate SET delta=32 WHERE id=9007199254740994", true
                    "READ COMMITTED", "a.id=9007199254740993.00004e0", 1UL, "UPDATE gate SET delta=32 WHERE id=9007199254740994", true
                    "READ COMMITTED", "a.id=9007199254740993.00004e0", 1UL, "UPDATE partner SET seq=32 WHERE id=9007199254740994", true
                    "REPEATABLE READ", "a.id=9007199254740993.00004e0", 1UL, "UPDATE parent SET n=32 WHERE id=9007199254740993.00004", false
                    "REPEATABLE READ", "a.id=9007199254740994", 1UL, "UPDATE partner SET seq=32 WHERE id=9007199254740993.00004", false
                    "REPEATABLE READ", "a.id=9007199254740993.000041", 0UL, "INSERT INTO gate VALUES (9007199254740993.00005,0)", false ] do
                  let writer = run (create 2 store) ("SET SESSION TRANSACTION ISOLATION LEVEL " + isolation) 0UL
                  let writer = run writer "START TRANSACTION" 0UL
                  let writer = run writer (update predicate) affected
                  try
                      let result = probe competing
                      if waits then TestSupport.Sql.expectError 1205 result predicate
                      else Expect.equal result (Affected 1UL) predicate
                  finally
                      run writer "ROLLBACK" 0UL |> ignore

              run setup "DELETE FROM gate WHERE id=9007199254740994" 1UL |> ignore
              for finish, expected in [ "ROLLBACK", 0UL; "COMMIT", 1UL ] do
                  let owner = run contender "BEGIN" 0UL
                  let owner = run owner "INSERT INTO gate VALUES(9007199254740994,19)" 1UL
                  let writer = run (create 2 store) "BEGIN" 0UL
                  let pending = Threading.Tasks.Task.Run(fun () -> handle writer (update "a.id=9007199254740993.00004e0"))
                  let _, waited = observeLockWait store pending 3.0
                  run owner finish 0UL |> ignore
                  Expect.isTrue (pending.Wait(TimeSpan.FromSeconds 4.)) "the owner released the key"
                  let writer, result = pending.Result
                  run writer "ROLLBACK" 0UL |> ignore
                  Expect.isTrue waited "the update waited for the pending gate row"
                  Expect.equal result (Affected expected) finish

          testCase "joined-view updates lock binary text and date partner keys"
          <| fun _ ->
              let cases =
                  [ "VARBINARY(4)", "X'10'", "X'50'", "X'40'", "X'20'", "X'60'", "X'50'"
                    "VARCHAR(12) COLLATE utf8mb4_0900_ai_ci", "'A'", "'G'", "'É'", "'B'", "'H'", "'g'"
                    "DATE", "DATE '2026-01-01'", "DATE '2026-01-05'", "DATE '2026-01-03'", "DATE '2026-01-02'", "DATE '2026-01-06'", "DATE '2026-01-05'" ]
              for keyType, lower, upper, missing, inside, outside, hit in cases do
                  let store = Fsdb.Storage.create ()
                  let run session sql expected =
                      let next, result = handle session sql
                      Expect.equal result (Affected expected) sql
                      next

                  let setup = create 1 store
                  for sql, affected in
                      [ $"CREATE TABLE parent(id {keyType} PRIMARY KEY,n INT)", 0UL
                        $"CREATE TABLE partner(id {keyType}, seq INT, PRIMARY KEY(id,seq))", 0UL
                        $"CREATE TABLE gate(id {keyType} PRIMARY KEY,delta INT)", 0UL
                        $"INSERT INTO parent VALUES({missing},10),({upper},10)", 2UL
                        $"INSERT INTO partner VALUES({missing},20),({upper},20)", 2UL
                        $"INSERT INTO gate VALUES({lower},1),({upper},2)", 2UL
                        "CREATE VIEW active AS SELECT p.id,p.n,s.seq FROM parent p JOIN partner s ON p.id=s.id", 0UL ] do
                      run setup sql affected |> ignore

                  let contender = run (create 3 store) "SET SESSION innodb_lock_wait_timeout=1" 0UL
                  let probe sql =
                      let transaction = run contender "START TRANSACTION" 0UL
                      let transaction, result = handle transaction sql
                      run transaction "ROLLBACK" 0UL |> ignore
                      result

                  let update key =
                      $"UPDATE active a JOIN gate g ON g.id=a.id SET a.n=a.n+g.delta WHERE a.id={key} AND a.seq=20"

                  for isolation in [ "READ COMMITTED"; "REPEATABLE READ" ] do
                      let writer = run (create 2 store) ("SET SESSION TRANSACTION ISOLATION LEVEL " + isolation) 0UL
                      let writer = run writer "START TRANSACTION" 0UL
                      let writer = run writer (update missing) 0UL
                      let writer = run writer (update hit) 1UL
                      try
                          let result = probe $"INSERT INTO gate VALUES({inside},0)"
                          if isolation = "REPEATABLE READ" then TestSupport.Sql.expectError 1205 result keyType
                          else Expect.equal result (Affected 1UL) keyType
                          Expect.equal (probe $"INSERT INTO gate VALUES({outside},0)") (Affected 1UL) keyType
                          TestSupport.Sql.expectError 1205 (probe $"UPDATE gate SET delta=4 WHERE id={upper}") keyType
                      finally
                          run writer "ROLLBACK" 0UL |> ignore

          testCase "joined-view updates lock explicit keys across mixed collations"
          <| fun _ ->
              let run session sql expected =
                  let next, result = handle session sql
                  Expect.equal result (Affected expected) sql
                  next

              let store = Fsdb.Storage.create ()
              let setup = create 1 store
              let driverKey = "VARCHAR(12) CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci"
              for sql, affected in
                  [ $"CREATE TABLE parent(id {driverKey} PRIMARY KEY,n INT)", 0UL
                    $"CREATE TABLE partner(id {driverKey},seq INT,PRIMARY KEY(id,seq))", 0UL
                    "CREATE TABLE gate(id VARCHAR(12) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin PRIMARY KEY,delta INT)", 0UL
                    "INSERT INTO parent VALUES('G',10)", 1UL
                    "INSERT INTO partner VALUES('G',20)", 1UL
                    "INSERT INTO gate VALUES('A',1),('G',2),('g',3)", 3UL
                    "CREATE VIEW active AS SELECT p.id,p.n,s.seq FROM parent p JOIN partner s ON p.id=s.id", 0UL ] do
                  run setup sql affected |> ignore

              let contender = run (create 3 store) "SET SESSION innodb_lock_wait_timeout=1" 0UL
              let probe sql =
                  let transaction = run contender "START TRANSACTION" 0UL
                  let transaction, result = handle transaction sql
                  run transaction "ROLLBACK" 0UL |> ignore
                  result

              for isolation in [ "READ COMMITTED"; "REPEATABLE READ" ] do
                  let writer = run (create 2 store) ("SET SESSION TRANSACTION ISOLATION LEVEL " + isolation) 0UL
                  let writer = run writer "START TRANSACTION" 0UL
                  let update predicate = "UPDATE active a JOIN gate g ON g.id=a.id SET a.n=a.n+g.delta WHERE " + predicate
                  let writer = run writer (update "g.id='g'") 0UL
                  let writer = run writer (update "g.id='B'") 0UL
                  try
                      TestSupport.Sql.expectError 1205 (probe "UPDATE gate SET delta=9 WHERE id='g'") "the explicitly probed row waits"
                      Expect.equal (probe "UPDATE gate SET delta=9 WHERE id='G'") (Affected 1UL) "the other spelling stays unlocked"
                      let inserted = probe "INSERT INTO gate VALUES('B',0)"
                      if isolation = "REPEATABLE READ" then TestSupport.Sql.expectError 1205 inserted "the explicit missing key protects its gap"
                      else Expect.equal inserted (Affected 1UL) "the missing key takes no gap lock"
                  finally
                      run writer "ROLLBACK" 0UL |> ignore

          testCase "joined-view mixed-collation probes follow the locked driver spelling"
          <| fun _ ->
              let run session sql expected =
                  let next, result = handle session sql
                  Expect.equal result (Affected expected) sql
                  next

              let store = Fsdb.Storage.create ()
              let setup = create 1 store
              for sql in
                  [ "CREATE TABLE parent(id VARCHAR(12) COLLATE utf8mb4_0900_ai_ci PRIMARY KEY,n INT)"
                    "CREATE TABLE partner(id VARCHAR(12) COLLATE utf8mb4_0900_ai_ci,seq INT,PRIMARY KEY(id,seq))"
                    "CREATE TABLE gate(id VARCHAR(12) COLLATE utf8mb4_bin PRIMARY KEY,delta INT)"
                    "INSERT INTO parent VALUES('G',10)"
                    "INSERT INTO partner VALUES('G',20)"
                    "INSERT INTO gate VALUES('G',3),('g',5)"
                    "CREATE VIEW active AS SELECT p.id,p.n,s.seq FROM parent p JOIN partner s ON p.id=s.id" ] do
                  TestSupport.Sql.expectOk (handle setup sql |> snd) sql

              let probeSession = run (create 4 store) "SET SESSION innodb_lock_wait_timeout=1" 0UL
              let probe key =
                  let session = run probeSession "START TRANSACTION" 0UL
                  let session, result = handle session $"UPDATE gate SET delta=99 WHERE id='{key}'"
                  run session "ROLLBACK" 0UL |> ignore
                  result

              let owner = run (create 2 store) "START TRANSACTION" 0UL
              let owner, locked = handle owner "SELECT id FROM parent WHERE id='G' FOR UPDATE"
              Expect.equal locked (ResultSet([ "id" ], [ [ Some "G" ] ])) "the driver is locked before it changes"
              let writer = run (create 3 store) "START TRANSACTION" 0UL
              let update = "UPDATE active a JOIN (SELECT id AS gate_id,delta FROM gate) g ON g.gate_id=a.id SET a.n=a.n+g.delta WHERE a.id='g'"
              let waiting = Threading.Tasks.Task.Run(fun () -> handle writer update)
              try
                  Expect.isFalse (waiting.Wait(TimeSpan.FromMilliseconds 100.0)) "the update waits for the driver"
                  Expect.equal (probe "G") (Affected 1UL) "the old gate stays unlocked while the driver is held"
                  let owner = run owner "UPDATE parent SET id='g' WHERE id='G'" 1UL
                  run owner "COMMIT" 0UL |> ignore
                  Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "the update resumes after the driver commits"
                  let writer, result = waiting.GetAwaiter().GetResult()
                  try
                      Expect.equal result (Affected 1UL) "the new binary key matches"
                      Expect.equal (handle writer "SELECT id,n FROM parent" |> snd)
                          (ResultSet([ "id"; "n" ], [ [ Some "g"; Some "15" ] ])) "the update used the newly published spelling"
                      Expect.equal (probe "G") (Affected 1UL) "the old spelling stays unlocked"
                      TestSupport.Sql.expectError 1205 (probe "g") "the newly matched gate row stays locked"
                  finally
                      run writer "ROLLBACK" 0UL |> ignore
              finally
                  handle owner "ROLLBACK" |> ignore

              run setup "DELETE FROM parent WHERE id='g'" 1UL |> ignore
              let inserter = run (create 5 store) "START TRANSACTION" 0UL
              let inserter = run inserter "INSERT INTO parent VALUES('G',10)" 1UL
              let writer = run (create 6 store) "START TRANSACTION" 0UL
              let waiting = Threading.Tasks.Task.Run(fun () -> handle writer update)
              try
                  Expect.isFalse (waiting.Wait(TimeSpan.FromMilliseconds 100.0)) "the update waits for the pending driver insert"
                  run inserter "COMMIT" 0UL |> ignore
                  Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "the update resumes after the insert commits"
                  let writer, result = waiting.GetAwaiter().GetResult()
                  try
                      Expect.equal result (Affected 1UL) "the committed driver participates in the update"
                      TestSupport.Sql.expectError 1205 (probe "G") "the inserted driver's spelling identifies the locked gate row"
                      Expect.equal (probe "g") (Affected 1UL) "the alternate spelling stays unlocked"
                  finally
                      run writer "ROLLBACK" 0UL |> ignore
              finally
                  handle inserter "ROLLBACK" |> ignore

          testCase "joined-view primary gaps follow savepoints and consistent read views"
          <| fun _ ->
              let run session sql expected =
                  let next, result = handle session sql
                  Expect.equal result (Affected expected) sql
                  next

              let store = Fsdb.Storage.create ()
              let setup = create 1 store
              for sql, count in
                  [ "CREATE TABLE parent (id INT PRIMARY KEY,n INT)", 0UL
                    "CREATE TABLE partner (id INT,seq INT,PRIMARY KEY(id,seq))", 0UL
                    "CREATE TABLE gate (id INT PRIMARY KEY,delta INT)", 0UL
                    "INSERT INTO parent VALUES (3,10)", 1UL
                    "INSERT INTO partner VALUES (3,20)", 1UL
                    "INSERT INTO gate VALUES (1,7),(5,13)", 2UL
                    "CREATE VIEW active AS SELECT p.id,p.n,s.seq FROM parent p JOIN partner s ON p.id=s.id", 0UL ] do
                  run setup sql count |> ignore

              let writer = run (create 2 store) "START TRANSACTION" 0UL
              let writer = run writer "SAVEPOINT before_lookup" 0UL
              let update =
                  "UPDATE active a JOIN gate g ON g.id=a.id SET a.n=a.n+g.delta WHERE a.id=3 AND a.seq BETWEEN 20 AND 22"
              let writer = run writer update 0UL

              let contender = run (create 3 store) "SET SESSION innodb_lock_wait_timeout=1" 0UL
              let expectInsertWait sql =
                  match handle contender sql |> snd with
                  | Err(1205, _) -> ()
                  | result -> failtestf "expected an insertion wait for %s, got %A" sql result

              run contender "INSERT INTO gate VALUES (6,0)" 1UL |> ignore
              let blockedWrites = System.Diagnostics.Stopwatch.StartNew()
              expectInsertWait "INSERT INTO gate VALUES (3,0)"
              expectInsertWait "UPDATE gate SET id=4 WHERE id=5"
              Expect.isLessThan blockedWrites.Elapsed (TimeSpan.FromSeconds 10.0)
                  "autocommit writes use the session lock wait timeout"

              let longWait = run (create 4 store) "SET SESSION innodb_lock_wait_timeout=1073741824" 0UL
              let waiting = Threading.Tasks.Task.Run(fun () -> handle longWait "INSERT INTO gate VALUES (2,0)")
              try
                  Expect.isFalse (waiting.Wait(TimeSpan.FromMilliseconds 100.0)) "the insert waits for the gap"
                  run writer "ROLLBACK TO SAVEPOINT before_lookup" 0UL |> ignore
                  Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "rollback to savepoint wakes the waiting insert"
                  Expect.equal (waiting.GetAwaiter().GetResult() |> snd) (Affected 1UL) "the insert succeeds"
              finally
                  run writer "ROLLBACK" 0UL |> ignore

              run contender "UPDATE gate SET id=4 WHERE id=5" 1UL |> ignore

              run setup "TRUNCATE TABLE gate" 0UL |> ignore
              run setup "INSERT INTO gate VALUES (1,7),(5,13)" 2UL |> ignore
              let writer = run (create 2 store) "START TRANSACTION" 0UL
              let writer = run writer update 0UL
              try
                  let reader = run (create 5 store) "START TRANSACTION" 0UL
                  let reader, seen = handle reader "SELECT COUNT(*) FROM gate"
                  try
                      match seen with
                      | ResultSet(_, [ [ Some "2" ] ]) -> ()
                      | actual -> failtestf "expected the reader to see the predecessor, got %A" actual
                      run setup "DELETE FROM gate WHERE id=1" 1UL |> ignore
                      let inserting = run contender "START TRANSACTION" 0UL
                      let inserting = run inserting "INSERT INTO gate VALUES (0,0)" 1UL
                      run inserting "ROLLBACK" 0UL |> ignore
                  finally
                      run reader "ROLLBACK" 0UL |> ignore
                  expectInsertWait "INSERT INTO gate VALUES (0,0)"
              finally
                  run writer "ROLLBACK" 0UL |> ignore

          testCase "an UPDATE reports a duplicate after waiting for a unique secondary key"
          <| fun _ ->
              let run session sql expected =
                  let next, result = handle session sql
                  Expect.equal result expected sql
                  next

              for transactional, transactionEnd in
                  [ false, "COMMIT"; true, "COMMIT"; false, "ROLLBACK"; true, "ROLLBACK" ] do
                  let store = Fsdb.Storage.create ()
                  let setup = create 1 store
                  run setup "CREATE TABLE moved_key(id INT PRIMARY KEY,k INT UNIQUE,qty INT)" (Affected 0UL) |> ignore
                  run setup "INSERT INTO moved_key VALUES(1,1,5)" (Affected 1UL) |> ignore
                  let owner = run (create 2 store) "START TRANSACTION" (Affected 0UL)
                  let owner = run owner "INSERT INTO moved_key VALUES(9,2,7)" (Affected 1UL)
                  let waiter = create 3 store
                  let waiter = if transactional then run waiter "START TRANSACTION" (Affected 0UL) else waiter

                  use started = new Threading.ManualResetEventSlim()
                  let pending =
                      Threading.Tasks.Task.Run(fun () ->
                          started.Set()
                          handle waiter "UPDATE moved_key SET k=2,qty=9 WHERE id=1")
                  Expect.isTrue (started.Wait 5000) "the UPDATE starts"
                  let blocked = not (pending.Wait 100)
                  run owner transactionEnd (Affected 0UL) |> ignore
                  Expect.isTrue (pending.Wait 5000) "the UPDATE resumes"
                  let waiter, result = pending.GetAwaiter().GetResult()
                  let expectedResult =
                      if transactionEnd = "COMMIT" then
                          Err(1062, "Duplicate entry '2' for key 'moved_key.k'")
                      else Affected 1UL
                  Expect.equal result expectedResult transactionEnd
                  Expect.isTrue blocked "UPDATE waits for the destination key"
                  if transactional then run waiter "COMMIT" (Affected 0UL) |> ignore
                  let expectedRows =
                      if transactionEnd = "COMMIT" then
                          [ [ Some "1"; Some "1"; Some "5" ]; [ Some "9"; Some "2"; Some "7" ] ]
                      else [ [ Some "1"; Some "2"; Some "9" ] ]
                  match handle setup "SELECT id,k,qty FROM moved_key ORDER BY id" |> snd with
                  | ResultSet(_, actual) -> Expect.equal actual expectedRows transactionEnd
                  | actual -> failtestf "expected rows after both transactions, got %A" actual

          testCase "batched UPDATE IGNORE rechecks moved unique keys after a wait"
          <| fun _ ->
              let run session sql expected =
                  let next, result = handle session sql
                  Expect.equal result expected sql
                  next

              for transactional, ending, qualified in
                  [ false, "COMMIT", false; true, "COMMIT", false; true, "ROLLBACK", false; true, "COMMIT", true ] do
                  let dataDir =
                      if transactional && ending = "COMMIT" && not qualified then
                          Some(TestSupport.directory "ignored-update-replay")
                      else None
                  let store =
                      match dataDir with
                      | None -> Fsdb.Storage.create ()
                      | Some dir ->
                          let store = Fsdb.Persistence.load dir
                          Fsdb.Persistence.attach dir store
                          store
                  let setup = create 1 store
                  let foreignKey =
                      if qualified then
                          run setup "CREATE DATABASE keys_db" (Affected 1UL) |> ignore
                          run setup "CREATE TABLE keys_db.parent(k INT PRIMARY KEY)" (Affected 0UL) |> ignore
                          run setup "INSERT INTO keys_db.parent VALUES(1),(2),(3),(5),(6)" (Affected 5UL) |> ignore
                          ",FOREIGN KEY(k) REFERENCES keys_db.parent(k)"
                      else ""
                  run setup $"CREATE TABLE moved_key(id INT PRIMARY KEY,k INT UNIQUE,qty INT{foreignKey})" (Affected 0UL)
                  |> ignore
                  run setup "INSERT INTO moved_key VALUES(1,1,5),(2,3,5),(3,5,5)" (Affected 3UL) |> ignore
                  let owner = run (create 2 store) "START TRANSACTION" (Affected 0UL)
                  let owner = run owner "INSERT INTO moved_key VALUES(9,2,7)" (Affected 1UL)
                  let waiter = create 3 store
                  let waiter = if transactional then run waiter "START TRANSACTION" (Affected 0UL) else waiter

                  use started = new Threading.ManualResetEventSlim()
                  let pending =
                      Threading.Tasks.Task.Run(fun () ->
                          started.Set()
                          handle waiter "UPDATE IGNORE moved_key SET k=CASE id WHEN 1 THEN 2 WHEN 2 THEN 1 ELSE 6 END,qty=qty+1 WHERE id<9 ORDER BY id")
                  Expect.isTrue (started.Wait 5000) "the UPDATE starts"
                  let blocked = not (pending.Wait 100)
                  run owner ending (Affected 0UL) |> ignore
                  Expect.isTrue (pending.Wait 5000) "the UPDATE resumes"
                  let waiter, result = pending.GetAwaiter().GetResult()
                  Expect.isTrue blocked "the update waits for the held destination key"
                  let committed = ending = "COMMIT"
                  Expect.equal result (Affected(if committed then 1UL else 3UL)) "only rows with available keys change"
                  let waiter, warnings = handle waiter "SHOW WARNINGS"
                  let duplicate key = [ Some "Warning"; Some "1062"; Some(sprintf "Duplicate entry '%d' for key 'moved_key.k'" key) ]
                  match warnings with
                  | ResultSet(_, actual) -> Expect.equal actual (if committed then [ duplicate 2; duplicate 1 ] else []) "warnings follow staged row order"
                  | other -> failtestf "expected warnings, got %A" other
                  if transactional then run waiter "COMMIT" (Affected 0UL) |> ignore
                  let expected =
                      if committed then [ [ 1; 1; 5 ]; [ 2; 3; 5 ]; [ 3; 6; 6 ]; [ 9; 2; 7 ] ]
                      else [ [ 1; 2; 6 ]; [ 2; 1; 6 ]; [ 3; 6; 6 ] ]
                  let reader =
                      dataDir |> Option.map (Fsdb.Persistence.load >> create 4) |> Option.defaultValue setup
                  match handle reader "SELECT id,k,qty FROM moved_key ORDER BY id" |> snd with
                  | ResultSet(_, actual) -> Expect.equal actual (expected |> List.map (List.map (string >> Some))) ending
                  | other -> failtestf "expected committed rows, got %A" other

          testCase "UPDATE IGNORE retains duplicate warnings in row order after a key wait"
          <| fun _ ->
              let run session sql expected =
                  let next, result = handle session sql
                  Expect.equal result expected sql
                  next

              for maxWarnings in [ 64; 2; 1; 0 ] do
                  let store = Fsdb.Storage.create ()
                  let setup = create 1 store
                  run setup "CREATE TABLE moved_key(id INT PRIMARY KEY,k INT UNIQUE,qty INT)" (Affected 0UL) |> ignore
                  run setup "INSERT INTO moved_key VALUES(1,1,5),(2,3,5),(3,5,5),(4,7,5)" (Affected 4UL) |> ignore
                  let owner = run (create 2 store) "START TRANSACTION" (Affected 0UL)
                  let owner = run owner "INSERT INTO moved_key VALUES(9,2,7)" (Affected 1UL)
                  let waiter = run (create 3 store) $"SET SESSION max_error_count={maxWarnings}" (Affected 0UL)

                  use started = new Threading.ManualResetEventSlim()
                  let pending =
                      Threading.Tasks.Task.Run(fun () ->
                          started.Set()
                          handle waiter "UPDATE IGNORE moved_key SET k=CASE id WHEN 1 THEN 2 WHEN 2 THEN 1 WHEN 3 THEN 7 ELSE 8 END,qty=qty+1 WHERE id<9 ORDER BY id")
                  Expect.isTrue (started.Wait 5000) "the UPDATE starts"
                  let blocked = not (pending.Wait 100)
                  run owner "COMMIT" (Affected 0UL) |> ignore
                  Expect.isTrue (pending.Wait 5000) "the UPDATE resumes"
                  let waiter, result = pending.GetAwaiter().GetResult()
                  Expect.isTrue blocked "the update waits for the held destination key"
                  Expect.equal result (Affected 1UL) "only the last candidate changes"
                  let waiter, warningCount = handle waiter "SHOW COUNT(*) WARNINGS"
                  match warningCount with
                  | ResultSet(_, rows) -> Expect.equal rows [ [ Some "3" ] ] "the total counts retained and discarded warnings"
                  | other -> failtestf "expected the warning count, got %A" other
                  let warning key = [ Some "Warning"; Some "1062"; Some $"Duplicate entry '{key}' for key 'moved_key.k'" ]
                  match handle waiter "SHOW WARNINGS" |> snd with
                  | ResultSet(_, rows) ->
                      Expect.equal rows ([ 2; 1; 7 ] |> List.truncate maxWarnings |> List.map warning) $"retention limit {maxWarnings}"
                  | other -> failtestf "expected retained warnings, got %A" other

          testCase "joined updates see the key committed during their wait with permanent or temporary sources"
          <| fun _ ->
              let run session sql expected =
                  let next, result = handle session sql
                  Expect.equal result expected sql
                  next

              for source, explicitTransaction, ignoreDuplicate, ending in
                  [ yield! [ for ignoreDuplicate in [ true; false ] do
                                 for ending in [ "COMMIT"; "ROLLBACK" ] do
                                     yield "", false, ignoreDuplicate, ending ]
                    yield! [ for explicitTransaction in [ true; false ] do
                                 for ignoreDuplicate in [ true; false ] do
                                     for ending in [ "COMMIT"; "ROLLBACK" ] do
                                         yield "TEMPORARY ", explicitTransaction, ignoreDuplicate, ending ] ] do
                  let store = Fsdb.Storage.create ()
                  let setup = create 1 store
                  run setup "CREATE TABLE target(id INT PRIMARY KEY,k INT UNIQUE,qty INT)" (Affected 0UL) |> ignore
                  run setup "INSERT INTO target VALUES(1,1,5),(3,5,5)" (Affected 2UL) |> ignore
                  let waiter = run (create 3 store) $"CREATE {source}TABLE selected(id INT PRIMARY KEY)" (Affected 0UL)
                  let waiter = run waiter "INSERT INTO selected VALUES(1),(3)" (Affected 2UL)
                  let waiter = if explicitTransaction then run waiter "START TRANSACTION" (Affected 0UL) else waiter
                  let owner = run (create 2 store) "START TRANSACTION" (Affected 0UL)
                  let owner = run owner "INSERT INTO target VALUES(9,2,7)" (Affected 1UL)
                  let update = if ignoreDuplicate then "UPDATE IGNORE" else "UPDATE"

                  use started = new Threading.ManualResetEventSlim()
                  let pending =
                      Threading.Tasks.Task.Run(fun () ->
                          started.Set()
                          handle waiter
                              $"{update} target a JOIN selected s ON s.id=a.id SET a.k=CASE a.id WHEN 1 THEN 2 ELSE 6 END,a.qty=a.qty+1")
                  Expect.isTrue (started.Wait 5000) "the joined update starts"
                  let blocked = not (pending.Wait 100)
                  run owner ending (Affected 0UL) |> ignore
                  Expect.isTrue (pending.Wait 5000) "the joined update resumes"
                  let waiter, result = pending.GetAwaiter().GetResult()
                  Expect.isTrue blocked "the joined update waits for the destination key"
                  let expectedResult =
                      match ignoreDuplicate, ending with
                      | _, "ROLLBACK" -> Affected 2UL
                      | true, _ -> Affected 1UL
                      | false, _ -> Err(1062, "Duplicate entry '2' for key 'target.k'")
                  Expect.equal result expectedResult ending
                  let waiter = if explicitTransaction then run waiter "COMMIT" (Affected 0UL) else waiter
                  let expected =
                      match ignoreDuplicate, ending with
                      | _, "ROLLBACK" -> [ [ 1; 2; 6 ]; [ 3; 6; 6 ] ]
                      | true, _ -> [ [ 1; 1; 5 ]; [ 3; 6; 6 ]; [ 9; 2; 7 ] ]
                      | false, _ -> [ [ 1; 1; 5 ]; [ 3; 5; 5 ]; [ 9; 2; 7 ] ]
                  match handle waiter "SELECT id,k,qty FROM target ORDER BY id" |> snd with
                  | ResultSet(_, actual) -> Expect.equal actual (expected |> List.map (List.map (string >> Some))) ending
                  | actual -> failtestf "expected committed rows, got %A" actual

          testCase "a cross-database cascade waits for the destination gap before publishing"
          <| fun _ ->
              let run session sql expected =
                  let next, result = handle session sql
                  Expect.equal result (Affected expected) sql
                  next

              let store = Fsdb.Storage.create ()
              let setup = create 1 store
              for sql, count in
                  [ "CREATE DATABASE keys_db", 1UL
                    "CREATE TABLE keys_db.source (id INT PRIMARY KEY)", 0UL
                    "CREATE TABLE gate (id INT PRIMARY KEY, FOREIGN KEY (id) REFERENCES keys_db.source (id) ON UPDATE CASCADE)", 0UL
                    "CREATE TABLE parent (id INT PRIMARY KEY,n INT)", 0UL
                    "CREATE TABLE partner (id INT,seq INT,PRIMARY KEY(id,seq))", 0UL
                    "CREATE VIEW active AS SELECT p.id,p.n,s.seq FROM parent p JOIN partner s ON p.id=s.id", 0UL
                    "INSERT INTO parent VALUES (3,10)", 1UL
                    "INSERT INTO partner VALUES (3,20)", 1UL
                    "INSERT INTO keys_db.source VALUES (1),(5)", 2UL
                    "INSERT INTO gate VALUES (1),(5)", 2UL ] do
                  run setup sql count |> ignore

              let writer = run (create 2 store) "START TRANSACTION" 0UL
              let missingProbe =
                  "UPDATE active a JOIN gate g ON g.id=a.id SET a.n=a.n+1 WHERE a.id=3 AND a.seq BETWEEN 20 AND 22"
              let writer = run writer missingProbe 0UL

              let cascade = "UPDATE keys_db.source SET id=4 WHERE id=5"
              let expectKeys session table ids =
                  match handle session $"SELECT id FROM {table} ORDER BY id" |> snd with
                  | ResultSet(_, rows) -> Expect.equal rows (ids |> List.map (fun id -> [ Some(string id) ])) table
                  | result -> failtestf "expected committed keys in %s, got %A" table result

              let contender = run (create 3 store) "SET SESSION innodb_lock_wait_timeout=1" 0UL
              match handle contender cascade |> snd with
              | Err(1205, _) -> ()
              | result -> failtestf "the cascade should time out, got %A" result
              expectKeys setup "keys_db.source" [ 1; 5 ]
              expectKeys setup "gate" [ 1; 5 ]

              let waiting = Threading.Tasks.Task.Run(fun () -> handle (create 4 store) cascade)
              try
                  Expect.isFalse (waiting.Wait(TimeSpan.FromMilliseconds 100.0)) "the cascade waits for the gap"
                  let unrelated = Threading.Tasks.Task.Run(fun () ->
                      run (create 5 store) "INSERT INTO keys_db.source VALUES (8)" 1UL
                      |> fun session -> run session "INSERT INTO gate VALUES (8)" 1UL)
                  Expect.isTrue (unrelated.Wait(TimeSpan.FromSeconds 5.0)) "a disjoint write commits while the cascade waits"
                  unrelated.GetAwaiter().GetResult() |> ignore
                  expectKeys setup "keys_db.source" [ 1; 5; 8 ]
                  expectKeys setup "gate" [ 1; 5; 8 ]
              finally
                  run writer "ROLLBACK" 0UL |> ignore

              Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "the cascade resumes after gap release"
              Expect.equal (waiting.GetAwaiter().GetResult() |> snd) (Affected 1UL) cascade
              expectKeys setup "keys_db.source" [ 1; 4; 8 ]
              expectKeys setup "gate" [ 1; 4; 8 ]

              let withShortWait connection = run (create connection store) "SET SESSION innodb_lock_wait_timeout=3" 0UL
              let writer = run (withShortWait 6) "START TRANSACTION" 0UL
              let writer = run writer missingProbe 0UL
              let competingCascade = "UPDATE keys_db.source SET id=2 WHERE id=4"
              let waiting = Threading.Tasks.Task.Run(fun () -> handle (withShortWait 7) competingCascade)
              try
                  Expect.isFalse (waiting.Wait(TimeSpan.FromMilliseconds 100.0)) "the cascade holds the parent row while waiting"
                  let rowResult = handle writer "UPDATE keys_db.source SET id=id WHERE id=4" |> snd
                  Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "the mixed lock cycle resolves"
                  let cascadeResult = waiting.GetAwaiter().GetResult() |> snd
                  match rowResult, cascadeResult with
                  | Err(1213, _), Affected 1UL ->
                      expectKeys setup "keys_db.source" [ 1; 2; 8 ]
                      expectKeys setup "gate" [ 1; 2; 8 ]
                  | Affected 0UL, Err(1213, _) ->
                      expectKeys setup "keys_db.source" [ 1; 4; 8 ]
                      expectKeys setup "gate" [ 1; 4; 8 ]
                  | results -> failtestf "expected one deadlock victim and one completed update, got %A" results
              finally
                  run writer "ROLLBACK" 0UL |> ignore

          testCase "a materialized joined update retains the rows read by its scan"
          <| fun _ ->
              let run session sql expected =
                  let next, result = handle session sql
                  Expect.equal result expected sql
                  next

              let store = Fsdb.Storage.create ()
              let setup = create 1 store
              for sql, count in
                  [ "CREATE TABLE parent (id INT PRIMARY KEY,n INT)", 0UL
                    "CREATE TABLE partner (id INT,seq INT,delta INT,PRIMARY KEY(id,seq))", 0UL
                    "CREATE TABLE gate (id INT PRIMARY KEY,delta INT)", 0UL
                    "INSERT INTO parent VALUES (3,10)", 1UL
                    "INSERT INTO partner VALUES (3,20,3)", 1UL
                    "INSERT INTO gate VALUES (1,7),(3,19),(5,13)", 3UL
                    "CREATE VIEW active AS SELECT p.id,p.n,s.seq,s.delta FROM parent p JOIN partner s ON p.id=s.id", 0UL ] do
                  run setup sql (Affected count) |> ignore

              let update prefix source =
                  $"{prefix} UPDATE active a JOIN {source} g ON g.id=a.id SET a.n=a.n+a.delta+g.delta WHERE a.id=3 AND a.seq BETWEEN 20 AND 22"

              for isolation, retainsOffset in [ "READ COMMITTED", false; "REPEATABLE READ", true ] do
                  let writer = run (create 2 store) $"SET SESSION TRANSACTION ISOLATION LEVEL {isolation}" (Affected 0UL)
                  let contender = create 3 store
                  for sql, affected, locked in
                      [ update "" "(SELECT id,delta FROM gate LIMIT 50)", 1UL, [ 1; 3; 5 ]
                        update "" "(SELECT id,delta FROM gate ORDER BY id LIMIT 1)", 0UL, [ 1 ]
                        update "" "(SELECT id,delta FROM gate ORDER BY id DESC LIMIT 1)", 0UL, [ 5 ]
                        update "" "(SELECT id,delta FROM gate ORDER BY id LIMIT 1 OFFSET 1)", 1UL, (if retainsOffset then [ 1; 3 ] else [ 3 ])
                        update "" "(SELECT id,delta FROM gate ORDER BY delta LIMIT 1)", 0UL, [ 1; 3; 5 ]
                        update "" "(SELECT DISTINCT id,delta FROM gate)", 1UL, [ 1; 3; 5 ]
                        update "" "(SELECT id,delta FROM gate ORDER BY id LIMIT 0)", 0UL, []
                        update "WITH gate_rows AS (SELECT id,delta FROM gate ORDER BY id LIMIT 1)" "gate_rows", 0UL, [ 1 ] ] do
                      let writing = run writer "BEGIN" (Affected 0UL)
                      let writing = run writing sql (Affected affected)
                      let mutable reading = run contender "BEGIN" (Affected 0UL)
                      for key in [ 1; 3; 5 ] do
                          let next, result = handle reading $"SELECT id FROM gate WHERE id={key} FOR UPDATE NOWAIT"
                          reading <- next
                          match result, List.contains key locked with
                          | Err(3572, _), true -> ()
                          | ResultSet(_, [ [ Some actual ] ]), false when actual = string key -> ()
                          | _ -> failtestf "%s, %s: unexpected lock on key %d: %A" isolation sql key result
                      run reading "ROLLBACK" (Affected 0UL) |> ignore
                      run writing "ROLLBACK" (Affected 0UL) |> ignore

              let owner = run (create 4 store) "BEGIN" (Affected 0UL)
              let owner = run owner "UPDATE gate SET delta=21 WHERE id=1" (Affected 1UL)
              let writer = run (create 5 store) "SET SESSION TRANSACTION ISOLATION LEVEL READ COMMITTED" (Affected 0UL)
              let writer = run writer "BEGIN" (Affected 0UL)
              let sql = update "" "(SELECT id,delta FROM gate ORDER BY id LIMIT 1 OFFSET 1)"
              let pending = Threading.Tasks.Task.Run(fun () -> handle writer sql)
              let waited = not (pending.Wait(TimeSpan.FromMilliseconds 150.0))
              run owner "ROLLBACK" (Affected 0UL) |> ignore
              Expect.isTrue waited "the inner scan waits on the skipped row"
              Expect.isTrue (pending.Wait(TimeSpan.FromSeconds 5.0)) "the scan resumes after rollback"
              let writer, result = pending.GetAwaiter().GetResult()
              Expect.equal result (Affected 1UL) "the selected row still supplies the update"
              let reader = run (create 6 store) "BEGIN" (Affected 0UL)
              let reader, result = handle reader "SELECT id FROM gate WHERE id=1 FOR UPDATE NOWAIT"
              run reader "ROLLBACK" (Affected 0UL) |> ignore
              run writer "ROLLBACK" (Affected 0UL) |> ignore
              match result with
              | Err(3572, _) -> ()
              | _ -> failtestf "the scan should retain the skipped row after waiting, got %A" result

          testCase "a lower-isolation joined update waits for the range boundary without retaining its lock"
          <| fun _ ->
              let run session sql expected =
                  let next, result = handle session sql
                  Expect.equal result expected sql
                  next

              for isolation in [ "READ COMMITTED"; "READ UNCOMMITTED" ] do
                  let store = Fsdb.Storage.create ()
                  let setup = create 1 store
                  for sql, count in
                      [ "CREATE TABLE parent (id INT PRIMARY KEY,n INT)", 0UL
                        "CREATE TABLE partner (id INT,seq INT,delta INT,PRIMARY KEY(id,seq))", 0UL
                        "CREATE TABLE gate (id INT PRIMARY KEY)", 0UL
                        "INSERT INTO parent VALUES (1,10)", 1UL
                        "INSERT INTO gate VALUES (1)", 1UL
                        "INSERT INTO partner VALUES (1,20,3),(1,22,1),(1,100,7),(1,101,9)", 4UL
                        "CREATE VIEW active AS SELECT p.id,p.n,s.delta,s.seq FROM parent p JOIN partner s ON p.id=s.id", 0UL ] do
                      run setup sql (Affected count) |> ignore

                  let owner = run (create 2 store) "BEGIN" (Affected 0UL)
                  let owner = run owner "UPDATE partner SET delta=99 WHERE id=1 AND seq=100" (Affected 1UL)
                  let writer = run (create 3 store) $"SET SESSION TRANSACTION ISOLATION LEVEL {isolation}" (Affected 0UL)
                  let writer = run writer "BEGIN" (Affected 0UL)
                  let update = "UPDATE active a JOIN gate g ON g.id=a.id SET a.n=a.n+a.delta WHERE a.id=1 AND a.seq BETWEEN 20 AND 22 AND a.delta>=3"
                  let pending = Threading.Tasks.Task.Run(fun () -> handle writer update)
                  let waited = not (pending.Wait(TimeSpan.FromMilliseconds 200.0))
                  run owner "COMMIT" (Affected 0UL) |> ignore
                  Expect.isTrue (pending.Wait(TimeSpan.FromSeconds 5.0)) "the view writer resumes at the boundary"
                  let writer, result = pending.GetAwaiter().GetResult()
                  Expect.equal result (Affected 1UL) "only the matching row supplies the update"
                  Expect.isTrue waited "the writer waits on the first record after its range"

                  let contender = create 4 store
                  run contender "UPDATE partner SET delta=8 WHERE id=1 AND seq=100" (Affected 1UL) |> ignore
                  run contender "UPDATE partner SET delta=2 WHERE id=1 AND seq=22" (Affected 1UL) |> ignore
                  let contender = run contender "BEGIN" (Affected 0UL)
                  let competing = Threading.Tasks.Task.Run(fun () -> handle contender "UPDATE partner SET delta=9 WHERE id=1 AND seq=20")
                  let stillLocked = not (competing.Wait(TimeSpan.FromMilliseconds 200.0))
                  run writer "COMMIT" (Affected 0UL) |> ignore
                  Expect.isTrue (competing.Wait(TimeSpan.FromSeconds 5.0)) "the matching partner unlocks when the writer commits"
                  Expect.isTrue stillLocked "the matching partner remains locked until the writer commits"
                  let contender, result = competing.GetAwaiter().GetResult()
                  Expect.equal result (Affected 1UL) "the competing write resumes"
                  run contender "COMMIT" (Affected 0UL) |> ignore

                  run setup "DELETE FROM partner WHERE id=1 AND seq=20" (Affected 1UL) |> ignore
                  let owner = run (create 5 store) "BEGIN" (Affected 0UL)
                  let owner = run owner "INSERT INTO partner VALUES (1,21,7)" (Affected 1UL)
                  let waiter = run (create 6 store) $"SET SESSION TRANSACTION ISOLATION LEVEL {isolation}" (Affected 0UL)
                  let pending = Threading.Tasks.Task.Run(fun () -> handle waiter update)
                  let waited = not (pending.Wait(TimeSpan.FromMilliseconds 200.0))
                  run owner "COMMIT" (Affected 0UL) |> ignore
                  Expect.isTrue (pending.Wait(TimeSpan.FromSeconds 5.0)) "the writer resumes after the insert commits"
                  Expect.isTrue waited "the writer waits on a qualifying pending insert"
                  Expect.equal (pending.GetAwaiter().GetResult() |> snd) (Affected 1UL) "the committed insert supplies the update"
                  Expect.equal (handle setup "SELECT n FROM parent" |> snd |> function ResultSet(_, rows) -> rows | _ -> [])
                      [ [ Some "20" ] ] "both updates use the committed partner values"

          testCase "joined view updates read partner versions without locking at lower isolation levels"
          <| fun _ ->
              for isolation, first, second in [ "READ COMMITTED", "13", "112"; "READ UNCOMMITTED", "109", "208" ] do
                  let store = Fsdb.Storage.create ()
                  let setup = create 1 store
                  let run session sql expected =
                      let next, result = handle session sql
                      Expect.equal result expected sql
                      next
                  let checkValue session value =
                      match handle session "SELECT n FROM parent WHERE id=1" |> snd with
                      | ResultSet(_, [ [ Some actual ] ]) -> Expect.equal actual value isolation
                      | actual -> failtestf "expected the target value, got %A" actual

                  for sql, count in
                      [ "CREATE TABLE parent (id INT PRIMARY KEY,n INT)", 0UL
                        "CREATE TABLE partner (id INT,seq INT,delta INT,PRIMARY KEY(id,seq))", 0UL
                        "INSERT INTO parent VALUES (1,10)", 1UL
                        "INSERT INTO partner VALUES (1,20,3),(1,100,7)", 2UL
                        "CREATE VIEW active AS SELECT p.id,p.n,s.delta,s.seq FROM parent p JOIN partner s ON p.id=s.id", 0UL ] do
                      run setup sql (Affected count) |> ignore

                  let owner = run (create 2 store) "BEGIN" (Affected 0UL)
                  let owner = run owner "UPDATE partner SET delta=99 WHERE id=1 AND seq=20" (Affected 1UL)
                  let waiter = run (create 3 store) $"SET SESSION TRANSACTION ISOLATION LEVEL {isolation}" (Affected 0UL)
                  let waiter = run waiter "SET innodb_lock_wait_timeout=1" (Affected 0UL)
                  let waiter = run waiter "BEGIN" (Affected 0UL)
                  let update = "UPDATE active SET n=n+delta WHERE id=1 AND seq>=20 AND seq<=21"
                  let waiter, result = handle waiter update
                  if result = Affected 1UL then checkValue waiter first
                  run owner "COMMIT" (Affected 0UL) |> ignore
                  Expect.equal result (Affected 1UL) "a held partner row does not block the view update"
                  let waiter = run waiter update (Affected 1UL)
                  checkValue waiter second

                  let targetWriter = run (create 4 store) $"SET SESSION TRANSACTION ISOLATION LEVEL {isolation}" (Affected 0UL)
                  let targetWriter = run targetWriter "SET innodb_lock_wait_timeout=1" (Affected 0UL)
                  let targetWriter = run targetWriter "BEGIN" (Affected 0UL)
                  let targetWriter, result = handle targetWriter update
                  run targetWriter "ROLLBACK" (Affected 0UL) |> ignore
                  run waiter "COMMIT" (Affected 0UL) |> ignore
                  match result with
                  | Err(1205, _) -> ()
                  | other -> failtestf "the write target must still block a competing update, got %A" other
                  checkValue setup second

          testCase "joined view update rechecks a changed read source after waiting"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let setup = create 1 store
              handle setup "CREATE TABLE tx_source_target (id INT PRIMARY KEY, n INT)" |> ignore
              handle setup "CREATE TABLE tx_source_lookup (id INT PRIMARY KEY, flag INT)" |> ignore
              handle setup "INSERT INTO tx_source_target VALUES (1, 0)" |> ignore
              handle setup "INSERT INTO tx_source_lookup VALUES (1, 1)" |> ignore
              handle setup
                  "CREATE VIEW tx_source_view AS SELECT t.id,t.n,s.flag FROM tx_source_target t JOIN tx_source_lookup s ON s.id=t.id"
              |> ignore
              let owner, _ = handle (create 2 store) "BEGIN"
              let owner, changedTarget = handle owner "UPDATE tx_source_target SET n=n+1 WHERE id=1"
              Expect.equal changedTarget (Affected 1UL) "the owner changes the target"
              let owner, changedSource = handle owner "UPDATE tx_source_lookup SET flag=0 WHERE id=1"
              Expect.equal changedSource (Affected 1UL) "the owner changes the read source"
              let waiter, _ = handle (create 3 store) "SET innodb_lock_wait_timeout = 5"
              let waiter, _ = handle waiter "BEGIN"
              let waiting =
                  Threading.Tasks.Task.Run(fun () ->
                      handle waiter "UPDATE tx_source_view SET n=n+1 WHERE id=1 AND flag=1")
              let blocked = not (waiting.Wait(TimeSpan.FromMilliseconds 100.0))
              Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "the owner commits"
              Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "the view writer resumes"
              Expect.isTrue blocked "the view writer waits for the target or source"
              let waiter, result = waiting.GetAwaiter().GetResult()
              Expect.equal result (Affected 0UL) "the committed source no longer matches"
              Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "the view writer commits"
              match handle setup "SELECT n FROM tx_source_target WHERE id=1" |> snd with
              | ResultSet(_, [ [ Some "1" ] ]) -> ()
              | actual -> failtestf "the target should have only the owner's update, got %A" actual

              handle setup "UPDATE tx_source_lookup SET flag=1 WHERE id=1" |> ignore
              let owner, _ = handle (create 4 store) "BEGIN"
              let owner, changedSource = handle owner "UPDATE tx_source_lookup SET flag=0 WHERE id=1"
              Expect.equal changedSource (Affected 1UL) "the owner holds only the source row"
              let waiter, _ = handle (create 5 store) "SET innodb_lock_wait_timeout = 5"
              let waiter, _ = handle waiter "BEGIN"
              let waiting =
                  Threading.Tasks.Task.Run(fun () ->
                      handle waiter "UPDATE tx_source_view SET n=n+1 WHERE id=1 AND flag=1")
              let blocked = not (waiting.Wait(TimeSpan.FromMilliseconds 100.0))
              Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "the source owner commits"
              Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "the source-only waiter finishes"
              let waiter, result = waiting.GetAwaiter().GetResult()
              Expect.isTrue blocked (sprintf "the view writer waits for its joined source; result %A" result)
              Expect.equal result (Affected 0UL) "the committed source no longer matches"
              Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "the source-only waiter commits"

              handle setup "INSERT INTO tx_source_target VALUES (2, 0)" |> ignore
              handle setup "INSERT INTO tx_source_lookup VALUES (2, 1)" |> ignore
              let owner, _ = handle (create 6 store) "BEGIN"
              let owner, changedSource = handle owner "UPDATE tx_source_lookup SET flag=1 WHERE id=1"
              Expect.equal changedSource (Affected 1UL) "the owner holds row 1"
              let waiter, _ = handle (create 7 store) "BEGIN"
              let waiting =
                  Threading.Tasks.Task.Run(fun () ->
                      handle waiter "UPDATE tx_source_view SET n=n+1 WHERE id=2 AND flag=1")
              let completed = waiting.Wait(TimeSpan.FromMilliseconds 500.0)
              Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "the disjoint source owner commits"
              Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "the disjoint writer finishes"
              Expect.isTrue completed "row 2 does not wait for locked source row 1"
              let waiter, result = waiting.GetAwaiter().GetResult()
              Expect.equal result (Affected 1UL) "the disjoint writer updates row 2"
              Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "the disjoint writer commits"
              match handle setup "SELECT id,n FROM tx_source_target ORDER BY id" |> snd with
              | ResultSet(_, [ [ Some "1"; Some "1" ]; [ Some "2"; Some "1" ] ]) -> ()
              | actual -> failtestf "the disjoint target row should be updated, got %A" actual

              handle setup "CREATE TABLE tx_source_outer (id INT PRIMARY KEY)" |> ignore
              handle setup "INSERT INTO tx_source_outer VALUES (1), (2)" |> ignore
              let owner, _ = handle (create 8 store) "BEGIN"
              let owner, changedSource = handle owner "UPDATE tx_source_lookup SET flag=0 WHERE id=1"
              Expect.equal changedSource (Affected 1UL) "the owner holds the joined-view source"
              let waiter, _ = handle (create 9 store) "SET innodb_lock_wait_timeout = 5"
              let waiter, _ = handle waiter "BEGIN"
              let waiting =
                  Threading.Tasks.Task.Run(fun () ->
                      handle waiter
                          "UPDATE tx_source_view v JOIN tx_source_outer x ON x.id=v.id SET v.n=v.n+1 WHERE v.id=1 AND v.flag=1")
              let blocked = not (waiting.Wait(TimeSpan.FromMilliseconds 100.0))
              Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "the outer source owner commits"
              Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "the outer joined writer finishes"
              let waiter, result = waiting.GetAwaiter().GetResult()
              Expect.isTrue blocked (sprintf "the outer joined writer waits for its source; result %A" result)
              Expect.equal result (Affected 0UL) "the committed source no longer matches the outer joined write"
              Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "the outer joined writer commits"

              let owner, _ = handle (create 10 store) "BEGIN"
              let owner, changedSource = handle owner "UPDATE tx_source_lookup SET flag=1 WHERE id=1"
              Expect.equal changedSource (Affected 1UL) "the owner holds source row 1"
              let waiter, _ = handle (create 11 store) "BEGIN"
              let waiting =
                  Threading.Tasks.Task.Run(fun () ->
                      handle waiter
                          "UPDATE tx_source_view v JOIN tx_source_outer x ON x.id=v.id SET v.n=v.n+1 WHERE v.id=2 AND v.flag=1")
              let completed = waiting.Wait(TimeSpan.FromMilliseconds 500.0)
              Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "the disjoint outer source owner commits"
              Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "the disjoint outer writer finishes"
              Expect.isTrue completed "the outer joined writer does not wait for an unrelated source row"
              let waiter, result = waiting.GetAwaiter().GetResult()
              Expect.equal result (Affected 1UL) "the disjoint outer writer updates row 2"
              Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "the disjoint outer writer commits"

              let owner, _ = handle (create 12 store) "BEGIN"
              let owner, changedSource = handle owner "UPDATE tx_source_lookup SET flag=0 WHERE id=1"
              Expect.equal changedSource (Affected 1UL) "the owner holds the source after a read-first join"
              let waiter, _ = handle (create 13 store) "SET innodb_lock_wait_timeout = 5"
              let waiter, _ = handle waiter "BEGIN"
              let waiting =
                  Threading.Tasks.Task.Run(fun () ->
                      handle waiter
                          "UPDATE tx_source_outer x JOIN tx_source_view v ON v.id=x.id SET v.n=v.n+1 WHERE v.id=1 AND v.flag=1")
              let blocked = not (waiting.Wait(TimeSpan.FromMilliseconds 100.0))
              Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "the read-first source owner commits"
              Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "the read-first joined writer finishes"
              let waiter, result = waiting.GetAwaiter().GetResult()
              Expect.isTrue blocked (sprintf "the read-first writer waits for its source; result %A" result)
              Expect.equal result (Affected 0UL) "the committed source no longer matches the read-first join"
              Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "the read-first writer commits"

              handle setup "UPDATE tx_source_lookup SET flag=1 WHERE id=1" |> ignore
              let owner, _ = handle (create 14 store) "BEGIN"
              let owner, changedSource = handle owner "UPDATE tx_source_lookup SET flag=0 WHERE id=1"
              Expect.equal changedSource (Affected 1UL) "the owner holds the autocommit writer's source"
              let waiter = create 15 store
              let waiting =
                  Threading.Tasks.Task.Run(fun () ->
                      handle waiter "UPDATE tx_source_view SET n=n+1 WHERE id=1 AND flag=1")
              let blocked = not (waiting.Wait(TimeSpan.FromMilliseconds 100.0))
              Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "the autocommit source owner commits"
              Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "the autocommit view writer finishes"
              let _, result = waiting.GetAwaiter().GetResult()
              Expect.isTrue blocked (sprintf "the autocommit writer waits for its source; result %A" result)
              Expect.equal result (Affected 0UL) "the autocommit writer sees the committed predicate"

          testCase "multi-view update waits on the second joined view's read source"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let setup = create 1 store
              handle setup "CREATE TABLE tx_multi_first (id INT PRIMARY KEY, n INT)" |> ignore
              handle setup "CREATE TABLE tx_multi_first_source (id INT PRIMARY KEY, flag INT)" |> ignore
              handle setup "CREATE TABLE tx_multi_second (id INT PRIMARY KEY, n INT)" |> ignore
              handle setup "CREATE TABLE tx_multi_second_source (id INT PRIMARY KEY, flag INT)" |> ignore
              handle setup "INSERT INTO tx_multi_first VALUES (1, 0)" |> ignore
              handle setup "INSERT INTO tx_multi_first_source VALUES (1, 1)" |> ignore
              handle setup "INSERT INTO tx_multi_second VALUES (1, 0)" |> ignore
              handle setup "INSERT INTO tx_multi_second_source VALUES (1, 1)" |> ignore
              handle setup
                  "CREATE VIEW tx_multi_first_view AS SELECT t.id,t.n,s.flag FROM tx_multi_first t JOIN tx_multi_first_source s ON s.id=t.id"
              |> ignore
              handle setup
                  "CREATE VIEW tx_multi_second_view AS SELECT t.id,t.n,s.flag FROM tx_multi_second t JOIN tx_multi_second_source s ON s.id=t.id"
              |> ignore
              let owner, _ = handle (create 2 store) "BEGIN"
              let owner, changed = handle owner "UPDATE tx_multi_second_source SET flag=0 WHERE id=1"
              Expect.equal changed (Affected 1UL) "the owner holds only the second view's source"
              let waiter, _ = handle (create 3 store) "SET innodb_lock_wait_timeout = 5"
              let waiter, _ = handle waiter "BEGIN"
              let sql =
                  "UPDATE tx_multi_first_view v JOIN tx_multi_second_view w ON w.id=v.id "
                  + "SET v.n=v.n+1,w.n=w.n+1 WHERE v.id=1 AND w.flag=1"
              let waiting = Threading.Tasks.Task.Run(fun () -> handle waiter sql)
              let blocked = not (waiting.Wait(TimeSpan.FromMilliseconds 100.0))
              Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "the source owner commits"
              Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "the multi-view writer finishes"
              let waiter, result = waiting.GetAwaiter().GetResult()
              Expect.isTrue blocked (sprintf "the second view's source delays the writer; result %A" result)
              Expect.equal result (Affected 0UL) "the changed source excludes both targets"
              Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "the writer commits"
              match handle setup "SELECT n FROM tx_multi_first WHERE id=1" |> snd with
              | ResultSet(_, [ [ Some "0" ] ]) -> ()
              | actual -> failtestf "first target should be unchanged, got %A" actual
              match handle setup "SELECT n FROM tx_multi_second WHERE id=1" |> snd with
              | ResultSet(_, [ [ Some "0" ] ]) -> ()
              | actual -> failtestf "second target should be unchanged, got %A" actual

              handle setup "INSERT INTO tx_multi_first VALUES (2, 0)" |> ignore
              handle setup "INSERT INTO tx_multi_first_source VALUES (2, 1)" |> ignore
              handle setup "INSERT INTO tx_multi_second VALUES (2, 0)" |> ignore
              handle setup "INSERT INTO tx_multi_second_source VALUES (2, 1)" |> ignore
              let owner, _ = handle (create 4 store) "BEGIN"
              let owner, changed = handle owner "UPDATE tx_multi_second_source SET flag=1 WHERE id=1"
              Expect.equal changed (Affected 1UL) "the owner holds the second view's row 1"
              let waiter, _ = handle (create 5 store) "BEGIN"
              let waiting =
                  Threading.Tasks.Task.Run(fun () ->
                      handle waiter
                          "UPDATE tx_multi_first_view v JOIN tx_multi_second_view w ON w.id=v.id SET v.n=v.n+1,w.n=w.n+1 WHERE v.id=2 AND w.flag=1")
              let completed = waiting.Wait(TimeSpan.FromMilliseconds 500.0)
              Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "the disjoint source owner commits"
              Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "the disjoint multi-view writer finishes"
              Expect.isTrue completed "row 2 does not wait for the second view's row 1"
              let waiter, result = waiting.GetAwaiter().GetResult()
              Expect.equal result (Affected 2UL) "the disjoint writer updates both targets"
              Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "the disjoint writer commits"

          testCase "USING joined view locks only its keyed read-source row"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let setup = create 1 store
              handle setup "CREATE TABLE tx_using_target (id INT PRIMARY KEY, n INT)" |> ignore
              handle setup "CREATE TABLE tx_using_source (id INT PRIMARY KEY, flag INT)" |> ignore
              handle setup "INSERT INTO tx_using_target VALUES (1, 0), (2, 0)" |> ignore
              handle setup "INSERT INTO tx_using_source VALUES (1, 1), (2, 1)" |> ignore
              handle setup
                  "CREATE VIEW tx_using_view AS SELECT t.id,t.n,s.flag FROM tx_using_target t JOIN tx_using_source s USING(id)"
              |> ignore
              let owner, _ = handle (create 2 store) "BEGIN"
              let owner, changed = handle owner "UPDATE tx_using_source SET flag=0 WHERE id=1"
              Expect.equal changed (Affected 1UL) "the owner holds source row 1"
              let waiter, _ = handle (create 3 store) "BEGIN"
              let waiting =
                  Threading.Tasks.Task.Run(fun () ->
                      handle waiter "UPDATE tx_using_view SET n=n+1 WHERE id=1 AND flag=1")
              let blocked = not (waiting.Wait(TimeSpan.FromMilliseconds 100.0))
              Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "the owner commits"
              Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "the USING writer finishes"
              Expect.isTrue blocked "the USING writer waits for source row 1"
              let waiter, result = waiting.GetAwaiter().GetResult()
              Expect.equal result (Affected 0UL) "the committed source excludes row 1"
              Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "the USING writer commits"

              handle setup "UPDATE tx_using_source SET flag=1 WHERE id=1" |> ignore
              let owner, _ = handle (create 4 store) "BEGIN"
              let owner, changed = handle owner "UPDATE tx_using_source SET flag=0 WHERE id=1"
              Expect.equal changed (Affected 1UL) "the owner holds unrelated source row 1"
              let waiter, _ = handle (create 5 store) "BEGIN"
              let waiting =
                  Threading.Tasks.Task.Run(fun () ->
                      handle waiter "UPDATE tx_using_view SET n=n+1 WHERE id=2 AND flag=1")
              let completed = waiting.Wait(TimeSpan.FromMilliseconds 500.0)
              Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "the disjoint owner commits"
              Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "the disjoint USING writer finishes"
              Expect.isTrue completed "row 2 does not wait for source row 1"
              let waiter, result = waiting.GetAwaiter().GetResult()
              Expect.equal result (Affected 1UL) "the disjoint USING writer updates row 2"
              Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "the disjoint writer commits"
              match handle setup "SELECT id,n FROM tx_using_target ORDER BY id" |> snd with
              | ResultSet(_, [ [ Some "1"; Some "0" ]; [ Some "2"; Some "1" ] ]) -> ()
              | actual -> failtestf "only the disjoint target should change, got %A" actual

          testCase "NATURAL joined view locks only its keyed read-source row"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let setup = create 1 store
              handle setup "CREATE TABLE tx_natural_target (id INT PRIMARY KEY, n INT)" |> ignore
              handle setup "CREATE TABLE tx_natural_source (id INT PRIMARY KEY, flag INT)" |> ignore
              handle setup "INSERT INTO tx_natural_target VALUES (1, 0), (2, 0)" |> ignore
              handle setup "INSERT INTO tx_natural_source VALUES (1, 1), (2, 1)" |> ignore
              handle setup
                  "CREATE VIEW tx_natural_view AS SELECT t.id,t.n,s.flag FROM tx_natural_target t NATURAL JOIN tx_natural_source s"
              |> ignore
              let owner, _ = handle (create 2 store) "BEGIN"
              let owner, changed = handle owner "UPDATE tx_natural_source SET flag=0 WHERE id=1"
              Expect.equal changed (Affected 1UL) "the owner holds source row 1"
              let waiter, _ = handle (create 3 store) "BEGIN"
              let waiting =
                  Threading.Tasks.Task.Run(fun () ->
                      handle waiter "UPDATE tx_natural_view SET n=n+1 WHERE id=1 AND flag=1")
              let blocked = not (waiting.Wait(TimeSpan.FromMilliseconds 100.0))
              Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "the owner commits"
              Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "the NATURAL writer finishes"
              Expect.isTrue blocked "the NATURAL writer waits for source row 1"
              let waiter, result = waiting.GetAwaiter().GetResult()
              Expect.equal result (Affected 0UL) "the committed source excludes row 1"
              Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "the NATURAL writer commits"

              handle setup "UPDATE tx_natural_source SET flag=1 WHERE id=1" |> ignore
              let owner, _ = handle (create 2 store) "BEGIN"
              let owner, changed = handle owner "UPDATE tx_natural_source SET flag=0 WHERE id=1"
              Expect.equal changed (Affected 1UL) "the owner holds unrelated source row 1"
              let waiter, _ = handle (create 3 store) "BEGIN"
              let waiting =
                  Threading.Tasks.Task.Run(fun () ->
                      handle waiter "UPDATE tx_natural_view SET n=n+1 WHERE id=2 AND flag=1")
              let completed = waiting.Wait(TimeSpan.FromMilliseconds 500.0)
              Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "the disjoint owner commits"
              Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "the disjoint NATURAL writer finishes"
              Expect.isTrue completed "row 2 does not wait for source row 1"
              let waiter, result = waiting.GetAwaiter().GetResult()
              Expect.equal result (Affected 1UL) "the disjoint NATURAL writer updates row 2"
              Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "the disjoint writer commits"

          testCase "joined view propagates read-source key through explicit and merged joins"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let setup = create 1 store
              handle setup "CREATE TABLE tx_chain_target (id INT PRIMARY KEY, n INT)" |> ignore
              handle setup "CREATE TABLE tx_chain_link (id INT PRIMARY KEY)" |> ignore
              handle setup "CREATE TABLE tx_chain_link2 (id INT PRIMARY KEY)" |> ignore
              handle setup "CREATE TABLE tx_chain_source (id INT PRIMARY KEY, flag INT)" |> ignore
              handle setup "INSERT INTO tx_chain_target VALUES (1, 0), (2, 0)" |> ignore
              handle setup "INSERT INTO tx_chain_link VALUES (1), (2)" |> ignore
              handle setup "INSERT INTO tx_chain_link2 VALUES (1), (2)" |> ignore
              handle setup "INSERT INTO tx_chain_source VALUES (1, 1), (2, 1)" |> ignore
              handle setup
                  "CREATE VIEW tx_chain_view AS SELECT t.id,t.n,s.flag FROM tx_chain_target t JOIN tx_chain_link l ON l.id=t.id JOIN tx_chain_source s ON s.id=l.id"
              |> ignore
              let owner, _ = handle (create 2 store) "BEGIN"
              let owner, changed = handle owner "UPDATE tx_chain_source SET flag=0 WHERE id=1"
              Expect.equal changed (Affected 1UL) "the owner holds matching source row 1"
              let waiter, _ = handle (create 3 store) "BEGIN"
              let waiting =
                  Threading.Tasks.Task.Run(fun () ->
                      handle waiter "UPDATE tx_chain_view SET n=n+1 WHERE id=1 AND flag=1")
              let blocked = not (waiting.Wait(TimeSpan.FromMilliseconds 100.0))
              Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "the owner commits"
              Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "the chained writer finishes"
              Expect.isTrue blocked "the chained writer waits for matching source row 1"
              let waiter, result = waiting.GetAwaiter().GetResult()
              Expect.equal result (Affected 0UL) "the committed source excludes row 1"
              Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "the chained writer commits"

              handle setup "UPDATE tx_chain_source SET flag=1 WHERE id=1" |> ignore
              let owner, _ = handle (create 2 store) "BEGIN"
              let owner, changed = handle owner "UPDATE tx_chain_source SET flag=0 WHERE id=1"
              Expect.equal changed (Affected 1UL) "the owner holds unrelated source row 1"
              let waiter, _ = handle (create 3 store) "BEGIN"
              let waiting =
                  Threading.Tasks.Task.Run(fun () ->
                      handle waiter "UPDATE tx_chain_view SET n=n+1 WHERE id=2 AND flag=1")
              let completed = waiting.Wait(TimeSpan.FromMilliseconds 500.0)
              Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "the disjoint owner commits"
              Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "the chained writer finishes"
              Expect.isTrue completed "row 2 does not wait for source row 1"
              let waiter, result = waiting.GetAwaiter().GetResult()
              Expect.equal result (Affected 1UL) "the chained writer updates row 2"
              Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "the chained writer commits"

              let mergedJoins =
                  [ "tx_using_chain_view", "JOIN tx_chain_link l USING(id) JOIN tx_chain_source s ON s.id=l.id"
                    "tx_natural_chain_view", "NATURAL JOIN tx_chain_link l JOIN tx_chain_source s ON s.id=l.id"
                    "tx_double_using_view", "JOIN tx_chain_link l USING(id) JOIN tx_chain_source s USING(id)"
                    "tx_triple_using_view", "JOIN tx_chain_link l USING(id) JOIN tx_chain_link2 m USING(id) JOIN tx_chain_source s USING(id)" ]

              for index, (viewName, joins) in mergedJoins |> List.indexed do
                  handle setup "UPDATE tx_chain_source SET flag=1 WHERE id=1" |> ignore
                  handle setup "UPDATE tx_chain_source SET flag=1 WHERE id=2" |> ignore
                  handle setup
                      (sprintf "CREATE VIEW %s AS SELECT t.id,t.n,s.flag FROM tx_chain_target t %s" viewName joins)
                  |> ignore
                  let owner, _ = handle (create (4 + 2 * index) store) "BEGIN"
                  let owner, changed = handle owner "UPDATE tx_chain_source SET flag=0 WHERE id=2"
                  Expect.equal changed (Affected 1UL) (sprintf "%s owner holds source row 2" viewName)
                  let waiter, _ = handle (create (5 + 2 * index) store) "BEGIN"
                  let waiting =
                      Threading.Tasks.Task.Run(fun () ->
                          handle waiter (sprintf "UPDATE %s SET n=n+1 WHERE id=1 AND flag=1" viewName))
                  let completed = waiting.Wait(TimeSpan.FromMilliseconds 500.0)
                  Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "the owner commits"
                  Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) (sprintf "%s writer finishes" viewName)
                  Expect.isTrue completed (sprintf "%s row 1 does not wait for source row 2" viewName)
                  let waiter, result = waiting.GetAwaiter().GetResult()
                  Expect.equal result (Affected 1UL) (sprintf "%s writer updates row 1" viewName)
                  Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "the writer commits"

          testCase "JSON_TABLE-first view updates wait on the physical target"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let setup = create 1 store
              let setup, _ = handle setup "CREATE TABLE tx_json_view_target (id INT PRIMARY KEY, n INT)"
              let setup, _ = handle setup "INSERT INTO tx_json_view_target VALUES (1, 0)"
              let setup, _ =
                  handle setup
                      "CREATE VIEW tx_json_view AS SELECT t.id,t.n,j.x FROM JSON_TABLE('[1]','$[*]' COLUMNS(x INT PATH '$')) j JOIN tx_json_view_target t ON t.id=j.x"
              let first, _ = handle (create 2 store) "BEGIN"
              let second, _ = handle (create 3 store) "SET innodb_lock_wait_timeout = 5"
              let second, _ = handle second "BEGIN"
              let sql = "UPDATE tx_json_view SET n=n+1 WHERE id=1"
              let first, firstWrite = handle first sql
              Expect.equal firstWrite (Affected 1UL) "the first view update succeeds"

              let waiting = Threading.Tasks.Task.Run(fun () -> handle second sql)
              Expect.isFalse
                  (waiting.Wait(TimeSpan.FromMilliseconds 100.0))
                  "the second view update waits for the physical target"

              Expect.equal (handle first "COMMIT" |> snd) (Affected 0UL) "the first view update commits"
              Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "the second view update resumes"
              let second, secondWrite = waiting.GetAwaiter().GetResult()
              Expect.equal secondWrite (Affected 1UL) "the rebased update sees the committed row"
              Expect.equal (handle second "COMMIT" |> snd) (Affected 0UL) "the second view update commits"

              match handle setup "SELECT n FROM tx_json_view_target WHERE id=1" |> snd with
              | ResultSet(_, [ [ Some "2" ] ]) -> ()
              | result -> failtestf "both view increments should be committed, got %A" result

          testCase "view VALUES and INSERT SELECT wait for the physical primary key"
          <| fun _ ->
              let definitions =
                  [ "SELECT id, n FROM tx_insert_view_target"
                    "SELECT t.id, t.n, l.id AS lookup_id FROM tx_insert_view_target t JOIN tx_insert_view_lookup l ON l.id = t.id" ]
              let statements =
                  [ "INSERT INTO tx_insert_view (id, n) VALUES (1, 10)"
                    "INSERT INTO tx_insert_view (id, n) SELECT id, n FROM tx_insert_view_source WHERE id = 1" ]

              for definition in definitions do
                  for sql in statements do
                      let store = Fsdb.Storage.create ()
                      let setup = create 1 store
                      let setup, _ = handle setup "CREATE TABLE tx_insert_view_target (id INT PRIMARY KEY, n INT)"
                      let setup, _ = handle setup "CREATE TABLE tx_insert_view_lookup (id INT PRIMARY KEY)"
                      let setup, _ = handle setup "CREATE TABLE tx_insert_view_source (id INT PRIMARY KEY, n INT)"
                      let setup, _ = handle setup "INSERT INTO tx_insert_view_lookup VALUES (1)"
                      let setup, _ = handle setup "INSERT INTO tx_insert_view_source VALUES (1, 10)"
                      let setup, _ = handle setup ("CREATE VIEW tx_insert_view AS " + definition)
                      let first, _ = handle (create 2 store) "BEGIN"
                      let second, _ = handle (create 3 store) "SET innodb_lock_wait_timeout = 5"
                      let second, _ = handle second "BEGIN"
                      let first, firstInsert = handle first sql
                      Expect.equal firstInsert (Affected 1UL) "the first view insert succeeds"

                      let waiting = Threading.Tasks.Task.Run(fun () -> handle second sql)
                      Expect.isFalse
                          (waiting.Wait(TimeSpan.FromMilliseconds 100.0))
                          "the second view insert waits for the physical key owner"

                      Expect.equal (handle first "COMMIT" |> snd) (Affected 0UL) "the first view insert commits"
                      Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "the second view insert resumes"

                      match waiting.GetAwaiter().GetResult() |> snd with
                      | Err(1062, _) -> ()
                      | result -> failtestf "the second insert should find the committed key, got %A" result

                      handle second "ROLLBACK" |> ignore

                      match handle setup "SELECT id, n FROM tx_insert_view_target" |> snd with
                      | ResultSet(_, [ [ Some "1"; Some "10" ] ]) -> ()
                      | result -> failtestf "the first inserted row should remain, got %A" result

          testCase "literal defaults participate in transaction key claims"
          <| fun _ ->
              [ "INSERT INTO tx_default_key (id, tenant) VALUES (%d, 7)"
                "INSERT INTO tx_default_key (id, tenant, token) VALUES (%d, 7, DEFAULT)" ]
              |> List.iter (fun insertTemplate ->
                  let insert id = insertTemplate.Replace("%d", string id)
                  let store = Fsdb.Storage.create ()
                  let setup = create 1 store
                  let setup, _ =
                      handle setup "CREATE TABLE tx_default_key (id INT PRIMARY KEY, tenant INT, token VARCHAR(20) DEFAULT 'shared', UNIQUE KEY uq_token (tenant, token))"

                  let first, _ = handle (create 2 store) "BEGIN"
                  let second, _ = handle (create 3 store) "SET innodb_lock_wait_timeout = 5"
                  let second, _ = handle second "BEGIN"
                  let first, firstInsert = handle first (insert 1)
                  Expect.equal firstInsert (Affected 1UL) "the first defaulted value claims its unique key"

                  let waiting = Threading.Tasks.Task.Run(fun () -> handle second (insert 2))

                  Expect.isFalse
                      (waiting.Wait(TimeSpan.FromMilliseconds 100.0))
                      "the same literal default waits for its key owner"

                  Expect.equal (handle first "COMMIT" |> snd) (Affected 0UL) "the first defaulted row commits"
                  Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "the default-key waiter resumes"

                  match waiting.GetAwaiter().GetResult() |> snd with
                  | Err(1062, _) -> ()
                  | result -> failtestf "expected the rebased insert to find the duplicate default, got %A" result

                  handle second "ROLLBACK" |> ignore

                  match handle setup "SELECT id, tenant, token FROM tx_default_key" |> snd with
                  | ResultSet(_, [ [ Some "1"; Some "7"; Some "shared" ] ]) -> ()
                  | result -> failtestf "expected only the first defaulted row, got %A" result)

          testCase "functional defaults participate in transaction key claims"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let setup = create 1 store
              let setup, _ =
                  handle setup "CREATE TABLE tx_expression_key (id INT PRIMARY KEY, base INT, derived INT DEFAULT (base + 1), UNIQUE KEY uq_derived (derived))"

              let first, _ = handle (create 2 store) "BEGIN"
              let second, _ = handle (create 3 store) "SET innodb_lock_wait_timeout = 5"
              let second, _ = handle second "BEGIN"
              let first, firstInsert = handle first "INSERT INTO tx_expression_key (id, base) VALUES (1, 10)"
              Expect.equal firstInsert (Affected 1UL) "the first evaluated default owns its unique key"

              let waiting =
                  Threading.Tasks.Task.Run(fun () ->
                      handle second "INSERT INTO tx_expression_key (id, base) VALUES (2, 10)")

              Expect.isFalse
                  (waiting.Wait(TimeSpan.FromMilliseconds 100.0))
                  "the equivalent evaluated default waits for its key owner"

              Expect.equal (handle first "COMMIT" |> snd) (Affected 0UL) "the first evaluated default commits"
              Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "the evaluated-default waiter resumes"

              match waiting.GetAwaiter().GetResult() |> snd with
              | Err(1062, _) -> ()
              | result -> failtestf "expected the rebased insert to find the evaluated duplicate, got %A" result

              handle second "ROLLBACK" |> ignore

              match handle setup "SELECT id, base, derived FROM tx_expression_key" |> snd with
              | ResultSet(_, [ [ Some "1"; Some "10"; Some "11" ] ]) -> ()
              | result -> failtestf "expected only the first evaluated default row, got %A" result

          testCase "a failed prepared insert discards its trigger effects after rebasing"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let setup = create 1 store
              let setup, _ = handle setup "CREATE TABLE tx_prepared_audit (id INT)"
              let setup, _ =
                  handle setup "CREATE TABLE tx_prepared_atomic (id INT PRIMARY KEY, base INT, derived INT DEFAULT (base + 1), UNIQUE KEY uq_derived (derived))"
              let setup, _ =
                  handle setup "CREATE TRIGGER tx_prepared_before BEFORE INSERT ON tx_prepared_atomic FOR EACH ROW INSERT INTO tx_prepared_audit VALUES (NEW.id)"

              let first, _ = handle (create 2 store) "BEGIN"
              let second, _ = handle (create 3 store) "SET innodb_lock_wait_timeout = 5"
              let second, _ = handle second "BEGIN"
              let first, firstInsert = handle first "INSERT INTO tx_prepared_atomic (id, base) VALUES (1, 10)"
              Expect.equal firstInsert (Affected 1UL) "the first prepared statement includes its trigger effect"

              let waiting =
                  Threading.Tasks.Task.Run(fun () ->
                      handle second "INSERT INTO tx_prepared_atomic (id, base) VALUES (2, 10)")

              Expect.isFalse (waiting.Wait(TimeSpan.FromMilliseconds 100.0)) "the second prepared statement waits"
              Expect.equal (handle first "COMMIT" |> snd) (Affected 0UL) "the first prepared statement commits"
              Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "the failed prepared statement resumes"

              let second, result = waiting.GetAwaiter().GetResult()

              match result with
              | Err(1062, _) -> ()
              | actual -> failtestf "expected the rebased duplicate error, got %A" actual

              match handle second "SELECT id FROM tx_prepared_audit ORDER BY id" |> snd with
              | ResultSet(_, [ [ Some "1" ] ]) -> ()
              | actual -> failtestf "expected only the committed trigger effect, got %A" actual

              handle second "ROLLBACK" |> ignore

          testCase "insert-select and replace-select claim prepared unique keys"
          <| fun _ ->
              let run replace =
                  let store = Fsdb.Storage.create ()
                  let setup = create 1 store
                  let setup, _ = handle setup "CREATE TABLE tx_select_source (id INT PRIMARY KEY, base INT)"
                  let setup, _ = handle setup "INSERT INTO tx_select_source VALUES (1, 10), (2, 10)"
                  let setup, _ =
                      handle setup "CREATE TABLE tx_select_key (id INT PRIMARY KEY, base INT, derived INT DEFAULT (base + 1), UNIQUE KEY uq_derived (derived))"

                  let verb = if replace then "REPLACE" else "INSERT"
                  let statement id =
                      sprintf "%s INTO tx_select_key (id, base) SELECT id, base FROM tx_select_source WHERE id = %d" verb id

                  let first, _ = handle (create 2 store) "BEGIN"
                  let second, _ = handle (create 3 store) "SET innodb_lock_wait_timeout = 5"
                  let second, _ = handle second "BEGIN"
                  let first, firstWrite = handle first (statement 1)
                  Expect.equal firstWrite (Affected 1UL) "the first prepared SELECT row owns its key"

                  let waiting = Threading.Tasks.Task.Run(fun () -> handle second (statement 2))
                  Expect.isFalse (waiting.Wait(TimeSpan.FromMilliseconds 100.0)) "the second prepared SELECT row waits"

                  Expect.equal (handle first "COMMIT" |> snd) (Affected 0UL) "the first SELECT write commits"
                  Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "the SELECT writer resumes"

                  let second, result = waiting.GetAwaiter().GetResult()

                  if replace then
                      Expect.equal result (Affected 2UL) "REPLACE deletes the committed conflict before inserting"
                      Expect.equal (handle second "COMMIT" |> snd) (Affected 0UL) "the rebased replacement commits"

                      match handle setup "SELECT id, base, derived FROM tx_select_key" |> snd with
                      | ResultSet(_, [ [ Some "2"; Some "10"; Some "11" ] ]) -> ()
                      | actual -> failtestf "expected the replacement selected by the waiter, got %A" actual
                  else
                      match result with
                      | Err(1062, _) -> ()
                      | actual -> failtestf "expected the rebased INSERT SELECT duplicate, got %A" actual

                      handle second "ROLLBACK" |> ignore

              run false
              run true

          testCase "a prepared upsert rebases onto its committed conflict"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let setup = create 1 store
              let setup, _ =
                  handle setup "CREATE TABLE tx_prepared_upsert (id INT PRIMARY KEY, base INT, derived INT DEFAULT (base + 1), marker VARCHAR(20), UNIQUE KEY uq_derived (derived))"

              let upsert id marker =
                  sprintf "INSERT INTO tx_prepared_upsert (id, base, marker) VALUES (%d, 10, '%s') ON DUPLICATE KEY UPDATE id = VALUES(id), marker = VALUES(marker)" id marker

              let mutable evaluations = 0
              let registry =
                  Fsdb.Functions.empty
                  |> Fsdb.Functions.registerScalar "PREPARE_ONCE" (function
                      | [ value ] ->
                          Threading.Interlocked.Increment(&evaluations) |> ignore
                          value
                      | _ -> VNull)

              let first, _ = handle (create 2 store) "BEGIN"
              let second = { create 3 store with CustomFunctions = registry }
              let second, _ = handle second "SET innodb_lock_wait_timeout = 5"
              let second, _ = handle second "BEGIN"
              let first, firstWrite = handle first (upsert 1 "first")
              Expect.equal firstWrite (Affected 1UL) "the first upsert inserts its prepared key"

              let waiting =
                  Threading.Tasks.Task.Run(fun () ->
                      handle
                          second
                          "INSERT INTO tx_prepared_upsert (id, base, marker) VALUES (2, 10, PREPARE_ONCE('second')) ON DUPLICATE KEY UPDATE id = VALUES(id), marker = VALUES(marker)")
              Expect.isFalse (waiting.Wait(TimeSpan.FromMilliseconds 100.0)) "the prepared upsert waits for its generated conflict"

              Expect.equal (handle first "COMMIT" |> snd) (Affected 0UL) "the first prepared upsert commits"
              Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "the prepared upsert resumes"

              let second, result = waiting.GetAwaiter().GetResult()
              Expect.equal result (Affected 2UL) "the waiter updates the newly committed conflict"
              Expect.equal evaluations 1 "the prepared expression is not replayed after the wait"
              Expect.equal (handle second "COMMIT" |> snd) (Affected 0UL) "the rebased upsert commits"

              match handle setup "SELECT id, base, derived, marker FROM tx_prepared_upsert" |> snd with
              | ResultSet(_, [ [ Some "2"; Some "10"; Some "11"; Some "second" ] ]) -> ()
              | actual -> failtestf "expected the rebased duplicate update, got %A" actual

          testCase "a prepared upsert refreshes its duplicate after the row wait"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let setup = create 1 store
              let setup, _ =
                  handle setup "CREATE TABLE tx_prepared_refresh (id INT PRIMARY KEY, base INT, derived INT DEFAULT (base + 1), marker VARCHAR(20), UNIQUE KEY uq_derived (derived))"
              let setup, _ = handle setup "INSERT INTO tx_prepared_refresh (id, base, marker) VALUES (1, 10, 'old')"

              let owner, _ = handle (create 2 store) "BEGIN"
              let waiter, _ = handle (create 3 store) "SET innodb_lock_wait_timeout = 5"
              let waiter, _ = handle waiter "BEGIN"
              let owner, updated = handle owner "UPDATE tx_prepared_refresh SET marker = 'owner' WHERE id = 1"
              Expect.equal updated (Affected 1UL) "the owner holds the duplicate row"

              let waiting =
                  Threading.Tasks.Task.Run(fun () ->
                      handle
                          waiter
                          "INSERT INTO tx_prepared_refresh (id, base, marker) VALUES (2, 10, 'candidate') ON DUPLICATE KEY UPDATE id = VALUES(id)")

              Expect.isFalse (waiting.Wait(TimeSpan.FromMilliseconds 100.0)) "the upsert waits for the duplicate row"
              Expect.equal (handle owner "COMMIT" |> snd) (Affected 0UL) "the owner's row version commits"
              Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "the duplicate-row waiter resumes"

              let waiter, result = waiting.GetAwaiter().GetResult()
              Expect.equal result (Affected 2UL) "the waiter updates the refreshed duplicate"
              Expect.equal (handle waiter "COMMIT" |> snd) (Affected 0UL) "the refreshed update commits"

              match handle setup "SELECT id, base, derived, marker FROM tx_prepared_refresh" |> snd with
              | ResultSet(_, [ [ Some "2"; Some "10"; Some "11"; Some "owner" ] ]) -> ()
              | actual -> failtestf "expected the committed marker to survive the rebased upsert, got %A" actual

          testCase "ROLLBACK does not roll back an AUTO_INCREMENT counter, matching MySQL"
          <| fun _ ->
              let session = create 1 (Fsdb.Storage.create ())
              let session, _ = handle session "CREATE TABLE tx_ai (id INT AUTO_INCREMENT PRIMARY KEY, v INT)"
              let session, _ = handle session "INSERT INTO tx_ai (v) VALUES (1)"
              let session, _ = handle session "BEGIN"
              let session, _ = handle session "INSERT INTO tx_ai (v) VALUES (2)"
              let session, _ = handle session "INSERT INTO tx_ai (v) VALUES (3)"
              let session, _ = handle session "ROLLBACK"
              let session, _ = handle session "INSERT INTO tx_ai (v) VALUES (4)"

              match handle session "SELECT id, v FROM tx_ai ORDER BY id" |> snd with
              | ResultSet(_, [ [ Some "1"; Some "1" ]; [ Some "4"; Some "4" ] ]) -> ()
              | result -> failtestf "expected the id 1/4 rows MySQL 8.4 produces, got %A" result

          testCase "ROLLBACK TO SAVEPOINT does not roll back an AUTO_INCREMENT counter either, matching a full ROLLBACK"
          <| fun _ ->
              let session = create 1 (Fsdb.Storage.create ())
              let session, _ = handle session "CREATE TABLE tx_sp_ai (id INT AUTO_INCREMENT PRIMARY KEY, v INT)"
              let session, _ = handle session "BEGIN"
              let session, _ = handle session "INSERT INTO tx_sp_ai (v) VALUES (1)" // burns id 1
              let session, _ = handle session "SAVEPOINT sp1"
              let session, _ = handle session "INSERT INTO tx_sp_ai (v) VALUES (2)" // burns id 2
              let session, _ = handle session "ROLLBACK TO SAVEPOINT sp1" // undoes the row, not the burned id
              let session, _ = handle session "INSERT INTO tx_sp_ai (v) VALUES (3)"
              let session, _ = handle session "COMMIT"

              match handle session "SELECT id, v FROM tx_sp_ai ORDER BY id" |> snd with
              | ResultSet(_, [ [ Some "1"; Some "1" ]; [ Some "3"; Some "3" ] ]) -> ()
              | result -> failtestf "expected id 2 to stay burned across the savepoint rollback (rows 1 and 3, not 1 and 2), got %A" result

          testCase "ROLLBACK TO SAVEPOINT destroys every savepoint established after it, but not the named one"
          <| fun _ ->
              let session = create 1 (Fsdb.Storage.create ())
              let session, _ = handle session "BEGIN"
              let session, _ = handle session "SAVEPOINT a"
              let session, _ = handle session "SAVEPOINT b"
              let session, _ = handle session "SAVEPOINT c"
              let session, _ = handle session "ROLLBACK TO SAVEPOINT a"

              // b and c were established after a, so both are gone.
              match handle session "RELEASE SAVEPOINT b" |> snd with
              | Err(1305, _) -> ()
              | other -> failtestf "expected b to have been dropped by the rollback, got %A" other

              // a itself survives a rollback to it.
              match handle session "ROLLBACK TO SAVEPOINT a" |> snd with
              | Affected 0UL -> ()
              | other -> failtestf "expected a to still exist after rolling back to itself, got %A" other

          testCase "RELEASE SAVEPOINT destroys every savepoint established after it, matching real MySQL's cascade"
          <| fun _ ->
              let session = create 1 (Fsdb.Storage.create ())
              let session, _ = handle session "BEGIN"
              let session, _ = handle session "SAVEPOINT a"
              let session, _ = handle session "SAVEPOINT b"
              let session, _ = handle session "SAVEPOINT c"
              let session, _ = handle session "RELEASE SAVEPOINT a"

              match handle session "RELEASE SAVEPOINT b" |> snd with
              | Err(1305, _) -> ()
              | other -> failtestf "expected b to have been dropped along with a, got %A" other

              match handle session "RELEASE SAVEPOINT c" |> snd with
              | Err(1305, _) -> ()
              | other -> failtestf "expected c to have been dropped along with a, got %A" other

          testCase "re-issuing SAVEPOINT with an existing name moves it to the end of the establishment order"
          <| fun _ ->
              let session = create 1 (Fsdb.Storage.create ())
              let session, _ = handle session "BEGIN"
              let session, _ = handle session "SAVEPOINT a"
              let session, _ = handle session "SAVEPOINT b"
              let session, _ = handle session "SAVEPOINT a" // re-establishes a after b

              // b was established before this second `a`, so releasing a
              // must not cascade-drop it.
              match handle session "RELEASE SAVEPOINT a" |> snd with
              | Affected 0UL -> ()
              | other -> failtestf "expected RELEASE SAVEPOINT a to succeed, got %A" other

              match handle session "RELEASE SAVEPOINT b" |> snd with
              | Affected 0UL -> ()
              | other -> failtestf "expected b to survive releasing the re-established a, got %A" other

          testCase "a read-only transaction doesn't block another connection's write"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let setup = create 1 store
              let setup, _ = handle setup "CREATE TABLE ro_t (id INT)"
              let setup, _ = handle setup "INSERT INTO ro_t VALUES (1)"

              let reader = create 2 store
              let reader, _ = handle reader "BEGIN"
              let reader, _ = handle reader "SELECT id FROM ro_t"

              let writer = Threading.Tasks.Task.Run(fun () -> handle (create 3 store) "INSERT INTO ro_t VALUES (2)")

              Expect.isTrue
                  (writer.Wait(TimeSpan.FromSeconds 5.0))
                  "a write must not wait on a transaction that has only read"

              match writer.GetAwaiter().GetResult() |> snd with
              | Affected 1UL -> ()
              | result -> failtestf "expected the concurrent insert to succeed, got %A" result

              match handle reader "SELECT id FROM ro_t" |> snd with
              | ResultSet(_, [ _ ]) -> ()
              | result -> failtestf "expected repeatable read to hide the concurrent insert, got %A" result

              handle reader "ROLLBACK" |> ignore
              ignore setup

          testCase "a transaction update reads the latest committed row after a snapshot read"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let setup = create 1 store
              let setup, _ = handle setup "CREATE TABLE up_t (id INT PRIMARY KEY, v INT)"
              let setup, _ = handle setup "INSERT INTO up_t VALUES (1, 1), (2, 2)"

              let a = create 2 store
              let a, _ = handle a "CREATE TEMPORARY TABLE read_keys(id INT PRIMARY KEY)"
              let a, _ = handle a "INSERT INTO read_keys VALUES (1),(2)"
              let a, _ = handle a "BEGIN"
              let a, _ = handle a "SELECT v FROM up_t"

              handle (create 3 store) "UPDATE up_t SET v = 1234" |> ignore

              let a, updateResult = handle a "UPDATE up_t SET v = v + 1 WHERE id = 1"
              Expect.equal updateResult (Affected 1UL) "the update changes the latest committed row"

              match handle a "SELECT v FROM up_t ORDER BY id" |> snd with
              | ResultSet(_, values) ->
                  Expect.equal values [ [ Some "1235" ]; [ Some "2" ] ] "a plain read combines the snapshot with its own update"
              | result -> failtestf "expected the consistent read, got %A" result

              match handle a "SELECT up_t.v FROM up_t JOIN read_keys USING(id) ORDER BY up_t.id" |> snd with
              | ResultSet(_, values) ->
                  Expect.equal values [ [ Some "1235" ]; [ Some "2" ] ] "temporary sources share the consistent permanent read view"
              | result -> failtestf "expected the consistent temporary join, got %A" result

              match handle a "COMMIT" |> snd with
              | Affected 0UL -> ()
              | result -> failtestf "expected the current-read update to commit, got %A" result

              match handle (create 4 store) "SELECT v FROM up_t ORDER BY id" |> snd with
              | ResultSet(_, [ [ Some "1235" ]; [ Some "1234" ] ]) -> ()
              | result -> failtestf "expected the increment to use the latest committed value, got %A" result

              ignore setup

          testCase "repeatable read overlays own changes on the original clustered keys"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let mutable reader = create 2 store
              let run sql =
                  let next, result = handle reader sql
                  reader <- next
                  result
              let execute sql = handle (create 3 store) sql |> snd
              let read sql expected =
                  match run sql with
                  | ResultSet(_, actual) -> Expect.equal actual expected sql
                  | other -> failtestf "expected rows for %s, got %A" sql other
              let pair id value = [ Some id; Some value ]

              TestSupport.Sql.expectOk (execute "CREATE TABLE t(id INT PRIMARY KEY,u INT UNIQUE)") "create the target"
              TestSupport.Sql.expectOk (execute "INSERT INTO t VALUES(1,10),(2,20)") "seed the original rows"
              TestSupport.Sql.expectOk (run "BEGIN") "begin the consistent transaction"
              read "SELECT id,u FROM t ORDER BY id" [ pair "1" "10"; pair "2" "20" ]
              TestSupport.Sql.expectOk (execute "UPDATE t SET u=30 WHERE id=1") "move the secondary key"
              TestSupport.Sql.expectOk (execute "UPDATE t SET id=4 WHERE id=2") "move another clustered key"
              TestSupport.Sql.expectOk (run "SAVEPOINT before_change") "save the original write state"
              Expect.equal (run "UPDATE t SET u=41 WHERE id=4") (Affected 1UL) "the write sees the moved row"
              Expect.equal (run "INSERT INTO t VALUES(0,10)") (Affected 1UL) "the write sees the freed secondary key"
              read "SELECT id,u FROM t ORDER BY id" [ pair "0" "10"; pair "1" "10"; pair "2" "20"; pair "4" "41" ]
              read "SELECT id,u FROM t FORCE INDEX(u) WHERE u=10" [ pair "0" "10" ]
              read "SELECT id,u FROM t FORCE INDEX(u) WHERE u BETWEEN 10 AND 11 ORDER BY id" [ pair "0" "10"; pair "1" "10" ]
              Expect.equal (run "DELETE FROM t WHERE id=4") (Affected 1UL) "delete at the current key"
              read "SELECT id,u FROM t ORDER BY id" [ pair "0" "10"; pair "1" "10"; pair "2" "20" ]
              TestSupport.Sql.expectOk (run "ROLLBACK TO SAVEPOINT before_change") "discard own writes"
              read "SELECT id,u FROM t ORDER BY id" [ pair "1" "10"; pair "2" "20" ]
              TestSupport.Sql.expectOk (run "COMMIT") "close the original view"
              read "SELECT id,u FROM t ORDER BY id" [ pair "1" "30"; pair "4" "20" ]

          testCase "point writes wait for keys absent from the repeatable read snapshot"
          <| fun _ ->
              let pair id value = [ Some id; Some value ]
              for priorMove, holdSql, write, committed, rolledBack in
                  [ None, "UPDATE t SET id=4 WHERE id=1 AND lane=1",
                    "UPDATE t SET n=n+1 WHERE id=4 AND lane=1", [ pair "4" "6" ], [ pair "1" "5" ]
                    None, "UPDATE t SET uk=40 WHERE id=1 AND lane=1",
                    "DELETE FROM v WHERE u=40", [], [ pair "1" "5" ]
                    Some "UPDATE t SET uk=40 WHERE id=1 AND lane=1", "UPDATE t SET n=8 WHERE id=1 AND lane=1",
                    "UPDATE t SET n=n+1 WHERE uk=40", [ pair "1" "9" ], [ pair "1" "6" ] ] do
                  for outcome in [ "COMMIT"; "ROLLBACK" ] do
                      let store = Fsdb.Storage.create ()
                      let execute sql = handle (create 3 store) sql |> snd
                      let expectOk = TestSupport.Sql.expectOk
                      for sql in
                          [ "CREATE TABLE t(id INT,lane INT,uk INT UNIQUE,n INT,PRIMARY KEY(id,lane))"
                            "INSERT INTO t VALUES(1,1,10,5)"
                            "CREATE VIEW v AS SELECT uk AS u,n FROM t WHERE n>0 WITH CHECK OPTION" ] do
                          expectOk (execute sql) sql

                      let waiter, began = handle (create 2 store) "START TRANSACTION"
                      expectOk began "open the writer's transaction"
                      let waiter, _ = handle waiter "SELECT id,n FROM t"
                      priorMove |> Option.iter (fun sql -> Expect.equal (execute sql) (Affected 1UL) sql)
                      let holder, began = handle (create 1 store) "START TRANSACTION"
                      expectOk began "open the key holder's transaction"
                      let holder, affected = handle holder holdSql
                      Expect.equal affected (Affected 1UL) holdSql

                      use started = new Threading.ManualResetEventSlim()
                      let pending = Threading.Tasks.Task.Run(fun () ->
                          started.Set()
                          handle waiter write)
                      Expect.isTrue (started.Wait 5000) "start the point write"
                      let blocked = not (pending.Wait 100)
                      expectOk (handle holder outcome |> snd) outcome
                      Expect.isTrue blocked "wait for the newly claimed key"
                      Expect.isTrue (pending.Wait 5000) "resume after the holder exits"
                      let waiter, result = pending.GetAwaiter().GetResult()
                      let matched = outcome = "COMMIT" || priorMove.IsSome
                      Expect.equal result (Affected(if matched then 1UL else 0UL)) write
                      expectOk (handle waiter "COMMIT" |> snd) "publish the point write"
                      match execute "SELECT id,n FROM t ORDER BY id" with
                      | ResultSet(_, actual) -> Expect.equal actual (if outcome = "COMMIT" then committed else rolledBack) write
                      | other -> failtestf "expected final rows after %s, got %A" write other

          testCase "point write misses share the gap and block inserts until both transactions finish"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let setup, _ = handle (create 3 store) "CREATE TABLE t(id INT PRIMARY KEY,n INT)"
              let _, _ = handle setup "INSERT INTO t VALUES(1,1),(9,9)"
              let first, _ = handle (create 1 store) "BEGIN"
              let first, _ = handle first "SELECT id FROM t WHERE id=1"
              let first, _ = handle first "SAVEPOINT before_miss"
              let first, missed = handle first "UPDATE t SET n=n+1 WHERE id=4"
              Expect.equal missed (Affected 0UL) "the first write misses"
              let first, rolledBack = handle first "ROLLBACK TO SAVEPOINT before_miss"
              Expect.equal rolledBack (Affected 0UL) "return to an already active savepoint"

              let second, _ = handle (create 2 store) "SET innodb_lock_wait_timeout=1"
              let second, _ = handle second "BEGIN"
              let second, missed = handle second "UPDATE t SET n=n+1 WHERE id=4"
              Expect.equal missed (Affected 0UL) "both transactions can seek the missing key"

              let insert, _ = handle (create 4 store) "SET innodb_lock_wait_timeout=1"
              let blocked = handle insert "INSERT INTO t VALUES(5,5)" |> snd
              (handle first "ROLLBACK" |> snd) |> ignore
              let stillBlocked = handle insert "INSERT INTO t VALUES(6,6)" |> snd
              (handle second "ROLLBACK" |> snd) |> ignore
              let released = handle insert "INSERT INTO t VALUES(7,7)" |> snd
              TestSupport.Sql.expectError 1205 blocked "the first neighboring insert waits"
              TestSupport.Sql.expectError 1205 stillBlocked "the second holder retains the gap"
              Expect.equal released (Affected 1UL) "inserts resume when both holders finish"

          testCase "missing decimal and binary primary writes protect their ordered gap"
          <| fun _ ->
              for definition, seed, missing, inside, outside in
                  [ "lane INT,id DECIMAL(23,5),n INT,PRIMARY KEY(lane DESC,id ASC)",
                    "(1,9007199254740993.00001,1),(1,9007199254740993.00009,9)",
                    "lane=1 AND id=9007199254740993.00004",
                    "(1,9007199254740993.00005,5)", "(2,9007199254740993.00005,10)"
                    "id VARBINARY(4) PRIMARY KEY,n INT", "(X'10',1),(X'90',9)",
                    "id=X'40'", "(X'50',5)", "(X'A0',10)" ] do
                  let store = Fsdb.Storage.create ()
                  let run id sql = handle (create id store) sql |> snd
                  for sql in
                      [ $"CREATE TABLE t({definition})"; $"INSERT INTO t VALUES {seed}"
                        "CREATE VIEW v AS SELECT * FROM t WHERE n>0" ] do
                      TestSupport.Sql.expectOk (run 3 sql) sql

                  let first, _ = handle (create 1 store) "START TRANSACTION"
                  let first, result = handle first $"UPDATE t SET n=n+1 WHERE {missing}"
                  Expect.equal result (Affected 0UL) missing
                  let second, _ = handle (create 2 store) "SET innodb_lock_wait_timeout=1"
                  let second, _ = handle second "START TRANSACTION"
                  let second, result = handle second $"DELETE FROM v WHERE {missing}"
                  Expect.equal result (Affected 0UL) "a second writer shares the gap"
                  let observer, _ = handle (create 3 store) "SET innodb_lock_wait_timeout=1"
                  Expect.equal (handle observer $"INSERT INTO t VALUES {outside}" |> snd) (Affected 1UL) "the neighboring prefix does not wait"
                  let insert = $"INSERT INTO t VALUES {inside}"
                  let blocked = handle observer insert |> snd
                  TestSupport.Sql.expectOk (handle first "ROLLBACK" |> snd) "release the first holder"
                  let stillBlocked = handle observer insert |> snd
                  TestSupport.Sql.expectOk (handle second "ROLLBACK" |> snd) "release the second holder"
                  TestSupport.Sql.expectError 1205 blocked definition
                  TestSupport.Sql.expectError 1205 stillBlocked definition
                  Expect.equal (handle observer insert |> snd) (Affected 1UL) "both holders have released the gap"

          testCase "missing text primary writes order equivalent spellings by the next key part"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let observer = create 3 store
              let run sql = handle observer sql |> snd
              for sql in
                  [ "CREATE TABLE t(k VARCHAR(20) COLLATE utf8mb4_0900_ai_ci, seq INT, n INT, PRIMARY KEY(k ASC, seq DESC))"
                    "INSERT INTO t VALUES('é',50,1),('e',10,9),('g',0,0)"
                    "CREATE VIEW v AS SELECT * FROM t WHERE n>0" ] do
                  TestSupport.Sql.expectOk (run sql) sql

              let observer, _ = handle observer "SET innodb_lock_wait_timeout=1"
              let first, _ = handle (create 1 store) "START TRANSACTION"
              let first, result = handle first "UPDATE t SET n=n+1 WHERE k='E' AND seq=30"
              Expect.equal result (Affected 0UL) "the write misses between equivalent spellings"
              let second, _ = handle (create 2 store) "SET innodb_lock_wait_timeout=1"
              let second, _ = handle second "START TRANSACTION"
              let second, result = handle second "DELETE FROM v WHERE k='è' AND seq=30"
              Expect.equal result (Affected 0UL) "an equivalent miss shares the gap"
              Expect.equal (handle observer "INSERT INTO t VALUES('ê',60,6)" |> snd) (Affected 1UL) "the larger suffix is outside"
              let insert = "INSERT INTO t VALUES('É',20,2)"
              let blocked = handle observer insert |> snd
              TestSupport.Sql.expectOk (handle first "ROLLBACK" |> snd) "release the first holder"
              let stillBlocked = handle observer insert |> snd
              TestSupport.Sql.expectOk (handle second "ROLLBACK" |> snd) "release the second holder"
              TestSupport.Sql.expectError 1205 blocked "the equivalent prefix follows the descending suffix"
              TestSupport.Sql.expectError 1205 stillBlocked "the second writer retains the gap"
              Expect.equal (handle observer insert |> snd) (Affected 1UL) "inserts resume after both holders finish"

          testCase "exact locking reads protect missing text decimal and binary primary keys"
          <| fun _ ->
              for definition, seed, missing, inside, suffix, isolation in
                  [ "k VARCHAR(20) COLLATE utf8mb4_0900_ai_ci,seq INT,n INT,PRIMARY KEY(k,seq DESC)",
                    "('é',50,1),('e',10,9),('g',0,0)", "k='E' AND seq=30", "('É',20,2)", "FOR SHARE", "REPEATABLE READ"
                    "id DECIMAL(23,5) PRIMARY KEY,n INT", "(9007199254740993.00001,1),(9007199254740993.00009,9)",
                    "id=9007199254740993.00004", "(9007199254740993.00005,5)", "FOR UPDATE", "REPEATABLE READ"
                    "id VARBINARY(4) PRIMARY KEY,n INT", "(X'10',1),(X'90',9)", "id=X'40'", "(X'50',5)", "", "SERIALIZABLE" ] do
                  let store = Fsdb.Storage.create ()
                  let writer = create 1 store
                  for sql in [ $"CREATE TABLE t({definition})"; $"INSERT INTO t VALUES {seed}" ] do
                      TestSupport.Sql.expectOk (handle writer sql |> snd) sql
                  let writer, _ = handle writer "SET innodb_lock_wait_timeout=1"
                  let reader, _ = handle (create 2 store) $"SET SESSION TRANSACTION ISOLATION LEVEL {isolation}"
                  let reader, _ = handle reader "START TRANSACTION"
                  let reader, result = handle reader $"SELECT n FROM t WHERE {missing} {suffix}"
                  Expect.equal result (ResultSet([ "n" ], [])) missing
                  let insert = $"INSERT INTO t VALUES {inside}"
                  let blocked = handle writer insert |> snd
                  TestSupport.Sql.expectOk (handle reader "ROLLBACK" |> snd) "release the read gap"
                  TestSupport.Sql.expectError 1205 blocked definition
                  Expect.equal (handle writer insert |> snd) (Affected 1UL) "insert proceeds after the reader finishes"

          testCase "exact decimal locking reads at lower isolation leave unrelated rows unlocked"
          <| fun _ ->
              for isolation in [ "READ COMMITTED"; "READ UNCOMMITTED" ] do
                  let store = Fsdb.Storage.create ()
                  let writer = create 1 store
                  for sql in [ "CREATE TABLE t(id DECIMAL(18,3) PRIMARY KEY,n INT)"; "INSERT INTO t VALUES (1.250,1),(9.750,9)" ] do
                      TestSupport.Sql.expectOk (handle writer sql |> snd) sql
                  let writer, _ = handle writer "SET innodb_lock_wait_timeout=1"
                  let openReader id =
                      let reader, _ = handle (create id store) $"SET SESSION TRANSACTION ISOLATION LEVEL {isolation}"
                      let reader, _ = handle reader "SET innodb_lock_wait_timeout=1"
                      handle reader "START TRANSACTION" |> fst
                  let sql = "SELECT n FROM t WHERE id=4 FOR UPDATE"
                  let first, result = handle (openReader 2) sql
                  Expect.equal result (ResultSet([ "n" ], [])) isolation
                  let second, result = handle (openReader 3) sql
                  let updated = handle writer "UPDATE t SET n=2 WHERE id=1.250" |> snd
                  TestSupport.Sql.expectOk (handle second "ROLLBACK" |> snd) "end the second reader"
                  TestSupport.Sql.expectOk (handle first "ROLLBACK" |> snd) "end the first reader"
                  Expect.equal result (ResultSet([ "n" ], [])) "two exact misses can coexist"
                  Expect.equal updated (Affected 1UL) "the missing seek does not lock an unrelated row"

          testCase "full primary locking scans protect the final gap in repeatable reads"
          <| fun _ ->
              let cases =
                  [ "REPEATABLE READ", ", KEY ix(k)", " FORCE INDEX(PRIMARY)", " FOR UPDATE", false
                    "REPEATABLE READ", "", "", " FOR SHARE NOWAIT", true
                    "REPEATABLE READ", ", KEY ix(k)", " FORCE INDEX(PRIMARY)", " FOR UPDATE SKIP LOCKED", false
                    "SERIALIZABLE", "", "", "", true
                    "READ COMMITTED", ", KEY ix(k)", " FORCE INDEX(PRIMARY)", " FOR UPDATE", false
                    "REPEATABLE READ", ", KEY ix(k)", "", " FOR SHARE NOWAIT", true
                    "REPEATABLE READ", ", KEY ix(k)", " FORCE INDEX(ix)", " FOR UPDATE SKIP LOCKED", false
                    "REPEATABLE READ", ", KEY ix(k), KEY covering(n)", " FORCE INDEX(ix)", " FOR SHARE", false
                    "SERIALIZABLE", ", KEY ix(k)", "", "", false
                    "READ COMMITTED", ", KEY ix(k)", " FORCE INDEX(ix)", " FOR UPDATE", false ]
              for isolation, indexes, hint, locking, empty in cases do
                  let store = Fsdb.Storage.create ()
                  let run session sql expected =
                      let next, result = handle session sql
                      Expect.equal result expected sql
                      next
                  let reader = create 1 store
                  let reader = run reader $"CREATE TABLE t(id INT PRIMARY KEY,k INT,n INT{indexes})" (Affected 0UL)
                  let reader = if empty then reader else run reader "INSERT INTO t VALUES(10,1,11),(20,2,22)" (Affected 2UL)
                  let reader = run reader $"SET SESSION TRANSACTION ISOLATION LEVEL {isolation}" (Affected 0UL)
                  let reader = run reader "BEGIN" (Affected 0UL)
                  let rows = if empty then [] else [ [ Some "11" ]; [ Some "22" ] ]
                  let reader = run reader $"SELECT n FROM t{hint}{locking}" (ResultSet([ "n" ], rows))
                  let writer = create 2 store
                  let pending = Threading.Tasks.Task.Run(fun () -> handle writer "INSERT INTO t VALUES(80,3,33)")
                  let observed, wasBlocked = observeLockWait store pending 3.0
                  run reader "ROLLBACK" (Affected 0UL) |> ignore
                  Expect.isTrue (pending.Wait(TimeSpan.FromSeconds 4.0)) "the insert finishes after the reader ends"
                  Expect.isTrue observed "the insert either waits or finishes while the reader is open"
                  Expect.equal wasBlocked (isolation <> "READ COMMITTED") $"{isolation}{indexes}{hint}{locking}"
                  Expect.equal (snd pending.Result) (Affected 1UL) "the final gap is writable after release"

          testCase "nonblocking primary ranges ignore unrelated secondary indexes"
          <| fun _ ->
              let cases =
                  [ "REPEATABLE READ", "FOR UPDATE SKIP LOCKED", true
                    "READ COMMITTED", "FOR UPDATE SKIP LOCKED", false
                    "REPEATABLE READ", "FOR SHARE NOWAIT", false
                    "READ COMMITTED", "FOR SHARE NOWAIT", false ]
              for isolation, locking, expectedWait in cases do
                  let store = Fsdb.Storage.create ()
                  let run session sql expected =
                      let next, result = handle session sql
                      Expect.equal result expected sql
                      next
                  let holder = run (create 1 store) "CREATE TABLE t(id INT PRIMARY KEY,k INT,n INT,KEY ix(k))" (Affected 0UL)
                  let holder = run holder "INSERT INTO t VALUES(10,1,100),(20,2,200),(30,3,300),(40,4,400)" (Affected 4UL)
                  let holder = run holder "BEGIN" (Affected 0UL)
                  let holder = run holder "INSERT INTO t VALUES(25,5,250)" (Affected 1UL)
                  let reader = run (create 2 store) $"SET SESSION TRANSACTION ISOLATION LEVEL {isolation}" (Affected 0UL)
                  let reader = run reader "BEGIN" (Affected 0UL)
                  let reader, result = handle reader $"SELECT n FROM t WHERE id BETWEEN 11 AND 36 {locking}"
                  match locking, result with
                  | "FOR SHARE NOWAIT", Err(3572, _) -> ()
                  | "FOR UPDATE SKIP LOCKED", ResultSet([ "n" ], rows) ->
                      Expect.equal (List.sort rows) [ [ Some "200" ]; [ Some "300" ] ] locking
                  | _ -> failtestf "unexpected result for %s in %s: %A" locking isolation result
                  let writer = create 3 store
                  let pending = Threading.Tasks.Task.Run(fun () -> handle writer "INSERT INTO t VALUES(26,6,260)")
                  let observed, wasBlocked = observeLockWait store pending 3.0
                  run reader "ROLLBACK" (Affected 0UL) |> ignore
                  run holder "ROLLBACK" (Affected 0UL) |> ignore
                  Expect.isTrue (pending.Wait(TimeSpan.FromSeconds 4.0)) "the insert finishes after the locks are released"
                  Expect.isTrue observed "the insert either waits or finishes while the reader is open"
                  Expect.equal wasBlocked expectedWait $"{isolation} {locking}"
                  Expect.equal (snd pending.Result) (Affected 1UL) "insert succeeds"

          testCase "filtered primary locking scans protect gaps only when the scan runs"
          <| fun _ ->
              let cases =
                  [ "TRUE", [ [ Some "11" ]; [ Some "22" ] ], true
                    "id=id AND n>11", [ [ Some "22" ] ], true
                    "n BETWEEN 20 AND 10", [], true
                    "n>11 AND 1=0", [], false
                    "n=11 AND n=22", [], false
                    "n IS NULL", [], false
                    "n > 2000000000000", [], false ]
              for predicate, rows, expectedWait in cases do
                  let store = Fsdb.Storage.create ()
                  let run session sql expected =
                      let next, result = handle session sql
                      Expect.equal result expected sql
                      next
                  let reader = run (create 1 store) "CREATE TABLE t(id INT PRIMARY KEY,k INT,n INT NOT NULL,KEY ix(k))" (Affected 0UL)
                  let reader = run reader "INSERT INTO t VALUES(10,1,11),(20,2,22)" (Affected 2UL)
                  let reader = run reader "BEGIN" (Affected 0UL)
                  let writer = create 2 store
                  let writer =
                      if expectedWait then writer
                      else
                          let writer = run writer "BEGIN" (Affected 0UL)
                          run writer "UPDATE t SET n=23 WHERE id=20" (Affected 1UL)
                  let reader = run reader $"SELECT n FROM t WHERE {predicate} FOR SHARE NOWAIT" (ResultSet([ "n" ], rows))
                  let writer =
                      if expectedWait then writer else run writer "ROLLBACK" (Affected 0UL)
                  let pending = Threading.Tasks.Task.Run(fun () -> handle writer "INSERT INTO t VALUES(80,3,33)")
                  let observed, wasBlocked = observeLockWait store pending 3.0
                  run reader "ROLLBACK" (Affected 0UL) |> ignore
                  Expect.isTrue (pending.Wait(TimeSpan.FromSeconds 4.0)) predicate
                  Expect.isTrue observed predicate
                  Expect.equal wasBlocked expectedWait predicate
                  Expect.equal (snd pending.Result) (Affected 1UL) predicate

          testCase "exact primary reads with NOWAIT or SKIP LOCKED protect the MySQL gap"
          <| fun _ ->
              let run session sql expected =
                  let next, result = handle session sql
                  Expect.equal result expected sql
                  next

              let empty = ResultSet([ "n" ], [])
              for mode, pending, isolation, explicitTransaction in
                  [ "NOWAIT", true, "REPEATABLE READ", false
                    "NOWAIT", true, "REPEATABLE READ", true
                    "NOWAIT", false, "REPEATABLE READ", true
                    "SKIP LOCKED", true, "REPEATABLE READ", true
                    "SKIP LOCKED", true, "READ COMMITTED", true ] do
                  let store = Fsdb.Storage.create ()
                  let writer = run (create 1 store) "SET innodb_lock_wait_timeout=1" (Affected 0UL)
                  run writer "CREATE TABLE gate (id VARCHAR(6) COLLATE utf8mb4_0900_ai_ci PRIMARY KEY,n INT)" (Affected 0UL) |> ignore
                  run writer "INSERT INTO gate VALUES ('a',1),('f',6)" (Affected 2UL) |> ignore
                  let holder = run (create 2 store) "START TRANSACTION" (Affected 0UL)
                  let holder = if pending then run holder "INSERT INTO gate VALUES ('c',3)" (Affected 1UL) else holder
                  let reader = run (create 3 store) $"SET SESSION TRANSACTION ISOLATION LEVEL {isolation}" (Affected 0UL)
                  let reader = if explicitTransaction then run reader "START TRANSACTION" (Affected 0UL) else reader
                  let reader, result = handle reader $"SELECT n FROM gate WHERE id='C' FOR SHARE {mode}"
                  if pending && mode = "NOWAIT" then TestSupport.Sql.expectError 3572 result "the pending key conflicts immediately"
                  else Expect.equal result empty mode
                  if pending && mode = "SKIP LOCKED" then
                      run writer "INSERT INTO gate VALUES ('b',2)" (Affected 1UL) |> ignore
                  run holder "ROLLBACK" (Affected 0UL) |> ignore
                  let insert = "INSERT INTO gate VALUES ('d',4)"
                  let gap = handle writer insert |> snd
                  run reader "ROLLBACK" (Affected 0UL) |> ignore
                  if isolation = "REPEATABLE READ" && (not pending || mode = "SKIP LOCKED") then
                      TestSupport.Sql.expectError 1205 gap "the gap remains protected until the reader ends"
                      run writer insert (Affected 1UL) |> ignore
                  else Expect.equal gap (Affected 1UL) "the neighboring insert can proceed"

          testCase "ordered secondary locking reads protect the gaps visited before LIMIT"
          <| fun _ ->
              for isolation, where, order, limit, offset, selected, blocked in
                  [ "REPEATABLE READ", "", "ASC", 1, 0, [ "10" ], [ 5 ]
                    "REPEATABLE READ", " AND stamp>10", "ASC", 1, 0, [ "20" ], [ 15 ]
                    "REPEATABLE READ", " AND stamp<=30", "DESC", 1, 0, [ "30" ], [ 25; 35 ]
                    "REPEATABLE READ", "", "ASC", 1, 1, [ "20" ], [ 5; 15 ]
                    "READ COMMITTED", "", "ASC", 1, 0, [ "10" ], []
                    "REPEATABLE READ", " AND stamp>10 AND stamp<20", "ASC", 8, 0, [], [ 15 ]
                    "REPEATABLE READ", " AND stamp>10 AND stamp<20", "DESC", 8, 0, [], [ 5; 15 ]
                    "REPEATABLE READ", " AND stamp<=20", "ASC", 8, 0, [ "10"; "20" ], [ 5; 15; 25 ]
                    "REPEATABLE READ", " AND stamp>=20", "DESC", 8, 0, [ "30"; "20" ], [ 5; 15; 25; 35 ] ] do
                  let store = Fsdb.Storage.create ()
                  let run session sql expected =
                      let next, result = handle session sql
                      Expect.equal result expected sql
                      next
                  let owner = create 1 store
                  run owner "CREATE TABLE jobs(id INT PRIMARY KEY,k INT,stamp INT,KEY ix(k,stamp,id))" (Affected 0UL) |> ignore
                  run owner "INSERT INTO jobs VALUES(1,0,0),(10,7,10),(20,7,20),(30,7,30),(40,8,0)" (Affected 5UL) |> ignore
                  let reader = run owner $"SET TRANSACTION ISOLATION LEVEL {isolation}" (Affected 0UL)
                  let reader = run reader "BEGIN" (Affected 0UL)
                  let query = $"SELECT id FROM jobs FORCE INDEX(ix) WHERE k=7{where} ORDER BY stamp {order},id {order} LIMIT {limit} OFFSET {offset} FOR UPDATE"
                  let reader = run reader query (ResultSet([ "id" ], selected |> List.map (fun id -> [ Some id ])))
                  let writer = run (create 2 store) "SET innodb_lock_wait_timeout=1" (Affected 0UL)
                  for stamp in [ 5; 15; 25; 35 ] do
                      for sql in [ $"INSERT INTO jobs VALUES(100,7,{stamp})"; $"UPDATE jobs SET k=7,stamp={stamp} WHERE id=40" ] do
                          let writer = run writer "BEGIN" (Affected 0UL)
                          let writer, result = handle writer sql
                          if List.contains stamp blocked then TestSupport.Sql.expectError 1205 result sql
                          else Expect.equal result (Affected 1UL) sql
                          run writer "ROLLBACK" (Affected 0UL) |> ignore
                  run reader "ROLLBACK" (Affected 0UL) |> ignore
                  run writer "INSERT INTO jobs VALUES(100,7,5)" (Affected 1UL) |> ignore

          testCase "duplicate inserts reach the existing record before checking a secondary gap"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let run session sql expected =
                  let next, result = handle session sql
                  Expect.equal result expected sql
                  next
              let owner = create 1 store
              run owner "CREATE TABLE jobs(id INT PRIMARY KEY,k INT,stamp INT,KEY ix(k,stamp,id))" (Affected 0UL) |> ignore
              run owner "INSERT INTO jobs VALUES(1,0,0),(10,7,10),(40,8,0),(60,7,10)" (Affected 4UL) |> ignore
              let reader = run owner "BEGIN" (Affected 0UL)
              let reader =
                  run reader "SELECT id FROM jobs FORCE INDEX(ix) WHERE k=7 ORDER BY stamp,id LIMIT 1 FOR UPDATE"
                      (ResultSet([ "id" ], [ [ Some "10" ] ]))
              let writer = run (create 2 store) "SET innodb_lock_wait_timeout=1" (Affected 0UL)
              let writer, duplicate = handle writer "INSERT INTO jobs VALUES(40,7,5)"
              TestSupport.Sql.expectError 1062 duplicate "the secondary value is never inserted"
              let writer = run writer "INSERT IGNORE INTO jobs VALUES(40,7,5)" (Affected 0UL)
              let writer = run writer "INSERT INTO jobs VALUES(40,7,5) ON DUPLICATE KEY UPDATE stamp=1" (Affected 2UL)
              let movingUpsert = "INSERT INTO jobs VALUES(40,8,0) ON DUPLICATE KEY UPDATE k=7,stamp=5"
              let writer, move = handle writer movingUpsert
              TestSupport.Sql.expectError 1205 move "the duplicate update moves into the secondary gap"
              let writer, primaryMove =
                  handle writer "INSERT INTO jobs VALUES(60,7,10) ON DUPLICATE KEY UPDATE id=5"
              TestSupport.Sql.expectError 1205 primaryMove "the primary key changes the secondary index position"
              let writer, replace = handle writer "REPLACE INTO jobs VALUES(40,7,5)"
              TestSupport.Sql.expectError 1205 replace "REPLACE really moves into the secondary gap"
              let writer = run writer "SELECT k,stamp FROM jobs WHERE id=40" (ResultSet([ "k"; "stamp" ], [ [ Some "8"; Some "1" ] ]))
              run reader "ROLLBACK" (Affected 0UL) |> ignore
              run writer movingUpsert (Affected 2UL) |> ignore

          testCase "duplicate-key updates publish once after a secondary gap wait"
          <| fun _ ->
              for ending, otherPayload in [ "COMMIT", "99"; "ROLLBACK", "0" ] do
                  let store = Fsdb.Storage.create ()
                  let run session sql expected =
                      let next, result = handle session sql
                      Expect.equal result expected sql
                      next
                  let owner = create 1 store
                  run owner "CREATE TABLE jobs(id INT PRIMARY KEY,k INT,stamp INT,payload INT,KEY ix(k,stamp,id))" (Affected 0UL)
                  |> ignore
                  run owner "INSERT INTO jobs VALUES(1,0,0,0),(10,7,10,0),(40,8,0,0)" (Affected 3UL) |> ignore
                  let holder = run owner "BEGIN" (Affected 0UL)
                  let holder =
                      run holder "SELECT id FROM jobs FORCE INDEX(ix) WHERE k=7 ORDER BY stamp,id LIMIT 1 FOR UPDATE"
                          (ResultSet([ "id" ], [ [ Some "10" ] ]))
                  let holder = run holder "UPDATE jobs SET payload=99 WHERE id=1" (Affected 1UL)
                  let writer = run (create 2 store) "SET innodb_lock_wait_timeout=5" (Affected 0UL)
                  let writer = run writer "SET @evaluations=0" (Affected 0UL)
                  let waiting =
                      Threading.Tasks.Task.Run(fun () ->
                          handle writer
                              "INSERT INTO jobs SELECT 40,8,0,0 ON DUPLICATE KEY UPDATE k=7,stamp=5,payload=(@evaluations:=@evaluations+1)")
                  let _, wasWaiting = observeLockWait store waiting 3.0
                  run holder ending (Affected 0UL) |> ignore
                  Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "the upsert finishes after the gap is released"
                  Expect.isTrue wasWaiting "the upsert waits on the destination gap"
                  let writer, result = waiting.Result
                  Expect.equal result (Affected 2UL) "the duplicate row changed"
                  run writer "SELECT @evaluations AS n" (ResultSet([ "n" ], [ [ Some "1" ] ])) |> ignore
                  run writer "SELECT payload FROM jobs WHERE id IN (1,40) ORDER BY id"
                      (ResultSet([ "payload" ], [ [ Some otherPayload ]; [ Some "1" ] ]))
                  |> ignore

          testCase "duplicate-key updates wait for the actual primary destination"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let run session sql expected =
                  let next, result = handle session sql
                  Expect.equal result expected sql
                  next
              let setup = create 1 store
              run setup "CREATE TABLE jobs(id INT PRIMARY KEY,u INT UNIQUE)" (Affected 0UL) |> ignore
              run setup "INSERT INTO jobs VALUES(10,1),(20,2),(40,4)" (Affected 3UL) |> ignore
              let holder = run setup "BEGIN" (Affected 0UL)
              let holder = run holder "SELECT id FROM jobs WHERE id=15 FOR UPDATE" (ResultSet([ "id" ], []))
              let writer = run (create 2 store) "SET innodb_lock_wait_timeout=1" (Affected 0UL)
              let sql = "INSERT INTO jobs VALUES(40,4) ON DUPLICATE KEY UPDATE id=15"
              let writer, result = handle writer sql
              TestSupport.Sql.expectError 1205 result "the duplicate update enters a protected primary gap"
              run holder "ROLLBACK" (Affected 0UL) |> ignore
              run writer sql (Affected 2UL) |> ignore

          testCase "duplicate-key updates recheck the actual unique destination after waiting"
          <| fun _ ->
              for ignoreDuplicates, foundRows, transactional, ending in
                  [ for ignoreDuplicates, foundRows in [ false, false; true, false; true, true ] do
                        for transactional in [ false; true ] do
                            for ending in [ "COMMIT"; "ROLLBACK" ] do
                                yield ignoreDuplicates, foundRows, transactional, ending ] do
                  let store = Fsdb.Storage.create ()
                  let run session sql expected =
                      let next, result = handle session sql
                      Expect.equal result expected sql
                      next
                  let setup = create 1 store
                  run setup "CREATE TABLE jobs(id INT PRIMARY KEY,u INT NOT NULL,UNIQUE KEY ux(u))" (Affected 0UL) |> ignore
                  run setup "INSERT INTO jobs VALUES(30,3),(40,4)" (Affected 2UL) |> ignore
                  let holder = run (create 2 store) "BEGIN" (Affected 0UL)
                  let holder = run holder "UPDATE jobs SET u=7 WHERE id=30" (Affected 1UL)
                  let writer = create 3 store
                  let writer =
                      if foundRows then { writer with Capabilities = writer.Capabilities ||| Fsdb.Protocol.ClientFoundRows }
                      else writer
                  let writer = run writer "SET innodb_lock_wait_timeout=5" (Affected 0UL)
                  let writer = if transactional then run writer "BEGIN" (Affected 0UL) else writer
                  let insert = if ignoreDuplicates then "INSERT IGNORE" else "INSERT"
                  let waiting =
                      Threading.Tasks.Task.Run(fun () ->
                          handle writer $"{insert} INTO jobs VALUES(40,4) ON DUPLICATE KEY UPDATE u=7")
                  let _, wasWaiting = observeLockWait store waiting 3.0
                  let _, holderResult = handle holder ending
                  Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "the upsert finishes after the holder ends"
                  Expect.isTrue wasWaiting "the upsert waits for the destination owner"
                  Expect.equal holderResult (Affected 0UL) "the holder can finish"
                  let writer, result = waiting.Result
                  let expected, rows =
                      if ending = "COMMIT" then
                          let result =
                              if ignoreDuplicates then Affected(if foundRows then 1UL else 0UL)
                              else Err(1062, "Duplicate entry '7' for key 'jobs.ux'")
                          result, [ [ Some "7" ]; [ Some "4" ] ]
                      else Affected 2UL, [ [ Some "3" ]; [ Some "7" ] ]
                  Expect.equal result expected ending
                  if ignoreDuplicates then
                      let warnings = if ending = "COMMIT" then [ 1062 ] else []
                      Expect.equal (writer.Diagnostics |> List.map _.Code) warnings "only the rejected update warns"
                  if transactional then run writer "COMMIT" (Affected 0UL) |> ignore
                  run setup "SELECT u FROM jobs ORDER BY id" (ResultSet([ "u" ], rows)) |> ignore

          testCase "INSERT IGNORE skips conflicting duplicate updates and continues the batch"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let run session sql expected =
                  let next, result = handle session sql
                  Expect.equal result expected sql
                  next
              let session = create 1 store
              let session = run session "CREATE TABLE jobs(id INT PRIMARY KEY,u INT UNIQUE,p INT)" (Affected 0UL)
              let session = run session "INSERT INTO jobs VALUES(1,1,0),(2,2,0)" (Affected 2UL)
              let session =
                  run session
                      "INSERT IGNORE INTO jobs VALUES(1,1,2),(3,3,0),(1,1,4) ON DUPLICATE KEY UPDATE u=VALUES(p),p=jobs.p+1"
                      (Affected 3UL)
              Expect.equal (session.Diagnostics |> List.map _.Code) [ 1287; 1062 ] "the duplicate follows the VALUES warning"
              run session "SELECT u,p FROM jobs ORDER BY id"
                  (ResultSet([ "u"; "p" ], [ [ Some "4"; Some "1" ]; [ Some "2"; Some "0" ]; [ Some "3"; Some "0" ] ]))
              |> ignore

              let foundRows = { session with Capabilities = session.Capabilities ||| Fsdb.Protocol.ClientFoundRows }
              let skipped = run foundRows "INSERT IGNORE INTO jobs VALUES(1,4,1) ON DUPLICATE KEY UPDATE u=2" (Affected 1UL)
              Expect.equal (skipped.Diagnostics |> List.map _.Code) [ 1062 ] "the skipped match counts in found-row mode"

              let session = run session "CREATE TABLE slots(id INT AUTO_INCREMENT PRIMARY KEY,u INT UNIQUE)" (Affected 0UL)
              let session = run session "INSERT INTO slots(u) VALUES(1),(2)" (Affected 2UL)
              let session = run session "INSERT IGNORE INTO slots(u) VALUES(1),(3) ON DUPLICATE KEY UPDATE u=2" (Affected 1UL)
              Expect.equal (session.Diagnostics |> List.map _.Code) [ 1062 ] "the rejected duplicate warns"
              let session = run session "SELECT id FROM slots WHERE u=3" (ResultSet([ "id" ], [ [ Some "3" ] ]))
              let session = run session "INSERT INTO slots(u) VALUES(9)" (Affected 1UL)
              run session "SELECT id FROM slots WHERE u=9" (ResultSet([ "id" ], [ [ Some "5" ] ])) |> ignore

          testCase "INSERT IGNORE resumes a duplicate-update batch after a late collision"
          <| fun _ ->
              for ending, foundRows in
                  [ "COMMIT", false; "COMMIT", true; "ROLLBACK", false; "TIMEOUT", false ] do
                  let store = Fsdb.Storage.create ()
                  let run session sql expected =
                      let next, result = handle session sql
                      Expect.equal result expected sql
                      next
                  let setup = create 1 store
                  run setup "CREATE TABLE jobs(id INT PRIMARY KEY,u INT UNIQUE,p INT)" (Affected 0UL) |> ignore
                  run setup "INSERT INTO jobs VALUES(30,3,0),(40,4,0)" (Affected 2UL) |> ignore
                  let holder = run (create 2 store) "BEGIN" (Affected 0UL)
                  let holder = run holder "UPDATE jobs SET u=7 WHERE id=30" (Affected 1UL)
                  let writer = create 3 store
                  let writer =
                      if foundRows then { writer with Capabilities = writer.Capabilities ||| Fsdb.Protocol.ClientFoundRows }
                      else writer
                  let timeout = if ending = "TIMEOUT" then 1 else 5
                  let writer = run writer $"SET innodb_lock_wait_timeout={timeout}" (Affected 0UL)
                  let writer = run writer "SET @calls=0" (Affected 0UL)
                  let sql =
                      "INSERT IGNORE INTO jobs VALUES(50,5,0),(40,4,0),(60,4,0) ON DUPLICATE KEY UPDATE u=7,p=(@calls:=@calls+1)"
                  let waiting = Threading.Tasks.Task.Run(fun () -> handle writer sql)
                  let _, wasWaiting = observeLockWait store waiting 3.0
                  if ending <> "TIMEOUT" then run holder ending (Affected 0UL) |> ignore
                  Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 6.0)) "the upsert finishes"
                  if ending = "TIMEOUT" then run holder "ROLLBACK" (Affected 0UL) |> ignore
                  Expect.isTrue wasWaiting "the duplicate candidate waits for the destination key"
                  let writer, result = waiting.Result
                  let warnings = if ending = "COMMIT" then [ 1062; 1062 ] else []
                  Expect.equal (writer.Diagnostics |> List.filter (fun entry -> entry.Code = 1062) |> List.map _.Code) warnings "one warning per rejected candidate"
                  let row values = List.map Some values
                  let rows, calls =
                      match ending with
                      | "COMMIT" ->
                          Expect.equal result (Affected(if foundRows then 3UL else 1UL)) "only the independent insert changes a row"
                          [ row [ "30"; "7"; "0" ]; row [ "40"; "4"; "0" ]; row [ "50"; "5"; "0" ] ], "2"
                      | "ROLLBACK" ->
                          Expect.equal result (Affected 4UL) "the last candidate inserts after the successful move frees its key"
                          [ row [ "30"; "3"; "0" ]; row [ "40"; "7"; "1" ]; row [ "50"; "5"; "0" ]; row [ "60"; "4"; "0" ] ], "1"
                      | _ ->
                          TestSupport.Sql.expectError 1205 result "the timeout aborts the batch"
                          [ row [ "30"; "3"; "0" ]; row [ "40"; "4"; "0" ] ], "1"
                  run setup "SELECT id,u,p FROM jobs ORDER BY id" (ResultSet([ "id"; "u"; "p" ], rows)) |> ignore
                  run writer "SELECT @calls AS calls" (ResultSet([ "calls" ], [ row [ calls ] ])) |> ignore

          testCase "an ignored upsert from a temporary source refreshes only the permanent target"
          <| fun _ ->
              for sql, shadowedView, explicitTransaction, ending in
                  [ for sql, shadowedView in
                        [ "INSERT IGNORE INTO jobs SELECT feed.id,feed.u,feed.p FROM feed ORDER BY feed.id ON DUPLICATE KEY UPDATE u=7,p=1", false
                          "INSERT IGNORE INTO jobs VALUES(10,5,0),(40,4,0),(60,4,0) ON DUPLICATE KEY UPDATE u=7,p=(SELECT 1 FROM feed WHERE id=40)", false
                          "INSERT IGNORE INTO active_jobs SELECT feed.id,feed.u,feed.p FROM feed ORDER BY feed.id ON DUPLICATE KEY UPDATE u=7,p=1", true ] do
                        for explicitTransaction in [ false; true ] do
                            for ending in [ "COMMIT"; "ROLLBACK"; "TIMEOUT" ] do
                                yield sql, shadowedView, explicitTransaction, ending ] do
                  let store = Fsdb.Storage.create ()
                  let run session sql expected =
                      let next, result = handle session sql
                      Expect.equal result expected sql
                      next
                  let setup = create 1 store
                  for sql, count in
                      [ "CREATE TABLE jobs(id INT PRIMARY KEY,u INT UNIQUE,p INT)", 0UL
                        "INSERT INTO jobs VALUES(30,3,0),(40,4,0)", 2UL
                        "CREATE TABLE feed(id INT PRIMARY KEY,u INT,p INT)", 0UL
                        "INSERT INTO feed VALUES(99,99,99)", 1UL ] do
                      run setup sql (Affected count) |> ignore
                  let writer = run (create 3 store) "CREATE TEMPORARY TABLE feed(id INT PRIMARY KEY,u INT,p INT)" (Affected 0UL)
                  let writer = run writer "INSERT INTO feed VALUES(10,5,0),(40,4,0),(60,4,0)" (Affected 3UL)
                  let writer =
                      if shadowedView then
                          run setup "CREATE VIEW active_jobs AS SELECT id,u,p FROM jobs WHERE id>0 WITH CHECK OPTION" (Affected 0UL) |> ignore
                          let writer = run writer "CREATE TEMPORARY TABLE jobs(local_id INT PRIMARY KEY)" (Affected 0UL)
                          run writer "INSERT INTO jobs VALUES(99)" (Affected 1UL)
                      else writer
                  let limit = if ending = "TIMEOUT" then 1 else 5
                  let writer = run writer $"SET innodb_lock_wait_timeout={limit}" (Affected 0UL)
                  let writer = if explicitTransaction then run writer "BEGIN" (Affected 0UL) else writer
                  let owner = run (create 2 store) "BEGIN" (Affected 0UL)
                  let owner = run owner "UPDATE jobs SET u=7 WHERE id=30" (Affected 1UL)
                  let owner = run owner "UPDATE feed SET p=100 WHERE id=99" (Affected 1UL)
                  let pending = Threading.Tasks.Task.Run(fun () -> handle writer sql)
                  let _, wasWaiting = observeLockWait store pending 3.0
                  if ending <> "TIMEOUT" then run owner ending (Affected 0UL) |> ignore
                  Expect.isTrue (pending.Wait(TimeSpan.FromSeconds 6.0)) "the temporary-source batch finishes"
                  if ending = "TIMEOUT" then run owner "ROLLBACK" (Affected 0UL) |> ignore
                  Expect.isTrue wasWaiting "the permanent destination waits"
                  let writer, result = pending.Result
                  let warnings = if ending = "COMMIT" then [ 1062; 1062 ] else []
                  let row (values: int list) = values |> List.map (string >> Some)
                  let finalRows =
                      match ending with
                      | "COMMIT" ->
                          Expect.equal result (Affected 1UL) "the independent insert survives"
                          [ [ 10; 5; 0 ]; [ 30; 7; 0 ]; [ 40; 4; 0 ] ]
                      | "ROLLBACK" ->
                          Expect.equal result (Affected 4UL) "the rejected destination is now available"
                          [ [ 10; 5; 0 ]; [ 30; 3; 0 ]; [ 40; 7; 1 ]; [ 60; 4; 0 ] ]
                      | _ ->
                          TestSupport.Sql.expectError 1205 result "the whole batch rolls back"
                          [ [ 30; 3; 0 ]; [ 40; 4; 0 ] ]
                  Expect.equal (writer.Diagnostics |> List.filter (fun entry -> entry.Code = 1062) |> List.map _.Code) warnings "duplicate warnings"
                  let writer = if explicitTransaction then run writer "COMMIT" (Affected 0UL) else writer
                  run writer "SELECT id,u,p FROM feed ORDER BY id"
                      (ResultSet([ "id"; "u"; "p" ], [ row [ 10; 5; 0 ]; row [ 40; 4; 0 ]; row [ 60; 4; 0 ] ]))
                  |> ignore
                  if shadowedView then
                      run writer "SELECT local_id FROM jobs" (ResultSet([ "local_id" ], [ row [ 99 ] ])) |> ignore
                  run setup "SELECT id,u,p FROM jobs ORDER BY id" (ResultSet([ "id"; "u"; "p" ], List.map row finalRows)) |> ignore
                  let backing = if ending = "COMMIT" then 100 else 99
                  run setup "SELECT p FROM feed" (ResultSet([ "p" ], [ row [ backing ] ])) |> ignore

          testCase "insert-family view writes keep temporary sources and use permanent targets"
          <| fun _ ->
              for sql, affected, rows in
                  [ "INSERT INTO active_jobs SELECT n,u,p FROM jobs WHERE n=50", 1UL, [ [ 30; 3; 0 ]; [ 50; 5; 8 ] ]
                    "INSERT IGNORE INTO active_jobs SELECT n,u,p FROM jobs ORDER BY n ON DUPLICATE KEY UPDATE p=1", 3UL,
                        [ [ 30; 3; 1 ]; [ 50; 5; 8 ] ]
                    "REPLACE INTO active_jobs SELECT n,u,p FROM jobs ORDER BY n", 3UL, [ [ 30; 3; 7 ]; [ 50; 5; 8 ] ]
                    "INSERT INTO active_jobs VALUES((SELECT MAX(n) FROM jobs),5,9)", 1UL, [ [ 30; 3; 0 ]; [ 50; 5; 9 ] ] ] do
                  let store = Fsdb.Storage.create ()
                  let run session sql expected =
                      let next, result = handle session sql
                      Expect.equal result expected sql
                      next
                  let setup = create 1 store
                  run setup "CREATE TABLE jobs(id INT PRIMARY KEY,u INT UNIQUE,p INT)" (Affected 0UL) |> ignore
                  run setup "INSERT INTO jobs VALUES(30,3,0)" (Affected 1UL) |> ignore
                  run setup "CREATE VIEW active_jobs AS SELECT id,u,p FROM jobs WHERE id>0 WITH CHECK OPTION" (Affected 0UL) |> ignore
                  let writer = run (create 2 store) "CREATE TEMPORARY TABLE jobs(n INT PRIMARY KEY,u INT,p INT)" (Affected 0UL)
                  let writer = run writer "INSERT INTO jobs VALUES(30,3,7),(50,5,8)" (Affected 2UL)
                  let writer = run writer sql (Affected affected)
                  let row (values: int list) = values |> List.map (string >> Some)
                  run setup "SELECT id,u,p FROM jobs ORDER BY id" (ResultSet([ "id"; "u"; "p" ], List.map row rows)) |> ignore
                  run writer "SELECT n,u,p FROM jobs ORDER BY n"
                      (ResultSet([ "n"; "u"; "p" ], [ row [ 30; 3; 7 ]; row [ 50; 5; 8 ] ])) |> ignore

          testCase "duplicate-key updates preserve validated key moves when publishing after a wait"
          <| fun _ ->
              for values, affected, row20, row40 in
                  [ "(40,4,7),(40,4,4)", 4UL, "2", "4"
                    "(40,4,7),(20,2,4)", 4UL, "4", "7"
                    "(40,4,7),(20,2,4),(40,4,2)", 6UL, "4", "2" ] do
                  let store = Fsdb.Storage.create ()
                  let run session sql expected =
                      let next, result = handle session sql
                      Expect.equal result expected sql
                      next
                  let setup = create 1 store
                  run setup "CREATE TABLE jobs(id INT PRIMARY KEY,u INT UNIQUE,p INT)" (Affected 0UL) |> ignore
                  run setup "INSERT INTO jobs VALUES(10,1,0),(20,2,0),(30,3,0),(40,4,0)" (Affected 4UL) |> ignore
                  let holder = run (create 2 store) "BEGIN" (Affected 0UL)
                  let holder = run holder "UPDATE jobs SET u=7 WHERE id=30" (Affected 1UL)
                  let writer = run (create 3 store) "SET innodb_lock_wait_timeout=5" (Affected 0UL)
                  let waiting =
                      Threading.Tasks.Task.Run(fun () ->
                          handle writer $"INSERT INTO jobs VALUES{values} ON DUPLICATE KEY UPDATE u=VALUES(p)")
                  let _, wasWaiting = observeLockWait store waiting 3.0
                  run setup "UPDATE jobs SET p=1 WHERE id=10" (Affected 1UL) |> ignore
                  run holder "ROLLBACK" (Affected 0UL) |> ignore
                  Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "the upsert resumes"
                  Expect.isTrue wasWaiting "the upsert waits for the intermediate key"
                  Expect.equal (snd waiting.Result) (Affected affected) values
                  run setup "SELECT u,p FROM jobs ORDER BY id"
                      (ResultSet([ "u"; "p" ],
                          [ [ Some "1"; Some "1" ]; [ Some row20; Some "0" ]; [ Some "3"; Some "0" ]; [ Some row40; Some "0" ] ]))
                  |> ignore

          testCase "ordered secondary SKIP LOCKED retains the gap after the pending record"
          <| fun _ ->
              for ending in [ "COMMIT"; "ROLLBACK" ] do
                  let store = Fsdb.Storage.create ()
                  let run session sql expected =
                      let next, result = handle session sql
                      Expect.equal result expected sql
                      next
                  let writer = create 1 store
                  run writer "CREATE TABLE jobs(id INT PRIMARY KEY,k INT,stamp INT,KEY ix(k,stamp,id))" (Affected 0UL) |> ignore
                  run writer "INSERT INTO jobs VALUES(1,0,0),(10,7,10)" (Affected 2UL) |> ignore
                  let writer = run writer "BEGIN" (Affected 0UL)
                  let writer = run writer "INSERT INTO jobs VALUES(99,7,5)" (Affected 1UL)
                  let reader = run (create 2 store) "BEGIN" (Affected 0UL)
                  let reader =
                      run reader "SELECT id FROM jobs FORCE INDEX(ix) WHERE k=7 ORDER BY stamp,id LIMIT 1 FOR UPDATE SKIP LOCKED"
                          (ResultSet([ "id" ], [ [ Some "10" ] ]))
                  let witness = run (create 3 store) "SET innodb_lock_wait_timeout=1" (Affected 0UL)
                  let probe stamp blocked =
                      let witness = run witness "BEGIN" (Affected 0UL)
                      let sql = $"INSERT INTO jobs VALUES(100,7,{stamp})"
                      let witness, result = handle witness sql
                      if blocked then TestSupport.Sql.expectError 1205 result sql
                      else Expect.equal result (Affected 1UL) sql
                      run witness "ROLLBACK" (Affected 0UL) |> ignore
                  probe 2 false
                  probe 7 true
                  run writer ending (Affected 0UL) |> ignore
                  probe 2 (ending = "ROLLBACK")
                  probe 7 true
                  run reader "ROLLBACK" (Affected 0UL) |> ignore

          testCase "ordered secondary blocking read reopens after a pending insert"
          <| fun _ ->
              for isolation, ending, expected in
                  [ "READ COMMITTED", "COMMIT", "20"
                    "READ COMMITTED", "ROLLBACK", "10"
                    "REPEATABLE READ", "COMMIT", "20"
                    "REPEATABLE READ", "ROLLBACK", "10"
                    "READ COMMITTED", "COMMIT", "30"
                    "REPEATABLE READ", "COMMIT", "30" ] do
                  let store = Fsdb.Storage.create ()
                  let run session sql count =
                      let next, result = handle session sql
                      Expect.equal result (Affected count) sql
                      next
                  let owner = create 1 store
                  run owner "CREATE TABLE jobs(id INT PRIMARY KEY,k INT,stamp INT,KEY ix(k,stamp,id))" 0UL |> ignore
                  run owner "INSERT INTO jobs VALUES(10,7,10),(30,7,30)" 2UL |> ignore
                  let holder = run owner "BEGIN" 0UL
                  let change =
                      if expected = "30" then "UPDATE jobs SET stamp=40 WHERE id=10"
                      else "INSERT INTO jobs VALUES(20,7,5)"
                  let holder = run holder change 1UL
                  let reader = run (create 2 store) $"SET TRANSACTION ISOLATION LEVEL {isolation}" 0UL
                  let reader = run reader "SET innodb_lock_wait_timeout=5" 0UL
                  let reader = run reader "BEGIN" 0UL
                  let waiting = Threading.Tasks.Task.Run(fun () ->
                      handle reader "SELECT id FROM jobs FORCE INDEX(ix) WHERE k=7 ORDER BY stamp,id LIMIT 1 FOR UPDATE")
                  let _, wasWaiting = observeLockWait store waiting 3.0
                  run holder ending 0UL |> ignore
                  Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "the read finishes after the write resolves"
                  let reader, result = waiting.Result
                  if expected = "30" then
                      let moved = handle (create 3 store) "SELECT id FROM jobs WHERE id=10 FOR UPDATE NOWAIT" |> snd
                      Expect.equal moved (ResultSet([ "id" ], [ [ Some "10" ] ])) "the moved record was outside the visited slice"
                  run reader "ROLLBACK" 0UL |> ignore
                  Expect.isTrue wasWaiting "the reader enters the wait graph before the holder ends"
                  Expect.equal result (ResultSet([ "id" ], [ [ Some expected ] ])) "the seek reopens on the current index"

          testCase "a cascaded delete holds the child's old unique key through commit or rollback"
          <| fun _ ->
              for isolation in [ "READ COMMITTED"; "REPEATABLE READ" ] do
                  for ending in [ "COMMIT"; "ROLLBACK" ] do
                      let store = Fsdb.Storage.create ()
                      let run session sql expected =
                          let next, result = handle session sql
                          Expect.equal result expected sql
                          next
                      let holder = create 1 store
                      let holder = run holder "CREATE TABLE owners(id INT PRIMARY KEY)" (Affected 0UL)
                      let holder = run holder "CREATE TABLE jobs(id INT PRIMARY KEY,u INT NOT NULL,owner INT,UNIQUE KEY ux(u),FOREIGN KEY(owner) REFERENCES owners(id) ON DELETE CASCADE)" (Affected 0UL)
                      let holder = run holder "INSERT INTO owners VALUES(0),(30)" (Affected 2UL)
                      let holder = run holder "INSERT INTO jobs VALUES(20,2,0),(30,3,30),(40,4,0)" (Affected 3UL)
                      let holder = run holder $"SET TRANSACTION ISOLATION LEVEL {isolation}" (Affected 0UL)
                      let holder = run holder "BEGIN" (Affected 0UL)
                      let holder = run holder "DELETE FROM owners WHERE id=30" (Affected 1UL)
                      let writer = run (create 2 store) $"SET TRANSACTION ISOLATION LEVEL {isolation}" (Affected 0UL)
                      let writer = run writer "SET innodb_lock_wait_timeout=5" (Affected 0UL)
                      let waiting = Threading.Tasks.Task.Run(fun () -> handle writer "INSERT INTO jobs VALUES(60,3,0)")
                      let entered, wasWaiting = observeLockWait store waiting 3.0
                      run holder ending (Affected 0UL) |> ignore
                      Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "the insert finishes after the delete resolves"
                      let scenario = $"{isolation}, {ending}"
                      Expect.isTrue (entered && wasWaiting) scenario
                      let expected =
                          if ending = "COMMIT" then Affected 1UL
                          else Err(1062, "Duplicate entry '3' for key 'jobs.ux'")
                      Expect.equal (snd waiting.Result) expected scenario
                      let keyOwner = if ending = "COMMIT" then "60" else "30"
                      run (create 3 store) "SELECT id FROM jobs WHERE u=3" (ResultSet([ "id" ], [ [ Some keyOwner ] ])) |> ignore

          testCase "updates and upserts recheck occupied destinations in row order without repeating assignments"
          <| fun _ ->
              let kinds =
                  [ for ignored in [ false; true ] do
                        yield false, ignored, false
                        yield true, ignored, false
                        yield true, ignored, true ]
              for upsert, ignored, laterIncoming in kinds do
                  for firstEnding, secondEnding in [ "COMMIT", "COMMIT"; "COMMIT", "ROLLBACK"; "ROLLBACK", "COMMIT"; "ROLLBACK", "ROLLBACK" ] do
                      let store = Fsdb.Storage.create ()
                      let run session sql expected =
                          let next, result = handle session sql
                          Expect.equal result expected sql
                          next
                      let setup = create 1 store
                      let setup = run setup "CREATE TABLE jobs(id INT PRIMARY KEY,u INT NOT NULL,p INT,UNIQUE KEY ux(u))" (Affected 0UL)
                      let setup = run setup "INSERT INTO jobs VALUES(20,2,0),(30,3,0),(40,4,0),(50,5,0),(60,6,0)" (Affected 5UL)
                      let first = run (create 2 store) "BEGIN" (Affected 0UL)
                      let first = run first "UPDATE jobs SET u=1 WHERE id=30" (Affected 1UL)
                      let second = run (create 3 store) "BEGIN" (Affected 0UL)
                      let second =
                          if laterIncoming then
                              run second "SELECT id FROM jobs FORCE INDEX(PRIMARY) WHERE id=60 FOR UPDATE"
                                  (ResultSet([ "id" ], [ [ Some "60" ] ]))
                          else run second "UPDATE jobs SET u=9 WHERE id=40" (Affected 1UL)
                      let writer = run (create 4 store) "SET innodb_lock_wait_timeout=3" (Affected 0UL)
                      let writer = run writer "SET @calls=0" (Affected 0UL)
                      let secondKey = if laterIncoming then "6" else "4"
                      let assignments = $"p=(@calls:=@calls+1),u=CASE id WHEN 50 THEN 3 ELSE {secondKey} END"
                      let ignoreClause = if ignored then " IGNORE" else ""
                      let sql =
                          if upsert then
                              $"INSERT{ignoreClause} INTO jobs VALUES(50,5,0),(60,6,0) ON DUPLICATE KEY UPDATE {assignments}"
                          else $"UPDATE{ignoreClause} jobs SET {assignments} WHERE id>=50 ORDER BY id"
                      let waiting = Threading.Tasks.Task.Run(fun () -> handle writer sql)
                      let pendingOwners () =
                          lock store.LockWaits.SyncRoot (fun () ->
                              store.LockWaits.Edges.Values |> Seq.collect _.Blockers |> Set.ofSeq)
                      let awaitWait predicate =
                          Threading.SpinWait.SpinUntil((fun () -> predicate (pendingOwners ()) || waiting.IsCompleted), TimeSpan.FromSeconds 2.0)
                      let firstObserved = awaitWait (not << Set.isEmpty)
                      let firstOwners = pendingOwners ()
                      run first firstEnding (Affected 0UL) |> ignore
                      let secondWait owners = not (Set.isEmpty owners) && owners <> firstOwners
                      let secondObserved = awaitWait secondWait
                      let secondOwners = pendingOwners ()
                      let _, independent = handle setup "UPDATE jobs SET p=6 WHERE id=20"
                      run second secondEnding (Affected 0UL) |> ignore
                      Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 4.0)) "the update finishes after both holders resolve"
                      Expect.isTrue (firstObserved && not (Set.isEmpty firstOwners)) "the first assignment waits on the first key"
                      let firstReleased = firstEnding = "COMMIT"
                      let secondAccepted = laterIncoming || secondEnding = "COMMIT"
                      let reachesSecond = firstReleased || ignored
                      Expect.equal (secondObserved && secondWait secondOwners) reachesSecond "only a continuing statement visits the second key"
                      Expect.equal independent (Affected 1UL) "a disjoint writer can finish during the wait"
                      let writer, actual = waiting.Result
                      let accepted = if firstReleased then 1UL else 0UL
                      let accepted = accepted + (if secondAccepted then 1UL else 0UL)
                      let expected =
                          if ignored || firstReleased && secondAccepted then Affected(accepted * (if upsert then 2UL else 1UL))
                          elif not firstReleased then Err(1062, "Duplicate entry '3' for key 'jobs.ux'")
                          else Err(1062, "Duplicate entry '4' for key 'jobs.ux'")
                      Expect.equal actual expected "affected rows and duplicate selection match MySQL"
                      let calls = if reachesSecond then "2" else "1"
                      run writer "SELECT @calls AS calls" (ResultSet([ "calls" ], [ [ Some calls ] ])) |> ignore
                      let keep = ignored || firstReleased && secondAccepted
                      let firstValues = if keep && firstReleased then [ Some "3"; Some "1" ] else [ Some "5"; Some "0" ]
                      let secondValues = if keep && secondAccepted then [ Some secondKey; Some "2" ] else [ Some "6"; Some "0" ]
                      run setup "SELECT u,p FROM jobs WHERE id>=50 ORDER BY id" (ResultSet([ "u"; "p" ], [ firstValues; secondValues ])) |> ignore

          testCase "a later invalid upsert candidate rolls back rows after evaluating earlier assignments"
          <| fun _ ->
              let run session sql expected =
                  let next, result = handle session sql
                  Expect.equal result expected sql
                  next
              let session = create 1 (Fsdb.Storage.create ())
              let session = run session "CREATE TABLE jobs(id INT PRIMARY KEY,u INT NOT NULL UNIQUE,p INT NOT NULL)" (Affected 0UL)
              let session = run session "INSERT INTO jobs VALUES(40,4,0)" (Affected 1UL)
              let session = run session "SET @calls=0" (Affected 0UL)
              let session =
                  run session
                      "INSERT INTO jobs VALUES(40,4,0),(50,5,NULL) ON DUPLICATE KEY UPDATE p=(@calls:=@calls+1)"
                      (Err(1048, "Column 'p' cannot be null"))
              run session "SELECT @calls AS calls" (ResultSet([ "calls" ], [ [ Some "1" ] ])) |> ignore
              run session "SELECT id,p FROM jobs ORDER BY id" (ResultSet([ "id"; "p" ], [ [ Some "40"; Some "0" ] ])) |> ignore

          testCase "an update rechecks a key released while evaluating its assignment"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let run session sql expected =
                  let next, result = handle session sql
                  Expect.equal result expected sql
                  next
              let setup = create 1 store
              let setup = run setup "CREATE TABLE jobs(id INT PRIMARY KEY,u INT NOT NULL,p INT,UNIQUE KEY ux(u))" (Affected 0UL)
              let setup = run setup "INSERT INTO jobs VALUES(30,3,0),(40,4,0)" (Affected 2UL)
              let gate = run setup "SELECT GET_LOCK('finish_assignment', 0) AS locked" (ResultSet([ "locked" ], [ [ Some "1" ] ]))
              let holder = run (create 2 store) "BEGIN" (Affected 0UL)
              let holder = run holder "DELETE FROM jobs WHERE id=30" (Affected 1UL)
              let waiting = Threading.Tasks.Task.Run(fun () ->
                  handle (create 3 store) "UPDATE jobs SET p=GET_LOCK('assignment_started', 0)+GET_LOCK('finish_assignment', 4),u=3 WHERE id=40")
              let observed () =
                  let result = handle gate "SELECT IS_USED_LOCK('assignment_started') AS owner" |> snd
                  result = ResultSet([ "owner" ], [ [ Some "3" ] ])
              let entered = Threading.SpinWait.SpinUntil((fun () -> observed () || waiting.IsCompleted), TimeSpan.FromSeconds 2.0)
              let assignmentRunning = entered && observed () && not waiting.IsCompleted
              run holder "COMMIT" (Affected 0UL) |> ignore
              run gate "SELECT RELEASE_LOCK('finish_assignment') AS released" (ResultSet([ "released" ], [ [ Some "1" ] ])) |> ignore
              Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "the update finishes after the assignment resumes"
              Expect.isTrue assignmentRunning "the holder commits after evaluation starts and before the key check"
              Expect.equal (snd waiting.Result) (Affected 1UL) "the secondary key is available after the delete"
              run setup "SELECT u,p FROM jobs WHERE id=40" (ResultSet([ "u"; "p" ], [ [ Some "3"; Some "2" ] ])) |> ignore

          testCase "an ignored update preserves a refreshed snapshot with cross-database foreign keys"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let run session sql expected =
                  let next, result = handle session sql
                  Expect.equal result expected sql
                  next
              let setup = create 1 store
              let setup = run setup "CREATE DATABASE linked" (Affected 1UL)
              let setup = run setup "CREATE TABLE jobs(id INT PRIMARY KEY,u INT NOT NULL,p INT,UNIQUE KEY ux(u))" (Affected 0UL)
              let setup = run setup "CREATE TABLE linked.children(id INT PRIMARY KEY,FOREIGN KEY(id) REFERENCES fsdb.jobs(id))" (Affected 0UL)
              let setup = run setup "INSERT INTO jobs VALUES(30,3,0),(50,5,0),(60,6,0)" (Affected 3UL)
              let holder = run (create 2 store) "BEGIN" (Affected 0UL)
              let holder = run holder "UPDATE jobs SET u=1 WHERE id=30" (Affected 1UL)
              let writer = run (create 3 store) "SET innodb_lock_wait_timeout=3" (Affected 0UL)
              let writer = run writer "SET @calls=0" (Affected 0UL)
              let waiting = Threading.Tasks.Task.Run(fun () ->
                  handle writer "UPDATE IGNORE jobs SET p=(@calls:=@calls+1),u=CASE id WHEN 50 THEN 3 ELSE u END WHERE id>=50 ORDER BY id")
              let entered, wasWaiting = observeLockWait store waiting 2.0
              run holder "COMMIT" (Affected 0UL) |> ignore
              Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 4.0)) "the update finishes after the holder commits"
              Expect.isTrue (entered && wasWaiting) "the first candidate waits for its secondary key"
              let writer, result = waiting.Result
              Expect.equal result (Affected 2UL) "the inner statement and transaction share the refreshed write view"
              run writer "SELECT @calls AS calls" (ResultSet([ "calls" ], [ [ Some "2" ] ])) |> ignore
              let rows = [ [ Some "1"; Some "0" ]; [ Some "3"; Some "1" ]; [ Some "6"; Some "2" ] ]
              run setup "SELECT u,p FROM jobs ORDER BY id" (ResultSet([ "u"; "p" ], rows)) |> ignore

          testCase "ordered secondary offset releases a record rewritten by a rolled-back update"
          <| fun _ ->
              for isolation, changes, retainsOffset in
                  [ "READ COMMITTED", [ "stamp=40" ], false
                    "READ COMMITTED", [ "payload=1" ], true
                    "READ COMMITTED", [ "stamp=40"; "stamp=10" ], true
                    "REPEATABLE READ", [ "stamp=40" ], true ] do
                  let store = Fsdb.Storage.create ()
                  let run session sql count =
                      let next, result = handle session sql
                      Expect.equal result (Affected count) sql
                      next
                  let owner = create 1 store
                  run owner "CREATE TABLE jobs(id INT PRIMARY KEY,k INT,stamp INT,payload INT,KEY ix(k,stamp,id),KEY by_payload(k,payload,id))" 0UL |> ignore
                  run owner "INSERT INTO jobs VALUES(10,7,10,0),(30,7,30,0)" 2UL |> ignore
                  let holder = run owner "BEGIN" 0UL
                  let holder = (holder, changes) ||> List.fold (fun current change -> run current $"UPDATE jobs SET {change} WHERE id=10" 1UL)
                  let reader = run (create 2 store) $"SET TRANSACTION ISOLATION LEVEL {isolation}" 0UL
                  let reader = run reader "SET innodb_lock_wait_timeout=5" 0UL
                  let reader = run reader "BEGIN" 0UL
                  let waiting = Threading.Tasks.Task.Run(fun () ->
                      handle reader "SELECT id FROM jobs FORCE INDEX(ix) WHERE k=7 ORDER BY stamp,id LIMIT 1 OFFSET 1 FOR UPDATE")
                  let _, wasWaiting = observeLockWait store waiting 3.0
                  run holder "ROLLBACK" 0UL |> ignore
                  Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "the read finishes after rollback"
                  let reader, result = waiting.Result
                  let probe id = handle (create 3 store) $"SELECT id FROM jobs WHERE id={id} FOR UPDATE NOWAIT" |> snd
                  let offsetRow, returnedRow = probe 10, probe 30
                  run reader "ROLLBACK" 0UL |> ignore
                  Expect.isTrue wasWaiting "the reader waited on the offset record"
                  Expect.equal result (ResultSet([ "id" ], [ [ Some "30" ] ])) "the read uses the restored index order"
                  TestSupport.Sql.expectError 3572 returnedRow "the returned row stays locked"
                  if retainsOffset then
                      TestSupport.Sql.expectError 3572 offsetRow "the skipped row stays locked"
                  else
                      Expect.equal offsetRow (ResultSet([ "id" ], [ [ Some "10" ] ])) "the restored offset record is unlocked"

          testCase "ordered secondary blocking read retains its visited prefix on timeout"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let run session sql count =
                  let next, result = handle session sql
                  Expect.equal result (Affected count) sql
                  next
              let owner = create 1 store
              run owner "CREATE TABLE jobs(id INT PRIMARY KEY,k INT,stamp INT,KEY ix(k,stamp,id))" 0UL |> ignore
              run owner "INSERT INTO jobs VALUES(10,7,10),(30,7,30)" 2UL |> ignore
              let holder = run owner "BEGIN" 0UL
              let holder = run holder "INSERT INTO jobs VALUES(20,7,20)" 1UL
              let reader = run (create 2 store) "SET innodb_lock_wait_timeout=1" 0UL
              let reader = run reader "BEGIN" 0UL
              let reader, result = handle reader "SELECT id FROM jobs FORCE INDEX(ix) WHERE k=7 ORDER BY stamp,id LIMIT 2 FOR UPDATE"
              run holder "ROLLBACK" 0UL |> ignore
              TestSupport.Sql.expectError 1205 result "the read times out waiting for the pending insert"
              let probe id = handle (create 3 store) $"SELECT id FROM jobs WHERE id={id} FOR UPDATE NOWAIT" |> snd
              TestSupport.Sql.expectError 3572 (probe 10) "the first visited row remains locked"
              Expect.equal (probe 30) (ResultSet([ "id" ], [ [ Some "30" ] ])) "the later record was not visited"
              run reader "ROLLBACK" 0UL |> ignore

          testCase "ordered secondary NOWAIT visits pending inserts before the limit"
          <| fun _ ->
              let run session sql expected =
                  let next, result = handle session sql
                  Expect.equal result expected sql
                  next

              for isolation, order, pending, first in
                  [ "READ COMMITTED", "ASC", 5, 10
                    "READ COMMITTED", "DESC", 40, 30
                    "REPEATABLE READ", "ASC", 5, 10
                    "REPEATABLE READ", "DESC", 40, 30 ] do
                  let store = Fsdb.Storage.create ()
                  let owner = create 1 store
                  run owner "CREATE TABLE jobs(id INT PRIMARY KEY,project_id INT NOT NULL,stamp INT NOT NULL,INDEX ix(project_id,stamp,id))" (Affected 0UL) |> ignore
                  run owner "INSERT INTO jobs VALUES (10,7,10),(30,7,30),(50,8,50)" (Affected 3UL) |> ignore
                  let holder = run owner "BEGIN" (Affected 0UL)
                  let holder = run holder $"INSERT INTO jobs VALUES (20,7,{pending})" (Affected 1UL)
                  let reader = run (create 2 store) $"SET SESSION TRANSACTION ISOLATION LEVEL {isolation}" (Affected 0UL)
                  let hint = if order = "ASC" then "FORCE INDEX(ix)" else ""
                  let query offset mode =
                      $"SELECT id FROM jobs {hint} WHERE project_id=7 ORDER BY stamp {order},id {order} LIMIT 1 OFFSET {offset} FOR UPDATE {mode}"
                  let reader = run reader "BEGIN" (Affected 0UL)
                  let reader, result = handle reader (query 0 "NOWAIT")
                  TestSupport.Sql.expectError 3572 result "the pending insert is the first record in index order"
                  run reader "ROLLBACK" (Affected 0UL) |> ignore
                  let reader = run reader "BEGIN" (Affected 0UL)
                  let reader = run reader (query 0 "SKIP LOCKED") (ResultSet([ "id" ], [ [ Some(string first) ] ]))
                  run reader "ROLLBACK" (Affected 0UL) |> ignore
                  run holder "ROLLBACK" (Affected 0UL) |> ignore

                  let holder = run owner "BEGIN" (Affected 0UL)
                  let holder = run holder "INSERT INTO jobs VALUES (20,7,20)" (Affected 1UL)
                  let other = if first = 10 then 30 else 10
                  let row id = ResultSet([ "id" ], [ [ Some(string id) ] ])
                  let observer = create 3 store
                  let probe id = handle observer $"SELECT id FROM jobs WHERE id={id} FOR UPDATE NOWAIT" |> snd
                  let reader = run reader "BEGIN" (Affected 0UL)
                  let reader = run reader (query 0 "NOWAIT") (row first)
                  TestSupport.Sql.expectError 3572 (probe first) "the selected record is locked"
                  Expect.equal (probe other) (row other) "the scan stops when the limit is filled"
                  run reader "ROLLBACK" (Affected 0UL) |> ignore

                  let reader = run reader "BEGIN" (Affected 0UL)
                  let reader, result = handle reader (query 1 "NOWAIT")
                  TestSupport.Sql.expectError 3572 result "the OFFSET advances the seek to the pending insert"
                  if isolation = "READ COMMITTED" then Expect.equal (probe first) (row first) "the offset row was released"
                  else TestSupport.Sql.expectError 3572 (probe first) "the offset row remains locked"
                  Expect.equal (probe other) (row other) "the scan did not reach the next record"
                  run reader "ROLLBACK" (Affected 0UL) |> ignore

                  let reader = run reader "BEGIN" (Affected 0UL)
                  let reader = run reader (query 1 "SKIP LOCKED") (row other)
                  run reader "ROLLBACK" (Affected 0UL) |> ignore
                  run holder "ROLLBACK" (Affected 0UL) |> ignore

          testCase "secondary locking reads visit pending keys in implicit suffix and leading-range order"
          <| fun _ ->
              for key, predicate, order, hint, rows in
                  [ "score", "score=20", "id", "FORCE INDEX(ix)", [ "3"; "4" ]
                    "score,id", "score=20", "id", "", [ "3"; "4" ]
                    "score", "score BETWEEN 10 AND 30", "score,id", "FORCE INDEX(ix)", [ "1"; "3" ]
                    "score,id", "score BETWEEN 10 AND 30", "score,id", "", [ "1"; "3" ] ] do
                  let store = Fsdb.Storage.create ()
                  let run session sql expected =
                      let next, result = handle session sql
                      Expect.equal result expected sql
                      next
                  let holder = create 1 store
                  run holder $"CREATE TABLE jobs(id INT PRIMARY KEY,score INT NOT NULL,KEY ix({key}))" (Affected 0UL) |> ignore
                  run holder "INSERT INTO jobs VALUES (4,20),(1,10),(3,20),(5,40)" (Affected 4UL) |> ignore
                  let holder = run holder "BEGIN" (Affected 0UL)
                  let holder = run holder "INSERT INTO jobs VALUES (2,20)" (Affected 1UL)
                  let reader = run (create 2 store) "SET SESSION innodb_lock_wait_timeout=1" (Affected 0UL)
                  let query = $"SELECT id FROM jobs {hint} WHERE {predicate} ORDER BY {order} LIMIT 2 FOR UPDATE"
                  let reader = run reader "BEGIN" (Affected 0UL)
                  let reader, nowait = handle reader (query + " NOWAIT")
                  TestSupport.Sql.expectError 3572 nowait query
                  let reader = run reader "ROLLBACK" (Affected 0UL)
                  let reader = run reader "BEGIN" (Affected 0UL)
                  let reader = run reader (query + " SKIP LOCKED") (ResultSet([ "id" ], rows |> List.map (Some >> List.singleton)))
                  let reader = run reader "ROLLBACK" (Affected 0UL)
                  let reader = run reader "BEGIN" (Affected 0UL)
                  let reader, blocked = handle reader query
                  TestSupport.Sql.expectError 1205 blocked query
                  run reader "ROLLBACK" (Affected 0UL) |> ignore
                  run holder "ROLLBACK" (Affected 0UL) |> ignore

          testCase "secondary filesort locks the matching range before applying offset and limit"
          <| fun _ ->
              for key, primary, order, hint, filesort in
                  [ "score,id", "tenant DESC,id DESC", "score DESC,id DESC,tenant ASC", "FORCE INDEX(ix)", true
                    "score,id", "tenant DESC,id DESC", "score DESC,id DESC,tenant ASC", "", true
                    "score,tenant", "tenant DESC,id DESC", "score ASC,tenant ASC,id DESC", "FORCE INDEX(ix)", true
                    "score,id", "tenant DESC,id DESC", "score DESC,id DESC", "FORCE INDEX(ix)", false
                    "score,id", "tenant,id", "score DESC,id DESC,tenant DESC", "FORCE INDEX(ix)", false ] do
                  let store = Fsdb.Storage.create ()
                  let run session sql expected =
                      let next, result = handle session sql
                      Expect.equal result expected sql
                      next
                  let owner = create 1 store
                  run owner $"CREATE TABLE jobs(tenant INT,id INT,score DECIMAL(6,2),PRIMARY KEY({primary}),KEY ix({key}))" (Affected 0UL)
                  |> ignore
                  run owner "INSERT INTO jobs VALUES(2,4,20.15),(1,1,10.50),(2,3,20.15),(3,6,30.50),(4,5,40.50)" (Affected 5UL)
                  |> ignore
                  let reader = run (create 2 store) "SET SESSION TRANSACTION ISOLATION LEVEL READ COMMITTED" (Affected 0UL)
                  let observer = create 3 store
                  let probe tenant id = handle observer $"SELECT id FROM jobs WHERE tenant={tenant} AND id={id} FOR UPDATE NOWAIT" |> snd
                  let query = $"SELECT tenant,id FROM jobs {hint} WHERE score>10.50 AND score<=30.50 ORDER BY {order} LIMIT 1 OFFSET 1 FOR UPDATE"
                  let selected = if key = "score,tenant" then "3" else "4"
                  let expected = ResultSet([ "tenant"; "id" ], [ [ Some "2"; Some selected ] ])
                  let reader = run reader "BEGIN" (Affected 0UL)
                  let reader = run reader (query + " NOWAIT") expected
                  if filesort then
                      TestSupport.Sql.expectError 3572 (probe 3 6) "the filesort still holds the offset or unreturned row"
                      TestSupport.Sql.expectError 3572 (probe 2 3) "the filesort holds every matching row"
                  else
                      Expect.equal (probe 3 6) (ResultSet([ "id" ], [ [ Some "6" ] ])) "the ordered cursor releases its offset row"
                      Expect.equal (probe 2 3) (ResultSet([ "id" ], [ [ Some "3" ] ])) "the ordered cursor stops at LIMIT"
                  Expect.equal (probe 4 5) (ResultSet([ "id" ], [ [ Some "5" ] ])) "the range excludes this row"
                  let reader = run reader "ROLLBACK" (Affected 0UL)
                  let holder = run owner "BEGIN" (Affected 0UL)
                  let holder = run holder "INSERT INTO jobs VALUES(2,2,20.15)" (Affected 1UL)
                  let reader = run reader "BEGIN" (Affected 0UL)
                  let reader, result = handle reader (query + " NOWAIT")
                  if filesort then TestSupport.Sql.expectError 3572 result "the filesort visits the pending row"
                  else Expect.equal result expected "the ordered cursor stops before the pending row"
                  let reader = run reader "ROLLBACK" (Affected 0UL)
                  let reader = run reader "BEGIN" (Affected 0UL)
                  let reader = run reader (query + " SKIP LOCKED") expected
                  run reader "ROLLBACK" (Affected 0UL) |> ignore
                  run holder "ROLLBACK" (Affected 0UL) |> ignore

          testCase "mixed secondary ranges distinguish exact BETWEEN from separate inequalities"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let run session sql expected =
                  let next, result = handle session sql
                  Expect.equal result expected sql
                  next
              let owner = create 1 store
              run owner "CREATE TABLE jobs(id INT PRIMARY KEY,grp INT,score INT,KEY ix(grp,score DESC,id))" (Affected 0UL)
              |> ignore
              run owner "INSERT INTO jobs VALUES(1,7,10),(3,7,20),(4,7,30),(5,8,40)" (Affected 4UL) |> ignore
              let holder = run owner "BEGIN" (Affected 0UL)
              let holder = run holder "INSERT INTO jobs VALUES(2,7,20)" (Affected 1UL)
              let reader = create 2 store

              for predicate, sorts in
                  [ "score BETWEEN 20 AND 20", false
                    "score BETWEEN 20.00 AND 20.0", false
                    "score BETWEEN 20 AND 20.0", true
                    "score>=20 AND score<=20", true ] do
                  let reader = run reader "BEGIN" (Affected 0UL)
                  let sql = $"SELECT id FROM jobs FORCE INDEX(ix) WHERE grp=7 AND {predicate} ORDER BY score ASC,id DESC LIMIT 1 FOR UPDATE NOWAIT"
                  let reader, result = handle reader sql
                  if sorts then TestSupport.Sql.expectError 3572 result sql
                  else Expect.equal result (ResultSet([ "id" ], [ [ Some "3" ] ])) sql
                  run reader "ROLLBACK" (Affected 0UL) |> ignore

              run holder "ROLLBACK" (Affected 0UL) |> ignore

          testCase "implicit secondary suffixes protect gaps around the visited primary key"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let run session sql expected =
                  let next, result = handle session sql
                  Expect.equal result expected sql
                  next
              let reader = create 1 store
              run reader "CREATE TABLE jobs(id INT PRIMARY KEY,score INT NOT NULL,KEY ix(score))" (Affected 0UL) |> ignore
              run reader "INSERT INTO jobs VALUES (4,20),(1,10),(3,20),(5,40)" (Affected 4UL) |> ignore
              let reader = run reader "BEGIN" (Affected 0UL)
              let reader =
                  run reader "SELECT id FROM jobs WHERE score=20 ORDER BY score,id LIMIT 1 FOR UPDATE"
                      (ResultSet([ "id" ], [ [ Some "3" ] ]))
              let writer = run (create 2 store) "SET SESSION innodb_lock_wait_timeout=1" (Affected 0UL)
              for sql in [ "INSERT INTO jobs VALUES(2,20)"; "UPDATE jobs SET id=2 WHERE id=4" ] do
                  TestSupport.Sql.expectError 1205 (handle writer sql |> snd) sql
              let writer = run writer "INSERT INTO jobs VALUES(7,20)" (Affected 1UL)
              let reader = run reader "ROLLBACK" (Affected 0UL)
              run reader "CREATE TABLE unique_jobs(id INT PRIMARY KEY,score INT NOT NULL,UNIQUE KEY ix(score))" (Affected 0UL) |> ignore
              run reader "INSERT INTO unique_jobs VALUES (1,10),(3,20),(5,30)" (Affected 3UL) |> ignore
              let reader = run reader "BEGIN" (Affected 0UL)
              let reader =
                  run reader "SELECT id FROM unique_jobs FORCE INDEX(ix) WHERE score=20 ORDER BY id LIMIT 2 FOR UPDATE"
                      (ResultSet([ "id" ], [ [ Some "3" ] ]))
              let writer = run writer "INSERT INTO unique_jobs VALUES(2,19)" (Affected 1UL)
              let reader = run reader "ROLLBACK" (Affected 0UL)
              let reader = run reader "BEGIN" (Affected 0UL)
              let reader =
                  run reader "SELECT id FROM unique_jobs FORCE INDEX(ix) WHERE score=25 ORDER BY id DESC LIMIT 2 FOR UPDATE"
                      (ResultSet([ "id" ], []))
              TestSupport.Sql.expectError 1205 (handle writer "INSERT INTO unique_jobs VALUES(4,25)" |> snd) "a missing unique equality protects its gap"
              run reader "ROLLBACK" (Affected 0UL) |> ignore

          testCase "ordered secondary NOWAIT reopens when a visited row disappears"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let owner = create 1 store
              let run sql expected = Expect.equal (handle owner sql |> snd) expected sql
              run "CREATE TABLE jobs(id INT PRIMARY KEY,project_id INT NOT NULL,stamp INT NOT NULL,INDEX ix(project_id,stamp,id))" (Affected 0UL)
              run "INSERT INTO jobs VALUES (10,7,10),(30,7,30)" (Affected 2UL)
              let _, initial = Fsdb.Storage.beginTransactionWithBase store
              run "DELETE FROM jobs WHERE id=10" (Affected 1UL)
              let _, refreshed = Fsdb.Storage.beginTransactionSnapshotWithBase store
              let latest = Fsdb.Storage.carryTransactionLocks initial refreshed
              let mutable refreshes = 0
              let refresh () =
                  refreshes <- refreshes + 1
                  if refreshes = 1 then initial else latest
              let terms: Fsdb.Storage.OrderedKeyTerm list =
                  [ "project_id"; "stamp"; "id" ]
                  |> List.map (fun name -> { OrderedColumnName = name; OrderedTransform = None; OrderedDirection = Asc })
              let db = Fsdb.Storage.defaultDatabase
              try
                  let selection =
                      Fsdb.Storage.tryLockOrderedSecondaryRead TimeSpan.Zero initial latest refresh db "jobs" "ix" terms [ VInt 7L ]
                          None None UpdateLock NoWait true 0 (Some 1)
                  let table = Fsdb.Storage.tableSnapshot latest db "jobs" |> Result.defaultWith (fun error -> failtestf "%A" error)
                  let remainingId, _ = table.RowsArray.Indexed |> Seq.exactlyOne
                  match selection with
                  | Some(_, rows, 0) -> Expect.equal rows (Set.singleton remainingId) "the reopened seek fills the limit"
                  | other -> failtestf "unexpected reopened selection %A" other
                  Expect.equal
                      (initial.TransactionLocks.Value.LockClaims |> Set.ofSeq)
                      (Set.singleton (Fsdb.Storage.ExclusiveRowLock(db, "jobs", remainingId)))
                      "the stale scan released its row claim"
              finally
                  Fsdb.Storage.releaseTransactionLocks initial

          testCase "ordered primary NOWAIT stops at LIMIT and keeps the visited prefix on conflict"
          <| fun _ ->
              let run session sql expected =
                  let next, result = handle session sql
                  Expect.equal result expected sql
                  next

              for isolation, direction, first, write, gap in
                  [ "REPEATABLE READ", "ASC", 20, "UPDATE gate SET n=9 WHERE id=30", 18
                    "REPEATABLE READ", "DESC", 40, "INSERT INTO gate VALUES (35,9)", 43
                    "READ COMMITTED", "ASC", 20, "INSERT INTO gate VALUES (25,9)", 18
                    "READ COMMITTED", "DESC", 40, "UPDATE gate SET n=9 WHERE id=30", 43 ] do
                  let store = Fsdb.Storage.create ()
                  let observer = run (create 1 store) "SET innodb_lock_wait_timeout=1" (Affected 0UL)
                  run observer "CREATE TABLE gate(id INT PRIMARY KEY,n INT)" (Affected 0UL) |> ignore
                  run observer "INSERT INTO gate VALUES (10,1),(20,2),(30,3),(40,4),(50,5)" (Affected 5UL) |> ignore
                  let holder = run (create 2 store) "BEGIN" (Affected 0UL)
                  let holder = run holder write (Affected 1UL)
                  let reader = run (create 3 store) $"SET SESSION TRANSACTION ISOLATION LEVEL {isolation}" (Affected 0UL)
                  let query limit = $"SELECT id FROM gate WHERE id BETWEEN 15 AND 45 ORDER BY id {direction} LIMIT {limit} FOR UPDATE NOWAIT"
                  let transaction = run reader "BEGIN" (Affected 0UL)
                  let transaction = run transaction (query 1) (ResultSet([ "id" ], [ [ Some(string first) ] ]))
                  run transaction "ROLLBACK" (Affected 0UL) |> ignore
                  let transaction = run reader "BEGIN" (Affected 0UL)
                  let transaction, failed = handle transaction (query 2)
                  TestSupport.Sql.expectError 3572 failed "the cursor encounters the conflict before filling the limit"
                  run holder "ROLLBACK" (Affected 0UL) |> ignore
                  let prefix = handle observer $"SELECT id FROM gate WHERE id={first} FOR UPDATE NOWAIT" |> snd
                  let neighbor = handle observer $"INSERT INTO gate VALUES ({gap},0)" |> snd
                  run transaction "ROLLBACK" (Affected 0UL) |> ignore
                  TestSupport.Sql.expectError 3572 prefix "the failed statement retains its first record lock"
                  if isolation = "REPEATABLE READ" then TestSupport.Sql.expectError 1205 neighbor "the visited gap is retained"
                  else Expect.equal neighbor (Affected 1UL) "READ COMMITTED leaves the neighboring gap open"

          testCase "ordered decimal and binary primary reads lock only the visited range"
          <| fun _ ->
              for columnType, bounds, keys, gap, expected in
                  [ "DECIMAL(23,5)",
                    ("9007199254740993.00015", "9007199254740993.00045"),
                    ("9007199254740993.00010", "9007199254740993.00020", "9007199254740993.00030",
                     "9007199254740993.00040", "9007199254740993.00050"), "9007199254740993.00033",
                    [ "9007199254740993.00020"; "9007199254740993.00040" ]
                    "VARBINARY(4)", ("X'15'", "X'45'"), ("X'10'", "X'20'", "X'30'", "X'40'", "X'50'"),
                    "X'33'", [ " "; "@" ] ] do
                  let lower, upper = bounds
                  let first, admitted, blocked, next, later = keys
                  let store = Fsdb.Storage.create ()
                  let run session sql expected =
                      let next, actual = handle session sql
                      Expect.equal actual expected sql
                      next
                  let owner = create 1 store
                  let observer = run (create 2 store) "SET innodb_lock_wait_timeout=1" (Affected 0UL)
                  let reader = create 3 store
                  run owner $"CREATE TABLE gate(id {columnType} PRIMARY KEY,n INT)" (Affected 0UL) |> ignore
                  let rows = [ first; admitted; blocked; next; later ] |> List.map (fun id -> $"({id},0)") |> String.concat ","
                  run owner $"INSERT INTO gate VALUES {rows}" (Affected 5UL) |> ignore
                  let holder = run owner "BEGIN" (Affected 0UL)
                  let holder = run holder $"UPDATE gate SET n=1 WHERE id={blocked}" (Affected 1UL)
                  let query limit mode = $"SELECT id FROM gate WHERE id BETWEEN {lower} AND {upper} ORDER BY id LIMIT {limit} FOR UPDATE {mode}"
                  let transaction = run reader "BEGIN" (Affected 0UL)
                  let transaction = run transaction (query 1 "NOWAIT") (ResultSet([ "id" ], [ [ Some expected.Head ] ]))
                  run transaction "ROLLBACK" (Affected 0UL) |> ignore

                  let transaction = run reader "BEGIN" (Affected 0UL)
                  let transaction, conflict = handle transaction (query 2 "NOWAIT")
                  TestSupport.Sql.expectError 3572 conflict "the next matching record is locked"
                  TestSupport.Sql.expectError 3572
                      (handle observer $"SELECT id FROM gate WHERE id={admitted} FOR UPDATE NOWAIT" |> snd)
                      "the failed NOWAIT keeps the first record lock"
                  run transaction "ROLLBACK" (Affected 0UL) |> ignore

                  let transaction = run reader "BEGIN" (Affected 0UL)
                  let selected = expected |> List.map (fun id -> [ Some id ])
                  let transaction = run transaction (query 2 "SKIP LOCKED") (ResultSet([ "id" ], selected))
                  run observer $"UPDATE gate SET n=2 WHERE id={later}" (Affected 1UL) |> ignore
                  TestSupport.Sql.expectError 1205 (handle observer $"INSERT INTO gate VALUES ({gap},3)" |> snd)
                      "the skipped scan still protects the gap before the next admitted record"
                  run transaction "ROLLBACK" (Affected 0UL) |> ignore
                  run holder "ROLLBACK" (Affected 0UL) |> ignore

          testCase "collated primary ranges seek equivalent spellings and retain only visited locks"
          <| fun _ ->
              for columnType, spelling, bound in
                  [ "VARCHAR(12) COLLATE utf8mb4_0900_ai_ci", "é20", "E20"
                    "CHAR(12) COLLATE utf8mb4_unicode_ci", "b20", "b20 "
                    "VARCHAR(12) COLLATE utf8mb4_bin", "b20", "b20 " ] do
                  let store = Fsdb.Storage.create ()
                  let run session sql expected =
                      let next, actual = handle session sql
                      Expect.equal actual expected sql
                      next
                  let owner = create 1 store
                  let observer = run (create 2 store) "SET innodb_lock_wait_timeout=1" (Affected 0UL)
                  let reader = create 3 store
                  run owner $"CREATE TABLE gate(id {columnType} PRIMARY KEY,n INT)" (Affected 0UL) |> ignore
                  run owner $"INSERT INTO gate VALUES ('a10',0),('{spelling}',0),('g30',0),('k40',0),('z50',0)" (Affected 5UL) |> ignore
                  let holder = run owner "BEGIN" (Affected 0UL)
                  let holder = run holder "UPDATE gate SET n=1 WHERE id='g30'" (Affected 1UL)
                  let query comparison limit mode =
                      $"SELECT id FROM gate FORCE INDEX (PRIMARY) WHERE id {comparison} '{bound}' AND id <= 'k40' ORDER BY id LIMIT {limit} FOR UPDATE {mode}"
                  let first = $"SELECT id FROM gate WHERE id='{spelling}' FOR UPDATE NOWAIT"
                  let transaction = run reader "BEGIN" (Affected 0UL)
                  let transaction = run transaction (query ">=" 1 "NOWAIT") (ResultSet([ "id" ], [ [ Some spelling ] ]))
                  run transaction "ROLLBACK" (Affected 0UL) |> ignore

                  let transaction = run reader "BEGIN" (Affected 0UL)
                  let transaction, conflict = handle transaction (query ">=" 2 "NOWAIT")
                  TestSupport.Sql.expectError 3572 conflict "the next matching record is locked"
                  TestSupport.Sql.expectError 3572 (handle observer first |> snd) "NOWAIT retains the first lock"
                  run transaction "ROLLBACK" (Affected 0UL) |> ignore

                  let transaction = run reader "BEGIN" (Affected 0UL)
                  let transaction = run transaction (query ">" 1 "SKIP LOCKED") (ResultSet([ "id" ], [ [ Some "k40" ] ]))
                  run observer first (ResultSet([ "id" ], [ [ Some spelling ] ])) |> ignore
                  run observer "UPDATE gate SET n=2 WHERE id='z50'" (Affected 1UL) |> ignore
                  TestSupport.Sql.expectError 1205 (handle observer "INSERT INTO gate VALUES ('j33',0)" |> snd)
                      "the admitted record protects its preceding gap"
                  run transaction "ROLLBACK" (Affected 0UL) |> ignore
                  run holder "ROLLBACK" (Affected 0UL) |> ignore

          testCase "equivalent text inequalities retain range boundary locks"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let run session sql expected =
                  let next, actual = handle session sql
                  Expect.equal actual expected sql
                  next
              let owner = create 1 store
              let observer = run (create 2 store) "SET innodb_lock_wait_timeout=1" (Affected 0UL)
              run owner "CREATE TABLE gate(id VARCHAR(12) COLLATE utf8mb4_0900_ai_ci PRIMARY KEY)" (Affected 0UL) |> ignore
              run owner "INSERT INTO gate VALUES ('a10'),('é20'),('k40')" (Affected 3UL) |> ignore
              let target = ResultSet([ "id" ], [ [ Some "é20" ] ])
              let predecessor = "SELECT id FROM gate WHERE id='a10' FOR UPDATE NOWAIT"
              let insert = "INSERT INTO gate VALUES ('g30')"

              let reader = run owner "BEGIN" (Affected 0UL)
              let reader = run reader "SELECT id FROM gate WHERE id >= 'E20' AND id <= 'é20' ORDER BY id DESC LIMIT 2 FOR UPDATE" target
              TestSupport.Sql.expectError 3572 (handle observer predecessor |> snd) "the reverse scan visits the preceding record"
              run reader "ROLLBACK" (Affected 0UL) |> ignore

              let reader = run owner "BEGIN" (Affected 0UL)
              let reader = run reader "SELECT id FROM gate WHERE id >= 'E20' AND id <= 'é20' ORDER BY id LIMIT 2 FOR UPDATE" target
              run observer predecessor (ResultSet([ "id" ], [ [ Some "a10" ] ])) |> ignore
              TestSupport.Sql.expectError 1205 (handle observer insert |> snd) "the exhausted forward scan protects its successor gap"
              run reader "ROLLBACK" (Affected 0UL) |> ignore

              let reader = run owner "BEGIN" (Affected 0UL)
              let reader = run reader "SELECT id FROM gate WHERE id BETWEEN 'E20' AND 'é20' ORDER BY id DESC LIMIT 2 FOR UPDATE" target
              run observer predecessor (ResultSet([ "id" ], [ [ Some "a10" ] ])) |> ignore
              run observer insert (Affected 1UL) |> ignore
              run reader "ROLLBACK" (Affected 0UL) |> ignore

              let reader = run owner "BEGIN" (Affected 0UL)
              let reader =
                  run reader "SELECT id FROM gate WHERE id BETWEEN 'E20' AND 'g30' ORDER BY id LIMIT 3 FOR UPDATE SKIP LOCKED"
                      (ResultSet([ "id" ], [ [ Some "é20" ]; [ Some "g30" ] ]))
              run observer "INSERT INTO gate VALUES ('b15')" (Affected 1UL) |> ignore
              run observer "INSERT INTO gate VALUES ('h35')" (Affected 1UL) |> ignore
              run reader "ROLLBACK" (Affected 0UL) |> ignore

              let reader = run owner "BEGIN" (Affected 0UL)
              let reader = run reader "SELECT id FROM gate WHERE id >= 'h35' AND id <= 'k40' ORDER BY id LIMIT 3 FOR UPDATE"
                                (ResultSet([ "id" ], [ [ Some "h35" ]; [ Some "k40" ] ]))
              TestSupport.Sql.expectError 1205 (handle observer "INSERT INTO gate VALUES ('z99')" |> snd)
                  "an exhausted scan protects the end of the index"
              run reader "ROLLBACK" (Affected 0UL) |> ignore

          testCase "primary range filesort retains cursor locks and applies OFFSET to sorted rows"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let run session sql expected =
                  let next, actual = handle session sql
                  Expect.equal actual expected sql
                  next
              let owner = create 1 store
              let observer = create 2 store
              let reader = create 3 store
              run owner "CREATE TABLE gate(tenant VARBINARY(2),id DECIMAL(8,3),n INT,PRIMARY KEY(tenant ASC,id DESC))" (Affected 0UL) |> ignore
              run owner "INSERT INTO gate VALUES (X'21',1.125,0),(X'21',2.125,0),(X'21',3.125,0),(X'21',4.125,0),(X'21',5.125,0)" (Affected 5UL) |> ignore
              let holder = run owner "BEGIN" (Affected 0UL)
              let holder = run holder "UPDATE gate SET n=1 WHERE tenant=X'21' AND id=3.125" (Affected 1UL)
              let query = "SELECT id FROM gate FORCE INDEX (PRIMARY) WHERE tenant=X'21' AND id BETWEEN 1.500 AND 4.500 ORDER BY id ASC LIMIT 1"
              let transaction = run reader "BEGIN" (Affected 0UL)
              let transaction, conflict = handle transaction (query + " FOR UPDATE NOWAIT")
              TestSupport.Sql.expectError 3572 conflict "filesort first visits the descending index range"
              TestSupport.Sql.expectError 3572
                  (handle observer "SELECT id FROM gate WHERE tenant=X'21' AND id=4.125 FOR UPDATE NOWAIT" |> snd)
                  "the failed cursor retains the first row visited in index order"
              run transaction "ROLLBACK" (Affected 0UL) |> ignore
              let transaction = run reader "BEGIN" (Affected 0UL)
              let transaction = run transaction (query + " OFFSET 1 FOR UPDATE SKIP LOCKED")
                                    (ResultSet([ "id" ], [ [ Some "4.125" ] ]))
              run observer "UPDATE gate SET n=2 WHERE tenant=X'21' AND id=5.125" (Affected 1UL) |> ignore
              run transaction "ROLLBACK" (Affected 0UL) |> ignore
              run holder "ROLLBACK" (Affected 0UL) |> ignore

          testCase "a blocking read committed OFFSET keeps the record it waited for"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let run session sql expected =
                  let next, actual = handle session sql
                  Expect.equal actual expected sql
                  next
              let owner = create 1 store
              let observer = create 2 store
              run owner "CREATE TABLE gate(id DECIMAL(8,3) PRIMARY KEY,n INT)" (Affected 0UL) |> ignore
              run owner "INSERT INTO gate VALUES(1.125,0),(2.125,0),(3.125,0)" (Affected 3UL) |> ignore
              let holder = run owner "BEGIN" (Affected 0UL)
              let holder = run holder "UPDATE gate SET n=1 WHERE id=1.125" (Affected 1UL)
              let reader = run (create 3 store) "SET SESSION TRANSACTION ISOLATION LEVEL READ COMMITTED" (Affected 0UL)
              let reader = run reader "BEGIN" (Affected 0UL)
              use started = new Threading.ManualResetEventSlim(false)
              let waiting = Threading.Tasks.Task.Run(fun () ->
                  started.Set()
                  handle reader "SELECT id FROM gate WHERE id BETWEEN 1.000 AND 3.999 ORDER BY id LIMIT 1 OFFSET 1 FOR UPDATE")
              Expect.isTrue (started.Wait(TimeSpan.FromSeconds 5.0)) "the reader starts"
              let completedEarly = waiting.Wait(TimeSpan.FromMilliseconds 100.0)
              run holder "COMMIT" (Affected 0UL) |> ignore
              Expect.isFalse completedEarly "the reader waits for the skipped record"
              Expect.isTrue (waiting.Wait(TimeSpan.FromSeconds 5.0)) "the reader resumes after COMMIT"
              let reader, result = waiting.Result
              Expect.equal result (ResultSet([ "id" ], [ [ Some "2.125" ] ])) "only the second row is returned"
              TestSupport.Sql.expectError 3572 (handle observer "SELECT id FROM gate WHERE id=1.125 FOR UPDATE NOWAIT" |> snd)
                  "the reader retains the record it waited for"
              run observer "UPDATE gate SET n=1 WHERE id=3.125" (Affected 1UL) |> ignore
              run reader "ROLLBACK" (Affected 0UL) |> ignore

          testCase "ordered NOWAIT at READ COMMITTED checks OFFSET rows and releases them"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let writer = create 1 store
              for sql in [ "CREATE TABLE gate(id INT PRIMARY KEY,n INT)"; "INSERT INTO gate VALUES (10,1),(20,2),(30,3)" ] do
                  TestSupport.Sql.expectOk (handle writer sql |> snd) sql
              let reader, _ = handle (create 2 store) "SET SESSION TRANSACTION ISOLATION LEVEL READ COMMITTED"
              let reader, _ = handle reader "BEGIN"
              let query = "SELECT id FROM gate WHERE id BETWEEN 5 AND 35 ORDER BY id LIMIT 1 OFFSET 1 FOR SHARE NOWAIT"
              let reader, result = handle reader query
              Expect.equal result (ResultSet([ "id" ], [ [ Some "20" ] ])) "the offset row is not returned"
              let probe key = handle writer $"SELECT id FROM gate WHERE id={key} FOR UPDATE NOWAIT" |> snd
              Expect.equal (probe 10) (ResultSet([ "id" ], [ [ Some "10" ] ])) "the offset row is released"
              TestSupport.Sql.expectError 3572 (probe 20) "the returned row stays locked"
              TestSupport.Sql.expectOk (handle reader "ROLLBACK" |> snd) "release the returned row"
              let holder, _ = handle writer "BEGIN"
              let holder, _ = handle holder "UPDATE gate SET n=10 WHERE id=10"
              let reader, _ = handle reader "BEGIN"
              let reader, failed = handle reader query
              TestSupport.Sql.expectError 3572 failed "a conflict at the offset row is still visible"
              TestSupport.Sql.expectOk (handle holder "ROLLBACK" |> snd) "release the offset row"
              TestSupport.Sql.expectOk (handle reader "ROLLBACK" |> snd) "end the reader"
              let holder, _ = handle writer "BEGIN"
              let holder, _ = handle holder "UPDATE gate SET n=30 WHERE id=30"
              let reader, _ = handle reader "BEGIN"
              let reader, failed = handle reader "SELECT id FROM gate WHERE id BETWEEN 5 AND 25 ORDER BY id LIMIT 3 FOR UPDATE NOWAIT"
              TestSupport.Sql.expectError 3572 failed "the exhausted forward scan checks the first rejected record"
              TestSupport.Sql.expectOk (handle holder "ROLLBACK" |> snd) "release the first rejected record"
              Expect.equal (probe 30) (ResultSet([ "id" ], [ [ Some "30" ] ])) "the failed read did not retain the rejected record"
              TestSupport.Sql.expectError 3572 (probe 20) "the failed read keeps the matching records"
              TestSupport.Sql.expectOk (handle reader "ROLLBACK" |> snd) "end the reader"

          testCase "ordered primary SKIP LOCKED stops after enough unlocked rows and protects visited gaps"
          <| fun _ ->
              let run session sql expected =
                  let next, result = handle session sql
                  Expect.equal result expected sql
                  next
              for isolation, direction, filter, blockedKeys, first, later, openGap, visitedGap in
                  [ "REPEATABLE READ", "ASC", "WHERE id BETWEEN 15 AND 45 ", [ 20 ], 30, 40, 18, 25
                    "REPEATABLE READ", "DESC", "WHERE id BETWEEN 15 AND 45 ", [ 40 ], 30, 20, 35, 25
                    "READ COMMITTED", "ASC", "", [ 10; 20 ], 30, 40, 18, 25 ] do
                  let store = Fsdb.Storage.create ()
                  let observer = run (create 1 store) "SET innodb_lock_wait_timeout=1" (Affected 0UL)
                  run observer "CREATE TABLE gate(id INT PRIMARY KEY,n INT)" (Affected 0UL) |> ignore
                  run observer "INSERT INTO gate VALUES (10,1),(20,2),(30,3),(40,4),(50,5)" (Affected 5UL) |> ignore
                  let holder = run (create 2 store) "BEGIN" (Affected 0UL)
                  let holder =
                      blockedKeys |> List.fold (fun state key ->
                          run state $"UPDATE gate SET n=12 WHERE id={key}" (Affected 1UL)) holder
                  let reader = run (create 3 store) $"SET SESSION TRANSACTION ISOLATION LEVEL {isolation}" (Affected 0UL)
                  let reader = run reader "BEGIN" (Affected 0UL)
                  let reader = run reader $"SELECT id FROM gate {filter}ORDER BY id {direction} LIMIT 1 FOR UPDATE SKIP LOCKED"
                                   (ResultSet([ "id" ], [ [ Some(string first) ] ]))
                  run holder "ROLLBACK" (Affected 0UL) |> ignore
                  let insert key = handle observer $"INSERT INTO gate VALUES ({key},0)" |> snd
                  let trailing = handle observer $"UPDATE gate SET n=15 WHERE id={later}" |> snd
                  let openResult = insert openGap
                  let visitedResult = insert visitedGap
                  run reader "ROLLBACK" (Affected 0UL) |> ignore
                  Expect.equal trailing (Affected 1UL) "rows beyond the limit stay unlocked"
                  Expect.equal openResult (Affected 1UL) "the gap before the skipped record stays open"
                  if isolation = "REPEATABLE READ" then TestSupport.Sql.expectError 1205 visitedResult "the visited record protects its gap"
                  else Expect.equal visitedResult (Affected 1UL) "READ COMMITTED leaves gaps open"

          testCase "reverse primary SKIP LOCKED protects the gap before a rejected prefix without locking its row"
          <| fun _ ->
              let store = Fsdb.Storage.create ()
              let observer, _ = handle (create 1 store) "SET innodb_lock_wait_timeout=1"
              for sql in
                  [ "CREATE TABLE gate(a INT,b INT,n INT,PRIMARY KEY(a,b))"
                    "INSERT INTO gate VALUES (1,10,1),(1,20,2),(3,10,3)" ] do
                  TestSupport.Sql.expectOk (handle observer sql |> snd) sql
              let reader, _ = handle (create 2 store) "START TRANSACTION"
              let reader, result = handle reader "SELECT b FROM gate WHERE a=2 ORDER BY b DESC LIMIT 1 FOR UPDATE SKIP LOCKED"
              Expect.equal result (ResultSet([ "b" ], [])) "the requested prefix is empty"
              let predecessor = handle observer "SELECT n FROM gate WHERE a=1 AND b=20 FOR UPDATE NOWAIT" |> snd
              let gap = handle observer "INSERT INTO gate VALUES (1,15,4)" |> snd
              TestSupport.Sql.expectOk (handle reader "ROLLBACK" |> snd) "release the read gaps"
              Expect.equal predecessor (ResultSet([ "n" ], [ [ Some "2" ] ])) "the rejected row stays available"
              TestSupport.Sql.expectError 1205 gap "the gap before the rejected row is protected"

          testCase "zero-row locking reads validate SQL without claiming rows"
          <| fun _ ->
              let run session sql expected =
                  let next, result = handle session sql
                  Expect.equal result expected sql
                  next
              let store = Fsdb.Storage.create ()
              let admin = create 1 store
              run admin "CREATE TABLE gate(id INT PRIMARY KEY,n INT)" (Affected 0UL) |> ignore
              run admin "INSERT INTO gate VALUES (1,1),(2,2)" (Affected 2UL) |> ignore
              let holder = run (create 2 store) "START TRANSACTION" (Affected 0UL)
              let holder = run holder "UPDATE gate SET n=20 WHERE id=2" (Affected 1UL)
              let reader = run (create 3 store) "START TRANSACTION" (Affected 0UL)
              let empty = ResultSet([ "id" ], [])
              let reader =
                  [ "SELECT id FROM gate LIMIT 0 FOR UPDATE NOWAIT"
                    "SELECT id FROM gate WHERE id=2 LIMIT 0 OFFSET 0 FOR SHARE NOWAIT"
                    "SELECT a.id FROM gate a JOIN gate b ON a.id=b.id LIMIT 0 FOR UPDATE OF a NOWAIT"
                    "SELECT id FROM (SELECT id FROM gate FOR UPDATE NOWAIT) d LIMIT 0"
                    "WITH c AS (SELECT id FROM gate FOR UPDATE NOWAIT) SELECT id FROM c LIMIT 0"
                    "(SELECT id FROM gate FOR UPDATE NOWAIT) UNION ALL (SELECT id FROM gate) LIMIT 0" ]
                  |> List.fold (fun session sql -> run session sql empty) reader
              let reader, wrongTarget = handle reader "SELECT id FROM gate LIMIT 0 FOR UPDATE OF absent NOWAIT"
              let reader, wrongColumn = handle reader "SELECT absent FROM gate LIMIT 0 FOR UPDATE NOWAIT"
              run holder "ROLLBACK" (Affected 0UL) |> ignore
              let probe = "SELECT id FROM gate WHERE id=1 FOR UPDATE NOWAIT"
              let available = handle admin probe |> snd
              run reader "ROLLBACK" (Affected 0UL) |> ignore
              TestSupport.Sql.expectError 3568 wrongTarget "validate the locking target"
              TestSupport.Sql.expectError 1054 wrongColumn "validate the projection"
              Expect.equal available (ResultSet([ "id" ], [ [ Some "1" ] ])) "rows remain available" ]
