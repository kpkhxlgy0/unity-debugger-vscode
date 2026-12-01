using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Mono.Debugger.Soft;
using Mono.Debugging.Backend;
using Mono.Debugging.Client;
using UnityDebugger.Adapter.Backend;
using Xunit;
using DebugStackFrame = Mono.Debugging.Client.StackFrame;

namespace UnityDebugger.Adapter.Tests.Backend
{
    public sealed class InspectionTimeoutSafetyTests
    {
        [Fact]
        public void Default_timeout_budgets_keep_mcp_headroom_and_share_one_deadline()
        {
            var threads = InspectionTimeoutBudget.CreateForThreads();
            Assert.Equal(6000, threads.OperationTimeoutMilliseconds);
            Assert.Equal(0, threads.RemainingCancelGraceMilliseconds);
            Assert.Equal(7000, threads.TotalDeadlineMilliseconds);
            Assert.True(threads.TotalDeadlineMilliseconds < 10000);

            var inspection = InspectionTimeoutBudget.CreateForInspection(0);
            Assert.Equal(10000, inspection.OperationTimeoutMilliseconds);
            Assert.Equal(0, inspection.RemainingCancelGraceMilliseconds);
            Assert.Equal(11000, inspection.TotalDeadlineMilliseconds);
            Assert.True(inspection.TotalDeadlineMilliseconds < 15000);

            var evaluation = InspectionTimeoutBudget.CreateForEvaluation(0);
            Assert.Equal(10000, evaluation.OperationTimeoutMilliseconds);
            Assert.InRange(
                evaluation.RemainingCancelGraceMilliseconds,
                1,
                1500);
            Assert.Equal(12500, evaluation.TotalDeadlineMilliseconds);
            Assert.True(evaluation.TotalDeadlineMilliseconds < 15000);

            var custom = InspectionTimeoutBudget.CreateForEvaluation(2500);
            Assert.Equal(2500, custom.OperationTimeoutMilliseconds);
            Assert.Equal(5000, custom.TotalDeadlineMilliseconds);

            var small = InspectionTimeoutBudget.CreateForEvaluation(400);
            var nested = small.GetNestedOperationTimeoutMilliseconds(2000);
            Assert.InRange(nested, 0, 400);
        }

        [Theory]
        [InlineData("threads")]
        [InlineData("stepInTargets")]
        [InlineData("gotoTargets")]
        public async Task Bounded_inspection_timeout_faults_and_isolates_session(
            string operation)
        {
            using (var facade = new SoftDebuggerSessionFacade())
            using (var workerStarted = new ManualResetEventSlim(false))
            using (var releaseWorker = new ManualResetEventSlim(false))
            using (var workerExited = new ManualResetEventSlim(false))
            {
                var forceDisconnectCalls = 0;
                var disposeCalls = 0;
                var budget = InspectionTimeoutBudget.CreateForInspection(
                    timeoutMilliseconds: 50,
                    forceDisconnectTimeoutMilliseconds: 200,
                    faultedCleanupTimeoutMilliseconds: 100);

                try
                {
                    var exception = await Task.Run(() =>
                        Assert.Throws<BackendFaultedException>(() =>
                            facade.RunBoundedInspectionCore(
                                operation,
                                budget,
                                CancellationToken.None,
                                () =>
                                {
                                    workerStarted.Set();
                                    releaseWorker.Wait();
                                    workerExited.Set();
                                    return 42;
                                },
                                forceDisconnectOverride: _ =>
                                {
                                    Interlocked.Increment(
                                        ref forceDisconnectCalls);
                                    return ForceDisconnectOutcome.Succeeded;
                                },
                                disposeOverride: _ =>
                                    Interlocked.Increment(ref disposeCalls))));

                    Assert.Equal(operation, exception.Operation);
                    Assert.Equal(
                        ForceDisconnectOutcome.Succeeded,
                        exception.DisconnectOutcome);
                    Assert.True(exception.TriggeredIsolation);
                    Assert.True(facade.IsFaulted);
                    Assert.Equal(1, forceDisconnectCalls);
                    Assert.Equal(1, disposeCalls);
                }
                finally
                {
                    releaseWorker.Set();
                    if (workerStarted.IsSet)
                    {
                        await WaitSignalAsync(
                            workerExited,
                            TimeSpan.FromSeconds(5));
                    }
                }
            }
        }

        [Fact]
        public async Task Stack_trace_prelookup_timeout_faults_and_prevents_late_frame_pollution()
        {
            using (var facade = new SoftDebuggerSessionFacade())
            using (var workerStarted = new ManualResetEventSlim(false))
            using (var releaseWorker = new ManualResetEventSlim(false))
            using (var workerExited = new ManualResetEventSlim(false))
            {
                var store = GetObjectValueStore(facade);
                var frame = CreateFrame("Fixture.SlowLookup", "Fixture.cs", 12);
                var forceDisconnectCalls = 0;

                try
                {
                    var exception = await Task.Run(() =>
                        Assert.Throws<BackendFaultedException>(() =>
                            facade.GetStackTraceCore(
                                threadId: 7,
                                startFrame: 0,
                                levels: 10,
                                timeoutMilliseconds: 50,
                                cancellationToken: CancellationToken.None,
                                canInspect: () => true,
                                resolveThread: () =>
                                {
                                    workerStarted.Set();
                                    releaseWorker.Wait();
                                    workerExited.Set();
                                    return new object();
                                },
                                walkBacktrace: _ =>
                                    new Backtrace(new StaticBacktrace(new[]
                                    {
                                        frame,
                                    })),
                                forceDisconnectOverride: _ =>
                                {
                                    Interlocked.Increment(
                                        ref forceDisconnectCalls);
                                    return ForceDisconnectOutcome.Succeeded;
                                },
                                disposeOverride: _ => { })));

                    Assert.Equal("stackTrace", exception.Operation);
                    Assert.True(exception.TriggeredIsolation);
                    Assert.True(facade.IsFaulted);
                    Assert.Equal(1, forceDisconnectCalls);
                }
                finally
                {
                    releaseWorker.Set();
                    if (workerStarted.IsSet)
                    {
                        await WaitSignalAsync(
                            workerExited,
                            TimeSpan.FromSeconds(5));
                    }
                }

                Assert.Throws<InvalidOperationException>(() =>
                    store.GetFrame(1));
            }
        }

        [Fact]
        public async Task Evaluation_timeout_recovers_cleanly_when_all_four_conditions_pass()
        {
            using (var facade = new SoftDebuggerSessionFacade())
            using (var workerStarted = new ManualResetEventSlim(false))
            using (var releaseWorker = new ManualResetEventSlim(false))
            {
                var cancelCalls = 0;
                var forceDisconnectCalls = 0;
                var commitCalls = 0;
                var budget = InspectionTimeoutBudget.CreateForEvaluation(
                    timeoutMilliseconds: 50,
                    cancelGraceMilliseconds: 500,
                    forceDisconnectTimeoutMilliseconds: 200,
                    faultedCleanupTimeoutMilliseconds: 100);

                var exception = await Task.Run(() =>
                    Assert.Throws<OperationCanceledException>(() =>
                        facade.RunBoundedEvaluationCore<int, int>(
                            "evaluate",
                            budget,
                            CancellationToken.None,
                            (_, _) =>
                            {
                                workerStarted.Set();
                                releaseWorker.Wait();
                                throw new OperationCanceledException(
                                    "Evaluation cancelled.");
                            },
                            value =>
                            {
                                commitCalls++;
                                return value;
                            },
                            cancelEvaluations: () =>
                            {
                                Interlocked.Increment(ref cancelCalls);
                                releaseWorker.Set();
                            },
                            hasRemainingEvaluations: () => false,
                            forceDisconnectOverride: _ =>
                            {
                                Interlocked.Increment(ref forceDisconnectCalls);
                                return ForceDisconnectOutcome.Succeeded;
                            },
                            disposeOverride: _ => { })));

                Assert.NotNull(exception);
                Assert.True(workerStarted.IsSet);
                Assert.Equal(1, cancelCalls);
                Assert.Equal(0, forceDisconnectCalls);
                Assert.Equal(0, commitCalls);
                Assert.False(facade.IsFaulted);
            }
        }

        [Fact]
        public async Task Evaluation_timeout_faults_when_original_worker_does_not_exit()
        {
            using (var facade = new SoftDebuggerSessionFacade())
            using (var workerStarted = new ManualResetEventSlim(false))
            using (var releaseWorker = new ManualResetEventSlim(false))
            using (var workerExited = new ManualResetEventSlim(false))
            {
                var cancelCalls = 0;
                var forceDisconnectCalls = 0;
                var budget = InspectionTimeoutBudget.CreateForEvaluation(
                    timeoutMilliseconds: 40,
                    cancelGraceMilliseconds: 80,
                    forceDisconnectTimeoutMilliseconds: 200,
                    faultedCleanupTimeoutMilliseconds: 100);

                try
                {
                    var exception = await Task.Run(() =>
                        Assert.Throws<BackendFaultedException>(() =>
                            facade.RunBoundedEvaluationCore<int, int>(
                                "variables",
                                budget,
                                CancellationToken.None,
                                (_, _) =>
                                {
                                    workerStarted.Set();
                                    releaseWorker.Wait();
                                    workerExited.Set();
                                    return 1;
                                },
                                value => value,
                                cancelEvaluations: () =>
                                    Interlocked.Increment(ref cancelCalls),
                                hasRemainingEvaluations: () => false,
                                forceDisconnectOverride: _ =>
                                {
                                    Interlocked.Increment(
                                        ref forceDisconnectCalls);
                                    return ForceDisconnectOutcome.Succeeded;
                                },
                                disposeOverride: _ => { })));

                    Assert.Equal("variables", exception.Operation);
                    Assert.True(exception.TriggeredIsolation);
                    Assert.Equal(1, cancelCalls);
                    Assert.Equal(1, forceDisconnectCalls);
                    Assert.True(facade.IsFaulted);
                }
                finally
                {
                    releaseWorker.Set();
                    if (workerStarted.IsSet)
                    {
                        await WaitSignalAsync(
                            workerExited,
                            TimeSpan.FromSeconds(5));
                    }
                }
            }
        }

        [Fact]
        public async Task Evaluation_timeout_faults_when_cancel_action_fails_or_blocks()
        {
            using (var facade = new SoftDebuggerSessionFacade())
            using (var cancelStarted = new ManualResetEventSlim(false))
            using (var releaseCancel = new ManualResetEventSlim(false))
            using (var cancelExited = new ManualResetEventSlim(false))
            {
                var forceDisconnectCalls = 0;
                var budget = InspectionTimeoutBudget.CreateForEvaluation(
                    timeoutMilliseconds: 40,
                    cancelGraceMilliseconds: 60,
                    forceDisconnectTimeoutMilliseconds: 200,
                    faultedCleanupTimeoutMilliseconds: 100);

                try
                {
                    var exception = await Task.Run(() =>
                        Assert.Throws<BackendFaultedException>(() =>
                            facade.RunBoundedEvaluationCore<int, int>(
                                "scopes",
                                budget,
                                CancellationToken.None,
                                (_, token) =>
                                {
                                    token.WaitHandle.WaitOne();
                                    throw new OperationCanceledException();
                                },
                                value => value,
                                cancelEvaluations: () =>
                                {
                                    cancelStarted.Set();
                                    releaseCancel.Wait();
                                    cancelExited.Set();
                                },
                                hasRemainingEvaluations: () => false,
                                forceDisconnectOverride: _ =>
                                {
                                    Interlocked.Increment(
                                        ref forceDisconnectCalls);
                                    return ForceDisconnectOutcome.Succeeded;
                                },
                                disposeOverride: _ => { })));

                    Assert.Equal("scopes", exception.Operation);
                    Assert.True(exception.TriggeredIsolation);
                    Assert.Equal(1, forceDisconnectCalls);
                    Assert.True(facade.IsFaulted);
                }
                finally
                {
                    releaseCancel.Set();
                    if (cancelStarted.IsSet)
                    {
                        await WaitSignalAsync(
                            cancelExited,
                            TimeSpan.FromSeconds(5));
                    }
                }
            }
        }

        [Fact]
        public async Task Evaluation_timeout_faults_when_remaining_async_evaluations_exist()
        {
            using (var facade = new SoftDebuggerSessionFacade())
            {
                var forceDisconnectCalls = 0;
                var budget = InspectionTimeoutBudget.CreateForEvaluation(
                    timeoutMilliseconds: 40,
                    cancelGraceMilliseconds: 200,
                    forceDisconnectTimeoutMilliseconds: 200,
                    faultedCleanupTimeoutMilliseconds: 100);

                var exception = await Task.Run(() =>
                    Assert.Throws<BackendFaultedException>(() =>
                        facade.RunBoundedEvaluationCore<int, int>(
                            "setVariable",
                            budget,
                            CancellationToken.None,
                            (_, token) =>
                            {
                                token.WaitHandle.WaitOne();
                                throw new OperationCanceledException();
                            },
                            value => value,
                            cancelEvaluations: () => { },
                            hasRemainingEvaluations: () => true,
                            forceDisconnectOverride: _ =>
                            {
                                Interlocked.Increment(ref forceDisconnectCalls);
                                return ForceDisconnectOutcome.Succeeded;
                            },
                            disposeOverride: _ => { })));

                Assert.Equal("setVariable", exception.Operation);
                Assert.True(exception.TriggeredIsolation);
                Assert.Equal(1, forceDisconnectCalls);
                Assert.True(facade.IsFaulted);
            }
        }

        [Fact]
        public async Task Unity_invoke_abort_blocking_is_bounded_and_escalates_to_faulted()
        {
            using (var facade = new SoftDebuggerSessionFacade())
            using (var invokeWaitHandle = new ManualResetEvent(false))
            using (var abortStarted = new ManualResetEventSlim(false))
            using (var releaseAbort = new ManualResetEventSlim(false))
            using (var abortExited = new ManualResetEventSlim(false))
            {
                var forceDisconnectCalls = 0;
                var budget = InspectionTimeoutBudget.CreateForEvaluation(
                    timeoutMilliseconds: 50,
                    cancelGraceMilliseconds: 80,
                    forceDisconnectTimeoutMilliseconds: 200,
                    faultedCleanupTimeoutMilliseconds: 100);
                var asyncResult = new FakeInvokeAsyncResult(
                    invokeWaitHandle,
                    onAbort: () =>
                    {
                        abortStarted.Set();
                        releaseAbort.Wait();
                        abortExited.Set();
                    });

                try
                {
                    var exception = await Task.Run(() =>
                        Assert.Throws<BackendFaultedException>(() =>
                            facade.RunBoundedEvaluationCore<Value?, Value?>(
                                "evaluate",
                                budget,
                                CancellationToken.None,
                                (innerBudget, token) =>
                                    facade.InvokeUnityMethodCore(
                                        innerBudget,
                                        token,
                                        _ => asyncResult,
                                        _ => null),
                                value => value,
                                cancelEvaluations: () => { },
                                hasRemainingEvaluations: () => false,
                                forceDisconnectOverride: _ =>
                                {
                                    Interlocked.Increment(
                                        ref forceDisconnectCalls);
                                    return ForceDisconnectOutcome.Succeeded;
                                },
                                disposeOverride: _ => { })));

                    Assert.Equal("evaluate", exception.Operation);
                    Assert.True(exception.TriggeredIsolation);
                    Assert.True(abortStarted.IsSet);
                    Assert.Equal(1, forceDisconnectCalls);
                    Assert.True(facade.IsFaulted);
                }
                finally
                {
                    releaseAbort.Set();
                    if (abortStarted.IsSet)
                    {
                        await WaitSignalAsync(
                            abortExited,
                            TimeSpan.FromSeconds(5));
                    }
                }
            }
        }

        [Fact]
        public async Task Unity_invoke_abort_completing_within_grace_recovers_without_faulting()
        {
            using (var facade = new SoftDebuggerSessionFacade())
            using (var invokeWaitHandle = new ManualResetEvent(false))
            {
                var abortCalls = 0;
                var budget = InspectionTimeoutBudget.CreateForEvaluation(
                    timeoutMilliseconds: 40,
                    cancelGraceMilliseconds: 400,
                    forceDisconnectTimeoutMilliseconds: 200,
                    faultedCleanupTimeoutMilliseconds: 100);
                var asyncResult = new FakeInvokeAsyncResult(
                    invokeWaitHandle,
                    onAbort: () =>
                    {
                        Interlocked.Increment(ref abortCalls);
                        invokeWaitHandle.Set();
                    });

                var result = await Task.Run(() =>
                    facade.InvokeUnityMethodCore(
                        budget,
                        CancellationToken.None,
                        _ => asyncResult,
                        _ => null));

                Assert.Null(result);
                Assert.Equal(1, abortCalls);
                Assert.False(facade.IsFaulted);
            }
        }

        [Fact]
        public async Task Force_disconnect_distinguishes_all_outcomes_and_skips_dispose_on_timeout()
        {
            Assert.Equal(
                ForceDisconnectOutcome.Succeeded,
                UnitySoftDebuggerSession.ExecuteForceDisconnectWithTimeout(
                    () => true,
                    200));

            Assert.Equal(
                ForceDisconnectOutcome.AlreadyDisconnected,
                UnitySoftDebuggerSession.ExecuteForceDisconnectWithTimeout(
                    () => false,
                    200));

            Assert.Equal(
                ForceDisconnectOutcome.AlreadyDisconnected,
                UnitySoftDebuggerSession.ExecuteForceDisconnectWithTimeout(
                    () => throw new VMDisconnectedException(),
                    200));

            Assert.Equal(
                ForceDisconnectOutcome.Failed,
                UnitySoftDebuggerSession.ExecuteForceDisconnectWithTimeout(
                    () => throw new IOException("socket error"),
                    200));

            using (var disconnectStarted = new ManualResetEventSlim(false))
            using (var blockDisconnect = new ManualResetEventSlim(false))
            using (var disconnectExited = new ManualResetEventSlim(false))
            using (var facade = new SoftDebuggerSessionFacade())
            {
                var disposeCalls = 0;
                try
                {
                    var outcome = await Task.Run(() =>
                        UnitySoftDebuggerSession
                            .ExecuteForceDisconnectWithTimeout(
                                () =>
                                {
                                    disconnectStarted.Set();
                                    blockDisconnect.Wait();
                                    disconnectExited.Set();
                                    return true;
                                },
                                40));
                    Assert.Equal(ForceDisconnectOutcome.TimedOut, outcome);

                    var budget = InspectionTimeoutBudget.CreateForInspection(
                        timeoutMilliseconds: 20,
                        forceDisconnectTimeoutMilliseconds: 40,
                        faultedCleanupTimeoutMilliseconds: 100);
                    var exception = await Task.Run(() =>
                        Assert.Throws<BackendFaultedException>(() =>
                            facade.RunBoundedInspectionCore(
                                "threads",
                                budget,
                                CancellationToken.None,
                                () =>
                                {
                                    blockDisconnect.Wait();
                                    return 0;
                                },
                                forceDisconnectOverride: _ =>
                                    ForceDisconnectOutcome.TimedOut,
                                disposeOverride: _ =>
                                    Interlocked.Increment(ref disposeCalls))));

                    Assert.Equal(
                        ForceDisconnectOutcome.TimedOut,
                        exception.DisconnectOutcome);
                    Assert.Equal(0, disposeCalls);
                }
                finally
                {
                    blockDisconnect.Set();
                    if (disconnectStarted.IsSet)
                    {
                        await WaitSignalAsync(
                            disconnectExited,
                            TimeSpan.FromSeconds(5));
                    }
                }
            }
        }

        [Fact]
        public void Faulted_session_sets_has_exited_and_makes_disconnect_and_dispose_idempotent()
        {
            var session = new UnitySoftDebuggerSession();
            var forceDisconnectCalls = 0;
            var disposeCalls = 0;

            var firstOutcome = session.MarkFaultedAndForceDisconnect(
                200,
                () =>
                {
                    Interlocked.Increment(ref forceDisconnectCalls);
                    return true;
                });
            var secondOutcome = session.MarkFaultedAndForceDisconnect(
                200,
                () =>
                {
                    Interlocked.Increment(ref forceDisconnectCalls);
                    return true;
                });

            Assert.True(session.IsFaulted);
            Assert.True(session.HasExited);
            Assert.Equal(ForceDisconnectOutcome.Succeeded, firstOutcome);
            Assert.Equal(
                ForceDisconnectOutcome.AlreadyDisconnected,
                secondOutcome);
            Assert.Equal(1, forceDisconnectCalls);

            Assert.True(session.TryDisposeBounded(
                200,
                () => Interlocked.Increment(ref disposeCalls)));
            Assert.True(session.TryDisposeBounded(
                200,
                () => Interlocked.Increment(ref disposeCalls)));
            Assert.Equal(1, disposeCalls);

            // Base Dispose must remain a safe no-op after faulted cleanup
            // and never schedule vm.Exit(0) because HasExited is true.
            session.Dispose();
            Assert.True(session.HasExited);
        }

        [Fact]
        public async Task Faulted_facade_blocks_all_operations_without_entering_session_lock()
        {
            using (var facade = new SoftDebuggerSessionFacade())
            using (var lockAcquired = new ManualResetEventSlim(false))
            using (var releaseLock = new ManualResetEventSlim(false))
            using (var lockHolderExited = new ManualResetEventSlim(false))
            {
                var session = GetSession(facade);
                var slock = typeof(DebuggerSession)
                    .GetField(
                        "slock",
                        BindingFlags.Instance | BindingFlags.NonPublic)!
                    .GetValue(session)!;

                using (var initialStarted = new ManualResetEventSlim(false))
                using (var blockInitial = new ManualResetEventSlim(false))
                using (var initialExited = new ManualResetEventSlim(false))
                {
                    var budget = InspectionTimeoutBudget.CreateForInspection(
                        timeoutMilliseconds: 20,
                        forceDisconnectTimeoutMilliseconds: 100,
                        faultedCleanupTimeoutMilliseconds: 100);
                    try
                    {
                        await Task.Run(() =>
                            Assert.Throws<BackendFaultedException>(() =>
                                facade.RunBoundedInspectionCore(
                                    "threads",
                                    budget,
                                    CancellationToken.None,
                                    () =>
                                    {
                                        initialStarted.Set();
                                        blockInitial.Wait();
                                        initialExited.Set();
                                        return 0;
                                    },
                                    forceDisconnectOverride: _ =>
                                        ForceDisconnectOutcome.Succeeded,
                                    disposeOverride: _ => { })));
                    }
                    finally
                    {
                        blockInitial.Set();
                        if (initialStarted.IsSet)
                        {
                            await WaitSignalAsync(
                                initialExited,
                                TimeSpan.FromSeconds(5));
                        }
                    }
                }
                Assert.True(facade.IsFaulted);

                // Permanently hold Mono DebuggerSession.slock on another thread
                // to prove no faulted facade call re-enters slock or SDB.
                var holderTask = Task.Run(() =>
                {
                    Monitor.Enter(slock);
                    try
                    {
                        lockAcquired.Set();
                        releaseLock.Wait();
                    }
                    finally
                    {
                        Monitor.Exit(slock);
                        lockHolderExited.Set();
                    }
                });

                try
                {
                    await WaitSignalAsync(
                        lockAcquired,
                        TimeSpan.FromSeconds(5));

                    await Assert.ThrowsAsync<InvalidOperationException>(() =>
                        facade.ConnectAsync(
                            IPAddress.Loopback,
                            56000,
                            1,
                            50,
                            CancellationToken.None));

                    AssertFaultedNoIsolation(() => facade.GetThreads());
                    AssertFaultedNoIsolation(() => facade.GetStackTrace(
                        1,
                        0,
                        10,
                        100,
                        CancellationToken.None));
                    AssertFaultedNoIsolation(() => facade.GetScopes(
                        1,
                        100,
                        CancellationToken.None));
                    AssertFaultedNoIsolation(() => facade.GetVariables(
                        1,
                        100,
                        CancellationToken.None));
                    AssertFaultedNoIsolation(() => facade.Evaluate(
                        1,
                        "1 + 1",
                        100,
                        CancellationToken.None));
                    AssertFaultedNoIsolation(() => facade.SetVariable(
                        1,
                        "x",
                        "2",
                        100,
                        CancellationToken.None));
                    AssertFaultedNoIsolation(() => facade.GetStepInTargets(1));
                    AssertFaultedNoIsolation(() => facade.GetGotoTargets(
                        "Fixture.cs",
                        10,
                        1));
                    AssertFaultedNoIsolation(() => facade.Continue());
                    AssertFaultedNoIsolation(() => facade.Pause());
                    AssertFaultedNoIsolation(() => facade.StepIn(1, null));
                    AssertFaultedNoIsolation(() => facade.StepOver());
                    AssertFaultedNoIsolation(() => facade.StepOut());
                    AssertFaultedNoIsolation(() => facade.Goto(1, 1));
                    AssertFaultedNoIsolation(() => facade.ConfigureExceptions(
                        ExceptionBreakMode.None));
                    AssertFaultedNoIsolation(() => facade.BindBreakpoint(
                        new LogicalBreakpoint(
                            1,
                            "Fixture.cs",
                            10,
                            1,
                            null,
                            null,
                            null)));
                    AssertFaultedNoIsolation(() =>
                        facade.BindFunctionBreakpoint(
                            new LogicalFunctionBreakpoint(
                                2,
                                "Fixture.Run",
                                null,
                                null)));

                    // Cleanup operations must also complete without acquiring slock.
                    facade.RemoveBreakpoint(1);
                    facade.Detach();
                    facade.Dispose();
                }
                finally
                {
                    releaseLock.Set();
                    await WaitSignalAsync(
                        lockHolderExited,
                        TimeSpan.FromSeconds(5));
                    await holderTask;
                }
            }
        }

        [Fact]
        public void Late_evaluation_result_cannot_pollute_object_value_store_after_stop_or_fault()
        {
            using (var facade = new SoftDebuggerSessionFacade())
            {
                var commitCalls = 0;
                var budget = InspectionTimeoutBudget.CreateForEvaluation(2000);

                // Case 1: Stop epoch advances before commit -> stale result rejected.
                Assert.Throws<OperationCanceledException>(() =>
                    facade.RunBoundedEvaluationCore<int, int>(
                        "variables",
                        budget,
                        CancellationToken.None,
                        (_, _) => 123,
                        value =>
                        {
                            commitCalls++;
                            return value;
                        },
                        beforeCommit: () => IncrementStopEpoch(facade)));

                Assert.Equal(0, commitCalls);
                Assert.False(facade.IsFaulted);

                // Case 2: Facade becomes faulted before commit -> store untouched.
                var faulted = Assert.Throws<BackendFaultedException>(() =>
                    facade.RunBoundedEvaluationCore<int, int>(
                        "evaluate",
                        budget,
                        CancellationToken.None,
                        (_, _) => 456,
                        value =>
                        {
                            commitCalls++;
                            return value;
                        },
                        beforeCommit: () => ForceMarkFacadeFaulted(facade)));

                Assert.Equal(0, commitCalls);
                Assert.False(faulted.TriggeredIsolation);
                Assert.True(facade.IsFaulted);
            }
        }

        [Fact]
        public void Faulted_mono_backend_forbids_reuse_and_suppresses_late_target_exited()
        {
            var fakeFacade = new FakeSoftDebuggerSessionFacade
            {
                OnGetThreads = () => throw new BackendFaultedException(
                    "threads",
                    ForceDisconnectOutcome.Succeeded,
                    triggeredIsolation: true,
                    "Threads timed out."),
            };
            using (var backend = new MonoDebuggingBackend(() => fakeFacade))
            {
                var terminatedCount = 0;
                backend.Terminated += (_, _) =>
                    Interlocked.Increment(ref terminatedCount);

                var target = new AttachTarget(
                    4242,
                    IPAddress.Loopback,
                    56000,
                    "workspace",
                    "2022.3");
                backend.Attach(target);

                var exception = Assert.Throws<BackendFaultedException>(() =>
                    backend.GetThreads());
                Assert.True(exception.TriggeredIsolation);
                Assert.True(backend.IsFaulted);

                // Late async TargetExited after faulted isolation must not
                // overtake the DAP error/output/terminated flow.
                fakeFacade.RaiseTargetExited();
                Assert.Equal(0, terminatedCount);

                // Reuse of a faulted backend instance is forbidden.
                Assert.Throws<InvalidOperationException>(() =>
                    backend.Attach(target));

                // Subsequent requests fail immediately without triggering
                // duplicate isolation notices.
                var second = Assert.Throws<BackendFaultedException>(() =>
                    backend.Continue(1));
                Assert.False(second.TriggeredIsolation);
            }
        }

        [Fact]
        public void Faulted_or_detached_facade_suppresses_late_breakpoint_status_events()
        {
            var onStatusChanged = typeof(SoftDebuggerSessionFacade).GetMethod(
                "OnBreakEventStatusChanged",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            var breakpointsField = typeof(SoftDebuggerSessionFacade).GetField(
                "breakpoints",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            var breakpointIdsField = typeof(SoftDebuggerSessionFacade).GetField(
                "breakpointIds",
                BindingFlags.Instance | BindingFlags.NonPublic)!;

            // Case 1: Faulted facade must suppress status events.
            using (var faultedFacade = new SoftDebuggerSessionFacade())
            {
                var emitted = 0;
                faultedFacade.BreakpointChanged += (_, __) =>
                    Interlocked.Increment(ref emitted);
                var bp = new Breakpoint("Fixture.cs", 12, 1);
                ((Dictionary<long, BreakEvent>)breakpointsField.GetValue(faultedFacade)!).Add(1, bp);
                ((Dictionary<BreakEvent, long>)breakpointIdsField.GetValue(faultedFacade)!).Add(bp, 1);

                ForceMarkFacadeFaulted(faultedFacade);
                onStatusChanged.Invoke(
                    faultedFacade,
                    new object?[] { null, new BreakEventArgs(bp) });
                Assert.Equal(0, emitted);
            }

            // Case 2: Detached/disposed facade must suppress status events.
            using (var detachedFacade = new SoftDebuggerSessionFacade())
            {
                var emitted = 0;
                detachedFacade.BreakpointChanged += (_, __) =>
                    Interlocked.Increment(ref emitted);
                var bp = new Breakpoint("Fixture.cs", 20, 1);
                ((Dictionary<long, BreakEvent>)breakpointsField.GetValue(detachedFacade)!).Add(1, bp);
                ((Dictionary<BreakEvent, long>)breakpointIdsField.GetValue(detachedFacade)!).Add(bp, 1);

                detachedFacade.Detach();
                onStatusChanged.Invoke(
                    detachedFacade,
                    new object?[] { null, new BreakEventArgs(bp) });
                Assert.Equal(0, emitted);
            }
        }

        private static void AssertFaultedNoIsolation(Action action)
        {
            var exception = Assert.Throws<BackendFaultedException>(action);
            Assert.False(exception.TriggeredIsolation);
        }

        private static UnitySoftDebuggerSession GetSession(
            SoftDebuggerSessionFacade facade) =>
            (UnitySoftDebuggerSession)typeof(SoftDebuggerSessionFacade)
                .GetField(
                    "session",
                    BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(facade)!;

        private static MonoObjectValueStore GetObjectValueStore(
            SoftDebuggerSessionFacade facade) =>
            (MonoObjectValueStore)typeof(SoftDebuggerSessionFacade)
                .GetField(
                    "objectValues",
                    BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(facade)!;

        private static void IncrementStopEpoch(SoftDebuggerSessionFacade facade)
        {
            var field = typeof(SoftDebuggerSessionFacade).GetField(
                "stopEpoch",
                BindingFlags.Instance | BindingFlags.NonPublic)!;
            var current = (long)field.GetValue(facade)!;
            field.SetValue(facade, current + 1);
        }

        private static void ForceMarkFacadeFaulted(
            SoftDebuggerSessionFacade facade)
        {
            typeof(SoftDebuggerSessionFacade)
                .GetField(
                    "faulted",
                    BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(facade, 1);
        }

        private static DebugStackFrame CreateFrame(
            string methodName,
            string fileName,
            int line) =>
            new DebugStackFrame(
                1,
                string.Empty,
                new SourceLocation(methodName, fileName, line, 1, line, 1),
                "C#",
                false,
                true,
                string.Empty,
                "Fixture");

        private static async Task WaitSignalAsync(
            ManualResetEventSlim signal,
            TimeSpan timeout)
        {
            var waited = await Task.Run(() => signal.Wait(timeout));
            Assert.True(waited, "Timed out waiting for deterministic signal.");
        }

        private sealed class FakeInvokeAsyncResult : IInvokeAsyncResult
        {
            private readonly ManualResetEvent waitHandle;
            private readonly Action onAbort;

            public FakeInvokeAsyncResult(
                ManualResetEvent waitHandle,
                Action onAbort)
            {
                this.waitHandle = waitHandle;
                this.onAbort = onAbort;
            }

            public bool IsCompleted => waitHandle.WaitOne(0);
            public WaitHandle AsyncWaitHandle => waitHandle;
            public object? AsyncState => null;
            public bool CompletedSynchronously => false;

            public void Abort()
            {
                onAbort();
            }
        }

        private sealed class StaticBacktrace : IBacktrace
        {
            private readonly DebugStackFrame[] frames;

            public StaticBacktrace(DebugStackFrame[] frames)
            {
                this.frames = frames;
            }

            public int FrameCount => frames.Length;

            public DebugStackFrame[] GetStackFrames(
                int firstIndex,
                int lastIndex) => frames;

            public ObjectValue[] GetLocalVariables(
                int frameIndex,
                EvaluationOptions options) => Array.Empty<ObjectValue>();

            public ObjectValue[] GetParameters(
                int frameIndex,
                EvaluationOptions options) => Array.Empty<ObjectValue>();

            public ObjectValue GetThisReference(
                int frameIndex,
                EvaluationOptions options) => null!;

            public ExceptionInfo GetException(
                int frameIndex,
                EvaluationOptions options) => null!;

            public ObjectValue[] GetAllLocals(
                int frameIndex,
                EvaluationOptions options) => Array.Empty<ObjectValue>();

            public ObjectValue[] GetExpressionValues(
                int frameIndex,
                string[] expressions,
                EvaluationOptions options) => Array.Empty<ObjectValue>();

            public CompletionData GetExpressionCompletionData(
                int frameIndex,
                string expression) => null!;

            public AssemblyLine[] Disassemble(
                int frameIndex,
                int firstLine,
                int count) => Array.Empty<AssemblyLine>();

            public ValidationResult ValidateExpression(
                int frameIndex,
                string expression,
                EvaluationOptions options) => default;
        }
    }
}
