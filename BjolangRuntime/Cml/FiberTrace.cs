/* This Source Code Form is subject to the terms of the Mozilla Public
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
 */

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Bjoml;

/// <summary>
/// An awaiter that can say what a fiber parked on it waits for: a channel, a
/// timer node, a promise. Read only when the trace is on.
/// </summary>
internal interface ITraceAwaiter
{
    object? TraceTarget { get; }
}

/// <summary>
/// The fiber trace: every frame of every fiber that is suspended now, with
/// where it waits and on what.
///
/// Off unless <c>BJO_FIBER_TRACE</c> is set in the environment. Every hook
/// tests <see cref="Enabled"/>, which reads two <c>static readonly</c> fields.
/// When the JIT recompiles a method at tier 1, it reads such a field as a
/// constant, so with the trace off the test and the call after it are removed
/// from the hot paths.
///
/// Native AOT has no tier 1, and reads a field set from the environment at
/// every test: 5 to 8 % of a channel rendezvous. So <see cref="IsSupported"/>
/// is a feature switch, and the Native AOT build sets it to false. ILCompiler
/// then reads <see cref="Enabled"/> as false and removes the hooks. A native
/// executable has no fiber trace; the <c>.exe</c> built beside it has.
///
/// # What is recorded
///
/// A fiber is a chain of suspended async frames. The .NET runtime unwinds them
/// before it parks the innermost one, so the trace records a fiber, not its
/// frames:
///
/// - **Key.** A fiber is keyed by its <c>FiberCore</c>, or by a key of
///   <c>Bjo.RunToCompletion</c>'s own. <see cref="EnterFiber"/> sets the key of
///   the fiber running on this thread.
/// - **Frames.** An awaiter that will park calls <see cref="NoteFrames"/> from
///   <c>IsCompleted</c>, while the frames are still on the stack. Only the async
///   frames are kept; a frame resumed by the runtime has the frames it was
///   parked under appended (<c>Logical</c>).
/// - **Park and resume.** <see cref="Parked"/> records the frames and the
///   event, timer or promise the fiber waits on; <see cref="Resumed"/> marks it
///   running; <see cref="Ended"/> removes it.
///
/// The report builds each fiber's chain of frames from that record.
/// </summary>
[NonUserCode]
public static class FiberTrace
{
    /// The feature switch that a Native AOT build sets to false.
    public const string SupportedSwitch = "Bjolang.FiberTrace.IsSupported";

    private static readonly bool s_supported =
        !AppContext.TryGetSwitch(SupportedSwitch, out bool supported) || supported;

    private static readonly bool s_enabled = IsOn(Environment.GetEnvironmentVariable("BJO_FIBER_TRACE"));

    /// <summary>
    /// Can the trace be turned on in this build? A constant false where the
    /// switch is set to false at the build, as a Native AOT build sets it.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.FeatureSwitchDefinition(SupportedSwitch)]
    public static bool IsSupported => s_supported;

    /// <summary>Is the trace on? Read once, at start-up.</summary>
    public static bool Enabled
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => IsSupported && s_enabled;
    }

    private static bool IsOn(string? value) =>
        value is not null && value != "" && value != "0"
        && !value.Equals("false", StringComparison.OrdinalIgnoreCase);

    /// <summary>One suspended frame.</summary>
    [NonUserCode]
    public sealed class Frame
    {
        /// <summary>The box: what resumes the frame, and its promise for a called frame.</summary>
        public object Box = null!;

        /// <summary>The source place of the await, as <see cref="Site"/> writes it.</summary>
        public Site Site = null!;

        /// <summary>
        /// What the frame waits on: a channel, a channel's send side, a timer
        /// node, a promise, an event, or a .NET awaiter. Null when nothing
        /// was found.
        /// </summary>
        public object? Target;

        /// <summary>The fiber's dynamic environment when the frame suspended.</summary>
        public object? Context;

        /// <summary><see cref="Stopwatch.GetTimestamp"/> when it suspended.</summary>
        public long Since;

        /// <summary>
        /// A thread that parked itself, as a <c>defun</c> does in
        /// <c>sync/blocking</c> or at the close of a scope, rather than a
        /// fiber's frame.
        /// </summary>
        public bool IsThread;
    }

    /// <summary>
    /// A place in the source. <see cref="Text"/> is the place as a person
    /// reads it; <see cref="InBjolang"/> says whether it is in a .bjo file, so
    /// the report can leave out frames of the runtime.
    /// </summary>
    [NonUserCode]
    public sealed class Site
    {
        public readonly string Text;
        public readonly bool InBjolang;

        public Site(string text, bool inBjolang) { Text = text; InBjolang = inBjolang; }
    }

    private static readonly ConcurrentDictionary<object, Frame> s_parked = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// How many frames have suspended or resumed since the start. Tells a
    /// watcher whether anything happened between two of its looks.
    /// </summary>
    private static long s_progress;

    public static long Progress => Interlocked.Read(ref s_progress);

    /// <summary>
    /// The event of the sync that this thread is starting, set by the sync and
    /// taken by the park after it. The awaiter of a <c>choose</c> does not keep
    /// its event, so this is how the trace learns what a choose waits on.
    /// </summary>
    [ThreadStatic] private static object? t_event;

    /// <summary>Called by a sync when the trace is on, before its awaiter parks.</summary>
    public static void NoteEvent(object ev) => t_event = ev;

    // ---- fibers -----------------------------------------------------------
    //
    // A fiber is a chain of Runtime Async frames. After a resume only the
    // innermost of them is on the stack; the others are continuations the
    // runtime holds. So the trace keeps each fiber's frames from one park to
    // the next:
    // - At a park, the async frames on the stack, read by the awaiter in
    //   `IsCompleted` (`NoteFrames`), are the fiber's innermost frames. When
    //   the outermost of them was resumed by the runtime, the frames outside
    //   it are those the fiber had at its last park, from that frame out.
    // - A resume marks the fiber running. A running fiber is shown by its
    //   frames outside the one that resumed.
    // - The fiber's end removes it.

    /// <summary>The wait of a fiber that runs, or is queued to.</summary>
    public static readonly object Running = new();

    private sealed class FiberRecord
    {
        public required List<(MethodBase? Method, Site Site)> Frames;
        public object? Target;
        public object? Context;
        public long Since;
        public bool IsRunning;
    }

    private static readonly ConcurrentDictionary<object, FiberRecord> s_fibers = new(ReferenceEqualityComparer.Instance);

    /// <summary>The fiber this thread runs now: its core, or a key.</summary>
    [ThreadStatic] private static object? t_fiber;

    /// <summary>The stack read by the last awaiter that will suspend.</summary>
    [ThreadStatic] private static StackTrace? t_frames;

    /// <summary>
    /// This thread runs <paramref name="fiber"/> from now. Returns the fiber it
    /// ran before, for <see cref="LeaveFiber"/>.
    /// </summary>
    internal static object? EnterFiber(object? fiber)
    {
        var prev = t_fiber;
        t_fiber = fiber;
        return prev;
    }

    internal static void LeaveFiber(object? prev) => t_fiber = prev;

    /// <summary>
    /// Called by an awaiter of this runtime that is about to report that it
    /// is not complete. The frames that will suspend are on the stack here,
    /// and gone by the park.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void NoteFrames() => t_frames = new StackTrace(1, fNeedFileInfo: true);

    /// <summary>
    /// The fiber running on this thread is about to park on
    /// <paramref name="target"/>. Called before the park, because a partner
    /// can resume the fiber as soon as it is parked. Returns the fiber's key,
    /// which the resume gives to <see cref="Resumed"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static object Parked(object? target)
    {
        var noted = t_event;
        t_event = null;
        if (target is null) target = noted;

        var fiber = t_fiber ?? new object();
        var trace = t_frames;
        t_frames = null;

        s_fibers.TryGetValue(fiber, out var before);
        var frames = trace is null ? before?.Frames ?? new() : Logical(trace, before?.Frames);
        s_fibers[fiber] = new FiberRecord
        {
            Frames = frames,
            Target = target,
            Context = FiberContext.Current,
            Since = Stopwatch.GetTimestamp(),
        };
        Interlocked.Increment(ref s_progress);
        return fiber;
    }

    /// <summary>A fiber is resuming.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void Resumed(object? fiber)
    {
        if (fiber is not null && s_fibers.TryGetValue(fiber, out var r) && !r.IsRunning)
        {
            s_fibers[fiber] = new FiberRecord
            {
                Frames = r.Frames,
                Target = r.Target,
                Context = r.Context,
                Since = r.Since,
                IsRunning = true,
            };
        }
        Interlocked.Increment(ref s_progress);
    }

    /// <summary>A fiber has ended.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static void Ended(object fiber)
    {
        s_fibers.TryRemove(fiber, out _);
        Interlocked.Increment(ref s_progress);
    }

    /// <summary>
    /// The frames of the fibers and threads waiting now, in no order. A
    /// fiber's frames are chained: each one's target is the frame it calls.
    /// </summary>
    public static List<Frame> Snapshot()
    {
        var list = new List<Frame>();
        var outermost = new Dictionary<object, object>(ReferenceEqualityComparer.Instance);
        foreach (var (key, r) in s_fibers)
        {
            int first = r.IsRunning && r.Frames.Count > 1 ? 1 : 0;
            object? inner = r.IsRunning ? Running : r.Target;
            for (int i = first; i < r.Frames.Count; i++)
            {
                var frame = new Frame
                {
                    Box = new object(),
                    Site = r.Frames[i].Site,
                    Target = inner,
                    Context = r.Context,
                    Since = r.Since,
                };
                list.Add(frame);
                inner = frame.Box;
            }

            if (r.Frames.Count == 0)
            {
                var frame = new Frame
                {
                    Box = new object(),
                    Site = new Site("(no frames recorded)", false),
                    Target = inner,
                    Context = r.Context,
                    Since = r.Since,
                };
                list.Add(frame);
                inner = frame.Box;
            }

            outermost[key] = inner!;
        }

        // A thread that waits for a fiber is that fiber's outermost frame.
        foreach (var t in s_parked.Values)
        {
            if (t.Target is null || !outermost.TryGetValue(t.Target, out var box))
            {
                list.Add(t);
                continue;
            }

            list.Add(new Frame
            {
                Box = t.Box,
                Site = t.Site,
                Target = box,
                Context = t.Context,
                Since = t.Since,
                IsThread = t.IsThread,
            });
        }
        return list;
    }

    /// <summary>
    /// The fiber's frames at a park, innermost first: the async frames at the
    /// top of <paramref name="trace"/>, then, when the runtime resumed the
    /// outermost of them, the frames of <paramref name="before"/> outside it.
    /// </summary>
    private static List<(MethodBase? Method, Site Site)> Logical(StackTrace trace, List<(MethodBase? Method, Site Site)>? before)
    {
        var frames = trace.GetFrames();
        var run = new List<(MethodBase? Method, Site Site)>();
        int i = 0;
        while (i < frames.Length && !IsAsync(frames[i].GetMethod())) i++;
        for (; i < frames.Length && IsAsync(frames[i].GetMethod()); i++)
            run.Add((frames[i].GetMethod(), SiteOf(frames[i])));

        bool resumed = i < frames.Length && IsDispatch(frames[i].GetMethod());
        if (!resumed || before is null || run.Count == 0) return run;

        var bottom = run[^1].Method;
        for (int j = 0; j < before.Count; j++)
        {
            if (!SameMethod(before[j].Method, bottom)) continue;
            for (int k = j + 1; k < before.Count; k++) run.Add(before[k]);
            break;
        }
        return run;
    }

    private static bool IsAsync(MethodBase? method) =>
        method is not null && ((int)method.MethodImplementationFlags & 0x2000) != 0;

    /// <summary>A frame of the runtime's own resume of a suspended chain.</summary>
    private static bool IsDispatch(MethodBase? method) =>
        method?.DeclaringType?.FullName is { } name
        && name.StartsWith("System.Runtime.CompilerServices.AsyncHelpers", StringComparison.Ordinal);

    private static bool SameMethod(MethodBase? a, MethodBase? b) =>
        a is not null && b is not null && a.MetadataToken == b.MetadataToken && a.Module == b.Module;

    /// <summary>
    /// Is this thread running Bjolang code outside any fiber? True on the
    /// thread of a <c>defun</c> <c>main</c>, between its start and its end.
    /// </summary>
    [ThreadStatic] private static bool t_outside;

    /// How many such threads are running now, not parked in a wait.
    private static int s_outsideRunning;

    /// <summary>
    /// Is a thread outside the fibers running Bjolang code now? While one is,
    /// fibers that wait for it are not stuck: it can still send to them.
    /// </summary>
    public static bool OutsideRunning => Volatile.Read(ref s_outsideRunning) > 0;

    /// <summary>This thread runs a <c>defun</c> <c>main</c>.</summary>
    public static void EnterOutside()
    {
        if (t_outside) return;
        t_outside = true;
        Interlocked.Increment(ref s_outsideRunning);
    }

    /// <summary>The <c>defun</c> <c>main</c> of this thread has ended.</summary>
    public static void LeaveOutside()
    {
        if (!t_outside) return;
        t_outside = false;
        Interlocked.Decrement(ref s_outsideRunning);
    }

    /// <summary>
    /// This thread is about to park until <paramref name="target"/> is done.
    /// Answers the key to give to <see cref="ThreadDone"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static object ThreadWaiting(object target)
    {
        var key = new object();
        var where = Bjolang.Runtime.WaitSites.Where(new StackTrace(1, fNeedFileInfo: true), new());
        var site = where is null
            ? new Site("(no Bjolang code on its stack)", false)
            : new Site(where, true);

        s_parked[key] = new Frame
        {
            Box = key,
            Site = site,
            Target = target,
            Context = FiberContext.Current,
            Since = Stopwatch.GetTimestamp(),
            IsThread = true,
        };
        Interlocked.Increment(ref s_progress);
        if (t_outside) Interlocked.Decrement(ref s_outsideRunning);
        return key;
    }

    /// <summary>The wait that <see cref="ThreadWaiting"/> recorded is over.</summary>
    public static void ThreadDone(object key)
    {
        s_parked.TryRemove(key, out _);
        Interlocked.Increment(ref s_progress);
        if (t_outside) Interlocked.Increment(ref s_outsideRunning);
    }

    /// <summary>
    /// Is the scheduler idle: no worker held by a pump, and nothing queued
    /// for them? Answers false with <c>BJO_SCHEDULER=pool</c>, where the
    /// queues are the .NET pool's and cannot be read.
    /// </summary>
    public static bool SchedulerIdle => Workers.Enabled && Workers.IsIdle;

    /// <summary>The place a frame waits at, as a site.</summary>
    private static Site SiteOf(StackFrame frame)
    {
        var file = frame.GetFileName();
        if (file is not null)
        {
            bool bjo = file.EndsWith(".bjo", StringComparison.Ordinal);
            return new Site(Bjolang.Runtime.WaitSites.Describe(file, frame.GetFileLineNumber(), new()), bjo);
        }

        // No lines: a build without a pdb, such as a Native AOT executable,
        // where the method may be unknown too.
        var method = frame.GetMethod();
        var type = method?.DeclaringType;
        if (method is null || type is null) return new Site("(unknown frame)", false);
        var full = type.FullName ?? type.Name;
        bool program = full.StartsWith("BjoMod.", StringComparison.Ordinal);
        return new Site(program ? Bjolang.Runtime.WaitSites.Readable(full, method.Name) : $"{type.Name}.{method.Name}", program);
    }

}
