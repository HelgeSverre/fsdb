/// Per-connection session state: current database and session variables.
module Fsdb.Session

open System
open System.Collections.Concurrent
open System.Runtime.CompilerServices
open Fsdb.Ast
open Fsdb.Collections
open Fsdb.Diagnostics
open Fsdb.Protocol
open Fsdb.Storage
open Fsdb.Value
open Fsdb.Temporal
open Fsdb.Sql

type LongDataBuffer() =
    let pageSize = 1024
    let pages = ResizeArray<byte[]>()
    let mutable length = 0

    member _.Length = length
    member _.ReservedBytes = int64 pages.Count * int64 pageSize

    member _.Append(bytes: byte[]) =
        let mutable sourceOffset = 0

        while sourceOffset < bytes.Length do
            if length = pages.Count * pageSize then
                pages.Add(Array.zeroCreate pageSize)

            let pageOffset = length % pageSize
            let copied = min (pageSize - pageOffset) (bytes.Length - sourceOffset)
            Array.Copy(bytes, sourceOffset, pages.[pages.Count - 1], pageOffset, copied)
            sourceOffset <- sourceOffset + copied
            length <- length + copied

    member _.ToArray() =
        let bytes = Array.zeroCreate<byte> length
        let mutable destinationOffset = 0

        for page in pages do
            let copied = min pageSize (length - destinationOffset)
            Array.Copy(page, 0, bytes, destinationOffset, copied)
            destinationOffset <- destinationOffset + copied

        bytes

/// Session defaults not backed by a live Limits setting.
let defaultVariables: Map<string, string option> =
    Map.ofList
        [ "version", ServerVersion
          "version_comment", "fsdb"
          "version_compile_os", (if OperatingSystem.IsWindows() then "Win64" elif OperatingSystem.IsMacOS() then "osx" else "Linux")
          "sql_mode", SqlMode.defaultText
          "binlog_format", "ROW"
          "sql_log_bin", "1"
          "character_set_client", "utf8mb4"
          "character_set_connection", "utf8mb4"
          "character_set_results", "utf8mb4"
          "character_set_server", "utf8mb4"
          "collation_connection", "utf8mb4_general_ci"
          "collation_server", "utf8mb4_general_ci"
          "character_set_database", "utf8mb4"
          "collation_database", "utf8mb4_0900_ai_ci"
          "lc_time_names", "en_US"
          "autocommit", "1"
          "completion_type", "NO_CHAIN"
          "system_time_zone", "UTC"
          "time_zone", "SYSTEM"
          "session_track_schema", "ON"
          "session_track_state_change", "OFF"
          "session_track_transaction_info", "OFF"
          "session_track_system_variables",
          "time_zone,autocommit,character_set_client,character_set_results,character_set_connection"
          "auto_increment_increment", "1"
          // mysqldump reads these before setting them.
          "foreign_key_checks", "1"
          "unique_checks", "1"
          "sql_notes", "1"
          "sql_safe_updates", "0"
          "sql_select_limit", string UInt64.MaxValue
          "transaction_isolation", "REPEATABLE-READ"
          "transaction_read_only", "0"
          "tx_read_only", "0"
          "lower_case_table_names", "2"
          "have_ssl", "DISABLED"
          "init_connect", ""
          "license", "GPL"
          "group_concat_max_len", "1024"
          "max_error_count", "1024"
          "max_sp_recursion_depth", "0"
          "max_execution_time", "0"
          "long_query_time", "10.000000"
          "general_log", "0"
          "slow_query_log", "0"
          "log_output", "FILE"
          "div_precision_increment", "4"
          "information_schema_stats_expiry", "86400"
          "max_heap_table_size", "16777216"
          "tmp_table_size", "16777216"
          "performance_schema", "0"
          "query_cache_size", "0"
          "query_cache_type", "OFF"
          "protocol_compression_algorithms", "zlib,zstd,uncompressed"
          "block_encryption_mode", "aes-128-ecb"
          "default_storage_engine", "InnoDB"
          "event_scheduler", "ON"
          "activate_all_roles_on_login", "OFF"
          "mandatory_roles", ""
          "innodb_buffer_pool_size", "134217728"
          "innodb_file_per_table", "ON"
          "innodb_ft_enable_stopword", "ON"
          "innodb_ft_max_token_size", "84"
          "innodb_ft_min_token_size", "3"
          "innodb_optimize_fulltext_only", "OFF"
          "ngram_token_size", string FullText.ngramTokenSize
          "innodb_ft_cache_size", string StorageOptions.defaults.FullTextCacheSize
          "innodb_ft_total_cache_size", string StorageOptions.defaults.FullTextTotalCacheSize
          "ft_query_expansion_limit", string StorageOptions.defaults.FullTextQueryExpansionLimit
          "read_only", "OFF"
          "restrict_fk_on_non_standard_key", "ON"
          "sql_generate_invisible_primary_key", "OFF"
          // The listener replaces the values that describe this server.
          "port", "0"
          "socket", ""
          "hostname", Environment.MachineName
          "datadir", ""
          "tmpdir", IO.Path.GetTempPath().TrimEnd(IO.Path.DirectorySeparatorChar)
          "server_uuid", string (Guid.NewGuid())
          "version_compile_machine", Runtime.InteropServices.RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant()
          "require_secure_transport", "OFF"
          "sql_quote_show_create", "ON" ]
        |> Map.map (fun _ v -> Some v)
        |> fun known -> InertVariables.all |> Map.fold (fun variables name (_, variable) -> Map.add name (Some variable.Default) variables) known
        |> Map.add "secure_file_priv" None
        |> Map.add "innodb_ft_user_stopword_table" None
        |> Map.add "innodb_ft_server_stopword_table" None

let private storeDefaults: (string * (Store -> string)) list =
    [ "innodb_ft_min_token_size", fun store -> string store.FullTextWordLengths.Minimum
      "innodb_ft_max_token_size", fun store -> string store.FullTextWordLengths.Maximum
      "ngram_token_size", fun store -> string store.NgramTokenSize
      "innodb_ft_cache_size", fun store -> string store.FullTextCacheSize
      "innodb_ft_total_cache_size", fun store -> string store.FullTextTotalCacheSize ]

/// Recomputes defaults so configured limits and reported values cannot drift.
let private liveDefaults (store: Store) : Map<string, string option> =
    let withLimits =
        Limits.variables ()
        |> List.fold (fun m (name, value) -> Map.add name (Some value) m) defaultVariables

    storeDefaults
    |> List.fold (fun m (name, value) -> Map.add name (Some(value store)) m) withLimits

let private tryLiveDefault (store: Store) name : string option option =
    storeDefaults
    |> List.tryPick (fun (variable, value) -> if variable = name then Some(Some(value store)) else None)
    |> Option.orElseWith (fun () ->
        Limits.tryVariable name
        |> Option.map Some
        |> Option.orElseWith (fun () -> Map.tryFind name defaultVariables))

/// GLOBAL overrides share Store.Lock identity and expire with the store.
let private globalVariablesByStore =
    ConditionalWeakTable<obj, ConcurrentDictionary<string, string option>>()

let private globalVariablesOf (store: Store) : ConcurrentDictionary<string, string option> =
    globalVariablesByStore.GetValue(store.Lock, (fun _ -> ConcurrentDictionary()))

let private unquoteAccountPart (value: string) =
    let value = value.Trim()

    if value.Length >= 2 && (value.[0] = value.[value.Length - 1]) && (value.[0] = '`' || value.[0] = '\'') then
        let quote = string value.[0]
        value.[1 .. value.Length - 2].Replace(quote + quote, quote)
    else
        value

let tryParseMandatoryRoles (value: string) =
    let value = value.Trim()

    if value = "" then
        Some []
    else
        match Parser.parse ("SET ROLE " + value) with
        | Ok(SetRole(NamedRoles roles)) -> roles |> List.map (fun (name, host) -> Fsdb.Auth.account name host) |> Some
        | _ ->
            match Parser.splitNonEmptyTopLevelCommaSeparatedWithOptions Parser.defaultOptions value with
            | Result.Error _ -> None
            | Result.Ok identities ->
                let roles =
                    identities
                    |> List.map (fun identity ->
                        let separator = identity.LastIndexOf '@'

                        let name, host =
                            if separator < 0 then
                                unquoteAccountPart identity, "%"
                            else
                                unquoteAccountPart identity[.. separator - 1], unquoteAccountPart identity[separator + 1 ..]

                        if name = "" || host = "" then None else Some(Fsdb.Auth.account name host))

                roles |> tryAllSome

/// Applies a global override without changing the issuing session.
let setGlobalVariable (store: Store) (name: string) (value: string option) : unit =
    let name = name.ToLowerInvariant()

    lock store.Lock (fun () ->
        (globalVariablesOf store).[name] <- value

        if name = "mandatory_roles" then
            value
            |> Option.bind tryParseMandatoryRoles
            |> Option.defaultValue []
            |> Fsdb.Auth.setMandatoryRoles store)

/// `None` is unknown; `Some None` is a known variable holding NULL.
let tryGlobalVariable (store: Store) (name: string) : string option option =
    let name = name.ToLowerInvariant()

    match (globalVariablesOf store).TryGetValue name with
    | true, v -> Some v
    | false, _ -> tryLiveDefault store name

let eventSchedulerEnabled store =
    tryGlobalVariable store "event_scheduler"
    |> Option.flatten
    |> Option.exists (fun value -> value = "1" || value.Equals("ON", StringComparison.OrdinalIgnoreCase))

let initialRoles store account =
    let applicable = Fsdb.Auth.applicableRolesForAccount store account

    let activateAll =
        tryGlobalVariable store "activate_all_roles_on_login"
        |> Option.flatten
        |> Option.exists (fun value -> value = "1" || value.Equals("ON", StringComparison.OrdinalIgnoreCase))

    if activateAll then
        applicable
    else
        Fsdb.Auth.defaultRolesForAccount store account
        |> List.filter (fun role -> applicable |> List.exists (Fsdb.Auth.sameAccount role))

/// Returns defaults overlaid with the store's GLOBAL assignments.
let globalVariablesSnapshot (store: Store) : Map<string, string option> =
    globalVariablesOf store
    |> Seq.fold (fun m (kv: System.Collections.Generic.KeyValuePair<string, string option>) -> Map.add kv.Key kv.Value m) (liveDefaults store)

[<RequireQualifiedAccess>]
type PreparedDependency =
    | Table of created: DateTime * revision: int64
    | View of Fsdb.Engine.SystemCatalog.View.Entry

/// A connection-local prepared statement with independent SQL-derived and wire-decoding types.
type PreparedStmt =
    { Ast: Statement option
      Sql: string
      ParamCount: int
      LastParamTypes: (byte * bool) list option
      ParameterTypes: Fsdb.PreparedMetadata.ParameterTypes option
      SchemaDependencies: Map<string * string, PreparedDependency option>
      /// The selected schema at PREPARE time binds unqualified names during execution.
      PreparationDatabase: string option
      DivisionPrecisionIncrement: int }

/// A materialized read-only result retained between COM_STMT_FETCH calls.
type PreparedCursor =
    { Metadata: ColumnMetadata list
      Rows: string option list array
      Offset: int
      RetainedBytes: int64 }

type HandlerCursorPosition =
    | Unpositioned
    | BeforeFirst
    | AtRow of RowId
    | AfterLast

type TableHandler =
    { Database: string
      Table: string
      Temporary: bool
      CreateTime: DateTime
      Columns: Fsdb.Ast.ColumnDef list
      Indexes: Fsdb.Ast.IndexDef list
      Positions: Map<string, HandlerCursorPosition> }

type TransactionIsolation =
    | ReadUncommitted
    | ReadCommitted
    | RepeatableRead
    | Serializable

type XaAssociationState =
    | Active
    | Idle

type Savepoint =
    { Sequence: int
      Seeded: bool
      BaseCatalog: Catalog
      Catalog: Catalog
      TemporaryCatalog: Catalog
      PendingEventCount: int
      RollbackWork: int64
      GapLocks: Storage.RowLockStripe list
      EngineActive: bool
      MetadataTables: Set<string> }

type TransportMetrics =
    { mutable BytesReceived: int64
      mutable BytesSent: int64 }

let private liveTransportMetrics = ConditionalWeakTable<TransportMetrics, obj>()

let internal registerTransportMetrics metrics =
    liveTransportMetrics.GetValue(metrics, fun _ -> obj()) |> ignore

let internal resetTransportMetrics () =
    for KeyValue(metrics, _) in liveTransportMetrics do
        Threading.Interlocked.Exchange(&metrics.BytesReceived, 0L) |> ignore
        Threading.Interlocked.Exchange(&metrics.BytesSent, 0L) |> ignore

type TransactionTrackingKind =
    | NoTrackedTransaction
    | ExplicitTrackedTransaction
    | ImplicitTrackedTransaction

type TransactionTrackingState =
    { Kind: TransactionTrackingKind
      ReadTransactional: bool
      WroteTransactional: bool
      UnsafeStatement: bool
      SentResultSet: bool
      LockedTables: bool }

type TransactionTracking =
    { State: TransactionTrackingState
      Characteristics: string
      CharacteristicsVersion: int64 }

let private emptyTransactionTrackingState =
    { Kind = NoTrackedTransaction
      ReadTransactional = false
      WroteTransactional = false
      UnsafeStatement = false
      SentResultSet = false
      LockedTables = false }

let private emptyTransactionTracking =
    { State = emptyTransactionTrackingState
      Characteristics = ""
      CharacteristicsVersion = 0L }

type TransactionEngineAccess = UnusedEngine | ReadEngine | LockedEngine

/// One open transaction. `Snapshot` is private until COMMIT. `BaseCatalog`
/// tracks the write base as it refreshes. Plain repeatable reads have a
/// separate committed view and overlay the transaction's changes on it.
type Transaction =
    { Snapshot: Store
      BaseCatalog: Catalog
      Isolation: TransactionIsolation
      ReadOnly: bool
      /// Set after the first database statement seeds a repeatable-read view.
      Seeded: bool
      EngineAccess: TransactionEngineAccess
      /// First image of each temporary table changed by transactional DML.
      TemporaryRowsBefore: Catalog
      /// Sequence numbers preserve establishment order independently of writes.
      Savepoints: Map<string, Savepoint>
      /// Monotonic and never reused after a savepoint is dropped.
      NextSavepointSeq: int
      Xa: (Xa.Xid * XaAssociationState) option }

/// Routine DDL invalidates connection-local loading diagnostics.
type RoutineDiagnosticCache() =
    let loaded = System.Collections.Generic.HashSet<string * string * string>()
    let mutable procedureRows = None
    let mutable functionRows = None

    let sameRows previous current =
        match previous, current with
        | Some previous, Some current -> Object.ReferenceEquals(previous, current)
        | None, None -> true
        | _ -> false

    member _.FirstLoad(store, kind, schema: string, name: string) =
        let rows table =
            Storage.tableSnapshot store "mysql" table
            |> Result.toOption
            |> Option.map _.RowsArray
        let procedures, functions = rows "routines", rows "functions"
        if not (sameRows procedureRows procedures && sameRows functionRows functions) then
            loaded.Clear()
            procedureRows <- procedures
            functionRows <- functions
        loaded.Add(kind, schema.ToLowerInvariant(), name.ToLowerInvariant())

type Session =
    { ConnectionId: int
      /// The selected account's name. `"root"` for a session built directly.
      User: string
      /// The Host column of the account selected during authentication.
      AccountHost: string
      /// Directly granted roles enabled for this connection.
      ActiveRoles: Fsdb.Auth.Account list
      /// An authenticated expired credential restricts this connection to
      /// password-reset statements until one succeeds.
      PasswordExpired: bool
      /// The username the client supplied in its handshake.
      LoginUser: string
      /// The peer address used for `USER()` and `SESSION_USER()`.
      ClientHost: string
      Database: string option
      /// A present key may hold NULL; a missing key is unknown.
      Variables: Map<string, string option>
      /// User variables retain their Value type; missing names read as NULL.
      UserVariables: Map<string, Value>
      /// Shared store; currentStore selects a private transaction snapshot.
      Store: Store
      /// Connection-local tables keyed by their logical database and name.
      TemporaryCatalog: Catalog
      /// OK-packet insert id; explicit values may change it.
      LastInsertId: int64
      /// LAST_INSERT_ID() value; only generated values change it.
      LastGeneratedId: int64
      /// Values exposed by `ROW_COUNT()` and `FOUND_ROWS()` for the previous
      /// statement on this connection.
      LastRowCount: int64
      FoundRows: uint64
      /// Carries SQL_CALC_FOUND_ROWS across execution into `recordResult`,
      /// which would otherwise replace it with the limited result length.
      PendingFoundRows: uint64 option
      /// Conditions from the most recently executed statement.
      Diagnostics: Condition list
      /// Counts include conditions discarded after max_error_count is reached.
      DiagnosticsCount: int
      DiagnosticsErrorCount: int
      /// Session changes encoded in the successful command's final OK packet.
      SessionStateChanges: SessionStateChange list
      TransactionTracking: TransactionTracking
      /// Per-column wire descriptors for the latest typed result set.
      LastResultColumnMetadata: ColumnMetadata list
      /// `Some` between BEGIN/START TRANSACTION and COMMIT/ROLLBACK.
      Tx: Transaction option
      PendingTransactionReadOnly: bool option
      PendingTransactionIsolation: TransactionIsolation option
      /// Binary-protocol statements by connection-local id.
      Statements: Map<int, PreparedStmt>
      /// At most one forward-only cursor per prepared statement.
      Cursors: Map<int, PreparedCursor>
      /// Session-local low-level table cursors keyed by OPEN name or alias.
      TableHandlers: Map<string, TableHandler>
      /// SQL PREPARE names are connection-local strings rather than the
      /// integer ids assigned by COM_STMT_PREPARE.
      TextStatements: Map<string, PreparedStmt>
      /// Active stored-procedure identities, innermost first.
      RoutineStack: (string * string * string) list
      RoutineDiagnostics: RoutineDiagnosticCache
      /// The next id COM_STMT_PREPARE will assign.
      NextStmtId: int
      /// Paged COM_STMT_SEND_LONG_DATA buffers keyed by statement and param.
      LongData: Map<int * int, LongDataBuffer>
      /// Logical payload bytes held in `LongData` for limit checks.
      LongDataBytes: int64
      /// Statements with an overflow surface it on EXECUTE because
      /// SEND_LONG_DATA has no reply.
      LongDataOverflow: Set<int>
      /// Embedding functions layered over built-ins by QueryHandler.
      CustomFunctions: Fsdb.Functions.Registry
      /// Effective handshake capabilities.
      Capabilities: uint32
      Compression: Fsdb.Compression.Algorithm option
      MultiStatementsEnabled: bool
      StatusCounters: Fsdb.InformationSchema.StatusCounters
      TlsVersion: string option
      TlsCipher: string option
      AuthenticationRsaPublicKeys: Map<Authentication.Plugin, string>
      SecureFiles: ServerOptions.SecureFilePolicy
      CloseAfterReply: bool
      TransportMetrics: TransportMetrics }

let create (connectionId: int) (store: Store) : Session =
    // New sessions inherit the current GLOBAL values.
    let variables =
        (globalVariablesOf store) |> Seq.fold (fun acc (KeyValue(k, v)) -> Map.add k v acc) (liveDefaults store)
    let sessionStore = { store with ExecutionSettings = store.ExecutionSettings }

    variables
    |> Map.tryFind "time_zone"
    |> Option.flatten
    |> Option.bind (TimeZones.resolve store)
    |> Option.iter (setTimeZone sessionStore)

    let metrics =
        { BytesReceived = 0L
          BytesSent = 0L }
    registerTransportMetrics metrics

    { ConnectionId = connectionId
      User = "root"
      AccountHost = "%"
      ActiveRoles = initialRoles store (Fsdb.Auth.account "root" "%")
      PasswordExpired = false
      LoginUser = ""
      ClientHost = "localhost"
      Database = None
      Variables = variables
      UserVariables = Map.empty
      // Reference fields stay shared; mutable SQL-mode settings stay per session.
      Store = sessionStore
      TemporaryCatalog = Map.empty
      LastInsertId = 0L
      LastGeneratedId = 0L
      LastRowCount = 0L
      FoundRows = 0UL
      PendingFoundRows = None
      Diagnostics = []
      DiagnosticsCount = 0
      DiagnosticsErrorCount = 0
      SessionStateChanges = []
      TransactionTracking = emptyTransactionTracking
      LastResultColumnMetadata = []
      Tx = None
      PendingTransactionReadOnly = None
      PendingTransactionIsolation = None
      Statements = Map.empty
      Cursors = Map.empty
      TableHandlers = Map.empty
      TextStatements = Map.empty
      RoutineStack = []
      RoutineDiagnostics = RoutineDiagnosticCache()
      NextStmtId = 1
      LongData = Map.empty
      LongDataBytes = 0L
      LongDataOverflow = Set.empty
      CustomFunctions = Fsdb.Functions.empty
      Capabilities = 0u
      Compression = None
      MultiStatementsEnabled = false
      StatusCounters = Fsdb.InformationSchema.createStatusCounters ()
      TlsVersion = None
      TlsCipher = None
      AuthenticationRsaPublicKeys = Map.empty
      SecureFiles = ServerOptions.SecureFilePolicy.Disabled
      CloseAfterReply = false
      TransportMetrics = metrics }

/// Applies immutable listener settings to the state visible from SQL.
let withServerOptions (options: ServerOptions.Settings) (session: Session) =
    { session with
        SecureFiles = options.SecureFiles
        Variables = session.Variables |> Map.add "secure_file_priv" (ServerOptions.secureFileVariable options.SecureFiles) }

let clearSessionStateChanges (session: Session) =
    { session with SessionStateChanges = [] }

let private booleanSystemVariables =
    Set.ofList
        [ "autocommit"
          "general_log"
          "slow_query_log"
          "sql_log_bin"
          "sql_safe_updates"
          "foreign_key_checks"
          "innodb_file_per_table"
          "local_infile"
          "performance_schema"
          "read_only"
          "restrict_fk_on_non_standard_key"
          "session_track_schema"
          "session_track_state_change"
          "sql_generate_invisible_primary_key"
          "sql_notes"
          "transaction_read_only"
          "tx_read_only"
          "unique_checks" ]

let isBooleanVariable name = Set.contains name booleanSystemVariables

/// Displays a switch the way SHOW VARIABLES and session tracking do.
let booleanVariableText (value: string option) =
    match value |> Option.map (_.Trim().ToUpperInvariant()) with
    | Some("0" | "OFF" | "FALSE") -> "OFF"
    | _ -> "ON"

let private sessionTrackValue (name: string) (value: string option) =
    match value with
    | None -> ""
    | value when isBooleanVariable name -> booleanVariableText value
    | Some value -> value

let private trackingIsEnabled name (session: Session) =
    session.Variables
    |> Map.tryFind name
    |> Option.flatten
    |> Option.exists (fun value ->
        value.Equals("1", StringComparison.OrdinalIgnoreCase)
        || value.Equals("ON", StringComparison.OrdinalIgnoreCase))

let private appendSessionStateChanges stateChanged (changes: Protocol.SessionStateChange list) (session: Session) =
    if not (hasCapability ClientSessionTrack session.Capabilities) then
        session
    else
        let changes =
            if stateChanged && trackingIsEnabled "session_track_state_change" session then
                changes @ [ Protocol.StateChanged ]
            else
                changes

        { session with SessionStateChanges = session.SessionStateChanges @ changes }

let private trackedSystemVariableNames (session: Session) =
    let value =
        session.Variables
        |> Map.tryFind "session_track_system_variables"
        |> Option.flatten
        |> Option.defaultValue ""

    if Limits.trackedSystemVariablesExceedLimit value then
        Set.empty
    else
        value.Split(',', StringSplitOptions.RemoveEmptyEntries ||| StringSplitOptions.TrimEntries)
        |> Seq.map _.ToLowerInvariant()
        |> Set.ofSeq

let trackSystemVariableAssignments stateChanged (names: string list) (session: Session) =
    if not (hasCapability ClientSessionTrack session.Capabilities) then
        session
    else
        let tracked = trackedSystemVariableNames session
        let tracksAll = Set.contains "*" tracked

        names
        |> List.distinct
        |> List.choose (fun name ->
            let name = name.ToLowerInvariant()

            if tracksAll || Set.contains name tracked then
                session.Variables
                |> Map.tryFind name
                |> Option.map (fun value -> Protocol.SystemVariableChanged(name, sessionTrackValue name value))
            else
                None)
        |> fun changes -> appendSessionStateChanges stateChanged changes session

let internal refreshDatabaseCharacterVariables (session: Session) =
    let collation =
        session.Database
        |> Option.map (Storage.databaseCollation session.Store.Catalog)
        |> Option.defaultValue Collation.defaultCollation
    let variables =
        session.Variables
        |> Map.add "character_set_database" (Some(Collation.charsetOfCollation collation.Name))
        |> Map.add "collation_database" (Some collation.Name)
    { session with Variables = variables }

let trackSchemaAssignment (schema: string) (session: Session) =
    let changes =
        if trackingIsEnabled "session_track_schema" session then
            [ Protocol.SchemaChanged schema ]
        else
            []

    session |> refreshDatabaseCharacterVariables |> appendSessionStateChanges true changes

type TransactionTrackingLevel =
    | TransactionTrackingOff
    | TransactionStateOnly
    | TransactionCharacteristics

let private transactionTrackingLevel (session: Session) =
    match session.Variables |> Map.tryFind "session_track_transaction_info" |> Option.flatten with
    | Some value when value.Equals("STATE", StringComparison.OrdinalIgnoreCase) -> TransactionStateOnly
    | Some value when value.Equals("CHARACTERISTICS", StringComparison.OrdinalIgnoreCase) -> TransactionCharacteristics
    | _ -> TransactionTrackingOff

let private renderTransactionState state =
    String(
        [| match state.Kind with
           | ExplicitTrackedTransaction -> 'T'
           | ImplicitTrackedTransaction -> 'I'
           | NoTrackedTransaction -> '_'
           '_'
           if state.ReadTransactional then 'R' else '_'
           '_'
           if state.WroteTransactional then 'W' else '_'
           if state.UnsafeStatement then 's' else '_'
           if state.SentResultSet then 'S' else '_'
           if state.LockedTables then 'L' else '_' |]
    )

let beginTransactionTracking kind characteristics (session: Session) =
    { session with
        TransactionTracking =
            { State = { emptyTransactionTrackingState with Kind = kind }
              Characteristics = characteristics
              CharacteristicsVersion = session.TransactionTracking.CharacteristicsVersion + 1L } }

let endTransactionTracking (session: Session) =
    { session with
        TransactionTracking =
            { emptyTransactionTracking with
                CharacteristicsVersion = session.TransactionTracking.CharacteristicsVersion + 1L } }

let setTransactionCharacteristics characteristics (session: Session) =
    { session with
        TransactionTracking =
            { session.TransactionTracking with
                Characteristics = characteristics
                CharacteristicsVersion = session.TransactionTracking.CharacteristicsVersion + 1L } }

let trackTransactionActivity readTransactional wroteTransactional unsafeStatement (session: Session) =
    let state = session.TransactionTracking.State

    if state.Kind = NoTrackedTransaction && not state.LockedTables then
        session
    else
        { session with
            TransactionTracking =
                { session.TransactionTracking with
                    State =
                        { state with
                            ReadTransactional = state.ReadTransactional || readTransactional
                            WroteTransactional = state.WroteTransactional || wroteTransactional
                            UnsafeStatement = state.UnsafeStatement || unsafeStatement } } }

let trackTransactionResultSet (session: Session) =
    let state = session.TransactionTracking.State

    if state.Kind = NoTrackedTransaction && not state.LockedTables then
        session
    else
        { session with
            TransactionTracking =
                { session.TransactionTracking with
                    State = { state with SentResultSet = true } } }

let trackExplicitTableLocks readTransactional wroteTransactional (session: Session) =
    let implicitTransaction =
        session.Variables
        |> Map.tryFind "autocommit"
        |> Option.flatten
        |> Option.contains "0"

    { session with
        TransactionTracking =
            { session.TransactionTracking with
                State =
                    { emptyTransactionTrackingState with
                        Kind = if implicitTransaction then ImplicitTrackedTransaction else NoTrackedTransaction
                        ReadTransactional = implicitTransaction && readTransactional
                        WroteTransactional = implicitTransaction && wroteTransactional
                        LockedTables = true } } }

let finalizeTransactionTracking (previous: Session) (session: Session) =
    if not (hasCapability ClientSessionTrack session.Capabilities) then
        session
    else
        let previousLevel = transactionTrackingLevel previous
        let level = transactionTrackingLevel session
        let previousTracking = previous.TransactionTracking
        let tracking = session.TransactionTracking

        let characteristics =
            if
                level = TransactionCharacteristics
                && (previousLevel <> TransactionCharacteristics
                    || previousTracking.CharacteristicsVersion <> tracking.CharacteristicsVersion)
            then
                [ Protocol.TransactionCharacteristicsChanged tracking.Characteristics ]
            else
                []

        let state =
            if
                level <> TransactionTrackingOff
                && previousTracking.State <> tracking.State
            then
                [ Protocol.TransactionStateChanged(renderTransactionState tracking.State) ]
            else
                []

        { session with SessionStateChanges = session.SessionStateChanges @ characteristics @ state }

/// Resolves statement storage to the active transaction snapshot when present.
let currentStore (session: Session) : Store =
    session.Tx |> Option.map (fun tx -> tx.Snapshot) |> Option.defaultValue session.Store

/// General-log entries publish outside the issuing transaction, like MySQL's
/// non-transactional log table. The destination setting is shared by sessions.
let private tableLogEnabled store variable =
    match globalVariablesByStore.TryGetValue store.Lock with
    | false, _ -> false
    | true, variables ->
        match variables.TryGetValue variable, variables.TryGetValue "log_output" with
        | (true, Some "1"), (true, Some output) ->
            let outputs = output.Split(',') |> Set.ofArray
            outputs.Contains "TABLE" && not (outputs.Contains "NONE")
        | _ -> false

let internal generalLogTableEnabled store = tableLogEnabled store "general_log"
let internal slowLogTableEnabled store = tableLogEnabled store "slow_query_log"

let internal recordGeneralCommand (session: Session) commandType (sql: string) =
    if generalLogTableEnabled session.Store then
        let userHost = sprintf "%s[%s] @  [%s]" session.User session.LoginUser session.ClientHost

        match
            Storage.insertRows
                session.Store
                "mysql"
                "general_log"
                (Some [ "user_host"; "thread_id"; "server_id"; "command_type"; "argument" ])
                [ [ VString userHost
                    VInt(int64 session.ConnectionId)
                    VInt 1L
                    VString commandType
                    VBytes(System.Text.Encoding.UTF8.GetBytes(Log.generalLogSql sql)) ] ]
        with
        | Result.Ok _ -> ()
        | Result.Error error -> Log.diagnostic "fsdb: general log write failed: %A" error

let internal recordSlowCommand (session: Session) (sql: string) (elapsed: TimeSpan) rowsSent rowsExamined =
    if slowLogTableEnabled session.Store then
        let userHost = sprintf "%s[%s] @  [%s]" session.User session.LoginUser session.ClientHost
        let startedAt = DateTime.UtcNow - elapsed

        match
            Storage.insertRows
                session.Store
                "mysql"
                "slow_log"
                (Some
                    [ "start_time"; "user_host"; "query_time"; "lock_time"; "rows_sent"; "rows_examined"
                      "db"; "last_insert_id"; "insert_id"; "server_id"; "sql_text"; "thread_id" ])
                [ [ VTimestamp startedAt
                    VString userHost
                    VTime(timeValueOrClamp elapsed.Ticks)
                    VTime(timeValueOrClamp 0L)
                    VInt rowsSent
                    VInt rowsExamined
                    VString(session.Database |> Option.defaultValue "")
                    VInt session.LastInsertId
                    VInt session.LastGeneratedId
                    VInt 1L
                    VBytes(System.Text.Encoding.UTF8.GetBytes(Log.generalLogSql sql))
                    VInt(int64 session.ConnectionId) ] ]
        with
        | Result.Ok _ -> ()
        | Result.Error error -> Log.diagnostic "fsdb: slow log write failed: %A" error
