/// Session-aware command dispatch from SQL text to parser and executor.
module Fsdb.QueryHandler

open System
open System.Collections.Concurrent
open System.Diagnostics
open System.Runtime.CompilerServices
open System.Text
open System.Text.RegularExpressions
open Fsdb.Collections
open Fsdb.Engine
open Fsdb.Value
open Fsdb.Ast
open Fsdb.Session
open Fsdb.Storage
open Fsdb.InformationSchema
open Fsdb.Sql

/// The wire-facing result shape is `Executor.QueryResult` itself — both the
/// parser-driven path and the text-probe special cases below construct the
/// same type, so there's exactly one definition of it.
type QueryResult = Fsdb.Executor.QueryResult

open Fsdb.Executor

let private binaryResultProtocol = System.Threading.AsyncLocal<bool>()
let private suppressGeneralQueryLog = System.Threading.AsyncLocal<bool>()

let private storedProgramProtectedTables = System.Threading.AsyncLocal<Set<string * string>>()
// Stored functions execute on the statement's thread and may nest other statements.
let private storedFunctionSession = new System.Threading.ThreadLocal<Session option>()
let private storedFunctionCalls = System.Threading.AsyncLocal<(string * string) list option>()
let private creatingTable = System.Threading.AsyncLocal<string option>()
let private maxPointsInGeometryOverride = System.Threading.AsyncLocal<int option>()
let private selectTimeoutOverride = System.Threading.AsyncLocal<uint64 option>()

let private insideFunctionOrTrigger (session: Session) =
    session.RoutineStack
    |> List.exists (fun (kind, _, _) -> kind = "FUNCTION" || kind = "TRIGGER")

let private triggerTableKey (database: string) table =
    database.ToLowerInvariant(), normalizeTableName table

let private syntaxError (sql: string) =
    // ERR packets echo this text through a single packet, so bound it before
    // constructing the response.
    let truncated = sql.Substring(0, min sql.Length 1024)

    Err(
        1064,
        sprintf
            "You have an error in your SQL syntax; check the manual that corresponds to your fsdb version for the right syntax to use near '%s'"
            truncated
    )

let private parserError (sql: string) (detail: string) =
    let temporal =
        Regex.Match(
            detail,
            @"(?:^|\r?\n)\s*(?<message>Incorrect (?:DATE|DATETIME|TIME) value: '[^\r\n]*')\s*$"
        )

    match Parser.trySemanticError detail with
    | Some(code, message) -> Err(code, message)
    | None when temporal.Success -> Err(1525, temporal.Groups.["message"].Value)
    | None -> syntaxError sql

let private hasKeywordPrefix (keyword: string) (text: string) =
    text.StartsWith(keyword, StringComparison.OrdinalIgnoreCase)
    && (text.Length = keyword.Length || Char.IsWhiteSpace text.[keyword.Length])

/// Preserves the distinction between an unknown variable and a known SQL
/// NULL value.
let private lookupVar (session: Session) (name: string) : string option option =
    session.Variables |> Map.tryFind (name.ToLowerInvariant())

let private sessionValue session name =
    lookupVar session name |> Option.flatten

let private sqlSelectLimit session =
    match session.Variables |> Map.tryFind "sql_select_limit" with
    | Some(Some value) ->
        match UInt64.TryParse value with
        | true, limit when limit < UInt64.MaxValue -> Some limit
        | _ -> None
    | _ -> None

let rec private withSqlSelectLimit session statement =
    match statement with
    | Select select when select.Limit.IsNone ->
        match sqlSelectLimit session with
        | Some limit -> Select { select with Limit = Some(Lit(VUInt limit)) }
        | None -> statement
    | Union(first, rest, orderBy, None, offset) ->
        match sqlSelectLimit session with
        | Some limit -> Union(first, rest, orderBy, Some(Lit(VUInt limit)), offset)
        | None -> statement
    | Explain(format, query) -> Explain(format, withSqlSelectLimit session query)
    | _ -> statement

let private sessionTimeZone (session: Session) =
    sessionValue session "time_zone"
    |> Option.bind (TimeZones.resolve session.Store)
    |> Option.defaultValue Temporal.SystemTimeZone

let private tryInt32 (value: string) =
    match Int32.TryParse value with
    | true, parsed -> Some parsed
    | false, _ -> None

let private tryInt64 (value: string) =
    match Int64.TryParse value with
    | true, parsed -> Some parsed
    | false, _ -> None

let private resultCollationId (session: Session) =
    sessionValue session "collation_connection"
    |> Option.bind (fun name -> Collation.idAndSortlen |> Map.tryFind (name.ToLowerInvariant()))
    |> Option.map (fst >> uint16)

let private textResultMetadata session =
    { Value.columnMetadata TypeVarString with
        CollationId = resultCollationId session }

let private completeResultMetadata (session: Session) (result: QueryResult) (metadata: ColumnMetadata list) =
    match result with
    | ResultSet(columns, _) when metadata.Length <> columns.Length ->
        List.replicate
            columns.Length
            (textResultMetadata session)
    | _ -> metadata

type private TerminalResult =
    | TerminalAffected of uint64
    | TerminalResultSet of string option list list
    | TerminalError of int * string

let rec private terminalResult =
    function
    | MultipleResults results ->
        results
        |> List.tryLast
        |> Option.map (fst >> terminalResult)
        |> Option.defaultValue (TerminalAffected 0UL)
    | Affected count -> TerminalAffected count
    | ResultSet(_, rows) -> TerminalResultSet rows
    | Err(code, message) -> TerminalError(code, message)

let rec private terminalErrorInfo result =
    match Executor.errorInfo result with
    | Some error -> Some error
    | None ->
        match result with
        | MultipleResults results -> results |> List.tryLast |> Option.bind (fst >> terminalErrorInfo)
        | _ -> None

let rec private containsResultSet =
    function
    | ResultSet _ -> true
    | MultipleResults results -> results |> List.exists (fst >> containsResultSet)
    | Affected _
    | Err _ -> false

/// Returns placeholder offsets outside quoted values, identifiers, and
/// comments. Prepare and execute share this scanner so parameter counts and
/// substitution cannot drift.
let private placeholderPositionsWithOptions (options: Parser.ParserOptions) (sql: string) : int list =
    let n = sql.Length
    let positions = ResizeArray<int>()
    let mutable i = 0

    let skipLineComment () =
        let carriageReturn = sql.IndexOf('\r', i)
        let lineFeed = sql.IndexOf('\n', i)

        i <-
            match carriageReturn, lineFeed with
            | -1, -1 -> n
            | -1, index
            | index, -1 -> index + 1
            | cr, lf -> min cr lf + 1

    while i < n do
        match sql.[i] with
        | ('\'' | '"' | '`') as quote ->
            let allowBackslashEscape =
                quote <> '`' && not options.NoBackslashEscapes && not (quote = '"' && options.AnsiQuotes)
            i <- i + 1
            let mutable closed = false

            while not closed && i < n do
                if allowBackslashEscape && sql.[i] = '\\' && i + 1 < n then
                    i <- i + 2
                elif sql.[i] = quote then
                    if i + 1 < n && sql.[i + 1] = quote then
                        i <- i + 2
                    else
                        i <- i + 1
                        closed <- true
                else
                    i <- i + 1

            if not closed then
                i <- n
        | '-' when i + 1 < n && sql.[i + 1] = '-' && (i + 2 >= n || System.Char.IsWhiteSpace sql.[i + 2]) ->
            // MySQL only treats `--` as a comment when whitespace/EOL follows
            // (`5--3` is arithmetic) — same rule as `Parser.stripVersionComments`.
            skipLineComment ()
        | '#' -> skipLineComment ()
        | '/' when i + 1 < n && sql.[i + 1] = '*' ->
            let idx = sql.IndexOf("*/", i + 2)
            i <- if idx = -1 then n else idx + 2
        | '?' ->
            positions.Add i
            i <- i + 1
        | _ -> i <- i + 1

    List.ofSeq positions

let placeholderPositions (sql: string) : int list =
    placeholderPositionsWithOptions Parser.defaultOptions sql

/// Replaces each top-level `?` in `sql` (per `placeholderPositions`) with
/// the corresponding entry of `literals`, in the order both appear.
/// COM_STMT_EXECUTE's own bound-parameter count check guarantees the
/// lengths already match — this is the one substitution path prepared
/// statements without an AST use.
exception PlaceholderCountMismatch of expected: int * got: int

let private substitutePlaceholdersWithOptions
    (options: Parser.ParserOptions)
    (sql: string)
    (literals: string list)
    : string =
    let positions = placeholderPositionsWithOptions options sql

    if positions.Length <> literals.Length then
        raise (PlaceholderCountMismatch(positions.Length, literals.Length))

    let sb = StringBuilder()
    let mutable last = 0

    List.iter2
        (fun pos (lit: string) ->
            sb.Append(sql.Substring(last, pos - last)) |> ignore
            sb.Append(lit) |> ignore
            last <- pos + 1)
        positions
        literals

    sb.Append(sql.Substring last) |> ignore
    sb.ToString()

let substitutePlaceholders (sql: string) (literals: string list) : string =
    substitutePlaceholdersWithOptions Parser.defaultOptions sql literals

/// FParsec normalizes raw CR and CRLF while reparsing prepared SQL, so the
/// default mode escapes line endings. NO_BACKSLASH_ESCAPES instead preserves
/// every character except doubled quotes.
let private escapeSqlString (options: Parser.ParserOptions) (s: string) : string =
    if options.NoBackslashEscapes then
        s.Replace("'", "''")
    else
        s.Replace("\\", "\\\\").Replace("'", "\\'").Replace("\r", "\\r").Replace("\n", "\\n")

let private valueToSqlLiteralWithOptions (options: Parser.ParserOptions) (v: Value) : string =
    match v with
    | VNull -> "NULL"
    | VInt i -> string i
    | VUInt u -> string u
    | VBit(width, value) -> "X'" + Convert.ToHexString(bitBytes width value) + "'"
    | VDouble d -> d.ToString(Globalization.CultureInfo.InvariantCulture)
    | VDecimal d -> d.ToString(Globalization.CultureInfo.InvariantCulture)
    | VBinaryLiteral bytes -> "X'" + Convert.ToHexString(bytes) + "'"
    | VBytes bytes -> "_binary X'" + Convert.ToHexString(bytes) + "'"
    | VEncodedString(charset, _) ->
        SqlText.introducedLiteralWith (fun text -> "'" + escapeSqlString options text + "'") charset v
    | VDate _
    | VDateTime _
    | VTimestamp _
    | VTime _
    | VZeroDate _
    | VZeroDateTime _
    | VString _
    | VEnumOrdinal _
    | VJson _ -> "'" + escapeSqlString options (v |> toText |> Option.defaultValue "") + "'"
    | VGeometry geometry -> "ST_GeomFromWKB(X'" + Convert.ToHexString(geometryToWkb geometry) + "', " + string geometry.Srid + ")"

let valueToSqlLiteral (v: Value) : string =
    valueToSqlLiteralWithOptions Parser.defaultOptions v

/// Whether a scope prefix means GLOBAL. The SET grammar includes the `@@`
/// sigil while expression parsing keeps it separate, so GLOBAL can begin at
/// either position.
let private isGlobalScope (scope: string) : bool =
    scope.IndexOf("GLOBAL", StringComparison.OrdinalIgnoreCase) >= 0

let private isSessionScope (scope: string) : bool =
    scope.IndexOf("SESSION", StringComparison.OrdinalIgnoreCase) >= 0

let private fullTextStopwordTableVariables =
    Set.ofList [ "innodb_ft_user_stopword_table"; "innodb_ft_server_stopword_table" ]

let private globalScopeOnlyVariables =
    Set.ofList
        [ "activate_all_roles_on_login"
          "connect_timeout"
          "general_log"
          "slow_query_log"
          "log_output"
          "ft_query_expansion_limit"
          "innodb_ft_cache_size"
          "innodb_ft_total_cache_size"
          "innodb_ft_server_stopword_table"
          "innodb_ft_max_token_size"
          "innodb_ft_min_token_size"
          "innodb_optimize_fulltext_only"
          "ngram_token_size"
          "mandatory_roles"
          "protocol_compression_algorithms"
          "secure_file_priv"
          "port"
          "socket"
          "hostname"
          "datadir"
          "tmpdir"
          "server_uuid"
          "version_compile_machine"
          "require_secure_transport" ]
    |> Set.union (
        InertVariables.all
        |> Map.filter (fun _ (scope, _) -> scope <> InertVariables.SessionAndGlobal)
        |> Map.keys
        |> Set.ofSeq
    )

let private readOnlySystemVariables =
    Set.ofList
        [ "ft_query_expansion_limit"
          "innodb_ft_cache_size"
          "innodb_ft_total_cache_size"
          "innodb_ft_max_token_size"
          "innodb_ft_min_token_size"
          "ngram_token_size"
          "secure_file_priv" ]

let private serverIdentityVariables =
    Set.ofList
        [ "port"
          "socket"
          "hostname"
          "datadir"
          "tmpdir"
          "server_uuid"
          "version_compile_machine"
          "require_secure_transport" ]

let private isReadOnlyVariable name =
    serverIdentityVariables.Contains name
    || (match Map.tryFind name InertVariables.all with
        | Some(InertVariables.ReadOnly, _) -> true
        | _ -> false)

let private globalOnlyVariables =
    Set.union
        globalScopeOnlyVariables
        (Set.ofList
            [ "event_scheduler"
              "default_password_lifetime"
              "password_history"
              "password_reuse_interval"
              "password_require_current"
              "local_infile"
              "max_allowed_packet"
              "max_connections"
              "max_prepared_stmt_count" ])

let private conditionCount errorsOnly (session: Session) =
    if errorsOnly then session.DiagnosticsErrorCount else session.DiagnosticsCount

/// The outer option preserves error 1193 for unknown system variables while
/// the inner option represents SQL NULL.
let private lookupAtRef (session: Session) (sigil: string) (scope: string) (name: string) : string option option =
    let name = name.ToLowerInvariant()

    if sigil = "@@" && not (isGlobalScope scope) && name = "warning_count" then
        Some(Some(string (conditionCount false session)))
    elif sigil = "@@" && not (isGlobalScope scope) && name = "error_count" then
        Some(Some(string (conditionCount true session)))
    elif
        sigil = "@@"
        && not (isGlobalScope scope)
        && name = "max_points_in_geometry"
        && maxPointsInGeometryOverride.Value.IsSome
    then
        maxPointsInGeometryOverride.Value |> Option.map string |> Some
    elif sigil = "@@" then
        if name = "secure_file_priv" then
            Some(ServerOptions.secureFileVariable session.SecureFiles)
        elif isGlobalScope scope || globalScopeOnlyVariables.Contains name then
            Session.tryGlobalVariable session.Store name
        else
            lookupVar session name
    else
        Some(session.UserVariables |> Map.tryFind name |> Option.bind toText)

/// Resolves one `@@name`/`@name` reference to its current value. A system
/// variable (`@@`) is looked up in `Session.Variables` (or the store's
/// GLOBAL overrides for an explicit `@@GLOBAL.` qualifier); a user variable
/// (`@`) in `Session.UserVariables`, where "never `SET`" and "`SET` to
/// NULL" both collapse to `None` via `Option.flatten` — real MySQL reads
/// both back as NULL, and callers here don't need to tell them apart.
let private resolveAtRef (session: Session) (sigil: string) (scope: string) (name: string) : string option =
    lookupAtRef session sigil scope name |> Option.flatten

let private maxUserVariables = 65536

let private numericSystemVariables =
    Set.ofList
        [ "auto_increment_increment"
          "autocommit"
          "connect_timeout"
          "cte_max_recursion_depth"
          "foreign_key_checks"
          "ft_query_expansion_limit"
          "group_concat_max_len"
          "interactive_timeout"
          "information_schema_stats_expiry"
          "innodb_buffer_pool_size"
          "innodb_ft_cache_size"
          "innodb_ft_total_cache_size"
          "innodb_ft_enable_stopword"
          "innodb_ft_max_token_size"
          "innodb_ft_min_token_size"
          "innodb_optimize_fulltext_only"
          "ngram_token_size"
          "local_infile"
          "lower_case_table_names"
          "max_allowed_packet"
          "max_error_count"
          "max_connections"
          "max_heap_table_size"
          "max_points_in_geometry"
          "max_prepared_stmt_count"
          "max_sp_recursion_depth"
          "max_execution_time"
          "div_precision_increment"
          "net_read_timeout"
          "net_write_timeout"
          "password_history"
          "password_reuse_interval"
          "password_require_current"
          "performance_schema"
          "query_cache_size"
          "sql_notes"
          "sql_safe_updates"
          "sql_select_limit"
          "sql_log_bin"
          "tmp_table_size"
          "transaction_read_only"
          "tx_read_only"
          "unique_checks"
          "wait_timeout" ]

let private tryParseLongQueryTime (value: string) =
    match Decimal.TryParse(value, Globalization.NumberStyles.Float, Globalization.CultureInfo.InvariantCulture) with
    | true, seconds -> Some seconds
    | _ -> None

let private systemVariableValue (name: string) =
    function
    | Some(value: string) when name.Equals("long_query_time", StringComparison.OrdinalIgnoreCase) ->
        match tryParseLongQueryTime value with
        | Some seconds -> Some(VDecimal seconds)
        | None -> Some(VString value)
    | Some(value: string) when Set.contains name numericSystemVariables || InertVariables.isNumeric name ->
        match value.ToUpperInvariant(), UInt64.TryParse value with
        | "ON", _ -> Some(VUInt 1UL)
        | "OFF", _ -> Some(VUInt 0UL)
        | _, (true, number) -> Some(VUInt number)
        | _ -> Some(VString value)
    | Some value -> Some(VString value)
    | None -> None

let private expressionVariablesFor (session: Session) (userVariables: Map<string, Value>) : Executor.VariableContext =
    { UserVariables = ref userVariables
      ReadSystemVariable =
        fun scope name ->
            let name = name.ToLowerInvariant()

            if isSessionScope scope && globalScopeOnlyVariables.Contains name then
                Error(1238, sprintf "Variable '%s' is a GLOBAL variable" name)
            else
                match lookupAtRef session "@@" scope name with
                | Some value -> Ok(systemVariableValue name value)
                | None -> Error(1193, sprintf "Unknown system variable '%s'" name)
      MaxUserVariables = maxUserVariables
      TimeZone = sessionTimeZone session }

let private expressionVariables (session: Session) = expressionVariablesFor session session.UserVariables

let private accountOf (session: Session) = Auth.account session.User session.AccountHost

let private checkSessionAccess session store required =
    Auth.checkForAccountWithRoles store (accountOf session) session.ActiveRoles required

let private hasSessionGlobalPrivilege session privilege =
    Auth.hasGlobalPrivForAccountWithRoles session.Store (accountOf session) session.ActiveRoles privilege

let private checkAnySessionGlobalPrivilege session display privileges =
    if privileges |> List.exists (hasSessionGlobalPrivilege session) then
        Ok()
    else
        Error(
            1227,
            sprintf "Access denied; you need (at least one of) the %s privilege(s) for this operation" display
        )

let private canSessionSeeDatabase session store database =
    Auth.canSeeDatabaseForAccountWithRoles store (accountOf session) session.ActiveRoles database

let private canSessionSeeTable session store database table =
    Auth.canSeeTableForAccountWithRoles store (accountOf session) session.ActiveRoles database table

let private checkTableMaintenanceAccess session store database table operation =
    match operation with
    | "check" ->
        if canSessionSeeTable session store database table then
            Ok()
        else
            Error(1142, sprintf "SELECT command denied to user '%s'@'localhost' for table '%s'" session.User table)
    | _ ->
        let required = [ "SELECT"; "INSERT" ]
        let denied =
            required
            |> List.choose (fun privilege ->
                match checkSessionAccess session store [ privilege, Auth.OnTable(database, table) ] with
                | Ok() -> None
                | Error error -> Some(privilege, error))

        match denied with
        | [] -> Ok()
        | [ _, error ] -> Error error
        | privileges ->
            Error(
                1142,
                sprintf
                    "%s command denied to user '%s'@'localhost' for table '%s'"
                    (privileges |> List.map fst |> String.concat ", ")
                    session.User
                    table
            )

let private maintenanceRow table operation messageType message =
    [ Some table; Some operation; Some messageType; Some message ]

let private maintenanceResult rows =
    ResultSet([ "Table"; "Op"; "Msg_type"; "Msg_text" ], rows)

let private lockWaitTimeout (session: Session) =
    sessionValue session "innodb_lock_wait_timeout"
    |> Option.bind tryInt32
    |> Option.map (float >> TimeSpan.FromSeconds)
    |> Option.defaultWith Limits.lockWaitTimeout

let private metadataLockWaitTimeout session =
    sessionValue session "lock_wait_timeout"
    |> Option.bind tryInt32
    |> Option.defaultValue Limits.metadataLockWaitTimeoutSeconds
    |> float
    |> TimeSpan.FromSeconds

let private canInspectRoutine (session: Session) schema definer =
    match Auth.tryParseAccount definer with
    | None -> false
    | Some owner ->
        let viewer = accountOf session

        Auth.sameAccount viewer owner
        || Auth.hasGlobalPrivForAccountWithRoles session.Store viewer session.ActiveRoles "SELECT"
        || (Auth.checkForAccountWithRoles
                session.Store
                viewer
                session.ActiveRoles
                [ "ALTER ROUTINE", Auth.OnDb schema ]
            |> Result.isOk)

let private canSeeRoutine session schema definer =
    canInspectRoutine session schema definer
    || (checkSessionAccess session session.Store [ "EXECUTE", Auth.OnDb schema ] |> Result.isOk)

type private AdvisoryLock =
    { Owner: int
      Count: int }

type private AdvisoryLockTable =
    { Locks: System.Collections.Generic.Dictionary<string, AdvisoryLock>
      OwnedNames: System.Collections.Generic.Dictionary<int, System.Collections.Generic.HashSet<string>> }

let private advisoryLocksByStore =
    ConditionalWeakTable<obj, AdvisoryLockTable>()

let private advisoryLocks (store: Store) =
    advisoryLocksByStore.GetValue(
        store.Lock,
        fun _ ->
            { Locks = System.Collections.Generic.Dictionary(StringComparer.Ordinal)
              OwnedNames = System.Collections.Generic.Dictionary() }
    )

let private advisoryNamesForOwner (table: AdvisoryLockTable) owner =
    match table.OwnedNames.TryGetValue owner with
    | true, names -> names
    | false, _ ->
        let names = System.Collections.Generic.HashSet<string>(StringComparer.Ordinal)
        table.OwnedNames.[owner] <- names
        names

let private forgetAdvisoryName (table: AdvisoryLockTable) owner name =
    match table.OwnedNames.TryGetValue owner with
    | true, names ->
        names.Remove name |> ignore

        if names.Count = 0 then
            table.OwnedNames.Remove owner |> ignore
    | false, _ -> ()

let private advisoryLockName = function
    | VNull -> None
    | value ->
        let name = Value.toText value |> Option.defaultValue ""

        if name.EnumerateRunes() |> Seq.length > 64 then
            raise (Functions.SqlError(3057, "User-level lock name is too long"))

        Some name

let private getAdvisoryLock store connectionId = function
    | [ name; timeout ] ->
        match advisoryLockName name, timeout with
        | None, _
        | _, VNull -> VNull
        | Some name, timeout ->
            let seconds = Value.toDouble timeout

            if Double.IsNaN seconds then
                VNull
            else
                let infinite = seconds < 0.0 || Double.IsPositiveInfinity seconds
                let deadline = Stopwatch.StartNew()
                let table = advisoryLocks store

                lock table (fun () ->
                    let rec acquire () =
                        match table.Locks.TryGetValue name with
                        | false, _ ->
                            let owned = advisoryNamesForOwner table connectionId

                            if owned.Count >= Limits.maxAdvisoryLocksPerSession then
                                raise (Functions.SqlError(1235, "This version of MySQL doesn't yet support more user-level locks in one session"))

                            table.Locks.[name] <- { Owner = connectionId; Count = 1 }
                            owned.Add name |> ignore
                            VInt 1L
                        | true, current when current.Owner = connectionId ->
                            table.Locks.[name] <- { current with Count = current.Count + 1 }
                            VInt 1L
                        | _ when not infinite && deadline.Elapsed.TotalSeconds >= seconds -> VInt 0L
                        | _ ->
                            Limits.checkQueryInterruption Storage.queryCancellation.Value

                            let waitMilliseconds =
                                if infinite then 50 else max 1 (min 50 (int ((seconds - deadline.Elapsed.TotalSeconds) * 1000.0)))

                            Threading.Monitor.Wait(table, waitMilliseconds) |> ignore
                            acquire ()

                    acquire ())
    | _ -> raise (Functions.SqlError(1582, "Incorrect parameter count in the call to native function 'GET_LOCK'"))

let private releaseAdvisoryLock store connectionId = function
    | [ value ] ->
        match advisoryLockName value with
        | None -> VNull
        | Some name ->
            let table = advisoryLocks store

            lock table (fun () ->
                match table.Locks.TryGetValue name with
                | false, _ -> VNull
                | true, current when current.Owner <> connectionId -> VInt 0L
                | true, current when current.Count > 1 ->
                    table.Locks.[name] <- { current with Count = current.Count - 1 }
                    VInt 1L
                | true, _ ->
                    table.Locks.Remove name |> ignore
                    forgetAdvisoryName table connectionId name
                    Threading.Monitor.PulseAll table
                    VInt 1L)
    | _ -> raise (Functions.SqlError(1582, "Incorrect parameter count in the call to native function 'RELEASE_LOCK'"))

let private releaseAllAdvisoryLocks store connectionId =
    let table = advisoryLocks store

    lock table (fun () ->
        let owned =
            match table.OwnedNames.TryGetValue connectionId with
            | true, names ->
                names
                |> Seq.choose (fun name ->
                    match table.Locks.TryGetValue name with
                    | true, entry -> Some(name, entry.Count)
                    | false, _ -> None)
                |> List.ofSeq
            | false, _ -> []

        owned |> List.iter (fst >> table.Locks.Remove >> ignore)
        table.OwnedNames.Remove connectionId |> ignore

        if not owned.IsEmpty then
            Threading.Monitor.PulseAll table

        owned |> List.sumBy snd)

let private inspectAdvisoryLock store inUse = function
    | [ value ] ->
        match advisoryLockName value with
        | None -> VNull
        | Some name ->
            let table = advisoryLocks store

            lock table (fun () ->
                match table.Locks.TryGetValue name with
                | true, current when inUse -> VInt(int64 current.Owner)
                | true, _ -> VInt 0L
                | false, _ when inUse -> VNull
                | false, _ -> VInt 1L)
    | _ ->
        let name = if inUse then "IS_USED_LOCK" else "IS_FREE_LOCK"
        raise (Functions.SqlError(1582, sprintf "Incorrect parameter count in the call to native function '%s'" name))

type private RegistryInputs =
    { StoreIdentity: Store
      FunctionIdentity: Functions.Registry
      VariableIdentity: Map<string, string option>
      SelectedDatabase: string option
      EffectiveUser: string
      EffectiveAccountHost: string
      EffectiveRoles: Auth.Account list
      LoginIdentity: string
      PeerHost: string
      ConnectionIdentity: int
      GeneratedId: int64
      AffectedRows: int64
      FoundRowCount: uint64
      GeometryPointOverride: int option }

type private RegistryCache =
    { /// The inputs, the registry without statement counters, and the whole one.
      mutable Entry: (RegistryInputs * Functions.Registry * Functions.Registry) option }

let private registryCaches = ConditionalWeakTable<StatusCounters, RegistryCache>()

let private sameRegistryInputs left right =
    obj.ReferenceEquals(left.StoreIdentity, right.StoreIdentity)
    && obj.ReferenceEquals(left.FunctionIdentity, right.FunctionIdentity)
    && obj.ReferenceEquals(left.VariableIdentity, right.VariableIdentity)
    && obj.ReferenceEquals(left.EffectiveRoles, right.EffectiveRoles)
    && left.SelectedDatabase = right.SelectedDatabase
    && left.EffectiveUser = right.EffectiveUser
    && left.EffectiveAccountHost = right.EffectiveAccountHost
    && left.LoginIdentity = right.LoginIdentity
    && left.PeerHost = right.PeerHost
    && left.ConnectionIdentity = right.ConnectionIdentity
    && left.GeometryPointOverride = right.GeometryPointOverride

let private sameStatementCounters left right =
    left.GeneratedId = right.GeneratedId
    && left.AffectedRows = right.AffectedRows
    && left.FoundRowCount = right.FoundRowCount

let private buildRegistryFor (session: Session) : Functions.Registry =
    let databaseName = session.Database
    let user = session.User
    let store = session.Store
    let connectionId = session.ConnectionId
    let collapseExtension name (extension: Functions.ScalarFunction) registry =
        let invoke args =
            let context: Functions.QueryContext =
                { Database = databaseName
                  User = user
                  Cancellation = Storage.queryCancellation.Value }

            extension.Fn context args

        match extension.Signature with
        | None -> Functions.registerScalar name invoke registry
        | Some signature ->
            let parameters = signature.Parameters |> List.map ColumnWire.parameterMetadataOfType
            let result = ColumnWire.metadataOfType signature.Result
            Functions.registerScalarWithSignature name parameters result invoke registry

    let registry =
        session.CustomFunctions.Scalars
        |> Map.fold (fun current name fn -> Functions.registerScalar name fn current) Functions.builtins
        |> fun current ->
            session.CustomFunctions.ScalarMetadata
            |> Map.fold
                (fun registry name metadata ->
                    match Functions.lookup name registry with
                    | Some scalar -> Functions.registerScalarWithMetadata name metadata scalar registry
                    | None -> registry)
                current
        |> fun current ->
            session.CustomFunctions.Aggregates
            |> Map.fold (fun registry name fn -> Functions.registerAggregate name fn registry) current
        |> fun current ->
            session.CustomFunctions.Extensions
            |> Map.fold (fun registry name extension -> collapseExtension name extension registry) current
        |> fun current -> { current with Extensions = session.CustomFunctions.Extensions }

    let database _ = databaseName |> Option.map VString |> Option.defaultValue VNull
    let blockEncryptionMode = sessionValue session "block_encryption_mode" |> Option.defaultValue "aes-128-ecb"
    let timeLocale =
        sessionValue session "lc_time_names"
        |> Option.bind Functions.tryTimeLocale
        |> Option.defaultValue Functions.defaultTimeLocale
    let timeZone = sessionTimeZone session
    let defaultWeekFormat =
        sessionValue session "default_week_format"
        |> Option.bind tryInt32
        |> Option.defaultValue 0
    let maxPointsInGeometry =
        maxPointsInGeometryOverride.Value
        |> Option.orElseWith (fun () -> sessionValue session "max_points_in_geometry" |> Option.bind tryInt32)
        |> Option.defaultValue Limits.defaultMaxPointsInGeometry

    let loginUser = if session.LoginUser = "" then session.User else session.LoginUser
    let clientHost = session.ClientHost
    let version = sessionValue session "version" |> Option.map VString |> Option.defaultValue VNull
    let currentUser = Auth.formatAccount (accountOf session)
    let currentRole = Auth.formatCurrentRoles session.ActiveRoles

    registry
    |> Functions.registerStringScalar
        "AES_ENCRYPT"
        (fun index -> index < 2)
        (Functions.FixedCollation("binary", 4))
        (Functions.aesEncrypt blockEncryptionMode)
    |> Functions.registerStringScalar
        "AES_DECRYPT"
        (fun index -> index < 2)
        (Functions.FixedCollation("binary", 4))
        (Functions.aesDecrypt blockEncryptionMode)
    |> Functions.registerScalar "DATE_FORMAT" (Functions.dateFormatFn timeLocale)
    |> Functions.registerScalar "DAYNAME" (Functions.dayNameFn timeLocale)
    |> Functions.registerScalar "MONTHNAME" (Functions.monthNameFn timeLocale)
    |> Functions.registerScalar "NOW" (Functions.currentTimestampFn timeZone)
    |> Functions.registerScalar "CURRENT_TIMESTAMP" (Functions.currentTimestampFn timeZone)
    |> Functions.registerScalar "LOCALTIME" (Functions.currentTimestampFn timeZone)
    |> Functions.registerScalar "LOCALTIMESTAMP" (Functions.currentTimestampFn timeZone)
    |> Functions.registerScalar "SYSDATE" (Functions.currentTimestampFn timeZone)
    |> Functions.registerScalar "CURDATE" (Functions.currentDateFn timeZone)
    |> Functions.registerScalar "CURRENT_DATE" (Functions.currentDateFn timeZone)
    |> Functions.registerScalar "CURTIME" (Functions.currentTimeFn timeZone)
    |> Functions.registerScalar "CURRENT_TIME" (Functions.currentTimeFn timeZone)
    |> Functions.registerScalar "TIMESTAMP" (Functions.timestampFn timeZone)
    |> Functions.registerScalar "UNIX_TIMESTAMP" (Functions.unixTimestampFn timeZone)
    |> Functions.registerScalar "FROM_UNIXTIME" (Functions.fromUnixTimeFn timeZone timeLocale)
    |> Functions.registerScalar "CONVERT_TZ" (Functions.convertTzFn (TimeZones.resolve store))
    |> Functions.registerScalar "WEEK" (Functions.weekFn defaultWeekFormat)
    |> Functions.registerScalar
        "ST_BUFFER_STRATEGY"
        (Functions.geometryBufferStrategyFn maxPointsInGeometry)
    |> Functions.registerScalar "DATABASE" database
    |> Functions.registerScalar "SCHEMA" database
    |> Functions.registerScalar "VERSION" (fun _ -> version)
    |> Functions.registerScalar "CONNECTION_ID" (fun _ -> VInt(int64 connectionId))
    |> Functions.registerScalar "GET_LOCK" (getAdvisoryLock store connectionId)
    |> Functions.registerScalar "RELEASE_LOCK" (releaseAdvisoryLock store connectionId)
    |> Functions.registerScalar "IS_FREE_LOCK" (inspectAdvisoryLock store false)
    |> Functions.registerScalar "IS_USED_LOCK" (inspectAdvisoryLock store true)
    |> Functions.registerScalar "RELEASE_ALL_LOCKS" (fun args ->
        if args.IsEmpty then
            VInt(int64 (releaseAllAdvisoryLocks store connectionId))
        else
            raise (Functions.SqlError(1582, "Incorrect parameter count in the call to native function 'RELEASE_ALL_LOCKS'")))
    |> Functions.registerScalar "CURRENT_USER" (fun _ -> VString currentUser)
    |> Functions.registerScalar "CURRENT_ROLE" (fun _ -> VString currentRole)
    |> Functions.registerScalar "USER" (fun _ -> VString(loginUser + "@" + clientHost))
    |> Functions.registerScalar "SESSION_USER" (fun _ -> VString(loginUser + "@" + clientHost))
    |> Functions.markScalarsStable
        [ "AES_ENCRYPT"; "AES_DECRYPT"; "DATE_FORMAT"; "DAYNAME"; "MONTHNAME"
          "TIMESTAMP"; "FROM_UNIXTIME"; "CONVERT_TZ"; "WEEK"; "ST_BUFFER_STRATEGY" ]

/// Adds the functions whose results every write changes.
let private withStatementCounters (session: Session) registry =
    let lastGeneratedId = session.LastGeneratedId
    let lastRowCount = session.LastRowCount
    let foundRows = session.FoundRows

    registry
    |> Functions.registerScalar "LAST_INSERT_ID" (fun _ -> VInt lastGeneratedId)
    |> Functions.registerScalar "ROW_COUNT" (fun _ -> VInt lastRowCount)
    |> Functions.registerScalar "FOUND_ROWS" (fun _ -> VUInt foundRows)

let private registryFor (session: Session) : Functions.Registry =
    let inputs =
        { StoreIdentity = session.Store
          FunctionIdentity = session.CustomFunctions
          VariableIdentity = session.Variables
          SelectedDatabase = session.Database
          EffectiveUser = session.User
          EffectiveAccountHost = session.AccountHost
          EffectiveRoles = session.ActiveRoles
          LoginIdentity = session.LoginUser
          PeerHost = session.ClientHost
          ConnectionIdentity = session.ConnectionId
          GeneratedId = session.LastGeneratedId
          AffectedRows = session.LastRowCount
          FoundRowCount = session.FoundRows
          GeometryPointOverride = maxPointsInGeometryOverride.Value }
    // StatusCounters is the session-owned cell retained across immutable record updates.
    let cache = registryCaches.GetValue(session.StatusCounters, fun _ -> { Entry = None })
    lock cache (fun () ->
        match cache.Entry with
        | Some(previous, _, registry) when sameRegistryInputs previous inputs && sameStatementCounters previous inputs -> registry
        | entry ->
            let sessionRegistry =
                match entry with
                | Some(previous, sessionRegistry, _) when sameRegistryInputs previous inputs -> sessionRegistry
                | _ -> buildRegistryFor session

            let registry = withStatementCounters session sessionRegistry
            cache.Entry <- Some(inputs, sessionRegistry, registry)
            registry)

let internal viewColumnsForSession (session: Session) database table =
    let store = Session.currentStore session
    match Executor.viewColumns store (registryFor session) database table with
    | Some columns -> Some(Ok columns)
    | None when Executor.viewExists store database table ->
        Some(Error(Executor.invalidViewError database table))
    | None -> None

let private storedFunctionEntries store =
    match Storage.scanList store "mysql" "functions" with
    | Ok(_, rows) -> rows |> List.choose SystemCatalog.StoredFunction.tryRead
    | Error _ -> []

let private registerStoredFunctions registry functions invoke =
    let register registry (routine: SystemCatalog.StoredFunction.Entry) =
        let name = routine.Schema + "." + routine.Name
        let call arguments = invoke routine arguments
        match Parser.parseColumnTypeWithOptions (SqlMode.parserOptionsFor routine.SqlMode) routine.ReturnType with
        | Error _ -> Functions.registerScalar name call registry
        | Ok columnType ->
            let metadata = ColumnWire.metadataOfType columnType
            let metadata =
                match columnType with
                | TChar _ | TVarchar _ | TTinyText | TText | TMediumText | TLongText | TEnum _ | TSet _ ->
                    let collationId =
                        Collation.idAndSortlen
                        |> Map.tryFind routine.CollationConnection
                        |> Option.map (fst >> uint16)
                    { metadata with CollationId = collationId }
                | _ -> metadata
            Functions.registerScalarWithMetadata name metadata call registry

    functions |> List.fold register registry

let private preparedRegistryFor session =
    registerStoredFunctions (registryFor session) (storedFunctionEntries session.Store) (fun _ _ -> VNull)

// The owner survives statement rebases and active savepoints. An unknown
// owner or an interrupted statement always requires full snapshot validation.
module private SerializableReads =
    let private locked = ConditionalWeakTable<TransactionLockContext, obj>()

    let covered (tx: Transaction) =
        tx.Isolation = Serializable && tx.Xa.IsNone
        && tx.Snapshot.TransactionLocks |> Option.exists (locked.TryGetValue >> fst)

    let invalidate (tx: Transaction) =
        if tx.Isolation = Serializable then
            tx.Snapshot.TransactionLocks |> Option.iter (locked.Remove >> ignore)

    let record (snapshot: Store) =
        snapshot.TransactionLocks |> Option.iter (locked.GetOrCreateValue >> ignore)

let private rebaseTransactionOnto (tx: Transaction) baseCatalog transactionSnapshot =
    let snapshot =
        transactionSnapshot
        |> Storage.carryTransactionLocks tx.Snapshot

    Storage.mergeCatalogInto snapshot tx.BaseCatalog tx.Snapshot.Catalog
    Storage.appendPendingEvents snapshot tx.Snapshot
    baseCatalog, snapshot

let private rebaseTransactionSnapshot (session: Session) (tx: Transaction) : Catalog * Store =
    let baseCatalog, transactionSnapshot = Storage.beginTransactionSnapshotWithBase session.Store

    rebaseTransactionOnto tx baseCatalog transactionSnapshot

let private openBlockingRead (session: Session) refresh strength plan =
    match Storage.lockPrimaryRead (lockWaitTimeout session) session.Store refresh strength plan with
    | Storage.ReadPrimary current -> current
    | _ -> invalidOp "A blocking cursor cannot skip locked rows"

let private openLockingRead (session: Session) refresh strength planningStore (source: TableRef) = function
    | Executor.NoReadScan select -> planningStore, select, 0
    | Executor.LockCoveringIndex(plan, select) ->
        Storage.lockCoveringRead (lockWaitTimeout session) planningStore refresh strength plan, select, 0
    | Executor.LockAggregateInput(scans, select) ->
        let acquire _ plan = openBlockingRead session refresh strength plan
        List.fold acquire planningStore scans, select, 0
    | Executor.LockPrimaryRead(plan, select, keys) ->
        match Storage.lockPrimaryRead (lockWaitTimeout session) session.Store refresh strength plan with
        | Storage.ReadPrimary current -> current, select, 0
        | Storage.SkippedPrimaryPoint current ->
            current, { select with Where = Some(Lit(VInt 0L)) }, 0
        | Storage.ReadSelectedPrimaryKeys(current, rows, consumed) ->
            let qualifier = source.Alias |> Option.defaultValue source.Table
            let selected = Executor.selectLockedPrimaryKeys plan.ReadRangeLimit.IsSome qualifier keys rows select
            current, selected, consumed

let private prepareSharedRead protectGaps session refresh (store: Store) registry dbName (select: SelectStmt) =
    match select.From with
    | Some(FromTable source) ->
        let key = CatalogOverlay.tableKey (source.Database |> Option.defaultValue dbName) source.Table
        if store.TableShadows.ContainsKey key then None
        else
            Executor.tryLockingRead protectGaps WaitForLocks store registry dbName select
            |> Option.map (fun prepared ->
                let current, selected, _ = openLockingRead session refresh ShareLock store source prepared
                current, selected)
    | _ -> None

let private tableDefinitionChanged before after database table =
    let revision store =
        Storage.tableSnapshot store database table
        |> Result.toOption |> Option.map _.SchemaRevision
    revision before <> revision after

let private protectsReadGaps = function
    | RepeatableRead | Serializable -> true
    | ReadCommitted | ReadUncommitted -> false

let private withExpressionReadLocks (session: Session) (transaction: Transaction) onUnprotected body =
    let protectGaps = protectsReadGaps transaction.Isolation
    let refresh () =
        if transaction.Seeded then rebaseTransactionSnapshot session transaction |> snd
        else
            // SET can read a table before the first data statement seeds the snapshot.
            Storage.beginTransactionSnapshotWithBase session.Store
            |> snd |> Storage.carryTransactionLocks transaction.Snapshot
    let prepare store registry dbName (lookup: SelectStmt) =
        let access = prepareSharedRead protectGaps session refresh store registry dbName lookup
        match access, lookup.From with
        | Some(current, _), Some(FromTable source) ->
            if transaction.Isolation = Serializable && tableDefinitionChanged store current (defaultArg source.Database dbName) source.Table then
                onUnprotected ()
        | _ -> onUnprotected ()
        access
    Executor.withExpressionReadLocks prepare body

let private evaluateSessionExpression
    (session: Session)
    (variables: Executor.VariableContext)
    expression
    =
    let store = Session.currentStore session
    let database = session.Database |> Option.defaultValue defaultDatabase

    Auth.requiredPrivilegesForExpression database expression
    |> checkSessionAccess session store
    |> Result.mapError (fun (code, message) -> Err(code, message))
    |> Result.bind (fun () ->
        Executor.withSynchronousVariableContext variables (fun () ->
            let registry = registryFor session
            let evaluate () = Executor.evaluateExpression store registry database expression
            try
                match session.Tx with
                | Some tx when tx.Isolation <> ReadUncommitted ->
                    let mutable covered =
                        SerializableReads.covered tx && not (Expression.exists (Executor.untrackedRead registry) expression)
                    SerializableReads.invalidate tx
                    let result = withExpressionReadLocks session tx (fun () -> covered <- false) evaluate
                    if covered && Result.isOk result then SerializableReads.record tx.Snapshot
                    result
                | _ -> evaluate ()
            with Diagnostics.RaisedCondition error -> Error(ErrInfo error)))

let private likeSuffix (sql: string) : string option =
    let m = Regex.Match(sql, @"LIKE\s+'([^']*)'\s*$", RegexOptions.IgnoreCase)
    if m.Success then Some m.Groups.[1].Value else None

/// `SHOW [SESSION|GLOBAL] VARIABLES [LIKE 'pattern']` — the GLOBAL form
/// reads the store-wide space (defaults + `SET GLOBAL` overrides) instead of
/// this session's values.
let private handleShowVariables (session: Session) (isGlobal: bool) (sql: string) : QueryResult =
    let pattern = likeSuffix sql

    let matches (name: string) =
        match pattern with
        | Some p -> Regex.IsMatch(name, likeToRegex p, RegexOptions.IgnoreCase ||| RegexOptions.Singleline)
        | None -> true

    let source =
        if isGlobal then
            Session.globalVariablesSnapshot (Session.currentStore session)
            |> Map.add "secure_file_priv" (ServerOptions.secureFileVariable session.SecureFiles)
        else
            session.Variables
            |> Map.add "innodb_ft_server_stopword_table" (Session.tryGlobalVariable session.Store "innodb_ft_server_stopword_table" |> Option.flatten)

    let rows =
        source
        |> Map.toList
        |> List.filter (fst >> matches)
        |> List.sortBy fst
        |> List.map (fun (k, v) ->
            let value =
                match v with
                | None when fullTextStopwordTableVariables.Contains k -> Some ""
                | _ when Session.isBooleanVariable k -> Some(Session.booleanVariableText v)
                | _ -> v
            [ Some k; value ])

    ResultSet([ "Variable_name"; "Value" ], rows)

// Catalog introspection stays text-probed because it bypasses Executor;
// InformationSchema owns its result rendering.

let private showStatusRe =
    Regex(@"^SHOW\s+(?:(SESSION|GLOBAL)\s+)?STATUS(\s|$)", RegexOptions.IgnoreCase)

let private showVariablesRe =
    Regex(@"^SHOW\s+(SESSION\s+|GLOBAL\s+)?VARIABLES(\s|$)", RegexOptions.IgnoreCase)

let private showEnginesRe = Regex(@"^SHOW\s+(?:STORAGE\s+)?ENGINES\s*$", RegexOptions.IgnoreCase)
let private showEngineInnodbStatusRe = Regex(@"^SHOW\s+ENGINE\s+INNODB\s+STATUS\s*$", RegexOptions.IgnoreCase)
let private showPluginsRe = Regex(@"^SHOW\s+PLUGINS\s*$", RegexOptions.IgnoreCase)
let private showBinaryLogsRe = Regex(@"^SHOW\s+(?:BINARY|MASTER)\s+LOGS\s*$", RegexOptions.IgnoreCase)
let private showBinaryLogStatusRe = Regex(@"^SHOW\s+BINARY\s+LOG\s+STATUS\s*$", RegexOptions.IgnoreCase)
let private showReplicaStatusRe =
    Regex(@"^SHOW\s+REPLICA\s+STATUS(?:\s+FOR\s+CHANNEL\s+'[^']*')?\s*$", RegexOptions.IgnoreCase)
let private maintenanceTableRe = Regex(@"^(ANALYZE|CHECK|OPTIMIZE|REPAIR)\s+TABLE\s+(.+?)\s*$", RegexOptions.IgnoreCase)
let private partitionMaintenanceRe =
    Regex(@"^ALTER\s+TABLE\s+.+?\s+(?:ANALYZE|CHECK|OPTIMIZE|REPAIR)\s+PARTITION(?:\s|$)", RegexOptions.IgnoreCase)
let private showOpenTablesRe = Regex(@"^SHOW\s+OPEN\s+TABLES(?:\s+(?:FROM|IN)\s+(\S+))?(?:\s+LIKE\s+'([^']*)')?\s*$", RegexOptions.IgnoreCase)
let private showCreateDatabaseRe =
    Regex(@"^SHOW\s+CREATE\s+(?:DATABASE|SCHEMA)(\s+IF\s+NOT\s+EXISTS)?\s+(\S+)\s*$", RegexOptions.IgnoreCase)
let private showCharsetRe = Regex(@"^SHOW\s+(?:CHARACTER\s+SET|CHARSET)(\s|$)", RegexOptions.IgnoreCase)
let private showPrivilegesRe = Regex(@"^SHOW\s+PRIVILEGES\s*$", RegexOptions.IgnoreCase)
let private showProcesslistRe = Regex(@"^SHOW\s+(FULL\s+)?PROCESSLIST\s*$", RegexOptions.IgnoreCase)
let private showCreateUserRe = Regex(@"^SHOW\s+CREATE\s+USER\s+(.+?)\s*;?$", RegexOptions.IgnoreCase)
let private showCreateProgramRe =
    Regex(@"^SHOW\s+CREATE\s+(PROCEDURE|FUNCTION|EVENT)\s+(\S+)\s*;?$", RegexOptions.IgnoreCase)

let private showCreateTriggerRe =
    Regex(@"^SHOW\s+CREATE\s+TRIGGER\s+(\S+)\s*;?$", RegexOptions.IgnoreCase)

let private showTriggersRe =
    Regex(@"^SHOW\s+TRIGGERS(?:\s+(?:FROM|IN)\s+(\S+))?", RegexOptions.IgnoreCase)

let private showEventsRe =
    Regex(@"^SHOW\s+EVENTS(?:\s+(?:FROM|IN)\s+(\S+))?", RegexOptions.IgnoreCase)

let private showRoutineStatusRe =
    Regex(@"^SHOW\s+(PROCEDURE|FUNCTION)\s+STATUS(?:\s|$)", RegexOptions.IgnoreCase)

let private killRe = Regex(@"^KILL\s+(?:(QUERY|CONNECTION)\s+)?(\d+)\s*$", RegexOptions.IgnoreCase)

/// Splits a SHOW statement before its WHERE clause, ignoring quoted text.
let private splitShowWhere (sql: string) : (string * string) option =
    let isWord index = index >= 0 && index < sql.Length && (Char.IsLetterOrDigit sql.[index] || sql.[index] = '_')

    let rec find index quote =
        if index >= sql.Length then None
        else
            match quote, sql.[index] with
            | Some delimiter, '\\' when delimiter <> '`' -> find (index + 2) quote
            | Some delimiter, current when current = delimiter -> find (index + 1) None
            | Some _, _ -> find (index + 1) quote
            | None, ('\'' | '"' | '`' as current) -> find (index + 1) (Some current)
            | None, _ when String.Compare(sql, index, "WHERE", 0, 5, StringComparison.OrdinalIgnoreCase) = 0
                           && not (isWord (index - 1)) && not (isWord (index + 5)) ->
                Some(sql.Substring(0, index).TrimEnd(), sql.Substring(index + 5).Trim().TrimEnd(';'))
            | None, _ -> find (index + 1) None

    if sql.TrimStart().StartsWith("SHOW", StringComparison.OrdinalIgnoreCase) then find 0 None else None

/// Evaluates a SHOW filter over the command's displayed columns.
let private filterShowRows parserOptions registry (condition: string) (names: string list) (rows: string option list list) =
    let columns = names |> List.map (fun name -> Functions.VirtualTable.text name)
    let values () = rows |> List.map (List.map (Option.map VString >> Option.defaultValue VNull) >> Array.ofList)
    let store = Storage.create ()
    store.VirtualTables <- Map.ofList [ "show_rows", Functions.VirtualTable.create "show_rows" columns values ]

    match Parser.parseWithOptions parserOptions ("SELECT * FROM show_rows WHERE " + condition) with
    | Error _ -> Err(1064, "You have an error in your SQL syntax; check the manual that corresponds to your fsdb version for the right syntax to use near 'WHERE " + condition + "'")
    | Ok statement -> Executor.execute store registry Storage.defaultDatabase (0L, 0L) false statement |> snd

/// `ALTER TABLE t DISABLE|ENABLE KEYS` — a MyISAM index-maintenance toggle
/// InnoDB itself treats as a no-op; mysqldump wraps every table's data with
/// it (`/*!40000 ... */`), so restores need the OK.
let private alterKeysRe =
    Regex(@"^ALTER\s+TABLE\s+(\S+)\s+(?:DISABLE|ENABLE)\s+KEYS\s*$", RegexOptions.IgnoreCase)


/// Lifts an `InformationSchema.ShowResult` into `QueryResult` — the one spot
/// `Ok`/`Error` become `ResultSet`/`Err`, so every `SHOW ...` case in
/// `runProbe` below reads as plain data flow instead of repeating the match.
let private showResult: InformationSchema.ShowResult -> QueryResult =
    function
    | Ok(cols, rows) -> ResultSet(cols, rows)
    | Error(code, msg) -> Err(code, msg)

let private tableAccessDenied (session: Session) (table: string) =
    Err(1142, sprintf "SELECT command denied to user '%s'@'localhost' for table '%s'" session.User table)

let private showTableResult (session: Session) (dbName: string) (table: string) (result: InformationSchema.ShowResult) =
    let canSee = canSessionSeeTable session (Session.currentStore session) dbName table

    match result with
    | Error _ -> showResult result
    | Ok _ when canSee -> showResult result
    | Ok _ -> tableAccessDenied session table

let private visibleTableRows (session: Session) (dbName: string) (rows: string option list list) =
    let canSee = canSessionSeeTable session (Session.currentStore session) dbName

    rows |> List.filter (function Some table :: _ -> canSee table | _ -> false)

let private inspectAccount (session: Session) (wanted: Auth.Account) (render: unit -> QueryResult) =
    let viewer = accountOf session

    if Auth.sameAccount wanted viewer || hasSessionGlobalPrivilege session "SELECT" then
        session, render ()
    else
        session, Err(1142, sprintf "SELECT command denied to user '%s'@'localhost' for table 'user'" session.User)

let private showWarningsRe =
    Regex(@"^SHOW\s+WARNINGS(\s+LIMIT\s+\d+(\s*,\s*\d+)?)?$", RegexOptions.IgnoreCase)

let private showErrorsRe =
    Regex(@"^SHOW\s+ERRORS(\s+LIMIT\s+\d+(\s*,\s*\d+)?)?$", RegexOptions.IgnoreCase)

let private showCountWarningsRe = Regex(@"^SHOW\s+COUNT\(\*\)\s+WARNINGS$", RegexOptions.IgnoreCase)
let private showCountErrorsRe = Regex(@"^SHOW\s+COUNT\(\*\)\s+ERRORS$", RegexOptions.IgnoreCase)

let private showTablesRe =
    Regex(@"^SHOW\s+(FULL\s+)?TABLES(\s+(?:FROM|IN)\s+(\S+))?", RegexOptions.IgnoreCase)

let private handleShowTables (session: Session) (sql: string) : QueryResult =
    let m = showTablesRe.Match sql
    let full = m.Groups.[1].Success
    let dbName = if m.Groups.[3].Success then stripIdentifierQuotes m.Groups.[3].Value else session.Database |> Option.defaultValue defaultDatabase

    let store = Session.currentStore session

    let fsdbTables =
        store.VirtualTables |> Map.toList |> List.map (fun (_, vt) -> vt.Name)

    let result =
        InformationSchema.showTables store.Catalog fsdbTables dbName full (likeSuffix sql)
        |> Result.map (fun (columns, rows) -> columns, visibleTableRows session dbName rows)

    showResult result

let private handleShowDatabases (session: Session) (sql: string) : QueryResult =
    let store = Session.currentStore session

    let columns, rows = InformationSchema.showDatabases store.Catalog (not (Map.isEmpty store.VirtualTables)) (likeSuffix sql)
    let visible = rows |> List.filter (function | [ Some db ] -> canSessionSeeDatabase session store db | _ -> false)
    ResultSet(columns, visible)

/// The catalog `SHOW COLUMNS`/`DESCRIBE`/`SHOW CREATE TABLE`/`SHOW INDEX`
/// should resolve against. Session-local and virtual tables aren't in the
/// shared catalog, but clients still introspect them through these forms.
let private catalogWithOverlay (session: Session) (dbName: string) (table: string) : Storage.Catalog =
    let store = Session.currentStore session
    let catalog = CatalogOverlay.merge store.Catalog session.TemporaryCatalog

    if String.Equals(dbName, Storage.defaultDatabase, StringComparison.OrdinalIgnoreCase) then
        match Map.tryFind (table.ToLowerInvariant()) store.VirtualTables with
        | Some vt ->
            catalog
            |> Map.change (dbName.ToLowerInvariant()) (fun current ->
                current
                |> Option.defaultValue Map.empty
                |> Map.add (table.ToLowerInvariant()) (Storage.virtualTableStub vt)
                |> Some)
        | None -> catalog
    else
        catalog

let private showColumnsRe =
    Regex(@"^SHOW\s+(FULL\s+)?(?:COLUMNS|FIELDS)\s+(?:FROM|IN)\s+(\S+)(\s+(?:FROM|IN)\s+(\S+))?", RegexOptions.IgnoreCase)

let private describeRe = Regex(@"^(?:DESCRIBE|DESC)\s+(\S+)\s*$", RegexOptions.IgnoreCase)

let private showCreateTableRe = Regex(@"^SHOW\s+CREATE\s+TABLE\s+(\S+)\s*$", RegexOptions.IgnoreCase)
let private showCreateViewRe = Regex(@"^SHOW\s+CREATE\s+VIEW\s+(\S+)\s*$", RegexOptions.IgnoreCase)

let private showIndexRe =
    Regex(@"^SHOW\s+(?:INDEX|INDEXES|KEYS)\s+(?:FROM|IN)\s+(\S+)(\s+(?:FROM|IN)\s+(\S+))?", RegexOptions.IgnoreCase)

let private showTableStatusRe = Regex(@"^SHOW\s+TABLE\s+STATUS(\s+(?:FROM|IN)\s+(\S+))?", RegexOptions.IgnoreCase)

let private handleShowTableStatus (session: Session) (sql: string) : QueryResult =
    let m = showTableStatusRe.Match sql
    let dbName = if m.Groups.[2].Success then stripIdentifierQuotes m.Groups.[2].Value else session.Database |> Option.defaultValue defaultDatabase

    let expiry = sessionValue session "information_schema_stats_expiry" |> Option.bind tryInt64 |> Option.defaultValue 86400L
    let store = Session.currentStore session
    Storage.ensureTableStatistics store expiry
    InformationSchema.showTableStatusWithStatisticsExpiry expiry store.Catalog dbName (likeSuffix sql)
    |> Result.map (fun (columns, rows) -> columns, visibleTableRows session dbName rows)
    |> showResult

/// Returns the (possibly updated) session alongside the result: statements
/// like USE and SET change session state, and threading it through the
/// return value keeps `handle` a pure function of its inputs instead of
/// mutating the session out from under the caller.
///
/// These match one already-comma-split assignment (`splitSetAssignments`
/// strips the leading `SET` keyword before splitting), not a whole `SET`
/// statement.
let private setNames = Regex(@"^NAMES\s+'?(\w+)'?(?:\s+COLLATE\s+'?(\w+)'?)?", RegexOptions.IgnoreCase)

/// Group 1 (optional) is the scope prefix — `"SESSION "`, `"GLOBAL "`,
/// `"@@SESSION."`, `"@@GLOBAL."`, or bare `"@@"` — read by `parseSetFragment`
/// via `isGlobalScope` to route `GLOBAL`-scoped assignments to the store's
/// global-variable map instead of this session's own `Variables`.
let private setVar =
    Regex(
        @"^(SESSION\s+|GLOBAL\s+|@@SESSION\.|@@GLOBAL\.|@@)?(`[^`]+`|\w+)\s*=\s*(.+)$",
        RegexOptions.IgnoreCase ||| RegexOptions.Singleline
    )

let private quotedSetLiteral = Regex("^(['\"])(.*)\\1$", RegexOptions.Singleline)
let private bareSetIdentifier = Regex("^\\w+$")

let private boundedIntegerVariables =
    Map.ofList
        [ "max_sp_recursion_depth", 255UL
          "max_error_count", 65535UL
          "div_precision_increment", 30UL
          "information_schema_stats_expiry", 31536000UL
          "max_execution_time", UInt64.MaxValue
          "sql_select_limit", UInt64.MaxValue ]

let private typedSetVariables =
    Set.union fullTextStopwordTableVariables (boundedIntegerVariables |> Map.keys |> Set.ofSeq)

let private literalSetRhs (options: Parser.ParserOptions) (rhs: string) : Value option =
    let rhs = rhs.Trim()
    let quoted = quotedSetLiteral.Match rhs

    if options.NoBackslashEscapes then
        None
    elif quoted.Success then
        // MySQL leaves the final escaped quote's preceding slash in this
        // SET-specific spelling; Parser's generic string grammar cannot
        // preserve it.
        Some(VString quoted.Groups.[2].Value)
    elif String.Equals(rhs, "NULL", StringComparison.OrdinalIgnoreCase) then
        Some VNull
    else
        None

let private parserOptionsForSession (session: Session) =
    let options =
        sessionValue session "sql_mode"
        |> Option.defaultValue ""
        |> SqlMode.parserOptionsFor
    { options with LiteralCollation = Some session.Store.ExecutionSettings.ConnectionCollation.Name }

let private emitParseWarnings statement =
    Deprecation.reportParsedSyntax statement
    Expression.literalWarnings statement
    |> List.iter (fun (code, message) -> Diagnostics.warning code message)

/// Evaluates a SET expression against private state so the statement remains
/// atomic when any assignment fails.
let private resolveUserSetRhs
    (session: Session)
    (userVariables: Map<string, Value>)
    (sql: string)
    (rhs: string)
    : Result<Value * Map<string, Value>, QueryResult> =
    let options = parserOptionsForSession session

    match literalSetRhs options rhs with
    | Some value -> Ok(value, userVariables)
    | None ->
        match Parser.parseExpressionWithOptions options rhs with
        | Error detail -> Error(parserError sql detail)
        | Ok expression ->
            emitParseWarnings (Do [ expression ])
            let variables = expressionVariablesFor session userVariables

            evaluateSessionExpression session variables expression
            |> Result.map (fun value -> value, variables.UserVariables.Value)

let private resolveSystemSetRhs
    (session: Session)
    (userVariables: Map<string, Value>)
    (sql: string)
    (rhs: string)
    : Result<Value * Map<string, Value>, QueryResult> =
    match literalSetRhs (parserOptionsForSession session) rhs with
    | Some value -> Ok(value, userVariables)
    | None when bareSetIdentifier.IsMatch(rhs.Trim()) -> Ok(VString(rhs.Trim()), userVariables)
    | None ->
        resolveUserSetRhs session userVariables sql rhs

/// `SET a = 1, b = 2` is one statement assigning several variables — real
/// clients use it (Laravel's `MySqlConnector::configureConnection` sends
/// `SET NAMES 'utf8mb4', SESSION sql_mode='...'` as one call). Splits on
/// commas outside quotes and outside parens, after stripping the leading
/// `SET` keyword, so neither a quoted value with its own commas
/// (`sql_mode`'s comma-separated mode list) nor a function call's argument
/// list (`SET @@SESSION.sql_mode = CONCAT(@@sql_mode, ',ANSI_QUOTES')`) gets
/// split apart.
let private splitSetAssignments = Parser.splitSetAssignmentsWithOptions

/// Outer SET effects are published after all assignments have been validated.
type private TransactionIsolationScope =
    | SessionIsolation
    | NextTransactionIsolation
    | GlobalIsolation

type private SetAction =
    | SetNamesAction of charset: string * collation: string option
    | SetVarAction of name: string * value: string option * isGlobal: bool
    | SetBoundedIntegerAction of name: string * value: uint64 * isGlobal: bool * warning: string option
    | SetTransactionIsolationAction of scope: TransactionIsolationScope * isolation: TransactionIsolation
    | SetUserVarAction of name: string * value: Value

let private routineVariableChanges = System.Threading.AsyncLocal<Set<string> option>()

let private markRoutineVariables names =
    match routineVariableChanges.Value with
    | Some changed -> routineVariableChanges.Value <- Some(Set.union changed (Set.ofList names))
    | None -> ()

let private captureRoutineVariableChanges body =
    let parent = routineVariableChanges.Value

    let result, changed =
        DynamicScope.withValue routineVariableChanges (Some Set.empty) (fun () ->
            let result = body ()
            result, routineVariableChanges.Value |> Option.defaultValue Set.empty)

    parent
    |> Option.iter (fun enclosing -> routineVariableChanges.Value <- Some(Set.union enclosing changed))

    result, changed

let private connectionVariableNames =
    [ "character_set_client"; "character_set_connection"; "character_set_results"; "collation_connection" ]

let private normalizeBoundedInteger name maximum =
    let bounded original value =
        let boundedValue = min value maximum
        let warning =
            if boundedValue = value then
                None
            else
                Some(sprintf "Truncated incorrect %s value: '%s'" name original)

        Ok(boundedValue, warning)

    function
    | VInt value when value < 0L ->
        Ok(0UL, Some(sprintf "Truncated incorrect %s value: '%d'" name value))
    | VInt value -> bounded (string value) (uint64 value)
    | VUInt value -> bounded (string value) value
    | _ -> Error(Err(1232, sprintf "Incorrect argument type to variable '%s'" name))

let private normalizeLongQueryTime value =
    match value |> toText |> Option.bind tryParseLongQueryTime with
    | Some seconds ->
        let bounded = seconds |> max 0M |> min 31536000M
        Ok(bounded.ToString("F6", Globalization.CultureInfo.InvariantCulture))
    | None -> Error(Err(1232, "Incorrect argument type to variable 'long_query_time'"))

let private normalizeGeometryPointLimit =
    let bounded value =
        value
        |> max (int64 Limits.minPointsInGeometry)
        |> min (int64 Limits.maxPointsInGeometryLimit)
        |> int
        |> Ok

    function
    | VInt value -> bounded value
    | VUInt value when value > uint64 Int64.MaxValue -> Ok Limits.maxPointsInGeometryLimit
    | VUInt value -> bounded (int64 value)
    | _ -> Error(Err(1232, "Incorrect argument type to variable 'max_points_in_geometry'"))

let private boundedHintMessage (message: string) =
    if message.Length > 511 then message.Substring(0, 511) else message

let private boundedHintPart (value: string) =
    if value.Length > 511 then value.Substring(0, 511) else value

let private statementGeometryAssignment (hints: OptimizerHints.Hint list) =
    let mutable assignment = None
    let diagnostics = ResizeArray<int * int * string>()
    for hint in hints do
        match hint.Value with
        | OptimizerHints.SetVariable(rawName, value) ->
            if not (rawName.Equals("max_points_in_geometry", StringComparison.OrdinalIgnoreCase)) then
                let name = boundedHintPart rawName |> fun name -> name.ToLowerInvariant()
                diagnostics.Add(OptimizerHints.contextOrder hint, 3128,
                    boundedHintMessage (sprintf "Unresolved name '%s' for SET_VAR hint" name))
            elif assignment.IsSome then
                diagnostics.Add(OptimizerHints.contextOrder hint, 3126,
                    boundedHintMessage (sprintf "Hint SET_VAR(max_points_in_geometry=%s)  is ignored as conflicting/duplicated" (boundedHintPart value)))
            else assignment <- Some value
        | _ -> ()
    assignment, List.ofSeq diagnostics

let private statementGeometryPointLimit assignment =
    assignment |> Option.bind (fun (value: string) ->
        if value.Length > 0 && (value |> Seq.forall (fun character -> character >= '0' && character <= '9')) then
            let mutable significant = 0

            while significant < value.Length && value.[significant] = '0' do
                significant <- significant + 1

            let digitCount = value.Length - significant

            let parsed =
                if digitCount = 0 then
                    0
                elif digitCount > 7 then
                    Limits.maxPointsInGeometryLimit + 1
                else
                    Int32.Parse(value.Substring significant, Globalization.CultureInfo.InvariantCulture)

            let bounded =
                parsed
                |> max Limits.minPointsInGeometry
                |> min Limits.maxPointsInGeometryLimit

            if bounded <> parsed then
                Diagnostics.warning
                    1292
                    (boundedHintMessage (sprintf "Truncated incorrect max_points_in_geometry value: '%s'" (boundedHintPart value)))

            Some bounded
        else
            Diagnostics.warning 1232 "Incorrect argument type to variable 'max_points_in_geometry'"
            None)

let private parsedStatementHints emitWarnings options (sql: string) =
    let parsed =
        Parser.optimizerHintLocationsWithOptions options sql
        |> List.map (OptimizerHints.parse options)
    if emitWarnings then
        let formatDiagnostic = OptimizerHints.diagnosticFormatter sql
        for _, diagnostics in parsed do
            for diagnostic in diagnostics do
                Diagnostics.warning 1064 (formatDiagnostic diagnostic)
    parsed |> List.collect fst, parsed |> List.exists (snd >> List.isEmpty >> not)

type private TimeoutHintScope = StandaloneStatement | StoredRoutine

let private statementTimeoutHint scope options sql (hints: OptimizerHints.Hint list) =
    let mutable timeout = None
    let diagnostics = ResizeArray<int * int * string>()
    let warn offset code message = diagnostics.Add(offset, code, message)
    let viewDefinition =
        lazy (match Parser.parseWithOptions options sql with Ok(CreateView _) -> true | _ -> false)
    for parsed in hints do
        match parsed.Value with
        | OptimizerHints.Timeout value ->
            let hint = parsed.Location
            if scope = StoredRoutine then
                warn (OptimizerHints.contextOrder parsed) 3125 "MAX_EXECUTION_TIME hint is supported by top-level standalone SELECT statements only"
            else
                match hint.StatementKeyword with
                | "CREATE" | "ALTER" when viewDefinition.Value -> ()
                | "SELECT" | "WITH" | "EXPLAIN" when hint.IsLeadingSelect ->
                    match timeout with
                    | Some _ -> warn (OptimizerHints.contextOrder parsed) 3126 (sprintf "Hint MAX_EXECUTION_TIME(%d) is ignored as conflicting/duplicated" value)
                    | None -> timeout <- Some value
                | _ -> warn (OptimizerHints.contextOrder parsed) 3125 "MAX_EXECUTION_TIME hint is supported by top-level standalone SELECT statements only"
        | _ -> ()
    timeout, List.ofSeq diagnostics

let private resolveStatementHints (session: Session) options sql hasSyntaxDiagnostics hints =
    let indexesFor (reference: TableRef) =
        let database = reference.Database |> Option.orElse session.Database |> Option.defaultValue defaultDatabase
        CatalogOverlay.tryTable session.TemporaryCatalog (database, reference.Table)
        |> Option.orElseWith (fun () -> Storage.tableSnapshot (Session.currentStore session) database reference.Table |> Result.toOption)
        |> Option.map (fun table ->
            [ if table.Columns |> List.exists _.PrimaryKey then "PRIMARY"
              yield! table.Indexes |> List.map _.Name ])
    OptimizerHintResolution.resolve options sql hasSyntaxDiagnostics hints indexesFor

let private emitHintDiagnostics diagnostics =
    for code, message in diagnostics do Diagnostics.warning code message

let private emitContextHintDiagnostics diagnostics =
    diagnostics
    |> List.sortBy (fun (order, _, _) -> order)
    |> List.iter (fun (_, code, message) -> Diagnostics.warning code message)

let private withStatementHintsCore session scope emitWarnings options sql body =
    let hints, hasSyntaxDiagnostics = parsedStatementHints emitWarnings options sql
    let resolution =
        if scope = StandaloneStatement then resolveStatementHints session options sql hasSyntaxDiagnostics hints
        else OptimizerHintResolution.empty
    let hints = resolution.Hints |> Option.defaultValue hints
    let timeout, timeoutDiagnostics = statementTimeoutHint scope options sql hints
    let assignment, variableDiagnostics = statementGeometryAssignment hints
    if emitWarnings then
        emitContextHintDiagnostics (resolution.Context @ timeoutDiagnostics @ variableDiagnostics)
    let pointLimit = statementGeometryPointLimit assignment
    if emitWarnings then emitHintDiagnostics resolution.Resolution
    Executor.withJoinHintDiagnostics resolution.Execution (fun () ->
        DynamicScope.withValue selectTimeoutOverride timeout (fun () ->
            match pointLimit with
            | Some pointLimit -> DynamicScope.withValue maxPointsInGeometryOverride (Some pointLimit) body
            | None -> body ()))

let private withPreparedStatementHints session options sql body =
    withStatementHintsCore session StandaloneStatement false options sql body

let private emitRoutineHintDiagnostics (session: Session) kind schema name options (definition: string) =
    if definition.Contains("/*+", StringComparison.Ordinal) && session.RoutineDiagnostics.FirstLoad(session.Store, kind, schema, name) then
        parsedStatementHints true options definition
        |> fst
        |> statementTimeoutHint StoredRoutine options definition
        |> snd
        |> emitContextHintDiagnostics

let private applyConnectionEncoding (session: Session) charset (collation: Collation.Collation option) =
    markRoutineVariables connectionVariableNames
    setConnectionCharset session.Store charset
    collation |> Option.iter (setConnectionCollation session.Store)

    { session with
        Variables =
            session.Variables
            |> Map.add "character_set_client" (Some charset)
            |> Map.add "character_set_connection" (Some charset)
            |> Map.add "character_set_results" (Some charset)
            |> Map.add "collation_connection" (collation |> Option.map _.Name) }

/// System variables real MySQL accepts an explicit `NULL` for (rather than
/// the 1231 "can't be set to the value of NULL" every other variable
/// raises) — connector handshakes reset the results charset exactly this
/// way. Grows as real clients ask for more.
let private nullableSystemVars = Set.ofList [ "character_set_results" ]

let private normalizeOnOff name value =
    match value |> toText |> Option.map (_.Trim().ToUpperInvariant()) with
    | Some("1" | "ON") -> Ok "ON"
    | Some("0" | "OFF") -> Ok "OFF"
    | Some value -> Error(Err(1231, sprintf "Variable '%s' can't be set to the value of '%s'" name value))
    | None -> Error(Err(1231, sprintf "Variable '%s' can't be set to the value of 'NULL'" name))

let private normalizeEnumVariable name values value =
    let raw = value |> toText |> Option.map (_.Trim().ToUpperInvariant())

    values
    |> List.indexed
    |> List.tryPick (fun (ordinal, canonical) ->
        raw
        |> Option.filter (fun candidate -> candidate = string ordinal || candidate = canonical)
        |> Option.map (fun _ -> canonical))
    |> function
        | Some canonical -> Ok canonical
        | None ->
            Error(
                Err(
                    1231,
                    sprintf
                        "Variable '%s' can't be set to the value of '%s'"
                        name
                        (raw |> Option.defaultValue "NULL")
                )
            )

let private normalizeTransactionTrackingInfo =
    normalizeEnumVariable "session_track_transaction_info" [ "OFF"; "STATE"; "CHARACTERISTICS" ]

let private normalizeCompletionType =
    normalizeEnumVariable "completion_type" [ "NO_CHAIN"; "CHAIN"; "RELEASE" ]

let private normalizeIsolationLevel (raw: string) : string =
    Regex.Replace(raw.Trim().ToUpperInvariant(), @"\s+", "-")

let private transactionIsolationOf (value: string) : Result<TransactionIsolation, QueryResult> =
    match normalizeIsolationLevel value with
    | "READ-UNCOMMITTED" -> Ok ReadUncommitted
    | "READ-COMMITTED" -> Ok ReadCommitted
    | "REPEATABLE-READ" -> Ok RepeatableRead
    | "SERIALIZABLE" -> Ok Serializable
    | _ -> Error(Err(1231, sprintf "Variable 'transaction_isolation' can't be set to the value of '%s'" value))

let private transactionIsolationName =
    function
    | ReadUncommitted -> "READ UNCOMMITTED"
    | ReadCommitted -> "READ COMMITTED"
    | RepeatableRead -> "REPEATABLE READ"
    | Serializable -> "SERIALIZABLE"

let private transactionIsolationValue =
    function
    | ReadUncommitted -> "READ-UNCOMMITTED"
    | ReadCommitted -> "READ-COMMITTED"
    | RepeatableRead -> "REPEATABLE-READ"
    | Serializable -> "SERIALIZABLE"

let private pendingTransactionCharacteristics (session: Session) =
    [ session.PendingTransactionIsolation
      |> Option.map (fun isolation -> sprintf "SET TRANSACTION ISOLATION LEVEL %s;" (transactionIsolationName isolation))
      session.PendingTransactionReadOnly
      |> Option.map (fun readOnly -> if readOnly then "SET TRANSACTION READ ONLY;" else "SET TRANSACTION READ WRITE;") ]
    |> List.choose id
    |> String.concat " "

let private explicitTransactionCharacteristics consistentSnapshot (readOnly: bool option) (session: Session) =
    let isolation =
        session.PendingTransactionIsolation
        |> Option.map (fun value -> sprintf "SET TRANSACTION ISOLATION LEVEL %s; " (transactionIsolationName value))
        |> Option.defaultValue ""

    let access =
        readOnly
        |> Option.orElse session.PendingTransactionReadOnly
        |> Option.map (fun value -> if value then "READ ONLY" else "READ WRITE")

    let options =
        [ if consistentSnapshot then yield "WITH CONSISTENT SNAPSHOT"
          yield! Option.toList access ]
    let suffix = if options.IsEmpty then "" else " " + String.concat ", " options
    isolation + "START TRANSACTION" + suffix + ";"

let private transactionIsolationScope (prefix: string) =
    match prefix.Trim().ToUpperInvariant() with
    | "@@" -> NextTransactionIsolation
    | "GLOBAL"
    | "@@GLOBAL." -> GlobalIsolation
    | _ -> SessionIsolation

/// Normalizes system assignments independently of how their expressions are evaluated.
let private systemSetAction
    (session: Session)
    (scope: string)
    (name: string)
    (usesDefault: bool)
    (resolved: Result<Value * Map<string, Value>, QueryResult>)
    : Result<SetAction * Map<string, Value>, QueryResult> =
    if name = "binlog_format" then
        Diagnostics.warning 1287 "'@@binlog_format' is deprecated and will be removed in a future release."
    let isGlobal = isGlobalScope scope
    let sqlModeAction value sideEffects =
        match SqlMode.tryNormalize value with
        | Ok canonical -> Ok(SetVarAction(name, Some canonical, isGlobal), sideEffects)
        | Error invalid -> Error(Err(1231, sprintf "Variable 'sql_mode' can't be set to the value of '%s'" invalid))

    match resolved with
    | Error result -> Error result
    | Ok _ when isReadOnlyVariable name -> Error(Err(1238, sprintf "Variable '%s' is a read only variable" name))
    | Ok(VNull, _) when not usesDefault && InertVariables.all.ContainsKey name ->
        Error(Err(1231, sprintf "Variable '%s' can't be set to the value of 'NULL'" name))
    | Ok(value, sideEffects) when InertVariables.all.ContainsKey name ->
        let _, variable = InertVariables.all.[name]
        let globalValue = Session.tryGlobalVariable session.Store name |> Option.flatten |> Option.defaultValue variable.Default

        if usesDefault then
            Ok(SetVarAction(name, Some(if isGlobal then variable.Default else globalValue), isGlobal), sideEffects)
        else
            let current =
                if isGlobal then globalValue
                else sessionValue session name |> Option.defaultValue globalValue
            let supplied = toText value |> Option.defaultValue ""

            match InertVariables.normalize name current supplied with
            | Ok(stored, clamped) ->
                if clamped then Diagnostics.warning 1292 (sprintf "Truncated incorrect %s value: '%s'" name supplied)
                Ok(SetVarAction(name, Some stored, isGlobal), sideEffects)
            | Error(code, message) -> Error(Err(code, message))
    | Ok(value, sideEffects) when name = "sql_quote_show_create" ->
        match normalizeOnOff name value with
        | Ok "ON" -> Ok(SetVarAction(name, Some "ON", isGlobal), sideEffects)
        | Ok _ -> Error(Err(1235, "This version of fsdb doesn't yet support 'sql_quote_show_create = OFF'"))
        | Error error -> Error error
    | Ok(value, sideEffects) when readOnlySystemVariables.Contains name ->
        Ok(SetVarAction(name, toText value, isGlobal), sideEffects)
    | Ok(_, sideEffects) when usesDefault && Map.containsKey name boundedIntegerVariables ->
        let value =
            if isGlobal then Session.defaultVariables.[name]
            else Session.tryGlobalVariable session.Store name |> Option.defaultValue Session.defaultVariables.[name]
        Ok(SetVarAction(name, value, isGlobal), sideEffects)
    | Ok(_, sideEffects) when usesDefault && name = "long_query_time" ->
        let value =
            if isGlobal then Session.defaultVariables.[name]
            else Session.tryGlobalVariable session.Store name |> Option.defaultValue Session.defaultVariables.[name]
        Ok(SetVarAction(name, value, isGlobal), sideEffects)
    | Ok(_, sideEffects) when usesDefault && name = "max_points_in_geometry" ->
        let limit =
            if isGlobal then
                Limits.defaultMaxPointsInGeometry
            else
                Session.tryGlobalVariable session.Store name
                |> Option.flatten
                |> Option.bind tryInt32
                |> Option.defaultValue Limits.defaultMaxPointsInGeometry

        Ok(SetVarAction(name, Some(string limit), isGlobal), sideEffects)
    | Ok(_, sideEffects)
        when usesDefault
             && (name = "activate_all_roles_on_login"
                 || name = "event_scheduler"
                 || name = "general_log"
                 || name = "slow_query_log"
                 || name = "log_output"
                 || name = "mandatory_roles"
                 || name = "protocol_compression_algorithms") ->
        Ok(SetVarAction(name, Session.defaultVariables.[name], isGlobal), sideEffects)
    | Ok(_, sideEffects)
        when usesDefault
             && (name = "completion_type" || name = "session_track_transaction_info") ->
        let value =
            if isGlobal then
                Session.defaultVariables.[name]
            else
                Session.tryGlobalVariable session.Store name |> Option.defaultValue Session.defaultVariables.[name]

        Ok(SetVarAction(name, value, isGlobal), sideEffects)
    | Ok(_, sideEffects) when usesDefault && (name = "binlog_format" || name = "sql_log_bin") ->
        let value =
            if isGlobal || name = "sql_log_bin" then Session.defaultVariables.[name]
            else Session.tryGlobalVariable session.Store name |> Option.defaultValue Session.defaultVariables.[name]
        Ok(SetVarAction(name, value, isGlobal), sideEffects)
    | Ok(value, sideEffects) when name = "binlog_format" ->
        normalizeEnumVariable name [ "MIXED"; "STATEMENT"; "ROW" ] value
        |> Result.map (fun value -> SetVarAction(name, Some value, isGlobal), sideEffects)
    | Ok(value, sideEffects) when name = "sql_safe_updates" ->
        normalizeOnOff name value
        |> Result.map (fun value -> SetVarAction(name, Some(if value = "ON" then "1" else "0"), isGlobal), sideEffects)
    | Ok(value, sideEffects) when name = "sql_log_bin" || name = "general_log" || name = "slow_query_log" ->
        normalizeOnOff name value
        |> Result.map (fun value -> SetVarAction(name, Some(if value = "ON" then "1" else "0"), isGlobal), sideEffects)
    | Ok(value, sideEffects) when name = "log_output" ->
        let parts =
            toText value
            |> Option.defaultValue ""
            |> _.Split(',', StringSplitOptions.TrimEntries ||| StringSplitOptions.RemoveEmptyEntries)
            |> Array.map _.ToUpperInvariant()
            |> Set.ofArray

        if parts.IsEmpty || not (Set.isSubset parts (set [ "FILE"; "TABLE"; "NONE" ])) then
            let supplied = toText value |> Option.defaultValue "NULL"
            Error(Err(1231, sprintf "Variable 'log_output' can't be set to the value of '%s'" supplied))
        else
            let canonical = [ "FILE"; "NONE"; "TABLE" ] |> List.filter parts.Contains |> String.concat ","
            Ok(SetVarAction(name, Some canonical, isGlobal), sideEffects)
    | Ok(_, sideEffects) when usesDefault && name = "sql_mode" ->
        let value =
            if isGlobal then
                Session.defaultVariables.[name]
            else
                Session.tryGlobalVariable session.Store name
                |> Option.defaultValue Session.defaultVariables.[name]

        match value with
        | Some value -> sqlModeAction value sideEffects
        | None -> Error(Err(1231, "Variable 'sql_mode' can't be set to the value of 'NULL'"))
    | Ok(_, sideEffects) when usesDefault && name = "time_zone" ->
        let value =
            if isGlobal then
                Session.defaultVariables.[name]
            else
                Session.tryGlobalVariable session.Store name
                |> Option.defaultValue Session.defaultVariables.[name]

        Ok(SetVarAction(name, value, isGlobal), sideEffects)
    | Ok(value, sideEffects) when Map.containsKey name boundedIntegerVariables ->
        normalizeBoundedInteger name boundedIntegerVariables.[name] value
        |> Result.map (fun (value, warning) ->
            SetBoundedIntegerAction(name, value, isGlobal, warning), sideEffects)
    | Ok(value, sideEffects) when name = "long_query_time" ->
        normalizeLongQueryTime value
        |> Result.map (fun seconds -> SetVarAction(name, Some seconds, isGlobal), sideEffects)
    | Ok(value, sideEffects) when name = "max_points_in_geometry" ->
        normalizeGeometryPointLimit value
        |> Result.map (fun limit -> SetVarAction(name, Some(string limit), isGlobal), sideEffects)
    | Ok(value, sideEffects) when name = "sql_mode" ->
        match toText value with
        | Some value -> sqlModeAction value sideEffects
        | None -> Error(Err(1231, "Variable 'sql_mode' can't be set to the value of 'NULL'"))
    | Ok(VString value, sideEffects) when name = "block_encryption_mode" ->
        match Functions.tryBlockEncryptionMode value with
        | Some canonical -> Ok(SetVarAction(name, Some canonical, isGlobal), sideEffects)
        | None -> Error(Err(1231, sprintf "Variable '%s' can't be set to the value of '%s'" name value))
    | Ok(VString value, sideEffects) when name = "transaction_isolation" ->
        transactionIsolationOf value
        |> Result.map (fun isolation ->
            SetTransactionIsolationAction(transactionIsolationScope scope, isolation), sideEffects)
    | Ok(_, _) when name = "transaction_isolation" ->
        Error(Err(1231, "Variable 'transaction_isolation' can't be set to the value of 'NULL'"))
    | Ok(VString value, sideEffects) when name = "collation_connection" ->
        match Collation.tryFind value with
        | Some _ -> Ok(SetVarAction(name, Some value, isGlobal), sideEffects)
        | None -> Error(Err(1273, sprintf "Unknown collation: '%s'" value))
    | Ok(VString value, sideEffects) when name = "lc_time_names" ->
        match Functions.tryTimeLocale value with
        | Some _ -> Ok(SetVarAction(name, Some value, isGlobal), sideEffects)
        | None -> Error(Err(1649, sprintf "Unknown locale: '%s'" value))
    | Ok(VString value, sideEffects) when name = "time_zone" ->
        match TimeZones.resolve session.Store value with
        | Some zone -> Ok(SetVarAction(name, Some(Temporal.sqlTimeZoneText zone), isGlobal), sideEffects)
        | None -> Error(Err(1298, sprintf "Unknown or incorrect time zone: '%s'" value))
    | Ok(_, _) when name = "innodb_ft_server_stopword_table" && not isGlobal ->
        Error(Err(1229, sprintf "Variable '%s' is a GLOBAL variable and should be set with SET GLOBAL" name))
    | Ok(value, sideEffects) when fullTextStopwordTableVariables.Contains name ->
        let value =
            if usesDefault then
                if isGlobal then VNull
                else Session.tryGlobalVariable session.Store name |> Option.flatten |> Option.map VString |> Option.defaultValue VNull
            else value
        match value with
        | VNull -> Ok(SetVarAction(name, None, isGlobal), sideEffects)
        | VString source when tryFullTextStopwordTable session.Store source |> Option.isSome ->
            Ok(SetVarAction(name, Some source, isGlobal), sideEffects)
        | VString source -> Error(Err(1231, sprintf "Variable '%s' can't be set to the value of '%s'" name source))
        | _ -> Error(Err(1232, sprintf "Incorrect argument type to variable '%s'" name))
    | Ok(value, sideEffects) when name = "event_scheduler" || name = "activate_all_roles_on_login" || name = "innodb_ft_enable_stopword" || name = "innodb_optimize_fulltext_only" ->
        normalizeOnOff name value
        |> Result.map (fun value -> SetVarAction(name, Some value, isGlobal), sideEffects)
    | Ok(value, sideEffects) when name = "session_track_transaction_info" ->
        normalizeTransactionTrackingInfo value
        |> Result.map (fun value -> SetVarAction(name, Some value, isGlobal), sideEffects)
    | Ok(value, sideEffects) when name = "completion_type" ->
        normalizeCompletionType value
        |> Result.map (fun value -> SetVarAction(name, Some value, isGlobal), sideEffects)
    | Ok(value, sideEffects) when name = "mandatory_roles" ->
        match toText value with
        | Some value when Session.tryParseMandatoryRoles value |> Option.isSome ->
            Ok(SetVarAction(name, Some value, isGlobal), sideEffects)
        | Some value -> Error(Err(1231, sprintf "Variable 'mandatory_roles' can't be set to the value of '%s'" value))
        | None -> Error(Err(1231, "Variable 'mandatory_roles' can't be set to the value of 'NULL'"))
    | Ok(VNull, sideEffects) when nullableSystemVars.Contains name -> Ok(SetVarAction(name, None, isGlobal), sideEffects)
    | Ok(VNull, _) -> Error(Err(1231, sprintf "Variable '%s' can't be set to the value of 'NULL'" name))
    | Ok(value, sideEffects) -> Ok(SetVarAction(name, toText value, isGlobal), sideEffects)

let private namesSetAction charset collation =
    match collation with
    | Some name when Collation.tryFind name |> Option.isNone ->
        Error(Err(1273, sprintf "Unknown collation: '%s'" name))
    | _ -> Ok(SetNamesAction(charset, collation))

/// Parses one SET fragment without mutating the session. Nested assignments
/// remain visible to subsequent right-hand sides in the same statement.
let private parseSetFragment
    (sql: string)
    (session: Session)
    (userVariables: Map<string, Value>)
    (fragment: string)
    : Result<SetAction * Map<string, Value>, QueryResult> =
    let namesMatch = setNames.Match fragment

    if namesMatch.Success then
        let explicitCollation =
            if namesMatch.Groups.[2].Success then
                Some namesMatch.Groups.[2].Value
            else
                None

        namesSetAction namesMatch.Groups.[1].Value explicitCollation
        |> Result.map (fun action -> action, userVariables)
    else
        match Parser.parseUserVariableSetAssignment fragment with
        | Ok(variable, rhs) ->
            match UserVariableRef.validationError variable with
            | Some message -> Error(Err(3061, message))
            | None ->
                resolveUserSetRhs session userVariables sql rhs
                |> Result.map (fun (value, sideEffects) -> SetUserVarAction(variable.Name, value), sideEffects)
        | Error _ ->
            let varMatch = setVar.Match fragment

            if varMatch.Success then
                let name = stripIdentifierQuotes varMatch.Groups.[2].Value |> _.ToLowerInvariant()

                if Session.tryGlobalVariable session.Store name |> Option.isNone then
                    Error(Err(1193, sprintf "Unknown system variable '%s'" name))
                else
                    let rhs = varMatch.Groups.[3].Value
                    let usesDefault = rhs.Trim().Equals("DEFAULT", StringComparison.OrdinalIgnoreCase)

                    let resolved =
                        if typedSetVariables.Contains name && not usesDefault then
                            resolveUserSetRhs session userVariables sql rhs
                        elif (name = "max_points_in_geometry" || name = "sql_log_bin") && not usesDefault then
                            match rhs.Trim().ToUpperInvariant() with
                            | "TRUE" -> Ok(VInt 1L, userVariables)
                            | "FALSE" -> Ok(VInt 0L, userVariables)
                            | "ON"
                            | "OFF" -> Ok(VString(rhs.Trim()), userVariables)
                            | _ -> resolveUserSetRhs session userVariables sql rhs
                        else
                            resolveSystemSetRhs session userVariables sql rhs

                    systemSetAction session varMatch.Groups.[1].Value name usesDefault resolved
            else
                Error(syntaxError sql)

/// Applies one parsed `SetAction`, including store settings derived from
/// `foreign_key_checks` and `sql_mode`.
let private applySetAction (session: Session) (action: SetAction) : Session =
    match action with
    | SetNamesAction(charset, collation) ->
        match charset.ToLowerInvariant() with
        | "utf8" -> Diagnostics.deprecatedUtf8Alias ()
        | "utf8mb3" -> Diagnostics.deprecatedUtf8mb3 ()
        | _ -> ()

        // `SET NAMES` uses the charset default unless COLLATE is explicit.
        let connectionCollation =
            match collation |> Option.bind Collation.tryFind with
            | Some col -> Some col
            | None ->
                match charset.ToLowerInvariant() with
                | "binary" -> Collation.tryFind "utf8mb4_bin"
                | "utf8mb4" -> Some Collation.defaultCollation
                | "utf8"
                | "utf8mb3" -> Collation.tryFind "utf8mb3_general_ci"
                | "latin1" -> Collation.tryFind "latin1_swedish_ci"
                | "ascii" -> Collation.tryFind "ascii_general_ci"
                | _ -> None

        applyConnectionEncoding session charset connectionCollation
    | SetVarAction(name, value, true) ->
        // Global assignments seed new sessions without changing this one.
        match value with
        | Some value when Limits.isReportableSetting name -> Limits.applySetting name value |> ignore
        | _ -> Session.setGlobalVariable session.Store name value

        session
    | SetBoundedIntegerAction(name, value, true, warning) ->
        warning |> Option.iter (Diagnostics.warning 1292)
        Session.setGlobalVariable session.Store name (Some(string value))
        session
    | SetBoundedIntegerAction(name, value, false, warning) ->
        warning |> Option.iter (Diagnostics.warning 1292)
        markRoutineVariables [ name ]

        { session with
            Variables = Map.add name (Some(string value)) session.Variables }
    | SetVarAction(name, value, false) ->
        markRoutineVariables [ name ]

        // The shared action type also carries nullable system variables.
        if name = "foreign_key_checks" then
            value |> Option.iter (fun v -> setForeignKeyChecks session.Store (v.Trim() <> "0"))

        if name = "sql_mode" then
            value |> Option.iter (setSqlMode session.Store)

        if name = "character_set_client" then
            value |> Option.iter (setConnectionCharset session.Store)

        if name = "collation_connection" then
            value
            |> Option.iter (fun v ->
                match Collation.tryFind v with
                | Some col -> setConnectionCollation session.Store col
                | None -> ())

        if name = "time_zone" then
            value
            |> Option.bind (TimeZones.resolve session.Store)
            |> Option.iter (fun timeZone ->
                Storage.setTimeZone session.Store timeZone
                session.Tx |> Option.iter (fun transaction -> Storage.setTimeZone transaction.Snapshot timeZone))

        { session with Variables = Map.add name value session.Variables }
    | SetTransactionIsolationAction(scope, isolation) ->
        match scope with
        | SessionIsolation ->
            { session with
                PendingTransactionIsolation = None
                Variables = Map.add "transaction_isolation" (Some(transactionIsolationValue isolation)) session.Variables }
        | NextTransactionIsolation -> { session with PendingTransactionIsolation = Some isolation }
        | GlobalIsolation ->
            Session.setGlobalVariable session.Store "transaction_isolation" (Some(transactionIsolationValue isolation))
            session
    | SetUserVarAction(name, value) -> { session with UserVariables = Map.add name (Value.materialize value) session.UserVariables }

let private validateSetAction (session: Session) (action: SetAction) : Result<unit, QueryResult> =
    match action with
    | SetTransactionIsolationAction(GlobalIsolation, _) when not (hasSessionGlobalPrivilege session "SUPER") ->
        Error(Err(1227, "Access denied; you need (at least one of) the SUPER privilege(s) for this operation"))
    | SetTransactionIsolationAction(NextTransactionIsolation, _) when session.Tx.IsSome ->
        Error(Err(1568, "Transaction characteristics can't be changed while a transaction is in progress"))
    | SetTransactionIsolationAction(_, (ReadUncommitted | ReadCommitted | RepeatableRead | Serializable)) -> Ok()
    | SetVarAction("sql_log_bin", _, true) ->
        Error(Err(1228, "Variable 'sql_log_bin' is a SESSION variable and can't be used with SET GLOBAL"))
    | SetVarAction("sql_log_bin", _, false) when session.Tx.IsSome ->
        Error(Err(1694, "Cannot modify @@session.sql_log_bin inside a transaction"))
    | SetVarAction("binlog_format", _, false) when session.Tx.IsSome ->
        Error(Err(1679, "Cannot modify @@session.binlog_format inside a transaction"))
    | SetVarAction(_, _, true) when not (hasSessionGlobalPrivilege session "SUPER") ->
        Error(Err(1227, "Access denied; you need (at least one of) the SUPER privilege(s) for this operation"))
    | SetBoundedIntegerAction(_, _, true, _) when not (hasSessionGlobalPrivilege session "SUPER") ->
        Error(Err(1227, "Access denied; you need (at least one of) the SUPER privilege(s) for this operation"))
    | SetVarAction("protocol_compression_algorithms", Some value, true)
        when Compression.ConnectionPolicy.tryParse value |> Option.isNone ->
        Error(
            Err(
                1231,
                sprintf "Variable 'protocol_compression_algorithms' can't be set to the value of '%s'" value
            )
        )
    | SetVarAction(name, _, isGlobal)
        when readOnlySystemVariables.Contains name
             && (isGlobal || name = "ngram_token_size" || name = "ft_query_expansion_limit"
                 || name = "innodb_ft_cache_size" || name = "innodb_ft_total_cache_size") ->
        Error(Err(1238, sprintf "Variable '%s' is a read only variable" name))
    | SetVarAction("session_track_system_variables", Some value, _)
        when Limits.trackedSystemVariablesExceedLimit value ->
        Error(Err(1231, "Variable 'session_track_system_variables' exceeds its resource limit"))
    | SetVarAction(name, Some value, true) when Limits.isReportableSetting name ->
        Limits.validateSetting name value |> Result.mapError (fun message -> Err(1232, message))
    | SetVarAction(name, _, false) when globalOnlyVariables.Contains name ->
        Error(Err(1229, sprintf "Variable '%s' is a GLOBAL variable and should be set with SET GLOBAL" name))
    | SetVarAction(name, Some value, false) when Limits.isReportableSetting name ->
        Limits.validateSetting name value |> Result.mapError (fun message -> Err(1232, message))
    | _ -> Ok()

let private validateSetActions session actions =
    actions
    |> traverse (validateSetAction session)
    |> Result.bind (fun _ ->
        let globalValue name =
            actions
            |> List.fold
                (fun current action ->
                    match action with
                    | SetVarAction(candidate, value, true) when candidate = name -> value
                    | _ -> current)
                (Session.tryGlobalVariable session.Store name |> Option.flatten)

        let generalEnabled = globalValue "general_log" = Some "1"
        let slowEnabled = globalValue "slow_query_log" = Some "1"
        let fileOutput =
            globalValue "log_output"
            |> Option.exists (fun value ->
                let outputs = value.Split(',') |> Set.ofArray
                outputs.Contains "FILE" && not (outputs.Contains "NONE"))

        if generalEnabled && fileOutput then
            Error(Err(1231, "FILE general logging is unsupported; set log_output to TABLE or NONE"))
        elif slowEnabled && fileOutput then
            Error(Err(1231, "FILE slow query logging is unsupported; set log_output to TABLE or NONE"))
        else
            Ok())

/// Publishes SET effects only after every assignment has been evaluated and validated.
let private applySetActions (session: Session) parsed : Session * QueryResult =
    match parsed with
    | Error result -> session, result
    | Ok(actions, sideEffects) ->
        let actions = List.rev actions

        let userVariables =
            actions
            |> List.fold (fun variables action -> match action with SetUserVarAction(name, value) -> Map.add name (Value.materialize value) variables | _ -> variables) sideEffects

        if userVariables.Count > maxUserVariables then
            session, Err(1105, "Too many user-defined variables")
        else
            match validateSetActions session actions with
            | Error result -> session, result
            | Ok _ ->
                let updated = actions |> List.fold applySetAction session
                let updated = { updated with UserVariables = userVariables }
                let updated =
                    if
                        actions
                        |> List.exists (function
                            | SetTransactionIsolationAction(NextTransactionIsolation, _) -> true
                            | _ -> false)
                    then
                        Session.setTransactionCharacteristics (pendingTransactionCharacteristics updated) updated
                    else
                        updated
                let changedSystemVariables =
                    actions
                    |> List.collect (function
                        | SetNamesAction _ -> connectionVariableNames
                        | SetVarAction(name, _, false) -> [ name ]
                        | SetTransactionIsolationAction(SessionIsolation, _) -> [ "transaction_isolation" ]
                        | _ -> [])

                let changesSession =
                    actions
                    |> List.exists (function
                        | SetVarAction(_, _, true)
                        | SetTransactionIsolationAction(GlobalIsolation, _) -> false
                        | SetVarAction("session_track_state_change", _, false) -> false
                        | _ -> true)

                Session.trackSystemVariableAssignments changesSession changedSystemVariables updated, Affected 0UL

let private executeVariableSet (session: Session) (clauses: SetClause list) =
    let variables = expressionVariables session
    let validateTarget target =
        match target with
        | UserVariableTarget target ->
            match UserVariableRef.validationError target with
            | Some message -> Error(Err(3061, message))
            | None -> Ok()
        | SystemVariableTarget(_, name) ->
            if Session.tryGlobalVariable session.Store name |> Option.isSome then Ok()
            else Error(Err(1193, sprintf "Unknown system variable '%s'" name))

    let evaluate assignment =
        let value =
            match assignment.Expression with
            | Some expression -> evaluateSessionExpression session variables expression
            | None -> Ok(VString "DEFAULT")
        value
        |> Result.bind (fun value ->
            match assignment.Target with
            | UserVariableTarget target -> Ok(SetUserVarAction(target.Name, value))
            | SystemVariableTarget(scope, name) ->
                // Numeric system assignments read a retained integer NULL as zero.
                let value =
                    match value, assignment.Expression with
                    | VNull, Some(UserVariable variable) when numericSystemVariables.Contains name ->
                        match variable.PreparedType with
                        | Some UserVariableType.SignedInteger
                        | Some UserVariableType.UnsignedInteger -> VInt 0L
                        | _ -> value
                    | _ -> value
                systemSetAction session scope name assignment.Expression.IsNone
                    (Ok(value, variables.UserVariables.Value))
                |> Result.map fst)

    let validateClause = function
        | AssignVariable assignment -> validateTarget assignment.Target
        | SetNames(charset, collation) -> namesSetAction charset collation |> Result.map ignore
    let evaluateClause = function
        | AssignVariable assignment -> evaluate assignment
        | SetNames(charset, collation) -> namesSetAction charset collation
    let evaluated =
        clauses
        |> traverse validateClause
        |> Result.bind (fun _ -> clauses |> traverse evaluateClause)
    // Nested := effects occur during evaluation; outer SET assignments wait for success.
    let session = { session with UserVariables = variables.UserVariables.Value }
    let parsed = evaluated |> Result.map (fun actions -> List.rev actions, session.UserVariables)
    applySetActions session parsed

let private executeUserVariableSet session assignments =
    assignments
    |> List.map (fun (target, expression) -> AssignVariable { Target = UserVariableTarget target; Expression = Some expression })
    |> executeVariableSet session

let private parseSetExpressions = Parser.parseSetExpressionsWithOptions
let private tryParseUserVariableSet = Parser.tryParseUserVariableSetWithOptions

/// Retains SET expressions while DEFAULT and assignment targets stay outside evaluation.
let private tryParsePreparedVariableSet options sql =
    let variable target expression =
        Some(AssignVariable { Target = target; Expression = None }, expression)

    let parseClause fragment =
        let names = setNames.Match fragment
        if names.Success then
            let collation = if names.Groups.[2].Success then Some names.Groups.[2].Value else None
            Some(SetNames(names.Groups.[1].Value, collation), None)
        else
            match Parser.parseUserVariableSetAssignment fragment with
            | Ok(target, expression) -> variable (UserVariableTarget target) (Some expression)
            | Error _ ->
                let matched = setVar.Match fragment
                if not matched.Success then None
                else
                    let scope = matched.Groups.[1].Value
                    let name = stripIdentifierQuotes matched.Groups.[2].Value |> _.ToLowerInvariant()
                    let rhs = matched.Groups.[3].Value.Trim()
                    let expression =
                        if rhs.Equals("DEFAULT", StringComparison.OrdinalIgnoreCase) then None
                        elif rhs.Equals("NULL", StringComparison.OrdinalIgnoreCase) then Some "NULL"
                        elif name = "max_points_in_geometry" && rhs.Equals("TRUE", StringComparison.OrdinalIgnoreCase) then Some "1"
                        elif name = "max_points_in_geometry" && rhs.Equals("FALSE", StringComparison.OrdinalIgnoreCase) then Some "0"
                        elif bareSetIdentifier.IsMatch rhs && not (typedSetVariables.Contains name) then
                            Some("'" + rhs + "'")
                        else Some rhs
                    variable (SystemVariableTarget(scope, name)) expression

    splitSetAssignments options sql
    |> Result.toOption
    |> Option.map (fun fragments ->
        let clauses = fragments |> List.map parseClause
        if clauses |> List.exists Option.isNone then Ok None
        else
            let clauses = clauses |> List.choose id
            let expressions = clauses |> List.map (snd >> Option.defaultValue "NULL")
            parseSetExpressions options expressions
            |> Result.map (fun expressions ->
                List.zip clauses expressions
                |> List.map (fun ((clause, source), expression) ->
                    match clause with
                    | AssignVariable assignment ->
                        AssignVariable { assignment with Expression = source |> Option.map (fun _ -> expression) }
                    | SetNames _ -> clause)
                |> Some))
    |> Option.defaultValue (Ok None)

let private handleMixedSet (session: Session) (sql: string) : Session * QueryResult =
    let options = parserOptionsForSession session

    let parsed =
        splitSetAssignments options sql
        |> Result.mapError (fun _ -> syntaxError sql)
        |> Result.bind (fun fragments ->
            fragments
            |> List.fold
                (fun state fragment ->
                    state
                    |> Result.bind (fun (actions, sideEffects) ->
                        parseSetFragment sql session sideEffects fragment
                        |> Result.map (fun (action, nextSideEffects) -> action :: actions, nextSideEffects)))
                (Ok([], session.UserVariables)))

    applySetActions session parsed

let private handleSet session sql =
    Executor.withSynchronousFunctionDatabase session.Database (fun () ->
        match tryParseUserVariableSet (parserOptionsForSession session) sql with
        | Some assignments ->
            emitParseWarnings (Do(assignments |> List.map snd))
            executeUserVariableSet session assignments
        | None -> handleMixedSet session sql)

// Transaction control stays outside the data-statement AST because it changes
// connection state without entering Executor.

let private beginTx =
    let option = @"(?:(?<snapshot>WITH\s+CONSISTENT\s+SNAPSHOT)|READ\s+(?<access>ONLY|WRITE))"
    Regex(@"^(?:BEGIN(?:\s+WORK)?|START\s+TRANSACTION(?:\s+" + option + @"(?:\s*,\s*" + option + @")*)?)$", RegexOptions.IgnoreCase)

let private transactionCompletion =
    Regex(
        @"^
          (?<command>COMMIT|ROLLBACK)
          (?:\s+WORK)?
          (?<chain>\s+AND\s+(?<noChain>NO\s+)?CHAIN)?
          (?<release>\s+(?<noRelease>NO\s+)?RELEASE)?
          $",
        RegexOptions.IgnoreCase ||| RegexOptions.IgnorePatternWhitespace
    )

let private savepointStmt = Regex(@"^SAVEPOINT\s+(\S+)$", RegexOptions.IgnoreCase)
let private rollbackToSavepointStmt = Regex(@"^ROLLBACK(\s+WORK)?\s+TO\s+(?:SAVEPOINT\s+)?(\S+)$", RegexOptions.IgnoreCase)
let private releaseSavepointStmt = Regex(@"^RELEASE\s+SAVEPOINT\s+(\S+)$", RegexOptions.IgnoreCase)

let private setAutocommit =
    Regex(
        @"^SET\s+(?:SESSION\s+|GLOBAL\s+|@@(?:SESSION\.|GLOBAL\.)?)?AUTOCOMMIT\s*=\s*'?(0|1)'?$",
        RegexOptions.IgnoreCase
    )

/// `SET PASSWORD [FOR user] = 'pw'` — probed ahead of the generic `SET `
/// check, which would otherwise treat PASSWORD as a session variable. The
/// optional user part captures everything before `=` (`'bob'@'%'`, `bob`);
/// `runProbe` strips the quoting/host.
let private accountRefOf (userRef: string) =
    let at = userRef.LastIndexOf '@'
    let unquote (value: string) = value.Trim().Trim([| '\''; '`'; '"' |])
    let name = if at < 0 then unquote userRef else unquote userRef[.. at - 1]
    let host = if at < 0 then "%" else unquote userRef[(at + 1) ..]
    Auth.account name host

let private requestedDefinerAccount session = function
    | None -> accountOf session
    | Some(value: string) when Regex.IsMatch(value, @"^CURRENT_USER(?:\(\))?$", RegexOptions.IgnoreCase) -> accountOf session
    | Some(value: string) -> accountRefOf value

let private canUseRequestedDefiner session requested =
    let definer = requestedDefinerAccount session requested

    Auth.sameAccount definer (accountOf session)
    || hasSessionGlobalPrivilege session "SUPER"

let private sqlQuotedStringPattern = @"'(?:''|\\.|[^'])*'"

let private setPasswordRe =
    Regex(
        @"^SET\s+PASSWORD\s*(?:FOR\s+(.+?)\s*)?=\s*("
        + sqlQuotedStringPattern
        + @")(?:\s+REPLACE\s+("
        + sqlQuotedStringPattern
        + @"))?\s*;?$",
        RegexOptions.IgnoreCase ||| RegexOptions.NonBacktracking,
        Limits.regexpMatchTimeout
    )

let private alterCurrentUserPasswordRe =
    Regex(
        @"^ALTER\s+USER\s+(?:USER|CURRENT_USER)\s*\(\s*\)\s+IDENTIFIED\s+BY\s*("
        + sqlQuotedStringPattern
        + @")(?:\s+REPLACE\s+("
        + sqlQuotedStringPattern
        + @"))?\s*;?$",
        RegexOptions.IgnoreCase ||| RegexOptions.NonBacktracking,
        Limits.regexpMatchTimeout
    )

let private passwordCapture parserOptions (matched: Match) (index: int) =
    match Parser.parseExpressionWithOptions parserOptions matched.Groups.[index].Value with
    | Ok(LiteralValue(VString password)) -> Some password
    | _ -> None

let private showGrantsRe =
    Regex(
        @"^SHOW\s+GRANTS(?:\s+FOR\s+(.+?))?(?:\s+USING\s+(.+?))?\s*;?$",
        RegexOptions.IgnoreCase ||| RegexOptions.NonBacktracking,
        Limits.regexpMatchTimeout
    )

/// `FLUSH [LOCAL] PRIVILEGES` — a no-op OK: privilege reads always hit the
/// live mysql.* rows, there's no cache to flush.
let private flushPrivilegesRe = Regex(@"^FLUSH\s+(?:LOCAL\s+)?PRIVILEGES\s*;?$", RegexOptions.IgnoreCase)
let private flushUserResourcesRe = Regex(@"^FLUSH\s+USER_RESOURCES\s*;?$", RegexOptions.IgnoreCase)
let private flushStatusRe = Regex(@"^FLUSH\s+STATUS\s*;?$", RegexOptions.IgnoreCase)

let private applyRoleStatement session =
    function
    | SetRole selection ->
        match Auth.resolveRoleSelection session.Store (accountOf session) selection with
        | Ok roles -> { session with ActiveRoles = roles }, Affected 0UL
        | Error(code, message) -> session, Err(code, message)
    | SetDefaultRole(selection, users) ->
        let ownsEveryTarget =
            users
            |> List.forall (fun (name, host) -> Auth.sameAccount (accountOf session) (Auth.account name host))

        let access =
            if ownsEveryTarget then
                Ok()
            else
                checkSessionAccess session session.Store [ "CREATE USER", Auth.Global ]

        access
        |> Result.bind (fun () -> Auth.setDefaultRoles session.Store selection users)
        |> function
            | Ok() -> session, Affected 0UL
            | Error(code, message) -> session, Err(code, message)
    | _ -> session, Err(1105, "Internal role statement dispatch error")

let private isRoleSessionStatement =
    function
    | SetRole _
    | SetDefaultRole _ -> true
    | _ -> false
let private flushIdentifierPattern = @"(?:`(?:``|[^`])+`|[\p{L}_$][\p{L}\p{N}_$]*)"

let private flushTableNamePattern =
    sprintf @"%s(?:\s*\.\s*%s)?" flushIdentifierPattern flushIdentifierPattern

let private flushTableListPattern =
    sprintf @"%s(?:\s*,\s*%s)*" flushTableNamePattern flushTableNamePattern

let private flushTablesRe =
    Regex(
        sprintf
            @"^FLUSH\s+(?:(?:NO_WRITE_TO_BINLOG|LOCAL)\s+)?TABLES(?:\s+WITH\s+READ\s+LOCK|\s+%s(?:\s+(?:WITH\s+READ\s+LOCK|FOR\s+EXPORT))?)?\s*;?$"
            flushTableListPattern,
        RegexOptions.IgnoreCase
    )

let private flushTableLocksRe =
    Regex(@"\s+(?:WITH\s+READ\s+LOCK|FOR\s+EXPORT)\s*;?$", RegexOptions.IgnoreCase)

let private globalFlushReadLockRe =
    Regex(
        @"^FLUSH\s+(?:(?:NO_WRITE_TO_BINLOG|LOCAL)\s+)?TABLES\s+WITH\s+READ\s+LOCK\s*;?$",
        RegexOptions.IgnoreCase
    )

let private flushOptimizerCostsRe = Regex(@"^FLUSH\s+OPTIMIZER_COSTS\s*;?$", RegexOptions.IgnoreCase)
let private flushLogsRe =
    Regex(@"^FLUSH\s+(?:(?:BINARY|ENGINE|ERROR|GENERAL|RELAY|SLOW)\s+)?LOGS\s*;?$", RegexOptions.IgnoreCase)
let private lockTablesRe = Regex(@"^LOCK\s+TABLES(?:\s|$)", RegexOptions.IgnoreCase)
let private unlockTablesRe = Regex(@"^UNLOCK\s+TABLES?\s*$", RegexOptions.IgnoreCase)

let private setTransactionIsolation =
    Regex(
        @"^SET\s+(?:(SESSION|GLOBAL)\s+)?TRANSACTION\s+ISOLATION\s+LEVEL\s+(REPEATABLE\s+READ|READ\s+COMMITTED|READ\s+UNCOMMITTED|SERIALIZABLE)$",
        RegexOptions.IgnoreCase
    )

let private setTransactionAccess =
    Regex(@"^SET\s+(SESSION\s+)?TRANSACTION\s+READ\s+(ONLY|WRITE)$", RegexOptions.IgnoreCase)

let private setCharacterSet = Regex(@"^SET\s+CHARACTER\s+SET\s+'?(\w+)'?$", RegexOptions.IgnoreCase)
let private setDefaultRoleStatement = Regex(@"^SET\s+DEFAULT\s+ROLE(?:\s|$)", RegexOptions.IgnoreCase)
let private setRoleStatement = Regex(@"^SET\s+ROLE(?:\s|$)", RegexOptions.IgnoreCase)

let private xaTransactions =
    ConditionalWeakTable<ConcurrentDictionary<string, Database ref>, ConcurrentDictionary<Xa.Xid, int>>()

let private xaEntries (store: Store) =
    xaTransactions.GetValue(store.Databases, fun _ -> ConcurrentDictionary<Xa.Xid, int>())

let private removeXaAssociation (session: Session) xid =
    let entries = xaEntries session.Store

    lock entries (fun () ->
        match entries.TryGetValue xid with
        | true, owner when owner = session.ConnectionId -> entries.TryRemove xid |> ignore
        | _ -> ())

let private removeTransactionView (session: Session) =
    TransactionRegistry.remove session.Store session.ConnectionId

let private enabledSessionFlag name (session: Session) =
    sessionValue session name |> Option.forall ((<>) "0")

let private transactionCatalogChanges (baseCatalog: Catalog) (catalog: Catalog) =
    let mutable databases = Set.empty
    let mutable tables = Set.empty
    let mutable tableBudget = Limits.maxReadUncommittedTables + 1
    let databaseNames = Seq.append (Map.keys baseCatalog) (Map.keys catalog) |> Seq.distinct
    use databaseEnumerator = databaseNames.GetEnumerator()

    while tableBudget > 0 && databaseEnumerator.MoveNext() do
        let databaseName = databaseEnumerator.Current
        let before = Map.tryFind databaseName baseCatalog
        let after = Map.tryFind databaseName catalog

        if before.IsSome <> after.IsSome then
            databases <- Set.add databaseName databases

        let beforeTables = before |> Option.defaultValue Map.empty
        let afterTables = after |> Option.defaultValue Map.empty
        let tableNames = Seq.append (Map.keys beforeTables) (Map.keys afterTables) |> Seq.distinct
        use tableEnumerator = tableNames.GetEnumerator()

        while tableBudget > 0 && tableEnumerator.MoveNext() do
            let tableName = tableEnumerator.Current

            match Map.tryFind tableName beforeTables, Map.tryFind tableName afterTables with
            | Some left, Some right when obj.ReferenceEquals(left, right) -> ()
            | None, None -> ()
            | _ ->
                databases <- Set.add databaseName databases
                tables <- Set.add (databaseName, tableName) tables
                tableBudget <- tableBudget - 1

    databases, tables

let private syncTransactionView (session: Session) =
    match session.Tx with
    | Some transaction when transaction.Seeded ->
        let rowsModified = Storage.transactionRollbackWork transaction.Snapshot |> max 0L |> uint64
        let catalog, changedDatabases, changedTables =
            // Transactional DML records rollback work with every row event.
            // With none, there is no dirty row state for READ UNCOMMITTED to
            // project, so rebuilding and comparing the private catalog would
            // only rediscover the unchanged base on every read-only statement.
            if rowsModified = 0UL then
                transaction.BaseCatalog, Set.empty, Set.empty
            else
                let catalog = transaction.Snapshot.Catalog
                let changedDatabases, changedTables = transactionCatalogChanges transaction.BaseCatalog catalog
                catalog, changedDatabases, changedTables

        match Storage.transactionId transaction.Snapshot with
        | Some transactionId ->
            TransactionRegistry.publish
                session.Store
                session.ConnectionId
                { BaseCatalog = transaction.BaseCatalog
                  Catalog = catalog
                  ChangedDatabases = changedDatabases
                  ChangedTables = changedTables
                  Metadata =
                    { Id = transactionId
                      Started = DateTime.Now
                      Isolation = transactionIsolationName transaction.Isolation
                      ReadOnly = transaction.ReadOnly
                      UniqueChecks = enabledSessionFlag "unique_checks" session
                      ForeignKeyChecks = enabledSessionFlag "foreign_key_checks" session
                      RowsModified = rowsModified
                      LockStructs = Storage.transactionLockStructCount transaction.Snapshot } }
        | None -> removeTransactionView session
    | _ -> removeTransactionView session

    session

let private readUncommittedBase (session: Session) =
    let _, initial = Storage.beginTransactionSnapshotWithBase session.Store
    let mutable snapshot = initial
    let mutable viewCount = 0
    let mutable rowCount = 0UL
    let mutable databaseCount = 0
    let mutable tableCount = 0

    let projectedCatalog (view: TransactionRegistry.Entry) (catalog: Catalog) =
        view.ChangedDatabases
        |> Seq.choose (fun databaseName ->
            Map.tryFind databaseName catalog
            |> Option.map (fun database ->
                let projected =
                    if Map.containsKey databaseName view.BaseCatalog <> Map.containsKey databaseName view.Catalog then
                        database
                    else
                        view.ChangedTables
                        |> Seq.choose (fun (owner, tableName) ->
                            if owner = databaseName then
                                Map.tryFind tableName database |> Option.map (fun table -> tableName, table)
                            else
                                None)
                        |> Map.ofSeq

                databaseName, projected))
        |> Map.ofSeq

    TransactionRegistry.others session.Store session.ConnectionId
    |> List.iter (fun view ->
        Limits.checkQueryInterruption Storage.queryCancellation.Value
        let changedTables = view.ChangedTables.Count

        if not view.ChangedDatabases.IsEmpty then
            viewCount <- viewCount + 1
            databaseCount <- databaseCount + view.ChangedDatabases.Count
            tableCount <- tableCount + changedTables

            if
                viewCount > Limits.maxReadUncommittedViews
                || databaseCount > Limits.maxReadUncommittedDatabases
                || tableCount > Limits.maxReadUncommittedTables
                || view.Metadata.RowsModified > Limits.maxReadUncommittedRows - rowCount
            then
                raise (Functions.SqlError(1235, "This version of MySQL doesn't yet support READ UNCOMMITTED views beyond its resource limits"))

            rowCount <- rowCount + view.Metadata.RowsModified

        if not view.ChangedDatabases.IsEmpty then
            let candidate = Storage.beginTransactionSnapshotFromCatalog session.Store snapshot.Catalog
            let baseCatalog = projectedCatalog view view.BaseCatalog
            let batchCatalog = projectedCatalog view view.Catalog

            try
                Storage.mergeCatalogInto candidate baseCatalog batchCatalog
                snapshot <- candidate
            with :? Storage.LockWaitTimeout ->
                ())

    snapshot.Catalog, snapshot

let private rebaseReadUncommittedSnapshot (session: Session) (tx: Transaction) =
    let baseCatalog, transactionSnapshot = readUncommittedBase session

    rebaseTransactionOnto tx baseCatalog transactionSnapshot

/// Publishes a supplied transaction so local COMMIT and detached XA completion
/// share one merge, durability, and lock-release path.
let private publishTransaction (publishFlat: bool) validateSerializable (session: Session) (tx: Transaction) =
    if not tx.Seeded then
        Storage.releaseTransactionLocks tx.Snapshot
    else
        let timeout = lockWaitTimeout session

        match tx.Isolation with
        | Serializable when validateSerializable && not (SerializableReads.covered tx) ->
            Storage.commitSerializableCatalogIntoWithTimeout timeout publishFlat session.Store tx.BaseCatalog tx.Snapshot
        | _ -> Storage.commitCatalogIntoWithTimeout timeout publishFlat session.Store tx.BaseCatalog tx.Snapshot

        Storage.releaseTransactionLocks tx.Snapshot

let private endLocalTransaction (session: Session) =
    Session.endTransactionTracking { session with Tx = None; Cursors = Map.empty }

let private withCommitAccess (session: Session) publish =
    TableLocks.withCommitAccess (metadataLockWaitTimeout session) session.Store session.ConnectionId publish

let private requiresCommitLock (tx: Transaction) =
    tx.Snapshot.TransactionLocks |> Option.exists _.HasPermanentWrite

/// Commits the open transaction by publishing its private catalog. Ordinary
/// isolation levels merge disjoint row changes. SERIALIZABLE validates the
/// snapshot when any read lacks retained locks. COMMIT outside a transaction
/// succeeds without publishing changes.
let private commitSessionWithValidation (publishFlat: bool) validateSerializable (session: Session) : Session =
    match session.Tx with
    | Some tx ->
        publishTransaction publishFlat validateSerializable session tx
        TableLocks.releaseTransactionAccess session.Store session.ConnectionId
        removeTransactionView session
        endLocalTransaction session
    | None -> { session with Cursors = Map.empty }

// Autocommit publishes inside the statement's existing write access. An
// explicit or implicit transaction boundary must reacquire commit access.
let private commitSession (session: Session) =
    let commit () = commitSessionWithValidation false true session
    match session.Tx with
    | Some tx when requiresCommitLock tx ->
        match withCommitAccess session commit with
        | Ok ended -> ended
        | Error(code, message) -> raise (Functions.SqlError(code, message))
    | _ -> commit ()

let private restoreTemporaryRows (before: Catalog) (checkpoint: Catalog) (current: Catalog) =
    before
    |> Map.fold (fun catalog database tables ->
        tables
        |> Map.fold (fun catalog name original ->
            let key = database, name
            match CatalogOverlay.tryTable current key with
            | Some table when table.SchemaRevision = original.SchemaRevision ->
                let restored =
                    CatalogOverlay.tryTable checkpoint key
                    |> Option.filter (fun saved -> saved.SchemaRevision = table.SchemaRevision)
                    |> Option.defaultValue original
                CatalogOverlay.setTable catalog database name (Some { restored with NextAutoId = max restored.NextAutoId table.NextAutoId })
            | _ -> catalog) catalog) current

let private discardTransaction beforeRelease (session: Session) =
    session.Tx
    |> Option.bind _.Xa
    |> Option.iter (fst >> removeXaAssociation session)

    session.Tx |> Option.iter (fun tx ->
        beforeRelease tx
        Storage.releaseTransactionLocks tx.Snapshot)

    TableLocks.releaseTransactionAccess session.Store session.ConnectionId
    removeTransactionView session

    match session.Tx with
    | Some tx ->
        let temporaryCatalog = restoreTemporaryRows tx.TemporaryRowsBefore Map.empty session.TemporaryCatalog
        endLocalTransaction { session with TemporaryCatalog = temporaryCatalog }
    | None -> session

/// Explicit rollback retains AUTO_INCREMENT allocations after discarding rows.
let private rollbackSession (session: Session) =
    let preserveAllocations (tx: Transaction) =
        if tx.Seeded then
            Storage.bumpAutoIncrementsIntoChanged session.Store tx.BaseCatalog tx.Snapshot.Catalog
    let ended = discardTransaction preserveAllocations session
    { ended with Cursors = Map.empty }

// Error recovery releases the transaction without starting another publication.
let internal abortTransaction session = discardTransaction ignore session

/// Starts a new transaction with a provisional snapshot. The real snapshot
/// is rebound at the first database statement, matching InnoDB's default
/// deferred consistent-snapshot timing. MySQL implicitly commits an already-open
/// transaction before starting another one, so this does too.
let private configuredReadOnly (session: Session) =
    session.PendingTransactionReadOnly
    |> Option.defaultWith (fun () -> sessionValue session "transaction_read_only" = Some "1")

let private configuredIsolation (session: Session) =
    session.PendingTransactionIsolation
    |> Option.defaultWith (fun () ->
        match sessionValue session "transaction_isolation" with
        | Some value ->
            match transactionIsolationOf value with
            | Ok isolation -> isolation
            | Error _ -> RepeatableRead
        | None -> RepeatableRead)

let private beginTransaction kind characteristics (readOnly: bool) (session: Session) : Session =
    let session = commitSession session
    let isolation = configuredIsolation session
    let snapshot = Storage.beginTransactionContext session.Store
    if isolation = Serializable then SerializableReads.record snapshot

    Session.beginTransactionTracking
        kind
        characteristics
        { session with
            PendingTransactionReadOnly = None
            PendingTransactionIsolation = None
            Tx =
                Some
                    { Snapshot = snapshot
                      BaseCatalog = Map.empty
                      Isolation = isolation
                      ReadOnly = readOnly
                      Seeded = false
                      EngineAccess = UnusedEngine
                      TemporaryRowsBefore = Map.empty
                      Savepoints = Map.empty
                      NextSavepointSeq = 0
                      Xa = None } }

let private xaRmFail state =
    Err(1399, sprintf "XAER_RMFAIL: The command cannot be executed when global transaction is in the  %s state" state)

let private xaUnknown = Err(1397, "XAER_NOTA: Unknown XID")

let private xaStateName = function
    | Active -> "ACTIVE"
    | Idle -> "IDLE"

let private xaAssociation (session: Session) =
    session.Tx |> Option.bind _.Xa

let private startXa xid session =
    match session.Tx with
    | Some tx ->
        match tx.Xa with
        | Some(_, state) -> session, xaRmFail (xaStateName state)
        | None -> session, Err(1400, "XAER_OUTSIDE: Some work is done outside global transaction")
    | None when TableLocks.holdsExplicit session.Store session.ConnectionId ->
        session, Err(1400, "XAER_OUTSIDE: Some work is done outside global transaction")
    | None ->
        let entries = xaEntries session.Store

        lock entries (fun () ->
            let duplicate =
                entries.Keys |> Seq.exists (Xa.sameBranch xid)
                || Storage.preparedXas session.Store
                   |> List.exists (fst >> Xa.sameBranch xid)

            if duplicate then
                session, Err(1440, "XAER_DUPID: The XID already exists")
            else
                entries.[xid] <- session.ConnectionId
                let started =
                    beginTransaction ExplicitTrackedTransaction "" false session

                match started.Tx with
                | Some transaction ->
                    { started with Tx = Some { transaction with Xa = Some(xid, Active) } }, Affected 0UL
                | None -> session, xaRmFail "NON-EXISTING")

let private endXa xid session =
    match xaAssociation session with
    | Some(current, Active) when current = xid ->
        { session with Tx = session.Tx |> Option.map (fun tx -> { tx with Xa = Some(xid, Idle) }) }, Affected 0UL
    | Some(_, Active) -> session, xaUnknown
    | Some(_, state) -> session, xaRmFail (xaStateName state)
    | None -> session, xaRmFail "NON-EXISTING"

type private XaTimeout =
    | RollbackBranch
    | KeepIdle
    | KeepPrepared

let private withXaCommitAccess session onTimeout publish =
    match withCommitAccess session publish with
    | Ok result -> result
    | Error(code, message) ->
        let next, detail, reason =
            match onTimeout with
            | RollbackBranch -> rollbackSession session, 1402, "XA_RBROLLBACK: Transaction branch was rolled back"
            | KeepIdle -> session, 1401, "XAER_RMERR: Fatal error occurred in the transaction branch - check your data for consistency"
            | KeepPrepared -> session, 3197, "The resource manager is not able to commit the transaction branch at this time. Please retry later."
        Diagnostics.afterError (fun () -> Diagnostics.error detail reason)
        next, Err(code, message)

let private prepareXa xid session =
    match session.Tx, xaAssociation session with
    | _, Some(_, Active) -> session, xaRmFail "ACTIVE"
    | Some transaction, Some(current, Idle) when current = xid ->
        let validateWholeSnapshot = transaction.Isolation = Serializable
        let baseCatalog, snapshot =
            if transaction.Seeded then
                transaction.BaseCatalog, transaction.Snapshot
            else
                let catalog, snapshot = Storage.beginTransactionSnapshotWithBase session.Store
                catalog, Storage.carryTransactionLocks transaction.Snapshot snapshot

        withXaCommitAccess session RollbackBranch (fun () ->
            // Completion from another connection must see the metadata handoff.
            let prepared =
                lock session.Store.PreparedXas (fun () ->
                    if Storage.prepareXa session.Store xid validateWholeSnapshot baseCatalog snapshot then
                        TableLocks.detachTransactionAccess session.Store session.ConnectionId xid
                        true
                    else false)

            if prepared then
                removeXaAssociation session xid
                removeTransactionView session
                endLocalTransaction session, Affected 0UL
            else
                session, Err(1440, "XAER_DUPID: The XID already exists"))
    | _, Some(_, Idle) -> session, xaUnknown
    | _ -> session, xaRmFail "NON-EXISTING"

let private completePreparedXa commit xid session =
    let branches = session.Store.PreparedXas
    let complete () =
        if commit then
            if Storage.commitPreparedXaWithTimeout (lockWaitTimeout session) session.Store xid then
                TableLocks.releasePreparedAccess session.Store xid
                session, Affected 0UL
            else session, xaUnknown
        else
            match Storage.rollbackPreparedXa session.Store xid with
            | Some prepared ->
                try
                    Storage.bumpAutoIncrementsIntoChanged session.Store prepared.BaseCatalog prepared.Catalog
                finally
                    TableLocks.releasePreparedAccess session.Store xid
                session, Affected 0UL
            | None -> session, xaUnknown

    match session.Tx, branches.TryGetValue xid with
    | Some _, _ -> session, xaRmFail "NON-EXISTING"
    | None, (false, _) -> session, xaUnknown
    | None, (true, branch) ->
        // Do not hold the XA registry while waiting. A concurrent completion
        // can retire the branch and reuse its XID before the lock is granted.
        withXaCommitAccess session KeepPrepared (fun () ->
            lock branches (fun () ->
                match branches.TryGetValue xid with
                | true, current when obj.ReferenceEquals(branch, current) -> complete ()
                | _ -> session, xaUnknown))

let private commitXa xid onePhase session =
    match session.Tx, xaAssociation session with
    | Some transaction, Some(current, Idle) when current = xid && onePhase ->
        let commit () =
            let ended = commitSessionWithValidation false true session
            removeXaAssociation session xid
            ended, Affected 0UL
        if requiresCommitLock transaction then withXaCommitAccess session RollbackBranch commit
        else commit ()
    | _, Some(_, state) -> session, xaRmFail (xaStateName state)
    | _ -> completePreparedXa true xid session

let private rollbackXa xid session =
    match xaAssociation session with
    | Some(current, Idle) when current = xid ->
        withXaCommitAccess session KeepIdle (fun () -> rollbackSession session, Affected 0UL)
    | Some(_, state) -> session, xaRmFail (xaStateName state)
    | _ -> completePreparedXa false xid session

let private recoverXa convertXid session =
    if not (hasSessionGlobalPrivilege session "XA_RECOVER_ADMIN") then
        session, Err(1227, "Access denied; you need (at least one of) the XA_RECOVER_ADMIN privilege(s) for this operation")
    else
        let rows =
            Storage.preparedXas session.Store
            |> Seq.map (fun (xid, _) ->
                let bytes = Xa.data xid
                let data =
                    if convertXid then
                        "0x" + Convert.ToHexString bytes
                    else
                        Text.Encoding.Latin1.GetString bytes

                data,
                [ Some(string xid.FormatId)
                  Some(string xid.GlobalId.Length)
                  Some(string xid.BranchQualifier.Length)
                  Some data ])
            |> Seq.sortBy fst
            |> Seq.map snd
            |> List.ofSeq

        let columns = [ "formatID"; "gtrid_length"; "bqual_length"; "data" ]

        if convertXid then
            session, ResultSet(columns, rows)
        else
            session, ResultSetWithRawColumns(columns, rows, Set.singleton 3)

let private runXa (parserOptions: Parser.ParserOptions) (session: Session) sql =
    let charset =
        session.Variables
        |> Map.tryFind "character_set_client"
        |> Option.flatten
        |> Option.defaultValue "utf8mb4"

    match Xa.parse parserOptions.NoBackslashEscapes charset sql with
    | Error detail -> session, parserError sql detail
    | Ok command ->
        let statusCommand =
            match command with
            | Xa.Start _ -> InformationSchema.StatusCommand.xaStart
            | Xa.End _ -> InformationSchema.StatusCommand.xaEnd
            | Xa.Prepare _ -> InformationSchema.StatusCommand.xaPrepare
            | Xa.Commit _ -> InformationSchema.StatusCommand.xaCommit
            | Xa.Rollback _ -> InformationSchema.StatusCommand.xaRollback
            | Xa.Recover _ -> InformationSchema.StatusCommand.xaRecover

        InformationSchema.recordCommand session.StatusCounters statusCommand

        let executed, result =
            match command with
            | Xa.Start(_, true)
            | Xa.End(_, true) -> session, Err(1398, "XAER_INVAL: Invalid arguments (or unsupported command)")
            | Xa.Start(xid, false) -> startXa xid session
            | Xa.End(xid, false) -> endXa xid session
            | Xa.Prepare xid -> prepareXa xid session
            | Xa.Commit(xid, onePhase) -> commitXa xid onePhase session
            | Xa.Rollback xid -> rollbackXa xid session
            | Xa.Recover convertXid -> recoverXa convertXid session

        let metadata =
            match command, result with
            | Xa.Recover _, ResultSet _ ->
                let number =
                    { Value.columnMetadata TypeLongLong with
                        ColumnLength = 12u
                        Flags = NotNullFlag ||| BinaryFlag ||| NumFlag
                        CollationId = Some Collation.binaryId }

                let data =
                    { Value.columnMetadata TypeVarString with
                        ColumnLength = 1032u
                        Flags = NotNullFlag
                        Decimals = 31uy
                        CollationId =
                            Collation.idAndSortlen
                            |> Map.tryFind "utf8mb4_0900_ai_ci"
                            |> Option.map (fst >> uint16) }

                [ number; number; number; data ]
            | _ -> []

        { executed with LastResultColumnMetadata = completeResultMetadata executed result metadata }, result

/// Seeds fixed snapshots and refreshes statement-scoped isolation views.
let startTransactionStatement (session: Session) : Session =
    // Restore coverage only after a successful statement with proven locks.
    session.Tx |> Option.iter SerializableReads.invalidate
    match session.Tx with
    | Some tx when not tx.Seeded && tx.Isolation = ReadUncommitted ->
        let baseCatalog, transactionSnapshot = readUncommittedBase session
        let snapshot = transactionSnapshot |> Storage.carryTransactionLocks tx.Snapshot
        let savepoints =
            tx.Savepoints
            |> Map.map (fun _ savepoint ->
                { savepoint with
                    Seeded = true
                    BaseCatalog = baseCatalog
                    Catalog = baseCatalog })

        { session with
            Tx =
                Some
                    { tx with
                        Snapshot = snapshot
                        BaseCatalog = baseCatalog
                        Seeded = true
                        Savepoints = savepoints } }
    | Some tx when not tx.Seeded ->
        let baseCatalog, transactionSnapshot = Storage.beginTransactionSnapshotWithBase session.Store
        let snapshot =
            transactionSnapshot
            |> Storage.carryTransactionLocks tx.Snapshot

        let savepoints =
            tx.Savepoints
            |> Map.map (fun _ savepoint ->
                { savepoint with
                    Seeded = true
                    BaseCatalog = baseCatalog
                    Catalog = baseCatalog })

        { session with
            Tx =
                Some
                    { tx with
                        Snapshot = snapshot
                        BaseCatalog = baseCatalog
                        Seeded = true
                        Savepoints = savepoints } }
    | Some tx when tx.Isolation = ReadCommitted || tx.Isolation = ReadUncommitted ->
        let baseCatalog, snapshot =
            if tx.Isolation = ReadUncommitted then
                rebaseReadUncommittedSnapshot session tx
            else
                rebaseTransactionSnapshot session tx

        { session with
            Tx =
                Some
                    { tx with
                        Snapshot = snapshot
                        BaseCatalog = baseCatalog
                        Seeded = true } }
    | Some _ -> session
    | None -> session

let private safeUpdatesEnabled session =
    match sessionValue session "sql_safe_updates" with
    | Some("1" | "ON") -> true
    | _ -> false

let private prepareTransactionWrite (temporaryCatalog: Catalog option) (statement: Statement) (session: Session) =
    let dbName = session.Database |> Option.defaultValue defaultDatabase
    let registry = registryFor session
    match session.Tx with
    | None -> session, false
    | Some transaction when temporaryCatalog.IsNone
                            && (Executor.skipsViewWriteLocks transaction.Snapshot registry dbName statement
                                || Executor.viewUpdateOpensUnavailableDefinition transaction.Snapshot registry dbName statement) -> session, false
    | Some transaction ->
        let timeout = lockWaitTimeout session
        let claimReadPartners = temporaryCatalog.IsNone
        // Functions share the invoking statement's private view and publication boundary.
        let canRefresh = not (insideFunctionOrTrigger session)
        let plainJoined = claimReadPartners && canRefresh && Executor.hasPlainJoinPartner transaction.Snapshot dbName statement
        let lowerJoined =
            match transaction.Isolation, statement with
            | (ReadUncommitted | ReadCommitted), _ when plainJoined -> true
            | (ReadUncommitted | ReadCommitted), Update update when claimReadPartners && canRefresh && not update.Joins.IsEmpty ->
                FromItem.joinedLeaves (FromTable update.From) update.Joins
                |> List.exists (function
                    | FromTable source -> Executor.viewExists transaction.Snapshot (source.Database |> Option.defaultValue dbName) source.Table
                    | _ -> false)
            | _ -> false

        let refreshCommitted (transaction: Transaction) =
            let baseCatalog, snapshot = rebaseTransactionSnapshot session transaction
            { transaction with Snapshot = snapshot; BaseCatalog = baseCatalog; Seeded = true }

        let readSnapshot (transaction: Transaction) =
            if (lowerJoined && transaction.Isolation = ReadUncommitted)
               || (plainJoined && (transaction.Isolation = RepeatableRead || transaction.Isolation = Serializable)) then
                refreshCommitted transaction
            else transaction

        let refresh (transaction: Transaction) =
            if transaction.Isolation = ReadUncommitted then
                let baseCatalog, snapshot = rebaseReadUncommittedSnapshot session transaction
                { transaction with Snapshot = snapshot; BaseCatalog = baseCatalog; Seeded = true }
            else refreshCommitted transaction

        let protectGaps = protectsReadGaps transaction.Isolation
        let scanWithRefresh initial scan =
            let mutable current = initial
            let refreshScan () =
                current <- refreshCommitted current
                current.Snapshot
            scan refreshScan
            current

        let scanned, transaction =
            if canRefresh then
                match Executor.singleWriteAccess protectGaps transaction.Snapshot registry dbName statement with
                | Some(Executor.UnindexedWriteScan(database, table))
                    when temporaryCatalog |> Option.forall (fun catalog ->
                        (CatalogOverlay.tryTable catalog (database, table.OriginalName)).IsNone) ->
                    let lockScan refreshScan =
                        if (Storage.primaryKeyColumns table).IsEmpty then
                            Storage.lockKeylessWriteScan timeout transaction.Snapshot database table.OriginalName protectGaps refreshScan |> ignore
                        else
                            Storage.lockUnindexedPrimaryWrite timeout session.Store refreshScan database table protectGaps |> ignore
                    true, scanWithRefresh transaction lockScan
                | _ -> false, transaction
            else false, transaction

        let pendingConnection =
            match transaction.Isolation with
            | RepeatableRead | Serializable when canRefresh -> Some session.ConnectionId
            | _ when lowerJoined -> Some session.ConnectionId
            | _ -> None

        let readClaims pending (transaction: Transaction) =
            if not claimReadPartners then []
            elif plainJoined then
                if safeUpdatesEnabled session && (Executor.validateSafeMutation transaction.Snapshot registry dbName statement |> Result.isError) then []
                else Executor.plainJoinReadClaims pending transaction.Snapshot registry dbName statement |> Option.defaultValue []
            else
                match transaction.Isolation with
                | (ReadUncommitted | ReadCommitted) when lowerJoined ->
                    Executor.transactionWriteReadClaims Executor.WriteReadScope.JoinedRanges pending transaction.Snapshot registry dbName statement
                // Standalone joined-view updates use a nonlocking partner read.
                | ReadUncommitted | ReadCommitted -> []
                | RepeatableRead | Serializable ->
                    Executor.transactionWriteReadClaims Executor.WriteReadScope.LockingPartners pending transaction.Snapshot registry dbName statement

        let tableAt (database: string) table (tx: Transaction) =
            match tx.Snapshot.Databases.TryGetValue (database.ToLowerInvariant()) with
            | true, tables -> Map.tryFind (normalizeTableName table) tables.Value
            | false, _ -> None

        let lockPublishedWriteRows (snapshot: Store) database table (target: WriteLockTargets) =
            // An exact key can now name a row absent from the old write view.
            match Storage.rowsAtClaimedUniqueKeys session.Store database table target.Keys with
            | [] -> ()
            | rows ->
                let held = Set.ofList target.RowIds
                let unclaimed = rows |> List.filter (fun row -> not (Set.contains row held))
                if not unclaimed.IsEmpty then
                    Storage.acquireTransactionWriteTargets timeout snapshot database table unclaimed []

        let resolveDrivingReads waitForPending (transaction: Transaction) claims =
            let resolveClaim = function
            | (_, _, claim: Executor.WriteReadDependencies) as entry when claim.DrivingPoints.IsEmpty -> entry
            | database, table, claim ->
                let resolve (driver: Executor.DrivingWritePoint) =
                    match tableAt driver.DriverDatabase driver.DriverTable transaction, tableAt database table transaction with
                    | Some source, Some gate ->
                        match Storage.rowsAtClaimedUniqueKeys transaction.Snapshot driver.DriverDatabase driver.DriverTable driver.DriverTarget.Keys with
                        | [ id ] ->
                            source.RowsArray.TryFind id
                            |> Option.bind (fun row ->
                                let values = [ row[driver.DriverColumnIndex] ]
                                Storage.tryPrimaryWriteLockTargets transaction.Snapshot gate values
                                |> Option.map (fun target -> values, target))
                        | _ -> None
                    | _ -> None

                let resolved = List.choose resolve claim.DrivingPoints
                let rows = resolved |> List.collect (snd >> _.RowIds)
                let keys =
                    if waitForPending then
                        resolved |> List.collect (fun (_, target) -> if target.RowIds.IsEmpty then target.Keys else [])
                    else []
                let probes: Executor.PrimaryWriteReadProbe list =
                    // A miss in the driving lookup does not take a gap. A
                    // row found by that lookup may disappear while waiting.
                    resolved |> List.map (fun (values, target) -> { Values = values; ProtectGap = not target.RowIds.IsEmpty })
                database, table,
                { claim with
                    RetainedRows = claim.RetainedRows @ rows
                    WaitKeys = claim.WaitKeys @ keys
                    PrimaryProbes = claim.PrimaryProbes @ probes }
            List.map resolveClaim claims

        let initialReadSnapshot = readSnapshot transaction
        let plannedReads = readClaims pendingConnection initialReadSnapshot
        let viewScans reads =
            reads |> List.collect (fun (database, table, claims: WriteReadDependencies) ->
                claims.ViewScans |> List.map (fun (strength, scan) -> database, table, strength, scan))
        let scans = if canRefresh then viewScans plannedReads else []
        let mutable lockedScans = []
        let initialReadSnapshot, plannedReads =
            if scans.IsEmpty then initialReadSnapshot, plannedReads
            else
                let lockScan (current: Transaction) ((database, name, strength, scan) as access) =
                    match scan with
                    | VisibleDriverRows rows ->
                        Storage.acquireTransactionReadTargets timeout current.Snapshot database name strength WaitForLocks rows |> ignore
                        refreshCommitted current
                    | DriverPrefix prefix | PartnerPrefix prefix ->
                        match tableAt database name current with
                        | Some table ->
                            scanWithRefresh current (fun refreshScan ->
                                match prefix with
                                | PrimaryPrefix values ->
                                    Storage.lockJoinedPrimaryPrefix timeout session.Store refreshScan strength database table protectGaps values
                                    |> ignore
                                | SecondaryPrefix(index, values) ->
                                    let acquired =
                                        Storage.lockJoinedSecondaryPrefix timeout current.Snapshot session.Store refreshScan
                                            strength database name protectGaps index values
                                    if acquired && transaction.Isolation = Serializable then
                                        lockedScans <- access :: lockedScans)
                        | None -> current

                let lockAndReplan current scans =
                    let locked = List.fold lockScan current scans
                    locked, readClaims pendingConnection locked

                let isPartner = function _, _, _, PartnerPrefix _ -> true | _ -> false
                let partners, drivers = List.partition isPartner scans
                if drivers.IsEmpty then lockAndReplan initialReadSnapshot partners
                else
                    // READ COMMITTED visits the partners of visible rows first.
                    // A locking driver scan can change the keys before any partner lookup.
                    let visited = if protectGaps then [] else partners
                    let locked, reads = lockAndReplan initialReadSnapshot (visited @ drivers)
                    match viewScans reads |> List.filter isPartner |> List.except visited with
                    | [] -> locked, reads
                    | remaining -> lockAndReplan locked remaining
        let drivingPoints = plannedReads |> List.collect (fun (_, _, claim) -> claim.DrivingPoints) |> List.distinct
        let initialReadSnapshot, plannedReads =
            if drivingPoints.IsEmpty then initialReadSnapshot, plannedReads
            else
                let releases =
                    drivingPoints |> List.collect (fun driver ->
                        driver.DriverTarget.Keys |> List.choose (Storage.prepareUniqueProbeRelease initialReadSnapshot.Snapshot driver.DriverDatabase driver.DriverTable))
                // The update owns the driver before reading its stored key.
                // A collation-equivalent replacement can change the binary probe.
                for driver in drivingPoints do
                    let target = driver.DriverTarget
                    Storage.acquireTransactionWriteSearchTargets timeout initialReadSnapshot.Snapshot driver.DriverDatabase driver.DriverTable target.RowIds target.Keys
                    lockPublishedWriteRows initialReadSnapshot.Snapshot driver.DriverDatabase driver.DriverTable target
                let refreshed = refreshCommitted initialReadSnapshot
                if protectGaps then
                    for driver in drivingPoints do
                        for key in driver.DriverTarget.Keys do
                            Storage.protectMissingPrimaryWriteKey timeout session.Store refreshed.Snapshot driver.DriverDatabase driver.DriverTable key
                releases |> List.iter (fun release -> release refreshed.Snapshot)
                refreshed, readClaims pendingConnection refreshed

        let readTargets = resolveDrivingReads pendingConnection.IsSome initialReadSnapshot plannedReads
        let acquireScanOffset timeout (transaction: Transaction) database table (scan: Executor.MaterializedWriteRead option) =
            match scan with
            | Some { Offset = (_ :: _) as rows } ->
                Storage.acquireContendedReadTargets timeout transaction.Snapshot database table rows |> List.isEmpty |> not
            | _ -> false

        let pendingReads =
            readTargets |> List.filter (fun (_, _, claims) ->
                not (claims.WaitKeys.IsEmpty && claims.WaitRows.IsEmpty)
                || (claims.Materialized |> Option.exists (fun scan -> not scan.Offset.IsEmpty)))

        let transaction, readTargets =
            if pendingReads.IsEmpty then
                if readTargets.IsEmpty then transaction, readTargets else initialReadSnapshot, readTargets
            else
                for database, table, claims in pendingReads do
                    acquireScanOffset timeout initialReadSnapshot database table claims.Materialized |> ignore
                    Storage.waitForTransactionReadDependencies timeout initialReadSnapshot.Snapshot database table claims.WaitKeys claims.WaitRows

                // An owner can commit a new row or move an existing row
                // across the boundary while the range scan waits.
                let refreshed = refreshCommitted initialReadSnapshot
                let observed =
                    readTargets |> List.collect (fun (database, table, claim) ->
                        claim.PrimaryProbes |> List.choose (fun probe ->
                            if probe.ProtectGap then Some(database, table, probe.Values) else None))
                    |> Set.ofList
                let refreshedReads =
                    readClaims None refreshed |> resolveDrivingReads false refreshed
                    |> List.map (fun (database, table, claim) ->
                        let probes = claim.PrimaryProbes |> List.map (fun probe ->
                            if probe.ProtectGap || not (Set.contains (database, table, probe.Values) observed) then probe
                            else { probe with ProtectGap = true })
                        database, table, { claim with PrimaryProbes = probes })
                refreshed, refreshedReads

        let primaryProbes =
            readTargets
            |> List.choose (fun (database, table, claims) ->
                if claims.PrimaryProbes.IsEmpty then None
                else Some(database, table, claims.PrimaryProbes, Set.ofList claims.RetainedRows))

        let retainPrimaryGaps remaining (transaction: Transaction) database table values =
            if protectGaps then
                for probe: Executor.PrimaryWriteReadProbe in values do
                    if probe.ProtectGap then
                        Storage.acquireMissingPrimaryGap remaining session.Store transaction.Snapshot database table probe.Values

        let acquireReadRows remaining (transaction: Transaction) database table rows =
            if not (List.isEmpty rows) then
                Storage.acquireTransactionReadTargets remaining transaction.Snapshot database table ShareLock WaitForLocks rows |> ignore

        let scans =
            readTargets
            |> List.choose (fun (database, table, claims) ->
                claims.Materialized |> Option.map (fun scan -> (database, table), Set.ofList scan.Retained))
            |> Map.ofList

        let refreshReadRows (transaction: Transaction) =
            let refreshed = refresh transaction
            if primaryProbes.IsEmpty && scans.IsEmpty then refreshed
            else
                let deadline = DateTime.UtcNow + timeout
                let remaining database =
                    let timeLeft = deadline - DateTime.UtcNow
                    if timeLeft <= TimeSpan.Zero then raise (Storage.LockWaitTimeout database)
                    timeLeft

                // A delete and insert can leave the same key on a different
                // row. Hold a shared lock on the identity in the statement's
                // refreshed snapshot before using that row in the update.
                let rec stabilize previous snapshot probes scans =
                    let changed database table =
                        match tableAt database table previous, tableAt database table snapshot with
                        | Some before, Some after -> not (obj.ReferenceEquals(before, after))
                        | None, None -> false
                        | _ -> true

                    let next =
                        probes
                        |> List.map (fun (database, table, values, held) ->
                            match tableAt database table snapshot with
                            | Some current when changed database table ->
                                retainPrimaryGaps (remaining database) snapshot database table values
                                let claims =
                                    values
                                    |> List.choose (fun probe -> Storage.tryPrimaryWriteLockTargets snapshot.Snapshot current probe.Values)
                                    |> List.filter (fun claim -> claim.RowIds |> List.exists (fun row -> not (Set.contains row held)))
                                let rows = claims |> List.collect _.RowIds |> List.distinct

                                if not rows.IsEmpty then
                                    let keys = claims |> List.collect _.Keys |> List.distinct
                                    Storage.waitForTransactionReadDependencies (remaining database) snapshot.Snapshot database table keys []
                                    acquireReadRows (remaining database) snapshot database table rows

                                (database, table, values, Set.union held (Set.ofList rows)), not rows.IsEmpty
                            | _ -> (database, table, values, held), false)

                    let revisedScans =
                        if scans |> Map.exists (fun (database, table) _ -> changed database table) then
                            readClaims None snapshot
                            |> List.choose (fun (database, table, claims) ->
                                let key = database, table
                                match scans |> Map.tryFind key, claims.Materialized with
                                | Some held, Some scan ->
                                    let waited = acquireScanOffset (remaining database) snapshot database table claims.Materialized
                                    let uncovered = scan.Retained |> List.filter (fun row -> not (Set.contains row held))
                                    if not uncovered.IsEmpty then
                                        acquireReadRows (remaining database) snapshot database table uncovered
                                    Some(key, Set.union held (Set.ofList uncovered), waited || not uncovered.IsEmpty)
                                | _ -> None)
                        else []

                    if (next |> List.exists snd) || (revisedScans |> List.exists (fun (_, _, acquired) -> acquired)) then
                        let scans = revisedScans |> List.fold (fun map (key, held, _) -> Map.add key held map) scans
                        stabilize snapshot (refresh snapshot) (List.map fst next) scans
                    else snapshot

                stabilize transaction refreshed primaryProbes scans

        for database, table, keys, _ in primaryProbes do
            retainPrimaryGaps timeout transaction database table keys

        let readTargets = readTargets |> List.filter (fun (_, _, claims) -> not claims.RetainedRows.IsEmpty || claims.Materialized.IsSome)
        let plannedTargets, pointSearches =
            Executor.transactionWritePlan temporaryCatalog transaction.Snapshot registry dbName statement
        let targets =
            plannedTargets
            |> List.filter (fun (_, _, target) -> not target.RowIds.IsEmpty || not target.Keys.IsEmpty)

        match targets, readTargets with
        | [], [] ->
            if pendingReads.IsEmpty && primaryProbes.IsEmpty && drivingPoints.IsEmpty && not scanned then session, false
            else
                let snapshot =
                    if transaction.Isolation = ReadUncommitted || not primaryProbes.IsEmpty then refreshReadRows transaction
                    else transaction
                { session with Tx = Some snapshot }, false
        | _ ->
            let writeSearch =
                match statement with
                | Update _ | Delete _ -> canRefresh
                | _ -> false
            let pendingProbes =
                if writeSearch then
                    let otherProbes =
                        targets |> List.choose (fun (database, table, target) ->
                            match target.RowIds, target.Keys with
                            | [], [ key ] -> Some(database, table, key)
                            | _ -> None)
                    pointSearches @ otherProbes
                    |> List.distinct
                    |> List.choose (fun (database, table, key) ->
                        Storage.prepareUniqueProbeRelease transaction.Snapshot database table key)
                else []

            let acquireTargets =
                if writeSearch then Storage.acquireTransactionWriteSearchTargets
                else Storage.acquireTransactionWriteTargets

            readTargets
            |> List.iter (fun (database, table, claims) ->
                acquireScanOffset timeout transaction database table claims.Materialized |> ignore
                let rows = claims.RetainedRows @ (claims.Materialized |> Option.map _.Retained |> Option.defaultValue [])
                acquireReadRows timeout transaction database table rows)
            targets
            |> List.iter (fun (database, table, target) ->
                acquireTargets
                    timeout
                    transaction.Snapshot
                    database
                    table
                    target.RowIds
                    target.Keys)

            if writeSearch then
                for database, table, target in targets do
                    lockPublishedWriteRows transaction.Snapshot database table target
            if canRefresh then
                let refreshed = refreshReadRows transaction
                // Take the shared gap before dropping the short-lived probe key.
                if writeSearch && protectGaps then
                    for database, table, key in pointSearches do
                        Storage.protectMissingPrimaryWriteKey timeout session.Store refreshed.Snapshot database table key
                pendingProbes |> List.iter (fun release -> release refreshed.Snapshot)
                let joinedReads () =
                    // A wait can change the lookups. Only scans that actually ran protect the final plan.
                    let reads = readClaims None refreshed
                    if viewScans reads |> List.forall (fun scan -> List.contains scan lockedScans) then Some reads
                    else None
                let locked =
                    transaction.Isolation = Serializable && temporaryCatalog.IsNone
                    && Executor.writeReadsAreLocked refreshed.Snapshot registry dbName statement
                        { ScannedTable = scanned
                          PointSearches = pointSearches
                          Targets = targets
                          JoinedReads = joinedReads }
                { session with Tx = Some refreshed }, locked
            else session, false

/// Rolls an abandoned connection's transaction back.
let closeSession (session: Session) : unit =
    releaseAllAdvisoryLocks session.Store session.ConnectionId |> ignore
    rollbackSession session |> ignore
    TableLocks.releaseExplicit session.Store session.ConnectionId
    TableLocks.releaseGlobalRead session.Store session.ConnectionId
    InformationSchema.releaseStatusCounters session.StatusCounters

let private savepointNotFound (name: string) : QueryResult =
    Err(1305, sprintf "SAVEPOINT %s does not exist" name)

/// SAVEPOINT starts an implicit transaction when needed. Redefinition gets a
/// fresh sequence so later rollback and release operations preserve MySQL's
/// establishment order.
let private savepoint (name: string) (session: Session) : Session * QueryResult =
    let session =
        if session.Tx.IsNone then
            beginTransaction
                ImplicitTrackedTransaction
                (pendingTransactionCharacteristics session)
                (configuredReadOnly session)
                session
        else
            session

    match session.Tx with
    | Some tx ->
        let eventCount = tx.Snapshot.PendingEvents |> Option.map (fun b -> b.Count) |> Option.defaultValue 0
        let seq = tx.NextSavepointSeq

        { session with
            Tx =
                Some
                    { tx with
                        Savepoints =
                            Map.add
                                name
                                { Sequence = seq
                                  Seeded = tx.Seeded
                                  BaseCatalog = tx.BaseCatalog
                                  Catalog = if tx.Seeded then tx.Snapshot.Catalog else Map.empty
                                  TemporaryCatalog = session.TemporaryCatalog
                                  PendingEventCount = eventCount
                                  RollbackWork = Storage.transactionRollbackWork tx.Snapshot
                                  GapLocks = Storage.transactionGapLocks tx.Snapshot
                                  EngineActive = tx.EngineAccess <> UnusedEngine || eventCount > 0
                                                 || Storage.transactionLockStructCount tx.Snapshot <> 0UL
                                  MetadataTables = TableLocks.transactionAccesses session.Store session.ConnectionId }
                                tx.Savepoints
                        NextSavepointSeq = seq + 1 } },
        Affected 0UL
    | None -> session, Affected 0UL // unreachable: beginTransaction always sets Tx

let private rollbackToSavepoint (name: string) (session: Session) : Session * QueryResult =
    match session.Tx |> Option.bind (fun tx -> Map.tryFind name tx.Savepoints |> Option.map (fun seed -> tx, seed)) with
    | Some(tx, savepoint) ->
        // An active engine retains both row and gap locks through partial rollback.
        let resetEngine = not savepoint.EngineActive
        let engineLocked = tx.EngineAccess = LockedEngine || Storage.transactionLockStructCount tx.Snapshot <> 0UL
                           || Storage.transactionRollbackWork tx.Snapshot > 0L
        // Real MySQL never rolls back a burned AUTO_INCREMENT id — not even
        // a savepoint rollback (`bumpAutoIncrementsInto`'s doc covers the
        // full-ROLLBACK case, which is a separate code path from this one).
        // `catalog` is the savepoint's own stale copy of every `NextAutoId`,
        // so bump it back up to whatever this transaction ran ahead to
        // since, before wholesale-replacing the snapshot's catalog with it.
        if resetEngine then
            if tx.Seeded then
                Storage.bumpAutoIncrementsIntoChanged session.Store tx.BaseCatalog tx.Snapshot.Catalog
            Storage.releaseTransactionLocks tx.Snapshot
            removeTransactionView session

        if not resetEngine && savepoint.Seeded then
            let catalog = Storage.bumpAutoIncrements tx.Snapshot.Catalog savepoint.Catalog
            Storage.setCatalog tx.Snapshot catalog
            Storage.restoreTransactionRollbackWork tx.Snapshot savepoint.RollbackWork
            // Drop every event this transaction buffered after the savepoint —
            // otherwise a WAL replay would apply writes the savepoint rollback
            // just undid.
            tx.Snapshot.PendingEvents
            |> Option.iter (fun buffer ->
                if buffer.Count > savepoint.PendingEventCount then
                    buffer.RemoveRange(savepoint.PendingEventCount, buffer.Count - savepoint.PendingEventCount))

        if resetEngine || not engineLocked then
            TableLocks.releaseLaterTransactionAccess session.Store session.ConnectionId savepoint.MetadataTables

        // Real MySQL also destroys every savepoint established *after* the
        // one rolled back to — the named savepoint itself survives (a
        // second `ROLLBACK TO` naming it again is legal).
        let survivors = tx.Savepoints |> Map.filter (fun _ candidate -> candidate.Sequence <= savepoint.Sequence)

        let restored =
            if resetEngine then
                { tx with
                    Snapshot = Storage.beginTransactionContext session.Store
                    BaseCatalog = Map.empty
                    Seeded = false
                    EngineAccess = UnusedEngine
                    Savepoints = survivors }
            else
                { tx with BaseCatalog = savepoint.BaseCatalog; Savepoints = survivors }

        { session with
            Tx = Some restored
            TemporaryCatalog = restoreTemporaryRows tx.TemporaryRowsBefore savepoint.TemporaryCatalog session.TemporaryCatalog },
        Affected 0UL
    | None -> session, savepointNotFound name

/// Drops the named savepoint and, matching real MySQL, every savepoint
/// established after it too.
let private releaseSavepoint (name: string) (session: Session) : Session * QueryResult =
    match session.Tx |> Option.bind (fun tx -> Map.tryFind name tx.Savepoints |> Option.map (fun seed -> tx, seed)) with
    | Some(tx, savepoint) ->
        let survivors = tx.Savepoints |> Map.filter (fun _ candidate -> candidate.Sequence < savepoint.Sequence)
        { session with Tx = Some { tx with Savepoints = survivors } }, Affected 0UL
    | None -> session, savepointNotFound name

let private handleSetAutocommit (value: string) (session: Session) : Session * QueryResult =
    let session = { session with Variables = Map.add "autocommit" (Some value) session.Variables }

    let session =
        if value = "0" then session else commitSession session

    Session.trackSystemVariableAssignments true [ "autocommit" ] session, Affected 0UL

/// Parses and executes anything that isn't one of the text-probe special
/// cases above. Anything else is a 1064 syntax error with SQLSTATE 42000.
/// Executes an already-parsed `Statement` — shared by COM_QUERY (parse then
/// execute) and COM_STMT_EXECUTE (bind placeholders then execute), so the
/// prepared path reuses this one execution body instead of splicing literals
/// back into SQL text and re-parsing.
let private isDataChangeStatement =
    function
    | Insert _
    | InsertSelect _
    | Replace _
    | ReplaceSelect _
    | ReplaceSet _
    | LoadData _
    | Update _
    | Delete _
    | CreateTableAs _ -> true
    | _ -> false

let private ignoresDataChangeErrors =
    function
    | Insert(_, _, _, _, true)
    | InsertSelect(_, _, _, _, true)
    | LoadData { Ignore = true }
    | Update { Ignore = true }
    | Delete { Ignore = true } -> true
    | _ -> false

let private isIgnoredUpsert = function
    | Insert(_, _, _, _ :: _, true)
    | InsertSelect(_, _, _, _ :: _, true) -> true
    | _ -> false

let private divisionByZeroPolicy (store: Store) (statement: Statement) =
    if not store.ExecutionSettings.SqlMode.ErrorForDivisionByZero then
        Diagnostics.DivisionByZeroPolicy.Silent
    elif store.ExecutionSettings.SqlMode.Strict && isDataChangeStatement statement && not (ignoresDataChangeErrors statement) then
        Diagnostics.DivisionByZeroPolicy.Fail
    else
        Diagnostics.DivisionByZeroPolicy.Warn

let private requiredPrivilegesForStatement session store dbName = function
    | AlterUser(name, host, Some _, _, options) when
        options = AccountOptions.empty && Auth.sameAccount (Auth.account name host) (accountOf session)
        ->
        []
    | statement -> Auth.requiredPrivilegesInStore store dbName statement

let private statementContainsLockingReadWhere predicate statement =
    let rec bodyContains =
        function
        | PlainSelect select -> selectContains select
        | UnionSelect(first, rest, orderBy, limit, offset) ->
            selectContains first
            || rest |> List.exists (snd >> selectContains)
            || orderBy |> List.exists (fst >> expressionContains)
            || limit |> Option.exists expressionContains
            || offset |> Option.exists expressionContains

    and sourceContains =
        function
        | FromJoinGroup(source, joins) ->
            sourceContains source || (joins |> List.exists (fun join -> sourceContains join.Table || expressionContains join.On))
        | FromSubquery(body, _)
        | FromLateral(body, _) -> bodyContains body
        | FromJsonTable(source, _, _, _) -> expressionContains source
        | FromTable _ -> false

    and expressionContains expression =
        Expression.collectSubqueries expression |> List.exists selectContains

    and selectContains (select: SelectStmt) =
        (select.Locking |> List.exists predicate)
        || (select.Ctes |> List.exists (_.Body >> bodyContains))
        || (select.From |> Option.exists sourceContains)
        || (select.Joins |> List.exists (fun join -> sourceContains join.Table || expressionContains join.On))
        || (select.Projections |> List.exists (_.Expression >> expressionContains))
        || (select.Where |> Option.exists expressionContains)
        || (select.GroupBy |> List.exists expressionContains)
        || (select.Having |> Option.exists expressionContains)
        || (select.OrderBy |> List.exists (fst >> expressionContains))
        || (select.Windows
            |> List.exists (snd >> OverSpec >> Expression.overExpressions >> List.exists expressionContains))
        || (select.Limit |> Option.exists expressionContains)
        || (select.Offset |> Option.exists expressionContains)

    match statement with
    | Select select -> selectContains select
    | Union(first, rest, orderBy, limit, offset) ->
        bodyContains (UnionSelect(first, rest, orderBy, limit, offset))
    | _ -> false

let private statementContainsLockingRead =
    statementContainsLockingReadWhere (fun _ -> true)

let private statementContainsUpdateLock =
    statementContainsLockingReadWhere (fun locking -> locking.Strength = UpdateLock)

let rec private statementStatusCommand = function
    | CreateDatabase _ -> Some InformationSchema.StatusCommand.createDatabase
    | DropDatabase _ -> Some InformationSchema.StatusCommand.dropDatabase
    | AlterDatabase _ -> Some InformationSchema.StatusCommand.alterDatabase
    | AlterRoutine alteration ->
        match alteration.RoutineKind with
        | RoutineKind.Procedure -> Some InformationSchema.StatusCommand.alterProcedure
        | RoutineKind.Function -> Some InformationSchema.StatusCommand.alterFunction
    | CreateServer _ -> Some InformationSchema.StatusCommand.createServer
    | AlterServer _ -> Some InformationSchema.StatusCommand.alterServer
    | DropServer _ -> Some InformationSchema.StatusCommand.dropServer
    | CreateTable _
    | CreateTableLike _
    | CreateTableAs _ -> Some InformationSchema.StatusCommand.createTable
    | DropTable _ -> Some InformationSchema.StatusCommand.dropTable
    | AlterTable _ -> Some InformationSchema.StatusCommand.alterTable
    | RenameTable _ -> Some InformationSchema.StatusCommand.renameTable
    | CreateIndex _ -> Some InformationSchema.StatusCommand.createIndex
    | DropIndexStmt _ -> Some InformationSchema.StatusCommand.dropIndex
    | Insert _ -> Some InformationSchema.StatusCommand.insert
    | InsertSelect _ -> Some InformationSchema.StatusCommand.insertSelect
    | Replace _
    | ReplaceSet _ -> Some InformationSchema.StatusCommand.replace
    | ReplaceSelect _ -> Some InformationSchema.StatusCommand.replaceSelect
    | LoadData _ -> Some InformationSchema.StatusCommand.load
    | Select _
    | Union _ -> Some InformationSchema.StatusCommand.select
    | Do _ -> Some InformationSchema.StatusCommand.doStatement
    | SetVariables _ -> Some InformationSchema.StatusCommand.setOption
    | Update statement when statement.Joins.IsEmpty -> Some InformationSchema.StatusCommand.update
    | Update _ -> Some InformationSchema.StatusCommand.updateMulti
    | Delete { Source = SingleDeleteTable _ } ->
        Some InformationSchema.StatusCommand.delete
    | Delete _ -> Some InformationSchema.StatusCommand.deleteMulti
    | Truncate _ -> Some InformationSchema.StatusCommand.truncate
    | CreateUser _ -> Some InformationSchema.StatusCommand.createUser
    | DropUser _ -> Some InformationSchema.StatusCommand.dropUser
    | RenameUser _ -> Some InformationSchema.StatusCommand.renameUser
    | AlterUser _ -> Some InformationSchema.StatusCommand.alterUser
    | CreateRole _ -> Some InformationSchema.StatusCommand.createRole
    | DropRole _ -> Some InformationSchema.StatusCommand.dropRole
    | GrantRoles _ -> Some InformationSchema.StatusCommand.grantRoles
    | RevokeRoles _ -> Some InformationSchema.StatusCommand.revokeRoles
    | SetRole _ -> Some InformationSchema.StatusCommand.setRole
    | SetDefaultRole _ -> Some InformationSchema.StatusCommand.alterUserDefaultRole
    | Grant _
    | GrantProxy _ -> Some InformationSchema.StatusCommand.grant
    | Revoke _
    | RevokeProxy _ -> Some InformationSchema.StatusCommand.revoke
    | CreateTrigger _ -> Some InformationSchema.StatusCommand.createTrigger
    | DropTrigger _ -> Some InformationSchema.StatusCommand.dropTrigger
    | CreateView _ -> Some InformationSchema.StatusCommand.createView
    | DropView _ -> Some InformationSchema.StatusCommand.dropView
    | ChecksumTables _ -> Some InformationSchema.StatusCommand.checksum
    | Explain(_, statement) -> statementStatusCommand statement
    | SetTriggerNew _ -> None

let private retainsTransactionAfterStatement (session: Session) =
    session.TransactionTracking.State.Kind = ExplicitTrackedTransaction
    || sessionValue session "autocommit" = Some "0"

let private retainsTransactionMetadata session =
    retainsTransactionAfterStatement session && session.Tx.IsSome

let private lockingSelect isolation (select: SelectStmt) =
    match isolation, select.Locking, select.From with
    | Serializable, [], _ -> Some(ShareLock, WaitForLocks, select)
    | _, [ locking ], Some(FromTable source) ->
        let qualifier = source.Alias |> Option.defaultValue source.Table
        let targetsSource =
            match locking.Tables with
            | [] -> true
            | [ target ] -> String.Equals(target, qualifier, StringComparison.OrdinalIgnoreCase)
            | _ -> false

        // The cursor already acquires the requested locks.
        // Evaluate its rows without preparing a second locking scan.
        if targetsSource then Some(locking.Strength, locking.Wait, { select with Locking = [] })
        else None
    | _ -> None

type private OpenedSelect =
    { ReadStore: Store
      Query: SelectStmt
      ConsumedOffset: int
      ReadsLocked: bool }

let private openSelect (session: Session) store registry dbName consistentReadStore (select: SelectStmt) =
    let unchanged current =
        { ReadStore = current; Query = select; ConsumedOffset = 0; ReadsLocked = false }

    let openTable (tx: Transaction) (source: TableRef) strength wait (query: SelectStmt) =
        let database = defaultArg source.Database dbName
        let key = CatalogOverlay.tableKey database source.Table
        if (CatalogOverlay.tryTable session.TemporaryCatalog key).IsSome then unchanged store
        else
            let refresh () = rebaseTransactionSnapshot session tx |> snd
            // Plan the locking cursor against the current indexes.
            let needsCurrentDefinition =
                query.Joins.IsEmpty && query.Ctes.IsEmpty
                && (not select.Locking.IsEmpty || (query.OrderBy.IsEmpty && query.Limit.IsSome))
            let planningStore =
                if needsCurrentDefinition && tableDefinitionChanged store session.Store database source.Table then refresh ()
                else store
            match Executor.tryLockingRead (protectsReadGaps tx.Isolation) wait planningStore registry dbName query with
            | None -> unchanged planningStore
            | Some prepared ->
                let current, selected, consumed = openLockingRead session refresh strength planningStore source prepared
                let locked =
                    match prepared with
                    | Executor.NoReadScan _ -> true
                    | Executor.LockPrimaryRead _ | Executor.LockAggregateInput _ | Executor.LockCoveringIndex _ ->
                        wait = WaitForLocks && tx.Isolation = Serializable
                        && not (tableDefinitionChanged planningStore current database source.Table)
                { ReadStore = current; Query = selected; ConsumedOffset = consumed; ReadsLocked = locked }

    let needsCursor =
        match select.Locking with
        | [ { Wait = (NoWait | SkipLocked) } ] -> true
        | _ -> retainsTransactionAfterStatement session

    match session.Tx with
    | Some tx when needsCursor ->
        match lockingSelect tx.Isolation select with
        | Some(strength, wait, ({ From = Some(FromTable source) } as query)) -> openTable tx source strength wait query
        | Some _ -> unchanged store
        | None -> unchanged (consistentReadStore ())
    | _ -> unchanged (consistentReadStore ())

let private lockProjectionPoints (session: Session) registry dbName (current: Store) select =
    match session.Tx with
    | Some tx when tx.Isolation = Serializable && retainsTransactionAfterStatement session ->
        let refresh () = rebaseTransactionSnapshot session tx |> snd
        for plan in Executor.projectionPointReads current registry dbName select do
            let key = CatalogOverlay.tableKey plan.ReadDatabase plan.ReadTableName
            if not (current.TableShadows.ContainsKey key) then
                openBlockingRead session refresh ShareLock plan |> ignore
    | _ -> ()

let private isConsistentRead statement =
    match statement with
    | Select _ | Union _ -> not (statementContainsLockingRead statement)
    | _ -> false

let private consistentReadTransaction session statement =
    session.Tx
    |> Option.filter (fun transaction ->
        transaction.Isolation = RepeatableRead && retainsTransactionAfterStatement session && isConsistentRead statement)

let private consistentAccessSnapshot (session: Session) (transaction: Transaction) store (accesses: TableLocks.Access list) =
    let tables = accesses |> List.map (fun access -> access.Database, access.Table)
    Storage.consistentReadSnapshot store transaction.BaseCatalog session.Store tables

let private consistentStatementSnapshot (session: Session) transaction store dbName statement =
    TableLocks.accessesForStatement session.Store session.TemporaryCatalog dbName statement
    |> consistentAccessSnapshot session transaction store

let private restoreCatalogShadows keys original catalog =
    keys
    |> Set.fold (fun catalog (database, table) -> CatalogOverlay.restoreTable original catalog database table) catalog

let private beginDynamicWriteRebaseForStatement (session: Session) (store: Store) statement shadowKeys =
    // Wrapped autocommit writes that read a target row need it refreshed after a wait.
    let canRebase =
        match statement with
        | Update _
        | Insert(_, _, _, _ :: _, _)
        | InsertSelect(_, _, _, _ :: _, _) -> true
        | _ -> not (Set.isEmpty shadowKeys) || retainsTransactionAfterStatement session

    match session.Tx with
    | Some transaction when canRebase && not (Storage.dynamicWriteRebaseActive store) ->
        let prepare (baseCatalog: Catalog) privateCatalog privateShadows =
            let liveCatalog = session.Store.Catalog
            let unchanged =
                baseCatalog.Count = liveCatalog.Count
                && (baseCatalog |> Map.forall (fun name database ->
                    liveCatalog |> Map.tryFind name |> Option.exists (fun live -> obj.ReferenceEquals(database, live))))
            if unchanged then
                { BaseCatalog = baseCatalog
                  StatementCatalog = privateCatalog
                  ApplyTransactionRoot = ignore }
            else
                let visibleShadows = shadowKeys |> Set.filter (fun key -> Map.containsKey key privateShadows)
                let transactionCatalog = transaction.Snapshot.Catalog
                let rebasedTransaction = Storage.beginTransactionSnapshotFromCatalog session.Store liveCatalog
                Storage.mergeCatalogInto rebasedTransaction baseCatalog transactionCatalog

                let rebasedStatement = Storage.beginTransactionSnapshotFromCatalog session.Store liveCatalog
                let permanentStatement = restoreCatalogShadows visibleShadows transactionCatalog privateCatalog
                Storage.mergeCatalogInto rebasedStatement baseCatalog permanentStatement

                { BaseCatalog = liveCatalog
                  StatementCatalog = restoreCatalogShadows visibleShadows privateCatalog rebasedStatement.Catalog
                  ApplyTransactionRoot = (fun () -> transaction.Snapshot.Catalog <- rebasedTransaction.Catalog) }

        Storage.beginDynamicWriteRebase transaction.Snapshot transaction.BaseCatalog prepare
        true
    | _ -> false

/// Binary rows encode the computed floating-point value, not its rounded
/// text display. Explicit string expressions retain their formatted values.
let private formatResultForProtocol metadata (typedRows: Value[] list) result =
    match result with
    | ResultSet(columns, rows) when binaryResultProtocol.Value ->
        let render metadata text value =
            match value with
            | VDouble _ when metadata.TypeId = TypeDouble || metadata.TypeId = TypeFloat -> Value.toText value
            | _ -> text
        let rows =
            List.map2 (fun text values -> List.map3 render metadata text (Array.toList values)) rows typedRows
        ResultSetWithValues(columns, rows, rawResultColumns result, typedRows)
    | ResultSet(columns, rows) ->
        ResultSetWithValues(columns, rows, rawResultColumns result, typedRows)
    | _ -> result

let private bindCurrentMutationTables (session: Session) (transaction: Transaction) tables =
    if tables |> List.exists (fun (database, table) -> tableDefinitionChanged transaction.Snapshot session.Store database table) then
        let baseCatalog, snapshot = rebaseTransactionSnapshot session transaction
        { session with Tx = Some { transaction with BaseCatalog = baseCatalog; Snapshot = snapshot } }
    else session

let private bindCurrentMutationTarget session transaction database table =
    bindCurrentMutationTables session transaction [ database, table ]

let private bindMutationReadView accesses (session: Session) statement =
    let unchanged session = session, Ok(Executor.MutationScan statement)
    match session.Tx with
    | Some transaction when transaction.Isolation = RepeatableRead
                            && Storage.hasConsistentReadView transaction.Snapshot
                            && not (insideFunctionOrTrigger session) ->
        let bindCurrentDefinition = bindCurrentMutationTarget session transaction
        let dbName = session.Database |> Option.defaultValue defaultDatabase
        let bindDependencies () =
            accesses
            |> List.map (fun (access: TableLocks.Access) -> access.Database, access.Table)
            |> bindCurrentMutationTables session transaction
        match Executor.tryDirectMutationRead statement with
        | Some read ->
            let database = read.Source.Database |> Option.defaultValue dbName
            let bound =
                if Executor.viewExists session.Store database read.Source.Table then bindDependencies ()
                else bindCurrentDefinition database read.Source.Table
            bound, Executor.planMutationReadView (safeUpdatesEnabled bound) (Session.currentStore bound) (registryFor bound) dbName read statement
        | None ->
            match statement with
            | Insert(table, _, _, _, _)
            | InsertSelect(table, _, _, _, _)
            | Replace(table, _, _)
            | ReplaceSelect(table, _, _)
            | ReplaceSet(table, _) ->
                let database, name = splitQualified dbName table
                bindCurrentDefinition database name |> unchanged
            | Update _ | Delete _ -> bindDependencies () |> unchanged
            | _ -> unchanged session
    | _ -> unchanged session

let private isInsertSourceStatement = function
    | InsertSelect _ | ReplaceSelect _ -> true
    | _ -> false

let private usesLockingInsertSources transaction statement =
    (transaction.Isolation = RepeatableRead || transaction.Isolation = Serializable)
    && isInsertSourceStatement statement

let private withStatementLockingReadView session refresh prepareSource releaseOffset body =
    Executor.withLiveLockingReadStore session.Store refresh (lockWaitTimeout session) (fun () ->
        Executor.withInsertSourceLocks prepareSource (fun () ->
            Executor.withLockingReadOffsetRelease releaseOffset body))

let private withInsertSourceReadView session refresh body =
    let prepareSource = prepareSharedRead true session refresh
    withStatementLockingReadView session refresh (Some prepareSource) false body

let private withTransactionLockingReads (session: Session) statement onUnprotected body =
    let refresh transaction () = rebaseTransactionSnapshot session transaction |> snd
    match session.Tx with
    | Some transaction when usesLockingInsertSources transaction statement ->
        withInsertSourceReadView session (refresh transaction) body
    | Some transaction ->
        let execute () =
            if statementContainsLockingRead statement then
                let releaseOffset = transaction.Isolation = ReadCommitted || transaction.Isolation = ReadUncommitted
                withStatementLockingReadView session (refresh transaction) None releaseOffset body
            else body ()
        let share =
            match transaction.Isolation with
            | Serializable -> retainsTransactionAfterStatement session || isDataChangeStatement statement
            | RepeatableRead -> isDataChangeStatement statement
            | _ -> false
        if share then withExpressionReadLocks session transaction onUnprotected execute else execute ()
    | None -> body ()

let private executeParsedStatement readOverlay accesses (session: Session) (stmt: Statement) : Session * QueryResult =
    let stmt = withSqlSelectLimit session stmt
    stmt
    |> statementStatusCommand
    |> Option.iter (InformationSchema.recordCommand session.StatusCounters)

    let dbName = session.Database |> Option.defaultValue defaultDatabase

    let authorizationStore = session.Store
    let requiredPrivileges = requiredPrivilegesForStatement session authorizationStore dbName stmt

    // Transaction write preparation acquires locks that outlive the statement,
    // so authorization must be decided against the live account catalog first.
    let access =
        let statementAccess =
            match stmt with
            | Grant(privileges, level, _, _)
            | Revoke(privileges, level, _) ->
                Auth.checkDynamicGrantOptionsForAccount
                    authorizationStore
                    (accountOf session)
                    session.ActiveRoles
                    (privileges |> List.map _.Name)
                    (Auth.targetOfLevel dbName level)
            | GrantProxy(proxied, _, _)
            | RevokeProxy(proxied, _) ->
                Auth.checkProxyGrantAuthority authorizationStore (accountOf session) (Auth.account (fst proxied) (snd proxied))
            | GrantRoles(roles, _, _)
            | RevokeRoles(roles, _) ->
                Auth.checkRoleGrantAuthorityForAccount authorizationStore (accountOf session) session.ActiveRoles roles
            | _ -> Ok()

        let transactionAccess () =
            match session.Tx, stmt with
            | Some tx, (Select _ | Union _) when tx.ReadOnly && statementContainsUpdateLock stmt ->
                Error(1792, "Cannot execute statement in a READ ONLY transaction")
            | Some tx, (Select _ | Union _ | Explain _ | ChecksumTables _) when tx.ReadOnly ->
                Auth.checkForAccountWithRoles authorizationStore (accountOf session) session.ActiveRoles requiredPrivileges
            | Some tx, _ when tx.ReadOnly -> Error(1792, "Cannot execute statement in a READ ONLY transaction")
            | _ -> Auth.checkForAccountWithRoles authorizationStore (accountOf session) session.ActiveRoles requiredPrivileges

        statementAccess
        |> Result.bind transactionAccess

    let retainOpenedAccess current =
        if retainsTransactionMetadata current then
            TableLocks.retainOpenedStatementAccess current.Store (Session.currentStore current) current.ConnectionId accesses

    let mutable expressionsLocked =
        session.Tx |> Option.exists SerializableReads.covered && not (insideFunctionOrTrigger session)
    let unprotected () = expressionsLocked <- false
    let mutable readsLocked = false
    let execute statement session =
        let originalStatement = stmt
        let stmt = statement
        let store = Session.currentStore session
        match access with
        | Error(code, msg) -> session, Err(code, msg)
        | Ok() ->

        for access in accesses do
            match Storage.tableSnapshot store access.Database access.Table with
            | Ok table -> Storage.observeTableOpen session.ConnectionId table
            | Error _ -> ()

        // Transaction stores begin with default strictness. Derive the full
        // mode value from the session before each statement.
        sessionValue session "sql_mode"
        |> Option.iter (setSqlMode store)
        store.FullTextStopwordsEnabled <-
            match sessionValue session "innodb_ft_enable_stopword" with
            | Some("OFF" | "0") -> false
            | _ -> true
        let stopwordSource =
            sessionValue session "innodb_ft_user_stopword_table"
            |> Option.orElseWith (fun () -> Session.tryGlobalVariable session.Store "innodb_ft_server_stopword_table" |> Option.flatten)
        store.FullTextStopwordSettings <- lazy (resolveFullTextStopwords session.Store stopwordSource)

        let registry = registryFor session

        let withRecursionDepth body =
            let sessionLimit =
                sessionValue session "cte_max_recursion_depth"
                |> Option.bind tryInt64
                |> Option.defaultValue Limits.cteMaxRecursionDepth

            // A session may tighten the administrator's process-wide cap,
            // but cannot turn it off or raise it. A global zero remains the
            // explicit trusted-operator opt-out supported by MySQL.
            let limit =
                if Limits.cteMaxRecursionDepth = 0L then sessionLimit
                elif sessionLimit = 0L then Limits.cteMaxRecursionDepth
                else min sessionLimit Limits.cteMaxRecursionDepth

            Executor.withCteRecursionDepth limit body

        let withExecutionLimits body =
            let groupConcatLimit =
                sessionValue session "group_concat_max_len"
                |> Option.bind tryInt32
                |> Option.filter (fun value -> value >= 4)
                |> Option.defaultValue 1024

            Executor.withGroupConcatMaxLen groupConcatLimit (fun () -> withRecursionDepth body)

        // SELECT and UNION retain typed values until their wire metadata is
        // derived; other statements are already rendered by Executor.
        let variables = expressionVariables session

        let consistentReadStore () =
            if List.isEmpty accesses then store
            else
                match readOverlay with
                | Some createView -> createView store
                | None ->
                    match consistentReadTransaction session stmt with
                    | Some transaction ->
                        Storage.recordConsistentReadView session.Store store
                        consistentAccessSnapshot session transaction store accesses
                    | None -> store

        let consumeSelectDestination (select: SelectStmt) result types rows =
            match select.IntoFile, select.IntoVariables, result with
            | Some destination, _, ResultSet _ ->
                match LoadData.writeServerFile session.SecureFiles destination rows with
                | Ok affected -> Affected affected, []
                | Error(code, message) -> Err(code, message), []
            | Some _, _, _ -> result, types
            | None, [], _ -> result, types
            | None, targets, ResultSet(columns, _) when targets.Length <> columns.Length ->
                Err(1222, "The used SELECT statements have a different number of columns"), []
            | None, _, ResultSet(_, []) ->
                Diagnostics.warning 1329 "No data - zero rows fetched, selected, or processed"
                Affected 0UL, []
            | None, targets, ResultSet(_, [ _ ]) ->
                let row = List.exactlyOne rows |> Array.toList

                let assigned =
                    List.zip targets row
                    |> List.fold
                        (fun state (variable, value) ->
                            state
                            |> Result.bind (fun variables ->
                                match UserVariableRef.validationError variable with
                                | Some message -> Error(3061, message)
                                | None when Map.containsKey variable.Name variables || variables.Count < maxUserVariables ->
                                    Ok(Map.add variable.Name value variables)
                                | None -> Error(1105, "Too many user-defined variables")))
                        (Ok variables.UserVariables.Value)

                match assigned with
                | Ok assigned ->
                    variables.UserVariables.Value <- assigned
                    Affected 0UL, []
                | Error(code, message) -> Err(code, message), []
            | None, _, ResultSet _ -> Err(1172, "Result consisted of more than one row"), []
            | None, _, _ -> result, types

        let evaluate () =
            Executor.withSynchronousVariableContext variables (fun () ->
                match stmt with
                | Select select ->
                    let result, types, calculatedFoundRows, rows =
                        withExecutionLimits (fun () ->
                            let opened = openSelect session store registry dbName consistentReadStore select
                            readsLocked <- opened.ReadsLocked
                            lockProjectionPoints session registry dbName opened.ReadStore opened.Query
                            let result, types, count, values = Executor.runTopLevelSelect opened.ReadStore registry dbName opened.Query
                            match result with
                            | ResultSet(_, rows) when opened.ConsumedOffset > 0 ->
                                result, types, Some(uint64 opened.ConsumedOffset + uint64 rows.Length), values
                            | _ -> result, types, count, values)

                    let result, types = consumeSelectDestination select result types rows
                    let result = formatResultForProtocol types rows result

                    session.LastInsertId, session.LastGeneratedId, result, types, calculatedFoundRows
                | Union(first, rest, orderBy, limit, offset) ->
                    let result, types, calculatedFoundRows, rows =
                        withExecutionLimits (fun () -> Executor.runTopLevelUnion (consistentReadStore ()) registry dbName first rest orderBy limit offset)

                    let result, types = consumeSelectDestination first result types rows
                    let result = formatResultForProtocol types rows result
                    session.LastInsertId, session.LastGeneratedId, result, types, calculatedFoundRows
                | _ ->
                    let foundRows = Fsdb.Protocol.hasCapability Fsdb.Protocol.ClientFoundRows session.Capabilities

                    let (lastInsertId, lastGeneratedId), result =
                        withExecutionLimits (fun () ->
                            let ids = session.LastInsertId, session.LastGeneratedId
                            let safety =
                                if safeUpdatesEnabled session then Executor.validateSafeMutation store registry dbName originalStatement
                                else Ok()

                            match safety with
                            | Ok() ->
                                match stmt with
                                | Explain(_, Select select) -> lockProjectionPoints session registry dbName store select
                                | _ -> ()
                                Executor.executeAs store registry dbName ids foundRows (accountOf session) stmt
                            | Error(code, message) -> ids, Err(code, message))

                    let metadata =
                        match stmt, result with
                        | Explain(format, _), ResultSet _ ->
                            ExplainRendering.resultMetadata format (sessionValue session "character_set_connection") (resultCollationId session)
                        | ChecksumTables _, ResultSet _ ->
                            [ textResultMetadata session; ColumnWire.metadataOfType(TBigInt true) ]
                        | _ -> []

                    lastInsertId, lastGeneratedId, result, metadata, None)

        let withSelectDeadline body =
            let eligible =
                session.RoutineStack.IsEmpty
                && (match stmt with Select _ | Union _ -> true | _ -> false)
            let milliseconds =
                selectTimeoutOverride.Value
                |> Option.filter (fun value -> value > 0UL)
                |> Option.orElseWith (fun () ->
                    sessionValue session "max_execution_time"
                    |> Option.bind (fun value -> match UInt64.TryParse value with true, number -> Some number | _ -> None))
                |> Option.defaultValue 0UL
            if not eligible || milliseconds = 0UL then body ()
            else
                let interruptRowWork =
                    match stmt with
                    | Union _ -> true
                    | _ -> not (TableLocks.dependenciesForStatement store session.TemporaryCatalog dbName stmt).IsEmpty
                let deadline: Limits.SelectDeadline =
                    { StartedAt = System.Diagnostics.Stopwatch.GetTimestamp()
                      Milliseconds = milliseconds
                      InterruptRowWork = interruptRowWork }
                DynamicScope.withThreadValue Limits.selectDeadline (Some deadline) (fun () ->
                    let result = body ()
                    Limits.checkSelectDeadline ()
                    result)

        let evaluateWithLockingView () =
            try
                withSelectDeadline (fun () -> withTransactionLockingReads session stmt unprotected evaluate)
            with
            | Limits.SelectTimeoutExpired ->
                session.LastInsertId, session.LastGeneratedId,
                Err(3024, "Query execution was interrupted, maximum statement execution time exceeded"), [], None
            | Storage.LockWaitTimeout _ when isIgnoredUpsert stmt ->
                // The private statement snapshot is discarded, while evaluated
                // user-variable assignments belong to the connection.
                session.LastInsertId, session.LastGeneratedId,
                Err(1205, "Lock wait timeout exceeded; try restarting transaction"), [], None
            | Diagnostics.RaisedCondition error ->
                session.LastInsertId, session.LastGeneratedId, ErrInfo error, [], None

        let startedDynamicWriteRebase = beginDynamicWriteRebaseForStatement session store stmt Set.empty

        let mutable dynamicWriteBase = None

        let lastInsertId, lastGeneratedId, result, columnMetadata, calculatedFoundRows =
            try
                DynamicScope.withThreadValue storedFunctionSession (Some session) (fun () ->
                    let strictConversion = store.ExecutionSettings.SqlMode.Strict && isDataChangeStatement stmt && not (ignoresDataChangeErrors stmt)
                    Diagnostics.withStrictNumericConversion strictConversion (fun () ->
                        Diagnostics.withDivisionByZeroPolicy (divisionByZeroPolicy store stmt) evaluateWithLockingView))
            finally
                if startedDynamicWriteRebase then
                    dynamicWriteBase <- Storage.finishDynamicWriteRebase store

        let columnMetadata = completeResultMetadata session result columnMetadata

        let session =
            { session with
                LastInsertId = lastInsertId
                LastGeneratedId = lastGeneratedId
                LastResultColumnMetadata = columnMetadata
                PendingFoundRows = calculatedFoundRows
                UserVariables = variables.UserVariables.Value }

        let session =
            match session.Tx, dynamicWriteBase with
            | Some transaction, Some baseCatalog ->
                { session with Tx = Some { transaction with BaseCatalog = baseCatalog } }
            | _ -> session

        session, result

    match session.Tx with
    | Some tx ->
        let executed, result =
            match access with
            | Error _ -> execute stmt session
            | Ok() ->
                let started = if insideFunctionOrTrigger session then session else startTransactionStatement session
                let executed, result =
                    try
                        match bindMutationReadView accesses started stmt with
                        | _, Error error -> started, error
                        | bound, Ok(Executor.EmptyMutationScan statement) ->
                            bound |> syncTransactionView |> execute statement
                        | bound, Ok(Executor.MutationScan statement) ->
                            let prepared, locked = prepareTransactionWrite None statement bound
                            readsLocked <- locked
                            prepared |> syncTransactionView |> execute statement
                    with
                    | Storage.LockWaitTimeout _ | Storage.LockNowait _ ->
                        retainOpenedAccess started
                        reraise ()

                match terminalErrorInfo result with
                // Syntax and duplicate table aliases fail before open-table resolution.
                | Some { Code = (1064 | 1066) } | None -> ()
                | Some _ -> retainOpenedAccess executed
                executed, result

        if expressionsLocked && (terminalErrorInfo result).IsNone then
            let covered =
                match stmt with
                | Select select ->
                    let noSource = select.From.IsNone && select.Ctes.IsEmpty && select.Joins.IsEmpty
                    (readsLocked || noSource)
                    && not (Expression.statementExists (Executor.untrackedRead (registryFor session)) stmt)
                | _ -> readsLocked
            if covered then SerializableReads.record tx.Snapshot

        let canAllocateAutoIncrement =
            match stmt with
            | Insert _
            | InsertSelect _
            | Replace _
            | ReplaceSelect _
            | ReplaceSet _
            | LoadData _
            | Update _
            | Delete _ -> true
            | _ -> false

        if
            canAllocateAutoIncrement
            && (retainsTransactionAfterStatement executed
                || Storage.requiresImmediateAutoIncrementPublication executed.Store)
        then
            executed.Tx
            |> Option.iter (fun transaction ->
                Storage.bumpAutoIncrementsIntoChanged executed.Store transaction.BaseCatalog transaction.Snapshot.Catalog)

        executed, result
    | None -> execute stmt session

let private lockedExecutionResult session = function
    | Ok result -> result
    | Error(1213, _) -> raise (Storage.DeadlockVictim (session.Database |> Option.defaultValue defaultDatabase))
    | Error(code, message) -> session, Err(code, message)

let private retainsMetadata (session: Session, result) =
    terminalErrorInfo result |> Option.isNone
    && retainsTransactionMetadata session

let private executeWithStatementAccess session accesses execute =
    TableLocks.withStatementAccessRetaining
        (lockWaitTimeout session)
        (metadataLockWaitTimeout session)
        session.Store
        session.ConnectionId
        accesses
        retainsMetadata
        execute
    |> lockedExecutionResult session

let private executeWithTemporaryStatementAccess session accesses execute =
    TableLocks.withTemporaryStatementAccessRetaining
        (lockWaitTimeout session)
        (metadataLockWaitTimeout session)
        session.Store
        session.ConnectionId
        accesses
        retainsMetadata
        execute
    |> lockedExecutionResult session

let private executeWithGlobalWriteAccess session execute =
    TableLocks.withGlobalWriteAccess
        (metadataLockWaitTimeout session)
        session.Store
        session.ConnectionId
        execute
    |> lockedExecutionResult session

type private StatementLockBoundary =
    | AcquireStatementLock
    | StatementLockHeld

let private replicationUnsafeFunctions =
    Set.ofList [ "RAND"; "RANDOM_BYTES"; "SYSDATE"; "UUID"; "UUID_SHORT" ]

let private isReplicationUnsafe statement =
    Expression.statementExists
        (function
        | FuncCall(name, _) -> replicationUnsafeFunctions.Contains(name.ToUpperInvariant())
        | _ -> false)
        statement

let private trackTableEngineAccess stmt (accesses: TableLocks.Access list) (session: Session) =
    match session.Tx with
    | Some tx when tx.EngineAccess <> LockedEngine && retainsTransactionAfterStatement session ->
        let rowAccess, locking =
            let locks (select: SelectStmt) = tx.Isolation = Serializable || not select.Locking.IsEmpty
            match stmt with
            | Select select -> true, locks select
            | Union(first, rest, _, _, _) -> true, locks first || List.exists (snd >> locks) rest
            | Do _ -> true, false
            | _ -> isDataChangeStatement stmt, true
        if rowAccess && (locking || tx.EngineAccess = UnusedEngine)
           && (accesses |> List.exists (fun access ->
            Storage.tableSnapshot tx.Snapshot access.Database access.Table |> Result.isOk)) then
            let kind = if locking then LockedEngine else ReadEngine
            { session with Tx = Some { tx with EngineAccess = kind } }
        else session
    | _ -> session

let private executeParsedCoreWith lockBoundary readOverlay (session: Session) (stmt: Statement) : Session * QueryResult =
    let store = Session.currentStore session
    let database = session.Database |> Option.defaultValue defaultDatabase
    let accesses = TableLocks.accessesForStatement store session.TemporaryCatalog database stmt
    let protectedTables = DynamicScope.valueOrDefault Set.empty storedProgramProtectedTables
    let statementTables =
        accesses
        |> List.map (fun access -> triggerTableKey access.Database access.Table)
        |> Set.ofList

    let writtenTable = accesses |> List.tryFind (fun access -> access.Mode = TableLocks.WriteAccess)
    let protectedWrite =
        accesses
        |> List.tryFind (fun access ->
            access.Mode = TableLocks.WriteAccess
            && Set.contains (triggerTableKey access.Database access.Table) protectedTables)

    match creatingTable.Value, insideFunctionOrTrigger session, writtenTable, protectedWrite with
    | Some target, true, Some access, _ ->
        session,
        Err(
            1746,
            sprintf "Can't update table '%s' while '%s' is being created." access.Table target
        )
    | _, _, _, Some access ->
        session,
        Err(
            1442,
            sprintf
                "Can't update table '%s' in stored function/trigger because it is already used by statement which invoked this stored function/trigger."
                access.Table
        )
    | _ ->
        let execute () =
            if Limits.selectDeadline.Value.IsSome && insideFunctionOrTrigger session then
                let writesData =
                    TableLocks.dependenciesForStatement store session.TemporaryCatalog database stmt
                    |> List.exists (fun access -> access.Mode = TableLocks.WriteAccess)
                if writesData then
                    Limits.selectDeadline.Value <- None
                    Diagnostics.note 3025 "Select is not a read only statement, disabling timer"
            DynamicScope.withValue storedProgramProtectedTables (Set.union protectedTables statementTables) (fun () ->
                InformationSchema.withViewer
                    store
                    (accountOf session)
                    session.ActiveRoles
                    (fun () ->
                        Limits.withLockWaitTimeout (lockWaitTimeout session) (fun () ->
                            Executor.withCommittedStatementStore session.Store stmt (fun () ->
                                executeParsedStatement readOverlay accesses session stmt))))

        let executed, result =
            match lockBoundary with
            | AcquireStatementLock -> executeWithStatementAccess session accesses execute
            | StatementLockHeld -> execute ()

        let executed =
            match terminalErrorInfo result with
            | Some _ -> executed
            | None ->
                let readTransactional = accesses |> List.exists (fun access -> access.Mode <> TableLocks.WriteAccess)
                let wroteTransactional = accesses |> List.exists (fun access -> access.Mode = TableLocks.WriteAccess)

                Session.trackTransactionActivity
                    readTransactional
                    wroteTransactional
                    (isReplicationUnsafe stmt)
                    executed
                |> trackTableEngineAccess stmt accesses

        executed, result

let private executeParsedCore session stmt = executeParsedCoreWith AcquireStatementLock None session stmt
let private executeParsedCoreUnderLock session stmt = executeParsedCoreWith StatementLockHeld None session stmt

type private TemporaryAction =
    | CreateTemporary
    | DropTemporary

let private causesImplicitCommit = function
    | CreateDatabase _
    | DropDatabase _
    | AlterDatabase _
    | AlterRoutine _
    | CreateTable _
    | CreateTableLike _
    | CreateTableAs _
    | DropTable _
    | AlterTable _
    | RenameTable _
    | CreateIndex _
    | DropIndexStmt _
    | Truncate _
    | CreateUser _
    | DropUser _
    | RenameUser _
    | AlterUser _
    | CreateServer _
    | AlterServer _
    | DropServer _
    | CreateRole _
    | DropRole _
    | Grant _
    | Revoke _
    | GrantProxy _
    | RevokeProxy _
    | GrantRoles _
    | RevokeRoles _
    | SetDefaultRole _
    | CreateTrigger _
    | DropTrigger _
    | CreateView _
    | DropView _ -> true
    | _ -> false

let private startsTransaction = function
    | Insert _
    | InsertSelect _
    | Replace _
    | ReplaceSelect _
    | ReplaceSet _
    | LoadData _
    | Select _
    | Union _
    | Update _
    | Delete _
    | ChecksumTables _
    | Explain _ -> true
    | Do _ -> true
    | _ -> false

let private isRegisteredScalar (session: Session) (dbName: string) (name: string) =
    let normalized = name.ToUpperInvariant()

    session.CustomFunctions.Scalars.ContainsKey normalized
    || (not (normalized.Contains('.', StringComparison.Ordinal))
        && session.CustomFunctions.Scalars.ContainsKey((dbName + "." + normalized).ToUpperInvariant()))

let private directAutocommitTarget =
    function
    | Insert(table, _, _, _, _)
    | Replace(table, _, _)
    | ReplaceSet(table, _) -> Some table
    | Update { Ctes = []; Joins = []; From = source } -> Some(SqlText.objectName source.Database source.Table)
    | Delete { Ctes = []; Source = SingleDeleteTable source } -> Some(SqlText.objectName source.Database source.Table)
    | _ -> None

type private AutocommitExecution =
    | RunDirectly
    | TrackStatement
    | LockSingleScan

let private autocommitExecution (session: Session) dbName statement =
    match directAutocommitTarget statement with
    | Some table ->
        let needsTrackedStatement =
            Expression.statementExists
                (function
                | MatchAgainst _
                | Exists _
                | Subquery _
                | InSubquery _
                | QuantifiedComparison _ -> true
                | FuncCall(name, _) -> isRegisteredScalar session dbName name
                | _ -> false)
                statement

        let database, table = splitQualified dbName table

        let store = Session.currentStore session
        match Storage.tableSnapshot store database table with
        | Error _ -> TrackStatement
        | Ok _ when needsTrackedStatement -> TrackStatement
        | Ok target ->
            match statement with
            | Insert(_, _, _, _ :: _, _) -> TrackStatement
            | Update _ | Delete _ ->
                let isolation = configuredIsolation session
                let protectGaps = protectsReadGaps isolation
                let registry = registryFor session
                match Executor.singleWriteAccess protectGaps store registry dbName statement with
                | Some Executor.SecondaryWriteLookup -> TrackStatement
                | None ->
                    match statement with
                    | Update update ->
                        let assignments = update.Assignments |> List.map (fun assignment -> splitQualified "" assignment.Column |> snd)
                        let hasTriggers = lazy (Executor.hasMutationTriggers store database target.OriginalName "UPDATE")
                        let changesKey (column: ColumnDef) =
                            assignments |> List.exists (fun name -> column.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                            || hasTriggers.Value
                        let needsPrivateRebase =
                            (Storage.mayChangeSecondaryUniqueKey target changesKey)
                            && (hasTriggers.Value || Executor.updateCallsCustomFunction registry update
                                || Storage.hasQualifiedUpdateReferences store database
                                || (update.Ignore && Storage.hasReferencingForeignKeys store database target.OriginalName))
                        if needsPrivateRebase then TrackStatement else RunDirectly
                    | _ -> RunDirectly
                | Some(Executor.UnindexedWriteScan(database, table)) ->
                    let event = match statement with Update _ -> "UPDATE" | _ -> "DELETE"
                    if isolation = Serializable && Executor.hasMutationTriggers store database table.OriginalName event then TrackStatement
                    else LockSingleScan
            | _ -> RunDirectly
    | None -> TrackStatement

let private autocommitDisabled (session: Session) =
    sessionValue session "autocommit" = Some "0"

let private implicitCommitDatabases dbName stmt =
    Auth.requiredPrivileges dbName stmt
    |> List.choose (function
        | _, Auth.OnDb database
        | _, Auth.OnTable(database, _) -> Some database
        | _ -> None)
    |> Set.ofList
    |> Set.add "mysql"

let private metadataWriteTargets dbName stmt =
    let names =
        match stmt with
        | CreateTable table -> [ table.Name ]
        | CreateTableLike(table, _, _)
        | Truncate table | CreateIndex(_, table, _, _, _, _) | DropIndexStmt(_, table, _) -> [ table ]
        | DropTable(tables, _) | DropView(tables, _) -> tables
        | CreateView view -> [ view.Name ]
        | AlterTable(table, actions) ->
            table :: (actions |> List.choose (function RenameTo target -> Some target | _ -> None))
        | RenameTable pairs -> pairs |> List.collect (fun (source, target) -> [ source; target ])
        | _ -> []
    names |> List.map (splitQualified dbName)

let private changesCatalogMembership = function
    | CreateDatabase _
    | DropDatabase _
    | AlterDatabase _ -> true
    | _ -> false

let private temporaryKeys (catalog: Catalog) =
    catalog
    |> Map.toSeq
    |> Seq.collect (fun (db, tables) -> tables |> Map.keys |> Seq.map (fun table -> CatalogOverlay.tableKey db table))
    |> Set.ofSeq

let private temporaryTargets (dbName: string) (action: TemporaryAction option) (stmt: Statement) =
    match action, stmt with
    | Some CreateTemporary, CreateTable table -> [ splitQualified dbName table.Name ]
    | Some CreateTemporary, CreateTableLike(name, _, _)
    | Some CreateTemporary, CreateTableAs(name, _, _, _) -> [ splitQualified dbName name ]
    | Some DropTemporary, DropTable(names, _) -> names |> List.map (splitQualified dbName)
    | _ -> []

let private moveTemporaryKey sourceDb sourceTable targetDb targetTable keys =
    let source = CatalogOverlay.tableKey sourceDb sourceTable

    if Set.contains source keys then
        keys |> Set.remove source |> Set.add (CatalogOverlay.tableKey targetDb targetTable)
    else
        keys

let private temporaryKeysAfterStatement dbName beforeKeys stmt =
    match stmt with
    | RenameTable pairs ->
        pairs
        |> List.fold
            (fun keys (sourceName, targetName) ->
                let sourceDb, sourceTable = splitQualified dbName sourceName
                let targetDb, targetTable = splitQualified dbName targetName
                moveTemporaryKey sourceDb sourceTable targetDb targetTable keys)
            beforeKeys
    | AlterTable(sourceName, actions) ->
        let sourceDb, sourceTable = splitQualified dbName sourceName

        actions
        |> List.choose (function RenameTo target -> Some target | _ -> None)
        |> List.tryLast
        |> Option.map (fun target -> moveTemporaryKey sourceDb sourceTable sourceDb target beforeKeys)
        |> Option.defaultValue beforeKeys
    | _ -> beforeKeys

let private temporaryRenameSourceKinds dbName beforeKeys pairs =
    pairs
    |> List.fold
        (fun (hasTemporary, hasPermanent, keys) (sourceName, targetName) ->
            let sourceDb, sourceTable = splitQualified dbName sourceName
            let targetDb, targetTable = splitQualified dbName targetName
            let source = CatalogOverlay.tableKey sourceDb sourceTable

            if Set.contains source keys then
                true,
                hasPermanent,
                keys |> Set.remove source |> Set.add (CatalogOverlay.tableKey targetDb targetTable)
            else
                hasTemporary, true, keys)
        (false, false, beforeKeys)

let private mixesTemporaryAndPermanentRenames dbName beforeKeys = function
    | RenameTable pairs ->
        let hasTemporary, hasPermanent, _ = temporaryRenameSourceKinds dbName beforeKeys pairs
        hasTemporary && hasPermanent
    | _ -> false

let private changesOnlyTemporaryCatalog dbName beforeKeys action stmt =
    match action, stmt with
    | Some _, _ -> true
    | None, AlterTable(sourceName, _) ->
        let sourceDb, sourceTable = splitQualified dbName sourceName
        Set.contains (CatalogOverlay.tableKey sourceDb sourceTable) beforeKeys
    | None, RenameTable pairs ->
        let hasTemporary, hasPermanent, _ = temporaryRenameSourceKinds dbName beforeKeys pairs
        hasTemporary && not hasPermanent
    | _ -> false

let private statementUsesTemporary (catalog: Catalog) (dbName: string) (stmt: Statement) =
    Auth.requiredPrivileges dbName stmt
    |> List.exists (function
        | _, Auth.OnTable(db, table) -> CatalogOverlay.containsTable catalog db table
        | _ -> false)

let rec private filterTemporaryEvent keys event =
    let isTemporary db table = Set.contains (CatalogOverlay.tableKey db table) keys

    match event with
    | WithDdlAllowInvalidDates(enabled, inner) ->
        filterTemporaryEvent keys inner |> Option.map (fun retained -> WithDdlAllowInvalidDates(enabled, retained))
    | WithFullTextWordLengths(lengths, inner) ->
        filterTemporaryEvent keys inner |> Option.map (fun retained -> WithFullTextWordLengths(lengths, retained))
    | WithNgramTokenSize(size, inner) ->
        filterTemporaryEvent keys inner |> Option.map (fun retained -> WithNgramTokenSize(size, retained))
    | WithStopwordFiltering(enabled, inner) ->
        filterTemporaryEvent keys inner |> Option.map (fun retained -> WithStopwordFiltering(enabled, retained))
    | WithFullTextStopwordSettings(settings, inner) ->
        filterTemporaryEvent keys inner |> Option.map (fun retained -> WithFullTextStopwordSettings(settings, retained))
    | WithFullTextStopwords(database, table, policies, inner) ->
        filterTemporaryEvent keys inner |> Option.map (fun retained -> WithFullTextStopwords(database, table, policies, retained))
    | RowsInserted(db, table, _)
    | RowsUpdated(db, table, _)
    | RowsDeleted(db, table, _)
    | RowsUpdatedById(db, table, _)
    | RowsDeletedById(db, table, _)
    | AutoIncrementAdvanced(db, table, _) when isTemporary db table -> None
    | SchemaChanged(db, statement)
    | SchemaChangedAt(db, statement, _) ->
        let touchesTemporary =
            Auth.requiredPrivileges db statement
            |> List.exists (function
                | _, Auth.OnTable(targetDb, table) -> isTemporary targetDb table
                | _ -> false)

        if touchesTemporary then None else Some event
    | TransactionCommitted events ->
        let retained = events |> List.choose (filterTemporaryEvent keys)
        if retained.IsEmpty then None else Some(TransactionCommitted retained)
    | _ -> Some event

let private rememberTemporaryRows keys original updated (tx: Transaction) =
    let before =
        keys
        |> Set.fold (fun catalog ((db, name) as key) ->
            match CatalogOverlay.tryTable original key, CatalogOverlay.tryTable updated key with
            | Some previous, Some current when not (obj.ReferenceEquals(previous, current)) ->
                match CatalogOverlay.tryTable catalog key with
                | Some saved when saved.SchemaRevision = previous.SchemaRevision -> catalog
                | _ -> CatalogOverlay.setTable catalog db name (Some previous)
            | _ -> catalog) tx.TemporaryRowsBefore
    { tx with TemporaryRowsBefore = before }

let private isPermanentOverlayInsert (session: Session) dbName =
    let permanentTarget target =
        let database, table = splitQualified dbName target
        not (CatalogOverlay.containsTable session.TemporaryCatalog database table)
    let viewTarget target =
        let database, table = splitQualified dbName target
        Executor.viewExists (Session.currentStore session) database table
    function
    | InsertSelect(target, _, _, _, _)
    | ReplaceSelect(target, _, _) -> permanentTarget target
    | Insert(target, _, _, updates, _) ->
        permanentTarget target && (not updates.IsEmpty || viewTarget target)
    | Replace(target, _, _)
    | ReplaceSet(target, _) -> permanentTarget target && viewTarget target
    | _ -> false

let private executeWithTemporaryCatalog (action: TemporaryAction option) (session: Session) (stmt: Statement) =
    let dbName = session.Database |> Option.defaultValue defaultDatabase
    let baseStore = Session.currentStore session
    let baseCatalog = baseStore.Catalog
    let beforeKeys = temporaryKeys session.TemporaryCatalog
    let targets =
        temporaryTargets dbName action stmt
        |> List.map (fun (db, table) -> CatalogOverlay.tableKey db table)
        |> Set.ofList

    // The private root lets temporary names shadow shared tables without
    // publishing their schema, rows, or commit events.
    let combined = CatalogOverlay.merge baseCatalog session.TemporaryCatalog

    let combined =
        targets
        |> Set.fold (fun catalog (db, table) ->
            if Set.contains (db, table) beforeKeys then catalog
            // Hiding a permanent table must retain its database, even when empty.
            else catalog |> Map.change db (Option.map (Map.remove table))) combined

    let working =
        { Storage.beginTransactionSnapshotFromCatalog baseStore combined with
            TableShadows =
                Set.union beforeKeys targets
                |> Seq.map (fun key -> key, CatalogOverlay.tryTable baseCatalog key)
                |> Map.ofSeq }
    let workingSession = { session with Store = working; Tx = None }
    let readOverlay =
        consistentReadTransaction session stmt
        |> Option.map (fun transaction statementStore ->
            Storage.recordConsistentReadView session.Store baseStore
            let permanent = consistentStatementSnapshot session transaction baseStore dbName stmt
            let visible = CatalogOverlay.merge permanent.Catalog session.TemporaryCatalog
            { Storage.beginTransactionSnapshotFromCatalog statementStore visible with
                ExecutionSettings = statementStore.ExecutionSettings
                UnavailableReadLayouts = permanent.UnavailableReadLayouts
                HasUnavailableReadIndexes = permanent.HasUnavailableReadIndexes })
    // The overlay executes without its own transaction, but permanent writes
    // still share the outer transaction's lock owner and catalog refresh.
    let rebaseOverlayInsert =
        action.IsNone && isPermanentOverlayInsert session dbName stmt
    let startedRebase =
        match action, stmt with
        | None, _ when rebaseOverlayInsert ->
            beginDynamicWriteRebaseForStatement session baseStore stmt beforeKeys
        | None, Update update when not update.Joins.IsEmpty ->
            beginDynamicWriteRebaseForStatement session baseStore stmt Set.empty
        | _ -> false

    let mutable rebasedBase = None
    let (executed, result), permanent =
        try
            Executor.withPermanentMutationResult working session.Store (fun () ->
                let execute () = executeParsedCoreWith StatementLockHeld readOverlay workingSession stmt
                match session.Tx with
                | Some transaction when usesLockingInsertSources transaction stmt ->
                    let refresh () =
                        let _, permanent = rebaseTransactionSnapshot session transaction
                        let catalog = CatalogOverlay.merge permanent.Catalog session.TemporaryCatalog
                        { Storage.beginTransactionSnapshotFromCatalog working catalog with
                            TableShadows = working.TableShadows |> Map.map (fun key _ -> CatalogOverlay.tryTable permanent.Catalog key) }
                    withInsertSourceReadView session refresh execute
                | _ -> execute ())
        finally
            if startedRebase then
                rebasedBase <- Storage.finishDynamicWriteRebase baseStore

    let transaction =
        match session.Tx, rebasedBase with
        | Some tx, Some catalog -> Some { tx with BaseCatalog = catalog }
        | _ -> session.Tx

    match result with
    | Err _ -> { executed with Store = session.Store; Tx = transaction }, result
    | _ ->
        let afterKeys =
            match action with
            | Some CreateTemporary -> Set.union beforeKeys targets
            | Some DropTemporary -> Set.difference beforeKeys targets
            | None -> temporaryKeysAfterStatement dbName beforeKeys stmt

        let temporaryCatalog =
            afterKeys
            |> Set.fold
                (fun catalog (db, table) ->
                    match CatalogOverlay.tryTable working.Catalog (db, table) with
                    | Some value -> CatalogOverlay.setTable catalog db table (Some value)
                    | None -> catalog)
                Map.empty

        let overlayKeys = Set.unionMany [ beforeKeys; afterKeys; targets ]

        let permanentCatalog =
            match permanent with
            | Some snapshot -> snapshot.Catalog
            | None when changesOnlyTemporaryCatalog dbName beforeKeys action stmt -> baseCatalog
            | None ->
                let permanentRoots = if startedRebase && rebaseOverlayInsert then baseStore.Catalog else baseCatalog
                restoreCatalogShadows overlayKeys permanentRoots working.Catalog

        working.Catalog <- permanentCatalog

        working.PendingEvents
        |> Option.iter (fun events ->
            let retained = events |> Seq.choose (filterTemporaryEvent overlayKeys) |> Seq.toArray
            events.Clear()
            events.AddRange retained
            permanent
            |> Option.bind _.PendingEvents
            |> Option.iter events.AddRange)

        if startedRebase && (permanent.IsSome || rebaseOverlayInsert) then
            Storage.adoptTransactionSnapshot baseStore working
        else
            Storage.commitCatalogInto baseStore baseCatalog working

        let transaction =
            if action.IsNone && isDataChangeStatement stmt then
                transaction |> Option.map (rememberTemporaryRows beforeKeys session.TemporaryCatalog temporaryCatalog)
            else transaction

        { executed with
            Store = session.Store
            Tx = transaction
            TemporaryCatalog = temporaryCatalog },
        result

let private permanentTemporaryOverlayWrite (session: Session) dbName statement =
    let temporaryTable (source: TableRef) =
        let key = CatalogOverlay.tableKey (source.Database |> Option.defaultValue dbName) source.Table
        CatalogOverlay.tryTable session.TemporaryCatalog key

    let temporarySources (ctes: CommonTableExpr list) from (joins: Join list) =
        let cteNames = ctes |> List.map (fun cte -> cte.CteName.ToLowerInvariant()) |> Set.ofList
        FromItem.joinedLeaves from joins
        |> List.choose (function
            | FromTable source when source.Database.IsSome || not (cteNames.Contains(source.Table.ToLowerInvariant())) ->
                temporaryTable source
                |> Option.map (fun table -> (source.Alias |> Option.defaultValue source.Table).ToLowerInvariant(), table)
            | _ -> None)
        |> Map.ofList

    // Only permanent targets need a row claim. The planner still uses the
    // temporary sources' visible types to infer bounds through equality joins.
    match statement with
    | _ when isPermanentOverlayInsert session dbName statement -> Some statement
    | Update update when update.Joins.IsEmpty ->
        let database = update.From.Database |> Option.defaultValue dbName
        if (temporaryTable update.From).IsNone && Executor.viewExists session.Store database update.From.Table then
            Some statement
        else None
    | Delete ({ Source = MultiDeleteSource _ } as delete) ->
        let temporaryAliases = temporarySources delete.Ctes delete.From delete.Joins
        let targets = delete.Targets |> List.filter (fun name -> not (temporaryAliases.ContainsKey(name.ToLowerInvariant())))
        if targets.IsEmpty then None
        else Some(Delete { delete with Targets = targets })
    | Update update when not update.Joins.IsEmpty ->
        let temporary = temporarySources update.Ctes (FromTable update.From) update.Joins
        let isTemporary (assignment: Assignment) =
            match assignment.Table with
            | Some owner -> temporary.ContainsKey(owner.ToLowerInvariant())
            | None ->
                temporary |> Map.exists (fun _ table ->
                    table.Columns |> List.exists (fun column -> column.Name.Equals(assignment.Column, StringComparison.OrdinalIgnoreCase)))
        let assignments = update.Assignments |> List.filter (isTemporary >> not)
        if assignments.IsEmpty then None
        else Some(Update { update with Assignments = assignments })
    | _ -> None

let private executeTemporaryStatement (action: TemporaryAction option) dbName (session: Session) stmt =
    let start session =
        beginTransaction ImplicitTrackedTransaction (pendingTransactionCharacteristics session) (configuredReadOnly session) session
    let writePlan = if action.IsNone then permanentTemporaryOverlayWrite session dbName stmt else None
    match writePlan with
    | None when not (isInsertSourceStatement stmt) ->
        let session =
            if session.Tx.IsNone && autocommitDisabled session && action.IsNone && isDataChangeStatement stmt then start session
            else session
        executeWithTemporaryCatalog action session stmt
    | plan ->
        let publish = session.Tx.IsNone && not (autocommitDisabled session)
        let mutable working = if session.Tx.IsNone then start session else session
        try
            let executed, result =
                let access =
                    if plan.IsNone then Ok()
                    elif working.Tx |> Option.exists _.ReadOnly then Error(1792, "Cannot execute statement in a READ ONLY transaction")
                    else checkSessionAccess working working.Store (requiredPrivilegesForStatement working working.Store dbName stmt)
                match access with
                | Error(code, message) -> working, Err(code, message)
                | Ok () ->
                    working <- startTransactionStatement working
                    match plan, working.Tx with
                    | Some(InsertSelect(target, _, _, _, _) | ReplaceSelect(target, _, _)), Some transaction
                        when usesLockingInsertSources transaction stmt ->
                        let database, table = splitQualified dbName target
                        working <- bindCurrentMutationTarget working transaction database table
                    | _ -> ()
                    match plan with
                    | Some statement -> working <- prepareTransactionWrite (Some working.TemporaryCatalog) statement working |> fst
                    | None -> ()
                    executeWithTemporaryCatalog action working stmt
            working <- executed
            if publish then
                match terminalErrorInfo result with
                | Some _ -> rollbackSession executed, result
                | None -> commitSessionWithValidation true true executed, result
            else
                syncTransactionView executed, result
        with _ ->
            if publish then rollbackSession working |> ignore
            reraise ()

let private executeParsedWithTemporaryActionCore (action: TemporaryAction option) (session: Session) (stmt: Statement) =
    let dbName = session.Database |> Option.defaultValue defaultDatabase
    let usesTemporary = action.IsSome || statementUsesTemporary session.TemporaryCatalog dbName stmt
    let beforeKeys = temporaryKeys session.TemporaryCatalog
    let changesView = match stmt with CreateView _ | DropView _ -> true | _ -> false
    let implicitCommit = causesImplicitCommit stmt && (not usesTemporary || changesView)

    let statementAccesses session =
        let createdTemporaryTargets =
            if action = Some CreateTemporary then
                temporaryTargets dbName action stmt
                |> List.map (fun (db, table) -> CatalogOverlay.tableKey db table)
                |> Set.ofList
            else
                Set.empty
        let permanentViewTargets =
            match stmt with
            | CreateView view -> [ view.Name ]
            | DropView(names, _) -> names
            | _ -> []
        let temporaryCatalog =
            permanentViewTargets
            |> List.fold (fun catalog name ->
                let database, table = splitQualified dbName name
                CatalogOverlay.setTable catalog database table None) session.TemporaryCatalog
        TableLocks.accessesForStatement
            (Session.currentStore session)
            temporaryCatalog
            dbName
            stmt
        |> List.filter (fun access ->
            not (Set.contains (CatalogOverlay.tableKey access.Database access.Table) createdTemporaryTargets))

    let executed, result =
        if mixesTemporaryAndPermanentRenames dbName beforeKeys stmt then
            session, Err(1105, "RENAME TABLE cannot mix temporary and permanent tables")
        elif implicitCommit && xaAssociation session |> Option.isSome then
            let state = xaAssociation session |> Option.map (snd >> xaStateName) |> Option.defaultValue "NON-EXISTING"
            session, xaRmFail state
        elif implicitCommit && insideFunctionOrTrigger session then
            session, Err(1422, "Explicit or implicit commit is not allowed in stored function or trigger.")
        elif usesTemporary && xaAssociation session |> Option.isSome then
            session, Err(4091, "XA: Temporary tables cannot be accessed inside XA transactions when xa_detach_on_prepare=ON")
        elif usesTemporary then
            let session = if implicitCommit then commitSession session else session
            if implicitCommit then TableLocks.releaseExplicit session.Store session.ConnectionId
            executeWithTemporaryStatementAccess session (statementAccesses session) (fun () ->
                executeTemporaryStatement action dbName session stmt)
        elif implicitCommit then
            let session = commitSession session
            TableLocks.releaseExplicit session.Store session.ConnectionId

            let executeWithDatabaseLocks () =
                if changesCatalogMembership stmt then
                    executeParsedCoreUnderLock session stmt
                else
                    Storage.withDatabaseLocks
                        (lockWaitTimeout session)
                        session.Store
                        (implicitCommitDatabases dbName stmt)
                        (fun () -> executeParsedCoreUnderLock session stmt)

            let executeWithMetadataLocks () =
                // Resolve statement access before publication locks, including DDL that only reads a dependency.
                TableLocks.withMetadataWrite
                    (metadataLockWaitTimeout session)
                    session.Store
                    session.ConnectionId
                    (metadataWriteTargets dbName stmt)
                    (statementAccesses session)
                    executeWithDatabaseLocks
                |> lockedExecutionResult session

            match stmt with
            | CreateTableAs(name, _, _, _) ->
                executeWithGlobalWriteAccess session (fun () ->
                    DynamicScope.withValue creatingTable (Some(splitQualified dbName name |> snd)) executeWithMetadataLocks)
            | _ -> executeWithGlobalWriteAccess session executeWithMetadataLocks
        else
            let session =
                if session.Tx.IsNone && autocommitDisabled session && startsTransaction stmt then
                    beginTransaction
                        ImplicitTrackedTransaction
                        (pendingTransactionCharacteristics session)
                        (configuredReadOnly session)
                        session
                else
                    session

            let execution =
                if session.Tx.IsSome || not (startsTransaction stmt) then RunDirectly
                else autocommitExecution session dbName stmt

            match execution with
            | RunDirectly -> executeParsedCore session stmt
            | TrackStatement | LockSingleScan ->
                let mutable working =
                    beginTransaction
                        ImplicitTrackedTransaction
                        (pendingTransactionCharacteristics session)
                        (configuredReadOnly session)
                        session

                let executeAutocommit () =
                    try
                        let executed, result = executeParsedCoreUnderLock working stmt
                        working <- executed

                        match terminalErrorInfo result with
                        | Some _ -> rollbackSession executed, result
                        | None ->
                            // The locking scan protects its only SQL source.
                            // Unrelated commits cannot invalidate that scan.
                            commitSessionWithValidation true (execution <> LockSingleScan) executed, result
                    with _ ->
                        rollbackSession working |> ignore
                        reraise ()

                executeWithStatementAccess session (statementAccesses session) executeAutocommit

    let executed =
        match stmt, result with
        | DropDatabase(name, _), Affected _ when executed.Database |> Option.exists (fun selected -> selected.Equals(name, StringComparison.OrdinalIgnoreCase)) ->
            { executed with Database = None } |> Session.refreshDatabaseCharacterVariables
        | AlterDatabase(target, _, _), Affected _ when
            executed.Database |> Option.exists (fun selected -> target |> Option.forall (fun name -> selected.Equals(name, StringComparison.OrdinalIgnoreCase))) ->
            Session.refreshDatabaseCharacterVariables executed
        | _ -> executed
    TableHandler.invalidate session stmt executed result, result

let private executeParsedWithTemporaryActionInFunctionDatabase database action session stmt =
    Executor.withSynchronousFunctionDatabase database (fun () ->
        executeParsedWithTemporaryActionCore action session stmt)

let private executeParsedWithFunctionDatabase database session stmt =
    match stmt with
    | SetVariables assignments ->
        Executor.withSynchronousFunctionDatabase database (fun () ->
            InformationSchema.recordCommand session.StatusCounters InformationSchema.StatusCommand.setOption
            let session, result = executeVariableSet session assignments
            { session with LastResultColumnMetadata = [] }, result)
    | _ -> executeParsedWithTemporaryActionInFunctionDatabase database None session stmt

let private executeParsedWithTemporaryAction action session stmt =
    executeParsedWithTemporaryActionInFunctionDatabase session.Database action session stmt

let private executeParsed session stmt =
    executeParsedWithFunctionDatabase session.Database session stmt

let private parsedStatementCapacity = 16384
let private parsedStatementCandidateCapacity = parsedStatementCapacity * 2
let private cacheableSqlLength = 512

let private parsedStatements =
    BoundedConcurrentCache<struct (Parser.ParserOptions * string), Statement>(parsedStatementCapacity)

let private parsedStatementCandidateSlots =
    Array.zeroCreate<int64> parsedStatementCandidateCapacity

let private isRepeatedStatement (options: Parser.ParserOptions) (sql: string) =
    // The fingerprint only decides admission. Cache lookups still use the
    // complete SQL and mode, so slot collisions cannot select the wrong AST.
    let fingerprint = HashCode.Combine(options, StringComparer.Ordinal.GetHashCode sql)
    let slot = fingerprint &&& (parsedStatementCandidateCapacity - 1)
    let marker = int64 (uint32 fingerprint) + 1L
    System.Threading.Interlocked.Exchange(&parsedStatementCandidateSlots.[slot], marker) = marker

let private parseStatement (options: Parser.ParserOptions) (sql: string) =
    let key = struct (options, sql)

    match parsedStatements.TryGetValue key with
    | true, statement -> Result.Ok statement
    | false, _ ->
        match Parser.parseWithOptions options sql with
        | Result.Ok statement as parsed ->
            let cacheable =
                sql.Length <= cacheableSqlLength
                && isRepeatedStatement options sql

            if cacheable then
                parsedStatements.TryAdd(key, statement) |> ignore

            parsed
        | Result.Error _ as error -> error

let private resolveMissingFunctionDatabase selectedDatabase parserOptions sql result =
    let prefix, suffix = "FUNCTION ", " does not exist"
    let resolvesFunctionNames = function
        | Select _ | Union _ | CreateTableAs _ | CreateView _
        | Insert _ | InsertSelect _
        | Replace _ | ReplaceSelect _ | ReplaceSet _
        | Update _ | Delete _ | Do _ | SetVariables _ -> true
        | _ -> false
    match result with
    | Err(1305, message) when
        message.StartsWith(prefix, StringComparison.Ordinal)
        && message.EndsWith(suffix, StringComparison.Ordinal) ->
        let name = message.Substring(prefix.Length, message.Length - prefix.Length - suffix.Length)
        let resolvesUnqualifiedFunction =
            if name.Contains('.') then false
            else
                match parseStatement parserOptions sql with
                | Ok statement -> resolvesFunctionNames statement
                | Error _ -> sql.TrimStart().StartsWith("SET ", StringComparison.OrdinalIgnoreCase)
        match selectedDatabase with
        | Some database when resolvesUnqualifiedFunction ->
            Err(1305, sprintf "FUNCTION %s.%s does not exist" database name)
        | None when resolvesUnqualifiedFunction ->
            // MySQL records one condition during resolution and one terminal error.
            Diagnostics.error 1046 "No database selected"
            Err(1046, "No database selected")
        | _ -> result
    | _ -> result

let private executeStatement (session: Session) (normalizedSql: string) (parserSql: string) : Session * QueryResult =
    let parserOptions = parserOptionsForSession session

    let action, parsedSql =
        if Regex.IsMatch(normalizedSql, @"^\s*CREATE\s+TEMPORARY\s+TABLE\b", RegexOptions.IgnoreCase) then
            Some CreateTemporary, Regex.Replace(normalizedSql, @"^(\s*CREATE\s+)TEMPORARY\s+", "$1", RegexOptions.IgnoreCase)
        elif Regex.IsMatch(normalizedSql, @"^\s*DROP\s+TEMPORARY\s+TABLE\b", RegexOptions.IgnoreCase) then
            Some DropTemporary, Regex.Replace(normalizedSql, @"^(\s*DROP\s+)TEMPORARY\s+", "$1", RegexOptions.IgnoreCase)
        else
            None, parserSql

    match parseStatement parserOptions parsedSql with
    | Result.Ok stmt ->
        emitParseWarnings stmt
        executeParsedWithTemporaryAction action session stmt
    | Result.Error detail -> { session with LastResultColumnMetadata = [] }, parserError parserSql detail

type private CompletionDirective =
    | UseCompletionDefault
    | EnableCompletion
    | DisableCompletion

type private TransactionCompletion =
    { Chain: CompletionDirective
      Release: CompletionDirective }

/// One closed representation keeps direct and prepared execution from
/// recognizing different command sets.
type private Probe =
    | SetAutocommit of value: string
    | SetTransactionIsolation of scope: TransactionIsolationScope * level: string
    | SetTransactionAccess of sessionScope: bool * readOnly: bool
    | SetRoleStatement
    | SetDefaultRoleStatement
    | SetCharacterSet of charset: string
    | SetPassword of user: string option * change: PasswordChange
    | SetVar
    | RollbackTo of savepoint: string
    | Begin of readOnly: bool option * consistentSnapshot: bool
    | Commit of completion: TransactionCompletion
    | Rollback of completion: TransactionCompletion
    | Savepoint of name: string
    | Release of name: string
    | Use of dbName: string
    | ShowVariables of isGlobal: bool
    | ShowStatus of isGlobal: bool
    | ShowEngines
    | ShowEngineInnodbStatus
    | ShowPlugins
    | ShowBinaryLogs
    | ShowBinaryLogStatus
    | ShowReplicaStatus
    | MaintainTables of operation: string * tables: string list
    | MaintainPartitions of operation: string * table: string * partitions: string list option
    | ShowOpenTables of db: string option * pattern: string option
    | ShowCreateDatabase of name: string * ifNotExists: bool
    | ShowCharset
    | ShowProcesslist of full: bool
    | ShowTriggers of db: string option
    | ShowEvents of db: string option
    | ShowRoutineStatus of kind: string
    | Kill of queryOnly: bool * id: int64
    | AlterKeysNoop of table: string
    | ShowConditions of errorsOnly: bool
    | ShowMessageCount of isError: bool
    | ShowDatabases
    | ShowTableStatus
    | ShowTables
    | ShowCreate of name: string
    | ShowCreateView of name: string
    | ShowCreateTrigger of name: string
    | ShowColumns of full: bool * name: string * dbOverride: string option
    | Describe of name: string
    | ShowIndex of name: string * dbOverride: string option
    | ShowCollation
    | ShowGrants of user: string option * usingRoles: string option
    | ShowCreateUser of user: string
    | ShowCreateProgram of kind: string * name: string
    | ShowPrivileges
    | FlushPrivileges
    | FlushUserResources
    | FlushStatus
    | FlushTables
    | FlushOptimizerCosts
    | FlushLogs
    | LockTables
    | UnlockTables

let private probeUsesSqlSelectLimit = function
    | ShowVariables _
    | ShowStatus _
    | ShowEngines
    | ShowPlugins
    | ShowOpenTables _
    | ShowCharset
    | ShowTriggers _
    | ShowEvents _
    | ShowRoutineStatus _
    | ShowDatabases
    | ShowTableStatus
    | ShowTables
    | ShowColumns _
    | Describe _
    | ShowIndex _
    | ShowCollation -> true
    | _ -> false

let private applyProbeSelectLimit session probe result =
    match result, sqlSelectLimit session with
    | ResultSet(columns, rows), Some limit when probeUsesSqlSelectLimit probe ->
        ResultSet(columns, List.truncate (int (min limit (uint64 Int32.MaxValue))) rows)
    | _ -> result

let private probeResultMetadata session probe result =
    let text length =
        { textResultMetadata session with
            ColumnLength = length
            Flags = NotNullFlag
            Decimals = 31uy }

    let unsignedInteger typeId length notNull =
        { Value.columnMetadata typeId with
            ColumnLength = length
            Flags =
                UnsignedFlag
                ||| BinaryFlag
                ||| NumFlag
                ||| (if notNull then NotNullFlag else 0us)
            CollationId = Some Collation.binaryId }

    let columnDefinitions name dbOverride =
        let database, table = splitQualified (session.Database |> Option.defaultValue defaultDatabase) name
        let database = dbOverride |> Option.map stripIdentifierQuotes |> Option.defaultValue database
        let temporary = CatalogOverlay.containsTable session.TemporaryCatalog database table
        let metadata = completeResultMetadata session result []

        match result with
        | ResultSet(columns, _) ->
            List.map2 (fun name column ->
                if name <> "Key" then column
                else
                    { column with
                        TypeId = if temporary then TypeVarString else TypeString
                        ColumnLength = 12u
                        Flags = NotNullFlag ||| (if temporary then 0us else BinaryFlag ||| EnumFlag ||| NoDefaultValueFlag)
                        Decimals = 0uy }) columns metadata
        | _ -> metadata

    match probe with
    | ShowColumns(_, name, dbOverride) -> columnDefinitions name dbOverride
    | Describe name -> columnDefinitions name None
    | ShowIndex _ ->
        let indexText length flags =
            { textResultMetadata session with ColumnLength = length; Flags = flags }
        let indexNumber typeId length flags =
            { Value.columnMetadata typeId with
                ColumnLength = length
                Flags = flags ||| NumFlag
                CollationId = Some Collation.binaryId }
        [ indexText 256u 0us
          indexNumber TypeLong 2u NotNullFlag
          indexText 256u 0us
          indexNumber TypeLong 10u (NotNullFlag ||| UnsignedFlag ||| NoDefaultValueFlag)
          indexText 256u 0us
          indexText 4u 0us
          indexNumber TypeLongLong 21u 0us
          indexNumber TypeLongLong 21u 0us
          indexNumber TypeNull 0u BinaryFlag
          indexText 12u NotNullFlag
          indexText 44u (NotNullFlag ||| BinaryFlag)
          indexText 32u NotNullFlag
          indexText 8192u (NotNullFlag ||| BinaryFlag ||| NoDefaultValueFlag)
          indexText 12u NotNullFlag
          { indexText UInt32.MaxValue (BlobFlag ||| BinaryFlag) with TypeId = TypeBlob } ]
    | ShowConditions _ -> [ text 28u; unsignedInteger TypeLong 5u true; text 2048u ]
    | ShowMessageCount _ -> [ unsignedInteger TypeLongLong 21u false ]
    | _ -> completeResultMetadata session result []

let private probeCausesImplicitCommit = function
    | SetPassword _
    | MaintainTables _
    | MaintainPartitions _
    | AlterKeysNoop _
    | FlushPrivileges
    | FlushUserResources
    | FlushStatus
    | FlushTables
    | FlushOptimizerCosts
    | FlushLogs
    | LockTables
    | UnlockTables -> true
    | _ -> false

let private probeForbiddenInFunctionOrTrigger probe =
    probeCausesImplicitCommit probe
    || (match probe with
        | SetAutocommit _
        | Begin _
        | Commit _
        | Rollback _
        | RollbackTo _
        | Savepoint _
        | Release _ -> true
        | _ -> false)

let private beginProbeExecution session probe =
    match probe with
    | LockTables
    | UnlockTables -> session
    | _ when probeCausesImplicitCommit probe -> commitSession session
    | _ -> session

let private probeStatusCommand = function
    | SetAutocommit _
    | SetTransactionIsolation _
    | SetTransactionAccess _
    | SetCharacterSet _
    | SetVar -> Some InformationSchema.StatusCommand.setOption
    | SetRoleStatement -> Some InformationSchema.StatusCommand.setRole
    | SetDefaultRoleStatement -> Some InformationSchema.StatusCommand.alterUserDefaultRole
    | SetPassword _ -> Some InformationSchema.StatusCommand.setPassword
    | Begin _ -> Some InformationSchema.StatusCommand.beginTransaction
    | Commit _ -> Some InformationSchema.StatusCommand.commit
    | Rollback _ -> Some InformationSchema.StatusCommand.rollback
    | RollbackTo _ -> Some InformationSchema.StatusCommand.rollbackToSavepoint
    | Savepoint _ -> Some InformationSchema.StatusCommand.savepoint
    | Release _ -> Some InformationSchema.StatusCommand.releaseSavepoint
    | Use _ -> Some InformationSchema.StatusCommand.changeDatabase
    | ShowVariables _ -> Some InformationSchema.StatusCommand.showVariables
    | ShowStatus _ -> Some InformationSchema.StatusCommand.showStatus
    | ShowEngines -> Some InformationSchema.StatusCommand.showStorageEngines
    | ShowEngineInnodbStatus -> Some InformationSchema.StatusCommand.showEngineStatus
    | ShowPlugins -> Some InformationSchema.StatusCommand.showPlugins
    | ShowBinaryLogs -> Some InformationSchema.StatusCommand.showBinaryLogs
    | ShowBinaryLogStatus -> Some InformationSchema.StatusCommand.showBinaryLogStatus
    | ShowReplicaStatus -> Some InformationSchema.StatusCommand.showReplicaStatus
    | MaintainTables(operation, _)
    | MaintainPartitions(operation, _, _) ->
        match operation.ToUpperInvariant() with
        | "ANALYZE" -> Some InformationSchema.StatusCommand.analyze
        | "CHECK" -> Some InformationSchema.StatusCommand.check
        | "OPTIMIZE" -> Some InformationSchema.StatusCommand.optimize
        | "REPAIR" -> Some InformationSchema.StatusCommand.repair
        | _ -> None
    | ShowOpenTables _ -> Some InformationSchema.StatusCommand.showOpenTables
    | ShowCreateDatabase _ -> Some InformationSchema.StatusCommand.showCreateDatabase
    | ShowCharset -> Some InformationSchema.StatusCommand.showCharacterSets
    | ShowProcesslist _ -> Some InformationSchema.StatusCommand.showProcesslist
    | ShowTriggers _ -> Some InformationSchema.StatusCommand.showTriggers
    | ShowEvents _ -> Some InformationSchema.StatusCommand.showEvents
    | ShowRoutineStatus kind when kind.Equals("FUNCTION", StringComparison.OrdinalIgnoreCase) ->
        Some InformationSchema.StatusCommand.showFunctionStatus
    | ShowRoutineStatus _ -> Some InformationSchema.StatusCommand.showProcedureStatus
    | Kill _ -> Some InformationSchema.StatusCommand.kill
    | AlterKeysNoop _ -> Some InformationSchema.StatusCommand.alterTable
    | ShowConditions true -> Some InformationSchema.StatusCommand.showErrors
    | ShowConditions false -> Some InformationSchema.StatusCommand.showWarnings
    | ShowMessageCount _ -> Some InformationSchema.StatusCommand.select
    | ShowDatabases -> Some InformationSchema.StatusCommand.showDatabases
    | ShowTableStatus -> Some InformationSchema.StatusCommand.showTableStatus
    | ShowTables -> Some InformationSchema.StatusCommand.showTables
    | ShowCreate _
    | ShowCreateView _ -> Some InformationSchema.StatusCommand.showCreateTable
    | ShowCreateTrigger _ -> Some InformationSchema.StatusCommand.showCreateTrigger
    | ShowColumns _
    | Describe _ -> Some InformationSchema.StatusCommand.showFields
    | ShowIndex _ -> Some InformationSchema.StatusCommand.showIndexes
    | ShowCollation -> Some InformationSchema.StatusCommand.showCollations
    | ShowGrants _ -> Some InformationSchema.StatusCommand.showGrants
    | ShowCreateUser _ -> Some InformationSchema.StatusCommand.showCreateUser
    | ShowCreateProgram(kind, _) when kind.Equals("FUNCTION", StringComparison.OrdinalIgnoreCase) ->
        Some InformationSchema.StatusCommand.showCreateFunction
    | ShowCreateProgram _ -> Some InformationSchema.StatusCommand.showCreateProcedure
    | ShowPrivileges -> Some InformationSchema.StatusCommand.showPrivileges
    | FlushPrivileges
    | FlushUserResources
    | FlushStatus
    | FlushTables
    | FlushOptimizerCosts
    | FlushLogs -> Some InformationSchema.StatusCommand.flush
    | LockTables -> Some InformationSchema.StatusCommand.lockTables
    | UnlockTables -> Some InformationSchema.StatusCommand.unlockTables

let private completionDirective (present: Group) (negated: Group) =
    if not present.Success then
        UseCompletionDefault
    elif negated.Success then
        DisableCompletion
    else
        EnableCompletion

let private (|RegexMatch|_|) (regex: Regex) input =
    let matched = regex.Match input
    if matched.Success then Some matched else None

let private capture (index: int) (matched: Match) = matched.Groups.[index].Value

let private hasCapture (index: int) (matched: Match) = matched.Groups.[index].Success

let private tryCapture (index: int) (matched: Match) : string option =
    if hasCapture index matched then Some(capture index matched) else None

let private tryTransactionCompletion command =
    let matched = transactionCompletion.Match command

    if not matched.Success then
        None
    else
        let completion =
            { Chain = completionDirective matched.Groups.["chain"] matched.Groups.["noChain"]
              Release = completionDirective matched.Groups.["release"] matched.Groups.["noRelease"] }

        match completion.Chain, completion.Release with
        | EnableCompletion, EnableCompletion -> None
        | _ when matched.Groups.["command"].Value.Equals("COMMIT", StringComparison.OrdinalIgnoreCase) -> Some(Commit completion)
        | _ -> Some(Rollback completion)

let private queryKeywords = [| "SELECT"; "INSERT"; "UPDATE"; "DELETE"; "REPLACE"; "WITH"; "DO"; "CALL" |]

/// Statements that the grammar always handles. No probe starts with these
/// words, and matching every pattern costs more than parsing a point query.
let private startsWithQueryKeyword (command: string) =
    let isWord (keyword: string) =
        command.StartsWith(keyword, StringComparison.OrdinalIgnoreCase)
        && (command.Length = keyword.Length || not (Char.IsLetterOrDigit command.[keyword.Length] || command.[keyword.Length] = '_'))

    queryKeywords |> Array.exists isWord

let private tryProbe (parserOptions: Parser.ParserOptions) (sql: string) : Probe option =
    let command = sql.TrimStart()

    if startsWithQueryKeyword command then None else

    let completion = tryTransactionCompletion command

    match sql, command with
    | RegexMatch setAutocommit matched, _ -> Some(SetAutocommit(capture 1 matched))
    | RegexMatch setTransactionIsolation matched, _ ->
        let scope =
            match (capture 1 matched).ToUpperInvariant() with
            | "SESSION" -> SessionIsolation
            | "GLOBAL" -> GlobalIsolation
            | _ -> NextTransactionIsolation

        Some(SetTransactionIsolation(scope, capture 2 matched))
    | RegexMatch setTransactionAccess matched, _ ->
        Some(
            SetTransactionAccess(
                hasCapture 1 matched,
                (capture 2 matched).Equals("ONLY", StringComparison.OrdinalIgnoreCase)
            )
        )
    | RegexMatch setCharacterSet matched, _ -> Some(SetCharacterSet(capture 1 matched))
    | RegexMatch alterCurrentUserPasswordRe matched, _ ->
        passwordCapture parserOptions matched 1
        |> Option.map (fun password ->
            SetPassword(
                None,
                { Plugin = None
                  Credential = PlaintextPassword password
                  CurrentPassword = tryCapture 2 matched |> Option.bind (fun _ -> passwordCapture parserOptions matched 2) }
            ))
    | RegexMatch setPasswordRe matched, _ ->
        passwordCapture parserOptions matched 2
        |> Option.map (fun password ->
            SetPassword(
                tryCapture 1 matched,
                { Plugin = None
                  Credential = PlaintextPassword password
                  CurrentPassword = tryCapture 3 matched |> Option.bind (fun _ -> passwordCapture parserOptions matched 3) }
            ))
    | _, RegexMatch setDefaultRoleStatement _ -> Some SetDefaultRoleStatement
    | _, RegexMatch setRoleStatement _ -> Some SetRoleStatement
    | _, _ when command.StartsWith("SET ", StringComparison.OrdinalIgnoreCase) -> Some SetVar
    | RegexMatch rollbackToSavepointStmt matched, _ -> Some(RollbackTo(capture 2 matched))
    | _, RegexMatch beginTx matched ->
        let access =
            matched.Groups["access"].Captures
            |> Seq.cast<Capture>
            |> Seq.map (fun capture -> capture.Value.Equals("ONLY", StringComparison.OrdinalIgnoreCase))
            |> Set.ofSeq |> Set.toList
        match access with
        | [] | [ _ ] -> Some(Begin(List.tryHead access, matched.Groups["snapshot"].Success))
        | _ -> None
    | _, _ when completion.IsSome -> completion
    | RegexMatch savepointStmt matched, _ -> Some(Savepoint(capture 1 matched))
    | RegexMatch releaseSavepointStmt matched, _ -> Some(Release(capture 1 matched))
    | _, _ when command.StartsWith("USE ", StringComparison.OrdinalIgnoreCase) ->
        Some(Use(command.Substring(4).Trim().Trim('`')))
    | RegexMatch showVariablesRe matched, _ ->
        let scope = capture 1 matched
        Some(ShowVariables(scope.Trim().ToUpperInvariant() = "GLOBAL"))
    | RegexMatch showStatusRe matched, _ ->
        let isGlobal = tryCapture 1 matched |> Option.exists (_.Equals("GLOBAL", StringComparison.OrdinalIgnoreCase))
        Some(ShowStatus isGlobal)
    | RegexMatch showEnginesRe _, _ -> Some ShowEngines
    | RegexMatch showEngineInnodbStatusRe _, _ -> Some ShowEngineInnodbStatus
    | RegexMatch showPluginsRe _, _ -> Some ShowPlugins
    | RegexMatch showBinaryLogsRe _, _ -> Some ShowBinaryLogs
    | RegexMatch showBinaryLogStatusRe _, _ -> Some ShowBinaryLogStatus
    | RegexMatch showReplicaStatusRe _, _ -> Some ShowReplicaStatus
    | RegexMatch maintenanceTableRe matched, _ ->
        let tables = (capture 2 matched).Split(',') |> Array.map _.Trim() |> Array.toList
        Some(MaintainTables((capture 1 matched).ToLowerInvariant(), tables))
    | RegexMatch partitionMaintenanceRe _, _ ->
        match Parser.parsePartitionMaintenanceWithOptions parserOptions sql with
        | Ok(table, operation, partitions) -> Some(MaintainPartitions(operation, table, partitions))
        | Error _ -> None
    | RegexMatch showOpenTablesRe matched, _ ->
        Some(
            ShowOpenTables(
                tryCapture 1 matched |> Option.map stripIdentifierQuotes,
                tryCapture 2 matched
            )
        )
    | RegexMatch showCreateDatabaseRe matched, _ -> 
        Some(ShowCreateDatabase(stripIdentifierQuotes (capture 2 matched), hasCapture 1 matched))
    | RegexMatch showCharsetRe _, _ -> Some ShowCharset
    | RegexMatch showPrivilegesRe _, _ -> Some ShowPrivileges
    | RegexMatch showCreateUserRe matched, _ -> Some(ShowCreateUser(capture 1 matched))
    | RegexMatch showCreateProgramRe matched, _ ->
        Some(ShowCreateProgram((capture 1 matched).ToUpperInvariant(), capture 2 matched))
    | RegexMatch showCreateTriggerRe matched, _ -> Some(ShowCreateTrigger(capture 1 matched))
    | RegexMatch showGrantsRe matched, _ ->
        Some(ShowGrants(tryCapture 1 matched, tryCapture 2 matched))
    | RegexMatch flushPrivilegesRe _, _ -> Some FlushPrivileges
    | RegexMatch flushUserResourcesRe _, _ -> Some FlushUserResources
    | RegexMatch flushStatusRe _, _ -> Some FlushStatus
    | RegexMatch flushTablesRe _, _ -> Some FlushTables
    | RegexMatch flushOptimizerCostsRe _, _ -> Some FlushOptimizerCosts
    | RegexMatch flushLogsRe _, _ -> Some FlushLogs
    | RegexMatch lockTablesRe _, _ -> Some LockTables
    | RegexMatch unlockTablesRe _, _ -> Some UnlockTables
    | RegexMatch showProcesslistRe matched, _ -> Some(ShowProcesslist(hasCapture 1 matched))
    | RegexMatch showTriggersRe matched, _ ->
        Some(ShowTriggers(tryCapture 1 matched |> Option.map stripIdentifierQuotes))
    | RegexMatch showEventsRe matched, _ ->
        Some(ShowEvents(tryCapture 1 matched |> Option.map stripIdentifierQuotes))
    | RegexMatch showRoutineStatusRe matched, _ -> Some(ShowRoutineStatus((capture 1 matched).ToUpperInvariant()))
    | RegexMatch killRe matched, _ ->
        let id =
            match Int64.TryParse(capture 2 matched) with
            | true, value -> value
            | false, _ -> Int64.MaxValue

        Some(Kill((capture 1 matched).ToUpperInvariant() = "QUERY", id))
    | RegexMatch alterKeysRe matched, _ -> Some(AlterKeysNoop(stripIdentifierQuotes (capture 1 matched)))
    | RegexMatch showCountWarningsRe _, _ -> Some(ShowMessageCount false)
    | RegexMatch showCountErrorsRe _, _ -> Some(ShowMessageCount true)
    | RegexMatch showWarningsRe _, _ -> Some(ShowConditions false)
    | RegexMatch showErrorsRe _, _ -> Some(ShowConditions true)
    | _, _ when command.StartsWith("SHOW DATABASES", StringComparison.OrdinalIgnoreCase) -> Some ShowDatabases
    | _, _ when command.StartsWith("SHOW TABLE STATUS", StringComparison.OrdinalIgnoreCase) -> Some ShowTableStatus
    | _, _ when command.StartsWith("SHOW COLLATION", StringComparison.OrdinalIgnoreCase) -> Some ShowCollation
    | _, _
        when command.StartsWith("SHOW TABLES", StringComparison.OrdinalIgnoreCase)
             || command.StartsWith("SHOW FULL TABLES", StringComparison.OrdinalIgnoreCase) ->
        Some ShowTables
    | RegexMatch showCreateViewRe matched, _ -> Some(ShowCreateView(capture 1 matched))
    | RegexMatch showCreateTableRe matched, _ -> Some(ShowCreate(capture 1 matched))
    | RegexMatch showColumnsRe matched, _ ->
        Some(ShowColumns(hasCapture 1 matched, capture 2 matched, tryCapture 4 matched))
    | RegexMatch describeRe matched, _ -> Some(Describe(capture 1 matched))
    | RegexMatch showIndexRe matched, _ ->
        Some(ShowIndex(capture 1 matched, tryCapture 3 matched))
    | _ -> None

let private acquireTableLockList kind (session: Session) requested =
    let database = session.Database |> Option.defaultValue defaultDatabase
    let initialAccesses =
        match kind with
        | TableLocks.LockList -> TableLocks.explicitAccesses
        | TableLocks.FlushList -> TableLocks.flushAccesses

    let timeout = metadataLockWaitTimeout session
    let started = Stopwatch.GetTimestamp()
    let remaining () = max TimeSpan.Zero (timeout - Stopwatch.GetElapsedTime started)
    let release () = TableLocks.releaseExplicit session.Store session.ConnectionId

    let rec acquire () =
        let retry () =
            if remaining () = TimeSpan.Zero then
                session, Err(1205, "Lock wait timeout exceeded; try restarting transaction")
            else
                acquire ()

        let planIsCurrent = TableLocks.explicitDependenciesUnchanged kind session.Store
        match initialAccesses session.Store session.TemporaryCatalog database requested with
        | Error(code, message) -> session, Err(code, message)
        | Ok accesses ->
            let privileges =
                accesses
                |> List.collect (fun table ->
                    match table.ReferenceName with
                    | None -> []
                    | Some _ ->
                        [ "LOCK TABLES", Auth.OnTable(table.Database, table.Table)
                          "SELECT", Auth.OnTable(table.Database, table.Table) ])

            match checkSessionAccess session session.Store privileges with
            | Error(code, message) -> session, Err(code, message)
            | Ok() ->
                match TableLocks.acquireExplicitRechecking (remaining ()) session.Store session.ConnectionId accesses planIsCurrent with
                | Error(code, message) -> session, Err(code, message)
                | Ok TableLocks.ExplicitPlanChanged -> retry ()
                | Ok TableLocks.ExplicitAcquired ->
                    // The granted locks pin these names while they are reopened against the live catalog.
                    let reopened =
                        try
                            TableLocks.reopenExplicitAccesses kind session.Store session.TemporaryCatalog database requested
                        with _ ->
                            release ()
                            reraise ()

                    match reopened with
                    | Ok current when current = accesses ->
                        let readTransactional = accesses |> List.exists (fun access -> access.Mode = TableLocks.ReadAccess)
                        let wroteTransactional = accesses |> List.exists (fun access -> access.Mode = TableLocks.WriteAccess)
                        Session.trackExplicitTableLocks readTransactional wroteTransactional session, Affected 0UL
                    | Ok _ ->
                        release ()
                        retry ()
                    | Error(code, message) ->
                        release ()
                        session, Err(code, message)

    acquire ()

let private acquireExplicitTableAccesses session requested =
    let session = commitSession session
    TableLocks.releaseExplicit session.Store session.ConnectionId
    acquireTableLockList TableLocks.LockList session requested

let private acquireExplicitTableLocks session sql =
    match Parser.parseTableLocksWithOptions (parserOptionsForSession session) sql with
    | Error detail -> session, parserError sql detail
    | Ok requested -> acquireExplicitTableAccesses session requested

let private acquireFlushTableLocks session sql =
    match Parser.parseFlushTableLocksWithOptions (parserOptionsForSession session) sql with
    | Error detail -> session, parserError sql detail
    | Ok requested -> acquireTableLockList TableLocks.FlushList session requested

let private acquireGlobalFlushReadLock session =
    match
        TableLocks.acquireGlobalRead
            (metadataLockWaitTimeout session)
            session.Store
            session.ConnectionId
    with
    | Ok() -> session, Affected 0UL
    | Error(code, message) -> session, Err(code, message)

let private resolveCompletionDirective defaultValue = function
    | UseCompletionDefault -> defaultValue
    | EnableCompletion -> true
    | DisableCompletion -> false

let private applyTransactionCompletion completion readOnly isolation (characteristics: string) session =
    let defaultChain, defaultRelease =
        match session.Variables |> Map.tryFind "completion_type" |> Option.flatten with
        | Some "CHAIN" -> true, false
        | Some "RELEASE" -> false, true
        | _ -> false, false

    let session =
        if resolveCompletionDirective defaultChain completion.Chain then
            // A chained transaction preserves isolation and access mode. A
            // request to pin the read view applies only to the original BEGIN.
            let pending = isolation |> Option.orElse session.PendingTransactionIsolation
            let characteristics =
                characteristics
                    .Replace("START TRANSACTION WITH CONSISTENT SNAPSHOT,", "START TRANSACTION", StringComparison.Ordinal)
                    .Replace("START TRANSACTION WITH CONSISTENT SNAPSHOT;", "START TRANSACTION;", StringComparison.Ordinal)
            beginTransaction ExplicitTrackedTransaction characteristics readOnly { session with PendingTransactionIsolation = pending }
        else
            session

    { session with
        CloseAfterReply = resolveCompletionDirective defaultRelease completion.Release }

let private finishOrdinaryTransaction completion finish (session: Session) =
    match xaAssociation session with
    | Some(_, state) -> session, xaRmFail (xaStateName state)
    | None ->
        let readOnly = session.Tx |> Option.exists _.ReadOnly
        let isolation = session.Tx |> Option.map _.Isolation
        let characteristics = session.TransactionTracking.Characteristics
        let ended = finish session
        applyTransactionCompletion completion readOnly isolation characteristics ended, Affected 0UL

let private storedCommentLiteral sqlMode (text: string) =
    let options = SqlMode.parserOptionsFor sqlMode
    let escaped =
        if options.NoBackslashEscapes then text.Replace("'", "''")
        else text.Replace("\\", "\\\\").Replace("'", "''").Replace("\r", "\\r").Replace("\n", "\\n")
    "'" + escaped + "'"

let private routineCharacteristics sqlMode dataAccess deterministic security comment =
    [ if dataAccess <> "CONTAINS SQL" then dataAccess
      if deterministic then "DETERMINISTIC"
      if security <> "DEFINER" then "SQL SECURITY " + security
      if comment <> "" then "COMMENT " + storedCommentLiteral sqlMode comment ]
    |> List.map (fun clause -> "\n    " + clause)
    |> String.concat ""

let private probeAcceptsFilter = function
    | ShowTables | ShowTableStatus | ShowDatabases | ShowColumns _ | ShowIndex _ | ShowCollation | ShowCharset
    | ShowVariables _ | ShowStatus _ | ShowTriggers _ | ShowEvents _ | ShowRoutineStatus _ | ShowOpenTables _ -> true
    | _ -> false

let private runProbe (session: Session) (sql: string) (probe: Probe) : Session * QueryResult =
    Functions.withIntervalTimeZone (sessionTimeZone session) <| fun () ->
    probe
    |> probeStatusCommand
    |> Option.iter (InformationSchema.recordCommand session.StatusCounters)

    let session =
        match probe with
        | ShowDatabases
        | ShowTableStatus
        | ShowTables
        | ShowOpenTables _
        | ShowCreateDatabase _
        | ShowCreate _
        | ShowCreateView _
        | ShowColumns _
        | Describe _
        | ShowIndex _ -> startTransactionStatement session
        | _ -> session

    match probe with
    | SetAutocommit "1" when xaAssociation session |> Option.isSome ->
        let state = xaAssociation session |> Option.map (snd >> xaStateName) |> Option.defaultValue "NON-EXISTING"
        session, xaRmFail state
    | SetAutocommit value -> handleSetAutocommit value session
    | SetTransactionIsolation(scope, level) ->
        match transactionIsolationOf level with
        | Error result -> session, result
        | Ok isolation ->
            let action = SetTransactionIsolationAction(scope, isolation)

            match validateSetAction session action with
            | Error result -> session, result
            | Ok() ->
                let updated = applySetAction session action
                let updated =
                    if scope = NextTransactionIsolation then
                        Session.setTransactionCharacteristics (pendingTransactionCharacteristics updated) updated
                    else
                        updated
                let names = if scope = SessionIsolation then [ "transaction_isolation" ] else []
                Session.trackSystemVariableAssignments (scope <> GlobalIsolation) names updated, Affected 0UL
    | SetTransactionAccess(sessionScope, readOnly) ->
        let value = if readOnly then "1" else "0"

        if sessionScope then
            let updated =
                { session with
                    Variables =
                        session.Variables
                        |> Map.add "transaction_read_only" (Some value)
                        |> Map.add "tx_read_only" (Some value) }

            Session.trackSystemVariableAssignments true [ "transaction_read_only"; "tx_read_only" ] updated, Affected 0UL
        else
            let updated = { session with PendingTransactionReadOnly = Some readOnly }
            let updated = Session.setTransactionCharacteristics (pendingTransactionCharacteristics updated) updated
            Session.trackSystemVariableAssignments true [] updated, Affected 0UL
    | SetRoleStatement ->
        match Parser.parseWithOptions (parserOptionsForSession session) sql with
        | Ok(SetRole _ as statement) -> applyRoleStatement session statement
        | _ -> session, parserError sql "Invalid SET ROLE statement"
    | SetDefaultRoleStatement ->
        match Parser.parseWithOptions (parserOptionsForSession session) sql with
        | Ok(SetDefaultRole _ as statement) -> applyRoleStatement session statement
        | _ -> session, parserError sql "Invalid SET DEFAULT ROLE statement"
    | SetCharacterSet charset ->
        let charset = Charset.canonicalName charset
        let collation = Charset.defaultCollationName charset

        match collation with
        | None -> session, Err(1115, sprintf "Unknown character set: '%s'" charset)
        | Some collation ->
            let updated = applyConnectionEncoding session charset (Collation.tryFind collation)
            Session.trackSystemVariableAssignments true connectionVariableNames updated, Affected 0UL
    | SetPassword(userOpt, change) ->
        // No FOR clause selects the session's authenticated account.
        let wanted = userOpt |> Option.map accountRefOf |> Option.defaultValue (accountOf session)
        let store = Session.currentStore session

        // MySQL's rule: changing your own password is free, anyone else's
        // needs CREATE USER — probes bypass `executeParsed`'s enforcement
        // gate, so this one carries its own check.
        let required = if Auth.sameAccount wanted (accountOf session) then [] else [ "CREATE USER", Auth.Global ]

        match
            checkSessionAccess session store required
            |> Result.bind (fun () -> Auth.setPasswordAs store (accountOf session) wanted change)
        with
        | Ok() -> { session with PasswordExpired = false }, Affected 0UL
        | Error(code, msg) -> session, Err(code, msg)
    | SetVar -> handleSet session sql
    | RollbackTo name -> rollbackToSavepoint name session
    | Begin(readOnly, consistentSnapshot) ->
        match xaAssociation session with
        | Some(_, state) -> session, xaRmFail (xaStateName state)
        | None ->
            let access = readOnly |> Option.defaultValue (configuredReadOnly session)
            let characteristics = explicitTransactionCharacteristics consistentSnapshot readOnly session
            TableLocks.releaseExplicit session.Store session.ConnectionId
            let started = beginTransaction ExplicitTrackedTransaction characteristics access session
            if not consistentSnapshot then started, Affected 0UL
            else
                let snapshot =
                    match started.Tx with
                    | Some tx when tx.Isolation = RepeatableRead ->
                        let seeded = startTransactionStatement started
                        seeded.Tx |> Option.iter (fun current -> Storage.pinConsistentReadView current.Snapshot current.BaseCatalog)
                        seeded
                    | _ ->
                        Diagnostics.warning 138 "InnoDB: WITH CONSISTENT SNAPSHOT was ignored because this phrase can only be used with REPEATABLE READ isolation level."
                        started
                snapshot, Affected 0UL
    | Commit completion -> finishOrdinaryTransaction completion commitSession session
    | Rollback completion -> finishOrdinaryTransaction completion rollbackSession session
    | Savepoint name -> savepoint name session
    | Release name -> releaseSavepoint name session
    | Use dbName ->
        let store = Session.currentStore session

        if not (Storage.databaseExists store dbName) then
            let code, msg = Storage.toMySqlError (Storage.NoSuchDatabase dbName)
            session, Err(code, msg)
        elif canSessionSeeDatabase session store dbName then
            Session.trackSchemaAssignment dbName ({ session with Database = Some dbName }), Affected 0UL
        else
            session, Err(1044, sprintf "Access denied for user '%s'@'%s' to database '%s'" session.User session.AccountHost dbName)
    | ShowVariables isGlobal -> session, handleShowVariables session isGlobal sql
    | ShowStatus isGlobal ->
        let connectionStatus: InformationSchema.ConnectionStatus =
            { CompressionAlgorithm = session.Compression |> Option.map Compression.Algorithm.name
              CompressionLevel = session.Compression |> Option.map Compression.Algorithm.level |> Option.defaultValue 0
              BytesReceived = Threading.Interlocked.Read(&session.TransportMetrics.BytesReceived)
              BytesSent = Threading.Interlocked.Read(&session.TransportMetrics.BytesSent)
              SslCipher = session.TlsCipher
              SslVersion = session.TlsVersion
              AuthenticationRsaPublicKeys = session.AuthenticationRsaPublicKeys }

        session,
        InformationSchema.showStatus
            isGlobal
            session.StatusCounters
            (Session.eventSchedulerEnabled session.Store)
            connectionStatus
            (likeSuffix sql)
        |> showResult
    | ShowEngines -> session, InformationSchema.showEngines () |> showResult
    | ShowEngineInnodbStatus ->
        match checkSessionAccess session session.Store [ "PROCESS", Auth.Global ] with
        | Error(code, message) -> session, Err(code, message)
        | Ok() ->
            session,
            ResultSet(
                [ "Type"; "Name"; "Status" ],
                [ [ Some "InnoDB"; Some ""; Some "fsdb uses an in-memory transactional row store" ] ]
            )
    | ShowPlugins ->
        session, InformationSchema.showPlugins () |> showResult
    | ShowBinaryLogs
    | ShowBinaryLogStatus ->
        match checkAnySessionGlobalPrivilege session "SUPER, REPLICATION CLIENT" [ "SUPER"; "REPLICATION CLIENT" ] with
        | Error(code, message) -> session, Err(code, message)
        | Ok() -> session, Err(1381, "You are not using binary logging")
    | ShowReplicaStatus ->
        match checkAnySessionGlobalPrivilege session "SUPER, REPLICATION CLIENT" [ "SUPER"; "REPLICATION CLIENT" ] with
        | Error(code, message) -> session, Err(code, message)
        | Ok() ->
            session,
            ResultSet(
                [ "Replica_IO_State"
                  "Source_Host"
                  "Source_User"
                  "Source_Port"
                  "Connect_Retry"
                  "Source_Log_File"
                  "Read_Source_Log_Pos"
                  "Relay_Log_File"
                  "Relay_Log_Pos"
                  "Relay_Source_Log_File"
                  "Replica_IO_Running"
                  "Replica_SQL_Running"
                  "Replicate_Do_DB"
                  "Replicate_Ignore_DB"
                  "Replicate_Do_Table"
                  "Replicate_Ignore_Table"
                  "Replicate_Wild_Do_Table"
                  "Replicate_Wild_Ignore_Table"
                  "Last_Errno"
                  "Last_Error"
                  "Skip_Counter"
                  "Exec_Source_Log_Pos"
                  "Relay_Log_Space"
                  "Until_Condition"
                  "Until_Log_File"
                  "Until_Log_Pos"
                  "Source_SSL_Allowed"
                  "Source_SSL_CA_File"
                  "Source_SSL_CA_Path"
                  "Source_SSL_Cert"
                  "Source_SSL_Cipher"
                  "Source_SSL_Key"
                  "Seconds_Behind_Source"
                  "Source_SSL_Verify_Server_Cert"
                  "Last_IO_Errno"
                  "Last_IO_Error"
                  "Last_SQL_Errno"
                  "Last_SQL_Error"
                  "Replicate_Ignore_Server_Ids"
                  "Source_Server_Id"
                  "Source_UUID"
                  "Source_Info_File"
                  "SQL_Delay"
                  "SQL_Remaining_Delay"
                  "Replica_SQL_Running_State"
                  "Source_Retry_Count"
                  "Source_Bind"
                  "Last_IO_Error_Timestamp"
                  "Last_SQL_Error_Timestamp"
                  "Source_SSL_Crl"
                  "Source_SSL_Crlpath"
                  "Retrieved_Gtid_Set"
                  "Executed_Gtid_Set"
                  "Auto_Position"
                  "Replicate_Rewrite_DB"
                  "Channel_Name"
                  "Source_TLS_Version"
                  "Source_public_key_path"
                  "Get_Source_public_key"
                  "Network_Namespace" ],
                []
            )
    | MaintainPartitions(operation, tableRef, selectedPartitions) ->
        let sessionDb = session.Database |> Option.defaultValue defaultDatabase
        let dbName, tableName = splitQualified sessionDb tableRef
        let store = Session.currentStore session

        match checkTableMaintenanceAccess session store dbName tableName operation with
        | Error(code, message) -> session, Err(code, message)
        | Ok() ->
            match InformationSchema.findTable store.Catalog dbName tableName with
            | Error(code, message) -> session, Err(code, message)
            | Ok { Partitioning = None } ->
                session, Err(1505, "Partition management on a not partitioned table is not possible")
            | Ok({ Partitioning = Some partitioning } as table) ->
                let partitionNames = hashPartitionNames partitioning

                let unknown =
                    selectedPartitions
                    |> Option.bind (List.tryFind (fun name -> not (Map.containsKey (name.ToLowerInvariant()) partitionNames)))

                match unknown with
                | Some name -> session, Err(1735, sprintf "Unknown partition '%s' in table '%s'" name table.OriginalName)
                | None ->
                    let qualified = dbName + "." + tableName
                    let rows =
                        if operation = "optimize" then
                            [ maintenanceRow
                                  qualified
                                  operation
                                  "note"
                                  "Table does not support optimize on partitions. All partitions will be rebuilt and analyzed."
                              maintenanceRow qualified operation "status" "OK" ]
                        else
                            [ maintenanceRow qualified operation "status" "OK" ]

                    session, maintenanceResult rows
    | MaintainTables(operation, tables) ->
        let sessionDb = session.Database |> Option.defaultValue defaultDatabase
        let store = Session.currentStore session
        let resolved = tables |> List.map (fun tableRef -> splitQualified sessionDb tableRef)
        let fullTextOnly = Session.tryGlobalVariable session.Store "innodb_optimize_fulltext_only" = Some(Some "ON")

        match
            resolved
            |> List.tryPick (fun (dbName, tableName) ->
                match checkTableMaintenanceAccess session store dbName tableName operation with
                | Ok() -> None
                | Error error -> Some error)
        with
        | Some(code, message) -> session, Err(code, message)
        | None ->
            let rows =
                resolved
                |> List.collect (fun (dbName, tableName) ->
                    let qualified = dbName + "." + tableName

                    match Storage.scan store dbName tableName with
                    | Ok _ when operation = "analyze" ->
                        match Storage.analyzeTable store dbName tableName with
                        | Ok() -> [ maintenanceRow qualified operation "status" "OK" ]
                        | Error _ -> [ maintenanceRow qualified operation "Error" (sprintf "Table '%s.%s' couldn't be analyzed" dbName tableName) ]
                    | Ok _ when operation = "optimize" && fullTextOnly ->
                        match Storage.flushFullText store dbName tableName with
                        | Ok() -> [ maintenanceRow qualified operation "status" "OK" ]
                        | Error _ -> [ maintenanceRow qualified operation "Error" (sprintf "Table '%s.%s' couldn't be optimized" dbName tableName) ]
                    | Ok _ when operation = "optimize" ->
                        [ maintenanceRow qualified operation "note" "Table does not support optimize, doing recreate + analyze instead"
                          maintenanceRow qualified operation "status" "OK" ]
                    | Ok _ when operation = "repair" ->
                        [ maintenanceRow qualified operation "note" "The storage engine for the table doesn't support repair" ]
                    | Ok _ -> [ maintenanceRow qualified operation "status" "OK" ]
                    | Error _ ->
                        [ maintenanceRow qualified operation "Error" (sprintf "Table '%s.%s' doesn't exist" dbName tableName) ])

            session, maintenanceResult rows
    | ShowOpenTables(db, pattern) ->
        let dbName = db |> Option.defaultValue (session.Database |> Option.defaultValue defaultDatabase)

        let matches (name: string) =
            pattern
            |> Option.map (fun value -> Regex.IsMatch(name, likeToRegex value, RegexOptions.IgnoreCase ||| RegexOptions.Singleline))
            |> Option.defaultValue true

        let rows =
            (Session.currentStore session).Catalog
            |> Map.tryFind (dbName.ToLowerInvariant())
            |> Option.defaultValue Map.empty
            |> Map.toList
            |> List.choose (fun (name, table) ->
                if Storage.isDatabaseDefaultsTable dbName name then None else Some table.OriginalName)
            |> List.filter matches
            |> List.filter (canSessionSeeTable session (Session.currentStore session) dbName)
            |> List.sort
            |> List.map (fun table -> [ Some dbName; Some table; Some "0"; Some "0" ])

        session, ResultSet([ "Database"; "Table"; "In_use"; "Name_locked" ], rows)
    | ShowCreateDatabase(name, ifNotExists) ->
        let store = Session.currentStore session

        if not (Storage.databaseExists store name) then
            session, Err(1049, sprintf "Unknown database '%s'" name)
        elif not (canSessionSeeDatabase session store name) then
            session, Err(1044, sprintf "Access denied for user '%s'@'%s' to database '%s'" session.User session.AccountHost name)
        else
            let guard = if ifNotExists then "/*!32312 IF NOT EXISTS*/ " else ""
            let quotedName = SqlText.quoteIdentifier name
            let collation = (Storage.databaseCollation store.Catalog name).Name
            let charset = Collation.charsetOfCollation collation
            let primaryCollation =
                if charset = "utf8mb4" then "utf8mb4_general_ci"
                else Collation.defaultNameForCharset charset
            let collationClause =
                if collation = primaryCollation then ""
                else " COLLATE " + collation

            session,
            ResultSet(
                [ "Database"; "Create Database" ],
                [ [ Some name
                    Some(sprintf "CREATE DATABASE %s%s /*!40100 DEFAULT CHARACTER SET %s%s */ /*!80016 DEFAULT ENCRYPTION='N' */" guard quotedName charset collationClause) ] ]
            )
    | ShowCharset -> session, InformationSchema.showCharacterSet (likeSuffix sql) |> showResult
    | ShowPrivileges -> session, InformationSchema.showPrivileges () |> showResult
    | ShowProcesslist full ->
        let result =
            InformationSchema.withViewer
                session.Store
                (accountOf session)
                session.ActiveRoles
                (fun () -> InformationSchema.showProcesslist full |> showResult)

        session, result
    | ShowTriggers db ->
        let dbName = db |> Option.defaultValue (session.Database |> Option.defaultValue defaultDatabase)
        let store = Session.currentStore session

        if not (Storage.databaseExists store dbName) then
            session, Err(1049, sprintf "Unknown database '%s'" dbName)
        elif not (canSessionSeeDatabase session store dbName) then
            session, Err(1044, sprintf "Access denied for user '%s'@'%s' to database '%s'" session.User session.AccountHost dbName)
        else
            session,
            InformationSchema.withViewer store (accountOf session) session.ActiveRoles (fun () ->
                InformationSchema.showTriggers store.Catalog dbName (likeSuffix sql))
            |> showResult
    | ShowEvents db ->
        let dbName = db |> Option.defaultValue (session.Database |> Option.defaultValue defaultDatabase)
        let store = Session.currentStore session

        match checkSessionAccess session store [ "EVENT", Auth.OnDb dbName ] with
        | Error(code, message) -> session, Err(code, message)
        | Ok() ->
            session,
            InformationSchema.withViewer store (accountOf session) session.ActiveRoles (fun () ->
                InformationSchema.showEvents store.Catalog (Some dbName) (likeSuffix sql))
            |> showResult
    | ShowRoutineStatus kind ->
        session,
        InformationSchema.withViewer (Session.currentStore session) (accountOf session) session.ActiveRoles (fun () ->
            InformationSchema.showRoutineStatus (Session.currentStore session).Catalog kind (likeSuffix sql))
        |> showResult
    | Kill(queryOnly, id) ->
        let canSeeAll = hasSessionGlobalPrivilege session "PROCESS"
        let canKillAll = hasSessionGlobalPrivilege session "SUPER"

        match InformationSchema.tryFindProcess id with
        // A caller without PROCESS can't see another user's connection, so
        // it can neither name nor kill it — MySQL reports the id as unknown.
        | Some target when not (Auth.sameAccount target.Account (accountOf session)) && not canSeeAll ->
            session, Err(1094, sprintf "Unknown thread id: %d" id)
        | None -> session, Err(1094, sprintf "Unknown thread id: %d" id)
        | Some target when not (Auth.sameAccount target.Account (accountOf session)) && not canKillAll ->
            session, Err(1095, sprintf "You are not owner of thread %d" id)
        | Some target ->
            if queryOnly then
                target.CancelQuery |> Option.iter (fun cancel -> cancel ())
            else
                target.CloseConnection |> Option.iter (fun close -> close ())

            session, Affected 0UL
    | AlterKeysNoop name ->
        let sessionDb = session.Database |> Option.defaultValue defaultDatabase
        let dbName, table = splitQualified sessionDb name

        match checkSessionAccess session session.Store [ "ALTER", Auth.OnTable(dbName, table) ] with
        | Error(code, message) -> session, Err(code, message)
        | Ok() ->
            match InformationSchema.findTable (Session.currentStore session).Catalog dbName table with
            | Ok _ -> session, Affected 0UL
            | Error(code, msg) -> session, Err(code, msg)
    | ShowConditions errorsOnly ->
        let conditions =
            session.Diagnostics
            |> List.filter (fun condition -> not errorsOnly || condition.Level = Diagnostics.Error)

        let limit =
            let matchLimit = Regex.Match(sql, @"\s+LIMIT\s+(\d+)(?:\s*,\s*(\d+))?\s*$", RegexOptions.IgnoreCase)

            if not matchLimit.Success then
                conditions
            else
                let first = int matchLimit.Groups.[1].Value
                let offset, count =
                    if matchLimit.Groups.[2].Success then int matchLimit.Groups.[1].Value, int matchLimit.Groups.[2].Value else 0, first

                conditions |> List.skip (min offset conditions.Length) |> List.truncate count

        let rows =
            limit
            |> List.map (fun condition ->
                let level =
                    match condition.Level with
                    | Diagnostics.Warning -> "Warning"
                    | Diagnostics.Error -> "Error"
                    | Diagnostics.Note -> "Note"

                [ Some level; Some(string condition.Code); Some condition.Message ])

        session, ResultSet([ "Level"; "Code"; "Message" ], rows)
    | ShowMessageCount isError ->
        let col = if isError then "@@session.error_count" else "@@session.warning_count"
        let count = conditionCount isError session

        session, ResultSet([ col ], [ [ Some(string count) ] ])
    | ShowDatabases -> session, handleShowDatabases session sql
    | ShowTableStatus -> session, handleShowTableStatus session sql
    | ShowCollation -> session, InformationSchema.showCollation (likeSuffix sql) |> showResult
    | ShowTables -> session, handleShowTables session sql
    | ShowCreate name ->
        let sessionDb = session.Database |> Option.defaultValue defaultDatabase
        let dbName, table = splitQualified sessionDb name
        let showCreate =
            if CatalogOverlay.containsTable session.TemporaryCatalog dbName table then
                InformationSchema.showCreateTemporaryTable
            else
                InformationSchema.showCreateTable

        session,
        (match showCreate (catalogWithOverlay session dbName table) dbName table with
         | Error(1146, _) as missing ->
             match InformationSchema.showCreateView (Session.currentStore session).Catalog dbName table with
             | Ok view -> Ok view
             | Error _ -> missing
         | result -> result)
        |> showTableResult session dbName table
    | ShowCreateView name ->
        let sessionDb = session.Database |> Option.defaultValue defaultDatabase
        let dbName, view = splitQualified sessionDb name
        session,
        InformationSchema.showCreateView (Session.currentStore session).Catalog dbName view
        |> showTableResult session dbName view
    | ShowCreateTrigger name ->
        let sessionDb = session.Database |> Option.defaultValue defaultDatabase
        let dbName, trigger = splitQualified sessionDb name
        let store = Session.currentStore session
        session,
        InformationSchema.withViewer store (accountOf session) session.ActiveRoles (fun () ->
            InformationSchema.showCreateTrigger store.Catalog dbName trigger)
        |> showResult
    | ShowColumns(full, name, dbOverride) ->
        let sessionDb = session.Database |> Option.defaultValue defaultDatabase
        let dbName, table = splitQualified sessionDb name
        let dbName = dbOverride |> Option.map stripIdentifierQuotes |> Option.defaultValue dbName
        let store = Session.currentStore session
        let viewColumns = Executor.viewColumns store (registryFor session)
        session,
        InformationSchema.withViewer store (accountOf session) session.ActiveRoles (fun () ->
            let showColumns =
                if CatalogOverlay.containsTable session.TemporaryCatalog dbName table then
                    InformationSchema.showTemporaryColumns
                else
                    fun catalog -> InformationSchema.showColumns catalog (Some viewColumns)

            showColumns
                (catalogWithOverlay session dbName table)
                full
                dbName
                table
                (likeSuffix sql))
        |> showTableResult session dbName table
    | Describe name ->
        let sessionDb = session.Database |> Option.defaultValue defaultDatabase
        let dbName, table = splitQualified sessionDb name
        let store = Session.currentStore session
        let viewColumns = Executor.viewColumns store (registryFor session)
        session,
        InformationSchema.withViewer store (accountOf session) session.ActiveRoles (fun () ->
            let showColumns =
                if CatalogOverlay.containsTable session.TemporaryCatalog dbName table then
                    InformationSchema.showTemporaryColumns
                else
                    fun catalog -> InformationSchema.showColumns catalog (Some viewColumns)

            showColumns
                (catalogWithOverlay session dbName table)
                false
                dbName
                table
                None)
        |> showTableResult session dbName table
    | ShowIndex(name, dbOverride) ->
        let sessionDb = session.Database |> Option.defaultValue defaultDatabase
        let dbName, table = splitQualified sessionDb name
        let dbName = dbOverride |> Option.map stripIdentifierQuotes |> Option.defaultValue dbName
        let expiry = sessionValue session "information_schema_stats_expiry" |> Option.bind tryInt64 |> Option.defaultValue 86400L
        Storage.ensureTableStatistics (Session.currentStore session) expiry
        session,
        InformationSchema.showIndex (catalogWithOverlay session dbName table) dbName table
        |> showTableResult session dbName table
    | ShowGrants(userOpt, usingRoles) ->
        // No FOR clause or CURRENT_USER selects the authenticated account.
        let wanted =
            match userOpt with
            | None -> accountOf session
            | Some u when u.Trim().ToUpperInvariant().StartsWith "CURRENT_USER" -> accountOf session
            | Some u -> accountRefOf u

        let roles =
            match usingRoles with
            | None -> Ok None
            | Some text ->
                match Parser.parseWithOptions (parserOptionsForSession session) ("SET ROLE " + text.TrimEnd(';')) with
                | Ok(SetRole(NamedRoles roles)) ->
                    roles
                    |> List.map (fun (name, host) -> Auth.account name host)
                    |> Some
                    |> Ok
                | _ -> Error(syntaxError sql)

        inspectAccount session wanted (fun () ->
            match roles with
            | Error error -> error
            | Ok roles ->
                match Auth.renderGrantsForAccountUsing (Session.currentStore session) wanted roles with
                | Ok(header, lines) -> ResultSet([ header ], lines |> List.map (fun line -> [ Some line ]))
                | Error(code, msg) -> Err(code, msg))
    | ShowCreateUser userRef ->
        let wanted =
            if Regex.IsMatch(userRef, @"^CURRENT_USER(?:\(\))?$", RegexOptions.IgnoreCase) then
                accountOf session
            else
                accountRefOf userRef

        inspectAccount session wanted (fun () ->
            match Auth.renderCreateUserForAccount (Session.currentStore session) wanted with
            | Ok(header, ddl) -> ResultSet([ header ], [ [ Some ddl ] ])
            | Error(code, msg) -> Err(code, msg))
    | ShowCreateProgram(kind, qualifiedName) ->
        let database, name = splitQualified (session.Database |> Option.defaultValue defaultDatabase) qualifiedName

        if kind = "EVENT" then
            match checkSessionAccess session session.Store [ "EVENT", Auth.OnDb database ] with
            | Error(code, message) -> session, Err(code, message)
            | Ok() ->
                let event =
                    match Storage.scanList (Session.currentStore session) "mysql" "events" with
                    | Error _ -> None
                    | Ok(_, rows) ->
                        rows
                        |> List.choose SystemCatalog.Event.tryRead
                        |> List.tryFind (SystemCatalog.Event.matches database name)

                match event with
                | None -> session, Err(1539, sprintf "Unknown event '%s'" name)
                | Some event ->
                    let definer = accountRefOf event.Definer
                    let schedule =
                        SystemCatalog.Event.timing event
                        |> Option.map Event.scheduleText
                        |> Option.defaultValue event.Schedule

                    let status =
                        match event.Status with
                        | Event.Status.Enabled -> "ENABLE"
                        | Event.Status.Disabled -> "DISABLE"
                        | Event.Status.ReplicaSideDisabled -> "DISABLE ON REPLICA"

                    let comment =
                        if event.Comment = "" then
                            ""
                        else
                            " COMMENT " + storedCommentLiteral event.SqlMode event.Comment

                    let ddl =
                        sprintf
                            "CREATE DEFINER=%s@%s EVENT %s ON SCHEDULE %s ON COMPLETION %s %s%s DO %s"
                            (SqlText.quoteIdentifier definer.Name)
                            (SqlText.quoteIdentifier definer.Host)
                            (SqlText.quoteIdentifier name)
                            schedule
                            event.OnCompletion
                            status
                            comment
                            event.Definition

                    session,
                    ResultSet(
                        [ "Event"; "sql_mode"; "time_zone"; "Create Event"; "character_set_client"; "collation_connection"; "Database Collation" ],
                        [ [ Some name; Some event.SqlMode; Some event.TimeZone; Some ddl; Some event.CharacterSetClient
                            Some event.CollationConnection; Some event.DatabaseCollation ] ]
                    )
        elif kind = "PROCEDURE" then
            let routine =
                match Storage.scanList (Session.currentStore session) "mysql" "routines" with
                | Error _ -> None
                | Ok(_, rows) ->
                    rows
                    |> List.choose SystemCatalog.Routine.tryRead
                    |> List.tryFind (SystemCatalog.Routine.matches database name)

            match routine with
            | None -> session, Err(1305, sprintf "%s %s does not exist" kind name)
            | Some routine when not (canSeeRoutine session routine.Schema routine.Definer) ->
                session, Err(1305, sprintf "%s %s does not exist" kind name)
            | Some routine ->
                let definer = accountRefOf routine.Definer
                let ddl =
                    if canInspectRoutine session routine.Schema routine.Definer then
                        Some(
                            sprintf
                                "CREATE DEFINER=`%s`@`%s` PROCEDURE `%s`(%s)%s\n%s"
                                definer.Name
                                definer.Host
                                name
                                routine.Parameters
                                (routineCharacteristics routine.SqlMode routine.SqlDataAccess false routine.SecurityType routine.Comment)
                                routine.Definition
                        )
                    else
                        None

                session,
                ResultSet(
                    [ "Procedure"; "sql_mode"; "Create Procedure"; "character_set_client"; "collation_connection"; "Database Collation" ],
                    [ [ Some name; Some routine.SqlMode; ddl; Some routine.CharacterSetClient
                        Some routine.CollationConnection; Some routine.DatabaseCollation ] ]
                )
        elif kind = "FUNCTION" then
            let routine =
                match Storage.scanList (Session.currentStore session) "mysql" "functions" with
                | Error _ -> None
                | Ok(_, rows) ->
                    rows
                    |> List.choose SystemCatalog.StoredFunction.tryRead
                    |> List.tryFind (SystemCatalog.StoredFunction.matches database name)

            match routine with
            | None -> session, Err(1305, sprintf "%s %s does not exist" kind name)
            | Some routine when not (canSeeRoutine session routine.Schema routine.Definer) ->
                session, Err(1305, sprintf "%s %s does not exist" kind name)
            | Some routine ->
                let definer = accountRefOf routine.Definer

                let ddl =
                    if canInspectRoutine session routine.Schema routine.Definer then
                        Some(
                            sprintf
                                "CREATE DEFINER=`%s`@`%s` FUNCTION `%s`(%s) RETURNS %s%s\n%s"
                                definer.Name
                                definer.Host
                                name
                                routine.Parameters
                                routine.ReturnType
                                (routineCharacteristics routine.SqlMode routine.SqlDataAccess routine.Deterministic routine.SecurityType routine.Comment)
                                routine.Definition
                        )
                    else
                        None

                session,
                ResultSet(
                    [ "Function"; "sql_mode"; "Create Function"; "character_set_client"; "collation_connection"; "Database Collation" ],
                    [ [ Some name; Some routine.SqlMode; ddl; Some routine.CharacterSetClient
                        Some routine.CollationConnection; Some routine.DatabaseCollation ] ]
                )
        else
            session, Err(1305, sprintf "%s %s does not exist" kind name)
    | FlushPrivileges ->
        match checkAnySessionGlobalPrivilege session "RELOAD or FLUSH_PRIVILEGES" [ "RELOAD"; "FLUSH_PRIVILEGES" ] with
        | Error(code, message) -> session, Err(code, message)
        | Ok() -> session, Affected 0UL
    | FlushUserResources ->
        match checkAnySessionGlobalPrivilege session "RELOAD or FLUSH_USER_RESOURCES" [ "RELOAD"; "FLUSH_USER_RESOURCES" ] with
        | Error(code, message) -> session, Err(code, message)
        | Ok() ->
            Auth.resetAllAccountResources session.Store
            session, Affected 0UL
    | FlushStatus ->
        match checkAnySessionGlobalPrivilege session "RELOAD or FLUSH_STATUS" [ "RELOAD"; "FLUSH_STATUS" ] with
        | Error(code, message) -> session, Err(code, message)
        | Ok() ->
            InformationSchema.resetSessionStatuses ()
            Session.resetTransportMetrics ()
            InformationSchema.resetStatusUptime ()
            session, Affected 0UL
    | FlushTables ->
        match checkAnySessionGlobalPrivilege session "RELOAD or FLUSH_TABLES" [ "RELOAD"; "FLUSH_TABLES" ] with
        | Error(code, message) -> session, Err(code, message)
        | Ok() when flushTableLocksRe.IsMatch sql && TableLocks.holdsExplicit session.Store session.ConnectionId ->
            session, Err(1192, "Can't execute the given command because you have active locked tables or an active transaction")
        | Ok() when globalFlushReadLockRe.IsMatch sql -> acquireGlobalFlushReadLock session
        | Ok() when flushTableLocksRe.IsMatch sql -> acquireFlushTableLocks session sql
        | Ok() -> session, Affected 0UL
    | FlushOptimizerCosts ->
        match checkAnySessionGlobalPrivilege session "RELOAD or FLUSH_OPTIMIZER_COSTS" [ "RELOAD"; "FLUSH_OPTIMIZER_COSTS" ] with
        | Error(code, message) -> session, Err(code, message)
        | Ok() -> session, Affected 0UL
    | FlushLogs ->
        match checkSessionAccess session session.Store [ "RELOAD", Auth.Global ] with
        | Error(code, message) -> session, Err(code, message)
        | Ok() -> session, Affected 0UL
    | LockTables ->
        match xaAssociation session with
        | Some(_, state) -> session, xaRmFail (xaStateName state)
        | None -> acquireExplicitTableLocks session sql
    | UnlockTables ->
        match xaAssociation session with
        | Some(_, state) -> session, xaRmFail (xaStateName state)
        | None ->
            let session =
                if TableLocks.holdsExplicit session.Store session.ConnectionId then
                    commitSession session
                else
                    session

            TableLocks.releaseExplicit session.Store session.ConnectionId
            TableLocks.releaseGlobalRead session.Store session.ConnectionId
            Session.endTransactionTracking session, Affected 0UL
let mapPlaceholders (replace: int -> Expr) (statement: Statement) : Statement =
    Fsdb.Sql.Expression.rewriteStatement
        (function
        | Placeholder index -> Some(replace index)
        | _ -> None)
        statement

let private bindParameterExpressions retainBinaryMarker (stmt: Statement) (values: Expr list) : Statement =
    let parameterName expression =
        if Expression.exists (function Placeholder _ -> true | _ -> false) expression then
            Some(Executor.exprLabel expression)
        else
            None

    let hasParameter = Expression.exists (function Placeholder _ -> true | _ -> false)
    let retainOrigin (projection: Projection) =
        match projection.Expression with
        | Placeholder _ when retainBinaryMarker -> Projection.withExpression projection.Expression projection
        | _ -> projection
    let rec retainRuntimeInference = function
        | Neg operand when hasParameter operand ->
            Some(Neg(RuntimeExpression(Expression.rewriteTree retainRuntimeInference operand)))
        | FuncCall(name, [ value; precision ])
            when (name.Equals("ROUND", System.StringComparison.OrdinalIgnoreCase)
                  || name.Equals("TRUNCATE", System.StringComparison.OrdinalIgnoreCase)) && hasParameter precision ->
            Some(FuncCall(name,
                [ Expression.rewriteTree retainRuntimeInference value
                  RuntimeExpression(Expression.rewriteTree retainRuntimeInference precision) ]))
        | Subquery select ->
            let retainBinding = function
                | Placeholder _ as parameter -> Some(RuntimeExpression parameter)
                | _ -> None
            let select =
                { select with Where = select.Where |> Option.map (Expression.rewrite retainBinding) }
            Some(Subquery(Expression.rewriteSelectExpressions retainRuntimeInference select))
        | _ -> None

    stmt
    |> Expression.rewriteStatement retainRuntimeInference
    |> Expression.rewriteStatementWithProjectionNames
        parameterName
        retainOrigin
        (function Placeholder index -> Some(List.item index values) | _ -> None)

/// Binds literal values while preserving the original projection names.
let bindPlaceholders statement values =
    bindParameterExpressions false statement (List.map Lit values)

let private preparedStore (session: Session) statement =
    let current = Session.currentStore session
    // PREPARE resolves current table definitions without opening a read
    // view. An existing snapshot still governs the rows at EXECUTE.
    let store =
        match consistentReadTransaction session statement with
        | Some transaction when Storage.hasConsistentReadView current ->
            let schema = session.Database |> Option.defaultValue defaultDatabase
            consistentStatementSnapshot session transaction current schema statement
        | _ -> current
    if session.TemporaryCatalog.IsEmpty then
        store
    else
        let permanentCatalog = store.Catalog
        let catalog = CatalogOverlay.merge permanentCatalog session.TemporaryCatalog
        { Storage.beginTransactionSnapshotFromCatalog store catalog with
            TableShadows =
                temporaryKeys session.TemporaryCatalog
                |> Seq.map (fun key -> key, CatalogOverlay.tryTable permanentCatalog key)
                |> Map.ofSeq }

/// Keeps only dependency definitions, never table rows or catalog snapshots.
let private preparedDependencies (session: Session) store statement =
    let schema = session.Database |> Option.defaultValue defaultDatabase
    let views = lazy (
        match Storage.scanList store "mysql" "views" with
        | Ok(_, rows) ->
            rows
            |> List.choose SystemCatalog.View.tryRead
            |> List.map (fun view -> CatalogOverlay.tableKey view.Schema view.Name, view)
            |> Map.ofList
        | Error _ -> Map.empty)
    TableLocks.dependenciesForStatement store session.TemporaryCatalog schema statement
    |> List.map (fun access -> CatalogOverlay.tableKey access.Database access.Table)
    |> List.distinct
    |> List.map (fun ((database, table) as key) ->
        let definition =
            CatalogOverlay.tryTable session.TemporaryCatalog key
            |> Option.orElseWith (fun () -> Storage.tableSnapshot store database table |> Result.toOption)
            |> Option.map (fun table -> PreparedDependency.Table(table.CreateTime, table.SchemaRevision))
            |> Option.orElseWith (fun () -> views.Value |> Map.tryFind key |> Option.map PreparedDependency.View)
        key, definition)
    |> Map.ofList

let private sessionDivisionPrecision (session: Session) =
    sessionValue session "div_precision_increment" |> Option.bind tryInt32 |> Option.defaultValue 4

let private bindPreparedPlaceholders source (session: Session) (prepared: PreparedStmt) statement (values: Value list) =
    if values.Length <> prepared.ParamCount then
        Error(1210, "Incorrect arguments to EXECUTE")
    else
        let store = preparedStore session statement
        let registry = preparedRegistryFor session
        let schema = session.Database |> Option.defaultValue defaultDatabase

        let dependencies = preparedDependencies session store statement
        let schemaChanged = dependencies <> prepared.SchemaDependencies
        let refreshVariables = PreparedVariables.capture session.UserVariables
        PreparedMetadata.bindParameters source store registry schema schemaChanged refreshVariables statement prepared.ParameterTypes values
        |> Result.map (fun bound ->
            let updated =
                { prepared with
                    Ast = Some bound.Statement
                    ParameterTypes = Some bound.Types
                    SchemaDependencies = dependencies
                    DivisionPrecisionIncrement =
                        if bound.Reprepared then sessionDivisionPrecision session else prepared.DivisionPrecisionIncrement }
            updated, bindParameterExpressions (source = PreparedMetadata.ProtocolValues) bound.Statement bound.Expressions)

/// Compacts the parser's SQL-text indices after backtracking. AST traversal
/// can visit placeholders in a different order, as in WITH and LIMIT.
let renumberPlaceholders (stmt: Statement) : Statement * int =
    let indices = System.Collections.Generic.SortedSet<int>()
    mapPlaceholders (fun index ->
        indices.Add index |> ignore
        Placeholder index) stmt |> ignore

    let dense = indices |> Seq.mapi (fun index original -> original, index) |> Map.ofSeq
    mapPlaceholders (fun original -> Placeholder dense.[original]) stmt, indices.Count

type private PreparationPurpose =
    | ReusablePreparation
    | ImmediateExecution

/// Validates SQL before binding parameters or dispatching text-probed commands.
let private prepareStatementWithOptions
    purpose
    (options: Parser.ParserOptions)
    (sql: string)
    : Result<Statement option * int, int * string> =
    let trimmed = sql.Trim().TrimEnd(';').Trim()
    let command = Parser.stripVersionCommentsWithOptions options trimmed
    let probe = tryProbe options trimmed
    let unsupportedCommand =
        match purpose, probe with
        | ReusablePreparation, Some(Begin _) -> true
        | _ -> hasKeywordPrefix "LOAD DATA" command || hasKeywordPrefix "HANDLER" command || hasKeywordPrefix "XA" command

    if unsupportedCommand then
        Result.Error(1295, "This command is not supported in the prepared statement protocol yet")
    elif probe.IsSome then
        match probe with
        | Some SetVar ->
            match tryParsePreparedVariableSet options command with
            | Ok(Some assignments) ->
                let statement, count = renumberPlaceholders (SetVariables assignments)
                Result.Ok(Some statement, count)
            | Ok None -> Result.Ok(None, placeholderPositionsWithOptions options sql |> List.length)
            | Error detail ->
                match parserError sql detail with
                | Err(code, message) -> Error(code, message)
                | _ -> Error(1064, "syntax error")
        | _ -> Result.Ok(None, placeholderPositionsWithOptions options sql |> List.length)
    else
        match Parser.parseWithOptions options sql with
        | Result.Ok stmt ->
            let renumbered, count = renumberPlaceholders stmt

            // A `?` the AST binder can't reach — e.g. in a generated-column
            // DDL expression, which `bindPlaceholders` leaves untouched —
            // shows up in the source text but not the renumbered count. It
            // would survive unbound into execution (and `FailFast` a
            // --data-dir server via `Persistence.encodeExpr`), so reject the
            // prepare as a 1064, same as the COM_QUERY guard in `dispatch`.
            if (placeholderPositionsWithOptions options sql |> List.length) <> count then
                match syntaxError sql with
                | Err(code, msg) -> Result.Error(code, msg)
                | _ -> Result.Error(1064, "syntax error")
            else
                Result.Ok(Some renumbered, count)
        | Result.Error detail ->
            match parserError sql detail with
            | Err(code, msg) -> Result.Error(code, msg)
            | _ -> Result.Error(1064, "syntax error")

let prepareStatement (sql: string) : Result<Statement option * int, int * string> =
    prepareStatementWithOptions ReusablePreparation Parser.defaultOptions sql

let private prepareStatementForSessionWith purpose (session: Session) (sql: string) : Result<Statement option * int, int * string> =
    let options = parserOptionsForSession session
    prepareStatementWithOptions purpose options sql
    |> Result.bind (fun (statement, count) ->
        let hints, hasSyntaxDiagnostics = parsedStatementHints true options sql
        let resolution = resolveStatementHints session options sql hasSyntaxDiagnostics hints
        let hints = resolution.Hints |> Option.defaultValue hints
        let _, timeoutDiagnostics = statementTimeoutHint StandaloneStatement options sql hints
        let assignment, variableDiagnostics = statementGeometryAssignment hints
        emitContextHintDiagnostics (resolution.Context @ timeoutDiagnostics @ variableDiagnostics)
        statementGeometryPointLimit assignment |> ignore
        emitHintDiagnostics resolution.Resolution
        match statement with
        | None -> Ok(statement, count)
        | Some ast ->
            emitParseWarnings ast
            let store = preparedStore session ast
            let schema = session.Database |> Option.defaultValue defaultDatabase
            checkSessionAccess session store (Auth.requiredPrivilegesInStore store schema ast)
            |> Result.bind (fun () ->
                Executor.withJoinHintDiagnostics resolution.Execution (fun () ->
                    Executor.withSynchronousFunctionDatabase session.Database (fun () ->
                        Executor.validatePreparedBindings store (preparedRegistryFor session) schema ast)))
            |> Result.mapError (fun (code, message) ->
                match resolveMissingFunctionDatabase session.Database options sql (Err(code, message)) with
                | Err(normalizedCode, normalizedMessage) -> normalizedCode, normalizedMessage
                | _ -> code, message)
            |> Result.map (fun () -> statement, count))

let prepareStatementForSession session sql =
    prepareStatementForSessionWith ReusablePreparation session sql

let private prepareWithDiagnostics purpose (session: Session) sql =
    Session.recordGeneralCommand session "Prepare" sql
    let limit =
        sessionValue session "max_error_count"
        |> Option.bind (fun value -> match Int32.TryParse value with true, number -> Some number | _ -> None)
        |> Option.defaultValue 1024
    let result, captured =
        Diagnostics.withRetainedLimit limit (fun () ->
            Diagnostics.captureStatement (fun () -> prepareStatementForSessionWith purpose session sql))
    let error = result |> function Ok _ -> None | Error(code, message) -> Some(SqlState.create code message)
    { session with
        Diagnostics = Diagnostics.complete error captured
        DiagnosticsCount = captured.Count + (if error.IsSome then 1 else 0)
        DiagnosticsErrorCount = captured.ErrorCount + (if error.IsSome then 1 else 0) }, result

/// Binary preparation starts a new diagnostics area, just as COM_QUERY does.
let prepareStatementWithDiagnostics session sql =
    prepareWithDiagnostics ReusablePreparation session sql

let internal prepareExecutionWithDiagnostics session sql =
    prepareWithDiagnostics ImmediateExecution session sql

let createPreparedStatement (session: Session) sql ast count : PreparedStmt =
    let ast = ast |> Option.map (PreparedVariables.capture session.UserVariables)
    let types, dependencies =
        match ast with
        | None -> None, Map.empty
        | Some statement ->
            let store = preparedStore session statement
            let schema = session.Database |> Option.defaultValue defaultDatabase
            let types = PreparedMetadata.initialTypes store (preparedRegistryFor session) schema statement count
            Some types, preparedDependencies session store statement

    { Ast = ast
      Sql = sql
      ParamCount = count
      LastParamTypes = None
      ParameterTypes = types
      SchemaDependencies = dependencies
      PreparationDatabase = session.Database
      DivisionPrecisionIncrement = sessionDivisionPrecision session }

let private withPreparedDatabase
    (session: Session)
    (statement: PreparedStmt)
    (execute: Session -> Session * QueryResult)
    : Session * QueryResult =
    let preparedSession = { session with Database = statement.PreparationDatabase }
    let executed, result = execute preparedSession
    { executed with Database = session.Database }, result

let private preparedMetadataCore
    (session: Session)
    (statement: Statement option)
    (parameterCount: int)
    : ColumnMetadata list * Fsdb.Protocol.ColumnDef list =
    let generic = ColumnWire.parameterMetadataOfType(TVarchar 16383)

    match statement with
    | None -> List.replicate parameterCount generic, []
    | Some statement ->
        let store = preparedStore session statement
        let schema = session.Database |> Option.defaultValue defaultDatabase
        let registry = preparedRegistryFor session

        match checkSessionAccess session store (Auth.requiredPrivilegesInStore store schema statement) with
        | Error _ -> List.replicate parameterCount generic, []
        | Ok() ->
            let parameters = PreparedMetadata.parameterDefinitions store registry schema statement parameterCount
            let columns = Executor.statementColumns store registry schema statement |> Option.defaultValue []
            let sources =
                Executor.statementColumnSources store schema statement
                |> Option.filter (fun values -> sameLength values columns)
                |> Option.defaultValue (List.replicate columns.Length None)

            let expressionDescriptors =
                Executor.statementPreparedMetadata store registry schema statement
                |> Option.filter (fun metadata -> sameLength metadata columns)
                |> Option.defaultValue (List.replicate columns.Length None)

            let resultColumns =
                List.map3
                    (fun (column: ColumnDef) (source: Executor.ColumnSource option) expressionMetadata ->
                        let origin = source |> Option.map _.Origin
                        let metadata =
                            origin
                            |> Option.bind (fun source ->
                                Storage.tableSnapshot store source.Schema source.OriginalTable
                                |> Result.toOption
                                |> Option.bind (fun table ->
                                    table.Columns
                                    |> List.tryFind (fun physical -> physical.Name.Equals(source.OriginalName, System.StringComparison.OrdinalIgnoreCase))
                                    |> Option.map (fun physical ->
                                        ColumnWire.metadataOfColumn column
                                        |> ColumnWire.withSourceColumnFlags table.Indexes physical)))
                            |> Option.orElse expressionMetadata
                            |> Option.defaultWith (fun () -> ColumnWire.metadataOfColumn column)

                        let metadata =
                            match source with
                            | Some(Executor.MaterializedColumn _) -> ColumnWire.withoutSourceColumnFlags metadata
                            | Some(Executor.CorrelatedColumn _) -> ColumnWire.withoutKeyColumnFlags metadata
                            | _ -> metadata

                        { Name = column.Name
                          Metadata =
                            { metadata with
                                Origin = origin } }
                        : Fsdb.Protocol.ColumnDef)
                    columns
                    sources
                    expressionDescriptors

            parameters, resultColumns

let preparedMetadata session statement parameterCount =
    Executor.withSynchronousDivisionPrecisionIncrement (sessionDivisionPrecision session) (fun () ->
        preparedMetadataCore session statement parameterCount)

type private TextPreparedSource =
    | PreparedLiteral of string
    | PreparedVariable of UserVariableRef

type private TextPreparedCommand =
    | PrepareText of name: string * source: TextPreparedSource
    | ExecuteText of name: string * variables: UserVariableRef list
    | DeallocateText of name: string

let private preparedName = @"(?:`(?<name>(?:``|[^`])+)`|(?<name>[A-Za-z_][A-Za-z0-9_$]*))"

let private prepareTextRe =
    Regex(@"^\s*PREPARE\s+" + preparedName + @"\s+FROM\s+(?<source>.+?)\s*$", RegexOptions.IgnoreCase ||| RegexOptions.Singleline)

let private executeTextRe =
    Regex(@"^\s*EXECUTE\s+" + preparedName + @"(?:\s+USING\s+(?<variables>.+))?\s*$", RegexOptions.IgnoreCase ||| RegexOptions.Singleline)

let private deallocateTextRe =
    Regex(@"^\s*(?:DEALLOCATE|DROP)\s+PREPARE\s+" + preparedName + @"\s*$", RegexOptions.IgnoreCase)

let private matchedPreparedName (matched: Match) =
    matched.Groups.["name"].Captures
    |> Seq.cast<Capture>
    |> Seq.last
    |> _.Value.Replace("``", "`")
    |> _.ToLowerInvariant()

let private tryTextPreparedCommand (sql: string) : Result<TextPreparedCommand option, QueryResult> =
    let prepared = prepareTextRe.Match(sql)
    let execute = executeTextRe.Match(sql)
    let deallocate = deallocateTextRe.Match(sql)

    if prepared.Success then
        let source = prepared.Groups.["source"].Value

        match Parser.parseExpression source with
        | Ok(LiteralValue(VString text)) -> Ok(Some(PrepareText(matchedPreparedName prepared, PreparedLiteral text)))
        | Ok(UserVariable variable) ->
            Ok(Some(PrepareText(matchedPreparedName prepared, PreparedVariable variable)))
        | _ -> Error(syntaxError source)
    elif execute.Success then
        let variables = execute.Groups.["variables"]

        if not variables.Success then
            Ok(Some(ExecuteText(matchedPreparedName execute, [])))
        else
            match Parser.parse ("SELECT " + variables.Value) with
            | Ok(Select { Projections = projections }) ->
                projections
                |> List.fold
                    (fun state projection ->
                        state
                        |> Result.bind (fun variables ->
                            match projection with
                            | { Expression = UserVariable variable; Alias = None } -> Ok(variable :: variables)
                            | _ -> Error(Err(1064, "EXECUTE USING requires user variables"))))
                    (Ok [])
                |> Result.map List.rev
                |> Result.map (fun variables -> Some(ExecuteText(matchedPreparedName execute, variables)))
            | _ -> Error(Err(1064, "Invalid EXECUTE USING clause"))
    elif deallocate.Success then
        Ok(Some(DeallocateText(matchedPreparedName deallocate)))
    else
        Ok None

type private ProcedureCreation =
    { Name: string
      IfNotExists: bool
      Parameters: string
      SecurityType: string
      Body: string
      Definer: string option }

type private FunctionCreation =
    { Name: string
      IfNotExists: bool
      Parameters: string
      ReturnType: string
      Characteristics: string
      Body: string
      Definer: string option }

type private TextRoutineCommand =
    | CreateProcedure of ProcedureCreation
    | CreateFunction of FunctionCreation
    | CallProcedure of name: string * arguments: string
    | DropProcedure of name: string * ifExists: bool
    | DropFunction of name: string * ifExists: bool

let private createProcedureRe =
    Regex(
        """^\s*CREATE\s+(?:DEFINER\s*=\s*(?<definer>(?:CURRENT_USER(?:\(\))?|(?:'[^']*'|`[^`]*`|[A-Za-z0-9_$.-]+)(?:\s*@\s*(?:'[^']*'|`[^`]*`|[A-Za-z0-9_$.:/%-]+))?))\s+)?PROCEDURE\s+(?<ifNotExists>IF\s+NOT\s+EXISTS\s+)?(?<name>\S+)\s*\((?<parameters>(?:[^()]|\([^()]*\))*)\)\s+(?:SQL\s+SECURITY\s+(?<security>INVOKER|DEFINER)\s+)?(?<body>.+)$""",
        RegexOptions.IgnoreCase ||| RegexOptions.Singleline
    )

let private routineIdentifierPattern =
    """(?:`(?:``|[^`])+`|"(?:""|[^"])+"|[\p{L}\p{M}\p{Nd}_$]+)"""

let private callProcedureRe =
    Regex(
        @"^\s*CALL\s+(?<name>"
        + routineIdentifierPattern
        + @"(?:\s*\.\s*"
        + routineIdentifierPattern
        + @")?)(?:\s*\((?<arguments>.*)\))?\s*$",
        RegexOptions.IgnoreCase ||| RegexOptions.Singleline
    )

let private dropProcedureRe =
    Regex(@"^\s*DROP\s+PROCEDURE\s+(?<ifExists>IF\s+EXISTS\s+)?(?<name>\S+)\s*$", RegexOptions.IgnoreCase)

let private functionCharacteristicsPattern =
    """(?:(?:LANGUAGE\s+SQL|(?:NOT\s+)?DETERMINISTIC|SQL\s+SECURITY\s+(?:DEFINER|INVOKER)|NO\s+SQL|CONTAINS\s+SQL|READS\s+SQL\s+DATA|MODIFIES\s+SQL\s+DATA|COMMENT\s+'(?:''|\\.|[^'])*')\s*)*"""

let private createFunctionRe =
    Regex(
        """^\s*CREATE\s+(?:DEFINER\s*=\s*(?<definer>(?:CURRENT_USER(?:\(\))?|(?:'[^']*'|\`[^\`]*\`|[A-Za-z0-9_$.-]+)(?:\s*@\s*(?:'[^']*'|\`[^\`]*\`|[A-Za-z0-9_$.:/%-]+))?))\s+)?FUNCTION\s+(?<ifNotExists>IF\s+NOT\s+EXISTS\s+)?(?<name>\S+)\s*\((?<parameters>(?:[^()]|\([^()]*\))*)\)\s+RETURNS\s+(?<returns>[A-Za-z]+(?:\s*\([^)]*\))?(?:\s+UNSIGNED)?)\s*(?<characteristics>"""
        + functionCharacteristicsPattern
        + """)(?<body>(?:BEGIN|RETURN)\b[\s\S]+)$""",
        RegexOptions.IgnoreCase
    )

let private dropFunctionRe =
    Regex(@"^\s*DROP\s+FUNCTION\s+(?<ifExists>IF\s+EXISTS\s+)?(?<name>\S+)\s*$", RegexOptions.IgnoreCase)

let private tryTextRoutineCommand (sql: string) =
    let create = createProcedureRe.Match(sql)
    let createFunction = createFunctionRe.Match(sql)
    let call = callProcedureRe.Match(sql)
    let drop = dropProcedureRe.Match(sql)
    let dropFunction = dropFunctionRe.Match(sql)

    if create.Success then
        let security =
            create.Groups.["security"].Value
            |> function
                | "" -> "DEFINER"
                | value -> value.ToUpperInvariant()

        Some(
            CreateProcedure
                { Name = create.Groups.["name"].Value
                  IfNotExists = create.Groups.["ifNotExists"].Success
                  Parameters = create.Groups.["parameters"].Value.Trim()
                  SecurityType = security
                  Body = create.Groups.["body"].Value
                  Definer =
                    if create.Groups.["definer"].Success then
                        Some(create.Groups.["definer"].Value.Trim())
                    else
                        None }
        )
    elif createFunction.Success then
        Some(
            CreateFunction
                { Name = createFunction.Groups.["name"].Value
                  IfNotExists = createFunction.Groups.["ifNotExists"].Success
                  Parameters = createFunction.Groups.["parameters"].Value.Trim()
                  ReturnType = createFunction.Groups.["returns"].Value.Trim()
                  Characteristics = createFunction.Groups.["characteristics"].Value.Trim()
                  Body = createFunction.Groups.["body"].Value
                  Definer =
                    if createFunction.Groups.["definer"].Success then
                        Some(createFunction.Groups.["definer"].Value.Trim())
                    else
                        None }
        )
    elif call.Success then
        Some(CallProcedure(call.Groups.["name"].Value, call.Groups.["arguments"].Value.Trim()))
    elif drop.Success then
        Some(DropProcedure(drop.Groups.["name"].Value, drop.Groups.["ifExists"].Success))
    elif dropFunction.Success then
        Some(DropFunction(dropFunction.Groups.["name"].Value, dropFunction.Groups.["ifExists"].Success))
    else
        None

let private routineValidationError error =
    let code, message = StoredProgram.validationError error
    Err(code, message)

let private isSupportedStoredProgramText options sql =
    let probe = tryProbe options sql

    let supportedProbe =
        match probe with
        | Some SetVar ->
            splitSetAssignments options sql
            |> Result.exists (fun fragments ->
                not fragments.IsEmpty
                && (fragments
                    |> List.forall (fun fragment ->
                        setNames.IsMatch fragment
                        || setVar.IsMatch fragment
                        || (Parser.parseUserVariableSetAssignment fragment |> Result.isOk))))
        | Some _ -> true
        | None -> false

    supportedProbe
    || (tryTextPreparedCommand sql |> Result.exists Option.isSome)
    || (match tryTextRoutineCommand sql with
        | Some(CallProcedure _) -> true
        | _ -> false)

let private parseRoutineDefinition options parameters body =
    match
        StoredProgram.parseParameters options parameters,
        StoredProgram.parseRoutine options (isSupportedStoredProgramText options) body
    with
    | Ok parsedParameters, Ok statements ->
        StoredProgram.validate parsedParameters statements
        |> Result.mapError routineValidationError
        |> Result.map (fun () -> parsedParameters, statements)
    | Error _, _ -> Error(syntaxError parameters)
    | _, Error detail -> Error(parserError body detail)

let private parseFunctionCharacteristics (text: string) =
    let security =
        let matched = Regex.Match(text, @"\bSQL\s+SECURITY\s+(?<value>DEFINER|INVOKER)\b", RegexOptions.IgnoreCase)
        if matched.Success then matched.Groups.["value"].Value.ToUpperInvariant() else "DEFINER"

    let deterministic =
        not (Regex.IsMatch(text, @"\bNOT\s+DETERMINISTIC\b", RegexOptions.IgnoreCase))
        && Regex.IsMatch(text, @"\bDETERMINISTIC\b", RegexOptions.IgnoreCase)

    let dataAccess =
        [ "NO SQL"; "CONTAINS SQL"; "READS SQL DATA"; "MODIFIES SQL DATA" ]
        |> List.tryFind (fun value -> Regex.IsMatch(text, @"\b" + value.Replace(" ", @"\s+") + @"\b", RegexOptions.IgnoreCase))
        |> Option.defaultValue "CONTAINS SQL"

    let residue =
        text
        |> fun value -> Regex.Replace(value, @"\bSQL\s+SECURITY\s+(?:DEFINER|INVOKER)\b", "", RegexOptions.IgnoreCase)
        |> fun value -> Regex.Replace(value, @"\b(?:NOT\s+)?DETERMINISTIC\b", "", RegexOptions.IgnoreCase)
        |> fun value -> Regex.Replace(value, @"\b(?:NO\s+SQL|CONTAINS\s+SQL|READS\s+SQL\s+DATA|MODIFIES\s+SQL\s+DATA)\b", "", RegexOptions.IgnoreCase)
        |> fun value -> Regex.Replace(value, @"\bLANGUAGE\s+SQL\b", "", RegexOptions.IgnoreCase)
        |> fun value -> Regex.Replace(value, @"\bCOMMENT\s+'(?:''|\\.|[^'])*'", "", RegexOptions.IgnoreCase)
        |> _.Trim()

    if residue = "" then
        Ok(security, deterministic, dataAccess)
    else
        Error(syntaxError text)

let private parseFunctionDefinition options parameters returnType body =
    match
        StoredProgram.parseParameters options parameters,
        Parser.parseColumnTypeWithOptions options returnType,
        StoredProgram.parseRoutine options (StoredProgram.tryCall options >> Option.isSome) body
    with
    | Ok parsedParameters, Ok parsedReturnType, Ok statements
        when parsedParameters |> List.exists (fun parameter -> parameter.Mode <> StoredProgram.In) ->
        Error(syntaxError parameters)
    | Ok parsedParameters, Ok parsedReturnType, Ok statements ->
        StoredProgram.validateFunction parsedParameters statements
        |> Result.mapError routineValidationError
        |> Result.bind (fun () ->
            if statements |> List.collect StoredProgram.resultSetStatements |> List.isEmpty |> not then
                Error(Err(1415, "Not allowed to return a result set from a function"))
            else
                statements
                |> List.collect StoredProgram.executableSqlStatements
                |> List.tryPick (function
                    | Select _
                    | Union _
                    | Insert _
                    | InsertSelect _
                    | Replace _
                    | ReplaceSelect _
                    | ReplaceSet _
                    | LoadData _
                    | Update _
                    | Delete _
                    | Do _ -> None
                    | _ -> Some(Err(1422, "Explicit or implicit commit is not allowed in stored function or trigger.")))
                |> function
                    | Some error -> Error error
                    | None -> Ok(parsedParameters, parsedReturnType, statements))
    | Error _, _, _ -> Error(syntaxError parameters)
    | _, Error _, _ -> Error(syntaxError returnType)
    | _, _, Error _ when Regex.IsMatch(body, @"\b(?:PREPARE|EXECUTE|DEALLOCATE\s+PREPARE)\b", RegexOptions.IgnoreCase) ->
        Error(Err(1336, "Dynamic SQL is not allowed in stored function or trigger"))
    | _, _, Error detail -> Error(parserError body detail)

// Definitions are immutable syntax; account, catalog, and session checks remain per invocation.
let private parsedFunctionDefinitions =
    BoundedConcurrentCache<
        struct (Parser.ParserOptions * string * string * string),
        StoredProgram.Parameter list * ColumnType * StoredProgram.Statement list
     >(256)

let private functionDefinition options (parameters: string) (returnType: string) (body: string) =
    let key = struct (options, parameters, returnType, body)

    match parsedFunctionDefinitions.TryGetValue key with
    | true, definition -> Ok definition
    | false, _ ->
        match parseFunctionDefinition options parameters returnType body with
        | Ok definition as parsed ->
            if int64 parameters.Length + int64 returnType.Length + int64 body.Length <= 16384L then
                parsedFunctionDefinitions.TryAdd(key, definition) |> ignore

            parsed
        | Error _ as error -> error

let private firstUnsafeStoredRoutineCall (registry: Functions.Registry) statements =
    statements
    |> List.collect StoredProgram.expressions
    |> List.tryPick (fun expression ->
        Expression.tryPick
            (function
            | FuncCall(name, _) ->
                registry.Extensions
                |> Map.tryFind (name.ToUpperInvariant())
                |> Option.filter (fun extension -> extension.DirectOnly || not extension.Deterministic)
                |> Option.map (fun _ -> name)
            | _ -> None)
            expression)

let private routineColumn name columnType =
    { Name = name
      Type = columnType
      NumericDisplay = None
      Nullable = true
      Default = None
      AutoIncrement = false
      PrimaryKey = false
      Unique = false
      OnUpdateCurrentTimestamp = false
      Generated = None
      Comment = ""
      Collation = None
      Charset = None
      ExpressionCollation = None
      Srid = None }

let private parameterColumn (parameter: StoredProgram.Parameter) =
    { routineColumn parameter.Name parameter.ColumnType with
        Collation = parameter.Collation
        Charset = parameter.Charset }

let private coerceRoutineValue (store: Store) column value =
    Storage.coerceValue store.ExecutionSettings.SqlMode.Strict column value
    |> Result.mapError (Storage.toMySqlError >> Err)

let private evaluateRoutineExpression (session: Session) expression =
    let variables = expressionVariables session
    let result = evaluateSessionExpression session variables expression

    { session with UserVariables = variables.UserVariables.Value }, result

type private RoutineOutputTarget =
    | UserVariableOutput of UserVariableRef
    | LocalVariableOutput of string

let private bindRoutineArguments
    database
    name
    (session: Session)
    (parameters: StoredProgram.Parameter list)
    (arguments: Expr list)
    =
    let rec loop
        current
        index
        (values: (StoredProgram.Parameter * Value) list)
        (outputs: (StoredProgram.Parameter * RoutineOutputTarget) list)
        (parameters: StoredProgram.Parameter list)
        (arguments: Expr list)
        =
        match parameters, arguments with
        | [], [] -> Ok(current, List.rev values, List.rev outputs)
        | parameter :: parameterRest, argument :: argumentRest ->
            match parameter.Mode with
            | StoredProgram.In ->
                let next, evaluated = evaluateRoutineExpression current argument

                evaluated
                |> Result.bind (fun value ->
                    loop next (index + 1) ((parameter, value) :: values) outputs parameterRest argumentRest)
            | StoredProgram.Out
            | StoredProgram.InOut ->
                match argument with
                | UserVariable target ->
                    match UserVariableRef.validationError target with
                    | Some message -> Error(Err(3061, message))
                    | None ->
                        let value =
                            if parameter.Mode = StoredProgram.Out then
                                VNull
                            else
                                current.UserVariables |> Map.tryFind target.Name |> Option.defaultValue VNull

                        loop
                            current
                            (index + 1)
                            ((parameter, value) :: values)
                            ((parameter, UserVariableOutput target) :: outputs)
                            parameterRest
                            argumentRest
                | Col name ->
                    match Executor.currentRoutineVariables () |> Option.bind (Map.tryFind name) with
                    | Some local ->
                        let value = if parameter.Mode = StoredProgram.Out then VNull else local.Value

                        loop
                            current
                            (index + 1)
                            ((parameter, value) :: values)
                            ((parameter, LocalVariableOutput name) :: outputs)
                            parameterRest
                            argumentRest
                    | None ->
                        Error(
                            Err(
                                1414,
                                sprintf
                                    "OUT or INOUT argument %d for routine %s.%s is not a variable or NEW pseudo-variable in BEFORE trigger"
                                    index
                                    database
                                    name
                            )
                        )
                | _ ->
                    Error(
                        Err(
                            1414,
                            sprintf
                                "OUT or INOUT argument %d for routine %s.%s is not a variable or NEW pseudo-variable in BEFORE trigger"
                                index
                                database
                                name
                        )
                    )
        | _ -> Error(Err(1318, sprintf "Incorrect number of arguments for PROCEDURE %s.%s" database name))

    loop session 1 [] [] parameters arguments

let private applyUserVariableOutputs variables outputs =
    outputs
    |> List.fold
        (fun state (name, value) ->
            state
            |> Result.bind (fun current ->
                if Map.containsKey name current || current.Count < maxUserVariables then
                    Ok(Map.add name value current)
                else
                    Error(Err(1105, "Too many user-defined variables"))))
        (Ok variables)

let private applyProcedureOutputs store variables routineVariables outputs =
    outputs
    |> List.fold
        (fun state (target, value) ->
            state
            |> Result.bind (fun (currentVariables, currentLocals) ->
                match target with
                | UserVariableOutput variable ->
                    if Map.containsKey variable.Name currentVariables || currentVariables.Count < maxUserVariables then
                        Ok(Map.add variable.Name value currentVariables, currentLocals)
                    else
                        Error(Err(1105, "Too many user-defined variables"))
                | LocalVariableOutput name ->
                    match currentLocals |> Option.bind (Map.tryFind name) with
                    | None -> Error(Err(1414, sprintf "OUT or INOUT target %s is not a local variable" name))
                    | Some local ->
                        coerceRoutineValue store local.Column value
                        |> Result.map (fun value ->
                            currentVariables,
                            currentLocals
                            |> Option.map (Map.add name { local with Value = value }))))
        (Ok(variables, routineVariables))

type private RoutineRun =
    { Session: Session
      Locals: Map<string, Executor.RoutineVariable>
      Results: (QueryResult * ColumnMetadata list) list
      AffectedRows: uint64
      Error: QueryResult option
      Flow: StoredProgram.Flow }

type private RoutineScope =
    { Conditions: Map<string, StoredProgram.ConditionValue>
      Statements: StoredProgram.Statement list
      ActiveError: SqlState.Error option
      StackedDiagnostics: StoredProgram.DiagnosticsSnapshot option }

let private executionErrorResult =
    function
    | Value.UnsignedOutOfRange -> Some(Err(1690, "BIGINT UNSIGNED value is out of range"))
    | Value.SignedOutOfRange -> Some(Err(1690, "BIGINT value is out of range"))
    | Functions.SqlError(code, message) -> Some(Err(code, message))
    | _ -> None

let private preservesDiagnostics parserOptions (sql: string) =
    match StoredProgram.parseDiagnostics parserOptions sql with
    | Ok(Some _) -> true
    | _ when
        showWarningsRe.IsMatch sql
        || showErrorsRe.IsMatch sql
        || showCountWarningsRe.IsMatch sql
        || showCountErrorsRe.IsMatch sql
        -> true
    | _ ->
        Regex.IsMatch(
            sql,
            @"^\s*SELECT\s+@@(?:SESSION\.)?(?:WARNING_COUNT|ERROR_COUNT)(?:\s+AS\s+\w+)?\s*$",
            RegexOptions.IgnoreCase
        )

let private runRoutineStatements
    (store: Store)
    (executeSql: Session -> Ast.Statement -> Session * QueryResult)
    (executeText: Session -> string -> Session * QueryResult)
    (initial: Session)
    (initialLocals: Map<string, Executor.RoutineVariable>)
    (statements: StoredProgram.Statement list)
    =
    let evaluate locals current expression =
        Executor.withRoutineVariables locals (fun () -> evaluateRoutineExpression current expression)

    let currentDiagnostics: StoredProgram.DiagnosticsSnapshot ref =
        ref
            { Conditions = []
              RowCount = 0L }
    let cursors = ref Map.empty<string, StoredProgram.Cursor>

    let updateDiagnostics generated result =
        let conditions = Diagnostics.complete (Executor.errorInfo result) generated

        let rowCount =
            match result with
            | Affected count -> int64 count
            | ResultSet _
            | Err _
            | MultipleResults _ -> -1L

        currentDiagnostics.Value <-
            { Conditions = conditions
              RowCount = rowCount }

    let executeWithDiagnostics preserve current execute =
        let execute () =
            try
                execute ()
            with error ->
                match executionErrorResult error with
                | Some result -> current, result
                | None -> reraise ()

        let (next, result), generated = Diagnostics.captureStatement execute
        if not preserve || Executor.errorInfo result |> Option.isSome then
            updateDiagnostics generated result
        next, result

    let valuesOfResultRow (session: Session) (row: string option list) =
        let valueAt index (value: string option) =
            match value, List.tryItem index session.LastResultColumnMetadata with
            | Some text, Some metadata when carriesRawBytes metadata ->
                VBytes(Encoding.Latin1.GetBytes text)
            | Some text, _ -> VString text
            | None, _ -> VNull

        row |> List.mapi valueAt

    let assignSelectedValues targets values locals =
        List.zip targets values
        |> List.fold
            (fun assigned (target, value) ->
                assigned
                |> Result.bind (fun locals ->
                    match Map.tryFind target locals with
                    | None -> Error(Err(1327, sprintf "Undeclared variable: %s" target))
                    | Some local ->
                        coerceRoutineValue store local.Column value
                        |> Result.map (fun value -> Map.add target { local with Value = value } locals)))
            (Ok locals)

    let clearDiagnostics () =
        currentDiagnostics.Value <-
            { Conditions = []
              RowCount = 0L }

    let evaluateSignalInformation locals current information =
        let rec loop current values =
            function
            | [] -> current, Ok(List.rev values)
            | (name, expression) :: rest ->
                let next, evaluated = evaluate locals current expression

                match evaluated with
                | Error error -> next, Error error
                | Ok value -> loop next ((name, value) :: values) rest

        loop current [] information

    let failed session locals results affectedRows error =
        { Session = session
          Locals = locals
          Results = List.rev results
          AffectedRows = affectedRows
          Error = Some error
          Flow = StoredProgram.Flow.Complete }

    let flowing session locals results affectedRows flow =
        { Session = session
          Locals = locals
          Results = List.rev results
          AffectedRows = affectedRows
          Error = None
          Flow = flow }

    let rec run scope current locals results affectedRows statements =
        match StoredProgram.nextStatement statements with
        | None ->
            { Session = current
              Locals = locals
              Results = List.rev results
              AffectedRows = affectedRows
              Error = None
              Flow = StoredProgram.Flow.Complete }
        | Some(statement, rest) ->
            match statement with
            | StoredProgram.Sql sql ->
                executeWithDiagnostics false current (fun () ->
                    Executor.withRoutineVariables locals (fun () -> executeSql current sql))
                ||> continueAfterSql scope locals results affectedRows rest
            | StoredProgram.SelectInto(sql, targets) ->
                let next, selected =
                    executeWithDiagnostics false current (fun () ->
                        Executor.withRoutineVariables locals (fun () -> executeSql current sql))

                match selected with
                | ResultSet(columns, _) when columns.Length <> targets.Length ->
                    handleQueryResult
                        scope
                        next
                        locals
                        results
                        affectedRows
                        rest
                        (Err(1222, "The used SELECT statements have a different number of columns"))
                | ResultSet(_, []) ->
                    let noData =
                        SqlState.createWithState
                            1329
                            "02000"
                            "No data - zero rows fetched, selected, or processed"

                    match StoredProgram.tryHandler scope.Conditions scope.Statements noData with
                    | Some _ -> handleCondition scope next locals results affectedRows rest noData
                    | None ->
                        let warning = Diagnostics.fromWarning noData

                        currentDiagnostics.Value <-
                            { Conditions = [ warning ]
                              RowCount = 0L }
                        run scope next locals results affectedRows rest
                | ResultSet(_, [ row ]) ->
                    let values = valuesOfResultRow next row
                    let assigned, generated = Diagnostics.captureStatement (fun () -> assignSelectedValues targets values locals)

                    match assigned with
                    | Ok locals ->
                        updateDiagnostics generated (Affected 0UL)
                        run scope next locals results affectedRows rest
                    | Error error ->
                        updateDiagnostics generated error
                        handleQueryResult scope next locals results affectedRows rest error
                | ResultSet _ ->
                    handleQueryResult
                        scope
                        next
                        locals
                        results
                        affectedRows
                        rest
                        (Err(1172, "Result consisted of more than one row"))
                | error -> handleQueryResult scope next locals results affectedRows rest error
            | StoredProgram.SetUserVariables assignments ->
                executeWithDiagnostics false current (fun () ->
                    Executor.withRoutineVariables locals (fun () -> executeUserVariableSet current assignments))
                ||> continueAfterSql scope locals results affectedRows rest
            | StoredProgram.TextSql sql ->
                let routineState = ref locals
                let current =
                    { current with
                        Diagnostics = currentDiagnostics.Value.Conditions
                        DiagnosticsCount = currentDiagnostics.Value.Conditions.Length
                        DiagnosticsErrorCount =
                            currentDiagnostics.Value.Conditions
                            |> List.sumBy (fun condition -> if condition.Level = Diagnostics.Error then 1 else 0) }
                let preserve = preservesDiagnostics (parserOptionsForSession current) sql

                let next, result =
                    executeWithDiagnostics preserve current (fun () ->
                        Executor.withRoutineVariableState routineState (fun () -> executeText current sql))

                continueAfterSql scope routineState.Value results affectedRows rest next result
            | StoredProgram.Declare declaration ->
                let next, evaluated =
                    match declaration.InitialValue with
                    | Some expression -> evaluate locals current expression
                    | None -> current, Ok VNull

                let column = routineColumn declaration.Name declaration.ColumnType

                match evaluated |> Result.bind (coerceRoutineValue store column) with
                | Error error -> handleQueryResult scope next locals results affectedRows rest error
                | Ok value ->
                    let locals =
                        Map.add declaration.Name { Executor.RoutineVariable.Column = column; Value = value } locals

                    run scope next locals results affectedRows rest
            | StoredProgram.DeclareCondition _
            | StoredProgram.DeclareHandler _ -> run scope current locals results affectedRows rest
            | StoredProgram.DeclareCursor(name, query) ->
                cursors.Value <- Map.add name (StoredProgram.cursor query) cursors.Value

                run scope current locals results affectedRows rest
            | StoredProgram.OpenCursor name ->
                match StoredProgram.tryOpenCursor name cursors.Value with
                | Result.Error error ->
                    handleQueryResult scope current locals results affectedRows rest (ErrInfo error)
                | Ok cursor ->
                    let next, opened =
                        executeWithDiagnostics false current (fun () ->
                            Executor.withRoutineVariables locals (fun () -> executeSql current cursor.Query))

                    match opened with
                    | ResultSet(columns, rows) ->
                        let rows =
                            rows
                            |> List.map (valuesOfResultRow next >> List.toArray)
                            |> List.toArray

                        cursors.Value <- StoredProgram.setCursorRows name columns.Length rows cursors.Value

                        run scope next locals results affectedRows rest
                    | error -> handleQueryResult scope next locals results affectedRows rest error
            | StoredProgram.FetchCursor(name, targets) ->
                match StoredProgram.tryFetchCursorRow name targets.Length cursors.Value with
                | Result.Error error ->
                    handleQueryResult scope current locals results affectedRows rest (ErrInfo error)
                | Ok(row, nextCursors) ->
                    cursors.Value <- nextCursors

                    let assigned, generated =
                        Diagnostics.captureStatement (fun () ->
                            List.zip targets (Array.toList row)
                            |> List.fold
                                (fun assigned (target, value) ->
                                    assigned
                                    |> Result.bind (fun locals ->
                                        match Map.tryFind target locals with
                                        | None -> Error(Err(1327, sprintf "Undeclared variable: %s" target))
                                        | Some local ->
                                            coerceRoutineValue store local.Column value
                                            |> Result.map (fun value ->
                                                Map.add target { local with Value = value } locals)))
                                (Ok locals))

                    match assigned with
                    | Ok locals ->
                        updateDiagnostics generated (Affected 0UL)
                        run scope current locals results affectedRows rest
                    | Error error ->
                        updateDiagnostics generated error
                        handleQueryResult scope current locals results affectedRows rest error
            | StoredProgram.CloseCursor name ->
                match StoredProgram.tryCloseCursor name cursors.Value with
                | Result.Error error ->
                    handleQueryResult scope current locals results affectedRows rest (ErrInfo error)
                | Ok nextCursors ->
                    cursors.Value <- nextCursors
                    updateDiagnostics { BeforeError = []; AfterError = []; Count = 0; ErrorCount = 0; Limit = 1024 } (Affected 0UL)
                    run scope current locals results affectedRows rest
            | StoredProgram.GetDiagnostics diagnostics ->
                runDiagnostics scope diagnostics current locals results affectedRows rest
            | StoredProgram.Signal(condition, information) ->
                runSignal scope None (Some condition) information current locals results affectedRows rest
            | StoredProgram.Resignal(condition, information) ->
                runSignal scope scope.ActiveError condition information current locals results affectedRows rest
            | StoredProgram.SetLocal(localName, expression) ->
                match Map.tryFind localName locals with
                | None ->
                    handleQueryResult
                        scope
                        current
                        locals
                        results
                        affectedRows
                        rest
                        (Err(1193, sprintf "Unknown system variable '%s'" localName))
                | Some local ->
                    let next, evaluated = evaluate locals current expression

                    match evaluated |> Result.bind (coerceRoutineValue store local.Column) with
                    | Error error -> handleQueryResult scope next locals results affectedRows rest error
                    | Ok value ->
                        let locals = Map.add localName { local with Value = value } locals
                        clearDiagnostics ()
                        run scope next locals results affectedRows rest
            | StoredProgram.Return expression ->
                let next, evaluated = evaluate locals current expression

                match evaluated with
                | Error error -> handleQueryResult scope next locals results affectedRows rest error
                | Ok value -> flowing next locals results affectedRows (StoredProgram.Flow.Return value)
            | StoredProgram.If(condition, whenTrue, whenFalse) ->
                let next, evaluated = evaluate locals current condition

                match evaluated with
                | Error error -> handleQueryResult scope next locals results affectedRows rest error
                | Ok value ->
                    let branch = if Value.truthy value = Some true then whenTrue else whenFalse
                    run scope next locals [] 0UL branch |> continueAfterNested scope rest results affectedRows
            | StoredProgram.Block(label, body) ->
                let beforeCursors = cursors.Value
                let blockScope =
                    { Conditions = StoredProgram.conditionDefinitions scope.Conditions body
                      Statements = body
                      ActiveError = scope.ActiveError
                      StackedDiagnostics = scope.StackedDiagnostics }

                let blockRun = run blockScope current locals [] 0UL body
                cursors.Value <- StoredProgram.restoreOuterCursors body beforeCursors cursors.Value
                let flow =
                    match blockRun.Flow, label with
                    | StoredProgram.Flow.Leave target, Some label when target = label -> StoredProgram.Flow.Complete
                    | StoredProgram.Flow.ExitHandler, _ -> StoredProgram.Flow.Complete
                    | flow, _ -> flow

                { blockRun with
                    Locals = StoredProgram.restoreOuterScope body locals blockRun.Locals
                    Flow = flow }
                |> continueAfterNested scope rest results affectedRows
            | StoredProgram.Case(selector, branches, otherwise) ->
                let branchSelector = StoredProgram.caseBranchIndexExpression selector branches

                let next, selected = evaluate locals current branchSelector

                match selected with
                | Error error -> handleQueryResult scope next locals results affectedRows rest error
                | Ok(VInt index) when index >= 0L ->
                    branches
                    |> List.item (int index)
                    |> snd
                    |> run scope next locals [] 0UL
                    |> continueAfterNested scope rest results affectedRows
                | Ok _ ->
                    match otherwise with
                    | None ->
                        handleQueryResult
                            scope
                            next
                            locals
                            results
                            affectedRows
                            rest
                            (Err(1339, "Case not found for CASE statement"))
                    | Some body ->
                        run scope next locals [] 0UL body
                        |> continueAfterNested scope rest results affectedRows
            | StoredProgram.While(label, condition, body) ->
                let rec iterate current locals results affectedRows =
                    Limits.checkQueryInterruption Storage.queryCancellation.Value
                    let next, evaluated = evaluate locals current condition

                    match evaluated with
                    | Error error -> handleQueryResult scope next locals results affectedRows rest error
                    | Ok value when Value.truthy value <> Some true -> run scope next locals results affectedRows rest
                    | Ok _ ->
                        let bodyRun = run scope next locals [] 0UL body
                        let results = List.rev bodyRun.Results @ results
                        let affectedRows = affectedRows + bodyRun.AffectedRows

                        match bodyRun.Error, bodyRun.Flow with
                        | Some error, _ -> failed bodyRun.Session bodyRun.Locals results affectedRows error
                        | None, StoredProgram.Flow.Leave target when label = Some target ->
                            run scope bodyRun.Session bodyRun.Locals results affectedRows rest
                        | None, StoredProgram.Flow.Iterate target when label = Some target ->
                            iterate bodyRun.Session bodyRun.Locals results affectedRows
                        | None, StoredProgram.Flow.Complete -> iterate bodyRun.Session bodyRun.Locals results affectedRows
                        | None, flow -> flowing bodyRun.Session bodyRun.Locals results affectedRows flow

                iterate current locals results affectedRows
            | StoredProgram.Repeat(label, body, until) ->
                let rec iterate current locals results affectedRows =
                    Limits.checkQueryInterruption Storage.queryCancellation.Value
                    let bodyRun = run scope current locals [] 0UL body
                    let results = List.rev bodyRun.Results @ results
                    let affectedRows = affectedRows + bodyRun.AffectedRows

                    match bodyRun.Error, bodyRun.Flow with
                    | Some error, _ -> failed bodyRun.Session bodyRun.Locals results affectedRows error
                    | None, StoredProgram.Flow.Leave target when label = Some target ->
                        run scope bodyRun.Session bodyRun.Locals results affectedRows rest
                    | None, StoredProgram.Flow.Iterate target when label = Some target ->
                        iterate bodyRun.Session bodyRun.Locals results affectedRows
                    | None, StoredProgram.Flow.Complete ->
                        let next, evaluated = evaluate bodyRun.Locals bodyRun.Session until

                        match evaluated with
                        | Error error ->
                            handleQueryResult scope next bodyRun.Locals results affectedRows rest error
                        | Ok value when Value.truthy value = Some true ->
                            run scope next bodyRun.Locals results affectedRows rest
                        | Ok _ -> iterate next bodyRun.Locals results affectedRows
                    | None, flow -> flowing bodyRun.Session bodyRun.Locals results affectedRows flow

                iterate current locals results affectedRows
            | StoredProgram.Loop(label, body) ->
                let rec iterate current locals results affectedRows =
                    Limits.checkQueryInterruption Storage.queryCancellation.Value
                    let bodyRun = run scope current locals [] 0UL body
                    let results = List.rev bodyRun.Results @ results
                    let affectedRows = affectedRows + bodyRun.AffectedRows

                    match bodyRun.Error, bodyRun.Flow with
                    | Some error, _ -> failed bodyRun.Session bodyRun.Locals results affectedRows error
                    | None, StoredProgram.Flow.Leave target when label = Some target ->
                        run scope bodyRun.Session bodyRun.Locals results affectedRows rest
                    | None, StoredProgram.Flow.Iterate target when label = Some target ->
                        iterate bodyRun.Session bodyRun.Locals results affectedRows
                    | None, StoredProgram.Flow.Complete -> iterate bodyRun.Session bodyRun.Locals results affectedRows
                    | None, flow -> flowing bodyRun.Session bodyRun.Locals results affectedRows flow

                iterate current locals results affectedRows
            | StoredProgram.Leave label -> flowing current locals results affectedRows (StoredProgram.Flow.Leave label)
            | StoredProgram.Iterate label -> flowing current locals results affectedRows (StoredProgram.Flow.Iterate label)

    and continueAfterNested scope rest results affectedRows nested =
        let results = List.rev nested.Results @ results
        let affectedRows = affectedRows + nested.AffectedRows

        match nested.Error, nested.Flow with
        | Some result, _ ->
            match Executor.errorInfo result with
            | Some error -> handleCondition scope nested.Session nested.Locals results affectedRows rest error
            | None -> failed nested.Session nested.Locals results affectedRows result
        | None, StoredProgram.Flow.Complete -> run scope nested.Session nested.Locals results affectedRows rest
        | None, flow -> flowing nested.Session nested.Locals results affectedRows flow

    and continueAfterResultCollection scope locals results affectedRows rest next =
        function
        | [] -> run scope next locals results affectedRows rest
        | (result, metadata) :: remaining ->
            match result with
            | Err _ ->
                match Executor.errorInfo result with
                | Some error -> handleCondition scope next locals results affectedRows rest error
                | None -> failed next locals results affectedRows result
            | ResultSet _ ->
                continueAfterResultCollection
                    scope
                    locals
                    ((result, metadata) :: results)
                    affectedRows
                    rest
                    next
                    remaining
            | Affected count ->
                continueAfterResultCollection scope locals results (affectedRows + count) rest next remaining
            | MultipleResults nested ->
                continueAfterResultCollection scope locals results affectedRows rest next (nested @ remaining)

    and continueAfterSql scope locals results affectedRows rest next result =
        match result with
        | Err _ ->
            match Executor.errorInfo result with
            | Some error -> handleCondition scope next locals results affectedRows rest error
            | None -> failed next locals results affectedRows result
        | ResultSet _ -> run scope next locals ((result, next.LastResultColumnMetadata) :: results) affectedRows rest
        | Affected count -> run scope next locals results (affectedRows + count) rest
        | MultipleResults nested ->
            continueAfterResultCollection scope locals results affectedRows rest next nested

    and handleQueryResult scope current locals results affectedRows rest result =
        match Executor.errorInfo result with
        | Some error -> handleCondition scope current locals results affectedRows rest error
        | None -> failed current locals results affectedRows result

    and runSignal scope original condition information current locals results affectedRows rest =
        let next, evaluated = evaluateSignalInformation locals current information

        match evaluated with
        | Error result -> handleQueryResult scope next locals results affectedRows rest result
        | Ok information ->
            match StoredProgram.signalError scope.Conditions original condition information with
            | Error(code, message) ->
                handleCondition scope next locals results affectedRows rest (SqlState.create code message)
            | Ok error -> handleCondition scope next locals results affectedRows rest error

    and runDiagnostics scope diagnostics current locals results affectedRows rest =
        let snapshot =
            match diagnostics.Area with
            | StoredProgram.Current -> Ok currentDiagnostics.Value
            | StoredProgram.Stacked ->
                match scope.StackedDiagnostics with
                | Some snapshot -> Ok snapshot
                | None -> Error(ErrState(3004, "0Z002", "GET STACKED DIAGNOSTICS when handler not active"))

        match snapshot with
        | Error result -> handleQueryResult scope current locals results affectedRows rest result
        | Ok snapshot ->
            let next, conditionNumber =
                match diagnostics.Request with
                | StoredProgram.ConditionInformation(expression, _) ->
                    let next, evaluated = evaluate locals current expression
                    next, evaluated |> Result.map StoredProgram.tryDiagnosticsConditionNumber
                | StoredProgram.StatementInformation _ -> current, Ok None

            match conditionNumber with
            | Error result -> handleQueryResult scope next locals results affectedRows rest result
            | Ok conditionNumber ->
                match StoredProgram.diagnosticsAssignments snapshot diagnostics.Request conditionNumber with
                | None ->
                    currentDiagnostics.Value <-
                        { Conditions = [ Diagnostics.invalidConditionNumber ]
                          RowCount = -1L }

                    run scope next locals results affectedRows rest
                | Some assignments ->
                    applyDiagnosticsAssignments next locals assignments
                    |> function
                        | Error result -> handleQueryResult scope next locals results affectedRows rest result
                        | Ok(next, locals) -> run scope next locals results affectedRows rest

    and applyDiagnosticsAssignments
        (current: Session)
        (locals: Map<string, Executor.RoutineVariable>)
        assignments
        =
        let rec apply (current: Session) locals =
            function
            | [] -> Ok(current, locals)
            | (StoredProgram.LocalVariable name, value) :: rest ->
                match Map.tryFind name locals with
                | None -> Error(Err(1327, sprintf "Undeclared variable: %s" name))
                | Some local ->
                    match coerceRoutineValue store local.Column value with
                    | Error result -> Error result
                    | Ok value ->
                        apply current (Map.add name { local with Value = value } locals) rest
            | (StoredProgram.UserVariable variable, value) :: rest ->
                match UserVariableRef.validationError variable with
                | Some message -> Error(Err(3061, message))
                | None
                    when not (Map.containsKey variable.Name current.UserVariables)
                         && current.UserVariables.Count >= maxUserVariables ->
                    Error(Err(1105, "Too many user-defined variables"))
                | None ->
                    let current =
                        { current with
                            UserVariables = Map.add variable.Name (Value.materialize value) current.UserVariables }

                    apply current locals rest

        apply current locals assignments

    and handleCondition scope current locals results affectedRows rest error =
        currentDiagnostics.Value <- StoredProgram.diagnosticsForError currentDiagnostics.Value error

        match StoredProgram.tryHandler scope.Conditions scope.Statements error with
        | None when StoredProgram.isWarning error ->
            run scope current locals results affectedRows rest
        | None -> failed current locals results affectedRows (ErrInfo error)
        | Some(action, body) ->
            let handlerScope =
                { scope with
                    Statements = []
                    ActiveError = Some error
                    StackedDiagnostics = Some currentDiagnostics.Value }

            let handled = run handlerScope current locals [] 0UL [ body ]
            let results = List.rev handled.Results @ results
            let affectedRows = affectedRows + handled.AffectedRows

            match handled.Error, handled.Flow with
            | Some result, _ -> failed handled.Session handled.Locals results affectedRows result
            | None, StoredProgram.Flow.Complete ->
                match action with
                | StoredProgram.HandlerAction.Continue ->
                    run scope handled.Session handled.Locals results affectedRows rest
                | StoredProgram.HandlerAction.Exit ->
                    flowing handled.Session handled.Locals results affectedRows StoredProgram.Flow.ExitHandler
            | None, flow -> flowing handled.Session handled.Locals results affectedRows flow

    let scope =
        { Conditions = StoredProgram.conditionDefinitions Map.empty statements
          Statements = statements
          ActiveError = None
          StackedDiagnostics = None }

    let outcome = run scope initial initialLocals [] 0UL statements

    if outcome.Error.IsNone then
        currentDiagnostics.Value.Conditions |> List.iter Diagnostics.record

    outcome

let private storedExecutionVariables sqlMode characterSetClient collationConnection variables =
    variables
    |> Map.add "sql_mode" (Some sqlMode)
    |> Map.add "character_set_client" (Some characterSetClient)
    |> Map.add "character_set_connection" (Some characterSetClient)
    |> Map.add "collation_connection" (Some collationConnection)

let private restoreRoutineVariables original changed variables =
    [ "sql_mode"; "character_set_client"; "character_set_connection"; "collation_connection" ]
    |> List.fold
        (fun restored name ->
            if Set.contains name changed then
                restored
            else
                match Map.tryFind name original with
                | Some value -> Map.add name value restored
                | None -> Map.remove name restored)
        variables

let private mergeRoutineExecutionSettings original changed result =
    let changedAny names = names |> List.exists (fun name -> Set.contains name changed)

    { SqlModeText = if changedAny [ "sql_mode" ] then result.SqlModeText else original.SqlModeText
      SqlMode = if changedAny [ "sql_mode" ] then result.SqlMode else original.SqlMode
      ConnectionCharset =
        if changedAny [ "character_set_client"; "character_set_connection" ] then
            result.ConnectionCharset
        else
            original.ConnectionCharset
      ConnectionCollation =
        if changedAny [ "collation_connection" ] then
            result.ConnectionCollation
        else
            original.ConnectionCollation
      TimeZone = result.TimeZone }

let private invalidDiagnosticsCondition session =
    { session with
        Diagnostics = [ Diagnostics.invalidConditionNumber ]
        DiagnosticsCount = 1
        DiagnosticsErrorCount = 1 }, Affected 0UL

let private runTextDiagnostics session (diagnostics: StoredProgram.DiagnosticsStatement) =
    match diagnostics.Area with
    | StoredProgram.Stacked ->
        session, ErrState(3004, "0Z002", "GET STACKED DIAGNOSTICS when handler not active")
    | StoredProgram.Current ->
        let snapshot: StoredProgram.DiagnosticsSnapshot =
            { Conditions = session.Diagnostics
              RowCount = session.LastRowCount }

        let next, conditionNumber =
            match diagnostics.Request with
            | StoredProgram.ConditionInformation(expression, _) ->
                let next, result = evaluateRoutineExpression session expression
                next, result |> Result.map StoredProgram.tryDiagnosticsConditionNumber
            | StoredProgram.StatementInformation _ -> session, Ok None

        match conditionNumber with
        | Error result -> next, result
        | Ok conditionNumber ->
            match StoredProgram.diagnosticsAssignments snapshot diagnostics.Request conditionNumber with
            | None -> invalidDiagnosticsCondition next
            | Some assignments ->
                assignments
                |> traverse (fun (target, value) ->
                    match target with
                    | StoredProgram.UserVariable variable ->
                        match UserVariableRef.validationError variable with
                        | Some message -> Error(Err(3061, message))
                        | None -> Ok(variable.Name, value)
                    | StoredProgram.LocalVariable name -> Error(Err(1327, sprintf "Undeclared variable: %s" name)))
                |> Result.bind (applyUserVariableOutputs next.UserVariables)
                |> function
                    | Error result -> next, result
                    | Ok variables -> { next with UserVariables = variables }, Affected 0UL

let private validEventBody options (body: string) =
    match StoredProgram.parseRoutine options (isSupportedStoredProgramText options) body with
    | Ok statements -> StoredProgram.validate [] statements |> Result.isOk
    | Error _ -> false

let private evaluateEventTiming (session: Session) options (schedule: string) =
    let statementTime = Functions.truncateToSecond DateTime.Now
    let currentTimeFunctions = set [ "CURRENT_TIMESTAMP"; "LOCALTIME"; "LOCALTIMESTAMP"; "NOW" ]

    let stabilizeCurrentTime =
        Expression.rewrite (function
            | FuncCall(name, _) when currentTimeFunctions.Contains(name.ToUpperInvariant()) ->
                Some(Lit(VDateTime statementTime))
            | _ -> None)

    let evaluate current expression =
        match Parser.parseExpressionWithOptions options expression with
        | Error _ -> current, Error(syntaxError expression)
        | Ok parsed ->
            let next, result = evaluateRoutineExpression current (stabilizeCurrentTime parsed)
            next, result |> Result.mapError id

    let evaluateDateTime current expression error =
        let next, result = evaluate current expression

        next,
        result
        |> Result.bind (fun value ->
            Functions.tryDateTimeValue value
            |> Option.map (Functions.truncateToSecond >> Ok)
            |> Option.defaultValue (Error error))

    match Event.tryParseSchedule options schedule with
    | None -> session, Error(syntaxError schedule)
    | Some(Event.ScheduleSpec.At expression) ->
        let error = Err(1525, sprintf "Incorrect AT value: '%s'" expression)
        let next, evaluated = evaluateDateTime session expression error
        next, evaluated |> Result.map Event.Timing.OneTime
    | Some(Event.ScheduleSpec.Every(valueExpression, field, startsExpression, endsExpression)) ->
        let next, intervalValue = evaluate session valueExpression

        match intervalValue |> Result.bind (toText >> Option.map Ok >> Option.defaultValue (Error(Err(1542, "INTERVAL is either not positive or too big")))) with
        | Error error -> next, Error error
        | Ok intervalValue ->
            let next, starts =
                match startsExpression with
                | None -> next, Ok statementTime
                | Some expression ->
                    evaluateDateTime
                        next
                        expression
                        (Err(1543, "ENDS is either invalid or before STARTS"))

            match starts with
            | Error error -> next, Error error
            | Ok starts ->
                let next, ends =
                    match endsExpression with
                    | None -> next, Ok None
                    | Some expression ->
                        let next, result =
                            evaluateDateTime
                                next
                                expression
                                (Err(1543, "ENDS is either invalid or before STARTS"))

                        next, result |> Result.map Some

                match ends with
                | Error error -> next, Error error
                | Ok(Some ends) when ends < starts -> next, Error(Err(1543, "ENDS is either invalid or before STARTS"))
                | Ok ends ->
                    match Event.tryRecurringTiming intervalValue field starts ends with
                    | Some timing -> next, Ok timing
                    | None -> next, Error(Err(1542, "INTERVAL is either not positive or too big"))

let private raiseFunctionError result =
    match Executor.errorInfo result with
    | Some error -> raise (Diagnostics.RaisedCondition error)
    | None -> raise (Diagnostics.EvaluationError(1105, "Stored function execution failed"))

let rec private invokeStoredFunction
    executeText
    (declaredSession: Session)
    (routine: SystemCatalog.StoredFunction.Entry)
    (arguments: Value list)
    =
    let callerVariables = Executor.currentUserVariables ()
    let caller = storedFunctionSession.Value |> Option.defaultValue declaredSession
    let caller =
        match Executor.currentScalarExecutionStore (), caller.Tx with
        | Some store, Some transaction -> { caller with Tx = Some { transaction with Snapshot = store } }
        | Some store, None -> { caller with Store = store }
        | None, _ -> caller
    let caller =
        match callerVariables with
        | Some variables -> { caller with UserVariables = variables.Value }
        | None -> caller
    let caller =
        match Executor.currentScalarExecutionAccount () with
        | Some account ->
            { caller with
                User = account.Name
                AccountHost = account.Host
                ActiveRoles =
                    if Auth.sameAccount account (accountOf caller) then caller.ActiveRoles else [] }
        | None -> caller

    let caller = withStoredFunctions executeText caller (storedFunctionEntries caller.Store)
    let calls = storedFunctionCalls.Value |> Option.defaultValue []
    let key = routine.Schema.ToLowerInvariant(), routine.Name.ToLowerInvariant()

    if List.contains key calls then
        raise (Diagnostics.EvaluationError(1424, "Recursive stored functions and triggers are not allowed"))

    match checkSessionAccess caller caller.Store [ "EXECUTE", Auth.OnDb routine.Schema ] with
    | Error(code, message) -> raise (Diagnostics.EvaluationError(code, message))
    | Ok() -> ()

    let executionAccount =
        if routine.SecurityType.Equals("INVOKER", StringComparison.OrdinalIgnoreCase) then
            accountOf caller
        else
            match Auth.tryParseAccount routine.Definer with
            | Some account when Auth.tryUserRowForAccount caller.Store account |> Option.isSome -> account
            | _ -> raise (Diagnostics.EvaluationError(1449, sprintf "The user specified as a definer ('%s') does not exist" routine.Definer))

    let options = SqlMode.parserOptionsFor routine.SqlMode

    emitRoutineHintDiagnostics caller "FUNCTION" routine.Schema routine.Name options routine.Definition

    let parameters, returnType, statements =
        match functionDefinition options routine.Parameters routine.ReturnType routine.Definition with
        | Ok definition -> definition
        | Error error -> raiseFunctionError error

    match Executor.currentDirectOnlyRestriction (), firstUnsafeStoredRoutineCall caller.CustomFunctions statements with
    | Some what, Some name ->
        raise (Diagnostics.EvaluationError(3102, sprintf "Expression of %s contains a disallowed function: %s" what name))
    | _ -> ()

    let expressionPrivileges =
        let expressions =
            statements
            |> List.collect StoredProgram.expressions
            |> List.collect (Auth.requiredPrivilegesForExpression routine.Schema)

        let cursorQueries =
            statements
            |> List.collect StoredProgram.sqlStatements
            |> List.collect (Auth.requiredPrivilegesInStore caller.Store routine.Schema)

        List.distinct (expressions @ cursorQueries)

    let expressionAccess =
        if Auth.sameAccount executionAccount (accountOf caller) then
            checkSessionAccess caller caller.Store expressionPrivileges
        else
            Auth.checkForAccount caller.Store executionAccount expressionPrivileges

    match expressionAccess with
    | Error(code, message) -> raise (Diagnostics.EvaluationError(code, message))
    | Ok() -> ()

    if parameters.Length <> arguments.Length then
        raise (
            Diagnostics.EvaluationError(
                1318,
                sprintf
                    "Incorrect number of arguments for FUNCTION %s.%s; expected %d, got %d"
                    routine.Schema
                    routine.Name
                    parameters.Length
                    arguments.Length
            )
        )

    let executionStore = Session.currentStore caller
    let capturedSettings =
        ExecutionSettings.forStoredObject
            executionStore.ExecutionSettings.TimeZone
            routine.SqlMode
            routine.CharacterSetClient
            routine.CollationConnection

    let executionSession =
        { caller with
            User = executionAccount.Name
            AccountHost = executionAccount.Host
            Database = Some routine.Schema
            RoutineStack = ("FUNCTION", routine.Schema, routine.Name) :: caller.RoutineStack
            Variables =
                storedExecutionVariables
                    routine.SqlMode
                    routine.CharacterSetClient
                    routine.CollationConnection
                    caller.Variables }

    let initializeParameter ((parameter: StoredProgram.Parameter), value) =
        let column = parameterColumn parameter

        coerceRoutineValue executionStore column value
        |> Result.map (fun value -> parameter.Name, { Executor.RoutineVariable.Column = column; Value = value })

    let locals =
        match List.zip parameters arguments |> traverse initializeParameter with
        | Ok initialized -> Map.ofList initialized
        | Error error -> raiseFunctionError error

    let run () =
        Executor.withSynchronousFunctionDatabase (Some routine.Schema) (fun () ->
            runRoutineStatements
                executionStore
                executeParsed
                executeText
                executionSession
                locals
                statements)

    use nesting =
        match Limits.tryAcquireStoredProgramFrame () with
        | Some nesting -> nesting
        | None -> raise (Diagnostics.EvaluationError(1436, "Thread stack overrun while executing stored programs"))

    let outcome =
        DynamicScope.withValue storedFunctionCalls (Some(key :: calls)) (fun () ->
            DynamicScope.withThreadValue storedFunctionSession (Some executionSession) (fun () ->
                Storage.withExecutionSettings executionStore capturedSettings run))

    // User variables belong to the invoking session even when the function fails.
    callerVariables |> Option.iter (fun variables -> variables.Value <- outcome.Session.UserVariables)

    match outcome.Error, outcome.Results, outcome.Flow with
    | Some error, _, _ -> raiseFunctionError error
    | None, _ :: _, _ -> raise (Diagnostics.EvaluationError(1415, "Not allowed to return a result set from a function"))
    | None, [], StoredProgram.Flow.Return value ->
        let column = routineColumn routine.Name returnType

        match coerceRoutineValue executionStore column value with
        | Ok value -> value
        | Error error -> raiseFunctionError error
    | None, [], _ ->
        raise (
            Diagnostics.EvaluationError(
                1321,
                sprintf "FUNCTION %s.%s ended without RETURN" routine.Schema routine.Name
            )
        )

and private withStoredFunctions executeText current functions =
    let registry =
        registerStoredFunctions current.CustomFunctions functions (fun routine arguments ->
            if Executor.isMetadataProbe () then VNull
            else invokeStoredFunction executeText current routine arguments)

    { current with CustomFunctions = registry }

let private withStoredFunctionRegistry executeText session execute =
    let functions = storedFunctionEntries session.Store
    // Most statements have no stored functions to add to the session registry.
    // In that case there is no temporary registry to restore afterward.
    if List.isEmpty functions then execute session
    else
        let customFunctions = session.CustomFunctions
        let decorated = withStoredFunctions executeText session functions
        let executed, result = execute decorated
        { executed with CustomFunctions = customFunctions }, result

let private normalizeDispatchedSql parserOptions rawSql =
    (Parser.stripVersionCommentsWithOptions parserOptions rawSql).Trim().TrimEnd(';').Trim()

let private withSessionStatementHints (session: Session) options (sql: string) (command: string) body =
    let scope, emitWarnings =
        if not (sql.Contains("/*+", StringComparison.Ordinal)) then StandaloneStatement, true
        elif not session.RoutineStack.IsEmpty then StoredRoutine, false
        elif command.StartsWith("CREATE", StringComparison.OrdinalIgnoreCase) then
            match tryTextRoutineCommand command with
            | Some(CreateProcedure _ | CreateFunction _) -> StoredRoutine, true
            | _ -> StandaloneStatement, true
        else StandaloneStatement, true
    withStatementHintsCore session scope emitWarnings options sql body

/// Binds prepared-statement parameter `Value`s into a parsed `Statement`,
/// replacing every `Placeholder i` with `Lit values.[i]`. Total — after this
/// no `Placeholder` survives and the statement executes through the ordinary
/// path. This walk is the one place that must touch every expression position
/// in the AST, so a placeholder in any legal spot gets bound; DDL is left as
/// the `_` pass-through since MySQL never accepts a `?` there.
let private runFilteredShow session command probe condition =
    let run command =
        let current, result = runProbe session command probe
        match result with
        | ResultSet(names, rows) ->
            current, filterShowRows (parserOptionsForSession session) (registryFor session) condition names rows
        | _ -> current, result

    match probe, showTablesRe.Match command with
    | ShowTables, matched when not matched.Groups.[1].Success ->
        // Table_type can be filtered even when the command does not display it.
        match run (Regex(@"^SHOW\s+", RegexOptions.IgnoreCase).Replace(command, "SHOW FULL ", 1)) with
        | current, ResultSet(names, rows) -> current, ResultSet(List.truncate 1 names, rows |> List.map (List.truncate 1))
        | failed -> failed
    | _ -> run command

let rec private dispatch (session: Session) (rawSql: string) : Session * QueryResult =
    let parserOptions = parserOptionsForSession session
    let sql = normalizeDispatchedSql parserOptions rawSql

    withSessionStatementHints session parserOptions rawSql sql (fun () ->
        withTriggerSessionExecution session (fun () ->
            dispatchNormalized session rawSql parserOptions sql))

and private withTriggerSessionExecution session body =
    let executeTriggerSessionStatement (context: Executor.TriggerSessionExecution) statement =
        let triggerSession =
            { session with
                User = context.TriggerAccount.Name
                AccountHost = context.TriggerAccount.Host
                ActiveRoles = []
                Database = Some context.TriggerDatabase
                UserVariables = context.TriggerUserVariables.Value
                Store = context.TriggerStore
                Tx = None
                CustomFunctions = context.TriggerRegistry
                RoutineStack = ("TRIGGER", context.TriggerDatabase, "") :: session.RoutineStack }

        let executed, result =
            DynamicScope.withValue storedProgramProtectedTables context.TriggerProtectedTables (fun () ->
                match statement with
                | Executor.TriggerText sql -> dispatch triggerSession sql
                | Executor.TriggerUserVariables assignments -> executeUserVariableSet triggerSession assignments)

        context.TriggerUserVariables.Value <- executed.UserVariables
        result

    Executor.withTriggerSessionExecutor executeTriggerSessionStatement body

and private dispatchNormalized session rawSql parserOptions sql =

    // A mysqldump preamble/postamble is a run of `/*!NNNNN ... */;` lines;
    // once the version comment above strips down to nothing (or this was a
    // plain `/* ... */`/`-- ...` comment to begin with), what's left is a
    // no-op, same as real MySQL's `Query OK, 0 rows affected` for it —
    // not a syntax error.
    let runTextPrepared command =
        let statusCommand =
            match command with
            | PrepareText _ -> InformationSchema.StatusCommand.prepareSql
            | ExecuteText _ -> InformationSchema.StatusCommand.executeSql
            | DeallocateText _ -> InformationSchema.StatusCommand.deallocateSql

        InformationSchema.recordCommand session.StatusCounters statusCommand

        match command with
        | PrepareText(name, source) ->
            let session = { session with TextStatements = Map.remove name session.TextStatements }

            let sql =
                match source with
                | PreparedLiteral text ->
                    let charset =
                        session.Store.ExecutionSettings.ConnectionCollation.Name
                        |> Collation.charsetOfCollation
                        |> Charset.canonicalName
                    // Quoted preparation sources use the server's UTF8MB3 text;
                    // matching bytes bypass conversion, as user-variable sources do.
                    let text = if charset = "utf8mb3" then text else Charset.transcodeText "utf8mb3" text
                    Some text
                | PreparedVariable variable ->
                    session.UserVariables |> Map.tryFind variable.Name |> Option.bind toText

            match sql with
            | None -> session, syntaxError "PREPARE source"
            | Some sql ->
                Session.recordGeneralCommand session "Prepare" sql
                match prepareStatementForSession session sql with
                | Error(code, message) -> session, Err(code, message)
                | Ok(ast, count) when session.TextStatements.Count + session.Statements.Count < Limits.maxPreparedStmtCount ->
                    let statement = createPreparedStatement session sql ast count

                    { session with TextStatements = Map.add name statement session.TextStatements }, Affected 0UL
                | Ok _ ->
                    session,
                    Err(
                        1461,
                        sprintf
                            "Can't create more than max_prepared_stmt_count statements (current value: %d)"
                            Limits.maxPreparedStmtCount
                    )
        | ExecuteText(name, variables) ->
            match Map.tryFind name session.TextStatements with
            | None -> session, Err(1243, sprintf "Unknown prepared statement handler (%s) given to EXECUTE" name)
            | Some statement when statement.ParamCount <> variables.Length ->
                session,
                Err(
                    1210,
                    sprintf "Incorrect arguments to EXECUTE (expected %d, got %d)" statement.ParamCount variables.Length
                )
            | Some statement ->
                let values =
                    variables
                    |> List.map (fun variable -> session.UserVariables |> Map.tryFind variable.Name |> Option.defaultValue VNull)

                let expandedSql () =
                    substitutePlaceholdersWithOptions
                        parserOptions
                        statement.Sql
                        (values |> List.map (valueToSqlLiteralWithOptions parserOptions))

                if Session.generalLogTableEnabled session.Store then
                    Session.recordGeneralCommand session "Execute" (expandedSql ())

                match statement.Ast with
                | Some ast ->
                    withPreparedStatementHints session parserOptions statement.Sql (fun () ->
                        withStoredFunctionRegistry dispatch session (fun current ->
                            withPreparedDatabase current statement (fun current ->
                                match bindPreparedPlaceholders PreparedMetadata.UserVariables current statement ast values with
                                | Ok(updated, bound) ->
                                    let current = { current with TextStatements = Map.add name updated current.TextStatements }
                                    Executor.withSynchronousDivisionPrecisionIncrement updated.DivisionPrecisionIncrement (fun () ->
                                        executeParsedWithFunctionDatabase updated.PreparationDatabase current bound)
                                | Error(code, message) -> current, Err(code, message))))
                | None ->
                    withPreparedDatabase session statement (fun scoped ->
                        dispatch scoped (expandedSql ()))
        | DeallocateText name ->
            if Map.containsKey name session.TextStatements then
                { session with TextStatements = Map.remove name session.TextStatements }, Affected 0UL
            else
                session, Err(1243, sprintf "Unknown prepared statement handler (%s) given to DEALLOCATE PREPARE" name)

    let routineEntries () =
        match Storage.scanList session.Store "mysql" "routines" with
        | Ok(_, rows) -> rows |> List.choose SystemCatalog.Routine.tryRead
        | Error _ -> []

    let functionEntries () =
        match Storage.scanList session.Store "mysql" "functions" with
        | Ok(_, rows) -> rows |> List.choose SystemCatalog.StoredFunction.tryRead
        | Error _ -> []

    let runTextRoutine session command =
        let statusCommand =
            match command with
            | CreateProcedure _ -> InformationSchema.StatusCommand.createProcedure
            | CreateFunction _ -> InformationSchema.StatusCommand.createFunction
            | CallProcedure _ -> InformationSchema.StatusCommand.callProcedure
            | DropProcedure _ -> InformationSchema.StatusCommand.dropProcedure
            | DropFunction _ -> InformationSchema.StatusCommand.dropFunction

        InformationSchema.recordCommand session.StatusCounters statusCommand

        let authorize privilege database =
            checkSessionAccess session session.Store [ privilege, Auth.OnDb database ]

        match command with
        | CreateProcedure creation ->
            let database, name = splitQualified (session.Database |> Option.defaultValue defaultDatabase) creation.Name
            let definer = requestedDefinerAccount session creation.Definer
            let mayChooseDefiner = canUseRequestedDefiner session creation.Definer
            let exists = routineEntries () |> List.exists (SystemCatalog.Routine.matches database name)

            match authorize "CREATE ROUTINE" database with
            | Error(code, message) -> session, Err(code, message)
            | Ok() when not mayChooseDefiner ->
                session,
                Err(1227, "Access denied; you need (at least one of) the SUPER or SET_ANY_DEFINER privilege(s) for this operation")
            | Ok() when exists && creation.IfNotExists ->
                Diagnostics.note 1304 (sprintf "PROCEDURE %s already exists" name)
                session, Affected 0UL
            | Ok() when exists -> session, Err(1304, sprintf "PROCEDURE %s already exists" name)
            | Ok() ->
                let options = SqlMode.parserOptionsFor session.Store.ExecutionSettings.SqlModeText

                match parseRoutineDefinition options creation.Parameters creation.Body with
                | Error error -> session, error
                | Ok _ ->
                    if Auth.tryUserRowForAccount session.Store definer |> Option.isNone then
                        Diagnostics.note
                            1449
                            (sprintf "The user specified as a definer ('%s'@'%s') does not exist" definer.Name definer.Host)

                    match
                        Storage.insertRows
                            session.Store
                            "mysql"
                            "routines"
                            (Some
                                [ "routine_schema"; "routine_name"; "routine_definition"; "created"; "definer"
                                  "parameter_definition"; "security_type"; "sql_mode"; "character_set_client"
                                  "collation_connection"; "database_collation" ])
                            [ [ VString database
                                VString name
                                VString creation.Body
                                VDateTime DateTime.Now
                                VString(Auth.formatAccount definer)
                                VString creation.Parameters
                                VString creation.SecurityType
                                VString session.Store.ExecutionSettings.SqlModeText
                                VString session.Store.ExecutionSettings.ConnectionCharset
                                VString session.Store.ExecutionSettings.ConnectionCollation.Name
                                VString Collation.defaultCollation.Name ] ]
                    with
                    | Ok _ -> session, Affected 0UL
                    | Error error ->
                        let code, message = Storage.toMySqlError error
                        session, Err(code, message)
        | CreateFunction creation ->
            let database, name = splitQualified (session.Database |> Option.defaultValue defaultDatabase) creation.Name
            let definer = requestedDefinerAccount session creation.Definer
            let mayChooseDefiner = canUseRequestedDefiner session creation.Definer
            let exists = functionEntries () |> List.exists (SystemCatalog.StoredFunction.matches database name)

            match Storage.databaseExists (Session.currentStore session) database, authorize "CREATE ROUTINE" database with
            | false, _ -> session, Err(1049, sprintf "Unknown database '%s'" database)
            | true, Error(code, message) -> session, Err(code, message)
            | true, Ok() when not mayChooseDefiner ->
                session,
                Err(1227, "Access denied; you need (at least one of) the SUPER or SET_ANY_DEFINER privilege(s) for this operation")
            | true, Ok() when exists && creation.IfNotExists ->
                Diagnostics.note 1304 (sprintf "FUNCTION %s already exists" name)
                session, Affected 0UL
            | true, Ok() when exists -> session, Err(1304, sprintf "FUNCTION %s already exists" name)
            | true, Ok() ->
                let options = SqlMode.parserOptionsFor session.Store.ExecutionSettings.SqlModeText

                let characteristics = parseFunctionCharacteristics creation.Characteristics
                let definition = parseFunctionDefinition options creation.Parameters creation.ReturnType creation.Body

                let unsafeFunction =
                    definition
                    |> Result.toOption
                    |> Option.bind (fun (_, _, statements) -> firstUnsafeStoredRoutineCall session.CustomFunctions statements)

                match characteristics, definition, unsafeFunction with
                | Error error, _, _
                | _, Error error, _ -> session, error
                | _, _, Some functionName ->
                    session, Err(3102, sprintf "Stored function '%s' contains a disallowed function: %s" name functionName)
                | Ok(securityType, deterministic, dataAccess), Ok(_, parsedReturnType, _), None ->
                    if Auth.tryUserRowForAccount session.Store definer |> Option.isNone then
                        Diagnostics.note
                            1449
                            (sprintf "The user specified as a definer ('%s'@'%s') does not exist" definer.Name definer.Host)

                    match
                        Storage.insertRows
                            session.Store
                            "mysql"
                            "functions"
                            (Some
                                [ "function_schema"; "function_name"; "return_type"; "function_definition"; "created"
                                  "definer"; "parameter_definition"; "security_type"; "is_deterministic"; "sql_data_access"
                                  "sql_mode"; "character_set_client"; "collation_connection"; "database_collation" ])
                            [ [ VString database
                                VString name
                                VString(InformationSchema.columnTypeText parsedReturnType)
                                VString creation.Body
                                VDateTime DateTime.Now
                                VString(Auth.formatAccount definer)
                                VString creation.Parameters
                                VString securityType
                                VString(if deterministic then "YES" else "NO")
                                VString dataAccess
                                VString session.Store.ExecutionSettings.SqlModeText
                                VString session.Store.ExecutionSettings.ConnectionCharset
                                VString session.Store.ExecutionSettings.ConnectionCollation.Name
                                VString Collation.defaultCollation.Name ] ]
                    with
                    | Ok _ -> session, Affected 0UL
                    | Error error ->
                        let code, message = Storage.toMySqlError error
                        session, Err(code, message)
        | CallProcedure(qualifiedName, arguments) ->
            let database, name = splitQualified (session.Database |> Option.defaultValue defaultDatabase) qualifiedName
            let activeCalls =
                session.RoutineStack
                |> List.filter (fun (activeType, activeDatabase, activeName) ->
                    activeType = "PROCEDURE"
                    && activeDatabase.Equals(database, StringComparison.OrdinalIgnoreCase)
                    && activeName.Equals(name, StringComparison.OrdinalIgnoreCase))
                |> List.length

            let recursionLimit =
                sessionValue session "max_sp_recursion_depth"
                |> Option.bind tryInt32
                |> Option.defaultValue 0

            match routineEntries () |> List.tryFind (SystemCatalog.Routine.matches database name) with
            | Some _ when activeCalls > recursionLimit ->
                session,
                Err(
                    1456,
                    sprintf
                        "Recursive limit %d (as set by the max_sp_recursion_depth variable) was exceeded for routine %s"
                        recursionLimit
                        name
                )
            | None -> session, Err(1305, sprintf "PROCEDURE %s does not exist" name)
            | Some routine ->
                match authorize "EXECUTE" database with
                | Error(code, message) -> session, Err(code, message)
                | Ok() ->
                    let callerOptions = parserOptionsForSession session
                    let routineOptions = SqlMode.parserOptionsFor routine.SqlMode
                    emitRoutineHintDiagnostics session "PROCEDURE" routine.Schema routine.Name routineOptions routine.Definition

                    match
                        parseRoutineDefinition routineOptions routine.Parameters routine.Definition,
                        StoredProgram.parseArguments callerOptions arguments
                    with
                    | Error error, _ -> session, error
                    | _, Error _ -> session, syntaxError arguments
                    | Ok(parameters, statements), Ok callArguments when parameters.Length <> callArguments.Length ->
                        session,
                        Err(
                            1318,
                            sprintf
                                "Incorrect number of arguments for PROCEDURE %s.%s; expected %d, got %d"
                                database
                                name
                                parameters.Length
                                callArguments.Length
                        )
                    | Ok(parameters, statements), Ok callArguments ->
                        let executionAccount =
                            if routine.SecurityType.Equals("INVOKER", StringComparison.OrdinalIgnoreCase) then
                                Ok(accountOf session)
                            else
                                match Auth.tryParseAccount routine.Definer with
                                | Some account when Auth.tryUserRowForAccount session.Store account |> Option.isSome -> Ok account
                                | _ -> Error(Err(1449, sprintf "The user specified as a definer ('%s') does not exist" routine.Definer))

                        match executionAccount, bindRoutineArguments database name session parameters callArguments with
                        | Error error, _
                        | _, Error error -> session, error
                        | Ok account, Ok(callerSession, parameterValues, outputs) ->
                            let executionStore = Session.currentStore callerSession
                            let originalSettings = Storage.executionSettings executionStore
                            let capturedSettings =
                                ExecutionSettings.forStoredObject
                                    executionStore.ExecutionSettings.TimeZone
                                    routine.SqlMode
                                    routine.CharacterSetClient
                                    routine.CollationConnection
                            let executionSession =
                                { callerSession with
                                    User = account.Name
                                    AccountHost = account.Host
                                    ActiveRoles =
                                        if Auth.sameAccount account (accountOf callerSession) then callerSession.ActiveRoles else []
                                    Database = Some routine.Schema
                                    RoutineStack = ("PROCEDURE", routine.Schema, routine.Name) :: callerSession.RoutineStack
                                    Variables =
                                        storedExecutionVariables
                                            routine.SqlMode
                                            routine.CharacterSetClient
                                            routine.CollationConnection
                                            callerSession.Variables }

                            let mutable resultingSettings = capturedSettings

                            let executeBody () =
                                let initializeVariable ((parameter: StoredProgram.Parameter), value) =
                                    let column = parameterColumn parameter

                                    coerceRoutineValue executionStore column value
                                    |> Result.map (fun value -> parameter.Name, { Executor.RoutineVariable.Column = column; Value = value })

                                match parameterValues |> traverse initializeVariable with
                                | Error error -> executionSession, error
                                | Ok initialized ->
                                    let locals = Map.ofList initialized

                                    let run =
                                        runRoutineStatements
                                            executionStore
                                            executeParsed
                                            dispatch
                                            executionSession
                                            locals
                                            statements

                                    let executed = run.Session
                                    let results = run.Results
                                    let affectedRows = run.AffectedRows

                                    let outputValues =
                                        outputs
                                        |> List.choose (fun (parameter, target) ->
                                            run.Locals
                                            |> Map.tryFind parameter.Name
                                            |> Option.map (fun local -> target, local.Value))

                                    let updatedOutputs =
                                        match run.Error with
                                        | Some error -> Error error
                                        | None ->
                                            applyProcedureOutputs
                                                executionStore
                                                executed.UserVariables
                                                (Executor.currentRoutineVariables ())
                                                outputValues

                                    match updatedOutputs with
                                    | Ok(_, Some locals) -> Executor.replaceRoutineVariables locals
                                    | _ -> ()

                                    let result =
                                        match results, updatedOutputs with
                                        | [], Error error -> error
                                        | results, Error error -> MultipleResults(results @ [ error, [] ])
                                        | [], Ok _ -> Affected affectedRows
                                        | results, Ok _ -> MultipleResults(results @ [ Affected affectedRows, [] ])

                                    let executed =
                                        match updatedOutputs with
                                        | Error _ -> executed
                                        | Ok(variables, _) -> { executed with UserVariables = variables }

                                    executed, result

                            match Limits.tryAcquireStoredProgramFrame () with
                            | None -> session, Err(1436, "Thread stack overrun while executing stored programs")
                            | Some nesting ->
                                use _nesting = nesting

                                let (executed, result), changed =
                                    Storage.withExecutionSettings executionStore capturedSettings (fun () ->
                                        let outcome, changed = captureRoutineVariableChanges executeBody
                                        resultingSettings <- Storage.executionSettings executionStore
                                        outcome, changed)

                                mergeRoutineExecutionSettings originalSettings changed resultingSettings
                                |> Storage.setExecutionSettings executionStore

                                { executed with
                                    User = session.User
                                    AccountHost = session.AccountHost
                                    Database = session.Database
                                    RoutineStack = session.RoutineStack
                                    Variables = restoreRoutineVariables session.Variables changed executed.Variables },
                                result
        | DropProcedure(qualifiedName, ifExists) ->
            let database, name = splitQualified (session.Database |> Option.defaultValue defaultDatabase) qualifiedName
            let exists = routineEntries () |> List.exists (SystemCatalog.Routine.matches database name)

            match authorize "ALTER ROUTINE" database with
            | Error(code, message) -> session, Err(code, message)
            | Ok() when not exists && not ifExists -> session, Err(1305, sprintf "PROCEDURE %s does not exist" name)
            | Ok() when not exists ->
                Diagnostics.note 1305 (sprintf "PROCEDURE %s.%s does not exist" database name)
                session, Affected 0UL
            | Ok() ->
                match Storage.deleteRows session.Store "mysql" "routines" (SystemCatalog.Routine.rowMatches database name >> Ok) with
                | Ok _ -> session, Affected 0UL
                | Error error ->
                    let code, message = Storage.toMySqlError error
                    session, Err(code, message)
        | DropFunction(qualifiedName, ifExists) ->
            let database, name = splitQualified (session.Database |> Option.defaultValue defaultDatabase) qualifiedName
            let exists = functionEntries () |> List.exists (SystemCatalog.StoredFunction.matches database name)

            match authorize "ALTER ROUTINE" database with
            | Error(code, message) -> session, Err(code, message)
            | Ok() when not exists && not ifExists -> session, Err(1305, sprintf "FUNCTION %s does not exist" name)
            | Ok() when not exists ->
                Diagnostics.note 1305 (sprintf "FUNCTION %s.%s does not exist" database name)
                session, Affected 0UL
            | Ok() ->
                match Storage.deleteRows session.Store "mysql" "functions" (SystemCatalog.StoredFunction.rowMatches database name >> Ok) with
                | Ok _ -> session, Affected 0UL
                | Error error ->
                    let code, message = Storage.toMySqlError error
                    session, Err(code, message)

    let eventEntries session =
        match Storage.scanList session.Store "mysql" "events" with
        | Ok(_, rows) -> rows |> List.choose SystemCatalog.Event.tryRead
        | Error _ -> []

    let runTextEvent session command =
        let statusCommand =
            match command with
            | Event.Create _ -> InformationSchema.StatusCommand.createEvent
            | Event.Alter _ -> InformationSchema.StatusCommand.alterEvent
            | Event.Drop _ -> InformationSchema.StatusCommand.dropEvent

        InformationSchema.recordCommand session.StatusCounters statusCommand

        let authorize database =
            checkSessionAccess session session.Store [ "EVENT", Auth.OnDb database ]

        let resolveDefiner (requested: string option) =
            let definer = requestedDefinerAccount session requested

            if canUseRequestedDefiner session requested then
                Ok definer
            else
                Error(
                    1227,
                    "Access denied; you need (at least one of) the SUPER or SET_ANY_DEFINER privilege(s) for this operation"
                )

        let executionContext () =
            let timeZone = session.Variables |> Map.tryFind "time_zone" |> Option.flatten |> Option.defaultValue "SYSTEM"

            session.Store.ExecutionSettings.SqlModeText,
            timeZone,
            session.Store.ExecutionSettings.ConnectionCharset,
            session.Store.ExecutionSettings.ConnectionCollation.Name,
            (session.Variables
             |> Map.tryFind "collation_database"
             |> Option.flatten
             |> Option.defaultValue Collation.defaultCollation.Name)

        let sameEvent leftSchema leftName rightSchema rightName =
            String.Equals(leftSchema, rightSchema, StringComparison.OrdinalIgnoreCase)
            && String.Equals(leftName, rightName, StringComparison.OrdinalIgnoreCase)

        match command with
        | Event.Create creation ->
            let database, name = splitQualified (session.Database |> Option.defaultValue defaultDatabase) creation.Name
            let exists = eventEntries session |> List.exists (SystemCatalog.Event.matches database name)

            if creation.Comment.EnumerateRunes() |> Seq.length > 2048 then
                session, Err(3507, "Failed to update events dictionary object.")
            else
                match authorize database, resolveDefiner creation.Definer with
                | Error(code, message), _ -> session, Err(code, message)
                | _, Error(code, message) -> session, Err(code, message)
                | Ok(), Ok definer ->
                    let next, timing = evaluateEventTiming session parserOptions creation.Schedule

                    match timing with
                    | Error result -> next, result
                    | Ok _ when exists && creation.IfNotExists ->
                        Diagnostics.note 1537 (sprintf "Event '%s' already exists" name)
                        next, Affected 0UL
                    | Ok _ when exists -> next, Err(1537, sprintf "Event '%s' already exists" name)
                    | Ok timing ->
                        let now = Functions.truncateToSecond DateTime.Now
                        let status, discard =
                            match timing with
                            | Event.Timing.OneTime executeAt when executeAt < now && creation.OnCompletion = "NOT PRESERVE" ->
                                Diagnostics.note
                                    1588
                                    "Event execution time is in the past and ON COMPLETION NOT PRESERVE is set. The event was dropped immediately after creation."

                                creation.Status, true
                            | Event.Timing.OneTime executeAt when executeAt < now ->
                                Diagnostics.note 1544 "Event execution time is in the past. Event has been disabled"
                                Event.Status.Disabled, false
                            | _ -> creation.Status, false

                        if discard then
                            next, Affected 0UL
                        else
                            if Auth.tryUserRowForAccount next.Store definer |> Option.isNone then
                                Diagnostics.note
                                    1449
                                    (sprintf "The user specified as a definer ('%s'@'%s') does not exist" definer.Name definer.Host)

                            let created = DateTime.Now
                            let sqlMode, timeZone, characterSetClient, collationConnection, databaseCollation = executionContext ()
                            let executeAt, intervalValue, intervalField, starts, ends = Event.timingFields timing
                            let entry: SystemCatalog.Event.Entry =
                                { Schema = database
                                  Name = name
                                  Schedule = creation.Schedule
                                  Definition = creation.Body
                                  Created = Some created
                                  Definer = Auth.formatAccount definer
                                  Status = status
                                  OnCompletion = creation.OnCompletion
                                  Comment = creation.Comment
                                  LastAltered = Some created
                                  LastExecuted = None
                                  SqlMode = sqlMode
                                  TimeZone = timeZone
                                  CharacterSetClient = characterSetClient
                                  CollationConnection = collationConnection
                                  DatabaseCollation = databaseCollation
                                  Originator = 1L
                                  ExecuteAt = executeAt
                                  IntervalValue = intervalValue
                                  IntervalField = intervalField
                                  Starts = starts
                                  Ends = ends }

                            match
                                Storage.insertRows
                                    next.Store
                                    "mysql"
                                    "events"
                                    None
                                    [ entry |> SystemCatalog.Event.toRow |> Array.toList ]
                            with
                            | Ok _ -> next, Affected 0UL
                            | Error error ->
                                let code, message = Storage.toMySqlError error
                                next, Err(code, message)
        | Event.Alter alteration ->
            let database, name = splitQualified (session.Database |> Option.defaultValue defaultDatabase) alteration.Name
            let renamedDatabase, renamedName =
                alteration.RenameTo
                |> Option.map (splitQualified database)
                |> Option.defaultValue (database, name)

            let existing = eventEntries session |> List.tryFind (SystemCatalog.Event.matches database name)
            let targetExists =
                not (sameEvent database name renamedDatabase renamedName)
                && (eventEntries session |> List.exists (SystemCatalog.Event.matches renamedDatabase renamedName))

            match
                Storage.databaseExists (Session.currentStore session) database,
                Storage.databaseExists (Session.currentStore session) renamedDatabase,
                authorize database,
                (if sameEvent database name renamedDatabase renamedName then Ok() else authorize renamedDatabase),
                resolveDefiner alteration.Definer,
                existing
            with
            | false, _, _, _, _, _ -> session, Err(1049, sprintf "Unknown database '%s'" database)
            | _, false, _, _, _, _ -> session, Err(1049, sprintf "Unknown database '%s'" renamedDatabase)
            | _, _, Error(code, message), _, _, _
            | _, _, _, Error(code, message), _, _
            | _, _, _, _, Error(code, message), _ -> session, Err(code, message)
            | _, _, _, _, _, None -> session, Err(1539, sprintf "Unknown event '%s'" name)
            | _ when targetExists -> session, Err(1537, sprintf "Event '%s' already exists" renamedName)
            | _ when alteration.Comment |> Option.exists (fun comment -> comment.EnumerateRunes() |> Seq.length > 2048) ->
                session, Err(3507, "Failed to update events dictionary object.")
            | _, _, _, _, Ok definer, Some current ->
                let next, timing =
                    match alteration.Schedule with
                    | None -> session, Ok None
                    | Some schedule ->
                        let next, result = evaluateEventTiming session parserOptions schedule
                        next, result |> Result.map Some

                match timing with
                | Error result -> next, result
                | Ok timing ->
                    let effectiveTiming = timing |> Option.orElseWith (fun () -> SystemCatalog.Event.timing current)
                    let effectiveCompletion = alteration.OnCompletion |> Option.defaultValue current.OnCompletion
                    let now = Functions.truncateToSecond DateTime.Now

                    match effectiveTiming with
                    | Some(Event.Timing.OneTime executeAt) when executeAt < now && effectiveCompletion = "NOT PRESERVE" ->
                        next,
                        Err(
                            1589,
                            "Event execution time is in the past and ON COMPLETION NOT PRESERVE is set. The event was not changed. Specify a time in the future."
                        )
                    | _ ->
                        let status =
                            match effectiveTiming with
                            | Some(Event.Timing.OneTime executeAt) when executeAt < now ->
                                Diagnostics.note 1544 "Event execution time is in the past. Event has been disabled"
                                Some Event.Status.Disabled
                            | _ -> alteration.Status

                        if Auth.tryUserRowForAccount next.Store definer |> Option.isNone then
                            Diagnostics.note
                                1449
                                (sprintf "The user specified as a definer ('%s'@'%s') does not exist" definer.Name definer.Host)

                        let sqlMode, timeZone, characterSetClient, collationConnection, databaseCollation = executionContext ()

                        let update (row: Value[]) =
                            row
                            |> SystemCatalog.Event.mapRow (fun current ->
                                let updated =
                                    { current with
                                        Schema = renamedDatabase
                                        Name = renamedName
                                        Schedule = alteration.Schedule |> Option.defaultValue current.Schedule
                                        Definition = alteration.Body |> Option.defaultValue current.Definition
                                        Definer = Auth.formatAccount definer
                                        Status = status |> Option.defaultValue current.Status
                                        OnCompletion = alteration.OnCompletion |> Option.defaultValue current.OnCompletion
                                        Comment = alteration.Comment |> Option.defaultValue current.Comment
                                        LastAltered = Some DateTime.Now
                                        SqlMode = sqlMode
                                        TimeZone = timeZone
                                        CharacterSetClient = characterSetClient
                                        CollationConnection = collationConnection
                                        DatabaseCollation = databaseCollation }

                                match timing with
                                | None -> updated
                                | Some value ->
                                    let executeAt, intervalValue, intervalField, starts, ends = Event.timingFields value

                                    { updated with
                                        LastExecuted = None
                                        ExecuteAt = executeAt
                                        IntervalValue = intervalValue
                                        IntervalField = intervalField
                                        Starts = starts
                                        Ends = ends })
                            |> Ok

                        match
                            Storage.updateRows
                                next.Store
                                "mysql"
                                "events"
                                None
                                (SystemCatalog.Event.rowMatches database name >> Ok)
                                update
                        with
                        | Ok _ -> next, Affected 0UL
                        | Error error ->
                            let code, message = Storage.toMySqlError error
                            next, Err(code, message)
        | Event.Drop(qualifiedName, ifExists) ->
            let database, name = splitQualified (session.Database |> Option.defaultValue defaultDatabase) qualifiedName
            let exists = eventEntries session |> List.exists (SystemCatalog.Event.matches database name)

            match authorize database with
            | Error(code, message) -> session, Err(code, message)
            | Ok() when not exists && not ifExists -> session, Err(1539, sprintf "Unknown event '%s'" name)
            | Ok() when not exists ->
                Diagnostics.note 1305 (sprintf "Event %s does not exist" name)
                session, Affected 0UL
            | Ok() ->
                match Storage.deleteRows session.Store "mysql" "events" (SystemCatalog.Event.rowMatches database name >> Ok) with
                | Ok _ -> session, Affected 0UL
                | Error error ->
                    let code, message = Storage.toMySqlError error
                    session, Err(code, message)

    let isHandler = hasKeywordPrefix "HANDLER" sql
    let isXa = hasKeywordPrefix "XA" sql

    if Parser.isBlank sql then
        InformationSchema.recordCommand session.StatusCounters InformationSchema.StatusCommand.emptyQuery
        session, Affected 0UL
    elif isXa then
        runXa parserOptions session sql
    elif xaAssociation session |> Option.exists (fun (_, state) -> state = Idle) then
        session, xaRmFail "IDLE"
    elif isHandler then
        match Parser.parseHandlerWithOptions parserOptions sql with
        | Ok command ->
            let statusCommand =
                match command with
                | HandlerOpen _ -> InformationSchema.StatusCommand.handlerOpen
                | HandlerRead _ -> InformationSchema.StatusCommand.handlerRead
                | HandlerClose _ -> InformationSchema.StatusCommand.handlerClose

            InformationSchema.recordCommand session.StatusCounters statusCommand

            withStoredFunctionRegistry dispatch session (fun current ->
                TableHandler.run (registryFor current) (lockWaitTimeout current) current command)
        | Error detail -> session, parserError sql detail
    else
        match StoredProgram.parseDiagnostics parserOptions sql with
        | Error _ -> session, syntaxError sql
        | Ok(Some diagnostics) ->
            InformationSchema.recordCommand session.StatusCounters InformationSchema.StatusCommand.getDiagnostics
            runTextDiagnostics session diagnostics
        | Ok None ->
            match Event.tryCommand parserOptions (validEventBody parserOptions) sql with
            | Some _ when xaAssociation session |> Option.isSome -> session, xaRmFail "ACTIVE"
            | Some command -> runTextEvent (commitSession session) command
            | None ->
                match tryTextRoutineCommand sql with
                | Some(CallProcedure _ as command) ->
                    withStoredFunctionRegistry dispatch session (fun current -> runTextRoutine current command)
                | Some _ when xaAssociation session |> Option.isSome -> session, xaRmFail "ACTIVE"
                | Some command -> runTextRoutine (commitSession session) command
                | None ->
                    match tryTextPreparedCommand sql with
                    | Error result -> session, result
                    | Ok(Some _) when insideFunctionOrTrigger session ->
                        session, Err(1336, "Dynamic SQL is not allowed in stored function or trigger")
                    | Ok(Some command) -> runTextPrepared command
                    | Ok None when not (placeholderPositionsWithOptions parserOptions sql |> List.isEmpty) ->
                        // A `?` outside a string/comment is a bind parameter, only
                        // legal via COM_STMT_PREPARE. Rejecting it here also keeps
                        // unreachable placeholders out of persisted expressions.
                        session, syntaxError sql
                    | Ok None ->
                        let showFilter =
                            splitShowWhere sql
                            |> Option.bind (fun (command, condition) ->
                                tryProbe parserOptions command
                                |> Option.filter probeAcceptsFilter
                                |> Option.map (fun probe -> command, probe, condition))
                        let sql, probe =
                            match showFilter with
                            | Some(command, probe, _) -> command, Some probe
                            | None -> sql, tryProbe parserOptions sql

                        match probe with
                        | Some probe when insideFunctionOrTrigger session && probeForbiddenInFunctionOrTrigger probe ->
                            session, Err(1422, "Explicit or implicit commit is not allowed in stored function or trigger.")
                        | Some probe when probeCausesImplicitCommit probe && xaAssociation session |> Option.isSome ->
                            session, xaRmFail "ACTIVE"
                        | Some probe ->
                            // Text probes bypass the typed executor, so their
                            // protocol-specific descriptors are supplied here.
                            let session, result =
                                match showFilter with
                                | Some(command, _, condition) -> runFilteredShow (beginProbeExecution session probe) command probe condition
                                | None -> runProbe (beginProbeExecution session probe) sql probe
                            let metadata = probeResultMetadata session probe result
                            let result = applyProbeSelectLimit session probe result
                            { session with LastResultColumnMetadata = metadata }, result
                        | None -> withStoredFunctionRegistry dispatch session (fun current -> executeStatement current sql rawSql)

let private recordResult ((session, result): Session * QueryResult) : Session * QueryResult =
    let session = if containsResultSet result then Session.trackTransactionResultSet session else session
    let session =
        match terminalResult result with
        | TerminalAffected count ->
            { session with
                LastRowCount = int64 count
                FoundRows = 0UL
                PendingFoundRows = None }
        | TerminalResultSet rows ->
            { session with
                LastRowCount = -1L
                FoundRows = session.PendingFoundRows |> Option.defaultValue (uint64 rows.Length)
                PendingFoundRows = None }
        | TerminalError _ -> { session with LastRowCount = -1L; PendingFoundRows = None }

    session, result

/// Converts engine exceptions into ERR results rather than dropping the
/// connection. Unexpected failures abort the transaction; retryable lock
/// conflicts retain MySQL's 1205 contract.
let private recoverExecutionError (session: Session) (description: string) (error: exn) : Session * QueryResult =
    match error with
    | Storage.DeadlockVictim dbName ->
        Log.diagnostic "fsdb: ERR 1213 deadlock on database %s -- %s" dbName description
        abortTransaction session, Err(1213, "Deadlock found when trying to get lock; try restarting transaction")
    | Storage.LockNowait dbName ->
        Log.diagnostic "fsdb: ERR 3572 lock unavailable on database %s -- %s" dbName description
        session, Err(3572, "Statement aborted because lock(s) could not be acquired immediately and NOWAIT is set.")
    | Storage.LockWaitTimeout dbName ->
        Log.diagnostic "fsdb: ERR 1205 lock wait timeout on database %s -- %s" dbName description
        session, Err(1205, "Lock wait timeout exceeded; try restarting transaction")
    | Storage.IndexExpressionError(code, message) ->
        Log.diagnostic "fsdb: ERR %d %s -- %s" code message description
        session, Err(code, message)
    | Value.UnsignedOutOfRange ->
        Log.diagnostic "fsdb: ERR 1690 unsigned out of range -- %s" description
        session, Err(1690, "BIGINT UNSIGNED value is out of range")
    | Value.SignedOutOfRange ->
        Log.diagnostic "fsdb: ERR 1690 signed out of range -- %s" description
        session, Err(1690, "BIGINT value is out of range")
    // Extension functions may fail after an effect, so their chosen SQL error
    // must not leave a transaction containing partially applied state.
    | Functions.SqlError(code, message) ->
        Log.diagnostic "fsdb: ERR %d %s -- %s" code message description
        abortTransaction session, Err(code, message)
    | ex ->
        Log.diagnostic "fsdb: EXN %s -- %s" ex.Message description
        abortTransaction session, Err(1105, "Internal error")

/// KILL QUERY discards the statement but keeps its session and transaction.
let private interruptedByKill (session: Session) : Session * QueryResult =
    session, Err(1317, "Query execution was interrupted")

let private recordDiagnostics
    (session: Session)
    (preserve: bool)
    (execute: unit -> Session * QueryResult)
    : Session * QueryResult =
    let previous = session
    let session =
        if preserve then session
        else { session with Diagnostics = []; DiagnosticsCount = 0; DiagnosticsErrorCount = 0 }
    let limit =
        sessionValue session "max_error_count"
        |> Option.bind (fun value -> match Int32.TryParse value with true, number -> Some number | _ -> None)
        |> Option.defaultValue 1024
    let (session, result), captured =
        Fsdb.Temporal.withTimeTruncateFractional
            (Session.currentStore session).ExecutionSettings.SqlMode.TimeTruncateFractional
            (fun () -> Diagnostics.withRetainedLimit limit (fun () -> Diagnostics.captureStatement execute))
    let generated = Diagnostics.complete (terminalErrorInfo result) captured

    let session =
        if preserve then session
        else
            let hasError = terminalErrorInfo result |> Option.isSome
            { session with
                Diagnostics = generated
                DiagnosticsCount = captured.Count + (if hasError then 1 else 0)
                DiagnosticsErrorCount = captured.ErrorCount + (if hasError then 1 else 0) }
    let session, result = recordResult (session, result)
    Session.finalizeTransactionTracking previous session, result

let private countsAsAccountUpdate = function
    | CreateDatabase _
    | DropDatabase _
    | AlterDatabase _
    | AlterRoutine _
    | CreateTable _
    | CreateTableLike _
    | CreateTableAs _
    | DropTable _
    | AlterTable _
    | RenameTable _
    | CreateIndex _
    | DropIndexStmt _
    | Insert _
    | InsertSelect _
    | Replace _
    | ReplaceSelect _
    | ReplaceSet _
    | LoadData _
    | Update _
    | Delete _
    | Truncate _
    | CreateUser _
    | DropUser _
    | RenameUser _
    | AlterUser _
    | CreateServer _
    | AlterServer _
    | DropServer _
    | CreateRole _
    | DropRole _
    | Grant _
    | Revoke _
    | GrantProxy _
    | RevokeProxy _
    | GrantRoles _
    | RevokeRoles _
    | SetDefaultRole _
    | CreateTrigger _
    | SetTriggerNew _
    | DropTrigger _
    | CreateView _
    | DropView _ -> true
    | Select _
    | SetRole _
    | Do _
    | SetVariables _
    | Union _
    | ChecksumTables _
    | Explain _ -> false

type private AccountStatement =
    | ProbedAccountStatement of Probe
    | ParsedAccountStatement of Statement
    | TextAccountUpdate of authorized: bool
    | UnknownAccountStatement

let private routineCreationIsAuthorized session qualifiedName requestedDefiner =
    let database, _ = splitQualified (session.Database |> Option.defaultValue defaultDatabase) qualifiedName

    checkSessionAccess session session.Store [ "CREATE ROUTINE", Auth.OnDb database ]
    |> Result.map (fun () -> canUseRequestedDefiner session requestedDefiner)
    |> Result.defaultValue false

let private textRoutineUpdateAuthorization session = function
    | CallProcedure _ -> None
    | CreateProcedure creation -> routineCreationIsAuthorized session creation.Name creation.Definer |> Some
    | CreateFunction creation -> routineCreationIsAuthorized session creation.Name creation.Definer |> Some
    | DropProcedure(qualifiedName, _)
    | DropFunction(qualifiedName, _) ->
        let database, _ = splitQualified (session.Database |> Option.defaultValue defaultDatabase) qualifiedName

        checkSessionAccess session session.Store [ "ALTER ROUTINE", Auth.OnDb database ]
        |> Result.isOk
        |> Some

let private textEventUpdateIsAuthorized session = function
    | Event.Create creation ->
        let database, _ = splitQualified (session.Database |> Option.defaultValue defaultDatabase) creation.Name

        checkSessionAccess session session.Store [ "EVENT", Auth.OnDb database ]
        |> Result.map (fun () -> canUseRequestedDefiner session creation.Definer)
        |> Result.defaultValue false
    | Event.Alter alteration ->
        let database, _ = splitQualified (session.Database |> Option.defaultValue defaultDatabase) alteration.Name

        checkSessionAccess session session.Store [ "EVENT", Auth.OnDb database ]
        |> Result.map (fun () -> canUseRequestedDefiner session alteration.Definer)
        |> Result.defaultValue false
    | Event.Drop(qualifiedName, _) ->
        let database, _ = splitQualified (session.Database |> Option.defaultValue defaultDatabase) qualifiedName
        checkSessionAccess session session.Store [ "EVENT", Auth.OnDb database ] |> Result.isOk

let rec private parsedAccountStatement session parserOptions depth sql =
    match tryProbe parserOptions sql with
    | Some probe -> ProbedAccountStatement probe
    | None ->
        match parseStatement parserOptions sql with
        | Ok statement -> ParsedAccountStatement statement
        | Error _ ->
            match Event.tryCommand parserOptions (validEventBody parserOptions) sql with
            | Some command -> TextAccountUpdate(textEventUpdateIsAuthorized session command)
            | None ->
                match tryTextRoutineCommand sql with
                | Some command ->
                    command
                    |> textRoutineUpdateAuthorization session
                    |> Option.map TextAccountUpdate
                    |> Option.defaultValue UnknownAccountStatement
                | None when depth > 0 ->
                    match tryTextPreparedCommand sql with
                    | Ok(Some(ExecuteText(name, _))) ->
                        match session.TextStatements |> Map.tryFind name with
                        | Some { Ast = Some statement } -> ParsedAccountStatement statement
                        | Some statement -> parsedAccountStatement session parserOptions (depth - 1) statement.Sql
                        | None -> UnknownAccountStatement
                    | _ -> UnknownAccountStatement
                | None -> UnknownAccountStatement

let private resetsOwnPassword session = function
    | ProbedAccountStatement(SetPassword(user, _)) ->
        user
        |> Option.map accountRefOf
        |> Option.defaultValue (accountOf session)
        |> Auth.sameAccount (accountOf session)
    | ParsedAccountStatement(AlterUser(name, host, Some _, _, options)) when options = AccountOptions.empty ->
        Auth.sameAccount (Auth.account name host) (accountOf session)
    | _ -> false

let private accountStatementCountsAsUpdate = function
    | ProbedAccountStatement(SetPassword _) -> true
    | ParsedAccountStatement statement -> countsAsAccountUpdate statement
    | TextAccountUpdate _ -> true
    | _ -> false

let private accountUpdateIsAuthorized session = function
    | ProbedAccountStatement(SetPassword(user, _)) ->
        let wanted = user |> Option.map accountRefOf |> Option.defaultValue (accountOf session)
        let required = if Auth.sameAccount wanted (accountOf session) then [] else [ "CREATE USER", Auth.Global ]
        checkSessionAccess session (Session.currentStore session) required |> Result.isOk
    | ParsedAccountStatement statement ->
        let store = Session.currentStore session
        let database = session.Database |> Option.defaultValue defaultDatabase
        checkSessionAccess session store (requiredPrivilegesForStatement session store database statement)
        |> Result.isOk
    | TextAccountUpdate authorized -> authorized
    | ProbedAccountStatement _ -> false
    | UnknownAccountStatement -> false

let private recordSlowQueryIfNeeded (session: Session) startedAt =
    let threshold =
        sessionValue session "long_query_time"
        |> Option.bind tryParseLongQueryTime
        |> Option.map float
        |> Option.defaultValue 10.0

    let elapsed = System.Diagnostics.Stopwatch.GetElapsedTime startedAt
    let isSlow = elapsed.TotalSeconds >= threshold
    if isSlow then
        InformationSchema.recordSlowQuery session.StatusCounters
    isSlow, elapsed

let rec private rowsSent = function
    | ResultSet(_, rows) -> int64 rows.Length
    | MultipleResults results -> results |> List.sumBy (fst >> rowsSent)
    | _ -> 0L

let private executeWithSlowLog startedAt (session: Session) sql execute =
    let (executed, result), examinedRows =
        if Session.slowLogTableEnabled session.Store then
            Executor.withExaminedRows execute
        else
            execute (), 0L

    let isSlow, elapsed = recordSlowQueryIfNeeded executed startedAt
    if isSlow && Session.slowLogTableEnabled executed.Store then
        Session.recordSlowCommand executed (sql ()) elapsed (rowsSent result) examinedRows
    executed, result, isSlow

let internal recordFailedLoadStartedAt startedAt session =
    recordSlowQueryIfNeeded session startedAt |> ignore

let private includeCurrentSlowStatus = function
    | ResultSet(columns, rows) ->
        ResultSet(
            columns,
            rows
            |> List.map (function
                | [ Some "Slow_queries"; Some count ] -> [ Some "Slow_queries"; Some(string (Int64.Parse count + 1L)) ]
                | row -> row)
        )
    | result -> result

let handle (session: Session) (rawSql: string) : Session * QueryResult =
    let startedAt = System.Diagnostics.Stopwatch.GetTimestamp()
    if not suppressGeneralQueryLog.Value then Session.recordGeneralCommand session "Query" rawSql
    let session = Session.clearSessionStateChanges session
    let parserOptions = parserOptionsForSession session
    let sql = normalizeDispatchedSql parserOptions rawSql
    let account = accountOf session
    let store = Session.currentStore session
    let limits = Auth.tryAccountLimits store account
    let inspectStatement = session.PasswordExpired || (limits |> Option.exists (fun value -> value.MaxUpdates > 0u))
    let accountStatement =
        if inspectStatement then
            parsedAccountStatement session parserOptions 1 sql
        else
            UnknownAccountStatement
    let resetsPassword = resetsOwnPassword session accountStatement
    let countsAsUpdate = accountStatementCountsAsUpdate accountStatement && accountUpdateIsAuthorized session accountStatement

    let executeStatement () =
        recordDiagnostics session (preservesDiagnostics parserOptions sql) (fun () ->
            if session.PasswordExpired && not resetsPassword then
                session, Err(1820, "You must reset your password using ALTER USER statement before executing this statement.")
            else
                match
                    Auth.tryConsumeAccountStatementWithLimits
                        store
                        account
                        limits
                        countsAsUpdate
                with
                | Error(code, message) -> session, Err(code, message)
                | Ok() ->
                    try
                        let executed, result =
                            withSessionStatementHints session parserOptions rawSql sql (fun () ->
                                withTriggerSessionExecution session (fun () ->
                                    dispatchNormalized session rawSql parserOptions sql))
                        let result = resolveMissingFunctionDatabase session.Database parserOptions sql result
                        let executed =
                            if resetsPassword && terminalErrorInfo result |> Option.isNone then
                                { executed with PasswordExpired = false }
                            else
                                executed

                        match terminalResult result with
                        | TerminalError(code, msg) ->
                            Log.diagnostic "fsdb: ERR %d %s -- query: %s" code msg (Log.redactSql rawSql)
                            executed, result
                        | _ -> executed, result
                    with
                    | :? OperationCanceledException when Limits.queryKilled.Value () -> interruptedByKill session
                    | :? OperationCanceledException ->
                        abortTransaction session |> ignore
                        reraise ()
                    | ex -> recoverExecutionError session (sprintf "query: %s" (Log.redactSql rawSql)) ex)

    let executed, result, isSlow =
        executeWithSlowLog startedAt session (fun () -> rawSql) executeStatement
    let result = if isSlow && showStatusRe.IsMatch sql then includeCurrentSlowStatus result else result
    syncTransactionView executed, result

let executeEventBody (session: Session) (body: string) : Session * QueryResult =
    let options = parserOptionsForSession session

    match StoredProgram.parseRoutine options (isSupportedStoredProgramText options) body with
    | Error _ -> session, syntaxError body
    | Ok statements ->
        withTriggerSessionExecution session (fun () ->
            withStoredFunctionRegistry dispatch session (fun current ->
                let outcome =
                    runRoutineStatements
                        (Session.currentStore current)
                        executeParsed
                        dispatch
                        current
                        Map.empty
                        statements

                let result =
                    match outcome.Results, outcome.Error with
                    | [], Some error -> error
                    | results, Some error -> MultipleResults(results @ [ error, [] ])
                    | [], None -> Affected outcome.AffectedRows
                    | results, None -> MultipleResults(results @ [ Affected outcome.AffectedRows, [] ])

                rollbackSession outcome.Session, result))

/// Parses and authorizes LOAD DATA before either byte source is opened.
let tryPrepareLoad (session: Session) (sql: string) : Result<Parser.LoadRequest option, QueryResult> =
    let normalized = Parser.stripVersionComments sql |> fun value -> value.TrimStart()

    if not (normalized.StartsWith("LOAD DATA", StringComparison.OrdinalIgnoreCase)) then
        Result.Ok None
    elif session.PasswordExpired then
        Result.Error(Err(1820, "You must reset your password using ALTER USER statement before executing this statement."))
    else
        let store = Session.currentStore session
        let account = accountOf session

        let prepared =
            match Parser.parseLoadWithOptions (parserOptionsForSession session) sql with
            | Result.Error _ -> Result.Error(syntaxError sql)
            | Result.Ok load ->
                match load.Charset |> Option.map _.ToLowerInvariant() with
                | Some value when not (Charset.supportsLoadData value) ->
                    Result.Error(Err(1235, sprintf "LOAD DATA CHARACTER SET %s is not supported" value))
                | _ ->
                    let inputVariables =
                        load.Fields
                        |> List.choose (function
                            | LoadUserVariable variable -> Some variable
                            | LoadColumn _ -> None)

                    match inputVariables |> List.tryPick UserVariableRef.validationError with
                    | Some message -> Result.Error(Err(3061, message))
                    | None ->
                        let newVariables =
                            inputVariables
                            |> List.map _.Name
                            |> Set.ofList
                            |> Set.filter (fun name -> not (session.UserVariables.ContainsKey name))

                        if session.UserVariables.Count + newVariables.Count > maxUserVariables then
                            Result.Error(Err(1105, "Too many user-defined variables"))
                        else
                            let statement =
                                LoadData
                                    { Table = load.Table
                                      Fields = load.Fields
                                      Rows = []
                                      Assignments = load.Assignments
                                      Replace = load.Replace
                                      Ignore = load.Ignore }

                            let database = session.Database |> Option.defaultValue defaultDatabase

                            let required =
                                Auth.requiredPrivilegesInStore store database statement
                                @ if load.Local then [] else [ "FILE", Auth.Global ]

                            match checkSessionAccess session store required with
                            | Ok() ->
                                match Executor.tryJoinedViewLoadError store database load.Table with
                                | Some error -> Result.Error error
                                | None -> Result.Ok(Some load)
                            | Error(code, message) -> Result.Error(Err(code, message))

        let isUpdate =
            match prepared with
            | Result.Ok(Some _) -> true
            | _ -> false

        match Auth.tryConsumeAccountStatementWithLimits store account (Auth.tryAccountLimits store account) isUpdate with
        | Result.Error(code, message) -> Result.Error(Err(code, message))
        | Result.Ok() -> prepared

/// Keeps the parsed field and SET mappings until the client upload has been
/// decoded; an ordinary INSERT AST cannot represent either mapping.
let internal executeLoadedDataStartedAt startedAt (session: Session) (load: Parser.LoadRequest) (rows: Value list list) : Session * QueryResult =
    let session = Session.clearSessionStateChanges session
    let statement =
        LoadData
            { Table = load.Table
              Fields = load.Fields
              Rows = rows
              Assignments = load.Assignments
              Replace = load.Replace
              Ignore = load.Ignore }

    let executed, result =
        recordDiagnostics session false (fun () ->
            try
                withTriggerSessionExecution session (fun () ->
                    withStoredFunctionRegistry dispatch session (fun current -> executeParsed current statement))
            with
            | :? OperationCanceledException when Limits.queryKilled.Value () -> interruptedByKill session
            | :? OperationCanceledException -> reraise ()
            | ex -> recoverExecutionError session "LOAD DATA" ex)

    recordSlowQueryIfNeeded session startedAt |> ignore
    syncTransactionView executed, result

let executeLoadedData session load rows =
    executeLoadedDataStartedAt (System.Diagnostics.Stopwatch.GetTimestamp()) session load rows

let internal executeServerLoadStartedAt startedAt (session: Session) (load: Parser.LoadRequest) : Session * QueryResult =
    match LoadData.readServerFile session.SecureFiles Limits.maxLoadDataBytes load.FileName |> Result.bind (LoadData.decode load) with
    | Ok rows -> executeLoadedDataStartedAt startedAt session load rows
    | Error(code, message) ->
        let outcome = recordDiagnostics session false (fun () -> session, Err(code, message))
        recordFailedLoadStartedAt startedAt session
        outcome

let executeServerLoad session load =
    executeServerLoadStartedAt (System.Diagnostics.Stopwatch.GetTimestamp()) session load

/// Executes a prepared statement with its bound parameter values. Parser-
/// produced statements bind the values into the parsed AST and run it
/// directly (no re-parse, no SQL escaping); the text-probed forms
/// (SET/SHOW/transaction control, which have no AST) still substitute into
/// `Sql` and go through the ordinary text path.
let private executePreparedWith save (session: Session) (stmt: PreparedStmt) (values: Value list) : Session * QueryResult =
    let startedAt = System.Diagnostics.Stopwatch.GetTimestamp()
    let session = Session.clearSessionStateChanges session
    let options = parserOptionsForSession session
    let expandedSql () =
        substitutePlaceholdersWithOptions
            options
            stmt.Sql
            (values |> List.map (valueToSqlLiteralWithOptions options))

    if Session.generalLogTableEnabled session.Store then
        Session.recordGeneralCommand session "Execute" (expandedSql ())

    // The AST path calls `executeParsed` directly, which — unlike `handle` —
    // doesn't convert a stray .NET exception into an `Err`, so a bound value
    // that overflows a temporal/numeric op (or any bug) would otherwise drop
    // the connection with no ERR packet. Give it the same 1105 safety net
    // `handle` gives the text path.
    match stmt.Ast with
    | None ->
        withPreparedDatabase session stmt (fun session ->
            DynamicScope.withValue suppressGeneralQueryLog true (fun () -> handle session (expandedSql ())))
    | Some ast ->
        let execute session =
            recordDiagnostics session false (fun () ->
                try
                    withPreparedStatementHints session (parserOptionsForSession session) stmt.Sql (fun () ->
                        match bindPreparedPlaceholders PreparedMetadata.ProtocolValues session stmt ast values with
                        | Error(code, message) -> session, Err(code, message)
                        | Ok(updated, statement) ->
                            let session = save updated session
                            let resetsPassword = resetsOwnPassword session (ParsedAccountStatement statement)

                            if session.PasswordExpired && not resetsPassword then
                                session, Err(1820, "You must reset your password using ALTER USER statement before executing this statement.")
                            elif isRoleSessionStatement statement then
                                applyRoleStatement session statement
                            else
                                let accountStatement = ParsedAccountStatement statement
                                let account = accountOf session
                                let store = Session.currentStore session

                                match
                                    Auth.tryConsumeAccountStatementWithLimits
                                        store
                                        account
                                        (Auth.tryAccountLimits store account)
                                        (accountStatementCountsAsUpdate accountStatement
                                         && accountUpdateIsAuthorized session accountStatement)
                                with
                                | Error(code, message) -> session, Err(code, message)
                                | Ok() ->
                                    let executed, result =
                                        Executor.withSynchronousDivisionPrecisionIncrement updated.DivisionPrecisionIncrement (fun () ->
                                            withTriggerSessionExecution session (fun () ->
                                                withStoredFunctionRegistry dispatch session (fun current ->
                                                    executeParsedWithFunctionDatabase updated.PreparationDatabase current statement)))

                                    (if resetsPassword && terminalErrorInfo result |> Option.isNone then
                                         { executed with PasswordExpired = false }
                                     else
                                         executed),
                                    result)
                with
                | PlaceholderCountMismatch(expected, got) ->
                    session, Err(1210, sprintf "Incorrect arguments to EXECUTE (expected %d, got %d)" expected got)
                | :? OperationCanceledException when Limits.queryKilled.Value () -> interruptedByKill session
                | :? OperationCanceledException -> reraise ()
                | ex -> recoverExecutionError session "prepared statement" ex)

        let executed, result, _ =
            executeWithSlowLog startedAt session expandedSql (fun () -> withPreparedDatabase session stmt execute)
        syncTransactionView executed, result

/// Executes an unregistered prepared statement once.
let executePrepared session statement values =
    executePreparedWith (fun _ session -> session) session statement values

/// Executes a binary prepared handle and retains its derived parameter types.
let executePreparedHandle (session: Session) statementId values =
    match Map.tryFind statementId session.Statements with
    | None -> session, Err(1243, "Unknown prepared statement handler given to EXECUTE")
    | Some statement ->
        DynamicScope.withValue binaryResultProtocol true (fun () ->
            executePreparedWith
                (fun updated session -> { session with Statements = Map.add statementId updated session.Statements })
                session statement values)
