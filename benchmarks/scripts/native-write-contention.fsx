#r "nuget: MySqlConnector, 2.6.2"

open System
open System.Diagnostics
open System.Globalization
open System.Threading
open System.Threading.Tasks
open MySqlConnector

type Mode = Updates | PointReads | Scheduling

let engine, port, pass, mode =
    match fsi.CommandLineArgs |> Array.skip 1 with
    | [| engine; port; pass |] -> engine, uint32 port, int pass, Updates
    | [| engine; port; pass; "point-reads" |] -> engine, uint32 port, int pass, PointReads
    | [| engine; port; pass; "scheduling" |] -> engine, uint32 port, int pass, Scheduling
    | _ -> failwith "Usage: dotnet fsi native-write-contention.fsx -- ENGINE PORT PASS [point-reads|scheduling]"

CultureInfo.CurrentCulture <- CultureInfo.InvariantCulture

let settings =
    MySqlConnectionStringBuilder(
        Server = "127.0.0.1",
        Port = port,
        UserID = "root",
        SslMode = MySqlSslMode.Disabled,
        Pooling = false
    )

let connect () =
    let connection = new MySqlConnection(settings.ConnectionString)
    connection.Open()
    connection

let execute (connection: MySqlConnection) sql =
    use command = new MySqlCommand(sql, connection)
    command.ExecuteNonQuery()

let sum (connection: MySqlConnection) =
    use command = new MySqlCommand("SELECT SUM(age) FROM users", connection)
    Convert.ToInt64(command.ExecuteScalar())

type Measurement =
    { Latencies: float[]
      Completions: int[]
      Retries: int
      Seconds: float }

    member m.Count = m.Latencies.Length
    member m.Throughput = float m.Count / m.Seconds
    member m.Percentile fraction = m.Latencies[int (ceil (fraction * float m.Count)) - 1]

let phase workers seconds operation =
    use ready = new CountdownEvent(workers)
    use start = new ManualResetEventSlim(false)
    let connections = Array.init workers (fun _ -> connect ())
    let timer = Stopwatch()

    try
        for connection in connections do
            execute connection "SET SESSION TRANSACTION ISOLATION LEVEL READ COMMITTED" |> ignore

        let tasks =
            connections
            |> Array.mapi (fun worker connection ->
                Task.Factory.StartNew(
                    (fun () ->
                        let rng = Random(9348 + worker)
                        let samples = ResizeArray<float>()
                        let mutable retries = 0
                        ready.Signal() |> ignore
                        start.Wait()

                        while timer.Elapsed.TotalSeconds < seconds do
                            let started = Stopwatch.GetTimestamp()

                            try
                                operation connection worker rng
                                samples.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds)
                            with
                            | :? MySqlException as error when error.Number = 1205 || error.Number = 1213 ->
                                retries <- retries + 1
                        samples, retries),
                    CancellationToken.None,
                    TaskCreationOptions.LongRunning,
                    TaskScheduler.Default
                ))

        ready.Wait()
        timer.Start()
        start.Set()
        Task.WaitAll(tasks |> Array.map (fun task -> task :> Task))
        timer.Stop()
        let samples, retries = tasks |> Array.map _.Result |> Array.unzip
        { Latencies = samples |> Array.collect _.ToArray() |> Array.sort
          Completions = samples |> Array.map _.Count
          Retries = Array.sum retries
          Seconds = timer.Elapsed.TotalSeconds }
    finally
        connections |> Array.iter _.Dispose()

let update hot connection worker (rng: Random) =
    let id = if hot then 1 else 1 + worker * 500 + rng.Next(500)
    let affected = execute connection $"UPDATE users SET age = age + 1 WHERE id = {id}"
    if affected <> 1 then failwithf "Expected one affected row, got %d" affected

let pointName id = $"user{id}"

let readPoint (connection: MySqlConnection) _ (rng: Random) =
    let id = rng.Next(1, 10001)
    use command = new MySqlCommand($"SELECT id, name, age FROM users WHERE id = {id}", connection)
    use reader = command.ExecuteReader()
    if not (reader.Read()) || reader.GetInt32(0) <> id || reader.GetString(1) <> pointName id || reader.GetInt32(2) <> 0 || reader.Read() then
        failwithf "Unexpected point read result for id %d" id

let measurePointReads () =
    let workers = if pass % 2 = 0 then [ 16; 1 ] else [ 1; 16 ]
    for count in workers do
        let warm = phase count 1.5 readPoint
        let measured = phase count 6.0 readPoint
        if warm.Retries <> 0 || measured.Retries <> 0 || measured.Count = 0 then
            failwithf "Invalid point-read sample with %d workers" count

        printfn "%s,%d,%d,%.3f,%.6f,%d" engine pass count measured.Throughput (measured.Percentile 0.99) measured.Count

let measureUpdates observer =
    let counts = if mode = Scheduling then [ 1; 8; 16 ] else [ 1; 16 ]
    let lanes = List.allPairs counts [ false; true ]
    for workers, hot in (if pass % 2 = 0 then List.rev lanes else lanes) do
        let previous = sum observer
        let warm = phase workers 1.5 (update hot)
        let afterWarmup = sum observer
        let measured = phase workers 6.0 (update hot)
        let warmCommitted = afterWarmup - previous
        let committed = sum observer - afterWarmup
        let lane = if hot then "hot-row" else "disjoint"
        let status =
            if warmCommitted <> int64 warm.Count || committed <> int64 measured.Count then "mismatch"
            elif measured.Count = 0 then "no-completions"
            elif mode = Scheduling && Array.contains 0 measured.Completions then "starved"
            else "ok"
        let metric format value = if status = "ok" then sprintf format (value ()) else ""
        let latency p = metric "%.6f" (fun () -> measured.Percentile p)
        let throughput = metric "%.3f" (fun () -> measured.Throughput)
        // Keep the peer comparison CSV unchanged outside scheduling runs.
        let extra =
            if mode = Scheduling then
                let perWorker = measured.Completions |> Array.map string |> String.concat ";"
                sprintf ",%s,%s,%d,%s" (latency 0.50) (latency 0.95) warm.Retries perWorker
            else ""
        printfn "%s,%d,%d,%s,%s,%s,%s,%d,%d,%d,%d,%d%s"
            engine pass workers lane status throughput (latency 0.99) measured.Retries
            warm.Count warmCommitted measured.Count committed extra

let admin = connect ()
let database = $"write_peers_{pass}"
execute admin $"CREATE DATABASE {database}" |> ignore

try
    settings.Database <- database
    use observer = connect ()
    let nameColumn = if mode = PointReads then ", name VARCHAR(40) NOT NULL" else ""
    execute observer $"CREATE TABLE users (id INT PRIMARY KEY, age INT NOT NULL{nameColumn}, KEY ix_age(age))" |> ignore

    for first in 1..250..10000 do
        let row id =
            if mode = PointReads then $"({id},0,'{pointName id}')"
            else $"({id},0)"

        let values = [ first .. first + 249 ] |> List.map row |> String.concat ","
        execute observer $"INSERT INTO users VALUES {values}" |> ignore

    match mode with
    | PointReads -> measurePointReads ()
    | Updates | Scheduling -> measureUpdates observer
finally
    execute admin $"DROP DATABASE {database}" |> ignore
    admin.Dispose()
