module Fsdb.Tests.TestSupport

open System
open System.IO
open Expecto
open Fsdb.Executor
open Fsdb.Functions
open Fsdb.Storage

let private root =
    Path.Combine(Path.GetTempPath(), "fsdb-tests", sprintf "%d-%s" Environment.ProcessId (Guid.NewGuid().ToString "N"))

let directory (category: string) =
    let path = Path.Combine(root, category, Guid.NewGuid().ToString "N")
    Directory.CreateDirectory path |> ignore
    path

let withDirectory (category: string) action =
    let path = directory category

    try
        action path
    finally
        if Directory.Exists path then
            Directory.Delete(path, true)

let processGlobalCase name body =
    testCase name body |> testSequenced

// The pinned Linux MySQL builds and native macOS MySQL round some
// near-coincident geographic coordinates differently.
let usesLinuxGeographicOracle =
    OperatingSystem.IsLinux()
    && (match Runtime.InteropServices.RuntimeInformation.ProcessArchitecture with
        | Runtime.InteropServices.Architecture.Arm64 | Runtime.InteropServices.Architecture.X64 -> true
        | _ -> false)

module Sql =
    type ExplainPlan =
        { Id: string option
          SelectType: string option
          Table: string option
          AccessType: string option
          PossibleKeys: string option
          Key: string option
          KeyLength: string option
          Reference: string option
          EstimatedRows: string option
          Filtered: string option
          Extra: string option }

    let private explainPlan row =
        { Id = List.item 0 row
          SelectType = List.item 1 row
          Table = List.item 2 row
          AccessType = List.item 4 row
          PossibleKeys = List.item 5 row
          Key = List.item 6 row
          KeyLength = List.item 7 row
          Reference = List.item 8 row
          EstimatedRows = List.item 9 row
          Filtered = List.item 10 row
          Extra = List.item 11 row }

    let execute (store: Store) (registry: Registry) (sql: string) : QueryResult =
        match Fsdb.Parser.parse sql with
        | Error message -> failtestf "expected %s to parse, got error: %s" sql message
        | Ok statement -> Fsdb.Executor.execute store registry defaultDatabase (0L, 0L) false statement |> snd

    let executeDefault (store: Store) (sql: string) : QueryResult =
        execute store builtins sql

    let expectOk (result: QueryResult) context =
        match result with
        | Err(code, message) -> failtestf "%s failed (%d): %s" context code message
        | _ -> ()

    let sessionWith statements =
        let execute session sql =
            let next, result = Fsdb.QueryHandler.handle session sql
            expectOk result sql
            next
        List.fold execute (Fsdb.Session.create 1 (Fsdb.Storage.create ())) statements

    let joinedKeyFixture definition =
        let session =
            sessionWith
                [ "CREATE TABLE a(id INT PRIMARY KEY,x INT)"
                  "CREATE TABLE b(id INT PRIMARY KEY,y INT)"
                  "CREATE TABLE steps(k INT PRIMARY KEY,delta INT)"
                  "INSERT INTO a VALUES(1,10),(2,20),(3,30)"
                  "INSERT INTO b VALUES(1,100),(2,200),(4,400)"
                  "INSERT INTO steps VALUES(1,1),(2,2),(3,3),(4,4),(5,5)"
                  $"CREATE VIEW pairs AS {definition}" ]
        session.Store

    let expectError code (result: QueryResult) context =
        match result with
        | Err(actual, _) -> Expect.equal actual code context
        | other -> failtestf "%s: expected error %d, got %A" context code other

    let rows (store: Store) (sql: string) =
        match executeDefault store sql with
        | ResultSet(_, result) -> result
        | other -> failtestf "expected rows from %s, got %A" sql other

    let explainRows = function
        | ResultSet(_, rows) -> rows |> List.map explainPlan
        | other -> failtestf "expected EXPLAIN rows, got %A" other

    let explainRow result =
        match explainRows result with
        | [ row ] -> row
        | rows -> failtestf "expected one EXPLAIN row, got %d" rows.Length

module SqlCommentMutation =
    let whitespaceRuns (sql: string) =
        let runs = ResizeArray<int * int>()
        let mutable quote = None
        let mutable blockComment = false
        let mutable lineComment = false
        let mutable index = 0

        while index < sql.Length do
            match quote with
            | Some current when current <> '`' && sql.[index] = '\\' && index + 1 < sql.Length -> index <- index + 2
            | Some current when sql.[index] = current && index + 1 < sql.Length && sql.[index + 1] = current -> index <- index + 2
            | Some current when sql.[index] = current ->
                quote <- None
                index <- index + 1
            | Some _ -> index <- index + 1
            | None when blockComment && sql.[index] = '*' && index + 1 < sql.Length && sql.[index + 1] = '/' ->
                blockComment <- false
                index <- index + 2
            | None when blockComment -> index <- index + 1
            | None when lineComment && (sql.[index] = '\n' || sql.[index] = '\r') ->
                lineComment <- false
                index <- index + 1
            | None when lineComment -> index <- index + 1
            | None when sql.[index] = '\'' || sql.[index] = '"' || sql.[index] = '`' ->
                quote <- Some sql.[index]
                index <- index + 1
            | None when sql.[index] = '#' ->
                lineComment <- true
                index <- index + 1
            | None when
                sql.[index] = '-'
                && index + 1 < sql.Length
                && sql.[index + 1] = '-'
                && (index + 2 = sql.Length || Char.IsWhiteSpace sql.[index + 2])
                ->
                lineComment <- true
                index <- index + 2
            | None when sql.[index] = '/' && index + 1 < sql.Length && sql.[index + 1] = '*' ->
                blockComment <- true
                index <- index + 2
            | None when Char.IsWhiteSpace sql.[index] ->
                let start = index

                while index < sql.Length && Char.IsWhiteSpace sql.[index] do
                    index <- index + 1

                runs.Add(start, index - start)
            | None -> index <- index + 1

        runs.ToArray()

    let injectAt (sql: string) (start, length) comment =
        sql.Substring(0, start) + comment + sql.Substring(start + length)

    let injectEverywhere (sql: string) comment =
        whitespaceRuns sql
        |> Array.rev
        |> Array.fold (fun current run -> injectAt current run comment) sql

type ServerFixture(listener: Net.Sockets.TcpListener, completion: Threading.Tasks.Task) =
    member _.Listener = listener
    member _.Port = Fsdb.Server.port listener
    member _.Completion = completion
    member _.Stop() = listener.Stop()

    interface IDisposable with
        member this.Dispose() = this.Stop()

module ServerFixture =
    let startWithOptions options store registry =
        let listener = Fsdb.Server.startListening Net.IPAddress.Loopback 0

        try
            let completion =
                Fsdb.Server.serveWithOptions options listener store registry
                |> Async.StartAsTask
                :> Threading.Tasks.Task

            new ServerFixture(listener, completion)
        with _ ->
            listener.Stop()
            reraise ()

    let start store registry =
        startWithOptions Fsdb.ServerOptions.defaults store registry

let mutable private stressRun = false

let configureForArguments (arguments: string array) =
    stressRun <- arguments |> Array.contains "--stress"

let skipTimingAssertions () =
    // Hosted CI shares CPUs with other jobs; keep wall-clock canaries for
    // controlled local runs and exercise their functional work everywhere.
    stressRun
    || Environment.GetEnvironmentVariable "FSDB_COVERAGE" = "1"
    || Environment.GetEnvironmentVariable "CI" = "true"

let cleanup () =
    if Directory.Exists root then
        Directory.Delete(root, true)
