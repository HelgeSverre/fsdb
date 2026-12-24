namespace Fsdb

open System
open System.Collections
open System.Collections.Generic

module private Node =
    /// Slots in a full node. Wider nodes hold more entries per object; narrower
    /// ones copy less when a single entry changes.
    [<Literal>]
    let Capacity = 32

    /// Small indexes stay small, while a growing node is reallocated rarely.
    let roomFor slots =
        let mutable room = 4
        while room < slots do
            room <- room * 2
        room

    let insertAt (items: 'T array) count position item =
        Array.Copy(items, position, items, position + 1, count - position)
        items.[position] <- item

    let removeAt (items: 'T array) count position =
        Array.Copy(items, position + 1, items, position, count - position - 1)
        items.[count - 1] <- Unchecked.defaultof<'T>

    let resized (items: 'T array) (count: int) room : 'T array =
        let copy = Array.zeroCreate room
        Array.Copy(items, copy, count)
        copy

/// A node is mutable only for the builder whose token it carries. Publishing
/// a root retires the token, so every node reachable from it stays unchanged.
[<AbstractClass; AllowNullLiteral>]
type internal Node<'T>(token: obj, slots: int) =
    member _.Token = token
    member val Slots = slots with get, set
    /// Entries in the whole subtree.
    abstract Size: int

[<Sealed; AllowNullLiteral>]
type internal Leaf<'T>(token: obj, items: 'T array, count: int) =
    inherit Node<'T>(token, count)
    member val Items = items with get, set
    override this.Size = this.Slots

/// `Dividers.[i]` separates child `i` from the children before it. The first
/// divider is never read. `Ends.[i]` counts the entries in children 0 to `i`.
[<Sealed>]
type internal Branch<'T>(token: obj, children: Node<'T> array, dividers: 'T array, ends: int array, count: int) =
    inherit Node<'T>(token, count)
    member val Children = children with get, set
    member val Dividers = dividers with get, set
    member val Ends = ends with get, set
    /// A changed subtree usually keeps its dividers, which are then not copied.
    member val SharesDividers = false with get, set
    override this.Size = if this.Slots = 0 then 0 else this.Ends.[this.Slots - 1]

module private Search =
    /// The slot of an equal item, or the complement of its insertion slot.
    let slotOf (comparer: IComparer<'T>) (items: 'T array) first count item =
        let mutable low = first
        let mutable high = count - 1
        let mutable found = -1
        while found < 0 && low <= high do
            let middle = (low + high) >>> 1
            match comparer.Compare(items.[middle], item) with
            | 0 -> found <- middle
            | order when order < 0 -> low <- middle + 1
            | _ -> high <- middle - 1
        if found >= 0 then found else ~~~low

    let childOf comparer (branch: Branch<'T>) item =
        match slotOf comparer branch.Dividers 1 branch.Slots item with
        | slot when slot >= 0 -> slot
        | missing -> ~~~missing - 1

    let rec leafOf comparer (node: Node<'T>) item before =
        match node with
        | :? Branch<'T> as branch ->
            let slot = childOf comparer branch item
            let before = if slot = 0 then before else before + branch.Ends.[slot - 1]
            leafOf comparer branch.Children.[slot] item before
        | node -> struct (node :?> Leaf<'T>, before)

    /// The position of an equal item, or the complement of its insertion position.
    let positionOf comparer (root: Node<'T>) item =
        if isNull root then
            ~~~0
        else
            let struct (leaf, before) = leafOf comparer root item 0
            match slotOf comparer leaf.Items 0 leaf.Slots item with
            | slot when slot >= 0 -> before + slot
            | missing -> ~~~(before + ~~~missing)

    let tryFind comparer (root: Node<'T>) item =
        if isNull root then
            ValueNone
        else
            let struct (leaf, _) = leafOf comparer root item 0
            match slotOf comparer leaf.Items 0 leaf.Slots item with
            | slot when slot >= 0 -> ValueSome leaf.Items.[slot]
            | _ -> ValueNone

    let rec leafAt (node: Node<'T>) position =
        match node with
        | :? Branch<'T> as branch ->
            let mutable slot = 0
            while branch.Ends.[slot] <= position do
                slot <- slot + 1
            leafAt branch.Children.[slot] (if slot = 0 then position else position - branch.Ends.[slot - 1])
        | node -> struct (node :?> Leaf<'T>, position)

/// Applies a batch of changes, copying each node of the source at most once.
[<Sealed>]
type SortedIndexBuilder<'T> internal (comparer: IComparer<'T>, sourceRoot: Node<'T>, source: SortedIndex<'T>) =
    let mutable root = sourceRoot
    let mutable token = obj ()
    // Set by a recursive change and consumed by the levels above it.
    let mutable changedSize = 0
    let mutable splitOff: struct ('T * Node<'T>) voption = ValueNone

    let ownLeaf (leaf: Leaf<'T>) slots =
        if obj.ReferenceEquals(leaf.Token, token) then
            if leaf.Items.Length < slots then
                leaf.Items <- Node.resized leaf.Items leaf.Slots (Node.roomFor slots)
            leaf
        else
            Leaf<'T>(token, Node.resized leaf.Items leaf.Slots (Node.roomFor slots), leaf.Slots)

    let ownBranch (branch: Branch<'T>) =
        if obj.ReferenceEquals(branch.Token, token) then
            branch
        else
            let room = branch.Children.Length
            Branch<'T>(
                token,
                Node.resized branch.Children branch.Slots room,
                branch.Dividers,
                Node.resized branch.Ends branch.Slots room,
                branch.Slots,
                SharesDividers = true)

    /// Prepares a branch whose children are about to be added or removed.
    let ownDividers (branch: Branch<'T>) slots =
        let room = max branch.Children.Length (Node.roomFor slots)
        if room > branch.Children.Length then
            branch.Children <- Node.resized branch.Children branch.Slots room
            branch.Ends <- Node.resized branch.Ends branch.Slots room
        if branch.SharesDividers || branch.Dividers.Length < room then
            branch.Dividers <- Node.resized branch.Dividers branch.Slots room
            branch.SharesDividers <- false

    let addToEnds (branch: Branch<'T>) first amount =
        for slot in first .. branch.Slots - 1 do
            branch.Ends.[slot] <- branch.Ends.[slot] + amount

    /// Splitting behind the last slot keeps ascending runs densely packed.
    let splitPoint slots position =
        if position = slots then slots else slots / 2

    let insertItem (leaf: Leaf<'T>) position item =
        let add (leaf: Leaf<'T>) position =
            Node.insertAt leaf.Items leaf.Slots position item
            leaf.Slots <- leaf.Slots + 1

        if leaf.Slots < Node.Capacity then
            let leaf = ownLeaf leaf (leaf.Slots + 1)
            add leaf position
            leaf
        else
            let middle = splitPoint leaf.Slots position
            let moved = leaf.Slots - middle
            let right = Leaf<'T>(token, Array.zeroCreate (Node.roomFor (moved + 1)), moved)
            Array.Copy(leaf.Items, middle, right.Items, 0, moved)

            let left =
                if moved = 0 then
                    leaf
                else
                    let left = ownLeaf leaf leaf.Slots
                    Array.Clear(left.Items, middle, moved)
                    left.Slots <- middle
                    left

            if position < middle || (position = middle && moved > 0) then
                add left position
            else
                add right (position - middle)

            splitOff <- ValueSome(struct (right.Items.[0], right :> Node<'T>))
            left

    /// Places `child`, split off the child in the previous slot, into `branch`.
    let insertChild (branch: Branch<'T>) slot divider (child: Node<'T>) =
        let add (branch: Branch<'T>) slot =
            ownDividers branch (branch.Slots + 1)
            Node.insertAt branch.Children branch.Slots slot child
            Node.insertAt branch.Dividers branch.Slots slot divider
            Node.insertAt branch.Ends branch.Slots slot branch.Ends.[slot - 1]
            branch.Ends.[slot - 1] <- branch.Ends.[slot - 1] - child.Size
            branch.Slots <- branch.Slots + 1

        if branch.Slots < Node.Capacity then
            add branch slot
        else
            let middle = splitPoint branch.Slots slot
            let moved = branch.Slots - middle
            let room = Node.roomFor (moved + 1)
            let right =
                Branch<'T>(token, Array.zeroCreate room, Array.zeroCreate room, Array.zeroCreate room, moved)

            if moved = 0 then
                right.Children.[0] <- child
                right.Dividers.[0] <- divider
                right.Ends.[0] <- child.Size
                right.Slots <- 1
                branch.Ends.[slot - 1] <- branch.Ends.[slot - 1] - child.Size
            else
                ownDividers branch branch.Slots
                Array.Copy(branch.Children, middle, right.Children, 0, moved)
                Array.Copy(branch.Dividers, middle, right.Dividers, 0, moved)
                let before = branch.Ends.[middle - 1]
                for index in 0 .. moved - 1 do
                    right.Ends.[index] <- branch.Ends.[middle + index] - before
                Array.Clear(branch.Children, middle, moved)
                Array.Clear(branch.Dividers, middle, moved)
                branch.Slots <- middle
                if slot <= middle then add branch slot else add right (slot - middle)

            splitOff <- ValueSome(struct (right.Dividers.[0], right :> Node<'T>))

    let rec insert (node: Node<'T>) item replace : Node<'T> =
        match node with
        | :? Branch<'T> as branch ->
            let slot = Search.childOf comparer branch item
            let before = branch.Children.[slot]
            let child = insert before item replace

            if changedSize = 0 && obj.ReferenceEquals(child, before) then
                node
            else
                let branch = ownBranch branch
                branch.Children.[slot] <- child
                addToEnds branch slot changedSize
                match splitOff with
                | ValueNone -> ()
                | ValueSome(struct (divider, right)) ->
                    splitOff <- ValueNone
                    insertChild branch (slot + 1) divider right
                branch
        | node ->
            let leaf = node :?> Leaf<'T>
            match Search.slotOf comparer leaf.Items 0 leaf.Slots item with
            | slot when slot >= 0 ->
                if replace then
                    let leaf = ownLeaf leaf leaf.Slots
                    leaf.Items.[slot] <- item
                    leaf
                else
                    node
            | missing ->
                changedSize <- 1
                insertItem leaf ~~~missing item

    let removeChild (branch: Branch<'T>) slot =
        ownDividers branch branch.Slots
        // The previous child, if any, already ends where the removed one did.
        Node.removeAt branch.Children branch.Slots slot
        Node.removeAt branch.Dividers branch.Slots slot
        Node.removeAt branch.Ends branch.Slots slot
        branch.Slots <- branch.Slots - 1

    let joined (left: Node<'T>) divider (right: Node<'T>) : Node<'T> =
        let slots = left.Slots + right.Slots
        let room = Node.roomFor slots

        match left, right with
        | (:? Leaf<'T> as left), (:? Leaf<'T> as right) ->
            let items = Node.resized left.Items left.Slots room
            Array.Copy(right.Items, 0, items, left.Slots, right.Slots)
            Leaf<'T>(token, items, slots)
        | _ ->
            let left, right = left :?> Branch<'T>, right :?> Branch<'T>
            let children = Node.resized left.Children left.Slots room
            let dividers = Node.resized left.Dividers left.Slots room
            let ends = Node.resized left.Ends left.Slots room
            Array.Copy(right.Children, 0, children, left.Slots, right.Slots)
            Array.Copy(right.Dividers, 0, dividers, left.Slots, right.Slots)
            dividers.[left.Slots] <- divider
            for slot in 0 .. right.Slots - 1 do
                ends.[left.Slots + slot] <- left.Size + right.Ends.[slot]
            Branch<'T>(token, children, dividers, ends, slots)

    /// Merges a thinned child into a neighbor when the result has room to grow.
    let mergeChild (branch: Branch<'T>) slot =
        let fits first =
            first >= 0
            && first + 1 < branch.Slots
            && branch.Children.[first].Slots + branch.Children.[first + 1].Slots <= Node.Capacity * 3 / 4

        let merge first =
            let second = first + 1
            branch.Children.[first] <- joined branch.Children.[first] branch.Dividers.[second] branch.Children.[second]
            branch.Ends.[first] <- branch.Ends.[second]
            removeChild branch second

        if branch.Children.[slot].Slots = 0 then removeChild branch slot
        elif branch.Children.[slot].Slots > Node.Capacity / 2 then ()
        elif fits (slot - 1) then merge (slot - 1)
        elif fits slot then merge slot

    let rec remove (node: Node<'T>) item : Node<'T> =
        match node with
        | :? Branch<'T> as branch ->
            let slot = Search.childOf comparer branch item
            let child = remove branch.Children.[slot] item

            if changedSize = 0 then
                node
            else
                let branch = ownBranch branch
                branch.Children.[slot] <- child
                addToEnds branch slot changedSize
                mergeChild branch slot
                branch
        | node ->
            let leaf = node :?> Leaf<'T>
            match Search.slotOf comparer leaf.Items 0 leaf.Slots item with
            | slot when slot >= 0 ->
                changedSize <- -1
                let leaf = ownLeaf leaf leaf.Slots
                Node.removeAt leaf.Items leaf.Slots slot
                leaf.Slots <- leaf.Slots - 1
                leaf
            | _ -> node

    let rec withoutEmptyLevels (node: Node<'T>) : Node<'T> =
        match node with
        | node when node.Slots = 0 -> null
        | :? Branch<'T> as branch when branch.Slots = 1 -> withoutEmptyLevels branch.Children.[0]
        | node -> node

    let add item replace =
        changedSize <- 0

        if isNull root then
            let items = Array.zeroCreate (Node.roomFor 1)
            items.[0] <- item
            root <- Leaf<'T>(token, items, 1)
            true
        else
            let left = insert root item replace

            root <-
                match splitOff with
                | ValueNone -> left
                | ValueSome(struct (divider, right)) ->
                    splitOff <- ValueNone
                    let room = Node.roomFor 2
                    let children, dividers, ends = Array.zeroCreate room, Array.zeroCreate room, Array.zeroCreate room
                    children.[0] <- left
                    children.[1] <- right
                    dividers.[1] <- divider
                    ends.[0] <- left.Size
                    ends.[1] <- left.Size + right.Size
                    Branch<'T>(token, children, dividers, ends, 2)

            changedSize <> 0

    member _.Count = if isNull root then 0 else root.Size

    /// The stored item that compares equal.
    member _.TryFind(item: 'T) = Search.tryFind comparer root item

    /// The first stored item that does not sort before `item`.
    member this.TryFindFrom(item: 'T) =
        let position = Search.positionOf comparer root item
        let position = if position < 0 then ~~~position else position
        if position >= this.Count then
            ValueNone
        else
            let struct (leaf, offset) = Search.leafAt root position
            ValueSome leaf.Items.[offset]

    /// Adds an item unless an equal one is stored.
    member _.Add(item: 'T) : bool = add item false

    /// Adds an item or replaces the equal one.
    member _.Set(item: 'T) : unit = add item true |> ignore

    member _.Remove(item: 'T) : bool =
        changedSize <- 0
        if not (isNull root) then
            let changed = remove root item
            if changedSize <> 0 then root <- withoutEmptyLevels changed
        changedSize <> 0

    /// Publishes the current contents. Later changes copy nodes again. The
    /// source itself is returned when nothing changed.
    member _.ToImmutable() : SortedIndex<'T> =
        if obj.ReferenceEquals(root, sourceRoot) then
            source
        else
            token <- obj ()
            SortedIndex<'T>(comparer, root)

/// An immutable sorted set stored as a B+-tree with subtree counts, so items
/// can be found both by order and by position. Changes share untouched nodes.
and [<Sealed>] SortedIndex<'T> internal (comparer: IComparer<'T>, root: Node<'T>) =
    member private _.Root = root
    member _.Count = if isNull root then 0 else root.Size
    member _.IsEmpty = isNull root

    member this.Item
        with get (position: int) : 'T =
            if position < 0 || position >= this.Count then
                raise (ArgumentOutOfRangeException(nameof position))

            let struct (leaf, offset) = Search.leafAt root position
            leaf.Items.[offset]

    /// The position of an equal item, or the complement of the position at
    /// which it would be inserted.
    member _.IndexOf(item: 'T) = Search.positionOf comparer root item

    /// The stored item that compares equal.
    member _.TryFind(item: 'T) = Search.tryFind comparer root item
    member this.Contains(item: 'T) = (this.TryFind item).IsSome

    member this.ToBuilder() = SortedIndexBuilder<'T>(comparer, root, this)

    /// Adds an item unless an equal one is stored.
    member this.Add(item: 'T) =
        let builder = this.ToBuilder()
        builder.Add item |> ignore
        builder.ToImmutable()

    member this.Remove(item: 'T) =
        let builder = this.ToBuilder()
        builder.Remove item |> ignore
        builder.ToImmutable()

    /// The items at positions `first` up to but excluding `afterLast`.
    member _.Range(first: int, afterLast: int) : 'T seq =
        seq {
            let mutable position = first
            while position < afterLast do
                let struct (leaf, offset) = Search.leafAt root position
                let length = min (leaf.Slots - offset) (afterLast - position)
                for slot in offset .. offset + length - 1 do
                    yield leaf.Items.[slot]
                position <- position + length
        }

    /// Whether both hold the same items under this index's order.
    member this.SetEquals(other: SortedIndex<'T>) =
        this.Count = other.Count
        && Seq.forall2 (fun left right -> comparer.Compare(left, right) = 0) this other

    interface IEnumerable<'T> with
        member this.GetEnumerator() = this.Range(0, this.Count).GetEnumerator()

    interface IEnumerable with
        member this.GetEnumerator() = (this.Range(0, this.Count) :> IEnumerable).GetEnumerator()

[<RequireQualifiedAccess>]
module SortedIndex =
    let empty comparer = SortedIndex<'T>(comparer, null)

    /// Packs strictly ascending items without comparing them.
    let ofSorted comparer (items: 'T array) =
        let published = obj ()

        let rec branches (level: struct ('T * Node<'T>) array) =
            match level with
            | [||] -> null
            | [| struct (_, root) |] -> root
            | _ ->
                level
                |> Array.chunkBySize Node.Capacity
                |> Array.map (fun children ->
                    let ends = children |> Array.map (fun struct (_, child) -> child.Size)
                    for slot in 1 .. ends.Length - 1 do
                        ends.[slot] <- ends.[slot] + ends.[slot - 1]
                    let dividers = children |> Array.map (fun struct (divider, _) -> divider)
                    let nodes = children |> Array.map (fun struct (_, child) -> child)
                    struct (dividers.[0], Branch<'T>(published, nodes, dividers, ends, nodes.Length) :> Node<'T>))
                |> branches

        let root =
            items
            |> Array.chunkBySize Node.Capacity
            |> Array.map (fun items -> struct (items.[0], Leaf<'T>(published, items, items.Length) :> Node<'T>))
            |> branches

        SortedIndex<'T>(comparer, root)
