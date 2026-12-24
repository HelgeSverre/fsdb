namespace Fsdb

open System
open System.Collections
open System.Collections.Generic

[<Struct>]
type RowId = private RowId of int

[<RequireQualifiedAccess>]
module RowId =
    let internal create value = RowId value
    let internal value (RowId value) = value

/// Which row identity each slot holds. Identities are assigned in slot order,
/// so only rows relocated by a compaction or a restore are listed. The slots
/// behind them hold consecutive identities.
[<Sealed>]
type internal RowLayout(relocated: int array, firstAppended: int) =
    static let initial = RowLayout(Array.empty, 0)

    static member Initial = initial

    member _.IdAt(slot: int) =
        RowId.create (
            if slot < relocated.Length then relocated.[slot]
            else firstAppended + slot - relocated.Length
        )

    /// The slot of an identity among `slotCount` slots, or a negative number.
    member _.SlotOf(rowId: RowId, slotCount: int) =
        let id = RowId.value rowId
        let slot =
            if id >= firstAppended then relocated.Length + (id - firstAppended)
            else Array.BinarySearch(relocated, id)
        if slot < slotCount then slot else -1

module private RowSlots =
    let tryFind (layout: RowLayout) slotCount (slotAt: int -> 'T voption) rowId =
        match layout.SlotOf(rowId, slotCount) with
        | slot when slot < 0 -> None
        | slot -> slotAt slot |> ValueOption.toOption

    let missing rowId : exn =
        KeyNotFoundException(sprintf "Unknown row id %d." (RowId.value rowId))

/// Builds one immutable row-store root without publishing partial changes.
[<Sealed>]
type RowStoreBuilder<'T> internal (liveCount: int, slots: PagedVector<'T voption>, layout: RowLayout) =
    let mutable count = liveCount
    let slots = slots.ToBuilder()

    let liveSlot rowId =
        match layout.SlotOf(rowId, slots.Count) with
        | slot when slot >= 0 && slots.[slot].IsSome -> slot
        | _ -> -1

    member _.Count = count

    member _.TryFind(rowId: RowId) = RowSlots.tryFind layout slots.Count (fun slot -> slots.[slot]) rowId

    member this.Item
        with get (rowId: RowId) : 'T =
            match this.TryFind rowId with
            | Some item -> item
            | None -> raise (RowSlots.missing rowId)
        and set (rowId: RowId) (item: 'T) =
            match liveSlot rowId with
            | slot when slot >= 0 -> slots.[slot] <- ValueSome item
            | _ -> raise (RowSlots.missing rowId)

    member _.Add(item: 'T) =
        let rowId = layout.IdAt slots.Count

        if RowId.value rowId = Int32.MaxValue then
            raise (InvalidOperationException "The row identity space is exhausted.")

        slots.Add(ValueSome item)
        count <- count + 1
        rowId

    member this.AddRange(items: seq<'T>) =
        items |> Seq.map this.Add |> List.ofSeq

    member _.Remove(rowId: RowId) =
        match liveSlot rowId with
        | slot when slot >= 0 ->
            slots.[slot] <- ValueNone
            count <- count - 1
            true
        | _ -> false

    member internal _.Drain() = count, slots.DrainToImmutable(), layout

/// An insertion-ordered immutable row heap with stable, non-reused identities.
[<Sealed>]
type RowStore<'T> internal (liveCount: int, slots: PagedVector<'T voption>, layout: RowLayout) =
    static let empty = RowStore<'T>(0, PagedVector.empty, RowLayout.Initial)

    member _.Count = liveCount
    member _.Length = liveCount
    member _.IsEmpty = liveCount = 0
    member _.TombstoneCount = slots.Count - liveCount
    member internal _.NextRowId = RowId.value (layout.IdAt slots.Count)

    member private _.DrainBuilder(builder: RowStoreBuilder<'T>) = RowStore<'T>(builder.Drain())

    member _.TryFind(rowId: RowId) = RowSlots.tryFind layout slots.Count (fun slot -> slots.[slot]) rowId

    member internal this.ScanPosition(rowId: RowId) =
        match layout.SlotOf(rowId, slots.Count) with
        | slot when slot >= 0 && slots.[slot].IsSome -> slot
        | _ -> raise (RowSlots.missing rowId)

    /// Read a bounded prefix of live rows. Compaction bounds the tombstones among them.
    member _.FirstValues(count: int) =
        slots |> Seq.choose ValueOption.toOption |> Seq.truncate count

    member this.Item
        with get (rowId: RowId) : 'T =
            match this.TryFind rowId with
            | Some item -> item
            | None -> raise (RowSlots.missing rowId)

    member this.Add(item: 'T) =
        let _, rows = this.Append item
        rows

    member this.AddRange(items: seq<'T>) =
        let _, rows = this.AppendRange items
        rows

    member this.Append(item: 'T) =
        let builder: RowStoreBuilder<'T> = this.ToBuilder()
        let rowId = builder.Add item
        rowId, this.DrainBuilder builder

    member this.AppendRange(items: seq<'T>) =
        let builder: RowStoreBuilder<'T> = this.ToBuilder()
        let rowIds = builder.AddRange items
        rowIds, this.DrainBuilder builder

    member this.SetItem(rowId: RowId, item: 'T) =
        let builder: RowStoreBuilder<'T> = this.ToBuilder()
        builder.[rowId] <- item
        this.DrainBuilder builder

    member this.Remove(rowId: RowId) =
        let builder: RowStoreBuilder<'T> = this.ToBuilder()
        builder.Remove rowId |> ignore
        this.DrainBuilder builder

    member _.ToBuilder() : RowStoreBuilder<'T> = RowStoreBuilder<'T>(liveCount, slots, layout)

    member private _.Slots = slots
    member private _.Layout = layout

    member internal this.Compact() =
        if this.TombstoneCount = 0 then this
        else RowStore<'T>.Restore(this.NextRowId, this.Indexed)

    member internal this.CompactIfNeeded() =
        let tombstones = this.TombstoneCount

        if tombstones >= 256 && int64 tombstones * 4L >= int64 slots.Count then
            this.Compact()
        else
            this

    member internal this.ChangesFrom(baseline: RowStore<'T>) =
        let changed rowId (before: 'T voption) (after: 'T voption) =
            if EqualityComparer<'T voption>.Default.Equals(before, after) then None
            else Some(rowId, ValueOption.toOption before, ValueOption.toOption after)

        if obj.ReferenceEquals(layout, baseline.Layout) then
            let slotOf (store: PagedVector<'T voption>) slot =
                if slot < store.Count then store.[slot] else ValueNone

            slots.ChangedIndices baseline.Slots
            |> Seq.choose (fun slot -> changed (layout.IdAt slot) (slotOf baseline.Slots slot) (slotOf slots slot))
        else
            Seq.append this.Indexed baseline.Indexed
            |> Seq.map (fst >> RowId.value)
            |> Set.ofSeq
            |> Seq.map RowId.create
            |> Seq.choose (fun rowId ->
                changed rowId (ValueOption.ofOption (baseline.TryFind rowId)) (ValueOption.ofOption (this.TryFind rowId)))

    member _.Indexed =
        seq {
            let mutable slot = 0

            for item in slots do
                match item with
                | ValueSome item -> yield layout.IdAt slot, item
                | ValueNone -> ()

                slot <- slot + 1
        }

    member private _.Items = slots |> Seq.choose ValueOption.toOption

    interface IEnumerable<'T> with
        member this.GetEnumerator() = this.Items.GetEnumerator()

    interface IEnumerable with
        member this.GetEnumerator() = (this.Items :> IEnumerable).GetEnumerator()

    static member Empty = empty

    static member OfSeq(items: seq<'T>) = RowStore<'T>.Empty.AddRange items

    /// Packs live rows whose identities ascend and precede `nextRowId`.
    static member internal Restore(nextRowId: int, items: seq<RowId * 'T>) =
        if nextRowId < 0 then
            invalidArg (nameof nextRowId) "The next row identity cannot be negative."

        let slots = PagedVectorBuilder<'T voption>(0, Map.empty)
        let relocated = ResizeArray<int>()

        for rowId, item in items do
            let value = RowId.value rowId

            if value < 0 || value >= nextRowId then
                invalidArg (nameof items) "A restored row identity must precede the next identity."

            if relocated.Count > 0 && relocated.[relocated.Count - 1] >= value then
                invalidArg (nameof items) "Restored row identities must be unique and ascending."

            relocated.Add value
            slots.Add(ValueSome item)

        // A store without gaps needs no list of identities.
        let layout =
            if relocated.Count = nextRowId then RowLayout.Initial
            else RowLayout(relocated.ToArray(), nextRowId)

        RowStore<'T>(slots.Count, slots.DrainToImmutable(), layout)

type RowStoreBuilder<'T> with
    member this.DrainToImmutable() = RowStore<'T>(this.Drain())

[<RequireQualifiedAccess>]
module RowStore =
    let empty<'T> : RowStore<'T> = RowStore<'T>.Empty
    let ofSeq (items: seq<'T>) = RowStore<'T>.OfSeq items
    let internal restore nextRowId items = RowStore<'T>.Restore(nextRowId, items)

    let map mapping (rows: RowStore<'T>) =
        let builder = rows.ToBuilder()

        for rowId, item in rows.Indexed do
            builder.[rowId] <- mapping item

        builder.DrainToImmutable()
