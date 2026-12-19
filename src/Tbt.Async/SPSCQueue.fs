/// Single-Producer Single-Consumer lock-free queue for async message passing.
/// Based on Lamport's bounded queue with cache-line padding to avoid false sharing.
namespace Tbt.Async
#nowarn "9"

open System
open System.Runtime.InteropServices
open System.Threading

/// 64-byte value-type wrapper to keep producer/consumer indices on separate cache lines.
[<Struct; StructLayout(LayoutKind.Explicit, Size = 64)>]
type internal PaddedInt64 =
    [<FieldOffset(0)>]
    val mutable Value: int64

/// Single-producer, single-consumer bounded lock-free queue.
/// Thread-safe for exactly one producer thread and one consumer thread.
/// Uses power-of-2 sizing for fast modulo via bitwise AND.
[<Sealed>]
type SPSCQueue<'T>(capacity: int) =
    do
        if capacity <= 0 || (capacity &&& (capacity - 1)) <> 0 then
            invalidArg "capacity" "Capacity must be a positive power of 2"

    let buffer: 'T[] = Array.zeroCreate capacity
    let mask = capacity - 1

    // Producer writes head, consumer reads head
    let mutable head = PaddedInt64()

    // Consumer writes tail, producer reads tail
    let mutable tail = PaddedInt64()

    /// Number of elements currently in the queue (approximate, may be stale).
    member _.Count =
        let h = Volatile.Read(&head.Value)
        let t = Volatile.Read(&tail.Value)
        int (h - t)

    /// Capacity of the queue.
    member _.Capacity = capacity

    /// Try to enqueue an item. Returns false if the queue is full.
    /// MUST be called only from the producer thread.
    member _.TryEnqueue(item: 'T) =
        let currentHead = head.Value
        let currentTail = Volatile.Read(&tail.Value)

        // Check if queue is full: head is one lap ahead of tail
        if currentHead - currentTail >= int64 capacity then
            false
        else
            let index = int (currentHead &&& int64 mask)
            buffer.[index] <- item
            // Release barrier: ensure item write completes before head increment
            Volatile.Write(&head.Value, currentHead + 1L)
            true

    /// Try to dequeue an item. Returns None if the queue is empty.
    /// MUST be called only from the consumer thread.
    member _.TryDequeue() =
        let currentTail = tail.Value
        let currentHead = Volatile.Read(&head.Value)

        // Check if queue is empty
        if currentTail >= currentHead then
            None
        else
            let index = int (currentTail &&& int64 mask)
            let item = buffer.[index]
            buffer.[index] <- Unchecked.defaultof<'T>  // help GC
            // Release barrier: ensure item read completes before tail increment
            Volatile.Write(&tail.Value, currentTail + 1L)
            Some item

    /// Dequeue multiple items into a span. Returns the number of items dequeued.
    /// MUST be called only from the consumer thread.
    member _.TryDequeueBatch(destination: Span<'T>, maxCount: int) =
        let limit = min maxCount destination.Length
        if limit <= 0 then 0
        else
            let currentTail = tail.Value
            let currentHead = Volatile.Read(&head.Value)
            let available = currentHead - currentTail
            if available <= 0L then 0
            else
                let count = int (min (int64 limit) available)
                let mutable i = 0
                // Stop after draining available elements; commit tail once for the whole batch.
                while i < count do
                    let index = int ((currentTail + int64 i) &&& int64 mask)
                    destination.[i] <- buffer.[index]
                    buffer.[index] <- Unchecked.defaultof<'T>  // help GC
                    i <- i + 1
                // Release barrier: ensure item reads complete before tail increment
                Volatile.Write(&tail.Value, currentTail + int64 count)
                count

    /// Peek at the head item without dequeuing. Returns None if empty.
    /// MUST be called only from the consumer thread.
    member _.TryPeek() =
        let currentTail = tail.Value
        let currentHead = Volatile.Read(&head.Value)

        if currentTail >= currentHead then
            None
        else
            let index = int (currentTail &&& int64 mask)
            Some buffer.[index]
