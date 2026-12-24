/// Opt-in binary WAL and snapshot durability. Physical row events preserve
/// evaluated values during replay; DDL reuses Storage because Executor
/// compiles after this module.
module Fsdb.Persistence

open System
open System.Collections.Generic
open System.IO
open System.Runtime.InteropServices
open System.Threading
open Fsdb.Ast
open Fsdb.Binary
open Fsdb.Value
open Fsdb.Storage

let private walFileName = "wal.bin"

// A rotation in progress. `wal.previous.bin` holds the records between the
// current snapshot and `wal.bin`; `snapshot.fsdb.next`, once complete,
// replaces that snapshot and the previous segment, but not `wal.bin`.
let private previousWalFileName = "wal.previous.bin"
let private nextSnapshotFileName = "snapshot.fsdb.next"
let private snapshotFileName = "snapshot.fsdb"

/// Snapshot magic prevents a torn zero-filled file from decoding as an empty catalog.
let private legacySnapshotMagic = [| 0x46uy; 0x53uy; 0x4Euy; 0x31uy |] // "FSN1"
let private columnCommentSnapshotMagic = [| 0x46uy; 0x53uy; 0x4Euy; 0x32uy |] // "FSN2"
let private tableCommentSnapshotMagic = [| 0x46uy; 0x53uy; 0x4Euy; 0x33uy |] // "FSN3"
let private numericDisplaySnapshotMagic = [| 0x46uy; 0x53uy; 0x4Euy; 0x34uy |] // "FSN4"
let private partitionSnapshotMagic = [| 0x46uy; 0x53uy; 0x4Euy; 0x35uy |] // "FSN5"
let private dynamicPrivilegeSnapshotMagic = [| 0x46uy; 0x53uy; 0x4Euy; 0x36uy |] // "FSN6"
let private proxyPrivilegeSnapshotMagic = [| 0x46uy; 0x53uy; 0x4Euy; 0x37uy |] // "FSN7"
let private spatialReferenceSnapshotMagic = [| 0x46uy; 0x53uy; 0x4Euy; 0x38uy |] // "FSN8"
let private preparedXaSnapshotMagic = [| 0x46uy; 0x53uy; 0x4Euy; 0x39uy |] // "FSN9"
let private taggedIndexSnapshotMagic = [| 0x46uy; 0x53uy; 0x4Euy; 0x41uy |] // "FSNA" (format 10)
let private stableRowIdSnapshotMagic = [| 0x46uy; 0x53uy; 0x4Euy; 0x42uy |] // "FSNB" (format 11)
let private preparedXaLockSnapshotMagic = [| 0x46uy; 0x53uy; 0x4Euy; 0x43uy |] // "FSNC" (format 12)
let private fullTextTokenizerSnapshotMagic = [| 0x46uy; 0x53uy; 0x4Euy; 0x44uy |] // "FSND" (format 13)
let private fullTextStopwordSnapshotMagic = [| 0x46uy; 0x53uy; 0x4Euy; 0x45uy |] // "FSNE" (format 14)
let private fullTextDocumentRulesSnapshotMagic = [| 0x46uy; 0x53uy; 0x4Euy; 0x46uy |] // "FSNF" (format 15)
let private fullTextCustomStopwordSnapshotMagic = [| 0x46uy; 0x53uy; 0x4Euy; 0x47uy |] // "FSNG" (format 16)
let private fullTextStopwordSourceSnapshotMagic = [| 0x46uy; 0x53uy; 0x4Euy; 0x48uy |] // "FSNH" (format 17)
let private fullTextWordLengthSnapshotMagic = [| 0x46uy; 0x53uy; 0x4Euy; 0x49uy |] // "FSNI" (format 18)
let private namedPartitionSnapshotMagic = [| 0x46uy; 0x53uy; 0x4Euy; 0x4Auy |] // "FSNJ" (format 19)
let private partitionCommentSnapshotMagic = [| 0x46uy; 0x53uy; 0x4Euy; 0x4Buy |] // "FSNK" (format 20)
let private partitionHintSnapshotMagic = [| 0x46uy; 0x53uy; 0x4Euy; 0x4Cuy |] // "FSNL" (format 21)
let private partitionTablespaceSnapshotMagic = [| 0x46uy; 0x53uy; 0x4Euy; 0x4Duy |] // "FSNM" (format 22)

let private generatedForeignKeySnapshotMagic = [| 0x46uy; 0x53uy; 0x4Euy; 0x4Euy |] // "FSNN" (format 23)
let private previousSnapshotMagic = [| 0x46uy; 0x53uy; 0x4Euy; 0x4Fuy |] // "FSNO" (format 24)
let private tableStatisticsSnapshotMagic = [| 0x46uy; 0x53uy; 0x4Euy; 0x50uy |] // "FSNP" (format 25)
let private indexCardinalitySnapshotMagic = [| 0x46uy; 0x53uy; 0x4Euy; 0x51uy |] // "FSNQ" (format 26)
let private documentOrderSnapshotMagic = [| 0x46uy; 0x53uy; 0x4Euy; 0x52uy |] // "FSNR" (format 27)
let private fullTextFlushSnapshotMagic = [| 0x46uy; 0x53uy; 0x4Euy; 0x53uy |] // "FSNS" (format 28)
let private fullTextCacheSnapshotMagic = [| 0x46uy; 0x53uy; 0x4Euy; 0x54uy |] // "FSNT" (format 29)
let private fullTextDeletedSnapshotMagic = [| 0x46uy; 0x53uy; 0x4Euy; 0x55uy |] // "FSNU" (format 30)
let private fullTextCacheBudgetSnapshotMagic = [| 0x46uy; 0x53uy; 0x4Euy; 0x56uy |] // "FSNV" (format 31)
let private fullTextOrderHighWatermarkSnapshotMagic = [| 0x46uy; 0x53uy; 0x4Euy; 0x57uy |] // "FSNW" (format 32)
let private fullTextCacheSegmentEndsSnapshotMagic = [| 0x46uy; 0x53uy; 0x4Euy; 0x58uy |] // "FSNX" (format 33)
let private fullTextNgramGroupingSnapshotMagic = [| 0x46uy; 0x53uy; 0x4Euy; 0x59uy |] // "FSNY" (format 34)
let private sharedFullTextRulesSnapshotMagic = [| 0x46uy; 0x53uy; 0x4Euy; 0x5Auy |] // "FSNZ" (format 35)
let private snapshotMagic = [| 0x46uy; 0x53uy; 0x4Euy; 0x61uy |] // "FSNa" (format 36)

type private SnapshotFormat =
    { GeneratedForeignKeyIndexes: bool
      ColumnComments: bool
      TableComments: bool
      NumericDisplays: bool
      Partitions: bool
      PartitionNames: bool
      PartitionComments: bool
      PartitionHints: bool
      PartitionTablespaces: bool
      DynamicPrivileges: bool
      ProxyPrivileges: bool
      SpatialReferences: bool
      PreparedXas: bool
      PreparedXaCatalogRefs: bool
      TaggedIndexColumns: bool
      StableRowIds: bool
      PreparedXaLocks: bool
      FullTextTokenizers: bool
      FullTextStopwords: bool
      FullTextDocumentRules: bool
      FullTextDocumentOrder: bool
      FullTextFlushPosition: bool
      FullTextCacheTerms: bool
      FullTextDeletedPostings: bool
      FullTextCacheBudget: bool
      FullTextOrderHighWatermark: bool
      FullTextCacheSegmentEnds: bool
      FullTextDocumentIndexing: bool
      PinnedGeneralFullTextWeights: bool
      FullTextStopwordSources: bool
      TableStatistics: bool
      IndexCardinality: bool }

let private legacySnapshotFormat =
    { GeneratedForeignKeyIndexes = false
      ColumnComments = false
      TableComments = false
      NumericDisplays = false
      Partitions = false
      PartitionNames = false
      PartitionComments = false
      PartitionHints = false
      PartitionTablespaces = false
      DynamicPrivileges = false
      ProxyPrivileges = false
      SpatialReferences = false
      PreparedXas = false
      PreparedXaCatalogRefs = false
      TaggedIndexColumns = false
      StableRowIds = false
      PreparedXaLocks = false
      FullTextTokenizers = false
      FullTextStopwords = false
      FullTextDocumentRules = false
      FullTextDocumentOrder = false
      FullTextFlushPosition = false
      FullTextCacheTerms = false
      FullTextDeletedPostings = false
      FullTextCacheBudget = false
      FullTextOrderHighWatermark = false
      FullTextCacheSegmentEnds = false
      FullTextDocumentIndexing = false
      PinnedGeneralFullTextWeights = false
      FullTextStopwordSources = false
      TableStatistics = false
      IndexCardinality = false }

let private columnCommentSnapshotFormat =
    { legacySnapshotFormat with ColumnComments = true }

let private tableCommentSnapshotFormat =
    { columnCommentSnapshotFormat with TableComments = true }

let private numericDisplaySnapshotFormat =
    { tableCommentSnapshotFormat with NumericDisplays = true }

let private partitionSnapshotFormat =
    { numericDisplaySnapshotFormat with Partitions = true }

let private dynamicPrivilegeSnapshotFormat =
    { partitionSnapshotFormat with DynamicPrivileges = true }

let private proxyPrivilegeSnapshotFormat =
    { dynamicPrivilegeSnapshotFormat with ProxyPrivileges = true }

let private spatialReferenceSnapshotFormat =
    { proxyPrivilegeSnapshotFormat with SpatialReferences = true }

let private preparedXaSnapshotFormat =
    { spatialReferenceSnapshotFormat with PreparedXas = true }

let private taggedIndexSnapshotFormat =
    { preparedXaSnapshotFormat with TaggedIndexColumns = true }

let private stableRowIdSnapshotFormat =
    { taggedIndexSnapshotFormat with StableRowIds = true }

let private preparedXaLockSnapshotFormat =
    { stableRowIdSnapshotFormat with PreparedXaLocks = true }

let private fullTextTokenizerSnapshotFormat =
    { preparedXaLockSnapshotFormat with FullTextTokenizers = true }

let private fullTextStopwordSnapshotFormat =
    { fullTextTokenizerSnapshotFormat with FullTextStopwords = true }

let private fullTextDocumentRulesSnapshotFormat =
    { fullTextStopwordSnapshotFormat with FullTextDocumentRules = true }

let private fullTextStopwordSourceSnapshotFormat =
    { fullTextDocumentRulesSnapshotFormat with FullTextStopwordSources = true }

let private namedPartitionSnapshotFormat =
    { fullTextStopwordSourceSnapshotFormat with PartitionNames = true }

let private partitionCommentSnapshotFormat =
    { namedPartitionSnapshotFormat with PartitionComments = true }

let private partitionHintSnapshotFormat =
    { partitionCommentSnapshotFormat with PartitionHints = true }

let private partitionTablespaceSnapshotFormat =
    { partitionHintSnapshotFormat with PartitionTablespaces = true }

let private generatedForeignKeySnapshotFormat =
    { partitionTablespaceSnapshotFormat with GeneratedForeignKeyIndexes = true }

let private indexCardinalitySnapshotFormat =
    { generatedForeignKeySnapshotFormat with PreparedXaCatalogRefs = true; TableStatistics = true; IndexCardinality = true }

let private documentOrderSnapshotFormat =
    { indexCardinalitySnapshotFormat with FullTextDocumentOrder = true }

let private fullTextFlushSnapshotFormat =
    { documentOrderSnapshotFormat with FullTextFlushPosition = true }

let private fullTextCacheSnapshotFormat =
    { fullTextFlushSnapshotFormat with FullTextCacheTerms = true }

let private fullTextDeletedSnapshotFormat =
    { fullTextCacheSnapshotFormat with FullTextDeletedPostings = true }

let private fullTextCacheBudgetSnapshotFormat =
    { fullTextDeletedSnapshotFormat with FullTextCacheBudget = true }

let private fullTextOrderHighWatermarkSnapshotFormat =
    { fullTextCacheBudgetSnapshotFormat with FullTextOrderHighWatermark = true }

let private fullTextCacheSegmentEndsSnapshotFormat =
    { fullTextOrderHighWatermarkSnapshotFormat with FullTextCacheSegmentEnds = true }

let private sharedFullTextRulesSnapshotFormat =
    { fullTextCacheSegmentEndsSnapshotFormat with FullTextDocumentIndexing = true }

let private currentSnapshotFormat =
    { sharedFullTextRulesSnapshotFormat with PinnedGeneralFullTextWeights = true }

/// Snapshot trailer: `[int64 payload length][uint32 crc32]`. The incremental
/// CRC avoids materializing a multi-gigabyte payload.
let private snapshotTrailerSize = 12

let private snapshotFormat (header: byte[]) : SnapshotFormat option =
    if header = snapshotMagic then
        Some currentSnapshotFormat
    elif header = sharedFullTextRulesSnapshotMagic || header = fullTextNgramGroupingSnapshotMagic then
        Some sharedFullTextRulesSnapshotFormat
    elif header = fullTextCacheSegmentEndsSnapshotMagic then
        Some fullTextCacheSegmentEndsSnapshotFormat
    elif header = fullTextOrderHighWatermarkSnapshotMagic then
        Some fullTextOrderHighWatermarkSnapshotFormat
    elif header = fullTextCacheBudgetSnapshotMagic then
        Some fullTextCacheBudgetSnapshotFormat
    elif header = fullTextDeletedSnapshotMagic then
        Some fullTextDeletedSnapshotFormat
    elif header = fullTextCacheSnapshotMagic then
        Some fullTextCacheSnapshotFormat
    elif header = fullTextFlushSnapshotMagic then
        Some fullTextFlushSnapshotFormat
    elif header = documentOrderSnapshotMagic then
        Some documentOrderSnapshotFormat
    elif header = indexCardinalitySnapshotMagic then
        Some indexCardinalitySnapshotFormat
    elif header = tableStatisticsSnapshotMagic then
        Some { indexCardinalitySnapshotFormat with IndexCardinality = false }
    elif header = previousSnapshotMagic then
        Some { indexCardinalitySnapshotFormat with TableStatistics = false; IndexCardinality = false }
    elif header = generatedForeignKeySnapshotMagic then
        Some generatedForeignKeySnapshotFormat
    elif header = partitionTablespaceSnapshotMagic then
        Some partitionTablespaceSnapshotFormat
    elif header = partitionHintSnapshotMagic then
        Some partitionHintSnapshotFormat
    elif header = partitionCommentSnapshotMagic then
        Some partitionCommentSnapshotFormat
    elif header = namedPartitionSnapshotMagic then
        Some namedPartitionSnapshotFormat
    elif header = fullTextWordLengthSnapshotMagic || header = fullTextStopwordSourceSnapshotMagic then
        Some fullTextStopwordSourceSnapshotFormat
    elif header = fullTextDocumentRulesSnapshotMagic || header = fullTextCustomStopwordSnapshotMagic then
        Some fullTextDocumentRulesSnapshotFormat
    elif header = fullTextStopwordSnapshotMagic then
        Some fullTextStopwordSnapshotFormat
    elif header = fullTextTokenizerSnapshotMagic then
        Some fullTextTokenizerSnapshotFormat
    elif header = preparedXaLockSnapshotMagic then
        Some preparedXaLockSnapshotFormat
    elif header = stableRowIdSnapshotMagic then
        Some stableRowIdSnapshotFormat
    elif header = taggedIndexSnapshotMagic then
        Some taggedIndexSnapshotFormat
    elif header = preparedXaSnapshotMagic then
        Some preparedXaSnapshotFormat
    elif header = spatialReferenceSnapshotMagic then
        Some spatialReferenceSnapshotFormat
    elif header = proxyPrivilegeSnapshotMagic then
        Some proxyPrivilegeSnapshotFormat
    elif header = dynamicPrivilegeSnapshotMagic then
        Some dynamicPrivilegeSnapshotFormat
    elif header = partitionSnapshotMagic then
        Some partitionSnapshotFormat
    elif header = numericDisplaySnapshotMagic then
        Some numericDisplaySnapshotFormat
    elif header = tableCommentSnapshotMagic then
        Some tableCommentSnapshotFormat
    elif header = columnCommentSnapshotMagic then
        Some columnCommentSnapshotFormat
    elif header = legacySnapshotMagic then
        Some legacySnapshotFormat
    else
        None

let private crcTable =
    [| for n in 0..255 ->
           let mutable c = uint32 n

           for _ in 1..8 do
               c <- if (c &&& 1u) <> 0u then (c >>> 1) ^^^ 0xEDB88320u else c >>> 1

           c |]

let private crc32Update (crc: uint32) (data: byte[]) (count: int) : uint32 =
    let mutable c = crc

    for i in 0 .. count - 1 do
        c <- crcTable.[int (c ^^^ uint32 data.[i]) &&& 0xFF] ^^^ (c >>> 8)

    c

/// Signal registrations must remain rooted or finalization unregisters them.
let private shutdownRegistrations = ResizeArray<Store * IDisposable list>()

[<DllImport("libc", SetLastError = true)>]
extern int private fsync(int fd)

type internal DurableFlushMethod =
    | ManagedFlush
    | PosixFsync

let internal durableFlushMethod isWindows =
    if isWindows then ManagedFlush else PosixFsync

let internal shutdownSignals isWindows =
    if isWindows then [ PosixSignal.SIGINT ] else [ PosixSignal.SIGTERM; PosixSignal.SIGINT ]

/// Plain fsync matches MySQL's macOS durability; managed Flush(true) is kept
/// to Windows because it maps to the materially stronger F_FULLFSYNC on macOS.
let private flushToDisk (s: FileStream) : unit =
    match durableFlushMethod (OperatingSystem.IsWindows()) with
    | ManagedFlush ->
        try
            s.Flush true
        with error ->
            Environment.FailFast("fsdb: fatal disk flush failure — write cannot be confirmed durable", error)
    | PosixFsync ->
        s.Flush false
        let rc = fsync(s.SafeFileHandle.DangerousGetHandle().ToInt32())

        if rc <> 0 then
            // Continuing after fsync failure would falsely acknowledge durability.
            let err = Marshal.GetLastWin32Error()
            Environment.FailFast(sprintf "fsdb: fatal fsync failure (errno %d) — write cannot be confirmed durable" err)

/// A file fsync does not persist the directory entry created by snapshot rename.
/// Directory fsync is best-effort because the durable file bytes remain valid.
[<DllImport("libc", SetLastError = true, EntryPoint = "open")>]
extern int private posixOpen(string path, int flags)

[<DllImport("libc", SetLastError = true, EntryPoint = "close")>]
extern int private posixClose(int fd)

let private fsyncDir (dir: string) : unit =
    if durableFlushMethod (OperatingSystem.IsWindows()) = PosixFsync then
        let O_RDONLY = 0
        let fd = posixOpen (dir, O_RDONLY)

        if fd >= 0 then
            fsync fd |> ignore
            posixClose fd |> ignore

// Tagged, length-delimited codecs keep WAL and snapshots streamable.

let private writeBool (w: Writer) (b: bool) = w.WriteByte(if b then 1uy else 0uy)

let private readBool (r: #IReader) : bool = r.ReadByte() = 1uy

let private writeStr (w: Writer) (s: string) = w.WriteLenEncString s

let private readStr (r: #IReader) : string = r.ReadLenEncString() |> Option.defaultValue ""

let private encodeIndexCardinality (w: Writer) (cardinality: Map<string, int list>) =
    w.WriteInt32LE cardinality.Count
    for KeyValue(name, prefixes) in cardinality do
        writeStr w name
        w.WriteInt32LE prefixes.Length
        for count in prefixes do w.WriteInt32LE count

let private decodeIndexCardinality (r: #IReader) : Map<string, int list> =
    List.init (r.ReadInt32LE()) (fun _ ->
        let name = readStr r
        name, List.init (r.ReadInt32LE()) (fun _ -> r.ReadInt32LE()))
    |> Map.ofList

let private writeOptStr (w: Writer) (s: string option) =
    match s with
    | None -> w.WriteByte 0uy
    | Some x ->
        w.WriteByte 1uy
        writeStr w x

let private readOptStr (r: #IReader) : string option =
    match r.ReadByte() with
    | 0uy -> None
    | _ -> Some(readStr r)

let private writeStrList (w: Writer) (xs: string list) =
    w.WriteInt32LE(List.length xs)
    List.iter (writeStr w) xs

let private readStrList (r: #IReader) : string list =
    List.init (r.ReadInt32LE()) (fun _ -> readStr r)

let private encodeColumnType (w: Writer) (t: ColumnType) : unit =
    match t with
    | TTinyInt u -> w.WriteByte 0x01uy; writeBool w u
    | TBool -> w.WriteByte 0x1Euy
    | TSmallInt u -> w.WriteByte 0x02uy; writeBool w u
    | TMediumInt u -> w.WriteByte 0x03uy; writeBool w u
    | TInt u -> w.WriteByte 0x04uy; writeBool w u
    | TBigInt u -> w.WriteByte 0x05uy; writeBool w u
    | TBit width -> w.WriteByte 0x20uy; w.WriteInt32LE width
    | TChar l -> w.WriteByte 0x06uy; w.WriteInt32LE l
    | TVarchar l -> w.WriteByte 0x07uy; w.WriteInt32LE l
    | TTinyText -> w.WriteByte 0x08uy
    | TText -> w.WriteByte 0x09uy
    | TMediumText -> w.WriteByte 0x0Auy
    | TLongText -> w.WriteByte 0x0Buy
    | TBinary l -> w.WriteByte 0x0Cuy; w.WriteInt32LE l
    | TVarBinary l -> w.WriteByte 0x0Duy; w.WriteInt32LE l
    | TTinyBlob -> w.WriteByte 0x0Euy
    | TBlob -> w.WriteByte 0x0Fuy
    | TMediumBlob -> w.WriteByte 0x10uy
    | TLongBlob -> w.WriteByte 0x11uy
    | TEnum values -> w.WriteByte 0x12uy; writeStrList w values
    | TSet values -> w.WriteByte 0x13uy; writeStrList w values
    | TDecimal(p, s, false) -> w.WriteByte 0x14uy; w.WriteInt32LE p; w.WriteInt32LE s
    | TDecimal(p, s, true) -> w.WriteByte 0x23uy; w.WriteInt32LE p; w.WriteInt32LE s
    | TDouble false -> w.WriteByte 0x15uy
    | TFloat false -> w.WriteByte 0x16uy
    | TDouble true -> w.WriteByte 0x21uy
    | TFloat true -> w.WriteByte 0x22uy
    | TDate -> w.WriteByte 0x17uy
    // Fractional precision is part of the persisted type identity.
    | TDateTime fsp -> w.WriteByte 0x18uy; w.WriteByte(byte fsp)
    | TTimestamp fsp -> w.WriteByte 0x19uy; w.WriteByte(byte fsp)
    | TTime fsp -> w.WriteByte 0x1Auy; w.WriteByte(byte fsp)
    | TYear -> w.WriteByte 0x1Buy
    | TJson -> w.WriteByte 0x1Cuy
    | TVector dim -> w.WriteByte 0x1Duy; w.WriteInt32LE dim
    | TGeometry kind ->
        w.WriteByte 0x1Fuy
        w.WriteByte(
            match kind with
            | Geometry -> 0uy
            | Point -> 1uy
            | LineString -> 2uy
            | Polygon -> 3uy
            | MultiPoint -> 4uy
            | MultiLineString -> 5uy
            | MultiPolygon -> 6uy
            | GeometryCollection -> 7uy)

let private decodeColumnType (r: #IReader) : ColumnType =
    match r.ReadByte() with
    | 0x01uy -> TTinyInt(readBool r)
    | 0x1Euy -> TBool
    | 0x02uy -> TSmallInt(readBool r)
    | 0x03uy -> TMediumInt(readBool r)
    | 0x04uy -> TInt(readBool r)
    | 0x05uy -> TBigInt(readBool r)
    | 0x20uy -> TBit(r.ReadInt32LE())
    | 0x06uy -> TChar(r.ReadInt32LE())
    | 0x07uy -> TVarchar(r.ReadInt32LE())
    | 0x08uy -> TTinyText
    | 0x09uy -> TText
    | 0x0Auy -> TMediumText
    | 0x0Buy -> TLongText
    | 0x0Cuy -> TBinary(r.ReadInt32LE())
    | 0x0Duy -> TVarBinary(r.ReadInt32LE())
    | 0x0Euy -> TTinyBlob
    | 0x0Fuy -> TBlob
    | 0x10uy -> TMediumBlob
    | 0x11uy -> TLongBlob
    | 0x12uy -> TEnum(readStrList r)
    | 0x13uy -> TSet(readStrList r)
    | 0x14uy -> TDecimal(r.ReadInt32LE(), r.ReadInt32LE(), false)
    | 0x23uy -> TDecimal(r.ReadInt32LE(), r.ReadInt32LE(), true)
    | 0x15uy -> TDouble false
    | 0x16uy -> TFloat false
    | 0x21uy -> TDouble true
    | 0x22uy -> TFloat true
    | 0x17uy -> TDate
    | 0x18uy -> TDateTime(int (r.ReadByte()))
    | 0x19uy -> TTimestamp(int (r.ReadByte()))
    | 0x1Auy -> TTime(int (r.ReadByte()))
    | 0x1Buy -> TYear
    | 0x1Cuy -> TJson
    | 0x1Duy -> TVector(r.ReadInt32LE())
    | 0x1Fuy ->
        let kind =
            match r.ReadByte() with
            | 1uy -> Point
            | 2uy -> LineString
            | 3uy -> Polygon
            | 4uy -> MultiPoint
            | 5uy -> MultiLineString
            | 6uy -> MultiPolygon
            | 7uy -> GeometryCollection
            | 0uy -> Geometry
            | tag -> failwithf "Persistence: unknown geometry kind 0x%02x in WAL/snapshot" tag

        TGeometry kind
    | tag -> failwithf "Persistence: unknown ColumnType tag 0x%02x in WAL/snapshot" tag

// Persisted expressions belong to generated columns, where MySQL rejects
// subqueries; unsupported query-bearing nodes therefore fail explicitly.

let private encodeOp (w: Writer) (op: Op) : unit =
    w.WriteByte(
        match op with
        | And -> 0x01uy
        | Or -> 0x02uy
        | Eq -> 0x03uy
        | Neq -> 0x04uy
        | Lt -> 0x05uy
        | Lte -> 0x06uy
        | Gt -> 0x07uy
        | Gte -> 0x08uy
        | Add -> 0x09uy
        | Sub -> 0x0Auy
        | Mul -> 0x0Buy
        | Div -> 0x0Cuy
        | IntDiv -> 0x0Duy
        | NullSafeEq -> 0x0Euy
        | Xor -> 0x0Fuy
        | SignedSub -> 0x10uy
    )

let private decodeOp (r: #IReader) : Op =
    match r.ReadByte() with
    | 0x01uy -> And
    | 0x02uy -> Or
    | 0x03uy -> Eq
    | 0x04uy -> Neq
    | 0x05uy -> Lt
    | 0x06uy -> Lte
    | 0x07uy -> Gt
    | 0x08uy -> Gte
    | 0x09uy -> Add
    | 0x0Auy -> Sub
    | 0x0Buy -> Mul
    | 0x0Cuy -> Div
    | 0x0Duy -> IntDiv
    | 0x0Euy -> NullSafeEq
    | 0x0Fuy -> Xor
    | 0x10uy -> SignedSub
    | tag -> failwithf "Persistence: unknown Op tag 0x%02x in WAL/snapshot" tag

let private encodeDirection (w: Writer) (d: Direction) : unit =
    w.WriteByte(match d with Asc -> 0x00uy | Desc -> 0x01uy)

let private decodeDirection (r: #IReader) : Direction =
    match r.ReadByte() with
    | 0x00uy -> Asc
    | _ -> Desc

let rec private encodeExpr (w: Writer) (expr: Expr) : unit =
    match expr with
    | Lit v -> w.WriteByte 0x01uy; encodeValue w v
    | IntroducedLiteral(value, charset, _) -> w.WriteByte 0x1Buy; encodeValue w value; writeStr w charset
    | ConnectionLiteral(value, collation) -> w.WriteByte 0x1Cuy; encodeValue w value; writeStr w collation
    | ApproximateLiteral(value, spelling) ->
        w.WriteByte 0x19uy
        w.WriteDoubleLE value
        writeStr w spelling
    | RuntimeExpression _
    | Placeholder _ -> failwith "Persistence: a prepared-statement placeholder can't reach the WAL/snapshot"
    | UserVariable _
    | SystemVariable _
    | AssignUserVariable _ -> failwith "Persistence: a stored expression can't reference a session variable"
    | Col name -> w.WriteByte 0x02uy; writeStr w name
    | QualifiedCol(t, c) -> w.WriteByte 0x03uy; writeStr w t; writeStr w c
    | Row values -> w.WriteByte 0x17uy; w.WriteInt32LE(List.length values); List.iter (encodeExpr w) values
    | BinOp(op, a, b) -> w.WriteByte 0x04uy; encodeOp w op; encodeExpr w a; encodeExpr w b
    | Neg e -> w.WriteByte 0x18uy; encodeExpr w e
    | Not e -> w.WriteByte 0x05uy; encodeExpr w e
    | IsNull e -> w.WriteByte 0x06uy; encodeExpr w e
    | IsNotNull e -> w.WriteByte 0x07uy; encodeExpr w e
    | IsTrue e -> w.WriteByte 0x08uy; encodeExpr w e
    | IsFalse e -> w.WriteByte 0x09uy; encodeExpr w e
    | Like(e, p, cs, esc) ->
        w.WriteByte 0x0Auy
        encodeExpr w e
        encodeExpr w p
        writeBool w cs

        match esc with
        | None -> w.WriteByte 0uy
        | Some c ->
            w.WriteByte 1uy
            w.WriteByte(byte c)
    | Regexp(e, p) -> w.WriteByte 0x0Buy; encodeExpr w e; encodeExpr w p
    | In(e, xs) ->
        w.WriteByte 0x0Cuy
        encodeExpr w e
        w.WriteInt32LE(List.length xs)
        List.iter (encodeExpr w) xs
    | Between(e, lo, hi) -> w.WriteByte 0x0Duy; encodeExpr w e; encodeExpr w lo; encodeExpr w hi
    | FuncCall(name, args) ->
        w.WriteByte 0x0Euy
        writeStr w name
        w.WriteInt32LE(List.length args)
        List.iter (encodeExpr w) args
    | Distinct e -> w.WriteByte 0x11uy; encodeExpr w e
    | OrderBy(e, d) -> w.WriteByte 0x12uy; encodeExpr w e; encodeDirection w d
    | Cast(e, t) -> w.WriteByte 0x13uy; encodeExpr w e; encodeColumnType w t
    | CastCharset(e, length, charset) ->
        w.WriteByte 0x1Duy
        encodeExpr w e
        match length with
        | Some value -> w.WriteByte 1uy; w.WriteUInt32LE value
        | None -> w.WriteByte 0uy
        writeStr w charset
    | CastCharAlias(e, length, alias) ->
        w.WriteByte 0x1Fuy
        encodeExpr w e
        match length with
        | Some value -> w.WriteByte 1uy; w.WriteUInt32LE value
        | None -> w.WriteByte 0uy
        w.WriteByte (
            match alias with
            | NationalChar -> 0uy
            | AsciiChar -> 1uy
            | UnicodeChar -> 2uy)
    | CastCharTarget(e, length, modifiers) ->
        w.WriteByte 0x20uy
        encodeExpr w e
        match length with
        | Some value -> w.WriteByte 1uy; w.WriteUInt32LE value
        | None -> w.WriteByte 0uy
        w.WriteInt32LE(List.length modifiers)
        for modifier in modifiers do
            match modifier with
            | CastCharsetName name -> w.WriteByte 0uy; writeStr w name
            | CastLegacyAlias AsciiChar -> w.WriteByte 1uy
            | CastLegacyAlias UnicodeChar -> w.WriteByte 2uy
            | CastLegacyAlias NationalChar -> w.WriteByte 3uy
            | CastBinaryAttribute -> w.WriteByte 4uy
    | CastAsBinary(e, length) ->
        w.WriteByte 0x1Euy
        encodeExpr w e
        match length with
        | Some value -> w.WriteByte 1uy; w.WriteUInt32LE value
        | None -> w.WriteByte 0uy
    | BinaryCast e -> w.WriteByte 0x1Auy; encodeExpr w e
    | Collate(e, name) -> w.WriteByte 0x14uy; encodeExpr w e; writeStr w name
    | Star q -> w.WriteByte 0x15uy; writeOptStr w q
    | Case(subject, whens, elseBranch) ->
        w.WriteByte 0x16uy

        match subject with
        | None -> w.WriteByte 0uy
        | Some s ->
            w.WriteByte 1uy
            encodeExpr w s

        w.WriteInt32LE(List.length whens)
        List.iter (fun (c, r) -> encodeExpr w c; encodeExpr w r) whens

        match elseBranch with
        | None -> w.WriteByte 0uy
        | Some e ->
            w.WriteByte 1uy
            encodeExpr w e
    | InSubquery _
    | QuantifiedComparison _
    | Exists _
    | Subquery _
    | WindowOver _
    | MatchAgainst _ ->
        failwithf "Persistence: a GENERATED column can't hold a subquery, MATCH or window function (MySQL itself rejects them there)"

let private maxDecodeDepth = 256

let rec private decodeExprAt (depth: int) (r: #IReader) : Expr =
    if depth > maxDecodeDepth then
        failwith "Persistence: expression nesting exceeds the decode limit"

    let nested () = decodeExprAt (depth + 1) r

    let optExpr () =
        match r.ReadByte() with
        | 0uy -> None
        | _ -> Some(nested ())

    let exprList () = List.init (r.ReadInt32LE()) (fun _ -> nested ())

    let orderByList () = List.init (r.ReadInt32LE()) (fun _ -> nested (), decodeDirection r)

    match r.ReadByte() with
    | 0x01uy -> Lit(decodeValue r)
    | 0x19uy -> ApproximateLiteral(BitConverter.Int64BitsToDouble(r.ReadInt64LE()), readStr r)
    | 0x02uy -> Col(readStr r)
    | 0x03uy -> QualifiedCol(readStr r, readStr r)
    | 0x17uy -> Row(exprList ())
    | 0x04uy -> BinOp(decodeOp r, nested (), nested ())
    | 0x18uy -> Neg(nested ())
    | 0x05uy -> Not(nested ())
    | 0x06uy -> IsNull(nested ())
    | 0x07uy -> IsNotNull(nested ())
    | 0x08uy -> IsTrue(nested ())
    | 0x09uy -> IsFalse(nested ())
    | 0x0Auy ->
        let e = nested ()
        let p = nested ()
        let cs = readBool r
        let esc = match r.ReadByte() with 0uy -> None | _ -> Some(char (r.ReadByte()))
        Like(e, p, cs, esc)
    | 0x0Buy -> Regexp(nested (), nested ())
    | 0x0Cuy -> In(nested (), exprList ())
    | 0x0Duy -> Between(nested (), nested (), nested ())
    | 0x0Euy -> FuncCall(readStr r, exprList ())
    | 0x11uy -> Distinct(nested ())
    | 0x12uy -> OrderBy(nested (), decodeDirection r)
    | 0x13uy -> Cast(nested (), decodeColumnType r)
    | 0x1Duy ->
        let source = nested ()
        let length = if r.ReadByte() = 0uy then None else Some(uint32 (r.ReadInt32LE()))
        CastCharset(source, length, readStr r)
    | 0x1Fuy ->
        let source = nested ()
        let length = if r.ReadByte() = 0uy then None else Some(uint32 (r.ReadInt32LE()))
        let alias =
            match r.ReadByte() with
            | 0uy -> NationalChar
            | 1uy -> AsciiChar
            | 2uy -> UnicodeChar
            | _ -> failwith "Unknown character cast alias"
        CastCharAlias(source, length, alias)
    | 0x20uy ->
        let source = nested ()
        let length = if r.ReadByte() = 0uy then None else Some(uint32 (r.ReadInt32LE()))
        let modifiers =
            List.init (r.ReadInt32LE()) (fun _ ->
                match r.ReadByte() with
                | 0uy -> CastCharsetName(readStr r)
                | 1uy -> CastLegacyAlias AsciiChar
                | 2uy -> CastLegacyAlias UnicodeChar
                | 3uy -> CastLegacyAlias NationalChar
                | 4uy -> CastBinaryAttribute
                | _ -> failwith "Unknown character cast modifier")
        CastCharTarget(source, length, modifiers)
    | 0x1Euy ->
        let source = nested ()
        let length = if r.ReadByte() = 0uy then None else Some(uint32 (r.ReadInt32LE()))
        CastAsBinary(source, length)
    | 0x1Auy -> BinaryCast(nested ())
    | 0x1Buy -> IntroducedLiteral(decodeValue r, readStr r, ResolvedIntroducer)
    | 0x1Cuy -> ConnectionLiteral(decodeValue r, readStr r)
    | 0x14uy -> Collate(nested (), readStr r)
    | 0x15uy -> Star(readOptStr r)
    | 0x16uy ->
        let subject = optExpr ()
        let whens = List.init (r.ReadInt32LE()) (fun _ -> nested (), nested ())
        let elseBranch = optExpr ()
        Case(subject, whens, elseBranch)
    | tag -> failwithf "Persistence: unknown Expr tag 0x%02x in WAL/snapshot" tag

let private decodeExpr (r: #IReader) : Expr = decodeExprAt 0 r

let private encodeColumnDefault (w: Writer) (d: ColumnDefault) : unit =
    match d with
    | DConst v -> w.WriteByte 0x01uy; encodeValue w v
    | DCurrentTimestamp -> w.WriteByte 0x02uy
    | DExpression expression -> w.WriteByte 0x03uy; encodeExpr w expression

let private decodeColumnDefault (r: #IReader) : ColumnDefault =
    match r.ReadByte() with
    | 0x01uy -> DConst(decodeValue r)
    | 0x02uy -> DCurrentTimestamp
    | 0x03uy -> DExpression(decodeExpr r)
    | tag -> failwithf "Persistence: unknown ColumnDefault tag 0x%02x" tag

/// Generated expressions must survive restart or later writes compute NULL.
let private encodeColumnDef (format: SnapshotFormat) (w: Writer) (c: ColumnDef) : unit =
    writeStr w c.Name
    encodeColumnType w c.Type
    writeBool w c.Nullable

    match c.Default with
    | None -> w.WriteByte 0uy
    | Some d ->
        w.WriteByte 1uy
        encodeColumnDefault w d

    writeBool w c.AutoIncrement
    writeBool w c.PrimaryKey
    writeBool w c.Unique

    // Tag 1 remains Virtual for snapshots predating an explicit storage kind.
    match c.Generated with
    | None -> w.WriteByte 0uy
    | Some(g, Virtual) ->
        w.WriteByte 1uy
        encodeExpr w g
    | Some(g, Stored) ->
        w.WriteByte 2uy
        encodeExpr w g

    writeOptStr w c.Collation
    writeOptStr w c.Charset
    writeBool w c.OnUpdateCurrentTimestamp
    if format.ColumnComments then
        writeStr w c.Comment

    if format.NumericDisplays then
        match c.NumericDisplay with
        | None -> w.WriteByte 0uy
        | Some display ->
            w.WriteByte 1uy

            match display.Width with
            | None -> w.WriteByte 0uy
            | Some width -> w.WriteByte 1uy; w.WriteInt32LE width

            match display.Decimals with
            | None -> w.WriteByte 0uy
            | Some decimals -> w.WriteByte 1uy; w.WriteInt32LE decimals

            writeBool w display.ZeroFill

    match format.SpatialReferences, c.Type with
    | true, TGeometry _ ->
        match c.Srid with
        | None -> w.WriteByte 0uy
        | Some srid -> w.WriteByte 1uy; w.WriteUInt32LE srid
    | _ -> ()

let private decodeColumnDef (format: SnapshotFormat) (r: #IReader) : ColumnDef =
    let name = readStr r
    let columnType = decodeColumnType r
    let nullable = readBool r
    let defaultValue = match r.ReadByte() with 0uy -> None | _ -> Some(decodeColumnDefault r)
    let autoIncrement = readBool r
    let primaryKey = readBool r
    let unique = readBool r
    let generated =
        match r.ReadByte() with
        | 0uy -> None
        | 2uy -> Some(decodeExpr r, Stored)
        | _ -> Some(decodeExpr r, Virtual)
    let collation = readOptStr r
    let charset = readOptStr r
    let onUpdateCurrentTimestamp = readBool r
    let comment = if format.ColumnComments then readStr r else ""
    let numericDisplay =
        if format.NumericDisplays && r.ReadByte() <> 0uy then
            let width = if r.ReadByte() = 0uy then None else Some(r.ReadInt32LE())
            let decimals = if r.ReadByte() = 0uy then None else Some(r.ReadInt32LE())
            Some
                { Width = width
                  Decimals = decimals
                  ZeroFill = readBool r }
        else
            None
    let srid =
        match format.SpatialReferences, columnType with
        | true, TGeometry _ when r.ReadByte() <> 0uy -> Some(uint32 (r.ReadInt32LE()))
        | _ -> None

    { Name = name
      Type = columnType
      NumericDisplay = numericDisplay
      Nullable = nullable
      Default = defaultValue
      AutoIncrement = autoIncrement
      PrimaryKey = primaryKey
      Unique = unique
      Generated = generated
      Collation = collation
      Charset = charset
      OnUpdateCurrentTimestamp = onUpdateCurrentTimestamp
      Comment = comment
      ExpressionCollation = None
      Srid = srid }

// These tags are persisted in snapshots and WAL records. Keep existing bytes stable.
let private directIndexColumnPrefixes =
    [ Lowercase, "\u0000L:"
      Uppercase, "\u0000U:"
      Trimmed, "\u0000T:"
      Reversed, "\u0000R:"
      CharacterLength, "\u0000C:"
      ByteLength, "\u0000O:"
      BitLength, "\u0000B:"
      YearPart, "\u0000YEAR:"
      MonthPart, "\u0000MONTH:"
      DayPart, "\u0000DAY:"
      QuarterPart, "\u0000QUARTER:"
      DayOfYearPart, "\u0000DAYOFYEAR:"
      DayOfWeekPart, "\u0000DAYOFWEEK:"
      WeekdayPart, "\u0000WEEKDAY:"
      DateOnlyPart, "\u0000DATE:"
      FirstByte, "\u0000Q:"
      FirstCharacterCode, "\u0000K:"
      DecodedHex, "\u0000X:"
      EncodedHex, "\u0000Y:"
      Md5Digest, "\u0000M:"
      Sha1Digest, "\u0000P:"
      AbsoluteValue, "\u0000A:"
      IsNullResult, "\u0000J:"
      Signum, "\u0000G:"
      BitCounted, "\u0000q:"
      Checksum32, "\u0000r:"
      Floored, "\u0000F:"
      Ceiled, "\u0000H:"
      Rounded, "\u0000Z:"
      SquareRooted, "\u0000V:"
      Exponentiated, "\u0000W:"
      Sine, "\u0000e:"
      Cosine, "\u0000f:"
      Tangent, "\u0000g:"
      ArcSine, "\u0000h:"
      ArcCosine, "\u0000i:"
      ArcTangent, "\u0000j:"
      Cotangent, "\u0000k:"
      Degrees, "\u0000l:"
      Radians, "\u0000m:"
      Logarithm, "\u0000a:"
      NaturalLogarithm, "\u0000b:"
      BinaryLogarithm, "\u0000c:"
      DecimalLogarithm, "\u0000d:" ]
let private expressionIndexColumnPrefix = "\u0000E:"
let private descendingIndexColumnPrefix = "\u0000D:"
let private literalIndexColumnPrefix = "\u0000N:"
let private invisibleIndexNamePrefix = "\u0000I:"
let private spatialIndexNamePrefix = "\u0000S:"
let private lengthIndexColumnPrefix = "\u0001"

let private (|Prefixed|_|) (prefix: string) (value: string) =
    if value.StartsWith(prefix, StringComparison.Ordinal) then
        Some(value.Substring prefix.Length)
    else
        None

let private (|DirectIndexTransform|_|) value =
    directIndexColumnPrefixes
    |> List.tryPick (fun (transform, prefix) ->
        match value with
        | Prefixed prefix name -> Some(name, transform)
        | _ -> None)

// Tagged formats encode ordinary names too, so no identifier can be
// mistaken for an in-band key-part attribute after recovery.
let private encodeIndexColumn (format: SnapshotFormat) column =
    let encoded =
        match column.Transform, column.PrefixLength with
        | Some(Expression expression), _ ->
            let expressionBytes = Writer()
            encodeExpr expressionBytes expression
            expressionIndexColumnPrefix + Convert.ToBase64String(expressionBytes.ToArray())
        | Some transform, _ ->
            let prefix =
                directIndexColumnPrefixes
                |> List.tryPick (fun (candidate, prefix) ->
                    if candidate = transform then Some prefix else None)
                |> Option.defaultWith (fun () -> failwithf "Persistence: unsupported index transform %A" transform)

            prefix + column.Name
        | None, None when format.TaggedIndexColumns -> literalIndexColumnPrefix + column.Name
        | None, None -> column.Name
        | None, Some length -> sprintf "%s%d:%s" lengthIndexColumnPrefix length column.Name

    match column.Direction with
    | Asc -> encoded
    | Desc -> descendingIndexColumnPrefix + encoded

let private decodeIndexColumn (format: SnapshotFormat) (columnNames: Set<string>) (encodedValue: string) =
    let legacyLiteral = not format.TaggedIndexColumns && Set.contains encodedValue columnNames

    let direction, encoded =
        match encodedValue with
        | Prefixed descendingIndexColumnPrefix encoded -> Desc, encoded
        | _ -> Asc, encodedValue

    let column columnDirection name prefixLength transform =
        { Name = name
          PrefixLength = prefixLength
          Transform = transform
          Direction = columnDirection }

    if legacyLiteral then
        column Asc encodedValue None None
    else
        match encoded with
        | Prefixed literalIndexColumnPrefix name when format.TaggedIndexColumns -> column direction name None None
        | DirectIndexTransform(name, transform) -> column direction name None (Some transform)
        | Prefixed expressionIndexColumnPrefix expression ->
            try
                let expression = expression |> Convert.FromBase64String |> Reader |> decodeExpr
                column direction "" None (Some(Expression expression))
            with _ when not format.TaggedIndexColumns ->
                column Asc encodedValue None None
        | Prefixed lengthIndexColumnPrefix encoded ->
            match encoded.IndexOf(':') with
            | separator when separator > 0 ->
                match Int32.TryParse(encoded.Substring(0, separator)) with
                | true, length -> column direction (encoded.Substring(separator + 1)) (Some length) None
                | _ -> column direction (lengthIndexColumnPrefix + encoded) None None
            | _ -> column direction (lengthIndexColumnPrefix + encoded) None None
        | _ when format.TaggedIndexColumns -> failwith "Persistence: invalid tagged index column"
        | _ -> column direction encoded None None

let private encodeIndexDef (format: SnapshotFormat) (w: Writer) (ix: IndexDef) : unit =
    if format.TaggedIndexColumns then
        writeStr w ix.Name
        ix.KeyColumns |> List.map (encodeIndexColumn format) |> writeStrList w
        writeBool w ix.Unique
        writeBool w ix.Visible

        w.WriteByte(
            match ix.Kind with
            | BTree -> 0uy
            | FullTextIndex None -> 1uy
            | FullTextIndex(Some _) -> 3uy
            | SpatialIndex -> 2uy
        )

        match ix.Kind with
        | FullTextIndex(Some parser) -> writeStr w parser
        | _ -> ()
    else
        match ix.Kind with
        | FullTextIndex(Some _) -> invalidArg "format" "Named full-text parsers require tagged index definitions"
        | _ -> ()

        let encodedName = if ix.Kind = SpatialIndex then spatialIndexNamePrefix + ix.Name else ix.Name
        writeStr w (if ix.Visible then encodedName else invisibleIndexNamePrefix + encodedName)
        ix.KeyColumns |> List.map (encodeIndexColumn format) |> writeStrList w
        writeBool w ix.Unique
        writeBool w (ix.Kind.IsFullText)

    if format.GeneratedForeignKeyIndexes then writeBool w ix.GeneratedForForeignKey

let private decodeIndexDef (format: SnapshotFormat) (columnNames: Set<string>) (r: #IReader) : IndexDef =
    if format.TaggedIndexColumns then
        let name = readStr r
        let keyColumns = readStrList r |> List.map (decodeIndexColumn format columnNames)
        let unique = readBool r
        let visible = readBool r

        let kind =
            match r.ReadByte() with
            | 0uy -> BTree
            | 1uy -> FullTextIndex None
            | 2uy -> SpatialIndex
            | 3uy -> FullTextIndex(Some(readStr r))
            | _ -> failwith "Persistence: invalid index kind"

        { Name = name
          GeneratedForForeignKey = format.GeneratedForeignKeyIndexes && readBool r
          KeyColumns = keyColumns
          Unique = unique
          Visible = visible
          Kind = kind }
    else
        let encodedName = readStr r
        let visible, name =
            match encodedName with
            | Prefixed invisibleIndexNamePrefix name -> false, name
            | _ -> true, encodedName

        let kind, name =
            match name with
            | Prefixed spatialIndexNamePrefix name -> SpatialIndex, name
            | _ -> BTree, name

        { Name = name
          GeneratedForForeignKey = false
          KeyColumns = readStrList r |> List.map (decodeIndexColumn format columnNames)
          Unique = readBool r
          Visible = visible
          Kind = (if readBool r then FullTextIndex None else kind) }

// Qualifiers reuse the legacy table-name field so older snapshots remain readable.
let private qualifiedForeignKeyPrefix = "\u0000Q:"

let private encodeForeignKeyTarget (fk: ForeignKeyDef) =
    match fk.RefDatabase with
    | Some database -> qualifiedForeignKeyPrefix + database + "\u0000" + fk.RefTable
    | None -> fk.RefTable

let private decodeForeignKeyTarget (encoded: string) =
    if encoded.StartsWith(qualifiedForeignKeyPrefix, StringComparison.Ordinal) then
        let qualified = encoded.Substring qualifiedForeignKeyPrefix.Length

        match qualified.IndexOf '\u0000' with
        | separator when separator >= 0 -> Some(qualified.Substring(0, separator)), qualified.Substring(separator + 1)
        | _ -> None, encoded
    else
        None, encoded

let private encodeForeignKeyDef (w: Writer) (fk: ForeignKeyDef) : unit =
    writeStr w fk.Name
    writeStrList w fk.Columns
    writeStr w (encodeForeignKeyTarget fk)
    writeStrList w fk.RefColumns
    writeOptStr w fk.OnDelete
    writeOptStr w fk.OnUpdate

let private decodeForeignKeyDef (r: #IReader) : ForeignKeyDef =
    let name = readStr r
    let columns = readStrList r
    let refDatabase, refTable = readStr r |> decodeForeignKeyTarget

    { Name = name
      Columns = columns
      RefDatabase = refDatabase
      RefTable = refTable
      RefColumns = readStrList r
      OnDelete = readOptStr r
      OnUpdate = readOptStr r }

// Commit events persist only DDL statement shapes; other statements fail loudly.

let private encodeColumnPosition (w: Writer) (p: ColumnPosition) : unit =
    match p with
    | PositionDefault -> w.WriteByte 0x01uy
    | PositionFirst -> w.WriteByte 0x02uy
    | PositionAfter column -> w.WriteByte 0x03uy; writeStr w column

let private decodeColumnPosition (r: #IReader) : ColumnPosition =
    match r.ReadByte() with
    | 0x01uy -> PositionDefault
    | 0x02uy -> PositionFirst
    | _ -> PositionAfter(readStr r)

/// Engine requests are validated before publication; stored partitions use InnoDB.
let private encodePartitionDefinitions (format: SnapshotFormat) (w: Writer) (definitions: HashPartitionDefinition list) =
    w.WriteInt32LE definitions.Length
    for definition in definitions do
        writeStr w definition.Name
        if format.PartitionComments then writeStr w definition.Comment
        if format.PartitionHints then
            w.WriteInt64LE definition.MaxRows
            w.WriteInt64LE definition.MinRows
            w.WriteInt32LE(definition.NodeGroup |> Option.map int |> Option.defaultValue -1)
        if format.PartitionTablespaces then writeOptStr w definition.Tablespace

let private decodePartitionDefinitions (format: SnapshotFormat) (r: #IReader) =
    List.init (r.ReadInt32LE()) (fun _ ->
        { Name = readStr r
          Comment = if format.PartitionComments then readStr r else ""
          RequestedEngines = []
          MaxRows = if format.PartitionHints then r.ReadInt64LE() else 0L
          MinRows = if format.PartitionHints then r.ReadInt64LE() else 0L
          NodeGroup =
              if format.PartitionHints then
                  let group = r.ReadInt32LE()
                  if group < 0 then None else Some(uint16 group)
              else None
          Tablespace = if format.PartitionTablespaces then readOptStr r else None })

let private encodePartitioning (format: SnapshotFormat) (w: Writer) (partitioning: HashPartitioning option) : unit =
    match partitioning with
    | None -> w.WriteByte 0uy
    | Some value ->
        w.WriteByte 1uy
        encodeExpr w value.Expression
        w.WriteInt32LE(int32 value.Count)
        writeBool w value.Linear
        if format.PartitionNames then
            writeBool w value.Definitions.IsSome
            value.Definitions |> Option.iter (encodePartitionDefinitions format w)

let private decodePartitioning (format: SnapshotFormat) (r: #IReader) : HashPartitioning option =
    if r.ReadByte() = 0uy then
        None
    else
        Some
            { Expression = decodeExpr r
              Count = uint32 (r.ReadInt32LE())
              Linear = readBool r
              Definitions = if format.PartitionNames && readBool r then Some(decodePartitionDefinitions format r) else None }

let private encodeAlterAction (format: SnapshotFormat) (w: Writer) (a: AlterAction) : unit =
    match a with
    | AddColumn(c, position) -> w.WriteByte 0x01uy; encodeColumnDef format w c; encodeColumnPosition w position
    | DropColumn name -> w.WriteByte 0x02uy; writeStr w name
    | ModifyColumn(c, position) -> w.WriteByte 0x03uy; encodeColumnDef format w c; encodeColumnPosition w position
    | ChangeColumn(oldName, c, position) -> w.WriteByte 0x04uy; writeStr w oldName; encodeColumnDef format w c; encodeColumnPosition w position
    | RenameTo name -> w.WriteByte 0x05uy; writeStr w name
    | RenameColumnTo(oldName, newName) -> w.WriteByte 0x06uy; writeStr w oldName; writeStr w newName
    | AddIndex ix -> w.WriteByte 0x07uy; encodeIndexDef format w ix
    | DropIndexAction name -> w.WriteByte 0x08uy; writeStr w name
    | AddForeignKey fk -> w.WriteByte 0x09uy; encodeForeignKeyDef w fk
    | DropForeignKey name -> w.WriteByte 0x0Auy; writeStr w name
    | AddPrimaryKey columns -> w.WriteByte 0x0Buy; columns |> List.map (encodeIndexColumn format) |> writeStrList w
    | SetAutoIncrement value -> w.WriteByte 0x0Cuy; w.WriteInt64LE value
    | SetDefault(column, value) ->
        w.WriteByte 0x0Duy
        writeStr w column

        match value with
        | None -> w.WriteByte 0uy
        | Some defaultValue ->
            w.WriteByte 1uy
            encodeColumnDefault w defaultValue
    | RenameIndex(oldName, newName) -> w.WriteByte 0x0Euy; writeStr w oldName; writeStr w newName
    | ConvertCharset(charset, collation) -> w.WriteByte 0x0Fuy; writeStr w charset; writeOptStr w collation
    | SetTableComment comment when format.TableComments -> w.WriteByte 0x10uy; writeStr w comment
    | DropPrimaryKey -> w.WriteByte 0x11uy
    | SetIndexVisibility(name, visible) -> w.WriteByte 0x12uy; writeStr w name; writeBool w visible
    | AddHashPartitions count when format.Partitions -> w.WriteByte 0x13uy; w.WriteInt32LE(int32 count)
    | CoalesceHashPartitions count when format.Partitions -> w.WriteByte 0x14uy; w.WriteInt32LE(int32 count)
    | SetAlterAlgorithm AlgorithmCopy -> w.WriteByte 0x15uy
    | AddNamedHashPartitions definitions when format.PartitionNames -> w.WriteByte 0x17uy; encodePartitionDefinitions format w definitions
    | ReorganizeHashPartitions replacement when format.PartitionNames ->
        w.WriteByte 0x16uy
        writeBool w replacement.IsSome
        replacement |> Option.iter (fun (selected, definitions) -> writeStrList w selected; encodePartitionDefinitions format w definitions)
    | AddUnnamedForeignKey _
    | AddCheck _
    | DropCheck _
    | SetCheckEnforced _
    | DropPartitions _
    | TruncatePartitions _
    | SetEngine _
    | SetAlterAlgorithm _
    | SetAlterLock _
    | SetRowFormat _
    | SetTableComment _ -> failwith "Persistence: unsupported ALTER action reached a SchemaChanged event"
    | AddHashPartitions _
    | AddNamedHashPartitions _
    | ReorganizeHashPartitions _
    | CoalesceHashPartitions _ -> failwith "Persistence: partition ALTER action requires the current WAL format"

let private decodeAlterAction (format: SnapshotFormat) (columnNames: Set<string>) (r: #IReader) : AlterAction =
    match r.ReadByte() with
    | 0x01uy -> AddColumn(decodeColumnDef format r, decodeColumnPosition r)
    | 0x02uy -> DropColumn(readStr r)
    | 0x03uy -> ModifyColumn(decodeColumnDef format r, decodeColumnPosition r)
    | 0x04uy -> ChangeColumn(readStr r, decodeColumnDef format r, decodeColumnPosition r)
    | 0x05uy -> RenameTo(readStr r)
    | 0x06uy -> RenameColumnTo(readStr r, readStr r)
    | 0x07uy -> AddIndex(decodeIndexDef format columnNames r)
    | 0x08uy -> DropIndexAction(readStr r)
    | 0x09uy -> AddForeignKey(decodeForeignKeyDef r)
    | 0x0Auy -> DropForeignKey(readStr r)
    | 0x0Cuy -> SetAutoIncrement(r.ReadInt64LE())
    | 0x0Duy ->
        let column = readStr r
        let value = if r.ReadByte() = 0uy then None else Some(decodeColumnDefault r)
        SetDefault(column, value)
    | 0x0Euy -> RenameIndex(readStr r, readStr r)
    | 0x0Fuy -> ConvertCharset(readStr r, readOptStr r)
    | 0x10uy when format.TableComments -> SetTableComment(readStr r)
    | 0x11uy -> DropPrimaryKey
    | 0x12uy -> SetIndexVisibility(readStr r, readBool r)
    | 0x13uy when format.Partitions -> AddHashPartitions(uint32 (r.ReadInt32LE()))
    | 0x14uy when format.Partitions -> CoalesceHashPartitions(uint32 (r.ReadInt32LE()))
    | 0x15uy -> SetAlterAlgorithm AlgorithmCopy
    | 0x17uy when format.PartitionNames -> AddNamedHashPartitions(decodePartitionDefinitions format r)
    | 0x16uy when format.PartitionNames ->
        ReorganizeHashPartitions(if readBool r then Some(readStrList r, decodePartitionDefinitions format r) else None)
    | _ -> AddPrimaryKey(readStrList r |> List.map (decodeIndexColumn format columnNames))

let private encodeStatement (format: SnapshotFormat) (w: Writer) (s: Statement) : unit =
    match s with
    | CreateDatabase(name, ifNotExists, options, _) when options = DatabaseCharacterOptions.Empty ->
        w.WriteByte 0x01uy; writeStr w name; writeBool w ifNotExists
    | DropDatabase(name, ifExists) -> w.WriteByte 0x02uy; writeStr w name; writeBool w ifExists
    | CreateTable table ->
        w.WriteByte 0x03uy
        writeStr w table.Name
        w.WriteInt32LE(List.length table.Columns)
        List.iter (encodeColumnDef format w) table.Columns
        w.WriteInt32LE(List.length table.Indexes)
        List.iter (encodeIndexDef format w) table.Indexes
        w.WriteInt32LE(List.length table.ForeignKeys)
        List.iter (encodeForeignKeyDef w) table.ForeignKeys
        writeBool w table.IfNotExists
        writeOptStr w table.Charset
        writeOptStr w table.Collation
        writeOptStr w (table.AutoIncrementSeed |> Option.map string)
        writeOptStr w table.Comment
        if format.Partitions then encodePartitioning format w table.Partitioning
    | DropTable(names, ifExists) -> w.WriteByte 0x04uy; writeStrList w names; writeBool w ifExists
    | AlterTable(table, actions) ->
        w.WriteByte 0x05uy
        writeStr w table
        w.WriteInt32LE(List.length actions)
        List.iter (encodeAlterAction format w) actions
    | RenameTable pairs ->
        w.WriteByte 0x06uy
        w.WriteInt32LE(List.length pairs)
        List.iter (fun (a, b) -> writeStr w a; writeStr w b) pairs
    | Truncate table -> w.WriteByte 0x09uy; writeStr w table
    // Tags 0x07/0x08 (`CreateIndex`/`DropIndexStmt`) are retired: the executor
    // routes both through `alterTable`, so they reach the WAL as
    // `AlterTable [AddIndex ...]`/`[DropIndexAction ...]` — byte-identical
    // payloads via `encodeAlterAction`. A second spelling of one event only
    // rots, and no WAL ever carried these.
    | other -> failwithf "Persistence: %A isn't a DDL statement SchemaChanged should ever carry" other

let private decodeStatement (format: SnapshotFormat) (columnsForTable: string -> Set<string>) (r: #IReader) : Statement =
    match r.ReadByte() with
    | 0x01uy -> CreateDatabase(readStr r, readBool r, DatabaseCharacterOptions.Empty, [])
    | 0x02uy -> DropDatabase(readStr r, readBool r)
    | 0x03uy ->
        let name = readStr r
        let columns = List.init (r.ReadInt32LE()) (fun _ -> decodeColumnDef format r)
        let columnNames = columns |> List.map _.Name |> Set.ofList
        let indexes = List.init (r.ReadInt32LE()) (fun _ -> decodeIndexDef format columnNames r)
        let fks = List.init (r.ReadInt32LE()) (fun _ -> decodeForeignKeyDef r)
        let ifNotExists = readBool r
        let tableCharset = readOptStr r
        let tableCollation = readOptStr r
        let autoIncrementSeed = readOptStr r |> Option.map int64
        let tableComment = if format.TableComments then readOptStr r else None
        let partitioning = if format.Partitions then decodePartitioning format r else None
        CreateTable
            { Name = name
              Columns = columns
              Indexes = indexes
              ForeignKeys = fks
              Checks = []
              IfNotExists = ifNotExists
              RequestedEngine = None
              Charset = tableCharset
              Collation = tableCollation
              AutoIncrementSeed = autoIncrementSeed
              Comment = tableComment
              DataDirectory = None
              IndexDirectory = None
              Partitioning = partitioning
              Deprecations = [] }
    | 0x04uy -> DropTable(readStrList r, readBool r)
    | 0x05uy ->
        let table = readStr r
        let mutable columnNames = columnsForTable table

        let removeColumn name =
            columnNames
            |> Set.filter (fun existing -> not (String.Equals(existing, name, StringComparison.OrdinalIgnoreCase)))

        let actions =
            [ for _ in 1 .. r.ReadInt32LE() do
                  let action = decodeAlterAction format columnNames r

                  columnNames <-
                      match action with
                      | AddColumn(column, _) -> Set.add column.Name columnNames
                      | DropColumn name -> removeColumn name
                      | ChangeColumn(oldName, column, _) -> removeColumn oldName |> Set.add column.Name
                      | RenameColumnTo(oldName, newName) -> removeColumn oldName |> Set.add newName
                      | _ -> columnNames

                  yield action ]

        AlterTable(table, actions)
    | 0x06uy -> RenameTable(List.init (r.ReadInt32LE()) (fun _ -> readStr r, readStr r))
    | 0x09uy -> Truncate(readStr r)
    // 0x07/0x08 are retired — see `encodeStatement`.
    | tag -> failwithf "Persistence: unknown Statement tag 0x%02x in WAL/snapshot" tag

let private KindRowsInserted = 0x01uy
let private KindRowsUpdated = 0x02uy
let private KindRowsDeleted = 0x03uy
let private KindSchemaChanged = 0x04uy
let private KindTransactionCommitted = 0x05uy
let private KindSchemaChangedAt = 0x06uy
let private KindSchemaChangedV2 = 0x07uy
let private KindSchemaChangedAtV2 = 0x08uy
let private KindSchemaChangedV3 = 0x09uy
let private KindSchemaChangedAtV3 = 0x0Auy
let private KindSchemaChangedV4 = 0x0Buy
let private KindSchemaChangedAtV4 = 0x0Cuy
let private KindSchemaChangedV5 = 0x0Duy
let private KindSchemaChangedAtV5 = 0x0Euy
let private KindXaPrepared = 0x0Fuy
let private KindXaCommitted = 0x10uy
let private KindXaRolledBack = 0x11uy
let private KindAutoIncrementAdvanced = 0x12uy
let private KindSchemaChangedV6 = 0x13uy
let private KindSchemaChangedAtV6 = 0x14uy
let private KindSchemaChangedV7 = 0x15uy
let private KindSchemaChangedAtV7 = 0x16uy
let private KindRowsUpdatedById = 0x17uy
let private KindRowsDeletedById = 0x18uy
let private KindXaPreparedWithLocks = 0x19uy
let private KindWithNgramTokenSize = 0x1Auy
[<Literal>]
let private KindWithStopwordFiltering = 0x1Buy
let private KindWithFullTextStopwords = 0x1Cuy
let private KindWithFullTextStopwordSettings = 0x1Duy
let private KindWithFullTextWordLengths = 0x1Euy
let private KindSchemaChangedV8 = 0x1Fuy
let private KindSchemaChangedAtV8 = 0x20uy
let private KindSchemaChangedV9 = 0x21uy
let private KindSchemaChangedAtV9 = 0x22uy
let private KindSchemaChangedV10 = 0x23uy
let private KindSchemaChangedAtV10 = 0x24uy
let private KindSchemaChangedV11 = 0x25uy
let private KindSchemaChangedAtV11 = 0x26uy
let private KindSchemaChangedV12 = 0x27uy
let private KindSchemaChangedAtV12 = 0x28uy
let private KindSchemaChangedV13 = 0x29uy
let private KindSchemaChangedAtV13 = 0x2Auy
let private KindWithDdlAllowInvalidDates = 0x2Buy
let private KindTableStatisticsRefreshed = 0x2Cuy
let private KindTableStatisticsRefreshedWithCardinality = 0x2Duy
let private KindFullTextPostingsFlushed = 0x2Euy
let private KindFullTextCacheSynced = 0x2Fuy

let private encodeWordLengths (w: Writer) (lengths: StorageOptions.WordLengths) =
    if not (StorageOptions.validWordLengths lengths) then invalidArg "lengths" "Invalid full-text word lengths"
    w.WriteByte(byte lengths.Minimum)
    w.WriteByte(byte lengths.Maximum)

let private decodeWordLengths (r: #IReader) =
    let lengths: StorageOptions.WordLengths = { Minimum = int (r.ReadByte()); Maximum = int (r.ReadByte()) }
    if not (StorageOptions.validWordLengths lengths) then failwith "Persistence: invalid full-text word lengths"
    lengths

let private encodeXid (w: Writer) (xid: Xa.Xid) =
    w.WriteUInt32LE xid.FormatId
    w.WriteInt32LE xid.GlobalId.Length
    w.WriteBytes(List.toArray xid.GlobalId)
    w.WriteInt32LE xid.BranchQualifier.Length
    w.WriteBytes(List.toArray xid.BranchQualifier)

let private decodeXid (r: #IReader) : Xa.Xid =
    let formatId = uint32 (r.ReadInt32LE())
    let globalLength = r.ReadInt32LE()

    if globalLength < 0 || globalLength > 64 then
        failwith "Persistence: invalid XA global identifier length"

    let globalId = r.ReadBytes globalLength |> List.ofArray
    let branchLength = r.ReadInt32LE()

    if branchLength < 0 || branchLength > 64 then
        failwith "Persistence: invalid XA branch identifier length"

    { GlobalId = globalId
      BranchQualifier = r.ReadBytes branchLength |> List.ofArray
      FormatId = formatId }

let private encodeTransactionLockClaim (w: Writer) = function
    | SharedRowLock(database, table, rowId) ->
        w.WriteByte 0x01uy
        writeStr w database
        writeStr w table
        w.WriteInt32LE(RowId.value rowId)
    | ExclusiveRowLock(database, table, rowId) ->
        w.WriteByte 0x02uy
        writeStr w database
        writeStr w table
        w.WriteInt32LE(RowId.value rowId)
    | ExclusiveKeyLock(database, table, key) ->
        w.WriteByte 0x03uy
        writeStr w database
        writeStr w table
        writeStr w key

let private decodeTransactionLockClaim (r: #IReader) =
    match r.ReadByte() with
    | 0x01uy -> SharedRowLock(readStr r, readStr r, RowId.create (r.ReadInt32LE()))
    | 0x02uy -> ExclusiveRowLock(readStr r, readStr r, RowId.create (r.ReadInt32LE()))
    | 0x03uy -> ExclusiveKeyLock(readStr r, readStr r, readStr r)
    | tag -> failwithf "Persistence: unknown XA transaction-lock claim 0x%02x" tag

let private encodeTransactionLockClaims (w: Writer) claims =
    w.WriteInt32LE(List.length claims)
    claims |> List.iter (encodeTransactionLockClaim w)

let private decodeTransactionLockClaims (r: #IReader) =
    List.init (r.ReadInt32LE()) (fun _ -> decodeTransactionLockClaim r)

let private encodeRowBin (w: Writer) (row: Value[]) : unit =
    w.WriteInt32LE row.Length

    for v in row do
        encodeValue w v

let private decodeRowBin (r: #IReader) : Value[] =
    Array.init (r.ReadInt32LE()) (fun _ -> decodeValue r)

let private encodeStopwordPolicy (w: Writer) = function
    | FullText.StopwordPolicy.BuiltIn -> w.WriteByte 0uy
    | FullText.StopwordPolicy.Disabled -> w.WriteByte 1uy
    | FullText.StopwordPolicy.Custom words ->
        let collation, words = FullText.customStopwordContents words
        w.WriteByte 2uy
        writeStr w collation
        writeStrList w words

let private decodeStopwordPolicy (r: #IReader) =
    match r.ReadByte() with
    | 0uy -> FullText.StopwordPolicy.BuiltIn
    | 1uy -> FullText.StopwordPolicy.Disabled
    | 2uy ->
        let name = readStr r
        let collation =
            Collation.tryFind name
            |> Option.defaultWith (fun () -> failwith "Persistence: invalid stopword source collation")
        readStrList r |> FullText.customStopwords collation
    | _ -> failwith "Persistence: invalid full-text stopword policy"

let rec private encodeEvent (w: Writer) (event: CommitEvent) : unit =
    match event with
    | WithDdlAllowInvalidDates(enabled, event) ->
        w.WriteByte KindWithDdlAllowInvalidDates
        writeBool w enabled
        encodeEvent w event
    | WithFullTextStopwordSettings(settings, event) ->
        w.WriteByte KindWithFullTextStopwordSettings
        writeOptStr w settings.Source
        encodeStopwordPolicy w settings.Policy
        encodeEvent w event
    | WithFullTextStopwords(database, table, policies, event) ->
        w.WriteByte KindWithFullTextStopwords
        writeStr w database
        writeStr w table
        w.WriteInt32LE policies.Length
        for name, policy in policies do
            writeStr w name
            encodeStopwordPolicy w policy
        encodeEvent w event
    | WithStopwordFiltering(enabled, event) ->
        w.WriteByte KindWithStopwordFiltering
        writeBool w enabled
        encodeEvent w event
    | WithFullTextWordLengths(lengths, event) ->
        w.WriteByte KindWithFullTextWordLengths
        encodeWordLengths w lengths
        encodeEvent w event
    | WithNgramTokenSize(size, event) ->
        if size < 1 || size > 10 then invalidArg "size" "Invalid WAL ngram token size"
        w.WriteByte KindWithNgramTokenSize
        w.WriteByte(byte size)
        encodeEvent w event
    | RowsInserted(db, table, rows) ->
        w.WriteByte KindRowsInserted
        w.WriteLenEncString db
        w.WriteLenEncString table
        w.WriteInt32LE (List.length rows)

        for row in rows do
            encodeRowBin w row
    | RowsUpdated(db, table, changes) ->
        w.WriteByte KindRowsUpdated
        w.WriteLenEncString db
        w.WriteLenEncString table
        w.WriteInt32LE (List.length changes)

        for before, after in changes do
            encodeRowBin w before
            encodeRowBin w after
    | RowsDeleted(db, table, rows) ->
        w.WriteByte KindRowsDeleted
        w.WriteLenEncString db
        w.WriteLenEncString table
        w.WriteInt32LE (List.length rows)

        for row in rows do
            encodeRowBin w row
    | RowsUpdatedById(db, table, changes) ->
        w.WriteByte KindRowsUpdatedById
        w.WriteLenEncString db
        w.WriteLenEncString table
        w.WriteInt32LE changes.Length

        for change in changes do
            w.WriteInt32LE(RowId.value change.RowId)
            encodeRowBin w change.Before
            encodeRowBin w change.After
    | RowsDeletedById(db, table, rows) ->
        w.WriteByte KindRowsDeletedById
        w.WriteLenEncString db
        w.WriteLenEncString table
        w.WriteInt32LE rows.Length

        for removed in rows do
            w.WriteInt32LE(RowId.value removed.RowId)
            encodeRowBin w removed.Row
    | AutoIncrementAdvanced(db, table, nextId) ->
        w.WriteByte KindAutoIncrementAdvanced
        w.WriteLenEncString db
        w.WriteLenEncString table
        w.WriteInt64LE nextId
    | TableStatisticsRefreshed(db, table, statistics) ->
        w.WriteByte KindTableStatisticsRefreshedWithCardinality
        writeStr w db
        writeStr w table
        w.WriteInt32LE statistics.RowEstimate
        w.WriteInt64LE statistics.RefreshedAt.Ticks
        encodeIndexCardinality w statistics.IndexCardinality
    | FullTextPostingsFlushed(db, table) ->
        w.WriteByte KindFullTextPostingsFlushed
        writeStr w db
        writeStr w table
    | FullTextCacheSynced(db, table) ->
        w.WriteByte KindFullTextCacheSynced
        writeStr w db
        writeStr w table
    | SchemaChanged(db, stmt) ->
        w.WriteByte KindSchemaChangedV13
        w.WriteLenEncString db
        encodeStatement currentSnapshotFormat w stmt
    | SchemaChangedAt(db, stmt, createTime) ->
        w.WriteByte KindSchemaChangedAtV13
        w.WriteLenEncString db
        encodeStatement currentSnapshotFormat w stmt
        w.WriteInt64LE createTime.Ticks
    | TransactionCommitted events ->
        w.WriteByte KindTransactionCommitted
        w.WriteInt32LE (List.length events)

        for e in events do
            encodeEvent w e
    | XaPrepared(xid, validateWholeSnapshot, lockClaims, events) ->
        w.WriteByte KindXaPreparedWithLocks
        encodeXid w xid
        writeBool w validateWholeSnapshot
        encodeTransactionLockClaims w lockClaims
        w.WriteInt32LE events.Length

        for event in events do
            encodeEvent w event
    | XaCommitted(xid, events) ->
        w.WriteByte KindXaCommitted
        encodeXid w xid
        w.WriteInt32LE events.Length

        for event in events do
            encodeEvent w event
    | XaRolledBack xid ->
        w.WriteByte KindXaRolledBack
        encodeXid w xid

let rec private decodeEventAt
    (columnsForTable: string -> string -> Set<string>)
    (legacyFormat: SnapshotFormat)
    (v3Format: SnapshotFormat)
    (depth: int)
    (r: #IReader)
    : CommitEvent =
    if depth > maxDecodeDepth then
        failwith "Persistence: transaction nesting exceeds the decode limit"

    let str () = r.ReadLenEncString() |> Option.defaultValue ""

    match r.ReadByte() with
    | k when k = KindWithDdlAllowInvalidDates ->
        let enabled = readBool r
        WithDdlAllowInvalidDates(enabled, decodeEventAt columnsForTable legacyFormat v3Format (depth + 1) r)
    | k when k = KindWithFullTextStopwordSettings ->
        let source = readOptStr r
        let policy = decodeStopwordPolicy r
        WithFullTextStopwordSettings({ Source = source; Policy = policy }, decodeEventAt columnsForTable legacyFormat v3Format (depth + 1) r)
    | k when k = KindWithFullTextStopwords ->
        let database, table = readStr r, readStr r
        let policies = List.init (r.ReadInt32LE()) (fun _ -> readStr r, decodeStopwordPolicy r)
        WithFullTextStopwords(database, table, policies, decodeEventAt columnsForTable legacyFormat v3Format (depth + 1) r)
    | k when k = KindWithStopwordFiltering ->
        let enabled = readBool r
        WithStopwordFiltering(enabled, decodeEventAt columnsForTable legacyFormat v3Format (depth + 1) r)
    | k when k = KindWithFullTextWordLengths ->
        let lengths = decodeWordLengths r
        WithFullTextWordLengths(lengths, decodeEventAt columnsForTable legacyFormat v3Format (depth + 1) r)
    | k when k = KindWithNgramTokenSize ->
        let size = int (r.ReadByte())
        if size < 1 || size > 10 then failwith "Persistence: invalid WAL ngram token size"
        WithNgramTokenSize(size, decodeEventAt columnsForTable legacyFormat v3Format (depth + 1) r)
    | k when k = KindRowsInserted ->
        let db = str ()
        let table = str ()
        let rows = List.init (r.ReadInt32LE()) (fun _ -> decodeRowBin r)
        RowsInserted(db, table, rows)
    | k when k = KindRowsUpdated ->
        let db = str ()
        let table = str ()
        let changes = List.init (r.ReadInt32LE()) (fun _ -> decodeRowBin r, decodeRowBin r)
        RowsUpdated(db, table, changes)
    | k when k = KindRowsDeleted ->
        let db = str ()
        let table = str ()
        let rows = List.init (r.ReadInt32LE()) (fun _ -> decodeRowBin r)
        RowsDeleted(db, table, rows)
    | k when k = KindRowsUpdatedById ->
        let db = str ()
        let table = str ()

        let changes =
            List.init
                (r.ReadInt32LE())
                (fun _ ->
                    { RowId = RowId.create (r.ReadInt32LE())
                      Before = decodeRowBin r
                      After = decodeRowBin r })

        RowsUpdatedById(db, table, changes)
    | k when k = KindRowsDeletedById ->
        let db = str ()
        let table = str ()

        let rows =
            List.init
                (r.ReadInt32LE())
                (fun _ ->
                    { RowId = RowId.create (r.ReadInt32LE())
                      Row = decodeRowBin r })

        RowsDeletedById(db, table, rows)
    | k when k = KindAutoIncrementAdvanced ->
        AutoIncrementAdvanced(str (), str (), r.ReadInt64LE())
    | k when k = KindTableStatisticsRefreshed ->
        TableStatisticsRefreshed(
            str (),
            str (),
            { RowEstimate = r.ReadInt32LE()
              RefreshedAt = DateTime(r.ReadInt64LE(), DateTimeKind.Utc)
              IndexCardinality = Map.empty }
        )
    | k when k = KindTableStatisticsRefreshedWithCardinality ->
        TableStatisticsRefreshed(
            str (),
            str (),
            { RowEstimate = r.ReadInt32LE()
              RefreshedAt = DateTime(r.ReadInt64LE(), DateTimeKind.Utc)
              IndexCardinality = decodeIndexCardinality r }
        )
    | k when k = KindFullTextPostingsFlushed -> FullTextPostingsFlushed(str (), str ())
    | k when k = KindFullTextCacheSynced -> FullTextCacheSynced(str (), str ())
    | k when k = KindSchemaChanged ->
        let db = str ()
        SchemaChanged(db, decodeStatement legacyFormat (columnsForTable db) r)
    | k when k = KindTransactionCommitted ->
        TransactionCommitted(List.init (r.ReadInt32LE()) (fun _ -> decodeEventAt columnsForTable legacyFormat v3Format (depth + 1) r))
    | k when k = KindSchemaChangedAt ->
        let db = str ()
        SchemaChangedAt(db, decodeStatement legacyFormat (columnsForTable db) r, DateTime(r.ReadInt64LE()))
    | k when k = KindSchemaChangedV2 ->
        let db = str ()
        SchemaChanged(db, decodeStatement columnCommentSnapshotFormat (columnsForTable db) r)
    | k when k = KindSchemaChangedAtV2 ->
        let db = str ()
        SchemaChangedAt(db, decodeStatement columnCommentSnapshotFormat (columnsForTable db) r, DateTime(r.ReadInt64LE()))
    | k when k = KindSchemaChangedV3 ->
        let db = str ()
        SchemaChanged(db, decodeStatement v3Format (columnsForTable db) r)
    | k when k = KindSchemaChangedAtV3 ->
        let db = str ()
        SchemaChangedAt(db, decodeStatement v3Format (columnsForTable db) r, DateTime(r.ReadInt64LE()))
    | k when k = KindSchemaChangedV4 ->
        let db = str ()
        SchemaChanged(db, decodeStatement numericDisplaySnapshotFormat (columnsForTable db) r)
    | k when k = KindSchemaChangedAtV4 ->
        let db = str ()
        SchemaChangedAt(db, decodeStatement numericDisplaySnapshotFormat (columnsForTable db) r, DateTime(r.ReadInt64LE()))
    | k when k = KindSchemaChangedV5 ->
        let db = str ()
        SchemaChanged(db, decodeStatement proxyPrivilegeSnapshotFormat (columnsForTable db) r)
    | k when k = KindSchemaChangedAtV5 ->
        let db = str ()
        SchemaChangedAt(db, decodeStatement proxyPrivilegeSnapshotFormat (columnsForTable db) r, DateTime(r.ReadInt64LE()))
    | k when k = KindSchemaChangedV6 ->
        let db = str ()
        SchemaChanged(db, decodeStatement preparedXaSnapshotFormat (columnsForTable db) r)
    | k when k = KindSchemaChangedAtV6 ->
        let db = str ()
        SchemaChangedAt(db, decodeStatement preparedXaSnapshotFormat (columnsForTable db) r, DateTime(r.ReadInt64LE()))
    | k when k = KindSchemaChangedV7 ->
        let db = str ()
        SchemaChanged(db, decodeStatement fullTextStopwordSourceSnapshotFormat (columnsForTable db) r)
    | k when k = KindSchemaChangedAtV7 ->
        let db = str ()
        SchemaChangedAt(db, decodeStatement fullTextStopwordSourceSnapshotFormat (columnsForTable db) r, DateTime(r.ReadInt64LE()))
    | k when k = KindSchemaChangedV8 || k = KindSchemaChangedV9 ->
        let db = str ()
        SchemaChanged(db, decodeStatement namedPartitionSnapshotFormat (columnsForTable db) r)
    | k when k = KindSchemaChangedAtV8 || k = KindSchemaChangedAtV9 ->
        let db = str ()
        SchemaChangedAt(db, decodeStatement namedPartitionSnapshotFormat (columnsForTable db) r, DateTime(r.ReadInt64LE()))
    | k when k = KindSchemaChangedV10 ->
        let db = str ()
        SchemaChanged(db, decodeStatement partitionCommentSnapshotFormat (columnsForTable db) r)
    | k when k = KindSchemaChangedAtV10 ->
        let db = str ()
        SchemaChangedAt(db, decodeStatement partitionCommentSnapshotFormat (columnsForTable db) r, DateTime(r.ReadInt64LE()))
    | k when k = KindSchemaChangedV11 ->
        let db = str ()
        SchemaChanged(db, decodeStatement partitionHintSnapshotFormat (columnsForTable db) r)
    | k when k = KindSchemaChangedAtV11 ->
        let db = str ()
        SchemaChangedAt(db, decodeStatement partitionHintSnapshotFormat (columnsForTable db) r, DateTime(r.ReadInt64LE()))
    | k when k = KindSchemaChangedV12 ->
        let db = str ()
        SchemaChanged(db, decodeStatement partitionTablespaceSnapshotFormat (columnsForTable db) r)
    | k when k = KindSchemaChangedAtV12 ->
        let db = str ()
        SchemaChangedAt(db, decodeStatement partitionTablespaceSnapshotFormat (columnsForTable db) r, DateTime(r.ReadInt64LE()))
    | k when k = KindSchemaChangedV13 ->
        let db = str ()
        SchemaChanged(db, decodeStatement currentSnapshotFormat (columnsForTable db) r)
    | k when k = KindSchemaChangedAtV13 ->
        let db = str ()
        SchemaChangedAt(db, decodeStatement currentSnapshotFormat (columnsForTable db) r, DateTime(r.ReadInt64LE()))
    | k when k = KindXaPrepared ->
        let xid = decodeXid r
        let validateWholeSnapshot = readBool r
        let events = List.init (r.ReadInt32LE()) (fun _ -> decodeEventAt columnsForTable legacyFormat v3Format (depth + 1) r)
        XaPrepared(xid, validateWholeSnapshot, [], events)
    | k when k = KindXaPreparedWithLocks ->
        let xid = decodeXid r
        let validateWholeSnapshot = readBool r
        let lockClaims = decodeTransactionLockClaims r
        let events = List.init (r.ReadInt32LE()) (fun _ -> decodeEventAt columnsForTable legacyFormat v3Format (depth + 1) r)
        XaPrepared(xid, validateWholeSnapshot, lockClaims, events)
    | k when k = KindXaCommitted ->
        let xid = decodeXid r
        XaCommitted(xid, List.init (r.ReadInt32LE()) (fun _ -> decodeEventAt columnsForTable legacyFormat v3Format (depth + 1) r))
    | k when k = KindXaRolledBack ->
        XaRolledBack(decodeXid r)
    | tag -> failwithf "Persistence: unknown WAL event kind 0x%02x" tag

let private columnsInCatalog (catalog: Catalog) (database: string) (table: string) =
    catalog
    |> Map.tryFind database
    |> Option.bind (Map.tryFind (normalizeTableName table))
    |> Option.map (fun definition -> definition.Columns |> List.map _.Name |> Set.ofList)
    |> Option.defaultValue Set.empty

let private decodeEvent (catalog: Catalog) (r: #IReader) : CommitEvent =
    decodeEventAt (columnsInCatalog catalog) columnCommentSnapshotFormat tableCommentSnapshotFormat 0 r

let private decodeWalPayload (store: Store) (payload: byte[]) : CommitEvent =
    [ columnCommentSnapshotFormat, tableCommentSnapshotFormat
      legacySnapshotFormat, tableCommentSnapshotFormat
      columnCommentSnapshotFormat, columnCommentSnapshotFormat
      legacySnapshotFormat, columnCommentSnapshotFormat ]
    |> List.tryPick (fun (legacyFormat, v3Format) ->
        try
            let reader = Reader(payload)
            let event = decodeEventAt (columnsInCatalog store.Catalog) legacyFormat v3Format 0 reader
            if reader.Remaining = 0 then Some event else None
        with _ ->
            None)
    |> Option.defaultWith (fun () -> failwith "Persistence: WAL payload does not match a supported format")

/// Encodes `[int32 payload length][uint32 crc32][payload]`.
let encodeWalRecord (event: CommitEvent) : byte[] =
    let payloadWriter = Writer()
    encodeEvent payloadWriter event
    let payload = payloadWriter.ToArray()

    let frame = Writer()
    frame.WriteInt32LE payload.Length
    frame.WriteUInt32LE(crc32 payload)
    frame.WriteBytes payload
    frame.ToArray()

// Replay preserves physical row values and routes DDL through Storage.

let private warn (context: string) (result: Result<'a, StorageError>) : unit =
    match result with
    | Ok _ -> ()
    | Error e -> raise (InvalidDataException(sprintf "Persistence: WAL DDL replay failed (%s): %A" context e))

let private applyDdl (store: Store) (db: string) (stmt: Statement) : unit =
    match stmt with
    | CreateDatabase(name, _, _, _) -> warn "CreateDatabase" (createDatabase store name)
    | DropDatabase(name, _) -> warn "DropDatabase" (dropDatabase store name)
    | CreateTable table ->
        let settings = executionSettings store
        let replaySettings =
            { settings with
                SqlMode =
                    { settings.SqlMode with
                        Strict = false
                        NoZeroDate = false
                        NoZeroInDate = false } }

        withExecutionSettings store replaySettings (fun () ->
            warn
                "CreateTable"
                (createTableSeeded
                    store
                    db
                    table.Name
                    table.Columns
                    table.Indexes
                    table.ForeignKeys
                    table.Charset
                    table.Collation
                    table.AutoIncrementSeed
                    table.Comment
                    table.Partitioning))
    | DropTable(names, _) -> names |> List.iter (fun n -> warn "DropTable" (dropTable store db n))
    | AlterTable(table, actions) ->
        // Replay non-strict, whatever the store's current mode: MODIFY/
        // CHANGE re-coerce existing rows, and a logged ALTER already
        // succeeded once — if it ran strict, every value was in range, so
        // non-strict re-coercion is the identity; if it ran non-strict, the
        // clamping replays identically. Replaying strict instead would
        // reject (and silently skip) an ALTER that clamped values.
        let saved = store.ExecutionSettings.SqlMode.Strict
        setStrictMode store false
        try
            warn "AlterTable" (alterTable store db table actions)
        finally
            setStrictMode store saved
    | RenameTable pairs -> warn "RenameTable" (renameTables store db pairs)
    | Truncate table -> warn "Truncate" (truncate store db table)
    | other -> Log.diagnostic "fsdb: WAL replay warning (SchemaChanged): unexpected statement %A" other

let rec private applyEventAt (depth: int) (store: Store) (event: CommitEvent) : unit =
    if depth > maxDecodeDepth then
        failwith "Persistence: transaction nesting exceeds the apply limit"

    match event with
    | WithDdlAllowInvalidDates(enabled, event) ->
        let settings = executionSettings store
        let replaySettings =
            { settings with
                SqlMode = { settings.SqlMode with AllowInvalidDates = enabled } }
        withExecutionSettings store replaySettings (fun () -> applyEventAt (depth + 1) store event)
    | WithFullTextStopwordSettings(settings, event) ->
        applyEventAt (depth + 1)
            { store with FullTextStopwordSettings = lazy settings; FullTextStopwordsEnabled = settings.Policy <> FullText.StopwordPolicy.Disabled } event
    | WithFullTextStopwords(database, table, policies, event) ->
        setFullTextStopwordsForReplay store database table policies (Log.diagnostic "fsdb: WAL replay warning: %s")
        applyEventAt (depth + 1) store event
    | WithStopwordFiltering(enabled, event) ->
        applyEventAt (depth + 1) { store with FullTextStopwordsEnabled = enabled } event
    | WithFullTextWordLengths(lengths, event) ->
        applyEventAt (depth + 1) { store with FullTextWordLengths = lengths } event
    | WithNgramTokenSize(size, event) ->
        applyEventAt (depth + 1) { store with NgramTokenSize = size } event
    | RowsInserted(db, table, rows) ->
        if not rows.IsEmpty then
            appendRowsForReplay store db table rows (Log.diagnostic "fsdb: WAL replay warning: %s")
    | RowsUpdated(db, table, changes) -> updateRowsForReplay store db table changes (Log.diagnostic "fsdb: WAL replay warning: %s")
    | RowsDeleted(db, table, rows) -> deleteRowsForReplay store db table rows (Log.diagnostic "fsdb: WAL replay warning: %s")
    | RowsUpdatedById(db, table, changes) ->
        updateRowsByIdForReplay store db table changes (Log.diagnostic "fsdb: WAL replay warning: %s")
    | RowsDeletedById(db, table, rows) ->
        deleteRowsByIdForReplay store db table rows (Log.diagnostic "fsdb: WAL replay warning: %s")
    | AutoIncrementAdvanced(db, table, nextId) ->
        advanceAutoIncrementForReplay store db table nextId (Log.diagnostic "fsdb: WAL replay warning: %s")
    | TableStatisticsRefreshed(db, table, statistics) ->
        setTableStatisticsForReplay store db table statistics (Log.diagnostic "fsdb: WAL replay warning: %s")
    | FullTextPostingsFlushed(db, table) ->
        flushFullTextForReplay store db table (Log.diagnostic "fsdb: WAL replay warning: %s")
    | FullTextCacheSynced(db, table) ->
        syncFullTextForReplay store db table (Log.diagnostic "fsdb: WAL replay warning: %s")
    | SchemaChanged(db, stmt) ->
        applyDdl store db stmt
        if not store.MaintainsRowIndexes then releaseRowIndexes store
    | SchemaChangedAt(db, stmt, createTime) ->
        applyDdl store db stmt

        match stmt with
        | CreateTable table ->
            setTableCreateTimeForReplay store db table.Name createTime (Log.diagnostic "fsdb: WAL replay warning: %s")
        | Truncate name -> setTableCreateTimeForReplay store db name createTime (Log.diagnostic "fsdb: WAL replay warning: %s")
        | _ -> Log.diagnostic "fsdb: WAL replay warning (SchemaChangedAt): unexpected statement %A" stmt

        if not store.MaintainsRowIndexes then releaseRowIndexes store
    | TransactionCommitted events ->
        let before = store.Catalog
        events |> List.iter (applyEventAt (depth + 1) store)
        publishCachedTermsForReplay before store
    | XaPrepared(xid, validateWholeSnapshot, lockClaims, events) ->
        let baseCatalog = store.Catalog
        let snapshot = beginTransactionSnapshotFromCatalog store baseCatalog
        events |> List.iter (applyEventAt (depth + 1) snapshot)

        store.PreparedXas.[xid] <-
            { BaseCatalog = baseCatalog
              Catalog = snapshot.Catalog
              Events = events
              LockClaims = lockClaims
              ValidateWholeSnapshot = validateWholeSnapshot
              TransactionLocks = None }
    | XaCommitted(xid, events) ->
        let before = store.Catalog
        events |> List.iter (applyEventAt (depth + 1) store)
        publishCachedTermsForReplay before store
        store.PreparedXas.TryRemove xid |> ignore
    | XaRolledBack xid -> store.PreparedXas.TryRemove xid |> ignore

let private applyEvent (store: Store) (event: CommitEvent) : unit =
    applyEventAt 0 { store with NgramTokenSize = FullText.ngramTokenSize; FullTextWordLengths = StorageOptions.defaultWordLengths } event

/// Row images logged before snapshots retained row ids are found by key.
let rec private locatesRowsByImage =
    function
    | RowsUpdated _
    | RowsDeleted _ -> true
    | TransactionCommitted events
    | XaCommitted(_, events)
    | XaPrepared(_, _, _, events) -> events |> List.exists locatesRowsByImage
    | _ -> false

/// Replays every complete record in `walPath` into `store`, returning it with the
/// byte offset just past the last successfully applied record. A torn final
/// record (a `kill -9` mid-write) is expected, not corruption to panic over —
/// everything before it already committed durably — so replay stops there
/// rather than guessing at what the rest of the record might have meant;
/// `load` truncates the WAL back to the returned offset so the *next*
/// append glues onto a clean record boundary instead of the torn bytes
/// (otherwise every write from then on decodes into one ever-growing
/// corrupt record and is lost again at the next restart). A record whose
/// length overruns the file or whose CRC doesn't match is the torn tail:
/// either way replay stops before it.
let private replayWal (store: Store) (walPath: string) : Store * int64 =
    if not (File.Exists walPath) then
        store, 0L
    else
        let mutable store = store
        let r = Reader(File.ReadAllBytes walPath)
        let mutable offset = 0L
        let mutable stopped = false

        while r.Remaining >= 8 && not stopped do
            let recLen = r.ReadInt32LE()
            let crc = r.ReadUInt32LE()

            if recLen < 0 || recLen > r.Remaining then
                stopped <- true
            else
                let payload = r.ReadBytes recLen

                if crc32 payload <> crc then
                    stopped <- true
                else
                    let decoded =
                        try Some(decodeWalPayload store payload)
                        with ex ->
                            Log.diagnostic "fsdb: WAL replay stopped at an unreadable record (%s): %s" walPath ex.Message
                            None

                    match decoded with
                    | Some event ->
                        if not store.MaintainsRowIndexes && locatesRowsByImage event then
                            store <- indexRecoveredStore store

                        applyEvent store event
                        offset <- offset + int64 (8 + recLen)
                    | None -> stopped <- true

        store, offset

// Snapshots share the WAL row codec and publish through an atomic rename.

let private encodeTokenizer (w: Writer) = function
    | FullText.Words lengths when lengths = StorageOptions.defaultWordLengths -> w.WriteByte 0uy
    | FullText.Words lengths ->
        w.WriteByte 11uy
        encodeWordLengths w lengths
    | FullText.Ngrams size when size >= 1 && size <= 10 -> w.WriteByte(byte size)
    | _ -> invalidOp "Persistence: invalid full-text document tokenizer"

let private decodeTokenizer (r: #IReader) =
    match r.ReadByte() with
    | 0uy -> FullText.defaultTokenizer
    | size when size <= 10uy -> FullText.Ngrams(int size)
    | 11uy -> FullText.Words(decodeWordLengths r)
    | _ -> failwith "Persistence: invalid full-text document tokenizer"

let private encodeRuleTables (w: Writer) indexes =
    indexes |> List.map (fun index ->
        let rules = FullText.rulesInUse index
        w.WriteInt32LE rules.Length
        rules |> Array.iter (fun rules ->
            encodeTokenizer w rules.Tokenizer
            encodeStopwordPolicy w rules.Stopwords
            match rules.DocumentIndexing with
            | FullText.DocumentIndexing.Legacy -> w.WriteByte 0uy
            | FullText.DocumentIndexing.IncrementalNgram -> w.WriteByte 1uy
            | FullText.DocumentIndexing.Bulk -> w.WriteByte 2uy)
        rules |> Array.mapi (fun id rules -> rules, uint64 id) |> Map.ofArray)

let private decodeRuleTable format rowCount (r: #IReader) =
    let count = r.ReadInt32LE()
    if count < 1 || int64 count > int64 rowCount + 1L then
        failwith "Persistence: invalid full-text rule table length"
    Array.init count (fun _ ->
        let tokenizer = decodeTokenizer r
        let stopwords = decodeStopwordPolicy r
        let documentIndexing =
            if not format.FullTextDocumentIndexing then FullText.DocumentIndexing.Legacy
            else
                match r.ReadByte() with
                | 0uy -> FullText.DocumentIndexing.Legacy
                | 1uy -> FullText.DocumentIndexing.IncrementalNgram
                | 2uy -> FullText.DocumentIndexing.Bulk
                | _ -> failwith "Persistence: invalid full-text document indexing mode"
        { FullText.indexingRules tokenizer stopwords with DocumentIndexing = documentIndexing })

let private encodeFullTextDocuments (w: Writer) rowId indexes =
    for index, ruleIds in indexes do
        match FullText.documentSnapshotState rowId index with
        | Some(rules, order) ->
            w.WriteLenEncInt(Map.find rules ruleIds)
            w.WriteLenEncInt(uint64 order)
        | None -> invalidOp "Persistence: missing full-text document rules"

let private decodeDocumentRules (rules: FullText.IndexingRules[]) (r: #IReader) =
    match r.ReadLenEncInt() with
    | Some id when id < uint64 rules.Length -> rules.[int id]
    | _ -> failwith "Persistence: invalid full-text document rule reference"

let private decodeDocumentOrder (r: #IReader) =
    match r.ReadLenEncInt() with
    | Some order when order < uint64 Int64.MaxValue -> int64 order
    | _ -> failwith "Persistence: invalid full-text document order"

let private encodeTableMeta (format: SnapshotFormat) (w: Writer) (t: Table) : unit =
    writeStr w t.OriginalName
    w.WriteInt32LE(List.length t.Columns)
    List.iter (encodeColumnDef format w) t.Columns
    w.WriteInt32LE(List.length t.Indexes)
    List.iter (encodeIndexDef format w) t.Indexes
    w.WriteInt32LE(List.length t.ForeignKeys)
    List.iter (encodeForeignKeyDef w) t.ForeignKeys
    writeOptStr w t.TableCharset
    writeOptStr w t.TableCollation
    writeStr w t.TableComment
    if format.Partitions then encodePartitioning format w t.Partitioning
    w.WriteInt64LE t.CreateTime.Ticks
    w.WriteInt64LE t.NextAutoId
    if format.StableRowIds then w.WriteInt32LE t.RowsArray.NextRowId
    w.WriteInt32LE t.RowsArray.Length
    if format.TableStatistics then
        writeBool w t.Statistics.IsSome
        t.Statistics |> Option.iter (fun statistics ->
            w.WriteInt32LE statistics.RowEstimate
            w.WriteInt64LE statistics.RefreshedAt.Ticks
            if format.IndexCardinality then encodeIndexCardinality w statistics.IndexCardinality)
    if format.FullTextStopwords then
        for index in t.Indexes |> List.filter (fun index -> index.Kind.IsFullText) do
            encodeStopwordPolicy w (FullText.storedRules t.FullTextIndexes.[index.Name]).Stopwords
    if format.FullTextStopwordSources then
        for index in t.Indexes |> List.filter (fun index -> index.Kind.IsFullText) do
            writeOptStr w (FullText.stopwordSource t.FullTextIndexes.[index.Name])

/// Writes the catalog straight to `s`, flushing the `Writer` every chunk so a
/// multi-GB snapshot never materializes as one `byte[]`. Rows are the only
/// unbounded part, so the flush checkpoint lives in the per-row loop.
///
/// Framed as `[magic][payload][int64 payload length][uint32 crc32]` — see
/// `snapshotMagic`'s doc — so `load` can tell a torn/zero-filled `.new`
/// apart from a genuinely empty catalog instead of trusting whatever
/// `decodeCatalog` happens to parse out of partial bytes. The CRC is folded
/// in per flushed chunk (`crc32Update`), not computed over one assembled
/// `byte[]`, for the same reason the flush loop exists at all.
let private writeStore (s: FileStream) (store: Store) : unit =
    s.Write(snapshotMagic, 0, snapshotMagic.Length)
    let mutable w = Writer()
    let mutable crc = 0xFFFFFFFFu
    let mutable payloadLen = 0L

    let flush () =
        if w.Count > 0 then
            let bytes = w.ToArray()
            s.Write(bytes, 0, bytes.Length)
            crc <- crc32Update crc bytes bytes.Length
            payloadLen <- payloadLen + int64 bytes.Length
            w.Clear()

    let writeCatalogPayload (catalog: Catalog) =
        w.WriteInt32LE(Map.count catalog)

        catalog
        |> Map.iter (fun dbName db ->
            writeStr w dbName
            w.WriteInt32LE(Map.count db)

            db
            |> Map.iter (fun tableKey table ->
                writeStr w tableKey
                encodeTableMeta currentSnapshotFormat w table
                let fullTextIndexes =
                    table.Indexes |> List.filter (fun index -> index.Kind.IsFullText)
                    |> List.map (fun index -> table.FullTextIndexes.[index.Name])
                let ruleTables = encodeRuleTables w fullTextIndexes
                for index in fullTextIndexes do
                    w.WriteInt64LE(FullText.nextDocumentOrder index)
                    w.WriteInt64LE(FullText.flushedThrough index |> Option.defaultValue -1L)
                    let terms = FullText.cachedTermsInInsertionOrder index
                    w.WriteLenEncInt(uint64 terms.Length)
                    for term in terms do
                        writeStr w term
                        match FullText.cachedPostingTail term index with
                        | None -> w.WriteInt64LE 0L
                        | Some tail ->
                            w.WriteInt64LE tail.LastDocument
                            w.WriteInt64LE tail.UsedBytes
                            w.WriteInt64LE tail.Capacity
                            w.WriteLenEncInt(uint64 tail.EarlierSegmentEnds.Length)
                            for order in tail.EarlierSegmentEnds do
                                w.WriteInt64LE order
                                if w.Count >= (1 <<< 20) then flush ()
                        if w.Count >= (1 <<< 20) then flush ()
                    w.WriteInt64LE((FullText.cacheBudget index).Bytes)
                    let deleted = FullText.deletedPostings index
                    w.WriteLenEncInt(uint64 deleted.Count)
                    for KeyValue(order, grams) in deleted do
                        w.WriteInt64LE order
                        w.WriteLenEncInt(uint64 grams.Length)
                        for gram in grams do
                            writeStr w gram
                            if w.Count >= (1 <<< 20) then flush ()
                let indexesWithRules = List.zip fullTextIndexes ruleTables

                for rowId, row in table.RowsArray.Indexed do
                    if currentSnapshotFormat.StableRowIds then
                        w.WriteInt32LE(RowId.value rowId)

                    encodeRowBin w row
                    encodeFullTextDocuments w rowId indexesWithRules

                    if w.Count >= (1 <<< 20) then
                        flush ()))

    let liveCatalog = store.Catalog
    writeCatalogPayload liveCatalog

    let prepared = preparedXas store
    w.WriteInt32LE prepared.Length
    // Catalog roots are rebuilt from the database cells for each transaction.
    // Their immutable database maps still identify the same snapshot cheaply.
    let catalogRootComparer =
        { new IEqualityComparer<Catalog> with
            member _.Equals(left, right) =
                Map.count left = Map.count right
                && (left |> Map.forall (fun name database ->
                    right |> Map.tryFind name |> Option.exists (fun other -> Object.ReferenceEquals(database, other))))
            member _.GetHashCode(catalog) =
                catalog |> Map.fold (fun hash name database ->
                    HashCode.Combine(hash, name, System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode database)) 17 }
    let baseCatalogIds = Dictionary<Catalog, int>(catalogRootComparer)

    for xid, branch in prepared do
        encodeXid w xid
        writeBool w branch.ValidateWholeSnapshot
        encodeTransactionLockClaims w branch.LockClaims
        if catalogRootComparer.Equals(branch.BaseCatalog, liveCatalog) then
            w.WriteInt32LE -1
        else
            match baseCatalogIds.TryGetValue branch.BaseCatalog with
            | true, index -> w.WriteInt32LE index
            | false, _ ->
                w.WriteInt32LE -2
                baseCatalogIds.Add(branch.BaseCatalog, baseCatalogIds.Count)
                writeCatalogPayload branch.BaseCatalog
        w.WriteInt32LE branch.Events.Length

        for event in branch.Events do
            encodeEvent w event

            if w.Count >= (1 <<< 20) then
                flush ()

    flush ()

    let trailer = Writer()
    trailer.WriteInt64LE payloadLen
    trailer.WriteUInt32LE(~~~crc)
    let trailerBytes = trailer.ToArray()
    s.Write(trailerBytes, 0, trailerBytes.Length)

let private decodeTable (format: SnapshotFormat) (r: #IReader) : Table =
    let originalName = readStr r
    let columns = List.init (r.ReadInt32LE()) (fun _ -> decodeColumnDef format r)
    let columnNames = columns |> List.map _.Name |> Set.ofList
    let indexes = List.init (r.ReadInt32LE()) (fun _ -> decodeIndexDef format columnNames r)
    let fks = List.init (r.ReadInt32LE()) (fun _ -> decodeForeignKeyDef r)
    let tableCharset = readOptStr r
    let tableCollation = readOptStr r
    let tableComment = if format.TableComments then readStr r else ""
    let partitioning = if format.Partitions then decodePartitioning format r else None
    let createTime = DateTime(r.ReadInt64LE())
    let nextAutoId = r.ReadInt64LE()
    let nextRowId = if format.StableRowIds then Some(r.ReadInt32LE()) else None
    let rowCount = r.ReadInt32LE()
    let statistics =
        if format.TableStatistics then
            if readBool r then
                let rowEstimate = r.ReadInt32LE()
                let refreshedAt = DateTime(r.ReadInt64LE(), DateTimeKind.Utc)
                let cardinality = if format.IndexCardinality then decodeIndexCardinality r else Map.empty
                Some { RowEstimate = rowEstimate; RefreshedAt = refreshedAt; IndexCardinality = cardinality }
            else
                None
        else
            None

    let fullTextNames = indexes |> List.filter (fun index -> index.Kind.IsFullText) |> List.map _.Name
    let stopwords =
        if format.FullTextStopwords then
            fullTextNames
            |> List.map (fun name ->
                name, decodeStopwordPolicy r)
            |> Map.ofList
        else Map.empty
    let sources =
        if format.FullTextStopwordSources then
            fullTextNames |> List.map (fun name -> name, readOptStr r) |> Map.ofList
        else Map.empty
    let ruleTables =
        if format.FullTextDocumentRules then
            fullTextNames |> List.map (fun name -> name, decodeRuleTable format rowCount r)
        else []
    let postingStates =
        if format.FullTextFlushPosition then
            let readCount name =
                match r.ReadLenEncInt() with
                | Some length when length <= uint64 Int32.MaxValue -> int length
                | _ -> failwithf "Persistence: invalid full-text %s count" name
            fullTextNames |> List.map (fun name ->
                let nextOrder =
                    if format.FullTextOrderHighWatermark then
                        let next = r.ReadInt64LE()
                        if next < 1L then failwith "Persistence: invalid full-text document high-water mark"
                        Some next
                    else None
                let through = r.ReadInt64LE()
                if through < -1L || through = Int64.MaxValue then failwith "Persistence: invalid full-text flush position"
                let terms, budget =
                    if format.FullTextCacheTerms then
                        let entries = List.init (readCount "cache term") (fun _ ->
                            let spelling = readStr r
                            let tail: FullTextCache.PostingTail option =
                                if not format.FullTextCacheBudget then None
                                else
                                    let order = r.ReadInt64LE()
                                    if order = 0L then None
                                    else
                                        let used = r.ReadInt64LE()
                                        let capacity = r.ReadInt64LE()
                                        if order < 0L || order = Int64.MaxValue || used <= 0L || capacity < used then
                                            failwith "Persistence: invalid full-text posting tail"
                                        let earlierEnds =
                                            if format.FullTextCacheSegmentEnds then
                                                let mutable previous = order
                                                List.init (readCount "posting segment") (fun _ ->
                                                    let boundary = r.ReadInt64LE()
                                                    if boundary < 1L || boundary >= previous then
                                                        failwith "Persistence: invalid full-text posting segment order"
                                                    previous <- boundary
                                                    boundary)
                                            else []
                                        Some { LastDocument = order; UsedBytes = used; Capacity = capacity; EarlierSegmentEnds = earlierEnds }
                            spelling, tail)
                        let budget =
                            if not format.FullTextCacheBudget then None
                            else
                                let bytes = r.ReadInt64LE()
                                if bytes < 0L then failwith "Persistence: invalid full-text cache budget"
                                Some(bytes, entries |> List.choose (fun (spelling, tail) -> tail |> Option.map (fun tail -> spelling, tail)))
                        Some(List.map fst entries), budget
                    else None, None
                let deleted =
                    if format.FullTextDeletedPostings then
                        let count = readCount "deleted document"
                        let mutable previous = 0L
                        seq {
                            for _ in 1..count do
                                let order = r.ReadInt64LE()
                                if order <= previous || order = Int64.MaxValue then
                                    failwith "Persistence: invalid full-text deleted document order"
                                previous <- order
                                let gramCount = readCount "deleted document gram"
                                if gramCount = 0 then failwith "Persistence: empty full-text deleted document"
                                yield order, (Seq.init gramCount (fun _ -> readStr r) |> Seq.toArray)
                        }
                        |> Map.ofSeq
                    else Map.empty
                name, (nextOrder, (if through >= 0L then Some through else None), terms, budget, deleted))
            |> Map.ofList
        else Map.empty
    let mutable documents = Map.empty
    let mutable documentOrders = Map.empty
    let readRow rowId =
        let row = decodeRowBin r
        let rules =
            if format.FullTextDocumentRules then
                ruleTables |> List.map (fun (name, rules) ->
                    let rules = decodeDocumentRules rules r
                    if format.FullTextDocumentOrder then
                        let order = decodeDocumentOrder r
                        documentOrders <- documentOrders |> Map.change name (fun existing ->
                            existing |> Option.defaultValue Map.empty |> Map.add rowId order |> Some)
                    name, rules)
            elif format.FullTextTokenizers then
                fullTextNames |> List.map (fun name ->
                    let tokenizer = decodeTokenizer r
                    let policy = Map.tryFind name stopwords |> Option.defaultValue FullText.StopwordPolicy.BuiltIn
                    name, FullText.indexingRules tokenizer policy)
            else []
        for name, rules in rules do
            documents <- documents |> Map.change name (fun existing ->
                existing |> Option.defaultValue Map.empty |> Map.add rowId rules |> Some)
        row

    let rows =
        match nextRowId with
        | Some next ->
            List.init rowCount (fun _ ->
                let rowId = RowId.create (r.ReadInt32LE())
                rowId, readRow rowId)
            |> RowStore.restore next
        | None -> List.init rowCount (fun rowId -> readRow (RowId.create rowId)) |> RowStore.ofSeq

    let table =
        { OriginalName = originalName
          SchemaRevision = 0L
          ReadLayoutRevision = newReadLayoutRevision ()
          ReadIndexRevisions = newReadIndexRevisions indexes
          UnavailableReadIndexes = Set.empty
          Columns = columns
          Indexes = indexes
          ForeignKeys = fks
          TableCharset = tableCharset
          TableCollation = tableCollation
          TableComment = tableComment
          Partitioning = partitioning
          CreateTime = createTime
          Statistics = statistics
          RowsArray = rows
          NextAutoId = nextAutoId
          UniqueIndex = Map.empty
          SecondaryIndex = Map.empty
          SecondaryOrder = Map.empty
          FullTextIndexes = Map.empty
          SpatialIndexes = Map.empty }

    let fullTextIndexes =
        restoreFullTextIndexesWithRules stopwords documents table
        |> Map.map (fun name index ->
            let index = index |> FullText.restoreDocumentOrder (Map.tryFind name documentOrders |> Option.defaultValue Map.empty)
            (match Map.tryFind name postingStates with
             | Some(nextOrder, through, terms, budget, deleted) ->
                 index
                 |> FullText.restoreDeletedPostings deleted
                 |> FullText.restoreCache nextOrder through terms budget format.FullTextCacheSegmentEnds
                 |> FullText.syncLegacyGeneralCache format.PinnedGeneralFullTextWeights
             | None -> FullText.flushPostings index)
            |> FullText.withStopwordSource (sources |> Map.tryFind name |> Option.flatten))
    withRecoveredFullTextIndexes fullTextIndexes table

/// Rejects a `snapshot.fsdb`/`.new` whose magic, claimed payload length, or
/// CRC doesn't match what's actually on disk — the guard `load` needs before
/// trusting a `.new` as authoritative (see `writeCatalog`'s doc): a
/// torn/zero-filled write parses to a "valid" empty catalog otherwise,
/// silently wiping every prior row once it's promoted over the real
/// snapshot and the WAL is truncated. Streams the payload in bounded chunks,
/// same reasoning as `writeCatalog`, so checking a multi-GB snapshot doesn't
/// need a multi-GB buffer.
let private verifySnapshotIntegrity (path: string) : bool =
    try
        use s = new FileStream(path, FileMode.Open, FileAccess.Read)
        let total = s.Length

        if total < int64 snapshotMagic.Length + int64 snapshotTrailerSize then
            false
        else
            let header = Array.zeroCreate<byte> snapshotMagic.Length

            if s.Read(header, 0, header.Length) <> header.Length || snapshotFormat header |> Option.isNone then
                false
            else
                let payloadLen = total - int64 snapshotMagic.Length - int64 snapshotTrailerSize
                s.Seek(int64 snapshotMagic.Length + payloadLen, SeekOrigin.Begin) |> ignore
                let trailerBytes = Array.zeroCreate<byte> snapshotTrailerSize

                if s.Read(trailerBytes, 0, trailerBytes.Length) <> trailerBytes.Length then
                    false
                else
                    let trailer = Reader(trailerBytes)
                    let claimedLen = trailer.ReadInt64LE()
                    let claimedCrc = trailer.ReadUInt32LE()

                    if claimedLen <> payloadLen then
                        false
                    else
                        s.Seek(int64 snapshotMagic.Length, SeekOrigin.Begin) |> ignore
                        let buf = Array.zeroCreate<byte> (1 <<< 16)
                        let mutable crc = 0xFFFFFFFFu
                        let mutable remaining = payloadLen
                        let mutable ok = true

                        while remaining > 0L && ok do
                            let toRead = int (min (int64 buf.Length) remaining)
                            let n = s.Read(buf, 0, toRead)

                            if n <= 0 then
                                ok <- false
                            else
                                crc <- crc32Update crc buf n
                                remaining <- remaining - int64 n

                        ok && (~~~crc) = claimedCrc
    with _ ->
        false

let private decodeCatalog (format: SnapshotFormat) (r: #IReader) : Catalog =
    let dbCount = r.ReadInt32LE()

    [ for _ in 1..dbCount ->
          let dbName = readStr r
          let tableCount = r.ReadInt32LE()
          let tables = [ for _ in 1..tableCount -> readStr r, decodeTable format r ] |> Map.ofList
          dbName, tables ]
    |> Map.ofList

let private decodeSnapshot (format: SnapshotFormat) (r: #IReader) =
    let catalog = decodeCatalog format r
    let baseCatalogs = ResizeArray<Catalog>()

    let prepared =
        if format.PreparedXas then
            [ for _ in 1 .. r.ReadInt32LE() do
                  let xid = decodeXid r
                  let validateWholeSnapshot = readBool r
                  let lockClaims = if format.PreparedXaLocks then decodeTransactionLockClaims r else []
                  let baseCatalog =
                      if format.PreparedXaCatalogRefs then
                          match r.ReadInt32LE() with
                          | -1 -> catalog
                          | -2 ->
                              let decoded = decodeCatalog format r
                              baseCatalogs.Add decoded
                              decoded
                          | index when index >= 0 && index < baseCatalogs.Count -> baseCatalogs.[index]
                          | _ -> failwith "invalid prepared XA catalog reference"
                      else decodeCatalog format r
                  let events = List.init (r.ReadInt32LE()) (fun _ -> decodeEvent baseCatalog r)
                  let branchStore = { Storage.create () with MaintainsRowIndexes = false }
                  setCatalog branchStore baseCatalog
                  branchStore.ForeignKeyChecks <- false
                  events |> List.iter (applyEvent branchStore)

                  yield
                      xid,
                      { BaseCatalog = baseCatalog
                        Catalog = branchStore.Catalog
                        Events = events
                        LockClaims = lockClaims
                        ValidateWholeSnapshot = validateWholeSnapshot
                        TransactionLocks = None } ]
        else
            []

    catalog, prepared

/// Writes and fsyncs `.new`, truncates the WAL, then atomically renames the
/// snapshot. Recovery prefers a verified `.new`, preserving either the old
/// snapshot plus WAL or the complete replacement across every crash point.
/// It supersedes every WAL segment, including an unfinished rotation's.
/// Attached stores serialize this through the commit queue; startup tooling
/// uses the catalog lock before writers exist.
let private writeSnapshotAndTruncate (dataDir: string) (store: Store) : unit =
    Directory.CreateDirectory dataDir |> ignore
    let finalPath = Path.Combine(dataDir, snapshotFileName)
    let newPath = finalPath + ".new"

    (use s = new FileStream(newPath, FileMode.Create, FileAccess.Write)
     writeStore s store
     flushToDisk s)

    File.WriteAllText(Path.Combine(dataDir, walFileName), "")
    File.Delete(Path.Combine(dataDir, previousWalFileName))
    File.Delete(Path.Combine(dataDir, nextSnapshotFileName))
    File.Move(newPath, finalPath, true)
    fsyncDir dataDir

/// Completes a rotation whose `.next` snapshot is durable. The previous
/// segment goes first: replaying it over the snapshot that contains it would
/// apply its records twice.
let private publishRotatedSnapshot (dataDir: string) : unit =
    File.Delete(Path.Combine(dataDir, previousWalFileName))
    fsyncDir dataDir
    File.Move(Path.Combine(dataDir, nextSnapshotFileName), Path.Combine(dataDir, snapshotFileName), true)
    fsyncDir dataDir

/// Writes the state at the start of the current WAL segment. `frozen` holds
/// immutable roots, so commits can continue while this runs.
let private writeRotatedSnapshot (dataDir: string) (frozen: Store) : unit =
    (use s = new FileStream(Path.Combine(dataDir, nextSnapshotFileName), FileMode.Create, FileAccess.Write)
     writeStore s frozen
     flushToDisk s)

    fsyncDir dataDir
    publishRotatedSnapshot dataDir

let snapshotNow (dataDir: string) (store: Store) : unit =
    let dataDir = Path.GetFullPath dataDir

    let checkpoint =
        lock store.CommitLock (fun () ->
            match store.Durability.Sink with
            | Some sink when String.Equals(sink.DataDirectory, dataDir, StringComparison.Ordinal) ->
                Some(sink.EnqueueCheckpoint())
            | _ -> None)

    match checkpoint with
    | Some wait -> wait ()
    | None -> lock store.PreparedXas (fun () -> lock store.Lock (fun () -> writeSnapshotAndTruncate dataDir store))

let private lockFileName = "fsdb.lock"
let private directoryLocks = System.Collections.Concurrent.ConcurrentDictionary<string, FileStream>()

/// Claims a data directory for this process. Two processes writing one
/// directory would replace each other's snapshot and WAL. The operating
/// system releases the claim if the process dies.
let internal claimDirectory (dataDir: string) : unit =
    Directory.CreateDirectory dataDir |> ignore

    directoryLocks.GetOrAdd(
        Path.GetFullPath dataDir,
        fun directory ->
            try
                new FileStream(Path.Combine(directory, lockFileName), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)
            with :? IOException as error ->
                raise (IOException($"The data directory '{directory}' is in use by another fsdb process.", error))
    )
    |> ignore

let private releaseDirectory (dataDir: string) : unit =
    match directoryLocks.TryRemove dataDir with
    | true, claim -> claim.Dispose()
    | _ -> ()

/// Loads a verified snapshot followed by its valid WAL prefix.
let load (dataDir: string) : Store =
    let store = { Storage.create () with MaintainsRowIndexes = false }
    Directory.CreateDirectory dataDir |> ignore
    let snapshotPath = Path.Combine(dataDir, snapshotFileName)
    let newPath = snapshotPath + ".new"
    let nextPath = Path.Combine(dataDir, nextSnapshotFileName)
    let walPath = Path.Combine(dataDir, walFileName)
    let previousWalPath = Path.Combine(dataDir, previousWalFileName)

    // Streaming permits snapshots larger than the runtime byte-array limit.
    // Legacy unframed snapshots begin at offset zero; framed versions skip magic.
    let readSnapshot (path: string) : Catalog * (Xa.Xid * PreparedXa) list * SnapshotFormat =
        use s = new FileStream(path, FileMode.Open, FileAccess.Read)
        let header = Array.zeroCreate<byte> snapshotMagic.Length
        let read = s.Read(header, 0, header.Length)
        let format =
            if read = snapshotMagic.Length then
                snapshotFormat header |> Option.defaultValue legacySnapshotFormat
            else
                legacySnapshotFormat

        let framed = read = snapshotMagic.Length && snapshotFormat header |> Option.isSome
        let start = if framed then int64 snapshotMagic.Length else 0L
        let payloadEnd = if framed then s.Length - int64 snapshotTrailerSize else s.Length

        let tryDecode candidate =
            try
                s.Seek(start, SeekOrigin.Begin) |> ignore
                let reader = StreamReader(s)
                let catalog, prepared = decodeSnapshot candidate reader

                if reader.Position = payloadEnd then
                    Some(catalog, prepared, candidate)
                else
                    None
            with _ ->
                None

        let candidates =
            if framed && header = legacySnapshotMagic then
                [ columnCommentSnapshotFormat; legacySnapshotFormat ]
            else
                [ format ]

        candidates
        |> List.tryPick tryDecode
        |> Option.defaultWith (fun () -> failwith "Persistence: snapshot payload does not match its format")

    let mutable loadedFormat = None

    let ensureRootGrantsForFormat store format =
        if not format.DynamicPrivileges then
            Storage.ensureRootGrants store
        elif not format.ProxyPrivileges then
            Storage.ensureRootProxyGrant store

    let loadSnapshot path =
        let catalog, prepared, format = readSnapshot path
        // Grant upgrades below use the checked write paths on these small tables.
        setCatalog store (catalog |> Map.change "mysql" (Option.map (Map.map (fun _ -> withRowIndexes))))

        for xid, branch in prepared do
            store.PreparedXas.[xid] <- branch

        loadedFormat <- Some format

    // A torn `.new` cannot supersede the old snapshot and WAL.
    let loadedFromNew =
        File.Exists newPath
        && verifySnapshotIntegrity newPath
        && (try
                loadSnapshot newPath
                true
            with _ ->
                false)

    let finishRecovery (recovered: Store) =
        let recovered = if recovered.MaintainsRowIndexes then recovered else indexRecoveredStore recovered
        validateRecoveredChineseKeys recovered
        recovered

    let store =
        if loadedFromNew then
            let store = finishRecovery store
            loadedFormat |> Option.iter (ensureRootGrantsForFormat store)

            File.WriteAllText(walPath, "")
            File.Delete previousWalPath
            File.Delete nextPath
            File.Move(newPath, snapshotPath, true)
            fsyncDir dataDir
            store
        else
            if File.Exists nextPath then
                if verifySnapshotIntegrity nextPath then publishRotatedSnapshot dataDir
                else File.Delete nextPath

            if File.Exists snapshotPath then
                loadSnapshot snapshotPath

            // Legacy snapshots need mysql.* before replay can apply account events.
            Storage.ensureMysqlSchema store

            loadedFormat |> Option.iter (ensureRootGrantsForFormat store)

            // Physical events already passed the commit-time FK policy.
            store.ForeignKeyChecks <- false
            let interruptedRotation = File.Exists previousWalPath
            let recovered, previousOffset = replayWal store previousWalPath

            // The segment was complete before the next one started, so later
            // records cannot be applied over a gap.
            if interruptedRotation && FileInfo(previousWalPath).Length <> previousOffset then
                raise (InvalidDataException($"The WAL segment '{previousWalPath}' is damaged at offset {previousOffset}."))

            let recovered, goodOffset = replayWal recovered walPath
            recovered.ForeignKeyChecks <- true
            let recovered = finishRecovery recovered

            if interruptedRotation then
                writeSnapshotAndTruncate dataDir recovered

            // Discard a torn or invalid WAL suffix after the last valid frame.
            elif File.Exists walPath && FileInfo(walPath).Length <> goodOffset then
                use fs = new FileStream(walPath, FileMode.Open, FileAccess.Write)
                fs.SetLength goodOffset

            recovered

    configureNgramTokenSize store.NgramTokenSize store
    configureFullTextWordLengths store.FullTextWordLengths store
    deferFullTextStopwordReload store
    restorePreparedXaLocks store
    TableLocks.restorePreparedAccess store
    store

let private attachWithSignalCheckpoint registerSignalCheckpoint (dataDir: string) (store: Store) : unit =
    let dataDir = Path.GetFullPath dataDir
    Directory.CreateDirectory dataDir |> ignore
    let walPath = Path.Combine(dataDir, walFileName)
    let entryCount = ref 0
    // The group-commit queue serializes every use of this stream.
    let mutable walStream: FileStream option = None

    // Syncing a file does not make its directory entry durable.
    let createWal () =
        File.WriteAllText(walPath, "")
        fsyncDir dataDir

    let openWal () =
        match walStream with
        | Some stream -> stream
        | None ->
            if not (File.Exists walPath) then createWal ()
            let stream = new FileStream(walPath, FileMode.Append, FileAccess.Write, FileShare.Read)
            walStream <- Some stream
            stream

    let closeWal () =
        walStream |> Option.iter _.Dispose()
        walStream <- None

    // The replica advances only after fsync, so rotation never snapshots a
    // catalog mutation whose WAL record is not yet durable.
    let replica = { Storage.create () with MaintainsRowIndexes = false }
    setCatalog replica store.Catalog
    releaseRowIndexes replica
    replica.ForeignKeyChecks <- false

    for xid, branch in preparedXas store do
        replica.PreparedXas.[xid] <- branch

    // Only the commit queue touches these. `frozen` is the state whose
    // snapshot replaces the previous WAL segment.
    let mutable rotation: (Store * Tasks.Task) option = None

    let writeInBackground (delay: TimeSpan) frozen =
        Tasks.Task.Run(fun () ->
            try
                Thread.Sleep delay
                writeRotatedSnapshot dataDir frozen
            with error ->
                Log.diagnostic "fsdb: background snapshot failed, the previous WAL segment is kept: %s" error.Message
                raise error)

    /// Starts a new WAL segment and snapshots the state before it. Returns
    /// false while an earlier rotation is still running or has to be retried.
    let tryRotate () =
        match rotation with
        | Some(_, writing) when not writing.IsCompleted -> false
        | Some(frozen, writing) when writing.IsFaulted ->
            rotation <- Some(frozen, writeInBackground (TimeSpan.FromSeconds 5.0) frozen)
            false
        | _ ->
            // Release the append handle first so the next batch opens the new
            // segment on every platform.
            closeWal ()
            File.Move(walPath, Path.Combine(dataDir, previousWalFileName))
            createWal ()

            let frozen = { Storage.create () with MaintainsRowIndexes = false }
            setCatalog frozen replica.Catalog

            for KeyValue(xid, branch) in replica.PreparedXas do
                frozen.PreparedXas.[xid] <- branch

            rotation <- Some(frozen, writeInBackground TimeSpan.Zero frozen)
            true

    // An explicit checkpoint returns only once one snapshot holds everything.
    let checkpointFromReplica () =
        rotation |> Option.iter (fun (_, writing) -> (writing :> IAsyncResult).AsyncWaitHandle.WaitOne() |> ignore)
        rotation <- None
        closeWal ()
        writeSnapshotAndTruncate dataDir replica

    let appendBatch (events: CommitEvent list) =
        let walSize =
            let s = openWal ()

            for event in events do
                let bytes = encodeWalRecord event
                s.Write(bytes, 0, bytes.Length)

            flushToDisk s
            s.Length

        // A finished rotation would otherwise keep its old roots alive.
        match rotation with
        | Some(_, writing) when writing.IsCompletedSuccessfully -> rotation <- None
        | _ -> ()

        for event in events do
            // Mirror failure delays snapshot inclusion but cannot invalidate the WAL.
            try
                applyEvent replica event
            with ex ->
                Log.diagnostic "fsdb: WAL mirror apply failed: %s" ex.Message

        entryCount := !entryCount + events.Length

        if
            (walSize > Limits.walRotateBytes || !entryCount > Limits.walRotateEntries)
            && tryRotate ()
        then
            entryCount := 0

    let commits =
        GroupCommit.Queue(
            Limits.walGroupCommitQueueCapacity,
            List.collect id >> appendBatch,
            checkpointFromReplica
        )

    let fail context (error: exn) =
        // Publication precedes persistence, so continuing would serve a
        // catalog whose durability can no longer be proven.
        Log.diagnostic "fsdb: %s failed, catalog and disk have diverged: %s" context error.Message
        Environment.FailFast(sprintf "fsdb: fatal %s failure: %s" context error.Message, error)
        raise error

    let fatal context action =
        fun () ->
            try
                action ()
            with error ->
                fail context error

    let enqueue context prepare =
        try
            prepare () |> fatal context
        with error ->
            fail context error

    let sink =
        { DataDirectory = dataDir
          Enqueue = fun events -> enqueue "WAL append" (fun () -> commits.Enqueue events)
          EnqueueCheckpoint = fun () -> enqueue "snapshot checkpoint" (fun () -> commits.EnqueueCheckpoint())
          EnqueueShutdownCheckpoint =
            fun () ->
                enqueue "shutdown checkpoint" (fun () ->
                    commits.EnqueueCheckpoint(before = fun () -> flushFullTextForShutdown replica)) }

    lock store.CommitLock (fun () ->
        match store.Durability.Sink with
        | Some _ -> invalidOp "Durability is already attached to this store."
        | None -> store.Durability.Sink <- Some sink)

    // An embedding host can cancel a process signal and keep using this store.
    let onShutdown (_: PosixSignalContext) =
        lock store.CommitLock (fun () ->
            if store.Durability.Sink.IsSome then sink.EnqueueCheckpoint() ())

    if registerSignalCheckpoint then
        let registrations =
            shutdownSignals (OperatingSystem.IsWindows())
            |> List.map (fun signal -> PosixSignalRegistration.Create(signal, onShutdown) :> IDisposable)
        lock shutdownRegistrations (fun () -> shutdownRegistrations.Add(store, registrations))

/// Appends ordered WAL batches and acknowledges each commit after their shared fsync.
let attach dataDir store = attachWithSignalCheckpoint true dataDir store

/// The process owner handles its signals and calls detach after draining clients.
let internal attachOwned dataDir store = attachWithSignalCheckpoint false dataDir store

/// Flushes a final checkpoint and disconnects a durable store after its callers have stopped.
let detach (store: Store) : unit =
    lock store.CommitLock (fun () ->
        match store.Durability.Sink with
        | None -> ()
        | Some sink ->
            sink.EnqueueShutdownCheckpoint() ()
            store.Durability.Sink <- None
            releaseDirectory sink.DataDirectory)
    lock shutdownRegistrations (fun () ->
        for index in shutdownRegistrations.Count - 1 .. -1 .. 0 do
            let attached, registrations = shutdownRegistrations.[index]
            if obj.ReferenceEquals(attached, store) then
                registrations |> List.iter (fun registration -> registration.Dispose())
                shutdownRegistrations.RemoveAt index)
