#r "Fsdb.dll"

open System
open Fsdb
open Fsdb.Storage
open Fsdb.Value

let store = create ()
let session = Session.create 1 store

let execute sql =
    match QueryHandler.handle session sql |> snd with
    | Executor.Err(code, message) -> failwithf "SQL error %d %s" code message
    | result -> result

let users = "users"

execute "CREATE TABLE users(id INT PRIMARY KEY, age INT NOT NULL, KEY ix_age(age))" |> ignore

for first in 1..250..10000 do
    let values = [ first .. first + 249 ] |> List.map (fun id -> $"({id},0)") |> String.concat ","
    execute $"INSERT INTO users VALUES {values}" |> ignore

let table () = store.Catalog.[defaultDatabase].[users]
let ids = (table ()).RowsArray.Indexed |> Seq.map fst |> Array.ofSeq

let increment (row: Value[]) =
    match row.[1] with
    | VInt age -> Ok [| row.[0]; VInt(age + 1L) |]
    | value -> failwithf "Unexpected age %A" value

let write rowId update =
    let row = (table ()).RowsArray.[rowId]
    match updateRows store defaultDatabase users (Some [ (rowId, row) ]) (fun _ -> Ok true) update with
    | Ok 1 -> ()
    | result -> failwithf "Update failed %A" result

let pairs rebase count =
    let rng = Random(9348)
    for _ in 1..count do
        let first = ids.[rng.Next(500)]
        let second = ids.[500 + rng.Next(500)]
        if rebase then
            // Publish the second change after the first has read its snapshot.
            write first (fun row ->
                write second increment
                increment row)
        else
            write first increment
            write second increment

let sql count =
    let rng = Random(9348)
    for _ in 1..count do
        let id = rng.Next(1, 10001)
        match execute $"UPDATE users SET age = age + 1 WHERE id = {id}" with
        | Executor.Affected 1UL -> ()
        | result -> failwithf "Update failed %A" result

let count = 2000
let mutable expected = 0L

// Each run starts its random sequence again. Keep the sum check outside
// the measured interval so scanning the table does not inflate the result.
let measure label updates run =
    run count
    expected <- expected + int64 (updates * count)
    let start = GC.GetAllocatedBytesForCurrentThread()
    run count
    let bytes = GC.GetAllocatedBytesForCurrentThread() - start
    expected <- expected + int64 (updates * count)
    let total =
        (table ()).RowsArray.Indexed
        |> Seq.sumBy (fun (_, row) ->
            match row.[1] with
            | VInt n -> n
            | value -> failwithf "Unexpected age %A" value)
    if total <> expected then failwithf "Expected %d, found %d" expected total
    printfn "%s,%d,%d,%d" label count bytes total

for tables in [ 1; 64 ] do
    for i in 2..tables do
        execute $"CREATE TABLE other_{i}(id INT PRIMARY KEY)" |> ignore

    measure $"direct-{tables}" 2 (pairs false)
    measure $"rebase-{tables}" 2 (pairs true)
    measure $"sql-{tables}" 1 sql
