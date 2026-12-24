module internal Fsdb.Sql.SqlText

open System
open Fsdb.Ast
open Fsdb.Value

let columnType =
    let quotedList values = values |> List.map (fun (value: string) -> "'" + value.Replace("'", "''") + "'") |> String.concat ","
    let unsigned enabled = if enabled then " unsigned" else ""

    function
    | TTinyInt value -> "tinyint" + unsigned value
    | TBool -> "tinyint(1)"
    | TSmallInt value -> "smallint" + unsigned value
    | TMediumInt value -> "mediumint" + unsigned value
    | TInt value -> "int" + unsigned value
    | TBigInt value -> "bigint" + unsigned value
    | TBit width -> sprintf "bit(%d)" width
    | TChar length -> sprintf "char(%d)" length
    | TVarchar length -> sprintf "varchar(%d)" length
    | TTinyText -> "tinytext"
    | TText -> "text"
    | TMediumText -> "mediumtext"
    | TLongText -> "longtext"
    | TBinary length -> sprintf "binary(%d)" length
    | TVarBinary length -> sprintf "varbinary(%d)" length
    | TTinyBlob -> "tinyblob"
    | TBlob -> "blob"
    | TMediumBlob -> "mediumblob"
    | TLongBlob -> "longblob"
    | TEnum values -> sprintf "enum(%s)" (quotedList values)
    | TSet values -> sprintf "set(%s)" (quotedList values)
    | TDecimal(precision, scale, isUnsigned) ->
        sprintf "decimal(%d,%d)%s" precision scale (unsigned isUnsigned)
    | TDouble value -> "double" + unsigned value
    | TFloat value -> "float" + unsigned value
    | TDate -> "date"
    | TDateTime precision -> if precision > 0 then sprintf "datetime(%d)" precision else "datetime"
    | TTimestamp precision -> if precision > 0 then sprintf "timestamp(%d)" precision else "timestamp"
    | TTime precision -> if precision > 0 then sprintf "time(%d)" precision else "time"
    | TYear -> "year"
    | TJson -> "json"
    | TGeometry GeometryCollection -> "geomcollection"
    | TGeometry kind -> geometryTypeName kind |> _.ToLowerInvariant()
    | TVector dimensions -> sprintf "vector(%d)" dimensions

let private operatorText =
    function
    | And -> "and"
    | Or -> "or"
    | Xor -> "xor"
    | Eq -> "="
    | Neq -> "<>"
    | Lt -> "<"
    | Lte -> "<="
    | Gt -> ">"
    | Gte -> ">="
    | Add -> "+"
    | Sub
    | SignedSub -> "-"
    | Mul -> "*"
    | Div -> "/"
    | IntDiv -> "DIV"
    | NullSafeEq -> "<=>"

let private literal =
    function
    | VNull -> "NULL"
    | VBinaryLiteral bytes -> "X'" + Convert.ToHexString bytes + "'"
    | VBytes bytes -> "_binary X'" + Convert.ToHexString bytes + "'"
    | VString value -> "'" + value.Replace("\\", "\\\\").Replace("'", "\\'") + "'"
    | value ->
        let text = value |> toText |> Option.defaultValue "NULL"
        let negative =
            match value with
            | VInt number -> number < 0L
            | VDecimal number -> number < 0M
            | VDouble number -> number < 0.0
            | _ -> false

        if negative then "-(" + text[1..] + ")" else text

type ViewRenderOptions =
    { DefaultSchema: string
      IncludeSchema: bool
      RelationColumns: string -> string -> string list option }

type private Source =
    { Qualifier: string
      Reference: string
      Columns: string list }

type private ViewContext =
    { Sources: Source list
      OuterSources: Source list list
      Ctes: (string * string list) list }

let private sameName (left: string) (right: string) = String.Equals(left, right, StringComparison.OrdinalIgnoreCase)
/// Quotes one identifier, preserving embedded backticks.
let quoteIdentifier (value: string) = "`" + value.Replace("`", "``") + "`"
let private identifiers (values: string list) = values |> List.map quoteIdentifier |> String.concat ","

/// Quotes components whose spelling would otherwise be mistaken for qualification.
let objectName database (name: string) =
    let render (value: string) =
        if value.Contains('.') || value.Contains('`') || value.Contains('"') || value.Trim() <> value then quoteIdentifier value
        else value
    let prefix = database |> Option.map (fun schema -> render schema + ".") |> Option.defaultValue ""
    prefix + render name

let unquoteIdentifier (value: string) =
    let text = value.Trim()
    if text.Length >= 2 && (text.[0] = '`' || text.[0] = '"') && text.[text.Length - 1] = text.[0] then
        let quote = string text.[0]
        text.Substring(1, text.Length - 2).Replace(quote + quote, quote)
    else text

/// Separators inside quoted components are part of the identifier.
let splitObjectName defaultDatabase (name: string) =
    let rec components start index quote parts =
        if index = name.Length then List.rev (name.Substring(start) :: parts)
        else
            let current = name.[index]
            match quote with
            | Some delimiter when current = delimiter ->
                if index + 1 < name.Length && name.[index + 1] = delimiter then
                    components start (index + 2) quote parts
                else components start (index + 1) None parts
            | Some _ -> components start (index + 1) quote parts
            | None when current = '`' || current = '"' -> components start (index + 1) (Some current) parts
            | None when current = '.' -> components (index + 1) (index + 1) None (name.Substring(start, index - start) :: parts)
            | None -> components start (index + 1) None parts
    match components 0 0 None [] with
    | [ database; table ] -> unquoteIdentifier database, unquoteIdentifier table
    | _ -> defaultDatabase, unquoteIdentifier name

let private directionSuffix =
    function
    | Asc -> ""
    | Desc -> " desc"

let private expressionName (expr: Expr) (text: string) =
    match expr with
    | Col name
    | QualifiedCol(_, name) -> name
    | _ -> text

let private trySource (qualifier: string) (sources: Source list) =
    sources |> List.tryFind (fun source -> sameName source.Qualifier qualifier)

let private tryNamedSource qualifier (context: ViewContext) =
    context.Sources :: context.OuterSources
    |> List.tryPick (trySource qualifier)

let private tryColumnSource (name: string) (context: ViewContext) =
    context.Sources :: context.OuterSources
    |> List.tryPick (fun sources ->
        match sources |> List.filter (fun source -> source.Columns |> List.exists (sameName name)) with
        | [ source ] -> Some source
        | _ -> None)

let private tryCte (name: string) (context: ViewContext) =
    context.Ctes
    |> List.tryPick (fun (candidate, columns) -> if sameName candidate name then Some columns else None)

let private nestedContext (context: ViewContext) =
    { context with
        Sources = []
        OuterSources = context.Sources :: context.OuterSources }

let private jsonString (value: string) = "'" + value.Replace("\\", "\\\\").Replace("'", "\\'") + "'"

/// Malformed Unicode bytes accepted as quoted client text cannot use hex syntax.
let introducedLiteralWith quote charset value =
    let bytes =
        match value with
        | VString text -> Fsdb.Charset.encode charset text
        | VEncodedString(_, bytes) -> bytes
        | _ -> tryRawBytes value |> Option.defaultValue [||]
    match Fsdb.Charset.tryInvalidUnicodeByteOffset charset bytes with
    | Some _ -> "_" + charset + quote (System.Text.Encoding.UTF8.GetString bytes)
    | None -> sprintf "_%s X'%s'" charset (Convert.ToHexString bytes)

let rec private renderViewExpression (options: ViewRenderOptions) (context: ViewContext) (expr: Expr) : string =
    let render = renderViewExpression options context

    match expr with
    | ApproximateLiteral(_, spelling) -> spelling
    | Lit value | ConnectionLiteral(value, _) -> literal value
    | IntroducedLiteral(value, charset, _) -> introducedLiteralWith (VString >> literal) charset value
    | Placeholder _ -> "?"
    | UserVariable variable -> variable.Sql
    | SystemVariable(scope, name) ->
        "@@"
        + (scope |> Option.map (fun value -> value.ToLowerInvariant() + ".") |> Option.defaultValue "")
        + name
    | AssignUserVariable(variable, value) -> sprintf "%s := %s" variable.Sql (render value)
    | Col name ->
        tryColumnSource name context
        |> Option.map (fun source -> sprintf "%s.%s" source.Reference (quoteIdentifier name))
        |> Option.defaultWith (fun () -> quoteIdentifier name)
    | QualifiedCol(table, column) ->
        let qualifier = tryNamedSource table context |> Option.map _.Reference |> Option.defaultWith (fun () -> quoteIdentifier table)
        sprintf "%s.%s" qualifier (quoteIdentifier column)
    | Row values -> sprintf "(%s)" (values |> List.map render |> String.concat ",")
    | BinOp(operator, left, right) -> sprintf "(%s %s %s)" (render left) (operatorText operator) (render right)
    | RuntimeExpression value -> render value
    | Neg value -> sprintf "-(%s)" (render value)
    | Not value -> sprintf "(not(%s))" (render value)
    | IsNull value -> sprintf "(%s is null)" (render value)
    | IsNotNull value -> sprintf "(%s is not null)" (render value)
    | IsTrue value -> sprintf "(%s is true)" (render value)
    | IsFalse value -> sprintf "(%s is false)" (render value)
    | Like(value, pattern, caseSensitive, escape) ->
        let binary = if caseSensitive then " binary" else ""
        let escapeText = escape |> Option.map (fun value -> " escape " + jsonString (string value)) |> Option.defaultValue ""
        sprintf "(%s like%s %s%s)" (render value) binary (render pattern) escapeText
    | Regexp(value, pattern) -> sprintf "(%s regexp %s)" (render value) (render pattern)
    | In(value, candidates) -> sprintf "(%s in (%s))" (render value) (candidates |> List.map render |> String.concat ",")
    | InSubquery(value, select) ->
        let sql, _ = renderSelect options (nestedContext context) select
        sprintf "(%s in (%s))" (render value) sql
    | Between(value, lower, upper) -> sprintf "(%s between %s and %s)" (render value) (render lower) (render upper)
    | FuncCall(name, [ Cast(value, TChar length) ]) when name.Equals("WEIGHT_STRING", StringComparison.OrdinalIgnoreCase) ->
        sprintf "weight_string(%s as char(%d))" (render value) length
    | FuncCall(name, [ Cast(value, TBinary length) ]) when name.Equals("WEIGHT_STRING", StringComparison.OrdinalIgnoreCase) ->
        sprintf "weight_string(%s as binary(%d))" (render value) length
    | FuncCall(name, arguments) ->
        sprintf "%s(%s)" (name.ToLowerInvariant()) (arguments |> List.map render |> String.concat ",")
    | MatchAgainst(columns, query, mode) ->
        let columnText (column: MatchColumn) =
            column.Qualifier
            |> Option.map (fun qualifier -> render (QualifiedCol(qualifier, column.Name)))
            |> Option.defaultWith (fun () -> render (Col column.Name))

        let modeText =
            match mode with
            | NaturalLanguage -> ""
            | BooleanMode -> " in boolean mode"
            | QueryExpansion -> " with query expansion"

        sprintf "match (%s) against (%s%s)" (columns |> List.map columnText |> String.concat ",") (render query) modeText
    | WindowOver(window, over) -> sprintf "%s over %s" (renderWindowFunction options context window) (renderOverClause options context over)
    | Distinct value -> "distinct " + render value
    | OrderBy(value, direction) -> render value + directionSuffix direction
    | Cast(value, TBigInt true) -> sprintf "cast(%s as unsigned)" (render value)
    | Cast(value, TBigInt false) -> sprintf "cast(%s as signed)" (render value)
    | Cast(value, target) -> sprintf "cast(%s as %s)" (render value) (columnType target)
    | CastCharset(value, length, charset) ->
        let width = length |> Option.map (sprintf "(%d)") |> Option.defaultValue ""
        sprintf "cast(%s as char%s character set %s)" (render value) width charset
    | CastCharAlias(value, length, alias) ->
        sprintf "cast(%s as %s)" (render value) (CharCastAlias.target length alias)
    | CastCharTarget(value, length, modifiers) ->
        let width = length |> Option.map (sprintf "(%d)") |> Option.defaultValue ""
        sprintf "cast(%s as char%s%s)" (render value) width (CharCastModifier.renderSuffix modifiers)
    | CastAsBinary(value, length) ->
        let width = length |> Option.map (sprintf "(%d)") |> Option.defaultValue ""
        sprintf "cast(%s as binary%s)" (render value) width
    | BinaryCast value -> sprintf "binary (%s)" (render value)
    | Collate(value, collation) -> sprintf "(%s collate %s)" (render value) collation
    | Star qualifier -> (qualifier |> Option.map (quoteIdentifier >> fun value -> value + ".") |> Option.defaultValue "") + "*"
    | Exists select ->
        let sql, _ = renderSelectOrUnion options (nestedContext context) (SelectStmt.expressionQuery select)
        sprintf "exists(%s)" sql
    | Subquery select ->
        let sql, _ = renderSelect options (nestedContext context) select
        sprintf "(%s)" sql
    | QuantifiedComparison(left, operator, quantifier, select) ->
        let sql, _ = renderSelect options (nestedContext context) select
        let quantifierText = if quantifier = Any then "any" else "all"
        sprintf "(%s %s %s (%s))" (render left) (operatorText operator) quantifierText sql
    | Case(subject, branches, fallback) ->
        let subjectText = subject |> Option.map (render >> sprintf " %s") |> Option.defaultValue ""

        let branchText =
            branches
            |> List.map (fun (condition, result) -> sprintf " when %s then %s" (render condition) (render result))
            |> String.concat ""

        let fallbackText = fallback |> Option.map (render >> sprintf " else %s") |> Option.defaultValue ""
        sprintf "(case%s%s%s end)" subjectText branchText fallbackText

and private renderWindowFunction (options: ViewRenderOptions) (context: ViewContext) (window: WindowFn) : string =
    let render = renderViewExpression options context
    let arguments = List.map render >> String.concat ","

    match window with
    | WinRowNumber -> "row_number()"
    | WinRank false -> "rank()"
    | WinRank true -> "dense_rank()"
    | WinPercentRank -> "percent_rank()"
    | WinCumeDist -> "cume_dist()"
    | WinNTile buckets -> sprintf "ntile(%s)" (render buckets)
    | WinLagLead(lead, value, offset, fallback) ->
        [ Some(render value); Option.map render offset; Option.map render fallback ]
        |> List.choose id
        |> String.concat ","
        |> sprintf "%s(%s)" (if lead then "lead" else "lag")
    | WinFirstValue value -> sprintf "first_value(%s)" (render value)
    | WinLastValue value -> sprintf "last_value(%s)" (render value)
    | WinNthValue(value, index) -> sprintf "nth_value(%s,%s)" (render value) (render index)
    | WinAggregate(name, values) -> sprintf "%s(%s)" (name.ToLowerInvariant()) (arguments values)

and private renderOverClause (options: ViewRenderOptions) (context: ViewContext) (over: OverClause) : string =
    match over with
    | OverName name -> quoteIdentifier name
    | OverSpec spec -> sprintf "(%s)" (renderWindowSpec options context spec)

and private renderWindowSpec (options: ViewRenderOptions) (context: ViewContext) (spec: WindowSpec) : string =
    let render = renderViewExpression options context

    let frameBound =
        function
        | UnboundedPreceding -> "unbounded preceding"
        | BoundPreceding value -> render value + " preceding"
        | CurrentRow -> "current row"
        | BoundFollowing value -> render value + " following"
        | UnboundedFollowing -> "unbounded following"

    [ spec.Inherit |> Option.map quoteIdentifier
      if spec.PartitionBy.IsEmpty then None else Some("partition by " + (spec.PartitionBy |> List.map render |> String.concat ","))
      if spec.OrderBy.IsEmpty then None else Some("order by " + (spec.OrderBy |> List.map (fun (value, direction) -> render value + directionSuffix direction) |> String.concat ","))
      spec.Frame
      |> Option.map (fun frame ->
          let unitText = if frame.Unit = FrameRows then "rows" else "range"
          sprintf "%s between %s and %s" unitText (frameBound frame.Start) (frameBound frame.End)) ]
    |> List.choose id
    |> String.concat " "

and private renderJsonColumns (_options: ViewRenderOptions) (_context: ViewContext) (columns: JsonTableColumn list) : string =
    let actionText =
        function
        | JsonNull -> "null"
        | JsonDefault value -> "default " + literal value
        | JsonError -> "error"

    let rec renderColumn =
        function
        | ForOrdinality name -> sprintf "%s for ordinality" (quoteIdentifier name)
        | PathColumn(name, target, path, onEmpty, onError) ->
            sprintf
                "%s %s path %s %s on empty %s on error"
                (quoteIdentifier name)
                (columnType target)
                (jsonString path)
                (actionText onEmpty)
                (actionText onError)
        | ExistsColumn(name, target, path) ->
            sprintf "%s %s exists path %s" (quoteIdentifier name) (columnType target) (jsonString path)
        | NestedColumns(path, nested) ->
            sprintf "nested path %s columns (%s)" (jsonString path) (nested |> List.map renderColumn |> String.concat ",")

    columns |> List.map renderColumn |> String.concat ","

and private renderFromItem (options: ViewRenderOptions) (context: ViewContext) (item: FromItem) : string * Source list =
    match item with
    | FromJoinGroup(source, joins) -> renderJoinChain options { context with Sources = [] } source joins
    | FromTable table ->
        let cteColumns =
            if table.Database.IsNone then tryCte table.Table context else None

        let schema = table.Database |> Option.defaultValue options.DefaultSchema
        let columns = cteColumns |> Option.orElseWith (fun () -> options.RelationColumns schema table.Table) |> Option.defaultValue []
        let qualifier = table.Alias |> Option.defaultValue table.Table

        let tableText =
            match cteColumns, options.IncludeSchema, table.Database with
            | Some _, _, _ -> quoteIdentifier table.Table
            | None, true, _ -> sprintf "%s.%s" (quoteIdentifier schema) (quoteIdentifier table.Table)
            | None, false, Some explicitSchema when not (sameName explicitSchema options.DefaultSchema) ->
                sprintf "%s.%s" (quoteIdentifier explicitSchema) (quoteIdentifier table.Table)
            | _ -> quoteIdentifier table.Table

        let aliasText = table.Alias |> Option.map (fun alias -> " " + quoteIdentifier alias) |> Option.defaultValue ""

        let partitionText =
            if table.Partitions.IsEmpty then "" else sprintf " partition (%s)" (identifiers table.Partitions)

        let hintText =
            table.IndexHints
            |> List.map (fun hint ->
                let kind =
                    match hint.Kind with
                    | UseIndex -> "use"
                    | ForceIndex -> "force"
                    | IgnoreIndex -> "ignore"
                let scope =
                    match hint.Scope with
                    | None -> ""
                    | Some IndexJoin -> " for join"
                    | Some IndexOrderBy -> " for order by"
                    | Some IndexGroupBy -> " for group by"
                sprintf " %s index%s (%s)" kind scope (identifiers hint.Indexes))
            |> String.concat ""

        tableText + partitionText + aliasText + hintText,
        [ { Qualifier = qualifier
            Reference = table.Alias |> Option.map quoteIdentifier |> Option.defaultValue tableText
            Columns = columns } ]
    | FromSubquery(query, alias) ->
        let sql, columns = renderSelectOrUnion options (nestedContext context) query
        sprintf "(%s) %s" sql (quoteIdentifier alias),
        [ { Qualifier = alias
            Reference = quoteIdentifier alias
            Columns = columns } ]
    | FromLateral(query, alias) ->
        let sql, columns = renderSelectOrUnion options (nestedContext context) query
        sprintf "lateral (%s) %s" sql (quoteIdentifier alias),
        [ { Qualifier = alias
            Reference = quoteIdentifier alias
            Columns = columns } ]
    | FromJsonTable(source, path, columns, alias) ->
        let sql =
            sprintf
                "json_table(%s,%s columns (%s)) %s"
                (renderViewExpression options context source)
                (jsonString path)
                (renderJsonColumns options context columns)
                (quoteIdentifier alias)

        sql,
        [ { Qualifier = alias
            Reference = quoteIdentifier alias
            Columns = JsonTableColumn.names columns } ]

and private renderJoinChain options context source sourceJoins =
    let sourceSql, firstSources = renderFromItem options context source

    let sources, joins =
        sourceJoins
        |> List.fold
            (fun (sources, rendered) join ->
                let joinContext = { context with Sources = sources }
                let tableSql, rightSources = renderFromItem options joinContext join.Table

                let joinText =
                    match join.Kind with
                    | InnerJoin -> "join"
                    | StraightJoin -> "straight_join"
                    | LeftJoin -> "left join"
                    | RightJoin -> "right join"
                    | CrossJoin -> "cross join"
                    | NaturalJoin -> "natural join"
                    | NaturalLeftJoin -> "natural left join"
                    | NaturalRightJoin -> "natural right join"

                let condition =
                    if not join.Using.IsEmpty then
                        sprintf " using (%s)" (identifiers join.Using)
                    else
                        match join.Kind with
                        | CrossJoin
                        | NaturalJoin
                        | NaturalLeftJoin
                        | NaturalRightJoin -> ""
                        | _ -> sprintf " on(%s)" (renderViewExpression options { joinContext with Sources = sources @ rightSources } join.On)

                sources @ rightSources, rendered @ [ sprintf "%s %s%s" joinText tableSql condition ])
            (firstSources, [])

    let joined =
        match joins with
        | [] -> sourceSql
        | _ -> sprintf "(%s %s)" sourceSql (String.concat " " joins)

    joined, sources

and private renderProjection (options: ViewRenderOptions) (context: ViewContext) (({ Expression = expr; Alias = alias } as projection): Projection) : string * string =
    let rendered = renderViewExpression options context expr

    match expr, alias with
    | Star _, None -> rendered, "*"
    | _ ->
        let name = Projection.name (fun expression -> expressionName expression rendered) projection
        rendered + " AS " + quoteIdentifier name, name

and private expandProjections (context: ViewContext) (projections: Projection list) : Projection list =
    let expand qualifier =
        let sources =
            match qualifier with
            | None -> context.Sources
            | Some value -> trySource value context.Sources |> Option.toList

        sources
        |> List.collect (fun source -> source.Columns |> List.map (fun column -> Projection.create (QualifiedCol(source.Qualifier, column)) None))

    projections
    |> List.collect (fun projection ->
        match projection with
        | { Expression = Star qualifier } ->
            match expand qualifier with
            | [] -> [ projection ]
            | expanded -> expanded
        | _ -> [ projection ])

and private renderOrderKeys (options: ViewRenderOptions) (context: ViewContext) (orderBy: OrderKey list) : string =
    orderBy
    |> List.map (fun (value, direction) -> renderViewExpression options context value + directionSuffix direction)
    |> String.concat ","

and private renderLimit (options: ViewRenderOptions) (context: ViewContext) (limit: Expr option) (offset: Expr option) : string =
    match limit, offset with
    | None, _ -> ""
    | Some count, None -> " limit " + renderViewExpression options context count
    | Some count, Some skipped ->
        sprintf " limit %s,%s" (renderViewExpression options context skipped) (renderViewExpression options context count)

and private renderLocking (locking: LockingRead list) : string =
    let renderOne clause =
        let strength = if clause.Strength = UpdateLock then "for update" else "for share"
        let tables = if clause.Tables.IsEmpty then "" else " of " + identifiers clause.Tables

        let wait =
            match clause.Wait with
            | WaitForLocks -> ""
            | NoWait -> " nowait"
            | SkipLocked -> " skip locked"

        strength + tables + wait

    locking |> List.map renderOne |> String.concat " "

and private renderSelect (options: ViewRenderOptions) (parentContext: ViewContext) (select: SelectStmt) : string * string list =
    let cteContext, cteText =
        select.Ctes
        |> List.fold
            (fun (context, rendered) cte ->
                let provisionalColumns =
                    if cte.CteColumns.IsEmpty then
                        match cte.Body with
                        | PlainSelect body ->
                            body.Projections
                            |> List.map (Projection.name (fun expr -> expressionName expr (renderViewExpression options context expr)))
                        | UnionSelect(first, _, _, _, _) ->
                            first.Projections
                            |> List.map (Projection.name (fun expr -> expressionName expr (renderViewExpression options context expr)))
                    else
                        cte.CteColumns

                let bodyContext: ViewContext =
                    if cte.Recursive then
                        { context with
                            Ctes = context.Ctes @ [ cte.CteName, provisionalColumns ] }
                    else
                        context

                let bodySql, inferredColumns = renderSelectOrUnion options bodyContext cte.Body
                let columns = if cte.CteColumns.IsEmpty then inferredColumns else cte.CteColumns
                let heading = if cte.CteColumns.IsEmpty then "" else sprintf " (%s)" (identifiers cte.CteColumns)
                let sql = sprintf "%s%s as (%s)" (quoteIdentifier cte.CteName) heading bodySql

                { context with
                    Ctes = context.Ctes @ [ cte.CteName, columns ] },
                rendered @ [ sql ])
            (parentContext, [])

    let context, fromText =
        match select.From with
        | None -> { cteContext with Sources = [] }, ""
        | Some source ->
            let joined, sources = renderJoinChain options cteContext source select.Joins
            { cteContext with Sources = sources }, " from " + joined

    let columnsOf qualifier =
        trySource qualifier context.Sources |> Option.map _.Columns |> Option.defaultValue []
    let logicalColumns = FromItem.logicalSelectColumns columnsOf select
    let projections =
        select.Projections
        |> List.collect (function
            | { Expression = Star None } as projection ->
                match logicalColumns with
                | Ok (_ :: _ as columns) -> columns |> List.map (fun column -> Projection.create column.Expression (Some column.Name))
                | _ -> expandProjections context [ projection ]
            | projection -> expandProjections context [ projection ])
    let projectionText, outputNames = projections |> List.map (renderProjection options context) |> List.unzip

    let modifiers =
        [ if select.Distinct then Some "distinct" else None
          if select.CalculateFoundRows then Some "sql_calc_found_rows" else None
          if select.StraightJoin then Some "straight_join" else None ]
        |> List.choose id
        |> String.concat " "

    let selectPrefix = if modifiers = "" then "select " else "select " + modifiers + " "

    let intoText =
        match select.IntoFile with
        | Some(Dumpfile fileName) -> " into dumpfile " + jsonString fileName
        | Some(Outfile(fileName, export)) ->
            let charset = export.CharacterSet |> Option.map (fun value -> " character set " + quoteIdentifier value) |> Option.defaultValue ""
            let enclosed =
                export.EnclosedBy
                |> Option.map (fun value ->
                    " " + (if export.OptionallyEnclosed then "optionally " else "") + "enclosed by " + jsonString value)
                |> Option.defaultValue ""
            let escaped =
                export.Escape
                |> Option.map (fun value -> " escaped by " + jsonString value)
                |> Option.defaultValue " escaped by ''"

            " into outfile "
            + jsonString fileName
            + charset
            + " fields terminated by "
            + jsonString export.FieldTerminator
            + enclosed
            + escaped
            + " lines starting by "
            + jsonString export.LinePrefix
            + " terminated by "
            + jsonString export.LineTerminator
        | None when not select.IntoVariables.IsEmpty ->
            " into " + (select.IntoVariables |> List.map _.Sql |> String.concat ",")
        | None -> ""
    let whereText = select.Where |> Option.map (renderViewExpression options context >> fun value -> " where " + value) |> Option.defaultValue ""

    let groupText =
        if select.GroupBy.IsEmpty then
            ""
        else
            " group by "
            + (select.GroupBy |> List.map (renderViewExpression options context) |> String.concat ",")
            + (if select.Rollup then " with rollup" else "")

    let havingText = select.Having |> Option.map (renderViewExpression options context >> fun value -> " having " + value) |> Option.defaultValue ""

    let windowText =
        if select.Windows.IsEmpty then
            ""
        else
            " window "
            + (select.Windows
               |> List.map (fun (name, spec) -> sprintf "%s as (%s)" (quoteIdentifier name) (renderWindowSpec options context spec))
               |> String.concat ",")

    let orderText = if select.OrderBy.IsEmpty then "" else " order by " + renderOrderKeys options context select.OrderBy
    let lockingText = if select.Locking.IsEmpty then "" else " " + renderLocking select.Locking

    let ctes =
        match cteText with
        | [] -> ""
        | values -> "with " + (if select.Ctes |> List.exists _.Recursive then "recursive " else "") + String.concat "," values + " "

    ctes
    + selectPrefix
    + String.concat "," projectionText
    + intoText
    + fromText
    + whereText
    + groupText
    + havingText
    + windowText
    + orderText
    + renderLimit options context select.Limit select.Offset
    + lockingText,
    outputNames

and private renderSelectOrUnion (options: ViewRenderOptions) (context: ViewContext) (query: SelectOrUnion) : string * string list =
    match query with
    | PlainSelect select -> renderSelect options context select
    | UnionSelect(first, rest, orderBy, limit, offset) ->
        let renderBranch select =
            let query = SelectStmt.expressionQuery select
            let sql, columns = renderSelectOrUnion options context query
            match query with
            | PlainSelect branch when branch.OrderBy.IsEmpty && branch.Limit.IsNone && branch.Offset.IsNone -> sql, columns
            | _ -> "(" + sql + ")", columns

        let firstSql, outputNames = renderBranch first

        let restSql =
            rest
            |> List.map (fun (operator, select) ->
                let operatorText =
                    match operator with
                    | OpUnion false -> "union"
                    | OpUnion true -> "union all"
                    | OpIntersect false -> "intersect"
                    | OpIntersect true -> "intersect all"
                    | OpExcept false -> "except"
                    | OpExcept true -> "except all"

                let sql, _ = renderBranch select
                operatorText + " " + sql)

        let orderContext =
            { context with
                Sources = [] }

        let orderText = if orderBy.IsEmpty then "" else " order by " + renderOrderKeys options orderContext orderBy

        String.concat " " (firstSql :: restSql)
        + orderText
        + renderLimit options orderContext limit offset,
        outputNames

let private emptyContext =
    { Sources = []
      OuterSources = []
      Ctes = [] }

let expression expr =
    renderViewExpression
        { DefaultSchema = ""
          IncludeSchema = false
          RelationColumns = fun _ _ -> None }
        emptyContext
        expr

let expressionInSources options sources expr =
    let context =
        { emptyContext with
            Sources = sources |> List.collect (renderFromItem options emptyContext >> snd) }
    renderViewExpression options context expr

let viewDefinition options =
    function
    | Select select -> renderSelect options emptyContext select |> fst |> Some
    | Union(first, rest, orderBy, limit, offset) ->
        renderSelectOrUnion
            options
            emptyContext
            (UnionSelect(first, rest, orderBy, limit, offset))
        |> fst
        |> Some
    | _ -> None
