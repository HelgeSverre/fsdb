module Fsdb.Tests.SortedIndexTests

open System
open System.Collections.Generic
open Expecto
open Fsdb

/// Items are equal by key alone, so replacing one is observable.
let private byKey = Comparer<struct (int * int)>.Create(fun (struct (left, _)) (struct (right, _)) -> compare left right)

let private key (struct (key, _)) = key

let private expectModel (model: SortedDictionary<int, int>) (index: SortedIndex<struct (int * int)>) =
    let expected = model |> Seq.map (fun (KeyValue(key, value)) -> struct (key, value)) |> Array.ofSeq
    Expect.equal index.Count expected.Length "count"
    Expect.sequenceEqual index expected "order"

    for position in 0 .. 7 .. expected.Length - 1 do
        Expect.equal index.[position] expected.[position] "item by position"
        Expect.equal (index.IndexOf expected.[position]) position "position of an item"

    if expected.Length > 0 then
        let first, afterLast = expected.Length / 3, expected.Length * 2 / 3 + 1
        Expect.sequenceEqual (index.Range(first, afterLast)) expected.[first .. afterLast - 1] "range"

/// One batch of random changes, applied to the model and to a builder.
let private changeBoth (random: Random) keySpace changes addShare (model: SortedDictionary<int, int>) (index: SortedIndex<_>) =
    let builder: SortedIndexBuilder<struct (int * int)> = index.ToBuilder()

    for value in 1 .. changes do
        let key = random.Next keySpace
        let item = struct (key, value)

        if random.NextDouble() < addShare then
            if random.Next 4 = 0 then
                model.[key] <- value
                builder.Set item
            else
                Expect.equal (builder.Add item) (model.TryAdd(key, value)) "whether an add changed the index"
        else
            Expect.equal (builder.Remove item) (model.Remove key) "whether a removal changed the index"

        Expect.equal builder.Count model.Count "running count"

    builder.ToImmutable()

let tests =
    testList
        "sorted index"
        [ testCase "random batches match a sorted dictionary and leave earlier roots unchanged"
          <| fun _ ->
              for seed in 1 .. 12 do
                  let random = Random seed
                  let keySpace = [| 40; 700; 20000 |].[seed % 3]
                  let model = SortedDictionary<int, int>()
                  let mutable index = SortedIndex.empty byKey
                  let snapshots = ResizeArray()

                  // Growing, balanced and shrinking phases reach splits, merges and an empty root.
                  for addShare in [ 0.9; 0.9; 0.5; 0.5; 0.1; 0.0; 0.7 ] do
                      for _ in 1..6 do
                          snapshots.Add(index, Array.ofSeq index)
                          index <- changeBoth random keySpace (random.Next 900) addShare model index
                          expectModel model index

                  for snapshot, contents in snapshots do
                      Expect.sequenceEqual snapshot contents "a published index never changes"

          testCase "runs of ascending, descending and interleaved keys stay sorted"
          <| fun _ ->
              let count = 5000
              let orders =
                  [ [| 0 .. count - 1 |]
                    [| count - 1 .. -1 .. 0 |]
                    Array.init count (fun index -> if index % 2 = 0 then index else count - (if count % 2 = 0 then 0 else 1) - index) ]

              for order in orders do
                  let builder = (SortedIndex.empty byKey).ToBuilder()
                  for key in order do
                      builder.Add(struct (key, key)) |> ignore
                  let expected = order |> Array.distinct |> Array.sort
                  let index = builder.ToImmutable()
                  Expect.sequenceEqual (index |> Seq.map key) expected "keys in order"

                  for key in order do
                      builder.Remove(struct (key, 0)) |> ignore
                  Expect.isTrue (builder.ToImmutable().IsEmpty) "all keys removed"
                  Expect.equal index.Count expected.Length "the published index keeps its keys"

          testCase "packed indexes accept the same changes as grown ones"
          <| fun _ ->
              for count in [ 0; 1; 31; 32; 33; 1024; 1025; 40000 ] do
                  let model = SortedDictionary<int, int>()
                  for key in 0 .. count - 1 do
                      model.[key * 3] <- key
                  let packed = SortedIndex.ofSorted byKey [| for KeyValue(key, value) in model -> struct (key, value) |]
                  expectModel model packed
                  changeBoth (Random count) (count * 3 + 9) 3000 0.5 model packed |> expectModel model
                  Expect.equal packed.Count count "the packed index is unchanged"

          testCase "single changes return the same index when nothing changes"
          <| fun _ ->
              let index = SortedIndex.ofSorted byKey [| for key in 0 .. 99 -> struct (key * 2, key) |]
              Expect.isTrue (obj.ReferenceEquals(index, index.Add(struct (4, -1)))) "an equal item is stored"
              Expect.isTrue (obj.ReferenceEquals(index, index.Remove(struct (5, 0)))) "no equal item is stored"
              Expect.equal (index.TryFind(struct (4, -1))) (ValueSome(struct (4, 2))) "the stored item is returned"
              Expect.equal (index.TryFind(struct (5, 0))) ValueNone "a missing key"
              Expect.equal (index.IndexOf(struct (5, 0))) ~~~3 "the insertion position"
              Expect.equal ((index.Add(struct (5, 7))).[3]) (struct (5, 7)) "the added item"
              Expect.isTrue (index.SetEquals((index.Add(struct (5, 7))).Remove(struct (5, 0)))) "equal contents"
              Expect.throws (fun () -> index.[100] |> ignore) "a position past the end" ]
