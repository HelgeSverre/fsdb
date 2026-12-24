/// Statement-scoped conditions exposed through MySQL's diagnostics area.
module Fsdb.Diagnostics

open System.Threading

type Level =
    | Warning
    | Error
    | Note

type Condition =
    { Level: Level
      Code: int
      State: string
      Message: string
      Information: Map<string, string> }

type DivisionByZeroPolicy =
    | Silent = 0
    | Warn = 1
    | Fail = 2

exception EvaluationError of code: int * message: string
exception RaisedCondition of SqlState.Error

type private Collector =
    { Conditions: ResizeArray<Condition>
      Limit: int
      mutable Count: int
      mutable ErrorCount: int }

let private active = AsyncLocal<Collector option>()
let private deferred = AsyncLocal<Collector option>()
let private retainedLimit = AsyncLocal<int option>()
let private rowNumber = AsyncLocal<int ref>()
let private divisionByZeroPolicy = AsyncLocal<DivisionByZeroPolicy>()
let private strictNumericConversion = AsyncLocal<bool>()
let private suppressed = AsyncLocal<bool>()

let private boundedCondition (condition: Condition) =
    if condition.Message.Length > 511 then
        { condition with Message = condition.Message.Substring(0, 511) }
    else condition

let record (condition: Condition) : unit =
    active.Value |> Option.iter (fun collector ->
        collector.Count <- collector.Count + 1
        if condition.Level = Error then collector.ErrorCount <- collector.ErrorCount + 1
        if collector.Conditions.Count < collector.Limit then collector.Conditions.Add(boundedCondition condition))

let withRetainedLimit limit body =
    DynamicScope.withValue retainedLimit (Some(max 0 (min 65535 limit))) body

let private warningCondition code message =
    { Level = Warning
      Code = code
      State = SqlState.forCode code
      Message = message
      Information = Map.empty }

let warning code message = record (warningCondition code message)

let internal warningPosition () =
    match active.Value with
    | Some collector when collector.Count < collector.Limit -> ValueSome collector.Count
    | _ -> ValueNone

/// Merge warnings in row order at positions taken before any insertion.
/// Positions beyond the retained prefix still contribute to the total count.
let internal recordWarningsAt (warnings: (int voption * int * string) list) =
    active.Value
    |> Option.iter (fun collector ->
        collector.Count <- collector.Count + warnings.Length
        let conditions = collector.Conditions
        if conditions.Count < collector.Limit || (warnings |> List.exists (fun (position, _, _) -> position.IsSome)) then
            let original = conditions.ToArray()
            conditions.Clear()
            let mutable next = 0
            let copyThrough position =
                while next < position && conditions.Count < collector.Limit do
                    conditions.Add(original.[next])
                    next <- next + 1

            for position, code, message in warnings do
                let before = min original.Length (position |> ValueOption.defaultValue original.Length)
                copyThrough before
                if conditions.Count < collector.Limit then
                    conditions.Add(boundedCondition (warningCondition code message))

            copyThrough original.Length)

let internal numericConversionCondition code message =
    if strictNumericConversion.Value then raise (RaisedCondition(SqlState.create code message))
    else warning code message

let numericConversion kind text =
    numericConversionCondition 1292 (sprintf "Truncated incorrect %s value: '%s'" kind text)

let withStrictNumericConversion strict body =
    DynamicScope.withValue strictNumericConversion strict body

let error code message =
    record
        { Level = Error
          Code = code
          State = SqlState.forCode code
          Message = message
          Information = Map.empty }

let note code message =
    record
        { Level = Note
          Code = code
          State = SqlState.forCode code
          Message = message
          Information = Map.empty }

let deprecatedUtf8Alias () =
    warning
        3719
        "'utf8' is currently an alias for the character set UTF8MB3, but will be an alias for UTF8MB4 in a future release. Please consider using UTF8MB4 in order to be unambiguous."

let deprecatedUtf8mb3 () =
    warning
        1287
        "'utf8mb3' is deprecated and will be removed in a future release. Please use utf8mb4 instead"

let deprecatedUcs2 () =
    warning
        1287
        "'ucs2' is deprecated and will be removed in a future release. Please use utf8mb4 instead"

let fromErrorWithLevel level (error: SqlState.Error) =
    { Level = level
      Code = error.Code
      State = error.State
      Message = error.Message
      Information = error.Information }

let fromError error = fromErrorWithLevel Error error
let fromWarning error = fromErrorWithLevel Warning error

let invalidConditionNumber =
    { Level = Error
      Code = 1758
      State = SqlState.forCode 1758
      Message = "Invalid condition number"
      Information = Map.empty }

let divisionByZero () : Result<unit, int * string> =
    let code = 1365
    let message = "Division by 0"

    match divisionByZeroPolicy.Value with
    | DivisionByZeroPolicy.Silent -> Ok()
    | DivisionByZeroPolicy.Warn ->
        warning code message
        Ok()
    | DivisionByZeroPolicy.Fail -> Result.Error(code, message)
    | unsupported -> invalidArg (nameof unsupported) "unsupported division-by-zero policy"

let withDivisionByZeroPolicy (policy: DivisionByZeroPolicy) (body: unit -> 'a) : 'a =
    DynamicScope.withValue divisionByZeroPolicy policy body

let currentRowNumber () =
    if isNull (box rowNumber.Value) then 1 else rowNumber.Value.Value

let withRowNumber (row: int) (body: unit -> 'a) : 'a =
    DynamicScope.withValue rowNumber (ref row) body

/// Runs a loop that announces each row it reaches. One scope serves every
/// row, where nesting `withRowNumber` in the loop would open one per row.
let withRowNumbers (body: (int -> unit) -> 'a) : 'a =
    let current = ref 1
    DynamicScope.withValue rowNumber current (fun () -> body (fun row -> current.Value <- row))

type CapturedConditions =
    { BeforeError: Condition list
      AfterError: Condition list
      Count: int
      ErrorCount: int
      Limit: int }

let conditions captured = (captured.BeforeError @ captured.AfterError) |> List.truncate captured.Limit

let complete error captured =
    (captured.BeforeError
    @ (error |> Option.map (fromError >> boundedCondition >> List.singleton) |> Option.defaultValue [])
    @ captured.AfterError)
    |> List.truncate captured.Limit

let captureStatement (body: unit -> 'a) : 'a * CapturedConditions =
    let limit = retainedLimit.Value |> Option.defaultValue 1024
    let collector () =
        { Conditions = ResizeArray()
          Limit = limit
          Count = 0
          ErrorCount = 0 }
    let beforeError = collector ()
    let afterError = collector ()
    let result =
        DynamicScope.withValue deferred (Some afterError) (fun () ->
            DynamicScope.withValue active (Some beforeError) body)
    result,
    { BeforeError = List.ofSeq beforeError.Conditions
      AfterError = List.ofSeq afterError.Conditions
      Count = beforeError.Count + afterError.Count
      ErrorCount = beforeError.ErrorCount + afterError.ErrorCount
      Limit = limit }

let capture (body: unit -> 'a) : 'a * Condition list =
    let result, captured = captureStatement body
    result, conditions captured

/// Captures conversions reached after a failure but before execution unwinds.
let afterError (body: unit -> 'a) : 'a =
    DynamicScope.withValue active deferred.Value body

let suppress (body: unit -> 'a) : 'a =
    DynamicScope.withValue suppressed true (fun () ->
        withStrictNumericConversion false (fun () ->
            DynamicScope.withValue deferred None (fun () -> DynamicScope.withValue active None body)))

/// True only while condition collection and strict numeric conversion are suppressed.
let internal isSuppressed () = suppressed.Value
