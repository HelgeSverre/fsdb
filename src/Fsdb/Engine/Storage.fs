/// In-memory multi-database catalog with lock-free immutable read snapshots.
/// Writers prepare private roots concurrently and publish through the owning
/// database slot; indexed point updates additionally coordinate stable rows.
module Fsdb.Storage

open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.Collections.Immutable
open System.Globalization
open System.Runtime.CompilerServices
open System.Text
open System.Threading
open Fsdb.Collections
open Fsdb.Ast
open Fsdb.Value
open Fsdb.Temporal
open Fsdb.Sql
open Fsdb.Engine

/// Raised when an optimistic transaction merge finds a row or schema that
/// changed after the transaction snapshot was taken. `QueryHandler` reports
/// it as MySQL error 1205 so callers can retry the transaction.
exception LockWaitTimeout of dbName: string
exception LockNowait of dbName: string
exception DeadlockVictim of dbName: string
exception IndexExpressionError of code: int * message: string

type private IndexExpressionDiagnostics =
    | Silent = 0
    | Warn = 1
    | Fail = 2

let private indexExpressionDiagnostics = AsyncLocal<IndexExpressionDiagnostics>()
let private reportedIndexExpressions = AsyncLocal<Dictionary<Value[], HashSet<string>> option>()
let private permissiveIndexExpressions = AsyncLocal<bool>()

let internal withPermissiveIndexExpressions permissive operation =
    DynamicScope.withValue permissiveIndexExpressions permissive operation

/// Storage-layer failures, mapped to MySQL error codes by `toMySqlError`.
/// `ExpressionError` carries an already-formed MySQL (code, message) pair
/// through from `Executor`'s row-level expression evaluation (e.g. an
/// `UPDATE ... SET` right-hand side). `Storage` doesn't know that
/// vocabulary, so the failure travels through the same
/// `Result<_, StorageError>` path as every other write error.
type StorageError =
    | NoSuchDatabase of name: string
    | DatabaseExists of name: string
    /// Dropping a system schema (`mysql`) — MySQL's 3552. Guarded here at
    /// the storage layer so every caller (executor, WAL replay) is covered.
    | SystemSchemaAccess of schema: string
    | TableExists of name: string
    | NoSuchTable of database: string * table: string
    | UnknownColumn of name: string
    | ColumnCountMismatch of expected: int * actual: int
    | NotNullViolation of column: string
    | InvalidValueForColumn of column: string * value: string
    | DataTooLongForColumn of column: string * row: int
    /// An ENUM (or SET) column rejected a value — MySQL's own 1265
    /// "Data truncated" (SQLSTATE 01000), distinct from the 1366 incorrect-
    /// value error other column types raise in strict mode.
    | DataTruncatedForColumn of column: string
    | FullTextColumnNotAllowed of column: string
    | FullTextParserNotDefined of parser: string
    /// A value doesn't fit the column's numeric range — MySQL's 1264
    /// (SQLSTATE 22003), raised in strict mode when `ALTER ... MODIFY`
    /// narrows an integer type over existing out-of-range rows.
    | OutOfRangeForColumn of column: string
    | ExpressionError of code: int * message: string
    | StoredProgramFailure of SqlState.Error
    /// A unique index (or the primary key, reported as `"PRIMARY"`) already
    /// has a row with this value.
    | DuplicateKey of table: string * keyName: string * value: string
    /// `DELETE`/parent-row `UPDATE` blocked by a child row through a
    /// `RESTRICT`/`NO ACTION` (or unspecified) `ON DELETE` foreign key.
    | ForeignKeyRestrict of database: string * table: string * foreignKey: ForeignKeyDef
    /// `INSERT`/`UPDATE` of a child row whose foreign key columns don't
    /// match any row in the referenced table.
    | ForeignKeyParentMissing of database: string * table: string * foreignKey: ForeignKeyDef
    /// A temporal column declared a fractional-seconds precision above 6
    /// (`DATETIME(7)`) — MySQL's 1426, which names the offending column.
    | PrecisionTooBig of column: string * precision: int
    /// An `INSERT` column list or `UPDATE ... SET` explicitly targeted a
    /// generated column — MySQL's 3105.
    | GeneratedColumnAssignment of column: string * table: string
    /// A DATE/DATETIME column's implicit zero value hit NO_ZERO_DATE (on by
    /// default) — MySQL's 1292, raised e.g. by `ALTER TABLE ... ADD COLUMN`
    /// implicitly back-filling a `NOT NULL` temporal column with no
    /// `DEFAULT` on a non-empty table.
    | ZeroTemporalForColumn of typeName: string * literal: string * column: string
    | TemporalRoundingFailure of literal: string * column: string
    | InvalidDefaultValue of column: string
    /// A write aimed at a registered `fsdb` virtual table — reads resolve to
    /// the host's overlay, so letting the write through would land it in an
    /// invisible shadowed real table and silently break read-your-writes.
    /// Guarded at the storage layer (like `SystemSchemaAccess`) so every
    /// executor path — DML, DROP, TRUNCATE, ALTER — is covered at once.
    | VirtualTableReadOnly of name: string

let private foreignKeyFailureDetails (database: string) (table: string) (foreignKey: ForeignKeyDef) =
    let objectName (name: string) = SqlText.quoteIdentifier (name.ToLowerInvariant())
    let columns = List.map SqlText.quoteIdentifier >> String.concat ", "
    let parent =
        match foreignKey.RefDatabase with
        | Some parentDatabase when not (parentDatabase.Equals(database, StringComparison.OrdinalIgnoreCase)) ->
            objectName parentDatabase + "." + objectName foreignKey.RefTable
        | _ -> objectName foreignKey.RefTable
    let action clause =
        Option.filter (fun (action: string) -> not (action.Equals("NO ACTION", StringComparison.OrdinalIgnoreCase)))
        >> Option.map (fun action -> " " + clause + " " + action)
        >> Option.defaultValue ""
    sprintf "(%s.%s, CONSTRAINT %s FOREIGN KEY (%s) REFERENCES %s (%s)%s%s)"
        (objectName database) (objectName table) (SqlText.quoteIdentifier foreignKey.Name) (columns foreignKey.Columns)
        parent (columns foreignKey.RefColumns) (action "ON DELETE" foreignKey.OnDelete) (action "ON UPDATE" foreignKey.OnUpdate)

let private columnRangeError column row =
    1264, sprintf "Out of range value for column '%s' at row %d" column row

// The row scope ends before the executor translates a storage error.
let private outOfRangeForColumn column =
    match Diagnostics.currentRowNumber () with
    | 1 -> OutOfRangeForColumn column
    | row -> ExpressionError(columnRangeError column row)

/// MySQL error code + message for a `StorageError`, ready for the wire
/// protocol's ERR packet.
let toMySqlError (err: StorageError) : int * string =
    match err with
    | NoSuchDatabase name -> 1049, sprintf "Unknown database '%s'" name
    | SystemSchemaAccess schema -> 3552, sprintf "Access to system schema '%s' is rejected." schema
    | DatabaseExists name -> 1007, sprintf "Can't create database '%s'; database exists" name
    | TableExists name -> 1050, sprintf "Table '%s' already exists" name
    | NoSuchTable(database, table) ->
        1146, sprintf "Table '%s.%s' doesn't exist" (database.ToLowerInvariant()) (table.ToLowerInvariant())
    | UnknownColumn name -> 1054, sprintf "Unknown column '%s' in field list" name
    | ColumnCountMismatch(expected, actual) ->
        1136, sprintf "Column count doesn't match value count at row 1 (expected %d, got %d)" expected actual
    | NotNullViolation column -> 1048, sprintf "Column '%s' cannot be null" column
    | InvalidValueForColumn(column, value) -> 1366, sprintf "Incorrect value: '%s' for column '%s'" value column
    | DataTooLongForColumn(column, row) -> 1406, sprintf "Data too long for column '%s' at row %d" column row
    | DataTruncatedForColumn column -> 1265, sprintf "Data truncated for column '%s' at row 1" column
    | FullTextParserNotDefined parser -> 1128, sprintf "Function '%s' is not defined" parser
    | FullTextColumnNotAllowed column -> 1283, sprintf "Column '%s' cannot be part of FULLTEXT index" column
    | OutOfRangeForColumn column -> columnRangeError column 1
    | ExpressionError(code, message) -> code, message
    | StoredProgramFailure error -> error.Code, error.Message
    | DuplicateKey(table, keyName, value) ->
        1062, sprintf "Duplicate entry '%s' for key '%s.%s'" value (table.ToLowerInvariant()) keyName
    | ForeignKeyRestrict(database, table, foreignKey) ->
        1451, "Cannot delete or update a parent row: a foreign key constraint fails " + foreignKeyFailureDetails database table foreignKey
    | ForeignKeyParentMissing(database, table, foreignKey) ->
        1452, "Cannot add or update a child row: a foreign key constraint fails " + foreignKeyFailureDetails database table foreignKey
    | PrecisionTooBig(column, precision) ->
        1426, sprintf "Too-big precision %d specified for '%s'. Maximum is 6." precision column
    | GeneratedColumnAssignment(column, table) ->
        3105, sprintf "The value specified for generated column '%s' in table '%s' is not allowed." column table
    | ZeroTemporalForColumn(typeName, literal, column) ->
        1292, sprintf "Incorrect %s value: '%s' for column '%s' at row 1" typeName literal column
    | TemporalRoundingFailure(literal, column) ->
        1292, sprintf "Incorrect datetime value: '%s' for column '%s' at row 1" literal column
    | InvalidDefaultValue column -> 1067, sprintf "Invalid default value for '%s'" column
    // MySQL's ER_OPEN_AS_READONLY — the closest real vocabulary for "this
    // table exists but refuses writes".
    | VirtualTableReadOnly name -> 1036, sprintf "Table '%s' is read only" name

let private captureIndexExpressionError operation =
    try
        operation ()
    with IndexExpressionError(code, message) ->
        Error(ExpressionError(code, message))

let private compareIndexedValues (collationName: string option) (left: Value) (right: Value) =
    match left, right with
    | VString left, VString right ->
        collationName
        |> Collation.findOrDefault
        |> fun collation -> collation.Compare left right
    // Keep stored integer order exact above 2^53; a DOUBLE search boundary
    // is only a candidate cut and the SQL predicate filters the result.
    | VInt left, VInt right -> Operators.compare left right
    | VUInt left, VUInt right -> Operators.compare left right
    | VInt left, VUInt right -> Operators.compare (bigint left) (bigint right)
    | VUInt left, VInt right -> Operators.compare (bigint left) (bigint right)
    | VInt left, VDouble right -> Value.compareIntegerToDouble (bigint left) right
    | VUInt left, VDouble right -> Value.compareIntegerToDouble (bigint left) right
    | VDouble left, VInt right -> -(Value.compareIntegerToDouble (bigint right) left)
    | VDouble left, VUInt right -> -(Value.compareIntegerToDouble (bigint right) left)
    | VDecimal left, VDouble right -> Value.compareDecimalToDouble left right
    | VDouble left, VDecimal right -> -(Value.compareDecimalToDouble right left)
    | _ -> compareTotal left right

let private compareIndexedKeys
    (collations: string option list)
    (directions: Direction list)
    (left: Value list)
    (right: Value list)
    =
    // Validate every component's width even after an earlier value differs.
    let rec walk comparison collations directions left right =
        match collations, directions, left, right with
        | [], [], [], [] -> comparison
        | collation :: collations, direction :: directions, first :: left, second :: right ->
            let comparison =
                if comparison <> 0 then comparison
                else
                    let valueComparison = compareIndexedValues collation first second
                    if direction = Desc then -valueComparison else valueComparison
            walk comparison collations directions left right
        | _ -> invalidArg "left" "Index values, collations, and directions must have matching widths"
    walk 0 collations directions left right

let inline private compareIndexedRows collations directions left (leftId: RowId) right (rightId: RowId) =
    match compareIndexedKeys collations directions left right with
    | 0 -> Operators.compare (RowId.value leftId) (RowId.value rightId)
    | comparison -> comparison

[<CustomEquality; CustomComparison>]
type SecondaryOrderEntry = private { CollationNames: string option list; Directions: Direction list; Values: Value list; RowId: RowId } with

    override this.Equals other =
        match other with
        | :? SecondaryOrderEntry as other ->
            this.CollationNames = other.CollationNames
            && this.Directions = other.Directions
            && compareIndexedKeys this.CollationNames this.Directions this.Values other.Values = 0
            && this.RowId = other.RowId
        | _ -> false

    override this.GetHashCode() = hash (this.CollationNames, this.Directions)

    interface IComparable with
        member this.CompareTo other =
            // Entries of one build share these lists.
            let compareLists left right = if obj.ReferenceEquals(left, right) then 0 else Operators.compare left right

            match other with
            | :? SecondaryOrderEntry as other ->
                match compareLists this.CollationNames other.CollationNames with
                | 0 ->
                    match compareLists this.Directions other.Directions with
                    | 0 ->
                        compareIndexedRows this.CollationNames this.Directions this.Values this.RowId other.Values other.RowId
                    | comparison -> comparison
                | comparison -> comparison
            | _ -> invalidArg "other" "SecondaryOrderEntry expected"

type SecondaryOrder = Map<string, ImmutableSortedSet<SecondaryOrderEntry>>
type FullTextIndexes = Map<string, FullText.Index<RowId>>
type SpatialIndexes = Map<string, SpatialIndex.Index<RowId>>

type private SecondaryOrderSlice =
    { IndexName: string
      ColumnIndices: int list
      PrefixLengths: int option list
      Directions: Direction list
      Entries: ImmutableSortedSet<SecondaryOrderEntry>
      First: int
      AfterLast: int }

type private IndexTraversal =
    | Forward
    | Backward

let private oppositeDirection = function
    | Asc -> Desc
    | Desc -> Asc

let private tryIndexTraversal requested stored =
    if requested = stored then
        Some Forward
    elif requested = List.map oppositeDirection stored then
        Some Backward
    else
        None

/// Cached metadata is separate from the live row store and advances only when
/// the cache is first populated, expires, or `ANALYZE TABLE` runs.
type TableStatistics =
    { RowEstimate: int
      RefreshedAt: DateTime
      IndexCardinality: Map<string, int list> }

/// A table's rows, newest last. `OriginalName` keeps the as-created casing
/// for information_schema, even though the catalog keys tables by their
/// lowercased name. `Indexes`' `UNIQUE` entries (plus the primary key) are
/// enforced via `UniqueIndex` on every `INSERT`/`UPDATE`/`upsertRows`/
/// `DELETE`; `ForeignKeys` are enforced on `INSERT`/`UPDATE`/`DELETE` (see
/// `checkFkParents`/`cascadeDelete`, also `UniqueIndex`-accelerated on the
/// parent side), gated by `Store.ForeignKeyChecks`.
type Table =
    { OriginalName: string
      /// Process-local schema revision, zero for versions decoded from a snapshot.
      SchemaRevision: int64
      /// The physical row layout keeps its identity across metadata-only DDL.
      ReadLayoutRevision: int64
      ReadIndexRevisions: Map<string, int64>
      /// Indexes used for planning but absent from the statement's pinned read view.
      UnavailableReadIndexes: Set<string>
      Columns: ColumnDef list
      /// Published pages are immutable so captured catalog roots remain
      /// valid while a write copies only the pages it changes.
      RowsArray: RowStore<Value[]>
      NextAutoId: int64
      Indexes: IndexDef list
      ForeignKeys: ForeignKeyDef list
      /// The table's own declared `[DEFAULT] CHARSET`/`COLLATE` options
      /// (`None` = server default) — rendered by `SHOW CREATE TABLE`, and
      /// distinct from the baked-in per-column defaults.
      TableCharset: string option
      TableCollation: string option
      TableComment: string
      Partitioning: HashPartitioning option
      /// When the table was created — surfaced as
      /// `information_schema.tables.CREATE_TIME` and retained by both WAL
      /// and snapshot recovery.
      CreateTime: DateTime
      Statistics: TableStatistics option
      /// Primary and unique keys resolve to stable row identities. Persistent
      /// maps preserve catalog snapshots; keys containing NULL are absent,
      /// matching MySQL uniqueness semantics.
      UniqueIndex: Map<string, Map<string, RowId>>
      /// Non-unique B-tree keys map equality keys to stable row
      /// identities. Buckets avoid per-row tree-position lookup for equality.
      SecondaryIndex: Map<string, Map<string, Set<RowId>>>
      /// Lexicographic B-tree entries support bounded ordered seeks across
      /// primary, unique, and non-unique keys.
      SecondaryOrder: SecondaryOrder
      /// FULLTEXT indexes retain token postings and row-local positions.
      /// Recovery reconstructs postings using each document's saved tokenizer.
      FullTextIndexes: FullTextIndexes
      /// SPATIAL indexes retain immutable minimum-bounding-rectangle entries.
      SpatialIndexes: SpatialIndexes }

    /// `RowsArray` as a plain list, in scan order — a fresh O(row count)
    /// copy on every access, for external validators/tools that walk a
    /// snapshot with `List.*`; every hot path reads `RowsArray` directly.
    member this.Rows: Value[] list = List.ofSeq this.RowsArray

let mutable private schemaRevision = 0L
let mutable private readLayoutRevision = 0L

let private nextSchemaRevision () = Interlocked.Increment(&schemaRevision)

let internal newReadLayoutRevision () = Interlocked.Increment(&readLayoutRevision)

let internal newReadIndexRevisions (indexes: IndexDef list) =
    indexes |> List.map (fun index -> index.Name.ToLowerInvariant(), newReadLayoutRevision ()) |> Map.ofList

let internal readIndexUnavailable (table: Table) (name: string) =
    not table.UnavailableReadIndexes.IsEmpty && Set.contains (name.ToLowerInvariant()) table.UnavailableReadIndexes

let internal isPrimaryIndex (index: IndexDef) =
    String.Equals(index.Name, "PRIMARY", StringComparison.OrdinalIgnoreCase)

let private primaryIndexDefinition columns : IndexDef =
    { Name = "PRIMARY"
      GeneratedForForeignKey = false
      KeyColumns = columns
      Unique = true
      Visible = true
      Kind = BTree }

let primaryKeyColumns (table: Table) =
    table.Indexes
    |> List.tryFind isPrimaryIndex
    |> Option.map _.Columns
    |> Option.defaultWith (fun () ->
        table.Columns
        |> List.choose (fun column -> if column.PrimaryKey then Some column.Name else None))

/// Table names are case-insensitive, keyed by their lowercased form.
type Database = Map<string, Table>

/// A point-in-time cross-database view. Live mutable state is sharded per
/// database rather than stored in one `Catalog` value.
type Catalog = Map<string, Database>

let internal databaseDefaultsTable = "schemata"

let internal isDatabaseDefaultsTable (database: string) (table: string) =
    database.Equals("mysql", StringComparison.OrdinalIgnoreCase)
    && table.Equals(databaseDefaultsTable, StringComparison.OrdinalIgnoreCase)

let internal databaseDefaultsAccessError =
    3554, "Access to data dictionary table 'mysql.schemata' is rejected."

let private databaseDefaultsRowMatches (database: string) (row: Value[]) =
    match row.[0] with
    | VString name -> name.Equals(database, StringComparison.OrdinalIgnoreCase)
    | _ -> false

let internal databaseCollation (catalog: Catalog) database =
    catalog
    |> Map.tryFind "mysql"
    |> Option.bind (Map.tryFind databaseDefaultsTable)
    |> Option.bind (fun table ->
        table.RowsArray
        |> Seq.tryPick (fun row ->
            if databaseDefaultsRowMatches database row then
                row.[1] |> toText |> Option.bind Collation.tryFind
            else None))
    |> Option.defaultValue Collation.defaultCollation

let internal resolveDatabaseCollation (options: DatabaseCharacterOptions) =
    let charset = options.Charset |> Option.map Charset.canonicalName
    match options.Charset, charset |> Option.bind Charset.tryFind with
    | Some name, None -> Error(ExpressionError(1115, sprintf "Unknown character set: '%s'" name))
    | _ ->
        match options.Collation with
        | None ->
            charset |> Option.map (Collation.defaultNameForCharset >> Some >> Collation.findOrDefault)
            |> Option.defaultValue Collation.defaultCollation |> Ok
        | Some name ->
            match Collation.tryFind name with
            | None -> Error(ExpressionError(1273, sprintf "Unknown collation: '%s'" name))
            | Some collation ->
                match charset with
                | Some charset when not (Collation.belongsToCharset charset collation.Name) ->
                    Error(ExpressionError(1253, sprintf "COLLATION '%s' is not valid for CHARACTER SET '%s'" name charset))
                | _ -> Ok collation

/// One committed change to the catalog, for a physical WAL. Data changes carry
/// the actual `Value`s written, never SQL text — `INSERT ... VALUES (NOW(),
/// UUID())` replayed as SQL would produce different values the second time.
/// Current update and delete records also carry stable row identities; their
/// images verify that the identity still names the intended row after a
/// transaction rebase. DDL (`SchemaChanged`) is logged logically as the parsed
/// `Statement` instead.
/// `SchemaChangedAt` additionally retains clocks assigned by CREATE and
/// TRUNCATE.
/// `TransactionCommitted` keeps transaction and multi-table statement events
/// indivisible during recovery.
type RowUpdate =
    { RowId: RowId
      Before: Value[]
      After: Value[] }

type RowRemoval = { RowId: RowId; Row: Value[] }

[<StructuralEquality; StructuralComparison>]
type TransactionLockClaim =
    // Stripe instances are process-local; the logical target is what a
    // prepared XA branch can preserve and map back onto fresh stripes.
    | SharedRowLock of database: string * table: string * rowId: RowId
    | ExclusiveRowLock of database: string * table: string * rowId: RowId
    | ExclusiveKeyLock of database: string * table: string * key: string

type CommitEvent =
    | WithDdlAllowInvalidDates of enabled: bool * event: CommitEvent
    | WithFullTextWordLengths of lengths: StorageOptions.WordLengths * event: CommitEvent
    | WithNgramTokenSize of size: int * event: CommitEvent
    | WithStopwordFiltering of enabled: bool * event: CommitEvent
    | WithFullTextStopwordSettings of settings: FullText.StopwordSettings * event: CommitEvent
    | WithFullTextStopwords of database: string * table: string * policies: (string * FullText.StopwordPolicy) list * event: CommitEvent
    | RowsInserted of db: string * table: string * rows: Value[] list
    /// Retained for WAL records written before stable row identities were persisted.
    | RowsUpdated of db: string * table: string * changes: (Value[] * Value[]) list
    /// Retained for WAL records written before stable row identities were persisted.
    | RowsDeleted of db: string * table: string * rows: Value[] list
    | RowsUpdatedById of db: string * table: string * changes: RowUpdate list
    | RowsDeletedById of db: string * table: string * rows: RowRemoval list
    | AutoIncrementAdvanced of db: string * table: string * nextId: int64
    | TableStatisticsRefreshed of db: string * table: string * statistics: TableStatistics
    | FullTextPostingsFlushed of db: string * table: string
    | FullTextCacheSynced of db: string * table: string
    | SchemaChanged of db: string * Statement
    | SchemaChangedAt of db: string * statement: Statement * createTime: DateTime
    | TransactionCommitted of CommitEvent list
    | XaPrepared of xid: Xa.Xid * validateWholeSnapshot: bool * lockClaims: TransactionLockClaim list * events: CommitEvent list
    | XaCommitted of xid: Xa.Xid * events: CommitEvent list
    | XaRolledBack of xid: Xa.Xid

type DurableCommitSink =
    { DataDirectory: string
      Enqueue: CommitEvent list -> (unit -> unit)
      EnqueueCheckpoint: unit -> (unit -> unit)
      EnqueueShutdownCheckpoint: unit -> (unit -> unit) }

type DurableCommitSlot = { mutable Sink: DurableCommitSink option }

let defaultDatabase = "fsdb"

let internal stripIdentifierQuotes = SqlText.unquoteIdentifier

/// Resolves a parsed or text-probed object name without splitting quoted dots.
let splitQualified (defaultDb: string) (name: string) : string * string =
    SqlText.splitObjectName defaultDb name

type KeyLockActivity = { mutable Owners: int64 }

type TransactionRowWrites = Lazy<Dictionary<struct (string * string * int64 * RowId), Value[]>>

type RowLockStripe =
    { SyncRoot: obj
      mutable ExclusiveOwner: int64 option
      mutable ExclusiveRowWrites: TransactionRowWrites option
      SharedOwners: HashSet<int64>
      KeyActivity: KeyLockActivity option
      // Gap claims use the same release and wait machinery as row stripes.
      Gap: (string * (string -> bool)) option }

/// A catalog rebase staged until every generated-key and duplicate-row claim
/// succeeds, so a failed lock wait cannot mutate the transaction root.
type PreparedWriteRebase =
    { BaseCatalog: Catalog
      StatementCatalog: Catalog
      ApplyTransactionRoot: unit -> unit }

type DynamicWriteRebase =
    { mutable BaseCatalog: Catalog
      Prepare: Catalog -> Catalog -> Map<string * string, Table option> -> PreparedWriteRebase }

type TransactionLockContext =
    { Owner: int64
      HeldStripes: Collections.Generic.HashSet<RowLockStripe>
      LockClaims: Collections.Generic.HashSet<TransactionLockClaim>
      RowWrites: TransactionRowWrites
      mutable RollbackWork: int64
      // An enlisted writer still needs commit access after ROLLBACK TO.
      mutable HasPermanentWrite: bool
      mutable DeadlockVictim: bool
      mutable DynamicWriteRebase: DynamicWriteRebase option }

type LockWait =
    { Blockers: HashSet<int64>
      Context: TransactionLockContext
      SyncRoot: obj }

type LockWaitGraph =
    { SyncRoot: obj
      Edges: Dictionary<int64, LockWait> }

type AccountResourceUsage =
    { Gate: obj
      mutable WindowStartedUtc: DateTime
      mutable Questions: uint64
      mutable Updates: uint64
      mutable Connections: uint64
      mutable ActiveConnections: uint32 }

type PreparedXa =
    { BaseCatalog: Catalog
      Catalog: Catalog
      Events: CommitEvent list
      LockClaims: TransactionLockClaim list
      ValidateWholeSnapshot: bool
      TransactionLocks: TransactionLockContext option }

type AutoIncrementCounter =
    { SyncRoot: obj
      mutable NextValue: int64 }

let private rowLockStripeCount = 4096

let private createRowLockStripe () =
    { SyncRoot = obj ()
      ExclusiveOwner = None
      ExclusiveRowWrites = None
      SharedOwners = HashSet()
      KeyActivity = None
      Gap = None }

let private createKeyLockStripe syncRoot activity =
    { SyncRoot = syncRoot
      ExclusiveOwner = None
      ExclusiveRowWrites = None
      SharedOwners = HashSet()
      KeyActivity = Some activity
      Gap = None }

type KeyLockCache =
    { SyncRoot: obj
      Entries: ConcurrentDictionary<string, WeakReference<RowLockStripe>>
      Gaps: ResizeArray<WeakReference<RowLockStripe>>
      KeylessWrites: Lazy<RowLockStripe * RowLockStripe>
      Activity: KeyLockActivity
      mutable Insertions: int64 }

type ExecutionSettings =
    { SqlModeText: string
      SqlMode: SqlMode.Settings
      ConnectionCharset: string
      ConnectionCollation: Collation.Collation
      TimeZone: SqlTimeZone }

[<RequireQualifiedAccess>]
module ExecutionSettings =
    let defaults =
        { SqlModeText = SqlMode.defaultText
          SqlMode = SqlMode.defaultSettings
          ConnectionCharset = "utf8mb4"
          ConnectionCollation = Collation.defaultCollation
          TimeZone = SystemTimeZone }

    let forStoredObject timeZone sqlModeText connectionCharset collationName =
        { SqlModeText = sqlModeText
          SqlMode = SqlMode.settingsFor sqlModeText
          ConnectionCharset = connectionCharset
          ConnectionCollation = Collation.findOrDefault (Some collationName)
          TimeZone = timeZone }

type CatalogPublicationGate internal () =
    let sync = new ReaderWriterLockSlim()

    member internal _.Read(read) =
        sync.EnterReadLock()

        try
            read ()
        finally
            sync.ExitReadLock()

    member internal _.Publish(publish) =
        sync.EnterWriteLock()

        try
            publish ()
        finally
            sync.ExitWriteLock()

    member internal _.AcquireRead() =
        sync.EnterReadLock()

        { new IDisposable with
            member _.Dispose() = sync.ExitReadLock() }

    member internal _.WaitingWriters = sync.WaitingWriteCount

/// Accessed under the catalog publication gate. Private transaction catalogs
/// carry their own inactive state until their rows publish into the live store.
type FullTextCachePressure =
    internal
        { mutable Armed: bool
          mutable Requests: Map<string * string, string * obj> }

let private newFullTextCachePressure () = { Armed = false; Requests = Map.empty }

/// Shared catalog state plus session-local coercion and transaction settings.
/// Session clones share reference-typed synchronization fields but copy the
/// mutable SQL-mode, FK, and collation values.
type Store =
    { /// Each mutable cell is the lock and publication point for one database.
      Databases: ConcurrentDictionary<string, Database ref>
      mutable ForeignKeyChecks: bool
      /// Re-derived from session variables before each statement.
      mutable ExecutionSettings: ExecutionSettings
      mutable FullTextWordLengths: StorageOptions.WordLengths
      mutable FullTextCacheSize: int
      mutable FullTextTotalCacheSize: int
      FullTextCachePressure: FullTextCachePressure
      mutable NgramTokenSize: int
      /// False during recovery, which builds the key indexes once at the end,
      /// and for the WAL mirror, which only the snapshot writer reads. Both
      /// find rows by identity.
      MaintainsRowIndexes: bool
      mutable FullTextStopwordsEnabled: bool
      /// Resolved once if a statement builds full-text postings.
      mutable FullTextStopwordSettings: Lazy<FullText.StopwordSettings>
      /// Session-local names map to the permanent tables they hide, if any.
      TableShadows: Map<string * string, Table option>
      /// Lowercase names overlay real tables in the reserved fsdb schema.
      mutable VirtualTables: Map<string, Functions.VirtualTable>
      /// Synchronous ordered subscribers run after catalog publication.
      /// Handlers must not re-enter the store while `CommitLock` is held.
      OnCommit: ResizeArray<CommitEvent -> unit>
      /// Shared indirection lets durability attach after session clones exist.
      Durability: DurableCommitSlot
      /// Transaction snapshots buffer physical events until catalog merge.
      mutable PendingEvents: ResizeArray<CommitEvent> option
      /// Serializes catalog membership and serializable publication.
      Lock: obj
      /// Serializes CREATE, ALTER, and DROP of database definitions.
      DatabaseDdlLock: obj
      /// Whole-catalog readers share this gate with the brief immutable-root
      /// publication step. Statement work remains coordinated per database.
      CatalogPublication: CatalogPublicationGate
      /// DML shares this lock; schema changes take it exclusively so a
      /// foreign-key definition cannot appear between relationship lookup
      /// and publication.
      ReferentialSchemaLock: ReaderWriterLockSlim
      /// Orders durable enqueue and observer delivery without covering fsync.
      CommitLock: obj
      /// Indexed updates coordinate stable row identities before reading
      /// their current values. Each nested dictionary belongs to one table.
      /// Logical ownership may span transaction statements without depending
      /// on managed thread affinity.
      RowLocks: ConcurrentDictionary<string, ConcurrentDictionary<int, RowLockStripe>>
      /// Exact keys prevent unrelated unique values from sharing a lock.
      /// Weak entries let idle keys be reclaimed after their owners and waiters leave.
      KeyLocks: ConcurrentDictionary<string, KeyLockCache>
      /// Repeatable reads can keep deleted index records as gap boundaries.
      ConsistentReadViews: ConcurrentDictionary<int64, Catalog>
      /// Current table definitions whose rows cannot be opened by this statement's read view.
      UnavailableReadLayouts: Set<int64>
      HasUnavailableReadIndexes: bool
      /// Transaction snapshots share identity reservation state so concurrent
      /// inserts cannot assign the same value from an older table root.
      AutoIncrementCounters: ConcurrentDictionary<string, AutoIncrementCounter>
      /// Active row/key waits used for cycle detection.
      LockWaits: LockWaitGraph
      /// Ephemeral per-account counters are shared by every session and
      /// transaction snapshot, but deliberately reset on server restart.
      AccountResources: ConcurrentDictionary<string, AccountResourceUsage>
      /// Detached XA branches remain shared across session clones and are
      /// reconstructed from WAL during recovery.
      PreparedXas: ConcurrentDictionary<Xa.Xid, PreparedXa>
      /// MySQL keeps successfully loaded named zones until server restart.
      TimeZones: ConcurrentDictionary<string, SqlTimeZone>
      /// An addressable cell keeps lock-owner IDs process-wide across snapshots.
      RowLockSequence: StrongBox<int64>
      TransactionLocks: TransactionLockContext option }

    member internal this.NextLockOwnerId() =
        Interlocked.Increment(&this.RowLockSequence.Value)

    /// Materializes one coherent catalog root in O(database count), with row
    /// structures shared immutably. Hot single-database paths read
    /// `Databases` directly.
    member this.Catalog
        with get () : Catalog =
            this.CatalogPublication.Read(fun () ->
                this.Databases |> Seq.map (fun kv -> kv.Key, kv.Value.Value) |> Map.ofSeq
            )

        /// Whole-catalog replacement is safe only during startup, private
        /// transaction rollback, or isolated test setup.
        and set (catalog: Catalog) =
            this.CatalogPublication.Publish(fun () ->
                this.Databases.Clear()

                for KeyValue(dbName, db) in catalog do
                    this.Databases.[dbName] <- ref db
            )

let setCatalog (store: Store) (catalog: Catalog) : unit = store.Catalog <- catalog

let internal tryFullTextStopwordTable (store: Store) (source: string) =
    match source.Split('/') with
    | [| database; table |] when database <> "" && table <> "" ->
        store.Catalog
        |> Map.tryFind (database.ToLowerInvariant())
        |> Option.bind (Map.tryFind (table.ToLowerInvariant()))
        |> Option.filter (fun table ->
            match table.Columns with
            | { Name = "value"; Type = TVarchar _ } :: _ -> true
            | _ -> false)
    | _ -> None

let internal resolveFullTextStopwords store source : FullText.StopwordSettings =
    match source |> Option.bind (tryFullTextStopwordTable store) with
    | Some table ->
        let collation = table.Columns.Head.Collation |> Collation.findOrDefault
        let words = table.RowsArray.Indexed |> Seq.choose (fun (_, row) ->
            match row.[0] with VString word -> Some word | _ -> None)
        { Source = source; Policy = FullText.customStopwords collation words }
    | None -> { Source = None; Policy = FullText.StopwordPolicy.BuiltIn }

let private fullTextStopwordSettings (store: Store) =
    if store.FullTextStopwordsEnabled then store.FullTextStopwordSettings.Value
    else { Source = None; Policy = FullText.StopwordPolicy.Disabled }

let private publishCatalogRoots (store: Store) publication =
    store.CatalogPublication.Publish(fun () ->
        let pressure = store.FullTextCachePressure
        if not pressure.Armed then publication ()
        else
            let before = store.Databases |> Seq.map (fun entry -> entry.Key, entry.Value.Value) |> Map.ofSeq
            let result = publication ()
            let mutable cleared = false
            let mutable requests = pressure.Requests
            for KeyValue(dbName, previous) in before do
                let current =
                    match store.Databases.TryGetValue dbName with
                    | true, slot -> slot.Value
                    | false, _ -> Map.empty
                if not (obj.ReferenceEquals(previous, current)) then
                    for KeyValue(name, old) in previous do
                        if not old.FullTextIndexes.IsEmpty then
                            match Map.tryFind name current with
                            | None -> cleared <- true
                            | Some table when not (obj.ReferenceEquals(old.FullTextIndexes, table.FullTextIndexes)) ->
                                for KeyValue(indexName, previousIndex) in old.FullTextIndexes do
                                    match Map.tryFind indexName table.FullTextIndexes with
                                    | Some index when FullText.sameCacheCycle previousIndex index ->
                                        if FullText.addedCachedDocuments previousIndex index then
                                            requests <- Map.add (dbName, name) (indexName, FullText.cacheCycle index) requests
                                    | _ -> cleared <- true
                            | Some _ -> ()
            // Sync or DDL can discard a cache and release the server-wide pressure flag.
            if cleared then pressure.Armed <- false
            else Threading.Volatile.Write(&pressure.Requests, requests)
            result)

let private withIndexExpressionDiagnostics (store: Store) operation =
    let behavior =
        if store.ExecutionSettings.SqlMode.Strict && not permissiveIndexExpressions.Value then
            IndexExpressionDiagnostics.Fail
        else
            IndexExpressionDiagnostics.Warn

    DynamicScope.withValue indexExpressionDiagnostics behavior (fun () ->
        DynamicScope.withValue
            reportedIndexExpressions
            (Some(Dictionary<Value[], HashSet<string>>(HashIdentity.Reference)))
            operation)

let private withoutIndexExpressionDiagnostics operation =
    DynamicScope.withValue indexExpressionDiagnostics IndexExpressionDiagnostics.Silent operation

// The mysql bootstrap requires reindexTable, so create is defined below it.

let private hasCommitConsumer (store: Store) =
    store.Durability.Sink.IsSome || store.OnCommit.Count > 0

let private collectsCommitEvents (store: Store) =
    store.PendingEvents.IsSome || hasCommitConsumer store

let internal requiresImmediateAutoIncrementPublication (store: Store) =
    hasCommitConsumer store

/// Table names are keyed case-insensitively by their lowercased form.
/// WAL replay uses the same key when it looks tables up directly in Catalog.
let normalizeTableName (name: string) = name.ToLowerInvariant()

let internal isTemporaryTable (store: Store) (database: string) table =
    not store.TableShadows.IsEmpty
    && store.TableShadows.ContainsKey(database.ToLowerInvariant(), normalizeTableName table)

let internal registerTransactionWrite (store: Store) database table =
    match store.TransactionLocks with
    | Some context when not context.HasPermanentWrite && not (isTemporaryTable store database table) ->
        context.HasPermanentWrite <- true
    | _ -> ()

let private recordRowWork store database table count =
    if count > 0 then registerTransactionWrite store database table
    int64 count

let rec private recordEventWork store = function
    | WithDdlAllowInvalidDates(_, event)
    | WithFullTextWordLengths(_, event)
    | WithNgramTokenSize(_, event)
    | WithStopwordFiltering(_, event)
    | WithFullTextStopwordSettings(_, event)
    | WithFullTextStopwords(_, _, _, event) -> recordEventWork store event
    | RowsInserted(database, table, rows)
    | RowsDeleted(database, table, rows) -> recordRowWork store database table rows.Length
    | RowsDeletedById(database, table, rows) -> recordRowWork store database table rows.Length
    | RowsUpdated(database, table, changes) -> recordRowWork store database table changes.Length
    | RowsUpdatedById(database, table, changes) -> recordRowWork store database table changes.Length
    | TransactionCommitted events
    | XaPrepared(_, _, _, events)
    | XaCommitted(_, events) -> events |> List.sumBy (recordEventWork store)
    | AutoIncrementAdvanced _
    | TableStatisticsRefreshed _
    | FullTextPostingsFlushed _
    | FullTextCacheSynced _
    | SchemaChanged _
    | SchemaChangedAt _
    | XaRolledBack _ -> 0L

let private recordTransactionWork (store: Store) events =
    match store.TransactionLocks with
    | Some context ->
        let work = events |> List.sumBy (recordEventWork store)

        if work <> 0L then
            Threading.Interlocked.Add(&context.RollbackWork, work) |> ignore
    | None -> ()

// The waiting cursor can still inspect the writer's last row image after the
// stripe is released. Full rollback leaves that image in place for the waiter.
let private recordTransactionRowWrites (store: Store) events =
    store.TransactionLocks |> Option.iter (fun context ->
        for event in events do
            match event with
            | RowsUpdatedById(database, name, changes) ->
                match store.Databases.TryGetValue database with
                | true, tables ->
                    let name = name.ToLowerInvariant()
                    match Map.tryFind name tables.Value with
                    | Some table when table.SecondaryOrder |> Map.exists (fun name _ -> name <> "PRIMARY") ->
                        let database = database.ToLowerInvariant()
                        let writes = context.RowWrites.Value
                        lock writes (fun () ->
                            for change in changes do
                                writes.[struct (database, name, table.SchemaRevision, change.RowId)] <- change.After)
                    | _ -> ()
                | _ -> ()
            | _ -> ())

let private preparePublishedEvents (store: Store) (durableEvents: CommitEvent list) (observerEvents: CommitEvent list) =
    let durableAction =
        lock store.CommitLock (fun () ->
            let action =
                store.Durability.Sink
                |> Option.map (fun sink -> sink.Enqueue durableEvents)
                |> Option.defaultValue ignore

            for event in observerEvents do
                for observer in store.OnCommit do
                    try
                        observer event
                    with error ->
                        try
                            Log.diagnostic "Commit observer failed: %s" (error.ToString())
                        with _ ->
                            ()

            action)

    durableAction

let rec private observerEvent = function
    | WithDdlAllowInvalidDates(_, event)
    | WithFullTextWordLengths(_, event)
    | WithNgramTokenSize(_, event)
    | WithStopwordFiltering(_, event)
    | WithFullTextStopwordSettings(_, event)
    | WithFullTextStopwords(_, _, _, event) -> observerEvent event
    | RowsUpdatedById(db, table, changes) ->
        RowsUpdated(db, table, changes |> List.map (fun change -> change.Before, change.After))
    | RowsDeletedById(db, table, rows) -> RowsDeleted(db, table, rows |> List.map _.Row)
    | TransactionCommitted events -> TransactionCommitted(List.map observerEvent events)
    | XaPrepared(xid, validateWholeSnapshot, lockClaims, events) ->
        XaPrepared(xid, validateWholeSnapshot, lockClaims, List.map observerEvent events)
    | XaCommitted(xid, events) -> XaCommitted(xid, List.map observerEvent events)
    | event -> event

let private captureFullTextWordLengths lengths event captured =
    match event with
    | RowsInserted _ | RowsUpdated _ | RowsDeleted _
    | RowsUpdatedById _ | RowsDeletedById _
    | SchemaChanged _ | SchemaChangedAt _ when lengths <> StorageOptions.defaultWordLengths ->
        WithFullTextWordLengths(lengths, captured)
    | _ -> captured

let private captureNgramTokenSize size event =
    match event with
    | RowsInserted _ | RowsUpdated _ | RowsDeleted _
    | RowsUpdatedById _ | RowsDeletedById _
    | SchemaChanged _ | SchemaChangedAt _ when size <> FullText.ngramTokenSize ->
        WithNgramTokenSize(size, event)
    | _ -> event

let private captureFullTextStopwords (store: Store) event captured =
    match event with
    | RowsInserted(database, table, _)
    | RowsUpdated(database, table, _)
    | RowsUpdatedById(database, table, _)
    | SchemaChanged(database, AlterTable(table, _))
    | SchemaChangedAt(database, AlterTable(table, _), _) ->
        let policies =
            store.Catalog
            |> Map.tryFind database
            |> Option.bind (Map.tryFind (table.ToLowerInvariant()))
            |> Option.map _.FullTextIndexes
            |> Option.defaultValue Map.empty
            |> Map.toList
            |> List.map (fun (name, index) ->
                let policy =
                    match event with
                    | SchemaChanged _ | SchemaChangedAt _ -> FullText.constructionStopwords index
                    | _ -> (FullText.storedRules index).Stopwords
                name, policy)
        if policies.IsEmpty then captured
        else WithFullTextStopwords(database, table, policies, captured)
    | _ -> captured

let private prepareEvents (store: Store) (events: CommitEvent list) : unit -> unit =
    recordTransactionRowWrites store events
    let events =
        events |> List.map (fun event ->
            let captured =
                captureNgramTokenSize store.NgramTokenSize event
                |> captureFullTextWordLengths store.FullTextWordLengths event
                |> captureFullTextStopwords store event
            let captured =
                match event with
                | SchemaChanged _ | SchemaChangedAt _ when not store.FullTextStopwordsEnabled ->
                    WithStopwordFiltering(false, captured)
                | SchemaChanged _ | SchemaChangedAt _ ->
                    let settings = fullTextStopwordSettings store
                    if settings.Source.IsSome then WithFullTextStopwordSettings(settings, captured) else captured
                | _ -> captured
            match event with
            // Replay re-coerces DDL defaults and ALTER rows; the committed
            // result depends on whether invalid calendar dates were allowed.
            | SchemaChanged _ | SchemaChangedAt _ ->
                WithDdlAllowInvalidDates(store.ExecutionSettings.SqlMode.AllowInvalidDates, captured)
            | _ -> captured)
    recordTransactionWork store events

    match events, store.PendingEvents with
    | [], _ -> ignore
    | events, Some buffer ->
        buffer.AddRange events
        ignore
    | events, None when hasCommitConsumer store ->
        let durableEvents =
            match events with
            | [ event ] -> [ event ]
            | events -> [ TransactionCommitted events ]

        preparePublishedEvents store durableEvents (List.map observerEvent events)
    | _ -> ignore

let private prepareResultEvents (store: Store) (eventsOf: 'a -> CommitEvent list) (result: 'a) : unit -> unit =
    if collectsCommitEvents store || store.TransactionLocks.IsSome then
        prepareEvents store (eventsOf result)
    else
        ignore

/// Buffers private transaction events or publishes live ones in durable order.
let private emit (store: Store) (event: CommitEvent option) : unit =
    event |> Option.toList |> prepareEvents store |> fun acknowledge -> acknowledge ()

/// Creates a structurally shared private catalog with independent publication
/// cells. Event buffering is omitted when no outer subscriber needs it.
let private transactionSnapshotFromCatalog (store: Store) (catalog: Catalog) : Store =
    let databases = ConcurrentDictionary<string, Database ref>()

    for KeyValue(dbName, database) in catalog do
        databases.[dbName] <- ref database

    { Databases = databases
      ForeignKeyChecks = store.ForeignKeyChecks
      FullTextWordLengths = store.FullTextWordLengths
      FullTextCacheSize = store.FullTextCacheSize
      FullTextTotalCacheSize = store.FullTextTotalCacheSize
      FullTextCachePressure = newFullTextCachePressure ()
      NgramTokenSize = store.NgramTokenSize
      MaintainsRowIndexes = store.MaintainsRowIndexes
      FullTextStopwordsEnabled = store.FullTextStopwordsEnabled
      FullTextStopwordSettings = store.FullTextStopwordSettings
      ExecutionSettings =
        let settings = store.ExecutionSettings
        // Keep the text and effective mode in sync so QueryHandler can
        // restore a session's non-strict mode before executing a statement.
        if settings.SqlMode.Strict then settings
        else
            { settings with
                SqlModeText = SqlMode.withMode "STRICT_TRANS_TABLES" true settings.SqlModeText
                SqlMode = { settings.SqlMode with Strict = true } }
      TableShadows = store.TableShadows
      VirtualTables = store.VirtualTables
      OnCommit = ResizeArray()
      Durability = store.Durability
      // Nested statement snapshots inherit the outer transaction's buffering.
      PendingEvents = if collectsCommitEvents store then Some(ResizeArray()) else None
      Lock = obj ()
      DatabaseDdlLock = store.DatabaseDdlLock
      CatalogPublication = CatalogPublicationGate()
      ReferentialSchemaLock = store.ReferentialSchemaLock
      CommitLock = store.CommitLock
      RowLocks = store.RowLocks
      KeyLocks = store.KeyLocks
      ConsistentReadViews = store.ConsistentReadViews
      UnavailableReadLayouts = store.UnavailableReadLayouts
      HasUnavailableReadIndexes = store.HasUnavailableReadIndexes
      AutoIncrementCounters = store.AutoIncrementCounters
      AccountResources = store.AccountResources
      PreparedXas = store.PreparedXas
      TimeZones = store.TimeZones
      RowLockSequence = store.RowLockSequence
      LockWaits = store.LockWaits
      TransactionLocks = store.TransactionLocks }

let beginTransactionSnapshot (store: Store) : Store =
    transactionSnapshotFromCatalog store store.Catalog

let beginTransactionSnapshotFromCatalog (store: Store) (catalog: Catalog) : Store =
    transactionSnapshotFromCatalog store catalog

let beginTransactionSnapshotWithBase (store: Store) : Catalog * Store =
    let catalog = store.Catalog
    catalog, transactionSnapshotFromCatalog store catalog

let private createTransactionLockContext owner =
    { Owner = owner
      HeldStripes = Collections.Generic.HashSet<RowLockStripe>(HashIdentity.Reference)
      LockClaims = Collections.Generic.HashSet<TransactionLockClaim>()
      RowWrites = lazy (Dictionary())
      RollbackWork = 0L
      HasPermanentWrite = false
      DeadlockVictim = false
      DynamicWriteRebase = None }

let beginTransactionContext (store: Store) : Store =
    { store with
        OnCommit = ResizeArray()
        PendingEvents = if collectsCommitEvents store then Some(ResizeArray()) else None
        Lock = obj ()
        TransactionLocks = Some(createTransactionLockContext (store.NextLockOwnerId())) }

let beginTransactionWithBase (store: Store) : Catalog * Store =
    let catalog, snapshot = beginTransactionSnapshotWithBase store
    let owner = store.NextLockOwnerId()

    catalog,
    { snapshot with
        TransactionLocks = Some(createTransactionLockContext owner) }

let carryTransactionLocks (source: Store) (snapshot: Store) : Store =
    { snapshot with TransactionLocks = source.TransactionLocks }

let appendPendingEvents (target: Store) (source: Store) =
    match target.PendingEvents, source.PendingEvents with
    | Some targetEvents, Some sourceEvents -> targetEvents.AddRange sourceEvents
    | _ -> ()

let adoptTransactionSnapshot (target: Store) (source: Store) =
    let catalog = source.Catalog
    publishCatalogRoots target (fun () ->
        for database in target.Databases.Keys do
            if not (Map.containsKey database catalog) then
                target.Databases.TryRemove database |> ignore

        // A trigger can adopt its writes while its caller still holds a database cell.
        for KeyValue(database, root) in catalog do
            match target.Databases.TryGetValue database with
            | true, slot -> slot.Value <- root
            | false, _ -> target.Databases.[database] <- ref root)
    appendPendingEvents target source

let transactionRollbackWork (store: Store) =
    store.TransactionLocks
    |> Option.map (fun context -> Threading.Interlocked.Read(&context.RollbackWork))
    |> Option.defaultValue 0L

let transactionId (store: Store) =
    store.TransactionLocks |> Option.map (fun context -> uint64 context.Owner)

let transactionLockStructCount (store: Store) =
    store.TransactionLocks
    |> Option.map (fun context -> lock context.HeldStripes (fun () -> uint64 context.HeldStripes.Count))
    |> Option.defaultValue 0UL

let transactionLockClaimCount (store: Store) =
    store.TransactionLocks
    |> Option.map (fun context -> lock context.LockClaims (fun () -> uint64 context.LockClaims.Count))
    |> Option.defaultValue 0UL

let restoreTransactionRollbackWork (store: Store) work =
    store.TransactionLocks
    |> Option.iter (fun context -> Threading.Interlocked.Exchange(&context.RollbackWork, work) |> ignore)

let beginDynamicWriteRebase
    (store: Store)
    (baseCatalog: Catalog)
    (prepare: Catalog -> Catalog -> Map<string * string, Table option> -> PreparedWriteRebase)
    =
    store.TransactionLocks
    |> Option.iter (fun context ->
        context.DynamicWriteRebase <-
            Some
                { BaseCatalog = baseCatalog
                  Prepare = prepare })

let finishDynamicWriteRebase (store: Store) =
    store.TransactionLocks
    |> Option.bind (fun context ->
        let baseCatalog = context.DynamicWriteRebase |> Option.map _.BaseCatalog
        context.DynamicWriteRebase <- None
        baseCatalog)

let dynamicWriteRebaseActive (store: Store) =
    store.TransactionLocks
    |> Option.exists (fun context -> context.DynamicWriteRebase.IsSome)

let private prepareDynamicWriteRebase (store: Store) =
    store.TransactionLocks
    |> Option.bind _.DynamicWriteRebase
    |> Option.bind (fun rebase ->
        let statement = store.Catalog
        let prepared = rebase.Prepare rebase.BaseCatalog statement store.TableShadows
        // The unchanged case returns both input roots. There is no catalog to reopen.
        if obj.ReferenceEquals(prepared.BaseCatalog, rebase.BaseCatalog)
           && obj.ReferenceEquals(prepared.StatementCatalog, statement) then None
        else Some(rebase, prepared))

let private applyDynamicWriteRebase
    (store: Store)
    (rebase: DynamicWriteRebase)
    (prepared: PreparedWriteRebase)
    =
    prepared.ApplyTransactionRoot ()
    store.Catalog <- prepared.StatementCatalog
    rebase.BaseCatalog <- prepared.BaseCatalog

let private releaseLockStripes (context: TransactionLockContext) (stripes: seq<RowLockStripe>) =
    for stripe in stripes do
        lock stripe.SyncRoot (fun () ->
            let releasedExclusive = stripe.ExclusiveOwner = Some context.Owner
            let releasedShared = stripe.SharedOwners.Remove context.Owner

            if releasedExclusive then
                stripe.ExclusiveOwner <- None
                stripe.ExclusiveRowWrites <- None
                stripe.KeyActivity
                |> Option.iter (fun activity -> Threading.Interlocked.Decrement(&activity.Owners) |> ignore)

            if releasedExclusive || releasedShared then
                lock context.HeldStripes (fun () -> context.HeldStripes.Remove stripe |> ignore)
                Threading.Monitor.PulseAll stripe.SyncRoot)

let private releaseAllLockStripes (context: TransactionLockContext) =
    let stripes = lock context.HeldStripes (fun () -> context.HeldStripes |> Seq.toArray)
    releaseLockStripes context stripes

let releaseTransactionLocks (store: Store) : unit =
    match store.TransactionLocks with
    | None -> ()
    | Some context ->
        store.ConsistentReadViews.TryRemove context.Owner |> ignore
        releaseAllLockStripes context

let private recordReadView (snapshot: Store) catalog =
    snapshot.TransactionLocks
    |> Option.iter (fun context ->
        if not (snapshot.ConsistentReadViews.ContainsKey context.Owner) then
            snapshot.ConsistentReadViews.TryAdd(context.Owner, catalog ()) |> ignore)

let internal recordConsistentReadView (live: Store) snapshot =
    recordReadView snapshot (fun () -> live.Catalog)

let internal pinConsistentReadView snapshot catalog =
    recordReadView snapshot (fun () -> catalog)

let private tryConsistentReadView (store: Store) =
    store.TransactionLocks
    |> Option.bind (fun context ->
        match store.ConsistentReadViews.TryGetValue context.Owner with
        | true, catalog -> Some catalog
        | false, _ -> None)

let internal hasConsistentReadView store =
    (tryConsistentReadView store).IsSome

let internal transactionGapLocks (store: Store) =
    match store.TransactionLocks with
    | None -> []
    | Some context ->
        lock context.HeldStripes (fun () ->
            context.HeldStripes |> Seq.filter (fun stripe -> stripe.Gap.IsSome) |> List.ofSeq)

let private writeGapPrefix = "write:"

let private releaseLaterGapLocks (store: Store) (retained: RowLockStripe list) =
    store.TransactionLocks |> Option.iter (fun context ->
        transactionGapLocks store
        // Reopening a read cursor can discard its probes but must keep write gaps.
        |> List.filter (fun stripe ->
            stripe.Gap |> Option.forall (fun (name, _) -> not (name.StartsWith(writeGapPrefix, StringComparison.Ordinal))))
        |> List.filter (fun stripe -> not (retained |> List.exists (fun saved -> obj.ReferenceEquals(saved, stripe))))
        |> releaseLockStripes context)

let withTransactionLockCheckpoint (store: Store) (body: unit -> 'a) : 'a =
    match store.TransactionLocks with
    | None -> body ()
    | Some context ->
        let rollbackWork = Threading.Interlocked.Read(&context.RollbackWork)
        let hadPermanentWrite = context.HasPermanentWrite
        let held = lock context.HeldStripes (fun () -> context.HeldStripes |> Seq.toArray)
        let lockClaims = lock context.LockClaims (fun () -> context.LockClaims |> Set.ofSeq)
        let modes = Dictionary<RowLockStripe, bool * bool>(HashIdentity.Reference)

        for stripe in held do
            lock stripe.SyncRoot (fun () ->
                modes.Add(
                    stripe,
                    (stripe.ExclusiveOwner = Some context.Owner, stripe.SharedOwners.Contains context.Owner)
                ))

        try
            body ()
        with _ ->
            Threading.Interlocked.Exchange(&context.RollbackWork, rollbackWork) |> ignore
            context.HasPermanentWrite <- hadPermanentWrite
            lock context.LockClaims (fun () ->
                context.LockClaims.RemoveWhere(fun claim -> not (Set.contains claim lockClaims))
                |> ignore)
            let current =
                lock context.HeldStripes (fun () ->
                    context.HeldStripes
                    |> Seq.toArray)

            current
            |> Array.filter (modes.ContainsKey >> not)
            |> releaseLockStripes context

            for stripe in held do
                let hadExclusive, hadShared = modes.[stripe]

                lock stripe.SyncRoot (fun () ->
                    let releasedExclusive =
                        not hadExclusive && stripe.ExclusiveOwner = Some context.Owner

                    let releasedShared =
                        not hadShared && stripe.SharedOwners.Remove context.Owner

                    if releasedExclusive then
                        stripe.ExclusiveOwner <- None
                        stripe.ExclusiveRowWrites <- None
                        stripe.KeyActivity
                        |> Option.iter (fun activity -> Threading.Interlocked.Decrement(&activity.Owners) |> ignore)

                    if releasedExclusive || releasedShared then
                        Threading.Monitor.PulseAll stripe.SyncRoot)

            reraise ()

let private transactionEvents (snapshot: Store) =
    snapshot.PendingEvents
    |> Option.map List.ofSeq
    |> Option.defaultValue []

/// `flat` publishes the private root's events as the statement's own events
/// instead of one `TransactionCommitted` group: an autocommit statement runs on
/// a private root, but subscribers see the shape a direct statement produced.
let private prepareTransactionEventsWith (flat: bool) (store: Store) (snapshot: Store) : unit -> unit =
    match transactionEvents snapshot with
    | events when not events.IsEmpty ->
        match store.PendingEvents with
        | Some targetBuffer ->
            targetBuffer.AddRange events
            ignore
        | None when flat -> prepareEvents store events
        | None -> prepareEvents store [ TransactionCommitted events ]
    | _ -> ignore

let private prepareTransactionEvents (store: Store) (snapshot: Store) : unit -> unit =
    prepareTransactionEventsWith false store snapshot

let private prepareXaCommitEvents (xid: Xa.Xid) (store: Store) (snapshot: Store) : unit -> unit =
    let events = transactionEvents snapshot

    match store.PendingEvents with
    | Some targetBuffer ->
        targetBuffer.Add(XaCommitted(xid, events))
        ignore
    | None ->
        let committed = XaCommitted(xid, events)
        preparePublishedEvents store [ committed ] [ observerEvent committed ]

let private persistXaControl (store: Store) (event: CommitEvent) : unit =
    preparePublishedEvents store [ event ] [] |> fun acknowledge -> acknowledge ()

let setForeignKeyChecks (store: Store) (enabled: bool) : unit =
    lock store.Lock (fun () -> store.ForeignKeyChecks <- enabled)

let setConnectionCharset (store: Store) (charset: string) : unit =
    store.ExecutionSettings <-
        { store.ExecutionSettings with
            ConnectionCharset = charset }

let setConnectionCollation (store: Store) (collation: Collation.Collation) : unit =
    store.ExecutionSettings <-
        { store.ExecutionSettings with
            ConnectionCollation = collation }

let setTimeZone (store: Store) (timeZone: SqlTimeZone) : unit =
    store.ExecutionSettings <-
        { store.ExecutionSettings with
            TimeZone = timeZone }

let executionSettings (store: Store) : ExecutionSettings = store.ExecutionSettings

let setExecutionSettings (store: Store) (settings: ExecutionSettings) : unit =
    store.ExecutionSettings <- settings

let withExecutionSettings (store: Store) (settings: ExecutionSettings) (body: unit -> 'result) : 'result =
    let previous = store.ExecutionSettings
    store.ExecutionSettings <- settings

    try
        withTimeTruncateFractional settings.SqlMode.TimeTruncateFractional body
    finally
        store.ExecutionSettings <- previous

let private updateSqlMode (store: Store) (name: string) (active: bool) (update: SqlMode.Settings -> SqlMode.Settings) : unit =
    lock store.Lock (fun () ->
        let settings = store.ExecutionSettings

        store.ExecutionSettings <-
            { settings with
                SqlMode = update settings.SqlMode
                SqlModeText = SqlMode.withMode name active settings.SqlModeText })

let setSqlMode (store: Store) (value: string) : unit =
    lock store.Lock (fun () ->
        let settings = store.ExecutionSettings
        if not (String.Equals(settings.SqlModeText, value, StringComparison.Ordinal)) then
            store.ExecutionSettings <-
                { settings with
                    SqlMode = SqlMode.settingsFor value
                    SqlModeText = value })

let setStrictMode (store: Store) (strict: bool) : unit =
    updateSqlMode store "STRICT_TRANS_TABLES" strict (fun mode -> { mode with Strict = strict })

let setZeroDateModes (store: Store) (noZeroDate: bool) (noZeroInDate: bool) : unit =
    lock store.Lock (fun () ->
        let settings = store.ExecutionSettings

        store.ExecutionSettings <-
            { settings with
                SqlMode =
                    { settings.SqlMode with
                        NoZeroDate = noZeroDate
                        NoZeroInDate = noZeroInDate }
                SqlModeText =
                    settings.SqlModeText
                    |> SqlMode.withMode "NO_ZERO_DATE" noZeroDate
                    |> SqlMode.withMode "NO_ZERO_IN_DATE" noZeroInDate })

let setOnlyFullGroupBy (store: Store) (enabled: bool) : unit =
    updateSqlMode store "ONLY_FULL_GROUP_BY" enabled (fun mode -> { mode with OnlyFullGroupBy = enabled })

let private lockNamespaceKey (databaseName: string) (tableName: string) =
    databaseName.ToLowerInvariant() + "\u0000" + normalizeTableName tableName

let private invalidateAutoIncrementCounter (store: Store) databaseName tableName =
    store.AutoIncrementCounters.TryRemove(lockNamespaceKey databaseName tableName) |> ignore

let private invalidateDatabaseAutoIncrementCounters (store: Store) (databaseName: string) =
    let prefix = databaseName.ToLowerInvariant() + "\u0000"

    store.AutoIncrementCounters.Keys
    |> Seq.filter (_.StartsWith(prefix, StringComparison.Ordinal))
    |> Seq.iter (fun key -> store.AutoIncrementCounters.TryRemove key |> ignore)

let private catalogHasQualifiedForeignKeys (catalog: Catalog) =
    catalog
    |> Seq.exists (fun (KeyValue(_, database)) ->
        database
        |> Seq.exists (fun (KeyValue(_, table)) ->
            table.ForeignKeys |> List.exists (fun foreignKey -> foreignKey.RefDatabase.IsSome)))

/// A qualified foreign key only affects its child and parent databases. Other
/// databases may still publish through their own slots while that pair changes.
let private catalogHasQualifiedForeignKeysAffecting (catalog: Catalog) (databases: Set<string>) =
    catalog
    |> Seq.exists (fun (KeyValue(childDatabase, tables)) ->
        tables
        |> Seq.exists (fun (KeyValue(_, table)) ->
            table.ForeignKeys
            |> List.exists (fun foreignKey ->
                match foreignKey.RefDatabase with
                | Some parentDatabase ->
                    Set.contains (childDatabase.ToLowerInvariant()) databases
                    || Set.contains (parentDatabase.ToLowerInvariant()) databases
                | _ -> false)))

type private ReferentialAccess =
    | SharedAccess
    | ExclusiveAccess

let private withReferentialSchemaLock access (store: Store) body =
    match access with
    | SharedAccess -> store.ReferentialSchemaLock.EnterReadLock()
    | ExclusiveAccess -> store.ReferentialSchemaLock.EnterWriteLock()

    try
        body ()
    finally
        match access with
        | SharedAccess -> store.ReferentialSchemaLock.ExitReadLock()
        | ExclusiveAccess -> store.ReferentialSchemaLock.ExitWriteLock()

let private databaseSlots (store: Store) =
    store.Databases
    |> Seq.map (fun entry -> entry.Key, entry.Value)
    |> Seq.sortBy fst
    |> List.ofSeq

let internal withDatabaseDdlLock (store: Store) action =
    lock store.DatabaseDdlLock action

let rec private withLockedDatabaseSlots slots body =
    match slots with
    | [] -> body ()
    | (_, slot) :: tail -> lock slot (fun () -> withLockedDatabaseSlots tail body)

/// `CREATE DATABASE name` errors 1007 when the name exists. The store lock
/// coordinates catalog membership with SERIALIZABLE snapshot validation;
/// row writes remain sharded by database.
let createDatabase (store: Store) (dbName: string) : Result<unit, StorageError> =
    let slot = ref Map.empty

    let published =
        withReferentialSchemaLock ExclusiveAccess store (fun () ->
            lock store.Lock (fun () ->
                lock slot (fun () ->
                    if publishCatalogRoots store (fun () -> store.Databases.TryAdd(dbName, slot)) then
                        invalidateDatabaseAutoIncrementCounters store dbName
                        Ok(prepareEvents store [ SchemaChanged(dbName, CreateDatabase(dbName, false, DatabaseCharacterOptions.Empty, [])) ])
                    else
                        Error(DatabaseExists dbName))))

    published |> Result.map (fun acknowledge -> acknowledge ())

/// `DROP DATABASE name` uses the same catalog-membership lock as creation.
let dropDatabase (store: Store) (dbName: string) : Result<unit, StorageError> =
    if dbName.ToLowerInvariant() = "mysql" then
        Error(SystemSchemaAccess "mysql")
    else
        let published =
            withReferentialSchemaLock ExclusiveAccess store (fun () ->
                lock store.Lock (fun () ->
                    let slots = databaseSlots store

                    withLockedDatabaseSlots slots (fun () ->
                        match store.Databases.TryGetValue dbName with
                        | false, _ -> Error(NoSuchDatabase dbName)
                        | true, _ ->
                            let incomingReference =
                                slots
                                |> List.tryPick (fun (childDatabase, slot) ->
                                    if String.Equals(childDatabase, dbName, StringComparison.OrdinalIgnoreCase) then
                                        None
                                    else
                                        slot.Value
                                        |> Seq.tryPick (fun (KeyValue(_, childTable)) ->
                                            childTable.ForeignKeys
                                            |> List.tryPick (fun foreignKey ->
                                                foreignKey.RefDatabase
                                                |> Option.filter (fun parentDatabase ->
                                                    String.Equals(parentDatabase, dbName, StringComparison.OrdinalIgnoreCase))
                                                |> Option.map (fun _ -> childTable, foreignKey))))

                            match incomingReference with
                            | Some(childTable, foreignKey) when store.ForeignKeyChecks ->
                                Error(
                                    ExpressionError(
                                        3730,
                                        sprintf
                                            "Cannot drop table '%s' referenced by a foreign key constraint '%s' on table '%s'."
                                            foreignKey.RefTable
                                            foreignKey.Name
                                            childTable.OriginalName
                                    )
                                )
                            | _ ->
                                match publishCatalogRoots store (fun () -> store.Databases.TryRemove dbName) with
                                | true, _ ->
                                    invalidateDatabaseAutoIncrementCounters store dbName
                                    Ok(prepareEvents store [ SchemaChanged(dbName, DropDatabase(dbName, false)) ])
                                | false, _ -> Error(NoSuchDatabase dbName))))

        published |> Result.map (fun acknowledge -> acknowledge ())

let private overlayChangedTables (original: Database) (updated: Database) (current: Database) =
    if obj.ReferenceEquals(original, current) then
        updated
    else
        // A trigger can re-enter the slot and publish changes to other tables.
        let keys = Set.union (original |> Map.keys |> Set.ofSeq) (updated |> Map.keys |> Set.ofSeq)
        (current, keys)
        ||> Set.fold (fun published key ->
            match Map.tryFind key original, Map.tryFind key updated with
            | Some before, Some after when obj.ReferenceEquals(before, after) -> published
            | _, Some after -> Map.add key after published
            | None, None -> published
            | Some _, None -> Map.remove key published)

/// Applies `f` to `dbName`'s current table map and swaps the result into
/// that database's own `Database ref` cell, under that cell's own lock (see
/// below). A completely
/// disjoint slot per database (see `Store.Databases`'s doc) means a write to
/// database A never even touches, let alone blocks on, database B's slot —
/// cross-database writes can't contend by construction.
let private withDatabasePublishing
    (store: Store)
    (dbName: string)
    (eventsOf: 'a -> CommitEvent list)
    (f: Database -> Result<Database * 'a, StorageError>)
    : Result<'a, StorageError> =
    match store.Databases.TryGetValue dbName with
    | false, _ -> Error(NoSuchDatabase dbName)
    | true, slot ->
        // The database cell is also its mutation lock. Different databases
        // use different cells, while writers within one database publish
        // their immutable replacement maps atomically.
        let published =
            lock slot (fun () ->
                let attached =
                    match store.Databases.TryGetValue dbName with
                    | true, current -> obj.ReferenceEquals(current, slot)
                    | false, _ -> false

                if not attached then
                    Error(NoSuchDatabase dbName)
                else
                    let original = slot.Value

                    match captureIndexExpressionError (fun () -> withIndexExpressionDiagnostics store (fun () -> f original)) with
                    | Error e -> Error e
                    | Ok(db', result) ->
                        let current = slot.Value

                        publishCatalogRoots store (fun () ->
                            slot.Value <- overlayChangedTables original db' current)

                        Ok(result, prepareResultEvents store eventsOf result))

        match published with
        | Error error -> Error error
        | Ok(result, acknowledge) ->
            acknowledge ()
            Ok result

let private withDatabase store dbName f =
    withDatabasePublishing store dbName (fun _ -> []) f

let private tryCatalogDatabaseEntry (databaseName: string) (catalog: Catalog) =
    catalog
    |> Map.tryFind databaseName
    |> Option.map (fun database -> databaseName, database)
    |> Option.orElseWith (fun () ->
        catalog
        |> Map.toSeq
        |> Seq.tryFind (fun (name, _) -> String.Equals(name, databaseName, StringComparison.OrdinalIgnoreCase)))

let private tryCatalogDatabase databaseName catalog =
    tryCatalogDatabaseEntry databaseName catalog |> Option.map snd

let private catalogDatabaseName databaseName catalog =
    tryCatalogDatabaseEntry databaseName catalog
    |> Option.map fst
    |> Option.defaultValue databaseName

let private setCatalogDatabase databaseName database catalog =
    match tryCatalogDatabaseEntry databaseName catalog with
    | Some(actualName, _) -> Map.add actualName database catalog
    | None -> Map.add databaseName database catalog

let private withCurrentCatalogSlots (store: Store) dbName body =
    lock store.Lock (fun () ->
        let slots = databaseSlots store
        withLockedDatabaseSlots slots (fun () ->
            let attached =
                slots
                |> List.forall (fun (name, slot) ->
                    match store.Databases.TryGetValue name with
                    | true, current -> obj.ReferenceEquals(current, slot)
                    | false, _ -> false)

            if not attached then raise (LockWaitTimeout dbName)
            let catalog = slots |> List.map (fun (name, slot) -> name, slot.Value) |> Map.ofList
            body slots catalog))

let private publishExistingCatalog (store: Store) (slots: (string * Database ref) list) (catalog: Catalog) =
    publishCatalogRoots store (fun () ->
        for name, slot in slots do
            slot.Value <- Map.find name catalog)

/// Qualified foreign keys couple otherwise independent database slots. Their
/// statements lock and publish the catalog as one unit so parent validation
/// and referential actions observe the same committed roots.
let private withReferentialCatalogPublishing
    (store: Store)
    (dbName: string)
    (access: ReferentialAccess)
    (eventsOf: 'a -> CommitEvent list)
    (operation: Catalog -> Database -> Result<Catalog * 'a, StorageError>)
    : Result<'a, StorageError> =
    let publish () =
        let catalog = store.Catalog

        match access, catalogHasQualifiedForeignKeysAffecting catalog (Set.singleton (dbName.ToLowerInvariant())) with
        | SharedAccess, false ->
            withDatabasePublishing store dbName eventsOf (fun database ->
                operation (setCatalogDatabase dbName database catalog) database
                |> Result.map (fun (updatedCatalog, result) -> tryCatalogDatabase dbName updatedCatalog |> Option.get, result))
        | _ ->
            let published =
                withCurrentCatalogSlots store dbName (fun slots currentCatalog ->
                    match tryCatalogDatabase dbName currentCatalog with
                    | None -> Error(NoSuchDatabase dbName)
                    | Some database ->
                        captureIndexExpressionError (fun () ->
                            withIndexExpressionDiagnostics store (fun () -> operation currentCatalog database))
                        |> Result.map (fun (updatedCatalog, result) ->
                            publishExistingCatalog store slots updatedCatalog
                            result, prepareResultEvents store eventsOf result))

            match published with
            | Error error -> Error error
            | Ok(result, acknowledge) ->
                acknowledge ()
                Ok result

    withReferentialSchemaLock access store publish

/// Holds the named database cells in lexical order while `action` prepares
/// and publishes a schema change. DML already uses these cells for its short
/// publication step, so the ordering prevents both stale DDL snapshots and
/// lock-order cycles when one statement also updates `mysql` metadata.
let withDatabaseLocks (timeout: TimeSpan) (store: Store) (dbNames: string seq) (action: unit -> 'a) : 'a =
    let slots =
        dbNames
        |> Seq.map _.ToLowerInvariant()
        |> Set.ofSeq
        |> Seq.choose (fun dbName ->
            match store.Databases.TryGetValue dbName with
            | true, slot -> Some(dbName, slot)
            | false, _ -> None)
        |> List.ofSeq

    let rec acquire = function
        | [] -> action ()
        | (dbName, slot) :: rest ->
            if not (Monitor.TryEnter(slot, timeout)) then
                raise (LockWaitTimeout dbName)

            try
                acquire rest
            finally
                Monitor.Exit slot

    acquire slots

/// Every database name appearing as a key in `m` — the shared set-of-keys
/// step `mergeDatabaseSlot`/`mergeCatalogInto`/`bumpAutoIncrementsInto`'s
/// per-database merges all need.
let private keysOf (m: Map<string, 'a>) : Set<string> = m |> Map.toList |> List.map fst |> Set.ofList

/// Publishes monotonic AUTO_INCREMENT advances from a private snapshot.
/// MySQL retains allocated ids across rollback and crash recovery.
let private bumpAutoIncrementsIntoCore (store: Store) (baseCatalog: Catalog option) (snapshotCatalog: Catalog) : unit =
    let advances = ResizeArray<CommitEvent>()

    let bumpSlot dbName (slot: Database ref) (snapshotDb: Database) =
        lock slot (fun () ->
            let liveDb = slot.Value

            let mergedDb =
                snapshotDb
                |> Map.fold
                    (fun acc tableName (snapshotTable: Table) ->
                        match Map.tryFind tableName acc with
                        | Some(liveTable: Table) when snapshotTable.NextAutoId > liveTable.NextAutoId ->
                            advances.Add(
                                AutoIncrementAdvanced(dbName, liveTable.OriginalName, snapshotTable.NextAutoId)
                            )
                            Map.add tableName { liveTable with NextAutoId = snapshotTable.NextAutoId } acc
                        | _ -> acc)
                    liveDb

            if not (obj.ReferenceEquals(mergedDb, liveDb)) then
                publishCatalogRoots store (fun () -> slot.Value <- mergedDb))

    for KeyValue(dbName, snapshotDb) in snapshotCatalog do
        let unchanged =
            baseCatalog
            |> Option.bind (Map.tryFind dbName)
            |> Option.exists (fun baseDb -> obj.ReferenceEquals(baseDb, snapshotDb))

        if not unchanged then
            match store.Databases.TryGetValue dbName with
            | false, _ -> ()
            | true, slot -> bumpSlot dbName slot snapshotDb

    advances
    |> List.ofSeq
    |> prepareEvents store
    |> fun acknowledge -> acknowledge ()

let bumpAutoIncrementsInto (store: Store) (snapshotCatalog: Catalog) : unit =
    bumpAutoIncrementsIntoCore store None snapshotCatalog

/// A transaction only needs to publish allocations from databases it changed.
let bumpAutoIncrementsIntoChanged (store: Store) (baseCatalog: Catalog) (snapshotCatalog: Catalog) : unit =
    bumpAutoIncrementsIntoCore store (Some baseCatalog) snapshotCatalog

/// Pure catalog-level version of `bumpAutoIncrementsInto`'s "never roll back
/// a burned AUTO_INCREMENT id" rule — returns `target` with every table's
/// `NextAutoId` raised to `current`'s wherever `current` ran it further
/// ahead (a table missing from `target` is left out, same as
/// `bumpAutoIncrementsInto`'s "dropped since the snapshot" case). Used by
/// `QueryHandler.rollbackToSavepoint`, which discards a transaction
/// snapshot's catalog wholesale back to an earlier savepoint (`setCatalog`)
/// but must still keep whatever id a statement *after* that savepoint
/// burned — MySQL never rolls back a burned id, savepoint rollback
/// included, same as a full `ROLLBACK` (see `bumpAutoIncrementsInto`'s doc).
let bumpAutoIncrements (current: Catalog) (target: Catalog) : Catalog =
    current
    |> Map.fold
        (fun acc dbName (currentDb: Database) ->
            match Map.tryFind dbName acc with
            | None -> acc
            | Some targetDb ->
                let mergedDb =
                    currentDb
                    |> Map.fold
                        (fun tacc tableName (currentTable: Table) ->
                            match Map.tryFind tableName tacc with
                            | Some(targetTable: Table) when currentTable.NextAutoId > targetTable.NextAutoId ->
                                Map.add tableName { targetTable with NextAutoId = currentTable.NextAutoId } tacc
                            | _ -> tacc)
                        targetDb

                Map.add dbName mergedDb acc)
        target

let private tryGetTable dbName (db: Database) (tableName: string) : Result<Table, StorageError> =
    match Map.tryFind (normalizeTableName tableName) db with
    | Some t -> Ok t
    | None -> Error(NoSuchTable(dbName, tableName))

/// A lock-free physical-table snapshot for access paths that must keep their
/// scan fallback and index candidates on the same catalog root.
let tableSnapshot (store: Store) (dbName: string) (tableName: string) : Result<Table, StorageError> =
    match store.Databases.TryGetValue dbName with
    | false, _ -> Error(NoSuchDatabase dbName)
    | true, slot -> tryGetTable dbName slot.Value tableName

/// Auto-creates a database the first time a real table is written into it
/// (`withDatabase`), and for the database a client names at connect time
/// (`mysql -D foo`/PDO's `dbname=foo` DSN, a zero-setup convenience for a
/// fresh in-memory server); a no-op if it already exists. Deliberately
/// *not* used by mid-session `USE`/`COM_INIT_DB` — those check
/// `databaseExists` and report a real 1049 instead, matching MySQL (see
/// `QueryHandler`'s `Use` probe). `ConcurrentDictionary.TryAdd` publishes
/// the database atomically without a retry loop.
let ensureDatabase (store: Store) (dbName: string) : unit =
    publishCatalogRoots store (fun () -> store.Databases.TryAdd(dbName, ref Map.empty) |> ignore)

/// Whether `dbName` is a real catalog entry, or the always-present virtual
/// `information_schema` — what `USE`/`COM_INIT_DB` check to match real
/// MySQL's `ERROR 1049 Unknown database` instead of silently accepting (and
/// then auto-vivifying on first write, via `ensureDatabase`) a typo'd or
/// missing name. Checks `Databases` directly rather than going through the
/// whole-catalog `Store.Catalog` view — this is on the per-statement hot
/// path, not just a diagnostic.
let databaseExists (store: Store) (dbName: string) : bool =
    String.Equals(dbName, "information_schema", StringComparison.OrdinalIgnoreCase)
    // The reserved `fsdb` schema exists exactly while a host has registered
    // virtual tables into it — an empty registry hides it entirely, so
    // `USE fsdb` on a plain server still gets a real 1049.
    || (String.Equals(dbName, "fsdb", StringComparison.OrdinalIgnoreCase)
        && not (Map.isEmpty store.VirtualTables))
    || store.Databases.ContainsKey dbName

/// Index of a column by name, case-insensitive.
let resolveColumn (columns: ColumnDef list) (name: string) : Result<int, StorageError> =
    columns
    |> List.tryFindIndex (fun c -> String.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase))
    |> function
        | Some i -> Ok i
        | None -> Error(UnknownColumn name)

/// `resolveColumn` for a write target: a generated column can't be
/// explicitly assigned (MySQL 3105).
let resolveAssignableColumn (columns: ColumnDef list) (tableName: string) (name: string) : Result<int, StorageError> =
    resolveColumn columns name
    |> Result.bind (fun i ->
        let column = List.item i columns

        if column.Generated.IsSome then
            Error(GeneratedColumnAssignment(column.Name, tableName))
        else
            Ok i)

/// Ambient cancellation shared by engine folds and bounded SQL functions.
let queryCancellation = Limits.queryCancellation

/// Bounds disconnect latency without checking cancellation for every cell.
let cancellationCheckInterval = Limits.cancellationCheckInterval

/// Applies `f` to each element, short-circuiting on the first `Error` —
/// with periodic query-cancellation checks shared by engine row pipelines.
let traverse (f: 'a -> Result<'b, 'e>) (xs: 'a list) : Result<'b list, 'e> =
    let token = queryCancellation.Value

    let rec loop i acc =
        function
        | [] -> Ok(List.rev acc)
        | x :: rest ->
            if i % cancellationCheckInterval = 0 then
                Limits.checkQueryInterruption token

            match f x with
            | Ok y -> loop (i + 1) (y :: acc) rest
            | Error e -> Error e

    loop 0 [] xs

/// A mutation fold with independent cancellation checks. The accumulated
/// state stays private until completion, so interruption remains atomic.
let foldWithCancellation (step: 'acc -> 'a -> 'acc) (init: 'acc) (xs: 'a list) : 'acc =
    let token = queryCancellation.Value

    xs
    |> List.fold
        (fun (i, acc) x ->
            if i % cancellationCheckInterval = 0 then
                Limits.checkQueryInterruption token

            i + 1, step acc x)
        (0, init)
    |> snd

let private parseNumeric (s: string) : float option =
    match Double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture) with
    | true, d -> Some d
    | false, _ -> None

let private parseDecimal (s: string) : decimal option =
    match Decimal.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture) with
    | true, value -> Some value
    | false, _ -> None

/// MySQL-style coercion of a value to a column's declared type
/// (`'12' -> 12` for an INT column); error 1366 when it's not possible and
/// `strict` (the session's STRICT_TRANS_TABLES/STRICT_ALL_TABLES, see
/// `Store.SqlMode.Strict`) is set — MySQL's actual default. Off (Laravel's
/// `'strict' => false` connection config, which sends
/// `SET SESSION sql_mode='NO_ENGINE_SUBSTITUTION'`), an otherwise-rejected
/// value coerces to MySQL's non-strict fallback instead: 0 for a numeric
/// column and the all-zero value for a temporal column.
/// NULL always passes through untouched — nullability is checked
/// separately.
type TemporalCoercionMode =
    { Strict: bool
      NoZeroDate: bool
      NoZeroInDate: bool
      AllowInvalidDates: bool
      TruncateFractional: bool
      TimeZone: SqlTimeZone }

let temporalCoercionMode (store: Store) =
    { Strict = store.ExecutionSettings.SqlMode.Strict
      NoZeroDate = store.ExecutionSettings.SqlMode.NoZeroDate
      NoZeroInDate = store.ExecutionSettings.SqlMode.NoZeroInDate
      AllowInvalidDates = store.ExecutionSettings.SqlMode.AllowInvalidDates
      TruncateFractional = store.ExecutionSettings.SqlMode.TimeTruncateFractional
      TimeZone = store.ExecutionSettings.TimeZone }

let private adjustTicksToFsp (mode: TemporalCoercionMode) (fsp: int) (ticks: int64) =
    if mode.TruncateFractional then
        truncateTicksToFsp fsp ticks
    else
        roundTimeTicksToFsp fsp ticks

let private adjustDateTimeToFsp (mode: TemporalCoercionMode) (fsp: int) (value: DateTime) =
    DateTime(adjustTicksToFsp mode fsp value.Ticks, value.Kind)

let private adjustDateTimeComponentsToFsp (mode: TemporalCoercionMode) (fsp: int) dateTime =
    let date, hour, minute, second, microseconds = zeroDateTimeParts dateTime
    let quantum = pown 10 (6 - fsp)
    let fraction =
        if mode.TruncateFractional then microseconds / quantum * quantum
        else (microseconds + quantum / 2) / quantum * quantum

    if fraction < 1_000_000 then
        tryZeroDateTime date hour minute second fraction |> Option.map VZeroDateTime
    elif hasZeroMonthOrDay date || isInvalidDate date then
        // A carry revalidates the calendar even when ALLOW_INVALID_DATES accepts the input.
        None
    else
        let _, month, day = zeroDateParts date
        let seconds = hour * 3600 + minute * 60 + second + 1
        if month = 12 && day = 31 && seconds = 86_400 then
            Some(VDateTime(DateTime(1, 1, 1)))
        else
            // MySQL normalizes a carry within year zero to the all-zero date.
            let seconds = seconds % 86_400
            tryZeroDate 0 0 0
            |> Option.bind (fun date -> tryZeroDateTime date (seconds / 3600) (seconds % 3600 / 60) (seconds % 60) 0)
            |> Option.map VZeroDateTime

let private truncateRunes (length: int) (text: string) =
    let runes = text.EnumerateRunes() |> Seq.toArray

    if runes.Length <= length then
        None
    else
        runes |> Seq.truncate length |> Seq.map _.ToString() |> String.concat "" |> Some

let private escapedUtf8Suffix (text: string) (converted: string) =
    let firstChanged =
        Seq.zip text converted
        |> Seq.tryFindIndex (fun (original, replacement) -> original <> replacement)
        |> Option.defaultValue 0

    let previewCharacters = min 8 (text.Length - firstChanged)
    let bytes = Text.Encoding.UTF8.GetBytes(text.Substring(firstChanged, previewCharacters))
    let shown = min 6 bytes.Length
    let builder = Text.StringBuilder(shown * 4 + 3)

    for index in 0 .. shown - 1 do
        let value = bytes.[index]

        if value < 0x80uy then
            builder.Append(char value) |> ignore
        else
            builder.AppendFormat("\\x{0:X2}", value) |> ignore

    if bytes.Length > shown || firstChanged + previewCharacters < text.Length then
        builder.Append "..." |> ignore

    builder.ToString()

let private isNumericColumnType =
    function
    | TTinyInt _ | TBool | TSmallInt _ | TMediumInt _ | TInt _ | TBigInt _
    | TBit _ | TDecimal _ | TDouble _ | TFloat _ | TYear -> true
    | _ -> false

let private coerceValueWithModeAndLengths (enforceLengths: bool) (mode: TemporalCoercionMode) (col: ColumnDef) (v: Value) : Result<Value, StorageError> =
    let v =
        match v, col.Type with
        | VBinaryLiteral bytes, typ when isNumericColumnType typ ->
            VUInt(Value.binaryLiteralNumber bytes)
        | _ -> Value.materialize v
    let strict = mode.Strict
    let roundInteger (value: decimal) = Math.Round(value, 0, MidpointRounding.AwayFromZero)
    let fail () =
        Error(InvalidValueForColumn(col.Name, v |> toText |> Option.defaultValue "NULL"))

    let charsetChecked (text: string) : Result<string, StorageError> =
        let target = col.Charset |> Option.map Charset.canonicalName
        let transcode text = target |> Option.map (fun charset -> Charset.transcodeText charset text) |> Option.defaultValue text
        let conversionFailure preview converted =
            let message = sprintf "Incorrect string value: '%s' for column '%s' at row %d" preview col.Name (Diagnostics.currentRowNumber ())
            if strict then Error(ExpressionError(1366, message))
            else
                Diagnostics.warning 1366 message
                Ok converted
        let convertDecoded () =
            let converted = transcode text
            if text = converted then Ok text
            else conversionFailure (escapedUtf8Suffix text converted) converted
        match v with
        | VEncodedString("ucs2", bytes) ->
            let converted = Text.StringBuilder(bytes.Length / 2)
            let mutable firstChanged = None
            for offset in 0 .. 2 .. bytes.Length - 2 do
                let unit = char ((int bytes.[offset] <<< 8) ||| int bytes.[offset + 1])
                let original = string unit
                let replacement = transcode original
                if firstChanged.IsNone && original <> replacement then
                    firstChanged <- Some offset
                converted.Append replacement |> ignore
            match firstChanged with
            | Some offset -> conversionFailure (Charset.wideBytePreview bytes offset) (converted.ToString())
            | None -> Ok(converted.ToString())
        | VEncodedString(source, bytes) ->
            match Charset.tryInvalidTextByteOffset source bytes with
            | Some offset ->
                let converted =
                    if target = Some source then Charset.decodeBytes source bytes.[0 .. offset - 1]
                    else Charset.decodeWithByteReplacement source bytes |> transcode
                conversionFailure (Charset.invalidBytePreview bytes offset) converted
            | None -> convertDecoded ()
        | _ -> convertDecoded ()

    let truncationWarning () =
        Diagnostics.warning 1265 (sprintf "Data truncated for column '%s' at row %d" col.Name (Diagnostics.currentRowNumber ()))

    let truncateText length (text: string) =
        match truncateRunes length text with
        | None -> Ok text
        | Some _ when not enforceLengths -> Ok text
        | Some _ when strict ->
            Error(DataTooLongForColumn(col.Name, Diagnostics.currentRowNumber ()))
        | Some truncated ->
            truncationWarning ()
            Ok truncated

    let coerceText length trimSpaces =
        let target = col.Charset |> Option.map Charset.canonicalName |> Option.defaultValue "utf8mb4"
        match v with
        | VEncodedString("ucs2", bytes) when target = "ucs2" || target = "utf8mb3" || target = "utf8mb4" ->
            let mutable byteLength = bytes.Length
            if trimSpaces && enforceLengths then
                while byteLength >= 2 && bytes.[byteLength - 2] = 0uy && bytes.[byteLength - 1] = 0x20uy do
                    byteLength <- byteLength - 2
            let limit = length |> Option.defaultValue (byteLength / 2)
            let exceeds = byteLength / 2 > limit
            if enforceLengths && exceeds && strict then
                Error(DataTooLongForColumn(col.Name, Diagnostics.currentRowNumber ()))
            else
                if enforceLengths && exceeds then
                    truncationWarning ()
                    byteLength <- 2 * limit
                let bytes = bytes.[0 .. byteLength - 1]
                let converted = if target = "ucs2" then bytes else Charset.ucs2ToUtf8 bytes
                Ok(Value.encodedString target converted)
        | _ ->
            charsetChecked (v |> toText |> Option.defaultValue "")
            |> Result.bind (fun text ->
                let text = if trimSpaces && enforceLengths then text.TrimEnd([| ' ' |]) else text
                match length with Some limit -> truncateText limit text | None -> Ok text)
            |> Result.map VString

    let truncateBytes length (bytes: byte[]) =
        if not enforceLengths || bytes.Length <= length then
            Ok bytes
        elif strict then
            Error(DataTooLongForColumn(col.Name, Diagnostics.currentRowNumber ()))
        else
            truncationWarning ()
            Ok(bytes.[.. length - 1])

    let padBinary length (bytes: byte[]) =
        if bytes.Length = length then
            bytes
        else
            Array.append bytes (Array.zeroCreate (length - bytes.Length))

    let warning code message =
        Diagnostics.warning code (sprintf "%s at row %d" message (Diagnostics.currentRowNumber ()))

    /// Non-strict's numeric fallback: 0, always representable.
    let numericFallback (kind: string option) (zero: unit -> Value) =
        if strict then
            fail ()
        else
            match kind with
            | Some kind ->
                warning 1366 (sprintf "Incorrect %s value: '%s' for column '%s'" kind (v |> toText |> Option.defaultValue "NULL") col.Name)
            | None -> truncationWarning ()
            Ok(zero ())

    let temporalFallback () =
        if strict then
            fail ()
        else
            warning 1265 (sprintf "Data truncated for column '%s'" col.Name)

            match col.Type with
            | TDate ->
                tryZeroDate 0 0 0
                |> Option.map (VZeroDate >> Ok)
                |> Option.defaultWith fail
            | TDateTime _
            | TTimestamp _ ->
                tryZeroDate 0 0 0
                |> Option.bind (fun date -> tryZeroDateTime date 0 0 0 0)
                |> Option.map (VZeroDateTime >> Ok)
                |> Option.defaultWith fail
            | _ -> fail ()

    let outOfRange () = Error(outOfRangeForColumn col.Name)

    let integerRange =
        function
        | TTinyInt unsigned -> if unsigned then 0M, 255M else -128M, 127M
        | TBool -> -128M, 127M
        | TSmallInt unsigned -> if unsigned then 0M, 65535M else -32768M, 32767M
        | TMediumInt unsigned -> if unsigned then 0M, 16777215M else -8388608M, 8388607M
        | TInt unsigned -> if unsigned then 0M, 4294967295M else -2147483648M, 2147483647M
        | TBigInt false -> decimal Int64.MinValue, decimal Int64.MaxValue
        | ty -> invalidArg (nameof ty) "expected a signed or narrow integer type"

    let narrowInteger ty value =
        let lo, hi = integerRange ty

        let finish number =
            if number >= lo && number <= hi then
                Ok(VInt(int64 number))
            elif strict then
                outOfRange ()
            else
                warning 1264 (sprintf "Out of range value for column '%s'" col.Name)
                Ok(VInt(int64 (max lo (min hi number))))

        match value with
        | VInt number -> finish (decimal number)
        | VUInt number -> finish (decimal number)
        | VBit(_, number) -> finish (decimal number)
        | VDecimal number -> finish (roundInteger number)
        | VDouble number ->
            if Double.IsNaN number then
                numericFallback (Some "integer") (fun () -> VInt 0L)
            elif number < float lo || number > float hi then
                if strict then outOfRange () else finish (if number < 0.0 then lo else hi)
            else
                finish (roundInteger (decimal number))
        | VString text ->
            match parseDecimal text, parseNumeric text with
            | Some number, _ -> finish (roundInteger number)
            | None, Some number when number < float lo || number > float hi ->
                if strict then outOfRange () else finish (if number < 0.0 then lo else hi)
            | None, Some number -> finish (roundInteger (decimal number))
            | None, None -> numericFallback (Some "integer") (fun () -> VInt 0L)
        | _ -> numericFallback (Some "integer") (fun () -> VInt 0L)

    match col.Type, v with
    | TBit width, _ when width < 1 -> Error(ExpressionError(3013, sprintf "Invalid size for column '%s'." col.Name))
    | TBit width, _ when width > 64 ->
        Error(ExpressionError(1439, sprintf "Display width out of range for column '%s' (max = 64)" col.Name))
    | TDecimal(precision, _, _), _ when precision < 1 || precision > 65 ->
        Error(ExpressionError(1426, sprintf "Too-big precision %d specified for '%s'. Maximum is 65." precision col.Name))
    | TDecimal(_, scale, _), _ when scale < 0 || scale > 30 ->
        Error(ExpressionError(1425, sprintf "Too big scale %d specified for column '%s'. Maximum is 30." scale col.Name))
    | TDecimal(precision, scale, _), _ when scale > precision ->
        Error(ExpressionError(1427, sprintf "For decimal(M,D), M must be >= D (column '%s')." col.Name))
    | _, VNull -> Ok VNull
    | TBigInt false, VInt _ -> Ok v
    | _ ->
        match col.Type with
        // `BIGINT UNSIGNED` is the one integer column whose domain `VInt`
        // cannot hold; everything narrower (`INT UNSIGNED`'s 4294967295 and
        // down) fits a signed 64-bit value exactly and stays `VInt`.
        //
        // MySQL range-checks the value: 1264 under STRICT_TRANS_TABLES,
        // clamped to the domain's edge otherwise. `INSERT INTO t VALUES (-1)`
        // into a BIGINT UNSIGNED must not silently store 0.
        //
        | TBigInt true ->
            // 1264 ("Out of range value"), MySQL's code for a value outside
            // the column's numeric domain — not `fail`'s 1366, which is the
            // *uncoercible* case (a non-numeric string).
            let narrow (d: decimal) =
                if d >= 0m && d <= decimal UInt64.MaxValue then
                    Ok(VUInt(uint64 d))
                elif strict then
                    outOfRange ()
                else
                    warning 1264 (sprintf "Out of range value for column '%s'" col.Name)
                    Ok(VUInt(uint64 (max 0m (min d (decimal UInt64.MaxValue)))))

            match v with
            | VUInt u -> Ok(VUInt u)
            | VBit(_, value) -> Ok(VUInt value)
            | VInt i -> narrow (decimal i)
            | VDouble d ->
                // `decimal d` itself overflows outside ±7.9e28, so the range
                // verdict comes from the `double` before any conversion.
                if d >= 0.0 && d < 1.8446744073709552e19 then
                    narrow (roundInteger (decimal d))
                elif strict then
                    outOfRange ()
                else
                    warning 1264 (sprintf "Out of range value for column '%s'" col.Name)
                    Ok(VUInt(if d < 0.0 then 0UL else UInt64.MaxValue))
            | VDecimal d -> narrow (roundInteger d)
            | VString s ->
                match parseDecimal s, parseNumeric s with
                | Some d, _ -> narrow (roundInteger d)
                | None, Some d ->
                    if d >= 0.0 && d < 1.8446744073709552e19 then
                        narrow (roundInteger (decimal d))
                    elif strict then
                        outOfRange ()
                    else
                        warning 1264 (sprintf "Out of range value for column '%s'" col.Name)
                        Ok(VUInt(if d < 0.0 then 0UL else UInt64.MaxValue))
                | None, None -> numericFallback (Some "integer") (fun () -> VUInt 0UL)
            | _ -> numericFallback (Some "integer") (fun () -> VUInt 0UL)
        | TBit width ->
            let maxValue = if width = 64 then UInt64.MaxValue else (1UL <<< width) - 1UL

            let tooLarge () =
                if strict then
                    Error(DataTooLongForColumn(col.Name, Diagnostics.currentRowNumber ()))
                else
                    warning 1264 (sprintf "Out of range value for column '%s'" col.Name)
                    Ok(VBit(width, maxValue))

            let finish (value: uint64) =
                if value <= maxValue then
                    Ok(VBit(width, value))
                else
                    tooLarge ()

            let bytes value =
                match bitValue value with
                | Some value -> finish value
                | None -> tooLarge ()

            let decimalValue value =
                if value < 0m then
                    if strict then
                        outOfRange ()
                    else
                        warning 1264 (sprintf "Out of range value for column '%s'" col.Name)
                        Ok(VBit(width, 0UL))
                else
                    let rounded = Math.Round(value, 0, MidpointRounding.AwayFromZero)

                    if rounded > decimal UInt64.MaxValue then
                        tooLarge ()
                    else
                        finish(uint64 rounded)

            match v with
            | VBit(_, value) -> finish value
            | VBytes value -> bytes value
            | VString value -> value |> Text.Encoding.UTF8.GetBytes |> bytes
            | VUInt value -> finish value
            | VInt value -> if value < 0L then tooLarge () else finish(uint64 value)
            | VDecimal value -> decimalValue value
            | VDouble value ->
                if Double.IsNaN value || value < 0.0 || value >= 1.8446744073709552e19 then
                    if value < 0.0 && strict then outOfRange () else tooLarge ()
                else
                    decimalValue(decimal value)
            | _ -> tooLarge ()
        | (TInt _ | TBigInt false | TSmallInt _ | TMediumInt _ | TTinyInt _ | TBool) as integerType ->
            narrowInteger integerType v
        | TYear ->
            let outOfYearRange () =
                if strict then outOfRange ()
                else
                    warning 1264 (sprintf "Out of range value for column '%s'" col.Name)
                    Ok(VInt 0L)

            let finish number shortStringZero =
                let normalized = normalizeMySqlYear (if shortStringZero then 2000L else 0L) number

                match normalized with
                | Some value -> Ok(VInt value)
                | None -> outOfYearRange ()

            match v with
            | VInt i -> finish (decimal i) false
            | VUInt u -> finish (decimal u) false
            | VBit(_, value) -> finish (decimal value) false
            | VDouble d when Double.IsFinite d && d >= 0.0 && d <= 2155.0 -> finish (decimal d) false
            | VDouble _ -> outOfYearRange ()
            | VDecimal d -> finish d false
            | VString s ->
                match parseNumeric s with
                | Some d when Double.IsFinite d && d >= 0.0 && d <= 2155.0 ->
                    let text = s.Trim()
                    let shortStringZero = d = 0.0 && text.Length > 0 && text.Length <> 4 && (text |> Seq.forall ((=) '0'))
                    finish (decimal d) shortStringZero
                | Some _ -> outOfYearRange ()
                | None ->
                    match Value.tryLeadingDecimal s with
                    | Some number ->
                        if strict then Error(DataTruncatedForColumn col.Name)
                        else
                            warning 1265 (sprintf "Data truncated for column '%s'" col.Name)
                            finish number false
                    | None -> numericFallback (Some "integer") (fun () -> VInt 0L)
            | _ -> numericFallback (Some "integer") (fun () -> VInt 0L)
        | TDouble unsigned
        | TFloat unsigned ->
            let finish (value: float) =
                let rounded =
                    match col.NumericDisplay |> Option.bind _.Decimals with
                    | Some decimals when Double.IsFinite value ->
                        // MySQL rounds the scaled fractional part to an even
                        // integer. Scaling also covers declarations above 15 digits.
                        let whole = Math.Floor value
                        let scale = Math.Pow(10.0, float decimals)
                        whole + Math.Round((value - whole) * scale) / scale
                    | _ -> value

                match col.Type with
                | TFloat _ -> float32 rounded |> float |> VDouble |> Ok
                | _ -> VDouble rounded |> Ok

            let unsignedUnderflow () =
                if strict then
                    outOfRange ()
                else
                    warning 1264 (sprintf "Out of range value for column '%s'" col.Name)
                    Ok(VDouble 0.0)

            match v with
            | VDouble d when unsigned && d < 0.0 -> unsignedUnderflow ()
            | VDouble d -> finish d
            | VInt i when unsigned && i < 0L -> unsignedUnderflow ()
            | VInt i -> finish (float i)
            | VUInt u -> finish (float u)
            | VBit(_, value) -> finish (float value)
            | VDecimal d when unsigned && d < 0M -> unsignedUnderflow ()
            | VDecimal d -> finish (float d)
            | VString s ->
                match parseNumeric s with
                | Some d when unsigned && d < 0.0 -> unsignedUnderflow ()
                | Some d -> finish d
                | None -> numericFallback None (fun () -> VDouble 0.0)
            | _ -> numericFallback None (fun () -> VDouble 0.0)
        | TDecimal(precision, scale, unsigned) ->
            let maximum = Value.tryDecimalMaximum precision scale
            let overflow negative =
                let bound =
                    if negative && unsigned then Some(Value.withScale scale 0m)
                    elif negative then maximum |> Option.map (~-)
                    else maximum
                match bound with
                | Some value when not strict ->
                    warning 1264 (sprintf "Out of range value for column '%s'" col.Name)
                    Ok(VDecimal value)
                | _ -> outOfRange ()

            let finish value =
                let scaled = Value.withScale scale value
                // Rounding can carry into the first digit beyond the column.
                // CAST handles its own limit and diagnostic at the expression.
                let exceedsPrecision =
                    enforceLengths && (maximum |> Option.exists (fun limit -> abs scaled > limit))
                if (unsigned && value < 0m) || exceedsPrecision then overflow (value < 0m)
                else
                    let underflow =
                        match v with
                        | VDouble number -> number <> 0.0 && value = 0m
                        | _ -> false
                    if scaled <> value || underflow then
                        Diagnostics.note 1265 (sprintf "Data truncated for column '%s' at row %d" col.Name (Diagnostics.currentRowNumber ()))
                    Ok(VDecimal scaled)

            let fallback () = numericFallback (Some "decimal") (fun () -> VDecimal(Value.withScale scale 0m))
            match v with
            | VDecimal d -> finish d
            | VInt i -> finish (decimal i)
            | VUInt u -> finish (decimal u)
            | VBit(_, value) -> finish (decimal value)
            | VDouble d when unsigned && d < 0.0 -> overflow true
            | VDouble d ->
                match Value.tryDecimalFromDouble d with
                | Some number -> finish number
                | None -> overflow (d < 0.0)
            | VString s ->
                match parseDecimal s with
                | Some d -> finish d
                | None ->
                    match parseNumeric s with
                    | Some number when abs number >= float Decimal.MaxValue -> overflow (number < 0.0)
                    | _ -> fallback ()
            | _ -> fallback ()
        | TChar length -> coerceText (Some length) true
        | TVarchar length -> coerceText (Some length) false
        | TTinyText
        | TText
        | TMediumText
        | TLongText -> coerceText None false
        // A JSON column's value must carry its JSON-ness in the `Value` itself:
        // `Value.compare` puts a `VJson` operand's whole comparison into the
        // JSON domain (type precedence, then content), and a `VString` there
        // would instead be treated as the JSON *string* scalar it isn't — so
        // `json_col = CAST('"a"' AS JSON)` would be false and ORDER BY would
        // sort documents as text.
        | TJson ->
            let invalid reason position =
                Error(
                    ExpressionError(
                        3140,
                        sprintf "Invalid JSON text: \"%s\" at position %d in value for column '%s'." reason position col.Name
                    )
                )

            match v with
            | VJson _ -> Ok v
            | VInt _ | VUInt _ | VDouble _ | VDecimal _ | VBit _ -> invalid "not a JSON text, may need CAST" 0
            | _ ->
                charsetChecked (v |> toText |> Option.defaultValue "")
                |> Result.bind (fun text ->
                    try
                        Ok(VJson(Functions.jsonNodeText (parseJsonText text)))
                    with :? System.Text.Json.JsonException as error ->
                        invalid "Invalid value." (if error.BytePositionInLine.HasValue then int error.BytePositionInLine.Value else 0))
        | TGeometry requiredKind ->
            match v with
            | VGeometry geometry when (tryGeometrySqlEncoding geometry).IsSome
                                      || (requiredKind <> Geometry && geometryKind geometry.Shape <> requiredKind) ->
                Error(ExpressionError(1416, "Cannot get geometry object from data you send to the GEOMETRY field"))
            | VGeometry geometry
                when col.Srid |> Option.forall ((=) (uint32 geometry.Srid)) ->
                Ok(VGeometry geometry)
            | VGeometry geometry ->
                let columnSrid = Option.defaultValue 0u col.Srid
                Error(
                    ExpressionError(
                        3643,
                        sprintf
                            "The SRID of the geometry does not match the SRID of the column '%s'. The SRID of the geometry is %d, but the SRID of the column is %u. Consider changing the SRID of the geometry or the SRID property of the column."
                            col.Name
                            geometry.Srid
                            columnSrid
                    )
                )
            | _ -> fail ()
        | TSet values ->
            // Same 1265 "Data truncated" MySQL raises for a rejected ENUM
            // value, not TChar/TVarchar's plain string coercion — a SET only
            // accepts its own declared members. `''` is always legal (the
            // empty set); MySQL stores members deduplicated, reordered into
            // declaration order regardless of input order (oracle-verified:
            // `'b,a'` and `'a,a,b'` both read back `'a,b'`), so canonical
            // form is derived from `values`' own order rather than the
            // input's. Non-strict mode doesn't fail — it silently drops
            // whichever input members (string or, for a numeric bitmask,
            // bits) aren't declared, keeping the rest.
            let setFail () = Error(DataTruncatedForColumn col.Name)

            let canonicalize (matched: Set<string>) =
                values |> List.filter (fun m -> matched.Contains(m.ToUpperInvariant())) |> String.concat ","

            let maxValid = if List.length values = 64 then UInt64.MaxValue else (1UL <<< List.length values) - 1UL

            let fromMask mask =
                values
                |> List.indexed
                |> List.filter (fun (bit, _) -> mask &&& (1UL <<< bit) <> 0UL)
                |> List.map snd
                |> String.concat ","

            let numericSet mask valid =
                if valid then
                    Ok(VString(fromMask mask))
                elif strict then
                    setFail ()
                else
                    warning 1265 (sprintf "Data truncated for column '%s'" col.Name)
                    Ok(VString(fromMask (mask &&& maxValid)))

            match v with
            | VString "" -> Ok(VString "")
            | VString s ->
                let parts = s.Split(',') |> Array.toList

                let resolve part = values |> List.tryFind (fun allowed -> String.Equals(allowed, part, StringComparison.OrdinalIgnoreCase))

                if parts |> List.forall (resolve >> Option.isSome) then
                    Ok(VString(canonicalize (parts |> List.choose resolve |> List.map (fun m -> m.ToUpperInvariant()) |> Set.ofList)))
                elif strict then
                    setFail ()
                else
                    warning 1265 (sprintf "Data truncated for column '%s'" col.Name)
                    Ok(VString(canonicalize (parts |> List.choose resolve |> List.map (fun m -> m.ToUpperInvariant()) |> Set.ofList)))
            | VInt value -> numericSet (uint64 value) (value >= 0L && uint64 value <= maxValid)
            | VBit(_, value) -> numericSet value (value <= maxValid)
            | _ -> setFail ()
        | TTime fsp ->
            let raw = v |> toText |> Option.defaultValue ""

            let invalid () =
                Error(ExpressionError(1292, sprintf "Incorrect time value: '%s' for column '%s' at row %d" raw col.Name (Diagnostics.currentRowNumber ())))

            let truncated () =
                if strict then
                    invalid ()
                else
                    warning 1265 (sprintf "Data truncated for column '%s'" col.Name)
                    Ok(VTime(timeValueOrClamp 0L))

            let outOfRange () =
                if strict then
                    invalid ()
                else
                    warning 1264 (sprintf "Out of range value for column '%s'" col.Name)
                    Ok(VTime(timeValueOrClamp 0L))

            let finish ticks =
                let adjusted = adjustTicksToFsp mode fsp ticks

                if abs adjusted <= maxTimeTicks then
                    Ok(VTime(timeValueOrClamp adjusted))
                elif strict then
                    invalid ()
                else
                    warning 1264 (sprintf "Out of range value for column '%s'" col.Name)
                    Ok(VTime(timeValueOrClamp adjusted))

            let parsed =
                match v with
                | VTime value -> ParsedTime(timeTicks value)
                | VDateTime value -> ParsedTime(value.TimeOfDay.Ticks)
                | VZeroDateTime value ->
                    let _, hour, minute, second, micros = zeroDateTimeParts value
                    ParsedTime(((int64 hour * 3600L + int64 minute * 60L + int64 second) * TimeSpan.TicksPerSecond) + int64 micros * 10L)
                | VDate _
                | VZeroDate _ -> ParsedTime 0L
                | _ -> parseTimeInput raw

            match parsed with
            | ParsedTime ticks -> finish ticks
            | TimeComponentsOutOfRange -> outOfRange ()
            | NotATime -> truncated ()
        | TBinary length
        | TVarBinary length ->
            let bytes =
                tryRawBytes v
                |> Option.defaultWith (fun () ->
                    match v with
                    | VString text -> Text.Encoding.UTF8.GetBytes text
                    | _ -> v |> toText |> Option.defaultValue "" |> Text.Encoding.UTF8.GetBytes)

            truncateBytes length bytes
            |> Result.map (fun bytes ->
                if enforceLengths then
                    match col.Type with
                    | TBinary _ -> padBinary length bytes
                    | _ -> bytes
                else
                    bytes)
            |> Result.map VBytes
        | TTinyBlob
        | TBlob
        | TMediumBlob
        | TLongBlob ->
            tryRawBytes v
            |> Option.map (VBytes >> Ok)
            |> Option.defaultWith (fun () ->
                match v with
                | VString text -> Ok(VBytes(Text.Encoding.UTF8.GetBytes text))
                | _ -> Ok(VBytes(v |> toText |> Option.defaultValue "" |> Text.Encoding.UTF8.GetBytes)))
        | TVector dim ->
            // A vector column accepts exactly its dimension in little-endian
            // float32 bytes (dim × 4) — the shape STRING_TO_VECTOR (or an
            // `X'...'` literal) produces. No string/number coercion and no
            // non-strict fallback: MySQL 9 refuses anything else regardless
            // of sql_mode, so this always fails in the 1366 shape.
            match v with
            | VBytes bytes when bytes.Length = dim * 4 -> Ok(VBytes bytes)
            | _ -> Error(InvalidValueForColumn(col.Name, v |> toText |> Option.defaultValue ""))
        | TEnum values ->
            // MySQL's own error for a rejected ENUM value is 1265 "Data
            // truncated" (SQLSTATE 01000), not the 1366 incorrect-value
            // error other column types raise in strict mode.
            let enumFail () = Error(DataTruncatedForColumn col.Name)

            match v with
            | VEnumOrdinal _ -> Ok v
            | VString s ->
                match values |> List.tryFind (fun allowed -> String.Equals(allowed, s, StringComparison.OrdinalIgnoreCase)) with
                // MySQL stores the declaration index and reads back the
                // *declared* spelling — canonicalize the casing rather than
                // round-tripping the input's ('ADMIN' comes back 'admin').
                | Some canonical -> Ok(VString canonical)
                | None ->
                    // A quoted number that isn't a declared label is still a
                    // 1-based index (MySQL: "If the numeric value is quoted,
                    // it is still interpreted as an index if there is no
                    // matching string in the list of enumeration members").
                    match Int64.TryParse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture) with
                    | true, i when i >= 1L && i <= int64 (List.length values) -> Ok(VString values.[int i - 1])
                    | _ when strict -> enumFail ()
                    | _ ->
                        warning 1265 (sprintf "Data truncated for column '%s'" col.Name)
                        Ok(VString "")
            // MySQL also accepts a 1-based index into the declared value list.
            | VInt i when i >= 1L && i <= int64 (List.length values) -> Ok(VString values.[int i - 1])
            | VBit(_, value) when value >= 1UL && value <= uint64 (List.length values) -> Ok(VString values.[int value - 1])
            | _ when strict -> enumFail ()
            | _ ->
                warning 1265 (sprintf "Data truncated for column '%s'" col.Name)
                Ok(VString "")
        | TDate ->
            let zeroDateError () =
                Error(ZeroTemporalForColumn("date", v |> toText |> Option.defaultValue "0000-00-00", col.Name))

            let zeroDateFallback warningCode =
                if strict then
                    zeroDateError ()
                else
                    warning warningCode (sprintf "Out of range value for column '%s'" col.Name)
                    tryZeroDate 0 0 0
                    |> Option.map (VZeroDate >> Ok)
                    |> Option.defaultWith zeroDateError

            let zeroDateResult date =
                let year, month, day = zeroDateParts date
                let rejected =
                    if year = 0 && month = 0 && day = 0 then
                        mode.NoZeroDate
                    else
                        hasZeroMonthOrDay date && mode.NoZeroInDate

                if not rejected then
                    Ok(VZeroDate date)
                elif strict then
                    zeroDateError ()
                else
                    zeroDateFallback 1264

            let invalidZeroDateResult year month day =
                let warningCode = if month > 12 || day > 31 then 1265 else 1264
                zeroDateFallback warningCode

            let invalidDateResult date =
                if mode.AllowInvalidDates then Ok(VZeroDate date) else zeroDateFallback 1264

            match v with
            | VDate d -> Ok(VDate d)
            | VDateTime dt -> Ok(VDate(DateOnly.FromDateTime dt))
            | VZeroDate d -> if isInvalidDate d then invalidDateResult d else zeroDateResult d
            | VZeroDateTime dt ->
                let date = zeroDateOfDateTime dt
                if isInvalidDate date then invalidDateResult date else zeroDateResult date
            | VString s ->
                let text = s.Trim()

                match tryParseZeroDate text with
                | Some d -> zeroDateResult d
                | None ->
                    match tryParseZeroDateTime text with
                    | Some dt -> zeroDateResult (zeroDateOfDateTime dt)
                    | None ->
                        match tryParseInvalidDate text with
                        | Some date -> invalidDateResult date
                        | None ->
                            match tryParseInvalidDateTime text with
                            | Some dateTime -> invalidDateResult (zeroDateOfDateTime dateTime)
                            | None ->
                                match tryParseDateParts text with
                                | Some(year, month, day) when year = 0 || month = 0 || day = 0 || month > 12 || day > 31 ->
                                    invalidZeroDateResult year month day
                                | _ ->
                                    match DateOnly.TryParse(text, CultureInfo.InvariantCulture) with
                                    | true, d -> Ok(VDate d)
                                    | false, _ ->
                                        match DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None) with
                                        | true, dt -> Ok(VDate(DateOnly.FromDateTime dt))
                                        | false, _ -> temporalFallback ()
            | _ -> temporalFallback ()
        | TDateTime fsp
        | TTimestamp fsp ->
            // Quantize the sub-second part to the declared precision before
            // storage. MySQL rounds half-up by default and truncates under
            // TIME_TRUNCATE_FRACTIONAL; rendering then emits exactly `fsp`
            // digits from the stored ticks.
            let adjust dt =
                let adjusted = adjustDateTimeToFsp mode fsp dt

                match col.Type with
                | TTimestamp _ -> VTimestamp(sqlTimeZoneToUtc mode.TimeZone adjusted)
                | _ -> VDateTime adjusted
            let zeroDateError () =
                Error(ZeroTemporalForColumn("datetime", v |> toText |> Option.defaultValue "0000-00-00 00:00:00", col.Name))

            let zeroDateFallback warningCode =
                if strict then
                    zeroDateError ()
                else
                    warning warningCode (sprintf "Out of range value for column '%s'" col.Name)
                    tryZeroDate 0 0 0
                    |> Option.bind (fun zero -> tryZeroDateTime zero 0 0 0 0)
                    |> Option.map (VZeroDateTime >> Ok)
                    |> Option.defaultWith zeroDateError

            let roundedComponentResult dateTime =
                match adjustDateTimeComponentsToFsp mode fsp dateTime with
                | Some value -> Ok value
                | None when strict ->
                    Error(TemporalRoundingFailure(v |> toText |> Option.defaultValue "", col.Name))
                | None -> zeroDateFallback 1264

            let zeroDateResult dateTime =
                let date, hour, minute, second, microseconds = zeroDateTimeParts dateTime
                let year, month, day = zeroDateParts date
                let rejected = if year = 0 && month = 0 && day = 0 then mode.NoZeroDate else hasZeroMonthOrDay date && mode.NoZeroInDate
                let nonzeroTimestamp =
                    match col.Type with
                    | TTimestamp _ ->
                        year <> 0 || month <> 0 || day <> 0
                        || hour <> 0 || minute <> 0 || second <> 0 || microseconds <> 0
                    | _ -> false

                if rejected || nonzeroTimestamp then zeroDateFallback 1264
                else roundedComponentResult dateTime

            let invalidZeroDateResult year month day =
                let warningCode = if month > 12 || day > 31 then 1265 else 1264
                zeroDateFallback warningCode

            let invalidDateResult dateTime =
                match col.Type with
                | TDateTime _ when mode.AllowInvalidDates ->
                    roundedComponentResult dateTime
                | _ -> zeroDateFallback 1264

            let incorrectDateTime () =
                Error(
                    ExpressionError(
                        1292,
                        sprintf
                            "Incorrect datetime value: '%s' for column '%s' at row %d"
                            (v |> toText |> Option.defaultValue "0000-00-00 00:00:00")
                            col.Name
                            (Diagnostics.currentRowNumber ())
                    )
                )

            let timestampRangeResult value =
                match col.Type, value with
                | TTimestamp _, VTimestamp utc when not (isMySqlTimestampInstant utc) ->
                    if strict then incorrectDateTime () else zeroDateFallback 1264
                | _ -> Ok value

            let tryAdjust value =
                try
                    let skipped =
                        match col.Type with
                        | TTimestamp _ -> sqlTimeZoneSkipsLocalTime mode.TimeZone (adjustDateTimeToFsp mode fsp value)
                        | _ -> false

                    if skipped && strict then
                        incorrectDateTime ()
                    else
                        if skipped then
                            warning 1299 (sprintf "Invalid TIMESTAMP value in column '%s'" col.Name)

                        adjust value |> timestampRangeResult
                with :? ArgumentException ->
                    temporalFallback ()

            let tryAdjustOffset value sourceZone =
                try
                    let adjusted = adjustDateTimeToFsp mode fsp value
                    let utc = sqlTimeZoneToUtc sourceZone adjusted

                    let converted =
                        match col.Type with
                        | TTimestamp _ -> VTimestamp utc
                        | _ -> VDateTime(sqlTimeZoneFromUtc mode.TimeZone utc)

                    timestampRangeResult converted
                with :? ArgumentException ->
                    temporalFallback ()

            let invalidOffset () =
                if strict then
                    Error(
                        ExpressionError(
                            1292,
                            sprintf
                                "Incorrect datetime value: '%s' for column '%s' at row %d"
                                (v |> toText |> Option.defaultValue "")
                                col.Name
                                (Diagnostics.currentRowNumber ())
                        )
                    )
                else
                    temporalFallback ()

            match v with
            | VTimestamp utc ->
                match col.Type with
                | TTimestamp _ ->
                    VTimestamp(adjustDateTimeToFsp mode fsp utc)
                    |> timestampRangeResult
                | _ ->
                    try
                        sqlTimeZoneFromUtc mode.TimeZone utc |> tryAdjust
                    with :? ArgumentException ->
                        temporalFallback ()
            | VDateTime dt -> tryAdjust dt
            | VDate d -> tryAdjust (d.ToDateTime(TimeOnly.MinValue))
            | VZeroDate d ->
                match tryZeroDateTime d 0 0 0 0 with
                | Some dt -> if isInvalidDate d then invalidDateResult dt else zeroDateResult dt
                | None -> zeroDateError ()
            | VZeroDateTime dt -> if isInvalidDate (zeroDateOfDateTime dt) then invalidDateResult dt else zeroDateResult dt
            | VString s ->
                let text = s.Trim()

                match tryParseDateTimeOffset text with
                | ParsedDateTimeOffset(dateTime, sourceZone) -> tryAdjustOffset dateTime sourceZone
                | InvalidDateTimeOffset -> invalidOffset ()
                | ZeroDateTimeOffset ->
                    Error(ExpressionError(1292, sprintf "Truncated incorrect temporal value: '%s'" text))
                | NoDateTimeOffset ->
                    match tryParseZeroDateTime text with
                    | Some dt -> zeroDateResult dt
                    | None ->
                        match tryParseZeroDate text with
                        | Some d ->
                            match tryZeroDateTime d 0 0 0 0 with
                            | Some dt -> zeroDateResult dt
                            | None -> zeroDateError ()
                        | None ->
                            match tryParseInvalidDateTime text with
                            | Some dateTime -> invalidDateResult dateTime
                            | None ->
                                match tryParseInvalidDate text with
                                | Some date ->
                                    match tryZeroDateTime date 0 0 0 0 with
                                    | Some dateTime -> invalidDateResult dateTime
                                    | None -> zeroDateError ()
                                | None ->
                                    let datePart = text.Split([| ' '; 'T' |], StringSplitOptions.RemoveEmptyEntries) |> Array.tryHead

                                    match datePart |> Option.bind tryParseDateParts with
                                    | Some(year, month, day) when year = 0 || month = 0 || day = 0 || month > 12 || day > 31 ->
                                        invalidZeroDateResult year month day
                                    | _ ->
                                        match DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None) with
                                        | true, dt -> tryAdjust dt
                                        | false, _ -> temporalFallback ()
            | _ -> temporalFallback ()

let coerceValueWithMode (mode: TemporalCoercionMode) (col: ColumnDef) (v: Value) : Result<Value, StorageError> =
    coerceValueWithModeAndLengths false mode col v

let private coerceStoredValueWithMode (mode: TemporalCoercionMode) (col: ColumnDef) (v: Value) : Result<Value, StorageError> =
    // Stored numeric values reject excess bytes even when those bytes are zero.
    // Expression casts instead retain the literal's low 64 bits.
    match v with
    | VBinaryLiteral bytes when bytes.Length > 8 && isNumericColumnType col.Type ->
        if mode.Strict then
            Error(outOfRangeForColumn col.Name)
        else
            Diagnostics.warning 1264 (sprintf "Out of range value for column '%s' at row %d" col.Name (Diagnostics.currentRowNumber ()))
            let limit =
                if (ColumnWire.metadataOfType col.Type).Flags &&& UnsignedFlag <> 0us then
                    VUInt UInt64.MaxValue
                else
                    VInt Int64.MaxValue
            Diagnostics.suppress (fun () -> coerceValueWithModeAndLengths true mode col limit)
    | _ -> coerceValueWithModeAndLengths true mode col v

let coerceValue (strict: bool) (col: ColumnDef) (v: Value) : Result<Value, StorageError> =
    coerceStoredValueWithMode
        { Strict = strict
          NoZeroDate = true
          NoZeroInDate = true
          AllowInvalidDates = false
          TruncateFractional = false
          TimeZone = SystemTimeZone }
        col
        v

let internal prepareStoredValueCoercion (store: Store) (col: ColumnDef) =
    let mode = temporalCoercionMode store
    coerceStoredValueWithMode mode col

let coerceStoredValue (store: Store) (col: ColumnDef) (value: Value) : Result<Value, StorageError> =
    prepareStoredValueCoercion store col value

let private supportsCurrentTimestamp (col: ColumnDef) =
    match col.Type with
    | TDateTime _
    | TTimestamp _ -> true
    | _ -> false

let private normalizeDefault (mode: TemporalCoercionMode) (col: ColumnDef) : Result<ColumnDef, StorageError> =
    match col.Default with
    | Some DCurrentTimestamp when not (supportsCurrentTimestamp col) -> Error(InvalidDefaultValue col.Name)
    | Some(DConst value) ->
        let text = value |> toText |> Option.defaultValue ""

        let widthOverflow =
            match col.Type, value with
            | _, VNull -> false
            | TChar length, _ -> truncateRunes length (text.TrimEnd([| ' ' |])) |> Option.isSome
            | TVarchar length, _ -> truncateRunes length text |> Option.isSome
            | (TBinary length | TVarBinary length), _ ->
                let bytes =
                    match value with
                    | VBinaryLiteral bytes
                    | VBytes bytes -> bytes
                    | VString text -> Text.Encoding.UTF8.GetBytes text
                    | _ -> text |> Text.Encoding.UTF8.GetBytes

                bytes.Length > length
            | _ -> false

        let charsetLoss =
            match col.Type, col.Charset with
            | (TChar _ | TVarchar _ | TTinyText | TText | TMediumText | TLongText | TJson), Some charset ->
                Charset.transcodeText charset text <> text
            | _ -> false

        let defaultIsInvalid = widthOverflow || charsetLoss

        if defaultIsInvalid then
            Error(InvalidDefaultValue col.Name)
        else
            coerceStoredValueWithMode mode col value
            |> Result.map (fun value -> { col with Default = Some(DConst value) })
            |> Result.mapError (function
                | ZeroTemporalForColumn _
                | TemporalRoundingFailure _
                | DataTooLongForColumn _ -> InvalidDefaultValue col.Name
                | error -> error)
    | Some(DExpression _) -> Ok col
    | _ -> Ok col

/// Evaluates the current time at a column's declared precision.
let currentTimestampForColumn (mode: TemporalCoercionMode) (col: ColumnDef) : Value =
    let fsp =
        match col.Type with
        | TDateTime fsp
        | TTimestamp fsp -> fsp
        | _ -> 0

    match col.Type with
    | TTimestamp _ -> VTimestamp(adjustDateTimeToFsp mode fsp DateTime.UtcNow)
    | _ ->
        sqlTimeZoneFromUtc mode.TimeZone DateTime.UtcNow
        |> adjustDateTimeToFsp mode fsp
        |> VDateTime

/// Evaluates a column's `DEFAULT` clause into the value to insert when none
/// was provided — `CURRENT_TIMESTAMP` evaluates fresh here (insert time),
/// rather than being carried around as a stored marker value.
let evalDefaultWithMode (mode: TemporalCoercionMode) (col: ColumnDef) : Value =
    match col.Default with
    | None -> VNull
    | Some(DConst v) -> v
    | Some DCurrentTimestamp -> currentTimestampForColumn mode col
    | Some(DExpression _) -> VNull

let evalDefault (col: ColumnDef) : Value =
    evalDefaultWithMode
        { Strict = true
          NoZeroDate = true
          NoZeroInDate = true
          AllowInvalidDates = false
          TruncateFractional = false
          TimeZone = SystemTimeZone }
        col

let private coerceAndCheck (mode: TemporalCoercionMode) (col: ColumnDef) (v: Value) : Result<Value, StorageError> =
    match v with
    | VNull when not col.Nullable || col.PrimaryKey -> Error(NotNullViolation col.Name)
    | _ -> coerceStoredValueWithMode mode col v

let internal coerceStoredColumnValue (store: Store) (column: ColumnDef) (value: Value) : Result<Value, StorageError> =
    coerceAndCheck (temporalCoercionMode store) column value

let private coerceRow (mode: TemporalCoercionMode) (columns: ColumnDef list) (row: Value[]) : Result<Value[], StorageError> =
    List.zip columns (Array.toList row)
    |> traverse (fun (column, value) -> coerceAndCheck mode column value)
    |> Result.map Array.ofList

let private coerceUpdatedRow
    coerce
    (columns: ColumnDef list)
    (assignedColumns: Set<int>)
    (before: Value[])
    (candidate: Value[])
    : Result<Value[], StorageError> =
    columns
    |> List.mapi (fun index column ->
        let value = candidate.[index]
        if not (Set.contains index assignedColumns) && value = before.[index] then Ok value
        else coerce column value)
    |> traverse id
    |> Result.map List.toArray

let private coerceMutationRow mode columns assignedColumns before candidate =
    match assignedColumns with
    | Some assigned -> coerceUpdatedRow (coerceAndCheck mode) columns assigned before candidate
    | None -> coerceRow mode columns candidate

/// The key projection shared by unique checks and equality buckets.
type private IndexKeyGroup =
    { Name: string
      Indices: int list
      PrefixLengths: int option list
      Transforms: IndexTransform option list
      Directions: Direction list
      Visible: bool }

type private SingleColumnKeyGroup =
    { Group: IndexKeyGroup
      ColumnIndex: int
      PrefixLength: int option
      Transform: IndexTransform option
      Direction: Direction }

let private indexesWholeColumns group =
    group.PrefixLengths |> List.forall Option.isNone
    && group.Transforms |> List.forall Option.isNone

let private supportsOrderedAccess group =
    let supportedKey = group.Transforms |> List.forall (Option.forall FunctionalIndex.isBuiltin)

    group.PrefixLengths |> List.forall Option.isNone && supportedKey

let private visibleGroups groups = groups |> List.filter _.Visible

let private trySingleColumnKeyGroup group =
    match group.Indices, group.PrefixLengths, group.Transforms, group.Directions with
    | [ columnIndex ], [ prefixLength ], [ transform ], [ direction ] ->
        Some
            { Group = group
              ColumnIndex = columnIndex
              PrefixLength = prefixLength
              Transform = transform
              Direction = direction }
    | _ -> None

let private tryIndexKeyGroup (table: Table) (index: IndexDef) =
    let resolveKeyColumn (column: IndexColumn) =
        FunctionalIndex.tryKeyPart column
        |> Option.bind (fun (columnName, transform) ->
            resolveColumn table.Columns columnName
            |> Result.toOption
            |> Option.filter (fun resolved ->
                transform
                |> Option.forall (fun physical ->
                    FunctionalIndex.supportsColumn physical table.Columns.[resolved]))
            |> Option.map (fun resolved ->
                resolved,
                { column with
                    Name = columnName
                    Transform = transform }))

    index.KeyColumns
    |> List.map resolveKeyColumn
    |> tryAllSome
    |> Option.bind (fun columns ->
        if columns.IsEmpty then
            None
        else
            Some
                { Name = index.Name
                  Indices = columns |> List.map fst
                  PrefixLengths = columns |> List.map (snd >> _.PrefixLength)
                  Transforms = columns |> List.map (snd >> _.Transform)
                  Directions = columns |> List.map (snd >> _.Direction)
                  Visible = index.Visible })

let private uniqueKeyGroups (table: Table) : IndexKeyGroup list =
    let primary =
        table.Indexes
        |> List.tryFind isPrimaryIndex
        |> Option.bind (tryIndexKeyGroup table)
        |> Option.orElseWith (fun () ->
            primaryKeyColumns table
            |> traverse (resolveColumn table.Columns)
            |> Result.toOption
            |> Option.filter (not << List.isEmpty)
            |> Option.map (fun indices ->
                { Name = "PRIMARY"
                  Indices = indices
                  PrefixLengths = List.replicate indices.Length None
                  Transforms = List.replicate indices.Length None
                  Directions = List.replicate indices.Length Asc
                  Visible = true }))

    let fromIndexes =
        table.Indexes
        |> List.filter (fun index -> index.Unique && not (isPrimaryIndex index))
        |> List.choose (tryIndexKeyGroup table)

    Option.toList primary @ fromIndexes

/// A statement changing a unique secondary key can need a refreshed write view.
let internal mayChangeSecondaryUniqueKey (table: Table) (assigns: ColumnDef -> bool) =
    uniqueKeyGroups table
    |> List.exists (fun group ->
        not (group.Name.Equals("PRIMARY", StringComparison.OrdinalIgnoreCase))
        && (group.Indices |> List.exists (fun index ->
            let column = table.Columns.[index]
            column.Generated.IsSome || assigns column)))

let private secondaryKeyGroups (table: Table) : IndexKeyGroup list =
    table.Indexes
    |> List.filter (fun index -> index.Kind = BTree && not index.Unique)
    |> List.choose (tryIndexKeyGroup table)

let private indexKeyGroups table =
    uniqueKeyGroups table @ secondaryKeyGroups table

let private supportsRangeAccess group =
    group.Transforms |> List.forall Option.isNone
    && (indexesWholeColumns group || group.Indices.Length = 1)

let internal isIntegerKeyType = function
    | TTinyInt _ | TSmallInt _ | TMediumInt _ | TInt _ | TBigInt _ -> true
    | _ -> false

let private exactOrderedKeyColumn (column: ColumnDef) =
    match column.Type with
    | TDecimal _ -> true
    | kind -> isIntegerKeyType kind

let private extendOrderedSecondaryKey (columns: ColumnDef list) (primary: IndexKeyGroup option) group =
    match primary with
    | Some primary when not (group.Name.Equals("PRIMARY", StringComparison.OrdinalIgnoreCase))
                        && indexesWholeColumns group && indexesWholeColumns primary
                        && List.forall (fun index -> exactOrderedKeyColumn columns.[index]) group.Indices
                        && List.forall (fun index -> exactOrderedKeyColumn columns.[index]) primary.Indices ->
        // InnoDB appends the missing primary parts in their declared directions.
        let missing =
            List.zip primary.Indices primary.Directions
            |> List.filter (fun (index, _) -> not (List.contains index group.Indices))
        if missing.IsEmpty then group
        else
            { group with
                Indices = group.Indices @ List.map fst missing
                PrefixLengths = group.PrefixLengths @ List.replicate missing.Length None
                Transforms = group.Transforms @ List.replicate missing.Length None
                Directions = group.Directions @ List.map snd missing }
    | _ -> group

let private secondaryLockOrderName declared effective =
    if declared.Indices.Length = effective.Indices.Length then declared.Name
    else "\u0000SECONDARY_LOCK_ORDER\u0000" + declared.Name

let private maintainedOrderGroups columns groups =
    let primary = groups |> List.tryFind (fun group -> group.Name.Equals("PRIMARY", StringComparison.OrdinalIgnoreCase))
    groups |> List.collect (fun declared ->
        let effective = extendOrderedSecondaryKey columns primary declared
        if declared.Indices.Length = effective.Indices.Length then [ declared ]
        else
            // Ordinary scans keep the declared key's row-ID tie order.
            [ declared; { effective with Name = secondaryLockOrderName declared effective } ])

let private usesSecondaryOrder group =
    supportsRangeAccess group || supportsOrderedAccess group

let private rangeKeyGroups (table: Table) : IndexKeyGroup list =
    indexKeyGroups table |> List.filter supportsRangeAccess

let private orderedKeyGroups (table: Table) : IndexKeyGroup list =
    indexKeyGroups table |> List.filter supportsOrderedAccess

let private insertOrderKeyGroups (table: Table) : IndexKeyGroup list =
    let supportedColumn index =
        match table.Columns.[index].Type with
        | TTinyInt _ | TSmallInt _ | TMediumInt _ | TInt _ | TBigInt _ | TBool | TBit _ | TYear
        | TDecimal _ | TFloat _ | TDouble _ | TDate | TTime _ | TDateTime _ | TTimestamp _
        | TChar _ | TVarchar _ | TEnum _ | TSet _ -> true
        | _ -> false
    orderedKeyGroups table
    |> visibleGroups
    |> List.filter (fun group -> indexesWholeColumns group && List.forall supportedColumn group.Indices)

let orderedIndexKeyColumns (table: Table) : (string * string list) list =
    insertOrderKeyGroups table
    |> List.map (fun group ->
        group.Name, group.Indices |> List.map (fun index -> table.Columns.[index].Name))

type private FullTextKeyGroup =
    { Name: string
      Indices: int list
      Tokenizer: FullText.Tokenizer
      CollationSpec: Collation.Collation }

let private fullTextKeyGroups (table: Table) : FullTextKeyGroup list =
    table.Indexes
    |> List.choose (fun index ->
        match index.Kind with
        | FullTextIndex parser ->
            let tokenizer =
                FullText.tryTokenizer parser
                |> Option.defaultWith (fun () -> invalidOp "Unsupported stored full-text parser")
            let tokenizer =
                match tokenizer, table.FullTextIndexes |> Map.tryFind index.Name |> Option.map FullText.activeTokenizer with
                | FullText.Ngrams _, Some(FullText.Ngrams size) -> FullText.Ngrams size
                | _ -> tokenizer
            index.Columns
            |> traverse (resolveColumn table.Columns)
            |> Result.toOption
            |> Option.bind (function
                | [] -> None
                | first :: _ as indices ->
                    Some
                        { Name = index.Name
                          Indices = indices
                          Tokenizer = tokenizer
                          CollationSpec =
                            table.Columns.[first].Collation
                            |> Collation.findOrDefault })
        | _ -> None)

type private SpatialKeyGroup =
    { Name: string
      ColumnIndex: int
      Visible: bool
      Geography: SpatialReferenceSystems.SpatialReferenceSystem option }

let private declaredGeography (column: ColumnDef) =
    column.Srid
    |> Option.bind (int >> SpatialReferenceSystems.tryFind)
    |> Option.filter (fun referenceSystem -> referenceSystem.SemiMajorAxis.IsSome)

let private spatialKeyGroups (table: Table) : SpatialKeyGroup list =
    table.Indexes
    |> List.choose (fun index ->
        match index.Kind, index.Columns with
        | SpatialIndex, [ column ] ->
            resolveColumn table.Columns column
            |> Result.toOption
            |> Option.map (fun columnIndex ->
                { Name = index.Name
                  ColumnIndex = columnIndex
                  Visible = index.Visible
                  Geography = declaredGeography table.Columns.[columnIndex] })
        | _ -> None)

let private spatialEnvelopeAt (group: SpatialKeyGroup) (row: Value[]) =
    let envelope toBox bounds =
        bounds
        |> Option.map toBox
        |> Option.defaultValue SpatialIndex.Envelope.Empty
        |> Some

    match row.[group.ColumnIndex], group.Geography with
    | VGeometry geometry, Some referenceSystem ->
        if GeometryCoordinates.tryGeometryParameterDomainError geometry |> Option.isSome then
            Some SpatialIndex.Envelope.Invalid
        else
            GeometryOperations.geographicMbrBounds referenceSystem geometry
            |> envelope (fun bounds ->
                if GeometryOperations.geographicMbrIsNonEquatorialParallel bounds then SpatialIndex.Envelope.Parallel bounds
                else SpatialIndex.Envelope.Box bounds)
    | VGeometry geometry, None -> geometryBounds geometry |> envelope SpatialIndex.Envelope.Box
    | _ -> None

let private fullTextFields (indices: int list) (row: Value[]) =
    indices
    |> List.map (fun index -> Value.toText row.[index] |> Option.defaultValue "")

let internal enumOrdinal members label =
    members
    |> List.tryFindIndex (fun memberName -> String.Equals(memberName, label, StringComparison.OrdinalIgnoreCase))
    |> Option.map (fun index -> uint64 (index + 1))
    |> Option.defaultValue 0UL

let internal setBits members (labels: string) =
    let selected = labels.Split(',') |> Set.ofArray
    members
    |> List.indexed
    |> List.fold (fun bits (index, memberName) ->
        if selected.Contains memberName then bits ||| (1UL <<< index) else bits) 0UL

/// Stable equality key for values already coerced into a table column's
/// declared type. Strings use the same case-insensitive, PAD SPACE semantics
/// as Value.compare; every other same-typed value uses an exact encoding.
/// NULL has its own key; `encodeConstraintKey` omits it for MySQL UNIQUE
/// semantics.
let private encodeEqualityValues (columns: ColumnDef list) (indices: int list) (values: Value list) : string =
    let collationOf index =
        columns.[index].Collation
        |> Collation.findOrDefault

    let encode (index: int) value =
        match value with
        | VNull -> "N"
        | VInt value -> "I" + string value
        // Same "I" prefix as `VInt`: a `BIGINT UNSIGNED` key and a signed
        // one that hold the same number must land on the same key, or a
        // unique index would let both through as distinct rows.
        | VUInt value -> "I" + string (decimal value)
        | VBit(_, value) -> "I" + string (decimal value)
        | VTimestamp value -> "P" + string value.Ticks
        | VDouble value ->
            let normalized = if value = 0.0 then 0.0 else value
            "D" + normalized.ToString("R", CultureInfo.InvariantCulture)
        | VDecimal value -> "M" + value.ToString("G29", CultureInfo.InvariantCulture)
        // The column's own collation key — case/accent folding per the
        // declared COLLATE (utf8mb4_bin stays byte-distinct, a PAD SPACE
        // collation trims). Same rules as WHERE equality, so the index and
        // ordinary text comparison agrees with indexed equality. Cascaded
        // out-of-domain ENUM ordinals use a separate physical key below.
        | VString value -> "S" + (collationOf index).KeyOf value
        | VEnumOrdinal ordinal -> "R" + string ordinal
        | VEncodedString(charset, bytes) -> "S" + (collationOf index).KeyOf(Charset.decodeBytes charset bytes)
        | VBinaryLiteral value
        | VBytes value -> "B" + Convert.ToHexString value
        | VDate value -> "T" + string value.DayNumber
        | VDateTime value -> "V" + string value.Ticks
        | VTime value -> "H" + string (timeTicks value)
        | VZeroDate _
        | VZeroDateTime _ -> toWire value
        | VJson value -> "J" + value.TrimEnd(' ').ToUpperInvariant()
        | VGeometry value -> "G" + Convert.ToHexString(geometryToMySqlBinary value)

    List.map2 encode indices values
        |> List.map (fun value -> string value.Length + ":" + value)
        |> String.concat ""

let private encodeEqualityKey (columns: ColumnDef list) (indices: int list) (row: Value[]) : string =
    indices
    |> List.map (fun index -> row.[index])
    |> encodeEqualityValues columns indices

let private encodeConstraintKey (columns: ColumnDef list) (indices: int list) (row: Value[]) : string option =
    if indices |> List.exists (fun index -> row.[index] = VNull) then
        None
    else
        Some(encodeEqualityKey columns indices row)

let private reportIndexExpressionIssue indexName row code message =
    let shouldReport =
        match row, reportedIndexExpressions.Value with
        | Some values, Some reports ->
            match reports.TryGetValue values with
            | true, indexes -> indexes.Add indexName
            | false, _ ->
                reports.[values] <- HashSet([ indexName ])
                true
        | _ -> true

    match indexExpressionDiagnostics.Value with
    | IndexExpressionDiagnostics.Fail -> raise (IndexExpressionError(code, message))
    | IndexExpressionDiagnostics.Warn when shouldReport -> Diagnostics.warning code message
    | _ -> ()

let private projectIndexValue indexName row (column: ColumnDef) prefixLength transform value =
    let value =
        match transform, column.NumericDisplay with
        | (Some FirstByte | Some FirstCharacterCode | Some DecodedHex | Some Md5Digest | Some Sha1Digest), Some _ ->
            ColumnDisplay.renderStoredColumnValue column value
            |> Option.map VString
            |> Option.defaultValue VNull
        | _ -> value

    let encodeText =
        column.Charset
        |> Option.map Charset.encode
        |> Option.defaultValue Encoding.UTF8.GetBytes

    let transformed, truncated =
        try
            let indexedValue, outOfRange = FunctionalIndex.prepareIndexValue column.Type transform value
            if outOfRange then
                reportIndexExpressionIssue
                    indexName
                    row
                    3752
                    (sprintf
                        "Value is out of range for functional index '%s' at row %d"
                        indexName
                        (Diagnostics.currentRowNumber ()))
            let textEquals = (Collation.findOrDefault column.Collation).Equals
            FunctionalIndex.projectValueWithStatusUsing textEquals encodeText transform indexedValue
        with
        | FunctionalIndex.IntegerFallbackIndexValueOutOfRange ->
            let message =
                sprintf
                    "Value is out of range for functional index '%s' at row %d"
                    indexName
                    (Diagnostics.currentRowNumber ())
            raise (IndexExpressionError(3752, message))
        | FunctionalIndex.InvalidLogarithmArgument ->
            raise (IndexExpressionError(3020, "Invalid argument for logarithm"))
        | FunctionalIndex.DoubleOutOfRange functionName ->
            let rec failingCall = function
                | FuncCall(name, [ argument ]) as expression ->
                    match failingCall argument with
                    | Some inner -> Some inner
                    | None when name.Equals(functionName, StringComparison.OrdinalIgnoreCase) -> Some expression
                    | None -> None
                | _ -> None
            let expression =
                match transform with
                | Some(Expression expression) ->
                    expression |> failingCall |> Option.defaultValue expression |> SqlText.expression
                | _ -> sprintf "%s(%s)" (functionName.ToLowerInvariant()) (SqlText.quoteIdentifier column.Name)
            raise (IndexExpressionError(1690, sprintf "DOUBLE value is out of range in '%s'" expression))
        | SignedOutOfRange ->
            let expression =
                transform
                |> Option.bind FunctionalIndex.tryBuiltinName
                |> Option.defaultValue "expression"
                |> fun name -> sprintf "%s(%s)" (name.ToLowerInvariant()) (SqlText.quoteIdentifier column.Name)

            raise (IndexExpressionError(1690, sprintf "BIGINT value is out of range in '%s'" expression))

    let decodesHex =
        match transform with
        | Some DecodedHex -> true
        | Some(Expression expression) ->
            FunctionalIndex.tryPhysicalExpression expression
            |> Option.exists (fun physical -> physical.Calls |> List.exists (snd >> (=) DecodedHex))
        | _ -> false

    if decodesHex && value <> VNull && transformed = VNull then
        let message = sprintf "Incorrect string value: '%s' for function unhex" (SqlText.quoteIdentifier column.Name)
        reportIndexExpressionIssue indexName row 1411 message

    truncated
    |> Option.iter (fun _ ->
        let rowNumber = Diagnostics.currentRowNumber ()
        let message = sprintf "Data truncated for functional index '%s' at row %d" indexName rowNumber
        reportIndexExpressionIssue indexName row 3751 message)

    match prefixLength, transformed with
    | Some length, VString text -> VString(truncateRunes length text |> Option.defaultValue text)
    | Some length, VBytes bytes -> VBytes(Array.truncate length bytes)
    | _ -> transformed

let private indexValues (columns: ColumnDef list) (group: IndexKeyGroup) (row: Value[]) =
    List.map3
        (fun index prefixLength transform ->
            match projectIndexValue group.Name (Some row) columns.[index] prefixLength transform row.[index] with
            // Primary seeks and unique locks both use the decoded text's collation.
            | VEncodedString(charset, bytes) when group.Name = "PRIMARY" -> VString(Charset.decodeBytes charset bytes)
            | value -> value)
        group.Indices
        group.PrefixLengths
        group.Transforms

let private encodeIndexKey (columns: ColumnDef list) (group: IndexKeyGroup) (row: Value[]) : string =
    row
    |> indexValues columns group
    |> encodeEqualityValues columns group.Indices

let private captureTableStatistics (now: DateTime) (table: Table) : TableStatistics =
    let cardinality (group: IndexKeyGroup) =
        let indices = List.toArray group.Indices
        let distinct = Array.init indices.Length (fun _ -> HashSet<string>(StringComparer.Ordinal))

        for row in table.RowsArray do
            let values = indexValues table.Columns group row |> List.toArray

            for prefix in 1 .. indices.Length do
                let key =
                    encodeEqualityValues
                        table.Columns
                        (indices.[.. prefix - 1] |> Array.toList)
                        (values.[.. prefix - 1] |> Array.toList)
                distinct.[prefix - 1].Add key |> ignore

        distinct |> Array.map _.Count |> Array.toList

    let btree = indexKeyGroups table |> List.map (fun group -> group.Name, cardinality group) |> Map.ofList
    let cardinalities =
        table.Indexes
        |> List.fold (fun known index ->
            if Map.containsKey index.Name known then known
            else Map.add index.Name (List.replicate index.KeyColumns.Length table.RowsArray.Count) known) btree

    { RowEstimate = table.RowsArray.Count
      RefreshedAt = now
      IndexCardinality = cardinalities }

let private encodeUniqueKey (columns: ColumnDef list) (group: IndexKeyGroup) (row: Value[]) : string option =
    let values = indexValues columns group row
    if values |> List.contains VNull then
        None
    else
        Some(encodeEqualityValues columns group.Indices values)

let private uniqueKeyLockName (group: IndexKeyGroup) key = group.Name + "\u0000" + key

// A covering scan reads the secondary record, not the clustered payload.
// The stable row id distinguishes equal keys, including NULLs and duplicates.
let private secondaryRecordKey name rowId =
    "\u0000SECONDARY_RECORD\u0000" + name + "\u0000" + string (RowId.value rowId)

let internal secondaryRecordKeys name rowIds =
    if String.Equals(name, "PRIMARY", StringComparison.OrdinalIgnoreCase) then []
    else List.map (secondaryRecordKey name) rowIds

let private secondaryOrderPrefix name = "ORDERED\u0000" + name + "\u0000"

let private secondaryOrderLockName (group: IndexKeyGroup) key primaryKey =
    // Identical nonunique index values still represent independent writer claims.
    let primarySuffix = primaryKey |> Option.map (fun key -> "\u0000" + key) |> Option.defaultValue ""
    secondaryOrderPrefix group.Name + key + primarySuffix + "\u0000" + Guid.NewGuid().ToString("N")

type WriteLockTargets =
    { RowIds: RowId list
      Keys: string list }

type private InsertConflictAction =
    | CheckDuplicate
    | UpdateDuplicate
    | ReplaceDuplicates of canKeepRow: Lazy<bool>

let private insertionLockTargets
    action
    (conflictUnavailable: Table -> string -> bool)
    (store: Store)
    (dbName: string)
    (tableName: string)
    (columns: string list option)
    (rows: Value option list list)
    : WriteLockTargets option =
    let findInTable table =
        let indices =
            match columns with
            | None -> Some [ 0 .. table.Columns.Length - 1 ]
            | Some names -> names |> traverse (resolveColumn table.Columns) |> Result.toOption

        indices
        |> Option.bind (fun indices ->
            if rows |> List.exists (fun row -> row.Length <> indices.Length) then
                None
            else
                let omittedKeyValues =
                    table.Columns
                    |> List.map (fun column ->
                        if column.Generated.IsSome || column.AutoIncrement then
                            None
                        else
                            match column.Default with
                            | Some(DConst value) -> Some value
                            | None when column.Nullable -> Some VNull
                            | _ -> None)
                    |> Array.ofList

                let isPrimary name = String.Equals("PRIMARY", name, StringComparison.OrdinalIgnoreCase)
                let existing (groupName, key, _) =
                    table.UniqueIndex
                    |> Map.tryFind groupName
                    |> Option.bind (Map.tryFind key)

                let groups = uniqueKeyGroups table
                let orderGroups =
                    insertOrderKeyGroups table |> List.filter (fun group ->
                        not (isPrimary group.Name)
                        || group.Indices |> List.exists (fun index ->
                            match table.Columns.[index].Type with
                            | TEnum _ | TSet _ -> true
                            | _ -> false))

                // A conflict on the last unique key can be handled in place.
                // Only an unchanged primary key can preserve the secondary suffix.
                let retainedRow keys =
                    match action, groups, keys with
                    | ReplaceDuplicates canKeep, [ primary ], [ key ] when isPrimary primary.Name ->
                        existing key
                        |> Option.filter (fun _ -> canKeep.Value)
                        |> Option.bind table.RowsArray.TryFind
                    | _ -> None

                let orderValue index value =
                    match table.Columns.[index].Type, value with
                    | TEnum members, VString label -> VEnumOrdinal(enumOrdinal members label)
                    | TSet members, VString labels -> VUInt(setBits members labels)
                    | _ -> value

                let orderClaims keyParts keys =
                    let primaryKey = keys |> List.tryPick (fun (name, key, _) -> if isPrimary name then Some key else None)
                    let retained = retainedRow keys
                    let displaced =
                        match action with
                        | ReplaceDuplicates _ -> keys |> List.choose existing |> List.distinct
                        | _ -> []
                    let unchanged indices values =
                        retained |> Option.exists (fun row ->
                            List.forall2 (fun index value -> row.[index] = value) indices values)
                    orderGroups |> List.collect (fun group ->
                        match keyParts group with
                        | Ok(Some values) when not (unchanged group.Indices values) ->
                            let ordered = List.map2 orderValue group.Indices values
                            let encoded = encodeEqualityValues table.Columns group.Indices ordered
                            if isPrimary group.Name then [ "ORDERED\u0000PRIMARY\u0000" + encoded ]
                            else secondaryOrderLockName group encoded primaryKey :: secondaryRecordKeys group.Name displaced
                        | _ -> [])

                let encodeRow values =
                    let provided = List.zip indices values |> Map.ofList
                    let keyValue index =
                        match Map.tryFind index provided with
                        | Some(Some value) ->
                            Diagnostics.suppress (fun () -> coerceValueWithMode (temporalCoercionMode store) table.Columns.[index] value)
                            |> Result.map Some
                        | _ -> Ok omittedKeyValues.[index]

                    let keyParts (group: IndexKeyGroup) =
                        group.Indices |> traverse keyValue |> Result.map tryAllSome
                    let uniqueKey group =
                        keyParts group |> Result.map (Option.bind (fun parts ->
                            let candidate = Array.create table.Columns.Length VNull
                            List.iter2 (fun index value -> candidate.[index] <- value) group.Indices parts
                            encodeUniqueKey table.Columns group candidate
                            |> Option.map (fun key -> group.Name, key, uniqueKeyLockName group key)))

                    groups |> traverse uniqueKey |> Result.map (fun results ->
                        let keys = List.choose id results
                        // A duplicate INSERT reaches the existing record before
                        // it can insert a secondary entry.
                        match action with
                        | CheckDuplicate | UpdateDuplicate when List.exists (existing >> Option.isSome) keys -> keys, []
                        | _ -> keys, orderClaims keyParts keys)

                rows
                |> traverse encodeRow
                |> Result.toOption
                |> Option.map (fun encodedRows ->
                    let encodedKeys = encodedRows |> List.collect fst |> List.distinct
                    let orderedKeys = encodedRows |> List.collect snd
                    let unavailable = lazy (conflictUnavailable table)
                    let matchingRow ((name, _, _) as key) =
                        existing key |> Option.map (fun rowId -> name, rowId)
                    let conflicts keys =
                        match action with
                        | CheckDuplicate ->
                            keys
                            |> List.tryPick (fun ((name, _, _) as key) -> if isPrimary name then matchingRow key else None)
                            |> Option.toList
                        | UpdateDuplicate -> keys |> List.tryPick matchingRow |> Option.toList
                        | ReplaceDuplicates _ -> keys |> List.choose matchingRow |> List.distinctBy snd
                    let rowIds =
                        encodedRows
                        |> List.collect (fst >> conflicts)
                        // A clustered duplicate still waits on the clustered
                        // row. A secondary conflict can reject the access once
                        // its key is stable, before locking the existing row.
                        |> List.choose (fun (name, rowId) ->
                            if isPrimary name || not (unavailable.Value name) then Some rowId else None)
                        |> List.distinct

                    { RowIds = rowIds
                      Keys = (encodedKeys |> List.map (fun (_, _, lockKey) -> lockKey)) @ orderedKeys }))

    match store.Databases.TryGetValue dbName with
    | true, slot -> tryGetTable dbName slot.Value tableName |> Result.toOption |> Option.bind findInTable
    | false, _ -> None

let private constraintLookup columns indices rows =
    let lookup = HashSet<string>(StringComparer.Ordinal)

    for row in rows do
        encodeConstraintKey columns indices row |> Option.iter (lookup.Add >> ignore)

    lookup

/// `table.UniqueIndex` recomputed from scratch against its current `Rows` —
/// the one full-scan rebuild this index still needs, used only at
/// structural boundaries (`createTable`, `truncate`, `alterTable` — column
/// positions may have shifted — and `Persistence`'s replay/snapshot-load,
/// which write `Rows` directly, bypassing every checked path below that
/// otherwise maintains the index incrementally).
let private rebuildUniqueIndexWith collect (table: Table) : Map<string, Map<string, RowId>> =
    uniqueKeyGroups table
    |> List.map (fun group ->
        let inner =
            table.RowsArray.Indexed
            |> Seq.choose (fun (rowId, row) -> encodeUniqueKey table.Columns group row |> Option.map (fun key -> key, rowId))
            |> collect

        group.Name, inner)
    |> Map.ofList

let private rebuildUniqueIndex table = rebuildUniqueIndexWith Map.ofSeq table

let private rebuildSecondaryIndex (table: Table) : Map<string, Map<string, Set<RowId>>> =
    secondaryKeyGroups table
    |> List.map (fun group ->
        let buckets = Dictionary<string, Set<RowId>>(StringComparer.Ordinal)

        for rowId, row in table.RowsArray.Indexed do
            let key = encodeIndexKey table.Columns group row
            let known, rows = buckets.TryGetValue key
            buckets.[key] <- if known then Set.add rowId rows else Set.singleton rowId

        group.Name, buckets |> Seq.map (|KeyValue|) |> Map.ofSeq)
    |> Map.ofList

let private rebuildSecondaryOrder (table: Table) : SecondaryOrder =
    indexKeyGroups table
    |> maintainedOrderGroups table.Columns
    |> List.filter usesSecondaryOrder
    |> List.map (fun group ->
        let collations = group.Indices |> List.map (fun index -> table.Columns.[index].Collation)

        // One sort is much cheaper than an immutable insertion per row.
        let entries =
            table.RowsArray.Indexed
            |> Seq.map (fun (rowId, row) ->
                { CollationNames = collations
                  Directions = group.Directions
                  Values = indexValues table.Columns group row
                  RowId = rowId })
            |> ImmutableSortedSet.CreateRange

        group.Name, entries)
    |> Map.ofList

let private buildFullTextIndexesWithStopwords stopwordsFor rulesFor (table: Table) : FullTextIndexes =
    fullTextKeyGroups table
    |> List.map (fun group ->
        let rules = FullText.indexingRules group.Tokenizer (stopwordsFor group.Name)
        group.Name,
        (table.RowsArray.Indexed
         |> Seq.map (fun (rowId, row) ->
             let documentRules = rulesFor group.Name rowId rules
             rowId, documentRules, fullTextFields group.Indices row)
         |> FullText.buildIndexWithDocumentSettings rules group.CollationSpec
         |> FullText.flushPostings
         |> FullText.withStopwordSource (table.FullTextIndexes |> Map.tryFind group.Name |> Option.bind FullText.stopwordSource)))
    |> Map.ofList

let private buildFullTextIndexes rulesFor table =
    let stopwordsFor name =
        table.FullTextIndexes |> Map.tryFind name |> Option.map (FullText.storedRules >> _.Stopwords)
        |> Option.defaultValue FullText.StopwordPolicy.BuiltIn
    buildFullTextIndexesWithStopwords stopwordsFor rulesFor table
    |> Map.map (fun name index ->
        table.FullTextIndexes |> Map.tryFind name
        |> Option.map (fun source -> FullText.withStopwordStateFrom source index)
        |> Option.defaultValue index)

let private rebuildFullTextIndexes table =
    buildFullTextIndexes (fun _ _ rules -> rules) table

let internal restoreFullTextIndexesWithRules stopwords (documents: Map<string, Map<RowId, FullText.IndexingRules>>) table =
    let rulesFor name rowId fallback =
        documents |> Map.tryFind name |> Option.bind (Map.tryFind rowId) |> Option.defaultValue fallback
    let stopwordsFor name = Map.tryFind name stopwords |> Option.defaultValue FullText.StopwordPolicy.BuiltIn
    buildFullTextIndexesWithStopwords stopwordsFor rulesFor table

let private documentRulesFrom (source: Table) sourceRowIds indexName rowId fallback =
    let sourceRowId = sourceRowIds |> Map.tryFind rowId |> Option.defaultValue rowId
    source.FullTextIndexes
    |> Map.tryFind indexName
    |> Option.bind (FullText.documentRules sourceRowId)
    |> Option.defaultValue fallback

let private rebuildSpatialIndexes (table: Table) : SpatialIndexes =
    spatialKeyGroups table
    |> List.map (fun group ->
        let index =
            table.RowsArray.Indexed
            |> Seq.fold
                (fun index (rowId, row) ->
                    spatialEnvelopeAt group row
                    |> Option.fold (fun index envelope -> SpatialIndex.addEnvelope rowId envelope index) index)
                SpatialIndex.empty

        group.Name, index)
    |> Map.ofList

/// Bumped once per `reindexTable` call — the full-scan rebuild it wraps is
/// the O(table size) cost a replay must pay a constant number of times, not
/// once per replayed event. `AsyncLocal`, not a plain mutable: Expecto runs
/// tests in parallel, each
/// on its own async flow, so a test that increments this only sees its own
/// count instead of racing every other test's `createTable`/`truncate`/WAL
/// replay in the suite. Lets a test assert "reindexed a constant number of
/// times", not race a wall-clock threshold under machine load.
let private reindexCallCountLocal = System.Threading.AsyncLocal<int>()

let reindexCallCount () = reindexCallCountLocal.Value

let internal reindexTableWithFullTextIndexes fullTextIndexes (table: Table) : Table =
    reindexCallCountLocal.Value <- reindexCallCountLocal.Value + 1
    { table with
        UniqueIndex = rebuildUniqueIndex table
        SecondaryIndex = rebuildSecondaryIndex table
        SecondaryOrder = withoutIndexExpressionDiagnostics (fun () -> rebuildSecondaryOrder table)
        FullTextIndexes = fullTextIndexes
        SpatialIndexes = rebuildSpatialIndexes table }

/// Builds the key indexes of a recovered table, whose other indexes replay kept.
let internal withRowIndexes (table: Table) : Table =
    reindexCallCountLocal.Value <- reindexCallCountLocal.Value + 1

    // Startup has no other work to compete with, and the builds are independent.
    let lookups = Tasks.Task.Run(fun () -> rebuildUniqueIndex table, rebuildSecondaryIndex table)
    let ordered = withoutIndexExpressionDiagnostics (fun () -> rebuildSecondaryOrder table)
    let unique, secondary = lookups.GetAwaiter().GetResult()

    { table with
        UniqueIndex = unique
        SecondaryIndex = secondary
        SecondaryOrder = ordered }

/// Attaches the indexes that replay maintains and leaves the key indexes for
/// `indexRecoveredStore`, which builds each of them once.
let internal withRecoveredFullTextIndexes fullTextIndexes (table: Table) : Table =
    { table with
        FullTextIndexes = fullTextIndexes
        SpatialIndexes = rebuildSpatialIndexes table }

/// Rebuilds all indexes from the current rows and definitions.
let reindexTable (table: Table) : Table =
    reindexTableWithFullTextIndexes (rebuildFullTextIndexes table) table

let private withTableNgramTokenSize size table =
    { table with FullTextIndexes = table.FullTextIndexes |> Map.map (fun _ index -> FullText.withNgramTokenSize size index) }

let private withTableWordLengths lengths table =
    { table with FullTextIndexes = table.FullTextIndexes |> Map.map (fun _ index -> FullText.withWordLengths lengths index) }

let private reindexTableWithFullTextSettings size lengths (settings: FullText.StopwordSettings) table =
    let rulesFor _ _ (rules: FullText.IndexingRules) =
        let tokenizer =
            match rules.Tokenizer with
            | FullText.Words _ -> FullText.Words lengths
            | FullText.Ngrams _ -> FullText.Ngrams size
        FullText.rulesForBulkBuild { rules with Tokenizer = tokenizer }
    let indexes =
        buildFullTextIndexesWithStopwords (fun _ -> settings.Policy) rulesFor table
        |> Map.map (fun _ index -> index |> FullText.withNgramTokenSize size |> FullText.withWordLengths lengths |> FullText.withStopwordSource settings.Source)
    reindexTableWithFullTextIndexes indexes table

let internal deferFullTextStopwordReload (store: Store) =
    let catalog =
        store.Catalog |> Map.map (fun _ database ->
            database |> Map.map (fun _ table ->
                let sources =
                    table.FullTextIndexes |> Map.toSeq
                    |> Seq.choose (snd >> FullText.stopwordSource)
                    |> Seq.distinct
                    |> Seq.map (fun source -> source, lazy (resolveFullTextStopwords store (Some source)).Policy)
                    |> Map.ofSeq
                let indexes = table.FullTextIndexes |> Map.map (fun _ index ->
                    match FullText.stopwordSource index with
                    | None -> index
                    | Some source -> FullText.deferStopwords sources.[source] index)
                { table with FullTextIndexes = indexes }))
    setCatalog store catalog

let private sameTableSchema (left: Table) (right: Table) =
    left.OriginalName = right.OriginalName
    && left.SchemaRevision = right.SchemaRevision
    && left.Columns = right.Columns
    && left.Indexes = right.Indexes
    && left.ForeignKeys = right.ForeignKeys
    && left.TableCharset = right.TableCharset
    && left.TableCollation = right.TableCollation
    && left.TableComment = right.TableComment
    && left.Partitioning = right.Partitioning
    && left.CreateTime = right.CreateTime

let private updateNamedGroup name update groups =
    let group = groups |> Map.find name |> update
    Map.add name group groups

let private rowKeyUnchanged (group: IndexKeyGroup) removed added keyOf =
    // Rewritten rows keep the stored value of every column they do not assign.
    let sharesKeyValues (before: Value[]) (after: Value[]) =
        group.Transforms |> List.forall Option.isNone
        && group.Indices |> List.forall (fun index -> obj.ReferenceEquals(before.[index], after.[index]))

    match removed, added with
    | Some(removedId: RowId, before), Some(addedId, after) ->
        removedId = addedId
        && (sharesKeyValues before after
            || withoutIndexExpressionDiagnostics (fun () -> keyOf before) = keyOf after)
    | _ -> false

let private reindexUniqueRow columns (uniqueGroups: IndexKeyGroup list) removed added uniqueIndex =
    let updateUniqueGroup (keyGroup: IndexKeyGroup) group =
        if rowKeyUnchanged keyGroup removed added (encodeUniqueKey columns keyGroup) then
            group
        else
            let group =
                removed
                |> Option.fold
                    (fun entries (rowId, row) ->
                        // A row changed earlier in the same event can already hold this key.
                        withoutIndexExpressionDiagnostics (fun () -> encodeUniqueKey columns keyGroup row)
                        |> Option.filter (fun key -> Map.tryFind key entries = Some rowId)
                        |> Option.fold (fun current key -> Map.remove key current) entries)
                    group

            added
            |> Option.fold
                (fun entries (rowId, row) ->
                    encodeUniqueKey columns keyGroup row
                    |> Option.fold (fun current key -> Map.add key rowId current) entries)
                group

    uniqueGroups
    |> List.fold (fun indexes keyGroup -> updateNamedGroup keyGroup.Name (updateUniqueGroup keyGroup) indexes) uniqueIndex

let private reindexRow
    (columns: ColumnDef list)
    (uniqueGroups: IndexKeyGroup list)
    (secondaryGroups: IndexKeyGroup list)
    (removed: (RowId * Value[]) option)
    (added: (RowId * Value[]) option)
    (uniqueIndex: Map<string, Map<string, RowId>>)
    (secondaryIndex: Map<string, Map<string, Set<RowId>>>)
    (secondaryOrder: SecondaryOrder)
    : Map<string, Map<string, RowId>> * Map<string, Map<string, Set<RowId>>> * SecondaryOrder =
    let uniqueIndex = reindexUniqueRow columns uniqueGroups removed added uniqueIndex

    let removeSecondaryRow (keyGroup: IndexKeyGroup) buckets (rowId, row) =
        let key = withoutIndexExpressionDiagnostics (fun () -> encodeIndexKey columns keyGroup row)

        match Map.tryFind key buckets with
        | None -> buckets
        | Some rows ->
            match Set.remove rowId rows with
            | remaining when remaining.IsEmpty -> Map.remove key buckets
            | remaining -> Map.add key remaining buckets

    let addSecondaryRow (keyGroup: IndexKeyGroup) buckets (rowId, row) =
        let key = encodeIndexKey columns keyGroup row
        let rows = buckets |> Map.tryFind key |> Option.defaultValue Set.empty
        Map.add key (Set.add rowId rows) buckets

    let updateSecondaryGroup (keyGroup: IndexKeyGroup) buckets =
        if rowKeyUnchanged keyGroup removed added (encodeIndexKey columns keyGroup) then
            buckets
        else
            let buckets = removed |> Option.fold (removeSecondaryRow keyGroup) buckets
            added |> Option.fold (addSecondaryRow keyGroup) buckets

    let secondaryIndex =
        secondaryGroups
        |> List.fold (fun indexes keyGroup -> updateNamedGroup keyGroup.Name (updateSecondaryGroup keyGroup) indexes) secondaryIndex

    let orderedEntry (keyGroup: IndexKeyGroup) rowId (row: Value[]) =
        { CollationNames = keyGroup.Indices |> List.map (fun index -> columns.[index].Collation)
          Directions = keyGroup.Directions
          Values = indexValues columns keyGroup row
          RowId = rowId }

    let updateOrderedGroup (keyGroup: IndexKeyGroup) entries =
        if rowKeyUnchanged keyGroup removed added (indexValues columns keyGroup) then
            entries
        else
            let entries =
                removed
                |> Option.fold
                    (fun (current: ImmutableSortedSet<SecondaryOrderEntry>) (rowId, row) ->
                        current.Remove(orderedEntry keyGroup rowId row))
                    entries

            added
            |> Option.fold
                (fun (current: ImmutableSortedSet<SecondaryOrderEntry>) (rowId, row) ->
                    current.Add(orderedEntry keyGroup rowId row))
                entries

    let secondaryOrder =
        withoutIndexExpressionDiagnostics (fun () ->
            uniqueGroups @ secondaryGroups
            |> maintainedOrderGroups columns
            |> List.filter usesSecondaryOrder
            |> List.fold (fun indexes keyGroup -> updateNamedGroup keyGroup.Name (updateOrderedGroup keyGroup) indexes) secondaryOrder)

    uniqueIndex, secondaryIndex, secondaryOrder

/// Adds the rows of one statement to the secondary indexes together. Buckets
/// are rewritten once per key and ordered nodes are copied once per batch.
let private indexAddedRows
    (columns: ColumnDef list)
    (uniqueGroups: IndexKeyGroup list)
    (secondaryGroups: IndexKeyGroup list)
    (added: (RowId * Value[]) list)
    (secondaryIndex: Map<string, Map<string, Set<RowId>>>)
    (secondaryOrder: SecondaryOrder)
    : Map<string, Map<string, Set<RowId>>> * SecondaryOrder =
    let addToBuckets (group: IndexKeyGroup) buckets =
        let changed = Dictionary<string, Set<RowId>>(StringComparer.Ordinal)

        for rowId, row in added do
            let key = encodeIndexKey columns group row
            let rows =
                match changed.TryGetValue key with
                | true, rows -> rows
                | _ -> Map.tryFind key buckets |> Option.defaultValue Set.empty
            changed.[key] <- Set.add rowId rows

        changed |> Seq.fold (fun buckets (KeyValue(key, rows)) -> Map.add key rows buckets) buckets

    let addToOrder (group: IndexKeyGroup) (entries: ImmutableSortedSet<SecondaryOrderEntry>) =
        let collations = group.Indices |> List.map (fun index -> columns.[index].Collation)
        let builder = entries.ToBuilder()

        for rowId, row in added do
            builder.Add
                { CollationNames = collations
                  Directions = group.Directions
                  Values = indexValues columns group row
                  RowId = rowId }
            |> ignore

        builder.ToImmutable()

    let update change indexes (group: IndexKeyGroup) = updateNamedGroup group.Name (change group) indexes

    secondaryGroups |> List.fold (update addToBuckets) secondaryIndex,
    uniqueGroups @ secondaryGroups
    |> maintainedOrderGroups columns
    |> List.filter usesSecondaryOrder
    |> List.fold (update addToOrder) secondaryOrder

let private publishRowsWithDocumentRules rulesFor (before: Table) (after: Table) : Table =
    let compactedRows = after.RowsArray.CompactIfNeeded()

    let after =
        if obj.ReferenceEquals(compactedRows, after.RowsArray) then
            after
        else
            { after with RowsArray = compactedRows }

    let schemaUnchanged = before.Indexes = after.Indexes && before.Columns = after.Columns
    let fullTextGroups = if schemaUnchanged then fullTextKeyGroups after else []
    let spatialGroups = if schemaUnchanged then spatialKeyGroups after else []

    if not schemaUnchanged then
        { after with
            FullTextIndexes = buildFullTextIndexes rulesFor after
            SpatialIndexes = rebuildSpatialIndexes after }
    elif fullTextGroups.IsEmpty && spatialGroups.IsEmpty then
        { after with
            FullTextIndexes = before.FullTextIndexes
            SpatialIndexes = before.SpatialIndexes }
    else
        let changes = after.RowsArray.ChangesFrom before.RowsArray |> Array.ofSeq

        let indexes =
            fullTextGroups
            |> List.fold
                (fun indexes group ->
                    let update index (rowId, removed: Value[] option, added: Value[] option) =
                        let changed =
                            match removed, added with
                            | Some left, Some right -> group.Indices |> List.exists (fun column -> left.[column] <> right.[column])
                            | _ -> true

                        if not changed then
                            index
                        else
                            index
                            |> fun current -> removed |> Option.fold (fun current _ -> FullText.removeDocument rowId current) current
                            |> fun current ->
                                added |> Option.fold (fun current row ->
                                    let fallback = FullText.activeRules current |> FullText.rulesForDocumentWrite
                                    let rules = rulesFor group.Name rowId fallback
                                    FullText.addDocumentFieldsWithRules rules rowId (fullTextFields group.Indices row) current) current

                    let index = changes |> Array.fold update (Map.find group.Name indexes)
                    Map.add group.Name index indexes)
                before.FullTextIndexes

        let spatialIndexes =
            spatialGroups
            |> List.fold
                (fun indexes group ->
                    let update index (rowId, removed: Value[] option, added: Value[] option) =
                        let before = removed |> Option.bind (spatialEnvelopeAt group)
                        let after = added |> Option.bind (spatialEnvelopeAt group)
                        if before = after then index
                        else
                            match after with
                            | Some envelope -> SpatialIndex.addEnvelope rowId envelope index
                            | None -> SpatialIndex.remove rowId index

                    let index = changes |> Array.fold update (Map.find group.Name indexes)
                    Map.add group.Name index indexes)
                before.SpatialIndexes

        { after with
            FullTextIndexes = indexes
            SpatialIndexes = spatialIndexes }

let private publishRows before after =
    publishRowsWithDocumentRules (fun _ _ rules -> rules) before after

let private mergeFullTextDocuments sourceRowIds (baseline: Table) (source: Table) (live: Table) (target: Table) =
    let targetRowIds = sourceRowIds |> Map.toSeq |> Seq.map (fun (targetId, sourceId) -> sourceId, targetId) |> Map.ofSeq
    let indexes =
        target.FullTextIndexes
        |> Map.map (fun name index ->
            let original = live.FullTextIndexes.[name]
            FullText.mergeDocuments targetRowIds baseline.FullTextIndexes.[name] source.FullTextIndexes.[name] original index
            |> FullText.publishCachedTerms original)
    { target with FullTextIndexes = indexes }

let private mergeRowChanges dbName (baseTable: Table) (batchTable: Table) (liveTable: Table) changes =
    let changes = Seq.toArray changes
    let released = if changes.Length > 1 then Array.zeroCreate changes.Length else Array.empty
    let conflict () = raise (LockWaitTimeout dbName)
    let rows = liveTable.RowsArray.ToBuilder()
    let uniqueGroups = uniqueKeyGroups liveTable
    let secondaryGroups = secondaryKeyGroups liveTable
    let mutable uniqueIndex = liveTable.UniqueIndex
    let mutable secondaryIndex = liveTable.SecondaryIndex
    let mutable secondaryOrder = liveTable.SecondaryOrder
    let mutable sourceRowIds = Map.empty

    let collides rowId row =
        uniqueGroups
        |> List.exists (fun group ->
            match encodeUniqueKey liveTable.Columns group row with
            | Some key -> Map.tryFind key uniqueIndex.[group.Name] |> Option.exists ((<>) rowId)
            | None -> false)

    let publish removed added =
        let updatedUnique, updatedSecondary, updatedOrder =
            reindexRow liveTable.Columns uniqueGroups secondaryGroups removed added uniqueIndex secondaryIndex secondaryOrder

        uniqueIndex <- updatedUnique
        secondaryIndex <- updatedSecondary
        secondaryOrder <- updatedOrder

    let existingRow rowId before =
        if liveTable.RowsArray.TryFind rowId = Some before then Some(rowId, before)
        else conflict ()

    let releasesUniqueKey (before: Value[]) = function
        | None -> not uniqueGroups.IsEmpty
        | Some(after: Value[]) ->
            uniqueGroups |> List.exists (fun group -> group.Indices |> List.exists (fun i -> before.[i] <> after.[i]))

    // Several staged writes can transfer or swap keys. Release their old
    // index entries before adding the final images in physical row order.
    for iteration in 0 .. released.Length - 1 do
        Limits.checkQueryCancellation iteration
        let rowId, before, after = changes.[iteration]
        match before with
        | Some row when releasesUniqueKey row after ->
            publish (existingRow rowId row) None
            released.[iteration] <- true
        | _ -> ()

    for iteration in 0 .. changes.Length - 1 do
        Limits.checkQueryCancellation iteration
        let rowId, before, after = changes.[iteration]
        let removed =
            if released.Length > 0 && released.[iteration] then None
            else before |> Option.bind (existingRow rowId)

        match before, after with
        | Some _, Some row ->
            if collides rowId row then conflict ()
            rows.[rowId] <- row
            publish removed (Some(rowId, row))
        | Some _, None ->
            rows.Remove rowId |> ignore
            if removed.IsSome then publish removed None
        | None, Some row ->
            let addedId = rows.Add row
            if collides addedId row then conflict ()
            if addedId <> rowId && not batchTable.FullTextIndexes.IsEmpty then
                sourceRowIds <- Map.add addedId rowId sourceRowIds
            publish None (Some(addedId, row))
        | None, None -> ()

    publishRowsWithDocumentRules (documentRulesFrom batchTable sourceRowIds) liveTable
        { liveTable with
            RowsArray = rows.DrainToImmutable()
            NextAutoId = max liveTable.NextAutoId batchTable.NextAutoId
            UniqueIndex = uniqueIndex
            SecondaryIndex = secondaryIndex
            SecondaryOrder = secondaryOrder }
    |> mergeFullTextDocuments sourceRowIds baseTable batchTable liveTable

let private mergeRows dbName (baseTable: Table) (batchTable: Table) liveTable =
    mergeRowChanges dbName baseTable batchTable liveTable (batchTable.RowsArray.ChangesFrom baseTable.RowsArray)

let private overlayConsistentRows (pinned: Table) (baseline: Table) (working: Table) =
    let primary = uniqueKeyGroups pinned |> List.tryFind (fun group -> group.Name = "PRIMARY")
    let pinnedId rowId row =
        match primary with
        | Some key ->
            encodeUniqueKey pinned.Columns key row
            |> Option.bind (fun encoded -> Map.find key.Name pinned.UniqueIndex |> Map.tryFind encoded)
        | None -> pinned.RowsArray.TryFind rowId |> Option.map (fun _ -> rowId)

    let changes = working.RowsArray.ChangesFrom baseline.RowsArray |> Seq.toArray
    if changes.Length = 0 then pinned
    else
        let rows = pinned.RowsArray.ToBuilder()
        let writes =
            changes |> Array.choose (fun (rowId, before, after) ->
                after |> Option.map (fun row ->
                    let replaces = if primary.IsSome || before.IsSome then pinnedId rowId row else None
                    rowId, replaces, row))
        let overwritten = writes |> Array.choose (fun (_, replaces, _) -> replaces) |> Set.ofArray

        // A version moved to a different primary key by another writer is
        // still visible at its old key. Apply this transaction's key changes
        // to the pinned keys, rather than to their current heap identities.
        for rowId, before, _ in changes do
            before |> Option.bind (pinnedId rowId) |> Option.iter (fun id ->
                if not (Set.contains id overwritten) then rows.Remove id |> ignore)

        let sourceRowIds =
            writes |> Array.fold (fun sources (source, replaces, row) ->
                let target =
                    match replaces with
                    | Some id -> rows.[id] <- row; id
                    | None -> rows.Add row
                Map.add target source sources) Map.empty

        let visible = { pinned with RowsArray = rows.DrainToImmutable() }
        let chooseFirst previous current =
            match primary with
            | None -> min previous current
            | Some key ->
                let collations = key.Indices |> List.map (fun index -> visible.Columns.[index].Collation)
                let values id = indexValues visible.Columns key visible.RowsArray.[id]
                if compareIndexedKeys collations key.Directions (values current) (values previous) < 0 then current
                else previous

        let collectUnique entries =
            entries |> Seq.fold (fun indexes (key, id) ->
                let first = Map.tryFind key indexes |> Option.map (fun previous -> chooseFirst previous id) |> Option.defaultValue id
                Map.add key first indexes) Map.empty

        // A pinned secondary key can coexist with a new own row using that
        // key. A unique point probe returns the first clustered record,
        // while ordered index scans still include every visible row.
        withoutIndexExpressionDiagnostics (fun () ->
            { visible with
                UniqueIndex = rebuildUniqueIndexWith collectUnique visible
                SecondaryIndex = rebuildSecondaryIndex visible
                SecondaryOrder = rebuildSecondaryOrder visible }
            |> publishRowsWithDocumentRules (documentRulesFrom working sourceRowIds) pinned)

let private useCurrentReadDefinition (pinned: Table) (current: Table) =
    { pinned with
        OriginalName = current.OriginalName
        Columns = current.Columns
        Indexes = current.Indexes
        ReadIndexRevisions = current.ReadIndexRevisions }

let private rebindChangedReadIndexes (pinned: Table) (current: Table) =
    let bound = useCurrentReadDefinition pinned current
    let previousNames =
        pinned.Indexes
        |> List.choose (fun index ->
            Map.tryFind (index.Name.ToLowerInvariant()) pinned.ReadIndexRevisions
            |> Option.map (fun revision -> revision, index.Name))
        |> Map.ofList
    let inherited, added =
        current.Indexes
        |> List.fold (fun (inherited, added) index ->
            let previousName =
                Map.tryFind (index.Name.ToLowerInvariant()) current.ReadIndexRevisions
                |> Option.bind (fun revision -> Map.tryFind revision previousNames)
            match previousName with
            | Some name -> (index.Name, name) :: inherited, added
            | None -> inherited, index :: added) ([], [])
    let previousExplicit = pinned.Indexes |> List.map _.Name |> Set.ofList
    let inheritNamed previous =
        let synthetic = previous |> Map.filter (fun name _ -> not (Set.contains name previousExplicit))
        inherited
        |> List.fold (fun indexes (name, previousName) ->
            match Map.tryFind previousName previous with
            | Some entries -> Map.add name entries indexes
            | None -> indexes) synthetic
    let addedBtrees =
        added
        |> List.filter (fun index ->
            index.Kind = BTree && (index.KeyColumns |> List.forall (fun column -> column.Transform.IsNone)))
    let addedBtreeNames = addedBtrees |> List.map _.Name |> Set.ofList
    let addPlanningEntries build inherited =
        if addedBtrees.IsEmpty then inherited
        else
            // Costing and ordering need the real key distribution of the pinned rows.
            build { bound with Indexes = addedBtrees }
            |> Map.fold (fun indexes name value ->
                if Set.contains name addedBtreeNames then Map.add name value indexes else indexes) inherited
    withoutIndexExpressionDiagnostics (fun () ->
        { bound with
            UnavailableReadIndexes = added |> List.map (fun index -> index.Name.ToLowerInvariant()) |> Set.ofList
            UniqueIndex = addPlanningEntries rebuildUniqueIndex (inheritNamed pinned.UniqueIndex)
            SecondaryIndex = addPlanningEntries rebuildSecondaryIndex (inheritNamed pinned.SecondaryIndex)
            SecondaryOrder = addPlanningEntries rebuildSecondaryOrder (inheritNamed pinned.SecondaryOrder)
            SpatialIndexes = inheritNamed pinned.SpatialIndexes
            FullTextIndexes = inheritNamed pinned.FullTextIndexes })

let private readIndexBindings = Runtime.CompilerServices.ConditionalWeakTable<Table, ConcurrentDictionary<int64, Lazy<Table>>>()

let private bindReadIndexes (pinned: Table) (current: Table) =
    if pinned.Indexes = current.Indexes && pinned.ReadIndexRevisions = current.ReadIndexRevisions then
        useCurrentReadDefinition pinned current
    else
        let bindings = readIndexBindings.GetValue(pinned, fun _ -> ConcurrentDictionary())
        bindings.GetOrAdd(current.SchemaRevision, fun _ -> lazy (rebindChangedReadIndexes pinned current)).Value

let private findReadLayout catalog database name (current: Table) =
    let sameLayout (table: Table) = table.ReadLayoutRevision = current.ReadLayoutRevision
    let previous = tryCatalogDatabase database catalog |> Option.bind (Map.tryFind (normalizeTableName name))
    match previous with
    | Some table when sameLayout table -> previous
    // A table can move between schemas while retaining its physical layout.
    | _ -> catalog |> Map.values |> Seq.collect Map.values |> Seq.tryFind sameLayout

let internal lockingReadLayoutUnavailable (store: Store) (database: string) name current =
    not (isTemporaryTable store database name)
    && (tryConsistentReadView store |> Option.exists (fun catalog -> (findReadLayout catalog database name current).IsNone))

let internal lockingReadUnavailableIndexes store database name (current: Table) =
    tryConsistentReadView store
    |> Option.bind (fun catalog -> findReadLayout catalog database name current)
    |> Option.filter (fun pinned -> pinned.ReadIndexRevisions <> current.ReadIndexRevisions)
    |> Option.map (fun pinned ->
        let inherited = pinned.ReadIndexRevisions |> Map.values |> Set.ofSeq
        current.ReadIndexRevisions
        |> Map.toSeq
        |> Seq.choose (fun (name, revision) -> if Set.contains revision inherited then None else Some name)
        |> Set.ofSeq)
    |> Option.defaultValue Set.empty

let private duplicateReadIsUnavailable store database tableName table =
    if lockingReadLayoutUnavailable store database tableName table then fun _ -> true
    else
        let names = lockingReadUnavailableIndexes store database tableName table
        fun (name: string) -> not names.IsEmpty && Set.contains (name.ToLowerInvariant()) names

let private duplicateReadError =
    ExpressionError(1412, "Table definition has changed, please retry transaction")

let tryInsertLockTargets store dbName tableName columns rows =
    insertionLockTargets CheckDuplicate (fun _ _ -> false) store dbName tableName columns rows

let private tryUpsertLockTargets store dbName tableName columns rows =
    insertionLockTargets UpdateDuplicate (duplicateReadIsUnavailable store dbName tableName) store dbName tableName columns rows

/// The write base can advance independently of the committed read view.
/// Overlay only this transaction's changes on that read view.
let internal consistentReadSnapshot (working: Store) (writeBase: Catalog) (live: Store) accessedTables =
    let overlayOwnChanges catalog =
        working.Catalog
        |> Map.fold (fun visible dbName workingDb ->
                match Map.tryFind dbName writeBase, Map.tryFind dbName catalog with
                | Some baseline, Some _ when obj.ReferenceEquals(baseline, workingDb) -> visible
                | Some baseline, Some pinned ->
                    let tables =
                        workingDb |> Map.fold (fun tables name workingTable ->
                            match Map.tryFind name baseline, Map.tryFind name pinned with
                            | Some before, _ when obj.ReferenceEquals(before, workingTable) -> tables
                            | Some before, Some readTable when obj.ReferenceEquals(before, readTable) -> Map.add name workingTable tables
                            | Some before, Some readTable when sameTableSchema before workingTable
                                                               && before.ReadLayoutRevision = readTable.ReadLayoutRevision ->
                                Map.add name (overlayConsistentRows readTable before workingTable) tables
                            | _ -> Map.add name workingTable tables) pinned
                    Map.add dbName tables visible
                | None, _ -> Map.add dbName workingDb visible
                | _ -> visible) catalog

    match tryConsistentReadView working with
    | None -> working
    | Some catalog ->
        let unchanged = catalog.Count = writeBase.Count
                        && catalog |> Map.forall (fun name db -> Map.tryFind name writeBase |> Option.exists (fun before -> obj.ReferenceEquals(before, db)))
        let visible = lazy (if unchanged then working.Catalog else overlayOwnChanges catalog)

        let readLayouts = lazy (
            catalog |> Map.values |> Seq.collect Map.values
            |> Seq.map (fun table -> table.ReadLayoutRevision, table) |> Map.ofSeq)
        let definitionChanges =
            accessedTables
            |> List.choose (fun (database, name) ->
                let original = tryCatalogDatabase database catalog |> Option.bind (Map.tryFind (normalizeTableName name))
                let current = tableSnapshot live database name |> Result.toOption
                match original, current with
                | None, None -> None
                | Some before, Some current when before.SchemaRevision = current.SchemaRevision
                                                  && before.ReadLayoutRevision = current.ReadLayoutRevision -> None
                | _ -> Some(database, normalizeTableName name, original, current))

        if unchanged && definitionChanges.IsEmpty then working
        else
            let visible, unavailable, hasUnavailableIndexes =
                definitionChanges
                |> List.fold (fun (visible, unavailable, hasUnavailableIndexes) (database, name, original, current) ->
                    let db = tryCatalogDatabase database visible |> Option.defaultValue Map.empty
                    match current with
                    | None -> setCatalogDatabase database (Map.remove name db) visible, unavailable, hasUnavailableIndexes
                    | Some current ->
                        let readTable =
                            match original with
                            | Some before when before.ReadLayoutRevision = current.ReadLayoutRevision -> Map.tryFind name db
                            | _ -> Map.tryFind current.ReadLayoutRevision readLayouts.Value
                        match readTable with
                        | Some readTable ->
                            // A rename keeps its pinned rows, even if the definition moved to another name.
                            let bound = bindReadIndexes readTable current
                            setCatalogDatabase database (Map.add name bound db) visible, unavailable,
                            hasUnavailableIndexes || not bound.UnavailableReadIndexes.IsEmpty
                        | None ->
                            let definition =
                                { current with
                                    RowsArray = RowStore.empty
                                    UniqueIndex = Map.empty
                                    SecondaryIndex = Map.empty
                                    SecondaryOrder = Map.empty
                                    SpatialIndexes = Map.empty
                                    FullTextIndexes = Map.empty }
                            setCatalogDatabase database (Map.add name definition db) visible,
                            Set.add current.ReadLayoutRevision unavailable, hasUnavailableIndexes)
                    (visible.Value, Set.empty, false)

            { transactionSnapshotFromCatalog working visible with
                ExecutionSettings = working.ExecutionSettings
                UnavailableReadLayouts = unavailable
                HasUnavailableReadIndexes = hasUnavailableIndexes }

let private foreignKeyStorageValue (column: ColumnDef) value =
    match column.Type, value with
    | TYear, VInt 0L -> VInt 0L
    | TYear, VInt year when year >= 1901L && year <= 2155L -> VInt(year - 1900L)
    | TEnum members, VString label ->
        VUInt(enumOrdinal members label)
    | TEnum _, VEnumOrdinal ordinal -> VUInt ordinal
    | TSet members, VString labels ->
        VUInt(setBits members labels)
    | _ -> value

// InnoDB foreign keys compare packed DECIMAL key bytes, even across declarations
// whose numeric values or decimal scales differ. Each full nine-digit group uses
// four bytes; the remaining digits use the smallest fixed-width group.
let private decimalPartialBytes digits =
    match digits with
    | 0 -> 0
    | 1 | 2 -> 1
    | 3 | 4 -> 2
    | 5 | 6 -> 3
    | _ -> 4

let private decimalPartBytes digits =
    digits / 9 * 4 + decimalPartialBytes (digits % 9)

let internal decimalKeyBytes precision scale =
    decimalPartBytes (precision - scale) + decimalPartBytes scale

let private foreignKeyDecimalBytes (column: ColumnDef) value =
    match column.Type, value with
    | TDecimal(precision, scale, _), VDecimal number ->
        let negative = number < 0m
        let text = number.ToString("F" + string scale, CultureInfo.InvariantCulture)
        let parts = (if negative then text.Substring(1) else text).Split('.')
        let integerDigits = precision - scale
        let significantInteger = parts.[0].TrimStart([| '0' |])

        if significantInteger.Length > integerDigits then
            None
        else
            let integer = if integerDigits = 0 then "" else parts.[0].PadLeft(integerDigits, '0')
            let fraction = if scale = 0 then "" else parts.[1]
            let bytes = ResizeArray<byte>()
            let writeGroup (digits: string) width =
                let group = UInt32.Parse(digits, CultureInfo.InvariantCulture)
                for index in width - 1 .. -1 .. 0 do
                    bytes.Add(byte (group >>> (8 * index)))

            let integerPartial = integerDigits % 9
            if integerPartial > 0 then
                writeGroup (integer.Substring(0, integerPartial)) (decimalPartialBytes integerPartial)
            for group in 0 .. integerDigits / 9 - 1 do
                writeGroup (integer.Substring(integerPartial + group * 9, 9)) 4
            for group in 0 .. scale / 9 - 1 do
                writeGroup (fraction.Substring(group * 9, 9)) 4
            let fractionalPartial = scale % 9
            if fractionalPartial > 0 then
                writeGroup (fraction.Substring(scale - fractionalPartial)) (decimalPartialBytes fractionalPartial)

            let packed = bytes.ToArray()
            if negative then
                for index in 0 .. packed.Length - 1 do
                    packed.[index] <- ~~~packed.[index]
            packed.[0] <- packed.[0] ^^^ 0x80uy
            Some packed
    | _ -> None

let private foreignKeyDecimalValue (column: ColumnDef) (packed: byte[]) =
    match column.Type with
    | TDecimal(precision, scale, _) when packed.Length = decimalKeyBytes precision scale ->
        let bytes = Array.copy packed
        let negative = bytes.[0] &&& 0x80uy = 0uy
        bytes.[0] <- bytes.[0] ^^^ 0x80uy
        if negative then
            for index in 0 .. bytes.Length - 1 do
                bytes.[index] <- ~~~bytes.[index]

        let mutable offset = 0
        let mutable valid = true
        let readGroup digits width =
            let mutable group = 0UL
            for _ in 1 .. width do
                group <- (group <<< 8) ||| uint64 bytes.[offset]
                offset <- offset + 1
            if group >= pown 10UL digits then valid <- false
            group.ToString("D" + string digits, CultureInfo.InvariantCulture)

        let integerDigits = precision - scale
        let integer = StringBuilder()
        let integerPartial = integerDigits % 9
        if integerPartial > 0 then
            integer.Append(readGroup integerPartial (decimalPartialBytes integerPartial)) |> ignore
        for _ in 1 .. integerDigits / 9 do
            integer.Append(readGroup 9 4) |> ignore

        let fraction = StringBuilder()
        for _ in 1 .. scale / 9 do
            fraction.Append(readGroup 9 4) |> ignore
        let fractionalPartial = scale % 9
        if fractionalPartial > 0 then
            fraction.Append(readGroup fractionalPartial (decimalPartialBytes fractionalPartial)) |> ignore

        let integerText = integer.ToString().TrimStart([| '0' |])
        let integerText = if integerText.Length = 0 then "0" else integerText
        let sign = if negative then "-" else ""
        let text = sign + integerText + (if scale = 0 then "" else "." + fraction.ToString())
        if valid then
            match Decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture) with
            | true, number -> Some(VDecimal number)
            | _ -> None
        else
            None
    | _ -> None

let private foreignKeyUsesDecimalBytes (child: ColumnDef) (parent: ColumnDef) =
    match child.Type, parent.Type with
    | TDecimal _, TDecimal _ -> true
    | _ -> false

let private foreignKeyHasDistinctTemporalStorage (child: ColumnDef) (parent: ColumnDef) =
    let fractionalBytes precision = (precision + 1) / 2
    match child.Type, parent.Type with
    | TTime childPrecision, TTime parentPrecision
    | TDateTime childPrecision, TDateTime parentPrecision
    | TTimestamp childPrecision, TTimestamp parentPrecision ->
        fractionalBytes childPrecision <> fractionalBytes parentPrecision
    | TTime _, TDateTime _
    | TTime _, TTimestamp _
    | TDateTime _, TTime _
    | TTimestamp _, TTime _
    | TDateTime _, TTimestamp _
    | TTimestamp _, TDateTime _ -> true
    | _ -> false

let private foreignKeyUsesBitBinaryBytes (child: ColumnDef) (parent: ColumnDef) =
    match child.Type, parent.Type with
    | TBit _, (TBinary _ | TVarBinary _)
    | (TBinary _ | TVarBinary _), TBit _ -> true
    | _ -> false

let private foreignKeyUsesDifferentBitWidths (child: ColumnDef) (parent: ColumnDef) =
    match child.Type, parent.Type with
    | TBit childWidth, TBit parentWidth -> childWidth <> parentWidth
    | _ -> false

let private foreignKeyBitBinaryBytes (column: ColumnDef) value =
    match column.Type, value with
    | TBit width, VBit(_, bits) -> Some(bitBytes width bits)
    | (TBinary _ | TVarBinary _), VBytes bytes -> Some bytes
    | _ -> None

let private foreignKeyValuesMatch (child: ColumnDef) childValue (parent: ColumnDef) parentValue =
    if foreignKeyHasDistinctTemporalStorage child parent then false
    elif foreignKeyUsesDecimalBytes child parent then
        match foreignKeyDecimalBytes child childValue, foreignKeyDecimalBytes parent parentValue with
        | Some childBytes, Some parentBytes -> childBytes = parentBytes
        | _ -> false
    elif foreignKeyUsesBitBinaryBytes child parent || foreignKeyUsesDifferentBitWidths child parent then
        match foreignKeyBitBinaryBytes child childValue, foreignKeyBitBinaryBytes parent parentValue with
        | Some childBytes, Some parentBytes -> childBytes = parentBytes
        | _ -> false
    else
        compare (foreignKeyStorageValue child childValue) (foreignKeyStorageValue parent parentValue) = 0

let private foreignKeyRowsMatch
    (childColumns: ColumnDef list)
    (parentColumns: ColumnDef list)
    (columnPairs: (int * int) list)
    (childRow: Value[])
    (parentRow: Value[])
    =
    columnPairs
    |> List.forall (fun (childIndex, parentIndex) ->
        foreignKeyValuesMatch
            childColumns.[childIndex]
            childRow.[childIndex]
            parentColumns.[parentIndex]
            parentRow.[parentIndex])

let private foreignKeyUsesYearByte (child: ColumnDef) (parent: ColumnDef) =
    match child.Type, parent.Type with
    | TYear, TTinyInt true
    | TTinyInt true, TYear -> true
    | _ -> false

let private foreignKeyUsesEnumSetBytes (child: ColumnDef) (parent: ColumnDef) =
    match child.Type, parent.Type with
    | (TEnum _ | TSet _), (TEnum _ | TSet _) -> true
    | _ -> false

let private foreignKeyNeedsDecimalRowComparison (child: ColumnDef) (parent: ColumnDef) =
    match child.Type, parent.Type with
    | TDecimal(childPrecision, childScale, _), TDecimal(parentPrecision, parentScale, _) ->
        childScale <> parentScale
        || decimalPartBytes (childPrecision - childScale) <> decimalPartBytes (parentPrecision - parentScale)
    | _ -> false

let private foreignKeyNeedsRowComparison child parent =
    foreignKeyUsesYearByte child parent
    || foreignKeyUsesEnumSetBytes child parent
    || foreignKeyNeedsDecimalRowComparison child parent
    || foreignKeyUsesBitBinaryBytes child parent
    || foreignKeyUsesDifferentBitWidths child parent
    || foreignKeyHasDistinctTemporalStorage child parent

let private foreignKeyCascadeValue (child: ColumnDef) (parent: ColumnDef) parentValue =
    match child.Type, parent.Type, foreignKeyStorageValue parent parentValue with
    | TYear, TTinyInt true, VInt 0L -> VInt 0L
    | TYear, TTinyInt true, VInt yearByte -> VInt(yearByte + 1900L)
    | TTinyInt true, TYear, VInt yearByte -> VInt yearByte
    | TDecimal _, TDecimal _, VDecimal _ ->
        foreignKeyDecimalBytes parent parentValue
        |> Option.bind (foreignKeyDecimalValue child)
        |> Option.defaultValue parentValue
    | (TBinary _ | TVarBinary _), TBit width, VBit(_, bits) -> VBytes(bitBytes width bits)
    | TBit width, (TBinary _ | TVarBinary _), VBytes bytes ->
        VBit(width, bytes |> Array.fold (fun bits value -> (bits <<< 8) ||| uint64 value) 0UL)
    | TEnum members, (TEnum _ | TSet _), VUInt key ->
        if key > 0UL && key <= uint64 members.Length then VString members.[int key - 1]
        else VEnumOrdinal key
    | TSet members, (TEnum _ | TSet _), VUInt key ->
        members
        |> List.indexed
        |> List.choose (fun (index, memberName) -> if key &&& (1UL <<< index) <> 0UL then Some memberName else None)
        |> String.concat ","
        |> VString
    | _ -> parentValue

/// Equal integer values share one key whichever representation stored them.
let private canonicalIntegerKey value =
    match value with
    | VUInt unsigned when unsigned <= uint64 Int64.MaxValue -> VInt(int64 unsigned)
    | _ -> value

/// Whether a child row's parent exists. Same-typed integer keys compare by
/// exact value, so they probe a hashed key set; other key types keep the
/// type-aware row comparison.
let private foreignKeyParentProbe (child: Table) (parent: Table) (columnPairs: (int * int) list) : Value[] -> bool =
    let integerKeyed =
        columnPairs
        |> List.forall (fun (childIndex, parentIndex) ->
            let childType = child.Columns.[childIndex].Type
            childType = parent.Columns.[parentIndex].Type && isIntegerKeyType childType)

    if integerKeyed then
        let keyOf (indices: int list) (row: Value[]) = indices |> List.map (fun index -> canonicalIntegerKey row.[index])
        let childIndices = columnPairs |> List.map fst
        let parentIndices = columnPairs |> List.map snd
        let parentKeys = HashSet<Value list>(HashIdentity.Structural)

        for row in parent.RowsArray do
            parentKeys.Add(keyOf parentIndices row) |> ignore

        fun row -> parentKeys.Contains(keyOf childIndices row)
    else
        fun row -> parent.RowsArray |> Seq.exists (foreignKeyRowsMatch child.Columns parent.Columns columnPairs row)

/// A child row that a foreign key cannot resolve, named by its table,
/// constraint and child key values.
type private ForeignKeyOrphan =
    | MissingParentTable of table: string * constraintName: string
    | UnresolvedColumns of table: string * constraintName: string
    | OrphanRow of table: string * constraintName: string * childKey: Value list

let private foreignKeyOrphans (db: Database) : ForeignKeyOrphan seq =
    seq {
        for KeyValue(tableKey, table) in db do
            for foreignKey in table.ForeignKeys do
                match foreignKey.RefDatabase with
                | Some _ -> ()
                | None ->
                    match Map.tryFind (normalizeTableName foreignKey.RefTable) db with
                    | None -> yield MissingParentTable(tableKey, foreignKey.Name)
                    | Some parent ->
                        match foreignKey.Columns |> traverse (resolveColumn table.Columns), foreignKey.RefColumns |> traverse (resolveColumn parent.Columns) with
                        | Ok childIndices, Ok parentIndices ->
                            let columnPairs = List.zip childIndices parentIndices
                            let parentExists = foreignKeyParentProbe table parent columnPairs

                            for row in table.RowsArray do
                                let childKey = childIndices |> List.map (fun index -> row.[index])

                                if childKey |> List.forall ((<>) VNull) && not (parentExists row) then
                                    yield OrphanRow(tableKey, foreignKey.Name, childKey)
                        | _ -> yield UnresolvedColumns(tableKey, foreignKey.Name)
    }

/// A merge conflicts when it creates an orphan neither side had. Orphans
/// already present in the transaction's view or the committed database were
/// written with foreign_key_checks off, which MySQL accepts, so they are not
/// evidence of a concurrent parent change.
let private validateMergedForeignKeys (dbName: string) (sources: Database list) (merged: Database) : unit =
    let mergedOrphans = foreignKeyOrphans merged |> Seq.toList

    if not mergedOrphans.IsEmpty then
        let existing = HashSet<ForeignKeyOrphan>(HashIdentity.Structural)

        for source in sources do
            for orphan in foreignKeyOrphans source do
                existing.Add orphan |> ignore

        if mergedOrphans |> List.exists (existing.Contains >> not) then
            raise (LockWaitTimeout dbName)

type private StripeLockMode =
    | SharedStripe
    | ExclusiveStripe

type private StripeWaitPolicy =
    | WaitUntilAvailable
    | WaitIfContended
    | FailIfUnavailable
    | SkipIfUnavailable

let private stripeBlockers owner mode (stripe: RowLockStripe) =
    seq {
        match stripe.ExclusiveOwner with
        | Some blocker when blocker <> owner -> yield blocker
        | _ -> ()

        if mode = ExclusiveStripe then
            yield! stripe.SharedOwners |> Seq.filter ((<>) owner)
    }
    |> HashSet

type private LockWaitDecision =
    | WaitRegistered
    | CurrentDeadlockVictim
    | WakeDeadlockVictim of obj

let internal tryFindLockWaitPath target (starts: seq<int64>) (successors: int64 -> seq<int64>) =
    let visited = HashSet<int64>()
    let predecessors = Dictionary<int64, int64>()
    let pending = Stack<int64>()

    for start in starts do
        if visited.Add start then
            pending.Push start

    let mutable found = false

    while pending.Count > 0 && not found do
        let current = pending.Pop()

        if current = target then
            found <- true
        else
            for successor in successors current do
                if visited.Add successor then
                    predecessors.[successor] <- current
                    pending.Push successor

    if not found then
        None
    else
        let path = ResizeArray<int64>()
        let mutable current = target
        path.Add current

        while predecessors.ContainsKey current do
            current <- predecessors.[current]
            path.Add current

        path |> Seq.rev |> List.ofSeq |> Some

let private registerLockWait (graph: LockWaitGraph) (context: TransactionLockContext) syncRoot blockers =
    lock graph.SyncRoot (fun () ->
        graph.Edges.[context.Owner] <-
            { Blockers = blockers
              Context = context
              SyncRoot = syncRoot }

        let cycle =
            tryFindLockWaitPath context.Owner blockers (fun owner ->
                match graph.Edges.TryGetValue owner with
                | true, wait -> wait.Blockers
                | false, _ -> Seq.empty)
            |> Option.map (fun path -> context.Owner :: path |> List.distinct)

        match cycle with
        | None -> WaitRegistered
        | Some owners ->
            let rollbackCost owner =
                let waiting = graph.Edges.[owner]
                Threading.Interlocked.Read(&waiting.Context.RollbackWork)

            let victim =
                owners
                |> List.minBy (fun owner -> rollbackCost owner, -owner)

            let victimWait = graph.Edges.[victim]
            victimWait.Context.DeadlockVictim <- true
            graph.Edges.Remove victim |> ignore

            if victim = context.Owner then
                CurrentDeadlockVictim
            else
                WakeDeadlockVictim victimWait.SyncRoot)

let private clearLockWait (graph: LockWaitGraph) owner =
    lock graph.SyncRoot (fun () -> graph.Edges.Remove owner |> ignore)

let private wakeLockWaiter syncRoot =
    Threading.ThreadPool.QueueUserWorkItem(
        Threading.WaitCallback(fun _ ->
            lock syncRoot (fun () -> Threading.Monitor.PulseAll syncRoot))
    )
    |> ignore

// The condition, blocker list, and claim must all be inspected under the
// same monitor so releasing a blocker cannot race with entering the wait.
let private awaitLock
    (deadline: DateTime)
    (waits: LockWaitGraph)
    (dbName: string)
    (context: TransactionLockContext)
    (cancellation: Threading.CancellationToken)
    syncRoot
    available
    blockers
    claim
    =
    use cancellationWake =
        if cancellation.CanBeCanceled then
            cancellation.Register(fun () ->
                lock syncRoot (fun () -> Threading.Monitor.PulseAll syncRoot))
        else
            Unchecked.defaultof<Threading.CancellationTokenRegistration>

    lock syncRoot (fun () ->
        let rec acquire () =
            Limits.checkQueryInterruption cancellation

            if available () then
                claim ()
            else
                let remaining = deadline - DateTime.UtcNow

                if remaining <= TimeSpan.Zero then
                    raise (LockWaitTimeout dbName)

                match registerLockWait waits context syncRoot (blockers ()) with
                | CurrentDeadlockVictim -> raise (DeadlockVictim dbName)
                | WakeDeadlockVictim victimMonitor -> wakeLockWaiter victimMonitor
                | WaitRegistered -> ()

                let waitInterval = min remaining (TimeSpan.FromMilliseconds(float Int32.MaxValue))
                let signaled =
                    try Threading.Monitor.Wait(syncRoot, waitInterval)
                    finally clearLockWait waits context.Owner

                Limits.checkQueryInterruption cancellation

                if context.DeadlockVictim then
                    raise (DeadlockVictim dbName)

                if not signaled && waitInterval = remaining then
                    raise (LockWaitTimeout dbName)

                acquire ()

        acquire ())

let private stripeAvailable owner mode (stripe: RowLockStripe) =
    (stripe.ExclusiveOwner |> Option.forall ((=) owner))
    && (mode = SharedStripe || stripe.SharedOwners.Count = 0
        || (stripe.SharedOwners.Count = 1 && stripe.SharedOwners.Contains owner))

let private acquireStripeWithBlockers
    (deadline: DateTime)
    (waits: LockWaitGraph)
    (dbName: string)
    (context: TransactionLockContext)
    (mode: StripeLockMode)
    (waitPolicy: StripeWaitPolicy)
    (stripe: RowLockStripe)
    (additionalBlockers: unit -> int64 list)
    =
    let available () =
        stripeAvailable context.Owner mode stripe && (additionalBlockers ()).IsEmpty

    let claim () =
        let newlyHeld =
            lock context.HeldStripes (fun () -> context.HeldStripes.Add stripe)

        match mode with
        | SharedStripe -> stripe.SharedOwners.Add context.Owner |> ignore
        | ExclusiveStripe ->
            if stripe.ExclusiveOwner.IsNone then
                if stripe.KeyActivity.IsNone && stripe.Gap.IsNone then
                    stripe.ExclusiveRowWrites <- Some context.RowWrites
                stripe.KeyActivity
                |> Option.iter (fun activity -> Threading.Interlocked.Increment(&activity.Owners) |> ignore)
            stripe.ExclusiveOwner <- Some context.Owner

        true, newlyHeld

    match waitPolicy with
    | FailIfUnavailable ->
        lock stripe.SyncRoot (fun () ->
            if available () then claim () else raise (LockNowait dbName))
    | SkipIfUnavailable ->
        lock stripe.SyncRoot (fun () ->
            if available () then claim () else false, false)
    | WaitUntilAvailable | WaitIfContended ->
        let cancellation = queryCancellation.Value
        Limits.checkQueryInterruption cancellation

        match lock stripe.SyncRoot (fun () ->
            if not (available ()) then None
            elif waitPolicy = WaitIfContended then Some(false, false)
            else Some(claim ())) with
        | Some acquired -> acquired
        | None ->
            let blockers () =
                let blockers = stripeBlockers context.Owner mode stripe
                blockers.UnionWith(additionalBlockers ())
                blockers

            awaitLock deadline waits dbName context cancellation stripe.SyncRoot available
                blockers claim

let private acquireStripe deadline waits dbName context mode waitPolicy stripe =
    acquireStripeWithBlockers deadline waits dbName context mode waitPolicy stripe (fun () -> [])

let private keyLockCache (store: Store) tableKey =
    store.KeyLocks.GetOrAdd(
        tableKey,
        (fun _ ->
            let syncRoot = obj ()
            let cohort () = { createRowLockStripe () with SyncRoot = syncRoot }
            { SyncRoot = syncRoot
              Entries = ConcurrentDictionary<string, WeakReference<RowLockStripe>>(StringComparer.Ordinal)
              Gaps = ResizeArray()
              KeylessWrites = lazy (cohort (), cohort ())
              Activity = { Owners = 0L }
              Insertions = 0L }))

let private primaryLockKeyPrefix = "PRIMARY\u0000"

let private primaryLockKey (key: string) =
    key.StartsWith(primaryLockKeyPrefix, StringComparison.Ordinal)

let private orderedLockKeyPrefix = "ORDERED\u0000"

let private secondaryOrderedLockKey (key: string) =
    key.StartsWith(orderedLockKeyPrefix, StringComparison.Ordinal)
    && not (key.StartsWith(orderedLockKeyPrefix + primaryLockKeyPrefix, StringComparison.Ordinal))

let private visitLiveIndexGaps (cache: KeyLockCache) visit =
    cache.Gaps.RemoveAll(fun weak ->
        match weak.TryGetTarget() with
        | true, stripe when stripe.SharedOwners.Count > 0 ->
            visit stripe
            false
        | _ -> true)
    |> ignore

let private holdsIndexGap cache owner identity =
    let mutable found = false
    visitLiveIndexGaps cache (fun stripe ->
        if stripe.SharedOwners.Contains owner
           && stripe.Gap |> Option.exists (fun (key, _) -> key = identity) then
            found <- true)
    found

let private indexGapBlockers (cache: KeyLockCache) owner key =
    if cache.Gaps.Count = 0 then []
    else
        let mutable blockers = []
        visitLiveIndexGaps cache (fun stripe ->
            match stripe.Gap with
            | Some(_, contains) when not (stripe.SharedOwners.Contains owner) && contains key ->
                for owner in stripe.SharedOwners do
                    blockers <- owner :: blockers
            | _ -> ())
        blockers

let private registerIndexGap (cache: KeyLockCache) (context: TransactionLockContext) identity contains =
    let stripe =
        { SyncRoot = cache.SyncRoot
          ExclusiveOwner = None
          ExclusiveRowWrites = None
          SharedOwners = HashSet([ context.Owner ])
          KeyActivity = None
          Gap = Some(identity, contains) }
    cache.Gaps.Add(WeakReference<RowLockStripe>(stripe))
    lock context.HeldStripes (fun () -> context.HeldStripes.Add stripe |> ignore)

let private keyLockStripes (store: Store) tableKey keys =
    match keys with
    | [] -> []
    | _ ->
        let cache = keyLockCache store tableKey
        let locks = cache.Entries
        let mutable sweep = false

        let checksIntervals key = primaryLockKey key || secondaryOrderedLockKey key
        let newStripe key =
            // Key ownership and interval claims must be admitted atomically.
            let monitor = if checksIntervals key then cache.SyncRoot else obj ()
            createKeyLockStripe monitor cache.Activity

        let rec stripe key =
            let mutable existing = Unchecked.defaultof<WeakReference<RowLockStripe>>

            if locks.TryGetValue(key, &existing) then
                let mutable target = Unchecked.defaultof<RowLockStripe>

                if existing.TryGetTarget(&target) then
                    target
                else
                    let target = newStripe key

                    if locks.TryUpdate(key, WeakReference<RowLockStripe>(target), existing) then
                        target
                    else
                        stripe key
            else
                let target = newStripe key

                if locks.TryAdd(key, WeakReference<RowLockStripe>(target)) then
                    if Threading.Interlocked.Increment(&cache.Insertions) % 8192L = 0L then
                        sweep <- true

                    target
                else
                    stripe key

        // Claim multiple keys in one stable order, as the old sorted stripe
        // set did, so opposite input orders cannot create an avoidable cycle.
        let build key = stripe key, if checksIntervals key then Some(cache, key) else None
        let result =
            match keys with
            | [ key ] -> [ build key ]
            | _ ->
                keys
                |> List.distinct
                |> List.sortWith (fun left right -> StringComparer.Ordinal.Compare(left, right))
                |> List.map build

        // Removing only the observed dead weak reference cannot discard a
        // replacement installed by a concurrent claimant.
        if sweep then
            let entries = locks :> ICollection<KeyValuePair<string, WeakReference<RowLockStripe>>>

            for entry in locks do
                let mutable target = Unchecked.defaultof<RowLockStripe>

                if not (entry.Value.TryGetTarget(&target)) then
                    entries.Remove(entry) |> ignore

        result

let private withWriteLocksForContextUsing
    (transactionLocks: TransactionLockContext option)
    (timeout: TimeSpan)
    waitPolicy
    checkGaps
    (store: Store)
    (dbName: string)
    (tableName: string)
    (rowIds: RowId list)
    (keys: string list)
    body
    =
    let tableKey = lockNamespaceKey dbName tableName

    let stripeIndex rowId =
        int64 (RowId.value rowId) % int64 rowLockStripeCount |> int

    let stripesFor
        (namespaces: ConcurrentDictionary<string, ConcurrentDictionary<int, RowLockStripe>>)
        (indexOf: 'value -> int)
        (values: 'value list)
        =
        match values with
        | [] -> []
        | _ ->
            let locks = namespaces.GetOrAdd(tableKey, (fun _ -> ConcurrentDictionary()))
            let stripe index = locks.GetOrAdd(index, (fun _ -> createRowLockStripe ()))

            match values with
            | [ value ] -> [ stripe (indexOf value) ]
            | _ -> values |> List.map indexOf |> Set.ofList |> Seq.map stripe |> List.ofSeq

    let rowStripes = stripesFor store.RowLocks stripeIndex rowIds
    let keyStripes = keyLockStripes store tableKey keys

    let context, releaseAfter =
        match transactionLocks with
        | Some context -> context, false
        | None ->
            createTransactionLockContext (store.NextLockOwnerId()),
            true

    let lockClaims =
        [ yield!
              rowIds
              |> List.map (fun rowId -> ExclusiveRowLock(dbName.ToLowerInvariant(), normalizeTableName tableName, rowId))
          yield!
              keys
              |> List.map (fun key -> ExclusiveKeyLock(dbName.ToLowerInvariant(), normalizeTableName tableName, key)) ]

    let addedClaims = ResizeArray<TransactionLockClaim>()

    let deadline = DateTime.UtcNow + timeout
    let claimed = ResizeArray<RowLockStripe>()
    let acquire stripe additional =
        let _, newlyHeld =
            acquireStripeWithBlockers deadline store.LockWaits dbName context ExclusiveStripe waitPolicy stripe additional
        if newlyHeld then
            claimed.Add stripe

    try
        try
            for stripe in rowStripes do
                acquire stripe (fun () -> [])
            for stripe, gapProbe in keyStripes do
                match gapProbe with
                | Some(cache, key) when checkGaps -> acquire stripe (fun () -> indexGapBlockers cache context.Owner key)
                | _ -> acquire stripe (fun () -> [])

            if store.TransactionLocks.IsSome then
                lock context.LockClaims (fun () ->
                    for claim in lockClaims do
                        if context.LockClaims.Add claim then
                            addedClaims.Add claim)

            body ()
        with _ ->
            lock context.LockClaims (fun () ->
                for claim in addedClaims do
                    context.LockClaims.Remove claim |> ignore)

            if not releaseAfter then
                releaseLockStripes context claimed

            reraise ()
    finally
        if releaseAfter then
            releaseLockStripes context claimed

let private withWriteLocksForContext transactionLocks timeout checkGaps store dbName tableName rowIds keys body =
    withWriteLocksForContextUsing transactionLocks timeout WaitUntilAvailable checkGaps store dbName tableName rowIds keys body

let private withWriteLocksFor timeout (store: Store) dbName tableName rowIds keys body =
    withWriteLocksForContext store.TransactionLocks timeout true store dbName tableName rowIds keys body

let private fullScanRowIds store dbName tableName =
    tableSnapshot store dbName tableName
    |> Result.toOption
    |> Option.map (fun table -> table.RowsArray.Indexed |> Seq.map fst |> List.ofSeq)
    |> Option.defaultValue []

let private acquireKeylessWriteCohort (store: Store) deadline database context owner blockers =
    let otherOwners () =
        blockers.SharedOwners |> Seq.filter ((<>) context.Owner) |> Seq.toList

    acquireStripeWithBlockers deadline store.LockWaits database context SharedStripe WaitUntilAvailable owner otherOwners
    |> snd

let private withInsertLocksUsing transactionLocks (store: Store) (dbName: string) tableName rowIds keys body =
    let timeout = Fsdb.Limits.statementLockWaitTimeout ()
    let keyless =
        if List.exists primaryLockKey keys || isTemporaryTable store dbName tableName then false
        else
            tableSnapshot store dbName tableName
            |> Result.toOption
            |> Option.exists (primaryKeyColumns >> List.isEmpty)

    if not keyless then
        withWriteLocksForContext transactionLocks timeout true store dbName tableName rowIds keys body
    else
        // Inserting transactions share one cohort. A scan waits for those
        // inserts and can keep the opposing cohort until transaction end.
        let context, release =
            match transactionLocks with
            | Some context -> context, false
            | None -> createTransactionLockContext (store.NextLockOwnerId()), true
        let cache = keyLockCache store (lockNamespaceKey dbName tableName)
        let scans, inserts = cache.KeylessWrites.Value
        let held = acquireKeylessWriteCohort store (DateTime.UtcNow + timeout) dbName context inserts scans
        try
            try withWriteLocksForContext (Some context) timeout true store dbName tableName rowIds keys body
            with _ ->
                if held then releaseLockStripes context [ inserts ]
                reraise ()
        finally
            if release then releaseAllLockStripes context

let private withInsertLocks (store: Store) dbName tableName rowIds keys body =
    withInsertLocksUsing store.TransactionLocks store dbName tableName rowIds keys body

let internal lockKeylessWriteScan timeout (store: Store) database tableName protectGaps refresh =
    match store.TransactionLocks with
    | None -> invalidArg (nameof store) "write scan claims require a transaction snapshot"
    | Some context ->
        let cache = keyLockCache store (lockNamespaceKey database tableName)
        let scans, inserts = cache.KeylessWrites.Value
        let held = acquireKeylessWriteCohort store (DateTime.UtcNow + timeout) database context scans inserts
        try refresh ()
        finally
            if held && not protectGaps then releaseLockStripes context [ scans ]

let acquireTransactionWriteTargets
    (timeout: TimeSpan)
    (store: Store)
    (dbName: string)
    (tableName: string)
    (rowIds: RowId list)
    (keys: string list)
    : unit =
    match store.TransactionLocks with
    | Some _ -> withWriteLocksFor timeout store dbName tableName rowIds keys ignore
    | None -> invalidArg (nameof store) "transaction write claims require a transaction snapshot"

/// An exact write search can wait for a key without requesting insertion
/// into an existing gap. Destination keys still use the normal write path.
let internal acquireTransactionWriteSearchTargets timeout (store: Store) database tableName rowIds keys =
    match store.TransactionLocks with
    | Some _ -> withWriteLocksForContext store.TransactionLocks timeout false store database tableName rowIds keys ignore
    | None -> invalidArg (nameof store) "transaction write claims require a transaction snapshot"

type OrderedIndexKeyPart =
    | OrderedNull
    | OrderedNumber of decimal
    | OrderedFloat of float
    | OrderedText of string

let private orderedClaimDecoder (indexName: string) keyTypes primaryKeyTypes =
    let primary = indexName.Equals("PRIMARY", StringComparison.OrdinalIgnoreCase)
    let prefixes =
        if primary then [ "PRIMARY\u0000"; "ORDERED\u0000PRIMARY\u0000" ]
        else [ secondaryOrderPrefix indexName ]

    let orderedValue keyType (value: string) =
        let expectedTag =
            match keyType with
            | TTinyInt _ | TSmallInt _ | TMediumInt _ | TInt _ | TBigInt _ | TBool | TBit _ | TYear -> Some 'I'
            | TDecimal _ -> Some 'M'
            | TFloat _ | TDouble _ -> Some 'D'
            | TDate -> Some 'T'
            | TTime _ -> Some 'H'
            | TDateTime _ -> Some 'V'
            | TTimestamp _ -> Some 'P'
            | TChar _ | TVarchar _ -> Some 'S'
            | TEnum _ -> Some 'R'
            | TSet _ -> Some 'I'
            | _ -> None
        match expectedTag with
        | _ when value = "N" -> Some OrderedNull
        | Some 'S' when value.Length > 1 && value.[0] = 'S' ->
            Some(OrderedText(value.Substring(1)))
        | Some 'D' when value.Length > 1 && value.[0] = 'D' ->
            match Double.TryParse(value.Substring(1), NumberStyles.Float, CultureInfo.InvariantCulture) with
            | true, ordered when Double.IsFinite ordered -> Some(OrderedFloat ordered)
            | _ -> None
        | Some tag when value.Length > 1 && value.[0] = tag ->
            let style = if tag = 'M' then NumberStyles.Float else NumberStyles.Integer
            match Decimal.TryParse(value.Substring(1), style, CultureInfo.InvariantCulture) with
            | true, ordered -> Some(OrderedNumber ordered)
            | _ -> None
        | _ -> None

    fun (key: string) ->
        prefixes
        |> List.tryPick (fun prefix ->
            if not (key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) then None
            else
                let encoded = key.Substring(prefix.Length)
                let rec read (offset: int) remaining acc =
                    match remaining with
                    | [] -> Some(List.rev acc, offset)
                    | keyType :: rest ->
                        let separator = encoded.IndexOf(':', offset)
                        if separator <= offset then None
                        else
                            match Int32.TryParse(encoded.Substring(offset, separator - offset)) with
                            | true, length when length >= 1 && length <= encoded.Length - separator - 1 ->
                                let value = encoded.Substring(separator + 1, length)
                                orderedValue keyType value
                                |> Option.bind (fun ordered -> read (separator + 1 + length) rest (ordered :: acc))
                            | _ -> None
                read 0 keyTypes []
                |> Option.bind (fun (ordered, offset) ->
                    if primary then
                        if offset = encoded.Length then Some(ordered, Some ordered) else None
                    elif offset < encoded.Length && encoded.[offset] = '\u0000' then
                        let primaryKey =
                            read (offset + 1) primaryKeyTypes []
                            |> Option.bind (fun (values, endOffset) ->
                                if endOffset < encoded.Length && encoded.[endOffset] = '\u0000' then Some values
                                else None)
                        Some(ordered, primaryKey)
                    else None))

/// Pending ordered keys held by another writer ahead of a snapshot.
let activeOrderedKeyClaims (store: Store) (dbName: string) (tableName: string) (indexName: string) (keyTypes: ColumnType list) (primaryKeyTypes: ColumnType list) : (OrderedIndexKeyPart list * OrderedIndexKeyPart list option * string) list =
    let tableKey = lockNamespaceKey dbName tableName
    let ownOwner = store.TransactionLocks |> Option.map _.Owner
    let tryOrderedKey = orderedClaimDecoder indexName keyTypes primaryKeyTypes
    match store.KeyLocks.TryGetValue tableKey with
    | false, _ -> []
    | true, cache when Threading.Interlocked.Read(&cache.Activity.Owners) = 0L -> []
    | true, cache ->
        cache.Entries
        |> Seq.choose (fun entry ->
            tryOrderedKey entry.Key
            |> Option.bind (fun (ordered, primaryKey) ->
                let mutable stripe = Unchecked.defaultof<RowLockStripe>
                if not (entry.Value.TryGetTarget(&stripe)) then None
                elif lock stripe.SyncRoot (fun () -> stripe.ExclusiveOwner |> Option.exists (fun owner -> Some owner <> ownOwner)) then
                    Some(ordered, primaryKey, entry.Key)
                else None))
        |> Seq.toList

/// Claims prepared unique keys, then refreshes and claims duplicate rows from
/// the rebased catalog before applying it.
let private claimPreparedInsertWriteTargets
    planTargets
    (store: Store)
    (dbName: string)
    (tableName: string)
    (candidates: Value[] list)
    : bool =
    let candidateRows = candidates |> List.map (Array.toList >> List.map Some)

    match planTargets store dbName tableName None candidateRows with
    | Some targets when not targets.Keys.IsEmpty ->
        withInsertLocks store dbName tableName targets.RowIds targets.Keys (fun () ->
            match prepareDynamicWriteRebase store with
            | None -> ()
            | Some(rebase, prepared) ->
                let currentStore = beginTransactionSnapshotFromCatalog store prepared.StatementCatalog

                let applyLatest () =
                    match prepareDynamicWriteRebase store with
                    | Some(latestRebase, latest) -> applyDynamicWriteRebase store latestRebase latest
                    | None -> applyDynamicWriteRebase store rebase prepared

                match planTargets currentStore dbName tableName None candidateRows with
                | Some currentTargets ->
                    withInsertLocks store dbName tableName currentTargets.RowIds currentTargets.Keys applyLatest
                | None -> applyLatest ())
        store.TransactionLocks.IsSome
    | _ -> false

let internal acquirePreparedInsertWriteTargets store dbName tableName candidates =
    claimPreparedInsertWriteTargets tryInsertLockTargets store dbName tableName candidates |> ignore

let internal waitForTransactionReadDependencies timeout (store: Store) dbName tableName keys rowIds =
    match store.TransactionLocks with
    | Some context ->
        let deadline = DateTime.UtcNow + timeout
        let tableKey = lockNamespaceKey dbName tableName
        let waitFor stripe =
            if not (lock context.HeldStripes (fun () -> context.HeldStripes.Contains stripe)) then
                let _, newlyHeld = acquireStripe deadline store.LockWaits dbName context SharedStripe WaitUntilAvailable stripe
                if newlyHeld then releaseLockStripes context [ stripe ]

        match store.KeyLocks.TryGetValue tableKey with
        | true, cache when not (List.isEmpty keys) ->
            for key in List.sortWith (fun left right -> StringComparer.Ordinal.Compare(left, right)) keys do
                match cache.Entries.TryGetValue key with
                | true, weak ->
                    match weak.TryGetTarget() with
                    | true, stripe -> waitFor stripe
                    | _ -> ()
                | _ -> ()
        | _ -> ()

        match store.RowLocks.TryGetValue tableKey with
        | true, cache when not (List.isEmpty rowIds) ->
            let indices =
                rowIds |> List.map (fun rowId -> RowId.value rowId % rowLockStripeCount)
                |> List.distinct |> List.sort

            for index in indices do
                match cache.TryGetValue index with
                | true, stripe -> waitFor stripe
                | _ -> ()
        | _ -> ()
    | None -> ()

let private transactionReadStripeIndex rowId =
    int64 (RowId.value rowId) % int64 rowLockStripeCount |> int

let private transactionReadMode = function ShareLock -> SharedStripe | UpdateLock -> ExclusiveStripe

let private conflictingTransactionReadTarget (store: Store) dbName tableName strength rowId =
    match store.TransactionLocks, store.RowLocks.TryGetValue(lockNamespaceKey dbName tableName) with
    | Some context, (true, rows) ->
        match rows.TryGetValue(transactionReadStripeIndex rowId) with
        | true, stripe ->
            lock stripe.SyncRoot (fun () ->
                if stripeAvailable context.Owner (transactionReadMode strength) stripe then None
                else
                    let writes = if stripe.ExclusiveOwner = Some context.Owner then None else stripe.ExclusiveRowWrites
                    Some writes)
        | _ -> None
    | _ -> None

let private checkTransactionReadTarget store dbName tableName strength rowId =
    if conflictingTransactionReadTarget store dbName tableName strength rowId |> Option.isSome then
        raise (LockNowait dbName)

let private acquireTransactionReadTargetsWith
    (timeout: TimeSpan)
    (store: Store)
    (dbName: string)
    (tableName: string)
    (strength: LockingReadStrength)
    (waitPolicy: StripeWaitPolicy)
    (rowIds: RowId list)
    : RowId list =
    match store.TransactionLocks with
    | None -> rowIds
    | Some context ->
        let tableKey = lockNamespaceKey dbName tableName
        let rowLocks = store.RowLocks.GetOrAdd(tableKey, (fun _ -> ConcurrentDictionary()))

        let mode = transactionReadMode strength
        let deadline = DateTime.UtcNow + timeout
        let claimed = ResizeArray<RowLockStripe>()

        try
            let acquiredRows =
                rowIds
                |> List.groupBy transactionReadStripeIndex
                |> List.sortBy fst
                |> List.collect (fun (index, rows) ->
                    let stripe =
                        if waitPolicy = WaitIfContended then
                            match rowLocks.TryGetValue index with true, stripe -> Some stripe | _ -> None
                        else Some(rowLocks.GetOrAdd(index, (fun _ -> createRowLockStripe ())))
                    match stripe with
                    | None -> []
                    | Some stripe ->
                        let acquired, newlyHeld = acquireStripe deadline store.LockWaits dbName context mode waitPolicy stripe
                        if newlyHeld then claimed.Add stripe
                        if acquired then rows else [])

            lock context.LockClaims (fun () ->
                for rowId in acquiredRows do
                    let claim =
                        match strength with
                        | ShareLock -> SharedRowLock(dbName.ToLowerInvariant(), normalizeTableName tableName, rowId)
                        | UpdateLock -> ExclusiveRowLock(dbName.ToLowerInvariant(), normalizeTableName tableName, rowId)

                    context.LockClaims.Add claim |> ignore)

            acquiredRows
        with _ ->
            releaseLockStripes context claimed
            reraise ()

let acquireTransactionReadTargets timeout store dbName tableName strength wait rowIds =
    let policy =
        match wait with
        | WaitForLocks -> WaitUntilAvailable
        | NoWait -> FailIfUnavailable
        | SkipLocked -> SkipIfUnavailable
    acquireTransactionReadTargetsWith timeout store dbName tableName strength policy rowIds

/// Lower-isolation OFFSET scans keep a shared lock on rows for which they had to wait.
let internal acquireContendedReadTargets timeout store dbName tableName rowIds =
    acquireTransactionReadTargetsWith timeout store dbName tableName ShareLock WaitIfContended rowIds

// mysql.* uses ordinary stored tables, including DML and persistence paths.
// Column shapes follow MySQL 8.4.
// Catalog text columns use the engine defaults rather than MySQL's
// utf8mb3_bin and ascii catalog collations.

let private sysCol (name: string) (ty: ColumnType) (nullable: bool) (dflt: Value option) : ColumnDef =
    { Name = name
      Type = ty
      NumericDisplay = None
      Nullable = nullable
      Default = dflt |> Option.map DConst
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

let private privCol (name: string) = sysCol name (TEnum [ "N"; "Y" ]) false (Some(VString "N"))

let private keyCol (name: string) (len: int) =
    { sysCol name (TChar len) false (Some(VString "")) with PrimaryKey = true }

let private databaseDefaultsColumns =
    [ { sysCol "name" (TVarchar 64) false None with PrimaryKey = true; Collation = Some "utf8mb4_0900_bin" }
      sysCol "collation_name" (TVarchar 64) false None ]

/// mysql.user columns in MySQL 8.4 order.
let private mysqlUserColumns: ColumnDef list =
    [ keyCol "Host" 255; keyCol "User" 32 ]
    @ ([ "Select"; "Insert"; "Update"; "Delete"; "Create"; "Drop"; "Reload"; "Shutdown"; "Process"; "File"
         "Grant"; "References"; "Index"; "Alter"; "Show_db"; "Super"; "Create_tmp_table"; "Lock_tables"
         "Execute"; "Repl_slave"; "Repl_client"; "Create_view"; "Show_view"; "Create_routine"
         "Alter_routine"; "Create_user"; "Event"; "Trigger"; "Create_tablespace" ]
       |> List.map (fun p -> privCol (p + "_priv")))
    @ [ sysCol "ssl_type" (TEnum [ ""; "ANY"; "X509"; "SPECIFIED" ]) false (Some(VString ""))
        // Real MySQL declares these blobs NOT NULL with no default; giving
        // them an empty-bytes default keeps partial-column inserts (the shape
        // CREATE USER writes) working without special-casing.
        sysCol "ssl_cipher" TBlob false (Some(VBytes [||]))
        sysCol "x509_issuer" TBlob false (Some(VBytes [||]))
        sysCol "x509_subject" TBlob false (Some(VBytes [||]))
        sysCol "max_questions" (TInt true) false (Some(VInt 0L))
        sysCol "max_updates" (TInt true) false (Some(VInt 0L))
        sysCol "max_connections" (TInt true) false (Some(VInt 0L))
        sysCol "max_user_connections" (TInt true) false (Some(VInt 0L))
        sysCol "plugin" (TChar 64) false (Some(VString "caching_sha2_password"))
        sysCol "authentication_string" TText true None
        sysCol "password_expired" (TEnum [ "N"; "Y" ]) false (Some(VString "N"))
        sysCol "password_last_changed" (TTimestamp 0) true None
        sysCol "password_lifetime" (TSmallInt true) true None
        sysCol "account_locked" (TEnum [ "N"; "Y" ]) false (Some(VString "N"))
        privCol "Create_role_priv"
        privCol "Drop_role_priv"
        sysCol "Password_reuse_history" (TSmallInt true) true None
        sysCol "Password_reuse_time" (TSmallInt true) true None
        sysCol "Password_require_current" (TEnum [ "N"; "Y" ]) true None
        sysCol "User_attributes" TJson true None ]

/// mysql.db columns for per-database privilege rows.
let private mysqlDbColumns: ColumnDef list =
    [ keyCol "Host" 255; keyCol "Db" 64; keyCol "User" 32 ]
    @ ([ "Select"; "Insert"; "Update"; "Delete"; "Create"; "Drop"; "Grant"; "References"; "Index"; "Alter"
         "Create_tmp_table"; "Lock_tables"; "Create_view"; "Show_view"; "Create_routine"; "Alter_routine"
         "Execute"; "Event"; "Trigger" ]
       |> List.map (fun p -> privCol (p + "_priv")))

let private tablePrivSet =
    [ "Select"; "Insert"; "Update"; "Delete"; "Create"; "Drop"; "Grant"; "References"; "Index"; "Alter"
      "Create View"; "Show view"; "Trigger" ]

let private columnPrivSet = [ "Select"; "Insert"; "Update"; "References" ]

let private mysqlTablesPrivColumns: ColumnDef list =
    [ keyCol "Host" 255
      keyCol "Db" 64
      keyCol "User" 32
      keyCol "Table_name" 64
      sysCol "Grantor" (TVarchar 288) false (Some(VString ""))
      sysCol "Timestamp" (TTimestamp 0) true None
      sysCol "Table_priv" (TSet tablePrivSet) false (Some(VString ""))
      sysCol "Column_priv" (TSet columnPrivSet) false (Some(VString "")) ]

let private mysqlColumnsPrivColumns: ColumnDef list =
    [ keyCol "Host" 255
      keyCol "Db" 64
      keyCol "User" 32
      keyCol "Table_name" 64
      keyCol "Column_name" 64
      sysCol "Timestamp" (TTimestamp 0) true None
      sysCol "Column_priv" (TSet columnPrivSet) false (Some(VString "")) ]

let private mysqlGlobalGrantsColumns: ColumnDef list =
    [ keyCol "USER" 32
      keyCol "HOST" 255
      keyCol "PRIV" 32
      sysCol "WITH_GRANT_OPTION" (TEnum [ "N"; "Y" ]) false (Some(VString "N")) ]

let private mysqlRoleEdgesColumns: ColumnDef list =
    [ keyCol "FROM_HOST" 255
      keyCol "FROM_USER" 32
      keyCol "TO_HOST" 255
      keyCol "TO_USER" 32
      sysCol "WITH_ADMIN_OPTION" (TEnum [ "N"; "Y" ]) false (Some(VString "N")) ]

let private mysqlDefaultRolesColumns: ColumnDef list =
    [ keyCol "HOST" 255
      keyCol "USER" 32
      keyCol "DEFAULT_ROLE_HOST" 255
      keyCol "DEFAULT_ROLE_USER" 32 ]

let private primarySysCol name ty nullable dflt =
    { sysCol name ty nullable dflt with PrimaryKey = true }

let private currentTimestampSysCol name fsp =
    { sysCol name (TTimestamp fsp) false None with
        Default = Some DCurrentTimestamp
        OnUpdateCurrentTimestamp = true }

let private costDefaultColumn defaults =
    let branches =
        defaults
        |> List.map (fun (name, value) -> Lit(VString name), Lit(VDouble value))

    { sysCol "default_value" (TFloat false) true None with
        Generated = Some(Case(Some(Col "cost_name"), branches, None), Virtual) }

let private mysqlComponentColumns =
    [ { primarySysCol "component_id" (TInt true) false None with AutoIncrement = true }
      sysCol "component_group_id" (TInt true) false None
      sysCol "component_urn" TText false None ]

let private mysqlFuncColumns =
    [ primarySysCol "name" (TChar 64) false (Some(VString ""))
      sysCol "ret" (TTinyInt false) false (Some(VInt 0L))
      sysCol "dl" (TChar 128) false (Some(VString ""))
      sysCol "type" (TEnum [ "function"; "aggregate" ]) false None ]

let private mysqlPluginColumns =
    [ primarySysCol "name" (TVarchar 64) false (Some(VString ""))
      sysCol "dl" (TVarchar 128) false (Some(VString "")) ]

let private mysqlGeneralLogColumns =
    [ currentTimestampSysCol "event_time" 6
      sysCol "user_host" TMediumText false None
      sysCol "thread_id" (TBigInt true) false None
      sysCol "server_id" (TInt true) false None
      sysCol "command_type" (TVarchar 64) false None
      sysCol "argument" TMediumBlob false None ]

let private mysqlHelpCategoryColumns =
    [ primarySysCol "help_category_id" (TSmallInt true) false None
      { sysCol "name" (TChar 64) false None with Unique = true }
      sysCol "parent_category_id" (TSmallInt true) true None
      sysCol "url" TText false None ]

let private mysqlHelpKeywordColumns =
    [ primarySysCol "help_keyword_id" (TInt true) false None
      { sysCol "name" (TChar 64) false None with Unique = true } ]

let private mysqlHelpRelationColumns =
    [ primarySysCol "help_topic_id" (TInt true) false None
      primarySysCol "help_keyword_id" (TInt true) false None ]

let private mysqlHelpTopicColumns =
    [ primarySysCol "help_topic_id" (TInt true) false None
      { sysCol "name" (TChar 64) false None with Unique = true }
      sysCol "help_category_id" (TSmallInt true) false None
      sysCol "description" TText false None
      sysCol "example" TText false None
      sysCol "url" TText false None ]

let private mysqlSlowLogColumns =
    [ currentTimestampSysCol "start_time" 6
      sysCol "user_host" TMediumText false None
      sysCol "query_time" (TTime 6) false None
      sysCol "lock_time" (TTime 6) false None
      sysCol "rows_sent" (TInt false) false None
      sysCol "rows_examined" (TInt false) false None
      sysCol "db" (TVarchar 512) false None
      sysCol "last_insert_id" (TInt false) false None
      sysCol "insert_id" (TInt false) false None
      sysCol "server_id" (TInt true) false None
      sysCol "sql_text" TMediumBlob false None
      sysCol "thread_id" (TBigInt true) false None ]

let private mysqlEngineCostColumns =
    [ primarySysCol "engine_name" (TVarchar 64) false None
      primarySysCol "device_type" (TInt false) false None
      primarySysCol "cost_name" (TVarchar 64) false None
      sysCol "cost_value" (TFloat false) true None
      currentTimestampSysCol "last_update" 0
      sysCol "comment" (TVarchar 1024) true None
      costDefaultColumn [ "io_block_read_cost", 1.0; "memory_block_read_cost", 0.25 ] ]

let private mysqlGtidExecutedColumns =
    [ primarySysCol "source_uuid" (TChar 36) false None
      primarySysCol "interval_start" (TBigInt false) false None
      sysCol "interval_end" (TBigInt false) false None
      primarySysCol "gtid_tag" (TChar 32) false None ]

let private mysqlInnodbIndexStatsColumns =
    [ primarySysCol "database_name" (TVarchar 64) false None
      primarySysCol "table_name" (TVarchar 199) false None
      primarySysCol "index_name" (TVarchar 64) false None
      currentTimestampSysCol "last_update" 0
      primarySysCol "stat_name" (TVarchar 64) false None
      sysCol "stat_value" (TBigInt true) false None
      sysCol "sample_size" (TBigInt true) true None
      sysCol "stat_description" (TVarchar 1024) false None ]

let private mysqlInnodbTableStatsColumns =
    [ primarySysCol "database_name" (TVarchar 64) false None
      primarySysCol "table_name" (TVarchar 199) false None
      currentTimestampSysCol "last_update" 0
      sysCol "n_rows" (TBigInt true) false None
      sysCol "clustered_index_size" (TBigInt true) false None
      sysCol "sum_of_other_index_sizes" (TBigInt true) false None ]

let private mysqlNdbBinlogIndexColumns =
    [ sysCol "Position" (TBigInt true) false None
      sysCol "File" (TVarchar 255) false None
      primarySysCol "epoch" (TBigInt true) false None
      sysCol "inserts" (TInt true) false None
      sysCol "updates" (TInt true) false None
      sysCol "deletes" (TInt true) false None
      sysCol "schemaops" (TInt true) false None
      primarySysCol "orig_server_id" (TInt true) false None
      primarySysCol "orig_epoch" (TBigInt true) false None
      sysCol "gci" (TInt true) false None
      sysCol "next_position" (TBigInt true) false None
      sysCol "next_file" (TVarchar 255) false None ]

let private mysqlProcsPrivColumns =
    [ primarySysCol "Host" (TChar 255) false (Some(VString ""))
      primarySysCol "Db" (TChar 64) false (Some(VString ""))
      primarySysCol "User" (TChar 32) false (Some(VString ""))
      primarySysCol "Routine_name" (TChar 64) false (Some(VString ""))
      primarySysCol "Routine_type" (TEnum [ "FUNCTION"; "PROCEDURE" ]) false None
      sysCol "Grantor" (TVarchar 288) false (Some(VString ""))
      sysCol "Proc_priv" (TSet [ "Execute"; "Alter Routine"; "Grant" ]) false (Some(VString ""))
      currentTimestampSysCol "Timestamp" 0 ]

let private mysqlReplicationFailoverColumns =
    [ primarySysCol "Channel_name" (TChar 64) false None
      primarySysCol "Host" (TChar 255) false None
      primarySysCol "Port" (TInt true) false None
      primarySysCol "Network_namespace" (TChar 64) false None
      sysCol "Weight" (TTinyInt true) false None
      primarySysCol "Managed_name" (TChar 64) false (Some(VString "")) ]

let private mysqlReplicationFailoverManagedColumns =
    [ primarySysCol "Channel_name" (TChar 64) false None
      primarySysCol "Managed_name" (TChar 64) false (Some(VString ""))
      sysCol "Managed_type" (TChar 64) false (Some(VString ""))
      sysCol "Configuration" TJson true None ]

let private mysqlReplicationGroupConfigurationVersionColumns =
    [ primarySysCol "name" (TChar 255) false None
      sysCol "version" (TBigInt true) false None ]

let private mysqlReplicationGroupMemberActionsColumns =
    [ primarySysCol "name" (TChar 255) false None
      primarySysCol "event" (TChar 64) false None
      sysCol "enabled" TBool false None
      sysCol "type" (TChar 64) false None
      sysCol "priority" (TTinyInt true) false None
      sysCol "error_handling" (TChar 64) false None ]

let private mysqlServerCostColumns =
    [ primarySysCol "cost_name" (TVarchar 64) false None
      sysCol "cost_value" (TFloat false) true None
      currentTimestampSysCol "last_update" 0
      sysCol "comment" (TVarchar 1024) true None
      costDefaultColumn
          [ "disk_temptable_create_cost", 20.0
            "disk_temptable_row_cost", 0.5
            "key_compare_cost", 0.05
            "memory_temptable_create_cost", 1.0
            "memory_temptable_row_cost", 0.1
            "row_evaluate_cost", 0.1 ] ]

let private mysqlSlaveMasterInfoColumns =
    [ sysCol "Number_of_lines" (TInt true) false None
      sysCol "Master_log_name" TText false None
      sysCol "Master_log_pos" (TBigInt true) false None
      sysCol "Host" (TVarchar 255) true None
      sysCol "User_name" TText true None
      sysCol "User_password" TText true None
      sysCol "Port" (TInt true) false None
      sysCol "Connect_retry" (TInt true) false None
      sysCol "Enabled_ssl" TBool false None
      sysCol "Ssl_ca" TText true None
      sysCol "Ssl_capath" TText true None
      sysCol "Ssl_cert" TText true None
      sysCol "Ssl_cipher" TText true None
      sysCol "Ssl_key" TText true None
      sysCol "Ssl_verify_server_cert" TBool false None
      sysCol "Heartbeat" (TFloat false) false None
      sysCol "Bind" TText true None
      sysCol "Ignored_server_ids" TText true None
      sysCol "Uuid" TText true None
      sysCol "Retry_count" (TBigInt true) false None
      sysCol "Ssl_crl" TText true None
      sysCol "Ssl_crlpath" TText true None
      sysCol "Enabled_auto_position" TBool false None
      primarySysCol "Channel_name" (TVarchar 64) false None
      sysCol "Tls_version" TText true None
      sysCol "Public_key_path" TText true None
      sysCol "Get_public_key" TBool false None
      sysCol "Network_namespace" TText true None
      sysCol "Master_compression_algorithm" (TVarchar 64) false None
      sysCol "Master_zstd_compression_level" (TInt true) false None
      sysCol "Tls_ciphersuites" TText true None
      sysCol "Source_connection_auto_failover" TBool false (Some(VInt 0L))
      sysCol "Gtid_only" TBool false (Some(VInt 0L)) ]

let private mysqlSlaveRelayLogInfoColumns =
    [ sysCol "Number_of_lines" (TInt true) false None
      sysCol "Relay_log_name" TText true None
      sysCol "Relay_log_pos" (TBigInt true) true None
      sysCol "Master_log_name" TText true None
      sysCol "Master_log_pos" (TBigInt true) true None
      sysCol "Sql_delay" (TInt false) true None
      sysCol "Number_of_workers" (TInt true) true None
      sysCol "Id" (TInt true) true None
      primarySysCol "Channel_name" (TVarchar 64) false None
      sysCol "Privilege_checks_username" (TVarchar 32) true None
      sysCol "Privilege_checks_hostname" (TVarchar 255) true None
      sysCol "Require_row_format" TBool false None
      sysCol
          "Require_table_primary_key_check"
          (TEnum [ "STREAM"; "ON"; "OFF"; "GENERATE" ])
          false
          (Some(VString "STREAM"))
      sysCol
          "Assign_gtids_to_anonymous_transactions_type"
          (TEnum [ "OFF"; "LOCAL"; "UUID" ])
          false
          (Some(VString "OFF"))
      sysCol "Assign_gtids_to_anonymous_transactions_value" TText true None ]

let private mysqlSlaveWorkerInfoColumns =
    [ primarySysCol "Id" (TInt true) false None
      sysCol "Relay_log_name" TText false None
      sysCol "Relay_log_pos" (TBigInt true) false None
      sysCol "Master_log_name" TText false None
      sysCol "Master_log_pos" (TBigInt true) false None
      sysCol "Checkpoint_relay_log_name" TText false None
      sysCol "Checkpoint_relay_log_pos" (TBigInt true) false None
      sysCol "Checkpoint_master_log_name" TText false None
      sysCol "Checkpoint_master_log_pos" (TBigInt true) false None
      sysCol "Checkpoint_seqno" (TInt true) false None
      sysCol "Checkpoint_group_size" (TInt true) false None
      sysCol "Checkpoint_group_bitmap" TBlob false None
      primarySysCol "Channel_name" (TVarchar 64) false None ]

let private mysqlServersColumns =
    [ primarySysCol "Server_name" (TChar 64) false (Some(VString ""))
      sysCol "Host" (TChar 255) false (Some(VString ""))
      sysCol "Db" (TChar 64) false (Some(VString ""))
      sysCol "Username" (TChar 64) false (Some(VString ""))
      sysCol "Password" (TChar 64) false (Some(VString ""))
      sysCol "Port" (TInt false) false (Some(VInt 0L))
      sysCol "Socket" (TChar 64) false (Some(VString ""))
      sysCol "Wrapper" (TChar 64) false (Some(VString ""))
      sysCol "Owner" (TChar 64) false (Some(VString "")) ]

let private mysqlTimeZoneColumns =
    [ { primarySysCol "Time_zone_id" (TInt true) false None with AutoIncrement = true }
      sysCol "Use_leap_seconds" (TEnum [ "Y"; "N" ]) false (Some(VString "N")) ]

let private mysqlTimeZoneLeapSecondColumns =
    [ primarySysCol "Transition_time" (TBigInt false) false None
      sysCol "Correction" (TInt false) false None ]

let private mysqlTimeZoneNameColumns =
    [ primarySysCol "Name" (TChar 64) false None
      sysCol "Time_zone_id" (TInt true) false None ]

let private mysqlTimeZoneTransitionColumns =
    [ primarySysCol "Time_zone_id" (TInt true) false None
      primarySysCol "Transition_time" (TBigInt false) false None
      sysCol "Transition_type_id" (TInt true) false None ]

let private mysqlTimeZoneTransitionTypeColumns =
    [ primarySysCol "Time_zone_id" (TInt true) false None
      primarySysCol "Transition_type_id" (TInt true) false None
      sysCol "Offset" (TInt false) false (Some(VInt 0L))
      sysCol "Is_DST" (TTinyInt true) false (Some(VInt 0L))
      sysCol "Abbreviation" (TChar 8) false (Some(VString "")) ]

let private mysqlPasswordHistoryColumns =
    [ primarySysCol "Host" (TChar 255) false (Some(VString ""))
      primarySysCol "User" (TChar 32) false (Some(VString ""))
      { primarySysCol "Password_timestamp" (TTimestamp 6) false None with Default = Some DCurrentTimestamp }
      sysCol "Password" TText true None ]

let private mysqlProxiesPrivColumns =
    [ primarySysCol "Host" (TChar 255) false (Some(VString ""))
      primarySysCol "User" (TChar 32) false (Some(VString ""))
      primarySysCol "Proxied_host" (TChar 255) false (Some(VString ""))
      primarySysCol "Proxied_user" (TChar 32) false (Some(VString ""))
      sysCol "With_grant" TBool false (Some(VInt 0L))
      sysCol "Grantor" (TVarchar 288) false (Some(VString ""))
      { sysCol "Timestamp" (TTimestamp 0) false None with
          Default = Some DCurrentTimestamp
          OnUpdateCurrentTimestamp = true } ]

let private rootDynamicGrantRows =
    Privileges.dynamic
    |> List.map (fun privilege -> [| VString "root"; VString "%"; VString privilege; VString "Y" |])

let private rootProxyGrantRow =
    SystemCatalog.ProxyGrant.row "root" "%" "" "" true "boot@" (Functions.truncateToSecond DateTime.Now)

/// The bootstrap `root`@`%` row: every static privilege 'Y', empty
/// authentication_string (= no password; the handshake accepts only an
/// empty offered password for it), remaining columns their type's rest
/// state.
let private rootUserRow: Value[] =
    mysqlUserColumns
    |> List.map (fun c ->
        match c.Name with
        | "Host" -> VString "%"
        | "User" -> VString "root"
        | "plugin" -> VString "caching_sha2_password"
        | "authentication_string" -> VString ""
        | n when n.EndsWith "_priv" -> VString "Y"
        | _ ->
            match c.Default with
            | Some(DConst v) -> v
            | _ ->
                match c.Type with
                | TBlob -> VBytes [||]
                | _ -> VNull)
    |> List.toArray

let private sysTableWithIndexes (name: string) (columns: ColumnDef list) (indexes: IndexDef list) (rows: Value[] list) : Table =
    let table =
        { OriginalName = name
          SchemaRevision = nextSchemaRevision ()
          ReadLayoutRevision = newReadLayoutRevision ()
          ReadIndexRevisions = newReadIndexRevisions indexes
          UnavailableReadIndexes = Set.empty
          Columns = columns
          RowsArray = RowStore.ofSeq rows
          NextAutoId = 1L
          Indexes = indexes
          ForeignKeys = []
          TableCharset = None
          TableCollation = None
          TableComment = ""
          Partitioning = None
          CreateTime = DateTime.Now
          Statistics = None
          UniqueIndex = Map.empty
          SecondaryIndex = Map.empty
          SecondaryOrder = Map.empty
          FullTextIndexes = Map.empty
          SpatialIndexes = Map.empty }

    // `rebuildUniqueIndex` directly, not `reindexTable`: the latter bumps the
    // replay-cost counter tests use to catch per-event reindexing, and
    // bootstrap isn't replay.
    { table with
        UniqueIndex = rebuildUniqueIndex table
        SecondaryIndex = rebuildSecondaryIndex table
        SecondaryOrder = withoutIndexExpressionDiagnostics (fun () -> rebuildSecondaryOrder table)
        FullTextIndexes = rebuildFullTextIndexes table
        SpatialIndexes = rebuildSpatialIndexes table }

let private sysTable name columns rows =
    sysTableWithIndexes name columns [] rows

/// A registered virtual table dressed up as a rowless catalog `Table`, so
/// the `SHOW COLUMNS`/`DESCRIBE`/`SHOW CREATE TABLE`/`SHOW INDEX` renderers
/// (which all resolve through `InformationSchema.findTable`, catalog-only)
/// can describe what `SHOW TABLES` already advertises — MySQL never lists a
/// table it can't describe. Rows deliberately absent: introspection reads
/// metadata, and data reads go through the executor's overlay.
let virtualTableStub (vt: Functions.VirtualTable) : Table = sysTable vt.Name vt.Columns []

/// `mysql.triggers` — fsdb's row-backed trigger catalog (real MySQL keeps
/// triggers in the data dictionary; a plain system table means trigger
/// rows ride ordinary WAL row events with zero codec changes, the same
/// persistence route `mysql.user` accounts take). One row per trigger;
/// `action_statement` is the raw body text after `FOR EACH ROW`, re-parsed
/// at fire time (see `Ast.CreateTrigger`).
let mysqlTriggersColumns: ColumnDef list =
    [ keyCol "trigger_name" 64
      keyCol "trigger_schema" 64
      sysCol "event_table" (TChar 64) false (Some(VString ""))
      sysCol "action_timing" (TChar 6) false (Some(VString "AFTER"))
      sysCol "event_manipulation" (TChar 6) false (Some(VString "INSERT"))
      sysCol "action_statement" TText false (Some(VString ""))
      sysCol "created" (TDateTime 2) true None
      // The account a body runs as (`user@%`, MySQL's CHAR(93) width) —
      // bodies are privilege-checked against this at fire time, not against
      // the inserting session, so a trigger can't lend its invoker the
      // definer's reach.
      sysCol "definer" (TChar 93) false (Some(VString ""))
      sysCol "action_order" (TInt false) false (Some(VInt 1L))
      sysCol "sql_mode" TText false (Some(VString SystemCatalog.StoredExecutionContext.legacySqlMode))
      sysCol "character_set_client" (TChar 64) false (Some(VString SystemCatalog.StoredExecutionContext.legacyCharacterSetClient))
      sysCol "collation_connection" (TChar 64) false (Some(VString SystemCatalog.StoredExecutionContext.legacyCollationConnection))
      sysCol "database_collation" (TChar 64) false (Some(VString SystemCatalog.StoredExecutionContext.legacyDatabaseCollation)) ]

/// `mysql.views` — fsdb's row-backed view catalog. Definitions are stored as
/// SQL text and resolved through the ordinary SELECT executor, so the rows
/// ride WAL/snapshot persistence without a separate object codec.
let mysqlViewsColumns: ColumnDef list =
    [ keyCol "view_name" 64
      keyCol "view_schema" 64
      sysCol "view_definition" TText false (Some(VString ""))
      sysCol "column_names" TText false (Some(VString ""))
      sysCol "created" (TDateTime 2) true None
      sysCol "definer" (TChar 93) false (Some(VString ""))
      sysCol "check_option" (TChar 8) false (Some(VString "NONE"))
      sysCol "security_type" (TChar 7) false (Some(VString "DEFINER"))
      sysCol "algorithm" (TChar 9) false (Some(VString "UNDEFINED"))
      sysCol "collation_connection" (TVarchar 64) false (Some(VString "utf8mb4_0900_ai_ci"))
      sysCol "character_set_client" (TVarchar 64) false (Some(VString "utf8mb4")) ]

let mysqlRoutinesColumns: ColumnDef list =
    [ keyCol "routine_schema" 64
      keyCol "routine_name" 64
      sysCol "routine_definition" TText false (Some(VString ""))
      sysCol "created" (TDateTime 2) false None
      sysCol "definer" (TChar 93) false (Some(VString ""))
      sysCol "parameter_definition" TText false (Some(VString ""))
      sysCol "security_type" (TChar 7) false (Some(VString "DEFINER"))
      sysCol "sql_mode" TText false (Some(VString SystemCatalog.Trigger.legacySqlMode))
      sysCol "character_set_client" (TChar 64) false (Some(VString SystemCatalog.Trigger.legacyCharacterSetClient))
      sysCol "collation_connection" (TChar 64) false (Some(VString SystemCatalog.Trigger.legacyCollationConnection))
      sysCol "database_collation" (TChar 64) false (Some(VString SystemCatalog.Trigger.legacyDatabaseCollation))
      sysCol "routine_comment" TText false (Some(VString ""))
      sysCol "last_altered" (TDateTime 2) true None
      sysCol "sql_data_access" (TChar 17) false (Some(VString "CONTAINS SQL")) ]

let mysqlStoredFunctionsColumns: ColumnDef list =
    [ keyCol "function_schema" 64
      keyCol "function_name" 64
      sysCol "return_type" TText false (Some(VString ""))
      sysCol "function_definition" TText false (Some(VString ""))
      sysCol "created" (TDateTime 2) false None
      sysCol "definer" (TChar 93) false (Some(VString ""))
      sysCol "parameter_definition" TText false (Some(VString ""))
      sysCol "security_type" (TChar 7) false (Some(VString "DEFINER"))
      sysCol "is_deterministic" (TChar 3) false (Some(VString "NO"))
      sysCol "sql_data_access" (TChar 17) false (Some(VString "CONTAINS SQL"))
      sysCol "sql_mode" TText false (Some(VString SystemCatalog.StoredExecutionContext.legacySqlMode))
      sysCol "character_set_client" (TChar 64) false (Some(VString SystemCatalog.StoredExecutionContext.legacyCharacterSetClient))
      sysCol "collation_connection" (TChar 64) false (Some(VString SystemCatalog.StoredExecutionContext.legacyCollationConnection))
      sysCol "database_collation" (TChar 64) false (Some(VString SystemCatalog.StoredExecutionContext.legacyDatabaseCollation))
      sysCol "routine_comment" TText false (Some(VString ""))
      sysCol "last_altered" (TDateTime 2) true None ]

let mysqlEventsColumns: ColumnDef list =
    [ keyCol "event_schema" 64
      keyCol "event_name" 64
      sysCol "schedule_definition" TText false (Some(VString ""))
      sysCol "event_definition" TText false (Some(VString ""))
      sysCol "created" (TDateTime 2) false None
      sysCol "definer" (TChar 93) false (Some(VString ""))
      sysCol "status" (TChar 21) false (Some(VString "ENABLED"))
      sysCol "on_completion" (TChar 12) false (Some(VString "NOT PRESERVE"))
      sysCol "event_comment" (TVarchar 2048) false (Some(VString ""))
      sysCol "last_altered" (TDateTime 2) true None
      sysCol "last_executed" (TDateTime 0) true None
      sysCol "sql_mode" TText false (Some(VString SystemCatalog.StoredExecutionContext.legacySqlMode))
      sysCol "time_zone" (TChar 64) false (Some(VString "SYSTEM"))
      sysCol "character_set_client" (TChar 64) false (Some(VString SystemCatalog.StoredExecutionContext.legacyCharacterSetClient))
      sysCol "collation_connection" (TChar 64) false (Some(VString SystemCatalog.StoredExecutionContext.legacyCollationConnection))
      sysCol "database_collation" (TChar 64) false (Some(VString SystemCatalog.StoredExecutionContext.legacyDatabaseCollation))
      sysCol "originator" (TBigInt true) false (Some(VUInt 1UL))
      sysCol "execute_at" (TDateTime 0) true None
      sysCol "interval_value" TText true None
      sysCol "interval_field" (TChar 32) true None
      sysCol "starts" (TDateTime 0) true None
      sysCol "ends" (TDateTime 0) true None ]

/// Row-backed CHECK definitions. Keeping these beside views/triggers avoids
/// changing the binary Table snapshot layout: ordinary row WAL events carry
/// every definition, while the executor binds and evaluates the clause
/// against the final candidate row before publication.
let mysqlCheckConstraintsColumns: ColumnDef list =
    [ keyCol "constraint_name" 64
      keyCol "constraint_schema" 64
      keyCol "table_name" 64
      sysCol "check_clause" TText false (Some(VString ""))
      sysCol "enforced" (TChar 3) false (Some(VString "YES"))
      sysCol "column_name" (TVarchar 64) true None
      sysCol "generated_name" (TChar 3) false (Some(VString "NO"))
      sysCol "ordinal_position" (TInt true) false (Some(VInt 1L)) ]

let private mysqlCompatibilityTableDefs =
    [ "component", mysqlComponentColumns
      "engine_cost", mysqlEngineCostColumns
      "func", mysqlFuncColumns
      "general_log", mysqlGeneralLogColumns
      "gtid_executed", mysqlGtidExecutedColumns
      "help_category", mysqlHelpCategoryColumns
      "help_keyword", mysqlHelpKeywordColumns
      "help_relation", mysqlHelpRelationColumns
      "help_topic", mysqlHelpTopicColumns
      "innodb_index_stats", mysqlInnodbIndexStatsColumns
      "innodb_table_stats", mysqlInnodbTableStatsColumns
      "ndb_binlog_index", mysqlNdbBinlogIndexColumns
      "password_history", mysqlPasswordHistoryColumns
      "plugin", mysqlPluginColumns
      "procs_priv", mysqlProcsPrivColumns
      "proxies_priv", mysqlProxiesPrivColumns
      "replication_asynchronous_connection_failover", mysqlReplicationFailoverColumns
      "replication_asynchronous_connection_failover_managed", mysqlReplicationFailoverManagedColumns
      "replication_group_configuration_version", mysqlReplicationGroupConfigurationVersionColumns
      "replication_group_member_actions", mysqlReplicationGroupMemberActionsColumns
      "server_cost", mysqlServerCostColumns
      "servers", mysqlServersColumns
      "slave_master_info", mysqlSlaveMasterInfoColumns
      "slave_relay_log_info", mysqlSlaveRelayLogInfoColumns
      "slave_worker_info", mysqlSlaveWorkerInfoColumns
      "slow_log", mysqlSlowLogColumns
      "time_zone", mysqlTimeZoneColumns
      "time_zone_leap_second", mysqlTimeZoneLeapSecondColumns
      "time_zone_name", mysqlTimeZoneNameColumns
      "time_zone_transition", mysqlTimeZoneTransitionColumns
      "time_zone_transition_type", mysqlTimeZoneTransitionTypeColumns ]

let private mysqlCompatibilityTableIndexes =
    let grantor =
        { Name = "Grantor"
          GeneratedForForeignKey = false
          KeyColumns =
            [ { Name = "Grantor"
                PrefixLength = None
                Transform = None
                Direction = Asc } ]
          Unique = false
          Visible = true
          Kind = BTree }

    Map.ofList [ "procs_priv", [ grantor ] ]

let private compatibilityIndexes name =
    Map.tryFind name mysqlCompatibilityTableIndexes |> Option.defaultValue []

let private compatibilityRows name =
    let timestamp =
        let now = DateTime.Now
        VDateTime(now.AddTicks(-(now.Ticks % TimeSpan.TicksPerSecond)))

    let engineCost costName =
        [| VString "default"; VInt 0L; VString costName; VNull; timestamp; VNull; VNull |]

    let serverCost costName =
        [| VString costName; VNull; timestamp; VNull; VNull |]

    match name with
    | "engine_cost" -> [ engineCost "io_block_read_cost"; engineCost "memory_block_read_cost" ]
    | "server_cost" ->
        [ serverCost "disk_temptable_create_cost"
          serverCost "disk_temptable_row_cost"
          serverCost "key_compare_cost"
          serverCost "memory_temptable_create_cost"
          serverCost "memory_temptable_row_cost"
          serverCost "row_evaluate_cost" ]
    | "replication_group_configuration_version" ->
        [ [| VString "replication_group_member_actions"; VUInt 1UL |] ]
    | "replication_group_member_actions" ->
        [ [| VString "mysql_disable_super_read_only_if_primary"
             VString "AFTER_PRIMARY_ELECTION"
             VInt 1L
             VString "INTERNAL"
             VUInt 1UL
             VString "IGNORE" |]
          [| VString "mysql_start_failover_channels_if_primary"
             VString "AFTER_PRIMARY_ELECTION"
             VInt 1L
             VString "INTERNAL"
             VUInt 10UL
             VString "CRITICAL" |] ]
    | "proxies_priv" -> [ rootProxyGrantRow ]
    | _ -> []

let private mysqlSystemDatabase () : Database =
    ([ "user", sysTable "user" mysqlUserColumns [ rootUserRow ]
       "db", sysTable "db" mysqlDbColumns []
       "tables_priv", sysTable "tables_priv" mysqlTablesPrivColumns []
       "columns_priv", sysTable "columns_priv" mysqlColumnsPrivColumns []
       "global_grants", sysTable "global_grants" mysqlGlobalGrantsColumns rootDynamicGrantRows
       "role_edges", sysTable "role_edges" mysqlRoleEdgesColumns []
       "default_roles", sysTable "default_roles" mysqlDefaultRolesColumns []
       "triggers", sysTable "triggers" mysqlTriggersColumns []
       "views", sysTable "views" mysqlViewsColumns []
       "routines", sysTable "routines" mysqlRoutinesColumns []
       "functions", sysTable "functions" mysqlStoredFunctionsColumns []
       "events", sysTable "events" mysqlEventsColumns []
       "check_constraints", sysTable "check_constraints" mysqlCheckConstraintsColumns []
       databaseDefaultsTable, sysTable databaseDefaultsTable databaseDefaultsColumns [] ]
     @ (mysqlCompatibilityTableDefs
        |> List.map (fun (name, columns) ->
            name,
            sysTableWithIndexes name columns (compatibilityIndexes name) (compatibilityRows name))))
    |> Map.ofList

/// Restores catalog tables absent from snapshots written by older versions.
let ensureMysqlSchema (store: Store) : unit =
    store.Databases.TryAdd("mysql", ref (mysqlSystemDatabase ())) |> ignore

    let dbRef = store.Databases.["mysql"]

    let ensureTable name columns indexes rows =
        match Map.tryFind name dbRef.Value with
        | None -> dbRef.Value <- Map.add name (sysTableWithIndexes name columns indexes rows) dbRef.Value
        | Some table ->
            let retainedColumns =
                if table.Columns.Length > columns.Length then
                    List.skip columns.Length table.Columns
                else
                    []

            let currentColumns = columns @ retainedColumns
            let addedColumns = currentColumns |> List.skip table.Columns.Length
            let defaultValues =
                addedColumns
                |> List.map (fun column -> match column.Default with Some(DConst value) -> value | _ -> VNull)
                |> Array.ofList

            let addedIndexes =
                indexes
                |> List.filter (fun required ->
                    table.Indexes
                    |> List.exists (fun existing ->
                        existing.Name.Equals(required.Name, StringComparison.OrdinalIgnoreCase))
                    |> not)

            if table.Columns <> currentColumns || not addedIndexes.IsEmpty then
                let indexes = table.Indexes @ addedIndexes
                let updated =
                    { table with
                        Columns = currentColumns
                        Indexes = indexes
                        RowsArray = table.RowsArray |> RowStore.map (fun row -> Array.append row defaultValues) }

                dbRef.Value <-
                    Map.add
                        name
                        { updated with
                            UniqueIndex = rebuildUniqueIndex updated
                            SecondaryIndex = rebuildSecondaryIndex updated
                            SecondaryOrder = withoutIndexExpressionDiagnostics (fun () -> rebuildSecondaryOrder updated)
                            FullTextIndexes = rebuildFullTextIndexes updated
                            SpatialIndexes = rebuildSpatialIndexes updated }
                        dbRef.Value

    // Old trigger rows receive an empty definer and therefore fail closed;
    // treating a missing identity as root would turn catalog migration into
    // a privilege escalation.
    [ "triggers", mysqlTriggersColumns
      "views", mysqlViewsColumns
      "routines", mysqlRoutinesColumns
      "functions", mysqlStoredFunctionsColumns
      "events", mysqlEventsColumns
      "check_constraints", mysqlCheckConstraintsColumns
      databaseDefaultsTable, databaseDefaultsColumns
      "global_grants", mysqlGlobalGrantsColumns
      "role_edges", mysqlRoleEdgesColumns
      "default_roles", mysqlDefaultRolesColumns ]
    |> List.iter (fun (name, columns) -> ensureTable name columns [] [])

    mysqlCompatibilityTableDefs
    |> List.iter (fun (name, columns) ->
        ensureTable name columns (compatibilityIndexes name) (compatibilityRows name))

let private withBootstrapRows rows table =
    let updated = { table with RowsArray = table.RowsArray.AddRange rows }

    { updated with
        UniqueIndex = rebuildUniqueIndex updated
        SecondaryIndex = rebuildSecondaryIndex updated
        SecondaryOrder = withoutIndexExpressionDiagnostics (fun () -> rebuildSecondaryOrder updated)
        FullTextIndexes = rebuildFullTextIndexes updated
        SpatialIndexes = rebuildSpatialIndexes updated }

let private ensureRootProxyGrantIn (dbRef: Database ref) =
    let table = dbRef.Value.["proxies_priv"]

    let exists =
        table.Rows
        |> List.exists (fun row ->
            SystemCatalog.ProxyGrant.tryRead row
            |> Option.exists (fun grant ->
                grant.GranteeName = "root"
                && grant.GranteeHost = "%"
                && grant.ProxiedName = ""
                && grant.ProxiedHost = ""))

    if not exists then
        dbRef.Value <- Map.add "proxies_priv" (withBootstrapRows [ rootProxyGrantRow ] table) dbRef.Value

let ensureRootProxyGrant (store: Store) : unit =
    ensureMysqlSchema store
    ensureRootProxyGrantIn store.Databases.["mysql"]

let ensureRootGrants (store: Store) : unit =
    ensureMysqlSchema store
    let dbRef = store.Databases.["mysql"]
    let table = dbRef.Value.["global_grants"]

    let granted =
        table.Rows
        |> List.choose (fun row ->
            match row with
            | [| VString user; VString host; VString privilege; _ |]
                when user = "root" && host = "%" -> Some(privilege.ToUpperInvariant())
            | _ -> None)
        |> Set.ofList

    let missing =
        rootDynamicGrantRows
        |> List.filter (fun row ->
            match row with
            | [| _; _; VString privilege; _ |] -> Set.contains privilege granted |> not
            | _ -> false)

    if not missing.IsEmpty then
        dbRef.Value <-
            Map.add "global_grants" (withBootstrapRows missing table) dbRef.Value

    ensureRootProxyGrantIn dbRef

let create () : Store =
    let databases = ConcurrentDictionary<string, Database ref>()
    databases.[defaultDatabase] <- ref Map.empty
    databases.["mysql"] <- ref (mysqlSystemDatabase ())

    { Databases = databases
      ForeignKeyChecks = true
      ExecutionSettings = ExecutionSettings.defaults
      FullTextWordLengths = StorageOptions.defaultWordLengths
      FullTextCacheSize = StorageOptions.defaults.FullTextCacheSize
      FullTextTotalCacheSize = StorageOptions.defaults.FullTextTotalCacheSize
      FullTextCachePressure = newFullTextCachePressure ()
      NgramTokenSize = FullText.ngramTokenSize
      MaintainsRowIndexes = true
      FullTextStopwordsEnabled = true
      FullTextStopwordSettings = lazy { Source = None; Policy = FullText.StopwordPolicy.BuiltIn }
      TableShadows = Map.empty
      VirtualTables = Map.empty
      OnCommit = ResizeArray()
      Durability = { Sink = None }
      PendingEvents = None
      Lock = obj ()
      DatabaseDdlLock = obj ()
      CatalogPublication = CatalogPublicationGate()
      ReferentialSchemaLock = new ReaderWriterLockSlim(LockRecursionPolicy.SupportsRecursion)
      CommitLock = obj ()
      RowLocks = ConcurrentDictionary(StringComparer.OrdinalIgnoreCase)
      KeyLocks = ConcurrentDictionary(StringComparer.OrdinalIgnoreCase)
      ConsistentReadViews = ConcurrentDictionary()
      UnavailableReadLayouts = Set.empty
      HasUnavailableReadIndexes = false
      AutoIncrementCounters = ConcurrentDictionary(StringComparer.OrdinalIgnoreCase)
      LockWaits =
        { SyncRoot = obj ()
          Edges = Dictionary() }
      AccountResources = ConcurrentDictionary()
      PreparedXas = ConcurrentDictionary()
      TimeZones = ConcurrentDictionary(StringComparer.OrdinalIgnoreCase)
      RowLockSequence = StrongBox 0L
      TransactionLocks = None }

/// The parent table's persistent unique-key index for exactly the column
/// order `refIdxs` resolves to, if one of its PK/UNIQUE groups matches —
/// the hash-index fast path `checkFkParent` uses for "does a parent row
/// with this key exist". `None` when no such group exists (every real
/// MySQL FK references a unique/PK constraint of the parent in matching
/// column order, so this only misses on stale/malformed FK metadata) —
/// `checkFkParent` falls back to a full scan in that case.
let private parentUniqueIndex (parent: Table) (refIdxs: int list) : Map<string, RowId> option =
    uniqueKeyGroups parent
    |> List.tryPick (fun group ->
        if group.Indices = refIdxs && indexesWholeColumns group then
            Map.tryFind group.Name parent.UniqueIndex
        else
            None)

/// A self-FK extends `Mutable` row by row; `Fixed` reuses a parent index.
type private ParentKeySource =
    | Mutable of HashSet<string>
    | Fixed of Map<string, RowId>

let private parentKeySourceContains (key: string) (source: ParentKeySource) : bool =
    match source with
    | Mutable set -> set.Contains key
    | Fixed idx -> Map.containsKey key idx

let private parentKeySourceAdd (key: string) (source: ParentKeySource) : unit =
    match source with
    | Mutable set -> set.Add key |> ignore
    | Fixed _ -> () // A non-self FK's parent can't change mid-statement.

let private tableAt (store: Store) (dbName: string) (tableName: string) : Table option =
    tableSnapshot store dbName tableName |> Result.toOption

type HandlerIndexRows =
    { Name: string
      Columns: ColumnDef list
      ColumnIndices: int list
      PrefixLengths: int option list
      Transforms: IndexTransform option list
      Rows: (RowId * Value list * Value[]) list }

let handlerNaturalRows (table: Table) : (RowId * Value[]) list =
    table.RowsArray.Indexed |> List.ofSeq

let tryHandlerIndexRows (table: Table) (indexName: string) : HandlerIndexRows option =
    rangeKeyGroups table
    |> List.tryFind (fun group -> group.Name.Equals(indexName, StringComparison.OrdinalIgnoreCase))
    |> Option.bind (fun group ->
        table.SecondaryOrder
        |> Map.tryFind group.Name
        |> Option.map (fun entries ->
            { Name = group.Name
              Columns = table.Columns
              ColumnIndices = group.Indices
              PrefixLengths = group.PrefixLengths
              Transforms = group.Transforms
              Rows =
                entries
                |> Seq.choose (fun entry ->
                    table.RowsArray.TryFind entry.RowId
                    |> Option.map (fun row -> entry.RowId, entry.Values, row))
                |> List.ofSeq }))

let coerceHandlerIndexValues
    (store: Store)
    (index: HandlerIndexRows)
    (values: Value list)
    : Result<Value list, StorageError> =
    if values.IsEmpty || values.Length > index.ColumnIndices.Length then
        Error(ColumnCountMismatch(values.Length, index.ColumnIndices.Length))
    else
        List.zip3
            (index.ColumnIndices |> List.take values.Length)
            (index.PrefixLengths |> List.take values.Length)
            (index.Transforms |> List.take values.Length)
        |> List.zip values
        |> traverse (fun (value, (columnIndex, prefixLength, transform)) ->
            Diagnostics.suppress (fun () -> coerceValueWithMode (temporalCoercionMode store) index.Columns.[columnIndex] value)
            |> Result.map (projectIndexValue index.Name None index.Columns.[columnIndex] prefixLength transform))

let compareHandlerIndexValues (index: HandlerIndexRows) (left: Value list) (right: Value list) : int =
    let count = min left.Length right.Length
    let collations = index.ColumnIndices |> List.take count |> List.map (fun column -> index.Columns.[column].Collation)
    compareIndexedKeys collations (List.replicate count Asc) (List.take count left) (List.take count right)

type EqualityIndex =
    { Name: string
      ColumnIndices: int list
      PrefixLengths: int option list
      Transforms: IndexTransform option list
      Unique: bool }

    member index.UsesWholeStoredValues =
        index.PrefixLengths |> List.forall Option.isNone
        && index.Transforms |> List.forall Option.isNone

type EqualityIndexMatch =
    { Index: EqualityIndex
      KeyColumnCount: int }

    member matched.Name = matched.Index.Name
    member matched.ColumnIndices = matched.Index.ColumnIndices |> List.take matched.KeyColumnCount
    member matched.PrefixLengths = matched.Index.PrefixLengths |> List.take matched.KeyColumnCount
    member matched.Transforms = matched.Index.Transforms |> List.take matched.KeyColumnCount
    member matched.UsesFullKey = matched.KeyColumnCount = matched.Index.ColumnIndices.Length
    member matched.Unique = matched.UsesFullKey && matched.Index.Unique

    member matched.UsesWholeStoredValues =
        matched.PrefixLengths |> List.forall Option.isNone
        && matched.Transforms |> List.forall Option.isNone

let private equalityIndex unique (group: IndexKeyGroup) =
    { Name = group.Name
      ColumnIndices = group.Indices
      PrefixLengths = group.PrefixLengths
      Transforms = group.Transforms
      Unique = unique }

let internal equalityIndexesForTransform
    (table: Table)
    (columnName: string)
    (transform: IndexTransform option)
    : EqualityIndex list =
    match resolveColumn table.Columns columnName with
    | Error _ -> []
    | Ok index ->
        let matching (group: SingleColumnKeyGroup) =
            group.ColumnIndex = index
            && FunctionalIndex.sameLookupTransform table.Columns.[index] transform group.Transform
        let unique =
            uniqueKeyGroups table
            |> visibleGroups
            |> List.choose trySingleColumnKeyGroup
            |> List.filter matching
            |> List.map (fun group -> equalityIndex true group.Group)
        let secondary =
            secondaryKeyGroups table
            |> visibleGroups
            |> List.choose trySingleColumnKeyGroup
            |> List.filter (fun group ->
                matching group && Map.containsKey group.Group.Name table.SecondaryIndex)
            |> List.map (fun group -> equalityIndex false group.Group)
        unique @ secondary

let internal tryEqualityIndexForTransform table columnName transform =
    equalityIndexesForTransform table columnName transform |> List.tryHead

/// Finds a stored-column equality index, preferring a unique key.
let tryEqualityIndex (table: Table) (columnName: string) : EqualityIndex option =
    tryEqualityIndexForTransform table columnName None

let private exactProbeValue (store: Store) (table: Table) (index: int) (value: Value) : Value option =
    let column = table.Columns.[index]
    let doubleStringProbe =
        match column.Type, value with
        | TDouble _, VString text ->
            let leadingNumber, _ = Value.coerceLeadingDouble text
            match Double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture) with
            | true, number when Double.IsFinite number -> Some(VDouble number)
            | true, number when Double.IsInfinity number && abs leadingNumber = Double.MaxValue ->
                Some(VDouble number)
            | _ ->
                // A malformed overflow may have been clamped to MaxValue;
                // leave that ambiguous boundary on the scan path.
                if abs leadingNumber = Double.MaxValue then None else Some(VDouble leadingNumber)
        | _ -> None
    let integerColumn =
        match column.Type with
        | TTinyInt _ | TBool | TSmallInt _ | TMediumInt _ | TInt _ | TBigInt _ | TYear -> true
        | _ -> false

    let exactIntegralDouble =
        match value with
        // Join probes can still use approximate integer/DOUBLE comparison.
        // Above this range a DOUBLE can tie neighboring BIGINT values, so
        // only values in the injective range may become one stored key.
        | VDouble number ->
            integerColumn
            && System.Double.IsFinite number
            && number = truncate number
            && abs number < 9007199254740991.0
        | _ -> false

    let exactIntegralDecimal =
        match value with
        | VDecimal number -> integerColumn && System.Decimal.Truncate number = number
        | _ -> false

    let exactPositiveUnsigned =
        match value with
        | VUInt number -> integerColumn && number <= uint64 Int64.MaxValue
        | _ -> false

    let exactNonNegativeSigned =
        match value with
        | VInt number -> integerColumn && number >= 0L
        | _ -> false

    let coerced =
        match column.Type, value with
        // These numeric conversions cannot warn. The exactness checks below
        // still reject bounds that change value during conversion.
        | TInt false, VInt number when number >= int64 Int32.MinValue && number <= int64 Int32.MaxValue ->
            Ok value
        | TBigInt false, VInt _ -> Ok value
        | TDouble false, VDouble number when Double.IsFinite number && column.NumericDisplay.IsNone -> Ok value
        | TDouble false, VInt number when column.NumericDisplay.IsNone -> Ok(VDouble(float number))
        | TDouble false, VUInt number when column.NumericDisplay.IsNone -> Ok(VDouble(float number))
        | TDouble false, VDecimal number when column.NumericDisplay.IsNone -> Ok(VDouble(float number))
        | _ -> Diagnostics.suppress (fun () -> coerceValueWithMode (temporalCoercionMode store) column value)

    match doubleStringProbe, coerced with
    | Some probe, _ -> Some probe
    | None, Ok coerced when coerced = Value.materialize value -> Some coerced
    | None, Ok(VDecimal _ as normalized) ->
        match value with
        | VInt _ | VUInt _ when Value.compare value normalized = 0 -> Some normalized
        | _ -> None
    | None, Ok coerced when exactIntegralDouble ->
        match coerced, value with
        | VInt integer, VDouble bound when Value.compareIntegerToDouble (bigint integer) bound = 0 -> Some coerced
        | VUInt integer, VDouble bound when Value.compareIntegerToDouble (bigint integer) bound = 0 -> Some coerced
        | _ -> None
    | None, Ok coerced when exactIntegralDecimal ->
        match coerced, value with
        | VInt integer, VDecimal bound when decimal integer = bound -> Some coerced
        | VUInt integer, VDecimal bound when decimal integer = bound -> Some coerced
        | _ -> None
    | None, Ok coerced when exactPositiveUnsigned ->
        match coerced, value with
        | VInt integer, VUInt bound when integer >= 0L && uint64 integer = bound -> Some coerced
        | _ -> None
    | None, Ok coerced when exactNonNegativeSigned ->
        match coerced, value with
        | VUInt integer, VInt bound when uint64 bound = integer -> Some coerced
        | _ -> None
    | _ -> None

let private exactPrimaryValues store table indices values =
    List.zip indices values
    |> traverse (fun (index, value) ->
        match exactProbeValue store table index value with
        | Some exact when exact <> VNull -> Ok exact
        | _ -> Error())
    |> Result.toOption

let private tryExactWriteLockTargets (store: Store) (table: Table) name (values: Value list) =
    uniqueKeyGroups table
    |> List.tryFind (fun group -> group.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
    |> Option.filter (fun group -> sameLength group.Indices values)
    |> Option.bind (fun group ->
        exactPrimaryValues store table group.Indices values
        |> Option.map (fun exact ->
            let key = encodeEqualityValues table.Columns group.Indices exact
            let rowId = table.UniqueIndex |> Map.tryFind group.Name |> Option.bind (Map.tryFind key)

            { RowIds = Option.toList rowId
              Keys = [ uniqueKeyLockName group key ] }))

/// Claims an exact primary key even before its row appears in the snapshot.
let internal tryPrimaryWriteLockTargets store table values =
    tryExactWriteLockTargets store table "PRIMARY" values

let internal tryUniqueWriteLockTargets store table (index: EqualityIndex) values =
    if index.Unique && index.UsesWholeStoredValues then tryExactWriteLockTargets store table index.Name values
    else None

/// An exclusive secondary read also locks the underlying primary record.
let internal acquireSecondaryUpdateTargets timeout (store: Store) database tableName (table: Table) name wait rowIds =
    let keys =
        uniqueKeyGroups table
        |> List.tryFind (fun group -> group.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
        |> Option.map (fun group ->
            withoutIndexExpressionDiagnostics (fun () ->
                rowIds |> List.choose (fun rowId ->
                    table.RowsArray.TryFind rowId
                    |> Option.bind (encodeUniqueKey table.Columns group)
                    |> Option.map (uniqueKeyLockName group))))
        |> Option.defaultValue []
    let keys = secondaryRecordKeys name rowIds @ keys
    let claim policy () =
        withWriteLocksForContextUsing store.TransactionLocks timeout policy false store database tableName rowIds keys (fun () -> rowIds)
    match wait with
    | WaitForLocks -> claim WaitUntilAvailable ()
    | NoWait -> claim FailIfUnavailable ()
    | SkipLocked ->
        try withTransactionLockCheckpoint store (claim FailIfUnavailable)
        with LockNowait _ -> []

let private rowAtClaimedUniqueKey (table: Table) (key: string) =
    let separator = key.IndexOf '\u0000'
    if separator <= 0 then None
    else
        let group = key.Substring(0, separator)
        let value = key.Substring(separator + 1)
        Map.tryFind group table.UniqueIndex |> Option.bind (Map.tryFind value)

let internal rowsAtClaimedUniqueKeys store database tableName keys =
    match keys with
    | [] -> []
    | _ ->
        tableAt store database tableName
        |> Option.map (fun table -> keys |> List.choose (rowAtClaimedUniqueKey table))
        |> Option.defaultValue []

/// A successful search protects the row. A miss needs a retained gap in
/// this table's lock namespace after the temporary search claim is released.
let internal holdsPointRead (store: Store) (database: string) tableName key =
    let database, name = database.ToLowerInvariant(), normalizeTableName tableName
    match store.TransactionLocks, tableAt store database name with
    | Some context, Some table ->
        match rowAtClaimedUniqueKey table key with
        | Some id ->
            lock context.LockClaims (fun () ->
                context.LockClaims.Contains(ExclusiveRowLock(database, name, id))
                || context.LockClaims.Contains(SharedRowLock(database, name, id)))
        | None ->
            let cache = keyLockCache store (lockNamespaceKey database name)
            lock context.HeldStripes (fun () ->
                context.HeldStripes |> Seq.exists (fun stripe ->
                    obj.ReferenceEquals(stripe.SyncRoot, cache.SyncRoot)
                    && stripe.Gap |> Option.exists (fun (identity, _) -> identity = key || identity = writeGapPrefix + key)))
    | _ -> false

/// A point probe can release a new key claim when the refreshed view has no
/// matching row. Keep claims already held by earlier statements.
let internal prepareUniqueProbeRelease (snapshot: Store) (database: string) tableName key =
    snapshot.TransactionLocks
    |> Option.bind (fun context ->
        let database = database.ToLowerInvariant()
        let tableName = normalizeTableName tableName
        let claim = ExclusiveKeyLock(database, tableName, key)
        let alreadyClaimed = lock context.LockClaims (fun () -> context.LockClaims.Contains claim)
        if alreadyClaimed then None
        else
            Some(fun current ->
                if (rowsAtClaimedUniqueKeys current database tableName [ key ]).IsEmpty then
                    let cache = keyLockCache snapshot (lockNamespaceKey database tableName)
                    match cache.Entries.TryGetValue key with
                    | true, weak ->
                        match weak.TryGetTarget() with
                        | true, stripe ->
                            releaseLockStripes context [ stripe ]
                            lock context.LockClaims (fun () -> context.LockClaims.Remove claim |> ignore)
                        | _ -> ()
                    | _ -> ()))

let private exactRangeProbeValue (store: Store) (table: Table) (index: int) (value: Value) : Value option =
    match table.Columns.[index].Type, value with
    // Exact numeric bounds share the DOUBLE key even when their Value cases differ.
    | TDouble _, VInt number when Value.compareIntegerToDouble (bigint number) (float number) = 0 ->
        Some(VDouble(float number))
    | TDouble _, VUInt number when Value.compareIntegerToDouble (bigint number) (float number) = 0 ->
        Some(VDouble(float number))
    | TDouble _, VDecimal number when Value.compareDecimalToDouble number (float number) = 0 ->
        Some(VDouble(float number))
    | TDouble _, VString text ->
        match Double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture) with
        | true, number when Double.IsFinite number -> Some(VDouble number)
        | _ ->
            let number, truncated = Value.coerceLeadingDouble text
            // A finite leading number is the DOUBLE comparison boundary.
            // Overflow can clamp to MaxValue, which is not an exact key cut.
            if truncated && Double.IsFinite number && abs number <> Double.MaxValue then
                Some(VDouble number)
            else None
    | (TTinyInt _ | TSmallInt _ | TMediumInt _ | TInt _ | TBigInt _), VDecimal _ ->
        // The ordered key comparator compares integer and DECIMAL values
        // exactly, so a fractional boundary needs no stored-key coercion.
        Some value
    | (TTinyInt _ | TSmallInt _ | TMediumInt _ | TInt _), VDouble number when Double.IsFinite number ->
        // Every value in these integer domains is exactly representable as a
        // DOUBLE. Keep the fractional boundary instead of coercing it to an
        // integer key; BIGINT can exceed double's exact integer range.
        Some value
    | TBigInt _, VDouble number when Double.IsFinite number ->
        // The index comparator orders integer keys against this boundary
        // exactly. SQL may compare a DOUBLE outer column approximately, so
        // the original predicate still filters the candidate superset.
        Some value
    | TDecimal _, VDouble number when Double.IsFinite number ->
        // Keep the exact boundary for the ordered key; SQL rechecks every
        // candidate with its own DECIMAL/DOUBLE comparison semantics.
        Some value
    | _ -> exactProbeValue store table index value

let private acceptsExactSingleColumnProbe (store: Store) (table: Table) (literal: Value) (index: EqualityIndex) =
    index.ColumnIndices
    |> List.tryExactlyOne
    |> Option.bind (fun columnIndex -> exactProbeValue store table columnIndex literal)
    |> Option.isSome

type private IndexProbeValues =
    | StoredValues
    | ProjectedValues

type TransientEqualityLookup =
    { TableColumns: ColumnDef list
      FindRows: Value -> (RowId * Value[]) list option }

let tryBuildTransientEqualityLookup (store: Store) (dbName: string) (tableName: string) (columnName: string) : TransientEqualityLookup option =
    tableAt store dbName tableName
    |> Option.bind (fun table ->
        resolveColumn table.Columns columnName
        |> Result.toOption
        |> Option.map (fun index ->
            let rowsByKey = Collections.Generic.Dictionary<string, ResizeArray<RowId * Value[]>>(StringComparer.Ordinal)

            for rowId, row in table.RowsArray.Indexed do
                let key = encodeEqualityKey table.Columns [ index ] row

                match rowsByKey.TryGetValue key with
                | true, rows -> rows.Add(rowId, row)
                | _ -> rowsByKey.[key] <- ResizeArray [ rowId, row ]

            let rowsFor value =
                exactProbeValue store table index value
                |> Option.map (fun value ->
                    let probe = Array.create table.Columns.Length VNull
                    probe.[index] <- value

                    match rowsByKey.TryGetValue(encodeEqualityKey table.Columns [ index ] probe) with
                    | true, rows -> List.ofSeq rows
                    | _ -> [])

            { TableColumns = table.Columns
              FindRows = rowsFor }))

let private equalityKeyGroup (index: EqualityIndex) =
    { Name = index.Name
      Indices = index.ColumnIndices
      PrefixLengths = index.PrefixLengths
      Transforms = index.Transforms
      Directions = List.replicate index.ColumnIndices.Length Asc
      Visible = true }

type private ProbeNormalizer = ColumnType -> IndexTransform option -> (Value -> Value option) -> Value -> Value option

let private tryNormalizedProbeValues
    (store: Store)
    (table: Table)
    (index: EqualityIndex)
    (normalize: ProbeNormalizer)
    (values: Value list) =
    if index.ColumnIndices.Length <> values.Length then
        None
    else
        List.zip3 index.ColumnIndices index.Transforms values
        |> traverse (fun (columnIndex, transform, value) ->
            match normalize table.Columns.[columnIndex].Type transform (exactProbeValue store table columnIndex) value with
            | Some exact -> Ok(columnIndex, exact)
            | None -> Error())
        |> Result.toOption

let private makeProbeRow (table: Table) (values: (int * Value) list) =
    let row = Array.create table.Columns.Length VNull
    values |> List.iter (fun (columnIndex, value) -> row.[columnIndex] <- value)
    row

let internal tryEqualityProbeKeyForIndex
    (store: Store)
    (table: Table)
    (index: EqualityIndex)
    (values: Value list)
    : string option =
    values
    |> tryNormalizedProbeValues store table index FunctionalIndex.tryNormalizeProbe
    |> Option.map (makeProbeRow table >> encodeIndexKey table.Columns (equalityKeyGroup index))

let private equalityLookupRowIds
    (store: Store)
    (table: Table)
    (index: EqualityIndex)
    (probeValues: IndexProbeValues)
    (values: Value list)
    : Set<RowId> option =
    let normalize columnType transform normalizeStored value =
        match probeValues with
        | ProjectedValues -> FunctionalIndex.tryNormalizeProbe columnType transform normalizeStored value
        | StoredValues -> normalizeStored value

    values
    |> tryNormalizedProbeValues store table index normalize
    |> Option.map (fun exactValues ->
        let probeRow = makeProbeRow table exactValues

        if exactValues |> List.exists (snd >> (=) VNull) then
            Set.empty
        elif index.Unique then
            (match probeValues with
             | ProjectedValues -> encodeConstraintKey table.Columns index.ColumnIndices probeRow
             | StoredValues -> encodeUniqueKey table.Columns (equalityKeyGroup index) probeRow)
            |> Option.bind (fun key -> table.UniqueIndex |> Map.tryFind index.Name |> Option.bind (Map.tryFind key))
            |> Option.map Set.singleton
            |> Option.defaultValue Set.empty
        else
            let key =
                match probeValues with
                | ProjectedValues -> encodeEqualityKey table.Columns index.ColumnIndices probeRow
                | StoredValues -> encodeIndexKey table.Columns (equalityKeyGroup index) probeRow

            table.SecondaryIndex
            |> Map.tryFind index.Name
            |> Option.bind (Map.tryFind key)
            |> Option.defaultValue Set.empty)

let internal tryRowWithId (table: Table) rowId =
    table.RowsArray.TryFind rowId |> Option.map (fun row -> rowId, row)

let internal rowsForRowIds table (rowIds: #seq<RowId>) =
    rowIds |> Seq.choose (tryRowWithId table) |> List.ofSeq

let private equalityLookupRows store table index probeValues values =
    equalityLookupRowIds store table index probeValues values
    |> Option.map (rowsForRowIds table)

let private tryUniqueKeyProbeInTable (store: Store) (table: Table) (columnName: string) (literal: Value) : EqualityIndex option =
    tryEqualityIndex table columnName
    |> Option.filter _.Unique
    |> Option.filter (acceptsExactSingleColumnProbe store table literal)

let tryUniqueLookup
    (store: Store)
    (dbName: string)
    (tableName: string)
    (columnName: string)
    (literal: Value)
    : (ColumnDef list * (RowId * Value[]) list) option =
    tableAt store dbName tableName
    |> Option.bind (fun table ->
        tryUniqueKeyProbeInTable store table columnName literal
        |> Option.bind (fun index ->
            equalityLookupRows store table index StoredValues [ literal ]
            |> Option.map (fun rows -> table.Columns, rows)))

/// A one-column ordinary B-tree equality probe after the literal has passed
/// the same exact-value coercion guard as unique probes.
let private trySecondaryKeyProbeInTable (store: Store) (table: Table) (columnName: string) (literal: Value) : EqualityIndex option =
    tryEqualityIndex table columnName
    |> Option.filter (not << _.Unique)
    |> Option.filter (acceptsExactSingleColumnProbe store table literal)

/// Candidate rows for a one-column ordinary B-tree equality probe, in stable
/// row-store scan order.
let private trySecondaryLookupInTable
    (store: Store)
    (table: Table)
    (columnName: string)
    (literal: Value)
    : (ColumnDef list * (RowId * Value[]) list) option =
    trySecondaryKeyProbeInTable store table columnName literal
    |> Option.bind (fun index ->
        equalityLookupRows store table index StoredValues [ literal ]
        |> Option.map (fun rows -> table.Columns, rows))

let trySecondaryLookup
    (store: Store)
    (dbName: string)
    (tableName: string)
    (columnName: string)
    (literal: Value)
    : (ColumnDef list * (RowId * Value[]) list) option =
    tableAt store dbName tableName
    |> Option.bind (fun table -> trySecondaryLookupInTable store table columnName literal)

type SpatialLookup =
    { SpatialIndexName: string
      SpatialColumnIndex: int
      SpatialColumns: ColumnDef list
      SpatialRows: (RowId * Value[]) list }

[<RequireQualifiedAccess>]
type internal SpatialProbe =
    | Window of SpatialIndex.Relation
    | Equal
    | Disjoint of indexedOperandFirst: bool

let private spatialCandidateIds disjointLimit probe geography geometry index =
    let invalid = SpatialIndex.invalidRows index
    let bounds =
        match geography with
        | Some referenceSystem -> GeometryOperations.geographicMbrBounds referenceSystem geometry
        | None -> geometryBounds geometry
    let intersect bounds =
        match geography with
        | Some _ -> SpatialIndex.searchGeographicCandidates bounds index
        | None -> SpatialIndex.search SpatialIndex.Intersects bounds index

    match bounds, probe with
    | None, SpatialProbe.Equal -> Some(Set.union invalid (SpatialIndex.emptyRows index))
    | None, _ -> Some invalid
    | Some bounds, SpatialProbe.Equal ->
        Some(Set.union invalid (SpatialIndex.searchApproximateEquality bounds index))
    | Some bounds, SpatialProbe.Window relation ->
        let matches =
            match geography with
            // A collapsed latitude interval can be interpreted as a
            // geodesic segment that leaves its envelope.
            | Some _ when GeometryOperations.geographicMbrIsNonEquatorialParallel bounds ->
                SpatialIndex.boundedRows index |> Seq.map fst |> Set.ofSeq
            | Some _ -> Set.union (SpatialIndex.parallelRows index) (intersect bounds)
            | None -> SpatialIndex.searchPlanarWindow relation bounds index
        Some(Set.union invalid matches)
    | Some bounds, SpatialProbe.Disjoint indexedOperandFirst ->
        let isDisjoint =
            match geography with
            | None -> GeometryOperations.planarMbrIntersects bounds >> not
            | Some _ when indexedOperandFirst ->
                fun candidate -> not (GeometryOperations.geographicMbrBoxesIntersect candidate bounds)
            | Some _ -> GeometryOperations.geographicMbrBoxesIntersect bounds >> not
        // Disjoint ranges use exact cached envelopes. Complementing the
        // padded intersection candidates would drop some disjoint rows.
        let matches =
            SpatialIndex.boundedRows index
            |> Seq.choose (fun (id, candidate) -> if isDisjoint candidate then Some id else None)
        match disjointLimit with
        | None -> Some(Set.union invalid (Set.ofSeq matches))
        | Some limit when invalid.Count > limit -> None
        | Some limit ->
            let remaining = limit - invalid.Count
            let selected = matches |> Seq.truncate (remaining + 1) |> Set.ofSeq
            if selected.Count > remaining then None
            else Some(Set.union invalid selected)

let internal trySpatialLookupInTableWhere
    (allowed: string -> bool)
    (disjointLimit: int option)
    (table: Table)
    (columnName: string)
    (probe: SpatialProbe)
    (geometry: Geometry)
    : SpatialLookup option =
    resolveColumn table.Columns columnName
    |> Result.toOption
    |> Option.bind (fun columnIndex ->
        match table.Columns.[columnIndex].Srid with
        | Some srid when int64 srid = int64 geometry.Srid ->
            spatialKeyGroups table
            |> List.tryFind (fun group -> group.ColumnIndex = columnIndex && group.Visible && allowed group.Name)
            |> Option.bind (fun group ->
                table.SpatialIndexes
                |> Map.tryFind group.Name
                |> Option.filter (fun _ -> GeometryCoordinates.tryGeometryParameterDomainError geometry |> Option.isNone)
                |> Option.bind (spatialCandidateIds disjointLimit probe group.Geography geometry)
                |> Option.map (fun candidates ->
                    { SpatialIndexName = group.Name
                      SpatialColumnIndex = columnIndex
                      SpatialColumns = table.Columns
                      SpatialRows = rowsForRowIds table candidates }))
        | _ -> None)

let trySpatialLookup
    (store: Store)
    (dbName: string)
    (tableName: string)
    (columnName: string)
    (relation: SpatialIndex.Relation)
    (geometry: Geometry)
    : SpatialLookup option =
    tableAt store dbName tableName
    |> Option.bind (fun table -> trySpatialLookupInTableWhere (fun _ -> true) None table columnName (SpatialProbe.Window relation) geometry)

let internal equalityIndexesForColumns (table: Table) (columnNames: string list) : EqualityIndex list =
    columnNames
    |> traverse (resolveColumn table.Columns)
    |> Result.toOption
    |> Option.map (fun requested ->
        let matches (_, (group: IndexKeyGroup)) =
            sameLength group.Indices requested
            && Set.ofList group.Indices = Set.ofList requested
            && group.Transforms |> List.forall Option.isNone

        (uniqueKeyGroups table |> visibleGroups |> List.map (fun group -> true, group))
        @ (secondaryKeyGroups table |> visibleGroups |> List.map (fun group -> false, group))
        |> List.filter matches
        |> List.map (fun (unique, group) -> equalityIndex unique group))
    |> Option.defaultValue []

let tryEqualityIndexForColumns table columnNames =
    equalityIndexesForColumns table columnNames |> List.tryHead

let internal equalityIndexMatchesCoveredByColumns (table: Table) (columnNames: string list) =
    columnNames
    |> traverse (resolveColumn table.Columns)
    |> Result.map (fun requested ->
        let requested = Set.ofList requested

        (uniqueKeyGroups table |> visibleGroups |> List.map (fun group -> true, group))
        @ (secondaryKeyGroups table |> visibleGroups |> List.map (fun group -> false, group))
        |> List.choose (fun (unique, group) ->
            let keyColumnCount =
                List.zip group.Indices group.Transforms
                |> List.takeWhile (fun (index, transform) -> transform.IsNone && requested.Contains index)
                |> List.length

            if keyColumnCount = 0
               || (keyColumnCount < group.Indices.Length
                   && not (Map.containsKey group.Name table.SecondaryOrder)) then
                None
            else
                Some
                    { Index = equalityIndex unique group
                      KeyColumnCount = keyColumnCount }))
    |> Result.defaultValue []
    |> List.sortBy (fun matched -> not matched.Unique, -matched.KeyColumnCount, not matched.UsesFullKey)

/// Finds the best complete or leading key covered by bound columns.
let tryEqualityIndexCoveredByColumns (table: Table) (columnNames: string list) : EqualityIndexMatch option =
    equalityIndexMatchesCoveredByColumns table columnNames
    |> List.tryHead

let tryEqualityLookupForIndex
    (store: Store)
    (table: Table)
    (index: EqualityIndex)
    (values: Value list)
    : (RowId * Value[]) list option =
    equalityLookupRows store table index StoredValues values

let internal tryEqualityRowIdsForIndex
    (store: Store)
    (table: Table)
    (index: EqualityIndex)
    (values: Value list)
    : Set<RowId> option =
    equalityLookupRowIds store table index StoredValues values

let tryProjectedEqualityLookupForIndex
    (store: Store)
    (table: Table)
    (index: EqualityIndex)
    (values: Value list)
    : (RowId * Value[]) list option =
    equalityLookupRows store table index ProjectedValues values

let internal tryProjectedEqualityRowIdsForIndex
    (store: Store)
    (table: Table)
    (index: EqualityIndex)
    (values: Value list)
    : Set<RowId> option =
    equalityLookupRowIds store table index ProjectedValues values

let internal equalityIndexDistinctKeyCount (table: Table) (index: EqualityIndex) =
    if index.Unique then
        table.UniqueIndex
        |> Map.tryFind index.Name
        |> Option.map Map.count
        |> Option.defaultValue 0
    else
        table.SecondaryIndex
        |> Map.tryFind index.Name
        |> Option.map Map.count
        |> Option.defaultValue 0

type private OrderedBoundary =
    | FirstEqual
    | AfterEqual

let private sortedInsertionPoint boundary count compareAt =
    let mutable first = 0
    let mutable remaining = count

    while remaining > 0 do
        let step = remaining / 2
        let current = first + step
        let comparison = compareAt current

        if comparison < 0 || (boundary = AfterEqual && comparison = 0) then
            first <- current + 1
            remaining <- remaining - step - 1
        else
            remaining <- step

    first

let private orderedPrefixBounds (entries: ImmutableSortedSet<SecondaryOrderEntry>) prefix =
    if List.isEmpty prefix then
        0, entries.Count
    else
        let length = prefix.Length

        let comparePrefix (entry: SecondaryOrderEntry) =
            compareIndexedKeys
                (List.take length entry.CollationNames)
                (List.take length entry.Directions)
                (List.take length entry.Values)
                prefix

        let insertionIndex boundary =
            sortedInsertionPoint boundary entries.Count (fun current -> comparePrefix entries.[current])

        insertionIndex FirstEqual, insertionIndex AfterEqual

let private orderedEqualityPrefixBounds compareText (entries: ImmutableSortedSet<SecondaryOrderEntry>) prefix =
    let rec seek position first afterLast = function
        | _ when first = afterLast -> Seq.empty
        | [] -> Seq.singleton (first, afterLast)
        | value :: rest ->
            let entry = entries.[first]
            let collationName = entry.CollationNames.[position]
            let direction = entry.Directions.[position]
            let keyAt index = entries.[index].Values.[position]
            let find compare boundary start stop =
                start + sortedInsertionPoint boundary (stop - start) (fun offset ->
                    let order = compare (keyAt (start + offset))
                    if direction = Desc then -order else order)

            match value with
            | VString text ->
                let compareString = compareText collationName
                let compare = function
                    | VString key -> compareString key text
                    | key -> compareIndexedValues collationName key value
                let lower = find compare FirstEqual first afterLast
                let upper = find compare AfterEqual lower afterLast
                seq {
                    // The next key part is ordered within each spelling's
                    // run. SQL equality can span several such runs.
                    let mutable start = lower
                    while start < upper do
                        let key = keyAt start
                        let compareFull candidate = compareIndexedValues collationName candidate key
                        let next =
                            if compareFull (keyAt (upper - 1)) = 0 then upper
                            else find compareFull AfterEqual (start + 1) upper
                        yield! seek (position + 1) start next rest
                        start <- next
                }
            | _ ->
                let compare key = compareIndexedValues collationName key value
                let lower = find compare FirstEqual first afterLast
                let upper = find compare AfterEqual lower afterLast
                seek (position + 1) lower upper rest

    seek 0 0 entries.Count prefix

let private tryPrimaryGapLockValues width (key: string) =
    let parse start length =
        let payload = key.AsSpan(start + 1, length - 1)
        match key.[start] with
        | 'I' ->
            match Int64.TryParse payload with
            | true, value -> Some(VInt value)
            | _ ->
                match UInt64.TryParse payload with
                | true, value -> Some(VUInt value)
                | _ -> None
        | 'M' ->
            match Decimal.TryParse(payload, NumberStyles.Float, CultureInfo.InvariantCulture) with
            | true, value -> Some(VDecimal value)
            | _ -> None
        | 'B' ->
            try Some(VBytes(Convert.FromHexString(payload)))
            with :? FormatException -> None
        | 'T' ->
            match Int32.TryParse payload with
            | true, day when day >= DateOnly.MinValue.DayNumber && day <= DateOnly.MaxValue.DayNumber ->
                Some(VDate(DateOnly.FromDayNumber day))
            | _ -> None
        | 'S' -> Some(VString(payload.ToString()))
        | _ -> None

    let rec read offset remaining reversed =
        if remaining = 0 then
            if offset = key.Length then Some(List.rev reversed) else None
        else
            let separator = key.IndexOf(':', offset)
            if separator <= offset then None
            else
                let start = separator + 1
                match Int32.TryParse(key.AsSpan(offset, separator - offset)) with
                | true, length when length >= 1 && length <= key.Length - start ->
                    match parse start length with
                    | Some value -> read (start + length) (remaining - 1) (value :: reversed)
                    | None -> None
                | _ -> None
    if primaryLockKey key then read primaryLockKeyPrefix.Length width [] else None

let private compareGapKeyParts collation left right =
    match left, right with
    | VString a, VString b -> StringComparer.Ordinal.Compare(a, b)
    | _ -> compareIndexedValues collation left right

let rec private compareGapKeys directions left right =
    match directions, left, right with
    | [], [], [] -> 0
    | direction :: directions, a :: left, b :: right ->
        match compareGapKeyParts None a b with
        | 0 -> compareGapKeys directions left right
        | order when direction = Desc -> -order
        | order -> order
    | _ -> invalidArg "left" "Gap keys and index directions must have matching widths"

let private canonicalGapPart collation = function
    | VString value -> VString((Collation.findOrDefault collation).KeyOf value)
    | VEncodedString(charset, bytes) ->
        VString((Collation.findOrDefault collation).KeyOf(Charset.decodeBytes charset bytes))
    | value -> value

let private canonicalRangeKey (entry: SecondaryOrderEntry) =
    if entry.Values |> List.exists (function VString _ | VEncodedString _ -> true | _ -> false) then
        List.map2 canonicalGapPart entry.CollationNames entry.Values
    else entry.Values

let private primaryRangePrefixBounds (entries: ImmutableSortedSet<SecondaryOrderEntry>) prefix =
    match List.tryLast prefix with
    | Some(VString _) ->
        // A text range can only vary the final part of the index. A bound
        // containing collation weights therefore always has the full width.
        let compareAt index =
            let entry = entries.[index]
            compareGapKeys entry.Directions (canonicalRangeKey entry) prefix
        sortedInsertionPoint FirstEqual entries.Count compareAt, sortedInsertionPoint AfterEqual entries.Count compareAt
    | _ -> orderedPrefixBounds entries prefix

/// Physical order may break a collation tie by spelling before considering
/// the suffix. Search each spelling run separately and combine its best key
/// in index order, including when the neighbor has a different prefix.
let private textPrimaryGapNeighbor lower inclusive compare (pivot: Value list) (entries: ImmutableSortedSet<SecondaryOrderEntry>) =
    if entries.IsEmpty then None
    else
        let pivot = List.toArray pivot
        let collations = entries.[0].CollationNames |> List.toArray
        let directions = entries.[0].Directions |> List.toArray
        let rawAt position index = entries.[index].Values.[position]
        let partAt position index = rawAt position index |> canonicalGapPart collations.[position]
        let extreme first afterLast = if lower then afterLast - 1 else first
        let better candidate current =
            let order = compare candidate current
            if lower then order > 0 else order < 0
        let rec seek bounded position first afterLast =
            if first = afterLast || (bounded && position = pivot.Length && not inclusive) then None
            elif position = directions.Length then Some(canonicalRangeKey entries.[first])
            else
                // A prefix boundary includes or excludes every spelling and
                // suffix together. An included prefix needs its extreme suffix.
                let bounded = bounded && position < pivot.Length
                let direction = if directions.[position] = Desc then -1 else 1
                let pivotPart = if bounded then pivot.[position] else partAt position (extreme first afterLast)
                let compareAt offset =
                    direction * compareGapKeyParts collations.[position] (partAt position (first + offset)) pivotPart
                let equalFirst = first + sortedInsertionPoint FirstEqual (afterLast - first) compareAt
                let equalAfter = first + sortedInsertionPoint AfterEqual (afterLast - first) compareAt
                let mutable best = None
                let mutable start = equalFirst
                while start < equalAfter do
                    let raw = rawAt position start
                    let compareSpelling index =
                        direction * compareIndexedValues collations.[position] (rawAt position index) raw
                    let next =
                        if compareSpelling (equalAfter - 1) = 0 then equalAfter
                        else start + sortedInsertionPoint AfterEqual (equalAfter - start) (fun offset ->
                            compareSpelling (start + offset))
                    match seek bounded (position + 1) start next with
                    | Some candidate when best |> Option.forall (better candidate) -> best <- Some candidate
                    | _ -> ()
                    start <- next
                match best with
                | None when bounded && lower -> seek false position first equalFirst
                | None when bounded -> seek false position equalAfter afterLast
                | _ -> best
        seek true 0 0 entries.Count

let private exactKeyOwner (cache: KeyLockCache) key =
    match cache.Entries.TryGetValue key with
    | true, weak ->
        match weak.TryGetTarget() with
        | true, stripe -> stripe.ExclusiveOwner
        | _ -> None
    | _ -> None

type private PrimaryGapBoundary =
    { Values: Value list
      LockKey: string }

type internal PrimaryGapSearch =
    | PrimaryPoint of lockKey: string * canonicalParts: Value list
    /// Canonical keys in index order. A partial edge includes or excludes its whole prefix.
    | PrimaryRange of lower: (Value list * bool) option * upper: (Value list * bool) option

type internal PrimaryScanDirection = ForwardScan | ReverseScan

type internal PrimaryReadPlan =
    { ReadDatabase: string
      ReadTableName: string
      ReadSchemaRevision: int64
      ReadAccess: PrimaryGapSearch
      ReadGaps: bool
      ReadWait: LockingReadWait
      ReadOffset: int
      ReadRangeLimit: (PrimaryScanDirection * int) option }

type internal PrimaryReadOutcome =
    | ReadPrimary of Store
    | SkippedPrimaryPoint of Store
    | ReadSelectedPrimaryKeys of Store * Value list list * consumedOffset: int

let internal comparePrimaryRangeValues collation left right =
    match left, right with
    | VString a, VString b -> (Collation.findOrDefault collation).ComparePrimary a b
    | _ -> compareIndexedValues collation left right

let private isTextPrimaryKeyType = function TChar _ | TVarchar _ -> true | _ -> false

let private supportsNonTextPrimaryRange = function
    | TDecimal _ | TBinary _ | TVarBinary _ -> true
    | columnType -> isIntegerKeyType columnType

let private supportsPrimaryRangeSuffix columnType =
    supportsNonTextPrimaryRange columnType || isTextPrimaryKeyType columnType

let internal supportsPrimaryLockKey columnType =
    supportsPrimaryRangeSuffix columnType || columnType = TDate

// Physical text ties can break by spelling before the suffix. A text
// range is contiguous when the text column is the final key part.
let internal supportsPrimaryRangeKeyTypes types =
    let rec check = function
        | [] -> true
        | [ final ] -> supportsPrimaryRangeSuffix final
        | first :: rest -> supportsNonTextPrimaryRange first && check rest
    check types

let internal normalizePrimaryTextBound columnType collation value =
    match columnType, value with
    | TChar _, VString text ->
        let trimmed = text.TrimEnd(' ')
        if (Collation.findOrDefault collation).Equals text trimmed then VString trimmed else value
    | _ -> value

let private normalizePrimaryBounds (table: Table) indices values =
    List.map2 (fun index value ->
        let column = table.Columns.[index]
        normalizePrimaryTextBound column.Type column.Collation value) indices values

let private tryPrimaryPrefix store (table: Table) (values: Value list) =
    uniqueKeyGroups table
    |> List.tryFind (fun group ->
        group.Name = "PRIMARY" && indexesWholeColumns group && values.Length <= group.Indices.Length)
    |> Option.bind (fun group ->
        let indices = List.take values.Length group.Indices
        let collation index = table.Columns.[index].Collation
        let bounds = normalizePrimaryBounds table indices values
        exactPrimaryValues store table indices bounds
        |> Option.map (fun exact -> group.Indices, List.map2 (collation >> canonicalGapPart) indices exact))

let internal tryPrimaryRangePrefix store table values =
    tryPrimaryPrefix store table values |> Option.map snd

let private tryPrimaryGapPoint width key =
    tryPrimaryGapLockValues width key |> Option.map (fun parts -> PrimaryPoint(key, parts))

let internal tryLockingPrimaryPoint store (table: Table) values =
    uniqueKeyGroups table
    |> List.tryFind (fun group ->
        group.Name = "PRIMARY" && indexesWholeColumns group && sameLength values group.Indices
        && List.forall (fun index -> supportsPrimaryLockKey table.Columns.[index].Type) group.Indices)
    |> Option.bind (fun group ->
        let values = normalizePrimaryBounds table group.Indices values
        exactPrimaryValues store table group.Indices values
        |> Option.bind (fun exact ->
            let key = encodeEqualityValues table.Columns group.Indices exact |> uniqueKeyLockName group
            tryPrimaryGapPoint exact.Length key))

type private PrimaryGapScan =
    | OrdinaryGap
    | JoinPrefixGap
    | WritePointGap
    | WriteRangeGap
    | ReadPointGap of LockingReadWait
    | SkippedPointGap
    | LimitedGap of direction: PrimaryScanDirection * stoppedAtRecord: bool
    | ProbeLimitedRange of PrimaryScanDirection
    | CursorNextKeyGap
    | CursorUpperGap
    | EmptyReversePrefixGap
    | RetainedRangeGap of PrimaryScanDirection
    | RetainedReverseSeekGap

type private PrimaryRangeLockResult =
    | RangeRowsLocked
    | ReopenRange

type private PendingPrimaryKey =
    { Values: Value list
      CompareKey: Value list -> int
      Wait: TimeSpan -> unit }

type private PrimaryGapAdmission =
    | GapProtected
    | GapNeedsRefresh
    | GapHasPendingKey of PendingPrimaryKey
    | GapSkippedPoint

let private equalInclusiveBounds lower upper =
    match lower, upper with
    | Some(first, true), Some(last, true) when first = last -> Some first
    | _ -> None

let private isCollatedPointRange lower upper =
    match equalInclusiveBounds lower upper |> Option.bind List.tryLast with
    | Some(VString _) -> true
    | _ -> false

let private isPrefixSeek lower upper =
    match equalInclusiveBounds lower upper |> Option.bind List.tryLast with
    | Some(VString _) | None -> false
    | Some _ -> true

let private acquirePrimaryGap timeout (live: Store) (snapshot: Store) (database: string) tableName scan deferPending read =
    match snapshot.TransactionLocks, tableAt snapshot database tableName with
    | Some context, Some observed ->
        let tableKey = normalizeTableName tableName
        let database = database.ToLowerInvariant()
        let supportsKeyTypes indices =
            indices |> List.forall (fun index -> supportsPrimaryLockKey observed.Columns.[index].Type)
        uniqueKeyGroups observed
        |> List.tryFind (fun group ->
            group.Name = "PRIMARY" && indexesWholeColumns group
            && supportsKeyTypes group.Indices
            && (match read with
                | PrimaryPoint(_, values) -> values.Length = group.Indices.Length
                | PrimaryRange _ -> true))
        |> Option.map (fun group ->
            let width = group.Indices.Length
            let hasText = group.Indices |> List.exists (fun index -> isTextPrimaryKeyType observed.Columns.[index].Type)
            // Pending keys, seek bounds, and gap boundaries all carry
            // collation weights in place of the original text.
            let encode (values: Value list) =
                let indices = List.take values.Length group.Indices
                if hasText then
                    List.map2 (fun index value ->
                        match value with
                        | VString key -> string (key.Length + 1) + ":S" + key
                        | _ -> encodeEqualityValues observed.Columns [ index ] [ value ]) indices values
                    |> String.concat ""
                else encodeEqualityValues observed.Columns indices values
            let compare = compareGapKeys group.Directions
            let compareToPrefix (prefix: Value list) candidate =
                let length = prefix.Length
                compareGapKeys (List.take length group.Directions) (List.take length candidate) prefix
            let contains (table: Table) (key: string) =
                table.UniqueIndex |> Map.tryFind "PRIMARY"
                |> Option.exists (Map.containsKey (key.Substring(primaryLockKeyPrefix.Length)))
            let current () =
                tableAt live database tableKey |> Option.filter (fun table -> table.SchemaRevision = observed.SchemaRevision)
            let cache = keyLockCache live (lockNamespaceKey database tableKey)
            let reverse =
                match scan with
                | LimitedGap(ReverseScan, _) | ProbeLimitedRange ReverseScan | EmptyReversePrefixGap
                | RetainedRangeGap ReverseScan | RetainedReverseSeekGap -> true
                | _ -> false
            let probe, lower, upper =
                match read with
                | PrimaryPoint(key, values) -> key, Some(values, false), Some(values, false)
                | PrimaryRange(lower, upper) ->
                    let identity = function
                        | Some(values, inclusive) -> encode values + (if inclusive then "i" else "e")
                        | None -> "-"
                    let anchor (values: Value list, inclusive) = values, values.Length = width || not inclusive
                    let prefix =
                        match scan with
                        | EmptyReversePrefixGap -> "empty-reverse:"
                        | LimitedGap(ReverseScan, _) -> "reverse:"
                        | LimitedGap(ForwardScan, true) -> "stopped:"
                        | RetainedRangeGap ForwardScan -> "retained-forward:"
                        | RetainedRangeGap ReverseScan -> "retained-reverse:"
                        | RetainedReverseSeekGap -> "retained-seek:"
                        | CursorNextKeyGap -> "cursor-record:"
                        | CursorUpperGap -> "cursor-upper:"
                        | _ -> "range:"
                    // A reverse cursor protects the gap before its last visited row
                    // and the gap before the successor of its initial seek.
                    let lowerAnchor, upperAnchor =
                        match scan with
                        | CursorNextKeyGap -> Option.map (fun (key, _) -> key, false) upper, upper
                        | CursorUpperGap -> upper, Option.map (fun (key, inclusive) -> key, not inclusive) upper
                        | OrdinaryGap | LimitedGap(ForwardScan, false) when isCollatedPointRange lower upper ->
                            // Equivalent spellings can form a range that
                            // runs through the gap after its only candidate.
                            Option.map anchor lower, Option.map (fun (key, _) -> key, false) upper
                        | _ when reverse ->
                            Option.map (fun (values, _) -> values, scan = RetainedReverseSeekGap) lower,
                            Option.map (fun (values, inclusive) -> values, not inclusive) upper
                        | _ -> Option.map anchor lower, Option.map anchor upper
                    prefix + identity lower + ":" + identity upper, lowerAnchor, upperAnchor
            let needsGap table =
                match read with
                | PrimaryRange _ -> true
                | PrimaryPoint _ -> not (contains table probe)
            let readTables () =
                live.ConsistentReadViews
                |> Seq.choose (fun (KeyValue(_, catalog)) ->
                    Map.tryFind database catalog |> Option.bind (Map.tryFind tableKey)
                    |> Option.filter (fun table -> table.SchemaRevision = observed.SchemaRevision))

            let pending () =
                if Threading.Interlocked.Read(&cache.Activity.Owners) = 0L then Seq.empty
                else
                    cache.Entries |> Seq.choose (fun (KeyValue(key, weak)) ->
                        if primaryLockKey key then
                            match weak.TryGetTarget() with
                            | true, stripe ->
                                stripe.ExclusiveOwner
                                |> Option.bind (fun owner ->
                                    tryPrimaryGapLockValues width key |> Option.map (fun values -> owner, key, values))
                            | _ -> None
                        else None)

            let neighbor lower inclusive pivot (table: Table) =
                table.SecondaryOrder |> Map.tryFind "PRIMARY"
                |> Option.bind (fun entries ->
                    if hasText then textPrimaryGapNeighbor lower inclusive compare pivot entries
                    else
                        let first, after = orderedPrefixBounds entries pivot
                        let index =
                            match lower, inclusive with
                            | true, true -> after - 1
                            | true, false -> first - 1
                            | false, true -> first
                            | false, false -> after
                        if index < 0 || index >= entries.Count then None
                        else Some entries.[index].Values)

            let nearest lower (pivot, inclusive) table =
                let improves candidate bound =
                    let order = compare candidate bound
                    if lower then order > 0 else order < 0
                let qualifies candidate =
                    let order = compareToPrefix pivot candidate
                    (inclusive && order = 0) || (if lower then order < 0 else order > 0)
                seq {
                    yield! neighbor lower inclusive pivot table |> Option.toList
                    yield! readTables () |> Seq.choose (neighbor lower inclusive pivot)
                    yield! pending () |> Seq.map (fun (_, _, values) -> values) |> Seq.filter qualifies
                }
                |> Seq.fold (fun best candidate ->
                    if best |> Option.forall (improves candidate) then Some candidate else best) None

            let isVisibleInAnyReadView table key =
                contains table key || (readTables () |> Seq.exists (fun version -> contains version key))

            let lastKey table =
                table.SecondaryOrder |> Map.tryFind "PRIMARY"
                |> Option.bind (fun entries ->
                    if entries.IsEmpty then None
                    elif hasText then textPrimaryGapNeighbor true true compare [] entries
                    else Some entries.[entries.Count - 1].Values)

            let lastBoundary table =
                seq {
                    yield! lastKey table |> Option.toList
                    yield! readTables () |> Seq.choose lastKey
                    yield! pending () |> Seq.map (fun (_, _, values) -> values)
                }
                |> Seq.fold (fun best candidate ->
                    if best |> Option.forall (fun key -> compare candidate key > 0) then Some candidate else best) None

            let installsGaps = match scan with ProbeLimitedRange _ -> false | _ -> true
            let install skippedPoint =
                match current () with
                | Some table when installsGaps && (skippedPoint || (needsGap table && needsGap observed)) ->
                    let gapIdentity =
                        if skippedPoint then "skipped:" + probe
                        elif scan = WritePointGap || scan = WriteRangeGap then writeGapPrefix + probe
                        else probe
                    if not (holdsIndexGap cache context.Owner gapIdentity) then
                        let boundary key = { Values = key; LockKey = primaryLockKeyPrefix + encode key }
                        let lowerAnchor =
                            // The cursor advances past the skipped row and locks the gap before its successor.
                            if skippedPoint && (isVisibleInAnyReadView table probe || (exactKeyOwner cache probe).IsSome) then
                                lower |> Option.map fst
                            else lower |> Option.bind (fun edge -> nearest true edge table)
                        let lowerAnchor =
                            match scan with
                            // A missing prefix also protects the gap before the rejected predecessor.
                            | EmptyReversePrefixGap -> lowerAnchor |> Option.bind (fun key -> nearest true (key, false) table)
                            | CursorUpperGap when lower.IsNone -> lastBoundary table
                            | _ -> lowerAnchor
                        let mutable lower = lowerAnchor |> Option.map boundary
                        let upperAnchor =
                            match read with
                            // An exhausted scan can reach the end of the index
                            // after admitting an inclusive upper boundary.
                            | PrimaryRange(_, Some(stoppingKey, true))
                                when not reverse && scan <> LimitedGap(ForwardScan, true)
                                     && scan <> RetainedRangeGap ForwardScan && scan <> CursorNextKeyGap
                                     && (hasText || group.Directions = [ Desc ])
                                     && (nearest false (stoppingKey, false) table).IsNone ->
                                None
                            | _ -> upper |> Option.bind (fun edge -> nearest false edge table)
                        let mutable upper = upperAnchor |> Option.map boundary

                        // A key can bound the gap while an active writer owns it
                        // or an older consistent read still sees its deleted row.
                        let refreshBoundary lower table current =
                            match current with
                            | Some bound when not (isVisibleInAnyReadView table bound.LockKey)
                                              && (exactKeyOwner cache bound.LockKey).IsNone ->
                                nearest lower (bound.Values, false) table |> Option.map boundary
                            | _ -> current

                        let blocks key =
                            match current (), tryPrimaryGapLockValues width key with
                            | Some table, Some candidate ->
                                lower <- refreshBoundary true table lower
                                upper <- refreshBoundary false table upper
                                not (contains table key)
                                && (lower |> Option.forall (fun bound -> compare bound.Values candidate < 0))
                                && (upper |> Option.forall (fun bound -> compare candidate bound.Values < 0))
                            | _ -> false

                        registerIndexGap cache context gapIdentity blocks
                | _ -> ()

            let rangeBlockers lower upper =
                let within direction bound value =
                    bound |> Option.forall (fun (limit, inclusive) ->
                        let order = compareToPrefix limit value
                        order * direction > 0 || (inclusive && order = 0))
                pending ()
                |> Seq.filter (fun (owner, _, values) ->
                    owner <> context.Owner && within 1 lower values && within -1 upper values)

            let oneKeyAtATime =
                match scan with
                | LimitedGap _ | EmptyReversePrefixGap -> true
                | _ -> deferPending

            if scan <> SkippedPointGap && not (needsGap observed) then GapProtected
            else
                match scan, read with
                | (RetainedRangeGap _ | RetainedReverseSeekGap | CursorNextKeyGap | CursorUpperGap), PrimaryRange _ ->
                    // The transaction already protects this interval through
                    // its provisional scan gap. Keep the narrower claim
                    // before releasing the provisional one.
                    lock cache.SyncRoot (fun () -> install false)
                    GapProtected
                | SkippedPointGap, PrimaryPoint _ ->
                    lock cache.SyncRoot (fun () -> install true)
                    GapSkippedPoint
                | _, PrimaryRange(lower, upper) when oneKeyAtATime ->
                    let firstBlocker =
                        lock cache.SyncRoot (fun () ->
                            let blocker =
                                rangeBlockers lower upper
                                |> Seq.fold (fun first ((_, _, values) as candidate) ->
                                    match first with
                                    | Some(_, _, earlier) when
                                        (if reverse then compare earlier values >= 0 else compare earlier values <= 0) -> first
                                    | _ -> Some candidate) None
                            if blocker.IsNone then install false
                            blocker)
                    match firstBlocker with
                    | None -> GapProtected
                    | Some(owner, key, values) ->
                        let available () = exactKeyOwner cache key <> Some owner
                        let blockers = HashSet([ owner ])
                        let wait budget =
                            awaitLock (DateTime.UtcNow + budget) live.LockWaits database context
                                queryCancellation.Value cache.SyncRoot available (fun () -> blockers) ignore
                        if deferPending then
                            GapHasPendingKey
                                { Values = values
                                  CompareKey = fun candidate -> compare candidate values
                                  Wait = wait }
                        else
                            wait timeout
                            GapNeedsRefresh
                | _ ->
                    let blockers () =
                        let owners = HashSet<int64>()
                        let add owner = if owner <> context.Owner then owners.Add owner |> ignore
                        match read with
                        | PrimaryPoint _ -> exactKeyOwner cache probe |> Option.iter add
                        | PrimaryRange(lower, upper) ->
                            for owner, _, _ in rangeBlockers lower upper do add owner
                        owners
                    let available () =
                        match read with
                        | PrimaryPoint _ -> exactKeyOwner cache probe |> Option.forall ((=) context.Owner)
                        | PrimaryRange _ -> (blockers ()).Count = 0
                    let admission =
                        lock cache.SyncRoot (fun () ->
                            if available () then
                                install false
                                Some GapProtected
                            else
                                match scan with
                                | ReadPointGap NoWait -> raise (LockNowait database)
                                | ReadPointGap SkipLocked ->
                                    install true
                                    Some GapSkippedPoint
                                | _ -> None)
                    match admission with
                    | Some result -> result
                    | None ->
                        awaitLock (DateTime.UtcNow + timeout) live.LockWaits database context
                            queryCancellation.Value cache.SyncRoot available blockers (fun () -> install false)
                        GapProtected)
        |> Option.defaultValue GapProtected
    | _ -> GapProtected

let internal acquireMissingPrimaryGap timeout live snapshot database tableName values =
    tableAt snapshot database tableName
    |> Option.bind (fun table -> tryLockingPrimaryPoint snapshot table values)
    |> Option.iter (fun point -> acquirePrimaryGap timeout live snapshot database tableName OrdinaryGap false point |> ignore)

let internal protectMissingPrimaryWriteKey timeout live snapshot database tableName key =
    if primaryLockKey key then
        tableAt snapshot database tableName
        |> Option.iter (fun table ->
            tryPrimaryGapPoint (primaryKeyColumns table).Length key
            |> Option.iter (fun point -> acquirePrimaryGap timeout live snapshot database tableName WritePointGap false point |> ignore))

type private PrimaryRangeSelection =
    { Rows: (RowId * Value list) list
      Stop: Value list option
      EndRecord: RowId option }

let private primaryRangeBounds (entries: ImmutableSortedSet<SecondaryOrderEntry>) lower upper =
    let start =
        lower |> Option.map (fun (values, inclusive) ->
            let first, after = primaryRangePrefixBounds entries values
            if inclusive then first else after)
        |> Option.defaultValue 0
    let finish =
        upper |> Option.map (fun (values, inclusive) ->
            let first, after = primaryRangePrefixBounds entries values
            if inclusive then after else first)
        |> Option.defaultValue entries.Count
    start, finish

let private prefixEdges = function
    | [] -> None, None
    | prefix ->
        let edge = Some(prefix, true)
        edge, edge

// A text prefix may span spelling runs whose suffixes interleave in SQL
// order. The lock cursor and the dependent lookups must visit the same keys.
let private joinedPrefixRows (entries: ImmutableSortedSet<SecondaryOrderEntry>) prefix =
    let rows (first, after) =
        List.init (after - first) (fun offset ->
            let entry = entries.[first + offset]
            entry.RowId, canonicalRangeKey entry)
    let rec needsMerge = function
        | (VString _ | VEncodedString _) :: _ :: _ -> true
        | _ :: rest -> needsMerge rest
        | [] -> false
    if entries.IsEmpty then []
    elif not (needsMerge entries.[0].Values) then
        primaryRangePrefixBounds entries prefix |> rows
    else
        let compareText name =
            let collation = Collation.findOrDefault name
            fun key bound -> StringComparer.Ordinal.Compare(collation.KeyOf key, bound)
        let compare = compareGapKeys entries.[0].Directions
        orderedEqualityPrefixBounds compareText entries prefix
        |> Seq.collect rows
        |> Seq.sortWith (fun (_, a) (_, b) -> compare a b)
        |> Seq.toList

// Dependent lookups need original values, not collation weights.
let internal tryPrimaryPrefixKeys store (table: Table) prefix =
    match Map.tryFind "PRIMARY" table.SecondaryOrder, tryPrimaryPrefix store table prefix with
    | Some entries, Some(indices, canonical) ->
        joinedPrefixRows entries canonical
        |> List.map (fun (rowId, _) ->
            table.RowsArray.TryFind rowId
            |> Option.map (fun row -> indices |> List.map (fun index -> row[index])))
        |> tryAllSome
        |> Option.map (fun keys -> canonical, keys)
    | _ -> None

let private primaryRangeRows (table: Table) lower upper limit probeForwardEnd =
    let empty = { Rows = []; Stop = None; EndRecord = None }
    match Map.tryFind "PRIMARY" table.SecondaryOrder with
    | None -> empty
    | Some entries ->
        let key index = canonicalRangeKey entries.[index]
        let row index =
            let entry = entries.[index]
            entry.RowId, canonicalRangeKey entry

        let start, finish = primaryRangeBounds entries lower upper
        match limit with
        | Some(ReverseScan, _) when start = finish && isPrefixSeek lower upper -> empty
        | Some(ReverseScan, count) ->
            // An exhausted reverse scan tests the first record below the range.
            // That record is locked even though it fails the predicate.
            let last = if count <= finish - start then finish - count else max 0 (start - 1)
            { Rows = [ for index in finish - 1 .. -1 .. last do row index ]
              Stop = if last < finish then Some(key last) else None
              EndRecord = if last < start && last < finish then Some entries.[last].RowId else None }
        | _ ->
            let stop = limit |> Option.map snd |> Option.filter (fun count -> count <= finish - start)
            let after = stop |> Option.map ((+) start) |> Option.defaultValue finish
            if probeForwardEnd && stop.IsNone && finish < entries.Count then
                // At lower isolation, the forward cursor checks the first rejected record without keeping its lock.
                { Rows = [ for index in start .. finish do row index ]
                  Stop = Some(key finish)
                  EndRecord = Some entries.[finish].RowId }
            else
                { Rows = [ for index in start .. after - 1 do row index ]
                  Stop = stop |> Option.map (fun _ -> key (after - 1))
                  EndRecord = None }

let private primaryReadTable (plan: PrimaryReadPlan) snapshot =
    tableAt snapshot plan.ReadDatabase plan.ReadTableName
    |> Option.filter (fun table -> table.SchemaRevision = plan.ReadSchemaRevision)

let private lockPrimaryPoint timeout (live: Store) (refresh: unit -> Store) strength (plan: PrimaryReadPlan) key =
    let database, tableName = plan.ReadDatabase, plan.ReadTableName
    let deadline = DateTime.UtcNow + timeout
    let remaining () =
        if plan.ReadWait <> WaitForLocks then TimeSpan.Zero
        else
            let duration = deadline - DateTime.UtcNow
            if duration <= TimeSpan.Zero then raise (LockWaitTimeout database)
            duration
    let row snapshot = primaryReadTable plan snapshot |> Option.map (fun table -> rowAtClaimedUniqueKey table key)
    let pending snapshot =
        match snapshot.TransactionLocks, snapshot.KeyLocks.TryGetValue(lockNamespaceKey database tableName) with
        | Some context, (true, cache) ->
            lock cache.SyncRoot (fun () -> exactKeyOwner cache key |> Option.exists ((<>) context.Owner))
        | _ -> false
    let rec acquire snapshot selected =
        let budget = remaining ()
        let skipped =
            match selected with
            | Some id ->
                let locked = acquireTransactionReadTargets budget snapshot database tableName strength plan.ReadWait [ id ]
                if locked.IsEmpty && plan.ReadGaps then
                    acquirePrimaryGap budget live snapshot database tableName SkippedPointGap false plan.ReadAccess |> ignore
                locked.IsEmpty
            | None when plan.ReadGaps ->
                match acquirePrimaryGap budget live snapshot database tableName (ReadPointGap plan.ReadWait) false plan.ReadAccess with
                | GapSkippedPoint -> true
                | _ -> false
            | None ->
                match plan.ReadWait with
                | WaitForLocks ->
                    waitForTransactionReadDependencies budget snapshot database tableName [ key ] []
                    false
                | NoWait when pending snapshot -> raise (LockNowait database)
                | NoWait -> false
                | SkipLocked -> pending snapshot
        if skipped then SkippedPrimaryPoint snapshot
        else
            let current = refresh ()
            match row current with
            | Some next when next <> selected -> acquire current next
            | _ -> ReadPrimary current

    let initial = refresh ()
    match row initial with
    | Some selected -> withTransactionLockCheckpoint initial (fun () -> acquire initial selected)
    | None -> ReadPrimary initial

let private lockPrimaryRange timeout (live: Store) (refresh: unit -> Store) strength gapScope (plan: PrimaryReadPlan) lower upper =
    let deadline = DateTime.UtcNow + timeout
    let database, tableName = plan.ReadDatabase, plan.ReadTableName
    let remaining () =
        if plan.ReadWait = NoWait then TimeSpan.Zero
        else
            let duration = deadline - DateTime.UtcNow
            if duration <= TimeSpan.Zero then raise (LockWaitTimeout database)
            duration
    let lockRows wait snapshot rowIds =
        if not (List.isEmpty rowIds) then
            let budget = if wait = NoWait then TimeSpan.Zero else remaining ()
            acquireTransactionReadTargets budget snapshot database tableName strength wait rowIds |> ignore
    let rows snapshot =
        primaryReadTable plan snapshot
        |> Option.map (fun table ->
            // A ref lookup stops without visiting the next record even at READ COMMITTED.
            if gapScope = JoinPrefixGap then
                let prefix = lower |> Option.map fst |> Option.defaultValue []
                let rows = table.SecondaryOrder |> Map.tryFind "PRIMARY" |> Option.map (fun entries -> joinedPrefixRows entries prefix)
                { Rows = Option.defaultValue [] rows; Stop = None; EndRecord = None }
            else primaryRangeRows table lower upper plan.ReadRangeLimit (not plan.ReadGaps))

    let narrowScanGap snapshot savedGaps gap =
        let provisional = transactionGapLocks snapshot
        gap |> Option.iter (fun (scan, range) ->
            acquirePrimaryGap TimeSpan.Zero live snapshot database tableName scan false range |> ignore)
        let visitedGaps =
            transactionGapLocks snapshot
            |> List.filter (fun gap -> not (provisional |> List.exists (fun saved -> obj.ReferenceEquals(saved, gap))))
        releaseLaterGapLocks snapshot (savedGaps @ visitedGaps)

    let gapThrough direction lower upper key =
        let edge = Some(key, true)
        let range =
            match direction with
            | ForwardScan -> PrimaryRange(lower, edge)
            | ReverseScan -> PrimaryRange(edge, upper)
        Some(RetainedRangeGap direction, range)

    let retainScanProgress snapshot savedGaps direction lower upper visited blocked =
        if plan.ReadGaps then
            let visitedGap =
                if direction = ReverseScan && Option.isNone visited then
                    Some(RetainedReverseSeekGap, PrimaryRange(Some(blocked, true), upper))
                else visited |> Option.bind (gapThrough direction lower upper)
            narrowScanGap snapshot savedGaps visitedGap

    let finishConflict snapshot savedGaps direction lower upper visited blocked wait =
        if plan.ReadWait = NoWait then
            retainScanProgress snapshot savedGaps direction lower upper visited blocked
            Error(LockNowait database)
        else
            try
                wait ()
                Ok ReopenRange
            with LockWaitTimeout _ as error ->
                retainScanProgress snapshot savedGaps direction lower upper visited blocked
                Error error

    let limitedGap direction stoppedAtRecord =
        if plan.ReadGaps then LimitedGap(direction, stoppedAtRecord) else ProbeLimitedRange direction

    let lockRangeRows snapshot savedGaps direction lower upper canRetain selected (endRecord: RowId option) isCurrent =
        let rowIds = List.map fst selected
        if not canRetain && plan.ReadWait = WaitForLocks && plan.ReadGaps then
            lockRows WaitForLocks snapshot rowIds
            Ok RangeRowsLocked
        else
            Limits.checkQueryInterruption queryCancellation.Value
            let probeOffset = if plan.ReadGaps then 0 else plan.ReadOffset
            let probeEnd = not plan.ReadGaps && direction = ForwardScan && endRecord.IsSome
            // Use a batched claim when there is no contention. On a conflict,
            // visit rows in index order so a timeout keeps the visited locks.
            let contended =
                if probeOffset > 0 || probeEnd then true
                else
                    try
                        withTransactionLockCheckpoint snapshot (fun () -> lockRows NoWait snapshot rowIds)
                        false
                    with LockNowait _ -> true
            let rec visit offset visited = function
                | [] -> Ok RangeRowsLocked
                | (id, key) :: rest ->
                    Limits.checkQueryInterruption queryCancellation.Value
                    let acquired =
                        try
                            // Lower isolation releases OFFSET rows and the forward end record.
                            // A rejected reverse end record never counts toward OFFSET.
                            let probe = if endRecord = Some id then probeEnd else offset > 0
                            if probe then checkTransactionReadTarget snapshot database tableName strength id
                            else lockRows NoWait snapshot [ id ]
                            true
                        with LockNowait _ -> false
                    if acquired then visit (offset - 1) (Some key) rest
                    else
                        // Keep the next-key gap at the blocked row. Writers
                        // farther along the index can proceed during the wait.
                        if plan.ReadWait = WaitForLocks then
                            narrowScanGap snapshot savedGaps (gapThrough direction lower upper key)
                        finishConflict snapshot savedGaps direction lower upper visited key
                            (fun () -> lockRows WaitForLocks snapshot [ id ])
            if not contended then Ok RangeRowsLocked
            elif isCurrent (refresh ()) then visit probeOffset None selected
            else
                releaseLaterGapLocks snapshot savedGaps
                Ok ReopenRange

    let rec lockBeforePending snapshot savedGaps direction lower upper (pending: PendingPrimaryKey) =
        // Exclude the pending record from admission. The installed gap
        // still protects the scan through the boundary of that record.
        let edge = Some(pending.Values, false)
        let prefix =
            match direction with
            | ForwardScan -> PrimaryRange(lower, edge)
            | ReverseScan -> PrimaryRange(edge, upper)
        match acquirePrimaryGap (remaining ()) live snapshot database tableName (limitedGap direction true) true prefix with
        | GapHasPendingKey earlier -> lockBeforePending snapshot savedGaps direction lower upper earlier
        | GapNeedsRefresh -> Ok ReopenRange
        | GapSkippedPoint -> invalidOp "A primary range cannot skip an exact key"
        | GapProtected ->
            let precedes key =
                let order = pending.CompareKey key
                match direction with
                | ForwardScan -> order < 0
                | ReverseScan -> order > 0
            let prefixRows current =
                rows current
                |> Option.map (fun selection -> List.filter (snd >> precedes) selection.Rows)
            let current = refresh ()
            match prefixRows current with
            | None -> Ok ReopenRange
            | Some selected ->
                lockRangeRows current savedGaps direction lower upper true selected None
                    (fun snapshot -> prefixRows snapshot = Some selected)
                |> Result.bind (function
                    | ReopenRange -> Ok ReopenRange
                    | RangeRowsLocked ->
                        let visited = selected |> List.tryLast |> Option.map snd
                        let wait () =
                            pending.Wait(remaining ())
                            // Lower isolation can drop an uncontended OFFSET
                            // record but keeps its lock if the cursor waited.
                            if not plan.ReadGaps && selected.Length < plan.ReadOffset then
                                let refreshed = refresh ()
                                rows refreshed |> Option.iter (fun selection ->
                                    selection.Rows |> List.tryFind (fun (id, key) ->
                                        selection.EndRecord <> Some id && pending.CompareKey key = 0)
                                    |> Option.iter (fun (id, _) -> lockRows WaitForLocks refreshed [ id ]))
                        finishConflict current savedGaps direction lower upper visited pending.Values
                            wait)

    let nextSelection outcome selection current =
        match rows current with
        // Another key may have entered the range while only the visited
        // portion was protected. Even an unchanged selection needs its gap.
        | Some next when outcome = ReopenRange -> Some(true, next)
        | Some next when next <> selection -> Some(false, next)
        | _ -> None

    let rec acquire canRetain snapshot selection =
        let savedGaps = transactionGapLocks snapshot
        let scan = if plan.ReadGaps then gapScope else ProbeLimitedRange ForwardScan
        let acquired =
            match acquirePrimaryGap (remaining ()) live snapshot database tableName scan (canRetain || plan.ReadWait = NoWait) plan.ReadAccess with
            | GapHasPendingKey pending -> lockBeforePending snapshot savedGaps ForwardScan lower upper pending
            | GapNeedsRefresh -> Ok ReopenRange
            | GapSkippedPoint -> invalidOp "A primary range cannot skip an exact key"
            | GapProtected ->
                lockRangeRows snapshot savedGaps ForwardScan lower upper canRetain selection.Rows selection.EndRecord
                    (fun current -> rows current = Some selection)
        acquired |> Result.bind (fun outcome ->
            // A writer can publish a new row identity for the key while the read waits.
            let current = refresh ()
            match nextSelection outcome selection current with
            | Some(retain, next) -> acquire retain current next
            | None -> Ok current)

    let rec acquireLimited direction lower upper canRetain snapshot selection =
        let retained = transactionGapLocks snapshot
        let stop = selection.Stop
        let stoppingEdge = stop |> Option.map (fun key -> key, true)
        let scan, read =
            match direction with
            | ReverseScan when plan.ReadGaps && stop.IsNone && isPrefixSeek lower upper -> EmptyReversePrefixGap, PrimaryRange(lower, upper)
            | ReverseScan -> limitedGap ReverseScan stop.IsSome, PrimaryRange(stoppingEdge, upper)
            | ForwardScan when not plan.ReadGaps -> limitedGap ForwardScan stop.IsSome, PrimaryRange(lower, stoppingEdge)
            | ForwardScan -> limitedGap ForwardScan stop.IsSome, PrimaryRange(lower, stoppingEdge |> Option.orElse upper)
        let admission = acquirePrimaryGap (remaining ()) live snapshot database tableName scan (canRetain || plan.ReadWait = NoWait) read
        let finish outcome =
            let current = refresh ()
            match nextSelection outcome selection current with
            | Some(retain, next) -> acquireLimited direction lower upper retain current next
            | None -> Ok current
        match admission with
        | GapHasPendingKey pending ->
            lockBeforePending snapshot retained direction lower upper pending |> Result.bind finish
        | GapSkippedPoint -> invalidOp "A primary range cannot skip an exact key"
        | GapProtected | GapNeedsRefresh ->
            let current = refresh ()
            match admission, rows current with
            | _, None ->
                releaseLaterGapLocks snapshot retained
                Ok current
            | GapNeedsRefresh, Some next ->
                acquireLimited direction lower upper canRetain current next
            | _, Some next when next <> selection ->
                releaseLaterGapLocks snapshot retained
                acquireLimited direction lower upper canRetain current next
            | _, Some _ ->
                lockRangeRows current retained direction lower upper canRetain selection.Rows selection.EndRecord
                    (fun snapshot -> rows snapshot = Some selection)
                |> Result.bind finish

    let initial = refresh ()
    match rows initial with
    | Some selection ->
        // A timeout with retained progress is raised after the checkpoint.
        // An escaping error would roll back the rows the cursor visited.
        withTransactionLockCheckpoint initial (fun () ->
            match plan.ReadRangeLimit with
            | Some(direction, _) -> acquireLimited direction lower upper true initial selection
            | None -> acquire true initial selection)
        |> function Ok current -> current | Error error -> raise error
    | None -> initial

let private lockPrimarySkipRange (live: Store) refresh strength (plan: PrimaryReadPlan) lower upper direction count =
    let database, tableName = plan.ReadDatabase, plan.ReadTableName
    let cache = keyLockCache live (lockNamespaceKey database tableName)
    let initial = refresh ()
    withTransactionLockCheckpoint initial (fun () ->
        // Admit each record and its gap against the same key state. Skipped
        // records contribute neither an output row nor their preceding gap.
        lock cache.SyncRoot (fun () ->
            let snapshot = refresh ()
            let entries = primaryReadTable plan snapshot |> Option.bind (fun table -> Map.tryFind "PRIMARY" table.SecondaryOrder)
            let gap scan read =
                if plan.ReadGaps then
                    acquirePrimaryGap TimeSpan.Zero live snapshot database tableName scan false read |> ignore
            let upperGap () = gap CursorUpperGap plan.ReadAccess
            let recordGap key =
                let edge = Some(key, true)
                gap CursorNextKeyGap (PrimaryRange(edge, edge))
            let claim rowId probe =
                if probe then
                    try
                        checkTransactionReadTarget snapshot database tableName strength rowId
                        true
                    with LockNowait _ -> false
                else
                    acquireTransactionReadTargets TimeSpan.Zero snapshot database tableName strength SkipLocked [ rowId ]
                    |> List.isEmpty |> not

            let selected, consumedOffset =
                match entries with
                | None ->
                    upperGap ()
                    [], 0
                | Some entries ->
                    let start, finish = primaryRangeBounds entries lower upper
                    let forward = direction = ForwardScan
                    let includeSuccessor = isCollatedPointRange lower upper
                    if not forward then upperGap ()
                    let step = if forward then 1 else -1
                    let complete offset selected = List.rev selected, plan.ReadOffset - offset
                    let rec visit index offset remaining selected =
                        Limits.checkQueryInterruption queryCancellation.Value
                        if remaining = 0 then complete offset selected
                        elif forward && plan.ReadGaps && index >= finish then
                            upperGap ()
                            complete offset selected
                        elif index < 0 || index >= entries.Count then complete offset selected
                        else
                            let entry = entries.[index]
                            let matches = index >= start && index < finish
                            let probe = not plan.ReadGaps && (if matches then offset > 0 else forward)
                            if not matches && not forward && isPrefixSeek lower upper then
                                // A reverse prefix seek protects the predecessor's gap without locking its row.
                                if plan.ReadGaps then recordGap (canonicalRangeKey entry)
                                complete offset selected
                            elif not (claim entry.RowId probe) then visit (index + step) offset remaining selected
                            else
                                let endsAtRecord =
                                    if plan.ReadGaps then
                                        let key = canonicalRangeKey entry
                                        let edge = Some(key, true)
                                        // A forward seek can start and end at exact
                                        // records without visiting their outer gaps.
                                        if not (forward && index = start && lower = edge) then recordGap key
                                        forward && index + 1 < entries.Count && upper = edge && not includeSuccessor
                                    else false
                                let advance offset selected =
                                    if endsAtRecord then complete offset selected
                                    else visit (index + step) offset (remaining - 1) selected
                                if not matches then complete offset selected
                                elif offset > 0 then advance (offset - 1) selected
                                else advance 0 (entry.Values :: selected)
                    let first = if forward then start else finish - 1
                    visit first plan.ReadOffset count []

            ReadSelectedPrimaryKeys(snapshot, selected, consumedOffset)))

let internal lockPrimaryRead timeout live refresh strength (plan: PrimaryReadPlan) =
    match plan.ReadAccess with
    | PrimaryPoint(key, _) -> lockPrimaryPoint timeout live refresh strength plan key
    | PrimaryRange(lower, upper) when plan.ReadWait = SkipLocked ->
        let direction, count = plan.ReadRangeLimit |> Option.defaultValue (ForwardScan, Int32.MaxValue)
        lockPrimarySkipRange live refresh strength plan lower upper direction count
    | PrimaryRange(lower, upper) -> ReadPrimary(lockPrimaryRange timeout live refresh strength OrdinaryGap plan lower upper)

let private lockPrimaryScan timeout live refresh strength scope database (table: Table) protectGaps prefix =
    let lower, upper = prefixEdges prefix
    let plan =
        { ReadDatabase = database
          ReadTableName = table.OriginalName
          ReadSchemaRevision = table.SchemaRevision
          ReadAccess = PrimaryRange(lower, upper)
          ReadGaps = protectGaps
          ReadWait = WaitForLocks
          ReadOffset = 0
          ReadRangeLimit = None }
    lockPrimaryRange timeout live refresh strength scope plan lower upper

let internal lockUnindexedPrimaryWrite timeout live refresh database table protectGaps =
    lockPrimaryScan timeout live refresh UpdateLock WriteRangeGap database table protectGaps []

let internal lockJoinedPrimaryPrefix timeout live refresh strength database table protectGaps prefix =
    lockPrimaryScan timeout live refresh strength JoinPrefixGap database table protectGaps prefix

[<RequireQualifiedAccess>]
type internal CoveringReadPlan =
    { Database: string
      TableName: string
      SchemaRevision: int64
      IndexName: string
      ProtectGaps: bool }

/// A complete shared scan claims only secondary entries. An exclusive scan
/// also needs the clustered records. Insert claims and the full interval
/// share a monitor so an insertion cannot slip between lookup and admission.
let internal lockCoveringRead timeout (store: Store) (refresh: unit -> Store) strength (plan: CoveringReadPlan) =
    let database, name = plan.Database, plan.TableName
    let namespaceKey = lockNamespaceKey database name
    let context = store.TransactionLocks |> Option.defaultWith (fun () -> invalidArg (nameof store) "A scan requires a transaction")
    let cache = keyLockCache store namespaceKey
    let deadline = DateTime.UtcNow + timeout
    let remaining () = max TimeSpan.Zero (deadline - DateTime.UtcNow)
    let prefix = secondaryOrderPrefix plan.IndexName
    let entry (key: string) = key.StartsWith(prefix, StringComparison.Ordinal)
    let rec admit () =
        let pending =
            lock cache.SyncRoot (fun () ->
                let held =
                    if Interlocked.Read(&cache.Activity.Owners) = 0L then []
                    else
                        cache.Entries
                        |> Seq.choose (fun pair ->
                            if entry pair.Key && exactKeyOwner cache pair.Key |> Option.exists ((<>) context.Owner) then Some pair.Key
                            else None)
                        |> List.ofSeq
                if held.IsEmpty && plan.ProtectGaps && not (holdsIndexGap cache context.Owner prefix) then
                    registerIndexGap cache context prefix entry
                held)
        if not pending.IsEmpty then
            waitForTransactionReadDependencies (remaining ()) store database name pending []
            admit ()

    let table snapshot =
        match tableAt snapshot database name with
        | Some current when current.SchemaRevision = plan.SchemaRevision -> current
        | _ -> raise (LockWaitTimeout database)

    let claimRows snapshot =
        let ids = (table snapshot).RowsArray.Indexed |> Seq.map fst |> List.ofSeq
        let keys = secondaryRecordKeys plan.IndexName ids
        for stripe, _ in keyLockStripes snapshot namespaceKey keys do
            acquireStripe deadline store.LockWaits database context (transactionReadMode strength) WaitUntilAvailable stripe
            |> ignore
        if strength = UpdateLock then
            acquireTransactionReadTargets (remaining ()) snapshot database name strength WaitForLocks ids |> ignore

    admit ()
    claimRows (refresh ())
    // An earlier writer may have deleted or moved a key before we got it.
    let latest = refresh ()
    table latest |> ignore
    latest

/// Read either side of an indexed NULL test after any exact bound leading key
/// parts. The NULL slice is contiguous in both ascending and descending keys.
type private IndexedNullTest = NullRows | NonNullRows

type internal IndexedNullRowIds =
    { CandidateCount: int
      RowIds: Lazy<Set<RowId>> }

let private tryOrderedNullTestRowIdsForColumn
    (store: Store)
    (table: Table)
    (columnName: string)
    (equalities: (string * Value) list)
    allowed
    test
    : IndexedNullRowIds option =
    resolveColumn table.Columns columnName
        |> Result.toOption
        |> Option.bind (fun columnIndex ->
            let boundValues =
                equalities
                |> List.choose (fun (name, value) ->
                    resolveColumn table.Columns name
                    |> Result.toOption
                    |> Option.map (fun index -> index, value))
                |> Map.ofList

            let tryBoundPrefix (group: IndexKeyGroup) =
                group.Indices
                |> List.tryFindIndex ((=) columnIndex)
                |> Option.bind (fun nullPosition ->
                    group.Indices
                    |> List.take nullPosition
                    |> List.map (fun index ->
                        boundValues
                        |> Map.tryFind index
                        |> Option.bind (exactProbeValue store table index)
                        |> Option.map (projectIndexValue group.Name None table.Columns.[index] None None))
                    |> tryAllSome
                    |> Option.map (fun prefix -> nullPosition, prefix))

            rangeKeyGroups table
            |> visibleGroups
            |> List.choose (fun group ->
                if not (allowed group.Name) then
                    None
                else
                    table.SecondaryOrder
                    |> Map.tryFind group.Name
                    |> Option.bind (fun entries ->
                        tryBoundPrefix group
                        |> Option.map (fun (position, prefix) -> position, prefix, entries)))
            |> List.sortByDescending (fun (position, _, _) -> position)
            |> List.tryHead
            |> Option.map (fun (_, prefix, entries) ->
                let first, afterLast = orderedPrefixBounds entries prefix
                let nullFirst, nullAfterLast = orderedPrefixBounds entries (prefix @ [ VNull ])
                let rowIds lower upper =
                    Seq.init (upper - lower) (fun offset -> entries.[lower + offset].RowId)
                match test with
                | NullRows ->
                    { CandidateCount = nullAfterLast - nullFirst
                      RowIds = lazy (rowIds nullFirst nullAfterLast |> Set.ofSeq) }
                | NonNullRows ->
                    { CandidateCount = (nullFirst - first) + (afterLast - nullAfterLast)
                      RowIds = lazy (
                          Seq.append (rowIds first nullFirst) (rowIds nullAfterLast afterLast)
                          |> Set.ofSeq) }))

/// Equality probes use SQL's `NULL <> NULL` rule. `IS NULL` can also read a
/// non-unique single-column key's direct NULL bucket.
let internal tryNullRowIdsForColumn store table columnName equalities allowed : Set<RowId> option =
    let singleColumnBucket =
        equalityIndexesForColumns table [ columnName ]
        |> List.tryFind (fun index -> not index.Unique && allowed index.Name)
        |> Option.bind (fun index ->
            let key =
                makeProbeRow table [ index.ColumnIndices.Head, VNull ]
                |> encodeIndexKey table.Columns (equalityKeyGroup index)

            table.SecondaryIndex
            |> Map.tryFind index.Name
            |> Option.map (Map.tryFind key >> Option.defaultValue Set.empty))

    singleColumnBucket
    |> Option.orElseWith (fun () ->
        tryOrderedNullTestRowIdsForColumn store table columnName equalities allowed NullRows
        |> Option.map (fun lookup -> lookup.RowIds.Value))

let internal tryNonNullRowIdsForColumn store table columnName equalities allowed : IndexedNullRowIds option =
    tryOrderedNullTestRowIdsForColumn store table columnName equalities allowed NonNullRows

type EqualityIndexMatchLookup =
    { CandidateCount: int
      CandidateRowIds: Lazy<Set<RowId>>
      CandidateRows: (RowId * Value[]) seq }

let internal tryEqualityLookupForMatch
    (store: Store)
    (table: Table)
    (matched: EqualityIndexMatch)
    (values: Value list)
    : EqualityIndexMatchLookup option =
    if matched.UsesFullKey then
        equalityLookupRowIds store table matched.Index StoredValues values
        |> Option.map (fun rowIds ->
            { CandidateCount = rowIds.Count
              CandidateRowIds = lazy rowIds
              CandidateRows = rowIds |> Seq.choose (tryRowWithId table) })
    elif values.Length <> matched.KeyColumnCount then
        None
    elif values |> List.contains VNull then
        Some
            { CandidateCount = 0
              CandidateRowIds = lazy Set.empty
              CandidateRows = Seq.empty }
    else
        List.zip3 matched.ColumnIndices matched.PrefixLengths matched.Transforms
        |> List.zip values
        |> traverse (fun (value, (columnIndex, prefixLength, transform)) ->
            exactProbeValue store table columnIndex value
            |> Option.map
                (projectIndexValue
                    matched.Name
                    None
                    table.Columns.[columnIndex]
                    prefixLength
                    transform)
            |> function
                | Some normalized -> Ok normalized
                | None -> Error())
        |> Result.toOption
        |> Option.bind (fun prefix ->
            table.SecondaryOrder
            |> Map.tryFind matched.Name
            |> Option.map (fun entries ->
                let foldedPart =
                    matched.ColumnIndices
                    |> List.tryFindIndex (fun columnIndex ->
                        match table.Columns.[columnIndex].Type with
                        | TChar _ | TVarchar _ | TTinyText | TText | TMediumText | TLongText ->
                            table.Columns.[columnIndex].Collation
                            |> Collation.findOrDefault
                            |> _.EqualityIsOrderEquivalence
                            |> not
                        | _ -> false)

                let candidates, count =
                    match foldedPart with
                    | None ->
                        let first, afterLast = orderedPrefixBounds entries prefix
                        let count = afterLast - first
                        Seq.init count (fun offset -> entries.[first + offset]), count
                    | Some position ->
                        // Full-order tie breaks can separate later key parts, but
                        // a primary-equal value of the first folded part is
                        // contiguous within an exact leading-key slice.
                        let first, afterLast = orderedPrefixBounds entries (prefix |> List.take position)
                        let columnIndex = matched.ColumnIndices.[position]
                        let collation = table.Columns.[columnIndex].Collation |> Collation.findOrDefault
                        let probe = prefix.[position]
                        let direction =
                            if entries.Count = 0 then Asc else entries.[0].Directions.[position]
                        let compareAt offset =
                            let value = entries.[first + offset].Values.[position]
                            let comparison =
                                match value, probe with
                                | VString left, VString right -> collation.ComparePrimary left right
                                | _ -> compareIndexedValues table.Columns.[columnIndex].Collation value probe
                            if direction = Desc then -comparison else comparison
                        let length = afterLast - first
                        let lower = sortedInsertionPoint FirstEqual length compareAt
                        let upper = sortedInsertionPoint AfterEqual length compareAt
                        let boundColumns =
                            matched.ColumnIndices
                            |> List.map (fun columnIndex ->
                                let column = table.Columns.[columnIndex]
                                column, Collation.findOrDefault column.Collation)
                        let matchesBoundParts (entry: SecondaryOrderEntry) =
                            List.zip3 boundColumns (entry.Values |> List.take matched.KeyColumnCount) prefix
                            |> List.forall (fun ((column, spec), stored, bound) ->
                                match stored, bound with
                                | VString left, VString right -> spec.ComparePrimary left right = 0
                                | _ -> compareIndexedValues column.Collation stored bound = 0)
                        let filtered =
                            Seq.init (upper - lower) (fun offset -> entries.[first + lower + offset])
                            |> Seq.filter matchesBoundParts
                            |> Seq.toArray
                        filtered :> seq<_>, filtered.Length

                { CandidateCount = count
                  CandidateRowIds = lazy (candidates |> Seq.map _.RowId |> Set.ofSeq)
                  CandidateRows =
                    candidates
                    |> Seq.choose (fun entry ->
                        table.RowsArray.TryFind entry.RowId
                        |> Option.map (fun row -> entry.RowId, row)) }))

let private orderedSliceBounds
    direction
    count
    includeNulls
    prefixTruncated
    firstEqual
    afterEqual
    (lower: (Value * bool) option)
    (upper: (Value * bool) option)
    =
    let firstBoundaryIndex (value, inclusive) =
        if prefixTruncated || inclusive then firstEqual value else afterEqual value

    let afterBoundaryIndex (value, inclusive) =
        if prefixTruncated || inclusive then afterEqual value else firstEqual value

    match direction with
    | Asc ->
        let first = lower |> Option.map firstBoundaryIndex |> Option.defaultWith (fun () -> if includeNulls then 0 else afterEqual VNull)
        let afterLast = upper |> Option.map afterBoundaryIndex |> Option.defaultValue count
        first, afterLast
    | Desc ->
        let first = upper |> Option.map firstBoundaryIndex |> Option.defaultValue 0
        let afterLast = lower |> Option.map afterBoundaryIndex |> Option.defaultWith (fun () -> if includeNulls then count else firstEqual VNull)
        first, afterLast

type private DecimalDoubleRangeCut =
    | ConservativeCut
    | ExactCut

let private trySecondaryOrderSliceInTable
    (store: Store)
    (table: Table)
    (columnName: string)
    (transform: IndexTransform option)
    (probeValues: IndexProbeValues)
    (lower: (Value * bool) option)
    (upper: (Value * bool) option)
    (requireBound: bool)
    (decimalDoubleCut: DecimalDoubleRangeCut)
    (allowed: string -> bool)
    : SecondaryOrderSlice option =
    let orderedIndex =
        resolveColumn table.Columns columnName
        |> Result.toOption
        |> Option.bind (fun index ->
            let candidates =
                (match probeValues, requireBound with
                 | StoredValues, true -> rangeKeyGroups table
                 | _ -> orderedKeyGroups table)
                |> visibleGroups
                |> List.choose trySingleColumnKeyGroup
                |> List.filter (fun group ->
                    group.ColumnIndex = index
                    && group.Transform = transform
                    && allowed group.Group.Name
                    && Map.containsKey group.Group.Name table.SecondaryOrder)

            candidates
            |> List.tryFind (fun group -> group.PrefixLength.IsNone)
            |> Option.orElseWith (fun () -> List.tryHead candidates)
            |> Option.map (fun group -> index, group))

    orderedIndex
    |> Option.bind (fun (index, group) ->
        let normalizeBoundValue value =
            match probeValues with
            | StoredValues ->
                (if requireBound then exactRangeProbeValue else exactProbeValue) store table index value
                |> Option.map (projectIndexValue group.Group.Name None table.Columns.[index] group.PrefixLength group.Transform)
            | ProjectedValues when group.PrefixLength.IsNone ->
                FunctionalIndex.tryNormalizeProbe
                    table.Columns.[index].Type
                    group.Transform
                    (exactProbeValue store table index)
                    value
            | ProjectedValues -> None

        let normalizeBound isLower = function
            | None -> Some None
            | Some(VNull, _) -> None
            | Some(value, inclusive) ->
                let value =
                    match decimalDoubleCut, probeValues, requireBound, table.Columns.[index].Type, value with
                    | ConservativeCut, StoredValues, true, TDecimal _, VDouble number when Double.IsFinite number ->
                        // Residual SQL comparison can round a DECIMAL onto the
                        // DOUBLE boundary, so ordinary candidate cuts widen.
                        let outside =
                            if isLower then Math.BitDecrement number
                            else Math.BitIncrement number
                        if Double.IsFinite outside then VDouble outside else value
                    | _ -> value
                normalizeBoundValue value
                |> Option.map (fun value -> Some(value, inclusive))

        match normalizeBound true lower, normalizeBound false upper with
        | Some lower, Some upper when not requireBound || lower.IsSome || upper.IsSome ->
            table.SecondaryOrder
            |> Map.tryFind group.Group.Name
            |> Option.map (fun entries ->
                    let entry value rowId =
                        { CollationNames = [ table.Columns.[index].Collation ]
                          Directions = [ group.Direction ]
                          Values = [ value ]
                          RowId = rowId }

                    let insertionIndex entry =
                        let position = entries.IndexOf entry
                        if position < 0 then ~~~position else position

                    let fullFirstEqual value = insertionIndex (entry value (RowId.create Int32.MinValue))
                    let fullAfterEqual value = insertionIndex (entry value (RowId.create Int32.MaxValue))
                    let hasBounds = lower.IsSome || upper.IsSome
                    let prefixed = group.PrefixLength.IsSome
                    let collation = table.Columns.[index].Collation |> Collation.findOrDefault
                    let primaryBounds =
                        prefixed
                        || (match table.Columns.[index].Type with
                            | TChar _ | TVarchar _ | TTinyText | TText | TMediumText | TLongText ->
                                not collation.EqualityIsOrderEquivalence
                            | _ -> false)

                    let comparePrimary left right =
                        let comparison =
                            match left, right with
                            | VString left, VString right ->
                                collation.ComparePrimary left right
                            | _ -> Value.compare left right

                        if group.Direction = Desc then -comparison else comparison

                    let primaryInsertionIndex boundary value =
                        sortedInsertionPoint boundary entries.Count (fun current ->
                            comparePrimary entries.[current].Values.Head value)

                    let firstEqual value =
                        if primaryBounds then primaryInsertionIndex FirstEqual value else fullFirstEqual value

                    let afterEqual value =
                        if primaryBounds then primaryInsertionIndex AfterEqual value else fullAfterEqual value

                    let first, afterLast =
                        orderedSliceBounds
                            group.Direction
                            entries.Count
                            (not hasBounds)
                            prefixed
                            firstEqual
                            afterEqual
                            lower
                            upper

                    { IndexName = group.Group.Name
                      ColumnIndices = [ index ]
                      PrefixLengths = [ group.PrefixLength ]
                      Directions = [ group.Direction ]
                      Entries = entries
                      First = max 0 first
                      AfterLast = max 0 (min entries.Count afterLast) })
        | _ -> None)

type RangeLookup =
    { RangeIndexName: string
      RangeColumnIndex: int
      RangePrefixLength: int option
      RangeColumns: ColumnDef list
      RangeRowCount: int
      TableRowCount: int
      RangeRowIds: Lazy<Set<RowId>>
      RangeRows: Lazy<(RowId * Value[]) list> }

let private rangeLookup (table: Table) (slice: SecondaryOrderSlice) =
    match slice.ColumnIndices, slice.PrefixLengths with
    | [ columnIndex ], [ prefixLength ] ->
        let count = max 0 (slice.AfterLast - slice.First)

        let rowIds =
            lazy
                (Seq.init count (fun offset -> slice.Entries.[slice.First + offset].RowId)
                 |> Set.ofSeq)

        Some
            { RangeIndexName = slice.IndexName
              RangeColumnIndex = columnIndex
              RangePrefixLength = prefixLength
              RangeColumns = table.Columns
              RangeRowCount = count
              TableRowCount = table.RowsArray.Count
              RangeRowIds = rowIds
              RangeRows = lazy (rowsForRowIds table rowIds.Value) }
    | _ -> None

let internal trySecondaryRangeLookupInTableWith
    (allowed: string -> bool)
    (store: Store)
    (table: Table)
    (columnName: string)
    (lower: (Value * bool) option)
    (upper: (Value * bool) option)
    : RangeLookup option =
    trySecondaryOrderSliceInTable store table columnName None StoredValues lower upper true ConservativeCut allowed
    |> Option.bind (rangeLookup table)

let internal tryExactSecondaryRangeLookupInTableWith allowed store table columnName lower upper =
    trySecondaryOrderSliceInTable store table columnName None StoredValues lower upper true ExactCut allowed
    |> Option.bind (rangeLookup table)

let internal trySecondaryRangeLookupInTable store table columnName lower upper =
    trySecondaryRangeLookupInTableWith (fun _ -> true) store table columnName lower upper

let internal tryProjectedSecondaryRangeLookupInTableWith
    (allowed: string -> bool)
    (store: Store)
    (table: Table)
    (columnName: string)
    (transform: IndexTransform)
    (lower: (Value * bool) option)
    (upper: (Value * bool) option)
    : RangeLookup option =
    trySecondaryOrderSliceInTable store table columnName (Some transform) ProjectedValues lower upper true ConservativeCut allowed
    |> Option.bind (rangeLookup table)

let internal tryProjectedSecondaryRangeLookupInTable store table columnName transform lower upper =
    tryProjectedSecondaryRangeLookupInTableWith (fun _ -> true) store table columnName transform lower upper

let trySecondaryRangeLookup
    (store: Store)
    (dbName: string)
    (tableName: string)
    (columnName: string)
    (lower: (Value * bool) option)
    (upper: (Value * bool) option)
    : RangeLookup option =
    tableAt store dbName tableName
    |> Option.bind (fun table -> trySecondaryRangeLookupInTable store table columnName lower upper)

let private orderedEntries (traversal: IndexTraversal) (slice: SecondaryOrderSlice) : SecondaryOrderEntry seq =
    match traversal with
    | Forward when slice.First = 0 && slice.AfterLast = slice.Entries.Count ->
        slice.Entries
    | Forward ->
        let count = max 0 (slice.AfterLast - slice.First)
        Seq.init count (fun offset -> slice.Entries.[slice.First + offset])
    | Backward ->
        seq {
            let mutable after = slice.AfterLast

            while after > slice.First do
                let last = after - 1
                let value = slice.Entries.[last]
                let mutable first = last

                while
                    first > slice.First
                    && compareIndexedKeys value.CollationNames value.Directions slice.Entries.[first - 1].Values value.Values = 0 do
                    first <- first - 1

                for position in first .. last do
                    yield slice.Entries.[position]

                after <- first
        }

let private indexedValuesEqual collationName left right =
    match left, right with
    | VString left, VString right ->
        collationName
        |> Collation.findOrDefault
        |> fun collation -> collation.Equals left right
    | _ -> left = right

let private indexedPrefixesEqual length (left: SecondaryOrderEntry) (right: SecondaryOrderEntry) =
    let rec loop remaining collations leftValues rightValues =
        match remaining, collations, leftValues, rightValues with
        | 0, _, _, _ -> true
        | _, collation :: restCollations, leftValue :: restLeft, rightValue :: restRight ->
            indexedValuesEqual collation leftValue rightValue
            && loop (remaining - 1) restCollations restLeft restRight
        | _ -> false

    loop length left.CollationNames left.Values right.Values

let private orderedGroupCounts keyLength (entries: SecondaryOrderEntry seq) : (Value list * int) seq =
    seq {
        use enumerator = entries.GetEnumerator()

        if enumerator.MoveNext() then
            let mutable representative = enumerator.Current
            let mutable count = 1

            while enumerator.MoveNext() do
                let entry = enumerator.Current

                if indexedPrefixesEqual keyLength representative entry then
                    count <- count + 1
                else
                    yield List.truncate keyLength representative.Values, count
                    representative <- entry
                    count <- 1

            yield List.truncate keyLength representative.Values, count
    }

let private tryOrderedLookup
    (allowed: string -> bool)
    (store: Store)
    (dbName: string)
    (tableName: string)
    (columnName: string)
    (transform: IndexTransform option)
    (lower: (Value * bool) option)
    (upper: (Value * bool) option)
    (direction: Direction)
    : (string * int * ColumnDef list * int * Value[] seq) option =
    tableAt store dbName tableName
    |> Option.bind (fun table ->
        trySecondaryOrderSliceInTable store table columnName transform StoredValues lower upper false ConservativeCut allowed
        |> Option.bind (fun slice ->
            slice.ColumnIndices
            |> List.tryExactlyOne
            |> Option.bind (fun columnIndex ->
                tryIndexTraversal [ direction ] slice.Directions
                |> Option.map (fun traversal -> columnIndex, traversal))
            |> Option.map (fun (columnIndex, traversal) ->
                let rows =
                    orderedEntries traversal slice
                    |> Seq.choose (fun entry -> table.RowsArray.TryFind entry.RowId)

                slice.IndexName, columnIndex, table.Columns, max 0 (slice.AfterLast - slice.First), rows)))

let internal trySecondaryOrderedLookupWith
    (allowed: string -> bool)
    (store: Store)
    (dbName: string)
    (tableName: string)
    (columnName: string)
    (lower: (Value * bool) option)
    (upper: (Value * bool) option)
    (direction: Direction)
    : (string * int * ColumnDef list * int * Value[] seq) option =
    tryOrderedLookup allowed store dbName tableName columnName None lower upper direction

let trySecondaryOrderedLookup store dbName tableName columnName lower upper direction =
    trySecondaryOrderedLookupWith (fun _ -> true) store dbName tableName columnName lower upper direction

type OrderedLookup =
    { OrderedIndexName: string
      OrderedColumnIndices: int list
      OrderedColumns: ColumnDef list
      OrderedRowCount: int
      OrderedRows: Value[] seq
      OrderedGroups: (Value list * int) seq }

type OrderedKeyTerm =
    { OrderedColumnName: string
      OrderedTransform: IndexTransform option
      OrderedDirection: Direction }

let private tryOrderedKeyTraversalInGroups allowed (groups: IndexKeyGroup list) (terms: OrderedKeyTerm list) indices =
    let transforms = terms |> List.map _.OrderedTransform
    let directions = terms |> List.map _.OrderedDirection
    let width = List.length indices

    groups |> visibleGroups
    |> List.filter (fun group -> allowed group.Name)
    |> List.tryPick (fun group ->
        if width > 0 && width <= group.Indices.Length
           && List.take width group.Indices = indices
           && List.take width group.Transforms = transforms then
            tryIndexTraversal directions (List.take width group.Directions)
            |> Option.map (fun traversal -> group, traversal)
        else None)

let private tryOrderedKeyTraversal allowed table terms indices =
    tryOrderedKeyTraversalInGroups allowed (orderedKeyGroups table) terms indices

let internal isExactTemporalIndexBound columnType value =
    match columnType, value with
    | (TDate | TDateTime _), (VDate _ | VDateTime _)
    | TTimestamp _, VTimestamp _
    | TTime _, VTime _ -> true
    | _ -> false

let private tryMaintainedOrderTraversal allowed (table: Table) terms =
    terms
    |> traverse (fun term -> resolveColumn table.Columns term.OrderedColumnName)
    |> Result.toOption
    |> Option.bind (tryOrderedKeyTraversal allowed table terms)
    |> Option.filter (fun (group, _) -> Map.containsKey group.Name table.SecondaryOrder)

let internal tryOrderedIndexNameWith allowed table terms =
    tryMaintainedOrderTraversal allowed table terms
    |> Option.map (fun (group, _) -> group.Name)

let private tryOrderedIndexWithPrefixUsing
    (findTraversal: Table -> OrderedKeyTerm list -> int list -> (IndexKeyGroup * IndexTraversal) option)
    (store: Store)
    (table: Table option)
    (terms: OrderedKeyTerm list)
    (prefixValues: Value list)
    (lower: (Value * bool) option)
    (upper: (Value * bool) option)
    =
    table
    |> Option.bind (fun table ->
        terms
        |> traverse (fun term -> resolveColumn table.Columns term.OrderedColumnName)
        |> Result.toOption
        |> Option.bind (fun indices ->
            findTraversal table terms indices
            |> Option.bind (fun (group, traversal) ->
                let normalizeValue index prefixLength transform value =
                    let column = table.Columns.[index]
                    let exact =
                        // Keep the comparison boundary, including fractions a stored key cannot represent.
                        match prefixLength, transform, column.Type, value with
                        | None, None, _, VNull -> Some value
                        | None, None, TDecimal _, (VDecimal _ | VInt _ | VUInt _)
                        | None, None, (TTinyInt _ | TSmallInt _ | TMediumInt _ | TInt _ | TBigInt _), VDecimal _ ->
                            Some value
                        | None, None, ty, value when isExactTemporalIndexBound ty value ->
                            Some value
                        | _ -> exactProbeValue store table index value

                    exact |> Option.map (projectIndexValue group.Name None column prefixLength transform)

                let rec normalizePrefix values columnIndices prefixLengths transforms =
                    match values, columnIndices, prefixLengths, transforms with
                    | [], _, _, _ -> Some []
                    | value :: rest, index :: indices, prefixLength :: lengths, transform :: remainingTransforms ->
                        normalizeValue index prefixLength transform value
                        |> Option.bind (fun normalized ->
                            normalizePrefix rest indices lengths remainingTransforms
                            |> Option.map (fun normalizedRest -> normalized :: normalizedRest))
                    | _ -> None

                let normalizedPrefix =
                    normalizePrefix prefixValues indices group.PrefixLengths group.Transforms

                let normalizeBound = function
                    | None -> Some None
                    | Some(VNull, _) -> None
                    | Some(value, inclusive) ->
                        let position = prefixValues.Length

                        if position >= indices.Length then
                            None
                        else
                            normalizeValue indices.[position] group.PrefixLengths.[position] group.Transforms.[position] value
                            |> Option.map (fun value -> Some(value, inclusive))

                match Map.tryFind group.Name table.SecondaryOrder, normalizedPrefix, normalizeBound lower, normalizeBound upper with
                | Some(entries: ImmutableSortedSet<SecondaryOrderEntry>), Some prefix, Some lower, Some upper ->
                    let slice (prefixFirst, prefixAfterLast) =
                        let first, afterLast =
                            if lower.IsNone && upper.IsNone then
                                prefixFirst, prefixAfterLast
                            else
                                let position = prefix.Length
                                let columnIndex = indices.[position]
                                let direction = group.Directions.[position]

                                let compareAt current value =
                                    let comparison =
                                        match entries.[current].Values.[position], value with
                                        | VString left, VString right ->
                                            table.Columns.[columnIndex].Collation
                                            |> Collation.findOrDefault
                                            |> fun collation -> collation.ComparePrimary left right
                                        | left, right -> Value.compare left right

                                    if direction = Desc then -comparison else comparison

                                let insertionIndex boundary value =
                                    sortedInsertionPoint
                                        boundary
                                        (prefixAfterLast - prefixFirst)
                                        (fun offset -> compareAt (prefixFirst + offset) value)

                                let first, afterLast =
                                    orderedSliceBounds
                                        direction
                                        (prefixAfterLast - prefixFirst)
                                        false
                                        false
                                        (insertionIndex FirstEqual)
                                        (insertionIndex AfterEqual)
                                        lower
                                        upper

                                prefixFirst + first, prefixFirst + afterLast

                        let first = max prefixFirst first
                        { IndexName = group.Name
                          ColumnIndices = indices
                          PrefixLengths = group.PrefixLengths
                          Directions = group.Directions
                          Entries = entries
                          First = first
                          AfterLast = max first (min prefixAfterLast afterLast) }

                    Some(table, entries, prefix, slice, traversal)
                | _ -> None)))

let private tryOrderedIndexWithPrefix allowed store table terms prefixValues lower upper =
    tryOrderedIndexWithPrefixUsing (tryOrderedKeyTraversal allowed) store table terms prefixValues lower upper

let private tryOrderedIndexSliceWithPrefix allowed store table terms prefixValues lower upper =
    tryOrderedIndexWithPrefix allowed store table terms prefixValues lower upper
    |> Option.map (fun (table, entries, prefix, slice, traversal) ->
        table, slice (orderedPrefixBounds entries prefix), traversal)

let private orderedEqualityPrefixSlices entries prefix slice =
    let compareText name = (Collation.findOrDefault name).ComparePrimary
    orderedEqualityPrefixBounds compareText entries prefix
    |> Seq.map slice
    |> Seq.filter (fun run -> run.First < run.AfterLast)
    |> Seq.toList

let private orderedLookupFromEntries (table: Table) (slice: SecondaryOrderSlice) count (entries: SecondaryOrderEntry seq) : OrderedLookup =
    { OrderedIndexName = slice.IndexName
      OrderedColumnIndices = slice.ColumnIndices
      OrderedColumns = table.Columns
      OrderedRowCount = count
      OrderedRows = entries |> Seq.choose (fun entry -> table.RowsArray.TryFind entry.RowId)
      OrderedGroups = entries |> orderedGroupCounts slice.ColumnIndices.Length }

let private orderedLookup (table, slice, traversal) =
    orderedLookupFromEntries table slice (slice.AfterLast - slice.First) (orderedEntries traversal slice)

let private mergeOrderedEntries compareEntries (streams: seq<seq<SecondaryOrderEntry>>) =
    seq {
        let queue =
            PriorityQueue<IEnumerator<SecondaryOrderEntry>, SecondaryOrderEntry>(Comparer<SecondaryOrderEntry>.Create(compareEntries))
        let cursors = ResizeArray<IEnumerator<SecondaryOrderEntry>>()
        let advance (cursor: IEnumerator<SecondaryOrderEntry>) =
            if cursor.MoveNext() then queue.Enqueue(cursor, cursor.Current)

        try
            for stream in streams do
                Limits.checkQueryCancellation cursors.Count
                let cursor = stream.GetEnumerator()
                cursors.Add cursor
                advance cursor

            while queue.Count > 0 do
                let cursor = queue.Dequeue()
                yield cursor.Current
                advance cursor
        finally
            for cursor in cursors do cursor.Dispose()
    }

/// Each run must be contiguous in physical index order, even when the caller
/// consumes the runs backwards. Seek its opposite edge without reading rows.
let private contiguousOrderRuns traversal compareEntries (slice: SecondaryOrderSlice) =
    seq {
        let mutable first = slice.First
        let mutable afterLast = slice.AfterLast
        let mutable visited = 0

        while first < afterLast do
            Limits.checkQueryCancellation visited
            visited <- visited + 1
            let lower, upper =
                let seek boundary pivot start stop =
                    start + sortedInsertionPoint boundary (stop - start) (fun offset ->
                        compareEntries slice.Entries.[start + offset] pivot)

                if afterLast - first = 1 then
                    first, afterLast
                else
                    match traversal with
                    | Forward ->
                        let pivot = slice.Entries.[first]
                        let next = first + 1
                        if compareEntries slice.Entries.[next] pivot <> 0 then first, next
                        elif compareEntries slice.Entries.[afterLast - 1] pivot = 0 then first, afterLast
                        else first, seek AfterEqual pivot (next + 1) afterLast
                    | Backward ->
                        let pivot = slice.Entries.[afterLast - 1]
                        let previous = afterLast - 2
                        if compareEntries slice.Entries.[previous] pivot <> 0 then afterLast - 1, afterLast
                        elif compareEntries slice.Entries.[first] pivot = 0 then first, afterLast
                        else seek FirstEqual pivot first previous, afterLast

            match traversal with
            | Forward -> first <- upper
            | Backward -> afterLast <- lower

            yield { slice with First = lower; AfterLast = upper }
    }

let private mergedSqlOrder traversal prefixLength (terms: OrderedKeyTerm list) tieOffsets (first: SecondaryOrderSlice) runs =
    let collations = first.Entries.[first.First].CollationNames |> List.toArray
    let sqlCollations = Array.map Collation.findOrDefault collations
    let storedDirections = List.toArray first.Directions
    let requestedDirections = terms |> List.map _.OrderedDirection |> List.toArray
    let positions = tieOffsets |> List.map ((+) prefixLength)
    let directed direction comparison = if direction = Desc then -comparison else comparison

    let compareSqlKeys (directions: Direction array) start stop (left: SecondaryOrderEntry) (right: SecondaryOrderEntry) =
        let rec compareAt position =
            if position = stop then 0
            else
                let collation = collations.[position]
                let comparison =
                    match left.Values.[position], right.Values.[position] with
                    | VString left, VString right -> sqlCollations.[position].ComparePrimary left right
                    | left, right -> compareIndexedValues collation left right
                if comparison = 0 then compareAt (position + 1)
                else directed directions.[position] comparison
        compareAt start

    let compareRequested = compareSqlKeys requestedDirections prefixLength terms.Length
    let rec ordered start positions (slice: SecondaryOrderSlice) =
        match positions with
        | [] ->
            Seq.init (slice.AfterLast - slice.First) (fun offset ->
                let position =
                    match traversal with
                    | Forward -> slice.First + offset
                    | Backward -> slice.AfterLast - 1 - offset
                slice.Entries.[position])
        | position :: remaining ->
            let compareGroup = compareSqlKeys storedDirections start (position + 1)
            let compareSpelling (left: SecondaryOrderEntry) (right: SecondaryOrderEntry) =
                compareIndexedValues collations.[position] left.Values.[position] right.Values.[position]
                |> directed storedDirections.[position]

            // Later keys are sorted within each spelling, and the spellings
            // share one SQL key. Merge only the current group before moving on.
            slice
            |> contiguousOrderRuns traversal compareGroup
            |> Seq.collect (fun group ->
                let nextPosition = position + 1
                match contiguousOrderRuns traversal compareSpelling group |> Seq.toList with
                | [ run ] -> ordered nextPosition remaining run
                | spellings ->
                    let compareRemainder = compareSqlKeys requestedDirections nextPosition terms.Length
                    spellings |> Seq.map (ordered nextPosition remaining) |> mergeOrderedEntries compareRemainder)

    match runs with
    | [ run ] -> ordered prefixLength positions run
    | _ -> runs |> Seq.map (ordered prefixLength positions) |> mergeOrderedEntries compareRequested

/// Merge the ordered suffixes of spelling runs that share a SQL equality key.
/// Bounds apply separately within each spelling before the merge.
let internal tryMergedEqualityPrefixOrderWith allowed store table terms prefixValues lower upper tieOffsets =
    tryOrderedIndexWithPrefix allowed store (Some table) terms prefixValues lower upper
    |> Option.map (fun (table, entries, prefix, slice, traversal) ->
        match orderedEqualityPrefixSlices entries prefix slice with
        | [] -> orderedLookup (table, slice (0, 0), traversal)
        | [ run ] when List.isEmpty tieOffsets -> orderedLookup (table, run, traversal)
        | first :: _ as runs ->
            let merged = mergedSqlOrder traversal prefix.Length terms tieOffsets first runs
            let count = runs |> List.sumBy (fun run -> run.AfterLast - run.First)
            orderedLookupFromEntries table first count merged)

let internal tryOrderedIndexLookupWith
    (allowed: string -> bool)
    (store: Store)
    (dbName: string)
    (tableName: string)
    (terms: OrderedKeyTerm list)
    : OrderedLookup option =
    tryOrderedIndexSliceWithPrefix allowed store (tableAt store dbName tableName) terms [] None None
    |> Option.map orderedLookup

let tryOrderedIndexLookup store dbName tableName terms =
    tryOrderedIndexLookupWith (fun _ -> true) store dbName tableName terms

let internal tryOrderedIndexRowIdsInTableWith allowed store table terms =
    tryOrderedIndexSliceWithPrefix allowed store (Some table) terms [] None None
    |> Option.map (fun (_, slice, traversal) -> orderedEntries traversal slice |> Seq.map _.RowId)

let internal trySortIndexCandidatesInTableWith allowed table terms rows =
    tryMaintainedOrderTraversal allowed table terms
    |> Option.map (fun (group, traversal) ->
        let collations = group.Indices |> List.map (fun index -> table.Columns.[index].Collation)
        let compareRows (left, leftId) (right, rightId) =
            compareIndexedRows collations group.Directions left leftId right rightId
        let compareKeys =
            match traversal with
            | Forward -> compareRows
            | Backward -> fun left right -> compareRows right left
        withoutIndexExpressionDiagnostics (fun () ->
            rows
            |> List.map (fun (rowId, row) -> (indexValues table.Columns group row, rowId), row)
            |> List.sortWith (fun (left, _) (right, _) -> compareKeys left right)
            |> List.map snd))

let internal tryOrderedIndexPrefixLookupWith
    (allowed: string -> bool)
    (store: Store)
    (dbName: string)
    (tableName: string)
    (terms: OrderedKeyTerm list)
    (prefixValues: Value list)
    : OrderedLookup option =
    if prefixValues.IsEmpty || prefixValues.Length > terms.Length then
        None
    else
        tryOrderedIndexSliceWithPrefix allowed store (tableAt store dbName tableName) terms prefixValues None None
        |> Option.map orderedLookup

let internal tryOrderedIndexPrefixLookup store dbName tableName terms prefixValues =
    tryOrderedIndexPrefixLookupWith (fun _ -> true) store dbName tableName terms prefixValues

exception private ReopenOrderedSecondaryRead of Store

type private OrderedSecondaryReadConflict =
    | SecondaryNowait
    | SecondaryPendingKey of string
    | SecondaryLockedRow of RowId * Value list * TransactionRowWrites option

exception private OrderedSecondaryPending of string
exception private OrderedSecondaryRowLocked of RowId * Value list * TransactionRowWrites option

let private orderedSecondaryLockGroups (table: Table) =
    uniqueKeyGroups table
    |> List.tryFind (fun group -> group.Name.Equals("PRIMARY", StringComparison.OrdinalIgnoreCase))
    |> Option.filter (fun group ->
        indexesWholeColumns group
        && List.forall (fun index -> exactOrderedKeyColumn table.Columns.[index]) group.Indices)
    |> Option.map (fun primary ->
        let groups =
            insertOrderKeyGroups table
            |> List.choose (fun declared ->
                if declared.Name.Equals("PRIMARY", StringComparison.OrdinalIgnoreCase)
                   || not (List.forall (fun index -> exactOrderedKeyColumn table.Columns.[index]) declared.Indices) then None
                else Some(declared, extendOrderedSecondaryKey table.Columns (Some primary) declared))
        primary.Indices, groups)

let internal orderedSecondaryLockKeys (table: Table) =
    match orderedSecondaryLockGroups table with
    | None -> []
    | Some(_, groups) ->
        groups |> List.map (fun (_, effective) ->
            let parts =
                List.zip effective.Indices effective.Directions
                |> List.map (fun (index, direction) -> table.Columns.[index].Name, direction)
            effective.Name, parts)

type internal SecondaryLockIndex =
    private
        { IndexName: string
          KeyTerms: OrderedKeyTerm list
          KeyIndices: int list
          PrimaryIndices: int list
          Unique: bool }

    member index.ColumnNames = index.KeyTerms |> List.map _.OrderedColumnName
    member index.IsUnique = index.Unique

let private isUniqueSecondary (table: Table) name =
    table.Indexes |> List.exists (fun index ->
        index.Unique && index.Name.Equals(name, StringComparison.OrdinalIgnoreCase))

/// Joined writes bind the declared parts. The locking cursor supplies the
/// implicit primary suffix that orders records with the same secondary key.
let internal joinedSecondaryIndexes (table: Table) =
    match orderedSecondaryLockGroups table with
    | None -> []
    | Some(primary, groups) ->
        groups |> List.map (fun (declared, _) ->
            let terms =
                List.map2 (fun index direction ->
                    { OrderedColumnName = table.Columns.[index].Name
                      OrderedTransform = None
                      OrderedDirection = direction }) declared.Indices declared.Directions
            { IndexName = declared.Name
              KeyTerms = terms
              KeyIndices = declared.Indices
              PrimaryIndices = primary
              Unique = isUniqueSecondary table declared.Name })

/// The join binds the lookup values. The update addresses the same row by primary key.
type internal JoinedKeyRow =
    { LookupValues: Value list
      PrimaryValues: Value list }

let internal trySecondaryPrefixKeys store table (index: SecondaryLockIndex) prefix =
    tryOrderedIndexSliceWithPrefix ((=) index.IndexName) store (Some table) index.KeyTerms prefix None None
    |> Option.map (fun slice ->
        (orderedLookup slice).OrderedRows
        |> Seq.map (fun row ->
            let values indices = indices |> List.map (fun column -> row.[column])
            { LookupValues = values index.KeyIndices
              PrimaryValues = values index.PrimaryIndices }))

let internal tryLockOrderedSecondaryRead
    timeout (store: Store) (live: Store) refresh database tableName indexName terms prefixValues lower upper strength wait releaseOffset offset limit =
    let keyPart = function
        | VNull -> Some OrderedNull
        | VInt value -> Some(OrderedNumber(decimal value))
        | VUInt value -> Some(OrderedNumber(decimal value))
        | VDecimal value -> Some(OrderedNumber value)
        | _ -> None

    let tryAcquire snapshot =
        Limits.checkQueryInterruption queryCancellation.Value
        tableAt snapshot database tableName
        |> Option.filter (fun _ -> not (isTemporaryTable snapshot database tableName))
        |> Option.bind (fun table ->
            orderedSecondaryLockGroups table
            |> Option.bind (fun (primary, groups) ->
                groups |> List.tryFind (fun (_, group) -> group.Name.Equals(indexName, StringComparison.OrdinalIgnoreCase))
                |> Option.map (fun (declared, group) -> primary, declared, group))
            |> Option.bind (fun (primary, declared, group) ->
                let storageName = secondaryLockOrderName declared group
                let traversal _ =
                    tryOrderedKeyTraversalInGroups (fun _ -> true) [ { group with Name = storageName } ]
                tryOrderedIndexWithPrefixUsing traversal snapshot (Some table) terms prefixValues lower upper
                |> Option.bind (fun (_, entries, prefix, slice, traversal) ->
                    let convert = function
                        | None -> Some None
                        | Some(value, inclusive) ->
                            keyPart value |> Option.filter ((<>) OrderedNull) |> Option.map (fun key -> Some(key, inclusive))
                    Option.map3 (fun prefix lower upper -> prefix, lower, upper)
                        (prefix |> List.map keyPart |> tryAllSome) (convert lower) (convert upper)
                    |> Option.bind (fun (claimPrefix, lower, upper) ->
                        let comparePhysical left right =
                            List.zip3 group.Directions left right
                            |> List.tryPick (fun (direction, left, right) ->
                                let order = Operators.compare left right
                                if order = 0 then None
                                elif direction = Desc then Some(-order)
                                else Some order)
                            |> Option.defaultValue 0
                        let compareKeys left right =
                            let order = comparePhysical left right
                            if traversal = Forward then order else -order

                        let isStored (ordered: ImmutableSortedSet<SecondaryOrderEntry>) key =
                            let keyAt index = ordered.[index].Values |> List.map keyPart |> tryAllSome |> Option.get
                            let index = sortedInsertionPoint FirstEqual ordered.Count (fun index -> comparePhysical (keyAt index) key)
                            index < ordered.Count && comparePhysical (keyAt index) key = 0

                        let types = declared.Indices |> List.map (fun index -> table.Columns.[index].Type)
                        let primaryTypes = primary |> List.map (fun index -> table.Columns.[index].Type)
                        let implicitPositions =
                            primary
                            |> List.indexed
                            |> List.choose (fun (position, index) ->
                                if List.contains index declared.Indices then None else Some position)
                        let extendClaim key primaryKey =
                            if implicitPositions.IsEmpty then Some key
                            else primaryKey |> Option.map (fun primaryKey -> key @ List.map (fun index -> List.item index primaryKey) implicitPositions)
                        let cache = lazy (keyLockCache snapshot (lockNamespaceKey database tableName))
                        let decode = lazy (
                            let decode = orderedClaimDecoder group.Name types primaryTypes
                            fun claim -> decode claim |> Option.bind (fun (key, primaryKey) -> extendClaim key primaryKey))
                        let active = lazy (
                            activeOrderedKeyClaims snapshot database tableName group.Name types primaryTypes
                            |> List.choose (fun (key, primaryKey, claim) ->
                                extendClaim key primaryKey |> Option.map (fun expanded -> expanded, claim)))
                        let selected = slice (orderedPrefixBounds entries prefix)
                        let exactUnique =
                            isUniqueSecondary table group.Name
                            && (claimPrefix |> List.truncate declared.Indices.Length |> List.forall ((<>) OrderedNull))
                            && (claimPrefix.Length >= declared.Indices.Length
                                || (claimPrefix.Length + 1 = declared.Indices.Length
                                    && (match lower, upper with
                                        | Some(left, true), Some(right, true) -> left = right
                                        | _ -> false)))
                        let protectsGaps = not releaseOffset && (not exactUnique || selected.First = selected.AfterLast)
                        let inRange (key: OrderedIndexKeyPart list) =
                            let prefixLength = claimPrefix.Length
                            if List.take prefixLength key <> claimPrefix then false
                            elif lower.IsNone && upper.IsNone then true
                            else
                                let value = key.[prefixLength]
                                let within direction =
                                    Option.forall (fun (bound, inclusive) ->
                                        let order = Operators.compare value bound * direction
                                        order > 0 || (inclusive && order = 0))
                                value <> OrderedNull && within 1 lower && within -1 upper

                        let nextPending () =
                            if wait = SkipLocked then None
                            else
                                active.Value
                                |> List.fold (fun first (key, claim) ->
                                    // A write that returns to the stored key still
                                    // takes the usual clustered-record wait path.
                                    if inRange key && not (isStored entries key)
                                       && (first |> Option.forall (fun (current, _) -> compareKeys key current < 0)) then Some(key, claim)
                                    else first) None

                        let heldGaps = lazy (
                            let identities = HashSet<string>(StringComparer.Ordinal)
                            let owner = snapshot.TransactionLocks.Value.Owner
                            visitLiveIndexGaps cache.Value (fun stripe ->
                                if stripe.SharedOwners.Contains owner then
                                    stripe.Gap |> Option.iter (fun (name, _) -> identities.Add name |> ignore))
                            identities)

                        let registerGap besideUpper upperIndex =
                            if protectsGaps then
                                let boundary index =
                                    if index < 0 || index >= entries.Count then None
                                    else
                                        let values = entries.[index].Values
                                        values |> List.map keyPart |> tryAllSome
                                        |> Option.map (fun key -> key, encodeEqualityValues table.Columns group.Indices values)
                                let lower = boundary (upperIndex - 1)
                                let upper = boundary upperIndex
                                let identity =
                                    let label value = value |> Option.map snd |> Option.defaultValue ""
                                    String.concat "\u0000" [ "secondary"; string table.SchemaRevision; group.Name; label lower; label upper ]
                                let context = snapshot.TransactionLocks.Value
                                if heldGaps.Value.Add identity then
                                    let between point =
                                        (lower |> Option.forall (fun (key, _) -> comparePhysical key point < 0))
                                        && (upper |> Option.forall (fun (key, _) -> comparePhysical point key < 0))
                                    // A skipped uncommitted record can bound a
                                    // gap even though it is absent from this snapshot.
                                    let mutable pendingBoundaries =
                                        active.Value
                                        |> List.filter (fst >> between)
                                        |> List.sortWith (fun (left, _) (right, _) ->
                                            if besideUpper then comparePhysical right left else comparePhysical left right)
                                    let remains (point, claim) =
                                        let hasPoint =
                                            Option.filter (fun latest -> latest.SchemaRevision = table.SchemaRevision)
                                            >> Option.bind (fun latest -> Map.tryFind storageName latest.SecondaryOrder)
                                            >> Option.exists (fun ordered -> isStored ordered point)
                                        (exactKeyOwner cache.Value claim).IsSome
                                        || hasPoint (tableAt live database tableName)
                                        || (live.ConsistentReadViews.Values
                                            |> Seq.exists (fun catalog ->
                                                Map.tryFind (database.ToLowerInvariant()) catalog
                                                |> Option.bind (Map.tryFind (normalizeTableName tableName))
                                                |> hasPoint))
                                    let contains key =
                                        decode.Value key
                                        |> Option.exists (fun point ->
                                            if not (between point) then false
                                            else
                                                pendingBoundaries <- pendingBoundaries |> List.skipWhile (remains >> not)
                                                pendingBoundaries |> List.tryHead |> Option.forall (fun (bound, _) ->
                                                    let order = comparePhysical point bound
                                                    if besideUpper then order > 0 else order < 0))
                                    registerIndexGap cache.Value context identity contains

                        let unchanged current =
                            tableAt current database tableName
                            |> Option.exists (fun latest ->
                                latest.SchemaRevision = table.SchemaRevision
                                && (Map.tryFind storageName latest.SecondaryOrder
                                    |> Option.exists (fun order -> obj.ReferenceEquals(order, entries) || order.SetEquals entries)))

                        let scan current =
                            let stopAtPending claim =
                                if wait = NoWait then raise (LockNowait database)
                                else raise (OrderedSecondaryPending claim)

                            let pending = nextPending ()
                            let ids = ResizeArray<RowId>()
                            let lockRecord (entry: SecondaryOrderEntry) =
                                let admission = if wait = WaitForLocks then NoWait else wait
                                try
                                    acquireTransactionReadTargets TimeSpan.Zero current database tableName strength admission [ entry.RowId ]
                                    |> List.isEmpty |> not
                                with LockNowait _ when wait = WaitForLocks ->
                                    raise (OrderedSecondaryRowLocked(entry.RowId, entry.Values, None))

                            let mutable index = if traversal = Forward then selected.First else selected.AfterLast - 1
                            let mutable starting = true
                            let belowLimit () = limit |> Option.forall (fun count -> ids.Count < count)
                            while belowLimit () && index >= selected.First && index < selected.AfterLast do
                                Limits.checkQueryInterruption queryCancellation.Value
                                let entry = entries.[index]
                                match pending with
                                | Some(pending, claim) when
                                    (entry.Values |> List.map keyPart |> tryAllSome
                                     |> Option.exists (fun key -> compareKeys pending key <= 0)) ->
                                    stopAtPending claim
                                | _ -> ()
                                if starting && traversal = Backward then registerGap false (index + 1)
                                starting <- false
                                // Lower-isolation OFFSET records only retain
                                // a row lock if the cursor had to wait.
                                if releaseOffset && ids.Count < offset then
                                    match conflictingTransactionReadTarget current database tableName strength entry.RowId with
                                    | None -> ids.Add entry.RowId
                                    | Some _ when wait = SkipLocked -> ()
                                    | Some _ when wait = NoWait -> raise (LockNowait database)
                                    | Some writes -> raise (OrderedSecondaryRowLocked(entry.RowId, entry.Values, writes))
                                else
                                    // The secondary next-key lock precedes the
                                    // attempt to acquire the clustered record.
                                    registerGap true index
                                    if lockRecord entry then ids.Add entry.RowId
                                index <- if traversal = Forward then index + 1 else index - 1
                            if belowLimit () then
                                pending |> Option.iter (snd >> stopAtPending)
                                if protectsGaps then
                                    if traversal = Backward then
                                        if starting then registerGap false selected.AfterLast
                                        if not exactUnique && index >= 0 then
                                            registerGap true index
                                            lockRecord entries.[index] |> ignore
                                    else
                                        registerGap true selected.AfterLast
                                        // An explicit upper bound can leave a rejected
                                        // successor within the equality prefix.
                                        if upper.IsSome && index < entries.Count
                                           && List.take prefix.Length entries.[index].Values = prefix then
                                            lockRecord entries.[index] |> ignore
                            let consumedOffset = min offset ids.Count
                            ids |> Seq.skip consumedOffset |> Set.ofSeq, consumedOffset

                        let current = refresh ()
                        if not (unchanged current) then Some(Error current)
                        else
                            try
                                withTransactionLockCheckpoint current (fun () ->
                                    // A completed seek must survive a concurrent
                                    // delete or key move. A conflict retains
                                    // the earlier row locks across the wait.
                                    let scanned =
                                        try
                                            // Observe pending keys and protect the visited gaps
                                            // before a new ordered-key claim can enter them.
                                            let rows = if releaseOffset then scan current else lock cache.Value.SyncRoot (fun () -> scan current)
                                            Ok rows
                                        with
                                        | LockNowait _ -> Error SecondaryNowait
                                        | OrderedSecondaryPending claim -> Error(SecondaryPendingKey claim)
                                        | OrderedSecondaryRowLocked(id, key, writes) -> Error(SecondaryLockedRow(id, key, writes))
                                    match scanned with
                                    | Error conflict -> Error conflict
                                    | Ok(rows, offset) ->
                                        let latest = refresh ()
                                        if not (unchanged latest) then raise (ReopenOrderedSecondaryRead latest)
                                        Ok(latest, rows, offset))
                                |> function
                                    | Ok selection -> Some(Ok selection)
                                    | Error SecondaryNowait -> raise (LockNowait database)
                                    | Error(SecondaryPendingKey claim) ->
                                        waitForTransactionReadDependencies timeout current database tableName [ claim ] []
                                        Some(Error(refresh ()))
                                    | Error(SecondaryLockedRow(id, key, writes)) ->
                                        withTransactionLockCheckpoint current (fun () ->
                                            acquireTransactionReadTargets timeout current database tableName strength WaitForLocks [ id ]
                                            |> ignore
                                            let latest = refresh ()
                                            let stillAtKey =
                                                tableAt latest database tableName
                                                |> Option.filter (fun candidate -> candidate.SchemaRevision = table.SchemaRevision)
                                                |> Option.bind (fun candidate -> candidate.RowsArray.TryFind id)
                                                |> Option.exists (fun row -> List.map (fun index -> row.[index]) group.Indices = key)
                                            let rewritten =
                                                match writes with
                                                | Some journal when journal.IsValueCreated ->
                                                    let rows = journal.Value
                                                    let address = struct (database.ToLowerInvariant(), normalizeTableName tableName, table.SchemaRevision, id)
                                                    lock rows (fun () ->
                                                        match rows.TryGetValue address with
                                                        | true, row -> List.map (fun index -> row.[index]) group.Indices <> key
                                                        | _ -> false)
                                                | _ -> false
                                            // A deleted or moved entry is no longer the
                                            // record this cursor was waiting to visit. At
                                            // lower isolation a rewritten OFFSET entry is
                                            // revisited even if rollback restored its key.
                                            if not stillAtKey || rewritten then raise (ReopenOrderedSecondaryRead latest)
                                            Some(Error latest))
                            with ReopenOrderedSecondaryRead latest -> Some(Error latest)))))

    let rec acquire snapshot =
        match tryAcquire snapshot with
        | Some(Error latest) -> acquire latest
        | Some(Ok selection) -> Some selection
        | None -> None

    acquire store

let internal lockJoinedSecondaryPrefix timeout store live refresh strength database name protectGaps (index: SecondaryLockIndex) prefix =
    tryLockOrderedSecondaryRead timeout store live refresh database name index.IndexName index.KeyTerms
        prefix None None strength WaitForLocks (not protectGaps) 0 None
    |> Option.isSome

let private tryOrderedIndexPrefixRangeSliceInTableWith
    (allowed: string -> bool)
    (store: Store)
    (table: Table)
    (terms: OrderedKeyTerm list)
    (prefixValues: Value list)
    (lower: (Value * bool) option)
    (upper: (Value * bool) option)
    =
    if prefixValues.IsEmpty || prefixValues.Length >= terms.Length || (lower.IsNone && upper.IsNone) then
        None
    else
        tryOrderedIndexSliceWithPrefix allowed store (Some table) terms prefixValues lower upper

let internal tryOrderedIndexPrefixRangeLookupInTableWith allowed store table terms prefixValues lower upper =
    tryOrderedIndexPrefixRangeSliceInTableWith allowed store table terms prefixValues lower upper
    |> Option.map orderedLookup

let internal tryOrderedIndexRangeInTableWith allowed store table terms lower upper =
    tryOrderedIndexSliceWithPrefix allowed store (Some table) terms [] lower upper
    |> Option.map orderedLookup

let internal tryOrderedEqualityPrefixRangeRowsInTableWith allowed store table terms prefixValues lower upper =
    if prefixValues |> List.exists (function VString _ -> true | _ -> false) then
        tryOrderedIndexWithPrefix allowed store (Some table) terms prefixValues lower upper
        |> Option.map (fun (table, entries, prefix, slice, traversal) ->
            let slices = orderedEqualityPrefixSlices entries prefix slice
            let count = slices |> List.sumBy (fun slice -> slice.AfterLast - slice.First)
            let ordered = if traversal = Backward then List.rev slices else slices
            let rows =
                ordered
                |> Seq.collect (orderedEntries traversal)
                |> Seq.choose (fun entry -> table.RowsArray.TryFind entry.RowId)
            count, rows)
    else
        tryOrderedIndexPrefixRangeLookupInTableWith allowed store table terms prefixValues lower upper
        |> Option.map (fun lookup -> lookup.OrderedRowCount, lookup.OrderedRows)

let internal tryOrderedIndexPrefixRangeRowIdsInTableWith allowed store table terms prefixValues lower upper =
    tryOrderedIndexPrefixRangeSliceInTableWith allowed store table terms prefixValues lower upper
    |> Option.map (fun (_, slice, traversal) ->
        let following =
            match traversal with
            | Forward -> slice.AfterLast
            | Backward -> slice.First - 1

        let followingRow =
            if following >= 0 && following < slice.Entries.Count then Some slice.Entries[following].RowId
            else None

        slice.ColumnIndices, slice.AfterLast - slice.First, (orderedEntries traversal slice |> Seq.map _.RowId), followingRow)

let internal tryOrderedIndexPrefixRangeLookupWith allowed store dbName tableName terms prefixValues lower upper =
    tableAt store dbName tableName
    |> Option.bind (fun table ->
        tryOrderedIndexPrefixRangeLookupInTableWith allowed store table terms prefixValues lower upper)

let internal tryOrderedIndexPrefixRangeLookup store dbName tableName terms prefixValues lower upper =
    tryOrderedIndexPrefixRangeLookupWith (fun _ -> true) store dbName tableName terms prefixValues lower upper

let tryCompositeOrderedLookup
    (store: Store)
    (dbName: string)
    (tableName: string)
    (columnOrders: (string * Direction) list)
    : OrderedLookup option =
    columnOrders
    |> List.map (fun (columnName, direction) ->
        { OrderedColumnName = columnName
          OrderedTransform = None
          OrderedDirection = direction })
    |> tryOrderedIndexLookup store dbName tableName

let tryEqualityKeyProbeForTransform
    (store: Store)
    (dbName: string)
    (tableName: string)
    (columnName: string)
    (transform: IndexTransform option)
    (literal: Value)
    : (Table * EqualityIndex) option =
    tableAt store dbName tableName
    |> Option.bind (fun table ->
        tryEqualityIndexForTransform table columnName transform
        |> Option.filter (acceptsExactSingleColumnProbe store table literal)
        |> Option.map (fun index -> table, index))

/// Finds a stored-column equality index for an exactly coercible literal.
let tryEqualityKeyProbe
    (store: Store)
    (dbName: string)
    (tableName: string)
    (columnName: string)
    (literal: Value)
    : (Table * EqualityIndex) option =
    tryEqualityKeyProbeForTransform store dbName tableName columnName None literal

/// Exact-value coercion keeps an index key equivalent to a stored value;
/// callers scan when that proof is unavailable.
let tryEqualityLookupInTable
    (store: Store)
    (table: Table)
    (columnName: string)
    (literal: Value)
    : (ColumnDef list * (RowId * Value[]) list) option =
    tryEqualityIndex table columnName
    |> Option.bind (fun index ->
        equalityLookupRows store table index StoredValues [ literal ]
        |> Option.map (fun rows -> table.Columns, rows))

let tryEqualityLookup
    (store: Store)
    (dbName: string)
    (tableName: string)
    (columnName: string)
    (literal: Value)
    : (ColumnDef list * (RowId * Value[]) list) option =
    tableAt store dbName tableName
    |> Option.bind (fun table -> tryEqualityLookupInTable store table columnName literal)

let private foreignKeyDatabase childDatabase (foreignKey: ForeignKeyDef) =
    foreignKey.RefDatabase |> Option.defaultValue childDatabase

[<Struct>]
type private TableAddress =
    { Database: string
      Table: string }

let private tableAddress (database: string) table =
    { Database = database.ToLowerInvariant()
      Table = normalizeTableName table }

let private referencedTableAddress childDatabase foreignKey =
    tableAddress (foreignKeyDatabase childDatabase foreignKey) foreignKey.RefTable

let private tryCatalogTable address (catalog: Catalog) =
    catalog
    |> tryCatalogDatabase address.Database
    |> Option.bind (Map.tryFind address.Table)

let private setCatalogTable address table (catalog: Catalog) =
    match tryCatalogDatabaseEntry address.Database catalog with
    | Some(databaseName, database) ->
        catalog |> Map.add databaseName (database |> Map.add address.Table table)
    | None -> catalog

// MySQL can expose fresh cardinalities in SHOW INDEX while a cached table
// handle still costs each probe at one row. Another opener refreshes the
// estimate shared by both connections. Index revisions survive row changes
// and give a recreated table its own cache lifetime.
type private IndexSample =
    | OpenedBy of int
    | RowsPerKey of Map<string, float>

let private indexSamples = ConditionalWeakTable<Map<string, int64>, IndexSample ref>()

let private rowsPerKey rows distinct =
    max 1.0 (float rows / float (max 1 distinct))

let private sampleIndexes (table: Table) =
    table.SecondaryIndex
    |> Map.map (fun _ buckets -> rowsPerKey table.RowsArray.Count buckets.Count)
    |> RowsPerKey

let internal observeTableOpen connection (table: Table) =
    if not table.SecondaryIndex.IsEmpty then
        let slot =
            match indexSamples.TryGetValue table.ReadIndexRevisions with
            | true, slot -> slot
            | _ ->
                indexSamples.GetValue(table.ReadIndexRevisions, fun _ ->
                    if table.RowsArray.Count = 0 then ref (OpenedBy connection)
                    else ref (sampleIndexes table))
        match Volatile.Read(&slot.contents) with
        | OpenedBy first as previous when first <> connection ->
            Interlocked.CompareExchange(&slot.contents, sampleIndexes table, previous) |> ignore
        | _ -> ()

let internal estimatedRowsPerProbe (table: Table) (index: EqualityIndexMatch) =
    if index.Unique then 1.0
    else
        match indexSamples.TryGetValue table.ReadIndexRevisions with
        | true, slot ->
            match Volatile.Read(&slot.contents) with
            | RowsPerKey estimates -> Map.tryFind index.Name estimates |> Option.defaultValue 1.0
            | OpenedBy _ -> 1.0
        | _ -> 1.0

/// ANALYZE publishes metadata and refreshes the planner's leading-key estimates.
let analyzeTable (store: Store) (dbName: string) (tableName: string) : Result<unit, StorageError> =
    withDatabasePublishing store dbName
        (fun (_, statistics) -> [ TableStatisticsRefreshed(dbName, tableName, statistics) ])
        (fun database ->
            tryGetTable dbName database tableName
            |> Result.map (fun table ->
                let statistics = captureTableStatistics DateTime.UtcNow table
                let key = normalizeTableName tableName
                Map.add key { table with Statistics = Some statistics } database, (table.ReadIndexRevisions, statistics)))
    |> Result.map (fun (revisions, statistics) ->
        if not revisions.IsEmpty then
            let estimates =
                statistics.IndexCardinality
                |> Map.map (fun _ counts ->
                    counts
                    |> List.tryHead
                    |> Option.map (rowsPerKey statistics.RowEstimate)
                    |> Option.defaultValue 1.0)
            indexSamples.AddOrUpdate(revisions, ref (RowsPerKey estimates)))

let private flushTableFullText flushPostings table =
    if table.FullTextIndexes.IsEmpty then table
    else { table with FullTextIndexes = table.FullTextIndexes |> Map.map (fun _ index -> flushPostings index) }

let private cachedFullTextBytes (table: Table) =
    if table.FullTextIndexes.IsEmpty then 0L
    else table.FullTextIndexes |> Seq.sumBy (fun (KeyValue(_, index)) -> (FullText.cacheBudget index).Bytes)

let internal sampleFullTextCachePressure (store: Store) =
    store.CatalogPublication.Publish(fun () ->
        let pressure = store.FullTextCachePressure
        if not pressure.Armed then
            let total = store.Databases.Values |> Seq.sumBy (fun slot ->
                slot.Value |> Seq.sumBy (fun (KeyValue(_, table)) -> cachedFullTextBytes table))
            pressure.Armed <- total > int64 store.FullTextTotalCacheSize)

let internal flushFullText (store: Store) dbName tableName =
    withDatabasePublishing store dbName
        (fun () -> [ FullTextPostingsFlushed(dbName, tableName) ])
        (fun database ->
            tryGetTable dbName database tableName
            |> Result.map (fun table -> Map.add (normalizeTableName tableName) (flushTableFullText FullText.flushPostings table) database, ()))

let internal syncFullTextCachesUnderPressure (store: Store) =
    let pressure = store.FullTextCachePressure
    let requests =
        if (Threading.Volatile.Read(&pressure.Requests)).IsEmpty then Map.empty
        else
            store.CatalogPublication.Publish(fun () ->
                let pending = pressure.Requests
                Threading.Volatile.Write(&pressure.Requests, Map.empty)
                pending)

    let needsSync dbName tableName (table: Table) =
        cachedFullTextBytes table > int64 store.FullTextCacheSize / 10L
        || match Map.tryFind (dbName, tableName) requests with
           | None -> false
           | Some(indexName, cycle) ->
               match Map.tryFind indexName table.FullTextIndexes with
               | Some index -> obj.ReferenceEquals(cycle, FullText.cacheCycle index)
               | None -> false

    for KeyValue(dbName, slot) in store.Databases do
        for KeyValue(tableName, table) in slot.Value do
            if needsSync dbName tableName table then
                withDatabasePublishing store dbName
                    (fun synced -> if synced then [ FullTextCacheSynced(dbName, tableName) ] else [])
                    (fun database ->
                        match Map.tryFind tableName database with
                        | Some current when needsSync dbName tableName current ->
                            let synced = flushTableFullText FullText.syncCachedPostings current
                            Ok(Map.add tableName synced database, true)
                        | _ -> Ok(database, false))
                |> ignore

type private FullTextSyncWorker =
    { Timer: Threading.Timer
      mutable Owners: int }

let private fullTextSyncWorkers = Runtime.CompilerServices.ConditionalWeakTable<obj, FullTextSyncWorker>()

let internal acquireFullTextSync (store: Store) : IDisposable =
    let worker =
        lock fullTextSyncWorkers (fun () ->
            let worker = fullTextSyncWorkers.GetValue(store.Lock, fun _ ->
                let owner = WeakReference<Store>(store)
                let mutable timer: Threading.Timer = null
                let mutable running = 0
                let mutable lastSample = Diagnostics.Stopwatch.GetTimestamp()
                let tick _ =
                    if Threading.Interlocked.CompareExchange(&running, 1, 0) = 0 then
                        try
                            match owner.TryGetTarget() with
                            | true, current ->
                                try
                                    syncFullTextCachesUnderPressure current
                                    if Diagnostics.Stopwatch.GetElapsedTime(lastSample).TotalSeconds >= 5.0 then
                                        sampleFullTextCachePressure current
                                        lastSample <- Diagnostics.Stopwatch.GetTimestamp()
                                with error -> Log.diagnostic "fsdb: full-text cache sync: %s" error.Message
                            | false, _ -> timer.Dispose()
                        finally
                            Threading.Volatile.Write(&running, 0)
                timer <- new Threading.Timer(tick, null, 200, 200)
                { Timer = timer; Owners = 0 })
            worker.Owners <- worker.Owners + 1
            worker)

    let mutable disposed = 0
    { new IDisposable with
        member _.Dispose() =
            if Threading.Interlocked.Exchange(&disposed, 1) = 0 then
                let stop =
                    lock fullTextSyncWorkers (fun () ->
                        worker.Owners <- worker.Owners - 1
                        if worker.Owners = 0 then fullTextSyncWorkers.Remove store.Lock else false)
                if stop then worker.Timer.DisposeAsync().AsTask().GetAwaiter().GetResult() }

/// Materializes missing or expired metadata estimates on the first read.
/// The refreshed roots and their WAL events are published together, so later
/// row writes cannot silently turn an uncached first read into a live count.
let ensureTableStatistics (store: Store) (expirySeconds: int64) : unit =
    if expirySeconds > 0L then
        let expired (now: DateTime) (table: Table) : bool =
            match table.Statistics with
            | None -> true
            | Some statistics ->
                (now - statistics.RefreshedAt).TotalSeconds >= float expirySeconds
                || (statistics.IndexCardinality.IsEmpty
                    && (not table.Indexes.IsEmpty || not (primaryKeyColumns table).IsEmpty))

        let now = DateTime.UtcNow

        for KeyValue(dbName, database) in store.Catalog do
            if database |> Map.exists (fun _ table -> expired now table) then
                let refresh (current: Database) : Result<Database * CommitEvent list, StorageError> =
                    let mutable updated = current
                    let events = ResizeArray<CommitEvent>()
                    let now = DateTime.UtcNow

                    for KeyValue(tableName, table) in current do
                        if expired now table then
                            let statistics = captureTableStatistics now table
                            updated <- Map.add tableName { table with Statistics = Some statistics } updated
                            events.Add(TableStatisticsRefreshed(dbName, table.OriginalName, statistics))

                    Ok(updated, List.ofSeq events)

                withDatabasePublishing store dbName id refresh |> ignore

let private catalogTableIdentity (catalog: Catalog) address =
    let database = catalogDatabaseName address.Database catalog

    let table =
        catalog
        |> tryCatalogTable address
        |> Option.map _.OriginalName
        |> Option.defaultValue address.Table

    database, table

let private foreignKeyRestrict catalog childAddress foreignKey =
    let database, table = catalogTableIdentity catalog childAddress
    ForeignKeyRestrict(database, table, foreignKey)

let private referencingForeignKeys (catalog: Catalog) (parent: TableAddress) : (TableAddress * ForeignKeyDef) list =
    catalog
    |> Map.toList
    |> List.collect (fun (childDatabase, database) ->
        database
        |> Map.toList
        |> List.collect (fun (childTable, table) ->
            table.ForeignKeys
            |> List.choose (fun foreignKey ->
                if referencedTableAddress childDatabase foreignKey = parent then
                    Some(tableAddress childDatabase childTable, foreignKey)
                else
                    None)))

let private retargetForeignKeys
    (oldParent: TableAddress)
    (newParentDatabase: string)
    (newTableName: string)
    (catalog: Catalog)
    =
    catalog
    |> Map.map (fun childDatabase database ->
        database
        |> Map.map (fun _ table ->
            let referencesParent foreignKey =
                referencedTableAddress childDatabase foreignKey = oldParent

            if table.ForeignKeys |> List.exists referencesParent |> not then
                table
            else
                { table with
                    SchemaRevision = nextSchemaRevision ()
                    ForeignKeys =
                        table.ForeignKeys
                        |> List.map (fun foreignKey ->
                            if referencesParent foreignKey then
                                { foreignKey with
                                    RefDatabase =
                                        if String.Equals(childDatabase, newParentDatabase, StringComparison.OrdinalIgnoreCase) then
                                            None
                                        else
                                            Some newParentDatabase
                                    RefTable = newTableName }
                            else
                                foreignKey) }))

let private tryForeignKeyParent (catalog: Catalog) (childDatabase: string) (childDb: Database) (foreignKey: ForeignKeyDef) =
    let parent = referencedTableAddress childDatabase foreignKey

    if String.Equals(parent.Database, childDatabase, StringComparison.OrdinalIgnoreCase) then
        Map.tryFind parent.Table childDb
    else
        tryCatalogTable parent catalog

let private checkFkParent
    (catalog: Catalog)
    (childDatabase: string)
    (childDb: Database)
    (child: Table)
    (row: Value[])
    (fk: ForeignKeyDef)
    : Result<unit, StorageError> =
    match fk.Columns |> traverse (resolveColumn child.Columns) with
    | Error _ -> Ok()
    | Ok idxs ->
        let values = idxs |> List.map (fun i -> row.[i])

        if values |> List.exists ((=) VNull) then
            Ok()
        else
            match tryForeignKeyParent catalog childDatabase childDb fk with
            | None -> Error(ForeignKeyParentMissing(childDatabase, child.OriginalName, fk))
            | Some parent ->
                match fk.RefColumns |> traverse (resolveColumn parent.Columns) with
                | Error _ -> Ok()
                | Ok refIdxs ->
                    let columnPairs = List.zip idxs refIdxs
                    let needsRowComparison =
                        columnPairs
                        |> List.exists (fun (childIndex, parentIndex) ->
                            foreignKeyNeedsRowComparison child.Columns.[childIndex] parent.Columns.[parentIndex])
                    let matchesParent = foreignKeyRowsMatch child.Columns parent.Columns columnPairs row
                    // Key encoding uses absolute column positions, so the probe
                    // must have the parent's full row width.
                    let probeRow = Array.create parent.Columns.Length VNull
                    List.iter2 (fun i value -> probeRow.[i] <- value) refIdxs values
                    let parentKey = encodeConstraintKey parent.Columns refIdxs probeRow
                    let referencesCandidate =
                        referencedTableAddress childDatabase fk = tableAddress childDatabase child.OriginalName
                        && (if needsRowComparison then matchesParent row else parentKey = encodeConstraintKey parent.Columns refIdxs row)
                    let found =
                        referencesCandidate
                        || if needsRowComparison then parent.RowsArray |> Seq.exists matchesParent
                           else
                               match parentUniqueIndex parent refIdxs with
                               | Some index -> parentKey |> Option.exists index.ContainsKey
                               | None -> parent.RowsArray |> Seq.exists matchesParent

                    if found then Ok() else Error(ForeignKeyParentMissing(childDatabase, child.OriginalName, fk))

let private foreignKeyIndexColumns (table: Table) (foreignKey: ForeignKeyDef) =
    table.Indexes
    |> List.tryFind (ForeignKeyIndexes.supports foreignKey.Columns)
    |> Option.map _.Columns
    |> Option.defaultValue foreignKey.Columns

let private checkFkParents
    (catalog: Catalog)
    (childDatabase: string)
    (childDb: Database)
    (child: Table)
    (previous: Value[] option)
    (row: Value[])
    : Result<unit, StorageError> =
    let requiresCheck foreignKey =
        match previous with
        | None -> true
        | Some before ->
            // InnoDB rechecks a reference when its index record changes.
            primaryKeyColumns child @ foreignKeyIndexColumns child foreignKey
            |> List.exists (fun name ->
                match resolveColumn child.Columns name with
                | Ok index -> before.[index] <> row.[index]
                | Error _ -> false)
    child.ForeignKeys
    |> List.filter requiresCheck
    |> traverse (checkFkParent catalog childDatabase childDb child row)
    |> Result.map ignore

/// As `withDatabase`, one level deeper: look up `tableName` within the
/// database too, and re-key the updated table back under its normalized
/// name.
let private withTable
    (store: Store)
    (dbName: string)
    (tableName: string)
    (f: Table -> Result<Table * 'a, StorageError>)
    : Result<'a, StorageError> =
    withDatabase store dbName (fun db ->
        tryGetTable dbName db tableName
        |> Result.bind (fun table -> f table |> Result.map (fun (table', result) -> Map.add (normalizeTableName tableName) table' db, result)))

/// Validates type parameters at DDL time, where the real column name is in
/// scope for MySQL-compatible errors. Runtime coercion repeats DECIMAL's
/// bounds because CAST and JSON_TABLE create synthetic column definitions.
let internal validateColumnType (c: ColumnDef) : Result<unit, StorageError> =
    let maxVarcharLength = 65535 / Collation.maxBytesPerCharacter c.Charset

    let displayError =
        match c.Type, c.NumericDisplay with
        | _, Some { Width = Some width } when width > 255 ->
            Some(ExpressionError(1439, sprintf "Display width out of range for column '%s' (max = 255)" c.Name))
        | (TFloat _ | TDouble _), Some { Width = Some width } when width < 1 ->
            Some(ExpressionError(1439, sprintf "Display width out of range for column '%s' (max = 255)" c.Name))
        | (TFloat _ | TDouble _), Some { Decimals = Some decimals } when decimals > 30 ->
            Some(ExpressionError(1425, sprintf "Too big scale %d specified for column '%s'. Maximum is 30." decimals c.Name))
        | (TFloat _ | TDouble _), Some { Width = Some width; Decimals = Some decimals } when decimals > width ->
            Some(ExpressionError(1427, sprintf "For float(M,D), double(M,D) or decimal(M,D), M must be >= D (column '%s')." c.Name))
        | _ -> None

    match displayError with
    | Some error -> Error error
    | None when c.OnUpdateCurrentTimestamp && not (supportsCurrentTimestamp c) ->
        Error(ExpressionError(1294, sprintf "Invalid ON UPDATE clause for '%s' column" c.Name))
    | None when c.Srid.IsSome && (match c.Type with TGeometry _ -> false | _ -> true) ->
        Error(ExpressionError(1221, "Incorrect usage of SRID and non-geometry column"))
    | None when c.Srid |> Option.exists (fun srid -> SpatialReferenceSystems.tryFind (int srid) |> Option.isNone) ->
        Error(ExpressionError(3548, sprintf "There's no spatial reference system with SRID %u." (Option.defaultValue 0u c.Srid)))
    | None ->
        match c.Type with
        | TChar length when length < 1 || length > 255 ->
            Error(ExpressionError(1074, sprintf "Column length too big for column '%s' (max = 255); use BLOB or TEXT instead" c.Name))
        | TVarchar length when length < 1 || length > maxVarcharLength ->
            Error(
                ExpressionError(
                    1074,
                    sprintf "Column length too big for column '%s' (max = %d); use BLOB or TEXT instead" c.Name maxVarcharLength
                )
            )
        | TBinary length when length < 1 || length > 255 ->
            Error(ExpressionError(1074, sprintf "Column length too big for column '%s' (max = 255); use BLOB or TEXT instead" c.Name))
        | TVarBinary length when length < 1 || length > 65535 ->
            Error(ExpressionError(1074, sprintf "Column length too big for column '%s' (max = 65535); use BLOB or TEXT instead" c.Name))
        | TBit width when width < 1 -> Error(ExpressionError(3013, sprintf "Invalid size for column '%s'." c.Name))
        | TBit width when width > 64 ->
            Error(ExpressionError(1439, sprintf "Display width out of range for column '%s' (max = 64)" c.Name))
        | TDateTime fsp
        | TTimestamp fsp
        | TTime fsp when fsp > 6 -> Error(PrecisionTooBig(c.Name, fsp))
        | TDecimal(precision, _, _) when precision < 1 || precision > 65 ->
            Error(ExpressionError(1426, sprintf "Too-big precision %d specified for '%s'. Maximum is 65." precision c.Name))
        | TDecimal(_, scale, _) when scale < 0 || scale > 30 ->
            Error(ExpressionError(1425, sprintf "Too big scale %d specified for column '%s'. Maximum is 30." scale c.Name))
        | TDecimal(precision, scale, _) when scale > precision ->
            Error(ExpressionError(1427, sprintf "For decimal(M,D), M must be >= D (column '%s')." c.Name))
    // VECTOR shares the parse-anything-validate-at-DDL discipline: the
    // parser accepts any dimension, MySQL 9's 1..16383 range is enforced
    // here with real MySQL's 1074 shape for an over-long column.
        | TVector dim when dim < 1 || dim > 16383 ->
            Error(ExpressionError(1074, sprintf "Column length too big for column '%s' (max = 16383); use BLOB or TEXT instead" c.Name))
        | _ when c.Comment.EnumerateRunes() |> Seq.length > 1024 ->
            Error(ExpressionError(1629, sprintf "Comment for field '%s' is too long (max = 1024)" c.Name))
        | _ -> Ok()

/// MySQL 9 forbids a VECTOR column in any key — primary, unique, or plain
/// index (a 16KB-per-row float blob is nothing an index can order). Same
/// message shape as JSON's ER_JSON_USED_AS_KEY, whose code this borrows
/// since the 8.4 oracle can't arbitrate the real MySQL 9 number.
let private checkVectorKeyColumns (columns: ColumnDef list) (indexes: IndexDef list) : Result<unit, StorageError> =
    let vectorKeyError name =
        Error(ExpressionError(3152, sprintf "VECTOR column '%s' cannot be used in key specification." name))

    let isVector (c: ColumnDef) =
        match c.Type with
        | TVector _ -> true
        | _ -> false

    match columns |> List.tryFind (fun c -> isVector c && (c.PrimaryKey || c.Unique)) with
    | Some c -> vectorKeyError c.Name
    | None ->
        indexes
        |> List.collect (fun ix -> ix.Columns)
        |> List.tryFind (fun name ->
            columns
            |> List.exists (fun c -> isVector c && String.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)))
        |> function
            | Some name -> vectorKeyError name
            | None -> Ok()

let private geometryColumn (columns: ColumnDef list) name =
    columns
    |> List.tryFind (fun column -> String.Equals(column.Name, name, StringComparison.OrdinalIgnoreCase))
    |> Option.filter (fun column -> match column.Type with TGeometry _ -> true | _ -> false)

let private normalizeGeometryIndex (columns: ColumnDef list) (index: IndexDef) =
    if
        index.Kind = BTree
        && not index.Unique
        && (index.Columns |> List.exists (geometryColumn columns >> Option.isSome))
    then
        { index with Kind = SpatialIndex }
    else
        index

let private normalizeGeometryIndexes (columns: ColumnDef list) =
    List.map (normalizeGeometryIndex columns)

let private checkGeometryKeyColumns (columns: ColumnDef list) (indexes: IndexDef list) : Result<unit, StorageError> =
    let isGeometry (column: ColumnDef) =
        match column.Type with
        | TGeometry _ -> true
        | _ -> false

    match columns |> List.tryFind (fun column -> isGeometry column && (column.PrimaryKey || column.Unique)) with
    | Some _ -> Error(ExpressionError(3728, "Spatial indexes can't be primary or unique indexes."))
    | None ->
        indexes
        |> List.tryPick (fun index ->
            if index.Unique && (index.Columns |> List.exists (geometryColumn columns >> Option.isSome)) then
                Some(ExpressionError(3728, "Spatial indexes can't be primary or unique indexes."))
            elif index.Kind <> SpatialIndex then
                None
            elif index.KeyColumns.Length > 1 then
                Some(ExpressionError(1070, "Too many key parts specified; max 1 parts allowed"))
            else
                match index.KeyColumns with
                | [ key ] ->
                    match geometryColumn columns key.Name with
                    | None -> Some(ExpressionError(1687, "A SPATIAL index may only contain a geometrical type column"))
                    | Some _ when key.PrefixLength.IsSome ->
                        Some(ExpressionError(1089, "Incorrect prefix key; the used key part isn't a string, the used length is longer than the key part, or the storage engine doesn't support unique prefix keys"))
                    | Some _ when key.Direction <> Asc ->
                        Some(ExpressionError(1221, "Incorrect usage of spatial/fulltext/hash index and explicit index order"))
                    | Some _ when key.Transform.IsSome ->
                        Some(ExpressionError(1687, "A SPATIAL index may only contain a geometrical type column"))
                    | Some column when column.Nullable ->
                        Some(ExpressionError(1252, "All parts of a SPATIAL index must be NOT NULL"))
                    | Some _ -> None
                | _ -> Some(ExpressionError(1064, "A SPATIAL index requires one column")))
        |> Option.map Error
        |> Option.defaultValue (Ok())

let private duplicatePlainIndexPart (parts: IndexColumn list) =
    let rec find (seen: Set<string>) (remaining: IndexColumn list) =
        match remaining with
        | [] -> None
        | part :: rest when part.Name <> "" && part.Transform.IsNone ->
            let name = part.Name.ToLowerInvariant()
            if Set.contains name seen then Some part.Name
            else find (Set.add name seen) rest
        | _ :: rest -> find seen rest

    find Set.empty parts

let private checkIndexLengths (columns: ColumnDef list) (indexes: IndexDef list) : Result<unit, StorageError> =
    let fullLength column =
        match column.Type with
        | TChar length
        | TVarchar length -> Some(length * Collation.maxBytesPerCharacter column.Charset)
        | TBinary length
        | TVarBinary length -> Some length
        | TTinyInt _
        | TBool -> Some 1
        | TSmallInt _ -> Some 2
        | TMediumInt _ -> Some 3
        | TInt _
        | TFloat _ -> Some 4
        | TBigInt _
        | TDouble _ -> Some 8
        | TDecimal(precision, _, _) -> Some((precision + 2) / 2)
        | TBit width -> Some((width + 7) / 8)
        | TDate -> Some 3
        | TDateTime _
        | TTimestamp _ -> Some 8
        | TTime _ -> Some 3
        | TYear -> Some 1
        | TEnum _ -> Some 2
        | TSet values -> Some((values.Length + 7) / 8)
        | _ -> None

    let partLength (index: IndexDef) (column: IndexColumn) =
        match FunctionalIndex.tryKeyPart column with
        | None when index.Unique -> Error(ExpressionError(1235, "This version of fsdb doesn't yet support this unique expression index"))
        | None -> Ok 0
        | Some(columnName, transform) ->
            match columns |> List.tryFind (fun definition -> String.Equals(definition.Name, columnName, StringComparison.OrdinalIgnoreCase)) with
            | None -> Error(ExpressionError(1072, sprintf "Key column '%s' doesn't exist in table" columnName))
            | Some definition
                when transform
                     |> Option.exists (fun transform -> FunctionalIndex.supportsColumn transform definition) ->
                transform
                |> Option.bind (FunctionalIndex.fixedKeyLength definition.Type)
                |> Option.orElseWith (fun () -> fullLength definition)
                |> Option.defaultValue 0
                |> Ok
            | Some _ when index.Unique && (transform |> Option.exists (function Expression _ -> true | _ -> false)) ->
                Error(ExpressionError(1235, "This version of fsdb doesn't yet support this unique expression index"))
            | Some _
                when transform
                     |> Option.exists (function
                         | Expression _ -> false
                         | transform -> FunctionalIndex.isBuiltin transform) ->
                Error(ExpressionError(3757, "Cannot create a functional index on this expression."))
            | Some definition ->
                match column.PrefixLength, fullLength definition with
                | Some prefix, _ when prefix < 1 -> Error(ExpressionError(1089, "Incorrect prefix key"))
                | Some prefix, _ ->
                    let multiplier =
                        match definition.Type with
                        | TChar _
                        | TVarchar _
                        | TTinyText
                        | TText
                        | TMediumText
                        | TLongText -> Collation.maxBytesPerCharacter definition.Charset
                        | _ -> 1

                    Ok(prefix * multiplier)
                | None, Some length -> Ok length
                | None, None when index.Kind.IsFullText || index.Kind = SpatialIndex -> Ok 0
                | None, None ->
                    Error(ExpressionError(1170, sprintf "BLOB/TEXT column '%s' used in key specification without a key length" definition.Name))

    indexes
    |> traverse (fun index ->
        match duplicatePlainIndexPart index.KeyColumns with
        | Some name -> Error(ExpressionError(1060, sprintf "Duplicate column name '%s'" name))
        | None ->
            index.KeyColumns
            |> traverse (partLength index)
            |> Result.bind (fun lengths ->
                if index.Kind = BTree && List.sum lengths > 3072 then
                    Error(ExpressionError(1071, "Specified key was too long; max key length is 3072 bytes"))
                else
                    Ok()))
    |> Result.map ignore

/// Validate the FULLTEXT parser and its text-column compatibility.
let private checkFullTextColumns (columns: ColumnDef list) (ix: IndexDef) : Result<unit, StorageError> =
    match ix.Kind with
    | kind when kind.IsFullText && (ix.KeyColumns |> List.exists (fun key -> key.Transform.IsSome)) ->
        Error(ExpressionError(3759, "Fulltext functional index is not supported."))
    | FullTextIndex(Some parser) when FullText.tryTokenizer (Some parser) |> Option.isNone ->
        Error(FullTextParserNotDefined parser)
    | kind when not kind.IsFullText -> Ok()
    | _ ->
        let isTextual (t: ColumnType) =
            match t with
            | TChar _
            | TVarchar _
            | TTinyText
            | TText
            | TMediumText
            | TLongText -> true
            | _ -> false

        let indexedColumns =
            ix.Columns
            |> List.choose (fun name ->
                columns
                |> List.tryFind (fun column -> String.Equals(column.Name, name, StringComparison.OrdinalIgnoreCase)))

        match indexedColumns |> List.tryFind (fun column -> not (isTextual column.Type)) with
        | Some bad -> Error(FullTextColumnNotAllowed bad.Name)
        | None ->
            match indexedColumns with
            | []
            | [ _ ] -> Ok()
            | first :: rest ->
                let collationName (column: ColumnDef) =
                    column.Collation |> Option.defaultValue Collation.defaultCollation.Name

                match
                    rest
                    |> List.tryFind (fun column ->
                        not (String.Equals(collationName first, collationName column, StringComparison.OrdinalIgnoreCase)))
                with
                | Some bad -> Error(FullTextColumnNotAllowed bad.Name)
                | None -> Ok()

let private foreignKeyColumnsCompatible (child: ColumnDef) (parent: ColumnDef) =
    let sameTextCollation =
        String.Equals(
            child.Collation |> Option.defaultValue Collation.defaultCollation.Name,
            parent.Collation |> Option.defaultValue Collation.defaultCollation.Name,
            StringComparison.OrdinalIgnoreCase
        )

    let enumSetBytes = function
        | TEnum values -> Some(if values.Length > 255 then 2 else 1)
        | TSet values -> Some((values.Length + 7) / 8)
        | _ -> None

    match child.Type, parent.Type with
    | _ when foreignKeyHasDistinctTemporalStorage child parent -> true
    | TYear, TTinyInt true
    | TTinyInt true, TYear -> true
    | TBool, TBool
    | TBool, TTinyInt false
    | TTinyInt false, TBool -> true
    | TTinyInt left, TTinyInt right
    | TSmallInt left, TSmallInt right
    | TMediumInt left, TMediumInt right
    | TInt left, TInt right
    | TBigInt left, TBigInt right -> left = right
    | TChar _, TChar _
    | TChar _, TVarchar _
    | TVarchar _, TChar _
    | TVarchar _, TVarchar _ -> sameTextCollation
    | TEnum _, TEnum _
    | TEnum _, TSet _
    | TSet _, TEnum _
    | TSet _, TSet _ -> sameTextCollation && enumSetBytes child.Type = enumSetBytes parent.Type
    | TBinary _, TBinary _
    | TBinary _, TVarBinary _
    | TVarBinary _, TBinary _
    | TVarBinary _, TVarBinary _
    | TBit _, TBinary _
    | TBit _, TVarBinary _
    | TBinary _, TBit _
    | TVarBinary _, TBit _
    | TDecimal _, TDecimal _
    | TBit _, TBit _
    | TFloat _, TFloat _
    | TDouble _, TDouble _
    | TDateTime _, TDateTime _
    | TDateTime _, TTimestamp _
    | TTimestamp _, TDateTime _
    | TTimestamp _, TTimestamp _
    | TTime _, TTime _ -> true
    | _ -> child.Type = parent.Type

let private tryFindForeignKeyColumn name (columns: ColumnDef list) =
    columns
    |> List.tryFind (fun column -> String.Equals(column.Name, name, StringComparison.OrdinalIgnoreCase))

let private incompatibleForeignKeyColumns
    (childColumns: ColumnDef list)
    (parentColumns: ColumnDef list)
    (foreignKey: ForeignKeyDef)
    =
    if not (sameLength foreignKey.Columns foreignKey.RefColumns) then None
    else
        List.zip foreignKey.Columns foreignKey.RefColumns
        |> List.tryFind (fun (childName, parentName) ->
            match tryFindForeignKeyColumn childName childColumns, tryFindForeignKeyColumn parentName parentColumns with
            | Some child, Some parent -> not (foreignKeyColumnsCompatible child parent)
            | _ -> false)

let private virtualForeignKeyColumn
    (childColumns: ColumnDef list)
    (parentColumns: ColumnDef list)
    (foreignKey: ForeignKeyDef)
    =
    let findVirtual name columns =
        tryFindForeignKeyColumn name columns
        |> Option.filter (fun column ->
            match column.Generated with
            | Some(_, Virtual) -> true
            | _ -> false)

    List.zip foreignKey.Columns foreignKey.RefColumns
    |> List.tryPick (fun (childName, parentName) ->
        findVirtual childName childColumns
        |> Option.orElseWith (fun () -> findVirtual parentName parentColumns))

let private virtualForeignKeyError (foreignKey: ForeignKeyDef) (column: ColumnDef) =
    ExpressionError(3733, sprintf "Foreign key '%s' uses virtual column '%s' which is not supported." foreignKey.Name column.Name)

let private incompatibleForeignKeyError (foreignKey: ForeignKeyDef) (childName, parentName) =
    ExpressionError(
        3780,
        sprintf
            "Referencing column '%s' and referenced column '%s' in foreign key constraint '%s' are incompatible."
            childName
            parentName
            foreignKey.Name
    )

let private foreignKeySetNullError (childColumns: ColumnDef list) (foreignKey: ForeignKeyDef) =
    let setNull action =
        action |> Option.exists (fun value -> String.Equals(value, "SET NULL", StringComparison.OrdinalIgnoreCase))

    if setNull foreignKey.OnDelete || setNull foreignKey.OnUpdate then
        foreignKey.Columns
        |> List.tryPick (fun name ->
            tryFindForeignKeyColumn name childColumns
            |> Option.filter (fun column -> not column.Nullable)
            |> Option.map (fun column ->
                ExpressionError(
                    1830,
                    sprintf
                        "Column '%s' cannot be NOT NULL: needed in a foreign key constraint '%s' SET NULL"
                        column.Name
                        foreignKey.Name
                )))
    else None

let private validateForeignKeyDefinition
    (store: Store)
    (catalog: Catalog)
    (databaseName: string)
    (db: Database)
    (tableName: string)
    (childColumns: ColumnDef list)
    (childIndexes: IndexDef list)
    (foreignKey: ForeignKeyDef)
    : Result<unit, StorageError> =
    let equal (left: string) (right: string) = String.Equals(left, right, StringComparison.OrdinalIgnoreCase)
    let setNull action = action |> Option.exists (fun value -> equal value "SET NULL")

    let invalidDefinition () =
        Error(
            ExpressionError(
                1239,
                sprintf
                    "Incorrect foreign key definition for '%s': Key reference and table reference don't match"
                    foreignKey.Name
            )
        )

    let generatedChild =
        foreignKey.Columns
        |> List.exists (fun name ->
            tryFindForeignKeyColumn name childColumns
            |> Option.exists (fun column -> column.Generated.IsSome))

    let restrictedGeneratedAction =
        if not generatedChild then None
        elif setNull foreignKey.OnDelete then Some "ON DELETE SET NULL"
        elif setNull foreignKey.OnUpdate then Some "ON UPDATE SET NULL"
        elif foreignKey.OnUpdate |> Option.exists (fun action -> equal action "CASCADE") then Some "ON UPDATE CASCADE"
        else None

    let missingChild = foreignKey.Columns |> List.tryFind (fun name -> tryFindForeignKeyColumn name childColumns |> Option.isNone)

    match missingChild, sameLength foreignKey.Columns foreignKey.RefColumns, restrictedGeneratedAction, foreignKeySetNullError childColumns foreignKey with
    | Some column, _, _, _ -> Error(ExpressionError(1072, sprintf "Key column '%s' doesn't exist in table" column))
    | None, false, _, _ -> invalidDefinition ()
    | None, true, Some action, _ ->
        Error(ExpressionError(3104, sprintf "Cannot define foreign key with %s clause on a generated column." action))
    | None, true, None, Some error -> Error error
    | None, true, None, _ ->
        let parentDatabase = foreignKeyDatabase databaseName foreignKey
        let parent =
            if equal databaseName parentDatabase && equal tableName foreignKey.RefTable then
                Some(childColumns, childIndexes)
            elif equal databaseName parentDatabase then
                Map.tryFind (normalizeTableName foreignKey.RefTable) db
                |> Option.map (fun table -> table.Columns, table.Indexes)
            else
                catalog
                |> tryCatalogDatabase parentDatabase
                |> Option.bind (Map.tryFind (normalizeTableName foreignKey.RefTable))
                |> Option.map (fun table -> table.Columns, table.Indexes)

        match parent with
        | None when not store.ForeignKeyChecks -> Ok()
        | None -> Error(ExpressionError(1824, sprintf "Failed to open the referenced table '%s'" foreignKey.RefTable))
        | Some(parentColumns, parentIndexes) ->
            match foreignKey.RefColumns |> List.tryFind (fun name -> tryFindForeignKeyColumn name parentColumns |> Option.isNone) with
            | Some column ->
                Error(
                    ExpressionError(
                        3734,
                        sprintf
                            "Failed to add the foreign key constraint. Missing column '%s' for constraint '%s' in the referenced table '%s'"
                            column
                            foreignKey.Name
                            foreignKey.RefTable
                    )
                )
            | None when not store.ForeignKeyChecks -> Ok()
            | None ->
                let sameColumns left right =
                    sameLength left right && List.forall2 equal left right

                let primary =
                    parentIndexes
                    |> List.tryFind isPrimaryIndex
                    |> Option.map _.Columns
                    |> Option.defaultWith (fun () ->
                        parentColumns
                        |> List.choose (fun column -> if column.PrimaryKey then Some column.Name else None))

                let uniqueKeys =
                    [ if not primary.IsEmpty then primary
                      yield!
                          parentIndexes
                          |> List.filter (fun index -> index.Unique && not (isPrimaryIndex index))
                          |> List.map _.Columns
                      yield! parentColumns |> List.filter _.Unique |> List.map (fun column -> [ column.Name ]) ]

                match virtualForeignKeyColumn childColumns parentColumns foreignKey with
                | Some column -> Error(virtualForeignKeyError foreignKey column)
                | None ->
                    match incompatibleForeignKeyColumns childColumns parentColumns foreignKey with
                    | Some pair -> Error(incompatibleForeignKeyError foreignKey pair)
                    | None when uniqueKeys |> List.exists (fun columns -> sameColumns columns foreignKey.RefColumns) -> Ok()
                    | None ->
                        Error(
                            ExpressionError(
                                6125,
                                sprintf
                                    "Failed to add the foreign key constraint. Missing unique key for constraint '%s' in the referenced table '%s'"
                                    foreignKey.Name
                                    foreignKey.RefTable
                            )
                        )

let private normalizePrimaryKeyNullability (columns: ColumnDef list) =
    columns
    |> List.map (fun column ->
        if column.PrimaryKey then
            { column with Nullable = false }
        else
            column)

let private normalizeUtf8mb3Text (text: string) =
    let normalized = Charset.transcodeText "utf8mb3" text

    if normalized <> text then
        let preview = escapedUtf8Suffix text normalized
        Diagnostics.warning 1300 (sprintf "Cannot convert string '%s' from utf8mb4 to utf8mb3" preview)

    normalized

let private normalizeBoundedUtf8mb3Text maxRunes (text: string) =
    if text.EnumerateRunes() |> Seq.truncate (maxRunes + 1) |> Seq.length > maxRunes then
        text
    else
        normalizeUtf8mb3Text text

let private validateTableComment (tableName: string) (comment: string) =
    if comment.EnumerateRunes() |> Seq.length > 2048 then
        Error(ExpressionError(1628, sprintf "Comment for table '%s' is too long (max = 2048)" tableName))
    else
        Ok comment

let private validatePartitionDefinitions (definitions: HashPartitionDefinition list) =
    let rec check seen = function
        | [] -> Ok definitions
        | (definition: HashPartitionDefinition) :: rest ->
            let key = definition.Name.ToLowerInvariant()
            if Set.contains key seen then
                Error(ExpressionError(1517, sprintf "Duplicate partition name %s" definition.Name))
            elif definition.Comment.EnumerateRunes() |> Seq.length > 1024 then
                Error(ExpressionError(1793, sprintf "Comment for table partition '%s' is too long (max = 1024)" definition.Name))
            else
                check (Set.add key seen) rest
    check Set.empty definitions

let private canonicalPartitionEngine (engine: string) =
    match engine.ToLowerInvariant() with
    | "heap" -> "memory"
    | "merge" -> "mrg_myisam"
    | name -> name

let validateHashPartitionDefinitions (tableEngine: string option) definitions =
    validatePartitionDefinitions definitions
    |> Result.bind (fun definitions ->
        let requested = definitions |> List.map (fun definition -> definition.RequestedEngines |> List.tryLast |> Option.map canonicalPartitionEngine)
        let tableEngine = tableEngine |> Option.map canonicalPartitionEngine
        let mixed =
            match tableEngine with
            | Some engine -> requested |> List.exists (Option.exists ((<>) engine))
            | None -> (Set.ofList requested).Count > 1
        let engine = tableEngine |> Option.orElseWith (fun () -> requested |> List.tryPick id) |> Option.defaultValue "innodb"
        if mixed then
            Error(ExpressionError(1497, "The mix of handlers in the partitions is not allowed in this version of MySQL"))
        elif engine = "csv" || engine = "mrg_myisam" || engine = "performance_schema" then
            Error(ExpressionError(1572, "Engine cannot be used in partitioned tables"))
        elif engine <> "innodb" then
            Error(ExpressionError(1178, "The storage engine for the table doesn't support native partitioning"))
        else
            Ok(definitions |> List.map (fun definition -> { definition with RequestedEngines = [] })))
    |> Result.bind (fun definitions ->
        definitions
        |> traverse (fun definition ->
            match definition.Tablespace with
            | None | Some "innodb_file_per_table" -> Ok definition
            | Some "innodb_system" | Some "innodb_temporary" ->
                Error(ExpressionError(1478, "InnoDB : A partitioned table is not allowed in a shared tablespace."))
            | Some name -> Error(ExpressionError(3510, sprintf "Tablespace %s doesn't exist." name))))

let prepareHashPartitioning tableEngine partitioning =
    match partitioning with
    | None -> Ok None
    | Some partitioning ->
        partitioning.Definitions |> Option.defaultValue []
        |> validateHashPartitionDefinitions tableEngine
        |> Result.map (fun definitions -> Some { partitioning with Definitions = partitioning.Definitions |> Option.map (fun _ -> definitions) })

let private tryDuplicateName existing names =
    let rec check seen = function
        | [] -> None
        | (name: string) :: rest ->
            let key = name.ToLowerInvariant()
            if Set.contains key seen then Some name
            else check (Set.add key seen) rest
    check (existing |> Seq.map (fun (name: string) -> name.ToLowerInvariant()) |> Set.ofSeq) names

let private validateIndexNames (indexes: IndexDef list) =
    match tryDuplicateName [] (indexes |> List.map _.Name) with
    | Some name -> Error(ExpressionError(1061, sprintf "Duplicate key name '%s'" name))
    | None -> Ok()

let private validateForeignKeyNames (database: Database) (foreignKeys: ForeignKeyDef list) =
    let existing = database |> Map.values |> Seq.collect (fun table -> table.ForeignKeys |> Seq.map _.Name)
    match tryDuplicateName existing (foreignKeys |> List.map _.Name) with
    | Some name -> Error(ExpressionError(1826, sprintf "Duplicate foreign key constraint name '%s'" name))
    | None -> Ok()

let private renamedForeignKeyName oldTableName newTableName (foreignKey: ForeignKeyDef) =
    let prefix = oldTableName + "_ibfk_"

    if foreignKey.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) then
        newTableName + foreignKey.Name.Substring(oldTableName.Length)
    else
        foreignKey.Name

let internal resolveTableCharacterDefaults (store: Store) dbName tableCharset tableCollation columns =
    let tableCharset, tableCollation =
        match tableCharset, tableCollation with
        | None, None ->
            let collation = databaseCollation store.Catalog dbName
            if collation.Name = Collation.defaultCollation.Name then None, None
            else Some(Collation.charsetOfCollation collation.Name), Some collation.Name
        | specified -> specified

    let withCharacterDefaults (column: ColumnDef) =
        match column.Type, column.Collation with
        | (TChar _ | TVarchar _ | TTinyText | TText | TMediumText | TLongText | TEnum _ | TSet _), None ->
            let collation =
                column.Charset |> Option.map Collation.defaultNameForCharset
                |> Option.orElse tableCollation
                |> Option.orElseWith (fun () -> tableCharset |> Option.map Collation.defaultNameForCharset)
                |> Option.defaultValue Collation.defaultCollation.Name
            { column with Collation = Some collation; Charset = column.Charset |> Option.orElse tableCharset }
        | _ -> column

    tableCharset, tableCollation, List.map withCharacterDefaults columns

let createTableSeeded
    (store: Store)
    (dbName: string)
    (tableName: string)
    (columns: ColumnDef list)
    (indexes: IndexDef list)
    (foreignKeys: ForeignKeyDef list)
    (tableCharset: string option)
    (tableCollation: string option)
    (autoIncrementSeed: int64 option)
    (tableComment: string option)
    (partitioning: HashPartitioning option)
    : Result<unit, StorageError> =
    ensureDatabase store dbName
    let columns =
        columns
        |> List.map (fun column -> { column with Comment = normalizeBoundedUtf8mb3Text 1024 column.Comment })
        |> normalizePrimaryKeyNullability
    let indexes = normalizeGeometryIndexes columns indexes

    let tableComment = tableComment |> Option.map (normalizeBoundedUtf8mb3Text 2048)

    let createEvent (createTime, columns) =
        let statement =
            CreateTable
                { Name = tableName
                  Columns = columns
                  Indexes = indexes
                  ForeignKeys = foreignKeys
                  Checks = []
                  IfNotExists = false
                  RequestedEngine = None
                  Charset = tableCharset
                  Collation = tableCollation
                  AutoIncrementSeed = autoIncrementSeed
                  Comment = tableComment
                  DataDirectory = None
                  IndexDirectory = None
                  Partitioning = partitioning
                  Deprecations = [] }

        [ SchemaChangedAt(dbName, statement, createTime) ]

    let partitioningCheck =
        match partitioning with
        | Some value when value.Count = 0u -> Error(ExpressionError(1504, "Number of partitions = 0 is not an allowed value"))
        | Some value when value.Count > 8192u -> Error(ExpressionError(1499, "Too many partitions (including subpartitions) were defined"))
        | Some value when value.Definitions |> Option.exists (fun definitions -> uint32 definitions.Length <> value.Count) ->
            Error(ExpressionError(1064, "Wrong number of partitions defined, mismatch with previous setting"))
        | Some { Expression = Col name }
        | Some { Expression = QualifiedCol(_, name) } ->
            resolveColumn columns name
            |> Result.bind (fun index ->
                match columns.[index].Type with
                | TBool
                | TTinyInt _
                | TSmallInt _
                | TMediumInt _
                | TInt _
                | TBigInt _
                | TBit _
                | TYear -> Ok()
                | _ -> Error(ExpressionError(1659, sprintf "Field '%s' is of a not allowed type for this type of partitioning" name)))
        | _ -> Ok()

    let result =
        match partitioningCheck |> Result.bind (fun () ->
            partitioning
            |> Option.bind _.Definitions
            |> Option.map (validatePartitionDefinitions >> Result.map ignore)
            |> Option.defaultValue (Ok())) with
        | Error error -> Error error
        | Ok() ->
            tableComment
            |> Option.defaultValue ""
            |> validateTableComment tableName
            |> Result.bind (fun tableComment ->
                columns
                |> traverse (normalizeDefault (temporalCoercionMode store))
                |> Result.bind (fun columns ->
                let createInCatalog catalog db =
                    let key = normalizeTableName tableName

                    match columns |> traverse validateColumnType with
                    | Error error -> Error error
                    | Ok _ ->
                        match checkVectorKeyColumns columns indexes, checkGeometryKeyColumns columns indexes, checkIndexLengths columns indexes with
                        | Error error, _, _
                        | _, Error error, _
                        | _, _, Error error -> Error error
                        | Ok(), Ok(), Ok() ->
                            if Map.containsKey key db then
                                Error(TableExists tableName)
                            else
                                match
                                    validateIndexNames indexes
                                    |> Result.bind (fun () -> foreignKeys |> traverse (validateForeignKeyDefinition store catalog dbName db tableName columns indexes))
                                    |> Result.bind (fun _ -> validateForeignKeyNames db foreignKeys)
                                with
                                | Error error -> Error error
                                | Ok _ ->
                                    match indexes |> List.tryPick (fun index -> match checkFullTextColumns columns index with Error error -> Some error | Ok() -> None) with
                                    | Some error -> Error error
                                    | None ->
                                        let createTime = DateTime.Now

                                        let table =
                                            { OriginalName = tableName
                                              SchemaRevision = nextSchemaRevision ()
                                              ReadLayoutRevision = newReadLayoutRevision ()
                                              ReadIndexRevisions = newReadIndexRevisions indexes
                                              UnavailableReadIndexes = Set.empty
                                              Columns = columns
                                              RowsArray = RowStore.empty
                                              NextAutoId = autoIncrementSeed |> Option.defaultValue 1L
                                              Indexes = indexes
                                              ForeignKeys = foreignKeys
                                              TableCharset = tableCharset
                                              TableCollation = tableCollation
                                              TableComment = tableComment
                                              Partitioning = partitioning
                                              CreateTime = createTime
                                              Statistics = None
                                              UniqueIndex = Map.empty
                                              SecondaryIndex = Map.empty
                                              SecondaryOrder = Map.empty
                                              FullTextIndexes = Map.empty
                                              SpatialIndexes = Map.empty }

                                        let database = Map.add key (reindexTableWithFullTextSettings store.NgramTokenSize store.FullTextWordLengths (fullTextStopwordSettings store) table) db
                                        invalidateAutoIncrementCounter store dbName tableName
                                        Ok(setCatalogDatabase dbName database catalog, (createTime, columns))

                withReferentialCatalogPublishing
                    store
                    dbName
                    ExclusiveAccess
                    createEvent
                    createInCatalog))

    result |> Result.map ignore


let createTable
    (store: Store)
    (dbName: string)
    (tableName: string)
    (columns: ColumnDef list)
    (indexes: IndexDef list)
    (foreignKeys: ForeignKeyDef list)
    (tableCharset: string option)
    (tableCollation: string option)
    : Result<unit, StorageError> =
    createTableSeeded store dbName tableName columns indexes foreignKeys tableCharset tableCollation None None None

/// The docs promise the `fsdb` overlay is read-only, so the engine has to
/// keep that promise too: without this, a write to a registered name lands
/// in the shadowed real table while reads keep answering from the overlay —
/// silent loss of read-your-writes. Every mutation entry point below calls
/// this before resolving its target (the `SystemSchemaAccess` discipline);
/// creating/registering a shadowed real table stays allowed — only writes
/// addressed to the registered name are refused.
let private virtualWriteGuard (store: Store) (dbName: string) (tableName: string) : Result<unit, StorageError> =
    if
        String.Equals(dbName, defaultDatabase, StringComparison.OrdinalIgnoreCase)
        && Map.containsKey (normalizeTableName tableName) store.VirtualTables
    then
        Error(VirtualTableReadOnly tableName)
    else
        Ok()

let dropTables
    (store: Store)
    (ifExists: bool)
    (targets: (string * string) list)
    : Result<(string * string) list, StorageError> =
    match targets with
    | [] -> Ok []
    | (firstDatabase, _) :: _ ->
        let events dropped =
            dropped
            |> List.groupBy fst
            |> List.map (fun (database, entries) ->
                SchemaChanged(database, DropTable(entries |> List.map snd, false)))

        withReferentialCatalogPublishing
            store
            firstDatabase
            ExclusiveAccess
            events
            (fun catalog _ ->
                let distinctTargets =
                    targets
                    |> List.distinctBy (fun (database, table) -> tableAddress database table)

                distinctTargets
                |> traverse (fun (database, table) ->
                    virtualWriteGuard store database table
                    |> Result.bind (fun () ->
                        let address = tableAddress database table

                        match tryCatalogTable address catalog with
                        | Some _ -> Ok(database, table, address)
                        | None when ifExists -> Ok(database, table, address)
                        | None -> Error(NoSuchTable(database, table))))
                |> Result.bind (fun resolved ->
                    let existing =
                        resolved
                        |> List.filter (fun (_, _, address) -> tryCatalogTable address catalog |> Option.isSome)

                    let droppedAddresses = existing |> List.map (fun (_, _, address) -> address) |> Set.ofList

                    let incomingReference =
                        existing
                        |> List.tryPick (fun (_, table, address) ->
                            referencingForeignKeys catalog address
                            |> List.tryFind (fun (childAddress, _) -> not (Set.contains childAddress droppedAddresses))
                            |> Option.map (fun (childAddress, foreignKey) -> table, childAddress, foreignKey))

                    match incomingReference with
                    | Some(table, childAddress, foreignKey) when store.ForeignKeyChecks ->
                        Error(
                            ExpressionError(
                                3730,
                                sprintf
                                    "Cannot drop table '%s' referenced by a foreign key constraint '%s' on table '%s'."
                                    table
                                    foreignKey.Name
                                    childAddress.Table
                            )
                        )
                    | _ ->
                        let updatedCatalog =
                            existing
                            |> List.fold (fun state (_, _, address) ->
                                match tryCatalogDatabase address.Database state with
                                | Some database -> state |> setCatalogDatabase address.Database (Map.remove address.Table database)
                                | None -> state) catalog

                        let dropped = existing |> List.map (fun (database, table, _) -> database, table)
                        dropped
                        |> List.iter (fun (database, table) -> invalidateAutoIncrementCounter store database table)

                        Ok(updatedCatalog, dropped)))

let dropTable (store: Store) (dbName: string) (tableName: string) : Result<unit, StorageError> =
    dropTables store false [ dbName, tableName ] |> Result.map ignore

let truncate (store: Store) (dbName: string) (tableName: string) : Result<unit, StorageError> =
    // MySQL implements TRUNCATE as drop-and-recreate, so CREATE_TIME resets.
    withReferentialCatalogPublishing
        store
        dbName
        ExclusiveAccess
        (fun createTime -> [ SchemaChangedAt(dbName, Truncate tableName, createTime) ])
        (fun catalog db ->
            let address = tableAddress dbName tableName

            virtualWriteGuard store dbName tableName
            |> Result.bind (fun () -> tryGetTable dbName db tableName)
            |> Result.bind (fun table ->
                match referencingForeignKeys catalog address |> List.tryFind (fst >> (<>) address) with
                | Some(childAddress, foreignKey) when store.ForeignKeyChecks ->
                    Error(
                        ExpressionError(
                            1701,
                            sprintf
                                "Cannot truncate a table referenced in a foreign key constraint (`%s`.`%s`, CONSTRAINT `%s`)"
                                childAddress.Database
                                childAddress.Table
                                foreignKey.Name
                        )
                    )
                | _ ->
                    let createTime = DateTime.Now
                    let emptied =
                        { table with
                            SchemaRevision = nextSchemaRevision ()
                            ReadLayoutRevision = newReadLayoutRevision ()
                            RowsArray = RowStore.empty
                            NextAutoId = 1L
                            CreateTime = createTime }
                    let table = reindexTableWithFullTextSettings store.NgramTokenSize store.FullTextWordLengths (fullTextStopwordSettings store) emptied
                    let database = Map.add address.Table table db
                    invalidateAutoIncrementCounter store dbName tableName
                    Ok(setCatalogDatabase address.Database database catalog, createTime)))
    |> Result.map ignore

/// Removes column index `idx` from every row — used by `DropColumn`, since
/// `Value[]` has no built-in "remove at" the way a `ResizeArray` would.
let private removeColumnAt (idx: int) (row: Value[]) : Value[] =
    row |> Array.indexed |> Array.filter (fun (i, _) -> i <> idx) |> Array.map snd

/// A `NOT NULL` column's implicit type default when `ADD COLUMN` gives it no
/// explicit `DEFAULT` — MySQL back-fills existing rows with this rather than
/// rejecting the statement (oracle-verified on 8.4: `ALTER TABLE t ADD
/// COLUMN c INT NOT NULL` on a non-empty table succeeds, filling `0`).
/// Expressed as a seed fed through `coerceValue` rather than a literal
/// `Value` per case, so DECIMAL's declared scale, ENUM's declared casing
/// (`1` coerces to the first member), and TIME's fsp padding all come out
/// already correct instead of being re-derived here.
let private implicitZeroSeed (col: ColumnDef) : Result<Value, StorageError> =
    match col.Type with
    | TChar _
    | TVarchar _
    | TTinyText
    | TText
    | TMediumText
    | TLongText
    | TSet _
    | TJson -> Ok(VString "")
    | TBinary _
    | TVarBinary _
    | TTinyBlob
    | TBlob
    | TMediumBlob
    | TLongBlob -> Ok(VBytes [||])
    // The all-zeros vector at the column's declared dimension — the only
    // value `coerceValue`'s exact-length check would accept as a seed.
    | TVector dim -> Ok(VBytes(Array.zeroCreate (dim * 4)))
    | TGeometry _ -> Error(ExpressionError(1364, sprintf "Field '%s' doesn't have a default value" col.Name))
    | TEnum _ -> Ok(VInt 1L)
    | TTime _ -> Ok(VTime(timeValueOrClamp 0L))
    | TDate ->
        tryZeroDate 0 0 0
        |> Option.map (VZeroDate >> Ok)
        |> Option.defaultWith (fun () -> Error(ZeroTemporalForColumn("date", "0000-00-00", col.Name)))
    | TDateTime _
    | TTimestamp _ ->
        tryZeroDate 0 0 0
        |> Option.bind (fun date -> tryZeroDateTime date 0 0 0 0)
        |> Option.map (VZeroDateTime >> Ok)
        |> Option.defaultWith (fun () -> Error(ZeroTemporalForColumn("datetime", "0000-00-00 00:00:00", col.Name)))
    | _ -> Ok(VInt 0L)

let private substituteIgnoredUpdateNull mode (column: ColumnDef) =
    let message = sprintf "Column '%s' cannot be null" column.Name
    match column.Type with
    | TGeometry _ -> Error(ExpressionError(3673, message))
    | TJson ->
        Diagnostics.warning 1048 message
        Ok(VJson "null")
    | _ ->
        Diagnostics.warning 1048 message
        implicitZeroSeed column
        |> Result.bind (fun seed -> Diagnostics.suppress (fun () -> coerceStoredValueWithMode mode column seed))

let internal coerceIgnoredUpdateAssignment mode deferNull (column: ColumnDef) value =
    let mode = { mode with Strict = false }
    if value <> VNull then coerceStoredValueWithMode mode column value
    elif not deferNull && (not column.Nullable || column.PrimaryKey) then substituteIgnoredUpdateNull mode column
    else Ok value

let internal finalizeIgnoredUpdateRow mode columns assignedColumns before candidate =
    let mode = { mode with Strict = false }
    let coerce (column: ColumnDef) value =
        match value, column.Type with
        | VNull, _ when not column.Nullable || column.PrimaryKey ->
            substituteIgnoredUpdateNull mode column
        // These values already went through assignment coercion.
        | VString "", TEnum _
        | VZeroDate _, TDate
        | VZeroDateTime _, (TDateTime _ | TTimestamp _) -> Ok value
        | _ -> coerceAndCheck mode column value

    match assignedColumns with
    | Some assigned -> coerceUpdatedRow coerce columns assigned before candidate
    | None ->
        List.zip columns (Array.toList candidate)
        |> traverse (fun (column, value) -> coerce column value)
        |> Result.map Array.ofList

/// The value an added column gets filled in with for every row that already
/// exists — its `DEFAULT` if it has one, `NULL` for a nullable column with
/// none, and otherwise (`NOT NULL`, no `DEFAULT`) the type's own implicit
/// zero value, coerced/rescaled the same way a written value would be (see
/// `implicitZeroSeed`).
let private addedColumnFill (mode: TemporalCoercionMode) (col: ColumnDef) : Result<Value, StorageError> =
    match col.Default with
    | Some _ -> coerceStoredValueWithMode mode col (evalDefaultWithMode mode col)
    | None ->
        if col.Nullable then
            Ok VNull
        else
            implicitZeroSeed col |> Result.bind (coerceStoredValueWithMode mode col)

/// Inserts at a clamped list index; an index at or beyond the end appends.
let private insertAt (idx: int) (x: 'a) (xs: 'a list) : 'a list =
    let before, after = xs |> List.splitAt (min idx (List.length xs))
    before @ [ x ] @ after

let private renameForeignKeyColumn oldName newName name =
    if String.Equals(name, oldName, StringComparison.OrdinalIgnoreCase) then newName else name

let private renameChildForeignKeyColumns oldName newName (foreignKeys: ForeignKeyDef list) =
    foreignKeys |> List.map (fun foreignKey ->
        { foreignKey with Columns = foreignKey.Columns |> List.map (renameForeignKeyColumn oldName newName) })

let private renameIndexColumn oldName newName (indexes: IndexDef list) =
    let rename (column: IndexColumn) =
        if String.Equals(column.Name, oldName, StringComparison.OrdinalIgnoreCase) then
            { column with Name = newName }
        else
            column

    indexes
    |> List.map (fun index ->
        { index with
            KeyColumns = index.KeyColumns |> List.map rename })

let private removeIndexColumn columnName (indexes: IndexDef list) =
    indexes
    |> List.choose (fun index ->
        let columns =
            index.KeyColumns
            |> List.filter (fun (column: IndexColumn) -> not (String.Equals(column.Name, columnName, StringComparison.OrdinalIgnoreCase)))

        if columns.IsEmpty then None else Some { index with KeyColumns = columns })

/// Resolves a column position against a list that excludes the moved column.
/// The fallback distinguishes ADD's append from MODIFY/CHANGE's retained position.
let private resolvePosition (columnsExcludingSelf: ColumnDef list) (fallback: int) (position: ColumnPosition) : Result<int, StorageError> =
    match position with
    | PositionDefault -> Ok fallback
    | PositionFirst -> Ok 0
    | PositionAfter col -> resolveColumn columnsExcludingSelf col |> Result.map (fun idx -> idx + 1)

let private formatDuplicateKeyValue indices (row: Value[]) =
    indices
    |> List.map (fun index -> row.[index] |> toText |> Option.defaultValue "NULL")
    |> String.concat "-"

let private formatDuplicateUniqueValue columns group (row: Value[]) =
    indexValues columns group row
    |> List.map (fun value -> value |> toText |> Option.defaultValue "NULL")
    |> String.concat "-"

// A replacement may retain its own key; only another row can conflict.
let private validateUpdatedUniqueKeysWith resolveConflict (table: Table) groups index rowId candidate =
    groups
    |> List.tryPick (fun group ->
        encodeUniqueKey table.Columns group candidate
        |> Option.bind (fun key ->
            match Map.tryFind key (Map.find group.Name index) with
            | Some otherRowId when otherRowId <> rowId && resolveConflict group key otherRowId ->
                Some(DuplicateKey(table.OriginalName, group.Name, formatDuplicateUniqueValue table.Columns group candidate))
            | _ -> None))
    |> function
        | Some error -> Error error
        | None -> Ok candidate

let private validateUpdatedUniqueKeys table groups index rowId candidate =
    validateUpdatedUniqueKeysWith (fun _ _ _ -> true) table groups index rowId candidate

let private tryDuplicateConstraintValue (columns: ColumnDef list) (indices: int list) (rows: Value[] seq) =
    let rec loop seen remaining =
        match remaining with
        | [] -> None
        | row :: rest ->
            match encodeConstraintKey columns indices row with
            | Some key when Set.contains key seen -> formatDuplicateKeyValue indices row |> Some
            | Some key -> loop (Set.add key seen) rest
            | None -> loop seen rest

    rows |> List.ofSeq |> loop Set.empty

let private tryDuplicateUniqueValue (columns: ColumnDef list) (group: IndexKeyGroup) (rows: Value[] seq) =
    let rec loop seen remaining =
        match remaining with
        | [] -> None
        | row :: rest ->
            match encodeUniqueKey columns group row with
            | Some key when Set.contains key seen -> formatDuplicateUniqueValue columns group row |> Some
            | Some key -> loop (Set.add key seen) rest
            | None -> loop seen rest

    rows |> List.ofSeq |> loop Set.empty

let private coerceAlterValue (mode: TemporalCoercionMode) (newDef: ColumnDef) (value: Value) =
    let row = Diagnostics.currentRowNumber ()
    let truncated column = ExpressionError(1265, sprintf "Data truncated for column '%s' at row %d" column row)

    let converted =
        if value = VNull && (not newDef.Nullable || newDef.PrimaryKey) then
            if mode.Strict then Error(truncated newDef.Name)
            else
                Diagnostics.warning 1265 (sprintf "Data truncated for column '%s' at row %d" newDef.Name row)
                implicitZeroSeed newDef |> Result.bind (coerceStoredValueWithMode mode newDef)
        else coerceStoredValueWithMode mode newDef value

    converted
    |> Result.mapError (fun error ->
        match newDef.Type, error with
        // ALTER reports 1265 for variable-width binary and character truncation.
        | (TChar _ | TVarchar _ | TVarBinary _), DataTooLongForColumn(column, _)
        | _, DataTruncatedForColumn column -> truncated column
        | (TTinyInt _ | TBool | TSmallInt _ | TMediumInt _ | TInt _ | TBigInt _), InvalidValueForColumn(column, value) ->
            ExpressionError(1366, sprintf "Incorrect integer value: '%s' for column '%s' at row %d" value column row)
        | _, error -> error)

let private mapAlterRows (table: Table) transform =
    let builder = table.RowsArray.ToBuilder()

    table.RowsArray.Indexed
    |> Seq.mapi (fun ordinal entry -> ordinal + 1, entry)
    |> List.ofSeq
    |> traverse (fun (ordinal, (rowId, row)) ->
        Diagnostics.withRowNumber ordinal (fun () -> transform row)
        |> Result.map (fun updated -> builder.[rowId] <- updated))
    |> Result.map (fun _ -> builder.DrainToImmutable())

let private alterUniqueRowValidator (table: Table) =
    let uniqueKeys =
        uniqueKeyGroups table
        |> List.map (fun group -> group, System.Collections.Generic.HashSet<string>(StringComparer.Ordinal))

    fun row ->
        uniqueKeys
        |> List.tryPick (fun (group, seen) ->
            match encodeUniqueKey table.Columns group row with
            | Some key when not (seen.Add key) ->
                Some(DuplicateKey(table.OriginalName, group.Name, formatDuplicateUniqueValue table.Columns group row))
            | _ -> None)
        |> function
            | Some error -> Error error
            | None -> Ok row

/// Applies one `Ast.AlterAction` to `table`, returning its replacement and,
/// for `RenameTo`, the new key it should be re-filed under in the database
/// map (`None` means "same key").
let private applyAlterAction (mode: TemporalCoercionMode) (table: Table) (action: AlterAction) : Result<Table * string option, StorageError> =
    let action =
        match action with
        | AddColumn(column, position) -> AddColumn({ column with Comment = normalizeBoundedUtf8mb3Text 1024 column.Comment }, position)
        | ModifyColumn(column, position) -> ModifyColumn({ column with Comment = normalizeBoundedUtf8mb3Text 1024 column.Comment }, position)
        | ChangeColumn(name, column, position) -> ChangeColumn(name, { column with Comment = normalizeBoundedUtf8mb3Text 1024 column.Comment }, position)
        | SetTableComment comment -> SetTableComment(normalizeBoundedUtf8mb3Text 2048 comment)
        | AddIndex index -> AddIndex(normalizeGeometryIndex table.Columns index)
        | action -> action

    // Reject a too-big fsp on any column this action introduces (1426),
    // before it can reach the table — the DDL-time counterpart to
    // `createTable`'s own `validateColumnType` pass.
    let fspCheck =
        match action with
        | AddColumn(col, _) ->
            validateColumnType col
            |> Result.bind (fun () -> checkVectorKeyColumns [ col ] [])
            |> Result.bind (fun () -> checkGeometryKeyColumns [ col ] [])
        // Existing indexes reference the column by its pre-ALTER name, so a
        // type change into an already-indexed column must be checked under
        // the old name — otherwise MODIFY/CHANGE is a back door into a
        // `KEY` over VECTOR that CREATE would have refused.
        | ModifyColumn(col, _)
        | ChangeColumn(_, col, _) ->
            let oldName =
                match action with
                | ChangeColumn(oldName, _, _) -> oldName
                | _ -> col.Name

            validateColumnType col
            |> Result.bind (fun () -> resolveColumn table.Columns oldName)
            |> Result.bind (fun oldIndex ->
                let oldColumn = table.Columns.[oldIndex]
                let effectiveColumn =
                    { col with
                        Name = oldName
                        PrimaryKey = oldColumn.PrimaryKey || col.PrimaryKey
                        Unique = oldColumn.Unique || col.Unique }

                checkVectorKeyColumns [ effectiveColumn ] table.Indexes
                |> Result.bind (fun () -> checkGeometryKeyColumns [ effectiveColumn ] table.Indexes))
        // The key-introducing actions must refuse a VECTOR column the same
        // way CREATE TABLE does — otherwise ALTER is a back door into the
        // very keys `checkVectorKeyColumns` exists to forbid.
        | AddIndex ix ->
            checkVectorKeyColumns table.Columns [ ix ]
            |> Result.bind (fun () -> checkGeometryKeyColumns table.Columns [ ix ])
        | AddPrimaryKey cols ->
            if table.Columns |> List.exists _.PrimaryKey then
                Ok() // The action reports MySQL's multiple-primary-key error first.
            else
                match duplicatePlainIndexPart cols with
                | Some name -> Error(ExpressionError(1060, sprintf "Duplicate column name '%s'" name))
                | None ->
                    let names = cols |> List.map _.Name |> Set.ofList
                    let columns = table.Columns |> List.map (fun column -> if Set.contains column.Name names then { column with PrimaryKey = true } else column)

                    checkVectorKeyColumns columns []
                    |> Result.bind (fun () -> checkGeometryKeyColumns columns [])
        | DropPrimaryKey -> Ok()
        | _ -> Ok()

    let defaultCheck =
        match action with
        | AddColumn(col, _)
        | ModifyColumn(col, _)
        | ChangeColumn(_, col, _) -> normalizeDefault mode col |> Result.map ignore
        | SetDefault(column, value) ->
            resolveColumn table.Columns column
            |> Result.bind (fun index -> normalizeDefault mode { table.Columns.[index] with Default = value } |> Result.map ignore)
        | _ -> Ok()

    match fspCheck, defaultCheck with
    | Error error, _
    | _, Error error -> Error error
    | Ok(), Ok() ->

    match action with
    | AddColumn(column, _) when resolveColumn table.Columns column.Name |> Result.isOk ->
        Error(ExpressionError(1060, sprintf "Duplicate column name '%s'" column.Name))
    | AddColumn(col, position) ->
        // Only actually needed to fill a row when there's at least one —
        // MySQL never evaluates (and so never errors on) a `NOT NULL`
        // column's implicit zero value against an empty table.
        let fill = if table.RowsArray.IsEmpty then Ok VNull else addedColumnFill mode col

        // The table's declared defaults attach to the new string column the
        // same way `CREATE TABLE` bakes them — MySQL-verified: `ALTER TABLE
        // t ADD COLUMN name VARCHAR(10)` on a table declared
        // `COLLATE=utf8mb4_unicode_ci` reports that collation on the new
        // column, while a column-level COLLATE still wins; a plain table
        // lands on the server default.
        let colWithDefaults =
            match col.Type with
            | TChar _
            | TVarchar _
            | TTinyText
            | TText
            | TMediumText
            | TLongText
            | TEnum _
            | TSet _ ->
                { col with
                    Collation =
                        col.Collation
                        |> Option.orElse table.TableCollation
                        |> Option.orElse (Some Collation.defaultCollation.Name)
                    Charset = col.Charset |> Option.orElse table.TableCharset }
            | _ -> col

        fill
        |> Result.bind (fun fill ->
            resolvePosition table.Columns (List.length table.Columns) position
            |> Result.map (fun idx ->
                { table with
                    Columns = table.Columns |> insertAt idx colWithDefaults
                    RowsArray = table.RowsArray |> RowStore.map (fun row -> row |> Array.toList |> insertAt idx fill |> Array.ofList) },
                None))
    | DropColumn name ->
        resolveColumn table.Columns name
        |> Result.map (fun idx ->
            { table with
                Columns = table.Columns |> List.indexed |> List.filter (fun (i, _) -> i <> idx) |> List.map snd
                RowsArray = table.RowsArray |> RowStore.map (removeColumnAt idx)
                Indexes = removeIndexColumn name table.Indexes },
            None)
    | ModifyColumn(newDef, position)
    | ChangeColumn(_, newDef, position) ->
        let oldName =
            match action with
            | ChangeColumn(oldName, _, _) -> oldName
            | _ -> newDef.Name

        resolveColumn table.Columns oldName
        |> Result.bind (fun oldIdx ->
            let oldDef = table.Columns.[oldIdx]

            let newDef =
                { newDef with
                    PrimaryKey = oldDef.PrimaryKey || newDef.PrimaryKey
                    Unique = oldDef.Unique || newDef.Unique }

            let columnsExcludingSelf = table.Columns |> List.indexed |> List.filter (fun (i, _) -> i <> oldIdx) |> List.map snd

            resolvePosition columnsExcludingSelf oldIdx position
            |> Result.bind (fun newIdx ->
                let candidate =
                    { table with
                        Columns = columnsExcludingSelf |> insertAt newIdx newDef
                        Indexes = renameIndexColumn oldName newDef.Name table.Indexes
                        ForeignKeys = renameChildForeignKeyColumns oldName newDef.Name table.ForeignKeys }

                let checkUnique = alterUniqueRowValidator candidate

                // Stop at the first conflicting row so later conversions emit no conditions.
                mapAlterRows table (fun row ->
                    coerceAlterValue mode newDef row.[oldIdx]
                    |> Result.map (fun value -> row |> removeColumnAt oldIdx |> Array.toList |> insertAt newIdx value |> Array.ofList)
                    |> Result.bind checkUnique)
                |> Result.map (fun rows -> { candidate with RowsArray = rows }, None)))
    | RenameTo newName ->
        let foreignKeys =
            table.ForeignKeys
            |> List.map (fun foreignKey -> foreignKey.WithName(renamedForeignKeyName table.OriginalName newName foreignKey))
        Ok({ table with OriginalName = newName; ForeignKeys = foreignKeys }, Some(normalizeTableName newName))
    | RenameColumnTo(oldName, newName) ->
        resolveColumn table.Columns oldName
        |> Result.map (fun idx ->
            { table with
                Columns = table.Columns |> List.mapi (fun i c -> if i = idx then { c with Name = newName } else c)
                Indexes = renameIndexColumn oldName newName table.Indexes
                ForeignKeys = renameChildForeignKeyColumns oldName newName table.ForeignKeys },
            None)
    | AddIndex ix when ix.Unique ->
        // `CREATE UNIQUE INDEX`/`ALTER TABLE ... ADD UNIQUE` over rows that
        // already collide must fail with the same 1062 a plain INSERT would
        // give — otherwise `reindexTable` (Map.ofList, last-wins) silently
        // drops every row but one from the new UniqueIndex, and both the
        // fast path and the constraint itself go missing from then on.
        checkFullTextColumns table.Columns ix
        |> Result.bind (fun () -> checkIndexLengths table.Columns [ ix ])
        |> Result.bind (fun () -> ix.Columns |> traverse (resolveColumn table.Columns))
        |> Result.bind (fun idxs ->
            let group =
                { Name = ix.Name
                  Indices = idxs
                  PrefixLengths = ix.KeyColumns |> List.map _.PrefixLength
                  Transforms = ix.KeyColumns |> List.map _.Transform
                  Directions = ix.KeyColumns |> List.map _.Direction
                  Visible = ix.Visible }

            match tryDuplicateUniqueValue table.Columns group table.RowsArray with
            | Some value -> Error(DuplicateKey(table.OriginalName, ix.Name, value))
            | None -> Ok({ table with Indexes = table.Indexes @ [ ix ] }, None))
    | AddIndex ix ->
        checkIndexLengths table.Columns [ ix ]
        |> Result.bind (fun () -> checkFullTextColumns table.Columns ix)
        |> Result.map (fun () -> { table with Indexes = table.Indexes @ [ ix ] }, None)
    | DropIndexAction name ->
        if table.Indexes |> List.exists (fun index -> String.Equals(index.Name, name, StringComparison.OrdinalIgnoreCase)) then
            Ok(
                { table with
                    Indexes = table.Indexes |> List.filter (fun index -> not (String.Equals(index.Name, name, StringComparison.OrdinalIgnoreCase))) },
                None
            )
        else
            Error(ExpressionError(1091, sprintf "Can't DROP '%s'; check that column/key exists" name))
    | SetIndexVisibility(name, visible) ->
        let equal (index: IndexDef) = String.Equals(index.Name, name, StringComparison.OrdinalIgnoreCase)

        match table.Indexes |> List.tryFind equal with
        | None -> Error(ExpressionError(1176, sprintf "Key '%s' doesn't exist in table '%s'" name table.OriginalName))
        | Some index when isPrimaryIndex index && not visible ->
            Error(ExpressionError(3522, "A primary key index cannot be invisible"))
        | Some _ ->
            Ok(
                { table with
                    Indexes = table.Indexes |> List.map (fun index -> if equal index then { index with Visible = visible } else index) },
                None
            )
    | RenameIndex(oldName, newName) ->
        let equal left right = String.Equals(left, right, StringComparison.OrdinalIgnoreCase)

        match table.Indexes |> List.tryFind (fun index -> equal index.Name oldName) with
        | None -> Error(ExpressionError(1176, sprintf "Key '%s' doesn't exist in table '%s'" oldName table.OriginalName))
        | Some _ when table.Indexes |> List.exists (fun index -> equal index.Name newName) ->
            Error(ExpressionError(1061, sprintf "Duplicate key name '%s'" newName))
        | Some _ ->
            let indexes =
                table.Indexes
                |> List.map (fun index -> if equal index.Name oldName then { index with Name = newName; GeneratedForForeignKey = false } else index)

            Ok(
                { table with
                    Indexes = indexes },
                None
            )
    | AddForeignKey fk -> Ok({ table with ForeignKeys = table.ForeignKeys @ [ fk ] }, None)
    | AddUnnamedForeignKey _ -> invalidOp "Foreign-key names must be resolved before applying ALTER actions"
    | DropForeignKey name ->
        Ok(
            { table with
                ForeignKeys = table.ForeignKeys |> List.filter (fun fk -> not (String.Equals(fk.Name, name, StringComparison.OrdinalIgnoreCase))) },
            None
        )
    | AddPrimaryKey cols ->
        if table.Columns |> List.exists _.PrimaryKey then
            Error(ExpressionError(1068, "Multiple primary key defined"))
        else
            cols
            |> traverse (_.Name >> resolveColumn table.Columns)
            |> Result.bind (fun indices ->
                let rows = table.RowsArray :> Value[] seq

                if rows |> Seq.exists (fun row -> indices |> List.exists (fun index -> row.[index] = VNull)) then
                    Error(ExpressionError(1138, "Invalid use of NULL value"))
                else
                    match tryDuplicateConstraintValue table.Columns indices rows with
                    | Some value -> Error(DuplicateKey(table.OriginalName, "PRIMARY", value))
                    | None ->
                        let primaryIndices = Set.ofList indices

                        let columns =
                            table.Columns
                            |> List.mapi (fun index column ->
                                if Set.contains index primaryIndices then
                                    { column with PrimaryKey = true; Nullable = false }
                                else
                                    column)

                        let primary = primaryIndexDefinition cols

                        Ok(
                            { table with
                                Columns = columns
                                Indexes = primary :: table.Indexes },
                            None
                        ))
    | DropPrimaryKey ->
        if table.Columns |> List.exists _.PrimaryKey then
            let columns = table.Columns |> List.map (fun column -> { column with PrimaryKey = false })
            let indexes = table.Indexes |> List.filter (not << isPrimaryIndex)

            Ok(
                { table with
                    Columns = columns
                    Indexes = indexes },
                None
            )
        else
            Error(ExpressionError(1091, "Can't DROP 'PRIMARY'; check that column/key exists"))
    | SetDefault(column, value) ->
        resolveColumn table.Columns column
        |> Result.map (fun index ->
            let columns =
                table.Columns
                |> List.mapi (fun i definition ->
                    if i = index then
                        { definition with Default = value }
                    else
                        definition)

            { table with
                Columns = columns },
            None)
    | ConvertCharset(charset, requestedCollation) ->
        let charset = charset.ToLowerInvariant()

        let defaultCollation = Collation.defaultNameForCharset charset

        let collation = requestedCollation |> Option.defaultValue defaultCollation

        let compatible = Collation.belongsToCharset charset collation

        if not compatible then
            Error(ExpressionError(1253, sprintf "COLLATION '%s' is not valid for CHARACTER SET '%s'" collation charset))
        else
            let isTextColumn column =
                match column.Type with
                | TChar _
                | TVarchar _
                | TTinyText
                | TText
                | TMediumText
                | TLongText
                | TEnum _
                | TSet _ -> true
                | _ -> false

            let columns =
                table.Columns
                |> List.map (fun column ->
                    if isTextColumn column then
                        { column with
                            Charset = Some charset
                            Collation = Some collation }
                    else
                        column)

            let changedColumns =
                columns
                |> List.indexed
                |> List.filter (snd >> isTextColumn)

            mapAlterRows table (fun row ->
                let updated = Array.copy row

                changedColumns
                |> traverse (fun (index, column) ->
                    coerceAlterValue mode column row.[index]
                    |> Result.map (fun value -> updated.[index] <- value))
                |> Result.map (fun _ -> updated))
            |> Result.map (fun rows ->
                { table with
                    Columns = columns
                    RowsArray = rows
                    TableCharset = Some charset
                    TableCollation = Some collation },
                None)
    | SetAutoIncrement value ->
        let nextAfterExisting =
            table.Columns
            |> List.tryFindIndex _.AutoIncrement
            |> Option.map (fun index ->
                table.RowsArray
                |> Seq.choose (fun row ->
                    match row.[index] with
                    | VInt stored when stored >= 0L -> Some stored
                    | VUInt stored when stored <= uint64 Int64.MaxValue -> Some(int64 stored)
                    | _ -> None)
                |> Seq.fold max 0L
                |> fun highest -> if highest = Int64.MaxValue then highest else highest + 1L)
            |> Option.defaultValue 1L

        Ok({ table with NextAutoId = max 1L (max value nextAfterExisting) }, None)
    | SetTableComment comment ->
        validateTableComment table.OriginalName comment
        |> Result.map (fun valid -> { table with TableComment = valid }, None)
    | AddHashPartitions count ->
        match table.Partitioning with
        | None -> Error(ExpressionError(1505, "Partition management on a not partitioned table is not possible"))
        | Some partitioning when count > 8192u - partitioning.Count ->
            Error(ExpressionError(1499, "Too many partitions (including subpartitions) were defined"))
        | Some partitioning ->
            let added = [ for index in partitioning.Count .. partitioning.Count + count - 1u -> HashPartitionDefinition.create (sprintf "p%d" index) ]
            validatePartitionDefinitions (partitioning.OrderedDefinitions @ added)
            |> Result.map (fun definitions ->
                let resized =
                    match partitioning.Definitions with
                    | None -> { partitioning with Count = partitioning.Count + count }
                    | Some _ -> partitioning.WithDefinitions definitions
                { table with Partitioning = Some resized }, None)
    | AddNamedHashPartitions added ->
        match table.Partitioning with
        | None -> Error(ExpressionError(1505, "Partition management on a not partitioned table is not possible"))
        | Some partitioning when uint32 added.Length > 8192u - partitioning.Count ->
            Error(ExpressionError(1499, "Too many partitions (including subpartitions) were defined"))
        | Some partitioning ->
            validateHashPartitionDefinitions (Some "InnoDB") (partitioning.OrderedDefinitions @ added)
            |> Result.map (fun definitions -> { table with Partitioning = Some(partitioning.WithDefinitions definitions) }, None)
    | CoalesceHashPartitions count ->
        match table.Partitioning with
        | None -> Error(ExpressionError(1505, "Partition management on a not partitioned table is not possible"))
        | Some partitioning when count >= partitioning.Count ->
            Error(ExpressionError(1508, "Cannot remove all partitions, use DROP TABLE instead"))
        | Some partitioning ->
            let resized =
                match partitioning.Definitions with
                | None -> { partitioning with Count = partitioning.Count - count }
                | Some definitions -> partitioning.WithDefinitions (List.take (int (partitioning.Count - count)) definitions)
            Ok({ table with Partitioning = Some resized }, None)
    | ReorganizeHashPartitions replacement ->
        match table.Partitioning with
        | None -> Error(ExpressionError(1505, "Partition management on a not partitioned table is not possible"))
        | Some partitioning ->
            let definitions = partitioning.OrderedDefinitions
            let reorganized =
                match replacement with
                | None -> Ok [ List.head definitions ]
                | Some(selected, replacements) ->
                    let selectedKeys = selected |> List.map (fun name -> name.ToLowerInvariant()) |> Set.ofList
                    let positions =
                        definitions
                        |> List.indexed
                        |> List.choose (fun (index, definition) -> if Set.contains (definition.Name.ToLowerInvariant()) selectedKeys then Some index else None)
                    if positions.IsEmpty || positions.Length <> selected.Length then
                        Error(ExpressionError(1507, "Error in list of partitions to REORGANIZE"))
                    elif replacements.Length <> selected.Length then
                        Error(ExpressionError(1510, "REORGANIZE PARTITION can only be used to reorganize partitions not to change their numbers"))
                    elif (List.last positions - List.head positions + 1) <> positions.Length then
                        Error(ExpressionError(1519, "When reorganizing a set of partitions they must be in consecutive order"))
                    else
                        let first = List.head positions
                        Ok(List.take first definitions @ replacements @ List.skip (first + positions.Length) definitions)
            reorganized
            |> Result.bind (validateHashPartitionDefinitions (Some "InnoDB"))
            |> Result.map (fun definitions -> { table with Partitioning = Some(partitioning.WithDefinitions definitions) }, None)
    | DropPartitions _ ->
        match table.Partitioning with
        | None -> Error(ExpressionError(1505, "Partition management on a not partitioned table is not possible"))
        | Some _ -> Error(ExpressionError(1512, "DROP PARTITION can only be used on RANGE/LIST partitions"))
    | TruncatePartitions _ ->
        Error(ExpressionError(1105, "TRUNCATE PARTITION must be evaluated by the SQL executor"))
    | SetEngine engine when table.Partitioning.IsSome ->
        validateHashPartitionDefinitions (Some engine) [] |> Result.map (fun _ -> table, None)
    | SetEngine _ -> Ok(table, None)
    | SetAlterAlgorithm _
    | SetAlterLock _
    | SetRowFormat _ -> Ok(table, None)
    | AddCheck _
    | DropCheck _
    | SetCheckEnforced _ -> Ok(table, None)

let private columnStorageDefinition (column: ColumnDef) =
    let charset = column.Charset |> Option.defaultValue "utf8mb4"
    let charset = Charset.tryFind charset |> Option.map _.Name |> Option.defaultValue charset
    { column with
        Name = ""
        Comment = ""
        Default = None
        Collation = Some((Collation.findOrDefault column.Collation).Name)
        Charset = Some charset }

/// Widening preserves storage layout only within the same length-prefix width.
let internal columnTypeChangePreservesLayout (previous: ColumnDef) currentType =
    let sameLengthPrefix bytesPerCharacter oldLength newLength =
        let usesLongLength length = int64 length * int64 bytesPerCharacter > 255L
        newLength >= oldLength && usesLongLength oldLength = usesLongLength newLength

    match previous.Type, currentType with
    | TVarchar oldLength, TVarchar newLength ->
        sameLengthPrefix (Collation.maxBytesPerCharacter previous.Charset) oldLength newLength
    | TVarBinary oldLength, TVarBinary newLength -> sameLengthPrefix 1 oldLength newLength
    | oldType, newType -> oldType = newType

let private foreignKeyColumnChangePreservesLayout (previous: ColumnDef) currentType =
    let retainsPrefix (oldValues: string list) (newValues: string list) =
        newValues.Length >= oldValues.Length
        && List.take oldValues.Length newValues = oldValues

    match previous.Type, currentType with
    | TEnum oldValues, TEnum newValues ->
        retainsPrefix oldValues newValues
        && (oldValues.Length > 255) = (newValues.Length > 255)
    | TSet oldValues, TSet newValues ->
        retainsPrefix oldValues newValues
        && (oldValues.Length + 7) / 8 = (newValues.Length + 7) / 8
    | _ -> columnTypeChangePreservesLayout previous currentType

let private columnChangePreservesDataLayout (before: Table) (after: Table) oldName newName =
    match resolveColumn before.Columns oldName, resolveColumn after.Columns newName with
    | Ok oldPosition, Ok newPosition when oldPosition = newPosition ->
        let previous = columnStorageDefinition before.Columns.[oldPosition]
        let current = columnStorageDefinition after.Columns.[newPosition]
        let sameStorageType = columnTypeChangePreservesLayout previous current.Type

        sameStorageType && { previous with Type = current.Type } = current
    | _ -> false

let private alterPreservesFullText before after = function
    | ModifyColumn(column, _) -> columnChangePreservesDataLayout before after column.Name column.Name
    | ChangeColumn(oldName, column, _) -> columnChangePreservesDataLayout before after oldName column.Name
    | RenameTo _
    | RenameColumnTo _
    | RenameIndex _
    | AddIndex _
    | DropIndexAction _
    | SetIndexVisibility _
    | DropForeignKey _
    | SetDefault _
    | SetTableComment _
    | SetAutoIncrement _
    | SetAlterAlgorithm(AlgorithmDefault | AlgorithmInstant | AlgorithmInplace)
    | SetAlterLock _ -> true
    | _ -> false

let private rebuildsReadLayout before after = function
    | AddColumn _ | DropColumn _ | AddPrimaryKey _ | DropPrimaryKey
    | SetAlterAlgorithm AlgorithmCopy -> true
    | ModifyColumn(column, _) -> not (columnChangePreservesDataLayout before after column.Name column.Name)
    | ChangeColumn(oldName, column, _) -> not (columnChangePreservesDataLayout before after oldName column.Name)
    | _ -> false

let private renameIndexSources sources = function
    | RenameIndex(oldName, newName) ->
        let oldName, newName = oldName.ToLowerInvariant(), newName.ToLowerInvariant()
        let source = Map.tryFind oldName sources
        sources |> Map.remove oldName |> Map.change newName (fun _ -> source)
    | _ -> sources

let private inheritReadIndexRevisions actions (before: Table) (after: Table) =
    let signature (table: Table) (index: IndexDef) =
        let keyPart (part: IndexColumn) =
            let position = table.Columns |> List.tryFindIndex (fun column ->
                String.Equals(column.Name, part.Name, StringComparison.OrdinalIgnoreCase))
            position, part.PrefixLength, part.Transform, part.Direction
        index.Kind, index.Unique, List.map keyPart index.KeyColumns
    let sources =
        before.Indexes |> List.choose (fun index ->
            let name = index.Name.ToLowerInvariant()
            Map.tryFind name before.ReadIndexRevisions |> Option.map (fun revision -> name, (signature before index, revision)))
        |> Map.ofList
    let sources = List.fold renameIndexSources sources actions
    after.Indexes |> List.map (fun index ->
        let name = index.Name.ToLowerInvariant()
        let revision =
            match Map.tryFind name sources with
            | Some(previous, revision) when previous = signature after index -> revision
            | _ -> newReadLayoutRevision ()
        name, revision) |> Map.ofList

let private reindexAfterAlter size lengths settings actions preserveFullText before after =
    if not preserveFullText then
        reindexTableWithFullTextSettings size lengths settings after
    else
        // A same-definition DROP/ADD in one ALTER retains the original index.
        let originalSources =
            fullTextKeyGroups before
            |> List.map (fun group -> group.Name.ToLowerInvariant(), group)
            |> Map.ofList
        let sources = List.fold renameIndexSources originalSources actions

        let tokenizerAtSize = function
            | FullText.Words _ -> FullText.Words lengths
            | FullText.Ngrams _ -> FullText.Ngrams size

        let sourceNames =
            fullTextKeyGroups after
            |> List.choose (fun group ->
                sources
                |> Map.tryFind (group.Name.ToLowerInvariant())
                |> Option.filter (fun source ->
                    source.Indices = group.Indices
                    && source.CollationSpec.Name = group.CollationSpec.Name
                    && tokenizerAtSize source.Tokenizer = tokenizerAtSize group.Tokenizer)
                |> Option.map (fun source -> group.Name, source.Name))
            |> Map.ofList

        let rulesFor name rowId (fallback: FullText.IndexingRules) =
            let fallback = FullText.rulesForBulkBuild { fallback with Tokenizer = tokenizerAtSize fallback.Tokenizer }
            match sourceNames |> Map.tryFind name with
            | Some sourceName -> documentRulesFrom before Map.empty sourceName rowId fallback
            | None -> fallback

        let inheritedIndex =
            fullTextKeyGroups before
            |> List.tryHead
            |> Option.bind (fun group -> before.FullTextIndexes |> Map.tryFind group.Name)
        let retainedSource name =
            sourceNames |> Map.tryFind name
            |> Option.bind (fun sourceName -> before.FullTextIndexes |> Map.tryFind sourceName)

        let sourceFor name =
            retainedSource name
            |> Option.orElse inheritedIndex
        let settingsFor name =
            sourceFor name |> Option.map FullText.stopwordBuildSettings |> Option.defaultValue settings

        let indexes =
            buildFullTextIndexesWithStopwords (fun name -> (settingsFor name).Policy) rulesFor after
            |> Map.map (fun name index ->
                let index = index |> FullText.withNgramTokenSize size |> FullText.withWordLengths lengths |> FullText.withStopwordSource (settingsFor name).Source
                let index = retainedSource name |> Option.fold (fun target source -> FullText.withDocumentOrderFrom source target) index
                sourceFor name
                |> Option.map (fun source -> FullText.withStopwordStateFrom source index)
                |> Option.defaultValue index)
        reindexTableWithFullTextIndexes indexes after

type private AlterColumnSource =
    | StoredColumn of index: int * convert: bool
    | AddedColumn

let private unknownAlterColumn table column =
    ExpressionError(1054, sprintf "Unknown column '%s' in '%s'" column table)

let private alterColumnSources (table: Table) actions =
    let key (name: string) = name.ToLowerInvariant()
    let initial = table.Columns |> List.mapi (fun index column -> key column.Name, StoredColumn(index, false)) |> Map.ofList
    let step state action =
        state |> Result.bind (fun sources ->
            match action with
            | AddColumn(column, _) -> Ok(Map.add (key column.Name) AddedColumn sources)
            | DropColumn name -> Ok(Map.remove (key name) sources)
            | ModifyColumn(column, _) | ChangeColumn(_, column, _) ->
                let name = match action with ChangeColumn(name, _, _) -> name | _ -> column.Name
                match Map.tryFind (key name) sources with
                | Some(StoredColumn(index, false)) ->
                    Ok(sources |> Map.remove (key name) |> Map.add (key column.Name) (StoredColumn(index, true)))
                | _ -> Error(unknownAlterColumn table.OriginalName name)
            | RenameColumnTo(oldName, newName) ->
                match Map.tryFind (key oldName) sources with
                | Some source -> Ok(sources |> Map.remove (key oldName) |> Map.add (key newName) source)
                | None -> Error(unknownAlterColumn table.OriginalName oldName)
            | _ -> Ok sources)
    List.fold step (Ok initial) actions

let private convertAlterRows mode (original: Table) (candidate: Table) actions checkRow =
    alterColumnSources original actions
    |> Result.bind (fun sources ->
        let convertsCharset = actions |> List.exists (function ConvertCharset _ -> true | _ -> false)
        candidate.Columns
        |> traverse (fun column ->
            match Map.tryFind (column.Name.ToLowerInvariant()) sources with
            | Some(StoredColumn(index, convert)) ->
                let previous = original.Columns.[index]
                let convert = convert || column.Nullable <> previous.Nullable || column.PrimaryKey <> previous.PrimaryKey || (convertsCharset && column.Charset.IsSome)
                Ok(fun (row: Value[]) -> if convert then coerceAlterValue mode column row.[index] else Ok row.[index])
            | Some AddedColumn ->
                let fill = if original.RowsArray.IsEmpty then Ok VNull else addedColumnFill mode column
                fill |> Result.map (fun value -> fun _ -> Ok value)
            | None -> Error(unknownAlterColumn candidate.OriginalName column.Name))
        |> Result.bind (fun conversions ->
            let conversions = Array.ofList conversions
            let checkUnique = alterUniqueRowValidator candidate
            mapAlterRows original (fun row ->
                let values = Array.zeroCreate conversions.Length
                let mutable firstError = None
                for index in 0 .. conversions.Length - 1 do
                    let convertColumn () =
                        match conversions.[index] row with
                        | Ok value -> values.[index] <- value
                        | Error error ->
                            match firstError with
                            | None -> firstError <- Some error
                            | Some _ ->
                                let code, message = toMySqlError error
                                Diagnostics.error code message
                    // MySQL retains all conversion errors from the first failing row.
                    if firstError.IsSome then Diagnostics.afterError convertColumn
                    else convertColumn ()
                match firstError with
                | Some error -> Error error
                | None ->
                    checkUnique values |> Result.bind (fun values -> checkRow candidate values |> Result.map (fun () -> values)))
            |> Result.map (fun rows -> { candidate with RowsArray = rows })))

let private validateIndexedSridChanges (original: Table) (candidate: Table) actions =
    match spatialKeyGroups original with
    | [] -> Ok()
    | indexed ->
        alterColumnSources original actions
        |> Result.bind (fun sources ->
            candidate.Columns
            |> List.tryPick (fun column ->
                match Map.tryFind (column.Name.ToLowerInvariant()) sources with
                | Some(StoredColumn(index, true))
                    when column.Srid <> original.Columns.[index].Srid
                         && List.exists (fun group -> group.ColumnIndex = index) indexed ->
                    Some(ExpressionError(
                        3644,
                        sprintf "The SRID specification on the column '%s' cannot be changed because there is a spatial index on the column. Please remove the spatial index before altering the SRID specification." original.Columns.[index].Name))
                | _ -> None)
            |> function Some error -> Error error | None -> Ok())

let private validateForeignKeyDrops (table: Table) actions =
    let names = table.ForeignKeys |> List.map (fun foreignKey -> foreignKey.Name.ToLowerInvariant()) |> Set.ofList
    actions
    |> List.fold (fun state action ->
        state |> Result.bind (fun remaining ->
            match action with
            | DropForeignKey name ->
                let key = name.ToLowerInvariant()
                if Set.contains key remaining then Ok(Set.remove key remaining)
                else Error(ExpressionError(1091, sprintf "Can't DROP '%s'; check that column/key exists" name))
            | _ -> Ok remaining)) (Ok names)
    |> Result.map ignore

let private retargetAlterForeignKeyColumns
    (catalog: Catalog)
    (address: TableAddress)
    (candidate: Table)
    (actions: AlterAction list)
    =
    let renames = actions |> List.choose (function
        | RenameColumnTo(oldName, newName) -> Some(oldName, newName)
        | ChangeColumn(oldName, column, _) -> Some(oldName, column.Name)
        | _ -> None)
    let updated =
        renames |> List.fold (fun catalog (oldName, newName) ->
            catalog |> Map.map (fun database tables ->
                tables |> Map.map (fun _ table ->
                    let foreignKeys = table.ForeignKeys |> List.map (fun foreignKey ->
                        if referencedTableAddress database foreignKey = address then
                            { foreignKey with RefColumns = foreignKey.RefColumns |> List.map (renameForeignKeyColumn oldName newName) }
                        else foreignKey)
                    if foreignKeys = table.ForeignKeys then table
                    else { table with ForeignKeys = foreignKeys; SchemaRevision = nextSchemaRevision () }))) (setCatalogTable address candidate catalog)
    let candidate = tryCatalogTable address updated |> Option.get
    let validateColumns () =
        let dropped =
            actions
            |> List.choose (function DropColumn name -> Some(name.ToLowerInvariant()) | _ -> None)
            |> Set.ofList
        let missing (columns: string list) =
            columns |> List.tryFind (fun name ->
                Set.contains (name.ToLowerInvariant()) dropped
                || (candidate.Columns |> List.exists (fun column -> String.Equals(column.Name, name, StringComparison.OrdinalIgnoreCase)) |> not))
        let childError = candidate.ForeignKeys |> List.tryPick (fun foreignKey ->
            missing foreignKey.Columns |> Option.map (fun name ->
                ExpressionError(1828, sprintf "Cannot drop column '%s': needed in a foreign key constraint '%s'" name foreignKey.Name)))
        let parentError () = referencingForeignKeys updated address |> List.tryPick (fun (childAddress, foreignKey) ->
            missing foreignKey.RefColumns |> Option.map (fun name ->
                let _, table = catalogTableIdentity updated childAddress
                ExpressionError(1829, sprintf "Cannot drop column '%s': needed in a foreign key constraint '%s' of table '%s'" name foreignKey.Name table)))
        childError |> Option.orElseWith parentError |> Option.map Error |> Option.defaultValue (Ok())
    let validateTypes () =
        let check (childColumns: ColumnDef list) (parentColumns: ColumnDef list) (foreignKey: ForeignKeyDef) =
            incompatibleForeignKeyColumns childColumns parentColumns foreignKey
            |> Option.map (incompatibleForeignKeyError foreignKey)

        let nullabilityError =
            candidate.ForeignKeys
            |> List.tryPick (foreignKeySetNullError candidate.Columns)

        let childErrors =
            candidate.ForeignKeys
            |> List.tryPick (fun foreignKey ->
                let parentAddress = referencedTableAddress address.Database foreignKey
                tryCatalogTable parentAddress updated
                |> Option.bind (fun parent -> check candidate.Columns parent.Columns foreignKey))

        let parentErrors () =
            referencingForeignKeys updated address
            |> List.tryPick (fun (childAddress, foreignKey) ->
                tryCatalogTable childAddress updated
                |> Option.bind (fun child -> check child.Columns candidate.Columns foreignKey))

        match nullabilityError |> Option.orElseWith (fun () -> childErrors |> Option.orElseWith parentErrors) with
        | Some error -> Error error
        | None ->
            let original = tryCatalogTable address catalog |> Option.get
            let retainedForeignKeys =
                let dropped =
                    actions
                    |> List.choose (function DropForeignKey name -> Some(name.ToLowerInvariant()) | _ -> None)
                    |> Set.ofList
                original.ForeignKeys
                |> List.map (fun foreignKey -> foreignKey.Name.ToLowerInvariant())
                |> List.filter (fun name -> not (Set.contains name dropped))
                |> Set.ofList

            let retained (foreignKey: ForeignKeyDef) =
                Set.contains (foreignKey.Name.ToLowerInvariant()) retainedForeignKeys

            alterColumnSources original actions
            |> Result.bind (fun sources ->
                let changedLayout =
                    candidate.Columns
                    |> List.choose (fun column ->
                        match Map.tryFind (column.Name.ToLowerInvariant()) sources with
                        | Some(StoredColumn(index, _))
                            when not (foreignKeyColumnChangePreservesLayout original.Columns.[index] column.Type) ->
                            Some(column.Name.ToLowerInvariant(), column.Name)
                        | _ -> None)
                    |> Map.ofList

                let changed (names: string list) =
                    names |> List.tryPick (fun name -> Map.tryFind (name.ToLowerInvariant()) changedLayout)

                let childError =
                    candidate.ForeignKeys
                    |> List.filter retained
                    |> List.tryPick (fun foreignKey ->
                        changed foreignKey.Columns
                        |> Option.map (fun column ->
                            ExpressionError(1832, sprintf "Cannot change column '%s': used in a foreign key constraint '%s'" column foreignKey.Name)))

                let parentError () =
                    referencingForeignKeys updated address
                    |> List.tryPick (fun (childAddress, foreignKey) ->
                        (if childAddress = address && not (retained foreignKey) then None
                         else changed foreignKey.RefColumns)
                        |> Option.map (fun column ->
                            let database, table = catalogTableIdentity updated childAddress
                            ExpressionError(
                                1833,
                                sprintf
                                    "Cannot change column '%s': used in a foreign key constraint '%s' of table '%s.%s'"
                                    column foreignKey.Name database table
                            )))

                childError |> Option.orElseWith parentError |> Option.map Error |> Option.defaultValue (Ok()))

    let validation =
        (if actions |> List.exists (function DropColumn _ -> true | _ -> false) then validateColumns () else Ok())
        |> Result.bind (fun () ->
            if actions |> List.exists (function ModifyColumn _ | ChangeColumn _ | ConvertCharset _ -> true | _ -> false) then
                validateTypes ()
            else Ok())
    validation |> Result.map (fun () -> updated, candidate)

let private nameAddedIndexes (table: Table) actions =
    actions
    |> List.mapFold
        (fun (indexes: IndexDef list) action ->
            match action with
            | AddIndex index ->
                let index = ForeignKeyIndexes.named indexes index
                AddIndex index, indexes @ [ index ]
            | DropIndexAction name ->
                action, indexes |> List.filter (fun index -> not (String.Equals(index.Name, name, StringComparison.OrdinalIgnoreCase)))
            | _ -> action, indexes)
        table.Indexes
    |> fst

let private resolveAlterForeignKeys (table: Table) actions =
    let actions = nameAddedIndexes table actions
    let prefix = normalizeTableName table.OriginalName + "_ibfk_"
    let sequenceOf (foreignKey: ForeignKeyDef) =
        if foreignKey.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) then
            let suffix = foreignKey.Name.Substring(prefix.Length)
            match System.Numerics.BigInteger.TryParse suffix with
            | true, sequence when sequence >= 0I && string sequence = suffix -> Some sequence
            | _ -> None
        else None
    let nextSequence =
        table.ForeignKeys |> List.choose sequenceOf |> List.fold max 0I |> (+) 1I
    let declarations =
        actions |> List.choose (function
            | AddForeignKey foreignKey -> Some(Some foreignKey.Name, foreignKey.Columns)
            | AddUnnamedForeignKey foreignKey -> Some(foreignKey.Name, foreignKey.Columns)
            | _ -> None)
    let declaredIndexes =
        actions |> List.fold (fun indexes action ->
            match action with
            | AddIndex index -> indexes @ [ index ]
            | AddPrimaryKey columns ->
                if indexes |> List.exists isPrimaryIndex then indexes
                else primaryIndexDefinition columns :: indexes
            | DropPrimaryKey -> indexes |> List.filter (not << isPrimaryIndex)
            | DropIndexAction name -> indexes |> List.filter (fun index -> not (String.Equals(index.Name, name, StringComparison.OrdinalIgnoreCase)))
            | RenameIndex(oldName, newName) ->
                indexes |> List.map (fun index ->
                    if String.Equals(index.Name, oldName, StringComparison.OrdinalIgnoreCase) then { index with Name = newName; GeneratedForForeignKey = false }
                    else index)
            | _ -> indexes) table.Indexes
    let completed = ForeignKeyIndexes.complete declaredIndexes declarations
    let indexes = ForeignKeyIndexes.removeRedundantGenerated completed
    let generatedIndexes = completed |> List.skip declaredIndexes.Length |> List.map AddIndex
    let removedIndexes =
        declaredIndexes
        |> List.filter (fun index -> indexes |> List.contains index |> not)
    let replacesGenerated (index: IndexDef) =
        removedIndexes |> List.exists (fun removed -> String.Equals(removed.Name, index.Name, StringComparison.OrdinalIgnoreCase))
    let replacementNames =
        actions |> List.choose (function AddIndex index when replacesGenerated index -> Some index.Name | _ -> None)
    let removalsAfterActions =
        removedIndexes
        |> List.filter (fun index -> replacementNames |> List.exists (fun name -> String.Equals(name, index.Name, StringComparison.OrdinalIgnoreCase)) |> not)
        |> List.map (fun index -> DropIndexAction index.Name)
    let resolved =
        actions
        |> List.mapFold (fun sequence action ->
            match action with
            | AddUnnamedForeignKey foreignKey ->
                AddForeignKey(foreignKey.WithName(prefix + string sequence)), sequence + 1I
            | _ -> action, sequence) nextSequence
        |> fst
        |> List.collect (function
            | AddIndex index when replacesGenerated index -> [ DropIndexAction index.Name; AddIndex index ]
            | action -> [ action ])
    let drops, remaining = resolved @ generatedIndexes @ removalsAfterActions |> List.partition (function DropForeignKey _ -> true | _ -> false)
    let additions, definitions = remaining |> List.partition (function AddForeignKey _ -> true | _ -> false)
    let finalName = actions |> List.choose (function RenameTo name -> Some name | _ -> None) |> List.tryLast |> Option.defaultValue table.OriginalName
    let additions = additions |> List.map (function
        | AddForeignKey foreignKey -> AddForeignKey(foreignKey.WithName(renamedForeignKeyName table.OriginalName finalName foreignKey))
        | action -> action)
    drops @ definitions @ additions, indexes

let internal indexesIncludingPrimaryKey (table: Table) =
    if table.Indexes |> List.exists isPrimaryIndex then table.Indexes
    else
        match primaryKeyColumns table with
        | [] -> table.Indexes
        | columns ->
            primaryIndexDefinition (indexColumns columns) :: table.Indexes

let private keyColumnDefinition (table: Table) (part: IndexColumn) =
    FunctionalIndex.tryKeyPart part
    |> Option.bind (fun (name, _) ->
        table.Columns |> List.tryFind (fun column -> column.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))

let internal effectivePrefixLength table (part: IndexColumn) =
    part.PrefixLength
    |> Option.bind (fun length ->
        keyColumnDefinition table part
        |> Option.bind (fun column ->
            match column.Type with
            | TChar size | TVarchar size | TBinary size | TVarBinary size when length >= size -> None
            | _ -> Some length))

let internal nullableIndexPart table part =
    let nullable =
        keyColumnDefinition table part
        |> Option.exists (fun column -> column.Nullable && not column.PrimaryKey)
    match part.Transform with
    | Some transform -> FunctionalIndex.resultNullable nullable transform
    | None -> nullable

[<RequireQualifiedAccess>]
type private KeyOrder =
    | Primary
    | Unique of nullable: bool * prefix: bool * functional: bool
    | Secondary of functional: bool
    | FullText

// MySQL uses the same key order for SHOW and the last unique key in
// REPLACE. Stable sorting preserves creation order within each class.
let internal indexesInKeyOrder table =
    let rank (index: IndexDef) =
        let functional = index.KeyColumns |> List.exists (fun part -> part.Transform.IsSome)
        if isPrimaryIndex index then KeyOrder.Primary
        elif index.Unique then
            let nullable = List.exists (nullableIndexPart table) index.KeyColumns
            let prefix = List.exists (effectivePrefixLength table >> Option.isSome) index.KeyColumns
            KeyOrder.Unique(nullable, prefix, functional)
        elif index.Kind.IsFullText then KeyOrder.FullText
        else KeyOrder.Secondary functional

    indexesIncludingPrimaryKey table |> List.sortBy rank

let private validateDroppedForeignKeyIndexes catalog address (candidate: Table) droppedIndexes =
    match droppedIndexes with
    | [] -> Ok()
    | _ ->
        let remainingIndexes = indexesIncludingPrimaryKey candidate
        let parentReferences =
            catalog |> setCatalogTable address candidate |> fun catalog -> referencingForeignKeys catalog address
        let parentSupports columns (index: IndexDef) =
            index.Unique && index.Columns.Length = List.length columns && ForeignKeyIndexes.supports columns index
        let required (index: IndexDef) =
            (candidate.ForeignKeys |> List.exists (fun foreignKey ->
                ForeignKeyIndexes.supports foreignKey.Columns index
                && not (remainingIndexes |> List.exists (ForeignKeyIndexes.supports foreignKey.Columns))))
            || (parentReferences |> List.exists (fun (_, foreignKey) ->
                parentSupports foreignKey.RefColumns index
                && not (remainingIndexes |> List.exists (parentSupports foreignKey.RefColumns))))
        match droppedIndexes |> List.tryFind required with
        | Some index -> Error(ExpressionError(1553, sprintf "Cannot drop index '%s': needed in a foreign key constraint" index.Name))
        | None -> Ok()

/// Applies `actions` in order against `tableName`, re-filing it under a new
/// key if any action renamed it (`RENAME TO`/`RENAME [TABLE]`).
let alterTable (store: Store) (dbName: string) (tableName: string) (actions: AlterAction list) : Result<unit, StorageError> =
    withReferentialCatalogPublishing
        store
        dbName
        ExclusiveAccess
        (fun resolvedActions -> [ SchemaChanged(dbName, AlterTable(tableName, resolvedActions)) ])
        (fun catalog db ->
            virtualWriteGuard store dbName tableName
            |> Result.bind (fun () -> tryGetTable dbName db tableName)
            |> Result.bind (fun table ->
                let requestedActions = actions
                let actions, indexes = resolveAlterForeignKeys table actions
                let origKey = normalizeTableName tableName
                let mode = temporalCoercionMode store
                let convertsColumns = actions |> List.exists (function ModifyColumn _ | ChangeColumn _ -> true | _ -> false)
                let definition = if convertsColumns then { table with RowsArray = RowStore.empty } else table
                let addedForeignKeys = actions |> List.choose (function AddForeignKey foreignKey -> Some foreignKey | _ -> None)
                let checkAddedForeignKeys (candidate: Table) row =
                    if store.ForeignKeyChecks then
                        addedForeignKeys |> traverse (checkFkParent catalog dbName db candidate row) |> Result.map ignore
                    else Ok()

                let step acc action =
                    acc
                    |> Result.bind (fun (key, tbl, preserveFullText, droppedIndexes) ->
                        let validation =
                            match action with
                            | AddForeignKey foreignKey ->
                                validateForeignKeyDefinition store catalog dbName db tbl.OriginalName tbl.Columns tbl.Indexes foreignKey
                                |> Result.bind (fun () ->
                                    if store.ForeignKeyChecks then
                                        tbl.RowsArray
                                        |> Seq.map (fun row -> checkFkParent catalog dbName db tbl row foreignKey)
                                        |> Seq.tryPick (function
                                            | Error error -> Some error
                                            | Ok() -> None)
                                        |> Option.map Error
                                        |> Option.defaultValue (Ok())
                                    else
                                        Ok())
                            | _ -> Ok()

                        let droppedIndex =
                            match action with
                            | DropIndexAction name -> tbl.Indexes |> List.tryFind (fun index -> String.Equals(index.Name, name, StringComparison.OrdinalIgnoreCase))
                            | DropPrimaryKey -> indexesIncludingPrimaryKey tbl |> List.tryFind isPrimaryIndex
                            | _ -> None
                        validation
                        |> Result.bind (fun () -> applyAlterAction mode tbl action)
                        |> Result.mapError (function
                            | UnknownColumn name when convertsColumns -> unknownAlterColumn table.OriginalName name
                            | error -> error)
                        |> Result.map (fun (tbl', newKey) ->
                            let tbl' =
                                if rebuildsReadLayout tbl tbl' action then
                                    { tbl' with ReadLayoutRevision = newReadLayoutRevision () }
                                else tbl'
                            (newKey |> Option.defaultValue key), tbl', preserveFullText && alterPreservesFullText tbl tbl' action, droppedIndexes @ Option.toList droppedIndex))

                let validateAutoIncrementKey (_, finalTable: Table, _, _) =
                    let indexed column =
                        column.PrimaryKey
                        || column.Unique
                        || (finalTable.Indexes
                            |> List.exists (fun index ->
                                index.Columns
                                |> List.tryHead
                                |> Option.exists (fun name -> System.String.Equals(name, column.Name, System.StringComparison.OrdinalIgnoreCase))))

                    match finalTable.Columns |> List.tryFind (fun column -> column.AutoIncrement && not (indexed column)) with
                    | Some _ ->
                        Error(ExpressionError(1075, "Incorrect table definition; there can be only one auto column and it must be defined as a key"))
                    | None -> Ok()

                validateForeignKeyDrops table requestedActions
                |> Result.bind (fun () -> validateIndexNames indexes)
                |> Result.bind (fun () -> actions |> List.fold step (Ok(origKey, definition, true, [])))
                |> Result.bind (fun ((_, candidate, _, _) as state) ->
                    if convertsColumns then validateIndexedSridChanges table candidate actions |> Result.map (fun () -> state)
                    else Ok state)
                |> Result.bind (fun state -> validateForeignKeyNames db addedForeignKeys |> Result.map (fun () -> state))
                |> Result.bind (fun ((_, candidate, _, _) as state) ->
                    let validation =
                        if candidate.OriginalName = table.OriginalName then Ok()
                        else validateForeignKeyNames (Map.remove origKey db) candidate.ForeignKeys
                    validation |> Result.map (fun () -> state))
                |> Result.bind (fun state -> validateAutoIncrementKey state |> Result.map (fun () -> state))
                |> Result.bind (fun (key, candidate, preserveFullText, droppedIndexes) ->
                    validateDroppedForeignKeyIndexes catalog (tableAddress dbName origKey) candidate droppedIndexes
                    |> Result.map (fun () -> key, candidate, preserveFullText))
                |> Result.bind (fun (key, candidate, preserveFullText) ->
                    if not convertsColumns then Ok(key, candidate, preserveFullText)
                    else
                        convertAlterRows mode table candidate actions checkAddedForeignKeys
                        |> Result.bind (fun converted ->
                            actions
                            |> List.fold (fun state action ->
                                match action with
                                | SetAutoIncrement _ -> state |> Result.bind (fun table -> applyAlterAction mode table action |> Result.map fst)
                                | _ -> state) (Ok converted))
                        |> Result.map (fun converted -> key, converted, preserveFullText))
                |> Result.bind (fun (finalKey, finalTable, preserveFullText) ->
                    let uniqueValidation =
                        if actions |> List.exists (function ConvertCharset _ -> true | _ -> false) then
                            let validateRow = alterUniqueRowValidator finalTable
                            finalTable.RowsArray
                            |> Seq.map validateRow
                            |> Seq.tryPick (function Error error -> Some error | Ok _ -> None)
                            |> function Some error -> Error error | None -> Ok()
                        else
                            Ok()

                    uniqueValidation
                    |> Result.bind (fun () ->
                        retargetAlterForeignKeyColumns catalog (tableAddress dbName origKey) finalTable actions)
                    |> Result.map (fun (catalog, finalTable) ->
                        let db = tryCatalogDatabase dbName catalog |> Option.get
                        let finalTable =
                            { finalTable with
                                SchemaRevision = nextSchemaRevision ()
                                ReadIndexRevisions = inheritReadIndexRevisions actions table finalTable }
                        let database = Map.remove origKey db |> Map.add finalKey (reindexAfterAlter store.NgramTokenSize store.FullTextWordLengths (fullTextStopwordSettings store) actions preserveFullText table finalTable)
                        let updatedCatalog = setCatalogDatabase dbName database catalog
                        invalidateAutoIncrementCounter store dbName origKey
                        invalidateAutoIncrementCounter store dbName finalKey

                        if finalKey = origKey then
                            updatedCatalog, actions
                        else
                            retargetForeignKeys (tableAddress dbName origKey) dbName finalTable.OriginalName updatedCatalog, actions))))

    |> Result.map ignore

let renameTable (store: Store) (dbName: string) (oldName: string) (newName: string) : Result<unit, StorageError> =
    alterTable store dbName oldName [ RenameTo newName ]

let private storedViewExists (catalog: Catalog) databaseName tableName =
    catalog
    |> tryCatalogTable (tableAddress "mysql" "views")
    |> Option.exists (fun views ->
        views.RowsArray
        |> Seq.choose SystemCatalog.View.tryRead
        |> Seq.exists (fun view ->
            String.Equals(view.Schema, databaseName, StringComparison.OrdinalIgnoreCase)
            && String.Equals(view.Name, tableName, StringComparison.OrdinalIgnoreCase)))

let private tableHasTriggers (catalog: Catalog) address =
    catalog
    |> tryCatalogTable (tableAddress "mysql" "triggers")
    |> Option.exists (fun triggers ->
        triggers.RowsArray
        |> Seq.choose SystemCatalog.Trigger.tryRead
        |> Seq.exists (fun trigger ->
            String.Equals(trigger.Schema, address.Database, StringComparison.OrdinalIgnoreCase)
            && String.Equals(trigger.Table, address.Table, StringComparison.OrdinalIgnoreCase)))

let internal tryReplaceLockTargets (store: Store) dbName tableName columns rows =
    let canKeep =
        lazy
            let address = tableAddress dbName tableName
            not (tableHasTriggers store.Catalog address) && (referencingForeignKeys store.Catalog address).IsEmpty
    insertionLockTargets (ReplaceDuplicates canKeep) (duplicateReadIsUnavailable store dbName tableName) store dbName tableName columns rows

let internal acquirePreparedReplaceWriteTargets store dbName tableName candidates =
    claimPreparedInsertWriteTargets tryReplaceLockTargets store dbName tableName candidates |> ignore

let private moveTableInCatalog
    (store: Store)
    (defaultDatabase: string)
    (catalog: Catalog)
    (sourceName: string, targetName: string)
    =
    let requestedSourceDatabase, sourceTableName = splitQualified defaultDatabase sourceName
    let requestedTargetDatabase, targetTableName = splitQualified defaultDatabase targetName

    match tryCatalogDatabaseEntry requestedSourceDatabase catalog, tryCatalogDatabaseEntry requestedTargetDatabase catalog with
    | None, _ -> Error(NoSuchDatabase requestedSourceDatabase)
    | _, None -> Error(NoSuchDatabase requestedTargetDatabase)
    | Some(sourceDatabaseName, sourceDatabase), Some(targetDatabaseName, targetDatabase) ->
        let sourceKey = normalizeTableName sourceTableName
        let targetKey = normalizeTableName targetTableName
        let sourceAddress = tableAddress sourceDatabaseName sourceKey
        let crossesDatabases = not (String.Equals(sourceDatabaseName, targetDatabaseName, StringComparison.OrdinalIgnoreCase))

        virtualWriteGuard store sourceDatabaseName sourceTableName
        |> Result.bind (fun () -> virtualWriteGuard store targetDatabaseName targetTableName)
        |> Result.bind (fun () -> tryGetTable sourceDatabaseName sourceDatabase sourceTableName)
        |> Result.bind (fun table ->
            if Map.containsKey targetKey targetDatabase || storedViewExists catalog targetDatabaseName targetTableName then
                Error(TableExists targetTableName)
            elif crossesDatabases && tableHasTriggers catalog sourceAddress then
                Error(ExpressionError(1435, "Trigger in wrong schema"))
            else
                let foreignKeys =
                    table.ForeignKeys
                    |> List.map (fun foreignKey ->
                        let parentDatabase, parentTable =
                            referencedTableAddress sourceDatabaseName foreignKey
                            |> catalogTableIdentity catalog

                        { foreignKey with
                            Name = renamedForeignKeyName table.OriginalName targetTableName foreignKey
                            RefDatabase =
                                if String.Equals(parentDatabase, targetDatabaseName, StringComparison.OrdinalIgnoreCase) then
                                    None
                                else
                                    Some parentDatabase
                            RefTable = parentTable })

                let moved =
                    { table with
                        OriginalName = targetTableName
                        SchemaRevision = nextSchemaRevision ()
                        ForeignKeys = foreignKeys }

                let withoutSource =
                    catalog
                    |> setCatalogDatabase sourceDatabaseName (Map.remove sourceKey sourceDatabase)

                let destination = tryCatalogDatabase targetDatabaseName withoutSource |> Option.get

                validateForeignKeyNames destination foreignKeys
                |> Result.map (fun () ->
                    withoutSource
                    |> setCatalogDatabase targetDatabaseName (Map.add targetKey moved destination)
                    |> retargetForeignKeys sourceAddress targetDatabaseName targetTableName))

/// Atomically renames a left-to-right batch, including qualified cross-database moves.
let renameTables (store: Store) (defaultDatabase: string) (pairs: (string * string) list) : Result<unit, StorageError> =
    withReferentialCatalogPublishing
        store
        defaultDatabase
        ExclusiveAccess
        (fun () -> [ SchemaChanged(defaultDatabase, RenameTable pairs) ])
        (fun catalog _ ->
            pairs
            |> List.fold (fun state pair -> state |> Result.bind (fun catalog -> moveTableInCatalog store defaultDatabase catalog pair)) (Ok catalog)
            |> Result.map (fun catalog ->
                pairs
                |> List.iter (fun (source, target) ->
                    let sourceDatabase, sourceTable = splitQualified defaultDatabase source
                    let targetDatabase, targetTable = splitQualified defaultDatabase target
                    invalidateAutoIncrementCounter store sourceDatabase sourceTable
                    invalidateAutoIncrementCounter store targetDatabase targetTable)

                catalog, ()))

/// One column's value for one row being inserted, threaded through
/// `processRow`'s fold: the column's final coerced value, the updated
/// AUTO_INCREMENT counter, and the id assigned to this row's AUTO_INCREMENT
/// column (if any) paired with whether `nextAutoId` generated it or it was
/// supplied explicitly. The omitted-column set lets the executor distinguish
/// a functional default from an explicitly supplied NULL before triggers run.
let private generatesAutoValue
    (mode: TemporalCoercionMode)
    (generateAutoOnZero: bool)
    (column: ColumnDef)
    (value: Value)
    =
    match value with
    | VNull -> true
    | _ when not generateAutoOnZero -> false
    | _ ->
        match Diagnostics.suppress (fun () -> coerceStoredValueWithMode mode column value) with
        | Ok(VInt 0L)
        | Ok(VUInt 0UL) -> true
        | _ -> false

let private autoIncrementCounter (store: Store) dbName tableName minimum =
    let key = lockNamespaceKey dbName tableName

    store.AutoIncrementCounters.GetOrAdd(
        key,
        fun _ ->
            { SyncRoot = obj ()
              NextValue = minimum }
    )

let private reserveAutoIncrementRange store dbName tableName minimum count =
    if count = 0L then
        minimum, minimum
    else
        let counter = autoIncrementCounter store dbName tableName minimum

        lock counter.SyncRoot (fun () ->
            let first = max minimum counter.NextValue
            let next = first + count
            counter.NextValue <- next
            first, next)

let private advanceAutoIncrementCounter store dbName tableName nextValue =
    let counter = autoIncrementCounter store dbName tableName nextValue
    lock counter.SyncRoot (fun () -> counter.NextValue <- max counter.NextValue nextValue)

let private generatedAutoValueCount
    mode
    generateAutoOnZero
    (table: Table)
    (indices: int list)
    (deferred: Set<int>)
    (rows: Value list list)
    =
    match table.Columns |> List.tryFindIndex _.AutoIncrement with
    | None -> 0L
    | Some autoIndex ->
        let valueIndex = indices |> List.tryFindIndex ((=) autoIndex)
        let column = table.Columns.[autoIndex]

        rows
        |> List.sumBy (fun values ->
            match valueIndex with
            | None -> 1L
            | Some index when index < values.Length && not (Set.contains autoIndex deferred) ->
                if generatesAutoValue mode generateAutoOnZero column values.[index] then 1L else 0L
            | Some _ -> 1L)

let private processRowWithAutoPolicy
    (deferGeneratedId: bool)
    (mode: TemporalCoercionMode)
    (generateAutoOnZero: bool)
    (nextAutoId: int64)
    (rawRow: Value option list)
    (columns: ColumnDef list)
    (deferred: Set<int>)
    : Result<Value list * int64 * (bool * int64) option * Set<int>, StorageError> =
    let nextAfterExplicit current value =
        if value = Int64.MaxValue then Int64.MaxValue else max current (value + 1L)

    let generate valuesRev =
        if deferGeneratedId then
            Ok(VInt 0L :: valuesRev, nextAutoId, Some(true, 0L))
        else
            Ok(VInt nextAutoId :: valuesRev, nextAutoId + 1L, Some(true, nextAutoId))

    let step acc (index: int, col: ColumnDef, provided: Value option) =
        match acc with
        | Error e -> Error e
        | Ok(valuesRev, nextAutoId, assignedId) ->
            let isDeferred = provided.IsNone && Set.contains index deferred
            let missingRequired =
                provided.IsNone
                && col.Default.IsNone
                && col.Generated.IsNone
                && not col.Nullable
                && not col.AutoIncrement

            let pending =
                if isDeferred then
                    match col.Default with
                    | Some _ -> Ok(evalDefaultWithMode mode col)
                    | None -> implicitZeroSeed col
                elif missingRequired && not mode.Strict then
                    Diagnostics.warning 1364 (sprintf "Field '%s' doesn't have a default value" col.Name)
                    implicitZeroSeed col
                elif missingRequired then
                    Error(ExpressionError(1364, sprintf "Field '%s' doesn't have a default value" col.Name))
                else
                    Ok(provided |> Option.defaultValue (evalDefaultWithMode mode col))

            match pending with
            | Error error -> Error error
            | Ok pending when col.AutoIncrement && not isDeferred ->
                if generatesAutoValue mode generateAutoOnZero col pending then
                    generate valuesRev
                else
                    match coerceStoredValueWithMode mode col pending with
                    | Error e -> Error e
                    | Ok(VInt i) -> Ok(VInt i :: valuesRev, nextAfterExplicit nextAutoId i, Some(false, i))
                    | Ok(VUInt value) when value <= uint64 Int64.MaxValue ->
                        let id = int64 value
                        Ok(VUInt value :: valuesRev, nextAfterExplicit nextAutoId id, Some(false, id))
                    | Ok _ -> Error(InvalidValueForColumn(col.Name, "auto_increment"))
            | Ok pending when provided.IsNone && (match col.Default with Some(DExpression _) -> true | _ -> false) ->
                Ok(pending :: valuesRev, nextAutoId, assignedId)
            | Ok pending ->
                coerceAndCheck mode col pending
                |> Result.map (fun value -> value :: valuesRev, nextAutoId, assignedId)

    List.zip columns rawRow
    |> List.mapi (fun index (column, provided) -> index, column, provided)
    |> List.fold step (Ok([], nextAutoId, None))
    |> Result.map (fun (valuesRev, nextAutoId, assignedId) ->
        let omitted = rawRow |> List.indexed |> List.choose (fun (index, value) -> if value.IsNone then Some index else None) |> Set.ofList
        List.rev valuesRev, nextAutoId, assignedId, omitted)

let private processRow = processRowWithAutoPolicy false

type internal UpsertInput =
    | ValuesBatch of count: int64
    | SelectedRows

type internal CheckedUpsertReservation =
    { Allocate: int64 -> int64
      CountCandidate: unit -> unit
      Contains: int64 -> bool
      Upper: unit -> int64 }

let private checkedUpsertReservation store database (table: Table) input =
    let reserve = reserveAutoIncrementRange store database table.OriginalName
    let mutable range = None
    let mutable requestSize =
        match input with
        | ValuesBatch count -> count
        | SelectedRows -> 1L

    let mutable nextDefaultSize = 2L
    let mutable remainingAttempts = 0L

    let allocate minimum =
        match range with
        | Some(first, upper) when minimum < upper -> max first minimum
        | _ ->
            // An explicit ID can end the interval while InnoDB still has attempts left in its budget.
            let size = if remainingAttempts > 0L then remainingAttempts else requestSize
            let first, upper = reserve minimum size
            range <- Some(first, upper)
            remainingAttempts <- size
            requestSize <- nextDefaultSize
            // MySQL doubles each default request, up to 2^16 - 1.
            nextDefaultSize <- min 65535L (nextDefaultSize * 2L)
            first

    { Allocate = allocate
      CountCandidate = fun () -> remainingAttempts <- max 0L (remainingAttempts - 1L)
      Contains = fun id -> range |> Option.exists (fun (first, upper) -> id >= first && id < upper)
      Upper = fun () -> range |> Option.map snd |> Option.defaultValue table.NextAutoId }

/// CHECK OPTION sees the row before the engine generates its auto-increment ID.
let private prepareCheckedUpsertRow mode generateAutoOnZero next raw (table: Table) autoIndex reservation prepare finish =
    processRowWithAutoPolicy true mode generateAutoOnZero next raw table.Columns Set.empty
    |> Result.bind (fun (values, nextId, assigned, omitted) ->
        prepare omitted (Array.ofList values)
        |> Result.bind (fun (candidate: Value[]) ->
            match assigned with
            | Some(true, _) ->
                let id = reservation.Allocate nextId
                candidate.[autoIndex] <- VInt id
                let next = if id = Int64.MaxValue then id else id + 1L
                finish candidate |> Result.map (fun row -> row, next, Some(true, id))
            | _ -> Ok(candidate, nextId, assigned))
        |> Result.map (fun prepared ->
            reservation.CountCandidate()
            prepared))

let private finalizePreparedAutoValue
    (mode: TemporalCoercionMode)
    (generateAutoOnZero: bool)
    (table: Table)
    (deferred: Set<int>)
    (before: Value[])
    (candidate: Value[])
    (nextAutoId: int64)
    (assigned: (bool * int64) option)
    =
    match table.Columns |> List.tryFindIndex _.AutoIncrement with
    | None -> nextAutoId, assigned, false
    | Some index when not (Set.contains index deferred) && before.[index] = candidate.[index] -> nextAutoId, assigned, false
    | Some index ->
        let column = table.Columns.[index]

        if generatesAutoValue mode generateAutoOnZero column candidate.[index] then
            candidate.[index] <- VInt nextAutoId
            (if nextAutoId = Int64.MaxValue then Int64.MaxValue else nextAutoId + 1L), Some(true, nextAutoId), true
        else
            let explicitValue =
                match candidate.[index] with
                | VInt value -> Some value
                | VUInt value when value <= uint64 Int64.MaxValue -> Some(int64 value)
                | _ -> None

            match explicitValue with
            | Some value ->
                let next = if value = Int64.MaxValue then Int64.MaxValue else max nextAutoId (value + 1L)
                next, Some(false, value), false
            | None -> nextAutoId, assigned, false

/// Resolves `columns` (the explicit column list, or `None` for "all columns
/// in table order") to indices against `table`.
let private resolveInsertColumns (table: Table) (columns: string list option) : Result<int list, StorageError> =
    match columns with
    // A bare `INSERT INTO t VALUES (...)` still accepts a non-DEFAULT
    // value in a generated column's slot and recomputes over it. MySQL accepts
    // only DEFAULT there.
    | None -> Ok [ 0 .. table.Columns.Length - 1 ]
    | Some names -> names |> traverse (resolveAssignableColumn table.Columns table.OriginalName)

let private alignInsertValues
    (columns: ColumnDef list)
    (indices: int list)
    (values: Value list)
    : Result<Value option list, StorageError> =
    if sameLength indices values then
        let supplied = List.zip indices values |> Map.ofList
        columns |> List.mapi (fun index _ -> Map.tryFind index supplied) |> Ok
    else
        Error(ColumnCountMismatch(List.length indices, List.length values))

type internal PreparedInsertCandidate =
    { Values: Value[]
      NextAutoId: int64
      AssignedAutoId: (bool * int64) option }

    member this.GeneratedId =
        match this.AssignedAutoId with
        | Some(true, value) -> Some value
        | _ -> None

let internal trackAutoIncrementAssignment assigned firstGenerated lastExplicit =
    match assigned with
    | Some(true, value) -> Option.orElse (Some value) firstGenerated, lastExplicit
    | Some(false, value) -> firstGenerated, Some value
    | None -> firstGenerated, lastExplicit

// IGNORE converts the incoming row before key lookup. Skipping a failed
// row here would also skip a matching ON DUPLICATE KEY UPDATE.
let private insertCoercionMode store ignoreErrors =
    let mode = temporalCoercionMode store
    if ignoreErrors then { mode with Strict = false } else mode

/// Builds one insert candidate without publishing it.
let internal prepareInsertCandidate
    (mode: TemporalCoercionMode)
    (store: Store)
    (dbName: string)
    (tableName: string)
    (columns: string list option)
    (values: Value list)
    (deferred: Set<int>)
    (prepare: Set<int> -> Value[] -> Result<Value[], StorageError>)
    (finish: Value[] -> Result<Value[], StorageError>)
    : Result<PreparedInsertCandidate, StorageError> =
    match tableAt store dbName tableName with
    | None -> Error(NoSuchTable(dbName, tableName))
    | Some table ->
        resolveInsertColumns table columns
        |> Result.bind (fun indices ->
            alignInsertValues table.Columns indices values
            |> Result.bind (fun raw ->
                let generateAutoOnZero = not store.ExecutionSettings.SqlMode.NoAutoValueOnZero
                let reservationCount = generatedAutoValueCount mode generateAutoOnZero table indices deferred [ values ]
                let firstReserved, reservedNext =
                    reserveAutoIncrementRange store dbName tableName table.NextAutoId reservationCount

                processRow
                    mode
                    generateAutoOnZero
                    firstReserved
                    raw
                    table.Columns
                    deferred
                |> Result.bind (fun (processed, nextAutoId, assignedAutoId, omitted) ->
                    let processed = Array.ofList processed
                    let before = Array.copy processed

                    prepare omitted processed
                    |> Result.bind (fun candidate ->
                        let nextAutoId, assignedAutoId, candidateChanged =
                            finalizePreparedAutoValue
                                mode
                                generateAutoOnZero
                                table
                                deferred
                                before
                                candidate
                                nextAutoId
                                assignedAutoId

                        (if candidateChanged then finish candidate else Ok candidate)
                        |> Result.map (fun candidate ->
                            let nextAutoId = max nextAutoId reservedNext
                            advanceAutoIncrementCounter store dbName tableName nextAutoId

                            { Values = candidate
                              NextAutoId = nextAutoId
                              AssignedAutoId = assignedAutoId })))))

type internal PreparedCheckedUpsert =
    { Candidate: PreparedInsertCandidate
      NextId: int64
      Reservation: CheckedUpsertReservation
      SetCursor: int64 -> unit }

/// Prepare one candidate against a statement-wide AUTO_INCREMENT reservation.
let private reservedUpsertPreparation mode store dbName tableName columns input prepare finish =
    match tableAt store dbName tableName with
    | None -> Error(NoSuchTable(dbName, tableName))
    | Some table ->
        match table.Columns |> List.tryFindIndex _.AutoIncrement with
        | None -> Error(ExpressionError(1105, "Reserved upsert requires an AUTO_INCREMENT column"))
        | Some autoIndex ->
            resolveInsertColumns table columns
            |> Result.map (fun indices ->
                let generateAutoOnZero = not store.ExecutionSettings.SqlMode.NoAutoValueOnZero
                let reservation = checkedUpsertReservation store dbName table input
                let mutable next = table.NextAutoId
                let setCursor id = next <- id
                fun values ->
                    alignInsertValues table.Columns indices values
                    |> Result.bind (fun raw -> prepareCheckedUpsertRow mode generateAutoOnZero next raw table autoIndex reservation prepare finish)
                    |> Result.map (fun (candidate, nextId, assigned) ->
                        next <- nextId
                        let nextAutoId = max nextId (reservation.Upper())
                        advanceAutoIncrementCounter store dbName tableName nextAutoId
                        { Candidate = { Values = candidate; NextAutoId = nextAutoId; AssignedAutoId = assigned }
                          NextId = nextId
                          Reservation = reservation
                          SetCursor = setCursor }))

type internal ReplacementPlan =
    | RetainRow of RowId * Value[]
    | DisplaceRows of (RowId * Value[]) list

let private replacementPlan store dbName tableName (table: Table) candidate canKeep =
    let matches =
        uniqueKeyGroups table
        |> List.choose (fun group ->
            encodeUniqueKey table.Columns group candidate
            |> Option.bind (fun key ->
                Map.tryFind group.Name table.UniqueIndex
                |> Option.bind (Map.tryFind key)
                |> Option.map (fun rowId -> rowId, group.Name)))
    let conflicts = matches |> List.distinctBy fst
    let unavailable = lazy (duplicateReadIsUnavailable store dbName tableName table)
    if conflicts |> List.exists (fun (_, name) -> unavailable.Value name) then Error duplicateReadError
    else
        let lastUnique name =
            indexesInKeyOrder table
            |> List.tryFindBack _.Unique
            |> Option.exists (fun key -> key.Name = name)
        // Earlier unique keys still require a delete, even if several keys
        // conflict with the very same row.
        match matches with
        | [ rowId, name ] when lastUnique name && canKeep () ->
            Ok(RetainRow(rowId, table.RowsArray.[rowId]))
        | _ ->
            conflicts |> List.map (fun (rowId, _) -> rowId, table.RowsArray.[rowId]) |> DisplaceRows |> Ok

let internal preparedReplacementPlan store dbName tableName candidate hasDeleteTriggers =
    match tableAt store dbName tableName with
    | None -> Error(NoSuchTable(dbName, tableName))
    | Some table ->
        let canKeep () =
            not hasDeleteTriggers && (referencingForeignKeys store.Catalog (tableAddress dbName tableName)).IsEmpty
        replacementPlan store dbName tableName table candidate canKeep

/// The result of an insert-family statement, including rows needed by WAL
/// events and AFTER INSERT triggers. MySQL's OK packet reports the first
/// generated AUTO_INCREMENT value, or the last explicitly supplied value
/// when none was generated; `LAST_INSERT_ID()` changes only for the former.
type InsertOutcome =
    { LastInsertId: int64
      GeneratedId: int64 option
      Affected: int
      InsertedRows: Value[] list
      IgnoredErrors: StorageError list }

type private InsertBatchState =
    { AcceptedRev: Value[] list
      IgnoredErrorsRev: StorageError list
      NextAutoId: int64
      FirstGeneratedId: int64 option
      LastExplicitId: int64 option
      UniqueIndex: Map<string, Map<string, RowId>>
      SecondaryIndex: Map<string, Map<string, Set<RowId>>>
      SecondaryOrder: SecondaryOrder }

/// Validates rows against indexes updated by earlier candidates in the same
/// batch. `INSERT IGNORE` skips constraint failures, but malformed row shapes
/// remain statement errors.
let private insertCore
    (store: Store)
    (catalog: Catalog)
    (dbName: string)
    (checkFks: bool)
    (mode: TemporalCoercionMode)
    (generateAutoOnZero: bool)
    (ignoreErrors: bool)
    (db: Database)
    (tableKey: string)
    (rowsIn: Value list list)
    (idxs: int list)
    (deferred: Set<int>)
    (prepare: int -> Set<int> -> Value[] -> Result<Value[], StorageError>)
    (finish: int -> Value[] -> Result<Value[], StorageError>)
    : Result<Database * InsertOutcome, StorageError> =
    let table = Map.find tableKey db
    let uniqueGroups = uniqueKeyGroups table
    let secondaryGroups = secondaryKeyGroups table

    let reservationCount = generatedAutoValueCount mode generateAutoOnZero table idxs deferred rowsIn
    let firstReserved, reservedAutoNext =
        reserveAutoIncrementRange store dbName table.OriginalName table.NextAutoId reservationCount

    let childAddress = tableAddress dbName tableKey
    let isSelfReference foreignKey = referencedTableAddress dbName foreignKey = childAddress

    // Self-references need a mutable lookup to see earlier accepted rows.
    // Other references reuse the parent's maintained unique index when available.
    let foreignKeyLookups =
        if not checkFks then
            Map.empty
        else
            table.ForeignKeys
            |> List.choose (fun foreignKey ->
                match
                    foreignKey.Columns |> traverse (resolveColumn table.Columns),
                    tryForeignKeyParent catalog dbName db foreignKey
                with
                | Ok childIndices, Some parent ->
                    match foreignKey.RefColumns |> traverse (resolveColumn parent.Columns) with
                    | Ok parentIndices
                        when not (
                            List.zip childIndices parentIndices
                            |> List.exists (fun (childIndex, parentIndex) ->
                                foreignKeyNeedsRowComparison table.Columns.[childIndex] parent.Columns.[parentIndex])
                        ) ->
                        let isSelf = isSelfReference foreignKey
                        let selfParentIndices = if isSelf then Some parentIndices else None

                        let source =
                            if isSelf then
                                Mutable(constraintLookup parent.Columns parentIndices parent.RowsArray)
                            else
                                match parentUniqueIndex parent parentIndices with
                                | Some idx -> Fixed idx
                                | None -> Mutable(constraintLookup parent.Columns parentIndices parent.RowsArray)

                        Some(foreignKey.Name, (childIndices, selfParentIndices, source))
                    | _ -> None
                | _ -> None)
            |> Map.ofList

    let hasUnacceleratedSelfForeignKey =
        table.ForeignKeys
        |> List.exists (fun foreignKey ->
            isSelfReference foreignKey
            && not (foreignKeyLookups |> Map.containsKey foreignKey.Name))

    let rows = table.RowsArray.ToBuilder()

    // Only unique keys are read while the batch runs. An index expression
    // reports its diagnostics against the row being inserted, so it cannot wait.
    let indexesTogether =
        rowsIn |> List.truncate 2 |> List.length > 1
        && uniqueGroups @ secondaryGroups |> List.forall (fun group -> group.Transforms |> List.forall Option.isNone)

    let acceptedIds = ResizeArray<RowId * Value[]>()
    let step rowNumber stateResult (rowValues: Value list) =
        stateResult
        |> Result.bind (fun state ->
            alignInsertValues table.Columns idxs rowValues
            |> Result.bind (fun rawRow ->
                let rowResult =
                    processRow mode generateAutoOnZero state.NextAutoId rawRow table.Columns deferred
                    |> Result.bind (fun (finalValues, nextAutoId', assigned, omitted) ->
                        let candidate = Array.ofList finalValues
                        let before = Array.copy candidate

                        prepare rowNumber omitted candidate
                        |> Result.bind (fun candidate ->
                            let nextAutoId', assigned, candidateChanged =
                                finalizePreparedAutoValue
                                    mode
                                    generateAutoOnZero
                                    table
                                    deferred
                                    before
                                    candidate
                                    nextAutoId'
                                    assigned

                            (if candidateChanged then finish rowNumber candidate else Ok candidate)
                            |> Result.bind (fun candidate ->
                                // Each accepted candidate extends the running map,
                                // avoiding a full row scan for every unique key.
                                let uniqueCollision =
                                    uniqueGroups
                                    |> List.tryPick (fun group ->
                                        match encodeUniqueKey table.Columns group candidate with
                                        | Some key when Map.find group.Name state.UniqueIndex |> Map.containsKey key ->
                                            Some(DuplicateKey(table.OriginalName, group.Name, formatDuplicateUniqueValue table.Columns group candidate))
                                        | _ -> None)

                                match uniqueCollision with
                                | Some e -> Error e
                                | None ->
                                    if checkFks then
                                        // An unindexed self-reference needs earlier
                                        // rows from this INSERT overlaid in source order.
                                        let dbView =
                                            if hasUnacceleratedSelfForeignKey && not state.AcceptedRev.IsEmpty then
                                                Map.add
                                                    tableKey
                                                    { table with
                                                        RowsArray = table.RowsArray.AddRange(List.rev state.AcceptedRev) }
                                                    db
                                            else
                                                db

                                        let checkOneForeignKey (foreignKey: ForeignKeyDef) =
                                            match Map.tryFind foreignKey.Name foreignKeyLookups with
                                            | Some(childIndices, selfParentIndices, parentKeys) ->
                                                match encodeConstraintKey table.Columns childIndices candidate with
                                                | None -> Ok()
                                                | Some key when
                                                    parentKeySourceContains key parentKeys
                                                    || (selfParentIndices
                                                        |> Option.bind (fun indices -> encodeConstraintKey table.Columns indices candidate)
                                                        |> Option.contains key) -> Ok()
                                                | Some _ -> Error(ForeignKeyParentMissing(dbName, table.OriginalName, foreignKey))
                                            | None -> checkFkParent catalog dbName dbView table candidate foreignKey

                                        table.ForeignKeys
                                        |> traverse checkOneForeignKey
                                        |> Result.map (fun _ -> candidate, nextAutoId', assigned)
                                    else
                                        Ok(candidate, nextAutoId', assigned))))

                match rowResult with
                | Ok(candidate, nextAutoId', assigned) ->
                    let firstGeneratedId, lastExplicitId =
                        trackAutoIncrementAssignment
                            assigned
                            state.FirstGeneratedId
                            state.LastExplicitId

                    for KeyValue(_, (_, selfParentIndices, lookup)) in foreignKeyLookups do
                        selfParentIndices
                        |> Option.bind (fun indices -> encodeConstraintKey table.Columns indices candidate)
                        |> Option.iter (fun key -> parentKeySourceAdd key lookup)

                    let rowId = rows.Add candidate
                    let uniqueIndex, secondaryIndex, secondaryOrder =
                        if indexesTogether then
                            reindexUniqueRow table.Columns uniqueGroups None (Some(rowId, candidate)) state.UniqueIndex,
                            state.SecondaryIndex,
                            state.SecondaryOrder
                        else
                            reindexRow
                                table.Columns
                                uniqueGroups
                                secondaryGroups
                                None
                                (Some(rowId, candidate))
                                state.UniqueIndex
                                state.SecondaryIndex
                                state.SecondaryOrder

                    if indexesTogether then acceptedIds.Add(rowId, candidate)

                    Ok
                        { state with
                            AcceptedRev = candidate :: state.AcceptedRev
                            NextAutoId = nextAutoId'
                            FirstGeneratedId = firstGeneratedId
                            LastExplicitId = lastExplicitId
                            UniqueIndex = uniqueIndex
                            SecondaryIndex = secondaryIndex
                            SecondaryOrder = secondaryOrder }
                | Error error when ignoreErrors ->
                    Ok { state with IgnoredErrorsRev = error :: state.IgnoredErrorsRev }
                | Error e -> Error e))

    rowsIn
    |> List.indexed
    |> List.fold
        (fun state (rowNumber, rowValues) ->
            Diagnostics.withRowNumber (rowNumber + 1) (fun () -> step rowNumber state rowValues))
        (Ok
            { AcceptedRev = []
              IgnoredErrorsRev = []
              NextAutoId = firstReserved
              FirstGeneratedId = None
              LastExplicitId = None
              UniqueIndex = table.UniqueIndex
              SecondaryIndex = table.SecondaryIndex
              SecondaryOrder = table.SecondaryOrder })
    |> Result.map (fun state ->
        let accepted = List.rev state.AcceptedRev
        let firstAssigned = Option.orElse state.LastExplicitId state.FirstGeneratedId
        let nextAutoId = max state.NextAutoId reservedAutoNext
        let ignoredErrors = List.rev state.IgnoredErrorsRev

        let secondaryIndex, secondaryOrder =
            if indexesTogether then
                indexAddedRows table.Columns uniqueGroups secondaryGroups (List.ofSeq acceptedIds) state.SecondaryIndex state.SecondaryOrder
            else
                state.SecondaryIndex, state.SecondaryOrder

        advanceAutoIncrementCounter store dbName table.OriginalName nextAutoId
        let table' =
            publishRows table
                { table with
                    RowsArray = rows.DrainToImmutable()
                    NextAutoId = nextAutoId
                    UniqueIndex = state.UniqueIndex
                    SecondaryIndex = secondaryIndex
                    SecondaryOrder = secondaryOrder }

        Map.add tableKey table' db,
        { LastInsertId = Option.defaultValue 0L firstAssigned
          GeneratedId = state.FirstGeneratedId
          Affected = List.length accepted
          InsertedRows = accepted
          IgnoredErrors = ignoredErrors })

/// Publishes rows after applying defaults, generated values, constraints, and
/// optional statement callbacks.
let private insertRowsPreparedCore
    (ignoreErrors: bool)
    (deferred: Set<int>)
    (prepare: int -> Set<int> -> Value[] -> Result<Value[], StorageError>)
    (finish: int -> Value[] -> Result<Value[], StorageError>)
    (store: Store)
    (dbName: string)
    (tableName: string)
    (columns: string list option)
    (rowsIn: Value list list)
    : Result<InsertOutcome, StorageError> =
    let key = normalizeTableName tableName

    let publish () =
        withReferentialCatalogPublishing
            store
            dbName
            SharedAccess
            (fun outcome ->
                if outcome.InsertedRows.IsEmpty then
                    []
                else
                    [ RowsInserted(dbName, tableName, outcome.InsertedRows) ])
            (fun catalog db ->
                virtualWriteGuard store dbName tableName
                |> Result.bind (fun () -> tryGetTable dbName db tableName)
                |> Result.bind (fun table ->
                    resolveInsertColumns table columns
                    |> Result.bind (fun indices ->
                        insertCore
                            store
                            catalog
                            dbName
                            store.ForeignKeyChecks
                            (insertCoercionMode store ignoreErrors)
                            (not store.ExecutionSettings.SqlMode.NoAutoValueOnZero)
                            ignoreErrors
                            db
                            key
                            rowsIn
                            indices
                            deferred
                            prepare
                            finish
                        |> Result.map (fun (database, result) -> setCatalogDatabase dbName database catalog, result))))

    let insert () =
        captureIndexExpressionError (fun () ->
            match tryInsertLockTargets store dbName tableName columns (rowsIn |> List.map (List.map Some)) with
            | Some targets when not rowsIn.IsEmpty ->
                withInsertLocks store dbName tableName targets.RowIds targets.Keys publish
            | _ -> publish ())

    withPermissiveIndexExpressions ignoreErrors insert

let insertRows
    (store: Store)
    (dbName: string)
    (tableName: string)
    (columns: string list option)
    (rowsIn: Value list list)
    : Result<InsertOutcome, StorageError> =
    insertRowsPreparedCore false Set.empty (fun _ _ row -> Ok row) (fun _ row -> Ok row) store dbName tableName columns rowsIn

let insertRowsPrepared
    (store: Store)
    (dbName: string)
    (tableName: string)
    (columns: string list option)
    (rowsIn: Value list list)
    (prepare: Set<int> -> Value[] -> Result<Value[], StorageError>)
    (finish: Value[] -> Result<Value[], StorageError>)
    : Result<InsertOutcome, StorageError> =
    insertRowsPreparedCore false Set.empty (fun _ omitted row -> prepare omitted row) (fun _ row -> finish row) store dbName tableName columns rowsIn

let internal insertRowsPreparedWithOrdinal
    (store: Store)
    (dbName: string)
    (tableName: string)
    (columns: string list option)
    (rowsIn: Value list list)
    (deferred: Set<int>)
    (prepare: int -> Set<int> -> Value[] -> Result<Value[], StorageError>)
    (finish: int -> Value[] -> Result<Value[], StorageError>)
    : Result<InsertOutcome, StorageError> =
    insertRowsPreparedCore false deferred prepare finish store dbName tableName columns rowsIn

// A retained row preserves its identity in the secondary indexes and WAL.
// Both prepared and direct replacements must make the same index changes.
let private writeInsertCandidate dbName tableName (table: Table) nextAutoId retained candidate =
    let rowId, rows, event =
        match retained with
        | Some(rowId, existing) ->
            let change = { RowId = rowId; Before = existing; After = candidate }
            let event =
                if existing = candidate then None
                else Some(RowsUpdatedById(dbName, tableName, [ change ]))
            rowId, table.RowsArray.SetItem(rowId, candidate), event
        | None ->
            let rowId, rows = table.RowsArray.Append candidate
            rowId, rows, Some(RowsInserted(dbName, tableName, [ candidate ]))

    let uniqueIndex, secondaryIndex, secondaryOrder =
        reindexRow
            table.Columns
            (uniqueKeyGroups table)
            (secondaryKeyGroups table)
            retained
            (Some(rowId, candidate))
            table.UniqueIndex
            table.SecondaryIndex
            table.SecondaryOrder
    { table with
        RowsArray = rows
        NextAutoId = nextAutoId
        UniqueIndex = uniqueIndex
        SecondaryIndex = secondaryIndex
        SecondaryOrder = secondaryOrder }, event

let private insertWeight = function
    | Some(RowsUpdatedById _) -> 2
    | _ -> 1

/// Publishes a candidate returned by `prepareInsertCandidate` without
/// repeating defaults, generated expressions, or BEFORE triggers.
let private insertPreparedCandidateCore
    retained
    (store: Store)
    (dbName: string)
    (tableName: string)
    (prepared: PreparedInsertCandidate)
    : Result<InsertOutcome, StorageError> =
    let tableKey = normalizeTableName tableName

    withReferentialCatalogPublishing
        store
        dbName
        SharedAccess
        Option.toList
        (fun catalog db ->
            virtualWriteGuard store dbName tableName
            |> Result.bind (fun () -> tryGetTable dbName db tableName)
            |> Result.bind (fun table ->
                let collision =
                    uniqueKeyGroups table
                    |> List.tryPick (fun group ->
                        encodeUniqueKey table.Columns group prepared.Values
                        |> Option.bind (fun key ->
                            Map.tryFind group.Name table.UniqueIndex
                            |> Option.bind (Map.tryFind key)
                            |> Option.filter (fun id -> retained |> Option.forall (fst >> (<>) id))
                            |> Option.map (fun _ ->
                                DuplicateKey(table.OriginalName, group.Name, formatDuplicateUniqueValue table.Columns group prepared.Values))))

                match collision with
                | Some error -> Error error
                | None ->
                    let candidateTable, event =
                        writeInsertCandidate dbName tableName table (max table.NextAutoId prepared.NextAutoId) retained prepared.Values
                    let candidateDatabase = Map.add tableKey candidateTable db
                    checkFkParents catalog dbName candidateDatabase table None prepared.Values
                    |> Result.map (fun () ->
                        let updated = publishRows table candidateTable
                        setCatalogDatabase dbName (Map.add tableKey updated db) catalog, event)))
    |> Result.map (fun event ->
        let lastInsertId =
            match prepared.AssignedAutoId with
            | Some(_, value) -> value
            | None -> 0L

        { LastInsertId = lastInsertId
          GeneratedId = prepared.GeneratedId
          Affected = insertWeight event
          InsertedRows = [ prepared.Values ]
          IgnoredErrors = [] })

let internal insertPreparedCandidate store dbName tableName prepared =
    withInsertLocks store dbName tableName [] [] (fun () ->
        insertPreparedCandidateCore None store dbName tableName prepared)

let internal replacePreparedRow store dbName tableName existing prepared =
    withInsertLocks store dbName tableName [] [] (fun () ->
        insertPreparedCandidateCore (Some existing) store dbName tableName prepared)

let internal insertPreparedRowsWithOrdinal
    (ignoreErrors: bool)
    (store: Store)
    (dbName: string)
    (tableName: string)
    (columns: string list option)
    (rowsIn: Value list list)
    (deferred: Set<int>)
    (prepare: int -> Set<int> -> Value[] -> Result<Value[], StorageError>)
    (finish: int -> Value[] -> Result<Value[], StorageError>)
    : Result<InsertOutcome, StorageError> =
    let mode = insertCoercionMode store ignoreErrors
    let prepareOne (ordinal, values) =
        prepareInsertCandidate
            mode
            store
            dbName
            tableName
            columns
            values
            deferred
            (prepare ordinal)
            (finish ordinal)

    let serialStep state (ordinal, values) =
        state
        |> Result.bind (fun (firstGenerated, lastExplicit, affected, inserted, ignored) ->
            match prepareOne (ordinal, values) with
            | Error(ColumnCountMismatch _ as error) -> Error error
            | Error error when ignoreErrors -> Ok(firstGenerated, lastExplicit, affected, inserted, error :: ignored)
            | Error error -> Error error
            | Ok candidate ->
                acquirePreparedInsertWriteTargets store dbName tableName [ candidate.Values ]

                match
                    withPermissiveIndexExpressions ignoreErrors (fun () ->
                        insertPreparedCandidate store dbName tableName candidate)
                with
                | Error error when ignoreErrors -> Ok(firstGenerated, lastExplicit, affected, inserted, error :: ignored)
                | Error error -> Error error
                | Ok outcome ->
                    let firstGenerated = Option.orElse firstGenerated outcome.GeneratedId
                    let lastExplicit =
                        match candidate.AssignedAutoId with
                        | Some(false, value) -> Some value
                        | _ -> lastExplicit

                    Ok(
                        firstGenerated,
                        lastExplicit,
                        affected + outcome.Affected,
                        outcome.InsertedRows |> List.fold (fun acc row -> row :: acc) inserted,
                        ignored
                    ))

    if ignoreErrors then
        rowsIn
        |> List.indexed
        |> List.fold
            (fun state indexed ->
                Diagnostics.withRowNumber (fst indexed + 1) (fun () -> serialStep state indexed))
            (Ok(None, None, 0, [], []))
        |> Result.map (fun (firstGenerated, lastExplicit, affected, inserted, ignored) ->
            { LastInsertId = Option.defaultValue 0L (Option.orElse firstGenerated lastExplicit)
              GeneratedId = firstGenerated
              Affected = affected
              InsertedRows = List.rev inserted
              IgnoredErrors = List.rev ignored })
    else
        rowsIn
        |> List.indexed
        |> traverse (fun indexed ->
            Diagnostics.withRowNumber (fst indexed + 1) (fun () -> prepareOne indexed))
        |> Result.bind (fun prepared ->
            let candidates = prepared |> List.map _.Values
            acquirePreparedInsertWriteTargets store dbName tableName candidates

            insertRowsPreparedCore
                false
                Set.empty
                (fun _ _ row -> Ok row)
                (fun _ row -> Ok row)
                store
                dbName
                tableName
                None
                (candidates |> List.map Array.toList)
            |> Result.map (fun outcome ->
                let generatedId =
                    prepared
                    |> List.tryPick _.GeneratedId

                { outcome with
                    LastInsertId = Option.defaultValue outcome.LastInsertId generatedId
                    GeneratedId = generatedId }))

/// `INSERT IGNORE`: as `insertRows`, but a row that would violate NOT
/// NULL/unique/foreign-key constraints is skipped instead of failing the
/// statement — MySQL downgrades the error to a warning per row. The
/// returned affected count is only the rows actually inserted;
/// `lastInsertId`/`generatedId` follow the same rule as `insertRows` (`None`
/// if every row was skipped or none generated an id).
let insertRowsIgnore
    (store: Store)
    (dbName: string)
    (tableName: string)
    (columns: string list option)
    (rowsIn: Value list list)
    : Result<InsertOutcome, StorageError> =
    insertRowsPreparedCore true Set.empty (fun _ _ row -> Ok row) (fun _ row -> Ok row) store dbName tableName columns rowsIn

let insertRowsIgnorePrepared
    (store: Store)
    (dbName: string)
    (tableName: string)
    (columns: string list option)
    (rowsIn: Value list list)
    (prepare: Set<int> -> Value[] -> Result<Value[], StorageError>)
    (finish: Value[] -> Result<Value[], StorageError>)
    : Result<InsertOutcome, StorageError> =
    insertRowsPreparedCore true Set.empty (fun _ omitted row -> prepare omitted row) (fun _ row -> finish row) store dbName tableName columns rowsIn

let internal insertRowsIgnorePreparedWithOrdinal
    (store: Store)
    (dbName: string)
    (tableName: string)
    (columns: string list option)
    (rowsIn: Value list list)
    (deferred: Set<int>)
    (prepare: int -> Set<int> -> Value[] -> Result<Value[], StorageError>)
    (finish: int -> Value[] -> Result<Value[], StorageError>)
    : Result<InsertOutcome, StorageError> =
    insertRowsPreparedCore true deferred prepare finish store dbName tableName columns rowsIn

let private referencingForeignKeysInDatabase (db: Database) (parentKey: string) : (string * ForeignKeyDef) list =
    db
    |> Map.toList
    |> List.collect (fun (childKey, childTbl) ->
        childTbl.ForeignKeys
        |> List.filter (fun fk -> fk.RefDatabase.IsNone && normalizeTableName fk.RefTable = parentKey)
        |> List.map (fun fk -> childKey, fk))

/// Finds the child rows that reference any of `parentRows`, in row-store
/// order. Columns stored alike share one key encoding, so the child's index
/// or one hashed scan answers; other pairs compare each row by type.
let private referencingChildRows
    (child: Table)
    (parentColumns: ColumnDef list)
    (columnPairs: (int * int) list)
    (parentRows: Value[] list)
    : (RowId * Value[]) list =
    let childIndices = columnPairs |> List.map fst

    let storedAlike (childIndex, parentIndex) =
        let childColumn, parentColumn = child.Columns.[childIndex], parentColumns.[parentIndex]
        let collationName (column: ColumnDef) = (Collation.findOrDefault column.Collation).Name

        match childColumn.Type, parentColumn.Type with
        | TVarchar _, TVarchar _ -> collationName childColumn = collationName parentColumn
        | childType, parentType ->
            childType = parentType
            && (isIntegerKeyType childType || collationName childColumn = collationName parentColumn)
            && not (foreignKeyNeedsRowComparison childColumn parentColumn)

    if columnPairs |> List.forall storedAlike then
        let keys =
            parentRows
            |> List.choose (fun parentRow ->
                let probe = Array.create child.Columns.Length VNull
                columnPairs |> List.iter (fun (childIndex, parentIndex) -> probe.[childIndex] <- parentRow.[parentIndex])
                encodeConstraintKey child.Columns childIndices probe)
            |> List.distinct

        let covers (group: IndexKeyGroup) = group.Indices = childIndices && indexesWholeColumns group
        let find (group: IndexKeyGroup) (indexes: Map<string, Map<string, _>>) =
            Map.tryFind group.Name indexes |> Option.map (fun index -> keys |> List.choose (fun key -> Map.tryFind key index))

        let indexed =
            secondaryKeyGroups child
            |> List.tryFind covers
            |> Option.bind (fun group -> find group child.SecondaryIndex |> Option.map (Seq.concat >> Seq.sort))
            |> Option.orElseWith (fun () ->
                uniqueKeyGroups child
                |> List.tryFind covers
                |> Option.bind (fun group -> find group child.UniqueIndex |> Option.map Seq.sort))

        match indexed with
        | Some rowIds -> rowIds |> Seq.choose (fun rowId -> child.RowsArray.TryFind rowId |> Option.map (fun row -> rowId, row)) |> List.ofSeq
        | None ->
            let keys = HashSet<string>(keys, StringComparer.Ordinal)
            child.RowsArray.Indexed
            |> Seq.filter (fun (_, row) -> encodeConstraintKey child.Columns childIndices row |> Option.exists keys.Contains)
            |> List.ofSeq
    else
        child.RowsArray.Indexed
        |> Seq.filter (fun (_, row) ->
            childIndices |> List.forall (fun index -> row.[index] <> VNull)
            && parentRows |> List.exists (foreignKeyRowsMatch child.Columns parentColumns columnPairs row))
        |> List.ofSeq

/// Applies one referential action to `rows`, keeping row identities so that
/// indexes and WAL replay address the changed rows without a rebuild.
let private rewriteChildRows (child: Table) (rewrite: Value[] -> unit) (rows: (RowId * Value[]) list) : Table * RowUpdate list =
    let uniqueGroups = uniqueKeyGroups child
    let secondaryGroups = secondaryKeyGroups child
    let builder = child.RowsArray.ToBuilder()

    let changes, (index, secondaryIndex, secondaryOrder) =
        rows
        |> List.mapFold
            (fun (index, secondaryIndex, secondaryOrder) (rowId, before) ->
                let after = Array.copy before
                rewrite after
                builder.[rowId] <- after
                { RowId = rowId; Before = before; After = after },
                reindexRow child.Columns uniqueGroups secondaryGroups (Some(rowId, before)) (Some(rowId, after)) index secondaryIndex secondaryOrder)
            (child.UniqueIndex, child.SecondaryIndex, child.SecondaryOrder)

    publishRows
        child
        { child with
            RowsArray = builder.DrainToImmutable()
            UniqueIndex = index
            SecondaryIndex = secondaryIndex
            SecondaryOrder = secondaryOrder },
    changes

/// Whether rewriting `tableKey`'s `oldRow` into `newRow` would orphan a
/// child row elsewhere in `db`, applying every referencing foreign key's
/// `ON UPDATE` action first — `updateRows`/`upsertRows`'s parent-side
/// counterpart to `checkFkParents`'s child-side check, mirroring
/// `cascadeDeleteVisited`'s per-child dispatch and cycle guard but keyed off
/// `fk.OnUpdate` and rewriting the child's FK columns in place rather than
/// deleting the child row. Only relevant when the update actually changes a
/// column some other table's FK references at all: most `UPDATE`s never
/// touch the referenced key, so this is a no-op the moment `oldKey = newKey`.
/// `CASCADE` rewrites every matching child row's FK columns to `newRow`'s key
/// and recurses (a rewritten child row can itself be a parent of further
/// tables); a cascade that loops back into any table already on the current
/// cascade path fails 1451, matching MySQL. `SET NULL` blanks them, with a
/// defensive 1048 check for invalid persisted metadata; anything else
/// (`RESTRICT`,
/// `NO ACTION`, `SET DEFAULT`, or no `ON UPDATE` clause) fails 1451 the
/// moment a matching child row exists. `checkFks = false` short-circuits to
/// a no-op, same as `cascadeDelete`.
let rec private cascadeUpdateVisited
    (checkFks: bool)
    (catalog: Catalog)
    (visited: Map<TableAddress, Value[] list>)
    (changes: Map<TableAddress, RowUpdate list>)
    (parent: TableAddress)
    (parentColumns: ColumnDef list)
    (oldRow: Value[])
    (newRow: Value[])
    : Result<Catalog * Map<TableAddress, Value[] list> * Map<TableAddress, RowUpdate list>, StorageError> =
    cascadeUpdateVisitedFrom checkFks catalog visited changes (Set.singleton parent) parent parentColumns oldRow newRow

/// `cascadeUpdateVisited`'s actual body, with `path` — every table on the
/// current cascade chain, root included — threaded through the recursion.
/// MySQL 8.4 refuses an ON UPDATE cascade that recurses back into a table
/// already on its cascade path with 1451, whether directly self-referencing
/// or through intermediate tables.
and private cascadeUpdateVisitedFrom
    (checkFks: bool)
    (catalog: Catalog)
    (visited: Map<TableAddress, Value[] list>)
    (changes: Map<TableAddress, RowUpdate list>)
    (path: Set<TableAddress>)
    (parent: TableAddress)
    (parentColumns: ColumnDef list)
    (oldRow: Value[])
    (newRow: Value[])
    : Result<Catalog * Map<TableAddress, Value[] list> * Map<TableAddress, RowUpdate list>, StorageError> =
    if not checkFks then
        Ok(catalog, visited, changes)
    else
        let checkOne acc (childAddress: TableAddress, fk: ForeignKeyDef) =
            acc
            |> Result.bind (fun (currentCatalog, visited, changes) ->
                match fk.RefColumns |> traverse (resolveColumn parentColumns) with
                | Error _ -> Ok(currentCatalog, visited, changes) // stale FK metadata — see `checkFkParents`'s note.
                | Ok refIdxs ->
                    let oldKey = refIdxs |> List.map (fun i -> oldRow.[i])
                    let newKey = refIdxs |> List.map (fun i -> newRow.[i])

                    if oldKey = newKey || oldKey |> List.exists ((=) VNull) then
                        Ok(currentCatalog, visited, changes)
                    else
                        match tryCatalogTable childAddress currentCatalog with
                        | None -> Ok(currentCatalog, visited, changes)
                        | Some childTbl ->
                            match fk.Columns |> traverse (resolveColumn childTbl.Columns) with
                            | Error _ -> Ok(currentCatalog, visited, changes)
                            | Ok childIdxs ->
                                let columnPairs = List.zip childIdxs refIdxs
                                let alreadyVisited = visited |> Map.tryFind childAddress |> Option.defaultValue []

                                let matching =
                                    referencingChildRows childTbl parentColumns columnPairs [ oldRow ]
                                    |> List.filter (fun (_, row) -> not (alreadyVisited |> List.exists ((=) row)))

                                if matching.IsEmpty then
                                    Ok(currentCatalog, visited, changes)
                                // A cascade looping back into a table already on the cascade
                                // path fails 1451, matching MySQL 8.4. A loop back into the
                                // root would also land in a `Database` copy the caller's own
                                // final `Map.add` silently clobbers, corrupting referential
                                // integrity and desyncing the WAL from memory.
                                elif Set.contains childAddress path then
                                    Error(foreignKeyRestrict currentCatalog childAddress fk)
                                else
                                    match fk.OnUpdate |> Option.map (fun s -> s.Trim().ToUpperInvariant()) with
                                    | Some "CASCADE" ->
                                        let visited' = visited |> Map.add childAddress (alreadyVisited @ List.map snd matching)

                                        let updatedChild, rowChanges =
                                            matching
                                            |> rewriteChildRows childTbl (fun row ->
                                                for childIndex, parentIndex in columnPairs do
                                                    row.[childIndex] <-
                                                        foreignKeyCascadeValue
                                                            childTbl.Columns.[childIndex]
                                                            parentColumns.[parentIndex]
                                                            newRow.[parentIndex])

                                        let updatedCatalog = setCatalogTable childAddress updatedChild currentCatalog
                                        let changes' = changes |> Map.add childAddress ((changes |> Map.tryFind childAddress |> Option.defaultValue []) @ rowChanges)

                                        rowChanges
                                        |> List.fold
                                            (fun acc change ->
                                                acc
                                                |> Result.bind (fun (catalog, visited, changes) ->
                                                    cascadeUpdateVisitedFrom
                                                        checkFks
                                                        catalog
                                                        visited
                                                        changes
                                                        (Set.add childAddress path)
                                                        childAddress
                                                        childTbl.Columns
                                                        change.Before
                                                        change.After))
                                            (Ok(updatedCatalog, visited', changes'))
                                    | Some "SET NULL" ->
                                        match childIdxs |> List.tryFind (fun i -> not childTbl.Columns.[i].Nullable) with
                                        | Some i -> Error(NotNullViolation childTbl.Columns.[i].Name)
                                        | None ->
                                            let updatedChild, rowChanges =
                                                matching
                                                |> rewriteChildRows childTbl (fun row -> childIdxs |> List.iter (fun index -> row.[index] <- VNull))

                                            let updatedCatalog = setCatalogTable childAddress updatedChild currentCatalog
                                            let changes' = changes |> Map.add childAddress ((changes |> Map.tryFind childAddress |> Option.defaultValue []) @ rowChanges)

                                            Ok(updatedCatalog, visited |> Map.add childAddress (alreadyVisited @ List.map snd matching), changes')
                                    | _ -> Error(foreignKeyRestrict currentCatalog childAddress fk))

        referencingForeignKeys catalog parent |> List.fold checkOne (Ok(catalog, visited, changes))

type internal UpsertAllocation =
    | StandardAllocation
    | AllocateAfterViewCheck of input: UpsertInput * finish: (Value[] -> Result<Value[], StorageError>) * assignsAuto: bool
    | PreparedAllocation of row: PreparedCheckedUpsert * assignsAuto: bool

let private checkedAutoValue = function
    | VInt value -> Some value
    | VUInt value when value <= uint64 Int64.MaxValue -> Some(int64 value)
    | _ -> None

let private duplicateAutoCursor assignsAuto reservation generatedId nextId appliedValue =
    if not assignsAuto then Ok generatedId
    else
        match checkedAutoValue appliedValue with
        | Some applied when applied = generatedId -> Ok nextId
        | Some applied when reservation.Contains applied ->
            Error(ExpressionError(1869, "Auto-increment value in UPDATE conflicts with internally generated values"))
        | _ -> Ok generatedId

type private UpsertSummary =
    { LastInsertId: int64
      GeneratedId: int64 option
      Affected: int
      InsertedRows: Value[] list
      UpdatedRows: RowUpdate list
      AutoIncrementAdvance: int64 option
      ReservedAutoIncrement: int64 option }

type private UpsertBatchState =
    { NextAutoId: int64
      FirstGeneratedId: int64 option
      LastExplicitId: int64 option
      Affected: int
      InsertedRev: Value[] list
      UpdatedRev: RowUpdate list
      UniqueIndex: Map<string, Map<string, RowId>>
      SecondaryIndex: Map<string, Map<string, Set<RowId>>>
      SecondaryOrder: SecondaryOrder
      Catalog: Catalog
      Visited: Map<TableAddress, Value[] list>
      Cascaded: Map<TableAddress, RowUpdate list> }

let internal isViewCheckError = function
    | ExpressionError(1369, _) -> true
    | _ -> false

let private warnIgnoredUpsert error =
    let code, message = toMySqlError error
    Diagnostics.warning code message

/// Applies an upsert batch and returns direct changes alongside any foreign-key
/// cascades so publication can emit matching row events.
let private upsertRowsInTable
    (store: Store)
    (dbName: string)
    (catalog: Catalog)
    (key: string)
    (table: Table)
    resolveConflict
    (columns: string list option)
    (rowsIn: Result<Value list, StorageError> list)
    (prepare: Set<int> -> Value[] -> Result<Value[], StorageError>)
    (applyUpdate: int -> Value[] -> Value[] -> Result<Value[], StorageError>)
    (checkChangedRow: (Value[] -> Value[] -> Result<Value[], StorageError>) option)
    (assignedColumns: Set<int> option)
    (foundRows: bool)
    (ignoreDuplicates: bool)
    (ignoreViewCheck: bool)
    (allocation: UpsertAllocation)
    : Result<Catalog * Map<TableAddress, RowUpdate list> * UpsertSummary, StorageError> =
                let checkFks = store.ForeignKeyChecks

                let indices =
                    match columns with
                    | None -> Ok [ 0 .. table.Columns.Length - 1 ]
                    | Some names -> names |> traverse (resolveColumn table.Columns)

                indices
                |> Result.bind (fun idxs ->
                    let mode = insertCoercionMode store ignoreDuplicates
                    let generateAutoOnZero = not store.ExecutionSettings.SqlMode.NoAutoValueOnZero
                    let prepareStandardRow next raw =
                        processRow mode generateAutoOnZero next raw table.Columns Set.empty
                        |> Result.bind (fun (values, nextId, assigned, omitted) ->
                            prepare omitted (Array.ofList values)
                            |> Result.map (fun candidate -> candidate, nextId, assigned))

                    let deferredAuto =
                        match allocation with
                        | StandardAllocation -> None
                        | _ -> table.Columns |> List.tryFindIndex _.AutoIncrement

                    let initialAutoId, prepareRow, reservedUpper, checkedAuto =
                        match deferredAuto, allocation with
                        | Some index, AllocateAfterViewCheck(input, finish, assignsAuto) ->
                            let reservation = checkedUpsertReservation store dbName table input
                            let prepareRow next raw =
                                prepareCheckedUpsertRow mode generateAutoOnZero next raw table index reservation prepare finish
                            table.NextAutoId, prepareRow, reservation.Upper, Some(index, reservation, assignsAuto, ignore)
                        | Some index, PreparedAllocation(prepared, assignsAuto) ->
                            let resolve _ _ = Ok(prepared.Candidate.Values, prepared.NextId, prepared.Candidate.AssignedAutoId)
                            let upper () = max prepared.Candidate.NextAutoId table.NextAutoId
                            table.NextAutoId, resolve, upper, Some(index, prepared.Reservation, assignsAuto, prepared.SetCursor)
                        | _ ->
                            let count = generatedAutoValueCount mode generateAutoOnZero table idxs Set.empty (rowsIn |> List.choose Result.toOption)
                            let first, upper = reserveAutoIncrementRange store dbName table.OriginalName table.NextAutoId count
                            first, prepareStandardRow, (fun () -> upper), None
                    let mutable updatedAutoFloor = table.NextAutoId
                    let uniqueGroups = uniqueKeyGroups table
                    let secondaryGroups = secondaryKeyGroups table
                    let unchangedMatch = if foundRows then 1 else 0

                    let rows = table.RowsArray.ToBuilder()
                    // The running index (seeded from `table.UniqueIndex`,
                    // rekeyed after every matched/inserted candidate) finds
                    // the one row (if any) sharing a key with `candidate` in
                    let unavailable = lazy (duplicateReadIsUnavailable store dbName key table)
                    let findMatch (index: Map<string, Map<string, RowId>>) (candidate: Value[]) =
                        uniqueGroups
                        |> List.tryPick (fun group ->
                            encodeUniqueKey table.Columns group candidate
                            |> Option.bind (fun key -> Map.tryFind key (Map.find group.Name index))
                            |> Option.map (fun rowId -> group.Name, rowId))

                    let step stateResult (ordinal, rowValues) =
                        stateResult
                        |> Result.bind (fun state ->
                            let mutable skippedCursor = state.NextAutoId
                            rowValues
                            |> Result.bind (alignInsertValues table.Columns idxs)
                            |> Result.bind (prepareRow state.NextAutoId)
                            |> Result.bind (fun (candidate, nextAutoId', assigned) ->
                                        // The candidate's generated keys are ready for duplicate lookup.
                                        match findMatch state.UniqueIndex candidate with
                                            | Some(name, _) when unavailable.Value name -> Error duplicateReadError
                                            | Some(_, pos) ->
                                                let existing = rows.[pos]
                                                let mutable nextAfterDuplicate = nextAutoId'
                                                applyUpdate ordinal existing candidate
                                                |> Result.bind (coerceMutationRow mode table.Columns assignedColumns existing)
                                                |> Result.bind (fun applied ->
                                                    match checkedAuto, assigned with
                                                    | Some(index, reservation, assignsAuto, setCursor), Some(true, generatedId) ->
                                                        duplicateAutoCursor assignsAuto reservation generatedId nextAutoId' applied.[index]
                                                        |> Result.map (fun next ->
                                                            nextAfterDuplicate <- next
                                                            skippedCursor <- next
                                                            setCursor next
                                                            applied)
                                                    | _ -> Ok applied)
                                                |> Result.bind (fun applied ->
                                                    match checkChangedRow with
                                                    | Some check when applied <> existing -> check candidate applied
                                                    | _ -> Ok applied)
                                                |> Result.bind (fun applied ->
                                                    match validateUpdatedUniqueKeysWith resolveConflict table uniqueGroups state.UniqueIndex pos applied with
                                                    | Error(DuplicateKey _ as error) when ignoreDuplicates ->
                                                        warnIgnoredUpsert error
                                                        Ok { state with NextAutoId = skippedCursor; Affected = state.Affected + unchangedMatch }
                                                    | Error error -> Error error
                                                    | Ok applied ->
                                                        // ODKU validates child references and applies
                                                        // parent-side cascades before reindexing.
                                                        (if checkFks then
                                                             let currentDatabase = tryCatalogDatabase dbName state.Catalog |> Option.get

                                                             checkFkParents state.Catalog dbName currentDatabase table (Some existing) applied
                                                             |> Result.bind (fun () ->
                                                                 cascadeUpdateVisited
                                                                     true
                                                                     state.Catalog
                                                                     state.Visited
                                                                     state.Cascaded
                                                                     (tableAddress dbName key)
                                                                     table.Columns
                                                                     existing
                                                                     applied)
                                                         else
                                                             Ok(state.Catalog, state.Visited, state.Cascaded))
                                                        |> Result.map (fun (cascadeCatalog', visited', cascaded') ->
                                                            match checkedAuto with
                                                            | Some(index, _, true, _) when applied.[index] <> existing.[index] ->
                                                                match checkedAutoValue applied.[index] with
                                                                | Some id when id >= updatedAutoFloor ->
                                                                    updatedAutoFloor <- if id = Int64.MaxValue then id else id + 1L
                                                                    advanceAutoIncrementCounter store dbName table.OriginalName updatedAutoFloor
                                                                | _ -> ()
                                                            | _ -> ()
                                                            rows.[pos] <- applied

                                                            let changed = applied <> existing
                                                            let weight = if changed then 2 else unchangedMatch

                                                            // MySQL emits no row event for a no-op;
                                                            // emitting one can make on-commit upsert
                                                            // pipelines re-fire forever.
                                                            let uniqueIndex, secondaryIndex, secondaryOrder =
                                                                reindexRow
                                                                    table.Columns
                                                                    uniqueGroups
                                                                    secondaryGroups
                                                                    (Some(pos, existing))
                                                                    (Some(pos, applied))
                                                                    state.UniqueIndex
                                                                    state.SecondaryIndex
                                                                    state.SecondaryOrder

                                                            { state with
                                                                NextAutoId = nextAfterDuplicate
                                                                Affected = state.Affected + weight
                                                                UpdatedRev =
                                                                    if changed then
                                                                        { RowId = pos
                                                                          Before = existing
                                                                          After = applied }
                                                                        :: state.UpdatedRev
                                                                    else
                                                                        state.UpdatedRev
                                                                UniqueIndex = uniqueIndex
                                                                SecondaryIndex = secondaryIndex
                                                                SecondaryOrder = secondaryOrder
                                                                Catalog = cascadeCatalog'
                                                                Visited = visited'
                                                                Cascaded = cascaded' }))
                                            | None ->
                                                (if checkFks then
                                                     let currentDatabase = tryCatalogDatabase dbName state.Catalog |> Option.get
                                                     checkFkParents state.Catalog dbName currentDatabase table None candidate
                                                 else
                                                     Ok())
                                                |> Result.map (fun () ->
                                                    let firstGeneratedId, lastExplicitId =
                                                        trackAutoIncrementAssignment
                                                            assigned
                                                            state.FirstGeneratedId
                                                            state.LastExplicitId

                                                    let rowId = rows.Add candidate

                                                    let uniqueIndex, secondaryIndex, secondaryOrder =
                                                        reindexRow
                                                            table.Columns
                                                            uniqueGroups
                                                            secondaryGroups
                                                            None
                                                            (Some(rowId, candidate))
                                                            state.UniqueIndex
                                                            state.SecondaryIndex
                                                            state.SecondaryOrder

                                                    { state with
                                                        NextAutoId = nextAutoId'
                                                        FirstGeneratedId = firstGeneratedId
                                                        LastExplicitId = lastExplicitId
                                                        Affected = state.Affected + 1
                                                        InsertedRev = candidate :: state.InsertedRev
                                                        UniqueIndex = uniqueIndex
                                                        SecondaryIndex = secondaryIndex
                                                        SecondaryOrder = secondaryOrder }))
                            |> function
                                | Error error when ignoreViewCheck && isViewCheckError error ->
                                    warnIgnoredUpsert error
                                    Ok { state with NextAutoId = skippedCursor }
                                | result -> result)

                    rowsIn
                    |> List.indexed
                    |> foldWithCancellation
                        step
                        (Ok
                            { NextAutoId = initialAutoId
                              FirstGeneratedId = None
                              LastExplicitId = None
                              Affected = 0
                              InsertedRev = []
                              UpdatedRev = []
                              UniqueIndex = table.UniqueIndex
                              SecondaryIndex = table.SecondaryIndex
                              SecondaryOrder = table.SecondaryOrder
                              Catalog = catalog
                              Visited = Map.empty
                              Cascaded = Map.empty })
                    |> Result.map (fun state ->
                        let finalRows = rows.DrainToImmutable()
                        let reserved = reservedUpper ()
                        let nextAutoId = max state.NextAutoId (max reserved updatedAutoFloor)
                        advanceAutoIncrementCounter store dbName table.OriginalName nextAutoId
                        let autoIncrementAdvance =
                            match allocation with
                            | StandardAllocation when not ignoreDuplicates -> None
                            | _ when nextAutoId > table.NextAutoId -> Some nextAutoId
                            | _ -> None

                        let updatedTable =
                            publishRows table
                                { table with
                                    RowsArray = finalRows
                                    NextAutoId = nextAutoId
                                    UniqueIndex = state.UniqueIndex
                                    SecondaryIndex = state.SecondaryIndex
                                    SecondaryOrder = state.SecondaryOrder }

                        setCatalogTable (tableAddress dbName key) updatedTable state.Catalog,
                        state.Cascaded,
                        { LastInsertId =
                            Option.defaultValue
                                0L
                                (Option.orElse state.LastExplicitId state.FirstGeneratedId)
                          GeneratedId = state.FirstGeneratedId
                          Affected = state.Affected
                          InsertedRows = List.rev state.InsertedRev
                          UpdatedRows = List.rev state.UpdatedRev
                          AutoIncrementAdvance = autoIncrementAdvance
                          ReservedAutoIncrement = if reserved > table.NextAutoId then Some reserved else None }))

/// Deletes `toDelete` (rows already known to belong to `tableKey`, e.g. from
/// `deleteRows`'s WHERE match) from `db`, applying every other table's
/// referencing foreign keys' `OnDelete` action first: `CASCADE` recurses
/// (deleting a parent whose children are themselves parents cascades all
/// the way down), `SET NULL` blanks the child's FK columns, and anything
/// else — `RESTRICT`, `NO ACTION`, or no `ON DELETE` clause at all, all
/// three of which MySQL treats the same way, an immediate check rather than
/// a deferred one — fails the whole delete with error 1451 the moment any
/// matching child row exists. `checkFks = false` (`SET FOREIGN_KEY_CHECKS =
/// 0`) skips all of this and just removes the rows, leaving any children
/// dangling, same as MySQL. Because every step here returns a *new*
/// `Database` rather than mutating one in place, an `Error` partway through
/// (a `RESTRICT` hit on the third referencing table, say) discards
/// everything already computed — `deleteRows`/`withDatabase` only ever
/// commits an `Ok` result, so this is all-or-nothing per statement without
/// needing its own rollback logic.
/// `cascadeDelete`'s real recursion, threading `visited` — every row already
/// scheduled for deletion in this call tree, per table — so a cyclic
/// `CASCADE` (two tables' foreign keys pointing at each other, or a
/// self-referencing one) can't re-discover a row it already scheduled and
/// recurse forever: once a row is in `visited` for its table, a later
/// `matching` set that rediscovers it drops it before recursing, so the
/// cascade's frontier shrinks every call instead of oscillating between the
/// same two rows and StackOverflow-crashing the whole (uncatchable in .NET)
/// process.
let rec private cascadeDeleteVisited
    (checkFks: bool)
    (catalog: Catalog)
    (visited: Map<TableAddress, RowRemoval list>)
    (blanked: Map<TableAddress, RowUpdate list>)
    (address: TableAddress)
    (toDelete: (RowId * Value[]) list)
    : Result<Catalog * Map<TableAddress, RowRemoval list> * Map<TableAddress, RowUpdate list>, StorageError> =
    let alreadyVisited = visited |> Map.tryFind address |> Option.defaultValue []

    let table = tryCatalogTable address catalog |> Option.get

    let removals =
        let visitedIds = HashSet<RowId>(alreadyVisited |> Seq.map _.RowId)

        toDelete
        |> List.choose (fun (rowId, row) ->
            if visitedIds.Contains rowId then None else Some { RowId = rowId; Row = row })

    let removeFrom currentCatalog =
        let t = tryCatalogTable address currentCatalog |> Option.get
        let rows = t.RowsArray.ToBuilder()
        let uniqueGroups = uniqueKeyGroups t
        let secondaryGroups = secondaryKeyGroups t

        let index, secondaryIndex, secondaryOrder =
            removals
            |> List.fold
                (fun (index, secondaryIndex, secondaryOrder) removed ->
                    rows.Remove removed.RowId |> ignore

                    reindexRow
                        t.Columns
                        uniqueGroups
                        secondaryGroups
                        (Some(removed.RowId, removed.Row))
                        None
                        index
                        secondaryIndex
                        secondaryOrder)
                (t.UniqueIndex, t.SecondaryIndex, t.SecondaryOrder)

        let updated = publishRows t { t with RowsArray = rows.DrainToImmutable(); UniqueIndex = index; SecondaryIndex = secondaryIndex; SecondaryOrder = secondaryOrder }
        setCatalogTable address updated currentCatalog

    if removals.IsEmpty then
        Ok(catalog, visited, blanked)
    else
        let visited = visited |> Map.add address (alreadyVisited @ removals)

        if not checkFks then
            Ok(removeFrom catalog, visited, blanked)
        else
            let applyChild acc (childAddress: TableAddress, fk: ForeignKeyDef) =
                acc
                |> Result.bind (fun (currentCatalog, visited, blanked) ->
                    let childTbl = tryCatalogTable childAddress currentCatalog |> Option.get

                    match fk.Columns |> traverse (resolveColumn childTbl.Columns), fk.RefColumns |> traverse (resolveColumn table.Columns) with
                    | Error _, _
                    | _, Error _ -> Ok(currentCatalog, visited, blanked) // stale FK metadata — see `checkFkParents`'s note.
                    | Ok childIdxs, Ok refIdxs ->
                        let columnPairs = List.zip childIdxs refIdxs
                        let matching =
                            removals
                            |> List.map _.Row
                            |> referencingChildRows childTbl table.Columns columnPairs

                        if matching.IsEmpty then
                            Ok(currentCatalog, visited, blanked)
                        else
                            match fk.OnDelete |> Option.map (fun s -> s.Trim().ToUpperInvariant()) with
                            | Some "CASCADE" -> cascadeDeleteVisited checkFks currentCatalog visited blanked childAddress matching
                            | Some "SET NULL" ->
                                match childIdxs |> List.tryFind (fun i -> not childTbl.Columns.[i].Nullable) with
                                | Some i -> Error(NotNullViolation childTbl.Columns.[i].Name)
                                | None ->
                                    let child, changes =
                                        matching
                                        |> rewriteChildRows childTbl (fun row -> childIdxs |> List.iter (fun index -> row.[index] <- VNull))

                                    let blanked =
                                        blanked
                                        |> Map.add childAddress ((blanked |> Map.tryFind childAddress |> Option.defaultValue []) @ changes)

                                    Ok(setCatalogTable childAddress child currentCatalog, visited, blanked)
                            | _ -> Error(foreignKeyRestrict currentCatalog childAddress fk))

            referencingForeignKeys catalog address
            |> List.fold applyChild (Ok(catalog, visited, blanked))
            |> Result.map (fun (updatedCatalog, visited, blanked) -> removeFrom updatedCatalog, visited, blanked)

/// As `cascadeDeleteVisited`, seeded with empty `visited`/`blanked` — its
/// second return value is every row actually removed, by table key,
/// including `tableKey` itself and every table a `CASCADE` reached. Its third
/// is every `ON DELETE SET NULL` update, also retaining its stable row id.
let private cascadeDelete
    (checkFks: bool)
    (catalog: Catalog)
    (address: TableAddress)
    (toDelete: (RowId * Value[]) list)
    : Result<Catalog * Map<TableAddress, RowRemoval list> * Map<TableAddress, RowUpdate list>, StorageError> =
    if List.isEmpty toDelete then
        Ok(catalog, Map.empty, Map.empty)
    else
        cascadeDeleteVisited checkFks catalog Map.empty Map.empty address toDelete

/// A multi-target ignored delete checks restrictions against the statement's
/// original row set, even when another target deletes the child first.
let foreignKeyDeleteRestriction (catalog: Catalog) dbName tableName : RowId * Value[] -> StorageError option =
    let address = tableAddress dbName tableName
    if referencingForeignKeys catalog address |> List.isEmpty then
        fun _ -> None
    else
        fun row ->
            match cascadeDelete true catalog address [ row ] with
            | Error(ForeignKeyRestrict _ as error) -> Some error
            | _ -> None

/// `REPLACE` inserts each candidate after deleting every row that conflicts
/// with it on a primary or unique key. A candidate can therefore affect more
/// than two rows when separate unique keys point at separate stored rows.
/// Delete-side foreign-key actions run before the insert, and commit events
/// retain candidate order so WAL replay observes the same intermediate keys.
let private replaceRowsCore
    (store: Store)
    (dbName: string)
    (tableName: string)
    (columns: string list option)
    (rowsIn: Value list list)
    (deferred: Set<int>)
    (prepare: int -> Set<int> -> Value[] -> Result<Value[], StorageError>)
    (finish: int -> Value[] -> Result<Value[], StorageError>)
    : Result<InsertOutcome, StorageError> =
    let key = normalizeTableName tableName
    let address = tableAddress dbName key

    let publish () =
        withReferentialCatalogPublishing store dbName SharedAccess snd (fun initialCatalog initialDb ->
            virtualWriteGuard store dbName tableName
            |> Result.bind (fun () -> tryGetTable dbName initialDb tableName)
            |> Result.bind (fun initialTable ->
                resolveInsertColumns initialTable columns
                |> Result.bind (fun idxs ->
                    let mode = temporalCoercionMode store
                    let generateAutoOnZero = not store.ExecutionSettings.SqlMode.NoAutoValueOnZero
                    let reservationCount = generatedAutoValueCount mode generateAutoOnZero initialTable idxs deferred rowsIn
                    let firstReserved, reservedAutoNext =
                        reserveAutoIncrementRange store dbName initialTable.OriginalName initialTable.NextAutoId reservationCount
                    let commitEvents
                        (removed: Map<TableAddress, RowRemoval list>)
                        (blanked: Map<TableAddress, RowUpdate list>)
                        (writeEvent: CommitEvent option)
                        =
                        let cascades =
                            [ for KeyValue(tableAddress, rows) in removed do
                                  if not rows.IsEmpty then
                                      let database, table = catalogTableIdentity initialCatalog tableAddress
                                      RowsDeletedById(database, table, rows)

                              for KeyValue(tableAddress, changes) in blanked do
                                  if not changes.IsEmpty then
                                      let database, table = catalogTableIdentity initialCatalog tableAddress
                                      RowsUpdatedById(database, table, changes) ]

                        cascades @ Option.toList writeEvent

                    let step acc (rowNumber, rowValues) =
                        acc
                        |> Result.bind (fun (catalog,
                                             nextAutoId,
                                             firstAuto,
                                             lastExplicit,
                                             affected,
                                             inserted,
                                             events) ->
                            let table = tryCatalogTable address catalog |> Option.get

                            alignInsertValues table.Columns idxs rowValues
                            |> Result.bind (fun rawRow ->
                                processRow
                                    mode
                                    generateAutoOnZero
                                    nextAutoId
                                    rawRow
                                    table.Columns
                                    deferred
                                |> Result.bind (fun (finalValues, nextAutoId', assigned, omitted) ->
                                    let candidate = Array.ofList finalValues
                                    let before = Array.copy candidate

                                    prepare rowNumber omitted candidate
                                    |> Result.bind (fun candidate ->
                                        let nextAutoId', assigned, candidateChanged =
                                            finalizePreparedAutoValue
                                                mode
                                                generateAutoOnZero
                                                table
                                                deferred
                                                before
                                                candidate
                                                nextAutoId'
                                                assigned

                                        (if candidateChanged then finish rowNumber candidate else Ok candidate)
                                        |> Result.bind (fun candidate ->
                                            let canKeep () = (referencingForeignKeys catalog address).IsEmpty
                                            replacementPlan store dbName tableName table candidate canKeep
                                            |> Result.bind (fun plan ->
                                                let optimizedConflict, deletedMatches =
                                                    match plan with
                                                    | RetainRow(rowId, existing) -> Some(rowId, existing), []
                                                    | DisplaceRows [ rowId, existing ] when existing <> candidate && canKeep () ->
                                                        Some(rowId, existing), []
                                                    | DisplaceRows conflicts -> None, conflicts

                                                cascadeDelete store.ForeignKeyChecks catalog address deletedMatches
                                                |> Result.bind (fun (deletedCatalog, removed, blanked) ->
                                                    let target = tryCatalogTable address deletedCatalog |> Option.get
                                                    let candidateTable, writeEvent =
                                                        writeInsertCandidate dbName tableName target nextAutoId' optimizedConflict candidate
                                                    let target' = publishRows target candidateTable
                                                    let weight = deletedMatches.Length + insertWeight writeEvent

                                                    let updatedCatalog = setCatalogTable address target' deletedCatalog

                                                    (if store.ForeignKeyChecks then
                                                         let currentDatabase = tryCatalogDatabase address.Database updatedCatalog |> Option.get
                                                         checkFkParents updatedCatalog dbName currentDatabase target None candidate
                                                     else
                                                         Ok())
                                                    |> Result.map (fun () ->
                                                        let firstAuto', lastExplicit' =
                                                            trackAutoIncrementAssignment assigned firstAuto lastExplicit

                                                        updatedCatalog,
                                                        nextAutoId',
                                                        firstAuto',
                                                        lastExplicit',
                                                        affected + weight,
                                                        candidate :: inserted,
                                                        events @ commitEvents removed blanked writeEvent))))))))

                    rowsIn
                    |> List.indexed
                    |> foldWithCancellation
                        step
                        (Ok(initialCatalog, firstReserved, None, None, 0, [], []))
                    |> Result.map (fun (catalog, nextAutoId, firstAuto, lastExplicit, affected, inserted, events) ->
                        advanceAutoIncrementCounter store dbName initialTable.OriginalName (max nextAutoId reservedAutoNext)
                        let outcome =
                            { LastInsertId = Option.defaultValue 0L (Option.orElse lastExplicit firstAuto)
                              GeneratedId = firstAuto
                              Affected = affected
                              InsertedRows = List.rev inserted
                              IgnoredErrors = [] }

                        catalog, (outcome, events)))))

    let result =
        match rowsIn with
        | [] -> publish ()
        | _ ->
            match tryReplaceLockTargets store dbName tableName columns (rowsIn |> List.map (List.map Some)) with
            | Some targets -> withInsertLocks store dbName tableName targets.RowIds targets.Keys publish
            | None -> publish ()

    match result with
    | Ok(outcome, _) -> Ok outcome
    | Error error -> Error error

let replaceRows
    (store: Store)
    (dbName: string)
    (tableName: string)
    (columns: string list option)
    (rowsIn: Value list list)
    (prepare: Set<int> -> Value[] -> Result<Value[], StorageError>)
    : Result<InsertOutcome, StorageError> =
    replaceRowsCore store dbName tableName columns rowsIn Set.empty (fun _ omitted row -> prepare omitted row) (fun _ row -> Ok row)

let internal replaceRowsWithOrdinal
    (store: Store)
    (dbName: string)
    (tableName: string)
    (columns: string list option)
    (rowsIn: Value list list)
    (deferred: Set<int>)
    (prepare: int -> Set<int> -> Value[] -> Result<Value[], StorageError>)
    (finish: int -> Value[] -> Result<Value[], StorageError>)
    : Result<InsertOutcome, StorageError> =
    replaceRowsCore store dbName tableName columns rowsIn deferred prepare finish

let private validateCatalogForeignKeys (baseCatalog: Catalog) (catalog: Catalog) : unit =
    let conflict database = raise (LockWaitTimeout database)

    let changed address =
        match tryCatalogTable address baseCatalog, tryCatalogTable address catalog with
        | Some before, Some after -> not (obj.ReferenceEquals(before, after))
        | None, None -> false
        | _ -> true

    for KeyValue(databaseName, database) in catalog do
        for KeyValue(tableName, table) in database do
            for foreignKey in table.ForeignKeys do
                let childAddress = tableAddress databaseName tableName
                let parentAddress = referencedTableAddress databaseName foreignKey

                if changed childAddress || changed parentAddress then
                    match tryCatalogTable parentAddress catalog with
                    | None -> conflict databaseName
                    | Some parent ->
                        match
                            foreignKey.Columns |> traverse (resolveColumn table.Columns),
                            foreignKey.RefColumns |> traverse (resolveColumn parent.Columns)
                        with
                        | Ok childIndices, Ok parentIndices when sameLength childIndices parentIndices ->
                            let columnPairs = List.zip childIndices parentIndices
                            for row in table.RowsArray do
                                let childKey = childIndices |> List.map (fun index -> row.[index])

                                if childKey |> List.forall ((<>) VNull) then
                                    let parentExists =
                                        parent.RowsArray
                                        |> Seq.exists (foreignKeyRowsMatch table.Columns parent.Columns columnPairs row)

                                    if not parentExists then
                                        conflict databaseName
                        | _ -> conflict databaseName

let private canMergePointUpdate tableKey rowIds (baseDb: Database) (batchDb: Database) (liveDb: Database) =
    let unchangedOtherTables =
        Set.union (keysOf baseDb) (keysOf batchDb)
        |> Set.forall (fun key ->
            key = tableKey
            || match Map.tryFind key baseDb, Map.tryFind key batchDb with
               | Some baseTable, Some batchTable -> obj.ReferenceEquals(baseTable, batchTable)
               | None, None -> true
               | _ -> false)

    match Map.tryFind tableKey baseDb, Map.tryFind tableKey batchDb with
    | Some baseTable, Some batchTable when sameTableSchema baseTable batchTable && unchangedOtherTables ->
        let protectedColumns =
            [ for foreignKey in baseTable.ForeignKeys do
                  yield! foreignKey.Columns

              for _, foreignKey in referencingForeignKeysInDatabase liveDb tableKey do
                  yield! foreignKey.RefColumns ]
            |> List.map (resolveColumn baseTable.Columns)

        match protectedColumns |> traverse id with
        | Error _ -> false
        | Ok indices ->
            rowIds
            |> List.forall (fun rowId ->
                match baseTable.RowsArray.TryFind rowId, batchTable.RowsArray.TryFind rowId with
                | Some before, Some after -> indices |> List.forall (fun index -> before.[index] = after.[index])
                | _ -> false)
    | _ -> false

let private mergePointUpdate dbName tableKey rowIds (baseDb: Database) (batchDb: Database) (liveDb: Database) =
    let conflict () = raise (LockWaitTimeout dbName)

    match Map.tryFind tableKey baseDb, Map.tryFind tableKey batchDb, Map.tryFind tableKey liveDb with
    | Some baseTable, Some batchTable, Some liveTable when sameTableSchema liveTable baseTable ->
        let changes =
            rowIds
            |> Seq.map (fun rowId ->
                match baseTable.RowsArray.TryFind rowId, batchTable.RowsArray.TryFind rowId with
                | Some before, Some after -> rowId, Some before, Some after
                | _ -> conflict ())
        Map.add tableKey (mergeRowChanges dbName baseTable batchTable liveTable changes) liveDb
    | _ -> conflict ()

let private tryPointUpdate (baseDb: Database) (batchDb: Database) (liveDb: Database) =
    let changedTables =
        Set.union (keysOf baseDb) (keysOf batchDb)
        |> Seq.choose (fun tableKey ->
            match Map.tryFind tableKey baseDb, Map.tryFind tableKey batchDb with
            | Some baseTable, Some batchTable when obj.ReferenceEquals(baseTable, batchTable) -> None
            | Some baseTable, Some batchTable when sameTableSchema baseTable batchTable ->
                let changes =
                    batchTable.RowsArray.ChangesFrom baseTable.RowsArray
                    |> Seq.mapi (fun iteration change ->
                        Limits.checkQueryCancellation iteration
                        change)
                    |> List.ofSeq

                if changes |> List.forall (function _, Some _, Some _ -> true | _ -> false) then
                    Some(tableKey, changes |> List.map (fun (rowId, _, _) -> rowId))
                else
                    Some(tableKey, [])
            | _ -> Some(tableKey, []))
        |> List.ofSeq

    match changedTables with
    | [ tableKey, rowIds ] when not rowIds.IsEmpty && canMergePointUpdate tableKey rowIds baseDb batchDb liveDb -> Some(tableKey, rowIds)
    | _ -> None

/// Whether `live` differs from `base` only by counters published outside the
/// transaction boundary: an AUTO_INCREMENT advance.
/// Rows, indexes and schema must be the very same immutable values.
let private onlyCountersAdvanced (baseTable: Table) (liveTable: Table) =
    LanguagePrimitives.PhysicalEquality baseTable.RowsArray liveTable.RowsArray
    && LanguagePrimitives.PhysicalEquality baseTable.UniqueIndex liveTable.UniqueIndex
    && LanguagePrimitives.PhysicalEquality baseTable.SecondaryIndex liveTable.SecondaryIndex
    && LanguagePrimitives.PhysicalEquality baseTable.SecondaryOrder liveTable.SecondaryOrder
    && LanguagePrimitives.PhysicalEquality baseTable.FullTextIndexes liveTable.FullTextIndexes
    && LanguagePrimitives.PhysicalEquality baseTable.SpatialIndexes liveTable.SpatialIndexes
    && LanguagePrimitives.PhysicalEquality baseTable.Columns liveTable.Columns
    && LanguagePrimitives.PhysicalEquality baseTable.Indexes liveTable.Indexes
    && LanguagePrimitives.PhysicalEquality baseTable.ForeignKeys liveTable.ForeignKeys
    && baseTable.SchemaRevision = liveTable.SchemaRevision
    && baseTable.OriginalName = liveTable.OriginalName
    && baseTable.TableCharset = liveTable.TableCharset
    && baseTable.TableCollation = liveTable.TableCollation
    && baseTable.TableComment = liveTable.TableComment
    && baseTable.Partitioning = liveTable.Partitioning
    && baseTable.CreateTime = liveTable.CreateTime
    && baseTable.Statistics = liveTable.Statistics

let private onlyFullTextCacheSynced (baseDb: Database) (liveDb: Database) =
    baseDb.Count = liveDb.Count
    && (baseDb |> Map.forall (fun name before ->
        match Map.tryFind name liveDb with
        | None -> false
        | Some after when obj.ReferenceEquals(before, after) -> true
        | Some after ->
            before.NextAutoId = after.NextAutoId
            && before.FullTextIndexes.Count = after.FullTextIndexes.Count
            && onlyCountersAdvanced before { after with FullTextIndexes = before.FullTextIndexes }
            && (before.FullTextIndexes |> Map.forall (fun indexName index ->
                after.FullTextIndexes |> Map.tryFind indexName |> Option.exists (FullText.onlyCacheSynced index)))))

let private mergeDatabase dbName (baseDb: Database) (batchDb: Database) (liveDb: Database) =
    if obj.ReferenceEquals(liveDb, baseDb) then
        batchDb
    else
        match tryPointUpdate baseDb batchDb liveDb with
        | Some(tableKey, rowIds) -> mergePointUpdate dbName tableKey rowIds baseDb batchDb liveDb
        | None ->
            let tableKeys = Set.union (keysOf baseDb) (keysOf batchDb)

            // When no committed table changed its data since the snapshot,
            // the merge reproduces the transaction's own rows, which already
            // passed the transaction's foreign key checks.
            let liveDataChanged =
                Set.union (keysOf baseDb) (keysOf liveDb)
                |> Seq.exists (fun tableName ->
                    match Map.tryFind tableName baseDb, Map.tryFind tableName liveDb with
                    | Some baseTable, Some liveTable ->
                        not (obj.ReferenceEquals(baseTable, liveTable) || onlyCountersAdvanced baseTable liveTable)
                    | _ -> true)

            let merged =
                tableKeys
                |> Set.fold
                    (fun acc tableName ->
                        match Map.tryFind tableName baseDb, Map.tryFind tableName batchDb, Map.tryFind tableName liveDb with
                        | Some baseTable, Some batchTable, _ when obj.ReferenceEquals(baseTable, batchTable) -> acc
                        | Some baseTable, None, Some liveTable when obj.ReferenceEquals(liveTable, baseTable) -> Map.remove tableName acc
                        | None, Some batchTable, None -> Map.add tableName batchTable acc
                        | Some baseTable, Some batchTable, Some liveTable when obj.ReferenceEquals(liveTable, baseTable) -> Map.add tableName batchTable acc
                        | Some baseTable, Some batchTable, Some liveTable when onlyCountersAdvanced baseTable liveTable ->
                            Map.add tableName { batchTable with NextAutoId = max batchTable.NextAutoId liveTable.NextAutoId } acc
                        | Some baseTable, Some batchTable, Some liveTable when sameTableSchema baseTable batchTable ->
                            Map.add tableName (mergeRows dbName baseTable batchTable liveTable) acc
                        | _ -> raise (LockWaitTimeout dbName))
                    liveDb

            if liveDataChanged then
                validateMergedForeignKeys dbName [ batchDb; liveDb ] merged

            merged

let private mergeDatabaseSlotPublishing
    (timeout: TimeSpan)
    (store: Store)
    (dbName: string)
    (slot: Database ref)
    (baseDb: Database)
    (batchDb: Database)
    (prepare: unit -> (unit -> unit))
    : unit -> unit =
    if not (Monitor.TryEnter(slot, timeout)) then
        raise (LockWaitTimeout dbName)

    try
        let liveDb = slot.Value
        let mergedDb = mergeDatabase dbName baseDb batchDb liveDb
        publishCatalogRoots store (fun () -> slot.Value <- mergedDb)

        prepare ()
    finally
        Monitor.Exit slot

let private mergeDatabaseSlot
    (timeout: TimeSpan)
    (store: Store)
    (dbName: string)
    (slot: Database ref)
    (baseDb: Database)
    (batchDb: Database)
    : unit =
    mergeDatabaseSlotPublishing timeout store dbName slot baseDb batchDb (fun () -> ignore)
    |> fun acknowledge -> acknowledge ()

/// Merges a private statement or transaction snapshot into the live catalog.
/// Rows changed from the same base row conflict; disjoint row changes combine
/// under the database slot lock without a transaction-wide gate.
let private mergeCatalogIntoWithTimeoutCore (timeout: TimeSpan) (store: Store) (baseCatalog: Catalog) (batchCatalog: Catalog) : unit =
    let dbKeys = Set.union (keysOf baseCatalog) (keysOf batchCatalog)

    for dbName in dbKeys do
        match Map.tryFind dbName baseCatalog, Map.tryFind dbName batchCatalog with
        | Some _, None ->
            match store.Databases.TryGetValue dbName with
            | true, slot when obj.ReferenceEquals(slot.Value, Map.find dbName baseCatalog) ->
                publishCatalogRoots store (fun () -> store.Databases.TryRemove dbName |> ignore)
            | _ -> raise (LockWaitTimeout dbName)
        | None, Some batchDb ->
            if not (publishCatalogRoots store (fun () -> store.Databases.TryAdd(dbName, ref batchDb))) then
                raise (LockWaitTimeout dbName)
        | None, None -> ()
        | Some baseDb, Some batchDb when obj.ReferenceEquals(baseDb, batchDb) -> ()
        | Some baseDb, Some batchDb ->
            match store.Databases.TryGetValue dbName with
            | true, slot -> mergeDatabaseSlot timeout store dbName slot baseDb batchDb
            | false, _ -> raise (LockWaitTimeout dbName)

    if store.ForeignKeyChecks && catalogHasQualifiedForeignKeys batchCatalog then
        validateCatalogForeignKeys baseCatalog store.Catalog

let mergeCatalogIntoWithTimeout (timeout: TimeSpan) (store: Store) (baseCatalog: Catalog) (batchCatalog: Catalog) : unit =
    withReferentialSchemaLock SharedAccess store (fun () ->
        mergeCatalogIntoWithTimeoutCore timeout store baseCatalog batchCatalog)

let mergeCatalogInto (store: Store) (baseCatalog: Catalog) (batchCatalog: Catalog) : unit =
    mergeCatalogIntoWithTimeout (Fsdb.Limits.lockWaitTimeout ()) store baseCatalog batchCatalog

let private publishDatabaseCachedTerms (before: Database) (after: Database) =
    if obj.ReferenceEquals(before, after) then after
    else
        (after, after)
        ||> Map.fold (fun result name table ->
            match Map.tryFind name before with
            | Some previous when not table.FullTextIndexes.IsEmpty
                                 && not (obj.ReferenceEquals(table.FullTextIndexes, previous.FullTextIndexes))
                                 && table.Indexes = previous.Indexes && table.Columns = previous.Columns ->
                let indexes =
                    (table.FullTextIndexes, table.FullTextIndexes)
                    ||> Map.fold (fun indexes name index ->
                        match Map.tryFind name previous.FullTextIndexes with
                        | Some source ->
                            let published = FullText.publishCachedTerms source index
                            if obj.ReferenceEquals(published, index) then indexes else Map.add name published indexes
                        | None -> indexes)
                if obj.ReferenceEquals(indexes, table.FullTextIndexes) then result
                else Map.add name { table with FullTextIndexes = indexes } result
            | _ -> result)

let internal publishCachedTermsForReplay (before: Catalog) (store: Store) =
    for KeyValue(db, slot) in store.Databases do
        match Map.tryFind db before with
        | Some database -> slot.Value <- publishDatabaseCachedTerms database slot.Value
        | None -> ()

let private commitCatalogIntoWith
    (timeout: TimeSpan)
    (validateWholeSnapshot: bool)
    (publishCachedTerms: bool)
    (prepareCommit: Store -> Store -> (unit -> unit))
    (store: Store)
    (baseCatalog: Catalog)
    (snapshot: Store)
    : unit =
    let batchCatalog = snapshot.Catalog
    let changedKeys =
        Set.union (keysOf baseCatalog) (keysOf batchCatalog)
        |> Set.filter (fun dbName ->
            match Map.tryFind dbName baseCatalog, Map.tryFind dbName batchCatalog with
            | Some baseDb, Some batchDb -> not (obj.ReferenceEquals(baseDb, batchDb))
            | None, None -> false
            | _ -> true)

    let validateWholeSnapshot =
        validateWholeSnapshot
        || catalogHasQualifiedForeignKeysAffecting baseCatalog changedKeys
        || catalogHasQualifiedForeignKeysAffecting batchCatalog changedKeys

    if not changedKeys.IsEmpty then
        let needsCatalogLock =
            validateWholeSnapshot
            || changedKeys
               |> Seq.exists (fun dbName ->
                   Map.containsKey dbName baseCatalog <> Map.containsKey dbName batchCatalog)

        let publish () =
            let existingKeys = if validateWholeSnapshot then keysOf baseCatalog else changedKeys

            let newKeys =
                changedKeys
                |> Set.filter (fun dbName ->
                    Map.containsKey dbName baseCatalog |> not
                    && Map.containsKey dbName batchCatalog)

            let lockedKeys = Set.union existingKeys newKeys

            let databases =
                lockedKeys
                |> Seq.map (fun dbName ->
                    match store.Databases.TryGetValue dbName with
                    | true, slot -> dbName, slot
                    | false, _ when Set.contains dbName newKeys -> dbName, ref Map.empty
                    | false, _ -> raise (LockWaitTimeout dbName))
                |> Seq.toList

            let rec withSlots remaining publish =
                match remaining with
                | [] -> publish ()
                | (dbName, slot) :: tail ->
                    if not (Monitor.TryEnter(slot, timeout)) then
                        raise (LockWaitTimeout dbName)

                    try
                        withSlots tail publish
                    finally
                        Monitor.Exit slot

            withSlots databases (fun () ->
                for dbName, slot in databases do
                    if not (Set.contains dbName newKeys) then
                        match store.Databases.TryGetValue dbName with
                        | true, current when obj.ReferenceEquals(current, slot) -> ()
                        | _ -> raise (LockWaitTimeout dbName)

                if validateWholeSnapshot then
                    for dbName, slot in databases do
                        match Map.tryFind dbName baseCatalog with
                        | Some baseDb when not (obj.ReferenceEquals(slot.Value, baseDb) || onlyFullTextCacheSynced baseDb slot.Value) ->
                            raise (LockWaitTimeout dbName)
                        | _ -> ()

                    if store.ForeignKeyChecks then
                        validateCatalogForeignKeys baseCatalog batchCatalog

                let publicationPlan =
                    changedKeys
                    |> Seq.map (fun dbName ->
                        let _, slot = databases |> List.find (fun (name, _) -> name = dbName)
                        let database =
                            match Map.tryFind dbName baseCatalog, Map.tryFind dbName batchCatalog with
                            | Some baseDb, None when obj.ReferenceEquals(slot.Value, baseDb) -> None
                            | None, Some batchDb when not (store.Databases.ContainsKey dbName) -> Some batchDb
                            | Some baseDb, Some batchDb -> Some(mergeDatabase dbName baseDb batchDb slot.Value)
                            | _ -> raise (LockWaitTimeout dbName)
                        let database =
                            if publishCachedTerms then database |> Option.map (publishDatabaseCachedTerms slot.Value)
                            else database
                        dbName, slot, database)
                    |> Seq.toList

                publishCatalogRoots store (fun () ->
                    for dbName, slot, database in publicationPlan do
                        match database with
                        | Some database when Set.contains dbName newKeys ->
                            slot.Value <- database
                            store.Databases.TryAdd(dbName, slot) |> ignore
                        | Some database -> slot.Value <- database
                        | None -> store.Databases.TryRemove dbName |> ignore)

                prepareCommit store snapshot)

        let acknowledge =
            if needsCatalogLock then lock store.Lock publish else publish ()

        acknowledge ()
    else
        prepareCommit store snapshot |> fun acknowledge -> acknowledge ()

let commitCatalogIntoWithTimeout (timeout: TimeSpan) (publishFlat: bool) (store: Store) (baseCatalog: Catalog) (snapshot: Store) : unit =
    withReferentialSchemaLock SharedAccess store (fun () ->
        commitCatalogIntoWith timeout false (not publishFlat) (prepareTransactionEventsWith publishFlat) store baseCatalog snapshot)

let commitCatalogInto (store: Store) (baseCatalog: Catalog) (snapshot: Store) : unit =
    withReferentialSchemaLock SharedAccess store (fun () ->
        commitCatalogIntoWith (Fsdb.Limits.lockWaitTimeout ()) false true prepareTransactionEvents store baseCatalog snapshot)

let commitSerializableCatalogIntoWithTimeout
    (timeout: TimeSpan)
    (publishFlat: bool)
    (store: Store)
    (baseCatalog: Catalog)
    (snapshot: Store)
    : unit =
    withReferentialSchemaLock ExclusiveAccess store (fun () ->
        commitCatalogIntoWith timeout true (not publishFlat) (prepareTransactionEventsWith publishFlat) store baseCatalog snapshot)

let commitSerializableCatalogInto (store: Store) (baseCatalog: Catalog) (snapshot: Store) : unit =
    withReferentialSchemaLock ExclusiveAccess store (fun () ->
        commitCatalogIntoWith (Fsdb.Limits.lockWaitTimeout ()) true true prepareTransactionEvents store baseCatalog snapshot)

let prepareXa
    (store: Store)
    (xid: Xa.Xid)
    (validateWholeSnapshot: bool)
    (baseCatalog: Catalog)
    (snapshot: Store)
    : bool =
    let events = transactionEvents snapshot
    // In-memory transactions can have row rollback work without a buffered event stream.
    let retainsLocks = not events.IsEmpty || transactionRollbackWork snapshot > 0L
    let transactionLocks =
        if retainsLocks then snapshot.TransactionLocks else None

    let lockClaims =
        transactionLocks
        |> Option.map (fun context -> lock context.LockClaims (fun () -> context.LockClaims |> Seq.sort |> List.ofSeq))
        |> Option.defaultValue []

    let prepared =
        { BaseCatalog = baseCatalog
          Catalog = snapshot.Catalog
          Events = events
          LockClaims = lockClaims
          ValidateWholeSnapshot = validateWholeSnapshot && not events.IsEmpty
          TransactionLocks = transactionLocks }

    lock store.PreparedXas (fun () ->
        if store.PreparedXas.TryAdd(xid, prepared) then
            try
                persistXaControl store (XaPrepared(xid, prepared.ValidateWholeSnapshot, lockClaims, events))
            with error ->
                store.PreparedXas.TryRemove xid |> ignore
                raise error

            // The prepared XID stays recoverable even when there is no work left to lock.
            if not retainsLocks then releaseTransactionLocks snapshot
            else
                transactionLocks |> Option.iter (fun context ->
                    store.ConsistentReadViews.TryRemove context.Owner |> ignore)
            true
        else
            false)

let preparedXas (store: Store) : (Xa.Xid * PreparedXa) list =
    lock store.PreparedXas (fun () ->
        store.PreparedXas
        |> Seq.map (fun entry -> entry.Key, entry.Value)
        |> List.ofSeq)

/// Maps durable logical claims onto this process's lock stripes before the
/// recovered store becomes visible to sessions.
let internal restorePreparedXaLocks (store: Store) : unit =
    lock store.PreparedXas (fun () ->
        let branches =
            store.PreparedXas
            |> Seq.map (fun entry -> entry.Key, entry.Value)
            |> List.ofSeq

        for xid, prepared in branches do
            // Older snapshots and WAL records may contain locks for an empty branch.
            if prepared.Events.IsEmpty then
                store.PreparedXas.[xid] <-
                    { prepared with LockClaims = []; ValidateWholeSnapshot = false }
            elif prepared.TransactionLocks.IsNone && not prepared.LockClaims.IsEmpty then
                let snapshot = beginTransactionContext store

                try
                    prepared.LockClaims
                    |> List.groupBy (function
                        | SharedRowLock(database, table, _)
                        | ExclusiveRowLock(database, table, _)
                        | ExclusiveKeyLock(database, table, _) -> database, table)
                    |> List.iter (fun ((database, table), claims) ->
                        let sharedRowIds =
                            claims
                            |> List.choose (function
                                | SharedRowLock(_, _, rowId) -> Some rowId
                                | ExclusiveRowLock _
                                | ExclusiveKeyLock _ -> None)

                        let rowIds =
                            claims
                            |> List.choose (function
                                | ExclusiveRowLock(_, _, rowId) -> Some rowId
                                | SharedRowLock _
                                | ExclusiveKeyLock _ -> None)

                        let keys =
                            claims
                            |> List.choose (function
                                | ExclusiveKeyLock(_, _, key) -> Some key
                                | SharedRowLock _
                                | ExclusiveRowLock _ -> None)

                        acquireTransactionReadTargets
                            TimeSpan.Zero
                            snapshot
                            database
                            table
                            ShareLock
                            WaitForLocks
                            sharedRowIds
                        |> ignore

                        acquireTransactionWriteTargets TimeSpan.Zero snapshot database table rowIds keys)

                    store.PreparedXas.[xid] <-
                        { prepared with
                            TransactionLocks = snapshot.TransactionLocks }
                with error ->
                    releaseTransactionLocks snapshot
                    raise error)

let commitPreparedXaWithTimeout (timeout: TimeSpan) (store: Store) (xid: Xa.Xid) : bool =
    lock store.PreparedXas (fun () ->
        match store.PreparedXas.TryGetValue xid with
        | false, _ -> false
        | true, prepared ->
            let pending = ResizeArray(prepared.Events)

            let snapshot =
                { transactionSnapshotFromCatalog store prepared.Catalog with
                    PendingEvents = Some pending
                    TransactionLocks = prepared.TransactionLocks }

            withReferentialSchemaLock ExclusiveAccess store (fun () ->
                commitCatalogIntoWith
                    timeout
                    prepared.ValidateWholeSnapshot
                    true
                    (prepareXaCommitEvents xid)
                    store
                    prepared.BaseCatalog
                    snapshot)

            store.PreparedXas.TryRemove xid |> ignore
            releaseTransactionLocks snapshot
            true)

let rollbackPreparedXa (store: Store) (xid: Xa.Xid) : PreparedXa option =
    lock store.PreparedXas (fun () ->
        match store.PreparedXas.TryGetValue xid with
        | false, _ -> None
        | true, prepared ->
            persistXaControl store (XaRolledBack xid)
            store.PreparedXas.TryRemove xid |> ignore

            prepared.TransactionLocks
            |> Option.iter (fun locks -> releaseTransactionLocks { store with TransactionLocks = Some locks })

            Some prepared)

let private withPointUpdateDatabase
    (store: Store)
    (dbName: string)
    (tableName: string)
    (rowIds: RowId list)
    (eventsOf: 'a -> CommitEvent list)
    (refresh: unit -> bool)
    (claimKeys: Database * 'a -> (Database * 'a -> Result<'a, StorageError>) -> Result<'a, StorageError>)
    (operation: Database -> Result<Database * 'a, StorageError>)
    : Result<'a, StorageError> =
    match store.Databases.TryGetValue dbName with
    | false, _ -> Error(NoSuchDatabase dbName)
    | true, slot ->
        let rowIds = List.distinct rowIds
        let tableKey = normalizeTableName tableName
        let baseDb = slot.Value

        // The destination key may wait for another transaction. Claim it
        // before taking the database cell needed by that transaction's commit.
        operation baseDb
        |> Result.bind (fun prepared -> claimKeys prepared (fun (batchDb, result) ->
            let refreshed = refresh ()
            let publishInto (currentSlot: Database ref) =
                lock currentSlot (fun () ->
                    let attached =
                        match store.Databases.TryGetValue dbName with
                        | true, current -> obj.ReferenceEquals(current, currentSlot)
                        | false, _ -> false

                    let liveDb = currentSlot.Value

                    if not attached then
                        Error(NoSuchDatabase dbName)
                    elif obj.ReferenceEquals(liveDb, baseDb) then
                        publishCatalogRoots store (fun () -> currentSlot.Value <- batchDb)
                        Ok(prepareResultEvents store eventsOf result)
                    elif not rowIds.IsEmpty && canMergePointUpdate tableKey rowIds baseDb batchDb liveDb then
                        let mergedDb = mergePointUpdate dbName tableKey rowIds baseDb batchDb liveDb
                        publishCatalogRoots store (fun () -> currentSlot.Value <- mergedDb)
                        Ok(prepareResultEvents store eventsOf result)
                    else
                        Ok(
                            mergeDatabaseSlotPublishing
                                (Fsdb.Limits.lockWaitTimeout ())
                                store
                                dbName
                                currentSlot
                                baseDb
                                batchDb
                                (fun () -> prepareResultEvents store eventsOf result)
                        ))

            let published =
                if refreshed then
                    match store.Databases.TryGetValue dbName with
                    | true, current -> publishInto current
                    | false, _ -> Error(NoSuchDatabase dbName)
                else publishInto slot

            published
            |> Result.map (fun acknowledge ->
                acknowledge ()
                result)))

type private UniqueKeyMove =
    { Change: RowUpdate
      Group: IndexKeyGroup
      Key: string }

type private UpdateKeyClaims =
    { Address: TableAddress
      Target: string * string
      Original: Table
      Changes: RowUpdate list
      Moves: UniqueKeyMove list
      AdditionalKeys: string list }

type private StagedUpdate =
    { Changes: RowUpdate list
      Cascaded: Map<TableAddress, RowUpdate list>
      OriginalCatalog: Catalog
      WarningPositions: Dictionary<RowId, int> option }

let private orderedUpdateKeys table rows =
    match orderedSecondaryLockGroups table with
    | None -> []
    | Some(primary, groups) ->
        [ for declared, effective in groups do
              for change in rows do
                  if effective.Indices |> List.exists (fun index -> change.Before.[index] <> change.After.[index]) then
                      let encode indices =
                          indices |> List.map (fun index -> change.After.[index]) |> encodeEqualityValues table.Columns indices
                      yield secondaryRecordKey declared.Name change.RowId
                      yield secondaryOrderLockName declared (encode declared.Indices) (Some(encode primary)) ]

let private directAndCascadedUpdates dbName tableName direct cascaded =
    if List.isEmpty direct then cascaded
    else Map.change (tableAddress dbName tableName) (fun affected -> Some(direct @ Option.defaultValue [] affected)) cascaded

let private releasedSecondaryUniqueKeysInTable (table: Table) (rows: RowUpdate list) =
    withoutIndexExpressionDiagnostics (fun () ->
        let primary, secondary =
            uniqueKeyGroups table |> List.partition (fun group -> group.Name.Equals("PRIMARY", StringComparison.OrdinalIgnoreCase))
        let valuesChanged (row: RowUpdate) (group: IndexKeyGroup) =
            group.Indices |> List.exists (fun index -> row.Before.[index] <> row.After.[index])
        [ for row in rows do
              // Moving the primary key rewrites the secondary records even when their unique values stay the same.
              let primaryMoved =
                  primary |> List.exists (fun group ->
                      valuesChanged row group
                      && encodeUniqueKey table.Columns group row.Before <> encodeUniqueKey table.Columns group row.After)
              for group in secondary do
                  if primaryMoved || valuesChanged row group then
                      match encodeUniqueKey table.Columns group row.Before with
                      | Some key when primaryMoved || encodeUniqueKey table.Columns group row.After <> Some key ->
                          yield uniqueKeyLockName group key
                      | _ -> () ])

let private secondaryUniqueKeysForRows (table: Table) (rows: RowRemoval list) =
    withoutIndexExpressionDiagnostics (fun () ->
        [ for group in uniqueKeyGroups table do
              if not (group.Name.Equals("PRIMARY", StringComparison.OrdinalIgnoreCase)) then
                  for row in rows do
                      match encodeUniqueKey table.Columns group row.Row with
                      | Some key -> yield uniqueKeyLockName group key
                      | None -> () ])

let private mutationKeyClaims dbName tableName catalog direct cascaded =
    directAndCascadedUpdates dbName tableName direct cascaded
    |> Map.toList
    |> List.choose (fun (address, rows) ->
        tryCatalogTable address catalog
        |> Option.bind (fun table ->
            let groups = uniqueKeyGroups table
            let moves =
                withoutIndexExpressionDiagnostics (fun () ->
                    [ for change in rows do
                          for group in groups do
                              if group.Indices |> List.exists (fun index -> change.Before.[index] <> change.After.[index]) then
                                  match encodeUniqueKey table.Columns group change.After with
                                  | Some key when encodeUniqueKey table.Columns group change.Before <> Some key ->
                                      yield { Change = change; Group = group; Key = key }
                                  | _ -> () ])
            let otherKeys = releasedSecondaryUniqueKeysInTable table rows @ orderedUpdateKeys table rows
            if moves.IsEmpty && otherKeys.IsEmpty then None
            else
                Some
                    { Address = address
                      Target = catalogTableIdentity catalog address
                      Original = table
                      Changes = rows
                      Moves = moves
                      AdditionalKeys = otherKeys }))

let private updateKeyClaims dbName tableName (batch: StagedUpdate) =
    mutationKeyClaims dbName tableName batch.OriginalCatalog batch.Changes batch.Cascaded

let private currentUpdateCatalog (store: Store) =
    match prepareDynamicWriteRebase store with
    | Some(_, prepared) -> prepared.StatementCatalog
    | None -> store.Catalog

let private validateMovedUniqueKeys currentCatalog groups =
    groups
    |> List.tryPick (fun group ->
        match tryCatalogTable group.Address currentCatalog with
        | Some current when not (obj.ReferenceEquals(current, group.Original)) && sameTableSchema current group.Original ->
            let finalRows = group.Changes |> List.map (fun change -> change.RowId, change.After) |> Map.ofList
            group.Moves
            |> List.tryPick (fun move ->
                current.UniqueIndex
                |> Map.tryFind move.Group.Name
                |> Option.bind (Map.tryFind move.Key)
                |> Option.bind (fun otherId ->
                    let conflict =
                        match Map.tryFind otherId finalRows, group.Original.RowsArray.TryFind otherId with
                        | Some after, Some original when current.RowsArray.TryFind otherId = Some original ->
                            otherId <> move.Change.RowId
                            && withoutIndexExpressionDiagnostics (fun () ->
                                encodeUniqueKey current.Columns move.Group after = Some move.Key)
                        | _ -> true
                    if conflict then
                        let value = formatDuplicateUniqueValue current.Columns move.Group move.Change.After
                        Some(DuplicateKey(current.OriginalName, move.Group.Name, value))
                    else None))
        | _ -> None)
    |> function
        | Some error -> Error error
        | None -> Ok()

let private withWriteLockOwner (store: Store) body =
    match store.TransactionLocks with
    | Some owner -> body owner
    | None ->
        // An autocommit statement keeps one wait-graph identity across its
        // row locks and destination keys.
        let owner = createTransactionLockContext (store.NextLockOwnerId())
        try body owner
        finally releaseAllLockStripes owner

let private withOwnedWriteLocks owner store database table rowIds keys body =
    withWriteLocksForContext (Some owner) (Fsdb.Limits.statementLockWaitTimeout ()) true
        store database table rowIds keys body

let private occupiedSecondaryKeyByOtherOwner (store: Store) (owner: TransactionLockContext) database tableName key =
    match store.KeyLocks.TryGetValue(lockNamespaceKey database tableName) with
    | true, cache ->
        match cache.Entries.TryGetValue key with
        | true, weak ->
            match weak.TryGetTarget() with
            | true, stripe -> lock stripe.SyncRoot (fun () -> stripe.ExclusiveOwner |> Option.exists ((<>) owner.Owner))
            | _ -> false
        | _ -> false
    | _ -> false

let private recheckOccupiedSecondaryKey owner store database tableName (original: Table) onRecheck
    (group: IndexKeyGroup) encoded otherRow =
    let originalOwner = Map.find group.Name original.UniqueIndex |> Map.tryFind encoded
    if group.Name.Equals("PRIMARY", StringComparison.OrdinalIgnoreCase) || originalOwner <> Some otherRow then true
    else
        let key = uniqueKeyLockName group encoded
        let stillOccupied () =
            match tryCatalogTable (tableAddress database tableName) (currentUpdateCatalog store) with
            | Some current when sameTableSchema original current ->
                Map.find group.Name current.UniqueIndex |> Map.containsKey encoded
            | _ -> raise (LockWaitTimeout database)

        // The holder may have committed while this row's assignments ran.
        if occupiedSecondaryKeyByOtherOwner store owner database tableName key || not (stillOccupied ()) then
            withOwnedWriteLocks owner store database tableName [] [ key ] (fun () ->
                onRecheck ()
                stillOccupied ())
        else true

let private withUpdateKeyClaims owner store groups publish =
    let rec claim = function
        | [] -> publish ()
        | group :: remaining ->
            let database, table = group.Target
            let uniqueKeys = group.Moves |> List.map (fun move -> uniqueKeyLockName move.Group move.Key)
            withOwnedWriteLocks owner store database table [] (uniqueKeys @ group.AdditionalKeys) (fun () -> claim remaining)
    claim groups

let internal tryIgnoreUpdateConstraintError = function
    | (ForeignKeyParentMissing _ | ForeignKeyRestrict _ | DuplicateKey _) as error ->
        let code, message = toMySqlError error
        Diagnostics.warning code message
        true
    | _ -> false

type private UpdateConstraintPolicy =
    | RejectConstraintViolation
    | SkipConstraintViolation

/// Replay only the staged row images against current unique keys. A rejected
/// move can leave a key occupied that a later row was planning to take.
let private recheckIgnoredKeyMoves database (original: Table) (current: Table) changes =
    let uniqueGroups = uniqueKeyGroups original
    let identifyRow (change: RowUpdate) =
        let sameRow rowId = current.RowsArray.TryFind rowId = Some change.Before
        if sameRow change.RowId then Some change.RowId
        else
            uniqueGroups
            |> List.tryPick (fun group ->
                encodeUniqueKey current.Columns group change.Before
                |> Option.bind (fun key -> current.UniqueIndex |> Map.tryFind group.Name |> Option.bind (Map.tryFind key))
                |> Option.filter sameRow)

    let _, kept, rejected =
        withoutIndexExpressionDiagnostics (fun () ->
            changes
            |> foldWithCancellation (fun (index, kept, rejected) change ->
                match identifyRow change with
                | None -> raise (LockWaitTimeout database)
                | Some rowId ->
                    match validateUpdatedUniqueKeys current uniqueGroups index rowId change.After with
                    | Error error -> index, kept, (change.RowId, error) :: rejected
                    | Ok row ->
                        let index = reindexUniqueRow current.Columns uniqueGroups (Some(rowId, change.Before)) (Some(rowId, row)) index
                        index, change :: kept, rejected)
                (current.UniqueIndex, [], []))
    List.rev kept, List.rev rejected

let private rebuildAcceptedUpdates (original: Table) changes =
    let rows = original.RowsArray.ToBuilder()
    let uniqueGroups = uniqueKeyGroups original
    let secondaryGroups = secondaryKeyGroups original
    let index, secondary, order =
        withoutIndexExpressionDiagnostics (fun () ->
            changes
            |> foldWithCancellation (fun (index, secondary, order) (change: RowUpdate) ->
                rows.[change.RowId] <- change.After
                reindexRow original.Columns uniqueGroups secondaryGroups
                    (Some(change.RowId, change.Before)) (Some(change.RowId, change.After)) index secondary order)
                (original.UniqueIndex, original.SecondaryIndex, original.SecondaryOrder))
    publishRows original
        { original with
            RowsArray = rows.DrainToImmutable()
            UniqueIndex = index
            SecondaryIndex = secondary
            SecondaryOrder = order }

let private withCheckedUpdateDestinations owner store policy groups replaceTable (batch, result: StagedUpdate) publish =
    withUpdateKeyClaims owner store groups (fun () ->
        match policy, groups with
        | _, [] -> publish (batch, result)
        | RejectConstraintViolation, _ ->
            validateMovedUniqueKeys (currentUpdateCatalog store) groups
            |> Result.bind (fun () -> publish (batch, result))
        | SkipConstraintViolation, [group] when not group.Moves.IsEmpty && Map.isEmpty result.Cascaded ->
            match tryCatalogTable group.Address (currentUpdateCatalog store) with
            | Some current when not (obj.ReferenceEquals(current, group.Original)) && sameTableSchema current group.Original ->
                let kept, rejected = recheckIgnoredKeyMoves group.Address.Database group.Original current result.Changes
                if rejected.IsEmpty then publish (batch, result)
                else
                    let position rowId =
                        match result.WarningPositions with
                        | Some positions ->
                            match positions.TryGetValue rowId with
                            | true, before -> ValueSome before
                            | _ -> ValueNone
                        | None -> ValueNone
                    rejected
                    |> List.map (fun (rowId, error) ->
                        let code, message = toMySqlError error
                        position rowId, code, message)
                    |> Diagnostics.recordWarningsAt
                    let table = rebuildAcceptedUpdates group.Original kept
                    publish (replaceTable group.Address table batch, { result with Changes = kept })
            | _ -> publish (batch, result)
        | SkipConstraintViolation, _ -> publish (batch, result))

let private withStagedCatalogSlots (store: Store) (dbName: string) body =
    let catalog = store.Catalog
    if catalogHasQualifiedForeignKeysAffecting catalog (Set.singleton (dbName.ToLowerInvariant())) then
        withCurrentCatalogSlots store dbName body
    else
        match tryCatalogDatabaseEntry dbName catalog with
        | Some(name, _) ->
            match store.Databases.TryGetValue name with
            | true, slot ->
                lock slot (fun () ->
                    match store.Databases.TryGetValue name with
                    | true, current when obj.ReferenceEquals(current, slot) ->
                        body [ name, slot ] (Map.add name slot.Value catalog)
                    | _ -> raise (LockWaitTimeout dbName))
            | false, _ -> raise (LockWaitTimeout dbName)
        | None -> body [] catalog

let private withStagedCatalogPublishing
    (store: Store)
    dbName
    stageOutsideLocks
    eventsOf
    (operation: Catalog -> Database -> Result<Catalog * 'result, StorageError>)
    keysOf
    claimKeys
    =
    let publishAfterKeyWait baseCatalog batchCatalog result keys () =
        claimKeys keys (batchCatalog, result) (fun (batchCatalog, result) ->
            // Preserve the key holder's committed changes when rebasing the statement.
            match prepareDynamicWriteRebase store with
            | Some(rebase, prepared) -> applyDynamicWriteRebase store rebase prepared
            | None -> ()

            let acknowledge =
                withReferentialSchemaLock SharedAccess store (fun () ->
                    withStagedCatalogSlots store dbName (fun slots liveCatalog ->
                        let merged =
                            (liveCatalog, batchCatalog)
                            ||> Map.fold (fun catalog database batch ->
                                let original = Map.find database baseCatalog
                                if obj.ReferenceEquals(original, batch) then catalog
                                else
                                    match List.tryFind (fst >> (=) database) slots with
                                    | None -> raise (LockWaitTimeout database)
                                    | Some(_, slot) ->
                                        Map.add database (mergeDatabase database original batch slot.Value) catalog)

                        let catalogUnchanged =
                            baseCatalog.Count = liveCatalog.Count
                            && (baseCatalog |> Map.forall (fun name original ->
                                liveCatalog |> Map.tryFind name |> Option.exists (fun live -> obj.ReferenceEquals(original, live))))
                        if store.ForeignKeyChecks && not catalogUnchanged then
                            validateCatalogForeignKeys liveCatalog merged

                        publishExistingCatalog store slots merged
                        prepareResultEvents store eventsOf result))
            acknowledge ()
            Ok result)

    let stage (slots: (string * Database ref) list) baseCatalog =
        match tryCatalogDatabase dbName baseCatalog with
        | None -> Error(NoSuchDatabase dbName)
        | Some database ->
            operation baseCatalog database
            |> Result.map (fun (batchCatalog, result) ->
                match keysOf result with
                | [] when not stageOutsideLocks ->
                    publishCatalogRoots store (fun () ->
                        for name, slot in slots do
                            slot.Value <- overlayChangedTables baseCatalog.[name] batchCatalog.[name] slot.Value)
                    let acknowledge = prepareResultEvents store eventsOf result
                    fun () -> acknowledge (); Ok result
                | keys -> publishAfterKeyWait baseCatalog batchCatalog result keys)

    let withSlots body =
        withReferentialSchemaLock SharedAccess store (fun () ->
            withStagedCatalogSlots store dbName body)

    let prepared =
        if stageOutsideLocks then
            // Transaction-private roots are immutable. A collision can wait during staging,
            // so capture the catalog first and take the slots again only to publish.
            stage [] (withSlots (fun _ catalog -> catalog))
        else withSlots stage

    prepared |> Result.bind (fun publish -> publish ())

/// Deletes every candidate matching `predicate`. Predicate errors abort the
/// operation; enabled foreign-key checks apply each referencing ON DELETE
/// action. `None` scans the table, while supplied identities are resolved
/// from the current table root and rechecked before removal.
let private deleteRowsCore
    (store: Store)
    (dbName: string)
    (tableName: string)
    (candidates: (RowId * Value[]) list option)
    (predicate: RowId -> Value[] -> Result<bool, StorageError>)
    : Result<int, StorageError> =
    let eventsOf
         (_,
         (catalog: Catalog),
         (removed: Map<TableAddress, RowRemoval list>),
         (blanked: Map<TableAddress, RowUpdate list>))
        =
        [ for KeyValue(address, rows) in removed do
              if not rows.IsEmpty then
                  let database, table = catalogTableIdentity catalog address
                  RowsDeletedById(database, table, rows)

          for KeyValue(address, changes) in blanked do
              if not changes.IsEmpty then
                  let database, table = catalogTableIdentity catalog address
                  RowsUpdatedById(database, table, changes) ]

    let operation catalog db =
        captureIndexExpressionError (fun () -> withIndexExpressionDiagnostics store (fun () ->
            let key = normalizeTableName tableName
            let address = tableAddress dbName key

            virtualWriteGuard store dbName tableName
            |> Result.bind (fun () -> tryGetTable dbName db tableName)
            |> Result.bind (fun table ->
                let rows =
                    candidates
                    |> Option.map (fun candidates ->
                        candidates
                        |> List.map fst
                        |> List.distinct
                        |> List.choose (tryRowWithId table))
                    |> Option.defaultWith (fun () -> table.RowsArray.Indexed |> List.ofSeq)

                rows
                |> traverse (fun (rowId, row) -> predicate rowId row |> Result.map (fun keep -> keep, (rowId, row)))
                |> Result.bind (fun flagged ->
                    let toDelete = flagged |> List.filter fst |> List.map snd

                    cascadeDelete store.ForeignKeyChecks catalog address toDelete
                    |> Result.map (fun (catalog', removed, blanked) -> catalog', (toDelete.Length, catalog, removed, blanked))))))

    let releasedKeys (_, catalog, removed, blanked) =
        let addresses = Seq.append (Map.keys removed) (Map.keys blanked) |> Set.ofSeq
        addresses
        |> Seq.choose (fun address ->
            tryCatalogTable address catalog
            |> Option.bind (fun table ->
                let deleted = Map.tryFind address removed |> Option.defaultValue []
                let changed = Map.tryFind address blanked |> Option.defaultValue []
                let deletedIds = List.map _.RowId deleted
                let records =
                    orderedSecondaryLockKeys table
                    |> List.collect (fun (index, _) -> secondaryRecordKeys index deletedIds)
                let keys = secondaryUniqueKeysForRows table deleted @ releasedSecondaryUniqueKeysInTable table changed
                match records @ keys @ orderedUpdateKeys table changed with
                | [] -> None
                | keys -> Some(catalogTableIdentity catalog address, keys)))
        |> List.ofSeq

    let result =
        withWriteLockOwner store (fun owner ->
            let rec claim keys prepared publish =
                match keys with
                | [] -> publish prepared
                | ((database, table), keys) :: rest ->
                    withOwnedWriteLocks owner store database table [] keys (fun () -> claim rest prepared publish)
            let ids = candidates |> Option.map (List.map fst) |> Option.defaultWith (fun () -> fullScanRowIds store dbName tableName)
            withOwnedWriteLocks owner store dbName tableName ids [] (fun () ->
                withStagedCatalogPublishing store dbName false eventsOf operation releasedKeys claim))

    match result with
    | Ok(affected, _, _, _) -> Ok affected
    | Error e -> Error e

let deleteRows
    (store: Store)
    (dbName: string)
    (tableName: string)
    (predicate: Value[] -> Result<bool, StorageError>)
    : Result<int, StorageError> =
    deleteRowsCore store dbName tableName None (fun _ row -> predicate row)

let deleteRowsCandidates
    (store: Store)
    (dbName: string)
    (tableName: string)
    (candidates: (RowId * Value[]) list)
    (predicate: Value[] -> Result<bool, StorageError>)
    : Result<int, StorageError> =
    deleteRowsCore store dbName tableName (Some candidates) (fun _ row -> predicate row)

let internal deleteRowsCandidatesById store dbName tableName candidates predicate =
    deleteRowsCore store dbName tableName (Some candidates) predicate

let private withQualifiedUpdatePublishing owner store dbName stageOutsideLocks policy tableName eventsOf operation =
    withStagedCatalogPublishing store dbName stageOutsideLocks eventsOf operation (updateKeyClaims dbName tableName)
        (fun keys batch publish -> withCheckedUpdateDestinations owner store policy keys setCatalogTable batch publish)

/// Upserts through the collation-aware unique indexes. MySQL counts a changed
/// match as two affected rows; an unchanged match counts as one only with
/// CLIENT_FOUND_ROWS, otherwise zero.
let rec upsertRows
    (store: Store)
    (dbName: string)
    (tableName: string)
    (columns: string list option)
    (rowsIn: Value list list)
    (prepare: Set<int> -> Value[] -> Result<Value[], StorageError>)
    (applyUpdate: Value[] -> Value[] -> Result<Value[], StorageError>)
    (foundRows: bool)
    : Result<InsertOutcome, StorageError> =
    upsertRowsWithOrdinal
        store
        dbName
        tableName
        columns
        rowsIn
        prepare
        (fun _ existing candidate -> applyUpdate existing candidate)
        None
        foundRows

and upsertRowsWithOrdinal
    (store: Store)
    (dbName: string)
    (tableName: string)
    (columns: string list option)
    (rowsIn: Value list list)
    (prepare: Set<int> -> Value[] -> Result<Value[], StorageError>)
    (applyUpdate: int -> Value[] -> Value[] -> Result<Value[], StorageError>)
    (assignedColumns: Set<int> option)
    (foundRows: bool)
    : Result<InsertOutcome, StorageError> =
    upsertRowsWithOrdinalChecked store dbName tableName columns (List.map Ok rowsIn) prepare applyUpdate None assignedColumns foundRows false false StandardAllocation false

and internal upsertRowsWithOrdinalChecked
    (store: Store)
    (dbName: string)
    (tableName: string)
    (columns: string list option)
    (rowsIn: Result<Value list, StorageError> list)
    (prepare: Set<int> -> Value[] -> Result<Value[], StorageError>)
    (applyUpdate: int -> Value[] -> Value[] -> Result<Value[], StorageError>)
    (checkChangedRow: (Value[] -> Value[] -> Result<Value[], StorageError>) option)
    (assignedColumns: Set<int> option)
    (foundRows: bool)
    (ignoreDuplicates: bool)
    (ignoreViewCheck: bool)
    (allocation: UpsertAllocation)
    (incomingClaimed: bool)
    : Result<InsertOutcome, StorageError> =
        let key = normalizeTableName tableName

        let eventsOf
            (summary: UpsertSummary,
             cascaded: Map<TableAddress, RowUpdate list>,
             catalog: Catalog)
            =
            [ if not summary.InsertedRows.IsEmpty then
                  RowsInserted(dbName, tableName, summary.InsertedRows)

              if not summary.UpdatedRows.IsEmpty then
                  RowsUpdatedById(dbName, tableName, summary.UpdatedRows)

              for nextId in Option.toList summary.AutoIncrementAdvance do
                  AutoIncrementAdvanced(dbName, tableName, nextId)

              for KeyValue(address, changes) in cascaded do
                  if not changes.IsEmpty then
                      let database, table = catalogTableIdentity catalog address
                      RowsUpdatedById(database, table, changes) ]

        let canWait = rowsIn.Length = 1 && dynamicWriteRebaseActive store
        let operation owner catalog db =
            virtualWriteGuard store dbName tableName
            |> Result.bind (fun () -> tryGetTable dbName db tableName)
            |> Result.bind (fun table ->
                let resolveConflict =
                    if canWait then recheckOccupiedSecondaryKey owner store dbName tableName table ignore
                    else fun _ _ _ -> true
                upsertRowsInTable store dbName catalog key table resolveConflict columns rowsIn prepare applyUpdate checkChangedRow assignedColumns foundRows ignoreDuplicates ignoreViewCheck allocation)
            |> Result.map (fun (catalog', cascaded, summary) -> catalog', (summary, cascaded, catalog))

        let keysOf ((summary: UpsertSummary), cascaded, catalog) =
            mutationKeyClaims dbName tableName catalog summary.UpdatedRows cascaded

        let ignoredLateDuplicate ((summary: UpsertSummary), _, catalog) =
            let reserved = summary.ReservedAutoIncrement
            let address = tableAddress dbName tableName
            let reservedCatalog =
                match reserved, tryCatalogTable address catalog with
                | Some nextId, Some table -> setCatalogTable address { table with NextAutoId = nextId } catalog
                | _ -> catalog
            let skipped =
                { summary with
                    LastInsertId = 0L
                    GeneratedId = None
                    Affected = if foundRows then 1 else 0
                    InsertedRows = []
                    UpdatedRows = []
                    AutoIncrementAdvance = reserved }
            reservedCatalog, (skipped, Map.empty, catalog)

        let result =
            captureIndexExpressionError (fun () ->
                withIndexExpressionDiagnostics store (fun () ->
                    withWriteLockOwner store (fun owner ->
                        let claimKeys groups batch publish =
                            withUpdateKeyClaims owner store groups (fun () ->
                                match validateMovedUniqueKeys (currentUpdateCatalog store) groups, rowsIn with
                                | Error(DuplicateKey _ as error), [_] when ignoreDuplicates ->
                                    // A single rejected candidate has no later row that could have observed its staged keys.
                                    warnIgnoredUpsert error
                                    publish (ignoredLateDuplicate (snd batch))
                                | Error error, _ -> Error error
                                | Ok (), _ -> publish batch)
                        let publish () = withStagedCatalogPublishing store dbName canWait eventsOf (operation owner) keysOf claimKeys
                        if incomingClaimed then publish ()
                        else
                            let lockRows = rowsIn |> List.choose (Result.toOption >> Option.map (List.map Some))
                            match tryUpsertLockTargets store dbName tableName columns lockRows with
                            | Some targets when not lockRows.IsEmpty ->
                                withInsertLocksUsing (Some owner) store dbName tableName targets.RowIds targets.Keys publish
                            | _ -> publish ())))

        match result with
        | Ok(summary, _, _) ->
            Ok {
                LastInsertId = summary.LastInsertId
                GeneratedId = summary.GeneratedId
                Affected = summary.Affected
                InsertedRows = summary.InsertedRows
                IgnoredErrors = []
            }
        | Error e -> Error e

/// Resolve each candidate against the keys left by the preceding candidate,
/// including any rejected move after a wait. Publication to the caller's
/// private statement snapshot allows a fatal error to discard every change.
let private upsertRowsInStatement store dbName tableName rows prepareCandidate applyUpdate checkChangedRow
    assignedColumns foundRows ignoreDuplicates ignoreViewCheck =
    let step result (ordinal, values) =
        result
        |> Result.bind (fun (firstGenerated, lastExplicit, affected, inserted) ->
            Diagnostics.withRowNumber (ordinal + 1) (fun () ->
                match prepareCandidate values with
                | Error error when ignoreViewCheck && isViewCheckError error ->
                    warnIgnoredUpsert error
                    Ok(firstGenerated, lastExplicit, affected, inserted)
                | Error error -> Error error
                | Ok((candidate: PreparedInsertCandidate), allocation) ->
                    let incomingClaimed = claimPreparedInsertWriteTargets tryUpsertLockTargets store dbName tableName [ candidate.Values ]
                    upsertRowsWithOrdinalChecked
                        store dbName tableName None [ Ok(Array.toList candidate.Values) ] (fun _ row -> Ok row)
                        (fun _ -> applyUpdate ordinal) checkChangedRow assignedColumns foundRows ignoreDuplicates ignoreViewCheck allocation incomingClaimed
                    |> Result.map (fun outcome ->
                        let assigned = if outcome.InsertedRows.IsEmpty then None else candidate.AssignedAutoId
                        let firstGenerated, lastExplicit =
                            trackAutoIncrementAssignment assigned firstGenerated lastExplicit
                        let inserted = outcome.InsertedRows |> List.fold (fun acc row -> row :: acc) inserted
                        firstGenerated, lastExplicit, affected + outcome.Affected, inserted)))

    rows
    |> List.indexed
    |> foldWithCancellation step (Ok(None, None, 0, []))
    |> Result.map (fun (firstGenerated, lastExplicit, affected, inserted) ->
        { LastInsertId = Option.defaultValue 0L (Option.orElse lastExplicit firstGenerated)
          GeneratedId = firstGenerated
          Affected = affected
          InsertedRows = List.rev inserted
          IgnoredErrors = [] })

let internal upsertRowsDynamically store dbName tableName columns rows prepare reservation applyUpdate checkChangedRow
    assignedColumns foundRows ignoreDuplicates ignoreViewCheck =
    let mode = insertCoercionMode store ignoreDuplicates
    let preparation =
        match reservation with
        | Some(input, finish, assignsAuto) ->
            reservedUpsertPreparation mode store dbName tableName columns input prepare finish
            |> Result.map (fun reserve values ->
                reserve values |> Result.map (fun row -> row.Candidate, PreparedAllocation(row, assignsAuto)))
        | None ->
            Ok(fun values ->
                prepareInsertCandidate mode store dbName tableName columns values Set.empty prepare Ok
                |> Result.map (fun candidate -> candidate, StandardAllocation))

    preparation
    |> Result.bind (fun prepareCandidate ->
        upsertRowsInStatement store dbName tableName rows prepareCandidate
            applyUpdate checkChangedRow assignedColumns foundRows ignoreDuplicates ignoreViewCheck)

let internal hasQualifiedUpdateReferences (store: Store) (database: string) =
    catalogHasQualifiedForeignKeysAffecting store.Catalog (Set.singleton (database.ToLowerInvariant()))

let internal hasReferencingForeignKeys (store: Store) database table =
    referencingForeignKeys store.Catalog (tableAddress database table) |> List.isEmpty |> not

// Constraint rejection precedes any change to the private builder or indexes.
// Candidate IDs are refreshed under publication locks; fatal failures discard the builder.
let private updateRowsCore
    (constraintPolicy: UpdateConstraintPolicy)
    (allowLiveRecheck: bool)
    (ignoreCoercion: bool)
    (assignedColumns: Set<int> option)
    (store: Store)
    (dbName: string)
    (tableName: string)
    (candidates: (RowId * Value[]) list option)
    (predicate: RowId -> Value[] -> Result<bool, StorageError>)
    (updater: Value[] -> Result<Value[], StorageError>)
    : Result<int, StorageError> =
    let eventsOf (batch: StagedUpdate) =
        [ if not batch.Changes.IsEmpty then
              RowsUpdatedById(dbName, tableName, batch.Changes)

          for KeyValue(address, updates) in batch.Cascaded do
              if not updates.IsEmpty then
                  let database, table = catalogTableIdentity batch.OriginalCatalog address
                  RowsUpdatedById(database, table, updates) ]

    let apply resolveConflict candidateRows catalog db =
        let key = normalizeTableName tableName
        let address = tableAddress dbName key

        virtualWriteGuard store dbName tableName
        |> Result.bind (fun () -> tryGetTable dbName db tableName)
        |> Result.bind (fun table ->
            let uniqueGroups = uniqueKeyGroups table
            let secondaryGroups = secondaryKeyGroups table
            let checkFks = store.ForeignKeyChecks
            let mode = temporalCoercionMode store
            let coerceRow =
                if ignoreCoercion then finalizeIgnoredUpdateRow mode table.Columns assignedColumns
                else coerceMutationRow mode table.Columns assignedColumns
            let mutable nextRowNumber = Diagnostics.currentRowNumber ()
            let withUpdateRow action =
                if ignoreCoercion then
                    let rowNumber = nextRowNumber
                    nextRowNumber <- nextRowNumber + 1
                    Diagnostics.withRowNumber rowNumber action
                else action ()
            let warningPositions =
                if constraintPolicy = SkipConstraintViolation && not uniqueGroups.IsEmpty then
                    Some(Dictionary<RowId, int>())
                else None
            let warningKeyColumns =
                match warningPositions with
                | Some _ -> uniqueGroups |> List.collect _.Indices |> List.distinct
                | None -> []
            // Finding the children of a table visits every table in the catalog.
            let participatesInForeignKeys =
                checkFks
                && not (table.ForeignKeys.IsEmpty && (referencingForeignKeys catalog address).IsEmpty)

            // Failed statements discard the private builder, keeping
            // partial page rewrites outside the published catalog.
            let builder = table.RowsArray.ToBuilder()

            let step acc (rowId, row) =
                acc
                |> Result.bind
                    (fun (changesRev: RowUpdate list,
                          index: Map<string, Map<string, RowId>>,
                          secondaryIndex: Map<string, Map<string, Set<RowId>>>,
                          secondaryOrder: SecondaryOrder,
                          cascadeCatalog: Catalog,
                          visited: Map<TableAddress, Value[] list>,
                          cascaded: Map<TableAddress, RowUpdate list>) ->
                            let rowId =
                                match builder.TryFind rowId with
                                | Some current when obj.ReferenceEquals(current, row) -> Some rowId
                                | _ -> None

                            match rowId with
                            | None -> Ok(changesRev, index, secondaryIndex, secondaryOrder, cascadeCatalog, visited, cascaded)
                            | Some rowId ->
                                predicate rowId row
                                |> Result.bind (fun keep ->
                                    if not keep then
                                        Ok(changesRev, index, secondaryIndex, secondaryOrder, cascadeCatalog, visited, cascaded)
                                    else
                                        withUpdateRow (fun () -> updater row |> Result.bind (coerceRow row))
                                        |> Result.bind (fun newRow ->
                                            validateUpdatedUniqueKeysWith (resolveConflict table) table uniqueGroups index rowId newRow
                                            |> Result.bind (fun newRow ->
                                                (if participatesInForeignKeys then
                                                     let currentDatabase = tryCatalogDatabase address.Database cascadeCatalog |> Option.get
                                                     checkFkParents cascadeCatalog dbName currentDatabase table (Some row) newRow
                                                     |> Result.bind (fun () ->
                                                         cascadeUpdateVisited true cascadeCatalog visited cascaded address table.Columns row newRow)
                                                 else
                                                     Ok(cascadeCatalog, visited, cascaded))
                                                |> Result.map (fun (cascadeCatalog', visited', cascaded') ->
                                                    let index, secondaryIndex, secondaryOrder = reindexRow table.Columns uniqueGroups secondaryGroups (Some(rowId, row)) (Some(rowId, newRow)) index secondaryIndex secondaryOrder
                                                    newRow, index, secondaryIndex, secondaryOrder, cascadeCatalog', visited', cascaded'))
                                            |> function
                                                | Ok accepted -> Ok(Some accepted)
                                                | Error error when constraintPolicy = SkipConstraintViolation && tryIgnoreUpdateConstraintError error -> Ok None
                                                | Error error -> Error error)
                                        |> Result.map (function
                                        | None -> changesRev, index, secondaryIndex, secondaryOrder, cascadeCatalog, visited, cascaded
                                        | Some(newRow, index', secondaryIndex', secondaryOrder', cascadeCatalog', visited', cascaded') ->
                                            builder.[rowId] <- newRow
                                            (if newRow <> row then
                                                 match warningPositions with
                                                 | Some positions when warningKeyColumns |> List.exists (fun i -> row.[i] <> newRow.[i]) ->
                                                     match Diagnostics.warningPosition () with
                                                     | ValueSome position -> positions.[rowId] <- position
                                                     | ValueNone -> ()
                                                 | _ -> ()
                                                 { RowId = rowId
                                                   Before = row
                                                   After = newRow }
                                                 :: changesRev
                                             else
                                                 changesRev),
                                            index',
                                            secondaryIndex',
                                            secondaryOrder',
                                            cascadeCatalog',
                                            visited',
                                            cascaded')))

            candidateRows
            |> Option.defaultWith (fun () -> table.RowsArray.Indexed |> List.ofSeq)
            |> foldWithCancellation step (Ok([], table.UniqueIndex, table.SecondaryIndex, table.SecondaryOrder, catalog, Map.empty, Map.empty))
            |> Result.map (fun (changesRev, index, secondaryIndex, secondaryOrder, cascadeCatalog, _visited, cascaded) ->
                let updated = publishRows table { table with RowsArray = builder.DrainToImmutable(); UniqueIndex = index; SecondaryIndex = secondaryIndex; SecondaryOrder = secondaryOrder }
                let batch =
                    { Changes = List.rev changesRev
                      Cascaded = cascaded
                      OriginalCatalog = catalog
                      WarningPositions = warningPositions }
                setCatalogTable address updated cascadeCatalog, batch))

    let publish owner =
        let canWait = allowLiveRecheck || dynamicWriteRebaseActive store
        let mutable needsRefresh = false
        let resolveConflict table =
            if canWait then recheckOccupiedSecondaryKey owner store dbName tableName table (fun () -> needsRefresh <- true)
            else fun _ _ _ -> true
        let apply = apply resolveConflict
        let refresh () =
            if not needsRefresh then false
            else
                match prepareDynamicWriteRebase store with
                | Some(rebase, prepared) ->
                    applyDynamicWriteRebase store rebase prepared
                    true
                | None -> false

        let qualifiedForeignKeys =
            catalogHasQualifiedForeignKeysAffecting store.Catalog (Set.singleton (dbName.ToLowerInvariant()))
        let claimMovedKeys ((_, result) as prepared) publish =
            let replaceTable address table db = Map.add address.Table table db
            withCheckedUpdateDestinations owner store constraintPolicy (updateKeyClaims dbName tableName result)
                replaceTable prepared publish
        let publishPrepared rowIds applyRows =
            let operation db =
                let catalog = setCatalogDatabase dbName db store.Catalog
                applyRows catalog db
                |> Result.map (fun (updatedCatalog, result) -> tryCatalogDatabase dbName updatedCatalog |> Option.get, result)
            withPointUpdateDatabase store dbName tableName rowIds eventsOf refresh claimMovedKeys operation

        match candidates with
        | None ->
            withOwnedWriteLocks owner store dbName tableName (fullScanRowIds store dbName tableName) [] (fun () ->
                if qualifiedForeignKeys then
                    withQualifiedUpdatePublishing owner store dbName canWait constraintPolicy tableName eventsOf (apply None)
                else publishPrepared [] (apply None))
        | Some rows ->
            let rowIds = rows |> List.map fst
            let refreshCandidates (db: Database) =
                db
                |> Map.tryFind (normalizeTableName tableName)
                |> Option.map (fun table ->
                    rowIds
                    |> List.distinct
                    |> List.choose (tryRowWithId table))
                |> Option.defaultValue []
            let applyRefreshed catalog db = apply (Some(refreshCandidates db)) catalog db

            // Refresh only inside publication locks, retaining the requested row order.
            withOwnedWriteLocks owner store dbName tableName rowIds [] (fun () ->
                if qualifiedForeignKeys then
                    withQualifiedUpdatePublishing owner store dbName canWait constraintPolicy tableName eventsOf applyRefreshed
                else
                    publishPrepared rowIds applyRefreshed)

    let result =
        captureIndexExpressionError (fun () ->
            withIndexExpressionDiagnostics store (fun () -> withWriteLockOwner store publish))

    match result with
    | Ok batch -> Ok batch.Changes.Length
    | Error e -> Error e

/// Updates matching rows atomically, failing the statement on a constraint violation.
let updateRows store database table candidates predicate updater =
    updateRowsCore RejectConstraintViolation false false None store database table candidates (fun _ row -> predicate row) updater

let internal updateRowsWithAssignments store database table candidates predicate assignedColumns updater =
    updateRowsCore RejectConstraintViolation false false (Some assignedColumns) store database table candidates (fun _ row -> predicate row) updater

let internal updateRowsWithAssignmentsById allowLiveRecheck store database table candidates predicate assignedColumns ignoreCoercion updater =
    updateRowsCore RejectConstraintViolation allowLiveRecheck ignoreCoercion (Some assignedColumns) store database table candidates predicate updater

/// Skips ignorable constraint failures while retaining accepted rows in one publication.
let internal updateRowsIgnoringConstraints store database table candidates predicate updater =
    updateRowsCore SkipConstraintViolation false true None store database table candidates (fun _ row -> predicate row) updater

let internal updateRowsIgnoringConstraintsWithAssignments store database table candidates predicate assignedColumns updater =
    updateRowsCore SkipConstraintViolation false true (Some assignedColumns) store database table candidates (fun _ row -> predicate row) updater

let internal updateRowsIgnoringConstraintsWithAssignmentsById allowLiveRecheck store database table candidates predicate assignedColumns updater =
    updateRowsCore SkipConstraintViolation allowLiveRecheck true (Some assignedColumns) store database table candidates predicate updater

/// Per-snapshot memo of `RowsArray` as a `Value[] list`, keyed by the
/// `Table` instance itself: `Executor`'s row pipeline is list-based and
/// materializes every scan with `List.ofSeq`. Caching avoids rebuilding
/// the list for repeated scans of an unchanged table. Weak keys keep the
/// cache lifetime aligned with the immutable table root.
let private rowsListCache = System.Runtime.CompilerServices.ConditionalWeakTable<Table, Value[] list>()

let private rowsList (table: Table) : Value[] list =
    rowsListCache.GetValue(table, fun t -> List.ofSeq t.RowsArray)

let hashPartitionIndex (partitioning: HashPartitioning) (value: Value) : uint32 =
    let magnitude =
        match value with
        | VNull -> Some(1UL <<< 63)
        | VInt number when number < 0L -> Some(uint64 (-(number + 1L)) + 1UL)
        | VInt number -> Some(uint64 number)
        | VUInt number
        | VBit(_, number) -> Some number
        | VDecimal number ->
            let magnitude = Decimal.Truncate(Decimal.Abs number)
            Some(if magnitude > decimal UInt64.MaxValue then UInt64.MaxValue else uint64 magnitude)
        | VDouble number when Double.IsFinite number ->
            let magnitude = Math.Truncate(Math.Abs number)
            Some(if magnitude > float UInt64.MaxValue then UInt64.MaxValue else uint64 magnitude)
        | _ -> None

    match magnitude with
    | None -> partitioning.Count - 1u
    | Some number when not partitioning.Linear -> uint32 (number % uint64 partitioning.Count)
    | Some number ->
        let mutable mask = 1UL

        while mask < uint64 partitioning.Count do
            mask <- mask <<< 1

        let mutable partition = number &&& (mask - 1UL)

        while partition >= uint64 partitioning.Count do
            mask <- mask >>> 1
            partition <- partition &&& (mask - 1UL)

        uint32 partition

let hashPartitionNames (partitioning: HashPartitioning) =
    partitioning.OrderedNames
    |> List.mapi (fun index name -> name.ToLowerInvariant(), uint32 index)
    |> Map.ofList

/// A snapshot read: the table's columns and its rows as they were at the
/// moment of the call. Lock-free — reads `dbName`'s own slot directly (not
/// the whole-catalog `Store.Catalog` view, which would pay an O(number of
/// databases) rebuild on every single SELECT), and later writes swap in a
/// new `Database` for that slot without mutating this snapshot's row list.
/// The rows come back as the raw array-backed seq, never materialized —
/// several callers (`Executor.withGeneratedRecomputed`, upsert's
/// column-resolution probe) run this once per *write* purely for the
/// columns, so any eager per-call row copy here becomes an O(table) tax on
/// every INSERT/UPDATE. A caller that really consumes the rows as a list
/// uses `scanList` instead.
let scan (store: Store) (dbName: string) (tableName: string) : Result<ColumnDef list * Value[] seq, StorageError> =
    match store.Databases.TryGetValue dbName with
    | false, _ -> Error(NoSuchDatabase dbName)
    | true, slot ->
        match tryGetTable dbName slot.Value tableName with
        | Error e -> Error e
        | Ok table -> Ok(table.Columns, table.RowsArray :> Value[] seq)

/// As `scan`, with the rows as the memoized per-snapshot list (see
/// `rowsList`) — repeated scans of an unchanged table share one list
/// instead of re-copying the array per query. The SELECT pipeline's
/// row-materialization point (`Executor.resolveTableRef`) is the caller.
let scanList (store: Store) (dbName: string) (tableName: string) : Result<ColumnDef list * Value[] list, StorageError> =
    match store.Databases.TryGetValue dbName with
    | false, _ -> Error(NoSuchDatabase dbName)
    | true, slot ->
        match tryGetTable dbName slot.Value tableName with
        | Error e -> Error e
        | Ok table -> Ok(table.Columns, rowsList table)

let private foreignServerMissing name =
    ExpressionError(
        1477,
        sprintf "The foreign server name you are trying to reference does not exist. Data source error:  %s" name
    )

let private normalizeForeignServerOptions (options: ForeignServerOptions) =
    let host =
        options.Host
        |> Option.map (fun host ->
            let converted = Charset.transcodeText "ascii" host

            if converted <> host then
                Diagnostics.warning
                    1366
                    (sprintf "Incorrect string value: '%s' for column 'Host' at row 1" (escapedUtf8Suffix host converted))

            converted)

    { options with
        Host = host
        Database = options.Database |> Option.map normalizeUtf8mb3Text
        User = options.User |> Option.map normalizeUtf8mb3Text
        Password = options.Password |> Option.map normalizeUtf8mb3Text
        Socket = options.Socket |> Option.map normalizeUtf8mb3Text
        Owner = options.Owner |> Option.map normalizeUtf8mb3Text }

let createForeignServer store name wrapper options =
    let baseCatalog, snapshot = beginTransactionSnapshotWithBase store
    let name = normalizeUtf8mb3Text name
    let wrapper = normalizeUtf8mb3Text wrapper
    let entry = SystemCatalog.Server.create name wrapper (normalizeForeignServerOptions options)

    match insertRows snapshot "mysql" "servers" None [ entry |> SystemCatalog.Server.toRow |> Array.toList ] with
    | Ok _ ->
        commitCatalogInto store baseCatalog snapshot
        Ok()
    | Error(DuplicateKey _) ->
        Error(ExpressionError(1476, sprintf "The foreign server, %s, you are trying to create already exists." name))
    | Error error -> Error error

let alterForeignServer store name options =
    let requestedName = name
    let name = normalizeUtf8mb3Text name
    let baseCatalog, snapshot = beginTransactionSnapshotWithBase store

    match scanList snapshot "mysql" "servers" with
    | Error error -> Error error
    | Ok(_, rows) when rows |> List.exists (SystemCatalog.Server.rowMatches name) |> not ->
        Error(foreignServerMissing requestedName)
    | Ok _ ->
        let options = normalizeForeignServerOptions options

        updateRows
            snapshot
            "mysql"
            "servers"
            None
            (SystemCatalog.Server.rowMatches name >> Ok)
            (fun row ->
                row
                |> SystemCatalog.Server.tryRead
                |> Option.map (SystemCatalog.Server.withOptions options >> SystemCatalog.Server.toRow >> Ok)
                |> Option.defaultValue (Error(ExpressionError(1105, "Invalid mysql.servers row"))))
        |> Result.map (fun _ -> commitCatalogInto store baseCatalog snapshot)

let dropForeignServer store name =
    let requestedName = name
    let name = normalizeUtf8mb3Text name

    deleteRows store "mysql" "servers" (SystemCatalog.Server.rowMatches name >> Ok)
    |> Result.bind (function
        | 0 -> Error(foreignServerMissing requestedName)
        | _ -> Ok())

let internal deleteDatabaseDefaults store name =
    deleteRows store "mysql" databaseDefaultsTable (databaseDefaultsRowMatches name >> Ok)
    |> Result.map ignore

let private insertDatabaseDefaults store (name: string) (collation: Collation.Collation) =
    insertRows store "mysql" databaseDefaultsTable None [ [ VString(name.ToLowerInvariant()); VString collation.Name ] ]
    |> Result.map ignore

let internal createDatabaseWithCollation store name (collation: Collation.Collation) =
    withDatabaseDdlLock store (fun () ->
        if databaseExists store name then Error(DatabaseExists name)
        elif collation.Name = Collation.defaultCollation.Name then createDatabase store name
        else
            let baseCatalog, snapshot = beginTransactionSnapshotWithBase store
            createDatabase snapshot name
            |> Result.bind (fun () -> insertDatabaseDefaults snapshot name collation)
            |> Result.map (fun () -> commitCatalogInto store baseCatalog snapshot))

let internal alterDatabaseCollation store name (collation: Collation.Collation) =
    withDatabaseDdlLock store (fun () ->
        let baseCatalog, snapshot = beginTransactionSnapshotWithBase store
        if String.Equals(name, "mysql", StringComparison.OrdinalIgnoreCase) then Error(SystemSchemaAccess "mysql")
        elif not (databaseExists snapshot name) then Error(ExpressionError(3503, sprintf "Database '%s' doesn't exist" name))
        elif (databaseCollation baseCatalog name).Name = collation.Name then Ok()
        else
            deleteDatabaseDefaults snapshot name
            |> Result.bind (fun () ->
                if collation.Name = Collation.defaultCollation.Name then Ok()
                else insertDatabaseDefaults snapshot name collation)
            |> Result.map (fun () -> commitCatalogInto store baseCatalog snapshot))

/// WAL replay runs before live traffic can observe the store, so replay can
/// publish directly without the checked write paths or their synchronization.
let private changeTableForReplay
    (store: Store)
    (dbName: string)
    (tableName: string)
    (change: Table -> Table)
    (onMissing: string -> unit)
    : unit =
    let key = normalizeTableName tableName

    match store.Databases.TryGetValue dbName with
    | false, _ -> onMissing (sprintf "unknown database '%s'" dbName)
    | true, slot ->
        match slot.Value |> Map.tryFind key with
        | None -> onMissing (sprintf "unknown table '%s.%s'" dbName tableName)
        | Some table -> slot.Value <- slot.Value |> Map.add key (withTableNgramTokenSize store.NgramTokenSize table |> withTableWordLengths store.FullTextWordLengths |> change)

let internal setFullTextStopwordsForReplay store database table policies onMissing =
    let policies = Map.ofList policies
    changeTableForReplay store database table (fun table ->
        let indexes =
            table.FullTextIndexes |> Map.map (fun name index ->
                match Map.tryFind name policies with
                | None -> index
                | Some policy ->
                    FullText.withIndexingRules { FullText.storedRules index with Stopwords = policy } index)
        { table with FullTextIndexes = indexes }) onMissing

let private replayRowIds (table: Table) (targets: Value[] list) : RowId option list =
    let uniqueGroups = uniqueKeyGroups table

    let tryIndexed target =
        uniqueGroups
        |> List.tryPick (fun group ->
            encodeUniqueKey table.Columns group target
            |> Option.bind (fun key -> table.UniqueIndex |> Map.tryFind group.Name |> Option.bind (Map.tryFind key)))
        |> Option.filter (fun rowId -> table.RowsArray.TryFind rowId = Some target)

    let indexed = targets |> List.map tryIndexed

    if indexed |> List.forall Option.isSome then
        indexed
    else
        let rec locate found rows targets =
            match rows, targets with
            | _, [] -> List.rev found
            | [], remaining -> List.rev found @ List.replicate remaining.Length None
            | (rowId, row) :: remainingRows, target :: remainingTargets when row = target ->
                locate (Some rowId :: found) remainingRows remainingTargets
            | _ :: remainingRows, _ -> locate found remainingRows targets

        locate [] (List.ofSeq table.RowsArray.Indexed) targets

let private reindexReplayRow
    (table: Table)
    uniqueGroups
    secondaryGroups
    removed
    added
    uniqueIndex
    secondaryIndex
    secondaryOrder
    =
    reindexRow
        table.Columns
        uniqueGroups
        secondaryGroups
        removed
        added
        uniqueIndex
        secondaryIndex
        secondaryOrder

type private ReplayMutation =
    { RowId: RowId
      Before: Value[]
      After: Value[] option }

let private replayedKeyGroups (store: Store) table =
    if store.MaintainsRowIndexes then uniqueKeyGroups table, secondaryKeyGroups table else [], []

let private applyReplayMutations (store: Store) (table: Table) (mutations: ReplayMutation list) =
    if mutations.IsEmpty then
        table
    else
        let rows = table.RowsArray.ToBuilder()
        let uniqueGroups, secondaryGroups = replayedKeyGroups store table
        let mutable uniqueIndex = table.UniqueIndex
        let mutable secondaryIndex = table.SecondaryIndex
        let mutable secondaryOrder = table.SecondaryOrder

        for mutation in mutations do
            match mutation.After with
            | Some after -> rows.[mutation.RowId] <- after
            | None -> rows.Remove mutation.RowId |> ignore

            let nextUnique, nextSecondary, nextOrder =
                reindexReplayRow
                    table
                    uniqueGroups
                    secondaryGroups
                    (Some(mutation.RowId, mutation.Before))
                    (mutation.After |> Option.map (fun after -> mutation.RowId, after))
                    uniqueIndex
                    secondaryIndex
                    secondaryOrder

            uniqueIndex <- nextUnique
            secondaryIndex <- nextSecondary
            secondaryOrder <- nextOrder

        publishRows table
            { table with
                RowsArray = rows.DrainToImmutable()
                UniqueIndex = uniqueIndex
                SecondaryIndex = secondaryIndex
                SecondaryOrder = secondaryOrder }

let private replayMutations store dbName tableName mutationsFor onMissing =
    changeTableForReplay store dbName tableName (fun table -> mutationsFor table |> applyReplayMutations store table) onMissing

let private replayIdentityFallbackCountLocal = System.Threading.AsyncLocal<int>()

let internal replayIdentityFallbackCount () = replayIdentityFallbackCountLocal.Value

let private resolveReplayIdentity
    (table: Table)
    (consumed: HashSet<RowId>)
    (fallbackRows: Lazy<Dictionary<Value[], Queue<RowId>>>)
    preferred
    expected =
    match table.RowsArray.TryFind preferred with
    | Some current when current = expected && consumed.Add preferred -> Some preferred
    | _ ->
        // A transaction may allocate a private id that a concurrent live insert
        // consumes before merge. Its before-image makes that rare rebase safe.
        replayIdentityFallbackCountLocal.Value <- replayIdentityFallbackCountLocal.Value + 1

        match fallbackRows.Value.TryGetValue expected with
        | false, _ -> None
        | true, candidates ->
            while candidates.Count > 0 && consumed.Contains(candidates.Peek()) do
                candidates.Dequeue() |> ignore
            if candidates.Count = 0 then None
            else
                let rowId = candidates.Dequeue()
                consumed.Add rowId |> ignore
                Some rowId

let private mutationsById table items identity before after onMissing =
    let consumed = HashSet<RowId>()
    let latest = Dictionary<RowId, ReplayMutation>()
    let fallbackRows = lazy (
        let rows = Dictionary<Value[], Queue<RowId>>(HashIdentity.Structural)
        for rowId, row in table.RowsArray.Indexed do
            match rows.TryGetValue row with
            | true, candidates -> candidates.Enqueue rowId
            | _ ->
                let candidates = Queue<RowId>()
                candidates.Enqueue rowId
                rows.Add(row, candidates)
        rows)

    items
    |> List.choose (fun item ->
        let preferred = identity item
        let expected = before item

        // Later candidates in an upsert can update a row already resolved
        // within this event. Check its preceding image and keep the remapped id.
        let resolved =
            match latest.TryGetValue preferred with
            | true, preceding when preceding.After = Some expected -> Some preceding.RowId
            | true, _ -> None
            | false, _ -> resolveReplayIdentity table consumed fallbackRows preferred expected

        match resolved with
        | Some rowId ->
            let mutation =
                { RowId = rowId
                  Before = expected
                  After = after item }
            latest.[preferred] <- mutation
            Some mutation
        | None ->
            onMissing (sprintf "row identity %d does not match its WAL image" (RowId.value preferred))
            None)

/// Applies row-image WAL records written before snapshots retained row ids.
let updateRowsForReplay store dbName tableName changes onMissing =
    let mutations table =
        List.zip (replayRowIds table (List.map fst changes)) changes
        |> List.choose (fun (rowId, (before, after)) ->
            rowId
            |> Option.map (fun rowId ->
                { RowId = rowId
                  Before = before
                  After = Some after }))

    replayMutations store dbName tableName mutations onMissing

let updateRowsByIdForReplay store dbName tableName (changes: RowUpdate list) onMissing =
    let mutations table =
        mutationsById table changes _.RowId _.Before (fun change -> Some change.After) onMissing

    replayMutations store dbName tableName mutations onMissing

/// Applies row-image WAL records written before snapshots retained row ids.
let deleteRowsForReplay store dbName tableName targets onMissing =
    let mutations table =
        List.zip (replayRowIds table targets) targets
        |> List.choose (fun (rowId, before) ->
            rowId
            |> Option.map (fun rowId ->
                { RowId = rowId
                  Before = before
                  After = None }))

    replayMutations store dbName tableName mutations onMissing

let deleteRowsByIdForReplay store dbName tableName (targets: RowRemoval list) onMissing =
    let mutations table = mutationsById table targets _.RowId _.Row (fun _ -> None) onMissing

    replayMutations store dbName tableName mutations onMissing

let advanceAutoIncrementForReplay store dbName tableName nextId onMissing =
    changeTableForReplay store dbName tableName
        (fun table -> { table with NextAutoId = max table.NextAutoId nextId }) onMissing
    invalidateAutoIncrementCounter store dbName tableName

/// Restores metadata that is assigned at creation rather than derived from
/// table contents.
let setTableCreateTimeForReplay
    (store: Store)
    (dbName: string)
    (tableName: string)
    (createTime: DateTime)
    (onMissing: string -> unit)
    : unit =
    let key = normalizeTableName tableName

    match store.Databases.TryGetValue dbName with
    | false, _ -> onMissing (sprintf "unknown database '%s'" dbName)
    | true, slot ->
        match slot.Value |> Map.tryFind key with
        | None -> onMissing (sprintf "unknown table '%s.%s'" dbName tableName)
        | Some table -> slot.Value <- slot.Value |> Map.add key { table with CreateTime = createTime }

let setTableStatisticsForReplay (store: Store) dbName tableName statistics (onMissing: string -> unit) =
    changeTableForReplay store dbName tableName (fun table -> { table with Statistics = Some statistics }) onMissing

let internal flushFullTextForReplay store dbName tableName onMissing =
    changeTableForReplay store dbName tableName (flushTableFullText FullText.flushPostings) onMissing

let internal syncFullTextForReplay store dbName tableName onMissing =
    changeTableForReplay store dbName tableName (flushTableFullText FullText.syncCachedPostings) onMissing

/// Applies the final cache flush to the checkpoint replica after its queued
/// writes have landed. Prepared XA catalogs still describe their own snapshots.
let internal flushFullTextForShutdown (replica: Store) =
    for KeyValue(_, slot) in replica.Databases do
        slot.Value <- slot.Value |> Map.map (fun _ -> flushTableFullText FullText.syncCachedPostings)

/// Puts already-committed rows back exactly as they were, for WAL replay.
/// Deliberately not `insertRows`: these rows passed validation when committed,
/// and replay must not reject writes made with relaxed constraint settings.
///
/// Carries `NextAutoId` past anything the replayed rows used, so a later
/// insert can't reissue an id the WAL already handed out.
let appendRowsForReplay (store: Store) (dbName: string) (tableName: string) (rows: Value[] list) (onMissing: string -> unit) : unit =
    let append (table: Table) =
        let nextAutoId =
            match table.Columns |> List.tryFindIndex (fun column -> column.AutoIncrement) with
            | None -> table.NextAutoId
            | Some index ->
                rows
                |> List.fold
                    (fun next row ->
                        match row.[index] with
                        | VInt value when value < Int64.MaxValue -> max next (value + 1L)
                        | VUInt value when value < uint64 Int64.MaxValue -> max next (int64 value + 1L)
                        | _ -> next)
                    table.NextAutoId

        let builder = table.RowsArray.ToBuilder()
        let uniqueGroups, secondaryGroups = replayedKeyGroups store table
        let mutable uniqueIndex = table.UniqueIndex
        let mutable secondaryIndex = table.SecondaryIndex
        let mutable secondaryOrder = table.SecondaryOrder

        for row in rows do
            let rowId = builder.Add row

            let nextUnique, nextSecondary, nextOrder =
                reindexReplayRow table uniqueGroups secondaryGroups None (Some(rowId, row)) uniqueIndex secondaryIndex secondaryOrder

            uniqueIndex <- nextUnique
            secondaryIndex <- nextSecondary
            secondaryOrder <- nextOrder

        publishRows table
            { table with
                RowsArray = builder.DrainToImmutable()
                NextAutoId = nextAutoId
                UniqueIndex = uniqueIndex
                SecondaryIndex = secondaryIndex
                SecondaryOrder = secondaryOrder }

    changeTableForReplay store dbName tableName append onMissing

/// Builds the key indexes of a store recovered without them.
let internal indexRecoveredStore (store: Store) : Store =
    // Prepared XA catalogs share unchanged tables with their base by reference.
    let indexed = Dictionary<Table, Table>(HashIdentity.Reference)

    let index _ (table: Table) =
        match indexed.TryGetValue table with
        | true, known -> known
        | _ ->
            let built = withRowIndexes table
            indexed.[table] <- built
            built

    let indexCatalog catalog = catalog |> Map.map (fun _ -> Map.map index)

    for KeyValue(_, slot) in store.Databases do
        slot.Value <- slot.Value |> Map.map index

    for KeyValue(xid, prepared) in Seq.toArray store.PreparedXas do
        store.PreparedXas.[xid] <-
            { prepared with
                BaseCatalog = indexCatalog prepared.BaseCatalog
                Catalog = indexCatalog prepared.Catalog }

    { store with MaintainsRowIndexes = true }

/// Drops the key indexes that a store without row-index maintenance never reads.
let internal releaseRowIndexes (store: Store) : unit =
    let release _ (table: Table) =
        if table.UniqueIndex.IsEmpty && table.SecondaryIndex.IsEmpty && table.SecondaryOrder.IsEmpty then table
        else
            { table with
                UniqueIndex = Map.empty
                SecondaryIndex = Map.empty
                SecondaryOrder = Map.empty }

    for KeyValue(_, slot) in store.Databases do
        slot.Value <- slot.Value |> Map.map release

/// A persisted table may have been written with the old host ICU keys.
/// Detect newly equal unique keys before recovery alters any files.
let internal validateRecoveredChineseKeys (store: Store) =
    for KeyValue(database, slot) in store.Databases do
        for KeyValue(_, table) in slot.Value do
            let usesChineseWeights index =
                table.Columns[index].Collation
                |> Option.exists (fun name -> String.Equals(name, "utf8mb4_zh_0900_as_cs", StringComparison.OrdinalIgnoreCase))

            for group in uniqueKeyGroups table do
                if group.Indices |> List.exists usesChineseWeights then
                    let indexed = table.UniqueIndex[group.Name].Count
                    if indexed < table.RowsArray.Count then
                        let nonNull =
                            table.RowsArray
                            |> Seq.choose (encodeUniqueKey table.Columns group)
                            |> Seq.length

                        if nonNull <> indexed then
                            raise (System.IO.InvalidDataException(
                                $"Chinese collation upgrade found duplicate values for unique index '{group.Name}' on '{database}.{table.OriginalName}'. Resolve the conflicting rows with the previous Fsdb version before upgrading."))

/// Startup-only configuration; existing documents retain their indexing tokenizer.
let internal configureFullTextWordLengths lengths (store: Store) =
    if not (StorageOptions.validWordLengths lengths) then invalidArg "lengths" "Invalid full-text word lengths"
    store.FullTextWordLengths <- lengths
    for KeyValue(_, slot) in store.Databases do
        slot.Value <- slot.Value |> Map.map (fun _ table -> withTableWordLengths lengths table)

let internal configureNgramTokenSize size (store: Store) =
    if size < 1 || size > 10 then invalidArg "size" "Ngram token size must be between 1 and 10"
    store.NgramTokenSize <- size
    for KeyValue(_, slot) in store.Databases do
        slot.Value <- slot.Value |> Map.map (fun _ table -> withTableNgramTokenSize size table)
