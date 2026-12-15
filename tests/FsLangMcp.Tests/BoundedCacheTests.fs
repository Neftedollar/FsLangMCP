module FsLangMcp.Tests.BoundedCacheTests

open System
open FsLangMcp.BoundedCache
open Xunit
open System.Threading.Tasks

[<Fact>]
let ``Replacing old project sweeps does not evict an unrelated warm project at capacity`` () =
    let cache = BoundedCache<string * int, int>(3, groupLimit = (2, fst))
    cache.Set(("other", 0), 7)
    cache.Set(("edited", 1), 1)
    cache.Set(("edited", 2), 2)
    cache.Set(("edited", 1), 11)
    cache.Set(("edited", 3), 3)
    Assert.Equal(Some 7, cache.TryGet(("other", 0)))
    Assert.Equal(None, cache.TryGet(("edited", 1)))
    Assert.Equal(Some 2, cache.TryGet(("edited", 2)))
    Assert.Equal(Some 3, cache.TryGet(("edited", 3)))
    cache.Set(("new", 0), 9)
    Assert.Equal(3, cache.Count)
    Assert.Equal(None, cache.TryGet(("other", 0)))

[<Fact>]
let ``Reading a grouped entry keeps it available for an immediate undo`` () =
    let cache = BoundedCache<string * int, int>(3, groupLimit = (2, fst))
    cache.Set(("a", 1), 10)
    cache.Set(("a", 2), 20)
    Assert.Equal(Some 10, cache.TryGet(("a", 1)))
    cache.Set(("a", 3), 30)
    Assert.Equal(Some 10, cache.TryGet(("a", 1)))
    Assert.Equal(None, cache.TryGet(("a", 2)))
    Assert.Equal(Some 30, cache.TryGet(("a", 3)))

[<Fact>]
let ``TryGet on empty cache returns None`` () =
    let cache = BoundedCache<string, int>(3)
    Assert.Equal(None, cache.TryGet("x"))

[<Fact>]
let ``Set and TryGet round-trips value`` () =
    let cache = BoundedCache<string, int>(3)
    cache.Set("a", 1)
    Assert.Equal(Some 1, cache.TryGet("a"))

[<Fact>]
let ``FIFO eviction at capacity`` () =
    let cache = BoundedCache<string, int>(2)
    cache.Set("a", 1)
    cache.Set("b", 2)
    cache.Set("c", 3) // evicts "a"
    Assert.Equal(None, cache.TryGet("a"))
    Assert.Equal(Some 2, cache.TryGet("b"))
    Assert.Equal(Some 3, cache.TryGet("c"))

[<Fact>]
let ``Update existing key preserves value`` () =
    let cache = BoundedCache<string, int>(3)
    cache.Set("a", 1)
    cache.Set("a", 99)
    Assert.Equal(Some 99, cache.TryGet("a"))

[<Fact>]
let ``Update existing key preserves original eviction order`` () =
    // capacity 2: a→b inserted, a updated, then c inserted → evicts a (oldest insertion)
    let cache = BoundedCache<string, int>(2)
    cache.Set("a", 1)
    cache.Set("b", 2)
    cache.Set("a", 99) // update value; eviction order must NOT change
    cache.Set("c", 3) // triggers eviction — must evict "a", not "b"
    Assert.Equal(None, cache.TryGet("a")) // evicted (was oldest)
    Assert.Equal(Some 2, cache.TryGet("b")) // retained
    Assert.Equal(Some 3, cache.TryGet("c")) // just inserted

[<Fact>]
let ``Clear empties the cache`` () =
    let cache = BoundedCache<string, int>(3)
    cache.Set("a", 1)
    cache.Set("b", 2)
    cache.Clear()
    Assert.Equal(None, cache.TryGet("a"))
    Assert.Equal(None, cache.TryGet("b"))

[<Fact>]
let ``TryRemove does not let stale order entries exceed capacity`` () =
    let cache = BoundedCache<string, int>(2)
    cache.Set("a", 1)
    cache.Set("b", 2)
    Assert.True(cache.TryRemove("a"))
    cache.Set("c", 3)
    cache.Set("d", 4)
    Assert.Equal(2, cache.Count)
    Assert.Equal(None, cache.TryGet("b"))
    Assert.Equal(Some 3, cache.TryGet("c"))
    Assert.Equal(Some 4, cache.TryGet("d"))

[<Fact>]
let ``Reinserted key keeps its new FIFO position after TryRemove`` () =
    let cache = BoundedCache<string, int>(2)
    cache.Set("a", 1)
    cache.Set("b", 2)
    Assert.True(cache.TryRemove("a"))
    cache.Set("a", 10)
    cache.Set("c", 3)
    Assert.Equal(None, cache.TryGet("b"))
    Assert.Equal(Some 10, cache.TryGet("a"))
    Assert.Equal(Some 3, cache.TryGet("c"))

[<Fact>]
let ``Non-positive capacity is rejected`` () =
    Assert.Throws<ArgumentException>(fun () -> BoundedCache<string, int>(0) |> ignore)
    |> ignore

[<Fact>]
let ``Capacity-1 cache evicts on each new key`` () =
    let cache = BoundedCache<int, string>(1)
    cache.Set(1, "one")
    cache.Set(2, "two")
    Assert.Equal(None, cache.TryGet(1))
    Assert.Equal(Some "two", cache.TryGet(2))

[<Fact>]
let ``Concurrent Set and TryGet does not throw`` () : Task =
    task {
        let cache = BoundedCache<int, int>(50)

        let writers =
            Array.init 10 (fun i ->
                Task.Run(fun () ->
                    for j in 0..99 do
                        cache.Set(i * 100 + j, j)))

        let readers =
            Array.init 5 (fun _ ->
                Task.Run(fun () ->
                    for k in 0..499 do
                        cache.TryGet(k) |> ignore))

        do! Task.WhenAll(Array.append writers readers)
    // No exception = pass
    }
