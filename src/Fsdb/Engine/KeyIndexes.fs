namespace Fsdb

open System
open System.Collections.Generic

/// An encoded index key and a row that holds it.
[<Struct>]
type KeyEntry = { Key: string; RowId: RowId }

module private KeyEntry =
    let byKey =
        { new IComparer<KeyEntry> with
            member _.Compare(left, right) = String.CompareOrdinal(left.Key, right.Key) }

    let byKeyAndRow =
        { new IComparer<KeyEntry> with
            member _.Compare(left, right) =
                match String.CompareOrdinal(left.Key, right.Key) with
                | 0 -> compare (RowId.value left.RowId) (RowId.value right.RowId)
                | order -> order }

    let sorted (entries: seq<string * RowId>) =
        let items = entries |> Seq.map (fun (key, rowId) -> { Key = key; RowId = rowId }) |> Array.ofSeq
        Array.Sort(items, byKeyAndRow)
        items

    /// Sorts before every stored entry of the key.
    let first key = { Key = key; RowId = RowId.create Int32.MinValue }

    /// Sorts after every stored entry of the key.
    let last key = { Key = key; RowId = RowId.create Int32.MaxValue }

/// Maps each key to the one row that holds it.
[<Sealed>]
type UniqueKeys private (entries: SortedIndex<KeyEntry>) =
    static let empty = UniqueKeys(SortedIndex.empty KeyEntry.byKey)
    static member Empty = empty

    member _.Count = entries.Count
    member _.Entries: seq<KeyEntry> = entries

    member _.TryFind(key: string) =
        match entries.TryFind(KeyEntry.first key) with
        | ValueSome entry -> Some entry.RowId
        | ValueNone -> None

    member this.ContainsKey(key: string) = (this.TryFind key).IsSome

    member internal this.ToBuilder() = UniqueKeysBuilder(entries, this)
    static member internal Wrap entries = UniqueKeys entries

    /// The last row wins when several hold a key.
    static member OfSeq(entries: seq<string * RowId>) =
        let sorted = KeyEntry.sorted entries

        let isLast index (entry: KeyEntry) =
            index = sorted.Length - 1 || not (String.Equals(entry.Key, sorted.[index + 1].Key))

        sorted
        |> Array.indexed
        |> Array.choose (fun (index, entry) -> if isLast index entry then Some entry else None)
        |> SortedIndex.ofSorted KeyEntry.byKey
        |> UniqueKeys

and [<Sealed>] internal UniqueKeysBuilder(source: SortedIndex<KeyEntry>, unchanged: UniqueKeys) =
    let entries = source.ToBuilder()
    let mutable changed = false

    member _.TryFind(key: string) =
        match entries.TryFind(KeyEntry.first key) with
        | ValueSome entry -> Some entry.RowId
        | ValueNone -> None

    member _.Set(key: string, rowId: RowId) =
        entries.Set { Key = key; RowId = rowId }
        changed <- true

    member _.Remove(key: string) =
        if entries.Remove(KeyEntry.first key) then changed <- true

    member _.ToImmutable() = if changed then UniqueKeys.Wrap(entries.ToImmutable()) else unchanged

/// Maps each key to every row that holds it.
[<Sealed>]
type KeyBuckets private (entries: SortedIndex<KeyEntry>, distinctKeys: int) =
    static let empty = KeyBuckets(SortedIndex.empty KeyEntry.byKeyAndRow, 0)
    static member Empty = empty

    member _.DistinctKeys = distinctKeys
    member _.Entries: seq<KeyEntry> = entries

    /// The rows that hold `key`, in row order.
    member _.RowIds(key: string) =
        let first = ~~~(entries.IndexOf(KeyEntry.first key))
        let afterLast = ~~~(entries.IndexOf(KeyEntry.last key))
        entries.Range(first, afterLast) |> Seq.map _.RowId

    member internal this.ToBuilder() = KeyBucketsBuilder(entries, distinctKeys, this)
    static member internal Wrap(entries, distinctKeys) = KeyBuckets(entries, distinctKeys)

    static member OfSeq(entries: seq<string * RowId>) =
        let sorted = KeyEntry.sorted entries
        let mutable distinctKeys = 0

        for index in 0 .. sorted.Length - 1 do
            if index > 0 && String.Equals(sorted.[index].Key, sorted.[index - 1].Key) then
                // One string serves the whole bucket.
                sorted.[index] <- { sorted.[index] with Key = sorted.[index - 1].Key }
            else
                distinctKeys <- distinctKeys + 1

        KeyBuckets(SortedIndex.ofSorted KeyEntry.byKeyAndRow sorted, distinctKeys)

and [<Sealed>] internal KeyBucketsBuilder(source: SortedIndex<KeyEntry>, sourceKeys: int, unchanged: KeyBuckets) =
    let entries = source.ToBuilder()
    let mutable distinctKeys = sourceKeys
    let mutable changed = false

    let tryStoredKey key =
        match entries.TryFindFrom(KeyEntry.first key) with
        | ValueSome entry when String.Equals(entry.Key, key) -> ValueSome entry.Key
        | _ -> ValueNone

    member _.Add(key: string, rowId: RowId) =
        // Rows of one bucket share its first key string.
        let stored = tryStoredKey key
        let key = ValueOption.defaultValue key stored

        if entries.Add { Key = key; RowId = rowId } then
            changed <- true
            if stored.IsNone then distinctKeys <- distinctKeys + 1

    member _.Remove(key: string, rowId: RowId) =
        if entries.Remove { Key = key; RowId = rowId } then
            changed <- true
            if (tryStoredKey key).IsNone then distinctKeys <- distinctKeys - 1

    member _.ToImmutable() =
        if changed then KeyBuckets.Wrap(entries.ToImmutable(), distinctKeys) else unchanged

[<RequireQualifiedAccess>]
module UniqueKeys =
    let tryFind key (keys: UniqueKeys) = keys.TryFind key
    let containsKey key (keys: UniqueKeys) = keys.ContainsKey key
