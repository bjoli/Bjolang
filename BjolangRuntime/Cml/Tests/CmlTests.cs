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

// Regression tests for the correctness bugs described in the review.

using System;
using System.Threading;
using static Bjoml.Tests.Harness;
using Global = global::BjolangRuntime;

namespace Bjoml.Tests;

public static class CmlTests
{
    public static void RunAll()
    {
        Section("B3 - self-synchronisation must not livelock");
        Run("choose(send ch, recv ch) publishes without spinning", SelfChooseTerminates);
        Run("self-choose still pairs with an external partner", SelfChoosePairsExternally);
        Run("two symmetric self-chooses pair with each other", SymmetricSelfChooses);
        Run("two crossed chooses started together always pair", CrossedChoosesAlwaysPair);

        Section("B1 - nack must not fire when a nested choose under it wins");
        Run("nack silent when its own subtree wins", NackSilentWhenSubtreeWins);
        Run("nack fires when an outside branch wins", NackFiresWhenOutsideBranchWins);
        Run("nack silent when its subtree wins while it publishes", NackSilentWhenSubtreeWinsDuringPublish);

        Section("B2 - colliding nack ids must not overwrite each other");
        Run("two nested withNacks both fire", NestedNacksBothFire);

        Section("B4 / B10 - always-enabled events");
        Run("Always wins a choose", AlwaysWinsChoose);
        Run("Always is not dropped when published after a parked branch", AlwaysAfterParkedBranch);

        Section("B7 - losing branches must stay bounded, live ones must survive");
        Run("losers do not grow with the iteration count", StaleOpsStayBounded);
        Run("a channel abandoned after one choose keeps at most one", AbandonedChannelKeepsAtMostOne);
        Run("a live parked receive is NOT cleaned away", LiveReceiveSurvivesCleanup);
        Run("withNack losers stay bounded too", WithNackLosersBounded);

        Section("The direct park");
        Run("a bare sync parks with no SyncState", BareSyncParksDirectly);
        Run("a choose branch never parks directly", ChooseNeverParksDirectly);
        Run("a directly parked receive pairs with a choose send", DirectPairsWithChooseSend);
        Run("a directly parked send pairs with a choose receive", DirectSendPairsWithChooseReceive);
        Run("a Task awaits the runtime's awaiters through a delegate", TaskAwaitsRuntimeAwaiters);

        Section("Baseline combinator behaviour");
        Run("wrap maps the value", WrapMapsValue);
        Run("a throwing wrap raises in the syncing fiber, not the partner", WrapThrowsOnTheSyncingFiber);
        Run("guard is evaluated at sync time", GuardIsDeferred);

        Section("Timers");
        Run("a timeout becomes available on its own", TimeoutFires);
        Run("a timeout loses to something already available", TimeoutLoses);
        Run("a timeout is relative to each sync, not to when it was built", TimeoutIsRebuiltPerSync);
        Run("an absolute deadline does not restart on the next sync", AtIsAbsolute);
        Run("a timeout that already passed is available at once", AtInThePastFiresNow);
        Run("a cancelled timeout never fires into a later sync", CancelledTimeoutStaysQuiet);
        Run("timeouts that lose leave nothing in the timer wheel", LosingTimeoutsLeaveTheWheel);
        Run("a timeout more than a lap of the wheel away fires on time", TimeoutBeyondALapFires);
        Run("combinator spec: a timeout becomes available on its own", SpecTimeoutFires);
        Run("combinator spec: a timeout loses to something already available", SpecTimeoutLoses);

        Section("A lone sleep: (sync (timeout ms)) parks in the timer wheel");
        Run("a sleep with no token wakes, and leaves the wheel", UnwatchedSleepWakes);
        Run("a sleep under a token wakes, and leaves the wheel", WatchedSleepWakes);
        Run("a sleep until an absolute deadline wakes then", SleepUntilDeadlineWakes);
        Run("a sleep of 0 ms under a token is available at once", ZeroSleepIsAvailable);
        Run("a token fired during a sleep raises at once and unlinks it", SleepIsCancelled);
        Run("a token fired before the sleep raises and links nothing", SleepUnderFiredToken);
        Run("cancels racing short sleeps resume each fiber once", SleepCancelRace);
        Run("a sleep's gate has one winner", SleepGateHasOneWinner);

        Section("Choice order");
        Run("choose is deterministic left-to-right by default", ChooseIsDeterministicByDefault);
        Run("randomized choose lets every branch win", RandomizedChooseIsFair);

        Section("Detaching and linking a promise");
        Run("detach routes a failure to the scheduler", DetachReportsFailure);
        Run("detach stays quiet on success", DetachIsQuietOnSuccess);
        Run("a continuation run inline that raises is reported", InlineContinuationFailureIsReported);
        Run("a guard raising after another branch won is reported", GuardRaisingAfterAWinIsReported);
        Run("a guard raising before any branch won raises from the sync", GuardRaisingFirstRaises);
        Run("forward pipes an outcome into another promise", ForwardPipesOutcome);

        Section("The ambient token that `sync` races");
        Run("a parked choose raises on the resuming fiber's own stack", ParkedChooseRaisesOnItsOwnStack);
        Run("cancellation runs no user code on the thread that fired the token", CancelRunsNothingOnTheSignaller);
        Run("a delivered value beats a token that has already fired", ValueBeatsFiredToken);
        Run("a token that fires after the commit loses, and the value survives", LateTokenKeepsTheValue);
        Run("a token that fired first cancels and leaves nothing live parked", FiredTokenLeavesNothingParked);
        Run("a token does not collect a waiter per rendezvous", TokenWaitersStayBounded);
        Run("many waiters racing a completion are each woken once", ManyWaitersRacingCompletion);
        Run("a fiber reuses one registration across its syncs", RegistrationIsReused);
        Run("a sync in a called bjoroutine reuses its fiber's registration", CalledSyncReusesRegistration);
        Run("every parked fiber raises exactly once when the token fires", AllParkedFibersRaiseOnce);
        Run("cancelling a running ping-pong never hangs or resumes twice", CancelRacesWithParking);
        Run("a cancel that lands while a fiber is parking is not lost", CancelDuringAParkIsNotLost);
        Run("a spawned child builds a cell of its own, and both cancel", SpawnedChildHasACellOfItsOwn);
        Run("a watched park has one winner, and a stale withdrawal finds nothing", OpClaimHasOneWinner);
        Run("a finished fiber's idle watch is reused under its own token only", RetiredWatchIsReused);
        Run("a sync on its own token's event returns, for parked fibers", OwnTokenEventWinsWhenParked);
        Run("a sync on its own token's event returns, when the token fires during the arm", OwnTokenEventWinsWhileArming);
    }

    // -----------------------------------------------------------------------
    // The ambient token
    // -----------------------------------------------------------------------
    //
    // `sync` races the event against the token bound to `current-cancel`, which
    // in a compiled program is the scope's. These drive that binding directly,
    // since there is no scope here to open.

    private static Promise<Unit> UnderToken(
        Promise<global::BjolangRuntime.CancelReason> token, Func<ValueTask<Unit>> body) =>
        Bjo.Spawn<Unit>(async () =>
        {
            var saved = global::BjolangRuntime.parametersubpush_BANG(
                global::BjolangRuntime.currentsubcancel, token);
            try { return await body(); }
            finally { global::BjolangRuntime.dynsubrestore_BANG(saved); }
        });

    /// <summary>
    /// Park a choose under <paramref name="token"/>, fire the token, and report
    /// where the raise happened.
    /// </summary>
    private static (bool caught, int thread, string stack) CancelAParkedChoose(
        Promise<global::BjolangRuntime.CancelReason> token)
    {
        var a = new Channel<int>();
        var b = new Channel<int>();
        var done = new ManualResetEventSlim(false);

        bool caught = false;
        int thread = 0;
        string stack = "";

        _ = UnderToken(token, async () =>
        {
            try
            {
                await global::BjolangRuntime.sync(Cml.Choose<int>(a, b));
            }
            catch (Bjolang.Runtime.Cancelled e)
            {
                caught = true;
                thread = Environment.CurrentManagedThreadId;
                stack = e.StackTrace ?? "";
            }

            done.Set();
            return default;
        });

        AwaitPark(() => a.RawPendingReceiveCount, "the choose to park");
        AwaitPark(() => b.RawPendingReceiveCount, "the choose to park in both channels");

        token.TrySetResult(new global::BjolangRuntime.CancelReason.Requested(BjoString.Utf8String.FromUtf16("test")));
        Await(done, "the cancelled choose to resume");

        return (caught, thread, stack);
    }

    /// <summary>
    /// The reason is carried to the awaiter and raised in <c>GetResult</c>, so the
    /// throw unwinds the fiber's own frame. Raising it where the token is
    /// completed would unwind a promise's completion walk instead, and be
    /// swallowed by the scheduler's catch-all.
    /// </summary>
    private static void ParkedChooseRaisesOnItsOwnStack()
    {
        var token = new Promise<global::BjolangRuntime.CancelReason>();
        var (caught, _, stack) = CancelAParkedChoose(token);

        Assert(caught, "a parked choose under a fired token did not raise Cancelled");
        Assert(stack.Contains("CancelAParkedChoose"),
            $"the raise did not come from the fiber's own frame; stack was:\n{stack}");
        Assert(!stack.Contains("Promise") && !stack.Contains("Complete"),
            $"the raise came out of a promise completion walk; stack was:\n{stack}");
    }

    private static void CancelRunsNothingOnTheSignaller()
    {
        var token = new Promise<global::BjolangRuntime.CancelReason>();
        int signaller = Environment.CurrentManagedThreadId;
        var (caught, thread, _) = CancelAParkedChoose(token);

        Assert(caught, "a parked choose under a fired token did not raise Cancelled");
        Assert(thread != signaller,
            "the cancelled fiber resumed on the thread that fired the token");
    }

    /// <summary>
    /// Publish order is priority and the token is published last, so a branch
    /// that is available at publish time wins even though the token has fired.
    /// The rendezvous happened; throwing the value away would lose a delivered
    /// message.
    /// </summary>
    private static void ValueBeatsFiredToken()
    {
        var token = new Promise<global::BjolangRuntime.CancelReason>();
        var a = new Channel<int>();
        var b = new Channel<int>();

        _ = Bjo.Spawn<Unit>(async () => { await a.Send(7); return default; });
        AwaitPark(() => a.RawPendingSendCount, "the sender to park");

        token.TrySetResult(new global::BjolangRuntime.CancelReason.Requested(BjoString.Utf8String.FromUtf16("before the sync")));

        var done = new ManualResetEventSlim(false);
        int got = -1;
        bool cancelled = false;

        _ = UnderToken(token, async () =>
        {
            try { got = await global::BjolangRuntime.sync(Cml.Choose<int>(a, b)); }
            catch (Bjolang.Runtime.Cancelled) { cancelled = true; }
            done.Set();
            return default;
        });

        Await(done, "the sync to finish");
        Assert(!cancelled, "an available branch lost to a token that had already fired");
        AssertEqual(7, got, "the delivered value");
    }

    private static void LateTokenKeepsTheValue()
    {
        var token = new Promise<global::BjolangRuntime.CancelReason>();
        var a = new Channel<int>();
        var b = new Channel<int>();

        var done = new ManualResetEventSlim(false);
        int got = -1;
        bool cancelled = false;

        _ = UnderToken(token, async () =>
        {
            try { got = await global::BjolangRuntime.sync(Cml.Choose<int>(a, b)); }
            catch (Bjolang.Runtime.Cancelled) { cancelled = true; }
            done.Set();
            return default;
        });

        AwaitPark(() => a.RawPendingReceiveCount, "the choose to park");

        // Returns once the rendezvous has committed, so the token below is
        // strictly later than the commit.
        Cml.Sync(new ChannelSendEvent<int>(a, 11), _ => { });
        token.TrySetResult(new global::BjolangRuntime.CancelReason.Requested(BjoString.Utf8String.FromUtf16("after the commit")));

        Await(done, "the committed sync to resume");
        Assert(!cancelled, "a token fired after the commit took the sync back");
        AssertEqual(11, got, "the committed value");
    }

    /// <summary>
    /// The branches are published before the token, so they do park; what must
    /// not survive is a LIVE op, which would hold a message nobody will ever
    /// read.
    /// </summary>
    private static void FiredTokenLeavesNothingParked()
    {
        var token = new Promise<global::BjolangRuntime.CancelReason>();
        token.TrySetResult(new global::BjolangRuntime.CancelReason.Requested(BjoString.Utf8String.FromUtf16("already cancelled")));

        var a = new Channel<int>();
        var b = new Channel<int>();
        var done = new ManualResetEventSlim(false);
        bool cancelled = false;

        _ = UnderToken(token, async () =>
        {
            try { await global::BjolangRuntime.sync(Cml.Choose<int>(a, b)); }
            catch (Bjolang.Runtime.Cancelled) { cancelled = true; }
            done.Set();
            return default;
        });

        Await(done, "the sync under a fired token to finish");
        Assert(cancelled, "a sync under a token that had already fired did not raise");

        Assert(!a.TryDirectSend(1), "a live receive was left parked in the first branch");
        Assert(!b.TryDirectSend(2), "a live receive was left parked in the second branch");
    }

    /// <summary>
    /// Nothing removes a waiter from a promise: the token's list is pruned
    /// amortised, using <c>IsAbandoned</c>. Without that, a long-lived scope
    /// collects one waiter per rendezvous of every fiber under it.
    /// </summary>
    private static void TokenWaitersStayBounded()
    {
        AssertEqual(WaitersAfter(500), WaitersAfter(4000),
            "the token's waiter list grew with the number of rendezvous");
    }

    /// <summary>
    /// Eight threads register 64 waiters each on one promise while it completes,
    /// at a different moment each round. A promise with that many waiters moves
    /// them to per-core stripes part way through, so registrations land on the
    /// single list, on the list as it is being moved, on stripes, and on stripes
    /// the completion has already closed. Every waiter must run exactly once.
    /// </summary>
    private static void ManyWaitersRacingCompletion()
    {
        const int threads = 8, per = 64, total = threads * per;

        for (int round = 0; round < 200; round++)
        {
            var p = new Promise<int>();
            var ran = new int[total];
            var start = new Barrier(threads + 1);
            var registrars = new Thread[threads];

            for (int t = 0; t < threads; t++)
            {
                int first = t * per;
                registrars[t] = new Thread(() =>
                {
                    start.SignalAndWait();
                    for (int i = first; i < first + per; i++)
                    {
                        int id = i;
                        p.OnCompleted(() => Interlocked.Increment(ref ran[id]));
                    }
                });
                registrars[t].Start();
            }

            start.SignalAndWait();
            Thread.SpinWait(round * 40);
            p.TrySetResult(round);
            foreach (var t in registrars) t.Join();

            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (ran.Sum() < total && DateTime.UtcNow < deadline) Thread.Sleep(1);
            Thread.Sleep(5);

            for (int i = 0; i < total; i++)
                AssertEqual(1, Volatile.Read(ref ran[i]), $"round {round}: times waiter {i} ran");
        }
    }

    /// <summary>
    /// A sync on one channel operation borrows the fiber's own registration and
    /// gives it back, so a fiber in a loop registers once rather than once per
    /// park. Two fibers, so two registrations, and the count must not follow the
    /// rendezvous count at all.
    /// </summary>
    private static void RegistrationIsReused()
    {
        var token = new Promise<global::BjolangRuntime.CancelReason>();
        var ch = new Channel<int>();

        var receiver = UnderToken(token, async () =>
        {
            for (int i = 0; i < 4000; i++) await global::BjolangRuntime.sync((IEvent<int>)ch);
            return default;
        });

        var sender = UnderToken(token, async () =>
        {
            for (int i = 0; i < 4000; i++)
                await global::BjolangRuntime.sync(global::BjolangRuntime.chansubsend(ch, i));
            return default;
        });

        receiver.ToTask().GetAwaiter().GetResult();
        sender.ToTask().GetAwaiter().GetResult();

        int waiters = token.RawWaiterCount;
        Assert(waiters <= 4, $"4000 rendezvous left {waiters} registrations on the token");
    }

    /// <summary>
    /// The same, with the sync inside a called bjoroutine, where a service has
    /// it: a `request` function the client loop calls. A call restores its
    /// caller's environment when it returns, so a registration kept in a new
    /// environment built by the callee would be built, registered and lost on
    /// every call. All 4000 calls must see the one registration.
    /// </summary>
    private static void CalledSyncReusesRegistration()
    {
        var token = new Promise<global::BjolangRuntime.CancelReason>();
        var ch = new Channel<int>();
        var idle = new Channel<int>();
        var cells = new HashSet<object?>();

        var receiver = UnderToken(token, async () =>
        {
            for (int i = 0; i < 4000; i++) cells.Add(await ReceiveAndShowCell(ch, idle));
            return default;
        });

        var sender = UnderToken(token, async () =>
        {
            for (int i = 0; i < 4000; i++)
                await global::BjolangRuntime.sync(global::BjolangRuntime.chansubsend(ch, i));
            return default;
        });

        receiver.ToTask().GetAwaiter().GetResult();
        sender.ToTask().GetAwaiter().GetResult();

        Assert(!cells.Contains(null), "a call's choose ran without a registration");
        AssertEqual(1, cells.Count, "registrations the receiving fiber's 4000 calls saw");
    }

    /// A `choose`, because a choose is raced against the token through the
    /// registration whether or not it parks; a lone receive that finds its
    /// sender waiting never builds one.
    private static async ValueTask<object?> ReceiveAndShowCell(Channel<int> ch, Channel<int> idle)
    {
        await global::BjolangRuntime.sync(Cml.Choose<int>(ch, idle));
        return global::BjolangRuntime.Dyn.Current.Park;
    }

    private static void AllParkedFibersRaiseOnce()
    {
        const int N = 200;

        var token = new Promise<global::BjolangRuntime.CancelReason>();
        var channels = new Channel<int>[N];
        var done = new CountdownEvent(N);
        int raised = 0;
        int delivered = 0;

        for (int i = 0; i < N; i++)
        {
            var ch = channels[i] = new Channel<int>();
            _ = UnderToken(token, async () =>
            {
                try
                {
                    await global::BjolangRuntime.sync((IEvent<int>)ch);
                    Interlocked.Increment(ref delivered);
                }
                catch (Bjolang.Runtime.Cancelled) { Interlocked.Increment(ref raised); }

                done.Signal();
                return default;
            });
        }

        for (int i = 0; i < N; i++) AwaitPark(() => channels[i].RawPendingReceiveCount, $"fiber {i} to park");

        token.TrySetResult(new global::BjolangRuntime.CancelReason.Requested(BjoString.Utf8String.FromUtf16("all of you")));

        Assert(done.Wait(10_000), $"only {raised + delivered} of {N} fibers came back");
        AssertEqual(N, raised, "fibers that raised Cancelled");
        AssertEqual(0, delivered, "fibers that were handed a value");
    }

    /// <summary>
    /// The lost-wake-up hunt: fire the token while a rendezvous loop is running,
    /// so that the cancel lands in the window between a fiber checking the token
    /// and publishing its park. A miss shows up as a fiber that never comes back,
    /// which the harness reports as a timeout.
    ///
    /// And the lost-message hunt, in the same race: a rendezvous is one event for
    /// both sides, so every send that returned was received. A token that
    /// withdrew a park a partner had already taken would raise at a receiver
    /// whose value had been handed over, and the two counts would differ.
    /// </summary>
    private static void CancelRacesWithParking()
    {
        for (int trial = 0; trial < 60; trial++)
        {
            var token = new Promise<global::BjolangRuntime.CancelReason>();
            var ch = new Channel<int>();
            var receiverDone = new ManualResetEventSlim(false);
            var senderDone = new ManualResetEventSlim(false);
            int received = 0;
            int sent = 0;

            _ = UnderToken(token, async () =>
            {
                try
                {
                    while (true)
                    {
                        await global::BjolangRuntime.sync((IEvent<int>)ch);
                        received++;
                    }
                }
                catch (Bjolang.Runtime.Cancelled) { }

                receiverDone.Set();
                return default;
            });

            _ = UnderToken(token, async () =>
            {
                try
                {
                    for (int i = 0; i < 50_000; i++)
                    {
                        await global::BjolangRuntime.sync(global::BjolangRuntime.chansubsend(ch, i));
                        sent++;
                    }
                }
                catch (Bjolang.Runtime.Cancelled) { }

                senderDone.Set();
                return default;
            });

            if ((trial & 1) == 0) Thread.Sleep(trial % 4);
            token.TrySetResult(new global::BjolangRuntime.CancelReason.Requested(BjoString.Utf8String.FromUtf16($"trial {trial}")));

            Await(receiverDone, $"the receiver of trial {trial} ({received} received)");
            Await(senderDone, $"the sender of trial {trial}");
            AssertEqual(sent, received, $"trial {trial}: sends that returned against values received");
        }
    }

    /// <summary>
    /// The window between a fiber reading the token and publishing its park.
    ///
    /// A cancel that lands in there is delivered by neither side unless the park
    /// re-reads the token after arming: the token's walk of its waiters sees a
    /// park that is not published yet, and the fiber goes on to park for good.
    /// These fibers park on channels no one will ever send to, so a miss is a
    /// fiber that never comes back rather than one that is rescued by the next
    /// rendezvous. The spins spread the fires across the window.
    /// </summary>
    private static void CancelDuringAParkIsNotLost()
    {
        const int Trials = 300;
        const int N = 8;

        for (int trial = 0; trial < Trials; trial++)
        {
            var token = new Promise<global::BjolangRuntime.CancelReason>();
            var done = new CountdownEvent(N);

            for (int i = 0; i < N; i++)
            {
                var ch = new Channel<int>();
                int spin = (trial * 7 + i * 13) % 97;

                _ = UnderToken(token, async () =>
                {
                    for (int s = 0; s < spin; s++) Thread.SpinWait(1);

                    try { await global::BjolangRuntime.sync((IEvent<int>)ch); }
                    catch (Bjolang.Runtime.Cancelled) { }

                    done.Signal();
                    return default;
                });
            }

            Thread.SpinWait((trial * 31) % 4096);
            token.TrySetResult(new global::BjolangRuntime.CancelReason.Requested(BjoString.Utf8String.FromUtf16($"trial {trial}")));

            Assert(done.Wait(5000),
                $"trial {trial}: {done.CurrentCount} of {N} fibers parked through the cancel");
        }
    }

    /// <summary>
    /// A child spawned straight from `Bjo.Spawn` after its parent built its
    /// cell starts without it. A cell is armed with no claim before it, so two
    /// fibers parked on one would overwrite each other's park. Each builds its
    /// own, and cancellation reaches both.
    ///
    /// A cell is built by a sync that parks; one whose partner is there
    /// already commits at once (`TryNow`) and builds none. So the warmup
    /// values are sent from the test's thread once the receiver has parked.
    /// They were sent by spawned fibers, and a fiber stolen by another core
    /// could park its send first: then the child built no cell, which a load
    /// of six copies of these tests at once showed about once in 150 runs,
    /// and a sleep of 50 ms in the child before its sync every time.
    /// </summary>
    private static void SpawnedChildHasACellOfItsOwn()
    {
        var token = new Promise<global::BjolangRuntime.CancelReason>();
        var warmup = new Channel<int>();
        var childWarmup = new Channel<int>();
        var a = new Channel<int>();
        var b = new Channel<int>();
        var done = new CountdownEvent(2);
        int raised = 0;
        object? parentCell = null;
        object? inherited = "not read";
        object? childCell = null;

        _ = UnderToken(token, async () =>
        {
            // Builds the cell on this fiber's environment.
            await global::BjolangRuntime.sync((IEvent<int>)warmup);
            parentCell = global::BjolangRuntime.Dyn.Current.Park;

            _ = Bjo.Spawn<Unit>(async () =>
            {
                inherited = global::BjolangRuntime.Dyn.Current.Park;

                await global::BjolangRuntime.sync((IEvent<int>)childWarmup);
                childCell = global::BjolangRuntime.Dyn.Current.Park;

                try { await global::BjolangRuntime.sync((IEvent<int>)b); }
                catch (Bjolang.Runtime.Cancelled) { Interlocked.Increment(ref raised); }

                done.Signal();
                return default;
            });

            try { await global::BjolangRuntime.sync((IEvent<int>)a); }
            catch (Bjolang.Runtime.Cancelled) { Interlocked.Increment(ref raised); }

            done.Signal();
            return default;
        });

        AwaitPark(() => warmup.RawPendingReceiveCount, "the parent to park on its warmup");
        Assert(warmup.TryDirectSend(1), "the parent's warmup found no receiver");
        AwaitPark(() => childWarmup.RawPendingReceiveCount, "the child to park on its warmup");
        Assert(childWarmup.TryDirectSend(1), "the child's warmup found no receiver");
        AwaitPark(() => a.RawPendingReceiveCount, "the parent to park");
        AwaitPark(() => b.RawPendingReceiveCount, "the child to park");

        Assert(parentCell is not null, "the parent built no cell");
        AssertEqual(null, inherited, "the cell the child started with");
        Assert(childCell is not null && !ReferenceEquals(childCell, parentCell),
            "the child did not build a cell of its own");

        token.TrySetResult(new global::BjolangRuntime.CancelReason.Requested(BjoString.Utf8String.FromUtf16("both of you")));

        Assert(done.Wait(10_000), $"only {raised} of 2 fibers came back");
        AssertEqual(2, raised, "fibers that raised Cancelled");
    }

    /// <summary>
    /// The claim a partner and the token race for, driven by hand so that each
    /// order happens for certain rather than now and then.
    ///
    /// The fiber-level race above cannot reach the dangerous order reliably: a
    /// partner resumes the parked fiber inline, so the window between "a sender
    /// took the op" and "the fiber gave its park back" is a few instructions
    /// wide. Here nothing resumes anything, and the window stays open.
    /// </summary>
    private static void OpClaimHasOneWinner()
    {
        var ch = new Channel<int>();
        IDirectSyncable<int> direct = ch;
        int resumed = 0;
        IResume resume = Resumes.Of(() => Interlocked.Increment(ref resumed));

        // A sender takes the park first: the token's withdrawal is refused, and
        // the value is the receiver's.
        var taken = direct.RentPark();
        int takenGen = taken.Watch();
        AssertEqual(ParkResult.Parked, direct.Park(taken, resume), "a receive with nobody to meet");
        Assert(ch.TryDirectSend(7), "the sender did not find the parked receive");
        AssertEqual(Withdrawal.Refused, ch.CancelParked(taken, takenGen),
            "a withdrawal of a park a sender had already taken");
        AssertEqual(7, direct.TakeParked(taken), "the value the parked receive was handed");

        // The token withdraws a parked op first: once only, the token resumes
        // the fiber, and a sender passes the op by rather than handing its
        // value to a fiber that is leaving.
        var withdrawn = direct.RentPark();
        int withdrawnGen = withdrawn.Watch();
        AssertEqual(ParkResult.Parked, direct.Park(withdrawn, resume), "the second receive");
        AssertEqual(Withdrawal.Published, ch.CancelParked(withdrawn, withdrawnGen),
            "a withdrawal of a live park on the list");
        AssertEqual(Withdrawal.Refused, ch.CancelParked(withdrawn, withdrawnGen),
            "a second withdrawal of the same park");
        Assert(!ch.TryDirectSend(8), "a sender took a park the token had withdrawn");

        // The token withdraws before the owner has handed the op over: the
        // owner's park finds it withdrawn, publishes nothing, and resumes the
        // fiber itself.
        var early = direct.RentPark();
        int earlyGen = early.Watch();
        AssertEqual(Withdrawal.Unpublished, ch.CancelParked(early, earlyGen),
            "a withdrawal of a park not yet handed over");
        AssertEqual(ParkResult.Withdrawn, direct.Park(early, resume), "parking a withdrawn op");
        AssertEqual(0, ch.RawPendingReceiveCount, "receives left on the list after a withdrawn park");

        // The owner meets a waiting sender inline: it takes its own op, so a
        // token that fires afterwards is refused.
        Assert(ch.SyncDirectSend(10, static _ => { }), "the waiting sender did not park");
        var inline = direct.RentPark();
        int inlineGen = inline.Watch();
        AssertEqual(ParkResult.Matched, direct.Park(inline, resume), "a receive with a sender waiting");
        AssertEqual(Withdrawal.Refused, ch.CancelParked(inline, inlineGen),
            "a withdrawal of a park its owner matched inline");
        AssertEqual(10, direct.TakeParked(inline), "the value the inline match carried");

        // A stale reference: the same op object, watched again as a later park,
        // is not the park the old generation names.
        var reused = direct.RentPark();
        int oldGen = reused.Watch();
        int newGen = reused.Watch();
        AssertEqual(ParkResult.Parked, direct.Park(reused, resume), "the last receive");
        AssertEqual(Withdrawal.Refused, ch.CancelParked(reused, oldGen),
            "a stale generation's withdrawal of a later park of the same op");
        AssertEqual(Withdrawal.Published, ch.CancelParked(reused, newGen),
            "the current generation's withdrawal of its own park");

        // Only the one rendezvous with a parked receive resumed anybody: a
        // withdrawal and an inline match leave the resume to their caller.
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (Volatile.Read(ref resumed) < 1 && DateTime.UtcNow < deadline) Thread.Yield();
        Thread.Sleep(20);
        AssertEqual(1, Volatile.Read(ref resumed), "parks resumed by a partner");
    }

    private static int WaitersAfter(int rendezvous)
    {
        var token = new Promise<global::BjolangRuntime.CancelReason>();
        var ch = new Channel<int>();
        var idle = new Channel<int>();

        var receiver = UnderToken(token, async () =>
        {
            for (int i = 0; i < rendezvous; i++)
                await global::BjolangRuntime.sync(Cml.Choose<int>(ch, idle));
            return default;
        });

        var sender = UnderToken(token, async () =>
        {
            for (int i = 0; i < rendezvous; i++)
                await global::BjolangRuntime.sync(global::BjolangRuntime.chansubsend(ch, i));
            return default;
        });

        receiver.ToTask().GetAwaiter().GetResult();
        sender.ToTask().GetAwaiter().GetResult();

        // Both fibers are done, so every waiter still on the list is abandoned;
        // what is asserted is that the count does not scale with the workload.
        return token.RawWaiterCount <= 64 ? 0 : token.RawWaiterCount;
    }

    // -----------------------------------------------------------------------
    // Timers
    // -----------------------------------------------------------------------

    private static void TimeoutFires()
    {
        var done = new ManualResetEventSlim(false);
        Cml.Sync(Cml.Timeout(50), _ => done.Set());
        Await(done, "a 50 ms timeout");
    }

    /// <summary>
    /// The point of a timeout is to lose most of the time. It goes second
    /// because `choose` stops publishing at the first available branch, and a
    /// branch that is never published cannot be the one under test.
    /// </summary>
    private static void TimeoutLoses()
    {
        var result = new ManualResetEventSlim(false);
        string? got = null;

        Cml.Sync(
            Cml.Choose(
                Cml.Wrap(Cml.Timeout(5000), _ => "timeout"),
                Cml.Wrap(Cml.Always(1), _ => "value")),
            v => { got = v; result.Set(); });

        Await(result, "the choose to commit");
        AssertEqual("value", got, "the wrong branch won");
    }

    /// <summary>
    /// Built once and synced twice, a relative timeout must wait the full
    /// interval BOTH times. Without the guard the deadline would be in the past
    /// by the second sync — which inside a `choose` loop means the timeout
    /// branch wins every iteration after the first, silently.
    /// </summary>
    private static void TimeoutIsRebuiltPerSync()
    {
        var ev = Cml.Timeout(120);

        var first = new ManualResetEventSlim(false);
        Cml.Sync(ev, _ => first.Set());
        Await(first, "the first sync");

        var start = DateTime.UtcNow;
        var second = new ManualResetEventSlim(false);
        Cml.Sync(ev, _ => second.Set());
        Await(second, "the second sync");

        var waited = (DateTime.UtcNow - start).TotalMilliseconds;
        Assert(waited > 60, $"the second sync returned after {waited:F0} ms, so the deadline was not rebuilt");
    }

    /// <summary>
    /// The other half of the same distinction. An absolute deadline is fixed
    /// when it is built, so a second sync after it has passed is available at
    /// once — which is what makes it usable as a budget for a whole loop.
    /// </summary>
    private static void AtIsAbsolute()
    {
        var ev = Cml.At(DateTime.UtcNow.AddMilliseconds(120));

        var first = new ManualResetEventSlim(false);
        Cml.Sync(ev, _ => first.Set());
        Await(first, "the deadline");

        var start = DateTime.UtcNow;
        var second = new ManualResetEventSlim(false);
        Cml.Sync(ev, _ => second.Set());
        Await(second, "the second sync");

        var waited = (DateTime.UtcNow - start).TotalMilliseconds;
        Assert(waited < 60, $"the second sync waited {waited:F0} ms, so the deadline restarted");
    }

    private static void AtInThePastFiresNow()
    {
        var done = new ManualResetEventSlim(false);
        Cml.Sync(Cml.At(DateTime.UtcNow.AddSeconds(-10)), _ => done.Set());
        Await(done, "a deadline that has already passed", 1000);
    }

    /// <summary>
    /// 500 sync blocks in which a 1 ms timeout is armed and races a promise
    /// completed from another thread. The deadline and the loss race constantly,
    /// so both orders of Fire vs Cancel are exercised. Each block must commit
    /// exactly once, and no late timer callback may leak into a later block —
    /// the fresh-TimeoutNode-per-arm design is what makes the latter impossible
    /// (a pooled node's cancel delegate could be fired by a PREVIOUS sync's nack,
    /// which has no CAS gate); this is the regression test for that choice.
    /// </summary>
    private static void CancelledTimeoutStaysQuiet()
    {
        int count = 0;
        for (int i = 0; i < 500; i++)
        {
            var done = new ManualResetEventSlim(false);
            var p = new Promise<int>();
            ThreadPool.UnsafeQueueUserWorkItem(_ => p.TrySetResult(1), null);

            Cml.Sync(
                Cml.Choose(
                    Cml.Wrap(p.Join(), static _ => 1),
                    Cml.Wrap(Cml.Timeout(1), static _ => 2)),
                _ => { Interlocked.Increment(ref count); done.Set(); });

            Await(done, $"sync {i}");
        }

        Thread.Sleep(100);   // let any stray timer callbacks run
        AssertEqual(500, count, "each sync must commit exactly once");
    }

    /// <summary>
    /// 2000 parked chooses, each with a ten-second deadline, each answered by a
    /// send. Every deadline loses, and a losing deadline has to leave the wheel
    /// then rather than at its due time: a service whose deadlines nearly all
    /// lose would otherwise hold a second's worth of dead entries.
    /// </summary>
    private static void LosingTimeoutsLeaveTheWheel()
    {
        const int n = 2000;
        int before = TimerWheel.LinkedCount;
        var answered = new CountdownEvent(n);

        for (int i = 0; i < n; i++)
        {
            var ch = new Channel<int>();
            Cml.Sync(
                Cml.Choose(
                    Cml.Wrap((IEvent<int>)ch, static v => v),
                    Cml.Wrap(Cml.Timeout(10_000), static _ => -1)),
                v => { if (v >= 0) answered.Signal(); });
            Cml.Sync(new ChannelSendEvent<int>(ch, i), static _ => { });
        }

        Assert(answered.Wait(5000), "every choose got its value");

        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (TimerWheel.LinkedCount > before && DateTime.UtcNow < deadline) Thread.Sleep(1);
        AssertEqual(before, TimerWheel.LinkedCount, "deadlines still in the wheel after losing");
    }

    /// <summary>
    /// The wheel has 1024 one-millisecond slots, so a 1300 ms deadline is
    /// passed over once, 276 ms in, and fires on the second lap.
    /// </summary>
    private static void TimeoutBeyondALapFires()
    {
        var done = new ManualResetEventSlim(false);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        long at = 0;

        Cml.Sync(Cml.Timeout(1300), _ => { at = clock.ElapsedMilliseconds; done.Set(); });

        Await(done, "a 1300 ms timeout", 5000);
        Assert(at >= 1290 && at < 1800, $"a 1300 ms timeout fired after {at} ms");
    }

    /// <summary>
    /// What `DynEnv` does when its fiber ends: retire the watch, for the next
    /// fiber on this thread that syncs under the same token. A watch is kept
    /// only when idle, and handed out once.
    /// </summary>
    private static void RetiredWatchIsReused()
    {
        var token = new Promise<Global.CancelReason>();
        var other = new Promise<Global.CancelReason>();

        var idle = new Global.FiberWatch(token);
        Global.FiberWatch.Retire(idle, null);
        AssertEqual(null, Global.FiberWatch.TakeRetired(other, null), "a watch taken under another token");
        Assert(ReferenceEquals(idle, Global.FiberWatch.TakeRetired(token, null)), "the retired watch was not handed out");
        AssertEqual(null, Global.FiberWatch.TakeRetired(token, null), "a watch handed out twice");

        // Armed: a park is in progress, so it has an owner and is not kept.
        var armed = new Global.FiberWatch(token);
        armed.Arm();
        Global.FiberWatch.Retire(armed, null);
        AssertEqual(null, Global.FiberWatch.TakeRetired(token, null), "an armed watch was kept");
        armed.End();

        // More than this thread has room for: the rest go to the scope, and
        // every one comes back once, whichever thread asks.
        var scope = new Global.Scope(0, null, propagate: false);
        var cells = new System.Collections.Generic.HashSet<object>();
        for (int i = 0; i < 10; i++)
        {
            var cell = new Global.FiberWatch(scope.Token);
            cells.Add(cell);
            Global.FiberWatch.Retire(cell, scope);
        }

        var taken = new System.Collections.Generic.HashSet<object>();
        var elsewhere = System.Threading.Tasks.Task.Run(() =>
        {
            // Another thread has no slots of its own, so it reaches the scope.
            var cell = Global.FiberWatch.TakeRetired(scope.Token, scope);
            return (object?)cell;
        }).Result;
        Assert(elsewhere is not null, "another thread found nothing in the scope");
        taken.Add(elsewhere!);

        while (Global.FiberWatch.TakeRetired(scope.Token, scope) is { } cell)
            Assert(taken.Add(cell), "a watch handed out twice");

        AssertEqual(10, taken.Count, "watches handed back of the 10 retired");
        Assert(taken.SetEquals(cells), "a watch came back that was never retired");
    }

    /// <summary>
    /// Run <paramref name="fibers"/> fibers under one token, each syncing on
    /// the token's own event, alone or in a choose, and fire the token.
    ///
    /// - <paramref name="parkFirst"/>: fire once every fiber is parked, so the
    ///   token's completion finds the sync's waiter and its watch both
    ///   registered. Otherwise fire as the fibers start, so some arm their
    ///   watch after the token fired.
    /// - Returns how many of the syncs raised <c>Cancelled</c>.
    /// </summary>
    private static int SyncOnOwnToken(int fibers, bool parkFirst, int round)
    {
        var token = new Promise<global::BjolangRuntime.CancelReason>();
        var never = new Channel<int>();
        var left = new CountdownEvent(fibers);
        int raised = 0, wrong = 0;

        for (int i = 0; i < fibers; i++)
        {
            bool inChoose = (i & 1) == 1;
            _ = UnderToken(token, async () =>
            {
                try
                {
                    if (inChoose)
                    {
                        var ev = Cml.Choose<int>(
                            never,
                            Cml.Wrap(global::BjolangRuntime.cancelled(token), static _ => 1));
                        if (await global::BjolangRuntime.sync(ev) != 1) Interlocked.Increment(ref wrong);
                    }
                    else
                    {
                        var why = await global::BjolangRuntime.sync(global::BjolangRuntime.cancelled(token));
                        if (why is null) Interlocked.Increment(ref wrong);
                    }
                }
                catch (Bjolang.Runtime.Cancelled) { Interlocked.Increment(ref raised); }
                left.Signal();
                return default;
            });
        }

        // Each parked fiber registers its sync's waiter and its watch.
        if (parkFirst) AwaitPark(() => token.RawWaiterCount >= 2 * fibers ? 1 : 0, "every fiber to park");

        token.TrySetResult(Reason($"round {round}"));
        if (!left.Wait(5000)) throw new Exception($"round {round}: a sync on its own token never returned");
        AssertEqual(0, wrong, $"round {round}: syncs that returned the wrong value");
        return raised;
    }

    /// <summary>
    /// `(sync (cancelled tok))` under `tok`: the event and the ambient token are
    /// one promise and become ready together, and the event wins. The token's
    /// completion commits the sync before its watch runs (see CommitWaiter).
    /// </summary>
    private static void OwnTokenEventWinsWhenParked()
    {
        for (int round = 0; round < 300; round++)
        {
            AssertEqual(0, SyncOnOwnToken(1, parkFirst: true, round), $"round {round}: one parked fiber raised");
            AssertEqual(0, SyncOnOwnToken(40, parkFirst: true, round), $"round {round}: parked fibers raised");
        }
    }

    /// The same, with the token firing while the fibers publish and arm. A
    /// fiber that arms after the token fired waits for its precommits.
    private static void OwnTokenEventWinsWhileArming()
    {
        for (int round = 0; round < 300; round++)
            AssertEqual(0, SyncOnOwnToken(40, parkFirst: false, round), $"round {round}: arming fibers raised");
    }

    // -----------------------------------------------------------------------
    // A lone sleep
    // -----------------------------------------------------------------------
    //
    // `(sync (timeout ms))` with nothing to choose between parks a SleepNode in
    // the wheel, with the fiber's resume in it. The wheel is shared by every
    // test, so these compare its count with what it was before.

    private static Global.CancelReason Reason(string why) =>
        new Global.CancelReason.Requested(BjoString.Utf8String.FromUtf16(why));

    /// Wait until the wheel holds no more than <paramref name="count"/> nodes.
    private static void AwaitWheelAt(int count, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (TimerWheel.LinkedCount > count && DateTime.UtcNow < deadline) Thread.Sleep(1);
        AssertEqual(count, TimerWheel.LinkedCount, what);
    }

    /// `Bjo.Spawn` outside a scope races no token, so this is the unwatched park.
    private static void UnwatchedSleepWakes()
    {
        int before = TimerWheel.LinkedCount;
        var done = new ManualResetEventSlim(false);
        long waited = 0;

        _ = Bjo.Spawn<Unit>(async () =>
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            await Global.sync(Global.timeout(50));
            waited = clock.ElapsedMilliseconds;
            done.Set();
            return default;
        });

        Await(done, "a 50 ms sleep");
        Assert(waited >= 45, $"a 50 ms sleep woke after {waited} ms");
        AwaitWheelAt(before, "nodes in the wheel after the sleep");
    }

    private static void WatchedSleepWakes()
    {
        int before = TimerWheel.LinkedCount;
        var token = new Promise<Global.CancelReason>();
        var done = new ManualResetEventSlim(false);
        long waited = 0;
        bool cancelled = false;

        _ = UnderToken(token, async () =>
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            try { await Global.sync(Global.timeout(50)); }
            catch (Bjolang.Runtime.Cancelled) { cancelled = true; }
            waited = clock.ElapsedMilliseconds;

            // The cell is idle again, so the next park can arm it.
            await Global.sync(Global.timeout(5));
            done.Set();
            return default;
        });

        Await(done, "two sleeps under a token");
        Assert(!cancelled, "a sleep under a token that never fired raised");
        Assert(waited >= 45, $"a 50 ms sleep woke after {waited} ms");
        AwaitWheelAt(before, "nodes in the wheel after the sleeps");
    }

    private static void SleepUntilDeadlineWakes()
    {
        var token = new Promise<Global.CancelReason>();
        var done = new ManualResetEventSlim(false);
        var at = DateTime.UtcNow.AddMilliseconds(80);
        DateTime woke = default;

        _ = UnderToken(token, async () =>
        {
            await Global.sync(Cml.At(at));
            woke = DateTime.UtcNow;
            done.Set();
            return default;
        });

        Await(done, "a sleep until a deadline");
        Assert(woke >= at.AddMilliseconds(-5), $"woke {(at - woke).TotalMilliseconds:F0} ms before the deadline");
    }

    /// A deadline that has come goes the general way, which commits it at once.
    private static void ZeroSleepIsAvailable()
    {
        var token = new Promise<Global.CancelReason>();
        var done = new ManualResetEventSlim(false);

        _ = UnderToken(token, async () =>
        {
            await Global.sync(Global.timeout(0));
            await Global.sync(Cml.At(DateTime.UtcNow.AddSeconds(-1)));
            done.Set();
            return default;
        });

        Await(done, "two syncs on timers that are due", 1000);
    }

    private static void SleepIsCancelled()
    {
        int before = TimerWheel.LinkedCount;
        var token = new Promise<Global.CancelReason>();
        var done = new ManualResetEventSlim(false);
        bool cancelled = false;
        long waited = 0;

        _ = UnderToken(token, async () =>
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            try { await Global.sync(Global.timeout(10_000)); }
            catch (Bjolang.Runtime.Cancelled) { cancelled = true; }
            waited = clock.ElapsedMilliseconds;
            done.Set();
            return default;
        });

        AwaitPark(() => TimerWheel.LinkedCount - before, "the sleep to enter the wheel");
        token.TrySetResult(Reason("wake up"));

        Await(done, "the cancelled sleep to resume");
        Assert(cancelled, "a sleep under a fired token did not raise Cancelled");
        Assert(waited < 5000, $"the cancelled sleep resumed after {waited} ms");
        AwaitWheelAt(before, "nodes in the wheel after the cancel");
    }

    private static void SleepUnderFiredToken()
    {
        int before = TimerWheel.LinkedCount;
        var token = new Promise<Global.CancelReason>();
        token.TrySetResult(Reason("already cancelled"));
        var done = new ManualResetEventSlim(false);
        bool cancelled = false;

        _ = UnderToken(token, async () =>
        {
            try { await Global.sync(Global.timeout(10_000)); }
            catch (Bjolang.Runtime.Cancelled) { cancelled = true; }
            done.Set();
            return default;
        });

        Await(done, "the sleep under a fired token", 1000);
        Assert(cancelled, "a sleep under a token that had already fired did not raise");
        AssertEqual(before, TimerWheel.LinkedCount, "nodes in the wheel");
    }

    /// <summary>
    /// The token fires while fibers are sleeping 1-3 ms, so it lands before the
    /// park, during it, and as the tick fires it. Each fiber must resume exactly
    /// once, whether it woke or raised: a lost resume is a fiber that never
    /// comes back, and a double one is a count above N.
    /// </summary>
    private static void SleepCancelRace()
    {
        const int Trials = 200;
        const int N = 8;
        int before = TimerWheel.LinkedCount;

        for (int trial = 0; trial < Trials; trial++)
        {
            var token = new Promise<Global.CancelReason>();
            var done = new CountdownEvent(N);
            int resumed = 0;

            for (int i = 0; i < N; i++)
            {
                int ms = 1 + (trial + i) % 3;
                int spin = (trial * 7 + i * 13) % 97;

                _ = UnderToken(token, async () =>
                {
                    for (int s = 0; s < spin; s++) Thread.SpinWait(1);

                    try { await Global.sync(Global.timeout(ms)); }
                    catch (Bjolang.Runtime.Cancelled) { }

                    Interlocked.Increment(ref resumed);
                    done.Signal();
                    return default;
                });
            }

            Thread.SpinWait((trial * 31) % 4096);
            token.TrySetResult(Reason($"trial {trial}"));

            Assert(done.Wait(5000), $"trial {trial}: {done.CurrentCount} of {N} fibers never resumed");
            AssertEqual(N, Volatile.Read(ref resumed), $"trial {trial}: resumes");
        }

        AwaitWheelAt(before, "nodes in the wheel after the race");
    }

    /// <summary>
    /// The gate driven by hand, so that each order happens for certain: a cancel
    /// before the park, a cancel of a parked sleep, and a cancel after the tick.
    /// </summary>
    private static void SleepGateHasOneWinner()
    {
        int before = TimerWheel.LinkedCount;
        int resumed = 0;
        IResume resume = Resumes.Of(() => Interlocked.Increment(ref resumed));

        // Withdrawn before it parked: the owner's park finds it so, links
        // nothing, and leaves the resume to its caller.
        var early = new SleepNode(10_000);
        AssertEqual(Withdrawal.Unpublished, early.CancelParked(null!, 0), "a cancel before the park");
        AssertEqual(ParkResult.Withdrawn, early.Park(null!, resume), "parking a withdrawn sleep");
        AssertEqual(before, TimerWheel.LinkedCount, "nodes in the wheel after a withdrawn park");

        // Withdrawn while parked: once only, and the node leaves the wheel.
        var parked = new SleepNode(10_000);
        AssertEqual(ParkResult.Parked, parked.Park(null!, resume), "a sleep");
        AssertEqual(before + 1, TimerWheel.LinkedCount, "nodes in the wheel while it sleeps");
        AssertEqual(Withdrawal.Published, parked.CancelParked(null!, 0), "a cancel of a parked sleep");
        AssertEqual(Withdrawal.Refused, parked.CancelParked(null!, 0), "a second cancel");
        AssertEqual(before, TimerWheel.LinkedCount, "nodes in the wheel after the cancel");

        // Fired first: the tick resumes it, and a later cancel is refused.
        var fired = new SleepNode(1);
        AssertEqual(ParkResult.Parked, fired.Park(null!, resume), "a short sleep");
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (Volatile.Read(ref resumed) == 0 && DateTime.UtcNow < deadline) Thread.Sleep(1);
        AssertEqual(Withdrawal.Refused, fired.CancelParked(null!, 0), "a cancel after the tick");

        Thread.Sleep(20);
        AssertEqual(1, Volatile.Read(ref resumed), "resumes: only the tick's");
    }

    private static void SpecTimeoutFires()
    {
        var done = new ManualResetEventSlim(false);
        Cml.Sync(Cml.TimeoutViaCombinators(50), _ => done.Set());
        Await(done, "a 50 ms combinator timeout");
    }

    private static void SpecTimeoutLoses()
    {
        var result = new ManualResetEventSlim(false);
        string? got = null;

        Cml.Sync(
            Cml.Choose(
                Cml.Wrap(Cml.TimeoutViaCombinators(5000), static _ => "timeout"),
                Cml.Wrap(Cml.Always(1), static _ => "value")),
            v => { got = v; result.Set(); });

        Await(result, "the choose to commit");
        AssertEqual("value", got, "the wrong branch won");
    }

    // -----------------------------------------------------------------------
    // Choice order
    // -----------------------------------------------------------------------

    /// <summary>
    /// Publish order is priority: with randomization off, the first ready
    /// branch wins every time. This is a documented semantic, not an accident —
    /// pin it so a change to the publish loop cannot silently alter it.
    /// </summary>
    private static void ChooseIsDeterministicByDefault()
    {
        for (int i = 0; i < 100; i++)
        {
            string? got = null;
            var done = new ManualResetEventSlim(false);
            Cml.Sync(
                Cml.Choose(Cml.Always("first"), Cml.Always("second")),
                v => { got = v; done.Set(); });
            Await(done, "the choose");
            AssertEqual("first", got, "publish order is priority; the first ready branch must win");
        }
    }

    /// <summary>
    /// With randomization on, every always-ready branch must eventually win.
    /// Four branches over up to 400 syncs: the chance of missing one by luck is
    /// (3/4)^400 per branch, i.e. zero for test purposes.
    /// </summary>
    private static void RandomizedChooseIsFair()
    {
        Cml.RandomizeChoice = true;
        try
        {
            var seen = new System.Collections.Generic.HashSet<string>();
            for (int i = 0; i < 400 && seen.Count < 4; i++)
            {
                string? got = null;
                var done = new ManualResetEventSlim(false);
                Cml.Sync(
                    Cml.Choose(Cml.Always("a"), Cml.Always("b"), Cml.Always("c"), Cml.Always("d")),
                    v => { got = v; done.Set(); });
                Await(done, "the choose");
                seen.Add(got!);
            }
            AssertEqual(4, seen.Count, "with randomization every always-ready branch must eventually win");
        }
        finally
        {
            Cml.RandomizeChoice = false;
        }
    }

    // -----------------------------------------------------------------------
    // Detach / Forward
    // -----------------------------------------------------------------------

    /// <summary>
    /// Detaching is what "throw away this handle" has to mean for a promise.
    /// Dropping the reference would lose the exception inside it silently,
    /// because nothing else is watching.
    /// </summary>
    private static void DetachReportsFailure()
    {
        var reported = new ManualResetEventSlim(false);
        Exception? seen = null;

        var previous = Scheduler.UnhandledException;
        Scheduler.UnhandledException = ex => { seen = ex; reported.Set(); };

        try
        {
            var p = new Promise<int>();
            p.Detach();
            p.TrySetException(new InvalidOperationException("boom"));

            Await(reported, "the detached failure to be reported");
            Assert(seen is InvalidOperationException, $"reported the wrong exception: {seen}");
            AssertEqual("boom", seen!.Message, "the exception lost its message");
        }
        finally
        {
            Scheduler.UnhandledException = previous;
        }
    }

    private static void DetachIsQuietOnSuccess()
    {
        var reported = new ManualResetEventSlim(false);

        var previous = Scheduler.UnhandledException;
        Scheduler.UnhandledException = _ => reported.Set();

        try
        {
            var p = new Promise<int>();
            p.Detach();
            p.TrySetResult(7);

            AssertNoSignal(reported, "a successful detached promise reporting a failure");
        }
        finally
        {
            Scheduler.UnhandledException = previous;
        }
    }

    /// <summary>
    /// A ready branch commits while the sync is published, and its continuation
    /// runs there. An exception from it cannot be the sync's answer, which the
    /// continuation already is, so it is reported, as one from a continuation
    /// a partner's thread runs is. It was dropped.
    /// </summary>
    private static void InlineContinuationFailureIsReported()
    {
        var reported = new ManualResetEventSlim(false);
        Exception? seen = null;

        var previous = Scheduler.UnhandledException;
        Scheduler.UnhandledException = ex => { seen = ex; reported.Set(); };

        try
        {
            Cml.Sync(Cml.Always(1), static _ => throw new InvalidOperationException("from the continuation"));

            Await(reported, "the continuation's failure to be reported");
            AssertEqual("from the continuation", seen?.Message, "reported the wrong exception");
        }
        finally
        {
            Scheduler.UnhandledException = previous;
        }
    }

    /// <summary>
    /// The first branch parks on a channel, and a partner commits it while the
    /// second is published: here the second's guard sends to the channel, so
    /// that the order is certain, and then raises. The winner's continuation
    /// runs once, and the guard's exception is reported rather than dropped.
    /// </summary>
    private static void GuardRaisingAfterAWinIsReported()
    {
        var reported = new ManualResetEventSlim(false);
        var won = new ManualResetEventSlim(false);
        Exception? seen = null;
        int ran = 0;
        var ch = new Channel<int>();

        var previous = Scheduler.UnhandledException;
        Scheduler.UnhandledException = ex => { seen = ex; reported.Set(); };

        try
        {
            Cml.Sync(
                Cml.Choose(
                    (IEvent<int>)ch,
                    Cml.Guard<int>(() =>
                    {
                        Cml.Sync(new ChannelSendEvent<int>(ch, 5), static _ => { });
                        throw new InvalidOperationException("from the guard");
                    })),
                _ => { Interlocked.Increment(ref ran); won.Set(); });

            Await(reported, "the guard's failure to be reported");
            Await(won, "the winner's continuation");
            AssertEqual("from the guard", seen?.Message, "reported the wrong exception");
            Thread.Sleep(50);
            AssertEqual(1, ran, "the winner's continuation runs once");
        }
        finally
        {
            Scheduler.UnhandledException = previous;
        }
    }

    /// <summary>
    /// A guard that raises before any branch has won ends the sync: the
    /// exception is the sync's answer, and nothing is reported.
    /// </summary>
    private static void GuardRaisingFirstRaises()
    {
        var reported = new ManualResetEventSlim(false);
        int ran = 0;

        var previous = Scheduler.UnhandledException;
        Scheduler.UnhandledException = _ => reported.Set();

        try
        {
            Exception? raised = null;

            try
            {
                Cml.Sync(Cml.Guard<int>(static () => throw new InvalidOperationException("first")), _ => Interlocked.Increment(ref ran));
            }
            catch (InvalidOperationException ex)
            {
                raised = ex;
            }

            AssertEqual("first", raised?.Message, "the sync did not raise the guard's exception");
            AssertEqual(0, ran, "a continuation ran for a sync that raised");
            AssertNoSignal(reported, "a sync's own exception reported as unhandled");
        }
        finally
        {
            Scheduler.UnhandledException = previous;
        }
    }

    /// <summary>
    /// What a child cancellation token is built out of: cancelling a parent
    /// scope has to cancel everything under it.
    /// </summary>
    private static void ForwardPipesOutcome()
    {
        var parent = new Promise<int>();
        var child = new Promise<int>();
        parent.Forward(child);

        Assert(!child.IsCompleted, "the child landed before the parent");

        parent.TrySetResult(42);

        var done = new ManualResetEventSlim(false);
        int got = 0;
        Cml.Sync(child.Join(), r => { got = r.Value; done.Set(); });

        Await(done, "the forwarded outcome");
        AssertEqual(42, got, "the child got the wrong value");
    }

    // -----------------------------------------------------------------------
    // B3
    // -----------------------------------------------------------------------

    /// <summary>
    /// Before the fix this never returned: the receive branch dequeued the send
    /// branch's own op, claimed the shared state W-&gt;C, then failed to drive that
    /// same state W-&gt;S, reset, re-queued and retried forever. Reaching the end of
    /// this method at all is the assertion.
    /// </summary>
    private static void SelfChooseTerminates()
    {
        var ch = new Channel<int>();
        var published = new ManualResetEventSlim(false);

        Cml.Sync(
            Cml.Choose(
                Cml.Wrap(new ChannelSendEvent<int>(ch, 42), _ => "sent"),
                Cml.Wrap(new ChannelReceiveEvent<int>(ch), v => $"got {v}")),
            _ => { });

        published.Set();
        Await(published, "publish to return", 1000);
    }

    /// <summary>
    /// The self-choose must not merely avoid spinning, it must stay live: both of
    /// its branches remain genuinely offered to other threads.
    /// </summary>
    private static void SelfChoosePairsExternally()
    {
        var ch = new Channel<int>();
        var chooserDone = new ManualResetEventSlim(false);
        var partnerDone = new ManualResetEventSlim(false);
        string? chooserResult = null;
        int received = -1;

        Cml.Sync(
            Cml.Choose(
                Cml.Wrap(new ChannelSendEvent<int>(ch, 42), _ => "sent"),
                Cml.Wrap(new ChannelReceiveEvent<int>(ch), v => $"got {v}")),
            r => { chooserResult = r; chooserDone.Set(); });

        // An outside receiver should take the send branch.
        Cml.Sync(new ChannelReceiveEvent<int>(ch), v => { received = v; partnerDone.Set(); });

        Await(chooserDone, "the self-choose to commit");
        Await(partnerDone, "the external receiver to commit");

        AssertEqual("sent", chooserResult, "self-choose picked the wrong branch");
        AssertEqual(42, received, "partner received the wrong value");
    }

    /// <summary>Two sync blocks that each offer both directions must pair with each other.</summary>
    private static void SymmetricSelfChooses()
    {
        var ch = new Channel<int>();
        var first = new ManualResetEventSlim(false);
        var second = new ManualResetEventSlim(false);

        Cml.Sync(
            Cml.Choose(
                Cml.Wrap(new ChannelSendEvent<int>(ch, 1), _ => "sent"),
                Cml.Wrap(new ChannelReceiveEvent<int>(ch), v => $"got {v}")),
            _ => first.Set());

        Cml.Sync(
            Cml.Choose(
                Cml.Wrap(new ChannelSendEvent<int>(ch, 2), _ => "sent"),
                Cml.Wrap(new ChannelReceiveEvent<int>(ch), v => $"got {v}")),
            _ => second.Set());

        Await(first, "the first symmetric choose");
        Await(second, "the second symmetric choose");
    }

    /// <summary>
    /// choose(send a, recv b) against choose(send b, recv a), started together,
    /// many times over.
    ///
    /// Each side parks its first branch and then, publishing its second,
    /// claims itself and finds the other's op, whose state is claimed too: the
    /// other side is doing the same thing in the other channel. Skipping a
    /// claimed partner left all four ops parked and both syncs waiting, each
    /// with a partner it could have taken. A cold JIT widens the window enough
    /// that a compiled program hit it on its first such rendezvous.
    /// </summary>
    private static void CrossedChoosesAlwaysPair()
    {
        const int rounds = 3000;
        Channel<int>[] chans = new Channel<int>[2];
        var start = new Barrier(3);
        var done = new[] { new SemaphoreSlim(0), new SemaphoreSlim(0) };
        int stop = 0;
        var threads = new Thread[2];

        for (int t = 0; t < 2; t++)
        {
            int me = t;
            threads[t] = new Thread(() =>
            {
                while (true)
                {
                    start.SignalAndWait();
                    if (Volatile.Read(ref stop) != 0) return;
                    var mine = chans[me];
                    var theirs = chans[1 - me];
                    Cml.Sync(
                        Cml.Choose<int>(
                            Cml.Wrap(new ChannelSendEvent<int>(mine, me), _ => 0),
                            Cml.Wrap<int, int>(theirs, _ => 1)),
                        _ => done[me].Release());
                }
            }) { IsBackground = true };
            threads[t].Start();
        }

        int lost = -1;
        for (int r = 0; r < rounds && lost < 0; r++)
        {
            chans[0] = new Channel<int>();
            chans[1] = new Channel<int>();
            start.SignalAndWait();
            if (!done[0].Wait(5000) || !done[1].Wait(5000)) lost = r;
        }

        Volatile.Write(ref stop, 1);
        if (lost < 0) start.SignalAndWait();

        Assert(lost < 0, $"round {lost}: the two chooses both parked without pairing");
    }

    // -----------------------------------------------------------------------
    // B1
    // -----------------------------------------------------------------------

    /// <summary>
    /// choose(withNack(choose(recvA, recvB)), recvC), and A wins.
    ///
    /// The winning id is a grandchild of the withNack's id. With a flat id set the
    /// winner simply "is not my id", so the nack fired even though the withNack's
    /// own subtree committed — in a server protocol, cancelling the very request
    /// you just succeeded at.
    /// </summary>
    private static void NackSilentWhenSubtreeWins()
    {
        var a = new Channel<int>();
        var b = new Channel<int>();
        var c = new Channel<int>();

        var nackFired = new ManualResetEventSlim(false);
        var done = new ManualResetEventSlim(false);
        string? result = null;

        Cml.Sync(
            Cml.Choose(
                Cml.WithNack(nack =>
                {
                    Cml.Sync(nack, _ => nackFired.Set());
                    return Cml.Choose(
                        Cml.Wrap(new ChannelReceiveEvent<int>(a), v => $"a{v}"),
                        Cml.Wrap(new ChannelReceiveEvent<int>(b), v => $"b{v}"));
                }),
                Cml.Wrap(new ChannelReceiveEvent<int>(c), v => $"c{v}")),
            r => { result = r; done.Set(); });

        Cml.Sync(new ChannelSendEvent<int>(a, 1), _ => { });

        Await(done, "the choose to commit");
        AssertEqual("a1", result, "wrong branch won");
        AssertNoSignal(nackFired, "the nack of the winning withNack subtree fired");
    }

    private static void NackFiresWhenOutsideBranchWins()
    {
        var a = new Channel<int>();
        var b = new Channel<int>();
        var c = new Channel<int>();

        var nackFired = new ManualResetEventSlim(false);
        var done = new ManualResetEventSlim(false);
        string? result = null;

        Cml.Sync(
            Cml.Choose(
                Cml.WithNack(nack =>
                {
                    Cml.Sync(nack, _ => nackFired.Set());
                    return Cml.Choose(
                        Cml.Wrap(new ChannelReceiveEvent<int>(a), v => $"a{v}"),
                        Cml.Wrap(new ChannelReceiveEvent<int>(b), v => $"b{v}"));
                }),
                Cml.Wrap(new ChannelReceiveEvent<int>(c), v => $"c{v}")),
            r => { result = r; done.Set(); });

        Cml.Sync(new ChannelSendEvent<int>(c, 9), _ => { });

        Await(done, "the choose to commit");
        AssertEqual("c9", result, "wrong branch won");
        Await(nackFired, "the losing withNack subtree's nack");
    }

    /// <summary>
    /// A partner that pairs with a parked op marks the state synchronized under
    /// the channel's lock, and writes the winner's id after it lets go. A
    /// withNack that looks at the state in that gap, just after it published,
    /// read the id as -1, took it for a branch before its own, and fired its
    /// nack for the branch that won. A thread that sends without pause hits
    /// the gap.
    /// </summary>
    private static void NackSilentWhenSubtreeWinsDuringPublish()
    {
        const int Rounds = 1_000_000;
        var a = new Channel<int>();
        var idle = new Channel<int>();
        int falseFires = 0;
        int committed = 0;
        bool stop = false;

        var sender = new Thread(() =>
        {
            while (!Volatile.Read(ref stop)) a.TryDirectSend(1);
        }) { IsBackground = true };
        sender.Start();

        try
        {
            for (int i = 0; i < Rounds; i++)
            {
                int before = Volatile.Read(ref committed);
                Cml.Sync(
                    Cml.Choose(
                        Cml.WithNack(nack =>
                        {
                            Cml.Sync(nack, _ => Interlocked.Increment(ref falseFires));
                            return new ChannelReceiveEvent<int>(a);
                        }),
                        new ChannelReceiveEvent<int>(idle)),
                    _ => Interlocked.Increment(ref committed));

                // No Sleep(1) fallback: a commit that waits for a worker to
                // wake would cost a full millisecond, and some thousand of
                // them took the test past its timeout.
                var spin = new SpinWait();
                while (Volatile.Read(ref committed) == before) spin.SpinOnce(sleep1Threshold: -1);
            }
        }
        finally
        {
            Volatile.Write(ref stop, true);
            sender.Join();
        }

        // A nack is completed on the committing side, and its waiter may run a
        // moment later.
        Thread.Sleep(100);
        AssertEqual(0, Volatile.Read(ref falseFires), "nacks fired for a withNack whose subtree won");
    }

    // -----------------------------------------------------------------------
    // B2
    // -----------------------------------------------------------------------

    /// <summary>
    /// withNack publishes its generated event with its OWN id, so a withNack nested
    /// (through a wrap) inside another registers a second nack under the same id.
    /// Keying nacks by id meant the inner one overwrote the outer one and the outer
    /// nack was silently never fired.
    /// </summary>
    private static void NestedNacksBothFire()
    {
        var a = new Channel<int>();
        var b = new Channel<int>();

        var outerFired = new ManualResetEventSlim(false);
        var innerFired = new ManualResetEventSlim(false);
        var done = new ManualResetEventSlim(false);

        Cml.Sync(
            Cml.Choose(
                Cml.WithNack(outer =>
                {
                    Cml.Sync(outer, _ => outerFired.Set());
                    return Cml.Wrap(
                        Cml.WithNack(inner =>
                        {
                            Cml.Sync(inner, _ => innerFired.Set());
                            return new ChannelReceiveEvent<int>(a);
                        }),
                        v => $"a{v}");
                }),
                Cml.Wrap(new ChannelReceiveEvent<int>(b), v => $"b{v}")),
            _ => done.Set());

        Cml.Sync(new ChannelSendEvent<int>(b, 7), _ => { });

        Await(done, "the choose to commit");
        Await(innerFired, "the inner nack");
        Await(outerFired, "the outer nack (overwritten by the inner one before the fix)");
    }

    // -----------------------------------------------------------------------
    // B4 / B10
    // -----------------------------------------------------------------------

    private static void AlwaysWinsChoose()
    {
        var idle = new Channel<int>();
        var done = new ManualResetEventSlim(false);
        string? result = null;

        Cml.Sync(
            Cml.Choose(
                Cml.Wrap(new ChannelReceiveEvent<int>(idle), v => $"chan{v}"),
                Cml.Always("always")),
            r => { result = r; done.Set(); });

        Await(done, "Always to commit");
        AssertEqual("always", result, "Always did not win against an idle channel");
    }

    /// <summary>
    /// Always is published second, after a channel branch has already parked an
    /// operation. It must still commit rather than find the state busy and vanish.
    /// </summary>
    private static void AlwaysAfterParkedBranch()
    {
        var idle = new Channel<int>();

        for (int i = 0; i < 200; i++)
        {
            var done = new ManualResetEventSlim(false);
            Cml.Sync(
                Cml.Choose(
                    Cml.Wrap(new ChannelReceiveEvent<int>(idle), v => $"chan{v}"),
                    Cml.Always("always")),
                _ => done.Set());

            Await(done, $"Always to commit on iteration {i}", 2000);
        }
    }

    // -----------------------------------------------------------------------
    // B7
    // -----------------------------------------------------------------------

    /// <summary>
    /// Run <paramref name="iterations"/> chooses in which the `idle` branch always
    /// loses, and return how many dead entries it is left holding.
    ///
    /// Reads <c>RawPendingReceiveCount</c>, not <c>PendingReceiveCount</c>: the latter
    /// cleans before counting, so it reports 0 whether or not the bug is present and
    /// cannot witness a leak at all.
    /// </summary>
    private static int StrandedAfter(int iterations)
    {
        var busy = new Channel<int>();
        var idle = new Channel<int>();

        for (int i = 0; i < iterations; i++)
        {
            var done = new ManualResetEventSlim(false);

            Cml.Sync(
                Cml.Choose(
                    new ChannelReceiveEvent<int>(busy),
                    new ChannelReceiveEvent<int>(idle)),
                _ => done.Set());

            Cml.Sync(new ChannelSendEvent<int>(busy, i), _ => { });
            Await(done, $"iteration {i}", 2000);
        }

        return idle.RawPendingReceiveCount;
    }

    // ---- the direct park ---------------------------------------------------
    //
    // A sync that offers one channel operation has nothing to arbitrate and no
    // nack to fire, so it parks an op with no SyncState and commits
    // unconditionally when a partner arrives. That is only sound while such an
    // op can never be a branch of a choose, because an unconditional commit
    // cannot be withdrawn.
    //
    // The invariant is structural — SyncDirect is reachable only from the top of
    // a sync, never from Publish — so these assert it where it would break.

    /// <summary>Park, then wait for the park to be visible in the channel.</summary>
    private static void AwaitPark(Func<int> count, string what, int timeoutMs = 5000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (count() == 0)
        {
            if (sw.ElapsedMilliseconds > timeoutMs)
                throw new AssertionException($"timed out waiting for {what}");
            Thread.Sleep(1);
        }
    }

    private static void BareSyncParksDirectly()
    {
        var ch = new Channel<int>();

        // Through the event awaiter, which is the path `(sync ev)` compiles to.
        // `await ch` would take the struct awaiter instead, which is a different
        // entry point to the same parked shape.
        _ = Bjo.Spawn<int>(async () => await (IEvent<int>)ch);

        AwaitPark(() => ch.RawPendingReceiveCount, "the receive to park");

        AssertEqual(1, ch.RawDirectReceiveCount,
            "a sync offering one channel operation must park without a SyncState");

        // And it still pairs.
        Cml.Sync(new ChannelSendEvent<int>(ch, 7), _ => { });
    }

    /// <summary>
    /// A fiber's builder hands the runtime's awaiters its box. A builder from
    /// outside, here a Task's, hands them a delegate, which they wrap. Each
    /// awaiter must resume it: a sync on a receive, on a choose, on a sleep,
    /// and an await of a promise and of a channel.
    /// </summary>
    private static void TaskAwaitsRuntimeAwaiters()
    {
        var a = new Channel<int>();
        var b = new Channel<int>();
        var never = new Channel<int>();
        var d = new Channel<int>();
        var p = new Promise<int>();

        async System.Threading.Tasks.Task<int> Body()
        {
            int x = await Global.sync((IEvent<int>)a);
            int y = await Global.sync(Cml.Choose<int>(never, b));
            await Global.sync(Global.timeout(5));
            int z = await p;
            int w = await d;
            return x + y + z + w;
        }

        var task = System.Threading.Tasks.Task.Run(Body);

        Cml.Sync(new ChannelSendEvent<int>(a, 1), _ => { });
        Cml.Sync(new ChannelSendEvent<int>(b, 2), _ => { });
        p.TrySetResult(3);
        Cml.Sync(new ChannelSendEvent<int>(d, 4), _ => { });

        Assert(task.Wait(5000), "the Task did not finish");
        AssertEqual(10, task.Result, "the sum the Task received");
    }

    private static void ChooseNeverParksDirectly()
    {
        var a = new Channel<int>();
        var b = new Channel<int>();

        _ = Bjo.Spawn<int>(async () => await Cml.Choose<int>(a, b));

        AwaitPark(() => a.RawPendingReceiveCount, "the choose to park");
        AwaitPark(() => b.RawPendingReceiveCount, "the choose to park in both");

        AssertEqual(0, a.RawDirectReceiveCount,
            "a choose branch parked directly, and a direct op cannot be withdrawn");
        AssertEqual(0, b.RawDirectReceiveCount,
            "a choose branch parked directly, and a direct op cannot be withdrawn");

        Cml.Sync(new ChannelSendEvent<int>(a, 1), _ => { });
    }

    /// <summary>
    /// The two protocols have to interoperate in both directions, because which
    /// side of a rendezvous is direct is decided independently by each side.
    /// </summary>
    private static void DirectPairsWithChooseSend()
    {
        var ch = new Channel<int>();
        var other = new Channel<int>();
        var got = new ManualResetEventSlim(false);
        int seen = 0;

        _ = Bjo.Spawn<int>(async () =>
        {
            seen = await (IEvent<int>)ch;
            got.Set();
            return seen;
        });

        AwaitPark(() => ch.RawPendingReceiveCount, "the direct receive to park");
        AssertEqual(1, ch.RawDirectReceiveCount, "the receive was not direct");

        // A send offered under a choose, so it arrives with a SyncState.
        Cml.Sync(
            Cml.Choose(
                new ChannelSendEvent<int>(ch, 99),
                new ChannelSendEvent<int>(other, 0)),
            _ => { });

        Await(got, "the directly parked receive to be resumed by a choose send");
        AssertEqual(99, seen, "the value did not survive the pairing");
    }

    private static void DirectSendPairsWithChooseReceive()
    {
        var ch = new Channel<int>();
        var other = new Channel<int>();
        var sent = new ManualResetEventSlim(false);

        _ = Bjo.Spawn<Unit>(async () =>
        {
            await (IEvent<Unit>)new ChannelSendEvent<int>(ch, 55);
            sent.Set();
            return default;
        });

        AwaitPark(() => ch.RawPendingSendCount, "the direct send to park");
        AssertEqual(1, ch.RawDirectSendCount, "the send was not direct");

        int seen = 0;
        var got = new ManualResetEventSlim(false);
        Cml.Sync(
            Cml.Choose(
                new ChannelReceiveEvent<int>(ch),
                new ChannelReceiveEvent<int>(other)),
            v => { seen = v; got.Set(); });

        Await(got, "the choose receive to take the directly parked send");
        Await(sent, "the directly parked send to be resumed");
        AssertEqual(55, seen, "the value did not survive the pairing");
    }

    /// <summary>
    /// The core B7 assertion. Cleanup is triggered by parks and only runs past a
    /// threshold, so the guarantee is BOUNDED, not zero — a handful of recent losers
    /// are legitimately still parked at any moment.
    ///
    /// Boundedness is therefore tested the only way it can honestly be tested: by
    /// asking whether the residue grows with the workload. B7 was unbounded growth, so
    /// eight times the iterations producing the same small residue is the fix.
    /// </summary>
    private static void StaleOpsStayBounded()
    {
        int few = StrandedAfter(500);
        int many = StrandedAfter(4000);

        Assert(many <= 128,
            $"4000 losing branches left {many} stranded, past the expected bound");

        Assert(many <= few + 64,
            $"stranding grows with the iteration count: 500 -> {few}, 4000 -> {many}");
    }

    /// <summary>
    /// The accepted cost of the trade, pinned so nobody widens it by accident.
    ///
    /// A channel offered in exactly one choose and then abandoned never parks again, so
    /// its park counter never reaches the sweep threshold and its single loser stays
    /// put. One entry per abandoned channel is bounded and collectable with the channel
    /// itself; what would NOT be acceptable is that number rising.
    /// </summary>
    private static void AbandonedChannelKeepsAtMostOne()
    {
        var busy = new Channel<int>();
        var idle = new Channel<int>();
        var done = new ManualResetEventSlim(false);

        Cml.Sync(
            Cml.Choose(
                new ChannelReceiveEvent<int>(busy),
                new ChannelReceiveEvent<int>(idle)),
            _ => done.Set());

        Cml.Sync(new ChannelSendEvent<int>(busy, 1), _ => { });
        Await(done, "the busy branch to win", 2000);

        Thread.Sleep(100);

        int stranded = idle.RawPendingReceiveCount;
        Assert(stranded <= 1,
            $"An abandoned channel kept {stranded} dead entries, expected at most 1");
    }

    /// <summary>
    /// The safety side of the fix, and the one that would catch an over-eager cleanup:
    /// an operation whose block has NOT committed is still live and must survive.
    /// Reclaiming it would lose a genuine waiter and hang the receiver forever.
    /// </summary>
    private static void LiveReceiveSurvivesCleanup()
    {
        var live = new Channel<int>();
        var busy = new Channel<int>();
        var received = new ManualResetEventSlim(false);
        int got = -1;

        // A plain receive that nobody will satisfy yet. This must stay parked.
        Cml.Sync(new ChannelReceiveEvent<int>(live), v => { got = v; received.Set(); });

        // Churn unrelated chooses so cleanup runs repeatedly against `live`.
        for (int i = 0; i < 50; i++)
        {
            var done = new ManualResetEventSlim(false);
            Cml.Sync(
                Cml.Choose(
                    new ChannelReceiveEvent<int>(busy),
                    new ChannelReceiveEvent<int>(live)),
                _ => done.Set());

            Cml.Sync(new ChannelSendEvent<int>(busy, i), _ => { });
            Await(done, $"iteration {i}", 2000);
        }

        // The original live receive must still be there and must still work.
        Cml.Sync(new ChannelSendEvent<int>(live, 99), _ => { });
        Await(received, "the still-parked receive to be satisfied", 2000);
        AssertEqual(99, got, "value delivered to the surviving receive");
    }

    /// <summary>
    /// withNack builds a deeper event tree, so the losing branch is published through
    /// a different path. Confirm registration still happens there.
    /// </summary>
    private static void WithNackLosersBounded()
    {
        const int iterations = 200;

        var busy = new Channel<int>();
        var idle = new Channel<int>();

        for (int i = 0; i < iterations; i++)
        {
            var done = new ManualResetEventSlim(false);

            Cml.Sync(
                Cml.Choose(
                    new ChannelReceiveEvent<int>(busy),
                    Cml.WithNack(nack =>
                    {
                        Cml.Sync(nack, _ => { });
                        return new ChannelReceiveEvent<int>(idle);
                    })),
                _ => done.Set());

            Cml.Sync(new ChannelSendEvent<int>(busy, i), _ => { });
            Await(done, $"iteration {i}", 2000);
        }

        int stranded = idle.RawPendingReceiveCount;
        Assert(stranded <= 128,
            $"withNack losing branches stranded {stranded} of {iterations}, past the expected bound");
    }

    // -----------------------------------------------------------------------
    // Sanity
    // -----------------------------------------------------------------------

    private static void WrapMapsValue()
    {
        var ch = new Channel<int>();
        var done = new ManualResetEventSlim(false);
        string? result = null;

        Cml.Sync(Cml.Wrap(new ChannelReceiveEvent<int>(ch), v => $"<{v}>"),
                 r => { result = r; done.Set(); });

        Cml.Sync(new ChannelSendEvent<int>(ch, 5), _ => { });

        Await(done, "the wrapped receive");
        AssertEqual("<5>", result, "wrap did not map the value");
    }

    /// <summary>
    /// A wrap function is applied on the fiber that synced, after the commit.
    /// Applied by the thread that committed, its exception unwound into the
    /// sender's sync, and the receiver was never resumed at all.
    /// </summary>
    private static void WrapThrowsOnTheSyncingFiber()
    {
        var ch = new Channel<int>();
        var caught = new ManualResetEventSlim(false);
        string? message = null;

        _ = Bjo.Spawn<Unit>(async () =>
        {
            try
            {
                await global::BjolangRuntime.sync(
                    Cml.Wrap<int, int>(ch, v => throw new InvalidOperationException($"mapper got {v}")));
            }
            catch (InvalidOperationException e)
            {
                message = e.Message;
                caught.Set();
            }

            return default;
        });

        AwaitPark(() => ch.RawPendingReceiveCount, "the wrapped receive to park");

        var sent = new ManualResetEventSlim(false);
        Cml.Sync(new ChannelSendEvent<int>(ch, 7), _ => sent.Set());

        Await(sent, "the sender to complete");
        Await(caught, "the receiver to raise the wrap's exception");
        AssertEqual("mapper got 7", message, "the receiver raised something else");
    }

    private static void GuardIsDeferred()
    {
        int generated = 0;
        var guard = Cml.Guard(() => { generated++; return Cml.Always(1); });

        AssertEqual(0, generated, "guard ran before sync");

        var done = new ManualResetEventSlim(false);
        Cml.Sync(guard, _ => done.Set());

        Await(done, "the guarded event");
        AssertEqual(1, generated, "guard generator ran the wrong number of times");
    }
}
