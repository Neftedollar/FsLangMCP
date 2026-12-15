module FsLangMcp.BoundedCache

/// FIFO by default. Grouped caches refresh on reads and evict the least
/// recently used entry in a full group before applying the overall limit.
type internal BoundedCache<'K, 'V when 'K: equality>(maxSize: int, ?groupLimit: int * ('K -> string)) =
    do
        if maxSize <= 0 then
            invalidArg (nameof maxSize) "Cache capacity must be positive."

        match groupLimit with
        | Some (limit, _) when limit <= 0 -> invalidArg (nameof groupLimit) "Group capacity must be positive."
        | _ -> ()

    let dict = System.Collections.Generic.Dictionary<'K, 'V>()
    let order = System.Collections.Generic.LinkedList<'K>()

    let nodes =
        System.Collections.Generic.Dictionary<'K, System.Collections.Generic.LinkedListNode<'K>>()

    let lockObj = obj ()

    let remove key =
        if dict.Remove(key) then
            order.Remove(nodes[key])
            nodes.Remove(key) |> ignore
            true
        else
            false

    let evictWithinGroup key =
        match groupLimit with
        | None -> ()
        | Some (limit, groupOf) ->
            // Only scan on insertion. No secondary index to retain evicted groups.
            let group = groupOf key
            let siblings =
                order
                |> Seq.filter (fun k -> groupOf k = group)
                |> Seq.truncate limit
                |> Seq.toArray

            if siblings.Length = limit then
                remove siblings[0] |> ignore

    member _.TryGet(key: 'K) : 'V option =
        lock lockObj (fun () ->
            match dict.TryGetValue(key) with
            | true, v ->
                if groupLimit.IsSome then
                    let node = nodes[key]
                    order.Remove(node)
                    order.AddLast(node)

                Some v
            | _ -> None)

    member _.Set(key: 'K, value: 'V) =
        lock lockObj (fun () ->
            if not (dict.ContainsKey(key)) then
                evictWithinGroup key

                if dict.Count >= maxSize then
                    remove order.First.Value |> ignore

                nodes[key] <- order.AddLast(key)

            dict[key] <- value)

    member _.Clear() =
        lock lockObj (fun () ->
            dict.Clear()
            order.Clear()
            nodes.Clear())

    /// Remove a single key. Returns true if the key existed; false otherwise.
    member _.TryRemove(key: 'K) : bool =
        lock lockObj (fun () -> remove key)

    member _.Count = lock lockObj (fun () -> dict.Count)
