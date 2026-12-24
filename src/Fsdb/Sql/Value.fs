/// The runtime value type flowing through expression evaluation, storage,
/// and wire encoding, plus MySQL's (famously loose) comparison, coercion,
/// truthiness, and arithmetic rules as pure functions.
module Fsdb.Value

open System
open System.Buffers.Binary
open System.Globalization
open System.Text.Json
open System.Text.Json.Nodes
open System.Text.RegularExpressions
open Fsdb.Binary
open Fsdb.Temporal

type GeometryKind =
    | Geometry
    | Point
    | LineString
    | Polygon
    | MultiPoint
    | MultiLineString
    | MultiPolygon
    | GeometryCollection

type GeometryShape =
    | GEmpty
    | GPoint of float * float
    | GLineString of (float * float) list
    | GPolygon of (float * float) list list
    | GMultiPoint of (float * float) list
    | GMultiLineString of ((float * float) list) list
    | GMultiPolygon of ((float * float) list list) list
    | GGeometryCollection of Geometry list

and Geometry =
    { Srid: int
      Shape: GeometryShape }

// ST_Validate can return its input bytes verbatim. Keep that representation
// on the returned instance without changing geometric equality or constructors.
let private originalGeometrySql = Runtime.CompilerServices.ConditionalWeakTable<Geometry, byte[]>()

let internal retainGeometrySqlEncoding bytes geometry =
    originalGeometrySql.Add(geometry, Array.copy bytes)
    geometry

let internal tryGeometrySqlEncoding geometry =
    match originalGeometrySql.TryGetValue geometry with
    | true, encoding -> Some encoding
    | _ -> None

exception GeometryError of string

let geometryKind = function
    | GEmpty -> GeometryCollection
    | GPoint _ -> Point
    | GLineString _ -> LineString
    | GPolygon _ -> Polygon
    | GMultiPoint _ -> MultiPoint
    | GMultiLineString _ -> MultiLineString
    | GMultiPolygon _ -> MultiPolygon
    | GGeometryCollection _ -> GeometryCollection

let rec geometrySupportsNegativeBuffer = function
    | GPolygon _
    | GMultiPolygon _ -> true
    | GGeometryCollection geometries ->
        geometries
        |> List.forall (fun geometry ->
            match geometry.Shape with
            | GEmpty -> true
            | shape -> geometrySupportsNegativeBuffer shape)
    | _ -> false

let geometryTypeCode = function
    | Point -> 1
    | LineString -> 2
    | Polygon -> 3
    | MultiPoint -> 4
    | MultiLineString -> 5
    | MultiPolygon -> 6
    | GeometryCollection -> 7
    | Geometry -> invalidArg "kind" "GEOMETRY is a column supertype, not a WKB shape"

let geometryTypeName = function
    | Geometry -> "GEOMETRY"
    | Point -> "POINT"
    | LineString -> "LINESTRING"
    | Polygon -> "POLYGON"
    | MultiPoint -> "MULTIPOINT"
    | MultiLineString -> "MULTILINESTRING"
    | MultiPolygon -> "MULTIPOLYGON"
    | GeometryCollection -> "GEOMETRYCOLLECTION"

let private formatCoordinate (value: float) = value.ToString("R", CultureInfo.InvariantCulture)

let rec geometryToText (geometry: Geometry) : string =
    let pair (x, y) = formatCoordinate x + " " + formatCoordinate y
    let pairs points = points |> List.map pair |> String.concat ","
    let rings polygon = polygon |> List.map (fun ring -> "(" + pairs ring + ")") |> String.concat ","

    match geometry.Shape with
    | GEmpty -> "GEOMETRYCOLLECTION EMPTY"
    | GPoint(x, y) -> "POINT(" + pair (x, y) + ")"
    | GLineString points -> "LINESTRING(" + pairs points + ")"
    | GPolygon polygon -> "POLYGON(" + rings polygon + ")"
    | GMultiPoint points -> "MULTIPOINT(" + (points |> List.map (pair >> fun point -> "(" + point + ")") |> String.concat ",") + ")"
    | GMultiLineString lines -> "MULTILINESTRING(" + (lines |> List.map (fun line -> "(" + pairs line + ")") |> String.concat ",") + ")"
    | GMultiPolygon polygons -> "MULTIPOLYGON(" + (polygons |> List.map (fun polygon -> "(" + rings polygon + ")") |> String.concat ",") + ")"
    | GGeometryCollection geometries -> "GEOMETRYCOLLECTION(" + (geometries |> List.map geometryToText |> String.concat ",") + ")"

type private WktToken =
    | WktWord of string
    | WktNumber of float
    | WktOpen
    | WktClose
    | WktComma

let private tokenizeWkt (text: string) : WktToken list option =
    let tokens = ResizeArray<WktToken>()
    let mutable index = 0
    let mutable valid = true

    while valid && index < text.Length do
        match text.[index] with
        | c when Char.IsWhiteSpace c -> index <- index + 1
        | '(' -> tokens.Add WktOpen; index <- index + 1
        | ')' -> tokens.Add WktClose; index <- index + 1
        | ',' -> tokens.Add WktComma; index <- index + 1
        | c when Char.IsLetter c ->
            let start = index

            while index < text.Length && Char.IsLetter text.[index] do
                index <- index + 1

            tokens.Add(WktWord(text.Substring(start, index - start).ToUpperInvariant()))
        | c when Char.IsDigit c || c = '+' || c = '-' || c = '.' ->
            let start = index

            while index < text.Length &&
                  (Char.IsDigit text.[index] || text.[index] = '+' || text.[index] = '-' || text.[index] = '.' || text.[index] = 'e' || text.[index] = 'E') do
                index <- index + 1

            match Double.TryParse(text.Substring(start, index - start), NumberStyles.Float, CultureInfo.InvariantCulture) with
            | true, value when Double.IsFinite value -> tokens.Add(WktNumber value)
            | _ -> valid <- false
        | _ -> valid <- false

    if valid then Some(List.ofSeq tokens) else None

let private hasLineExtent =
    function
    | _ :: _ :: _ -> true
    | _ -> false

let private isClosedRing =
    function
    | first :: _ :: _ :: _ :: _ as ring -> first = List.last ring
    | _ -> false

let rec internal geometryShapeIsWellFormed shape =
    let validPolygon rings =
        not (List.isEmpty rings)
        && rings |> List.forall isClosedRing

    match shape with
    | GEmpty | GPoint _ -> true
    | GLineString points -> hasLineExtent points
    | GPolygon rings -> validPolygon rings
    | GMultiPoint points -> not (List.isEmpty points)
    | GMultiLineString lines -> not (List.isEmpty lines) && lines |> List.forall hasLineExtent
    | GMultiPolygon polygons -> not (List.isEmpty polygons) && polygons |> List.forall validPolygon
    | GGeometryCollection geometries -> geometries |> List.forall (fun geometry -> geometryShapeIsWellFormed geometry.Shape)

let tryGeometryFromText (srid: int) (text: string) : Geometry option =
    let rec parseShape (tokens: WktToken array) depth index : (GeometryShape * int) option =
        let readPair index =
            if index + 1 < tokens.Length then
                match tokens.[index], tokens.[index + 1] with
                | WktNumber x, WktNumber y -> Some((x, y), index + 2)
                | _ -> None
            else
                None

        let parseDelimited parseOne index =
            if index >= tokens.Length || tokens.[index] <> WktOpen then
                None
            else
                let rec loop values cursor =
                    if cursor >= tokens.Length then
                        None
                    elif tokens.[cursor] = WktClose then
                        Some(List.rev values, cursor + 1)
                    else
                        match parseOne cursor with
                        | Some(value, next) when next < tokens.Length && tokens.[next] = WktComma -> loop (value :: values) (next + 1)
                        | Some(value, next) when next < tokens.Length && tokens.[next] = WktClose -> Some(List.rev (value :: values), next + 1)
                        | _ -> None

                loop [] (index + 1)

        let parsePoint index = readPair index
        let parseSinglePoint index =
            parseDelimited parsePoint index
            |> Option.bind (function
                | [ point ], next -> Some(point, next)
                | _ -> None)

        let parseLine index = parseDelimited parsePoint index
        let parsePolygon index = parseDelimited parseLine index

        if depth > 64 || index >= tokens.Length then
            None
        else
            match tokens.[index] with
            | WktWord name when index + 1 < tokens.Length && tokens.[index + 1] = WktWord "EMPTY" ->
                match name with
                | "GEOMETRYCOLLECTION" -> Some(GEmpty, index + 2)
                | _ -> None
            | WktWord "POINT" -> parseSinglePoint (index + 1) |> Option.map (fun ((x, y), next) -> GPoint(x, y), next)
            | WktWord "LINESTRING" -> parseLine (index + 1) |> Option.map (fun (line, next) -> GLineString line, next)
            | WktWord "POLYGON" -> parsePolygon (index + 1) |> Option.map (fun (polygon, next) -> GPolygon polygon, next)
            | WktWord "MULTIPOINT" ->
                parseDelimited (fun cursor ->
                    if cursor < tokens.Length && tokens.[cursor] = WktOpen then
                        parsePoint (cursor + 1)
                        |> Option.bind (fun (point, next) -> if next < tokens.Length && tokens.[next] = WktClose then Some(point, next + 1) else None)
                    else
                        parsePoint cursor) (index + 1)
                |> Option.map (fun (points, next) -> GMultiPoint points, next)
            | WktWord "MULTILINESTRING" ->
                parseDelimited parseLine (index + 1) |> Option.map (fun (lines, next) -> GMultiLineString lines, next)
            | WktWord "MULTIPOLYGON" ->
                parseDelimited parsePolygon (index + 1) |> Option.map (fun (polygons, next) -> GMultiPolygon polygons, next)
            | WktWord "GEOMETRYCOLLECTION" ->
                parseDelimited (fun cursor -> parseShape tokens (depth + 1) cursor |> Option.map (fun (shape, next) -> { Srid = srid; Shape = shape }, next)) (index + 1)
                |> Option.map (function [], next -> GEmpty, next | geometries, next -> GGeometryCollection geometries, next)
            | _ -> None

    tokenizeWkt text
    |> Option.bind (fun tokens ->
        let tokens = List.toArray tokens

        match parseShape tokens 0 0 with
        | Some(shape, next) when next = tokens.Length && geometryShapeIsWellFormed shape -> Some { Srid = srid; Shape = shape }
        | _ -> None)

let private geometryToWkbInAxisOrder reverseAxes (geometry: Geometry) : byte[] =
    let writer = Writer()

    let rec writeGeometry shape =
        let writePair (x, y) =
            writer.WriteDoubleLE(if reverseAxes then y else x)
            writer.WriteDoubleLE(if reverseAxes then x else y)
        let writePairs pairs = writer.WriteInt32LE(List.length pairs); pairs |> List.iter writePair
        let writeHeader kind = writer.WriteByte 1uy; writer.WriteInt32LE(geometryTypeCode kind)

        match shape with
        | GEmpty -> writeHeader GeometryCollection; writer.WriteInt32LE 0
        | GPoint(x, y) -> writeHeader Point; writePair (x, y)
        | GLineString points -> writeHeader LineString; writePairs points
        | GPolygon polygon ->
            writeHeader Polygon
            writer.WriteInt32LE(List.length polygon)
            polygon |> List.iter writePairs
        | GMultiPoint points ->
            writeHeader MultiPoint
            writer.WriteInt32LE(List.length points)
            points |> List.iter (fun (x, y) -> writeGeometry (GPoint(x, y)))
        | GMultiLineString lines ->
            writeHeader MultiLineString
            writer.WriteInt32LE(List.length lines)
            lines |> List.iter (fun line -> writeGeometry (GLineString line))
        | GMultiPolygon polygons ->
            writeHeader MultiPolygon
            writer.WriteInt32LE(List.length polygons)
            polygons |> List.iter (fun polygon -> writeGeometry (GPolygon polygon))
        | GGeometryCollection geometries ->
            writeHeader GeometryCollection
            writer.WriteInt32LE(List.length geometries)
            geometries |> List.iter (fun nested -> writeGeometry nested.Shape)

    writeGeometry geometry.Shape
    writer.ToArray()

let geometryToWkb geometry = geometryToWkbInAxisOrder false geometry

let private geometryToMySqlBinaryInAxisOrder reverseAxes (geometry: Geometry) : byte[] =
    let writer = Writer()
    writer.WriteInt32LE geometry.Srid
    writer.WriteBytes(geometryToWkbInAxisOrder reverseAxes geometry)
    writer.ToArray()

let geometryToMySqlBinary geometry = geometryToMySqlBinaryInAxisOrder false geometry

let private canonicalGeometrySqlBinary geometry =
    geometryToMySqlBinaryInAxisOrder (SpatialReferenceSystems.isGeographic geometry.Srid) geometry

/// SQL uses longitude first for geographic coordinates, independently of
/// the internal encoder used for persistence and public geometry values.
let internal geometryToSqlBinary geometry =
    match tryGeometrySqlEncoding geometry with
    | Some bytes -> Array.copy bytes
    | None -> canonicalGeometrySqlBinary geometry

let private decodeGeometryWkb allowNonFinitePoint (srid: int) (bytes: byte[]) =
    let mutable position = 0
    let mutable remainingElements = 1_000_000
    let mutable hasBigEndian = false

    let take count =
        if count < 0 || count > bytes.Length - position then
            None
        else
            let start = position
            position <- position + count
            Some(start, count)

    let readByte () = take 1 |> Option.map (fun (start, _) -> bytes.[start])

    let readInt32 littleEndian =
        take 4
        |> Option.map (fun (start, _) ->
            let span = ReadOnlySpan(bytes, start, 4)
            if littleEndian then BinaryPrimitives.ReadInt32LittleEndian span else BinaryPrimitives.ReadInt32BigEndian span)

    let readDouble littleEndian =
        take 8
        |> Option.map (fun (start, _) ->
            let span = ReadOnlySpan(bytes, start, 8)
            let bits = if littleEndian then BinaryPrimitives.ReadInt64LittleEndian span else BinaryPrimitives.ReadInt64BigEndian span
            BitConverter.Int64BitsToDouble bits)

    let finitePair (x, y) = Double.IsFinite x && Double.IsFinite y

    let rec readGeometry depth : GeometryShape option =
        match readByte () with
        | Some 0uy
        | Some 1uy as order ->
            let littleEndian = order = Some 1uy
            if not littleEndian then hasBigEndian <- true

            match readInt32 littleEndian with
            | Some typeCode when typeCode >= 1 && typeCode <= 7 ->
                let readPair () =
                    match readDouble littleEndian, readDouble littleEndian with
                    | Some x, Some y -> Some(x, y)
                    | _ -> None

                let readMany minimumBytes readOne =
                    match readInt32 littleEndian with
                    | Some count when
                        count >= 0
                        && count <= remainingElements
                        && (count = 0 || minimumBytes <= (bytes.Length - position) / count)
                        ->
                        remainingElements <- remainingElements - count

                        let rec loop remaining values =
                            if remaining = 0 then Some(List.rev values)
                            else readOne () |> Option.bind (fun value -> loop (remaining - 1) (value :: values))

                        loop count []
                    | _ -> None

                if depth > 64 then
                    None
                else
                    match typeCode with
                    | 1 ->
                        readPair ()
                        |> Option.bind (fun (x, y) ->
                            if finitePair (x, y) || (depth = 0 && allowNonFinitePoint) then Some(GPoint(x, y))
                            else None)
                    | 2 ->
                        readMany 16 readPair
                        |> Option.bind (fun points ->
                            if hasLineExtent points && points |> List.forall finitePair then Some(GLineString points)
                            else None)
                    | 3 ->
                        readMany 4 (fun () -> readMany 16 readPair)
                        |> Option.bind (fun rings ->
                            if not (List.isEmpty rings) && rings |> List.forall (fun ring -> isClosedRing ring && ring |> List.forall finitePair) then
                                Some(GPolygon rings)
                            else
                                None)
                    | 4 ->
                        readMany 5 (fun () -> readGeometry (depth + 1))
                        |> Option.bind (fun shapes ->
                            shapes
                            |> List.fold (fun points shape ->
                                match points, shape with
                                | Some values, GPoint(x, y) -> Some((x, y) :: values)
                                | _ -> None) (Some [])
                            |> Option.bind (fun points -> if List.isEmpty points then None else Some(GMultiPoint(List.rev points))))
                    | 5 ->
                        readMany 5 (fun () -> readGeometry (depth + 1))
                        |> Option.bind (fun shapes ->
                            shapes
                            |> List.fold (fun lines shape ->
                                match lines, shape with
                                | Some values, GLineString line -> Some(line :: values)
                                | _ -> None) (Some [])
                            |> Option.bind (fun lines ->
                                if List.isEmpty lines || lines |> List.exists (hasLineExtent >> not) then
                                    None
                                else
                                    Some(GMultiLineString(List.rev lines))))
                    | 6 ->
                        readMany 5 (fun () -> readGeometry (depth + 1))
                        |> Option.bind (fun shapes ->
                            shapes
                            |> List.fold (fun polygons shape ->
                                match polygons, shape with
                                | Some values, GPolygon polygon -> Some(polygon :: values)
                                | _ -> None) (Some [])
                            |> Option.bind (fun polygons ->
                                if
                                    List.isEmpty polygons
                                    || polygons
                                       |> List.exists (fun polygon ->
                                           List.isEmpty polygon || polygon |> List.exists (isClosedRing >> not))
                                then
                                    None
                                else
                                    Some(GMultiPolygon(List.rev polygons))))
                    | 7 ->
                        readMany 5 (fun () -> readGeometry (depth + 1))
                        |> Option.map (fun shapes ->
                            if List.isEmpty shapes then GEmpty
                            else shapes |> List.map (fun shape -> { Srid = srid; Shape = shape }) |> GGeometryCollection)
                    | _ -> None
            | _ -> None
        | _ -> None

    readGeometry 0
    |> Option.bind (fun shape ->
        if position = bytes.Length then Some(struct ({ Srid = srid; Shape = shape }, hasBigEndian)) else None)

let tryGeometryFromWkb srid bytes = decodeGeometryWkb false srid bytes |> Option.map (fun struct (geometry, _) -> geometry)

let internal tryGeometryFromMySqlBinaryWithByteOrder allowNonFinitePoint (bytes: byte[]) =
    if bytes.Length < 5 then
        None
    else
        let srid = BinaryPrimitives.ReadInt32LittleEndian(ReadOnlySpan(bytes, 0, 4))
        decodeGeometryWkb allowNonFinitePoint srid bytes.[4..]

let tryGeometryFromMySqlBinary bytes = tryGeometryFromMySqlBinaryWithByteOrder false bytes |> Option.map (fun struct (geometry, _) -> geometry)

let internal tryGeometryFromMySqlBinaryBeforePointValidation bytes =
    tryGeometryFromMySqlBinaryWithByteOrder true bytes |> Option.map (fun struct (geometry, _) -> geometry)

type GeometryBounds =
    { MinX: float
      MinY: float
      MaxX: float
      MaxY: float }

let rec private shapeCoordinates = function
    | GEmpty -> []
    | GPoint(x, y) -> [ x, y ]
    | GLineString points -> points
    | GPolygon rings -> List.collect id rings
    | GMultiPoint points -> points
    | GMultiLineString lines -> List.collect id lines
    | GMultiPolygon polygons -> polygons |> List.collect (List.collect id)
    | GGeometryCollection geometries -> geometries |> List.collect (fun geometry -> shapeCoordinates geometry.Shape)

let geometryConvexHullPlanar (geometry: Geometry) : Geometry =
    let cross (ax, ay) (bx, by) (cx, cy) = (bx - ax) * (cy - ay) - (by - ay) * (cx - ax)

    let half points =
        points
        |> List.fold
            (fun hull point ->
                let rec trim =
                    function
                    | latest :: previous :: rest when cross previous latest point <= 0.0 -> trim (previous :: rest)
                    | kept -> point :: kept

                trim hull)
            []
        |> List.rev

    let points = shapeCoordinates geometry.Shape |> List.distinct |> List.sort

    let shape =
        match points with
        | [] -> GEmpty
        | [ point ] -> GPoint point
        | _ ->
            let lower = half points
            let upper = half (List.rev points)
            let boundary = List.take (lower.Length - 1) lower @ List.take (upper.Length - 1) upper

            match boundary with
            | [ first; second ] -> GLineString [ first; second ]
            | first :: _ -> GPolygon [ boundary @ [ first ] ]
            | [] -> GEmpty

    { geometry with Shape = shape }

let geometryBounds (geometry: Geometry) : GeometryBounds option =
    match shapeCoordinates geometry.Shape with
    | [] -> None
    | (x, y) :: points ->
        let minX, minY, maxX, maxY =
            points
            |> List.fold (fun (minX, minY, maxX, maxY) (x, y) -> min minX x, min minY y, max maxX x, max maxY y) (x, y, x, y)

        Some { MinX = minX; MinY = minY; MaxX = maxX; MaxY = maxY }

let internal geometryShapeFromBounds bounds =
    let lower = bounds.MinX, bounds.MinY
    let upper = bounds.MaxX, bounds.MaxY
    if lower = upper then GPoint lower
    elif bounds.MinX = bounds.MaxX || bounds.MinY = bounds.MaxY then GLineString [ lower; upper ]
    else GPolygon [ [ lower; (bounds.MaxX, bounds.MinY); upper; (bounds.MinX, bounds.MaxY); lower ] ]

let geometryEnvelope (geometry: Geometry) : Geometry =
    let shape = geometryBounds geometry |> Option.map geometryShapeFromBounds |> Option.defaultValue GEmpty
    { geometry with Shape = shape }

let geometryPointBufferWithSegmentsPlanar segments (distance: float) (geometry: Geometry) : Geometry option =
    match geometry.Shape with
    | _ when segments < 3 || distance < 0.0 || not (Double.IsFinite distance) -> None
    | GPoint(x, y) when distance = 0.0 -> Some geometry
    | GPoint(x, y) ->
        let ring =
            [ 0 .. segments - 1 ]
            |> List.map (fun index ->
                Limits.checkQueryCancellation index
                let angle = float index * 2.0 * Math.PI / float segments
                x + distance * Math.Cos angle, y + distance * Math.Sin angle)

        if ring |> List.forall (fun (x, y) -> Double.IsFinite x && Double.IsFinite y) then
            Some { geometry with Shape = GPolygon [ ring @ [ List.head ring ] ] }
        else
            None
    | _ -> None

let geometryPointBufferPlanar distance geometry =
    geometryPointBufferWithSegmentsPlanar 32 distance geometry

let geometryPointSquareBufferPlanar (distance: float) (geometry: Geometry) : Geometry option =
    match geometry.Shape with
    | _ when distance < 0.0 || not (Double.IsFinite distance) -> None
    | GPoint _ when distance = 0.0 -> Some geometry
    | GPoint(x, y) ->
        let ring =
            [ (x - distance, y - distance)
              (x + distance, y - distance)
              (x + distance, y + distance)
              (x - distance, y + distance)
              (x - distance, y - distance) ]

        if ring |> List.forall (fun (x, y) -> Double.IsFinite x && Double.IsFinite y) then
            Some { geometry with Shape = GPolygon [ ring ] }
        else
            None
    | _ -> None

let private pointOnSegment (x, y) ((x1, y1), (x2, y2)) =
    let cross = (x - x1) * (y2 - y1) - (y - y1) * (x2 - x1)
    let within value lower upper = min lower upper <= value && value <= max lower upper
    cross = 0.0 && within x x1 x2 && within y y1 y2

let private segments points = points |> List.pairwise

let private euclidean x y = sqrt (x * x + y * y)

let private orientation (x1, y1) (x2, y2) (x3, y3) = (x2 - x1) * (y3 - y1) - (y2 - y1) * (x3 - x1)

let private segmentsIntersect ((a, b) as first) ((c, d) as second) =
    let abC = orientation a b c
    let abD = orientation a b d
    let cdA = orientation c d a
    let cdB = orientation c d b

    (abC = 0.0 && pointOnSegment c first)
    || (abD = 0.0 && pointOnSegment d first)
    || (cdA = 0.0 && pointOnSegment a second)
    || (cdB = 0.0 && pointOnSegment b second)
    || ((abC < 0.0) <> (abD < 0.0) && (cdA < 0.0) <> (cdB < 0.0))

let private segmentsProperlyCross (a, b) (c, d) =
    let abC = orientation a b c
    let abD = orientation a b d
    let cdA = orientation c d a
    let cdB = orientation c d b
    abC <> 0.0
    && abD <> 0.0
    && cdA <> 0.0
    && cdB <> 0.0
    && (abC < 0.0) <> (abD < 0.0)
    && (cdA < 0.0) <> (cdB < 0.0)

let private pointSegmentDistance (x, y) ((x1, y1), (x2, y2)) =
    let dx = x2 - x1
    let dy = y2 - y1
    let lengthSquared = dx * dx + dy * dy

    if lengthSquared = 0.0 then
        euclidean (x - x1) (y - y1)
    else
        let t = max 0.0 (min 1.0 (((x - x1) * dx + (y - y1) * dy) / lengthSquared))
        euclidean (x - (x1 + t * dx)) (y - (y1 + t * dy))

let private ringContains point ring =
    let edges = segments ring

    if edges |> List.exists (pointOnSegment point) then
        true
    else
        let x, y = point

        edges
        |> List.fold (fun inside ((x1, y1), (x2, y2)) ->
            if (y1 > y) <> (y2 > y) && x < (x2 - x1) * (y - y1) / (y2 - y1) + x1 then
                not inside
            else
                inside) false

let private polygonContains point = function
    | shell :: holes -> ringContains point shell && not (holes |> List.exists (ringContains point))
    | [] -> false

let rec private shapePolygons = function
    | GPolygon polygon -> [ polygon ]
    | GMultiPolygon polygons -> polygons
    | GGeometryCollection geometries -> geometries |> List.collect (fun geometry -> shapePolygons geometry.Shape)
    | _ -> []

let rec private shapeSegments = function
    | GLineString points -> segments points
    | GPolygon polygon -> polygon |> List.collect segments
    | GMultiLineString lines -> lines |> List.collect segments
    | GMultiPolygon polygons -> polygons |> List.collect (List.collect segments)
    | GGeometryCollection geometries -> geometries |> List.collect (fun geometry -> shapeSegments geometry.Shape)
    | _ -> []

let private doubleRelativeEpsilon = Math.BitIncrement(1.0) - 1.0

let internal sameCartesianPosition (x, y) (u, v) =
    let nearlyEqual left right =
        left = right || abs (left - right) <= doubleRelativeEpsilon * max 1.0 (max (abs left) (abs right))
    nearlyEqual x u && nearlyEqual y v

let internal lineHasDistinctPositions project = function
    | first :: rest ->
        let origin = project first
        rest |> List.exists (fun point -> not (sameCartesianPosition origin (project point)))
    | [] -> false

let internal geometryToNts (geometry: Geometry) =
    let value = NetTopologySuite.IO.WKBReader().Read(geometryToWkb geometry)
    value.SRID <- geometry.Srid
    value

let private finitePosition (x, y) = Double.IsFinite x && Double.IsFinite y

let private ringsForPlanarValidation rings =
    let normalize ring =
        let appendPoint previous point =
            match previous with
            | last :: _ when sameCartesianPosition last point -> previous
            | _ -> point :: previous

        // Collapse consecutive near-duplicates for the topology check and
        // use an exact closing coordinate for the planar validator.
        let reversed =
            if isClosedRing ring && List.forall finitePosition ring then List.fold appendPoint [] ring
            else []

        match reversed with
        | last :: rest when not rest.IsEmpty ->
            let first = List.last rest
            let vertices = if sameCartesianPosition first last then List.rev rest else List.rev (last :: rest)
            if vertices.Length >= 3 then Some(vertices @ [ first ]) else None
        | _ -> None

    if List.isEmpty rings then None
    else rings |> List.map normalize |> Fsdb.Collections.tryAllSome

let rec geometryIsValidPlanar (geometry: Geometry) =
    let validArea shape =
        shape
        |> Option.exists (fun shape -> (geometryToNts { geometry with Shape = shape }).IsValid)

    let validLine points = List.forall finitePosition points && lineHasDistinctPositions id points
    match geometry.Shape with
    | GEmpty -> true
    | GPoint(x, y) -> finitePosition (x, y)
    | GMultiPoint points -> not points.IsEmpty && List.forall finitePosition points
    | GLineString points -> validLine points
    | GMultiLineString lines -> not lines.IsEmpty && List.forall validLine lines
    | GPolygon rings -> ringsForPlanarValidation rings |> Option.map GPolygon |> validArea
    | GMultiPolygon polygons ->
        not polygons.IsEmpty
        && (polygons |> List.map ringsForPlanarValidation |> Fsdb.Collections.tryAllSome |> Option.map GMultiPolygon |> validArea)
    | GGeometryCollection geometries -> List.forall geometryIsValidPlanar geometries

let geometryDistancePlanar (first: Geometry) (second: Geometry) : float option =
    let firstPoints = shapeCoordinates first.Shape
    let secondPoints = shapeCoordinates second.Shape

    if List.isEmpty firstPoints || List.isEmpty secondPoints then
        None
    else
        let mutable work = 0

        let consumeWork () =
            if work >= Fsdb.Limits.maxGeometryDistanceComparisons then
                raise (
                    Fsdb.Diagnostics.EvaluationError(
                        1235,
                        "This version of MySQL doesn't yet support geometry distance computations beyond its resource limit"
                    )
                )

            Fsdb.Limits.checkQueryCancellation work
            work <- work + 1

        let withCancellation predicate =
            consumeWork ()
            predicate ()

        let ringContainsWithBudget point ring =
            let edges = segments ring

            if edges |> List.exists (fun edge -> withCancellation (fun () -> pointOnSegment point edge)) then
                true
            else
                let x, y = point

                edges
                |> List.fold
                    (fun inside ((x1, y1), (x2, y2)) ->
                        consumeWork ()

                        if (y1 > y) <> (y2 > y) && x < (x2 - x1) * (y - y1) / (y2 - y1) + x1 then
                            not inside
                        else
                            inside)
                    false

        let polygonContainsWithBudget point =
            function
            | shell :: holes ->
                ringContainsWithBudget point shell
                && not (holes |> List.exists (ringContainsWithBudget point))
            | [] -> false

        let firstSegments = shapeSegments first.Shape
        let secondSegments = shapeSegments second.Shape
        let firstPolygons = shapePolygons first.Shape
        let secondPolygons = shapePolygons second.Shape
        let firstInsideSecond = firstPoints |> List.exists (fun point -> secondPolygons |> List.exists (polygonContainsWithBudget point))
        let secondInsideFirst = secondPoints |> List.exists (fun point -> firstPolygons |> List.exists (polygonContainsWithBudget point))
        let pointTouchesSegment =
            (firstPoints |> List.exists (fun point -> secondSegments |> List.exists (fun segment -> withCancellation (fun () -> pointOnSegment point segment))))
            || (secondPoints |> List.exists (fun point -> firstSegments |> List.exists (fun segment -> withCancellation (fun () -> pointOnSegment point segment))))
        let intersects =
            firstSegments
            |> List.exists (fun firstSegment -> secondSegments |> List.exists (fun secondSegment -> withCancellation (fun () -> segmentsIntersect firstSegment secondSegment)))

        if firstInsideSecond || secondInsideFirst || pointTouchesSegment || intersects then
            Some 0.0
        else
            let mutable minimum = Double.PositiveInfinity

            let consider distance =
                consumeWork ()
                minimum <- min minimum distance

            for firstPoint in firstPoints do
                for secondPoint in secondPoints do
                    consider (euclidean (fst firstPoint - fst secondPoint) (snd firstPoint - snd secondPoint))

            for point in firstPoints do
                for segment in secondSegments do
                    consider (pointSegmentDistance point segment)

            for point in secondPoints do
                for segment in firstSegments do
                    consider (pointSegmentDistance point segment)

            Some minimum

let geometryIntersectsPlanar (first: Geometry) (second: Geometry) =
    geometryDistancePlanar first second |> Option.map ((=) 0.0)

type GeometryPointPosition =
    | Exterior
    | Boundary
    | Interior

let private pointInRing point ring =
    let edges = segments ring

    if edges |> List.exists (pointOnSegment point) then
        Boundary
    elif ringContains point ring then
        Interior
    else
        Exterior

let private pointInPolygon point = function
    | shell :: holes ->
        match pointInRing point shell with
        | Exterior -> Exterior
        | Boundary -> Boundary
        | Interior ->
            holes
            |> List.fold (fun position hole ->
                match position, pointInRing point hole with
                | Exterior, _ -> Exterior
                | _, Boundary -> Boundary
                | _, Interior -> Exterior
                | Interior, Exterior -> Interior
                | Boundary, Exterior -> Boundary) Interior
    | [] -> Exterior

let private pointInLine point points =
    if points |> segments |> List.exists (pointOnSegment point) then
        match points with
        | first :: _ when List.last points <> first && (point = first || point = List.last points) -> Boundary
        | _ -> Interior
    else
        Exterior

let private pointInMultiLine point lines =
    let positions = lines |> List.map (pointInLine point)

    if positions |> List.contains Interior then
        Interior
    elif positions |> List.contains Boundary then
        let endpointCount =
            lines
            |> List.sumBy (function
                | (first :: _ as line) when List.last line <> first ->
                    (if point = first then 1 else 0) + (if point = List.last line then 1 else 0)
                | _ -> 0)

        if endpointCount % 2 = 0 then Interior else Boundary
    else
        Exterior

let rec internal atomicShapes = function
    | GEmpty -> []
    | (GPoint _ | GLineString _ | GPolygon _) as shape -> [ shape ]
    | GMultiPoint points -> points |> List.map GPoint
    | GMultiLineString lines -> lines |> List.map GLineString
    | GMultiPolygon polygons -> polygons |> List.map GPolygon
    | GGeometryCollection geometries -> geometries |> List.collect (fun geometry -> atomicShapes geometry.Shape)

let private shapeDimension = function
    | GEmpty -> -1
    | GPoint _ -> 0
    | GLineString _ -> 1
    | GPolygon _ -> 2
    | _ -> failwith "atomic shapes have a dimension"

let rec private pointInShape point = function
    | GEmpty -> Exterior
    | GPoint(x, y) -> if point = (x, y) then Interior else Exterior
    | GLineString points -> pointInLine point points
    | GPolygon rings -> pointInPolygon point rings
    | GMultiPoint points -> if List.contains point points then Interior else Exterior
    | GMultiLineString lines -> pointInMultiLine point lines
    | GMultiPolygon polygons ->
        let positions = polygons |> List.map (pointInPolygon point)
        if positions |> List.contains Interior then Interior elif positions |> List.contains Boundary then Boundary else Exterior
    | GGeometryCollection geometries ->
        let members =
            geometries
            |> List.collect (fun geometry -> atomicShapes geometry.Shape)
            |> List.filter (fun shape -> pointInShape point shape <> Exterior)

        match members |> List.map shapeDimension with
        | [] -> Exterior
        | dimensions when List.max dimensions = 0 -> Interior
        | dimensions when List.max dimensions = 1 ->
            members
            |> List.choose (function
                | GLineString line -> Some line
                | _ -> None)
            |> pointInMultiLine point
        | _ ->
            members
            |> List.choose (function
                | GPolygon polygon -> Some polygon
                | _ -> None)
            |> List.map (pointInPolygon point)
            |> fun positions -> if positions |> List.contains Interior then Interior else Boundary

let geometryPointPositionPlanar point (geometry: Geometry) = pointInShape point geometry.Shape

let rec private pointInContainmentShape point = function
    | GGeometryCollection geometries ->
        let positions = geometries |> List.map (fun geometry -> pointInContainmentShape point geometry.Shape)
        if positions |> List.contains Interior then Interior elif positions |> List.contains Boundary then Boundary else Exterior
    | shape -> pointInShape point shape

let private interpolate ((x1, y1), (x2, y2)) t = x1 + (x2 - x1) * t, y1 + (y2 - y1) * t

let private segmentParameter point ((x1, y1), (x2, y2)) =
    let dx = x2 - x1
    let dy = y2 - y1
    if dx = 0.0 && dy = 0.0 then 0.0
    elif abs dx >= abs dy then (fst point - x1) / dx
    else (snd point - y1) / dy

let private segmentIntersectionParameters ((a, b) as first) ((c, d) as second) =
    let ax, ay = a
    let bx, by = b
    let cx, cy = c
    let dx, dy = d
    let rx, ry = bx - ax, by - ay
    let sx, sy = dx - cx, dy - cy
    let determinant = rx * sy - ry * sx
    let qpx, qpy = cx - ax, cy - ay

    if determinant <> 0.0 then
        let t = (qpx * sy - qpy * sx) / determinant
        let u = (qpx * ry - qpy * rx) / determinant
        if 0.0 <= t && t <= 1.0 && 0.0 <= u && u <= 1.0 then [ t ] else []
    elif qpx * ry - qpy * rx = 0.0 then
        [ c; d ]
        |> List.filter (fun point -> pointOnSegment point first)
        |> List.map (fun point -> segmentParameter point first)
    else
        []

let private segmentSamples segment boundaries =
    let parameters =
        boundaries
        |> List.collect (segmentIntersectionParameters segment)
        |> List.append [ 0.0; 1.0 ]
        |> List.distinct
        |> List.sort

    let intervals =
        parameters
        |> List.pairwise
        |> List.choose (fun (first, second) -> if first < second then Some((first + second) / 2.0) else None)

    (parameters @ intervals) |> List.map (interpolate segment)

let rec private polygonInteriorSamples = function
    | shell :: holes ->
        shell
        |> segments
        |> List.choose (fun ((x1, y1), (x2, y2)) ->
            let dx = x2 - x1
            let dy = y2 - y1
            let length = sqrt (dx * dx + dy * dy)

            if length = 0.0 then
                None
            else
                let midpoint = (x1 + x2) / 2.0, (y1 + y2) / 2.0
                let distance = length * 1e-9
                let left = fst midpoint - dy / length * distance, snd midpoint + dx / length * distance
                let right = fst midpoint + dy / length * distance, snd midpoint - dx / length * distance

                [ left; right ]
                |> List.tryFind (fun point ->
                    match pointInPolygon point (shell :: holes) with
                    | Interior -> true
                    | _ -> false))
    | [] -> []

let rec private shapeInteriorSamples = function
    | GEmpty -> []
    | GPoint(x, y) -> [ x, y ]
    | GLineString points ->
        points
        |> segments
        |> List.map (fun segment -> interpolate segment 0.5)
    | GPolygon rings -> polygonInteriorSamples rings
    | GMultiPoint points -> points
    | GMultiLineString lines -> lines |> List.collect (segments >> List.map (fun segment -> interpolate segment 0.5))
    | GMultiPolygon polygons -> polygons |> List.collect polygonInteriorSamples
    | GGeometryCollection geometries ->
        geometries
        |> List.collect (fun geometry -> shapeInteriorSamples geometry.Shape)
        |> List.filter (fun point -> pointInShape point (GGeometryCollection geometries) = Interior)

let private geometryContainsAllPoints (first: Geometry) (second: Geometry) =
    let boundaries = shapeSegments first.Shape

    shapeCoordinates second.Shape
    |> List.forall (fun point -> pointInContainmentShape point first.Shape <> Exterior)
    && shapeSegments second.Shape
       |> List.forall (fun segment ->
           segmentSamples segment boundaries
           |> List.forall (fun point -> pointInContainmentShape point first.Shape <> Exterior))

let geometryContainsPlanar (first: Geometry) (second: Geometry) =
    if List.isEmpty (shapeCoordinates first.Shape) || List.isEmpty (shapeCoordinates second.Shape) then
        None
    else
        let containsSecond = geometryContainsAllPoints first second
        let secondReachesInterior =
            shapeInteriorSamples second.Shape
            |> List.exists (fun point -> pointInContainmentShape point first.Shape = Interior)

        let coversFirstHole =
            shapePolygons first.Shape
            |> List.collect (function
                | _ :: holes -> holes |> List.collect (fun hole -> polygonInteriorSamples [ hole ])
                | [] -> [])
            |> List.exists (fun point -> pointInContainmentShape point second.Shape = Interior)

        Some(containsSecond && secondReachesInterior && not coversFirstHole)

let geometryEqualsPlanar first second =
    match geometryContainsPlanar first second, geometryContainsPlanar second first with
    | Some firstContains, Some secondContains -> Some(firstContains && secondContains)
    | _ -> None

let private interiorIntersects first second =
    let firstBoundaries = shapeSegments first.Shape
    let secondBoundaries = shapeSegments second.Shape

    let lineInteriorIntersects =
        shapeSegments first.Shape
        |> List.exists (fun segment ->
            segmentSamples segment secondBoundaries
            |> List.exists (fun point ->
                geometryPointPositionPlanar point first = Interior
                && geometryPointPositionPlanar point second = Interior))

    let sampleIntersects samples geometry =
        samples
        |> List.exists (fun point -> geometryPointPositionPlanar point geometry = Interior)

    let polygonBoundariesCross =
        shapePolygons first.Shape
        |> List.collect (List.collect segments)
        |> List.exists (fun firstSegment ->
            shapePolygons second.Shape
            |> List.collect (List.collect segments)
            |> List.exists (segmentsProperlyCross firstSegment))

    polygonBoundariesCross
    || lineInteriorIntersects
    || (shapeSegments second.Shape
        |> List.exists (fun segment ->
            segmentSamples segment firstBoundaries
            |> List.exists (fun point ->
                geometryPointPositionPlanar point first = Interior
                && geometryPointPositionPlanar point second = Interior)))
    || sampleIntersects (shapeInteriorSamples first.Shape) second
    || sampleIntersects (shapeInteriorSamples second.Shape) first

let geometryTouchesPlanar first second =
    let pointOnly shape =
        match atomicShapes shape with
        | [] -> false
        | shapes -> shapes |> List.forall (shapeDimension >> (=) 0)

    if pointOnly first.Shape && pointOnly second.Shape then
        None
    else
        match geometryIntersectsPlanar first second with
        | None -> None
        | Some false -> Some false
        | Some true -> Some(not (interiorIntersects first second))

type Value =
    | VNull
    | VInt of int64
    /// MySQL's `BIGINT UNSIGNED` domain, whose top half (2^63 .. 2^64-1)
    /// has no `int64` representation — `CAST(-1 AS UNSIGNED)` is
    /// 18446744073709551615, not -1. Only 64-bit unsigned needs its own
    /// case: every narrower unsigned type (`INT UNSIGNED`'s 4294967295 and
    /// down) fits `VInt` exactly.
    | VUInt of uint64
    | VBit of width: int * value: uint64
    | VDouble of float
    | VDecimal of decimal
    | VString of string
    /// A foreign-key cascade may write an ENUM storage ordinal absent from
    /// the child's declaration. It displays as empty text but remains numeric.
    | VEnumOrdinal of uint64
    /// Text bytes that cannot round-trip through the declared character set.
    | VEncodedString of charset: string * bytes: byte[]
    | VBytes of byte[]
    /// Bare bit/hex bytes retain a numeric interpretation until materialized.
    | VBinaryLiteral of byte[]
    | VDate of DateOnly
    | VDateTime of DateTime
    /// A TIMESTAMP column's UTC storage instant. Executor converts it to the
    /// session's local wall clock before expression evaluation or rendering.
    | VTimestamp of DateTime
    | VTime of TimeValue
    | VZeroDate of ZeroDate
    | VZeroDateTime of ZeroDateTime
    /// Raw JSON text.
    | VJson of string
    | VGeometry of Geometry

// Result definitions and COM_STMT_EXECUTE parameters share these ids. Their
// build-order position keeps the encoder and decoder on one definition.
// https://dev.mysql.com/doc/dev/mysql-server/latest/page_protocol_basic_dt_types.html
let TypeTiny = 0x01uy
let TypeShort = 0x02uy
let TypeLong = 0x03uy
let TypeFloat = 0x04uy
let TypeDouble = 0x05uy
let TypeNull = 0x06uy
let TypeTimestamp = 0x07uy
let TypeLongLong = 0x08uy
let TypeInt24 = 0x09uy
let TypeDate = 0x0auy
let TypeTime = 0x0buy
let TypeDateTime = 0x0cuy
let TypeYear = 0x0duy
let TypeVarchar = 0x0fuy
let TypeBit = 0x10uy
let TypeJson = 0xf5uy
let TypeNewDecimal = 0xf6uy
let TypeMediumBlob = 0xfauy
let TypeBlob = 0xfcuy
let TypeVarString = 0xfduy
let TypeString = 0xfeuy
let TypeGeometry = 0xffuy

let NotNullFlag = 0x0001us
let PrimaryKeyFlag = 0x0002us
let UniqueKeyFlag = 0x0004us
let MultipleKeyFlag = 0x0008us
let BlobFlag = 0x0010us
let UnsignedFlag = 0x0020us
let ZeroFillFlag = 0x0040us
let BinaryFlag = 0x0080us
let EnumFlag = 0x0100us
let AutoIncrementFlag = 0x0200us
let TimestampFlag = 0x0400us
let SetFlag = 0x0800us
let NoDefaultValueFlag = 0x1000us
let OnUpdateNowFlag = 0x2000us
let PartKeyFlag = 0x4000us
let NumFlag = 0x8000us

type ColumnOrigin =
    { Schema: string
      Table: string
      OriginalTable: string
      OriginalName: string }

/// The result-column metadata consumed by both the definition packet and
/// binary-row encoder. Keeping these fields together prevents the encoder
/// from disagreeing with the type and flags advertised to the client.
type ColumnMetadata =
    { TypeId: byte
      ColumnLength: uint32
      Flags: uint16
      Decimals: byte
      CollationId: uint16 option
      Origin: ColumnOrigin option }

let internal hasMetadataFlag flag metadata =
    metadata.Flags &&& flag <> 0us

let internal carriesRawBytes metadata =
    match metadata.TypeId with
    | typeId when typeId = TypeBit || typeId = TypeGeometry -> true
    | typeId when
        typeId = TypeString
        || typeId = TypeVarchar
        || typeId = TypeVarString
        || typeId = TypeBlob ->
        hasMetadataFlag BinaryFlag metadata
        && (metadata.CollationId |> Option.forall ((=) Fsdb.Collation.binaryId))
    | _ -> false

let columnMetadata typeId =
    { TypeId = typeId
      ColumnLength = 0u
      Flags = 0us
      Decimals = 0uy
      CollationId = None
      Origin = None }

let bitBytes (width: int) (value: uint64) : byte[] =
    let byteCount = (width + 7) / 8
    let bytes = Array.zeroCreate<byte> byteCount

    for index in 0 .. byteCount - 1 do
        let shift = (byteCount - index - 1) * 8
        bytes.[index] <- byte (value >>> shift)

    bytes

let bitValue (bytes: byte[]) : uint64 option =
    if bytes.Length > 8 then
        None
    else
        bytes
        |> Array.fold (fun value next -> (value <<< 8) ||| uint64 next) 0UL
        |> Some

let encodedString charset bytes =
    let charset = Charset.canonicalName charset
    let text = Charset.decodeBytes charset bytes
    if Charset.encode charset text = bytes && Charset.textPreservesCharacterCount charset bytes text then
        VString text
    else VEncodedString(charset, bytes)

/// Numeric literal conversion retains the low 64 bits, including wider literals.
let binaryLiteralNumber (bytes: byte[]) =
    bytes |> Array.fold (fun value next -> (value <<< 8) ||| uint64 next) 0UL

/// Materialized bytes no longer carry a literal's numeric interpretation.
let materialize = function
    | VBinaryLiteral bytes -> VBytes bytes
    | value -> value

let tryRawBytes =
    function
    | VBit(width, value) -> Some(bitBytes width value)
    | VBinaryLiteral bytes
    | VBytes bytes -> Some bytes
    | _ -> None

/// MySQL uses lowercase, unpadded exponents without a positive sign, unlike
/// .NET's otherwise-compatible shortest-round-trip floating-point text.
let private normalizeExponent (s: string) =
    match s.IndexOf 'E' with
    | -1 -> s
    | i ->
        let mantissa = s.Substring(0, i)
        let exp = s.Substring(i + 1)

        let sign, digits =
            if exp.StartsWith "-" then "-", exp.Substring(1) else "", exp.TrimStart '+'

        let digits =
            match digits.TrimStart '0' with
            | "" -> "0"
            | d -> d

        mantissa + "e" + sign + digits

/// MySQL writes the shortest round-trip digits in positional form from 1e-15
/// up to 1e15, and with an exponent outside that range.
let private formatDouble (value: float) =
    let magnitude = abs value
    if not (Double.IsFinite value) || magnitude = 0.0 then
        value.ToString(CultureInfo.InvariantCulture)
    elif magnitude >= 1e-15 && magnitude < 1e15 then
        let text = value.ToString("R", CultureInfo.InvariantCulture)
        match text.IndexOf 'E' with
        | -1 -> text
        | exponentAt ->
            let mantissa = text.Substring(0, exponentAt)
            let exponent = Int32.Parse(text.Substring(exponentAt + 1), CultureInfo.InvariantCulture)
            let sign, digits = if mantissa.StartsWith "-" then "-", mantissa.Substring 1 else "", mantissa
            sign + "0." + String('0', -exponent - 1) + digits.Replace(".", "")
    else
        let text = value.ToString("R", CultureInfo.InvariantCulture)
        if text.Contains 'E' then normalizeExponent text
        else
            // 1e15 up to 1e16 still prints positionally in .NET.
            let sign, digits = if text.StartsWith "-" then "-", text.Substring 1 else "", text
            let whole = digits.Split('.').[0]
            let significant = digits.Replace(".", "").TrimEnd '0'
            let fraction = if significant.Length > 1 then "." + significant.Substring 1 else ""
            sprintf "%s%c%se%d" sign significant.[0] fraction (whole.Length - 1)

/// MySQL converts the shortest round-trip digits. A direct CLR cast
/// rounds to 15 significant digits and can merge neighboring keys.
let internal tryDecimalFromDouble (value: float) =
    let text = value.ToString("R", CultureInfo.InvariantCulture)
    match Decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture) with
    | true, number -> Some number
    | _ -> None

let internal tryDecimalMaximum precision scale =
    // Exact maxima above 28 digits need a wider decimal representation.
    if precision > 28 then None
    else Some(pown 10m (precision - scale) - 1m / pown 10m scale)

/// Fixed-scale DOUBLE text stops at the shortest round-trip digits before
/// padding zeros. Round the binary value only when those digits exceed scale.
let formatDoubleWithScale scale (value: float) =
    let text = value.ToString("R", CultureInfo.InvariantCulture)
    let exponentAt = text.IndexOf 'E'
    let mantissa, exponent =
        if exponentAt < 0 then text, 0
        else text.Substring(0, exponentAt), Int32.Parse(text.Substring(exponentAt + 1), CultureInfo.InvariantCulture)
    let sign, magnitude =
        if mantissa.StartsWith "-" then "-", mantissa.Substring(1) else "", mantissa
    let point = magnitude.IndexOf '.'
    let wholeDigits = (if point < 0 then magnitude.Length else point) + exponent
    let digits = magnitude.Replace(".", "")
    if not (Double.IsFinite value) || digits.Length - wholeDigits > scale then
        value.ToString("F" + string scale, CultureInfo.InvariantCulture)
    else
        let whole, fraction =
            if wholeDigits <= 0 then "0", String('0', -wholeDigits) + digits
            elif wholeDigits >= digits.Length then digits.PadRight(wholeDigits, '0'), ""
            else digits.Substring(0, wholeDigits), digits.Substring(wholeDigits)
        sign + whole + (if scale = 0 then "" else "." + fraction.PadRight(scale, '0'))

let formatFloat (value: float32) =
    value.ToString(CultureInfo.InvariantCulture) |> normalizeExponent

/// Renders a value the way the text resultset protocol does: NULL becomes
/// the lenenc-null marker (`None`), everything else its textual form.
let toText (v: Value) : string option =
    match v with
    | VNull -> None
    | VInt i -> Some(string i)
    | VUInt u -> Some(string u)
    | VBit(width, value) -> Some(Text.Encoding.Latin1.GetString(bitBytes width value))
    // .NET Core's default double ToString is already the shortest
    // round-trippable representation (no "0.1000000000000001" noise); only
    // the exponent's shape needs reworking to match MySQL's rendering.
    | VDouble d -> Some(formatDouble d)
    | VDecimal d -> Some(d.ToString(CultureInfo.InvariantCulture))
    | VString s -> Some s
    | VEnumOrdinal _ -> Some ""
    | VEncodedString(charset, bytes) -> Some(Charset.decodeBytes charset bytes)
    | VBinaryLiteral b
    | VBytes b -> Some(Text.Encoding.Latin1.GetString b)
    | VDate d -> Some(d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
    | VDateTime dt
    | VTimestamp dt ->
        // Render sub-second precision (MySQL DATETIME(6)) as exactly six
        // fractional digits when present, none when the value lands on a whole
        // second. Ticks are 100 ns, so the sub-second remainder / 10 is
        // microseconds. The binary protocol encoder keys off this rendering:
        // it only emits its 11-byte, microsecond-bearing form when the
        // rendered string carries the fraction.
        // Current-time sources (`NOW()`, `DEFAULT CURRENT_TIMESTAMP`)
        // truncate to whole seconds so they don't sprout a fraction MySQL's
        // precision-0 NOW() never shows.
        let micros = (dt.Ticks % TimeSpan.TicksPerSecond) / 10L
        let baseStr = dt.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
        Some(if micros = 0L then baseStr else sprintf "%s.%06d" baseStr micros)
    | VTime value -> Some(formatTimeValue value)
    | VZeroDate d -> Some(formatZeroDate d)
    | VZeroDateTime dt -> Some(formatZeroDateTime dt)
    | VJson j -> Some j
    | VGeometry geometry ->
        let bytes = tryGeometrySqlEncoding geometry |> Option.defaultWith (fun () -> geometryToMySqlBinary geometry)
        Some(Text.Encoding.Latin1.GetString bytes)

/// Renders a value at a declared fractional-seconds precision (fsp 0-6),
/// for a column whose schema says `DATETIME(fsp)`/`TIMESTAMP(fsp)` — exactly
/// `fsp` fractional digits, trailing zeros included, so a `DATETIME(6)` on an
/// exact second shows `.000000` and a `DATETIME(0)` shows none (where the
/// bare `VDateTime` alone, via `toText`, can't say how many digits the column
/// wants). The stored value is already rounded to `fsp` at coercion
/// (`Storage.coerceValue`), so the top `fsp` micro-digits are exact — this
/// only chooses how many to show. Other values fall through to `toText`.
let toTextFsp (fsp: int) (v: Value) : string option =
    match v with
    | VDateTime dt
    | VTimestamp dt ->
        let baseStr = dt.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)

        if fsp <= 0 then
            Some baseStr
        else
            let micros = (dt.Ticks % TimeSpan.TicksPerSecond) / 10L
            Some(sprintf "%s.%s" baseStr ((sprintf "%06d" micros).Substring(0, min fsp 6)))
    | VZeroDateTime dt -> Some(formatZeroDateTimeFsp fsp dt)
    | VTime value -> Some(formatTimeValueFsp fsp value)
    | _ -> toText v

/// A round-trippable tagged-text encoding of a `Value` — `ofWire (toWire v) = v`
/// for every case. Binary persistence uses `encodeValue`; this survives as the
/// human-readable, one-line ASCII form the torture harness hashes rows with
/// (`Harness.rowHash`) and `ValueTests` pins. Strings/bytes/JSON are
/// base64-encoded so the result is safe regardless of what delimiters the
/// caller puts around it.
let toWire (v: Value) : string =
    let b64 (s: string) = Convert.ToBase64String(Text.Encoding.UTF8.GetBytes s)

    match v with
    | VNull -> "N"
    | VInt i -> "I" + string i
    | VUInt u -> "U" + string u
    | VBit(width, value) -> sprintf "Q%d:%s" width (Convert.ToBase64String(bitBytes width value))
    | VDouble d -> "D" + d.ToString("R", CultureInfo.InvariantCulture)
    | VDecimal d -> "M" + d.ToString(CultureInfo.InvariantCulture)
    | VString s -> "S" + b64 s
    | VEnumOrdinal ordinal -> "R" + string ordinal
    | VEncodedString(charset, bytes) -> "E" + b64 charset + ":" + Convert.ToBase64String bytes
    | VBinaryLiteral b -> "L" + Convert.ToBase64String b
    | VBytes b -> "B" + Convert.ToBase64String b
    | VDate d -> "T" + d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
    // "O" (round-trip) format, not `toText`'s display format — keeps
    // sub-second precision.
    | VDateTime dt -> "V" + dt.ToString("O", CultureInfo.InvariantCulture)
    | VTimestamp dt -> "P" + dt.ToString("O", CultureInfo.InvariantCulture)
    | VTime value -> "H" + string (timeTicks value)
    | VZeroDate d -> "Z" + formatZeroDate d
    | VZeroDateTime dt -> "W" + formatZeroDateTime dt
    | VJson j -> "J" + b64 j
    | VGeometry geometry -> "G" + Convert.ToBase64String(geometryToMySqlBinary geometry)

/// Inverse of `toWire`. Throws on malformed input rather than coercing.
let ofWire (s: string) : Value =
    let unb64 (payload: string) = Text.Encoding.UTF8.GetString(Convert.FromBase64String payload)

    if s = "N" then
        VNull
    else
        let payload = s.Substring(1)

        match s.[0] with
        | 'I' -> VInt(Int64.Parse(payload, CultureInfo.InvariantCulture))
        | 'U' -> VUInt(UInt64.Parse(payload, CultureInfo.InvariantCulture))
        | 'D' -> VDouble(Double.Parse(payload, NumberStyles.Float, CultureInfo.InvariantCulture))
        | 'M' -> VDecimal(Decimal.Parse(payload, CultureInfo.InvariantCulture))
        | 'Q' ->
            match payload.IndexOf ':' with
            | index when index > 0 ->
                let width = Int32.Parse(payload.Substring(0, index), CultureInfo.InvariantCulture)
                let bytes = Convert.FromBase64String(payload.Substring(index + 1))

                match bitValue bytes with
                | Some value -> VBit(width, value)
                | None -> failwithf "Value.ofWire: invalid bit payload %s" payload
            | _ -> failwithf "Value.ofWire: invalid bit payload %s" payload
        | 'S' -> VString(unb64 payload)
        | 'R' -> VEnumOrdinal(UInt64.Parse(payload, CultureInfo.InvariantCulture))
        | 'E' ->
            match payload.Split(':', 2) with
            | [| charset; bytes |] -> VEncodedString(unb64 charset, Convert.FromBase64String bytes)
            | _ -> failwith "Value.ofWire: invalid encoded string"
        | 'L' -> VBinaryLiteral(Convert.FromBase64String payload)
        | 'B' -> VBytes(Convert.FromBase64String payload)
        | 'T' -> VDate(DateOnly.Parse(payload, CultureInfo.InvariantCulture))
        | 'V' -> VDateTime(DateTime.Parse(payload, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind))
        | 'P' ->
            DateTime.Parse(payload, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToUniversalTime()
            |> VTimestamp
        | 'H' ->
            payload
            |> Int64.Parse
            |> tryTimeValue
            |> Option.map VTime
            |> Option.defaultWith (fun () -> failwithf "Value.ofWire: invalid time %s" payload)
        | 'Z' -> tryParseDateComponents payload |> Option.map VZeroDate |> Option.defaultWith (fun () -> failwithf "Value.ofWire: invalid date components %s" payload)
        | 'W' -> tryParseDateTimeComponents payload |> Option.map VZeroDateTime |> Option.defaultWith (fun () -> failwithf "Value.ofWire: invalid datetime components %s" payload)
        | 'J' -> VJson(unb64 payload)
        | 'G' ->
            let bytes = Convert.FromBase64String payload

            match tryGeometryFromMySqlBinaryBeforePointValidation bytes with
            | Some geometry -> VGeometry geometry
            | None -> failwith "Value.ofWire: invalid geometry payload"
        | tag -> failwithf "Value.ofWire: unknown tag '%c' in %s" tag s

/// Binary encoding of a `Value`, mirroring `toWire`'s tag scheme but
/// length-prefixed rather than base64-encoded — `decodeValue (encodeValue v) = v`
/// for every case. The WAL and the snapshot both use this; `toWire` stays as
/// the human-readable tagged-text rendering (round-trip-tested in `ValueTests`).
let encodeValue (w: Writer) (v: Value) : unit =
    match v with
    | VNull -> w.WriteByte 0x00uy
    | VInt i ->
        w.WriteByte 0x01uy
        w.WriteInt64LE i
    // Same eight bytes as `VInt`, a distinct tag: the payload's *signedness*
    // is what the tag carries, and reinterpreting the bit pattern on the way
    // back is exact for the whole 64-bit range.
    | VUInt u ->
        w.WriteByte 0x09uy
        w.WriteInt64LE(int64 u)
    | VBit(width, value) ->
        w.WriteByte 0x0duy
        w.WriteInt32LE width
        w.WriteInt64LE(int64 value)
    | VDouble d ->
        w.WriteByte 0x02uy
        w.WriteDoubleLE d
    | VDecimal d ->
        w.WriteByte 0x03uy
        let bits = Decimal.GetBits d
        for i in 0..3 do
            w.WriteInt32LE bits.[i]
    | VEncodedString(charset, bytes) ->
        w.WriteByte 0x11uy
        w.WriteLenEncString charset
        w.WriteLenEncBytes bytes
    | VString s ->
        w.WriteByte 0x04uy
        w.WriteLenEncString s
    | VEnumOrdinal ordinal ->
        w.WriteByte 0x12uy
        w.WriteInt64LE(int64 ordinal)
    | VBinaryLiteral b ->
        w.WriteByte 0x10uy
        w.WriteLenEncBytes b
    | VBytes b ->
        w.WriteByte 0x05uy
        w.WriteLenEncBytes b
    | VDate d ->
        w.WriteByte 0x06uy
        w.WriteInt32LE d.DayNumber
    | VDateTime dt ->
        w.WriteByte 0x07uy
        w.WriteInt64LE dt.Ticks
        w.WriteByte(byte (int dt.Kind))
    | VTimestamp dt ->
        w.WriteByte 0x0fuy
        w.WriteInt64LE dt.Ticks
    | VTime value ->
        w.WriteByte 0x0euy
        w.WriteInt64LE(timeTicks value)
    | VZeroDate d ->
        let year, month, day = zeroDateParts d
        w.WriteByte 0x0buy
        w.WriteInt32LE year
        w.WriteInt32LE month
        w.WriteInt32LE day
    | VZeroDateTime dt ->
        let date, hour, minute, second, microseconds = zeroDateTimeParts dt
        let year, month, day = zeroDateParts date
        w.WriteByte 0x0cuy
        w.WriteInt32LE year
        w.WriteInt32LE month
        w.WriteInt32LE day
        w.WriteInt32LE hour
        w.WriteInt32LE minute
        w.WriteInt32LE second
        w.WriteInt32LE microseconds
    | VJson j ->
        w.WriteByte 0x08uy
        w.WriteLenEncString j
    | VGeometry geometry ->
        w.WriteByte 0x0Auy
        w.WriteLenEncBytes(geometryToMySqlBinary geometry)

/// Inverse of `encodeValue`. Throws on malformed input, same contract as
/// `ofWire`.
let decodeValue (r: #IReader) : Value =
    match r.ReadByte() with
    | 0x00uy -> VNull
    | 0x01uy -> VInt(r.ReadInt64LE())
    | 0x09uy -> VUInt(uint64 (r.ReadInt64LE()))
    | 0x0duy -> VBit(r.ReadInt32LE(), uint64 (r.ReadInt64LE()))
    | 0x02uy -> VDouble(BitConverter.Int64BitsToDouble(r.ReadInt64LE()))
    | 0x03uy ->
        let bits = [| for _ in 0..3 -> r.ReadInt32LE() |]
        VDecimal(new decimal (bits))
    | 0x11uy ->
        let charset = r.ReadLenEncString() |> Option.defaultValue ""
        let bytes = r.ReadLenEncInt() |> Option.map (int >> r.ReadBytes) |> Option.defaultValue [||]
        VEncodedString(charset, bytes)
    | 0x04uy -> VString(r.ReadLenEncString() |> Option.defaultValue "")
    | 0x12uy -> VEnumOrdinal(uint64 (r.ReadInt64LE()))
    | 0x05uy ->
        r.ReadLenEncInt()
        |> Option.map (fun n -> r.ReadBytes(int n))
        |> Option.defaultValue [||]
        |> VBytes
    | 0x10uy ->
        r.ReadLenEncInt()
        |> Option.map (fun n -> r.ReadBytes(int n))
        |> Option.defaultValue [||]
        |> VBinaryLiteral
    | 0x06uy -> VDate(DateOnly.FromDayNumber(r.ReadInt32LE()))
    | 0x07uy ->
        let ticks = r.ReadInt64LE()

        let kind =
            match r.ReadByte() with
            | 0uy -> DateTimeKind.Unspecified
            | 1uy -> DateTimeKind.Utc
            | _ -> DateTimeKind.Local

        VDateTime(new DateTime(ticks, kind))
    | 0x0fuy -> VTimestamp(new DateTime(r.ReadInt64LE(), DateTimeKind.Utc))
    | 0x08uy -> VJson(r.ReadLenEncString() |> Option.defaultValue "")
    | 0x0euy ->
        r.ReadInt64LE()
        |> tryTimeValue
        |> Option.map VTime
        |> Option.defaultWith (fun () -> failwith "Value.decodeValue: invalid time")
    | 0x0Auy ->
        let bytes =
            r.ReadLenEncInt()
            |> Option.map (fun length -> r.ReadBytes(int length))
            |> Option.defaultValue [||]

        // SQL can store a point with an infinite coordinate produced by a
        // spatial operation. Recover the stored value as it was published.
        match tryGeometryFromMySqlBinaryBeforePointValidation bytes with
        | Some geometry -> VGeometry geometry
        | None -> failwith "Value.decodeValue: invalid geometry payload"
    | 0x0buy ->
        let year, month, day = r.ReadInt32LE(), r.ReadInt32LE(), r.ReadInt32LE()
        tryDateComponents year month day |> Option.map VZeroDate |> Option.defaultWith (fun () -> failwith "Value.decodeValue: invalid date components")
    | 0x0cuy ->
        let year, month, day = r.ReadInt32LE(), r.ReadInt32LE(), r.ReadInt32LE()
        let hour, minute, second, microseconds = r.ReadInt32LE(), r.ReadInt32LE(), r.ReadInt32LE(), r.ReadInt32LE()
        tryDateComponents year month day
        |> Option.bind (fun date -> tryZeroDateTime date hour minute second microseconds)
        |> Option.map VZeroDateTime
        |> Option.defaultWith (fun () -> failwith "Value.decodeValue: invalid datetime components")
    | tag -> failwithf "Value.decodeValue: unknown tag 0x%02x" tag

/// The MySQL wire type this value's runtime shape reports as, so a
/// resultset's column definition can match the value instead of a blanket
/// VAR_STRING.
/// PHP mysqlnd uses this byte to convert text-protocol LONGLONG, DOUBLE,
/// DATE, and DATETIME columns to their corresponding native values.
let mysqlMetadataOf (v: Value) : ColumnMetadata =
    match v with
    // No data to type; NULL round-trips the same regardless of the
    // declared column type, so the caller's fallback (typically
    // VAR_STRING) is as good as anything else here.
    | VNull -> columnMetadata TypeVarString
    | VInt _ -> columnMetadata TypeLongLong
    | VUInt _ -> { columnMetadata TypeLongLong with Flags = UnsignedFlag }
    | VBit(width, _) -> { columnMetadata TypeBit with ColumnLength = uint32 width; Flags = UnsignedFlag }
    | VDouble _ -> columnMetadata TypeDouble
    | VDecimal _ -> columnMetadata TypeNewDecimal
    | VString _ | VEnumOrdinal _ | VEncodedString _ -> columnMetadata TypeVarString
    | VJson _ -> { columnMetadata TypeJson with Flags = BinaryFlag }
    | VGeometry _ -> { columnMetadata TypeGeometry with Flags = BlobFlag ||| BinaryFlag }
    | VBinaryLiteral _
    | VBytes _ -> { columnMetadata TypeBlob with Flags = BlobFlag ||| BinaryFlag }
    | VDate _ -> columnMetadata TypeDate
    | VDateTime _ -> columnMetadata TypeDateTime
    | VTimestamp _ -> columnMetadata TypeTimestamp
    | VTime _ -> { columnMetadata TypeTime with Flags = BinaryFlag }
    | VZeroDate _ -> columnMetadata TypeDate
    | VZeroDateTime _ -> columnMetadata TypeDateTime

let mysqlTypeOf (v: Value) : byte = (mysqlMetadataOf v).TypeId

/// Matches the leading numeric prefix of a string the way MySQL's
/// string-to-number cast does (`'12abc' + 0` = 12, `'abc' + 0` = 0),
/// scanning as much of an optionally-signed float as it can rather than
/// requiring the whole string to be numeric.
let private leadingNumeric =
    Regex(@"^\s*[-+]?(\d+\.\d*|\.\d+|\d+)([eE][-+]?\d+)?")

let internal tryLeadingDouble (s: string) =
    let m = leadingNumeric.Match s
    if m.Success then
        match Double.TryParse(m.Value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture) with
        | true, d when Double.IsPositiveInfinity d -> Some(Double.MaxValue, m.Length, true)
        | true, d when Double.IsNegativeInfinity d -> Some(-Double.MaxValue, m.Length, true)
        | true, d -> Some(d, m.Length, false)
        | false, _ -> None
    else
        None

let coerceLeadingDouble (s: string) : float * bool =
    match tryLeadingDouble s with
    | Some(number, consumed, overflow) ->
        number, (overflow || not (String.IsNullOrWhiteSpace(s.Substring consumed)))
    | None -> 0.0, not (String.IsNullOrWhiteSpace s)

let tryLeadingDecimal (text: string) =
    let matched = leadingNumeric.Match text
    if matched.Success then
        match Decimal.TryParse(matched.Value, NumberStyles.Float, CultureInfo.InvariantCulture) with
        | true, value -> Some value
        | _ -> None
    else
        None

let private parseLeadingNumeric s = coerceLeadingDouble s |> fst

// MySQL reserves whole groups of nine digits for the integer part
// of a temporary DECIMAL before applying the exponent.
let private decimalGroupSize = 9
let private decimalBufferDigits = 9 * decimalGroupSize

type private DecimalMagnitude =
    { Point: int
      Digits: string
      Truncated: bool }

let private decimalMagnitude (mantissa: string) =
    let point = mantissa.IndexOf '.'
    let whole = if point < 0 then mantissa.Length else point
    let digits = mantissa.Replace(".", "")
    let groups = (whole + decimalGroupSize - 1) / decimalGroupSize
    let scale = max 0 (decimalBufferDigits - groups * decimalGroupSize)
    let keep = min digits.Length (whole + scale)
    let significant = digits.Substring(0, keep).TrimStart '0'
    { Point = whole - (keep - significant.Length)
      Digits = significant.TrimEnd '0'
      Truncated = keep < digits.Length }

let private diagnosticMantissa (matched: Match) =
    let mantissa = matched.Groups.[1].Value
    let trimmed = mantissa.TrimStart '0'
    let sign = if matched.Value.TrimStart().StartsWith("-", StringComparison.Ordinal) then "-" else ""
    if trimmed.StartsWith(".", StringComparison.Ordinal) && trimmed.Length < mantissa.Length then
        sign + "0" + trimmed
    else sign + trimmed

// A positive exponent can overflow the buffer and issue a separate
// warning for the mantissa. A negative one can discard nonzero digits.
let private decimalPrefix (matched: Match) =
    let magnitude = decimalMagnitude matched.Groups.[1].Value
    let suffix = matched.Groups.[2]
    if not suffix.Success || magnitude.Digits = "" then magnitude, None
    else
        let truncatedZero = { Point = 0; Digits = ""; Truncated = true }
        match Int64.TryParse(suffix.ValueSpan.Slice(1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture) with
        | false, _ -> truncatedZero, None
        | true, shift when shift > int64 (decimalBufferDigits - magnitude.Point) ->
            magnitude, Some(diagnosticMantissa matched)
        | true, shift when shift <= int64 (-decimalBufferDigits - magnitude.Point) ->
            truncatedZero, None
        | true, shift ->
            let point = magnitude.Point + int shift
            let truncated = magnitude.Truncated || magnitude.Digits.Length - point > decimalBufferDigits
            { magnitude with Point = point; Truncated = truncated }, None

let internal oversizedDecimalExponentMantissa (prefix: string) =
    if prefix.AsSpan().IndexOfAny('e', 'E') < 0 then None
    else leadingNumeric.Match prefix |> decimalPrefix |> snd

let internal decimalStringWarnings (text: string) =
    let matched = leadingNumeric.Match text
    if not matched.Success then [ text ]
    else
        let trailing = not (String.IsNullOrWhiteSpace(text.Substring matched.Length))
        match decimalPrefix matched with
        | _, Some mantissa -> [ mantissa; text ]
        | number, None when trailing || number.Truncated || number.Point > decimalBufferDigits -> [ text ]
        | _ -> []

// Only resolve a tie past System.Decimal's precision when the source
// could carry more significant digits or a smaller nonzero magnitude.
let private compareDecimalTie (value: decimal) (matched: Match) =
    let literal, _ = decimalPrefix matched
    let textSign =
        if literal.Digits = "" then 0
        elif matched.Value.TrimStart().StartsWith("-", StringComparison.Ordinal) then -1
        else 1
    let valueSign = Decimal.Sign value
    if valueSign <> textSign then Operators.compare valueSign textSign
    elif valueSign = 0 then 0
    else
        let actual = decimalMagnitude ((abs value).ToString(CultureInfo.InvariantCulture))
        let order =
            if actual.Point = literal.Point then String.CompareOrdinal(actual.Digits, literal.Digits)
            else Operators.compare actual.Point literal.Point
        valueSign * sign order

let private compareDecimalPrefix (value: decimal) text (matched: Match) =
    if not matched.Success then Decimal.Compare(value, 0m)
    else
        match Decimal.TryParse(matched.ValueSpan, NumberStyles.Float, CultureInfo.InvariantCulture) with
        | true, number -> Decimal.Compare(value, number)
        | false, _ -> Operators.compare (float value) (parseLeadingNumeric text)

let private compareDecimalString value text =
    compareDecimalPrefix value text (leadingNumeric.Match text)

let internal compareDecimalLiteral value text =
    let matched = leadingNumeric.Match text
    let order = compareDecimalPrefix value text matched
    if order = 0 && matched.Success && (matched.Length > 28 || matched.Groups.[2].Success) then
        compareDecimalTie value matched
    else order

let private compareBitString (value: uint64) (text: string) =
    compareDecimalString (decimal value) text

let private fractionalNumber whole microseconds =
    if microseconds = 0L then decimal whole
    else decimal whole + decimal microseconds / 1_000_000M

let private dateNumber year month day =
    int64 year * 10000L + int64 month * 100L + int64 day

let private dateTimeNumber date hour minute second microseconds =
    let whole = date * 1_000_000L + int64 hour * 10000L + int64 minute * 100L + int64 second
    fractionalNumber whole (int64 microseconds)

/// Temporal numeric context uses written fields, including zero components,
/// and exact microseconds rather than a formatted string or floating point.
let private (|TemporalNumber|_|) = function
    | VDate value -> Some(decimal (dateNumber value.Year value.Month value.Day))
    | VDateTime value
    | VTimestamp value ->
        let date = dateNumber value.Year value.Month value.Day
        Some(dateTimeNumber date value.Hour value.Minute value.Second (int (value.Ticks % TimeSpan.TicksPerSecond / 10L)))
    | VZeroDate value ->
        let year, month, day = zeroDateParts value
        Some(decimal (dateNumber year month day))
    | VZeroDateTime value ->
        let date, hour, minute, second, microseconds = zeroDateTimeParts value
        let year, month, day = zeroDateParts date
        Some(dateTimeNumber (dateNumber year month day) hour minute second microseconds)
    | VTime value ->
        let ticks = timeTicks value
        let magnitude = abs ticks
        let totalSeconds = magnitude / TimeSpan.TicksPerSecond
        let whole = (totalSeconds / 3600L) * 10000L + (totalSeconds % 3600L / 60L) * 100L + totalSeconds % 60L
        let number = fractionalNumber whole (magnitude % TimeSpan.TicksPerSecond / 10L)
        Some(if ticks < 0L then -number else number)
    | _ -> None

/// Numeric types and temporal fields convert directly; strings and byte
/// strings parse their leading numeric prefix.
let toDouble (v: Value) : float =
    match v with
    | VNull -> 0.0
    | VInt i -> float i
    | VUInt u -> float u
    | VBit(_, value) -> float value
    | VBinaryLiteral bytes -> float (binaryLiteralNumber bytes)
    | VDouble d -> d
    // The CLR decimal cast can double-round halfway values above 2^53.
    // Parsing the exact decimal digits gives the correctly rounded binary64.
    | VDecimal d -> Double.Parse(d.ToString("G29", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture)
    | VString s -> parseLeadingNumeric s
    | TemporalNumber number ->
        // Decimal-to-double conversion can round twice for fourteen-digit temporal fields.
        Double.Parse(number.ToString("G29", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture)
    | other -> other |> toText |> Option.map parseLeadingNumeric |> Option.defaultValue 0.0

/// String comparison under the server's default MySQL collation. Collation
/// owns accent, case, and padding behavior. This is the folded order
/// (accent/case-only differences compare equal, returning 0) because
/// `compare` drives equality everywhere — `equals`, hash-join keys, unique
/// lookups. `ORDER BY`'s tie-breaks among equal-primary strings use
/// `compareTotal` instead.
let private compareStrings (x: string) (y: string) : int =
    Collation.defaultCollation.ComparePrimary x y |> sign

/// Byte-lexicographic (memcmp-style) order for `VARBINARY`/`BLOB` content:
/// compare byte-by-byte, shorter-is-less only once every shared prefix byte
/// ties. F#'s structural `compare` on `byte[]` compares length first, which
/// puts `UNHEX('02')` (length 1) before `UNHEX('0101')` (length 2) even
/// though byte 0x02 is greater than byte 0x01 — wrong versus MySQL's binary
/// collation.
let private compareBytesLex (x: byte[]) (y: byte[]) : int =
    let len = min x.Length y.Length
    let mutable i = 0
    let mutable result = 0

    while result = 0 && i < len do
        result <- Operators.compare x.[i] y.[i]
        i <- i + 1

    if result <> 0 then result else Operators.compare x.Length y.Length

let private compareBitBytes (value: uint64) (bytes: byte[]) =
    let bytesValue = bytes |> Array.fold (fun number byte -> number * 256.0 + float byte) 0.0
    Operators.compare (float value) bytesValue

/// `VDate`/`VDateTime` as one .NET `DateTime`, midnight for the date-only
/// case — the shared instant `compare`'s VDate/VDateTime-vs-VString branch
/// parses a string bound against.
let private asDateTime (v: Value) : DateTime =
    match v with
    | VDate d -> d.ToDateTime(TimeOnly.MinValue)
    | VDateTime dt -> dt
    | VTimestamp dt -> dt
    | _ -> invalidArg "v" "asDateTime expects a date or datetime"

/// MySQL's JSON comparison precedence, ascending (the manual lists it
/// descending, highest first): JSON NULL < number < string < object <
/// array < boolean < date < time < datetime < opaque < blob. The *type*
/// decides the order before the content does, and comparing a JSON value
/// against a non-JSON one converts the non-JSON side to JSON first — which
/// is why `JSON_EXTRACT('{"n":1}','$.n') = '1'` is FALSE (JSON number vs
/// JSON string) while `= 1` is TRUE. Comparing rendered JSON text would
/// instead compare the quoted `"abc"` against the bare `abc`.
/// https://dev.mysql.com/doc/refman/8.4/en/json.html#json-comparison
///
let private jsonRankOfNode (node: JsonNode) : int =
    if isNull (box node) then
        0
    else
        match node.GetValueKind() with
        | JsonValueKind.Null -> 0
        | JsonValueKind.Number -> 1
        | JsonValueKind.String -> 2
        | JsonValueKind.Object -> 3
        | JsonValueKind.Array -> 4
        | JsonValueKind.True
        | JsonValueKind.False -> 5
        | _ -> 2

let private uniqueJsonProperties = JsonDocumentOptions(AllowDuplicateProperties = false)

/// Copies a parsed document into independent nodes. The last duplicate
/// property wins, as in MySQL.
let rec private jsonNodeOf numberNode (element: JsonElement) : JsonNode =
    match element.ValueKind with
    | JsonValueKind.Object ->
        let result = JsonObject()
        for property in element.EnumerateObject() do
            result.[property.Name] <- jsonNodeOf numberNode property.Value
        result
    | JsonValueKind.Array ->
        let result = JsonArray()
        for item in element.EnumerateArray() do
            result.Add(jsonNodeOf numberNode item)
        result
    | JsonValueKind.Null -> null
    | JsonValueKind.Number -> numberNode element
    | _ -> JsonValue.Create(element.Clone())

/// Parses JSON that keeps its written numbers, such as a stored document.
/// `JsonNode` fails lazily on duplicate properties, so those documents take
/// the copying path.
let parseJsonNode (text: string) : JsonNode =
    try
        JsonNode.Parse(text, Nullable(), uniqueJsonProperties)
    with :? JsonException ->
        use document = JsonDocument.Parse text
        jsonNodeOf (fun element -> JsonValue.Create(element.Clone())) document.RootElement

/// Parses SQL text as JSON. Integers keep 64-bit precision; every other
/// number becomes a DOUBLE, as in MySQL.
let parseJsonText (text: string) : JsonNode =
    let number (element: JsonElement) : JsonNode =
        let approximate = element.GetRawText().IndexOfAny [| '.'; 'e'; 'E' |] >= 0
        match approximate, element.TryGetInt64(), element.TryGetUInt64() with
        | false, (true, value), _ -> JsonValue.Create value
        | false, _, (true, value) -> JsonValue.Create value
        | _ ->
            let value = element.GetDouble()
            if Double.IsFinite value then JsonValue.Create value
            else raise (JsonException "Number too big to be stored in double.")

    use document = JsonDocument.Parse text
    jsonNodeOf number document.RootElement

/// A `Value` as the (rank, node) pair `compareJson` orders by. Types with
/// no JSON scalar shape (dates, binary) keep their SQL rank and compare
/// against their own kind through `compare`'s ordinary rules, so the node
/// is unused for them.
let private asJsonOperand (v: Value) : int * JsonNode =
    let node (s: string) =
        try
            parseJsonNode s
        with _ ->
            JsonValue.Create s

    match v with
    | VJson j -> let n = node j in jsonRankOfNode n, n
    | VInt i -> 1, JsonValue.Create i
    | VUInt u -> 1, JsonValue.Create u
    | VBit(_, value) -> 1, JsonValue.Create value
    | VDouble d -> 1, JsonValue.Create d
    | VDecimal d -> 1, JsonValue.Create d
    | VString s -> 2, JsonValue.Create s
    | VEnumOrdinal _ -> 2, JsonValue.Create ""
    | VEncodedString(charset, bytes) -> 2, JsonValue.Create(Charset.decodeBytes charset bytes)
    | VDate _ -> 6, null
    | VZeroDate _ -> 6, null
    | VTime _ -> 7, null
    | VDateTime _ -> 8, null
    | VTimestamp _ -> 8, null
    | VZeroDateTime _ -> 8, null
    | VBinaryLiteral _
    | VBytes _ -> 11, null
    | VGeometry _ -> 11, null
    | VNull -> 0, null

/// A JSON number's exact value where `decimal` can hold it (so two BIGINTs
/// past 2^53 stay distinct), its `double` otherwise.
let private jsonNumber (node: JsonNode) : Choice<decimal, float> =
    let text = node.ToJsonString()

    match Decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture) with
    | true, d -> Choice1Of2 d
    | false, _ ->
        match Double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture) with
        | true, d -> Choice2Of2 d
        | false, _ -> Choice2Of2 0.0

/// Orders two same-ranked JSON nodes. JSON strings compare by code unit
/// (binary, NOT the ai_ci collation SQL strings use — the oracle says
/// `CAST('"a"' AS JSON) = CAST('"A"' AS JSON)` is 0), arrays compare
/// element-wise then by length, and objects compare by their sorted keys
/// then the values under them.
let rec private compareJsonNodes (x: JsonNode) (y: JsonNode) : int =
    match jsonRankOfNode x with
    | 0 -> 0
    | 1 ->
        match jsonNumber x, jsonNumber y with
        | Choice1Of2 a, Choice1Of2 b -> Decimal.Compare(a, b)
        | a, b ->
            let asFloat = function
                | Choice1Of2 (d: decimal) -> float d
                | Choice2Of2 f -> f

            Operators.compare (asFloat a) (asFloat b)
    | 2 -> String.CompareOrdinal(x.GetValue<string>(), y.GetValue<string>()) |> sign
    | 5 -> Operators.compare (x.GetValue<bool>()) (y.GetValue<bool>())
    | 4 ->
        let a = x :?> JsonArray
        let b = y :?> JsonArray

        Seq.zip a b
        |> Seq.tryPick (fun (l, r) -> match compareJsonNodes l r with 0 -> None | c -> Some c)
        |> Option.defaultWith (fun () -> Operators.compare a.Count b.Count)
    | 3 ->
        let keys (o: JsonObject) = o |> Seq.map _.Key |> Seq.sortWith (fun l r -> String.CompareOrdinal(l, r)) |> List.ofSeq
        let a = x :?> JsonObject
        let b = y :?> JsonObject
        let ka, kb = keys a, keys b

        match Operators.compare ka kb with
        | 0 ->
            ka
            |> List.tryPick (fun k -> match compareJsonNodes a.[k] b.[k] with 0 -> None | c -> Some c)
            |> Option.defaultValue 0
        | c -> c
    | _ -> 0

/// Compare an integer key with a DOUBLE bound without rounding the key first.
let compareIntegerToDouble (integer: bigint) (floating: float) =
    if Double.IsFinite floating then
        let whole = bigint floating

        match Operators.compare integer whole with
        | 0 when floating <> truncate floating -> if floating > 0.0 then -1 else 1
        | result -> result
    else
        Operators.compare (float integer) floating

/// Orders an exact DECIMAL key against a finite DOUBLE search boundary.
/// This is an index cut; SQL still evaluates the original comparison.
let compareDecimalToDouble (number: decimal) (floating: float) =
    if not (Double.IsFinite floating) then
        Operators.compare (float number) floating
    else
        let decimalBits = Decimal.GetBits number
        let coefficient =
            bigint (uint32 decimalBits.[0])
            + (bigint (uint32 decimalBits.[1]) <<< 32)
            + (bigint (uint32 decimalBits.[2]) <<< 64)
        let scale = (decimalBits.[3] >>> 16) &&& 0xff
        let signedCoefficient =
            if decimalBits.[3] < 0 then -coefficient else coefficient

        let doubleBits = uint64 (BitConverter.DoubleToInt64Bits floating)
        let exponentBits = int ((doubleBits >>> 52) &&& 0x7ffUL)
        let fraction = bigint (doubleBits &&& 0x000f_ffff_ffff_ffffUL)
        let significand, exponent =
            if exponentBits = 0 then fraction, -1074
            else fraction + (1I <<< 52), exponentBits - 1075
        let signedSignificand =
            if (doubleBits &&& 0x8000_0000_0000_0000UL) <> 0UL then -significand
            else significand
        let decimalFactor = pown 10I scale

        if exponent >= 0 then
            Operators.compare signedCoefficient ((signedSignificand <<< exponent) * decimalFactor)
        else
            Operators.compare (signedCoefficient <<< -exponent) (signedSignificand * decimalFactor)

let private geometryComparisonBytes geometry =
    tryGeometrySqlEncoding geometry
    |> Option.defaultWith (fun () -> canonicalGeometrySqlBinary geometry)

/// Total order over values for ORDER BY: NULL sorts first, numbers compare
/// numerically (a number vs. a string coerces the string to a number, so
/// `'10' < '9'` numerically even though it's false as a string compare),
/// same-typed values compare natively (strings per `compareStrings`'s
/// collation), and anything else falls back to a text compare.
let rec compare (a: Value) (b: Value) : int =
    match a, b with
    | VNull, VNull -> 0
    | VNull, _ -> -1
    | _, VNull -> 1
    // A JSON operand pulls the whole comparison into the JSON domain (see
    // `jsonRankOfNode`): type precedence first, content second.
    | VJson _, _
    | _, VJson _ ->
        let ra, na = asJsonOperand a
        let rb, nb = asJsonOperand b

        match Operators.compare ra rb with
        // Ranks that carry no JSON node (dates, binary) still have to order
        // among themselves; their SQL comparison is the same order.
        | 0 when ra >= 6 -> compareStrings (toText a |> Option.defaultValue "") (toText b |> Option.defaultValue "")
        | 0 -> compareJsonNodes na nb
        | c -> c
    | VDecimal x, VDecimal y -> Decimal.Compare(x, y)
    | VEnumOrdinal x, VEnumOrdinal y -> Operators.compare x y
    | VEnumOrdinal _, _ -> compare (VString "") b
    | _, VEnumOrdinal _ -> compare a (VString "")
    | VInt x, VInt y -> Operators.compare x y
    // The unsigned 64-bit domain and the signed one only overlap on
    // [0, 2^63); `decimal` holds both exactly, so promoting is the one
    // comparison that stays right at both ends (`toDouble` would merge
    // distinct values past 2^53, and a naive `int64`/`uint64` cast would
    // make -1 the largest value there is).
    | VUInt x, VUInt y -> Operators.compare x y
    | VBit(_, x), VBit(_, y) -> Operators.compare x y
    | VUInt x, VInt y -> Decimal.Compare(decimal x, decimal y)
    | VInt x, VUInt y -> Decimal.Compare(decimal x, decimal y)
    | VUInt x, VDecimal y -> Decimal.Compare(decimal x, y)
    | VDecimal x, VUInt y -> Decimal.Compare(x, decimal y)
    | VBit(_, x), VInt y -> Decimal.Compare(decimal x, decimal y)
    | VInt x, VBit(_, y) -> Decimal.Compare(decimal x, decimal y)
    | VBit(_, x), VUInt y -> Operators.compare x y
    | VUInt x, VBit(_, y) -> Operators.compare x y
    | VBit(_, x), VDecimal y -> Decimal.Compare(decimal x, y)
    | VDecimal x, VBit(_, y) -> Decimal.Compare(x, decimal y)
    | VInt value, VString text -> compareDecimalString (decimal value) text
    | VString text, VInt value -> -(compareDecimalString (decimal value) text)
    | VUInt value, VString text -> compareDecimalString (decimal value) text
    | VString text, VUInt value -> -(compareDecimalString (decimal value) text)
    | VDecimal value, VString text -> compareDecimalString value text
    | VString text, VDecimal value -> -(compareDecimalString value text)
    | VBit(_, value), VString text -> compareBitString value text
    | VString text, VBit(_, value) -> -(compareBitString value text)
    | VBit(_, value), VBytes bytes -> compareBitBytes value bytes
    | VBytes bytes, VBit(_, value) -> -(compareBitBytes value bytes)
    | VString x, VString y -> compareStrings x y
    | VBit(_, value), VBinaryLiteral bytes -> compareBitBytes value bytes
    | VBinaryLiteral bytes, VBit(_, value) -> -(compareBitBytes value bytes)
    | VGeometry x, VGeometry y -> compareBytesLex (geometryComparisonBytes x) (geometryComparisonBytes y)
    | VGeometry geometry, (VBytes bytes | VBinaryLiteral bytes | VEncodedString(_, bytes)) ->
        compareBytesLex (geometryComparisonBytes geometry) bytes
    | (VBytes bytes | VBinaryLiteral bytes | VEncodedString(_, bytes)), VGeometry geometry ->
        compareBytesLex bytes (geometryComparisonBytes geometry)
    | VGeometry geometry, VString text ->
        compareBytesLex (geometryComparisonBytes geometry) (Text.Encoding.UTF8.GetBytes text)
    | VString text, VGeometry geometry ->
        compareBytesLex (Text.Encoding.UTF8.GetBytes text) (geometryComparisonBytes geometry)
    | VBinaryLiteral x, VBinaryLiteral y -> compareBytesLex x y
    | VBinaryLiteral x, (VBytes _ | VString _) -> compare (VBytes x) b
    | (VBytes _ | VString _), VBinaryLiteral y -> compare a (VBytes y)
    | VBinaryLiteral x, _ -> compare (VUInt(binaryLiteralNumber x)) b
    | _, VBinaryLiteral y -> compare a (VUInt(binaryLiteralNumber y))
    | VBytes x, VBytes y -> compareBytesLex x y
    // A binary string against a character string compares byte-for-byte
    // (MySQL: `CONVERT('abc' USING binary) = 'ABC'` is false), not via the
    // character collation the generic text fallback below would apply.
    | VBytes x, VString s -> compareBytesLex x (Text.Encoding.UTF8.GetBytes s)
    | VString s, VBytes y -> compareBytesLex (Text.Encoding.UTF8.GetBytes s) y
    | VDate x, VDate y -> Operators.compare x y
    | VDateTime x, VDateTime y -> Operators.compare x y
    | VTimestamp x, VTimestamp y -> Operators.compare x y
    | VTimestamp x, VDateTime y
    | VDateTime x, VTimestamp y -> Operators.compare x y
    | VTime x, VTime y -> Operators.compare (timeTicks x) (timeTicks y)
    | VZeroDate x, VZeroDate y -> compareZeroDates x y
    | VZeroDateTime x, VZeroDateTime y -> compareZeroDateTimes x y
    | VDate x, VDateTime y -> Operators.compare (x.ToDateTime(TimeOnly.MinValue)) y
    | VDateTime x, VDate y -> Operators.compare x (y.ToDateTime(TimeOnly.MinValue))
    | VZeroDate x, VDate y -> compareZeroDateToDateTime x (y.ToDateTime TimeOnly.MinValue)
    | VDate y, VZeroDate x -> -(compareZeroDateToDateTime x (y.ToDateTime TimeOnly.MinValue))
    | VZeroDate x, VZeroDateTime y -> compareZeroDateToZeroDateTime x y
    | VZeroDateTime y, VZeroDate x -> -(compareZeroDateToZeroDateTime x y)
    | VZeroDate x, VDateTime y -> compareZeroDateToDateTime x y
    | VDateTime y, VZeroDate x -> -(compareZeroDateToDateTime x y)
    | VZeroDateTime x, VDate y -> compareZeroDateTimeToDateTime x (y.ToDateTime TimeOnly.MinValue)
    | VDate y, VZeroDateTime x -> -(compareZeroDateTimeToDateTime x (y.ToDateTime TimeOnly.MinValue))
    | VZeroDateTime x, VDateTime y -> compareZeroDateTimeToDateTime x y
    | VDateTime y, VZeroDateTime x -> -(compareZeroDateTimeToDateTime x y)
    | (VDate _ | VDateTime _ | VTimestamp _ | VZeroDate _ | VZeroDateTime _), VString s ->
        // A literal like a `WHERE date BETWEEN '2024-01-01 00:00:00' AND
        // ...` bound is still a bare VString here (nothing coerces it to the
        // column's type ahead of the comparison) — parsed as a real instant
        // and compared temporally when it looks like one, the same as real
        // MySQL's DATE/DATETIME-vs-string coercion. Unparseable text falls
        // back to a text compare rather than erroring, matching every other
        // case here. Without this, `VDate "2024-01-01"`.`toText` ("2024-01-01",
        // no time part) sorted *before* "2024-01-01 00:00:00" as plain text —
        // a same-day BETWEEN lower bound excluded rows it should include.
        match a, DateTime.TryParse(s.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.None) with
        | VZeroDate _, _
        | VZeroDateTime _, _ -> compareStrings (toText a |> Option.defaultValue "") s
        | VTimestamp value, (true, dt) -> Operators.compare value dt
        | _, (true, dt) -> Operators.compare (asDateTime a) dt
        | _, (false, _) -> compareStrings (toText a |> Option.defaultValue "") s
    | VString _, (VDate _ | VDateTime _ | VTimestamp _ | VZeroDate _ | VZeroDateTime _) -> -(compare b a)
    | VTime value, VString text ->
        match tryParseTimeValue text with
        | Some other -> Operators.compare (timeTicks value) (timeTicks other)
        | None -> compareStrings (formatTimeValue value) text
    | VString text, VTime value -> -(compare (VTime value) (VString text))
    // BIGINT vs DECIMAL with neither side a DOUBLE: promote both to
    // `decimal` and compare exactly. Routing this through `toDouble`
    // (float has only 53 bits of mantissa) silently merges distinct
    // int64/decimal values above 2^53 — wrong for equality, hash-join
    // keys, and unique-index lookups alike.
    | VInt x, VDecimal y -> Decimal.Compare(decimal x, y)
    | VDecimal x, VInt y -> Decimal.Compare(x, decimal y)
    | VBit _, VDouble _
    | VDouble _, VBit _ -> Operators.compare (toDouble a) (toDouble b)
    | (VInt _ | VUInt _ | VDouble _ | VDecimal _), _
    | _, (VInt _ | VUInt _ | VDouble _ | VDecimal _) -> Operators.compare (toDouble a) (toDouble b)
    | _ -> compareStrings (toText a |> Option.defaultValue "") (toText b |> Option.defaultValue "")

/// The `ORDER BY` total order: `compare` first (folded — accent/case-only
/// differences tie at 0), then the collation's full secondary/tertiary
/// weights break the tie, exactly as MySQL's ai_ci sorts equal-primary
/// strings. Only the sort sites use this; equality/joins/keys keep `compare`.
let compareTotal (a: Value) (b: Value) : int =
    match a, b with
    | VString x, VString y ->
        match Collation.defaultCollation.ComparePrimary x y with
        | 0 -> Collation.defaultCollation.Compare x y |> sign
        | c -> sign c
    | _ -> compare a b

/// Translates a SQL LIKE pattern to a .NET regex source: `%` -> `.*`, `_` ->
/// `.`, and an escape-prefixed `%`/`_` (backslash by default, or whatever an
/// `ESCAPE '<c>'` clause names — see `escapeChar`) matches that character
/// literally instead. Anchored with `\A`/`\z` rather than `^`/`$` — `$`
/// alone matches before a trailing newline, which would let `'ab\n' LIKE
/// 'ab'` falsely match — and callers must pass `RegexOptions.Singleline` so
/// `.` spans newlines too (`%`/`_` are unqualified wildcards in MySQL, not
/// "everything but a newline"). One definition shared by `Executor`'s `LIKE`
/// operator, `QueryHandler`'s `SHOW ... LIKE`, and `Functions`'s
/// `JSON_SEARCH`, instead of three copies of the same escaping rules.
let likeToRegexWith (escapeChar: char) (pattern: string) : string =
    let sb = Text.StringBuilder()
    let mutable i = 0

    while i < pattern.Length do
        match pattern.[i] with
        // An escape-prefixed char matches literally, whatever it is. This
        // covers the escape char escaping itself (`\\` in the pattern
        // means one literal backslash) and `\<ordinary char>`, both of
        // which MySQL's LIKE also treats as that literal char.
        | c when c = escapeChar && i + 1 < pattern.Length ->
            sb.Append(Regex.Escape(string pattern.[i + 1])) |> ignore
            i <- i + 2
        | '%' ->
            sb.Append(".*") |> ignore
            i <- i + 1
        | '_' ->
            sb.Append(".") |> ignore
            i <- i + 1
        | c ->
            sb.Append(Regex.Escape(string c)) |> ignore
            i <- i + 1

    @"\A" + sb.ToString() + @"\z"

/// `LIKE` without an `ESCAPE` clause: MySQL's default escape is backslash,
/// which is also what `Parser.stringChar` leaves unresolved in the pattern
/// string for this purpose.
let likeToRegex (pattern: string) : string = likeToRegexWith '\\' pattern

/// WHERE-style equality with MySQL's implicit coercion (`1 = '1'` is true).
/// Three-valued logic: NULL never equals anything, including another NULL.
let equals (a: Value) (b: Value) : bool option =
    match a, b with
    | VNull, _
    | _, VNull -> None
    | _ -> Some(compare a b = 0)

/// A value's truth in a boolean context (WHERE/IF/AND/OR): NULL is unknown,
/// otherwise MySQL treats "coerces to zero" as false.
let truthy (v: Value) : bool option =
    match v with
    | VNull -> None
    | VString _ | VEncodedString _ | VBytes _ ->
        let text = toText v |> Option.defaultValue ""
        let number, truncated = coerceLeadingDouble text
        if truncated then
            Diagnostics.numericConversion "DOUBLE" text
        Some(number <> 0.0)
    | _ -> Some(toDouble v <> 0.0)

/// Arithmetic keeps numeric and temporal fields exact until an approximate
/// operand requires promotion. Other values coerce through `toDouble`.
type private NumKind =
    | KInt of int64
    /// `BIGINT UNSIGNED`. Kept apart from `KInt` because MySQL's promotion
    /// rules make an unsigned operand win over a signed one (`+`/`-`/`*`/
    /// `MOD` on unsigned-and-signed yield unsigned), not because the
    /// arithmetic itself differs — that runs in `decimal` either way.
    | KUInt of uint64
    | KDecimal of decimal
    | KDouble of float

let private classify (v: Value) : NumKind option =
    match v with
    | VNull -> None
    | VInt i -> Some(KInt i)
    | VUInt u -> Some(KUInt u)
    | VBit(_, value) -> Some(KUInt value)
    | VBinaryLiteral bytes -> Some(KInt(int64 (binaryLiteralNumber bytes)))
    | VDecimal d -> Some(KDecimal d)
    | VDouble d -> Some(KDouble d)
    | TemporalNumber number ->
        if Decimal.Truncate number = number then Some(KInt(int64 number))
        else Some(KDecimal number)
    | other -> Some(KDouble(toDouble other))

let private asDouble =
    function
    | KInt i -> float i
    | KUInt u -> float u
    | KDecimal d -> float d
    | KDouble d -> d

let private asDecimal =
    function
    | KInt i -> decimal i
    | KUInt u -> decimal u
    | KDecimal d -> d
    | KDouble d -> decimal d

let isArithmeticZero (value: Value) : bool =
    match classify value with
    | None -> false
    | Some(KInt number) -> number = 0L
    | Some(KUInt number) -> number = 0UL
    | Some(KDecimal number) -> number = 0M
    | Some(KDouble number) -> number = 0.0

/// The largest `BIGINT UNSIGNED`, as a `decimal` — the ceiling the exact
/// integral operations narrow back through.
let private maxUInt64 = decimal UInt64.MaxValue

/// Narrows an exact `decimal` result of unsigned-domain arithmetic back to
/// `VUInt` when it lands inside `BIGINT UNSIGNED`, keeping the operation's
/// unsigned result type the way MySQL does (`unsigned - signed` is
/// unsigned), and refusing outright when it doesn't: MySQL raises 1690 for
/// `CAST(1 AS UNSIGNED) - 2` and `CAST(-1 AS UNSIGNED) * 2` rather than
/// answering in a wider type, and a returned `DECIMAL` there is a wrong
/// answer a caller cannot tell from a right one.
///
/// An exception, not a `Result`: `Value`'s arithmetic has no error channel
/// and every operator plus every aggregate would have to grow one.
/// `QueryHandler.handle` turns this into the ERR packet.
///
/// A non-integral `decimal` (a fractional intermediate inside a still-exact
/// promotion) is in-domain and just stays a `DECIMAL`.
exception UnsignedOutOfRange
exception SignedOutOfRange

let private negationOperand = function
    | (VBinaryLiteral _ | VDate _ | VDateTime _ | VTimestamp _ | VTime _ | VZeroDate _ | VZeroDateTime _) as value ->
        VDouble(toDouble value)
    | value -> value

let negate value =
    match classify (negationOperand value) with
    | None -> VNull
    | Some(KInt value) when value = Int64.MinValue -> raise SignedOutOfRange
    | Some(KInt value) -> VInt(-value)
    | Some(KUInt value) when value > uint64 Int64.MaxValue + 1UL -> raise SignedOutOfRange
    | Some(KUInt value) when value = uint64 Int64.MaxValue + 1UL -> VInt Int64.MinValue
    | Some(KUInt value) -> VInt(-(int64 value))
    | Some(KDecimal value) -> VDecimal(-value)
    | Some(KDouble value) -> VDouble(-value)

/// Constant integer negation may choose DECIMAL before runtime BIGINT checks apply.
let negateConstant value =
    match classify (negationOperand value) with
    | Some(KInt value) when value = Int64.MinValue -> VDecimal(-(decimal value))
    | Some(KUInt value) when value > uint64 Int64.MaxValue -> VDecimal(-(decimal value))
    | _ -> negate value

let narrowUnsigned (d: decimal) : Value =
    if d >= 0m && d <= maxUInt64 then
        if Decimal.Truncate d = d then VUInt(uint64 d) else VDecimal d
    else
        raise UnsignedOutOfRange

/// MySQL arithmetic type promotion: int op int stays int; decimal involved
/// (with no double operand) promotes to decimal; a double operand (or a
/// non-numeric one, which coerces through double) promotes to double.
/// NULL propagates through any operand, per SQL's `NULL + 1 = NULL`.
let private arith
    (opInt: int64 -> int64 -> int64)
    (opDec: decimal -> decimal -> decimal)
    (opDbl: float -> float -> float)
    (a: Value)
    (b: Value)
    : Value =
    match classify a, classify b with
    | None, _
    | _, None -> VNull
    | Some(KInt x), Some(KInt y) ->
        // Callers that accumulate in a wider domain can retain an exact value.
        // SQL operators raise SignedOutOfRange instead of OverflowException.
        try
            VInt(opInt x y)
        with :? OverflowException ->
            VDecimal(opDec (decimal x) (decimal y))
    // An unsigned operand against any exact integral one keeps MySQL's
    // unsigned result type. The arithmetic itself runs in `decimal`, which
    // covers the whole [0, 2^64) domain exactly and — unlike `uint64` —
    // survives a negative intermediate without wrapping.
    | Some(KUInt _ as ka), Some((KInt _ | KUInt _) as kb)
    | Some((KInt _) as ka), Some((KUInt _) as kb) ->
        try
            narrowUnsigned (opDec (asDecimal ka) (asDecimal kb))
        with :? OverflowException ->
            VDouble(opDbl (asDouble ka) (asDouble kb))
    | Some ka, Some kb ->
        match ka, kb with
        | KDouble _, _
        | _, KDouble _ -> VDouble(opDbl (asDouble ka) (asDouble kb))
        | _ -> VDecimal(opDec (asDecimal ka) (asDecimal kb))

let add = arith (Checked.(+)) (+) (+)
let sub = arith (Checked.(-)) (-) (-)

let private checkedSigned (operator: int64 -> int64 -> int64) left right =
    try operator left right
    with :? OverflowException -> raise SignedOutOfRange

let internal addChecked = arith (checkedSigned (Checked.(+))) (+) (+)
let internal subChecked = arith (checkedSigned (Checked.(-))) (-) (-)
let mul = arith (checkedSigned (Checked.( * ))) ( * ) ( * )

let subSigned (a: Value) (b: Value) : Value =
    match classify a, classify b with
    | None, _
    | _, None -> VNull
    | Some((KInt _ | KUInt _) as left), Some((KInt _ | KUInt _) as right) ->
        let result = asDecimal left - asDecimal right

        if result < decimal Int64.MinValue || result > decimal Int64.MaxValue then
            raise SignedOutOfRange
        else
            VInt(int64 result)
    | _ -> sub a b

/// A `decimal`'s own scale (digits after the point) as constructed —
/// `10.00m` reports 2, `5m` reports 0 — read straight out of its bit
/// representation the way `System.Decimal` stores it (bits 16-23 of the
/// fourth `int32`), since the BCL exposes no `.Scale` property.
let decimalScale (d: decimal) : int = (Decimal.GetBits d).[3] >>> 16 &&& 0xFF

/// Exact division uses MySQL's default four additional fractional digits.
let private divPrecisionIncrement = 4

/// Rounds to `scale` fractional digits *and* pads short results back out to
/// it (`Math.Round(5m, 4)` is still `5m`, not `5.0000m`) — `decimal`
/// remembers trailing zeros baked into its own scale, so round-tripping
/// through a fixed-point format string is what actually forces it.
let internal withScale (scale: int) (d: decimal) : decimal =
    // `decimal` only carries 28-29 significant digits; a dividend with a
    // large scale plus `divPrecisionIncrement` can ask for more fractional
    // digits than fit alongside its integer part. Clamp to `decimal`'s max
    // scale rather than let `Math.Round`/`Decimal.Parse` throw (MySQL error
    // 1105) — callers treat this as best-effort formatting, not validation.
    let scale = max 0 (min 28 scale)
    let rounded = Math.Round(d, scale, MidpointRounding.AwayFromZero)
    Decimal.Parse(rounded.ToString("F" + string scale, CultureInfo.InvariantCulture), CultureInfo.InvariantCulture)

/// `/`: MySQL divides exact-value operands (INT/DECIMAL) to a `DECIMAL`
/// whose scale is the *dividend's* scale plus `div_precision_increment`
/// — `5/2` is `2.5000`, `10.00/3` is `3.333333` (2 + 4) — rather than
/// truncating to either input's scale the way `+`/`-`/`*` do. A `DOUBLE`
/// operand anywhere taints the result to `DOUBLE` instead (no fixed
/// scale to pad), and division by zero is `NULL`, not an exception, for
/// either shape.
let div (a: Value) (b: Value) : Value =
    match classify a, classify b with
    | None, _
    | _, None -> VNull
    | Some ka, Some kb ->
        match ka, kb with
        | KDouble _, _
        | _, KDouble _ ->
            let y = asDouble kb
            if y = 0.0 then VNull else VDouble(asDouble ka / y)
        | _ ->
            let y = asDecimal kb
            if y = 0m then
                VNull
            else
                try
                    let dividendScale = match ka with KDecimal d -> decimalScale d | _ -> 0
                    VDecimal(withScale (dividendScale + divPrecisionIncrement) (asDecimal ka / y))
                with :? OverflowException ->
                    VNull

/// Exact division retains whole nine-digit fractional groups before result formatting.
let divWithIntermediatePrecision increment (a: Value) (b: Value) : Value =
    match classify a, classify b with
    | Some ((KInt _ | KUInt _ | KDecimal _) as left), Some ((KInt _ | KUInt _ | KDecimal _) as right) ->
        let dividend, divisor = asDecimal left, asDecimal right
        if divisor = 0M then VNull
        elif dividend = 0M then VDecimal 0M
        else
            let coefficient (value: decimal) =
                let bits = Decimal.GetBits value
                let magnitude = bigint (uint32 bits[0]) + (bigint (uint32 bits[1]) <<< 32) + (bigint (uint32 bits[2]) <<< 64)
                if bits[3] < 0 then -magnitude else magnitude
            let groupedScale scale = ((scale + 8) / 9) * 9
            let leftScale, rightScale = decimalScale dividend, decimalScale divisor
            let groupedLeft, groupedRight = groupedScale leftScale, groupedScale rightScale
            let padding = groupedLeft - leftScale + groupedRight - rightScale
            let scale = min 28 (groupedScale (groupedLeft + groupedRight + max 0 (increment - padding)))
            let power exponent = System.Numerics.BigInteger.Pow(10I, exponent)
            let numerator = coefficient dividend * power (rightScale + scale)
            let denominator = coefficient divisor * power leftScale
            let quotient = numerator / denominator
            let text = quotient.ToString(CultureInfo.InvariantCulture) + "e-" + string scale
            match Decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture) with
            | true, 0M -> VDecimal 0M
            | true, value -> VDecimal value
            | _ -> VNull
    | _ -> div a b

/// `MOD`/`%`: ordinary MySQL numeric promotion, same as `+`/`-`/`*` (int
/// op int stays int; a `DECIMAL` operand with no `DOUBLE` promotes to
/// `DECIMAL`, keeping `%`'s natural scale rather than `/`'s
/// `div_precision_increment` bump; a `DOUBLE` operand taints to
/// `DOUBLE`), except a zero divisor is `NULL` rather than a `DivideByZeroException`.
let modulo (a: Value) (b: Value) : Value =
    match classify a, classify b with
    | None, _
    | _, None -> VNull
    | Some ka, Some kb ->
        match ka, kb with
        | KInt x, KInt y -> if y = 0L then VNull else VInt(x % y)
        // Unsigned wins the same way `+`/`-`/`*` promote it.
        | (KUInt _, (KInt _ | KUInt _) | KInt _, KUInt _) ->
            let y = asDecimal kb
            if y = 0m then VNull else narrowUnsigned (asDecimal ka % y)
        | KDouble _, _
        | _, KDouble _ ->
            let y = asDouble kb
            if y = 0.0 then VNull else VDouble(asDouble ka % y)
        | _ ->
            let y = asDecimal kb
            if y = 0m then VNull else VDecimal(asDecimal ka % y)

/// `DIV`: MySQL's integer-division operator — always an `INT` (or `NULL`),
/// truncated toward zero, regardless of whether either operand is a
/// float/decimal (`7.5 DIV 2` is `3`, not `4`; MySQL doesn't pre-round the
/// operands, it truncates the quotient).
let intDiv (a: Value) (b: Value) : Value =
    match classify a, classify b with
    | None, _
    | _, None -> VNull
    | Some ka, Some kb ->
        let y = asDecimal kb

        if y = 0m then
            VNull
        else
            // Both the decimal division and the narrowing to int64 can
            // overflow (a huge dividend, or a divisor near zero); MySQL
            // errors (1105/1690) here, and the domain-appropriate stand-in
            // with no error channel is NULL rather than an internal crash.
            try
                let quotient = Math.Truncate(asDecimal ka / y)

                // `BIGINT UNSIGNED DIV` stays unsigned, so a quotient in the
                // top half of the range (`CAST(-1 AS UNSIGNED) DIV 1`) has
                // to survive rather than overflow `int64` into NULL.
                match ka, kb with
                | (KUInt _, _ | _, KUInt _) -> narrowUnsigned quotient
                | _ -> VInt(int64 quotient)
            with :? OverflowException ->
                VNull
