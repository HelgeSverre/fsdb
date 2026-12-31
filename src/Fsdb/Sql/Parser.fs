/// FParsec-based SQL parser: raw text in, `Ast.Statement` out.
///
/// Grammar is built from small named parsers composed with combinators.
/// Expression precedence is split across two layers. Numeric and bitwise
/// operators use an `OperatorPrecedenceParser`; the boolean layer (`OR`,
/// `AND`, `NOT`, comparisons, `LIKE`/`IN`/`BETWEEN`) is hand-written because
/// those forms need extra keywords and sub-parses (`BETWEEN lo AND hi`,
/// `IN (list)`) that do not fit the OPP's operator shape.
module Fsdb.Parser

open System
open System.Collections.Generic
open System.Globalization
open FParsec
open Fsdb.Ast
open Fsdb.Sql
open Fsdb.Value
open Fsdb.Temporal

[<Struct>]
type ParserOptions =
    { AnsiQuotes: bool
      IgnoreSpace: bool
      PipesAsConcat: bool
      HighNotPrecedence: bool
      NoUnsignedSubtraction: bool
      RealAsFloat: bool
      NoBackslashEscapes: bool
      LiteralCollation: string option }

let defaultOptions: ParserOptions =
    { AnsiQuotes = false
      IgnoreSpace = false
      PipesAsConcat = false
      HighNotPrecedence = false
      NoUnsignedSubtraction = false
      RealAsFloat = false
      NoBackslashEscapes = false
      LiteralCollation = None }

let private allowsBackslashEscape (options: ParserOptions) delimiter =
    delimiter <> '`'
    && not options.NoBackslashEscapes
    && not (delimiter = '"' && options.AnsiQuotes)

/// Diagnostics raised after recognizing syntax that MySQL rejects semantically.
let trySemanticError (detail: string) =
    match detail.Trim() with
    | message when message.StartsWith("Unknown character set: '", StringComparison.Ordinal) -> Some(1115, message)
    | message when message.StartsWith("Too-big precision ", StringComparison.Ordinal)
                   && message.Contains(" specified for '", StringComparison.Ordinal)
                   && message.Contains(". Maximum is ", StringComparison.Ordinal) ->
        Some(1426, message)
    | message when message.StartsWith("Too big scale ", StringComparison.Ordinal)
                   && message.Contains(" specified for column '", StringComparison.Ordinal) ->
        Some(1425, message)
    | "For float(M,D), double(M,D) or decimal(M,D), M must be >= D (column '')." as message ->
        Some(1427, message)
    | "Display width out of range for column 'cast as char' (max = 4294967295)" as message ->
        Some(1439, message)
    | message when message.StartsWith("Column '", StringComparison.Ordinal)
                   && message.EndsWith("' in field list is ambiguous", StringComparison.Ordinal) ->
        Some(1052, message)
    | message when message.StartsWith("Unknown column '", StringComparison.Ordinal)
                   && message.EndsWith("' in 'field list'", StringComparison.Ordinal) ->
        Some(1054, message)
    | message when message.StartsWith("Duplicate column name '", StringComparison.Ordinal) -> Some(1060, message)
    | message when message.StartsWith("Not unique table/alias: '", StringComparison.Ordinal) -> Some(1066, message)
    | message when message.StartsWith("In definition of view, derived table or common table expression, ", StringComparison.Ordinal) ->
        Some(1353, message)
    | message when message.StartsWith("Incorrect argument (should be Y or N) value: '", StringComparison.Ordinal) ->
        Some(1525, message)
    | "This version of fsdb doesn't yet support 'ENCRYPTION=Y'" as message -> Some(1235, message)
    | "Incorrect arguments to NAME_CONST" as message -> Some(1210, message)
    | "Incorrect parameter count in the call to native function 'NAME_CONST'" as message -> Some(1582, message)
    | message when message.StartsWith("Illegal double '", StringComparison.Ordinal)
                   && message.EndsWith("' value found during parsing", StringComparison.Ordinal) ->
        Some(1367, message)
    | message when
        [ "utf8mb3"; "utf8mb4"; "utf16"; "utf16le"; "utf32"; "sjis"; "cp932"; "big5"; "gbk"; "gb2312"; "euckr"; "ujis"; "gb18030" ]
        |> List.exists (fun charset -> message.StartsWith("Invalid " + charset + " character string: '", StringComparison.Ordinal)) ->
        Some(1300, message)
    | _ -> None

// Ordinary parser backtracking must not reinterpret a rejected native call as a column.
exception private SemanticParseError of string

type private SqlSourcePart = Character | Quoted | OpenParenthesis | CloseParenthesis

let inline private visitSqlSourceParts
    (options: ParserOptions)
    (text: string)
    first
    finish
    ([<InlineIfLambda>] visit: int -> SqlSourcePart -> int -> int -> bool)
    =
    let mutable index = first
    let mutable depth = 0
    let mutable running = true
    while running && index < finish do
        let start = index
        match text.[index] with
        | '\'' | '"' | '`' as delimiter ->
            let backslashEscapes = allowsBackslashEscape options delimiter
            index <- index + 1
            let mutable closed = false
            while index < finish && not closed do
                if backslashEscapes && text.[index] = '\\' then
                    index <- min finish (index + 2)
                elif text.[index] = delimiter && index + 1 < finish && text.[index + 1] = delimiter then
                    index <- index + 2
                elif text.[index] = delimiter then
                    index <- index + 1
                    closed <- true
                else index <- index + 1
            running <- visit depth Quoted start index
        | '#' ->
            while index < finish && text.[index] <> '\r' && text.[index] <> '\n' do index <- index + 1
        | '-' when index + 1 < finish && text.[index + 1] = '-'
                   && (index + 2 = finish || Char.IsWhiteSpace text.[index + 2]) ->
            while index < finish && text.[index] <> '\r' && text.[index] <> '\n' do index <- index + 1
        | '/' when index + 1 < finish && text.[index + 1] = '*' ->
            let closeAt = text.IndexOf("*/", index + 2, StringComparison.Ordinal)
            index <- if closeAt < 0 then finish else min finish (closeAt + 2)
        | '(' ->
            index <- index + 1
            running <- visit depth OpenParenthesis start index
            depth <- depth + 1
        | ')' ->
            index <- index + 1
            depth <- max 0 (depth - 1)
            running <- visit depth CloseParenthesis start index
        | _ ->
            index <- index + 1
            running <- visit depth Character start index

let inline private visitTopLevelCharactersWithOptions
    (options: ParserOptions)
    (text: string)
    ([<InlineIfLambda>] visit: int -> bool)
    : unit =
    visitSqlSourceParts options text 0 text.Length (fun depth part first _ ->
        if depth = 0 && part = Character then visit first else true)

let private topLevelCommaSeparatedWithOptions (options: ParserOptions) rejectEmpty (text: string) : string list * bool =
    let parts = ResizeArray<string>()
    let mutable start = 0
    let mutable hasEmptyPart = false

    let addPart finish =
        let mutable first = start
        let mutable last = finish - 1

        while first <= last && Char.IsWhiteSpace text.[first] do
            first <- first + 1

        while last >= first && Char.IsWhiteSpace text.[last] do
            last <- last - 1

        if first <= last then
            parts.Add(text.Substring(first, last - first + 1))
        else
            hasEmptyPart <- true

    visitTopLevelCharactersWithOptions options text (fun index ->
        if text.[index] = ',' then
            addPart index
            start <- index + 1

        not (rejectEmpty && hasEmptyPart))

    if not (rejectEmpty && hasEmptyPart) then
        addPart text.Length

    List.ofSeq parts, hasEmptyPart

let splitTopLevelCommaSeparatedWithOptions (options: ParserOptions) (text: string) : string list =
    topLevelCommaSeparatedWithOptions options false text |> fst

let splitNonEmptyTopLevelCommaSeparatedWithOptions (options: ParserOptions) (text: string) : Result<string list, string> =
    let parts, hasEmptyPart = topLevelCommaSeparatedWithOptions options true text

    if hasEmptyPart then
        Result.Error "Expected an expression between commas"
    else
        Result.Ok parts

let trySplitTopLevelKeywordWithOptions
    (options: ParserOptions)
    (keyword: string)
    (text: string)
    : (string * string) option =
    if String.IsNullOrEmpty keyword then
        invalidArg (nameof keyword) "Keyword must not be empty."

    let identifierCharacter value = Char.IsLetterOrDigit value || value = '_' || value = '$'
    let mutable found = None

    visitTopLevelCharactersWithOptions options text (fun index ->
        let afterIndex = index + keyword.Length
        let matches =
            (index = 0 || not (identifierCharacter text.[index - 1]))
            && afterIndex <= text.Length
            && (afterIndex = text.Length || not (identifierCharacter text.[afterIndex]))
            && text.AsSpan(index, keyword.Length).Equals(keyword.AsSpan(), StringComparison.OrdinalIgnoreCase)

        if matches then
            found <- Some index

        not matches)

    found
    |> Option.map (fun index ->
        text.Substring(0, index).Trim(), text.Substring(index + keyword.Length).Trim())

type private QueryBlockCapture =
    { Selects: Dictionary<int, SelectStmt>
      CteBodies: ResizeArray<CommonTableExpr * string> }

type private ParserContext = StatementSyntax | StoredProgramSyntax | SavedViewSyntax

type private ParserState =
    { Options: ParserOptions
      Context: ParserContext
      SourceText: string
      SourceOffsets: (int * int) array
      QueryBlocks: QueryBlockCapture option
      mutable ExpressionDepth: int
      mutable PlaceholderCount: int }

let private currentState = new System.Threading.ThreadLocal<ParserState option>(fun () -> None)

let private parserState () =
    currentState.Value
    |> Option.defaultWith (fun () -> invalidOp "parser state is unavailable outside a parse")

let private precedingBoundaryIndex (offsets: (int * int) array) position =
    let mutable low = 0
    let mutable high = offsets.Length - 1
    while low <= high do
        let middle = low + (high - low) / 2
        let boundary, _ = offsets.[middle]
        if boundary <= position then low <- middle + 1 else high <- middle - 1
    high

let private sourcePosition (state: ParserState) position =
    let index = precedingBoundaryIndex state.SourceOffsets position
    position + (if index < 0 then 0 else snd state.SourceOffsets.[index])

let private activeOptions () =
    currentState.Value |> Option.map _.Options |> Option.defaultValue defaultOptions

let private storedProgramSyntaxEnabled () =
    currentState.Value |> Option.exists (fun state -> state.Context = StoredProgramSyntax)

let private whenOption
    (enabled: ParserOptions -> bool)
    (message: string)
    (parser: Parser<'a, unit>)
    : Parser<'a, unit> =
    fun stream ->
        if enabled (activeOptions ()) then
            parser stream
        else
            (fail message) stream

/// A parsed LOAD DATA request, separated from `Statement` because its byte
/// stream is acquired only after syntax and access checks succeed.
type LoadRequest =
    { Local: bool
      FileName: string
      Table: string
      Replace: bool
      Ignore: bool
      Charset: string option
      FieldTerminator: string
      EnclosedBy: string option
      Escape: string option
      LineTerminator: string
      IgnoreLines: int
      Fields: LoadDataField list
      Assignments: (string * Expr) list }

// ---------------------------------------------------------------------------
// Whitespace, comments, tokens
// ---------------------------------------------------------------------------

/// MySQL only treats `--` as the start of a comment when followed by
/// whitespace or end of input — `SELECT 1--1` is subtraction (`0`), not
/// `1` with the rest commented out. `attempt` backtracks over the whole
/// `--` when the lookahead fails, rather than leaving `--` consumed and
/// turning a plain `1--1` into a hard parse error: `ws` tries this inside a
/// `choice`, which only tries the next alternative when a branch fails
/// *without* consuming input.
let private lineComment: Parser<unit, unit> =
    attempt (pstring "--" .>> followedBy (skipSatisfy Char.IsWhiteSpace <|> eof))
    >>. skipManyTill anyChar (skipNewline <|> eof)

let private hashComment: Parser<unit, unit> =
    pchar '#' >>. skipManyTill anyChar (skipNewline <|> eof)

let private blockComment: Parser<unit, unit> = pstring "/*" >>. skipManyTill anyChar (pstring "*/" >>% ())

/// Whitespace and comments, skipped after every token so parsers never have
/// to think about trailing space.
let private ws: Parser<unit, unit> = skipMany (choice [ spaces1; lineComment; hashComment; blockComment ])

/// The numeric form of `Protocol.ServerVersion` ("8.4.0-fsdb"), for
/// `stripVersionComments` below. Duplicated rather than shared because
/// `Protocol.fs` compiles after this file — keep the two in sync by hand if
/// `ServerVersion` ever changes.
let private serverVersionNumber = 80400

let private lineEnd (sql: string) (start: int) =
    let carriageReturn = sql.IndexOf('\r', start)
    let lineFeed = sql.IndexOf('\n', start)

    match carriageReturn, lineFeed with
    | -1, -1 -> sql.Length
    | -1, index
    | index, -1 -> index
    | cr, lf -> min cr lf

type internal OptimizerHintLocation =
    { Body: string
      BodyOffset: int
      KeywordOffset: int
      Keyword: string
      StatementKeyword: string
      ParenthesisDepth: int
      IsLeadingSelect: bool }

/// mysqldump wraps version-specific SQL in `/*!NNNNN ... */` (or a bare
/// `/*! ... */` for "any version") so one dump can target several server
/// versions at once: MySQL's grammar runs the wrapped SQL as ordinary
/// executable SQL when the server's version is >= NNNNN, and treats it as
/// an inert comment otherwise. `blockComment` above only ever does the
/// second half (skip it); this rewrites the SQL text ahead of parsing so
/// the first half (splice it back in) doesn't need its own grammar rule.
/// Not recursive — mysqldump never nests these.
///
/// `stripVersionComments` also removes ordinary comments for text probes;
/// parser entry points preserve them because a comment is not interchangeable
/// with whitespace between a built-in name and `(` under `IGNORE_SPACE`.
let private scanComments (rewrite: bool) (stripOrdinaryComments: bool) (sourcePositions: ResizeArray<int * int> option) (options: ParserOptions) (sql: string) =
    let output = if rewrite then Text.StringBuilder(sql.Length) else null
    let optimizerHints = ResizeArray<OptimizerHintLocation>()
    let mutable i = 0
    let mutable optimizerHintMayFollow = false
    let mutable hintKeyword = ""
    let mutable hintKeywordOffset = 0
    let mutable statementKeyword = None
    let mutable parenthesisDepth = 0
    let mutable statementDepth = 0
    let mutable statementSelectSeen = false
    let mutable leadingSelect = false

    let appendChar (value: char) =
        if not (isNull output) then
            output.Append value |> ignore

    let appendPair (first: char) (second: char) =
        if not (isNull output) then
            output.Append(first).Append(second) |> ignore

    let appendText value =
        if not (isNull output) then
            output.Append(value: string) |> ignore

    let appendSlice start length =
        if not (isNull output) then
            output.Append(sql, start, length) |> ignore

    let appendExecutable (text: string) =
        if text.Length = 0 then
            appendChar ' '
        else
            if not (Char.IsWhiteSpace text.[0]) then
                appendChar ' '

            appendText text

            if not (Char.IsWhiteSpace text.[text.Length - 1]) then
                appendChar ' '

    // `'`/`"`/`` ` `` while inside a string/identifier literal — a `/*!`
    // that appears there is data, not a version comment (see the copy loop
    // below for how it's tracked in and out of literals).
    let mutable quoteChar: char option = None

    while i < sql.Length do
        let sourceStart = i
        let outputStart = if sourcePositions.IsSome then output.Length else 0
        match quoteChar with
        | Some q when allowsBackslashEscape options q && sql.[i] = '\\' && i + 1 < sql.Length ->
            // backslash-escapes only apply inside '...'/"...", not `...`
            appendPair sql.[i] sql.[i + 1]
            i <- i + 2
        | Some q when sql.[i] = q && i + 1 < sql.Length && sql.[i + 1] = q ->
            // a doubled quote char is an escaped literal quote, not the close
            appendPair sql.[i] sql.[i + 1]
            i <- i + 2
        | Some q when sql.[i] = q ->
            quoteChar <- None
            appendChar sql.[i]
            i <- i + 1
        | Some _ ->
            appendChar sql.[i]
            i <- i + 1
        | None when sql.[i] = '\'' || sql.[i] = '"' || sql.[i] = '`' ->
            optimizerHintMayFollow <- false
            quoteChar <- Some sql.[i]
            appendChar sql.[i]
            i <- i + 1
        | None when sql.[i] = '#' ->
            optimizerHintMayFollow <- false
            // `# ...` comment: to end of line.
            let stop = lineEnd sql i

            if stripOrdinaryComments then
                appendChar ' '
            else
                appendSlice i (stop - i)

            i <- stop
        | None when
            sql.[i] = '-'
            && i + 1 < sql.Length
            && sql.[i + 1] = '-'
            && (i + 2 = sql.Length || Char.IsWhiteSpace sql.[i + 2])
            ->
            optimizerHintMayFollow <- false
            let stop = lineEnd sql i

            if stripOrdinaryComments then
                appendChar ' '
            else
                appendSlice i (stop - i)

            i <- stop
        | None when
            i + 2 < sql.Length
            && sql.[i] = '/'
            && sql.[i + 1] = '*'
            && sql.[i + 2] <> '!'
            ->
            // Plain `/* ... */` comment: replaced by one space so it can't
            // glue two tokens together.
            let closeAt = sql.IndexOf("*/", i + 2)

            if closeAt = -1 then
                appendText (sql.Substring i)
                i <- sql.Length
            else
                if sql.[i + 2] = '+' && optimizerHintMayFollow then
                    optimizerHints.Add
                        { Body = sql.Substring(i + 3, closeAt - (i + 3))
                          BodyOffset = i + 3
                          KeywordOffset = hintKeywordOffset
                          Keyword = hintKeyword
                          StatementKeyword = statementKeyword |> Option.defaultValue hintKeyword
                          ParenthesisDepth = parenthesisDepth
                          IsLeadingSelect = leadingSelect }

                optimizerHintMayFollow <- false

                if stripOrdinaryComments && sql.[i + 2] <> '+' then
                    appendChar ' '
                else
                    appendSlice i (closeAt + 2 - i)

                i <- closeAt + 2
        | None when i + 2 < sql.Length && sql.[i] = '/' && sql.[i + 1] = '*' && sql.[i + 2] = '!' ->
            optimizerHintMayFollow <- false

            match sql.IndexOf("*/", i + 3) with
            | -1 ->
                appendText (sql.Substring i)
                i <- sql.Length
            | closeAt ->
                let inner = sql.Substring(i + 3, closeAt - (i + 3))
                let leadingDigits = inner |> Seq.takeWhile Char.IsDigit |> Seq.length

                let versionLength =
                    if
                        leadingDigits >= 6
                        && (inner.Length = 6 || Char.IsWhiteSpace inner.[6])
                    then
                        6
                    elif leadingDigits >= 5 then
                        5
                    else
                        0

                if leadingDigits = 0 then
                    appendExecutable inner
                elif versionLength > 0 then
                    let version = Int32.Parse(inner.Substring(0, versionLength), Globalization.CultureInfo.InvariantCulture)

                    if version <= serverVersionNumber then
                        appendExecutable (inner.Substring versionLength)
                    else
                        appendChar ' '
                else
                    appendChar ' '

                i <- closeAt + 2
        | None when Char.IsLetter sql.[i] || sql.[i] = '_' ->
            let start = i

            while i < sql.Length && (Char.IsLetterOrDigit sql.[i] || sql.[i] = '_') do
                i <- i + 1

            let word = sql.Substring(start, i - start)
            appendText word
            let isHintKeyword =
                word.Equals("SELECT", StringComparison.OrdinalIgnoreCase)
                || word.Equals("INSERT", StringComparison.OrdinalIgnoreCase)
                || word.Equals("REPLACE", StringComparison.OrdinalIgnoreCase)
                || word.Equals("UPDATE", StringComparison.OrdinalIgnoreCase)
                || word.Equals("DELETE", StringComparison.OrdinalIgnoreCase)
            hintKeyword <- if isHintKeyword then word.ToUpperInvariant() else ""
            hintKeywordOffset <- start
            if statementKeyword.IsNone then
                // Only recognized statement kinds matter to hint resolution.
                // An arbitrary first token must not be copied into every hint.
                let statementKind =
                    if word.Length > 16 then None
                    else
                        match word.ToUpperInvariant() with
                        | "WITH" | "EXPLAIN" | "CREATE" | "ALTER" | "SELECT"
                        | "INSERT" | "REPLACE" | "UPDATE" | "DELETE" as kind -> Some kind
                        | _ -> None
                match statementKind with
                | Some kind ->
                    statementKeyword <- Some kind
                    statementDepth <- parenthesisDepth
                | None -> ()
            leadingSelect <- false
            if word.Equals("SELECT", StringComparison.OrdinalIgnoreCase) && parenthesisDepth = statementDepth then
                leadingSelect <- not statementSelectSeen
                statementSelectSeen <- true

            optimizerHintMayFollow <- isHintKeyword
        | None ->
            match sql.[i] with
            | '(' -> parenthesisDepth <- parenthesisDepth + 1
            | ')' -> parenthesisDepth <- max 0 (parenthesisDepth - 1)
            | ';' when parenthesisDepth = 0 ->
                statementKeyword <- None
                statementSelectSeen <- false
            | _ -> ()
            if not (Char.IsWhiteSpace sql.[i]) then
                optimizerHintMayFollow <- false

            appendChar sql.[i]
            i <- i + 1

        match sourcePositions with
        | Some positions when i - sourceStart <> output.Length - outputStart ->
            positions.Add(outputStart, sourceStart - outputStart)
            positions.Add(output.Length, i - output.Length)
        | _ -> ()

    (if isNull output then None else Some(output.ToString())), List.ofSeq optimizerHints

let private rewriteVersionComments stripOrdinaryComments options (sql: string) =
    if sql.Contains("/*", StringComparison.Ordinal)
       || (stripOrdinaryComments && (sql.Contains '#' || sql.Contains("--", StringComparison.Ordinal))) then
        scanComments true stripOrdinaryComments None options sql |> fst |> Option.get
    else
        sql

let stripVersionCommentsWithOptions (options: ParserOptions) (sql: string) : string =
    rewriteVersionComments true options sql

let stripVersionComments (sql: string) : string =
    stripVersionCommentsWithOptions defaultOptions sql

/// Optimizer-hint bodies attached to a statement or nested query keyword.
/// Comment-like text inside literals and misplaced `/*+ ... */` comments is
/// intentionally excluded here, before individual hint grammars inspect it.
let internal optimizerHintLocationsWithOptions (options: ParserOptions) (sql: string) : OptimizerHintLocation list =
    if sql.IndexOf("/*+", StringComparison.Ordinal) < 0 then
        []
    else
        scanComments false false None options sql |> snd

let internal optimizerHintsWithOptions options sql =
    optimizerHintLocationsWithOptions options sql |> List.map _.Body

let private expandVersionComments (options: ParserOptions) (sql: string) =
    rewriteVersionComments false options sql

let internal queryBlockSourceOffset options (sql: string) position =
    if sql.Contains("/*!", StringComparison.Ordinal) then
        (expandVersionComments options (sql.Substring(0, position))).Length
    else position

let private blankStatement = ws >>. (eof >>% true <|>% false)

/// True when `sql` is nothing but whitespace/comments — real MySQL treats
/// that as a harmless no-op (`Query OK, 0 rows affected`), not a syntax
/// error, which matters once a version-gated comment above strips down to
/// nothing on its own line (a routine shape in mysqldump preambles).
let isBlank (sql: string) : bool =
    match run blankStatement sql with
    | Success(blank, _, _) -> blank
    | Failure _ -> false

/// A punctuation token (`(`, `,`, `=`, ...) followed by whitespace.
let private sym (s: string) : Parser<unit, unit> = pstring s >>. ws

/// A case-insensitive keyword that only matches on a word boundary, so
/// `keyword "IN"` doesn't fire on the `IN` prefix of `INSERT`. Wrapped in
/// `attempt` so it never leaves partial input consumed on failure, making it
/// safe to use directly inside `choice`/`<|>`.
let private isIdentStart c = Char.IsLetter c || c = '_'
let private isIdentChar c = Char.IsLetterOrDigit c || c = '_'

let private keyword (s: string) : Parser<unit, unit> =
    attempt (pstringCI s >>. nextCharSatisfiesNot isIdentChar) .>> ws <?> s

let private functionOpenParen whitespaceSensitive : Parser<unit, unit> =
    if whitespaceSensitive then
        fun stream ->
            if (activeOptions ()).IgnoreSpace then
                (spaces >>. pchar '(' >>. ws) stream
            else
                (pchar '(' >>. ws) stream
    else
        ws >>. pchar '(' >>. ws

let private functionKeyword (s: string) : Parser<unit, unit> =
    attempt (pstringCI s >>. nextCharSatisfiesNot isIdentChar >>. functionOpenParen true) <?> s

let private intTok: Parser<int, unit> = pint32 .>> ws

// ---------------------------------------------------------------------------
// Identifiers
// ---------------------------------------------------------------------------

/// Words that can't be used as a bare identifier because the grammar needs
/// them unambiguously as keywords. Backtick-quoted identifiers bypass this
/// entirely, same as real MySQL. Deliberately *not* real MySQL's full
/// reserved-word list: only words this grammar's `expr`/statement dispatch
/// would otherwise misparse land here — `ENGINE`/`CHARSET`/`COLLATE`/
/// `CHARACTER`/`AUTO_INCREMENT` are deliberately excluded: they're matched
/// via `keyword` (literal text, independent of this set) only inside
/// `CREATE TABLE`'s own table-options/column-modifier grammar, never as a
/// general expression atom, since reserving them would break
/// `information_schema.tables.engine`/`.auto_increment` (and any other
/// query naming an ordinary column `engine`/`charset`/`collate`/
/// `auto_increment` — Doctrine DBAL's own schema introspection, behind
/// Laravel's `Blueprint::change()`, is one such query) from parsing as a
/// plain column reference. Real MySQL agrees: `AUTO_INCREMENT` is a
/// non-reserved keyword there too.
let private windowOnlyFunctionNames =
    [ "ROW_NUMBER"; "RANK"; "DENSE_RANK"; "PERCENT_RANK"; "CUME_DIST"; "NTILE"
      "LAG"; "LEAD"; "FIRST_VALUE"; "LAST_VALUE"; "NTH_VALUE" ]

let private reservedWindowFunctionNames =
    HashSet<string>(windowOnlyFunctionNames, StringComparer.OrdinalIgnoreCase)

let private whitespaceSensitiveFunctionNames =
    HashSet<string>(
        [ "adddate"; "bit_and"; "bit_or"; "bit_xor"; "cast"; "count"; "curdate"; "curtime"
          "date_add"; "date_sub"; "extract"; "group_concat"; "max"; "mid"; "min"; "now"
          "position"; "session_user"; "std"; "stddev"; "stddev_pop"; "stddev_samp"; "subdate"
          "substr"; "substring"; "sum"; "sysdate"; "system_user"; "trim"; "variance"; "var_pop"
          "var_samp"; "st_collect" ],
        StringComparer.OrdinalIgnoreCase
    )

let private reservedWords =
    HashSet<string>(
        [ "select"
          "from"
          "where"
          "as"
          "order"
          "by"
          "asc"
          "desc"
          "limit"
          "insert"
          "into"
          "values"
          "update"
          "set"
          "delete"
          "create"
          "table"
          "drop"
          "truncate"
          "if"
          "exists"
          "not"
          "primary"
          "key"
          "default"
          "unsigned"
          "null"
          "true"
          "false"
          "and"
          "or"
          "is"
          "like"
          "in"
          "between"
          "current_timestamp"
          "alter"
          "rename"
          "index"
          "use"
          "force"
          "ignore"
          "constraint"
          "foreign"
          "references"
          "regexp"
          "cast"
          "join"
          "straight_join"
          "inner"
          "left"
          "right"
          "cross"
          "outer"
          "on"
          "using"
          "natural"
          "group"
          "having"
          "union"
          // Reserved in MySQL 8.4 too, and the grammar needs them: an
          // unparenthesized branch's `FROM t INTERSECT ...` would otherwise
          // read the operator as table `t`'s alias, exactly as `union` would.
          "intersect"
          "except"
          "xor"
          "all"
          "any"
          "some"
          "case"
          "when"
          "then"
          "else"
          "end"
          "for"
          // Reserved in MySQL 8 too: without it, `FROM t WINDOW w AS (...)`
          // reads `WINDOW` as `t`'s alias and dies on the window name.
          "window"
          "partition"
          "row"
          yield! windowOnlyFunctionNames
          "lock"
          "with"
          "recursive" ],
        StringComparer.OrdinalIgnoreCase
    )

let private charsetIntroducerNames =
    System.Collections.Generic.HashSet<string>(
        [ "_armscii8"; "_ascii"; "_big5"; "_binary"; "_cp1250"; "_cp1251"; "_cp1256"; "_cp1257"
          "_cp850"; "_cp852"; "_cp866"; "_cp932"; "_dec8"; "_eucjpms"; "_euckr"; "_gb18030"; "_gb2312"
          "_gbk"; "_geostd8"; "_greek"; "_hebrew"; "_hp8"; "_keybcs2"; "_koi8r"; "_koi8u"; "_latin1"
          "_latin2"; "_latin5"; "_latin7"; "_macce"; "_macroman"; "_sjis"; "_swe7"; "_tis620"; "_ucs2"
          "_ujis"; "_utf16"; "_utf16le"; "_utf32"; "_utf8"; "_utf8mb3"; "_utf8mb4" ],
        StringComparer.OrdinalIgnoreCase
    )

let private bareIdent: Parser<string, unit> =
    many1Satisfy2 isIdentStart isIdentChar
    >>= fun w ->
        if
            reservedWords.Contains w
            || charsetIntroducerNames.Contains w
            || (activeOptions ()).IgnoreSpace && whitespaceSensitiveFunctionNames.Contains w
        then
            fail (sprintf "'%s' is a reserved keyword" w)
        else
            preturn w

/// Backtick quoting, with `` `` `` as the escape for a literal backtick.
let private backtickChar: Parser<char, unit> =
    (pstring "``" >>% '`') <|> satisfy (fun c -> c <> '`' && c <> '\u0000')

let private backtickIdent: Parser<string, unit> = pchar '`' >>. manyChars backtickChar .>> pchar '`'

let private identifierWord: Parser<string, unit> =
    backtickIdent <|> many1Satisfy2 isIdentStart isIdentChar

let private identifier: Parser<string, unit> =
    (backtickIdent <|> attempt bareIdent) .>> ws <?> "identifier"

let private qualifiedIdentifier: Parser<string, unit> =
    (backtickIdent <|> many1Satisfy2 isIdentStart isIdentChar) .>> ws

/// Retains component quoting until the target is resolved against the catalog.
let private qualifiedTableName: Parser<string, unit> =
    (identifier .>>. opt (sym "." >>. qualifiedIdentifier))
    |>> function
        | first, Some second -> SqlText.objectName (Some first) second
        | first, None -> SqlText.objectName None first

// ---------------------------------------------------------------------------
// Literals
// ---------------------------------------------------------------------------

let private numberFormat =
    NumberLiteralOptions.AllowFraction
    ||| NumberLiteralOptions.AllowFractionWOIntegerPart
    ||| NumberLiteralOptions.AllowExponent
    ||| NumberLiteralOptions.AllowHexadecimal

/// Plain integers become `VInt`, exponent notation becomes `VDouble`, and
/// everything else with a decimal point stays exact as `VDecimal` — an
/// integers beyond BIGINT remain exact as `VDecimal` while possible; a
/// literal beyond `decimal`'s range falls back to `VDouble` instead of
/// throwing an unguarded overflow exception out of the parser.
///
/// Hexadecimal literals retain their binary bytes and numeric origin.
/// `AllowHexadecimal` keeps `0x41` together rather than parsing `0` followed
/// by the bare identifier `x41`.
let private numericLiteralValue (nl: NumberLiteral) =
    if nl.IsHexadecimal then
        let digits = nl.String.Substring(2)
        let digits = if digits.Length % 2 = 1 then "0" + digits else digits

        Array.init (digits.Length / 2) (fun i -> Convert.ToByte(digits.Substring(i * 2, 2), 16))
        |> VBinaryLiteral
    elif nl.IsInteger then
        match Int64.TryParse(nl.String, NumberStyles.Integer, CultureInfo.InvariantCulture) with
        | true, i -> VInt i
        // MySQL types an integer literal past BIGINT's signed range but
        // inside its unsigned one as BIGINT UNSIGNED, exactly:
        // `SELECT 18446744073709551615` echoes all twenty digits back
        // rather than the nearest double.
        | false, _ ->
            match UInt64.TryParse(nl.String, NumberStyles.Integer, CultureInfo.InvariantCulture) with
            | true, u -> VUInt u
            | false, _ ->
                match Decimal.TryParse(nl.String, NumberStyles.Integer, CultureInfo.InvariantCulture) with
                | true, d -> VDecimal d
                | false, _ -> VDouble(float nl.String)
    elif nl.HasExponent then
        let value = float nl.String
        if Double.IsInfinity value then
            raise (SemanticParseError(sprintf "Illegal double '%s' value found during parsing" nl.String))
        VDouble value
    else
        match Decimal.TryParse(nl.String, NumberStyles.Float, CultureInfo.InvariantCulture) with
        | true, d -> VDecimal d
        | false, _ -> VDouble(float nl.String)

let private numericLiteral = numberLiteral numberFormat "number" .>> ws
let private numberLit: Parser<Value, unit> = numericLiteral |>> numericLiteralValue

let private numberExpr: Parser<Expr, unit> =
    numericLiteral
    |>> fun literal ->
        match numericLiteralValue literal with
        | VDouble value when literal.HasExponent -> ApproximateLiteral(value, literal.String)
        | value -> Lit value

/// One character of a `quote`-delimited string literal, as a (possibly
/// two-character) string rather than one `char`: a doubled quote (`''` or
/// `""`) escapes to one literal quote, a backslash escapes the next
/// character (`\n`, `\t`, `\\`, `\'`, ... or itself for anything without a
/// special meaning) — except `\%` and `\_`, which MySQL deliberately leaves
/// as the two literal characters `\%`/`\_` rather than collapsing them, so
/// `LIKE` (via `Executor.likeToRegex`) can still tell "match the wildcard
/// literally" apart from "the wildcard". Anything else is literal. Under
/// `NO_BACKSLASH_ESCAPES`, the backslash branch is disabled entirely.
let private quotedStringChar (quote: char) : Parser<string, unit> =
    let backslashEscape: Parser<string, unit> =
        pchar '\\'
        >>. anyChar
        |>> function
            | 'n' -> "\n"
            | 't' -> "\t"
            | 'r' -> "\r"
            | 'b' -> "\b"
            | '0' -> "\000"
            | 'Z' -> "\x1A"
            | '%' -> "\\%"
            | '_' -> "\\_"
            | other -> string other
        |> whenOption (fun options -> not options.NoBackslashEscapes) "backslash escapes are disabled"

    (pstring (string quote + string quote) >>% string quote)
    <|> backslashEscape
    <|> (satisfy (fun c -> c <> quote) |>> string)

/// Single- and double-quoted string literals, with identical escaping
/// rules. Default `sql_mode` (no `ANSI_QUOTES`) treats `"..."` as a string
/// literal exactly like `'...'` — only backtick-quoting is identifier
/// quoting — so raw queries/seeders written with double quotes parse
/// without needing `ANSI_QUOTES` support.
let private quoted (quote: char) : Parser<Value, unit> =
    (pchar quote >>. manyStrings (quotedStringChar quote) .>> pchar quote .>> ws) |>> VString

let private stringLit: Parser<Value, unit> = quoted '\'' <|> quoted '"'

/// Adjacent string tokens form one literal before projection aliases are parsed.
let private concatenatedStringLit =
    pipe2 stringLit (many stringLit) (fun first rest ->
        match rest with
        | [] -> first
        | _ -> (first :: rest) |> List.map (toText >> Option.defaultValue "") |> String.concat "" |> VString)

/// MySQL's quoted hexadecimal binary literal (`X'00ff'`, case-insensitive
/// on the introducer). The introducer and opening quote are attempted as a
/// unit so an ordinary identifier beginning with `x` can still fall through
/// to `identAtom`; once the quote is present, malformed/odd-length hex is a
/// committed syntax error instead of being reinterpreted as an identifier.
let private hexBytesLit: Parser<Value, unit> =
    attempt (pstringCI "X" .>> pchar '\'')
    >>. manyChars (satisfy Uri.IsHexDigit)
    .>> pchar '\''
    .>> ws
    >>= fun digits ->
        if digits.Length % 2 <> 0 then
            fail "a hexadecimal binary literal must contain an even number of digits"
        else
            preturn (VBinaryLiteral(Convert.FromHexString digits))

let private bytesOfBits (digits: string) : byte[] =
    if digits.Length = 0 then
        [||]
    else
        let byteCount = (digits.Length + 7) / 8
        let padding = byteCount * 8 - digits.Length
        let bytes = Array.zeroCreate<byte> byteCount

        digits
        |> Seq.iteri (fun index digit ->
            if digit = '1' then
                let bit = index + padding
                bytes.[bit / 8] <- bytes.[bit / 8] ||| (1uy <<< (7 - bit % 8)))

        bytes

let private bitBytesLit: Parser<Value, unit> =
    let quoted =
        attempt (pstringCI "B" .>> pchar '\'')
        >>. manyChars (anyOf "01")
        .>> pchar '\''

    let unquoted = attempt (pstringCI "0b") >>. many1Chars (anyOf "01")

    (quoted <|> unquoted) .>> ws |>> (bytesOfBits >> VBinaryLiteral)

let private introducedBinaryPrefix =
    let prefix = choice [ pstringCI "X'"; pstringCI "B'"; pstring "0x"; pstring "0b" ]
    attempt (keyword "_binary" .>> followedBy prefix)

/// An explicit binary introducer removes the numeric origin of bit/hex literals.
let private introducedBinaryLit: Parser<Value, unit> =
    let hexadecimalNumber = followedBy (pstring "0x") >>. numberLit
    introducedBinaryPrefix
    >>. choice [ hexBytesLit; bitBytesLit; hexadecimalNumber ]
    |>> Value.materialize

/// Introducers label client-encoded bytes without converting them first.
let private introducedStringLit: Parser<Expr, unit> =
    let introducer =
        attempt (
            (pchar '_' >>. many1Chars (satisfy isIdentChar)
             >>= fun name ->
                 if charsetIntroducerNames.Contains("_" + name.ToLowerInvariant()) then preturn name
                 else fail "expected a character set introducer")
            .>> ws
            .>> followedBy (choice [ anyOf "'\"" >>% (); pstringCI "X'" >>% (); pstringCI "B'" >>% (); pstring "0x" >>% (); pstring "0b" >>% () ]))
    let hexadecimalNumber = followedBy (pstring "0x") >>. numberLit
    introducer
    .>>. choice [ concatenatedStringLit; hexBytesLit; bitBytesLit; hexadecimalNumber ]
    >>= fun (charset, value) ->
        let spelling = charset
        let bytes =
            match value with
            | VString text -> Text.Encoding.UTF8.GetBytes text
            | _ -> Value.tryRawBytes value |> Option.defaultValue [||] |> Charset.padBinaryLiteral charset
        match Charset.canonicalName charset with
        | "binary" -> preturn (Lit(VBytes bytes))
        | charset when Charset.tryFind charset |> Option.isSome ->
            let invalidOffset =
                match value with
                | VString _ -> None
                | _ -> Charset.tryInvalidBinaryLiteralByteOffset charset bytes
            match invalidOffset with
            | Some offset ->
                raise (SemanticParseError(Charset.invalidCharacterMessage charset bytes offset))
            | None -> preturn (IntroducedLiteral(Value.encodedString charset bytes, charset, CharsetIntroducer spelling))
        | _ -> fail (sprintf "Unknown character set: '%s'" charset)

let private nationalStringLit: Parser<Value, unit> =
    attempt (pstringCI "N" .>> followedBy (pchar '\'')) >>. concatenatedStringLit

let private literalValue: Parser<Value, unit> =
    choice
        [ introducedBinaryLit
          bitBytesLit
          numberLit
          hexBytesLit
          nationalStringLit
          concatenatedStringLit
          keyword "NULL" >>% VNull
          keyword "TRUE" >>% VInt 1L
          keyword "FALSE" >>% VInt 0L ]

// ---------------------------------------------------------------------------
// CREATE TABLE column types and definitions — parsed ahead of expressions
// Column declarations and CAST targets have distinct MySQL grammars.
// ---------------------------------------------------------------------------

let private numericWidth: Parser<int * int option, unit> =
    between (sym "(") (sym ")") (intTok .>>. opt (sym "," >>. intTok))

type private NumericTail =
    { Unsigned: bool
      ZeroFill: bool }

let private numericTail: Parser<NumericTail, unit> =
    many ((keyword "UNSIGNED" >>% false) <|> (keyword "ZEROFILL" >>% true))
    |>> fun modifiers ->
        let zeroFill = List.contains true modifiers

        { Unsigned = zeroFill || List.contains false modifiers
          ZeroFill = zeroFill }

let private numericDisplay width decimals zeroFill explicitDisplay =
    if explicitDisplay || zeroFill then
        Some
            { Width = width
              Decimals = decimals
              ZeroFill = zeroFill }
    else
        None

let private widthLen: Parser<int, unit> = between (sym "(") (sym ")") intTok
let private optWidthLen: Parser<int option, unit> = opt widthLen
let private positiveWidthLen: Parser<int, unit> = widthLen >>= fun n -> if n > 0 then preturn n else fail "a WEIGHT_STRING width must be positive"

/// The fractional-seconds precision on a temporal type — `DATETIME(6)` →
/// `6`, a bare `DATETIME` → `0`. Any non-negative int parses here; the
/// `fsp > 6` rejection (MySQL error 1426, which names the column) happens at
/// DDL time in `Storage`, where the column name is in scope — not here,
/// where only the type is.
let private optFsp: Parser<int, unit> = opt widthLen |>> Option.defaultValue 0

let private stringListParen: Parser<string list, unit> =
    between (sym "(") (sym ")") (sepBy1 (stringLit |>> (function VString s -> s | _ -> "")) (sym ","))

let private columnTypeWithDisplay: Parser<ColumnType * NumericDisplay option, unit> =
    choice
        [ let integerType keywordParser defaultWidth makeType =
              keywordParser
              >>. opt widthLen
              .>>. numericTail
              |>> fun (width, tail) ->
                  makeType tail.Unsigned,
                  numericDisplay (width |> Option.orElseWith (fun () -> if tail.ZeroFill then Some defaultWidth else None)) None tail.ZeroFill width.IsSome

          integerType (keyword "TINYINT") 3 (fun unsigned -> TTinyInt unsigned)
          |>> fun (ty, display) ->
              match display, ty with
              | Some { Width = Some 1; ZeroFill = false }, TTinyInt false -> TBool, display
              | _ -> ty, display
          integerType (keyword "SMALLINT") 5 TSmallInt
          integerType (keyword "MEDIUMINT") 8 TMediumInt
          integerType (keyword "BIGINT") 20 TBigInt
          integerType (keyword "INT" <|> keyword "INTEGER") 10 TInt
          keyword "BIT" >>. optWidthLen |>> (fun width -> TBit(defaultArg width 1), None)
          keyword "VARCHAR" >>. widthLen |>> (fun width -> TVarchar width, None)
          keyword "CHAR" >>. optWidthLen |>> (fun width -> TChar(defaultArg width 1), None)
          keyword "TINYTEXT" >>% (TTinyText, None)
          keyword "MEDIUMTEXT" >>% (TMediumText, None)
          keyword "LONGTEXT" >>% (TLongText, None)
          // `TEXT(n)`/`BLOB(n)` pick the smallest family member that holds
          // n — measured in CHARACTERS for TEXT (×4 bytes under utf8mb4:
          // TEXT(64) is already a plain TEXT) and bytes for BLOB
          // (oracle-verified boundaries: 63/16383 vs 255/65535).
          keyword "TEXT" >>. opt (attempt widthLen)
          |>> (function
              | Some n when n <= 63 -> TTinyText, None
              | Some n when n > 16383 && n <= 4194303 -> TMediumText, None
              | Some n when n > 4194303 -> TLongText, None
              | _ -> TText, None)
          keyword "VARBINARY" >>. widthLen |>> (fun width -> TVarBinary width, None)
          keyword "BINARY" >>. optWidthLen |>> (fun width -> TBinary(defaultArg width 1), None)
          keyword "TINYBLOB" >>% (TTinyBlob, None)
          keyword "MEDIUMBLOB" >>% (TMediumBlob, None)
          keyword "LONGBLOB" >>% (TLongBlob, None)
          keyword "BLOB" >>. opt (attempt widthLen)
          |>> (function
              | Some n when n <= 255 -> TTinyBlob, None
              | Some n when n > 65535 && n <= 16777215 -> TMediumBlob, None
              | Some n when n > 16777215 -> TLongBlob, None
              | _ -> TBlob, None)
          keyword "ENUM" >>. stringListParen |>> (fun values -> TEnum values, None)
          keyword "SET" >>. stringListParen |>> (fun values -> TSet values, None)
          (keyword "DECIMAL" <|> keyword "NUMERIC")
          >>. opt numericWidth
          .>>. numericTail
          |>> fun (size, tail) ->
              match size with
              | Some(p, scale) -> TDecimal(p, Option.defaultValue 0 scale, tail.Unsigned), numericDisplay None None tail.ZeroFill false
              | None -> TDecimal(10, 0, tail.Unsigned), numericDisplay None None tail.ZeroFill false
          let floatingType keywordParser makeType =
              keywordParser
              >>. opt numericWidth
              .>>. numericTail
              >>= fun (size, tail) ->
                  match size with
                  | Some(_, None) -> fail "DOUBLE and REAL require both display width and decimals"
                  | _ ->
                      let width, decimals = size |> Option.map fst, size |> Option.bind snd
                      preturn (makeType tail.Unsigned, numericDisplay width decimals tail.ZeroFill size.IsSome)

          floatingType (keyword "REAL") (fun unsigned -> if (activeOptions ()).RealAsFloat then TFloat unsigned else TDouble unsigned)
          floatingType (keyword "DOUBLE" >>. optional (keyword "PRECISION")) TDouble
          keyword "FLOAT"
          >>. opt numericWidth
          .>>. numericTail
          >>= fun (size, tail) ->
              match size with
              | Some(precision, None) when precision <= 24 ->
                  preturn (TFloat tail.Unsigned, numericDisplay None None tail.ZeroFill false)
              | Some(precision, None) when precision <= 53 ->
                  preturn (TDouble tail.Unsigned, numericDisplay None None tail.ZeroFill false)
              | Some(_, None) -> fail "FLOAT precision must be between 0 and 53"
              | Some(width, Some decimals) ->
                  preturn (TFloat tail.Unsigned, numericDisplay (Some width) (Some decimals) tail.ZeroFill true)
              | None -> preturn (TFloat tail.Unsigned, numericDisplay None None tail.ZeroFill false)
          keyword "DATETIME" >>. optFsp |>> (fun fsp -> TDateTime fsp, None)
          keyword "TIMESTAMP" >>. optFsp |>> (fun fsp -> TTimestamp fsp, None)
          keyword "DATE" >>% (TDate, None)
          keyword "TIME" >>. optFsp |>> (fun fsp -> TTime fsp, None)
          keyword "YEAR" >>. opt widthLen |>> (fun _ -> TYear, None)
          keyword "JSON" >>% (TJson, None)
          keyword "GEOMETRY" >>% (TGeometry Geometry, None)
          keyword "POINT" >>% (TGeometry Point, None)
          keyword "LINESTRING" >>% (TGeometry LineString, None)
          keyword "POLYGON" >>% (TGeometry Polygon, None)
          keyword "MULTIPOINT" >>% (TGeometry MultiPoint, None)
          keyword "MULTILINESTRING" >>% (TGeometry MultiLineString, None)
          keyword "MULTIPOLYGON" >>% (TGeometry MultiPolygon, None)
          (keyword "GEOMETRYCOLLECTION" <|> keyword "GEOMCOLLECTION") >>% (TGeometry GeometryCollection, None)
          // Bare `VECTOR` is MySQL 9's default dimension 2048; `VECTOR()` is
          // a syntax error there too — `attempt widthLen` backtracks off the
          // empty parens, which then fail the rest of the column grammar.
          keyword "VECTOR" >>. opt (attempt widthLen) |>> (fun n -> TVector(defaultArg n 2048), None)
          (keyword "BOOLEAN" <|> keyword "BOOL") >>% (TBool, None) ]
    <?> "column type"

let private columnType: Parser<ColumnType, unit> = columnTypeWithDisplay |>> fst

// ---------------------------------------------------------------------------
// Expressions
// ---------------------------------------------------------------------------

/// FParsec recurses on the real call stack with no depth check of its own —
/// `((((...1000s deep...))))`, `NOT NOT NOT ...`, or nested subqueries/CASE
/// would otherwise blow the stack with an uncatchable `StackOverflowException`
/// that kills the whole process instead of a clean syntax error. `expr` and
/// `notExpr` are wrapped with this since every parenthesized expression,
/// subquery, `CASE`, and `NOT` chain recurses back through one of the two.
let private maxExprDepth = 32
// Nested plain SELECT groups take both speculative set-operation branches.
// Eight levels keep ordinary redundant grouping while bounding that retry
// tree to 256 leaves before the general 32-level stack guard is relevant.
let private maxAmbiguousSelectParenthesisDepth = 8

let private exceedsAmbiguousSelectParenthesisDepth (sql: string) =
    let options = activeOptions ()
    let mutable index = 0
    let mutable leadingParentheses = 0
    let mutable quote: char option = None
    let mutable blockComment = false
    let mutable lineComment = false
    let mutable exceeded = false

    while index < sql.Length && not exceeded do
        match quote with
        | Some q when
            allowsBackslashEscape options q
            && sql.[index] = '\\'
            && index + 1 < sql.Length
            ->
            index <- index + 2
        | Some q when sql.[index] = q && index + 1 < sql.Length && sql.[index + 1] = q -> index <- index + 2
        | Some q when sql.[index] = q ->
            quote <- None
            leadingParentheses <- 0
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
        | None when Char.IsWhiteSpace sql.[index] -> index <- index + 1
        | None when sql.[index] = '(' ->
            leadingParentheses <- leadingParentheses + 1
            index <- index + 1
        | None when isIdentStart sql.[index] ->
            let start = index
            index <- index + 1

            while index < sql.Length && isIdentChar sql.[index] do
                index <- index + 1

            let word = sql.AsSpan(start, index - start)

            if
                leadingParentheses > maxAmbiguousSelectParenthesisDepth
                && (word.Equals("SELECT".AsSpan(), StringComparison.OrdinalIgnoreCase)
                    || word.Equals("WITH".AsSpan(), StringComparison.OrdinalIgnoreCase))
            then
                exceeded <- true

            leadingParentheses <- 0
        | None ->
            leadingParentheses <- 0
            index <- index + 1

    exceeded

let private exceedsHighNotDepth (sql: string) =
    let options = activeOptions ()
    let mutable index = 0
    let mutable consecutive = 0
    let mutable quote: char option = None
    let mutable blockComment = false
    let mutable lineComment = false
    let mutable exceeded = false

    while index < sql.Length && not exceeded do
        match quote with
        | Some q when allowsBackslashEscape options q && sql.[index] = '\\' ->
            index <- min sql.Length (index + 2)
        | Some q when sql.[index] = q && index + 1 < sql.Length && sql.[index + 1] = q -> index <- index + 2
        | Some q when sql.[index] = q ->
            quote <- None
            consecutive <- 0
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
        | None when Char.IsWhiteSpace sql.[index] -> index <- index + 1
        | None when isIdentStart sql.[index] ->
            let mutable finish = index + 1

            while finish < sql.Length && isIdentChar sql.[finish] do
                finish <- finish + 1

            if sql.AsSpan(index, finish - index).Equals("NOT".AsSpan(), StringComparison.OrdinalIgnoreCase) then
                consecutive <- consecutive + 1
                exceeded <- consecutive > maxExprDepth
            else
                consecutive <- 0

            index <- finish
        | None when sql.[index] = '+' ->
            consecutive <- consecutive + 1
            exceeded <- consecutive > maxExprDepth
            index <- index + 1
        | None when
            sql.[index] = '('
            || sql.[index] = ')'
            || sql.[index] = '-'
            || sql.[index] = '~'
            ->
            index <- index + 1
        | None ->
            consecutive <- 0
            index <- index + 1

    exceeded

let private exceedsParenthesisDepthLimit (sql: string) =
    let options = activeOptions ()
    let mutable index = 0
    let mutable depth = 0
    let mutable quote: char option = None
    let mutable blockComment = false
    let mutable lineComment = false
    let mutable exceeded = false

    while index < sql.Length && not exceeded do
        match quote with
        | Some q when allowsBackslashEscape options q && sql.[index] = '\\' && index + 1 < sql.Length -> index <- index + 2
        | Some q when sql.[index] = q && index + 1 < sql.Length && sql.[index + 1] = q -> index <- index + 2
        | Some q when sql.[index] = q ->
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
        | None when sql.[index] = '(' ->
            depth <- depth + 1
            exceeded <- depth > maxExprDepth
            index <- index + 1
        | None when sql.[index] = ')' ->
            depth <- max 0 (depth - 1)
            index <- index + 1
        | None -> index <- index + 1

    exceeded

let private depthGuard (p: Parser<'a, unit>) : Parser<'a, unit> =
    fun stream ->
        let state = parserState ()

        if state.ExpressionDepth >= maxExprDepth then
            (fail "expression nested too deeply") stream
        else
            state.ExpressionDepth <- state.ExpressionDepth + 1

            try
                p stream
            finally
                state.ExpressionDepth <- state.ExpressionDepth - 1

// Parenthesized expressions, function-call arguments and `IN (...)` lists all recurse back
// into the full expression grammar, which is itself built on top of them —
// tie the knot with a forward reference.
let private expr, exprRef = createParserForwardedToRef<Expr, unit> ()
let private nameConstArguments, nameConstArgumentsRef = createParserForwardedToRef<Expr list, unit> ()
let private positionOperand, positionOperandRef = createParserForwardedToRef<Expr, unit> ()

/// `SELECT`'s own clauses recurse into `expr` (projections, `WHERE`, ...),
/// and `expr`'s `Exists` case recurses back into a `SELECT` — tie that knot
/// the same way `expr` ties its own, with the real definition assigned down
/// by `selectStmt` once `tableRef`/`projection`/etc. exist.
let private selectStmtRecord, selectStmtRecordRef = createParserForwardedToRef<SelectStmt, unit> ()

let private selectQuery, selectQueryRef = createParserForwardedToRef<SelectOrUnion, unit> ()

let private selectWithCtes = selectQuery |>> SelectStmt.ofExpressionQuery

/// `EXPLAIN stmt` wraps any other statement, including (in principle)
/// another `EXPLAIN` — tie the same forward-reference knot so `explainStmt`
/// (defined well before the full `statement` choice exists) can recurse into
/// it; the real definition is assigned at the bottom of the file, same as
/// `expr`/`selectStmtRecord` above.
let private statement, statementRef = createParserForwardedToRef<Statement, unit> ()

/// A comma distinguishes a row constructor from ordinary grouping, so
/// `(a)` stays the scalar expression `a` while `(a, b)` keeps both operands.
let private parenthesizedExpr: Parser<Expr, unit> =
    between (sym "(") (sym ")") (
        pipe2 expr (opt (sym "," >>. sepBy1 expr (sym ","))) (fun first rest ->
            match rest with
            | None -> first
            | Some values -> Row(first :: values))
    )

let private starAtom: Parser<Expr, unit> = pstring "*" .>> notFollowedBy (pchar '/') >>. ws >>% Star None

/// MySQL's grammar allows `DISTINCT` inside a call only for these
/// aggregates; every other name — including `JSON_ARRAYAGG` and
/// `JSON_OBJECTAGG`, which have no de-duplicating form at all — is a 1064
/// syntax error, so accepting it anywhere would mean answering where MySQL
/// refuses.
let private distinctAggregates =
    System.Collections.Generic.HashSet<string>([ "COUNT"; "SUM"; "AVG"; "MIN"; "MAX"; "GROUP_CONCAT" ], System.StringComparer.OrdinalIgnoreCase)

/// `DISTINCT expr` inside a function call's argument list (`COUNT(DISTINCT
/// x)`, `SUM(DISTINCT x)`, ...).
let private distinctArg: Parser<Expr, unit> =
    (attempt (keyword "DISTINCT" >>. expr) |>> Distinct) <|> expr

let private collectArguments =
    ((keyword "ALL" >>. expr) <|> distinctArg) |>> List.singleton

/// A function call built from a *raw* word rather than `identifier` — tried
/// before the reserved-word check, the same way MySQL disambiguates a
/// function name from a keyword (`IF(...)`, `LEFT(...)`): a word
/// immediately followed by `(` is a function call regardless of whether
/// it's also in `reservedWords`, so `SELECT IF(1,2,3)` reaches the `IF`
/// scalar instead of dying on "reserved keyword", and `VALUES(col)` inside
/// an `ON DUPLICATE KEY UPDATE` clause parses as an ordinary call too (see
/// `Executor`'s substitution of it). `attempt`ed so a bare reserved word
/// with no `(` falls through to `identAtom`'s normal (and still
/// reserved-word-rejecting) column/qualified-column path.
/// `CONVERT(expr USING charset)` — MySQL's special transcode form, parsed
/// ahead of the generic call grammar (its argument list isn't comma-
/// separated expressions). Desugars to a `FuncCall("CONVERT", [expr;
/// charset-name])` that `Functions.convertFn` evaluates.
let private usingCharsetName = identifier <|> (stringLit |>> (function VString name -> name | _ -> ""))

let private convertUsingAtom: Parser<Expr, unit> =
    attempt (
        keyword "CONVERT"
        >>. between
            (sym "(")
            (sym ")")
            (expr .>> keyword "USING" .>>. usingCharsetName)
    )
    >>= fun (e, charset) ->
        match Charset.tryFind charset with
        | Some _ -> preturn (FuncCall("CONVERT", [ e; Lit(VString charset) ]))
        | None -> raise (SemanticParseError(sprintf "Unknown character set: '%s'" charset))

let private charUsingAtom: Parser<Expr, unit> =
    attempt (
        keyword "CHAR"
        >>. between
            (sym "(")
            (sym ")")
            (sepBy1 expr (sym ",") .>> keyword "USING" .>>. usingCharsetName)
    )
    >>= fun (arguments, charset) ->
        match Charset.tryFind charset with
        | Some _ -> preturn (FuncCall("CHAR_USING", arguments @ [ Lit(VString charset) ]))
        | None -> raise (SemanticParseError(sprintf "Unknown character set: '%s'" charset))

/// Carries the modifier as a cast node so stored expressions retain an
/// ordinary AST; `Executor` applies WEIGHT_STRING's own length semantics.
let private weightStringAtom: Parser<Expr, unit> =
    let cast =
        keyword "AS"
        >>. choice
                [ keyword "CHAR" >>. positiveWidthLen |>> TChar
                  keyword "BINARY" >>. positiveWidthLen |>> TBinary ]

    attempt (
        keyword "WEIGHT_STRING"
        >>. between (sym "(") (sym ")") (expr .>>. opt cast)
    )
    |>> fun (value, modifier) ->
        let argument =
            match modifier with
            | Some target -> Cast(value, target)
            | None -> value

        FuncCall("WEIGHT_STRING", [ argument ])

let private rowConstructorAtom: Parser<Expr, unit> =
    keyword "ROW"
    >>. between (sym "(") (sym ")") (sepBy1 expr (sym ","))
    >>= function
        | _ :: _ :: _ as values -> preturn (Row values)
        | _ -> fail "ROW requires at least two expressions"

let private positionAtom: Parser<Expr, unit> =
    attempt (functionKeyword "POSITION" >>. positionOperand .>> keyword "IN" .>>. positionOperand .>> sym ")")
    |>> fun (needle, haystack) -> FuncCall("POSITION", [ needle; haystack ])

let private genericFuncCall: Parser<Expr, unit> =
    let reservedNames = set [ "any"; "select"; "some"; "regexp" ]
    let rawIdentifier = backtickIdent <|> many1Satisfy2 isIdentStart isIdentChar

    let functionName =
        attempt (
            identifier .>> sym "." .>>. rawIdentifier
            |>> fun (schema, name) -> schema + "." + name, name, true
        )
        <|> (rawIdentifier |>> fun name -> name, name, false)

    attempt (
        functionName
        >>= fun (name, unqualifiedName, qualified) ->
            let normalizedName = unqualifiedName.ToLowerInvariant()

            if not qualified && reservedNames.Contains normalizedName then
                fail "reserved function name"
            else
                let openParen =
                    functionOpenParen (not qualified && whitespaceSensitiveFunctionNames.Contains normalizedName)

                let arguments =
                    if not qualified && normalizedName = "name_const" then nameConstArguments
                    elif not qualified && normalizedName = "point" then
                        pipe2 (expr .>> sym ",") expr (fun x y -> [ x; y ])
                    elif not qualified && normalizedName = "st_collect" then
                        collectArguments
                    else sepBy (if not qualified && distinctAggregates.Contains name then distinctArg else expr) (sym ",")

                openParen
                >>. arguments
                .>> sym ")"
                |>> fun args ->
                    match normalizedName, args with
                    | "position", [ In(needle, [ haystack ]) ] -> FuncCall(name, [ needle; haystack ])
                    | _ -> FuncCall(name, args)
    )

let private trimAtom: Parser<Expr, unit> =
    let mode = choice [ keyword "BOTH" >>% "TRIM_BOTH"; keyword "LEADING" >>% "TRIM_LEADING"; keyword "TRAILING" >>% "TRIM_TRAILING" ]

    let specification =
        choice
            [ attempt (
                  mode
                  >>= fun selected ->
                      ((keyword "FROM" >>% Lit(VString " ")) <|> (expr .>> keyword "FROM"))
                      |>> fun removed -> selected, removed
              )
              attempt (keyword "FROM" >>% ("TRIM_BOTH", Lit(VString " ")))
              attempt (expr .>> keyword "FROM" |>> fun removed -> "TRIM_BOTH", removed) ]

    attempt (
        functionKeyword "TRIM"
        >>. (specification .>>. expr)
        .>> sym ")"
        |>> fun ((mode, removed), source) -> FuncCall(mode, [ removed; source ])
    )

let private funcCallAtom: Parser<Expr, unit> =
    choice [ attempt convertUsingAtom; attempt charUsingAtom; attempt weightStringAtom; trimAtom; rowConstructorAtom; positionAtom; genericFuncCall ]

/// `GROUP_CONCAT([DISTINCT] expr [ORDER BY key [ASC|DESC], ...] [SEPARATOR
/// 'str'])` — parsed separately from `funcCallAtom` rather than folding
/// `ORDER BY`/`SEPARATOR` into the general call-argument grammar, since it's
/// the one built-in whose argument list isn't just a comma-separated
/// expression list. Each `ORDER BY` key becomes an `OrderBy` marker in the
/// trailing argument list so `Ast.FuncCall` doesn't need a separate order-key
/// vocabulary; `Executor.evalAggregate` extracts the markers.
let private groupConcatAtom: Parser<Expr, unit> =
    attempt (functionKeyword "GROUP_CONCAT")
    >>. (opt (keyword "DISTINCT") .>>. expr)
    .>>. opt (
        keyword "ORDER" >>. keyword "BY"
        >>. sepBy1 (expr .>>. opt ((keyword "ASC" >>% Asc) <|> (keyword "DESC" >>% Desc))) (sym ",")
    )
    .>>. opt (keyword "SEPARATOR" >>. (stringLit |>> Lit))
    .>> sym ")"
    |>> fun (((distinctOpt, arg), orderByOpt), sepOpt) ->
        let argExpr = if distinctOpt.IsSome then Distinct arg else arg
        let orderByArgs =
            orderByOpt
            |> Option.defaultValue []
            |> List.map (fun (e, dirOpt) -> OrderBy(e, dirOpt |> Option.defaultValue Asc))
        FuncCall("GROUP_CONCAT", argExpr :: orderByArgs @ (sepOpt |> Option.toList))

/// Parses the window specification shared by `OVER` and named `WINDOW`.
/// Its direction default stays local because the recursive expression parser
/// precedes the general `orderKey` parser.
let internal windowFrameBound: Parser<FrameBound, unit> =
    choice
        [ attempt (keyword "UNBOUNDED" >>. keyword "PRECEDING") >>% UnboundedPreceding
          attempt (keyword "UNBOUNDED" >>. keyword "FOLLOWING") >>% UnboundedFollowing
          attempt (keyword "CURRENT" >>. keyword "ROW") >>% CurrentRow
          // MySQL's grammar takes only an unsigned literal/parameter here,
          // so a negative offset is its 1064, not a runtime error.
          expr
          .>>. ((keyword "PRECEDING" >>% true) <|> (keyword "FOLLOWING" >>% false))
          >>= fun (offset, preceding) ->
              match offset with
              | Lit(VInt n) when n < 0L -> fail "a window frame offset cannot be negative"
              | Lit VNull -> fail "a window frame offset cannot be NULL"
              | _ -> preturn (if preceding then BoundPreceding offset else BoundFollowing offset) ]

/// `ROWS|RANGE BETWEEN a AND b`, or the shorthand `ROWS|RANGE a` — which
/// MySQL defines as `BETWEEN a AND CURRENT ROW`.
let internal windowFrameClause: Parser<WindowFrame, unit> =
    ((keyword "ROWS" >>% FrameRows) <|> (keyword "RANGE" >>% FrameRange))
    .>>. ((attempt (keyword "BETWEEN" >>. windowFrameBound .>> keyword "AND") .>>. windowFrameBound)
          <|> (windowFrameBound |>> fun b -> b, CurrentRow))
    |>> fun (unit', (startBound, endBound)) -> { Unit = unit'; Start = startBound; End = endBound }

let private inheritedWindowName: Parser<string, unit> =
    notFollowedBy (choice [ keyword "PARTITION"; keyword "ORDER"; keyword "ROWS"; keyword "RANGE" ])
    >>. identifier

let internal windowSpecBody: Parser<WindowSpec, unit> =
    opt (attempt inheritedWindowName)
    .>>. opt (keyword "PARTITION" >>. keyword "BY" >>. sepBy1 expr (sym ","))
    .>>. opt (
        keyword "ORDER" >>. keyword "BY"
        >>. sepBy1 (expr .>>. opt ((keyword "ASC" >>% Asc) <|> (keyword "DESC" >>% Desc))) (sym ",")
    )
    .>>. opt windowFrameClause
    |>> fun (((inheritName, partitionBy), orderBy), frame) ->
        { Inherit = inheritName
          PartitionBy = partitionBy |> Option.defaultValue []
          OrderBy =
            orderBy
            |> Option.defaultValue []
            |> List.map (fun (e, dir) -> e, dir |> Option.defaultValue Asc)
          Frame = frame }

/// `OVER (...)` or `OVER window_name` — inherited and named forms resolve at
/// execution time (see `Ast.OverClause`).
let private overClause: Parser<OverClause, unit> =
    keyword "OVER"
    >>. ((between (sym "(") (sym ")") windowSpecBody |>> OverSpec) <|> (identifier |>> OverName))

/// The function names that may carry an `OVER` clause: the window-only
/// family plus the aggregates MySQL also allows as window functions. Any
/// other name followed by `OVER` is a 1064, same as MySQL.
let private windowFunctionNames =
    System.Collections.Generic.HashSet<string>(
        [ yield! windowOnlyFunctionNames
          "SUM"; "COUNT"; "AVG"; "MIN"; "MAX"; "GROUP_CONCAT"; "BIT_AND"; "BIT_OR"; "BIT_XOR"
          "STD"; "STDDEV"; "STDDEV_POP"; "STDDEV_SAMP"; "VARIANCE"; "VAR_POP"; "VAR_SAMP"
          "JSON_ARRAYAGG"; "JSON_OBJECTAGG"; "ST_COLLECT" ],
        System.StringComparer.OrdinalIgnoreCase
    )

/// Maps a parsed `name(args)` head onto its `WindowFn`, rejecting a wrong
/// argument count the way MySQL's own grammar/1582 does.
let private windowFnOf (name: string) (args: Expr list) : Choice<WindowFn, string> =
    let ok = Choice1Of2
    let wrongCount () =
        Choice2Of2(sprintf "Incorrect parameter count in the call to native function '%s'" (name.ToUpperInvariant()))

    match name.ToUpperInvariant(), args with
    | "ROW_NUMBER", [] -> ok WinRowNumber
    | "RANK", [] -> ok (WinRank false)
    | "DENSE_RANK", [] -> ok (WinRank true)
    | "PERCENT_RANK", [] -> ok WinPercentRank
    | "CUME_DIST", [] -> ok WinCumeDist
    | "NTILE", [ n ] -> ok (WinNTile n)
    | ("LAG" | "LEAD"), (_ :: offset :: _) when (match offset with Lit(VInt n) -> n < 0L | _ -> false) ->
        // Same unsigned-literal-only grammar rule as a frame offset above.
        Choice2Of2 "a LAG/LEAD offset cannot be negative"
    | ("LAG" | "LEAD"), (value :: rest) when List.length rest <= 2 ->
        let lead = System.String.Equals(name, "LEAD", System.StringComparison.OrdinalIgnoreCase)
        ok (WinLagLead(lead, value, List.tryItem 0 rest, List.tryItem 1 rest))
    | "FIRST_VALUE", [ e ] -> ok (WinFirstValue e)
    | "LAST_VALUE", [ e ] -> ok (WinLastValue e)
    | "NTH_VALUE", [ e; n ] -> ok (WinNthValue(e, n))
    | _, args -> ok (WinAggregate(name, args))
    | _ -> wrongCount ()

/// `fn(args) OVER (...)` — one rule for every window function (see
/// `Ast.WindowFn`). The `followedBy` keeps a plain aggregate call
/// (`SUM(x)` with no `OVER`) on the ordinary `funcCallAtom` path.
let private windowCallAtom: Parser<Expr, unit> =
    attempt (
        many1Satisfy2 isIdentStart isIdentChar
        >>= fun name ->
            if not (windowFunctionNames.Contains name) then
                fail "not a window function"
            else
                let arguments =
                    if name.Equals("ST_COLLECT", StringComparison.OrdinalIgnoreCase) then collectArguments
                    else sepBy (if distinctAggregates.Contains name then distinctArg else expr) (sym ",")

                functionOpenParen (whitespaceSensitiveFunctionNames.Contains name)
                >>. arguments
                .>> sym ")"
                .>> followedByL (keyword "OVER") "OVER"
                |>> fun args -> name, args
    )
    .>>. overClause
    >>= fun ((name, args), over) ->
        match windowFnOf name args with
        | Choice1Of2 fn -> preturn (WindowOver(fn, over))
        | Choice2Of2 message -> fail message

/// `CAST(expr AS type)` — `SIGNED`/`UNSIGNED [INTEGER]` are only valid as a
/// cast target, not a column type, so they're handled here rather than in
/// `columnType`.
type private CastTarget =
    | TypedCast of ColumnType * uint32 option
    | AliasedCharCast of CharCastAlias * uint32 option

let private validateCastPrecision maximum precision =
    if precision < 0 then
        raise (SemanticParseError "Invalid CAST precision")
    elif precision > maximum then
        raise (SemanticParseError(sprintf "Too-big precision %d specified for 'CAST'. Maximum is %d." precision maximum))

let private castWidth target: Parser<uint32 option, unit> =
    let digits = many1Satisfy (fun c -> c >= '0' && c <= '9')
    let width =
        between (sym "(") (sym ")") (opt (pchar '-') .>>. digits .>> ws)
        |>> fun (negative, text) ->
            if negative.IsSome then
                raise (SemanticParseError(sprintf "Invalid %s cast width" target))
            let number = text.TrimStart('0')
            let number = if number = "" then "0" else number
            let maximum = string UInt32.MaxValue
            if number.Length > maximum.Length
               || (number.Length = maximum.Length && String.CompareOrdinal(number, maximum) > 0) then
                raise (SemanticParseError(sprintf "Display width out of range for column 'cast as char' (max = %s)" maximum))
            uint32 number
    opt width

let private columnTypeCastWidth width =
    width |> Option.map (fun value -> int (min value (uint32 Int32.MaxValue))) |> Option.defaultValue 1

let private castTargetType: Parser<CastTarget, unit> =
    choice
        [ attempt (keyword "SIGNED" >>. optional (keyword "INTEGER")) >>% TypedCast(TBigInt false, None)
          // `UNSIGNED` names the 64-bit unsigned domain, not `INT UNSIGNED`:
          // `CAST(-1 AS UNSIGNED)` is 18446744073709551615, and
          // `CAST(x AS SIGNED)` likewise round-trips the full BIGINT range.
          attempt (keyword "UNSIGNED" >>. optional (keyword "INTEGER")) >>% TypedCast(TBigInt true, None)
          keyword "NCHAR" >>. castWidth "CHAR" |>> (fun width -> AliasedCharCast(NationalChar, width))
          attempt (keyword "NATIONAL" >>. (keyword "CHARACTER" <|> keyword "CHAR"))
          >>. castWidth "CHAR" |>> (fun width -> AliasedCharCast(NationalChar, width))
          (keyword "CHAR" <|> keyword "CHARACTER") >>. castWidth "CHAR"
          |>> (fun width -> TypedCast(TChar(columnTypeCastWidth width), width))
          (keyword "BINARY" >>. castWidth "BINARY"
           |>> fun width -> TypedCast(TBinary(columnTypeCastWidth width), width))
          keyword "DECIMAL" >>. opt numericWidth
          |>> (fun size ->
              let precision, scale = size |> Option.defaultValue (10, None)
              TypedCast(TDecimal(precision, Option.defaultValue 0 scale, false), None))
          keyword "FLOAT" >>. opt numericWidth
          >>= (fun size ->
              match size with
              | Some(_, Some _) -> fail "FLOAT CAST target does not accept a scale"
              | Some(precision, None) ->
                  validateCastPrecision 53 precision
                  preturn (TypedCast((if precision > 24 then TDouble false else TFloat false), None))
              | None -> preturn (TypedCast(TFloat false, None)))
          (keyword "DOUBLE" >>. optional (keyword "PRECISION")) >>% TypedCast(TDouble false, None)
          keyword "REAL"
          >>= (fun _ ->
              preturn (TypedCast((if (activeOptions ()).RealAsFloat then TFloat false else TDouble false), None)))
          keyword "DATETIME" >>. optFsp
          |>> (fun fsp -> validateCastPrecision 6 fsp; TypedCast(TDateTime fsp, None))
          keyword "DATE" >>% TypedCast(TDate, None)
          keyword "TIME" >>. optFsp
          |>> (fun fsp -> validateCastPrecision 6 fsp; TypedCast(TTime fsp, None))
          keyword "YEAR" >>% TypedCast(TYear, None)
          keyword "JSON" >>% TypedCast(TJson, None) ]

/// `CAST(x AS CHAR CHARACTER SET cs)` retains the requested charset through
/// the same conversion path as `CONVERT(x USING cs)`.
let private castCharModifier: Parser<CharCastModifier, unit> =
    choice
        [ attempt (keyword "CHARACTER" >>. keyword "SET" >>. identifier) |>> CastCharsetName
          (keyword "CHARSET" >>. identifier) |>> CastCharsetName
          keyword "ASCII" >>% CastLegacyAlias AsciiChar
          keyword "UNICODE" >>% CastLegacyAlias UnicodeChar
          keyword "BINARY" >>% CastBinaryAttribute ]

let private castSourceExpression: Parser<Expr * int * int, unit> =
    pipe3 getPosition expr getPosition (fun first expression finish ->
        expression, int first.Index, int finish.Index)

let private castConversion e first finish target modifiers =
    let sourceText () =
        let state = parserState ()
        let start = sourcePosition state first
        let last = sourcePosition state finish
        state.SourceText.Substring(start, last - start).Trim()
    let validateCharset = function
        | CastCharsetName cs when Charset.tryFind cs |> Option.isNone ->
            raise (SemanticParseError(sprintf "Unknown character set: '%s'" cs))
        | _ -> ()
    let isBinary = function CastBinaryAttribute -> true | _ -> false
    let isCharset = function CastCharsetName _ | CastLegacyAlias _ -> true | _ -> false
    let invalid () = raise (SemanticParseError "Invalid CHAR cast modifiers")
    match target, modifiers with
    | TypedCast(TChar _, explicitLength), [ CastCharsetName cs ] ->
        validateCharset (CastCharsetName cs)
        CastCharset(e, explicitLength, cs)
    | TypedCast(TChar _, explicitLength), [ CastLegacyAlias alias ] -> CastCharAlias(e, explicitLength, alias)
    | TypedCast(TChar _, explicitLength), [] -> CastCharTarget(e, explicitLength, [])
    | TypedCast(TChar _, explicitLength), [ CastBinaryAttribute ] ->
        CastCharTarget(e, explicitLength, modifiers)
    | TypedCast(TChar _, explicitLength), [ first; second ]
        when (isBinary first && isCharset second) || (isCharset first && isBinary second) ->
        modifiers |> List.iter validateCharset
        CastCharTarget(e, explicitLength, modifiers)
    | AliasedCharCast(alias, explicitLength), [] -> CastCharAlias(e, explicitLength, alias)
    | TypedCast(TBinary _, explicitLength), [] -> CastAsBinary(e, explicitLength)
    | TypedCast(TDecimal(precision, scale, unsigned), _), [] ->
        if precision < 0 || scale < 0 then
            raise (SemanticParseError "Invalid DECIMAL cast precision or scale")
        elif precision > 65 then
            raise (SemanticParseError(sprintf "Too-big precision %d specified for '%s'. Maximum is 65." precision (sourceText ())))
        elif precision < scale then
            raise (SemanticParseError "For float(M,D), double(M,D) or decimal(M,D), M must be >= D (column '').")
        elif scale > 30 then
            raise (SemanticParseError(sprintf "Too big scale %d specified for column '%s'. Maximum is 30." scale (sourceText ())))
        Cast(e, TDecimal((if precision = 0 then 10 else precision), scale, unsigned))
    | TypedCast(columnType, _), [] -> Cast(e, columnType)
    | _ -> invalid ()

let private castExpr: Parser<Expr, unit> =
    attempt (
        functionKeyword "CAST" >>. castSourceExpression .>> keyword "AS" .>>. castTargetType
        .>>. many castCharModifier
        .>> sym ")"
    )
    |>> fun (((e, first, finish), target), charset) -> castConversion e first finish target charset

/// The comma form of CONVERT uses the same target grammar and result as CAST.
let private convertTypeExpr: Parser<Expr, unit> =
    // Commit after the comma: a malformed typed target is syntax, not a
    // user-defined CONVERT function call. The USING form has no comma.
    attempt (functionKeyword "CONVERT" >>. castSourceExpression .>> sym ",")
    .>>. castTargetType
    .>>. many castCharModifier
    .>> sym ")"
    |>> fun (((e, first, finish), target), charset) -> castConversion e first finish target charset

let private existsExpr: Parser<Expr, unit> =
    attempt (keyword "EXISTS" >>. sym "(" >>. selectQuery .>> sym ")")
    |>> fun query ->
        // MySQL omits the outer EXISTS bounds when it serializes a view definition.
        if (parserState ()).Context = SavedViewSyntax then
            let outerQuery =
                match query with
                | PlainSelect select -> SelectStmt.expressionQuery select
                | UnionSelect _ -> query

            match outerQuery with
            | PlainSelect select -> Exists { select with Limit = None; Offset = None }
            | UnionSelect(first, rest, orderBy, _, _) ->
                Exists(SelectStmt.ofExpressionQuery (UnionSelect(first, rest, orderBy, None, None)))
        else
            Exists(SelectStmt.ofExpressionQuery query)

/// `(SELECT ...)` used as a value — tried with `attempt` ahead of parenthesized expressions
/// since both start with `(`; a plain parenthesized expression never starts
/// with `SELECT` or `WITH`, so the two never compete once `selectWithCtes`
/// commits.
let private subqueryExpr: Parser<Expr, unit> =
    attempt (sym "(" >>. selectWithCtes .>> sym ")") |>> Subquery

/// `INTERVAL n UNIT` — only ever valid as a date-arithmetic function's
/// argument (`DATE_ADD(x, INTERVAL 1 DAY)`), but parsed here as a general
/// expression atom (rather than special-cased only inside a call's argument
/// list) since that's the one place it can occur and this is simpler than
/// threading a separate "date-function argument" grammar through just for
/// it. Encodes as `FuncCall("INTERVAL", [n; Lit(VString "DAY")])` — the unit
/// word is accepted as-is (uppercased) and not validated against MySQL's
/// real unit list, left for whatever date function reads it.
let private intervalAtom: Parser<Expr, unit> =
    attempt (keyword "INTERVAL" >>. expr .>>. (many1Satisfy2 isIdentStart isIdentChar .>> ws))
    |>> fun (n, unit) -> FuncCall("INTERVAL", [ n; Lit(VString(unit.ToUpperInvariant())) ])

/// `TIMESTAMPDIFF(unit, expr1, expr2)` / `TIMESTAMPADD(unit, n, expr)` —
/// the first argument is an *unquoted* unit keyword in real MySQL (`MONTH`,
/// not `'MONTH'`), which `funcCallAtom`'s general call-argument grammar
/// can't parse (every argument goes through `expr`, so a bare `MONTH` there
/// resolves as an ordinary column reference and fails with 1054). Same
/// trick `intervalAtom` already uses for `INTERVAL n UNIT` — parse the unit
/// word directly into a `Lit(VString ...)` and splice it in as the
/// function's first argument, ahead of `funcCallAtom` in `atom`'s `choice`
/// so it wins for these two names specifically.
let private timestampFuncAtom: Parser<Expr, unit> =
    attempt (
        ((keyword "TIMESTAMPDIFF" >>% "TIMESTAMPDIFF") <|> (keyword "TIMESTAMPADD" >>% "TIMESTAMPADD"))
        .>> sym "("
        .>>. (many1Satisfy2 isIdentStart isIdentChar .>> ws)
        .>> sym ","
        .>>. sepBy1 expr (sym ",")
        .>> sym ")"
    )
    |>> fun ((name, unit), args) -> FuncCall(name, Lit(VString(unit.ToUpperInvariant())) :: args)

let private getFormatAtom: Parser<Expr, unit> =
    attempt (
        keyword "GET_FORMAT" >>. sym "("
        >>. ((keyword "DATE" >>% "DATE") <|> (keyword "DATETIME" >>% "DATETIME") <|> (keyword "TIME" >>% "TIME"))
        .>> sym ","
        .>>. expr
        .>> sym ")"
    )
    |>> fun (kind, locale) -> FuncCall("GET_FORMAT", [ Lit(VString kind); locale ])

/// `EXTRACT(unit FROM expr)` — the unit is an unquoted keyword and the
/// separator is `FROM`, not a comma, so the generic call grammar can't reach
/// it; same splice-the-unit-in-as-argument-one trick as `timestampFuncAtom`.
let private extractAtom: Parser<Expr, unit> =
    attempt (functionKeyword "EXTRACT" >>. (many1Satisfy2 isIdentStart isIdentChar .>> ws) .>> keyword "FROM")
    .>>. expr
    .>> sym ")"
    |>> fun (unit, e) -> FuncCall("EXTRACT", [ Lit(VString(unit.ToUpperInvariant())); e ])

/// MySQL's temporal-literal grammar, which is *not* .NET's date parser:
/// year always comes first, any single punctuation character delimits
/// (`2020.1.2`, `2020@01@02`), and a delimiter-free run of 6/8 (date) or
/// 12/14 (datetime) digits is equally legal. Letters, spaces inside the
/// delimiter, and a fourth component are all rejected. Oracle-pinned against
/// 8.4.11, which answers 1525 for `'01/02/2020'` and `'Jan 5, 2020'` that
/// `DateOnly.TryParse` would happily (and wrongly) accept.
module private MySqlTemporal =
    /// A two-digit year is 2000s below 70, 1900s at or above it (MySQL's
    /// fixed pivot, not a sliding window).
    let private expandYear (y: int) (width: int) =
        if width > 2 then y
        elif y < 70 then 2000 + y
        else 1900 + y

    /// Splits on single punctuation delimiters, refusing letters, spaces and
    /// runs of two delimiters. `None` means the shape isn't delimited at all.
    let private delimitedText (expected: int) (s: string) : string[] option =
        let parts = ResizeArray<string>()
        let cur = Text.StringBuilder()
        let mutable ok = s.Length > 0 && Char.IsDigit s.[0]

        for c in s do
            if ok then
                if Char.IsDigit c then
                    if cur.Length = 4 then ok <- false else cur.Append c |> ignore
                elif Char.IsLetter c || Char.IsWhiteSpace c || cur.Length = 0 then
                    ok <- false
                elif parts.Count = expected - 1 then
                    ok <- false
                else
                    parts.Add(cur.ToString())
                    cur.Clear() |> ignore

        if ok then
            if cur.Length = 0 then ok <- false else parts.Add(cur.ToString())

        // No temporal component is wider than four digits, so a longer run is
        // malformed rather than an overflow waiting to happen in `int`.
        if ok && parts.Count = expected then
            Some(parts.ToArray())
        else
            None

    let private delimited (expected: int) (s: string) : int[] option =
        delimitedText expected s |> Option.map (Array.map int)

    let private allDigits (s: string) = s.Length > 0 && s |> Seq.forall Char.IsDigit

    /// The `y-m-d` triple, from either the delimited or the bare-digit shape.
    let private dateParts (s: string) : (int * int * int) option =
        match delimitedText 3 s with
        | Some [| y; m; d |] -> Some(expandYear (int y) y.Length, int m, int d)
        | _ when allDigits s && (s.Length = 6 || s.Length = 8) ->
            let w = s.Length - 4
            Some(expandYear (int (s.Substring(0, w))) w, int (s.Substring(w, 2)), int (s.Substring(w + 2, 2)))
        | _ -> None

    let tryDate (s: string) : DateOnly option =
        match dateParts s with
        | Some(y, m, d) when y >= 1 && y <= 9999 && m >= 1 && m <= 12 && d >= 1 && d <= DateTime.DaysInMonth(y, m) ->
            Some(DateOnly(y, m, d))
        | _ -> None

    /// Splits a trailing `.fraction` off, returning the microsecond count
    /// rounded to six digits plus the declared width; a bare trailing dot
    /// carries no fraction at all (`TIME '10:20:30.'` is `10:20:30`).
    let private splitFraction (s: string) : (string * int64 * int) option =
        match s.IndexOf '.' with
        | -1 -> Some(s, 0L, 0)
        | i ->
            let frac = s.Substring(i + 1)

            if frac = "" then Some(s.Substring(0, i), 0L, 0)
            elif not (allDigits frac) then None
            else
                let width = min frac.Length 6
                // Nine digits is more than enough to decide the sixth's rounding.
                let scaled =
                    Decimal.Parse("0." + frac.Substring(0, min frac.Length 9), CultureInfo.InvariantCulture) * 1000000M

                Some(s.Substring(0, i), int64 (Math.Round(scaled, MidpointRounding.AwayFromZero)), width)

    let tryDateTime (s: string) : DateTime option =
        match splitFraction s with
        | None -> None
        | Some(body, micros, _) ->
            let whole =
                if allDigits body && (body.Length = 12 || body.Length = 14) then
                    let w = body.Length - 10

                    match tryDate (body.Substring(0, w + 4)) with
                    | Some d ->
                        Some(d, int (body.Substring(w + 4, 2)), int (body.Substring(w + 6, 2)), int (body.Substring(w + 8, 2)))
                    | None -> None
                else
                    // Date and time are separated by 'T' or by one or more
                    // spaces; anything else between them is 1525.
                    let split = body.Split([| ' '; 'T'; 't' |], StringSplitOptions.RemoveEmptyEntries)

                    match split with
                    | [| datePart; timePart |] when body.IndexOfAny [| ' '; 'T'; 't' |] = datePart.Length ->
                        match tryDate datePart, delimited 3 timePart with
                        | Some d, Some [| h; mi; sec |] -> Some(d, h, mi, sec)
                        | _ -> None
                    | _ -> None

            match whole with
            | Some(d, h, mi, sec) when h < 24 && mi < 60 && sec < 60 ->
                Some(d.ToDateTime(TimeOnly(0, 0)).AddHours(float h).AddMinutes(float mi).AddSeconds(float sec).AddTicks(micros * 10L))
            | _ -> None

    let tryTime (s: string) : string option =
        let neg = s.StartsWith "-"
        let body = if neg || s.StartsWith "+" then s.Substring 1 else s

        let hms =
            match splitFraction body with
            | None -> None
            | Some(t, micros, width) ->
                let dayPart, clock =
                    match t.IndexOf ' ' with
                    | -1 -> Some 0, t
                    | i ->
                        let d = t.Substring(0, i)
                        let clock = t.Substring(i + 1).TrimStart()
                        // The `D HH:MM[:SS]` form needs a real clock after the
                        // day: `TIME '1 2'` is 1525, not 24:00:02.
                        (if allDigits d && d.Length <= 4 && clock.Contains ":" then Some(int d) else None), clock

                let comps =
                    if clock.Contains ":" then
                        match delimited 3 clock, delimited 2 clock with
                        | Some [| h; mi; sec |], _ -> Some(h, mi, sec)
                        | _, Some [| h; mi |] -> Some(h, mi, 0)
                        | _ -> None
                    elif allDigits clock && clock.Length <= 6 then
                        // A delimiter-free run reads right-to-left: seconds,
                        // then minutes, then hours (`'1005'` is 00:10:05).
                        let pad = clock.PadLeft(6, '0')
                        Some(int (pad.Substring(0, 2)), int (pad.Substring(2, 2)), int (pad.Substring(4, 2)))
                    else
                        None

                match dayPart, comps with
                | Some days, Some(h, mi, sec) when mi < 60 && sec < 60 -> Some(days * 24 + h, mi, sec, micros, width)
                | _ -> None

        match hms with
        | Some(h, mi, sec, micros, width) ->
            // Rounding the fraction up can carry into the seconds, and MySQL
            // then shows the full six digits (10:20:30.999999999 →
            // 10:20:31.000000).
            let carry = micros / 1000000L
            let micros, width = micros % 1000000L, (if carry > 0L then 6 else width)
            let total = int64 h * 3600L + int64 mi * 60L + int64 sec + carry

            if total > 838L * 3600L + 59L * 60L + 59L || (total = 838L * 3600L + 59L * 60L + 59L && micros > 0L) then
                None
            else
                let frac =
                    if width = 0 then
                        ""
                    else
                        sprintf ".%s" ((sprintf "%06d" micros).Substring(0, width))

                Some(
                    sprintf
                        "%s%02d:%02d:%02d%s"
                        (if neg && total > 0L then "-" else "")
                        (total / 3600L)
                        (total % 3600L / 60L)
                        (total % 60L)
                        frac
                )
        | None -> None

/// `DATE 'text'` / `TIME 'text'` / `TIMESTAMP 'text'` — SQL's typed temporal
/// literals. Folded to a `Lit` here rather than desugared to the same-named
/// function call, because MySQL *rejects* a malformed one (1525 "Incorrect
/// DATE value") where `DATE('...')` answers NULL with a warning; the literal
/// has to be validated where it's written. Only a string literal follows the
/// type word, so `DATE(x)`/`TIME(x)` calls are untouched.
///
/// Typed expressions retain the written fractional precision of temporal literals.
let private temporalLit: Parser<Expr, unit> =
    let asText v = match v with VString s -> s | _ -> ""

    attempt (
        ((keyword "TIMESTAMP" >>% "TIMESTAMP") <|> (keyword "DATE" >>% "DATE") <|> (keyword "TIME" >>% "TIME"))
        .>>. stringLit
    )
    >>= fun (kind, lit) ->
        let text = (asText lit).Trim()

        let refuse name =
            fail (sprintf "Incorrect %s value: '%s'" name text)

        match kind with
        | "DATE" ->
            match MySqlTemporal.tryDate text with
            | Some d -> preturn (Lit(VDate d))
            | None ->
                tryParseZeroDate text |> Option.orElseWith (fun () -> tryParseInvalidDate text)
                |> Option.map (VZeroDate >> Lit >> preturn)
                |> Option.defaultWith (fun () -> refuse "DATE")
        | "TIMESTAMP" ->
            match tryParseDateTimeOffset text with
            | ParsedDateTimeOffset _ -> preturn (Cast(Lit(VString text), TDateTime(dateTimeFractionalPrecision text)))
            | InvalidDateTimeOffset
            | ZeroDateTimeOffset -> refuse "DATETIME"
            | NoDateTimeOffset ->
                let typed value = Cast(Lit value, TDateTime(dateTimeFractionalPrecision text))
                match MySqlTemporal.tryDateTime text with
                | Some dt -> preturn (typed (VDateTime dt))
                | None ->
                    tryParseZeroDateTime text |> Option.orElseWith (fun () -> tryParseInvalidDateTime text)
                    |> Option.map (VZeroDateTime >> typed >> preturn)
                    |> Option.defaultWith (fun () -> refuse "DATETIME")
        | _ ->
            match MySqlTemporal.tryTime text with
            | Some normalized ->
                let separator = normalized.LastIndexOf '.'
                let fsp = if separator < 0 then 0 else normalized.Length - separator - 1

                match tryParseTimeValue normalized with
                | Some value -> preturn (Cast(Lit(VTime value), TTime fsp))
                | None -> refuse "TIME"
            | None -> refuse "TIME"

// NAME_CONST validates syntax before folding can erase negation or Boolean literals.
let private parenthesizedLiteral parser =
    let nested, nestedRef = createParserForwardedToRef<unit, unit> ()
    nestedRef.Value <- attempt parser <|> (sym "+" >>. nested) <|> between (sym "(") (sym ")") nested
    nested

let private nameConstNameSyntax =
    parenthesizedLiteral ((attempt temporalLit >>% ()) <|> (introducedStringLit >>% ()) <|> (literalValue >>% ()))

let private collationName =
    identifier <|> (stringLit |>> function VString name -> name | _ -> "")

let private nameConstValueSyntax =
    let literal =
        parenthesizedLiteral (
            notFollowedBy (keyword "TRUE" <|> keyword "FALSE")
            >>. ((introducedStringLit >>% ()) <|> (literalValue >>% ())))
    parenthesizedLiteral (
        attempt (literal .>> keyword "COLLATE" .>> collationName)
        <|> (sym "-" >>. literal)
        <|> literal)

nameConstArgumentsRef.Value <-
    sepBy (withSkippedString (fun source expression -> source, expression) expr) (sym ",")
    .>> followedBy (sym ")")
    >>= fun arguments ->
        let accepts parser source =
            if exceedsHighNotDepth source then false
            else
                match run (parser .>> eof) source with
                | Success _ -> true
                | _ -> false
        match arguments with
        | [ nameSource, name; valueSource, value ] ->
            if not (accepts nameConstNameSyntax nameSource && accepts nameConstValueSyntax valueSource) then
                raise (SemanticParseError "Incorrect arguments to NAME_CONST")
            else preturn [ name; value ]
        | _ -> raise (SemanticParseError "Incorrect parameter count in the call to native function 'NAME_CONST'")

let private caseWhenThen: Parser<Expr * Expr, unit> = (keyword "WHEN" >>. expr .>> keyword "THEN") .>>. expr

/// `CASE WHEN cond THEN result ... [ELSE result] END` (searched form) and
/// `CASE subject WHEN value THEN result ... [ELSE result] END` (simple
/// form) share their branch production. The searched form is tried first so
/// `WHEN (` cannot be mistaken for a function call used as a simple subject.
let private caseExpr: Parser<Expr, unit> =
    let branches = many1 caseWhenThen .>>. opt (keyword "ELSE" >>. expr)
    let searched = attempt branches |>> fun (whens, fallback) -> Case(None, whens, fallback)
    let simple = expr .>>. branches |>> fun (subject, (whens, fallback)) -> Case(Some subject, whens, fallback)

    keyword "CASE" >>. (searched <|> simple) .>> keyword "END"

/// Paren-less `CURRENT_USER` — MySQL's one niladic user function callable
/// without `()` in expressions (TablePlus/phpMyAdmin both emit `SELECT
/// CURRENT_USER`), which would otherwise parse as a column reference below.
/// `CURRENT_USER()` still goes through `funcCallAtom`.
let private currentUserAtom: Parser<Expr, unit> =
    attempt (keyword "CURRENT_USER" .>> notFollowedBy (pstring "(")) >>% FuncCall("CURRENT_USER", [])

let private niladicTimeAtom: Parser<Expr, unit> =
    [ "CURRENT_DATE", "CURRENT_DATE"
      "CURRENT_TIME", "CURRENT_TIME"
      "CURRENT_TIMESTAMP", "CURRENT_TIMESTAMP"
      "LOCALTIME", "LOCALTIME"
      "LOCALTIMESTAMP", "LOCALTIMESTAMP"
      "UTC_DATE", "UTC_DATE"
      "UTC_TIME", "UTC_TIME"
      "UTC_TIMESTAMP", "UTC_TIMESTAMP" ]
    |> List.map (fun (keywordName, functionName) -> attempt (keyword keywordName .>> notFollowedBy (pstring "(") >>% FuncCall(functionName, [])))
    |> choice

/// A bare word: a column, a qualified `t.col` (or `t.*`, `Star(Some "t")`),
/// or a function call if followed by `(args)` (handled by `funcCallAtom`
/// above, tried first so a reserved-word function name still parses).
let private identAtom: Parser<Expr, unit> =
    currentUserAtom
    <|> niladicTimeAtom
    <|> funcCallAtom
    <|> attempt (
        identifierWord .>> ws .>> sym "."
        .>>. ((pstring "*" >>. ws >>% Choice1Of2()) <|> (qualifiedIdentifier |>> Choice2Of2))
        |>> function
            | name, Choice1Of2() -> Star(Some name)
            | name, Choice2Of2 col -> QualifiedCol(name, col)
    )
    <|> (identifier
         >>= fun name ->
             choice
                 [ sym "."
                   >>. ((pstring "*" >>. ws >>% Star(Some name))
                        <|> (qualifiedIdentifier |>> fun col -> QualifiedCol(name, col)))
                   preturn (Col name) ])

/// `?` parameter placeholder, numbered by SQL-text position. The counter
/// stays out of FParsec user state, so every parser keeps its `unit` state and
/// the placeholder index rides in the AST node instead.

let private placeholderAtom: Parser<Expr, unit> =
    pchar '?' .>> ws
    |>> (fun _ ->
        let state = parserState ()
        let n = state.PlaceholderCount
        state.PlaceholderCount <- n + 1
        Placeholder n)

/// User-variable names are case-insensitive but otherwise opaque to the
/// expression evaluator. MySQL permits punctuation and whitespace when the
/// name is backtick-, single-, or double-quoted; double quotes remain a
/// user-variable delimiter under ANSI_QUOTES.
let private userVariableTarget: Parser<UserVariableRef, unit> =
    let quotedName quote =
        pchar quote >>. manyStrings (quotedStringChar quote) .>> pchar quote

    ((pchar '@'
      >>. choice
              [ attempt backtickIdent
                attempt (quotedName '\'')
                attempt (quotedName '"')
                many1Satisfy (fun c -> isIdentChar c || c = '.' || c = '$')
                notFollowedBy (pchar '@') >>% "" ])
     |> withSkippedString (fun sql name ->
         { Name = name.ToLowerInvariant()
           Sql = sql
           PreparedType = None }))
    .>> ws

let private variableAtom: Parser<Expr, unit> =
    let systemVariable =
        pstring "@@"
        >>. opt (attempt ((pstringCI "GLOBAL" <|> pstringCI "SESSION")
                          |> withSkippedString (fun spelling _ -> spelling)
                          .>> pchar '.'))
        .>>. (many1Satisfy isIdentChar .>> ws)
        |>> SystemVariable

    let userVariable = userVariableTarget |>> UserVariable
    attempt systemVariable <|> userVariable

/// `MATCH (col [, col ...]) AGAINST ('query' [modifier])` — the modifier
/// keywords aren't expressions, so like `timestampFuncAtom` below this is
/// its own atom rather than a `funcCallAtom` name. The default (no
/// modifier) is natural language mode; `WITH QUERY EXPANSION` with or
/// without the leading `IN NATURAL LANGUAGE MODE` is the same mode.
let private matchAgainstAtom: Parser<Expr, unit> =
    let matchColumn =
        identifier .>>. opt (sym "." >>. qualifiedIdentifier)
        |>> function
            | qualifier, Some name -> { Qualifier = Some qualifier; Name = name }
            | name, None -> { Qualifier = None; Name = name }

    let modifier =
        choice
            [ attempt (
                  keyword "IN" >>. keyword "NATURAL" >>. keyword "LANGUAGE" >>. keyword "MODE"
                  >>. opt (keyword "WITH" >>. keyword "QUERY" >>. keyword "EXPANSION")
              )
              |>> fun qe -> if qe.IsSome then QueryExpansion else NaturalLanguage
              attempt (keyword "IN" >>. keyword "BOOLEAN" >>. keyword "MODE") >>% BooleanMode
              attempt (keyword "WITH" >>. keyword "QUERY" >>. keyword "EXPANSION") >>% QueryExpansion ]

    // The argument must be a constant (a bound `?` counts; a bare column
    // reference parses so the executor can answer 1210 like MySQL) — full
    // `expr` would swallow the `IN NATURAL LANGUAGE MODE` modifier as an
    // `IN (...)` comparison.
    let againstArg =
        choice [ concatenatedStringLit |>> Lit; numberExpr; placeholderAtom; identifier |>> Col ]

    (keyword "MATCH" >>. sym "(" >>. sepBy1 matchColumn (sym ",") .>> sym ")"
     .>> keyword "AGAINST"
     .>> sym "("
     .>>. againstArg
     .>>. opt modifier
     .>> sym ")")
    |>> fun ((cols, query), mode) -> MatchAgainst(cols, query, mode |> Option.defaultValue NaturalLanguage)

let private atom: Parser<Expr, unit> =
    choice
        [ subqueryExpr
          parenthesizedExpr
          starAtom
          castExpr
          convertTypeExpr
          existsExpr
          caseExpr
          intervalAtom
          matchAgainstAtom
          timestampFuncAtom
          getFormatAtom
          extractAtom
          temporalLit
          windowCallAtom
          groupConcatAtom
          introducedBinaryLit |>> Lit
          bitBytesLit |>> Lit
          numberExpr
          hexBytesLit |>> Lit
          nationalStringLit |>> fun value ->
              let value =
                  match value with
                  | VString text -> Value.encodedString "utf8mb3" (Text.Encoding.UTF8.GetBytes text)
                  | value -> value
              IntroducedLiteral(value, "utf8mb3", NationalIntroducer)
          introducedStringLit
          concatenatedStringLit |>> fun value ->
              match (activeOptions ()).LiteralCollation with
              | Some collation ->
                  let charset = Collation.charsetOfCollation collation |> Charset.canonicalName
                  let value =
                      match value with
                      | VString text when charset = "utf8mb3" ->
                          Value.encodedString charset (Text.Encoding.UTF8.GetBytes text)
                      | value -> value
                  ConnectionLiteral(value, collation)
              | None -> Lit value
          keyword "NULL" >>% Lit VNull
          keyword "TRUE" >>% Lit(VInt 1L)
          keyword "FALSE" >>% Lit(VInt 0L)
          placeholderAtom
          variableAtom
          identAtom ]
    <?> "expression"

/// `col->'$.path'` / `col->>'$.path'` — MySQL's JSON path-extraction
/// operators, desugared at parse time into ordinary function calls
/// (`JSON_EXTRACT`, and `->>` additionally unquotes the result) rather than
/// adding an `Expr` case: they're pure sugar over a function pair the
/// registry already needs to provide, so the executor only ever sees a
/// `FuncCall` either way. Postfix and left-associative (chains `many`), tried
/// at the atom level (rather than as an `opp` infix operator) since the
/// right-hand side is always a string literal path, never a general
/// expression.
let private jsonArrowAtom: Parser<Expr, unit> =
    atom
    >>= fun a ->
        many (
            choice
                [ sym "->>" >>. stringLit |>> fun p e -> FuncCall("JSON_UNQUOTE", [ FuncCall("JSON_EXTRACT", [ e; Lit p ]) ])
                  sym "->" >>. stringLit |>> fun p e -> FuncCall("JSON_EXTRACT", [ e; Lit p ]) ]
        )
        |>> List.fold (fun acc f -> f acc) a

/// Numeric operators share one precedence parser. Operators without an
/// `Ast.Op` case desugar to internal scalar calls, keeping evaluation and
/// metadata in the same paths as ordinary functions.
let private opp = OperatorPrecedenceParser<Expr, unit, unit>()
let private arithExpr = opp.ExpressionParser

/// `expr COLLATE name` — a postfix on the arithmetic term (`a + b COLLATE c`
/// is `a + (b COLLATE c)` in MySQL), validated against the collation
/// registry here; the tag rides the `Collate` AST node into `Executor`,
/// where comparisons resolve it.
let private collateTerm: Parser<Expr, unit> =
    let explicitCollation =
        keyword "COLLATE" >>. collationName
        >>= fun name ->
            match Collation.tryFind name with
            | Some _ -> preturn name
            | None -> fail (sprintf "Unknown collation '%s'" name)

    // BINARY is a conversion; postfix COLLATE annotations retain their nesting.
    ((attempt (keyword "BINARY" >>. jsonArrowAtom) |>> BinaryCast)
     <|> jsonArrowAtom)
    .>>. many explicitCollation
    |>> fun (expression, names) -> List.fold (fun value name -> Collate(value, name)) expression names

opp.TermParser <- collateTerm
let private singlePipeBoundary = notFollowedBy (pchar '|') >>. ws
let private concatOperatorToken = "\u001f"

let private concatOperatorBoundary: Parser<unit, unit> =
    ws |> whenOption _.PipesAsConcat "PIPES_AS_CONCAT is disabled"

let private highNotBoundary: Parser<unit, unit> =
    nextCharSatisfiesNot isIdentChar
    >>. ws
    |> whenOption _.HighNotPrecedence "HIGH_NOT_PRECEDENCE is disabled"

opp.AddOperator(
    InfixOperator("|", singlePipeBoundary, 1, Associativity.Left, (fun a b -> FuncCall("BITWISE_OR", [ a; b ])))
)
opp.AddOperator(InfixOperator("^", ws, 2, Associativity.Left, (fun a b -> FuncCall("BITWISE_XOR", [ a; b ]))))
opp.AddOperator(InfixOperator("&", ws, 3, Associativity.Left, (fun a b -> FuncCall("BITWISE_AND", [ a; b ]))))
opp.AddOperator(InfixOperator("<<", ws, 4, Associativity.Left, (fun a b -> FuncCall("BITWISE_SHIFT_LEFT", [ a; b ]))))
opp.AddOperator(InfixOperator(">>", ws, 4, Associativity.Left, (fun a b -> FuncCall("BITWISE_SHIFT_RIGHT", [ a; b ]))))
opp.AddOperator(InfixOperator("+", ws, 5, Associativity.Left, (fun a b -> BinOp(Add, a, b))))
opp.AddOperator(
    InfixOperator(
        "-",
        ws,
        5,
        Associativity.Left,
        (fun a b -> BinOp((if (activeOptions ()).NoUnsignedSubtraction then SignedSub else Sub), a, b))
    )
)
opp.AddOperator(InfixOperator("*", ws, 6, Associativity.Left, (fun a b -> BinOp(Mul, a, b))))
opp.AddOperator(InfixOperator("/", ws, 6, Associativity.Left, (fun a b -> BinOp(Div, a, b))))
opp.AddOperator(InfixOperator("%", ws, 6, Associativity.Left, (fun a b -> FuncCall("MOD", [ a; b ]))))

let private keywordCaseVariants word =
    word
    |> Seq.fold
        (fun prefixes character ->
            prefixes
            |> List.collect (fun prefix ->
                [ prefix + string (Char.ToUpperInvariant character)
                  prefix + string (Char.ToLowerInvariant character) ]))
        [ "" ]
    |> List.distinct

let private addKeywordOperator word projection =
    let boundary: Parser<unit, unit> = nextCharSatisfiesNot isIdentChar >>. ws

    keywordCaseVariants word
    |> List.iter (fun spelling ->
        opp.AddOperator(InfixOperator(spelling, boundary, 6, Associativity.Left, projection)))

// FParsec's operator parser matches spelling case-sensitively. Registering
// the finite variants keeps keyword operators case-insensitive without a
// per-query rewriting pass; the boundary preserves identifiers such as
// `div_price`, and the term parser still claims `MOD(...)` as a call.
addKeywordOperator "DIV" (fun left right -> BinOp(IntDiv, left, right))
addKeywordOperator "MOD" (fun left right -> FuncCall("MOD", [ left; right ]))
/// Unary minus. On a *literal* the sign is part of the literal, the way
/// MySQL's own lexer reads it — `-9223372036854775808` is BIGINT's signed
/// minimum and `-18446744073709551615` an exact DECIMAL, where the general
/// `0 - x` desugaring would subtract from the `BIGINT UNSIGNED` those digits
/// parse as and leave the unsigned domain (error 1690).
///
/// Other operands retain a unary node because negation and subtraction
/// derive different decimal result precision.
let private negateExpr (e: Expr) : Expr =
    match e with
    | Lit(VInt i) -> Lit(VInt(-i))
    | Lit(VUInt u) when u <= uint64 Int64.MaxValue -> Lit(VInt(-(int64 u)))
    | Lit(VUInt u) when u = 9223372036854775808UL -> Lit(VInt Int64.MinValue)
    | Lit(VUInt u) -> Lit(VDecimal(-(decimal u)))
    | Lit(VDecimal d) -> Lit(VDecimal(-d))
    | Lit(VDouble d) -> Lit(VDouble(-d))
    | _ -> Neg e

opp.AddOperator(PrefixOperator("-", ws, 7, true, negateExpr))
opp.AddOperator(PrefixOperator("+", ws, 7, true, id))
opp.AddOperator(PrefixOperator("~", ws, 7, true, (fun value -> FuncCall("BITWISE_NOT", [ value ]))))
opp.AddOperator(PrefixOperator("NOT", highNotBoundary, 7, true, Not))
opp.AddOperator(
    InfixOperator(
        concatOperatorToken,
        concatOperatorBoundary,
        7,
        Associativity.Left,
        (fun a b -> FuncCall("CONCAT", [ a; b ]))
    )
)

do positionOperandRef.Value <- arithExpr

/// `IN (SELECT ...)` vs. `IN (expr, expr, ...)` — both start with `(`, so
/// the subquery form is tried first (`attempt`ed since `selectWithCtes`
/// commits on its leading `SELECT` keyword the same way `subqueryExpr`
/// does) before falling back to the literal candidate list.
let private inCandidates: Parser<Choice<SelectStmt, Expr list>, unit> =
    sym "(" >>. (attempt (selectWithCtes |>> Choice1Of2) <|> (sepBy1 expr (sym ",") |>> Choice2Of2)) .>> sym ")"

let private betweenTail: Parser<Expr * Expr, unit> = (arithExpr .>> keyword "AND") .>>. arithExpr

/// The optional `ESCAPE '<c>'` tail on a `LIKE` predicate, naming the
/// character that un-wildcards a literal `%`/`_` in the pattern (MySQL
/// default: backslash). `None` means "use the default" — covers both a
/// missing clause and the rare `ESCAPE ''` (MySQL then disables escaping
/// entirely, which `likeToRegex`'s no-escape-char behavior can't express
/// separately from "default", but nobody writes that in practice).
let private escapeClause: Parser<char option, unit> =
    opt (keyword "ESCAPE" >>. stringLit)
    |>> Option.bind (function
        | VString s when s.Length > 0 -> Some s.[0]
        | _ -> None)

/// Comparisons and the `IS NULL` / `LIKE` / `IN` / `BETWEEN` predicates,
/// all sitting at the same precedence just above arithmetic. The `NOT
/// LIKE`/`NOT IN`/`NOT BETWEEN` forms desugar to `Not (Like ...)` etc.
/// since `Ast.Expr` doesn't carry negated variants of its own.
let private compareOp: Parser<Op, unit> =
    choice
        [ pstring "<=>" >>% NullSafeEq
          pstring "<=" >>% Lte
          pstring ">=" >>% Gte
          pstring "<>" >>% Neq
          pstring "!=" >>% Neq
          pstring "=" >>% Eq
          pstring "<" >>% Lt
          pstring ">" >>% Gt ]
    .>> ws

/// `ANY` and `SOME` are aliases; keeping that normalization in the parser
/// makes execution a two-case universal/existential fold.
let private quantifier: Parser<Quantifier, unit> =
    (keyword "ANY" >>% Any)
    <|> (keyword "SOME" >>% Any)
    <|> (keyword "ALL" >>% All)

let private quantifiedComparison: Parser<Op * Quantifier * SelectStmt, unit> =
    let comparisonOp =
        choice
            [ pstring "<=" >>% Lte
              pstring ">=" >>% Gte
              pstring "<>" >>% Neq
              pstring "!=" >>% Neq
              pstring "=" >>% Eq
              pstring "<" >>% Lt
              pstring ">" >>% Gt ]
        .>> ws

    comparisonOp .>>. quantifier .>>. between (sym "(") (sym ")") selectWithCtes
    |>> fun ((op, quantifier), select) -> op, quantifier, select

let private comparisonExpr: Parser<Expr, unit> =
    arithExpr
    >>= fun left ->
        let inExpr xs =
            match xs with
            | Choice1Of2 sel -> InSubquery(left, sel)
            | Choice2Of2 candidates -> In(left, candidates)

        choice
            [ attempt (keyword "IS" >>. keyword "NOT" >>. keyword "NULL") >>% IsNotNull left
              attempt (keyword "IS" >>. keyword "NULL") >>% IsNull left
              attempt (keyword "IS" >>. keyword "NOT" >>. keyword "TRUE") >>% Not(IsTrue left)
              attempt (keyword "IS" >>. keyword "NOT" >>. keyword "FALSE") >>% Not(IsFalse left)
              attempt (keyword "IS" >>. keyword "TRUE") >>% IsTrue left
              attempt (keyword "IS" >>. keyword "FALSE") >>% IsFalse left
              attempt (keyword "NOT" >>. keyword "LIKE" >>. keyword "BINARY") >>. arithExpr .>>. escapeClause
              |>> fun (p, esc) -> Not(Like(left, p, true, esc))
              attempt (keyword "LIKE" >>. keyword "BINARY") >>. arithExpr .>>. escapeClause
              |>> fun (p, esc) -> Like(left, p, true, esc)
              attempt (keyword "NOT" >>. keyword "LIKE") >>. arithExpr .>>. escapeClause
              |>> fun (p, esc) -> Not(Like(left, p, false, esc))
              keyword "LIKE" >>. arithExpr .>>. escapeClause |>> fun (p, esc) -> Like(left, p, false, esc)
              attempt (keyword "NOT" >>. (keyword "REGEXP" <|> keyword "RLIKE")) >>. arithExpr
              |>> fun p -> Not(Regexp(left, p))
              (keyword "REGEXP" <|> keyword "RLIKE") >>. arithExpr |>> fun p -> Regexp(left, p)
              attempt (keyword "NOT" >>. keyword "IN") >>. inCandidates |>> (inExpr >> Not)
              keyword "IN" >>. inCandidates |>> inExpr
              attempt (keyword "NOT" >>. keyword "BETWEEN") >>. betweenTail
              |>> fun (lo, hi) -> Not(Between(left, lo, hi))
              keyword "BETWEEN" >>. betweenTail |>> fun (lo, hi) -> Between(left, lo, hi)
              attempt (keyword "SOUNDS" >>. keyword "LIKE") >>. arithExpr
              |>> fun right -> BinOp(Eq, FuncCall("SOUNDEX", [ left ]), FuncCall("SOUNDEX", [ right ]))
              attempt (keyword "MEMBER" >>. keyword "OF") >>. between (sym "(") (sym ")") arithExpr
              |>> fun array -> FuncCall("JSON_MEMBER_OF", [ left; array ])
              attempt quantifiedComparison |>> fun (op, quantifier, select) -> QuantifiedComparison(left, op, quantifier, select)
              compareOp .>>. arithExpr |>> fun (op, right) -> BinOp(op, left, right)
              preturn left ]

/// `NOT` sits between `AND` and comparisons: `NOT a = b` is `NOT (a = b)`,
/// but `a AND NOT b` negates only `b`. Forward-referenced like `expr` above,
/// since `let rec` on a parser *value* (rather than a function) would
/// evaluate the right-hand side eagerly and see itself undefined.
let private notExpr, notExprRef = createParserForwardedToRef<Expr, unit> ()

notExprRef.Value <-
    depthGuard (fun stream ->
        if (activeOptions ()).HighNotPrecedence then
            comparisonExpr stream
        else
            ((keyword "NOT" >>. notExpr |>> Not) <|> comparisonExpr) stream)

let private andExpr: Parser<Expr, unit> =
    chainl1 notExpr (keyword "AND" >>% fun a b -> BinOp(And, a, b))

/// `XOR` sits between `OR` and `AND` in MySQL's precedence table, and is
/// left-associative — oracle-verified: `1 XOR 1 OR 1` is 1 (so XOR binds
/// tighter than OR) and `1 XOR 1 AND 0` is 1 (so AND binds tighter still).
let private xorExpr: Parser<Expr, unit> =
    chainl1 andExpr (keyword "XOR" >>% fun a b -> BinOp(Xor, a, b))

let private orExpr: Parser<Expr, unit> =
    let logicalOr = (keyword "OR" <|> sym "||") >>% fun a b -> BinOp(Or, a, b)
    chainl1 xorExpr logicalOr

let private assignmentExpr: Parser<Expr, unit> =
    attempt (userVariableTarget .>> sym ":=" .>>. expr)
    |>> AssignUserVariable
    <|> orExpr

do exprRef.Value <- depthGuard assignmentExpr

type private ColMod =
    | MNotNull
    | MNull
    | MDefault of ColumnDefault
    | MAutoIncrement
    | MPrimaryKey
    | MUnique
    | MGenerated of Expr * GeneratedKind
    /// A validated `COLLATE name` — the column's collation, resolved against
    /// the registry at parse time so an unknown name is a clean error.
    | MCollate of string
    /// A validated `CHARACTER SET name` (utf8mb4/latin1/ascii).
    | MCharset of string
    | MSrid of uint32
    | MBinary
    | MOnUpdateCurrentTimestamp
    | MCheck of name: string option * expression: Expr * enforced: bool
    | MComment of string

// Stored schema expressions retain charset defaults; only explicit COLLATE retains a custom collation.
let private schemaExpression =
    expr |>> Expression.rewrite (function
        | ConnectionLiteral(value, collation) ->
            Some(IntroducedLiteral(value, Collation.charsetOfCollation collation, ResolvedIntroducer))
        | _ -> None)

/// `CURRENT_TIMESTAMP[(N)]` — the `(N)` is accepted and dropped: MySQL
/// requires it to match the column's own declared fsp, and the default is
/// evaluated at that declared fsp regardless (`Storage.evalDefault`).
let private defaultValueLit: Parser<ColumnDefault, unit> =
    let negativeNumber =
        sym "-"
        >>. numberLit
        >>= function
            | VInt value when value = Int64.MinValue -> preturn (VDecimal(-(decimal value)))
            | VInt value -> preturn (VInt(-value))
            | VUInt value when value = 9223372036854775808UL -> preturn (VInt Int64.MinValue)
            | VUInt value -> preturn (VDecimal(-(decimal value)))
            | VDecimal value -> preturn (VDecimal(-value))
            | VDouble value -> preturn (VDouble(-value))
            | _ -> fail "a numeric default must follow '-'"

    // MariaDB dumps emit the function-call spelling `current_timestamp()`;
    // the empty parens are the same as none.
    (keyword "CURRENT_TIMESTAMP" >>. optional (attempt widthLen) >>. optional (sym "(" >>. sym ")") >>% DCurrentTimestamp)
    <|> attempt (between (sym "(") (sym ")") schemaExpression |>> DExpression)
    <|> attempt (negativeNumber |>> DConst)
    <|> (literalValue |>> DConst)

/// A charset/collation name — Laravel emits `COLLATE 'utf8mb4_unicode_ci'`
/// (quoted) at the table level but a bare identifier at the column level, so
/// this accepts either.
let private identOrString: Parser<string, unit> =
    identifier <|> (stringLit |>> (function VString s -> s | _ -> ""))

/// `[GENERATED ALWAYS] AS (expr) [VIRTUAL | STORED]` — a computed column
/// (`char(16) ... AS (UNHEX(MD5(\`key\`)))`, Laravel Pulse's dedup key hash).
/// Reuses the full `expr` grammar (arbitrary nested function calls), and the
/// parsed `Expr` is kept on `ColumnDef.Generated` for `Executor`/`Storage`
/// to evaluate on insert/update, alongside the VIRTUAL/STORED kind
/// (VIRTUAL when omitted, matching MySQL).
let private generatedColumn: Parser<Expr * GeneratedKind, unit> =
    optional (keyword "GENERATED" >>. keyword "ALWAYS")
    >>. keyword "AS"
    >>. sym "("
    >>. schemaExpression
    .>> sym ")"
    .>>. (opt ((keyword "VIRTUAL" >>% Virtual) <|> (keyword "STORED" >>% Stored))
          |>> Option.defaultValue Virtual)

/// Character sets accepted in DDL; parsed names are normalized to lowercase.
let private charsetDeprecations (charset: string) =
    match charset.ToLowerInvariant() with
    | "utf8" -> [ Utf8CharsetAlias ]
    | "utf8mb3" -> [ Utf8mb3Charset ]
    | _ -> []

let private knownCharset: Parser<string, unit> =
    identOrString
    >>= fun name ->
        match Charset.tryFind name with
        | Some _ -> preturn (name.ToLowerInvariant())
        | None -> fail (sprintf "Unknown character set: '%s'" name)

let private checkEnforcement: Parser<bool, unit> =
    opt ((attempt (keyword "NOT" >>. keyword "ENFORCED") >>% false) <|> (keyword "ENFORCED" >>% true))
    |>> Option.defaultValue true

let private checkDefinition: Parser<string option * Expr * bool, unit> =
    (opt (attempt (keyword "CONSTRAINT" >>. opt identifier)) |>> Option.flatten)
    .>> keyword "CHECK"
    .>>. between (sym "(") (sym ")") schemaExpression
    .>>. checkEnforcement
    |>> fun ((name, expression), enforced) -> name, expression, enforced

let private characterTypeMod: Parser<ColMod, unit> =
    choice
        [ attempt (keyword "CHARACTER" >>. keyword "SET" <|> keyword "CHARSET") >>. knownCharset |>> MCharset
          keyword "BINARY" >>% MBinary
          keyword "COLLATE"
          >>. identOrString
          >>= fun name ->
              match Collation.tryFind name with
              | Some _ -> preturn (MCollate name)
              | None -> fail (sprintf "Unknown collation '%s'" name) ]

let private characterMetadata mods =
    let charset =
        mods
        |> List.tryPick (function
            | MCharset value -> Some value
            | _ -> None)
        |> Option.orElseWith (fun () ->
            mods
            |> List.tryPick (function
                | MCollate collation -> Some(Collation.charsetOfCollation collation)
                | _ -> None))

    let collation =
        mods
        |> List.tryPick (function
            | MCollate value -> Some value
            | _ -> None)
        |> Option.orElseWith (fun () ->
            if List.contains MBinary mods then
                match charset |> Option.map _.ToLowerInvariant() with
                | Some "ascii" -> Some "ascii_bin"
                | Some "latin1" -> Some "latin1_bin"
                | Some "utf8"
                | Some "utf8mb3" -> Some "utf8mb3_bin"
                | Some "binary" -> Some "binary"
                | _ -> Some "utf8mb4_bin"
            else
                None)

    charset, collation

let private colMod: Parser<ColMod, unit> =
    choice
        [ attempt (checkDefinition |>> MCheck)
          attempt (keyword "NOT" >>. keyword "NULL") >>% MNotNull
          keyword "NULL" >>% MNull
          keyword "DEFAULT" >>. defaultValueLit |>> MDefault
          keyword "AUTO_INCREMENT" >>% MAutoIncrement
          attempt (keyword "PRIMARY" >>. keyword "KEY") >>% MPrimaryKey
          keyword "UNIQUE" >>. optional (keyword "KEY") >>% MUnique
          attempt (
              keyword "ON" >>. keyword "UPDATE" >>. keyword "CURRENT_TIMESTAMP"
              >>. optional (attempt widthLen)
              >>. optional (sym "(" >>. sym ")")
          )
          >>% MOnUpdateCurrentTimestamp
          keyword "COMMENT" >>. stringLit |>> (function VString text -> MComment text | _ -> MComment "")
          keyword "SRID"
          >>. (puint64 .>> ws)
          >>= fun value ->
              if value <= uint64 UInt32.MaxValue then
                  preturn (MSrid(uint32 value))
              else
                  fail "SRID value is out of range"
          attempt characterTypeMod
          attempt generatedColumn |>> MGenerated ]

let private parsedColumnDef: Parser<ColumnDef * CheckConstraintDef list, unit> =
    (identifier .>>. columnTypeWithDisplay .>>. many colMod)
    |>> fun ((name, (ty, numericDisplay)), mods) ->
        let charset, collation = characterMetadata mods

        let column =
            { Name = name
              Type = ty
              NumericDisplay = numericDisplay
              Nullable = not (List.contains MNotNull mods)
              Default = mods |> List.tryPick (function MDefault v -> Some v | _ -> None)
              AutoIncrement = List.contains MAutoIncrement mods
              PrimaryKey = List.contains MPrimaryKey mods
              Unique = List.contains MUnique mods
              OnUpdateCurrentTimestamp = List.contains MOnUpdateCurrentTimestamp mods
              Generated = mods |> List.tryPick (function MGenerated(e, k) -> Some(e, k) | _ -> None)
              Comment = mods |> List.rev |> List.tryPick (function MComment text -> Some text | _ -> None) |> Option.defaultValue ""
              Collation = collation
              Charset = charset
              ExpressionCollation = None
              Srid = mods |> List.rev |> List.tryPick (function MSrid value -> Some value | _ -> None) }

        let checks =
            mods
            |> List.choose (function
                | MCheck(checkName, expression, enforced) ->
                    Some
                        { Name = checkName
                          Expression = expression
                          Enforced = enforced
                          Column = Some name }
                | _ -> None)

        column, checks

let private columnDef: Parser<ColumnDef, unit> = parsedColumnDef |>> fst

/// `AFTER col` / `FIRST` after an `ADD`/`MODIFY`/`CHANGE COLUMN` —
/// `PositionDefault` when neither is written.
let private colPosition: Parser<ColumnPosition, unit> =
    opt ((keyword "AFTER" >>. identifier |>> PositionAfter) <|> (keyword "FIRST" >>% PositionFirst))
    |>> Option.defaultValue PositionDefault

// ---------------------------------------------------------------------------
// CREATE TABLE trailing items: PRIMARY KEY / INDEX / FOREIGN KEY
// ---------------------------------------------------------------------------

/// Table-level primary keys also mark their columns because nullability and
/// auto-increment validation read the column-local `PrimaryKey` flag.
let private indexDirection: Parser<Direction, unit> =
    opt ((keyword "ASC" >>% Asc) <|> (keyword "DESC" >>% Desc))
    |>> Option.defaultValue Asc

let private primaryKeyColumn: Parser<IndexColumn, unit> =
    identifier
    .>>. indexDirection
    |>> fun (name, direction) ->
        { Name = name
          PrefixLength = None
          Transform = None
          Direction = direction }

let private trailingPrimaryKey: Parser<IndexColumn list, unit> =
    attempt (keyword "PRIMARY" >>. keyword "KEY")
    >>. opt (notFollowedBy (sym "(") >>. identifier)
    >>. between (sym "(") (sym ")") (sepBy1 primaryKeyColumn (sym ","))

let private constrainedPrimaryKey: Parser<IndexColumn list, unit> =
    keyword "CONSTRAINT"
    >>. opt (notFollowedBy (keyword "PRIMARY") >>. identifier)
    >>. trailingPrimaryKey

let private indexedColumn: Parser<IndexColumn, unit> =
    let storedColumn =
        identifier
        .>>. opt (between (sym "(") (sym ")") intTok)
        .>>. indexDirection
        |>> fun ((name, prefixLength), direction) ->
            { Name = name
              PrefixLength = prefixLength
              Transform = None
              Direction = direction }

    let caseColumn functionName transform =
        between (sym "(") (sym ")") (keyword functionName >>. between (sym "(") (sym ")") identifier)
        .>>. indexDirection
        |>> fun (name, direction) ->
            { Name = name
              PrefixLength = None
              Transform = Some transform
              Direction = direction }

    let expressionColumn =
        between (sym "(") (sym ")") schemaExpression
        .>>. indexDirection
        |>> fun (expression, direction) ->
            { Name = ""
              PrefixLength = None
              Transform = Some(Expression expression)
              Direction = direction }

    (FunctionalIndex.builtins
     |> List.map (fun (name, transform) -> attempt (caseColumn name transform))
     |> choice)
    <|> attempt expressionColumn
    <|> storedColumn

/// `[UNIQUE] KEY|INDEX name (cols)` — `UNIQUE` alone (no `KEY`/`INDEX`) is
/// also legal MySQL, so the `KEY`/`INDEX` keyword itself is optional once
/// `UNIQUE` has matched; without `UNIQUE`, `KEY`/`INDEX` is required so this
/// doesn't swallow an ordinary column definition.
let private indexPrefix: Parser<bool * IndexKind, unit> =
    (keyword "UNIQUE" >>. optional (keyword "KEY" <|> keyword "INDEX") >>% (true, BTree))
    <|> (keyword "FULLTEXT" >>. optional (keyword "KEY" <|> keyword "INDEX") >>% (false, FullTextIndex None))
    <|> (keyword "SPATIAL" >>. optional (keyword "KEY" <|> keyword "INDEX") >>% (false, SpatialIndex))
    <|> ((keyword "KEY" <|> keyword "INDEX") >>% (false, BTree))

let private explicitIndexVisibility: Parser<bool, unit> =
    (keyword "VISIBLE" >>% true) <|> (keyword "INVISIBLE" >>% false)

let private indexVisibility: Parser<bool, unit> =
    opt explicitIndexVisibility
    |>> Option.defaultValue true

let private indexAlgorithm: Parser<IndexKind, unit> =
    (keyword "RTREE" >>% SpatialIndex)
    <|> ((keyword "BTREE" <|> keyword "HASH") >>% BTree)

let private indexOptions (kind: IndexKind) =
    let parser =
        if kind.IsFullText then
            opt (keyword "WITH" >>. keyword "PARSER" >>. identifier)
        else
            preturn None

    // InnoDB ignores the block size, and index comments are not retained.
    let discarded =
        (keyword "COMMENT" >>. stringLit >>% ())
        <|> (keyword "KEY_BLOCK_SIZE" >>. optional (sym "=") >>. pint64 .>> ws >>% ())

    parser .>> many discarded .>>. indexVisibility .>> many discarded
    |>> fun (parser, visible) ->
        (if kind.IsFullText then FullTextIndex parser else kind), visible

let private indexItem: Parser<IndexDef, unit> =
    (indexPrefix .>>. opt identifier
     .>>. opt (keyword "USING" >>. indexAlgorithm)
     .>>. between (sym "(") (sym ")") (sepBy1 indexedColumn (sym ","))
     .>> optional (keyword "USING" >>. (keyword "BTREE" <|> keyword "HASH")))
    >>= fun ((((unique, kind), name), algorithm), cols) ->
        let kind = if algorithm = Some SpatialIndex then SpatialIndex else kind
        indexOptions kind
        |>> fun (kind, visible) ->
            { Name = name |> Option.defaultValue ""
              GeneratedForForeignKey = false
              KeyColumns = cols
              Unique = unique
              Visible = visible
              Kind = kind }

let private namedUniqueConstraint: Parser<IndexDef, unit> =
    (keyword "CONSTRAINT"
     >>. identifier
     .>> keyword "UNIQUE"
     .>> optional (keyword "KEY" <|> keyword "INDEX")
     .>>. between (sym "(") (sym ")") (sepBy1 indexedColumn (sym ",")))
    |>> fun (name, columns) ->
        { Name = name
          GeneratedForForeignKey = false
          KeyColumns = columns
          Unique = true
          Visible = true
          Kind = BTree }

let private refAction: Parser<string, unit> =
    choice
        [ keyword "CASCADE" >>% "CASCADE"
          attempt (keyword "SET" >>. keyword "NULL") >>% "SET NULL"
          attempt (keyword "SET" >>. keyword "DEFAULT") >>% "SET DEFAULT"
          keyword "RESTRICT" >>% "RESTRICT"
          keyword "NO" >>. keyword "ACTION" >>% "NO ACTION" ]

/// `ON DELETE ...` / `ON UPDATE ...`, order-independent and both optional —
/// gathered with `many` rather than two fixed `opt`s since MySQL allows
/// either order (Laravel always emits `ON DELETE` first, but nothing in the
/// grammar requires it).
let private foreignKeyRefOptions: Parser<string option * string option, unit> =
    many (
        (attempt (keyword "ON" >>. keyword "DELETE") >>. refAction |>> fun a -> Choice1Of2 a)
        <|> (attempt (keyword "ON" >>. keyword "UPDATE") >>. refAction |>> fun a -> Choice2Of2 a)
    )
    |>> fun opts ->
        (opts |> List.tryPick (function Choice1Of2 a -> Some a | _ -> None),
         opts |> List.tryPick (function Choice2Of2 a -> Some a | _ -> None))

/// `CONSTRAINT [symbol]` — the symbol name is optional even when
/// `CONSTRAINT` itself is present, so a bare `CONSTRAINT FOREIGN KEY (...)`
/// (no name at all) parses too.
let private constraintName: Parser<string option, unit> =
    opt (keyword "CONSTRAINT" >>. opt identifier) |>> Option.flatten

type private ForeignKeyNames =
    { ConstraintName: string option
      IndexName: string option }

let private foreignKeyItem: Parser<ForeignKeyDef<ForeignKeyNames>, unit> =
    let referencedTable =
        identifier .>>. opt (sym "." >>. qualifiedIdentifier)
        |>> function
            | database, Some table -> Some database, table
            | table, None -> None, table

    (constraintName .>> keyword "FOREIGN" .>> keyword "KEY"
     .>>. opt (notFollowedBy (pchar '(') >>. identifier)
     .>>. between (sym "(") (sym ")") (sepBy1 identifier (sym ","))
     .>> keyword "REFERENCES"
     .>>. referencedTable
     .>>. between (sym "(") (sym ")") (sepBy1 identifier (sym ","))
     .>>. foreignKeyRefOptions)
    |>> fun (((((constraintName, keyName), cols), (refDatabase, refTable)), refCols), (onDelete, onUpdate)) ->
        { Name = { ConstraintName = constraintName; IndexName = keyName }
          Columns = cols
          RefDatabase = refDatabase
          RefTable = refTable
          RefColumns = refCols
          OnDelete = onDelete
          OnUpdate = onUpdate }

/// One item inside a `CREATE TABLE (...)` list: an ordinary column, or one
/// of the trailing table-level constraints. Each alternative is tried with
/// `attempt` since they can share a leading keyword (`CONSTRAINT ... FOREIGN
/// KEY` vs. a column literally named `constraint`) before diverging.
type private CreateItem =
    | CColumn of ColumnDef * CheckConstraintDef list
    | CPrimaryKey of IndexColumn list
    | CIndex of IndexDef
    | CForeignKey of ForeignKeyDef<ForeignKeyNames>
    | CCheck of CheckConstraintDef

let private createTableItem: Parser<CreateItem, unit> =
    choice
        [ attempt (namedUniqueConstraint |>> CIndex)
          attempt (constrainedPrimaryKey |>> CPrimaryKey)
          attempt (foreignKeyItem |>> CForeignKey)
          attempt (
              checkDefinition
              |>> fun (name, expression, enforced) ->
                  CCheck
                      { Name = name
                        Expression = expression
                        Enforced = enforced
                        Column = None }
          )
          attempt (trailingPrimaryKey |>> CPrimaryKey)
          attempt (indexItem |>> CIndex)
          parsedColumnDef |>> CColumn ]

type private TableOption =
    | TableEngine of string
    | TableCharset of string
    | TableCollate of string
    | TableAutoIncrement of int64
    | TableComment of string
    | TableDataDirectory of string
    | TableIndexDirectory of string
    | TablePartitioning of HashPartitioning
    | IgnoredTableOption

type private ParsedTableOptions =
    { RequestedEngine: string option
      Charset: string option
      Collation: string option
      AutoIncrementSeed: int64 option
      Comment: string option
      DataDirectory: string option
      IndexDirectory: string option
      Partitioning: HashPartitioning option
      Deprecations: SyntaxDeprecation list }

[<RequireQualifiedAccess>]
module private ParsedTableOptions =
    let empty =
        { RequestedEngine = None
          Charset = None
          Collation = None
          AutoIncrementSeed = None
          Comment = None
          DataDirectory = None
          IndexDirectory = None
          Partitioning = None
          Deprecations = [] }

    let apply (options: ParsedTableOptions) (tableOption: TableOption) =
        match tableOption with
        | TableEngine value -> { options with RequestedEngine = Some value }
        | TableCharset value ->
            { options with
                Charset = Some value
                Deprecations = List.rev (charsetDeprecations value) @ options.Deprecations }
        | TableCollate value -> { options with Collation = Some value }
        | TableAutoIncrement value -> { options with AutoIncrementSeed = Some value }
        | TableComment value -> { options with Comment = Some value }
        | TableDataDirectory value -> { options with DataDirectory = Some value }
        | TableIndexDirectory value -> { options with IndexDirectory = Some value }
        | TablePartitioning value -> { options with Partitioning = Some value }
        | IgnoredTableOption -> options

type private HashPartitionOption =
    | PartitionComment of string
    | PartitionEngine of string
    | PartitionMaxRows of int64
    | PartitionMinRows of int64
    | PartitionNodeGroup of uint16 option
    | PartitionTablespace of string

let private hashPartitionDefinitions =
    let rowHint =
        puint64 .>> ws >>= fun value ->
            if value <= uint64 System.Int64.MaxValue then preturn (int64 value)
            else fail "partition row hint exceeds signed 64-bit range"
    let nodeGroup =
        puint64 .>> ws |>> fun value ->
            let group = uint16 (value &&& 65535UL)
            if group = System.UInt16.MaxValue then None else Some group
    let option =
        (keyword "COMMENT" >>. opt (sym "=") >>. stringLit |>> (toText >> Option.defaultValue "" >> PartitionComment))
        <|> (keyword "ENGINE" >>. opt (sym "=") >>. identOrString |>> PartitionEngine)
        <|> (keyword "MAX_ROWS" >>. opt (sym "=") >>. rowHint |>> PartitionMaxRows)
        <|> (keyword "MIN_ROWS" >>. opt (sym "=") >>. rowHint |>> PartitionMinRows)
        <|> (keyword "NODEGROUP" >>. opt (sym "=") >>. nodeGroup |>> PartitionNodeGroup)
        <|> (keyword "TABLESPACE" >>. opt (sym "=") >>. identifier |>> PartitionTablespace)
    let applyOption (definition: HashPartitionDefinition) = function
        | PartitionComment comment -> { definition with Comment = comment }
        | PartitionEngine engine -> { definition with RequestedEngines = engine :: definition.RequestedEngines }
        | PartitionMaxRows rows -> { definition with MaxRows = rows }
        | PartitionMinRows rows -> { definition with MinRows = rows }
        | PartitionNodeGroup group -> { definition with NodeGroup = group }
        | PartitionTablespace name -> { definition with Tablespace = Some name }
    let definition =
        keyword "PARTITION" >>. identifier .>>. many option
        |>> fun (name, options) ->
            let definition = List.fold applyOption (HashPartitionDefinition.create name) options
            { definition with RequestedEngines = List.rev definition.RequestedEngines }
    between (sym "(") (sym ")") (sepBy1 definition (sym ","))

let private hashPartitionOption: Parser<TableOption, unit> =
    keyword "PARTITION"
    >>. keyword "BY"
    >>. (opt (keyword "LINEAR") .>> keyword "HASH")
    .>>. between (sym "(") (sym ")") expr
    .>>. opt (keyword "PARTITIONS" >>. (puint64 .>> ws))
    .>>. opt hashPartitionDefinitions
    >>= fun (((linear, expression), count), definitions) ->
        match count, definitions with
        | Some count, Some definitions when count <> uint64 definitions.Length -> fail "Wrong number of partitions defined, mismatch with previous setting"
        | _ ->
            match count |> Option.defaultWith (fun () -> definitions |> Option.map (List.length >> uint64) |> Option.defaultValue 1UL) with
            | 0UL -> fail "the number of partitions must be positive"
            | value when value > uint64 UInt32.MaxValue -> fail "the number of partitions is too large"
            | value ->
                preturn (
                    TablePartitioning
                        { Expression = expression
                          Count = uint32 value
                          Definitions = definitions
                          Linear = linear.IsSome }
                )

/// One table-option tail entry. Options fsdb has no behavior for
/// (ROW_FORMAT, KEY_BLOCK_SIZE, the STATS_* family) are accepted and
/// discarded so their dump-file tails restore.
let private ignoredTableOption names =
    names
    |> List.map keyword
    |> choice
    >>. opt (sym "=")
    >>. ((pint64 .>> ws >>% ()) <|> (identOrString >>% ()))
    >>% IgnoredTableOption

/// `ENCRYPTION [=] 'N'`. Data at rest is never encrypted, so 'Y' is refused.
let private disabledEncryption: Parser<unit, unit> =
    keyword "ENCRYPTION" >>. opt (sym "=") >>. stringLit
    |>> fun value ->
        match Value.toText value |> Option.defaultValue "" with
        | "N" | "n" -> ()
        | "Y" | "y" -> raise (SemanticParseError "This version of fsdb doesn't yet support 'ENCRYPTION=Y'")
        | written -> raise (SemanticParseError $"Incorrect argument (should be Y or N) value: '{written}'")

let private tableOptionString =
    stringLit |>> (toText >> Option.defaultValue "")

let private tableOption: Parser<TableOption, unit> =
    choice
        [ keyword "ENGINE" >>. opt (sym "=") >>. identOrString |>> TableEngine
          attempt (keyword "AUTO_INCREMENT" >>. opt (sym "=")) >>. pint64 .>> ws |>> TableAutoIncrement
          keyword "COMMENT" >>. opt (sym "=") >>. tableOptionString |>> TableComment
          attempt (keyword "DATA" >>. keyword "DIRECTORY") >>. opt (sym "=") >>. tableOptionString
          |>> TableDataDirectory
          attempt (keyword "INDEX" >>. keyword "DIRECTORY") >>. opt (sym "=") >>. tableOptionString
          |>> TableIndexDirectory
          disabledEncryption >>% IgnoredTableOption
          ignoredTableOption [ "ROW_FORMAT"; "COMPRESSION"; "CHECKSUM"; "DELAY_KEY_WRITE"; "PACK_KEYS" ]
          ignoredTableOption
              [ "KEY_BLOCK_SIZE"
                "STATS_PERSISTENT"
                "STATS_AUTO_RECALC"
                "STATS_SAMPLE_PAGES"
                "AVG_ROW_LENGTH"
                "MAX_ROWS"
                "MIN_ROWS" ]
          attempt (
              optional (keyword "DEFAULT")
              >>. (keyword "CHARSET" <|> (keyword "CHARACTER" >>. keyword "SET"))
          )
          >>. opt (sym "=")
          >>. knownCharset
          |>> TableCharset
          attempt (optional (keyword "DEFAULT") >>. keyword "COLLATE")
          >>. opt (sym "=")
          >>. identOrString
          >>= fun name ->
              match Collation.tryFind name with
              | Some _ -> preturn (TableCollate name)
              | None -> fail (sprintf "Unknown collation '%s'" name)
          attempt hashPartitionOption ]

let private tableOptions: Parser<ParsedTableOptions, unit> =
    many (optional (sym ",") >>. tableOption)
    |>> List.fold ParsedTableOptions.apply ParsedTableOptions.empty

let private supportsCharacterAttributes =
    function
    | TChar _
    | TVarchar _
    | TTinyText
    | TText
    | TMediumText
    | TLongText
    | TEnum _
    | TSet _ -> true
    | _ -> false

let private applyTableCharacterDefaults (options: ParsedTableOptions) column =
    if not (supportsCharacterAttributes column.Type) then
        column
    else
        let charset = column.Charset |> Option.orElse options.Charset

        let collation =
            column.Collation
            |> Option.orElseWith (fun () ->
                match column.Charset with
                | Some declared -> Some(Collation.defaultNameForCharset declared)
                | None ->
                    options.Collation
                    |> Option.orElseWith (fun () -> charset |> Option.map Collation.defaultNameForCharset))

        { column with
            Collation = collation
            Charset = charset }

let private createTable: Parser<Statement, unit> =
    (keyword "CREATE" >>. keyword "TABLE"
     >>. (opt (attempt (keyword "IF" >>. keyword "NOT" >>. keyword "EXISTS")) |>> Option.isSome)
     .>>. qualifiedTableName
     .>>. between (sym "(") (sym ")") (sepBy1 createTableItem (sym ","))
     .>>. tableOptions)
    |>> fun (((ifNotExists, name), items), options) ->
        let primaryKeyParts = items |> List.collect (function CPrimaryKey columns -> columns | _ -> [])
        let pkNames = primaryKeyParts |> List.map _.Name
        let explicitIndexes = items |> List.choose (function CIndex ix -> Some ix | _ -> None)
        let declaredForeignKeys = items |> List.choose (function CForeignKey fk -> Some fk | _ -> None)
        let _, tableName = SqlText.splitObjectName "" name
        let foreignKeys =
            declaredForeignKeys
            |> List.mapFold (fun sequence foreignKey ->
                match foreignKey.Name.ConstraintName with
                | Some constraintName -> foreignKey.WithName constraintName, sequence
                | None ->
                    foreignKey.WithName(sprintf "%s_ibfk_%d" (tableName.ToLowerInvariant()) sequence), sequence + 1) 1
            |> fst

        let columnDeprecations =
            items
            |> List.collect (function
                | CColumn(column, _) -> column.Charset |> Option.toList |> List.collect charsetDeprecations
                | _ -> [])

        let columns =
            items
            |> List.choose (function
                | CColumn(c, _) ->
                    let withDefaults = applyTableCharacterDefaults options c

                    Some(if List.contains c.Name pkNames then { withDefaults with PrimaryKey = true } else withDefaults)
                | _ -> None)

        let checks =
            items
            |> List.collect (function
                | CColumn(_, checks) -> checks
                | CCheck check -> [ check ]
                | _ -> [])

        // A column-level `UNIQUE` modifier is just sugar for a single-column
        // unique index named after the column, so it lands in the same
        // `Indexes` bucket a trailing `UNIQUE KEY` would.
        let uniqueColumnIndexes =
            columns
            |> List.filter (fun c -> c.Unique)
            |> List.map (fun c ->
                { Name = c.Name
                  GeneratedForForeignKey = false
                  KeyColumns = indexColumns [ c.Name ]
                  Unique = true
                  Visible = true
                  Kind = BTree })

        let explicitIndexes =
            explicitIndexes
            |> List.fold (fun named index -> named @ [ ForeignKeyIndexes.named (uniqueColumnIndexes @ named) index ]) []

        let primaryColumns =
            if primaryKeyParts.IsEmpty then
                columns
                |> List.choose (fun column -> if column.PrimaryKey then Some column.Name else None)
                |> indexColumns
            else
                primaryKeyParts

        let primaryIndex =
            if primaryColumns.IsEmpty then
                []
            else
                [ { Name = "PRIMARY"
                    GeneratedForForeignKey = false
                    KeyColumns = primaryColumns
                    Unique = true
                    Visible = true
                    Kind = BTree } ]

        let indexes =
            declaredForeignKeys
            |> List.map (fun foreignKey ->
                foreignKey.Name.ConstraintName |> Option.orElse foreignKey.Name.IndexName, foreignKey.Columns)
            |> ForeignKeyIndexes.complete (primaryIndex @ uniqueColumnIndexes @ explicitIndexes)

        CreateTable
            { Name = name
              Columns = columns
              Indexes = indexes
              ForeignKeys = foreignKeys
              Checks = checks
              IfNotExists = ifNotExists
              RequestedEngine = options.RequestedEngine
              Charset = options.Charset
              Collation = options.Collation
              AutoIncrementSeed = options.AutoIncrementSeed
              Comment = options.Comment
              DataDirectory = options.DataDirectory
              IndexDirectory = options.IndexDirectory
              Partitioning = options.Partitioning
              Deprecations = List.rev options.Deprecations @ columnDeprecations }

let private createTableLike: Parser<Statement, unit> =
    let source = keyword "LIKE" >>. qualifiedTableName

    (keyword "CREATE" >>. keyword "TABLE"
     >>. (opt (attempt (keyword "IF" >>. keyword "NOT" >>. keyword "EXISTS")) |>> Option.isSome)
     .>>. qualifiedTableName
     .>>. (source <|> between (sym "(") (sym ")") source))
    |>> fun ((ifNotExists, name), source) -> CreateTableLike(name, source, ifNotExists)

let private createIndexStmt: Parser<Statement, unit> =
    (keyword "CREATE"
     >>. ((keyword "UNIQUE" >>% (true, BTree))
          <|> (keyword "FULLTEXT" >>% (false, FullTextIndex None))
          <|> (keyword "SPATIAL" >>% (false, SpatialIndex))
          <|> preturn (false, BTree))
     .>> keyword "INDEX"
     .>>. identifier
     .>>. opt (keyword "USING" >>. indexAlgorithm)
     .>> keyword "ON"
     .>>. qualifiedTableName
     .>>. between (sym "(") (sym ")") (sepBy1 indexedColumn (sym ",")))
    >>= fun (((((unique, kind), name), algorithm), table), cols) ->
        let kind = if algorithm = Some SpatialIndex then SpatialIndex else kind
        indexOptions kind
        |>> fun (kind, visible) -> CreateIndex(name, table, cols, unique, kind, visible)

let private dropIndexStmt: Parser<Statement, unit> =
    (keyword "DROP" >>. keyword "INDEX"
     >>. identifier
     .>> keyword "ON"
     .>>. qualifiedTableName)
    |>> fun (name, table) -> DropIndexStmt(name, table, false)

let private dropTable: Parser<Statement, unit> =
    (keyword "DROP" >>. keyword "TABLE"
     >>. (opt (attempt (keyword "IF" >>. keyword "EXISTS")) |>> Option.isSome)
     .>>. sepBy1 qualifiedTableName (sym ",")
     .>> optional (keyword "CASCADE" <|> keyword "RESTRICT"))
    |>> fun (ifExists, names) -> DropTable(names, ifExists)

let private truncateTable: Parser<Statement, unit> =
    keyword "TRUNCATE" >>. opt (keyword "TABLE") >>. qualifiedTableName |>> Truncate

let private doStmt: Parser<Statement, unit> =
    keyword "DO" >>. sepBy1 expr (sym ",") |>> Do

let private checksumTableStmt: Parser<Statement, unit> =
    keyword "CHECKSUM"
    >>. keyword "TABLE"
    >>. sepBy1 qualifiedTableName (sym ",")
    .>>. opt ((keyword "QUICK" >>% true) <|> (keyword "EXTENDED" >>% false))
    |>> fun (tables, quick) -> ChecksumTables(tables, quick |> Option.defaultValue false)

/// `[DEFAULT] CHARACTER SET [=] x`, `[DEFAULT] COLLATE [=] y` and
/// `[DEFAULT] ENCRYPTION [=] 'N'`, in any order. Retain original spellings for diagnostics and resolve defaults at execution.
let private databaseOption: Parser<DatabaseCharacterOptions * SyntaxDeprecation list, unit> =
    choice
        [ attempt (
              optional (keyword "DEFAULT")
              >>. (keyword "CHARSET" <|> (keyword "CHARACTER" >>. keyword "SET"))
          )
          >>. opt (sym "=")
          >>. identOrString
          |>> fun charset -> { DatabaseCharacterOptions.Empty with Charset = Some charset }, charsetDeprecations charset
          attempt (optional (keyword "DEFAULT") >>. disabledEncryption) >>% (DatabaseCharacterOptions.Empty, [])
          optional (keyword "DEFAULT") >>. keyword "COLLATE" >>. opt (sym "=") >>. identOrString
          |>> fun collation -> { DatabaseCharacterOptions.Empty with Collation = Some collation }, [] ]

let private combineDatabaseOptions options =
    options
    |> List.fold (fun (current: DatabaseCharacterOptions, deprecations) (option: DatabaseCharacterOptions, next) ->
        { Charset = option.Charset |> Option.orElse current.Charset
          Collation = option.Collation |> Option.orElse current.Collation }, deprecations @ next)
        (DatabaseCharacterOptions.Empty, [])

let private createDatabaseStmt: Parser<Statement, unit> =
    (keyword "CREATE" >>. (keyword "DATABASE" <|> keyword "SCHEMA")
     >>. (opt (attempt (keyword "IF" >>. keyword "NOT" >>. keyword "EXISTS")) |>> Option.isSome)
     .>>. identifier
     .>>. (many databaseOption |>> combineDatabaseOptions))
    |>> fun ((ifNotExists, name), (character, deprecations)) -> CreateDatabase(name, ifNotExists, character, deprecations)

let private dropDatabaseStmt: Parser<Statement, unit> =
    (keyword "DROP" >>. (keyword "DATABASE" <|> keyword "SCHEMA")
     >>. (opt (attempt (keyword "IF" >>. keyword "EXISTS")) |>> Option.isSome)
     .>>. identifier)
    |>> fun (ifExists, name) -> DropDatabase(name, ifExists)

let private alterRoutineStmt: Parser<Statement, unit> =
    let characteristic: Parser<RoutineAlteration -> RoutineAlteration, unit> =
        choice
            [ keyword "COMMENT" >>. stringLit
              |>> fun value alteration -> { alteration with Comment = Some(Value.toText value |> Option.defaultValue "") }
              keyword "LANGUAGE" >>. keyword "SQL" >>% id
              keyword "SQL" >>. keyword "SECURITY" >>. ((keyword "DEFINER" >>% "DEFINER") <|> (keyword "INVOKER" >>% "INVOKER"))
              |>> fun value alteration -> { alteration with SecurityType = Some value }
              choice
                  [ keyword "NO" >>. keyword "SQL" >>% "NO SQL"
                    keyword "CONTAINS" >>. keyword "SQL" >>% "CONTAINS SQL"
                    keyword "READS" >>. keyword "SQL" >>. keyword "DATA" >>% "READS SQL DATA"
                    keyword "MODIFIES" >>. keyword "SQL" >>. keyword "DATA" >>% "MODIFIES SQL DATA" ]
              |>> fun value alteration -> { alteration with SqlDataAccess = Some value } ]
    pipe3
        (keyword "ALTER" >>. ((keyword "PROCEDURE" >>% RoutineKind.Procedure) <|> (keyword "FUNCTION" >>% RoutineKind.Function)))
        qualifiedTableName
        (many characteristic)
        (fun kind name changes ->
            let initial = { RoutineKind = kind; Name = name; Comment = None; SecurityType = None; SqlDataAccess = None }
            changes |> List.fold (fun alteration change -> change alteration) initial |> AlterRoutine)

let private alterDatabaseStmt: Parser<Statement, unit> =
    let optionStart =
        choice
            [ attempt (keyword "CHARACTER" >>. keyword "SET")
              keyword "CHARSET"
              keyword "COLLATE"
              keyword "ENCRYPTION"
              keyword "DEFAULT" ]

    (keyword "ALTER"
     >>. (keyword "DATABASE" <|> keyword "SCHEMA")
     >>. opt (notFollowedBy optionStart >>. identifier)
     .>>. (many1 databaseOption |>> combineDatabaseOptions))
    |>> fun (name, (character, deprecations)) -> AlterDatabase(name, character, deprecations)

// ---------------------------------------------------------------------------
// ALTER TABLE / RENAME TABLE
// ---------------------------------------------------------------------------

let private optColumnKw: Parser<unit, unit> = optional (keyword "COLUMN")

let private addColumnAction: Parser<AlterAction list, unit> =
    attempt (keyword "ADD" >>. optColumnKw >>. parsedColumnDef .>>. colPosition)
    |>> fun ((column, checks), position) -> AddColumn(column, position) :: (checks |> List.map AddCheck)

let private addPrimaryKeyAction: Parser<AlterAction, unit> =
    attempt (keyword "ADD" >>. trailingPrimaryKey) |>> AddPrimaryKey

let private dropPrimaryKeyAction: Parser<AlterAction, unit> =
    attempt (keyword "DROP" >>. keyword "PRIMARY" >>. keyword "KEY") >>% DropPrimaryKey

let private addIndexAction: Parser<AlterAction, unit> =
    attempt (keyword "ADD" >>. indexItem) |>> AddIndex

let private addUniqueConstraintAction: Parser<AlterAction, unit> =
    attempt (keyword "ADD" >>. namedUniqueConstraint) |>> AddIndex

let private addForeignKeyAction: Parser<AlterAction, unit> =
    attempt (keyword "ADD" >>. foreignKeyItem)
    |>> fun foreignKey ->
        match foreignKey.Name.ConstraintName with
        | Some name -> AddForeignKey(foreignKey.WithName name)
        | None -> AddUnnamedForeignKey(foreignKey.WithName foreignKey.Name.IndexName)

let private addCheckAction: Parser<AlterAction, unit> =
    attempt (keyword "ADD" >>. checkDefinition)
    |>> fun (name, expression, enforced) ->
        AddCheck
            { Name = name
              Expression = expression
              Enforced = enforced
              Column = None }

let private dropCheckAction: Parser<AlterAction, unit> =
    attempt (keyword "DROP" >>. (keyword "CHECK" <|> keyword "CONSTRAINT") >>. identifier) |>> DropCheck

let private setCheckEnforcementAction: Parser<AlterAction, unit> =
    attempt (keyword "ALTER" >>. (keyword "CHECK" <|> keyword "CONSTRAINT") >>. identifier .>>. checkEnforcement)
    |>> SetCheckEnforced

let private setColumnDefaultAction: Parser<AlterAction, unit> =
    attempt (
        keyword "ALTER"
        >>. optColumnKw
        >>. identifier
        .>>. ((keyword "SET" >>. keyword "DEFAULT" >>. defaultValueLit |>> Some)
              <|> (keyword "DROP" >>. keyword "DEFAULT" >>% None))
    )
    |>> SetDefault

let private dropForeignKeyAction: Parser<AlterAction, unit> =
    attempt (keyword "DROP" >>. keyword "FOREIGN" >>. keyword "KEY" >>. identifier) |>> DropForeignKey

let private dropIndexAction: Parser<AlterAction, unit> =
    attempt (keyword "DROP" >>. (keyword "INDEX" <|> keyword "KEY") >>. identifier) |>> DropIndexAction

let private dropColumnAction: Parser<AlterAction, unit> =
    attempt (keyword "DROP" >>. optColumnKw >>. identifier) |>> DropColumn

let private modifyColumnAction: Parser<AlterAction list, unit> =
    attempt (keyword "MODIFY" >>. optColumnKw >>. parsedColumnDef .>>. colPosition)
    |>> fun ((column, checks), position) -> ModifyColumn(column, position) :: (checks |> List.map AddCheck)

let private changeColumnAction: Parser<AlterAction list, unit> =
    attempt (keyword "CHANGE" >>. optColumnKw >>. identifier .>>. parsedColumnDef .>>. colPosition)
    |>> fun ((oldName, (newDef, checks)), position) -> ChangeColumn(oldName, newDef, position) :: (checks |> List.map AddCheck)

let private renameColumnAction: Parser<AlterAction, unit> =
    attempt (keyword "RENAME" >>. keyword "COLUMN" >>. identifier .>> keyword "TO" .>>. identifier)
    |>> RenameColumnTo

let private renameIndexAction: Parser<AlterAction, unit> =
    attempt (
        keyword "RENAME" >>. (keyword "INDEX" <|> keyword "KEY") >>. identifier .>> keyword "TO" .>>. identifier
    )
    |>> RenameIndex

let private setIndexVisibilityAction: Parser<AlterAction, unit> =
    attempt (keyword "ALTER" >>. keyword "INDEX" >>. identifier .>>. explicitIndexVisibility)
    |>> SetIndexVisibility

let private renameToAction: Parser<AlterAction, unit> =
    attempt (keyword "RENAME" >>. opt (keyword "TO" <|> keyword "AS") >>. qualifiedTableName) |>> RenameTo

let private setAutoIncrementAction: Parser<AlterAction, unit> =
    attempt (keyword "AUTO_INCREMENT" >>. opt (sym "=")) >>. pint64 .>> ws |>> SetAutoIncrement

let private setEngineAction: Parser<AlterAction, unit> =
    attempt (keyword "ENGINE" >>. opt (sym "=") >>. identifier) |>> SetEngine

let private setTableCommentAction: Parser<AlterAction, unit> =
    attempt (keyword "COMMENT" >>. opt (sym "=") >>. stringLit)
    |>> function
        | VString comment -> SetTableComment comment
        | _ -> SetTableComment ""

let private convertCharsetAction: Parser<AlterAction, unit> =
    attempt (
        keyword "CONVERT"
        >>. keyword "TO"
        >>. (keyword "CHARACTER" >>. keyword "SET" <|> keyword "CHARSET")
        >>. knownCharset
        .>>. opt (keyword "COLLATE" >>. identOrString)
    )
    >>= fun (charset, collation) ->
        match collation with
        | Some name when Collation.tryFind name |> Option.isNone -> fail (sprintf "Unknown collation '%s'" name)
        | _ -> preturn (ConvertCharset(charset, collation))

let private alterExecutionOption: Parser<AlterAction list, unit> =
    let algorithm =
        keyword "ALGORITHM"
        >>. opt (sym "=")
        >>. choice
                [ keyword "DEFAULT" >>% AlgorithmDefault
                  keyword "INSTANT" >>% AlgorithmInstant
                  keyword "INPLACE" >>% AlgorithmInplace
                  keyword "COPY" >>% AlgorithmCopy ]
        |>> SetAlterAlgorithm

    let lock =
        keyword "LOCK"
        >>. opt (sym "=")
        >>. choice
                [ keyword "DEFAULT" >>% LockDefault
                  keyword "NONE" >>% LockNone
                  keyword "SHARED" >>% LockShared
                  keyword "EXCLUSIVE" >>% LockExclusive ]
        |>> SetAlterLock

    attempt (algorithm <|> lock) |>> List.singleton

let private alterTableOption: Parser<AlterAction list, unit> =
    attempt (keyword "ROW_FORMAT" >>. opt (sym "=") >>. identifier)
    |>> SetRowFormat
    |>> List.singleton

let private alterHashPartitions: Parser<AlterAction, unit> =
    let count =
        puint64 .>> ws
        >>= function
            | 0UL -> fail "at least one partition is required"
            | value when value > uint64 UInt32.MaxValue -> fail "the number of partitions is too large"
            | value -> preturn (uint32 value)

    (attempt (keyword "ADD" >>. keyword "PARTITION")
     >>. ((keyword "PARTITIONS" >>. count |>> AddHashPartitions) <|> (hashPartitionDefinitions |>> AddNamedHashPartitions)))
    <|> (attempt (keyword "COALESCE" >>. keyword "PARTITION") >>. count |>> CoalesceHashPartitions)
    <|> (attempt (keyword "REORGANIZE" >>. keyword "PARTITION")
         >>. opt (sepBy1 identifier (sym ",") .>> keyword "INTO" .>>. hashPartitionDefinitions)
         |>> ReorganizeHashPartitions)
    <|> (attempt (keyword "DROP" >>. keyword "PARTITION") >>. sepBy1 identifier (sym ",") |>> DropPartitions)
    <|> (attempt (keyword "TRUNCATE" >>. keyword "PARTITION")
         >>. ((attempt (keyword "ALL") >>% None) <|> (sepBy1 identifier (sym ",") |>> Some))
         |>> TruncatePartitions)

let private alterAction: Parser<AlterAction list, unit> =
    choice
        [ alterHashPartitions |>> List.singleton
          addForeignKeyAction |>> List.singleton
          addCheckAction |>> List.singleton
          addPrimaryKeyAction |>> List.singleton
          addUniqueConstraintAction |>> List.singleton
          addIndexAction |>> List.singleton
          addColumnAction
          dropForeignKeyAction |>> List.singleton
          dropCheckAction |>> List.singleton
          dropPrimaryKeyAction |>> List.singleton
          dropIndexAction |>> List.singleton
          dropColumnAction |>> List.singleton
          modifyColumnAction
          changeColumnAction
          setColumnDefaultAction |>> List.singleton
          setCheckEnforcementAction |>> List.singleton
          setIndexVisibilityAction |>> List.singleton
          renameIndexAction |>> List.singleton
          renameColumnAction |>> List.singleton
          setAutoIncrementAction |>> List.singleton
          setEngineAction |>> List.singleton
          setTableCommentAction |>> List.singleton
          convertCharsetAction |>> List.singleton
          alterExecutionOption
          alterTableOption
          renameToAction |>> List.singleton ]
    <?> "ALTER TABLE action"

let private alterTableStmt: Parser<Statement, unit> =
    (keyword "ALTER" >>. keyword "TABLE" >>. qualifiedTableName .>>. sepBy alterAction (sym ","))
    |>> fun (table, actions) -> AlterTable(table, List.concat actions)

let private renameTablePair: Parser<string * string, unit> =
    qualifiedTableName .>> (keyword "TO" <|> keyword "AS") .>>. qualifiedTableName

let private renameTableStmt: Parser<Statement, unit> =
    (keyword "RENAME" >>. keyword "TABLE" >>. sepBy1 renameTablePair (sym ",")) |>> RenameTable

// ---------------------------------------------------------------------------
// INSERT / SELECT / UPDATE / DELETE
// ---------------------------------------------------------------------------

let private onDuplicateKeyUpdate: Parser<(string * Expr) list, unit> =
    keyword "ON" >>. keyword "DUPLICATE" >>. keyword "KEY" >>. keyword "UPDATE"
    >>. sepBy1 ((identifier .>> sym "=") .>>. expr) (sym ",")

/// `INSERT INTO t (cols) VALUES (...), (...) [ON DUPLICATE KEY UPDATE ...]`
/// or `INSERT INTO t (cols) SELECT ...` — both share the same `INSERT
/// [IGNORE] INTO table (cols)?` prefix, diverging only on the `VALUES`/
/// `SELECT` keyword right after it, so parsing that prefix once and
/// `choice`-ing between the two row sources needs no `attempt` backtracking
/// (see the `statement` parser's doc on why that matters).
/// One `INSERT ... VALUES` cell, literal fast path first: bulk dump/ORM
/// inserts are overwhelmingly plain literals (quoted string, [signed]
/// number, NULL), and running the full `expr` operator-precedence machinery
/// per cell made a 500-row × 20-column INSERT parse in ~60 ms — the whole
/// import bottleneck. Each fast alternative requires the cell to end right
/// after the literal (next char `,` or `)`), so any real expression
/// (`1 + 2`, `NOW()`, `?`, `_binary'..'`) still falls through to `expr`
/// with identical semantics.
let private insertValue: Parser<Expr, unit> =
    // A fast alternative only wins the cell if the literal is the whole
    // cell — the next char must be the tuple's `,` or `)`.
    let cellEnd = followedBy (pchar ',' <|> pchar ')')
    let literal p = attempt (p .>> cellEnd |>> Lit)

    // Keywords and numbers before strings: dump cells are mostly numeric, and a
    // failed string attempt is cheaper than a failed number parse. The
    // negative form goes through the same `negateExpr` the grammar's unary
    // minus uses, so both paths share one negation semantics.
    choice
        [ attempt (keyword "DEFAULT" .>> cellEnd >>% FuncCall("DEFAULT", []))
          attempt (numberExpr .>> cellEnd)
          literal (keyword "NULL" >>% VNull)
          literal stringLit
          attempt (pchar '-' >>. ws >>. numberExpr .>> cellEnd |>> negateExpr)
          expr ]

/// `VALUES (...) AS alias [(column, ...)]`.
let private insertRowAlias: Parser<(string * string list option) option, unit> =
    opt (keyword "AS" >>. identifier .>>. opt (between (sym "(") (sym ")") (sepBy1 identifier (sym ","))))

/// Rewrites references through a row alias to proposed-row references. The
/// alias exposes only the inserted columns, optionally under new names.
let private bindInsertRowAlias (table: string) (columns: string list) (width: int) alias (assignments: (string * Expr) list) =
    let equals (left: string) right = left.Equals(right, StringComparison.OrdinalIgnoreCase)
    let semanticError message = raise (SemanticParseError message)

    match alias with
    | None -> assignments
    | Some(alias, names: string list option) ->
        let tableName = table.Substring(table.LastIndexOf '\000' + 1)
        if equals alias tableName then semanticError (sprintf "Not unique table/alias: '%s'" alias)

        // Without a column list, positions identify the table's columns.
        let proposed index column =
            if columns.IsEmpty then Lit(VInt(int64 index)) else Col column
            |> fun reference -> FuncCall(insertRowAliasFunction, [ reference ])

        let exposed =
            match names with
            | None -> columns |> List.mapi (fun index column -> column, proposed index column)
            | Some names ->
                names
                |> List.countBy _.ToLowerInvariant()
                |> List.iter (fun (name, count) ->
                    if count > 1 then semanticError (sprintf "Duplicate column name '%s'" name))

                if names.Length <> width then
                    semanticError
                        "In definition of view, derived table or common table expression, SELECT list and column names list have different column counts"

                names |> List.mapi (fun index name -> name, proposed index (columns |> List.tryItem index |> Option.defaultValue name))

        // The table's columns are unknown here when neither list is present.
        let exposesTable = names.IsNone && columns.IsEmpty
        let find name = exposed |> List.tryFind (fst >> equals name) |> Option.map snd
        let ownColumns = if names.IsNone then Some columns else None

        let bindQualified =
            Expression.rewriteTree (function
                | QualifiedCol(owner, name) when equals owner alias ->
                    match find name with
                    | Some reference -> Some reference
                    | None when exposesTable -> Some(FuncCall(insertRowAliasFunction, [ QualifiedCol(owner, name) ]))
                    | None -> semanticError (sprintf "Unknown column '%s.%s' in 'field list'" owner name)
                | _ -> None)

        let bindUnqualified =
            Expression.rewrite (function
                // Proposed-row references name the inserted columns directly.
                | FuncCall(name, _) as reference when name = insertRowAliasFunction || equals name "VALUES" -> Some reference
                | Col name when exposesTable || (ownColumns.IsSome && (find name).IsSome) ->
                    semanticError (sprintf "Column '%s' in field list is ambiguous" name)
                | Col name when (find name).IsSome && columns |> List.exists (equals name) ->
                    semanticError (sprintf "Column '%s' in field list is ambiguous" name)
                | Col name -> find name
                | _ -> None)

        assignments |> List.map (fun (column, expression) -> column, expression |> bindQualified |> bindUnqualified)

let private insertStmt: Parser<Statement, unit> =
    let assignments = sepBy1 ((identifier .>> sym "=") .>>. expr) (sym ",")
    // An empty row takes every column's default.
    let row = optional (keyword "ROW") >>. between (sym "(") (sym ")") (sepBy insertValue (sym ","))

    let parenthesizedSelect =
        attempt (between (sym "(") (sym ")") selectWithCtes)
        .>>. opt onDuplicateKeyUpdate
        |>> fun source -> None, Choice2Of3 source

    let ordinarySource =
        opt (between (sym "(") (sym ")") (sepBy identifier (sym ",")))
        .>>. choice
                 [ ((keyword "VALUES" <|> keyword "VALUE") >>. sepBy1 row (sym ",")
                    .>>. insertRowAlias
                    .>>. opt onDuplicateKeyUpdate)
                   |>> Choice1Of3
                   (selectWithCtes .>>. opt onDuplicateKeyUpdate) |>> Choice2Of3
                   (keyword "SET" >>. assignments .>>. insertRowAlias .>>. opt onDuplicateKeyUpdate) |>> Choice3Of3 ]

    (keyword "INSERT" >>. (opt (keyword "IGNORE") |>> Option.isSome)
     .>> optional (keyword "INTO")
     .>>. qualifiedTableName
     .>>. (parenthesizedSelect <|> ordinarySource))
    |>> fun ((ignoreDuplicates, table), (cols, branch)) ->
        let cols = cols |> Option.defaultValue []

        match branch with
        | Choice1Of3((rows, alias), onDup) ->
            let onDuplicate = onDup |> Option.defaultValue [] |> bindInsertRowAlias table cols rows.Head.Length alias
            Insert(table, cols, rows, onDuplicate, ignoreDuplicates)
        | Choice2Of3(select, onDup) ->
            InsertSelect(table, cols, select, onDup |> Option.defaultValue [], ignoreDuplicates)
        | Choice3Of3((assignments, alias), onDup) ->
            let columns, values = List.unzip assignments
            let onDuplicate = onDup |> Option.defaultValue [] |> bindInsertRowAlias table columns columns.Length alias
            Insert(table, columns, [ values ], onDuplicate, ignoreDuplicates)

let private replaceStmt: Parser<Statement, unit> =
    // An empty row takes every column's default.
    let row = optional (keyword "ROW") >>. between (sym "(") (sym ")") (sepBy insertValue (sym ","))
    let assignments = sepBy1 ((identifier .>> sym "=") .>>. expr) (sym ",")
    let columns = opt (between (sym "(") (sym ")") (sepBy identifier (sym ",")))

    let rows =
        columns
        .>>. choice
                 [ ((keyword "VALUES" <|> keyword "VALUE") >>. sepBy1 row (sym ",")) |>> Choice1Of2
                   selectWithCtes |>> Choice2Of2 ]

    (keyword "REPLACE"
     >>. optional (keyword "INTO")
     >>. qualifiedTableName
     .>>. choice [ (keyword "SET" >>. assignments) |>> Choice1Of2; rows |>> Choice2Of2 ])
    |>> fun (table, source) ->
        match source with
        | Choice1Of2 assignments -> ReplaceSet(table, assignments)
        | Choice2Of2(cols, Choice1Of2 rows) -> Replace(table, cols |> Option.defaultValue [], rows)
        | Choice2Of2(cols, Choice2Of2 select) -> ReplaceSelect(table, cols |> Option.defaultValue [], select)

let private localLoadString = stringLit |>> function VString value -> value | _ -> ""

let private localLoadFields =
    opt
        ((keyword "FIELDS" <|> keyword "COLUMNS")
         >>. opt (keyword "TERMINATED" >>. keyword "BY" >>. localLoadString)
         .>>. opt (keyword "ENCLOSED" >>. keyword "BY" >>. localLoadString)
         .>>. opt (keyword "ESCAPED" >>. keyword "BY" >>. localLoadString))
    |>> function
        | None -> "\t", None, Some "\\"
        | Some((terminator, enclosed), escape) ->
            (terminator |> Option.defaultValue "\t"), enclosed, (escape |> Option.defaultValue "\\" |> Some)

let private localLoadLines =
    opt
        (keyword "LINES"
         >>. opt (keyword "TERMINATED" >>. keyword "BY" >>. localLoadString))
    |>> function
        | None -> "\n"
        | Some terminator -> terminator |> Option.defaultValue "\n"

let private loadData: Parser<LoadRequest, unit> =
    let field = (attempt userVariableTarget |>> LoadUserVariable) <|> (identifier |>> LoadColumn)
    let assignments = sepBy1 ((identifier .>> sym "=") .>>. expr) (sym ",")

    (keyword "LOAD"
     >>. keyword "DATA"
     >>. (opt (keyword "LOCAL") |>> Option.isSome)
     .>> keyword "INFILE"
     .>>. localLoadString
     .>>. opt ((keyword "REPLACE" >>% true) <|> (keyword "IGNORE" >>% false))
     .>> keyword "INTO"
     .>> keyword "TABLE"
     .>>. qualifiedTableName
     .>>. opt (keyword "CHARACTER" >>. keyword "SET" >>. identifier)
     .>>. localLoadFields
     .>>. localLoadLines
     .>>. opt (keyword "IGNORE" >>. intTok .>> (keyword "LINES" <|> keyword "ROWS"))
     .>>. opt (between (sym "(") (sym ")") (sepBy1 field (sym ",")))
     .>>. opt (keyword "SET" >>. assignments))
    |>> fun (((((((((local, fileName), replace), table), charset), fields), lineTerminator), ignoreLines), columns), assignments) ->
        let fieldTerminator, enclosed, escape = fields

        { Local = local
          FileName = fileName
          Table = table
          Replace = replace |> Option.defaultValue false
          Ignore = replace |> Option.defaultValue false |> not
          Charset = charset
          FieldTerminator = fieldTerminator
          EnclosedBy = enclosed
          Escape = escape
          LineTerminator = lineTerminator
          IgnoreLines = ignoreLines |> Option.defaultValue 0
          Fields = columns |> Option.defaultValue []
          Assignments = assignments |> Option.defaultValue [] }

type private ParsedSelectDestination =
    | ParsedVariables of UserVariableRef list
    | ParsedFile of SelectFileDestination

let private singleOutputMarker name (value: string) =
    if value.EnumerateRunes() |> Seq.length <= 1 then
        preturn value
    else
        fail (sprintf "%s must be empty or one character" name)

let private outfileFields =
    opt (
        (keyword "FIELDS" <|> keyword "COLUMNS")
        >>. opt (keyword "TERMINATED" >>. keyword "BY" >>. localLoadString)
        .>>. opt (
            opt (keyword "OPTIONALLY")
            .>> keyword "ENCLOSED"
            .>> keyword "BY"
            .>>. localLoadString
            >>= fun (optionally, marker) ->
                singleOutputMarker "ENCLOSED BY" marker
                |>> fun marker -> marker, optionally.IsSome
        )
        .>> optional (sym ",")
        .>>. opt (
            keyword "ESCAPED"
            >>. keyword "BY"
            >>. localLoadString
            >>= singleOutputMarker "ESCAPED BY"
        )
    )
    |>> function
        | None -> "\t", None, false, Some "\\"
        | Some((terminator, enclosure), escape) ->
            let enclosedBy, optionally = enclosure |> Option.defaultValue ("", false)
            let escape =
                match escape with
                | Some "" -> None
                | Some marker -> Some marker
                | None -> Some "\\"

            terminator |> Option.defaultValue "\t", (if enclosedBy = "" then None else Some enclosedBy), optionally, escape

let private outfileLines =
    opt (
        keyword "LINES"
        >>. opt (keyword "STARTING" >>. keyword "BY" >>. localLoadString)
        .>>. opt (keyword "TERMINATED" >>. keyword "BY" >>. localLoadString)
    )
    |>> function
        | None -> "", "\n"
        | Some(prefix, terminator) -> prefix |> Option.defaultValue "", terminator |> Option.defaultValue "\n"

let private selectDestination =
    keyword "INTO"
    >>. choice
        [ keyword "OUTFILE"
          >>. localLoadString
          .>>. opt (keyword "CHARACTER" >>. keyword "SET" >>. identifier)
          .>>. outfileFields
          .>>. outfileLines
          |>> fun (((fileName, characterSet), fields), lines) ->
              let fieldTerminator, enclosedBy, optionallyEnclosed, escape = fields
              let linePrefix, lineTerminator = lines

              ParsedFile(
                  Outfile(
                      fileName,
                      { CharacterSet = characterSet
                        FieldTerminator = fieldTerminator
                        EnclosedBy = enclosedBy
                        OptionallyEnclosed = optionallyEnclosed
                        Escape = escape
                        LinePrefix = linePrefix
                        LineTerminator = lineTerminator }
                  )
              )
          keyword "DUMPFILE" >>. localLoadString |>> (Dumpfile >> ParsedFile)
          sepBy1 userVariableTarget (sym ",") |>> ParsedVariables ]

/// A projection's alias — `AS name`, or real MySQL's implicit form with no
/// `AS` at all (`SELECT 1 x FROM t`, `SELECT price * qty total FROM
/// orders`): a bare word right after the expression that isn't the next
/// clause's keyword. MySQL also accepts a quoted string in this alias-only
/// position. Implicit aliases use `identifier`, so a following clause keyword
/// cannot be consumed as the alias. Explicit aliases retain MySQL's
/// context-sensitive non-reserved words, while its reserved window-function
/// names still require quoting.
let private projectionAlias: Parser<string option, unit> =
    let stringName = stringLit |>> function VString value -> value | _ -> ""

    let explicitBareName =
        many1Satisfy2 isIdentStart isIdentChar
        >>= fun name ->
            if reservedWindowFunctionNames.Contains name then
                fail (sprintf "'%s' is a reserved keyword" name)
            else
                preturn name

    let explicitName = ((backtickIdent <|> attempt explicitBareName) .>> ws) <|> stringName
    let implicitName = identifier <|> stringName
    (attempt (keyword "AS" >>. explicitName) |>> Some) <|> (attempt implicitName |>> Some) <|> preturn None

/// Interior comments belong to expression names; trailing trivia does not.
let private projectionSourceBounds (state: ParserState) first finish =
    let first, finish = sourcePosition state first, sourcePosition state finish
    let mutable tokenEnd = first
    let mutable quotedTokens = 0
    visitSqlSourceParts state.Options state.SourceText first finish (fun _ part start finish ->
        if part <> Character || not (Char.IsWhiteSpace state.SourceText.[start]) then tokenEnd <- finish
        if part = Quoted then quotedTokens <- quotedTokens + 1
        true)
    first, tokenEnd, quotedTokens

let private literalSourcePrefix = skipMany (sym "(" <|> sym "+")

let private firstStringSourceNameWith decode source =
    let introducer =
        (attempt (pchar '_' >>. many1Satisfy isIdentChar .>> ws) >>% ())
        <|> (attempt (pstringCI "N" .>> followedBy (pchar '\'')) >>% ())
    match run (literalSourcePrefix >>. optional introducer >>. stringLit) source with
    | Success(VString text, _, _) -> Some(Projection.literalName (decode text))
    | _ -> None

let private firstStringSourceName source = firstStringSourceNameWith id source

let private literalSourceName source =
    let quotedBinary =
        anyOf "xXbB" >>. pchar '\'' >>. skipManyTill anyChar (pchar '\'')
    let token =
        withSkippedString (fun text _ -> text) (attempt (pstringCI "0b" >>. many1Chars (anyOf "01")))
        <|> (numberLiteral numberFormat "number" |>> _.String)
        <|> withSkippedString (fun text _ -> text) quotedBinary
        <|> withSkippedString (fun text _ -> text) (pstringCI "TRUE" <|> pstringCI "FALSE")
    // A folded negative literal still has an expression-shaped name, including parentheses.
    match run (literalSourcePrefix >>. ((followedBy (pchar '-') >>% source) <|> token)) source with
    | Success(name, _, _) -> Some name
    | _ -> None

let private projectionSourceName state expression first finish =
    let first, finish, quotedTokens = projectionSourceBounds state first finish
    let source () = state.SourceText.Substring(first, finish - first)
    match expression with
    | IntroducedLiteral _ when firstStringSourceName (source ()) |> Option.isNone -> Some(source ())
    | LiteralValue(VString text) ->
        if quotedTokens > 1 then
            let decode (text: string) =
                match expression with
                | IntroducedLiteral(_, charset, _) -> Text.Encoding.UTF8.GetBytes text |> Charset.decodeBytes charset
                | _ -> text
            firstStringSourceNameWith decode (source ())
        else
            let name = Projection.literalName text
            if name = text then None else Some name
    | Lit VNull | Col _ | QualifiedCol _ | Star _ -> None
    | Lit(VBytes _) ->
        let source = source ()
        match run (literalSourcePrefix >>. introducedBinaryPrefix) source with
        | Success _ -> Some source
        | _ -> literalSourceName source |> Option.orElseWith (fun () -> firstStringSourceName source)
    | Lit _ | ApproximateLiteral _ -> literalSourceName (source ())
    | Expression.NamedConstant name -> Some name
    | _ -> Some(source ())

let private projection: Parser<Projection, unit> =
    pipe3 getPosition expr getPosition (fun first expression finish ->
        { Projection.create expression None with
            SourceName = projectionSourceName (parserState ()) expression (int first.Index) (int finish.Index) })
    .>>. projectionAlias
    |>> fun (projection, alias) -> { projection with Alias = alias }

let private orderKey: Parser<OrderKey, unit> =
    (expr .>>. opt ((keyword "ASC" >>% Asc) <|> (keyword "DESC" >>% Desc)))
    |>> fun (e, dir) -> (e, dir |> Option.defaultValue Asc)

/// LIMIT/OFFSET values remain expressions until binding. Ordinary statements
/// accept literals and prepared-statement markers; stored programs also accept
/// local variables. Literal counts are clamped to the in-memory row ceiling
/// while preserving MySQL's unsigned 64-bit syntax.
let private limitTok: Parser<Expr, unit> =
    let localVariable =
        fun stream ->
            if storedProgramSyntaxEnabled () then
                (identifier |>> Col) stream
            else
                (fail "stored program variable") stream

    (puint64 .>> ws |>> fun n -> Lit(VInt(int64 (min n (uint64 Int32.MaxValue)))))
    <|> placeholderAtom
    <|> localVariable

/// `LIMIT n`, `LIMIT n OFFSET m`, and the MySQL-specific `LIMIT m, n` (which
/// means offset `m`, count `n` — the arguments are in the opposite order
/// from `LIMIT n OFFSET m`).
let private limitClause: Parser<Expr option * Expr option, unit> =
    keyword "LIMIT" >>. limitTok
    >>= fun a ->
        (sym "," >>. limitTok |>> fun b -> (Some b, Some a))
        <|> (keyword "OFFSET" >>. limitTok |>> fun b -> (Some a, Some b))
        <|> preturn (Some a, None)

/// `[db.]table [[AS] alias]` — the alias form omits `AS` too (`FROM t x`),
/// same as MySQL; `identifier` already backtracks cleanly off a reserved
/// word (e.g. `WHERE`), so no `attempt` is needed around the bare-alias
/// alternative.
let private indexHint: Parser<TableIndexHint, unit> =
    let kind =
        (keyword "USE" >>% UseIndex)
        <|> (keyword "FORCE" >>% ForceIndex)
        <|> (keyword "IGNORE" >>% IgnoreIndex)
    let scope =
        keyword "FOR"
        >>. ((keyword "JOIN" >>% IndexJoin)
             <|> attempt (keyword "ORDER" >>. keyword "BY" >>% IndexOrderBy)
             <|> attempt (keyword "GROUP" >>. keyword "BY" >>% IndexGroupBy))
    let indexes =
        between (sym "(") (sym ")") (sepBy ((keyword "PRIMARY" >>% "PRIMARY") <|> identifier) (sym ","))
    pipe3 (kind .>> (keyword "INDEX" <|> keyword "KEY")) (opt scope) indexes (fun kind scope indexes ->
        { Kind = kind
          Scope = scope
          Indexes = indexes })

let private tableRef: Parser<TableRef, unit> =
    (identifier .>>. opt (sym "." >>. qualifiedIdentifier))
    .>>. opt (keyword "PARTITION" >>. between (sym "(") (sym ")") (sepBy1 identifier (sym ",")))
    .>>. opt ((keyword "AS" >>. identifierWord .>> ws) <|> identifier)
    .>>. many indexHint
    |>> fun ((((first, second), partitions), alias), hints) ->
        match second with
        | Some table -> { Database = Some first; Table = table; Alias = alias; Partitions = Option.defaultValue [] partitions; IndexHints = hints }
        | None -> { Database = None; Table = first; Alias = alias; Partitions = Option.defaultValue [] partitions; IndexHints = hints }

let private withClause: Parser<CommonTableExpr list, unit> =
    let capturedBody =
        pipe3 getPosition (sym "(" >>. selectQuery .>> pchar ')') getPosition (fun start body finish ->
            let state = parserState ()
            let first = sourcePosition state (int start.Index)
            let last = sourcePosition state (int finish.Index)
            body, Some(state.SourceText.Substring(first, last - first))) .>> ws
    let ordinaryBody = between (sym "(") (sym ")") selectQuery |>> fun body -> body, None
    let body stream =
        if (parserState ()).QueryBlocks.IsSome then capturedBody stream else ordinaryBody stream
    keyword "WITH" >>. opt (keyword "RECURSIVE")
    >>= fun recursive ->
        sepBy1
            (identifier
             .>>. opt (between (sym "(") (sym ")") (sepBy1 identifier (sym ",")))
             .>> keyword "AS"
             .>>. body
             |>> fun ((name, cols), (body, source)) ->
                 let cte =
                     { CteName = name
                       CteColumns = cols |> Option.defaultValue []
                       Recursive = recursive.IsSome
                       Body = body }
                 match (parserState ()).QueryBlocks, source with
                 | Some capture, Some text -> capture.CteBodies.Add(cte, text)
                 | _ -> ()
                 cte)
            (sym ",")

/// `UNION`/`INTERSECT`/`EXCEPT`, each `[ALL|DISTINCT]`, between two
/// `SELECT`s — `ALL` keeps duplicates, the bare operator (or an explicit
/// `DISTINCT`) dedupes, matching MySQL's default for all three. Precedence
/// isn't expressed here: the flat operator list carries it to
/// `Executor.runTopLevelUnion` (see `Ast.SetOp`).
let private unionOp: Parser<SetOp, unit> =
    let all = (keyword "ALL" >>% true) <|> (optional (keyword "DISTINCT") >>% false)

    ((keyword "UNION" >>% OpUnion) <|> (keyword "INTERSECT" >>% OpIntersect) <|> (keyword "EXCEPT" >>% OpExcept))
    .>>. all
    |>> fun (ctor, isAll) -> ctor isAll

/// One `SELECT`, or a `UNION`-chained sequence of them — shared between a
/// top-level statement (`selectOrUnionStmt`) and a derived table's body
/// (`derivedTable`), since MySQL allows `UNION` in both places and each
/// branch may be individually parenthesized (`parenthesizedSetBranch`).
let private selectOrUnionBranches, selectOrUnionBranchesRef =
    createParserForwardedToRef<(SelectStmt * bool) * (SetOp * (SelectStmt * bool)) list, unit> ()

let private parenthesizedSetBranch: Parser<SelectStmt * bool, unit> =
    attempt (sym "(" >>. selectQuery .>> sym ")")
    |>> fun body -> SelectStmt.ofExpressionQuery body, true

/// A whole set operation wrapped in one more layer of parens and standing on
/// its own — `((SELECT ...) EXCEPT ALL (SELECT ...)) ORDER BY x`, the shape a
/// set operation with a trailing `ORDER BY` has to be written in. The group's
/// branches splice straight into the enclosing list only while nothing
/// follows the group. When another set operator follows, `parenthesizedSetBranch`
/// keeps the group atomic through the existing derived-set representation.
let private parenSetGroup: Parser<(SelectStmt * bool) * (SetOp * (SelectStmt * bool)) list, unit> =
    attempt (
        sym "("
        >>. selectOrUnionBranches
        >>= (fun (first, rest) ->
            if rest.IsEmpty then
                fail "not a parenthesized set operation"
            else
                preturn (first, rest))
        .>> sym ")"
        .>> notFollowedBy unionOp
    )

let private setBranch =
    parenthesizedSetBranch
    <|> (selectStmtRecord |>> fun select -> select, false)

selectOrUnionBranchesRef.Value <-
    parenSetGroup
    <|> (setBranch .>>. many (unionOp .>>. setBranch))

/// A trailing union-level `ORDER BY`/`LIMIT`, tried only once at least one
/// `UNION` branch has parsed — what `MySqlGrammar::compileUnionOrders`/
/// `compileUnionLimit` emit for `->union(...)->orderBy()->limit()`, legal
/// once every branch is individually parenthesized (a bare final branch's
/// own trailing clause already grammatically belongs to the union as a
/// whole, so there's nothing left here to parse in that case — see
/// `combineUnion`'s doc). Independently optional, like a plain `SELECT`'s.
let private unionTailClause: Parser<OrderKey list option * (Expr option * Expr option) option, unit> =
    opt (keyword "ORDER" >>. keyword "BY" >>. sepBy1 orderKey (sym ",")) .>>. opt limitClause

/// Resolves one `selectOrUnionBranches` parse plus its optional
/// `unionTailClause` into the union's own `(first, rest, orderBy, limit,
/// offset)`, shared between `selectOrUnionStmt` and `derivedTable`. Real
/// MySQL only lets a branch's own trailing `ORDER BY`/`LIMIT` win over the
/// union's when that branch is individually parenthesized
/// (`(SELECT ... ORDER BY x)`) — a bare final branch's clause always belongs
/// to the union as a whole instead, so it's promoted here when no explicit
/// union-level clause was parsed. Requires `rest` non-empty; both call sites
/// only invoke this once they've confirmed at least one `UNION` branch.
let private combineUnion
    ((first, _): SelectStmt * bool)
    (rest: (SetOp * (SelectStmt * bool)) list)
    ((unionOrderBy, unionLimitOffset): OrderKey list option * (Expr option * Expr option) option)
    : SelectStmt * (SetOp * SelectStmt) list * OrderKey list * Expr option * Expr option =
    // The bare (unparenthesized) final branch's trailing ORDER BY/LIMIT
    // belongs to the union as a whole — strip it from that branch so it
    // doesn't re-run the clause against its own columns (`... UNION SELECT
    // 2 ORDER BY v` would otherwise resolve `v` — a union-level alias —
    // inside the branch and 1054). Parenthesized branches keep their own.
    let restStmts =
        rest
        |> List.mapi (fun i (op, (s, parenthesized)) ->
            if i = rest.Length - 1 then
                let s = SelectStmt.withoutDestination s

                if not parenthesized then
                    op, { s with OrderBy = []; Limit = None; Offset = None }
                else
                    op, s
            else
                op, s)

    let lastStmt, lastParenthesized = rest |> List.last |> snd

    let promotedOrderBy, promotedLimit, promotedOffset =
        if lastParenthesized then [], None, None else lastStmt.OrderBy, lastStmt.Limit, lastStmt.Offset

    let orderBy = unionOrderBy |> Option.defaultValue promotedOrderBy

    let limit, offset =
        match unionLimitOffset with
        | Some(l, o) -> l, o
        | None -> promotedLimit, promotedOffset

    let first =
        { first with
            IntoVariables = lastStmt.IntoVariables
            IntoFile = lastStmt.IntoFile }

    first, restStmts, orderBy, limit, offset

/// `FROM (SELECT ...) AS alias` — a derived table; the alias is required
/// (MySQL rejects an unaliased one), so unlike `tableRef`'s optional alias
/// this one is a plain `identifier`, not an `opt`. Tried with `attempt`
/// ahead of `tableRef |>> FromTable` since both start by looking for `(` vs.
/// a bare identifier — no ambiguity in practice (a real table name is never
/// `(`), but `attempt` keeps the two alternatives cleanly independent. The
/// body may itself carry a `WITH` clause or `UNION` (Laravel's `unionAll(...)->paginate()`
/// compiles to `SELECT COUNT(*) FROM ((SELECT ...) UNION (SELECT ...)) AS
/// alias`), hence `selectQuery` rather than a bare `selectStmtRecord`.
let private derivedTable: Parser<FromItem, unit> =
    attempt (
        sym "("
        >>. selectQuery
        .>> sym ")"
        .>>. ((keyword "AS" >>. identifier) <|> identifier)
    )
    |>> fun (selectOrUnion, alias) -> FromSubquery(selectOrUnion, alias)

/// `LATERAL (SELECT ...) [AS] alias` — same grammar as `derivedTable`, one
/// `LATERAL` keyword ahead of it, producing the correlated `FromLateral` case.
let private lateralTable: Parser<FromItem, unit> =
    attempt (keyword "LATERAL" >>. derivedTable)
    |>> function
        | FromSubquery(body, alias) -> FromLateral(body, alias)
        | other -> other

let private uniformRowWidth (rows: Expr list list) =
    match rows with
    | [] -> None
    | first :: rest ->
        let width = first.Length
        if rest |> List.forall (fun row -> row.Length = width) then Some width else None

/// `(VALUES ROW(...), ROW(...)) [AS] alias [(c1, c2, ...)]` — MySQL 8's table
/// value constructor. Desugared into the `UNION ALL` of one-row `SELECT`s it
/// is exactly equivalent to, so it needs no `FromItem` case and no executor
/// path of its own: the union machinery already reconciles the column types
/// across rows the way `VALUES` does, keeps duplicates, and preserves order.
/// Without an explicit column list MySQL names the columns `column_0`,
/// `column_1`, ... (oracle-verified).
let private valuesTable: Parser<FromItem, unit> =
    let rowCtor = keyword "ROW" >>. between (sym "(") (sym ")") (sepBy1 expr (sym ","))

    attempt (sym "(" >>. keyword "VALUES" >>. sepBy1 rowCtor (sym ",") .>> sym ")")
    .>>. ((keyword "AS" >>. identifier) <|> identifier)
    .>>. opt (between (sym "(") (sym ")") (sepBy1 identifier (sym ",")))
    >>= fun ((rows, alias), colNames) ->
        match uniformRowWidth rows with
        | None ->
            fail "every ROW() of a VALUES table must have the same number of columns"
        | Some width ->
            let names =
                match colNames with
                | Some ns when List.length ns <> width -> []
                | Some ns -> ns
                | None -> List.init width (sprintf "column_%d")

            if names.IsEmpty then
                fail "the column list of a VALUES table must match its ROW() width"
            else
                let branch (cells: Expr list) : SelectStmt =
                    { Projections = List.map2 (fun name cell -> Projection.create cell (Some name)) names cells
                      IntoVariables = []
                      IntoFile = None
                      Distinct = false
                      CalculateFoundRows = false
                      StraightJoin = false
                      From = None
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
                      Locking = [] }

                match rows with
                | [ single ] -> preturn (FromSubquery(PlainSelect(branch single), alias))
                | head :: tail ->
                    preturn (
                        FromSubquery(
                            UnionSelect(branch head, tail |> List.map (fun r -> OpUnion true, branch r), [], None, None),
                            alias
                        )
                    )
                | [] -> fail "VALUES needs at least one ROW()"

/// One `COLUMNS (...)` entry: `name FOR ORDINALITY`, `name TYPE PATH 'path'`
/// with its optional `DEFAULT ... ON EMPTY|ERROR` clauses, or `name TYPE
/// EXISTS PATH 'path'`. `columnType` is the CREATE TABLE/CAST type grammar,
/// so every declarable type works here too, and `NESTED [PATH] 'p' COLUMNS
/// (...)` recurses into this same rule.
let private jsonTableColumn, jsonTableColumnRef = createParserForwardedToRef<JsonTableColumn, unit> ()

let private nestedJsonTableColumn: Parser<JsonTableColumn, unit> =
    attempt (keyword "NESTED" >>. optional (keyword "PATH") >>. stringLit)
    .>> keyword "COLUMNS"
    .>>. between (sym "(") (sym ")") (sepBy1 jsonTableColumn (sym ","))
    |>> fun (path, columns) -> NestedColumns((match path with VString s -> s | _ -> ""), columns)

let private flatJsonTableColumn: Parser<JsonTableColumn, unit> =
    let asText v = match v with VString s -> s | _ -> ""

    // The DEFAULT value is a string of *JSON text*, not a SQL literal:
    // `DEFAULT '"zz"'` substitutes `zz` (the JSON string, unquoted), while
    // the un-JSON `'zz'` is 3141 and the bare number `7` is 1235. Only a
    // JSON string is unquoted; anything else keeps its JSON text for the
    // column's own coercion to consume.
    let jsonDefault (v: Value) : Value option =
        match v with
        | VString s ->
            try
                match Text.Json.Nodes.JsonNode.Parse s with
                | null -> Some VNull
                | node when node.GetValueKind() = Text.Json.JsonValueKind.String -> Some(VString(node.GetValue<string>()))
                | node -> Some(VString(node.ToJsonString()))
            with _ ->
                None
        | _ -> None

    // `DEFAULT <json-text> ON EMPTY|ERROR`, in MySQL's fixed ON EMPTY-then-ON
    // ERROR order; `NULL ON EMPTY|ERROR` restates the default, so it parses
    // to the same `None` an absent clause gives.
    let onClause (which: string) : Parser<JsonTableAction, unit> =
        opt (
            attempt (
                ((keyword "DEFAULT" >>. literalValue
                  >>= fun v ->
                      match jsonDefault v with
                      | Some d -> preturn (JsonDefault d)
                      | None -> fail "DEFAULT for a JSON_TABLE column must be a string of valid JSON text")
                 <|> (keyword "NULL" >>% JsonNull)
                 <|> (keyword "ERROR" >>% JsonError))
                .>> keyword "ON"
                .>> keyword which
            )
        )
        |>> Option.defaultValue JsonNull

    identifier
    >>= fun name ->
        (keyword "FOR" >>. keyword "ORDINALITY" >>% ForOrdinality name)
        <|> (columnType
             >>= fun ty ->
                 (attempt (keyword "EXISTS" >>. keyword "PATH") >>. stringLit
                  |>> fun p -> ExistsColumn(name, ty, asText p))
                 <|> (keyword "PATH" >>. stringLit .>>. onClause "EMPTY" .>>. onClause "ERROR"
                      |>> fun ((p, onEmpty), onError) -> PathColumn(name, ty, asText p, onEmpty, onError)))

jsonTableColumnRef.Value <- nestedJsonTableColumn <|> flatJsonTableColumn

/// `JSON_TABLE(expr, 'path' COLUMNS (col, ...)) [AS] alias` — the alias is
/// required (MySQL's 3667 "Every table function must have an alias"), same
/// grammar shape as `derivedTable`'s mandatory alias. The `attempt` only
/// spans `JSON_TABLE (`, so a real table that happens to be named
/// `json_table` still parses through `tableRef` when no paren follows.
let private jsonTable: Parser<FromItem, unit> =
    attempt (keyword "JSON_TABLE" >>. sym "(")
    >>. expr
    .>> sym ","
    .>>. stringLit
    .>> keyword "COLUMNS"
    .>> sym "("
    .>>. sepBy1 jsonTableColumn (sym ",")
    .>> sym ")"
    .>> sym ")"
    .>>. ((keyword "AS" >>. identifier) <|> identifier)
    |>> fun (((source, path), columns), alias) ->
        FromJsonTable(
            source,
            (match path with
             | VString s -> s
             | _ -> ""),
            columns,
            alias
        )

let private fromJoinChain, fromJoinChainRef = createParserForwardedToRef<FromItem * Join list, unit> ()

let private fromItem: Parser<FromItem, unit> =
    lateralTable <|> derivedTable <|> valuesTable <|> jsonTable <|> (tableRef |>> FromTable)
    <|> (between (sym "(") (sym ")") fromJoinChain |>> FromJoinGroup)

let private joinKind: Parser<JoinKind, unit> =
    attempt (keyword "NATURAL" >>. keyword "LEFT" >>. optional (keyword "OUTER") >>. keyword "JOIN" >>% NaturalLeftJoin)
    <|> attempt (keyword "NATURAL" >>. keyword "RIGHT" >>. optional (keyword "OUTER") >>. keyword "JOIN" >>% NaturalRightJoin)
    <|> (keyword "NATURAL" >>. optional (keyword "INNER") >>. keyword "JOIN" >>% NaturalJoin)
    <|> (keyword "CROSS" >>. keyword "JOIN" >>% CrossJoin)
    <|> (keyword "INNER" >>. keyword "JOIN" >>% InnerJoin)
    <|> (keyword "LEFT" >>. optional (keyword "OUTER") >>. keyword "JOIN" >>% LeftJoin)
    <|> (keyword "RIGHT" >>. optional (keyword "OUTER") >>. keyword "JOIN" >>% RightJoin)
    <|> (keyword "JOIN" >>% InnerJoin)
    <|> (keyword "STRAIGHT_JOIN" >>% StraightJoin)

let private usingClause: Parser<string list, unit> =
    keyword "USING" >>. between (sym "(") (sym ")") (sepBy1 identifier (sym ","))

/// MySQL accepts CROSS JOIN as a synonym for INNER JOIN. Keep CrossJoin
/// for Cartesian products only, so stored views retain explicit conditions.
let private joinClause: Parser<Join, unit> =
    joinKind .>>. fromItem
    >>= fun (kind, table) ->
        let unconditional = { Kind = kind; Table = table; On = Lit(VInt 1L); Using = [] }
        let conditional = if kind = CrossJoin then { unconditional with Kind = InnerJoin } else unconditional
        let condition =
            (keyword "ON" >>. expr |>> fun onExpr -> { conditional with On = onExpr })
            <|> (usingClause |>> fun cols -> { conditional with Using = cols })

        match kind with
        | NaturalJoin | NaturalLeftJoin | NaturalRightJoin -> preturn unconditional
        | LeftJoin | RightJoin -> condition
        | InnerJoin | CrossJoin | StraightJoin -> condition <|> preturn unconditional

let private joinedTables: Parser<FromItem * Join list, unit> =
    let explicitJoins = fromItem .>>. many joinClause
    explicitJoins .>>. many (sym "," >>. explicitJoins)
    |>> fun ((first, joins), commaOperands) ->
        // Explicit joins bind more tightly than a comma. Their ON clauses
        // see only their operands, while lateral sources can see earlier tables.
        let commaJoins =
            commaOperands |> List.map (fun (source, joined) ->
                let operand = if joined.IsEmpty then source else FromJoinGroup(source, joined)
                { Kind = CrossJoin; Table = operand; On = Lit(VInt 1L); Using = [] })
        first, joins @ commaJoins

fromJoinChainRef.Value <-
    joinedTables
    |>> fun (source, joins) ->
        match source with
        | FromJoinGroup(inner, innerJoins) -> inner, innerJoins @ joins
        | _ -> source, joins

/// `GROUP BY expr, ... [WITH ROLLUP]` — the flag rides along with the keys
/// since it only ever qualifies them.
let private groupByClause: Parser<Expr list * bool, unit> =
    keyword "GROUP" >>. keyword "BY" >>. sepBy1 expr (sym ",")
    .>>. opt (attempt (keyword "WITH" >>. keyword "ROLLUP"))
    |>> fun (keys, rollup) -> keys, rollup.IsSome

/// `WINDOW w AS (...), w2 AS (...)` — named window definitions an `OVER w`
/// resolves against at execution time.
let private windowClause: Parser<(string * WindowSpec) list, unit> =
    keyword "WINDOW"
    >>. sepBy1 (identifier .>> keyword "AS" .>>. between (sym "(") (sym ")") windowSpecBody) (sym ",")

let private havingClause: Parser<Expr, unit> = keyword "HAVING" >>. expr

let private lockClause: Parser<LockingRead, unit> =
    let strength =
        choice
            [ keyword "UPDATE" >>% UpdateLock
              keyword "SHARE" >>% ShareLock ]

    let wait =
        choice
            [ keyword "NOWAIT" >>% NoWait
              keyword "SKIP" >>. keyword "LOCKED" >>% SkipLocked ]

    (keyword "FOR"
     >>. strength
     .>>. opt (keyword "OF" >>. sepBy1 identifier (sym ","))
     .>>. opt wait
     |>> fun ((strength, tables), wait) ->
         { Strength = strength
           Tables = tables |> Option.defaultValue []
           Wait = wait |> Option.defaultValue WaitForLocks })
    <|> (keyword "LOCK"
         >>. keyword "IN"
         >>. keyword "SHARE"
         >>. keyword "MODE"
         >>% { Strength = ShareLock
               Tables = []
               Wait = WaitForLocks })

let private selectModifiers: Parser<bool * bool * bool, unit> =
    let duplicateMode =
        opt (choice [ keyword "DISTINCT" >>% true; keyword "DISTINCTROW" >>% true; keyword "ALL" >>% false ])

    let optimizerHint =
        choice
            [ keyword "SQL_CALC_FOUND_ROWS" >>% (true, false)
              keyword "STRAIGHT_JOIN" >>% (false, true)
              keyword "HIGH_PRIORITY" >>% (false, false)
              keyword "SQL_SMALL_RESULT" >>% (false, false)
              keyword "SQL_BIG_RESULT" >>% (false, false)
              keyword "SQL_BUFFER_RESULT" >>% (false, false)
              keyword "SQL_NO_CACHE" >>% (false, false) ]

    duplicateMode .>>. many optimizerHint
    |>> fun (distinct, modifiers) ->
        Option.defaultValue false distinct,
        (modifiers |> List.exists fst),
        (modifiers |> List.exists snd)

let private selectHead =
    selectModifiers
    .>>. sepBy1 projection (sym ",")
    .>>. opt selectDestination
    |>> fun (((distinct, calculateFoundRows, straightJoin), projections), destination) ->
        distinct, calculateFoundRows, straightJoin, projections, destination

let private selectRecord =
    (keyword "SELECT" >>. selectHead
     .>>. opt (keyword "FROM" >>. fromJoinChain)
     .>>. opt (keyword "WHERE" >>. expr)
     .>>. opt groupByClause
     .>>. opt havingClause
     .>>. opt windowClause
     .>>. opt (keyword "ORDER" >>. keyword "BY" >>. sepBy1 orderKey (sym ","))
     .>>. opt limitClause
     .>>. opt selectDestination
     .>>. many lockClause
     .>>. opt selectDestination)
    >>= fun (((((((((((distinct, calculateFoundRows, straightJoin, projs, headDestination), fromAndJoins), where), groupBy), having), windows), orderBy), limitOffset), beforeLock), locking), trailing) ->
        let limit, offset = limitOffset |> Option.defaultValue (None, None)
        let from = fromAndJoins |> Option.map fst
        let joins = fromAndJoins |> Option.map snd |> Option.defaultValue []
        let destinations = [ headDestination; beforeLock; trailing ] |> List.choose id

        match destinations with
        | _ :: _ :: _ -> fail "SELECT can contain only one INTO clause"
        | destination ->
            let intoVariables, intoFile =
                match destination with
                | [ ParsedVariables variables ] -> variables, None
                | [ ParsedFile file ] -> [], Some file
                | [] -> [], None
                | _ -> [], None

            preturn
                { Projections = projs
                  IntoVariables = intoVariables
                  IntoFile = intoFile
                  Distinct = distinct
                  CalculateFoundRows = calculateFoundRows
                  StraightJoin = straightJoin
                  From = from
                  Joins = joins
                  Where = where
                  GroupBy = groupBy |> Option.map fst |> Option.defaultValue []
                  Rollup = groupBy |> Option.map snd |> Option.defaultValue false
                  Windows = windows |> Option.defaultValue []
                  Ctes = []
                  Having = having
                  OrderBy = orderBy |> Option.defaultValue []
                  Limit = limit
                  Offset = offset
                  Locking = locking }

let private selectRecordWithPosition =
    pipe2 getPosition selectRecord (fun position select ->
        let state = parserState ()
        state.QueryBlocks |> Option.iter (fun blocks -> blocks.Selects.[sourcePosition state (int position.Index)] <- select)
        select)

selectStmtRecordRef.Value <- fun stream ->
    if (parserState ()).QueryBlocks.IsSome then selectRecordWithPosition stream
    else selectRecord stream

selectQueryRef.Value <-
    opt withClause .>>. selectOrUnionBranches
    >>= fun (ctes, (first, rest)) ->
        let first =
            match ctes with
            | Some ctes -> { fst first with Ctes = ctes }, snd first
            | None -> first

        match rest with
        | [] -> preturn (PlainSelect(fst first))
        | _ ->
            let leading = fst first :: (rest |> List.take (rest.Length - 1) |> List.map (snd >> fst))

            if leading |> List.exists SelectStmt.hasDestination then
                fail "only the last query block can contain INTO"
            else
                unionTailClause |>> fun tail -> combineUnion first rest tail |> UnionSelect

/// A single `SELECT`, or a `UNION`-chained sequence of them. Each
/// branch is a full `selectStmtRecord` (so it can itself carry a trailing
/// `ORDER BY`/`LIMIT`/lock clause), and a genuine union-level clause
/// (`unionTailClause`) is tried once at least one `UNION` branch parsed —
/// `combineUnion` picks between the two per branch/clause.
let private selectOrUnionStmt: Parser<Statement, unit> =
    selectQuery
    |>> function
        | PlainSelect select -> Select select
        | UnionSelect(first, rest, orderBy, limit, offset) -> Union(first, rest, orderBy, limit, offset)

let private createTableAs: Parser<Statement, unit> =
    (keyword "CREATE" >>. keyword "TABLE"
     >>. (opt (attempt (keyword "IF" >>. keyword "NOT" >>. keyword "EXISTS")) |>> Option.isSome)
     .>>. qualifiedTableName
     .>>. tableOptions
     .>> optional (keyword "AS")
     .>>. selectOrUnionStmt)
    |>> fun (((ifNotExists, name), options), query) ->
        CreateTableAs(name, query, ifNotExists, options.RequestedEngine)

let private querySelect projections from orderBy limit offset =
    { Projections = projections
      IntoVariables = []
      IntoFile = None
      Distinct = false
      CalculateFoundRows = false
      StraightJoin = false
      From = from
      Joins = []
      Where = None
      GroupBy = []
      Rollup = false
      Windows = []
      Ctes = []
      Having = None
      OrderBy = orderBy
      Limit = limit
      Offset = offset
      Locking = [] }

let private queryTail =
    opt (keyword "ORDER" >>. keyword "BY" >>. sepBy1 orderKey (sym ","))
    .>>. opt limitClause
    |>> fun (orderBy, limitOffset) ->
        let limit, offset = limitOffset |> Option.defaultValue (None, None)
        orderBy |> Option.defaultValue [], limit, offset

let private tableQueryStmt: Parser<Statement, unit> =
    keyword "TABLE" >>. tableRef .>>. queryTail
    |>> fun (table, (orderBy, limit, offset)) ->
        Select(querySelect [ Projection.create (Star None) None ] (Some(FromTable table)) orderBy limit offset)

let private valuesQueryStmt: Parser<Statement, unit> =
    let row = keyword "ROW" >>. between (sym "(") (sym ")") (sepBy1 expr (sym ","))

    keyword "VALUES" >>. sepBy1 row (sym ",") .>>. queryTail
    >>= fun (rows, (orderBy, limit, offset)) ->
        match uniformRowWidth rows with
        | None ->
            fail "all VALUES rows must have the same number of columns"
        | Some _ ->
            let selectOf values =
                values
                |> List.mapi (fun index value -> Projection.create value (Some(sprintf "column_%d" index)))
                |> fun projections -> querySelect projections None [] None None

            match rows with
            | [ values ] -> preturn (Select { selectOf values with OrderBy = orderBy; Limit = limit; Offset = offset })
            | first :: rest ->
                preturn (Union(selectOf first, rest |> List.map (fun values -> OpUnion true, selectOf values), orderBy, limit, offset))
            | [] -> fail "VALUES requires at least one row"

/// An assignment target, `col` or `table.col` (Laravel's `touch()` qualifies
/// `updated_at` with the table name even in a single-table `UPDATE`) — the
/// table part only matters once there's more than one table in scope (a
/// multi-table `UPDATE ... JOIN`); a single-table `UPDATE` still parses one
/// the same way it always could, `Executor` just never needs it there.
let private assignment: Parser<Assignment, unit> =
    ((identifier .>>. opt (sym "." >>. qualifiedIdentifier)) .>> sym "=") .>>. expr
    |>> function
        | (first, None), value -> { Table = None; Column = first; Value = value }
        | (first, Some col), value -> { Table = Some first; Column = col; Value = value }

/// `[ORDER BY ...] [LIMIT n]`, legal only on a single-table `UPDATE`/`DELETE`
/// (`joins` empty) — matching MySQL's own grammar restriction, a
/// multi-table form simply never attempts to parse this trailing clause, so
/// leftover `ORDER BY`/`LIMIT` tokens after a JOIN'd `UPDATE`/`DELETE` fall
/// through to `Parser.parse`'s top-level `eof` and surface as an ordinary
/// syntax error — the same 1064 real MySQL gives that combination.
let private singleTableOrderLimit (joins: Join list) : Parser<OrderKey list * Expr option, unit> =
    if joins.IsEmpty then
        (opt (keyword "ORDER" >>. keyword "BY" >>. sepBy1 orderKey (sym ",")) |>> Option.defaultValue [])
        .>>. opt (keyword "LIMIT" >>. limitTok)
    else
        preturn ([], None)

/// The mutation executor keeps a physical table or view in `UpdateStmt.From`.
/// A grouped first operand is the same left-deep join chain when its joins
/// precede the following joins. An independent derived source may then lead
/// a multi-table UPDATE when its first join is to a table/view. Swap those
/// operands, reversing LEFT/RIGHT direction when needed.
let private updateSources: Parser<TableRef * Join list, unit> =
    joinedTables
    >>= fun (source, joins) ->
        let independentGroup (first: FromItem) (groupedJoins: Join list) =
            let available = HashSet<string>(StringComparer.OrdinalIgnoreCase)
            FromItem.tryQualifier first |> Option.iter (fun name -> available.Add name |> ignore)
            let referencesOutside (known: HashSet<string>) expression =
                not (Expression.collectSubqueries expression).IsEmpty
                || Expression.exists (function
                    | Col _ -> true
                    | QualifiedCol(name, _) -> not (known.Contains name)
                    | _ -> false) expression
            groupedJoins
            |> List.forall (fun inner ->
                let sourceAllowed =
                    match inner.Table with
                    | FromTable _ | FromSubquery _ -> true
                    | FromJsonTable(expression, _, _, _) -> not (referencesOutside available expression)
                    | FromLateral(PlainSelect select, _)
                        when select.Joins.IsEmpty && select.Ctes.IsEmpty
                             && select.Windows.IsEmpty && select.IntoVariables.IsEmpty
                             && select.IntoFile.IsNone && select.Locking.IsEmpty ->
                        let known = HashSet<string>(available, StringComparer.OrdinalIgnoreCase)
                        let localSourceAllowed =
                            match select.From with
                            | None -> true
                            | Some(FromTable table) ->
                                known.Add(table.Alias |> Option.defaultValue table.Table) |> ignore
                                true
                            | _ -> false
                        localSourceAllowed
                        && ([ yield! select.Projections |> List.map _.Expression
                              yield! Option.toList select.Where
                              yield! select.GroupBy
                              yield! Option.toList select.Having
                              yield! select.OrderBy |> List.map fst
                              yield! Option.toList select.Limit
                              yield! Option.toList select.Offset ]
                            |> List.forall (referencesOutside known >> not))
                    | _ -> false
                if not sourceAllowed then false
                else
                    FromItem.tryQualifier inner.Table
                    |> Option.iter (fun name -> available.Add name |> ignore)
                    not (referencesOutside available inner.On))
        // Reorient a first outer join with an independent group on the right.
        // LATERAL and JSON_TABLE expressions reaching the original left source
        // need that source in scope and keep their original association.
        let source, joins =
            match source, joins with
            | FromTable table, ({ Kind = (LeftJoin | RightJoin) as kind
                                  Table = FromJoinGroup(FromTable groupedFirst, groupedJoins) } as join) :: rest
                when independentGroup (FromTable groupedFirst) groupedJoins ->
                let reversed = if kind = LeftJoin then RightJoin else LeftJoin
                let outer = { join with Kind = reversed; Table = FromTable table }
                FromTable groupedFirst, groupedJoins @ (outer :: rest)
            | _ -> source, joins
        let rec ungroupFirst source joins =
            match source with
            | FromJoinGroup(first, groupedJoins) -> ungroupFirst first (groupedJoins @ joins)
            | _ -> source, joins
        let source, joins = ungroupFirst source joins
        match source, joins with
        | FromTable table, _ -> preturn (table, joins)
        | (FromLateral _ | FromJsonTable _), ({ Kind = (RightJoin | NaturalRightJoin); Table = FromTable table } as first) :: rest ->
            preturn (table, Join.reverseRightOperand source first :: rest)
        | FromSubquery _, ({ Table = FromTable table; Using = [] } as first) :: rest ->
            match first.Kind with
            | InnerJoin -> preturn (table, { first with Table = source } :: rest)
            | LeftJoin -> preturn (table, { first with Kind = RightJoin; Table = source } :: rest)
            | RightJoin -> preturn (table, { first with Kind = LeftJoin; Table = source } :: rest)
            | _ -> fail "UPDATE requires an inner or outer join after a derived source"
        | _ -> fail "UPDATE requires a table or a joined table after a derived source"

/// `UPDATE source [JOIN ...] SET assignments [WHERE ...] [ORDER BY ...]
/// [LIMIT ...]`.
let private updateStmt: Parser<Statement, unit> =
    (keyword "UPDATE" >>. (opt (keyword "IGNORE") |>> Option.isSome) .>>. updateSources .>> keyword "SET" .>>. sepBy1 assignment (sym ","))
    >>= fun ((ignoreErrors, (from, joins)), assignments) ->
        opt (keyword "WHERE" >>. expr) .>>. singleTableOrderLimit joins
        |>> fun (where, (orderBy, limit)) ->
            Update
                { Ctes = []
                  Ignore = ignoreErrors
                  From = from
                  Joins = joins
                  Assignments = assignments
                  Where = where
                  OrderBy = orderBy
                  Limit = limit }

/// `DELETE t1[, t2, ...] FROM t1 JOIN t2 ON ... [WHERE ...]` — the
/// multi-table form naming its delete targets before `FROM`.
let private namedTargetsDelete: Parser<string list * DeleteSource, unit> =
    attempt (sepBy1 identifier (sym ",") .>> keyword "FROM")
    .>>. fromJoinChain
    |>> fun (targets, (source, joins)) -> targets, MultiDeleteSource(source, joins)

/// `DELETE FROM t1[, t2, ...] USING t1 JOIN t2 ON ... [WHERE ...]` — the
/// `USING` multi-table form; the target list (before `USING`) names which
/// of the `USING` join's tables actually lose rows.
let private usingDelete: Parser<string list * DeleteSource, unit> =
    attempt (keyword "FROM" >>. sepBy1 identifier (sym ",") .>> keyword "USING")
    .>>. fromJoinChain
    |>> fun (targets, (source, joins)) -> targets, MultiDeleteSource(source, joins)

/// `DELETE FROM t1 [WHERE ...] [ORDER BY ...] [LIMIT n]` — single-table;
/// `Targets` is just `t1` itself (by its alias, if it has one).
let private singleTableDeleteHead: Parser<string list * DeleteSource, unit> =
    keyword "FROM" >>. tableRef
    |>> fun from -> [ from.Alias |> Option.defaultValue from.Table ], SingleDeleteTable from

let private deleteStmt: Parser<Statement, unit> =
    keyword "DELETE" >>. (opt (keyword "IGNORE") |>> Option.isSome)
    .>>. (namedTargetsDelete <|> usingDelete <|> singleTableDeleteHead)
    >>= fun (ignoreErrors, (targets, source)) ->
        let orderLimit =
            match source with
            | SingleDeleteTable _ -> singleTableOrderLimit []
            | MultiDeleteSource _ -> preturn ([], None)
        opt (keyword "WHERE" >>. expr) .>>. orderLimit
        |>> fun (where, (orderBy, limit)) ->
            Delete
                { Ctes = []
                  Ignore = ignoreErrors
                  Targets = targets
                  Source = source
                  Where = where
                  OrderBy = orderBy
                  Limit = limit }

let private withDmlStmt: Parser<Statement, unit> =
    withClause .>>. (updateStmt <|> deleteStmt)
    |>> fun (ctes, statement) ->
        match statement with
        | Update update -> Update { update with Ctes = ctes }
        | Delete delete -> Delete { delete with Ctes = ctes }
        | _ -> statement

/// `EXPLAIN [FORMAT=TRADITIONAL|JSON] stmt` — MySQL also accepts `DESCRIBE`/
/// `DESC` as synonyms when just describing a table's columns (not a
/// statement), out of scope here; this only covers the `EXPLAIN stmt` form.
let private explainStmt: Parser<Statement, unit> =
    let format =
        keyword "FORMAT"
        >>. sym "="
        >>. ((keyword "TRADITIONAL" >>% ExplainTraditional)
             <|> (keyword "JSON" >>% ExplainJson)
             <|> (keyword "TREE" >>% ExplainTree))

    (((keyword "EXPLAIN"
       >>. ((keyword "ANALYZE" >>% Some ExplainAnalyze) <|> opt (attempt format)))
      |>> Option.defaultValue ExplainTraditional)
     <|> (keyword "DESCRIBE" >>% ExplainTraditional)
     <|> (keyword "DESC" >>% ExplainTraditional))
    .>>. statement
    |>> Explain

// ---------------------------------------------------------------------------
// CREATE USER / DROP USER / ALTER USER — account DDL over `mysql.user`.
// ---------------------------------------------------------------------------

/// `'name'[@'host']` — name and host each an identifier or quoted string
/// (`'bob'@'%'`, `bob@localhost`, bare `bob`); host defaults to `'%'`.
let private userRef: Parser<string * string, unit> =
    identOrString .>>. (opt (sym "@" >>. identOrString) |>> Option.defaultValue "%")

let private passwordLiteral: Parser<string, unit> =
    stringLit |>> (function VString value -> value | _ -> "")

let private identified: Parser<PasswordChange, unit> =
    let plaintext plugin =
        keyword "BY" >>. passwordLiteral
        |>> fun password ->
            { Plugin = plugin
              Credential = PlaintextPassword password
              CurrentPassword = None }

    let credential =
        (keyword "BY" >>. passwordLiteral |>> PlaintextPassword)
        <|> (keyword "AS" >>. passwordLiteral |>> StoredAuthenticationString)

    keyword "IDENTIFIED"
    >>. ((keyword "WITH" >>. identOrString .>>. opt credential
         |>> fun (plugin, credential) ->
             { Plugin = Some plugin
               Credential = credential |> Option.defaultValue NoCredential
               CurrentPassword = None })
        <|> plaintext None)

type private AccountTlsAttribute =
    | TlsCipher of string
    | TlsIssuer of string
    | TlsSubject of string

let private accountTlsRequirement: Parser<AccountTlsRequirement, unit> =
    let text =
        stringLit
        |>> (function
            | VString value -> value
            | _ -> "")

    let attribute =
        choice
            [ keyword "CIPHER" >>. text |>> TlsCipher
              keyword "ISSUER" >>. text |>> TlsIssuer
              keyword "SUBJECT" >>. text |>> TlsSubject ]

    let specified =
        attribute
        .>>. many (opt (keyword "AND") >>. attribute)
        >>= fun (first, rest) ->
            let apply attributes = function
                | TlsCipher value when attributes.Cipher.IsNone -> Result.Ok { attributes with Cipher = Some value }
                | TlsIssuer value when attributes.Issuer.IsNone -> Result.Ok { attributes with Issuer = Some value }
                | TlsSubject value when attributes.Subject.IsNone -> Result.Ok { attributes with Subject = Some value }
                | TlsCipher _ -> Result.Error "CIPHER"
                | TlsIssuer _ -> Result.Error "ISSUER"
                | TlsSubject _ -> Result.Error "SUBJECT"

            (Result.Ok
                { Cipher = None
                  Issuer = None
                  Subject = None },
             first :: rest)
            ||> List.fold (fun state item -> state |> Result.bind (fun attributes -> apply attributes item))
            |> function
                | Result.Ok attributes -> preturn (RequireSpecified attributes)
                | Result.Error duplicate -> fail (sprintf "duplicate REQUIRE %s option" duplicate)

    keyword "REQUIRE"
    >>. choice
            [ keyword "NONE" >>% RequireNone
              keyword "SSL" >>% RequireSsl
              keyword "X509" >>% RequireX509
              specified ]

type private AccountResourceLimit =
    | QueriesPerHour of uint32
    | UpdatesPerHour of uint32
    | ConnectionsPerHour of uint32
    | UserConnections of uint32

let private accountResourceValue: Parser<uint32, unit> =
    (puint64 .>> ws)
    >>= fun value ->
        if value <= uint64 UInt32.MaxValue then
            preturn (uint32 value)
        else
            fail "an account resource limit must fit UNSIGNED INT"

let private accountResourceLimit: Parser<AccountResourceLimit, unit> =
    choice
        [ keyword "MAX_QUERIES_PER_HOUR" >>. accountResourceValue |>> QueriesPerHour
          keyword "MAX_UPDATES_PER_HOUR" >>. accountResourceValue |>> UpdatesPerHour
          keyword "MAX_CONNECTIONS_PER_HOUR" >>. accountResourceValue |>> ConnectionsPerHour
          keyword "MAX_USER_CONNECTIONS" >>. accountResourceValue |>> UserConnections ]

let private accountResourceLimits: Parser<AccountResourceLimits, unit> =
    keyword "WITH"
    >>. many1 accountResourceLimit
    |>> List.fold
            (fun limits resource ->
                match resource with
                | QueriesPerHour value -> { limits with MaxQueriesPerHour = Some value }
                | UpdatesPerHour value -> { limits with MaxUpdatesPerHour = Some value }
                | ConnectionsPerHour value -> { limits with MaxConnectionsPerHour = Some value }
                | UserConnections value -> { limits with MaxUserConnections = Some value })
            AccountOptions.empty.ResourceLimits

let private passwordExpiration: Parser<PasswordExpiration, unit> =
    let lifetime =
        keyword "INTERVAL"
        >>. (puint32 .>> ws)
        .>> keyword "DAY"
        >>= fun days ->
            if days > 0u && days <= uint32 UInt16.MaxValue then
                preturn (ExpirePasswordAfterDays(uint16 days))
            else
                fail "a password lifetime must be between 1 and 65535 days"

    keyword "PASSWORD"
    >>. keyword "EXPIRE"
    >>. choice
            [ keyword "DEFAULT" >>% ExpirePasswordByDefault
              keyword "NEVER" >>% NeverExpirePassword
              attempt lifetime
              preturn ExpirePassword ]

let private passwordPolicyValue: Parser<uint16, unit> =
    // mysql.user stores both policy values as SMALLINT UNSIGNED. MySQL
    // accepts a wider integer token and narrows it to that catalog shape.
    puint64 .>> ws |>> uint16

let private passwordHistory: Parser<PasswordHistoryPolicy, unit> =
    keyword "PASSWORD"
    >>. keyword "HISTORY"
    >>. ((keyword "DEFAULT" >>% DefaultPasswordHistory)
         <|> (passwordPolicyValue |>> RetainPasswordHistory))

let private passwordReuse: Parser<PasswordReusePolicy, unit> =
    keyword "PASSWORD"
    >>. keyword "REUSE"
    >>. keyword "INTERVAL"
    >>. ((keyword "DEFAULT" >>% DefaultPasswordReuse)
         <|> (passwordPolicyValue .>> keyword "DAY" |>> ForbidPasswordReuseForDays))

let private currentPasswordPolicy: Parser<CurrentPasswordPolicy, unit> =
    keyword "PASSWORD"
    >>. keyword "REQUIRE"
    >>. keyword "CURRENT"
    >>. choice
            [ keyword "DEFAULT" >>% DefaultCurrentPasswordPolicy
              keyword "OPTIONAL" >>% CurrentPasswordOptional
              preturn RequireCurrentPassword ]

let private accountLock: Parser<bool, unit> =
    keyword "ACCOUNT"
    >>. ((keyword "LOCK" >>% true) <|> (keyword "UNLOCK" >>% false))

let private accountAttribute: Parser<AccountAttribute, unit> =
    (keyword "COMMENT" >>. stringLit
     |>> (function
         | VString comment -> AccountComment comment
         | _ -> AccountComment ""))
    <|> (keyword "ATTRIBUTE" >>. stringLit
         |>> (function
             | VString json -> AccountAttributeJson json
             | _ -> AccountAttributeJson ""))

type private AccountPolicyOption =
    | PasswordExpirationOption of PasswordExpiration
    | PasswordHistoryOption of PasswordHistoryPolicy
    | PasswordReuseOption of PasswordReusePolicy
    | CurrentPasswordOption of CurrentPasswordPolicy
    | AccountLockOption of bool

let private accountPolicyOption: Parser<AccountPolicyOption, unit> =
    choice
        [ attempt (passwordExpiration |>> PasswordExpirationOption)
          attempt (passwordHistory |>> PasswordHistoryOption)
          attempt (passwordReuse |>> PasswordReuseOption)
          attempt (currentPasswordPolicy |>> CurrentPasswordOption)
          accountLock |>> AccountLockOption ]

let private applyAccountPolicyOption options = function
    | PasswordExpirationOption value -> { options with PasswordExpiration = Some value }
    | PasswordHistoryOption value -> { options with PasswordHistory = Some value }
    | PasswordReuseOption value -> { options with PasswordReuse = Some value }
    | CurrentPasswordOption value -> { options with CurrentPassword = Some value }
    | AccountLockOption value -> { options with Locked = Some value }

let private accountOptions: Parser<AccountOptions, unit> =
    opt accountTlsRequirement
    .>>. opt accountResourceLimits
    .>>. many accountPolicyOption
    .>>. opt accountAttribute
    |>> fun (((tls, resources), policies), attribute) ->
        policies
        |> List.fold applyAccountPolicyOption
            { AccountOptions.empty with
                TlsRequirement = tls
                ResourceLimits = Option.defaultValue AccountOptions.empty.ResourceLimits resources
                Attribute = attribute }

let private hasAccountOptions (options: AccountOptions) =
    options.TlsRequirement.IsSome
    || options.PasswordExpiration.IsSome
    || options.PasswordHistory.IsSome
    || options.PasswordReuse.IsSome
    || options.CurrentPassword.IsSome
    || options.Locked.IsSome
    || options.Attribute.IsSome
    || options.ResourceLimits <> AccountOptions.empty.ResourceLimits

type private ParsedForeignServerOption =
    | ForeignServerHost of string
    | ForeignServerDatabase of string
    | ForeignServerUser of string
    | ForeignServerPassword of string
    | ForeignServerPort of uint64
    | ForeignServerSocket of string
    | ForeignServerOwner of string

let private foreignServerString =
    stringLit
    |>> function
        | VString value -> value
        | _ -> ""

let private foreignServerOption =
    choice
        [ keyword "HOST" >>. foreignServerString |>> ForeignServerHost
          keyword "DATABASE" >>. foreignServerString |>> ForeignServerDatabase
          keyword "USER" >>. foreignServerString |>> ForeignServerUser
          keyword "PASSWORD" >>. foreignServerString |>> ForeignServerPassword
          keyword "PORT" >>. (puint64 .>> ws) |>> ForeignServerPort
          keyword "SOCKET" >>. foreignServerString |>> ForeignServerSocket
          keyword "OWNER" >>. foreignServerString |>> ForeignServerOwner ]

let private foreignServerOptions =
    between (sym "(") (sym ")") (sepBy1 foreignServerOption (sym ","))
    |>> List.fold
        (fun options -> function
            | ForeignServerHost value -> { options with Host = Some value }
            | ForeignServerDatabase value -> { options with Database = Some value }
            | ForeignServerUser value -> { options with User = Some value }
            | ForeignServerPassword value -> { options with Password = Some value }
            | ForeignServerPort value -> { options with Port = Some value }
            | ForeignServerSocket value -> { options with Socket = Some value }
            | ForeignServerOwner value -> { options with Owner = Some value })
        ForeignServerOptions.empty

let private createServerStmt: Parser<Statement, unit> =
    (keyword "CREATE" >>. keyword "SERVER" >>. identOrString
     .>> keyword "FOREIGN"
     .>> keyword "DATA"
     .>> keyword "WRAPPER"
     .>>. identOrString
     .>> keyword "OPTIONS"
     .>>. foreignServerOptions)
    |>> fun ((name, wrapper), options) -> CreateServer(name, wrapper, options)

let private alterServerStmt: Parser<Statement, unit> =
    (keyword "ALTER" >>. keyword "SERVER" >>. identOrString
     .>> keyword "OPTIONS"
     .>>. foreignServerOptions)
    |>> AlterServer

let private dropServerStmt: Parser<Statement, unit> =
    (keyword "DROP" >>. keyword "SERVER"
     >>. (opt (attempt (keyword "IF" >>. keyword "EXISTS")) |>> Option.isSome)
     .>>. identOrString)
    |>> fun (ifExists, name) -> DropServer(name, ifExists)

let private createUserStmt: Parser<Statement, unit> =
    (keyword "CREATE" >>. keyword "USER"
     >>. (opt (attempt (keyword "IF" >>. keyword "NOT" >>. keyword "EXISTS")) |>> Option.isSome)
     .>>. sepBy1 (userRef .>>. opt identified) (sym ",")
     .>>. accountOptions)
    |>> fun ((ifNotExists, users), options) ->
        CreateUser(
            users |> List.map (fun ((n, h), authentication) -> n, h, authentication),
            ifNotExists,
            options
        )

let private dropUserStmt: Parser<Statement, unit> =
    (keyword "DROP" >>. keyword "USER"
     >>. (opt (attempt (keyword "IF" >>. keyword "EXISTS")) |>> Option.isSome)
     .>>. sepBy1 userRef (sym ","))
    |>> fun (ifExists, users) -> DropUser(users, ifExists)

let private renameUserStmt: Parser<Statement, unit> =
    keyword "RENAME" >>. keyword "USER"
    >>. sepBy1 (userRef .>> keyword "TO" .>>. userRef) (sym ",")
    |>> RenameUser

let private alterUserStmt: Parser<Statement, unit> =
    (keyword "ALTER" >>. keyword "USER"
     >>. (opt (attempt (keyword "IF" >>. keyword "EXISTS")) |>> Option.isSome)
     .>>. userRef
     .>>. opt (identified .>>. opt (keyword "REPLACE" >>. passwordLiteral))
     .>>. accountOptions)
    >>= fun (((ifExists, (name, host)), passwordAndCurrent), options) ->
        let password =
            passwordAndCurrent
            |> Option.map (fun (change, currentPassword) -> { change with CurrentPassword = currentPassword })

        if password.IsSome || hasAccountOptions options then
            preturn (AlterUser(name, host, password, ifExists, options))
        else
            fail "ALTER USER requires an account option"

let private createRoleStmt: Parser<Statement, unit> =
    (keyword "CREATE" >>. keyword "ROLE"
     >>. (opt (attempt (keyword "IF" >>. keyword "NOT" >>. keyword "EXISTS")) |>> Option.isSome)
     .>>. sepBy1 userRef (sym ","))
    |>> fun (ifNotExists, users) -> CreateRole(users, ifNotExists)

let private dropRoleStmt: Parser<Statement, unit> =
    (keyword "DROP" >>. keyword "ROLE"
     >>. (opt (attempt (keyword "IF" >>. keyword "EXISTS")) |>> Option.isSome)
     .>>. sepBy1 userRef (sym ","))
    |>> fun (ifExists, users) -> DropRole(users, ifExists)

// ---------------------------------------------------------------------------
// CREATE TRIGGER / DROP TRIGGER.
// ---------------------------------------------------------------------------

let private storedDefiner =
    let currentUser =
        keyword "CURRENT_USER"
        .>> opt (between (sym "(") (sym ")") (preturn ()))
        >>% CurrentDefiner

    keyword "DEFINER"
    >>. sym "="
    >>. (attempt currentUser <|> (userRef |>> ExplicitDefiner))

/// A trailing semicolon terminates CREATE TRIGGER rather than its stored body.
let private createTriggerStmt: Parser<Statement, unit> =
    let timing = (keyword "BEFORE" >>% Before) <|> (keyword "AFTER" >>% After)
    let event =
        (keyword "INSERT" >>% TriggerInsert)
        <|> (keyword "UPDATE" >>% TriggerUpdate)
        <|> (keyword "DELETE" >>% TriggerDelete)

    let order =
        opt (
            attempt (keyword "FOLLOWS" >>. identifier |>> Follows)
            <|> (keyword "PRECEDES" >>. identifier |>> Precedes)
        )

    (keyword "CREATE" >>. opt storedDefiner .>> keyword "TRIGGER"
     .>>. (opt (attempt (keyword "IF" >>. keyword "NOT" >>. keyword "EXISTS")) |>> Option.isSome)
     .>>. identifier
     .>>. timing
     .>>. event
     .>> keyword "ON"
     .>>. qualifiedTableName
     .>> keyword "FOR"
     .>> keyword "EACH"
     .>> keyword "ROW"
     .>>. order
     .>>. manyChars anyChar)
    |>> fun (((((((definer, ifNotExists), name), timing), event), table), order), body) ->
        CreateTrigger
            { Name = name
              Definer = definer
              IfNotExists = ifNotExists
              Timing = timing
              Event = event
              Table = table
              Order = order
              Body = body.Trim().TrimEnd(';').Trim() }

let private dropTriggerStmt: Parser<Statement, unit> =
    (keyword "DROP" >>. keyword "TRIGGER"
     >>. (opt (attempt (keyword "IF" >>. keyword "EXISTS")) |>> Option.isSome)
     .>>. identifier)
    |>> fun (ifExists, name) -> DropTrigger(name, ifExists)

let private setTriggerNewStmt: Parser<Statement, unit> =
    (keyword "SET" >>. keyword "NEW" >>. sym "." >>. identifier .>> sym "=" .>>. expr)
    |>> SetTriggerNew

// ---------------------------------------------------------------------------
// CREATE VIEW / ALTER VIEW / DROP VIEW.
// ---------------------------------------------------------------------------

let private viewSecurity =
    keyword "SQL"
    >>. keyword "SECURITY"
    >>. ((keyword "INVOKER" >>% ViewInvoker) <|> (keyword "DEFINER" >>% ViewDefiner))

let private viewAlgorithm =
    keyword "ALGORITHM"
    >>. sym "="
    >>. choice
            [ keyword "UNDEFINED" >>% ViewAlgorithmUndefined
              keyword "MERGE" >>% ViewAlgorithmMerge
              keyword "TEMPTABLE" >>% ViewAlgorithmTemptable ]

let private createViewStmt: Parser<Statement, unit> =
    (((keyword "CREATE"
       >>. (opt (attempt (keyword "OR" >>. keyword "REPLACE")) |>> (Option.isSome >> CreateViewDdl)))
      <|> (keyword "ALTER" >>% AlterViewDdl))
     .>>. opt (attempt viewAlgorithm)
     .>>. opt (attempt storedDefiner)
     .>>. opt (attempt viewSecurity)
     .>> keyword "VIEW"
     .>>. qualifiedTableName
     .>>. opt (between (sym "(") (sym ")") (sepBy1 identifier (sym ",")))
     .>> keyword "AS"
     .>>. manyChars anyChar)
    |>> fun ((((((action, algorithm), definer), security), name), columns), definition) ->
        CreateView
            { Action = action
              Algorithm = algorithm
              Definer = definer
              Security = security
              Name = name
              Columns = columns |> Option.defaultValue []
              Definition = definition.Trim().TrimEnd(';').Trim() }

let private dropViewStmt: Parser<Statement, unit> =
    (keyword "DROP" >>. keyword "VIEW"
     >>. (opt (attempt (keyword "IF" >>. keyword "EXISTS")) |>> Option.isSome)
     .>>. sepBy1 qualifiedTableName (sym ","))
    |>> fun (ifExists, names) -> DropView(names, ifExists)

// ---------------------------------------------------------------------------
// GRANT / REVOKE
// ---------------------------------------------------------------------------

/// One privilege name, normalized to the canonical uppercase spelling
/// `Auth.staticPrivileges` uses. Each name compiles to "match its words in
/// order"; list order matters — multi-word forms come before their prefix
/// word (`CREATE TEMPORARY TABLES` before `CREATE`) so nothing half-matches.
let private privilegeName: Parser<string, unit> =
    let ofName (name: string) : Parser<string, unit> =
        attempt (name.Split ' ' |> Array.map keyword |> Array.reduce (>>.) >>% name)

    let names =
        [ "GRANT OPTION"
          "CREATE TEMPORARY TABLES"
          "CREATE VIEW"
          "CREATE ROUTINE"
          "CREATE USER"
          "CREATE ROLE"
          "CREATE TABLESPACE"
          "CREATE"
          "ALTER ROUTINE"
          "ALTER"
          "SHOW DATABASES"
          "SHOW VIEW"
          "DROP ROLE"
          "DROP"
          "LOCK TABLES"
          "REPLICATION SLAVE"
          "REPLICATION CLIENT"
          "SELECT"
          "INSERT"
          "UPDATE"
          "DELETE"
          "RELOAD"
          "SHUTDOWN"
          "PROCESS"
          "FILE"
          "REFERENCES"
          "INDEX"
          "SUPER"
          "EXECUTE"
          "EVENT"
          "TRIGGER"
          "USAGE" ]

    choice ((attempt (keyword "ALL" >>. optional (keyword "PRIVILEGES") >>% "ALL")) :: (names |> List.map ofName))
    <|> (identifier |>> _.ToUpperInvariant())

let private columnPrivilegeNames = Set.ofList [ "SELECT"; "INSERT"; "UPDATE"; "REFERENCES" ]

let private privilegeSpec =
    privilegeName
    .>>. opt (between (sym "(") (sym ")") (sepBy1 identOrString (sym ",")))
    >>= fun (name, columns) ->
        match columns with
        | Some _ when not (Set.contains name columnPrivilegeNames) ->
            fail "this privilege does not accept a column list"
        | _ ->
            preturn
                { Name = name
                  Columns = columns |> Option.defaultValue [] }

/// `ON *.* | db.* | db.tbl | tbl` — see `Ast.Grant`'s doc for the encoding.
let private grantLevel: Parser<string option * string option, unit> =
    choice
        [ attempt (sym "*" >>. sym "." >>. sym "*") >>% (None, None)
          attempt (identOrString .>> sym "." .>> sym "*") |>> fun db -> Some db, None
          attempt (identOrString .>> sym "." .>>. identOrString) |>> fun (db, t) -> Some db, Some t
          identOrString |>> fun t -> None, Some t ]

let private grantPrivilegesStmt: Parser<Statement, unit> =
    (keyword "GRANT" >>. sepBy1 privilegeSpec (sym ",")
     .>> keyword "ON"
     .>>. grantLevel
     .>> keyword "TO"
     .>>. sepBy1 userRef (sym ",")
     .>>. (opt (keyword "WITH" >>. keyword "GRANT" >>. keyword "OPTION") |>> Option.isSome))
    |>> fun (((privs, level), users), wgo) -> Grant(privs, level, users, wgo)

let private grantProxyStmt: Parser<Statement, unit> =
    (keyword "GRANT" >>. keyword "PROXY" >>. keyword "ON" >>. userRef
     .>> keyword "TO"
     .>>. sepBy1 userRef (sym ",")
     .>>. (opt (keyword "WITH" >>. keyword "GRANT" >>. keyword "OPTION") |>> Option.isSome))
    |>> fun ((proxied, users), withGrantOption) -> GrantProxy(proxied, users, withGrantOption)

let private grantRolesStmt: Parser<Statement, unit> =
    (keyword "GRANT" >>. sepBy1 userRef (sym ",")
     .>> keyword "TO"
     .>>. sepBy1 userRef (sym ",")
     .>>. (opt (keyword "WITH" >>. keyword "ADMIN" >>. keyword "OPTION") |>> Option.isSome))
    |>> fun ((roles, users), withAdminOption) -> GrantRoles(roles, users, withAdminOption)

let private grantStmt = attempt grantProxyStmt <|> attempt grantPrivilegesStmt <|> grantRolesStmt

let private revokePrivilegesStmt: Parser<Statement, unit> =
    (keyword "REVOKE" >>. sepBy1 privilegeSpec (sym ",")
     .>> keyword "ON"
     .>>. grantLevel
     .>> keyword "FROM"
     .>>. sepBy1 userRef (sym ","))
    |>> fun ((privs, level), users) -> Revoke(privs, level, users)

let private revokeProxyStmt: Parser<Statement, unit> =
    (keyword "REVOKE" >>. keyword "PROXY" >>. keyword "ON" >>. userRef
     .>> keyword "FROM"
     .>>. sepBy1 userRef (sym ","))
    |>> fun (proxied, users) -> RevokeProxy(proxied, users)

let private revokeRolesStmt: Parser<Statement, unit> =
    (keyword "REVOKE" >>. sepBy1 userRef (sym ",")
     .>> keyword "FROM"
     .>>. sepBy1 userRef (sym ","))
    |>> fun (roles, users) -> RevokeRoles(roles, users)

let private revokeStmt = attempt revokeProxyStmt <|> attempt revokePrivilegesStmt <|> revokeRolesStmt

let private roleSelection allowDefault =
    let defaultRole =
        if allowDefault then [ keyword "DEFAULT" >>% DefaultRoles ] else []

    [ keyword "NONE" >>% NoRoles ]
    @ defaultRole
    @ [ attempt (keyword "ALL" >>. keyword "EXCEPT" >>. sepBy1 userRef (sym ",") |>> AllRolesExcept)
        keyword "ALL" >>% AllRoles
        sepBy1 userRef (sym ",") |>> NamedRoles ]
    |> choice

let private setDefaultRoleStmt: Parser<Statement, unit> =
    (keyword "SET" >>. keyword "DEFAULT" >>. keyword "ROLE"
     >>. roleSelection false
     .>> keyword "TO"
     .>>. sepBy1 userRef (sym ","))
    |>> SetDefaultRole

let private setRoleStmt: Parser<Statement, unit> =
    keyword "SET" >>. keyword "ROLE" >>. roleSelection true |>> SetRole

/// `CREATE TABLE` vs. `CREATE INDEX` and `DROP TABLE` vs. `DROP INDEX` share
/// a leading keyword before diverging, so those four need `attempt` to
/// backtrack cleanly between alternatives; every other statement starts on
/// a keyword none of the others do, so `choice` picks the right one off
/// just that first token without needing to backtrack at all.
statementRef.Value <-
    choice
        [ attempt createServerStmt
          attempt alterServerStmt
          attempt dropServerStmt
          attempt createUserStmt
          attempt createRoleStmt
          attempt setDefaultRoleStmt
          attempt setRoleStmt
          attempt renameUserStmt
          attempt createTriggerStmt
          attempt createViewStmt
          attempt createDatabaseStmt
          attempt createTableAs
          attempt createTableLike
          attempt createTable
          attempt createIndexStmt
          attempt dropUserStmt
          attempt dropRoleStmt
          attempt dropTriggerStmt
          attempt dropViewStmt
          attempt dropDatabaseStmt
          attempt dropTable
          dropIndexStmt
          truncateTable
          checksumTableStmt
          doStmt
          insertStmt
          replaceStmt
          tableQueryStmt
          valuesQueryStmt
          attempt withDmlStmt
          selectOrUnionStmt
          setTriggerNewStmt
          updateStmt
          deleteStmt
          attempt alterUserStmt
          attempt alterRoutineStmt
          attempt alterTableStmt
          alterDatabaseStmt
          renameTableStmt
          grantStmt
          revokeStmt
          explainStmt ]
    <?> "statement"

/// Rewrites syntax whose token meaning is selected by `sql_mode`, without
/// touching quoted text or ordinary comments. ANSI double-quoted identifiers
/// become backticks, while concatenating pipes become one private
/// high-precedence operator token understood by the expression parser.
let private rewriteSqlForOptions (options: ParserOptions) (sql: string) =
    if not options.AnsiQuotes && not options.PipesAsConcat && not options.HighNotPrecedence then
        sql, [||]
    else
        let output = Text.StringBuilder(sql.Length)
        let offsets = ResizeArray<int * int>()
        let mutable index = 0

        let copyQuoted (quote: char) =
            output.Append quote |> ignore
            index <- index + 1
            let mutable closed = false

            while index < sql.Length && not closed do
                let current = sql.[index]

                if allowsBackslashEscape options quote && current = '\\' && index + 1 < sql.Length then
                    output.Append(current).Append(sql.[index + 1]) |> ignore
                    index <- index + 2
                elif current = quote && index + 1 < sql.Length && sql.[index + 1] = quote then
                    output.Append(current).Append(current) |> ignore
                    index <- index + 2
                else
                    output.Append current |> ignore
                    index <- index + 1
                    closed <- current = quote

        let copyAnsiIdentifier () =
            output.Append '`' |> ignore
            index <- index + 1
            let mutable closed = false

            while index < sql.Length && not closed do
                match sql.[index] with
                | '"' when index + 1 < sql.Length && sql.[index + 1] = '"' ->
                    output.Append '"' |> ignore
                    index <- index + 2
                | '"' ->
                    output.Append '`' |> ignore
                    index <- index + 1
                    closed <- true
                | '`' ->
                    output.Append("``") |> ignore
                    index <- index + 1
                | current ->
                    output.Append current |> ignore
                    index <- index + 1

        let copyLineComment () =
            let endOfLine = sql.IndexOf('\n', index)
            let length = if endOfLine < 0 then sql.Length - index else endOfLine - index
            output.Append(sql, index, length) |> ignore
            index <- index + length

        let copyWord () =
            let start = index
            index <- index + 1

            while index < sql.Length && isIdentChar sql.[index] do
                index <- index + 1

            let word = sql.Substring(start, index - start)
            output.Append(if word.Equals("NOT", StringComparison.OrdinalIgnoreCase) then "NOT" else word) |> ignore

        while index < sql.Length do
            let previousOffset = index - output.Length
            match sql.[index] with
            | '\''
            | '`' as quote -> copyQuoted quote
            | '"' when options.AnsiQuotes -> copyAnsiIdentifier ()
            | '"' -> copyQuoted '"'
            | '#' -> copyLineComment ()
            | '-' when index + 1 < sql.Length && sql.[index + 1] = '-' && (index + 2 = sql.Length || Char.IsWhiteSpace sql.[index + 2]) ->
                copyLineComment ()
            | '/' when index + 1 < sql.Length && sql.[index + 1] = '*' ->
                let closeAt = sql.IndexOf("*/", index + 2, StringComparison.Ordinal)
                let length = if closeAt < 0 then sql.Length - index else closeAt + 2 - index
                output.Append(sql, index, length) |> ignore
                index <- index + length
            | '|' when options.PipesAsConcat && index + 1 < sql.Length && sql.[index + 1] = '|' ->
                output.Append concatOperatorToken |> ignore
                index <- index + 2
            | current when options.HighNotPrecedence && isIdentStart current -> copyWord ()
            | current ->
                output.Append current |> ignore
                index <- index + 1

            let offset = index - output.Length
            if offset <> previousOffset then offsets.Add(output.Length, offset)

        output.ToString(), offsets.ToArray()

let private runWithDepthLimit (parser: Parser<'value, unit>) (sql: string) : Result<'value, string> =
    try
        if exceedsParenthesisDepthLimit sql then
            Result.Error "expression nested too deeply"
        elif exceedsAmbiguousSelectParenthesisDepth sql then
            Result.Error "SELECT nested too deeply"
        elif exceedsHighNotDepth sql then
            Result.Error "expression nested too deeply"
        else
            match run parser sql with
            | Success(value, _, _) -> Result.Ok value
            | Failure(message, _, _) -> Result.Error message
    with
    | SemanticParseError message -> Result.Error message
    | ex -> Result.Error ex.Message

let private withParserState queryBlocks context (options: ParserOptions) (sql: string) parse =
    let source = expandVersionComments options sql
    let rewritten, offsets = rewriteSqlForOptions options source
    let state =
        { Options = options
          Context = context
          SourceText = source
          SourceOffsets = offsets
          QueryBlocks = queryBlocks
          ExpressionDepth = 0
          PlaceholderCount = 0 }

    DynamicScope.withThreadValue currentState (Some state) (fun () ->
        parse rewritten)

let private withStatementParserState options sql parse =
    withParserState None StatementSyntax options sql parse

let private parseStatement context options sql =
    let full = ws >>. statement .>> opt (sym ";") .>> eof
    withParserState None context options sql (runWithDepthLimit full)

let parseWithOptions options sql = parseStatement StatementSyntax options sql

/// Optional source capture retains hint-owning SELECTs and CTE reparse text without changing the persisted AST.
let internal parseQueryBlocksWithOptions options sql =
    let capture = { Selects = Dictionary<int, SelectStmt>(); CteBodies = ResizeArray() }
    let full = ws >>. statement .>> opt (sym ";") .>> eof
    withParserState (Some capture) StatementSyntax options sql (runWithDepthLimit full)
    |> Result.map (fun statement -> statement, (capture.Selects |> Seq.map (fun pair -> pair.Key, pair.Value) |> Seq.sortBy fst |> List.ofSeq), List.ofSeq capture.CteBodies)

let parseStoredStatementWithOptions options sql = parseStatement StoredProgramSyntax options sql

let parseWithAnsiQuotes (enabled: bool) (sql: string) : Result<Statement, string> =
    parseWithOptions { defaultOptions with AnsiQuotes = enabled } sql

let parse (sql: string) : Result<Statement, string> =
    parseWithOptions defaultOptions sql

type ParsedViewDefinition =
    { Statement: Statement
      Sql: string
      CheckOption: string }

let private parseViewDefinitionSource parseDefinition (sql: string) : Result<ParsedViewDefinition, string> =
    let parsed = parseDefinition sql

    let trailingCheckOption =
        Text.RegularExpressions.Regex.Match(
            sql,
            @"\bWITH\s+(?:(CASCADED|LOCAL)\s+)?CHECK\s+OPTION\s*$",
            Text.RegularExpressions.RegexOptions.IgnoreCase
        )

    let checkOptionMatch =
        match parsed with
        | Result.Ok _ -> None
        | Result.Error _ when trailingCheckOption.Success -> Some trailingCheckOption
        | Result.Error _ -> None

    let checkOption =
        match checkOptionMatch with
        | None -> "NONE"
        | Some value when value.Groups.[1].Value = "" -> "CASCADED"
        | Some value -> value.Groups.[1].Value.ToUpperInvariant()

    let definition =
        match checkOptionMatch with
        | Some value -> sql.Substring(0, value.Index).TrimEnd()
        | None -> sql

    let parsedDefinition =
        match checkOptionMatch with
        | Some _ -> parseDefinition definition
        | None -> parsed

    parsedDefinition
    |> Result.map (fun statement ->
        { Statement = statement
          Sql = definition
          CheckOption = checkOption })

let parseViewDefinitionWithOptions options sql =
    parseViewDefinitionSource (parseWithOptions options) sql

let parseViewDefinition sql = parseViewDefinitionWithOptions defaultOptions sql

let internal parseSavedViewDefinitionWithOptions options sql =
    parseViewDefinitionSource (parseStatement SavedViewSyntax options) sql

let internal parseSavedViewDefinition sql = parseSavedViewDefinitionWithOptions defaultOptions sql

let private maxLoadDataMarkerLength = 1
let private maxLoadDataTerminatorLength = 16

/// Parses LOAD DATA syntax without reading the byte source.
let parseLoadWithOptions (options: ParserOptions) (sql: string) : Result<LoadRequest, string> =
    let parser = ws >>. loadData .>> opt (sym ";") .>> eof

    withStatementParserState options sql (runWithDepthLimit parser)
    |> Result.bind (fun load ->
        let validMarker (value: string) = value.Length <= maxLoadDataMarkerLength
        // Multi-character terminators are useful for imports, but matching
        // an attacker-sized prefix at every upload position is quadratic.
        let validTerminator (value: string) = value.Length <= maxLoadDataTerminatorLength

        if
            validTerminator load.FieldTerminator
            && validTerminator load.LineTerminator
            && (load.EnclosedBy |> Option.forall validMarker)
            && (load.Escape |> Option.forall validMarker)
        then
            Result.Ok load
        else
            Result.Error "LOAD DATA terminators may be at most 16 characters; enclosure and escape markers at most one")

let parseLoad (sql: string) : Result<LoadRequest, string> =
    parseLoadWithOptions defaultOptions sql

/// Rejects server-file requests so callers can safely initiate the LOCAL
/// client-upload handshake.
let parseLocalLoadWithOptions (options: ParserOptions) (sql: string) : Result<LoadRequest, string> =
    parseLoadWithOptions options sql
    |> Result.bind (fun load ->
        if load.Local then Result.Ok load else Result.Error "LOAD DATA source is not LOCAL")

let parseLocalLoad (sql: string) : Result<LoadRequest, string> =
    parseLocalLoadWithOptions defaultOptions sql

let private explicitTableLockMode =
    choice
        [ attempt (keyword "READ" >>. opt (keyword "LOCAL") >>% ReadTableLock)
          keyword "WRITE" >>% WriteTableLock ]

let private explicitTableLock =
    let suffix =
        choice
            [ attempt (keyword "AS" >>. identifier .>>. explicitTableLockMode |>> fun (alias, mode) -> Some alias, mode)
              attempt (identifier .>>. explicitTableLockMode |>> fun (alias, mode) -> Some alias, mode)
              explicitTableLockMode |>> fun mode -> None, mode ]

    qualifiedTableName .>>. suffix
    |>> fun (name, (alias, mode)) ->
        { Name = name
          Alias = alias
          Mode = mode }

let private maxTableLockReferences = 1024

let private boundedLockList (tableLock: Parser<ExplicitTableLock, unit>) =
    let mutable count = 0

    let bounded =
        tableLock
        >>= fun parsed ->
            count <- count + 1

            // These commands retain one parsed record per name even though
            // their handlers need no multi-million-entry lock request.
            if count > maxTableLockReferences then
                fail "table lock list contains too many references"
            else
                preturn parsed

    sepBy1 bounded (sym ",")

let parseTableLocksWithOptions (options: ParserOptions) (sql: string) : Result<ExplicitTableLock list, string> =
    let parser = ws >>. keyword "LOCK" >>. keyword "TABLES" >>. boundedLockList explicitTableLock .>> opt (sym ";") .>> eof
    withStatementParserState options sql (runWithDepthLimit parser)

let parseTableLocks (sql: string) : Result<ExplicitTableLock list, string> =
    parseTableLocksWithOptions defaultOptions sql

let parseFlushTableLocksWithOptions (options: ParserOptions) (sql: string) : Result<ExplicitTableLock list, string> =
    let modifier =
        choice
            [ attempt (keyword "WITH" >>. keyword "READ" >>. keyword "LOCK")
              keyword "FOR" >>. keyword "EXPORT" ]

    let table =
        qualifiedTableName
        |>> fun name ->
            { Name = name
              Alias = None
              Mode = ReadTableLock }

    let parser =
        ws
        >>. keyword "FLUSH"
        >>. opt (choice [ attempt (keyword "NO_WRITE_TO_BINLOG"); keyword "LOCAL" ])
        >>. keyword "TABLES"
        >>. boundedLockList table
        .>> modifier
        .>> opt (sym ";")
        .>> eof

    withStatementParserState options sql (runWithDepthLimit parser)

let parseFlushTableLocks (sql: string) : Result<ExplicitTableLock list, string> =
    parseFlushTableLocksWithOptions defaultOptions sql

let parsePartitionMaintenanceWithOptions
    (options: ParserOptions)
    (sql: string)
    : Result<string * string * string list option, string> =
    let operation =
        choice
            [ keyword "ANALYZE" >>% "analyze"
              keyword "CHECK" >>% "check"
              keyword "OPTIMIZE" >>% "optimize"
              keyword "REPAIR" >>% "repair" ]

    let partitions =
        (attempt (keyword "ALL") >>% None)
        <|> (sepBy1 identifier (sym ",") |>> Some)

    let parser =
        pipe3
            (ws >>. keyword "ALTER" >>. keyword "TABLE" >>. qualifiedTableName)
            operation
            (keyword "PARTITION" >>. partitions)
            (fun table action selected -> table, action, selected)
        .>> opt (sym ";")
        .>> eof

    withStatementParserState options sql (runWithDepthLimit parser)

let parsePartitionMaintenance (sql: string) : Result<string * string * string list option, string> =
    parsePartitionMaintenanceWithOptions defaultOptions sql

let private handlerPosition =
    choice
        [ keyword "FIRST" >>% HandlerFirst
          keyword "NEXT" >>% HandlerNext
          keyword "PREV" >>% HandlerPrevious
          keyword "LAST" >>% HandlerLast ]

let private handlerComparison =
    choice
        [ attempt (sym "<=" >>% HandlerLessOrEqual)
          attempt (sym ">=" >>% HandlerGreaterOrEqual)
          sym "=" >>% HandlerEqual
          sym "<" >>% HandlerLess
          sym ">" >>% HandlerGreater ]

let private handlerReadMode =
    let indexed =
        identifier
        >>= fun index ->
            (handlerPosition |>> fun position -> HandlerIndexPosition(index, position))
            <|> (handlerComparison .>>. between (sym "(") (sym ")") (sepBy1 expr (sym ","))
                 |>> fun (comparison, values) -> HandlerIndexComparison(index, comparison, values))

    (choice [ keyword "FIRST" >>% HandlerFirst; keyword "NEXT" >>% HandlerNext ] |>> HandlerNatural)
    <|> indexed

let private handlerCommand =
    keyword "HANDLER"
    >>. choice
        [ attempt
              (qualifiedTableName
               .>> keyword "OPEN"
               .>>. opt (opt (keyword "AS") >>. identifier)
               |>> HandlerOpen)
          attempt
              (identifier
               .>> keyword "READ"
               .>>. handlerReadMode
               .>>. opt (keyword "WHERE" >>. expr)
               .>>. opt limitClause
               |>> fun (((name, mode), where), limitOffset) ->
                   let limit, offset = limitOffset |> Option.defaultValue (None, None)
                   HandlerRead(name, mode, where, limit, offset))
          identifier .>> keyword "CLOSE" |>> HandlerClose ]

let parseHandlerWithOptions (options: ParserOptions) (sql: string) : Result<HandlerCommand, string> =
    let parser = ws >>. handlerCommand .>> opt (sym ";") .>> eof

    withStatementParserState options sql (runWithDepthLimit parser)
    |> Result.bind (fun command ->
        let expressions =
            match command with
            | HandlerRead(_, HandlerIndexComparison(_, _, values), where, limit, offset) ->
                values @ Option.toList where @ Option.toList limit @ Option.toList offset
            | HandlerRead(_, _, where, limit, offset) ->
                Option.toList where @ Option.toList limit @ Option.toList offset
            | _ -> []

        if expressions |> List.exists (Fsdb.Sql.Expression.collectSubqueries >> List.isEmpty >> not) then
            Result.Error "subqueries are not valid in HANDLER"
        else
            Result.Ok command)

let parseHandler (sql: string) : Result<HandlerCommand, string> =
    parseHandlerWithOptions defaultOptions sql

/// Splits a COM_QUERY batch at statement delimiters outside literals,
/// comments, and supported compound object bodies. The parser still validates each
/// returned statement separately.
let private splitStatementRanges (options: ParserOptions) (sql: string) =
    let statements = ResizeArray<int * int>()
    let mutable start = 0
    let mutable i = 0
    let mutable quote: char option = None
    let mutable blockComment = false
    let mutable lineComment = false
    let mutable compoundDepth = 0
    let mutable compoundStatementStart = false
    let mutable compoundLabelCandidate = false
    let mutable firstHeaderWord = ""
    let mutable previousHeaderWords = "", ""
    let mutable hasProcedure = false
    let mutable hasFunction = false
    let mutable hasTrigger = false
    let mutable hasReturns = false
    let mutable hasForEachRow = false
    let mutable compoundHeader = None

    let isWordStart c = Char.IsLetter c || c = '_'
    let isWordPart c = Char.IsLetterOrDigit c || c = '_'

    let startsCompound () =
        match compoundHeader with
        | Some result -> result
        | None ->
            let result =
                firstHeaderWord = "CREATE"
                && (hasProcedure || (hasFunction && hasReturns) || (hasTrigger && hasForEachRow))

            compoundHeader <- Some result
            result

    let addStatement stop =
        if stop > start then
            let statement = sql.[start .. stop - 1].Trim()

            if not (isBlank statement) then
                statements.Add(start, stop)

    while i < sql.Length do
        match quote with
        | Some q when allowsBackslashEscape options q && sql.[i] = '\\' && i + 1 < sql.Length -> i <- i + 2
        | Some q when sql.[i] = q && i + 1 < sql.Length && sql.[i + 1] = q -> i <- i + 2
        | Some q when sql.[i] = q ->
            quote <- None
            i <- i + 1
        | Some _ -> i <- i + 1
        | None when blockComment ->
            if sql.[i] = '*' && i + 1 < sql.Length && sql.[i + 1] = '/' then
                blockComment <- false
                i <- i + 2
            else
                i <- i + 1
        | None when lineComment ->
            if sql.[i] = '\n' || sql.[i] = '\r' then
                lineComment <- false

            i <- i + 1
        | None when sql.[i] = '\'' || sql.[i] = '"' || sql.[i] = '`' ->
            compoundLabelCandidate <- compoundDepth > 0 && compoundStatementStart && sql.[i] = '`'
            compoundStatementStart <- false
            quote <- Some sql.[i]
            i <- i + 1
        | None when sql.[i] = '#' ->
            lineComment <- true
            i <- i + 1
        | None when
            sql.[i] = '-'
            && i + 1 < sql.Length
            && sql.[i + 1] = '-'
            && (i + 2 = sql.Length || Char.IsWhiteSpace sql.[i + 2])
            ->
            lineComment <- true
            i <- i + 2
        | None when sql.[i] = '/' && i + 1 < sql.Length && sql.[i + 1] = '*' ->
            blockComment <- true
            i <- i + 2
        | None when isWordStart sql.[i] ->
            let mutable stop = i + 1

            while stop < sql.Length && isWordPart sql.[stop] do
                stop <- stop + 1

            let word = sql.Substring(i, stop - i).ToUpperInvariant()
            if firstHeaderWord = "" then firstHeaderWord <- word
            let older, previous = previousHeaderWords
            hasProcedure <- hasProcedure || word = "PROCEDURE"
            hasFunction <- hasFunction || word = "FUNCTION"
            hasTrigger <- hasTrigger || word = "TRIGGER"
            hasReturns <- hasReturns || word = "RETURNS"
            hasForEachRow <- hasForEachRow || (older = "FOR" && previous = "EACH" && word = "ROW")
            previousHeaderWords <- previous, word
            compoundLabelCandidate <- false

            if word.Equals("BEGIN", StringComparison.OrdinalIgnoreCase) then
                if compoundDepth > 0 || startsCompound () then
                    compoundDepth <- compoundDepth + 1
                    compoundStatementStart <- true
            elif compoundDepth > 0 && compoundStatementStart
                 && (word.Equals("IF", StringComparison.OrdinalIgnoreCase)
                     || word.Equals("WHILE", StringComparison.OrdinalIgnoreCase)
                     || word.Equals("LOOP", StringComparison.OrdinalIgnoreCase)
                     || word.Equals("REPEAT", StringComparison.OrdinalIgnoreCase)) then
                compoundDepth <- compoundDepth + 1
                compoundStatementStart <-
                    word.Equals("LOOP", StringComparison.OrdinalIgnoreCase)
                    || word.Equals("REPEAT", StringComparison.OrdinalIgnoreCase)
            elif compoundDepth > 0 && word.Equals("CASE", StringComparison.OrdinalIgnoreCase) then
                compoundDepth <- compoundDepth + 1
                compoundStatementStart <- false
            elif compoundDepth > 0 && word.Equals("END", StringComparison.OrdinalIgnoreCase) then
                compoundDepth <- compoundDepth - 1
                compoundStatementStart <- false
            elif compoundDepth > 0
                 && (word.Equals("THEN", StringComparison.OrdinalIgnoreCase)
                     || word.Equals("ELSE", StringComparison.OrdinalIgnoreCase)
                     || (not compoundStatementStart && word.Equals("DO", StringComparison.OrdinalIgnoreCase))) then
                compoundStatementStart <- true
            elif compoundDepth > 0 then
                compoundLabelCandidate <- compoundStatementStart
                compoundStatementStart <- false

            i <- stop
        | None when sql.[i] = ';' && compoundDepth = 0 ->
            addStatement i
            start <- i + 1
            firstHeaderWord <- ""
            previousHeaderWords <- "", ""
            hasProcedure <- false
            hasFunction <- false
            hasTrigger <- false
            hasReturns <- false
            hasForEachRow <- false
            compoundHeader <- None
            compoundLabelCandidate <- false
            i <- i + 1
        | None when sql.[i] = ';' ->
            compoundLabelCandidate <- false
            compoundStatementStart <- true
            i <- i + 1
        | None when sql.[i] = ':' && compoundLabelCandidate ->
            compoundStatementStart <- true
            compoundLabelCandidate <- false
            i <- i + 1
        | None ->
            if not (Char.IsWhiteSpace sql.[i]) then compoundLabelCandidate <- false
            i <- i + 1

    match quote, blockComment with
    | Some _, _ -> Result.Error "unterminated quoted string"
    | None, true -> Result.Error "unterminated comment"
    | None, false ->
        addStatement sql.Length
        Result.Ok(List.ofSeq statements)

let splitStatements (sql: string) : Result<string list, string> =
    let normalized = stripVersionComments sql
    splitStatementRanges defaultOptions normalized
    |> Result.map (List.map (fun (first, last) -> normalized.Substring(first, last - first).Trim()))

/// Scan executable comments for delimiters while retaining original text for diagnostics.
let internal splitStatementsPreservingSourceWithOptions (options: ParserOptions) (sql: string) =
    let positions = ResizeArray<int * int>()
    positions.Add(0, 0)
    let normalized = scanComments true true (Some positions) options sql |> fst |> Option.get
    let offsets = positions.ToArray()
    let originalPosition position =
        let index = precedingBoundaryIndex offsets position
        let boundary, delta = offsets.[index]
        if position <> boundary && index + 1 < offsets.Length && snd offsets.[index + 1] <> delta then None
        else Some(position + delta)
    splitStatementRanges options normalized
    |> Result.map (List.map (fun (first, last) ->
        match originalPosition first, originalPosition last with
        | Some start, Some finish -> sql.Substring(start, finish - start).Trim()
        // Delimiters inside an executable comment require its expanded statement text.
        | _ -> normalized.Substring(first, last - first).Trim()))

let internal splitStatementsPreservingSource sql =
    splitStatementsPreservingSourceWithOptions defaultOptions sql

/// Parses one standalone expression for persisted schema objects such as
/// CHECK constraints. It shares the statement parser's placeholder/depth
/// guards so damaged catalog text fails as a normal schema error rather
/// than escaping through the query worker.
let parseExpressionWithOptions (options: ParserOptions) (sql: string) : Result<Expr, string> =
    withStatementParserState options sql (runWithDepthLimit (ws >>. expr .>> eof))

let parseExpression (sql: string) : Result<Expr, string> =
    parseExpressionWithOptions defaultOptions sql

let parseColumnTypeWithOptions (options: ParserOptions) (sql: string) : Result<ColumnType, string> =
    withStatementParserState options sql (runWithDepthLimit (ws >>. columnType .>> eof))

let parseColumnType (sql: string) : Result<ColumnType, string> =
    parseColumnTypeWithOptions defaultOptions sql

let parseRoutineParameterTypeWithOptions
    (options: ParserOptions)
    (sql: string)
    : Result<ColumnType * string option * string option, string> =
    let parameterType =
        columnTypeWithDisplay
        .>>. many characterTypeMod
        >>= fun ((columnType, _), mods) ->
            let charsets = mods |> List.choose (function MCharset value -> Some value | _ -> None)
            let collations = mods |> List.choose (function MCollate value -> Some value | _ -> None)
            let binaryCount = mods |> List.filter ((=) MBinary) |> List.length

            let acceptsCharacterMetadata =
                match columnType with
                | TChar _
                | TVarchar _
                | TTinyText
                | TText
                | TMediumText
                | TLongText
                | TEnum _
                | TSet _ -> true
                | _ -> false

            if not mods.IsEmpty && not acceptsCharacterMetadata then
                fail "Character metadata requires a character parameter type"
            elif charsets.Length > 1 || collations.Length > 1 || binaryCount > 1 then
                fail "Duplicate character metadata in a stored-program parameter"
            elif not collations.IsEmpty && charsets.IsEmpty then
                fail "COLLATE requires CHARACTER SET in a stored-program parameter"
            else
                let charset, collation = characterMetadata mods

                match charset, collation with
                | Some charset, Some collation when not (Collation.belongsToCharset charset collation) ->
                    fail (sprintf "COLLATION '%s' is not valid for CHARACTER SET '%s'" collation charset)
                | Some "binary", _ ->
                    match columnType with
                    | TChar width -> preturn (TBinary width, None, None)
                    | TVarchar width -> preturn (TVarBinary width, None, None)
                    | TTinyText -> preturn (TTinyBlob, None, None)
                    | TText -> preturn (TBlob, None, None)
                    | TMediumText -> preturn (TMediumBlob, None, None)
                    | TLongText -> preturn (TLongBlob, None, None)
                    | _ -> preturn (columnType, charset, collation)
                | _ -> preturn (columnType, charset, collation)

    withStatementParserState options sql (runWithDepthLimit (ws >>. parameterType .>> eof))

/// Parses the user-defined-variable target at the front of a `SET`
/// assignment. The right-hand side remains source text because `SET` has
/// its own literal rules before ordinary expression evaluation.
let parseUserVariableSetAssignment (sql: string) : Result<UserVariableRef * string, string> =
    let assignment =
        userVariableTarget
        .>> (attempt (sym ":=") <|> sym "=")
        .>>. manyChars anyChar

    match run (ws >>. assignment .>> eof) sql with
    | Success(result, _, _) -> Result.Ok result
    | Failure(message, _, _) -> Result.Error message

let splitSetAssignmentsWithOptions (options: ParserOptions) (sql: string) : Result<string list, string> =
    splitNonEmptyTopLevelCommaSeparatedWithOptions options sql
    |> Result.bind (function
        | first :: rest ->
            let prefix = System.Text.RegularExpressions.Regex.Match(first, @"^SET\s+", System.Text.RegularExpressions.RegexOptions.IgnoreCase)

            if prefix.Success then
                let assignment = first.Substring(prefix.Length).Trim()
                if assignment = "" then Result.Error "SET requires an assignment" else Result.Ok(assignment :: rest)
            else
                Result.Error "SET requires an assignment"
        | [] -> Result.Error "SET requires an assignment")

/// Parses assignment expressions together so parameter positions span the whole SET.
let parseSetExpressionsWithOptions options (expressions: string list) =
    match parseWithOptions options ("DO " + String.concat "\n," expressions) with
    | Result.Ok(Do parsed) when expressions.Length = parsed.Length -> Result.Ok parsed
    | Result.Error message -> Result.Error message
    | _ -> Result.Error "Invalid SET expressions"

let tryParseUserVariableSetWithOptions options sql =
    splitSetAssignmentsWithOptions options sql
    |> Result.toOption
    |> Option.bind (fun fragments ->
        fragments
        |> List.fold (fun state fragment ->
            state |> Option.bind (fun parsed ->
                parseUserVariableSetAssignment fragment
                |> Result.toOption
                |> Option.map (fun assignment -> assignment :: parsed))) (Some [])
        |> Option.map List.rev)
    |> Option.bind (fun assignments ->
        let targets, expressions = List.unzip assignments
        parseSetExpressionsWithOptions options expressions
        |> Result.toOption
        |> Option.map (List.zip targets))

let parseUserVariableTarget (sql: string) : Result<UserVariableRef, string> =
    match run (ws >>. userVariableTarget .>> eof) sql with
    | Success(result, _, _) -> Result.Ok result
    | Failure(message, _, _) -> Result.Error message
