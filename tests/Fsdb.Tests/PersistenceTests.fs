module Fsdb.Tests.PersistenceTests

open System
open System.IO
open Expecto
open Fsdb.Ast
open Fsdb.Value
open Fsdb.Temporal
open Fsdb.Storage
open Fsdb.Persistence
open Fsdb.Binary
open Fsdb.Executor
open Fsdb.QueryHandler

/// A fresh scratch directory keeps each test's `wal.bin` and `snapshot.fsdb` isolated.
let private tempDataDir () =
    TestSupport.directory "persistence"

let private usersColumns =
    [ { Name = "id"
        Type = TInt false
        NumericDisplay = None
        Nullable = false
        Default = None
        AutoIncrement = true
        PrimaryKey = true
        Unique = false
        Generated = None
        Comment = ""
        Collation = None
        Charset = None
        ExpressionCollation = None
        Srid = None
        OnUpdateCurrentTimestamp = false }
      { Name = "name"
        Type = TVarchar 255
        NumericDisplay = None
        Nullable = false
        Default = None
        AutoIncrement = false
        PrimaryKey = false
        Unique = false
        Generated = None
        Comment = ""
        Collation = None
        Charset = None
        ExpressionCollation = None
        Srid = None
        OnUpdateCurrentTimestamp = false }
      { Name = "note"
        Type = TText
        NumericDisplay = None
        Nullable = true
        Default = None
        AutoIncrement = false
        PrimaryKey = false
        Unique = false
        Generated = None
        Comment = ""
        Collation = None
        Charset = None
        ExpressionCollation = None
        Srid = None
        OnUpdateCurrentTimestamp = false } ]

/// No PK/AUTO_INCREMENT/UNIQUE at all — unlike `usersColumns`, a row
/// replayed twice inserts twice instead of the second copy silently dying
/// on a uniqueness violation, so a duplicate-replay bug shows up as a
/// row-count difference.
let private tagColumns =
    [ { Name = "tag"
        Type = TVarchar 64
        NumericDisplay = None
        Nullable = false
        Default = None
        AutoIncrement = false
        PrimaryKey = false
        Unique = false
        Generated = None
        Comment = ""
        Collation = None
        Charset = None
        ExpressionCollation = None
        Srid = None
        OnUpdateCurrentTimestamp = false } ]

let private walPath dir = Path.Combine(dir, "wal.bin")
let private snapshotPath dir = Path.Combine(dir, "snapshot.fsdb")

/// Waits until a background rotation has replaced the previous WAL segment.
let private awaitRotation dir =
    let deadline = DateTime.UtcNow.AddSeconds 20.0
    let inProgress () =
        [ "wal.previous.bin"; "snapshot.fsdb.next" ] |> List.exists (fun name -> File.Exists(Path.Combine(dir, name)))

    while inProgress () && DateTime.UtcNow < deadline do
        System.Threading.Thread.Sleep 5

    Expect.isFalse (inProgress ()) "the rotation finished"

let private mkCol (name: string) (typ: ColumnType) : ColumnDef =
    { Name = name
      Type = typ
      NumericDisplay = None
      Nullable = true
      Default = None
      AutoIncrement = false
      PrimaryKey = false
      Unique = false
      Generated = None
      Comment = ""
      Collation = None
      Charset = None
      ExpressionCollation = None
      Srid = None
      OnUpdateCurrentTimestamp = false }

let private writeLegacyColumn (w: Writer) (name: string) =
    w.WriteLenEncString name
    w.WriteByte 0x04uy
    w.WriteByte 0uy
    w.WriteByte 1uy
    w.WriteByte 0uy
    w.WriteByte 0uy
    w.WriteByte 0uy
    w.WriteByte 0uy
    w.WriteByte 0uy
    w.WriteByte 0uy
    w.WriteByte 0uy
    w.WriteByte 0uy

let private writeLegacyTable (w: Writer) (name: string) =
    w.WriteLenEncString name
    w.WriteLenEncString name
    w.WriteInt32LE 1
    writeLegacyColumn w "id"
    w.WriteInt32LE 0
    w.WriteInt32LE 0
    w.WriteByte 0uy
    w.WriteByte 0uy
    w.WriteInt64LE 0L
    w.WriteInt64LE 1L
    w.WriteInt32LE 0

let private legacySnapshot (table: string) =
    let payload = Writer()
    payload.WriteInt32LE 1
    payload.WriteLenEncString defaultDatabase
    payload.WriteInt32LE 1
    writeLegacyTable payload table
    let payload = payload.ToArray()
    let snapshot = Writer()
    snapshot.WriteBytes [| 0x46uy; 0x53uy; 0x4Euy; 0x31uy |]
    snapshot.WriteBytes payload
    snapshot.WriteInt64LE(int64 payload.Length)
    snapshot.WriteUInt32LE(crc32 payload)
    snapshot.ToArray()

let private taggedIndexSnapshot (database: string) =
    let payload = Writer()
    payload.WriteInt32LE 1
    payload.WriteLenEncString database
    payload.WriteInt32LE 0
    payload.WriteInt32LE 0
    let payload = payload.ToArray()
    let snapshot = Writer()
    snapshot.WriteBytes [| 0x46uy; 0x53uy; 0x4Euy; 0x41uy |]
    snapshot.WriteBytes payload
    snapshot.WriteInt64LE(int64 payload.Length)
    snapshot.WriteUInt32LE(crc32 payload)
    snapshot.ToArray()

let private columnCommentSnapshot (table: string) (comment: string) =
    let payload = Writer()
    payload.WriteInt32LE 1
    payload.WriteLenEncString defaultDatabase
    payload.WriteInt32LE 1
    payload.WriteLenEncString table
    payload.WriteLenEncString table
    payload.WriteInt32LE 1
    writeLegacyColumn payload "id"
    payload.WriteLenEncString comment
    payload.WriteInt32LE 0
    payload.WriteInt32LE 0
    payload.WriteByte 0uy
    payload.WriteByte 0uy
    payload.WriteInt64LE 0L
    payload.WriteInt64LE 1L
    payload.WriteInt32LE 0
    let payload = payload.ToArray()
    let snapshot = Writer()
    snapshot.WriteBytes [| 0x46uy; 0x53uy; 0x4Euy; 0x32uy |]
    snapshot.WriteBytes payload
    snapshot.WriteInt64LE(int64 payload.Length)
    snapshot.WriteUInt32LE(crc32 payload)
    snapshot.ToArray()

let private fsn1ColumnCommentSnapshot (table: string) (comment: string) =
    let bytes = columnCommentSnapshot table comment
    bytes.[3] <- byte '1'
    bytes

let private legacyCreateTableWalRecord (table: string) =
    let payload = Writer()
    payload.WriteByte 0x04uy
    payload.WriteLenEncString defaultDatabase
    payload.WriteByte 0x03uy
    payload.WriteLenEncString table
    payload.WriteInt32LE 1
    writeLegacyColumn payload "id"
    payload.WriteInt32LE 0
    payload.WriteInt32LE 0
    payload.WriteByte 0uy
    payload.WriteByte 0uy
    payload.WriteByte 0uy
    payload.WriteByte 0uy
    let payload = payload.ToArray()
    let record = Writer()
    record.WriteInt32LE payload.Length
    record.WriteUInt32LE(crc32 payload)
    record.WriteBytes payload
    record.ToArray()

let private legacyXaPreparedWalRecord () =
    let payload = Writer()
    payload.WriteByte 0x0Fuy
    payload.WriteUInt32LE 7u
    payload.WriteInt32LE 3
    payload.WriteBytes [| byte 'o'; byte 'l'; byte 'd' |]
    payload.WriteInt32LE 0
    payload.WriteByte 0uy
    payload.WriteInt32LE 0
    let payload = payload.ToArray()
    let record = Writer()
    record.WriteInt32LE payload.Length
    record.WriteUInt32LE(crc32 payload)
    record.WriteBytes payload
    record.ToArray()

let private v3CreateTableWalRecord (table: string) (tableComment: string option) =
    let payload = Writer()
    payload.WriteByte 0x0Auy
    payload.WriteLenEncString defaultDatabase
    payload.WriteByte 0x03uy
    payload.WriteLenEncString table
    payload.WriteInt32LE 1
    writeLegacyColumn payload "id"
    payload.WriteLenEncString "v3 column"
    payload.WriteInt32LE 0
    payload.WriteInt32LE 0
    payload.WriteByte 0uy
    payload.WriteByte 0uy
    payload.WriteByte 0uy
    payload.WriteByte 0uy
    tableComment |> Option.iter (fun comment -> payload.WriteByte 1uy; payload.WriteLenEncString comment)
    payload.WriteInt64LE 0L
    let payload = payload.ToArray()
    let record = Writer()
    record.WriteInt32LE payload.Length
    record.WriteUInt32LE(crc32 payload)
    record.WriteBytes payload
    record.ToArray()

let private legacyAlterIndexesWalRecord (table: string) (column: string) (addColumn: bool) =
    let payload = Writer()
    payload.WriteByte 0x14uy
    payload.WriteLenEncString defaultDatabase
    payload.WriteByte 0x05uy
    payload.WriteLenEncString table
    payload.WriteInt32LE(if addColumn then 3 else 2)

    if addColumn then
        payload.WriteByte 0x01uy
        writeLegacyColumn payload column
        payload.WriteLenEncString ""
        payload.WriteByte 0uy
        payload.WriteByte 0x01uy

    payload.WriteByte 0x07uy
    payload.WriteLenEncString "ix_literal"
    payload.WriteInt32LE 1
    payload.WriteLenEncString column
    payload.WriteByte 0uy
    payload.WriteByte 0uy
    payload.WriteByte 0x0Buy
    payload.WriteInt32LE 1
    payload.WriteLenEncString column
    payload.WriteInt64LE 0L
    let payload = payload.ToArray()
    let record = Writer()
    record.WriteInt32LE payload.Length
    record.WriteUInt32LE(crc32 payload)
    record.WriteBytes payload
    record.ToArray()

let private rowsOf (store: Store) (dbName: string) (table: string) : Value[] list =
    match scan store dbName table with
    | Ok(_, rows) -> List.ofSeq rows
    | Error e -> failtestf "scan failed: %A" e

let tests =
    testList
        "persistence"
        [ testCase "ANALYZE TABLE estimates survive WAL and snapshot recovery"
          <| fun _ ->
              for checkpoint in [ false; true ] do
                  TestSupport.withDirectory "table-statistics" (fun directory ->
                      let store = load directory
                      attach directory store
                      let mutable session = Fsdb.Session.create 1 store
                      let run sql =
                          let next, result = handle session sql
                          session <- next
                          TestSupport.Sql.expectOk result sql
                          result
                      for sql in
                          [ "CREATE TABLE statistics_recovery(id INT PRIMARY KEY,category INT,KEY k_category(category))"
                            "CREATE TABLE first_read_recovery(id INT PRIMARY KEY)"
                            "INSERT INTO first_read_recovery VALUES(1),(2)"
                            "INSERT INTO statistics_recovery VALUES(1,1),(2,1),(3,2)"
                            "SELECT TABLE_ROWS FROM information_schema.TABLES WHERE TABLE_SCHEMA='fsdb' AND TABLE_NAME='first_read_recovery'"
                            "INSERT INTO first_read_recovery VALUES(3)"
                            "ANALYZE TABLE statistics_recovery"
                            "DELETE FROM statistics_recovery WHERE id=3" ] do
                          run sql |> ignore
                      if checkpoint then snapshotNow directory store
                      let recovered = load directory
                      let table = recovered.Catalog.[defaultDatabase].["statistics_recovery"]
                      Expect.equal (table.Statistics |> Option.map _.RowEstimate) (Some 3) "analyzed estimate survives recovery"
                      Expect.equal (table.Statistics |> Option.bind (fun statistics -> Map.tryFind "k_category" statistics.IndexCardinality)) (Some [ 2 ]) "index cardinality survives recovery"
                      Expect.equal table.RowsArray.Count 2 "live rows survive recovery"
                      let firstRead = recovered.Catalog.[defaultDatabase].["first_read_recovery"]
                      Expect.equal (firstRead.Statistics |> Option.map _.RowEstimate) (Some 2) "first-read estimate survives recovery"
                      Expect.equal firstRead.RowsArray.Count 3 "later row write survives recovery"
                      session <- Fsdb.Session.create 2 recovered
                      let query =
                          "SELECT TABLE_ROWS FROM information_schema.TABLES WHERE TABLE_SCHEMA='fsdb' AND TABLE_NAME='statistics_recovery'"
                      match run query with
                      | ResultSet(_, [ [ Some "3" ] ]) -> ()
                      | result -> failtestf "expected cached count after recovery, got %A" result
                      run "SET SESSION information_schema_stats_expiry=0" |> ignore
                      match run query with
                      | ResultSet(_, [ [ Some "2" ] ]) -> ()
                      | result -> failtestf "expected live count after recovery, got %A" result)

          testCase "database character defaults survive WAL recovery and checkpoints"
          <| fun _ ->
              for checkpoint in [ false; true ] do
                  TestSupport.withDirectory "database-character-defaults" (fun directory ->
                      let store = load directory
                      attach directory store
                      let run store sql =
                          let _, result = handle (Fsdb.Session.create 1 store) sql
                          TestSupport.Sql.expectOk result sql
                          result
                      for sql in
                          [ "CREATE DATABASE writing COLLATE utf8mb4_unicode_ci"
                            "CREATE TABLE writing.original(v VARCHAR(12))"
                            "ALTER DATABASE writing CHARSET latin1"
                            "CREATE DATABASE discarded CHARSET latin1"
                            "DROP DATABASE discarded"
                            "CREATE DATABASE discarded" ] do
                          run store sql |> ignore

                      if checkpoint then snapshotNow directory store
                      let recovered = load directory
                      run recovered "CREATE TABLE writing.after_recovery(v VARCHAR(12))" |> ignore
                      let original = recovered.Catalog.["writing"].["original"].Columns.Head
                      let created = recovered.Catalog.["writing"].["after_recovery"].Columns.Head
                      Expect.equal original.Collation (Some "utf8mb4_unicode_ci") "old tables keep their collation"
                      Expect.equal created.Collation (Some "latin1_swedish_ci") "new tables inherit the recovered setting"

                      let sql = "SELECT DEFAULT_COLLATION_NAME FROM INFORMATION_SCHEMA.SCHEMATA WHERE SCHEMA_NAME='discarded'"
                      Expect.equal (run recovered sql) (ResultSet([ "DEFAULT_COLLATION_NAME" ], [ [ Some "utf8mb4_0900_ai_ci" ] ]))
                          "recreated schemas do not keep old defaults")

          testCase "renamed foreign-key columns retain enforcement across schemas and recovery"
          <| fun _ ->
              for checkpoint in [ false; true ] do
                  let directory = tempDataDir()
                  let store = load directory
                  attach directory store
                  let mutable session = Fsdb.Session.create 1 store
                  let run sql =
                      let next, result = handle session sql
                      session <- next
                      result
                  for sql in
                      [ "CREATE TABLE parent(n INT PRIMARY KEY)"
                        "CREATE TABLE child(a INT,CONSTRAINT fk FOREIGN KEY(a) REFERENCES parent(n))"
                        "CREATE DATABASE related"
                        "CREATE TABLE related.other_child(a INT,CONSTRAINT ext FOREIGN KEY(a) REFERENCES fsdb.parent(n))"
                        "INSERT INTO parent VALUES(1)"
                        "INSERT INTO child VALUES(1)"
                        "INSERT INTO related.other_child VALUES(1)" ] do
                      Expect.isNone (run sql |> errorInfo) sql
                  if checkpoint then snapshotNow directory store
                  let recovered = load directory
                  attach directory recovered
                  session <- Fsdb.Session.create 2 recovered
                  for sql in [ "ALTER TABLE parent RENAME COLUMN n TO id"; "ALTER TABLE child RENAME COLUMN a TO parent_id" ] do
                      Expect.isNone (run sql |> errorInfo) sql
                  let verify (store: Store) =
                      session <- Fsdb.Session.create 3 store
                      let foreignKey = store.Catalog.[defaultDatabase].["child"].ForeignKeys.Head
                      Expect.equal foreignKey.Columns [ "parent_id" ] "child column is retargeted"
                      Expect.equal foreignKey.RefColumns [ "id" ] "parent column is retargeted"
                      Expect.equal store.Catalog.["related"].["other_child"].ForeignKeys.Head.RefColumns [ "id" ] "cross-schema reference is retargeted"
                      for sql in [ "INSERT INTO child VALUES(2)"; "INSERT INTO related.other_child VALUES(2)" ] do
                          Expect.equal (run sql |> errorInfo |> Option.map _.Code) (Some 1452) sql
                      Expect.equal (run "UPDATE parent SET id=2 WHERE id=1" |> errorInfo |> Option.map _.Code) (Some 1451) "parent remains protected"
                  verify recovered
                  verify (load directory)
                  snapshotNow directory recovered
                  verify (load directory)

          testCase "out-of-domain ENUM cascade ordinals survive WAL and snapshots"
          <| fun _ ->
              for checkpoint in [ false; true ] do
                  let directory = tempDataDir ()
                  let store = load directory
                  attach directory store
                  let mutable session = Fsdb.Session.create 1 store
                  let run sql =
                      let next, result = handle session sql
                      session <- next
                      result
                  for sql in
                      [ "CREATE TABLE enum_parent(x SET('a','b') PRIMARY KEY)"
                        "CREATE TABLE enum_child(x ENUM('x','y'),CONSTRAINT fk FOREIGN KEY(x) REFERENCES enum_parent(x) ON UPDATE CASCADE ON DELETE CASCADE)"
                        "INSERT INTO enum_parent VALUES('a')"
                        "INSERT INTO enum_child VALUES('x')"
                        "UPDATE enum_parent SET x='a,b' WHERE x='a'" ] do
                      Expect.isNone (run sql |> errorInfo) sql
                  if checkpoint then snapshotNow directory store
                  let recovered = load directory
                  Expect.equal (rowsOf recovered defaultDatabase "enum_child") [ [| VEnumOrdinal 3UL |] ] "encoded ordinal survives reload"
                  attach directory recovered
                  session <- Fsdb.Session.create 2 recovered
                  Expect.isNone (run "DELETE FROM enum_parent WHERE x='a,b'" |> errorInfo) "recovered FK still cascades"
                  Expect.equal (rowsOf recovered defaultDatabase "enum_child") [] "recovered child is deleted"

          testCase "foreign-key rename collisions and names survive recovery"
          <| fun _ ->
              for checkpoint in [ false; true ] do
                  let directory = tempDataDir()
                  let store = load directory
                  attach directory store
                  let mutable session = Fsdb.Session.create 1 store
                  let run sql =
                      let next, result = handle session sql
                      session <- next
                      result
                  for sql in
                      [ "CREATE TABLE parent(n INT PRIMARY KEY)"
                        "CREATE TABLE child(a INT,FOREIGN KEY(a) REFERENCES parent(n))"
                        "CREATE TABLE other(a INT,CONSTRAINT renamed_ibfk_1 FOREIGN KEY(a) REFERENCES parent(n))" ] do
                      Expect.isNone (run sql |> errorInfo) sql
                  if checkpoint then snapshotNow directory store
                  let recovered = load directory
                  attach directory recovered
                  session <- Fsdb.Session.create 2 recovered
                  Expect.equal
                      (run "RENAME TABLE parent TO parent_new,child TO renamed" |> errorInfo |> Option.map _.Code)
                      (Some 1826) "failed batch is rejected after recovery"
                  let unchanged = (load directory).Catalog.[defaultDatabase]
                  Expect.isTrue (unchanged.ContainsKey "parent" && unchanged.ContainsKey "child") "failed batch leaves original names on disk"
                  Expect.isFalse (unchanged.ContainsKey "parent_new" || unchanged.ContainsKey "renamed") "failed batch is not journaled"
                  Expect.isNone (run "ALTER TABLE child RENAME TO valid" |> errorInfo) "noncolliding rename succeeds"
                  let verify (store: Store) =
                      let database = store.Catalog.[defaultDatabase]
                      Expect.isFalse (database.ContainsKey "child") "old table name is gone"
                      Expect.equal (database.["valid"].ForeignKeys |> List.map _.Name) [ "valid_ibfk_1" ] "renamed constraint survives"
                  verify recovered
                  verify (load directory)
                  snapshotNow directory recovered
                  verify (load directory)

          testCase "generated index provenance survives WAL and snapshots"
          <| fun _ ->
              for checkpoint in [ false; true ] do
                  let directory = tempDataDir()
                  let store = load directory
                  attach directory store
                  let mutable session = Fsdb.Session.create 1 store
                  let execute sql =
                      let next, result = handle session sql
                      session <- next
                      Expect.isNone (errorInfo result) sql
                  for sql in
                      [ "CREATE TABLE parent(n INT PRIMARY KEY)"
                        "CREATE TABLE child(a INT,b INT,CONSTRAINT fk FOREIGN KEY(a) REFERENCES parent(n))"
                        "CREATE TABLE explicit_child(a INT,b INT,KEY fk(a),CONSTRAINT explicit_fk FOREIGN KEY(a) REFERENCES parent(n))"
                        "CREATE TABLE renamed_child LIKE child"
                        "ALTER TABLE renamed_child RENAME INDEX fk TO renamed"
                        "CREATE TABLE copied_child LIKE child"
                        "CREATE TABLE same_name LIKE child" ] do execute sql
                  if checkpoint then snapshotNow directory store
                  let recovered = load directory
                  attach directory recovered
                  session <- Fsdb.Session.create 2 recovered
                  for table in [ "child"; "explicit_child"; "renamed_child"; "copied_child" ] do
                      execute ("ALTER TABLE " + table + " ADD INDEX replacement(a,b)")
                  execute "ALTER TABLE same_name ADD INDEX fk(a,b)"
                  let verify (store: Store) =
                      let indexes table = store.Catalog.[defaultDatabase].[table].Indexes |> List.map _.Name
                      Expect.equal (indexes "same_name") [ "fk" ] "same-name replacement is journaled once"
                      Expect.equal store.Catalog.[defaultDatabase].["same_name"].Indexes.Head.Columns [ "a"; "b" ] "replacement definition survives"
                      Expect.equal (indexes "child") [ "replacement" ] "generated index is replaced"
                      Expect.equal (indexes "copied_child") [ "replacement" ] "LIKE preserves origin"
                      Expect.equal (indexes "explicit_child") [ "fk"; "replacement" ] "explicit index is retained"
                      Expect.equal (indexes "renamed_child") [ "renamed"; "replacement" ] "renamed index is retained"
                  verify recovered
                  verify (load directory)
                  snapshotNow directory recovered
                  verify (load directory)

          testCase "index provenance defaults conservatively for format 22 recovery"
          <| fun _ ->
              let snapshot = Convert.FromBase64String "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BARyb290BAElBBlBTExPV19OT05FWElTVEVOVF9ERUZJTkVSBAFZAwAAAAQAAAAEBHJvb3QEASUEHFNFTlNJVElWRV9WQVJJQUJMRVNfT0JTRVJWRVIEAVkEAAAABAAAAAQEcm9vdAQBJQQbQVVUSEVOVElDQVRJT05fUE9MSUNZX0FETUlOBAFZBQAAAAQAAAAEBHJvb3QEASUEGEdST1VQX1JFUExJQ0FUSU9OX1NUUkVBTQQBWQYAAAAEAAAABARyb290BAElBBBGTFVTSF9QUklWSUxFR0VTBAFZBwAAAAQAAAAEBHJvb3QEASUEF1BBU1NXT1JETEVTU19VU0VSX0FETUlOBAFZCAAAAAQAAAAEBHJvb3QEASUEDEZMVVNIX1RBQkxFUwQBWQkAAAAEAAAABARyb290BAElBBVGTFVTSF9PUFRJTUlaRVJfQ09TVFMEAVkKAAAABAAAAAQEcm9vdAQBJQQUT1BUSU1JWkVfTE9DQUxfVEFCTEUEAVkLAAAABAAAAAQEcm9vdAQBJQQWSU5OT0RCX1JFRE9fTE9HX0VOQUJMRQQBWQwAAAAEAAAABARyb290BAElBBpBUFBMSUNBVElPTl9QQVNTV09SRF9BRE1JTgQBWQ0AAAAEAAAABARyb290BAElBBNSRVBMSUNBVElPTl9BUFBMSUVSBAFZDgAAAAQAAAAEBHJvb3QEASUEF1NFU1NJT05fVkFSSUFCTEVTX0FETUlOBAFZDwAAAAQAAAAEBHJvb3QEASUEE1RFTEVNRVRSWV9MT0dfQURNSU4EAVkQAAAABAAAAAQEcm9vdAQBJQQLQVVESVRfQURNSU4EAVkRAAAABAAAAAQEcm9vdAQBJQQWVEFCTEVfRU5DUllQVElPTl9BRE1JTgQBWRIAAAAEAAAABARyb290BAElBBhTRVJWSUNFX0NPTk5FQ1RJT05fQURNSU4EAVkTAAAABAAAAAQEcm9vdAQBJQQURkxVU0hfVVNFUl9SRVNPVVJDRVMEAVkUAAAABAAAAAQEcm9vdAQBJQQXUkVQTElDQVRJT05fU0xBVkVfQURNSU4EAVkVAAAABAAAAAQEcm9vdAQBJQQLQ0xPTkVfQURNSU4EAVkWAAAABAAAAAQEcm9vdAQBJQQQQ09OTkVDVElPTl9BRE1JTgQBWRcAAAAEAAAABARyb290BAElBAtTWVNURU1fVVNFUgQBWRgAAAAEAAAABARyb290BAElBBRFTkNSWVBUSU9OX0tFWV9BRE1JTgQBWRkAAAAEAAAABARyb290BAElBBRSRVNPVVJDRV9HUk9VUF9BRE1JTgQBWRoAAAAEAAAABARyb290BAElBAxTSE9XX1JPVVRJTkUEAVkbAAAABAAAAAQEcm9vdAQBJQQQWEFfUkVDT1ZFUl9BRE1JTgQBWRwAAAAEAAAABARyb290BAElBA9TRVRfQU5ZX0RFRklORVIEAVkdAAAABAAAAAQEcm9vdAQBJQQKUk9MRV9BRE1JTgQBWR4AAAAEAAAABARyb290BAElBBpQRVJTSVNUX1JPX1ZBUklBQkxFU19BRE1JTgQBWR8AAAAEAAAABARyb290BAElBAxCSU5MT0dfQURNSU4EAVkgAAAABAAAAAQEcm9vdAQBJQQXQklOTE9HX0VOQ1JZUFRJT05fQURNSU4EAVkhAAAABAAAAAQEcm9vdAQBJQQMQkFDS1VQX0FETUlOBAFZIgAAAAQAAAAEBHJvb3QEASUEF0dST1VQX1JFUExJQ0FUSU9OX0FETUlOBAFZIwAAAAQAAAAEBHJvb3QEASUEFFRSQU5TQUNUSU9OX0dUSURfVEFHBAFZJAAAAAQAAAAEBHJvb3QEASUEE1JFU09VUkNFX0dST1VQX1VTRVIEAVklAAAABAAAAAQEcm9vdAQBJQQWU1lTVEVNX1ZBUklBQkxFU19BRE1JTgQBWSYAAAAEAAAABARyb290BAElBAxGTFVTSF9TVEFUVVMEAVknAAAABAAAAAQEcm9vdAQBJQQXSU5OT0RCX1JFRE9fTE9HX0FSQ0hJVkUEAVkNZ3RpZF9leGVjdXRlZA1ndGlkX2V4ZWN1dGVkBAAAAAtzb3VyY2VfdXVpZAYkAAAAAAAAAQAAAAAAAAAOaW50ZXJ2YWxfc3RhcnQFAAAAAAEAAAAAAAAADGludGVydmFsX2VuZAUAAAAAAAAAAAAAAAAIZ3RpZF90YWcGIAAAAAAAAAEAAAAAAAAAAAAAAAAAAAAAAAAA1PQmN+kl3wgBAAAAAAAAAAAAAAAAAAAADWhlbHBfY2F0ZWdvcnkNaGVscF9jYXRlZ29yeQQAAAAQaGVscF9jYXRlZ29yeV9pZAIBAAAAAQAAAAAAAAAEbmFtZQZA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cmVwbGljYXRpb25fYXN5bmNocm9ub3VzX2Nvbm5lY3Rpb25fZmFpbG92ZXJfbWFuYWdlZAQAAAAMQ2hhbm5lbF9uYW1lBkAAAAAAAAABAAAAAAAAAAxNYW5hZ2VkX25hbWUGQAAAAAABAQQAAAEAAAAAAAAADE1hbmFnZWRfdHlwZQZAAAAAAAEBBAAAAAAAAAAAAAANQ29uZmlndXJhdGlvbhwBAAAAAAAAAAAAAAAAAAAAAAAAAAAAAKxiJzfpJd8IAQAAAAAAAAAAAAAAAAAAACdyZXBsaWNhdGlvbl9ncm91cF9jb25maWd1cmF0aW9uX3ZlcnNpb24ncmVwbGljYXRpb25fZ3JvdXBfY29uZmlndXJhdGlvbl92ZXJzaW9uAgAAAARuYW1lBv8AAAAAAAABAAAAAAAAAAd2ZXJzaW9uBQEAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAPxiJzfpJd8IAQAAAAAAAAABAAAAAQAAAAAAAAACAAAABCByZXBsaWNhdGlvbl9ncm91cF9tZW1iZXJfYWN0aW9ucwkBAAAAAAAAACByZXBsaWNhdGlvbl9ncm91cF9tZW1iZXJfYWN0aW9ucyByZXBsaWNhdGlvbl9ncm91cF9tZW1iZXJfYWN0aW9ucwYAAAAEbmFtZQb/AAAAAAAAAQAAAAAAAAAFZXZlbnQGQAAAAAAAAAEAAAAAAAAAB2VuYWJsZWQeAAAAAAAAAAAAAAAEdHlwZQZAAAAAAAAAAAAAAAAAAAAIcHJpb3JpdHkBAQAAAAAAAAAAAAAADmVycm9yX2hhbmRsaW5nBkAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAH5jJzfpJd8IAQAAAAAAAAACAAAAAgAAAAAAAAAGAAAABChteXNxbF9kaXNhYmxlX3N1cGVyX3JlYWRfb25seV9pZl9wcmltYXJ5BBZBRlRFUl9QUklNQVJZX0VMRUNUSU9OAQEAAAAAAAAABAhJTlRFUk5BTAkBAAAAAAAAAAQGSUdOT1JFAQAAAAYAAAAEKG15c3FsX3N0YXJ0X2ZhaWxvdmVyX2NoYW5uZWxzX2lmX3ByaW1hcnkEFkFGVEVSX1BSSU1BUllfRUxFQ1RJT04BAQAAAAAAAAAECElOVEVSTkFMCQoAAAAAAAAABAhDUklUSUNBTApyb2xlX2VkZ2Vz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AAAAAAAAEXNsYXZlX21hc3Rlcl9pbmZvEXNsYXZlX21hc3Rlcl9pbmZvIQAAAA9OdW1iZXJfb2ZfbGluZXMEAQAAAAAAAAAAAAAAD01hc3Rlcl9sb2dfbmFtZQkAAAAAAAAAAAAAAA5NYXN0ZXJfbG9nX3BvcwUBAAAAAAAAAAAAAAAESG9zdAf/AAAAAQAAAAAAAAAAAAAJVXNlcl9uYW1lCQEAAAAAAAAAAAAADVVzZXJfcGFzc3dvcmQJAQAAAAAAAAAAAAAEUG9ydAQBAAAAAAAAAAAAAAANQ29ubmVjdF9yZXRyeQQBAAAAAAAAAAAAAAALRW5hYmxlZF9zc2weAAAAAAAAAAAAAAAGU3NsX2NhCQEAAAAAAAAAAAAAClNzbF9jYXBhdGgJAQAAAAAAAAAAAAAIU3NsX2NlcnQJAQAAAAAAAAAAAAAKU3NsX2NpcGhlcgkBAAAAAAAAAAAAAAdTc2xfa2V5CQEAAAAAAAAAAAAAFlNzbF92ZXJpZnlfc2VydmVyX2NlcnQeAAAAAAAAAAAAAAAJSGVhcnRiZWF0FgAAAAAAAAAAAAAABEJpbmQJAQAAAAAAAAAAAAASSWdub3JlZF9zZXJ2ZXJfaWRzCQEAAAAAAAAAAAAABFV1aWQJAQAAAAAAAAAAAAALUmV0cnlfY291bnQFAQAAAAAAAAAAAAAAB1NzbF9jcmwJAQAAAAAAAAAAAAALU3NsX2NybHBhdGgJAQAAAAAAAAAAAAAVRW5hYmxlZF9hdXRvX3Bvc2l0aW9uHgAAAAAAAAAAAAAADENoYW5uZWxfbmFtZQdAAAAAAAAAAQAAAAAAAAALVGxzX3ZlcnNpb24JAQAAAAAAAAAAAAAPUHVibGljX2tleV9wYXRoCQEAAAAAAAAAAAAADkdldF9wdWJsaWNfa2V5HgAAAAAAAAAAAAAAEU5ldHdvcmtfbmFtZXNwYWNlCQEAAAAAAAAAAAAAHE1hc3Rlcl9jb21wcmVzc2lvbl9hbGdvcml0aG0HQAAAAAAAAAAAAAAAAAAAHU1hc3Rlcl96c3RkX2NvbXByZXNzaW9uX2xldmVsBAEAAAAAAAAAAAAAABBUbHNfY2lwaGVyc3VpdGVzCQEAAAAAAAAAAAAAH1NvdXJjZV9jb25uZWN0aW9uX2F1dG9fZmFpbG92ZXIeAAEBAQAAAAAAAAAAAAAAAAAAAAAACUd0aWRfb25seR4AAQEBAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAADyZyc36SXfCAEAAAAAAAAAAAAAAAAAAAAUc2xhdmVfcmVsYXlfbG9nX2luZm8Uc2xhdmVfcmVsYXlfbG9nX2luZm8PAAAAD051bWJlcl9vZl9saW5lcwQBAAAAAAAAAAAAAAAOUmVsYXlfbG9nX25hbWUJAQAAAAAAAAAAAAANUmVsYXlfbG9nX3BvcwUBAQAAAAAAAAAAAAAPTWFzdGVyX2xvZ19uYW1lCQEAAAAAAAAAAAAADk1hc3Rlcl9sb2dfcG9zBQEBAAAAAAAAAAAAAAlTcWxfZGVsYXkEAAEAAAAAAAAAAAAAEU51bWJlcl9vZl93b3JrZXJzBAEBAAAAAAAAAAAAAAJJZAQBAQAAAAAAAAAAAAAMQ2hhbm5lbF9uYW1lB0AAAAAAAAABAAAAAAAAABlQcml2aWxlZ2VfY2hlY2tzX3VzZXJuYW1lByAAAAABAAAAAAAAAAAAABlQcml2aWxlZ2VfY2hlY2tzX2hvc3RuYW1lB/8AAAABAAAAAAAAAAAAABJSZXF1aXJlX3Jvd19mb3JtYXQeAAAAAAAAAAAAAAAfUmVxdWlyZV90YWJsZV9wcmltYXJ5X2tleV9jaGVjaxIEAAAABlNUUkVBTQJPTgNPRkYIR0VORVJBVEUAAQEEBlNUUkVBTQAAAAAAAAAAACtBc3NpZ25fZ3RpZHNfdG9fYW5vbnltb3VzX3RyYW5zYWN0aW9uc190eXBlEgMAAAADT0ZGBUxPQ0FMBFVVSUQAAQEEA09GRgAAAAAAAAAAACxBc3NpZ25fZ3RpZHNfdG9fYW5vbnltb3VzX3RyYW5zYWN0aW9uc192YWx1ZQkBAAAAAAAAAAAAAAAAAAAAAAAAAAAAACRoJzfpJd8IAQAAAAAAAAAAAAAAAAAAABFzbGF2ZV93b3JrZXJfaW5mbxFzbGF2ZV93b3JrZXJfaW5mbw0AAAACSWQEAQAAAAEAAAAAAAAADlJlbGF5X2xvZ19uYW1lCQAAAAAAAAAAAAAADVJlbGF5X2xvZ19wb3MFAQAAAAAAAAAAAAAAD01hc3Rlcl9sb2dfbmFtZQkAAAAAAAAAAAAAAA5NYXN0ZXJfbG9nX3BvcwUBAAAAAAAAAAAAAAAZQ2hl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"
              let wal = Convert.FromBase64String "UgAAAIDsVk4FAQAAACgEZnNkYgMNbGVnYWN5X29yaWdpbgEAAAABYQQAAQAAAAAAAAAAAAABAAAAAmZrAQAAAAQATjphAAEAAAAAAAAAAAAAANwAWTfpJd8I"
              for snapshotBytes, walBytes in [ snapshot, [||]; [||], wal ] do
                  let directory = tempDataDir()
                  if snapshotBytes.Length > 0 then File.WriteAllBytes(snapshotPath directory, snapshotBytes)
                  if walBytes.Length > 0 then File.WriteAllBytes(walPath directory, walBytes)
                  let recovered = load directory
                  let index = recovered.Catalog.[defaultDatabase].["legacy_origin"].Indexes |> List.exactlyOne
                  Expect.isFalse index.GeneratedForForeignKey "older formats do not prove generated origin"
                  let session = Fsdb.Session.create 1 recovered
                  let _, result = handle session "ALTER TABLE legacy_origin ADD INDEX replacement(a)"
                  Expect.isNone (errorInfo result) "legacy ALTER succeeds"
                  Expect.equal recovered.Catalog.[defaultDatabase].["legacy_origin"].Indexes.Length 2 "unknown origin is retained"

          testCase "durability selects OS-supported flush and shutdown paths"
          <| fun _ ->
              Expect.equal (durableFlushMethod true) ManagedFlush "Windows uses the managed durable flush"
              Expect.equal (durableFlushMethod false) PosixFsync "Unix uses plain fsync"

              Expect.equal
                  (shutdownSignals true)
                  [ Runtime.InteropServices.PosixSignal.SIGINT ]
                  "Windows registers only its supported console signal"

              Expect.equal
                  (shutdownSignals false)
                  [ Runtime.InteropServices.PosixSignal.SIGTERM; Runtime.InteropServices.PosixSignal.SIGINT ]
                  "Unix registers termination and interrupt signals"

          testList
              "group commit queue"
              [ testCase "a continuously replenished queue drains without growing the leader stack"
                <| fun _ ->
                    let count = 256
                    let mutable enqueueNext = fun (_: int) -> ()
                    let mutable firstDepth = 0
                    let mutable lastDepth = 0
                    let batches = ResizeArray<int>()

                    let queue =
                        Fsdb.GroupCommit.Queue<int>(
                            2,
                            (fun batch ->
                                let value = List.exactlyOne batch
                                batches.Add value

                                if value = 0 then
                                    firstDepth <- Diagnostics.StackTrace().FrameCount
                                elif value = count - 1 then
                                    lastDepth <- Diagnostics.StackTrace().FrameCount

                                if value + 1 < count then
                                    enqueueNext (value + 1)),
                            ignore
                        )

                    enqueueNext <- fun value -> queue.Enqueue value |> ignore
                    queue.Enqueue 0 ()

                    Expect.sequenceEqual batches [ 0 .. count - 1 ] "every replenished batch drains in order"
                    Expect.isTrue (lastDepth - firstDepth < 12) "the leader uses bounded stack depth"

                testCase "writes arriving during a flush share the next batch"
                <| fun _ ->
                    let batches = ResizeArray<int list>()
                    use flushStarted = new Threading.ManualResetEventSlim()
                    use releaseFlush = new Threading.ManualResetEventSlim()

                    let queue =
                        Fsdb.GroupCommit.Queue<int>(
                            8,
                            (fun batch ->
                                batches.Add batch

                                if batches.Count = 1 then
                                    flushStarted.Set()
                                    releaseFlush.Wait()),
                            ignore
                        )

                    let first = queue.Enqueue 1
                    let firstTask = Threading.Tasks.Task.Run first
                    Expect.isTrue (flushStarted.Wait(TimeSpan.FromSeconds 5.)) "the first flush starts"

                    let second = queue.Enqueue 2
                    let third = queue.Enqueue 3
                    let secondTask = Threading.Tasks.Task.Run second
                    let thirdTask = Threading.Tasks.Task.Run third
                    releaseFlush.Set()
                    Threading.Tasks.Task.WaitAll [| firstTask; secondTask; thirdTask |]

                    Expect.sequenceEqual batches [ [ 1 ]; [ 2; 3 ] ] "followers share one ordered flush"

                testCase "checkpoints split adjacent write batches without reordering"
                <| fun _ ->
                    let operations = ResizeArray<string>()

                    let queue =
                        Fsdb.GroupCommit.Queue<int>(
                            8,
                            (fun batch -> operations.Add(sprintf "write:%A" batch)),
                            (fun () -> operations.Add "checkpoint")
                        )

                    let first = queue.Enqueue 1
                    let checkpoint = queue.EnqueueCheckpoint()
                    let second = queue.Enqueue 2
                    first ()
                    checkpoint ()
                    second ()

                    Expect.sequenceEqual operations [ "write:[1]"; "checkpoint"; "write:[2]" ] "barrier order"

                testCase "a flush failure reaches every waiter and closes the queue"
                <| fun _ ->
                    let queue = Fsdb.GroupCommit.Queue<int>(8, (fun _ -> invalidOp "disk failed"), ignore)
                    let first = queue.Enqueue 1
                    let second = queue.Enqueue 2

                    Expect.throwsT<InvalidOperationException> first "the leader sees the flush failure"
                    Expect.throwsT<InvalidOperationException> second "the follower sees the same flush failure"

                    Expect.throwsT<InvalidOperationException>
                        (fun () -> queue.Enqueue 3 |> ignore)
                        "a failed queue refuses later writes"

                testCase "capacity applies backpressure until the leader drains"
                <| fun _ ->
                    let batches = ResizeArray<int list>()
                    let queue = Fsdb.GroupCommit.Queue<int>(1, batches.Add, ignore)
                    let first = queue.Enqueue 1
                    let follower =
                        Threading.Tasks.Task.Run<unit -> unit>(System.Func<unit -> unit>(fun () -> queue.Enqueue 2))
                    Expect.isFalse (follower.Wait(TimeSpan.FromMilliseconds 100.)) "a full queue blocks another producer"
                    first ()
                    Expect.isTrue (follower.Wait(TimeSpan.FromSeconds 5.)) "draining releases the producer"
                    follower.Result ()
                    Expect.sequenceEqual batches [ [ 1 ]; [ 2 ] ] "both writes retain order"

                testCase "concurrent producers: every acked write lands in exactly one batch, in per-producer order"
                <| fun _ ->
                    // Flush callbacks are serialized, so `batches` is confined
                    // to the active queue leader while producers race for it.
                    let batches = ResizeArray<int list>()
                    let queue = Fsdb.GroupCommit.Queue<int>(4, batches.Add, ignore)
                    let producers = 8
                    let perProducer = 50

                    let tasks =
                        [| for p in 0 .. producers - 1 ->
                               Threading.Tasks.Task.Run(fun () ->
                                   for i in 0 .. perProducer - 1 do
                                       queue.Enqueue(p * perProducer + i) ()) |]

                    Expect.isTrue
                        (Threading.Tasks.Task.WaitAll(tasks, TimeSpan.FromSeconds 30.))
                        "all producers drain without wedging"

                    let flushed = batches |> List.concat
                    Expect.equal (List.length flushed) (producers * perProducer) "every acked write flushed exactly once"
                    Expect.equal (List.sort flushed) [ 0 .. producers * perProducer - 1 ] "no write lost or duplicated"

                    for p in 0 .. producers - 1 do
                        let mine = flushed |> List.filter (fun v -> v / perProducer = p)

                        Expect.equal
                            mine
                            [ p * perProducer .. (p + 1) * perProducer - 1 ]
                            (sprintf "producer %d's writes flush in the order it acked them" p) ]

          testCase "grouped USING views retain logical columns after recovery"
          <| fun _ ->
              for checkpoint in [ false; true ] do
                  let directory = tempDataDir ()
                  let store = load directory
                  attach directory store
                  let session = Fsdb.Session.create 1 store
                  for sql in
                      [ "CREATE TABLE a(id INT)"; "CREATE TABLE b(id INT)"; "CREATE TABLE c(id INT)"
                        "INSERT INTO a VALUES(1),(2)"; "INSERT INTO b VALUES(1),(3)"; "INSERT INTO c VALUES(3)"
                        "CREATE VIEW grouped_view(aid,shared_id) AS SELECT * FROM a LEFT JOIN (b LEFT JOIN c USING(id)) ON a.id=b.id" ] do
                      match handle session sql |> snd with
                      | Err(code, message) -> failtestf "%d %s" code message
                      | _ -> ()
                  if checkpoint then snapshotNow directory store
                  let recovered = Fsdb.Session.create 2 (load directory)
                  Expect.equal (handle recovered "SELECT * FROM grouped_view ORDER BY aid" |> snd)
                      (ResultSet([ "aid"; "shared_id" ], [ [ Some "1"; Some "1" ]; [ Some "2"; None ] ]))
                      "WAL and snapshot recovery preserve grouped column ownership"

          testCase "WAL appends after a checkpoint use the rotated file"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store
              let session = Fsdb.Session.create 1 store

              for sql in [ "CREATE TABLE after_checkpoint (value INT)"; "INSERT INTO after_checkpoint VALUES (1)" ] do
                  match handle session sql |> snd with
                  | Err(code, message) -> failtestf "%d %s" code message
                  | _ -> ()

              snapshotNow dir store

              match handle session "INSERT INTO after_checkpoint VALUES (2)" |> snd with
              | Affected 1UL -> ()
              | other -> failtestf "expected post-checkpoint insert, got %A" other

              Expect.isGreaterThan (FileInfo(walPath dir).Length) 0L "the new WAL holds the later insert"
              let recovered = Fsdb.Session.create 2 (load dir)
              Expect.equal
                  (handle recovered "SELECT value FROM after_checkpoint ORDER BY value" |> snd)
                  (ResultSet([ "value" ], [ [ Some "1" ]; [ Some "2" ] ]))
                  "recovery combines the checkpoint and the reopened WAL"

          TestSupport.processGlobalCase "WAL appends after automatic rotation use the replacement file"
          <| fun _ ->
              Fsdb.Limits.withSettings [ "wal_rotate_entries", "1" ] (fun () ->
                  let dir = tempDataDir ()
                  let store = load dir
                  attach dir store
                  let session = Fsdb.Session.create 1 store

                  let run sql =
                      match handle session sql |> snd with
                      | Err(code, message) -> failtestf "%s failed: %d %s" sql code message
                      | result -> result

                  run "CREATE TABLE automatically_rotated (value INT)" |> ignore
                  run "INSERT INTO automatically_rotated VALUES (1)" |> ignore
                  awaitRotation dir
                  Expect.isTrue (File.Exists(snapshotPath dir)) "automatic rotation wrote a snapshot"
                  Expect.equal (FileInfo(walPath dir).Length) 0L "automatic rotation truncated the WAL"

                  run "INSERT INTO automatically_rotated VALUES (2)" |> ignore
                  Expect.isGreaterThan (FileInfo(walPath dir).Length) 0L "the later insert reached the replacement WAL"
                  awaitRotation dir

                  let recovered = Fsdb.Session.create 2 (load dir)
                  Expect.equal
                      (handle recovered "SELECT value FROM automatically_rotated ORDER BY value" |> snd)
                      (ResultSet([ "value" ], [ [ Some "1" ]; [ Some "2" ] ]))
                      "recovery combines automatic rotation and its WAL tail")

          testCase "attach + reload round-trips one value of every Value case, including datetime fractional seconds"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store
              createTable store defaultDatabase "vals" usersColumns [] [] None None |> ignore

              insertRows store defaultDatabase "vals" None [ [ VNull; VString "row1"; VNull ] ] |> ignore

              insertRows
                  store
                  defaultDatabase
                  "vals"
                  None
                  [ [ VInt 42L; VString "unicode héllo 🎉"; VJson """{"a":1}""" ] ]
              |> ignore

              let reloaded = load dir
              let rows = rowsOf reloaded defaultDatabase "vals"
              Expect.equal (List.length rows) 2 "both inserted rows survive"
              Expect.contains rows [| VInt 1L; VString "row1"; VNull |] "NULL round-trips"
              // `note` is a `TText` column — `Storage.coerceValue` coerces
              // any value written to it down to `VString` at insert time
              // (true for `VJson` too), so that's the physical value the WAL
              // actually carries and replay should reproduce.
              Expect.contains rows [| VInt 42L; VString "unicode héllo 🎉"; VString """{"a":1}""" |] "unicode/JSON-text round-trip"

          testCase "WAL and snapshot recovery retain spatial column metadata"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store
              let column = { mkCol "shape" (TGeometry Point) with Nullable = false; Srid = Some 0u }
              let index = { Name = "sx"; GeneratedForForeignKey = false; KeyColumns = indexColumns [ "shape" ]; Unique = false; Visible = true; Kind = SpatialIndex }
              createTable store defaultDatabase "places" [ column ] [ index ] [] None None |> ignore
              let point = VGeometry(tryGeometryFromText 0 "POINT(1.5 -2)" |> Option.get)
              insertRows store defaultDatabase "places" None [ [ point ] ] |> ignore

              let reloaded = load dir
              Expect.equal (rowsOf reloaded defaultDatabase "places") [ [| point |] ] "geometry row survives WAL replay"
              let reloadedTable = reloaded.Catalog.[defaultDatabase].["places"]
              Expect.equal reloadedTable.Columns.Head.Srid (Some 0u) "WAL column SRID"
              Expect.equal reloadedTable.Indexes.Head.Kind SpatialIndex "WAL index kind"

              match
                  trySpatialLookup
                      reloaded
                      defaultDatabase
                      "places"
                      "shape"
                      Fsdb.SpatialIndex.Intersects
                      (tryGeometryFromText 0 "POINT(1.5 -2)" |> Option.get)
              with
              | Some lookup -> Expect.equal lookup.SpatialRows.Length 1 "WAL spatial entries"
              | None -> failtest "expected the WAL spatial index"

              snapshotNow dir store
              let snapshotted = load dir
              let snapshottedTable = snapshotted.Catalog.[defaultDatabase].["places"]
              Expect.equal snapshottedTable.Columns.Head.Srid (Some 0u) "snapshot column SRID"
              Expect.equal snapshottedTable.Indexes.Head.Kind SpatialIndex "snapshot index kind"

              match
                  trySpatialLookup
                      snapshotted
                      defaultDatabase
                      "places"
                      "shape"
                      Fsdb.SpatialIndex.Intersects
                      (tryGeometryFromText 0 "POINT(1.5 -2)" |> Option.get)
              with
              | Some lookup -> Expect.equal lookup.SpatialRows.Length 1 "snapshot spatial entries"
              | None -> failtest "expected the snapshot spatial index"

          testCase "recovery rebuilds geographic spatial entries across the antimeridian"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store
              let session = Fsdb.Session.create 1 store
              let run session sql = handle session sql |> snd
              Expect.equal
                  (run session "CREATE TABLE places (id INT PRIMARY KEY, p POINT NOT NULL SRID 4326, SPATIAL INDEX sx(p))")
                  (Affected 0UL) "geographic schema"
              Expect.equal
                  (run session "INSERT INTO places VALUES (1,ST_GeomFromText('POINT(0 -179)',4326)),(2,ST_GeomFromText('POINT(0 0)',4326))")
                  (Affected 2UL) "geographic rows"
              let check () =
                  let recovered = Fsdb.Session.create 2 (load dir)
                  let query =
                      "SELECT id FROM places FORCE INDEX(sx) WHERE MBRIntersects(p,ST_GeomFromText('POLYGON((-5 170,-5 -170,5 -170,5 170,-5 170))',4326))"
                  Expect.equal
                      (run recovered query)
                      (ResultSet([ "id" ], [ [ Some "1" ] ]))
                      "only the wrapped point matches"
                  match run recovered ("EXPLAIN " + query) with
                  | ResultSet(_, [ row ]) ->
                      Expect.equal row.[4] (Some "range") "the recovered index can be searched"
                      Expect.equal row.[6] (Some "sx") "the recovered index is chosen"
                  | other -> failtestf "expected the recovered spatial index, got %A" other
              check ()
              snapshotNow dir store
              check ()

          testCase "WAL and snapshot recovery retain typed TIME values"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store
              createTable store defaultDatabase "times" [ mkCol "value" (TTime 6) ] [] [] None None |> ignore
              let value = tryParseTimeValue "-838:59:58.123456" |> Option.get |> VTime
              insertRows store defaultDatabase "times" None [ [ value ] ] |> ignore

              Expect.equal (rowsOf (load dir) defaultDatabase "times") [ [| value |] ] "WAL replay"

              snapshotNow dir store
              Expect.equal (rowsOf (load dir) defaultDatabase "times") [ [| value |] ] "snapshot replay"

          testCase "WAL and snapshot recovery retain TIMESTAMP instants"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store
              let session = Fsdb.Session.create 1 store
              let session, _ = handle session "CREATE TABLE timestamp_zones (stamp TIMESTAMP(6))"
              let session, _ = handle session "SET time_zone = '+05:30'"
              let _, result = handle session "INSERT INTO timestamp_zones VALUES ('2024-01-01 00:00:00.123456')"
              Expect.equal result (Affected 1UL) "insert timestamp"

              let expected = VTimestamp(DateTime(2023, 12, 31, 18, 30, 0, 123, DateTimeKind.Utc).AddTicks(4560L))
              Expect.equal (rowsOf (load dir) defaultDatabase "timestamp_zones") [ [| expected |] ] "WAL preserves the UTC instant"

              snapshotNow dir store
              let reloaded = load dir
              Expect.equal (rowsOf reloaded defaultDatabase "timestamp_zones") [ [| expected |] ] "snapshot preserves the UTC instant"

              let reader = Fsdb.Session.create 2 reloaded
              let reader, _ = handle reader "SET time_zone = '+00:00'"

              match handle reader "SELECT stamp FROM timestamp_zones" |> snd with
              | ResultSet(_, [ [ Some "2023-12-31 18:30:00.123456" ] ]) -> ()
              | other -> failtestf "expected the recovered instant in UTC, got %A" other

          testCase "empty prepared XA branches reuse the live catalog in snapshots"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store
              let mutable session = Fsdb.Session.create 1 store
              let run sql =
                  let next, result = handle session sql
                  session <- next
                  match result with
                  | Err(code, message) -> failtestf "%s failed: %d %s" sql code message
                  | _ -> ()
              run "CREATE TABLE xa_shared_catalog (id INT PRIMARY KEY, payload TEXT)"
              for id in 1..128 do
                  run (sprintf "INSERT INTO xa_shared_catalog VALUES (%d, REPEAT('x', 256))" id)
              snapshotNow dir store
              let baseline = FileInfo(snapshotPath dir).Length
              for id in 1..16 do
                  let xid = sprintf "empty-%d" id
                  run (sprintf "XA START '%s'" xid)
                  run (sprintf "XA END '%s'" xid)
                  run (sprintf "XA PREPARE '%s'" xid)
              snapshotNow dir store
              let withBranches = FileInfo(snapshotPath dir).Length
              Expect.isLessThan (withBranches - baseline) (baseline * 2L) "prepared branches share one base catalog rather than copying it per branch"
              let recovered = load dir
              Expect.equal (preparedXas recovered |> List.length) 16 "every prepared branch survives the compact snapshot"
              attach dir recovered
              let recoverySession = Fsdb.Session.create 2 recovered
              match handle recoverySession "XA COMMIT 'empty-1'" |> snd with
              | Err(code, message) -> failtestf "recovered branch commit failed: %d %s" code message
              | _ -> ()
              Expect.equal (preparedXas recovered |> List.length) 15 "a branch decoded from the shared base remains committable"

          testCase "XA recovery holds table metadata for row changes"
          <| fun _ ->
              let run session sql =
                  let next, result = handle session sql
                  match result with
                  | Err(code, message) -> failtestf "%s failed: %d %s" sql code message
                  | _ -> next

              for checkpoint, completion in [ false, "ROLLBACK"; true, "COMMIT" ] do
                  let dir = tempDataDir ()
                  let store = load dir
                  attach dir store
                  let setup =
                      [ "CREATE TABLE written(id INT PRIMARY KEY,v INT)"
                        "CREATE TABLE read_only_table(id INT PRIMARY KEY)"
                        "CREATE VIEW read_view AS SELECT id FROM read_only_table"
                        "INSERT INTO written VALUES(1,10)"
                        "INSERT INTO read_only_table VALUES(1)"
                        "XA START 'metadata'"
                        "UPDATE written SET v=11 WHERE id=1"
                        "SELECT id FROM read_view"
                        "XA END 'metadata'"
                        "XA PREPARE 'metadata'" ]

                  List.fold run (Fsdb.Session.create 1 store) setup |> Fsdb.QueryHandler.closeSession
                  if checkpoint then snapshotNow dir store

                  let recovered = load dir
                  attach dir recovered
                  let ddl = run (Fsdb.Session.create 1 recovered) "SET SESSION lock_wait_timeout=1"
                  let ddl = run ddl "DROP VIEW read_view"
                  let ddl = run ddl "DROP TABLE read_only_table"

                  match handle ddl "ALTER TABLE written ADD COLUMN added INT" |> snd with
                  | Err(1205, _) -> ()
                  | actual -> failtestf "checkpoint=%b: ALTER must wait after recovery, got %A" checkpoint actual

                  run (Fsdb.Session.create 2 recovered) $"XA {completion} 'metadata'" |> ignore
                  run ddl "ALTER TABLE written ADD COLUMN added INT" |> ignore

          testCase "prepared XA branches survive snapshot rotation and restart"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store

              let run session sql =
                  let next, result = handle session sql

                  match result with
                  | Err(code, message) -> failtestf "%s failed: %d %s" sql code message
                  | _ -> next

              let session = Fsdb.Session.create 1 store
              let session = run session "CREATE TABLE xa_durable (id INT PRIMARY KEY)"
              let session = run session "XA START 'durable', 'commit', 42"
              let session = run session "INSERT INTO xa_durable VALUES (1)"
              let session = run session "XA END 'durable', 'commit', 42"
              let _ = run session "XA PREPARE 'durable', 'commit', 42"

              snapshotNow dir store
              Expect.equal (FileInfo(walPath dir).Length) 0L "a prepared branch no longer prevents WAL truncation"
              let recovered = load dir
              attach dir recovered
              snapshotNow dir recovered
              let checkpointedAgain = load dir
              attach dir checkpointedAgain
              let recoverySession = Fsdb.Session.create 2 checkpointedAgain

              match handle recoverySession "XA RECOVER CONVERT XID" |> snd with
              | ResultSet(_, [ [ Some "42"; Some "7"; Some "6"; Some "0x64757261626C65636F6D6D6974" ] ]) -> ()
              | other -> failtestf "expected the prepared branch after restart, got %A" other

              match handle recoverySession "SELECT COUNT(*) FROM xa_durable" |> snd with
              | ResultSet(_, [ [ Some "0" ] ]) -> ()
              | other -> failtestf "expected prepared rows to remain invisible, got %A" other

              let insertTargets value =
                  tryInsertLockTargets checkpointedAgain defaultDatabase "xa_durable" None [ [ Some(VInt value) ] ]
                  |> Option.defaultWith (fun () -> failtest "expected a primary-key lock target")

              let competing = beginTransactionContext checkpointedAgain
              let target = insertTargets 1L

              Expect.throwsT<LockWaitTimeout>
                  (fun () ->
                      acquireTransactionWriteTargets
                          TimeSpan.Zero
                          competing
                          defaultDatabase
                          "xa_durable"
                          target.RowIds
                          target.Keys)
                  "the recovered prepared branch retains its primary-key lock"

              let recoverySession = run recoverySession "XA COMMIT 'durable', 'commit', 42"
              let released = insertTargets 1L

              acquireTransactionWriteTargets
                  TimeSpan.Zero
                  competing
                  defaultDatabase
                  "xa_durable"
                  released.RowIds
                  released.Keys

              releaseTransactionLocks competing
              let committed = load dir

              match rowsOf committed defaultDatabase "xa_durable" with
              | [ [| VInt 1L |] ] -> ()
              | other -> failtestf "expected the committed XA row after another restart, got %A" other

              attach dir committed
              let rollbackSession = Fsdb.Session.create 3 committed
              let rollbackSession = run rollbackSession "XA START 'durable', 'rollback'"
              let rollbackSession = run rollbackSession "UPDATE xa_durable SET id = id WHERE id = 1"
              let rollbackSession = run rollbackSession "INSERT INTO xa_durable VALUES (2)"
              let rollbackSession = run rollbackSession "XA END 'durable', 'rollback'"
              let _ = run rollbackSession "XA PREPARE 'durable', 'rollback'"
              let recoveredRollback = load dir
              attach dir recoveredRollback

              let rollbackTargets =
                  tryInsertLockTargets recoveredRollback defaultDatabase "xa_durable" None [ [ Some(VInt 2L) ] ]
                  |> Option.defaultWith (fun () -> failtest "expected the WAL-recovered primary-key lock target")

              let updateTargets =
                  tryInsertLockTargets recoveredRollback defaultDatabase "xa_durable" None [ [ Some(VInt 1L) ] ]
                  |> Option.defaultWith (fun () -> failtest "expected the WAL-recovered row lock target")

              let rollbackCompetitor = beginTransactionContext recoveredRollback

              Expect.throwsT<LockWaitTimeout>
                  (fun () ->
                      acquireTransactionWriteTargets
                          TimeSpan.Zero
                          rollbackCompetitor
                          defaultDatabase
                          "xa_durable"
                          rollbackTargets.RowIds
                          rollbackTargets.Keys)
                  "the WAL-recovered branch retains its primary-key lock"

              Expect.throwsT<LockWaitTimeout>
                  (fun () ->
                      acquireTransactionWriteTargets
                          TimeSpan.Zero
                          rollbackCompetitor
                          defaultDatabase
                          "xa_durable"
                          updateTargets.RowIds
                          [])
                  "the WAL-recovered branch retains its row lock"

              let rollbackRecovery = Fsdb.Session.create 4 recoveredRollback
              let _ = run rollbackRecovery "XA ROLLBACK 'durable', 'rollback'"

              acquireTransactionWriteTargets
                  TimeSpan.Zero
                  rollbackCompetitor
                  defaultDatabase
                  "xa_durable"
                  rollbackTargets.RowIds
                  rollbackTargets.Keys

              acquireTransactionWriteTargets
                  TimeSpan.Zero
                  rollbackCompetitor
                  defaultDatabase
                  "xa_durable"
                  updateTargets.RowIds
                  []

              releaseTransactionLocks rollbackCompetitor

              match rowsOf (load dir) defaultDatabase "xa_durable" with
              | [ [| VInt 1L |] ] -> ()
              | other -> failtestf "expected rollback recovery to discard the second row, got %A" other

              let emptyStore = load dir
              attach dir emptyStore
              let emptySession = Fsdb.Session.create 5 emptyStore
              let emptySession = run emptySession "SET SESSION TRANSACTION ISOLATION LEVEL SERIALIZABLE"
              let emptySession = run emptySession "XA START 'durable-empty'"
              let emptySession = run emptySession "SELECT id FROM xa_durable WHERE id = 1 FOR SHARE"
              let emptySession = run emptySession "XA END 'durable-empty'"
              let _ = run emptySession "XA PREPARE 'durable-empty'"

              let sharedRowId =
                  match tryUniqueLookup emptyStore defaultDatabase "xa_durable" "id" (VInt 1L) with
                  | Some(_, [ rowId, _ ]) -> rowId
                  | other -> failtestf "expected the row read by the prepared branch, got %A" other

              let expectRowAvailable current =
                  let competitor = beginTransactionContext current
                  try
                      Expect.equal
                          (acquireTransactionReadTargets TimeSpan.Zero competitor defaultDatabase "xa_durable"
                              UpdateLock NoWait [ sharedRowId ])
                          [ sharedRowId ]
                          "an empty prepared branch releases the row"
                  finally
                      releaseTransactionLocks competitor

              expectRowAvailable emptyStore
              let recoveredEmpty = load dir
              expectRowAvailable recoveredEmpty
              let xid, prepared = preparedXas recoveredEmpty |> List.exactlyOne
              recoveredEmpty.PreparedXas.[xid] <-
                  { prepared with
                      ValidateWholeSnapshot = true
                      LockClaims = [ SharedRowLock(defaultDatabase, "xa_durable", sharedRowId) ] }
              snapshotNow dir recoveredEmpty
              let legacyEmpty = load dir
              expectRowAvailable legacyEmpty
              attach dir legacyEmpty
              let emptyRecovery = Fsdb.Session.create 6 legacyEmpty
              let emptyRecovery = run emptyRecovery "UPDATE xa_durable SET id=3 WHERE id=1"
              let _ = run emptyRecovery "XA COMMIT 'durable-empty'"

              Expect.equal (rowsOf legacyEmpty defaultDatabase "xa_durable") [ [| VInt 3L |] ]
                  "completing the empty serializable branch leaves the later write visible"

              match handle (Fsdb.Session.create 7 (load dir)) "XA RECOVER" |> snd with
              | ResultSet(_, []) -> ()
              | other -> failtestf "expected the read-only completed branch to stay gone, got %A" other

          TestSupport.processGlobalCase "automatic WAL rotation checkpoints prepared XA branches"
          <| fun _ ->
              Fsdb.Limits.withSettings [ "wal_rotate_entries", "0" ] (fun () ->
                  let dir = tempDataDir ()
                  let store = load dir
                  attach dir store

                  let run session sql =
                      let next, result = handle session sql

                      match result with
                      | Err(code, message) -> failtestf "%s failed: %d %s" sql code message
                      | _ -> next

                  let preparedSession = Fsdb.Session.create 1 store
                  let preparedSession = run preparedSession "CREATE TABLE xa_rotating (id INT PRIMARY KEY)"
                  let preparedSession = run preparedSession "XA START 'rotating'"
                  let preparedSession = run preparedSession "INSERT INTO xa_rotating VALUES (1)"
                  let preparedSession = run preparedSession "XA END 'rotating'"
                  let _ = run preparedSession "XA PREPARE 'rotating'"

                  let committedSession = Fsdb.Session.create 2 store
                  let _ = run committedSession "INSERT INTO xa_rotating VALUES (2)"

                  // A commit that arrives during a rotation stays in the current segment.
                  awaitRotation dir
                  let _ = run committedSession "INSERT INTO xa_rotating VALUES (3)"
                  let _ = run committedSession "DELETE FROM xa_rotating WHERE id = 3"
                  awaitRotation dir

                  let recovered = load dir
                  attach dir recovered
                  let recoverySession = Fsdb.Session.create 3 recovered

                  match handle recoverySession "XA RECOVER CONVERT XID" |> snd with
                  | ResultSet(_, [ [ Some "1"; Some "8"; Some "0"; Some "0x726F746174696E67" ] ]) -> ()
                  | other -> failtestf "expected the prepared branch after automatic rotation, got %A" other

                  match rowsOf recovered defaultDatabase "xa_rotating" with
                  | [ [| VInt 2L |] ] -> ()
                  | other -> failtestf "expected only the independently committed row before XA completion, got %A" other

                  let _ = run recoverySession "XA COMMIT 'rotating'"
                  awaitRotation dir

                  match rowsOf (load dir) defaultDatabase "xa_rotating" |> List.sort with
                  | [ [| VInt 1L |]; [| VInt 2L |] ] -> ()
                  | other -> failtestf "expected both rows after recovered XA completion, got %A" other)

          testCase "attach + reload preserves BIT(64) boundary values"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store
              createTable store defaultDatabase "bits" [ mkCol "value" (TBit 64) ] [] [] None None |> ignore
              insertRows store defaultDatabase "bits" None [ [ VUInt 0x8000000000000000UL ]; [ VUInt UInt64.MaxValue ] ] |> ignore

              let expected = [ [| VBit(64, 0x8000000000000000UL) |]; [| VBit(64, UInt64.MaxValue) |] ]
              let walOnly = load dir
              Expect.equal (rowsOf walOnly defaultDatabase "bits") expected "WAL replay preserves BIT values"

              snapshotNow dir store
              let snapshotted = load dir
              Expect.equal (rowsOf snapshotted defaultDatabase "bits") expected "snapshot replay preserves BIT values"

          testCase "WAL replay reapplies a non-strict clamping ALTER MODIFY instead of skipping it"
          <| fun _ ->
              // The replayed store starts strict (fresh-store default);
              // replay must still reapply an ALTER whose re-coercion only
              // succeeded because the original session was non-strict —
              // `applyDdl` forces non-strict for exactly this.
              let dir = tempDataDir ()
              let store = load dir
              attach dir store

              let cCol =
                  { Name = "c"
                    Type = TInt false
                    NumericDisplay = None
                    Nullable = true
                    Default = None
                    AutoIncrement = false
                    PrimaryKey = false
                    Unique = false
                    Generated = None
                    Comment = ""
                    Collation = None
                    Charset = None
                    ExpressionCollation = None
                    Srid = None
                    OnUpdateCurrentTimestamp = false }

              createTable store defaultDatabase "narrow" [ cCol ] [] [] None None |> ignore
              insertRows store defaultDatabase "narrow" None [ [ VInt 300L ] ] |> ignore
              setStrictMode store false

              alterTable store defaultDatabase "narrow" [ ModifyColumn({ cCol with Type = TTinyInt false }, PositionDefault) ]
              |> Result.mapError (failtestf "non-strict clamping ALTER should succeed, got %A")
              |> ignore

              Expect.equal (rowsOf store defaultDatabase "narrow") [ [| VInt 127L |] ] "clamped to 127 before the restart"

              let reloaded = load dir
              Expect.equal (rowsOf reloaded defaultDatabase "narrow") [ [| VInt 127L |] ] "replay reapplies the clamp"

              match scan reloaded defaultDatabase "narrow" with
              | Ok(columns, _) -> Expect.equal (columns |> List.map (fun c -> c.Type)) [ TTinyInt false ] "narrowed type survives replay"
              | Error e -> failtestf "scan after reload failed: %A" e

          testCase "WAL replay reproduces NOW()/UUID()-generated values identically, not re-evaluated"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store

              let eventsColumns =
                  [ { Name = "id"
                      Type = TInt false
                      NumericDisplay = None
                      Nullable = false
                      Default = None
                      AutoIncrement = true
                      PrimaryKey = true
                      Unique = false
                      Generated = None
                      Comment = ""
                      Collation = None
                      Charset = None
                      ExpressionCollation = None
                      Srid = None
                      OnUpdateCurrentTimestamp = false }
                    { Name = "created_at"
                      // fsp 6 preserves the stand-in's fraction so replay is
                      // compared against the complete physical value.
                      Type = TDateTime 6
                      NumericDisplay = None
                      Nullable = false
                      Default = None
                      AutoIncrement = false
                      PrimaryKey = false
                      Unique = false
                      Generated = None
                      Comment = ""
                      Collation = None
                      Charset = None
                      ExpressionCollation = None
                      Srid = None
                      OnUpdateCurrentTimestamp = false }
                    { Name = "token"
                      Type = TVarchar 64
                      NumericDisplay = None
                      Nullable = false
                      Default = None
                      AutoIncrement = false
                      PrimaryKey = false
                      Unique = false
                      Generated = None
                      Comment = ""
                      Collation = None
                      Charset = None
                      ExpressionCollation = None
                      Srid = None
                      OnUpdateCurrentTimestamp = false } ]

              createTable store defaultDatabase "events" eventsColumns [] [] None None |> ignore

              // Stand-ins for what `Executor` would have already evaluated
              // NOW()/UUID() into before calling `insertRows` — the WAL logs
              // physical values, never the expression, so replaying must
              // reproduce this exact instant/guid rather than a fresh one.
              let now = DateTime(2026, 8, 14, 3, 4, 5, 678, DateTimeKind.Unspecified)
              let uuid = Guid.NewGuid().ToString()

              match insertRows store defaultDatabase "events" None [ [ VNull; VDateTime now; VString uuid ] ] with
              | Ok _ -> ()
              | Error e -> failtestf "setup insert failed: %A" e

              let reloaded = load dir
              let rows = rowsOf reloaded defaultDatabase "events"
              Expect.equal rows [ [| VInt 1L; VDateTime now; VString uuid |] ] "replayed row is byte-for-byte the original, not re-evaluated"

          testCase "snapshot + WAL tail: rows before the snapshot and rows after it both survive a reload"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store
              createTable store defaultDatabase "t" usersColumns [] [] None None |> ignore
              insertRows store defaultDatabase "t" None [ [ VNull; VString "before-snapshot"; VNull ] ] |> ignore

              snapshotNow dir store
              Expect.isTrue (File.Exists(snapshotPath dir)) "snapshot file written"
              Expect.equal (FileInfo(walPath dir).Length) 0L "WAL truncated after snapshot"

              insertRows store defaultDatabase "t" None [ [ VNull; VString "after-snapshot"; VNull ] ] |> ignore

              let reloaded = load dir
              let names = rowsOf reloaded defaultDatabase "t" |> List.map (fun r -> r.[1])
              Expect.containsAll names [ VString "before-snapshot"; VString "after-snapshot" ] "both the snapshotted row and the WAL-tail row are back"

          testCase "concurrent same-row commits and a checkpoint replay to the published value"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store
              let columns = [ mkCol "id" (TInt false); mkCol "n" (TInt false) ]
              createTable store defaultDatabase "counter" columns [] [] None None |> ignore
              insertRows store defaultDatabase "counter" None [ [ VInt 1L; VInt 0L ] ] |> ignore
              use start = new Threading.ManualResetEventSlim()

              let increment () =
                  start.Wait()

                  updateRows
                      store
                      defaultDatabase
                      "counter"
                      None
                      (fun _ -> Ok true)
                      (fun row ->
                          match row.[1] with
                          | VInt value -> Ok [| row.[0]; VInt(value + 1L) |]
                          | value -> failtestf "expected integer counter, got %A" value)
                  |> function
                      | Ok 1 -> ()
                      | result -> failtestf "increment failed: %A" result

              let writers = Array.init 64 (fun _ -> Threading.Tasks.Task.Run increment)
              let checkpoint = Threading.Tasks.Task.Run(fun () -> start.Wait(); snapshotNow dir store)
              start.Set()
              Threading.Tasks.Task.WaitAll(Array.append writers [| checkpoint |])

              let live = rowsOf store defaultDatabase "counter"
              let reloaded = load dir |> fun reloaded -> rowsOf reloaded defaultDatabase "counter"
              Expect.equal live [ [| VInt 1L; VInt 64L |] ] "every concurrent update committed"
              Expect.equal reloaded live "checkpoint and WAL preserve publication order"

          testCase "a snapshot larger than the streaming flush threshold round-trips through the chunked writer and streamed reader"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store
              createTable store defaultDatabase "big" usersColumns [] [] None None |> ignore

              // ~10k rows of ~150 bytes each ≈ 1.5 MB, past `writeCatalog`'s
              // 1 MiB flush checkpoint — forces a mid-write flush on the way
              // out and a chunk-spanning `StreamReader` on the way back in.
              let rowCount = 10_000

              insertRows
                  store
                  defaultDatabase
                  "big"
                  None
                  [ for i in 1 .. rowCount -> [ VNull; VString(sprintf "row-%d-%s" i (String('x', 120))); VNull ] ]
              |> ignore

              snapshotNow dir store

              let reloaded = load dir
              let count = rowsOf reloaded defaultDatabase "big" |> List.length
              Expect.equal count rowCount "every row survives a chunked snapshot write + streamed read"

          testCase "DDL replay reproduces schema: create, alter (add column + index), rename"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store
              createTable store defaultDatabase "widgets" usersColumns [] [] None None |> ignore

              let extraCol =
                  { Name = "sku"
                    Type = TVarchar 64
                    NumericDisplay = None
                    Nullable = true
                    Default = None
                    AutoIncrement = false
                    PrimaryKey = false
                    Unique = false
                    Generated = None
                    Comment = ""
                    Collation = None
                    Charset = None
                    ExpressionCollation = None
                    Srid = None
                    OnUpdateCurrentTimestamp = false }

              alterTable
                  store
                  defaultDatabase
                  "widgets"
                  [ AddColumn(extraCol, PositionDefault)
                    AddIndex { Name = "ix_sku"; GeneratedForForeignKey = false; KeyColumns = indexColumns [ "sku" ]; Unique = false; Visible = true; Kind = BTree } ]
              |> ignore

              renameTable store defaultDatabase "widgets" "gadgets" |> ignore
              insertRows store defaultDatabase "gadgets" None [ [ VNull; VString "n"; VNull; VString "sku-1" ] ] |> ignore

              let reloaded = load dir

              match scan reloaded defaultDatabase "gadgets" with
              | Ok(columns, rows) ->
                  Expect.equal (columns |> List.map (fun c -> c.Name)) [ "id"; "name"; "note"; "sku" ] "columns, including the ALTERed one, survive"
                  Expect.equal (List.ofSeq rows) [ [| VInt 1L; VString "n"; VNull; VString "sku-1" |] ] "row inserted under the renamed table survives"
              | Error e -> failtestf "expected the renamed table to scan, got %A" e

              match scan reloaded defaultDatabase "widgets" with
              | Error(NoSuchTable _) -> ()
              | other -> failtestf "expected the pre-rename name to be gone, got %A" other

          testCase "a torn/corrupt final WAL record stops replay there instead of crashing"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store
              createTable store defaultDatabase "t" usersColumns [] [] None None |> ignore
              insertRows store defaultDatabase "t" None [ [ VNull; VString "good"; VNull ] ] |> ignore

              // Simulate a `kill -9` mid-`Write`: a record header declaring
              // 100 payload bytes that were never written.
              File.AppendAllBytes(walPath dir, [| 100uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy |])

              let reloaded = load dir
              Expect.equal (rowsOf reloaded defaultDatabase "t") [ [| VInt 1L; VString "good"; VNull |] ] "only the row before the torn record survives, no crash"

          testCase "a rolled-back transaction leaves no WAL entries"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store
              createTable store defaultDatabase "t" usersColumns [] [] None None |> ignore

              let beforeRollback = FileInfo(walPath dir).Length

              let snapshot = beginTransactionSnapshot store
              insertRows snapshot defaultDatabase "t" None [ [ VNull; VString "never-committed"; VNull ] ] |> ignore
              // Private snapshots have no durable side effects until publication.

              let afterRollback = FileInfo(walPath dir).Length
              Expect.equal afterRollback beforeRollback "rollback wrote nothing to the WAL"

              let reloaded = load dir
              Expect.isEmpty (rowsOf reloaded defaultDatabase "t") "the rolled-back row never made it in"

          testCase "WAL recovery preserves an AUTO_INCREMENT id burned by rollback"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store
              let mutable session = Fsdb.Session.create 1 store

              let execute sql =
                  let next, result = handle session sql
                  session <- next

                  match result with
                  | Err(code, message) -> failtestf "%s failed: %d %s" sql code message
                  | _ -> result

              execute "CREATE TABLE burned_ids (id BIGINT AUTO_INCREMENT PRIMARY KEY, note VARCHAR(20))"
              |> ignore
              execute "BEGIN" |> ignore
              execute "INSERT INTO burned_ids(note) VALUES ('rolled-back')" |> ignore
              execute "ROLLBACK" |> ignore

              let recovered = load dir
              let recoveredSession = Fsdb.Session.create 2 recovered

              match handle recoveredSession "INSERT INTO burned_ids(note) VALUES ('after-crash')" with
              | recoveredSession, Affected 1UL ->
                  match handle recoveredSession "SELECT id, note FROM burned_ids" |> snd with
                  | ResultSet(_, [ [ Some "2"; Some "after-crash" ] ]) -> ()
                  | other -> failtestf "expected the burned id to remain unavailable, got %A" other
              | _, other -> failtestf "expected the post-recovery insert, got %A" other

          testCase "WAL recovery retains the reserved IDs of checked view upserts"
          <| fun _ ->
              for input, nextId, insertedRows in
                  [ "VALUES(1,0),(2,6)", "3", [ [ Some "1"; Some "2" ] ]
                    "SELECT k,qty FROM incoming ORDER BY k", "4", [ [ Some "1"; Some "2" ]; [ Some "2"; Some "3" ] ] ] do
                  for transactionEnd in [ None; Some "COMMIT"; Some "ROLLBACK" ] do
                      let dir = tempDataDir ()
                      let store = load dir
                      attach dir store
                      let execute session sql =
                          let next, result = handle session sql
                          match result with
                          | Err(code, message) -> failtestf "%s failed: %d %s" sql code message
                          | _ -> next

                      let setup =
                          Fsdb.Session.create 1 store
                          |> fun s -> execute s "CREATE TABLE slots(id INT AUTO_INCREMENT PRIMARY KEY,k INT UNIQUE,qty INT)"
                          |> fun s -> execute s "CREATE VIEW checked_slots AS SELECT id,k,qty FROM slots WHERE qty>0 WITH CHECK OPTION"
                          |> fun s -> execute s "CREATE TABLE incoming(k INT PRIMARY KEY,qty INT)"
                          |> fun s -> execute s "INSERT INTO incoming VALUES(1,0),(2,6),(3,7)"
                      let session = if transactionEnd.IsSome then execute setup "BEGIN" else setup
                      let written =
                          execute session (sprintf "INSERT IGNORE INTO checked_slots(k,qty) %s ON DUPLICATE KEY UPDATE qty=9" input)
                      transactionEnd |> Option.iter (fun command -> execute written command |> ignore)

                      let recovered = Fsdb.Session.create 2 (load dir)
                      let recovered = execute recovered "INSERT INTO checked_slots(k,qty) VALUES(90,7)"
                      let expectedRows =
                          [ if transactionEnd <> Some "ROLLBACK" then
                                yield! insertedRows
                            yield [ Some nextId; Some "90" ] ]
                      match handle recovered "SELECT id,k FROM slots ORDER BY id" |> snd with
                      | ResultSet(_, actualRows) -> Expect.equal actualRows expectedRows (sprintf "%s after %A" input transactionEnd)
                      | other -> failtestf "expected the recovered rows, got %A" other

          testCase "a torn WAL record doesn't poison future appends: writes after a kill -9 restart still survive a second restart"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store
              createTable store defaultDatabase "t" usersColumns [] [] None None |> ignore
              insertRows store defaultDatabase "t" None [ [ VNull; VString "good"; VNull ] ] |> ignore
              // Simulate a `kill -9` mid-`Write`: a record header declaring
              // 100 payload bytes that were never written.
              File.AppendAllBytes(walPath dir, [| 100uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy |])

              // Restart #1: replay stops at the torn record, but must also
              // truncate it away so the next append starts clean.
              let restarted = load dir
              attach dir restarted
              Expect.equal (rowsOf restarted defaultDatabase "t") [ [| VInt 1L; VString "good"; VNull |] ] "torn record dropped, good row survives"

              insertRows restarted defaultDatabase "t" None [ [ VNull; VString "second"; VNull ] ] |> ignore
              insertRows restarted defaultDatabase "t" None [ [ VNull; VString "third"; VNull ] ] |> ignore

              // Restart #2: both post-restart writes must be intact.
              let restarted2 = load dir
              let names = rowsOf restarted2 defaultDatabase "t" |> List.map (fun r -> r.[1])
              Expect.containsAll names [ VString "good"; VString "second"; VString "third" ] "every row acked after the torn-record restart survives a second restart"

          testCase "WAL replay of a sequential UPDATE (n = n + 1) doesn't cascade through its own earlier changes"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store

              createTable
                  store
                  defaultDatabase
                  "seq"
                  [ { Name = "n"
                      Type = TInt false
                      NumericDisplay = None
                      Nullable = false
                      Default = None
                      AutoIncrement = false
                      PrimaryKey = false
                      Unique = false
                      Generated = None
                      Comment = ""
                      Collation = None
                      Charset = None
                      ExpressionCollation = None
                      Srid = None
                      OnUpdateCurrentTimestamp = false } ]
                  []
                  []
                  None
                  None
              |> ignore

              insertRows store defaultDatabase "seq" None [ [ VInt 1L ]; [ VInt 2L ]; [ VInt 3L ] ] |> ignore
              updateRows store defaultDatabase "seq" None (fun _ -> Ok true) (fun row -> Ok [| VInt((row.[0] |> function VInt i -> i | _ -> 0L) + 1L) |])
              |> ignore

              let reloaded = load dir
              let values = rowsOf reloaded defaultDatabase "seq" |> List.map (fun r -> r.[0]) |> List.sortBy (function VInt i -> i | _ -> 0L)
              Expect.equal values [ VInt 2L; VInt 3L; VInt 4L ] "each row incremented exactly once on replay, not cascaded"

          testCase "the reloaded store's PRIMARY KEY index reflects a replayed UPDATE's new values, not the pre-update ones"
          <| fun _ ->
              // Replayed updates must move unique keys before the final
              // compatibility rebuild so the live snapshot mirror stays usable.
              let dir = tempDataDir ()
              let store = load dir
              attach dir store
              createTable store defaultDatabase "pk" (usersColumns |> List.filter (fun c -> c.Name <> "note")) [] [] None None |> ignore
              insertRows store defaultDatabase "pk" (Some [ "id"; "name" ]) [ [ VInt 1L; VString "a" ]; [ VInt 2L; VString "b" ]; [ VInt 3L; VString "c" ] ]
              |> ignore

              updateRows store defaultDatabase "pk" None (fun row -> Ok(row.[0] = VInt 1L)) (fun row -> Ok [| VInt 10L; row.[1] |])
              |> ignore

              let reloaded = load dir

              match insertRows reloaded defaultDatabase "pk" (Some [ "id"; "name" ]) [ [ VInt 1L; VString "d" ] ] with
              | Ok { LastInsertId = 1L; Affected = 1 } -> ()
              | other -> failtestf "expected id 1 to be free again after replay, got %A" other

              match insertRows reloaded defaultDatabase "pk" (Some [ "id"; "name" ]) [ [ VInt 10L; VString "e" ] ] with
              | Error(DuplicateKey(_, "PRIMARY", _)) -> ()
              | other -> failtestf "expected id 10 to be rejected as a duplicate after replay, got %A" other

          testCase "WAL replay accepts an INSERT that reuses a deleted primary key"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store
              let primaryKey = { mkCol "id" (TInt false) with Nullable = false; PrimaryKey = true }
              createTable store defaultDatabase "reused" [ primaryKey ] [] [] None None
              |> ignore
              insertRows store defaultDatabase "reused" None [ [ VInt 1L ] ] |> ignore
              deleteRows store defaultDatabase "reused" (fun _ -> Ok true) |> ignore
              insertRows store defaultDatabase "reused" None [ [ VInt 1L ] ] |> ignore

              Expect.equal (rowsOf (load dir) defaultDatabase "reused") [ [| VInt 1L |] ] "the reused key survives recovery"

          testCase "snapshots preserve stable row identities across tombstones"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = create ()
              createTable store defaultDatabase "stable" [ mkCol "value" (TInt false) ] [] [] None None |> ignore
              insertRows store defaultDatabase "stable" None [ [ VInt 10L ]; [ VInt 20L ]; [ VInt 30L ] ] |> ignore
              deleteRows store defaultDatabase "stable" (fun row -> Ok(row.[0] = VInt 20L)) |> ignore

              let rowIds (catalog: Catalog) =
                  catalog.[defaultDatabase].["stable"].RowsArray.Indexed
                  |> Seq.map (fst >> Fsdb.RowId.value)
                  |> List.ofSeq

              Expect.equal (rowIds store.Catalog) [ 0; 2 ] "the live table retains the deleted identity gap"
              setCatalog store (Map.ofList [ defaultDatabase, Map.ofList [ "stable", store.Catalog.[defaultDatabase].["stable"] ] ])
              snapshotNow dir store

              let recovered = load dir
              Expect.equal (rowIds recovered.Catalog) [ 0; 2 ] "the current snapshot retains live row identities"
              insertRows recovered defaultDatabase "stable" None [ [ VInt 40L ] ] |> ignore
              Expect.equal (rowIds recovered.Catalog) [ 0; 2; 3 ] "new rows continue after the persisted identity"

          testCase "WAL replay preserves REPLACE candidate order and optimized updates"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store
              let session = Fsdb.Session.create 1 store

              let run session sql =
                  match handle session sql with
                  | session', Err(code, message) -> failtestf "%s failed: %d %s" sql code message
                  | session', _ -> session'

              [ "CREATE TABLE t (id INT PRIMARY KEY, n INT)"
                "REPLACE INTO t VALUES (1, 10), (1, 20)"
                "REPLACE INTO t VALUES (1, 30)" ]
              |> List.fold run session
              |> ignore

              let reloaded = load dir
              Expect.equal (rowsOf reloaded defaultDatabase "t") [ [| VInt 1L; VInt 30L |] ] "the last candidate survives replay"

          testCase "WAL replay preserves repeated duplicate-key updates in one upsert"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store
              let run session sql expected =
                  let next, result = handle session sql
                  Expect.equal result expected sql
                  next
              let setup = Fsdb.Session.create 1 store
              run setup "CREATE TABLE t(id INT PRIMARY KEY,u INT NOT NULL, p INT, UNIQUE KEY ux(u))" (Affected 0UL) |> ignore
              run setup "INSERT INTO t VALUES(20,2,0),(40,4,0)" (Affected 2UL) |> ignore
              run setup "INSERT INTO t VALUES(40,4,7),(20,2,4),(40,4,2) ON DUPLICATE KEY UPDATE u=VALUES(p)"
                  (Affected 6UL)
              |> ignore
              let query = "SELECT id,u FROM t ORDER BY id"
              let swapped = ResultSet([ "id"; "u" ], [ [ Some "20"; Some "4" ]; [ Some "40"; Some "2" ] ])
              run setup query swapped |> ignore
              let recovered = Fsdb.Session.create 2 (load dir)
              run recovered query swapped |> ignore
              run recovered "SELECT id FROM t FORCE INDEX(ux) WHERE u=2"
                  (ResultSet([ "id" ], [ [ Some "40" ] ]))
              |> ignore

          testCase "snapshot and WAL recovery rebuild non-unique equality and ordered indexes"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store
              let category = { mkCol "category" (TVarchar 20) with Nullable = false }
              let prefixIndex =
                  { Name = "ix_category_prefix"
                    GeneratedForForeignKey = false
                    KeyColumns = [ { Name = "category"; PrefixLength = Some 3; Transform = None; Direction = Asc } ]
                    Unique = false
                    Visible = true
                    Kind = BTree }
              let fullIndex = { Name = "ix_category"; GeneratedForForeignKey = false; KeyColumns = indexColumns [ "category" ]; Unique = false; Visible = true; Kind = BTree }
              createTable store defaultDatabase "items" [ mkCol "id" (TInt false); category ] [ prefixIndex; fullIndex ] [] None None |> ignore
              createTable store defaultDatabase "prefix_items" [ mkCol "id" (TInt false); category ] [ prefixIndex ] [] None None |> ignore
              insertRows store defaultDatabase "items" None [ [ VInt 1L; VString "books" ]; [ VInt 2L; VString "books" ]; [ VInt 3L; VString "music" ] ] |> ignore
              insertRows store defaultDatabase "prefix_items" None [ [ VInt 1L; VString "books" ]; [ VInt 2L; VString "books" ]; [ VInt 3L; VString "music" ] ] |> ignore
              snapshotNow dir store
              insertRows store defaultDatabase "items" None [ [ VInt 4L; VString "books" ] ] |> ignore
              insertRows store defaultDatabase "prefix_items" None [ [ VInt 4L; VString "books" ] ] |> ignore

              let reloaded = load dir
              match trySecondaryLookup reloaded defaultDatabase "items" "category" (VString "books") with
              | Some(_, rows) -> Expect.equal (rows |> List.map (snd >> fun row -> row.[0])) [ VInt 1L; VInt 2L; VInt 4L ] "recovered prefix buckets preserve row order"
              | None -> failtest "expected a recovered prefix-index probe"

              match trySecondaryRangeLookup reloaded defaultDatabase "items" "category" (Some(VString "books", true)) (Some(VString "music", false)) with
              | Some lookup -> Expect.equal (lookup.RangeRows.Value |> List.map (snd >> fun row -> row.[0])) [ VInt 1L; VInt 2L; VInt 4L ] "recovered ordered entries preserve row order"
              | None -> failtest "expected a recovered ordered secondary-index probe"

              match trySecondaryRangeLookup reloaded defaultDatabase "prefix_items" "category" (Some(VString "books", true)) (Some(VString "boz", false)) with
              | Some lookup -> Expect.equal (lookup.RangeRows.Value |> List.map (snd >> fun row -> row.[0])) [ VInt 1L; VInt 2L; VInt 4L ] "recovered prefix ranges include matching buckets"
              | None -> failtest "expected a recovered prefix range probe"

          testCase "WAL replay of many single-row UPDATEs against a UNIQUE-indexed table doesn't rebuild the index once per event"
          <| fun _ ->
              // Replaying RowsUpdated/RowsDeleted must not reindex — a full
              // rescan of every unique group over every row — once per
              // event. A table with k single-row UPDATEs in its WAL would
              // make replay O(k * n * groups) instead of O(k + n * groups).
              //
              // The WAL is built by hand (rather than k real attached
              // updateRows calls, each fsync'd) so this test measures only
              // replay cost, not k fsyncs' worth of setup noise.
              let dir = tempDataDir ()
              let rowCount = 2500

              let setupStore = create ()

              createTable
                  setupStore
                  defaultDatabase
                  "hot"
                  [ { Name = "id"
                      Type = TInt false
                      NumericDisplay = None
                      Nullable = false
                      Default = None
                      AutoIncrement = false
                      PrimaryKey = true
                      Unique = false
                      Generated = None
                      Comment = ""
                      Collation = None
                      Charset = None
                      ExpressionCollation = None
                      Srid = None
                      OnUpdateCurrentTimestamp = false }
                    { Name = "n"
                      Type = TInt false
                      NumericDisplay = None
                      Nullable = false
                      Default = None
                      AutoIncrement = false
                      PrimaryKey = false
                      Unique = false
                      Generated = None
                      Comment = ""
                      Collation = None
                      Charset = None
                      ExpressionCollation = None
                      Srid = None
                      OnUpdateCurrentTimestamp = false } ]
                  []
                  []
                  None
                  None
              |> ignore

              insertRows setupStore defaultDatabase "hot" None [ for i in 1 .. rowCount -> [ VInt(int64 i); VInt 0L ] ]
              |> ignore

              let catalogTableCount =
                  setupStore.Catalog |> Map.toSeq |> Seq.sumBy (snd >> Map.count)

              snapshotNow dir setupStore

              let records =
                  [ for i in 1 .. rowCount ->
                        encodeWalRecord (RowsUpdated(defaultDatabase, "hot", [ [| VInt(int64 i); VInt 0L |], [| VInt(int64 i); VInt 1L |] ])) ]
                  |> Array.concat

              File.WriteAllBytes(Path.Combine(dir, "wal.bin"), records)

              let countBefore = reindexCallCount ()
              let reloaded = load dir
              let reindexesDuringLoad = reindexCallCount () - countBefore

              let values = rowsOf reloaded defaultDatabase "hot" |> List.map (fun r -> r.[1])
              Expect.isTrue (values |> List.forall (fun v -> v = VInt 1L)) "every row's replayed update landed"

              Expect.isLessThan
                  reindexesDuringLoad
                  (2 * catalogTableCount + 4)
                  (sprintf
                      "loading a snapshot + %d single-row UPDATEs against a %d-row UNIQUE-indexed table triggered %d reindexes — looks like a per-event reindex again"
                      rowCount
                      rowCount
                      reindexesDuringLoad)

          testCase "current WAL updates address keyless rows without image scans"
          <| fun _ ->
              let dir = tempDataDir ()
              let rowCount = 2500
              let setupStore = create ()
              let columns = [ mkCol "value" (TInt false); mkCol "state" (TInt false) ]
              createTable setupStore defaultDatabase "keyless" columns [] [] None None |> ignore

              insertRows
                  setupStore
                  defaultDatabase
                  "keyless"
                  None
                  [ for value in 1 .. rowCount -> [ VInt(int64 value); VInt 0L ] ]
              |> ignore

              snapshotNow dir setupStore

              let records =
                  [ for index in 0 .. rowCount - 1 ->
                        let value = VInt(int64 (index + 1))

                        encodeWalRecord (
                            RowsUpdatedById(
                                defaultDatabase,
                                "keyless",
                                [ { RowId = Fsdb.RowId.create index
                                    Before = [| value; VInt 0L |]
                                    After = [| value; VInt 1L |] } ]
                            )
                        ) ]
                  |> Array.concat

              File.WriteAllBytes(Path.Combine(dir, "wal.bin"), records)
              let fallbacksBefore = replayIdentityFallbackCount ()
              let reloaded = load dir
              let fallbacks = replayIdentityFallbackCount () - fallbacksBefore

              Expect.equal fallbacks 0 "stable identities resolve directly"

              rowsOf reloaded defaultDatabase "keyless"
              |> List.iter (fun row -> Expect.equal row.[1] (VInt 1L) "every update replays")

          testCase "mysql account and proxy rows round-trip through snapshot reload"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store

              insertRows
                  store
                  "mysql"
                  "user"
                  (Some [ "Host"; "User"; "plugin"; "authentication_string" ])
                  [ [ VString "%"; VString "alice"; VString "mysql_native_password"; VString "*HASH" ] ]
              |> Result.mapError (failtestf "insert into mysql.user failed: %A")
              |> ignore

              let root = Fsdb.Session.create 1 store
              let root, _ = handle root "CREATE USER 'target'@'localhost'"
              let root, secured =
                  handle
                      root
                      "CREATE USER 'secured'@'%' REQUIRE SUBJECT '/CN=client' ISSUER '/CN=authority' CIPHER 'TLS_AES_256_GCM_SHA384'"

              Expect.equal secured (Affected 0UL) "specific TLS account created"
              let _, granted = handle root "GRANT PROXY ON 'target'@'localhost' TO 'alice'@'%' WITH GRANT OPTION"
              Expect.equal granted (Affected 0UL) "proxy grant"
              snapshotNow dir store

              let reloaded = load dir

              let users =
                  rowsOf reloaded "mysql" "user" |> List.map (fun r -> r.[1]) |> List.sortBy string

              Expect.equal
                  users
                  [ VString "alice"; VString "root"; VString "secured"; VString "target" ]
                  "account rows survive"

              match handle (Fsdb.Session.create 2 reloaded) "SHOW CREATE USER 'secured'@'%'" |> snd with
              | ResultSet(_, [ [ Some ddl ] ]) ->
                  Expect.stringContains
                      ddl
                      "REQUIRE SUBJECT '/CN=client' ISSUER '/CN=authority' CIPHER 'TLS_AES_256_GCM_SHA384'"
                      "specific TLS attributes survive"
              | other -> failtestf "expected persisted TLS account, got %A" other

              match handle (Fsdb.Session.create 3 reloaded) "SHOW GRANTS FOR 'alice'@'%'" |> snd with
              | ResultSet(_, rows) ->
                  Expect.contains
                      (rows |> List.map (List.head >> Option.get))
                      "GRANT PROXY ON `target`@`localhost` TO `alice`@`%` WITH GRANT OPTION"
                      "proxy grant survives"
              | other -> failtestf "expected persisted proxy grant, got %A" other

          testCase "pre-proxy snapshots restore compatibility system catalogs"
          <| fun _ ->
              let dir = tempDataDir ()
              let removedTables =
                  [ "component"
                    "engine_cost"
                    "general_log"
                    "gtid_executed"
                    "help_topic"
                    "innodb_index_stats"
                    "innodb_table_stats"
                    "ndb_binlog_index"
                    "procs_priv"
                    "replication_asynchronous_connection_failover"
                    "replication_asynchronous_connection_failover_managed"
                    "replication_group_configuration_version"
                    "replication_group_member_actions"
                    "server_cost"
                    "slave_master_info"
                    "slave_relay_log_info"
                    "slave_worker_info"
                    "slow_log"
                    "time_zone_name" ]

              File.WriteAllBytes(snapshotPath dir, legacySnapshot "pre_proxy")

              let reloaded = load dir

              for table in removedTables do
                  match scanList reloaded "mysql" table with
                  | Ok(_, rows) ->
                      let expectedRows =
                          match table with
                          | "engine_cost" -> 2
                          | "replication_group_configuration_version" -> 1
                          | "replication_group_member_actions" -> 2
                          | "server_cost" -> 6
                          | _ -> 0

                      Expect.equal rows.Length expectedRows (table + " bootstrap rows restored")
                  | Error error -> failtestf "expected restored mysql.%s, got %A" table error

              match scanList reloaded "mysql" "proxies_priv" with
              | Ok(_, rows) ->
                  Expect.isTrue
                      (rows
                       |> List.exists (fun row ->
                           Fsdb.Engine.SystemCatalog.ProxyGrant.tryRead row
                           |> Option.exists (fun grant ->
                               grant.GranteeName = "root"
                               && grant.GranteeHost = "%"
                               && grant.ProxiedName = ""
                               && grant.ProxiedHost = "")))
                      "pre-proxy snapshots recover bootstrap proxy authority"
              | Error error -> failtestf "expected restored mysql.proxies_priv, got %A" error

          testCase "current snapshots preserve a revoked bootstrap proxy grant"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              truncate store "mysql" "proxies_priv" |> ignore
              snapshotNow dir store

              let reloaded = load dir

              match scanList reloaded "mysql" "proxies_priv" with
              | Ok(_, rows) -> Expect.isEmpty rows "the intentional revoke survives restart"
              | Error error -> failtestf "expected mysql.proxies_priv, got %A" error

          testCase "SERVER DDL replays through the WAL"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store
              let root = Fsdb.Session.create 7001 store

              let root, created =
                  handle
                      root
                      "CREATE SERVER durable FOREIGN DATA WRAPPER mysql OPTIONS (HOST 'before', DATABASE 'app', PORT 3306)"

              Expect.equal created (Affected 0UL) "created"
              let _, altered = handle root "ALTER SERVER durable OPTIONS (HOST 'after')"
              Expect.equal altered (Affected 0UL) "altered"

              let reloaded = load dir

              match scanList reloaded "mysql" "servers" with
              | Ok(_, [ row ]) ->
                  Expect.equal
                      (row |> Array.map toText |> Array.toList)
                      [ Some "durable"
                        Some "after"
                        Some "app"
                        Some ""
                        Some ""
                        Some "3306"
                        Some ""
                        Some "mysql"
                        Some "" ]
                      "created and altered row"
              | other -> failtestf "expected one recovered mysql.servers row, got %A" other

          testCase "CREATE USER / SET PASSWORD / DROP USER mutations replay from the WAL"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store

              let options =
                  { AccountOptions.empty with
                      TlsRequirement = Some RequireSsl
                      ResourceLimits =
                        { AccountOptions.empty.ResourceLimits with
                            MaxQueriesPerHour = Some 11u
                            MaxUserConnections = Some 2u }
                      PasswordExpiration = Some(ExpirePasswordAfterDays 30us)
                      PasswordHistory = Some(RetainPasswordHistory 2us)
                      PasswordReuse = Some(ForbidPasswordReuseForDays 7us)
                      CurrentPassword = Some RequireCurrentPassword
                      Locked = Some true
                      Attribute = Some(AccountAttributeJson "{\"team\":\"storage\"}") }

              Fsdb.Auth.createUserWithOptions store "alice" "%" (Some "pw1") options |> ignore
              Fsdb.Auth.createUser store "alice" "localhost" (Some "local") |> ignore
              Fsdb.Auth.createUser store "bob" "%" None |> ignore
              Fsdb.Auth.setPassword store "alice" "%" "pw2" |> ignore
              Fsdb.Auth.dropUser store "bob" "%" |> ignore

              let reloaded = load dir

              match Fsdb.Auth.tryUserRow reloaded "alice" with
              | Some(cols, row) ->
                  let plugin = Fsdb.Auth.storedAuthenticationPlugin cols row
                  Expect.equal plugin Fsdb.Authentication.CachingSha2Password "replayed plugin"
                  Expect.isTrue
                      (Fsdb.Authentication.verifyPassword plugin (Fsdb.Auth.storedPasswordHash cols row) "pw2")
                      "replayed alice with her updated hash"
                  Expect.equal (Fsdb.Auth.accountTlsRequirement cols row) RequireSsl "replayed TLS requirement"
                  Expect.isTrue (Fsdb.Auth.isAccountLocked cols row) "replayed account lock"
                  let limits = Fsdb.Auth.accountLimits cols row
                  Expect.equal limits.MaxQuestions 11u "replayed query limit"
                  Expect.equal limits.MaxUserConnections 2u "replayed connection limit"
                  Expect.equal
                      (Fsdb.Auth.accountAttributeText cols row)
                      (Some "{\"team\": \"storage\"}")
                      "replayed account attribute"

                  match Fsdb.Auth.renderCreateUserForAccount reloaded (Fsdb.Auth.account "alice" "%") with
                  | Ok(_, ddl) ->
                      Expect.stringContains ddl "PASSWORD EXPIRE INTERVAL 30 DAY" "replayed password lifetime"
                      Expect.stringContains ddl "PASSWORD HISTORY 2" "replayed history policy"
                      Expect.stringContains ddl "PASSWORD REUSE INTERVAL 7 DAY" "replayed reuse policy"
                      Expect.stringContains ddl "PASSWORD REQUIRE CURRENT" "replayed current-password policy"
                  | Error error -> failtestf "expected SHOW CREATE USER state, got %A" error

                  match scanList reloaded "mysql" "password_history" with
                  | Ok(_, rows) -> Expect.equal rows.Length 2 "current and previous password hashes replay"
                  | Error error -> failtestf "expected replayed password history, got %A" error
              | None -> failtest "expected alice to survive the reload"

              match Fsdb.Auth.tryUserRowForAccount reloaded (Fsdb.Auth.account "alice" "localhost") with
              | Some(cols, row) ->
                  let plugin = Fsdb.Auth.storedAuthenticationPlugin cols row
                  Expect.isTrue
                      (Fsdb.Authentication.verifyPassword plugin (Fsdb.Auth.storedPasswordHash cols row) "local")
                      "replayed localhost account separately"
              | None -> failtest "expected localhost alice to survive the reload"

              Expect.isNone (Fsdb.Auth.tryUserRow reloaded "bob") "bob's replayed drop stuck"

          testCase "GRANT/REVOKE mutations to mysql.db and tables_priv replay from the WAL"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store

              let session = Fsdb.Session.create 1 store
              let session, _ = handle session "CREATE DATABASE shop"
              let _, _ = handle session "CREATE TABLE shop.orders (id INT, note TEXT)"

              Fsdb.Auth.createUser store "worker" "%" None |> ignore
              Fsdb.Auth.grant store [ "SELECT"; "UPDATE" ] (Fsdb.Auth.OnDb "shop") [ "worker", "%" ] false |> ignore
              Fsdb.Auth.grant store [ "DELETE" ] (Fsdb.Auth.OnTable("shop", "orders")) [ "worker", "%" ] false |> ignore
              Fsdb.Auth.grant store [ "INSERT" ] (Fsdb.Auth.OnDb "shop") [ "worker", "%" ] false |> ignore
              Fsdb.Auth.revoke store [ "UPDATE" ] (Fsdb.Auth.OnDb "shop") [ "worker", "%" ] |> ignore
              Fsdb.Auth.grant store [ "BACKUP_ADMIN" ] Fsdb.Auth.Global [ "worker", "%" ] true |> ignore

              Fsdb.Auth.grantSpecifications
                  store
                  [ { Name = "SELECT"; Columns = [ "id" ] } ]
                  (Fsdb.Auth.OnTable("shop", "orders"))
                  [ "worker", "%" ]
                  false
              |> ignore

              let assertRecovered label recovered =
                  match Fsdb.Auth.renderGrants recovered "worker" with
                  | Ok(_, lines) ->
                      Expect.equal
                          lines
                          [ "GRANT USAGE ON *.* TO `worker`@`%`"
                            "GRANT BACKUP_ADMIN ON *.* TO `worker`@`%` WITH GRANT OPTION"
                            "GRANT SELECT, INSERT ON `shop`.* TO `worker`@`%`"
                            "GRANT DELETE, SELECT (`id`) ON `shop`.`orders` TO `worker`@`%`" ]
                          (label + " grants minus the revoked UPDATE")
                  | Error e -> failtestf "expected worker's grants after %s, got %A" label e

              let replayed = load dir
              assertRecovered "WAL replay" replayed
              snapshotNow dir replayed
              assertRecovered "snapshot recovery" (load dir)

          testCase "role graph and default roles survive WAL and snapshot recovery"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store

              for name in [ "reader"; "parent"; "alice" ] do
                  Fsdb.Auth.createUser store name "%" None |> ignore

              Fsdb.Auth.grant store [ "SELECT" ] (Fsdb.Auth.OnDb "role_db") [ "reader", "%" ] false |> ignore
              Fsdb.Auth.grantRoles store [ "reader", "%" ] [ "parent", "%" ] false |> ignore
              Fsdb.Auth.grantRoles store [ "parent", "%" ] [ "alice", "%" ] true |> ignore
              Fsdb.Auth.setDefaultRoles store (NamedRoles [ "parent", "%" ]) [ "alice", "%" ] |> ignore

              let assertRecovered label recovered =
                  let alice = Fsdb.Auth.account "alice" "%"
                  let parent = Fsdb.Auth.account "parent" "%"

                  Expect.equal
                      (Fsdb.Auth.defaultRolesForAccount recovered alice)
                      [ parent ]
                      (label + " default role")

                  match Fsdb.Auth.renderGrantsForAccountUsing recovered alice (Some [ parent ]) with
                  | Ok(_, lines) ->
                      Expect.contains
                          lines
                          "GRANT SELECT ON `role_db`.* TO `alice`@`%`"
                          (label + " inherited grant")
                  | Error error -> failtestf "%s role rendering failed: %A" label error

              let replayed = load dir
              assertRecovered "WAL" replayed
              snapshotNow dir replayed
              assertRecovered "snapshot" (load dir)

          testCase "dynamic privilege bootstrap migrates legacy snapshots without undoing current revokes"
          <| fun _ ->
              let legacyDir = tempDataDir ()
              File.WriteAllBytes(snapshotPath legacyDir, legacySnapshot "pre_dynamic")

              let migrated = load legacyDir
              Expect.isTrue
                  (Fsdb.Auth.hasDynamicPrivilege migrated (Fsdb.Auth.account "root" "%") "XA_RECOVER_ADMIN")
                  "pre-dynamic snapshot receives the bootstrap grants"

              let currentDir = tempDataDir ()
              let current = create ()
              Fsdb.Auth.revoke current [ "XA_RECOVER_ADMIN" ] Fsdb.Auth.Global [ "root", "%" ] |> ignore
              snapshotNow currentDir current

              let reloaded = load currentDir
              Expect.isFalse
                  (Fsdb.Auth.hasDynamicPrivilege reloaded (Fsdb.Auth.account "root" "%") "XA_RECOVER_ADMIN")
                  "current snapshot preserves an explicit revoke"

          testCase "a snapshot written without the mysql schema gets it re-seeded on load"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = create ()
              // Simulate a pre-feature snapshot: drop mysql from the catalog
              // before writing it out.
              store.Databases.TryRemove "mysql" |> ignore
              snapshotNow dir store

              let reloaded = load dir
              Expect.isTrue (databaseExists reloaded "mysql") "mysql re-seeded"

              let users = rowsOf reloaded "mysql" "user" |> List.map (fun r -> r.[1])
              Expect.equal users [ VString "root" ] "bootstrap root row present"

          testCase "Generated foreign-key indexes survive WAL and snapshot recovery"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store
              let mutable session = Fsdb.Session.create 1 store
              for sql in
                  [ "CREATE TABLE parent(n INT PRIMARY KEY)"
                    "CREATE TABLE child(a INT,b INT,FOREIGN KEY(a) REFERENCES parent(n))"
                    "ALTER TABLE child ADD FOREIGN KEY key_label(b) REFERENCES parent(n)" ] do
                  let next, result = handle session sql
                  session <- next
                  Expect.isNone (errorInfo result) sql
              let verify store =
                  match tableSnapshot store defaultDatabase "child" with
                  | Error error -> failtestf "expected recovered child table, got %A" error
                  | Ok table ->
                      Expect.equal (table.Indexes |> List.map _.Name) [ "a"; "key_label" ] "resolved backing indexes"
                      Expect.equal (table.ForeignKeys |> List.map _.Name) [ "child_ibfk_1"; "child_ibfk_2" ] "independent constraint names"
              verify store
              let recovered = load dir
              verify recovered
              snapshotNow dir recovered
              verify (load dir)

          testCase "UPDATE function writes recover with their invoking statement"
          <| fun _ ->
              for finish in [ None; Some "COMMIT"; Some "ROLLBACK" ] do
                  let dir = tempDataDir ()
                  let store = load dir
                  attach dir store
                  let mutable session = { Fsdb.Session.create 1 store with Database = Some "fsdb" }
                  let run sql =
                      let next, result = handle session sql
                      session <- next
                      result
                  for sql in
                      [ "CREATE TABLE parent(n INT PRIMARY KEY)"
                        "INSERT INTO parent VALUES(1),(2)"
                        "CREATE TABLE child(id INT PRIMARY KEY,n INT,CONSTRAINT fk FOREIGN KEY(n) REFERENCES parent(n))"
                        "INSERT INTO child VALUES(1,1),(2,1),(3,1)"
                        "CREATE FUNCTION promote_parent() RETURNS INT DETERMINISTIC MODIFIES SQL DATA BEGIN UPDATE parent SET n=3 WHERE n=2; RETURN 3; END" ] do
                      Expect.isNone (run sql |> errorInfo) sql
                  if finish.IsSome then Expect.equal (run "START TRANSACTION") (Affected 0UL) "begin"
                  Expect.equal (run "UPDATE IGNORE child SET n=promote_parent()") (Affected 3UL) "update"
                  finish |> Option.iter (fun sql -> Expect.equal (run sql) (Affected 0UL) "finish")
                  let parent, child = if finish = Some "ROLLBACK" then "2", "1" else "3", "3"
                  let verify recovered =
                      let reader = Fsdb.Session.create 2 recovered
                      Expect.equal (handle reader "SELECT * FROM parent ORDER BY n" |> snd)
                          (ResultSet([ "n" ], [ [ Some "1" ]; [ Some parent ] ])) "function write recovers"
                      Expect.equal (handle reader "SELECT n FROM child ORDER BY id" |> snd)
                          (ResultSet([ "n" ], List.replicate 3 [ Some child ])) "outer writes recover"
                  verify store
                  let reloaded = load dir
                  verify reloaded
                  snapshotNow dir reloaded
                  verify (load dir)

          testCase "stored routines and events survive WAL and snapshot recovery"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store
              let session = { Fsdb.Session.create 1 store with Database = Some "fsdb" }

              let session, result = handle session "SET NAMES latin1 COLLATE latin1_bin"
              Expect.equal result (Affected 0UL) "set routine charset"
              let session, result = handle session "SET SESSION sql_mode=''"
              Expect.equal result (Affected 0UL) "set routine sql_mode"

              match
                  handle
                      session
                      "CREATE PROCEDURE topics(IN num INT) SQL SECURITY INVOKER BEGIN DECLARE doubled INT DEFAULT num * 2; SELECT doubled; END"
                  |> snd
              with
              | Affected 0UL -> ()
              | other -> failtestf "expected procedure creation, got %A" other

              match
                  handle
                      session
                      "CREATE FUNCTION doubled(value INT) RETURNS INT DETERMINISTIC RETURN value * 2"
                  |> snd
              with
              | Affected 0UL -> ()
              | other -> failtestf "expected function creation, got %A" other

              match
                  handle
                      session
                      "CREATE EVENT durable_event ON SCHEDULE EVERY 1 DAY ON COMPLETION PRESERVE DISABLE COMMENT 'durable' DO SELECT 1"
                  |> snd
              with
              | Affected 0UL -> ()
              | other -> failtestf "expected event creation, got %A" other

              for sql in
                  [ "ALTER PROCEDURE topics COMMENT 'persisted procedure' READS SQL DATA"
                    "ALTER FUNCTION doubled COMMENT 'persisted function' NO SQL" ] do
                  Expect.equal (handle session sql |> snd) (Affected 0UL) "routine alteration persisted"

              let expectCharacteristics session context =
                  let result = handle session "SELECT ROUTINE_NAME,ROUTINE_COMMENT,SQL_DATA_ACCESS FROM information_schema.routines WHERE ROUTINE_SCHEMA='fsdb' ORDER BY ROUTINE_NAME" |> snd
                  Expect.equal result
                      (ResultSet(["ROUTINE_NAME"; "ROUTINE_COMMENT"; "SQL_DATA_ACCESS"],
                          [[Some "doubled"; Some "persisted function"; Some "NO SQL"]
                           [Some "topics"; Some "persisted procedure"; Some "READS SQL DATA"]])) context

              let reloaded = load dir
              let recovered = { Fsdb.Session.create 2 reloaded with Database = Some "fsdb" }

              let expectParameters session context =
                  match
                      handle
                          session
                          "SELECT specific_name,ordinal_position,parameter_name FROM information_schema.parameters WHERE specific_schema='fsdb' ORDER BY specific_name,ordinal_position"
                      |> snd
                  with
                  | ResultSet(_, rows) ->
                      Expect.equal
                          rows
                          [ [ Some "doubled"; Some "0"; None ]
                            [ Some "doubled"; Some "1"; Some "value" ]
                            [ Some "topics"; Some "1"; Some "num" ] ]
                          context
                  | other -> failtestf "expected recovered parameter metadata, got %A" other

              match handle recovered "SHOW CREATE PROCEDURE topics" |> snd with
              | ResultSet(_, [ [ Some "topics"; Some ""; Some ddl; Some "latin1"; Some "latin1_bin"; Some "utf8mb4_0900_ai_ci" ] ]) ->
                  Expect.stringContains ddl "PROCEDURE `topics`(IN num INT)\n    READS SQL DATA\n    SQL SECURITY INVOKER" "signature recovered"
              | other -> failtestf "expected recovered procedure metadata, got %A" other

              expectParameters recovered "WAL retains routine parameters"
              expectCharacteristics recovered "WAL retains altered characteristics"

              match handle recovered "CALL topics(6)" |> snd with
              | MultipleResults [ (ResultSet([ "doubled" ], [ [ Some "12" ] ]), _); (Affected 0UL, []) ] -> ()
              | other -> failtestf "expected recovered compound procedure execution, got %A" other

              match handle recovered "SELECT doubled(7)" |> snd with
              | ResultSet(_, [ [ Some "14" ] ]) -> ()
              | other -> failtestf "expected recovered stored function execution, got %A" other

              match handle recovered "SHOW CREATE EVENT durable_event" |> snd with
              | ResultSet(_, [ [ Some "durable_event"; Some ""; Some "SYSTEM"; Some ddl; Some "latin1"; Some "latin1_bin"; _ ] ]) ->
                  Expect.stringContains ddl "ON COMPLETION PRESERVE DISABLE COMMENT 'durable'" "event metadata recovered"
              | other -> failtestf "expected recovered event metadata, got %A" other

              snapshotNow dir reloaded

              let snapshotted = load dir
              let recovered = { Fsdb.Session.create 3 snapshotted with Database = Some "fsdb" }

              expectParameters recovered "snapshot retains routine parameters"
              expectCharacteristics recovered "snapshot retains altered characteristics"

              match handle recovered "SELECT doubled(9)" |> snd with
              | ResultSet(_, [ [ Some "18" ] ]) -> ()
              | other -> failtestf "expected snapshotted stored function execution, got %A" other

              match handle recovered "SHOW CREATE EVENT durable_event" |> snd with
              | ResultSet(_, [ [ Some "durable_event"; _; _; Some ddl; _; _; _ ] ]) ->
                  Expect.stringContains ddl "COMMENT 'durable'" "snapshotted event metadata recovered"
              | other -> failtestf "expected snapshotted event metadata, got %A" other

          testCase "ngram parser and postings survive WAL and snapshot recovery"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store
              let session = Fsdb.Session.create 1 store
              for sql in
                  [ "CREATE TABLE docs(id INT PRIMARY KEY, body TEXT, FULLTEXT KEY ft(body) WITH PARSER ngram)"
                    "INSERT INTO docs VALUES(1,'生日快乐'),(2,'生日')" ] do
                  match handle session sql |> snd with
                  | Affected _ -> ()
                  | other -> failtestf "expected successful %s, got %A" sql other
              let verify recovered =
                  let session = Fsdb.Session.create 2 recovered
                  match handle session "SELECT id FROM docs WHERE MATCH(body) AGAINST('生日快乐' IN BOOLEAN MODE) ORDER BY id" |> snd with
                  | ResultSet(_, rows) -> Expect.equal rows [ [ Some "1" ] ] "recovered phrase postings"
                  | other -> failtestf "expected recovered matches, got %A" other
                  match handle session "SHOW CREATE TABLE docs" |> snd with
                  | ResultSet(_, [ [ _; Some ddl ] ]) ->
                      Expect.stringContains ddl "WITH PARSER `ngram`" "recovered parser identity"
                  | other -> failtestf "expected recovered DDL, got %A" other
              let recovered = load dir
              verify recovered
              snapshotNow dir recovered
              load dir |> verify

          testCase "prepared XA word publication preserves historical bounds after restart"
          <| fun _ ->
              for preparedMinimum, currentMinimum in [ 1, 3; 3, 1 ] do
                  for checkpoint in [ false; true ] do
                      for updateExisting in [ false; true ] do
                          let dir = tempDataDir ()
                          let lengths minimum: Fsdb.StorageOptions.WordLengths = { Minimum = minimum; Maximum = 84 }
                          let recover minimum =
                              let store = load dir
                              configureFullTextWordLengths (lengths minimum) store
                              store
                          let store = recover preparedMinimum
                          attach dir store
                          let execute session sql =
                              let next, result = handle session sql
                              TestSupport.Sql.expectOk result sql
                              next
                          let session = Fsdb.Session.create 1 store
                          let session = execute session "CREATE TABLE docs(id INT PRIMARY KEY,body TEXT,FULLTEXT ft(body))"
                          let session = execute session "INSERT INTO docs VALUES(1,'xy')"
                          let insert = "INSERT INTO docs VALUES(2,'zzzz')"
                          let session = if updateExisting then execute session insert else session
                          let session = execute session "XA START 'word-lengths'"
                          let session = if updateExisting then session else execute session insert
                          let session = execute session "UPDATE docs SET body='xy' WHERE id=2"
                          let session = execute session "XA END 'word-lengths'"
                          execute session "XA PREPARE 'word-lengths'" |> ignore
                          if checkpoint then snapshotNow dir store
                          let recovered = recover currentMinimum
                          attach dir recovered
                          let session = Fsdb.Session.create 2 recovered
                          let session = execute session "INSERT INTO docs VALUES(3,'xy')"
                          let session = execute session "XA COMMIT 'word-lengths'"
                          execute session "INSERT INTO docs VALUES(4,'xy')" |> ignore
                          let verify (store: Store) =
                              let table = store.Catalog.[defaultDatabase].["docs"]
                              let index = table.FullTextIndexes.["ft"]
                              let secondId = table.RowsArray.Indexed |> Seq.find (fun (_, row) -> row.[0] = VInt 2L) |> fst
                              Expect.equal (Fsdb.FullText.documentTokenizer secondId index) (Some(Fsdb.FullText.Words(lengths preparedMinimum))) "prepared write retains its rules"
                              Expect.equal (Fsdb.FullText.activeTokenizer index) (Fsdb.FullText.Words(lengths currentMinimum)) "new writes retain startup rules"
                              let matches = Fsdb.FullText.naturalScores index "xy" |> Map.keys |> Seq.map (fun id -> table.RowsArray.TryFind id |> Option.get |> Array.head) |> Seq.sort |> Seq.toList
                              let expected = if preparedMinimum = 1 then [ VInt 1L; VInt 2L ] else [ VInt 3L; VInt 4L ]
                              Expect.equal matches expected "publication and recovery agree"
                          verify recovered
                          recover currentMinimum |> verify
                          snapshotNow dir recovered
                          recover currentMinimum |> verify

          testCase "prepared XA ngram publication agrees with recovery after size changes"
          <| fun _ ->
              let scenarios =
                  [ for preparedSize, currentSize in [ 2, 3; 3, 2 ] do
                        for checkpoint in [ false; true ] do
                            for updateExisting in [ false; true ] do
                                yield preparedSize, currentSize, checkpoint, updateExisting ]
              for preparedSize, currentSize, checkpoint, updateExisting in scenarios do
                  let context = sprintf "size %d -> %d, checkpoint=%b, update=%b" preparedSize currentSize checkpoint updateExisting
                  let dir = tempDataDir ()
                  let store = load dir
                  configureNgramTokenSize preparedSize store
                  attach dir store
                  let execute session sql =
                      let next, result = handle session sql
                      TestSupport.Sql.expectOk result (context + ": " + sql)
                      next
                  let session = Fsdb.Session.create 1 store
                  let session = execute session "CREATE TABLE docs(id INT PRIMARY KEY,body TEXT,FULLTEXT KEY ft(body) WITH PARSER ngram,FULLTEXT KEY words(body))"
                  let session = execute session "INSERT INTO docs VALUES(1,'生日快乐')"
                  let insert = "INSERT INTO docs VALUES(2,'中文检索')"
                  let session = if updateExisting then execute session insert else session
                  let session = execute session "XA START 'ngram'"
                  let session = if updateExisting then session else execute session insert
                  let session = execute session "UPDATE docs SET body='生日快乐' WHERE id=2"
                  let session = execute session "XA END 'ngram'"
                  execute session "XA PREPARE 'ngram'" |> ignore
                  if checkpoint then snapshotNow dir store
                  let recover () =
                      let recovered = load dir
                      configureNgramTokenSize currentSize recovered
                      recovered
                  let recovered = recover ()
                  attach dir recovered
                  let session = Fsdb.Session.create 2 recovered
                  let session = execute session "INSERT INTO docs VALUES(3,'生日快乐')"
                  let session = execute session "XA COMMIT 'ngram'"
                  execute session "INSERT INTO docs VALUES(4,'生日快乐')" |> ignore
                  let verify (store: Store) =
                      let table = store.Catalog.[defaultDatabase].["docs"]
                      let index = table.FullTextIndexes.["ft"]
                      let secondId = table.RowsArray.Indexed |> Seq.find (fun (_, row) -> row.[0] = VInt 2L) |> fst
                      Expect.equal (Fsdb.FullText.documentTokenizer secondId index) (Some(Fsdb.FullText.Ngrams preparedSize)) context
                      Expect.equal (Fsdb.FullText.activeTokenizer index) (Fsdb.FullText.Ngrams currentSize) context
                      Expect.equal (Fsdb.FullText.documentTokenizer secondId table.FullTextIndexes.["words"]) (Some Fsdb.FullText.defaultTokenizer) context
                      let matches size =
                          let term = if size = 3 then "生日快" else "生日"
                          let queryIndex = Fsdb.FullText.withTokenizer (Fsdb.FullText.Ngrams size) index
                          Fsdb.FullText.naturalScores queryIndex term
                          |> Map.keys
                          |> Seq.map (fun rowId -> table.RowsArray.TryFind rowId |> Option.get |> Array.head)
                          |> Seq.sort |> Seq.toList
                      Expect.equal (matches currentSize) [ VInt 3L; VInt 4L ] context
                      Expect.equal (matches preparedSize) [ VInt 1L; VInt 2L ] context
                  verify recovered
                  let replayed = recover ()
                  verify replayed
                  snapshotNow dir replayed
                  recover () |> verify

          testCase "WAL retains the ngram tokenizer used by committed writes"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store
              let mutable session = Fsdb.Session.create 1 store
              let execute sql =
                  let next, result = handle session sql
                  session <- next
                  result
              execute "CREATE TABLE docs(id INT PRIMARY KEY AUTO_INCREMENT,body TEXT,FULLTEXT KEY ft(body) WITH PARSER ngram)" |> ignore
              execute "INSERT INTO docs VALUES(1,'生日快乐'),(2,'生日')" |> ignore
              configureNgramTokenSize 3 store
              session <- Fsdb.Session.create 2 store
              let observed = ResizeArray<CommitEvent>()
              store.OnCommit.Add observed.Add
              for sql in [ "START TRANSACTION"; "INSERT INTO docs(body) VALUES('生日快乐')"; "COMMIT" ] do
                  execute sql |> ignore
              for sql in [ "START TRANSACTION"; "INSERT INTO docs(body) VALUES('uncommitted')"; "ROLLBACK" ] do
                  execute sql |> ignore
              execute "CREATE TABLE created_at_three(body TEXT,FULLTEXT KEY ft(body) WITH PARSER ngram)" |> ignore
              execute "INSERT INTO created_at_three VALUES('生日快乐')" |> ignore
              execute "CREATE TEMPORARY TABLE temporary_rows(id INT)" |> ignore
              execute "INSERT INTO temporary_rows VALUES(1)" |> ignore
              let rec hasContext = function
                  | WithNgramTokenSize _ -> true
                  | TransactionCommitted events -> events |> List.exists hasContext
                  | _ -> false
              Expect.isNonEmpty observed "observer receives logical events"
              Expect.isFalse (observed |> Seq.exists hasContext) "indexing context remains private to durable events"
              let verify (recovered: Store) =
                  let table = recovered.Catalog.[defaultDatabase].["docs"]
                  let index = table.FullTextIndexes.["ft"] |> Fsdb.FullText.withTokenizer (Fsdb.FullText.Ngrams 3)
                  let actual = Fsdb.FullText.naturalScores index "生日快" |> Map.keys |> Seq.toList
                  let third = table.RowsArray.Indexed |> Seq.find (fun (_, row) -> row.[0] = VInt 3L) |> fst
                  Expect.equal actual [ third ] "WAL replay retains each write's tokenizer"
                  let createdIndex = recovered.Catalog.[defaultDatabase].["created_at_three"].FullTextIndexes.["ft"] |> Fsdb.FullText.withTokenizer (Fsdb.FullText.Ngrams 3)
                  Expect.equal (Fsdb.FullText.naturalScores createdIndex "生日快" |> Map.count) 1 "DDL and inserts retain indexing context"
                  Expect.isFalse (recovered.Catalog.[defaultDatabase].ContainsKey "temporary_rows") "temporary-table events remain filtered"
              verify store
              let recovered = load dir
              verify recovered
              snapshotNow dir recovered
              load dir |> verify

          testCase "snapshots retain mixed ngram document tokenizers"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              let session = Fsdb.Session.create 1 store
              handle session "CREATE TABLE docs(id INT PRIMARY KEY,body TEXT,FULLTEXT KEY z_ngram(body) WITH PARSER ngram,FULLTEXT KEY a_words(body))" |> ignore
              handle session "INSERT INTO docs VALUES(1,'生日快乐'),(2,'生日')" |> ignore
              let table = store.Catalog.[defaultDatabase].["docs"]
              let changed =
                  { table with FullTextIndexes = table.FullTextIndexes |> Map.change "z_ngram" (Option.map (Fsdb.FullText.withTokenizer (Fsdb.FullText.Ngrams 3))) }
              setCatalog store (store.Catalog |> Map.add defaultDatabase (store.Catalog.[defaultDatabase] |> Map.add "docs" changed))
              handle session "INSERT INTO docs VALUES(3,'生日快乐')" |> ignore
              let verify (recovered: Store) =
                  let index = recovered.Catalog.[defaultDatabase].["docs"].FullTextIndexes.["z_ngram"] |> Fsdb.FullText.withTokenizer (Fsdb.FullText.Ngrams 3)
                  let matches = Fsdb.FullText.naturalScores index "生日快" |> Map.keys |> Seq.toList
                  let third = recovered.Catalog.[defaultDatabase].["docs"].RowsArray.Indexed |> Seq.find (fun (_, row) -> row.[0] = VInt 3L) |> fst
                  Expect.equal matches [ third ] "historical size-2 rows stay distinct from size-3 rows"
              verify store
              snapshotNow dir store
              let recovered = load dir
              verify recovered
              snapshotNow dir recovered
              let checkpointed = load dir
              verify checkpointed
              attach dir checkpointed
              let session = Fsdb.Session.create 2 checkpointed
              Expect.equal (handle session "INSERT INTO docs VALUES(4,'生日快乐')" |> snd) (Affected 1UL) "WAL tail insert"
              let replayed = load dir
              verify replayed
              Expect.equal replayed.Catalog.[defaultDatabase].["docs"].RowsArray.Length 4 "WAL tail survives recovery"

          testCase "cached ngram term order survives checkpoints and WAL replay"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store
              let session = Fsdb.Session.create 1 store
              let execute sql = handle session sql |> ignore
              execute "CREATE TABLE docs(id INT PRIMARY KEY,body TEXT,FULLTEXT KEY ft(body) WITH PARSER ngram) COLLATE=utf8mb4_bin"
              execute "INSERT INTO docs VALUES(1,'東京 東北 東京'),(3,'大阪')"
              execute "DELETE FROM docs WHERE id=3"
              snapshotNow dir store
              execute "INSERT INTO docs VALUES(2,'東海'),(4,'札幌'),(3,'大阪')"
              let check (current: Store) =
                  let table = current.Catalog.[defaultDatabase].["docs"]
                  let first = table.RowsArray.Indexed |> Seq.find (fun (_, row) -> row.[0] = VInt 1L) |> fst
                  let score = Fsdb.FullText.booleanScores table.FullTextIndexes.["ft"] "東*" |> Map.find first
                  Expect.floatClose Accuracy.high score 0.031219376251101494 "the deleted term still influences the lookup after recovery"
              check store
              let replayed = load dir
              check replayed
              snapshotNow dir replayed
              load dir |> check

          testCase "only committed documents affect the cached ngram lookup order"
          <| fun _ ->
              for concurrent in [ false; true ] do
                  let dir = tempDataDir ()
                  let store = load dir
                  attach dir store
                  let mutable session = Fsdb.Session.create 1 store
                  let execute sql =
                      let updated, result = handle session sql
                      session <- updated
                      match result with
                      | Err(code, message) -> failtestf "%s failed with %d: %s" sql code message
                      | _ -> ()

                  execute "CREATE TABLE docs(id INT PRIMARY KEY,body TEXT,flag INT DEFAULT 0,FULLTEXT KEY ft(body) WITH PARSER ngram) COLLATE=utf8mb4_bin"
                  execute "INSERT INTO docs(id,body) VALUES(1,'東京 東北 東京')"
                  snapshotNow dir store
                  execute "START TRANSACTION"
                  execute "INSERT INTO docs(id,body) VALUES(3,'大阪')"
                  execute "DELETE FROM docs WHERE id=3"
                  if concurrent then
                      let other = Fsdb.Session.create 2 store
                      Expect.equal (handle other "UPDATE docs SET flag=1 WHERE id=1" |> snd) (Affected 1UL) "the other session updated the table"
                  execute "COMMIT"
                  execute "INSERT INTO docs(id,body) VALUES(2,'東海'),(4,'札幌'),(3,'大阪')"

                  let check (current: Store) =
                      let table = current.Catalog.[defaultDatabase].["docs"]
                      let first = table.RowsArray.Indexed |> Seq.find (fun (_, row) -> row.[0] = VInt 1L) |> fst
                      let score = Fsdb.FullText.booleanScores table.FullTextIndexes.["ft"] "東*" |> Map.find first
                      Expect.floatClose Accuracy.high score 0.015609688125550747 "the transient term leaves no cache history"
                  check store
                  load dir |> check

          testCase "a clean close flushes ngram postings while a checkpoint preserves the cache"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store
              let execute current sql = handle (Fsdb.Session.create 1 current) sql |> snd
              execute store "CREATE TABLE docs(id INT PRIMARY KEY,body TEXT,FULLTEXT KEY ft(body) WITH PARSER ngram) COLLATE=utf8mb4_bin" |> ignore
              execute store "INSERT INTO docs VALUES(1,'東京'),(2,'東海'),(3,'大阪')" |> ignore
              let read current =
                  match execute current "SELECT id FROM docs WHERE MATCH(body) AGAINST('東京 東*' IN BOOLEAN MODE) ORDER BY id" with
                  | ResultSet(_, rows) -> rows
                  | other -> failtestf "unexpected ngram result: %A" other
              let fresh = [ [ Some "1" ] ]
              Expect.equal (read store) fresh "the prefix skips cached postings"
              Expect.equal (read (load dir)) fresh "WAL recovery preserves cached postings"
              snapshotNow dir store
              Expect.equal (read (load dir)) fresh "an ordinary checkpoint preserves cached postings"
              detach store

              let reopened = load dir
              Expect.equal (read reopened) [ [ Some "1" ]; [ Some "2" ] ] "clean close flushes previously cached postings"
              execute reopened "INSERT INTO docs VALUES(4,'東北'),(5,'東京 東海 東海')" |> ignore
              Expect.equal (read reopened) [ [ Some "1" ]; [ Some "2" ]; [ Some "5" ] ] "new writes enter the cache again"

          testCase "server-wide ngram pressure syncs the next committed indexed table only"
          <| fun _ ->
              let store = create ()
              store.FullTextCacheSize <- 50000
              store.FullTextTotalCacheSize <- 2000
              let execute session sql =
                  let next, result = handle session sql
                  TestSupport.Sql.expectOk result sql
                  next
              let session = execute (Fsdb.Session.create 1 store) "CREATE DATABASE peer"
              let createDocs table session =
                  let session = execute session $"CREATE TABLE {table}(id INT PRIMARY KEY,body TEXT,flag INT DEFAULT 0,FULLTEXT KEY ft(body) WITH PARSER ngram) COLLATE=utf8mb4_bin"
                  execute session $"INSERT INTO {table}(id,body) VALUES(1,'東京'),(2,'東海'),(3,'大阪')"
              let session = session |> createDocs "fsdb.docs" |> createDocs "peer.docs"
              let read table =
                  handle session $"SELECT id FROM {table} WHERE MATCH(body) AGAINST('東京 東*' IN BOOLEAN MODE) ORDER BY id" |> snd
              let cached = ResultSet([ "id" ], [ [ Some "1" ] ])

              sampleFullTextCachePressure store
              syncFullTextCachesUnderPressure store
              Expect.equal (read "fsdb.docs") cached "sampling alone does not sync an idle cache"

              let session = execute session "UPDATE fsdb.docs SET flag=1 WHERE id=1"
              let session = execute session "START TRANSACTION"
              let session = execute session "INSERT INTO fsdb.docs(id,body) VALUES(4,'東南')"
              let session = execute session "ROLLBACK"
              let session = execute session "START TRANSACTION"
              let session = execute session "INSERT INTO fsdb.docs(id,body) VALUES(4,'東南')"
              let session = execute session "DELETE FROM fsdb.docs WHERE id=4"
              let session = execute session "COMMIT"
              syncFullTextCachesUnderPressure store
              Expect.equal (read "fsdb.docs") cached "unindexed updates and transient inserts leave the cache alone"

              let session = execute session "START TRANSACTION"
              let session = execute session "INSERT INTO peer.docs(id,body) VALUES(4,'東南')"
              let session = execute session "COMMIT"
              syncFullTextCachesUnderPressure store
              Expect.equal (read "peer.docs") (ResultSet([ "id" ], [ [ Some "1" ]; [ Some "2" ]; [ Some "4" ] ])) "the committed search table syncs"
              Expect.equal (read "fsdb.docs") cached "the untouched database stays cached"

              sampleFullTextCachePressure store
              let session = execute session "INSERT INTO fsdb.docs(id,body) VALUES(4,'東南')"
              syncFullTextCachesUnderPressure store
              Expect.equal (read "fsdb.docs") cached "the remaining caches now fit under the total limit"

              let session = execute session "INSERT INTO peer.docs(id,body) VALUES(5,'東春 西風 南海')"
              sampleFullTextCachePressure store
              let session = execute session "DROP TABLE peer.docs"
              execute session "INSERT INTO fsdb.docs(id,body) VALUES(5,'東山')" |> ignore
              syncFullTextCachesUnderPressure store
              Expect.equal (read "fsdb.docs") cached "dropping a full-text table clears pressure"

          testCase "automatic ngram sync survives WAL replay and preserves serializable writes"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              store.FullTextCacheSize <- 5000
              attach dir store
              let execute session sql =
                  let next, result = handle session sql
                  TestSupport.Sql.expectOk result sql
                  next
              let session = Fsdb.Session.create 1 store
              let session = execute session "CREATE TABLE docs(id INT PRIMARY KEY,body TEXT,FULLTEXT KEY ft(body) WITH PARSER ngram) COLLATE=utf8mb4_bin"
              let session = execute session "CREATE TABLE notes(id INT PRIMARY KEY,n INT)"
              let session = execute session "INSERT INTO notes VALUES(1,0)"
              let session = execute session "INSERT INTO docs VALUES(1,'東京'),(2,'東海'),(3,'大阪'),(99,'東京 東北')"
              let session = execute session "DELETE FROM docs WHERE id=99"
              let index (current: Store) = current.Catalog.[defaultDatabase].["docs"].FullTextIndexes.["ft"]
              let read current =
                  handle (Fsdb.Session.create 2 current) "SELECT id FROM docs WHERE MATCH(body) AGAINST('東京 東*' IN BOOLEAN MODE) ORDER BY id"
                  |> snd
              let cached = ResultSet([ "id" ], [ [ Some "1" ] ])
              let flushed = ResultSet([ "id" ], [ [ Some "1" ]; [ Some "2" ] ])
              Expect.equal (read store) cached "the compound search skips the cached prefix"
              snapshotNow dir store
              let checkpoint = load dir
              Expect.equal (Fsdb.FullText.cacheBudget (index checkpoint)) (Fsdb.FullText.cacheBudget (index store)) "checkpoint restores the charge and active posting tails"

              let session = execute session "SET SESSION TRANSACTION ISOLATION LEVEL SERIALIZABLE"
              let session = execute session "START TRANSACTION"
              let session = execute session "UPDATE notes SET n=1 WHERE id=1"
              syncFullTextCachesUnderPressure store
              Expect.equal (read store) flushed "sync publishes committed cache contents"
              execute session "COMMIT" |> ignore
              Expect.equal (read store) flushed "the serializable commit preserves the sync boundary"

              let recovered = load dir
              Expect.equal (read recovered) flushed "WAL replay preserves the sync boundary"
              Expect.equal (Fsdb.FullText.cacheBudget (index recovered)).Bytes 0L "the synced cache is empty"
              Expect.equal (Fsdb.FullText.deletedPostings (index recovered)) (Fsdb.FullText.deletedPostings (index checkpoint)) "sync preserves deleted postings"
              let notes = handle (Fsdb.Session.create 3 recovered) "SELECT n FROM notes WHERE id=1" |> snd
              Expect.equal notes (ResultSet([ "n" ], [ [ Some "1" ] ])) "the serializable write survives recovery"

          testCase "word cache checkpoints preserve byte offsets and deleted document order"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store
              let execute current sql =
                  let _, result = handle (Fsdb.Session.create 1 current) sql
                  TestSupport.Sql.expectOk result sql
              let index (current: Store) = current.Catalog.[defaultDatabase].["docs"].FullTextIndexes.["ft"]
              let budget = index >> Fsdb.FullText.cacheBudget
              let tail spelling current = index current |> Fsdb.FullText.cachedPostingTail spelling |> Option.get
              let checkRelevance current =
                  let scores query =
                      Fsdb.FullText.booleanScores (index current) query |> Map.values |> Seq.exactlyOne
                  Expect.floatClose Accuracy.high (scores "archived") 0.0906190574169159 "the bare search counts the live posting"
                  Expect.floatClose Accuracy.high (scores "+archived") 1.885928302414186e-9 "the modified search counts the retained posting"
              let read current =
                  handle (Fsdb.Session.create 2 current) "SELECT id FROM docs WHERE MATCH(title,body) AGAINST('réseau' IN BOOLEAN MODE) ORDER BY id"
                  |> snd

              execute store "CREATE TABLE docs(id INT PRIMARY KEY,title TEXT,body TEXT,FULLTEXT KEY ft(title,body)) COLLATE=utf8mb4_bin"
              execute store "INSERT INTO docs VALUES(1,'réseau',CONCAT(REPEAT(' ',121),'réseau')),(2,'archived',''),(3,'x','')"
              execute store "DELETE FROM docs WHERE id IN (2,3)"
              Expect.equal (tail "réseau" store).UsedBytes 5L "the UTF-8 field gap needs a two-byte position delta"
              Expect.equal (tail "archived" store).LastDocument 2L "the removed term still occupies cache space"
              snapshotNow dir store
              let checkpoint = load dir
              Expect.equal (budget checkpoint) (budget store) "checkpoint restores the word posting tails"

              for current in [ store; checkpoint ] do
                  execute current "INSERT INTO docs VALUES(4,'réseau','archived')"
                  Expect.equal (tail "réseau" current).LastDocument 4L "even a deleted row without words consumed a document ID"
                  checkRelevance current
              Expect.equal (budget (load dir)) (budget checkpoint) "WAL replay appends at the checkpoint's next document ID"

              let expected = ResultSet([ "id" ], [ [ Some "1" ]; [ Some "4" ] ])
              Expect.equal (read store) expected "the word query sees both rows before sync"
              store.FullTextCacheSize <- 100
              syncFullTextCachesUnderPressure store
              Expect.equal (budget store).Bytes 0L "word postings clear on automatic sync"
              let recovered = load dir
              Expect.equal (budget recovered).Bytes 0L "WAL replay clears the same cache"
              Expect.equal (read recovered) expected "the word query sees both rows after replay"
              checkRelevance recovered

          testCase "committed deleted ngram frequencies survive replay and clean close until optimize"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store
              let execute session sql =
                  let next, result = handle session sql
                  TestSupport.Sql.expectOk result sql
                  next
              let session = Fsdb.Session.create 1 store
              let session = execute session "CREATE TABLE docs(id INT PRIMARY KEY,body TEXT,flag INT DEFAULT 0,FULLTEXT KEY ft(body) WITH PARSER ngram) COLLATE=utf8mb4_bin"
              let session = execute session "INSERT INTO docs(id,body) VALUES(1,'東京'),(2,'東海'),(3,'大阪'),(4,'札幌'),(99,'東京 東北')"
              snapshotNow dir store
              let session = execute session "START TRANSACTION"
              let session = execute session "UPDATE docs SET body='東京 東山' WHERE id=99"
              let session = execute session "DELETE FROM docs WHERE id=99"
              execute (Fsdb.Session.create 2 store) "UPDATE docs SET flag=1 WHERE id=4" |> ignore
              execute session "COMMIT" |> ignore

              let check expectedExact expectedPrefix compoundIds (current: Store) =
                  let table = current.Catalog.[defaultDatabase].["docs"]
                  let scores term =
                      Fsdb.FullText.booleanScores table.FullTextIndexes.["ft"] term
                      |> Map.toList
                      |> List.map (fun (rowId, rank) -> (table.RowsArray.TryFind rowId |> Option.get).[0], rank)
                  match scores "東京" with
                  | [ VInt 1L, score ] -> Expect.floatClose Accuracy.high score expectedExact "only the committed deletion affects the exact score"
                  | other -> failtestf "unexpected exact matches: %A" other
                  match scores "東*" with
                  | [ VInt 1L, first; VInt 2L, second ] ->
                      Expect.floatClose Accuracy.high first expectedPrefix "the prefix retains the original deleted grams"
                      Expect.floatClose Accuracy.high second expectedPrefix "both live rows use the same frequency"
                  | other -> failtestf "unexpected prefix matches: %A" other
                  Expect.equal (scores "東京 東*" |> List.map fst) compoundIds "the compound search visits flushed prefix postings"

              let withDeleted = check 0.0906190574169159 0.015609688125550747
              withDeleted [ VInt 1L ] store
              load dir |> withDeleted [ VInt 1L ]
              snapshotNow dir store
              load dir |> withDeleted [ VInt 1L ]
              detach store

              let reopened = load dir
              withDeleted [ VInt 1L; VInt 2L ] reopened
              attach dir reopened
              let session = execute (Fsdb.Session.create 3 reopened) "SET GLOBAL innodb_optimize_fulltext_only=ON"
              execute session "OPTIMIZE TABLE docs" |> ignore
              let purged = check 0.3624762296676636 0.0906190574169159 [ VInt 1L; VInt 2L ]
              purged reopened
              load dir |> purged

          testCase "clean close flushes committed ngrams while keeping a prepared branch pending"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store
              let execute session sql =
                  let next, result = handle session sql
                  TestSupport.Sql.expectOk result sql
                  next
              let session = Fsdb.Session.create 1 store
              let session = execute session "CREATE TABLE docs(id INT PRIMARY KEY,body TEXT,FULLTEXT KEY ft(body) WITH PARSER ngram) COLLATE=utf8mb4_bin"
              let session = execute session "INSERT INTO docs VALUES(1,'東京'),(2,'東海'),(3,'大阪')"
              let session = execute session "XA START 'pending-ngram'"
              let session = execute session "INSERT INTO docs VALUES(4,'東京'),(5,'東北')"
              let session = execute session "XA END 'pending-ngram'"
              execute session "XA PREPARE 'pending-ngram'" |> ignore
              detach store

              let recovered = load dir
              let session = Fsdb.Session.create 2 recovered
              let search session =
                  handle session "SELECT id FROM docs WHERE MATCH(body) AGAINST('東京 東*' IN BOOLEAN MODE) ORDER BY id"
                  |> snd
              Expect.equal (search session) (ResultSet([ "id" ], [ [ Some "1" ]; [ Some "2" ] ])) "only committed postings are visible"
              let session = execute session "XA COMMIT 'pending-ngram'"
              Expect.equal (search session) (ResultSet([ "id" ], [ [ Some "1" ]; [ Some "2" ]; [ Some "4" ] ])) "newly committed postings are cached"

          testCase "ngram posting flush positions survive checkpoints and WAL replay"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store
              let session = Fsdb.Session.create 1 store
              let execute sql = handle session sql |> snd
              execute "CREATE TABLE docs(id INT PRIMARY KEY,body TEXT,FULLTEXT KEY ft(body) WITH PARSER ngram) COLLATE=utf8mb4_bin" |> ignore
              execute "INSERT INTO docs VALUES(1,'東京'),(2,'東海'),(3,'大阪')" |> ignore
              let check expected (current: Store) =
                  let table = current.Catalog.[defaultDatabase].["docs"]
                  let ids =
                      Fsdb.FullText.booleanScores table.FullTextIndexes.["ft"] "東京 東*"
                      |> Map.keys
                      |> Seq.map (fun rowId -> (table.RowsArray.TryFind rowId |> Option.get).[0])
                      |> Seq.toList
                  Expect.equal ids (List.map VInt expected) "phrase sees only the flushed prefix postings"
              check [ 1L ] store
              snapshotNow dir store
              load dir |> check [ 1L ]
              execute "SET GLOBAL innodb_optimize_fulltext_only=ON" |> ignore
              execute "OPTIMIZE TABLE docs" |> ignore
              execute "INSERT INTO docs VALUES(4,'東北'),(5,'東京 東海 東海')" |> ignore
              check [ 1L; 2L; 5L ] store
              let replayed = load dir
              check [ 1L; 2L; 5L ] replayed
              snapshotNow dir replayed
              load dir |> check [ 1L; 2L; 5L ]

          testCase "bounded ngram ranks retain their cached segment after replay and checkpoints"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store
              let execute sql =
                  let result = handle (Fsdb.Session.create 1 store) sql |> snd
                  TestSupport.Sql.expectOk result sql
              let score current =
                  let sql =
                      "SELECT MATCH(body) AGAINST('+大阪 +東* +日日' IN BOOLEAN MODE) FROM docs WHERE id=88"
                  match handle (Fsdb.Session.create 2 current) sql |> snd with
                  | ResultSet(_, [ [ Some value ] ]) -> Double.Parse(value, Globalization.CultureInfo.InvariantCulture)
                  | result -> failtestf "unexpected bounded ngram score %A" result

              execute "CREATE TABLE docs(id INT PRIMARY KEY,body TEXT,FULLTEXT ft(body) WITH PARSER ngram) COLLATE=utf8mb4_bin"
              for first in 1 .. 30 .. 120 do
                  let values =
                      [ for id in first .. first + 29 do
                            let suffix = if id = 88 then " 東海 大阪" else ""
                            yield $"({id},CONCAT(REPEAT('日',2048),'{suffix}'))" ]
                      |> String.concat ","
                  execute ("INSERT INTO docs VALUES " + values)

              let expected = 683.1568603515625
              for current in [ store; load dir ] do
                  Expect.floatClose Accuracy.high (score current) expected "only the overlapping cached segment contributes"
              // The deleted row stays in the same physical segment and still contributes to its frequency.
              execute "DELETE FROM docs WHERE id=87"
              let scoreAfterDelete = score store
              let expectedAfterDelete = 2047.0 * log10(119.0 / 32.0) ** 2.0 + 2.0 * log10(119.0) ** 2.0
              Expect.floatClose Accuracy.medium scoreAfterDelete expectedAfterDelete "the segment still counts 32 postings"
              Expect.equal (score (load dir)) scoreAfterDelete "WAL replay retains the deleted posting in its segment"
              snapshotNow dir store
              Expect.equal (score (load dir)) scoreAfterDelete "checkpoint restores the cached segment boundaries"

          testCase "ngram posting bounds survive indexed updates and recovery"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store
              let session = Fsdb.Session.create 1 store
              handle session "CREATE TABLE docs(id INT PRIMARY KEY,body TEXT,FULLTEXT KEY ft(body) WITH PARSER ngram) COLLATE=utf8mb4_bin" |> ignore
              handle session "INSERT INTO docs VALUES(1,'서울역'),(2,'서울역'),(3,'快乐'),(4,'京都')" |> ignore
              let check expected (store: Store) =
                  let table = store.Catalog.[defaultDatabase].["docs"]
                  let ids =
                      Fsdb.FullText.booleanScores table.FullTextIndexes.["ft"] "+서울역 (+快乐 +京*)"
                      |> Map.keys
                      |> Seq.map (fun rowId -> (table.RowsArray.TryFind rowId |> Option.get).[0])
                      |> Seq.toList
                  Expect.equal ids expected "the required phrase uses the index's document order"
              check [] store
              snapshotNow dir store
              handle session "UPDATE docs SET body='서울역 서울역' WHERE id=1" |> ignore
              let expected = [ VInt 1L; VInt 2L ]
              check expected store
              handle session "ALTER TABLE docs COMMENT='indexed documents'" |> ignore
              check expected store
              let replayed = load dir
              check expected replayed
              snapshotNow dir replayed
              load dir |> check expected

          testCase "scheduled events execute after WAL recovery"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store
              let session = Fsdb.Session.create 1 store

              let apply session sql =
                  match handle session sql with
                  | next, Affected _ -> next
                  | _, result -> failtestf "expected %s to succeed, got %A" sql result

              let session = apply session "CREATE TABLE recovered_event_log (value INT)"

              let _ =
                  apply
                      session
                      "CREATE EVENT recovered_event ON SCHEDULE AT CURRENT_TIMESTAMP + INTERVAL 1 SECOND ON COMPLETION PRESERVE DO INSERT INTO recovered_event_log VALUES (1)"

              let recovered = load dir
              use scheduler = Fsdb.EventScheduler.acquire recovered Fsdb.Functions.empty
              let timer = System.Diagnostics.Stopwatch.StartNew()

              let eventRows () = TestSupport.Sql.rows recovered "SELECT value FROM recovered_event_log"
              let eventStatus () =
                  TestSupport.Sql.rows recovered "SELECT status,last_executed IS NOT NULL FROM mysql.events WHERE event_name='recovered_event'"

              while timer.Elapsed < TimeSpan.FromSeconds 4.0
                    && (eventRows () <> [ [ Some "1" ] ] || eventStatus () <> [ [ Some "DISABLED"; Some "1" ] ]) do
                  System.Threading.Thread.Sleep 25

              Expect.equal
                  (eventRows ())
                  [ [ Some "1" ] ]
                  "recovered event body"

              Expect.equal
                  (eventStatus ())
                  [ [ Some "DISABLED"; Some "1" ] ]
                  "recovered event completion"

          testCase "WAL replay of a duplicate-row DELETE LIMIT 1 removes exactly one physical row, not every value-equal twin"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store

              createTable
                  store
                  defaultDatabase
                  "dups"
                  [ { Name = "n"
                      Type = TInt false
                      NumericDisplay = None
                      Nullable = false
                      Default = None
                      AutoIncrement = false
                      PrimaryKey = false
                      Unique = false
                      Generated = None
                      Comment = ""
                      Collation = None
                      Charset = None
                      ExpressionCollation = None
                      Srid = None
                      OnUpdateCurrentTimestamp = false } ]
                  []
                  []
                  None
                  None
              |> ignore

              insertRows store defaultDatabase "dups" None [ [ VInt 7L ]; [ VInt 7L ]; [ VInt 7L ] ] |> ignore
              // Delete exactly one row (as `DELETE ... WHERE n = 7 LIMIT 1` would).
              let mutable deleted = false

              deleteRows store defaultDatabase "dups" (fun row ->
                  if not deleted && row = [| VInt 7L |] then
                      deleted <- true
                      Ok true
                  else
                      Ok false)
              |> ignore

              let fallbacksBefore = replayIdentityFallbackCount ()
              let reloaded = load dir
              Expect.equal (replayIdentityFallbackCount () - fallbacksBefore) 0 "the persisted identity resolves directly"
              Expect.equal (rowsOf reloaded defaultDatabase "dups" |> List.length) 2 "only the one deleted row is gone after replay"

              let remainingIds =
                  reloaded.Catalog.[defaultDatabase].["dups"].RowsArray.Indexed
                  |> Seq.map (fst >> Fsdb.RowId.value)
                  |> List.ofSeq

              Expect.equal remainingIds [ 1; 2 ] "identity-addressed replay removes only the selected duplicate"

          testCase "rebased transaction row events fall back from stale private identities"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store
              createTable store defaultDatabase "rebased" [ mkCol "value" (TInt false) ] [] [] None None |> ignore

              let baseCatalog, snapshot = beginTransactionSnapshotWithBase store
              insertRows snapshot defaultDatabase "rebased" None [ [ VInt 1L ] ] |> ignore

              let privateRow =
                  snapshot.Catalog.[defaultDatabase].["rebased"].RowsArray.Indexed
                  |> Seq.exactlyOne

              updateRows
                  snapshot
                  defaultDatabase
                  "rebased"
                  (Some [ privateRow ])
                  (fun _ -> Ok true)
                  (fun _ -> Ok [| VInt 2L |])
              |> ignore

              insertRows store defaultDatabase "rebased" None [ [ VInt 9L ] ] |> ignore
              commitCatalogInto store baseCatalog snapshot

              let fallbacksBefore = replayIdentityFallbackCount ()
              let recovered = load dir
              Expect.isGreaterThan
                  (replayIdentityFallbackCount () - fallbacksBefore)
                  0
                  "the reused private identity takes the verified image fallback"

              Expect.equal
                  (rowsOf recovered defaultDatabase "rebased" |> List.map (fun row -> row.[0]) |> List.sort)
                  [ VInt 2L; VInt 9L ]
                  "replay resolves the rebased transaction row by its before-image"

          testCase "WAL replay of a single RowsUpdated/RowsDeleted event over 10,000 rows doesn't stack-overflow"
          <| fun _ ->
              // Replay of one `CommitEvent` covering thousands of physically
              // distinct rows must be tail-recursive — a non-tail per-row
              // recursion (`row :: applyRowChanges ...`) overflows the stack
              // on restart. The 10,000-row event here sits past the ~3800
              // rows a non-tail recursion crashes at.
              let dir = tempDataDir ()
              let store = load dir
              attach dir store

              createTable
                  store
                  defaultDatabase
                  "bulk"
                  [ { Name = "id"
                      Type = TInt false
                      NumericDisplay = None
                      Nullable = false
                      Default = None
                      AutoIncrement = false
                      PrimaryKey = true
                      Unique = false
                      Generated = None
                      Comment = ""
                      Collation = None
                      Charset = None
                      ExpressionCollation = None
                      Srid = None
                      OnUpdateCurrentTimestamp = false }
                    { Name = "n"
                      Type = TInt false
                      NumericDisplay = None
                      Nullable = false
                      Default = None
                      AutoIncrement = false
                      PrimaryKey = false
                      Unique = false
                      Generated = None
                      Comment = ""
                      Collation = None
                      Charset = None
                      ExpressionCollation = None
                      Srid = None
                      OnUpdateCurrentTimestamp = false } ]
                  []
                  []
                  None
                  None
              |> ignore

              let rowCount = 10_000
              insertRows store defaultDatabase "bulk" None [ for i in 1 .. rowCount -> [ VInt(int64 i); VInt 0L ] ]
              |> ignore

              // One bulk UPDATE touching every row, as a single `RowsUpdated` event.
              updateRows store defaultDatabase "bulk" None (fun _ -> Ok true) (fun row ->
                  Ok [| row.[0]; VInt((row.[1] |> function VInt i -> i | _ -> 0L) + 1L) |])
              |> ignore

              let afterUpdate = load dir
              attach dir afterUpdate
              let updated = rowsOf afterUpdate defaultDatabase "bulk" |> List.map (fun r -> r.[1])
              Expect.isTrue (updated |> List.forall (fun v -> v = VInt 1L)) "every one of the 10,000 rows' replayed update landed"

              // One bulk DELETE removing every row, as a single `RowsDeleted` event.
              deleteRows afterUpdate defaultDatabase "bulk" (fun _ -> Ok true) |> ignore

              let afterDelete = load dir
              Expect.isEmpty (rowsOf afterDelete defaultDatabase "bulk") "every one of the 10,000 rows' replayed delete landed"

          testCase "WAL replay doesn't re-validate foreign keys — a row written under SET FOREIGN_KEY_CHECKS=0 survives"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store

              let idCol name =
                  { Name = name
                    Type = TInt false
                    NumericDisplay = None
                    Nullable = false
                    Default = None
                    AutoIncrement = false
                    PrimaryKey = true
                    Unique = false
                    Generated = None
                    Comment = ""
                    Collation = None
                    Charset = None
                    ExpressionCollation = None
                    Srid = None
                    OnUpdateCurrentTimestamp = false }

              createTable store defaultDatabase "p" [ idCol "id" ] [] [] None None |> ignore

              createTable
                  store
                  defaultDatabase
                  "c"
                  [ idCol "id"; { (idCol "pid") with PrimaryKey = false } ]
                  []
                  [ { Name = "fkc"; Columns = [ "pid" ]; RefDatabase = None; RefTable = "p"; RefColumns = [ "id" ]; OnDelete = None; OnUpdate = None } ]
                  None
                  None
              |> ignore

              insertRows store defaultDatabase "p" None [ [ VInt 1L ] ] |> ignore
              insertRows store defaultDatabase "c" None [ [ VInt 1L; VInt 1L ] ] |> ignore

              setForeignKeyChecks store false
              insertRows store defaultDatabase "c" None [ [ VInt 2L; VInt 999L ] ] |> ignore
              setForeignKeyChecks store true

              let reloaded = load dir
              let ids = rowsOf reloaded defaultDatabase "c" |> List.map (fun r -> r.[0])
              Expect.containsAll ids [ VInt 1L; VInt 2L ] "the FK-checks-disabled orphan row survives replay"

          testCase "a GENERATED column's expression survives a restart, so writes after it still compute the right value"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store

              // `b AS (a * 2)` — a stand-in for Laravel Pulse's `key_hash
              // ... AS (unhex(md5(key)))` generated-column shape.
              let genCol =
                  { Name = "b"
                    Type = TInt false
                    NumericDisplay = None
                    Nullable = true
                    Default = None
                    AutoIncrement = false
                    PrimaryKey = false
                    Unique = false
                    Generated = Some(BinOp(Mul, Col "a", Lit(VInt 2L)), Stored)
                    Comment = ""
                    Collation = None
                    Charset = None
                    ExpressionCollation = None
                    Srid = None
                    OnUpdateCurrentTimestamp = false }

              createTable
                  store
                  defaultDatabase
                  "g"
                  [ { Name = "a"
                      Type = TInt false
                      NumericDisplay = None
                      Nullable = true
                      Default = None
                      AutoIncrement = false
                      PrimaryKey = false
                      Unique = false
                      Generated = None
                      Comment = ""
                      Collation = None
                      Charset = None
                      ExpressionCollation = None
                      Srid = None
                      OnUpdateCurrentTimestamp = false }
                    genCol ]
                  []
                  []
                  None
                  None
              |> ignore

              let reloaded = load dir

              match scan reloaded defaultDatabase "g" with
              | Ok(columns, _) ->
                  match columns |> List.tryFind (fun c -> c.Name = "b") |> Option.bind (fun c -> c.Generated) with
                  | Some(BinOp(Mul, Col "a", Lit(VInt 2L)), Stored) -> ()
                  | other -> failtestf "expected the generated expression to survive the restart intact, got %A" other
              | Error e -> failtestf "expected table 'g' to reload, got %A" e

          testCase "binary literal numeric origin survives WAL and snapshot recovery"
          <| fun _ ->
              for checkpoint in [ false; true ] do
                  let dir = tempDataDir ()
                  let store = load dir
                  attach dir store
                  let session = Fsdb.Session.create 1 store
                  let _, created = handle session "CREATE TABLE literal_generated(source INT,calculated INT GENERATED ALWAYS AS (source+b'01') STORED)"
                  Expect.equal created (Affected 0UL) "the binary literal is persisted"
                  if checkpoint then snapshotNow dir store
                  let reloaded = load dir
                  let session = Fsdb.Session.create 2 reloaded
                  let session, inserted = handle session "INSERT INTO literal_generated(source) VALUES(2)"
                  Expect.equal inserted (Affected 1UL) "the recovered expression remains executable"
                  let _, result = handle session "SELECT calculated FROM literal_generated"
                  Expect.equal result (ResultSet([ "calculated" ], [ [ Some "3" ] ])) "literal origin survives recovery"

          testCase "generated literal charsets use defaults unless explicitly collated"
          <| fun _ ->
              for checkpoint in [ false; true ] do
                  let dir = tempDataDir ()
                  let store = load dir
                  attach dir store
                  let session = Fsdb.Session.create 1 store
                  let session = handle session "SET NAMES latin1 COLLATE latin1_bin" |> fst
                  Expect.equal
                      (handle session "CREATE TABLE captured_generated(id INT,eq INT GENERATED ALWAYS AS ('a'='A') STORED,explicit_eq INT GENERATED ALWAYS AS ('a' COLLATE latin1_bin='A') STORED,default_eq INT DEFAULT ('a'='A'),CHECK('a'='A'))" |> snd)
                      (Affected 0UL) "generated expressions"
                  if checkpoint then snapshotNow dir store
                  let session = Fsdb.Session.create 2 (load dir)
                  Expect.equal (handle session "INSERT INTO captured_generated(id) VALUES(1)" |> snd) (Affected 1UL) "insert"
                  Expect.equal (handle session "SELECT eq,explicit_eq,default_eq FROM captured_generated" |> snd)
                      (ResultSet([ "eq"; "explicit_eq"; "default_eq" ], [ [ Some "1"; Some "0"; Some "1" ] ]))
                      "generated literals retain charset defaults and explicit collations"

          testCase "view literal creation collations survive WAL and snapshot recovery"
          <| fun _ ->
              for checkpoint in [ false; true ] do
                  let dir = tempDataDir ()
                  let store = load dir
                  attach dir store
                  let session = Fsdb.Session.create 1 store
                  let session = handle session "SET NAMES latin1 COLLATE latin1_bin" |> fst
                  let session = handle session "SET character_set_client=ascii" |> fst
                  Expect.equal (handle session "CREATE VIEW captured_literal AS SELECT 'a' AS v" |> snd) (Affected 0UL) "view"
                  if checkpoint then snapshotNow dir store
                  let session = Fsdb.Session.create 2 (load dir)
                  Expect.equal (handle session "SELECT CHARSET(v) AS cs,COLLATION(v) AS co,COERCIBILITY(v) AS c FROM captured_literal" |> snd)
                      (ResultSet([ "cs"; "co"; "c" ], [ [ Some "latin1"; Some "latin1_bin"; Some "4" ] ]))
                      "creation context survives recovery"

                  match handle session "SHOW CREATE VIEW captured_literal" |> snd with
                  | ResultSet(_, [ [ Some "captured_literal"; Some _; Some charset; Some collation ] ]) ->
                      Expect.equal (charset, collation) ("ascii", "latin1_bin") "recovered export context"
                  | result -> failtestf "unexpected recovered export: %A" result

          testCase "introduced literal charsets survive WAL and snapshot recovery"
          <| fun _ ->
              for checkpoint in [ false; true ] do
                  let dir = tempDataDir ()
                  let store = load dir
                  attach dir store
                  let session = Fsdb.Session.create 1 store
                  let _, created = handle session "CREATE TABLE charset_generated(id INT,cs VARCHAR(20) GENERATED ALWAYS AS (HEX(_latin1'é')) STORED)"
                  Expect.equal created (Affected 0UL) "introduced literal is persisted"
                  if checkpoint then snapshotNow dir store
                  let reloaded = load dir
                  let session = Fsdb.Session.create 2 reloaded
                  let session, inserted = handle session "INSERT INTO charset_generated(id) VALUES(1)"
                  Expect.equal inserted (Affected 1UL) "the recovered expression executes"
                  Expect.equal (handle session "SELECT cs FROM charset_generated" |> snd)
                      (ResultSet([ "cs" ], [ [ Some "C3A9" ] ])) "recovery preserves charset identity"

          testCase "generated binary casts survive WAL and snapshot recovery"
          <| fun _ ->
              for checkpoint in [ false; true ] do
                  let dir = tempDataDir ()
                  let store = load dir
                  attach dir store
                  let session = Fsdb.Session.create 1 store
                  let _, created = handle session "CREATE TABLE binary_generated(source VARCHAR(10),converted VARBINARY(10) GENERATED ALWAYS AS (BINARY source) STORED)"
                  Expect.equal created (Affected 0UL) "the binary conversion is persisted"
                  if checkpoint then snapshotNow dir store
                  let reloaded = load dir
                  let session = Fsdb.Session.create 2 reloaded
                  let session, inserted = handle session "INSERT INTO binary_generated(source) VALUES('x')"
                  Expect.equal inserted (Affected 1UL) "the recovered expression executes"
                  Expect.equal (handle session "SELECT converted FROM binary_generated" |> snd)
                      (ResultSet([ "converted" ], [ [ Some "x" ] ])) "recovery preserves values"
                  match scan reloaded defaultDatabase "binary_generated" with
                  | Ok(columns, _) ->
                      Expect.equal (columns |> List.last |> _.Generated) (Some(BinaryCast(Col "source"), Stored)) "recovery preserves conversion identity"
                  | Error error -> failtestf "expected recovered generated column: %A" error

          testCase "generated unary negation survives WAL and snapshot recovery"
          <| fun _ ->
              for checkpoint in [ false; true ] do
                  let dir = tempDataDir ()
                  let store = load dir
                  attach dir store
                  let session = Fsdb.Session.create 1 store
                  let _, created = handle session "CREATE TABLE unary_generated(source DECIMAL(5,2),negative DECIMAL(5,2) GENERATED ALWAYS AS (-source) STORED)"
                  Expect.equal created (Affected 0UL) "the unary expression is persisted"
                  if checkpoint then snapshotNow dir store
                  let reloaded = load dir
                  let session = Fsdb.Session.create 2 reloaded
                  let session, inserted = handle session "INSERT INTO unary_generated(source) VALUES(2.50)"
                  Expect.equal inserted (Affected 1UL) "the recovered expression remains executable"
                  let _, result = handle session "SELECT negative FROM unary_generated"
                  Expect.equal result (ResultSet([ "negative" ], [ [ Some "-2.50" ] ])) "recovery preserves negation"
                  match scan reloaded defaultDatabase "unary_generated" with
                  | Ok(columns, _) ->
                      Expect.equal (columns |> List.last |> _.Generated) (Some(Neg(Col "source"), Stored)) "the unary node survives recovery"
                  | Error error -> failtestf "expected recovered generated column: %A" error

          testCase "a generated signed-subtraction expression survives a restart"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store

              let source = mkCol "source" (TBigInt true)
              let difference =
                  { mkCol "difference" (TBigInt false) with
                      Generated = Some(BinOp(SignedSub, Col "source", Lit(VInt 1L)), Stored) }

              createTable store defaultDatabase "signed_generated" [ source; difference ] [] [] None None
              |> ignore

              let reloaded = load dir

              match scan reloaded defaultDatabase "signed_generated" with
              | Ok(columns, _) ->
                  match columns |> List.tryFind (fun column -> column.Name = "difference") |> Option.bind _.Generated with
                  | Some(BinOp(SignedSub, Col "source", Lit(VInt 1L)), Stored) -> ()
                  | other -> failtestf "expected signed subtraction to survive the restart, got %A" other
              | Error error -> failtestf "expected signed_generated to reload, got %A" error

          testCase "a crash between the fsynced .new snapshot and the WAL truncation still recovers the full catalog, no duplicates"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store
              createTable store defaultDatabase "t" usersColumns [] [] None None |> ignore
              insertRows store defaultDatabase "t" None [ [ VNull; VString "a"; VNull ]; [ VNull; VString "b"; VNull ] ] |> ignore

              // Manually reproduce the on-disk state right after `snapshotNow`
              // fsyncs `.new` but before it renames it into place — the WAL is
              // *not* yet truncated in this window (truncation happens before
              // the rename), so both the fsynced `.new` and a full WAL are on
              // disk at once.
              snapshotNow dir store
              let snap = File.ReadAllBytes(snapshotPath dir)
              File.WriteAllBytes(snapshotPath dir + ".new", snap)
              File.Delete(snapshotPath dir)

              let reloaded = load dir
              let names = rowsOf reloaded defaultDatabase "t" |> List.map (fun r -> r.[1])
              Expect.equal (List.length names) 2 "the .new snapshot is trusted as-is, not merged with an (already-truncated, in the real path) WAL"
              Expect.containsAll names [ VString "a"; VString "b" ] "no data lost"
              Expect.isFalse (File.Exists(snapshotPath dir + ".new")) ".new is renamed into place after a successful load"

          testCase "a table's declared charset/collation survives a restart, so SHOW CREATE stays faithful"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store
              createTable store defaultDatabase "decl" usersColumns [] [] (Some "utf8mb4") (Some "utf8mb4_unicode_ci") |> ignore

              let reloaded = load dir

              match Fsdb.InformationSchema.findTable reloaded.Catalog defaultDatabase "decl" with
              | Ok table ->
                  Expect.equal table.TableCharset (Some "utf8mb4") "the declared charset survives the restart"
                  Expect.equal table.TableCollation (Some "utf8mb4_unicode_ci") "the declared collation survives the restart"
              | Error e -> failtestf "expected table 'decl' to reload, got %A" e

          testCase "Chinese collation upgrade preserves the snapshot when old unique keys collide"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = create ()
              let session = Fsdb.Session.create 1 store
              Expect.equal
                  (handle session "CREATE TABLE old_keys (label VARCHAR(16) COLLATE utf8mb4_bin UNIQUE)" |> snd)
                  (Affected 0UL)
                  "create old-key fixture"
              Expect.equal (handle session "INSERT INTO old_keys VALUES ('ſ'),('ꞅ'),(NULL),(NULL)" |> snd) (Affected 4UL) "seed distinct old keys"
              let database = store.Catalog[defaultDatabase]
              let table = database["old_keys"]
              let previous =
                  { table with Columns = table.Columns |> List.map (fun column -> { column with Collation = Some "utf8mb4_zh_0900_as_cs" }) }
              setCatalog store (store.Catalog |> Map.add defaultDatabase (database |> Map.add "old_keys" previous))
              snapshotNow dir store

              let path = snapshotPath dir
              let original = File.ReadAllBytes path
              Expect.throwsC
                  (fun () -> load dir |> ignore)
                  (function
                  | :? InvalidDataException as error -> Expect.stringContains error.Message "old_keys" "identify the blocked table"
                  | other -> failtestf "expected a collation-upgrade error, got %A" other)
              Expect.equal (File.ReadAllBytes path) original "the original snapshot remains available for recovery"

          testCase "composite primary declaration order survives WAL and snapshot recovery"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store
              let session = Fsdb.Session.create 1 store
              let session, result =
                  handle session "CREATE TABLE ordered_primary (first INT, second INT, body TEXT, PRIMARY KEY (second DESC, first ASC), KEY ix_body (body(12) DESC) INVISIBLE)"

              match result with
              | Affected 0UL -> ()
              | other -> failtestf "expected CREATE TABLE to succeed, got %A" other

              let assertOrder (sourceStore: Store) visible message =
                  match Fsdb.InformationSchema.findTable sourceStore.Catalog defaultDatabase "ordered_primary" with
                  | Ok table ->
                      Expect.equal (primaryKeyColumns table) [ "second"; "first" ] message

                      let primaryIndex = table.Indexes |> List.find (fun index -> index.Name = "PRIMARY")
                      Expect.equal (primaryIndex.KeyColumns |> List.map _.Direction) [ Desc; Asc ] "primary directions survive recovery"

                      let bodyIndex = table.Indexes |> List.find (fun index -> index.Name = "ix_body")
                      Expect.equal bodyIndex.KeyColumns [ { Name = "body"; PrefixLength = Some 12; Transform = None; Direction = Desc } ] "key-part attributes survive recovery"
                      Expect.equal bodyIndex.Visible visible "visibility survives recovery"
                  | Error error -> failtestf "expected ordered_primary after recovery, got %A" error

              assertOrder (load dir) false "WAL retains the key order"
              snapshotNow dir store
              assertOrder (load dir) false "snapshot retains the key order"

              let _, altered = handle session "ALTER TABLE ordered_primary ALTER INDEX ix_body VISIBLE"
              Expect.equal altered (Affected 0UL) "visibility altered"
              assertOrder (load dir) true "WAL retains altered visibility"

          testCase "every direct functional key survives WAL and snapshot recovery"
          <| fun _ ->
              let dir = tempDataDir ()
              let text = mkCol "v" (TVarchar 20)
              let builtins =
                  Fsdb.Sql.FunctionalIndex.builtins
                  |> List.distinctBy snd
                  |> List.map (fun (name, transform) ->
                      let column = if Fsdb.Sql.FunctionalIndex.supportsColumn transform text then "v" else "dt"
                      name, transform, column)
              let keys =
                  builtins
                  |> List.map (fun (name, _, column) -> sprintf "KEY ix_%s ((%s(%s)) DESC)" name name column)
                  |> String.concat ", "
              let sql = sprintf "CREATE TABLE transforms (v VARCHAR(20), dt DATETIME, %s)" keys
              let statement =
                  match Fsdb.Parser.parse sql with
                  | Ok statement -> statement
                  | Error error -> failtestf "functional keys: %A" error

              let assertKeys source (store: Store) =
                  let table = store.Catalog.[defaultDatabase].["transforms"]
                  let parts = table.Indexes |> List.collect _.KeyColumns
                  let actual = parts |> List.map (fun part -> part.Name, part.Transform, part.Direction)
                  let expected = builtins |> List.map (fun (_, transform, column) -> column, Some transform, Desc)
                  Expect.equal actual expected source

              let record = encodeWalRecord (SchemaChanged(defaultDatabase, statement))
              File.WriteAllBytes(walPath dir, record)
              let recovered = load dir
              assertKeys "WAL preserves each transform and direction" recovered
              snapshotNow dir recovered
              assertKeys "snapshot preserves each transform and direction" (load dir)

          testCase "index metadata tags cannot reinterpret crafted column names after recovery"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store
              let names = [ "\u0000D:\u0000E:not-base64"; "\u0000E:not-base64"; "\u00011:other"; "other" ]
              let columns = names |> List.map (fun name -> mkCol name (TInt false))
              let indexes =
                  names
                  |> List.mapi (fun i name ->
                      { Name = sprintf "ix_%d" i
                        GeneratedForForeignKey = false
                        KeyColumns = [ { Name = name; PrefixLength = None; Transform = None; Direction = Asc } ]
                        Unique = true
                        Visible = true
                        Kind = BTree })

              createTable store defaultDatabase "tagged_names" columns indexes [] None None |> Result.mapError (failtestf "%A") |> ignore

              let assertNames label (recovered: Store) =
                  let table = recovered.Catalog.[defaultDatabase].[normalizeTableName "tagged_names"]
                  let recoveredNames = table.Indexes |> List.map (fun index -> index.KeyColumns.Head.Name)
                  Expect.equal recoveredNames names label

              assertNames "WAL preserves literal key-part names" (load dir)
              snapshotNow dir store
              assertNames "snapshot preserves literal key-part names" (load dir)

          testCase "legacy ALTER index records resolve marker-shaped names against table columns"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store
              let markerName = "\u00011:other"
              createTable store defaultDatabase "legacy_alter" [ mkCol markerName (TInt false); mkCol "other" (TInt false) ] [] [] None None
              |> Result.mapError (failtestf "%A")
              |> ignore
              File.AppendAllBytes(walPath dir, legacyAlterIndexesWalRecord "legacy_alter" markerName false)

              let table = (load dir).Catalog.[defaultDatabase].[normalizeTableName "legacy_alter"]
              let secondary = table.Indexes |> List.find (fun index -> index.Name = "ix_literal")
              Expect.equal secondary.KeyColumns [ { Name = markerName; PrefixLength = None; Transform = None; Direction = Asc } ] "legacy ADD INDEX remains literal"
              Expect.equal (primaryKeyColumns table) [ markerName ] "legacy ADD PRIMARY KEY remains literal"

          testCase "legacy compound ALTER decoding tracks columns added before indexes"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store
              let markerName = "\u00011:other"
              createTable store defaultDatabase "legacy_compound_alter" [ mkCol "other" (TInt false) ] [] [] None None
              |> Result.mapError (failtestf "%A")
              |> ignore
              File.AppendAllBytes(walPath dir, legacyAlterIndexesWalRecord "legacy_compound_alter" markerName true)

              let table = (load dir).Catalog.[defaultDatabase].[normalizeTableName "legacy_compound_alter"]
              let secondary = table.Indexes |> List.find (fun index -> index.Name = "ix_literal")
              Expect.equal secondary.KeyColumns.Head.Name markerName "ADD INDEX resolves the preceding ADD COLUMN"
              Expect.equal secondary.KeyColumns.Head.PrefixLength None "the marker is not prefix metadata"
              Expect.equal (primaryKeyColumns table) [ markerName ] "ADD PRIMARY KEY resolves the preceding ADD COLUMN"

          testCase "generated ALTER foreign key names survive WAL and snapshot recovery"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store
              let mutable session = Fsdb.Session.create 1 store
              for sql in
                  [ "CREATE TABLE parent(n INT PRIMARY KEY)"
                    "CREATE TABLE child(a INT,b INT,FOREIGN KEY(a) REFERENCES parent(n))"
                    "ALTER TABLE child DROP FOREIGN KEY child_ibfk_1,ADD FOREIGN KEY(b) REFERENCES parent(n)" ] do
                  let next, result = handle session sql
                  session <- next
                  Expect.isNone (errorInfo result) sql
              let assertNames (recovered: Store) =
                  let names = recovered.Catalog.[defaultDatabase].["child"].ForeignKeys |> List.map _.Name
                  Expect.equal names [ "child_ibfk_2" ] "resolved ALTER name survives recovery"
              assertNames store
              assertNames (load dir)
              snapshotNow dir store
              assertNames (load dir)

          testCase "qualified foreign keys survive WAL and snapshot recovery"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store
              let mutable session = Fsdb.Session.create 1 store

              let execute sql =
                  let next, result = handle session sql
                  session <- next

                  match result with
                  | Err(code, message) -> failtestf "%s failed: %d %s" sql code message
                  | _ -> ()

              execute "CREATE DATABASE parent_db"
              execute "CREATE DATABASE child_db"
              execute "CREATE TABLE parent_db.parents (id INT PRIMARY KEY)"
              execute "CREATE TABLE child_db.children (id INT PRIMARY KEY, parent_id INT, CONSTRAINT fk_parent FOREIGN KEY (parent_id) REFERENCES parent_db.parents (id) ON DELETE CASCADE)"
              execute "INSERT INTO parent_db.parents VALUES (1)"
              execute "INSERT INTO child_db.children VALUES (10, 1)"

              let assertReference (recovered: Store) message =
                  let foreignKey = recovered.Catalog.["child_db"].["children"].ForeignKeys |> List.exactlyOne
                  Expect.equal foreignKey.RefDatabase (Some "parent_db") message
                  Expect.equal foreignKey.RefTable "parents" "referenced table"

              assertReference (load dir) "WAL reference"
              snapshotNow dir store
              assertReference (load dir) "snapshot reference"

              match deleteRows store "parent_db" "parents" (fun _ -> Ok true) with
              | Ok 1 -> ()
              | other -> failtestf "expected durable cascade, got %A" other

              let recovered = load dir
              Expect.isEmpty (rowsOf recovered "parent_db" "parents") "parent delete survives recovery"
              Expect.isEmpty (rowsOf recovered "child_db" "children") "cascade survives recovery"

          testCase "a column comment survives a restart"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store
              let columns = [ { mkCol "id" (TInt false) with Comment = "created by import" } ]
              createTable store defaultDatabase "documented" columns [] [] None None |> ignore

              match scan (load dir) defaultDatabase "documented" with
              | Ok([ column ], _) -> Expect.equal column.Comment "created by import" "the WAL comment survives"
              | other -> failtestf "expected one WAL-reloaded column, got %A" other

              snapshotNow dir store

              let reloaded = load dir

              match scan reloaded defaultDatabase "documented" with
              | Ok([ column ], _) -> Expect.equal column.Comment "created by import" "the snapshot comment survives"
              | other -> failtestf "expected one reloaded column, got %A" other

          testCase "numeric display attributes survive WAL and snapshot recovery"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store

              let display =
                  { Width = Some 7
                    Decimals = None
                    ZeroFill = true }

              let columns = [ { mkCol "id" (TInt true) with NumericDisplay = Some display } ]
              createTable store defaultDatabase "displayed" columns [] [] None None |> ignore

              let recoveredDisplay (recovered: Store) =
                  recovered.Catalog.[defaultDatabase].[normalizeTableName "displayed"].Columns.Head.NumericDisplay

              Expect.equal (recoveredDisplay (load dir)) (Some display) "the WAL attribute survives"
              snapshotNow dir store
              Expect.equal (recoveredDisplay (load dir)) (Some display) "the snapshot attribute survives"

          testCase "a table comment survives WAL and snapshot recovery"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store
              createTable store defaultDatabase "documented" [ mkCol "id" (TInt false) ] [] [] None None |> ignore
              alterTable store defaultDatabase "documented" [ SetTableComment "created by import" ] |> ignore

              let tableOf (recovered: Store) = recovered.Catalog.[defaultDatabase].[normalizeTableName "documented"]
              Expect.equal (tableOf (load dir)).TableComment "created by import" "the WAL comment survives"

              snapshotNow dir store
              Expect.equal (tableOf (load dir)).TableComment "created by import" "the snapshot comment survives"

          testCase "pre-comment snapshots and WAL records load with empty comments"
          <| fun _ ->
              let dir = tempDataDir ()
              File.WriteAllBytes(snapshotPath dir, legacySnapshot "from_snapshot")
              File.WriteAllBytes(walPath dir, legacyCreateTableWalRecord "from_wal")

              let reloaded = load dir

              for table in [ "from_snapshot"; "from_wal" ] do
                  match scan reloaded defaultDatabase table with
                  | Ok([ column ], rows) when Seq.isEmpty rows ->
                      Expect.equal column.Comment "" (table + " has no historical column comment")
                      Expect.equal reloaded.Catalog.[defaultDatabase].[normalizeTableName table].TableComment "" (table + " has no historical table comment")
                  | other -> failtestf "expected legacy table '%s' to load, got %A" table other

          testCase "legacy snapshot accepts current writes and reopens after checkpoint"
          <| fun _ ->
              let dir = tempDataDir ()
              File.WriteAllBytes(snapshotPath dir, legacySnapshot "legacy_rows")
              let store = load dir
              attach dir store

              let session = Fsdb.Session.create 1 store
              match handle session "INSERT INTO legacy_rows(id) VALUES (7)" |> snd with
              | Affected 1UL -> ()
              | other -> failtestf "current write to recovered legacy table failed: %A" other

              let verify stage =
                  match scanList (load dir) defaultDatabase "legacy_rows" with
                  | Ok(_, [ row ]) -> Expect.equal row.[0] (VInt 7L) (stage + " preserves the current write")
                  | other -> failtestf "expected one row after %s, got %A" stage other

              verify "WAL replay"
              detach store
              verify "checkpoint and reopen"

          testCase "named HASH partitions survive WAL replay and snapshots"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store
              let session = Fsdb.Session.create 1 store
              for sql in
                  [ "CREATE TABLE named_hash(id INT PRIMARY KEY) ENGINE=InnoDB PARTITION BY HASH(id) (PARTITION First ENGINE=InnoDB COMMENT 'alpha',PARTITION Second TABLESPACE=innodb_file_per_table COMMENT 'beta' MAX_ROWS=9223372036854775807 MIN_ROWS=10 NODEGROUP=0)"
                    "INSERT INTO named_hash VALUES(0),(1),(2),(3),(4),(5)"
                    "ALTER TABLE named_hash ADD PARTITION PARTITIONS 1"
                    "ALTER TABLE named_hash COALESCE PARTITION 1"
                    "ALTER TABLE named_hash REORGANIZE PARTITION First INTO (PARTITION Renamed COMMENT 'changed')"
                    "ALTER TABLE named_hash ADD PARTITION (PARTITION Third ENGINE=InnoDB TABLESPACE=innodb_file_per_table COMMENT 'gamma' MAX_ROWS=30 MIN_ROWS=20 NODEGROUP=7)" ] do
                  match handle session sql |> snd with
                  | Err(code, message) -> failtestf "%s: %d %s" sql code message
                  | _ -> ()
              let verify recovered =
                  let session = Fsdb.Session.create 2 recovered
                  Expect.equal
                      (handle session "SELECT id FROM named_hash PARTITION(renamed) ORDER BY id" |> snd)
                      (ResultSet([ "id" ], [ [ Some "0" ]; [ Some "3" ] ]))
                      "renamed partition follows the expanded row mapping"
                  let table = recovered.Catalog.[defaultDatabase].[normalizeTableName "named_hash"]
                  Expect.equal (table.Partitioning |> Option.map _.OrderedNames) (Some [ "Renamed"; "Second"; "Third" ]) "ordered names survive"
                  Expect.equal
                      (table.Partitioning |> Option.map (fun partitioning -> partitioning.OrderedDefinitions |> List.map _.Comment))
                      (Some [ "changed"; "beta"; "gamma" ])
                      "partition comments survive replay and snapshots"
                  Expect.equal
                      (table.Partitioning |> Option.map (fun partitioning -> partitioning.OrderedDefinitions |> List.map (fun definition -> definition.MaxRows, definition.MinRows, definition.NodeGroup)))
                      (Some [ 0L, 0L, None; System.Int64.MaxValue, 10L, Some 0us; 30L, 20L, Some 7us ])
                      "partition hints survive CREATE and ALTER replay and snapshots"
                  Expect.equal
                      (table.Partitioning |> Option.map (fun partitioning -> partitioning.OrderedDefinitions |> List.map _.Tablespace))
                      (Some [ None; Some "innodb_file_per_table"; Some "innodb_file_per_table" ])
                      "tablespace declaration ownership survives recovery"
              let recovered = load dir
              verify recovered
              snapshotNow dir recovered
              verify (load dir)

          testCase "partition hint formats recover without tablespace declarations"
          <| fun _ ->
              let snapshot = Convert.FromBase64String "RlNOTAEAAAAEZnNkYgEAAAAJb2xkX25hbWVkCW9sZF9uYW1lZAEAAAACaWQEAAEAAAAAAAAAAAAAAAAAAAAAAAAAAAABAgJpZAIAAAAAAQIAAAAFRmlyc3QFYWxwaGFkAAAAAAAAAAoAAAAAAAAABwAAAAZTZWNvbmQEYmV0YQAAAAAAAAAAAAAAAAAAAAD/////HkSbuH4k3wgBAAAAAAAAAAAAAAAAAAAAAAAAAKsAAAAAAAAAQq04uQ=="
              let wal = Convert.FromBase64String "gQAAAMSMBKElBGZzZGIDCW9sZF9uYW1lZAEAAAACaWQEAAEAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAECAmlkAgAAAAABAgAAAAVGaXJzdAVhbHBoYWQAAAAAAAAACgAAAAAAAAAHAAAABlNlY29uZARiZXRhAAAAAAAAAAAAAAAAAAAAAP////8="
              for snapshotBytes, walBytes in [ snapshot, [||]; [||], wal ] do
                  let dir = tempDataDir ()
                  if snapshotBytes.Length > 0 then File.WriteAllBytes(snapshotPath dir, snapshotBytes)
                  if walBytes.Length > 0 then File.WriteAllBytes(walPath dir, walBytes)
                  let table = (load dir).Catalog.[defaultDatabase].[normalizeTableName "old_named"]
                  Expect.equal
                      (table.Partitioning |> Option.map (fun partitioning -> partitioning.OrderedDefinitions |> List.map (fun definition -> definition.Comment, definition.MaxRows, definition.MinRows, definition.NodeGroup, definition.Tablespace)))
                      (Some [ "alpha", 100L, 10L, Some 7us, None; "beta", 0L, 0L, None, None ])
                      "FSNL and V11 WAL preserve hints without consuming later fields"

          testCase "partition comment formats recover with default row hints"
          <| fun _ ->
              let snapshot = Convert.FromBase64String "RlNOSwEAAAAEZnNkYgEAAAAJb2xkX25hbWVkCW9sZF9uYW1lZAEAAAACaWQEAAEAAAAAAAAAAAAAAAAAAAAAAAAAAAABAgJpZAIAAAAAAQIAAAAFRmlyc3QFYWxwaGEGU2Vjb25kBGJldGF0nPxUfSTfCAEAAAAAAAAAAAAAAAAAAAAAAAAAgwAAAAAAAAAcfpIW"
              let wal = Convert.FromBase64String "WQAAAGLYrNojBGZzZGIDCW9sZF9uYW1lZAEAAAACaWQEAAEAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAECAmlkAgAAAAABAgAAAAVGaXJzdAVhbHBoYQZTZWNvbmQEYmV0YQ=="
              for snapshotBytes, walBytes in [ snapshot, [||]; [||], wal ] do
                  let dir = tempDataDir ()
                  if snapshotBytes.Length > 0 then File.WriteAllBytes(snapshotPath dir, snapshotBytes)
                  if walBytes.Length > 0 then File.WriteAllBytes(walPath dir, walBytes)
                  let table = (load dir).Catalog.[defaultDatabase].[normalizeTableName "old_named"]
                  Expect.equal
                      (table.Partitioning |> Option.map (fun partitioning -> partitioning.OrderedDefinitions |> List.map (fun definition -> definition.Name, definition.Comment, definition.MaxRows, definition.MinRows, definition.NodeGroup)))
                      (Some [ "First", "alpha", 0L, 0L, None; "Second", "beta", 0L, 0L, None ])
                      "FSNK and V10 WAL retain comments and default absent hints"

          testCase "name-only partition formats recover with empty comments"
          <| fun _ ->
              // Captured from 801006f2 before partition comments were encoded.
              let snapshot = Convert.FromBase64String "RlNOSgEAAAAEZnNkYgEAAAAJb2xkX25hbWVkCW9sZF9uYW1lZAEAAAACaWQEAAEAAAAAAAAAAAAAAAAAAAAAAAAAAAABAgJpZAIAAAAAAQIAAAAFRmlyc3QGU2Vjb25k+C78vHck3wgBAAAAAAAAAAAAAAAAAAAAAAAAAHgAAAAAAAAALestNQ=="
              let wal = Convert.FromBase64String "TgAAAC6bRlEhBGZzZGIDCW9sZF9uYW1lZAEAAAACaWQEAAEAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAECAmlkAgAAAAABAgAAAAVGaXJzdAZTZWNvbmQ="
              for snapshotBytes, walBytes in [ snapshot, [||]; [||], wal ] do
                  let dir = tempDataDir ()
                  if snapshotBytes.Length > 0 then File.WriteAllBytes(snapshotPath dir, snapshotBytes)
                  if walBytes.Length > 0 then File.WriteAllBytes(walPath dir, walBytes)
                  let table = (load dir).Catalog.[defaultDatabase].[normalizeTableName "old_named"]
                  Expect.equal
                      (table.Partitioning |> Option.map (fun partitioning -> partitioning.OrderedDefinitions |> List.map (fun definition -> definition.Name, definition.Comment)))
                      (Some [ "First", ""; "Second", "" ])
                      "name-only definitions retain order without consuming later metadata"

          testCase "count-only HASH partition WAL records remain readable"
          <| fun _ ->
              let dir = tempDataDir ()
              let statement =
                  match Fsdb.Parser.parse "CREATE TABLE old_hash(id INT) PARTITION BY HASH(id) PARTITIONS 3" with
                  | Ok statement -> statement
                  | Error error -> failtestf "%A" error
              let record = encodeWalRecord (SchemaChanged(defaultDatabase, statement))
              // The V7 CREATE TABLE payload ends at the linear flag, before optional names.
              let payload = record.[8 .. record.Length - 2]
              payload.[0] <- 0x15uy
              let oldRecord = Writer()
              oldRecord.WriteInt32LE payload.Length
              oldRecord.WriteUInt32LE(crc32 payload)
              oldRecord.WriteBytes payload
              File.WriteAllBytes(walPath dir, oldRecord.ToArray())
              let recovered = load dir
              let table = recovered.Catalog.[defaultDatabase].[normalizeTableName "old_hash"]
              Expect.equal (table.Partitioning |> Option.map _.OrderedNames) (Some [ "p0"; "p1"; "p2" ]) "count-only records synthesize their original names"
              setCatalog recovered (Map.ofList [ defaultDatabase, Map.ofList [ normalizeTableName "old_hash", table ] ])
              snapshotNow dir recovered
              let bytes = File.ReadAllBytes(snapshotPath dir)
              let payload = bytes.[4 .. bytes.Length - 13]
              // This unqueried table has only the one-byte absent-statistics marker.
              let namesOffset = payload.Length - 30
              Expect.equal payload.[namesOffset] 0uy "the fixture uses generated names"
              let statisticsOffset = payload.Length - 5
              let oldPayload =
                  Array.concat
                      [ payload.[.. namesOffset - 1]
                        payload.[namesOffset + 1 .. statisticsOffset - 1]
                        payload.[statisticsOffset + 1 ..] ]
              let oldSnapshot = Writer()
              oldSnapshot.WriteBytes (System.Text.Encoding.ASCII.GetBytes "FSNI")
              oldSnapshot.WriteBytes oldPayload
              oldSnapshot.WriteInt64LE(int64 oldPayload.Length)
              oldSnapshot.WriteUInt32LE(crc32 oldPayload)
              File.WriteAllBytes(snapshotPath dir, oldSnapshot.ToArray())
              let table = (load dir).Catalog.[defaultDatabase].[normalizeTableName "old_hash"]
              Expect.equal (table.Partitioning |> Option.map _.OrderedNames) (Some [ "p0"; "p1"; "p2" ]) "count-only snapshots retain generated names"

          testCase "current snapshots retain rows without tokenizer metadata"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              let session = Fsdb.Session.create 1 store
              handle session "CREATE TABLE docs(id INT,body TEXT)" |> ignore
              handle session "INSERT INTO docs VALUES(1,'legacy row')" |> ignore
              setCatalog store (Map.ofList [ defaultDatabase, Map.ofList [ "docs", store.Catalog.[defaultDatabase].["docs"] ] ])
              snapshotNow dir store
              let session = Fsdb.Session.create 2 (load dir)
              Expect.equal
                  (handle session "SELECT id,body FROM docs" |> snd)
                  (ResultSet([ "id"; "body" ], [ [ Some "1"; Some "legacy row" ] ]))
                  "current format remains readable"

          testCase "FSNA snapshots remain readable after stable row identities"
          <| fun _ ->
              let dir = tempDataDir ()
              File.WriteAllBytes(snapshotPath dir, taggedIndexSnapshot "from_fsna")

              let recovered = load dir
              Expect.isTrue (Map.containsKey "from_fsna" recovered.Catalog) "the previous snapshot format is retained"

          testCase "XA WAL records from before lock claims remain readable"
          <| fun _ ->
              let dir = tempDataDir ()
              File.WriteAllBytes(walPath dir, legacyXaPreparedWalRecord ())

              match preparedXas (load dir) with
              | [ xid, branch ] ->
                  Expect.equal xid.FormatId 7u "the legacy XID survives"
                  Expect.equal xid.GlobalId [ byte 'o'; byte 'l'; byte 'd' ] "the legacy global id survives"
                  Expect.isEmpty branch.LockClaims "legacy prepared records did not carry lock claims"
              | other -> failtestf "expected one legacy prepared branch, got %A" other

          testCase "column-comment snapshots load with an empty table comment"
          <| fun _ ->
              let dir = tempDataDir ()
              File.WriteAllBytes(snapshotPath dir, columnCommentSnapshot "documented" "legacy column")

              let reloaded = load dir
              let table = reloaded.Catalog.[defaultDatabase].[normalizeTableName "documented"]
              Expect.equal table.Columns.Head.Comment "legacy column" "the FSN2 column comment survives"
              Expect.equal table.TableComment "" "FSN2 predates table comments"

          testCase "FSN1 snapshots from the comment-writing transition remain readable"
          <| fun _ ->
              let dir = tempDataDir ()
              File.WriteAllBytes(snapshotPath dir, fsn1ColumnCommentSnapshot "documented" "FSN1 column")

              let table = (load dir).Catalog.[defaultDatabase].[normalizeTableName "documented"]
              Expect.equal table.Columns.Head.Comment "FSN1 column" "the transitional FSN1 comment survives"

          testCase "both historical V3 CREATE TABLE layouts replay without truncating later records"
          <| fun _ ->
              for suffix, tableComment in [ "before", None; "after", Some "V3 table" ] do
                  let dir = tempDataDir ()
                  let table = "v3_" + suffix
                  let following = encodeWalRecord (SchemaChanged(defaultDatabase, CreateDatabase("after_v3", false, DatabaseCharacterOptions.Empty, [])))
                  File.WriteAllBytes(walPath dir, Array.append (v3CreateTableWalRecord table tableComment) following)

                  let recovered = load dir
                  let recoveredTable = recovered.Catalog.[defaultDatabase].[normalizeTableName table]
                  Expect.equal recoveredTable.Columns.Head.Comment "v3 column" (suffix + " column comment")
                  Expect.equal recoveredTable.TableComment (tableComment |> Option.defaultValue "") (suffix + " table comment")
                  Expect.isTrue (Map.containsKey "after_v3" recovered.Catalog) (suffix + " later WAL record survives")
                  Expect.equal (FileInfo(walPath dir).Length) (int64 ((v3CreateTableWalRecord table tableComment).Length + following.Length)) (suffix + " WAL stays intact")

          testCase "a pre-comment snapshot replays a comment-aware WAL record"
          <| fun _ ->
              let dir = tempDataDir ()
              File.WriteAllBytes(snapshotPath dir, legacySnapshot "from_snapshot")
              let column = { mkCol "id" (TInt false) with Comment = "from WAL" }
              let statement =
                  CreateTable
                      { Name = "from_wal"
                        Columns = [ column ]
                        Indexes = []
                        ForeignKeys = []
                        Checks = []
                        IfNotExists = false
                        RequestedEngine = None
                        Charset = None
                        Collation = None
                        AutoIncrementSeed = None
                        Comment = None
                        DataDirectory = None
                        IndexDirectory = None
                        Partitioning = None
                        Deprecations = [] }
              File.WriteAllBytes(walPath dir, encodeWalRecord (SchemaChanged(defaultDatabase, statement)))

              let reloaded = load dir

              match scan reloaded defaultDatabase "from_snapshot", scan reloaded defaultDatabase "from_wal" with
              | Ok([ snapshotColumn ], _), Ok([ walColumn ], _) ->
                  Expect.equal snapshotColumn.Comment "" "the legacy snapshot has no comment"
                  Expect.equal walColumn.Comment "from WAL" "the new WAL comment survives"
              | other -> failtestf "expected mixed-format recovery, got %A" other

          testCase "replay refuses an incompatible committed schema without truncating the WAL"
          <| fun _ ->
              let dir = tempDataDir ()
              let statement =
                  match Fsdb.Parser.parse "CREATE TABLE bad (body VARCHAR(100), FULLTEXT KEY ft ((LOWER(body))))" with
                  | Ok statement -> statement
                  | Error error -> failtestf "expected DDL to parse, got %s" error
              let record = encodeWalRecord (SchemaChanged(defaultDatabase, statement))
              File.WriteAllBytes(walPath dir, record)

              Expect.throwsT<InvalidDataException>
                  (fun () -> load dir |> ignore)
                  "a previously accepted but now invalid schema requires explicit recovery"
              Expect.equal (File.ReadAllBytes(walPath dir)) record "the committed WAL remains available for migration"

          testCase "a column's ON UPDATE CURRENT_TIMESTAMP flag survives a restart"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store

              let stampColumns =
                  [ { Name = "id"
                      Type = TInt false
                      NumericDisplay = None
                      Nullable = false
                      Default = None
                      AutoIncrement = false
                      PrimaryKey = false
                      Unique = false
                      Generated = None
                      Comment = ""
                      Collation = None
                      Charset = None
                      ExpressionCollation = None
                      Srid = None
                      OnUpdateCurrentTimestamp = false }
                    { Name = "stamp"
                      Type = TDateTime 3
                      NumericDisplay = None
                      Nullable = true
                      Default = Some DCurrentTimestamp
                      AutoIncrement = false
                      PrimaryKey = false
                      Unique = false
                      Generated = None
                      Comment = ""
                      Collation = None
                      Charset = None
                      ExpressionCollation = None
                      Srid = None
                      OnUpdateCurrentTimestamp = true } ]

              createTable store defaultDatabase "stamped" stampColumns [] [] None None |> ignore

              let reloaded = load dir

              match Fsdb.InformationSchema.findTable reloaded.Catalog defaultDatabase "stamped" with
              | Ok table ->
                  let stampCol = table.Columns |> List.find (fun c -> c.Name = "stamp")
                  Expect.isTrue stampCol.OnUpdateCurrentTimestamp "ON UPDATE CURRENT_TIMESTAMP survives the restart"
              | Error e -> failtestf "expected table 'stamped' to reload, got %A" e

          testCase "scientific literal spelling survives WAL and snapshot recovery"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store
              let expression = ApproximateLiteral(1.0, "01.00e+0")
              let column = { mkCol "n" (TDouble false) with Default = Some(DExpression expression) }
              match createTable store defaultDatabase "scientific_default" [ column ] [] [] None None with
              | Ok() -> ()
              | Error error -> failtestf "expected table creation, got %A" error
              let verify (restored: Store) =
                  match Fsdb.InformationSchema.findTable restored.Catalog defaultDatabase "scientific_default" with
                  | Ok table ->
                      Expect.equal table.Columns.Head.Default (Some(DExpression expression)) "the literal value and spelling survive recovery"
                  | Error error -> failtestf "expected recovered table, got %A" error
                  let session = Fsdb.Session.create 1 restored
                  let session, inserted = handle session "INSERT INTO scientific_default VALUES(DEFAULT)"
                  Expect.equal inserted (Affected 1UL) "the recovered default remains executable"
                  let session, selected = handle session "SELECT n FROM scientific_default"
                  Expect.equal selected (ResultSet([ "n" ], [ [ Some "1" ] ])) "the literal stores a normal double"
                  Expect.equal session.LastResultColumnMetadata.Head.ColumnLength 22u "an explicit stored DOUBLE uses its column width"
              verify (load dir)
              snapshotNow dir store
              verify (load dir)

          testCase "charset CAST expression survives WAL and snapshot recovery"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store
              let expression = CastCharset(Lit(VString "éx"), Some 1u, "latin1")
              let column = { mkCol "value" (TVarchar 8) with Default = Some(DExpression expression) }
              match createTable store defaultDatabase "cast_charset_default" [ column ] [] [] None None with
              | Ok() -> ()
              | Error error -> failtestf "expected table creation, got %A" error
              let verify (restored: Store) =
                  match Fsdb.InformationSchema.findTable restored.Catalog defaultDatabase "cast_charset_default" with
                  | Ok table ->
                      Expect.equal table.Columns.Head.Default (Some(DExpression expression)) "charset cast survives recovery"
                  | Error error -> failtestf "expected recovered table, got %A" error
              verify (load dir)
              snapshotNow dir store
              verify (load dir)

          testCase "large binary CAST width survives WAL and snapshot recovery"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store
              let expression = CastAsBinary(Lit(VString "ab"), Some UInt32.MaxValue)
              let column = { mkCol "value" (TVarBinary 8) with Default = Some(DExpression expression) }
              match createTable store defaultDatabase "cast_binary_default" [ column ] [] [] None None with
              | Ok() -> ()
              | Error error -> failtestf "expected table creation, got %A" error
              let verify (restored: Store) =
                  match Fsdb.InformationSchema.findTable restored.Catalog defaultDatabase "cast_binary_default" with
                  | Ok table ->
                      Expect.equal table.Columns.Head.Default (Some(DExpression expression)) "binary cast survives recovery"
                  | Error error -> failtestf "expected recovered table, got %A" error
              verify (load dir)
              snapshotNow dir store
              verify (load dir)

          testCase "national character CAST survives WAL and snapshot recovery"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store
              let expression = CastCharAlias(Lit(VString "éx"), Some 1u, NationalChar)
              let column = { mkCol "value" (TVarchar 8) with Default = Some(DExpression expression) }
              match createTable store defaultDatabase "cast_national_default" [ column ] [] [] None None with
              | Ok() -> ()
              | Error error -> failtestf "expected table creation, got %A" error
              let verify (restored: Store) =
                  match Fsdb.InformationSchema.findTable restored.Catalog defaultDatabase "cast_national_default" with
                  | Ok table ->
                      Expect.equal table.Columns.Head.Default (Some(DExpression expression)) "national cast survives recovery"
                  | Error error -> failtestf "expected recovered table, got %A" error
              verify (load dir)
              snapshotNow dir store
              verify (load dir)

          testCase "character CAST modifiers survive WAL and snapshot recovery"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store
              let expression =
                  CastCharTarget(
                      Lit(VString "éx"),
                      Some 1u,
                      [ CastBinaryAttribute; CastCharsetName "latin1" ])
              let column = { mkCol "value" (TVarchar 8) with Default = Some(DExpression expression) }
              match createTable store defaultDatabase "cast_char_modifiers_default" [ column ] [] [] None None with
              | Ok() -> ()
              | Error error -> failtestf "expected table creation, got %A" error
              let verify (restored: Store) =
                  match Fsdb.InformationSchema.findTable restored.Catalog defaultDatabase "cast_char_modifiers_default" with
                  | Ok table ->
                      Expect.equal table.Columns.Head.Default (Some(DExpression expression)) "modifier order survives recovery"
                  | Error error -> failtestf "expected recovered table, got %A" error
              verify (load dir)
              snapshotNow dir store
              verify (load dir)

          testCase "a functional default expression survives WAL recovery"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store
              let expression = FuncCall("ABS", [ BinOp(Sub, Lit(VInt 0L), Lit(VInt 2L)) ])
              let column = { mkCol "n" (TInt false) with Default = Some(DExpression expression) }
              match createTable store defaultDatabase "functional_default" [ column ] [] [] None None with
              | Ok() -> ()
              | Error error -> failtestf "expected table creation, got %A" error

              let reloaded = load dir

              match Fsdb.InformationSchema.findTable reloaded.Catalog defaultDatabase "functional_default" with
              | Ok table -> Expect.equal table.Columns.[0].Default (Some(DExpression expression)) "the expression round-trips"
              | Error error -> failtestf "expected recovered functional_default, got %A" error

          testCase "a torn/zero-filled .new is rejected, not promoted as an empty catalog that wipes the real snapshot"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store
              createTable store defaultDatabase "t" usersColumns [] [] None None |> ignore
              insertRows store defaultDatabase "t" None [ [ VNull; VString "keep-me"; VNull ] ] |> ignore
              snapshotNow dir store

              // Simulate a crash mid-`writeCatalog`: `.new` exists but is
              // truncated to a handful of zero bytes — `decodeCatalog` alone
              // happily parses that as `dbCount = 0`, an empty-but-"valid"
              // catalog, so `load` must demand more than "it parsed" before
              // promoting a `.new` over the real snapshot.
              File.WriteAllBytes(snapshotPath dir + ".new", Array.zeroCreate<byte> 8)

              let reloaded = load dir
              let names = rowsOf reloaded defaultDatabase "t" |> List.map (fun r -> r.[1])
              Expect.containsAll names [ VString "keep-me" ] "the real snapshot survives a torn .new instead of being wiped"
              Expect.isTrue (File.Exists(snapshotPath dir + ".new")) "the rejected .new is left alone, not promoted"

          TestSupport.processGlobalCase "concurrent writes to two databases across a forced WAL rotation replay with no duplicated/lost rows"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              // Rotate on every single WAL entry instead of the real 100k —
              // forces `attach`'s rotation to fire continuously *during* the
              // write storm below, landing squarely (and often) in the
              // window `Storage`'s writers leave between publishing a row to
              // the catalog and this module's WAL append recording it (see
              // `attach`'s `replica` doc). A rotation caught in that window
              // must not duplicate the in-flight row (snapshotted, then
              // appended again to the freshly-truncated WAL). Stress check:
              // the race is a narrow timing window, not reliably
              // reproducible on demand.
              Fsdb.Limits.withSettings [ "wal_rotate_entries", "0" ] (fun () ->
                  attach dir store
                  createDatabase store "db_a" |> ignore
                  createDatabase store "db_b" |> ignore
                  createTable store "db_a" "t" tagColumns [] [] None None |> ignore
                  createTable store "db_b" "t" tagColumns [] [] None None |> ignore

                  let perThread = 300

                  let writer (dbName: string) (tag: string) =
                      fun () ->
                          for i in 1..perThread do
                              insertRows store dbName "t" None [ [ VString(sprintf "%s-%d" tag i) ] ] |> ignore

                  let threads =
                      [ writer "db_a" "a1"; writer "db_a" "a2"; writer "db_b" "b1"; writer "db_b" "b2" ]
                      |> List.map (fun f -> System.Threading.Thread(System.Threading.ThreadStart f))

                  threads |> List.iter (fun t -> t.Start())
                  threads |> List.iter (fun t -> t.Join())
                  awaitRotation dir

                  let reloaded = load dir
                  let countA = rowsOf reloaded "db_a" "t" |> List.length
                  let countB = rowsOf reloaded "db_b" "t" |> List.length
                  Expect.equal countA (2 * perThread) "db_a has exactly its inserted rows, no dup/loss across rotation"
                  Expect.equal countB (2 * perThread) "db_b has exactly its inserted rows, no dup/loss across rotation")

          testCase "the Value binary codec (encodeValue/decodeValue) round-trips VJson non-ASCII text exactly"
          <| fun _ ->
              // No column type ever carries a `VJson` value all the way into
              // a stored row — every JSON-typed column coerces it down to
              // `VString` at write time (`Storage.coerceValue`, `TJson` case;
              // see also the round-trip test above). This pins the WAL/
              // snapshot binary codec's own VJson tag (`Value.encodeValue`
              // 0x08) directly, since no table column can exercise it.
              let original = VJson """{"emoji":"🎉","key":"ünïcödé"}"""
              let w = Writer()
              encodeValue w original
              let r = Reader(w.ToArray())
              Expect.equal (decodeValue r) original "VJson round-trips through encodeValue/decodeValue"

          testCase "the Value binary codec preserves encoded text bytes and charset"
          <| fun _ ->
              for original in
                  [ VEncodedString("ascii", [| 0x80uy |])
                    VEncodedString("ucs2", [| 0xD8uy; 0uy |])
                    VEncodedString("utf8mb3", [| 0xF0uy; 0x9Fuy; 0x98uy; 0x80uy |]) ] do
                  let writer = Writer()
                  encodeValue writer original
                  Expect.equal (decodeValue (Reader(writer.ToArray()))) original "encoded text round-trip"

          testCase "the Value binary codec round-trips component temporal values"
          <| fun _ ->
              let date = tryZeroDate 2020 0 1 |> Option.get
              let dateTime = tryZeroDateTime date 12 34 56 123_000 |> Option.get
              let invalidDate = tryInvalidDate 2023 2 31 |> Option.get
              let invalidDateTime = tryZeroDateTime invalidDate 12 34 56 123_000 |> Option.get

              let time = tryParseTimeValue "-838:59:58.123456" |> Option.get

              for original in [ VZeroDate date; VZeroDateTime dateTime; VZeroDate invalidDate; VZeroDateTime invalidDateTime; VTime time ] do
                  let w = Writer()
                  encodeValue w original
                  let r = Reader(w.ToArray())
                  Expect.equal (decodeValue r) original (sprintf "%A round-trips" original)

          testCase "the Value binary codec retains an out-of-domain ENUM ordinal"
          <| fun _ ->
              let original = VEnumOrdinal 3UL
              let writer = Writer()
              encodeValue writer original
              Expect.equal (decodeValue (Reader(writer.ToArray()))) original "invalid ENUM ordinal round-trips"

          testCase "WAL replay preserves invalid component dates"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store
              let session = Fsdb.Session.create 1 store
              let session, _ = handle session "SET SESSION sql_mode='STRICT_TRANS_TABLES,ALLOW_INVALID_DATES'"
              let session, _ = handle session "CREATE TABLE invalid_dates (d DATE, dt DATETIME(6))"
              let _, inserted = handle session "INSERT INTO invalid_dates VALUES ('2023-02-31', '2023-04-31 12:34:56.123456')"
              Expect.equal inserted (Affected 1UL) "row is persisted"

              match rowsOf (load dir) defaultDatabase "invalid_dates" with
              | [ [| VZeroDate date; VZeroDateTime dateTime |] ] ->
                  Expect.equal (formatZeroDate date) "2023-02-31" "date"
                  Expect.equal (formatZeroDateTime dateTime) "2023-04-31 12:34:56.123456" "datetime"
              | other -> failtestf "expected recovered invalid dates, got %A" other

          testCase "WAL replay preserves allowed invalid date defaults and ALTER values"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store
              let session = Fsdb.Session.create 1 store
              let session, _ = handle session "SET SESSION sql_mode='STRICT_TRANS_TABLES,ALLOW_INVALID_DATES'"
              let session, created = handle session "CREATE TABLE invalid_default (d DATE DEFAULT '2023-02-31')"
              Expect.equal created (Affected 0UL) "the originating session accepts the default"
              let session, created = handle session "CREATE TABLE invalid_alter (d DATE)"
              Expect.equal created (Affected 0UL) "the ALTER table is created"
              let session, inserted = handle session "INSERT INTO invalid_alter VALUES ('2023-04-31')"
              Expect.equal inserted (Affected 1UL) "the invalid date is accepted"
              let session, altered = handle session "ALTER TABLE invalid_alter MODIFY COLUMN d DATE NOT NULL"
              Expect.equal altered (Affected 0UL) "ALTER preserves the allowed value"
              let session, created = handle session "CREATE TABLE invalid_recoerce (d DATE)"
              Expect.equal created (Affected 0UL) "the control table is created"
              let session, inserted = handle session "INSERT INTO invalid_recoerce VALUES ('2023-04-31')"
              Expect.equal inserted (Affected 1UL) "the control value is accepted"
              let session, _ = handle session "SET SESSION sql_mode=''"
              let _, altered = handle session "ALTER TABLE invalid_recoerce MODIFY COLUMN d DATE NOT NULL"
              Expect.equal altered (Affected 0UL) "non-strict ALTER coerces the invalid value"

              let assertDates (recovered: Store) =
                  let defaultColumn = recovered.Catalog.[defaultDatabase].[normalizeTableName "invalid_default"].Columns.Head

                  match defaultColumn.Default with
                  | Some(DConst(VZeroDate date)) ->
                      Expect.equal (formatZeroDate date) "2023-02-31" "the invalid default survives recovery"
                  | other -> failtestf "expected a recovered invalid date default, got %A" other

                  match rowsOf recovered defaultDatabase "invalid_alter" with
                  | [ [| VZeroDate date |] ] ->
                      Expect.equal (formatZeroDate date) "2023-04-31" "ALTER's invalid date survives recovery"
                  | other -> failtestf "expected a recovered ALTER date, got %A" other

                  match rowsOf recovered defaultDatabase "invalid_recoerce" with
                  | [ [| VZeroDate date |] ] ->
                      Expect.equal (formatZeroDate date) "0000-00-00" "ALTER's intended coercion survives recovery"
                  | other -> failtestf "expected a recovered coerced date, got %A" other

              let recovered = load dir
              assertDates recovered
              snapshotNow dir recovered
              load dir |> assertDates

          testCase "WAL replay preserves a zero-date default accepted by the originating session"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store
              let session = Fsdb.Session.create 1 store
              let session, mode = handle session "SET SESSION sql_mode = 'STRICT_TRANS_TABLES'"
              Expect.equal mode (Affected 0UL) "zero-date restrictions disabled"
              let _, created = handle session "CREATE TABLE zero_default (d DATE NOT NULL DEFAULT '0000-00-00')"
              Expect.equal created (Affected 0UL) "the originating session accepts the default"

              let column = (load dir).Catalog.[defaultDatabase].[normalizeTableName "zero_default"].Columns.Head

              match column.Default with
              | Some(DConst(VZeroDate date)) -> Expect.equal (zeroDateParts date) (0, 0, 0) "the normalized default survives WAL replay"
              | other -> failtestf "expected a recovered zero-date default, got %A" other

          testCase "the streamed binary reader rejects impossible lengths before allocating"
          <| fun _ ->
              let encodedLength (length: int64) =
                  let w = Writer()
                  w.WriteByte 0xfeuy
                  w.WriteInt64LE length
                  w.ToArray()

              Expect.throwsT<EndOfStreamException>
                  (fun () -> Fsdb.Binary.StreamReader(new MemoryStream(encodedLength (int64 Int32.MaxValue))).ReadLenEncString() |> ignore)
                  "a declared length beyond the remaining stream is rejected"

              Expect.throwsT<InvalidDataException>
                  (fun () -> Fsdb.Binary.StreamReader(new MemoryStream(encodedLength 0x100000000L)).ReadLenEncString() |> ignore)
                  "a length that cannot fit in an array never wraps through int"

          testCase "WAL transaction nesting beyond the decode limit fails without overflowing the process stack"
          <| fun _ ->
              let dir = tempDataDir ()

              let nested =
                  [ 1..258 ]
                  |> List.fold (fun event _ -> TransactionCommitted [ event ]) (RowsInserted(defaultDatabase, "t", []))

              File.WriteAllBytes(walPath dir, encodeWalRecord nested)
              load dir |> ignore
              Expect.equal (FileInfo(walPath dir).Length) 0L "the rejected first WAL record is truncated"

          testCase "the Value binary codec round-trips the whole BIGINT UNSIGNED range, including the half int64 cannot hold"
          <| fun _ ->
              // `encodeValue`'s 0x09 tag writes the same eight bytes as
              // `VInt`; the tag is what says to read them back unsigned, so
              // the top of the range is exactly where a lost tag shows up.
              for original in [ VUInt 0UL; VUInt 9223372036854775808UL; VUInt UInt64.MaxValue ] do
                  let w = Writer()
                  encodeValue w original
                  let r = Reader(w.ToArray())
                  Expect.equal (decodeValue r) original (sprintf "%A round-trips" original)

          testCase "DOUBLE/DECIMAL/BLOB/DATE values round-trip exactly through real columns, both via a WAL-only reload and a snapshot+reload"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store

              let columns =
                  [ { (mkCol "id" (TInt false)) with Nullable = false; AutoIncrement = true; PrimaryKey = true }
                    mkCol "d" (TDouble false)
                    mkCol "dec" (TDecimal(20, 4, false))
                    mkCol "blb" TBlob
                    mkCol "dt" TDate ]

              createTable store defaultDatabase "codec" columns [] [] None None |> ignore

              // A negative double, a DECIMAL(20,4) at its exact digit ceiling
              // (16 integer digits + 4 fractional = 20, the column's own
              // limit) whose unscaled magnitude (~1e20) exceeds 2^64 and so
              // sets all three of `Decimal.GetBits`' integer words, and a
              // zero-length byte string.
              let row1: Value list =
                  [ VNull; VDouble -1.5e300; VDecimal 9999999999999999.9999M; VBytes [||]; VDate(DateOnly(2026, 8, 18)) ]

              // A 300-byte string (past the 255-byte lenenc-int boundary)
              // and a negative, differently-scaled decimal.
              let bigBytes = Array.init 300 (fun i -> byte (i % 256))
              let row2: Value list =
                  [ VNull; VDouble 3.14159265358979; VDecimal -1234567890123.456M; VBytes bigBytes; VDate(DateOnly(1970, 1, 1)) ]

              insertRows store defaultDatabase "codec" None [ row1; row2 ] |> ignore

              let expected =
                  [ [| VInt 1L; VDouble -1.5e300; VDecimal 9999999999999999.9999M; VBytes [||]; VDate(DateOnly(2026, 8, 18)) |]
                    [| VInt 2L; VDouble 3.14159265358979; VDecimal -1234567890123.4560M; VBytes bigBytes; VDate(DateOnly(1970, 1, 1)) |] ]

              // WAL-only reload: no snapshot has been taken yet.
              let walOnly = load dir
              Expect.equal (rowsOf walOnly defaultDatabase "codec") expected "every value round-trips through a WAL-only reload"

              snapshotNow dir store

              let snapshotted = load dir
              Expect.equal (rowsOf snapshotted defaultDatabase "codec") expected "every value round-trips through a snapshot + reload"

          testCase "WAL replay preserves CREATE and TRUNCATE times"
          <| fun _ ->
              TestSupport.withDirectory "persistence" (fun dir ->
                  let store = load dir
                  attach dir store
                  createTable store defaultDatabase "stable_time" [ mkCol "id" (TInt false) ] [] [] None None |> ignore
                  let expected = store.Catalog.[defaultDatabase].["stable_time"].CreateTime
                  Threading.Thread.Sleep 10
                  let reloaded = load dir
                  let actual = reloaded.Catalog.[defaultDatabase].["stable_time"].CreateTime
                  Expect.equal actual expected "CREATE time"

                  Threading.Thread.Sleep 10
                  truncate store defaultDatabase "stable_time" |> ignore
                  let expected = store.Catalog.[defaultDatabase].["stable_time"].CreateTime
                  Threading.Thread.Sleep 10
                  let reloaded = load dir
                  let actual = reloaded.Catalog.[defaultDatabase].["stable_time"].CreateTime
                  Expect.equal actual expected "TRUNCATE time")

          testCase "a table with a column of every ColumnType survives a restart with byte-identical SHOW CREATE TABLE output"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store

              let allTypeColumns =
                  [ mkCol "c_tinyint" (TTinyInt false)
                    mkCol "c_smallint" (TSmallInt false)
                    mkCol "c_mediumint" (TMediumInt true)
                    mkCol "c_int" (TInt false)
                    mkCol "c_bigint" (TBigInt true)
                    mkCol "c_bit" (TBit 9)
                    mkCol "c_char" (TChar 10)
                    mkCol "c_varchar" (TVarchar 20)
                    mkCol "c_tinytext" TTinyText
                    mkCol "c_text" TText
                    mkCol "c_mediumtext" TMediumText
                    mkCol "c_longtext" TLongText
                    mkCol "c_binary" (TBinary 4)
                    mkCol "c_varbinary" (TVarBinary 8)
                    mkCol "c_tinyblob" TTinyBlob
                    mkCol "c_blob" TBlob
                    mkCol "c_mediumblob" TMediumBlob
                    mkCol "c_longblob" TLongBlob
                    mkCol "c_enum" (TEnum [ "a"; "b" ])
                    mkCol "c_set" (TSet [ "x"; "y" ])
                    mkCol "c_decimal" (TDecimal(10, 2, false))
                    mkCol "c_double" (TDouble false)
                    mkCol "c_float" (TFloat false)
                    mkCol "c_double_unsigned" (TDouble true)
                    mkCol "c_float_unsigned" (TFloat true)
                    mkCol "c_date" TDate
                    mkCol "c_datetime" (TDateTime 3)
                    mkCol "c_timestamp" (TTimestamp 6)
                    mkCol "c_time" (TTime 2)
                    mkCol "c_year" TYear
                    mkCol "c_json" TJson ]

              createTable store defaultDatabase "alltypes" allTypeColumns [] [] None None |> ignore

              let before =
                  match Fsdb.InformationSchema.showCreateTable store.Catalog defaultDatabase "alltypes" with
                  | Ok(_, [ [ _; Some ddl ] ]) -> ddl
                  | other -> failtestf "expected SHOW CREATE TABLE to succeed before restart, got %A" other

              let reloaded = load dir

              let after =
                  match Fsdb.InformationSchema.showCreateTable reloaded.Catalog defaultDatabase "alltypes" with
                  | Ok(_, [ [ _; Some ddl ] ]) -> ddl
                  | other -> failtestf "expected SHOW CREATE TABLE to succeed after restart, got %A" other

              Expect.equal after before "SHOW CREATE TABLE is byte-identical before and after the restart, across every ColumnType tag"

          testCase "RENAME TABLE / CREATE INDEX / DROP INDEX replay from the WAL"
          <| fun _ ->
              // CREATE/DROP INDEX reach the WAL as `AlterTable` actions, so
              // they pin `encodeAlterAction`'s tags; RENAME TABLE has its own
              // statement tag, so it pins `encodeStatement` 0x06.
              let dir = tempDataDir ()
              let store = load dir
              attach dir store
              let session = Fsdb.Session.create 1 store
              let logarithmProbes =
                  [ "LOG(value)", "0e0", "1"
                    "LN(value)", "0e0", "1"
                    "LOG2(value)", "1e0", "2"
                    "LOG10(value)", "1e0", "3" ]
              let verifyLogarithmLookups source recovered =
                  for expression, probe, id in logarithmProbes do
                      let sql = sprintf "SELECT id FROM lookup_log WHERE %s=%s" expression probe
                      Expect.equal
                          (handle (Fsdb.Session.create 60 recovered) sql |> snd)
                          (ResultSet([ "id" ], [ [ Some id ] ]))
                          (sprintf "%s restores %s" source expression)
              let verifyTrigonometricLookups source recovered =
                  for functionName, probe, id in
                      [ "SIN", "0e0", "1"
                        "COS", "1e0", "1"
                        "TAN", "0e0", "1"
                        "ASIN", "0e0", "1"
                        "ACOS", "0e0", "2"
                        "ATAN", "0e0", "1" ] do
                      let sql = sprintf "SELECT id FROM lookup_trig WHERE %s(value)=%s" functionName probe
                      Expect.equal
                          (handle (Fsdb.Session.create 62 recovered) sql |> snd)
                          (ResultSet([ "id" ], [ [ Some id ] ]))
                          (sprintf "%s restores %s" source functionName)
                  Expect.equal
                      (handle (Fsdb.Session.create 64 recovered) "SELECT id FROM lookup_atan_alias WHERE ATAN(value)=0e0" |> snd)
                      (ResultSet([ "id" ], [ [ Some "1" ] ]))
                      (sprintf "%s restores unary ATAN2 as ATAN" source)
              let verifyAngleLookups source recovered =
                  for functionName in [ "COT"; "DEGREES"; "RADIANS" ] do
                      let sql = sprintf "SELECT id FROM lookup_angle WHERE %s(value)>0e0" functionName
                      Expect.equal
                          (handle (Fsdb.Session.create 63 recovered) sql |> snd)
                          (ResultSet([ "id" ], [ [ Some "1" ] ]))
                          (sprintf "%s restores %s" source functionName)

              let run (session: Fsdb.Session.Session) (sql: string) =
                  match handle session sql with
                  | session', Err(code, msg) -> failtestf "%s failed: %d %s" sql code msg
                  | session', _ -> session'

              let session =
                  [ "CREATE TABLE old_name (id INT PRIMARY KEY, c VARCHAR(20))"
                    "INSERT INTO old_name VALUES (1, 'x')"
                    "RENAME TABLE old_name TO new_name" // 0x06
                    "CREATE INDEX ix_c ON new_name (c)" // 0x07
                    "CREATE UNIQUE INDEX ix_lower_c ON new_name ((LOWER(c)))"
                    "CREATE INDEX ix_expression ON new_name ((CASE WHEN c = 'x' THEN lower(c) END))"
                    "CREATE INDEX ix_gone ON new_name (id)"
                    "DROP INDEX ix_gone ON new_name" // 0x08
                    "CREATE TABLE lookup_names (id INT PRIMARY KEY, name VARCHAR(20) COLLATE utf8mb4_bin, INDEX ix_lower_name ((LOWER(name))))"
                    "INSERT INTO lookup_names VALUES (1, 'Reference'), (2, 'REFERENCE')"
                    "CREATE TABLE lookup_upper (id INT PRIMARY KEY, name VARCHAR(20) COLLATE utf8mb4_bin, INDEX ix_upper_name ((UPPER(name))))"
                    "INSERT INTO lookup_upper VALUES (1, 'Reference'), (2, 'REFERENCE')"
                    "CREATE TABLE lookup_trim (id INT PRIMARY KEY, name VARCHAR(20) COLLATE utf8mb4_bin, UNIQUE INDEX ix_trim_name ((TRIM(name))))"
                    "INSERT INTO lookup_trim VALUES (1, ' Reference '), (2, 'Other')"
                    "CREATE TABLE lookup_reverse (id INT PRIMARY KEY, name VARCHAR(20) COLLATE utf8mb4_bin, UNIQUE INDEX ix_reverse_name ((REVERSE(name))))"
                    "INSERT INTO lookup_reverse VALUES (1, 'a😀b'), (2, 'Other')"
                    "CREATE TABLE lookup_chars (id INT PRIMARY KEY, name VARCHAR(20), INDEX ix_name_chars ((CHAR_LENGTH(name))))"
                    "INSERT INTO lookup_chars VALUES (1, 'a😀b'), (2, 'Other')"
                    "CREATE TABLE lookup_octets (id INT PRIMARY KEY, name VARCHAR(20) CHARACTER SET latin1, UNIQUE INDEX ix_name_octets ((OCTET_LENGTH(name))))"
                    "INSERT INTO lookup_octets VALUES (1, 'é'), (2, 'Other')"
                    "CREATE TABLE lookup_bits (id INT PRIMARY KEY, name VARCHAR(20), INDEX ix_name_bits ((BIT_LENGTH(name))))"
                    "INSERT INTO lookup_bits VALUES (1, 'é'), (2, 'Other')"
                    "CREATE TABLE lookup_abs (id INT PRIMARY KEY, value BIGINT, UNIQUE INDEX ix_abs_value ((ABS(value))))"
                    "INSERT INTO lookup_abs VALUES (1, -5), (2, 9)"
                    "CREATE TABLE lookup_coalesced (id INT PRIMARY KEY, value INT, UNIQUE INDEX ix_fallback ((COALESCE(value, 0))))"
                    "INSERT INTO lookup_coalesced VALUES (1, NULL), (2, 5)"
                    "CREATE TABLE lookup_sign (id INT PRIMARY KEY, value INT, INDEX ix_sign_value ((SIGN(value))))"
                    "INSERT INTO lookup_sign VALUES (1, -5), (2, 0), (3, 9)"
                    "CREATE TABLE lookup_isnull (id INT PRIMARY KEY, value INT, INDEX ix_isnull_value ((ISNULL(value))))"
                    "INSERT INTO lookup_isnull VALUES (1, NULL), (2, 0)"
                    "CREATE TABLE lookup_ascii (id INT PRIMARY KEY, value VARCHAR(20) CHARACTER SET latin1, INDEX ix_ascii_value ((ASCII(value))))"
                    "INSERT INTO lookup_ascii VALUES (1, 'é'), (2, 'A')"
                    "CREATE TABLE lookup_ord (id INT PRIMARY KEY, value VARCHAR(20) CHARACTER SET latin1, INDEX ix_ord_value ((ORD(value))))"
                    "INSERT INTO lookup_ord VALUES (1, 'é'), (2, 'A')"
                    "CREATE TABLE lookup_unhex (id INT PRIMARY KEY, value VARCHAR(20), INDEX ix_unhex_value ((UNHEX(value))))"
                    "INSERT INTO lookup_unhex VALUES (1, '41'), (2, '61')"
                    "CREATE TABLE lookup_hex (id INT PRIMARY KEY, value VARCHAR(20), INDEX ix_hex_value ((HEX(value))))"
                    "INSERT INTO lookup_hex VALUES (1, 'A'), (2, 'a')"
                    "CREATE TABLE lookup_digest (id INT PRIMARY KEY, value VARCHAR(20), INDEX ix_md5_value ((MD5(value))), INDEX ix_sha_value ((SHA1(value))))"
                    "INSERT INTO lookup_digest VALUES (1, 'A'), (2, 'B')"
                    "CREATE TABLE lookup_round (id INT PRIMARY KEY, value DECIMAL(8,2), INDEX ix_floor_value ((FLOOR(value))), INDEX ix_ceil_value ((CEIL(value))), INDEX ix_round_value ((ROUND(value))), INDEX ix_sqrt_value ((SQRT(value))), INDEX ix_sqrt_abs ((SQRT(ABS(value)))), INDEX ix_exp_value ((EXP(value))))"
                    "INSERT INTO lookup_round VALUES (1, -2.50), (2, 0.01), (3, 2.99)"
                    "CREATE TABLE lookup_log (id INT PRIMARY KEY, value DECIMAL(8,2), INDEX ix_log_value ((LOG(value))), INDEX ix_ln_value ((LN(value))), INDEX ix_log2_value ((LOG2(value))), INDEX ix_log10_value ((LOG10(value))))"
                    "INSERT INTO lookup_log VALUES (1, 1), (2, 2), (3, 10), (4, NULL)"
                    "CREATE TABLE lookup_trig (id INT PRIMARY KEY, value DOUBLE, INDEX ix_sin ((SIN(value))), INDEX ix_cos ((COS(value))), INDEX ix_tan ((TAN(value))), INDEX ix_asin ((ASIN(value))), INDEX ix_acos ((ACOS(value))), INDEX ix_atan ((ATAN(value))))"
                    "INSERT INTO lookup_trig VALUES (1, 0), (2, 1), (3, -1), (4, NULL), (5, 2)"
                    "CREATE TABLE lookup_atan_alias (id INT PRIMARY KEY, value DOUBLE, INDEX ix_atan2 ((ATAN2(value))))"
                    "INSERT INTO lookup_atan_alias VALUES (1, 0), (2, 1), (3, NULL)"
                    "CREATE TABLE lookup_angle (id INT PRIMARY KEY, value DOUBLE, INDEX ix_cot ((COT(value))), INDEX ix_degrees ((DEGREES(value))), INDEX ix_radians ((RADIANS(value))))"
                    "INSERT INTO lookup_angle VALUES (1, 1), (2, -1), (3, NULL)"
                    "CREATE TABLE lookup_abs_text (id INT PRIMARY KEY, value VARCHAR(20), INDEX ix_abs_text ((ABS(value))))"
                    "SET sql_mode = 'NO_ENGINE_SUBSTITUTION'"
                    "INSERT INTO lookup_abs_text VALUES (1, '12x'), (2, 'Other')"
                    "CREATE TABLE lookup_composite (id INT PRIMARY KEY, tenant_id INT, name VARCHAR(20) COLLATE utf8mb4_bin, INDEX ix_tenant_upper (tenant_id, (UPPER(name))))"
                    "INSERT INTO lookup_composite VALUES (1, 1, 'zeta'), (2, 1, 'Alpha'), (3, 2, 'beta')"
                    "CREATE TABLE lookup_composed (id INT PRIMARY KEY, name VARCHAR(20) COLLATE utf8mb4_bin, UNIQUE INDEX ix_normalized ((UPPER(TRIM(name)))))"
                    "INSERT INTO lookup_composed VALUES (1, ' Reference '), (2, 'Other')" ]
                  |> List.fold run session

              ignore session
              let reloaded = load dir

              Expect.isTrue (databaseExists reloaded defaultDatabase) "database replayed"

              // The rename replayed: rows live under the new name, and the
              // old one is gone rather than lingering as a stale copy.
              Expect.equal (rowsOf reloaded defaultDatabase "new_name") [ [| VInt 1L; VString "x" |] ] "renamed table kept its rows"

              match scanList reloaded defaultDatabase "old_name" with
              | Error(NoSuchTable _) -> ()
              | other -> failtestf "the pre-rename name should be gone, got %A" other

              let indexes =
                  match Map.tryFind defaultDatabase reloaded.Catalog |> Option.bind (Map.tryFind "new_name") with
                  | Some t -> t.Indexes |> List.map (fun ix -> ix.Name) |> List.sort
                  | None -> failtest "new_name missing after reload"

              Expect.equal indexes [ "PRIMARY"; "ix_c"; "ix_expression"; "ix_lower_c" ] "created indexes replayed while the dropped index stayed dropped"

              match Fsdb.InformationSchema.showCreateTable reloaded.Catalog defaultDatabase "new_name" with
              | Ok(_, [ [ _; Some ddl ] ]) -> Expect.stringContains ddl "KEY `ix_expression` (((case" "expression index survives recovery"
              | other -> failtestf "expected recovered expression DDL, got %A" other

              match handle (Fsdb.Session.create 2 reloaded) "INSERT INTO new_name VALUES (2, 'X')" |> snd with
              | Err(1062, _) -> ()
              | other -> failtestf "expected the recovered functional index to reject a duplicate, got %A" other

              match handle (Fsdb.Session.create 3 reloaded) "SELECT id FROM lookup_names WHERE LOWER(name) = 'reference' ORDER BY id" |> snd with
              | ResultSet(_, rows) -> Expect.equal rows [ [ Some "1" ]; [ Some "2" ] ] "the recovered functional bucket returns both rows"
              | other -> failtestf "expected recovered functional lookup rows, got %A" other

              match handle (Fsdb.Session.create 4 reloaded) "SELECT id FROM lookup_upper WHERE UPPER(name) = 'REFERENCE' ORDER BY id" |> snd with
              | ResultSet(_, rows) -> Expect.equal rows [ [ Some "1" ]; [ Some "2" ] ] "the recovered uppercase bucket returns both rows"
              | other -> failtestf "expected recovered uppercase lookup rows, got %A" other

              match handle (Fsdb.Session.create 5 reloaded) "SELECT id FROM lookup_trim WHERE TRIM(name) = 'Reference'" |> snd with
              | ResultSet(_, rows) -> Expect.equal rows [ [ Some "1" ] ] "the recovered trimmed bucket returns its row"
              | other -> failtestf "expected recovered trimmed lookup rows, got %A" other

              match handle (Fsdb.Session.create 6 reloaded) "INSERT INTO lookup_trim VALUES (3, 'Reference')" |> snd with
              | Err(1062, _) -> ()
              | other -> failtestf "expected the recovered trimmed unique key to reject a duplicate, got %A" other

              match handle (Fsdb.Session.create 7 reloaded) "SELECT id FROM lookup_reverse WHERE REVERSE(name) = 'b😀a'" |> snd with
              | ResultSet(_, rows) -> Expect.equal rows [ [ Some "1" ] ] "the recovered reverse bucket returns its row"
              | other -> failtestf "expected recovered reverse lookup rows, got %A" other

              match handle (Fsdb.Session.create 8 reloaded) "INSERT INTO lookup_reverse VALUES (3, 'a😀b')" |> snd with
              | Err(1062, _) -> ()
              | other -> failtestf "expected the recovered reverse unique key to reject a duplicate, got %A" other

              match handle (Fsdb.Session.create 9 reloaded) "SELECT id FROM lookup_chars WHERE CHARACTER_LENGTH(name) = 3" |> snd with
              | ResultSet(_, rows) -> Expect.equal rows [ [ Some "1" ] ] "the recovered character-length bucket returns its row"
              | other -> failtestf "expected recovered character-length lookup rows, got %A" other

              match handle (Fsdb.Session.create 10 reloaded) "SELECT id FROM lookup_octets WHERE LENGTH(name) = 1" |> snd with
              | ResultSet(_, rows) -> Expect.equal rows [ [ Some "1" ] ] "the recovered byte-length bucket retains its charset"
              | other -> failtestf "expected recovered byte-length lookup rows, got %A" other

              match handle (Fsdb.Session.create 11 reloaded) "INSERT INTO lookup_octets VALUES (3, 'x')" |> snd with
              | Err(1062, _) -> ()
              | other -> failtestf "expected the recovered byte-length unique key to reject a duplicate, got %A" other

              match handle (Fsdb.Session.create 12 reloaded) "SELECT id FROM lookup_bits WHERE BIT_LENGTH(name) = 16" |> snd with
              | ResultSet(_, rows) -> Expect.equal rows [ [ Some "1" ] ] "the recovered bit-length bucket returns its row"
              | other -> failtestf "expected recovered bit-length lookup rows, got %A" other

              match handle (Fsdb.Session.create 13 reloaded) "SELECT id FROM lookup_abs WHERE ABS(value) = 5" |> snd with
              | ResultSet(_, rows) -> Expect.equal rows [ [ Some "1" ] ] "the recovered absolute-value bucket returns its row"
              | other -> failtestf "expected recovered absolute-value lookup rows, got %A" other

              let coalescedPlan =
                  handle (Fsdb.Session.create 58 reloaded) "EXPLAIN SELECT id FROM lookup_coalesced WHERE COALESCE(value, 0) = 0"
                  |> snd
                  |> TestSupport.Sql.explainRow

              Expect.equal coalescedPlan.Key (Some "ix_fallback") "WAL recovery rebuilds the NULL fallback key"

              match handle (Fsdb.Session.create 58 reloaded) "INSERT INTO lookup_coalesced VALUES (3, 0)" |> snd with
              | Err(1062, _) -> ()
              | other -> failtestf "expected the recovered fallback key to reject zero, got %A" other

              match handle (Fsdb.Session.create 20 reloaded) "SELECT id FROM lookup_sign WHERE SIGN(value) = -1" |> snd with
              | ResultSet(_, rows) -> Expect.equal rows [ [ Some "1" ] ] "the recovered sign bucket returns its row"
              | other -> failtestf "expected recovered sign lookup rows, got %A" other

              let signPlan =
                  handle (Fsdb.Session.create 21 reloaded) "EXPLAIN SELECT id FROM lookup_sign WHERE SIGN(value) = -1"
                  |> snd
                  |> TestSupport.Sql.explainRow

              Expect.equal signPlan.Key (Some "ix_sign_value") "WAL recovery rebuilds the sign index"

              match handle (Fsdb.Session.create 26 reloaded) "SELECT id FROM lookup_isnull WHERE ISNULL(value) = 1" |> snd with
              | ResultSet(_, rows) -> Expect.equal rows [ [ Some "1" ] ] "WAL recovery rebuilds the NULL-result index"
              | other -> failtestf "expected recovered ISNULL lookup rows, got %A" other

              let isNullPlan =
                  handle (Fsdb.Session.create 27 reloaded) "EXPLAIN SELECT id FROM lookup_isnull WHERE ISNULL(value) = 1"
                  |> snd
                  |> TestSupport.Sql.explainRow

              Expect.equal isNullPlan.Key (Some "ix_isnull_value") "the recovered ISNULL lookup reports its key"

              match handle (Fsdb.Session.create 29 reloaded) "SELECT id FROM lookup_ascii WHERE ASCII(value) = 233" |> snd with
              | ResultSet(_, rows) -> Expect.equal rows [ [ Some "1" ] ] "WAL recovery rebuilds the first-byte index"
              | other -> failtestf "expected recovered ASCII lookup rows, got %A" other

              let asciiPlan =
                  handle (Fsdb.Session.create 30 reloaded) "EXPLAIN SELECT id FROM lookup_ascii WHERE ASCII(value) = 233"
                  |> snd
                  |> TestSupport.Sql.explainRow

              Expect.equal asciiPlan.Key (Some "ix_ascii_value") "the recovered ASCII lookup reports its key"

              match handle (Fsdb.Session.create 32 reloaded) "SELECT id FROM lookup_ord WHERE ORD(value) = 233" |> snd with
              | ResultSet(_, rows) -> Expect.equal rows [ [ Some "1" ] ] "WAL recovery rebuilds the ordinal index"
              | other -> failtestf "expected recovered ORD lookup rows, got %A" other

              let ordPlan =
                  handle (Fsdb.Session.create 33 reloaded) "EXPLAIN SELECT id FROM lookup_ord WHERE ORD(value) = 233"
                  |> snd
                  |> TestSupport.Sql.explainRow

              Expect.equal ordPlan.Key (Some "ix_ord_value") "the recovered ORD lookup reports its key"

              match handle (Fsdb.Session.create 35 reloaded) "SELECT id FROM lookup_unhex WHERE UNHEX(value) = X'41'" |> snd with
              | ResultSet(_, rows) -> Expect.equal rows [ [ Some "1" ] ] "WAL recovery rebuilds the decoded-byte index"
              | other -> failtestf "expected recovered UNHEX lookup rows, got %A" other

              let unhexPlan =
                  handle (Fsdb.Session.create 36 reloaded) "EXPLAIN SELECT id FROM lookup_unhex WHERE UNHEX(value) = X'41'"
                  |> snd
                  |> TestSupport.Sql.explainRow

              Expect.equal unhexPlan.Key (Some "ix_unhex_value") "the recovered UNHEX lookup reports its key"

              match handle (Fsdb.Session.create 38 reloaded) "SELECT id FROM lookup_hex WHERE HEX(value) = '41'" |> snd with
              | ResultSet(_, rows) -> Expect.equal rows [ [ Some "1" ] ] "WAL recovery rebuilds the encoded-text index"
              | other -> failtestf "expected recovered HEX lookup rows, got %A" other

              let hexPlan =
                  handle (Fsdb.Session.create 39 reloaded) "EXPLAIN SELECT id FROM lookup_hex WHERE HEX(value) = '41'"
                  |> snd
                  |> TestSupport.Sql.explainRow

              Expect.equal hexPlan.Key (Some "ix_hex_value") "the recovered HEX lookup reports its key"

              match handle (Fsdb.Session.create 41 reloaded) "SELECT id FROM lookup_digest WHERE MD5(value) = MD5('A')" |> snd with
              | ResultSet(_, rows) -> Expect.equal rows [ [ Some "1" ] ] "WAL recovery rebuilds the MD5 index"
              | other -> failtestf "expected recovered MD5 lookup rows, got %A" other

              let digestPlan =
                  handle (Fsdb.Session.create 42 reloaded) "EXPLAIN SELECT id FROM lookup_digest WHERE SHA1(value) = SHA1('A')"
                  |> snd
                  |> TestSupport.Sql.explainRow

              Expect.equal digestPlan.Key (Some "ix_sha_value") "the recovered SHA1 lookup reports its key"

              match handle (Fsdb.Session.create 23 reloaded) "SELECT id FROM lookup_round WHERE FLOOR(value) = 2" |> snd with
              | ResultSet(_, rows) -> Expect.equal rows [ [ Some "3" ] ] "WAL recovery rebuilds the floor index"
              | other -> failtestf "expected recovered floor lookup rows, got %A" other

              match handle (Fsdb.Session.create 24 reloaded) "SELECT id FROM lookup_round WHERE CEILING(value) = 1" |> snd with
              | ResultSet(_, rows) -> Expect.equal rows [ [ Some "2" ] ] "WAL recovery rebuilds the ceiling index"
              | other -> failtestf "expected recovered ceiling lookup rows, got %A" other

              match handle (Fsdb.Session.create 52 reloaded) "SELECT id FROM lookup_round WHERE ROUND(value) = -3" |> snd with
              | ResultSet(_, rows) -> Expect.equal rows [ [ Some "1" ] ] "WAL recovery rebuilds the rounded index"
              | other -> failtestf "expected recovered rounded lookup rows, got %A" other

              match handle (Fsdb.Session.create 54 reloaded) "SELECT id FROM lookup_round WHERE SQRT(value) > 1e0" |> snd with
              | ResultSet(_, rows) -> Expect.equal rows [ [ Some "3" ] ] "WAL recovery rebuilds the square-root index"
              | other -> failtestf "expected recovered square-root lookup rows, got %A" other

              match handle (Fsdb.Session.create 58 reloaded) "SELECT id FROM lookup_round WHERE EXP(value) > 2e0" |> snd with
              | ResultSet(_, rows) -> Expect.equal rows [ [ Some "3" ] ] "WAL recovery rebuilds the exponential index"
              | other -> failtestf "expected recovered exponential lookup rows, got %A" other

              verifyLogarithmLookups "WAL replay" reloaded
              verifyTrigonometricLookups "WAL replay" reloaded
              verifyAngleLookups "WAL replay" reloaded

              match handle (Fsdb.Session.create 56 reloaded) "SELECT id FROM lookup_round WHERE SQRT(ABS(value)) > 1e0 ORDER BY id" |> snd with
              | ResultSet(_, rows) -> Expect.equal rows [ [ Some "1" ]; [ Some "3" ] ] "WAL recovery rebuilds the composed numeric index"
              | other -> failtestf "expected recovered composed numeric lookup rows, got %A" other

              match handle (Fsdb.Session.create 14 reloaded) "INSERT INTO lookup_abs VALUES (3, 5)" |> snd with
              | Err(1062, _) -> ()
              | other -> failtestf "expected the recovered absolute-value unique key to reject a duplicate, got %A" other

              match handle (Fsdb.Session.create 15 reloaded) "SELECT id FROM lookup_abs_text WHERE ABS(value) = 12" |> snd with
              | ResultSet(_, rows) -> Expect.equal rows [ [ Some "1" ] ] "recovery rebuilds truncated text ABS keys silently"
              | other -> failtestf "expected recovered text absolute-value lookup rows, got %A" other

              let recoveredOrderPlan =
                  handle (Fsdb.Session.create 16 reloaded) "EXPLAIN SELECT id FROM lookup_upper ORDER BY UPPER(name)"
                  |> snd
                  |> TestSupport.Sql.explainRow

              Expect.equal recoveredOrderPlan.AccessType (Some "index") "recovery rebuilds transformed order entries"
              Expect.equal recoveredOrderPlan.Key (Some "ix_upper_name") "the recovered functional order reports its key"

              let recoveredCompositePlan =
                  handle
                      (Fsdb.Session.create 17 reloaded)
                      "EXPLAIN SELECT id FROM lookup_composite WHERE tenant_id = 1 ORDER BY UPPER(name)"
                  |> snd
                  |> TestSupport.Sql.explainRow

              Expect.equal recoveredCompositePlan.AccessType (Some "index") "recovery rebuilds composite transformed entries"
              Expect.equal recoveredCompositePlan.Key (Some "ix_tenant_upper") "the recovered composite order reports its key"

              let recoveredComposedPlan =
                  handle
                      (Fsdb.Session.create 18 reloaded)
                      "EXPLAIN SELECT id FROM lookup_composed WHERE UCASE(TRIM(name)) = 'REFERENCE'"
                  |> snd
                  |> TestSupport.Sql.explainRow

              Expect.equal recoveredComposedPlan.AccessType (Some "const") "recovery rebuilds composed equality buckets"
              Expect.equal recoveredComposedPlan.Key (Some "ix_normalized") "the recovered composition reports its key"

              match handle (Fsdb.Session.create 19 reloaded) "INSERT INTO lookup_composed VALUES (3, 'REFERENCE')" |> snd with
              | Err(1062, _) -> ()
              | other -> failtestf "expected recovered composed uniqueness to reject a duplicate, got %A" other

              snapshotNow dir reloaded
              let fromSnapshot = load dir

              match handle (Fsdb.Session.create 22 fromSnapshot) "SELECT id FROM lookup_sign WHERE SIGN(value) = 1" |> snd with
              | ResultSet(_, rows) -> Expect.equal rows [ [ Some "3" ] ] "the snapshot restores the sign index"
              | other -> failtestf "expected snapshot sign lookup rows, got %A" other

              match handle (Fsdb.Session.create 28 fromSnapshot) "SELECT id FROM lookup_isnull WHERE ISNULL(value) = 0" |> snd with
              | ResultSet(_, rows) -> Expect.equal rows [ [ Some "2" ] ] "the snapshot restores the ISNULL index"
              | other -> failtestf "expected snapshot ISNULL lookup rows, got %A" other

              match handle (Fsdb.Session.create 31 fromSnapshot) "SELECT id FROM lookup_ascii WHERE ASCII(value) = 65" |> snd with
              | ResultSet(_, rows) -> Expect.equal rows [ [ Some "2" ] ] "the snapshot restores the ASCII index"
              | other -> failtestf "expected snapshot ASCII lookup rows, got %A" other

              match handle (Fsdb.Session.create 34 fromSnapshot) "SELECT id FROM lookup_ord WHERE ORD(value) = 65" |> snd with
              | ResultSet(_, rows) -> Expect.equal rows [ [ Some "2" ] ] "the snapshot restores the ORD index"
              | other -> failtestf "expected snapshot ORD lookup rows, got %A" other

              match handle (Fsdb.Session.create 37 fromSnapshot) "SELECT id FROM lookup_unhex WHERE UNHEX(value) = X'61'" |> snd with
              | ResultSet(_, rows) -> Expect.equal rows [ [ Some "2" ] ] "the snapshot restores the UNHEX index"
              | other -> failtestf "expected snapshot UNHEX lookup rows, got %A" other

              match handle (Fsdb.Session.create 40 fromSnapshot) "SELECT id FROM lookup_hex WHERE HEX(value) = '61'" |> snd with
              | ResultSet(_, rows) -> Expect.equal rows [ [ Some "2" ] ] "the snapshot restores the HEX index"
              | other -> failtestf "expected snapshot HEX lookup rows, got %A" other

              match handle (Fsdb.Session.create 43 fromSnapshot) "SELECT id FROM lookup_digest WHERE SHA1(value) = SHA1('B')" |> snd with
              | ResultSet(_, rows) -> Expect.equal rows [ [ Some "2" ] ] "the snapshot restores the SHA1 index"
              | other -> failtestf "expected snapshot SHA1 lookup rows, got %A" other

              match handle (Fsdb.Session.create 25 fromSnapshot) "SELECT id FROM lookup_round WHERE CEIL(value) = -2" |> snd with
              | ResultSet(_, rows) -> Expect.equal rows [ [ Some "1" ] ] "the snapshot restores the ceiling index"
              | other -> failtestf "expected snapshot ceiling lookup rows, got %A" other

              match handle (Fsdb.Session.create 53 fromSnapshot) "SELECT id FROM lookup_round WHERE ROUND(value) = 3" |> snd with
              | ResultSet(_, rows) -> Expect.equal rows [ [ Some "3" ] ] "the snapshot restores the rounded index"
              | other -> failtestf "expected snapshot rounded lookup rows, got %A" other

              match handle (Fsdb.Session.create 55 fromSnapshot) "SELECT id FROM lookup_round WHERE SQRT(value) > 1e0" |> snd with
              | ResultSet(_, rows) -> Expect.equal rows [ [ Some "3" ] ] "the snapshot restores the square-root index"
              | other -> failtestf "expected snapshot square-root lookup rows, got %A" other

              match handle (Fsdb.Session.create 59 fromSnapshot) "SELECT id FROM lookup_round WHERE EXP(value) > 2e0" |> snd with
              | ResultSet(_, rows) -> Expect.equal rows [ [ Some "3" ] ] "the snapshot restores the exponential index"
              | other -> failtestf "expected snapshot exponential lookup rows, got %A" other

              verifyLogarithmLookups "snapshot" fromSnapshot
              verifyTrigonometricLookups "snapshot" fromSnapshot
              verifyAngleLookups "snapshot" fromSnapshot

              match handle (Fsdb.Session.create 57 fromSnapshot) "SELECT id FROM lookup_round WHERE SQRT(ABS(value)) > 1e0 ORDER BY id" |> snd with
              | ResultSet(_, rows) -> Expect.equal rows [ [ Some "1" ]; [ Some "3" ] ] "the snapshot restores the composed numeric index"
              | other -> failtestf "expected snapshot composed numeric lookup rows, got %A" other

          testCase "every Op tag and every ALTER action survives a WAL round-trip"
          <| fun _ ->
              // `encodeOp`/`encodeAlterAction` are reachable from ordinary SQL
              // — any operator can appear in a generated column's expression,
              // and every action is an ALTER a migration can issue — but most
              // tags had no test, so a wrong byte would only surface as a
              // database that won't reopen. One table exercises the operator
              // set; one ALTER sequence exercises the action set.
              let dir = tempDataDir ()
              let store = load dir
              attach dir store
              let session = Fsdb.Session.create 1 store

              let run (session: Fsdb.Session.Session) (sql: string) =
                  match handle session sql with
                  | _, Err(code, msg) -> failtestf "%s failed: %d %s" sql code msg
                  | session', _ -> session'

              // One generated column per operator tag (0x01-0x0E).
              let ddl =
                  "CREATE TABLE ops (a INT, b INT, "
                  + "g_and INT GENERATED ALWAYS AS (a > 0 AND b > 0) STORED, "
                  + "g_or INT GENERATED ALWAYS AS (a > 0 OR b > 0) STORED, "
                  + "g_eq INT GENERATED ALWAYS AS (a = b) STORED, "
                  + "g_neq INT GENERATED ALWAYS AS (a <> b) STORED, "
                  + "g_lt INT GENERATED ALWAYS AS (a < b) STORED, "
                  + "g_lte INT GENERATED ALWAYS AS (a <= b) STORED, "
                  + "g_gt INT GENERATED ALWAYS AS (a > b) STORED, "
                  + "g_gte INT GENERATED ALWAYS AS (a >= b) STORED, "
                  + "g_add INT GENERATED ALWAYS AS (a + b) STORED, "
                  + "g_sub INT GENERATED ALWAYS AS (a - b) STORED, "
                  + "g_mul INT GENERATED ALWAYS AS (a * b) STORED, "
                  + "g_div DOUBLE GENERATED ALWAYS AS (a / b) STORED, "
                  + "g_intdiv INT GENERATED ALWAYS AS (a DIV b) STORED, "
                  + "g_nseq INT GENERATED ALWAYS AS (a <=> b) STORED)"

              let session = [ ddl; "INSERT INTO ops (a, b) VALUES (7, 2)" ] |> List.fold run session

              // One ALTER per action tag.
              let session =
                  [ "CREATE TABLE parent (id INT PRIMARY KEY)"
                    "CREATE TABLE acts (id INT, spare INT, note VARCHAR(20), pid INT)"
                    "ALTER TABLE acts ADD COLUMN extra INT"
                    "ALTER TABLE acts DROP COLUMN spare"
                    "ALTER TABLE acts MODIFY COLUMN note VARCHAR(40)"
                    "ALTER TABLE acts CHANGE COLUMN note remark VARCHAR(60)"
                    "ALTER TABLE acts RENAME COLUMN remark TO comment"
                    "ALTER TABLE acts ADD INDEX ix_extra (extra)"
                    "ALTER TABLE acts DROP INDEX ix_extra"
                    "ALTER TABLE acts ADD INDEX ix_old (extra)"
                    "ALTER TABLE acts RENAME INDEX ix_old TO ix_new"
                    "ALTER TABLE acts ADD CONSTRAINT fk_p FOREIGN KEY (pid) REFERENCES parent(id)"
                    "ALTER TABLE acts DROP FOREIGN KEY fk_p"
                    "ALTER TABLE acts ADD PRIMARY KEY (id)"
                    "ALTER TABLE acts DROP PRIMARY KEY"
                    "ALTER TABLE acts ADD PRIMARY KEY (id DESC, pid ASC)"
                    "ALTER TABLE acts ALTER COLUMN extra SET DEFAULT 9"
                    "ALTER TABLE acts CONVERT TO CHARACTER SET latin1"
                    "ALTER TABLE acts AUTO_INCREMENT = 500" ]
                  |> List.fold run session

              ignore session
              let reloaded = load dir

              // Insert *after* the reload so the generated columns are
              // recomputed from the decoded expressions. Asserting on the
              // pre-restart row instead would pass with any operator tag,
              // since STORED columns replay their stored values.
              let reloadedSession = Fsdb.Session.create 2 reloaded

              match handle reloadedSession "INSERT INTO ops (a, b) VALUES (7, 2)" with
              | _, Err(code, msg) -> failtestf "post-reload insert failed: %d %s" code msg
              | _ -> ()

              // 7 and 2 give a distinct answer per operator, so the recomputed
              // row pins which operator each tag decoded to.
              match scanList reloaded defaultDatabase "ops" with
              | Ok(cols, [ _; row ]) ->
                  let value name =
                      cols
                      |> List.tryFindIndex (fun c -> String.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase))
                      |> Option.map (fun i -> row.[i])

                  Expect.equal (value "g_and") (Some(VInt 1L)) "AND"
                  Expect.equal (value "g_or") (Some(VInt 1L)) "OR"
                  Expect.equal (value "g_eq") (Some(VInt 0L)) "="
                  Expect.equal (value "g_neq") (Some(VInt 1L)) "<>"
                  Expect.equal (value "g_lt") (Some(VInt 0L)) "<"
                  Expect.equal (value "g_lte") (Some(VInt 0L)) "<="
                  Expect.equal (value "g_gt") (Some(VInt 1L)) ">"
                  Expect.equal (value "g_gte") (Some(VInt 1L)) ">="
                  Expect.equal (value "g_add") (Some(VInt 9L)) "+"
                  Expect.equal (value "g_sub") (Some(VInt 5L)) "-"
                  Expect.equal (value "g_mul") (Some(VInt 14L)) "*"
                  Expect.equal (value "g_div") (Some(VDouble 3.5)) "/"
                  Expect.equal (value "g_intdiv") (Some(VInt 3L)) "DIV"
                  Expect.equal (value "g_nseq") (Some(VInt 0L)) "<=>"
              | other -> failtestf "ops table did not survive the reload: %A" other

              match Map.tryFind defaultDatabase reloaded.Catalog |> Option.bind (Map.tryFind "acts") with
              | Some t ->
                  let names = t.Columns |> List.map (fun c -> c.Name.ToLowerInvariant()) |> List.sort
                  Expect.equal names [ "comment"; "extra"; "id"; "pid" ] "add/drop/change/rename column all replayed"
                  Expect.isEmpty t.ForeignKeys "the dropped foreign key stayed dropped"
                  Expect.equal (t.Indexes |> List.filter (fun ix -> ix.Name = "ix_extra")) [] "the dropped index stayed dropped"
                  Expect.isTrue (t.Indexes |> List.exists (fun ix -> ix.Name = "ix_new")) "the renamed index replayed"
                  let primary = t.Columns |> List.choose (fun column -> if column.PrimaryKey then Some column.Name else None)
                  Expect.equal primary [ "id"; "pid" ] "primary key replacement replayed"
                  let primaryIndex = t.Indexes |> List.find (fun index -> index.Name = "PRIMARY")
                  Expect.equal (primaryIndex.KeyColumns |> List.map _.Direction) [ Desc; Asc ] "primary-key directions replayed"
                  Expect.equal
                      (t.Columns |> List.find (fun c -> c.Name = "extra") |> _.Default)
                      (Some(DConst(VInt 9L)))
                      "ALTER COLUMN SET DEFAULT replayed"
                  Expect.equal t.TableCharset (Some "latin1") "charset conversion replayed"
                  Expect.equal t.TableCollation (Some "latin1_swedish_ci") "default collation replayed"
                  Expect.equal t.NextAutoId 500L "AUTO_INCREMENT seed replayed"
              | None -> failtest "acts table missing after reload"

          testCase "a multi-pair RENAME TABLE is one WAL event, so replay can't apply half of it"
          <| fun _ ->
              // MySQL's RENAME TABLE is atomic across its pairs. Emitting one
              // `alterTable` per pair would log N independently-replayable
              // events, and a WAL truncated between them (the torn-tail case
              // `replayWal` handles) would restore `a` renamed and `c` not.
              let dir = tempDataDir ()
              let store = load dir
              attach dir store
              let session = Fsdb.Session.create 1 store

              let run (session: Fsdb.Session.Session) (sql: string) =
                  match handle session sql with
                  | _, Err(code, msg) -> failtestf "%s failed: %d %s" sql code msg
                  | session', _ -> session'

              let session =
                  [ "CREATE TABLE a (id INT PRIMARY KEY)"
                    "CREATE TABLE c (id INT PRIMARY KEY)"
                    "INSERT INTO a VALUES (1)"
                    "INSERT INTO c VALUES (2)" ]
                  |> List.fold run session

              // One statement, both pairs.
              run session "RENAME TABLE a TO b, c TO d" |> ignore

              let reloaded = load dir

              let tables =
                  Map.tryFind defaultDatabase reloaded.Catalog
                  |> Option.map (Map.toList >> List.map fst >> List.sort)
                  |> Option.defaultValue []

              Expect.equal tables [ "b"; "d" ] "both renames replayed, neither original name lingers"
              Expect.equal (rowsOf reloaded defaultDatabase "b") [ [| VInt 1L |] ] "b kept a's row"
              Expect.equal (rowsOf reloaded defaultDatabase "d") [ [| VInt 2L |] ] "d kept c's row"

          testCase "a cross-database rename survives WAL replay and snapshot replacement"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store
              let session = Fsdb.Session.create 1 store

              let run (session: Fsdb.Session.Session) sql =
                  let next, result = handle session sql
                  TestSupport.Sql.expectOk result sql
                  next

              let session = run session "CREATE DATABASE archive"
              let session = run session "CREATE TABLE movable (id INT PRIMARY KEY, label VARCHAR(20))"
              let session = run session "INSERT INTO movable VALUES (1, 'kept')"
              let session = run session "RENAME TABLE fsdb.movable TO archive.moved"
              let session = run session "CREATE TABLE alter_movable (id INT PRIMARY KEY)"
              let session = run session "INSERT INTO alter_movable VALUES (2)"
              let _ = run session "ALTER TABLE alter_movable ADD COLUMN label VARCHAR(20) DEFAULT 'altered', RENAME TO archive.alter_moved"

              let reloaded = load dir
              Expect.equal (rowsOf reloaded "archive" "moved") [ [| VInt 1L; VString "kept" |] ] "WAL replay keeps the moved table"
              Expect.equal (rowsOf reloaded "archive" "alter_moved") [ [| VInt 2L; VString "altered" |] ] "WAL replay keeps the altered move"

              match scan reloaded defaultDatabase "movable" with
              | Error(NoSuchTable _) -> ()
              | other -> failtestf "expected the WAL-replayed source to be absent, got %A" other

              snapshotNow dir reloaded
              let snapshotted = load dir
              Expect.equal (rowsOf snapshotted "archive" "moved") [ [| VInt 1L; VString "kept" |] ] "the snapshot keeps the moved table"
              Expect.equal (rowsOf snapshotted "archive" "alter_moved") [ [| VInt 2L; VString "altered" |] ] "the snapshot keeps the altered move"

          testCase "a GENERATED column using CASE/LIKE ESCAPE/IN/BETWEEN/row comparison/CAST/CONCAT survives a restart and still computes correctly"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store
              let session = Fsdb.Session.create 1 store

              let run (session: Fsdb.Session.Session) (sql: string) =
                  let session', result = handle session sql

                  match result with
                  | Err(code, msg) -> failtestf "%s failed: %d %s" sql code msg
                  | _ -> ()

                  session'

              let ddl =
                  "CREATE TABLE g ("
                  + "a INT, name VARCHAR(20), "
                  + "case_full VARCHAR(20) AS (CASE WHEN a > 10 THEN 'big' WHEN a > 0 THEN 'small' ELSE 'non-positive' END) STORED, "
                  + "case_bare VARCHAR(20) AS (CASE WHEN a = 1 THEN 'one' END) STORED, "
                  + "like_esc INT AS (name LIKE '50!%' ESCAPE '!') STORED, "
                  + "in_set INT AS (a IN (1, 2, 3)) STORED, "
                  + "betw INT AS (a BETWEEN 1 AND 10) STORED, "
                  + "row_eq INT AS (ROW(a, name) = ROW(5, '50%')) STORED, "
                  + "casted VARCHAR(20) AS (CAST(a AS CHAR)) STORED, "
                  + "conc VARCHAR(30) AS (CONCAT('x-', a)) STORED)"

              let session = run session ddl

              // Restart *before* any row exists, so the row below is
              // computed entirely by the reloaded store's own generated-
              // column expressions, not carried over from the live one.
              let reloaded = load dir
              let session2 = Fsdb.Session.create 1 reloaded
              let session2 = run session2 "INSERT INTO g (a, name) VALUES (5, '50%')"

              match handle session2 "SELECT case_full, case_bare, like_esc, in_set, betw, row_eq, casted, conc FROM g" |> snd with
              | ResultSet(_, [ row ]) ->
                  Expect.equal
                      row
                      [ Some "small"; None; Some "1"; Some "0"; Some "1"; Some "1"; Some "5"; Some "x-5" ]
                      "every generated expression computes correctly post-reload"
              | other -> failtestf "expected one row back, got %A" other

              ignore session

          testCase "WAL-only replay (no snapshot ever taken) reproduces ADD COLUMN AFTER, ADD PRIMARY KEY, a FOREIGN KEY add+drop, CREATE/DROP INDEX, TRUNCATE, DROP TABLE, and DROP DATABASE"
          <| fun _ ->
              let dir = tempDataDir ()
              let store = load dir
              attach dir store
              let session = Fsdb.Session.create 1 store

              let run (session: Fsdb.Session.Session) (sql: string) =
                  let session', result = handle session sql

                  match result with
                  | Err(code, msg) -> failtestf "%s failed: %d %s" sql code msg
                  | _ -> ()

                  session'

              let session = run session "CREATE DATABASE db2"
              let session = run session "CREATE TABLE p (id INT NOT NULL)"
              let session = run session "CREATE TABLE hp (id INT) PARTITION BY HASH(id) PARTITIONS 2"
              let session = run session "ALTER TABLE hp ADD PARTITION PARTITIONS 1"
              let session = run session "INSERT INTO hp VALUES (0),(1),(2),(3),(4),(5)"
              let session = run session "ALTER TABLE hp TRUNCATE PARTITION p1"
              let session = run session "ALTER TABLE p ADD PRIMARY KEY (id)"
              let session = run session "INSERT INTO p (id) VALUES (1)"
              let session = run session "CREATE TABLE t (id INT NOT NULL, name VARCHAR(20))"
              let session = run session "ALTER TABLE t ADD COLUMN extra VARCHAR(10) AFTER id"
              let session = run session "ALTER TABLE t ADD CONSTRAINT fk_t_p FOREIGN KEY (id) REFERENCES p (id)"
              let session = run session "ALTER TABLE t DROP FOREIGN KEY fk_t_p"
              let session = run session "CREATE INDEX ix_name ON t (name)"
              let session = run session "DROP INDEX ix_name ON t"
              let session = run session "INSERT INTO t (id, extra, name) VALUES (1, 'e1', 'n1'), (2, 'e2', 'n2')"
              let session = run session "TRUNCATE TABLE t"
              let session = run session "DROP TABLE p"
              let session = run session "DROP DATABASE db2"
              ignore session

              // `snapshotNow` is never called above — the catalog reaches
              // this restart as WAL records only (barring an unrelated
              // background rotation via `attach`'s size/entry threshold,
              // which a handful of statements never crosses), so `load`
              // rebuilds it entirely through `applyDdl`/`applyEvent` replay.
              let reloaded = load dir

              match Fsdb.InformationSchema.showCreateTable reloaded.Catalog defaultDatabase "t" with
              | Ok(_, [ [ _; Some ddl ] ]) ->
                  Expect.stringContains ddl "`extra`" "the AFTER-positioned ADD COLUMN survives"
                  Expect.isFalse (ddl.Contains "FOREIGN KEY") "the added-then-dropped foreign key is gone"
                  Expect.isFalse (ddl.Contains "ix_name") "the created-then-dropped index is gone"
              | other -> failtestf "expected table 't' to reload, got %A" other

              Expect.isEmpty (rowsOf reloaded defaultDatabase "t") "TRUNCATE survives replay"

              match scan reloaded defaultDatabase "p" with
              | Error(NoSuchTable _) -> ()
              | other -> failtestf "expected table 'p' to be gone (DROP TABLE), got %A" other

              match scan reloaded "db2" "anything" with
              | Error(NoSuchDatabase _) -> ()
              | other -> failtestf "expected database 'db2' to be gone (DROP DATABASE), got %A" other

              match tableSnapshot reloaded defaultDatabase "hp" with
              | Ok { Partitioning = Some { Count = 3u; Expression = Col "id" } } -> ()
              | other -> failtestf "expected HASH partition metadata from the WAL, got %A" other

              match rowsOf reloaded defaultDatabase "hp" |> List.map (fun row -> row.[0]) with
              | [ VInt 0L; VInt 2L; VInt 3L; VInt 5L ] -> ()
              | other -> failtestf "expected partition truncation from the WAL, got %A" other

              snapshotNow dir reloaded
              let snapshotReloaded = load dir

              match tableSnapshot snapshotReloaded defaultDatabase "hp" with
              | Ok { Partitioning = Some { Count = 3u; Expression = Col "id" } } -> ()
              | other -> failtestf "expected HASH partition metadata from the snapshot, got %A" other

              match rowsOf snapshotReloaded defaultDatabase "hp" |> List.map (fun row -> row.[0]) with
              | [ VInt 0L; VInt 2L; VInt 3L; VInt 5L ] -> ()
              | other -> failtestf "expected partition truncation from the snapshot, got %A" other

          testCase "withDataDir durability and Db.onCommit CDC coexist on one store"
          <| fun _ ->
              let dir = tempDataDir ()
              let events = ResizeArray<CommitEvent>()

              let db =
                  Fsdb.Db.create () |> Fsdb.Db.withDataDir dir |> Fsdb.Db.onCommit events.Add

              let conn = Fsdb.Db.connect db
              conn.Query "CREATE TABLE t (n INT)" |> ignore
              conn.Query "INSERT INTO t VALUES (1)" |> ignore

              Expect.isTrue
                  (events
                   |> Seq.exists (function
                       | RowsInserted(_, "t", _) -> true
                       | _ -> false))
                  "the CDC subscriber saw the insert"

              let reloaded = load dir

              match scanList reloaded defaultDatabase "t" with
              | Ok(_, rows) -> Expect.equal (List.length rows) 1 "the WAL subscriber persisted the same insert"
              | Error e -> failtestf "expected table 't' to reload from the WAL, got %A" e

          testCase "rows of one INSERT enter the same indexes as rows added one at a time"
          <| fun _ ->
              let indexesAfter statements =
                  let db = Fsdb.Db.create ()
                  let conn = Fsdb.Db.connect db
                  conn.Query "CREATE TABLE t (id INT PRIMARY KEY, u INT UNIQUE, s VARCHAR(9), KEY(s), KEY d (s DESC, u), KEY p (s(1)))" |> ignore
                  for sql in statements do
                      match conn.Query sql with
                      | Err(code, message) -> failtestf "%s failed (%d): %s" sql code message
                      | _ -> ()
                  let table = db.Store.Catalog.[defaultDatabase].["t"]
                  table.UniqueIndex |> Map.map (fun _ index -> List.ofSeq index.Entries),
                  table.SecondaryIndex |> Map.map (fun _ index -> index.DistinctKeys, List.ofSeq index.Entries),
                  table.SecondaryOrder |> Map.map (fun _ index -> List.ofSeq index.Entries)

              let rows = [ "(3,1,'b')"; "(1,2,'B')"; "(2,NULL,NULL)"; "(3,9,'dup')"; "(4,1,'dup')"; "(5,3,'a')"; "(6,NULL,'b')" ]
              Expect.equal
                  (indexesAfter [ "INSERT IGNORE INTO t VALUES " + String.concat "," rows ])
                  (indexesAfter (rows |> List.map (sprintf "INSERT IGNORE INTO t VALUES %s")))
                  "unique, secondary and ordered entries"

          testCase "recovery builds the same indexes that live writes maintain"
          <| fun _ ->
              let dir = tempDataDir ()
              let conn = Fsdb.Db.create () |> Fsdb.Db.withDataDir dir |> Fsdb.Db.connect

              let run sql =
                  match conn.Query sql with
                  | Err(code, message) -> failtestf "%s failed (%d): %s" sql code message
                  | _ -> ()

              run "CREATE TABLE t (id INT PRIMARY KEY, u INT UNIQUE, s VARCHAR(9), KEY(s), KEY(u, s))"
              run "INSERT INTO t VALUES (1,1,'a'),(2,2,'B'),(3,3,'b'),(4,NULL,NULL)"
              // Each row takes the key its neighbor releases in the same statement.
              run "UPDATE t SET u = u + 1 WHERE u IS NOT NULL ORDER BY u DESC"
              run "UPDATE t SET id = id - 1 ORDER BY id"
              run "DELETE FROM t WHERE s = 'a'"
              run "ALTER TABLE t ADD KEY added (s DESC)"
              run "INSERT INTO t VALUES (9,9,'z')"

              let table = (load dir).Catalog.[defaultDatabase].["t"]
              let rebuilt = reindexTable table
              Expect.equal
                  (table.UniqueIndex |> Map.map (fun _ index -> List.ofSeq index.Entries))
                  (rebuilt.UniqueIndex |> Map.map (fun _ index -> List.ofSeq index.Entries))
                  "unique keys"
              Expect.equal
                  (table.SecondaryIndex |> Map.map (fun _ index -> index.DistinctKeys, List.ofSeq index.Entries))
                  (rebuilt.SecondaryIndex |> Map.map (fun _ index -> index.DistinctKeys, List.ofSeq index.Entries))
                  "secondary keys"
              Expect.equal
                  (table.SecondaryOrder |> Map.map (fun _ index -> List.ofSeq index.Entries))
                  (rebuilt.SecondaryOrder |> Map.map (fun _ index -> List.ofSeq index.Entries))
                  "ordered keys"

              let reopened = Fsdb.Db.create () |> Fsdb.Db.withDataDir dir |> Fsdb.Db.connect
              Expect.equal
                  (reopened.Query "SELECT id FROM t WHERE u = 4")
                  (ResultSet([ "id" ], [ [ Some "2" ] ]))
                  "a shifted unique key resolves to its new row"

          testCase "an interrupted WAL rotation recovers at every step"
          <| fun _ ->
              let source = tempDataDir ()
              let conn = Fsdb.Db.create () |> Fsdb.Db.withDataDir source |> Fsdb.Db.connect
              let insert n = conn.Query $"INSERT INTO t VALUES ({n})" |> ignore

              // Keyless rows make a record that is applied twice visible.
              conn.Query "CREATE TABLE t (n INT)" |> ignore
              insert 1
              let created = File.ReadAllBytes(walPath source)
              insert 2
              let previous = File.ReadAllBytes(walPath source)
              insert 3
              let current = (File.ReadAllBytes(walPath source)).[previous.Length ..]

              let snapshotOf (wal: byte[]) =
                  let dir = tempDataDir ()
                  File.WriteAllBytes(walPath dir, wal)
                  snapshotNow dir (load dir)
                  File.ReadAllBytes(snapshotPath dir)

              let before, next = snapshotOf created, snapshotOf previous

              let recovers step (files: (string * byte[]) list) =
                  let dir = tempDataDir ()
                  for name, bytes in files do
                      File.WriteAllBytes(Path.Combine(dir, name), bytes)

                  for attempt in [ "recovery"; "second recovery" ] do
                      let rows = rowsOf (load dir) defaultDatabase "t" |> List.map (fun row -> row.[0])
                      Expect.equal rows [ VInt 1L; VInt 2L; VInt 3L ] $"{step}: {attempt}"

                  Expect.isFalse (File.Exists(Path.Combine(dir, "wal.previous.bin"))) $"{step}: the segment is retired"
                  Expect.isFalse (File.Exists(Path.Combine(dir, "snapshot.fsdb.next"))) $"{step}: the snapshot is published"

              let suffix = previous.[created.Length ..]
              let old, segment, active = ("snapshot.fsdb", before), ("wal.previous.bin", suffix), ("wal.bin", current)
              recovers "after the segment switch" [ old; segment; active ]
              recovers "while the snapshot is written" [ old; segment; active; "snapshot.fsdb.next", next.[.. next.Length / 2] ]
              recovers "after the snapshot is durable" [ old; segment; active; "snapshot.fsdb.next", next ]
              recovers "after the segment is deleted" [ old; active; "snapshot.fsdb.next", next ]
              recovers "after the snapshot is published" [ "snapshot.fsdb", next; active ]

              let damaged = tempDataDir ()
              for name, bytes in [ old; "wal.previous.bin", suffix.[.. suffix.Length - 2]; active ] do
                  File.WriteAllBytes(Path.Combine(damaged, name), bytes)
              Expect.throwsT<InvalidDataException> (fun () -> load damaged |> ignore) "records after a gap are not applied"

          testCase "rotation keeps commits that arrive while the snapshot is written"
          <| fun _ ->
              let savedEntries = Fsdb.Limits.walRotateEntries
              Fsdb.Limits.walRotateEntries <- 7

              try
                  let dir = tempDataDir ()
                  let conn = Fsdb.Db.create () |> Fsdb.Db.withDataDir dir |> Fsdb.Db.connect
                  conn.Query "CREATE TABLE t (n INT)" |> ignore
                  for n in 1..200 do
                      conn.Query $"INSERT INTO t VALUES ({n})" |> ignore

                  let copy = tempDataDir ()
                  awaitRotation dir

                  for file in Directory.GetFiles dir do
                      if Path.GetFileName file <> "fsdb.lock" then
                          File.Copy(file, Path.Combine(copy, Path.GetFileName file))

                  let rows = rowsOf (load copy) defaultDatabase "t" |> List.map (fun row -> row.[0])
                  Expect.equal rows [ for n in 1L .. 200L -> VInt n ] "every acknowledged row, once"
                  Expect.isTrue (File.Exists(snapshotPath copy)) "a rotation happened"
              finally
                  Fsdb.Limits.walRotateEntries <- savedEntries ]
