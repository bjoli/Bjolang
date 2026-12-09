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
using System.Runtime.CompilerServices;
using System.Threading;

namespace Bjoml;

/// <summary>
/// Makes <c>IEvent&lt;T&gt;</c> awaitable, so <c>(sync ev)</c> in the hosted language
/// compiles to <c>await ev</c> and the suspension points of the language are exactly
/// its sync points. That equivalence is what makes CML reasoning work: between two
/// syncs a fiber is atomic with respect to every other fiber.
///
/// This looks unreferenced and is not: <c>SyncOp.GetAwaiter</c> calls
/// <c>_ev.GetAwaiter()</c> on an <c>IEvent&lt;T&gt;</c>, which resolves here.
/// Deleting it takes every <c>sync</c> in the language with it.
/// </summary>
[NonUserCode]
public static class EventAwaitExtensions
{
    public static EventAwaiter<T> GetAwaiter<T>(this IEvent<T> ev) => EventAwaiter<T>.Rent(ev);
}

/// <summary>
/// The non-generic half of <see cref="EventAwaiter{T}"/>.
///
/// A fiber's registration on its token outlives any one sync, so it cannot be
/// generic in the value of the `choose` it is currently watching. Cancelling
/// one is the only thing it needs to do to it.
/// </summary>
internal interface ICancellableAwaiter
{
    void OnCancelled(object reason);
}

/// <summary>
/// The synchronisation is STARTED in <see cref="Rent"/> (or the constructor), i.e.
/// when <c>await</c> evaluates its operand.
///
/// If the rendezvous matches inline — the common case, because
/// <see cref="Scheduler.Dispatch"/> runs continuations on the matching thread —
/// <see cref="IsCompleted"/> is already true and the compiler never asks for a
/// continuation, so no resume delegate is created and the fiber never suspends.
///
/// POOLED, like <see cref="GetOp{T}"/>/<see cref="PutOp{T}"/>, and for the same
/// reason: one of these per await was 2 of the 3 allocations on the fiber choose
/// path (the object, plus the method-group conversion of <c>OnSync</c> minting a
/// fresh <c>Action&lt;T&gt;</c> per sync — a pooled instance carries its delegate
/// for life). The third, <see cref="SyncState"/>, is pooled WITH the awaiter:
/// each awaiter keeps one state and starts its next generation at each sync
/// (<see cref="SyncState.Renew"/>). Losing choose branches linger in channels
/// and are reclaimed lazily (see the B7 notes in <c>Channel.cs</c>), but each one
/// keeps the generation it was published at, and a state at a later generation
/// is lost to it. See "Generations" on <see cref="SyncState"/>.
///
/// The recycle point is <see cref="GetResult"/>, which the await contract calls
/// exactly once, after completion. Losing branches keep dead references to the
/// <c>OnSync</c> delegate in parked ops, but never invoke it — every channel path
/// checks <c>TrySync</c>/<c>IsSynchronized</c> before resuming — so they only pin
/// the pooled object, which is exactly what a pool wants pinned.
///
/// Field resets happen at recycle time, NOT at rent: they must be complete before
/// <see cref="Cml.Sync"/> publishes, because the instant an op is parked, a thread
/// on the other side of the channel can call <see cref="OnSync"/> concurrently.
/// </summary>
[NonUserCode]
public sealed class EventAwaiter<T> : ICriticalNotifyCompletion, ICancellableAwaiter, IWrapHost
{
    /// <summary>Marks "already completed" so a late continuation runs immediately.</summary>
    private static readonly IResume Sentinel = new CompletedMarker();

    private const int MaxCached = 64;
    [ThreadStatic] private static EventAwaiter<T>? _free;

    /// <summary>
    /// How many awaiters the free list holds from this one down, while this one
    /// is on it. Kept here rather than in a thread-static count, which would be
    /// a second `__tls_get_addr` per rent and per return on Linux: a reference
    /// and an int live in different thread-static blocks.
    /// </summary>
    private int _freeDepth;

    private EventAwaiter<T>? _next;
    private readonly Action<T> _onSync;
    private T _result = default!;
    private IResume? _continuation;

    /// <summary>
    /// Why this sync was cancelled, or null when the event completed normally.
    ///
    /// Typed <c>object</c> because a reason belongs to the hosted language and
    /// this layer has no business knowing what one is. It only has to survive
    /// the handover to the resuming fiber, which is why it is written before the
    /// fence in <see cref="OnSync"/> rather than after it.
    /// </summary>
    private object? _cancelReason;

    /// <summary>
    /// The committed branch's innermost wrap, handed over by the thread that
    /// committed, for <see cref="TakeResult"/> to apply on the syncing fiber.
    /// See <see cref="WrapSink{T, U}"/>.
    /// </summary>
    private IDeferredWrap? _deferred;

    private EventAwaiter() => _onSync = OnSync;

    public EventAwaiter(IEvent<T> ev) : this()
    {
        Start(ev);
    }

    public static EventAwaiter<T> Rent(IEvent<T> ev)
    {
        var aw = _free;
        if (aw is null) return new EventAwaiter<T>(ev);

        _free = aw._next;
        aw._next = null;

        // _result/_continuation were cleared when this instance was recycled.
        aw.Start(ev);
        return aw;
    }

    /// <summary>
    /// This awaiter's own state, made at its first general sync. Its wraps are
    /// applied on this awaiter's fiber.
    /// </summary>
    private SyncState? _state;

    /// <summary>
    /// The state for the sync that starts now: this awaiter's own, at its next
    /// generation. The previous sync's result has been read (the awaiter is
    /// rented only after <see cref="TakeResult"/>), so nothing of it can commit.
    /// </summary>
    private SyncState NewState()
    {
        var state = _state;
        if (state is null) return _state = new SyncState { WrapHost = this };
        state.Renew();
        return state;
    }

    /// <summary>
    /// Called once by the thread that committed, which then resumes the fiber
    /// with no value yet; and again, from inside the wrap being run by
    /// <see cref="TakeResult"/>, by each wrap further out, which is refused.
    /// </summary>
    bool IWrapHost.TryDefer(IDeferredWrap wrap)
    {
        if (_deferred is not null) return false;
        _deferred = wrap;
        OnSync(default!);
        return true;
    }

    /// <summary>
    /// Begin the synchronisation, without a <see cref="SyncState"/> where the
    /// event does not need one.
    ///
    /// A single channel operation has one commit point and no branches to
    /// withdraw, so the commit protocol has nothing to arbitrate. It parks one
    /// pooled op instead. <c>_onSync</c> is the awaiter's own cached delegate,
    /// so carrying the value as an argument costs no closure.
    ///
    /// Everything else — including a <c>choose</c> over channels — goes the
    /// general way, which is what keeps a losing branch withdrawable.
    /// </summary>
    private void Start(IEvent<T> ev)
    {
        if (ev is IDirectSyncable<T> direct) direct.SyncDirect(_onSync);
        else Cml.PublishRoot(ev, NewState(), _onSync);
    }

    private void OnSync(T value)
    {
        // Written before the Exchange below, which is a full fence, so any thread
        // that observes the Sentinel also observes the result.
        _result = value;

        var c = Interlocked.Exchange(ref _continuation, Sentinel);

        // null  -> completed inline, before anyone asked to be resumed.
        // Sentinel -> already woken: this is a deferred wrap delivering its
        //             value from TakeResult, on the resumed fiber.
        // anything else -> the fiber parked; resume it.
        if (c != null && !ReferenceEquals(c, Sentinel)) c.Resume();
    }

    public bool IsCompleted
    {
        get
        {
            bool done = ReferenceEquals(Volatile.Read(ref _continuation), Sentinel);
            if (!done && FiberTrace.Enabled) FiberTrace.NoteFrames();
            return done;
        }
    }

    /// <summary>
    /// Return the result and recycle this awaiter.
    ///
    /// Safe because everything <see cref="OnSync"/> does to this object
    /// happens-before the continuation runs (the Exchange is a full fence, and the
    /// inline-completion path finishes OnSync before IsCompleted can observe the
    /// Sentinel), and the await contract calls GetResult exactly once, afterwards.
    /// Clearing <c>_result</c> here rather than at rent keeps a pooled awaiter from
    /// pinning a stale T, mirroring <see cref="GetOp{T}.Recycle"/>.
    /// </summary>
    public T GetResult() => TakeResult(out _);

    /// <summary>
    /// The outcome, and whether a link cancelled this sync instead of the event
    /// completing. Recycles, exactly as <see cref="GetResult"/> does.
    ///
    /// Two answers rather than a throw because the raise belongs on the resuming
    /// fiber's own stack and in the language's own exception type, neither of
    /// which this layer has. The caller decides.
    /// </summary>
    public T TakeResult(out object? cancelReason)
    {
        cancelReason = _cancelReason;

        try
        {
            // A committed wrap left its function here rather than run it on
            // the thread that committed. Applied now, on this fiber, it
            // delivers the mapped value through OnSync, whose second call only
            // stores it. An exception from it is raised here, to this fiber.
            if (cancelReason is null && _deferred is { } deferred) deferred.Run();

            return _result;
        }
        finally
        {
            _result = default!;
            _cancelReason = null;
            _continuation = null;
            _deferred = null;

            var head = _free;
            int depth = head is null ? 0 : head._freeDepth;
            if (depth < MaxCached)
            {
                _next = head;
                _freeDepth = depth + 1;
                _free = this;
            }
        }
    }

    /// <summary>
    /// Complete this sync as cancelled rather than as a value.
    ///
    /// Called by whoever won the parked op's claim. The reason is stored before
    /// <see cref="OnSync"/>, whose interlocked handover is the fence that
    /// publishes it to the resuming fiber.
    /// </summary>
    void ICancellableAwaiter.OnCancelled(object reason)
    {
        _cancelReason = reason;
        OnSync(default!);
    }

    /// <summary>
    /// Rent and publish <paramref name="ev"/> against a state of the caller's,
    /// which can then race one more branch of its own against the event's.
    /// </summary>
    internal static EventAwaiter<T> RentPublished(IEvent<T> ev, out SyncState state)
    {
        var aw = _free;
        if (aw is null)
        {
            aw = new EventAwaiter<T>();
        }
        else
        {
            _free = aw._next;
            aw._next = null;
        }

        state = aw.NewState();
        Cml.PublishRoot(ev, state, aw._onSync);
        return aw;
    }

    public void OnCompleted(Action continuation) => UnsafeOnCompleted(continuation);

    /// <summary>
    /// "Unsafe" here means "does not flow ExecutionContext", which is precisely what
    /// BjoML wants: the fiber carries its own dynamic environment and the builder
    /// reinstates it on resume.
    /// </summary>
    public void UnsafeOnCompleted(Action continuation) => Park(Resumes.Of(continuation, this));

    /// <summary>The resume to run when the event completes.</summary>
    internal void Park(IResume continuation)
    {
        var prev = Interlocked.CompareExchange(ref _continuation, continuation, null);

        // The event completed in the gap between IsCompleted returning false and us
        // registering. Nobody will call us, so run it here.
        if (ReferenceEquals(prev, Sentinel)) continuation.Resume();
    }
}

/// <summary>A resume that is never run: the mark of an awaiter that has completed.</summary>
[NonUserCode]
internal sealed class CompletedMarker : IResume
{
    public void Resume() { }

    public void Execute() { }
}
