module Fsdb.GeometryOperations

open System
open System.Buffers.Binary
open NetTopologySuite.IO
open NetTopologySuite.Operation.Buffer
open NetTopologySuite.Operation.Overlay
open NetTopologySuite.Operation.OverlayNG
open NetTopologySuite.Operation.RelateNG
open Fsdb.Collections
open Fsdb.SpatialReferenceSystems
open Fsdb.Value

[<RequireQualifiedAccess>]
type internal OverlayKind =
    | Intersection
    | Union
    | Difference
    | SymmetricDifference

[<RequireQualifiedAccess>]
type internal BufferStrategy =
    | EndRound of pointsPerCircle: float
    | EndFlat
    | JoinRound of pointsPerCircle: float
    | JoinMiter of pointsPerCircle: float
    | PointCircle of pointsPerCircle: float
    | PointSquare

[<RequireQualifiedAccess>]
type internal BufferError =
    | InvalidStrategy
    | OperationFailed of detail: string

let private defaultPointsPerCircle = 32.0
let private strategyCodeLength = sizeof<int32>
let private encodedStrategyLength = strategyCodeLength + sizeof<double>

let private machineEpsilon = Math.BitIncrement(1.0) - 1.0
let private radians degrees = degrees * Math.PI / 180.0
let private mysqlRadians degrees = degrees * geographicRadiansPerDegree

let private geographicPointRadians (latitude, longitude) =
    mysqlRadians latitude, mysqlRadians longitude

let private usesPinnedLinuxGeographicRounding =
    OperatingSystem.IsLinux()
    && (match Runtime.InteropServices.RuntimeInformation.ProcessArchitecture with
        | Runtime.InteropServices.Architecture.Arm64 | Runtime.InteropServices.Architecture.X64 -> true
        | _ -> false)

let private squaredPlanarDistance (firstX: float, firstY: float) (secondX: float, secondY: float) =
    let deltaX, deltaY = secondX - firstX, secondY - firstY
    deltaX * deltaX + deltaY * deltaY

let internal planarPointDistance first second = sqrt (squaredPlanarDistance first second)

let private furthestVertex first last distance =
    let mutable candidate = first
    let mutable maximum = -1.0
    for index in first .. last do
        Limits.checkQueryCancellation index
        let measured = distance index
        if measured > maximum then
            candidate <- index
            maximum <- measured
    candidate, maximum

let private simplifyPath squaredTolerance (points: (float * float) array) =
    let squaredDistanceToSegment ((x, y) as point) ((firstX, firstY) as first) ((lastX, lastY) as last) =
        let dx, dy = lastX - firstX, lastY - firstY
        let projection = (x - firstX) * dx + (y - firstY) * dy
        let length = dx * dx + dy * dy
        if projection <= 0.0 then squaredPlanarDistance point first
        elif length <= projection then squaredPlanarDistance point last
        else
            let fraction = projection / length
            squaredPlanarDistance point (firstX + fraction * dx, firstY + fraction * dy)

    let last = points.Length - 1
    if last < 1 then Array.toList points
    else
        let retained = Array.zeroCreate<bool> points.Length
        retained.[0] <- true
        retained.[last] <- true
        let pending = System.Collections.Generic.Stack<int * int>()
        pending.Push((0, last))
        while pending.Count > 0 do
            let first, last = pending.Pop()
            let split, distance =
                furthestVertex (first + 1) (last - 1) (fun index ->
                    squaredDistanceToSegment points.[index] points.[first] points.[last])
            if distance > squaredTolerance then
                retained.[split] <- true
                pending.Push((split, last))
                pending.Push((first, split))

        match [ for index in 0 .. last do if retained.[index] then points.[index] ] with
        | [ first; second ] when sameCartesianPosition first second -> [ first ]
        | simplified -> simplified

// The trapezoidal sum is positive for counter-clockwise rings.
let private planarRingAreaTwice ring =
    ring |> List.pairwise |> List.sumBy (fun ((x, y), (u, v)) -> (x + u) * (v - y))

let private planarRingAreaSign ring =
    let area = planarRingAreaTwice ring
    if area > 0.0 then 1 elif area < 0.0 then -1 else 0

let internal simplifyPlanar tolerance (geometry: Geometry) =
    let squaredTolerance = tolerance * tolerance
    let simplifyRing expectedSign ring =
        let sign = planarRingAreaSign ring
        let source = (if sign = -expectedSign then List.rev ring else ring) |> List.toArray
        let sign = if sign = 0 then 0 else expectedSign
        let size = source.Length
        if size < 2 then None
        else
            let contourSize = size - 1
            let rec tryAnchors previous visited = function
                | [] -> None
                | step :: rest ->
                    // Use the opposite vertex as the start. If the ring
                    // collapses or flips, try other parts of the contour.
                    let pivot = (previous + step) % size
                    let anchor, _ = furthestVertex 0 (size - 1) (fun index -> squaredPlanarDistance source.[pivot] source.[index])
                    if Set.contains anchor visited then tryAnchors anchor visited rest
                    else
                        let rotated = Array.init size (fun index -> source.[(anchor + index) % contourSize])
                        let reduced = simplifyPath squaredTolerance rotated
                        if planarRingAreaSign reduced = sign then Some reduced
                        elif visited.IsEmpty && (ring |> List.pairwise |> List.sumBy (fun (a, b) -> planarPointDistance a b)) < 3.0 * tolerance then None
                        else tryAnchors anchor (Set.add anchor visited) rest

            tryAnchors 0 Set.empty [ 0; size / 4; size / 8; size / 4 ]

    let line points =
        match simplifyPath squaredTolerance (List.toArray points) with
        | _ :: _ :: _ as simplified -> Some simplified
        | _ -> None

    let polygon = function
        | exterior :: holes ->
            simplifyRing 1 exterior
            |> Option.filter (fun ring -> ring.Length >= 4)
            |> Option.map (fun ring -> ring :: List.choose (simplifyRing -1) holes)
        | [] -> None

    let collection wrap = function [] -> None | members -> Some(wrap members)
    let rec simplify (geometry: Geometry) =
        let shape =
            match geometry.Shape with
            | GEmpty -> None
            | GPoint _ | GMultiPoint _ -> Some geometry.Shape
            | GLineString points -> line points |> Option.map GLineString
            | GPolygon rings -> polygon rings |> Option.map GPolygon
            | GMultiLineString lines -> List.choose line lines |> collection GMultiLineString
            | GMultiPolygon polygons -> List.choose polygon polygons |> collection GMultiPolygon
            | GGeometryCollection members -> List.choose simplify members |> collection GGeometryCollection
        shape |> Option.map (fun shape -> { geometry with Shape = shape })

    simplify geometry

let private sphericalPointDistance radius toRadians (firstLatitude, firstLongitude) (secondLatitude, secondLongitude) =
    let firstLatitude, secondLatitude = toRadians firstLatitude, toRadians secondLatitude
    let firstLongitude, secondLongitude = toRadians firstLongitude, toRadians secondLongitude
    let latitudeDelta = secondLatitude - firstLatitude
    let longitudeDelta = secondLongitude - firstLongitude
    let haversine angle = sin (angle / 2.0) ** 2.0

    let centralHaversine =
        haversine latitudeDelta
        + cos firstLatitude * cos secondLatitude * haversine longitudeDelta

    let centralAngle = 2.0 * asin (sqrt (min 1.0 centralHaversine))
    radius * centralAngle

let internal minimumPointSetDistance pointDistance firstPoints secondPoints =
    let nearer current candidate =
        match current with
        | None -> Some candidate
        | Some distance -> Some(min distance candidate)

    firstPoints
    |> List.fold (fun minimum first ->
        secondPoints
        |> List.fold (fun minimum second -> pointDistance first second |> nearer minimum) minimum) None

let internal sphericalPointSetDistance radius toRadians firstPoints secondPoints =
    minimumPointSetDistance (sphericalPointDistance radius toRadians) firstPoints secondPoints

let private separateMultiplyAdd (factor, value, addend) = factor * value + addend

let private andoyerCosine multiplyAdd sin1 cos1 sin2 cos2 cosLongitude =
    multiplyAdd (sin1, sin2, cos1 * cos2 * cosLongitude)
    |> max -1.0
    |> min 1.0

// The Linux MySQL builds round both products before addition. Near a
// segment endpoint the last bit of the cosine can decide the projection.
let private platformMultiplyAdd =
    if usesPinnedLinuxGeographicRounding then separateMultiplyAdd else Math.FusedMultiplyAdd

[<Struct>]
type private GeographicEllipsoid =
    { Major: float
      Minor: float
      Flattening: float }

// Boost derives flattening from the two axes. Reusing the SRS's reciprocal
// directly can change the position of a near-coincident Newton iterate.
let private ellipsoidFromParameters major inverseFlattening =
    let minor = major * (1.0 - 1.0 / inverseFlattening)
    { Major = major; Minor = minor; Flattening = (major - minor) / major }

let private geographicEllipsoid referenceSystem =
    ellipsoidFromParameters referenceSystem.SemiMajorAxis.Value referenceSystem.InverseFlattening.Value

let private andoyerDistance multiplyAdd preserveTinyMeridians semiMajorAxis flattening first second =
    let firstLatitude, firstLongitude = first
    let secondLatitude, secondLongitude = second
    let longitudeDelta = secondLongitude - firstLongitude
    // Paired trigonometry preserves Boost's rounding at near-coincident endpoints.
    let struct (sinFirst, cosFirst) = Math.SinCos firstLatitude
    let struct (sinSecond, cosSecond) = Math.SinCos secondLatitude

    let cosineDistance = andoyerCosine multiplyAdd sinFirst cosFirst sinSecond cosSecond (cos longitudeDelta)

    let tinyMeridionalDistance =
        if preserveTinyMeridians && cosineDistance = 1.0 && firstLongitude = secondLongitude && firstLatitude <> secondLatitude then
            let eccentricitySquared = flattening * (2.0 - flattening)
            let middleLatitude = (firstLatitude + secondLatitude) / 2.0
            let scale = 1.0 - eccentricitySquared * sin middleLatitude ** 2.0
            let meridianRadius = semiMajorAxis * (1.0 - eccentricitySquared) / (scale * sqrt scale)
            Some(meridianRadius * abs (secondLatitude - firstLatitude))
        else None

    let angularDistance = acos cosineDistance
    let sineDistance = sin angularDistance
    let squaredDifference = (sinFirst - sinSecond) ** 2.0
    let squaredSum = (sinFirst + sinSecond) ** 2.0
    let oneMinusCosine = 1.0 - cosineDistance
    let onePlusCosine = 1.0 + cosineDistance

    let firstCorrection =
        if abs oneMinusCosine <= machineEpsilon then
            0.0
        else
            (angularDistance + 3.0 * sineDistance) / oneMinusCosine

    let secondCorrection =
        if abs onePlusCosine <= machineEpsilon then
            0.0
        else
            (angularDistance - 3.0 * sineDistance) / onePlusCosine

    let flatteningCorrection =
        -flattening / 4.0 * (firstCorrection * squaredDifference + secondCorrection * squaredSum)

    tinyMeridionalDistance
    |> Option.defaultValue (semiMajorAxis * (angularDistance + flatteningCorrection))
let private geographicInverseDistanceRadians preserveTinyMeridians referenceSystem first second =
    match referenceSystem.SemiMajorAxis, referenceSystem.InverseFlattening with
    | Some major, Some inverseFlattening ->
        andoyerDistance Math.FusedMultiplyAdd preserveTinyMeridians major (1.0 / inverseFlattening) first second
    | _ -> invalidArg (nameof referenceSystem) "a geographic reference system requires an ellipsoid"

let private geographicPointDistanceRadians = geographicInverseDistanceRadians true

/// MySQL converts each geographic coordinate with its SRS angular unit before
/// calling Boost's Andoyer strategy.
let internal geographicPointDistance referenceSystem (firstLatitude, firstLongitude) (secondLatitude, secondLongitude) =
    geographicPointDistanceRadians referenceSystem
        (mysqlRadians firstLatitude, mysqlRadians firstLongitude)
        (mysqlRadians secondLatitude, mysqlRadians secondLongitude)

let private geographicAzimuthsUsing multiplyAdd subtractProduct flattening (struct (sin1, cos1)) (struct (sin2, cos2)) (struct (sinLongitude, cosLongitude)) =
    let cosineDistance = andoyerCosine multiplyAdd sin1 cos1 sin2 cos2 cosLongitude
    let angularDistance = acos cosineDistance
    let sineDistance = sin angularDistance

    if abs sineDistance < 1e-15 then
        if cosineDistance >= 0.0 then 0.0, 0.0
        elif abs (sin1 - 1.0) > 1e-15 then 0.0, Math.PI
        else Math.PI, 0.0
    else
        let firstAngle, firstAdjustment =
            if abs cos2 < 1e-15 then
                (if sin2 < 0.0 then Math.PI else 0.0), 0.0
            else
                let denominator = subtractProduct cos1 (sin2 / cos2) (sin1 * cosLongitude)
                let angle = atan2 sinLongitude denominator
                angle, flattening / 2.0 * (cos1 * cos1) * sin (2.0 * angle)

        let secondAngle, secondAdjustment =
            if abs cos1 < 1e-15 then
                (if sin1 < 0.0 then Math.PI else 0.0), 0.0
            else
                let denominator = subtractProduct cos2 (sin1 / cos1) (sin2 * cosLongitude)
                let angle = atan2 sinLongitude denominator
                angle, flattening / 2.0 * (cos2 * cos2) * sin (2.0 * angle)

        let clamp angle correction azimuth =
            if angle >= 0.0 then
                if correction >= 0.0 then max 0.0 azimuth else min Math.PI azimuth
            elif correction <= 0.0 then min 0.0 azimuth
            else max -Math.PI azimuth
        // Both corrections use the same rounded angular ratio.
        let factor = angularDistance / sineDistance
        let firstCorrection = multiplyAdd (secondAdjustment, factor, -firstAdjustment)
        let reverseCorrection = multiplyAdd (-firstAdjustment, factor, secondAdjustment)
        let forward = clamp firstAngle firstCorrection (firstAngle - firstCorrection)
        let reverse =
            (if secondAngle >= 0.0 then Math.PI - secondAngle else -Math.PI - secondAngle)
            - reverseCorrection
            |> clamp secondAngle reverseCorrection
        forward, reverse

// The line strategies retain the native oracle's contracted denominator.
let private fusedSubtractProduct factor value subtract =
    Math.FusedMultiplyAdd(factor, value, -subtract)

let private separateSubtractProduct factor value subtract = factor * value - subtract

let private platformSubtractProduct =
    if usesPinnedLinuxGeographicRounding then separateSubtractProduct else fusedSubtractProduct

let private geographicAzimuthsFromRadiansWith multiplyAdd subtractProduct flattening latitude1 latitude2 longitudeDelta =
    geographicAzimuthsUsing multiplyAdd subtractProduct flattening
        (struct (sin latitude1, cos latitude1))
        (struct (sin latitude2, cos latitude2))
        (struct (sin longitudeDelta, cos longitudeDelta))

let private geographicAzimuthsFromRadians = geographicAzimuthsFromRadiansWith Math.FusedMultiplyAdd

/// Geographic line interpolation pairs the Andoyer azimuth with the
/// segment distance and the first-order Thomas direct point.
let private geographicSegmentAzimuthsFromRadians =
    geographicAzimuthsFromRadians fusedSubtractProduct

let private geographicTurnAzimuths flattening (latitude1, longitude1) (latitude2, longitude2) =
    // Paired trigonometry matches the native side strategy's rounding.
    // A single bit can keep a short, nonzero segment's azimuth intact.
    geographicAzimuthsUsing platformMultiplyAdd platformSubtractProduct flattening
        (Math.SinCos latitude1)
        (Math.SinCos latitude2)
        (Math.SinCos(longitude2 - longitude1))

let private geographicTurnAzimuth flattening first last =
    geographicTurnAzimuths flattening first last |> fst

let private geographicSegmentAzimuthsUsing azimuths flattening (latitude1, firstLongitude) (latitude2, secondLongitude) =
    azimuths flattening latitude1 latitude2 (secondLongitude - firstLongitude)

let private geographicSegmentAzimuthsRadians = geographicSegmentAzimuthsUsing geographicSegmentAzimuthsFromRadians

let private geographicSegmentAzimuths flattening (firstLatitude, firstLongitude) (secondLatitude, secondLongitude) =
    geographicSegmentAzimuthsFromRadians flattening
        (radians firstLatitude) (radians secondLatitude) (radians (secondLongitude - firstLongitude))

let private geographicSegmentAzimuth flattening first second =
    geographicSegmentAzimuths flattening first second |> fst

let private platformAzimuths =
    geographicSegmentAzimuthsUsing (geographicAzimuthsFromRadiansWith platformMultiplyAdd platformSubtractProduct)

// The Thomas direct step is shared by line interpolation and distance.
// Interpolation retains its original arithmetic and angular units.
let private geographicDirectPoint multiplyAdd semiMajorAxis flattening (firstLatitude, firstLongitude) azimuth distance =
    let latitude1, azimuth12, flipped =
        let latitude = firstLatitude
        if azimuth > Math.PI / 2.0 then -latitude, Math.PI - azimuth, true
        elif azimuth < -Math.PI / 2.0 then -latitude, -Math.PI - azimuth, true
        else latitude, azimuth, false

    let reducedLatitude = atan ((1.0 - flattening) * tan latitude1)
    // The paired evaluation matters when the projected point is within
    // centimetres of the query and the next inverse can round to zero.
    let struct (sinReduced, cosReduced) = Math.SinCos reducedLatitude
    let sinAzimuth, cosAzimuth = sin azimuth12, cos azimuth12
    let m = cosReduced * sinAzimuth
    let n = cosReduced * cosAzimuth
    let c1 = flattening * m
    let c2 = flattening * (1.0 - m * m) / 4.0
    let divisor = multiplyAdd (-c1, m, 1.0 - 2.0 * c2)
    let p = c2 / divisor
    let sinTheta0 = sin (acos m)
    let cosSigma1 = if abs sinTheta0 < 1e-15 then 1.0 else max -1.0 (min 1.0 (sinReduced / sinTheta0))
    let sigma1 = acos cosSigma1
    let d = distance / (semiMajorAxis * divisor)
    let u = 2.0 * (sigma1 - d)
    let cosineD, sineD = cos d, sin d
    let cosineU, sineU = cos u, sin u
    let v = multiplyAdd (cosineU, cosineD, -sineU * sineD)
    let deltaSigma = d - 2.0 * p * v * multiplyAdd (-2.0 * p, cosineU, 1.0) * sineD
    let sinDelta, cosDelta = sin deltaSigma, cos deltaSigma
    let reverseAzimuth = atan2 m (multiplyAdd (n, cosDelta, -sinReduced * sinDelta))
    let reverseAzimuth =
        if not flipped then reverseAzimuth
        elif abs reverseAzimuth < 1e-15 then if azimuth >= 0.0 then Math.PI else -Math.PI
        elif reverseAzimuth > 0.0 then Math.PI - reverseAzimuth
        else -Math.PI - reverseAzimuth

    let longitudeDelta =
        atan2 (sinDelta * sinAzimuth) (multiplyAdd (cosReduced, cosDelta, -sinReduced * sinDelta * cosAzimuth))
        - c1 * deltaSigma
    let longitude = firstLongitude + longitudeDelta
    let longitude =
        if longitude > Math.PI then longitude - 2.0 * Math.PI
        elif longitude <= -Math.PI then longitude + 2.0 * Math.PI
        else longitude

    let tangentReducedLatitude =
        if abs m >= 1e-15 then
            multiplyAdd (sinReduced, cosDelta, n * sinDelta) * sin reverseAzimuth / m
        else
            let sigma2 = (2.0 * sigma1 - deltaSigma) - sigma1
            let struct (sinSigma, cosSigma) = Math.SinCos sigma2
            cosSigma / abs sinSigma
    let latitude = atan (tangentReducedLatitude / (1.0 - flattening))
    let latitude = if flipped then -latitude else latitude
    latitude, longitude

let internal geographicPointAlong referenceSystem (firstLatitude, firstLongitude) (secondLatitude, secondLongitude) distance =
    let first = radians firstLatitude, radians firstLongitude
    let second = radians secondLatitude, radians secondLongitude
    let flattening = 1.0 / referenceSystem.InverseFlattening.Value
    let azimuth = geographicSegmentAzimuthsRadians flattening first second |> fst
    let latitude, longitude =
        geographicDirectPoint separateMultiplyAdd referenceSystem.SemiMajorAxis.Value flattening first azimuth distance
    latitude * 180.0 / Math.PI, longitude * 180.0 / Math.PI

[<RequireQualifiedAccess>]
type internal GeographicPointPosition =
    | Outside
    | Interior
    | Boundary

// The boundary of a multiline consists of endpoints of odd multiplicity.
let private geographicLineContact matches lines =
    let endpoints = function
        | [] -> 0
        | first :: _ as line ->
            (if matches first then 1 else 0) + (if matches (List.last line) then 1 else 0)
    if List.sumBy endpoints lines % 2 = 0 then GeographicPointPosition.Interior
    else GeographicPointPosition.Boundary

// Turn and overlay calculations require alignment from both ends of a
// segment. SQL point predicates follow the directed path winding below.
let private geographicAlignedLinePosition referenceSystem point lines =
    let flattening = 1.0 / referenceSystem.InverseFlattening.Value
    let azimuthAligned start endpoint query =
        let segmentAzimuth = geographicSegmentAzimuth flattening start endpoint
        let queryAzimuth = geographicSegmentAzimuth flattening start query
        let difference = queryAzimuth - segmentAzimuth
        let difference =
            if difference > Math.PI then difference - 2.0 * Math.PI
            elif difference <= -Math.PI then difference + 2.0 * Math.PI
            else difference
        // Boost's geographic side strategy compares azimuths at machine precision.
        abs difference <= machineEpsilon
    let onSegment start endpoint =
        point <> start && point <> endpoint
        && azimuthAligned start endpoint point
        && azimuthAligned endpoint start point
    let onInterior =
        lines
        |> List.exists (List.pairwise >> List.exists (fun (start, endpoint) -> onSegment start endpoint))
    if onInterior then GeographicPointPosition.Interior
    elif lines |> List.exists (List.contains point) then geographicLineContact ((=) point) lines
    else GeographicPointPosition.Outside

let private sampleGeographicSegment referenceSystem start endpoint =
    let length = geographicPointDistance referenceSystem start endpoint
    let steps = max 1 (min 256 (int (ceil (length / 25000.0))))
    Array.init (steps + 1) (fun index ->
        if index = 0 then start
        elif index = steps then endpoint
        else geographicPointAlong referenceSystem start endpoint (length * float index / float steps))

let private boostGeoEqual first second =
    abs (first - second) <= machineEpsilon * max 1.0 (max (abs first) (abs second))

let private equalGeographicCoordinates (latitude, longitude) (otherLatitude, otherLongitude) =
    boostGeoEqual latitude otherLatitude && boostGeoEqual longitude otherLongitude

let private normalizedLongitude delta =
    let value = delta % 360.0
    if value > 180.0 then value - 360.0
    elif value <= -180.0 then value + 360.0
    else value

let private longitudeDistance first second = normalizedLongitude (second - first)
let private longitudeEqual first second = boostGeoEqual (longitudeDistance first second) 0.0

let private normalizedLongitudeRadians delta =
    let period = 2.0 * Math.PI
    let value = delta % period
    if value > Math.PI then value - period
    elif value <= -Math.PI then value + period
    else value

let private geographicAzimuthSide azimuth baseline =
    let delta = normalizedLongitudeRadians (azimuth - baseline)
    if boostGeoEqual delta 0.0 || boostGeoEqual (abs delta) Math.PI then 0
    else -Math.Sign delta

let private geographicBearingSide flattening first last point =
    let azimuth = geographicTurnAzimuth flattening first
    geographicAzimuthSide (azimuth point) (azimuth last)

let private longitudeDistanceRadians first second = normalizedLongitudeRadians (second - first)
let private longitudeEqualRadians first second = boostGeoEqual (longitudeDistanceRadians first second) 0.0

let private andoyerInverse ellipsoid first second =
    if equalGeographicCoordinates first second then 0.0
    else andoyerDistance platformMultiplyAdd false ellipsoid.Major ellipsoid.Flattening first second

let private projectionAzimuths flattening first second =
    if equalGeographicCoordinates first second then 0.0, 0.0
    else geographicTurnAzimuths flattening first second

let private vertexDistanceRadians ellipsoid first second =
    let firstLatitude, firstLongitude = first
    let secondLatitude, secondLongitude = second

    // A meridian arc can be nonzero even when the latitudes compare equal
    // at machine precision. Preserve it when seeding a segment projection.
    let south, north = min firstLatitude secondLatitude, max firstLatitude secondLatitude
    let longitudeDelta = longitudeDistanceRadians firstLongitude secondLongitude
    let pole = Math.PI / 2.0
    let sameMeridian =
        boostGeoEqual longitudeDelta 0.0 || (boostGeoEqual south (-pole) && boostGeoEqual north pole)

    if sameMeridian || boostGeoEqual (abs longitudeDelta) Math.PI then
        let n = ellipsoid.Flattening / (2.0 - ellipsoid.Flattening)
        let scale = ellipsoid.Major / (1.0 + n)
        // Round each arc separately before subtracting close latitudes.
        let arc latitude = scale * (latitude - 1.5 * n * sin (2.0 * latitude))
        if sameMeridian then
            arc north - arc south
        else
            let poleArc = if south + north < 0.0 then -(arc pole) else arc pole
            abs (2.0 * poleArc - arc south - arc north)
    else andoyerInverse ellipsoid first second

let internal geographicVertexDistance referenceSystem first second =
    vertexDistanceRadians (geographicEllipsoid referenceSystem)
        (geographicPointRadians first) (geographicPointRadians second)

// Boost projects onto a bounded great-circle segment before refining on
// the ellipsoid. Keep the haversines until the final angle conversion.
let private sphericalProjection radius (lat1, lon1) (lat2, lon2) (lat3, lon3) =
    let haversine lat lon otherLat otherLon =
        platformMultiplyAdd (cos lat * cos otherLat, sin ((otherLon - lon) / 2.0) ** 2.0,
                             sin ((otherLat - lat) / 2.0) ** 2.0)
    let bearing lat lon otherLat otherLon =
        let struct (sinDelta, cosDelta) = Math.SinCos(otherLon - lon)
        let struct (sinLat, cosLat) = Math.SinCos lat
        let struct (sinOther, cosOther) = Math.SinCos otherLat
        atan2 (sinDelta * cosOther)
            (platformMultiplyAdd (cosLat, sinOther, -sinLat * cosOther * cosDelta))

    let forward = bearing lat1 lon1 lat2 lon2
    let delta = lon2 - lon1
    let reverse =
        atan2 (sin delta * cos lat1) (sin lat2 * cos lat1 * cos delta - cos lat2 * sin lat1) - Math.PI
    let fromStart = bearing lat1 lon1 lat3 lon3 - forward
    let fromEnd = bearing lat2 lon2 lat3 lon3 - reverse
    let toPoint = haversine lat1 lon1 lat3 lon3
    let crossTrack =
        // A zero-length segment on the sphere takes its first endpoint.
        if boostGeoEqual (haversine lat1 lon1 lat2 lon2) 0.0 then toPoint
        elif cos fromStart > 0.0 && cos fromEnd > 0.0 then
            let sine = sin fromStart
            let projected = toPoint * sine
            let d = projected * (sine - projected)
            d / (0.5 + sqrt (max 0.0 (0.25 - d)))
        else
            min toPoint (haversine lat2 lon2 lat3 lon3)

    let distance h = 2.0 * radius * asin (sqrt (min 1.0 h))
    let fraction = cos (distance toPoint / radius) / cos (distance crossTrack / radius)
    let along = radius * acos (max -1.0 (min 1.0 fraction))
    let struct (sinAzimuth, cosAzimuth) = Math.SinCos forward
    let struct (sinLat, cosLat) = Math.SinCos lat1
    let norm = sqrt (platformMultiplyAdd (cosAzimuth, cosAzimuth, sinAzimuth * sinAzimuth * sinLat * sinLat))
    let equatorialAzimuth = atan2 (sinAzimuth * cosLat) norm
    let sigma1 = atan2 sinLat (cosAzimuth * cosLat)
    let sigma2 = sigma1 + along / radius
    let struct (s, c) = Math.SinCos equatorialAzimuth
    let struct (sin2, cos2) = Math.SinCos sigma2
    let norm2 = sqrt (platformMultiplyAdd (c * c * cos2, cos2, s * s))
    let latitude = atan2 (c * sin2) norm2
    let struct (sin1, cos1) = Math.SinCos sigma1
    latitude, lon1 + atan2 (s * sin2) cos2 - atan2 (s * sin1) cos1

let private crossTrackCorrection ellipsoid onLatitude pointLatitude forward reverse angle =
    let flattening = ellipsoid.Flattening
    let minor = ellipsoid.Minor
    let struct (sinLat1, cosLat1) = Math.SinCos onLatitude
    let struct (sinLat2, cosLat2) = Math.SinCos pointLatitude
    let oneMinus = 1.0 - flattening
    let sinBet1, unnormalizedCosBet1 = oneMinus * sinLat1, cosLat1
    let sinBet2, unnormalizedCosBet2 = oneMinus * sinLat2, cosLat2
    let normalize x y =
        let norm = sqrt (x * x + y * y)
        x / norm, y / norm
    let sinBet1, cosBet1 = normalize sinBet1 unnormalizedCosBet1
    let sinBet2, cosBet2 = normalize sinBet2 unnormalizedCosBet2
    let struct (sinForward, cosForward) = Math.SinCos forward
    let sinSig1, cosSig1 = normalize sinBet1 (cosForward * cosBet1)
    let sinSig2, cosSig2 = normalize sinBet2 (cos reverse * cosBet2)
    let sinAlp0 = sinForward * cosBet1
    let cosAlp0Squared = 1.0 - sinAlp0 * sinAlp0
    let sinSigma = platformMultiplyAdd (cosSig1, sinSig2, -sinSig1 * cosSig2)
    let cosSigma = platformMultiplyAdd (cosSig1, cosSig2, sinSig1 * sinSig2)
    let sigma = atan2 sinSigma cosSigma
    let j12 = cosAlp0Squared * flattening
              * (sigma - ((2.0 * cosSig2 * sinSig2) - (2.0 * cosSig1 * sinSig1)) / 2.0)
    let eccentricity = flattening * (2.0 - flattening)
    let ep2 = eccentricity / (oneMinus * oneMinus)
    let dn1 = sqrt (platformMultiplyAdd (ep2, sinBet1 * sinBet1, 1.0))
    let dn2 = sqrt (platformMultiplyAdd (ep2, sinBet2 * sinBet2, 1.0))
    // Keep Boost's grouping: the nearly equal terms can cancel to a
    // sub-metre reduced length near a geodesic endpoint.
    let reduced =
        (platformMultiplyAdd (dn2, cosSig1 * sinSig2, -dn1 * (sinSig1 * cosSig2))
         - cosSig1 * cosSig2 * j12) * minor
    let scale =
        let t = ep2 * (cosBet1 - cosBet2) * (cosBet1 + cosBet2) / (dn1 + dn2)
        cosSigma + (t * sinSig2 - cosSig2 * j12) * sinSig1 / dn1
    // Normalize the angle and its derivative together on the same branch.
    let derivative = if reduced = 0.0 then 0.0 else scale / reduced * sin angle
    let normalized, slope =
        if angle < -1.25 * Math.PI then angle + 1.5 * Math.PI, derivative
        elif angle > 1.25 * Math.PI then -angle + 1.5 * Math.PI, -derivative
        elif angle < 0.0 && angle > -0.75 * Math.PI then -angle - Math.PI / 2.0, -derivative
        else angle - Math.PI / 2.0, derivative
    if slope = 0.0 || normalized = 0.0 then None
    else Some(normalized / slope)

// The seed uses point distance, including the meridian arc. Each Newton
// trial uses the Andoyer inverse without converting back to degrees.
let private geographicCrossTrackDistance ellipsoid point start endpoint forward =
    let radius = (2.0 * ellipsoid.Major + ellipsoid.Minor) / 3.0
    let projected = sphericalProjection radius start endpoint point
    let seed = vertexDistanceRadians ellipsoid start projected
    let azimuths = projectionAzimuths ellipsoid.Flattening
    let direct = geographicDirectPoint platformMultiplyAdd ellipsoid.Major ellipsoid.Flattening start forward
    let rec refine remaining previous position =
        let candidate = direct position
        let distance = andoyerInverse ellipsoid candidate point
        if distance >= previous then previous
        elif distance = 0.0 || remaining = 0 then distance
        else
            let towardPoint, reverse = azimuths candidate point
            let towardEnd = azimuths candidate endpoint |> fst
            let angle = towardPoint - towardEnd
            match crossTrackCorrection ellipsoid (fst candidate) (fst point) towardPoint reverse angle with
            | Some step when Double.IsFinite step -> refine (remaining - 1) distance (position - step)
            | _ -> distance
    refine 100 Double.PositiveInfinity seed

let private geographicProjectedDistance ellipsoid point start endpoint =
    // Boost orders endpoints by longitude, then starts same-longitude
    // meridian segments at the latitude with smaller absolute value.
    let start, endpoint =
        let startLatitude, startLongitude = start
        let endLatitude, endLongitude = endpoint
        if startLongitude > endLongitude
           || (startLongitude = endLongitude && abs startLatitude > abs endLatitude) then
            endpoint, start
        else start, endpoint
    let latitude, longitude = point
    let startLatitude, startLongitude = start
    let endLatitude, endLongitude = endpoint
    let vertexDistance = vertexDistanceRadians ellipsoid point
    let inverse = andoyerInverse ellipsoid
    let azimuths = projectionAzimuths ellipsoid.Flattening

    if boostGeoEqual startLatitude 0.0 && boostGeoEqual endLatitude 0.0
       && not (boostGeoEqual (endLongitude - startLongitude) Math.PI) then
        if longitude <= startLongitude then vertexDistance start
        elif longitude >= endLongitude then vertexDistance endpoint
        else vertexDistance (startLatitude, longitude)
    elif inverse start endpoint = 0.0 then vertexDistance start
    else
        let forward, reverse = azimuths start endpoint
        let fromStart = (azimuths start point |> fst) - forward
        let fromEnd = (azimuths endpoint point |> fst) - reverse + Math.PI
        // The sign of the projected distance selects the closest endpoint.
        // A rounded zero still proceeds to refinement for an interior point.
        if startLongitude = endLongitude && boostGeoEqual fromStart 0.0
           && min startLatitude endLatitude <= latitude && latitude <= max startLatitude endLatitude then 0.0
        elif cos fromStart * inverse start point < 0.0 then vertexDistance start
        elif cos fromEnd * inverse endpoint point < 0.0 then vertexDistance endpoint
        else geographicCrossTrackDistance ellipsoid point start endpoint forward

let private geographicPointSegmentDistance referenceSystem point start endpoint =
    // An inverse calculation can round identical coordinates to a nonzero
    // distance. Resolve exact incidence before projecting onto the geodesic.
    if point = start || point = endpoint then 0.0
    elif start = endpoint then geographicVertexDistance referenceSystem point start
    else
        geographicProjectedDistance (geographicEllipsoid referenceSystem) (geographicPointRadians point)
            (geographicPointRadians start) (geographicPointRadians endpoint)

let internal geographicPointLineDistance referenceSystem point lines =
    lines
    |> List.collect List.pairwise
    |> List.fold (fun minimum (start, endpoint) ->
        let distance = geographicPointSegmentDistance referenceSystem point start endpoint
        Some(match minimum with None -> distance | Some current -> min current distance)) None

// MySQL corrects WKB geographic rings with Boost's ellipsoidal area strategy.
// This retains its Andoyer spherical term and prime-meridian correction for
// ring direction; the ellipsoidal series correction is not needed for the
// audited direction corpus but remains a near-degenerate edge to validate.
let private geographicRingAreaSign referenceSystem ring =
    let flattening = referenceSystem.InverseFlattening |> Option.map (fun value -> 1.0 / value) |> Option.defaultValue 0.0
    let shortSegmentThreshold =
        referenceSystem.SemiMajorAxis
        |> Option.map (fun major -> (2.0 * major + major * (1.0 - flattening)) / 3.0 / 638.0)
        |> Option.defaultValue 0.0
    let crossesPrimeMeridian firstLongitude secondLongitude =
        let delta = normalizedLongitude (secondLongitude - firstLongitude)
        if boostGeoEqual (abs delta) 180.0 then true
        else
            let positive longitude =
                let value = longitude % 360.0
                if value < 0.0 then value + 360.0 else value
            let first, second = positive firstLongitude, positive secondLongitude
            max first second > 180.0 && min first second < 180.0 && abs (first - second) > 180.0
    let sum, crossings =
        ring
        |> List.pairwise
        |> List.fold (fun (sum, crossings) ((firstLatitude, firstLongitude), (secondLatitude, secondLongitude)) ->
            let first = firstLatitude, firstLongitude
            let second = secondLatitude, secondLongitude
            let longitudeDelta = normalizedLongitude (secondLongitude - firstLongitude)
            if boostGeoEqual firstLongitude secondLongitude then sum, crossings
            else
                let crossings = crossings + (if crossesPrimeMeridian firstLongitude secondLongitude then 1 else 0)
                let term =
                    if boostGeoEqual (abs longitudeDelta) 180.0 then Math.PI
                    elif boostGeoEqual firstLatitude 0.0 && boostGeoEqual secondLatitude 0.0 then 0.0
                    elif not (boostGeoEqual (abs firstLatitude) 90.0 || boostGeoEqual (abs secondLatitude) 90.0)
                         && geographicPointDistance referenceSystem first second < shortSegmentThreshold then
                        let firstTangent = tan (radians firstLatitude / 2.0)
                        let secondTangent = tan (radians secondLatitude / 2.0)
                        2.0 * atan ((firstTangent + secondTangent) / (1.0 + firstTangent * secondTangent)
                                    * tan (radians longitudeDelta / 2.0))
                    else
                        let forward, reverse = geographicSegmentAzimuths flattening first second
                        reverse - forward
                sum + term, crossings) (0.0, 0)
    let area =
        if crossings % 2 = 0 then sum
        else
            let polar = 2.0 * Math.PI * float (1 + crossings / 2) - abs sum
            if sum > 0.0 then -polar else polar
    // Boost's counterclockwise polygon trait negates the ring strategy result.
    -area

type private PolygonInteriorSide = InteriorOnLeft | InteriorOnRight

// Storage places the interior on the left. The turn strategy walks
// the opposite way, including on rings with zero signed area.
let private orientPolygonRing signedArea interior index ring =
    let area = signedArea ring
    let reversed = if index = 0 then area < 0.0 else area > 0.0
    let current = if reversed then InteriorOnRight else InteriorOnLeft
    if current = interior then ring else List.rev ring

let private geographicExteriorRing referenceSystem =
    orientPolygonRing (geographicRingAreaSign referenceSystem) InteriorOnLeft 0

let private orientGeographicPolygonRings referenceSystem =
    List.mapi (orientPolygonRing (geographicRingAreaSign referenceSystem) InteriorOnLeft)

let private geographicTurnRings referenceSystem =
    List.mapi (orientPolygonRing (geographicRingAreaSign referenceSystem) InteriorOnRight)

/// The first-order Andoyer strategy integrates an ellipsoidal correction
/// along each edge and adjusts the spherical excess for pole crossings.
let private geographicRingArea referenceSystem semiMajor inverseFlattening =
    let ellipsoid = ellipsoidFromParameters semiMajor inverseFlattening
    let semiMinor, flattening = ellipsoid.Minor, ellipsoid.Flattening
    let radiusRatio = semiMinor / semiMajor
    let eccentricitySquared = 1.0 - radiusRatio * radiusRatio
    let eccentricity = sqrt eccentricitySquared
    let secondEccentricitySquared = eccentricitySquared / (1.0 - eccentricitySquared)
    let majorSquared = semiMajor * semiMajor
    let authalicRadiusSquared =
        if boostGeoEqual eccentricitySquared 0.0 then majorSquared
        else majorSquared / 2.0 * (1.0 + (1.0 - eccentricitySquared) * Math.Atanh(eccentricity) / eccentricity)
    let thirdFlattening = flattening / (2.0 - flattening)
    let shortEdge = (2.0 * semiMajor + semiMinor) / 3.0 / 638.0
    // The pinned area strategy rounds both products before subtraction.
    let areaAzimuths = geographicAzimuthsFromRadians separateSubtractProduct flattening

    let correction latitude1 latitude2 azimuth1 azimuth2 =
        let reducedLatitude latitude =
            let tangent = tan latitude * (1.0 - flattening)
            let cosine = cos (atan tangent)
            tangent * cosine, cosine
        let sine1, cosine1 = reducedLatitude latitude1
        let sine2, cosine2 = reducedLatitude latitude2
        let sinEquatorialAzimuth = sin azimuth1 * cosine1
        let cosEquatorialAzimuthSquared = max 0.0 (1.0 - sinEquatorialAzimuth * sinEquatorialAzimuth)
        let scale = sqrt (1.0 + secondEccentricitySquared * cosEquatorialAzimuthSquared)
        let epsilon = (scale - 1.0) / (scale + 1.0)
        let first = (10.0 - 4.0 * thirdFlattening) / 15.0 - epsilon / 5.0
        let third = epsilon / 45.0
        let integral sineBeta cosineBeta azimuth =
            let x = cos azimuth * cosineBeta
            let cosine = x / Double.Hypot(x, sineBeta)
            // The first-order series has the first and third cosine harmonics.
            first + cosine * (first + third * (4.0 * cosine * cosine - 3.0))
        let integralDelta = integral sine2 cosine2 azimuth2 - integral sine1 cosine1 azimuth1
        sqrt cosEquatorialAzimuthSquared * sinEquatorialAzimuth * integralDelta

    let period = 2.0 * Math.PI
    let positive longitude = longitude - floor (longitude / period) * period
    let step (excess, ellipsoidal, crossings) (first, second) =
        let latitude1, longitude1 = first
        let latitude2, longitude2 = second
        if boostGeoEqual longitude1 longitude2 then excess, ellipsoidal, crossings
        else
            let delta = longitudeDistanceRadians longitude1 longitude2
            let halfTurn = abs delta = Math.PI
            let firstPositive, secondPositive = positive longitude1, positive longitude2
            let low, high = min firstPositive secondPositive, max firstPositive secondPositive
            let crossed = halfTurn || (high > Math.PI && low < Math.PI && high - low > Math.PI)
            let crossings = crossings + (if crossed then 1 else 0)
            if boostGeoEqual latitude1 0.0 && boostGeoEqual latitude2 0.0 then excess, ellipsoidal, crossings
            else
                let azimuth1, azimuth2 = areaAzimuths latitude1 latitude2 (longitude2 - longitude1)
                let pole latitude = abs latitude = Math.PI / 2.0
                let spherical =
                    if halfTurn then Math.PI
                    elif not (pole latitude1 || pole latitude2) && geographicPointDistanceRadians referenceSystem first second < shortEdge then
                        let t1, t2 = tan (latitude1 / 2.0), tan (latitude2 / 2.0)
                        2.0 * atan ((t1 + t2) / (1.0 + t1 * t2) * tan (delta / 2.0))
                    else azimuth2 - azimuth1
                excess + spherical, ellipsoidal + correction latitude1 latitude2 azimuth1 azimuth2, crossings

    fun ring ->
        let excess, correction, crossings =
            ring |> List.map geographicPointRadians |> List.pairwise |> List.fold step (0.0, 0.0, 0)
        let sphericalArea = authalicRadiusSquared * excess
        let correctionArea = eccentricitySquared * majorSquared * correction
        // A large correction signals loss of precision in the edge azimuths.
        let area =
            if abs (correctionArea / sphericalArea) > 0.01 then sphericalArea
            else sphericalArea + correctionArea
        if crossings % 2 = 0 then area
        else
            let polar = period * authalicRadiusSquared * float (1 + crossings / 2) - abs area
            if area > 0.0 then -polar else polar

let internal polygonalArea referenceSystem shape =
    let signedRingArea =
        match referenceSystem.SemiMajorAxis, referenceSystem.InverseFlattening with
        | Some major, Some inverseFlattening -> geographicRingArea referenceSystem major inverseFlattening
        | _ -> fun ring -> -(planarRingAreaTwice ring) / 2.0

    let ringArea isHole ring =
        // MySQL stores counterclockwise exteriors, then walks the ring in
        // reverse for area. Reversing the result's sign loses direction-
        // dependent rounding in the geographic edge integration.
        let measured = signedRingArea (List.rev ring)
        if (isHole && measured > 0.0) || (not isHole && measured < 0.0) then signedRingArea ring
        else measured

    let polygonArea = function
        | [] -> 0.0
        | exterior :: holes -> ringArea false exterior + (holes |> List.sumBy (ringArea true))

    match shape with
    | GPolygon rings -> Some(polygonArea rings)
    | GMultiPolygon polygons -> Some(List.sumBy polygonArea polygons)
    | _ -> None

[<RequireQualifiedAccess>]
type internal CentroidError = InvalidRing | Geographic

// MySQL determines winding at the leftmost, then lowest vertex. A zero
// turn there denotes a spike even when the rest of the ring has area.
let private orientCentroidRing counterclockwise ring =
    let vertices = List.toArray ring
    let last = vertices.Length - 2
    let corner =
        seq { 0 .. last }
        |> Seq.minBy (fun index ->
            Limits.checkQueryCancellation index
            vertices.[index])
    let x, y = vertices.[corner]
    let mutable before = if corner = 0 then last else corner - 1
    let mutable after = corner + 1
    while before > 0 && vertices.[before] = (x, y) do
        before <- before - 1
    while after <= last && vertices.[after] = (x, y) do
        after <- after + 1
    let u, v = vertices.[before]
    let p, q = vertices.[after]
    let turn = (x - u) * (q - y) - (p - x) * (y - v)
    if turn = 0.0 then None
    elif (turn > 0.0) = counterclockwise then Some ring
    else Some(List.rev ring)

let internal centroid referenceSystem shape =
    let geographic = referenceSystem.SemiMajorAxis.IsSome

    let firstVertex paths = paths |> List.head |> List.head

    let weightedCenter moment weightScale (x, y) paths =
        let translate (u, v) = u - x, v - y
        let weight, sumX, sumY =
            paths
            |> Seq.collect Seq.pairwise
            |> Seq.indexed
            |> Seq.fold (fun (weight, sumX, sumY) (index, (first, second)) ->
                Limits.checkQueryCancellation index
                let (u, v) as first = translate first
                let (p, q) as second = translate second
                let contribution, factor = moment first second
                weight + contribution, sumX + (u + p) * factor, sumY + (v + q) * factor) (0.0, 0.0, 0.0)
        let divisor = weightScale * weight
        if abs weight <= machineEpsilon || not (Double.IsFinite divisor) then firstVertex paths
        else x + sumX / divisor, y + sumY / divisor

    let lineMoment (x, y) (u, v) =
        let distance = planarPointDistance (x, y) (u, v)
        distance, distance / 2.0

    let areaMoment (x, y) (u, v) =
        let areaTwice = x * v - u * y
        areaTwice, areaTwice

    let areaCenter polygons =
        let oriented = polygons |> List.collect (List.mapi (fun index ring -> orientCentroidRing (index = 0) ring))
        match tryAllSome oriented with
        | None -> Error CentroidError.InvalidRing
        | Some _ when geographic -> Error CentroidError.Geographic
        | Some rings ->
            // Translating the polygon avoids cancellation in the signed
            // areas of small triangles far from the coordinate origin.
            Ok(Some(weightedCenter areaMoment 3.0 (firstVertex rings) rings))

    let rec compute = function
        | GPolygon rings -> areaCenter [ rings ]
        | GMultiPolygon polygons -> areaCenter polygons
        | _ when geographic -> Error CentroidError.Geographic
        | GEmpty -> Ok None
        | GPoint(x, y) -> Ok(Some(x, y))
        | GMultiPoint points ->
            let sumX, sumY =
                points
                |> Seq.indexed
                |> Seq.fold (fun (sumX, sumY) (index, (u, v)) ->
                    Limits.checkQueryCancellation index
                    sumX + u, sumY + v) (0.0, 0.0)
            let count = float points.Length
            Ok(Some(sumX / count, sumY / count))
        | GLineString points -> Ok(Some(weightedCenter lineMoment 1.0 (0.0, 0.0) [ points ]))
        | GMultiLineString lines -> Ok(Some(weightedCenter lineMoment 1.0 (0.0, 0.0) lines))
        | GGeometryCollection members ->
            let shapes = atomicShapes (GGeometryCollection members)
            match shapes |> List.choose (function GPolygon rings -> Some rings | _ -> None) with
            | _ :: _ as polygons -> compute (GMultiPolygon polygons)
            | [] ->
                match shapes |> List.choose (function GLineString points -> Some points | _ -> None) with
                | _ :: _ as lines -> compute (GMultiLineString lines)
                | [] ->
                    match shapes |> List.choose (function GPoint(x, y) -> Some(x, y) | _ -> None) with
                    | _ :: _ as points -> compute (GMultiPoint points)
                    | [] -> Ok None
    compute shape

let internal normalizePolygonWinding referenceSystem geometry =
    let orient =
        if referenceSystem.SemiMajorAxis.IsSome then orientGeographicPolygonRings referenceSystem
        else List.mapi (orientPolygonRing planarRingAreaTwice InteriorOnLeft)

    let rec normalize geometry =
        let shape =
            match geometry.Shape with
            | GPolygon rings -> GPolygon(orient rings)
            | GMultiPolygon polygons -> GMultiPolygon(List.map orient polygons)
            | GGeometryCollection members -> GGeometryCollection(List.map normalize members)
            | shape -> shape
        { geometry with Shape = shape }

    normalize geometry

[<RequireQualifiedAccess>]
type private GeographicRingRole =
    | Shell
    | Hole

let private geographicWindingPosition referenceSystem windingPoint path =
    let flattening = referenceSystem.InverseFlattening |> Option.map (fun value -> 1.0 / value) |> Option.defaultValue 0.0
    let pointLatitude, pointLongitude = windingPoint
    let mutable count = 0
    let mutable southCount = 0
    let mutable rawCount = 0
    let mutable antipodalCount = 0
    let mutable touches = false
    let side first second query =
        // Only compare endpoints after the winding test has selected the
        // edge. A near-equal longitude can still lie beyond its extent.
        if first = second || equalGeographicCoordinates query first || equalGeographicCoordinates query second then 0
        else geographicBearingSide flattening first second query
    for ((firstLatitude, firstLongitude), (secondLatitude, secondLongitude)) in List.pairwise path do
        let first = firstLatitude, firstLongitude
        let second = secondLatitude, secondLongitude
        if not touches then
            let firstStrict = longitudeEqualRadians firstLongitude pointLongitude
            let secondStrict = longitudeEqualRadians secondLongitude pointLongitude
            let antipodalLongitude = pointLongitude + (if pointLongitude <= 0.0 then Math.PI else -Math.PI)
            let firstAnti = longitudeEqualRadians firstLongitude antipodalLongitude
            let secondAnti = longitudeEqualRadians secondLongitude antipodalLongitude
            let mutable firstEqual = firstStrict || firstAnti
            let mutable secondEqual = secondStrict || secondAnti
            let antipodalSegment = boostGeoEqual (longitudeDistanceRadians firstLongitude secondLongitude) Math.PI
            if antipodalSegment then
                let equal = firstEqual || secondEqual || boostGeoEqual (abs pointLatitude) (Math.PI / 2.0)
                firstEqual <- equal
                secondEqual <- equal

            let mutable handled = false
            if longitudeDistanceRadians secondLongitude pointLongitude = 0.0 && boostGeoEqual (abs firstLatitude) (Math.PI / 2.0) then
                touches <- if firstLatitude < 0.0 then secondLatitude > pointLatitude else secondLatitude < pointLatitude
                handled <- touches
            if not handled && longitudeDistanceRadians firstLongitude pointLongitude = 0.0 && boostGeoEqual (abs secondLatitude) (Math.PI / 2.0) then
                touches <- if secondLatitude < 0.0 then firstLatitude > pointLatitude else firstLatitude < pointLatitude
                handled <- touches

            if not handled && firstEqual && secondEqual then
                if not antipodalSegment then
                    if min firstLatitude secondLatitude <= pointLatitude && pointLatitude <= max firstLatitude secondLatitude then
                        touches <- not firstAnti || not secondAnti
                elif firstLatitude + secondLatitude >= 0.0 then
                    touches <- (firstStrict && firstLatitude <= pointLatitude)
                               || (secondStrict && secondLatitude <= pointLatitude)
                               || boostGeoEqual pointLatitude (Math.PI / 2.0)
                else
                    touches <- (firstStrict && firstLatitude >= pointLatitude)
                               || (secondStrict && secondLatitude >= pointLatitude)
                               || boostGeoEqual pointLatitude (-Math.PI / 2.0)
                handled <- true

            if not handled then
                let firstPole = boostGeoEqual (abs firstLatitude) (Math.PI / 2.0)
                let secondPole = boostGeoEqual (abs secondLatitude) (Math.PI / 2.0)
                let delta = longitudeDistanceRadians firstLongitude secondLongitude
                let firstToPoint = longitudeDistanceRadians firstLongitude pointLongitude
                let direction = if delta < 0.0 then -1 else 1
                let crossings, isAnti =
                    if firstPole && secondPole then 0, false
                    elif antipodalSegment then (if firstToPoint < 0.0 then -2 else 2), false
                    elif firstEqual || secondEqual then
                        direction, longitudeEqualRadians (pointLongitude + Math.PI) (if firstEqual then firstLongitude else secondLongitude)
                    elif Math.Sign(firstToPoint) = Math.Sign(delta) && abs firstToPoint < abs delta then
                        2 * direction, false
                    else
                        let firstToAntipode = longitudeDistanceRadians firstLongitude (pointLongitude + Math.PI)
                        if Math.Sign(firstToAntipode) = Math.Sign(delta) && abs firstToAntipode < abs delta then
                            2 * direction, true
                        else 0, false

                if crossings <> 0 then
                    if isAnti then
                        southCount <- southCount - crossings
                        antipodalCount <- antipodalCount - crossings
                    else
                        let segmentSide =
                            if abs crossings = 1 then
                                let endpoint = if firstEqual then first else second
                                let latitude, longitude = endpoint
                                if boostGeoEqual pointLatitude latitude then 0
                                else
                                    let otherLongitude = normalizedLongitudeRadians (longitude + float direction * Math.PI / 180.0)
                                    side endpoint (latitude, otherLongitude) windingPoint
                            elif antipodalSegment then
                                Math.Sign(crossings) * (if firstLatitude + secondLatitude >= 0.0 then -1 else 1)
                            else side first second windingPoint
                        if segmentSide = 0 then touches <- true
                        else
                            if segmentSide * crossings > 0 then count <- count + crossings
                            rawCount <- rawCount + crossings

    if touches then GeographicPointPosition.Boundary
    else
        let winding =
            if rawCount > 0 && antipodalCount <> 0 then count + southCount
            else count
        if winding = 0 then GeographicPointPosition.Outside
        else GeographicPointPosition.Interior

let internal geographicPointLinePosition referenceSystem point lines =
    let query = geographicPointRadians point
    let onPath line =
        // An open path can contribute winding without containing the point.
        let path = List.map geographicPointRadians line
        geographicWindingPosition referenceSystem query path = GeographicPointPosition.Boundary
    if List.exists onPath lines then
        geographicLineContact (geographicPointRadians >> equalGeographicCoordinates query) lines
    else GeographicPointPosition.Outside

let private geographicRingPosition referenceSystem role point ring =
    let area = geographicRingAreaSign referenceSystem ring
    // Boost traverses each ring opposite its corrected storage order.
    // Shells and holes have opposite winding even with identical input.
    let followsStorageOrder = (area < 0.0) = (role = GeographicRingRole.Hole)
    let path = if followsStorageOrder then List.rev ring else ring
    geographicWindingPosition referenceSystem (geographicPointRadians point) (List.map geographicPointRadians path)

let private geographicPolygonPosition referenceSystem point rings =
    let position role = geographicRingPosition referenceSystem role point
    let rec outsideHoles = function
        | [] -> GeographicPointPosition.Interior
        | hole :: rest ->
            match position GeographicRingRole.Hole hole with
            | GeographicPointPosition.Interior -> GeographicPointPosition.Outside
            | GeographicPointPosition.Boundary -> GeographicPointPosition.Boundary
            | GeographicPointPosition.Outside -> outsideHoles rest

    match rings with
    | [] -> GeographicPointPosition.Outside
    | exterior :: holes ->
        match position GeographicRingRole.Shell exterior with
        | GeographicPointPosition.Interior -> outsideHoles holes
        | other -> other

let internal geographicPointPolygonPosition referenceSystem point polygons =
    let rec locate best = function
        | [] -> best
        | polygon :: rest ->
            match geographicPolygonPosition referenceSystem point polygon with
            | GeographicPointPosition.Interior -> GeographicPointPosition.Interior
            | GeographicPointPosition.Boundary -> locate GeographicPointPosition.Boundary rest
            | GeographicPointPosition.Outside -> locate best rest
    locate GeographicPointPosition.Outside polygons

let internal geographicPointPolygonDistance referenceSystem point polygons =
    match geographicPointPolygonPosition referenceSystem point polygons with
    | GeographicPointPosition.Outside -> geographicPointLineDistance referenceSystem point (List.concat polygons)
    | _ -> Some 0.0

let private geographicLineSegments lines = lines |> List.collect List.pairwise

let private geographicPointOnLineSegment referenceSystem point (start, endpoint) =
    geographicAlignedLinePosition referenceSystem point [ [ start; endpoint ] ]
    <> GeographicPointPosition.Outside

let private geographicSegmentsShareEndpoint (firstStart, firstEnd) (secondStart, secondEnd) =
    firstStart = secondStart || firstStart = secondEnd
    || firstEnd = secondStart || firstEnd = secondEnd

let private geographicIntersectionSpheroid referenceSystem =
    let major = referenceSystem.SemiMajorAxis.Value
    let minor = major * (1.0 - 1.0 / referenceSystem.InverseFlattening.Value)
    let flattening = 1.0 - minor / major
    { referenceSystem with SemiMajorAxis = Some 1.0; InverseFlattening = Some(1.0 / flattening) }, flattening

let private geographicSouthFirst (start, endpoint) =
    if fst start > fst endpoint then endpoint, start else start, endpoint

let private geographicLatitudeOrderedSegment segment =
    let start, endpoint = geographicSouthFirst segment
    geographicPointRadians start, geographicPointRadians endpoint

type private GeographicCrossingRounding =
    | ContractedCrossing
    | LinuxCrossing
    | TurnCrossing

let private geographicForwardBearing baseline azimuth =
    abs (normalizedLongitudeRadians (azimuth - baseline)) <= Math.PI / 2.0

// The intersection strategy measures sides from the southern endpoint.
// A point can align with the opposite tip yet have a distinct bearing.
let private geographicOrderedSides distance azimuth (origin, tip) =
    let baseline = azimuth origin tip
    fun point ->
        if equalGeographicCoordinates origin point || boostGeoEqual (distance origin point) 0.0 then 0
        else geographicAzimuthSide (azimuth origin point) baseline

// A rounded zero is on the arc for a solved crossing. An endpoint
// contact also needs a forward bearing, even at zero distance.
let private geographicArcReaches distance bearing (origin, tip) point =
    distance origin point <= distance origin tip
    && geographicForwardBearing (bearing origin tip) (bearing origin point)

let private geographicArcContains distance azimuth (start, endpoint, baseline) point =
    let offset = distance start point
    let along = if geographicForwardBearing baseline (azimuth start point) then offset else -offset
    // An inverse that rounds to signed zero is still on the segment.
    along >= 0.0 && along <= distance start endpoint

let private solveGeographicCrossing rounding flattening (a, b, firstAzimuth) (c, d, secondAzimuth) =
    let multiplyAdd, firstBearing, secondBearing =
        match rounding with
        | TurnCrossing -> platformMultiplyAdd, firstAzimuth, secondAzimuth
        | LinuxCrossing ->
            // A paired line/area turn can change ownership when the
            // initial bearing or spherical guess rounds differently.
            let bearing first last =
                geographicSegmentAzimuthsUsing (geographicAzimuthsFromRadians separateSubtractProduct)
                    flattening first last |> fst
            separateMultiplyAdd, bearing a b, bearing c d
        | ContractedCrossing -> Math.FusedMultiplyAdd, firstAzimuth, secondAzimuth
    GeographicIntersection.intersect multiplyAdd flattening a b firstBearing c d secondBearing

let private tryGeographicTurnCrossing flattening distance bearing (south, north) (low, high) =
    let source = south, north, bearing south north
    let target = low, high, bearing low high
    let onArc (a, b, _ as arc) point =
        equalGeographicCoordinates point a || equalGeographicCoordinates point b
        || geographicArcContains distance bearing arc point
    // A solution at a rounded endpoint belongs to that endpoint even
    // when the distance ratio lies just outside the segment.
    solveGeographicCrossing TurnCrossing flattening source target
    |> Option.filter (fun point -> onArc source point && onArc target point)
    |> Option.map (fun point ->
        [ south; north; low; high ]
        |> List.tryFind (equalGeographicCoordinates point)
        |> Option.defaultValue point)

let private tryGeographicSegmentCrossingWith rounding referenceSystem first second =
    if geographicSegmentsShareEndpoint first second then None
    else
        let normalized, flattening = geographicIntersectionSpheroid referenceSystem
        let a, b = geographicLatitudeOrderedSegment first
        let c, d = geographicLatitudeOrderedSegment second
        let azimuth start endpoint = geographicSegmentAzimuthsRadians flattening start endpoint |> fst
        let firstAzimuth, secondAzimuth = azimuth a b, azimuth c d
        let side baseline start point = geographicAzimuthSide (azimuth start point) baseline
        if side firstAzimuth a c * side firstAzimuth a d >= 0
           || side secondAzimuth c a * side secondAzimuth c b >= 0 then None
        else
            let source, target = (a, b, firstAzimuth), (c, d, secondAzimuth)
            let inside = geographicArcContains (geographicPointDistanceRadians normalized) azimuth
            solveGeographicCrossing rounding flattening source target
            |> Option.filter (fun point -> inside source point && inside target point)

let private tryGeographicSegmentCrossing = tryGeographicSegmentCrossingWith ContractedCrossing

let private lineAreaCrossingRounding =
    if usesPinnedLinuxGeographicRounding then LinuxCrossing else ContractedCrossing

let private tryGeographicLineAreaCrossing = tryGeographicSegmentCrossingWith lineAreaCrossingRounding

let private geographicSegmentsProperlyCross referenceSystem first second =
    tryGeographicSegmentCrossing referenceSystem first second |> Option.isSome

let private geographicSharedSegmentEndpoints referenceSystem ((a, b) as first) ((c, d) as second) =
    [ a; b; c; d ]
    |> List.distinct
    |> List.filter (fun point ->
        geographicPointOnLineSegment referenceSystem point first
        && geographicPointOnLineSegment referenceSystem point second)

[<Struct>]
type private GeographicBounds =
    { West: float
      East: float
      South: float
      North: float }

let private encloseGeographicBounds largerGap mergeIntervalEnd first rest =
    let half = Math.PI
    let period = 2.0 * half
    let intervals box =
        let width = box.East - box.West
        let west =
            if box.West < -half || box.West > half then normalizedLongitudeRadians box.West
            else box.West
        let east = if west = box.West then box.East else west + width
        if width >= period then [ -half, half ]
        elif east > half then [ west, half; -half, east - period ]
        else [ west, east ]

    let combined =
        rest |> List.fold (fun bounds next ->
            { West = min bounds.West next.West
              East = max bounds.East next.East
              South = min bounds.South next.South
              North = max bounds.North next.North }) first

    // The enclosing arc excludes the largest uncovered longitude gap.
    let west, east =
        let west, east = combined.West, combined.East
        if -half <= west && east <= half && east - west <= half then west, east
        else
            match first :: rest |> List.collect intervals |> List.sortBy fst with
            | [] -> west, east
            | (west, firstEast) :: rest ->
                let east, gap, left, right =
                    rest |> List.fold (fun (east, gap, left, right) (start, finish) ->
                        let nextEast = mergeIntervalEnd east finish
                        if largerGap (start - east) gap then nextEast, start - east, east, start
                        else nextEast, gap, left, right) (firstEast, 0.0, west, west)
                let wrapGap = period + west - east
                if gap > wrapGap && not (boostGeoEqual gap wrapGap) then right, left + period
                else west, east
    { combined with West = west; East = east }

let private mergeGeographicBounds first second =
    encloseGeographicBounds (>) max first [ second ]

let private geographicEdgeBoundsRadians flattening (first, second) =
    let half = Math.PI
    let quarter = half / 2.0
    let period = 2.0 * half
    let (latitude1, west), (latitude2, east) =
        if snd first <= snd second then first, second else second, first
    let (latitude1, west), (latitude2, east) =
        if east - west > half then (latitude2, east), (latitude1, west + period)
        else (latitude1, west), (latitude2, east)

    let south, north = min latitude1 latitude2, max latitude1 latitude2
    let south, north =
        if west = east then south, north
        else
            let firstAzimuth, lastAzimuth =
                geographicSegmentAzimuthsRadians flattening (latitude1, west) (latitude2, east)
            if min firstAzimuth lastAzimuth < quarter && quarter < max firstAzimuth lastAzimuth then
                // Clairaut's relation gives the latitude of the geodesic vertex.
                let azimuth = if latitude1 <= latitude2 then firstAzimuth else lastAzimuth
                let axisRatio = 1.0 - flattening
                let reducedLatitude = atan (axisRatio * tan south)
                let reducedVertex = acos (min 1.0 (abs (cos reducedLatitude * sin azimuth)))
                let vertex = atan (tan reducedVertex / axisRatio)
                if south + north < 0.0 then min south (-vertex), north
                else south, max north vertex
            else south, north
    { West = west; East = east; South = south; North = north }

let private geographicEdgeBounds flattening (first, second) =
    geographicEdgeBoundsRadians flattening (geographicPointRadians first, geographicPointRadians second)

let private geographicSectionExpansion = 1000.0

let private expandGeographicBounds latitudeScale bounds =
    let margin scale value = scale * machineEpsilon * max 1.0 (abs value)
    { West = bounds.West - margin geographicSectionExpansion bounds.West
      East = bounds.East + margin geographicSectionExpansion bounds.East
      South = bounds.South - margin latitudeScale bounds.South
      North = bounds.North + margin latitudeScale bounds.North }

let private geographicSectionBounds flattening edges =
    edges
    |> List.map (geographicEdgeBounds flattening)
    |> List.reduce mergeGeographicBounds
    |> expandGeographicBounds geographicSectionExpansion

let private normalizeSpheroidalLongitude longitude =
    let halfTurn = Math.PI
    let period = 2.0 * halfTurn
    // Box strategies normalize the signed difference around the antimeridian
    // before translating it. The evaluation order affects rounded edge ties.
    if boostGeoEqual (abs longitude) halfTurn then halfTurn
    elif longitude > halfTurn then
        let normalized = (longitude + halfTurn) % period - halfTurn
        if boostGeoEqual normalized (-halfTurn) then halfTurn else normalized
    elif longitude < -halfTurn then (longitude - halfTurn) % period + halfTurn
    else longitude

let private geographicBoundsLongitudeOffset first second =
    let period = 2.0 * Math.PI
    let signed = normalizeSpheroidalLongitude (second - first)
    if signed < 0.0 then signed + period else signed

let private geographicBoundsIntersect a b =
    let period = 2.0 * Math.PI
    let width = a.East - a.West
    let otherWidth = b.East - b.West
    let shifted = a.West + geographicBoundsLongitudeOffset a.West b.West
    let wrappedEnd = shifted - period + otherWidth
    let westEnd = if abs (wrappedEnd - b.East) < Math.PI then b.East else wrappedEnd
    b.South <= a.North && a.South <= b.North
    && (width >= period || otherWidth >= period || shifted <= a.East || a.West <= westEnd)

let private geographicRingWithoutRepeatedNeighbors ring =
    ring
    |> List.fold (fun points point ->
        match points with
        | previous :: _ when previous = point -> points
        | _ -> point :: points) []
    |> List.rev

let private geographicPathIsSimple referenceSystem closed points =
    let segments = points |> List.pairwise |> List.toArray
    let last = segments.Length - 1
    let invalidPair firstIndex secondIndex =
        let (a, b) as first = segments.[firstIndex]
        let (c, d) as second = segments.[secondIndex]
        let adjacent = secondIndex = firstIndex + 1 || (closed && firstIndex = 0 && secondIndex = last)
        let invalidContact point (start, endpoint) =
            match geographicAlignedLinePosition referenceSystem point [ [ start; endpoint ] ] with
            | GeographicPointPosition.Outside -> false
            | GeographicPointPosition.Interior -> true
            | GeographicPointPosition.Boundary -> not adjacent
        (a = d && b = c)
        || geographicSegmentsProperlyCross referenceSystem first second
        || invalidContact a second
        || invalidContact b second
        || invalidContact c first
        || invalidContact d first
    seq {
        for first in 0 .. last do
            for second in first + 1 .. last do
                yield first, second
    }
    |> Seq.mapi (fun index (first, second) ->
        Limits.checkQueryCancellation index
        invalidPair first second)
    |> Seq.exists id
    |> not

let private geographicSimpleRingIsValid referenceSystem ring =
    // Count the closing edge too. Angular equality is not transitive, so
    // compare each candidate with the last vertex that started an edge.
    let rec hasEdges remaining start points =
        match points with
        | [] -> false
        | point :: rest ->
            let next = geographicPointRadians point
            if equalGeographicCoordinates start next then hasEdges remaining start rest
            else remaining = 1 || hasEdges (remaining - 1) next rest

    List.length ring >= 4
    && List.head ring = List.last ring
    && hasEdges 3 (geographicPointRadians (List.head ring)) (List.tail ring)
    && geographicPathIsSimple referenceSystem true ring

let private tryValidateGeographicRing referenceSystem ring =
    // Equal neighbors are allowed. Drop their zero-length edges before either
    // testing adjacency or comparing boundaries.
    let ring = geographicRingWithoutRepeatedNeighbors ring
    if geographicSimpleRingIsValid referenceSystem ring then Some ring else None

let private tryPrepareGeographicParts prepare parts =
    let rec collect prepared = function
        | [] -> Some(List.rev prepared)
        | part :: rest ->
            match prepare part with
            | Some part -> collect (part :: prepared) rest
            | None -> None
    collect [] parts

/// Bearings from the contact toward the preceding and following CCW neighbors.
let private geographicRingDirections referenceSystem point ring =
    let flattening = 1.0 / referenceSystem.InverseFlattening.Value
    let origin = geographicPointRadians point
    let bearing other = geographicSegmentAzimuthsRadians flattening origin (geographicPointRadians other) |> fst
    let segments = List.pairwise ring
    let incoming = segments |> List.tryPick (fun (a, b) -> if b = point && a <> point then Some(bearing a) else None)
    let outgoing = segments |> List.tryPick (fun (a, b) -> if a = point && b <> point then Some(bearing b) else None)
    match incoming, outgoing with
    | Some previous, Some next -> Some(previous, next)
    | _ ->
        segments
        |> List.tryPick (fun ((a, b) as segment) ->
            if a <> b && geographicPointOnLineSegment referenceSystem point segment then Some(bearing a, bearing b)
            else None)

let private geographicBearingInside (previous, next) bearing =
    let clockwise first second =
        let angle = normalizedLongitudeRadians (second - first)
        if angle < 0.0 then angle + 2.0 * Math.PI else angle
    let offset, extent = clockwise previous bearing, clockwise previous next
    offset > 0.0 && offset < extent
    && not (boostGeoEqual offset 0.0 || boostGeoEqual offset extent)

// A contact can be a crossing at a vertex even when no two open segments cross.
let private geographicRingContactIsInvalid referenceSystem first second point =
    match geographicRingDirections referenceSystem point first, geographicRingDirections referenceSystem point second with
    | Some(a, b), Some(c, d) ->
        let equalBearing first second = boostGeoEqual (normalizedLongitudeRadians (first - second)) 0.0
        let coincident = [ a; b ] |> List.exists (fun first -> [ c; d ] |> List.exists (equalBearing first))
        let order = [ a, 0; b, 0; c, 1; d, 1 ] |> List.sortBy fst |> List.map snd
        let alternating = (order @ [ List.head order ]) |> List.pairwise |> List.forall (fun (a, b) -> a <> b)
        coincident || alternating
    | _ -> true

let private geographicRingContacts referenceSystem properlyCross first second =
    Seq.allPairs (List.pairwise first) (List.pairwise second)
    |> Seq.fold (fun contacts (firstSegment, secondSegment) ->
        contacts
        |> Option.bind (fun contacts ->
            if properlyCross firstSegment secondSegment then None
            else
                let a, b = firstSegment
                let c, d = secondSegment
                let common =
                    [ a, secondSegment; b, secondSegment; c, firstSegment; d, firstSegment ]
                    |> List.choose (fun (point, segment) ->
                        if geographicPointOnLineSegment referenceSystem point segment then Some point else None)
                    |> Set.ofList
                // Two distinct common points imply a shared boundary interval.
                if Set.count common > 1 then None else Some(Set.union contacts common))) (Some Set.empty)
    |> Option.filter (fun contacts ->
        contacts |> Set.forall (geographicRingContactIsInvalid referenceSystem first second >> not))

let private geographicRingInside referenceSystem role inner outer =
    let onBoundary point = List.pairwise outer |> List.exists (geographicPointOnLineSegment referenceSystem point)
    match inner |> List.tryFind (onBoundary >> not) with
    | Some point ->
        match geographicRingPosition referenceSystem role point outer with
        | GeographicPointPosition.Interior -> true
        | GeographicPointPosition.Boundary -> role = GeographicRingRole.Hole
        | GeographicPointPosition.Outside -> false
    | None ->
        // If all vertices touch, the outgoing edge's local side decides the
        // region. Vertex-only containment misses an inscribed component.
        inner
        |> List.exists (fun point ->
            match geographicRingDirections referenceSystem point inner, geographicRingDirections referenceSystem point outer with
            | Some(_, outgoing), Some directions -> geographicBearingInside directions outgoing
            | _ -> false)

let private geographicPolygonInteriorIsConnected ringCount contacts =
    let contactRings =
        contacts
        |> List.fold (fun result (first, second, points) ->
            points
            |> Set.fold (fun result point ->
                result |> Map.change point (fun rings ->
                    rings |> Option.defaultValue Set.empty |> Set.add first |> Set.add second |> Some)) result) Map.empty
    let parents = Array.init (ringCount + Map.count contactRings) id
    let root node =
        let mutable current = node
        while parents.[current] <> current do
            parents.[current] <- parents.[parents.[current]]
            current <- parents.[current]
        current
    let mutable connected = true
    // Ring nodes and contact-point nodes form a bipartite graph. Several rings
    // meeting at one point form a star, not an interior-disconnecting cycle.
    for offset, (_, rings) in contactRings |> Map.toList |> List.indexed do
        for ring in rings do
            let first, second = root ring, root (ringCount + offset)
            if first = second then connected <- false
            else parents.[first] <- second
    connected

type private ValidGeographicPolygon =
    { Shell: (float * float) list
      Holes: (float * float) list list }

let private tryValidateGeographicPolygon referenceSystem rings =
    match tryPrepareGeographicParts (tryValidateGeographicRing referenceSystem) rings with
    | Some(shell :: holes) ->
        let counterclockwise = geographicExteriorRing referenceSystem
        let polygon = { Shell = counterclockwise shell; Holes = List.map counterclockwise holes }
        let rings = List.toArray (polygon.Shell :: polygon.Holes)
        let ringContacts = geographicRingContacts referenceSystem (geographicSegmentsProperlyCross referenceSystem)
        let contacts =
            seq {
                for first in 0 .. rings.Length - 1 do
                    for second in first + 1 .. rings.Length - 1 do
                        yield first, second
            }
            |> Seq.fold (fun contacts (first, second) ->
                contacts
                |> Option.bind (fun contacts ->
                    ringContacts rings.[first] rings.[second]
                    |> Option.map (fun points -> (first, second, points) :: contacts))) (Some [])
        contacts
        |> Option.bind (fun contacts ->
            let inside = geographicRingInside referenceSystem GeographicRingRole.Shell
            let holesInside = polygon.Holes |> List.forall (fun hole -> inside hole polygon.Shell)
            let holesSeparate =
                contacts |> List.forall (fun (first, second, _) ->
                    first = 0
                    || (not (inside rings.[first] rings.[second]) && not (inside rings.[second] rings.[first])))
            if holesInside && holesSeparate && geographicPolygonInteriorIsConnected rings.Length contacts then Some polygon
            else None)
    | _ -> None

type private GeographicRingCorner =
    { Previous: float * float
      Vertex: float * float
      Following: float * float
      IsTriangle: bool }

let private geographicRingCorners ring =
    // A validated ring repeats the first vertex at the end.
    let points = ring |> List.tail |> List.map geographicPointRadians |> List.toArray
    let count = points.Length
    points |> Array.mapi (fun index point ->
        { Previous = points.[(index + count - 1) % count]
          Vertex = point
          Following = points.[(index + 1) % count]
          IsTriangle = count = 3 })

[<RequireQualifiedAccess>]
type private GeographicRingRelation =
    | CheckContainment
    | ShortEdgeTouch
    | ExteriorTouch
    | Overlap

// Andoyer's acos rounds distinct points to zero distance when the
// uncontracted dot product reaches one.
let private geographicInverseRoundsToZeroWith sinCos (lat1, lon1) (lat2, lon2) =
    let struct (s1, c1) = sinCos lat1
    let struct (s2, c2) = sinCos lat2
    s1 * s2 + c1 * c2 * cos (lon2 - lon1) >= 1.0

let private geographicInverseRoundsToZero =
    geographicInverseRoundsToZeroWith (fun latitude -> struct (sin latitude, cos latitude))

let private geographicRoundedContact first second =
    // Near a pole a one-bit difference in sin can create a contact. Require
    // agreement with the sine recovered from the smaller cosine component.
    let polarSinCos latitude =
        let c = cos latitude
        let s =
            if abs latitude <= Math.PI / 4.0 then sin latitude
            else Math.CopySign(sqrt (Math.FusedMultiplyAdd(-c, c, 1.0)), latitude)
        struct (s, c)

    geographicInverseRoundsToZero first second
    && geographicInverseRoundsToZeroWith polarSinCos first second

let private geographicRayCollapses origin endpoint =
    equalGeographicCoordinates origin endpoint || geographicInverseRoundsToZero origin endpoint

let private geographicCornerHasDirections corner =
    let collapsed = geographicRayCollapses corner.Vertex
    not (collapsed corner.Previous || collapsed corner.Following)

// A one-bit error in sin or cos of nearly equal latitudes can reverse
// their bearing order. On platforms with different libm rounding, sum
// the series in fixed point and round once. Latitudes are in [-pi/2, pi/2].
let private geographicTipSinCos (latitude: float) =
    if usesPinnedLinuxGeographicRounding || latitude * latitude < machineEpsilon / 2.0 then
        struct (sin latitude, cos latitude)
    else
        let bits = 128
        let one = 1I <<< bits
        let x = bigint (Math.ScaleB(abs latitude, bits))
        let power = -((x * x) >>> bits)
        let rounded (value: bigint) =
            // BigInteger to double truncates. Keep the tail for rounding.
            let head = value >>> (bits - 52)
            let tail = value - (head <<< (bits - 52))
            Math.ScaleB(float head, -52) + Math.ScaleB(float tail, -bits)
        let rec sum total (term: bigint) (degree: int) =
            if term.IsZero then rounded total
            else
                let next = ((term * power) >>> bits) / bigint ((degree + 1) * (degree + 2))
                sum (total + next) next (degree + 2)
        struct (Math.CopySign(sum x x 1, latitude), sum one one 0)

// When two upper endpoints compare equal, the geographic intersection
// strategy can snap to either tip. The sides measured from below still
// distinguish a crossing from an arrival at the end of an edge.
let private geographicUpperArcsCross flattening side first second =
    let a, b = first.Vertex, second.Vertex
    let bearingTo (tipLat, tipLon) =
        let latitudeTrig = geographicTipSinCos tipLat
        fun (lat, lon) ->
            let delta = tipLon - lon
            geographicAzimuthsUsing separateMultiplyAdd separateSubtractProduct flattening
                (struct (sin lat, cos lat)) latitudeTrig (struct (sin delta, cos delta)) |> fst
    let toA, toB = bearingTo a, bearingTo b
    let straddles baseline approach farSide =
        // A rounded atan2 can place a borderline result just across the side tolerance.
        let halfStep angle = (Math.BitIncrement(abs angle) - abs angle) / 2.0
        let uncertainty =
            if usesPinnedLinuxGeographicRounding then 0.0
            else halfStep baseline + halfStep approach
        abs (normalizedLongitudeRadians (approach - baseline)) > machineEpsilon + uncertainty
        && geographicAzimuthSide approach baseline * farSide < 0
    let crosses p q =
        fst p <= fst a && fst q <= fst b
        && straddles (toA p) (toB p) (side p a q)
        && straddles (toB q) (toA q) (side q b p)
    crosses first.Previous second.Previous || crosses first.Previous second.Following
    || crosses first.Following second.Previous || crosses first.Following second.Following

let private geographicUpperArrivalCrosses side corner boundary =
    let incoming, tip = corner.Previous, corner.Vertex
    let origin, destination = boundary.Vertex, boundary.Following
    fst incoming <= fst tip && fst destination < fst origin
    && side incoming tip origin * side incoming tip destination < 0
    && side destination origin tip = 0
    // The boundary reverses after the arrival test.
    && side destination origin incoming * side origin destination corner.Following > 0

let private geographicSharedCornerOverlaps side first second =
    // The interior walk runs clockwise. A rounded exit has no reliable
    // bearing at the vertex, but each incoming arc still has a direction.
    let vertex, other = first.Vertex, second.Vertex
    let firstIn, firstOut = first.Following, first.Previous
    let secondIn, secondOut = second.Following, second.Previous
    let collapsed = geographicInverseRoundsToZero
    let singleRoundedExit =
        collapsed vertex firstOut <> collapsed other secondOut
        && not (collapsed vertex firstIn || collapsed other secondIn)
        && not (equalGeographicCoordinates vertex firstOut || equalGeographicCoordinates other secondOut)
    if not singleRoundedExit then false
    else
        let firstTurn = side firstIn vertex firstOut
        let secondTurn = side secondIn other secondOut
        // The intersection strategy measures the entry from the lower latitude.
        let entrySide =
            if fst firstIn <= fst vertex then side firstIn vertex secondIn
            else -(side vertex firstIn secondIn)
        let exitSide = side firstIn vertex secondOut
        let oppositeExitSide = side secondIn other firstOut

        // Only reject overlaps established by the incoming arcs. Comparing
        // the two exits would treat a rounded azimuth as due north.
        if List.contains 0 [ firstTurn; secondTurn; entrySide; exitSide; oppositeExitSide ] then false
        elif entrySide = exitSide then
            let outside = if firstTurn = entrySide then oppositeExitSide > 0 else entrySide > 0
            not (secondTurn < 0 && outside)
        else
            not (firstTurn = entrySide && oppositeExitSide = exitSide && exitSide > 0)

// Three distinct endpoints can round to one contact. Check all three
// distances before using either long edge to classify the turn.
let private geographicRoundedTriple tip origin neighbor =
    let collapsed = geographicInverseRoundsToZeroWith geographicTipSinCos
    not (equalGeographicCoordinates origin neighbor || equalGeographicCoordinates tip neighbor)
    && geographicRoundedContact tip neighbor
    && collapsed tip origin && collapsed tip neighbor && collapsed origin neighbor

let private geographicRoundedArrival flattening azimuth side corner boundary =
    let tip, origin = corner.Vertex, boundary.Vertex
    let before, after = boundary.Previous, boundary.Following
    let collapsed = geographicRayCollapses origin
    let shortIn, shortOut = collapsed before, collapsed after

    // A triangle has no reflex corner. When its area nearly cancels,
    // confirm its winding from the far end of the surviving arc.
    let windingAgrees first second third =
        not boundary.IsTriangle || side first second third > 0

    let supported =
        match shortIn, shortOut with
        | false, false -> true
        | true, false -> windingAgrees after before origin && geographicRoundedTriple tip origin before
        | false, true -> windingAgrees before origin after && geographicRoundedTriple tip origin after
        | true, true -> false

    let bounds first last =
        let arc = geographicEdgeBoundsRadians flattening (first, last)
        // A corner with a collapsed ray needs the long arcs themselves
        // to overlap. Section padding alone can create a false contact.
        if shortIn || shortOut then arc else expandGeographicBounds 1.0 arc

    let hitsEdge incoming destination =
        fst incoming <= fst tip && fst origin <= fst destination
        && abs (azimuth origin destination) <= Math.PI / 2.0
        && side incoming tip origin * side incoming tip destination < 0
        && geographicBoundsIntersect (bounds incoming tip) (bounds origin destination)

    // The interior check reverses both rings. An exterior touch can only
    // rule out containment when both boundary rays have direction.
    let clockwiseArrival () =
        let outside = side origin before
        if outside corner.Following > 0 && outside corner.Previous > 0
           && side corner.Following tip corner.Previous < 0 then
            if shortOut then GeographicRingRelation.ShortEdgeTouch else GeographicRingRelation.ExteriorTouch
        else GeographicRingRelation.Overlap

    if not supported || not (geographicCornerHasDirections corner) then GeographicRingRelation.CheckContainment
    elif not shortOut && hitsEdge corner.Previous after
         && side origin after corner.Previous * side origin after corner.Following < 0 then
        GeographicRingRelation.Overlap
    elif shortIn && hitsEdge corner.Following after && side corner.Previous tip after <> 0
         && geographicSharedCornerOverlaps side corner boundary then
        GeographicRingRelation.Overlap
    elif not shortIn && hitsEdge corner.Following before then clockwiseArrival ()
    else GeographicRingRelation.CheckContainment

let private geographicRingRelation referenceSystem =
    let _, flattening = geographicIntersectionSpheroid referenceSystem
    let azimuths = geographicAzimuthsFromRadiansWith separateMultiplyAdd separateSubtractProduct
    let azimuth first last = geographicSegmentAzimuthsUsing azimuths flattening first last |> fst
    let side first last point = geographicAzimuthSide (azimuth first point) (azimuth first last)
    let arrival = geographicRoundedArrival flattening azimuth side
    let upperArrival = geographicUpperArrivalCrosses side
    let combine first second =
        match first, second with
        | GeographicRingRelation.Overlap, _
        | _, GeographicRingRelation.Overlap -> GeographicRingRelation.Overlap
        | GeographicRingRelation.ExteriorTouch, _
        | _, GeographicRingRelation.ExteriorTouch -> GeographicRingRelation.ExteriorTouch
        | _ -> GeographicRingRelation.CheckContainment

    let cornerRelation a b =
        if a.Vertex = b.Vertex then
            if geographicSharedCornerOverlaps side a b then GeographicRingRelation.Overlap
            else GeographicRingRelation.CheckContainment
        elif equalGeographicCoordinates a.Vertex b.Vertex then
            if geographicCornerHasDirections a && geographicCornerHasDirections b
               && (geographicUpperArcsCross flattening side a b || upperArrival a b || upperArrival b a) then
                GeographicRingRelation.Overlap
            else GeographicRingRelation.CheckContainment
        elif geographicRoundedContact a.Vertex b.Vertex then combine (arrival a b) (arrival b a)
        else GeographicRingRelation.CheckContainment

    // A zero inverse can put the computed crossing at or beyond the tip.
    // Check both long arcs adjacent to the short edge. A turn on one
    // side cannot rule out a crossing on the other.
    let roundedTouch point left start right (before, after) =
        let tip = geographicPointRadians start
        let at vertices vertex = Array.find (fun corner -> corner.Vertex = vertex) vertices
        let near vertex = not (equalGeographicCoordinates tip vertex) && geographicRoundedContact tip vertex
        let exterior corner boundary =
            let next = at right boundary.Following
            let otherSide = side next.Vertex next.Following
            arrival corner boundary = GeographicRingRelation.ShortEdgeTouch
            && otherSide corner.Previous * otherSide corner.Following > 0

        let fromPoint, toPoint = geographicPointRadians before, geographicPointRadians after
        if fst point < fst tip && not (geographicRoundedContact tip point) then false
        elif near toPoint then exterior (at left tip) (at right toPoint)
        elif near fromPoint then
            // On a thin triangle, both arcs can report the same crossing
            // when the far vertex continues the incoming arc.
            let corner, endpoint = at left tip, at right fromPoint
            endpoint.IsTriangle && side corner.Previous tip toPoint = 0
            && exterior corner (at right endpoint.Previous)
        else false

    fun first second ->
        let left, right = geographicRingCorners first, geographicRingCorners second
        let properlyCross ((a, _) as ab) ((c, _) as cd) =
            match tryGeographicSegmentCrossing referenceSystem ab cd with
            | None -> false
            | Some point ->
                not (roundedTouch point left a right cd || roundedTouch point right c left ab)
        match geographicRingContacts referenceSystem properlyCross first second with
        | None -> GeographicRingRelation.Overlap
        | Some _ ->
            let rec scan i j relation =
                if i = left.Length || relation = GeographicRingRelation.Overlap then relation
                elif j = right.Length then scan (i + 1) 0 relation
                else
                    if j = 0 then Limits.checkQueryCancellation i
                    let contact = cornerRelation left.[i] right.[j]
                    scan i (j + 1) (combine relation contact)
            scan 0 0 GeographicRingRelation.CheckContainment

let private geographicMultiPolygonIsValid referenceSystem polygons =
    let relation = geographicRingRelation referenceSystem
    // Polar holes use their hole winding role, which can differ from the
    // same ring interpreted as a standalone polygon.
    let insideFill ring polygon =
        geographicRingInside referenceSystem GeographicRingRole.Shell ring polygon.Shell
        && not (polygon.Holes |> List.exists (geographicRingInside referenceSystem GeographicRingRole.Hole ring))

    let separateHoles first second =
        // Polygon validation stores every ring counterclockwise. Directed
        // turns between components need the holes in the opposite winding.
        let separate a b = relation a b <> GeographicRingRelation.Overlap
        let secondHoles = List.map List.rev second.Holes
        let otherRings = second.Shell :: secondHoles
        secondHoles |> List.forall (separate first.Shell)
        && first.Holes |> List.forall (fun hole -> List.forall (separate (List.rev hole)) otherRings)

    let disjoint first second =
        let shellsSeparate =
            match relation first.Shell second.Shell with
            | GeographicRingRelation.Overlap -> false
            | GeographicRingRelation.ExteriorTouch -> true
            | GeographicRingRelation.ShortEdgeTouch
            | GeographicRingRelation.CheckContainment ->
                not (insideFill first.Shell second) && not (insideFill second.Shell first)
        shellsSeparate && separateHoles first second

    let rec allDisjoint = function
        | [] -> true
        | first :: rest -> List.forall (disjoint first) rest && allDisjoint rest
    not (List.isEmpty polygons)
    && (tryPrepareGeographicParts (tryValidateGeographicPolygon referenceSystem) polygons |> Option.exists allDisjoint)

let rec internal geographicValidity referenceSystem (geometry: Geometry) =
    match geometry.Shape with
    | GPolygon rings -> tryValidateGeographicPolygon referenceSystem rings |> Option.isSome
    | GMultiPolygon polygons -> geographicMultiPolygonIsValid referenceSystem polygons
    | GLineString points -> lineHasDistinctPositions geographicPointRadians points
    | GMultiLineString lines -> not lines.IsEmpty && List.forall (lineHasDistinctPositions geographicPointRadians) lines
    | GGeometryCollection geometries -> geometries |> List.forall (geographicValidity referenceSystem)
    | _ -> geometryIsValidPlanar geometry

let private geographicLineCovers referenceSystem covering covered =
    let coveredPoints = covered |> List.collect id |> List.distinct
    let onLine point =
        covering
        |> List.exists (fun line ->
            line
            |> List.pairwise
            |> List.exists (geographicPointOnLineSegment referenceSystem point))
    let nearLine point =
        onLine point
        || (geographicPointLineDistance referenceSystem point covering
            |> Option.exists (fun distance -> distance < 0.01))
    let segmentCovered (start, endpoint) =
        if not (onLine start && onLine endpoint) then false
        else
            let length = geographicPointDistance referenceSystem start endpoint
            [ 0.25; 0.5; 0.75 ]
            |> List.forall (fun fraction ->
                geographicPointAlong referenceSystem start endpoint (length * fraction)
                |> nearLine)
    match coveredPoints with
    | [ point ] -> geographicAlignedLinePosition referenceSystem point covering = GeographicPointPosition.Interior
    | [] -> false
    | _ -> covered |> geographicLineSegments |> List.forall segmentCovered

type internal GeographicLineTopology =
    { Crosses: bool
      Touches: bool
      Overlaps: bool
      FirstContainsSecond: bool
      SecondContainsFirst: bool
      SamePath: bool }

    member relation.Intersects =
        relation.Crosses || relation.Touches || relation.Overlaps
        || relation.FirstContainsSecond || relation.SecondContainsFirst

let private geographicLinesApart =
    { Crosses = false
      Touches = false
      Overlaps = false
      FirstContainsSecond = false
      SecondContainsFirst = false
      SamePath = false }

let private geographicLinesTouch = { geographicLinesApart with Touches = true }
let private geographicLinesCross = { geographicLinesApart with Crosses = true }

let private geographicArcOffset distance bearing (origin, tip) length point =
    if equalGeographicCoordinates origin point then 0.0
    elif equalGeographicCoordinates tip point then length
    else
        let magnitude = distance origin point
        if geographicForwardBearing (bearing origin tip) (bearing origin point) then magnitude else -magnitude

// Project both endpoints on the shorter arc. Using two independent
// projections can give different positions for the same shared endpoint.
let private geographicCollinearRelation distance bearing source target =
    let left, right = geographicSouthFirst source, geographicSouthFirst target
    let length (start, finish) = distance start finish
    let swap = length right < length left
    let axis, (a, b) = if swap then right, left else left, right
    let limit = length axis
    let position = geographicArcOffset distance bearing axis limit
    let x, y = position a, position b
    let low, high = min x y, max x y
    let less a b = a < b && not (boostGeoEqual a b)
    if less high 0.0 || less limit low then geographicLinesApart
    elif boostGeoEqual high 0.0 || boostGeoEqual low limit then geographicLinesTouch
    else
        let contains = not (less low 0.0 || less limit high)
        let within = not (less 0.0 low || less high limit)
        let contains, within = if swap then within, contains else contains, within
        // The first line supplies the shared turn. A distinct start of the
        // second line can still be exterior when both projections tie.
        let differentStart =
            not (equalGeographicCoordinates (fst source) (fst target))
            && boostGeoEqual (position (fst source)) (position (fst target))
        { geographicLinesApart with
            FirstContainsSecond = contains
            SecondContainsFirst = within
            SamePath = contains && within && not differentStart
            Overlaps = not within && (not contains || differentStart) }

let private geographicArcRelation flattening source target =
    let distance = andoyerDistance platformMultiplyAdd false 1.0 flattening
    let bearing = geographicTurnAzimuth flattening
    let ((a, b) as left), ((c, d) as right) = geographicSouthFirst source, geographicSouthFirst target
    let side = geographicOrderedSides distance bearing
    let reaches = geographicArcReaches distance bearing
    let atTip (x, y) p = equalGeographicCoordinates x p || equalGeographicCoordinates y p
    let contact onArc = if onArc then geographicLinesTouch else geographicLinesApart
    let leftPoint, rightPoint = equalGeographicCoordinates a b, equalGeographicCoordinates c d
    let leftShort = leftPoint || boostGeoEqual (distance a b) 0.0
    let rightShort = rightPoint || boostGeoEqual (distance c d) 0.0

    if leftPoint && rightPoint then
        if equalGeographicCoordinates a d then
            { geographicLinesCross with FirstContainsSecond = true; SecondContainsFirst = true; SamePath = true }
        else geographicLinesApart
    elif leftShort && rightShort then contact (equalGeographicCoordinates a d)
    elif leftShort || rightShort then
        let (point, other), ((origin, tip) as arc) = if leftShort then left, right else right, left
        let offset = geographicArcOffset distance bearing arc (distance origin tip) point
        if side arc point <> 0 || side arc other <> 0 || offset < 0.0 || offset > distance origin tip then geographicLinesApart
        elif atTip arc point || not (leftPoint || rightPoint) then geographicLinesTouch
        else { geographicLinesCross with FirstContainsSecond = rightShort; SecondContainsFirst = leftShort }
    else
        let onRight, onLeft = side right, side left
        let aSide, bSide = onRight a, onRight b
        let cSide, dSide = onLeft c, onLeft d
        if aSide * bSide > 0 || cSide * dSide > 0 then geographicLinesApart
        elif (aSide = 0 && bSide = 0) || (cSide = 0 && dSide = 0) then
            geographicCollinearRelation distance bearing source target
        elif aSide * bSide < 0 && cSide * dSide < 0 then
            if atTip right a || atTip right b || Option.isSome (tryGeographicTurnCrossing flattening distance bearing left right)
            then geographicLinesCross else geographicLinesApart
        elif atTip right a || atTip right b then geographicLinesTouch
        elif aSide = 0 then contact (reaches right a)
        elif bSide = 0 then contact (reaches right b)
        elif cSide = 0 then contact (reaches left c)
        else contact (reaches left d)

let private geographicArcTopology referenceSystem first second =
    let _, flattening = geographicIntersectionSpheroid referenceSystem
    let radians (p, q) = geographicPointRadians p, geographicPointRadians q
    let left, right = radians first, radians second
    let reaches (start, finish) bounds =
        let first, last = snd start, snd finish
        let edge = geographicEdgeBoundsRadians flattening (start, finish)
        // The section walk also compares each moving longitude with the
        // opposite expanded box. A meridian has no longitude direction.
        let extent = if first = last then expandGeographicBounds 1.0 edge else edge
        geographicBoundsIntersect extent bounds
    let bounds edge = geographicEdgeBoundsRadians flattening edge |> expandGeographicBounds 1.0
    if reaches left (bounds right) && reaches right (bounds left) then geographicArcRelation flattening left right
    else geographicLinesApart

let private geographicPathTopology referenceSystem firstLines secondLines =
    let firstSegments = geographicLineSegments firstLines
    let secondSegments = geographicLineSegments secondLines
    let sharedEndpoints = geographicSharedSegmentEndpoints referenceSystem
    let anyPair predicate =
        firstSegments |> List.exists (fun first -> secondSegments |> List.exists (predicate first))
    let position point lines = geographicAlignedLinePosition referenceSystem point lines
    // Two distinct points shared by the same geodesic segments form an interval,
    // which changes the relation from a point crossing or touch.
    let commonInterval =
        anyPair (fun first second -> List.length (sharedEndpoints first second) >= 2)
    let pointLike lines = lines |> List.collect id |> List.distinct |> List.length = 1
    let firstContainsSecond, secondContainsFirst =
        (if commonInterval || pointLike secondLines then geographicLineCovers referenceSystem firstLines secondLines else false),
        (if commonInterval || pointLike firstLines then geographicLineCovers referenceSystem secondLines firstLines else false)
    let overlaps = commonInterval && not (firstContainsSecond || secondContainsFirst)
    // A shared vertex can lie in the interior of both complete lines.
    let crosses =
        anyPair (fun first second ->
            let contacts = sharedEndpoints first second
            geographicSegmentsProperlyCross referenceSystem first second
            || (List.length contacts < 2
                && (contacts
                    |> List.exists (fun point ->
                        position point firstLines = GeographicPointPosition.Interior
                        && position point secondLines = GeographicPointPosition.Interior))))
    let hasBoundaryContact =
        anyPair (fun first second ->
            sharedEndpoints first second
            |> List.exists (fun point ->
                position point firstLines = GeographicPointPosition.Boundary
                || position point secondLines = GeographicPointPosition.Boundary))
    { Crosses = crosses
      Touches = hasBoundaryContact && not crosses && not commonInterval
      Overlaps = overlaps && not crosses
      FirstContainsSecond = firstContainsSecond
      SecondContainsFirst = secondContainsFirst
      SamePath = firstContainsSecond && secondContainsFirst }

let internal geographicLineLineTopology referenceSystem first second =
    match first, second with
    | [ [ a; b ] ], [ [ c; d ] ] -> geographicArcTopology referenceSystem (a, b) (c, d)
    | _ -> geographicPathTopology referenceSystem first second

let internal geographicLineworkEquals referenceSystem first second =
    let undirectedSegments lines =
        geographicLineSegments lines
        |> Seq.map (fun (start, finish) -> if start <= finish then start, finish else finish, start)
        |> Set.ofSeq

    match first, second with
    | [ [ a; b ] ], [ [ c; d ] ] -> (geographicArcTopology referenceSystem (a, b) (c, d)).SamePath
    | _ ->
        undirectedSegments first = undirectedSegments second
        || (geographicPathTopology referenceSystem first second).SamePath

let internal geographicLineLineDistance referenceSystem firstLines secondLines =
    let firstSegments = geographicLineSegments firstLines
    let secondSegments = geographicLineSegments secondLines

    let segmentDistance ((firstStart, firstEnd) as first) ((secondStart, secondEnd) as second) =
        let _, flattening = geographicIntersectionSpheroid referenceSystem
        let a, b = geographicLatitudeOrderedSegment first, geographicLatitudeOrderedSegment second
        if (geographicArcRelation flattening a b).Intersects then 0.0
        else
            [ geographicPointSegmentDistance referenceSystem firstStart secondStart secondEnd
              geographicPointSegmentDistance referenceSystem firstEnd secondStart secondEnd
              geographicPointSegmentDistance referenceSystem secondStart firstStart firstEnd
              geographicPointSegmentDistance referenceSystem secondEnd firstStart firstEnd ]
            |> List.min

    firstSegments
    |> List.fold (fun minimum first ->
        secondSegments
        |> List.fold (fun minimum second ->
            let distance = segmentDistance first second
            Some(match minimum with None -> distance | Some current -> min current distance)) minimum) None

let internal geographicLineLineIntersects referenceSystem first second =
    match first, second with
    | [ [ a; b ] ], [ [ c; d ] ] -> (geographicArcTopology referenceSystem (a, b) (c, d)).Intersects
    | _ -> geographicLineLineDistance referenceSystem first second = Some 0.0

let internal geographicLinePolygonDistance referenceSystem lines polygons =
    let endpoints = lines |> List.collect id
    let distances =
        polygons
        |> List.collect (fun rings ->
            let endpointDistances =
                endpoints
                |> List.choose (fun point -> geographicPointPolygonDistance referenceSystem point [ rings ])
            let boundaryDistance = geographicLineLineDistance referenceSystem lines rings
            endpointDistances @ Option.toList boundaryDistance)
    match distances with
    | [] -> None
    | _ -> Some(List.min distances)

type internal GeographicLinePolygonTopology =
    { Intersects: bool
      Crosses: bool
      Touches: bool
      LineWithinPolygon: bool }

let private geographicLineAreaIntersection =
    { Intersects = true; Crosses = false; Touches = false; LineWithinPolygon = false }

let private geographicLineAreaCrossing =
    { geographicLineAreaIntersection with Crosses = true }

let private geographicLineAreaTouch =
    { geographicLineAreaIntersection with Touches = true }

let private geographicLineInsideArea =
    { geographicLineAreaIntersection with LineWithinPolygon = true }

/// A candidate event where the interpolated line crosses a polygon edge in
/// coordinate space. The fraction and point can be reused by a geographic
/// overlay; the relation check currently classifies the intervals between
/// these candidates.
type internal GeographicBoundaryEvent =
    { Fraction: float
      Point: float * float
      Boundary: (float * float) * (float * float) }

let internal geographicBoundaryEvents referenceSystem boundarySegments (start, endpoint) =
    let length = geographicPointDistance referenceSystem start endpoint
    let crossingEvent ((cx, cy), (dx, dy) as boundary) =
        let sx, sy = dx - cx, dy - cy
        let side (px, py) = sx * (py - cy) - sy * (px - cx)
        let firstSide, lastSide = side start, side endpoint
        let _, startLongitude = start
        let _, endLongitude = endpoint
        // A wrapped longitude needs its own unwrapped coordinate frame.
        if abs (endLongitude - startLongitude) > 180.0
           || abs sy > 180.0
           || firstSide * lastSide >= 0.0 then None
        else
            let mutable lower = 0.0
            let mutable upper = 1.0
            for _ in 1 .. 48 do
                let middle = (lower + upper) / 2.0
                let point = geographicPointAlong referenceSystem start endpoint (length * middle)
                if (side point > 0.0) = (firstSide > 0.0) then lower <- middle
                else upper <- middle
            let fraction = (lower + upper) / 2.0
            let point = geographicPointAlong referenceSystem start endpoint (length * fraction)
            let px, py = point
            let along = ((px - cx) * sx + (py - cy) * sy) / (sx * sx + sy * sy)
            if along > 0.0 && along < 1.0 then
                Some { Fraction = fraction; Point = point; Boundary = boundary }
            else None
    boundarySegments |> List.choose crossingEvent |> List.sortBy _.Fraction

// Compare both northbound bearings. At high latitudes a difference
// in longitude can disappear in the azimuth to the opposite endpoint.
let private geographicMeridianSide referenceSystem segment edge =
    let a, b = geographicLatitudeOrderedSegment segment
    let c, d = geographicLatitudeOrderedSegment edge
    let azimuth = geographicTurnAzimuth (1.0 / referenceSystem.InverseFlattening.Value)
    let side first last = geographicAzimuthSide (azimuth first last) 0.0
    match side c b with
    | 0 -> -(side a d)
    | direction -> direction

// A meridian can run past both ends of a nearby edge while point
// winding rounds every intermediate sample onto that edge. Oriented
// shells and holes keep the polygon interior strictly on the left.
let private sampledMeridianPositions referenceSystem polygons edges segment =
    let (start, lon), (finish, other) = segment
    let longitude = mysqlRadians lon
    let passesEdge ((first, west), (last, east)) =
        first <> last && west = east
        && min start finish < min first last && max start finish > max first last
        && longitude <> mysqlRadians west && longitudeEqualRadians longitude (mysqlRadians west)
    let passage edge =
        let (first, _), (last, _) = edge
        let side = geographicMeridianSide referenceSystem segment edge
        let inside = if first < last then side > 0 else side < 0
        let position = if inside then GeographicPointPosition.Interior else GeographicPointPosition.Outside
        min first last, max first last, position
    match polygons with
    | [ rings ] when lon = other && List.exists passesEdge edges ->
        orientGeographicPolygonRings referenceSystem rings
        |> geographicLineSegments
        |> List.filter passesEdge
        |> List.map passage
    | _ -> []

let private geographicCoordinateOverlap referenceSystem ((start, endpoint) as segment) ((first, last) as edge) =
    let x, y = start
    let dx, dy = fst endpoint - x, snd endpoint - y
    let lengthSquared = dx * dx + dy * dy
    let tolerance = 1e-12 * max 1.0 lengthSquared
    let cross (px, py) = dx * (py - y) - dy * (px - x)
    let atCorner latitude = latitude = fst first || latitude = fst last
    if lengthSquared = 0.0 || abs (cross first) > tolerance || abs (cross last) > tolerance then None
    // On distinct meridians only a rounded corner can contribute a turn.
    elif dy = 0.0 && snd first = snd last
         && not (atCorner x || atCorner (fst endpoint))
         && geographicMeridianSide referenceSystem segment edge <> 0 then None
    else
        let position (px, py) = ((px - x) * dx + (py - y) * dy) / lengthSquared
        let fromEdge, toEdge = position first, position last
        let lower, upper = max 0.0 (min fromEdge toEdge), min 1.0 (max fromEdge toEdge)
        if lower < upper then Some(lower, upper) else None

// Boundary events split the segment into intervals. Test their midpoints
// as well, so short intervals between samples count.
let private geographicIntervalMidpoints referenceSystem edges ((start, endpoint) as segment) =
    match geographicBoundaryEvents referenceSystem edges segment with
    | [] -> []
    | events ->
        let length = geographicPointDistance referenceSystem start endpoint
        let cuts = 0.0 :: (List.map _.Fraction events @ [ 1.0 ])
        cuts
        |> List.pairwise
        |> List.choose (fun (lower, upper) ->
            if lower >= upper then None
            else Some(geographicPointAlong referenceSystem start endpoint (length * (lower + upper) / 2.0)))

let private sampleGeographicLinePolygonTopology referenceSystem lines polygons =
    let boundarySegments = polygons |> List.concat |> geographicLineSegments
    let exteriorBoundarySegments = polygons |> List.choose List.tryHead |> geographicLineSegments
    let lineSegments = geographicLineSegments lines
    let coordinateOverlap = geographicCoordinateOverlap referenceSystem
    let liesOnBoundary (start, endpoint) =
        boundarySegments
        |> List.exists (fun segment ->
            geographicPointOnLineSegment referenceSystem start segment
            && geographicPointOnLineSegment referenceSystem endpoint segment)

    let sampleSegment ((start, endpoint) as segment) =
        let passages = sampledMeridianPositions referenceSystem polygons boundarySegments segment
        let position ((latitude, _) as point) =
            match geographicPointPolygonPosition referenceSystem point polygons with
            | GeographicPointPosition.Boundary ->
                passages
                |> List.tryPick (fun (low, high, side) -> if low <= latitude && latitude <= high then Some side else None)
                |> Option.defaultValue GeographicPointPosition.Boundary
            | other -> other

        let sharedIntervals = exteriorBoundarySegments |> List.choose (coordinateOverlap segment)
        let samples = sampleGeographicSegment referenceSystem start endpoint
        let samplePosition index point =
            let fraction = float index / float (samples.Length - 1)
            // Sampling the longer ellipsoidal arc can drift off a shared edge.
            if sharedIntervals |> List.exists (fun (low, high) -> low <= fraction && fraction <= high) then
                GeographicPointPosition.Boundary
            else position point

        let intervalPositions = geographicIntervalMidpoints referenceSystem boundarySegments segment |> List.map position
        let positions = samples |> Array.mapi samplePosition |> Array.toList
        positions @ intervalPositions

    let hasBoundaryTurn () =
        // Winding can place every sample on a nearby boundary even when
        // the segments have no common endpoint, interval or intersection.
        lineSegments |> List.exists (fun segment ->
            boundarySegments |> List.exists (fun edge ->
                (coordinateOverlap segment edge).IsSome
                || geographicSegmentsProperlyCross referenceSystem segment edge
                || not (List.isEmpty (geographicSharedSegmentEndpoints referenceSystem segment edge))))

    if not lineSegments.IsEmpty && List.forall liesOnBoundary lineSegments then geographicLineAreaTouch
    else
        let allPositions = lineSegments |> List.collect sampleSegment
        let hasInterior = allPositions |> List.contains GeographicPointPosition.Interior
        let hasOutside = allPositions |> List.contains GeographicPointPosition.Outside
        let hasContact = hasInterior || List.contains GeographicPointPosition.Boundary allPositions
        let intersects = hasContact && geographicLinePolygonDistance referenceSystem lines polygons = Some 0.0
        { Intersects = intersects
          Crosses = intersects && hasInterior && hasOutside
          Touches = intersects && not hasInterior && (hasOutside || hasBoundaryTurn ())
          LineWithinPolygon = hasInterior && not hasOutside }

let private geographicTurnMeasurements referenceSystem =
    let _, flattening = geographicIntersectionSpheroid referenceSystem
    let distance = andoyerDistance platformMultiplyAdd false 1.0 flattening
    let azimuth first last = platformAzimuths flattening first last |> fst
    distance, azimuth

let private geographicStraddlesBearing azimuth baseline origin first last =
    let side point = geographicAzimuthSide (azimuth origin point) baseline
    side first * side last < 0

let private geographicTurnRejectsRoundedEndpoint (distance, azimuth) source boundary =
    let a, b = geographicLatitudeOrderedSegment source
    let c, d = geographicLatitudeOrderedSegment boundary
    // A rounded coincidence is handled before the proper-intersection
    // solver. Reject it when its azimuth falls behind the ordered segment.
    let behind first last contact =
        not (geographicForwardBearing (azimuth first last) (azimuth first contact))
    let rejected =
        if boostGeoEqual (distance c a) 0.0 then behind c d a
        elif boostGeoEqual (distance c b) 0.0 then behind c d b
        elif boostGeoEqual (distance a c) 0.0 then behind a b c
        elif boostGeoEqual (distance a d) 0.0 then behind a b d
        else false
    let straddles first last p q =
        geographicStraddlesBearing azimuth (azimuth first last) first p q

    rejected && straddles a b c d && straddles c d a b

type private GeographicRoundedContact =
    | PolygonVertex of latitudeLongitude: (float * float)
    | SourceEndpoint of boundaryOrigin: (float * float)

let private geographicTurnSide referenceSystem =
    let flattening = 1.0 / referenceSystem.InverseFlattening.Value
    fun first last query ->
        if equalGeographicCoordinates first last
           || equalGeographicCoordinates first query
           || equalGeographicCoordinates last query then 0
        else geographicBearingSide flattening first last query

// The incoming arc ends at the computed contact. At a rounded corner
// the outgoing arc can still start at the stored vertex.
let private geographicTurnApproach side (first, hit) (vertex, following) sourceStart =
    let incoming = side first hit sourceStart
    let onward = side first hit following
    if incoming * onward = -1 then incoming = -1
    else side vertex following sourceStart = -1

let private geographicTurnArrivesFromInside side first following point sourceStart =
    geographicTurnApproach side (first, point) (point, following) sourceStart

let private geographicTurnEdges referenceSystem rings =
    geographicTurnRings referenceSystem rings |> List.map List.pairwise

let private tryGeographicPairedTurns referenceSystem ((start, endpoint) as segment) rings =
    let distance, azimuth = geographicTurnMeasurements referenceSystem
    let a, b = geographicLatitudeOrderedSegment segment
    let sourceAzimuth = azimuth a b
    let coincides first last =
        not (equalGeographicCoordinates first last) && boostGeoEqual (distance first last) 0.0

    let contact edge =
        let c, d = geographicLatitudeOrderedSegment edge
        let edgeAzimuth = azimuth c d
        let along baseline origin vertex = geographicForwardBearing baseline (azimuth origin vertex)
        let straddles = geographicStraddlesBearing azimuth

        if boostGeoEqual (distance c a) 0.0 then None
        elif coincides c b then
            if along edgeAzimuth c b && straddles sourceAzimuth a c d then Some(SourceEndpoint c)
            else None
        else
            let vertex =
                if coincides a c then Some c
                elif coincides a d then Some d
                else None

            vertex
            |> Option.filter (fun point -> along sourceAzimuth a point && straddles edgeAzimuth c a b)
            |> Option.map PolygonVertex

    let boundary = geographicTurnEdges referenceSystem rings
    let side = geographicTurnSide referenceSystem
    let sourceStart, sourceEnd = geographicPointRadians start, geographicPointRadians endpoint

    let tryMixed properEdge endpointEdge =
        let first, last = properEdge
        let first, last = geographicPointRadians first, geographicPointRadians last
        tryGeographicLineAreaCrossing referenceSystem segment properEdge
        |> Option.bind (fun point ->
            // The proper cut and the contact at b must be distinct turns.
            if boostGeoEqual (distance b point) 0.0
               || equalGeographicCoordinates point first
               || equalGeographicCoordinates point last then None
            else
                let otherTurn =
                    boundary
                    |> List.exists (List.exists (fun edge ->
                        edge <> properEdge && edge <> endpointEdge
                        && ((tryGeographicLineAreaCrossing referenceSystem segment edge).IsSome
                            || not (List.isEmpty (geographicSharedSegmentEndpoints referenceSystem segment edge)))))
                if otherTurn then None
                else
                    match side first last sourceEnd with
                    | 1 when fst start <= fst endpoint ->
                        // The proper exit precedes the terminal rounded contact.
                        if geographicTurnArrivesFromInside side first last point sourceStart then Some geographicLineAreaCrossing
                        else Some geographicLineAreaTouch
                    | -1 when fst start > fst endpoint ->
                        // The initial rounded contact exits before the proper entry.
                        Some geographicLineAreaCrossing
                    | _ -> None)

    let tryAlongSpan corner origin cornerEdge endpointEdge =
        if not (coincides origin b) then None
        else
            match contact endpointEdge with
            | Some(SourceEndpoint anchor) when anchor = origin ->
                match contact cornerEdge with
                | Some(PolygonVertex vertex) when vertex = corner -> Some geographicLineAreaCrossing
                | _ -> tryMixed cornerEdge endpointEdge
            | _ -> None

    boundary
    |> List.tryPick (fun edges ->
        edges @ List.truncate 2 edges
        |> List.windowed 3
        |> List.tryPick (function
            | [ preceding; (first, last); following ] ->
                let first, last = geographicPointRadians first, geographicPointRadians last
                tryAlongSpan first last preceding following
                |> Option.orElseWith (fun () -> tryAlongSpan last first following preceding)
            | _ -> None))

type private GeographicAreaTurnDirection = Entry | Exit

let private tryGeographicLineAreaTurns referenceSystem ((start, endpoint) as segment) rings sampled =
    let side = geographicTurnSide referenceSystem

    let boundary = geographicTurnEdges referenceSystem rings
    let edges = List.concat boundary
    let (distance, _) as measurements = geographicTurnMeasurements referenceSystem
    let rejectsRoundedTurn = geographicTurnRejectsRoundedEndpoint measurements segment

    let crossings =
        edges
        |> Seq.choose (fun edge ->
            tryGeographicLineAreaCrossing referenceSystem segment edge
            // A solved intersection can still be rejected by the relation's endpoint rule.
            |> Option.filter (fun _ -> not (rejectsRoundedTurn edge))
            |> Option.map (fun point -> edge, point))
        |> fun turns -> if sampled.Intersects then Seq.truncate 2 turns else turns
        |> Seq.toList

    let sharesEndpoint edge =
        geographicSharedSegmentEndpoints referenceSystem segment edge |> List.isEmpty |> not

    let sourceStart, sourceEnd = geographicPointRadians start, geographicPointRadians endpoint

    let directedPosition () =
        // The intersection strategy orders endpoints by latitude. Reverse its ratio
        // for a descending source so that positions increase in source order.
        if fst sourceStart > fst sourceEnd then
            let fromEnd = distance sourceEnd
            let length = fromEnd sourceStart
            length, fun point -> length - fromEnd point
        else
            distance sourceStart sourceEnd, distance sourceStart

    let isEdgeVertex first last point =
        equalGeographicCoordinates point first || equalGeographicCoordinates point last

    let arrivesFromRoundedCorner edge first vertex point =
        let fromStart = distance sourceStart
        // The rounded contact is between the first ordered source endpoint
        // and the last ordered boundary endpoint.
        if fst sourceStart <= fst sourceEnd && fst first <= fst vertex
           && boostGeoEqual (fromStart point) 0.0 && boostGeoEqual (fromStart vertex) 0.0
           && not (boostGeoEqual (fromStart first) 0.0) then
            let following =
                boundary
                |> List.tryPick (fun ring ->
                    ring |> List.tryFindIndex ((=) edge)
                    |> Option.bind (fun index ->
                        Seq.append (List.skip (index + 1) ring) (List.take index ring)
                        |> Seq.map (snd >> geographicPointRadians)
                        |> Seq.tryFind (fun point -> not (equalGeographicCoordinates vertex point))))
            // A rounded cut at the end of the edge belongs to the ring vertex.
            following
            |> Option.exists (fun next -> geographicTurnArrivesFromInside side first next vertex sourceStart)
        else false

    match crossings with
    | [] when sampled.Crosses
              && List.exists rejectsRoundedTurn edges
              && not (List.exists sharesEndpoint edges) ->
        // A line without turns takes the area position of its first point.
        match geographicPointPolygonPosition referenceSystem start [ rings ] with
        | GeographicPointPosition.Interior ->
            Some geographicLineInsideArea
        | GeographicPointPosition.Outside ->
            Some { Intersects = false; Crosses = false; Touches = false; LineWithinPolygon = false }
        | _ -> None
    | [ ((first, last) as edge), point ] ->
        let a, b = geographicPointRadians first, geographicPointRadians last
        let endpointContact = edges |> List.exists (fun other -> other <> edge && sharesEndpoint other)
        if endpointContact || isEdgeVertex a b point then None
        else
            let fromInside = geographicTurnArrivesFromInside side a b point sourceStart
            match side a b sourceEnd with
            // An exit reached from outside establishes boundary contact.
            | 1 when sampled.Crosses && not fromInside ->
                if arrivesFromRoundedCorner edge a b point then None
                else Some geographicLineAreaTouch
            // An entry can expose an interior interval missed by sampling.
            | -1 when not sampled.Intersects && not fromInside ->
                let _, position = directedPosition ()
                if position point > 0.0 then Some geographicLineAreaCrossing
                else None
            | _ -> None
    | _ :: _ :: _ when not sampled.Intersects ->
        let length, position = directedPosition ()
        let turns =
            crossings
            |> List.choose (fun ((first, last), point) ->
                let a, b = geographicPointRadians first, geographicPointRadians last
                let offset = position point
                if offset <= 0.0 || offset >= length || isEdgeVertex a b point then None
                else
                    let fromInside = geographicTurnArrivesFromInside side a b point sourceStart
                    match side a b sourceEnd, fromInside with
                    | -1, false -> Some(offset, Entry)
                    | 1, true -> Some(offset, Exit)
                    | _ -> None)
        // An entry followed by an exit establishes an interior interval even
        // when the distance-based sampling misses every point in that interval.
        let hasInterior =
            turns
            |> List.sortBy fst
            |> List.pairwise
            |> List.exists (function (lower, Entry), (upper, Exit) -> lower < upper | _ -> false)
        if hasInterior then Some geographicLineAreaCrossing else None
    | _ -> None

type private GeographicMeridianPassage =
    { Point: float * float
      FromInside: bool
      After: GeographicPointPosition }

type private GeographicMeridianTurn =
    | DepartsInside
    | DepartsOutside
    | ContinuesAtVertex
    | FollowsEdge
    | PassesCorner of GeographicMeridianPassage
    | Arrives of fromInside: bool

// The inverse formula can lose the longitude offset in its cosine term.
// Bearings and the arc bounds decide whether a candidate contributes a turn.
let private tryOverlappingMeridian (south, longitude) (north, _) ring =
    ring
    |> List.pairwise
    |> List.tryPick (fun edge ->
        let (low, x), (high, y) = geographicLatitudeOrderedSegment edge
        if x = y && low < high && low < north && south < high && boostGeoEqual (cos (x - longitude)) 1.0 then Some x
        else None)

let private geographicPositionAfterTurn direction =
    if direction > 0 then GeographicPointPosition.Interior
    elif direction < 0 then GeographicPointPosition.Outside
    else GeographicPointPosition.Boundary

let private geographicMeridianDeparture side (first, last) corner before atVertex =
    // Sides are measured northbound, but the line can run south.
    let previous = if fst first < fst last then before else -before
    if atVertex <> 0 then geographicPositionAfterTurn -previous
    else
        let a, b, c = corner.Previous, corner.Vertex, corner.Following
        let next = side first last c
        let bend = side a b c
        if previous * next = -1 then geographicPositionAfterTurn next
        elif next = 0 && bend = previous then GeographicPointPosition.Boundary
        // The far endpoint can align with the outgoing edge even when
        // its vertex lies strictly to one side of the line.
        elif next = previous && bend = previous && side b c last = 0 then geographicPositionAfterTurn -bend
        else geographicPositionAfterTurn bend

let private geographicCollinearTurns side (first, last) corner fromInside depart =
    let a, b, c = corner.Previous, corner.Vertex, corner.Following
    let low, high = geographicSouthFirst (a, b)
    let south, north = geographicSouthFirst (first, last)
    let onEdge point = fst low <= fst point && fst point <= fst high
    let owns point = fst a <> fst point && onEdge point
    let interior point = fst south < fst point && fst point < fst north
    let sameDirection = (fst first < fst last) = (fst a < fst b)
    let bend = side a b c
    let passage after = PassesCorner { Point = b; FromInside = fromInside b; After = after }

    // Each edge owns its terminal vertex. On a shared arc that vertex
    // ends the overlap in one direction and starts it in the other.
    if interior b && bend <> 0 then
        if sameDirection then
            [ if owns first then FollowsEdge
              passage (geographicPositionAfterTurn bend) ]
        else
            [ passage GeographicPointPosition.Boundary
              if onEdge last then Arrives(fromInside last) ]
    elif owns first then
        if fst first = fst b && sameDirection then [ depart ContinuesAtVertex ]
        else [ FollowsEdge ]
    elif owns last then [ Arrives(fromInside last) ]
    elif interior a && interior b then
        if sameDirection then [ passage GeographicPointPosition.Boundary ] else []
    elif sameDirection && fst a <> fst last then [ FollowsEdge ]
    else []

let private geographicMeridianTurns referenceSystem flattening ((first, last) as source) =
    let distance = andoyerDistance platformMultiplyAdd false 1.0 flattening
    let bearing = geographicTurnAzimuth flattening
    let orderedSides = geographicOrderedSides distance bearing
    let orderedLine = geographicSouthFirst source
    let lineSide = orderedSides orderedLine
    let side = geographicTurnSide referenceSystem
    let along = geographicArcReaches distance bearing

    fun corner ->
        let a, b, c = corner.Previous, corner.Vertex, corner.Following
        let (low, high) as edge = geographicSouthFirst (a, b)
        let edgeSide = orderedSides edge
        let startSide, endSide = edgeSide first, edgeSide last
        let before, atVertex = lineSide a, lineSide b
        let isTip point = equalGeographicCoordinates point a || equalGeographicCoordinates point b
        let startsAtTip, endsAtTip = isTip first, isTip last
        let reaches point =
            startsAtTip || endsAtTip || (fst low <= fst point && fst point <= fst high && along edge point)

        let fromInside hit =
            if equalGeographicCoordinates hit b then geographicTurnApproach side (a, hit) (b, c) first
            else geographicTurnArrivesFromInside side a b hit first

        let depart continuation =
            if side b c last = 0 && side a b last = side a b c then continuation
            elif geographicTurnArrivesFromInside side a c b last then DepartsInside
            else DepartsOutside

        if startSide * endSide > 0 || before * atVertex > 0 then []
        elif (startSide = 0 && endSide = 0) || (before = 0 && atVertex = 0) then
            geographicCollinearTurns side source corner fromInside depart
        elif before = 0 then []
        // A rounded side can be zero at one end while only the other
        // endpoint actually coincides with the corner.
        elif startSide = 0 then
            if not (reaches first) then []
            elif atVertex = 0 && endsAtTip && not startsAtTip then
                [ PassesCorner { Point = last; FromInside = false; After = GeographicPointPosition.Boundary } ]
            elif atVertex = 0 then [ depart FollowsEdge ]
            elif side a b last = -1 then [ DepartsInside ]
            else [ DepartsOutside ]
        elif endSide = 0 then
            if atVertex = 0 && startsAtTip && not endsAtTip then [ DepartsOutside ]
            elif reaches last then [ Arrives(fromInside last) ]
            else []
        else
            let contact =
                if startsAtTip then Some first
                elif endsAtTip then Some last
                elif atVertex <> 0 then tryGeographicTurnCrossing flattening distance bearing orderedLine edge
                elif along orderedLine b then Some b
                else None
            match contact with
            | None -> []
            | Some point ->
                let after = geographicMeridianDeparture side source corner before atVertex
                [ PassesCorner { Point = point; FromInside = fromInside point; After = after } ]

// Adjacent edges can report both an exit and a continuation at the same
// point. Only distinct contacts enclose an exterior interval.
let private geographicMeridianIntervals arrives initial passages =
    let coincidentExit exit continuation =
        exit.After = GeographicPointPosition.Outside
        && continuation.After = GeographicPointPosition.Boundary
        && equalGeographicCoordinates exit.Point continuation.Point

    let rec collect positions = function
        | [] -> positions
        | exit :: (next :: _ as rest) when coincidentExit exit next -> collect positions rest
        | [ last ] when last.After = GeographicPointPosition.Boundary && not arrives ->
            GeographicPointPosition.Outside :: positions
        | turn :: rest -> collect (turn.After :: positions) rest

    collect [ initial ] passages

let private geographicMeridianRelation start turns =
    let has turn = List.contains turn turns
    let follows = has FollowsEdge || has ContinuesAtVertex
    // A meridian is monotone in latitude. Sort from the source endpoint
    // regardless of where the ring starts, with continuations last at a tie.
    let sourceOrder passage =
        abs (fst passage.Point - fst start), passage.After = GeographicPointPosition.Boundary
    let passages =
        turns
        |> List.choose (function PassesCorner passage -> Some passage | _ -> None)
        |> List.sortBy sourceOrder

    match passages with
    | first :: _ ->
        let initial =
            if has DepartsInside then GeographicPointPosition.Interior
            elif has DepartsOutside then GeographicPointPosition.Outside
            elif follows then GeographicPointPosition.Boundary
            elif first.FromInside then GeographicPointPosition.Interior
            else GeographicPointPosition.Outside
        let arrives = turns |> List.exists (function Arrives _ -> true | _ -> false)
        let positions = geographicMeridianIntervals arrives initial passages
        if not (List.contains GeographicPointPosition.Interior positions) then geographicLineAreaTouch
        elif List.contains GeographicPointPosition.Outside positions then geographicLineAreaCrossing
        else geographicLineInsideArea
    | [] when has DepartsInside && has ContinuesAtVertex -> geographicLineAreaCrossing
    | [] when has DepartsInside -> geographicLineInsideArea
    | [] when has DepartsOutside || follows -> geographicLineAreaTouch
    | [] ->
        turns
        |> List.tryPick (function Arrives inside -> Some inside | _ -> None)
        |> function
            | Some true -> geographicLineInsideArea
            | Some false -> geographicLineAreaTouch
            | None -> geographicLineAreaIntersection

let private tryGeographicMeridianTurns referenceSystem (start, endpoint) rings =
    let source = geographicPointRadians start, geographicPointRadians endpoint
    let south, north = geographicSouthFirst source
    let classify meridian =
        let _, flattening = geographicIntersectionSpheroid referenceSystem
        let bounds edge =
            geographicEdgeBoundsRadians flattening edge
            |> expandGeographicBounds geographicSectionExpansion
        let lineBounds = bounds source
        let nearby corner = geographicBoundsIntersect lineBounds (bounds (corner.Previous, corner.Vertex))
        let adjacent corner = snd corner.Previous = meridian || snd corner.Vertex = meridian
        let candidates =
            geographicTurnRings referenceSystem rings
            |> List.collect (geographicRingCorners >> Array.filter nearby >> Array.toList)

        // A nearby meridian can span the line while an unrelated hole
        // or notch crosses it. Leave those polygons to the general test.
        if not (List.forall adjacent candidates) then None
        else
            let turns = geographicMeridianTurns referenceSystem flattening source
            match List.collect turns candidates with
            | [] ->
                match geographicPointPolygonPosition referenceSystem start [ rings ] with
                | GeographicPointPosition.Interior -> Some geographicLineInsideArea
                | GeographicPointPosition.Boundary -> Some geographicLineAreaIntersection
                | GeographicPointPosition.Outside -> Some { geographicLineAreaIntersection with Intersects = false }
            | turns -> Some(geographicMeridianRelation (fst source) turns)

    if snd south <> snd north || fst south = fst north then None
    else rings |> List.tryPick (tryOverlappingMeridian south north) |> Option.bind classify

let internal geographicLinePolygonTopology referenceSystem lines polygons =
    let sample () = sampleGeographicLinePolygonTopology referenceSystem lines polygons
    match lines, polygons with
    | [ [ start; endpoint ] ], [ rings ] ->
        let segment = start, endpoint
        match tryGeographicMeridianTurns referenceSystem segment rings with
        | Some topology -> topology
        | None ->
            let sampled = sample ()
            let refined =
                if sampled.LineWithinPolygon then tryGeographicPairedTurns referenceSystem segment rings
                elif sampled.Crosses || not sampled.Intersects then tryGeographicLineAreaTurns referenceSystem segment rings sampled
                else None
            Option.defaultValue sampled refined
    | _ -> sample ()

let internal geographicPolygonPolygonDistance referenceSystem firstPolygons secondPolygons =
    let firstRings = firstPolygons |> List.collect id
    let secondRings = secondPolygons |> List.collect id
    match geographicLinePolygonDistance referenceSystem firstRings secondPolygons,
          geographicLinePolygonDistance referenceSystem secondRings firstPolygons with
    | Some first, Some second -> Some(min first second)
    | Some distance, None
    | None, Some distance -> Some distance
    | None, None -> None

type internal GeographicPolygonTopology =
    { Touches: bool
      Overlaps: bool
      FirstContainsSecond: bool
      SecondContainsFirst: bool }

let internal geographicPolygonPolygonTopology referenceSystem firstPolygons secondPolygons =
    let boundaryPositions source target =
        let targetRings = List.concat target
        let sharedBoundary start endpoint =
            targetRings
            |> List.exists (fun ring ->
                ring
                |> List.pairwise
                |> List.exists (fun segment ->
                    geographicPointOnLineSegment referenceSystem start segment
                    && geographicPointOnLineSegment referenceSystem endpoint segment))
        let classify point =
            let position = geographicPointPolygonPosition referenceSystem point target
            match position with
            | GeographicPointPosition.Boundary -> position
            | _ ->
                // ponytail: Thomas interpolation can move a shared edge sample by about 0.1 m.
                // Keep the fallback at 0.2 m until boundary intersection no longer uses samples.
                let nearRing ring =
                    geographicPointLineDistance referenceSystem point [ ring ]
                    |> Option.exists (fun distance -> distance < 0.2)
                if List.exists nearRing targetRings then GeographicPointPosition.Boundary else position
        source
        |> List.collect id
        |> List.collect (fun ring ->
            ring
            |> List.pairwise
            |> List.collect (fun (start, endpoint) ->
                if sharedBoundary start endpoint then [ GeographicPointPosition.Boundary ]
                else
                    sampleGeographicSegment referenceSystem start endpoint
                    |> Array.map classify
                    |> Array.toList))
    let firstInSecond = boundaryPositions firstPolygons secondPolygons
    let secondInFirst = boundaryPositions secondPolygons firstPolygons
    let hasInterior positions =
        positions |> List.contains GeographicPointPosition.Interior
    let hasOutside positions =
        positions |> List.contains GeographicPointPosition.Outside
    let allBoundary positions =
        not (List.isEmpty positions)
        && List.forall ((=) GeographicPointPosition.Boundary) positions
    let sameBoundary = allBoundary firstInSecond && allBoundary secondInFirst
    let firstContainsSecond = not (hasOutside secondInFirst) && (hasInterior secondInFirst || sameBoundary)
    let secondContainsFirst = not (hasOutside firstInSecond) && (hasInterior firstInSecond || sameBoundary)
    let intersects = geographicPolygonPolygonDistance referenceSystem firstPolygons secondPolygons = Some 0.0
    let overlaps =
        intersects && not firstContainsSecond && not secondContainsFirst
        && (hasInterior firstInSecond || hasInterior secondInFirst)
    { Touches = intersects && not overlaps && not firstContainsSecond && not secondContainsFirst
      Overlaps = overlaps
      FirstContainsSecond = firstContainsSecond
      SecondContainsFirst = secondContainsFirst }

let internal discreteFrechetDistance
    (pointDistance: float * float -> float * float -> float)
    (first: (float * float) list)
    (second: (float * float) list)
    =
    let rows, columns = if first.Length >= second.Length then first, second else second, first
    let columns = List.toArray columns
    let costs = Array.create columns.Length Double.PositiveInfinity
    let mutable firstRow = true

    for point in rows do
        let mutable left = Double.PositiveInfinity
        let mutable diagonal = if firstRow then 0.0 else Double.PositiveInfinity

        // A traversal can advance either line or both. Keep the least
        // possible maximum separation for each pair of current vertices.
        for index in 0 .. columns.Length - 1 do
            let above = costs.[index]
            let cost = max (pointDistance point columns.[index]) (min diagonal (min left above))
            costs.[index] <- cost
            diagonal <- above
            left <- cost

        firstRow <- false

    costs.[columns.Length - 1]

let internal discreteHausdorffDistance pointDistance first second =
    let nearest point targets =
        let mutable best = Double.PositiveInfinity
        let mutable index = 0
        for target in targets do
            Limits.checkQueryCancellation index
            best <- min best (pointDistance point target)
            index <- index + 1
        best

    let directed vertices targets =
        vertices |> List.fold (fun longest point -> max longest (nearest point targets)) 0.0

    let betweenComponents sources targets =
        sources |> List.fold (fun longest vertices ->
            targets |> List.fold (fun longest target -> max longest (directed vertices target)) longest) 0.0

    match first, second with
    | GPoint(x, y), GMultiPoint points
    | GMultiPoint points, GPoint(x, y) -> Some(nearest (x, y) points)
    | GLineString vertices, GLineString targets
    | GMultiPoint vertices, GMultiPoint targets -> Some(directed vertices targets)
    | GLineString vertices, GMultiLineString targets
    | GMultiLineString targets, GLineString vertices -> Some(betweenComponents [ vertices ] targets)
    | GMultiLineString sources, GMultiLineString targets -> Some(betweenComponents sources targets)
    | _ -> None

let internal lineworkLength (segmentDistance: float * float -> float * float -> float) =
    let length (points: (float * float) list) =
        points
        |> List.pairwise
        |> List.sumBy (fun (first, second) -> segmentDistance first second)

    function
    | GLineString points -> Some(length points)
    | GMultiLineString lines -> Some(lines |> List.sumBy length)
    | _ -> None

let internal interpolateLinePoints
    (segmentDistance: float * float -> float * float -> float)
    (pointAlong: float * float -> float * float -> float -> float -> float * float)
    spacing
    multiple
    (points: (float * float) list)
    =
    match points with
    | [] -> []
    | first :: rest when spacing <= 0.0 -> [ first ]
    | first :: rest ->
        let result = ResizeArray<float * float>()
        let mutable previous = first
        let mutable start = first
        let mutable previousDistance = 0.0
        let mutable nextDistance = spacing

        for endpoint in rest do
            let currentDistance = previousDistance + segmentDistance previous endpoint
            while currentDistance >= nextDistance && (multiple || result.Count = 0) do
                let remainingDistance = currentDistance - previousDistance
                let fraction = (nextDistance - previousDistance) / remainingDistance
                let point = pointAlong start endpoint fraction remainingDistance
                result.Add point
                start <- point
                previousDistance <- nextDistance
                nextDistance <- nextDistance + spacing
            previousDistance <- currentDistance
            previous <- endpoint
            start <- endpoint

        if result.Count = 0 then result.Add previous
        List.ofSeq result

let private strategyCodeAndPoints = function
    | BufferStrategy.EndRound points -> 1, points
    | BufferStrategy.EndFlat -> 2, 0.0
    | BufferStrategy.JoinRound points -> 3, points
    | BufferStrategy.JoinMiter points -> 4, points
    | BufferStrategy.PointCircle points -> 5, points
    | BufferStrategy.PointSquare -> 6, 0.0

let internal encodeBufferStrategy strategy =
    let code, points = strategyCodeAndPoints strategy
    let bytes = Array.zeroCreate<byte> encodedStrategyLength
    BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(0, strategyCodeLength), code)
    BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(strategyCodeLength, sizeof<double>), BitConverter.DoubleToInt64Bits points)
    bytes

let internal tryDecodeBufferStrategy (bytes: byte[]) =
    if bytes.Length <> encodedStrategyLength then
        None
    else
        let code = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(0, strategyCodeLength))

        let points =
            BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(strategyCodeLength, sizeof<double>))
            |> BitConverter.Int64BitsToDouble
        let positive = Double.IsFinite points && points > 0.0
        let validPoints = positive && points <= float Limits.maxPointsInGeometryLimit

        match code with
        | 1 when validPoints -> Some(BufferStrategy.EndRound points)
        | 2 when points = 0.0 -> Some BufferStrategy.EndFlat
        | 3 when validPoints -> Some(BufferStrategy.JoinRound points)
        | 4 when positive -> Some(BufferStrategy.JoinMiter points)
        | 5 when validPoints -> Some(BufferStrategy.PointCircle points)
        | 6 when points = 0.0 -> Some BufferStrategy.PointSquare
        | _ -> None

let internal geometryCrossesPlanar first second =
    let first, second = geometryToNts first, geometryToNts second
    if first.IsEmpty || second.IsEmpty then None
    else
        match int first.Dimension, int second.Dimension with
        | 0, 1 | 0, 2 | 1, 1 | 1, 2 -> Some(RelateNG.Relate(first, second, RelatePredicate.Crosses()))
        | _ -> None

let internal geometryOverlapsPlanar first second =
    let first, second = geometryToNts first, geometryToNts second
    if first.IsEmpty || second.IsEmpty || first.Dimension <> second.Dimension then None
    else Some(RelateNG.Relate(first, second, RelatePredicate.Overlaps()))

let private fromNts srid (geometry: NetTopologySuite.Geometries.Geometry) =
    if geometry.IsEmpty then
        Ok { Srid = srid; Shape = GEmpty }
    else
        match geometry |> WKBWriter().Write |> tryGeometryFromWkb srid with
        | Some result -> Ok result
        | None -> Error "the result cannot be represented as a MySQL geometry"

let private attempt srid operation =
    try
        operation () |> fromNts srid
    with
    | :? NetTopologySuite.Geometries.TopologyException as error -> Error error.Message
    | :? ParseException as error -> Error error.Message
    | :? ArgumentException as error -> Error error.Message

let private collectionParts shape =
    let prependAll retained values = List.fold (fun rest value -> value :: rest) retained values
    let rec split (points, lines, polygons) = function
        | GEmpty -> points, lines, polygons
        | GPoint(latitude, longitude) -> (latitude, longitude) :: points, lines, polygons
        | GMultiPoint members -> prependAll points members, lines, polygons
        | GLineString line -> points, line :: lines, polygons
        | GMultiLineString members -> points, prependAll lines members, polygons
        | GPolygon polygon -> points, lines, polygon :: polygons
        | GMultiPolygon members -> points, lines, prependAll polygons members
        | GGeometryCollection members -> List.fold (fun parts geometry -> split parts geometry.Shape) (points, lines, polygons) members

    let points, lines, polygons = split ([], [], []) shape
    List.rev points, List.rev lines, List.rev polygons

let private planarOverlayFunction = function
    | OverlayKind.Intersection -> SpatialFunction.Intersection
    | OverlayKind.Union -> SpatialFunction.Union
    | OverlayKind.Difference -> SpatialFunction.Difference
    | OverlayKind.SymmetricDifference -> SpatialFunction.SymDifference

let private overlayPlanarCollection kind srid first second =
    let geometry shape = { Srid = srid; Shape = shape }
    let toNts = geometry >> geometryToNts
    let collection = List.map geometry >> GGeometryCollection
    let isCollection = function GGeometryCollection _ | GEmpty -> true | _ -> false

    let narrow = function
        | GMultiPoint [ (x, y) ] -> GPoint(x, y)
        | GMultiLineString [ line ] -> GLineString line
        | GMultiPolygon [ polygon ] -> GPolygon polygon
        | shape -> shape

    let group points lines polygons =
        [ if not (List.isEmpty polygons) then GMultiPolygon polygons
          if not (List.isEmpty lines) then GMultiLineString lines
          if not (List.isEmpty points) then GMultiPoint points ]

    let pack = function
        | [] -> GEmpty
        | [ shape ] -> narrow shape
        | shapes -> collection shapes

    let packMembers (points, lines, polygons) =
        match group points lines polygons with
        | [] -> GEmpty
        | [ shape ] -> narrow shape
        | _ -> collection [ yield! List.map GPolygon polygons
                            yield! List.map GLineString lines
                            for x, y in points do GPoint(x, y) ]

    let orientPolygon = List.mapi (fun index ring ->
        let expectedSign = if index = 0 then 1 else -1
        if planarRingAreaSign ring = -expectedSign then List.rev ring else ring)

    let pair operation left right =
        let output =
            OverlayNGRobust.Overlay(toNts left, toNts right, planarOverlayFunction operation)
            |> fromNts srid
        match output with
        | Ok result -> result.Shape
        | Error detail -> invalidArg "geometry" detail

    let clipLine mask line =
        let _, lines, _ = collectionParts (pair OverlayKind.Difference (GLineString line) mask)
        lines

    let pointSelection keep masks points =
        match masks with
        | [] -> if keep then [] else points
        | masks ->
            let masks = masks |> List.map (toNts >> RelateNG.Prepare)
            points
            |> List.mapi (fun index ((x, y) as coordinates) ->
                Limits.checkQueryCancellation index
                let point = toNts (GPoint(x, y))
                let hit = masks |> List.exists (fun mask -> mask.Evaluate(point, RelatePredicate.Intersects()))
                if hit = keep then Some coordinates else None)
            |> List.choose id

    let normalize (points, lines, polygons) =
        let polygons =
            polygons
            |> List.indexed
            |> List.fold (fun area (index, polygon) ->
                Limits.checkQueryCancellation index
                let polygon = GPolygon(orientPolygon polygon)
                if area = GEmpty then polygon else pair OverlayKind.Union area polygon) GEmpty
            |> collectionParts |> fun (_, _, polygons) -> List.map orientPolygon polygons
        let lines =
            let exterior =
                if polygons.IsEmpty then lines
                else List.collect (clipLine (GMultiPolygon polygons)) lines
            exterior |> List.distinctBy (fun line -> min line (List.rev line))
        let points =
            points |> List.distinct
            |> pointSelection false (group [] lines polygons)
        points, lines, polygons

    let parts shape =
        let points, lines, polygons = collectionParts shape
        if isCollection shape then normalize (points, lines, polygons)
        else points, lines, List.map orientPolygon polygons

    let subtract (points, lines, polygons) (otherPoints, otherLines, otherPolygons) =
        let area = if List.isEmpty otherPolygons then None else Some(GMultiPolygon otherPolygons)
        let polygons =
            match area, polygons with
            | Some mask, _ :: _ ->
                let _, _, exterior = collectionParts (pair OverlayKind.Difference (GMultiPolygon polygons) mask)
                List.map orientPolygon exterior
            | _ -> polygons
        let lines =
            let subtractLine segments mask =
                segments |> List.collect (fun line ->
                    // A point contact leaves the original line intact.
                    let _, overlap, _ = collectionParts (pair OverlayKind.Intersection (GLineString line) mask)
                    if overlap.IsEmpty then [ line ] else clipLine mask line)
            let exterior = area |> Option.map (fun mask -> List.collect (clipLine mask) lines) |> Option.defaultValue lines
            List.fold subtractLine exterior (List.map GLineString otherLines)
        let points = pointSelection false (group otherPoints otherLines otherPolygons) points
        points, lines, polygons

    let intersect left right =
        let intersectGroup first second =
            match first, second with
            | GMultiPoint points, mask
            | mask, GMultiPoint points ->
                GMultiPoint(pointSelection true [ mask ] points)
            | _ -> pair OverlayKind.Intersection first second

        let grouping (points, lines, polygons) = group points lines polygons
        let leftGroups, rightGroups = grouping left, grouping right
        let members =
            [ for first in leftGroups do
                for second in rightGroups do
                    let points, lines, polygons = intersectGroup first second |> collectionParts
                    yield! List.map (orientPolygon >> GPolygon) polygons
                    yield! List.map GLineString lines
                    for x, y in points do GPoint(x, y) ]
            |> List.distinct
        match leftGroups, rightGroups with
        // MySQL emits the results of each dimension as collection members.
        | _ :: _ :: _, _ | _, _ :: _ :: _ -> pack members
        | _ -> members |> collection |> collectionParts |> packMembers

    let append (p1, l1, a1) (p2, l2, a2) = p1 @ p2, l1 @ l2, a1 @ a2

    let rec cleanTree = function
        | GGeometryCollection members ->
            match members |> List.map (fun memberGeometry -> cleanTree memberGeometry.Shape) |> List.filter ((<>) GEmpty) |> List.distinct with
            | [] -> GEmpty
            | shapes -> collection shapes
        | GPolygon polygon -> GPolygon(orientPolygon polygon)
        | GMultiPolygon polygons -> GMultiPolygon(List.map orientPolygon polygons)
        | shape -> shape

    match kind with
    | OverlayKind.Union ->
        // The collection supplies the first members even when SQL puts it on the right.
        let left, right = if isCollection first then first, second else second, first
        append (collectionParts left) (collectionParts right) |> normalize |> packMembers
    | OverlayKind.Intersection ->
        if isCollection first then intersect (parts first) (parts second)
        else intersect (parts second) (parts first)
    | OverlayKind.Difference -> subtract (parts first) (parts second) |> packMembers
    | OverlayKind.SymmetricDifference ->
        match first, second with
        | GEmpty, GGeometryCollection _ -> cleanTree second
        | _ ->
            let left, right =
                if isCollection first then parts first, parts second
                else parts second, parts first
            let points, lines, polygons = append (subtract left right) (subtract right left)
            let points, lines, polygons = normalize (points, lines, polygons)
            match first, second with
            | (GPoint _ | GMultiPoint _), GGeometryCollection _
            | GGeometryCollection _, (GPoint _ | GMultiPoint _) ->
                group points lines polygons |> List.rev |> pack
            | GGeometryCollection _, GEmpty when polygons.IsEmpty -> packMembers (points, lines, polygons)
            | GGeometryCollection _, (GGeometryCollection _ | GEmpty) ->
                group points lines polygons |> List.rev |> pack
            | GGeometryCollection _, (GLineString _ | GMultiLineString _)
            | (GLineString _ | GMultiLineString _), GGeometryCollection _ ->
                group points lines polygons
                |> List.map (function GMultiLineString _ as shape -> narrow shape | shape -> shape)
                |> pack
            | _ ->
                group points lines polygons
                |> List.map (function GMultiPolygon _ as shape -> narrow shape | shape -> shape)
                |> pack

let internal overlay kind (first: Geometry) (second: Geometry) =
    attempt first.Srid (fun () ->
        match first.Shape, second.Shape with
        | (GGeometryCollection _ | GEmpty), _
        | _, (GGeometryCollection _ | GEmpty) ->
            geometryToNts { first with Shape = overlayPlanarCollection kind first.Srid first.Shape second.Shape }
        | _ -> OverlayNGRobust.Overlay(geometryToNts first, geometryToNts second, planarOverlayFunction kind))

// Points compare in radians. A cell is wider than the relative comparison
// tolerance anywhere in the geographic coordinate domain.
let private geographicPointIndex () =
    let cellWidth = 8.0 * machineEpsilon
    let cells = System.Collections.Generic.Dictionary<int64 * int64, ResizeArray<float * float>>()
    let cell coordinate = int64 (floor (coordinate / cellWidth))

    let contains point =
        let latitude, longitude = geographicPointRadians point
        let x, y = cell latitude, cell longitude
        let mutable found = false
        for i in x - 1L .. x + 1L do
            for j in y - 1L .. y + 1L do
                if not found then
                    match cells.TryGetValue((i, j)) with
                    | true, candidates ->
                        found <- candidates |> Seq.exists (equalGeographicCoordinates (latitude, longitude))
                    | _ -> ()

        found

    let add point =
        let latitude, longitude = geographicPointRadians point
        let key = cell latitude, cell longitude
        match cells.TryGetValue key with
        | true, candidates -> candidates.Add((latitude, longitude))
        | _ -> cells.Add(key, ResizeArray([ latitude, longitude ]))

    contains, add

let private distinctGeographicPointsBy coordinates points =
    let contains, add = geographicPointIndex ()

    points
    |> List.filter (fun point ->
        let position = coordinates point
        if contains position then false
        else
            add position
            true)

let private distinctGeographicPoints points = distinctGeographicPointsBy id points

let private geographicPointResult points =
    match distinctGeographicPoints points with
    | [] -> GEmpty
    | [ (latitude, longitude) ] -> GPoint(latitude, longitude)
    | points -> GMultiPoint points

let internal geographicPointMembers = function
    | GPoint(latitude, longitude) -> Some [ latitude, longitude ]
    | GMultiPoint points -> Some points
    | _ -> None

let internal geographicPointMembership = function
    | [] -> fun _ -> false
    | [ point ] -> geographicPointRadians >> equalGeographicCoordinates (geographicPointRadians point)
    | points ->
        let contains, add = geographicPointIndex ()
        points |> List.distinct |> List.iter add
        contains

let private orderRelationPoints comparePoints (points: (float * float) array) =
    let insertionThreshold = 16
    let less first second = comparePoints first second < 0
    let swap first second =
        let value = points[first]
        points[first] <- points[second]
        points[second] <- value

    let median first middle last =
        if less points[first] points[middle] then
            if less points[middle] points[last] then middle
            elif less points[first] points[last] then last
            else first
        elif less points[first] points[last] then first
        elif less points[middle] points[last] then last
        else middle

    let partition first endExclusive =
        swap first (median (first + 1) (first + (endExclusive - first) / 2) (endExclusive - 1))
        let pivot = points[first]
        let mutable left = first + 1
        let mutable right = endExclusive - 1
        while left < right do
            while left < endExclusive && less points[left] pivot do left <- left + 1
            while right > first && less pivot points[right] do right <- right - 1
            if left < right then
                swap left right
                left <- left + 1
                right <- right - 1

        if left = right && less points[left] pivot then left + 1 else left

    let rec orderPartitions first endExclusive depth =
        if endExclusive - first > insertionThreshold then
            if depth = 0 then
                let exactOrder =
                    System.Collections.Generic.Comparer<_>.Create(fun (latitude, longitude) (otherLatitude, otherLongitude) ->
                        Operators.compare (longitude, latitude) (otherLongitude, otherLatitude))

                Array.Sort(points, first, endExclusive - first, exactOrder)
            else
                let split = partition first endExclusive
                orderPartitions split endExclusive (depth - 1)
                orderPartitions first split (depth - 1)

    orderPartitions 0 points.Length (2 * System.Numerics.BitOperations.Log2(uint32 points.Length))

    for index in 1 .. points.Length - 1 do
        let point = points[index]
        if index < insertionThreshold && less point points[0] then
            Array.Copy(points, 0, points, 1, index)
            points[0] <- point
        else
            let mutable target = index
            while target > 0 && less point points[target - 1] do
                points[target] <- points[target - 1]
                target <- target - 1

            points[target] <- point

let private compareRelationPoint (y, x) (otherY, otherX) =
    let compareCoordinate first second = if boostGeoEqual first second then 0 else Operators.compare first second
    match compareCoordinate x otherX with
    | 0 -> compareCoordinate y otherY
    | order -> order

// MySQL's lower-bound search depends on the ordering of near-equal points
// because the coordinate tolerance is not transitive. Match the oracle's
// partition and insertion order, with bounds and an exact depth fallback.
let private orderedPointMembership coordinates points =
    let ordered = points |> List.map coordinates |> List.toArray
    orderRelationPoints compareRelationPoint ordered

    fun point ->
        let target = coordinates point
        let mutable lower = 0
        let mutable upper = ordered.Length
        while lower < upper do
            let middle = lower + (upper - lower) / 2
            if compareRelationPoint ordered[middle] target < 0 then lower <- middle + 1
            else upper <- middle

        lower < ordered.Length && compareRelationPoint target ordered[lower] >= 0

let internal geographicOrderedPointMembership = orderedPointMembership geographicPointRadians
let internal cartesianOrderedPointMembership = orderedPointMembership (fun (x, y) -> y, x)

let private overlayGeographicPoints kind firstShape (first: (float * float) list) secondShape (second: (float * float) list) =
    // MySQL dispatches a Point before a MultiPoint for the commutative
    // operations, and walks the smaller MultiPoint in an intersection.
    let left, right =
        match firstShape, secondShape with
        | GMultiPoint _, GPoint _ -> (secondShape, second), (firstShape, first)
        | _ -> (firstShape, first), (secondShape, second)

    let membership shape otherShape other =
        match shape, otherShape with
        | GMultiPoint _, GMultiPoint _ -> geographicOrderedPointMembership other
        | _ -> geographicPointMembership other

    let except (shape, points) (otherShape, other) =
        points |> List.filter (membership shape otherShape other >> not)

    let intersection (shape, points) (otherShape, other) =
        if List.length points <= List.length other then points |> List.filter (membership shape otherShape other)
        else other |> List.filter (membership otherShape shape points)

    let union leftOperand rightOperand = snd leftOperand @ except rightOperand leftOperand

    let points =
        match kind with
        | OverlayKind.Intersection -> intersection left right
        | OverlayKind.Difference -> except (firstShape, first) (secondShape, second)
        | OverlayKind.Union -> union left right
        | OverlayKind.SymmetricDifference ->
            let included = union left right
            let shared = intersection left right
            except (GMultiPoint included, included) (GMultiPoint shared, shared)

    geographicPointResult points

let private orientGeographicPolygons referenceSystem =
    let polygon = orientGeographicPolygonRings referenceSystem

    function
    | GPolygon rings -> GPolygon(polygon rings)
    | GMultiPolygon polygons -> GMultiPolygon(List.map polygon polygons)
    | shape -> shape

let private narrowGeographicOverlayShape = function
    | GMultiPolygon [ rings ] -> GPolygon rings
    | GMultiLineString [ line ] -> GLineString line
    | GMultiPoint points -> geographicPointResult points
    | shape -> shape

let private equatorialSegment ((startLatitude, _), (endLatitude, _)) =
    startLatitude = 0.0 && endLatitude = 0.0

let private supportedGeographicOverlaySegment ((startLatitude, startLongitude), (endLatitude, endLongitude)) =
    abs startLatitude < 90.0 && abs endLatitude < 90.0
    && not (boostGeoEqual (abs (longitudeDistance startLongitude endLongitude)) 180.0)

let private tryGeographicCrossingPointWith rounding mapLongitude referenceSystem first second =
    tryGeographicSegmentCrossingWith rounding referenceSystem first second
    |> Option.map (fun (latitude, longitude) -> latitude / mysqlRadians 1.0, mapLongitude longitude / mysqlRadians 1.0)

let private tryGeographicCrossingPoint = tryGeographicCrossingPointWith ContractedCrossing

let private geographicAxisOffset equatorial (firstLatitude, firstLongitude) (secondLatitude, secondLongitude) =
    if equatorial then longitudeDistanceRadians (mysqlRadians firstLongitude) (mysqlRadians secondLongitude)
    else mysqlRadians secondLatitude - mysqlRadians firstLatitude

let private nearGeographicAxisSpan referenceSystem equatorial ((a, b) as first) ((c, d) as second) =
    let offset = geographicAxisOffset equatorial
    let unitEllipsoid = { referenceSystem with SemiMajorAxis = Some 1.0 }
    let distance left right =
        geographicInverseDistanceRadians false unitEllipsoid (geographicPointRadians left) (geographicPointRadians right)

    // Measure both segments from the shorter segment's origin. Switching to
    // the longer segment can round a nearby endpoint against a different cut.
    let start, endpoint =
        let segment = if distance a b <= distance c d then first else second
        if not equatorial && fst (fst segment) > fst (snd segment) then snd segment, fst segment
        else segment

    let length = distance start endpoint
    let project point =
        let magnitude = distance start point
        let signed = if offset start point * offset start endpoint < 0.0 then -magnitude else magnitude
        if boostGeoEqual signed 0.0 || boostGeoEqual (offset start point) 0.0 then 0.0
        elif boostGeoEqual signed length || boostGeoEqual (offset endpoint point) 0.0 then length
        else signed

    let position value start endpoint =
        if boostGeoEqual value start || boostGeoEqual value endpoint then GeographicPointPosition.Boundary
        elif min start endpoint < value && value < max start endpoint then GeographicPointPosition.Interior
        else GeographicPointPosition.Outside

    let a1, a2, b1, b2 = project a, project b, project c, project d
    let covered value low high = position value low high <> GeographicPointPosition.Outside
    let interior value low high = position value low high = GeographicPointPosition.Interior

    // A rounded endpoint tie belongs to the first operand.
    [ if covered a1 b1 b2 then yield a
      if interior b1 a1 a2 then yield c
      if covered a2 b1 b2 then yield b
      if interior b2 a1 a2 then yield d ]
    |> List.truncate 2

let private tryNearGeographicAxisIntersection referenceSystem ((a, b) as first) ((c, d) as second) =
    let equatorial = equatorialSegment first && equatorialSegment second
    let sharedMeridian = snd a = snd b && snd a = snd c && snd a = snd d
    if not (equatorial || sharedMeridian) then None
    else
        let offset = geographicAxisOffset equatorial
        // An inverse based on acos can round a close endpoint to zero distance.
        // Keep the ordinary segment path outside this rounding region.
        let near = 2.0 * sqrt machineEpsilon
        let length segment = abs (offset (fst segment) (snd segment))
        let touches firstPoint firstAway secondPoint secondAway =
            let gap = offset firstPoint secondPoint
            if gap = 0.0 || abs gap > near || abs gap >= min (length first) (length second) then None
            elif offset firstPoint firstAway * offset secondPoint secondAway > 0.0 then
                Some(nearGeographicAxisSpan referenceSystem equatorial first second)
            else
                let separated = gap * offset secondPoint secondAway > 0.0
                // Boost tests the expanded longitude envelope before finding
                // a common endpoint. Meridians keep their latitude ordering.
                let margin = geographicSectionExpansion * machineEpsilon * max 1.0 (abs (mysqlRadians (snd firstPoint)))
                if separated && (not equatorial || abs gap > margin) then Some []
                else
                    let inverse left right =
                        geographicInverseDistanceRadians false referenceSystem (geographicPointRadians left) (geographicPointRadians right)
                        / referenceSystem.SemiMajorAxis.Value
                    let segment, join, query =
                        if inverse a b <= inverse c d then first, firstPoint, secondPoint
                        else second, secondPoint, firstPoint
                    let start, endpoint =
                        let start, endpoint = segment
                        if not equatorial && fst start > fst endpoint then endpoint, start else start, endpoint
                    let distance = inverse start endpoint
                    let projected =
                        let magnitude = inverse start query
                        if offset start query * offset start endpoint < 0.0 then -magnitude else magnitude
                    let joiningStart = join = start
                    let boundary = if joiningStart then 0.0 else distance
                    if boostGeoEqual projected boundary then Some [ firstPoint ]
                    elif (if joiningStart then projected > boundary else projected < boundary) then Some [ firstPoint; secondPoint ]
                    else Some []

        [ a, b, c, d; a, b, d, c; b, a, c, d; b, a, d, c ]
        |> List.tryPick (fun (firstPoint, firstAway, secondPoint, secondAway) -> touches firstPoint firstAway secondPoint secondAway)

type private GeographicLinePiece =
    { Start: float * float
      End: float * float
      CoveringComponents: int list
      StartsSegment: bool
      BreakBefore: bool }

let private partitionGeographicLineSegment referenceSystem pointContacts otherSegments ((start, endpoint) as segment) =
    let equatorial = equatorialSegment segment
    let distance =
        if equatorial || snd start = snd endpoint then
            // Coordinate order remains distinct when the inverse rounds equal.
            geographicAxisOffset equatorial start >> abs
        else geographicPointDistance referenceSystem start
    let includeContacts = Option.isSome pointContacts
    let initialContacts =
        pointContacts
        |> Option.defaultValue []
        |> List.filter (fun point -> geographicPointOnLineSegment referenceSystem point segment)

    let contacts, intervals =
        otherSegments
        |> List.fold (fun (contacts, intervals) (componentIndex, other) ->
            let points =
                tryNearGeographicAxisIntersection referenceSystem segment other
                |> Option.defaultWith (fun () -> geographicSharedSegmentEndpoints referenceSystem segment other)
            match points with
            | [ point ] -> (if includeContacts then point :: contacts else contacts), intervals
            | [] when includeContacts ->
                let crossing = tryGeographicCrossingPoint normalizedLongitudeRadians referenceSystem segment other
                Option.toList crossing @ contacts, intervals
            | [] -> contacts, intervals
            | points ->
                let ordered = List.sortBy distance points
                contacts, (List.head ordered, List.last ordered, componentIndex) :: intervals) (initialContacts, [])

    let pieces =
        if List.isEmpty intervals then
            [ { Start = start; End = endpoint; CoveringComponents = []; StartsSegment = true; BreakBefore = false } ]
        else
            let covered = intervals |> List.map (fun (first, last, componentIndex) -> distance first, distance last, componentIndex)
            [ yield start
              yield endpoint
              for first, last, _ in intervals do
                  yield first
                  yield last ]
            |> List.distinct
            |> List.map (fun point -> distance point, point)
            |> List.sortBy fst
            |> List.pairwise
            |> List.mapi (fun index ((from, first), (until, last)) ->
                let covering =
                    covered |> List.choose (fun (lower, upper, componentIndex) ->
                        if lower <= from && until <= upper then Some componentIndex else None)
                { Start = first; End = last; CoveringComponents = covering; StartsSegment = index = 0; BreakBefore = false })

    pieces, List.sortBy distance contacts

let private geographicLineFragments referenceSystem retainShared pieces =
    let finish current complete =
        match current with
        | [] -> complete
        | _ -> List.rev current :: complete

    let current, complete, _ =
        pieces
        |> List.fold (fun (current, complete, previous) piece ->
            let covering = piece.CoveringComponents
            if (not covering.IsEmpty) <> retainShared then [], finish current complete, []
            else
                let continues =
                    not retainShared
                    || List.exists (fun componentIndex -> List.contains componentIndex previous) covering
                    || (match current with
                        | _ :: previousVertex :: _
                            when piece.StartsSegment && List.min covering < List.max previous ->
                            // At a source turn, contacts on an earlier
                            // component can continue the current fragment.
                            not (geographicPointOnLineSegment referenceSystem piece.Start (previousVertex, piece.End))
                        | _ -> false)
                match current, continues && not piece.BreakBefore with
                | [], _ | _, false -> [ piece.End; piece.Start ], finish current complete, covering
                | _ :: rest, true ->
                    // Keep source vertices and cuts between components that
                    // meet only at a point. Drop other introduced vertices.
                    let vertices = if piece.StartsSegment then current else rest
                    piece.End :: vertices, complete, covering) ([], [], [])

    finish current complete |> List.rev

let private distinctComponents equal members =
    members
    |> List.fold (fun retained item ->
        if List.exists (equal item) retained then retained else item :: retained) []
    |> List.rev

let private distinctGeographicLinesBy coordinates referenceSystem lines =
    let meridianExtent = function
        | (latitude, longitude) :: rest when rest |> List.forall (fun (_, lon) -> lon = longitude) ->
            let lower, upper =
                rest |> List.fold (fun (lower, upper) (lat, _) -> min lower lat, max upper lat) (latitude, latitude)
            Some(longitude, mysqlRadians lower, mysqlRadians upper)
        | _ -> None

    let sameExtent first second =
        match first, second with
        | Some(lon, lower, upper), Some(otherLon, otherLower, otherUpper) when lon = otherLon ->
            // An azimuth comparison can mistake a very short meridional
            // fragment for the longer line sharing one of its endpoints.
            boostGeoEqual lower otherLower && boostGeoEqual upper otherUpper
        | _ -> true

    lines
    |> List.map (fun line ->
        let positions = coordinates line
        line, positions, meridianExtent positions)
    |> distinctComponents (fun (_, first, firstExtent) (_, second, secondExtent) ->
        first = second
        || first = List.rev second
        || (sameExtent firstExtent secondExtent
            && geographicLineCovers referenceSystem [ first ] [ second ]
            && geographicLineCovers referenceSystem [ second ] [ first ]))
    |> List.map (fun (line, _, _) -> line)

let private distinctGeographicLines referenceSystem lines = distinctGeographicLinesBy id referenceSystem lines

let private tryGeographicLineOverlay referenceSystem kind srid first second =
    let usableSegments line =
        line |> List.pairwise |> List.filter (fun (start, endpoint) -> start <> endpoint)

    let prepare lines =
        lines |> List.map (fun line -> line, usableSegments line)

    let firstParts, secondParts = prepare first, prepare second
    let indexedSegments parts =
        parts
        |> List.mapi (fun componentIndex (_, segments) -> List.map (fun segment -> componentIndex, segment) segments)
        |> List.concat

    let firstSegments, secondSegments = indexedSegments firstParts, indexedSegments secondParts
    if List.exists List.isEmpty first || List.exists List.isEmpty second
       || not (List.forall (snd >> supportedGeographicOverlaySegment) firstSegments
               && List.forall (snd >> supportedGeographicOverlaySegment) secondSegments) then None
    else
        let coversPoint parts point =
            parts |> List.exists (fun (line, segments) ->
                if List.isEmpty segments then geographicPointMembership [ List.head line ] point
                else geographicAlignedLinePosition referenceSystem point [ line ] <> GeographicPointPosition.Outside)

        let difference otherParts otherSegments (line, segments) =
            if List.isEmpty segments then
                if coversPoint otherParts (List.head line) then [] else [ line ]
            else
                segments
                |> List.collect (partitionGeographicLineSegment referenceSystem None otherSegments >> fst)
                |> geographicLineFragments referenceSystem false

        let lineResult lines =
            match distinctGeographicLines referenceSystem lines with
            | [] -> GEmpty
            | [ line ] -> GLineString line
            | lines -> GMultiLineString lines

        let subtractFirst () = firstParts |> List.collect (difference secondParts secondSegments)
        let subtractSecond () = secondParts |> List.collect (difference firstParts firstSegments)

        let hasInteriorOccurrence point segments =
            (segments |> List.pairwise |> List.exists (fun ((_, vertex), _) -> vertex = point))
            || (segments |> List.exists (fun ((start, endpoint) as segment) ->
                point <> start && point <> endpoint && geographicPointOnLineSegment referenceSystem point segment))

        match kind with
        | OverlayKind.Union ->
            // A repeated point absorbs a component whose traversal
            // visits that point in its interior.
            let repeatedPoints =
                firstParts |> List.choose (function line, [] when List.length line > 2 -> Some(List.head line) | _ -> None)
            let remaining =
                let fragments = subtractSecond ()
                if repeatedPoints.IsEmpty then fragments
                else
                    fragments |> List.filter (fun line ->
                        let segments = usableSegments line
                        repeatedPoints |> List.forall (fun point -> not (hasInteriorOccurrence point segments)))
            first @ remaining |> lineResult |> Some
        | OverlayKind.Difference -> subtractFirst () |> lineResult |> Some
        | OverlayKind.SymmetricDifference -> subtractFirst () @ subtractSecond () |> lineResult |> Some
        | OverlayKind.Intersection ->
            let otherPoints = secondParts |> List.choose (function line, [] -> Some line.Head | _ -> None)
            let intersectPart (line, segments) =
                match segments with
                | [] ->
                    let point = List.head line
                    [], (if coversPoint secondParts point then [ point ] else [])
                | _ when secondSegments.IsEmpty ->
                    [], List.filter (coversPoint [ line, segments ]) otherPoints
                | _ ->
                    let partitioned = segments |> List.map (partitionGeographicLineSegment referenceSystem (Some otherPoints) secondSegments)
                    let pieces = List.collect fst partitioned
                    let shared = geographicLineFragments referenceSystem true pieces
                    // A completely covered source cannot contribute an
                    // isolated crossing, even if the computed point drifts
                    // off the shared geodesic by a rounding error.
                    let contacts =
                        if pieces |> List.forall (fun piece -> not piece.CoveringComponents.IsEmpty) then []
                        else List.collect snd partitioned
                    shared, contacts

            let intersections = List.map intersectPart firstParts
            let shared = List.collect fst intersections
            let contacts =
                intersections
                |> List.collect snd
                |> List.filter (fun point -> geographicAlignedLinePosition referenceSystem point shared = GeographicPointPosition.Outside)
                |> geographicPointResult

            match contacts, lineResult shared with
            | GEmpty, result | result, GEmpty -> Some result
            | points, lines -> Some(GGeometryCollection [ { Srid = srid; Shape = points }; { Srid = srid; Shape = lines } ])

[<Struct>]
type private GeographicOverlayPoint =
    { Degrees: float * float
      Radians: float * float }

let private geographicOverlayPoint coordinates =
    { Degrees = coordinates; Radians = geographicPointRadians coordinates }

type private GeographicAreaLinePiece =
    { Start: GeographicOverlayPoint
      End: GeographicOverlayPoint
      Covered: bool
      StartsSegment: bool }

let private geographicOverlaySections segments =
    let direction ((firstLatitude, firstLongitude), (secondLatitude, secondLongitude)) =
        let longitudeDelta = longitudeDistanceRadians (mysqlRadians firstLongitude) (mysqlRadians secondLongitude)
        sign longitudeDelta, sign (secondLatitude - firstLatitude)

    // Boost splits a turn-search section at a direction change or after
    // eleven edges. Longitude follows the short arc at the antimeridian.
    let rec collect previous slots current sections = function
        | [] -> List.rev (List.rev current :: sections)
        | segment :: rest ->
            let next = direction segment
            if next = previous && slots > 0 then
                collect previous (slots - 1) (segment :: current) sections rest
            else
                collect next 10 [ segment ] (List.rev current :: sections) rest

    match segments with
    | [] -> []
    | first :: rest -> collect (direction first) 10 [ first ] [] rest

let private geographicPartitionThreshold = 16

let private visitGeographicSectionPairs visit first second =
    let bounds sections = sections |> List.map snd |> List.reduce mergeGeographicBounds
    let divide lower upper sections =
        let lowerHits, remaining = List.partition (snd >> geographicBoundsIntersect lower) sections
        let spanning, lowerOnly = List.partition (snd >> geographicBoundsIntersect upper) lowerHits
        lowerOnly, List.filter (snd >> geographicBoundsIntersect upper) remaining, spanning
    let visitPairs a b =
        for firstIndex, _ in a do
            for secondIndex, _ in b do
                visit firstIndex secondIndex
    let many sections = List.length sections >= geographicPartitionThreshold

    let rec descend depth byLongitude box a b =
        let lower, upper =
            if byLongitude then
                let middle = (box.West + box.East) / 2.0
                { box with East = middle }, { box with West = middle }
            else
                let middle = (box.South + box.North) / 2.0
                { box with North = middle }, { box with South = middle }
        let leftA, rightA, spanningA = divide lower upper a
        let leftB, rightB, spanningB = divide lower upper b
        let deeper box = descend (depth + 1) (not byLongitude) box
        let canDescend x y = depth < 100 && many x && many y

        // Within a partition, sections that straddle the midpoint are
        // visited before pairs confined to either half.
        if canDescend spanningA spanningB then deeper (bounds (spanningA @ spanningB)) spanningA spanningB
        else visitPairs spanningA spanningB

        if canDescend leftB rightB && many spanningA then
            let spanning = bounds spanningA
            deeper spanning spanningA leftB
            deeper spanning spanningA rightB
        else
            visitPairs spanningA leftB
            visitPairs spanningA rightB

        if canDescend leftA rightA && many spanningB then
            let spanning = bounds spanningB
            deeper spanning leftA spanningB
            deeper spanning rightA spanningB
        else
            visitPairs leftA spanningB
            visitPairs rightA spanningB

        if canDescend leftA leftB then deeper lower leftA leftB
        else visitPairs leftA leftB
        if canDescend rightA rightB then deeper upper rightA rightB
        else visitPairs rightA rightB

    descend 0 true (bounds (first @ second)) first second

let private geographicPartitionContacts referenceSystem lineSections boundarySections contacts =
    if List.length lineSections <= geographicPartitionThreshold
       || List.length boundarySections <= geographicPartitionThreshold
       || List.forall List.isEmpty contacts then
        contacts |> List.collect (List.collect snd)
    else
        let pairs =
            contacts
            |> List.mapi (fun line -> List.map (fun (boundary, points) -> struct (line, boundary), points))
            |> List.concat
        let remaining = Collections.Generic.Dictionary<struct (int * int), GeographicOverlayPoint list>()
        for key, points in pairs do remaining.Add(key, points)
        let ordered = ResizeArray()
        let visit first second =
            let key = struct (first, second)
            match remaining.TryGetValue key with
            | true, points ->
                ordered.AddRange points
                remaining.Remove key |> ignore
            | _ -> ()
        let flattening = referenceSystem.InverseFlattening |> Option.map (fun value -> 1.0 / value) |> Option.defaultValue 0.0
        let index sections = List.mapi (fun index section -> index, geographicSectionBounds flattening section) sections
        visitGeographicSectionPairs visit (index lineSections) (index boundarySections)
        // Keep any borderline contact the clipping pass found outside the section boxes.
        for struct (line, boundary), _ in pairs do visit line boundary
        List.ofSeq ordered

let private geographicRoundedOverlayContacts referenceSystem ((start, endpoint) as source) =
    let spheroid, flattening = geographicIntersectionSpheroid referenceSystem
    let distance = geographicInverseDistanceRadians false spheroid
    let azimuth first last = geographicSegmentAzimuthsRadians flattening first last |> fst
    let sourceStart, sourceEnd = geographicLatitudeOrderedSegment source
    let sourceBounds = lazy (geographicSectionBounds flattening [ source ])
    let coincides first second =
        if usesPinnedLinuxGeographicRounding then
            // The pinned Linux builds retain contacts when this form
            // rounds to unity at the inverse's zero-distance boundary.
            let latitude, longitude = first
            let otherLatitude, otherLongitude = second
            let struct (sine, cosine) = Math.SinCos latitude
            let struct (otherSine, otherCosine) = Math.SinCos otherLatitude
            Math.FusedMultiplyAdd(cosine * otherCosine, cos (otherLongitude - longitude), sine * otherSine) >= 1.0
        else boostGeoEqual (distance first second) 0.0
    let forward origin destination point =
        let delta = azimuth origin point - azimuth origin destination
        abs (normalizedLongitudeRadians delta) <= Math.PI / 2.0

    let boundaryVertex ((first, last) as boundary) =
        let edgeStart, edgeEnd = geographicLatitudeOrderedSegment boundary
        // The inverse can round to zero even when the turn search would
        // skip the arcs because their expanded bounds are disjoint.
        if not (boostGeoEqual (distance sourceStart edgeEnd) 0.0)
           || not (geographicBoundsIntersect sourceBounds.Value (geographicSectionBounds flattening [ boundary ])) then None
        else
            let edgeAzimuth = azimuth edgeStart edgeEnd
            let sourceSide point =
                if boostGeoEqual (distance edgeStart point) 0.0 then 0
                else geographicAzimuthSide (azimuth edgeStart point) edgeAzimuth

            // A source endpoint on the edge already owns the turn. A rounded
            // boundary vertex is a separate turn when the source straddles it.
            if sourceSide sourceStart * sourceSide sourceEnd >= 0 then None
            elif forward sourceStart sourceEnd edgeEnd then
                Some(if fst first > fst last then first else last)
            else None

    let sourceEndpoint boundary =
        let edgeStart, edgeEnd = geographicLatitudeOrderedSegment boundary
        if coincides edgeStart sourceEnd && not (coincides edgeStart sourceStart)
           && forward edgeStart edgeEnd sourceEnd then
            let sourceAzimuth = azimuth sourceStart sourceEnd
            let side point = geographicAzimuthSide (azimuth sourceStart point) sourceAzimuth
            if side edgeStart * side edgeEnd < 0 then Some(if fst start > fst endpoint then start else endpoint)
            else None
        else None

    boundaryVertex, sourceEndpoint

let private geographicAreaLinePieces referenceSystem includePoints polygons boundarySegments ((start, endpoint) as segment) =
    let areaPosition point =
        match geographicPointPolygonPosition referenceSystem point polygons with
        | GeographicPointPosition.Outside -> Some false
        | GeographicPointPosition.Interior -> Some true
        | _ -> None

    let covered point = areaPosition point |> Option.defaultValue true

    if start = endpoint then
        let point = geographicOverlayPoint start
        [ { Start = point; End = point; Covered = covered start; StartsSegment = true } ], []
    else
        let distance = geographicPointDistance referenceSystem start
        // MySQL retains the solver's longitude in area overlay results,
        // even when a cut just beyond the antimeridian uses an extra turn.
        let rejectsRoundedTurn = geographicTurnRejectsRoundedEndpoint (geographicTurnMeasurements referenceSystem) segment
        let crossing boundary =
            tryGeographicLineAreaCrossing referenceSystem segment boundary
            |> Option.filter (fun _ -> not (rejectsRoundedTurn boundary))
            |> Option.map (fun ((latitude, longitude) as radians) ->
                { Degrees = latitude / mysqlRadians 1.0, longitude / mysqlRadians 1.0
                  Radians = radians })
        let roundedVertex, roundedEndpoint = geographicRoundedOverlayContacts referenceSystem segment
        let side = geographicTurnSide referenceSystem
        let sourceStart, sourceEnd = geographicPointRadians start, geographicPointRadians endpoint

        let cuts, contacts, spans, turns, hasEndpointContact =
            boundarySegments
            |> List.fold (fun (cuts, contacts, spans, turns, hasEndpointContact) (section, ((a, b) as boundary)) ->
                let addContacts = function
                    | [] -> contacts
                    | points when includePoints -> (section, points) :: contacts
                    | _ -> contacts

                match geographicSharedSegmentEndpoints referenceSystem segment boundary with
                | [] ->
                    // The linear overlay traverses the polygon in the
                    // opposite direction to the point overlay. Equal-latitude
                    // edges can yield two distinct Sjöberg solutions.
                    let roundedCut = roundedVertex (b, a) |> Option.map geographicOverlayPoint
                    let cut = roundedCut |> Option.orElseWith (fun () -> crossing (b, a))
                    let point =
                        if not includePoints then []
                        else
                            roundedEndpoint boundary
                            |> Option.map geographicOverlayPoint
                            |> Option.orElseWith (fun () ->
                                if fst a <> fst b then cut
                                else
                                    roundedVertex boundary
                                    |> Option.map geographicOverlayPoint
                                    |> Option.orElseWith (fun () -> crossing boundary))
                            |> Option.toList
                    let turns =
                        match cut with
                        | None -> turns
                        | Some vertex ->
                            let first, last = geographicPointRadians b, geographicPointRadians a
                            let after =
                                if roundedCut.IsSome && fst start > fst endpoint then -(side first last sourceStart)
                                else side first last sourceEnd
                            match after with
                            | -1 -> Map.add vertex.Degrees true turns
                            | 1 -> Map.add vertex.Degrees false turns
                            | _ -> turns
                    Option.toList cut @ cuts, addContacts point, spans, turns, hasEndpointContact
                | [ coordinates ] ->
                    let point = geographicOverlayPoint coordinates
                    point :: cuts, addContacts [ point ], spans, turns, true
                | points ->
                    let positions = List.map distance points
                    let turnPoints =
                        if points = [ a; b ] && (points |> List.forall (fun point -> point <> start && point <> endpoint)) then
                            // The collinear turn belongs to the destination of
                            // the polygon edge. Its start belongs to the incoming edge.
                            [ b ]
                        else points
                    List.map geographicOverlayPoint points @ cuts,
                    addContacts (List.map geographicOverlayPoint turnPoints),
                    (List.min positions, List.max positions) :: spans, turns, true)
                ([], [], [], Map.empty, false)

        let turnCoverage first second =
            if hasEndpointContact then None
            // Without a boundary turn the starting position determines coverage.
            elif cuts.IsEmpty then areaPosition start |> Option.orElseWith (fun () -> areaPosition endpoint)
            else
                // A proper turn classifies the intervals beside it even when
                // the sampled midpoint rounds to the opposite side.
                match Map.tryFind first turns, Map.tryFind second turns with
                | Some after, Some next when after = next -> None
                | Some after, _ -> Some after
                | None, Some next -> Some(not next)
                | _ -> None

        let position point =
            // Even a valid interior turn can have a rounded inverse distance
            // at or outside the source endpoint's distance.
            if point = start then 0, 0.0
            elif point = endpoint then 2, 0.0
            else 1, distance point
        let cuts =
            geographicOverlayPoint start :: geographicOverlayPoint endpoint :: cuts
            |> distinctGeographicPointsBy (fun point -> point.Degrees)
            |> List.sortBy (fun point -> position point.Degrees)
        let pieces =
            cuts
            |> List.map (fun point -> distance point.Degrees, point)
            |> List.pairwise
            |> List.mapi (fun index ((lower, first), (upper, second)) ->
                let alongBoundary = spans |> List.exists (fun (from, until) -> from <= lower && upper <= until)
                let isCovered =
                    alongBoundary
                    || (turnCoverage first.Degrees second.Degrees
                        |> Option.defaultWith (fun () ->
                            covered (geographicPointAlong referenceSystem start endpoint ((lower + upper) / 2.0))))
                { Start = first; End = second; Covered = isCovered; StartsSegment = index = 0 })
        pieces, List.rev contacts

let private geographicAreaLineFragments retainCovered pieces =
    let finish current finished =
        if List.isEmpty current then finished else List.rev current :: finished

    let current, finished =
        pieces
        |> List.fold (fun (current, finished) piece ->
            if piece.Covered <> retainCovered then [], finish current finished
            else
                match current with
                | [] -> [ piece.End; piece.Start ], finished
                | _ :: rest ->
                    // Preserve source vertices. A cut with the same coverage
                    // on both sides does not introduce a new vertex.
                    piece.End :: (if piece.StartsSegment then current else rest), finished) ([], [])

    finish current finished |> List.rev

let private defaultGeographicFlattening = (6378137.0 - 6356752.3142451793) / 6378137.0

let private geographicSegmentCoversPoint azimuth
    (((latitude1, longitude1) as start), ((latitude2, longitude2) as endpoint))
    ((latitude, longitude) as query) =
    let length = longitudeDistanceRadians longitude1 longitude2
    let offset = longitudeDistanceRadians longitude1 longitude
    let sameStart = boostGeoEqual offset 0.0
    let sameEnd = boostGeoEqual (longitudeDistanceRadians longitude2 longitude) 0.0
    match sameStart, sameEnd with
    | true, true -> min latitude1 latitude2 <= latitude && latitude <= max latitude1 latitude2
    | true, false -> boostGeoEqual latitude latitude1
    | false, true -> boostGeoEqual latitude latitude2
    | false, false when offset * length > 0.0 && abs offset < abs length ->
        let delta = normalizedLongitudeRadians (azimuth start query - azimuth start endpoint)
        boostGeoEqual delta 0.0 || boostGeoEqual (abs delta) Math.PI
    | _ -> false

let private geographicOverlayLineCoverage lines =
    // MySQL subtracts the clipped linework using Boost's default spheroid.
    // Keep the solver's radians through this test to avoid rounding a turn twice.
    let segments = lines |> List.collect (List.map (fun point -> point.Radians) >> List.pairwise)
    let azimuth first second = platformAzimuths defaultGeographicFlattening first second |> fst
    fun point ->
        segments |> List.exists (fun segment -> geographicSegmentCoversPoint azimuth segment point.Radians)

let private geographicMbr referenceSystem shape =
    let half = Math.PI
    let pole = half / 2.0
    let flattening = (geographicEllipsoid referenceSystem).Flattening

    let pointBounds point =
        let latitude, longitude = geographicPointRadians point
        let longitude = if boostGeoEqual (abs latitude) pole then 0.0 else normalizedLongitudeRadians longitude
        { West = longitude; East = longitude; South = latitude; North = latitude }

    let normalizeBox box =
        if boostGeoEqual (box.East - box.West) (2.0 * half) then
            { box with West = -half; East = half }
        else
            let west = normalizeSpheroidalLongitude box.West
            let east = normalizeSpheroidalLongitude box.East
            { box with West = west; East = if east < west then east + 2.0 * half else east }

    let extendLineBox first second =
        // The new edge is already normalized. The sweep visits a meridian's
        // end after a wrapped interval's, and a new wrapped edge ends last
        // when the two intervals start at the same seam.
        let first = normalizeBox first
        let bothWrap = first.East > half && second.East > half
        let mergeEnd a b =
            if not (boostGeoEqual a b) then max a b
            elif bothWrap then a
            else b
        encloseGeographicBounds (>) mergeEnd second [ first ]

    let lineBounds points =
        match points with
        | [] -> None
        | [ point ] -> Some(pointBounds point)
        | _ ->
            points |> List.pairwise |> List.map (geographicEdgeBounds flattening)
            |> List.reduce extendLineBox |> Some

    let union largerGap = function
        | [] -> None
        | first :: rest as boxes ->
            let longitudes =
                boxes |> List.filter (fun box ->
                    not (boostGeoEqual box.South pole || boostGeoEqual box.North (-pole)))
            let west, east =
                match longitudes with
                | [] -> 0.0, 0.0
                | box :: remaining ->
                    let bounds = encloseGeographicBounds largerGap max box remaining
                    bounds.West, bounds.East
            let south, north = rest |> List.fold (fun (south, north) box -> min south box.South, max north box.North) (first.South, first.North)
            Some { West = west; East = east; South = south; North = north }

    let polygonBounds rings =
        match rings with
        | ring :: _ when not (List.isEmpty ring) ->
            lineBounds ring |> Option.map (fun bounds ->
                if bounds.East - bounds.West < 2.0 * half then bounds
                else
                    // A full-longitude exterior can also enclose a pole.
                    let exterior = geographicExteriorRing referenceSystem ring
                    let sweep =
                        exterior |> List.pairwise
                        |> List.sumBy (fun ((_, first), (_, second)) -> longitudeDistance first second)
                    if sweep > 180.0 then { bounds with North = pole }
                    elif sweep < -180.0 then { bounds with South = -pole }
                    else bounds)
        | _ -> rings |> List.choose lineBounds |> union (>)

    let rec envelope = function
        | GEmpty -> None
        | GPoint(latitude, longitude) -> Some(pointBounds (latitude, longitude))
        | GMultiPoint points ->
            let largerGap first second = first > second && not (boostGeoEqual first second)
            points |> List.map pointBounds |> union largerGap
        | GLineString points -> lineBounds points
        | GMultiLineString lines -> lines |> List.choose lineBounds |> union (>)
        | GPolygon rings -> polygonBounds rings
        | GMultiPolygon polygons -> polygons |> List.choose polygonBounds |> union (>)
        | GGeometryCollection members -> members |> List.choose (fun geometry -> envelope geometry.Shape) |> union (>)

    envelope shape

let internal mbrBoundsEqual first second =
    boostGeoEqual first.MinX second.MinX && boostGeoEqual first.MaxX second.MaxX
    && boostGeoEqual first.MinY second.MinY && boostGeoEqual first.MaxY second.MaxY

let private geographicBoundsAsMbr box =
    { MinX = box.West; MaxX = box.East; MinY = box.South; MaxY = box.North }

let internal geographicMbrBounds referenceSystem geometry =
    geographicMbr referenceSystem geometry.Shape
    |> Option.map geographicBoundsAsMbr

let internal geographicMbrIsNonEquatorialParallel bounds =
    bounds.MinY = bounds.MaxY && bounds.MinY <> 0.0 && bounds.MinX <> bounds.MaxX

let internal geographicMbrBoxesIntersect first second =
    let geographic box =
        { West = box.MinX; East = box.MaxX; South = box.MinY; North = box.MaxY }
    geographicBoundsIntersect (geographic first) (geographic second)

let private geographicLongitudeCovers outer inner =
    let period = 2.0 * Math.PI
    let outerWidth = outer.East - outer.West
    let innerWidth = inner.East - inner.West
    (outer.West <= inner.West && inner.East <= outer.East)
    || outerWidth >= period
    || (innerWidth <= outerWidth
        && outer.West + geographicBoundsLongitudeOffset outer.West inner.West + innerWidth <= outer.East)

let private geographicBoundsCovers outer inner =
    outer.South <= inner.South && inner.North <= outer.North && geographicLongitudeCovers outer inner

let private geographicBoundsContains outer inner =
    let period = 2.0 * Math.PI
    let longitudeWidth box = box.East - box.West
    let longitudeOffset = geographicBoundsLongitudeOffset outer.West

    let point box = box.South, box.West
    let farCorner box = box.North, box.East
    let longitudeInside isInside longitude =
        longitudeWidth outer >= period
        || isInside outer.West longitude outer.East
        || isInside outer.West (outer.West + longitudeOffset longitude) outer.East
    let within lower value upper = lower < value && value < upper
    let covered lower value upper = lower <= value && value <= upper
    let inBox isInside (latitude, longitude) =
        isInside outer.South latitude outer.North && longitudeInside isInside longitude
    let isPoint box = point box = farCorner box
    let isLine box = (box.West = box.East) <> (box.South = box.North)
    let azimuth first second = geographicSegmentAzimuthsRadians defaultGeographicFlattening first second |> fst
    let onOuterLine = geographicSegmentCoversPoint azimuth (point outer, farCorner outer)

    if mbrBoundsEqual (geographicBoundsAsMbr outer) (geographicBoundsAsMbr inner) then true
    elif isPoint outer then false
    elif isLine outer then
        if isPoint inner then
            let latitude, longitude = point inner
            let isEndpoint (endpointLatitude, endpointLongitude) =
                boostGeoEqual latitude endpointLatitude
                && boostGeoEqual longitude (normalizedLongitudeRadians endpointLongitude)
            not (isEndpoint (point outer) || isEndpoint (farCorner outer)) && onOuterLine (latitude, longitude)
        else isLine inner && onOuterLine (point inner) && onOuterLine (farCorner inner)
    elif isPoint inner then inBox within (point inner)
    elif isLine inner then
        // A line along the edge has no point in the box's interior.
        let alongEdge =
            (inner.West = inner.East && (inner.West = outer.West || inner.West = outer.East))
            || (inner.South = inner.North && (inner.South = outer.South || inner.South = outer.North))
        not alongEdge && inBox covered (point inner) && inBox covered (farCorner inner)
    else geographicBoundsCovers outer inner

[<RequireQualifiedAccess>]
type internal MbrRelation =
    | Contains
    | Within
    | Covers
    | CoveredBy
    | Intersects
    | Disjoint
    | Equals
    | Overlaps
    | Touches

let private planarMbrContains outer inner =
    let contains minimum maximum innerMinimum innerMaximum =
        if minimum = maximum then
            innerMinimum = innerMaximum && minimum = innerMinimum
        elif innerMinimum = innerMaximum then
            minimum < innerMinimum && innerMinimum < maximum
        else
            minimum <= innerMinimum && innerMaximum <= maximum

    mbrBoundsEqual outer inner
    || (contains outer.MinX outer.MaxX inner.MinX inner.MaxX
        && contains outer.MinY outer.MaxY inner.MinY inner.MaxY)

let private planarMbrCovers outer inner =
    outer.MinX <= inner.MinX && inner.MaxX <= outer.MaxX
    && outer.MinY <= inner.MinY && inner.MaxY <= outer.MaxY

let internal planarMbrIntersects first second =
    first.MinX <= second.MaxX && second.MinX <= first.MaxX
    && first.MinY <= second.MaxY && second.MinY <= first.MaxY

let private mbrIsPoint box = box.MinX = box.MaxX && box.MinY = box.MaxY
let private mbrIsLine box = (box.MinX = box.MaxX) <> (box.MinY = box.MaxY)

let private planarLineMbrInteriorsMeet first second =
    let interiorsMeet low high otherLow otherHigh =
        (low = high && otherLow = otherHigh && low = otherLow)
        || (low < otherHigh && otherLow < high)
    interiorsMeet first.MinX first.MaxX second.MinX second.MaxX
    && interiorsMeet first.MinY first.MaxY second.MinY second.MaxY

let private mbrOverlaps lineOverlaps first second =
    if first = second || mbrIsPoint first || mbrIsPoint second then false
    elif mbrIsLine first && mbrIsLine second then lineOverlaps first second
    else
        first.MinX < second.MaxX && second.MinX < first.MaxX
        && first.MinY < second.MaxY && second.MinY < first.MaxY
        && not (planarMbrCovers first second || planarMbrCovers second first)

let private mbrTouches lineTouches first second =
    let atEndpoint point line =
        (point.MinX = line.MinX && point.MinY = line.MinY)
        || (point.MinX = line.MaxX && point.MinY = line.MaxY)

    if mbrIsPoint first && mbrIsPoint second then false
    elif mbrIsPoint first && mbrIsLine second then atEndpoint first second
    elif mbrIsLine first && mbrIsPoint second then atEndpoint second first
    elif mbrIsLine first && mbrIsLine second then lineTouches first second
    else
        planarMbrIntersects first second
        && (first.MaxX = second.MinX || second.MaxX = first.MinX
            || first.MaxY = second.MinY || second.MaxY = first.MinY)

let private planarMbrRelation relation first second =
    match relation with
    | MbrRelation.Contains -> planarMbrContains first second
    | MbrRelation.Within -> planarMbrContains second first
    | MbrRelation.Covers -> planarMbrCovers first second
    | MbrRelation.CoveredBy -> planarMbrCovers second first
    | MbrRelation.Intersects -> planarMbrIntersects first second
    | MbrRelation.Disjoint -> not (planarMbrIntersects first second)
    | MbrRelation.Equals -> mbrBoundsEqual first second
    | MbrRelation.Overlaps ->
        mbrOverlaps (fun a b -> planarLineMbrInteriorsMeet a b && not (planarMbrCovers a b || planarMbrCovers b a)) first second
    | MbrRelation.Touches ->
        mbrTouches (fun a b -> planarMbrIntersects a b && not (planarLineMbrInteriorsMeet a b)) first second

let private defaultMbrSpheroid = SpatialReferenceSystems.tryFind 4326 |> Option.get

let private geographicMbrRelation referenceSystem relation first second =
    let lineTopology referenceSystem a b =
        let line box =
            [ [ box.MinY / geographicRadiansPerDegree, box.MinX / geographicRadiansPerDegree
                box.MaxY / geographicRadiansPerDegree, box.MaxX / geographicRadiansPerDegree ] ]
        geographicLineLineTopology referenceSystem (line a) (line b)

    match relation with
    | MbrRelation.Contains -> geographicBoundsContains first second
    | MbrRelation.Within -> geographicBoundsContains second first
    | MbrRelation.Covers -> geographicBoundsCovers first second
    | MbrRelation.CoveredBy -> geographicBoundsCovers second first
    | MbrRelation.Intersects -> geographicBoundsIntersect first second
    | MbrRelation.Disjoint -> not (geographicBoundsIntersect first second)
    | MbrRelation.Equals -> mbrBoundsEqual (geographicBoundsAsMbr first) (geographicBoundsAsMbr second)
    // MySQL's box overlap and touch strategies compare the stored intervals,
    // while their line special cases compare actual geodesic segments.
    | MbrRelation.Overlaps ->
        let overlaps a b =
            let topology = lineTopology defaultMbrSpheroid a b
            topology.Overlaps || topology.Crosses
        mbrOverlaps overlaps (geographicBoundsAsMbr first) (geographicBoundsAsMbr second)
    | MbrRelation.Touches ->
        mbrTouches (fun a b -> (lineTopology referenceSystem a b).Touches) (geographicBoundsAsMbr first) (geographicBoundsAsMbr second)

let internal relateMbr referenceSystem relation first second =
    let compare envelope predicate =
        match envelope first, envelope second with
        | Some a, Some b -> Some(predicate relation a b)
        | None, None when relation = MbrRelation.Equals -> Some true
        | _ when relation = MbrRelation.Equals -> Some false
        | _ -> None

    if referenceSystem.SemiMajorAxis.IsSome then
        compare (fun geometry -> geographicMbr referenceSystem geometry.Shape) (geographicMbrRelation referenceSystem)
    else
        compare geometryBounds planarMbrRelation

let private tryGeographicLineAreaOverlay referenceSystem kind srid lines polygons area =
    let sources = List.map List.pairwise lines
    let polygons = List.map (orientGeographicPolygonRings referenceSystem) polygons
    let rings = polygons |> List.collect id |> List.map List.pairwise
    let boundary = List.concat rings
    let nondegenerate = List.filter (fun (first, second) -> first <> second)
    if List.exists List.isEmpty sources
       || not (List.forall supportedGeographicOverlaySegment (nondegenerate (List.concat sources))
               && List.forall supportedGeographicOverlaySegment (nondegenerate boundary)) then None
    else
        let compose = function
            | [] -> GEmpty
            | [ shape ] -> shape
            | shapes -> GGeometryCollection(shapes |> List.map (fun shape -> { Srid = srid; Shape = shape }))

        let includePoints = kind = OverlayKind.Intersection
        let boundarySections = if includePoints then List.collect geographicOverlaySections rings else [ boundary ]
        let boundary =
            boundarySections
            |> List.mapi (fun section edges -> nondegenerate edges |> List.map (fun edge -> section, edge))
            |> List.concat
        let partitionSegment = geographicAreaLinePieces referenceSystem includePoints polygons boundary
        let sourceSections =
            sources |> List.map (fun segments -> if includePoints then geographicOverlaySections segments else [ segments ])
        let partitionLine sections =
            let partitioned = sections |> List.map (List.map partitionSegment)
            let pieces = partitioned |> List.collect (List.collect fst)
            let contacts =
                // Within each line section, Boost visits polygon sections
                // before advancing to the next pair of sections.
                partitioned |> List.map (fun section ->
                    section
                    |> List.collect snd
                    |> List.groupBy fst
                    |> List.sortBy fst
                    |> List.map (fun (boundary, groups) -> boundary, List.collect snd groups))
            pieces, contacts

        let partitioned = sourceSections |> List.map partitionLine
        let lineCoordinates = List.map (fun point -> point.Degrees)
        let fragments retainCovered =
            partitioned
            |> List.collect (fst >> geographicAreaLineFragments retainCovered)
            |> distinctGeographicLinesBy lineCoordinates referenceSystem

        match kind with
        | OverlayKind.Intersection ->
            let inside = fragments true
            let covered = geographicOverlayLineCoverage inside
            let points =
                partitioned
                |> List.collect snd
                |> geographicPartitionContacts referenceSystem (List.concat sourceSections) boundarySections
                |> distinctGeographicPointsBy (fun point -> point.Degrees)
                |> List.choose (fun point ->
                    if covered point then None
                    else Some(GPoint point.Degrees))
            Some(compose (List.map (lineCoordinates >> GLineString) inside @ points))
        | OverlayKind.Difference ->
            match List.map lineCoordinates (fragments false) with
            | [] -> Some GEmpty
            | [ line ] -> Some(GLineString line)
            | lines -> Some(GMultiLineString lines)
        | OverlayKind.Union | OverlayKind.SymmetricDifference ->
            let oriented =
                match area with
                | GPolygon _ -> GPolygon(List.head polygons)
                | _ -> GMultiPolygon polygons |> narrowGeographicOverlayShape
            match fragments false with
            | [] -> Some oriented
            | outside ->
                let areas =
                    match kind, oriented with
                    | OverlayKind.Union, GMultiPolygon polygons -> List.map GPolygon polygons
                    | _ -> [ oriented ]
                Some(compose (areas @ List.map (lineCoordinates >> GLineString) outside))

let private geographicLineworkCoversPoint referenceSystem lines point =
    geographicAlignedLinePosition referenceSystem point lines <> GeographicPointPosition.Outside

let private geographicAreaCoversPoint referenceSystem polygons point =
    geographicPointPolygonPosition referenceSystem point polygons <> GeographicPointPosition.Outside

type private GeographicPolygonEdge =
    { Polygon: int
      Ring: int
      EdgeIndex: int
      Segment: (float * float) * (float * float)
      Bounds: GeographicBounds
      Cuts: ResizeArray<float * float> }

type private GeographicPolygonFragment =
    { Polygon: int
      Ring: int
      EdgeIndex: int
      Edge: (float * float) * (float * float)
      Segment: (float * float) * (float * float)
      StartsEdge: bool }

let private undirectedGeographicSegment (start, endpoint) =
    min start endpoint, max start endpoint

let private splitGeographicPolygonEdges referenceSystem flattening rounding kind clockwise includePointTurn polygons =
    let pointTurns = ResizeArray()
    let roundedContacts = ResizeArray()
    let edges =
        polygons
        |> List.mapi (fun polygon rings -> List.map (fun ring -> polygon, ring) rings)
        |> List.concat
        |> List.mapi (fun ring (polygon, vertices) ->
            vertices |> List.pairwise |> List.indexed |> List.choose (fun (edgeIndex, (start, endpoint)) ->
                if start = endpoint then None
                else
                    let segment = start, endpoint
                    Some { Polygon = polygon
                           Ring = ring
                           EdgeIndex = edgeIndex
                           Segment = segment
                           Bounds = geographicSectionBounds flattening [ segment ]
                           Cuts = ResizeArray() }))
        |> List.concat
        |> List.toArray

    let roundedEndpointPairs (a, b) (c, d) =
        let withRadians point = point, geographicPointRadians point
        let secondEndpoints = [ withRadians c; withRadians d ]
        [ for first, firstRadians in [ withRadians a; withRadians b ] do
              for second, secondRadians in secondEndpoints do
                  if equalGeographicCoordinates firstRadians secondRadians then
                      yield first, second ]

    for index in 0 .. edges.Length - 1 do
        let first = edges.[index]
        for other in index + 1 .. edges.Length - 1 do
            let second = edges.[other]
            if first.Polygon <> second.Polygon && geographicBoundsIntersect first.Bounds second.Bounds then
                let cuts =
                    match geographicSharedSegmentEndpoints referenceSystem first.Segment second.Segment with
                    | [] ->
                        let alreadyMeet =
                            if kind = OverlayKind.Union then roundedEndpointPairs first.Segment second.Segment else []
                        if not alreadyMeet.IsEmpty then
                            // An endpoint contact can yield a false interior
                            // crossing if it is passed to the geodesic solver.
                            roundedContacts.AddRange alreadyMeet
                            []
                        else
                            // The point result visits the original ring direction
                            // independently of the areal traversal.
                            includePointTurn |> Option.iter (fun accept ->
                                if accept first.Polygon second.Polygon then
                                    tryGeographicCrossingPoint normalizedLongitudeRadians referenceSystem first.Segment second.Segment
                                    |> Option.iter pointTurns.Add)
                            let directed (edge: GeographicPolygonEdge) =
                                let start, endpoint = edge.Segment
                                if clockwise edge.Polygon then endpoint, start else start, endpoint
                            tryGeographicCrossingPointWith rounding normalizedLongitudeRadians referenceSystem (directed first) (directed second)
                            |> Option.toList
                    | shared -> shared
                first.Cuts.AddRange cuts
                second.Cuts.AddRange cuts

    let fragments =
        edges
        |> Array.toList
        |> List.collect (fun edge ->
            let start, endpoint = edge.Segment
            let distance = geographicVertexDistance referenceSystem start
            let cuts =
                edge.Cuts
                |> Seq.filter (fun point -> point <> start && point <> endpoint)
                |> Seq.distinct
                |> Seq.sortBy distance
                |> Seq.toList
            start :: (cuts @ [ endpoint ])
            |> List.pairwise
            |> List.mapi (fun index segment ->
                { Polygon = edge.Polygon
                  Ring = edge.Ring
                  EdgeIndex = edge.EdgeIndex
                  Edge = edge.Segment
                  Segment = segment
                  StartsEdge = index = 0 }))
    fragments, List.ofSeq pointTurns, List.ofSeq roundedContacts

let private geographicBoundaryRings flattening fragments =
    let edges = List.toArray fragments
    let outgoing =
        edges
        |> Array.mapi (fun index (start, _) -> start, index)
        |> Array.groupBy fst
        |> Array.map (fun (start, entries) -> start, Array.map snd entries)
        |> Map.ofArray
    let follows (start, endpoint) index =
        let _, next = edges.[index]
        let reverse = geographicSegmentAzimuths flattening endpoint start |> fst
        let forward = geographicSegmentAzimuths flattening endpoint next |> fst
        geographicBoundsLongitudeOffset reverse forward
    let successors =
        edges
        |> Array.map (fun ((_, endpoint) as edge) ->
            Map.tryFind endpoint outgoing |> Option.map (Array.minBy (follows edge)))

    // A valid boundary is a set of cycles. Pair turns before walking so
    // rings that meet at a vertex cannot claim each other's outgoing edge.
    let targets = successors |> Array.choose id
    if targets.Length <> edges.Length || (Array.distinct targets).Length <> edges.Length then None
    else
        let visited = Array.create edges.Length false
        [ for start in 0 .. edges.Length - 1 do
              if not visited.[start] then
                  let mutable index = start
                  let mutable vertices = []
                  while not visited.[index] do
                      visited.[index] <- true
                      vertices <- fst edges.[index] :: vertices
                      index <- targets.[index]
                  yield List.rev (fst edges.[start] :: vertices) ]
        |> Some

let private assembleGeographicPolygons referenceSystem rings =
    let exteriors, holes =
        rings
        |> List.map (fun ring -> ring, geographicRingAreaSign referenceSystem ring)
        |> List.partition (fun (_, area) -> area > 0.0)
    let rankedExteriors = exteriors |> List.indexed |> List.sortBy (snd >> snd)
    let parentOf (hole, area) =
        if area = 0.0 then None
        else
            rankedExteriors
            |> List.tryFind (fun (_, (ring, _)) ->
                hole |> List.exists (fun point ->
                    geographicRingPosition referenceSystem GeographicRingRole.Shell point ring = GeographicPointPosition.Interior))
            |> Option.map (fun (index, _) -> index, hole)

    holes
    |> List.map parentOf
    |> tryAllSome
    |> Option.map (fun indexedHoles ->
        let byExterior = indexedHoles |> List.groupBy fst |> Map.ofList
        exteriors |> List.mapi (fun index (ring, _) ->
            ring :: (Map.tryFind index byExterior |> Option.defaultValue [] |> List.map snd)))

let private geographicPolygonInterior referenceSystem point polygon =
    geographicPolygonPosition referenceSystem point polygon = GeographicPointPosition.Interior

let private prepareGeographicOverlayPolygons referenceSystem =
    List.map (List.map geographicRingWithoutRepeatedNeighbors >> orientGeographicPolygonRings referenceSystem)

let private supportsGeographicPolygonOverlay polygons =
    polygons |> List.forall (List.forall (List.pairwise >> List.forall supportedGeographicOverlaySegment))

let private useSharedGeographicEndpoints contacts rings =
    if List.isEmpty contacts then rings
    else
        // Traverse contacts in coordinate order so the representative is stable
        // across operand order. Compare with it directly to avoid chained rounding.
        let _, aliases =
            contacts
            |> List.collect (fun (first, second) -> [ first; second ])
            |> Set.ofList
            |> Seq.fold (fun (representatives, aliases) point ->
                let radians = geographicPointRadians point
                match representatives |> List.tryFind (snd >> equalGeographicCoordinates radians) with
                | Some(representative, _) -> representatives, Map.add point representative aliases
                | None -> (point, radians) :: representatives, aliases)
                ([], Map.empty)
        let sharedEndpoint point = Map.tryFind point aliases |> Option.defaultValue point
        rings |> List.map (List.map sharedEndpoint >> geographicRingWithoutRepeatedNeighbors)

let private tryGeographicPolygonUnion referenceSystem polygons =
    let orient = orientGeographicPolygonRings referenceSystem
    match polygons with
    | [] -> Some []
    | [ ringSet ] -> Some [ orient ringSet ]
    | _ ->
        let flattening = 1.0 / referenceSystem.InverseFlattening.Value
        let polygons = prepareGeographicOverlayPolygons referenceSystem polygons
        let indexedPolygons = List.indexed polygons
        if not (supportsGeographicPolygonOverlay polygons) then None
        else
            let fragments, _, contacts =
                splitGeographicPolygonEdges referenceSystem flattening ContractedCrossing OverlayKind.Union (fun _ -> true) None polygons
            fragments
            |> List.groupBy (_.Segment >> undirectedGeographicSegment)
            |> List.choose (fun (_, coincident) ->
                let ((start, endpoint) as segment) = (List.head coincident).Segment
                // Opposite coincident edges have fill on both sides.
                if coincident |> List.exists (fun other -> segment <> other.Segment) then None
                else
                    let owners = coincident |> List.map _.Polygon |> Set.ofList
                    let length = geographicVertexDistance referenceSystem start endpoint
                    let midpoint = geographicPointAlong referenceSystem start endpoint (length / 2.0)
                    if indexedPolygons |> List.exists (fun (index, polygon) ->
                        not (owners.Contains index) && geographicPolygonInterior referenceSystem midpoint polygon)
                    then None
                    else Some segment)
            |> geographicBoundaryRings flattening
            |> Option.map (useSharedGeographicEndpoints contacts)
            |> Option.bind (assembleGeographicPolygons referenceSystem)

let private geographicAreaShape = function
    | [] -> GEmpty
    | [ polygon ] -> GPolygon polygon
    | polygons -> GMultiPolygon polygons

let private geographicCollinearTurnFraction referenceSystem source clip vertex =
    let spheroid, flattening = geographicIntersectionSpheroid referenceSystem
    let distance = geographicInverseDistanceRadians false spheroid
    let azimuth first last = geographicSegmentAzimuthsRadians flattening first last |> fst
    let a, b = geographicLatitudeOrderedSegment source
    let c, d = geographicLatitudeOrderedSegment clip
    let point = geographicPointRadians vertex
    let sourceLength = distance a b
    let clipLength = distance c d

    // Each pair measures its fractions from the shorter segment's origin.
    // Two clip edges sharing a vertex can therefore give different fractions.
    let project start endpoint length value =
        if equalGeographicCoordinates value start then 0.0
        elif equalGeographicCoordinates value endpoint then length
        else
            let magnitude = distance start value
            let turn = azimuth start value - azimuth start endpoint
            if abs (normalizedLongitudeRadians turn) <= Math.PI / 2.0 then magnitude else -magnitude

    let offset, length =
        if sourceLength <= clipLength then project a b sourceLength point, sourceLength
        else
            let sourceStart = project c d clipLength a
            let sourceEnd = project c d clipLength b
            let offset = if point = c then -sourceStart else clipLength - sourceStart
            offset, sourceEnd - sourceStart
    if length = 0.0 then None
    elif fst (fst source) > fst (snd source) then Some((length - offset) / length)
    else Some(offset / length)

let private geographicClipRingBreak referenceSystem (before: GeographicPolygonFragment) (after: GeographicPolygonFragment) leaving entering =
    let vertex = fst after.Segment
    if snd before.Segment <> vertex then false
    else
        leaving |> List.exists (fun (lastClip: GeographicPolygonFragment) ->
            entering |> List.exists (fun (nextClip: GeographicPolygonFragment) ->
                let earlierLeaves = lastClip.EdgeIndex = 0 && fst lastClip.Edge = vertex && snd nextClip.Edge = vertex
                let earlierEnters = nextClip.EdgeIndex = 0 && fst nextClip.Edge = vertex && snd lastClip.Edge = vertex
                if lastClip.Ring <> nextClip.Ring || not (earlierLeaves || earlierEnters) then false
                elif after.StartsEdge then
                    // Along a straight source boundary, both turns belong to
                    // the end of the preceding edge and have fraction one.
                    earlierLeaves && geographicPointOnLineSegment referenceSystem vertex (fst before.Edge, snd after.Edge)
                else
                    match geographicCollinearTurnFraction referenceSystem after.Edge lastClip.Edge vertex,
                          geographicCollinearTurnFraction referenceSystem after.Edge nextClip.Edge vertex with
                    | Some leaveAt, Some enterAt ->
                        // Tied fractions use the clip's edge order. A leave
                        // followed by an enter starts a new output line.
                        if boostGeoEqual leaveAt enterAt then earlierLeaves
                        else leaveAt < enterAt
                    | _ -> false))

let private geographicSharedPolygonLines referenceSystem belongsToLeft shared fragments =
    if Map.isEmpty shared then []
    else
        // Follow each first-operand ring from its source start. Consecutive
        // cuts on the same edge can omit vertices introduced by the clip.
        fragments
        |> List.filter (_.Polygon >> belongsToLeft)
        |> List.groupBy _.Ring
        |> List.collect (fun (_, ring) ->
            ring
            |> List.mapFold (fun previous fragment ->
                let start, endpoint = fragment.Segment
                let key = undirectedGeographicSegment fragment.Segment
                let covering = Map.tryFind key shared |> Option.defaultValue []
                let breaks = previous |> Option.exists (fun (before, leaving) ->
                    geographicClipRingBreak referenceSystem before fragment leaving covering)
                { Start = start
                  End = endpoint
                  CoveringComponents = List.map _.Ring covering
                  StartsSegment = fragment.StartsEdge
                  BreakBefore = breaks }, Some(fragment, covering)) None
            |> fst
            |> geographicLineFragments referenceSystem true)
        |> distinctGeographicLines referenceSystem

let private rankGeographicDifferenceTurns flattening belongsToSource indexedPolygons turns =
    let sections = ResizeArray()
    let ringSections =
        [ for polygon, rings in indexedPolygons do
              let clockwise = belongsToSource polygon
              for ring in rings do
                  let traversal = if clockwise then List.rev ring else ring
                  let indexes =
                      traversal
                      |> List.pairwise
                      |> geographicOverlaySections
                      |> List.collect (fun edges ->
                          let section = sections.Count
                          sections.Add(clockwise, edges)
                          List.replicate edges.Length section)
                  yield (if clockwise then List.rev indexes else indexes) |> List.toArray ]
        |> List.toArray
    let sectionOf (edge: GeographicPolygonFragment) = ringSections.[edge.Ring].[edge.EdgeIndex]

    let sectionPair source clip = struct (sectionOf source, sectionOf clip)
    let first, second = sections |> Seq.indexed |> Seq.toList |> List.partition (snd >> fst)
    let rankOfPair =
        if List.isEmpty turns || first.Length <= geographicPartitionThreshold
           || second.Length <= geographicPartitionThreshold then fun _ -> 0L
        else
            let pairs = turns |> List.map (fun (_, source, clip) -> sectionPair source clip) |> Set.ofList
            let ranks = Collections.Generic.Dictionary<struct (int * int), int64>()
            let mutable position = 0L
            let visit firstSection secondSection =
                let pair = struct (firstSection, secondSection)
                if pairs.Contains pair then ranks.TryAdd(pair, position) |> ignore
                position <- position + 1L
            let bounds =
                List.map (fun (index, (_, edges)) -> index, geographicSectionBounds flattening edges)
            visitGeographicSectionPairs visit (bounds first) (bounds second)
            // Positions must stay comparable when separate rings request different pairs.
            // Use the natural pair order for contacts outside the visited boxes.
            fun pair ->
                match ranks.TryGetValue pair with
                | true, position -> position
                | _ -> position

    // Boost visits each pair of sections before the edges within it,
    // with the source clockwise and the clipping ring reversed.
    turns
    |> List.map (fun (point, source, clip) ->
        let pair = sectionPair source clip
        point, (rankOfPair pair, pair, -source.EdgeIndex, clip.EdgeIndex))
    |> Map.ofList

let private geographicDifferenceCrossingRanks flattening belongsToSource indexedPolygons fragments =
    let crossings =
        fragments
        |> List.filter (fun fragment -> not fragment.StartsEdge)
        |> List.groupBy (_.Segment >> fst)
        |> List.choose (fun (point, cuts) ->
            let source, clip = List.partition (_.Polygon >> belongsToSource) cuts
            match source, clip with
            // A proper crossing splits both edges.
            | [ sourceEdge ], [ clipEdge ] -> Some(point, sourceEdge, clipEdge)
            | _ -> None)

    rankGeographicDifferenceTurns flattening belongsToSource indexedPolygons crossings

let private geographicDifferenceRingContacts referenceSystem source clip =
    // The source walks clockwise and the clip counterclockwise. Offer the
    // incoming edge on each side of the contact.
    let clipAtVertex = clip |> List.groupBy (_.Segment >> snd) |> Map.ofList
    let clipSegments = clip |> List.map _.Segment |> Set.ofList
    source
    |> List.groupBy _.Ring
    |> List.choose (fun (_, parts) ->
        let rank (edge: GeographicPolygonFragment) point opposite =
            -edge.EdgeIndex, opposite.Ring, opposite.EdgeIndex, geographicVertexDistance referenceSystem (snd edge.Edge) point
        let shared = parts |> List.filter (fun part -> Set.contains (snd part.Segment, fst part.Segment) clipSegments)
        // Vertices inside a shared run are copied, with no turn at the vertex.
        let sharedInterior =
            Set.intersect (shared |> List.map (_.Segment >> fst) |> Set.ofList)
                          (shared |> List.map (_.Segment >> snd) |> Set.ofList)
        let contact =
            parts
            |> List.collect (fun edge ->
                let point = fst edge.Segment
                if Set.contains point sharedInterior then []
                else
                    Map.tryFind point clipAtVertex
                    |> Option.defaultValue []
                    |> List.map (fun other -> rank edge point other, point))
            |> List.sortBy fst
        contact
        |> List.tryHead
        |> Option.map (fun (_, start) ->
            let segments = parts |> List.map _.Segment |> Set.ofList
            let turns = contact |> List.map snd |> Set.ofList
            segments, (start, turns)))
    |> Map.ofList

let private differenceContactSides source clip =
    let sourceFragments = source |> List.map (fun part -> part.Segment, part) |> Map.ofList
    let reversedClip = clip |> List.map (fun part -> (snd part.Segment, fst part.Segment), part) |> Map.ofList
    sourceFragments, reversedClip

let private differenceTouchingHoles (sourceFragments: Map<_,_>) (clipFragments: Map<_,GeographicPolygonFragment>) =
    let sourceVertices = sourceFragments |> Map.keys |> Seq.map fst |> Set.ofSeq
    clipFragments
    |> Map.toList
    |> List.groupBy (snd >> _.Ring)
    |> List.choose (fun (ring, fragments) ->
        let segments = fragments |> List.map fst |> Set.ofList
        match segments |> Set.map fst |> Set.intersect sourceVertices |> Set.toList with
        | [ point ] -> Some(segments, (ring, point))
        | _ -> None)
    |> Map.ofList

let private splitDifferenceTouchingHoles (touchingHoles: Map<_,_>) ring =
    let identify points = Map.tryFind (points |> List.pairwise |> Set.ofList) touchingHoles
    // Peel off only complete reversed clipping rings. The remainder can still
    // include a notch or another attached hole.
    let rec separate detached current =
        let vertices = List.take (List.length current - 1) current
        let seen = Collections.Generic.Dictionary<_,_>()
        let cut =
            vertices
            |> List.indexed
            |> List.tryPick (fun (index, point) ->
                if seen.TryAdd(point, index) then None
                else
                    let first = seen.[point]
                    if index - first < 3 || vertices.Length - (index - first) < 3 then None
                    else
                        let prefix, rest = List.splitAt first vertices
                        let loop, suffix = List.splitAt (index - first) rest
                        let inner = loop @ [ point ]
                        let outer = prefix @ suffix @ [ List.head current ]
                        match identify inner, identify outer with
                        | Some(id, _), None -> Some(outer, (id, inner))
                        | None, Some(id, _) -> Some(inner, (id, outer))
                        | _ -> None)
        match cut with
        | Some(rest, hole) -> separate (hole :: detached) rest
        | None -> current :: (detached |> List.sortBy fst |> List.map snd)
    separate [] ring

let private geographicIncomingFragments fragments =
    fragments
    |> Map.toList
    |> List.map (fun ((point, _), (fragment: GeographicPolygonFragment)) -> (fragment.Ring, point), fragment)
    |> Map.ofList

let private differenceJoinStart rankTurns sourceIncoming clipIncoming (sourceFragments: Map<_,GeographicPolygonFragment>) (clipFragments: Map<_,GeographicPolygonFragment>) ring =
    let edges = List.pairwise ring
    let joins = List.pairwise (List.last edges :: edges)
    let turn point (source: GeographicPolygonFragment) (clip: GeographicPolygonFragment) =
        let previous incoming (fragment: GeographicPolygonFragment) =
            Map.tryFind (fragment.Ring, point) incoming |> Option.defaultValue fragment
        point, previous sourceIncoming source, previous clipIncoming clip
    let turns =
        joins
        |> List.choose (fun (prior, next) ->
            match Map.tryFind prior clipFragments, Map.tryFind next sourceFragments with
            | Some clip, Some source -> Some(turn (fst next) source clip)
            | _ ->
                match Map.tryFind prior sourceFragments, Map.tryFind next clipFragments with
                | Some source, Some clip -> Some(turn (fst next) source clip)
                | _ -> None)
        |> function
            | [] -> Map.empty
            | turns -> rankTurns turns
    turns
    |> Map.toList
    |> List.sortBy snd
    |> List.tryHead
    |> Option.map (fun (point, order) -> order, (point, turns |> Map.keys |> Set.ofSeq))

let private walkGeographicRingContacts referenceSystem (start, turns: Set<_>) ring =
    let clockwise = ring |> List.rev |> List.take (ring.Length - 1)
    let before, after = List.splitAt (List.findIndex ((=) start) clockwise) clockwise
    let rotated = after @ before @ [ start ]
    let collinear point first last = geographicPointOnLineSegment referenceSystem point (first, last)
    // The turn can replace the middle of a straight run. Ordinary copied
    // vertices keep their positions until a turn reaches them.
    let rec appendTurn point = function
        | previous :: prior :: rest when collinear previous prior point -> appendTurn point (prior :: rest)
        | output -> point :: output
    let output =
        rotated
        |> List.fold (fun output point ->
            if turns.Contains point then appendTurn point output else point :: output) []
        |> List.rev
        |> List.toArray
    let size = output.Length - 1
    let rec trimStart index =
        if size - index > 3 && collinear output.[index] output.[size - 1] output.[index + 1] then
            trimStart (index + 1)
        else index
    if size < 3 then ring
    else
        let first = trimStart 0
        let ring = output.[first .. size - 1] |> Array.toList
        List.rev (ring @ [ List.head ring ])

let private tryGeographicPolygonBoundaryOverlay referenceSystem rounding kind srid left right =
    let polygons = prepareGeographicOverlayPolygons referenceSystem (left @ right)
    if not (supportsGeographicPolygonOverlay polygons) then None
    else
        let flattening = 1.0 / referenceSystem.InverseFlattening.Value
        let indexedPolygons = List.indexed polygons
        let belongsToLeft index = index < left.Length
        let intersection = kind = OverlayKind.Intersection
        let filled first second =
            match kind with
            | OverlayKind.Intersection -> first && second
            | OverlayKind.Difference -> first && not second
            | OverlayKind.SymmetricDifference -> first <> second
            | OverlayKind.Union -> first || second

        let pointOutput =
            if intersection then Some(fun a b -> belongsToLeft a <> belongsToLeft b) else None
        let fragments, pointTurns, _ =
            let clockwise index = kind <> OverlayKind.Difference || belongsToLeft index
            splitGeographicPolygonEdges referenceSystem flattening rounding kind clockwise pointOutput polygons
        let classified =
            fragments
            |> List.groupBy (_.Segment >> undirectedGeographicSegment)
            |> List.map (fun (key, coincident) ->
                let ((start, endpoint) as segment) = (List.head coincident).Segment
                let owners = coincident |> List.map (fun fragment -> fragment.Polygon, fragment.Segment) |> Map.ofList
                let length = geographicVertexDistance referenceSystem start endpoint
                let midpoint = geographicPointAlong referenceSystem start endpoint (length / 2.0)

                // Oriented rings keep their fill on the left. A polygon
                // without this boundary fragment fills either both sides or neither.
                let coverages =
                    indexedPolygons
                    |> List.map (fun (index, polygon) ->
                        let sides =
                            match Map.tryFind index owners with
                            | Some edge -> edge = segment, edge <> segment
                            | None ->
                                let inside = geographicPolygonInterior referenceSystem midpoint polygon
                                inside, inside
                        belongsToLeft index, sides)

                let includes side isLeft =
                    coverages |> List.exists (fun (owner, sides) -> owner = isLeft && side sides)
                let onLeft = filled (includes fst true) (includes fst false)
                let onRight = filled (includes snd true) (includes snd false)
                if onLeft && not onRight then Some segment, None
                elif onRight && not onLeft then Some(endpoint, start), None
                elif intersection && not onLeft && (coincident |> List.exists (_.Polygon >> belongsToLeft)) then
                    let covering = coincident |> List.choose (fun fragment ->
                        if belongsToLeft fragment.Polygon then None else Some fragment)
                    None, (if covering.IsEmpty then None else Some(key, covering))
                else None, None)

        let boundary = classified |> List.choose fst
        let sourceRingStarts =
            polygons
            |> List.collect id
            |> List.choose (function
                | start :: _ as ring -> Some(Set.ofList ring, start)
                | [] -> None)
            |> Map.ofList
        let differenceCrossings =
            if kind = OverlayKind.Difference then
                geographicDifferenceCrossingRanks flattening belongsToLeft indexedPolygons fragments
            else Map.empty
        let firstDifferenceCrossing ring =
            if Map.isEmpty differenceCrossings then None
            else
                ring
                |> List.choose (fun point -> Map.tryFind point differenceCrossings |> Option.map (fun order -> order, point))
                |> List.sortBy fst
                |> List.tryHead
        let sourceParts, clipParts =
            if kind = OverlayKind.Difference then List.partition (_.Polygon >> belongsToLeft) fragments
            else [], []
        let contactedRings = geographicDifferenceRingContacts referenceSystem sourceParts clipParts
        let sourceFragments, clipFragments = differenceContactSides sourceParts clipParts
        let sourceIncoming = lazy (geographicIncomingFragments sourceFragments)
        let clipIncoming = lazy (geographicIncomingFragments clipFragments)
        let touchingHoles =
            if Map.isEmpty contactedRings then Map.empty
            else differenceTouchingHoles sourceFragments clipFragments
        let startOutputRing ring =
            // Keep the original vertex for a complete ring, even when its winding changed.
            let sourceStart = Map.tryFind (Set.ofList ring) sourceRingStarts
            let crossing = if sourceStart.IsSome then None else firstDifferenceCrossing ring
            let started =
                match sourceStart |> Option.orElseWith (fun () -> Option.map snd crossing) with
                | Some start when List.head ring <> start ->
                    let vertices = List.take (ring.Length - 1) ring
                    let before, after = List.splitAt (List.findIndex ((=) start) vertices) vertices
                    after @ before @ [ start ]
                | _ -> ring
            let contacts =
                if Map.isEmpty contactedRings then None
                else
                    let segments = ring |> List.pairwise |> Set.ofList
                    Map.tryFind segments contactedRings
                    |> Option.orElseWith (fun () -> Map.tryFind segments touchingHoles |> Option.map (fun (_, point) -> point, Set.singleton point))
            let joining =
                if contacts.IsSome || Map.isEmpty sourceFragments || Map.isEmpty clipFragments || sourceStart.IsSome || crossing.IsSome then None
                else
                    let rankTurns = rankGeographicDifferenceTurns flattening belongsToLeft indexedPolygons
                    differenceJoinStart rankTurns sourceIncoming.Value clipIncoming.Value sourceFragments clipFragments ring
            let started =
                match contacts |> Option.orElseWith (fun () -> Option.map snd joining) with
                | Some contact -> walkGeographicRingContacts referenceSystem contact started
                | None -> started
            let order = Option.map fst crossing |> Option.orElseWith (fun () -> Option.map fst joining)
            order, started
        let orderOutputRings rings =
            let rings =
                if Map.isEmpty touchingHoles then rings
                else List.collect (splitDifferenceTouchingHoles touchingHoles) rings
            let started = List.map startOutputRing rings
            // Complete rings come before rings built by walking the crossings.
            let ordered = if kind = OverlayKind.Difference then List.sortBy fst started else started
            List.map snd ordered

        boundary
        |> geographicBoundaryRings flattening
        |> Option.map orderOutputRings
        |> Option.bind (assembleGeographicPolygons referenceSystem)
        |> Option.map (fun areas ->
            let area = geographicAreaShape areas
            if not intersection then area
            else
                let shared = classified |> List.choose snd |> Map.ofList
                let lines = geographicSharedPolygonLines referenceSystem belongsToLeft shared fragments
                let lineShape =
                    match lines with
                    | [] -> GEmpty
                    | [ line ] -> GLineString line
                    | _ -> GMultiLineString lines
                let vertices =
                    fragments
                    |> List.collect (fun fragment ->
                        let start, endpoint = fragment.Segment
                        let isLeft = belongsToLeft fragment.Polygon
                        [ start, isLeft; endpoint, isLeft ])
                    |> List.groupBy fst
                    |> List.choose (fun (point, owners) ->
                        if List.exists snd owners && List.exists (snd >> not) owners then Some point else None)
                let areaVertices =
                    boundary |> List.collect (fun (start, endpoint) -> [ start; endpoint ]) |> Set.ofList
                let points =
                    (pointTurns @ vertices)
                    |> List.filter (fun point ->
                        not (Set.contains point areaVertices
                             || geographicAreaCoversPoint referenceSystem areas point
                             || geographicLineworkCoversPoint referenceSystem lines point))
                    |> geographicPointResult
                match [ points; lineShape; area ] |> List.filter ((<>) GEmpty) with
                | [] -> GEmpty
                | [ shape ] -> shape
                | shapes -> GGeometryCollection(shapes |> List.map (fun shape -> { Srid = srid; Shape = shape })))

let private tryGeographicPolygonOverlay referenceSystem kind srid left right =
    let overlay rounding operation = tryGeographicPolygonBoundaryOverlay referenceSystem rounding operation srid
    match kind with
    | OverlayKind.Difference when usesPinnedLinuxGeographicRounding ->
        overlay LinuxCrossing kind left right
    | OverlayKind.SymmetricDifference ->
        // Until the final union tracks turns, its fragment-based ring selection
        // depends on the existing rounding of these intermediate cuts.
        let overlay = overlay ContractedCrossing
        let subtract source clip =
            overlay OverlayKind.Difference source clip
            |> Option.map (function
                | GPolygon polygon -> [ polygon ]
                | GMultiPolygon polygons -> polygons
                | _ -> [])

        // Each subtraction reverses its clip and can round the same crossing
        // differently. If those cuts cannot form rings in the union, use
        // one shared cut per crossing and retain the sides with different fill.
        Option.map2 (@) (subtract left right) (subtract right left)
        |> Option.bind (tryGeographicPolygonUnion referenceSystem)
        |> Option.map geographicAreaShape
        |> Option.orElseWith (fun () -> overlay kind left right)
    | _ -> overlay ContractedCrossing kind left right

let private geographicCoveredPoint referenceSystem = function
    | GLineString line -> Some(geographicLineworkCoversPoint referenceSystem [ line ])
    | GMultiLineString lines -> Some(geographicLineworkCoversPoint referenceSystem lines)
    | GPolygon polygon -> Some(geographicAreaCoversPoint referenceSystem [ polygon ])
    | GMultiPolygon polygons -> Some(geographicAreaCoversPoint referenceSystem polygons)
    | _ -> None

let rec internal tryPointTree = function
    | GEmpty -> Some []
    | GGeometryCollection members ->
        members
        |> List.map (fun memberGeometry -> tryPointTree memberGeometry.Shape)
        |> tryAllSome
        |> Option.map List.concat
    | shape -> geographicPointMembers shape

// A point-only collection keeps the first representative of each group
// of near-equal points. A literal multipoint preserves its input order.
let internal normalizeGeographicPointCollection (geometry: Geometry) =
    match geometry.Shape with
    | GGeometryCollection _ ->
        match tryPointTree geometry.Shape with
        | Some [] -> { geometry with Shape = GEmpty }
        | Some points -> { geometry with Shape = GMultiPoint(distinctGeographicPoints points) }
        | None -> geometry
    | _ -> geometry

let private cleanGeographicPointTree shape =
    let rec removeDuplicates = function
        | GMultiPoint points -> GMultiPoint(distinctGeographicPoints points)
        | GGeometryCollection members ->
            let addMember retained (memberGeometry: Geometry) =
                let cleaned = removeDuplicates memberGeometry.Shape
                match tryPointTree cleaned with
                | Some (_ :: _ as points) ->
                    let contains = geographicOrderedPointMembership points
                    let duplicate =
                        retained
                        |> List.exists (fun (_, other, containsOther) ->
                            List.forall contains other && List.forall containsOther points)

                    if duplicate then retained
                    else ({ memberGeometry with Shape = cleaned }, points, contains) :: retained
                | _ -> retained

            members
            |> List.fold addMember []
            |> List.rev
            |> List.map (fun (memberGeometry, _, _) -> memberGeometry)
            |> GGeometryCollection
        | shape -> shape

    let rec narrow = function
        | GGeometryCollection [] -> GEmpty
        | GGeometryCollection [ memberGeometry ] -> narrow memberGeometry.Shape
        | shape -> narrowGeographicOverlayShape shape

    shape |> removeDuplicates |> narrow

let internal geometryIsSimple referenceSystem (geometry: Geometry) =
    let geographic = referenceSystem.SemiMajorAxis.IsSome
    let coordinates = if geographic then geographicPointRadians else fun (x, y) -> y, x
    let same first second = sameCartesianPosition (coordinates first) (coordinates second)
    let hasDistinctNeighbors points =
        points |> List.pairwise |> List.forall (fun (first, second) -> not (same first second))

    let distinctPoints points =
        let ordered = points |> List.map coordinates |> List.toArray
        orderRelationPoints compareRelationPoint ordered
        ordered |> Array.pairwise |> Array.forall (fun (first, second) -> not (sameCartesianPosition first second))

    let allPairs predicate members =
        let rec check index = function
            | [] -> true
            | first :: rest ->
                Limits.checkQueryCancellation index
                List.forall (predicate first) rest && check (index + 1) rest
        check 0 members

    let isClosed points = same (List.head points) (List.last points)
    let geographicLinesMeetOnlyAtEndpoints first second =
        let endpointOf line point =
            not (isClosed line) && (same point (List.head line) || same point (List.last line))
        let firstEndpoint = endpointOf first
        let secondEndpoint = endpointOf second
        let secondSegments = List.pairwise second
        first |> List.pairwise |> List.forall (fun firstSegment ->
            secondSegments |> List.forall (fun secondSegment ->
                let contacts = geographicSharedSegmentEndpoints referenceSystem firstSegment secondSegment
                not (geographicSegmentsProperlyCross referenceSystem firstSegment secondSegment)
                && (match contacts with
                    | [] -> true
                    | [ point ] -> firstEndpoint point && secondEndpoint point
                    | _ -> false)))

    let simpleLines shape lines =
        lines |> List.forall hasDistinctNeighbors
        && if geographic then
               (lines |> List.forall (fun line -> geographicPathIsSimple referenceSystem (isClosed line) line))
               && allPairs geographicLinesMeetOnlyAtEndpoints lines
           else (geometryToNts { geometry with Shape = shape }).IsSimple

    let covers lines polygons =
        if geographic then
            let onLine = geographicLineworkCoversPoint referenceSystem lines
            let inArea = geographicAreaCoversPoint referenceSystem polygons
            fun point -> onLine point || inArea point
        else
            let linework = { geometry with Shape = GMultiLineString lines }
            let areas = { geometry with Shape = GMultiPolygon polygons }
            fun point -> geometryPointPositionPlanar point linework <> Exterior || geometryPointPositionPlanar point areas <> Exterior

    let partsForRelation shape =
        let points, lines, polygons = collectionParts shape
        let covered = covers lines polygons
        List.filter (covered >> not) points, lines, polygons

    let geographicInteriorsIntersect first second =
        let points, lines, polygons = partsForRelation first
        let otherPoints, otherLines, otherPolygons = partsForRelation second
        let pointsInLines points lines =
            not (List.isEmpty lines) && points |> List.exists (fun point ->
                geographicAlignedLinePosition referenceSystem point lines = GeographicPointPosition.Interior)
        let pointsInPolygons points polygons =
            not (List.isEmpty polygons) && points |> List.exists (fun point ->
                geographicPointPolygonPosition referenceSystem point polygons = GeographicPointPosition.Interior)
        let linesInPolygons lines polygons =
            if List.isEmpty lines || List.isEmpty polygons then false
            else
                let topology = geographicLinePolygonTopology referenceSystem lines polygons
                topology.Intersects && not topology.Touches
        List.exists (geographicPointMembership points) otherPoints
        || pointsInLines points otherLines || pointsInLines otherPoints lines
        || pointsInPolygons points otherPolygons || pointsInPolygons otherPoints polygons
        || linesInPolygons lines otherPolygons || linesInPolygons otherLines polygons
        || (not lines.IsEmpty && not otherLines.IsEmpty
            && (let topology = geographicLineLineTopology referenceSystem lines otherLines
                topology.Crosses || topology.Overlaps || topology.FirstContainsSecond || topology.SecondContainsFirst))
        || (not polygons.IsEmpty && not otherPolygons.IsEmpty
            && (let topology = geographicPolygonPolygonTopology referenceSystem polygons otherPolygons
                topology.Overlaps || topology.FirstContainsSecond || topology.SecondContainsFirst))

    let pointTouchesMixedCollection points collection =
        match geographicPointMembers points, collection with
        | Some points, GGeometryCollection _ ->
            let members, lines, polygons = partsForRelation collection
            let covered = covers lines polygons
            // MySQL's touches check encounters the retained point set first.
            // A point-set comparison is undefined even if another member touches.
            not members.IsEmpty && List.exists covered points
        | _ -> false

    let simpleMemberPair first second =
        not (pointTouchesMixedCollection first second || pointTouchesMixedCollection second first)

    let planarPointSetsIntersect first second =
        let points, _, _ = partsForRelation first
        let otherPoints, _, _ = partsForRelation second
        points |> List.exists (fun point -> List.exists (same point) otherPoints)

    let rec simple = function
        | GEmpty | GPoint _ -> true
        | GMultiPoint points -> distinctPoints points
        | GLineString line as shape -> simpleLines shape [ line ]
        | GMultiLineString lines as shape -> simpleLines shape lines
        // Areal simplicity checks repeated neighbors independently of polygon validity.
        | GPolygon rings -> List.forall hasDistinctNeighbors rings
        | GMultiPolygon polygons -> polygons |> List.forall (List.forall hasDistinctNeighbors)
        | GGeometryCollection members ->
            members |> List.forall (fun memberGeometry -> simple memberGeometry.Shape)
            && if geographic then
                   members |> List.map _.Shape |> allPairs (fun first second ->
                       simpleMemberPair first second && not (geographicInteriorsIntersect first second))
               else
                   members |> List.map (fun memberGeometry -> memberGeometry.Shape, geometryToNts memberGeometry)
                   |> allPairs (fun (firstShape, first) (secondShape, second) ->
                       simpleMemberPair firstShape secondShape
                       && not (planarPointSetsIntersect firstShape secondShape)
                       && not (RelateNG.Relate(first, second, "T********")))

    simple geometry.Shape

let private subtractGeographicPolygonsFromLines referenceSystem srid lines polygons =
    match lines, polygons with
    | [], _
    | _, [] -> Some lines
    | _ ->
        tryGeographicLineAreaOverlay referenceSystem OverlayKind.Difference srid lines polygons (GMultiPolygon polygons)
        |> Option.bind (function
            | GLineString line -> Some [ line ]
            | GMultiLineString lines -> Some lines
            | GEmpty -> Some []
            | _ -> None)

let private dissolveGeographicAreas referenceSystem polygons =
    (Some [], polygons)
    ||> List.fold (fun state polygon ->
        state |> Option.bind (fun existing -> tryGeographicPolygonUnion referenceSystem (polygon :: existing)))

let private geographicExteriorMembers referenceSystem srid points lines areas =
    subtractGeographicPolygonsFromLines referenceSystem srid lines areas
    |> Option.map (fun exterior ->
        let uncovered point =
            not (geographicAreaCoversPoint referenceSystem areas point
                 || geographicLineworkCoversPoint referenceSystem exterior point)
        List.filter uncovered points, exterior, areas)

let private geographicUncoveredMembers referenceSystem srid shape =
    let points, lines, polygons = collectionParts shape
    dissolveGeographicAreas referenceSystem polygons
    |> Option.bind (geographicExteriorMembers referenceSystem srid points lines)

let internal geographicCollectionEquals referenceSystem (first: Geometry) (second: Geometry) =
    let withoutCoveredMembers geometry =
        match geometry.Shape with
        | GGeometryCollection _ -> geographicUncoveredMembers referenceSystem geometry.Srid geometry.Shape
        | _ -> Some(collectionParts geometry.Shape)

    let sameMembers equivalent first second =
        match first, second with
        | [], [] -> true
        | [], _ | _, [] -> false
        | _ -> equivalent first second

    let samePoints first second =
        List.forall (geographicOrderedPointMembership first) second
        && List.forall (geographicOrderedPointMembership second) first

    let sameAreas first second =
        let topology = geographicPolygonPolygonTopology referenceSystem first second
        topology.FirstContainsSecond && topology.SecondContainsFirst

    withoutCoveredMembers first
    |> Option.bind (fun (points, lines, areas) ->
        withoutCoveredMembers second
        |> Option.map (fun (otherPoints, otherLines, otherAreas) ->
            sameMembers samePoints points otherPoints
            && sameMembers (geographicLineworkEquals referenceSystem) lines otherLines
            && sameMembers sameAreas areas otherAreas))

let private intersectGeographicCollectionWithPoints referenceSystem srid collection pointShape points =
    let memberPoints, lines, polygons = collectionParts collection
    subtractGeographicPolygonsFromLines referenceSystem srid lines polygons
    |> Option.map (fun exterior ->
        let onLine = geographicLineworkCoversPoint referenceSystem exterior
        let inArea = geographicAreaCoversPoint referenceSystem polygons
        let memberPoints =
            memberPoints
            |> List.filter (fun point -> not (onLine point || inArea point))
            |> distinctGeographicPoints

        let fromArea = if List.isEmpty polygons then [] else List.filter inArea points
        let fromLine = if List.isEmpty exterior then [] else List.filter onLine points
        let fromPoints =
            overlayGeographicPoints OverlayKind.Intersection (GMultiPoint memberPoints) memberPoints pointShape points
            |> geographicPointMembers
            |> Option.defaultValue []

        let matches = geographicPointResult (fromArea @ fromLine @ fromPoints)
        let dimensions =
            [ List.isEmpty polygons; List.isEmpty exterior; List.isEmpty memberPoints ]
            |> List.filter not

        // Mixed dimensions retain a collection when several points survive.
        match dimensions, matches with
        | _ :: _ :: _, GMultiPoint points ->
            points
            |> List.map (fun (latitude, longitude) -> { Srid = srid; Shape = GPoint(latitude, longitude) })
            |> GGeometryCollection
        | _ -> matches)

let private geographicCollectionGroups referenceSystem srid collection =
    geographicUncoveredMembers referenceSystem srid collection
    |> Option.map (fun (points, lines, polygons) ->
        [ if not polygons.IsEmpty then GMultiPolygon polygons
          if not lines.IsEmpty then GMultiLineString(distinctGeographicLines referenceSystem lines)
          if not points.IsEmpty then GMultiPoint(distinctGeographicPoints points) ])

let private geographicOverlayMembers = function
    | GEmpty -> []
    | GMultiPolygon polygons -> List.map GPolygon polygons
    | GMultiLineString lines -> List.map GLineString lines
    | GMultiPoint points -> List.map (fun (latitude, longitude) -> GPoint(latitude, longitude)) points
    | GGeometryCollection members -> List.map _.Shape members
    | shape -> [ shape ]

let private geographicOverlayCollection srid = function
    | [] -> GEmpty
    | [ shape ] -> shape
    | shapes -> GGeometryCollection(shapes |> List.map (fun shape -> { Srid = srid; Shape = shape }))

let private tryOverlayGeographicGroups groups overlay compose =
    groups
    |> List.map overlay
    |> tryAllSome
    |> Option.map (function
        | [] -> GEmpty
        | [ shape ] -> narrowGeographicOverlayShape shape
        | remaining -> List.collect geographicOverlayMembers remaining |> compose)

let private tryGeographicCollectionDifference referenceSystem srid subtractMember left right =
    let rec subtract source mask =
        match source, mask with
        | GEmpty, _ | _, GEmpty -> Some source
        | _, GGeometryCollection masks ->
            (Some source, masks)
            ||> List.fold (fun state memberGeometry ->
                state |> Option.bind (fun remaining -> subtract remaining memberGeometry.Shape))
        | _ -> subtractMember source mask

    match left with
    | GGeometryCollection _ ->
        // Opening a hole leaves covered members of the original source
        // removed. Normalize the source before applying any mask member.
        geographicCollectionGroups referenceSystem srid left
        |> Option.bind (fun groups ->
            tryOverlayGeographicGroups groups (fun group -> subtract group right) (geographicOverlayCollection srid))
    | _ -> subtract left right |> Option.map (orientGeographicPolygons referenceSystem >> narrowGeographicOverlayShape)

let private tryGeographicCollectionIntersection referenceSystem srid intersectMember collection other =
    let geometry shape = { Srid = srid; Shape = shape }
    let equivalent first second =
        first = second
        || (geographicCollectionEquals referenceSystem (geometry first) (geometry second) |> Option.defaultValue false)
    let compose = distinctComponents equivalent >> geographicOverlayCollection srid

    let intersectGroups groups =
        match other with
        | GGeometryCollection _ ->
            geographicCollectionGroups referenceSystem srid other
            |> Option.bind (fun otherGroups ->
                let againstOther group =
                    // A collection supplies the groups when its partner is
                    // a single shape, including a group from the first input.
                    tryOverlayGeographicGroups otherGroups (fun otherGroup -> intersectMember otherGroup group) compose
                tryOverlayGeographicGroups groups againstOther compose)
        | _ -> tryOverlayGeographicGroups groups (fun group -> intersectMember group other) compose

    geographicCollectionGroups referenceSystem srid collection |> Option.bind intersectGroups

let private tryGeographicCollectionSymmetricDifference referenceSystem srid overlayMember left right =
    let kind = OverlayKind.SymmetricDifference
    let multiPoints points = if List.isEmpty points then GEmpty else GMultiPoint points
    let multiLines lines = if List.isEmpty lines then GEmpty else GMultiLineString lines
    let multiPolygons polygons = if List.isEmpty polygons then GEmpty else GMultiPolygon polygons
    let compose = List.filter ((<>) GEmpty) >> geographicOverlayCollection srid >> narrowGeographicOverlayShape
    let subtractAreas = subtractGeographicPolygonsFromLines referenceSystem srid
    let pointResult shape = geographicPointMembers shape |> Option.defaultValue []

    let normalized = geographicUncoveredMembers referenceSystem srid
    let normalizeIntermediate collection =
        let points, lines, polygons = collectionParts collection
        // The area overlay has already assembled these rings. If rounding
        // prevents a second dissolve, clip the lower dimensions against them.
        let areas = dissolveGeographicAreas referenceSystem polygons |> Option.defaultValue polygons
        geographicExteriorMembers referenceSystem srid points lines areas

    let againstCollection normalizeCollection source collection =
        normalizeCollection collection
        |> Option.bind (fun (points, lines, polygons) ->
            let withPoints sourcePoints =
                let outside =
                    overlayGeographicPoints kind source sourcePoints (GMultiPoint points) points
                    |> pointResult
                    |> List.filter (fun point ->
                        not (geographicLineworkCoversPoint referenceSystem lines point
                             || geographicAreaCoversPoint referenceSystem polygons point))
                Some(compose [ multiPoints outside; multiLines lines; multiPolygons polygons ])

            let withLines sourceLines =
                subtractAreas sourceLines polygons
                |> Option.bind (tryGeographicLineOverlay referenceSystem kind srid lines)
                |> Option.map (fun remaining ->
                    let outside = points |> List.filter (geographicLineworkCoversPoint referenceSystem sourceLines >> not)
                    compose [ multiPolygons polygons; remaining; multiPoints outside ])

            let withPolygons sourcePolygons =
                let areas =
                    match sourcePolygons, polygons with
                    | [], _ -> Some(geographicAreaShape polygons)
                    | _, [] -> Some(orientGeographicPolygons referenceSystem source |> narrowGeographicOverlayShape)
                    | _ -> tryGeographicPolygonOverlay referenceSystem kind srid sourcePolygons polygons
                areas
                |> Option.bind (fun area ->
                    subtractAreas lines sourcePolygons
                    |> Option.map (fun outsideLines ->
                        let outside = points |> List.filter (geographicAreaCoversPoint referenceSystem sourcePolygons >> not)
                        compose [ area; multiLines outsideLines; multiPoints outside ]))

            match source with
            | GPoint(latitude, longitude) -> withPoints [ latitude, longitude ]
            | GMultiPoint sourcePoints -> withPoints sourcePoints
            | GLineString line -> withLines [ line ]
            | GMultiLineString sourceLines -> withLines sourceLines
            | GPolygon polygon -> withPolygons [ polygon ]
            | GMultiPolygon sourcePolygons -> withPolygons sourcePolygons
            | _ -> None)

    let apply normalizeCollection source other =
        match other with
        | GGeometryCollection _ -> againstCollection normalizeCollection source other
        | _ ->
            match source, other with
            | (GMultiPoint [] | GMultiLineString [] | GMultiPolygon []), _ -> Some other
            | _, GEmpty -> Some(narrowGeographicOverlayShape source)
            | _ -> overlayMember source other

    match left, right with
    | GEmpty, _ -> Some right
    | (GGeometryCollection _ as collection), (GGeometryCollection _ | GEmpty) ->
        geographicUncoveredMembers referenceSystem srid collection
        |> Option.bind (fun (points, lines, polygons) ->
            // Apply each dimension to the previous result. An empty group
            // can still normalize a collection produced by an earlier group.
            apply normalized (GMultiPolygon polygons) right
            |> Option.bind (apply normalizeIntermediate (GMultiLineString lines))
            |> Option.bind (apply normalizeIntermediate (GMultiPoint points)))
    | GGeometryCollection _, _ -> againstCollection normalized right left
    | _ -> againstCollection normalized left right

let rec internal tryGeographicOverlay referenceSystem kind (first: Geometry) (second: Geometry) =
    let result shape = { Srid = first.Srid; Shape = shape }
    let orient = orientGeographicPolygons referenceSystem
    let normalize = orient >> narrowGeographicOverlayShape
    let isCollection = function GGeometryCollection _ -> true | _ -> false
    let (|Linework|_|) = function
        | GLineString line -> Some [ line ]
        | GMultiLineString lines -> Some lines
        | _ -> None
    let (|Area|_|) = function
        | GPolygon polygon -> Some [ polygon ]
        | GMultiPolygon polygons -> Some polygons
        | _ -> None

    let mixed pointShape pointsFirst points other =
        geographicCoveredPoint referenceSystem other
        |> Option.map (fun covered ->
            match kind with
            | OverlayKind.Intersection -> points |> List.filter covered |> geographicPointResult
            | OverlayKind.Difference when pointsFirst -> points |> List.filter (covered >> not) |> geographicPointResult
            | OverlayKind.Difference -> normalize other
            | OverlayKind.Union
            | OverlayKind.SymmetricDifference ->
                let outside = points |> List.filter (covered >> not) |> geographicPointResult
                let areaOrLine = orient other
                if outside = GEmpty then narrowGeographicOverlayShape areaOrLine
                elif isCollection pointShape && kind = OverlayKind.SymmetricDifference then
                    let grouped = geographicPointMembers outside |> Option.map GMultiPoint
                    let components = narrowGeographicOverlayShape areaOrLine :: Option.toList grouped
                    GGeometryCollection(List.map result components)
                else
                    let components =
                        // Union expands multipart members of a mixed result.
                        // Symmetric difference keeps the higher-dimensional part.
                        match kind, areaOrLine with
                        | OverlayKind.Union, GMultiLineString lines -> List.map GLineString lines
                        | OverlayKind.Union, GMultiPolygon polygons -> List.map GPolygon polygons
                        | _, shape -> [ shape ]
                    let points =
                        match outside with
                        | GMultiPoint members -> members |> List.map (fun (latitude, longitude) -> GPoint(latitude, longitude))
                        | shape -> [ shape ]
                    GGeometryCollection(List.map result (components @ points)))

    let collectionOverlay left right =
        let leftCollection = isCollection left
        let rightCollection = isCollection right

        let unionAreas () =
            let collection, other = if leftCollection then left, right else right, left
            let points, lines, polygons = collectionParts collection
            let otherPoints, otherLines, otherPolygons = collectionParts other
            match polygons @ otherPolygons with
            | [] -> None
            | areas ->
                // Each member is unioned with the accumulated area. The
                // next turn uses the geodesics through those output vertices.
                dissolveGeographicAreas referenceSystem areas
                |> Option.bind (fun polygons ->
                    subtractGeographicPolygonsFromLines referenceSystem first.Srid (lines @ otherLines) polygons
                    |> Option.map (fun exteriorLines ->
                        let covered point =
                            geographicAreaCoversPoint referenceSystem polygons point
                            || geographicLineworkCoversPoint referenceSystem exteriorLines point
                        let outside = (points @ otherPoints) |> distinctGeographicPoints |> List.filter (covered >> not)
                        if outside.IsEmpty && exteriorLines.IsEmpty then geographicAreaShape polygons
                        else
                            let shapes = List.map GPolygon polygons @ List.map GLineString exteriorLines @ List.map GPoint outside
                            shapes |> List.map result |> GGeometryCollection))

        let removeRepeatedComponents = function
            | GMultiLineString lines ->
                GMultiLineString(distinctGeographicLines referenceSystem lines) |> narrowGeographicOverlayShape
            | GMultiPolygon polygons ->
                let equal first second =
                    if first = second then true
                    else
                        let topology = geographicPolygonPolygonTopology referenceSystem [ first ] [ second ]
                        topology.FirstContainsSecond && topology.SecondContainsFirst

                GMultiPolygon(distinctComponents equal polygons) |> narrowGeographicOverlayShape
            | shape -> shape

        let withNonpoint pointShape pointsFirst points other =
            match kind, other, points with
            | OverlayKind.Union, GMultiPolygon (_ :: _ :: _), _ -> unionAreas ()
            | OverlayKind.Intersection, _, [] -> Some GEmpty
            | OverlayKind.Difference, _, [] when pointsFirst -> Some GEmpty
            | _, _, [] -> Some(normalize (removeRepeatedComponents other))
            | OverlayKind.Intersection, _, _
            | OverlayKind.Difference, _, _ when kind = OverlayKind.Intersection || pointsFirst ->
                mixed pointShape pointsFirst (distinctGeographicPoints points) other
            | _ ->
                mixed pointShape pointsFirst (distinctGeographicPoints points) (removeRepeatedComponents other)

        let rec subtractPointTree shape other =
            match shape, other with
            | GEmpty, _ -> GEmpty
            | _, GEmpty -> narrowGeographicOverlayShape shape
            | _, GGeometryCollection members ->
                let start =
                    match geographicPointMembers shape with
                    | Some points -> GMultiPoint points
                    | None -> shape

                members |> List.fold (fun remaining memberGeometry -> subtractPointTree remaining memberGeometry.Shape) start
                |> narrowGeographicOverlayShape
            | _ ->
                match geographicPointMembers shape, geographicPointMembers other with
                | Some points, Some otherPoints ->
                    overlayGeographicPoints OverlayKind.Difference shape points other otherPoints
                | Some points, None ->
                    match geographicCoveredPoint referenceSystem other with
                    | Some covered -> points |> List.filter (covered >> not) |> geographicPointResult
                    | None -> shape
                | _ -> shape

        match tryPointTree left, tryPointTree right with
        | Some [], Some _ when kind = OverlayKind.SymmetricDifference && rightCollection ->
            Some(cleanGeographicPointTree right)
        | Some [], Some rightPoints ->
            match kind with
            | OverlayKind.Intersection | OverlayKind.Difference -> Some GEmpty
            | _ -> Some(geographicPointResult rightPoints)
        | Some leftPoints, Some [] ->
            if kind = OverlayKind.Intersection then Some GEmpty
            else Some(geographicPointResult leftPoints)
        | Some leftPoints, Some rightPoints when kind = OverlayKind.Union ->
            // Flatten both inputs before deduplication so the first
            // representative is selected across the complete input order.
            Some(geographicPointResult (if leftCollection then leftPoints @ rightPoints else rightPoints @ leftPoints))
        | Some leftPoints, Some rightPoints ->
            let leftPoints = if leftCollection then distinctGeographicPoints leftPoints else leftPoints
            let rightPoints = if rightCollection then distinctGeographicPoints rightPoints else rightPoints
            let leftShape = if leftCollection then GMultiPoint leftPoints else left
            let rightShape = if rightCollection then GMultiPoint rightPoints else right
            match kind with
            | OverlayKind.Difference when rightCollection -> Some(subtractPointTree leftShape right)
            | OverlayKind.Intersection when rightCollection ->
                Some(overlayGeographicPoints kind rightShape rightPoints leftShape leftPoints)
            | OverlayKind.SymmetricDifference when leftCollection && not rightCollection ->
                Some(overlayGeographicPoints kind rightShape rightPoints leftShape leftPoints)
            | OverlayKind.SymmetricDifference when leftCollection && rightCollection ->
                // The right result has already been narrowed when the left points are applied.
                Some(overlayGeographicPoints kind leftShape leftPoints (geographicPointResult rightPoints) rightPoints)
            | _ -> Some(overlayGeographicPoints kind leftShape leftPoints rightShape rightPoints)
        | Some points, None when leftCollection && not rightCollection -> withNonpoint left true points right
        | None, Some points when rightCollection && not leftCollection -> withNonpoint right false points left
        | _ ->
            match kind with
            | OverlayKind.Union -> unionAreas ()
            | OverlayKind.Difference ->
                match geographicPointMembers left with
                | Some _ when rightCollection -> Some(subtractPointTree left right)
                | _ ->
                    let subtractMember source mask =
                        tryGeographicOverlay referenceSystem OverlayKind.Difference (result source) (result mask)
                        |> Option.map _.Shape
                    tryGeographicCollectionDifference referenceSystem first.Srid subtractMember left right
            | OverlayKind.Intersection ->
                let collection, other = if leftCollection then left, right else right, left
                match geographicPointMembers other with
                | Some points ->
                    intersectGeographicCollectionWithPoints referenceSystem first.Srid collection other points
                | None ->
                    let intersectMember firstShape secondShape =
                        tryGeographicOverlay referenceSystem OverlayKind.Intersection (result firstShape) (result secondShape)
                        |> Option.map _.Shape
                    tryGeographicCollectionIntersection referenceSystem first.Srid intersectMember collection other
            | OverlayKind.SymmetricDifference ->
                let overlayMember firstShape secondShape =
                    tryGeographicOverlay referenceSystem OverlayKind.SymmetricDifference (result firstShape) (result secondShape)
                    |> Option.map _.Shape
                tryGeographicCollectionSymmetricDifference referenceSystem first.Srid overlayMember left right

    let shape =
        match first.Shape, second.Shape with
        | GEmpty, other
        | other, GEmpty ->
            match kind with
            | OverlayKind.Intersection -> Some GEmpty
            | OverlayKind.Difference when first.Shape = GEmpty -> Some GEmpty
            | _ ->
                match other with
                | GGeometryCollection _ -> collectionOverlay first.Shape second.Shape
                | _ -> Some(normalize other)
        | (GGeometryCollection _ as left), right
        | left, (GGeometryCollection _ as right) -> collectionOverlay left right
        | GLineString left, GLineString right ->
            tryGeographicLineOverlay referenceSystem kind first.Srid [ left ] [ right ]
        | GLineString left, GMultiLineString right ->
            tryGeographicLineOverlay referenceSystem kind first.Srid [ left ] right
        | GMultiLineString left, GLineString right ->
            if kind = OverlayKind.Difference then
                tryGeographicLineOverlay referenceSystem kind first.Srid left [ right ]
            else
                tryGeographicLineOverlay referenceSystem kind first.Srid [ right ] left
        | GMultiLineString left, GMultiLineString right ->
            tryGeographicLineOverlay referenceSystem kind first.Srid left right
        | GMultiPolygon left, GPolygon right when kind = OverlayKind.Union ->
            tryGeographicPolygonUnion referenceSystem (right :: left) |> Option.map geographicAreaShape
        | GMultiPolygon left, GPolygon right when kind = OverlayKind.Intersection ->
            tryGeographicPolygonOverlay referenceSystem kind first.Srid [ right ] left
        | Area left, Area right when kind = OverlayKind.Union ->
            tryGeographicPolygonUnion referenceSystem (left @ right) |> Option.map geographicAreaShape
        | Area left, Area right ->
            tryGeographicPolygonOverlay referenceSystem kind first.Srid left right
        | (Area _ as area), Linework _ when kind = OverlayKind.Difference -> Some(normalize area)
        | Linework lines, (Area polygons as area)
        | (Area polygons as area), Linework lines ->
            tryGeographicLineAreaOverlay referenceSystem kind first.Srid lines polygons area
        | left, right ->
            match geographicPointMembers left, geographicPointMembers right with
            | Some points, Some other -> Some(overlayGeographicPoints kind left points right other)
            | Some points, None -> mixed left true points right
            | None, Some points -> mixed right false points left
            | _ -> None

    shape |> Option.map result

type private BufferStrategyCategory =
    | End
    | Join
    | Point

let private strategyCategory = function
    | BufferStrategy.EndRound _
    | BufferStrategy.EndFlat -> End
    | BufferStrategy.JoinRound _
    | BufferStrategy.JoinMiter _ -> Join
    | BufferStrategy.PointCircle _
    | BufferStrategy.PointSquare -> Point

let rec private geometryContents = function
    | GEmpty -> false, false, false
    | GPoint _
    | GMultiPoint _ -> true, false, false
    | GLineString _
    | GMultiLineString _ -> false, true, false
    | GPolygon _
    | GMultiPolygon _ -> false, false, true
    | GGeometryCollection geometries ->
        geometries
        |> List.map (fun geometry -> geometryContents geometry.Shape)
        |> List.fold (fun (hasPoint, hasLine, hasArea) (point, line, area) -> hasPoint || point, hasLine || line, hasArea || area) (false, false, false)

let private roundSegments = function
    | BufferStrategy.EndRound points
    | BufferStrategy.JoinRound points
    | BufferStrategy.PointCircle points -> Some(max 3 (int points))
    | BufferStrategy.EndFlat
    | BufferStrategy.JoinMiter _
    | BufferStrategy.PointSquare -> None

type private BufferConfiguration =
    { Point: BufferStrategy
      Join: BufferStrategy
      End: BufferStrategy
      HasPoint: bool
      HasLine: bool
      HasArea: bool }

let private configureBuffer geometry strategies =
    let categories = strategies |> List.map strategyCategory
    let hasPoint, hasLine, hasArea = geometryContents geometry.Shape
    let hasLinearOrArea = hasLine || hasArea

    let applicable =
        strategies
        |> List.forall (function
            | BufferStrategy.PointCircle _
            | BufferStrategy.PointSquare -> hasPoint
            | _ -> hasLinearOrArea)

    if not applicable || categories.Length <> (categories |> List.distinct |> List.length) then
        Error BufferError.InvalidStrategy
    else
        let tryFind category = strategies |> List.tryFind (strategyCategory >> (=) category)

        Ok
            { Point = tryFind Point |> Option.defaultValue (BufferStrategy.PointCircle defaultPointsPerCircle)
              Join = tryFind Join |> Option.defaultValue (BufferStrategy.JoinRound defaultPointsPerCircle)
              End = tryFind End |> Option.defaultValue (BufferStrategy.EndRound defaultPointsPerCircle)
              HasPoint = hasPoint
              HasLine = hasLine
              HasArea = hasArea }

let private tryNtsParameters configuration =
    let relevantRoundSegments =
        [ if configuration.HasPoint then roundSegments configuration.Point
          if configuration.HasLine || configuration.HasArea then roundSegments configuration.Join
          if configuration.HasLine then roundSegments configuration.End ]
        |> List.choose id

    let quadrants = relevantRoundSegments |> List.map (fun segments -> segments / 4, segments % 4)

    match
        configuration.HasPoint && (configuration.HasLine || configuration.HasArea),
        configuration.Join,
        quadrants |> List.map fst |> List.distinct,
        quadrants |> List.forall (snd >> (=) 0)
    with
    | true, _, _, _ -> None
    | _, BufferStrategy.JoinMiter _, _, _ -> None
    | _, _, _ :: _ :: _, _
    | _, _, _, false -> None
    | _, _, values, true ->
        let parameters = BufferParameters()
        parameters.QuadrantSegments <- values |> List.tryHead |> Option.defaultValue 8

        parameters.EndCapStyle <-
            match configuration.End, configuration.Point with
            | BufferStrategy.EndFlat, _ -> EndCapStyle.Flat
            | _, BufferStrategy.PointSquare -> EndCapStyle.Square
            | _ -> EndCapStyle.Round

        parameters.JoinStyle <- JoinStyle.Round

        Some parameters

let private closeRing points =
    match points with
    | [] -> []
    | first :: _ when List.last points = first -> points
    | first :: _ -> points @ [ first ]

let private polygon srid points =
    { Srid = srid
      Shape = GPolygon [ closeRing points ] }
    |> geometryToNts

let private union geometries =
    match geometries with
    | [] -> None
    | first :: rest ->
        rest
        |> List.fold (fun current geometry -> OverlayNGRobust.Overlay(current, geometry, SpatialFunction.Union)) first
        |> Some

let private circle srid segments distance (x, y) =
    let segments = max 3 segments

    [ 0 .. segments - 1 ]
    |> List.map (fun index ->
        Limits.checkQueryCancellation index
        let angle = 2.0 * Math.PI * float index / float segments
        x + distance * Math.Cos angle, y + distance * Math.Sin angle)
    |> polygon srid

let private square srid distance (x, y) =
    [ x - distance, y - distance
      x + distance, y - distance
      x + distance, y + distance
      x - distance, y + distance ]
    |> polygon srid

type private JoinGeometry =
    { Vertex: float * float
      PreviousDirection: float * float
      NextDirection: float * float
      PreviousOffset: float * float
      NextOffset: float * float
      ArcStart: float * float
      ArcEnd: float * float
      StartAngle: float
      EndAngle: float }

let private tryJoinGeometry distance previous vertex next =
    let x, y = vertex
    let px, py = previous
    let nx, ny = next
    let previousDx, previousDy = x - px, y - py
    let nextDx, nextDy = nx - x, ny - y
    let previousLength = Math.Sqrt(previousDx * previousDx + previousDy * previousDy)
    let nextLength = Math.Sqrt(nextDx * nextDx + nextDy * nextDy)
    let previousAngle = Math.Atan2(previousDy, previousDx)
    let nextAngle = Math.Atan2(nextDy, nextDx)
    let cross = previousDx * nextDy - previousDy * nextDx

    if cross = 0.0 || previousLength = 0.0 || nextLength = 0.0 then
        None
    else
        let left dx dy length = x - distance * dy / length, y + distance * dx / length
        let right dx dy length = x + distance * dy / length, y - distance * dx / length

        let previousOffset, nextOffset, startAngle, endAngle, startPoint, endPoint =
            if cross < 0.0 then
                let previousOffset = left previousDx previousDy previousLength
                let nextOffset = left nextDx nextDy nextLength

                previousOffset,
                nextOffset,
                previousAngle + Math.PI / 2.0,
                nextAngle + Math.PI / 2.0,
                previousOffset,
                nextOffset
            else
                let previousOffset = right previousDx previousDy previousLength
                let nextOffset = right nextDx nextDy nextLength

                previousOffset,
                nextOffset,
                nextAngle - Math.PI / 2.0,
                previousAngle - Math.PI / 2.0,
                nextOffset,
                previousOffset

        let mutable endAngle = endAngle

        while endAngle > startAngle do
            endAngle <- endAngle - 2.0 * Math.PI

        Some
            { Vertex = vertex
              PreviousDirection = previousDx, previousDy
              NextDirection = nextDx, nextDy
              PreviousOffset = previousOffset
              NextOffset = nextOffset
              ArcStart = startPoint
              ArcEnd = endPoint
              StartAngle = startAngle
              EndAngle = endAngle }

let private roundJoin srid pointsPerCircle distance previous vertex next =
    tryJoinGeometry distance previous vertex next
    |> Option.map (fun join ->
        let x, y = join.Vertex
        let difference = join.StartAngle - join.EndAngle
        let segments = max 4 (int pointsPerCircle)
        let steps = max 1 (int (Math.Ceiling(float segments * difference / (2.0 * Math.PI))))

        [ 1 .. steps - 1 ]
        |> List.map (fun index ->
            Limits.checkQueryCancellation index
            let angle = join.StartAngle - difference * float index / float steps
            x + distance * Math.Cos angle, y + distance * Math.Sin angle)
        |> fun middle -> polygon srid (join.Vertex :: join.ArcStart :: middle @ [ join.ArcEnd ]))

let private miterJoin srid limit distance previous vertex next =
    let cross (ax, ay) (bx, by) = ax * by - ay * bx

    tryJoinGeometry distance previous vertex next
    |> Option.bind (fun join ->
        let px, py = join.PreviousOffset
        let nx, ny = join.NextOffset
        let denominator = cross join.PreviousDirection join.NextDirection

        if denominator = 0.0 then
            None
        else
            let t = cross (nx - px, ny - py) join.NextDirection / denominator
            let dx, dy = join.PreviousDirection
            let intersection = px + t * dx, py + t * dy
            let vx, vy = join.Vertex
            let ix, iy = intersection
            let miterDx, miterDy = ix - vx, iy - vy
            let miterDistance = Math.Sqrt(miterDx * miterDx + miterDy * miterDy)
            let maximumDistance = max 1.0 limit * distance

            let tip =
                if miterDistance > maximumDistance then
                    let scale = maximumDistance / miterDistance
                    vx + miterDx * scale, vy + miterDy * scale
                else
                    intersection

            Some(polygon srid [ join.Vertex; join.ArcStart; tip; join.ArcEnd ]))

let private roundEnd srid pointsPerCircle distance penultimate ultimate =
    let ux, uy = ultimate
    let px, py = penultimate
    let dx, dy = ux - px, uy - py
    let length = Math.Sqrt(dx * dx + dy * dy)
    let points = max 4 (int pointsPerCircle)
    let startAngle = Math.Atan2(py - uy, px - ux) - Math.PI / 2.0
    let step = 2.0 * Math.PI / float points
    let left = ux - distance * dy / length, uy + distance * dx / length
    let right = ux + distance * dy / length, uy - distance * dx / length

    let middle =
        [ 1 .. points / 2 - (if points % 2 = 0 then 1 else 0) ]
        |> List.map (fun index ->
            Limits.checkQueryCancellation index
            let angle = startAngle - float index * step
            ux + distance * Math.Cos angle, uy + distance * Math.Sin angle)

    polygon srid (ultimate :: left :: middle @ [ right ])

let private bevelCore distance geometry =
    let parameters = BufferParameters()
    parameters.EndCapStyle <- EndCapStyle.Flat
    parameters.JoinStyle <- JoinStyle.Bevel

    BufferOp.Buffer(geometry, distance, parameters)

let private nondegenerateLineBuffer configuration srid distance closed points =
    let source =
        { Srid = srid
          Shape = GLineString points }
        |> geometryToNts

    let core = bevelCore distance source
    let distinctPoints = if closed then points |> List.take (points.Length - 1) else points

    let joins =
        let joinAt previous vertex next =
            match configuration.Join with
            | BufferStrategy.JoinRound resolution -> roundJoin srid resolution distance previous vertex next
            | BufferStrategy.JoinMiter limit -> miterJoin srid limit distance previous vertex next
            | _ -> None

        if closed then
            let values = List.toArray distinctPoints

            [ 0 .. values.Length - 1 ]
            |> List.choose (fun index ->
                joinAt
                    values.[(index + values.Length - 1) % values.Length]
                    values.[index]
                    values.[(index + 1) % values.Length])
        else
            points
            |> List.windowed 3
            |> List.choose (function
                | [ previous; vertex; next ] -> joinAt previous vertex next
                | _ -> None)

    let ends =
        match closed, configuration.End, points with
        | false, BufferStrategy.EndRound resolution, first :: second :: _ ->
            let penultimate, last = points.[points.Length - 2], List.last points
            [ roundEnd srid resolution distance second first
              roundEnd srid resolution distance penultimate last ]
        | _ -> []

    union (core :: joins @ ends) |> Option.defaultValue core

let private customLineBuffer configuration srid distance closed points =
    let prependDistinct points point =
        match points with
        | head :: _ when head = point -> points
        | _ -> point :: points

    let points =
        points
        |> List.fold prependDistinct []
        |> List.rev
        |> fun values -> if closed then closeRing values else values

    match points with
    | [ point ] -> circle srid (int defaultPointsPerCircle) distance point
    | _ -> nondegenerateLineBuffer configuration srid distance closed points

let rec private customBuffer configuration distance (geometry: Geometry) =
    let srid = geometry.Srid

    let rec bufferShape shape =
        match shape with
        | GEmpty -> Some(geometryToNts { geometry with Shape = GEmpty })
        | GPoint(x, y) ->
            match configuration.Point with
            | BufferStrategy.PointCircle resolution -> Some(circle srid (int resolution) distance (x, y))
            | BufferStrategy.PointSquare -> Some(square srid distance (x, y))
            | _ -> None
        | GMultiPoint points ->
            points
            |> List.map (fun point ->
                match configuration.Point with
                | BufferStrategy.PointCircle resolution -> circle srid (int resolution) distance point
                | BufferStrategy.PointSquare -> square srid distance point
                | _ -> invalidOp "invalid point buffer strategy")
            |> union
        | GLineString points -> Some(customLineBuffer configuration srid distance false points)
        | GMultiLineString lines -> lines |> List.map (customLineBuffer configuration srid distance false) |> union
        | GPolygon rings ->
            let original = geometryToNts { geometry with Shape = GPolygon rings }

            rings
            |> List.map (customLineBuffer configuration srid (abs distance) true)
            |> union
            |> Option.map (fun boundary ->
                let operation = if distance > 0.0 then SpatialFunction.Union else SpatialFunction.Difference
                OverlayNGRobust.Overlay(original, boundary, operation))
        | GMultiPolygon polygons ->
            polygons
            |> List.choose (fun rings -> bufferShape (GPolygon rings))
            |> union
        | GGeometryCollection geometries ->
            geometries
            |> List.choose (fun item -> customBuffer configuration distance item |> Result.toOption)
            |> union

    match bufferShape geometry.Shape with
    | Some result -> Ok result
    | None -> Error "the result cannot be represented as a MySQL geometry"

let internal buffer strategies distance (geometry: Geometry) =
    configureBuffer geometry strategies
    |> Result.bind (fun configuration ->
        attempt geometry.Srid (fun () ->
            match tryNtsParameters configuration with
            | Some parameters -> BufferOp.Buffer(geometryToNts geometry, distance, parameters)
            | None ->
                match customBuffer configuration distance geometry with
                | Ok result -> result
                | Error detail -> invalidArg "geometry" detail)
        |> Result.mapError BufferError.OperationFailed)
