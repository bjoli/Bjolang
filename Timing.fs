(* This Source Code Form is subject to the terms of the Mozilla Public
 * License, v. 2.0. If a copy of the MPL was not distributed with this
 * file, You can obtain one at http://mozilla.org/MPL/2.0/.
 *
 * As a special exception to the Mozilla Public License, version 2.0, if you
 * compile your application source code and portions of this software are
 * embedded into the generated object code or executable form as a normal
 * consequence of the compilation process (such as inline functions,
 * templates, generics, or macros), you may redistribute such embedded portions
 * in such object code or executable form without complying with the source code
 * availability requirements or notice obligations of Section 3 of the MPL 2.0.
 *)

/// Where a compilation's wall-clock time went.
///
/// Off unless `BJOLANG_TIMING` is set, and cheap enough when it is that a phase
/// may be wrapped without a second thought — one `Stopwatch` timestamp per
/// call, and a dictionary update.
///
/// Accumulating rather than logging each entry: a phase that runs once per
/// module runs many times per build, and what a reader wants is the total for
/// the phase, with the count beside it so a slow phase and a frequent one can
/// be told apart. Process start is included as its own line, because on a build
/// this small the runtime's own startup is a real part of the answer and
/// leaving it out makes every measured phase look bigger than it is.
module Bjolang.Timing

open System
open System.Collections.Concurrent
open System.Diagnostics

let enabled =
    match Environment.GetEnvironmentVariable "BJOLANG_TIMING" with
    | null | "" | "0" -> false
    | _ -> true

/// Elapsed since this process started, which is what every measurement is
/// relative to. Read at module init, so it excludes only the runtime's own
/// bootstrap. A server restarts it for each compile: see `restart`.
let mutable private processStart = Stopwatch.StartNew()

/// The garbage collector's totals when `restart` last ran: pause time, the
/// collection count of each generation, and the bytes allocated. The report
/// gives what was added since.
let mutable private gcStart = TimeSpan.Zero, 0, 0, 0, 0L

/// How many exceptions have been thrown since `restart`, caught or not.
/// Counted only while timing is on.
let private thrown = ref 0L

do
    if enabled then
        AppDomain.CurrentDomain.FirstChanceException.Add(fun _ ->
            System.Threading.Interlocked.Increment(&thrown.contents) |> ignore)

/// Total milliseconds, call count and bytes allocated, by phase name. The
/// bytes are those the calling thread allocated during the phase.
///
/// Concurrent because dependency compilation is meant to become parallel, and a
/// measurement that stops being valid the moment it would be useful is not
/// worth taking.
let private totals = ConcurrentDictionary<string, float * int * int64>()

/// The order phases were first seen in, which is the order they are reported
/// in. Alphabetical would put "Type checking" before "Parsing"; the order the
/// compiler actually ran them is what a reader is holding in their head.
let private order = ConcurrentQueue<string>()

let private record (name: string) (ms: float) (bytes: int64) =
    let mutable added = false

    totals.AddOrUpdate(
        name,
        (fun _ ->
            added <- true
            ms, 1, bytes),
        fun _ (total, count, allocated) -> total + ms, count + 1, allocated + bytes
    )
    |> ignore

    if added then order.Enqueue name

/// Times `f` under `name`, and hands back what it returned.
///
/// The result is passed through rather than discarded so that this can be
/// wrapped around an existing expression without restructuring it, and the
/// timing is recorded even when `f` throws — a phase that fails after two
/// seconds is exactly the one worth knowing about.
let phase (name: string) (f: unit -> 'a) : 'a =
    if not enabled then
        f ()
    else
        let sw = Stopwatch.StartNew()
        let before = GC.GetAllocatedBytesForCurrentThread()

        try
            f ()
        finally
            record name sw.Elapsed.TotalMilliseconds (GC.GetAllocatedBytesForCurrentThread() - before)

/// Records a duration measured elsewhere — for a phase whose start and end are
/// not one call, such as a background pre-warm.
let note (name: string) (ms: float) = if enabled then record name ms 0L

/// Prints the breakdown. Called once, as the compiler exits.
///
/// To stderr, so that a timed build can still have its stdout piped somewhere
/// that expects only the compiler's ordinary output.
let report () =
    if enabled then
        let lines =
            order
            |> Seq.distinct
            |> Seq.choose (fun name ->
                match totals.TryGetValue name with
                | true, (ms, count, bytes) -> Some(name, ms, count, bytes)
                | _ -> None)
            |> List.ofSeq

        let width =
            lines |> List.fold (fun acc (name: string, _, _, _) -> max acc name.Length) 8

        eprintfn ""
        eprintfn "=== Timing ==="

        for (name, ms, count, bytes) in lines do
            let times = if count = 1 then "" else $"  (x%d{count})"
            let allocated = if bytes = 0L then "" else sprintf "  %.1f MB" (float bytes / 1048576.0)
            eprintfn "%-*s %8.1f ms%s%s" width name ms allocated times

        let pauses, gen0, gen1, gen2, allocated = gcStart
        eprintfn "%-*s %8.1f ms" width "wall clock" processStart.Elapsed.TotalMilliseconds
        eprintfn "%-*s %8.1f ms  (gen0 %d, gen1 %d, gen2 %d; %.0f MB allocated)" width "gc pauses" ((GC.GetTotalPauseDuration() - pauses).TotalMilliseconds) (GC.CollectionCount 0 - gen0) (GC.CollectionCount 1 - gen1) (GC.CollectionCount 2 - gen2) (float (GC.GetTotalAllocatedBytes false - allocated) / 1048576.0)
        eprintfn "%-*s %8d" width "exceptions thrown" thrown.Value

/// Forgets the phases recorded so far and restarts the clock and the garbage
/// collector's totals. A server calls this before each compile, so that the
/// report is about that compile alone.
let restart () =
    totals.Clear()
    order.Clear()
    thrown.Value <- 0L
    processStart <- Stopwatch.StartNew()
    gcStart <- GC.GetTotalPauseDuration(), GC.CollectionCount 0, GC.CollectionCount 1, GC.CollectionCount 2, GC.GetTotalAllocatedBytes false
