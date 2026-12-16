module Fsdb.QueryPlanner

type AccessPath =
    | TableScan
    | IndexLookup
    | IndexRange

type JoinPath =
    | IndexProbe
    | HashJoin

type private AccessEstimate =
    { Path: AccessPath
      RowsRead: int
      RowLookups: int }

let private work estimate =
    int64 estimate.RowsRead + int64 estimate.RowLookups

let private rangePreference estimate =
    match estimate.Path, estimate.RowsRead with
    | IndexRange, 0 -> 0
    | TableScan, _ -> 1
    | IndexRange, _ -> 2
    | IndexLookup, _ -> 3

let private equalityPreference estimate =
    match estimate.Path, estimate.RowsRead with
    | IndexLookup, 0 -> 0
    | TableScan, _ -> 1
    | IndexLookup, _ -> 2
    | IndexRange, _ -> 3

let private equalityScanFloor = 64
let internal preferScanForSmallSecondaryRead tableRows = tableRows < equalityScanFloor
let private hashJoinFloor = 64
let private intersectionProbeFloor = 256
let private intersectionReduction = 8L
let private sortReduction = 8L

let private choose preference estimates =
    estimates
    |> List.minBy (fun estimate -> work estimate, preference estimate)
    |> _.Path

let chooseRange tableRows candidateRows =
    [ { Path = TableScan
        RowsRead = max 0 tableRows
        RowLookups = 0 }
      { Path = IndexRange
        RowsRead = max 0 candidateRows
        RowLookups = max 0 candidateRows } ]
    |> choose rangePreference

/// A non-covering secondary range pays for each seek, then each row fetch.
/// MySQL 8.4 optimizer traces on small correlated scans give these costs
/// in hundredths. The choice determines which rows evaluate the predicate.
let internal chooseCorrelatedInterval tableRows seeks candidateRows =
    let scan = 235L + 10L * int64 tableRows
    let range = 1L + 25L * int64 seeks + 35L * int64 candidateRows
    if range < scan then IndexRange else TableScan

let shouldSortRangeBeforeIndexOrder orderedRows candidateRows =
    int64 (max 0 candidateRows) * sortReduction <= int64 (max 0 orderedRows)

let chooseEquality tableRows candidateRows =
    if tableRows < equalityScanFloor then
        IndexLookup
    else
        [ { Path = TableScan
            RowsRead = max 0 tableRows
            RowLookups = 0 }
          { Path = IndexLookup
            RowsRead = max 0 candidateRows
            RowLookups = max 0 candidateRows } ]
        |> choose equalityPreference

let shouldProbeIndexIntersection candidateRows =
    match candidateRows |> List.filter ((<) 0) with
    | _ :: _ :: _ as counts -> List.min counts >= intersectionProbeFloor
    | _ -> false

let chooseIndexIntersection tableRows candidateRows intersectionRows =
    shouldProbeIndexIntersection candidateRows
    && int64 (max 0 intersectionRows) * intersectionReduction <= int64 (List.min candidateRows)
    && chooseRange tableRows intersectionRows = IndexRange

let estimateUniformEqualityCandidates tableRows distinctKeys probeKeys =
    if tableRows <= 0 || distinctKeys <= 0 || probeKeys <= 0 then
        0
    else
        let selectedKeys = min distinctKeys probeKeys
        let numerator = int64 tableRows * int64 selectedKeys
        int ((numerator + int64 distinctKeys - 1L) / int64 distinctKeys)

let chooseJoinForCandidateRows leftRows rightRows candidateRows =
    let leftRows = max 0 leftRows
    let rightRows = max 0 rightRows

    if rightRows < hashJoinFloor then
        IndexProbe
    else
        let indexWork = int64 leftRows + max 0L candidateRows
        let hashWork = int64 leftRows + int64 rightRows

        if indexWork <= hashWork then IndexProbe else HashJoin

let chooseJoin leftRows rightRows distinctRightKeys =
    let candidatesPerProbe = estimateUniformEqualityCandidates rightRows distinctRightKeys 1
    chooseJoinForCandidateRows leftRows rightRows (int64 (max 0 leftRows) * int64 candidatesPerProbe)

/// MySQL costs the written IN predicate before attaching it to the
/// driving key. Keep fractional estimates through the sort comparison.
type internal NumericJoinInput =
    private
        { Rows: float
          Filtered: float
          RowsPerProbe: float option }

let internal numericJoinInput rowCount candidates rowsPerProbe =
    let rows = float rowCount
    let filtered =
        match candidates with
        | None -> rows
        | Some count ->
            // MySQL caps IN selectivity at half the table, with a one-row floor.
            let estimate = float count * max 1.0 (0.1 * rows)
            min rows (max 1.0 (min (0.5 * rows) estimate))
    { Rows = rows; Filtered = filtered; RowsPerProbe = rowsPerProbe }

let private numericJoinCost ordered first second =
    // The small-table trace charges one page per scan or probe, one
    // evaluation per candidate pair and one sort unit per output row.
    let page = 0.25
    let evaluation = 0.1
    let access, output =
        match second.RowsPerProbe with
        | Some density -> page * first.Filtered, first.Filtered * density
        | None -> page + evaluation * (second.Rows - second.Filtered), first.Filtered * second.Filtered
    let scan = page + evaluation * first.Rows
    let sort = if ordered then output else 0.0
    let cost = scan + access + evaluation * output + sort
    // Break ties in favor of a selective probe, then the smaller driving input.
    cost, second.RowsPerProbe.IsNone, second.RowsPerProbe, first.Filtered, first.Rows

let internal preferRightNumericJoin ordered left right =
    // MySQL explores an unindexed source first, then the smaller scan.
    // A cheaper prefix can prune its rival when the driving index would
    // otherwise be unused or the estimate rounds down to a single row.
    let priority input = input.RowsPerProbe.IsSome, input.Rows
    let dominates first second =
        first.Rows <= second.Rows && first.Filtered <= second.Filtered
        && (first.RowsPerProbe.IsNone || first.Filtered < 2.0)
    let rightFirst = priority right < priority left
    if rightFirst && dominates right left then true
    elif not rightFirst && dominates left right then false
    else numericJoinCost ordered right left < numericJoinCost ordered left right
