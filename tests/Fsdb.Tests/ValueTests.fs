module Fsdb.Tests.ValueTests

open System
open System.Text
open Expecto
open Fsdb.Collation
open Fsdb.Value
open Fsdb.Functions
open Fsdb.Temporal

/// Looks up a builtin by name and applies it — the same path
/// `Executor.evalExpr`'s `FuncCall` case takes, minus the `Result` plumbing
/// around an unknown-function name that isn't this module's concern.
let private call (name: string) (args: Value list) : Value =
    match lookup name builtins with
    | Some fn -> fn args
    | None -> failwithf "no such builtin: %s" name

/// Same as `call`, against the aggregate half of the registry — the
/// `Value list` here plays the already-NULL-filtered, already-nonempty
/// per-group values `Executor.evalAggregate` would hand an `Aggregate`.
let private callAgg (name: string) (args: Value list) : Value =
    match lookupAggregate name builtins with
    | Some fn -> fn args
    | None -> failwithf "no such aggregate: %s" name

let private expectGeographicPair expected first second =
    for a, b in [ first, second; second, first ] do
        let wkt = $"MULTIPOLYGON(({a}),({b}))"
        let shape = call "ST_GeomFromText" [ VString wkt; VInt 4326L; VString "axis-order=long-lat" ]
        Expect.equal (call "ST_IsValid" [ shape ]) (VInt expected) wkt

let tests =
    testList
        "Value"
        [ testCase "decimal to DOUBLE rounds halfway values once"
          <| fun _ ->
              Expect.equal (toDouble (VDecimal 9007199254740993.00M)) 9007199254740992.0 "halfway rounds to even"
              Expect.equal (toDouble (VDecimal 9007199254740994.00M)) 9007199254740994.0 "representable neighbor"
              Expect.equal (toDouble (VDecimal -9007199254740993.00M)) -9007199254740992.0 "negative halfway rounds to even"

          testCase "temporal arithmetic uses complete exact numeric fields"
          <| fun _ ->
              let date = VDate(DateOnly(2020, 1, 1))
              let timestamp = DateTime(2020, 1, 2, 3, 4, 5).AddTicks(1234560L)
              let zeroDate = tryDateComponents 2020 0 1 |> Option.get
              let zeroTimestamp = tryZeroDateTime zeroDate 3 4 5 123456 |> Option.get
              let cases =
                  [ date, 10100050.5M
                    VDateTime timestamp, 10100051015202.561728M
                    VTimestamp timestamp, 10100051015202.561728M
                    VZeroDate zeroDate, 10100000.5M
                    VZeroDateTime zeroTimestamp, 10100000515202.561728M
                    VTime(tryTimeValue (-452961234560L) |> Option.get), -61728.061728M ]
              for value, expected in cases do
                  Expect.equal (divWithIntermediatePrecision 4 value (VInt 2L)) (VDecimal expected) "exact division"
              Expect.equal (add date (VInt 0L)) (VInt 20200101L) "date integer arithmetic"
              Expect.equal (toDouble date) 20200101.0 "date approximate conversion"

          testList
              "toText"
              [ testCase "VNull renders as None (the lenenc-null wire marker)"
                <| fun _ -> Expect.equal (toText VNull) None "null"

                testCase "VInt renders as a plain integer string"
                <| fun _ -> Expect.equal (toText (VInt 42L)) (Some "42") "int"

                testCase "VDouble renders without float noise"
                <| fun _ -> Expect.equal (toText (VDouble 1.5)) (Some "1.5") "double"

                testCase "FLOAT renders from single precision without double noise"
                <| fun _ ->
                    Expect.equal (formatFloat 0.1f) "0.1" "fraction"
                    Expect.equal (formatFloat 1e20f) "1e20" "exponent"

                testCase "VDecimal renders without trailing exponent notation"
                <| fun _ -> Expect.equal (toText (VDecimal 12.50M)) (Some "12.50") "decimal"

                testCase "VString renders unchanged"
                <| fun _ -> Expect.equal (toText (VString "hi")) (Some "hi") "string"

                testCase "VDate renders as yyyy-MM-dd"
                <| fun _ ->
                    Expect.equal (toText (VDate(DateOnly(2024, 3, 5)))) (Some "2024-03-05") "date"

                testCase "VDateTime renders as yyyy-MM-dd HH:mm:ss"
                <| fun _ ->
                    Expect.equal
                        (toText (VDateTime(DateTime(2024, 3, 5, 13, 45, 9))))
                        (Some "2024-03-05 13:45:09")
                        "datetime"

                testCase "VDateTime with a sub-second component renders 6 fractional digits"
                <| fun _ ->
                    // 1_234_560 ticks past the second = 123456 microseconds
                    // (ticks are 100 ns). MySQL's DATETIME(6) keeps these and
                    // renders exactly six digits.
                    Expect.equal
                        (toText (VDateTime(DateTime(2024, 3, 5, 13, 45, 9).AddTicks 1_234_560L)))
                        (Some "2024-03-05 13:45:09.123456")
                        "datetime with microseconds"

                testCase "VDateTime with an exactly-half-second component pads to 6 digits"
                <| fun _ ->
                    Expect.equal
                        (toText (VDateTime(DateTime(2024, 3, 5, 13, 45, 9, 500))))
                        (Some "2024-03-05 13:45:09.500000")
                        "datetime half-second pads trailing zeros like MySQL DATETIME(6)"

                testCase "VDateTime with tiny microseconds pads LEADING zeros to 6 digits"
                <| fun _ ->
                    // 50 ticks = 5 microseconds — must render `.000005`,
                    // never an unpadded `.5` that reads as half a second.
                    Expect.equal
                        (toText (VDateTime(DateTime(2024, 3, 5, 13, 45, 9).AddTicks 50L)))
                        (Some "2024-03-05 13:45:09.000005")
                        "leading zeros are significant in the fraction"

                testCase "VTime renders signed hours beyond one day"
                <| fun _ ->
                    let time = tryParseTimeValue "-838:59:58.123456" |> Option.get
                    Expect.equal (toText (VTime time)) (Some "-838:59:58.123456") "time"
                    Expect.equal (toTextFsp 2 (VTime time)) (Some "-838:59:58.12") "declared precision"
                    Expect.equal (toText (VTime(timeValueOrClamp (12L * TimeSpan.TicksPerHour)))) (Some "12:00:00") "whole seconds"

                testCase "TIME parsing rejects oversized fields without overflowing"
                <| fun _ ->
                    Expect.isNone (tryParseTimeTicks "999999999999999999999999 00:00:00") "too many days"
                    Expect.equal (parseTimeInput (String.replicate 100_000 ".")) NotATime "separator-heavy input"
                    Expect.isNone (tryTimeValue Int64.MinValue) "minimum int64"
                    Expect.equal (timeMagnitude Int64.MinValue) 9_223_372_036_854_775_808UL "safe magnitude"
                    Expect.equal (timeTicks (timeValueOrClamp Int64.MinValue)) -maxTimeTicks "clamped minimum"

                testCase "zero dates preserve zero components"
                <| fun _ ->
                    let date = tryZeroDate 2020 0 1 |> Option.get
                    Expect.equal (toText (VZeroDate date)) (Some "2020-00-01") "partial zero date"

                testCase "invalid component dates retain their written fields and normalize for calendar arithmetic"
                <| fun _ ->
                    let date = tryInvalidDate 2023 2 31 |> Option.get
                    Expect.equal (toText (VZeroDate date)) (Some "2023-02-31") "stored fields"
                    Expect.equal (tryNormalizeInvalidDate date) (Some(DateOnly(2023, 3, 3))) "calendar arithmetic basis"
                    Expect.isNone (tryInvalidDate 2023 2 28) "valid dates use DateOnly"
                    Expect.isNone (tryDateComponents 2023 2 28) "component values exclude DateOnly dates"
                    Expect.isNone (tryInvalidDate 2023 13 1) "month remains bounded"

                testCase "zero datetimes preserve their time component"
                <| fun _ ->
                    let date = tryZeroDate 0 0 0 |> Option.get
                    let dateTime = tryZeroDateTime date 12 34 56 123_000 |> Option.get
                    Expect.equal (toText (VZeroDateTime dateTime)) (Some "0000-00-00 12:34:56.123000") "zero datetime"

                testCase "VJson renders the raw text unchanged"
                <| fun _ -> Expect.equal (toText (VJson "{\"a\":1}")) (Some "{\"a\":1}") "json" ]

          testList
              "toWire/ofWire round-trip"
              [ testCase "every case round-trips, including sub-second precision toText would drop"
                <| fun _ ->
                    let values =
                        [ VNull
                          VInt -42L
                          VUInt UInt64.MaxValue
                          VUInt 0UL
                          VBit(9, 257UL)
                          VDouble 1.5
                          VDecimal 12.50M
                          VString "hi | there\nwith \"quotes\""
                          VEnumOrdinal 3UL
                          VEncodedString("ascii", [| 0x80uy |])
                          VEncodedString("utf8mb3", [| 0xF0uy; 0x9Fuy; 0x98uy; 0x80uy |])
                          VBytes [| 0uy; 255uy; 1uy |]
                          VBinaryLiteral [| 0uy; 255uy; 1uy |]
                          VDate(DateOnly(2024, 3, 5))
                          VDateTime(DateTime(2024, 3, 5, 13, 45, 9, 123))
                          VTimestamp(DateTime(2024, 3, 5, 13, 45, 9, 123, DateTimeKind.Utc))
                          VTime(tryParseTimeValue "-838:59:58.123456" |> Option.get)
                          VZeroDate(tryZeroDate 2020 0 1 |> Option.get)
                          VZeroDateTime(tryZeroDateTime (tryZeroDate 0 0 0 |> Option.get) 0 0 0 0 |> Option.get)
                          VJson "{\"a\":1}"
                          VGeometry(tryGeometryFromText 4326 "POINT(1.5 -2)" |> Option.get) ]

                    for v in values do
                        Expect.equal (ofWire (toWire v)) v (sprintf "round-trip of %A" v)

                testCase "ofWire throws on an unrecognized tag"
                <| fun _ -> Expect.throws (fun () -> ofWire "?garbage" |> ignore) "bad tag" ]

          testList
              "geometry"
              [ testCase "WKT constructors preserve type, coordinates, and SRID through WKB"
                <| fun _ ->
                    let geometry = call "ST_GeomFromText" [ VString "POINT(1.5 -2)"; VInt 4326L ]

                    Expect.equal (call "ST_AsText" [ geometry ]) (VString "POINT(1.5 -2)") "canonical WKT"
                    Expect.equal (call "ST_SRID" [ geometry ]) (VInt 4326L) "SRID"
                    Expect.equal (call "ST_GeometryType" [ geometry ]) (VString "POINT") "type"
                    Expect.equal (call "ST_X" [ geometry ]) (VDouble 1.5) "x"
                    Expect.equal (call "ST_Y" [ geometry ]) (VDouble -2.0) "y"
                    Expect.equal
                        (call "ST_AsWKB" [ geometry ])
                        (VBytes(Convert.FromHexString "0101000000000000000000F83F00000000000000C0"))
                        "WKB excludes the SRID"
                    Expect.equal
                        (call "ST_AsText" [ call "ST_GeomFromWKB" [ call "ST_AsWKB" [ geometry ]; VInt 4326L ] ])
                        (VString "POINT(1.5 -2)")
                        "WKB round-trip"

                testCase "geometry serializers honor geographic output axis order"
                <| fun _ ->
                    let geographic =
                        call "ST_GeomFromText" [ VString "POINT(59.9139 10.7522)"; VInt 4326L ]

                    Expect.equal
                        (call "ST_AsText" [ geographic; VString "axis-order=long-lat" ])
                        (VString "POINT(10.7522 59.9139)")
                        "text longitude-latitude order"
                    Expect.equal
                        (call "ST_AsWKT" [ geographic; VString " axis-order = lat-long " ])
                        (VString "POINT(59.9139 10.7522)")
                        "whitespace around the option"
                    Expect.equal
                        (call "ST_AsText" [ geographic; VString "" ])
                        (VString "POINT(59.9139 10.7522)")
                        "empty options use SRS order"

                    let longitudeLatitudeWkb =
                        call "ST_AsWKB" [ geographic; VString "axis-order=long-lat" ]

                    Expect.equal
                        (call "ST_GeomFromWKB" [ longitudeLatitudeWkb ] |> fun geometry -> call "ST_AsText" [ geometry ])
                        (VString "POINT(10.7522 59.9139)")
                        "binary longitude-latitude order"
                    Expect.equal
                        (call "ST_AsText" [ call "ST_GeomFromText" [ VString "POINT(1 2)" ]; VString "axis-order=lat-long" ])
                        (VString "POINT(1 2)")
                        "Cartesian coordinates are unchanged"
                    Expect.equal (call "ST_AsText" [ geographic; VNull ]) VNull "NULL options"

                    Expect.throwsC
                        (fun () -> call "ST_AsText" [ geographic; VString "axis-order=bogus" ] |> ignore)
                        (function
                        | Fsdb.Functions.SqlError(3559, _) -> ()
                        | error -> failtestf "expected invalid-axis-order error, got %A" error)

                    Expect.throwsC
                        (fun () ->
                            call
                                "ST_GeomFromText"
                                [ VString "POINT(1 2)"
                                  VInt 0L
                                  VString "axis-order=bogus" ]
                            |> ignore)
                        (function
                        | Fsdb.Functions.SqlError(3559, _) -> ()
                        | error -> failtestf "expected planar invalid-axis-order error, got %A" error)

                testCase "typed geometry constructor names share kind validation"
                <| fun _ ->
                    let cases =
                        [ "ST_LineFromText", "LINESTRING(0 0,1 1)"
                          "ST_LineStringFromText", "LINESTRING(0 0,1 1)"
                          "ST_PolyFromText", "POLYGON((0 0,1 0,1 1,0 0))"
                          "ST_PolygonFromText", "POLYGON((0 0,1 0,1 1,0 0))"
                          "ST_MPointFromText", "MULTIPOINT((0 0),(1 1))"
                          "ST_MultiPointFromText", "MULTIPOINT((0 0),(1 1))"
                          "ST_MLineFromText", "MULTILINESTRING((0 0,1 1))"
                          "ST_MultiLineStringFromText", "MULTILINESTRING((0 0,1 1))"
                          "ST_MPolyFromText", "MULTIPOLYGON(((0 0,1 0,1 1,0 0)))"
                          "ST_MultiPolygonFromText", "MULTIPOLYGON(((0 0,1 0,1 1,0 0)))"
                          "ST_GeomCollFromText", "GEOMETRYCOLLECTION(POINT(0 0))"
                          "ST_GeomCollFromTxt", "GEOMETRYCOLLECTION(POINT(0 0))"
                          "ST_GeometryCollectionFromText", "GEOMETRYCOLLECTION(POINT(0 0))" ]

                    for name, text in cases do
                        let textGeometry = call name [ VString text ]
                        Expect.equal (call "ST_AsText" [ textGeometry ]) (VString text) (name + " text")

                        let wkbName =
                            name.Replace("FromText", "FromWKB", StringComparison.OrdinalIgnoreCase)
                                .Replace("FromTxt", "FromWKB", StringComparison.OrdinalIgnoreCase)

                        let wkbGeometry = call wkbName [ call "ST_AsWKB" [ textGeometry ] ]
                        Expect.equal (call "ST_AsText" [ wkbGeometry ]) (VString text) (wkbName + " binary")

                    Expect.throwsC
                        (fun () ->
                            call "ST_MPointFromText" [ VString "LINESTRING(0 0,1 1)" ]
                            |> ignore)
                        (function
                        | Fsdb.Functions.SqlError(3037, _) -> ()
                        | error -> failtestf "expected typed-constructor error, got %A" error)

                testCase "geometry collections retain nested shapes and dimensions"
                <| fun _ ->
                    let geometry = call "ST_GeomFromText" [ VString "GEOMETRYCOLLECTION(POINT(1 2),LINESTRING(0 0,1 1))" ]

                    Expect.equal (call "ST_GeometryType" [ geometry ]) (VString "GEOMCOLLECTION") "collection spelling"
                    Expect.equal (call "ST_Dimension" [ geometry ]) (VInt 1L) "highest member dimension"
                    Expect.equal (call "ST_IsEmpty" [ geometry ]) (VInt 0L) "not empty"

                testCase "geometry property accessors preserve members and SRIDs"
                <| fun _ ->
                    let geometry text = call "ST_GeomFromText" [ VString text ]
                    let asText value = call "ST_AsText" [ value ]
                    let line = geometry "LINESTRING(0 0,1 1,2 3)"
                    let polygon = geometry "POLYGON((0 0,4 0,4 4,0 0),(1 1,2 1,1 2,1 1))"
                    let collection = geometry "GEOMETRYCOLLECTION(POINT(1 2),LINESTRING(0 0,1 1))"

                    Expect.equal (call "ST_IsClosed" [ line ]) (VInt 0L) "open line"
                    Expect.equal
                        (call "ST_IsClosed" [ geometry "MULTILINESTRING((0 0,1 1,0 0),(2 2,3 3,2 2))" ])
                        (VInt 1L)
                        "closed multiline"
                    Expect.equal (call "ST_NumPoints" [ line ]) (VInt 3L) "point count"
                    Expect.equal (call "ST_StartPoint" [ line ] |> asText) (VString "POINT(0 0)") "start point"
                    Expect.equal (call "ST_EndPoint" [ line ] |> asText) (VString "POINT(2 3)") "end point"
                    Expect.equal (call "ST_PointN" [ line; VInt 2L ] |> asText) (VString "POINT(1 1)") "indexed point"
                    Expect.equal (call "ST_NumInteriorRing" [ polygon ]) (VInt 1L) "singular ring-count name"
                    Expect.equal (call "ST_NumInteriorRings" [ polygon ]) (VInt 1L) "plural ring-count name"
                    Expect.equal
                        (call "ST_ExteriorRing" [ polygon ] |> asText)
                        (VString "LINESTRING(0 0,4 0,4 4,0 0)")
                        "exterior ring"
                    Expect.equal
                        (call "ST_InteriorRingN" [ polygon; VInt 1L ] |> asText)
                        (VString "LINESTRING(1 1,2 1,1 2,1 1)")
                        "interior ring"
                    Expect.equal (call "ST_NumGeometries" [ collection ]) (VInt 2L) "collection member count"
                    Expect.equal
                        (call "ST_GeometryN" [ collection; VInt 2L ] |> asText)
                        (VString "LINESTRING(0 0,1 1)")
                        "collection member"

                    let geographic =
                        call
                            "ST_GeomFromText"
                            [ VString "LINESTRING(10 20,11 21)"
                              VInt 4326L
                              VString "axis-order=long-lat" ]

                    Expect.equal
                        (call "ST_PointN" [ geographic; VInt 1L ] |> fun point -> call "ST_Srid" [ point ])
                        (VInt 4326L)
                        "extracted point SRID"

                testCase "geometry property accessors follow MySQL family and index rules"
                <| fun _ ->
                    let geometry text = call "ST_GeomFromText" [ VString text ]
                    let line = geometry "LINESTRING(0 0,1 1,2 2)"
                    let multipoint = geometry "MULTIPOINT((1 2),(3 4))"

                    Expect.equal (call "ST_PointN" [ line; VInt 0L ]) VNull "zero index"
                    Expect.equal (call "ST_PointN" [ line; VInt -1L ]) VNull "negative index"
                    Expect.equal (call "ST_PointN" [ line; VInt 99L ]) VNull "large index"
                    Expect.equal
                        (call "ST_PointN" [ line; VDecimal 1.5M ] |> fun point -> call "ST_AsText" [ point ])
                        (VString "POINT(1 1)")
                        "decimal indexes round"
                    Expect.equal
                        (call "ST_PointN" [ line; VDouble 1.5 ] |> fun point -> call "ST_AsText" [ point ])
                        (VString "POINT(0 0)")
                        "double indexes truncate"
                    Expect.equal
                        (call "ST_PointN" [ line; VString "1.9" ] |> fun point -> call "ST_AsText" [ point ])
                        (VString "POINT(0 0)")
                        "string indexes truncate"
                    Expect.equal
                        (call "ST_PointN" [ line; VDouble 3.9 ] |> fun point -> call "ST_AsText" [ point ])
                        (VString "POINT(2 2)")
                        "truncation happens before bounds checks"
                    Expect.equal (call "ST_NumPoints" [ multipoint ]) VNull "wrong point-count family"
                    Expect.equal (call "ST_NumGeometries" [ geometry "POINT(1 2)" ]) VNull "single geometry has no member count"
                    Expect.equal (call "ST_GeometryN" [ multipoint; VInt 0L ]) VNull "invalid member index"
                    Expect.equal
                        (call "ST_NumGeometries" [ geometry "GEOMETRYCOLLECTION EMPTY" ])
                        (VInt 0L)
                        "empty collection member count"

                testCase "an empty geometry collection retains its type"
                <| fun _ ->
                    let geometry = call "ST_GeomFromText" [ VString "GEOMETRYCOLLECTION EMPTY" ]

                    Expect.equal (call "ST_AsText" [ geometry ]) (VString "GEOMETRYCOLLECTION EMPTY") "empty WKT"
                    Expect.equal (call "ST_Dimension" [ geometry ]) VNull "empty dimension"
                    Expect.equal (call "ST_IsEmpty" [ geometry ]) (VInt 1L) "empty flag"
                    Expect.isNone (tryGeometryFromText 0 "POINT EMPTY") "MySQL rejects empty points"
                    Expect.isNone (tryGeometryFromText 0 "LINESTRING EMPTY") "MySQL rejects empty lines"
                    Expect.isNone (tryGeometryFromText 0 "POLYGON EMPTY") "MySQL rejects empty polygons"
                    Expect.isNone (tryGeometryFromText 0 "MULTIPOINT EMPTY") "MySQL rejects empty multipoints"
                    Expect.isNone (tryGeometryFromText 0 "MULTILINESTRING EMPTY") "MySQL rejects empty multilines"
                    Expect.isNone (tryGeometryFromText 0 "MULTIPOLYGON EMPTY") "MySQL rejects empty multipolygons"

                testCase "WKT rejects incomplete lines and open polygon rings"
                <| fun _ ->
                    Expect.isNone (tryGeometryFromText 0 "LINESTRING(1 2)") "line needs two points"
                    Expect.isNone (tryGeometryFromText 0 "POLYGON((0 0,0 1,1 1,2 2))") "ring must close"

                testCase "WKB rejects malformed concrete and empty shapes"
                <| fun _ ->
                    let parse (hex: string) = Convert.FromHexString hex |> tryGeometryFromWkb 0

                    Expect.isNone (parse "01020000000100000000000000000000000000000000000000") "line needs two points"
                    Expect.isNone (parse "0103000000010000000300000000000000000000000000000000000000000000000000F03F000000000000F03F00000000000000000000000000000000") "polygon ring needs four points"
                    Expect.isNone (parse "0103000000010000000400000000000000000000000000000000000000000000000000F03F0000000000000000000000000000F03F000000000000F03F00000000000000000000000000000040") "polygon ring must close"
                    Expect.isNone (parse "010200000000000000") "empty line"
                    Expect.isNone (parse "010300000000000000") "empty polygon"
                    Expect.isNone (parse "010400000000000000") "empty multipoint"
                    Expect.isNone (parse "010500000000000000") "empty multiline"
                    Expect.isNone (parse "010600000000000000") "empty multipolygon"
                    Expect.isNone (parse "010500000001000000010200000000000000") "empty multiline child"
                    Expect.isNone (parse "010600000001000000010300000000000000") "empty multipolygon child"
                    Expect.equal
                        (parse "010700000000000000" |> Option.map geometryToText)
                        (Some "GEOMETRYCOLLECTION EMPTY")
                        "empty collection"

                    let undersizedLine = Array.concat [ [| 1uy; 2uy; 0uy; 0uy; 0uy; 160uy; 134uy; 1uy; 0uy |]; Array.zeroCreate 100_000 ]
                    Expect.isNone (tryGeometryFromWkb 0 undersizedLine) "declared element counts must fit the remaining payload"

                testCase "planar distance covers points, boundaries, holes, and collections"
                <| fun _ ->
                    let geometry text = call "ST_GeomFromText" [ VString text ]

                    Expect.equal
                        (call "ST_Distance" [ geometry "POINT(0 0)"; geometry "POINT(3 4)" ])
                        (VDouble 5.0)
                        "point distance"
                    Expect.equal
                        (call "ST_Distance" [ geometry "POINT(0 0)"; geometry "LINESTRING(3 0,3 4)" ])
                        (VDouble 3.0)
                        "point to line distance"
                    Expect.equal
                        (call "ST_Distance" [ geometry "POINT(1 0)"; geometry "LINESTRING(0 0,2 0)" ])
                        (VDouble 0.0)
                        "point on line distance"
                    Expect.equal
                        (call "ST_Distance" [ geometry "POLYGON((0 0,4 0,4 4,0 4,0 0),(1 1,3 1,3 3,1 3,1 1))"; geometry "POINT(2 2)" ])
                        (VDouble 1.0)
                        "hole boundary distance"
                    Expect.equal
                        (call "ST_Distance" [ geometry "GEOMETRYCOLLECTION(POINT(0 0),LINESTRING(2 0,2 2))"; geometry "POINT(1 0)" ])
                        (VDouble 1.0)
                        "collection distance"
                    Expect.equal
                        (call "ST_Distance" [ geometry "GEOMETRYCOLLECTION EMPTY"; geometry "POINT(1 1)" ])
                        VNull
                        "empty distance"

                    use cancellation = new System.Threading.CancellationTokenSource()
                    cancellation.Cancel()
                    Fsdb.Limits.queryCancellation.Value <- cancellation.Token

                    try
                        Expect.throwsT<System.OperationCanceledException>
                            (fun () -> call "ST_Distance" [ geometry "LINESTRING(0 0,1 1)"; geometry "LINESTRING(2 2,3 3)" ] |> ignore)
                            "distance work observes query cancellation"
                    finally
                        Fsdb.Limits.queryCancellation.Value <- System.Threading.CancellationToken.None

                testCase "planar intersections distinguish contacts, holes, and empty shapes"
                <| fun _ ->
                    let geometry text = call "ST_GeomFromText" [ VString text ]
                    let intersects first second = call "ST_Intersects" [ geometry first; geometry second ]
                    let disjoint first second = call "ST_Disjoint" [ geometry first; geometry second ]
                    let holedPolygon = "POLYGON((0 0,4 0,4 4,0 4,0 0),(1 1,3 1,3 3,1 3,1 1))"

                    Expect.equal (intersects "POINT(1 1)" "LINESTRING(0 0,2 2)") (VInt 1L) "point on line"
                    Expect.equal (intersects "POINT(2 2)" holedPolygon) (VInt 0L) "point in hole"
                    Expect.equal (disjoint "POINT(2 2)" holedPolygon) (VInt 1L) "hole is disjoint"
                    Expect.equal (intersects "LINESTRING(0 0,4 0)" "LINESTRING(4 0,5 0)") (VInt 1L) "endpoint contact"
                    Expect.equal (disjoint "GEOMETRYCOLLECTION(POINT(0 0),LINESTRING(2 0,2 2))" "POINT(1 0)") (VInt 1L) "collection is disjoint"
                    Expect.equal (intersects "GEOMETRYCOLLECTION EMPTY" "POINT(1 1)") VNull "empty intersection"
                    Expect.equal (disjoint "GEOMETRYCOLLECTION EMPTY" "POINT(1 1)") VNull "empty disjoint"

                testCase "planar topology predicates distinguish interiors, boundaries, and holes"
                <| fun _ ->
                    let geometry text = call "ST_GeomFromText" [ VString text ]
                    let contains first second = call "ST_Contains" [ geometry first; geometry second ]
                    let within first second = call "ST_Within" [ geometry first; geometry second ]
                    let touches first second = call "ST_Touches" [ geometry first; geometry second ]
                    let rectangle = "POLYGON((0 0,4 0,4 4,0 4,0 0))"
                    let donut = "POLYGON((0 0,5 0,5 5,0 5,0 0),(1 1,4 1,4 4,1 4,1 1))"

                    Expect.equal (contains rectangle "POINT(2 2)") (VInt 1L) "interior point"
                    Expect.equal (contains rectangle "POINT(0 2)") (VInt 0L) "boundary point"
                    Expect.equal (contains rectangle "LINESTRING(0 1,2 1)") (VInt 1L) "line may begin on a boundary"
                    Expect.equal (contains rectangle "LINESTRING(0 1,0 3)") (VInt 0L) "boundary line"
                    Expect.equal (contains donut "POLYGON((2 2,3 2,3 3,2 3,2 2))") (VInt 0L) "polygon in hole"
                    Expect.equal (within "POINT(2 2)" rectangle) (VInt 1L) "inverse predicate"
                    Expect.equal (contains "LINESTRING(0 0,4 0)" "POINT(2 0)") (VInt 1L) "line interior"
                    Expect.equal (contains "LINESTRING(0 0,4 0)" "POINT(0 0)") (VInt 0L) "line endpoint"
                    Expect.equal (contains "MULTIPOINT((1 1),(2 2))" "POINT(1 1)") (VInt 1L) "multipoint member"
                    Expect.equal (contains "GEOMETRYCOLLECTION(POINT(0 0),LINESTRING(0 0,1 0))" "POINT(0 0)") (VInt 1L) "collection point at line endpoint"
                    Expect.equal (contains "GEOMETRYCOLLECTION(POINT(0 0),POLYGON((0 0,2 0,2 2,0 2,0 0)))" "POINT(0 0)") (VInt 1L) "collection point at polygon boundary"
                    Expect.equal (within "POINT(0 0)" "GEOMETRYCOLLECTION(POINT(0 0),LINESTRING(0 0,1 0))") (VInt 1L) "collection point inverse predicate"
                    Expect.equal (touches rectangle "POINT(0 2)") (VInt 1L) "point on polygon boundary"
                    Expect.equal (touches "POINT(0 0)" "POINT(0 0)") VNull "point pair"
                    Expect.equal (touches "MULTIPOINT((0 0),(1 0))" "POINT(0 0)") VNull "multipoint pair"
                    Expect.equal (touches "GEOMETRYCOLLECTION(POINT(0 0))" "POINT(0 0)") VNull "point collection pair"
                    Expect.equal (touches "GEOMETRYCOLLECTION(GEOMETRYCOLLECTION EMPTY,POINT(0 0))" "POINT(0 0)") VNull "nested empty point collection pair"
                    Expect.equal (touches rectangle "LINESTRING(0 1,0 3)") (VInt 1L) "line on polygon boundary"
                    Expect.equal (touches "LINESTRING(0 0,2 0)" "LINESTRING(2 0,3 0)") (VInt 1L) "line endpoint"
                    Expect.equal (touches "LINESTRING(0 0,2 0)" "LINESTRING(1 0,3 0)") (VInt 0L) "line overlap"
                    Expect.equal (touches "MULTILINESTRING((0 0,1 0),(1 0,2 0))" "POINT(0 0)") (VInt 1L) "multiline odd endpoint"
                    Expect.equal (touches "MULTILINESTRING((0 0,1 0),(1 0,2 0))" "POINT(1 0)") (VInt 0L) "multiline even endpoint"
                    Expect.equal (touches rectangle "POLYGON((4 1,6 1,6 3,4 3,4 1))") (VInt 1L) "shared edge"
                    Expect.equal (touches rectangle "POLYGON((2 2,6 2,6 6,2 6,2 2))") (VInt 0L) "overlapping area"
                    Expect.equal (touches "GEOMETRYCOLLECTION(POINT(0 2),POINT(5 5))" rectangle) (VInt 1L) "collection boundary contact"
                    Expect.equal (touches "GEOMETRYCOLLECTION(POINT(0 0),LINESTRING(0 0,1 0))" "POINT(0 0)") (VInt 1L) "collection point at line endpoint"
                    Expect.equal (touches "GEOMETRYCOLLECTION(LINESTRING(0 0,1 0),LINESTRING(1 0,2 0))" "POINT(1 0)") (VInt 0L) "collection shared line endpoint"
                    Expect.equal (contains "GEOMETRYCOLLECTION EMPTY" "POINT(1 1)") VNull "empty contains"
                    Expect.equal (touches "GEOMETRYCOLLECTION EMPTY" "POINT(1 1)") VNull "empty touches"

                testCase "planar equality and convex hull follow topology rather than encoding"
                <| fun _ ->
                    let geometry text = call "ST_GeomFromText" [ VString text ]
                    let asText value = call "ST_AsText" [ value ]

                    Expect.equal
                        (call
                            "ST_Equals"
                            [ geometry "LINESTRING(0 0,1 1)"
                              geometry "LINESTRING(1 1,0 0)" ])
                        (VInt 1L)
                        "reversed lines are topologically equal"

                    Expect.equal
                        (call
                            "ST_Equals"
                            [ geometry "POLYGON((0 0,2 0,2 2,0 2,0 0))"
                              geometry "POLYGON((2 2,2 0,0 0,0 2,2 2))" ])
                        (VInt 1L)
                        "rotated polygon rings are topologically equal"

                    Expect.equal
                        (asText (
                            call
                                "ST_ConvexHull"
                                [ geometry "MULTIPOINT((0 0),(1 0),(1 1),(0 1),(0.5 0.5))" ]
                        ))
                        (VString "POLYGON((0 0,1 0,1 1,0 1,0 0))")
                        "interior points are removed from the hull"

                    Expect.equal
                        (asText (call "ST_ConvexHull" [ geometry "LINESTRING(2 0,0 0,1 0)" ]))
                        (VString "LINESTRING(0 0,2 0)")
                        "collinear hulls retain their endpoints"

                testCase "point buffers preserve the center, radius, and planar contract"
                <| fun _ ->
                    let geometry text = call "ST_GeomFromText" [ VString text ]
                    let point = geometry "POINT(2 3)"

                    match call "ST_Buffer" [ point; VInt 1L ] with
                    | VGeometry { Shape = GPolygon [ ring ] } ->
                        Expect.equal ring.Length 33 "MySQL's default point buffer has 32 edges"
                        Expect.equal (List.head ring) (List.last ring) "ring closes"
                        Expect.floatClose Accuracy.high (fst ring.[0]) 3.0 "positive-x start"
                        Expect.floatClose Accuracy.high (snd ring.[8]) 4.0 "quarter turn"
                    | value -> failtestf "expected a polygon buffer, got %A" value

                    Expect.equal (call "ST_Buffer" [ point; VInt 0L ]) point "zero distance preserves the point"
                    Expect.equal (call "ST_Buffer" [ VNull; VInt 1L ]) VNull "NULL geometry"

                    Expect.throwsC
                        (fun () -> call "ST_Buffer" [ point; VInt -1L ] |> ignore)
                        (function
                        | Fsdb.Functions.SqlError(1210, _) -> ()
                        | error -> failtestf "expected 1210, got %A" error)

                    Expect.throwsC
                        (fun () ->
                            call
                                "ST_Buffer"
                                [ VGeometry { Srid = 0; Shape = GPoint(Double.MaxValue, 0.0) }
                                  VDouble Double.MaxValue ]
                            |> ignore)
                        (function
                        | Fsdb.Functions.SqlError(1210, _) -> ()
                        | error -> failtestf "expected overflowing coordinates to be rejected, got %A" error)

                testCase "Cartesian overlays accept nested collections with mixed dimensions"
                <| fun _ ->
                    let collection = "GEOMETRYCOLLECTION(LINESTRING(0 0,4 4),POINT(6 6),GEOMETRYCOLLECTION(POINT(1 1)))"
                    let crossing = "LINESTRING(0 4,4 0)"
                    let polygon = "POLYGON((2 2,2 6,6 6,6 2,2 2))"
                    let cases =
                        [ "ST_Union", crossing, collection, "GEOMETRYCOLLECTION(LINESTRING(0 0,4 4),LINESTRING(0 4,4 0),POINT(6 6))"
                          "ST_Intersection", collection, polygon, "GEOMETRYCOLLECTION(LINESTRING(2 2,4 4),POINT(6 6))"
                          "ST_Intersection", collection, "MULTIPOINT(1 1,6 6)", "GEOMETRYCOLLECTION(POINT(1 1),POINT(6 6))"
                          "ST_Difference", collection, polygon, "LINESTRING(0 0,2 2)"
                          "ST_SymDifference", "POINT(2 2)", collection,
                              "GEOMETRYCOLLECTION(MULTIPOINT((6 6)),MULTILINESTRING((0 0,4 4)))" ]
                    for srid in [ 0L; 3857L ] do
                        let geometry text = call "ST_GeomFromText" [ VString text; VInt srid ]
                        for name, first, second, expected in cases do
                            let result = call name [ geometry first; geometry second ]
                            Expect.equal (call "ST_AsText" [ result ]) (VString expected) name
                            Expect.equal (call "ST_SRID" [ result ]) (VInt srid) name

                testCase "geographic overlays keep point order and geodesic boundary membership"
                <| fun _ ->
                    let axis = VString "axis-order=long-lat"
                    let geometry text = call "ST_GeomFromText" [ VString text; VInt 4326L; axis ]
                    let overlay name first second =
                        let result = call name [ geometry first; geometry second ]
                        Expect.equal (call "ST_SRID" [ result ]) (VInt 4326L) "the overlay keeps its geographic SRID"
                        call "ST_AsText" [ result; axis ]

                    let points = "MULTIPOINT((3 0),(1 0),(1 0),(2 0))"
                    let other = "MULTIPOINT((4 0),(3 0),(1 0),(5 0))"
                    let across = "LINESTRING(179 0,-179 0)"
                    let meridianPoints = "MULTIPOINT((0 0),(180 0),(179 0))"
                    let polygon = "POLYGON((0 0,4 0,4 4,0 4,0 0),(1 1,1 3,3 3,3 1,1 1))"
                    let surrounding = "MULTIPOINT((1 0),(0 0),(1 1),(2 2),(3.5 2),(8 0),(1 0))"

                    for name, first, second, expected in
                        [ "ST_Intersection", points, other, "MULTIPOINT((3 0),(1 0))"
                          "ST_Intersection", points, "MULTIPOINT((1 0),(3 0))", "MULTIPOINT((1 0),(3 0))"
                          "ST_Difference", points, other, "POINT(2 0)"
                          "ST_Union", points, other, "MULTIPOINT((3 0),(1 0),(2 0),(4 0),(5 0))"
                          "ST_Union", points, "POINT(9 0)", "MULTIPOINT((9 0),(3 0),(1 0),(2 0))"
                          "ST_SymDifference", other, points, "MULTIPOINT((4 0),(5 0),(2 0))"
                          "ST_Union", "GEOMETRYCOLLECTION EMPTY", points, "MULTIPOINT((3 0),(1 0),(2 0))"
                          "ST_Intersection", "POINT(3 0)", "POINT(3.00000000000001 0)", "POINT(3 0)"
                          "ST_Intersection", "POINT(50 90)", "POINT(100 90)", "GEOMETRYCOLLECTION EMPTY"
                          "ST_Intersection", across, meridianPoints, "MULTIPOINT((180 0),(179 0))"
                          "ST_Difference", meridianPoints, across, "POINT(0 0)"
                          "ST_Union", meridianPoints, across, "GEOMETRYCOLLECTION(LINESTRING(179 0,-179 0),POINT(0 0))"
                          "ST_Union", "POINT(8 0)", "MULTILINESTRING((0 0,4 0))", "GEOMETRYCOLLECTION(LINESTRING(0 0,4 0),POINT(8 0))"
                          "ST_SymDifference", "POINT(8 0)", "MULTILINESTRING((0 0,4 0))", "GEOMETRYCOLLECTION(MULTILINESTRING((0 0,4 0)),POINT(8 0))"
                          "ST_Intersection", surrounding, polygon, "MULTIPOINT((1 0),(0 0),(1 1),(3.5 2))"
                          "ST_Difference", surrounding, polygon, "MULTIPOINT((2 2),(8 0))"
                          "ST_SymDifference", polygon, surrounding, "GEOMETRYCOLLECTION(" + polygon + ",POINT(2 2),POINT(8 0))"
                          "ST_Difference", "POLYGON((0 0,0 4,4 4,4 0,0 0))", "POINT(3 0)", "POLYGON((0 0,4 0,4 4,0 4,0 0))" ] do
                        Expect.equal (overlay name first second) (VString expected) $"{name} of {first} and {second}"

                testCase "geographic point collections preserve overlay order and shape"
                <| fun _ ->
                    let axis = VString "axis-order=long-lat"
                    let geometry wkt = call "ST_GeomFromText" [ VString wkt; VInt 4326L; axis ]
                    let first = "GEOMETRYCOLLECTION(POINT(3 0),POINT(1 0),POINT(2 0),POINT(3 0))"
                    let second = "GEOMETRYCOLLECTION(POINT(2 0),POINT(1 0),POINT(4 0))"
                    let nested = "GEOMETRYCOLLECTION(MULTIPOINT((9 0),(9 0)),GEOMETRYCOLLECTION(POINT(3 0),POINT(1 0)),POINT(9 0))"
                    let empty = "GEOMETRYCOLLECTION EMPTY"
                    let line = "LINESTRING(0 0,4 0)"
                    let repeatedLine = "MULTILINESTRING((0 0,4 0),(4 0,0 0),(0 0,2 0,4 0))"
                    let middle = "GEOMETRYCOLLECTION(POINT(3.00000000000002 0))"
                    let near = "MULTIPOINT((3.00000000000004 0),(3.00000000000003 0),(3 0))"

                    for name, left, right, expected in
                        [ "ST_Union", "POINT(9 0)", first, "MULTIPOINT((3 0),(1 0),(2 0),(9 0))"
                          "ST_Intersection", first, second, "MULTIPOINT((2 0),(1 0))"
                          "ST_Intersection", second, first, "MULTIPOINT((1 0),(2 0))"
                          "ST_Difference", first, second, "POINT(3 0)"
                          "ST_SymDifference", first, "POINT(9 0)", "MULTIPOINT((9 0),(3 0),(1 0),(2 0))"
                          "ST_SymDifference", first, "GEOMETRYCOLLECTION(POINT(9 0))", "MULTIPOINT((9 0),(3 0),(1 0),(2 0))"
                          "ST_SymDifference", nested, empty, "MULTIPOINT((9 0),(3 0),(1 0))"
                          "ST_SymDifference", empty, nested, "GEOMETRYCOLLECTION(MULTIPOINT((9 0)),GEOMETRYCOLLECTION(POINT(3 0),POINT(1 0)))"
                          "ST_Union", nested, line, "GEOMETRYCOLLECTION(LINESTRING(0 0,4 0),POINT(9 0))"
                          "ST_SymDifference", nested, line, "GEOMETRYCOLLECTION(LINESTRING(0 0,4 0),MULTIPOINT((9 0)))"
                          "ST_Union", repeatedLine, nested, "GEOMETRYCOLLECTION(LINESTRING(0 0,4 0),POINT(9 0))"
                          "ST_Union", middle, "GEOMETRYCOLLECTION(POINT(3.00000000000001 0),POINT(3 0))", "MULTIPOINT((3.00000000000002 0),(3 0))"
                          "ST_Difference", middle, near, "POINT(3.00000000000002 0)"
                          "ST_SymDifference", middle, near, "MULTIPOINT((3.00000000000004 0),(3 0),(3.00000000000002 0))"
                          "ST_Difference", "MULTIPOINT((3 0),(3.00000000000002 0),(3.00000000000004 0))", "GEOMETRYCOLLECTION(POINT(3.00000000000002 0),MULTIPOINT((3.00000000000003 0),(3.00000000000004 0),(3.00000000000001 0)))", empty ] do
                        let result = call name [ geometry left; geometry right ]
                        Expect.equal (call "ST_SRID" [ result ]) (VInt 4326L) "collection overlays retain the SRID"
                        Expect.equal (call "ST_AsText" [ result; axis ]) (VString expected) $"{name} of {left} and {right}"

                testCase "geographic mixed collections intersect and subtract points by dimension"
                <| fun _ ->
                    let axis = VString "axis-order=long-lat"
                    let geometry wkt = call "ST_GeomFromText" [ VString wkt; VInt 4326L; axis ]
                    let polygon = "POLYGON((0 0,0 4,4 4,4 0,0 0),(1 1,3 1,3 3,1 3,1 1))"
                    let mixed = $"GEOMETRYCOLLECTION(POINT(7 0),GEOMETRYCOLLECTION(LINESTRING(8 0,12 0),{polygon},POINT(2 2)),LINESTRING(179 0,-179 0),POINT(0 0))"
                    let points = "MULTIPOINT((11 0),(7 0),(2 2),(0 0),(2 0),(1 1),(180 0),(90 0),(7 0),(10 0),(0 0))"
                    let intersection = "GEOMETRYCOLLECTION(POINT(0 0),POINT(2 0),POINT(1 1),POINT(11 0),POINT(180 0),POINT(10 0),POINT(7 0),POINT(2 2))"
                    let boundaryPoints = "MULTIPOINT((3 0),(1 0),(0 0),(2 2))"
                    let coveredLine = $"GEOMETRYCOLLECTION({polygon},LINESTRING(0 0,4 0),POINT(2 0))"
                    let outsideLine = $"GEOMETRYCOLLECTION({polygon},LINESTRING(8 0,12 0))"

                    for name, left, right, expected in
                        [ "ST_Intersection", mixed, points, intersection
                          "ST_Intersection", points, mixed, intersection
                          "ST_Intersection", mixed, "POINT(8 0)", "POINT(8 0)"
                          "ST_Intersection", mixed, "POINT(2.5 2)", "GEOMETRYCOLLECTION EMPTY"
                          "ST_Intersection", coveredLine, boundaryPoints, "MULTIPOINT((3 0),(1 0),(0 0))"
                          "ST_Intersection", outsideLine, boundaryPoints, "GEOMETRYCOLLECTION(POINT(3 0),POINT(1 0),POINT(0 0))"
                          "ST_Difference", points, mixed, "POINT(90 0)"
                          "ST_Difference", "MULTIPOINT((2.5 2),(90 0),(90 0))", mixed, "MULTIPOINT((2.5 2),(90 0))" ] do
                        let result = call name [ geometry left; geometry right ]
                        Expect.equal (call "ST_SRID" [ result ]) (VInt 4326L) "point overlays retain the collection SRID"
                        Expect.equal (call "ST_AsText" [ result; axis ]) (VString expected) $"{name} of {left} and {right}"

                testCase "geographic line overlays split shared spans and retain input direction"
                <| fun _ ->
                    let axis = VString "axis-order=long-lat"
                    let geometry wkt = call "ST_GeomFromText" [ VString wkt; VInt 4326L; axis ]
                    let first = "LINESTRING(0 0,2 0,4 0)"
                    let second = "LINESTRING(3 0,2.5 0,1 0)"
                    let across = "LINESTRING(179 0,-177 0)"
                    let acrossPart = "LINESTRING(-178 0,180 0)"
                    let withTouch = "LINESTRING(0 0,4 0,4 4,0 4)"
                    let sharedAndTouching = "LINESTRING(2 0,4 0,6 2,4 4,5 6)"

                    for name, left, right, expected in
                        [ "ST_Intersection", first, second, "LINESTRING(1 0,2 0,3 0)"
                          "ST_Intersection", second, first, second
                          "ST_Union", first, second, first
                          "ST_Union", second, first, "MULTILINESTRING((3 0,2.5 0,1 0),(0 0,1 0),(3 0,4 0))"
                          "ST_Difference", across, acrossPart, "MULTILINESTRING((179 0,180 0),(-178 0,-177 0))"
                          "ST_SymDifference", second, first, "MULTILINESTRING((0 0,1 0),(3 0,4 0))"
                          "ST_Intersection", withTouch, sharedAndTouching, "GEOMETRYCOLLECTION(POINT(4 4),LINESTRING(2 0,4 0))"
                          "ST_Intersection", "LINESTRING(4 0,2 2,0 0)", "LINESTRING(0 0,2 -2,4 0)", "MULTIPOINT((4 0),(0 0))"
                          "ST_Intersection", "LINESTRING(0 0,4 0)", "LINESTRING(4.00000000001 0,6 0)", "POINT(4 0)"
                          "ST_Intersection", "LINESTRING(4.00000000001 0,6 0)", "LINESTRING(0 0,4 0)", "POINT(4.00000000001 0)"
                          "ST_Intersection", "LINESTRING(0 0,4 0)", "LINESTRING(4.00000000002 0,6 0)", "GEOMETRYCOLLECTION EMPTY"
                          "ST_Intersection", "LINESTRING(96 0,100 0)", "LINESTRING(100.00000000002 0,102 0)", "POINT(100 0)"
                          "ST_Intersection", "LINESTRING(0 0,4 0)", "LINESTRING(3.9999999 0,6 0)", "POINT(4 0)"
                          "ST_Intersection", "LINESTRING(0 0,4 0)", "LINESTRING(3.999999 0,6 0)", "LINESTRING(3.999999 0,4 0)"
                          "ST_Difference", "LINESTRING(0 0,1 0)", "LINESTRING(0.9999999 0,5 0)", "LINESTRING(0 0,0.9999999 0)"
                          "ST_Intersection", "LINESTRING(4 0,0 0)", "LINESTRING(-0.0000005 0,6 0)", "LINESTRING(4 0,0 0)"
                          "ST_Intersection", "LINESTRING(3 4,3 0)", "LINESTRING(3 -0.0000005,3 6)", "LINESTRING(3 4,3 0)"
                          "ST_Intersection", "LINESTRING(7 0,7 4)", "LINESTRING(7 3.9999999,7 6)", "POINT(7 4)"
                          "ST_Intersection", "LINESTRING(7 0,7 4)", "LINESTRING(7 4.000000000001,7 6)", "GEOMETRYCOLLECTION EMPTY" ] do
                        let result = call name [ geometry left; geometry right ]
                        Expect.equal (call "ST_SRID" [ result ]) (VInt 4326L) "line overlays retain the SRID"
                        Expect.equal (call "ST_AsText" [ result; axis ]) (VString expected) $"{name} of {left} and {right}"

                    let meridianUnion =
                        call "ST_Union"
                            [ geometry "LINESTRING(7 -67,7 -63)"
                              geometry "LINESTRING(7 -67.000000001,7 -61)" ]
                    Expect.equal (call "ST_NumGeometries" [ meridianUnion ]) (VInt 3L) "a short outside meridional fragment survives union"

                    let crossing = call "ST_Intersection" [ geometry "LINESTRING(-4 0,2 0)"; geometry "LINESTRING(0 -2,0 2)" ]
                    match crossing with
                    | VGeometry { Srid = 4326; Shape = GPoint(latitude, longitude) } ->
                        Expect.isLessThan (abs latitude) 1e-12 "latitude at the crossing"
                        Expect.isLessThan (abs longitude) 1e-12 "longitude at the crossing"
                    | actual -> failtestf "expected a geographic crossing point, got %A" actual

                testCase "geographic polygon set operations preserve rings and boundary contacts"
                <| fun _ ->
                    let axis = VString "axis-order=long-lat"
                    let geometry wkt = call "ST_GeomFromText" [ VString wkt; VInt 4326L; axis ]
                    let outer = "POLYGON((0 0,4 0,4 4,0 4,0 0))"
                    let inner = "POLYGON((1 1,2 1,2 2,1 2,1 1))"
                    let hole = "POLYGON((0 0,4 0,4 4,0 4,0 0),(1 1,1 2,2 2,2 1,1 1))"
                    let disjoint = "POLYGON((6 6,7 6,7 7,6 7,6 6))"
                    let vertex = "POLYGON((4 4,5 4,5 5,4 5,4 4))"
                    let edge = "POLYGON((4 0,6 0,6 4,4 4,4 0))"
                    let collection = $"GEOMETRYCOLLECTION(GEOMETRYCOLLECTION({outer}),{disjoint})"
                    for operation, left, right, expected in
                        [ "ST_Intersection", outer, inner, inner
                          "ST_Intersection", inner, outer, inner
                          "ST_Difference", outer, inner, hole
                          "ST_SymDifference", outer, inner, hole
                          "ST_Intersection", outer, disjoint, "GEOMETRYCOLLECTION EMPTY"
                          "ST_Difference", outer, disjoint, outer
                          "ST_Intersection", outer, vertex, "POINT(4 4)"
                          "ST_Intersection", outer, edge, "LINESTRING(4 0,4 4)"
                          "ST_Intersection", collection, inner, inner
                          "ST_Intersection", inner, collection, inner
                          "ST_Difference", inner, collection, "GEOMETRYCOLLECTION EMPTY" ] do
                        let result = call operation [ geometry left; geometry right ]
                        Expect.equal (call "ST_SRID" [ result ]) (VInt 4326L) "the operation retains the SRID"
                        Expect.equal (call "ST_AsText" [ result; axis ]) (VString expected) $"{operation} of {left} and {right}"

                testCase "geographic collection symmetric difference keeps multipart dimension groups"
                <| fun _ ->
                    let axis = VString "axis-order=long-lat"
                    let geometry wkt = call "ST_GeomFromText" [ VString wkt; VInt 4326L; axis ]
                    let area = "POLYGON((0 -2,6 -2,6 2,0 2,0 -2))"
                    let inner = "POLYGON((2 -1,4 -1,4 1,2 1,2 -1))"
                    let line = "LINESTRING(-4 0,10 0)"
                    let point = "POINT(-5 0)"
                    let source = $"GEOMETRYCOLLECTION({area},GEOMETRYCOLLECTION({line},{point},POINT(3 0),POINT(8 0)))"
                    let mask = $"GEOMETRYCOLLECTION({inner},LINESTRING(6 0,8 0),{point})"
                    let hole = "POLYGON((0 -2,6 -2,6 2,0 2,0 -2),(2 -1,2 1,4 1,4 -1,2 -1))"
                    let symDifference first second = call "ST_SymDifference" [ geometry first; geometry second ]
                    for operand, expected in
                        [ area, $"GEOMETRYCOLLECTION({hole},MULTILINESTRING((6 0,8 0)),MULTIPOINT((-5 0)))"
                          line, "GEOMETRYCOLLECTION(MULTIPOLYGON(((2 -1,4 -1,4 1,2 1,2 -1))),MULTILINESTRING((-4 0,2 0),(4 0,6 0),(8 0,10 0)),MULTIPOINT((-5 0)))"
                          point, "GEOMETRYCOLLECTION(MULTILINESTRING((6 0,8 0)),MULTIPOLYGON(((2 -1,4 -1,4 1,2 1,2 -1))))" ] do
                        for left, right in [ operand, mask; mask, operand ] do
                            let result = symDifference left right
                            Expect.equal (call "ST_AsText" [ result; axis ]) (VString expected) $"symmetric difference of {left} and {right}"

                    for left, right in [ source, mask; mask, source ] do
                        match symDifference left right with
                        | VGeometry { Srid = 4326
                                      Shape = GGeometryCollection [
                                          { Shape = GMultiLineString [ [ (0.0, -4.0); (0.0, cut) ]; [ (0.0, 8.0); (0.0, 10.0) ] ] };
                                          { Shape = GMultiPolygon [ rings ] } ] } ->
                            Expect.isLessThan (abs cut) 1e-10 "the exterior line stops at the original area's boundary"
                            let polygon = VGeometry { Srid = 4326; Shape = GPolygon rings }
                            Expect.equal (call "ST_AsText" [ polygon; axis ]) (VString hole) "the symmetric difference keeps the hole"
                        | actual -> failtestf "expected grouped lines and a grouped polygon, got %A" actual

                    let emptyFirst = symDifference "GEOMETRYCOLLECTION EMPTY" source
                    Expect.equal (call "ST_AsText" [ emptyFirst; axis ]) (VString source) "an empty first collection preserves the nested source"

                    let crossing = "GEOMETRYCOLLECTION(POLYGON((8 -36,13 -36,13 -30,8 -30,8 -36)),LINESTRING(6 -33,6 -30),POINT(2 -33))"
                    let nested = "GEOMETRYCOLLECTION(POLYGON((5 -35,11 -35,11 -31,5 -31,5 -35)),GEOMETRYCOLLECTION(LINESTRING(1 -33,15 -33),POINT(0 -33),POINT(8 -33),POINT(13 -33)))"
                    match symDifference crossing nested with
                    | VGeometry { Shape = GGeometryCollection [
                                      { Shape = GMultiPoint _ };
                                      { Shape = GMultiLineString lines };
                                      { Shape = GMultiPolygon (_ :: _) } ] } ->
                        Expect.hasLength lines 3 "the lower-dimensional pass can clip against separately rounded area rings"
                    | actual -> failtestf "expected points, three lines, and an area from the crossing, got %A" actual

                testCase "geographic collection intersection keeps ordered dimension results"
                <| fun _ ->
                    let axis = VString "axis-order=long-lat"
                    let geometry wkt = call "ST_GeomFromText" [ VString wkt; VInt 4326L; axis ]
                    let area = "POLYGON((0 -2,6 -2,6 2,0 2,0 -2))"
                    let line = "LINESTRING(-4 0,10 0)"
                    let inner = "POLYGON((2 -1,4 -1,4 1,2 1,2 -1))"
                    let source = $"GEOMETRYCOLLECTION({area},GEOMETRYCOLLECTION({line},POINT(-5 0),POINT(3 0),POINT(8 0)))"
                    let mask = $"GEOMETRYCOLLECTION({inner},LINESTRING(6 0,8 0),POINT(-5 0))"
                    let far = "GEOMETRYCOLLECTION(POLYGON((12 -2,15 -2,15 2,12 2,12 -2)),LINESTRING(-4 0,-2 0),POINT(11 0))"
                    let points = "GEOMETRYCOLLECTION(GEOMETRYCOLLECTION(POINT(-5 0)),POINT(3 0))"

                    for first, second, expected in
                        [ source, mask, $"GEOMETRYCOLLECTION({inner},POINT(6 0),LINESTRING(6 0,8 0),POINT(-5 0))"
                          area, mask, $"GEOMETRYCOLLECTION({inner},POINT(6 0))"
                          line, mask, "GEOMETRYCOLLECTION(LINESTRING(2 0,4 0),LINESTRING(6 0,8 0))"
                          source, far, "LINESTRING(-4 0,-2 0)"
                          source, points, "GEOMETRYCOLLECTION(POINT(3 0),POINT(-5 0))" ] do
                        for left, right in [ first, second; second, first ] do
                            let result = call "ST_Intersection" [ geometry left; geometry right ]
                            Expect.equal (call "ST_AsText" [ result; axis ]) (VString expected) $"intersection of {left} and {right}"

                testCase "geographic collection difference normalizes source dimensions before subtraction"
                <| fun _ ->
                    let axis = VString "axis-order=long-lat"
                    let geometry wkt = call "ST_GeomFromText" [ VString wkt; VInt 4326L; axis ]
                    let area = "POLYGON((0 -2,4 -2,4 2,0 2,0 -2))"
                    let line = "LINESTRING(-2 0,6 0)"
                    let point = "POINT(-3 0)"
                    let mixed = $"GEOMETRYCOLLECTION({area},{line},MULTIPOINT((-3 0),(2 0),(5 0)))"
                    let clip = "GEOMETRYCOLLECTION(GEOMETRYCOLLECTION(POLYGON((1 -1,3 -1,3 1,1 1,1 -1)),LINESTRING(4 0,5 0)),POINT(-3 0))"
                    let distant = "POLYGON((10 -2,14 -2,14 2,10 2,10 -2))"
                    let holed = "POLYGON((0 -2,4 -2,4 2,0 2,0 -2),(1 -1,1 1,3 1,3 -1,1 -1))"
                    let difference first second = call "ST_Difference" [ geometry first; geometry second ]
                    for first, second, expected in
                        [ area, clip, holed
                          line, clip, "MULTILINESTRING((-2 0,1 0),(3 0,4 0),(5 0,6 0))"
                          mixed, line, $"GEOMETRYCOLLECTION({area},{point})"
                          clip, mixed, "GEOMETRYCOLLECTION EMPTY"
                          $"GEOMETRYCOLLECTION({area},{point})", point, area
                          $"GEOMETRYCOLLECTION({area},{distant},{point})", point, $"GEOMETRYCOLLECTION({distant},{area})" ] do
                        Expect.equal (call "ST_AsText" [ difference first second; axis ]) (VString expected) $"difference of {first} and {second}"

                    match difference mixed clip with
                    | VGeometry { Srid = 4326
                                  Shape = GGeometryCollection [ polygon;
                                                                 { Shape = GLineString [ (0.0, -2.0); (0.0, cut) ] };
                                                                 { Shape = GLineString [ (0.0, 5.0); (0.0, 6.0) ] } ] } ->
                        Expect.isLessThan (abs cut) 1e-10 "the first line stops at the original area"
                        Expect.equal (call "ST_AsText" [ VGeometry polygon; axis ]) (VString holed) "the mask opens a hole without restoring covered points or lines"
                    | actual -> failtestf "expected one polygon and two exterior lines, got %A" actual

                testCase "geographic polygon intersection follows the first shared ring"
                <| fun _ ->
                    let axis = VString "axis-order=long-lat"
                    let geometry wkt = call "ST_GeomFromText" [ VString wkt; VInt 4326L; axis ]
                    let split = "POLYGON((0 0,4 0,4 2,4 4,0 4,0 0))"
                    let plain = "POLYGON((4 0,6 0,6 4,4 4,4 0))"
                    let rotated = "POLYGON((4 2,4 4,0 4,0 0,4 0,4 2))"
                    let reversed = "POLYGON((0 0,0 4,4 4,4 2,4 0,0 0))"
                    let corner = "POLYGON((4 2,4 4,0 4,0 5,5 5,5 2,4 2))"
                    let partial = "POLYGON((4 1,6 1,6 3,4 3,4 1))"
                    let connected = "MULTIPOLYGON(((4 0,6 0,6 1.5,4 2,4 0)),((4 2,6 2.5,6 4,4 4,4 2)))"
                    let leftMulti = "MULTIPOLYGON(((0 0,4 0,4 2,4 4,0 4,0 0)),((8 0,12 0,12 2,12 4,8 4,8 0)))"
                    let rightMulti = "MULTIPOLYGON(((12 0,14 0,14 4,12 4,12 0)),((4 0,6 0,6 4,4 4,4 0)))"
                    let hole = "POLYGON((-1 -1,7 -1,7 6,-1 6,-1 -1),(0 0,0 4,4 4,4 2,4 0,0 0))"
                    let inner = "POLYGON((2 1,4 1,4 3,2 3,2 1))"
                    for first, second, expected in
                        [ split, plain, "LINESTRING(4 0,4 2,4 4)"
                          plain, split, "LINESTRING(4 4,4 0)"
                          rotated, plain, "MULTILINESTRING((4 2,4 4),(4 0,4 2))"
                          plain, rotated, "LINESTRING(4 4,4 0)"
                          reversed, plain, "LINESTRING(4 0,4 2,4 4)"
                          split, corner, "LINESTRING(4 2,4 4,0 4)"
                          corner, split, "LINESTRING(0 4,4 4,4 2)"
                          split, partial, "LINESTRING(4 1,4 2,4 3)"
                          partial, split, "LINESTRING(4 3,4 1)"
                          split, connected, "MULTILINESTRING((4 0,4 2),(4 2,4 4))"
                          connected, split, "MULTILINESTRING((4 0,4 2),(4 2,4 4))"
                          leftMulti, rightMulti, "MULTILINESTRING((4 0,4 2,4 4),(12 0,12 2,12 4))"
                          rightMulti, leftMulti, "MULTILINESTRING((12 4,12 0),(4 4,4 0))"
                          hole, inner, "LINESTRING(4 3,4 2,4 1)"
                          inner, hole, "LINESTRING(4 1,4 3)" ] do
                        let result = call "ST_Intersection" [ geometry first; geometry second ]
                        Expect.equal (call "ST_AsText" [ result; axis ]) (VString expected) $"intersection of {first} and {second}"

                testCase "geographic polygon shared edges follow MySQL at the clipping ring start"
                <| fun _ ->
                    let axis = VString "axis-order=long-lat"
                    let geometry wkt = call "ST_GeomFromText" [ VString wkt; VInt 4326L; axis ]
                    let equatorSource = "POLYGON((57 0,59 0,59 8,57 8,57 0))"
                    let meridianSource = "POLYGON((-22 -30,-18 -30,-18 -24,-22 -24,-22 -30))"
                    for source, clip, expected in
                        [ equatorSource, "POLYGON((58 0,56 0,56 -8,60 -8,60 0,58 0))", "MULTILINESTRING((57 0,58 0),(58 0,59 0))"
                          equatorSource, "POLYGON((56 0,56 -8,60 -8,60 0,58 0,56 0))", "LINESTRING(57 0,59 0)"
                          meridianSource, "POLYGON((-22 -26,-22 -28,-22 -31,-26 -31,-26 -23,-22 -23,-22 -26))", "MULTILINESTRING((-22 -24,-22 -26),(-22 -26,-22 -30))"
                          "POLYGON((134 0,138 0,138 7,134 7,134 0))", "POLYGON((137 0,136 0,135 0,133 0,133 -7,139 -7,139 0,137 0))", "LINESTRING(134 0,138 0)"
                          "POLYGON((-49 0,-48 0,-44 0,-44 7,-49 7,-49 0))", "POLYGON((-48 0,-50 0,-50 -6,-38 -6,-38 0,-48 0))", "MULTILINESTRING((-49 0,-48 0),(-48 0,-44 0))"
                          "POLYGON((-50 0,-45 0,-45 5,-50 5,-50 1,-50 0))", "POLYGON((-50 1,-50 11,-55 11,-55 -1,-50 -1,-50 1))", "MULTILINESTRING((-50 5,-50 1),(-50 1,-50 0))"
                          "POLYGON((4 3,4 1,6 1,6 3,4 3))", "POLYGON((4 2,4 4,0 4,0 0,4 0,4 2))", "LINESTRING(4 3,4 1)" ] do
                        let result = call "ST_Intersection" [ geometry source; geometry clip ]
                        Expect.equal (call "ST_AsText" [ result; axis ]) (VString expected) $"intersection of {source} and {clip}"

                testCase "geographic polygon difference starts clipped rings at the first crossing"
                <| fun _ ->
                    let axis = VString "axis-order=long-lat"
                    let geometry wkt = call "ST_GeomFromText" [ VString wkt; VInt 4326L; axis ]
                    let a = geometry "POLYGON((0 0,4 0,4 4,0 4,0 0))"
                    let b = geometry "POLYGON((2 5,6 5,6 1,2 1,2 5))"
                    let c = geometry "POLYGON((0 0,0.5 2,2 2.75,3.5 1.5,3.75 -0.75,2.5 -2.25,1 -2,0 0))"
                    let d = geometry "POLYGON((1.75 1.25,2.75 -0.25,4 0.875,3 2.5,1.75 1.25))"
                    for source, clip, (latitude, longitude), nextVertex in
                        [ a, b, (4.002446562605655, 1.999999982893048), (4.0, 0.0)
                          b, a, (1.0006135284248756, 4.0000017993443695), (1.0, 6.0)
                          c, d, (0.5227943245877492, 3.6086003250104874), (-0.25, 2.75) ] do
                        match call "ST_Difference" [ source; clip ] with
                        | VGeometry { Shape = GPolygon [ ((firstLat, firstLon) as start) :: next :: _ as ring ] } ->
                            Expect.isTrue (abs (firstLat - latitude) < 1e-10) "starting latitude matches MySQL"
                            Expect.isTrue (abs (firstLon - longitude) < 1e-10) "starting longitude matches MySQL"
                            Expect.equal next nextVertex "the ring follows the expected winding"
                            Expect.equal (List.last ring) start "the ring closes at the crossing"
                        | actual -> failtestf "expected one clipped ring, got %A" actual

                testCase "geographic polygon difference rounds Linux crossings like MySQL"
                <| fun _ ->
                    let axis = VString "axis-order=long-lat"
                    let geometry wkt = call "ST_GeomFromText" [ VString wkt; VInt 4326L; axis ]
                    let source = geometry "POLYGON((2.6 0.8,4.3 2.1,2.5 1.7,2.6 0.8))"
                    let clip = geometry "POLYGON((4.2 -0.4,3.6 2.5,0.7 1.2,4.2 -0.4))"
                    let result = call "ST_Difference" [ source; clip ]
                    Expect.equal (call "ST_IsValid" [ result ]) (VInt 1L) "the clipped ring is valid"

                    if TestSupport.usesLinuxGeographicOracle then
                        let expected = "POLYGON((3.709962863325782 1.9691077543159308,3.767147834832065 1.6928406656768045,4.3 2.1,3.709962863325782 1.9691077543159308))"
                        Expect.equal (call "ST_AsText" [ result; axis ]) (VString expected) "the crossing has the oracle's exact coordinates"

                testCase "geographic polygon difference orders split rings by their starting crossings"
                <| fun _ ->
                    let axis = VString "axis-order=long-lat"
                    let geometry wkt = call "ST_GeomFromText" [ VString wkt; VInt 4326L; axis ]
                    let strip = geometry "POLYGON((1 5,3 5,3 -1,1 -1,1 5))"
                    let box = geometry "POLYGON((0 0,4 0,4 4,0 4,0 0))"
                    match call "ST_Difference" [ strip; box ] with
                    | VGeometry { Shape = GMultiPolygon [ [ south ]; [ north ] ] } ->
                        Expect.equal (List.head south) (0.0, 3.0) "MySQL emits the southern ring first"
                        let latitude, longitude = List.head north
                        Expect.isTrue (abs (latitude - 4.001834869621155) < 1e-10) "the northern ring starts at its crossing"
                        Expect.isTrue (abs (longitude - 3.0000000000012284) < 1e-10) "the crossing is on the eastern edge"
                    | actual -> failtestf "expected two clipped rings, got %A" actual

                testCase "geographic polygon difference follows the spatial partition for many sections"
                <| fun _ ->
                    let boundary x y =
                        let notch index = float (index % 2) * 0.25
                        let ring =
                            [ for index in 0 .. 7 do yield y + notch index, x + float index
                              for index in 0 .. 7 do yield y + float index, x + 8.0 - notch index
                              for index in 0 .. 7 do yield y + 8.0 - notch index, x + 8.0 - float index
                              for index in 0 .. 7 do yield y + 8.0 - float index, x + notch index ]
                        VGeometry { Srid = 4326; Shape = GPolygon [ ring @ [ List.head ring ] ] }
                    let source = boundary 0.0 0.0
                    let clip = boundary 2.5 -2.25
                    match call "ST_Difference" [ source; clip ] with
                    | VGeometry { Shape = GPolygon [ (latitude, longitude) :: _ ] } ->
                        Expect.isTrue (abs (latitude - 0.1500018286452206) < 1e-10) "the partition picks the southern crossing"
                        Expect.isTrue (abs (longitude - 2.5999938217929484) < 1e-10) "the crossing longitude matches MySQL"
                    | actual -> failtestf "expected one clipped ring, got %A" actual

                testCase "geographic polygon difference walks touches on a retained exterior"
                <| fun _ ->
                    let axis = VString "axis-order=long-lat"
                    let geometry wkt = call "ST_GeomFromText" [ VString wkt; VInt 4326L; axis ]
                    let source = "POLYGON((0 0,4 0,4 1,4 3,4 4,0 4,0 0))"
                    let rotated = "POLYGON((4 1,4 3,4 4,0 4,0 0,4 0,4 1))"
                    let above = "POLYGON((4 2,8 2,8 6,4 6,4 2))"
                    let simple = "POLYGON((4 0,4 4,0 4,0 0,4 0))"
                    for left, right, expected in
                        [ source, "POLYGON((4 0,8 0,8 4,4 4,4 0))", "POLYGON((4 4,0 4,0 0,4 0,4 4))"
                          source, "POLYGON((4 1.5,8 1.5,8 2.5,4 2.5,4 1.5))", simple
                          rotated, "POLYGON((4 -2,8 -2,8 2,4 2,4 -2))", simple
                          source, above, "POLYGON((4 4,0 4,0 0,4 0,4 1,4 2,4 4))"
                          source, "POLYGON((4 4,8 4,8 8,4 8,4 4))", "POLYGON((4 4,0 4,0 0,4 0,4 1,4 3,4 4))" ] do
                        let result = call "ST_Difference" [ geometry left; geometry right ]
                        Expect.equal (call "ST_AsText" [ result; axis ]) (VString expected) "the retained ring follows MySQL's contact turns"

                testCase "geographic polygon difference separates rings at inward contacts"
                <| fun _ ->
                    let axis = VString "axis-order=long-lat"
                    let geometry wkt = call "ST_GeomFromText" [ VString wkt; VInt 4326L; axis ]
                    let source = geometry "POLYGON((0 0,4 0,4 1,4 3,4 4,0 4,0 0))"
                    for clip, expected in
                        [ "POLYGON((4 2,2 3,2 1,4 2))",
                          "POLYGON((4 0,4 4,0 4,0 0,4 0),(4 2,2 1,2 3,4 2))"
                          "MULTIPOLYGON(((4 1,3 1.4,3 0.6,4 1)),((4 3,3 3.4,3 2.6,4 3)))",
                          "POLYGON((4 0,4 4,0 4,0 0,4 0),(4 1,3 0.6,3 1.4,4 1),(4 3,3 2.6,3 3.4,4 3))"
                          "MULTIPOLYGON(((4 0.5,4 1.5,3 1.5,3 0.5,4 0.5)),((4 3,3 3.4,3 2.6,4 3)))",
                          "POLYGON((4 1.5,4 4,0 4,0 0,4 0,4 0.5,3 0.5,3 1.5,4 1.5),(4 3,3 2.6,3 3.4,4 3))"
                          "POLYGON((0 1.5,4 1.5,4 2.5,0 2.5,0 1.5))",
                          "MULTIPOLYGON(((0 2.5,4 2.5,4 4,0 4,0 2.5)),((0 1.5,0 0,4 0,4 1,4 1.5,0 1.5)))" ] do
                        let result = call "ST_Difference" [ source; geometry clip ]
                        Expect.equal (call "ST_IsValid" [ result ]) (VInt 1L) "inward contacts produce valid rings"
                        Expect.equal (call "ST_AsText" [ result; axis ]) (VString expected) "the rings follow MySQL's traversal"

                testCase "geographic polygon crossings retain separately rounded contacts"
                <| fun _ ->
                    let axis = VString "axis-order=long-lat"
                    let geometry wkt = call "ST_GeomFromText" [ VString wkt; VInt 4326L; axis ]
                    let left = geometry "POLYGON((-60 34,-56 34,-56 39,-60 39,-60 34))"
                    let right = geometry "POLYGON((-58 36,-54 36,-54 40,-58 40,-58 36))"
                    let intersection = call "ST_Intersection" [ left; right ]
                    let hasVertex expectedLatitude expectedLongitude =
                        List.exists (fun (latitude, longitude) ->
                            abs (latitude - expectedLatitude) < 1e-10
                            && abs (longitude - expectedLongitude) < 1e-10)

                    match intersection with
                    | VGeometry { Shape = GGeometryCollection [ { Shape = GMultiPoint points }; { Shape = GPolygon [ ring ] } ] } ->
                        Expect.hasLength points 2 "both independently rounded contacts survive"
                        Expect.isTrue (hasVertex 36.01667724411631 -55.99999999084024 points) "the original turn is a point"
                        Expect.isTrue (hasVertex 36.01667724411631 -56.00000000915976 ring) "the reversed turn is on the ring"
                    | actual -> failtestf "expected two geographic contacts and a polygon, got %A" actual

                    match call "ST_Difference" [ left; right ] with
                    | VGeometry { Shape = GPolygon [ ring ] } ->
                        Expect.isTrue (hasVertex 36.01667724411631 -55.99999999084024 ring) "difference reverses only its clipping ring"
                    | actual -> failtestf "expected a geographic difference polygon, got %A" actual

                    let left = geometry "POLYGON((-31 -20,-27 -20,-27 -15,-31 -15,-31 -20))"
                    let right = geometry "POLYGON((-29 -18,-25 -18,-25 -14,-29 -14,-29 -18))"
                    match call "ST_SymDifference" [ left; right ] with
                    | VGeometry { Shape = GMultiPolygon [ [ first ]; [ second ] ] } ->
                        let hasCorner latitude longitude = hasVertex latitude longitude first || hasVertex latitude longitude second
                        Expect.isTrue (hasCorner -20.0 -31.0) "the left exterior survives"
                        Expect.isTrue (hasCorner -14.0 -25.0) "the right exterior survives"
                    | actual -> failtestf "expected two geographic symmetric difference polygons, got %A" actual

                testCase "geographic polygon union keeps rounded shared endpoints out of the interior"
                <| fun _ ->
                    let axis = VString "axis-order=long-lat"
                    let geometry wkt = call "ST_GeomFromText" [ VString wkt; VInt 4326L; axis ]
                    let a =
                        geometry "POLYGON((-174.950936486117 -71.792240468218,-171.950936486117 -71.692240468218,-172.550936486117 -68.792240468218,-175.450936486117 -70.092240468218,-174.950936486117 -71.792240468218))"
                    let b =
                        geometry "POLYGON((-173.550936486117 -70.492240468218,-170.950936486117 -71.942240468218,-171.850936486117 -69.192240468218,-173.650936486117 -69.592240468218,-173.550936486117 -70.492240468218))"
                    let ab = call "ST_Difference" [ a; b ]
                    let ba = call "ST_Difference" [ b; a ]

                    for first, second in [ ab, ba; ba, ab ] do
                        let union = call "ST_Union" [ first; second ]
                        Expect.equal (call "ST_IsValid" [ union ]) (VInt 1L) "the lobes meet at valid shared endpoints"
                        match union with
                        | VGeometry { Srid = 4326; Shape = GMultiPolygon [ [ _ ]; [ _ ] ] } ->
                            match call "ST_Area" [ union ] with
                            | VDouble value ->
                                Expect.isTrue (abs (value - 28938118985.0) <= 1.0) "both geodesic lobes match MySQL's area"
                            | value -> failtestf "expected a geographic area, got %A" value
                        | value -> failtestf "expected two geographic lobes, got %A" value

                testCase "geographic polygon unions dissolve intersecting boundaries"
                <| fun _ ->
                    let axis = VString "axis-order=long-lat"
                    let geometry wkt = call "ST_GeomFromText" [ VString wkt; VInt 4326L; axis ]
                    let first = "POLYGON((0 0,4 0,4 4,0 4,0 0))"
                    let second = "POLYGON((2 2,6 2,6 6,2 6,2 2))"
                    let expected =
                        [ 4.002446562605655, 1.999999982893048; 4.0, 0.0; 0.0, 0.0; 0.0, 4.0
                          2.001226301164059, 3.999999999966283; 2.0, 6.0; 6.0, 6.0; 6.0, 2.0 ]
                    let checkRing (expected: (float * float) list) ring =
                        Expect.equal (List.last ring) (List.head ring) "the union closes its exterior ring"
                        let vertices = List.take (ring.Length - 1) ring
                        Expect.equal vertices.Length expected.Length "only the exterior geodesic pieces remain"
                        let matches start =
                            let rotated = List.skip start vertices @ List.take start vertices
                            List.forall2 (fun (lat1, lon1) (lat2, lon2) ->
                                abs (lat1 - lat2) <= 1e-8 && abs (lon1 - lon2) <= 1e-8) expected rotated
                        Expect.isTrue (List.exists matches [ 0 .. vertices.Length - 1 ]) "the geodesic vertices match MySQL"
                    let union left right = call "ST_Union" [ geometry left; geometry right ]
                    for left, right in [ first, second; second, first ] do
                        match union left right with
                        | VGeometry { Srid = 4326; Shape = GPolygon [ ring ] } -> checkRing expected ring
                        | value -> failtestf "expected one dissolved polygon, got %A" value

                    let collection = $"GEOMETRYCOLLECTION({first},{second})"
                    match union collection "POINT(9 9)" with
                    | VGeometry { Srid = 4326
                                  Shape = GGeometryCollection [ { Shape = GPolygon [ ring ] }; { Shape = GPoint(9.0, 9.0) } ] } ->
                        checkRing expected ring
                    | value -> failtestf "expected a dissolved area and one exterior point, got %A" value
                    match union "POINT(3 3)" collection with
                    | VGeometry { Srid = 4326; Shape = GPolygon [ ring ] } -> checkRing expected ring
                    | value -> failtestf "expected the dissolved area to absorb the interior point, got %A" value

                    let mixed = $"GEOMETRYCOLLECTION({first},{second},LINESTRING(-2 0,8 0),POINT(-1 0),POINT(9 9))"
                    match union mixed "POINT(3 3)" with
                    | VGeometry { Shape = GGeometryCollection [ area; left; right; point ] } ->
                        match area.Shape with
                        | GPolygon [ ring ] -> checkRing expected ring
                        | shape -> failtestf "expected one dissolved area, got %A" shape
                        Expect.equal
                            [ left.Shape; right.Shape; point.Shape ]
                            [ GLineString [ 0.0, -2.0; 0.0, 0.0 ]; GLineString [ 0.0, 4.0; 0.0, 8.0 ]; GPoint(9.0, 9.0) ]
                            "the union keeps the exterior lines and drops covered points"
                    | value -> failtestf "expected an area, two exterior lines, and one point, got %A" value

                    let triple = $"GEOMETRYCOLLECTION({first},{second},POLYGON((1 3,5 3,5 7,1 7,1 3)))"
                    match union triple "POINT(3 3)" with
                    | VGeometry { Shape = GPolygon [ ring ] } ->
                        checkRing
                            [ 4.00183485610902, 0.9999999999998879; 4.0, 0.0; 0.0, 0.0; 0.0, 4.0
                              2.001226301164059, 3.999999999966283; 2.0, 6.0; 6.0, 6.0
                              6.002741046218122, 5.000000000001029; 7.0, 5.0; 7.0, 1.0 ] ring
                    | value -> failtestf "expected the three member areas to dissolve, got %A" value

                    let shell = "POLYGON((0 0,8 0,8 8,0 8,0 0),(2 2,6 2,6 6,2 6,2 2))"
                    match union shell "POLYGON((2 2,6 2,6 6,2 6,2 2))" with
                    | VGeometry { Shape = GPolygon [ ring ] } ->
                        checkRing [ 0.0, 0.0; 0.0, 8.0; 8.0, 8.0; 8.0, 0.0 ] ring
                    | value -> failtestf "expected the shared interior ring to disappear, got %A" value
                    match union shell "POLYGON((3 3,5 3,5 5,3 5,3 3))" with
                    | VGeometry { Shape = GMultiPolygon [ [ _; _ ]; [ island ] ] } ->
                        checkRing [ 3.0, 3.0; 3.0, 5.0; 5.0, 5.0; 5.0, 3.0 ] island
                    | value -> failtestf "expected the hole and its separate island to survive, got %A" value

                testCase "geographic line and area overlays retain boundary pieces and source order"
                <| fun _ ->
                    let axis = VString "axis-order=long-lat"
                    let geometry srid wkt = call "ST_GeomFromText" [ VString wkt; VInt srid; axis ]
                    let box = "POLYGON((0 -2,4 -2,4 2,0 2,0 -2))"
                    let patch = "POLYGON((0 -4,8 -4,8 4,0 4,0 -4),(2 -1,6 -1,6 1,2 1,2 -1))"
                    let line = "LINESTRING(-1 0,0 0,4 0,5 0)"
                    let holeLine = "LINESTRING(-1 0,0 0,2 0,6 0,8 0,9 0)"
                    let disjoint = "MULTIPOLYGON(((0 -2,2 -2,2 2,0 2,0 -2)),((4 -2,6 -2,6 2,4 2,4 -2)))"
                    for name, left, right, expected in
                        [ "ST_Intersection", line, box, "LINESTRING(0 0,4 0)"
                          "ST_Intersection", box, "LINESTRING(5 0,4 0,0 0,-1 0)", "LINESTRING(4 0,0 0)"
                          "ST_Intersection", "LINESTRING(0 -3,0 3)", box, "LINESTRING(0 -2,0 2)"
                          "ST_Intersection", "MULTILINESTRING((-2 0,0 0,-2 1),(6 0,4 0,6 1))", box, "GEOMETRYCOLLECTION(POINT(0 0),POINT(4 0))"
                          "ST_Intersection", "LINESTRING(2 0,2 0)", box, "LINESTRING(2 0,2 0)"
                          "ST_Intersection", patch, holeLine, "GEOMETRYCOLLECTION(LINESTRING(0 0,2 0),LINESTRING(6 0,8 0))"
                          "ST_Difference", holeLine, patch, "MULTILINESTRING((-1 0,0 0),(2 0,6 0),(8 0,9 0))"
                          "ST_Difference", "LINESTRING(-2 0,0 0,-2 1)", box, "LINESTRING(-2 0,0 0,-2 1)"
                          "ST_Difference", box, line, box
                          "ST_Union", box, line, "GEOMETRYCOLLECTION(POLYGON((0 -2,4 -2,4 2,0 2,0 -2)),LINESTRING(-1 0,0 0),LINESTRING(4 0,5 0))"
                          "ST_SymDifference", disjoint, "LINESTRING(-1 0,0 0,2 0,4 0,6 0,7 0)",
                          "GEOMETRYCOLLECTION(MULTIPOLYGON(((0 -2,2 -2,2 2,0 2,0 -2)),((4 -2,6 -2,6 2,4 2,4 -2))),LINESTRING(-1 0,0 0),LINESTRING(2 0,4 0),LINESTRING(6 0,7 0))" ] do
                        let result = call name [ geometry 4326L left; geometry 4326L right ]
                        Expect.equal (call "ST_SRID" [ result ]) (VInt 4326L) "the clipped shape retains its SRID"
                        Expect.equal (call "ST_AsText" [ result; axis ]) (VString expected) $"{name} of {left} and {right}"

                    for srid in [ 4326L; 4258L; 4267L ] do
                        let area = "POLYGON((178 -2,-178 -2,-178 2,178 2,178 -2))"
                        let clipped = call "ST_Intersection" [ geometry srid area; geometry srid "LINESTRING(175 0,-175 0)" ]
                        match clipped with
                        | VGeometry { Srid = outputSrid; Shape = GLineString [ (lat1, lon1); (lat2, lon2) ] } ->
                            Expect.equal outputSrid (int srid) "the antimeridian result uses the original ellipsoid"
                            Expect.isLessThan (abs lat1 + abs lat2) 1e-10 "the clipped segment stays on the equator"
                            Expect.isLessThan (abs (lon1 - 178.0) + abs (lon2 + 178.0)) 1e-10 "the directed crossings straddle the antimeridian"
                        | actual -> failtestf "expected one antimeridian fragment, got %A" actual

                    let slopingLine = "LINESTRING(-137.81184633133 -9.99508270535,-137.97402002137 -10.35420722795,-137.90790118027 -11.02987053069)"
                    let levelEdge = "POLYGON((-138.51046412597 -11.69818635654,-137.61835190465 -11.69818635654,-137.61835190465 -10.45082847467,-138.51046412597 -10.45082847467,-138.51046412597 -11.69818635654))"
                    let clipped = call "ST_Intersection" [ geometry 4326L slopingLine; geometry 4326L levelEdge ]
                    match clipped with
                    | VGeometry { Shape = GGeometryCollection [ { Shape = GLineString [ (cutLatitude, _); _ ] }; { Shape = GPoint(contactLatitude, _) } ] } ->
                        Expect.isLessThan (abs (cutLatitude - (-10.451124605106873))) 1e-10 "the line starts at the reversed edge's turn"
                        Expect.isLessThan (abs (contactLatitude - (-10.451124603634351))) 1e-10 "the point uses the forward edge's turn"
                    | actual -> failtestf "expected a line and a separate point, got %A" actual

                    let nearHole = "POLYGON((0 40,4 40,4 44,0 44,0 40),(1 41,1 43,3 43,3 41,1 41))"
                    let shortFragment = call "ST_Intersection" [ geometry 4326L nearHole; geometry 4326L "LINESTRING(2.99999 41,2.99999 43)" ]
                    match shortFragment with
                    | VGeometry { Shape = GGeometryCollection [ { Shape = GLineString [ (startLatitude, _); (cutLatitude, _) ] }; { Shape = GPoint(contactLatitude, _) } ] } ->
                        Expect.equal startLatitude 41.0 "the line starts at its original endpoint"
                        Expect.isLessThan (abs (cutLatitude - 41.000000118570696)) 1e-10 "a sub-centimetre crossing survives inverse-distance rounding"
                        Expect.isLessThan (abs (contactLatitude - 41.00000008675716)) 1e-10 "the separate point lies beside the short fragment"
                    | actual -> failtestf "expected the tiny clipped line and point, got %A" actual

                    let nearCorner = "POLYGON((0 0,0 4,4 4,4 0,0 0))"
                    let cornerLine = "LINESTRING(-0.01 0.010001,0.010001 -0.01)"
                    for first, second in [ cornerLine, nearCorner; nearCorner, cornerLine ] do
                        let result = call "ST_Intersection" [ geometry 4326L first; geometry 4326L second ]
                        match result with
                        | VGeometry { Shape = GLineString [ (cutLatitude, cutLongitude); (endLatitude, endLongitude) ] } ->
                            Expect.isLessThan (abs (cutLatitude - 0.0000010557728948424692)) 1e-12 "the proper turn starts the fragment"
                            Expect.isLessThan (abs cutLongitude) 1e-12 "the fragment starts at the western edge"
                            Expect.equal (endLatitude, endLongitude) (-0.01, 0.010001) "the fragment follows the source direction"
                        | actual -> failtestf "expected the corner turn to retain a line fragment, got %A" actual

                    let outside = geometry 4326L "LINESTRING(-1 0.00001,5 0.00001)"
                    let firstInside = geometry 4326L "LINESTRING(2 0.00001,5 0.00001)"
                    let smallerArea = geometry 4326L "POLYGON((0 0,0 3,3 3,3 0,0 0))"
                    let result = call "ST_Intersection" [ outside; geometry 4326L nearCorner ]
                    Expect.equal (call "ST_IsEmpty" [ result ]) (VInt 1L) "a turn-free line starts outside"
                    Expect.equal (call "ST_Intersection" [ firstInside; smallerArea ]) firstInside "a turn-free line starts inside"

                testCase "geographic overlays retain rounded polar hole vertices"
                <| fun _ ->
                    let geometry wkt = call "ST_GeomFromText" [ VString wkt; VInt 4326L ]
                    let area = geometry "POLYGON((85 0,85 4,89 4,89 0,85 0),(86 1,88 1,88 3,86 3,86 1))"
                    let overlay name first second = call "ST_AsText" [ call name [ first; second ] ]
                    let intersection =
                        if TestSupport.usesLinuxGeographicOracle then
                            VString "GEOMETRYCOLLECTION(POINT(88 1.00001),POINT(86 1))"
                        else VString "POINT(86 1)"

                    for wkt in [ "LINESTRING(86 1.00001,88 1.00001)"; "LINESTRING(88 1.00001,86 1.00001)" ] do
                        let line = geometry wkt
                        Expect.equal (overlay "ST_Intersection" line area) intersection wkt
                        Expect.equal (overlay "ST_Intersection" area line) intersection wkt
                        Expect.equal (overlay "ST_Difference" line area) (VString wkt) wkt

                    for wkt, clipped, remaining in
                        [ "LINESTRING(86 2.99999,88 2.99999)", "LINESTRING(86 2.99999,86 3)", "LINESTRING(86 3,88 2.99999)"
                          "LINESTRING(88 2.99999,86 2.99999)", "LINESTRING(86 3,86 2.99999)", "LINESTRING(88 2.99999,86 3)" ] do
                        let line = geometry wkt
                        Expect.equal (overlay "ST_Intersection" line area) (VString clipped) wkt
                        Expect.equal (overlay "ST_Difference" line area) (VString remaining) wkt

                testCase "geographic overlay cuts with rounded distances stay between source endpoints"
                <| fun _ ->
                    let geometry wkt = call "ST_GeomFromText" [ VString wkt; VInt 4326L ]
                    let line = geometry "LINESTRING(-37 1.00001,-39 1.00001)"
                    let area = geometry "POLYGON((-40 0,-40 4,-36 4,-36 0,-40 0),(-39 1,-37 1,-37 3,-39 3,-39 1))"
                    match call "ST_Intersection" [ line; area ] with
                    | VGeometry { Shape = GGeometryCollection [ { Shape = GLineString [ start; (cutLatitude, _) ] }; { Shape = GPoint(contactLatitude, _) } ] } ->
                        Expect.equal start (-37.0, 1.00001) "the fragment starts at the original vertex"
                        Expect.isLessThan (abs (cutLatitude - (-37.00000012297912))) 1e-10 "the clip turn ends the fragment"
                        Expect.isLessThan (abs (contactLatitude - (-37.000000084254474))) 1e-10 "the point turn stays separate"
                    | actual -> failtestf "expected a short clipped line and a separate point, got %A" actual

                testCase "geographic overlays discard crossings behind rounded edge endpoints"
                <| fun _ ->
                    let geometry wkt = call "ST_GeomFromText" [ VString wkt; VInt 4326L ]
                    let line = geometry "LINESTRING(-81.70419159788311 -22.15504833410748,-84.74277272031811 -22.15504833410748)"
                    let area = geometry "POLYGON((-86.2620632815356 -24.67064096505088,-86.2620632815356 -21.31651612379302,-80.18490103666562 -21.31651612379302,-80.18490103666562 -24.67064096505088,-86.2620632815356 -24.67064096505088),(-84.74277272031811 -23.83210975473642,-81.70419159788311 -23.83210975473642,-81.70419159788311 -22.15504733410748,-84.74277272031811 -22.15504733410748,-84.74277272031811 -23.83210975473642))"
                    let overlay name = call name [ line; area ]
                    Expect.equal (call "ST_IsEmpty" [ overlay "ST_Difference" ]) (VInt 1L) "the difference drops the line"
                    match overlay "ST_Intersection" with
                    | VGeometry { Shape = GGeometryCollection [ clipped; { Shape = GPoint(latitude, longitude) } ] } ->
                        Expect.equal (VGeometry clipped) line "the linear pass retains the original line"
                        Expect.isLessThan (abs (latitude - (-81.70419159998167))) 1e-10 "the point pass still reports a turn"
                        Expect.isLessThan (abs (longitude - (-22.155048334107008))) 1e-10 "the contact longitude matches"
                    | actual -> failtestf "expected the full line and a point, got %A" actual

                testCase "geographic overlays retain a line beyond a rounded hole corner"
                <| fun _ ->
                    let geometry wkt = call "ST_GeomFromText" [ VString wkt; VInt 4326L ]
                    let area = geometry "POLYGON((-9 -2,-9 1,-6 1,-6 -2,-9 -2),(-8 -1,-7 -1,-7 0,-8 0,-8 -1))"
                    for first, last in [ -7, -8; -8, -7 ] do
                        let line = geometry $"LINESTRING({first} 0.0000001,{last} 0.0000001)"
                        Expect.equal (call "ST_Intersection" [ line; area ]) line "intersection retains the whole line"
                        Expect.equal (call "ST_Intersection" [ area; line ]) line "operand order preserves the line"
                        let difference = call "ST_Difference" [ line; area ]
                        Expect.equal (call "ST_IsEmpty" [ difference ]) (VInt 1L) "the polygon covers the whole line"

                testCase "geographic intersections report rounded source endpoints as isolated points"
                <| fun _ ->
                    let geometry wkt = call "ST_GeomFromText" [ VString wkt; VInt 4326L ]
                    let area =
                        geometry (
                            "POLYGON((79.32988764595470 -148.61759354182291,79.32988764595470 -143.72031461546149,85.11508517319146 -143.72031461546149,85.11508517319146 -148.61759354182291,79.32988764595470 -148.61759354182291),"
                            + "(80.77618702776390 -147.39327381023256,83.66878579138226 -147.39327381023256,83.66878579138226 -144.94463434705185,80.77618702776390 -144.94463434705185,80.77618702776390 -147.39327381023256))")
                    let line = geometry "LINESTRING(80.77618702776390 -147.39327281023256,83.66878579138226 -147.39327281023256)"
                    let expected = geometry "GEOMETRYCOLLECTION(POINT(83.66878579138226 -147.39327281023256),POINT(80.77618702776390 -147.39327381023256))"
                    Expect.equal (call "ST_Intersection" [ line; area ]) expected "the source endpoint precedes the polygon vertex"

                testCase "geographic intersections retain a rounded contact at the far source endpoint"
                <| fun _ ->
                    let geometry wkt = call "ST_GeomFromText" [ VString wkt; VInt 4326L ]
                    let area =
                        geometry (
                            "POLYGON((77.18650874404889 -80.37097342541750,77.18650874404889 -75.92161154998936,79.99686211084318 -75.92161154998936,79.99686211084318 -80.37097342541750,77.18650874404889 -80.37097342541750),"
                            + "(77.88909708574747 -79.25863295656046,79.29427376914461 -79.25863295656046,79.29427376914461 -77.03395201884641,77.88909708574747 -77.03395201884641,77.88909708574747 -79.25863295656046))")
                    let first = "77.88909708574747 -79.25863195656046"
                    let last = "79.29427376914461 -79.25863195656046"
                    let expected = geometry $"GEOMETRYCOLLECTION(POINT({last}),POINT(77.88909708574747 -79.25863295656046))"
                    for start, endpoint in [ first, last; last, first ] do
                        let line = geometry $"LINESTRING({start},{endpoint})"
                        for left, right in [ line, area; area, line ] do
                            Expect.equal (call "ST_Intersection" [ left; right ]) expected "both endpoint contacts survive"

                testCase "geographic intersections distinguish isolated contacts beside polar clips"
                <| fun _ ->
                    let geometry wkt = call "ST_GeomFromText" [ VString wkt; VInt 4326L ]
                    let cases =
                        [ ("isolated contact",
                           "POLYGON((83.06209153207453 -64.39370170820037,83.06209153207453 -57.59079606119798,88.12023312469321 -57.59079606119798,88.12023312469321 -64.39370170820037,83.06209153207453 -64.39370170820037),"
                           + "(84.32662693022920 -62.69297529644977,86.85569772653855 -62.69297529644977,86.85569772653855 -59.29152247294859,84.32662693022920 -59.29152247294859,84.32662693022920 -62.69297529644977))",
                           "84.32662693022920 -59.29153247294859", "86.85569772653855 -59.29153247294859",
                           (84.3266269302292, -59.291532472948596), (84.32662695944535, -59.29153247294862),
                           Some(84.32662695943998, -59.29153247294866))
                          ("covered contact",
                           "POLYGON((71.36458508035899 137.22952079468419,71.36458508035899 142.43620033540626,75.01453266994191 142.43620033540626,75.01453266994191 137.22952079468419,71.36458508035899 137.22952079468419),"
                           + "(72.27707197775472 138.53119067986469,74.10204577254619 138.53119067986469,74.10204577254619 141.13453045022575,72.27707197775472 141.13453045022575,72.27707197775472 138.53119067986469))",
                           "72.27707197775472 138.53120067986470", "74.10204577254619 138.53120067986470",
                           (72.27707197775472, 138.5312006798647), (72.27707204368281, 138.53120067986399), None) ]
                    let expectCoordinate label (latitude, longitude) (expectedLatitude, expectedLongitude) =
                        Expect.isLessThan (abs (latitude - expectedLatitude)) 1e-10 (label + " latitude")
                        Expect.isLessThan (abs (longitude - expectedLongitude)) 1e-10 (label + " longitude")
                    for label, polygon, first, last, sourcePoint, cut, contact in cases do
                        let area = geometry polygon
                        for start, endpoint, reversed in [ first, last, false; last, first, true ] do
                            let line = geometry $"LINESTRING({start},{endpoint})"
                            for left, right in [ line, area; area, line ] do
                                let checkClip a b =
                                    let original, crossing = if reversed then b, a else a, b
                                    expectCoordinate label original sourcePoint
                                    expectCoordinate label crossing cut
                                match contact, call "ST_Intersection" [ left; right ] with
                                | None, VGeometry { Shape = GLineString [ a; b ] } -> checkClip a b
                                | Some expected, VGeometry { Shape = GGeometryCollection [ { Shape = GLineString [ a; b ] }; { Shape = GPoint(latitude, longitude) } ] } ->
                                    checkClip a b
                                    expectCoordinate label (latitude, longitude) expected
                                | _, actual -> failtestf "%s returned %A" label actual

                testCase "geographic intersections subtract clipped lines using the solver coordinates"
                <| fun _ ->
                    let geometry wkt = call "ST_GeomFromText" [ VString wkt; VInt 4326L ]
                    let area =
                        geometry (
                            "POLYGON((-74.72754707448667 5.01452041609839,-74.72754707448667 8.76790864859917,-72.59364704386911 8.76790864859917,-72.59364704386911 5.01452041609839,-74.72754707448667 5.01452041609839),"
                            + "(-74.19407206683228 5.95286747422359,-73.12712205152350 5.95286747422359,-73.12712205152350 7.82956159047398,-74.19407206683228 7.82956159047398,-74.19407206683228 5.95286747422359))")
                    let first = "-74.19407206683228 7.82955159047398"
                    let last = "-73.12712205152350 7.82955159047398"
                    for start, endpoint, reversed in [ first, last, false; last, first, true ] do
                        let line = geometry $"LINESTRING({start},{endpoint})"
                        for left, right in [ line, area; area, line ] do
                            match call "ST_Intersection" [ left; right ] with
                            | VGeometry { Shape = GLineString [ firstPoint; lastPoint ] } ->
                                let cut, original = if reversed then lastPoint, firstPoint else firstPoint, lastPoint
                                Expect.equal original (-73.12712205152350, 7.82955159047398) "the fragment retains the original endpoint"
                                Expect.isLessThan (abs (fst cut - (-73.12712209704166))) 1e-10 "the clip turn bounds the fragment"
                            | actual -> failtestf "expected only the clipped fragment, got %A" actual

                    let diagonalArea =
                        geometry (
                            "POLYGON((25.70702653967264 -144.23433043933093,25.70702653967264 -140.91907927719492,28.85891479529723 -140.91907927719492,28.85891479529723 -144.23433043933093,25.70702653967264 -144.23433043933093),"
                            + "(26.49499860357879 -143.40551764879694,28.07094273139109 -143.40551764879694,28.07094273139109 -141.74789206772894,26.49499860357879 -141.74789206772894,26.49499860357879 -143.40551764879694))")
                    let diagonal = geometry "LINESTRING(23.28939821659709 -140.08669568921005,28.37331764709052 -143.22688466142355)"
                    match call "ST_Intersection" [ diagonal; diagonalArea ] with
                    | VGeometry { Shape = GGeometryCollection [ { Shape = GLineString _ }; { Shape = GLineString _ }; { Shape = GPoint _ }; { Shape = GPoint _ }; { Shape = GPoint(latitude, _) } ] } ->
                        Expect.isLessThan (abs (latitude - 26.49636018772874)) 1e-10 "the last contact stays separate from the clipped line"
                    | actual -> failtestf "expected two lines and three separate points, got %A" actual

                testCase "geographic MBR predicates use geodesic, circular and degenerate bounds"
                <| fun _ ->
                    let axis = VString "axis-order=long-lat"
                    let geometry wkt = call "ST_GeomFromText" [ VString wkt; VInt 4326L; axis ]
                    let seam = "POLYGON((170 -5,-170 -5,-170 5,170 5,170 -5))"
                    let parallelPoints = "MULTIPOINT(-10 10,10 10)"
                    for first, second, contains, within, intersects in
                        [ seam, "POINT(-179 0)", 1L, 0L, 1L
                          seam, "POINT(0 0)", 0L, 0L, 0L
                          seam, "POINT(170 0)", 0L, 0L, 1L
                          seam, "POINT(-170 5)", 0L, 0L, 0L
                          seam, "POLYGON((-170 -1,-160 -1,-160 1,-170 1,-170 -1))", 0L, 0L, 0L
                          "POINT(179 0)", seam, 0L, 1L, 1L
                          "LINESTRING(-60 70,60 70)", "POINT(0 75)", 1L, 0L, 1L
                          "LINESTRING(-60 -70,60 -70)", "POINT(0 -75)", 1L, 0L, 1L
                          "LINESTRING(2 0,2 4)", "POINT(2 2)", 1L, 0L, 1L
                          "LINESTRING(2 0,2 4)", "POINT(2 0)", 0L, 0L, 1L
                          "LINESTRING(175 0,-175 0)", "LINESTRING(177 0,-177 0)", 1L, 0L, 1L
                          "LINESTRING(175 0,-175 0)", "POINT(-175 0)", 0L, 0L, 0L
                          parallelPoints, "POINT(0 10)", 0L, 0L, 1L
                          parallelPoints, parallelPoints, 1L, 1L, 1L
                          "POLYGON((0 80,120 80,-120 80,0 80))", "POINT(0 90)", 1L, 0L, 1L
                          "MULTIPOINT(-175 -1,-65 1,45 -1,125 1)", "POINT(0 0)", 1L, 0L, 1L
                          "GEOMETRYCOLLECTION(POINT(-175 -1),POINT(-65 1),POINT(45 -1),POINT(125 1))", "POINT(0 0)", 0L, 0L, 0L ] do
                        let args = [ geometry first; geometry second ]
                        for name, expected in [ "MBRContains", contains; "MBRWithin", within; "MBRIntersects", intersects ] do
                            Expect.equal (call name args) (VInt expected) $"{name} of {first} and {second}"

                    let empty = geometry "GEOMETRYCOLLECTION EMPTY"
                    Expect.equal (call "MBRIntersects" [ empty; geometry seam ]) VNull "empty bounds give NULL"

                testCase "MBR predicates distinguish coverage, equality, overlap and touch"
                <| fun _ ->
                    let geometry srid wkt =
                        if srid = 0L then call "ST_GeomFromText" [ VString wkt ]
                        else call "ST_GeomFromText" [ VString wkt; VInt srid; VString "axis-order=long-lat" ]

                    let area = "POLYGON((0 0,4 0,4 4,0 4,0 0))"
                    let meridian = "LINESTRING(2 0,2 4)"
                    let seam = "POLYGON((170 -5,-170 -5,-170 5,170 5,170 -5))"
                    let southwest = "157.0925678126514 0.7882827492430806"
                    let southeast = "-169.92014348926023 0.7882827492430806"
                    let northeast = "-169.92014348926023 4.928553130477667"
                    let northwest = "157.0925678126514 4.928553130477667"
                    let etrsSeam = $"POLYGON(({southwest},{southeast},{northeast},{northwest},{southwest}))"
                    let rotatedEtrsSeam = $"POLYGON(({southeast},{northeast},{northwest},{southwest},{southeast}))"
                    let predicates = [ "MBRCovers"; "MBRCoveredBy"; "MBRDisjoint"; "MBREquals"; "MBROverlaps"; "MBRTouches" ]
                    for srid, first, second, expected in
                        [ 0L, area, "POINT(0 2)", [ 1L; 0L; 0L; 0L; 0L; 1L ]
                          0L, "POINT(0 2)", area, [ 0L; 1L; 0L; 0L; 0L; 1L ]
                          0L, area, "POINT(5 2)", [ 0L; 0L; 1L; 0L; 0L; 0L ]
                          0L, area, "LINESTRING(0 0,4 4)", [ 1L; 1L; 0L; 1L; 0L; 0L ]
                          0L, "POINT(4 2)", "POINT(4.000000000000001 2)", [ 0L; 0L; 1L; 1L; 0L; 0L ]
                          0L, meridian, "LINESTRING(0 0,4 0)", [ 0L; 0L; 0L; 0L; 0L; 1L ]
                          0L, meridian, "LINESTRING(1 2,3 2)", [ 0L; 0L; 0L; 0L; 1L; 0L ]
                          0L, area, "LINESTRING(0 1,0 3)", [ 1L; 0L; 0L; 0L; 0L; 1L ]
                          4326L, meridian, "LINESTRING(2 2,2 6)", [ 0L; 0L; 0L; 0L; 1L; 0L ]
                          4326L, seam, "POINT(-179 0)", [ 1L; 0L; 0L; 0L; 0L; 0L ]
                          4326L, seam, "POLYGON((-170 5,170 5,170 -5,-170 -5,-170 5))", [ 1L; 0L; 0L; 1L; 0L; 0L ]
                          4258L, etrsSeam, rotatedEtrsSeam, [ 0L; 1L; 0L; 1L; 0L; 0L ]
                          4326L, seam, "POLYGON((-175 0,-155 0,-155 2,-175 2,-175 0))", [ 0L; 0L; 0L; 0L; 0L; 0L ]
                          4326L, "POINT(50 90)", "POINT(-50 90)", [ 0L; 0L; 1L; 0L; 0L; 0L ] ] do
                        let args = [ geometry srid first; geometry srid second ]
                        Expect.equal (List.map (fun name -> call name args) predicates) (List.map VInt expected) $"{first} and {second}"

                    for srid in [ 0L; 4326L ] do
                        let empty = geometry srid "GEOMETRYCOLLECTION(GEOMETRYCOLLECTION EMPTY)"
                        let point = geometry srid "POINT(2 2)"
                        for name in predicates do
                            let equality = name = "MBREquals"
                            Expect.equal (call name [ VNull; point ]) VNull name
                            Expect.equal (call name [ empty; point ]) (if equality then VInt 0L else VNull) name
                            Expect.equal (call name [ empty; empty ]) (if equality then VInt 1L else VNull) name

                testCase "geographic area overlays preserve the computed longitude of antimeridian cuts"
                <| fun _ ->
                    let axis = VString "axis-order=long-lat"
                    let geometry wkt = call "ST_GeomFromText" [ VString wkt; VInt 4326L; axis ]
                    let line = geometry "LINESTRING(-179 9,179.5 13)"
                    let area = geometry "POLYGON((178 10,-178 10,-178 12,178 12,178 10))"
                    for name in [ "ST_Intersection"; "ST_Difference"; "ST_Union"; "ST_SymDifference" ] do
                        let result = call name [ line; area ]
                        let rec vertices = function
                            | GLineString points -> points
                            | GMultiLineString lines -> List.concat lines
                            | GGeometryCollection members -> members |> List.collect (fun part -> vertices part.Shape)
                            | _ -> []
                        match result with
                        | VGeometry result ->
                            let cuts = vertices result.Shape |> List.filter (fun (_, longitude) -> longitude < -180.0)
                            match cuts with
                            | [ latitude, longitude ] ->
                                Expect.isLessThan (abs (latitude - 12.007120895734188)) 1e-10 "the clipping latitude stays on the last polygon edge"
                                Expect.isLessThan (abs (longitude - (-180.12343490820842))) 1e-10 "the generated longitude retains its turn"
                            | _ -> failtestf "%s expected one unwrapped cut, got %A" name cuts
                        | actual -> failtestf "%s expected a geometry, got %A" name actual

                testCase "geographic computations reject out-of-range coordinates in generated geometry"
                <| fun _ ->
                    let axis = VString "axis-order=long-lat"
                    let geometry wkt = call "ST_GeomFromText" [ VString wkt; VInt 4326L; axis ]
                    let line = geometry "LINESTRING(-179 9,179.5 13)"
                    let area = geometry "POLYGON((178 10,-178 10,-178 12,178 12,178 10))"
                    let unwrapped = call "ST_GeometryN" [ call "ST_Intersection" [ line; area ]; VInt 1L ]
                    let longitude = call "ST_EndPoint" [ unwrapped ]
                    let latitude = call "ST_SwapXY" [ geometry "POINT(110 32)" ]
                    let expectError code state coordinate operation arguments =
                        try
                            call operation arguments |> ignore
                            failtestf "%s should reject the geometry's %s" operation coordinate
                        with
                        | Fsdb.Functions.SqlError(actual, message) ->
                            Expect.equal actual code operation
                            Expect.equal (Fsdb.SqlState.forCode actual) state operation
                            Expect.stringContains message coordinate operation

                    for operation, arguments in
                        [ "ST_Length", [ unwrapped ]
                          "ST_SRID", [ unwrapped ]
                          "ST_IsValid", [ unwrapped ]
                          "ST_Transform", [ unwrapped; VInt 4326L ]
                          "ST_Transform", [ unwrapped; VInt 3857L ]
                          "ST_LineInterpolatePoint", [ unwrapped; VDouble 0.5 ]
                          "ST_LineInterpolatePoints", [ unwrapped; VDouble 0.5 ]
                          "ST_PointAtDistance", [ unwrapped; VInt 10L ]
                          "ST_Buffer", [ unwrapped; VInt 10L ]
                          "ST_X", [ longitude ]
                          "ST_Y", [ longitude ] ] do
                        expectError 3731 "22S02" "longitude -180.123435" operation arguments

                    let planar = call "ST_GeomFromText" [ VString "POINT(1 1)" ]
                    for operation in
                        [ "ST_Distance"; "ST_Distance_Sphere"; "ST_Intersects"; "ST_Touches"
                          "ST_Difference"; "ST_Intersection"; "ST_Union"; "ST_SymDifference"
                          "MBRContains"; "MBRWithin"; "MBRIntersects" ] do
                        expectError 3731 "22S02" "longitude -180.123435" operation [ planar; unwrapped ]

                    for operation in [ "ST_SRID"; "ST_IsValid"; "ST_X"; "ST_Y" ] do
                        expectError 3732 "22S03" "latitude 110.000000" operation [ latitude ]

                    Expect.equal (call "ST_NumPoints" [ unwrapped ]) (VInt 2L) "line inspection still accepts the result"
                    Expect.equal (call "ST_AsText" [ latitude; axis ]) (VString "POINT(32 110)") "text export retains the invalid latitude"
                    match call "ST_AsWKB" [ unwrapped; axis ] with
                    | VBytes bytes -> Expect.equal bytes.Length 41 "binary export keeps both vertices"
                    | actual -> failtestf "expected WKB, got %A" actual

                testCase "geographic area intersections remove contacts covered by the final line"
                <| fun _ ->
                    let geometry wkt = call "ST_GeomFromText" [ VString wkt; VInt 4326L ]
                    let area = geometry "POLYGON((0 0,0 4,4 4,4 0,0 0),(1 1,3 1,3 3,1 3,1 1))"
                    let shortClip = call "ST_Intersection" [ geometry "LINESTRING(1 2.999,3 2.999)"; area ]
                    match shortClip with
                    | VGeometry { Shape = GLineString [ (startLatitude, _); (cutLatitude, _) ] } ->
                        Expect.equal startLatitude 1.0 "the clipped line starts at the source endpoint"
                        Expect.isLessThan (abs (cutLatitude - 1.000000309934808)) 1e-10 "the clipped line absorbs the nearby crossing point"
                    | actual -> failtestf "expected the clipped line by itself, got %A" actual

                    let alongHole = call "ST_Intersection" [ geometry "LINESTRING(2 1,5 1)"; area ]
                    match alongHole with
                    | VGeometry { Shape = GGeometryCollection [ { Shape = GLineString _ }; { Shape = GPoint(outerLatitude, _) }; { Shape = GPoint(3.0, 1.0) } ] } ->
                        Expect.isLessThan (abs (outerLatitude - 4.0018348968833735)) 1e-10 "the exterior crossing precedes the retained hole vertex"
                    | actual -> failtestf "expected a line and two isolated points, got %A" actual

                    for line in [ "LINESTRING(-1 1,5 1)"; "LINESTRING(5 1,-1 1)" ] do
                        match call "ST_Intersection" [ geometry line; area ] with
                        | VGeometry { Shape = GGeometryCollection [ { Shape = GLineString _ }; { Shape = GPoint(outerLatitude, _) }; { Shape = GPoint(3.0, 1.0) }; { Shape = GPoint(1.0, 1.0) } ] } ->
                            Expect.isLessThan (abs (outerLatitude - 4.0018348968833735)) 1e-10 "the contained boundary edge emits its destination first"
                        | actual -> failtestf "expected the line and its three ordered contacts, got %A" actual

                testCase "geographic area contacts follow boundary sections across a monotonic line run"
                <| fun _ ->
                    let axis = VString "axis-order=long-lat"
                    let geometry wkt = call "ST_GeomFromText" [ VString wkt; VInt 4267L; axis ]
                    let line = geometry "LINESTRING(76.17191167001 35.52790542575,76.63981897530 36.73181869110,77.84802584710 37.33982420059)"
                    let area = geometry "POLYGON((76.18314487538 35.64892657818,77.35333230283 35.64892657818,77.35333230283 36.83473258261,76.18314487538 36.83473258261,76.18314487538 35.64892657818),(76.47569173224 35.94537807929,76.47569173224 36.53828108150,77.06078544596 36.53828108150,77.06078544596 35.94537807929,76.47569173224 35.94537807929))"
                    for operands in [ [ line; area ]; [ area; line ] ] do
                        match call "ST_Intersection" operands with
                        | VGeometry { Shape = GGeometryCollection({ Shape = GLineString _ } :: { Shape = GLineString _ } :: contacts) } ->
                            let latitudes =
                                contacts |> List.map (fun contact ->
                                    match contact.Shape with
                                    | GPoint(latitude, _) -> Math.Round(latitude, 8)
                                    | shape -> failtestf "expected an isolated point, got %A" shape)
                            Expect.equal latitudes [ 35.64909240; 36.83614816; 36.53846440 ] "both exterior contacts precede the hole contact"
                        | actual -> failtestf "expected two lines and three isolated points, got %A" actual

                testCase "geographic area contacts visit sections spanning the partition before either side"
                <| fun _ ->
                    let axis = VString "axis-order=long-lat"
                    let geometry wkt = call "ST_GeomFromText" [ VString wkt; VInt 4326L; axis ]
                    for origin, expected in
                        [ 11.2, [ 13.436578; 14.268186; 11.865219; 11.603067 ]
                          177.03, [ 179.266578; -179.901814; 177.695219; 177.433067 ] ] do
                        let position (offset, latitude) =
                            let longitude = origin + offset
                            sprintf "%.2f %.2f" (if longitude > 180.0 then longitude - 360.0 else longitude) latitude
                        let path points = "(" + (points |> List.map position |> String.concat ",") + ")"
                        let rectangle west south east north =
                            "(" + path [ west, south; east, south; east, north; west, north; west, south ] + ")"

                        // The additional components keep both inputs above the turn-search partition threshold.
                        let lines =
                            [ yield path [ 0.73, 9.0; 0.37, 14.5 ]
                              yield path [ 2.03, 9.0; 3.17, 14.5 ]
                              for index in 1..16 do
                                  let start = 0.3 * float index
                                  yield path [ start, 15.1; start + 0.05, 15.2 ] ]
                        let areas =
                            [ yield rectangle 0.0 10.0 6.0 14.0
                              for index in 1..5 do
                                  let west = 0.5 * float index
                                  yield rectangle west 17.0 (west + 0.2) 17.2 ]
                        let line = geometry ("MULTILINESTRING(" + String.concat "," lines + ")")
                        let area = geometry ("MULTIPOLYGON(" + String.concat "," areas + ")")
                        match call "ST_Intersection" [ line; area ] with
                        | VGeometry { Shape = GGeometryCollection({ Shape = GLineString _ } :: { Shape = GLineString _ } :: contacts) } ->
                            let longitudes = contacts |> List.map (fun contact ->
                                match contact.Shape with
                                | GPoint(_, longitude) -> Math.Round(longitude, 6)
                                | shape -> failtestf "expected an isolated point, got %A" shape)
                            Expect.equal longitudes expected "the middle contacts are visited before the left partition's contacts"
                        | actual -> failtestf "expected two fragments followed by isolated points, got %A" actual

                testCase "geographic multiline overlays preserve component order and split shared spans"
                <| fun _ ->
                    let axis = VString "axis-order=long-lat"
                    let geometry wkt = call "ST_GeomFromText" [ VString wkt; VInt 4326L; axis ]
                    let line = "LINESTRING(0 0,4 0)"
                    let parts = "MULTILINESTRING((1 0,3 0),(5 0,6 0))"
                    let touching = "MULTILINESTRING((0 0,2 0),(2 0,4 0))"
                    let first = "MULTILINESTRING((0 0,4 0),(7 0,8 0))"
                    let second = "MULTILINESTRING((3 0,1 0),(5 0,6 0))"

                    for name, left, right, expected in
                        [ "ST_Intersection", parts, line, "LINESTRING(1 0,3 0)"
                          "ST_Intersection", touching, line, touching
                          "ST_Intersection", line, touching, touching
                          "ST_Intersection", second, first, "LINESTRING(3 0,1 0)"
                          "ST_Intersection", "LINESTRING(0 4,0 0,3 0,3 2)", "MULTILINESTRING((0 0,8 0),(0 0,0 4))", "LINESTRING(0 4,0 0,3 0)"
                          "ST_Intersection", "LINESTRING(0 4,0 0,3 0)", "MULTILINESTRING((0 0,0 4),(0 0,8 0))", "MULTILINESTRING((0 4,0 0),(0 0,3 0))"
                          "ST_Intersection", "MULTILINESTRING((0 0,4 0),(4 0,0 0))", "MULTILINESTRING((0 0,3 0),(2 0,4 0))", line
                          "ST_Union", parts, line, "MULTILINESTRING((0 0,4 0),(5 0,6 0))"
                          "ST_Union", second, first, "MULTILINESTRING((3 0,1 0),(5 0,6 0),(0 0,1 0),(3 0,4 0),(7 0,8 0))"
                          "ST_Union", "MULTILINESTRING((0 4,0 0),(0 0,3 0),(0 0,0 0,0 0))", "MULTILINESTRING((0 4,0 0,3 0,3 3),(7 1,8 2))", "MULTILINESTRING((0 4,0 0),(0 0,3 0),(0 0,0 0,0 0),(3 0,3 3),(7 1,8 2))"
                          "ST_Difference", first, second, "MULTILINESTRING((0 0,1 0),(3 0,4 0),(7 0,8 0))"
                          "ST_Difference", second, first, "LINESTRING(5 0,6 0)"
                          "ST_SymDifference", parts, line, "MULTILINESTRING((0 0,1 0),(3 0,4 0),(5 0,6 0))"
                          "ST_Intersection", "MULTILINESTRING((-123 -17,-123 -19),(-123 -19,-120 -19),(-123 -19,-123 -19,-123 -19))", "MULTILINESTRING((-123 -17,-123 -19,-120 -19,-118 -16),(-121 -23,-119 -14))", "MULTILINESTRING((-123 -17,-123 -19),(-123 -19,-120 -19))"
                          "ST_Intersection", "MULTILINESTRING((0 0,6 0),(4 0,4 4))", "MULTILINESTRING((1 0,3 0),(4 4,5 4),(6 0,7 3))", "GEOMETRYCOLLECTION(MULTIPOINT((6 0),(4 4)),LINESTRING(1 0,3 0))"
                          "ST_Intersection", "MULTILINESTRING((2 0,2 0),(7 0,8 0))", line, "POINT(2 0)" ] do
                        let result = call name [ geometry left; geometry right ]
                        Expect.equal (call "ST_SRID" [ result ]) (VInt 4326L) "multipart overlays retain the SRID"
                        Expect.equal (call "ST_AsText" [ result; axis ]) (VString expected) $"{name} of {left} and {right}"

                testCase "geographic overlays keep zero-length line operands and point contacts"
                <| fun _ ->
                    let axis = VString "axis-order=long-lat"
                    let geometry wkt = call "ST_GeomFromText" [ VString wkt; VInt 4326L; axis ]
                    let repeated = "LINESTRING(0 0,0 0,0 0)"
                    let segment = "LINESTRING(0 0,0 0)"
                    let carrier = "LINESTRING(-2 0,-2 0,2 0)"
                    let simplified = "LINESTRING(-2 0,2 0)"
                    let outside = "LINESTRING(3 0,3 0)"
                    let near = "LINESTRING(3.00000000000001 0,3.00000000000001 0)"
                    let empty = "GEOMETRYCOLLECTION EMPTY"

                    for name, left, right, expected in
                        [ "ST_Intersection", segment, carrier, "POINT(0 0)"
                          "ST_Intersection", carrier, repeated, "POINT(0 0)"
                          "ST_Intersection", "LINESTRING(2 0,2 0)", carrier, "POINT(2 0)"
                          "ST_Intersection", carrier, "LINESTRING(2.000000000001 0,2.000000000001 0)", empty
                          "ST_Intersection", near, outside, "POINT(3.00000000000001 0)"
                          "ST_Intersection", "LINESTRING(7 90,7 90)", "LINESTRING(8 90,8 90)", empty
                          "ST_Intersection", "LINESTRING(180 0,180 0)", "LINESTRING(179 0,-178 0)", "POINT(180 0)"
                          "ST_Union", segment, carrier, "MULTILINESTRING((0 0,0 0),(-2 0,2 0))"
                          "ST_Union", repeated, carrier, repeated
                          "ST_Union", repeated, "LINESTRING(-2 0,0 0,1 2,0 0)", repeated
                          "ST_Union", repeated, "LINESTRING(0 0,2 0,2 2,0 0)", "MULTILINESTRING((0 0,0 0,0 0),(0 0,2 0,2 2,0 0))"
                          "ST_Union", carrier, segment, carrier
                          "ST_Union", carrier, outside, "MULTILINESTRING((-2 0,-2 0,2 0),(3 0,3 0))"
                          "ST_Difference", repeated, carrier, empty
                          "ST_Difference", outside, carrier, outside
                          "ST_Difference", carrier, segment, simplified
                          "ST_SymDifference", segment, carrier, simplified
                          "ST_SymDifference", carrier, outside, "MULTILINESTRING((-2 0,2 0),(3 0,3 0))" ] do
                        let result = call name [ geometry left; geometry right ]
                        Expect.equal (call "ST_SRID" [ result ]) (VInt 4326L) "zero-length line overlays retain the SRID"
                        Expect.equal (call "ST_AsText" [ result; axis ]) (VString expected) $"{name} of {left} and {right}"

                testCase "planar overlays and buffers cover non-point geometry"
                <| fun _ ->
                    let geometry text = call "ST_GeomFromText" [ VString text ]

                    let expectGeometry expected name actual =
                        Expect.equal
                            (call "ST_Equals" [ actual; geometry expected ])
                            (VInt 1L)
                            name

                    let first = geometry "POLYGON((0 0,4 0,4 4,0 4,0 0))"
                    let second = geometry "POLYGON((2 -1,5 -1,5 2,2 2,2 -1))"

                    Expect.equal (call "ST_Intersection" [ VNull; second ]) VNull "NULL overlay"

                    call "ST_Intersection" [ first; second ]
                    |> expectGeometry "POLYGON((4 2,2 2,2 0,4 0,4 2))" "intersection"

                    call "ST_Union" [ first; second ]
                    |> expectGeometry "POLYGON((4 2,4 4,0 4,0 0,2 0,2 -1,5 -1,5 2,4 2))" "union"

                    call "ST_Difference" [ first; second ]
                    |> expectGeometry "POLYGON((4 2,4 4,0 4,0 0,2 0,2 2,4 2))" "difference"

                    call "ST_SymDifference" [ first; second ]
                    |> expectGeometry
                        "MULTIPOLYGON(((2 0,2 2,4 2,4 4,0 4,0 0,2 0)),((2 0,2 -1,5 -1,5 2,4 2,4 0,2 0)))"
                        "symmetric difference"

                    let empty = geometry "GEOMETRYCOLLECTION EMPTY"
                    call "ST_Union" [ empty; first ]
                    |> expectGeometry "POLYGON((0 0,4 0,4 4,0 4,0 0))" "empty union"

                    Expect.equal
                        (call "ST_AsText" [ call "ST_Intersection" [ geometry "POINT(0 0)"; geometry "POINT(1 1)" ] ])
                        (VString "GEOMETRYCOLLECTION EMPTY")
                        "disjoint intersection"

                    let line = geometry "LINESTRING(0 0,2 0)"
                    let lineBuffer = call "ST_Buffer" [ line; VInt 1L ]
                    Expect.equal (call "ST_Contains" [ lineBuffer; geometry "POINT(1 0)" ]) (VInt 1L) "line buffer"
                    Expect.equal (call "ST_Buffer" [ line; VInt 0L ]) line "zero distance preserves a line"

                    call "ST_Buffer" [ first; VInt -1L ]
                    |> expectGeometry "POLYGON((3 1,3 3,1 3,1 1,3 1))" "negative polygon buffer"

                    Expect.equal
                        (call "ST_AsText" [ call "ST_Buffer" [ first; VInt -3L ] ])
                        (VString "GEOMETRYCOLLECTION EMPTY")
                        "an exhausted negative buffer is empty"

                    Expect.throwsC
                        (fun () -> call "ST_Buffer" [ line; VInt -1L ] |> ignore)
                        (function
                        | Fsdb.Functions.SqlError(1210, _) -> ()
                        | error -> failtestf "expected negative line buffer error 1210, got %A" error)

                testList
                    "buffer strategies"
                    [ testCase "use MySQL's binary representation"
                      <| fun _ ->
                          let strategy name points = call "ST_Buffer_Strategy" (VString name :: points)

                          Expect.equal
                              (strategy "point_square" [])
                              (VBytes(Convert.FromHexString "060000000000000000000000"))
                              "point-square bytes"

                          Expect.equal
                              (strategy "join_miter" [ VInt 32L ])
                              (VBytes(Convert.FromHexString "040000000000000000004040"))
                              "join-miter bytes"

                          Expect.equal (strategy "point_circle" [ VNull ]) VNull "NULL points"

                          Expect.throwsC
                              (fun () -> strategy "point_circle" [ VInt 65_537L ] |> ignore)
                              (function
                              | Fsdb.Functions.SqlError(3134, _) -> ()
                              | error -> failtestf "expected points ceiling error 3134, got %A" error)

                          match strategy "join_miter" [ VInt 1_000_000L ] with
                          | VBytes _ as miter ->
                              match
                                  call
                                      "ST_Buffer"
                                      [ call "ST_GeomFromText" [ VString "LINESTRING(0 0,0 2,2 2)" ]
                                        VInt 1L
                                        strategy "end_flat" []
                                        miter ]
                              with
                              | VGeometry _ -> ()
                              | value -> failtestf "expected a mitered polygon, got %A" value
                          | value -> failtestf "expected an unrestricted miter limit, got %A" value

                      testCase "shape point and line buffers"
                      <| fun _ ->
                          let geometry text = call "ST_GeomFromText" [ VString text ]
                          let strategy name points = call "ST_Buffer_Strategy" (VString name :: points)
                          let square = call "ST_Buffer" [ geometry "POINT(0 0)"; VInt 2L; strategy "point_square" [] ]

                          Expect.equal
                              (call "ST_Equals" [ square; geometry "POLYGON((-2 -2,2 -2,2 2,-2 2,-2 -2))" ])
                              (VInt 1L)
                              "square point buffer"

                          match call "ST_Buffer" [ geometry "POINT(0 0)"; VInt 1L; strategy "point_circle" [ VInt 5L ] ] with
                          | VGeometry { Shape = GPolygon [ ring ] } -> Expect.equal ring.Length 6 "five edges plus closure"
                          | value -> failtestf "expected a five-edge point buffer, got %A" value

                          let flat = call "ST_Buffer" [ geometry "LINESTRING(0 0,2 0)"; VInt 1L; strategy "end_flat" [] ]

                          Expect.equal
                              (call "ST_Equals" [ flat; geometry "POLYGON((0 -1,0 1,2 1,2 -1,0 -1))" ])
                              (VInt 1L)
                              "flat line ends"

                          let mitered =
                              call
                                  "ST_Buffer"
                                  [ geometry "LINESTRING(0 0,0 2,2 2)"
                                    VInt 1L
                                    strategy "end_flat" []
                                    strategy "join_miter" [ VInt 32L ] ]

                          Expect.equal
                              (call
                                  "ST_Equals"
                                  [ mitered
                                    geometry "POLYGON((1 1,2 1,2 3,0 3,-1 3,-1 2,-1 0,1 0,1 1))" ])
                              (VInt 1L)
                              "mitered join"

                      testCase "validate arguments in MySQL's order"
                      <| fun _ ->
                          let geometry text = call "ST_GeomFromText" [ VString text ]
                          let strategy name points = call "ST_Buffer_Strategy" (VString name :: points)

                          let expectWrongArguments invoke =
                              Expect.throwsC
                                  (invoke >> ignore)
                                  (function
                                  | Fsdb.Functions.SqlError(1210, _) -> ()
                                  | error -> failtestf "expected wrong-arguments error 1210, got %A" error)

                          Expect.equal
                              (call "ST_Buffer" [ geometry "POINT(0 0)"; VInt 1L; VNull ])
                              VNull
                              "NULL strategy propagates"

                          Expect.equal
                              (call "ST_Buffer" [ geometry "POINT(0 0)"; VInt 0L; VBytes [| 0uy |] ])
                              (geometry "POINT(0 0)")
                              "zero distance ignores strategy bytes"

                          let empty = geometry "GEOMETRYCOLLECTION EMPTY"
                          Expect.equal (call "ST_Buffer" [ empty; VInt 1L; strategy "point_square" [] ]) empty "empty positive buffer"
                          Expect.equal (call "ST_Buffer" [ empty; VInt -1L; strategy "point_square" [] ]) empty "empty negative buffer"

                          let polygonCollection =
                              geometry "GEOMETRYCOLLECTION(POLYGON((0 0,4 0,4 4,0 4,0 0)))"

                          Expect.equal
                              (call
                                  "ST_Equals"
                                  [ call "ST_Buffer" [ polygonCollection; VInt -1L ]
                                    geometry "POLYGON((3 1,3 3,1 3,1 1,3 1))" ])
                              (VInt 1L)
                              "area-only collections support erosion"

                          expectWrongArguments (fun () -> strategy "point_circle" [])
                          expectWrongArguments (fun () -> strategy "point_square" [ VInt 4L ])
                          expectWrongArguments (fun () -> strategy "not_a_strategy" [])
                          expectWrongArguments (fun () -> call "ST_Buffer" [ empty; VInt 1L; VBytes [| 0uy |] ])

                          expectWrongArguments (fun () ->
                              call "ST_Buffer" [ geometry "POINT(0 0)"; VInt 1L; strategy "end_flat" [] ])

                          expectWrongArguments (fun () ->
                              call
                                  "ST_Buffer"
                                  [ geometry "LINESTRING(0 0,2 0)"
                                    VInt 1L
                                    strategy "end_flat" []
                                    strategy "end_round" [ VInt 32L ] ])

                          let expectBuffer expected arguments message =
                              let actual = call "ST_Buffer" arguments
                              let expected = geometry expected

                              let ringVertices ring = ring |> List.take (ring.Length - 1)

                              let rec shapeVertices = function
                                  | GPolygon rings -> rings |> List.collect ringVertices
                                  | GMultiPolygon polygons -> polygons |> List.collect (List.collect ringVertices)
                                  | GGeometryCollection geometries -> geometries |> List.collect (_.Shape >> shapeVertices)
                                  | shape -> failtestf "expected an areal buffer for %s, got %A" message shape

                              let vertices = function
                                  | VGeometry value -> shapeVertices value.Shape |> List.distinct
                                  | value -> failtestf "expected a geometry for %s, got %A" message value

                              let actualVertices = vertices actual
                              let expectedVertices = vertices expected
                              Expect.equal
                                  actualVertices.Length
                                  expectedVertices.Length
                                  (sprintf "%s vertex count: %A" message (call "ST_AsText" [ actual ]))

                              expectedVertices
                              |> List.iter (fun (expectedX, expectedY) ->
                                  let present =
                                      actualVertices
                                      |> List.exists (fun (actualX, actualY) ->
                                          abs (actualX - expectedX) < 1e-12 && abs (actualY - expectedY) < 1e-12)

                                  Expect.isTrue present (sprintf "%s includes (%g, %g)" message expectedX expectedY))

                          expectBuffer
                              "POLYGON((0 1,-0.5877852522924732 0.8090169943749473,-0.9510565162951535 -0.3090169943749475,0 -1,2 -1,2.5877852522924734 -0.8090169943749475,2.9510565162951536 0.3090169943749474,2 1,0 1))"
                              [ geometry "LINESTRING(0 0,2 0)"
                                VInt 1L
                                strategy "end_round" [ VInt 5L ] ]
                              "odd round-end resolution"

                          expectBuffer
                              "POLYGON((0 1,-0.5877852522924732 0.8090169943749473,-0.9510565162951535 -0.3090169943749475,0 -1,2 -1,2.5877852522924734 -0.8090169943749475,2.9510565162951536 0.3090169943749474,2 1,0 1))"
                              [ geometry "LINESTRING(0 0,0 0,2 0,2 0)"
                                VInt 1L
                                strategy "end_round" [ VInt 5L ] ]
                              "repeated line vertices"

                          match
                              call
                                  "ST_Buffer"
                                  [ geometry "LINESTRING(0 0,0 0)"
                                    VInt 1L
                                    strategy "end_round" [ VInt 5L ] ]
                          with
                          | VGeometry { Shape = GPolygon [ ring ] } ->
                              Expect.equal ring.Length 33 "a collapsed line uses MySQL's default circular buffer"
                          | value -> failtestf "expected a collapsed-line polygon, got %A" value

                          expectBuffer
                              "POLYGON((1 1,2 1,2 3,0 3,-0.7071067811865475 2.7071067811865475,-1 2,-1 0,1 0,1 1))"
                              [ geometry "LINESTRING(0 0,0 2,2 2)"
                                VInt 1L
                                strategy "end_flat" []
                                strategy "join_round" [ VInt 5L ] ]
                              "round-join resolution"

                          expectBuffer
                              "POLYGON((1 1,2 1,2.5877852522924734 1.1909830056250525,2.9510565162951536 2.3090169943749475,2 3,0 3,-0.7071067811865475 2.7071067811865475,-1 2,-1 0,-0.8090169943749473 -0.5877852522924732,0.30901699437494745 -0.9510565162951535,1 0,1 1))"
                              [ geometry "LINESTRING(0 0,0 2,2 2)"
                                VInt 1L
                                strategy "end_round" [ VInt 5L ]
                                strategy "join_round" [ VInt 7L ] ]
                              "independent end and join resolutions"

                          expectBuffer
                              "POLYGON((-1 0,-0.7071067811865475 -0.7071067811865476,0 -1,4 -1,4.707106781186548 -0.7071067811865475,5 0,5 4,4.707106781186548 4.707106781186548,4 5,0 5,-0.7071067811865475 4.707106781186548,-1 4,-1 0))"
                              [ geometry "POLYGON((0 0,4 0,4 4,0 4,0 0))"
                                VInt 1L
                                strategy "join_round" [ VDouble 5.5 ] ]
                              "fractional polygon resolution is truncated"

                          expectBuffer
                              "POLYGON((5 1,5 3.5857864376269046,3.7071067811865475 2.2928932188134525,3 2,2.2928932188134525 2.2928932188134525,1 3.585786437626905,1 1,5 1))"
                              [ geometry "POLYGON((0 0,6 0,6 6,3 3,0 6,0 0))"
                                VInt -1L
                                strategy "join_round" [ VInt 5L ] ]
                              "negative polygon buffer"

                          expectBuffer
                              "POLYGON((-1 0,-0.7071067811865475 -0.7071067811865476,0 -1,8 -1,8.707106781186548 -0.7071067811865475,9 0,9 8,8.707106781186548 8.707106781186548,8 9,0 9,-0.7071067811865475 8.707106781186548,-1 8,-1 0),(3 3,3 5,5 5,5 3,3 3))"
                              [ geometry "POLYGON((0 0,8 0,8 8,0 8,0 0),(2 2,2 6,6 6,6 2,2 2))"
                                VInt 1L
                                strategy "join_round" [ VInt 5L ] ]
                              "polygon holes"

                          expectBuffer
                              "MULTIPOLYGON(((1 0,0.30901699437494723 0.9510565162951536,-0.8090169943749475 0.587785252292473,-0.8090169943749473 -0.5877852522924732,0.30901699437494745 -0.9510565162951535,1 0)),((4 1,3.566116260882442 0.900968867902419,3.0250720878181765 0.22252093395631428,3.2181685175319705 -0.6234898018587336,4 -1,6 -1,6.433883739117558 -0.9009688679024191,6.9749279121818235 -0.2225209339563144,6.7818314824680295 0.6234898018587335,6 1,4 1)))"
                              [ geometry "GEOMETRYCOLLECTION(POINT(0 0),LINESTRING(4 0,6 0))"
                                VInt 1L
                                strategy "point_circle" [ VInt 5L ]
                                strategy "end_round" [ VInt 7L ]
                                strategy "join_round" [ VInt 9L ] ]
                              "mixed collection strategies"

                          expectBuffer
                              "MULTIPOLYGON(((-1 -1,1 -1,1 1,-1 1,-1 -1)),((4 1,4 -1,6 -1,6 1,4 1)))"
                              [ geometry "GEOMETRYCOLLECTION(POINT(0 0),LINESTRING(4 0,6 0))"
                                VInt 1L
                                strategy "point_square" []
                                strategy "end_flat" [] ]
                              "point and line strategies remain independent"

                          expectBuffer
                              "POLYGON((1 0.07999999999999985,1.1950371902099892 0.09950371902099893,0.9950371902099893 2.099503719020999,-0.49813701880159744 11.98758526924799,-1 2,-1 0,-0.8049875621120892 0,-0.7950371902099893 -0.09950371902099893,0.20000000000000007 0,1 0,1 0.07999999999999985))"
                              [ geometry "LINESTRING(0 0,0 2,0.2 0)"
                                VInt 1L
                                strategy "end_flat" []
                                strategy "join_miter" [ VInt 10L ] ]
                              "miter limit is applied"

                          let shallowMiter =
                              [ geometry "LINESTRING(0 0,0 2,0.2 0)"
                                VInt 1L
                                strategy "end_flat" []
                                strategy "join_miter" [ VDouble 0.5 ] ]

                          let unitMiter =
                              [ geometry "LINESTRING(0 0,0 2,0.2 0)"
                                VInt 1L
                                strategy "end_flat" []
                                strategy "join_miter" [ VInt 1L ] ]

                          let shallow = call "ST_Buffer" shallowMiter
                          let unit = call "ST_Buffer" unitMiter

                          Expect.equal
                              shallow
                              unit
                              (sprintf
                                  "miter limits below one clamp to one: %A versus %A"
                                  (call "ST_AsText" [ shallow ])
                                  (call "ST_AsText" [ unit ]))

                      testCase "accept arbitrary independent round resolutions"
                      <| fun _ ->
                          let geometry = call "ST_GeomFromText" [ VString "LINESTRING(0 0,0 2,2 2)" ]
                          let strategy name points = call "ST_Buffer_Strategy" [ VString name; VInt points ]
                          let resolutions = [ 1L; 3L; 5L; 6L; 7L; 10L; 31L; 33L ]

                          List.allPairs resolutions resolutions
                          |> List.iter (fun (endResolution, joinResolution) ->
                              let buffer =
                                  call
                                      "ST_Buffer"
                                      [ geometry
                                        VInt 1L
                                        strategy "end_round" endResolution
                                        strategy "join_round" joinResolution ]

                              Expect.equal
                                  (call "ST_IsValid" [ buffer ])
                                  (VInt 1L)
                                  (sprintf "valid end=%d join=%d buffer" endResolution joinResolution)) ]

                testCase "geographic point predicates retain SRID and planar-operation boundaries"
                <| fun _ ->
                    let expectError code invoke =
                        Expect.throwsC
                            (invoke >> ignore)
                            (function
                            | Fsdb.Functions.SqlError(actual, _) when actual = code -> ()
                            | error -> failtestf "expected %d, got %A" code error)

                    let planar = call "ST_GeomFromText" [ VString "POINT(0 0)" ]
                    let geographic = call "ST_GeomFromText" [ VString "POINT(0 0)"; VInt 4326L ]

                    expectError 3033 (fun () -> call "ST_Intersects" [ planar; geographic ])
                    Expect.equal (call "ST_Disjoint" [ geographic; geographic ]) (VInt 0L) "same point is not disjoint"
                    expectError 3033 (fun () -> call "ST_Contains" [ planar; geographic ])
                    Expect.equal (call "ST_Within" [ geographic; geographic ]) (VInt 1L) "point is within itself"
                    Expect.equal (call "ST_Touches" [ geographic; geographic ]) VNull "point-only touches is NULL"
                    expectError 3033 (fun () -> call "ST_Equals" [ planar; geographic ])
                    Expect.equal (call "ST_Equals" [ geographic; geographic ]) (VInt 1L) "point equals itself"
                    expectError 1235 (fun () -> call "ST_ConvexHull" [ geographic ])
                    expectError 3033 (fun () -> call "ST_Intersection" [ planar; geographic ])
                    Expect.equal (call "ST_Union" [ geographic; geographic ]) geographic "a geographic point union collapses to the original point"
                    expectError 1235 (fun () -> call "ST_Buffer" [ geographic; VInt 1L ])

                testCase "geographic point predicates use tolerant membership and preserve empty semantics"
                <| fun _ ->
                    let geometry text = call "ST_GeomFromText" [ VString text; VInt 4326L; VString "axis-order=long-lat" ]
                    let predicates = [ "ST_Equals"; "ST_Contains"; "ST_Within"; "ST_Intersects"; "ST_Disjoint"; "ST_Overlaps"; "ST_Touches"; "ST_Crosses" ]
                    let check first second expected =
                        let arguments = [ geometry first; geometry second ]
                        let actual = predicates |> List.map (fun name -> call name arguments)
                        let expected = expected |> List.map (Option.map VInt >> Option.defaultValue VNull)
                        Expect.equal actual expected $"{first} and {second}"
                    let point = "POINT(3 0)"
                    let almost = "POINT(3.00000000000001 0)"
                    let two = "MULTIPOINT((3.00000000000001 0),(8 0))"
                    let empty = "GEOMETRYCOLLECTION EMPTY"
                    let matchResult = [ Some 1L; Some 1L; Some 1L; Some 1L; Some 0L; Some 0L; None; None ]
                    let distinctResult = [ Some 0L; Some 0L; Some 0L; Some 0L; Some 1L; Some 0L; None; None ]
                    check point almost matchResult
                    check almost point matchResult
                    check point "POINT(3.0000000000001 0)" distinctResult
                    check "POINT(50 90)" "POINT(100 90)" distinctResult
                    check "POINT(180 0)" "POINT(-179.99999999999997 0)" distinctResult
                    check point "MULTIPOINT((3.00000000000001 0),(3.00000000000001 0))" matchResult
                    check point two [ Some 0L; Some 0L; Some 1L; Some 1L; Some 0L; Some 0L; None; None ]
                    check two point [ Some 0L; Some 1L; Some 0L; Some 1L; Some 0L; Some 0L; None; None ]
                    check "MULTIPOINT((3 0),(4 0))" two [ Some 0L; Some 0L; Some 0L; Some 1L; Some 0L; Some 1L; None; None ]
                    check "MULTIPOINT((3 0),(3.00000000000001 0))" "POINT(3.00000000000002 0)" [ Some 0L; Some 1L; Some 0L; Some 1L; Some 0L; Some 0L; None; None ]
                    let chain = "MULTIPOINT((3 0),(4 0),(3.00000000000001 0),(0 0),(0 0),(3.00000000000002 0))"
                    let reordered = "MULTIPOINT((4 0),(0 0),(3.00000000000002 0),(3.00000000000001 0),(3.00000000000001 0),(4 0),(3 0))"
                    let mutualCoverage = [ Some 0L; Some 1L; Some 1L; Some 1L; Some 0L; Some 0L; None; None ]
                    check chain reordered mutualCoverage
                    check reordered chain mutualCoverage
                    let larger = "MULTIPOINT((3.00000000000002 0),(0 0),(3.00000000000002 0),(0 0),(4 0),(3.00000000000001 0),(3.00000000000004 0))"
                    let smaller = "MULTIPOINT((3 1e-14),(3 0),(3 0),(4 0),(0 0))"
                    check larger smaller [ Some 0L; Some 1L; Some 0L; Some 1L; Some 0L; Some 1L; None; None ]
                    check smaller larger [ Some 0L; Some 0L; Some 1L; Some 1L; Some 0L; Some 1L; None; None ]
                    let longitudes = [| "3"; "3.00000000000001"; "3.00000000000002"; "3.00000000000003"; "3.00000000000004"; "4" |]
                    let fromOrder order =
                        let members = order |> List.map (fun index -> $"({longitudes[index]} 0)") |> String.concat ","
                        $"MULTIPOINT({members})"

                    let firstOrder = fromOrder [ 2; 1; 1; 0; 3; 3; 3; 3; 5; 3; 2; 3; 3; 1; 3; 4; 3 ]
                    let secondOrder = fromOrder [ 2; 0; 2; 3; 1; 5; 1; 3; 3; 3; 3; 4; 1; 3; 3; 3; 3 ]
                    check firstOrder secondOrder matchResult
                    check empty point (Some 0L :: List.replicate 7 None)
                    check point empty (Some 0L :: List.replicate 7 None)
                    check empty empty (Some 1L :: List.replicate 7 None)
                    check empty "LINESTRING(1 1,2 2)" (Some 0L :: List.replicate 7 None)

                testCase "geographic polygon excludes its antipodal exterior"
                <| fun _ ->
                    let geography text = call "ST_GeomFromText" [ VString text; VInt 4326L ]
                    let square = geography "POLYGON((0 0,0 10,10 10,10 0,0 0))"
                    let reversed = geography "POLYGON((0 0,10 0,10 10,0 10,0 0))"
                    let center = geography "POINT(5 5)"
                    let antipode = geography "POINT(-5 -175)"

                    for polygon in [ square; reversed ] do
                        Expect.equal (call "ST_Within" [ center; polygon ]) (VInt 1L) "square center"
                        Expect.equal (call "ST_Within" [ antipode; polygon ]) (VInt 0L) "antipodal exterior"
                        Expect.equal (call "ST_Intersects" [ antipode; polygon ]) (VInt 0L) "antipodal disjointness"

                testCase "geographic winding at polar corners distinguishes a hole from a standalone ring"
                <| fun _ ->
                    let geography text = call "ST_GeomFromText" [ VString text; VInt 4326L ]
                    let linux = TestSupport.usesLinuxGeographicOracle
                    let check point polygon inside =
                        let expected = VInt(if inside then 1L else 0L)
                        for name in [ "ST_Within"; "ST_Intersects" ] do
                            Expect.equal (call name [ point; polygon ]) expected name
                        Expect.equal (call "ST_Touches" [ point; polygon ]) (VInt 0L) "off the boundary"
                    for ring in [ "(86 1,88 1,88 3,86 3,86 1)"; "(86 1,86 3,88 3,88 1,86 1)" ] do
                        let standalone = geography $"POLYGON({ring})"
                        let polygon = geography $"POLYGON((85 0,85 4,89 4,89 0,85 0),{ring})"
                        for coordinates, inRing, inPolygon in
                            [ "86 1.00001", false, false
                              "88 1.00001", not linux, false
                              "88 2.99999", true, linux ] do
                            let point = geography $"POINT({coordinates})"
                            check point standalone inRing
                            check point polygon inPolygon

                testCase "global geographic rings use MySQL geodesic winding"
                <| fun _ ->
                    let geography text = call "ST_GeomFromText" [ VString text; VInt 4326L ]
                    let first =
                        geography
                            "POLYGON((55.095784 43.215101,-1.549061 -106.976186,25.691447 176.152400,-77.605773 8.784222,55.095784 43.215101))"
                    let second =
                        geography
                            "POLYGON((-49.39793223 39.25611065,18.32056422 148.75405757,-69.02455409 -117.92274540,55.83993074 -88.64082883,-49.39793223 39.25611065))"
                    let firstReversed =
                        geography
                            "POLYGON((55.095784 43.215101,-77.605773 8.784222,25.691447 176.152400,-1.549061 -106.976186,55.095784 43.215101))"
                    let triangle =
                        geography
                            "POLYGON((21.909158 172.938139,28.962876 174.095155,26.699045 174.007825,21.909158 172.938139))"
                    for polygon, pointText, expected in
                        [ first, "POINT(0 0)", 1L
                          first, "POINT(-20 0)", 1L
                          first, "POINT(80 0)", 0L
                          first, "POINT(21.909158 172.938139)", 0L
                          second, "POINT(47.61723855 -61.46703001)", 1L ] do
                        let point = geography pointText
                        Expect.equal
                            (call "ST_Within" [ point; polygon ])
                            (VInt expected)
                            (sprintf "MySQL global containment for %s" pointText)
                    for polygon in [ first; firstReversed ] do
                        Expect.equal (call "ST_Within" [ geography "POINT(0 0)"; polygon ]) (VInt 1L) "ring direction"
                        Expect.equal (call "ST_Intersects" [ polygon; triangle ]) (VInt 0L) "separate global components"
                        Expect.equal (call "ST_Within" [ triangle; polygon ]) (VInt 0L) "triangle outside global polygon"

                testCase "envelopes and MBR predicates preserve planar bounds"
                <| fun _ ->
                    let geometry text = call "ST_GeomFromText" [ VString text ]
                    let asText value = call "ST_AsText" [ value ]

                    Expect.equal (asText (call "ST_Envelope" [ geometry "POINT(1 2)" ])) (VString "POINT(1 2)") "point envelope"
                    Expect.equal (asText (call "ST_Envelope" [ geometry "LINESTRING(1 2,1 4)" ])) (VString "LINESTRING(1 2,1 4)") "line envelope"
                    Expect.equal (asText (call "ST_Envelope" [ geometry "MULTIPOINT(2 3,1 4)" ])) (VString "POLYGON((1 3,2 3,2 4,1 4,1 3))") "area envelope"
                    Expect.equal (asText (call "ST_Envelope" [ geometry "GEOMETRYCOLLECTION EMPTY" ])) (VString "GEOMETRYCOLLECTION EMPTY") "empty envelope"

                    let rectangle = geometry "POLYGON((0 0,4 0,4 4,0 4,0 0))"
                    let inside = geometry "POINT(2 2)"
                    let boundary = geometry "POINT(4 4)"

                    Expect.equal (call "MBRContains" [ rectangle; inside ]) (VInt 1L) "strictly inside"
                    Expect.equal (call "MBRWithin" [ inside; rectangle ]) (VInt 1L) "inverse predicate"
                    Expect.equal (call "MBRContains" [ rectangle; boundary ]) (VInt 0L) "boundary is excluded"
                    Expect.equal (call "MBRIntersects" [ rectangle; boundary ]) (VInt 1L) "boundary intersects"
                    Expect.equal (call "MBRIntersects" [ rectangle; geometry "POINT(5 4)" ]) (VInt 0L) "disjoint bounds"
                    Expect.equal (call "MBRContains" [ rectangle; geometry "POLYGON((0 1,2 1,2 3,0 3,0 1))" ]) (VInt 1L) "area may touch a boundary"

                testCase "geographic distance and unsupported operations retain SRID boundaries"
                <| fun _ ->
                    let expectError code invoke =
                        Expect.throwsC
                            (invoke >> ignore)
                            (function
                            | Fsdb.Functions.SqlError(actual, _) when actual = code -> ()
                            | error -> failtestf "expected %d, got %A" code error)

                    let planar = call "ST_GeomFromText" [ VString "POINT(0 0)" ]
                    let geographic = call "ST_GeomFromText" [ VString "POINT(0 0)"; VInt 4326L ]
                    let geographicLine = call "ST_GeomFromText" [ VString "LINESTRING(0 0,1 1)"; VInt 4326L ]
                    let geographicPolygon = call "ST_GeomFromText" [ VString "POLYGON((0 0,0 2,2 2,0 0))"; VInt 4326L ]

                    expectError 3033 (fun () -> call "ST_Distance" [ planar; geographic ])
                    Expect.equal (call "ST_Distance" [ geographicLine; geographicLine ]) (VDouble 0.0) "identical geographic lines have zero distance"
                    Expect.equal (call "ST_Distance" [ geographicPolygon; geographicLine ]) (VDouble 0.0) "a line on a geographic polygon has zero distance"
                    expectError 1235 (fun () -> call "ST_Envelope" [ geographic ])
                    Expect.equal (call "ST_IsValid" [ geographic ]) (VInt 1L) "geographic point is valid"
                    Expect.equal (call "ST_IsValid" [ geographicPolygon ]) (VInt 1L) "simple geographic triangle is valid"

                testCase "geographic points use WGS 84 axes, domains, and linear units"
                <| fun _ ->
                    let point text = call "ST_GeomFromText" [ VString text; VInt 4326L ]

                    let expectError code invoke =
                        Expect.throwsC
                            (invoke >> ignore)
                            (function
                            | Fsdb.Functions.SqlError(actual, _) when actual = code -> ()
                            | error -> failtestf "expected %d, got %A" code error)

                    let oslo = point "POINT(59.9139 10.7522)"
                    let london = point "POINT(51.5074 -0.1278)"

                    match call "ST_Distance" [ oslo; london ], call "ST_Distance" [ oslo; london; VString "kilometre" ] with
                    | VDouble metres, VDouble kilometres ->
                        Expect.isLessThan (abs (metres - 1156066.401)) 0.001 "Andoyer distance matches MySQL"
                        Expect.isLessThan (abs (kilometres - 1156.066401)) 0.000001 "unit conversion"
                    | values -> failtestf "expected geographic distances, got %A" values

                    let longitudeLatitude =
                        call
                            "ST_GeomFromText"
                            [ VString "POINT(10.7522 59.9139)"
                              VInt 4326L
                              VString "axis-order=long-lat" ]

                    Expect.equal (call "ST_AsText" [ longitudeLatitude ]) (VString "POINT(59.9139 10.7522)") "axis order"

                    let longitudeLatitudeWkb =
                        call
                            "ST_GeomFromWKB"
                            [ call "ST_AsWKB" [ call "ST_GeomFromText" [ VString "POINT(10.7522 59.9139)" ] ]
                              VInt 4326L
                              VString "axis-order=long-lat" ]

                    Expect.equal
                        (call "ST_AsText" [ longitudeLatitudeWkb ])
                        (VString "POINT(59.9139 10.7522)")
                        "WKB axis order"

                    expectError 3617 (fun () -> point "POINT(91 0)")
                    expectError 3616 (fun () -> point "POINT(0 181)")
                    expectError 3548 (fun () -> call "ST_GeomFromText" [ VString "POINT(0 0)"; VInt 9999L ])

                    expectError 3559 (fun () ->
                        call
                            "ST_GeomFromText"
                            [ VString "POINT(0 0)"
                              VInt 4326L
                              VString "axis-order=bogus" ])

                    expectError 3902 (fun () -> call "ST_Distance" [ oslo; london; VString "bogus" ])

                    expectError 3882 (fun () ->
                        let first = call "ST_GeomFromText" [ VString "POINT(0 0)" ]
                        let second = call "ST_GeomFromText" [ VString "POINT(1 1)" ]
                        call "ST_Distance" [ first; second; VString "metre" ])

                testCase "ST_Distance_Sphere supports point sets and radius selection"
                <| fun _ ->
                    let geometry text = call "ST_GeomFromText" [ VString text ]
                    let distance arguments =
                        match call "ST_Distance_Sphere" arguments with
                        | VDouble value -> value
                        | value -> failtestf "expected a spherical distance, got %A" value

                    let origin = geometry "POINT(0 0)"
                    let north = geometry "POINT(0 1)"

                    Expect.isLessThan
                        (abs (distance [ origin; north ] - 111194.68229846345))
                        1e-9
                        "SRID 0 default radius"

                    Expect.isLessThan
                        (abs (distance [ origin; north; VDouble 1000.0 ] - 17.453292519943297))
                        1e-12
                        "custom radius"

                    Expect.isLessThan
                        (abs (distance [ geometry "MULTIPOINT(0 0,10 10)"; geometry "POINT(1 0)" ] - 111194.68229846345))
                        1e-9
                        "minimum multipoint distance"

                    let wgsOrigin = call "ST_GeomFromText" [ VString "POINT(0 0)"; VInt 4326L ]
                    let wgsEast = call "ST_GeomFromText" [ VString "POINT(0 1)"; VInt 4326L ]
                    let wgsNearPole = call "ST_GeomFromText" [ VString "POINT(89.999999 0)"; VInt 4326L ]
                    let wgsNearPoleOpposite =
                        call "ST_GeomFromText" [ VString "POINT(89.999999 179.999999)"; VInt 4326L ]

                    let polarDistance = distance [ wgsNearPole; wgsNearPoleOpposite; VDouble 1e300 ]

                    Expect.isLessThan
                        (abs (polarDistance / 1e292 - 3.4906587964907284))
                        1e-12
                        "geographic angular units preserve near-pole distance"

                    Expect.isLessThan
                        (abs (distance [ wgsOrigin; wgsEast ] - 111195.07973463146))
                        1e-9
                        "WGS 84 mean radius"

                    Expect.throwsC
                        (fun () -> call "ST_Distance_Sphere" [ origin; north; VInt 0L ] |> ignore)
                        (function
                        | Fsdb.Functions.SqlError(3706, _) -> ()
                        | error -> failtestf "expected nonpositive-radius error, got %A" error)

                    let wgsAntipode = call "ST_GeomFromText" [ VString "POINT(0 180)"; VInt 4326L ]
                    let hugeRadius = VDouble 1e308
                    Expect.equal (distance [ wgsOrigin; wgsOrigin; hugeRadius ]) 0.0 "a large radius preserves zero distance"
                    Expect.isLessThan
                        (abs (distance [ wgsOrigin; wgsEast; hugeRadius ] / 1e306 - 1.745329251994328))
                        1e-12
                        "a finite distance does not overflow before multiplication"
                    let wgsSet = call "ST_GeomFromText" [ VString "MULTIPOINT((0 0),(0 180))"; VInt 4326L ]
                    Expect.equal (distance [ wgsSet; wgsOrigin; hugeRadius ]) 0.0 "a point set retains its finite minimum"
                    let wgsMixed = call "ST_GeomFromText" [ VString "MULTIPOINT((0 180),(0 1))"; VInt 4326L ]
                    Expect.isLessThan
                        (abs (distance [ wgsMixed; wgsOrigin; hugeRadius ] / 1e306 - 1.745329251994328))
                        1e-12
                        "a finite point-set minimum wins over an overflowing pair"
                    Expect.isLessThan
                        (abs (distance [ wgsOrigin; wgsAntipode; VDouble 5.72e307 ] / 1e308 - 1.7969909978533616))
                        1e-12
                        "a radius just below the antipodal overflow threshold stays finite"
                    Expect.isLessThan
                        (abs (distance [ wgsOrigin; wgsMixed; hugeRadius ] / 1e306 - 1.745329251994328))
                        1e-12
                        "reversing a point-set pair retains the finite minimum"
                    Expect.throwsC
                        (fun () -> call "ST_Distance_Sphere" [ wgsOrigin; wgsAntipode; hugeRadius ] |> ignore)
                        (function
                        | Fsdb.Functions.SqlError(3049, "Overflow error: INFINITY in function st_distance_sphere.") -> ()
                        | error -> failtestf "expected MySQL spherical overflow error, got %A" error)
                    Expect.throwsC
                        (fun () -> call "ST_Distance_Sphere" [ wgsOrigin; wgsAntipode; VDouble 5.73e307 ] |> ignore)
                        (function
                        | Fsdb.Functions.SqlError(3049, "Overflow error: INFINITY in function st_distance_sphere.") -> ()
                        | error -> failtestf "expected overflow just above the antipodal threshold, got %A" error)

                testCase "ST_Length measures planar and WGS 84 linework"
                <| fun _ ->
                    let geometry arguments = call "ST_GeomFromText" arguments
                    let length arguments = call "ST_Length" arguments

                    Expect.equal
                        (length [ geometry [ VString "LINESTRING(0 0,3 4)" ] ])
                        (VDouble 5.0)
                        "planar length"

                    let geographic =
                        geometry [ VString "LINESTRING(59.9139 10.7522,51.5074 -0.1278)"; VInt 4326L ]

                    match length [ geographic; VString "kilometre" ] with
                    | VDouble value -> Expect.isLessThan (abs (value - 1156.066400679251)) 1e-9 "geographic unit"
                    | value -> failtestf "expected a geographic length, got %A" value

                    Expect.equal (length [ geometry [ VString "POINT(0 0)" ] ]) VNull "non-linework is NULL"
                    Expect.equal
                        (length [ geometry [ VString "POINT(0 0)" ]; VString "metre" ])
                        VNull
                        "non-linework remains NULL with a unit"

                    Expect.throwsC
                        (fun () ->
                            length [ geometry [ VString "LINESTRING(0 0,1 1)" ]; VString "metre" ]
                            |> ignore)
                        (function
                        | Fsdb.Functions.SqlError(3882, _) -> ()
                        | error -> failtestf "expected missing-unit error, got %A" error)

                testCase "ST_Area measures planar and geodetic polygon rings"
                <| fun _ ->
                    let area text srid =
                        let geometry =
                            if srid = 0L then call "ST_GeomFromText" [ VString text ]
                            else call "ST_GeomFromText" [ VString text; VInt srid ]
                        call "ST_Area" [ geometry ]

                    let withHole = "POLYGON((0 0,10 0,10 20,0 20,0 0),(1 1,3 1,3 3,1 3,1 1))"
                    Expect.equal (area withHole 0L) (VDouble 196.0) "a same-winding hole is subtracted"
                    Expect.equal (area withHole 3857L) (VDouble 196.0) "projected coordinates use Cartesian area"
                    Expect.equal (area "MULTIPOLYGON(((0 0,4 0,4 4,0 4,0 0)),((6 6,8 6,8 8,6 8,6 6)))" 0L)
                        (VDouble 20.0) "areas add across a multipolygon"

                    for text, expected, tolerance in
                        [ "POLYGON((0 0,0 1,1 1,1 0,0 0))", 12308778368.75034, 0.02
                          "POLYGON((0 179,0 -179,1 -179,1 179,0 179))", 24619443710.338505, 0.02
                          "POLYGON((86 -135,86 -45,86 45,86 135,86 -135))", 399528653827.0, 0.15
                          "POLYGON((60 11,60 11.00004,60.00006 11.00004,60.00006 11,60 11))", 14.936983800271788, 0.001
                          ("POLYGON((31.24193057326865 -79.15063812794283,31.38350391500911 -74.43152673659397,"
                           + "36.19699753418496 -75.75287792617165,35.39474859765565 -80.14165152012609,"
                           + "31.24193057326865 -79.15063812794283))"), 216075839442.07318, 0.2 ] do
                        match area text 4326L with
                        | VDouble value -> Expect.isLessThan (abs (value - expected)) tolerance text
                        | value -> failtestf "expected square meters for %s, got %A" text value

                    Expect.equal (call "ST_Area" [ VNull ]) VNull "NULL area"
                    for text, kind in [ "POINT(0 0)", "POINT"; "GEOMETRYCOLLECTION()", "GEOMCOLLECTION" ] do
                        Expect.throwsC (fun () -> area text 0L |> ignore) (function
                            | Fsdb.Functions.SqlError(3516, message) ->
                                Expect.equal message $"POLYGON/MULTIPOLYGON value is a geometry of unexpected type {kind} in st_area." text
                            | error -> failtestf "expected a geometry type error, got %A" error)

                    match call "ST_GeomFromText" [ VString withHole ] with
                    | VGeometry polygon ->
                        Expect.equal (call "ST_Area" [VBytes(geometryToMySqlBinary polygon)]) (VDouble 196.0) "binary polygon input"
                    | value -> failtestf "expected a polygon, got %A" value

                    for arguments, code in
                        [ [VString "bad"], 3037
                          [VBinaryLiteral(Convert.FromHexString "E7030000")], 3548
                          [VNull; VNull], 1582 ] do
                        Expect.throwsC (fun () -> call "ST_Area" arguments |> ignore) (function
                            | Fsdb.Functions.SqlError(actual, _) -> Expect.equal actual code "area diagnostic"
                            | error -> failtestf "expected SQL error %d, got %A" code error)

                testCase "ST_Centroid weighs the highest dimension of Cartesian geometry"
                <| fun _ ->
                    let centroid srid text =
                        call "ST_Centroid" [ call "ST_GeomFromText" [ VString text; VInt srid ] ]

                    for text, (x, y) in
                        [ "POINT(2 4)", (2.0, 4.0)
                          "MULTIPOINT((2 4),(4 8),(4 8))", (10.0 / 3.0, 20.0 / 3.0)
                          "LINESTRING(0 0,2 0,2 6)", (1.75, 2.25)
                          "LINESTRING(3 7,3 7,3 7)", (3.0, 7.0)
                          "MULTILINESTRING((0 0,2 0),(0 0,0 6))", (0.25, 2.25)
                          "POLYGON((0 0,10 0,10 10,0 10,0 0),(5 5,7 5,7 7,5 7,5 5))", (119.0 / 24.0, 119.0 / 24.0)
                          "MULTIPOLYGON(((0 0,2 0,2 2,0 2,0 0)),((4 0,8 0,8 4,4 4,4 0)))", (5.0, 1.8)
                          "GEOMETRYCOLLECTION(POINT(90 90),GEOMETRYCOLLECTION(LINESTRING(0 0,4 0),MULTILINESTRING((0 0,0 2))))", (4.0 / 3.0, 1.0 / 3.0)
                          "GEOMETRYCOLLECTION(POINT(90 90),GEOMETRYCOLLECTION())", (90.0, 90.0) ] do
                        match centroid 3857L text with
                        | VGeometry { Srid = 3857; Shape = GPoint(actualX, actualY) } ->
                            Expect.isLessThan (abs (actualX - x)) 1e-12 text
                            Expect.isLessThan (abs (actualY - y)) 1e-12 text
                        | result -> failtestf "expected a projected point from %s, got %A" text result

                    Expect.equal (centroid 0L "GEOMETRYCOLLECTION(GEOMETRYCOLLECTION())") VNull "an empty collection returns NULL"
                    Expect.equal (call "ST_Centroid" [ VNull ]) VNull "NULL propagates"
                    match centroid 0L "MULTIPOINT(-1e308 0,-1e308 0,1e308 0)" with
                    | VGeometry point as value ->
                        let bytes = geometryToMySqlBinary point
                        Expect.equal (Convert.ToHexString bytes)
                            "000000000101000000000000000000F0FF0000000000000000" "point-sum overflow retains the MySQL binary value"
                        Expect.equal (call "ST_Centroid" [ value ]) value "a further centroid copies the point"
                        Expect.equal (call "ST_Centroid" [ VBytes bytes ]) value "the same point can arrive as binary"
                        Expect.equal (value |> toWire |> ofWire) value "the tagged format retains the point"
                        let writer = Fsdb.Binary.Writer()
                        encodeValue writer value
                        Expect.equal (decodeValue (Fsdb.Binary.Reader(writer.ToArray()))) value "WAL and snapshots retain the point"
                    | result -> failtestf "expected a point on overflow, got %A" result

                    for srid, text, code in
                        [ 0L, "POLYGON((1 1,2 2,3 3,1 1))", 3037
                          0L, "GEOMETRYCOLLECTION(LINESTRING(0 0,5 5),POLYGON((1 1,2 2,3 3,1 1)))", 3037
                          4326L, "POINT(2 4)", 3618
                          4326L, "GEOMETRYCOLLECTION()", 3618 ] do
                        Expect.throwsC (fun () -> centroid srid text |> ignore) (function
                            | Fsdb.Functions.SqlError(actual, _) -> Expect.equal actual code text
                            | error -> failtestf "expected SQL error %d, got %A" code error)

                testCase "MySQL spatial geohash encodes and decodes coordinates and points"
                <| fun _ ->
                    let encode x y length = call "ST_GeoHash" [ VDouble x; VDouble y; VInt length ]
                    Expect.equal (encode 0.0 0.0 8L) (VString "s0000000") "the midpoint goes into the upper half"
                    Expect.equal (encode 22.5 22.5 100L) (VString "s") "an exact cell center stops encoding"
                    Expect.equal (encode -180.0 -90.0 15L) (VString(String.replicate 15 "0")) "lower world boundary"
                    Expect.equal (encode 180.0 90.0 15L) (VString(String.replicate 15 "z")) "upper world boundary"

                    let point = call "ST_GeomFromText" [ VString "POINT(51.5 -0.1)"; VInt 4326L ]
                    Expect.equal (call "ST_GeoHash" [ point; VInt 12L ]) (VString "gcpuvxr1jzfd") "encode a WGS 84 point"
                    match point with
                    | VGeometry geometry ->
                        let binary = VEncodedString("binary", geometryToSqlBinary geometry)
                        Expect.equal (call "ST_GeoHash" [ binary; VInt 12L ]) (VString "gcpuvxr1jzfd") "preserve encoded geometry bytes"
                    | value -> failtestf "expected a WGS 84 point, got %A" value
                    let hash = VString "U4PRUYDQQVJ"
                    Expect.equal (call "ST_LatFromGeoHash" [ hash ]) (VDouble 57.64911) "case-insensitive latitude"
                    Expect.equal (call "ST_LongFromGeoHash" [ hash ]) (VDouble 10.40744) "case-insensitive longitude"
                    Expect.equal (call "ST_LongFromGeoHash" [ VString "0" ]) (VDouble -158.0) "round near the cell center"
                    let decoded srid = call "ST_PointFromGeoHash" [ hash; srid ]
                    Expect.equal (call "ST_AsText" [ decoded (VInt 4326L) ]) (VString "POINT(57.64911 10.40744)") "WGS 84 axis order"
                    Expect.equal (call "ST_AsText" [ decoded (VString "3857") ]) (VString "POINT(10.40744 57.64911)") "projected SRID labels the point"
                    Expect.equal (call "ST_LatFromGeoHash" [ VNull ]) VNull "NULL input"

                    let projected = call "ST_GeomFromText" [ VString "POINT(1 1)"; VInt 3857L ]
                    for name, args, code in
                        [ "ST_GeoHash", [ VDouble 181.0; VDouble 91.0; VInt 0L ], 1690
                          "ST_GeoHash", [ projected; VInt 6L ], 3682
                          "ST_GeoHash", [ VInt 5L; VInt 5L ], 3064
                          "ST_LatFromGeoHash", [ VInt 123L ], 3064
                          "ST_LongFromGeoHash", [ VString "s " ], 1411
                          "ST_PointFromGeoHash", [ VString "s"; VInt 4294967295L ], 3548 ] do
                        Expect.throwsC (fun () -> call name args |> ignore) (function
                            | Fsdb.Functions.SqlError(actual, _) -> Expect.equal actual code name
                            | error -> failtestf "expected SQL error %d, got %A" code error)

                testCase "ST_IsValid distinguishes simple planar geometry from invalid topology"
                <| fun _ ->
                    let geometry text = call "ST_GeomFromText" [ VString text ]
                    let valid text = call "ST_IsValid" [ geometry text ]

                    Expect.equal (valid "POINT(0 0)") (VInt 1L) "point"
                    Expect.equal (valid "GEOMETRYCOLLECTION EMPTY") (VInt 1L) "empty collection"
                    Expect.equal (valid "POLYGON((0 0,4 0,4 4,0 4,0 0),(1 1,3 1,3 3,1 3,1 1))") (VInt 1L) "interior hole"
                    Expect.equal (valid "POLYGON((0 0,2 2,0 2,2 0,0 0))") (VInt 0L) "self crossing ring"
                    Expect.equal (valid "POLYGON((0 0,4 0,4 4,0 4,0 0),(5 5,6 5,6 6,5 6,5 5))") (VInt 0L) "exterior hole"
                    Expect.equal (valid "POLYGON((0 0,4 0,4 4,0 4,0 0),(0 1,2 1,2 2,0 2,0 1))") (VInt 0L) "touching hole"
                    Expect.equal (valid "MULTIPOLYGON(((0 0,4 0,4 4,0 4,0 0)),((4 4,8 4,8 8,4 8,4 4)))") (VInt 1L) "vertex-touching components"
                    Expect.equal (valid "MULTIPOLYGON(((0 0,4 0,4 4,0 4,0 0)),((2 2,6 2,6 6,2 6,2 2)))") (VInt 0L) "overlapping components"
                    Expect.equal
                        (valid "MULTIPOLYGON(((0 0,10 0,10 10,0 10,0 0)),((0 0,1 0.1,0.1 1,0 0)))")
                        (VInt 0L)
                        "nested components sharing their first vertex"
                    Expect.equal
                        (valid "MULTIPOLYGON(((0 0,10 0,10 10,0 10,0 0),(2 2,8 2,8 8,2 8,2 2)),((3 3,4 3,3 4,3 3)))")
                        (VInt 1L)
                        "a separate component may occupy another component's hole"
                    Expect.equal (valid "MULTIPOINT((0 0),(0 0))") (VInt 1L) "duplicate point"
                    Expect.equal (valid "LINESTRING(0 0,-0.00 0,0.0 0)") (VInt 0L) "line without distinct points"

                testCase "ST_IsValid checks geographic points and linework"
                <| fun _ ->
                    let valid text =
                        let geometry = call "ST_GeomFromText" [ VString text; VInt 4326L ]
                        call "ST_IsValid" [ geometry ]

                    Expect.equal (valid "POINT(89 179)") (VInt 1L) "geographic point"
                    Expect.equal
                        (call "ST_IsValid" [ call "ST_GeomFromText" [ VString "LINESTRING(0 0,0 0)"; VInt 4258L ] ])
                        (VInt 0L)
                        "ETRS89 line uses the same distinct-point rule"
                    Expect.equal (valid "LINESTRING(0 179,0 -179)") (VInt 1L) "antimeridian line"
                    Expect.equal (valid "LINESTRING(0 0,0 0)") (VInt 0L) "zero-length line"
                    Expect.equal (valid "MULTIPOINT((0 0),(0 0))") (VInt 1L) "duplicate multipoint"
                    Expect.equal (valid "MULTILINESTRING((0 0,1 1),(1 1,2 2))") (VInt 1L) "multiline"
                    Expect.equal (valid "MULTILINESTRING((0 0,0 0))") (VInt 0L) "invalid multiline member"
                    Expect.equal (valid "GEOMETRYCOLLECTION EMPTY") (VInt 1L) "empty collection"
                    Expect.equal
                        (valid "GEOMETRYCOLLECTION(POINT(0 0),LINESTRING(0 0,1 1))")
                        (VInt 1L)
                        "linear collection"
                    Expect.equal
                        (valid "GEOMETRYCOLLECTION(POINT(0 0),LINESTRING(0 0,0 0))")
                        (VInt 0L)
                        "invalid linear collection member"

                testCase "long geographic segments sharing an endpoint touch without crossing"
                <| fun _ ->
                    let geometry text = call "ST_GeomFromText" [ VString text; VInt 4326L ]
                    for a, shared, b in
                        [ "-17.23251258 -93.57657163", "-1.62166186 119.40335360", "-27.07466083 -119.20350262"
                          "-18.55080030 -106.78530718", "-46.75993561 -168.06356989", "52.82896007 -8.93614044" ] do
                        for first in [ a + "," + shared; shared + "," + a ] do
                            for second in [ shared + "," + b; b + "," + shared ] do
                                let lines = [ geometry ("LINESTRING(" + first + ")"); geometry ("LINESTRING(" + second + ")") ]
                                Expect.equal (call "ST_Intersects" lines) (VInt 1L) "pinned MySQL 8.4.11 intersects at the shared endpoint"
                                Expect.equal (call "ST_Crosses" lines) (VInt 0L) "the contact is not an interior crossing"
                                Expect.equal (call "ST_Touches" lines) (VInt 1L) "endpoint contact is a touch in either direction"
                                Expect.equal (call "ST_Distance" lines) (VDouble 0.0) "touching lines have zero distance"
                    Expect.equal
                        (call "ST_IsValid" [ geometry "POLYGON((76.07820371 172.37962882,-17.23251258 -93.57657163,-1.62166186 119.40335360,-27.07466083 -119.20350262,76.07820371 172.37962882))" ])
                        (VInt 1L) "the shared endpoint does not invalidate the ring"

                testCase "long geographic nonadjacent segments cross in either direction"
                <| fun _ ->
                    let geometry text = call "ST_GeomFromText" [ VString text; VInt 4326L ]
                    let first = [ "13.81883866 96.65582728"; "-16.27065705 -81.50116582" ]
                    let second = [ "-5.47457294 82.28363800"; "57.65336721 169.58817054" ]
                    for a in [ first; List.rev first ] do
                        for b in [ second; List.rev second ] do
                            for left, right in [ a, b; b, a ] do
                                let line points = geometry ("LINESTRING(" + String.concat "," points + ")")
                                let lines = [ line left; line right ]
                                Expect.equal (call "ST_Intersects" lines) (VInt 1L) "pinned MySQL 8.4.11 crossing"
                                Expect.equal (call "ST_Crosses" lines) (VInt 1L) "interior crossing"
                                Expect.equal (call "ST_Touches" lines) (VInt 0L) "not an endpoint touch"
                                Expect.equal (call "ST_Distance" lines) (VDouble 0.0) "crossing distance"
                    Expect.equal
                        (call "ST_IsValid" [ geometry "POLYGON((13.81883866 96.65582728,-16.27065705 -81.50116582,-5.47457294 82.28363800,57.65336721 169.58817054,13.81883866 96.65582728))" ])
                        (VInt 0L) "nonadjacent crossing invalidates the ring"

                testCase "ST_IsValid uses geodesic crossings for simple geographic polygons"
                <| fun _ ->
                    let valid text =
                        call "ST_IsValid" [ call "ST_GeomFromText" [ VString text; VInt 4326L ] ]
                    Expect.equal (valid "POLYGON((0 0,0 2,2 2,2 0,0 0))") (VInt 1L) "simple square"
                    Expect.equal (valid "POLYGON((0 0,2 2,0 2,2 0,0 0))") (VInt 0L) "crossed ring"
                    Expect.equal (valid "POLYGON((0 179,1 -179,2 179,0 179))") (VInt 1L) "antimeridian triangle"
                    Expect.equal (valid "POLYGON((0 0,0 2,0 2,2 2,2 0,0 0))") (VInt 1L) "adjacent duplicate vertex"
                    Expect.equal (valid "POLYGON((0 0,0 2,2 2,0 2,2 0,0 0))") (VInt 0L) "nonadjacent duplicate vertex"
                    Expect.equal (valid "POLYGON((0 0,0 2,0 1,2 0,0 0))") (VInt 0L) "adjacent edges must not backtrack"
                    Expect.equal (valid "POLYGON((0 0,1 1,2 2,0 0))") (VInt 1L) "collinear ring"
                    Expect.equal
                        (valid "POLYGON((-61.89917942 -72.77188666,-2.52611056 -49.81594459,-2.21090959 136.19729698,-36.61698428 -114.44363263,-61.89917942 -72.77188666))")
                        (VInt 0L)
                        "ellipsoidal crossing near a long edge"
                    Expect.equal
                        (valid "GEOMETRYCOLLECTION(POINT(0 0),POLYGON((0 0,0 2,2 0,0 0)))")
                        (VInt 1L)
                        "collection of supported shapes"
                    Expect.equal
                        (valid "POLYGON((0 0,0 4,4 4,4 0,0 0),(1 1,2 1,1 2,1 1))")
                        (VInt 1L) "geographic hole"
                    Expect.equal (valid "MULTIPOLYGON(((0 0,0 2,2 0,0 0)))") (VInt 1L) "geographic multipart polygon"

                testCase "geographic polygon validity checks holes contacts and multipart interiors"
                <| fun _ ->
                    let valid text =
                        call "ST_IsValid" [ call "ST_GeomFromText" [ VString text; VInt 4326L ] ]
                    let shell = "(0 0,0 10,10 10,10 0,0 0)"
                    let hole = "(2 2,2 4,4 4,4 2,2 2)"
                    let polarShell = "(80 -120,80 0,80 120,80 -120)"
                    let polarHole = "(85 -120,85 0,85 120,85 -120)"
                    let polygon rings = "POLYGON(" + String.concat "," rings + ")"
                    let multi polygons =
                        "MULTIPOLYGON(" + (polygons |> List.map (fun rings -> "(" + String.concat "," rings + ")") |> String.concat ",") + ")"
                    let cases =
                        [ polygon [ shell; hole ], 1L
                          polygon [ "(0 0,0 0.00000000000001,1 1,0 0)" ], 0L
                          polygon [ "(0 0,0 0.00000000000001,1 1,1 -1,0 0)" ], 1L
                          polygon [ shell; "(12 12,12 14,14 14,14 12,12 12)" ], 0L
                          polygon [ shell; "(0 0,1 2,2 1,0 0)" ], 1L
                          polygon [ shell; "(0 2,0 4,2 4,2 2,0 2)" ], 0L
                          polygon [ shell; hole; "(4 2,4 4,6 4,6 2,4 2)" ], 0L
                          polygon [ shell; "(1 0,2 2,3 0,2 -2,1 0)" ], 0L
                          polygon [ shell; "(5 0,8 5,5 10,2 5,5 0)" ], 0L
                          polygon [ shell; "(2 0,5 2,2 4,2 0)"; "(8 0,8 4,5 2,8 0)" ], 0L
                          polygon [ shell; "(2 2,2 6,6 6,6 2,2 2)"; "(3 3,3 4,4 4,4 3,3 3)" ], 0L
                          polygon [ shell; "(5 5,7 4,7 6,5 5)"; "(5 5,4 7,3 6,5 5)"; "(5 5,3 3,5 3,5 5)" ], 1L
                          multi [ [ shell; "(2 2,2 8,8 8,8 2,2 2)" ]; [ "(3 3,3 4,4 4,4 3,3 3)" ] ], 1L
                          multi [ [ shell ]; [ hole ] ], 0L
                          multi [ [ shell ]; [ "(0 5,5 10,5 0,0 5)" ] ], 0L
                          multi [ [ "(0 0,0 10,10 5,0 0)" ]; [ "(0 0,-1 4,0 10,-3 10,-3 0,0 0)" ] ], 1L
                          multi [ [ polarShell; polarHole ]; [ "(87 -120,87 0,87 120,87 -120)" ] ], 0L
                          multi [ [ polarShell; "(85 180,85 -120,85 -60,85 0,85 60,85 120,85 180)" ]; [ polarHole ] ], 1L
                          multi [ [ polarShell; polarHole ]; [ "(84 -1,84.01 -1,84 -0.99,84 -1)" ] ], 1L ]
                    for text, expected in cases do
                        Expect.equal (valid text) (VInt expected) ("pinned MySQL 8.4.11: " + text)

                testCase "geographic multipolygon validity distinguishes rounded edge contacts from overlap"
                <| fun _ ->
                    let right = "(5.23267894 -0.64950635,4.33267894 2.10049365,3.7426418299900632 1.969601469487996,5.23267894 -0.64950635)"
                    let lobe tip = $"({tip},1.23267894 -0.49950635,4.23267894 -0.39950635,{tip})"
                    expectGeographicPair 1L (lobe "3.7426418299900632 1.969601469487996") right
                    expectGeographicPair 0L (lobe "3.7426418299900783 1.969601469487996") right
                    expectGeographicPair 0L (lobe "3.7426418301 1.969601469487996") right
                    expectGeographicPair 1L (lobe "3.7426418299900632 1.969601469487796") right
                    expectGeographicPair 0L (lobe "3.7426418299900632 1.9696014694879809") right

                    let north = "(0.0000000001 0,1 2,-1 2,0.0000000001 0)"
                    let south = "(0 0,-1 -1,1 -1,0 0)"
                    expectGeographicPair 1L north "(0 0,-1 -2,1 -2,0 0)"
                    expectGeographicPair 0L north south
                    expectGeographicPair 0L "(-0.0000000001 -0.0000000001,1 2,-1 2,-0.0000000001 -0.0000000001)" south
                    expectGeographicPair 1L "(0.000000001 0,-0.00000001 -0.00000001,0 1,0.000000001 0)" south

                    let west tip = $"(0 0,-1 2,-3 0,-1 -2,{tip},0 0)"
                    let east = "(0 0,1 -1,1 1,0 0)"
                    expectGeographicPair 1L (west "0 -0.0000000001") east
                    expectGeographicPair 0L (west "0.0000000001 0") east
                    expectGeographicPair 0L (west "0.000001 0") east

                    let shared = "98.35131744062943 -11.49819400405076"
                    let close = "98.35131744058366 -11.498194004050555"
                    expectGeographicPair 1L $"(101 -12,{shared},{close},98 -10,99 -9,101 -12)" $"(99 -12,{shared},97 -12,99 -12)"

                testCase "geographic multipolygon validity checks both bearings at nearly equal upper tips"
                <| fun _ ->
                    let upper = "(3.95 1.2,4 1,5 0.4,3.95 1.2)"
                    let lower tip = $"(4.1 0.6,{tip},2.5 1.9,4.1 0.6)"
                    expectGeographicPair 1L upper (lower "4 1")
                    expectGeographicPair 1L upper (lower "3.999999999999999 1")
                    expectGeographicPair 0L upper (lower "4.000000000000001 0.9999999999999998")

                    let left = "(-1 2,0 0,2 -1,-1 2)"
                    let shifted x = $"(-1 -2,{x} 0,-2 1,-1 -2)"
                    expectGeographicPair 1L left (shifted "-0.00000000000001")
                    expectGeographicPair 1L left (shifted "0")
                    expectGeographicPair 0L left (shifted "0.00000000000001")
                    expectGeographicPair 1L left (shifted "0.00000000000002")

                    expectGeographicPair 1L
                        "(6 58,6.2645643024407605 55.844377710914785,9 55,6 58)"
                        "(7 55,6.26456430244076 55.84437771091479,4 57,7 55)"

                    expectGeographicPair 1L
                        "(-6.92 4.702,-6.404460077913884 3.422415011751454,-4.0246 0.9493,-6.92 4.702)"
                        "(-6 2,-6.404460077913883 3.4224150117514545,-8 0,-6 2)"

                    expectGeographicPair 1L
                        "(-88 -77,-88.19848325238746 -80.97819683238131,-87 -81,-88 -77)"
                        "(-87 -84,-88.19848325238748 -80.9781968323813,-90 -81,-87 -84)"

                    // The adjacent vertices compare equal by angle even though
                    // the inverse distance rounds up.
                    expectGeographicPair 1L
                        "(150 13,150 12,149 14,150.55398728698339 13.83672941096512,150 13)"
                        "(149 15,153 13,150.5539872869834 13.836729410965127,150.55398728698339 13.836729410965129,149 15)"

                testCase "geographic multipolygon validity follows the long arcs beside a collapsed edge"
                <| fun _ ->
                    let north x = $"(0.000000001 0,0.00000001 0,{x} 1,0.000000001 0)"
                    let south = "(0 0,-1 -1,1 -1,0 0)"
                    expectGeographicPair 0L south (north "0")
                    expectGeographicPair 1L south (north "1")
                    expectGeographicPair 0L "(0 0,-1 -2,1 -2,0 0)" (north "-1")

                testCase "geographic multipolygon validity keeps a rounded exterior touch beside a short edge"
                <| fun _ ->
                    let south = "(0 0,-1 -1,1 -1,0 0)"
                    let north = "(-0.000000001 0,0.00000001 -0.00000001,-2 1,-0.000000001 0)"
                    expectGeographicPair 1L south north

                    // The far vertex lies on the continuation of the incoming arc.
                    let aligned = "(0.000000001 0,0.00000001 0,-1 1,0.000000001 0)"
                    expectGeographicPair 1L south aligned

                    // The far vertex sees the opposite turn from the area-based winding.
                    expectGeographicPair 1L
                        "(94.4 73.56,93.49 75.85,94.022840995698 76.13730932680045,94.4 73.56)"
                        "(92.1 77.16,94.02284099569313 76.1373093267974,94.02284099569772 76.13730932680036,92.1 77.16)"

                    // A touch on one side of the short edge cannot excuse
                    // a crossing on the other.
                    expectGeographicPair 0L
                        "(-146 -51,-149 -50,-146.8648127246885 -49.60447264512282,-146 -51)"
                        "(-149 -49,-146 -48,-146.86481272468512 -49.604472645122435,-146.8648127246882 -49.60447264512313,-149 -49)"

                testCase "geometry validity rejects malformed in-memory component shapes"
                <| fun _ ->
                    let geometry shape = { Srid = 0; Shape = shape }

                    Expect.isFalse (geometry (GLineString [ (0.0, 0.0) ]) |> geometryIsValidPlanar) "short line"
                    Expect.isFalse (geometry (GLineString [ (0.0, 0.0); (0.0, 0.0) ]) |> geometryIsValidPlanar) "repeated line point"
                    Expect.isFalse (geometry (GMultiLineString [ [ (0.0, 0.0) ] ]) |> geometryIsValidPlanar) "short line"
                    Expect.isFalse (geometry (GMultiLineString [ [ (0.0, 0.0); (0.0, 0.0) ] ]) |> geometryIsValidPlanar) "repeated line point"
                    Expect.isFalse (geometry (GMultiPolygon [ [] ]) |> geometryIsValidPlanar) "missing shell" ]

          testList
              "mysqlTypeOf"
              [ testCase "VInt reports LONGLONG, so mysqlnd converts it to a native PHP int"
                <| fun _ -> Expect.equal (mysqlTypeOf (VInt 1L)) TypeLongLong "int"

                testCase "VDouble reports DOUBLE"
                <| fun _ -> Expect.equal (mysqlTypeOf (VDouble 1.5)) TypeDouble "double"

                testCase "VDecimal reports NEWDECIMAL"
                <| fun _ -> Expect.equal (mysqlTypeOf (VDecimal 12.5M)) TypeNewDecimal "decimal"

                testCase "VString reports VAR_STRING"
                <| fun _ -> Expect.equal (mysqlTypeOf (VString "hi")) TypeVarString "string"

                testCase "VBytes reports BLOB so clients preserve raw bytes"
                <| fun _ -> Expect.equal (mysqlTypeOf (VBytes [| 0uy; 255uy |])) TypeBlob "bytes"

                testCase "VDate reports DATE"
                <| fun _ -> Expect.equal (mysqlTypeOf (VDate(DateOnly(2024, 3, 5)))) TypeDate "date"

                testCase "VDateTime reports DATETIME"
                <| fun _ ->
                    Expect.equal (mysqlTypeOf (VDateTime(DateTime(2024, 3, 5, 13, 45, 9)))) TypeDateTime "datetime"

                testCase "VTime reports TIME"
                <| fun _ ->
                    let time = tryParseTimeValue "01:02:03" |> Option.get
                    Expect.equal (mysqlTypeOf (VTime time)) TypeTime "time"

                testCase "VNull falls back to VAR_STRING — NULL round-trips regardless of declared type"
                <| fun _ -> Expect.equal (mysqlTypeOf VNull) TypeVarString "null" ]

          testList
              "compare"
              [ testCase "NULL sorts before every other value"
                <| fun _ ->
                    Expect.isLessThan (compare VNull (VInt 0L)) 0 "null < int"
                    Expect.isLessThan (compare VNull (VString "")) 0 "null < string"

                testCase "NULL equals NULL under compare"
                <| fun _ -> Expect.equal (compare VNull VNull) 0 "null = null"

                testCase "two ints compare numerically"
                <| fun _ -> Expect.isLessThan (compare (VInt 2L) (VInt 10L)) 0 "2 < 10"

                testCase "a number vs. a numeric string compares in the numeric domain"
                <| fun _ -> Expect.equal (compare (VInt 1L) (VString "1")) 0 "1 = '1'"

                testCase "integer comparisons with numeric strings remain exact above double precision"
                <| fun _ ->
                    let first = 122284105097302016UL
                    let second = 122284105097302017UL
                    Expect.isLessThan (compare (VUInt first) (VString(string second))) 0 "adjacent unsigned ids remain distinct"
                    Expect.isGreaterThan (compare (VString(string second)) (VInt(int64 first))) 0 "comparison is symmetric"

                testCase "integer and DOUBLE comparison keeps distinct high-precision keys"
                <| fun _ ->
                    let bound = VDouble 9007199254740992.0
                    Expect.equal (compareIntegerToDouble 9007199254740992I 9007199254740992.0) 0 "exact integer key"
                    Expect.isGreaterThan (compareIntegerToDouble 9007199254740993I 9007199254740992.0) 0 "adjacent integer key"
                    Expect.equal (compare (VInt 9007199254740993L) bound) 0 "generic DOUBLE comparison remains approximate"
                    Expect.isLessThan (compareIntegerToDouble 1I 1.5) 0 "fractional positive bound"
                    Expect.isGreaterThan (compareIntegerToDouble -1I -1.5) 0 "fractional negative bound"

                testCase "decimal index boundaries retain exact DOUBLE ordering"
                <| fun _ ->
                    let boundary = 9007199254740992.0
                    Expect.isLessThan (compareDecimalToDouble 9007199254740991.99M boundary) 0 "decimal below binary boundary"
                    Expect.equal (compareDecimalToDouble 9007199254740992.00M boundary) 0 "decimal on binary boundary"
                    Expect.isGreaterThan (compareDecimalToDouble 9007199254740992.01M boundary) 0 "decimal above binary boundary"
                    Expect.isLessThan (compareDecimalToDouble -1.51M -1.5) 0 "negative decimal below bound"
                    Expect.isGreaterThan (compareDecimalToDouble -1.49M -1.5) 0 "negative decimal above bound"
                    Expect.isGreaterThan (compareDecimalToDouble 0.0000000000000000000000000001M 0.0) 0 "small positive decimal"

                testCase "numeric-string coercion beats lexical string ordering"
                <| fun _ ->
                    // '9' < '10' lexically but 9 > 10 is false numerically.
                    Expect.isLessThan (compare (VString "9") (VInt 10L)) 0 "'9' < 10 numerically"

                testCase "two strings compare lexically, not numerically"
                <| fun _ -> Expect.isGreaterThan (compare (VString "9") (VString "10")) 0 "'9' > '10' lexically"

                testCase "decimals compare exactly, without float rounding"
                <| fun _ -> Expect.equal (compare (VDecimal 1.10M) (VDecimal 1.1M)) 0 "1.10 = 1.1"

                testCase "BIT values compare exactly across the signed and unsigned boundary"
                <| fun _ ->
                    let highBit = VBit(64, 0x8000000000000000UL)
                    Expect.isGreaterThan (compare highBit (VInt Int64.MaxValue)) 0 "BIT value exceeds signed max"
                    Expect.isLessThan (compare highBit (VUInt 0x8000000000000001UL)) 0 "BIT value precedes the next unsigned integer"
                    Expect.equal (compare highBit (VDecimal 9223372036854775808m)) 0 "BIT value matches its exact decimal"
                    Expect.equal (compare highBit (VString "9223372036854775808")) 0 "BIT value matches its exact numeric string"
                    Expect.equal (compare highBit (VBytes [| 0x80uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 1uy |])) 0 "BIT value follows MySQL binary numeric coercion"
                    Expect.equal (compare (VBit(1, 1UL)) (VBytes [| 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 1uy |])) 0 "BIT value accepts a wide binary literal"
                    Expect.equal (compare (VBit(8, 0x41UL)) (VBytes [| 0x41uy |])) 0 "BIT value matches identical bytes"
                    Expect.equal (compare (VBit(8, 0x41UL)) (VBytes [| 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0uy; 0x41uy |])) 0 "BIT byte coercion ignores leading zeroes"
                    Expect.isLessThan (compare (VBit(8, 0x41UL)) (VBytes [| 0x61uy |])) 0 "BIT bytes compare exactly"

                testCase "dates compare chronologically"
                <| fun _ ->
                    Expect.isLessThan
                        (compare (VDate(DateOnly(2024, 1, 1))) (VDate(DateOnly(2024, 6, 1))))
                        0
                        "jan < jun"

                testCase "times compare by signed duration"
                <| fun _ ->
                    let negative = tryParseTimeValue "-01:02:03" |> Option.get |> VTime
                    let long = tryParseTimeValue "25:00:00" |> Option.get |> VTime
                    Expect.isLessThan (compare negative long) 0 "negative precedes positive"
                    Expect.isGreaterThan (compare long (VString "02:00:00")) 0 "time strings are temporal bounds"

                testCase "partial zero dates sort before complete dates"
                <| fun _ ->
                    let zero = VZeroDate(tryZeroDate 2020 0 1 |> Option.get)
                    Expect.isLessThan (compare zero (VDate(DateOnly(2020, 1, 1)))) 0 "zero month precedes January"

                testCase "zero dates compare with zero datetimes as their midnight values"
                <| fun _ ->
                    let date = tryZeroDate 2020 1 0 |> Option.get
                    let midnight = tryZeroDateTime date 0 0 0 0 |> Option.get
                    let noon = tryZeroDateTime date 12 0 0 0 |> Option.get
                    Expect.equal (compare (VZeroDate date) (VZeroDateTime midnight)) 0 "midnight matches the date"
                    Expect.isLessThan (compare (VZeroDate date) (VZeroDateTime noon)) 0 "date precedes noon"

                testCase "zero components do not permit impossible calendar days"
                <| fun _ ->
                    Expect.isNone (tryZeroDate 0 2 31) "zero year still has February's calendar limit"
                    Expect.isSome (tryZeroDate 2020 0 31) "zero month permits day 31"
                    Expect.isNone (tryZeroDate 2020 0 32) "day 32 is never valid"

                testCase "a partial zero date compares with text without converting through DateTime"
                <| fun _ ->
                    let date = VZeroDate(tryZeroDate 2020 0 1 |> Option.get)
                    Expect.isLessThan (compare date (VString "2020-01-01")) 0 "zero month precedes January"

                testCase "string comparison is case-insensitive, matching utf8mb4_0900_ai_ci"
                <| fun _ -> Expect.equal (compare (VString "a") (VString "A")) 0 "'a' = 'A'"

                testCase "string comparison treats trailing spaces as significant, matching utf8mb4_0900_ai_ci's NO PAD"
                <| fun _ ->
                    Expect.equal (compare (VString "a") (VString "a ")) -1 "'a' < 'a '"
                    Expect.equal (compare (VString "a ") (VString "a")) 1 "'a ' > 'a'"

                testTheory
                    "character set codecs match MySQL byte encodings"
                    [ "cp1250", "Zażółć", "5A61BFF3B3E6"
                      "cp1251", "Привет", "CFF0E8E2E5F2"
                      "cp932", "日本", "93FA967B"
                      "euckr", "한글", "C7D1B1DB"
                      "gb18030", "中文", "D6D0CEC4"
                      "big5", "中文", "A4A4A4E5"
                      "greek", "Ελλάδα", "C5EBEBDCE4E1"
                      "hebrew", "שלום", "F9ECE5ED"
                      "koi8r", "Привет", "F0D2C9D7C5D4"
                      "latin2", "Zażółć", "5A61BFF3B3E6"
                      "armscii8", "Հայ", "D0B3DB"
                      "dec8", "Œÿ", "D7FD"
                      "geostd8", "ქართული", "D8C0D2C8D6CBC9"
                      "gb2312", "中文", "D6D0CEC4"
                      "hp8", "Àÿ", "A1EF"
                      "keybcs2", "Příliš žluťoučký", "50A9A16C69A820916C759F6F75876B98"
                      "sjis", "日本", "93FA967B"
                      "swe7", "ÄÖÅäöå", "5B5C5D7B7C7D"
                      "tis620", "ไทย", "E4B7C2"
                      "ujis", "日本", "C6FCCBDC"
                      "utf16", "😀", "D83DDE00"
                      "utf16le", "😀", "3DD800DE"
                      "utf32", "😀", "0001F600" ]
                    <| fun (charset, value, expected) ->
                        Expect.equal (Fsdb.Charset.encode charset value |> Convert.ToHexString) expected charset

                testCase "character set descriptors govern transcoding and LOAD DATA eligibility"
                <| fun _ ->
                    Expect.equal (Fsdb.Charset.transcodeText "cp1251" "Привет😀") "Привет?" "unencodable scalars are replaced once"
                    Expect.equal (Fsdb.Charset.transcodeText "ucs2" "a😀b") "a?b" "UCS-2 rejects supplementary scalars"
                    Expect.equal (Fsdb.Charset.decodeLoadData "cp1251" [| 0xCFuy; 0xF0uy; 0xE8uy; 0xE2uy; 0xE5uy; 0xF2uy |]) (Ok "Привет") "legacy file bytes decode strictly"
                    Expect.equal (Fsdb.Charset.decodeLoadData "armscii8" [| 0xD0uy; 0xB3uy; 0xDBuy |]) (Ok "Հայ") "ARMSCII-8 file bytes decode strictly"
                    Expect.equal (Fsdb.Charset.decodeLoadData "dec8" [| 0xD7uy; 0xFDuy |]) (Ok "Œÿ") "DEC Multinational bytes decode strictly"
                    Expect.equal (Fsdb.Charset.decodeLoadData "geostd8" [| 0xD8uy; 0xC0uy; 0xD2uy; 0xC8uy; 0xD6uy; 0xCBuy; 0xC9uy |]) (Ok "ქართული") "GEOSTD8 file bytes decode strictly"
                    Expect.equal (Fsdb.Charset.decodeLoadData "gb2312" [| 0xD6uy; 0xD0uy; 0xCEuy; 0xC4uy |]) (Ok "中文") "GB2312 file bytes decode strictly"
                    Expect.equal (Fsdb.Charset.decodeLoadData "hp8" [| 0xA1uy; 0xEFuy |]) (Ok "Àÿ") "HP Roman-8 file bytes decode strictly"
                    Expect.equal (Fsdb.Charset.decodeLoadData "keybcs2" [| 0x50uy; 0xA9uy; 0xA1uy |]) (Ok "Pří") "Kamenický file bytes decode strictly"
                    Expect.equal (Fsdb.Charset.decodeLoadData "sjis" [| 0x93uy; 0xFAuy; 0x96uy; 0x7Buy |]) (Ok "日本") "Shift-JIS file bytes decode strictly"
                    Expect.equal (Fsdb.Charset.decodeLoadData "swe7" [| 0x5Buy; 0x5Cuy; 0x5Duy |]) (Ok "ÄÖÅ") "Swedish IA5 bytes retain their national replacements"
                    Expect.equal (Fsdb.Charset.decodeLoadData "tis620" [| 0xE4uy; 0xB7uy; 0xC2uy |]) (Ok "ไทย") "TIS-620 file bytes decode strictly"
                    Expect.isError (Fsdb.Charset.decodeLoadData "gb2312" [| 0x81uy; 0x40uy |]) "GBK-only bytes are not GB2312"
                    Expect.isError (Fsdb.Charset.decodeLoadData "dec8" [| 0xA4uy |]) "undefined DEC bytes are rejected"
                    Expect.isError (Fsdb.Charset.decodeLoadData "geostd8" [| 0x81uy |]) "undefined GEOSTD8 bytes are rejected"
                    Expect.isError (Fsdb.Charset.decodeLoadData "hp8" [| 0xFFuy |]) "undefined HP Roman-8 bytes are rejected"
                    Expect.isError (Fsdb.Charset.decodeLoadData "sjis" [| 0x87uy; 0x40uy |]) "CP932-only bytes are not Shift-JIS"
                    Expect.isError (Fsdb.Charset.decodeLoadData "sjis" [| 0xFBuy; 0xFCuy |]) "IBM extension bytes are not Shift-JIS"
                    Expect.isError (Fsdb.Charset.decodeLoadData "tis620" [| 0xA0uy |]) "undefined TIS-620 bytes are rejected"
                    Expect.isFalse (Fsdb.Charset.supportsLoadData "utf16") "MySQL forbids UTF-16 LOAD DATA input"

                testCase "binary collations keep unrepresentable text distinct"
                <| fun _ ->
                    let ascii = Fsdb.Collation.tryFind "ascii_bin" |> Option.get
                    Expect.isFalse (ascii.Equals "?" "é") "replacement bytes do not create equality"
                    Expect.notEqual (ascii.KeyOf "?") (ascii.KeyOf "é") "replacement bytes do not collide as index keys"

                    let utf8mb3 = Fsdb.Collation.tryFind "utf8mb3_bin" |> Option.get
                    Expect.isFalse (utf8mb3.Equals "😀" "💣") "unsupported supplementary scalars remain distinct"
                    Expect.notEqual (utf8mb3.KeyOf "😀") (utf8mb3.KeyOf "💣") "supplementary index keys remain distinct"

                    let utf8mb4 = Fsdb.Collation.tryFind "utf8mb4_bin" |> Option.get
                    Expect.isFalse
                        (utf8mb4.CharEquals "😀".[1] "💣".[1])
                        "isolated surrogate comparisons retain their code-unit distinction"

                // Every expectation below was verified against a live MySQL
                // 8.4 (utf8mb4_0900_ai_ci, the server default) — equality is
                // primary-weight based (accents and case fold; digraphs
                // expand), so indexes/unique keys/joins match MySQL exactly.
                testTheory
                    "the registry resolves every utf8mb4 collation MySQL 8.4 ships"
                    [ "utf8mb4_0900_ai_ci"; "utf8mb4_0900_as_ci"; "utf8mb4_0900_as_cs"; "utf8mb4_0900_bin"
                      "utf8mb4_bin"; "utf8mb4_general_ci"; "utf8mb4_unicode_ci"; "utf8mb4_unicode_520_ci"
                      "utf8mb4_da_0900_ai_ci"; "utf8mb4_da_0900_as_cs"
                      "utf8mb4_nb_0900_ai_ci"; "utf8mb4_nb_0900_as_cs"
                      "utf8mb4_nn_0900_ai_ci"; "utf8mb4_nn_0900_as_cs"
                      "utf8mb4_sv_0900_ai_ci"; "utf8mb4_sv_0900_as_cs"
                      "utf8mb4_de_pb_0900_ai_ci"; "utf8mb4_de_pb_0900_as_cs"
                      "utf8mb4_tr_0900_ai_ci"; "utf8mb4_tr_0900_as_cs"
                      "utf8mb4_es_0900_ai_ci"; "utf8mb4_es_0900_as_cs"; "utf8mb4_es_trad_0900_ai_ci"; "utf8mb4_es_trad_0900_as_cs"
                      "utf8mb4_is_0900_ai_ci"; "utf8mb4_is_0900_as_cs"
                      "utf8mb4_et_0900_ai_ci"; "utf8mb4_et_0900_as_cs"
                      "utf8mb4_pl_0900_ai_ci"; "utf8mb4_pl_0900_as_cs"
                      "utf8mb4_ro_0900_ai_ci"; "utf8mb4_ro_0900_as_cs"
                      "utf8mb4_ru_0900_ai_ci"; "utf8mb4_ru_0900_as_cs"
                      "utf8mb4_sk_0900_ai_ci"; "utf8mb4_sk_0900_as_cs"
                      "utf8mb4_sl_0900_ai_ci"; "utf8mb4_sl_0900_as_cs"
                      "utf8mb4_vi_0900_ai_ci"; "utf8mb4_vi_0900_as_cs"
                      "utf8mb4_bg_0900_ai_ci"; "utf8mb4_bg_0900_as_cs"
                      "utf8mb4_bs_0900_ai_ci"; "utf8mb4_bs_0900_as_cs"
                      "utf8mb4_cs_0900_ai_ci"; "utf8mb4_cs_0900_as_cs"
                      "utf8mb4_eo_0900_ai_ci"; "utf8mb4_eo_0900_as_cs"
                      "utf8mb4_gl_0900_ai_ci"; "utf8mb4_gl_0900_as_cs"
                      "utf8mb4_hr_0900_ai_ci"; "utf8mb4_hr_0900_as_cs"
                      "utf8mb4_hu_0900_ai_ci"; "utf8mb4_hu_0900_as_cs"
                      "utf8mb4_la_0900_ai_ci"; "utf8mb4_la_0900_as_cs"
                      "utf8mb4_lt_0900_ai_ci"; "utf8mb4_lt_0900_as_cs"
                      "utf8mb4_lv_0900_ai_ci"; "utf8mb4_lv_0900_as_cs"
                      "utf8mb4_mn_cyrl_0900_ai_ci"; "utf8mb4_mn_cyrl_0900_as_cs"
                      "utf8mb4_sr_latn_0900_ai_ci"; "utf8mb4_sr_latn_0900_as_cs"
                      "utf8mb4_ja_0900_as_cs"; "utf8mb4_ja_0900_as_cs_ks"; "utf8mb4_zh_0900_as_cs"
                      "utf8mb4_danish_ci"; "utf8mb4_swedish_ci"; "utf8mb4_german2_ci"
                      "utf8mb4_spanish_ci"; "utf8mb4_spanish2_ci"; "utf8mb4_turkish_ci"; "utf8mb4_icelandic_ci"
                      "utf8mb4_estonian_ci"; "utf8mb4_polish_ci"; "utf8mb4_romanian_ci"; "utf8mb4_roman_ci"
                      "utf8mb4_croatian_ci"; "utf8mb4_czech_ci"; "utf8mb4_esperanto_ci"; "utf8mb4_hungarian_ci"
                      "utf8mb4_latvian_ci"; "utf8mb4_lithuanian_ci"; "utf8mb4_persian_ci"; "utf8mb4_sinhala_ci"
                      "utf8mb4_slovak_ci"; "utf8mb4_slovenian_ci"; "utf8mb4_vietnamese_ci" ]
                    <| fun name ->
                        Expect.isTrue (Fsdb.Collation.tryFind name |> Option.isSome) (sprintf "registry resolves %s" name)

                testTheory
                    "the 0900 sensitivity matrix folds exactly what its name says"
                    [ "utf8mb4_0900_ai_ci", "å", "a", true
                      "utf8mb4_0900_as_ci", "å", "a", false
                      "utf8mb4_0900_as_cs", "å", "a", false
                      "utf8mb4_0900_as_ci", "A", "a", true
                      "utf8mb4_0900_as_cs", "A", "a", false
                      "utf8mb4_0900_ai_ci", "A", "a", true
                      "utf8mb4_0900_bin", "a", "A", false
                      "utf8mb4_0900_bin", "å", "a", false ]
                    <| fun (name, x, y, expectedEqual) ->
                        let col = Fsdb.Collation.tryFind name |> Option.get
                        Expect.equal (col.Equals x y) expectedEqual (sprintf "%s: %s = %s" name x y)

                testTheory
                    "pad attributes: PAD SPACE folds trailing spaces in equality, NO PAD keeps them"
                    [ "utf8mb4_unicode_ci", true; "utf8mb4_general_ci", true; "utf8mb4_bin", true
                      "utf8mb4_0900_ai_ci", false; "utf8mb4_0900_bin", false; "utf8mb4_da_0900_ai_ci", false ]
                    <| fun (name, expectedEqual) ->
                        let col = Fsdb.Collation.tryFind name |> Option.get
                        Expect.equal (col.Equals "a" "a ") expectedEqual (sprintf "%s: 'a' = 'a '" name)

                testTheory
                    "legacy Unicode PAD SPACE trims collation-equivalent trailing spaces"
                    [ "utf8mb4_unicode_ci"; "utf8mb4_unicode_520_ci" ]
                    <| fun name ->
                        let col = Fsdb.Collation.tryFind name |> Option.get
                        for suffix in [ " "; "\u00a0"; "\u2000"; "\u2001"; "\u2002"; "\u2003"
                                        "\u2004"; "\u2005"; "\u2006"; "\u2007"; "\u2008"; "\u2009"
                                        "\u200a"; "\u202f"; "\u205f"; "\u3000"; "\u200c" ] do
                            let padded = "生" + suffix
                            Expect.isTrue (col.Equals padded "生") (name + " trailing " + suffix)
                            Expect.equal (col.KeyOf padded) (col.KeyOf "生") (name + " key " + suffix)
                            Expect.equal (col.HashOf padded) (col.HashOf "生") (name + " hash " + suffix)
                        Expect.isFalse (col.Equals "\u3000生" "生") (name + " leading ideographic space")
                        Expect.isFalse (col.Equals "生\u1680" "生") (name + " ogham space remains weighted")
                        if name = "utf8mb4_unicode_520_ci" then
                            Expect.isFalse (col.Equals "生\u180e" "生") "Mongolian vowel separator remains weighted"
                            Expect.isFalse (col.Equals "\u180e" "\uE0A0\uE0A1") "literal marker cannot alias separator"

                testCase "UCA 9 accent-insensitive collation ignores Mongolian vowel separator"
                <| fun _ ->
                    let col = Fsdb.Collation.tryFind "utf8mb4_0900_ai_ci" |> Option.get
                    Expect.isTrue (col.Equals "生\u180e日" "生日") "U+180E has no primary weight"
                    Expect.equal (col.KeyOf "\u180e") (col.KeyOf "") "equality keys ignore U+180E"
                    Expect.equal (col.FullTextKeyOf "\u180e") (col.FullTextKeyOf "ﾞ") "ngram singleton marks share the empty primary weight"
                    Expect.isTrue (col.Equals "하늘" "하늘") "UCA 9 composes conjoining Jamo"
                    Expect.equal (col.FullTextKeyOf "하늘") (col.FullTextKeyOf "하늘") "composed and decomposed Hangul share an ngram key"

                testTheory "case-insensitive UCA 9 collations share fullwidth ASCII keys"
                    [ "utf8mb4_0900_ai_ci"; "utf8mb4_0900_as_ci" ]
                    <| fun name ->
                        let col = Fsdb.Collation.tryFind name |> Option.get
                        for code in 0x21 .. 0x7E do
                            let ascii = $"東{char code}京"
                            let fullwidth = $"東{char (code + 0xFEE0)}京"
                            Expect.isTrue (col.Equals ascii fullwidth) $"equality for {ascii}"
                            Expect.equal (col.KeyOf ascii) (col.KeyOf fullwidth) $"index key for {ascii}"
                            Expect.equal (col.FullTextKeyOf ascii) (col.FullTextKeyOf fullwidth) $"ngram key for {ascii}"

                testTheory "legacy Unicode collations keep Hangul Jamo distinct from syllables"
                    [ "utf8mb4_unicode_ci"; "utf8mb4_unicode_520_ci" ]
                    <| fun name ->
                        let col = Fsdb.Collation.tryFind name |> Option.get
                        Expect.isFalse (col.Equals "하" "하") "leading and vowel Jamo do not compose into a syllable"
                        Expect.isFalse (col.Equals "늘" "늘") "trailing Jamo remains a separate weight"
                        Expect.isFalse (col.Equals "하늘" "하늘") "Jamo sequence differs from composed Hangul"
                        Expect.isTrue (col.Equals "하" "ㅎㅏ") "compatibility Jamo share leading and vowel weights"
                        Expect.equal (col.KeyOf "하") (col.KeyOf "ㅎㅏ") "compatibility Jamo share index keys"
                        Expect.equal (col.HashOf "하") (col.HashOf "ㅎㅏ") "compatibility Jamo share hash keys"
                        Expect.isTrue (col.Equals "ᄂ" "ㄴ") "compatibility consonant shares leading weight"
                        Expect.isFalse (col.Equals "ᆯ" "ㄹ") "trailing and leading consonants differ"
                        Expect.isFalse (col.Equals "ᄒ" "\uE0B0\uE512") "literal marker cannot alias a Jamo key"

                testCase "Unicode 5.2 enclosed CJK equality shares index and hash keys"
                <| fun _ ->
                    let col = Fsdb.Collation.tryFind "utf8mb4_unicode_520_ci" |> Option.get
                    for enclosed, expanded in [ "\u3200", "(ᄀ)"; "\u3244", "問" ] do
                        Expect.isTrue (col.Equals enclosed expanded) (enclosed + " equals its expansion")
                        Expect.equal (col.KeyOf enclosed) (col.KeyOf expanded) "equality index keys agree"
                        Expect.equal (col.HashOf enclosed) (col.HashOf expanded) "equality hash keys agree"

                testCase "Unicode 5.2 distinguishes the two account-of signs"
                <| fun _ ->
                    let col = Fsdb.Collation.tryFind "utf8mb4_unicode_520_ci" |> Option.get
                    Expect.isFalse (col.Equals "℁" "⅍") "MySQL keeps the written signs distinct"
                    Expect.notEqual (col.KeyOf "℁") (col.KeyOf "⅍") "index keys are distinct"
                    Expect.notEqual (col.FullTextKeyOf "℁") (col.FullTextKeyOf "⅍") "ngram keys are distinct"
                    Expect.isFalse (col.Equals "⅍" "\uE041\uE34D") "literal marker cannot alias the sign"

                testCase "Unicode 5.2 enclosed CJK SQL equality follows written weights"
                <| fun _ ->
                    let col = Fsdb.Collation.tryFind "utf8mb4_unicode_520_ci" |> Option.get
                    for written, expanded in [ "🈀", "ほか"; "🈓", "デ" ] do
                        Expect.isTrue (col.Equals written expanded) "enclosed kana expands"
                        Expect.equal (col.KeyOf written) (col.KeyOf expanded) "equality index keys agree"
                    for written, expanded in [ "🈲", "禁"; "🈳", "空"; "🉐", "得"; "🉑", "可" ] do
                        Expect.isFalse (col.Equals written expanded) "enclosed ideograph remains distinct"
                        Expect.notEqual (col.KeyOf written) (col.KeyOf expanded) "index keys remain distinct"
                    Expect.isFalse (col.Equals "🈲" "\uE0BF\uEB32") "literal marker cannot alias an enclosed ideograph"

                testCase "Unicode 5.2 supplementary compatibility comparisons preserve weight classes"
                <| fun _ ->
                    let col = Fsdb.Collation.tryFind "utf8mb4_unicode_520_ci" |> Option.get
                    for written, expanded in [ "𠄢", "𠄢"; "𢌱", "𢌱"; "𣲼", "𣲼"; "𥪧", "𥪧" ] do
                        Expect.isFalse (col.Equals written expanded) "written form differs from its NFKC base"
                        Expect.notEqual (col.KeyOf written) (col.KeyOf expanded) "index keys preserve the distinction"
                    Expect.isTrue (col.Equals "𢌱" "𢌱") "two forms with one MySQL weight compare equal"
                    Expect.equal (col.HashOf "𢌱") (col.HashOf "𢌱") "equal forms share hash keys"
                    Expect.isTrue (col.Equals "𥪧" "𥪧") "later forms with one MySQL weight compare equal"
                    Expect.equal (col.KeyOf "𥪧") (col.KeyOf "𥪧") "later forms share index keys"
                    Expect.isFalse (col.Equals "𠄢" "\uE0C3\uE903") "literal marker cannot alias a generated key"

                testCase "utf8mb4_general_ci shares the supplementary fallback weight"
                <| fun _ ->
                    let col = Fsdb.Collation.tryFind "utf8mb4_general_ci" |> Option.get
                    for other in [ "🙂"; "𠀀"; "😀" ] do
                        Expect.isTrue (col.Equals "𠮷" other) (other + " shares the fallback weight")
                        Expect.equal (col.KeyOf "𠮷") (col.KeyOf other) (other + " shares the index key")
                        Expect.equal (col.HashOf "𠮷") (col.HashOf other) (other + " shares the hash key")
                    Expect.isFalse (col.Equals "𠮷" "生") "supplementary fallback stays distinct from BMP Han"
                    Expect.isFalse (col.Equals "𠮷" "\uE090\uE091") "literal marker cannot alias the fallback"

                testCase "utf8mb4_general_ci keeps conjoining and compatibility Jamo distinct"
                <| fun _ ->
                    let col = Fsdb.Collation.tryFind "utf8mb4_general_ci" |> Option.get
                    Expect.isFalse (col.Equals "하" "하") "conjoining Jamo do not compose into a syllable"
                    Expect.isFalse (col.Equals "하" "ㅎㅏ") "compatibility Jamo retain distinct weights"
                    Expect.isFalse (col.Equals "ᄂ" "ㄴ") "compatibility consonants retain distinct weights"
                    Expect.isFalse (col.Equals "ᆯ" "ㄹ") "trailing and compatibility consonants differ"
                    Expect.notEqual (col.KeyOf "하") (col.KeyOf "ㅎㅏ") "index keys preserve the distinction"
                    Expect.notEqual (col.HashOf "하") (col.HashOf "ㅎㅏ") "hash keys preserve the distinction"

                testCase "utf8mb4_general_ci keeps halfwidth voicing marks in sequence keys"
                <| fun _ ->
                    let col = Fsdb.Collation.tryFind "utf8mb4_general_ci" |> Option.get
                    for left, right in [ "ﾟﾋ", "ﾋﾟ"; "ﾞﾋ", "ﾋﾞ"; "ﾊﾟ", "ﾊ"; "ﾊﾞ", "ﾊﾟ"; "ﾟ", "゚" ] do
                        Expect.isFalse (col.Equals left right) (left + " differs from " + right)
                        Expect.notEqual (col.KeyOf left) (col.KeyOf right) "index keys preserve the voicing mark"
                    Expect.isFalse (col.Equals "ﾟ" "\uE0C0\uE0C2") "literal marker cannot alias the mark key"

                testCase "utf8mb4_general_ci preserves distinct format and space weights"
                <| fun _ ->
                    let col = Fsdb.Collation.tryFind "utf8mb4_general_ci" |> Option.get
                    let weighted =
                        [ '\u034f'; '\u00a0'; '\u180e'; '\u200b'; '\u200c'
                          '\u200d'; '\u2060'; '\u3000'; '\ufe0f' ]
                    let keys = weighted |> List.map (fun c -> col.KeyOf ("生" + string c + "日"))
                    Expect.equal (keys |> List.distinct |> List.length) weighted.Length "each audited control has its own positional key"
                    for c in weighted do
                        Expect.isFalse (col.Equals ("生" + string c + "日") "生日") "MySQL weights each audited control"
                    for left, right in
                        [ "生日\u200d快乐", "生日\ufe0f快乐"
                          "生日\u00a0快乐", "生日\u3000快乐"
                          "生日\u200d快乐", "生日快乐"
                          "生日\ufe0f快乐", "生日快乐" ] do
                        Expect.isFalse (col.Equals left right) (left + " differs from " + right)
                        Expect.notEqual (col.KeyOf left) (col.KeyOf right) "index keys preserve the distinction"
                    Expect.isFalse (col.Equals "\u200d" "\uE0D0\uE0D6") "literal marker cannot alias a control"

                testCase "utf8mb4_general_ci keeps decomposed kana distinct"
                <| fun _ ->
                    let col = Fsdb.Collation.tryFind "utf8mb4_general_ci" |> Option.get
                    for left, right in
                        [ "ガ", "カ\u3099"
                          "パ", "ハ\u309a"
                          "ガラス", "カ\u3099ラス"
                          "パピ", "ハ\u309aピ" ] do
                        Expect.isFalse (col.Equals left right) (left + " differs from " + right)
                        Expect.notEqual (col.KeyOf left) (col.KeyOf right) "index keys preserve the decomposed spelling"
                    Expect.isFalse (col.Equals "\u3099" "\uE0E0\uE0E1") "literal marker cannot alias the combining mark"

                testCase "utf8mb4_general_ci keeps CJK radicals distinct from their ideographs"
                <| fun _ ->
                    let col = Fsdb.Collation.tryFind "utf8mb4_general_ci" |> Option.get
                    for radical, ideograph in [ "⼀", "一"; "⽇", "日"; "⾔", "言"; "⿑", "齊" ] do
                        Expect.isFalse (col.Equals radical ideograph) (radical + " differs from " + ideograph)
                        Expect.notEqual (col.KeyOf radical) (col.KeyOf ideograph) "index keys preserve the radical"
                    Expect.isFalse (col.Equals "⽇" "\uE0F0\uE1C7") "literal marker cannot alias a radical"

                testCase "utf8mb4_general_ci keeps compatibility ideographs distinct"
                <| fun _ ->
                    let col = Fsdb.Collation.tryFind "utf8mb4_general_ci" |> Option.get
                    for compatibility, baseForm in [ "神", "神"; "郞", "郞"; "並", "並" ] do
                        Expect.isFalse (col.Equals compatibility baseForm) (compatibility + " differs from " + baseForm)
                        Expect.notEqual (col.KeyOf compatibility) (col.KeyOf baseForm) "index keys preserve the written ideograph"
                    Expect.isFalse (col.Equals "神" "\uE0B1\uEB19") "literal marker cannot alias an ideograph"

                testCase "utf8mb4_general_ci keeps enclosed CJK and square units distinct"
                <| fun _ ->
                    let col = Fsdb.Collation.tryFind "utf8mb4_general_ci" |> Option.get
                    for left, right in [ "㎞", "㏎"; "㉆", "㉇"; "㍿", "株" ] do
                        Expect.isFalse (col.Equals left right) (left + " differs from " + right)
                        Expect.notEqual (col.KeyOf left) (col.KeyOf right) "index keys preserve the written symbol"
                    Expect.isFalse (col.Equals "㎞" "\uE0B2\uED9E") "literal marker cannot alias a square unit"

                testCase "utf8mb4_general_ci keeps enclosed numbers distinct but folds circled letter case"
                <| fun _ ->
                    let col = Fsdb.Collation.tryFind "utf8mb4_general_ci" |> Option.get
                    for left, right in [ "①", "⓵"; "②", "⓶"; "①", "1"; "ⓐ", "⒜" ] do
                        Expect.isFalse (col.Equals left right) (left + " differs from " + right)
                        Expect.notEqual (col.KeyOf left) (col.KeyOf right) "index keys preserve the written symbol"
                    Expect.isTrue (col.Equals "Ⓐ" "ⓐ") "circled letters share MySQL's case-insensitive weight"
                    Expect.isFalse (col.Equals "①" "\uE0B3\uEE00") "literal marker cannot alias an enclosed number"

                testCase "utf8mb4_general_ci keeps CJK symbols and marks distinct"
                <| fun _ ->
                    let col = Fsdb.Collation.tryFind "utf8mb4_general_ci" |> Option.get
                    for left, right in [ "〒", "〶"; "〝", "〞"; "〪", "〫"; "〱", "〲" ] do
                        Expect.isFalse (col.Equals left right) (left + " differs from " + right)
                        Expect.notEqual (col.KeyOf left) (col.KeyOf right) "index keys preserve the written symbol"
                    Expect.isFalse (col.Equals "〒" "\uE0B4\uEF12") "literal marker cannot alias a CJK symbol"

                testCase "utf8mb4_general_ci keeps vertical and small punctuation weights distinct"
                <| fun _ ->
                    let col = Fsdb.Collation.tryFind "utf8mb4_general_ci" |> Option.get
                    let forms = [ 0xFE10 .. 0xFE6F ] |> List.map (char >> string)
                    Expect.equal (forms |> List.map col.KeyOf |> Set.ofList |> Set.count) 96
                        "every vertical and small-form code point has its own MySQL weight"
                    for left, right in forms |> List.pairwise do
                        Expect.isLessThan (col.ComparePrimary left right) 0
                            "vertical and small-form weights follow codepoint order"
                    for left, right in [ "︐", "﹐"; "︕", "﹗"; "︠", "︡"; "﹛", "﹜" ] do
                        Expect.isFalse (col.Equals left right) (left + " differs from " + right)
                    Expect.isFalse (col.Equals "︐" "\uE0B8\uF300")
                        "a literal marker cannot alias vertical punctuation"

                testCase "utf8mb4_general_ci keeps punctuation and script number weights distinct"
                <| fun _ ->
                    let col = Fsdb.Collation.tryFind "utf8mb4_general_ci" |> Option.get
                    let forms = [ 0x2010 .. 0x201F ] @ [ 0x2070 .. 0x208F ] @ [ 0x2099 ]
                                |> List.map (char >> string)
                    Expect.equal (forms |> List.map col.KeyOf |> Set.ofList |> Set.count) 49
                        "MySQL gives each written form its own primary weight"
                    for left, right in [ "‐", "‑"; "‘", "’"; "“", "”"; "⁰", "₀"; "ⁿ", "ₙ" ] do
                        Expect.isFalse (col.Equals left right) (left + " differs from " + right)
                    Expect.isFalse (col.Equals "‐" "\uE0BC\uF820")
                        "a literal marker cannot alias punctuation"

                testCase "utf8mb4_general_ci keeps compatibility punctuation and subscripts distinct"
                <| fun _ ->
                    let col = Fsdb.Collation.tryFind "utf8mb4_general_ci" |> Option.get
                    for written, expansion in [ "․", "."; "…", "..."; "‼", "!!"; "ₐ", "a"; "₨", "Rs" ] do
                        Expect.isFalse (col.Equals written expansion) (written + " differs from its NFKC form")
                        Expect.notEqual (col.KeyOf written) (col.KeyOf expansion) "index keys preserve the distinction"
                    Expect.isFalse (col.Equals "․" "\uE0BE\uF924") "literal marker cannot alias punctuation"

                testCase "utf8mb4_general_ci keeps Glagolitic and Coptic weights distinct"
                <| fun _ ->
                    let col = Fsdb.Collation.tryFind "utf8mb4_general_ci" |> Option.get
                    let forms = [ 0x2C00 .. 0x2CFF ] |> List.map (char >> string)
                    Expect.equal (forms |> List.map col.KeyOf |> Set.ofList |> Set.count) 256
                        "MySQL assigns one literal primary weight per code point"
                    for left, right in forms |> List.pairwise do
                        Expect.isLessThan (col.ComparePrimary left right) 0
                            "the block follows MySQL's code-point order"
                    for left, right in [ "Ⰰ", "ⰰ"; "⳯", "⳰" ] do
                        Expect.isFalse (col.Equals left right) (left + " differs from " + right)
                    Expect.isFalse (col.Equals "Ⰰ" "\uE0BD\uE500")
                        "a literal marker cannot alias a Glagolitic character"

                testCase "utf8mb4_general_ci keeps Bopomofo extension weights distinct"
                <| fun _ ->
                    let col = Fsdb.Collation.tryFind "utf8mb4_general_ci" |> Option.get
                    let forms = [ 0x3190 .. 0x31BF ] |> List.map (char >> string)
                    Expect.equal (forms |> List.map col.KeyOf |> Set.ofList |> Set.count) 48
                        "MySQL assigns each Kanbun and Bopomofo extension point a distinct primary weight"
                    for left, right in forms |> List.pairwise do
                        Expect.isLessThan (col.ComparePrimary left right) 0
                            "the blocks follow MySQL's codepoint-ordered weights"
                    Expect.isFalse (col.Equals "ㆣ" "ㆻ") "the two letters have distinct MySQL weights"
                    Expect.isFalse (col.Equals "ㆤ" "ㆥ") "adjacent letters have distinct MySQL weights"
                    Expect.isFalse (col.Equals "ㆣ" "\uE0B9\uF413")
                        "a literal marker cannot alias an extension letter"

                testCase "utf8mb4_general_ci keeps Bopomofo base weights distinct"
                <| fun _ ->
                    let col = Fsdb.Collation.tryFind "utf8mb4_general_ci" |> Option.get
                    let forms = [ 0x3100 .. 0x318F ] |> List.map (char >> string)
                    Expect.equal (forms |> List.map col.KeyOf |> Set.ofList |> Set.count) 144
                        "MySQL assigns each base Bopomofo code point a distinct primary weight"
                    for left, right in forms |> List.pairwise do
                        Expect.isLessThan (col.ComparePrimary left right) 0
                            "the block follows MySQL's codepoint-ordered weights"
                    Expect.isFalse (col.Equals "ㄜ" "ㄮ") "the two letters have distinct MySQL weights"
                    Expect.isFalse (col.Equals "ㄜ" "\uE0BA\uF51C")
                        "a literal marker cannot alias a Bopomofo letter"

                testCase "utf8mb4_general_ci keeps extended combining-mark weights distinct"
                <| fun _ ->
                    let col = Fsdb.Collation.tryFind "utf8mb4_general_ci" |> Option.get
                    let marks =
                        [ 0x1AB0 .. 0x1AFF ] @ [ 0x1DC0 .. 0x1DFF ] @ [ 0x20D0 .. 0x20FF ]
                        |> List.map (char >> string)
                    Expect.equal (marks |> List.map col.KeyOf |> Set.ofList |> Set.count) 192
                        "MySQL assigns each extended combining-mark point its written primary weight"
                    for left, right in marks |> List.pairwise do
                        Expect.isLessThan (col.ComparePrimary left right) 0
                            "the blocks follow MySQL's codepoint-ordered weights"
                    Expect.isFalse (col.Equals "᪰" "᪱") "neighboring marks have distinct MySQL weights"
                    Expect.isFalse (col.Equals "᷀" "᷁") "supplemental marks have distinct MySQL weights"
                    Expect.isFalse (col.Equals "⃐" "⃑") "symbol marks have distinct MySQL weights"
                    Expect.isFalse (col.Equals "᪰" "\uE0BB\uF600")
                        "a literal marker cannot alias an extended combining mark"
                    Expect.isFalse (col.Equals "᷀" "\uE0BB\uF680")
                        "a literal marker cannot alias a supplemental mark"
                    Expect.isFalse (col.Equals "⃐" "\uE0BB\uF700")
                        "a literal marker cannot alias a symbol mark"

                testCase "utf8mb4_general_ci keeps variation-selector weights distinct"
                <| fun _ ->
                    let col = Fsdb.Collation.tryFind "utf8mb4_general_ci" |> Option.get
                    let selectors = [ 0xFE00 .. 0xFE0F ] |> List.map (char >> string)
                    Expect.equal (selectors |> List.map col.KeyOf |> Set.ofList |> Set.count) 16
                        "MySQL assigns each variation selector its written primary weight"
                    for left, right in selectors |> List.pairwise do
                        Expect.isLessThan (col.ComparePrimary left right) 0
                            "variation-selector weights follow codepoint order"
                    Expect.isFalse (col.Equals "\uFE00" "\uE0BB\uF800")
                        "a literal marker cannot alias a variation selector"

                testCase "utf8mb4_general_ci keeps letterlike symbols at their written weights"
                <| fun _ ->
                    let col = Fsdb.Collation.tryFind "utf8mb4_general_ci" |> Option.get
                    let keys = [ 0x2100 .. 0x21FF ] |> List.map (char >> string >> col.KeyOf)
                    Expect.equal (keys |> Set.ofList |> Set.count) 240 "only the sixteen lowercase Roman numerals share weights"
                    for left, right in [ "℁", "⅍"; "ℂ", "C"; "ℋ", "ℌ"; "Ⅎ", "ⅎ"; "Ↄ", "ↄ"; "←", "⇐" ] do
                        Expect.isFalse (col.Equals left right) (left + " differs from " + right)
                    Expect.isTrue (col.Equals "Ⅰ" "ⅰ") "Roman numeral case shares a primary weight"
                    Expect.isFalse (col.Equals "℁" "\uE0B5\uF001") "literal marker cannot alias a letterlike symbol"

                testCase "utf8mb4_general_ci keeps mathematical operators at their written weights"
                <| fun _ ->
                    let col = Fsdb.Collation.tryFind "utf8mb4_general_ci" |> Option.get
                    let keys = [ 0x2200 .. 0x22FF ] |> List.map (char >> string >> col.KeyOf)
                    Expect.equal (keys |> Set.ofList |> Set.count) 256 "each mathematical operator has its own MySQL weight"
                    for left, right in [ "∃", "∄"; "∈", "∉"; "∣", "∤"; "∥", "∦"; "∼", "≁"; "≈", "≉" ] do
                        Expect.isFalse (col.Equals left right) (left + " differs from " + right)
                    Expect.isFalse (col.Equals "∃" "\uE0B6\uF103") "literal marker cannot alias an operator"

                testCase "utf8mb4_general_ci distinguishes dingbats and supplemental operators"
                <| fun _ ->
                    let col = Fsdb.Collation.tryFind "utf8mb4_general_ci" |> Option.get
                    let keys = [ 0x2700 .. 0x27FF ] @ [ 0x2A00 .. 0x2AFF ] |> List.map (char >> string >> col.KeyOf)
                    Expect.equal (keys |> Set.ofList |> Set.count) 512 "each audited symbol has its own MySQL weight"
                    for left, right in [ "❶", "➀"; "❶", "➊"; "➀", "➊"; "⫝̸", "⫝" ] do
                        Expect.isFalse (col.Equals left right) (left + " differs from " + right)
                    Expect.isFalse (col.Equals "❶" "\uE0B7\uF276") "literal marker cannot alias a dingbat"

                testCase "Japanese kana-sensitive collation distinguishes hiragana from katakana"
                <| fun _ ->
                    let col = Fsdb.Collation.tryFind "utf8mb4_ja_0900_as_cs_ks" |> Option.get
                    for left, right in [ "あ文", "ア文"; "ゝ文", "ヽ文"; "ゞ文", "ヾ文" ] do
                        Expect.isLessThan (col.Compare left right) 0 (left + " sorts before " + right + " in MySQL 8.4.11")
                    for left, right in [ "こ", "コ"; "は", "ハ"; "ぱ", "パ" ] do
                        Expect.isFalse (col.Equals left right) (left + " differs from " + right)
                        Expect.notEqual (col.KeyOf left) (col.KeyOf right) "ngram keys retain kana script"
                    Expect.isTrue (col.Equals "カ" "ｶ") "unvoiced katakana width still folds"
                    Expect.equal (col.KeyOf "カ") (col.KeyOf "ｶ") "equivalent width forms share the same key"
                    Expect.isTrue (col.Equals "が" "か\u3099") "decomposed hiragana voicing composes before script marking"
                    Expect.equal (col.KeyOf "ぱ") (col.KeyOf "は\u309A") "decomposed semi-voicing shares the kana key"
                    Expect.isFalse (col.Equals "こ" "こ\uE0B8") "a literal marker cannot alias hiragana"

                testCase "Japanese collation retains compatibility ideograph weight classes"
                <| fun _ ->
                    let col = Fsdb.Collation.tryFind "utf8mb4_ja_0900_as_cs_ks" |> Option.get
                    Expect.isFalse (col.Equals "神" "神") "compatibility ideograph has a distinct MySQL weight"
                    Expect.notEqual (col.KeyOf "神") (col.KeyOf "神") "ngram keys retain the distinction"
                    Expect.isTrue (col.Equals "神" "神") "the ideograph remains reflexive"
                    Expect.isTrue (col.Equals "\uF927" "\u881F") "MySQL folds this compatibility ideograph"
                    Expect.isTrue (col.Equals "\uF907" "\uF908") "MySQL aliases share a compatibility weight"
                    Expect.isTrue (col.Equals (System.Char.ConvertFromUtf32(0x2F8B1)) "\uF90D") "supplementary alias shares a weight"
                    Expect.isFalse (col.Equals "神" "\uE0B9\uE619") "a literal marker cannot alias an ideograph"

                testCase "utf8mb4_general_ci retains decomposed combining accents"
                <| fun _ ->
                    let col = Fsdb.Collation.tryFind "utf8mb4_general_ci" |> Option.get
                    for left, right in [ "e\u0301", "e"; "e\u0301", "é"; "\u0301日", "日" ] do
                        Expect.isFalse (col.Equals left right) (left + " differs from " + right)
                        Expect.notEqual (col.KeyOf left) (col.KeyOf right) "index keys preserve the combining accent"
                    Expect.isTrue (col.Equals "é" "e") "precomposed acute remains MySQL accent-insensitive"
                    Expect.isFalse (col.Equals "\u0301" "\uE300\uE401") "literal marker cannot alias an accent"

                testCase "utf8mb4_general_ci keeps kana scripts and widths distinct"
                <| fun _ ->
                    let col = Fsdb.Collation.tryFind "utf8mb4_general_ci" |> Option.get
                    for left, right in
                        [ "か", "カ"; "ｶ", "カ"; "ﾊﾟ", "パ"
                          "が", "か"; "ガ", "カ"; "パ", "ハ"
                          "がな", "かな"; "ぁ", "あ"
                          "ゝ", "ヽ"; "ゞ", "ヾ"; "ゟ", "ヿ"
                          "ゟ", "ゝゞ"; "ヿ", "ヽヾ" ] do
                        Expect.isFalse (col.Equals left right) (left + " differs from " + right)
                        Expect.notEqual (col.KeyOf left) (col.KeyOf right) "index keys preserve the kana spelling"
                    Expect.isFalse (col.Equals "が" "\uE600\uE70C") "literal marker cannot alias kana"

                testTheory
                    "MySQL 8.4 kana width equality follows the selected collation"
                    [ "utf8mb4_0900_ai_ci", true
                      "utf8mb4_0900_as_ci", true
                      "utf8mb4_unicode_ci", true
                      "utf8mb4_unicode_520_ci", true
                      "utf8mb4_0900_as_cs", false
                      "utf8mb4_general_ci", false
                      "utf8mb4_bin", false ]
                    <| fun (name, equal) ->
                        let col = Fsdb.Collation.tryFind name |> Option.get
                        Expect.equal (col.Equals "カタカナ" "ｶﾀｶﾅ") equal name
                        if equal then
                            Expect.equal (col.KeyOf "カタカナ") (col.KeyOf "ｶﾀｶﾅ") (name + " index key")
                            Expect.equal (col.HashOf "カタカナ") (col.HashOf "ｶﾀｶﾅ") (name + " hash")

                testTheory
                    "MySQL 8.4 CJK punctuation presentation forms follow UCA version"
                    [ "utf8mb4_0900_ai_ci", "，", "︐", true
                      "utf8mb4_0900_ai_ci", ",", "，", true
                      "utf8mb4_0900_ai_ci", ",", "﹐", true
                      "utf8mb4_0900_as_ci", "，", "︐", true
                      "utf8mb4_0900_as_ci", ",", "，", true
                      "utf8mb4_0900_as_ci", ",", "﹐", true
                      "utf8mb4_0900_as_cs", ",", "，", false
                      "utf8mb4_0900_as_cs", ",", "﹐", false
                      "utf8mb4_unicode_520_ci", "，", "︐", true
                      "utf8mb4_unicode_520_ci", ",", "，", true
                      "utf8mb4_unicode_520_ci", ",", "﹐", true
                      "utf8mb4_unicode_ci", "，", "︐", false
                      "utf8mb4_unicode_ci", ",", "，", true
                      "utf8mb4_unicode_ci", ",", "﹐", true
                      "utf8mb4_0900_ai_ci", "，", "﹐", true
                      "utf8mb4_unicode_ci", "，", "﹐", true
                      "utf8mb4_0900_ai_ci", "、", "︑", true
                      "utf8mb4_unicode_520_ci", "、", "︑", true
                      "utf8mb4_unicode_ci", "、", "︑", false
                      "utf8mb4_unicode_ci", "、", "﹑", true
                      "utf8mb4_unicode_ci", "。", "︒", false
                      "utf8mb4_unicode_ci", "︵", "（", true
                      "utf8mb4_unicode_ci", "﹡", "＊", true
                      "utf8mb4_unicode_ci", "︳", "＿", true
                      "utf8mb4_unicode_ci", "〖", "︗", false
                      "utf8mb4_unicode_ci", "〗", "︘", false
                      "utf8mb4_unicode_ci", "︑", "\uE011\uE012", false ]
                    <| fun (name, left, right, expected) ->
                        let col = Fsdb.Collation.tryFind name |> Option.get
                        Expect.equal (col.Equals left right) expected name
                        if expected then
                            Expect.equal (col.KeyOf left) (col.KeyOf right) (name + " index key")
                            Expect.equal (col.HashOf left) (col.HashOf right) (name + " hash")

                testTheory
                    "MySQL Unicode collations fold small kana but distinguish quote forms"
                    [ "utf8mb4_unicode_ci"; "utf8mb4_unicode_520_ci"
                      "utf8mb4_0900_ai_ci"; "utf8mb4_0900_as_ci" ]
                    <| fun name ->
                        let col = Fsdb.Collation.tryFind name |> Option.get
                        for small, large in
                            List.zip
                                ([ for c in "ぁぃぅぇぉっゃゅょゎゕゖァィゥェォッャュョヮヵヶ" -> string c ])
                                ([ for c in "あいうえおつやゆよわかけアイウエオツヤユヨワカケ" -> string c ]) do
                            Expect.isTrue (col.Equals small large) (name + " " + small + "=" + large)
                            Expect.equal (col.KeyOf small) (col.KeyOf large) (name + " kana key")
                            Expect.equal (col.HashOf small) (col.HashOf large) (name + " kana hash")
                        for quote in [ "〝"; "〞"; "〟" ] do
                            Expect.isFalse (col.Equals quote "＂") (name + " distinct quote " + quote)
                        Expect.equal
                            ([ "〝"; "〞"; "〟" ] |> List.map col.KeyOf |> List.distinct |> List.length)
                            3
                            (name + " distinct quote keys")
                        for left, right in [ "〝", "〞"; "〞", "〟" ] do
                            Expect.isLessThan (col.ComparePrimary left right) 0 (name + " quote weight order")
                        Expect.isFalse (col.Equals "〝" "\uE020\uE021") (name + " literal marker cannot alias a quote")
                        let curlySingles = [ "‘"; "’"; "‚"; "‛" ]
                        let curlyDoubles = [ "“"; "”"; "„"; "‟" ]
                        for forms, ordinary in [ curlySingles, "'"; curlyDoubles, "\"" ] do
                            Expect.equal (forms |> List.map col.KeyOf |> List.distinct |> List.length) 4 (name + " distinct curly keys")
                            for form in forms do
                                Expect.isFalse (col.Equals form ordinary) (name + " distinct curly quote " + form)
                            for left, right in forms |> List.pairwise do
                                Expect.isLessThan (col.ComparePrimary left right) 0 (name + " curly quote order")
                        Expect.isFalse (col.Equals "‘" "\uE020\uE024") (name + " literal marker cannot alias a curly quote")

                testCase "legacy vertical punctuation keeps MySQL implicit-weight order"
                <| fun _ ->
                    let col = Fsdb.Collation.tryFind "utf8mb4_unicode_ci" |> Option.get
                    let forms = [ 0xFE10 .. 0xFE1F ] @ [ 0xFE24 .. 0xFE2F ] |> List.map (char >> string)
                    Expect.equal (forms |> List.map col.KeyOf |> List.distinct |> List.length) 28
                        "each implicit vertical or half-mark form has its own key"
                    for left, right in forms |> List.pairwise do
                        Expect.isLessThan (col.ComparePrimary left right) 0
                            "vertical and half-mark forms follow their implicit-weight order"
                    Expect.isFalse (col.Equals "︒" "\uE011\uE013") "a literal private-use marker cannot alias a vertical form"
                    Expect.isFalse (col.Equals "︤" "\uE011\uE025") "a literal marker cannot alias a half mark"

                testCase "legacy CJK overline forms use MySQL equality"
                <| fun _ ->
                    for name in [ "utf8mb4_unicode_ci"; "utf8mb4_unicode_520_ci" ] do
                        let col = Fsdb.Collation.tryFind name |> Option.get
                        for form in [ "﹉"; "﹊"; "﹋"; "﹌" ] do
                            Expect.isTrue (col.Equals form "‾") (name + ": form matches overline")
                            Expect.equal (col.KeyOf form) (col.KeyOf "‾") (name + ": form shares index key")
                            Expect.isFalse (col.Equals form " ̅") (name + ": NFKC expansion differs")

                testCase "legacy enclosed CJK implicit weights stay distinct"
                <| fun _ ->
                    let col = Fsdb.Collation.tryFind "utf8mb4_unicode_ci" |> Option.get
                    for left, right in
                        [ "㉆", "㊥"; "㉆", "文"; "㉊", "㉚"; "㉊", "30"
                          "㉋", "㊵"; "㉌", "㊿"; "㈎", "(가)"
                          "㉮", "가"; "㉼", "참고" ] do
                        Expect.isFalse (col.Equals left right) (left + " differs from " + right)
                        Expect.notEqual (col.KeyOf left) (col.KeyOf right) (left + " has a distinct index key")
                    Expect.isTrue (col.Equals "㊥" "中") "circled centre retains its MySQL expansion"
                    Expect.isTrue (col.Equals "㋐" "ア") "enclosed katakana expands to its base character"
                    Expect.isTrue (col.Equals "㌀" "アパート") "square unit forms expand under legacy UCA"
                    for left, right in [ "㊥", "中"; "㋐", "ア"; "㌀", "アパート" ] do
                        Expect.equal (col.KeyOf left) (col.KeyOf right) (left + " shares an index key with " + right)
                        Expect.equal (col.HashOf left) (col.HashOf right) (left + " shares a hash with " + right)
                    for left, right in [ "㉊", "㉋"; "㉋", "㉌" ] do
                        Expect.isLessThan (col.ComparePrimary left right) 0 "implicit weights follow codepoint order"
                    Expect.isFalse (col.Equals "㉆" "\uE030\uE146") "literal private-use text cannot alias an enclosed ideograph"

                testCase "legacy letterlike and number forms retain MySQL distinctions"
                <| fun _ ->
                    let col = Fsdb.Collation.tryFind "utf8mb4_unicode_ci" |> Option.get
                    for left, right in
                        [ "ℼ", "π"; "ℼ", "ℿ"; "ℏ", "ℎ"; "℁", "⅍"
                          "Ⅎ", "ⅎ"; "Ↄ", "ↄ"; "⅐", "1⁄7"
                          "⅑", "1⁄9"; "⅒", "1⁄10"; "↉", "0⁄3" ] do
                        Expect.isFalse (col.Equals left right) (left + " differs from " + right)
                        Expect.notEqual (col.KeyOf left) (col.KeyOf right) (left + " has a distinct index key")
                    Expect.isTrue (col.Equals "ℋ" "ℌ") "the equal script-H group remains folded"
                    for left, right in [ "℁", "a/s"; "ℏ", "ħ"; "ℿ", "Π" ] do
                        Expect.isTrue (col.Equals left right) (left + " retains its MySQL expansion")
                    Expect.isFalse (col.Equals "ℼ" "\uE040\uE23C") "literal marker cannot alias pi symbol"

                testCase "legacy kana extensions and ligatures expand before kana folding"
                <| fun _ ->
                    let col = Fsdb.Collation.tryFind "utf8mb4_unicode_ci" |> Option.get
                    for left, right in [ "ゟ", "より"; "ヿ", "コト"; "ゟ", "ヨリ"
                                         "ㇰ", "ク"; "ㇵ", "ハ"; "ㇿ", "ロ" ] do
                        Expect.isTrue (col.Equals left right) (left + " matches " + right)
                        Expect.equal (col.KeyOf left) (col.KeyOf right) (left + " shares its index key")

                testCase "legacy Bopomofo forms keep MySQL primary weights"
                <| fun _ ->
                    for name in [ "utf8mb4_unicode_ci"; "utf8mb4_unicode_520_ci" ] do
                        let col = Fsdb.Collation.tryFind name |> Option.get
                        Expect.isTrue (col.Equals "ㄍ" "ㆣ") (name + " keeps the older velar forms equal")
                        for left, right in [ "ㄮ", "ㄜ"; "ㆻ", "ㄍ"; "ㆻ", "ㆣ" ] do
                            Expect.isFalse (col.Equals left right) (name + ": " + left + " differs from " + right)
                            Expect.notEqual (col.KeyOf left) (col.KeyOf right) (name + ": distinct index keys")
                        Expect.isFalse (col.Equals "ㄮ" "\uE060\uE061") (name + " marker isolation")

                testCase "legacy compatibility ideographs preserve measured UCA classes"
                <| fun _ ->
                    let col = Fsdb.Collation.tryFind "utf8mb4_unicode_ci" |> Option.get
                    for left, right in [ "郞", "郞"; "並", "並"; "丽", "丽" ] do
                        Expect.isFalse (col.Equals left right) (left + " differs from " + right)
                        Expect.notEqual (col.KeyOf left) (col.KeyOf right) (left + " has a distinct key")
                    for left, right in [ "逸", "逸"; "艹", "艹"
                                         "丽", "丸"; "丽", "𠀀"; "丽", "😀" ] do
                        Expect.isTrue (col.Equals left right) (left + " matches " + right)
                        Expect.equal (col.KeyOf left) (col.KeyOf right) (left + " shares a key")
                    Expect.isFalse (col.Equals "並" "\uE070\uE370") "BMP marker cannot alias a compatibility form"
                    Expect.isFalse (col.Equals "丽" "\uE090\uE091") "supplementary marker cannot alias source text"

                testTheory
                    "MySQL 8.4 hiragana and katakana equality follows collation sensitivity"
                    [ "utf8mb4_0900_ai_ci", "ば", "パ", true
                      "utf8mb4_0900_ai_ci", "コ", "こ", true
                      "utf8mb4_0900_as_ci", "ば", "バ", true
                      "utf8mb4_0900_as_ci", "ば", "パ", false
                      "utf8mb4_unicode_ci", "が", "ガ", true
                      "utf8mb4_unicode_520_ci", "ッ", "っ", true
                      "utf8mb4_0900_as_cs", "コ", "こ", false
                      "utf8mb4_general_ci", "コ", "こ", false ]
                    <| fun (name, left, right, expected) ->
                        let col = Fsdb.Collation.tryFind name |> Option.get
                        Expect.equal (col.Equals left right) expected name
                        if expected then
                            Expect.equal (col.KeyOf left) (col.KeyOf right) (name + " index key")
                            Expect.equal (col.HashOf left) (col.HashOf right) (name + " hash")

                testTheory "supplementary archaic WU keys follow MySQL Unicode generations"
                    [ "utf8mb4_unicode_ci", true
                      "utf8mb4_general_ci", true
                      "utf8mb4_unicode_520_ci", false
                      "utf8mb4_0900_ai_ci", false
                      "utf8mb4_0900_as_ci", false ]
                    <| fun (name, equal) ->
                        let col = Fsdb.Collation.tryFind name |> Option.get
                        Expect.equal (col.Equals "𛄟" "𛄢") equal name
                        Expect.equal (col.KeyOf "𛄟" = col.KeyOf "𛄢") equal (name + " canonical keys")
                        if not equal then
                            Expect.isTrue (col.ComparePrimary "𛄟" "𛄢" < 0) (name + " implicit weight order")
                            Expect.isFalse (col.Equals "𛄟" "\uE0B2\uE71F") (name + " marker cannot alias source text")

                testTheory "Kana Extended-B small letters retain implicit primary weights"
                    [ "utf8mb4_unicode_520_ci"; "utf8mb4_0900_ai_ci"; "utf8mb4_0900_as_ci" ]
                    <| fun name ->
                        let col = Fsdb.Collation.tryFind name |> Option.get
                        for left, right in [ "𛄲", "𛅕"; "𛅐", "𛅤"; "𛅑", "𛅥"; "𛅒", "𛅦" ] do
                            Expect.isFalse (col.Equals left right) (name + " distinguishes " + left + " and " + right)
                            Expect.isTrue (col.ComparePrimary left right < 0) (name + " follows implicit weight order")

                testCase "Unicode 5.2 enclosed alphanumerics retain implicit primary weights"
                <| fun _ ->
                    let col = Fsdb.Collation.tryFind "utf8mb4_unicode_520_ci" |> Option.get
                    for left, right in [ "🄋", "🄌"; "🄰", "🅰"; "🄫", "🄲" ] do
                        Expect.isFalse (col.Equals left right) (left + " and " + right + " stay distinct")
                        Expect.notEqual (col.KeyOf left) (col.KeyOf right) "index keys stay distinct"
                    Expect.isTrue (col.ComparePrimary "🄋" "🄌" < 0) "implicit weights follow scalar order"
                    Expect.isFalse (col.Equals "🄋" "\uE0BE\uEA0B") "literal marker text cannot alias a key"
                    let newer = Fsdb.Collation.tryFind "utf8mb4_0900_ai_ci" |> Option.get
                    Expect.isTrue (newer.Equals "🄰" "🅰") "the Unicode 9.0 collation keeps its expansion"

                testTheory
                    "collations identify when equality fixes one full-order position"
                    [ "utf8mb4_0900_bin", true
                      "utf8mb4_0900_as_cs", true
                      "binary", true
                      "utf8mb4_0900_ai_ci", false
                      "utf8mb4_0900_as_ci", false
                      "utf8mb4_unicode_ci", false
                      "utf8mb4_bin", false ]
                    <| fun (name, expected) ->
                        let collation = Fsdb.Collation.tryFind name |> Option.get
                        Expect.equal collation.EqualityIsOrderEquivalence expected name

                testCase "utf8mb4_general_ci gives sharp s one s weight"
                <| fun _ ->
                    let col = Fsdb.Collation.tryFind "utf8mb4_general_ci" |> Option.get
                    Expect.isTrue (col.Equals "ß" "s") "sharp s equals s"
                    Expect.isFalse (col.Equals "ß" "ss") "sharp s does not expand"
                    Expect.equal (col.KeyOf "ß") (col.KeyOf "s") "index key"
                    Expect.equal (col.HashOf "ß") (col.HashOf "s") "hash key"
                    Expect.isTrue (col.CharEquals 'ß' 's') "LIKE character"

                testCase "LIKE compares printable ASCII as the whole-string comparison does"
                <| fun _ ->
                    let printable = [ for code in 0x20..0x7E -> char code ]

                    for name in
                        [ "utf8mb4_0900_ai_ci"; "utf8mb4_0900_as_ci"; "utf8mb4_0900_as_cs"; "utf8mb4_general_ci"
                          "utf8mb4_unicode_ci"; "utf8mb4_unicode_520_ci"; "latin1_swedish_ci"; "utf8mb4_da_0900_ai_ci" ] do
                        let collation = Fsdb.Collation.tryFind name |> Option.get
                        // A trailing letter keeps PAD SPACE from trimming the space itself.
                        let same a b = collation.ComparePrimary (string a + "x") (string b + "x") = 0

                        for a in printable do
                            for b in printable do
                                if collation.CharEquals a b <> same a b then failtestf "%s: '%c' and '%c'" name a b

                testCase "ASCII shortcuts keep the collation's order and character equality"
                <| fun _ ->
                    // Recorded from MySQL 8.4.13 with ORDER BY and LIKE.
                    let sorted = [ "0"; "9z"; "a"; "a-b"; "a0"; "aa"; "AB"; "ab1"; "b"; "ba"; "Z0"; "zz" ]

                    for name in [ "utf8mb4_0900_ai_ci"; "utf8mb4_0900_as_ci"; "utf8mb4_unicode_ci" ] do
                        let collation = Fsdb.Collation.tryFind name |> Option.get
                        Expect.equal (List.sortWith collation.Compare (List.rev sorted)) sorted name
                        Expect.isTrue (collation.CharEquals 'k' 'K') $"{name} folds case"
                        Expect.isFalse (collation.CharEquals 'k' 'q') $"{name} separates letters"
                        Expect.isTrue (collation.Equals "ab" "AB") $"{name} equality"

                    let sensitive = Fsdb.Collation.tryFind "utf8mb4_0900_as_cs" |> Option.get
                    Expect.isFalse (sensitive.CharEquals 'k' 'K') "case-sensitive LIKE"
                    Expect.isLessThan (sensitive.Compare "ab" "AB") 0 "lowercase sorts first"
                    Expect.isLessThan (sensitive.Compare "AB" "ac") 0 "letters decide before case"

                testTheory
                    "HashOf agrees with ComparePrimary: strings equal under the folded order hash equal"
                    [ "utf8mb4_0900_ai_ci", "åge", "age"
                      "utf8mb4_0900_ai_ci", "ÅGE", "age"
                      "utf8mb4_0900_ai_ci", "ß", "ss"
                      "utf8mb4_0900_ai_ci", "Céline", "celine"
                      "utf8mb4_unicode_ci", "a", "a "
                      "utf8mb4_unicode_ci", "ÅGE", "age"
                      "utf8mb4_0900_bin", "a", "a"
                      "utf8mb4_bin", "x", "x " ]
                    <| fun (name, a, b) ->
                        let col = Fsdb.Collation.tryFind name |> Option.get
                        Expect.isTrue (col.ComparePrimary a b = 0) (sprintf "%s: precondition %s = %s" name a b)
                        Expect.equal (col.HashOf a) (col.HashOf b) (sprintf "%s: HashOf %s = HashOf %s" name a b)

                testCase "PAD SPACE sorting puts the extra-space side first (MySQL-verified)"
                <| fun _ ->
                    let col = Fsdb.Collation.tryFind "utf8mb4_unicode_ci" |> Option.get
                    let sorted = [ "ab"; "a"; "a " ] |> List.sortWith col.Compare
                    Expect.equal sorted [ "a "; "a"; "ab" ] "['a '] < ['a'] < ['ab']"

                testTheory
                    "utf8mb4_0900_ai_ci folds case and accents: accented variant equals its base letter"
                    [ "å", "a"; "ä", "a"; "à", "a"; "á", "a"; "â", "a"; "ã", "a"; "ā", "a"; "ǎ", "a"
                      "ø", "o"; "ö", "o"; "ò", "o"; "ó", "o"
                      "ü", "u"; "ù", "u"; "ú", "u"
                      "ñ", "n"; "ç", "c"
                      "ì", "i"; "í", "i"; "ï", "i" ]
                    <| fun (accented, plain) ->
                        Expect.equal (compare (VString accented) (VString plain)) 0 (sprintf "%s = %s" accented plain)

                testTheory
                    "utf8mb4_0900_ai_ci expands digraphs and ligatures"
                    [ "ß", "ss"; "æ", "ae"; "œ", "oe"; "ﬀ", "ff"; "ǅ", "dž" ]
                    <| fun (a, b) -> Expect.equal (compare (VString a) (VString b)) 0 (sprintf "%s = %s" a b)

                testTheory
                    "utf8mb4_0900_ai_ci folds whole words, not just single letters"
                    [ "åge", "age"; "ÅGE", "age"; "ØL", "ol"; "ÆRA", "aera"; "Céline", "celine" ]
                    <| fun (a, b) -> Expect.equal (compare (VString a) (VString b)) 0 (sprintf "%s = %s" a b)

                testTheory
                    "NO PAD still holds under accent folding: trailing spaces stay significant"
                    [ "a", "a "; "åge", "age "; "b", "b  "; "ß", "ss " ]
                    <| fun (a, b) ->
                        Expect.notEqual (compare (VString a) (VString b)) 0 (sprintf "%s <> %s" a b)

                testCase "primary-weight ordering matches MySQL: expanded letters sit with their base-letter family"
                <| fun _ ->
                    // MySQL 8.4 orders these identically: æ expands to "ae"
                    // so it sorts after the a-family; ø is o-family.
                    let words = [ "ab"; "æb"; "øb"; "zb" ]
                    let sorted = words |> List.sortWith (fun a b -> compare (VString a) (VString b))
                    Expect.equal sorted [ "ab"; "æb"; "øb"; "zb" ] "ab < æb < øb < zb, as verified against MySQL"

                testCase "full collation ordering preserves unequal primary weights"
                <| fun _ ->
                    let col = Fsdb.Collation.tryFind "utf8mb4_general_ci" |> Option.get
                    let left = "ssäı"
                    let right = "ßff"
                    Expect.notEqual (col.ComparePrimary left right) 0 "the primary weights differ"
                    Expect.equal (Math.Sign(col.Compare left right)) (Math.Sign(col.ComparePrimary left right)) "the tie-break cannot reverse primary order"

                testCase "tie-breaks among primary-equal strings are stable (ICU CLDR order; documented divergence from MySQL's weight table)"
                <| fun _ ->
                    // MySQL's own UCA 9.0 table orders these accent variants
                    // ǎ|ā|ã|â|á|à|ä|å|ab (accented first, plain last); ICU's
                    // CLDR reverses that — the *equality* never differs, only
                    // the ORDER BY tie-break among equal-primary strings.
                    // Pin ICU's order so a future ICU/CLDR bump shows up as a
                    // deliberate change, not an accident.
                    let variants = [ "ab"; "åb"; "äb"; "àb"; "áb"; "âb"; "ãb"; "āb"; "ǎb" ]
                    let sorted = variants |> List.sortWith (fun a b -> compare (VString a) (VString b))
                    Expect.equal sorted [ "ab"; "åb"; "äb"; "àb"; "áb"; "âb"; "ãb"; "āb"; "ǎb" ] "ICU CLDR tie-break order"

                testCase "case folds in equality, and ORDER BY's tie-break is ICU's lowercase-first order"
                <| fun _ ->
                    Expect.equal (compare (VString "a") (VString "A")) 0 "'a' = 'A'"
                    // compareTotal (the ORDER BY comparator) breaks case
                    // ties via the full collation: lowercase first — ICU's
                    // CLDR order, not MySQL's (A|a|...); pinned for the same
                    // stability reason as the accent tie-breaks above.
                    let sorted = [ "B"; "b"; "a"; "A" ] |> List.sortWith (fun a b -> compareTotal (VString a) (VString b))
                    Expect.equal sorted [ "a"; "A"; "b"; "B" ] "lowercase-first tie-break"

                testCase "a DATE column value against a DATETIME-shaped string bound compares as a real instant, not text"
                <| fun _ ->
                    // A `VDate` against a DATETIME-shaped string must compare
                    // as a real instant, not as text — lexical order puts
                    // "2024-01-01" *before* "2024-01-01 00:00:00" and would
                    // exclude same-day rows at a BETWEEN lower bound.
                    Expect.equal (compare (VDate(DateOnly(2024, 1, 1))) (VString "2024-01-01 00:00:00")) 0 "midnight on the same day"
                    Expect.isGreaterThan (compare (VDate(DateOnly(2024, 1, 1))) (VString "2023-12-31 23:59:59")) 0 "a day after the bound"
                    Expect.isLessThan (compare (VString "2024-01-01 00:00:00") (VDate(DateOnly(2024, 1, 2)))) 0 "symmetric: string on the left"

                testCase "a DATETIME value against an unparseable string bound falls back to a text compare"
                <| fun _ ->
                    Expect.equal
                        (compare (VDateTime(DateTime(2024, 1, 1))) (VString "not a date"))
                        (compare (VString "2024-01-01 00:00:00") (VString "not a date"))
                        "text fallback" ]

          testList
              "equals"
              [ testCase "1 = '1' is true (WHERE-style implicit coercion)"
                <| fun _ -> Expect.equal (equals (VInt 1L) (VString "1")) (Some true) "1 = '1'"

                testCase "NULL = NULL is unknown, not true"
                <| fun _ -> Expect.equal (equals VNull VNull) None "null = null is unknown"

                testCase "NULL = anything is unknown"
                <| fun _ -> Expect.equal (equals VNull (VInt 1L)) None "null = 1 is unknown"

                testCase "1 = '2' is false"
                <| fun _ -> Expect.equal (equals (VInt 1L) (VString "2")) (Some false) "1 <> '2'" ]

          testList
              "truthy"
              [ testCase "NULL is unknown"
                <| fun _ -> Expect.equal (truthy VNull) None "null truthiness"

                testCase "zero is false"
                <| fun _ -> Expect.equal (truthy (VInt 0L)) (Some false) "0 is false"

                testCase "nonzero is true"
                <| fun _ -> Expect.equal (truthy (VInt 1L)) (Some true) "1 is true"

                testCase "a non-numeric string coerces to zero, so it's false"
                <| fun _ -> Expect.equal (truthy (VString "abc")) (Some false) "'abc' is false"

                testCase "a leading-numeric string is true"
                <| fun _ -> Expect.equal (truthy (VString "3abc")) (Some true) "'3abc' is true" ]

          testList
              "arithmetic"
              [ testCase "int + int stays int"
                <| fun _ -> Expect.equal (add (VInt 2L) (VInt 3L)) (VInt 5L) "2 + 3"

                testCase "int - int stays int"
                <| fun _ -> Expect.equal (sub (VInt 5L) (VInt 3L)) (VInt 2L) "5 - 3"

                testCase "signed subtraction accepts unsigned operands only inside BIGINT's signed range"
                <| fun _ ->
                    Expect.equal (subSigned (VUInt 0UL) (VInt 1L)) (VInt -1L) "unsigned zero minus one"
                    Expect.equal (subSigned (VUInt 5UL) (VUInt 2UL)) (VInt 3L) "two unsigned operands"
                    Expect.equal (subSigned (VUInt 0UL) (VDecimal 1.5M)) (VDecimal -1.5M) "decimal promotion"
                    Expect.equal (subSigned VNull (VUInt 1UL)) VNull "NULL propagation"

                    Expect.throwsC
                        (fun () -> subSigned (VUInt 9223372036854775808UL) (VInt 0L) |> ignore)
                        (function
                            | SignedOutOfRange -> ()
                            | error -> failtestf "expected SignedOutOfRange, got %A" error)

                testCase "int * int stays int"
                <| fun _ -> Expect.equal (mul (VInt 4L) (VInt 3L)) (VInt 12L) "4 * 3"

                testCase "decimal + int promotes to decimal"
                <| fun _ -> Expect.equal (add (VDecimal 1.5M) (VInt 1L)) (VDecimal 2.5M) "1.5 + 1"

                testCase "double + int promotes to double"
                <| fun _ -> Expect.equal (add (VDouble 1.5) (VInt 1L)) (VDouble 2.5) "1.5 + 1 (double)"

                testCase "any operand NULL propagates NULL"
                <| fun _ ->
                    Expect.equal (add VNull (VInt 1L)) VNull "null + 1"
                    Expect.equal (mul (VInt 1L) VNull) VNull "1 * null"

                testCase "int / int divides to decimal, scaled to the dividend's scale plus 4 (MySQL's div_precision_increment)"
                <| fun _ -> Expect.equal (div (VInt 5L) (VInt 2L)) (VDecimal 2.5000M) "5 / 2"

                testCase "a repeating quotient truncates at the same 4 extra digits, not a double's shortest round-trip"
                <| fun _ -> Expect.equal (div (VInt 1L) (VInt 3L)) (VDecimal 0.3333M) "1 / 3"

                testCase "a negative dividend keeps the sign through the decimal scale bump"
                <| fun _ -> Expect.equal (div (VInt -7L) (VInt 2L)) (VDecimal -3.5000M) "-7 / 2"

                testCase "the dividend's own scale carries into the +4, not just its type"
                <| fun _ -> Expect.equal (div (VDecimal 10.00M) (VInt 3L)) (VDecimal 3.333333M) "10.00 / 3"

                testCase "an INT dividend against a DECIMAL divisor still scales off the INT's own (zero) scale"
                <| fun _ -> Expect.equal (div (VInt 1L) (VDecimal 3.00M)) (VDecimal 0.3333M) "1 / 3.00"

                testCase "a DOUBLE operand taints the result to DOUBLE instead of DECIMAL"
                <| fun _ -> Expect.equal (div (VDouble 1.0) (VInt 3L)) (VDouble(1.0 / 3.0)) "1e0 / 3"

                testCase "division by zero yields NULL, not an exception, for both the decimal and double paths"
                <| fun _ ->
                    Expect.equal (div (VInt 1L) (VInt 0L)) VNull "1 / 0"
                    Expect.equal (div (VDouble 1.0) (VInt 0L)) VNull "1e0 / 0" ]

          testList
              "modulo"
              [ testCase "int MOD int stays int"
                <| fun _ -> Expect.equal (modulo (VInt 8L) (VInt 3L)) (VInt 2L) "8 MOD 3"

                testCase "a decimal operand keeps DECIMAL (and its own scale), unlike / — no div_precision_increment bump"
                <| fun _ -> Expect.equal (modulo (VDecimal 5.0M) (VInt 2L)) (VDecimal 1.0M) "5.0 MOD 2"

                testCase "a double operand taints the result to DOUBLE"
                <| fun _ -> Expect.equal (modulo (VDouble 5.5) (VInt 2L)) (VDouble 1.5) "5.5 MOD 2"

                testCase "modulo by zero yields NULL, not an exception"
                <| fun _ ->
                    Expect.equal (modulo (VInt 5L) (VInt 0L)) VNull "5 MOD 0"
                    Expect.equal (modulo (VDecimal 5.0M) (VInt 0L)) VNull "5.0 MOD 0" ]

          testList
              "intDiv"
              [ testCase "DIV always yields an int, truncated toward zero"
                <| fun _ -> Expect.equal (intDiv (VInt 5L) (VInt 2L)) (VInt 2L) "5 DIV 2"

                testCase "a negative dividend truncates toward zero rather than flooring"
                <| fun _ -> Expect.equal (intDiv (VInt -7L) (VInt 2L)) (VInt -3L) "-7 DIV 2"

                testCase "a float operand doesn't pre-round — DIV truncates the true quotient, not the rounded operands"
                <| fun _ ->
                    Expect.equal (intDiv (VDecimal 7.5M) (VInt 2L)) (VInt 3L) "7.5 DIV 2"
                    Expect.equal (intDiv (VInt 7L) (VDecimal 2.5M)) (VInt 2L) "7 DIV 2.5"

                testCase "DIV by zero yields NULL, not an exception"
                <| fun _ -> Expect.equal (intDiv (VInt 5L) (VInt 0L)) VNull "5 DIV 0" ]

          testList
              "Functions"
              [ testList
                    "AES"
                    [ testCase "AES_ENCRYPT uses MySQL's default aes-128-ecb key folding and binary output"
                      <| fun _ ->
                          Expect.equal
                              (call "AES_ENCRYPT" [ VString "hello"; VString "secret" ])
                              (VBytes(Convert.FromHexString "C290E8B6DE4EA5773414E019FE7F17A3"))
                              "ciphertext"

                          Expect.equal
                              (call "AES_ENCRYPT" [ VString "hello"; VString "1234567890123456x" ])
                              (VBytes(Convert.FromHexString "B91F9F7279D55B4275255DF933CEE9F6"))
                              "wrapped key"

                      testCase "AES_DECRYPT round-trips and rejects malformed or incorrectly padded ciphertext"
                      <| fun _ ->
                          let ciphertext = call "AES_ENCRYPT" [ VBytes [| 0uy; 255uy; 128uy |]; VString "secret" ]
                          Expect.equal (call "AES_DECRYPT" [ ciphertext; VString "secret" ]) (VBytes [| 0uy; 255uy; 128uy |]) "round-trip"
                          Expect.equal (call "AES_DECRYPT" [ ciphertext; VString "wrong" ]) VNull "wrong key"
                          Expect.equal (call "AES_DECRYPT" [ VBytes [| 0uy |]; VString "secret" ]) VNull "malformed block"
                          Expect.equal (call "AES_ENCRYPT" [ VNull; VString "secret" ]) VNull "null data"
                          Expect.equal (call "AES_ENCRYPT" [ VString "hello"; VNull ]) VNull "null key"

                      testCase "AES modes agree with MySQL's ECB, CBC, CFB, and OFB vectors"
                      <| fun _ ->
                          let plain, key, vector = VString "hello", VString "secret", VString "1234567890123456"
                          let binaryPlain = VBytes(Encoding.UTF8.GetBytes "hello")
                          let vectors =
                              [ "aes-128-ecb", [ plain; key ], "C290E8B6DE4EA5773414E019FE7F17A3"
                                "aes-128-cbc", [ plain; key; vector ], "E15CF4E4A472AAD6F4C09DA3FB305FE2"
                                "aes-128-cfb1", [ plain; key; vector ], "FE00C0BBC1"
                                "aes-128-cfb8", [ plain; key; vector ], "E5B3EACD01"
                                "aes-128-cfb128", [ plain; key; vector ], "E5A8898691"
                                "aes-128-ofb", [ plain; key; vector ], "E5A8898691"
                                "aes-192-cbc", [ plain; key; vector ], "B7E5A75343B842252A844B3D2F065348"
                                "aes-256-cbc", [ plain; key; vector ], "2D2DA42E9EDBB5A009EB79D0594F7A92" ]

                          for mode, args, expected in vectors do
                              let encrypt = Fsdb.Functions.aesEncrypt mode
                              let decrypt = Fsdb.Functions.aesDecrypt mode
                              let ciphertext = encrypt args
                              Expect.equal ciphertext (VBytes(Convert.FromHexString expected)) mode
                              Expect.equal (decrypt (ciphertext :: List.tail args)) binaryPlain mode

                      testCase "AES feedback modes preserve MySQL's state across multiple blocks"
                      <| fun _ ->
                          let plain = VString "the quick brown fox jumps over"
                          let key = VString "secret"
                          let vector = VString "1234567890123456"
                          let vectors =
                              [ "aes-128-cfb1", "EA5E39AB8B23B3F70DC86C20E7FB81CF5B64ABD8CB5811F7FB31D4F34A4A"
                                "aes-128-cfb8", "F9F45C432803549DDDDDC49B99C55B9651B8BB8E02999DE0168EF49F26B8"
                                "aes-128-cfb128", "F9A580CA8FCB3EDE61FD8D2EFFD2944A2D55F08A0495AC3DBAC7FFDC2593"
                                "aes-128-ofb", "F9A580CA8FCB3EDE61FD8D2EFFD2944A879CE7BF5D42C6EFB0D3CBAD529E" ]

                          for mode, expected in vectors do
                              Expect.equal
                                  (Fsdb.Functions.aesEncrypt mode [ plain; key; vector ])
                                  (VBytes(Convert.FromHexString expected))
                                  mode

                      testCase "AES feedback modes reject work beyond their per-call budgets"
                      <| fun _ ->
                          let key = VString "secret"
                          let vector = VString "1234567890123456"

                          for mode, limit in
                              [ "aes-128-cfb1", Fsdb.Limits.maxAesCfb1Bytes
                                "aes-128-cfb8", Fsdb.Limits.maxAesCfb8Bytes ] do
                              let input = VBytes(Array.zeroCreate (limit + 1))

                              for operation in [ Fsdb.Functions.aesEncrypt mode; Fsdb.Functions.aesDecrypt mode ] do
                                  Expect.throwsC
                                      (fun () -> operation [ input; key; vector ] |> ignore)
                                      (function
                                      | Fsdb.Functions.SqlError(1153, _) -> ()
                                      | other -> failtestf "expected %s to reject oversized input, got %A" mode other)

                      testCase "AES KDF output agrees with MySQL's HKDF and PBKDF2-HMAC vectors"
                      <| fun _ ->
                          Expect.equal
                              (call "AES_ENCRYPT" [ VString "hello"; VString "secret"; VString ""; VString "hkdf"; VString "salt"; VString "info" ])
                              (VBytes(Convert.FromHexString "8D5A2A4C69CA7DBA564BCDFAA5C5EA35"))
                              "hkdf"

                          Expect.equal
                              (call "AES_ENCRYPT" [ VString "hello"; VString "secret"; VString ""; VString "pbkdf2_hmac"; VString "salt"; VInt 1000L ])
                              (VBytes(Convert.FromHexString "B02BD357E6A07064764E1EA45A9544C3"))
                              "pbkdf2"

                      testCase "AES reports MySQL's invalid KDF, IV, and arity errors"
                      <| fun _ ->
                          let expectError code invoke =
                              Expect.throwsC
                                  (invoke >> ignore)
                                  (function
                                  | Fsdb.Functions.SqlError(actual, _) when actual = code -> ()
                                  | error -> failtestf "expected %d, got %A" code error)

                          expectError 1582 (fun () -> call "AES_ENCRYPT" [ VString "hello" ])
                          expectError 3235 (fun () -> call "AES_ENCRYPT" [ VString "hello"; VString "secret"; VString ""; VString "unknown" ])
                          expectError 3236 (fun () -> call "AES_ENCRYPT" [ VString "hello"; VString "secret"; VString ""; VString "pbkdf2_hmac"; VString "salt"; VInt 999L ])
                          expectError 1882 (fun () -> Fsdb.Functions.aesEncrypt "aes-128-cbc" [ VString "hello"; VString "secret"; VString "short" ]) ]

                testList
                    "JSON"
                    [ testCase "JSON_EXTRACT walks $.a.b, $[0], and $.a[2].b"
                      <| fun _ ->
                          Expect.equal
                              (call "JSON_EXTRACT" [ VJson """{"a": {"b": 1}}"""; VString "$.a.b" ])
                              (VJson "1")
                              "$.a.b"

                          Expect.equal (call "JSON_EXTRACT" [ VJson "[10, 20, 30]"; VString "$[0]" ]) (VJson "10") "$[0]"

                          Expect.equal
                              (call "JSON_EXTRACT" [ VJson """{"a": [0, 1, {"b": 5}]}"""; VString "$.a[2].b" ])
                              (VJson "5")
                              "$.a[2].b"

                      testCase "JSON_EXTRACT quotes string results (json out, not unquoted text)"
                      <| fun _ ->
                          Expect.equal
                              (call "JSON_EXTRACT" [ VJson """{"a": "hi"}"""; VString "$.a" ])
                              (VJson "\"hi\"")
                              "quoted"

                      testCase "JSON_EXTRACT $.* returns every top-level value as an array"
                      <| fun _ ->
                          Expect.equal
                              (call "JSON_EXTRACT" [ VJson """{"a": 1, "b": 2}"""; VString "$.*" ])
                              (VJson "[1, 2]")
                              "$.*"

                      testCase "JSON_EXTRACT on a missing path is NULL, not an error"
                      <| fun _ -> Expect.equal (call "JSON_EXTRACT" [ VJson "{}"; VString "$.missing" ]) VNull "missing path"

                      testCase "JSON_EXTRACT on invalid JSON text is NULL"
                      <| fun _ -> Expect.equal (call "JSON_EXTRACT" [ VString "{not json"; VString "$.a" ]) VNull "invalid json"

                      testCase "JSON_EXTRACT on NULL doc is NULL"
                      <| fun _ -> Expect.equal (call "JSON_EXTRACT" [ VNull; VString "$.a" ]) VNull "null doc"

                      testCase "JSON_VALUE returns unquoted scalar text and NULL for a missing path"
                      <| fun _ ->
                          let document = VJson """{"s":"hi","n":2,"b":true,"z":null,"a":[1]}"""
                          Expect.equal (call "JSON_VALUE" [ document; VString "$.s" ]) (VString "hi") "string"
                          Expect.equal (call "JSON_VALUE" [ document; VString "$.n" ]) (VString "2") "number"
                          Expect.equal (call "JSON_VALUE" [ document; VString "$.b" ]) (VString "true") "boolean"
                          Expect.equal (call "JSON_VALUE" [ document; VString "$.z" ]) VNull "JSON null"
                          Expect.equal (call "JSON_VALUE" [ document; VString "$.a" ]) (VString "[1]") "array"
                          Expect.equal (call "JSON_VALUE" [ document; VString "$.missing" ]) VNull "missing"

                      testCase "JSON_UNQUOTE strips the quotes from a JSON string"
                      <| fun _ -> Expect.equal (call "JSON_UNQUOTE" [ VJson "\"hi\"" ]) (VString "hi") "unquote"

                      testCase "JSON_UNQUOTE on a non-string JSON value renders its text unchanged"
                      <| fun _ -> Expect.equal (call "JSON_UNQUOTE" [ VJson "1" ]) (VString "1") "non-string"

                      testCase "fused JSON extraction preserves nested built-in results"
                      <| fun _ ->
                          let cases =
                              [ [ VJson """{"s":"hi","n":2,"b":true,"z":null,"a":[1,2]}"""; VString "$.s" ]
                                [ VJson """{"s":"hi","n":2,"b":true,"z":null,"a":[1,2]}"""; VString "$.n" ]
                                [ VJson """{"s":"hi","n":2,"b":true,"z":null,"a":[1,2]}"""; VString "$.b" ]
                                [ VJson """{"s":"hi","n":2,"b":true,"z":null,"a":[1,2]}"""; VString "$.z" ]
                                [ VJson """{"s":"hi","n":2,"b":true,"z":null,"a":[1,2]}"""; VString "$.a" ]
                                [ VJson """{"s":"hi","n":2,"b":true,"z":null,"a":[1,2]}"""; VString "$.*" ]
                                [ VJson """{"s":"hi","n":2,"b":true,"z":null,"a":[1,2]}"""; VString "$.s"; VString "$.n" ]
                                [ VJson "{}"; VString "$.missing" ]
                                [ VString "{not json"; VString "$.s" ] ]

                          for arguments in cases do
                              let nested = call "JSON_UNQUOTE" [ call "JSON_EXTRACT" arguments ]
                              Expect.equal (Fsdb.Functions.jsonExtractUnquotedFn arguments) nested (sprintf "%A" arguments)

                      testCase "JSON null-argument and malformed-path edge cases return NULL"
                      <| fun _ ->
                          Expect.equal (call "JSON_UNQUOTE" [ VNull ]) VNull "unquote null"
                          Expect.equal (call "JSON_VALID" [ VNull ]) VNull "valid null"
                          Expect.equal (call "JSON_EXTRACT" [ VJson "\"scalar\""; VString "$.*" ]) VNull "wildcard over a scalar"
                          Expect.equal (call "JSON_EXTRACT" [ VJson """{"a": 1}"""; VString "$.a.\"unterminated" ]) VNull "unterminated quoted path"
                          // array-index insert never overwrites an existing element
                          Expect.equal (call "JSON_INSERT" [ VJson "[1, 2]"; VString "$[0]"; VInt 9L ]) (VJson "[1, 2]") "array insert refuses existing index"

                      testCase "JSON_CONTAINS finds an object subset"
                      <| fun _ ->
                          Expect.equal
                              (call "JSON_CONTAINS" [ VJson """{"a": 1, "b": 2}"""; VJson """{"a": 1}""" ])
                              (VInt 1L)
                              "subset"

                          Expect.equal
                              (call "JSON_CONTAINS" [ VJson """{"a": 1, "b": 2}"""; VJson """{"a": 2}""" ])
                              (VInt 0L)
                              "not a subset"

                      testCase "JSON_CONTAINS finds an array element"
                      <| fun _ -> Expect.equal (call "JSON_CONTAINS" [ VJson "[1, 2, 3]"; VJson "2" ]) (VInt 1L) "array membership"

                      testCase "JSON_SET overwrites an existing key and adds a new one"
                      <| fun _ ->
                          Expect.equal
                              (call "JSON_SET" [ VJson """{"a": 1}"""; VString "$.a"; VInt 2L; VString "$.b"; VInt 3L ])
                              (VJson """{"a": 2, "b": 3}""")
                              "set"

                      testCase "JSON_INSERT never overwrites an existing key"
                      <| fun _ ->
                          Expect.equal
                              (call "JSON_INSERT" [ VJson """{"a": 1}"""; VString "$.a"; VInt 99L ])
                              (VJson """{"a": 1}""")
                              "insert no-op on existing key"

                      testCase "JSON_REPLACE never creates a missing key"
                      <| fun _ ->
                          Expect.equal
                              (call "JSON_REPLACE" [ VJson """{"a": 1}"""; VString "$.b"; VInt 99L ])
                              (VJson """{"a": 1}""")
                              "replace no-op on missing key"

                      testCase "JSON_REMOVE deletes a key"
                      <| fun _ ->
                          Expect.equal (call "JSON_REMOVE" [ VJson """{"a": 1, "b": 2}"""; VString "$.a" ]) (VJson """{"b": 2}""") "remove"

                      testCase "JSON_ARRAY builds a JSON array from mixed values, NULL included"
                      <| fun _ ->
                          Expect.equal (call "JSON_ARRAY" [ VInt 1L; VString "x"; VNull ]) (VJson """[1, "x", null]""") "array"

                      testCase "JSON_OBJECT builds a JSON object from key/value pairs"
                      <| fun _ -> Expect.equal (call "JSON_OBJECT" [ VString "a"; VInt 1L ]) (VJson """{"a": 1}""") "object"

                      testCase "JSON_LENGTH counts object members, array elements, and scalars"
                      <| fun _ ->
                          Expect.equal (call "JSON_LENGTH" [ VJson """{"a": 1, "b": 2}""" ]) (VInt 2L) "object"
                          Expect.equal (call "JSON_LENGTH" [ VJson "[1, 2, 3]" ]) (VInt 3L) "array"
                          Expect.equal (call "JSON_LENGTH" [ VJson "1" ]) (VInt 1L) "scalar"

                      testCase "JSON_VALID distinguishes valid from invalid JSON text"
                      <| fun _ ->
                          Expect.equal (call "JSON_VALID" [ VString """{"a": 1}""" ]) (VInt 1L) "valid"
                          Expect.equal (call "JSON_VALID" [ VString "{not json" ]) (VInt 0L) "invalid"

                      testCase "JSON_SCHEMA_VALID applies Draft 4 object, number, and required constraints"
                      <| fun _ ->
                          let schema =
                              VString
                                  """{"type":"object","properties":{"latitude":{"type":"number","minimum":-90,"maximum":90},"longitude":{"type":"number","minimum":-180,"maximum":180}},"required":["latitude","longitude"]}"""

                          Expect.equal
                              (call "JSON_SCHEMA_VALID" [ schema; VString """{"latitude":63.444697,"longitude":10.445118}""" ])
                              (VInt 1L)
                              "valid coordinate"

                          Expect.equal
                              (call "JSON_SCHEMA_VALID" [ schema; VString """{"latitude":91,"longitude":0}""" ])
                              (VInt 0L)
                              "out-of-range latitude"

                          Expect.equal (call "JSON_SCHEMA_VALID" [ schema; VString "{}" ]) (VInt 0L) "missing required members"

                      testCase "JSON_SCHEMA_VALIDATION_REPORT gives MySQL's first-failure shape"
                      <| fun _ ->
                          let schema = VString """{"type":"object","properties":{"longitude":{"maximum":180}}}"""

                          Expect.equal
                              (call "JSON_SCHEMA_VALIDATION_REPORT" [ schema; VString """{"longitude":310}""" ])
                              (VJson
                                  """{"valid": false, "reason": "The JSON document location '#/longitude' failed requirement 'maximum' at JSON Schema location '#/properties/longitude'", "schema-location": "#/properties/longitude", "document-location": "#/longitude", "schema-failed-keyword": "maximum"}""")
                              "range failure"

                          Expect.equal
                              (call "JSON_SCHEMA_VALIDATION_REPORT" [ schema; VString """{"longitude":10}""" ])
                              (VJson """{"valid": true}""")
                              "valid report"

                          let required = VString """{"type":"object","required":["latitude"]}"""

                          Expect.equal
                              (call "JSON_SCHEMA_VALIDATION_REPORT" [ required; VString "{}" ])
                              (VJson
                                  """{"valid": false, "reason": "The JSON document location '#' failed requirement 'required' at JSON Schema location '#'", "schema-location": "#", "document-location": "#", "schema-failed-keyword": "required"}""")
                              "required report"

                          Expect.equal
                              (call "JSON_SCHEMA_VALIDATION_REPORT" [ VString "{\"type\":\"integer\"}"; VString "\"x\"" ])
                              (VJson
                                  """{"valid": false, "reason": "The JSON document location '#' failed requirement 'type' at JSON Schema location '#'", "schema-location": "#", "document-location": "#", "schema-failed-keyword": "type"}""")
                              "root type failure"

                      testCase "JSON schema ignores format assertions like MySQL"
                      <| fun _ ->
                          Expect.equal
                              (call "JSON_SCHEMA_VALID" [ VString """{"type":"string","format":"email"}"""; VString "\"not-an-email\"" ])
                              (VInt 1L)
                              "format annotations do not reject an otherwise valid string"

                      testCase "JSON schema refuses local and remote references like MySQL"
                      <| fun _ ->
                          for schema in
                              [ VString """{"$ref":"#/definitions/integer","definitions":{"integer":{"type":"integer"}}}"""
                                VString """{"$ref":"https://example.invalid/schema"}""" ] do
                              Expect.throwsC
                                  (fun () -> call "JSON_SCHEMA_VALID" [ schema; VString "{}" ] |> ignore)
                                  (fun error ->
                                      match error with
                                      | Fsdb.Functions.SqlError(1235, _) -> ()
                                      | other -> failtestf "expected 1235, got %A" other)

                      testCase "JSON schema enforces property dependencies"
                      <| fun _ ->
                          let schema = VString """{"type":"object","dependencies":{"credit_card":["billing_address"]}}"""
                          Expect.equal (call "JSON_SCHEMA_VALID" [ schema; VString """{"credit_card":1234}""" ]) (VInt 0L) "missing dependency"
                          Expect.equal
                              (call "JSON_SCHEMA_VALIDATION_REPORT" [ schema; VString """{"credit_card":1234}""" ])
                              (VJson
                                  """{"valid": false, "reason": "The JSON document location '#' failed requirement 'dependencies' at JSON Schema location '#'", "schema-location": "#", "document-location": "#", "schema-failed-keyword": "dependencies"}""")
                              "dependency report"

                          Expect.equal
                              (call "JSON_SCHEMA_VALID" [ schema; VString """{"credit_card":1234,"billing_address":"x"}""" ])
                              (VInt 1L)
                              "dependency present"

                      testCase "JSON schema applies bounded string patterns"
                      <| fun _ ->
                          let schema = VString """{"type":"string","pattern":"^[A-Z]{2}-[0-9]{3}$"}"""
                          Expect.equal (call "JSON_SCHEMA_VALID" [ schema; VString "\"NO-123\"" ]) (VInt 1L) "matching pattern"
                          Expect.equal (call "JSON_SCHEMA_VALID" [ schema; VString "\"no-123\"" ]) (VInt 0L) "non-matching pattern"

                          Expect.equal
                              (call "JSON_SCHEMA_VALIDATION_REPORT" [ schema; VString "\"no-123\"" ])
                              (VJson
                                  """{"valid": false, "reason": "The JSON document location '#' failed requirement 'pattern' at JSON Schema location '#'", "schema-location": "#", "document-location": "#", "schema-failed-keyword": "pattern"}""")
                              "pattern report"

                          let digit = VString """{"type":"string","pattern":"^\\d$"}"""
                          Expect.equal (call "JSON_SCHEMA_VALID" [ digit; VString "\"1\"" ]) (VInt 1L) "ASCII digit"
                          Expect.equal (call "JSON_SCHEMA_VALID" [ digit; VString "\"١\"" ]) (VInt 0L) "non-ASCII digit"

                      testCase "JSON schema applies pattern properties to matching member values"
                      <| fun _ ->
                          let schema =
                              VString
                                  """{"type":"object","patternProperties":{"^S_":{"type":"string"}},"additionalProperties":false}"""

                          Expect.equal (call "JSON_SCHEMA_VALID" [ schema; VString """{"S_name":"Ada"}""" ]) (VInt 1L) "matching member"
                          Expect.equal (call "JSON_SCHEMA_VALID" [ schema; VString """{"S_name":1}""" ]) (VInt 0L) "member constraint"
                          Expect.equal (call "JSON_SCHEMA_VALID" [ schema; VString """{"name":"Ada"}""" ]) (VInt 0L) "additional property"

                          Expect.equal
                              (call "JSON_SCHEMA_VALIDATION_REPORT" [ schema; VString """{"S_name":1}""" ])
                              (VJson
                                  """{"valid": false, "reason": "The JSON document location '#/S_name' failed requirement 'patternProperties' at JSON Schema location '#'", "schema-location": "#", "document-location": "#/S_name", "schema-failed-keyword": "patternProperties"}""")
                              "pattern property report"

                      testCase "JSON schema ignores invalid patterns and bounds catastrophic ones"
                      <| fun _ ->
                          Expect.equal
                              (call "JSON_SCHEMA_VALID" [ VString """{"type":"string","pattern":"["}"""; VString "\"x\"" ])
                              (VInt 1L)
                              "invalid pattern"

                          let schema = VString """{"type":"string","pattern":"(a+)+$"}"""
                          let document = VString ("\"" + String.replicate 100_000 "a" + "!\"")

                          Expect.throwsC
                              (fun () -> call "JSON_SCHEMA_VALID" [ schema; document ] |> ignore)
                              (fun error ->
                                  match error with
                                  | Fsdb.Functions.SqlError(1235, _) -> ()
                                  | other -> failtestf "expected 1235, got %A" other)

                      testCase "JSON schema bounds pattern-property matching across a document"
                      <| fun _ ->
                          let document =
                              [ 0 .. 1_024 ]
                              |> List.map (fun index -> sprintf "\"p%d\":0" index)
                              |> String.concat ","
                              |> sprintf "{%s}"
                              |> VString

                          let schema = VString """{"type":"object","patternProperties":{"^p":{}}}"""

                          Expect.throwsC
                              (fun () -> call "JSON_SCHEMA_VALID" [ schema; document ] |> ignore)
                              (fun error ->
                                  match error with
                                  | Fsdb.Functions.SqlError(1235, _) -> ()
                                  | other -> failtestf "expected 1235, got %A" other)

                      testCase "JSON schema rejects references even when they have siblings"
                      <| fun _ ->
                          let schema =
                              VString
                                  """{"$ref":"#/definitions/letters","pattern":"^b+$","definitions":{"letters":{"type":"string","pattern":"^a+$"}}}"""

                          Expect.throwsC
                              (fun () -> call "JSON_SCHEMA_VALID" [ schema; VString "\"aaa\"" ] |> ignore)
                              (function
                              | Fsdb.Functions.SqlError(1235, _) -> ()
                              | other -> failtestf "expected 1235, got %A" other)

                      testCase "JSON schema rejects recursive local references"
                      <| fun _ ->
                          let schema =
                              VString
                                  """{"$ref":"#/definitions/node","definitions":{"node":{"type":"object","properties":{"value":{"type":"string","pattern":"^a+$"},"next":{"$ref":"#/definitions/node"}}}}}"""

                          for functionName, recursiveSchema, document in
                              [ "JSON_SCHEMA_VALID", schema, VString """{"value":"a","next":{"value":"a"}}"""
                                "JSON_SCHEMA_VALIDATION_REPORT", schema, VString """{"value":"a","next":{"value":"b"}}"""
                                "JSON_SCHEMA_VALID", VString """{"$ref":"#"}""", VString "{}" ] do
                              Expect.throwsC
                                  (fun () -> call functionName [ recursiveSchema; document ] |> ignore)
                                  (fun error ->
                                      match error with
                                      | Fsdb.Functions.SqlError(1235, _) -> ()
                                      | other -> failtestf "expected 1235, got %A" other)

                      testCase "JSON schema functions return NULL for a SQL NULL argument and reject invalid JSON"
                      <| fun _ ->
                          let schema = VString """{"type":"object"}"""
                          Expect.equal (call "JSON_SCHEMA_VALID" [ VNull; VString "{}" ]) VNull "null schema"
                          Expect.equal (call "JSON_SCHEMA_VALIDATION_REPORT" [ schema; VNull ]) VNull "null document"

                          Expect.throwsC
                              (fun () -> call "JSON_SCHEMA_VALID" [ schema; VString "not json" ] |> ignore)
                              (fun error ->
                                  match error with
                                  | Fsdb.Functions.SqlError(3141, _) -> ()
                                  | other -> failtestf "expected 3141, got %A" other)

                          Expect.throwsC
                              (fun () -> call "JSON_SCHEMA_VALID" [ VString """{"required":1}"""; VString "{}" ] |> ignore)
                              (fun error ->
                                  match error with
                                  | Fsdb.Functions.SqlError(3853, _) -> ()
                                  | other -> failtestf "expected 3853, got %A" other)

                      testCase "JSON_KEYS lists an object's top-level keys"
                      <| fun _ -> Expect.equal (call "JSON_KEYS" [ VJson """{"a": 1, "b": 2}""" ]) (VJson """["a", "b"]""") "keys"

                      testCase "JSON_TYPE names each JSON value's kind"
                      <| fun _ ->
                          Expect.equal (call "JSON_TYPE" [ VJson """{"a": 1}""" ]) (VString "OBJECT") "object"
                          Expect.equal (call "JSON_TYPE" [ VJson "[1, 2]" ]) (VString "ARRAY") "array"
                          Expect.equal (call "JSON_TYPE" [ VJson "\"hi\"" ]) (VString "STRING") "string"
                          Expect.equal (call "JSON_TYPE" [ VJson "1" ]) (VString "INTEGER") "integer"
                          Expect.equal (call "JSON_TYPE" [ VJson "1.5" ]) (VString "DOUBLE") "double"
                          Expect.equal (call "JSON_TYPE" [ VJson "true" ]) (VString "BOOLEAN") "boolean"
                          Expect.equal (call "JSON_TYPE" [ VJson "null" ]) (VString "NULL") "json null"
                          Expect.equal (call "JSON_TYPE" [ VNull ]) VNull "sql null"

                      testCase "JSON_CONTAINS with a path searches that subtree, and scalar/null equality works"
                      <| fun _ ->
                          Expect.equal (call "JSON_CONTAINS" [ VJson """{"a": [1, 2, 3]}"""; VJson "2"; VString "$.a" ]) (VInt 1L) "path hit"
                          Expect.equal (call "JSON_CONTAINS" [ VJson """{"a": [1, 2, 3]}"""; VJson "9"; VString "$.a" ]) (VInt 0L) "path miss"
                          Expect.equal (call "JSON_CONTAINS" [ VJson """{"a": 1}"""; VJson "1"; VString "$.b" ]) VNull "missing path is NULL"
                          Expect.equal (call "JSON_CONTAINS" [ VJson "1"; VJson "1" ]) (VInt 1L) "scalar equality"
                          Expect.equal (call "JSON_CONTAINS" [ VJson "1"; VJson "2" ]) (VInt 0L) "scalar inequality"
                          Expect.equal (call "JSON_CONTAINS" [ VJson "null"; VJson "null" ]) (VInt 1L) "json null contains json null"
                          Expect.equal (call "JSON_CONTAINS" [ VJson """{"a": 1}"""; VJson "null" ]) (VInt 0L) "non-null does not contain null"

                      testCase "JSON_LENGTH with a path measures that subtree"
                      <| fun _ ->
                          Expect.equal (call "JSON_LENGTH" [ VJson """{"a": [1, 2, 3]}"""; VString "$.a" ]) (VInt 3L) "array subtree"
                          Expect.equal (call "JSON_LENGTH" [ VJson """{"a": {"x": 1, "y": 2}}"""; VString "$.a" ]) (VInt 2L) "object subtree"

                      testCase "JSON_KEYS with a path lists that object's keys"
                      <| fun _ ->
                          Expect.equal (call "JSON_KEYS" [ VJson """{"a": {"x": 1, "y": 2}}"""; VString "$.a" ]) (VJson """["x", "y"]""") "nested keys"

                      testCase "JSON_SET/INSERT/REPLACE/REMOVE walk nested object and array paths"
                      <| fun _ ->
                          Expect.equal
                              (call "JSON_SET" [ VJson """{"a": {"b": 1}}"""; VString "$.a.b"; VInt 2L ])
                              (VJson """{"a": {"b": 2}}""")
                              "set through a nested object key"
                          Expect.equal
                              (call "JSON_SET" [ VJson """[{"x": 1}]"""; VString "$[0].x"; VInt 9L ])
                              (VJson """[{"x": 9}]""")
                              "set through array index then object key"
                          Expect.equal
                              (call "JSON_INSERT" [ VJson """{"a": {"b": 1}}"""; VString "$.a.b"; VInt 99L ])
                              (VJson """{"a": {"b": 1}}""")
                              "insert never overwrites a nested existing key"
                          Expect.equal
                              (call "JSON_REPLACE" [ VJson """{"a": {"b": 1}}"""; VString "$.a.c"; VInt 99L ])
                              (VJson """{"a": {"b": 1}}""")
                              "replace never creates a nested missing key"
                          Expect.equal
                              (call "JSON_REMOVE" [ VJson """{"a": {"b": 1, "c": 2}}"""; VString "$.a.b" ])
                              (VJson """{"a": {"c": 2}}""")
                              "remove a nested object key"
                          Expect.equal (call "JSON_REMOVE" [ VJson "[1, 2, 3]"; VString "$[0]" ]) (VJson "[2, 3]") "remove an array element"

                      testCase "JSON_SEARCH finds string leaves by pattern in one/all modes"
                      <| fun _ ->
                          Expect.equal
                              (call "JSON_SEARCH" [ VJson """{"a": ["x", "y"], "b": "y"}"""; VString "one"; VString "y" ])
                              (VJson "\"$.a[1]\"")
                              "one returns the first matching path"
                          Expect.equal
                              (call "JSON_SEARCH" [ VJson """{"a": "y", "b": ["z", "y"]}"""; VString "all"; VString "y" ])
                              (VJson """["$.a", "$.b[1]"]""")
                              "all returns every matching path"
                          Expect.equal
                              (call "JSON_SEARCH" [ VJson """{"a": "x"}"""; VString "one"; VString "zzz" ])
                              VNull
                              "no match is NULL"
                          Expect.equal
                              (call "JSON_SEARCH" [ VJson """{"a": "10%", "b": "100"}"""; VString "one"; VString "10\\%"; VString "\\" ])
                              (VJson "\"$.a\"")
                              "escape_char makes a wildcard literal"
                          Expect.equal
                              (call "JSON_SEARCH" [ VJson """{"a": {"x": "hit"}, "b": "hit"}"""; VString "all"; VString "hit"; VString "\\"; VString "$.a" ])
                              (VJson "\"$.a.x\"")
                              "path arguments restrict the search"
                          Expect.equal
                              (call "JSON_SEARCH" [ VJson """{"a": "hit", "b": "hit"}"""; VString "all"; VString "hit"; VString "\\"; VString "$.*" ])
                              (VJson """["$.a", "$.b"]""")
                              "wildcard paths retain concrete result paths"

                          let adversarial = String.replicate 20_000 "%" + "b"
                          let timer = Diagnostics.Stopwatch.StartNew()
                          let result = call "JSON_SEARCH" [ VJson("\"" + String.replicate 20_000 "." + "\""); VString "one"; VString adversarial ]
                          timer.Stop()
                          Expect.equal result VNull "a wildcard-heavy non-match stays a non-match"

                          if not (TestSupport.skipTimingAssertions ()) then
                              Expect.isLessThan timer.Elapsed (TimeSpan.FromSeconds 1.0) "wildcards are matched iteratively" ]

                testCase "WEIGHT_STRING exposes the default collation key"
                <| fun _ ->
                    let weight value = call "WEIGHT_STRING" [ VString value ]
                    let utf8Bin = tryFind "utf8mb4_bin" |> Option.get
                    let latin1Bin = tryFind "latin1_bin" |> Option.get
                    Expect.equal (weight "Åge") (weight "age") "default collation folds case and accents"
                    Expect.notEqual (weight "age") (weight "axe") "different primary weights remain distinct"
                    Expect.notEqual (weight "a") (weight "a ") "trailing spaces retain their weight"
                    Expect.equal (call "WEIGHT_STRING" [ VNull ]) VNull "NULL propagates"
                    Expect.equal (call "WEIGHT_STRING" [ VBytes [| 0x61uy; 0x00uy |] ]) (VBytes [| 0x61uy; 0x00uy |]) "binary input stays byte-exact"
                    Expect.equal (call "WEIGHT_STRING" [ VBit(8, 128UL) ]) (VBytes [| 0x80uy |]) "BIT input stays byte-exact"
                    Expect.equal (weightStringBinary 2 (VBit(8, 128UL))) (VBytes [| 0x80uy; 0x00uy |]) "BINARY width pads BIT bytes"
                    Expect.equal (weightString utf8Bin (VString "a")) (VBytes [| 0x00uy; 0x00uy; 0x61uy |]) "utf8mb4 binary collation uses code points"
                    Expect.equal (weightString utf8Bin (VString "a ")) (VBytes [| 0x00uy; 0x00uy; 0x61uy; 0x00uy; 0x00uy; 0x20uy |]) "utf8mb4 binary collation retains trailing spaces"
                    Expect.equal (weightStringChar utf8Bin 3 (VString "a")) (VBytes [| 0x00uy; 0x00uy; 0x61uy; 0x00uy; 0x00uy; 0x20uy; 0x00uy; 0x00uy; 0x20uy |]) "CHAR width pads text before weighting"
                    Expect.equal (weightStringChar latin1Bin 3 (VString "a")) (VBytes [| 0x61uy; 0x20uy; 0x20uy |]) "latin1 CHAR width pads bytes"
                    Expect.equal (weightStringChar utf8Bin 2 (VBytes [| 0x61uy; 0x00uy |])) (VBytes [| 0x61uy; 0x00uy |]) "CHAR preserves raw bytes"
                    Expect.equal (weightStringChar utf8Bin 3 (VBit(8, 128UL))) (VBytes [| 0x80uy |]) "CHAR preserves BIT bytes"

                    let oversized, conditions =
                        Fsdb.Diagnostics.capture (fun () ->
                            weightStringChar utf8Bin (Fsdb.Limits.maxAllowedPacket / 3 + 1) (VString "a"))

                    Expect.equal oversized VNull "an oversized generated weight returns NULL"
                    Expect.equal (conditions |> List.map _.Code) [ 1301 ] "the allocation is rejected with MySQL's warning"

                    for name, factor in [ "utf8mb4_0900_bin", 4; "utf8mb4_general_ci", 16 ] do
                        let collation = tryFind name |> Option.get
                        let value, conditions =
                            Fsdb.Diagnostics.capture (fun () ->
                                weightStringChar collation (Fsdb.Limits.maxAllowedPacket / factor + 1) (VString "😀"))

                        Expect.equal value VNull (name + " rejects before creating an oversized weight")
                        Expect.equal (conditions |> List.map _.Code) [ 1301 ] (name + " records the allocation warning")

                testList
                    "Dates"
                    [ testCase "component and calendar functions distinguish zero dates"
                      <| fun _ ->
                          let partial = VZeroDate(tryZeroDate 2020 1 0 |> Option.get)
                          let allZero = VZeroDate(tryZeroDate 0 0 0 |> Option.get)
                          Expect.equal (call "YEAR" [ partial ]) (VInt 2020L) "year survives"
                          Expect.equal (call "MONTH" [ partial ]) (VInt 1L) "month survives"
                          Expect.equal (call "DAYOFMONTH" [ partial ]) (VInt 0L) "zero day survives"
                          Expect.equal (call "DAY" [ partial ]) (VInt 0L) "DAY matches DAYOFMONTH"
                          Expect.equal (call "QUARTER" [ partial ]) (VInt 1L) "quarter keeps a nonzero month"
                          Expect.equal (call "QUARTER" [ allZero ]) (VInt 0L) "quarter retains a zero month"
                          Expect.equal (call "DATE_FORMAT" [ partial; VString "%Y-%m-%d" ]) (VString "2020-01-00") "format preserves components"
                          Expect.equal (call "LAST_DAY" [ partial ]) (VDate(DateOnly(2020, 1, 31))) "calendar month remains known"
                          let zeroDateTime = VZeroDateTime(tryZeroDateTime (tryZeroDate 2020 0 1 |> Option.get) 12 34 56 0 |> Option.get)
                          Expect.equal (call "DATE_FORMAT" [ zeroDateTime; VString "%Y-%m-%d %H:%i:%s" ]) (VString "2020-00-01 12:34:56") "format preserves time"
                          Expect.equal (call "HOUR" [ zeroDateTime ]) (VInt 12L) "hour survives"
                          Expect.equal (call "MINUTE" [ zeroDateTime ]) (VInt 34L) "minute survives"
                          Expect.equal (call "SECOND" [ zeroDateTime ]) (VInt 56L) "second survives"
                          Expect.equal (call "EXTRACT" [ VString "YEAR_MONTH"; partial ]) (VInt 202001L) "year and month survive extraction"
                          Expect.equal (call "EXTRACT" [ VString "DAY"; partial ]) (VInt 0L) "zero day survives extraction"
                          Expect.equal (call "EXTRACT" [ VString "HOUR"; zeroDateTime ]) (VInt 12L) "hour survives extraction"
                          Expect.equal (call "DATE_FORMAT" [ allZero; VString "%Y-%m-%d" ]) (VString "0000-00-00") "all-zero numeric fields survive"

                      testCase "NOW truncates to whole seconds (MySQL NOW() has precision 0)"
                      <| fun _ ->
                          // `DateTime.Now` carries 100 ns ticks; MySQL's NOW()
                          // has no fractional part, so NOW() must truncate at
                          // the source or `toText` would render spurious
                          // microseconds real MySQL never shows.
                          match call "NOW" [] with
                          | VDateTime dt ->
                              Expect.equal (dt.Ticks % TimeSpan.TicksPerSecond) 0L "NOW() has no sub-second component"
                          | other -> failtestf "expected VDateTime from NOW(), got %A" other

                      testCase "NOW(N) rounds the clock to N fractional digits (MySQL NOW(6) has microseconds)"
                      <| fun _ ->
                          // Can't assert an exact time, but the tick granularity
                          // is deterministic: fsp 6 rounds to whole microseconds
                          // (10-tick units), fsp 3 to milliseconds (10_000-tick
                          // units), fsp 0 to whole seconds.
                          let ticksOf args =
                              match call "NOW" args with
                              | VDateTime dt -> dt.Ticks
                              | other -> failtestf "expected VDateTime, got %A" other
                          Expect.equal (ticksOf [ VInt 6L ] % 10L) 0L "NOW(6) rounded to microseconds"
                          Expect.equal (ticksOf [ VInt 3L ] % 10_000L) 0L "NOW(3) rounded to milliseconds"
                          Expect.equal (ticksOf [ VInt 0L ] % TimeSpan.TicksPerSecond) 0L "NOW(0) rounded to seconds"

                      testCase "TIMESTAMP coerces a date or string to a datetime"
                      <| fun _ ->
                          Expect.equal (call "TIMESTAMP" [ VDate(DateOnly(2024, 1, 1)) ]) (VDateTime(DateTime(2024, 1, 1, 0, 0, 0))) "date gains midnight"
                          Expect.equal (call "TIMESTAMP" [ VString "2024-03-05 13:45:09" ]) (VDateTime(DateTime(2024, 3, 5, 13, 45, 9))) "string parses"
                          Expect.equal (call "TIMESTAMP" [ VNull ]) VNull "null"

                      testCase "DATE_ADD/DATE_SUB apply an INTERVAL-encoded argument"
                      <| fun _ ->
                          let interval = call "INTERVAL" [ VInt 3L; VString "DAY" ]

                          Expect.equal
                              (call "DATE_ADD" [ VDate(DateOnly(2024, 1, 1)); interval ])
                              (VDate(DateOnly(2024, 1, 4)))
                              "date_add 3 days"

                          Expect.equal
                              (call "DATE_SUB" [ VDate(DateOnly(2024, 1, 4)); interval ])
                              (VDate(DateOnly(2024, 1, 1)))
                              "date_sub 3 days"

                      testCase "DATE_ADD on a datetime with a time-bearing unit stays a datetime"
                      <| fun _ ->
                          Expect.equal
                              (call "DATE_ADD" [ VDateTime(DateTime(2024, 1, 1, 10, 0, 0)); call "INTERVAL" [ VInt 90L; VString "MINUTE" ] ])
                              (VDateTime(DateTime(2024, 1, 1, 11, 30, 0)))
                              "date_add 90 minutes"

                      testCase "DATE_ADD tolerates a plain 'N UNIT' string interval"
                      <| fun _ ->
                          Expect.equal
                              (call "DATE_ADD" [ VDate(DateOnly(2024, 1, 1)); VString "1 MONTH" ])
                              (VDate(DateOnly(2024, 2, 1)))
                              "date_add '1 MONTH'"

                      testCase "DATE_ADD/DATE_SUB propagate NULL"
                      <| fun _ -> Expect.equal (call "DATE_ADD" [ VNull; VString "1 DAY" ]) VNull "null date"

                      testCase "DATE_ADD on a date-only VString stays a date, not a midnight datetime"
                      <| fun _ ->
                          // The parser never types a SQL string literal as
                          // `VDate` — `DATE_ADD('2024-01-15', INTERVAL 10
                          // DAY)` still has to answer with a plain date.
                          Expect.equal
                              (call "DATE_ADD" [ VString "2024-01-15"; call "INTERVAL" [ VInt 10L; VString "DAY" ] ])
                              (VDate(DateOnly(2024, 1, 25)))
                              "date-only string stays a date"

                          Expect.equal
                              (call "DATE_ADD" [ VString "2024-01-15 10:00:00"; call "INTERVAL" [ VInt 1L; VString "HOUR" ] ])
                              (VDateTime(DateTime(2024, 1, 15, 11, 0, 0)))
                              "a time-bearing string still becomes a datetime"

                      testCase "DATE_ADD accepts compact MySQL dates"
                      <| fun _ ->
                          Expect.equal
                              (call "DATE_ADD" [ VString "19700101"; call "INTERVAL" [ VInt 946771200L; VString "SECOND" ] ])
                              (VDateTime(DateTime(2000, 1, 2, 0, 0, 0)))
                              "eight-digit date"

                          Expect.equal
                              (call "DATE_ADD" [ VString "700101"; call "INTERVAL" [ VInt 0L; VString "SECOND" ] ])
                              (VDateTime(DateTime(1970, 1, 1, 0, 0, 0)))
                              "six-digit date"

                      testCase "DATEDIFF counts whole days, ignoring time"
                      <| fun _ ->
                          Expect.equal
                              (call "DATEDIFF" [ VDateTime(DateTime(2024, 1, 10, 23, 0, 0)); VDateTime(DateTime(2024, 1, 1, 1, 0, 0)) ])
                              (VInt 9L)
                              "datediff"

                      testCase "DATE_FORMAT renders the common specifiers"
                      <| fun _ ->
                          Expect.equal
                              (call "DATE_FORMAT" [ VDateTime(DateTime(2024, 3, 5, 13, 45, 9)); VString "%Y-%m-%d %H:%i:%s" ])
                              (VString "2024-03-05 13:45:09")
                              "date_format"

                      testCase "DATE_FORMAT works on a VString datetime, not just VDateTime"
                      <| fun _ ->
                          Expect.equal
                              (call "DATE_FORMAT" [ VString "2024-03-05 13:45:09"; VString "%Y-%m-%d" ])
                              (VString "2024-03-05")
                              "date_format on string"

                      testCase "DATE truncates to the date part"
                      <| fun _ -> Expect.equal (call "DATE" [ VDateTime(DateTime(2024, 3, 5, 13, 45, 9)) ]) (VDate(DateOnly(2024, 3, 5))) "date"

                      testCase "YEAR/MONTH/DAY/HOUR/MINUTE/SECOND extract their date part"
                      <| fun _ ->
                          let dt = VDateTime(DateTime(2024, 3, 5, 13, 45, 9))
                          Expect.equal (call "YEAR" [ dt ]) (VInt 2024L) "year"
                          Expect.equal (call "MONTH" [ dt ]) (VInt 3L) "month"
                          Expect.equal (call "DAY" [ dt ]) (VInt 5L) "day"
                          Expect.equal (call "HOUR" [ dt ]) (VInt 13L) "hour"
                          Expect.equal (call "MINUTE" [ dt ]) (VInt 45L) "minute"
                          Expect.equal (call "SECOND" [ dt ]) (VInt 9L) "second"

                      testCase "DAYOFWEEK/DAYNAME/MONTHNAME match MySQL (1 = Sunday)"
                      <| fun _ ->
                          let sunday = VDate(DateOnly(2024, 3, 3))
                          Expect.equal (call "DAYOFWEEK" [ sunday ]) (VInt 1L) "sunday is 1"
                          Expect.equal (call "DAYNAME" [ sunday ]) (VString "Sunday") "dayname"
                          Expect.equal (call "MONTHNAME" [ sunday ]) (VString "March") "monthname"

                      testCase "QUARTER buckets the month into 1-4"
                      <| fun _ -> Expect.equal (call "QUARTER" [ VDate(DateOnly(2024, 8, 1)) ]) (VInt 3L) "august is q3"

                      testCase "UNIX_TIMESTAMP/FROM_UNIXTIME round-trip"
                      <| fun _ ->
                          let dt = VDateTime(DateTime(2024, 1, 1, 0, 0, 0))
                          let ts = call "UNIX_TIMESTAMP" [ dt ]
                          Expect.equal (call "FROM_UNIXTIME" [ ts ]) dt "round trip"

                      testCase "UNIX_TIMESTAMP() agrees with NOW() (both read the same clock)"
                      <| fun _ ->
                          let nowTs = call "UNIX_TIMESTAMP" [ call "NOW" [] ]
                          let bareTs = call "UNIX_TIMESTAMP" []

                          match nowTs, bareTs with
                          | VInt a, VInt b -> Expect.isTrue (abs (a - b) <= 1L) "UNIX_TIMESTAMP() and UNIX_TIMESTAMP(NOW()) read the same clock, not one UTC and one local"
                          | other -> failtestf "expected two VInt timestamps, got %A" other

                      testCase "TIMESTAMPDIFF computes whole units between two datetimes"
                      <| fun _ ->
                          Expect.equal
                              (call
                                  "TIMESTAMPDIFF"
                                  [ VString "DAY"; VDate(DateOnly(2024, 1, 1)); VDate(DateOnly(2024, 1, 11)) ])
                              (VInt 10L)
                              "timestampdiff days"

                      testCase "TIMESTAMPDIFF MONTH/YEAR overshoot by one when the diff is negative"
                      <| fun _ ->
                          Expect.equal
                              (call
                                  "TIMESTAMPDIFF"
                                  [ VString "MONTH"; VDate(DateOnly(2024, 3, 31)); VDate(DateOnly(2024, 1, 1)) ])
                              (VInt -2L)
                              "backwards month diff"

                          Expect.equal
                              (call
                                  "TIMESTAMPDIFF"
                                  [ VString "YEAR"; VDate(DateOnly(2024, 6, 1)); VDate(DateOnly(2023, 1, 1)) ])
                              (VInt -1L)
                              "backwards year diff"

                      testCase "TIMESTAMPDIFF QUARTER applies the same whole-unit day guard as MONTH/YEAR"
                      <| fun _ ->
                          Expect.equal
                              (call "TIMESTAMPDIFF" [ VString "QUARTER"; VDate(DateOnly(2024, 1, 31)); VDate(DateOnly(2024, 4, 30)) ])
                              (VInt 0L)
                              "not a whole quarter yet — day 30 < day 31"

                          Expect.equal
                              (call "TIMESTAMPDIFF" [ VString "QUARTER"; VDate(DateOnly(2024, 1, 30)); VDate(DateOnly(2024, 4, 30)) ])
                              (VInt 1L)
                              "exactly 3 whole months is a whole quarter"

                      testCase "TIMESTAMPDIFF calendar units include time of day in whole-unit boundaries"
                      <| fun _ ->
                          let start = VDateTime(DateTime(1975, 11, 1, 16, 11, 57))
                          let beforeBoundary = VDateTime(DateTime(2030, 1, 1, 0, 0, 0))
                          let atBoundary = VDateTime(DateTime(2030, 1, 1, 16, 11, 57))

                          Expect.equal
                              (call "TIMESTAMPDIFF" [ VString "MONTH"; start; beforeBoundary ])
                              (VInt 649L)
                              "same day before the source time is not a whole month"

                          Expect.equal
                              (call "TIMESTAMPDIFF" [ VString "MONTH"; start; atBoundary ])
                              (VInt 650L)
                              "the source time reaches the next whole month"

                          Expect.equal
                              (call "TIMESTAMPDIFF" [ VString "YEAR"; start; VDateTime(DateTime(2030, 11, 1, 0, 0, 0)) ])
                              (VInt 54L)
                              "year boundaries include time of day"

                      testCase "LAST_DAY finds the month's final day"
                      <| fun _ -> Expect.equal (call "LAST_DAY" [ VDate(DateOnly(2024, 2, 15)) ]) (VDate(DateOnly(2024, 2, 29))) "leap february"

                      testCase "STR_TO_DATE parses a common format"
                      <| fun _ ->
                          Expect.equal (call "STR_TO_DATE" [ VString "2024-03-05"; VString "%Y-%m-%d" ]) (VDate(DateOnly(2024, 3, 5))) "str_to_date"

                      testCase "STR_TO_DATE parses time parts, abbreviated and full month names"
                      <| fun _ ->
                          Expect.equal
                              (call "STR_TO_DATE" [ VString "2024-03-05 13:45:09"; VString "%Y-%m-%d %H:%i:%s" ])
                              (VDateTime(DateTime(2024, 3, 5, 13, 45, 9)))
                              "date plus time"
                          Expect.equal
                              (call "STR_TO_DATE" [ VString "05-Mar-2024"; VString "%d-%b-%Y" ])
                              (VDate(DateOnly(2024, 3, 5)))
                              "abbreviated month"
                          Expect.equal
                              (call "STR_TO_DATE" [ VString "March 5, 2024"; VString "%M %e, %Y" ])
                              (VDate(DateOnly(2024, 3, 5)))
                              "full month and unpadded day"

                      testCase "DATE_ADD applies every interval unit and the three-argument form"
                      <| fun _ ->
                          let d = VDate(DateOnly(2024, 1, 1))
                          Expect.equal (call "DATE_ADD" [ d; VInt 3L; VString "DAY" ]) (VDate(DateOnly(2024, 1, 4))) "three-arg day"
                          Expect.equal (call "DATE_ADD" [ d; call "INTERVAL" [ VInt 1L; VString "WEEK" ] ]) (VDate(DateOnly(2024, 1, 8))) "week"
                          Expect.equal (call "DATE_ADD" [ d; call "INTERVAL" [ VInt 1L; VString "QUARTER" ] ]) (VDate(DateOnly(2024, 4, 1))) "quarter"
                          Expect.equal (call "DATE_ADD" [ d; call "INTERVAL" [ VInt 1L; VString "YEAR" ] ]) (VDate(DateOnly(2025, 1, 1))) "year"
                          // non-date-only units promote a VDate to VDateTime
                          Expect.equal
                              (call "DATE_ADD" [ d; call "INTERVAL" [ VInt 2L; VString "HOUR" ] ])
                              (VDateTime(DateTime(2024, 1, 1, 2, 0, 0)))
                              "hour promotes to datetime"
                          Expect.equal
                              (call "DATE_ADD" [ d; call "INTERVAL" [ VInt 30L; VString "SECOND" ] ])
                              (VDateTime(DateTime(2024, 1, 1, 0, 0, 30)))
                              "second promotes to datetime"

                      testCase "DATE_FORMAT renders every MySQL format specifier"
                      <| fun _ ->
                          let dt = VDateTime(DateTime(2024, 3, 5, 13, 45, 9).AddTicks(1_234_560L))

                          Expect.equal
                              (call
                                  "DATE_FORMAT"
                                  [ dt
                                    VString "%a|%b|%c|%D|%d|%e|%f|%H|%h|%I|%i|%j|%k|%l|%M|%m|%p|%r|%S|%s|%T|%U|%u|%V|%v|%W|%w|%X|%x|%Y|%y|%%" ])
                              (VString "Tue|Mar|3|5th|05|5|123456|13|01|01|45|065|13|1|March|03|PM|01:45:09 PM|09|09|13:45:09|09|10|09|10|Tuesday|2|2024|2024|2024|24|%")
                              "specifier table"

                      testCase "DATE_FORMAT applies MySQL week modes at year boundaries"
                      <| fun _ ->
                          let format date = call "DATE_FORMAT" [ VDate(DateOnly.Parse date); VString "%U|%u|%V|%v|%X|%x" ]

                          Expect.equal (format "1999-01-01") (VString "00|00|52|53|1998|1998") "first day of 1999"
                          Expect.equal (format "2000-01-01") (VString "00|00|52|52|1999|1999") "first day of 2000"
                          Expect.equal (format "2000-01-02") (VString "01|00|01|52|2000|1999") "first Sunday of 2000"
                          Expect.equal (format "2000-01-03") (VString "01|01|01|01|2000|2000") "first Monday of 2000"

                      testCase "DATE_FORMAT handles literal percent forms and empty formats"
                      <| fun _ ->
                          let date = VDate(DateOnly(2024, 1, 1))
                          Expect.equal (call "DATE_FORMAT" [ VNull; VString "%Y" ]) VNull "NULL date"
                          Expect.equal (call "DATE_FORMAT" [ date; VNull ]) VNull "NULL format"
                          Expect.equal (call "DATE_FORMAT" [ date; VString "" ]) VNull "empty format"
                          Expect.equal (call "DATE_FORMAT" [ date; VString "abc%" ]) (VString "abc%") "trailing percent"
                          Expect.equal (call "DATE_FORMAT" [ date; VString "%q" ]) (VString "q") "unknown specifier"
                          Expect.equal (call "DATE_FORMAT" [ date; VString "%%%Y" ]) (VString "%2024") "escaped percent"

                      testCase "DATE_FORMAT preserves incomplete date components"
                      <| fun _ ->
                          let partial = tryZeroDate 2006 6 0 |> Option.get |> VZeroDate
                          let zeroMonth = tryZeroDate 2006 0 1 |> Option.get |> VZeroDate
                          let allZero = tryZeroDate 0 0 0 |> Option.get |> VZeroDate

                          Expect.equal
                              (call "DATE_FORMAT" [ partial; VString "%Y|%M|%b|%m|%c|%D|%d|%e|%j|%W|%a|%w|%U|%u|%V|%v|%X|%x" ])
                              (VString "2006|June|Jun|06|6|0th|00|0|151|Wednesday|Wed|3|22|22|22|22|2006|2006")
                              "zero day"

                          Expect.equal (call "DATE_FORMAT" [ allZero; VString "%Y-%m-%d %T.%f" ]) (VString "0000-00-00 00:00:00.000000") "all-zero numeric fields"
                          Expect.equal (call "DATE_FORMAT" [ allZero; VString "%W" ]) VNull "all-zero weekday name"

                          Expect.equal
                              (call "DATE_FORMAT" [ zeroMonth; VString "%j|%W|%a|%w|%U|%u|%V|%v|%X|%x" ])
                              (VString "-30|Thursday|Thu|4|613566753|613566753|613566753|01|2006|2007")
                              "zero month calendar fields"

                          Expect.equal (call "DATE_FORMAT" [ zeroMonth; VString "%M" ]) VNull "zero month name"

                          Expect.equal
                              (call "DATE_FORMAT" [ allZero; VString "%c|%D|%d|%e|%j|%U|%u|%V|%v|%X|%x|%Y|%y" ])
                              (VString "0|0th|00|0|000|613566757|613566757|613566757|01|0000|0001|0000|00")
                              "all-zero calendar fields"

                      testCase "DATE_FORMAT accepts TIME values and preserves microseconds"
                      <| fun _ ->
                          let time = tryParseTimeValue "12:34:56.123456" |> Option.get |> VTime
                          let longTime = tryParseTimeValue "100:02:03.123456" |> Option.get |> VTime
                          let negativeTime = tryParseTimeValue "-12:34:56.123456" |> Option.get |> VTime

                          Expect.equal
                              (call "DATE_FORMAT" [ time; VString "%H|%h|%I|%i|%s|%S|%f|%k|%l|%p|%r|%T" ])
                              (VString "12|12|12|34|56|56|123456|12|12|PM|12:34:56 PM|12:34:56")
                              "time fields"

                          Expect.equal
                              (call "DATE_FORMAT" [ longTime; VString "%H|%k|%T|%f" ])
                              (VString "04|4|04:02:03|123456")
                              "times above 24 hours advance the implicit current date"

                          Expect.equal
                              (call "DATE_FORMAT" [ negativeTime; VString "%H|%k|%T|%f" ])
                              (VString "11|11|11:25:03|876544")
                              "negative times move back from the implicit current date"

                      testCase "DATE_FORMAT locale registry has valid calendar shapes"
                      <| fun _ ->
                          let locales = Fsdb.TemporalLocale.names |> List.ofSeq
                          Expect.equal (List.distinct locales) locales "locale names are unique and sorted"

                          for locale in locales do
                              match Fsdb.TemporalLocale.tryFind locale with
                              | Some names ->
                                  Expect.equal names.Months.Length 12 (locale + " months")
                                  Expect.equal names.AbbreviatedMonths.Length 12 (locale + " abbreviated months")
                                  Expect.equal names.Days.Length 7 (locale + " days")
                                  Expect.equal names.AbbreviatedDays.Length 7 (locale + " abbreviated days")
                              | None -> failtestf "missing locale %s" locale

                          Expect.equal
                              (call "DATE_FORMAT" [ VDate(DateOnly(2000, 1, 1)); VString "%x-%v" ])
                              (VString "1999-52")
                              "ISO week year crosses calendar boundaries"

                          // each ordinal suffix shape: st/nd/rd/th
                          Expect.equal (call "DATE_FORMAT" [ VDate(DateOnly(2024, 1, 1)); VString "%D" ]) (VString "1st") "1st"
                          Expect.equal (call "DATE_FORMAT" [ VDate(DateOnly(2024, 1, 2)); VString "%D" ]) (VString "2nd") "2nd"
                          Expect.equal (call "DATE_FORMAT" [ VDate(DateOnly(2024, 1, 3)); VString "%D" ]) (VString "3rd") "3rd"
                          Expect.equal (call "DATE_FORMAT" [ VDate(DateOnly(2024, 1, 21)); VString "%D" ]) (VString "21st") "21st"
                          Expect.equal (call "DATE_FORMAT" [ VDate(DateOnly(2024, 1, 22)); VString "%D" ]) (VString "22nd") "22nd"
                          Expect.equal (call "DATE_FORMAT" [ VDate(DateOnly(2024, 1, 23)); VString "%D" ]) (VString "23rd") "23rd"
                          Expect.equal (call "DATE_FORMAT" [ VDate(DateOnly(2024, 1, 31)); VString "%D" ]) (VString "31st") "31st"
                          Expect.equal (call "DATE_FORMAT" [ VDate(DateOnly(2024, 1, 4)); VString "%D" ]) (VString "4th") "4th"

                          // 12-hour wrap: midnight is 12 AM, noon is 12 PM
                          Expect.equal (call "DATE_FORMAT" [ VDateTime(DateTime(2024, 1, 1, 0, 0, 0)); VString "%h %p" ]) (VString "12 AM") "midnight"
                          Expect.equal (call "DATE_FORMAT" [ VDateTime(DateTime(2024, 1, 1, 12, 0, 0)); VString "%h %p" ]) (VString "12 PM") "noon"

                      testCase "TIME extracts the clock part; WEEK counts Sunday-first weeks"
                      <| fun _ ->
                          Expect.equal (call "TIME" [ VString "2024-03-05 13:45:09" ]) (VTime(tryParseTimeValue "13:45:09" |> Option.get)) "time"
                          Expect.equal (call "WEEK" [ VDate(DateOnly(2024, 1, 7)) ]) (VInt 1L) "first sunday of 2024 starts week 1"
                          Expect.equal (call "WEEK" [ VDate(DateOnly(2024, 1, 1)) ]) (VInt 0L) "days before the first sunday are week 0"

                      testCase "FROM_UNIXTIME formats with a specifier"
                      <| fun _ ->
                          Expect.equal (call "FROM_UNIXTIME" [ VInt 0L; VString "%Y-%m-%d" ]) (VString "1970-01-01") "epoch formatted"
                          Expect.equal (call "FROM_UNIXTIME" [ VInt 0L; VString "%f|%q|%%" ]) (VString "000000|q|%") "shared format rules" ]

                testList
                    "Strings"
                    [ testCase "SUBSTRING is 1-indexed and supports negative positions"
                      <| fun _ ->
                          Expect.equal (call "SUBSTRING" [ VString "Hello world"; VInt 7L ]) (VString "world") "positive pos"
                          Expect.equal (call "SUBSTRING" [ VString "Hello world"; VInt 1L; VInt 5L ]) (VString "Hello") "with length"
                          Expect.equal (call "SUBSTRING" [ VString "Hello"; VInt(-3L) ]) (VString "llo") "negative pos"
                          Expect.equal (call "SUBSTRING" [ VString "hello"; VInt(-10L) ]) (VString "") "negative pos past the start is empty, not the whole string"

                      testCase "LOCATE/INSTR/POSITION find a 1-indexed offset, or 0"
                      <| fun _ ->
                          Expect.equal (call "LOCATE" [ VString "lo"; VString "Hello" ]) (VInt 4L) "locate"
                          Expect.equal (call "INSTR" [ VString "Hello"; VString "lo" ]) (VInt 4L) "instr"
                          Expect.equal (call "POSITION" [ VString "z"; VString "Hello" ]) (VInt 0L) "not found"
                          // The three-argument LOCATE(sub, str, pos) starts
                          // searching at an explicit 1-indexed offset, a
                          // separate match branch from the two-argument form:
                          // starting at position 4 skips the first 'l' at
                          // position 3 and lands on the second one at 4.
                          Expect.equal (call "LOCATE" [ VString "l"; VString "Hello"; VInt 4L ]) (VInt 4L) "three-arg locate from offset"
                          Expect.equal (call "LOCATE" [ VString "l"; VString "Hello"; VInt 5L ]) (VInt 0L) "three-arg locate not found past offset"
                          Expect.equal (call "LOCATE" [ VString "l"; VString "Hello"; VInt 0L ]) (VInt 0L) "start position below 1 yields 0, not a search from the beginning"

                      testCase "REPLACE substitutes every occurrence"
                      <| fun _ -> Expect.equal (call "REPLACE" [ VString "a-b-c"; VString "-"; VString "+" ]) (VString "a+b+c") "replace"

                      testCase "INSERT scans Unicode scalars without materializing the source"
                      <| fun _ ->
                          Expect.equal (call "INSERT" [ VString "a😀c"; VInt 2L; VInt 1L; VString "b" ]) (VString "abc") "supplementary scalar"

                          let source = String.replicate 1_000_000 "a"
                          Expect.equal (call "INSERT" [ VString source; VInt 0L; VInt 1L; VString "b" ]) (VString source) "an invalid position returns the source"

                      testCase "TRIM/LTRIM/RTRIM strip ASCII spaces"
                      <| fun _ ->
                          Expect.equal (call "TRIM" [ VString "  hi  " ]) (VString "hi") "trim"
                          Expect.equal (call "LTRIM" [ VString "  hi  " ]) (VString "hi  ") "ltrim"
                          Expect.equal (call "RTRIM" [ VString "  hi  " ]) (VString "  hi") "rtrim"
                          Expect.equal (call "TRIM" [ VString "\u00a0hi\u00a0" ]) (VString "\u00a0hi\u00a0") "non-breaking spaces remain"

                      testCase "LPAD/RPAD pad to length with a repeating pad string"
                      <| fun _ ->
                          Expect.equal (call "LPAD" [ VString "5"; VInt 3L; VString "0" ]) (VString "005") "lpad"
                          Expect.equal (call "RPAD" [ VString "5"; VInt 3L; VString "0" ]) (VString "500") "rpad"
                          Expect.equal (call "LPAD" [ VString "12345"; VInt 3L; VString "0" ]) (VString "123") "lpad truncates"
                          Expect.equal (call "LPAD" [ VString "5"; VInt(-1L); VString "0" ]) VNull "lpad negative length is null, not empty"
                          Expect.equal (call "LPAD" [ VString "5"; VInt 0L; VString "0" ]) (VString "") "lpad zero length is still empty"
                          Expect.equal (call "LPAD" [ VString "5"; VInt 100_000_000L; VString "0" ]) VNull "lpad past max_allowed_packet is null"
                          Expect.equal (call "RPAD" [ VString "5"; VInt 100_000_000L; VString "0" ]) VNull "rpad past max_allowed_packet is null"

                      testCase "LEFT/RIGHT take from either end"
                      <| fun _ ->
                          Expect.equal (call "LEFT" [ VString "Hello"; VInt 3L ]) (VString "Hel") "left"
                          Expect.equal (call "RIGHT" [ VString "Hello"; VInt 3L ]) (VString "llo") "right"

                      testCase "REVERSE/REPEAT/SPACE build strings"
                      <| fun _ ->
                          Expect.equal (call "REVERSE" [ VString "abc" ]) (VString "cba") "reverse"
                          Expect.equal (call "REPEAT" [ VString "ab"; VInt 3L ]) (VString "ababab") "repeat"
                          Expect.equal (call "SPACE" [ VInt 3L ]) (VString "   ") "space"
                          Expect.equal (call "REPEAT" [ VString "ab"; VInt 100_000_000L ]) VNull "repeat past max_allowed_packet is null, not an OOM"
                          Expect.equal (call "REPEAT" [ VBytes [||]; VInt 100_000_000L ]) (VBytes [||]) "an empty binary value needs no per-repeat storage"
                          Expect.equal (call "REPEAT" [ VBytes [| 1uy; 2uy |]; VInt 3L ]) (VBytes [| 1uy; 2uy; 1uy; 2uy; 1uy; 2uy |]) "binary repeat"
                          Expect.equal (call "SPACE" [ VInt 100_000_000L ]) VNull "space past max_allowed_packet is null"

                      testCase "ASCII returns the first UTF-8 byte's code, 0 for empty"
                      <| fun _ ->
                          Expect.equal (call "ASCII" [ VString "A" ]) (VInt 65L) "ascii"
                          Expect.equal (call "ASCII" [ VString "" ]) (VInt 0L) "empty"
                          Expect.equal (call "ASCII" [ VString "é" ]) (VInt 195L) "e-acute's lead UTF-8 byte, not its UTF-16 codepoint"

                      testCase "HEX/UNHEX round-trip a string"
                      <| fun _ ->
                          Expect.equal (call "HEX" [ VString "AB" ]) (VString "4142") "hex"
                          Expect.equal (call "HEX" [ VString "é" ]) (VString "C3A9") "hex over utf-8 bytes, not utf-16 code units"
                          // UNHEX produces raw bytes (VBytes), not text — MySQL
                          // treats its result as a binary string.
                          Expect.equal (call "UNHEX" [ VString "4142" ]) (VBytes [| 0x41uy; 0x42uy |]) "unhex"
                          Expect.equal (call "UNHEX" [ VString "123" ]) (VBytes [| 0x01uy; 0x23uy |]) "odd-length unhex"

                      testCase "LENGTH counts UTF-8 bytes; CHAR_LENGTH counts code points"
                      <| fun _ ->
                          Expect.equal (call "LENGTH" [ VString "é" ]) (VInt 2L) "e-acute is 2 UTF-8 bytes"
                          Expect.equal (call "OCTET_LENGTH" [ VString "é" ]) (VInt 2L) "octet length is the byte-length synonym"
                          Expect.equal (call "CHAR_LENGTH" [ VString "é" ]) (VInt 1L) "e-acute is 1 code point"
                          Expect.equal (call "CHAR_LENGTH" [ VString "\U0001F600" ]) (VInt 1L) "an astral emoji is 1 code point despite being a UTF-16 surrogate pair"
                          Expect.equal (call "CHAR_LENGTH" [ VBit(64, 0x8000000000000000UL) ]) (VInt 8L) "BIT values retain their raw byte width"

                      testCase "MD5/SHA1 produce lowercase hex digests of the known length"
                      <| fun _ ->
                          match call "MD5" [ VString "hello" ] with
                          | VString s -> Expect.equal s.Length 32 "md5 length"
                          | v -> failwithf "expected VString, got %A" v

                          match call "SHA1" [ VString "hello" ] with
                          | VString s -> Expect.equal s.Length 40 "sha1 length"
                          | v -> failwithf "expected VString, got %A" v

                      testCase "SHA2 picks a hash by requested length and nulls unsupported/NULL input"
                      <| fun _ ->
                          Expect.equal (call "SHA2" [ VString "hello"; VInt 224L ]) (VString "ea09ae9cc6768c50fcee903ed054556e5bfc8347907f12598aa24193") "sha2-224"
                          // 56 bytes: exercises the padding path that spills into a second block.
                          Expect.equal (call "SHA2" [ VString (String.replicate 56 "a"); VInt 224L ]) (VString "d40854fc9caf172067136f2e29e1380b14626bf6f0dd06779f820dcd") "sha2-224 two-block padding"
                          Expect.equal (call "SHA2" [ VString "hello"; VInt 256L ]) (VString "2cf24dba5fb0a30e26e83b2ac5b9e29e1b161e5c1fa7425e73043362938b9824") "sha2-256"
                          Expect.equal (call "SHA2" [ VString "hello"; VInt 384L ]) (VString "59e1748777448c69de6b800d7a33bbfb9ff1b463e44354c3553bcdb9c666fa90125a3c79f90397bdf5f6a13de828684f") "sha2-384"
                          Expect.equal (call "SHA2" [ VString "hello"; VInt 512L ]) (VString "9b71d224bd62f3785d96d46ad3ea3d73319bfbc2890caadae2dff72519673ca72323c3d99ba5c11d7c7acc6e14b8c5da0c4663475c2e5c3adef46f73bcdec043") "sha2-512"
                          Expect.equal (call "SHA2" [ VString "hello"; VInt 7L ]) VNull "unsupported length"
                          Expect.equal (call "SHA2" [ VNull; VInt 256L ]) VNull "null input"
                          Expect.equal (call "SHA2" [ VString ""; VInt 224L ]) (VString "d14a028c2a3a2bc9476102bb288234c415a2b01f828ea62ac5b3e42f") "sha2-224 of the empty string"
                          // 120 bytes: exercises the three-block padding path.
                          Expect.equal
                              (call "SHA2" [ VString(String.replicate 120 "a"); VInt 224L ])
                              (VString "66924e30a9929327e7a6cf03747397226ed2efc180ebe3dea7132a79")
                              "sha2-224 three-block padding"

                      testCase "FORMAT adds thousands separators and fixes decimal places"
                      <| fun _ -> Expect.equal (call "FORMAT" [ VDouble 1234.5; VInt 2L ]) (VString "1,234.50") "format"

                      testCase "SUBSTRING_INDEX slices before/after the Nth delimiter"
                      <| fun _ ->
                          Expect.equal (call "SUBSTRING_INDEX" [ VString "a.b.c"; VString "."; VInt 2L ]) (VString "a.b") "positive count"
                          Expect.equal (call "SUBSTRING_INDEX" [ VString "a.b.c"; VString "."; VInt(-2L) ]) (VString "b.c") "negative count"

                      testCase "CONCAT_WS skips NULL arguments but a NULL separator nulls the result"
                      <| fun _ ->
                          Expect.equal (call "CONCAT_WS" [ VString ","; VString "a"; VNull; VString "b" ]) (VString "a,b") "skips null"
                          Expect.equal (call "CONCAT_WS" [ VNull; VString "a"; VString "b" ]) VNull "null separator"

                      testCase "CONCAT joins non-NULL arguments and returns NULL if any argument is NULL"
                      <| fun _ ->
                          Expect.equal (call "CONCAT" [ VString "a"; VString "b" ]) (VString "ab") "joins two strings"
                          Expect.equal (call "CONCAT" [ VString "a"; VNull; VString "b" ]) VNull "any NULL nulls the whole result"
                          Expect.equal (call "CONCAT" [ VNull ]) VNull "single NULL argument"

                      testCase "ELT/FIELD/FIND_IN_SET are all 1-indexed, 0/NULL when not found"
                      <| fun _ ->
                          Expect.equal (call "ELT" [ VInt 2L; VString "a"; VString "b"; VString "c" ]) (VString "b") "elt"
                          Expect.equal (call "FIELD" [ VString "b"; VString "a"; VString "b"; VString "c" ]) (VInt 2L) "field"
                          Expect.equal (call "FIELD" [ VNull; VString "a"; VString "b" ]) (VInt 0L) "field(NULL, ...) is 0, not NULL"
                          Expect.equal (call "FIND_IN_SET" [ VString "b"; VString "a,b,c" ]) (VInt 2L) "find_in_set"

                      testCase "QUOTE wraps and escapes for a SQL literal"
                      <| fun _ ->
                          Expect.equal (call "QUOTE" [ VString "it's" ]) (VString "'it\\'s'") "quote"
                          Expect.equal (call "QUOTE" [ VNull ]) (VString "NULL") "null renders as unquoted NULL"
                          Expect.equal (call "QUOTE" [ VString "a\000b" ]) (VString "'a\\0b'") "escapes NUL"
                          Expect.equal (call "QUOTE" [ VString "a\nb" ]) (VString "'a\\nb'") "escapes newline"
                          Expect.equal (call "QUOTE" [ VString "a\rb" ]) (VString "'a\\rb'") "escapes carriage return"
                          Expect.equal (call "QUOTE" [ VString "a\\b" ]) (VString "'a\\\\b'") "escapes a bare backslash"
                          Expect.equal (call "QUOTE" [ VString "a\026b" ]) (VString "'a\\Zb'") "escapes Ctrl-Z"

                      testCase "STRCMP returns -1/0/1"
                      <| fun _ ->
                          Expect.equal (call "STRCMP" [ VString "a"; VString "b" ]) (VInt(-1L)) "a < b"
                          Expect.equal (call "STRCMP" [ VString "a"; VString "a" ]) (VInt 0L) "a = a" ]

                testList
                    "Math and misc"
                    [ testCase "CEIL/FLOOR round toward +/- infinity"
                      <| fun _ ->
                          Expect.equal (call "CEIL" [ VDouble 1.1 ]) (VDouble 2.0) "ceil"
                          Expect.equal (call "FLOOR" [ VDouble 1.9 ]) (VDouble 1.0) "floor"
                          Expect.equal (call "FLOOR" [ VDouble 1e20 ]) (VDouble 1e20) "large doubles avoid integer narrowing"
                          Expect.equal (call "CEIL" [ VDouble -1e20 ]) (VDouble -1e20) "negative doubles avoid integer narrowing"
                          Expect.equal (call "CEIL" [ VInt 3L ]) (VInt 3L) "int ceil passthrough"
                          Expect.equal (call "FLOOR" [ VInt 3L ]) (VInt 3L) "int floor passthrough"
                          Expect.equal (call "CEIL" [ VString "1.1" ]) (VDouble 2.0) "string ceil coerced"
                          Expect.equal (call "FLOOR" [ VString "1.9" ]) (VDouble 1.0) "string floor coerced"
                          Expect.equal (call "CEIL" [ VNull ]) VNull "null ceil"
                          Expect.equal (call "FLOOR" [ VNull ]) VNull "null floor"

                      testCase "POW/SQRT compute doubles, SQRT of a negative is NULL"
                      <| fun _ ->
                          Expect.equal (call "POW" [ VInt 2L; VInt 10L ]) (VDouble 1024.0) "pow"
                          Expect.equal (call "SQRT" [ VInt 9L ]) (VDouble 3.0) "sqrt"
                          Expect.equal (call "SQRT" [ VInt(-1L) ]) VNull "sqrt of negative"

                      testCase "SIGN returns -1/0/1"
                      <| fun _ ->
                          Expect.equal (call "SIGN" [ VInt(-5L) ]) (VInt(-1L)) "negative"
                          Expect.equal (call "SIGN" [ VInt 0L ]) (VInt 0L) "zero"
                          Expect.equal (call "SIGN" [ VInt 5L ]) (VInt 1L) "positive"

                      testCase "TRUNCATE cuts toward zero without rounding"
                      <| fun _ ->
                          Expect.equal (call "TRUNCATE" [ VDouble 1.999; VInt 2L ]) (VDouble 1.99) "double truncate"
                          // A DECIMAL first operand stays DECIMAL (keeps its
                          // scale) via a separate, dedicated match branch.
                          Expect.equal (call "TRUNCATE" [ VDecimal 1.999M; VInt 2L ]) (VDecimal 1.99M) "decimal truncate"
                          Expect.equal (call "TRUNCATE" [ VNull; VInt 2L ]) VNull "null truncate"

                      testCase "ABS handles every numeric kind and NULL"
                      <| fun _ ->
                          Expect.equal (call "ABS" [ VInt(-5L) ]) (VInt 5L) "int"
                          Expect.equal (call "ABS" [ VDouble(-5.5) ]) (VDouble 5.5) "double"
                          Expect.equal (call "ABS" [ VDecimal(-5.5M) ]) (VDecimal 5.5M) "decimal"
                          Expect.equal (call "ABS" [ VNull ]) VNull "null"

                      testCase "ROUND rounds per kind, honours a digit arg, and nulls NULL"
                      <| fun _ ->
                          Expect.equal (call "ROUND" [ VInt 5L ]) (VInt 5L) "int passthrough"
                          Expect.equal (call "ROUND" [ VInt 5L; VInt 2L ]) (VInt 5L) "int with digits"
                          Expect.equal (call "ROUND" [ VDouble 3.7 ]) (VDouble 4.0) "double nearest"
                          Expect.equal (call "ROUND" [ VDouble 3.14159; VInt 2L ]) (VDouble 3.14) "double with digits"
                          Expect.equal (call "ROUND" [ VDecimal 3.5M ]) (VDecimal 4M) "decimal half away from zero"
                          Expect.equal (call "ROUND" [ VNull ]) VNull "single null"
                          Expect.equal (call "ROUND" [ VNull; VInt 2L ]) VNull "null with digits"
                          Expect.equal (call "ROUND" [ VDouble 1.5; VNull ]) VNull "value with null digits"
                          Expect.equal (call "ROUND" [ VDecimal 123.456M; VInt(-1L) ]) (VDecimal 120M) "decimal negative digits rounds left of the point"
                          Expect.equal (call "ROUND" [ VInt 15L; VInt(-1L) ]) (VInt 20L) "int negative digits rounds left of the point"
                          Expect.equal (call "ROUND" [ VDouble 123.456; VInt(-1L) ]) (VDouble 120.0) "double negative digits doesn't throw"

                      testCase "MOD divides modulo across int/double/decimal and nulls a zero divisor"
                      <| fun _ ->
                          Expect.equal (call "MOD" [ VInt 7L; VInt 3L ]) (VInt 1L) "int mod"
                          Expect.equal (call "MOD" [ VInt 7L; VInt 0L ]) VNull "int mod by zero"
                          Expect.equal (call "MOD" [ VDouble 7.5; VDouble 2.0 ]) (VDouble 1.5) "double mod"
                          Expect.equal (call "MOD" [ VDouble 7.5; VDouble 0.0 ]) VNull "double mod by zero"
                          Expect.equal (call "MOD" [ VDecimal 7.5M; VDecimal 2M ]) (VDecimal 1.5M) "decimal mod"
                          Expect.equal (call "MOD" [ VDecimal 7.5M; VDecimal 0M ]) VNull "decimal mod by zero"
                          Expect.equal (call "MOD" [ VInt 7L; VNull ]) VNull "null divisor"
                          Expect.equal (call "MOD" [ VNull; VInt 3L ]) VNull "null dividend"

                      testCase "GREATEST/LEAST propagate NULL and otherwise compare like ORDER BY"
                      <| fun _ ->
                          Expect.equal (call "GREATEST" [ VInt 1L; VInt 5L; VInt 3L ]) (VInt 5L) "greatest"
                          Expect.equal (call "LEAST" [ VInt 1L; VInt 5L; VInt 3L ]) (VInt 1L) "least"
                          Expect.equal (call "GREATEST" [ VInt 1L; VNull ]) VNull "null propagates greatest"
                          Expect.equal (call "LEAST" [ VInt 1L; VNull ]) VNull "null propagates least"
                          Expect.equal (call "GREATEST" [ VNull ]) VNull "single null greatest"
                          Expect.equal (call "LEAST" [ VNull ]) VNull "single null least"

                      testCase "NULLIF nulls out equal arguments, passes through unequal ones"
                      <| fun _ ->
                          Expect.equal (call "NULLIF" [ VInt 1L; VInt 1L ]) VNull "equal"
                          Expect.equal (call "NULLIF" [ VInt 1L; VInt 2L ]) (VInt 1L) "unequal"
                          Expect.equal (call "NULLIF" [ VInt 1L; VNull ]) (VInt 1L) "vs null is not equal"

                      testCase "ISNULL is 1 for NULL, 0 otherwise"
                      <| fun _ ->
                          Expect.equal (call "ISNULL" [ VNull ]) (VInt 1L) "null"
                          Expect.equal (call "ISNULL" [ VInt 0L ]) (VInt 0L) "zero is not null"

                      testCase "CONV converts a number between bases"
                      <| fun _ -> Expect.equal (call "CONV" [ VString "ff"; VInt 16L; VInt 10L ]) (VString "255") "hex to decimal"

                      testCase "BIN/OCT render base 2/8"
                      <| fun _ ->
                          Expect.equal (call "BIN" [ VInt 5L ]) (VString "101") "bin"
                          Expect.equal (call "OCT" [ VInt 8L ]) (VString "10") "oct"

                      testCase "CRC32 matches the standard zlib checksum"
                      <| fun _ -> Expect.equal (call "CRC32" [ VString "123456789" ]) (VInt 0x0CBF43926L) "crc32 check value"

                      testCase "UUID produces a well-formed v4-shaped string"
                      <| fun _ ->
                          match call "UUID" [] with
                          | VString s -> Expect.isTrue (Guid.TryParse(s) |> fst) "parses as a guid"
                          | v -> failwithf "expected VString, got %A" v

                      testCase "INET_ATON/INET_NTOA round-trip an IPv4 address"
                      <| fun _ ->
                          Expect.equal (call "INET_ATON" [ VString "192.168.1.1" ]) (VInt 3232235777L) "aton"
                          Expect.equal (call "INET_NTOA" [ VInt 3232235777L ]) (VString "192.168.1.1") "ntoa" ]

                testList
                    "ADDDATE/SUBDATE bare-number form"
                    [ testCase "a bare numeric second argument means that many DAYs"
                      <| fun _ ->
                          Expect.equal
                              (call "ADDDATE" [ VDate(DateOnly(2024, 1, 1)); VInt 3L ])
                              (VDate(DateOnly(2024, 1, 4)))
                              "adddate"

                          Expect.equal
                              (call "SUBDATE" [ VDate(DateOnly(2024, 1, 4)); VInt 3L ])
                              (VDate(DateOnly(2024, 1, 1)))
                              "subdate"

                      testCase "ADDDATE/SUBDATE still accept the INTERVAL form"
                      <| fun _ ->
                          Expect.equal
                              (call "ADDDATE" [ VDate(DateOnly(2024, 1, 1)); call "INTERVAL" [ VInt 1L; VString "MONTH" ] ])
                              (VDate(DateOnly(2024, 2, 1)))
                              "adddate interval"

                      testCase "ADDDATE/SUBDATE propagate NULL"
                      <| fun _ ->
                          Expect.equal (call "ADDDATE" [ VNull; VInt 3L ]) VNull "null date"
                          Expect.equal (call "ADDDATE" [ VDate(DateOnly(2024, 1, 1)); VNull ]) VNull "null amount" ]

                testList
                    "REGEXP_LIKE/REPLACE/SUBSTR/INSTR"
                    [ testCase "REGEXP_LIKE matches case-insensitively by default"
                      <| fun _ ->
                          Expect.equal (call "REGEXP_LIKE" [ VString "Hello"; VString "^hello$" ]) (VInt 1L) "ci match"
                          Expect.equal (call "REGEXP_LIKE" [ VString "Hello"; VString "^hello$"; VString "c" ]) (VInt 0L) "c flag forces case-sensitive"
                          Expect.equal (call "REGEXP_LIKE" [ VString "abc"; VString "^z" ]) (VInt 0L) "no match"

                      testCase "REGEXP_LIKE propagates NULL"
                      <| fun _ -> Expect.equal (call "REGEXP_LIKE" [ VNull; VString "a" ]) VNull "null subject"

                      testCase "REGEXP source offsets only record removed CR characters"
                      <| fun _ ->
                          let unchanged = Fsdb.Regexp.prepareInput None "." (String.replicate 1_000_000 "a")
                          Expect.isNone unchanged.RemovedCrOffsets "an unchanged subject needs no offset array"

                          let normalized = Fsdb.Regexp.prepareInput None "." ("a\r\n" + String.replicate 1_000_000 "b")
                          Expect.equal (normalized.RemovedCrOffsets |> Option.map Array.length) (Some 1) "only removed CR offsets are retained"

                      testCase "REGEXP functions report malformed patterns and match types"
                      <| fun _ ->
                          let expects code message arguments =
                              Expect.throwsC
                                  (fun () -> call "REGEXP_LIKE" arguments |> ignore)
                                  (function
                                  | Fsdb.Functions.SqlError(actual, actualMessage) when actual = code && actualMessage = message -> ()
                                  | other -> failtestf "expected %d, got %A" code other)

                          expects 3691 "Mismatched parenthesis in regular expression." [ VString "abc"; VString "(" ]
                          expects 1210 "Incorrect arguments to regexp_like" [ VString "abc"; VString "a"; VString "z" ]
                          expects 3696 "The regular expression contains an unclosed bracket expression." [ VString "abc"; VString "[" ]
                          expects 3688 "Syntax error in regular expression on line 1, character 1." [ VString "abc"; VString "{" ]
                          expects 3693 "The maximum is less than the minumum in a {min,max} interval." [ VString "abc"; VString "a{2,1}" ]
                          expects 3697 "The regular expression contains an [x-y] character range where x comes after y." [ VString "abc"; VString "[z-a]" ]
                          expects 3685 "Illegal argument to a regular expression." [ VString "abc"; VString "[[:bogus:]]" ]
                          expects 3685 "Illegal argument to a regular expression." [ VString "abc"; VString "[[:alpha:]][[:bogus:]]" ]
                          expects 3685 "Illegal argument to a regular expression." [ VString "abc"; VString "[a[:bogus:]]" ]
                          expects 3685 "Illegal argument to a regular expression." [ VString "abc"; VString "[x[:^alpha:][:bogus:]]" ]
                          expects 3691 "Mismatched parenthesis in regular expression." [ VString "abc"; VString ")" ]
                          for pattern in [ "*a"; "+a"; "?a" ] do
                              expects 3688 "Syntax error in regular expression on line 1, character 1."
                                  [ VString "abc"; VString pattern ]
                          expects 3688 "Syntax error in regular expression on line 1, character 3."
                              [ VString "abc"; VString "a|*b" ]
                          expects 3688 "Syntax error in regular expression on line 1, character 3."
                              [ VString "abc"; VString "😀|*b" ]
                          expects 3692 "Incorrect description of a {min,max} interval."
                              [ VString "abc"; VString "a{,2}" ]
                          expects 4007 "Decimal number in regular expression is too large."
                              [ VString "abc"; VString "a{99999999999}" ]
                          expects 3688 "Syntax error in regular expression on line 1, character 4."
                              [ VString "abc"; VString "(?<99999999999>a)" ]
                          expects 3694 "Invalid back-reference in regular expression."
                              [ VString "abc"; VString "\\99999999999" ]
                          expects 3887 "A capture group has an invalid name."
                              [ VString "abc"; VString "\\k" ]
                          expects 3689 "Unrecognized escape sequence in regular expression."
                              [ VString "abc"; VString "\\x" ]
                          for pattern in [ "\\p{}"; "\\p{NoSuch}" ] do
                              expects 3685 "Illegal argument to a regular expression."
                                  [ VString "abc"; VString pattern ]

                      testCase "REGEXP functions propagate every supplied optional NULL"
                      <| fun _ ->
                          Expect.equal (call "REGEXP_LIKE" [ VString "x"; VString "x"; VNull ]) VNull "match type"
                          Expect.equal (call "REGEXP_INSTR" [ VString "x"; VString "x"; VNull ]) VNull "position"
                          Expect.equal (call "REGEXP_SUBSTR" [ VString "x"; VString "x"; VInt 1L; VNull ]) VNull "occurrence"
                          Expect.equal (call "REGEXP_REPLACE" [ VString "x"; VString "x"; VString "y"; VNull ]) VNull "position"
                          Expect.equal (call "REGEXP_INSTR" [ VString "x"; VString "x"; VInt 1L; VNull ]) VNull "occurrence"
                          Expect.equal (call "REGEXP_INSTR" [ VString "x"; VString "x"; VInt 1L; VInt 1L; VNull ]) VNull "return option"
                          Expect.equal (call "REGEXP_INSTR" [ VString "x"; VString "x"; VInt 1L; VInt 1L; VInt 0L; VNull ]) VNull "match type"
                          Expect.equal (call "REGEXP_SUBSTR" [ VString "x"; VString "x"; VNull ]) VNull "position"
                          Expect.equal (call "REGEXP_SUBSTR" [ VString "x"; VString "x"; VInt 1L; VInt 1L; VNull ]) VNull "match type"
                          Expect.equal (call "REGEXP_REPLACE" [ VString "x"; VString "x"; VString "y"; VInt 1L; VNull ]) VNull "occurrence"
                          Expect.equal (call "REGEXP_REPLACE" [ VString "x"; VString "x"; VString "y"; VInt 1L; VInt 0L; VNull ]) VNull "match type"

                      testCase "REGEXP functions reject invalid arities before NULL propagation"
                      <| fun _ ->
                          let expects name arguments =
                              Expect.throwsC
                                  (fun () -> call name arguments |> ignore)
                                  (function
                                  | Fsdb.Functions.SqlError(1582, _) -> ()
                                  | other -> failtestf "expected 1582, got %A" other)

                          expects "REGEXP_LIKE" [ VNull ]
                          expects "REGEXP_LIKE" [ VNull; VNull; VNull; VNull ]
                          expects "REGEXP_INSTR" [ VNull ]
                          expects "REGEXP_INSTR" [ VNull; VNull; VNull; VNull; VNull; VNull; VNull ]
                          expects "REGEXP_SUBSTR" [ VNull ]
                          expects "REGEXP_SUBSTR" [ VNull; VNull; VNull; VNull; VNull; VNull ]
                          expects "REGEXP_REPLACE" [ VNull; VNull ]
                          expects "REGEXP_REPLACE" [ VNull; VNull; VNull; VNull; VNull; VNull; VNull ]

                      testCase "REGEXP functions support ICU character classes and line modes"
                      <| fun _ ->
                          Expect.equal (call "REGEXP_LIKE" [ VString "A"; VString "[[:alpha:]]" ]) (VInt 1L) "alpha"
                          Expect.equal (call "REGEXP_LIKE" [ VString "[[:alpha:]]"; VString "\\[\\[:alpha:]]" ]) (VInt 1L) "escaped POSIX class"
                          Expect.equal (call "REGEXP_LIKE" [ VString "7"; VString "[[:digit:]]" ]) (VInt 1L) "digit"
                          Expect.equal (call "REGEXP_LIKE" [ VString "_"; VString "[[:word:]]" ]) (VInt 1L) "word"
                          Expect.equal (call "REGEXP_LIKE" [ VString "["; VString "\\[" ]) (VInt 1L) "escaped bracket"
                          Expect.equal (call "REGEXP_LIKE" [ VString "Σ"; VString "[ς]"; VString "i" ]) (VInt 1L) "sigma class"
                          Expect.equal (call "REGEXP_LIKE" [ VString "a\rb"; VString "^b$"; VString "m" ]) (VInt 1L) "CR is a line ending without u"
                          Expect.equal (call "REGEXP_LIKE" [ VString "a\rb"; VString "^b$"; VString "mu" ]) (VInt 0L) "u keeps CR out of multiline anchors"
                          Expect.equal (call "REGEXP_LIKE" [ VString "a\rb"; VString "a.b" ]) (VInt 0L) "CR stops dot"
                          Expect.equal (call "REGEXP_LIKE" [ VString "a\r\nb"; VString "a.b"; VString "n" ]) (VInt 1L) "dotall spans CRLF"
                          Expect.equal (call "REGEXP_INSTR" [ VString "a\rb"; VString "a.b" ]) (VInt 0L) "CR stops INSTR dot"
                          Expect.equal (call "REGEXP_SUBSTR" [ VString "a\rb"; VString "a.b" ]) VNull "CR stops SUBSTR dot"
                          Expect.equal (call "REGEXP_REPLACE" [ VString "a\rb"; VString "a.b"; VString "x" ]) (VString "a\rb") "CR stops REPLACE dot"
                          Expect.equal (call "REGEXP_REPLACE" [ VString "a\r\nb"; VString "a.b"; VString "x"; VInt 1L; VInt 0L; VString "n" ]) (VString "x") "dotall replaces CRLF"
                          Expect.equal (call "REGEXP_REPLACE" [ VString "a\r\nb"; VString "."; VString "X"; VInt 3L; VInt 0L; VString "n" ]) (VString "a\rXX") "position inside CRLF"
                          Expect.equal (call "REGEXP_INSTR" [ VString "a\r\nb"; VString "."; VInt 3L; VInt 1L; VInt 0L; VString "n" ]) (VInt 3L) "INSTR position inside CRLF"
                          Expect.equal (call "REGEXP_SUBSTR" [ VString "a\r\nb"; VString "."; VInt 3L; VInt 1L; VString "n" ]) (VString "\n") "SUBSTR position inside CRLF"
                          Expect.equal (call "REGEXP_REPLACE" [ VString "a\r\nb"; VString "(?=.)"; VString "X"; VInt 1L; VInt 0L; VString "n" ]) (VString "XaX\rX\nXb") "zero-width CRLF boundaries"
                          Expect.equal (call "REGEXP_REPLACE" [ VString "a\r\nb"; VString "(?=.)"; VString "X"; VInt 2L; VInt 0L; VString "n" ]) (VString "aX\rX\nXb") "zero-width CRLF boundaries after CR"
                          Expect.equal (call "REGEXP_REPLACE" [ VString "a\r\nb"; VString "(?=.)"; VString "X"; VInt 3L; VInt 0L; VString "n" ]) (VString "a\rX\nXb") "zero-width CRLF boundaries after LF"
                          Expect.equal (call "REGEXP_REPLACE" [ VString "a\r\nb"; VString "(?=(.))"; VString "$1"; VInt 1L; VInt 0L; VString "n" ]) (VString "aa\r\n\r\n\nbb") "zero-width CRLF captures"
                          Expect.equal (call "REGEXP_INSTR" [ VString "a😀b"; VString "b" ]) (VInt 3L) "INSTR returns a scalar position"
                          Expect.equal (call "REGEXP_SUBSTR" [ VString "a😀b"; VString "."; VInt 3L ]) (VString "b") "SUBSTR accepts a scalar position"
                          Expect.equal (call "REGEXP_REPLACE" [ VString "a😀b"; VString "."; VString "X"; VInt 4L ]) (VString "a😀b") "REPLACE accepts one position past the final scalar"

                          Expect.equal (call "REGEXP_SUBSTR" [ VString "a😀b"; VString "."; VInt 2L ]) (VString "😀") "dot consumes one supplementary scalar"
                          Expect.equal (call "REGEXP_INSTR" [ VString "a😀b"; VString "."; VInt 2L; VInt 1L; VInt 1L ]) (VInt 3L) "dot end is one scalar position"
                          Expect.equal (call "REGEXP_REPLACE" [ VString "a😀b"; VString "."; VString "X" ]) (VString "XXX") "dot replaces each scalar once"
                          Expect.equal (call "REGEXP_LIKE" [ VString "😀"; VString "^.$"; VString "c" ]) (VInt 1L) "one emoji is one dot"
                          Expect.equal (call "REGEXP_LIKE" [ VString "😀😀"; VString "^.{2}$"; VString "c" ]) (VInt 1L) "dot quantifier counts scalars"
                          Expect.equal (call "REGEXP_LIKE" [ VString "\n"; VString "^.$"; VString "c" ]) (VInt 0L) "dot still excludes newline"
                          Expect.equal (call "REGEXP_LIKE" [ VString "\n"; VString "^.$"; VString "n" ]) (VInt 1L) "dotall still includes newline"

                          Expect.throwsC
                              (fun () -> call "REGEXP_INSTR" [ VString "a😀b"; VString "b"; VInt 4L ] |> ignore)
                              (function
                              | Fsdb.Functions.SqlError(3686, "Index out of bounds in regular expression search.") -> ()
                              | other -> failtestf "expected 3686, got %A" other)

                      testCase "REGEXP POSIX lower upper xdigit and blank classes match MySQL"
                      <| fun _ ->
                          let check pattern value mode expected =
                              Expect.equal
                                  (call "REGEXP_LIKE" [ VString value; VString pattern; VString mode ])
                                  (VInt expected)
                                  (sprintf "%s matches %A with %s" pattern value mode)
                          for pattern, lower, upper in [ "[[:lower:]]", 1L, 0L; "[[:upper:]]", 0L, 1L ] do
                              for small, capital in [ "a", "A"; "α", "Α" ] do
                                  check pattern small "c" lower
                                  check pattern capital "c" upper
                                  check pattern small "i" 1L
                                  check pattern capital "i" 1L
                          for value, expected in [ "A", 1L; "f", 1L; "9", 1L; "５", 1L; "Ｇ", 0L; "g", 0L ] do
                              check "[[:xdigit:]]" value "c" expected
                          for value, expected in [ " ", 1L; "\t", 1L; "\u00a0", 1L; "\n", 0L ] do
                              check "[[:blank:]]" value "c" expected

                      testCase "REGEXP POSIX Unicode and character-boundary classes match MySQL"
                      <| fun _ ->
                          for pattern, value, expected in
                              [ "[[:alpha:]]", "Ⅳ", 1L
                                "[[:alnum:]]", "Ⅳ", 1L
                                "[[:word:]]", "\u0301", 1L
                                "[[:word:]]", "\u200d", 1L
                                "[[:word:]]", "²", 0L
                                "[[:ascii:]]", "A", 1L
                                "[[:ascii:]]", "é", 0L
                                "[[:cntrl:]]", "\t", 1L
                                "[[:cntrl:]]", " ", 0L
                                "[[:punct:]]", "_", 1L
                                "[[:punct:]]", "+", 0L
                                "[[:graph:]]", "\u200d", 1L
                                "[[:graph:]]", " ", 0L
                                "[[:print:]]", "\u00a0", 1L
                                "[[:print:]]", "\n", 0L ] do
                              Expect.equal
                                  (call "REGEXP_LIKE" [ VString value; VString pattern; VString "c" ])
                                  (VInt expected)
                                  (sprintf "%s matches %A" pattern value)
                      testCase "REGEXP Unicode category aliases match MySQL"
                      <| fun _ ->
                          for pattern, value, expected in
                              [ "\\p{Letter}", "α", 1L
                                "\\p{Letter}", "Ⅳ", 0L
                                "\\p{Number}", "Ⅳ", 1L
                                "\\p{Decimal_Number}", "Ⅳ", 0L
                                "\\p{decimal_number}", "5", 1L
                                "\\P{Number}", "A", 1L
                                "[\\p{Letter}0-9]", "α", 1L
                                "\\p{General_Category=Uppercase_Letter}", "A", 1L
                                "\\p{gc=Ll}", "α", 1L
                                "\\p{Letter_Number}", "Ⅳ", 1L
                                "\\p{Mark}", "\u0301", 1L
                                "\\p{Punctuation}", "_", 1L
                                "\\p{Symbol}", "+", 1L
                                "\\p{Separator}", " ", 1L
                                "\\p{Other}", "\n", 1L
                                "\\P{General_Category=Number}", "A", 1L
                                "\\p{White_Space}", "\u0085", 1L
                                "\\p{White_Space}", "\u00a0", 1L
                                "\\p{White_Space}", "\u200b", 0L
                                "\\p{White_Space}", "\u001c", 0L
                                "\\P{White_Space}", "x", 1L
                                "[\\P{White_Space}]", "x", 1L
                                "[a[:^alpha:]\\p{White_Space}]", "x", 0L
                                "[a[:^alpha:]\\p{White_Space}]", " ", 1L
                                "[a[:^alpha:]\\p{Number}]", "Ⅳ", 1L
                                "[a[:^alpha:]\\P{White_Space}]", "5", 1L ] do
                              Expect.equal
                                  (call "REGEXP_LIKE" [ VString value; VString pattern; VString "c" ])
                                  (VInt expected)
                                  (sprintf "%s matches %A" pattern value)
                          Expect.throws
                              (fun () -> call "REGEXP_LIKE" [ VString " "; VString "\\p{gc=White_Space}"; VString "c" ] |> ignore)
                              "White_Space is not a general category"
                      testCase "REGEXP ASCII and Basic Latin property aliases match MySQL"
                      <| fun _ ->
                          for pattern, value, expected in
                              [ "\\p{ASCII}", "A", 1L
                                "\\p{ASCII}", "é", 0L
                                "\\P{ASCII}", "é", 1L
                                "\\P{ASCII}", "😀", 1L
                                "\\p{blk=Basic_Latin}", "A", 1L
                                "\\p{Block=Basic_Latin}", "é", 0L
                                "\\p{InBasicLatin}", "A", 1L
                                "[\\p{ASCII}]", "A", 1L
                                "[\\P{ASCII}]", "é", 1L
                                "[A\\P{ASCII}]", "é", 1L ] do
                              Expect.equal
                                  (call "REGEXP_LIKE" [ VString value; VString pattern; VString "c" ])
                                  (VInt expected)
                                  (sprintf "%s matches %A" pattern value)

                          for pattern in [ "\\p{Basic_Latin}"; "\\p{IsBasicLatin}"; "\\p{gc=ASCII}" ] do
                              Expect.throws
                                  (fun () -> call "REGEXP_LIKE" [ VString "A"; VString pattern; VString "c" ] |> ignore)
                                  (sprintf "%s is not an ICU property spelling" pattern)
                      testCase "REGEXP ASCII hex digit property follows ICU aliases and negation"
                      <| fun _ ->
                          for pattern, value, expected in
                              [ "\\p{ASCII_Hex_Digit}", "F", 1L
                                "\\p{AHex}", "9", 1L
                                "\\p{ASCII_Hex_Digit}", "é", 0L
                                "\\p{ASCII_Hex_Digit}", "Ｆ", 0L
                                "[\\p{ASCII_Hex_Digit}]", "F", 1L
                                "\\P{ASCII_Hex_Digit}", "é", 1L
                                "[\\P{ASCII_Hex_Digit}]", "é", 1L
                                "\\P{AHex}", "😀", 1L ] do
                              Expect.equal
                                  (call "REGEXP_LIKE" [ VString value; VString pattern; VString "c" ])
                                  (VInt expected)
                                  (sprintf "%s matches %A" pattern value)
                          Expect.equal
                              (call "REGEXP_SUBSTR" [ VString "😀"; VString "\\P{AHex}"; VInt 1L; VInt 1L; VString "c" ])
                              (VString "😀")
                              "negated ASCII hex property consumes one Unicode scalar"
                      testCase "REGEXP Unicode hex digit property includes fullwidth forms"
                      <| fun _ ->
                          for pattern, value, expected in
                              [ "\\p{Hex_Digit}", "Ｆ", 1L
                                "\\p{Hex}", "ｆ", 1L
                                "\\p{XDigit}", "９", 1L
                                "[\\p{Hex_Digit}]", "Ｆ", 1L
                                "\\p{Hex_Digit}", "é", 0L
                                "\\p{Hex_Digit}", "١", 0L
                                "\\p{Hex_Digit}", "①", 0L
                                "\\p{Hex_Digit}", "𝟡", 0L
                                "\\P{Hex_Digit}", "é", 1L
                                "[\\P{Hex_Digit}]", "é", 1L ] do
                              Expect.equal
                                  (call "REGEXP_LIKE" [ VString value; VString pattern; VString "c" ])
                                  (VInt expected)
                                  (sprintf "%s matches %A" pattern value)
                          Expect.equal
                              (call "REGEXP_SUBSTR" [ VString "😀"; VString "\\P{Hex_Digit}"; VInt 1L; VInt 1L; VString "c" ])
                              (VString "😀")
                              "negated Unicode hex property consumes one Unicode scalar"
                      testCase "REGEXP Join_Control property matches only join controls"
                      <| fun _ ->
                          for pattern, value, expected in
                              [ "\\p{Join_Control}", "\u200c", 1L
                                "\\p{Join_C}", "\u200d", 1L
                                "[\\p{Join_Control}]", "\u200c", 1L
                                "\\p{Join_Control}", "\u200b", 0L
                                "\\p{Join_Control}", "😀", 0L
                                "\\P{Join_Control}", "\u200c", 0L
                                "\\P{Join_Control}", "\u200b", 1L
                                "[\\P{Join_Control}]", "\u200b", 1L ] do
                              Expect.equal
                                  (call "REGEXP_LIKE" [ VString value; VString pattern; VString "c" ])
                                  (VInt expected)
                                  (sprintf "%s matches %A" pattern value)
                          Expect.equal
                              (call "REGEXP_SUBSTR" [ VString "😀"; VString "\\P{Join_C}"; VInt 1L; VInt 1L; VString "c" ])
                              (VString "😀")
                              "negated Join_Control consumes one Unicode scalar"
                      testCase "REGEXP Bidi_Control property covers the audited control set"
                      <| fun _ ->
                          let matches pattern codePoint =
                              call "REGEXP_LIKE" [ VString(Char.ConvertFromUtf32 codePoint); VString pattern; VString "c" ]

                          let controls =
                              [ 0x061c; 0x200e; 0x200f
                                0x202a; 0x202b; 0x202c; 0x202d; 0x202e
                                0x2066; 0x2067; 0x2068; 0x2069 ]

                          for codePoint in controls do
                              Expect.equal
                                  (matches "\\p{Bidi_Control}" codePoint)
                                  (VInt 1L)
                                  (sprintf "U+%04X is Bidi_Control" codePoint)

                          Expect.equal (matches "\\p{Bidi_C}" 0x061c) (VInt 1L) "short alias"
                          Expect.equal (matches "[\\p{Bidi_Control}]" 0x2069) (VInt 1L) "bracket property"

                          for codePoint in [ 0x200c; 0x200d; 0x2060; 0x206a ] do
                              Expect.equal
                                  (matches "\\p{Bidi_Control}" codePoint)
                                  (VInt 0L)
                                  (sprintf "U+%04X is not Bidi_Control" codePoint)
                              Expect.equal
                                  (matches "\\P{Bidi_Control}" codePoint)
                                  (VInt 1L)
                                  (sprintf "U+%04X is in the complement" codePoint)

                          Expect.equal (matches "[\\P{Bidi_Control}]" 0x2060) (VInt 1L) "bracket complement"
                          Expect.equal
                              (call "REGEXP_SUBSTR" [ VString "😀"; VString "\\P{Bidi_C}"; VInt 1L; VInt 1L; VString "c" ])
                              (VString "😀")
                              "negated Bidi_Control consumes one Unicode scalar"
                      testCase "REGEXP supplementary binary properties consume complete scalars"
                      <| fun _ ->
                          for property, alias, matchingScalar, other in
                              [ "Regional_Indicator", "RI", "🇳", "🏽"
                                "Emoji_Modifier", "EMod", "🏽", "🇳" ] do
                              for pattern in [ "\\p{" + property + "}"; "\\p{" + alias + "}"; "[\\p{" + property + "}]" ] do
                                  Expect.equal
                                      (call "REGEXP_SUBSTR" [ VString matchingScalar; VString pattern; VInt 1L; VInt 1L; VString "c" ])
                                      (VString matchingScalar)
                                      (sprintf "%s matches one scalar" pattern)

                              for pattern in [ "\\P{" + property + "}"; "[\\P{" + property + "}]"; "[^\\p{" + property + "}]" ] do
                                  Expect.equal
                                      (call "REGEXP_SUBSTR" [ VString other; VString pattern; VInt 1L; VInt 1L; VString "c" ])
                                      (VString other)
                                      (sprintf "%s complements one scalar" pattern)
                                  Expect.equal
                                      (call "REGEXP_LIKE" [ VString matchingScalar; VString pattern; VString "c" ])
                                      (VInt 0L)
                                      (sprintf "%s excludes its member" pattern)

                          Expect.equal
                              (call "REGEXP_INSTR" [ VString "a🇳🏽b"; VString "\\p{Regional_Indicator}"; VInt 1L; VInt 1L; VInt 1L; VString "c" ])
                              (VInt 3L)
                              "regional indicator end position is scalar based"
                          Expect.equal
                              (call "REGEXP_INSTR" [ VString "a🇳🏽b"; VString "\\p{Emoji_Modifier}"; VInt 1L; VInt 1L; VInt 1L; VString "c" ])
                              (VInt 4L)
                              "emoji modifier end position is scalar based"
                      testCase "REGEXP Greek script property distinguishes script from block"
                      <| fun _ ->
                          let matches pattern codePoint =
                              call "REGEXP_LIKE" [ VString(Char.ConvertFromUtf32 codePoint); VString pattern; VString "c" ]

                          for codePoint in [ 0x03a9; 0x1f00; 0x10140; 0x1d200 ] do
                              Expect.equal (matches "\\p{Greek}" codePoint) (VInt 1L) (sprintf "U+%X is Greek" codePoint)

                          for codePoint in [ 0x0041; 0x03e2; 0x00b5 ] do
                              Expect.equal (matches "\\p{Greek}" codePoint) (VInt 0L) (sprintf "U+%X is not Greek" codePoint)

                          for alias in [ "\\p{Script=Greek}"; "\\p{sc=Grek}"; "\\p{IsGreek}" ] do
                              Expect.equal (matches alias 0x03a9) (VInt 1L) (sprintf "%s alias" alias)

                          Expect.equal
                              (call "REGEXP_LIKE" [ VString "µ"; VString "\\p{Greek}"; VString "i" ])
                              (VInt 1L)
                              "case-insensitive matching folds micro sign to Greek mu"

                          Expect.equal (matches "[\\p{Greek}]" 0x10140) (VInt 1L) "bracket property consumes a supplementary scalar"
                          Expect.equal (matches "[A\\p{Greek}]" 0x03a9) (VInt 1L) "mixed bracket property"
                          Expect.equal (matches "\\P{Greek}" 0x10140) (VInt 0L) "negation excludes a Greek scalar"
                          Expect.equal (matches "[\\P{Greek}]" 0x1f600) (VInt 1L) "bracket complement includes emoji"
                          Expect.equal (matches "[^\\p{Greek}]" 0x10140) (VInt 0L) "negated bracket excludes a Greek scalar"
                          Expect.equal
                              (call "REGEXP_SUBSTR" [ VString "😀"; VString "\\P{Greek}"; VInt 1L; VInt 1L; VString "c" ])
                              (VString "😀")
                              "negation consumes a complete supplementary scalar"
                          Expect.equal
                              (call "REGEXP_INSTR" [ VString "a𐅀b"; VString "\\p{Greek}"; VInt 1L; VInt 1L; VInt 1L; VString "c" ])
                              (VInt 3L)
                              "end position counts supplementary Greek as one scalar"
                      testCase "REGEXP Greek script extensions include shared marks"
                      <| fun _ ->
                          let matches pattern codePoint =
                              call "REGEXP_LIKE" [ VString(Char.ConvertFromUtf32 codePoint); VString pattern; VString "c" ]

                          for codePoint in [ 0x00b7; 0x0300; 0x0345; 0x0374; 0x03a9; 0x10140 ] do
                              Expect.equal (matches "\\p{scx=Grek}" codePoint) (VInt 1L) (sprintf "U+%X has Greek script extension" codePoint)

                          for codePoint in [ 0x0041; 0x03e2; 0x1f600 ] do
                              Expect.equal (matches "\\p{scx=Grek}" codePoint) (VInt 0L) (sprintf "U+%X lacks Greek script extension" codePoint)

                          for alias in [ "\\p{scx=Greek}"; "\\p{Script_Extensions=Greek}"; "\\p{Script_Extensions=Grek}" ] do
                              Expect.equal (matches alias 0x0300) (VInt 1L) (sprintf "%s alias" alias)

                          Expect.equal (matches "[\\p{scx=Grek}]" 0x10140) (VInt 1L) "bracket includes supplementary Greek"
                          Expect.equal (matches "\\P{scx=Grek}" 0x0300) (VInt 0L) "negation excludes a shared mark"
                          Expect.equal (matches "[^\\p{scx=Grek}]" 0x1f600) (VInt 1L) "negated bracket includes emoji"
                          Expect.equal
                              (call "REGEXP_LIKE" [ VString "µ"; VString "\\p{scx=Grek}"; VString "i" ])
                              (VInt 1L)
                              "case folding includes micro sign"
                      testCase "REGEXP Han script and shared extension marks"
                      <| fun _ ->
                          let matches pattern codePoint =
                              call "REGEXP_LIKE" [ VString(Char.ConvertFromUtf32 codePoint); VString pattern; VString "c" ]

                          for codePoint in [ 0x3005; 0x4e2d; 0x20000; 0x2ebf0; 0x323af ] do
                              Expect.equal (matches "\\p{Han}" codePoint) (VInt 1L) (sprintf "U+%X has Han script" codePoint)

                          for codePoint in [ 0x3001; 0x30fb; 0x1d360 ] do
                              Expect.equal (matches "\\p{Han}" codePoint) (VInt 0L) (sprintf "U+%X lacks Han script" codePoint)
                              Expect.equal (matches "\\p{scx=Hani}" codePoint) (VInt 1L) (sprintf "U+%X has Han script extension" codePoint)

                          for alias in [ "\\p{Hani}"; "\\p{IsHan}"; "\\p{sc=Han}"; "\\p{Script=Hani}" ] do
                              Expect.equal (matches alias 0x4e2d) (VInt 1L) (sprintf "%s alias" alias)

                          Expect.equal (matches "[\\p{Han}]" 0x323af) (VInt 1L) "bracket includes supplementary Han"
                          Expect.equal (matches "\\P{scx=Han}" 0x3001) (VInt 0L) "negation excludes shared mark"
                          Expect.equal (matches "\\P{Han}" 0x323b0) (VInt 1L) "negation includes adjacent scalar"
                      testCase "REGEXP Latin script and shared extension marks"
                      <| fun _ ->
                          let matches pattern codePoint =
                              call "REGEXP_LIKE" [ VString(Char.ConvertFromUtf32 codePoint); VString pattern; VString "c" ]

                          for codePoint in [ 0x0041; 0x00e9; 0x1e9e; 0x10780; 0x1df2a ] do
                              Expect.equal (matches "\\p{Latin}" codePoint) (VInt 1L) (sprintf "U+%X has Latin script" codePoint)

                          for codePoint in [ 0x00b7; 0x0300; 0x0363 ] do
                              Expect.equal (matches "\\p{Latin}" codePoint) (VInt 0L) (sprintf "U+%X lacks Latin script" codePoint)
                              Expect.equal (matches "\\p{scx=Latn}" codePoint) (VInt 1L) (sprintf "U+%X has Latin script extension" codePoint)

                          for alias in [ "\\p{Latn}"; "\\p{IsLatin}"; "\\p{sc=Latin}"; "\\p{Script=Latn}" ] do
                              Expect.equal (matches alias 0x00e9) (VInt 1L) (sprintf "%s alias" alias)

                          Expect.equal (matches "\\p{scx=Latn}" 0x03a9) (VInt 0L) "Greek letter lacks Latin script extension"
                          Expect.equal (matches "[\\p{Latin}]" 0x1df2a) (VInt 1L) "bracket includes supplementary Latin"
                          Expect.equal (matches "\\P{scx=Latin}" 0x0300) (VInt 0L) "negation excludes shared mark"
                          Expect.equal (matches "\\P{Latin}" 0x1df2b) (VInt 1L) "negation includes adjacent scalar"
                      testCase "REGEXP Cyrillic script and shared extension marks"
                      <| fun _ ->
                          let matches pattern codePoint =
                              call "REGEXP_LIKE" [ VString(Char.ConvertFromUtf32 codePoint); VString pattern; VString "c" ]

                          for codePoint in [ 0x0416; 0x1c80; 0xa640; 0x1e030; 0x1e08f ] do
                              Expect.equal (matches "\\p{Cyrillic}" codePoint) (VInt 1L) (sprintf "U+%X has Cyrillic script" codePoint)

                          for codePoint in [ 0x0300; 0x0485; 0x2e43 ] do
                              Expect.equal (matches "\\p{Cyrillic}" codePoint) (VInt 0L) (sprintf "U+%X lacks Cyrillic script" codePoint)
                              Expect.equal (matches "\\p{scx=Cyrl}" codePoint) (VInt 1L) (sprintf "U+%X has Cyrillic script extension" codePoint)

                          for alias in [ "\\p{Cyrl}"; "\\p{IsCyrillic}"; "\\p{sc=Cyrillic}"; "\\p{Script=Cyrl}" ] do
                              Expect.equal (matches alias 0x0416) (VInt 1L) (sprintf "%s alias" alias)

                          Expect.equal (matches "[\\p{Cyrillic}]" 0x1e08f) (VInt 1L) "bracket includes supplementary Cyrillic"
                          Expect.equal (matches "\\P{scx=Cyrillic}" 0x0485) (VInt 0L) "negation excludes shared mark"
                          Expect.equal (matches "\\P{Cyrillic}" 0x1e090) (VInt 1L) "negation includes adjacent scalar"
                      testCase "REGEXP Arabic script and shared extension marks"
                      <| fun _ ->
                          let matches pattern codePoint =
                              call "REGEXP_LIKE" [ VString(Char.ConvertFromUtf32 codePoint); VString pattern; VString "c" ]

                          for codePoint in [ 0x0639; 0x08e3; 0x1ee00; 0x1eef1 ] do
                              Expect.equal (matches "\\p{Arabic}" codePoint) (VInt 1L) (sprintf "U+%X has Arabic script" codePoint)

                          for codePoint in [ 0x060c; 0x0640; 0x102e0 ] do
                              Expect.equal (matches "\\p{Arabic}" codePoint) (VInt 0L) (sprintf "U+%X lacks Arabic script" codePoint)
                              Expect.equal (matches "\\p{scx=Arab}" codePoint) (VInt 1L) (sprintf "U+%X has Arabic script extension" codePoint)

                          for alias in [ "\\p{Arab}"; "\\p{IsArabic}"; "\\p{sc=Arabic}"; "\\p{Script=Arab}" ] do
                              Expect.equal (matches alias 0x0639) (VInt 1L) (sprintf "%s alias" alias)

                          Expect.equal (matches "[\\p{Arabic}]" 0x1eef1) (VInt 1L) "bracket includes supplementary Arabic"
                          Expect.equal (matches "\\P{scx=Arabic}" 0x102e0) (VInt 0L) "negation excludes shared number"
                          Expect.equal (matches "\\P{Arabic}" 0x1eef2) (VInt 1L) "negation includes adjacent scalar"
                      testCase "REGEXP Devanagari script and shared extension marks"
                      <| fun _ ->
                          let matches pattern codePoint =
                              call "REGEXP_LIKE" [ VString(Char.ConvertFromUtf32 codePoint); VString pattern; VString "c" ]

                          for codePoint in [ 0x0915; 0x0950; 0xa8e0; 0x11b09 ] do
                              Expect.equal (matches "\\p{Devanagari}" codePoint) (VInt 1L) (sprintf "U+%X has Devanagari script" codePoint)

                          for codePoint in [ 0x0951; 0x0964; 0x1cd0 ] do
                              Expect.equal (matches "\\p{Devanagari}" codePoint) (VInt 0L) (sprintf "U+%X lacks Devanagari script" codePoint)
                              Expect.equal (matches "\\p{scx=Deva}" codePoint) (VInt 1L) (sprintf "U+%X has Devanagari script extension" codePoint)

                          for alias in [ "\\p{Deva}"; "\\p{IsDevanagari}"; "\\p{sc=Devanagari}"; "\\p{Script=Deva}" ] do
                              Expect.equal (matches alias 0x0915) (VInt 1L) (sprintf "%s alias" alias)

                          Expect.equal (matches "[\\p{Devanagari}]" 0x11b09) (VInt 1L) "bracket includes supplementary Devanagari"
                          Expect.equal (matches "\\P{scx=Devanagari}" 0x0951) (VInt 0L) "negation excludes shared mark"
                          Expect.equal (matches "\\P{Devanagari}" 0x11b0a) (VInt 1L) "negation includes adjacent scalar"
                      testCase "REGEXP variation selectors include supplementary scalars"
                      <| fun _ ->
                          let matches pattern codePoint =
                              call "REGEXP_LIKE" [ VString(Char.ConvertFromUtf32 codePoint); VString pattern; VString "c" ]

                          for codePoint in [ 0x180b; 0x180f; 0xfe00; 0xfe0f; 0xe0100; 0xe01ef ] do
                              Expect.equal (matches "\\p{Variation_Selector}" codePoint) (VInt 1L) (sprintf "U+%X is a variation selector" codePoint)

                          for codePoint in [ 0x180e; 0xfe10; 0xe00ff; 0xe01f0 ] do
                              Expect.equal (matches "\\p{VS}" codePoint) (VInt 0L) (sprintf "U+%X is not a variation selector" codePoint)

                          Expect.equal (matches "[\\p{VS}]" 0xe0100) (VInt 1L) "bracket includes supplementary selector"
                          Expect.equal (matches "\\P{VS}" 0xe0100) (VInt 0L) "negation excludes supplementary selector"
                          Expect.equal (matches "\\P{VS}" 0xe01f0) (VInt 1L) "negation includes adjacent scalar"
                      testCase "REGEXP Any property consumes one Unicode scalar"
                      <| fun _ ->
                          for pattern in [ "\\p{Any}"; "[\\p{Any}]"; "[a\\p{Any}]"; "[^\\P{Any}]" ] do
                              for value in [ "😀"; "\n" ] do
                                  Expect.equal
                                      (call "REGEXP_SUBSTR" [ VString value; VString pattern; VInt 1L; VInt 1L; VString "c" ])
                                      (VString value)
                                      (sprintf "%s consumes %A" pattern value)

                          for pattern in [ "\\P{Any}"; "[\\P{Any}]"; "[^\\p{Any}]" ] do
                              Expect.equal
                                  (call "REGEXP_LIKE" [ VString "😀"; VString pattern; VString "c" ])
                                  (VInt 0L)
                                  (sprintf "%s cannot match a scalar" pattern)

                          Expect.equal
                              (call "REGEXP_SUBSTR" [ VString "😀a"; VString "\\p{ANY}+" ])
                              (VString "😀a")
                              "quantifier repeats whole scalars"

                          Expect.throwsC
                              (fun () -> call "REGEXP_LIKE" [ VString "a"; VString "\\p{gc=Any}"; VString "c" ] |> ignore)
                              (fun e ->
                                  match e with
                                  | Fsdb.Functions.SqlError(3685, _) -> ()
                                  | other -> failtestf "expected 3685, got %A" other)
                      testCase "REGEXP negative properties consume whole supplementary symbols"
                      <| fun _ ->
                          for pattern in [ "\\P{ASCII}"; "\\W"; "\\H"; "\\V"; "[\\P{ASCII}]" ] do
                              Expect.equal
                                  (call "REGEXP_SUBSTR" [ VString "😀"; VString pattern; VInt 1L; VInt 1L; VString "c" ])
                                  (VString "😀")
                                  (sprintf "%s consumes one Unicode scalar" pattern)
                      testCase "REGEXP negated POSIX classes include line terminators"
                      <| fun _ ->
                          for pattern, value, expected in
                              [ "[[:^alpha:]]", "A", 0L
                                "[[:^alpha:]]", "1", 1L
                                "[[:^alpha:]]", "\n", 1L
                                "[[:^word:]]", "\u0301", 0L
                                "[[:^word:]]", "!", 1L
                                "[[:^graph:]]", " ", 1L
                                "[[:^graph:]]", "\n", 1L
                                "[[:^print:]]", " ", 0L
                                "[[:^print:]]", "\n", 1L ] do
                              Expect.equal
                                  (call "REGEXP_LIKE" [ VString value; VString pattern; VString "c" ])
                                  (VInt expected)
                                  (sprintf "%s matches %A" pattern value)

                      testCase "REGEXP negated POSIX classes return whole supplementary symbols"
                      <| fun _ ->
                          for pattern in [ "[[:^alpha:]]"; "[x[:^alpha:]]" ] do
                              Expect.equal
                                  (call "REGEXP_SUBSTR" [ VString "😀"; VString pattern; VInt 1L; VInt 1L; VString "c" ])
                                  (VString "😀")
                                  (sprintf "%s returns one Unicode scalar" pattern)
                          Expect.equal
                              (call "REGEXP_SUBSTR" [ VString "😀"; VString "[^x[:^alpha:]]" ])
                              VNull
                              "an outer complement excludes the nonletter scalar"
                          Expect.equal
                              (call "REGEXP_INSTR" [ VString "a😀b"; VString "[x[:^alpha:]]"; VInt 1L; VInt 1L; VInt 1L; VString "c" ])
                              (VInt 3L)
                              "the end position counts Unicode scalars"
                          Expect.equal
                              (call "REGEXP_REPLACE" [ VString "a😀b"; VString "[x[:^alpha:]]"; VString "_" ])
                              (VString "a_b")
                              "replacement consumes the whole scalar"

                      testCase "REGEXP combines POSIX members with literals and other classes"
                      <| fun _ ->
                          for pattern, value, expected in
                              [ "[a[:digit:]]", "a", 1L
                                "[a[:digit:]]", "7", 1L
                                "[a[:digit:]]", "b", 0L
                                "[[:alpha:][:digit:]]", "A", 1L
                                "[[:alpha:][:digit:]]", "7", 1L
                                "[[:alpha:][:digit:]]", "!", 0L
                                "^[a[:digit:]]+$", "a7", 1L ] do
                              Expect.equal
                                  (call "REGEXP_LIKE" [ VString value; VString pattern; VString "c" ])
                                  (VInt expected)
                                  (sprintf "%s matches %A" pattern value)

                      testCase "REGEXP combines negated POSIX members with literals"
                      <| fun _ ->
                          for pattern, value, expected in
                              [ "[x[:^alpha:]]", "x", 1L
                                "[x[:^alpha:]]", "7", 1L
                                "[x[:^alpha:]]", "A", 0L
                                "[x[:^alpha:]]", "\n", 1L
                                "^[x[:^alpha:]]+$", "x7", 1L
                                "[[:^alpha:][:digit:]]", "7", 1L
                                "[[:^alpha:][:digit:]]", "A", 0L
                                "[^x[:^alpha:]]", "7", 0L
                                "[^x[:^alpha:]]", "A", 1L ] do
                              Expect.equal
                                  (call "REGEXP_LIKE" [ VString value; VString pattern; VString "c" ])
                                  (VInt expected)
                                  (sprintf "%s matches %A" pattern value)

                      testCase "REGEXP horizontal and vertical whitespace escapes match MySQL"
                      <| fun _ ->
                          for pattern, value, expected in
                              [ "\\h", " ", 1L
                                "\\h", "\t", 1L
                                "\\h", "\u00a0", 1L
                                "\\h", "\n", 0L
                                "\\H", "A", 1L
                                "\\H", " ", 0L
                                "\\v", "\n", 1L
                                "\\v", "\r", 1L
                                "\\v", "\u0085", 1L
                                "\\v", "\u2028", 1L
                                "\\v", " ", 0L
                                "\\V", "A", 1L
                                "\\V", "\n", 0L
                                "[a\\H]", "a", 1L
                                "[a\\H]", "\n", 1L
                                "[a\\H]", " ", 0L
                                "[^\\h]", "\n", 1L ] do
                              Expect.equal
                                  (call "REGEXP_LIKE" [ VString value; VString pattern; VString "c" ])
                                  (VInt expected)
                                  (sprintf "%s matches %A" pattern value)
                          Expect.equal
                              (call "REGEXP_SUBSTR" [ VString "a\nb"; VString "\\v" ])
                              (VString "\n")
                              "vertical escape extracts a newline"
                          Expect.equal
                              (call "REGEXP_REPLACE" [ VString "a b"; VString "\\h"; VString "_" ])
                              (VString "a_b")
                              "horizontal escape replaces a space"
                          Expect.equal
                              (call "REGEXP_LIKE" [ VString "\\h"; VString "\\\\h"; VString "c" ])
                              (VInt 1L)
                              "escaped backslash keeps h literal"

                      testCase "REGEXP line break escape treats CRLF as one match"
                      <| fun _ ->
                          Expect.equal
                              (call "REGEXP_SUBSTR" [ VString "a\r\nb"; VString "\\R" ])
                              (VString "\r\n")
                              "CRLF is one line break"
                          Expect.equal
                              (call "REGEXP_REPLACE" [ VString "a\r\nb"; VString "\\R"; VString "_" ])
                              (VString "a_b")
                              "replace CRLF once"
                          Expect.equal
                              (call "REGEXP_LIKE" [ VString "\r\n"; VString "^\\R$"; VString "c" ])
                              (VInt 1L)
                              "anchors span one CRLF match"

                      testCase "REGEXP quoted literal syntax follows MySQL"
                      <| fun _ ->
                          for pattern, value, expected in
                              [ "^\\Qa+b\\E$", "a+b", 1L
                                "^\\Qa+b\\E$", "aaab", 0L
                                "^\\Qa+b", "a+b", 1L
                                "^\\Qa+b", "aaab", 0L
                                "^\\Qa\\b\\E$", "a\\b", 1L
                                "^\\Eabc$", "Eabc", 1L
                                "^\\Q[a]\\E$", "[a]", 1L
                                "^\\Q{,2}\\E$", "{,2}", 1L
                                "^[\\Q]\\E]$", "]", 1L
                                "^[\\Qa-b\\E]$", "-", 1L ] do
                              Expect.equal
                                  (call "REGEXP_LIKE" [ VString value; VString pattern; VString "c" ])
                                  (VInt expected)
                                  (sprintf "%s matches %A" pattern value)
                          Expect.equal
                              (call "REGEXP_SUBSTR" [ VString "a.\r\nb"; VString "\\Q.\\E\\R" ])
                              (VString ".\r\n")
                              "quoted dot leaves CRLF available to the line-break escape"

                      testCase "REGEXP possessive quantifiers keep their consumed text"
                      <| fun _ ->
                          for pattern, value, expected in
                              [ "a++a", "aa", 0L
                                "a+a", "aa", 1L
                                "a*+a", "aa", 0L
                                "a*a", "aa", 1L
                                "a?+a", "a", 0L
                                "a?a", "a", 1L
                                "a{1,3}+a", "aaa", 0L
                                "a{1,3}a", "aaa", 1L
                                "[ab]++b", "ab", 0L
                                "[ab]+b", "ab", 1L
                                "(ab)++ab", "abab", 0L
                                "(ab)+ab", "abab", 1L
                                "\\d++3", "123", 0L
                                "\\d+3", "123", 1L
                                "a*+", "aaa", 1L
                                "a\\++", "a+", 1L
                                "a++b++", "aabb", 1L
                                ".++a", "aa", 0L
                                "\\p{L}++a", "aa", 0L ] do
                              Expect.equal
                                  (call "REGEXP_LIKE" [ VString value; VString pattern; VString "c" ])
                                  (VInt expected)
                                  (sprintf "%s matches %A" pattern value)

                      testCase "REGEXP rejects repeated possessive modifiers"
                      <| fun _ ->
                          for pattern in [ "a+++"; "a+?+"; "a{1,2}++" ] do
                              Expect.throwsC
                                  (fun () -> call "REGEXP_LIKE" [ VString "aa"; VString pattern; VString "c" ] |> ignore)
                                  (fun e ->
                                      match e with
                                      | Fsdb.Functions.SqlError(3688, _) -> ()
                                      | other -> failtestf "expected 3688 for %s, got %A" pattern other)

                      testCase "REGEXP literal letter escapes follow MySQL"
                      <| fun _ ->
                          for character in [ 'C'; 'F'; 'K'; 'L'; 'q'; 'y' ] do
                              let pattern = "\\" + string character
                              Expect.equal
                                  (call "REGEXP_SUBSTR" [ VString(string character); VString pattern; VInt 1L; VInt 1L; VString "c" ])
                                  (VString(string character))
                                  (sprintf "%s remains literal" pattern)

                      testCase "REGEXP rejects unsupported N escape with MySQL diagnostic"
                      <| fun _ ->
                          Expect.throwsC
                              (fun () -> call "REGEXP_LIKE" [ VString "a"; VString "\\N"; VString "c" ] |> ignore)
                              (fun e ->
                                  match e with
                                  | Fsdb.Functions.SqlError(3685, _) -> ()
                                  | other -> failtestf "expected 3685, got %A" other)

                      testCase "REGEXP word shorthand includes join controls"
                      <| fun _ ->
                          for pattern, value, expected in
                              [ "\\w", "\u200c", 1L
                                "\\w", "\u200d", 1L
                                "\\W", "\u200d", 0L
                                "\\W", "!", 1L
                                "[\\w]", "\u200d", 1L
                                "[\\W]", "\u200d", 0L
                                "[a\\W]", "!", 1L
                                "[a\\W]", "\u200d", 0L
                                "[\\Q]\\E\\W]", "]", 1L
                                "[\\Q]\\E\\W]", "!", 1L
                                "[\\Q]\\E\\W]", "\u200d", 0L
                                "[^\\w]", "\u200d", 0L ] do
                              Expect.equal
                                  (call "REGEXP_LIKE" [ VString value; VString pattern; VString "c" ])
                                  (VInt expected)
                                  (sprintf "%s matches %A" pattern value)

                      testCase "REGEXP word boundaries follow MySQL word characters"
                      <| fun _ ->
                          for pattern, value, expected in
                              [ "a\\b\u200db", "a\u200db", 0L
                                "a\\B\u200db", "a\u200db", 1L
                                "a\\b\u200cb", "a\u200cb", 0L
                                "a\\B\u0301b", "a\u0301b", 1L
                                "!\\ba", "!a", 1L
                                "a\\b!", "a!", 1L
                                "\\B!\\B", "!", 1L
                                "[\\b]", "b", 1L
                                "[\\b]", "\b", 0L
                                "[\\B]", "B", 1L
                                "[\\W\\b]", "b", 1L
                                "[\\W\\b]", "a", 0L ] do
                              Expect.equal
                                  (call "REGEXP_LIKE" [ VString value; VString pattern; VString "c" ])
                                  (VInt expected)
                                  (sprintf "%s matches %A" pattern value)

                      testCase "REGEXP quoted quantifiers remain literal"
                      <| fun _ ->
                          for pattern, value in
                              [ "\\Q{3,2}\\E", "{3,2}"
                                "\\Q{3,2}", "{3,2}"
                                "\\Q{\\E", "{" ] do
                              Expect.equal
                                  (call "REGEXP_LIKE" [ VString value; VString pattern; VString "c" ])
                                  (VInt 1L)
                                  (sprintf "%s matches its quoted literal" pattern)

                      testCase "REGEXP_SUBSTR returns the matched substring, or NULL if none"
                      <| fun _ ->
                          Expect.equal (call "REGEXP_SUBSTR" [ VString "abc123def"; VString "[0-9]+" ]) (VString "123") "found"
                          Expect.equal (call "REGEXP_SUBSTR" [ VString "abcdef"; VString "[0-9]+" ]) VNull "not found"

                      testCase "REGEXP_SUBSTR honors pos and occurrence"
                      <| fun _ ->
                          Expect.equal (call "REGEXP_SUBSTR" [ VString "a1b2c3"; VString "[0-9]"; VInt 1L; VInt 2L ]) (VString "2") "second digit"
                          Expect.equal (call "REGEXP_SUBSTR" [ VString "a1b2c3"; VString "[0-9]"; VInt 4L ]) (VString "2") "starting past the first digit"

                      testCase "REGEXP_INSTR returns a 1-based match start, or the end position past the match"
                      <| fun _ ->
                          Expect.equal (call "REGEXP_INSTR" [ VString "abc123"; VString "[0-9]+" ]) (VInt 4L) "start"
                          Expect.equal (call "REGEXP_INSTR" [ VString "abc123"; VString "[0-9]+"; VInt 1L; VInt 1L; VInt 1L ]) (VInt 7L) "end"
                          Expect.equal (call "REGEXP_INSTR" [ VString "abcdef"; VString "[0-9]+" ]) (VInt 0L) "not found"

                      testCase "REGEXP_REPLACE replaces every match by default, or just one occurrence"
                      <| fun _ ->
                          Expect.equal (call "REGEXP_REPLACE" [ VString "a1b2c3"; VString "[0-9]"; VString "#" ]) (VString "a#b#c#") "all"

                          Expect.equal
                              (call "REGEXP_REPLACE" [ VString "a1b2c3"; VString "[0-9]"; VString "#"; VInt 1L; VInt 2L ])
                              (VString "a1b#c3")
                              "second occurrence only"

                      testCase "REGEXP_REPLACE uses $N for backreferences; \\N is a literal digit"
                      <| fun _ ->
                          Expect.equal
                              (call "REGEXP_REPLACE" [ VString "2024-01-15"; VString "(\\d+)-(\\d+)-(\\d+)"; VString "$3/$2/$1" ])
                              (VString "15/01/2024")
                              "backreference reorder"

                          Expect.equal
                              (call "REGEXP_REPLACE" [ VString "2024-01-15"; VString "(\\d+)-(\\d+)-(\\d+)"; VString "\\3/\\2/\\1" ])
                              (VString "3/2/1")
                              "\\N is a literal digit, not a backreference"

                      testCase "REGEXP_REPLACE rejects .NET-only $ tokens with MySQL's 3887"
                      <| fun _ ->
                          let rejects (repl: string) =
                              Expect.throwsC
                                  (fun () -> call "REGEXP_REPLACE" [ VString "x"; VString "."; VString repl ] |> ignore)
                                  (fun e ->
                                      match e with
                                      | Fsdb.Functions.SqlError(3887, _) -> ()
                                      | other -> failtestf "expected 3887, got %A" other)

                          rejects "$`"
                          rejects "$&"
                          rejects "$'"
                          rejects "a$"

                      testCase "REGEXP_REPLACE reports an invalid capture index"
                      <| fun _ ->
                          Expect.throwsC
                              (fun () -> call "REGEXP_REPLACE" [ VString "x"; VString "x"; VString "$99" ] |> ignore)
                              (function
                              | Fsdb.Functions.SqlError(3686, "Index out of bounds in regular expression search.") -> ()
                              | other -> failtestf "expected 3686, got %A" other)

                      testCase "REGEXP_REPLACE uses the longest valid capture prefix"
                      <| fun _ ->
                          Expect.equal
                              (call "REGEXP_REPLACE" [ VString "a"; VString "(a)"; VString "$10" ])
                              (VString "a0")
                              "capture one followed by a literal zero" ]

                testList
                    "UUID_TO_BIN/BIN_TO_UUID/IS_UUID"
                    [ testCase "UUID_TO_BIN matches the oracle's byte order, swapped and not"
                      <| fun _ ->
                          let uuid = VString "6ccd780c-baba-1026-9564-5b8c656024db"

                          Expect.equal
                              (call "UUID_TO_BIN" [ uuid; VInt 0L ])
                              (VBytes(Convert.FromHexString "6CCD780CBABA102695645B8C656024DB"))
                              "no swap"

                          Expect.equal
                              (call "UUID_TO_BIN" [ uuid; VInt 1L ])
                              (VBytes(Convert.FromHexString "1026BABA6CCD780C95645B8C656024DB"))
                              "swap"

                      testCase "UUID_TO_BIN/BIN_TO_UUID round-trip, swapped and not"
                      <| fun _ ->
                          let uuid = VString "6ccd780c-baba-1026-9564-5b8c656024db"

                          Expect.equal (call "BIN_TO_UUID" [ call "UUID_TO_BIN" [ uuid ] ]) uuid "no swap round-trip"
                          Expect.equal (call "BIN_TO_UUID" [ call "UUID_TO_BIN" [ uuid; VInt 1L ]; VInt 1L ]) uuid "swap round-trip"

                      testCase "UUID_TO_BIN/BIN_TO_UUID propagate NULL and reject malformed input"
                      <| fun _ ->
                          Expect.equal (call "UUID_TO_BIN" [ VNull ]) VNull "null in"
                          Expect.equal (call "UUID_TO_BIN" [ VString "not-a-uuid" ]) VNull "malformed"
                          Expect.equal (call "BIN_TO_UUID" [ VBytes [| 1uy; 2uy |] ]) VNull "wrong length"

                      testCase "IS_UUID accepts dashed, undashed, and braced forms"
                      <| fun _ ->
                          Expect.equal (call "IS_UUID" [ VString "6ccd780c-baba-1026-9564-5b8c656024db" ]) (VInt 1L) "dashed"
                          Expect.equal (call "IS_UUID" [ VString "6ccd780cbaba10269564 5b8c656024db" ]) (VInt 0L) "embedded space is not a valid form"
                          Expect.equal (call "IS_UUID" [ VString "6ccd780cbaba102695645b8c656024db" ]) (VInt 1L) "undashed"
                          Expect.equal (call "IS_UUID" [ VString "{6ccd780c-baba-1026-9564-5b8c656024db}" ]) (VInt 1L) "braced"
                          Expect.equal (call "IS_UUID" [ VString "not-a-uuid" ]) (VInt 0L) "malformed"
                          Expect.equal (call "IS_UUID" [ VNull ]) VNull "null" ]

                testList
                    "WEEK/WEEKDAY/WEEKOFYEAR/YEARWEEK"
                    [ testCase "WEEK covers all 8 MySQL modes at a mode-0-first-Sunday boundary"
                      <| fun _ ->
                          let d2000 = VDate(DateOnly(2000, 1, 1))
                          let expected = [ 0L; 0L; 52L; 52L; 0L; 0L; 52L; 52L ]

                          for mode in 0..7 do
                              Expect.equal (call "WEEK" [ d2000; VInt(int64 mode) ]) (VInt expected.[mode]) (sprintf "mode %d" mode)

                      testCase "WEEK covers all 8 modes at a leap-year Jan-1-is-Monday boundary"
                      <| fun _ ->
                          let d2024 = VDate(DateOnly(2024, 1, 1))
                          let expected = [ 0L; 1L; 53L; 1L; 1L; 1L; 1L; 1L ]

                          for mode in 0..7 do
                              Expect.equal (call "WEEK" [ d2024; VInt(int64 mode) ]) (VInt expected.[mode]) (sprintf "mode %d" mode)

                      testCase "YEARWEEK forces the 1-53 rollover range regardless of mode"
                      <| fun _ ->
                          Expect.equal (call "YEARWEEK" [ VDate(DateOnly(2000, 1, 1)) ]) (VInt 199952L) "default mode 0"
                          Expect.equal (call "YEARWEEK" [ VDate(DateOnly(2024, 1, 1)); VInt 3L ]) (VInt 202401L) "mode 3"
                          Expect.equal (call "YEARWEEK" [ VDate(DateOnly(2024, 12, 31)); VInt 1L ]) (VInt 202501L) "rolls into next year's week 1"

                      testCase "WEEKDAY is 0-indexed from Monday"
                      <| fun _ ->
                          Expect.equal (call "WEEKDAY" [ VDate(DateOnly(2024, 1, 1)) ]) (VInt 0L) "monday"
                          Expect.equal (call "WEEKDAY" [ VDate(DateOnly(2024, 1, 7)) ]) (VInt 6L) "sunday"

                      testCase "WEEKOFYEAR is WEEK(d, 3)"
                      <| fun _ -> Expect.equal (call "WEEKOFYEAR" [ VDate(DateOnly(2024, 1, 1)) ]) (call "WEEK" [ VDate(DateOnly(2024, 1, 1)); VInt 3L ]) "matches mode 3"

                      testCase "WEEK/WEEKDAY/WEEKOFYEAR/YEARWEEK propagate NULL"
                      <| fun _ ->
                          Expect.equal (call "WEEK" [ VNull ]) VNull "week"
                          Expect.equal (call "WEEKDAY" [ VNull ]) VNull "weekday"
                          Expect.equal (call "WEEKOFYEAR" [ VNull ]) VNull "weekofyear"
                          Expect.equal (call "YEARWEEK" [ VNull ]) VNull "yearweek" ]

                testList
                    "Aggregates"
                    [ testCase "STDDEV_POP/STDDEV_SAMP/VAR_POP/VAR_SAMP over 1,2,3,4"
                      <| fun _ ->
                          let xs = [ VInt 1L; VInt 2L; VInt 3L; VInt 4L ]

                          Expect.equal (callAgg "STDDEV_POP" xs) (VDouble 1.118033988749895) "stddev_pop"
                          Expect.equal (callAgg "STDDEV" xs) (VDouble 1.118033988749895) "stddev alias"
                          Expect.equal (callAgg "STD" xs) (VDouble 1.118033988749895) "std alias"
                          Expect.equal (callAgg "STDDEV_SAMP" xs) (VDouble 1.2909944487358056) "stddev_samp"
                          Expect.equal (callAgg "VAR_POP" xs) (VDouble 1.25) "var_pop"
                          Expect.equal (callAgg "VARIANCE" xs) (VDouble 1.25) "variance alias"
                          Expect.equal (callAgg "VAR_SAMP" xs) (VDouble 1.6666666666666667) "var_samp"

                      testCase "STDDEV_SAMP/VAR_SAMP over a single value is NULL (n - 1 = 0), STDDEV_POP/VAR_POP is 0"
                      <| fun _ ->
                          Expect.equal (callAgg "STDDEV_POP" [ VInt 1L ]) (VDouble 0.0) "pop"
                          Expect.equal (callAgg "STDDEV_SAMP" [ VInt 1L ]) VNull "samp"
                          Expect.equal (callAgg "VAR_SAMP" [ VInt 1L ]) VNull "var samp"

                      testCase "BIT_AND/BIT_OR/BIT_XOR fold bitwise over a group"
                      <| fun _ ->
                          let ys = [ VInt 1L; VInt 2L; VInt 3L; VInt 4L ]

                          Expect.equal (callAgg "BIT_AND" ys) (VInt 0L) "bit_and"
                          Expect.equal (callAgg "BIT_OR" ys) (VInt 7L) "bit_or"
                          Expect.equal (callAgg "BIT_XOR" ys) (VInt 4L) "bit_xor" ] ] ]
