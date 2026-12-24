/// `information_schema` virtual tables projected from `Storage.Catalog` at
/// query time. `FROM information_schema.<table>` resolves here instead of
/// materializing metadata in the catalog.
module Fsdb.InformationSchema

open System
open System.Text.Json
open System.Text.RegularExpressions
open Fsdb.Ast
open Fsdb.Value
open Fsdb.Storage
open Fsdb.Engine
open Fsdb.Sql

let private eqI left right = String.Equals(left, right, StringComparison.OrdinalIgnoreCase)

let private col (name: string) (ty: ColumnType) : ColumnDef =
    { Name = name
      Type = ty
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
      OnUpdateCurrentTimestamp = false
      ExpressionCollation = None
      Srid = None }

let private strCol name = col name (TVarchar 255)
let private intCol name = col name (TInt false)
let private requiredCol name ty = { col name ty with Nullable = false }

/// Every real (non-`information_schema`) database in the catalog, flattened
/// to `(dbName, table)` pairs — the source rows every virtual table below
/// filters/reshapes from.
let private allTables (catalog: Catalog) : (string * Table) list =
    catalog
    |> Map.toList
    |> List.collect (fun (dbName, db) ->
        db |> Map.toList
        |> List.choose (fun (name, table) ->
            if isDatabaseDefaultsTable dbName name then None else Some(dbName, table)))

let private mysqlTable (catalog: Catalog) table =
    catalog |> Map.tryFind "mysql" |> Option.bind (Map.tryFind table)

/// Purely resolves a stored view's output shape. The executor supplies this
/// because it owns view-definition parsing and expression type inference.
type ViewColumns = string -> string -> ColumnDef list option

let private viewCatalogEntries (catalog: Catalog) : SystemCatalog.View.Entry list =
    mysqlTable catalog "views"
    |> Option.map (fun table ->
        table.RowsArray
        |> Seq.choose SystemCatalog.View.tryRead
        |> List.ofSeq)
    |> Option.defaultValue []

let private storedViewColumns (serialized: string) =
    try
        match JsonSerializer.Deserialize<string[]>(serialized) with
        | null -> []
        | columns -> List.ofArray columns
    with :? JsonException ->
        []

let private tryCatalogDatabase name (catalog: Catalog) =
    catalog
    |> Map.toSeq
    |> Seq.tryPick (fun (candidate, database) -> if eqI candidate name then Some database else None)

let internal relationColumns (catalog: Catalog) schema name =
    let tableColumns =
        catalog
        |> tryCatalogDatabase schema
        |> Option.bind (fun database -> database |> Map.tryFind (Storage.normalizeTableName name))
        |> Option.map (fun table -> table.Columns |> List.map _.Name)

    tableColumns
    |> Option.orElseWith (fun () ->
        viewCatalogEntries catalog
        |> List.tryFind (fun view -> eqI view.Schema schema && eqI view.Name name)
        |> Option.map (_.ColumnNames >> storedViewColumns))

let private canonicalViewDefinition catalog schema includeSchema definition =
    match Parser.parseSavedViewDefinition definition with
    | Error _ -> definition
    | Ok parsed ->
        let statement =
            match parsed.Statement with
            | Select select -> Select(Expression.pruneUnusedTopLevelCtes select)
            | statement -> statement
        SqlText.viewDefinition
            { DefaultSchema = schema
              IncludeSchema = includeSchema
              RelationColumns = relationColumns catalog }
            statement
        |> Option.defaultValue definition

/// MySQL's `information_schema.columns.data_type` — the bare type name,
/// no length/unsigned/precision.
let private dataTypeName (ty: ColumnType) : string =
    match ty with
    | TTinyInt _
    | TBool -> "tinyint"
    | TSmallInt _ -> "smallint"
    | TMediumInt _ -> "mediumint"
    | TInt _ -> "int"
    | TBigInt _ -> "bigint"
    | TBit _ -> "bit"
    | TChar _ -> "char"
    | TVarchar _ -> "varchar"
    | TTinyText -> "tinytext"
    | TText -> "text"
    | TMediumText -> "mediumtext"
    | TLongText -> "longtext"
    | TBinary _ -> "binary"
    | TVarBinary _ -> "varbinary"
    | TTinyBlob -> "tinyblob"
    | TBlob -> "blob"
    | TMediumBlob -> "mediumblob"
    | TLongBlob -> "longblob"
    | TEnum _ -> "enum"
    | TSet _ -> "set"
    | TDecimal _ -> "decimal"
    | TDouble _ -> "double"
    | TFloat _ -> "float"
    | TDate -> "date"
    // `data_type` is the bare name — the `(N)` fsp only shows up in
    // `column_type` below, never here (MySQL-verified).
    | TDateTime _ -> "datetime"
    | TTimestamp _ -> "timestamp"
    | TTime _ -> "time"
    | TYear -> "year"
    | TJson -> "json"
    | TGeometry GeometryCollection -> "geomcollection"
    | TGeometry kind -> geometryTypeName kind |> _.ToLowerInvariant()
    | TVector _ -> "vector"

/// `information_schema.columns.column_type` — the full declared type text
/// (`int unsigned`, `varchar(255)`, `enum('a','b')`, ...), the same text
/// Laravel's `getColumns()`/`SHOW CREATE TABLE` echo back.
let columnTypeText (ty: ColumnType) : string =
    SqlText.columnType ty

let columnTypeTextOfColumn (column: ColumnDef) : string =
    match column.Type, column.NumericDisplay with
    | (TTinyInt _ | TSmallInt _ | TMediumInt _ | TInt _ | TBigInt _), Some { Width = Some width; ZeroFill = true } ->
        let name =
            match column.Type with
            | TTinyInt _ -> "tinyint"
            | TSmallInt _ -> "smallint"
            | TMediumInt _ -> "mediumint"
            | TInt _ -> "int"
            | _ -> "bigint"

        sprintf "%s(%d) unsigned zerofill" name width
    | TDecimal(precision, scale, _), Some { ZeroFill = true } ->
        sprintf "decimal(%d,%d) unsigned zerofill" precision scale
    | (TFloat _ | TDouble _), Some display ->
        let name =
            match column.Type with
            | TFloat _ -> "float"
            | _ -> "double"

        let unsigned =
            match column.Type with
            | TFloat true
            | TDouble true -> " unsigned"
            | _ -> ""

        let size =
            match display.Width, display.Decimals with
            | Some width, Some decimals -> sprintf "(%d,%d)" width decimals
            | _ -> ""

        name + size + (if display.ZeroFill then " unsigned zerofill" else unsigned)
    | _ -> columnTypeText column.Type

/// MySQL reports declared binary/text widths directly, while ENUM and SET
/// expose the longest value they can render rather than their storage size.
let private charMaxLength (ty: ColumnType) : int64 option =
    let length (text: string) = text.EnumerateRunes() |> Seq.length |> int64

    match ty with
    | TChar n
    | TVarchar n
    | TBinary n
    | TVarBinary n -> Some(int64 n)
    | TTinyText
    | TTinyBlob -> Some 255L
    | TText
    | TBlob -> Some 65535L
    | TMediumText
    | TMediumBlob -> Some 16777215L
    | TLongText
    | TLongBlob -> Some 4294967295L
    | TEnum values ->
        values
        |> List.map length
        |> function
            | [] -> Some 0L
            | lengths -> Some(List.max lengths)
    | TSet values ->
        values
        |> List.map length
        |> function
            | [] -> Some 0L
            | lengths -> Some(List.sum lengths + int64 lengths.Length - 1L)
    | _ -> None

/// `numeric_precision`/`numeric_scale` — MySQL's standard precision per
/// integer width, or the declared `(p, s)` for `DECIMAL`.
let private numericPrecisionScale (ty: ColumnType) : (int64 * int64) option =
    match ty with
    | TTinyInt _
    | TBool -> Some(3L, 0L)
    | TSmallInt _ -> Some(5L, 0L)
    | TMediumInt _ -> Some(7L, 0L)
    | TInt _ -> Some(10L, 0L)
    | TBigInt unsigned -> Some((if unsigned then 20L else 19L), 0L)
    | TBit width -> Some(int64 width, 0L)
    | TDecimal(p, s, _) -> Some(int64 p, int64 s)
    | TFloat _ -> Some(12L, 0L)
    | TDouble _ -> Some(22L, 0L)
    | _ -> None

/// `datetime_precision` — the fsp for a temporal type (0 for a bare
/// `DATETIME`), `NULL` for everything else. MySQL populates it for `DATE`
/// too (as 0); this only reports it for the fractional-second types, which
/// is what a client reads a `DATETIME(6)`'s precision off of.
let private datetimePrecision (ty: ColumnType) : int64 option =
    match ty with
    | TDateTime fsp
    | TTimestamp fsp
    | TTime fsp -> Some(int64 fsp)
    | _ -> None

let isStringy (ty: ColumnType) : bool =
    match ty with
    | TChar _
    | TVarchar _
    | TTinyText
    | TText
    | TMediumText
    | TLongText
    | TEnum _
    | TSet _ -> true
    | _ -> false

/// `column_key`: `PRI` for a primary-key column, else `UNI`/`MUL` if it's
/// the first column of the first declared unique/plain index that leads with
/// this column.
let columnKey (table: Table) (c: ColumnDef) : string =
    if c.PrimaryKey then
        "PRI"
    else
        let leads (ix: IndexDef) = (List.tryHead ix.Columns |> Option.map (fun n -> String.Equals(n, c.Name, StringComparison.OrdinalIgnoreCase))) = Some true

        match table.Indexes |> List.tryFind leads with
        | Some ix when ix.Unique -> "UNI"
        | Some _ -> "MUL"
        | None -> ""

let private vs (s: string) = VString s
let private vi (i: int) = VInt(int64 i)
let private vopt (s: string option) = s |> Option.map VString |> Option.defaultValue VNull

/// MySQL 8.4's full `TABLES` column set, in MySQL's order — clients
/// `SELECT *` here (phpMyAdmin's table-status query aliases every one of
/// these), so the shape must match, not just the columns fsdb has real
/// numbers for.
let private tablesColumns =
    [ strCol "TABLE_CATALOG"
      strCol "TABLE_SCHEMA"
      strCol "TABLE_NAME"
      strCol "TABLE_TYPE"
      strCol "ENGINE"
      intCol "VERSION"
      strCol "ROW_FORMAT"
      intCol "TABLE_ROWS"
      intCol "AVG_ROW_LENGTH"
      // Constant page-size stand-ins: this in-memory engine has no real
      // page storage to report, but Laravel's `compileTables` projects
      // `(data_length + index_length) as size`, so the columns must exist.
      intCol "DATA_LENGTH"
      intCol "MAX_DATA_LENGTH"
      intCol "INDEX_LENGTH"
      intCol "DATA_FREE"
      intCol "AUTO_INCREMENT"
      col "CREATE_TIME" (TDateTime 0)
      col "UPDATE_TIME" (TDateTime 0)
      col "CHECK_TIME" (TDateTime 0)
      strCol "TABLE_COLLATION"
      intCol "CHECKSUM"
      strCol "CREATE_OPTIONS"
      strCol "TABLE_COMMENT" ]

let private truncateToSecond (d: DateTime) = d.AddTicks(-(d.Ticks % TimeSpan.TicksPerSecond))

let private tableRowEstimate expirySeconds (table: Table) =
    match table.Statistics with
    | Some statistics
        when expirySeconds > 0L
             && (DateTime.UtcNow - statistics.RefreshedAt).TotalSeconds < float expirySeconds ->
        statistics.RowEstimate
    | _ -> table.RowsArray.Length

let private estimatedTableDataLength (table: Table) =
    let sampledRows, sampledLength =
        table.RowsArray.FirstValues 256
        |> Seq.fold
            (fun (count, length) row ->
                let rowLength =
                    row
                    |> Array.sumBy (fun value ->
                        int64 (Value.toText value |> Option.map String.length |> Option.defaultValue 0) + 1L)
                count + 1, length + rowLength)
            (0, 0L)

    let payloadLength =
        if sampledRows = 0 then 0L
        else sampledLength * int64 table.RowsArray.Length / int64 sampledRows

    // Bound metadata work while approximating InnoDB's 16 KiB page allocation.
    max 1L ((payloadLength + 16383L) / 16384L) * 16384L

let private tablesRows expirySeconds (catalog: Catalog) : Value[] list =
    let baseTables =
        allTables catalog
        |> List.map (fun (dbName, t) ->
            // NULL, not 1 (`NextAutoId`'s idle starting value), for a table
            // that never declared an AUTO_INCREMENT column at all — matching
            // real MySQL, which only reports a next-value once a table actually
            // has one.
            let autoIncrement =
                if t.Columns |> List.exists (fun c -> c.AutoIncrement) then VInt t.NextAutoId else VNull
            let rowEstimate = tableRowEstimate expirySeconds t
            let dataLength = estimatedTableDataLength t
            let avgRowLength = if rowEstimate = 0 then 0L else dataLength / int64 rowEstimate

            [| vs "def"
               vs dbName
               vs t.OriginalName
               vs "BASE TABLE"
               vs "InnoDB"
               vi 10
               vs "Dynamic"
               vi rowEstimate
               VInt avgRowLength
               VInt dataLength
               vi 0
               vi 0
               vi 0
               autoIncrement
               VDateTime(truncateToSecond t.CreateTime)
               // NULL like real InnoDB, which doesn't maintain them either.
               VNull
               VNull
               vs (t.TableCollation |> Option.defaultValue "utf8mb4_0900_ai_ci")
               VNull
               vs ""
               vs t.TableComment |])

    let views =
        viewCatalogEntries catalog
        |> List.map (fun view ->
            [| vs "def"; vs view.Schema; vs view.Name; vs "VIEW"; VNull; VNull; VNull; VNull; VNull; VNull; VNull
               VNull; VNull; VNull; (view.Created |> Option.map (truncateToSecond >> VDateTime) |> Option.defaultValue VNull)
               VNull; VNull; VNull; VNull; vs ""; vs "VIEW" |])

    baseTables @ views

/// MySQL 8.4's full `COLUMNS` column set, in MySQL's order — same
/// `SELECT *` contract as `tablesColumns`.
let private columnsColumns =
    [ strCol "TABLE_CATALOG"
      strCol "TABLE_SCHEMA"
      strCol "TABLE_NAME"
      strCol "COLUMN_NAME"
      intCol "ORDINAL_POSITION"
      strCol "COLUMN_DEFAULT"
      strCol "IS_NULLABLE"
      strCol "DATA_TYPE"
      intCol "CHARACTER_MAXIMUM_LENGTH"
      intCol "CHARACTER_OCTET_LENGTH"
      intCol "NUMERIC_PRECISION"
      intCol "NUMERIC_SCALE"
      intCol "DATETIME_PRECISION"
      // NULL for a non-string column, the charset/collation for a string
      // one — same split real MySQL makes.
      strCol "CHARACTER_SET_NAME"
      strCol "COLLATION_NAME"
      strCol "COLUMN_TYPE"
      strCol "COLUMN_KEY"
      strCol "EXTRA"
      strCol "PRIVILEGES"
      strCol "COLUMN_COMMENT"
      strCol "GENERATION_EXPRESSION"
      intCol "SRS_ID" ]

/// Declared character widths expand by the charset's maximum encoded width;
/// the TEXT/BLOB families already carry byte ceilings in their type.
let private charOctetLength charset (ty: ColumnType) : int64 option =
    charMaxLength ty
    |> Option.map (fun n ->
        match ty with
        | TChar _
        | TVarchar _
        | TEnum _
        | TSet _ -> n * int64 (Collation.maxBytesPerCharacter charset)
        | _ -> n)

/// Renders a generated-column expression back to SQL for
/// `GENERATION_EXPRESSION` / `SHOW CREATE TABLE`, in MySQL's normalized
/// style: backticked column refs, paren-wrapped binops, lowercased function
/// names. Total over every `Expr` case — the subquery/window shapes can't
/// appear in a generated expression, but must render rather than throw.
/// Charset introducers on string literals are not retained in the AST.
let rec exprToSql (e: Expr) : string =
    SqlText.expression e

/// The `(N)` suffix MySQL appends to `on update CURRENT_TIMESTAMP` for a
/// column declared with a nonzero fractional-seconds precision — empty for
/// fsp 0, matching how it renders the bare keyword with no `(0)`.
let private currentTimestampPrecision (c: ColumnDef) : string =
    match c.Type with
    | TDateTime fsp
    | TTimestamp fsp
    | TTime fsp when fsp > 0 -> sprintf "(%d)" fsp
    | _ -> ""

/// `EXTRA` / SHOW COLUMNS `Extra` for a column — MySQL says
/// `VIRTUAL GENERATED`/`STORED GENERATED` for generated columns (uppercase),
/// `auto_increment` and `on update CURRENT_TIMESTAMP` (lowercase keyword,
/// uppercase `CURRENT_TIMESTAMP`) otherwise, space-joined when both apply.
let private extraText (c: ColumnDef) : string =
    match c.Generated with
    | Some(_, Virtual) -> "VIRTUAL GENERATED"
    | Some(_, Stored) -> "STORED GENERATED"
    | None ->
        [ if c.AutoIncrement then "auto_increment"
          if c.Default |> Option.exists (function DExpression _ -> true | _ -> false) then "DEFAULT_GENERATED"
          if c.OnUpdateCurrentTimestamp then
              sprintf "on update CURRENT_TIMESTAMP%s" (currentTimestampPrecision c) ]
        |> String.concat " "

let private bitDefaultText (value: uint64) =
    let width = if value = 0UL then 1 else 64 - System.Numerics.BitOperations.LeadingZeroCount value

    Array.init width (fun index -> if value &&& (1UL <<< (width - index - 1)) = 0UL then '0' else '1')
    |> String
    |> sprintf "b'%s'"

let defaultText (c: ColumnDef) : string option =
    let bitValue =
        function
        | VBit(_, value)
        | VUInt value -> Some value
        | VInt value when value >= 0L -> Some(uint64 value)
        | VDecimal value when value >= 0m && value <= decimal UInt64.MaxValue ->
            Some(uint64 (Math.Round(value, 0, MidpointRounding.AwayFromZero)))
        | VDouble value when value >= 0.0 && value < 1.8446744073709552e19 ->
            Some(uint64 (Math.Round(value, 0, MidpointRounding.AwayFromZero)))
        | VBinaryLiteral bytes
        | VBytes bytes -> Value.bitValue bytes
        | _ -> None

    match c.Type, c.Default with
    | TBit _, Some(DConst value) -> value |> bitValue |> Option.map bitDefaultText
    | _, None -> None
    | TTimestamp precision, Some(DConst(VTimestamp utc)) ->
        VDateTime(Temporal.sqlTimeZoneFromUtc (Functions.statementTimeZone ()) utc) |> toTextFsp precision
    | (TDateTime precision | TTime precision), Some(DConst value) -> toTextFsp precision value
    | _, Some(DConst value) -> value |> toText
    | _, Some DCurrentTimestamp -> Some("CURRENT_TIMESTAMP" + currentTimestampPrecision c)
    | _, Some(DExpression expression) -> Some(exprToSql expression)

/// The dictionary shows a binary default as the bytes written, without padding.
let private displayedDefault (c: ColumnDef) =
    match c.Type, c.Default with
    | (TBinary _ | TVarBinary _), Some(DConst(VBytes bytes)) ->
        let written = match c.Type with TBinary _ -> Array.FindLastIndex(bytes, (<>) 0uy) + 1 | _ -> bytes.Length
        Some("0x" + Convert.ToHexString(bytes, 0, written))
    | _ -> defaultText c

/// One `COLUMNS` row — shared by real tables (with the table's key
/// metadata and full DML privileges) and information_schema's own
/// self-listing (no keys, select-only, like real SYSTEM VIEWs).
let private columnRowWith (privileges: string) (dbName: string) (tableName: string) (i: int) (key: string) (c: ColumnDef) : Value[] =
    let precision, scale = numericPrecisionScale c.Type |> Option.map (fun (p, s) -> Some p, Some s) |> Option.defaultValue (None, None)

    [| vs "def"
       vs dbName
       vs tableName
       vs c.Name
       vi (i + 1)
       vopt (displayedDefault c)
       // Legacy catalog rows may predate primary-key nullability normalization.
       vs (if c.PrimaryKey || not c.Nullable then "NO" else "YES")
       vs (dataTypeName c.Type)
       (charMaxLength c.Type |> Option.map VInt |> Option.defaultValue VNull)
       (charOctetLength c.Charset c.Type |> Option.map VInt |> Option.defaultValue VNull)
       (precision |> Option.map VInt |> Option.defaultValue VNull)
       (scale |> Option.map VInt |> Option.defaultValue VNull)
       (datetimePrecision c.Type |> Option.map VInt |> Option.defaultValue VNull)
       (if isStringy c.Type then vs (c.Charset |> Option.defaultValue "utf8mb4") else VNull)
       (if isStringy c.Type then vs (c.Collation |> Option.defaultValue "utf8mb4_0900_ai_ci") else VNull)
       vs (columnTypeTextOfColumn c)
       vs key
       vs (extraText c)
       vs privileges
       vs c.Comment
       vs (c.Generated |> Option.map (fst >> exprToSql) |> Option.defaultValue "")
       (c.Srid |> Option.map (uint64 >> VUInt) |> Option.defaultValue VNull) |]

let private columnRow = columnRowWith "select,insert,update,references"

let private columnsRows (catalog: Catalog) (viewColumns: ViewColumns option) : Value[] list =
    let baseRows =
        allTables catalog
        |> List.collect (fun (dbName, t) ->
            t.Columns |> List.mapi (fun i c -> columnRow dbName t.OriginalName i (columnKey t c) c))

    let viewRows =
        match viewColumns with
        | None -> []
        | Some resolve ->
            viewCatalogEntries catalog
            |> List.collect (fun view ->
                resolve view.Schema view.Name
                |> Option.defaultValue []
                |> List.mapi (fun i c -> columnRow view.Schema view.Name i "" c))

    baseRows @ viewRows

let private statisticsColumns =
    [ strCol "TABLE_CATALOG"
      strCol "TABLE_SCHEMA"
      strCol "TABLE_NAME"
      intCol "NON_UNIQUE"
      strCol "INDEX_SCHEMA"
      strCol "INDEX_NAME"
      intCol "SEQ_IN_INDEX"
      strCol "COLUMN_NAME"
      strCol "COLLATION"
      intCol "CARDINALITY"
      intCol "SUB_PART"
      strCol "PACKED"
      strCol "NULLABLE"
      strCol "INDEX_TYPE"
      strCol "COMMENT"
      strCol "INDEX_COMMENT"
      strCol "IS_VISIBLE"
      strCol "EXPRESSION" ]

let private indexExpression (keyColumn: IndexColumn) =
    match keyColumn.Transform with
    | Some(Expression expression) -> Some(exprToSql expression)
    | Some transform ->
        FunctionalIndex.tryBuiltinName transform
        |> Option.map (fun name ->
            sprintf "%s(%s)" (name.ToLowerInvariant()) (SqlText.quoteIdentifier keyColumn.Name))
    | None -> None

let private indexDirectionText (keyColumn: IndexColumn) =
    if keyColumn.Direction = Desc then "D" else "A"

let private indexVisibilityText (index: IndexDef) =
    if index.Visible then "YES" else "NO"

let private indexTypeText = function
    | BTree -> "BTREE"
    | FullTextIndex _ -> "FULLTEXT"
    | SpatialIndex -> "SPATIAL"

let private indexColumnNullability table part =
    if nullableIndexPart table part then "YES" else ""

let private indexCardinality (table: Table) (index: IndexDef) position =
    table.Statistics
    |> Option.bind (fun statistics -> Map.tryFind index.Name statistics.IndexCardinality)
    |> Option.bind (List.tryItem position)
    |> Option.defaultValue 0

/// One row per `(index, column)` pair.
let private statisticsRows (catalog: Catalog) : Value[] list =
    allTables catalog
    |> List.collect (fun (dbName, t) ->
        indexesIncludingPrimaryKey t
        |> List.collect (fun ix ->
            ix.KeyColumns
            |> List.mapi (fun i keyColumn ->
                let expression = indexExpression keyColumn
                let colName = if expression.IsSome then VNull else vs keyColumn.Name
                let nullable = indexColumnNullability t keyColumn

                // A FULLTEXT entry reports no sort collation and type
                // FULLTEXT, like real MySQL's STATISTICS rows.
                [| vs "def"
                   vs dbName
                   vs t.OriginalName
                   vi (if ix.Unique then 0 else 1)
                   vs dbName
                   vs ix.Name
                   vi (i + 1)
                   colName
                   (if ix.Kind.IsFullText then VNull else vs (indexDirectionText keyColumn))
                   vi (indexCardinality t ix i)
                   (effectivePrefixLength t keyColumn |> Option.map vi |> Option.defaultValue VNull)
                   VNull
                   vs nullable
                   vs (indexTypeText ix.Kind)
                   vs ""
                   vs ""
                   vs (indexVisibilityText ix)
                   (expression |> Option.map vs |> Option.defaultValue VNull) |])))

let private keyColumnUsageColumns =
    [ strCol "CONSTRAINT_CATALOG"
      strCol "CONSTRAINT_SCHEMA"
      strCol "CONSTRAINT_NAME"
      strCol "TABLE_CATALOG"
      strCol "TABLE_SCHEMA"
      strCol "TABLE_NAME"
      strCol "COLUMN_NAME"
      intCol "ORDINAL_POSITION"
      intCol "POSITION_IN_UNIQUE_CONSTRAINT"
      strCol "REFERENCED_TABLE_SCHEMA"
      strCol "REFERENCED_TABLE_NAME"
      strCol "REFERENCED_COLUMN_NAME" ]

let private keyColumnUsageRows (catalog: Catalog) : Value[] list =
    allTables catalog
    |> List.collect (fun (dbName, t) ->
        let pkRows =
            Storage.primaryKeyColumns t
            |> List.mapi (fun i columnName ->
                [| vs "def"
                   vs dbName
                   vs "PRIMARY"
                   vs "def"
                   vs dbName
                   vs t.OriginalName
                   vs columnName
                   vi (i + 1)
                   VNull
                   VNull
                   VNull
                   VNull |])

        let fkRows =
            t.ForeignKeys
            |> List.collect (fun fk ->
                let referencedSchema = fk.RefDatabase |> Option.defaultValue dbName

                fk.Columns
                |> List.mapi (fun i colName ->
                    let refCol = fk.RefColumns |> List.tryItem i |> Option.defaultValue ""

                    [| vs "def"
                       vs dbName
                       vs fk.Name
                       vs "def"
                       vs dbName
                       vs t.OriginalName
                       vs colName
                       vi (i + 1)
                       vi (i + 1)
                       vs referencedSchema
                       vs fk.RefTable
                       vs refCol |]))

        pkRows @ fkRows)

let private referentialConstraintsColumns =
    [ strCol "CONSTRAINT_CATALOG"
      strCol "CONSTRAINT_SCHEMA"
      strCol "CONSTRAINT_NAME"
      strCol "UNIQUE_CONSTRAINT_CATALOG"
      strCol "UNIQUE_CONSTRAINT_SCHEMA"
      strCol "UNIQUE_CONSTRAINT_NAME"
      strCol "MATCH_OPTION"
      strCol "UPDATE_RULE"
      strCol "DELETE_RULE"
      strCol "TABLE_NAME"
      strCol "REFERENCED_TABLE_NAME" ]

let private referentialConstraintsRows (catalog: Catalog) : Value[] list =
    allTables catalog
    |> List.collect (fun (dbName, t) ->
        t.ForeignKeys
        |> List.map (fun fk ->
            let referencedSchema = fk.RefDatabase |> Option.defaultValue dbName

            [| vs "def"
               vs dbName
               vs fk.Name
               vs "def"
               vs referencedSchema
               vs "PRIMARY"
               vs "NONE"
               // MySQL's actual default when a `FOREIGN KEY` declares no
               // `ON UPDATE`/`ON DELETE` clause is `NO ACTION`, not
               // `RESTRICT` (the two enforce identically, but
               // `information_schema` reports the former).
               vs (fk.OnUpdate |> Option.defaultValue "NO ACTION")
               vs (fk.OnDelete |> Option.defaultValue "NO ACTION")
               vs t.OriginalName
               vs fk.RefTable |]))

let private tableConstraintsColumns =
    [ strCol "CONSTRAINT_CATALOG"
      strCol "CONSTRAINT_SCHEMA"
      strCol "CONSTRAINT_NAME"
      strCol "TABLE_SCHEMA"
      strCol "TABLE_NAME"
      strCol "CONSTRAINT_TYPE"
      strCol "ENFORCED" ]

let private storedChecks (catalog: Catalog) : SystemCatalog.Check.Entry list =
    mysqlTable catalog "check_constraints"
    |> Option.map (fun table -> table.RowsArray |> Seq.choose SystemCatalog.Check.tryRead |> List.ofSeq)
    |> Option.defaultValue []

let private checkConstraintsColumns =
    [ col "CONSTRAINT_CATALOG" (TVarchar 64)
      col "CONSTRAINT_SCHEMA" (TVarchar 64)
      { col "CONSTRAINT_NAME" (TVarchar 64) with Nullable = false }
      { col "CHECK_CLAUSE" TLongText with Nullable = false } ]

let private checkConstraintsRows (catalog: Catalog) : Value[] list =
    storedChecks catalog
    |> List.map (fun check -> [| vs "def"; vs check.Schema; vs check.Name; vs check.Clause |])

/// One row per named `PRIMARY KEY`/`UNIQUE`/`FOREIGN KEY` constraint —
/// unlike `STATISTICS` (above), a plain non-unique `INDEX` has no row here,
/// matching real MySQL: an index and a constraint are different things,
/// and only the latter three kinds are constraints. `Migrations` code that
/// probes "does this named constraint still exist" before dropping it
/// (e.g. after a column rename left a foreign key's autogenerated name
/// stale) is what this exists for.
let private tableConstraintsRows (catalog: Catalog) : Value[] list =
    let structural =
        allTables catalog
        |> List.collect (fun (dbName, t) ->
        let pkRows =
            if Storage.primaryKeyColumns t |> List.isEmpty |> not then
                [ [| vs "def"; vs dbName; vs "PRIMARY"; vs dbName; vs t.OriginalName; vs "PRIMARY KEY"; vs "YES" |] ]
            else
                []

        let uniqueRows =
            t.Indexes
            |> List.filter (fun index -> index.Unique && not (isPrimaryIndex index))
            |> List.map (fun ix ->
                [| vs "def"; vs dbName; vs ix.Name; vs dbName; vs t.OriginalName; vs "UNIQUE"; vs "YES" |])

        let fkRows =
            t.ForeignKeys
            |> List.map (fun fk ->
                [| vs "def"; vs dbName; vs fk.Name; vs dbName; vs t.OriginalName; vs "FOREIGN KEY"; vs "YES" |])

        pkRows @ uniqueRows @ fkRows)

    let checks =
        storedChecks catalog
        |> List.map (fun check ->
            [| vs "def"
               vs check.Schema
               vs check.Name
               vs check.Schema
               vs check.Table
               vs "CHECK"
               vs (if check.Enforced then "YES" else "NO") |])

    structural @ checks

let private schemataColumns =
    [ strCol "CATALOG_NAME"
      strCol "SCHEMA_NAME"
      strCol "DEFAULT_CHARACTER_SET_NAME"
      strCol "DEFAULT_COLLATION_NAME"
      strCol "SQL_PATH"
      strCol "DEFAULT_ENCRYPTION" ]

let private schemataRows (catalog: Catalog) : Value[] list =
    let real = catalog |> Map.toList |> List.map fst

    "information_schema" :: real
    |> List.distinct
    |> List.map (fun dbName ->
        let collation = (databaseCollation catalog dbName).Name
        [| vs "def"; vs dbName; vs (Collation.charsetOfCollation collation); vs collation; VNull; vs "NO" |])

let private collationCharacterSetApplicabilityColumns =
    [ strCol "COLLATION_NAME"; strCol "CHARACTER_SET_NAME" ]

let private collationCharacterSetApplicabilityRows: Value[] list =
    Collation.registry
    |> Map.toList
    |> List.map (fun (name, _) -> [| vs name; vs (Collation.charsetOfCollation name) |])

let private characterSetsColumns =
    [ strCol "CHARACTER_SET_NAME"
      strCol "DEFAULT_COLLATE_NAME"
      strCol "DESCRIPTION"
      strCol "MAXLEN" ]

let private characterSetsRows: Value[] list =
    Charset.all
    |> List.map (fun charset ->
        [| vs charset.Name
           vs charset.DefaultCollation
           vs charset.Description
           vs (string charset.MaxBytesPerCharacter) |])

let private registeredCollationRows : (string * string * int * int * string) list =
    Collation.registry
    |> Map.toList
    |> List.map (fun (name, col) ->
        let id, sortlen = Collation.idAndSortlen |> Map.tryFind name |> Option.defaultValue (0, 0)
        name, Collation.charsetOfCollation name, id, sortlen, (if col.PadSpace then "PAD SPACE" else "NO PAD"))

let private defaultCollationPerCharset =
    Charset.all |> List.map _.DefaultCollation |> Set.ofList

let private collationsColumns =
    [ strCol "COLLATION_NAME"
      strCol "CHARACTER_SET_NAME"
      strCol "ID"
      strCol "IS_DEFAULT"
      strCol "IS_COMPILED"
      strCol "SORTLEN"
      strCol "PAD_ATTRIBUTE" ]

let private collationsRows: Value[] list =
    registeredCollationRows
    |> List.map (fun (name, charset, id, sortlen, pad) ->
        [| vs name
           vs charset
           vs (string id)
           vs (if Set.contains name defaultCollationPerCharset then "Yes" else "")
           vs "Yes"
           vs (string sortlen)
           vs pad |])


// ---------------------------------------------------------------------------
// Live-connection registry — `Server` registers each connection here so
// `information_schema.PROCESSLIST`, `SHOW PROCESSLIST`, `Threads_connected`,
// and `KILL` report/act on real sessions instead of stubs.
// ---------------------------------------------------------------------------

type ProcessEntry =
    { Id: int64
      Account: Fsdb.Auth.Account
      User: string
      Host: string
      mutable Db: string option
      mutable Command: string
      mutable State: string
      mutable StateSince: DateTime
      mutable Info: string option
      /// Cancels the query currently executing on this connection, if any —
      /// `KILL QUERY`'s hook, wired by `Server` around each statement.
      mutable CancelQuery: (unit -> unit) option
      /// Tears the connection down — `KILL CONNECTION`'s hook.
      mutable CloseConnection: (unit -> unit) option }

let private processes = System.Collections.Concurrent.ConcurrentDictionary<int64, ProcessEntry>()

/// The store + user on whose behalf a SELECT into `information_schema` is
/// running, set by `QueryHandler` around statement execution. `None` (the
/// embedded/internal default) means unrestricted. PROCESSLIST and the
/// privilege views read it to scope rows to the caller unless the caller
/// holds the privilege that reveals everyone (`PROCESS`, or a mysql-schema
/// read for the grant views) — the same information hiding real MySQL does.
type private Viewer =
    { Store: Store
      Account: Fsdb.Auth.Account
      ActiveRoles: Fsdb.Auth.Account list }

let private currentViewer = System.Threading.AsyncLocal<Viewer option>()

let currentViewerAccount () = currentViewer.Value |> Option.map _.Account

let internal currentViewerRoles account =
    currentViewer.Value
    |> Option.filter (fun viewer -> Fsdb.Auth.sameAccount viewer.Account account)
    |> Option.map _.ActiveRoles
    |> Option.defaultValue []

/// Runs a query with information-schema visibility scoped to one account.
let withViewer store account activeRoles (body: unit -> 'a) : 'a =
    DynamicScope.withValue
        currentViewer
        (Some
            { Store = store
              Account = account
              ActiveRoles = activeRoles })
        body

let private viewerHasPrivilege privilege target =
    match currentViewer.Value with
    | None -> true
    | Some viewer ->
        Fsdb.Auth.checkForAccountWithRoles viewer.Store viewer.Account viewer.ActiveRoles [ privilege, target ]
        |> Result.isOk

/// Whether the current viewer may read PROCESS-restricted metadata.
let canViewProcessMetadata () = viewerHasPrivilege "PROCESS" Fsdb.Auth.Global

/// The account a viewer is limited to, or `None` when it may see all rows
/// (embedded/internal, or it holds `priv`).
let private restrictedTo (priv: string) : Fsdb.Auth.Account option =
    match currentViewer.Value with
    | Some viewer when
        not (
            Fsdb.Auth.hasGlobalPrivForAccountWithRoles
                viewer.Store
                viewer.Account
                viewer.ActiveRoles
                priv
        )
        ->
        Some viewer.Account
    | _ -> None

/// Stamped by `Server.listen` — `SHOW STATUS`'s `Uptime` baseline.
let mutable serverStartedAt = DateTime.Now

type private AtomicCounter() =
    let mutable value = 0L

    member _.Increment() = Threading.Interlocked.Increment(&value) |> ignore
    member _.Add amount = Threading.Interlocked.Add(&value, amount) |> ignore
    member _.Value = Threading.Interlocked.Read(&value)
    member _.Reset() = Threading.Interlocked.Exchange(&value, 0L) |> ignore

    member _.RaiseTo candidate =
        let mutable previous = Threading.Interlocked.Read(&value)
        while previous < candidate do
            let actual = Threading.Interlocked.CompareExchange(&value, candidate, previous)
            previous <- if actual = previous then candidate else actual

[<Struct>]
type StatusCommand = private StatusCommand of string

[<RequireQualifiedAccess>]
module StatusCommand =
    let private create suffix = StatusCommand(sprintf "Com_%s" suffix)

    let adminCommands = create "admin_commands"
    let alterDatabase = create "alter_db"
    let alterEvent = create "alter_event"
    let alterServer = create "alter_server"
    let alterTable = create "alter_table"
    let alterUser = create "alter_user"
    let alterUserDefaultRole = create "alter_user_default_role"
    let analyze = create "analyze"
    let beginTransaction = create "begin"
    let callProcedure = create "call_procedure"
    let changeDatabase = create "change_db"
    let check = create "check"
    let checksum = create "checksum"
    let commit = create "commit"
    let createDatabase = create "create_db"
    let createEvent = create "create_event"
    let createFunction = create "create_function"
    let createIndex = create "create_index"
    let alterProcedure = create "alter_procedure"
    let alterFunction = create "alter_function"
    let createProcedure = create "create_procedure"
    let createRole = create "create_role"
    let createServer = create "create_server"
    let createTable = create "create_table"
    let createTrigger = create "create_trigger"
    let createUser = create "create_user"
    let createView = create "create_view"
    let deallocateSql = create "dealloc_sql"
    let delete = create "delete"
    let deleteMulti = create "delete_multi"
    let doStatement = create "do"
    let dropDatabase = create "drop_db"
    let dropEvent = create "drop_event"
    let dropFunction = create "drop_function"
    let dropIndex = create "drop_index"
    let dropProcedure = create "drop_procedure"
    let dropRole = create "drop_role"
    let dropServer = create "drop_server"
    let dropTable = create "drop_table"
    let dropTrigger = create "drop_trigger"
    let dropUser = create "drop_user"
    let dropView = create "drop_view"
    let emptyQuery = create "empty_query"
    let executeSql = create "execute_sql"
    let flush = create "flush"
    let getDiagnostics = create "get_diagnostics"
    let grant = create "grant"
    let grantRoles = create "grant_roles"
    let handlerClose = create "ha_close"
    let handlerOpen = create "ha_open"
    let handlerRead = create "ha_read"
    let insert = create "insert"
    let insertSelect = create "insert_select"
    let kill = create "kill"
    let load = create "load"
    let lockTables = create "lock_tables"
    let optimize = create "optimize"
    let prepareSql = create "prepare_sql"
    let releaseSavepoint = create "release_savepoint"
    let renameTable = create "rename_table"
    let renameUser = create "rename_user"
    let repair = create "repair"
    let replace = create "replace"
    let replaceSelect = create "replace_select"
    let revoke = create "revoke"
    let revokeRoles = create "revoke_roles"
    let rollback = create "rollback"
    let rollbackToSavepoint = create "rollback_to_savepoint"
    let savepoint = create "savepoint"
    let select = create "select"
    let setOption = create "set_option"
    let setPassword = create "set_password"
    let setRole = create "set_role"
    let showBinaryLogs = create "show_binlogs"
    let showCharacterSets = create "show_charsets"
    let showCollations = create "show_collations"
    let showCreateDatabase = create "show_create_db"
    let showCreateEvent = create "show_create_event"
    let showCreateFunction = create "show_create_func"
    let showCreateProcedure = create "show_create_proc"
    let showCreateTable = create "show_create_table"
    let showCreateTrigger = create "show_create_trigger"
    let showCreateUser = create "show_create_user"
    let showDatabases = create "show_databases"
    let showEngineStatus = create "show_engine_status"
    let showErrors = create "show_errors"
    let showEvents = create "show_events"
    let showFields = create "show_fields"
    let showFunctionStatus = create "show_function_status"
    let showGrants = create "show_grants"
    let showIndexes = create "show_keys"
    let showBinaryLogStatus = create "show_binary_log_status"
    let showOpenTables = create "show_open_tables"
    let showPlugins = create "show_plugins"
    let showPrivileges = create "show_privileges"
    let showProcedureStatus = create "show_procedure_status"
    let showProcesslist = create "show_processlist"
    let showReplicaStatus = create "show_replica_status"
    let showStatus = create "show_status"
    let showStorageEngines = create "show_storage_engines"
    let showTableStatus = create "show_table_status"
    let showTables = create "show_tables"
    let showTriggers = create "show_triggers"
    let showVariables = create "show_variables"
    let showWarnings = create "show_warnings"
    let shutdown = create "shutdown"
    let statementClose = create "stmt_close"
    let statementExecute = create "stmt_execute"
    let statementFetch = create "stmt_fetch"
    let statementPrepare = create "stmt_prepare"
    let statementReset = create "stmt_reset"
    let statementSendLongData = create "stmt_send_long_data"
    let truncate = create "truncate"
    let unlockTables = create "unlock_tables"
    let update = create "update"
    let updateMulti = create "update_multi"
    let xaCommit = create "xa_commit"
    let xaEnd = create "xa_end"
    let xaPrepare = create "xa_prepare"
    let xaRecover = create "xa_recover"
    let xaRollback = create "xa_rollback"
    let xaStart = create "xa_start"

let private reportedCommandNames =
    [ "admin_commands"
      "assign_to_keycache"
      "alter_db"
      "alter_event"
      "alter_function"
      "alter_instance"
      "alter_procedure"
      "alter_resource_group"
      "alter_server"
      "alter_table"
      "alter_tablespace"
      "alter_user"
      "alter_user_default_role"
      "analyze"
      "begin"
      "binlog"
      "call_procedure"
      "change_db"
      "change_repl_filter"
      "change_replication_source"
      "check"
      "checksum"
      "clone"
      "commit"
      "create_db"
      "create_event"
      "create_function"
      "create_index"
      "create_procedure"
      "create_role"
      "create_server"
      "create_table"
      "create_resource_group"
      "create_trigger"
      "create_udf"
      "create_user"
      "create_view"
      "create_spatial_reference_system"
      "dealloc_sql"
      "delete"
      "delete_multi"
      "do"
      "drop_db"
      "drop_event"
      "drop_function"
      "drop_index"
      "drop_procedure"
      "drop_resource_group"
      "drop_role"
      "drop_server"
      "drop_spatial_reference_system"
      "drop_table"
      "drop_trigger"
      "drop_user"
      "drop_view"
      "empty_query"
      "execute_sql"
      "explain_other"
      "flush"
      "get_diagnostics"
      "grant"
      "grant_roles"
      "ha_close"
      "ha_open"
      "ha_read"
      "help"
      "import"
      "insert"
      "insert_select"
      "install_component"
      "install_plugin"
      "kill"
      "load"
      "lock_instance"
      "lock_tables"
      "optimize"
      "preload_keys"
      "prepare_sql"
      "purge"
      "purge_before_date"
      "release_savepoint"
      "rename_table"
      "rename_user"
      "repair"
      "replace"
      "replace_select"
      "reset"
      "resignal"
      "restart"
      "revoke"
      "revoke_all"
      "revoke_roles"
      "rollback"
      "rollback_to_savepoint"
      "savepoint"
      "select"
      "set_option"
      "set_password"
      "set_resource_group"
      "set_role"
      "signal"
      "show_binlog_events"
      "show_binlogs"
      "show_charsets"
      "show_collations"
      "show_create_db"
      "show_create_event"
      "show_create_func"
      "show_create_proc"
      "show_create_table"
      "show_create_trigger"
      "show_databases"
      "show_engine_logs"
      "show_engine_mutex"
      "show_engine_status"
      "show_events"
      "show_errors"
      "show_fields"
      "show_function_code"
      "show_function_status"
      "show_grants"
      "show_keys"
      "show_binary_log_status"
      "show_open_tables"
      "show_parse_tree"
      "show_plugins"
      "show_privileges"
      "show_procedure_code"
      "show_procedure_status"
      "show_processlist"
      "show_profile"
      "show_profiles"
      "show_relaylog_events"
      "show_replicas"
      "show_replica_status"
      "show_status"
      "show_storage_engines"
      "show_table_status"
      "show_tables"
      "show_triggers"
      "show_variables"
      "show_warnings"
      "show_create_user"
      "shutdown"
      "replica_start"
      "replica_stop"
      "group_replication_start"
      "group_replication_stop"
      "stmt_execute"
      "stmt_close"
      "stmt_fetch"
      "stmt_prepare"
      "stmt_reset"
      "stmt_send_long_data"
      "truncate"
      "uninstall_component"
      "uninstall_plugin"
      "unlock_instance"
      "unlock_tables"
      "update"
      "update_multi"
      "xa_commit"
      "xa_end"
      "xa_prepare"
      "xa_recover"
      "xa_rollback"
      "xa_start"
      "stmt_reprepare" ]
    |> List.map (sprintf "Com_%s")

type StatusCounters internal (id: int64) =
    let questionCount = AtomicCounter()
    let slowQueryCount = AtomicCounter()

    let commandCounters =
        reportedCommandNames
        |> List.map (fun name -> name, AtomicCounter())
        |> Map.ofList

    member internal _.RecordQuestion() = questionCount.Increment()
    member internal _.Id = id
    member internal _.Questions = questionCount.Value
    member internal _.SlowQueries = slowQueryCount.Value
    member internal _.RecordSlowQuery() = slowQueryCount.Increment()
    member internal _.RecordCommand name = commandCounters.[name].Increment()
    member internal _.CommandCount name = commandCounters.[name].Value

    member internal _.ResetQuestions() = questionCount.Reset()

    member internal _.ResetCommands() =
        commandCounters |> Map.iter (fun _ counter -> counter.Reset())

    member internal this.Reset() =
        this.ResetQuestions()
        this.ResetCommands()
        slowQueryCount.Reset()

let private processStatusCounters = StatusCounters 0L
let private connectionAttempts = AtomicCounter()
let private abortedConnections = AtomicCounter()
let private abortedClients = AtomicCounter()
let private maxUsedConnections = AtomicCounter()
let private wireBytesReceived = AtomicCounter()
let private wireBytesSent = AtomicCounter()
let private statusCounterId = ref 0L
let mutable private lastStatusFlushTicks = DateTime.UtcNow.Ticks

let internal recordConnectionAttempt () = connectionAttempts.Increment()
let internal recordAbortedConnection () = abortedConnections.Increment()
let internal recordAbortedClient () = abortedClients.Increment()
let internal resetStatusUptime () =
    Threading.Interlocked.Exchange(&lastStatusFlushTicks, DateTime.UtcNow.Ticks) |> ignore

let private uptimeSinceStatusFlush () =
    let elapsed = DateTime.UtcNow.Ticks - Threading.Interlocked.Read(&lastStatusFlushTicks)
    max 0L (elapsed / TimeSpan.TicksPerSecond)

let internal recordWireBytesReceived count = wireBytesReceived.Add count
let internal recordWireBytesSent count = wireBytesSent.Add count

let private sessionStatusCounters =
    Collections.Concurrent.ConcurrentDictionary<int64, WeakReference<StatusCounters>>()

let createStatusCounters () =
    let id = Threading.Interlocked.Increment statusCounterId
    let counters = StatusCounters id
    sessionStatusCounters.[id] <- WeakReference<StatusCounters>(counters)
    counters

let releaseStatusCounters (counters: StatusCounters) =
    sessionStatusCounters.TryRemove counters.Id |> ignore

let resetSessionStatuses () =
    sessionStatusCounters
    |> Seq.iter (fun (KeyValue(id, reference)) ->
        match reference.TryGetTarget() with
        | true, counters -> counters.Reset()
        | _ -> sessionStatusCounters.TryRemove id |> ignore)

let recordQuestion (sessionCounters: StatusCounters) =
    processStatusCounters.RecordQuestion()
    sessionCounters.RecordQuestion()

let recordSlowQuery (sessionCounters: StatusCounters) =
    processStatusCounters.RecordSlowQuery()
    sessionCounters.RecordSlowQuery()

let questions () = processStatusCounters.Questions
let slowQueries () = processStatusCounters.SlowQueries

let recordCommand (sessionCounters: StatusCounters) (StatusCommand name) =
    processStatusCounters.RecordCommand name
    sessionCounters.RecordCommand name

let resetQuestions () = processStatusCounters.ResetQuestions()

let resetCommandCounts () = processStatusCounters.ResetCommands()

let registerProcessAs (id: int64) (account: Fsdb.Auth.Account) (user: string) (host: string) : ProcessEntry =
    let entry =
        { Id = id
          Account = account
          User = user
          Host = host
          Db = None
          Command = "Sleep"
          State = ""
          StateSince = DateTime.Now
          Info = None
          CancelQuery = None
          CloseConnection = None }

    processes.[id] <- entry
    maxUsedConnections.RaiseTo(int64 processes.Count)
    entry

let registerProcess (id: int64) (user: string) (host: string) =
    registerProcessAs id (Fsdb.Auth.account user "%") user host

let beginProcessQuery (entry: ProcessEntry) info =
    entry.Command <- "Query"
    entry.State <- "executing"
    entry.StateSince <- DateTime.Now
    entry.Info <- Some info

let finishProcessQuery (entry: ProcessEntry) =
    entry.Command <- "Sleep"
    entry.State <- ""
    entry.StateSince <- DateTime.Now
    entry.Info <- None

let unregisterProcess (id: int64) = processes.TryRemove id |> ignore

let tryFindProcess (id: int64) : ProcessEntry option =
    match processes.TryGetValue id with
    | true, p -> Some p
    | _ -> None

let listProcesses () : ProcessEntry list =
    processes.Values |> Seq.sortBy (fun p -> p.Id) |> List.ofSeq

let connectedThreads () = processes.Count

let private runningThreads schedulerEnabled =
    let active = processes.Values |> Seq.filter (fun entry -> entry.Command <> "Sleep") |> Seq.length
    active + if schedulerEnabled && not processes.IsEmpty then 1 else 0

let private processlistColumns =
    [ intCol "ID"
      strCol "USER"
      strCol "HOST"
      strCol "DB"
      strCol "COMMAND"
      intCol "TIME"
      strCol "STATE"
      strCol "INFO" ]

let private innodbTrxColumn name columnType nullable =
    { col name columnType with
        Nullable = nullable
        Default = Some(DConst(VString "")) }

let private innodbTrxText name length nullable =
    { innodbTrxColumn name (TVarchar length) nullable with
        Charset = Some "utf8mb3"
        Collation = Some "utf8mb3_general_ci" }

let private maxInnoDbTrxQueryLength = 1024

let private innodbTrxColumns =
    [ innodbTrxColumn "trx_id" (TBigInt true) false
      innodbTrxText "trx_state" 13 false
      innodbTrxColumn "trx_started" (TDateTime 0) false
      innodbTrxText "trx_requested_lock_id" 126 true
      innodbTrxColumn "trx_wait_started" (TDateTime 0) true
      innodbTrxColumn "trx_weight" (TBigInt true) false
      innodbTrxColumn "trx_mysql_thread_id" (TBigInt true) false
      innodbTrxText "trx_query" maxInnoDbTrxQueryLength true
      innodbTrxText "trx_operation_state" 64 true
      innodbTrxColumn "trx_tables_in_use" (TBigInt true) false
      innodbTrxColumn "trx_tables_locked" (TBigInt true) false
      innodbTrxColumn "trx_lock_structs" (TBigInt true) false
      innodbTrxColumn "trx_lock_memory_bytes" (TBigInt true) false
      innodbTrxColumn "trx_rows_locked" (TBigInt true) false
      innodbTrxColumn "trx_rows_modified" (TBigInt true) false
      innodbTrxColumn "trx_concurrency_tickets" (TBigInt true) false
      innodbTrxText "trx_isolation_level" 16 false
      innodbTrxColumn "trx_unique_checks" (TInt false) false
      innodbTrxColumn "trx_foreign_key_checks" (TInt false) false
      innodbTrxText "trx_last_foreign_key_error" 256 true
      innodbTrxColumn "trx_adaptive_hash_latched" (TInt false) false
      innodbTrxColumn "trx_adaptive_hash_timeout" (TBigInt true) false
      innodbTrxColumn "trx_is_read_only" (TInt false) false
      innodbTrxColumn "trx_autocommit_non_locking" (TInt false) false
      innodbTrxColumn "trx_schedule_weight" (TBigInt true) true ]

/// Live connections the current viewer may see — its own only, unless it
/// holds `PROCESS`. Shared by the `information_schema.processlist` view and
/// `SHOW PROCESSLIST`.
let private visibleProcesses () : ProcessEntry list =
    let all = listProcesses ()

    match restrictedTo "PROCESS" with
    | Some account -> all |> List.filter (fun p -> Fsdb.Auth.sameAccount p.Account account)
    | None -> all

let private innodbTrxRows () =
    match currentViewer.Value with
    | None -> []
    | Some viewer ->
        let visible =
            visibleProcesses ()
            |> List.map (fun connection -> connection.Id, connection)
            |> Map.ofList

        TransactionRegistry.entries viewer.Store
        |> List.choose (fun (connectionId, transaction) ->
            visible
            |> Map.tryFind (int64 connectionId)
            |> Option.map (fun connection ->
                let metadata = transaction.Metadata
                let rowsLocked = max metadata.RowsModified metadata.LockStructs
                let tablesLocked = if rowsLocked = 0UL then 0UL else 1UL
                let query =
                    connection.Info
                    |> Option.map (fun text -> text.Substring(0, min text.Length maxInnoDbTrxQueryLength))

                [| VUInt metadata.Id
                   vs "RUNNING"
                   VDateTime metadata.Started
                   VNull
                   VNull
                   VUInt(metadata.RowsModified + rowsLocked)
                   VUInt(uint64 connectionId)
                   query |> Option.map VString |> Option.defaultValue VNull
                   VNull
                   VUInt 0UL
                   VUInt tablesLocked
                   VUInt metadata.LockStructs
                   VUInt 0UL
                   VUInt rowsLocked
                   VUInt metadata.RowsModified
                   VUInt 0UL
                   vs metadata.Isolation
                   vi (if metadata.UniqueChecks then 1 else 0)
                   vi (if metadata.ForeignKeyChecks then 1 else 0)
                   VNull
                   vi 0
                   VUInt 0UL
                   vi (if metadata.ReadOnly then 1 else 0)
                   vi 0
                   VNull |]))

/// `(ID, USER, HOST, DB, COMMAND, TIME, STATE, INFO)` per visible connection —
/// the `information_schema.processlist` row source.
let private processlistRows () : Value[] list =
    visibleProcesses ()
    |> List.map (fun ptmp ->
        [| VInt ptmp.Id
           vs ptmp.User
           vs ptmp.Host
           vopt ptmp.Db
           vs ptmp.Command
           vi (int (DateTime.Now - ptmp.StateSince).TotalSeconds)
           vs ptmp.State
           vopt ptmp.Info |])

// ---------------------------------------------------------------------------
// Stored-object catalogs projected from their row-backed mysql tables.
// ---------------------------------------------------------------------------

let private viewsColumns =
    let utf8mb3 collation (column: ColumnDef) =
        { column with Charset = Some "utf8mb3"; Collation = Some collation }
    let binary = utf8mb3 "utf8mb3_bin"
    let general = utf8mb3 "utf8mb3_general_ci"
    [ requiredCol "TABLE_CATALOG" (TVarchar 64) |> binary
      requiredCol "TABLE_SCHEMA" (TVarchar 64) |> binary
      requiredCol "TABLE_NAME" (TVarchar 64) |> binary
      col "VIEW_DEFINITION" TLongText |> binary
      col "CHECK_OPTION" (TEnum [ "NONE"; "LOCAL"; "CASCADED" ]) |> binary
      col "IS_UPDATABLE" (TEnum [ "NO"; "YES" ]) |> binary
      col "DEFINER" (TVarchar 288) |> binary
      col "SECURITY_TYPE" (TVarchar 7) |> binary
      requiredCol "CHARACTER_SET_CLIENT" (TVarchar 64) |> general
      requiredCol "COLLATION_CONNECTION" (TVarchar 64) |> general ]

/// Number of leading read-only sources before a table that can anchor a joined write.
let internal tryLeadingReadOnlyWritableTarget (source: FromItem) (joins: Join list) =
    match source with
    | FromSubquery _
    | FromLateral _
    | FromJsonTable _ ->
        let leadingJoins =
            joins
            |> List.takeWhile (fun join ->
                match join.Table with
                | FromSubquery _
                | FromLateral _
                | FromJsonTable _ -> true
                | _ -> false)
        let count = leadingJoins.Length

        match joins |> List.tryItem count with
        | Some targetJoin when (match targetJoin.Table with FromTable _ -> true | _ -> false) ->
            let canMove =
                if count = 0 then
                    (targetJoin.Kind = InnerJoin
                     || targetJoin.Kind = StraightJoin
                     || targetJoin.Kind = CrossJoin
                     || targetJoin.Kind = NaturalJoin)
                else
                    joins
                    |> List.take (count + 1)
                    |> List.forall (fun join ->
                        join.Kind = InnerJoin
                        || join.Kind = StraightJoin
                        || join.Kind = CrossJoin
                        || join.Kind = NaturalJoin)

            if canMove then Some(count + 1) else None
        | _ -> None
    | _ -> None

let internal projectionName (projection: Projection) =
    projection.Alias
    |> Option.orElse projection.SourceName
    |> Option.orElseWith (fun () ->
        match projection.Expression with
        | Col name | QualifiedCol(_, name) -> Some name
        | _ -> None)

/// Associate explicit inner joins across a parenthesized right operand when
/// no USING/NATURAL keys change column ownership. Bind bare inner ON columns
/// within the group before moving it beside earlier sources.
let internal flattenInnerJoinedOperands (catalog: Catalog) schema (select: SelectStmt) =
    let sourceColumns = function
        | FromTable table ->
            relationColumns catalog (table.Database |> Option.defaultValue schema) table.Table
            |> Option.map (fun columns -> table.Alias |> Option.defaultValue table.Table, columns)
        | FromSubquery(PlainSelect body, alias)
        | FromLateral(PlainSelect body, alias) ->
            let names = body.Projections |> List.map projectionName
            if names |> List.exists Option.isNone then None
            else Some(alias, names |> List.choose id)
        | _ -> None

    let bareColumns expression =
        Expression.fold (fun names node ->
            match node with
            | Col name -> Expression.Prune(name :: names)
            | _ -> Expression.Descend names) [] expression
        |> List.distinctBy _.ToLowerInvariant()

    let bindInnerJoins first (innerJoins: Join list) =
        if innerJoins |> List.forall (fun inner -> (bareColumns inner.On).IsEmpty) then
            Some innerJoins
        else
            let items = first :: (innerJoins |> List.map _.Table)
            let columns = items |> List.map sourceColumns
            if columns |> List.exists Option.isNone then
                None
            else
                let columns = columns |> List.choose id
                innerJoins
                |> List.mapi (fun index inner ->
                    let names = bareColumns inner.On
                    if names.IsEmpty then
                        Some inner
                    elif not (Expression.collectSubqueries inner.On).IsEmpty then
                        None
                    else
                        let visible = columns |> List.take (index + 2)
                        let bindings =
                            names
                            |> List.map (fun name ->
                                let owners =
                                    visible
                                    |> List.collect (fun (qualifier, sourceNames) ->
                                        sourceNames
                                        |> List.filter (fun column -> eqI column name)
                                        |> List.map (fun _ -> qualifier))
                                match owners with
                                | [ qualifier ] -> Some(name.ToLowerInvariant(), qualifier)
                                | _ -> None)
                        if bindings |> List.exists Option.isNone then
                            None
                        else
                            let bindings = bindings |> List.choose id |> Map.ofList
                            let on =
                                inner.On
                                |> Expression.rewrite (function
                                    | Col name ->
                                        bindings
                                        |> Map.tryFind (name.ToLowerInvariant())
                                        |> Option.map (fun qualifier -> QualifiedCol(qualifier, name))
                                    | _ -> None)
                            Some { inner with On = on })
                |> fun bound -> if bound |> List.exists Option.isNone then None else Some(bound |> List.choose id)

    let flatten (join: Join) =
        match join.Table with
        | FromJoinGroup(first, innerJoins)
            when join.Kind = InnerJoin
                 && join.Using.IsEmpty
                 && not innerJoins.IsEmpty
                 && (innerJoins
                     |> List.forall (fun inner ->
                         inner.Kind = InnerJoin
                         && inner.Using.IsEmpty)) ->
            match bindInnerJoins first innerJoins with
            | Some bound ->
                let last = bound.Length - 1
                { join with Table = first; On = Lit(VInt 1L) }
                :: (bound
                    |> List.mapi (fun index inner ->
                        if index = last then
                            { inner with On = BinOp(And, inner.On, join.On) }
                        else
                            inner))
            | None -> [ join ]
        | _ -> [ join ]

    { select with Joins = select.Joins |> List.collect flatten }

/// A referenced independent CTE reads like a derived table during a joined
/// view write. Recursive CTEs and their dependent read sources also become
/// derived sources; each wrapper retains the full CTE binding scope.
let internal inlineReadOnlyViewCtes (catalog: Catalog) schema (select: SelectStmt) =
    let select = Expression.pruneUnusedTopLevelCtes select
    let sources = (select.From |> Option.toList) @ (select.Joins |> List.map _.Table)
    let cteNames = select.Ctes |> List.map (fun cte -> cte.CteName.ToLowerInvariant()) |> Set.ofList

    let rec sourceReferences name = function
        | FromTable table ->
            table.Database.IsNone && eqI table.Table name
        | FromJoinGroup(first, joins) ->
            sourceReferences name first
            || (joins |> List.exists (fun join -> sourceReferences name join.Table))
        | FromSubquery(query, _) | FromLateral(query, _) -> queryReferences name query
        | _ -> false

    and selectReferences name (body: SelectStmt) =
        let cteReferences, shadowsOuter =
            body.Ctes
            |> List.fold (fun (found, shadowed) cte ->
                // Earlier definitions can still read the outer binding before
                // a later local CTE with the same name shadows it.
                let shadowsBody = shadowed || (cte.Recursive && eqI cte.CteName name)
                let references = not shadowsBody && queryReferences name cte.Body
                found || references, shadowed || eqI cte.CteName name) (false, false)
        cteReferences
        || (not shadowsOuter
            && ((body.From |> Option.exists (sourceReferences name))
                || (body.Joins |> List.exists (fun join -> sourceReferences name join.Table))))

    and queryReferences name = function
        | PlainSelect body -> selectReferences name body
        | UnionSelect(first, rest, _, _, _) ->
            selectReferences name first
            || (rest |> List.exists (snd >> selectReferences name))

    let referencesCte name = sources |> List.exists (sourceReferences name)

    let rec expandedProjections knownCtes (body: SelectStmt) =
        let hasStar =
            body.Projections
            |> List.exists (fun projection -> match projection.Expression with Star _ -> true | _ -> false)

        if not hasStar then
            Some body.Projections
        else
            body.From
            |> Option.bind (fun first ->
                let resolved =
                    first :: (body.Joins |> List.map _.Table)
                    |> List.map (sourceColumns knownCtes)

                if resolved |> List.exists Option.isNone then
                    None
                else
                    let sources = resolved |> List.choose id
                    let namesFor qualifier =
                        match sources |> List.filter (fun (name, _) -> eqI name qualifier) with
                        | [ (_, names) ] -> names
                        | _ -> []
                    let logical = FromItem.logicalSelectColumns namesFor body |> Result.toOption
                    let projections (qualifier, names) =
                        names
                        |> List.map (fun name -> Projection.create (QualifiedCol(qualifier, name)) None)

                    body.Projections
                    |> List.fold (fun expanded projection ->
                        expanded
                        |> Option.bind (fun previous ->
                            match projection.Expression with
                            | Star None ->
                                logical
                                |> Option.map (fun columns ->
                                    previous
                                    @ (columns
                                       |> List.map (fun column -> Projection.create column.Expression (Some column.Name))))
                            | Star(Some starQualifier) ->
                                match sources |> List.filter (fun (qualifier, _) -> eqI starQualifier qualifier) with
                                | [ source ] -> Some(previous @ projections source)
                                | _ -> None
                            | _ -> Some(previous @ [ projection ]))) (Some []))

    and sourceColumns knownCtes source =
        match source with
        | FromTable table ->
            (if table.Database.IsNone && Set.contains (table.Table.ToLowerInvariant()) cteNames then
                 Map.tryFind (table.Table.ToLowerInvariant()) knownCtes
             else
                 relationColumns catalog (table.Database |> Option.defaultValue schema) table.Table)
            |> Option.map (fun names -> table.Alias |> Option.defaultValue table.Table, names)
        | FromSubquery(PlainSelect body, alias) ->
            expandedProjections knownCtes body
            |> Option.bind (fun projections ->
                let names = projections |> List.map projectionName
                if names |> List.exists Option.isNone then None
                else Some(alias, names |> List.choose id))
        | _ -> None

    let tryInlineBody (cte: CommonTableExpr) =
        let rec independent = function
            | FromTable table ->
                table.Database.IsSome || not (Set.contains (table.Table.ToLowerInvariant()) cteNames)
            | FromSubquery(PlainSelect body, _) ->
                body.Ctes.IsEmpty
                && not (Expression.hasQualifiedOuterReference body)
                && (body.From |> Option.exists independent)
                && (body.Joins |> List.forall (_.Table >> independent))
            | _ -> false

        let independentSelect (body: SelectStmt) =
            body.Ctes.IsEmpty
            && (body.From |> Option.exists independent)
            && (body.Joins |> List.forall (_.Table >> independent))

        let independentBody =
            match cte.Body with
            | PlainSelect body -> independentSelect body
            | UnionSelect(first, rest, _, _, _) ->
                independentSelect first && (rest |> List.forall (snd >> independentSelect))

        if cte.Recursive || not (referencesCte cte.CteName) || not independentBody then None
        else
            if cte.CteColumns.IsEmpty then
                Some cte.Body
            else
                let first =
                    match cte.Body with
                    | PlainSelect body | UnionSelect(body, _, _, _, _) -> body
                expandedProjections Map.empty first
                |> Option.bind (fun expanded ->
                    if cte.CteColumns.Length <> expanded.Length
                       || (cte.CteColumns |> List.map _.ToLowerInvariant() |> Set.ofList).Count <> cte.CteColumns.Length then
                        None
                    else
                        let projections =
                            (cte.CteColumns, expanded)
                            ||> List.map2 (fun name projection -> { projection with Alias = Some name })
                        match cte.Body with
                        | PlainSelect body -> Some(PlainSelect { body with Projections = projections })
                        | UnionSelect(_, rest, orderBy, limit, offset) ->
                            let originalNames = expanded |> List.map projectionName
                            if originalNames |> List.exists Option.isNone then None
                            else
                                let originalNames = originalNames |> List.choose id
                                if (originalNames |> List.map _.ToLowerInvariant() |> Set.ofList).Count <> originalNames.Length then
                                    Some(UnionSelect({ first with Projections = projections }, rest, orderBy, limit, offset))
                                else
                                    let alias = "__fsdb_cte_output"
                                    let renamed =
                                        List.map2 (fun original name ->
                                            Projection.create (QualifiedCol(alias, original)) (Some name)) originalNames cte.CteColumns
                                    Some(PlainSelect
                                        { Projections = renamed
                                          IntoVariables = []
                                          IntoFile = None
                                          Distinct = false
                                          CalculateFoundRows = false
                                          StraightJoin = false
                                          From = Some(FromSubquery(cte.Body, alias))
                                          Joins = []
                                          Where = None
                                          GroupBy = []
                                          Rollup = false
                                          Windows = []
                                          Ctes = []
                                          Having = None
                                          OrderBy = []
                                          Limit = None
                                          Offset = None
                                          Locking = [] }))

    let inlineBodies =
        select.Ctes
        |> List.choose (fun cte ->
            tryInlineBody cte |> Option.map (fun body -> cte.CteName.ToLowerInvariant(), body))

    let referencedCtes =
        select.Ctes |> List.filter (fun cte -> referencesCte cte.CteName)
    let hasRecursiveCte = select.Ctes |> List.exists _.Recursive
    let hasDependentCte =
        select.Ctes
        |> List.mapi (fun index cte ->
            select.Ctes
            |> List.take index
            |> List.exists (fun earlier -> queryReferences earlier.CteName cte.Body))
        |> List.exists id

    let cteOutputNames =
        select.Ctes
        |> List.fold (fun known cte ->
            let first =
                match cte.Body with
                | PlainSelect body
                | UnionSelect(body, _, _, _, _) -> body
            let names =
                if not cte.CteColumns.IsEmpty then Some cte.CteColumns
                else
                    expandedProjections known first
                    |> Option.bind (fun projections ->
                        let names = projections |> List.map projectionName
                        if names |> List.exists Option.isNone then None
                        else Some(List.choose id names))
            match names with
            | Some names
                when not names.IsEmpty
                     && (names |> List.map _.ToLowerInvariant() |> Set.ofList).Count = names.Length ->
                Map.add (cte.CteName.ToLowerInvariant()) names known
            | _ -> known) Map.empty

    let wrappedSources =
        referencedCtes
        |> List.choose (fun cte ->
            cteOutputNames
            |> Map.tryFind (cte.CteName.ToLowerInvariant())
            |> Option.map (fun names -> cte.CteName.ToLowerInvariant(), names))

    let wrapCteSources namesByCte =
        let rec expand activeNames rewriteExpressions = function
            | FromTable table as source
                when table.Database.IsNone && Map.containsKey (table.Table.ToLowerInvariant()) activeNames ->
                let names = activeNames.[table.Table.ToLowerInvariant()]
                let wrapper =
                    { Projections = names |> List.map (fun column -> Projection.create (Col column) (Some column))
                      IntoVariables = []
                      IntoFile = None
                      Distinct = false
                      CalculateFoundRows = false
                      StraightJoin = false
                      From = Some source
                      Joins = []
                      Where = None
                      GroupBy = []
                      Rollup = false
                      Windows = []
                      Ctes = select.Ctes
                      Having = None
                      OrderBy = []
                      Limit = None
                      Offset = None
                      Locking = [] }
                FromSubquery(PlainSelect wrapper, table.Alias |> Option.defaultValue table.Table)
            | FromSubquery(query, alias) ->
                FromSubquery(expandQuery activeNames rewriteExpressions query, alias)
            | FromLateral(PlainSelect body, alias) ->
                FromLateral(expandQuery activeNames rewriteExpressions (PlainSelect body), alias)
            | FromJoinGroup(first, joins) ->
                FromJoinGroup(
                    expand activeNames rewriteExpressions first,
                    joins |> List.map (fun join -> { join with Table = expand activeNames rewriteExpressions join.Table })
                )
            | source -> source

        and replaceExpression activeNames = function
            | Subquery body -> Some(Subquery(expandSelect activeNames true body))
            | Exists body -> Some(Exists(expandSelect activeNames true body))
            | InSubquery(value, body) ->
                Some(InSubquery(expandExpression activeNames value, expandSelect activeNames true body))
            | QuantifiedComparison(value, operator, quantifier, body) ->
                Some(QuantifiedComparison(expandExpression activeNames value, operator, quantifier, expandSelect activeNames true body))
            | _ -> None

        and expandExpression activeNames expression = Expression.rewriteTree (replaceExpression activeNames) expression

        and expandQuery activeNames rewriteExpressions = function
            | PlainSelect body -> PlainSelect(expandSelect activeNames rewriteExpressions body)
            | UnionSelect(first, rest, orderBy, limit, offset) ->
                UnionSelect(
                    expandSelect activeNames true first,
                    rest |> List.map (fun (kind, body) -> kind, expandSelect activeNames true body),
                    orderBy |> List.map (fun (expression, direction) -> expandExpression activeNames expression, direction),
                    limit |> Option.map (expandExpression activeNames),
                    offset |> Option.map (expandExpression activeNames)
                )

        and expandSelect activeNames rewriteExpressions body =
            let localNames =
                body.Ctes
                |> List.fold (fun names cte -> Map.remove (cte.CteName.ToLowerInvariant()) names) activeNames
            let directExpressions =
                if rewriteExpressions then
                    // Nested FROM and CTE bodies have their own name scopes.
                    Expression.rewriteSelectExpressions
                        (replaceExpression localNames)
                        { body with From = None; Joins = []; Ctes = [] }
                else body
            let ctes, _ =
                body.Ctes
                |> List.mapFold (fun visibleNames cte ->
                    // A recursive CTE binds its own name within its body.
                    // A local binding with the outer CTE's name must not be
                    // rewritten as a reference to that outer binding.
                    let bodyNames =
                        if cte.Recursive then Map.remove (cte.CteName.ToLowerInvariant()) visibleNames
                        else visibleNames
                    let expanded = { cte with Body = expandQuery bodyNames true cte.Body }
                    expanded, Map.remove (cte.CteName.ToLowerInvariant()) visibleNames) activeNames
            { body with
                Projections = directExpressions.Projections
                From = body.From |> Option.map (expand localNames false)
                Joins =
                    body.Joins
                    |> List.map (fun join ->
                        { join with
                            Table = expand localNames false join.Table
                            On = if rewriteExpressions then expandExpression localNames join.On else join.On })
                Ctes = ctes
                Where = directExpressions.Where
                GroupBy = directExpressions.GroupBy
                Windows = directExpressions.Windows
                Having = directExpressions.Having
                OrderBy = directExpressions.OrderBy
                Limit = directExpressions.Limit
                Offset = directExpressions.Offset }

        { select with
            From = select.From |> Option.map (expand namesByCte true)
            Joins = select.Joins |> List.map (fun join -> { join with Table = expand namesByCte true join.Table })
            Ctes = [] }

    // Wrapping a CTE moves its binding scope into each derived source.
    // Companion queries may read the exposed columns or re-read an inferable
    // binding, including through local CTEs with scoped names.
    let rec needsCteScope = function
        | FromTable table ->
            table.Database.IsNone && Set.contains (table.Table.ToLowerInvariant()) cteNames
        | FromJoinGroup(first, joins) ->
            needsCteScope first || (joins |> List.exists (_.Table >> needsCteScope))
        | FromSubquery(body, _) | FromLateral(body, _) -> queryNeedsCteScope body
        | FromJsonTable(source, _, _, _) -> not (Expression.collectSubqueries source).IsEmpty

    and queryNeedsCteScope = function
        | PlainSelect body -> selectNeedsCteScope body
        | UnionSelect(first, rest, orderBy, limit, offset) ->
            let hasSubquery expression = not (Expression.collectSubqueries expression).IsEmpty
            selectNeedsCteScope first
            || (rest |> List.exists (snd >> selectNeedsCteScope))
            || (orderBy |> List.exists (fst >> hasSubquery))
            || (limit |> Option.exists hasSubquery)
            || (offset |> Option.exists hasSubquery)

    and selectNeedsCteScope (body: SelectStmt) =
        not body.Ctes.IsEmpty
        || (body.From |> Option.exists needsCteScope)
        || (body.Joins |> List.exists (_.Table >> needsCteScope))
        || expressionSubqueriesNeedCteScope body

    and expressionSubqueriesNeedCteScope body =
        Expression.statementExists
            (fun expression ->
                Expression.subqueries expression
                |> List.exists (PlainSelect >> queryNeedsCteScope))
            (Select body)

    let rec canWrapNestedSource = function
        | FromTable table ->
            table.Database.IsSome
            || not (Set.contains (table.Table.ToLowerInvariant()) cteNames)
            || Map.containsKey (table.Table.ToLowerInvariant()) cteOutputNames
        | FromJoinGroup(first, joins) ->
            canWrapNestedSource first
            && (joins |> List.forall (_.Table >> canWrapNestedSource))
        | FromSubquery(query, _) | FromLateral(query, _) -> canWrapNestedQuery query
        | FromJsonTable(source, _, _, _) -> Expression.collectSubqueries source |> List.isEmpty

    and canWrapNestedQuery = function
        | PlainSelect body -> canWrapNestedSelect body
        | UnionSelect(first, rest, orderBy, limit, offset) ->
            let canWrapExpression expression =
                Expression.collectSubqueries expression |> List.forall canWrapNestedSelect
            canWrapNestedSelect first
            && (rest |> List.forall (snd >> canWrapNestedSelect))
            && (orderBy |> List.forall (fst >> canWrapExpression))
            && (limit |> Option.forall canWrapExpression)
            && (offset |> Option.forall canWrapExpression)

    and canWrapNestedSelect (body: SelectStmt) =
        (body.Ctes
         |> List.forall (fun cte ->
             (cte.Recursive
              || not (Set.contains (cte.CteName.ToLowerInvariant()) cteNames)
                 || (match cte.Body with
                     | PlainSelect nested -> nested.From.IsNone && nested.Joins.IsEmpty && nested.Ctes.IsEmpty
                     | _ -> false))
             && canWrapNestedQuery cte.Body))
        && (body.From |> Option.forall canWrapNestedSource)
        && (body.Joins |> List.forall (_.Table >> canWrapNestedSource))
        && not (Expression.statementExists
            (fun expression ->
                Expression.subqueries expression
                |> List.exists (canWrapNestedSelect >> not))
            (Select body))

    let wrappableCompanionSource = function
        | FromTable _ -> true
        | FromSubquery(query, _) -> canWrapNestedQuery query
        | FromLateral(PlainSelect body, _) -> canWrapNestedSelect body
        | FromLateral(body, _) -> not (queryNeedsCteScope body)
        | FromJsonTable(source, _, _, _) -> Expression.collectSubqueries source |> List.isEmpty
        | _ -> false

    // A dependent CTE cannot be inlined alone. Keep its earlier bindings in
    // the derived wrapper, just as a recursive CTE keeps its own scope.
    if (hasRecursiveCte || hasDependentCte)
       && not referencedCtes.IsEmpty
       && wrappedSources.Length = referencedCtes.Length
       && cteNames.Count = select.Ctes.Length
       && (sources |> List.forall wrappableCompanionSource)
       && (select.From |> Option.isSome) then
        wrapCteSources (Map.ofList wrappedSources)
    elif select.Ctes.IsEmpty
       || cteNames.Count <> select.Ctes.Length
       || (sources |> List.exists (function FromTable _ -> false | _ -> true))
       || Expression.statementExists
           (function
            | Subquery _ | Exists _ | InSubquery _ | QuantifiedComparison _ -> true
            | _ -> false)
           (Select select)
       || inlineBodies.Length <> select.Ctes.Length then
        select
    else
        let ctes = inlineBodies |> Map.ofList
        let expand = function
            | FromTable table as source when table.Database.IsNone ->
                ctes
                |> Map.tryFind (table.Table.ToLowerInvariant())
                |> Option.map (fun body -> FromSubquery(body, table.Alias |> Option.defaultValue table.Table))
                |> Option.defaultValue source
            | source -> source

        { select with
            From = select.From |> Option.map expand
            Joins = select.Joins |> List.map (fun join -> { join with Table = expand join.Table })
            Ctes = [] }

let private viewTableKey (schema: string) (reference: TableRef) =
    (reference.Database |> Option.defaultValue schema).ToLowerInvariant(), reference.Table.ToLowerInvariant()

let private viewPredicateExpressions (select: SelectStmt) =
    Option.toList select.Where @ List.collect Join.conditions select.Joins @ List.map fst select.OrderBy

/// Reads owned by a saved view's expressions. The metadata check sees all
/// opened sources; write resolution can stop at materialization boundaries.
let internal viewExpressionReadTablesWithSemijoins catalog schema canMerge includeProjection semijoinSubqueries (select: SelectStmt) =
    let views = lazy (viewCatalogEntries catalog |> List.map (fun view -> (view.Schema.ToLowerInvariant(), view.Name.ToLowerInvariant()), view) |> Map.ofList)
    let crosses schema algorithm body = canMerge |> Option.forall (fun decide -> decide schema algorithm body)
    let rec extend seen schema scope (definitions: CommonTableExpr list) =
        (scope, definitions)
        ||> List.fold (fun previous cte ->
            let name = cte.CteName.ToLowerInvariant()
            let visible = if cte.Recursive then Map.add name (lazy Set.empty, lazy Set.empty) previous else previous
            let reads merged = if crosses schema None cte.Body then query seen schema visible merged cte.Body else Set.empty
            Map.add name (lazy (reads false), lazy (reads true)) previous)
    and query seen schema scope merged = function
        | PlainSelect select -> block seen schema (extend seen schema scope select.Ctes) merged select
        | UnionSelect(first, rest, orderBy, limit, offset) ->
            let scope = extend seen schema scope first.Ctes
            let reads =
                [ yield block seen schema scope merged first
                  for _, branch in rest do
                      yield block seen schema (extend seen schema scope branch.Ctes) merged branch
                  yield expressions seen schema scope (fun _ -> false) (List.map fst orderBy @ Option.toList limit @ Option.toList offset) ]
            Set.unionMany reads
    and block seen schema scope merged (select: SelectStmt) =
        let semijoin = if merged then semijoinSubqueries schema select else fun _ -> false
        let values =
            viewPredicateExpressions select @ (select.Projections |> List.map _.Expression)
            @ select.GroupBy @ Option.toList select.Having @ Option.toList select.Limit @ Option.toList select.Offset
            @ (select.Windows |> List.collect (snd >> OverSpec >> Expression.overExpressions))
        let sources = Option.toList select.From @ (select.Joins |> List.map _.Table)
        Set.union (expressions seen schema scope semijoin values) (sources |> List.map (source seen schema scope merged) |> Set.unionMany)
    and expressions seen schema scope semijoin values =
        values
        |> List.collect Expression.collectSubqueries
        |> List.map (fun select -> query seen schema scope (semijoin select) (PlainSelect select))
        |> Set.unionMany
    and source seen schema scope merged = function
        | FromTable table ->
            let local = if table.Database.IsNone then Map.tryFind (table.Table.ToLowerInvariant()) scope else None
            match local with
            | Some(normal, nested) -> if merged then nested.Value else normal.Value
            | None when table.Database.IsNone && eqI "DUAL" table.Table -> Set.empty
            | None ->
                let key = viewTableKey schema table
                match Map.tryFind key views.Value with
                | None -> if merged then Set.empty else Set.singleton key
                | Some _ when Set.contains key seen || Set.count seen >= Limits.maxViewMetadataNesting -> Set.empty
                | Some entry when canMerge.IsSome && eqI entry.Algorithm "TEMPTABLE" -> Set.empty
                | Some entry ->
                    let reads = if canMerge.IsNone then Set.singleton key else Set.empty
                    match (Parser.parseSavedViewDefinition entry.Definition |> Result.map _.Statement) with
                    | Ok(Select definition) when crosses entry.Schema (Some entry.Algorithm) (PlainSelect definition) ->
                        Set.union reads (query (Set.add key seen) entry.Schema Map.empty merged (PlainSelect definition))
                    | Ok(Union(first, rest, orderBy, limit, offset)) when canMerge.IsNone ->
                        Set.union reads (query (Set.add key seen) entry.Schema Map.empty merged (UnionSelect(first, rest, orderBy, limit, offset)))
                    | _ -> reads
        | FromJoinGroup(first, joins) ->
            (first :: (joins |> List.map (fun (join: Join) -> join.Table)))
            |> List.map (source seen schema scope merged)
            |> Set.unionMany
        | FromLateral(body, alias) when alias = SelectStmt.setExpressionAlias -> query seen schema scope merged body
        | FromLateral(body, _) | FromSubquery(body, _) when crosses schema None body -> query seen schema scope merged body
        | FromJsonTable(value, _, _, _) -> expressions seen schema scope (fun _ -> false) [ value ]
        | _ -> Set.empty

    let sources = SelectStmt.sourceLeaves select
    let tableFunctions = sources |> List.choose (function FromJsonTable(value, _, _, _) -> Some value | _ -> None)
    let values = viewPredicateExpressions select @ tableFunctions
    let values = if includeProjection then values @ (select.Projections |> List.map _.Expression) else values
    let scope = extend Set.empty schema Map.empty select.Ctes
    expressions Set.empty schema scope (semijoinSubqueries schema select) values

let internal viewExpressionReadTables catalog schema canMerge includeProjection select =
    let canMerge = canMerge |> Option.map (fun decide _ _ body -> decide body)
    viewExpressionReadTablesWithSemijoins catalog schema canMerge includeProjection (fun _ _ _ -> false) select

let private viewDefinitionReadsOwnTable catalog schema (select: SelectStmt) =
    match select.From, select.Joins with
    | Some(FromTable source), [] ->
        let database, table = viewTableKey schema source
        let physical = catalog |> Map.tryFind database |> Option.exists (Map.containsKey table)
        let shadowed = source.Database.IsNone && (select.Ctes |> List.exists (fun cte -> eqI cte.CteName source.Table))
        physical && not shadowed && Set.contains (database, table) (viewExpressionReadTables catalog schema None true select)
    | _ -> false

let internal viewDefinitionInheritsSelfRead catalog schema select =
    let views = lazy (viewCatalogEntries catalog)
    let rec check seen schema (select: SelectStmt) =
        viewDefinitionReadsOwnTable catalog schema select
        || (match select.From, select.Joins with
            | Some(FromTable source), [] when source.Database.IsSome || not (select.Ctes |> List.exists (fun cte -> eqI cte.CteName source.Table)) ->
                let key = viewTableKey schema source
                if Set.contains key seen || Set.count seen >= Limits.maxViewMetadataNesting then false
                else
                    views.Value
                    |> List.tryFind (fun entry -> (entry.Schema.ToLowerInvariant(), entry.Name.ToLowerInvariant()) = key)
                    |> Option.exists (fun entry ->
                        match (Parser.parseSavedViewDefinition entry.Definition |> Result.map _.Statement) with
                        | Ok(Select definition) -> check (Set.add key seen) entry.Schema definition
                        | _ -> false)
            | _ -> false)
    check Set.empty schema select

let internal viewDefinitionHasWindow (select: SelectStmt) =
    let hasWindow = Expression.exists (function WindowOver _ -> true | _ -> false)
    not select.Windows.IsEmpty
    || (select.Projections |> List.exists (_.Expression >> hasWindow))
    || (select.OrderBy |> List.exists (fst >> hasWindow))

let internal viewDefinitionIsUpdatable (catalog: Catalog) schema algorithm statement =
    let views = lazy (viewCatalogEntries catalog)

    let isPhysicalTable defaultSchema (source: TableRef) =
        let sourceSchema = source.Database |> Option.defaultValue defaultSchema

        catalog
        |> Map.tryFind sourceSchema
        |> Option.bind (Map.tryFind (source.Table.ToLowerInvariant()))
        |> Option.isSome

    let rec check seen schema (algorithm: string) statement =
        let sourceAllowsUpdates (source: TableRef) =
            let sourceSchema = source.Database |> Option.defaultValue schema
            let key = sourceSchema.ToLowerInvariant(), source.Table.ToLowerInvariant()

            if isPhysicalTable schema source then
                true
            else
                views.Value
                |> List.tryFind (fun view ->
                    view.Schema.Equals(sourceSchema, StringComparison.OrdinalIgnoreCase)
                    && view.Name.Equals(source.Table, StringComparison.OrdinalIgnoreCase))
                |> Option.exists (fun sourceView ->
                    not (Set.contains key seen)
                    && (match Parser.parseSavedViewDefinition sourceView.Definition with
                        | Ok parsed -> check (Set.add key seen) sourceView.Schema sourceView.Algorithm parsed.Statement
                        | Error _ -> false))

        match algorithm.Equals("TEMPTABLE", StringComparison.OrdinalIgnoreCase), statement with
        | true, _ -> false
        | _, Select parsed ->
            let select =
                parsed |> inlineReadOnlyViewCtes catalog schema |> flattenInnerJoinedOperands catalog schema
            match select.From with
            | Some source ->
                let sourceAllowsUpdates = function
                    | FromTable table when
                        table.Database.IsNone
                        && (select.Ctes |> List.exists (fun cte -> eqI cte.CteName table.Table)) -> true
                    | FromTable table -> sourceAllowsUpdates table
                    // MySQL's view metadata treats a derived or CTE source as
                    // updatable when the outer SELECT exposes its columns, even
                    // when the source itself cannot accept a write.
                    | FromSubquery _ -> true
                    | _ -> false
                let sourceSupported = function
                    | FromTable _ | FromSubquery _ | FromLateral _ | FromJsonTable _ -> true
                    | FromJoinGroup _ -> false
                let joinsSupported =
                    select.Joins
                    |> List.forall (fun join ->
                        (join.Kind = InnerJoin
                         || join.Kind = StraightJoin
                         || join.Kind = CrossJoin
                         || join.Kind = NaturalJoin)
                        && sourceSupported join.Table)
                let queryAllowsUpdates =
                    not select.Distinct
                    && not select.CalculateFoundRows
                    && select.GroupBy.IsEmpty
                    && not select.Rollup
                    && not (viewDefinitionHasWindow select)
                    && select.Having.IsNone
                    && select.Limit.IsNone
                    && select.Offset.IsNone
                    && select.Locking.IsEmpty
                    && (select.Projections
                        |> List.exists (fun { Expression = expression } ->
                            match expression with
                            | Col _
                            | QualifiedCol _
                            | Star _ -> true
                            | _ -> false))

                let writableSource =
                    sourceAllowsUpdates source
                    || (select.Joins |> List.exists (fun join -> sourceAllowsUpdates join.Table))
                queryAllowsUpdates && sourceSupported source && joinsSupported && writableSource
                && not (viewDefinitionReadsOwnTable catalog schema parsed)
            | _ -> false
        | _ -> false

    check Set.empty schema algorithm statement

let private isUpdatableView catalog (view: SystemCatalog.View.Entry) =
    match Parser.parseSavedViewDefinition view.Definition with
    | Ok parsed -> viewDefinitionIsUpdatable catalog view.Schema view.Algorithm parsed.Statement
    | Error _ -> false

let private viewsRows (catalog: Catalog) : Value[] list =
    viewCatalogEntries catalog
    |> List.map (fun view ->
        [| vs "def"; vs view.Schema; vs view.Name; vs (canonicalViewDefinition catalog view.Schema true view.Definition); vs view.CheckOption; vs (if isUpdatableView catalog view then "YES" else "NO"); vs view.Definer
           vs view.SecurityType; vs view.CharacterSetClient; vs view.CollationConnection |])

let private viewTableUsageColumns =
    [ col "VIEW_CATALOG" (TVarchar 64)
      col "VIEW_SCHEMA" (TVarchar 64)
      col "VIEW_NAME" (TVarchar 64)
      col "TABLE_CATALOG" (TVarchar 64)
      col "TABLE_SCHEMA" (TVarchar 64)
      col "TABLE_NAME" (TVarchar 64) ]

let private viewerCanShowView schema name =
    match currentViewer.Value with
    | None -> true
    | Some viewer ->
        Fsdb.Auth.checkForAccountWithRoles
            viewer.Store
            viewer.Account
            viewer.ActiveRoles
            [ "SHOW VIEW", Fsdb.Auth.OnTable(schema, name) ]
        |> Result.isOk

let private viewTableUsageRows (catalog: Catalog) =
    let visible viewSchema viewName tableSchema tableName =
        match currentViewer.Value with
        | None -> true
        | Some viewer ->
            viewerCanShowView viewSchema viewName
            && Fsdb.Auth.canSeeTableForAccountWithRoles
                viewer.Store
                viewer.Account
                viewer.ActiveRoles
                tableSchema
                tableName

    viewCatalogEntries catalog
    |> List.collect (fun view ->
        match Parser.parseSavedViewDefinition view.Definition with
        | Error _ -> []
        | Ok definition ->
            Fsdb.Auth.requiredPrivileges view.Schema definition.Statement
            |> List.choose (function
                | "SELECT", Fsdb.Auth.OnTable(tableSchema, tableName) ->
                    Some(tableSchema, tableName)
                | _ -> None)
            |> List.distinctBy (fun (schema, table) -> schema.ToLowerInvariant(), table.ToLowerInvariant())
            |> List.filter (fun (schema, table) -> visible view.Schema view.Name schema table)
            |> List.map (fun (schema, table) ->
                [| vs "def"; vs view.Schema; vs view.Name; vs "def"; vs schema; vs table |]))

let private viewRoutineUsageColumns =
    [ col "TABLE_CATALOG" (TVarchar 64)
      col "TABLE_SCHEMA" (TVarchar 64)
      col "TABLE_NAME" (TVarchar 64)
      col "SPECIFIC_CATALOG" (TVarchar 64)
      col "SPECIFIC_SCHEMA" (TVarchar 64)
      requiredCol "SPECIFIC_NAME" (TVarchar 64) ]

let rec private calledFunctionsInExpression (expression: Expr) : string list =
    let direct =
        Fsdb.Sql.Expression.collect
            (function
            | FuncCall(name, _) -> Some name
            | _ -> None)
            expression

    direct
    @ (Fsdb.Sql.Expression.collectSubqueries expression
       |> List.collect calledFunctionsInSelect)

and private calledFunctionsInFromItem (item: FromItem) : string list =
    match item with
    | FromJoinGroup(source, joins) ->
        calledFunctionsInFromItem source
        @ (joins |> List.collect (fun join -> calledFunctionsInFromItem join.Table @ calledFunctionsInExpression join.On))
    | FromTable _ -> []
    | FromSubquery(query, _)
    | FromLateral(query, _) -> calledFunctionsInSelectOrUnion query
    | FromJsonTable(source, _, _, _) -> calledFunctionsInExpression source

and private calledFunctionsInSelect (select: SelectStmt) : string list =
    let expressions =
        (select.Projections |> List.map _.Expression)
        @ Option.toList select.Where
        @ Option.toList select.Having
        @ select.GroupBy
        @ (select.OrderBy |> List.map fst)
        @ Option.toList select.Limit
        @ Option.toList select.Offset
        @ (select.Joins |> List.map _.On)
        @ (select.Windows
           |> List.collect (snd >> OverSpec >> Fsdb.Sql.Expression.overExpressions))

    (expressions |> List.collect calledFunctionsInExpression)
    @ (select.From |> Option.map calledFunctionsInFromItem |> Option.defaultValue [])
    @ (select.Joins |> List.collect (_.Table >> calledFunctionsInFromItem))
    @ (select.Ctes |> List.collect (_.Body >> calledFunctionsInSelectOrUnion))

and private calledFunctionsInSelectOrUnion (query: SelectOrUnion) : string list =
    match query with
    | PlainSelect select -> calledFunctionsInSelect select
    | UnionSelect(first, rest, orderBy, limit, offset) ->
        calledFunctionsInSelect first
        @ (rest |> List.collect (snd >> calledFunctionsInSelect))
        @ (orderBy |> List.collect (fst >> calledFunctionsInExpression))
        @ (limit |> Option.map calledFunctionsInExpression |> Option.defaultValue [])
        @ (offset |> Option.map calledFunctionsInExpression |> Option.defaultValue [])

let private viewRoutineUsageRows (catalog: Catalog) =
    let functions =
        mysqlTable catalog "functions"
        |> Option.map (fun table ->
            table.RowsArray
            |> Seq.choose SystemCatalog.StoredFunction.tryRead
            |> List.ofSeq)
        |> Option.defaultValue []

    let resolve (viewSchema: string) (name: string) =
        let separator = name.IndexOf('.')

        let schema, functionName, qualified =
            if separator < 0 then
                viewSchema, name, false
            else
                name.Substring(0, separator), name.Substring(separator + 1), true

        let native =
            not qualified
            && (Functions.lookup functionName Functions.builtins |> Option.isSome
                || Functions.lookupAggregate functionName Functions.builtins |> Option.isSome)

        if native then
            None
        else
            functions
            |> List.tryFind (fun routine -> eqI routine.Schema schema && eqI routine.Name functionName)
            |> Option.map (fun routine -> routine.Schema, routine.Name)

    let canSee viewSchema viewName routineSchema =
        match currentViewer.Value with
        | None -> true
        | Some viewer ->
            viewerCanShowView viewSchema viewName
            && (Fsdb.Auth.checkForAccountWithRoles
                    viewer.Store
                    viewer.Account
                    viewer.ActiveRoles
                    [ "EXECUTE", Fsdb.Auth.OnDb routineSchema ]
                |> Result.isOk)

    viewCatalogEntries catalog
    |> List.collect (fun view ->
        match Parser.parseSavedViewDefinition view.Definition with
        | Error _ -> []
        | Ok definition ->
            let calls =
                match definition.Statement with
                | Select select -> calledFunctionsInSelect select
                | Union(first, rest, orderBy, limit, offset) ->
                    calledFunctionsInSelectOrUnion(UnionSelect(first, rest, orderBy, limit, offset))
                | _ -> []

            calls
            |> List.choose (resolve view.Schema)
            |> List.distinctBy (fun (schema, name) -> schema.ToLowerInvariant(), name.ToLowerInvariant())
            |> List.filter (fun (schema, _) -> canSee view.Schema view.Name schema)
            |> List.map (fun (schema, name) ->
                [| vs "def"; vs view.Schema; vs view.Name; vs "def"; vs schema; vs name |]))

let private routinesColumns =
    [ strCol "SPECIFIC_NAME"
      strCol "ROUTINE_CATALOG"
      strCol "ROUTINE_SCHEMA"
      strCol "ROUTINE_NAME"
      strCol "ROUTINE_TYPE"
      strCol "DATA_TYPE"
      intCol "CHARACTER_MAXIMUM_LENGTH"
      intCol "CHARACTER_OCTET_LENGTH"
      intCol "NUMERIC_PRECISION"
      intCol "NUMERIC_SCALE"
      intCol "DATETIME_PRECISION"
      strCol "CHARACTER_SET_NAME"
      strCol "COLLATION_NAME"
      strCol "DTD_IDENTIFIER"
      strCol "ROUTINE_BODY"
      strCol "ROUTINE_DEFINITION"
      strCol "EXTERNAL_NAME"
      strCol "EXTERNAL_LANGUAGE"
      strCol "PARAMETER_STYLE"
      strCol "IS_DETERMINISTIC"
      col "SQL_DATA_ACCESS" (TEnum [ "CONTAINS SQL"; "NO SQL"; "READS SQL DATA"; "MODIFIES SQL DATA" ])
      strCol "SQL_PATH"
      col "SECURITY_TYPE" (TEnum [ "DEFAULT"; "INVOKER"; "DEFINER" ])
      col "CREATED" (TDateTime 0)
      col "LAST_ALTERED" (TDateTime 0)
      // MySQL retains obsolete SET slots in routine metadata.
      col "SQL_MODE"
          (TSet [ "REAL_AS_FLOAT"; "PIPES_AS_CONCAT"; "ANSI_QUOTES"; "IGNORE_SPACE"
                  "NOT_USED"; "ONLY_FULL_GROUP_BY"; "NO_UNSIGNED_SUBTRACTION"; "NO_DIR_IN_CREATE"
                  "NOT_USED_9"; "NOT_USED_10"; "NOT_USED_11"; "NOT_USED_12"
                  "NOT_USED_13"; "NOT_USED_14"; "NOT_USED_15"; "NOT_USED_16"
                  "NOT_USED_17"; "NOT_USED_18"; "ANSI"; "NO_AUTO_VALUE_ON_ZERO"
                  "NO_BACKSLASH_ESCAPES"; "STRICT_TRANS_TABLES"; "STRICT_ALL_TABLES"; "NO_ZERO_IN_DATE"
                  "NO_ZERO_DATE"; "ALLOW_INVALID_DATES"; "ERROR_FOR_DIVISION_BY_ZERO"; "TRADITIONAL"
                  "NOT_USED_29"; "HIGH_NOT_PRECEDENCE"; "NO_ENGINE_SUBSTITUTION"; "PAD_CHAR_TO_FULL_LENGTH"
                  "TIME_TRUNCATE_FRACTIONAL" ])
      strCol "ROUTINE_COMMENT"
      strCol "DEFINER"
      strCol "CHARACTER_SET_CLIENT"
      strCol "COLLATION_CONNECTION"
      strCol "DATABASE_COLLATION" ]

let private routineAccess schema definer =
    match currentViewer.Value, Fsdb.Auth.tryParseAccount definer with
    | None, _ -> true, true
    | Some _, None -> false, false
    | Some viewer, Some owner ->
        let ownsRoutine = Fsdb.Auth.sameAccount viewer.Account owner
        let seesDefinitions =
            ownsRoutine
            || Fsdb.Auth.hasGlobalPrivForAccountWithRoles viewer.Store viewer.Account viewer.ActiveRoles "SELECT"
            || (Fsdb.Auth.checkForAccountWithRoles
                    viewer.Store
                    viewer.Account
                    viewer.ActiveRoles
                    [ "ALTER ROUTINE", Fsdb.Auth.OnDb schema ]
                |> Result.isOk)

        let canExecute =
            Fsdb.Auth.checkForAccountWithRoles
                viewer.Store
                viewer.Account
                viewer.ActiveRoles
                [ "EXECUTE", Fsdb.Auth.OnDb schema ]
            |> Result.isOk

        seesDefinitions || canExecute, seesDefinitions

let private routineVisible schema definer = routineAccess schema definer |> fst
let private routineDefinitionVisible schema definer = routineAccess schema definer |> snd

type private RoutineSummary =
    { Schema: string
      Name: string
      Kind: string
      Definer: string
      Created: DateTime option
      Modified: DateTime option
      SecurityType: string
      Comment: string }

let private routineSummary schema name kind definer created modified security comment =
    { Schema = schema
      Name = name
      Kind = kind
      Definer = definer
      Created = created
      Modified = modified |> Option.orElse created
      SecurityType = security
      Comment = comment }

let private routineEntries (catalog: Catalog) =
    let procedures =
        mysqlTable catalog "routines"
        |> Option.map (fun table ->
            table.RowsArray
            |> Seq.choose SystemCatalog.Routine.tryRead
            |> Seq.filter (fun routine -> routineVisible routine.Schema routine.Definer)
            |> Seq.map (fun routine ->
                let created = routine.Created |> Option.map VDateTime |> Option.defaultValue VNull

                routineSummary routine.Schema routine.Name "PROCEDURE" routine.Definer routine.Created routine.LastAltered routine.SecurityType routine.Comment,
                [| vs routine.Name; vs "def"; vs routine.Schema; vs routine.Name; vs "PROCEDURE"; vs ""; VNull; VNull
                   VNull; VNull; VNull; VNull; VNull; VNull; vs "SQL"
                   (if routineDefinitionVisible routine.Schema routine.Definer then vs routine.Definition else VNull)
                   VNull; vs "SQL"; vs "SQL"
                   vs "NO"; vs routine.SqlDataAccess; VNull; vs routine.SecurityType; created
                   (routine.LastAltered |> Option.map VDateTime |> Option.defaultValue created); vs routine.SqlMode
                   vs routine.Comment; vs routine.Definer; vs routine.CharacterSetClient; vs routine.CollationConnection
                   vs routine.DatabaseCollation |])
            |> List.ofSeq)
        |> Option.defaultValue []

    let functions =
        mysqlTable catalog "functions"
        |> Option.map (fun table ->
            table.RowsArray
            |> Seq.choose SystemCatalog.StoredFunction.tryRead
            |> Seq.filter (fun routine -> routineVisible routine.Schema routine.Definer)
            |> Seq.map (fun routine ->
                let created = routine.Created |> Option.map VDateTime |> Option.defaultValue VNull
                let columnType = Parser.parseColumnType routine.ReturnType |> Result.toOption
                let dataType = columnType |> Option.map dataTypeName |> Option.defaultValue routine.ReturnType
                let characterLength = columnType |> Option.bind charMaxLength
                let numeric = columnType |> Option.bind numericPrecisionScale
                let temporal = columnType |> Option.bind datetimePrecision
                let isCharacter = columnType |> Option.exists isStringy

                routineSummary routine.Schema routine.Name "FUNCTION" routine.Definer routine.Created routine.LastAltered routine.SecurityType routine.Comment,
                [| vs routine.Name; vs "def"; vs routine.Schema; vs routine.Name; vs "FUNCTION"; vs dataType
                   characterLength |> Option.map VInt |> Option.defaultValue VNull
                   columnType |> Option.bind (charOctetLength None) |> Option.map VInt |> Option.defaultValue VNull
                   numeric |> Option.map (fst >> VInt) |> Option.defaultValue VNull
                   numeric |> Option.map (snd >> VInt) |> Option.defaultValue VNull
                   temporal |> Option.map VInt |> Option.defaultValue VNull
                   if isCharacter then vs "utf8mb4" else VNull
                   if isCharacter then vs routine.CollationConnection else VNull
                   vs routine.ReturnType; vs "SQL"
                   (if routineDefinitionVisible routine.Schema routine.Definer then vs routine.Definition else VNull)
                   VNull; vs "SQL"; vs "SQL"
                   vs (if routine.Deterministic then "YES" else "NO"); vs routine.SqlDataAccess; VNull
                   vs routine.SecurityType; created; (routine.LastAltered |> Option.map VDateTime |> Option.defaultValue created)
                   vs routine.SqlMode; vs routine.Comment; vs routine.Definer
                   vs routine.CharacterSetClient; vs routine.CollationConnection; vs routine.DatabaseCollation |])
            |> List.ofSeq)
        |> Option.defaultValue []

    procedures @ functions

let private routinesRows catalog = routineEntries catalog |> List.map snd

let private parametersColumns =
    [ strCol "SPECIFIC_CATALOG"
      strCol "SPECIFIC_SCHEMA"
      strCol "SPECIFIC_NAME"
      intCol "ORDINAL_POSITION"
      strCol "PARAMETER_MODE"
      strCol "PARAMETER_NAME"
      strCol "DATA_TYPE"
      intCol "CHARACTER_MAXIMUM_LENGTH"
      intCol "CHARACTER_OCTET_LENGTH"
      intCol "NUMERIC_PRECISION"
      intCol "NUMERIC_SCALE"
      intCol "DATETIME_PRECISION"
      strCol "CHARACTER_SET_NAME"
      strCol "COLLATION_NAME"
      strCol "DTD_IDENTIFIER"
      strCol "ROUTINE_TYPE" ]

let private parameterCharacterMetadata fallbackCollation (parameter: StoredProgram.Parameter) =
    let binaryCharset =
        parameter.Charset
        |> Option.exists (fun charset -> charset.Equals("binary", StringComparison.OrdinalIgnoreCase))

    if isStringy parameter.ColumnType && not binaryCharset then
        let charset =
            parameter.Charset
            |> Option.orElseWith (fun () -> parameter.Collation |> Option.map Collation.charsetOfCollation)
            |> Option.defaultWith (fun () -> Collation.charsetOfCollation fallbackCollation)

        let collation =
            parameter.Collation
            |> Option.orElseWith (fun () ->
                parameter.Charset
                |> Option.map Collation.defaultNameForCharset)
            |> Option.defaultValue fallbackCollation

        Some charset, Some collation
    else
        None, None

let private parameterRow
    routineType
    schema
    name
    fallbackCollation
    ordinal
    mode
    parameterName
    (parameter: StoredProgram.Parameter)
    =
    let characterLength = charMaxLength parameter.ColumnType
    let charset, collation = parameterCharacterMetadata fallbackCollation parameter

    let octetLength = charOctetLength charset parameter.ColumnType

    let numeric = numericPrecisionScale parameter.ColumnType

    [| vs "def"
       vs schema
       vs name
       VInt(int64 ordinal)
       mode |> Option.map vs |> Option.defaultValue VNull
       parameterName |> Option.map vs |> Option.defaultValue VNull
       vs (dataTypeName parameter.ColumnType)
       characterLength |> Option.map VInt |> Option.defaultValue VNull
       octetLength |> Option.map VInt |> Option.defaultValue VNull
       numeric |> Option.map (fst >> VInt) |> Option.defaultValue VNull
       numeric |> Option.map (snd >> VInt) |> Option.defaultValue VNull
       datetimePrecision parameter.ColumnType |> Option.map VInt |> Option.defaultValue VNull
       charset |> Option.map vs |> Option.defaultValue VNull
       collation |> Option.map vs |> Option.defaultValue VNull
       vs (columnTypeText parameter.ColumnType)
       vs routineType |]

let private parameterMode =
    function
    | StoredProgram.In -> "IN"
    | StoredProgram.Out -> "OUT"
    | StoredProgram.InOut -> "INOUT"

type private ParameterRoutine =
    { RoutineType: string
      Schema: string
      Name: string
      Definer: string
      Parameters: string
      ReturnType: string option
      SqlMode: string
      CollationConnection: string }

let private parametersRows (catalog: Catalog) =
    let options sqlMode = SqlMode.parserOptionsFor sqlMode

    let procedures =
        mysqlTable catalog "routines"
        |> Option.map (fun table ->
            table.RowsArray
            |> Seq.choose SystemCatalog.Routine.tryRead
            |> Seq.map (fun routine ->
                { RoutineType = "PROCEDURE"
                  Schema = routine.Schema
                  Name = routine.Name
                  Definer = routine.Definer
                  Parameters = routine.Parameters
                  ReturnType = None
                  SqlMode = routine.SqlMode
                  CollationConnection = routine.CollationConnection })
            |> List.ofSeq)
        |> Option.defaultValue []

    let functions =
        mysqlTable catalog "functions"
        |> Option.map (fun table ->
            table.RowsArray
            |> Seq.choose SystemCatalog.StoredFunction.tryRead
            |> Seq.map (fun routine ->
                { RoutineType = "FUNCTION"
                  Schema = routine.Schema
                  Name = routine.Name
                  Definer = routine.Definer
                  Parameters = routine.Parameters
                  ReturnType = Some routine.ReturnType
                  SqlMode = routine.SqlMode
                  CollationConnection = routine.CollationConnection })
            |> List.ofSeq)
        |> Option.defaultValue []

    procedures @ functions
    |> List.filter (fun routine -> routineVisible routine.Schema routine.Definer)
    |> List.collect (fun routine ->
        let parsedParameters =
            StoredProgram.parseParameters (options routine.SqlMode) routine.Parameters

        let resultRows =
            match routine.ReturnType with
            | None -> Ok []
            | Some returnType ->
                Parser.parseRoutineParameterTypeWithOptions (options routine.SqlMode) returnType
                |> Result.map (fun (columnType, charset, collation) ->
                    let parameter: StoredProgram.Parameter =
                        { Name = ""
                          DisplayName = ""
                          ColumnType = columnType
                          Charset = charset
                          Collation = collation
                          Mode = StoredProgram.In }

                    [ parameterRow
                          routine.RoutineType
                          routine.Schema
                          routine.Name
                          routine.CollationConnection
                          0
                          None
                          None
                          parameter ])

        match resultRows, parsedParameters with
        | Ok result, Ok parameters ->
            result
            @ (parameters
               |> List.mapi (fun index parameter ->
                   parameterRow
                       routine.RoutineType
                       routine.Schema
                       routine.Name
                       routine.CollationConnection
                       (index + 1)
                       (Some(parameterMode parameter.Mode))
                       (Some parameter.DisplayName)
                       parameter))
        | _ -> [])

let private triggersColumns =
    [ strCol "TRIGGER_CATALOG"
      strCol "TRIGGER_SCHEMA"
      strCol "TRIGGER_NAME"
      strCol "EVENT_MANIPULATION"
      strCol "EVENT_OBJECT_CATALOG"
      strCol "EVENT_OBJECT_SCHEMA"
      strCol "EVENT_OBJECT_TABLE"
      intCol "ACTION_ORDER"
      strCol "ACTION_CONDITION"
      strCol "ACTION_STATEMENT"
      strCol "ACTION_ORIENTATION"
      strCol "ACTION_TIMING"
      strCol "ACTION_REFERENCE_OLD_TABLE"
      strCol "ACTION_REFERENCE_NEW_TABLE"
      strCol "ACTION_REFERENCE_OLD_ROW"
      strCol "ACTION_REFERENCE_NEW_ROW"
      col "CREATED" (TDateTime 2)
      strCol "SQL_MODE"
      strCol "DEFINER"
      strCol "CHARACTER_SET_CLIENT"
      strCol "COLLATION_CONNECTION"
      strCol "DATABASE_COLLATION" ]

let private triggerCatalogRows (catalog: Catalog) : SystemCatalog.Trigger.Entry list =
    mysqlTable catalog "triggers"
    |> Option.map (fun t ->
        t.RowsArray
        |> Seq.choose SystemCatalog.Trigger.tryRead
        |> List.ofSeq)
    |> Option.defaultValue []

let private triggerCreatedText (trigger: SystemCatalog.Trigger.Entry) =
    trigger.Created
    |> Option.bind (VDateTime >> Value.toTextFsp 2)
    |> Option.defaultValue ""

let private triggerCreatedValue trigger = triggerCreatedText trigger |> VString

/// `information_schema.TRIGGERS` rows off the trigger catalog — constant
/// cells (ORIENTATION ROW and OLD/NEW row refs) exactly as
/// write-probed on MySQL 8.4.11.
let private triggersRows (catalog: Catalog) : Value[] list =
    triggerCatalogRows catalog
    |> List.map (fun trigger ->
        let oldRow = if trigger.Event = "INSERT" then VNull else vs "OLD"
        let newRow = if trigger.Event = "DELETE" then VNull else vs "NEW"

        [| vs "def"; vs trigger.Schema; vs trigger.Name; vs trigger.Event; vs "def"; vs trigger.Schema; vs trigger.Table
           VInt trigger.Order; VNull; vs trigger.Body; vs "ROW"; vs trigger.Timing; VNull; VNull; oldRow; newRow
           triggerCreatedValue trigger; vs trigger.SqlMode; vs trigger.Definer; vs trigger.CharacterSetClient
           vs trigger.CollationConnection; vs trigger.DatabaseCollation |])

let private eventsColumns =
    [ strCol "EVENT_CATALOG"
      strCol "EVENT_SCHEMA"
      strCol "EVENT_NAME"
      strCol "DEFINER"
      strCol "TIME_ZONE"
      strCol "EVENT_BODY"
      strCol "EVENT_DEFINITION"
      strCol "EVENT_TYPE"
      col "EXECUTE_AT" (TDateTime 0)
      strCol "INTERVAL_VALUE"
      strCol "INTERVAL_FIELD"
      strCol "SQL_MODE"
      col "STARTS" (TDateTime 0)
      col "ENDS" (TDateTime 0)
      strCol "STATUS"
      strCol "ON_COMPLETION"
      col "CREATED" (TDateTime 0)
      col "LAST_ALTERED" (TDateTime 0)
      col "LAST_EXECUTED" (TDateTime 0)
      strCol "EVENT_COMMENT"
      intCol "ORIGINATOR"
      strCol "CHARACTER_SET_CLIENT"
      strCol "COLLATION_CONNECTION"
      strCol "DATABASE_COLLATION" ]

let private eventCatalogEntries (catalog: Catalog) : SystemCatalog.Event.Entry list =
    mysqlTable catalog "events"
    |> Option.map (fun table -> table.RowsArray |> Seq.choose SystemCatalog.Event.tryRead |> List.ofSeq)
    |> Option.defaultValue []

let private eventScheduleFields (event: SystemCatalog.Event.Entry) =
    match event.IntervalValue, event.IntervalField with
    | Some value, Some field -> "RECURRING", Some value, Some field
    | _ -> "ONE TIME", None, None

let private eventsRows (catalog: Catalog) =
    let dateValue = Option.map VDateTime >> Option.defaultValue VNull
    let textValue = Option.map VString >> Option.defaultValue VNull

    eventCatalogEntries catalog
    |> List.map (fun event ->
        let eventType, intervalValue, intervalField = eventScheduleFields event

        [| vs "def"; vs event.Schema; vs event.Name; vs event.Definer; vs event.TimeZone; vs "SQL"; vs event.Definition
           vs eventType; dateValue event.ExecuteAt; textValue intervalValue; textValue intervalField; vs event.SqlMode
           dateValue event.Starts; dateValue event.Ends; vs (Fsdb.Sql.Event.statusText event.Status); vs event.OnCompletion
           dateValue event.Created; dateValue event.LastAltered; dateValue event.LastExecuted; vs event.Comment
           VInt event.Originator; vs event.CharacterSetClient; vs event.CollationConnection; vs event.DatabaseCollation |])

let private partitionsColumns =
    [ strCol "TABLE_CATALOG"
      strCol "TABLE_SCHEMA"
      strCol "TABLE_NAME"
      strCol "PARTITION_NAME"
      strCol "SUBPARTITION_NAME"
      intCol "PARTITION_ORDINAL_POSITION"
      intCol "SUBPARTITION_ORDINAL_POSITION"
      strCol "PARTITION_METHOD"
      strCol "SUBPARTITION_METHOD"
      strCol "PARTITION_EXPRESSION"
      strCol "SUBPARTITION_EXPRESSION"
      strCol "PARTITION_DESCRIPTION"
      intCol "TABLE_ROWS"
      intCol "AVG_ROW_LENGTH"
      intCol "DATA_LENGTH"
      intCol "MAX_DATA_LENGTH"
      intCol "INDEX_LENGTH"
      intCol "DATA_FREE"
      col "CREATE_TIME" (TDateTime 0)
      col "UPDATE_TIME" (TDateTime 0)
      col "CHECK_TIME" (TDateTime 0)
      intCol "CHECKSUM"
      strCol "PARTITION_COMMENT"
      strCol "NODEGROUP"
      strCol "TABLESPACE_NAME" ]

let private partitionsRows (catalog: Catalog) : Value[] list =
    allTables catalog
    |> List.collect (fun (dbName, t) ->
        let row partitionName ordinal methodName expression comment nodeGroup rowCount =
            [| vs "def"
               vs dbName
               vs t.OriginalName
               partitionName
               VNull
               ordinal
               VNull
               methodName
               VNull
               expression
               VNull
               VNull
               vi rowCount
               vi 0
               vi 16384
               vi 0
               vi 0
               vi 0
               VDateTime(truncateToSecond t.CreateTime)
               VNull
               VNull
               VNull
               vs comment
               vs nodeGroup
               VNull |]

        match t.Partitioning with
        | None -> [ row VNull VNull VNull VNull "" "" t.RowsArray.Length ]
        | Some partitioning ->
            let counts = Array.zeroCreate<int> (int partitioning.Count)

            match partitioning.Expression with
            | Col name
            | QualifiedCol(_, name) ->
                match resolveColumn t.Columns name with
                | Ok index ->
                    for stored in t.RowsArray do
                        let partition = hashPartitionIndex partitioning stored.[index]
                        counts.[int partition] <- counts.[int partition] + 1
                | Error _ -> ()
            | _ -> ()

            [ for index, definition in List.indexed partitioning.OrderedDefinitions ->
                  row
                      (vs definition.Name)
                      (vi (int index + 1))
                      (vs (if partitioning.Linear then "LINEAR HASH" else "HASH"))
                      (vs (exprToSql partitioning.Expression))
                      definition.Comment
                      (definition.NodeGroup |> Option.map string |> Option.defaultValue "default")
                      counts.[int index] ])

// ---------------------------------------------------------------------------
// Privilege views — projected straight off the `mysql` system schema's rows
// (`user`/`db`/`tables_priv`, see `Storage`'s bootstrap and `Auth`), the
// same source SHOW GRANTS renders and the executor enforces, so the three
// can't disagree. COLUMN_PRIVILEGES stays genuinely empty: fsdb has no
// column-level grants.
// ---------------------------------------------------------------------------

let private colIdx (t: Table) (name: string) : int option =
    resolveColumn t.Columns name |> Result.toOption

let private rowText (row: Value[]) (i: int) : string =
    match row.[i] with
    | VString s -> s
    | _ -> ""

let private userPrivilegesColumns =
    [ strCol "GRANTEE"; strCol "TABLE_CATALOG"; strCol "PRIVILEGE_TYPE"; strCol "IS_GRANTABLE" ]

/// Each account's global privileges off `mysql.user` (an account with none
/// gets the single `USAGE` row, same as MySQL).
let private userPrivilegesRows (catalog: Catalog) : Value[] list =
    match mysqlTable catalog "user" with
    | None -> []
    | Some t ->
        match colIdx t "User", colIdx t "Host", colIdx t "Grant_priv" with
        | Some userIdx, Some hostIdx, Some grantIdx ->
            let ownOnly = restrictedTo "SELECT"

            t.Rows
            |> List.filter (fun row ->
                match ownOnly with
                | Some account -> Fsdb.Auth.sameAccount (Fsdb.Auth.account (rowText row userIdx) (rowText row hostIdx)) account
                | None -> true)
            |> List.collect (fun row ->
                let user = rowText row userIdx
                let host = rowText row hostIdx
                let grantee = sprintf "'%s'@'%s'" user host
                let grantable = if rowText row grantIdx = "Y" then "YES" else "NO"

                let granted =
                    Fsdb.Auth.staticPrivileges
                    |> List.filter (fun d ->
                        colIdx t d.UserCol |> Option.map (fun i -> rowText row i = "Y") |> Option.defaultValue false)

                let staticRows =
                    let privNames = if granted.IsEmpty then [ "USAGE" ] else granted |> List.map (fun d -> d.Sql)
                    privNames |> List.map (fun p -> [| vs grantee; vs "def"; vs p; vs grantable |])

                let dynamicRows =
                    match mysqlTable catalog "global_grants" with
                    | None -> []
                    | Some grants ->
                        match colIdx grants "USER", colIdx grants "HOST", colIdx grants "PRIV", colIdx grants "WITH_GRANT_OPTION" with
                        | Some dynamicUser, Some dynamicHost, Some privilege, Some option ->
                            grants.Rows
                            |> List.filter (fun grant ->
                                Fsdb.Auth.sameAccount
                                    (Fsdb.Auth.account (rowText grant dynamicUser) (rowText grant dynamicHost))
                                    (Fsdb.Auth.account user host))
                            |> List.choose (fun grant ->
                                let name = rowText grant privilege

                                if Privileges.contains name then
                                    Some
                                        [| vs grantee
                                           vs "def"
                                           vs (name.ToUpperInvariant())
                                           vs (if rowText grant option = "Y" then "YES" else "NO") |]
                                else
                                    None)
                            |> List.sortBy (fun row -> rowText row 2)
                        | _ -> []

                staticRows @ dynamicRows)
        | _ -> []

let private userAttributesRows (catalog: Catalog) =
    match mysqlTable catalog "user" with
    | None -> []
    | Some table ->
        match colIdx table "User", colIdx table "Host", colIdx table "User_attributes" with
        | Some user, Some host, Some attributes ->
            let ownOnly = restrictedTo "SELECT"

            table.Rows
            |> List.filter (fun row ->
                match ownOnly with
                | Some viewer ->
                    Fsdb.Auth.sameAccount
                        (Fsdb.Auth.account (rowText row user) (rowText row host))
                        viewer
                | None -> true)
            |> List.map (fun row ->
                let attribute =
                    match Fsdb.Auth.accountAttributeText table.Columns row with
                    | Some json -> vs json
                    | None -> row.[attributes]

                [| row.[user]; row.[host]; attribute |])
        | _ -> []

/// Per-database grants off `mysql.db`.
let private schemaPrivilegesRows (catalog: Catalog) : Value[] list =
    match mysqlTable catalog "db" with
    | None -> []
    | Some t ->
        match colIdx t "User", colIdx t "Host", colIdx t "Db", colIdx t "Grant_priv" with
        | Some u, Some h, Some d, Some g ->
            let ownOnly = restrictedTo "SELECT"

            t.Rows
            |> List.filter (fun row ->
                match ownOnly with
                | Some account -> Fsdb.Auth.sameAccount (Fsdb.Auth.account (rowText row u) (rowText row h)) account
                | None -> true)
            |> List.collect (fun row ->
                let grantee = sprintf "'%s'@'%s'" (rowText row u) (rowText row h)
                let grantable = if rowText row g = "Y" then "YES" else "NO"

                Fsdb.Auth.staticPrivileges
                |> List.filter (fun p ->
                    p.DbCol.IsSome
                    && (colIdx t p.DbCol.Value |> Option.map (fun i -> rowText row i = "Y") |> Option.defaultValue false))
                |> List.map (fun p -> [| vs grantee; vs "def"; vs (rowText row d); vs p.Sql; vs grantable |]))
        | _ -> []

/// Per-table grants off `mysql.tables_priv`'s `Table_priv` SET strings.
let private tablePrivilegesRows (catalog: Catalog) : Value[] list =
    match mysqlTable catalog "tables_priv" with
    | None -> []
    | Some t ->
        match colIdx t "User", colIdx t "Host", colIdx t "Db", colIdx t "Table_name", colIdx t "Table_priv" with
        | Some u, Some h, Some d, Some tn, Some tp ->
            let ownOnly = restrictedTo "SELECT"

            t.Rows
            |> List.filter (fun row ->
                match ownOnly with
                | Some account -> Fsdb.Auth.sameAccount (Fsdb.Auth.account (rowText row u) (rowText row h)) account
                | None -> true)
            |> List.collect (fun row ->
                let members = Fsdb.Auth.setMembers (rowText row tp)
                let hasMember s = members |> List.exists (fun m -> String.Equals(m, s, StringComparison.OrdinalIgnoreCase))
                let grantee = sprintf "'%s'@'%s'" (rowText row u) (rowText row h)
                let grantable = if hasMember "Grant" then "YES" else "NO"

                Fsdb.Auth.staticPrivileges
                |> List.filter (fun p -> p.TablePriv |> Option.map hasMember |> Option.defaultValue false)
                |> List.map (fun p ->
                    [| vs grantee; vs "def"; vs (rowText row d); vs (rowText row tn); vs p.Sql; vs grantable |]))
        | _ -> []

let private columnPrivilegesRows (catalog: Catalog) : Value[] list =
    match mysqlTable catalog "columns_priv", mysqlTable catalog "tables_priv" with
    | Some columnsTable, Some tablesTable ->
        match
            colIdx columnsTable "User",
            colIdx columnsTable "Host",
            colIdx columnsTable "Db",
            colIdx columnsTable "Table_name",
            colIdx columnsTable "Column_name",
            colIdx columnsTable "Column_priv",
            colIdx tablesTable "User",
            colIdx tablesTable "Host",
            colIdx tablesTable "Db",
            colIdx tablesTable "Table_name",
            colIdx tablesTable "Table_priv"
        with
        | Some userIndex,
          Some hostIndex,
          Some databaseIndex,
          Some tableIndex,
          Some columnIndex,
          Some privilegesIndex,
          Some tableUserIndex,
          Some tableHostIndex,
          Some tableDatabaseIndex,
          Some tableNameIndex,
          Some tablePrivilegesIndex ->
            let ownOnly = restrictedTo "SELECT"

            let grantableTables =
                tablesTable.Rows
                |> List.choose (fun row ->
                    if
                        Fsdb.Auth.setMembers (rowText row tablePrivilegesIndex)
                        |> List.exists (eqI "Grant")
                    then
                        Some(
                            rowText row tableUserIndex,
                            rowText row tableHostIndex,
                            rowText row tableDatabaseIndex,
                            rowText row tableNameIndex
                        )
                    else
                        None)

            let isGrantable user host database table =
                grantableTables
                |> List.exists (fun (candidateUser, candidateHost, candidateDatabase, candidateTable) ->
                    eqI candidateUser user
                    && eqI candidateHost host
                    && eqI candidateDatabase database
                    && eqI candidateTable table)

            let privilegeOrder = [ "Insert"; "References"; "Select"; "Update" ]

            columnsTable.Rows
            |> List.filter (fun row ->
                match ownOnly with
                | Some account ->
                    Fsdb.Auth.sameAccount
                        (Fsdb.Auth.account (rowText row userIndex) (rowText row hostIndex))
                        account
                | None -> true)
            |> List.collect (fun row ->
                let user = rowText row userIndex
                let host = rowText row hostIndex
                let database = rowText row databaseIndex
                let table = rowText row tableIndex
                let column = rowText row columnIndex
                let privileges = Fsdb.Auth.setMembers (rowText row privilegesIndex)
                let grantable = if isGrantable user host database table then "YES" else "NO"
                let grantee = sprintf "'%s'@'%s'" user host

                privilegeOrder
                |> List.filter (fun privilege -> privileges |> List.exists (eqI privilege))
                |> List.map (fun privilege ->
                    [| vs grantee
                       vs "def"
                       vs database
                       vs table
                       vs column
                       vs (privilege.ToUpperInvariant())
                       vs grantable |]))
        | _ -> []
    | _ -> []

let private schemaPrivilegesColumns =
    [ strCol "GRANTEE"; strCol "TABLE_CATALOG"; strCol "TABLE_SCHEMA"; strCol "PRIVILEGE_TYPE"; strCol "IS_GRANTABLE" ]

let private tablePrivilegesColumns =
    [ strCol "GRANTEE"
      strCol "TABLE_CATALOG"
      strCol "TABLE_SCHEMA"
      strCol "TABLE_NAME"
      strCol "PRIVILEGE_TYPE"
      strCol "IS_GRANTABLE" ]

let private columnPrivilegesColumns =
    [ strCol "GRANTEE"
      strCol "TABLE_CATALOG"
      strCol "TABLE_SCHEMA"
      strCol "TABLE_NAME"
      strCol "COLUMN_NAME"
      strCol "PRIVILEGE_TYPE"
      strCol "IS_GRANTABLE" ]

let private enabledRolesColumns =
    [ strCol "ROLE_NAME"
      strCol "ROLE_HOST"
      strCol "IS_DEFAULT"
      strCol "IS_MANDATORY" ]

let private applicableRolesColumns =
    [ strCol "USER"
      strCol "HOST"
      strCol "GRANTEE"
      strCol "GRANTEE_HOST"
      strCol "ROLE_NAME"
      strCol "ROLE_HOST"
      strCol "IS_GRANTABLE"
      strCol "IS_DEFAULT"
      strCol "IS_MANDATORY" ]

let private administrableRoleAuthorizationsColumns =
    [ col "USER" (TVarchar 97)
      col "HOST" (TVarchar 256)
      col "GRANTEE" (TVarchar 97)
      col "GRANTEE_HOST" (TVarchar 256)
      col "ROLE_NAME" (TVarchar 255)
      col "ROLE_HOST" (TVarchar 256)
      requiredCol "IS_GRANTABLE" (TVarchar 3)
      col "IS_DEFAULT" (TVarchar 3)
      requiredCol "IS_MANDATORY" (TVarchar 3) ]

let private roleTableGrantsColumns =
    let privileges =
        [ "Select"
          "Insert"
          "Update"
          "Delete"
          "Create"
          "Drop"
          "Grant"
          "References"
          "Index"
          "Alter"
          "Create View"
          "Show view"
          "Trigger" ]

    [ col "GRANTOR" (TVarchar 97)
      col "GRANTOR_HOST" (TVarchar 256)
      requiredCol "GRANTEE" (TChar 32)
      requiredCol "GRANTEE_HOST" (TChar 255)
      requiredCol "TABLE_CATALOG" (TVarchar 3)
      requiredCol "TABLE_SCHEMA" (TChar 64)
      requiredCol "TABLE_NAME" (TChar 64)
      requiredCol "PRIVILEGE_TYPE" (TSet privileges)
      requiredCol "IS_GRANTABLE" (TVarchar 3) ]

let private roleColumnGrantsColumns =
    [ col "GRANTOR" (TVarchar 97)
      col "GRANTOR_HOST" (TVarchar 256)
      requiredCol "GRANTEE" (TChar 32)
      requiredCol "GRANTEE_HOST" (TChar 255)
      requiredCol "TABLE_CATALOG" (TVarchar 3)
      requiredCol "TABLE_SCHEMA" (TChar 64)
      requiredCol "TABLE_NAME" (TChar 64)
      requiredCol "COLUMN_NAME" (TChar 64)
      requiredCol "PRIVILEGE_TYPE" (TSet [ "Select"; "Insert"; "Update"; "References" ])
      requiredCol "IS_GRANTABLE" (TVarchar 3) ]

let private roleRoutineGrantsColumns =
    [ col "GRANTOR" (TVarchar 97)
      col "GRANTOR_HOST" (TVarchar 256)
      requiredCol "GRANTEE" (TChar 32)
      requiredCol "GRANTEE_HOST" (TChar 255)
      requiredCol "SPECIFIC_CATALOG" (TVarchar 3)
      requiredCol "SPECIFIC_SCHEMA" (TChar 64)
      requiredCol "SPECIFIC_NAME" (TChar 64)
      requiredCol "ROUTINE_CATALOG" (TVarchar 3)
      requiredCol "ROUTINE_SCHEMA" (TChar 64)
      requiredCol "ROUTINE_NAME" (TChar 64)
      requiredCol "PRIVILEGE_TYPE" (TSet [ "Execute"; "Alter Routine"; "Grant" ])
      requiredCol "IS_GRANTABLE" (TVarchar 3) ]

let private isDefaultRole store account role =
    Fsdb.Auth.defaultRolesForAccount store account
    |> List.exists (Fsdb.Auth.sameAccount role)

let private enabledRolesRows () =
    match currentViewer.Value with
    | None -> []
    | Some viewer ->
        viewer.ActiveRoles
        |> List.distinctBy (fun role -> role.Name, role.Host.ToLowerInvariant())
        |> List.sortBy (fun role -> role.Name, role.Host.ToLowerInvariant())
        |> List.map (fun role ->
            [| vs role.Name
               vs role.Host
               vs (if isDefaultRole viewer.Store viewer.Account role then "YES" else "NO")
               vs (if Fsdb.Auth.isMandatoryRole viewer.Store role then "YES" else "NO") |])

let private applicableRolesRows () =
    match currentViewer.Value with
    | None -> []
    | Some viewer ->
        let direct = Fsdb.Auth.directRoleGrantsForAccount viewer.Store viewer.Account

        let mandatory =
            Fsdb.Auth.mandatoryRoles viewer.Store
            |> List.filter (fun role -> Fsdb.Auth.tryUserRowForAccount viewer.Store role |> Option.isSome)
            |> List.filter (fun role -> direct |> List.exists (fun grant -> Fsdb.Auth.sameAccount grant.Role role) |> not)
            |> List.map (fun role ->
                { Role = role
                  Grantee = viewer.Account
                  AdminOption = false }
                : Fsdb.Auth.RoleGrant)

        let roots = direct @ mandatory

        let rec collect visited pending grants =
            match pending with
            | [] -> grants
            | grantee :: rest when visited |> List.exists (Fsdb.Auth.sameAccount grantee) ->
                collect visited rest grants
            | grantee :: rest ->
                let direct = Fsdb.Auth.directRoleGrantsForAccount viewer.Store grantee

                collect
                    (grantee :: visited)
                    (rest @ (direct |> List.map _.Role))
                    (grants @ direct)

        collect [] (roots |> List.map _.Role) roots
        |> List.map (fun grant ->
            [| vs viewer.Account.Name
               vs viewer.Account.Host
               vs grant.Grantee.Name
               vs grant.Grantee.Host
               vs grant.Role.Name
               vs grant.Role.Host
               vs (if grant.AdminOption then "YES" else "NO")
               vs (if isDefaultRole viewer.Store viewer.Account grant.Role then "YES" else "NO")
               vs
                   (if
                        Fsdb.Auth.sameAccount grant.Grantee viewer.Account
                        && Fsdb.Auth.isMandatoryRole viewer.Store grant.Role
                    then
                        "YES"
                    else
                        "NO") |])

let private administrableRoleAuthorizationsRows () =
    applicableRolesRows ()
    |> List.filter (fun row -> eqI (rowText row 6) "YES")

let private grantorValues value =
    match Fsdb.Auth.tryParseAccount value with
    | Some grantor -> vs grantor.Name, vs grantor.Host
    | None -> VNull, VNull

let private activeRoleClosure () =
    currentViewer.Value
    |> Option.map (fun viewer -> Fsdb.Auth.roleClosure viewer.Store viewer.ActiveRoles)
    |> Option.defaultValue []

let private belongsToActiveRole roles user host =
    let account = Fsdb.Auth.account user host
    roles |> List.exists (Fsdb.Auth.sameAccount account)

let private roleTableGrantsRows (catalog: Catalog) =
    match mysqlTable catalog "tables_priv" with
    | None -> []
    | Some table ->
        match
            colIdx table "User",
            colIdx table "Host",
            colIdx table "Db",
            colIdx table "Table_name",
            colIdx table "Grantor",
            colIdx table "Table_priv"
        with
        | Some user, Some host, Some database, Some tableName, Some grantor, Some privileges ->
            let roles = activeRoleClosure ()

            table.Rows
            |> List.choose (fun row ->
                let userName = rowText row user
                let hostName = rowText row host
                let privilegeSet = rowText row privileges

                if belongsToActiveRole roles userName hostName && not (String.IsNullOrEmpty privilegeSet) then
                    let grantorName, grantorHost = grantorValues (rowText row grantor)
                    let grantable = Fsdb.Auth.setMembers privilegeSet |> List.exists (eqI "Grant")

                    Some
                        [| grantorName
                           grantorHost
                           vs userName
                           vs hostName
                           vs "def"
                           vs (rowText row database)
                           vs (rowText row tableName)
                           vs privilegeSet
                           vs (if grantable then "YES" else "NO") |]
                else
                    None)
        | _ -> []

let private roleColumnGrantsRows (catalog: Catalog) =
    match mysqlTable catalog "columns_priv", mysqlTable catalog "tables_priv" with
    | Some columnsTable, Some tablesTable ->
        match
            colIdx columnsTable "User",
            colIdx columnsTable "Host",
            colIdx columnsTable "Db",
            colIdx columnsTable "Table_name",
            colIdx columnsTable "Column_name",
            colIdx columnsTable "Column_priv",
            colIdx tablesTable "User",
            colIdx tablesTable "Host",
            colIdx tablesTable "Db",
            colIdx tablesTable "Table_name",
            colIdx tablesTable "Grantor",
            colIdx tablesTable "Table_priv"
        with
        | Some user,
          Some host,
          Some database,
          Some tableName,
          Some columnName,
          Some privileges,
          Some tableUser,
          Some tableHost,
          Some tableDatabase,
          Some grantTable,
          Some grantor,
          Some tablePrivileges ->
            let roles = activeRoleClosure ()

            let grantRow userName hostName databaseName tableNameValue =
                tablesTable.Rows
                |> List.tryFind (fun row ->
                    eqI (rowText row tableUser) userName
                    && eqI (rowText row tableHost) hostName
                    && eqI (rowText row tableDatabase) databaseName
                    && eqI (rowText row grantTable) tableNameValue)

            columnsTable.Rows
            |> List.choose (fun row ->
                let userName = rowText row user
                let hostName = rowText row host
                let databaseName = rowText row database
                let tableNameValue = rowText row tableName
                let privilegeSet = rowText row privileges

                if belongsToActiveRole roles userName hostName && not (String.IsNullOrEmpty privilegeSet) then
                    let tableGrant = grantRow userName hostName databaseName tableNameValue

                    let grantorName, grantorHost =
                        tableGrant
                        |> Option.map (fun grant -> grantorValues (rowText grant grantor))
                        |> Option.defaultValue (VNull, VNull)

                    let grantable =
                        tableGrant
                        |> Option.exists (fun grant ->
                            Fsdb.Auth.setMembers (rowText grant tablePrivileges)
                            |> List.exists (eqI "Grant"))

                    Some
                        [| grantorName
                           grantorHost
                           vs userName
                           vs hostName
                           vs "def"
                           vs databaseName
                           vs tableNameValue
                           vs (rowText row columnName)
                           vs privilegeSet
                           vs (if grantable then "YES" else "NO") |]
                else
                    None)
        | _ -> []
    | _ -> []

/// The one storage engine fsdb reports for every table — `SHOW ENGINES`'
/// twin lives in `showEngines` below off this same row.
let private enginesColumns =
    [ strCol "ENGINE"; strCol "SUPPORT"; strCol "COMMENT"; strCol "TRANSACTIONS"; strCol "XA"; strCol "SAVEPOINTS" ]

let private enginesRows: Value[] list =
    [ [| vs "InnoDB"
         vs "DEFAULT"
         vs "Supports transactions, row-level locking, and foreign keys"
         vs "YES"
         vs "YES"
         vs "YES" |] ]

let private columnStatisticsColumns =
    [ requiredCol "SCHEMA_NAME" (TVarchar 64)
      requiredCol "TABLE_NAME" (TVarchar 64)
      requiredCol "COLUMN_NAME" (TVarchar 64)
      requiredCol "HISTOGRAM" TJson ]

let private optimizerTraceColumns =
    [ requiredCol "QUERY" (TVarchar 65535)
      requiredCol "TRACE" (TVarchar 65535)
      requiredCol "MISSING_BYTES_BEYOND_MAX_MEM_SIZE" (TInt false)
      requiredCol "INSUFFICIENT_PRIVILEGES" TBool ]

let private profilingColumns =
    [ requiredCol "QUERY_ID" (TInt false)
      requiredCol "SEQ" (TInt false)
      requiredCol "STATE" (TVarchar 30)
      requiredCol "DURATION" (TDecimal(905, 0, false))
      col "CPU_USER" (TDecimal(905, 0, false))
      col "CPU_SYSTEM" (TDecimal(905, 0, false))
      intCol "CONTEXT_VOLUNTARY"
      intCol "CONTEXT_INVOLUNTARY"
      intCol "BLOCK_OPS_IN"
      intCol "BLOCK_OPS_OUT"
      intCol "MESSAGES_SENT"
      intCol "MESSAGES_RECEIVED"
      intCol "PAGE_FAULTS_MAJOR"
      intCol "PAGE_FAULTS_MINOR"
      intCol "SWAPS"
      col "SOURCE_FUNCTION" (TVarchar 30)
      col "SOURCE_FILE" (TVarchar 20)
      intCol "SOURCE_LINE" ]

let private resourceGroupsColumns =
    [ requiredCol "RESOURCE_GROUP_NAME" (TVarchar 64)
      requiredCol "RESOURCE_GROUP_TYPE" (TEnum [ "SYSTEM"; "USER" ])
      requiredCol "RESOURCE_GROUP_ENABLED" TBool
      col "VCPU_IDS" TBlob
      requiredCol "THREAD_PRIORITY" (TInt false) ]

let private tablespacesExtensionsColumns =
    [ requiredCol "TABLESPACE_NAME" (TVarchar 268); col "ENGINE_ATTRIBUTE" TJson ]

let private filesColumns =
    [ col "FILE_ID" (TBigInt false)
      col "FILE_NAME" TText
      col "FILE_TYPE" (TVarchar 256)
      requiredCol "TABLESPACE_NAME" (TVarchar 268)
      requiredCol "TABLE_CATALOG" (TVarchar 0)
      col "TABLE_SCHEMA" (TVarBinary 0)
      col "TABLE_NAME" (TVarBinary 0)
      col "LOGFILE_GROUP_NAME" (TVarchar 256)
      col "LOGFILE_GROUP_NUMBER" (TBigInt false)
      requiredCol "ENGINE" (TVarchar 64)
      col "FULLTEXT_KEYS" (TVarBinary 0)
      col "DELETED_ROWS" (TVarBinary 0)
      col "UPDATE_COUNT" (TVarBinary 0)
      col "FREE_EXTENTS" (TBigInt false)
      col "TOTAL_EXTENTS" (TBigInt false)
      col "EXTENT_SIZE" (TBigInt false)
      col "INITIAL_SIZE" (TBigInt false)
      col "MAXIMUM_SIZE" (TBigInt false)
      col "AUTOEXTEND_SIZE" (TBigInt false)
      col "CREATION_TIME" (TVarBinary 0)
      col "LAST_UPDATE_TIME" (TVarBinary 0)
      col "LAST_ACCESS_TIME" (TVarBinary 0)
      col "RECOVER_TIME" (TVarBinary 0)
      col "TRANSACTION_COUNTER" (TVarBinary 0)
      col "VERSION" (TBigInt false)
      col "ROW_FORMAT" (TVarchar 256)
      col "TABLE_ROWS" (TVarBinary 0)
      col "AVG_ROW_LENGTH" (TVarBinary 0)
      col "DATA_LENGTH" (TVarBinary 0)
      col "MAX_DATA_LENGTH" (TVarBinary 0)
      col "INDEX_LENGTH" (TVarBinary 0)
      col "DATA_FREE" (TBigInt false)
      col "CREATE_TIME" (TVarBinary 0)
      col "UPDATE_TIME" (TVarBinary 0)
      col "CHECK_TIME" (TVarBinary 0)
      col "CHECKSUM" (TVarBinary 0)
      col "STATUS" (TVarchar 256)
      col "EXTRA" (TVarchar 256) ]

let private keywordsColumns =
    [ col "WORD" (TVarchar 128)
      col "RESERVED" (TInt false) ]

let private keywordsRows =
    InformationSchemaKeywords.rows
    |> List.map (fun (word, reserved) -> [| vs word; vi (if reserved then 1 else 0) |])

let private pluginsColumns =
    [ requiredCol "PLUGIN_NAME" (TVarchar 64)
      requiredCol "PLUGIN_VERSION" (TVarchar 20)
      requiredCol "PLUGIN_STATUS" (TVarchar 10)
      requiredCol "PLUGIN_TYPE" (TVarchar 80)
      requiredCol "PLUGIN_TYPE_VERSION" (TVarchar 20)
      col "PLUGIN_LIBRARY" (TVarchar 64)
      col "PLUGIN_LIBRARY_VERSION" (TVarchar 20)
      col "PLUGIN_AUTHOR" (TVarchar 64)
      col "PLUGIN_DESCRIPTION" (TVarchar 65535)
      col "PLUGIN_LICENSE" (TVarchar 80)
      requiredCol "LOAD_OPTION" (TVarchar 64) ]

type private PluginDescriptor =
    { Name: string
      Version: string
      Status: string
      PluginType: string
      TypeVersion: string
      Library: string option
      LibraryVersion: string option
      Author: string
      Description: string
      License: string
      LoadOption: string }

let private plugins =
    [ { Name = "caching_sha2_password"
        Version = "1.0"
        Status = "ACTIVE"
        PluginType = "AUTHENTICATION"
        TypeVersion = "2.1"
        Library = None
        LibraryVersion = None
        Author = "fsdb"
        Description = "Caching SHA-2 authentication"
        License = "GPL"
        LoadOption = "ON" }
      { Name = "mysql_native_password"
        Version = "1.1"
        Status = "ACTIVE"
        PluginType = "AUTHENTICATION"
        TypeVersion = "2.1"
        Library = None
        LibraryVersion = None
        Author = "fsdb"
        Description = "Native MySQL authentication"
        License = "GPL"
        LoadOption = "ON" }
      { Name = "sha256_password"
        Version = "1.1"
        Status = "ACTIVE"
        PluginType = "AUTHENTICATION"
        TypeVersion = "2.1"
        Library = None
        LibraryVersion = None
        Author = "fsdb"
        Description = "SHA-256 authentication"
        License = "GPL"
        LoadOption = "ON" } ]

let private pluginsRows =
    let textValue = Option.map VString >> Option.defaultValue VNull

    plugins
    |> List.map (fun plugin ->
        [| vs plugin.Name
           vs plugin.Version
           vs plugin.Status
           vs plugin.PluginType
           vs plugin.TypeVersion
           textValue plugin.Library
           textValue plugin.LibraryVersion
           vs plugin.Author
           vs plugin.Description
           vs plugin.License
           vs plugin.LoadOption |])

let private innodbFtDefaultStopwordColumns =
    [ { requiredCol "value" (TVarchar 18) with
          Charset = Some "utf8mb3"
          Collation = Some "utf8mb3_general_ci" } ]

let private innodbFtDefaultStopwordRows =
    Fsdb.FullText.defaultStopwords |> List.map (fun value -> [| vs value |])

let private innodbInternalTextColumn name length nullable =
    { col name (TVarchar length) with
        Nullable = nullable
        Charset = Some "utf8mb3"
        Collation = Some "utf8mb3_tolower_ci" }

let private innodbForeignColumns =
    [ innodbInternalTextColumn "ID" 129 true
      innodbInternalTextColumn "FOR_NAME" 129 true
      innodbInternalTextColumn "REF_NAME" 129 true
      { requiredCol "N_COLS" (TBigInt false) with Default = Some(DConst(VInt 0L)) }
      { requiredCol "TYPE" (TBigInt true) with Default = Some(DConst(VUInt 0UL)) } ]

let private innodbForeignColsColumns =
    [ innodbInternalTextColumn "ID" 129 true
      innodbInternalTextColumn "FOR_COL_NAME" 64 false
      innodbInternalTextColumn "REF_COL_NAME" 64 false
      requiredCol "POS" (TInt true) ]

let private foreignActionBits deleteAction updateAction =
    let actionBit cascade setNull noAction =
        function
        | Some action when eqI action "CASCADE" -> cascade
        | Some action when eqI action "SET NULL" -> setNull
        | Some action when eqI action "RESTRICT" -> 0UL
        | _ -> noAction

    actionBit 1UL 2UL 16UL deleteAction ||| actionBit 4UL 8UL 32UL updateAction

let private innodbForeignEntries catalog =
    allTables catalog
    |> List.collect (fun (database, table) ->
        table.ForeignKeys
        |> List.map (fun foreignKey ->
            let referencedDatabase = foreignKey.RefDatabase |> Option.defaultValue database
            let id = sprintf "%s/%s" database foreignKey.Name
            let foreignTable = sprintf "%s/%s" database (normalizeTableName table.OriginalName)
            let referencedTable = sprintf "%s/%s" referencedDatabase (normalizeTableName foreignKey.RefTable)
            id, foreignTable, referencedTable, foreignKey))

let private innodbForeignRows catalog =
    innodbForeignEntries catalog
    |> List.map (fun (id, foreignTable, referencedTable, foreignKey) ->
        [| vs id
           vs foreignTable
           vs referencedTable
           vi foreignKey.Columns.Length
           VUInt(foreignActionBits foreignKey.OnDelete foreignKey.OnUpdate) |])

let private innodbForeignColsRows catalog =
    innodbForeignEntries catalog
    |> List.collect (fun (constraintId, _, _, foreignKey) ->
        foreignKey.Columns
        |> List.mapi (fun index foreignColumn ->
            foreignKey.RefColumns
            |> List.tryItem index
            |> Option.map (fun referencedColumn ->
                [| vs constraintId; vs foreignColumn; vs referencedColumn; VUInt(uint64 (index + 1)) |]))
        |> List.choose id)

let private userAttributesColumns =
    [ requiredCol "USER" (TChar 32)
      requiredCol "HOST" (TChar 255)
      col "ATTRIBUTE" TLongText ]

let private columnsExtensionsColumns =
    [ requiredCol "TABLE_CATALOG" (TVarchar 64)
      requiredCol "TABLE_SCHEMA" (TVarchar 64)
      requiredCol "TABLE_NAME" (TVarchar 64)
      col "COLUMN_NAME" (TVarchar 64)
      col "ENGINE_ATTRIBUTE" TJson
      col "SECONDARY_ENGINE_ATTRIBUTE" TJson ]

let private schemataExtensionsColumns =
    [ col "CATALOG_NAME" (TVarchar 64)
      col "SCHEMA_NAME" (TVarchar 64)
      col "OPTIONS" (TVarchar 256) ]

let private tablesExtensionsColumns =
    [ requiredCol "TABLE_CATALOG" (TVarchar 64)
      requiredCol "TABLE_SCHEMA" (TVarchar 64)
      requiredCol "TABLE_NAME" (TVarchar 64)
      col "ENGINE_ATTRIBUTE" TJson
      col "SECONDARY_ENGINE_ATTRIBUTE" TJson ]

let private tableConstraintsExtensionsColumns =
    [ requiredCol "CONSTRAINT_CATALOG" (TVarchar 64)
      requiredCol "CONSTRAINT_SCHEMA" (TVarchar 64)
      requiredCol "CONSTRAINT_NAME" (TVarchar 64)
      requiredCol "TABLE_NAME" (TVarchar 64)
      col "ENGINE_ATTRIBUTE" TJson
      col "SECONDARY_ENGINE_ATTRIBUTE" TJson ]

let private stGeometryColumnsColumns =
    [ col "TABLE_CATALOG" (TVarchar 64)
      col "TABLE_SCHEMA" (TVarchar 64)
      col "TABLE_NAME" (TVarchar 64)
      col "COLUMN_NAME" (TVarchar 64)
      col "SRS_NAME" (TVarchar 80)
      col "SRS_ID" (TInt true)
      col "GEOMETRY_TYPE_NAME" TLongText ]

let private stSpatialReferenceSystemsColumns =
    [ requiredCol "SRS_NAME" (TVarchar 80)
      requiredCol "SRS_ID" (TInt true)
      col "ORGANIZATION" (TVarchar 256)
      col "ORGANIZATION_COORDSYS_ID" (TInt true)
      requiredCol "DEFINITION" (TVarchar 4096)
      col "DESCRIPTION" (TVarchar 2048) ]

let private stSpatialReferenceSystemsRows =
    SpatialReferenceSystems.all
    |> List.map (fun referenceSystem ->
        [| vs referenceSystem.Name
           VUInt(uint64 referenceSystem.Srid)
           referenceSystem.Organization |> Option.map vs |> Option.defaultValue VNull
           referenceSystem.OrganizationCoordinateSystemId
           |> Option.map (int64 >> VInt)
           |> Option.defaultValue VNull
           vs referenceSystem.Definition
           referenceSystem.Description |> Option.map vs |> Option.defaultValue VNull |])

let private stUnitsOfMeasureColumns =
    [ col "UNIT_NAME" (TVarchar 255)
      col "UNIT_TYPE" (TVarchar 7)
      col "CONVERSION_FACTOR" (TDouble false)
      col "DESCRIPTION" (TVarchar 255) ]

let private stUnitsOfMeasureRows =
    SpatialReferenceSystems.linearUnits
    |> List.map (fun (name, factor) -> [| vs name; vs "LINEAR"; VDouble factor; vs "" |])

/// Every virtual table this module serves, name -> columns — `scan`'s
/// dispatch source and the self-listing the `TABLES`/`COLUMNS` views and
/// `SHOW TABLES FROM information_schema` append, so listing and resolution
/// can't drift.
let private virtualTableDefs : (string * ColumnDef list) list =
    [ "ADMINISTRABLE_ROLE_AUTHORIZATIONS", administrableRoleAuthorizationsColumns
      "APPLICABLE_ROLES", applicableRolesColumns
      "CHARACTER_SETS", characterSetsColumns
      "CHECK_CONSTRAINTS", checkConstraintsColumns
      "COLLATIONS", collationsColumns
      "COLLATION_CHARACTER_SET_APPLICABILITY", collationCharacterSetApplicabilityColumns
      "COLUMNS", columnsColumns
      "COLUMNS_EXTENSIONS", columnsExtensionsColumns
      "COLUMN_PRIVILEGES", columnPrivilegesColumns
      "COLUMN_STATISTICS", columnStatisticsColumns
      "ENABLED_ROLES", enabledRolesColumns
      "ENGINES", enginesColumns
      "EVENTS", eventsColumns
      "FILES", filesColumns
      "INNODB_FOREIGN", innodbForeignColumns
      "INNODB_FOREIGN_COLS", innodbForeignColsColumns
      "INNODB_FT_DEFAULT_STOPWORD", innodbFtDefaultStopwordColumns
      "INNODB_TRX", innodbTrxColumns
      "KEY_COLUMN_USAGE", keyColumnUsageColumns
      "KEYWORDS", keywordsColumns
      "OPTIMIZER_TRACE", optimizerTraceColumns
      "PARAMETERS", parametersColumns
      "PARTITIONS", partitionsColumns
      "PLUGINS", pluginsColumns
      "PROFILING", profilingColumns
      "PROCESSLIST", processlistColumns
      "REFERENTIAL_CONSTRAINTS", referentialConstraintsColumns
      "RESOURCE_GROUPS", resourceGroupsColumns
      "ROLE_COLUMN_GRANTS", roleColumnGrantsColumns
      "ROLE_ROUTINE_GRANTS", roleRoutineGrantsColumns
      "ROLE_TABLE_GRANTS", roleTableGrantsColumns
      "ROUTINES", routinesColumns
      "SCHEMATA", schemataColumns
      "SCHEMATA_EXTENSIONS", schemataExtensionsColumns
      "SCHEMA_PRIVILEGES", schemaPrivilegesColumns
      "STATISTICS", statisticsColumns
      "ST_GEOMETRY_COLUMNS", stGeometryColumnsColumns
      "ST_SPATIAL_REFERENCE_SYSTEMS", stSpatialReferenceSystemsColumns
      "ST_UNITS_OF_MEASURE", stUnitsOfMeasureColumns
      "TABLES", tablesColumns
      "TABLES_EXTENSIONS", tablesExtensionsColumns
      "TABLESPACES_EXTENSIONS", tablespacesExtensionsColumns
      "TABLE_CONSTRAINTS", tableConstraintsColumns
      "TABLE_CONSTRAINTS_EXTENSIONS", tableConstraintsExtensionsColumns
      "TABLE_PRIVILEGES", tablePrivilegesColumns
      "TRIGGERS", triggersColumns
      "USER_ATTRIBUTES", userAttributesColumns
      "USER_PRIVILEGES", userPrivilegesColumns
      "VIEW_ROUTINE_USAGE", viewRoutineUsageColumns
      "VIEW_TABLE_USAGE", viewTableUsageColumns
      "VIEWS", viewsColumns ]
    @ InnoDbMetadata.tableDefs

/// These MySQL 8.4 system views expose their declared labels even when the
/// query spells a column differently. Other tables keep the caller's spelling.
let internal usesDeclaredLabels (name: string) =
    match name.ToUpperInvariant() with
    | "ADMINISTRABLE_ROLE_AUTHORIZATIONS" | "CHARACTER_SETS" | "CHECK_CONSTRAINTS"
    | "COLLATION_CHARACTER_SET_APPLICABILITY" | "COLUMNS" | "COLUMNS_EXTENSIONS"
    | "COLUMN_STATISTICS" | "EVENTS" | "FILES" | "INNODB_DATAFILES" | "INNODB_FIELDS"
    | "INNODB_FOREIGN_COLS" | "INNODB_TABLESPACES_BRIEF" | "KEYWORDS" | "KEY_COLUMN_USAGE"
    | "PARAMETERS" | "PARTITIONS" | "REFERENTIAL_CONSTRAINTS" | "RESOURCE_GROUPS"
    | "ROUTINES" | "SCHEMATA" | "SCHEMATA_EXTENSIONS" | "STATISTICS" | "ST_GEOMETRY_COLUMNS"
    | "ST_SPATIAL_REFERENCE_SYSTEMS" | "ST_UNITS_OF_MEASURE" | "TABLES" | "TABLESPACES_EXTENSIONS"
    | "TABLES_EXTENSIONS" | "TABLE_CONSTRAINTS" | "TABLE_CONSTRAINTS_EXTENSIONS" | "TRIGGERS"
    | "USER_ATTRIBUTES" | "VIEWS" | "VIEW_ROUTINE_USAGE" | "VIEW_TABLE_USAGE" -> true
    | _ -> false

/// information_schema's own tables as `TABLES` rows — `SYSTEM VIEW`, NULL
/// engine/format/collation like real MySQL's.
let private selfTablesRows () : Value[] list =
    virtualTableDefs
    |> List.map (fun (name, _) ->
        [| vs "def"
           vs "information_schema"
           vs name
           vs "SYSTEM VIEW"
           VNull
           vi 10
           VNull
           VNull
           VNull
           VNull
           VNull
           VNull
           VNull
           VNull
           VDateTime(truncateToSecond serverStartedAt)
           VNull
           VNull
           VNull
           VNull
           vs ""
           vs "" |])

// Built once: `virtualTableDefs` never changes after startup, and materializing
// these rows dominated every COLUMNS scan. Readers never mutate row arrays,
// matching the sharing contract `Storage.scanList` already has.
let private selfColumnsRowsCached : Lazy<Value[] list> =
    lazy
        (virtualTableDefs
         |> List.collect (fun (name, cols) ->
             cols |> List.mapi (fun i c -> columnRowWith "select" "information_schema" name i "" c)))

let private allColumnRows catalog viewColumns =
    columnsRows catalog viewColumns @ selfColumnsRowsCached.Value

[<RequireQualifiedAccess>]
module private ColumnsRow =
    let tableCatalog = 0
    let tableSchema = 1
    let tableName = 2
    let columnName = 3
    let dataType = 7
    let srsId = 21

[<RequireQualifiedAccess>]
module private SchemataRow =
    let catalogName = 0
    let schemaName = 1

[<RequireQualifiedAccess>]
module private TablesRow =
    let tableCatalog = 0
    let tableSchema = 1
    let tableName = 2

[<RequireQualifiedAccess>]
module private TableConstraintsRow =
    let constraintCatalog = 0
    let constraintSchema = 1
    let constraintName = 2
    let tableName = 4
    let constraintType = 5

let private columnsExtensionsRows catalog viewColumns =
    allColumnRows catalog viewColumns
    |> List.map (fun row ->
        [| row.[ColumnsRow.tableCatalog]
           row.[ColumnsRow.tableSchema]
           row.[ColumnsRow.tableName]
           row.[ColumnsRow.columnName]
           VNull
           VNull |])

let private schemataExtensionsRows catalog =
    schemataRows catalog
    |> List.map (fun row -> [| row.[SchemataRow.catalogName]; row.[SchemataRow.schemaName]; vs "" |])

let private tablesExtensionsRows catalog =
    tablesRows 86400L catalog @ selfTablesRows ()
    |> List.map (fun row ->
        [| row.[TablesRow.tableCatalog]
           row.[TablesRow.tableSchema]
           row.[TablesRow.tableName]
           VNull
           VNull |])

let private tableConstraintsExtensionsRows catalog =
    tableConstraintsRows catalog
    |> List.filter (fun row -> not (eqI (rowText row TableConstraintsRow.constraintType) "CHECK"))
    |> List.map (fun row ->
        [| row.[TableConstraintsRow.constraintCatalog]
           row.[TableConstraintsRow.constraintSchema]
           row.[TableConstraintsRow.constraintName]
           row.[TableConstraintsRow.tableName]
           VNull
           VNull |])

let private geometryDataTypes =
    set
        [ "geometry"
          "point"
          "linestring"
          "polygon"
          "multipoint"
          "multilinestring"
          "multipolygon"
          "geomcollection" ]

let private stGeometryColumnsRows catalog viewColumns =
    allColumnRows catalog viewColumns
    |> List.choose (fun row ->
        let dataType = rowText row ColumnsRow.dataType

        if geometryDataTypes.Contains(dataType) then
            Some
                [| row.[ColumnsRow.tableCatalog]
                   row.[ColumnsRow.tableSchema]
                   row.[ColumnsRow.tableName]
                   row.[ColumnsRow.columnName]
                   VNull
                   row.[ColumnsRow.srsId]
                   vs dataType |]
        else
            None)

let private scopeRowsToViewer (tableName: string) (columns: ColumnDef list) (rows: Value[] list) : Value[] list =
    match currentViewer.Value with
    | None -> rows
    | Some viewer ->
        let columnIndex name =
            columns
            |> List.tryFindIndex (fun column -> String.Equals(column.Name, name, StringComparison.OrdinalIgnoreCase))

        let schemaIndex =
            [ "TABLE_SCHEMA"; "CONSTRAINT_SCHEMA"; "TRIGGER_SCHEMA"; "EVENT_SCHEMA"; "ROUTINE_SCHEMA"; "SCHEMA_NAME" ]
            |> List.tryPick columnIndex

        let tableIndex = [ "TABLE_NAME"; "EVENT_OBJECT_TABLE" ] |> List.tryPick columnIndex
        let columnNameIndex = columnIndex "COLUMN_NAME"
        let privilegesIndex = columnIndex "PRIVILEGES"

        let visibleSchema (row: Value[]) =
            schemaIndex
            |> Option.map (fun index ->
                row.[index]
                |> Value.toText
                |> Option.map (
                    Fsdb.Auth.canSeeDatabaseForAccountWithRoles
                        viewer.Store
                        viewer.Account
                        viewer.ActiveRoles
                )
                |> Option.defaultValue false)
            |> Option.defaultValue true

        let visibleObject (row: Value[]) =
            let visibleTable =
                match schemaIndex, tableIndex with
                | Some dbIndex, Some nameIndex ->
                    Fsdb.Auth.canSeeTableForAccountWithRoles
                        viewer.Store
                        viewer.Account
                        viewer.ActiveRoles
                        (rowText row dbIndex)
                        (rowText row nameIndex)
                | _ -> true

            let visibleColumn =
                match tableName, schemaIndex, tableIndex, columnNameIndex with
                | metadataTable, Some dbIndex, Some nameIndex, Some columnIndex
                    when metadataTable = "COLUMNS"
                         || metadataTable = "COLUMNS_EXTENSIONS"
                         || metadataTable = "ST_GEOMETRY_COLUMNS" ->
                    Fsdb.Auth.canSeeColumnForAccountWithRoles
                        viewer.Store
                        viewer.Account
                        viewer.ActiveRoles
                        (rowText row dbIndex)
                        (rowText row nameIndex)
                        (rowText row columnIndex)
                | _ -> true

            visibleTable
            && visibleColumn
            && (match tableName with
                | "VIEWS" ->
                    Fsdb.Auth.checkForAccountWithRoles
                        viewer.Store
                        viewer.Account
                        viewer.ActiveRoles
                        [ "SHOW VIEW", Fsdb.Auth.OnTable(rowText row 1, rowText row 2) ]
                    |> Result.isOk
                | "TRIGGERS" ->
                    Fsdb.Auth.checkForAccountWithRoles
                        viewer.Store
                        viewer.Account
                        viewer.ActiveRoles
                        [ "TRIGGER", Fsdb.Auth.OnTable(rowText row 1, rowText row 6) ]
                    |> Result.isOk
                | "EVENTS" ->
                    Fsdb.Auth.checkForAccountWithRoles
                        viewer.Store
                        viewer.Account
                        viewer.ActiveRoles
                        [ "EVENT", Fsdb.Auth.OnDb(rowText row 1) ]
                    |> Result.isOk
                | _ -> true)

        rows
        |> List.filter (fun row -> visibleSchema row && visibleObject row)
        |> List.map (fun row ->
            match tableName, schemaIndex, tableIndex, columnNameIndex, privilegesIndex with
            | "COLUMNS", Some dbIndex, Some nameIndex, Some columnIndex, Some privilegeIndex ->
                let scoped = Array.copy row

                scoped.[privilegeIndex] <-
                    Fsdb.Auth.columnPrivilegesForAccountWithRoles
                        viewer.Store
                        viewer.Account
                        viewer.ActiveRoles
                        (rowText row dbIndex)
                        (rowText row nameIndex)
                        (rowText row columnIndex)
                    |> String.concat ","
                    |> vs

                scoped
            | _ -> row)


/// Resolves one `information_schema` table name (case-insensitive) to its
/// columns and freshly-projected rows, or `None` if `name` isn't one of the
/// virtual tables this module knows about (a real 1146 from `Executor`, same
/// as any other unknown table).
let scanWithStatisticsExpiry
    (expirySeconds: int64)
    (catalog: Catalog)
    (name: string)
    (viewColumns: ViewColumns option)
    : (ColumnDef list * Value[] list) option =
    let upper = name.ToUpperInvariant()

    let rows =
        match upper with
        | "ADMINISTRABLE_ROLE_AUTHORIZATIONS" -> Some(administrableRoleAuthorizationsRows ())
        | "APPLICABLE_ROLES" -> Some(applicableRolesRows ())
        | "TABLES" -> Some(tablesRows expirySeconds catalog @ selfTablesRows ())
        | "COLUMNS" -> Some(columnsRows catalog viewColumns @ selfColumnsRowsCached.Value)
        | "COLUMNS_EXTENSIONS" -> Some(columnsExtensionsRows catalog viewColumns)
        | "COLUMN_STATISTICS" -> Some []
        | "STATISTICS" -> Some(statisticsRows catalog)
        | "KEY_COLUMN_USAGE" -> Some(keyColumnUsageRows catalog)
        | "REFERENTIAL_CONSTRAINTS" -> Some(referentialConstraintsRows catalog)
        | "CHECK_CONSTRAINTS" -> Some(checkConstraintsRows catalog)
        | "TABLE_CONSTRAINTS" -> Some(tableConstraintsRows catalog)
        | "COLLATION_CHARACTER_SET_APPLICABILITY" -> Some collationCharacterSetApplicabilityRows
        | "COLLATIONS" -> Some collationsRows
        | "CHARACTER_SETS" -> Some characterSetsRows
        | "SCHEMATA" -> Some(schemataRows catalog)
        | "SCHEMATA_EXTENSIONS" -> Some(schemataExtensionsRows catalog)
        | "PROCESSLIST" -> Some(processlistRows ())
        | "PARTITIONS" -> Some(partitionsRows catalog)
        | "USER_PRIVILEGES" -> Some(userPrivilegesRows catalog)
        | "SCHEMA_PRIVILEGES" -> Some(schemaPrivilegesRows catalog)
        | "TABLE_PRIVILEGES" -> Some(tablePrivilegesRows catalog)
        | "COLUMN_PRIVILEGES" -> Some(columnPrivilegesRows catalog)
        | "ENGINES" -> Some enginesRows
        | "ENABLED_ROLES" -> Some(enabledRolesRows ())
        | "TRIGGERS" -> Some(triggersRows catalog)
        | "VIEWS" -> Some(viewsRows catalog)
        | "ROUTINES" -> Some(routinesRows catalog)
        | "PARAMETERS" -> Some(parametersRows catalog)
        | "EVENTS" -> Some(eventsRows catalog)
        | "FILES" -> Some []
        | "INNODB_FOREIGN" -> Some(innodbForeignRows catalog)
        | "INNODB_FOREIGN_COLS" -> Some(innodbForeignColsRows catalog)
        | "INNODB_FT_DEFAULT_STOPWORD" -> Some innodbFtDefaultStopwordRows
        | "INNODB_TRX" -> Some(innodbTrxRows ())
        | _ when InnoDbMetadata.contains upper -> InnoDbMetadata.tryRows catalog upper
        | "KEYWORDS" -> Some keywordsRows
        | "PLUGINS" -> Some pluginsRows
        | "OPTIMIZER_TRACE"
        | "PROFILING"
        | "RESOURCE_GROUPS"
        | "TABLESPACES_EXTENSIONS" -> Some []
        | "ROLE_COLUMN_GRANTS" -> Some(roleColumnGrantsRows catalog)
        | "ROLE_ROUTINE_GRANTS" -> Some []
        | "ROLE_TABLE_GRANTS" -> Some(roleTableGrantsRows catalog)
        | "ST_GEOMETRY_COLUMNS" -> Some(stGeometryColumnsRows catalog viewColumns)
        | "ST_SPATIAL_REFERENCE_SYSTEMS" -> Some stSpatialReferenceSystemsRows
        | "ST_UNITS_OF_MEASURE" -> Some stUnitsOfMeasureRows
        | "TABLES_EXTENSIONS" -> Some(tablesExtensionsRows catalog)
        | "TABLE_CONSTRAINTS_EXTENSIONS" -> Some(tableConstraintsExtensionsRows catalog)
        | "USER_ATTRIBUTES" -> Some(userAttributesRows catalog)
        | "VIEW_ROUTINE_USAGE" -> Some(viewRoutineUsageRows catalog)
        | "VIEW_TABLE_USAGE" -> Some(viewTableUsageRows catalog)
        | _ -> None

    rows
    |> Option.bind (fun rows ->
        virtualTableDefs
        |> List.tryFind (fst >> (=) upper)
        |> Option.map (fun (_, cols) -> cols, scopeRowsToViewer upper cols rows))

let scan catalog name viewColumns = scanWithStatisticsExpiry 86400L catalog name viewColumns

/// Projects one table's COLUMNS rows without constructing the rest of the
/// catalog or the entire information_schema self-description.
let scanColumnsForTable
    (catalog: Catalog)
    (schemaName: string)
    (tableName: string)
    (viewColumns: ViewColumns option)
    : ColumnDef list * Value[] list =
    let equals left right = String.Equals(left, right, StringComparison.OrdinalIgnoreCase)

    let tableRows =
        catalog
        |> Map.toSeq
        |> Seq.tryFind (fst >> equals schemaName)
        |> Option.bind (fun (databaseName, database) ->
            database
            |> Map.tryFind (tableName.ToLowerInvariant())
            |> Option.map (fun table -> databaseName, table))
        |> Option.map (fun (databaseName, table) ->
            table.Columns
            |> List.mapi (fun index column -> columnRow databaseName table.OriginalName index (columnKey table column) column))
        |> Option.defaultValue []

    let viewRows =
        viewCatalogEntries catalog
        |> List.tryFind (fun view -> equals view.Schema schemaName && equals view.Name tableName)
        |> Option.bind (fun view ->
            viewColumns
            |> Option.bind (fun resolve -> resolve view.Schema view.Name)
            |> Option.map (List.mapi (fun index column -> columnRow view.Schema view.Name index "" column)))
        |> Option.defaultValue []

    let selfRows =
        if equals schemaName "information_schema" then
            virtualTableDefs
            |> List.tryFind (fst >> equals tableName)
            |> Option.map (fun (name, columns) ->
                columns
                |> List.mapi (fun index column -> columnRowWith "select" "information_schema" name index "" column))
            |> Option.defaultValue []
        else
            []

    let rows = tableRows @ viewRows @ selfRows
    columnsColumns, scopeRowsToViewer "COLUMNS" columnsColumns rows

// ---------------------------------------------------------------------------
// `SHOW TABLES / DATABASES / COLUMNS / CREATE TABLE / INDEX / TABLE STATUS`,
// and `DESCRIBE` — MySQL's older, differently-shaped sibling of the
// `information_schema` views above. `QueryHandler` still owns recognizing
// these forms by text probe (regex over the raw SQL) and extracting their
// arguments (db/table/LIKE pattern); once it has those, everything here is
// "given a `Catalog` and already-parsed arguments, render the
// `(columns, text rows)` `Executor.QueryResult.ResultSet` wants, or the
// `(code, message)` an unknown database/table fails with" — colocated with
// `information_schema`'s own row-builders (`tablesRows`/`columnsRows`/
// `statisticsRows` above) since it's the same catalog-introspection job
// under MySQL's other output shape, reusing the same per-column formatting
// helpers (`columnTypeText`/`columnKey`/`defaultText`/`isStringy`) rather
// than a second copy of them.
// ---------------------------------------------------------------------------

/// A `SHOW ...`/`DESCRIBE` result, ready for `QueryHandler` to lift straight
/// into `ResultSet`/`Err`.
type ShowResult = Result<string list * (string option list) list, int * string>

/// Optional case-insensitive `LIKE 'pattern'` filter shared by every `SHOW
/// ...` rendering function below — `None` (no `LIKE` clause given) always
/// matches.
let private likeFilter (likeOpt: string option) (name: string) : bool =
    match likeOpt with
    | None -> true
    | Some pattern -> Regex.IsMatch(name, likeToRegex pattern, RegexOptions.IgnoreCase ||| RegexOptions.Singleline)

/// Looks a table up straight off the catalog (rather than through
/// `Storage.scan`, which only hands back columns/rows) since `SHOW
/// COLUMNS`/`SHOW CREATE TABLE`/`SHOW INDEX` all need the whole
/// `Storage.Table` — indexes and foreign keys included, not just its column
/// list.
let findTable (catalog: Catalog) (dbName: string) (tableName: string) : Result<Table, int * string> =
    if isDatabaseDefaultsTable dbName tableName then Error databaseDefaultsAccessError
    else
        match Map.tryFind dbName catalog with
        | None -> Error(1049, sprintf "Unknown database '%s'" dbName)
        | Some db ->
            match Map.tryFind (tableName.ToLowerInvariant()) db with
            | Some t -> Ok t
            | None -> Error(toMySqlError (NoSuchTable(dbName, tableName)))

/// `SHOW [FULL] TABLES [FROM db] [LIKE 'pattern']`.
/// `fsdbTables` is the host-extension overlay's table names (empty when
/// nothing is registered) — for the `fsdb` schema they list as SYSTEM VIEW
/// beside the real tables, a same-named real table deduped away because
/// resolution prefers the virtual one.
let showTables (catalog: Catalog) (fsdbTables: string list) (dbName: string) (full: bool) (likeOpt: string option) : ShowResult =
    let renderTyped (entries: (string * string) list) =
        let entries =
            entries
            |> List.distinctBy (fun (n, _) -> n.ToLowerInvariant())
            |> List.filter (fst >> likeFilter likeOpt)
            |> List.sortBy fst

        let col = sprintf "Tables_in_%s" dbName

        if full then
            Ok([ col; "Table_type" ], entries |> List.map (fun (n, t) -> [ Some n; Some t ]))
        else
            Ok([ col ], entries |> List.map (fun (n, _) -> [ Some n ]))

    let render (names: string list) (tableType: string) =
        renderTyped (names |> List.map (fun n -> n, tableType))

    let schemaEntries () =
        match Map.tryFind dbName catalog with
        | None -> None
        | Some db ->
            let tables =
                db |> Map.toList |> List.choose (fun (name, table) ->
                    if isDatabaseDefaultsTable dbName name then None else Some(table.OriginalName, "BASE TABLE"))

            let views =
                viewCatalogEntries catalog
                |> List.filter (fun view -> System.String.Equals(view.Schema, dbName, System.StringComparison.OrdinalIgnoreCase))
                |> List.map (fun view -> view.Name, "VIEW")

            Some(tables @ views)

    // The virtual database is browsable like `USE information_schema`
    // already is — its tables are the `scan` registry's, typed SYSTEM VIEW.
    if dbName.ToLowerInvariant() = "information_schema" then
        render (virtualTableDefs |> List.map fst) "SYSTEM VIEW"
    elif dbName.ToLowerInvariant() = "fsdb" && not fsdbTables.IsEmpty then
        renderTyped (
            (fsdbTables |> List.map (fun n -> n, "SYSTEM VIEW"))
            @ (schemaEntries () |> Option.defaultValue [])
        )
    else
        match schemaEntries () with
        | None -> Error(1049, sprintf "Unknown database '%s'" dbName)
        | Some entries -> renderTyped entries

/// `SHOW COLLATION [LIKE 'pattern']` — the registered collations with
/// `SHOW`'s column labels (MySQL's `Collation/Charset/Id/...`, distinct
/// from `information_schema.COLLATIONS`' `collation_name/...`).
let showCollation (likeOpt: string option) : ShowResult =
    let rows =
        registeredCollationRows
        |> List.filter (fun (name, _, _, _, _) -> likeFilter likeOpt name)
        |> List.sortBy (fun (name, _, _, _, _) -> name)
        |> List.map (fun (name, charset, id, sortlen, pad) ->
            [ Some name
              Some charset
              Some(string id)
              Some(if name = Collation.defaultNameForCharset charset then "Yes" else "")
              Some "Yes"
              Some(string sortlen)
              Some pad ])

    Ok(
        [ "Collation"; "Charset"; "Id"; "Default"; "Compiled"; "Sortlen"; "Pad_attribute" ],
        rows
    )

/// `SHOW PRIVILEGES` follows MySQL 8.4.11's static privilege descriptions,
/// followed by its dynamic privileges. fsdb enforces the static set, but
/// clients enumerate the complete list.
let showPrivileges () : ShowResult =
    let staticRows =
        [ "Alter", "Tables", "To alter the table"
          "Alter routine", "Functions,Procedures", "To alter or drop stored functions/procedures"
          "Create", "Databases,Tables,Indexes", "To create new databases and tables"
          "Create routine", "Databases", "To use CREATE FUNCTION/PROCEDURE"
          "Create role", "Server Admin", "To create new roles"
          "Create temporary tables", "Databases", "To use CREATE TEMPORARY TABLE"
          "Create view", "Tables", "To create new views"
          "Create user", "Server Admin", "To create new users"
          "Delete", "Tables", "To delete existing rows"
          "Drop", "Databases,Tables", "To drop databases, tables, and views"
          "Drop role", "Server Admin", "To drop roles"
          "Event", "Server Admin", "To create, alter, drop and execute events"
          "Execute", "Functions,Procedures", "To execute stored routines"
          "File", "File access on server", "To read and write files on the server"
          "Grant option", "Databases,Tables,Functions,Procedures", "To give to other users those privileges you possess"
          "Index", "Tables", "To create or drop indexes"
          "Insert", "Tables", "To insert data into tables"
          "Lock tables", "Databases", "To use LOCK TABLES (together with SELECT privilege)"
          "Process", "Server Admin", "To view the plain text of currently executing queries"
          "Proxy", "Server Admin", "To make proxy user possible"
          "References", "Databases,Tables", "To have references on tables"
          "Reload", "Server Admin", "To reload or refresh tables, logs and privileges"
          "Replication client", "Server Admin", "To ask where the slave or master servers are"
          "Replication slave", "Server Admin", "To read binary log events from the master"
          "Select", "Tables", "To retrieve rows from table"
          "Show databases", "Server Admin", "To see all databases with SHOW DATABASES"
          "Show view", "Tables", "To see views with SHOW CREATE VIEW"
          "Shutdown", "Server Admin", "To shut down the server"
          "Super", "Server Admin", "To use KILL thread, SET GLOBAL, CHANGE REPLICATION SOURCE, etc."
          "Trigger", "Tables", "To use triggers"
          "Create tablespace", "Server Admin", "To create/alter/drop tablespaces"
          "Update", "Tables", "To update existing rows"
          "Usage", "Server Admin", "No privileges - allow connect only" ]

    let dynamicRows =
        Privileges.dynamic
        |> List.map (fun n -> n, "Server Admin", "")

    Ok(
        [ "Privilege"; "Context"; "Comment" ],
        staticRows @ dynamicRows |> List.map (fun (p, c, m) -> [ Some p; Some c; Some m ])
    )

/// `SHOW DATABASES [LIKE 'pattern']`. `fsdbVisible` lists the reserved
/// `fsdb` extension schema — true exactly when a host has registered
/// virtual tables into it, so a plain server never advertises it.
let showDatabases (catalog: Catalog) (fsdbVisible: bool) (likeOpt: string option) : string list * (string option list) list =
    let names =
        "information_schema" :: (if fsdbVisible then [ "fsdb" ] else []) @ (catalog |> Map.toList |> List.map fst)
        |> List.distinct
        |> List.filter (likeFilter likeOpt)
        |> List.sort

    [ "Database" ], names |> List.map (fun n -> [ Some n ])

/// `SHOW [FULL] COLUMNS FROM t [FROM db] [LIKE 'pattern']` and
/// `DESCRIBE`/`DESC t` (which are just `SHOW COLUMNS`'s narrower 5-column
/// form under a different name).
let private showColumnsWithExtra (extra: ColumnDef -> string) (catalog: Catalog) (viewColumns: ViewColumns option) (full: bool) (dbName: string) (tableName: string) (likeOpt: string option) : ShowResult =
    let columns =
        match findTable catalog dbName tableName with
        | Ok table -> Ok(table.Columns, fun (column: ColumnDef) -> columnKey table column)
        | Error error ->
            match viewColumns |> Option.bind (fun resolve -> resolve dbName tableName) with
            | Some columns -> Ok(columns, fun (_: ColumnDef) -> "")
            | None -> Error error

    columns
    |> Result.map (fun (columns, keyOf) ->
        let isNullable (c: ColumnDef) = if c.PrimaryKey || not c.Nullable then "NO" else "YES"
        let defaultCol (c: ColumnDef) = displayedDefault c

        let visibleColumn (column: ColumnDef) =
            match currentViewer.Value with
            | None -> true
            | Some viewer ->
                Fsdb.Auth.canSeeColumnForAccountWithRoles
                    viewer.Store
                    viewer.Account
                    viewer.ActiveRoles
                    dbName
                    tableName
                    column.Name

        let privilegesOf (column: ColumnDef) =
            match currentViewer.Value with
            | None -> "select,insert,update,references"
            | Some viewer ->
                Fsdb.Auth.columnPrivilegesForAccountWithRoles
                    viewer.Store
                    viewer.Account
                    viewer.ActiveRoles
                    dbName
                    tableName
                    column.Name
                |> String.concat ","

        let cols: ColumnDef list =
            columns
            |> List.filter (fun column -> visibleColumn column && likeFilter likeOpt column.Name)

        if full then
            let rows =
                cols
                |> List.map (fun (c: ColumnDef) ->
                    [ Some c.Name
                      Some(columnTypeTextOfColumn c)
                      // The column's declared/inherited collation —
                      // matching `information_schema.columns.collation_name`
                      // (`columnsRows` above).
                      (if isStringy c.Type then Some(c.Collation |> Option.defaultValue "utf8mb4_0900_ai_ci") else None)
                      Some(isNullable c)
                      Some(keyOf c)
                      defaultCol c
                      Some(extra c)
                      Some(privilegesOf c)
                      Some c.Comment ])

            [ "Field"; "Type"; "Collation"; "Null"; "Key"; "Default"; "Extra"; "Privileges"; "Comment" ], rows
        else
            let rows =
                cols
                |> List.map (fun (c: ColumnDef) ->
                    [ Some c.Name; Some(columnTypeTextOfColumn c); Some(isNullable c); Some(keyOf c); defaultCol c; Some(extra c) ])

            [ "Field"; "Type"; "Null"; "Key"; "Default"; "Extra" ], rows)

let showColumns catalog viewColumns full dbName tableName likeOpt =
    showColumnsWithExtra extraText catalog viewColumns full dbName tableName likeOpt

/// MySQL's temporary-table metadata uses a literal NULL label when Extra is empty.
let showTemporaryColumns catalog full dbName tableName likeOpt =
    let extra column =
        match extraText column with
        | "" -> "NULL"
        | value -> value

    showColumnsWithExtra extra catalog None full dbName tableName likeOpt

let private showCreateString (s: string) =
    s.Replace("\\", "\\\\").Replace("'", "''").Replace("\r", "\\r").Replace("\n", "\\n").Replace("\000", "\\0").Replace("\x1A", "\\Z")

// Joined with a bare comma — byte-for-byte what MySQL's own SHOW CREATE
// TABLE emits for multi-column key lists.
let private backtickCols = List.map SqlText.quoteIdentifier >> String.concat ","

/// Reconstructs plausible `CREATE TABLE` DDL from a table's stored metadata
/// for `SHOW CREATE TABLE` — not the original DDL text (nothing keeps that
/// around), a fresh rendering of the same columns/indexes/foreign keys, the
/// same way real MySQL's `SHOW CREATE TABLE` itself re-derives its output
/// from the catalog rather than echoing verbatim source.
let private showCreateTableDDL (temporary: bool) (catalog: Catalog) (dbName: string) (t: Table) : string =
    // Tables that declare only one of these leave the other unset.
    let tableCollation =
        t.TableCollation
        |> Option.defaultWith (fun () ->
            t.TableCharset
            |> Option.map Collation.defaultNameForCharset
            |> Option.defaultValue Collation.defaultCollation.Name)

    let tableCharset = t.TableCharset |> Option.defaultWith (fun () -> Collation.charsetOfCollation tableCollation)

    let columnLine (c: ColumnDef) =
        let nullability =
            match c.Type with
            | _ when c.PrimaryKey || not c.Nullable -> "NOT NULL"
            | TTimestamp _ -> "NULL"
            | _ -> ""

        // MySQL prints no DEFAULT clause at all on a generated column.
        let generatedPart =
            match c.Generated with
            | Some(e, k) -> sprintf "GENERATED ALWAYS AS (%s) %s" (exprToSql e) (match k with Virtual -> "VIRTUAL" | Stored -> "STORED")
            | None -> ""

        // TEXT and BLOB columns can't carry a literal default, so MySQL's own
        // SHOW CREATE TABLE omits the `DEFAULT NULL` it prints for other
        // nullable columns.
        let defaultless =
            match c.Type with
            | TTinyText
            | TText
            | TMediumText
            | TLongText
            | TTinyBlob
            | TBlob
            | TMediumBlob
            | TLongBlob
            | TVector _ -> true
            | _ -> false

        let defaultPart =
            match defaultText c with
            | _ when c.Generated.IsSome -> ""
            | Some d when c.Default = Some DCurrentTimestamp -> sprintf "DEFAULT %s" d
            | Some d when c.Default |> Option.exists (function DExpression _ -> true | _ -> false) -> sprintf "DEFAULT (%s)" d
            | Some d when (match c.Type with TBit _ -> true | _ -> false) -> sprintf "DEFAULT %s" d
            | Some d -> sprintf "DEFAULT '%s'" (showCreateString d)
            | None -> if c.PrimaryKey || not c.Nullable || defaultless then "" else "DEFAULT NULL"

        let onUpdatePart =
            if c.OnUpdateCurrentTimestamp then
                sprintf "ON UPDATE CURRENT_TIMESTAMP%s" (currentTimestampPrecision c)
            else
                ""

        let extra = if c.AutoIncrement then "AUTO_INCREMENT" else ""

        // A column that shares the table's collation shows it only when it is
        // not the charset's default. Any other column shows both clauses.
        // Whether the declaration repeated the table's collation is not kept.
        let charsetCollate =
            if not (isStringy c.Type) then
                []
            else
                let collation = (Collation.findOrDefault c.Collation).Name
                let charset = Collation.charsetOfCollation collation

                if collation <> tableCollation then [ "CHARACTER SET " + charset; "COLLATE " + collation ]
                elif collation = Collation.defaultNameForCharset charset then []
                else [ "COLLATE " + collation ]

        let srid = c.Srid |> Option.map (sprintf "/*!80003 SRID %u */") |> Option.defaultValue ""

        [ SqlText.quoteIdentifier c.Name; columnTypeTextOfColumn c ]
        @ charsetCollate
        @ [ generatedPart; nullability; srid; defaultPart; onUpdatePart; extra; if c.Comment = "" then "" else sprintf "COMMENT '%s'" (showCreateString c.Comment) ]
        |> List.filter ((<>) "")
        |> String.concat " "

    let indexColumnsText (index: IndexDef) =
        index.KeyColumns
        |> List.map (fun column ->
            let key =
                match indexExpression column with
                | Some expression -> "(" + expression + ")"
                | None ->
                    let length = column.PrefixLength |> Option.map (sprintf "(%d)") |> Option.defaultValue ""
                    SqlText.quoteIdentifier column.Name + length

            if column.Direction = Desc then key + " DESC" else key)
        |> String.concat ","

    let indexes = indexesInKeyOrder t

    let pkLine =
        indexes
        |> List.tryFind isPrimaryIndex
        |> Option.map (fun index -> sprintf "PRIMARY KEY (%s)" (indexColumnsText index))
        |> Option.toList

    let indexLines =
        indexes
        |> List.filter (not << isPrimaryIndex)
        |> List.map (fun ix ->
            let prefix =
                if ix.Unique then "UNIQUE "
                elif ix.Kind.IsFullText then "FULLTEXT "
                elif ix.Kind = SpatialIndex then "SPATIAL "
                else ""

            let parser =
                match ix.Kind with
                | FullTextIndex(Some name) -> sprintf " /*!50100 WITH PARSER %s */ " (SqlText.quoteIdentifier name)
                | _ -> ""

            sprintf "%sKEY %s (%s)%s%s" prefix (SqlText.quoteIdentifier ix.Name) (indexColumnsText ix) parser (if ix.Visible then "" else " /*!80000 INVISIBLE */"))

    let fkLines =
        t.ForeignKeys
        |> List.map (fun fk ->
            let onDelete = fk.OnDelete |> Option.map (sprintf " ON DELETE %s") |> Option.defaultValue ""
            let onUpdate = fk.OnUpdate |> Option.map (sprintf " ON UPDATE %s") |> Option.defaultValue ""
            let referencedTable =
                match fk.RefDatabase with
                | Some database -> sprintf "%s.%s" (SqlText.quoteIdentifier database) (SqlText.quoteIdentifier fk.RefTable)
                | None -> SqlText.quoteIdentifier fk.RefTable

            sprintf
                "CONSTRAINT %s FOREIGN KEY (%s) REFERENCES %s (%s)%s%s"
                (SqlText.quoteIdentifier fk.Name)
                (backtickCols fk.Columns)
                referencedTable
                (backtickCols fk.RefColumns)
                onDelete
                onUpdate)

    let checkLines =
        storedChecks catalog
        |> List.filter (fun check -> eqI check.Schema dbName && eqI check.Table t.OriginalName)
        |> List.sortBy (fun check -> check.Name.ToLowerInvariant())
        |> List.map (fun check ->
            let enforcement = if check.Enforced then "" else " /*!80016 NOT ENFORCED */"
            sprintf "CONSTRAINT %s CHECK (%s)%s" (SqlText.quoteIdentifier check.Name) check.Clause enforcement)

    let lines = (t.Columns |> List.map columnLine) @ pkLine @ indexLines @ fkLines @ checkLines
    let tableComment =
        if t.TableComment = "" then "" else sprintf " COMMENT='%s'" (showCreateString t.TableComment)

    let partitioning =
        t.Partitioning
        |> Option.map (fun value ->
            sprintf
                "\nPARTITION BY %sHASH (%s)\n%s"
                (if value.Linear then "LINEAR " else "")
                (exprToSql value.Expression)
                (match value.Definitions with
                 | None -> sprintf "PARTITIONS %d" value.Count
                 | Some definitions ->
                     let tablespace =
                         if definitions |> List.exists (fun definition -> definition.Tablespace.IsSome) then
                             " TABLESPACE = `innodb_file_per_table`"
                         else ""
                     definitions
                     |> List.map (fun definition ->
                         let comment = if definition.Comment = "" then "" else sprintf " COMMENT = '%s'" (showCreateString definition.Comment)
                         let nodeGroup = definition.NodeGroup |> Option.map (sprintf " NODEGROUP = %d") |> Option.defaultValue ""
                         let maxRows = if definition.MaxRows = 0L then "" else sprintf " MAX_ROWS = %d" definition.MaxRows
                         let minRows = if definition.MinRows = 0L then "" else sprintf " MIN_ROWS = %d" definition.MinRows
                         "PARTITION " + SqlText.quoteIdentifier definition.Name + tablespace + nodeGroup + maxRows + minRows + comment)
                     |> String.concat ", "
                     |> sprintf "(%s)"))
        |> Option.defaultValue ""

    sprintf
        "CREATE %sTABLE %s (\n  %s\n) ENGINE=InnoDB%s DEFAULT CHARSET=%s%s%s%s"
        (if temporary then "TEMPORARY " else "")
        (SqlText.quoteIdentifier t.OriginalName)
        (String.concat ",\n  " lines)
        (if t.NextAutoId > 1L && t.Columns |> List.exists _.AutoIncrement then sprintf " AUTO_INCREMENT=%d" t.NextAutoId else "")
        tableCharset
        (if tableCharset <> "utf8mb4" && tableCollation = Collation.defaultNameForCharset tableCharset then ""
         else " COLLATE=" + tableCollation)
        tableComment
        partitioning

/// `SHOW CREATE TABLE t`.
let showCreateTable (catalog: Catalog) (dbName: string) (tableName: string) : ShowResult =
    findTable catalog dbName tableName
    |> Result.map (fun t -> [ "Table"; "Create Table" ], [ [ Some t.OriginalName; Some(showCreateTableDDL false catalog dbName t) ] ])

let showCreateTemporaryTable (catalog: Catalog) (dbName: string) (tableName: string) : ShowResult =
    findTable catalog dbName tableName
    |> Result.map (fun t -> [ "Table"; "Create Table" ], [ [ Some t.OriginalName; Some(showCreateTableDDL true catalog dbName t) ] ])

let private quotedDefiner (definer: string) =
    let account = Auth.tryParseAccount definer |> Option.defaultValue (Auth.account "" "%")
    sprintf "%s@%s" (SqlText.quoteIdentifier account.Name) (SqlText.quoteIdentifier account.Host)

let showCreateView (catalog: Catalog) (dbName: string) (viewName: string) : ShowResult =
    viewCatalogEntries catalog
    |> List.tryFind (fun view ->
        System.String.Equals(view.Schema, dbName, System.StringComparison.OrdinalIgnoreCase)
        && System.String.Equals(view.Name, viewName, System.StringComparison.OrdinalIgnoreCase))
    |> function
        | None -> Error(1146, sprintf "Table '%s.%s' doesn't exist" dbName viewName)
        | Some view ->
            let checkOption =
                if view.CheckOption.Equals("NONE", System.StringComparison.OrdinalIgnoreCase) then
                    ""
                else
                    sprintf " WITH %s CHECK OPTION" view.CheckOption

            let security = if view.SecurityType.Equals("INVOKER", System.StringComparison.OrdinalIgnoreCase) then "INVOKER" else "DEFINER"

            let columns =
                match storedViewColumns view.ColumnNames with
                | [] -> ""
                | names -> sprintf " (%s)" (names |> List.map SqlText.quoteIdentifier |> String.concat ",")

            let ddl =
                let definition = canonicalViewDefinition catalog view.Schema false view.Definition

                sprintf
                    "CREATE ALGORITHM=%s DEFINER=%s SQL SECURITY %s VIEW %s%s AS %s%s"
                    view.Algorithm
                    (quotedDefiner view.Definer)
                    security
                    (SqlText.quoteIdentifier view.Name)
                    columns
                    definition
                    checkOption

            Ok(
                [ "View"; "Create View"; "character_set_client"; "collation_connection" ],
                [ [ Some view.Name; Some ddl; Some view.CharacterSetClient; Some view.CollationConnection ] ]
            )

/// `SHOW CREATE TRIGGER trigger_name`.
let showCreateTrigger (catalog: Catalog) (dbName: string) (triggerName: string) : ShowResult =
    triggerCatalogRows catalog
    |> List.tryFind (fun trigger ->
        String.Equals(trigger.Schema, dbName, StringComparison.OrdinalIgnoreCase)
        && String.Equals(trigger.Name, triggerName, StringComparison.OrdinalIgnoreCase))
    |> function
        | None -> Error(1360, sprintf "Trigger does not exist")
        | Some trigger when not (viewerHasPrivilege "TRIGGER" (Fsdb.Auth.OnTable(trigger.Schema, trigger.Table))) ->
            Error(1227, "Access denied; you need (at least one of) the TRIGGER privilege(s) for this operation")
        | Some trigger ->
            let ddl =
                sprintf
                    "CREATE DEFINER=%s TRIGGER %s %s %s ON %s FOR EACH ROW %s"
                    (quotedDefiner trigger.Definer)
                    (SqlText.quoteIdentifier trigger.Name)
                    trigger.Timing
                    trigger.Event
                    (SqlText.quoteIdentifier trigger.Table)
                    trigger.Body

            Ok(
                [ "Trigger"; "sql_mode"; "SQL Original Statement"; "character_set_client"; "collation_connection"
                  "Database Collation"; "Created" ],
                [ [ Some trigger.Name; Some trigger.SqlMode; Some ddl; Some trigger.CharacterSetClient
                    Some trigger.CollationConnection; Some trigger.DatabaseCollation; Some(triggerCreatedText trigger) ] ]
            )

/// `SHOW INDEX|INDEXES|KEYS FROM t [FROM db]` — one row per index column,
/// same shape `STATISTICS` (above) projects, just scoped to one table and
/// under `SHOW`'s own (differently-cased) column names.
let showIndex (catalog: Catalog) (dbName: string) (tableName: string) : ShowResult =
    findTable catalog dbName tableName
    |> Result.map (fun t ->
        let rows =
            indexesInKeyOrder t
            |> List.collect (fun ix ->
                ix.KeyColumns
                |> List.mapi (fun i keyColumn ->
                    let expression = indexExpression keyColumn
                    [ Some t.OriginalName
                      Some(if ix.Unique then "0" else "1")
                      Some ix.Name
                      Some(string (i + 1))
                      (if expression.IsSome then None else Some keyColumn.Name)
                      (if ix.Kind.IsFullText then None else Some(indexDirectionText keyColumn))
                      Some(string (indexCardinality t ix i))
                      (effectivePrefixLength t keyColumn |> Option.map string)
                      None
                      Some(indexColumnNullability t keyColumn)
                      Some(indexTypeText ix.Kind)
                      Some ""
                      Some ""
                      Some(indexVisibilityText ix)
                      expression ]))

        [ "Table"
          "Non_unique"
          "Key_name"
          "Seq_in_index"
          "Column_name"
          "Collation"
          "Cardinality"
          "Sub_part"
          "Packed"
          "Null"
          "Index_type"
          "Comment"
          "Index_comment"
          "Visible"
          "Expression" ],
        rows)

/// `SHOW TABLE STATUS [FROM db] [LIKE 'pattern']`.
let showTableStatusWithStatisticsExpiry
    (expirySeconds: int64)
    (catalog: Catalog)
    (dbName: string)
    (likeOpt: string option)
    : ShowResult =
    match Map.tryFind dbName catalog with
    | None when dbName.ToLowerInvariant() = "information_schema" ->
        // SYSTEM VIEWs: name plus NULL storage stats, like real MySQL.
        let rows =
            virtualTableDefs
            |> List.map fst
            |> List.filter (likeFilter likeOpt)
            |> List.map (fun n ->
                [ Some n; None; Some "10"; None; None; None; None; None; None; None; None
                  (Value.toText (VDateTime(truncateToSecond serverStartedAt))); None; None; None; None; Some ""; Some "" ])

        Ok(
            [ "Name"; "Engine"; "Version"; "Row_format"; "Rows"; "Avg_row_length"; "Data_length"
              "Max_data_length"; "Index_length"; "Data_free"; "Auto_increment"; "Create_time"
              "Update_time"; "Check_time"; "Collation"; "Checksum"; "Create_options"; "Comment" ],
            rows
        )
    | None -> Error(1049, sprintf "Unknown database '%s'" dbName)
    | Some db ->
        let tableRows =
            db
            |> Map.toList
            |> List.filter (fun (name, _) -> not (isDatabaseDefaultsTable dbName name))
            |> List.map snd
            |> List.filter (fun t -> likeFilter likeOpt t.OriginalName)
            |> List.sortBy (fun t -> t.OriginalName)
            |> List.map (fun t ->
                let dataLength = estimatedTableDataLength t
                let rowEstimate = tableRowEstimate expirySeconds t
                let avgRowLength = if rowEstimate = 0 then 0L else dataLength / int64 rowEstimate

                [ Some t.OriginalName
                  Some "InnoDB"
                  Some "10"
                  Some "Dynamic"
                  Some(string rowEstimate)
                  Some(string avgRowLength)
                  Some(string dataLength)
                  Some "0"
                  Some "0"
                  Some "0"
                  (if t.Columns |> List.exists (fun c -> c.AutoIncrement) then Some(string t.NextAutoId) else None)
                  (Value.toText (VDateTime(truncateToSecond t.CreateTime)))
                  None
                  None
                  Some(t.TableCollation |> Option.defaultValue "utf8mb4_0900_ai_ci")
                  None
                  Some ""
                  Some t.TableComment ])

        let viewRows =
            viewCatalogEntries catalog
            |> List.filter (fun view -> String.Equals(view.Schema, dbName, StringComparison.OrdinalIgnoreCase))
            |> List.filter (fun view -> likeFilter likeOpt view.Name)
            |> List.map (fun view ->
                [ Some view.Name
                  None
                  None
                  None
                  None
                  None
                  None
                  None
                  None
                  None
                  None
                  (view.Created |> Option.bind (truncateToSecond >> VDateTime >> Value.toText))
                  None
                  None
                  None
                  None
                  Some ""
                  Some "VIEW" ])

        let rows = (tableRows @ viewRows) |> List.sortBy List.head

        Ok(
            [ "Name"
              "Engine"
              "Version"
              "Row_format"
              "Rows"
              "Avg_row_length"
              "Data_length"
              "Max_data_length"
              "Index_length"
              "Data_free"
              "Auto_increment"
              "Create_time"
              "Update_time"
              "Check_time"
              "Collation"
              "Checksum"
              "Create_options"
              "Comment" ],
            rows
        )

/// `SHOW ENGINES` / `SHOW STORAGE ENGINES` — the `ENGINES` view's row under
/// `SHOW`'s labels.
let showEngines () : ShowResult =
    Ok(
        [ "Engine"; "Support"; "Comment"; "Transactions"; "XA"; "Savepoints" ],
        enginesRows |> List.map (fun r -> r |> Array.toList |> List.map Value.toText)
    )

let showPlugins () : ShowResult =
    let rows =
        plugins
        |> List.map (fun plugin ->
            [ Some plugin.Name; Some plugin.Status; Some plugin.PluginType; plugin.Library; Some plugin.License ])

    Ok([ "Name"; "Status"; "Type"; "Library"; "License" ], rows)

/// `SHOW CHARACTER SET` / `SHOW CHARSET [LIKE 'pattern']`.
let showCharacterSet (likeOpt: string option) : ShowResult =
    let rows =
        characterSetsRows
        |> List.filter (fun row ->
            match Array.tryHead row with
            | Some(VString name) -> likeFilter likeOpt name
            | _ -> true)
        |> List.map (fun row ->
            // The catalog table orders the description after the collation.
            match row |> Array.toList |> List.map Value.toText with
            | [ charset; collation; description; maximumLength ] -> [ charset; description; collation; maximumLength ]
            | other -> other)

    Ok([ "Charset"; "Description"; "Default collation"; "Maxlen" ], rows)

/// `SHOW [FULL] PROCESSLIST` — the registry's rows under `SHOW`'s labels;
/// the non-FULL form truncates `Info` to 100 chars like real MySQL.
let showProcesslist (full: bool) : ShowResult =
    let rows =
        visibleProcesses ()
        |> List.map (fun p ->
            let info =
                p.Info
                |> Option.map (fun q -> if not full && q.Length > 100 then q.Substring(0, 100) else q)

            [ Some(string p.Id)
              Some p.User
              Some p.Host
              p.Db
              Some p.Command
              Some(string (int (DateTime.Now - p.StateSince).TotalSeconds))
              Some p.State
              info ])

    Ok([ "Id"; "User"; "Host"; "db"; "Command"; "Time"; "State"; "Info" ], rows)

type ConnectionStatus =
    { CompressionAlgorithm: string option
      CompressionLevel: int
      BytesReceived: int64
      BytesSent: int64
      SslCipher: string option
      SslVersion: string option
      AuthenticationRsaPublicKeys: Map<Authentication.Plugin, string> }

let showStatus (isGlobal: bool) (sessionCounters: StatusCounters) schedulerEnabled (connection: ConnectionStatus) (likeOpt: string option) : ShowResult =
    let statusCounters = if isGlobal then processStatusCounters else sessionCounters

    let compressionRows =
        if isGlobal then
            []
        else
            [ "Compression", if connection.CompressionAlgorithm.IsSome then "ON" else "OFF"
              "Compression_algorithm", connection.CompressionAlgorithm |> Option.defaultValue "uncompressed"
              "Compression_level", string connection.CompressionLevel ]

    let rows =
        [ "Bytes_received", string (if isGlobal then wireBytesReceived.Value else connection.BytesReceived)
          "Bytes_sent", string (if isGlobal then wireBytesSent.Value else connection.BytesSent)
          "Ssl_cipher", connection.SslCipher |> Option.defaultValue ""
          "Ssl_version", connection.SslVersion |> Option.defaultValue ""
          "Caching_sha2_password_rsa_public_key",
          connection.AuthenticationRsaPublicKeys
          |> Map.tryFind Authentication.CachingSha2Password
          |> Option.defaultValue ""
          "Rsa_public_key",
          connection.AuthenticationRsaPublicKeys
          |> Map.tryFind Authentication.Sha256Password
          |> Option.defaultValue ""
          "Questions", string statusCounters.Questions
          "Slow_queries", string statusCounters.SlowQueries
          "Connections", string connectionAttempts.Value
          "Aborted_connects", string abortedConnections.Value
          "Aborted_clients", string abortedClients.Value
          "Max_used_connections", string maxUsedConnections.Value
          "Threads_connected", string (connectedThreads ())
          "Threads_running", string (runningThreads schedulerEnabled)
          "Uptime", string (int (DateTime.Now - serverStartedAt).TotalSeconds)
          "Uptime_since_flush_status", string (uptimeSinceStatusFlush ()) ]
        @ compressionRows
        @ (reportedCommandNames |> List.map (fun name -> name, string (statusCounters.CommandCount name)))
        |> List.filter (fun (name, _) -> likeFilter likeOpt name)
        |> List.map (fun (name, value) -> [ Some name; Some value ])

    Ok([ "Variable_name"; "Value" ], rows)

/// `SHOW TRIGGERS [FROM db]` — headers and row shape exactly MySQL 8.4.11's
/// (write-probed), rows off the `mysql.triggers` catalog for `dbName`.
let showTriggers (catalog: Catalog) (dbName: string) (likeOpt: string option) : ShowResult =
    if dbName.ToLowerInvariant() <> "information_schema" && not (Map.containsKey dbName catalog) then
        Error(1049, sprintf "Unknown database '%s'" dbName)
    else
        let rows =
            triggerCatalogRows catalog
            |> List.filter (fun trigger -> String.Equals(trigger.Schema, dbName, StringComparison.OrdinalIgnoreCase))
            // LIKE matches the subject table, not the trigger name.
            |> List.filter (fun trigger -> likeFilter likeOpt trigger.Table)
            |> List.filter (fun trigger -> viewerHasPrivilege "TRIGGER" (Fsdb.Auth.OnTable(trigger.Schema, trigger.Table)))
            |> List.map (fun trigger ->
                [ Some trigger.Name; Some trigger.Event; Some trigger.Table; Some trigger.Body; Some trigger.Timing
                  Some(triggerCreatedText trigger); Some trigger.SqlMode; Some trigger.Definer
                  Some trigger.CharacterSetClient; Some trigger.CollationConnection; Some trigger.DatabaseCollation ])

        Ok(
            [ "Trigger"; "Event"; "Table"; "Statement"; "Timing"; "Created"; "sql_mode"; "Definer"
              "character_set_client"; "collation_connection"; "Database Collation" ],
            rows
        )

let showEvents (catalog: Catalog) (dbName: string option) (likeOpt: string option) : ShowResult =
    match dbName with
    | Some db when db.ToLowerInvariant() <> "information_schema" && not (Map.containsKey db catalog) ->
        Error(1049, sprintf "Unknown database '%s'" db)
    | _ ->
        let dateText = Option.bind (VDateTime >> toText)

        let rows =
            eventCatalogEntries catalog
            |> List.filter (fun event -> dbName |> Option.forall (eqI event.Schema) && likeFilter likeOpt event.Name)
            |> List.filter (fun event -> viewerHasPrivilege "EVENT" (Fsdb.Auth.OnDb event.Schema))
            |> List.map (fun event ->
                let eventType, intervalValue, intervalField = eventScheduleFields event

                [ Some event.Schema
                  Some event.Name
                  Some event.Definer
                  Some event.TimeZone
                  Some eventType
                  dateText event.ExecuteAt
                  intervalValue
                  intervalField
                  dateText event.Starts
                  dateText event.Ends
                  Some(Fsdb.Sql.Event.statusText event.Status)
                  Some(string event.Originator)
                  Some event.CharacterSetClient
                  Some event.CollationConnection
                  Some event.DatabaseCollation ])

        Ok(
            [ "Db"; "Name"; "Definer"; "Time zone"; "Type"; "Execute at"; "Interval value"; "Interval field"
              "Starts"; "Ends"; "Status"; "Originator"; "character_set_client"; "collation_connection"
              "Database Collation" ],
            rows
        )

/// `SHOW PROCEDURE STATUS` / `SHOW FUNCTION STATUS [LIKE ...]`.
let showRoutineStatus (catalog: Catalog) kind (likeOpt: string option) : ShowResult =
    let dateText = Option.bind (VDateTime >> toText)

    let rows =
        routineEntries catalog
        |> List.map fst
        |> List.filter (fun routine ->
            String.Equals(routine.Kind, kind, StringComparison.OrdinalIgnoreCase) && likeFilter likeOpt routine.Name)
        |> List.map (fun routine ->
            [ Some routine.Schema; Some routine.Name; Some routine.Kind; Some "SQL"; Some routine.Definer
              dateText routine.Modified; dateText routine.Created; Some routine.SecurityType; Some routine.Comment; Some "utf8mb4"; Some "utf8mb4_0900_ai_ci"
              Some "utf8mb4_0900_ai_ci" ])

    Ok(
        [ "Db"; "Name"; "Type"; "Language"; "Definer"; "Modified"; "Created"; "Security_type"; "Comment"
          "character_set_client"; "collation_connection"; "Database Collation" ],
        rows
    )
