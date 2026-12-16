/// MySQL may round a quoted number to a stored index key and still
/// compare the original operand as DOUBLE. Keep both decisions here.
/// The executor controls when each conversion emits its warnings.
module internal Fsdb.NumericBounds

open Fsdb.Ast
open Fsdb.Value

type NumericStringDomain =
    | BigIntField of unsigned: bool
    | DecimalOperand
    | DoubleOperand

type NumericStringBound =
    { Comparison: Value
      KeyWarnings: string list
      DoubleWarnings: string list }

let fieldStringDomain evaluateBound = function
    | TBigInt unsigned -> Some(BigIntField unsigned)
    | TFloat _ | TDouble _ -> Some DoubleOperand
    | TTinyInt _ | TSmallInt _ | TMediumInt _ | TInt _ when evaluateBound -> Some DoubleOperand
    | TDecimal _ when evaluateBound -> Some DecimalOperand
    | _ -> None

let private inBigIntRange unsigned key =
    if unsigned then key >= 0m && key <= decimal System.UInt64.MaxValue
    else key >= decimal System.Int64.MinValue && key <= decimal System.Int64.MaxValue

let private roundedStringKey scale text =
    Value.tryLeadingDecimal text
    |> Option.map (fun value -> System.Decimal.Round(value, min scale 28, System.MidpointRounding.AwayFromZero))

let tryQuotedIndexKey columnType text =
    match columnType with
    | TBigInt unsigned ->
        roundedStringKey 0 text
        |> Option.map (fun key -> if inBigIntRange unsigned key then VDecimal key else VNull)
    | TDecimal(_, scale, _) -> roundedStringKey scale text |> Option.map VDecimal
    | _ -> None

/// MySQL tries to store a BIGINT constant before comparing it as DOUBLE.
/// The integer key is usable only if it round-trips to the same DOUBLE.
/// A truncated input can warn at both steps, in that order across an IN list.
let bigIntStringBound unsigned text =
    let number, truncated = Value.coerceLeadingDouble text
    let warning = if truncated then [ text ] else []
    let key = roundedStringKey 0 text |> Option.filter (inBigIntRange unsigned)
    match key with
    | Some value when Value.toDouble (VDecimal value) = number ->
        { Comparison = VDecimal value; KeyWarnings = warning; DoubleWarnings = [] }
    | _ ->
        { Comparison = VDouble number
          KeyWarnings = if key.IsSome then warning else []
          DoubleWarnings = warning }

let signedBigIntConstant = function
    | VDecimal number when number > decimal System.Int64.MaxValue ->
        VDouble(float (int64 (uint64 number)))
    | value -> value

type QuotedInterval =
    { Operand: Expr
      LowerLiteral: Expr
      LowerText: string
      UpperLiteral: Expr
      UpperText: string
      Negated: bool }
    member range.FoldsToEquality = not range.Negated && range.LowerLiteral = range.UpperLiteral

let (|QuotedInterval|_|) expression =
    let bounds negated operand lower upper =
        match lower, upper with
        | LiteralValue(VString lo), LiteralValue(VString hi) ->
            Some { Operand = operand
                   LowerLiteral = lower
                   LowerText = lo
                   UpperLiteral = upper
                   UpperText = hi
                   Negated = negated }
        | _ -> None

    match expression with
    | Between(operand, lower, upper) -> bounds false operand lower upper
    | Not(Between(operand, lower, upper)) -> bounds true operand lower upper
    | _ -> None

let (|QuotedNumericInterval|_|) domainFor = function
    | QuotedInterval range -> domainFor range.Operand |> Option.map (fun domain -> domain, range)
    | _ -> None

let private intervalBound domain text =
    match domain with
    | BigIntField unsigned ->
        let bound = bigIntStringBound unsigned text
        // With no numeric prefix the field conversion stores zero.
        if bound.Comparison = VDouble 0.0 && bound.KeyWarnings.IsEmpty then
            { Comparison = VDecimal 0m; KeyWarnings = bound.DoubleWarnings; DoubleWarnings = [] }
        else bound
    | DecimalOperand | DoubleOperand ->
        let number, truncated = Value.coerceLeadingDouble text
        { Comparison = VDouble number
          KeyWarnings = []
          DoubleWarnings = if truncated then [ text ] else [] }

let intervalBounds domain range =
    intervalBound domain range.LowerText, intervalBound domain range.UpperText

/// One unconverted string switches both comparisons to DOUBLE.
let intervalContains (left: NumericStringBound) (right: NumericStringBound) =
    match left.Comparison, right.Comparison with
    | VDecimal _, VDecimal _ ->
        fun value -> Value.compare value left.Comparison >= 0 && Value.compare value right.Comparison <= 0
    | a, b ->
        let low = Value.toDouble (signedBigIntConstant a)
        let high = Value.toDouble (signedBigIntConstant b)
        fun value ->
            let number = Value.toDouble value
            low <= number && number <= high

type IntervalCut =
    | BelowKeys
    | StoredCut of key: Value * order: int
    | AboveKeys

// The index orders stored values. An endpoint stays inclusive only when
// its rounded key is on the requested side of the original DOUBLE bound.
let intervalCut columnType text =
    let number, _ = Value.coerceLeadingDouble text
    let scale =
        match columnType with TDecimal(_, scale, _) -> scale | _ -> 0
    match roundedStringKey scale text with
    | None when number < 0.0 -> BelowKeys
    | None when number > 0.0 -> AboveKeys
    | rounded ->
        let key = Option.defaultValue 0m rounded
        match columnType with
        | TBigInt unsigned when not (inBigIntRange unsigned key) ->
            if key < 0m then BelowKeys else AboveKeys
        | TDecimal(_, _, true) when key < 0m -> BelowKeys
        | _ -> StoredCut(VDecimal key, Operators.compare (Value.toDouble (VDecimal key)) number)

/// Empty means the caller must retain the ordinary access path. For
/// example, an upper cut below all keys makes NOT BETWEEN true for
/// every non-NULL key, even when the lower cut lies inside the index.
let intervalSlices negated lower upper =
    match lower, upper with
    | AboveKeys, _ | _, BelowKeys -> []
    | _ when negated ->
        // Each exterior scan inverts the inclusivity of its endpoint.
        [ match lower with
          | StoredCut(key, order) -> yield None, Some(key, order < 0)
          | _ -> ()
          match upper with
          | StoredCut(key, order) -> yield Some(key, order > 0), None
          | _ -> () ]
    | StoredCut(low, lowOrder), StoredCut(high, highOrder) ->
        [ Some(low, lowOrder >= 0), Some(high, highOrder <= 0) ]
    | StoredCut(key, order), AboveKeys -> [ Some(key, order >= 0), None ]
    | BelowKeys, _ -> []
