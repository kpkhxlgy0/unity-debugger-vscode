using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using UnityDebugger.Adapter.Backend;
using UnityDebugger.Adapter.Dap;
using UnityDebugger.Adapter.Diagnostics;
using UnityDebugger.Adapter.Tests.Backend;
using UnityDebugger.Adapter.Tests.Fakes;
using Xunit;

namespace UnityDebugger.Adapter.Tests.Dap
{
    public sealed class ContinuedEventTests
    {
        [Fact]
        public async Task Async_continue_execution_context_correlates_late_resume_a_without_consuming_resume_b()
        {
            using (var facade = new SoftDebuggerSessionFacade())
            using (var workerAStarted = new ManualResetEventSlim(false))
            using (var releaseWorkerA = new ManualResetEventSlim(false))
            using (var workerAFinished = new ManualResetEventSlim(false))
            using (var workerBFinished = new ManualResetEventSlim(false))
            {
                var session = GetSession(facade);
                var emitted = new List<BackendContinuedEventArgs>();
                facade.TargetContinued += (_, args) =>
                {
                    lock (emitted)
                    {
                        emitted.Add(args);
                    }
                };

                try
                {
                    // Resume A: enqueues context A, binds epoch 1, and spawns a
                    // real ThreadPool work item that captures AsyncLocal context A.
                    var ctxA = new ResumeContext(
                        ResumeOrigin.UserControl,
                        threadId: 101,
                        epoch: 0);
                    session.EnqueueContinueForTest(
                        ctxA,
                        () =>
                        {
                            SetStopEpoch(facade, 1);
                            session.BindActiveEnqueueEpoch(1);
                        });
                    session.DispatchContinueCallbackForTest(() =>
                    {
                        ThreadPool.QueueUserWorkItem(_ =>
                        {
                            workerAStarted.Set();
                            releaseWorkerA.Wait();
                            session.InvokeOnResumedForTest();
                            workerAFinished.Set();
                        });
                    });

                    await WaitSignalAsync(
                        workerAStarted,
                        TimeSpan.FromSeconds(5));

                    // Resume B arrives while Resume A's ThreadPool callback is
                    // still delayed; stopEpoch advances to 2.
                    var ctxB = new ResumeContext(
                        ResumeOrigin.UserControl,
                        threadId: 202,
                        epoch: 0);
                    session.EnqueueContinueForTest(
                        ctxB,
                        () =>
                        {
                            SetStopEpoch(facade, 2);
                            session.BindActiveEnqueueEpoch(2);
                        });
                    session.DispatchContinueCallbackForTest(() =>
                    {
                        ThreadPool.QueueUserWorkItem(_ =>
                        {
                            session.InvokeOnResumedForTest();
                            workerBFinished.Set();
                        });
                    });

                    await WaitSignalAsync(
                        workerBFinished,
                        TimeSpan.FromSeconds(5));

                    // Release delayed Resume A callback after Resume B completed.
                    releaseWorkerA.Set();
                    await WaitSignalAsync(
                        workerAFinished,
                        TimeSpan.FromSeconds(5));

                    // Also test the reverse: Resume A fires BEFORE Resume B
                    // fires, while stopEpoch is already 2 -> A must not consume
                    // B's context.
                    Assert.Equal(1, ctxA.Epoch);
                    Assert.Equal(2, ctxB.Epoch);
                    lock (emitted)
                    {
                        var single = Assert.Single(emitted);
                        Assert.Equal(202, single.ThreadId);
                        Assert.True(single.AllThreadsContinued);
                        Assert.Equal(2, single.Epoch);
                    }
                }
                finally
                {
                    releaseWorkerA.Set();
                    if (workerAStarted.IsSet)
                    {
                        await WaitSignalAsync(
                            workerAFinished,
                            TimeSpan.FromSeconds(5));
                    }
                }
            }
        }

        [Fact]
        public async Task Late_resume_a_firing_before_resume_b_never_consumes_resume_b_context()
        {
            using (var facade = new SoftDebuggerSessionFacade())
            using (var workerAStarted = new ManualResetEventSlim(false))
            using (var releaseWorkerA = new ManualResetEventSlim(false))
            using (var workerAFinished = new ManualResetEventSlim(false))
            using (var workerBStarted = new ManualResetEventSlim(false))
            using (var releaseWorkerB = new ManualResetEventSlim(false))
            using (var workerBFinished = new ManualResetEventSlim(false))
            {
                var session = GetSession(facade);
                var emitted = new List<BackendContinuedEventArgs>();
                facade.TargetContinued += (_, args) =>
                {
                    lock (emitted)
                    {
                        emitted.Add(args);
                    }
                };

                try
                {
                    var ctxA = new ResumeContext(
                        ResumeOrigin.UserControl,
                        threadId: 101,
                        epoch: 0);
                    session.EnqueueContinueForTest(
                        ctxA,
                        () =>
                        {
                            SetStopEpoch(facade, 10);
                            session.BindActiveEnqueueEpoch(10);
                        });
                    session.DispatchContinueCallbackForTest(() =>
                    {
                        ThreadPool.QueueUserWorkItem(_ =>
                        {
                            workerAStarted.Set();
                            releaseWorkerA.Wait();
                            session.InvokeOnResumedForTest();
                            workerAFinished.Set();
                        });
                    });
                    await WaitSignalAsync(
                        workerAStarted,
                        TimeSpan.FromSeconds(5));

                    var ctxB = new ResumeContext(
                        ResumeOrigin.UserControl,
                        threadId: 202,
                        epoch: 0);
                    session.EnqueueContinueForTest(
                        ctxB,
                        () =>
                        {
                            SetStopEpoch(facade, 11);
                            session.BindActiveEnqueueEpoch(11);
                        });
                    session.DispatchContinueCallbackForTest(() =>
                    {
                        ThreadPool.QueueUserWorkItem(_ =>
                        {
                            workerBStarted.Set();
                            releaseWorkerB.Wait();
                            session.InvokeOnResumedForTest();
                            workerBFinished.Set();
                        });
                    });
                    await WaitSignalAsync(
                        workerBStarted,
                        TimeSpan.FromSeconds(5));

                    // Fire A FIRST while B is still pending -> A must be
                    // dropped without touching B's context.
                    releaseWorkerA.Set();
                    await WaitSignalAsync(
                        workerAFinished,
                        TimeSpan.FromSeconds(5));
                    lock (emitted)
                    {
                        Assert.Empty(emitted);
                    }

                    // Now B fires -> B must still emit cleanly once.
                    releaseWorkerB.Set();
                    await WaitSignalAsync(
                        workerBFinished,
                        TimeSpan.FromSeconds(5));
                    lock (emitted)
                    {
                        var single = Assert.Single(emitted);
                        Assert.Equal(202, single.ThreadId);
                        Assert.Equal(11, single.Epoch);
                    }
                }
                finally
                {
                    releaseWorkerA.Set();
                    releaseWorkerB.Set();
                    if (workerAStarted.IsSet)
                    {
                        await WaitSignalAsync(
                            workerAFinished,
                            TimeSpan.FromSeconds(5));
                    }
                    if (workerBStarted.IsSet)
                    {
                        await WaitSignalAsync(
                            workerBFinished,
                            TimeSpan.FromSeconds(5));
                    }
                }
            }
        }

        [Fact]
        public void Synchronous_dispatch_failure_removes_failed_context_without_corrupting_next_request()
        {
            using (var facade = new SoftDebuggerSessionFacade())
            {
                var session = GetSession(facade);
                var emitted = new List<BackendContinuedEventArgs>();
                facade.TargetContinued += (_, args) => emitted.Add(args);

                var failedCtx = new ResumeContext(
                    ResumeOrigin.UserControl,
                    threadId: 999,
                    epoch: 1);
                Assert.Throws<InvalidOperationException>(() =>
                    session.EnqueueContinueForTest(
                        failedCtx,
                        () => throw new InvalidOperationException(
                            "Simulated synchronous dispatch failure.")));

                var nextCtx = new ResumeContext(
                    ResumeOrigin.UserControl,
                    threadId: 42,
                    epoch: 0);
                session.EnqueueContinueForTest(
                    nextCtx,
                    () =>
                    {
                        SetStopEpoch(facade, 2);
                        session.BindActiveEnqueueEpoch(2);
                    });

                session.DispatchContinueCallbackForTest(() =>
                    session.InvokeOnResumedForTest());

                var single = Assert.Single(emitted);
                Assert.Equal(42, single.ThreadId);
                Assert.Equal(2, single.Epoch);
                Assert.Null(session.DequeueContinueContextForTest());
            }
        }

        [Fact]
        public void Interleaved_control_methods_and_internal_resumes_preserve_correlation_and_restore_async_local()
        {
            using (var facade = new SoftDebuggerSessionFacade())
            {
                var session = GetSession(facade);
                var emitted = new List<BackendContinuedEventArgs>();
                facade.TargetContinued += (_, args) => emitted.Add(args);

                // AutoException, InternalDetach, InternalGoto must never emit.
                var autoCtx = new ResumeContext(
                    ResumeOrigin.AutoException,
                    threadId: 42,
                    epoch: 0);
                session.EnqueueContinueForTest(
                    autoCtx,
                    () =>
                    {
                        SetStopEpoch(facade, 1);
                        session.BindActiveEnqueueEpoch(1);
                    });
                session.DispatchContinueCallbackForTest(() =>
                    session.InvokeOnResumedForTest());

                var detachCtx = new ResumeContext(
                    ResumeOrigin.InternalDetach,
                    threadId: 42,
                    epoch: 0);
                session.EnqueueContinueForTest(
                    detachCtx,
                    () =>
                    {
                        SetStopEpoch(facade, 2);
                        session.BindActiveEnqueueEpoch(2);
                    });
                session.DispatchContinueCallbackForTest(() =>
                    session.InvokeOnResumedForTest());

                var gotoCtx = new ResumeContext(
                    ResumeOrigin.InternalGoto,
                    threadId: 42,
                    epoch: 3);
                SetStopEpoch(facade, 3);
                UnitySoftDebuggerSession.ExecuteWithResumeContext(
                    gotoCtx,
                    () => session.InvokeOnResumedForTest());

                Assert.Empty(emitted);

                // Interleave StepLine, NextLine, Finish, and nested internal
                // resume (verifying previous AsyncLocal value is restored).
                var stepInCtx = new ResumeContext(
                    ResumeOrigin.UserControl,
                    threadId: 11,
                    epoch: 0);
                session.EnqueueStepLineForTest(
                    stepInCtx,
                    () =>
                    {
                        SetStopEpoch(facade, 4);
                        session.BindActiveEnqueueEpoch(4);
                    });

                var stepOverCtx = new ResumeContext(
                    ResumeOrigin.UserControl,
                    threadId: 22,
                    epoch: 0);
                session.EnqueueNextLineForTest(
                    stepOverCtx,
                    () =>
                    {
                        SetStopEpoch(facade, 5);
                        session.BindActiveEnqueueEpoch(5);
                    });

                var stepOutCtx = new ResumeContext(
                    ResumeOrigin.UserControl,
                    threadId: 33,
                    epoch: 0);
                session.EnqueueFinishForTest(
                    stepOutCtx,
                    () =>
                    {
                        SetStopEpoch(facade, 6);
                        session.BindActiveEnqueueEpoch(6);
                    });

                // Dispatch StepLine while current epoch is 4 (outer) with a
                // nested AutoException resume inside -> outer context must be
                // restored after the nested scope finishes.
                SetStopEpoch(facade, 4);
                session.DispatchStepLineCallbackForTest(() =>
                {
                    UnitySoftDebuggerSession.ExecuteWithResumeContext(
                        new ResumeContext(ResumeOrigin.AutoException, 99, 4),
                        () => session.InvokeOnResumedForTest());
                    // Outer stepInCtx must still be active and emit once.
                    session.InvokeOnResumedForTest();
                    // Duplicate OnResumed for the same context must be ignored.
                    session.InvokeOnResumedForTest();
                });

                SetStopEpoch(facade, 5);
                session.DispatchNextLineCallbackForTest(() =>
                    session.InvokeOnResumedForTest());

                SetStopEpoch(facade, 6);
                session.DispatchFinishCallbackForTest(() =>
                    session.InvokeOnResumedForTest());

                Assert.Equal(3, emitted.Count);
                Assert.Equal(11, emitted[0].ThreadId);
                Assert.Equal(4, emitted[0].Epoch);
                Assert.Equal(22, emitted[1].ThreadId);
                Assert.Equal(5, emitted[1].Epoch);
                Assert.Equal(33, emitted[2].ThreadId);
                Assert.Equal(6, emitted[2].Epoch);
            }
        }

        [Fact]
        public void Toctou_new_stopped_between_epoch_check_and_emit_blocks_stale_continued()
        {
            var workspace = FindWorkspace();
            var facade = new FakeSoftDebuggerSessionFacade
            {
                IsRunning = false,
            };
            facade.Threads.Add(new BackendThread(42, "Main Thread"));

            using (var realFacade = new SoftDebuggerSessionFacade())
            {
                // Bridge realFacade.TargetContinued into fakeFacade so we can
                // deterministically inject a new stopped event right between
                // HandleSessionResumed's stopEpoch check and TargetContinued.
                realFacade.TargetContinued += (_, args) =>
                    facade.RaiseTargetContinued(args);

                var session = new UnityDebugSession(
                    () => new MonoDebuggingBackend(() => facade));
                using (var recorder = new DapTestProtocol.Recorder(session))
                {
                    recorder.Send(
                        Initialize(),
                        Attach(workspace),
                        DapTestProtocol.Request("threads", new { }));
                    facade.RaiseTargetStopped(
                        new BackendStoppedEventArgs(
                            BackendStopReason.Breakpoint,
                            42,
                            null,
                            epoch: 1));
                    recorder.Capture();

                    // Issue 'continue' -> response completes (resumeInFlight == false).
                    recorder.Send(
                        DapTestProtocol.Request(
                            "continue",
                            new { threadId = 1 }));

                    SetStopEpoch(realFacade, 2);
                    var ctx = new ResumeContext(
                        ResumeOrigin.UserControl,
                        threadId: 42,
                        epoch: 2);

                    // Deterministic TOCTOU interleaving: stopEpoch == 2 passes
                    // inside HandleSessionResumed, then BEFORE TargetContinued
                    // fires, a new stopped (epoch 3) arrives and is emitted.
                    realFacade.HandleSessionResumed(
                        ctx,
                        beforeEmit: () =>
                        {
                            SetStopEpoch(realFacade, 3);
                            facade.RaiseTargetStopped(
                                new BackendStoppedEventArgs(
                                    BackendStopReason.Step,
                                    42,
                                    null,
                                    epoch: 3));
                        });

                    var events = recorder.Capture();
                    var stopped = Assert.Single(
                        events,
                        item =>
                            item["type"]?.Value<string>() == "event" &&
                            item["event"]?.Value<string>() == "stopped");
                    Assert.Equal(
                        "step",
                        stopped.SelectToken("body.reason")?.Value<string>());
                    Assert.DoesNotContain(
                        events,
                        item =>
                            item["type"]?.Value<string>() == "event" &&
                            item["event"]?.Value<string>() == "continued");
                }
            }
        }

        [Fact]
        public void Delayed_continued_after_resume_response_emits_before_new_stopped_and_stale_after_stopped_is_dropped()
        {
            var workspace = FindWorkspace();
            var facade = new FakeSoftDebuggerSessionFacade
            {
                IsRunning = false,
            };
            facade.Threads.Add(new BackendThread(42, "Main Thread"));
            var session = new UnityDebugSession(
                () => new MonoDebuggingBackend(() => facade));

            using (var recorder = new DapTestProtocol.Recorder(session))
            {
                recorder.Send(
                    Initialize(),
                    Attach(workspace),
                    DapTestProtocol.Request("threads", new { }));
                facade.RaiseTargetStopped(
                    new BackendStoppedEventArgs(
                        BackendStopReason.Breakpoint,
                        42,
                        null,
                        epoch: 1));
                recorder.Capture();

                // Case 1: Response finishes first (resumeInFlight == false),
                // then delayed continued (epoch 2), then new stopped (epoch 3).
                var nextMessages = recorder.Send(
                    DapTestProtocol.Request("next", new { threadId = 1 }));
                Assert.True(DapTestProtocol.Required<bool>(
                    DapTestProtocol.Response(nextMessages, "next")["success"]));

                facade.RaiseTargetContinued(
                    new BackendContinuedEventArgs(42, true, epoch: 2));
                facade.RaiseTargetStopped(
                    new BackendStoppedEventArgs(
                        BackendStopReason.Step,
                        42,
                        null,
                        epoch: 3));

                var events1 = recorder.Capture();
                var continuedIdx = FindIndex(
                    events1,
                    item =>
                        item["type"]?.Value<string>() == "event" &&
                        item["event"]?.Value<string>() == "continued");
                var stoppedIdx = FindIndex(
                    events1,
                    item =>
                        item["type"]?.Value<string>() == "event" &&
                        item["event"]?.Value<string>() == "stopped");
                Assert.True(continuedIdx >= 0);
                Assert.True(stoppedIdx > continuedIdx);

                // Case 2: Duplicate or stale continued after epoch 3 stopped
                // must be dropped.
                facade.RaiseTargetContinued(
                    new BackendContinuedEventArgs(42, true, epoch: 2));
                facade.RaiseTargetContinued(
                    new BackendContinuedEventArgs(42, true, epoch: 3));
                Assert.Empty(recorder.Capture());
            }
        }

        [Fact]
        public void Fast_step_orders_response_then_continued_then_stopped()
        {
            var workspace = FindWorkspace();
            var facade = new FakeSoftDebuggerSessionFacade
            {
                IsRunning = false,
            };
            facade.Threads.Add(new BackendThread(42, "Main Thread"));
            facade.OnStepOver = threadId =>
            {
                facade.RaiseTargetContinued(
                    new BackendContinuedEventArgs(threadId, true, epoch: 2));
                facade.RaiseTargetStopped(
                    new BackendStoppedEventArgs(
                        BackendStopReason.Step,
                        threadId,
                        null,
                        epoch: 3));
            };
            var session = new UnityDebugSession(
                () => new MonoDebuggingBackend(() => facade));

            using (var recorder = new DapTestProtocol.Recorder(session))
            {
                recorder.Send(
                    Initialize(),
                    Attach(workspace),
                    DapTestProtocol.Request("threads", new { }));
                facade.RaiseTargetStopped(
                    new BackendStoppedEventArgs(
                        BackendStopReason.Breakpoint,
                        42,
                        null,
                        epoch: 1));
                recorder.Capture();

                var messages = recorder.Send(
                    DapTestProtocol.Request("next", new { threadId = 1 }));

                var responseIdx = FindIndex(
                    messages,
                    item =>
                        item["type"]?.Value<string>() == "response" &&
                        item["command"]?.Value<string>() == "next");
                var continuedIdx = FindIndex(
                    messages,
                    item =>
                        item["type"]?.Value<string>() == "event" &&
                        item["event"]?.Value<string>() == "continued");
                var stoppedIdx = FindIndex(
                    messages,
                    item =>
                        item["type"]?.Value<string>() == "event" &&
                        item["event"]?.Value<string>() == "stopped");

                Assert.True(responseIdx >= 0);
                Assert.True(continuedIdx > responseIdx);
                Assert.True(stoppedIdx > continuedIdx);
                Assert.Equal(
                    1,
                    messages[continuedIdx].SelectToken("body.threadId")
                        ?.Value<int>());
                Assert.True(
                    messages[continuedIdx]
                        .SelectToken("body.allThreadsContinued")
                        ?.Value<bool>());
            }
        }

        [Fact]
        public void Failed_control_request_discards_synchronous_continued_event()
        {
            var workspace = FindWorkspace();
            var facade = new FakeSoftDebuggerSessionFacade
            {
                IsRunning = false,
            };
            facade.Threads.Add(new BackendThread(42, "Main Thread"));
            facade.OnStepIn = (threadId, _) =>
            {
                // Simulate StepIntoTarget invoking OnResumed then throwing on vm.Resume.
                facade.RaiseTargetContinued(
                    new BackendContinuedEventArgs(threadId, true, epoch: 2));
                throw new DebuggerBackendException("vm.Resume failed");
            };
            var session = new UnityDebugSession(
                () => new MonoDebuggingBackend(() => facade));

            using (var recorder = new DapTestProtocol.Recorder(session))
            {
                recorder.Send(
                    Initialize(),
                    Attach(workspace),
                    DapTestProtocol.Request("threads", new { }));
                facade.RaiseTargetStopped(
                    new BackendStoppedEventArgs(
                        BackendStopReason.Breakpoint,
                        42,
                        null,
                        epoch: 1));
                recorder.Capture();

                var messages = recorder.Send(
                    DapTestProtocol.Request("stepIn", new { threadId = 1 }));

                var response = DapTestProtocol.Response(messages, "stepIn");
                Assert.False(DapTestProtocol.Required<bool>(
                    response["success"]));
                Assert.Empty(DapTestProtocol.Events(messages, "continued"));

                // Late continued for the failed request must also be dropped.
                facade.RaiseTargetContinued(
                    new BackendContinuedEventArgs(42, true, epoch: 2));
                Assert.Empty(recorder.Capture());
            }
        }

        [Fact]
        public void Faulted_resume_discards_deferred_and_late_events_and_preserves_b_termination_order()
        {
            var workspace = FindWorkspace();
            var facade = new FakeSoftDebuggerSessionFacade
            {
                IsRunning = false,
            };
            facade.Threads.Add(new BackendThread(42, "Main Thread"));
            facade.OnContinue = threadId =>
            {
                facade.RaiseTargetContinued(
                    new BackendContinuedEventArgs(threadId, true, epoch: 2));
                facade.IsFaulted = true;
                facade.RaiseTargetExited();
                throw new BackendFaultedException(
                    "continue",
                    ForceDisconnectOutcome.Succeeded,
                    triggeredIsolation: true,
                    "Backend faulted during continue.");
            };

            using (var logWriter = new StringWriter())
            using (var diagnosticLog = new DiagnosticLog(
                logWriter,
                new PathRedactor(null, workspace)))
            {
                var session = new UnityDebugSession(
                    () => new MonoDebuggingBackend(() => facade),
                    diagnosticLog);

                using (var recorder = new DapTestProtocol.Recorder(session))
                {
                    recorder.Send(
                        Initialize(),
                        Attach(workspace),
                        DapTestProtocol.Request("threads", new { }));
                    facade.RaiseTargetStopped(
                        new BackendStoppedEventArgs(
                            BackendStopReason.Breakpoint,
                            42,
                            null,
                            epoch: 1));
                    recorder.Capture();

                    var messages = recorder.Send(
                        DapTestProtocol.Request(
                            "continue",
                            new { threadId = 1 }));

                    var responseIdx = FindIndex(
                        messages,
                        item =>
                            item["type"]?.Value<string>() == "response" &&
                            item["command"]?.Value<string>() == "continue");
                    var stderrIdx = FindIndex(
                        messages,
                        item =>
                            item["type"]?.Value<string>() == "event" &&
                            item["event"]?.Value<string>() == "output" &&
                            item.SelectToken("body.category")?.Value<string>() ==
                                "stderr");
                    var terminatedIdx = FindIndex(
                        messages,
                        item =>
                            item["type"]?.Value<string>() == "event" &&
                            item["event"]?.Value<string>() == "terminated");

                    Assert.True(responseIdx >= 0);
                    Assert.True(stderrIdx > responseIdx);
                    Assert.True(terminatedIdx > stderrIdx);
                    Assert.False(DapTestProtocol.Required<bool>(
                        messages[responseIdx]["success"]));
                    Assert.Empty(DapTestProtocol.Events(messages, "continued"));
                    Assert.Empty(DapTestProtocol.Events(messages, "stopped"));

                    // Late events after faulted termination must never leak.
                    facade.RaiseTargetContinued(
                        new BackendContinuedEventArgs(42, true, epoch: 99));
                    facade.RaiseTargetStopped(
                        new BackendStoppedEventArgs(
                            BackendStopReason.Step,
                            42,
                            null,
                            epoch: 100));
                    Assert.Empty(recorder.Capture());
                }
            }
        }

        [Fact]
        public void Stale_backend_events_do_not_leak_after_termination_or_backend_replacement()
        {
            var workspace = FindWorkspace();
            var firstBackend = new FakeDebuggerBackend();
            firstBackend.Threads.Add(new BackendThread(42, "Main Thread"));
            var secondBackend = new FakeDebuggerBackend();
            secondBackend.Threads.Add(new BackendThread(77, "Main Thread"));

            var created = 0;
            var session = new UnityDebugSession(() =>
                created++ == 0 ? firstBackend : secondBackend);

            using (var recorder = new DapTestProtocol.Recorder(session))
            {
                recorder.Send(
                    Initialize(),
                    Attach(workspace),
                    DapTestProtocol.Request("threads", new { }));
                firstBackend.RaiseStopped(
                    new BackendStoppedEventArgs(
                        BackendStopReason.Breakpoint,
                        42,
                        null,
                        epoch: 1));
                recorder.Capture();

                recorder.Send(DapTestProtocol.Request("disconnect", new { }));

                // Late events from the released first backend must be dropped.
                firstBackend.RaiseContinued(42, true, epoch: 2);
                firstBackend.RaiseStopped(
                    new BackendStoppedEventArgs(
                        BackendStopReason.Step,
                        42,
                        null,
                        epoch: 3));
                Assert.Empty(recorder.Capture());

                // Attach a replacement backend and ensure old backend still
                // cannot inject continued/stopped into the new session.
                recorder.Send(
                    Attach(workspace),
                    DapTestProtocol.Request("threads", new { }));
                secondBackend.RaiseStopped(
                    new BackendStoppedEventArgs(
                        BackendStopReason.Breakpoint,
                        77,
                        null,
                        epoch: 1));
                recorder.Capture();

                recorder.Send(
                    DapTestProtocol.Request("continue", new { threadId = 1 }));

                firstBackend.RaiseContinued(42, true, epoch: 10);
                firstBackend.RaiseStopped(
                    new BackendStoppedEventArgs(
                        BackendStopReason.Step,
                        42,
                        null,
                        epoch: 11));
                Assert.Empty(recorder.Capture());

                // The active second backend still emits continued normally.
                secondBackend.RaiseContinued(77, true, epoch: 2);
                var activeEvents = recorder.Capture();
                var continued = Assert.Single(
                    activeEvents,
                    item =>
                        item["type"]?.Value<string>() == "event" &&
                        item["event"]?.Value<string>() == "continued");
                Assert.Equal(
                    1,
                    continued.SelectToken("body.threadId")?.Value<int>());
            }
        }

        [Fact]
        public void Unexpected_exception_during_resume_clears_in_flight_flag_and_discards_continued()
        {
            var workspace = FindWorkspace();
            var facade = new FakeSoftDebuggerSessionFacade
            {
                IsRunning = false,
            };
            facade.Threads.Add(new BackendThread(42, "Main Thread"));
            facade.OnContinue = threadId =>
            {
                facade.RaiseTargetContinued(
                    new BackendContinuedEventArgs(threadId, true, epoch: 2));
                throw new NotSupportedException("Unexpected control failure.");
            };
            var session = new UnityDebugSession(
                () => new MonoDebuggingBackend(() => facade));

            using (var recorder = new DapTestProtocol.Recorder(session))
            {
                recorder.Send(
                    Initialize(),
                    Attach(workspace),
                    DapTestProtocol.Request("threads", new { }));
                facade.RaiseTargetStopped(
                    new BackendStoppedEventArgs(
                        BackendStopReason.Breakpoint,
                        42,
                        null,
                        epoch: 1));
                recorder.Capture();

                var failedMessages = recorder.Send(
                    DapTestProtocol.Request(
                        "continue",
                        new { threadId = 1 }));

                var failedResponse = DapTestProtocol.Response(
                    failedMessages,
                    "continue");
                Assert.False(DapTestProtocol.Required<bool>(
                    failedResponse["success"]));
                Assert.Empty(
                    DapTestProtocol.Events(failedMessages, "continued"));

                // Subsequent stopped event must still emit immediately (proving
                // resumeInFlight was not left stuck at true).
                facade.RaiseTargetStopped(
                    new BackendStoppedEventArgs(
                        BackendStopReason.Pause,
                        42,
                        null,
                        epoch: 3));
                var stopped = Assert.Single(
                    recorder.Capture(),
                    item =>
                        item["type"]?.Value<string>() == "event" &&
                        item["event"]?.Value<string>() == "stopped");
                Assert.Equal(
                    "pause",
                    stopped.SelectToken("body.reason")?.Value<string>());
            }
        }

        [Fact]
        public void Consecutive_resumes_without_stopped_drop_late_a_during_b_action_and_emit_only_b()
        {
            var workspace = FindWorkspace();
            var facade = new FakeSoftDebuggerSessionFacade
            {
                IsRunning = false,
                CurrentExecutionEpoch = 9,
            };
            facade.Threads.Add(new BackendThread(101, "Thread A"));
            facade.Threads.Add(new BackendThread(202, "Thread B"));

            var continueCalls = 0;
            facade.OnContinue = _ =>
            {
                continueCalls++;
                if (continueCalls == 1)
                {
                    // Resume A starts and advances epoch to 10; its continued
                    // event is delayed past Resume B's entry.
                    facade.CurrentExecutionEpoch = 10;
                    return;
                }

                // Resume B runs while resumeInFlight == true. Late continued
                // from A (epoch 10) arrives during B's action before B finishes.
                facade.CurrentExecutionEpoch = 11;
                facade.RaiseTargetContinued(
                    new BackendContinuedEventArgs(101, true, epoch: 10));
            };

            var session = new UnityDebugSession(
                () => new MonoDebuggingBackend(() => facade));

            using (var recorder = new DapTestProtocol.Recorder(session))
            {
                recorder.Send(
                    Initialize(),
                    Attach(workspace),
                    DapTestProtocol.Request("threads", new { }));
                facade.RaiseTargetStopped(
                    new BackendStoppedEventArgs(
                        BackendStopReason.Breakpoint,
                        101,
                        null,
                        epoch: 9));
                recorder.Capture();

                // Resume A completes response; no stopped occurs before B.
                recorder.Send(
                    DapTestProtocol.Request("continue", new { threadId = 1 }));

                // Resume B runs; A's late continued (epoch 10) arrives inside
                // B's action and must be dropped without consuming B's pending.
                var bMessages = recorder.Send(
                    DapTestProtocol.Request("continue", new { threadId = 2 }));
                Assert.True(DapTestProtocol.Required<bool>(
                    DapTestProtocol.Response(bMessages, "continue")["success"]));
                Assert.Empty(DapTestProtocol.Events(bMessages, "continued"));

                // B's real continued (epoch 11) now arrives and emits once.
                facade.RaiseTargetContinued(
                    new BackendContinuedEventArgs(202, true, epoch: 11));
                var bEvents = recorder.Capture();
                var continued = Assert.Single(
                    bEvents,
                    item =>
                        item["type"]?.Value<string>() == "event" &&
                        item["event"]?.Value<string>() == "continued");
                Assert.Equal(
                    2,
                    continued.SelectToken("body.threadId")?.Value<int>());

                // A duplicate B continued must not emit a second time.
                facade.RaiseTargetContinued(
                    new BackendContinuedEventArgs(202, true, epoch: 11));
                Assert.Empty(recorder.Capture());
            }
        }

        [Fact]
        public void Consecutive_resumes_without_stopped_drop_late_a_after_b_response_and_emit_only_b()
        {
            var workspace = FindWorkspace();
            var facade = new FakeSoftDebuggerSessionFacade
            {
                IsRunning = false,
                CurrentExecutionEpoch = 9,
            };
            facade.Threads.Add(new BackendThread(101, "Thread A"));
            facade.Threads.Add(new BackendThread(202, "Thread B"));

            var continueCalls = 0;
            facade.OnContinue = _ =>
            {
                continueCalls++;
                facade.CurrentExecutionEpoch = continueCalls == 1 ? 10 : 11;
            };

            var session = new UnityDebugSession(
                () => new MonoDebuggingBackend(() => facade));

            using (var recorder = new DapTestProtocol.Recorder(session))
            {
                recorder.Send(
                    Initialize(),
                    Attach(workspace),
                    DapTestProtocol.Request("threads", new { }));
                facade.RaiseTargetStopped(
                    new BackendStoppedEventArgs(
                        BackendStopReason.Breakpoint,
                        101,
                        null,
                        epoch: 9));
                recorder.Capture();

                // Resume A (epoch 10) then Resume B (epoch 11) with no stopped
                // between them. Both responses have already been sent
                // (resumeInFlight == false).
                recorder.Send(
                    DapTestProtocol.Request("continue", new { threadId = 1 }));
                recorder.Send(
                    DapTestProtocol.Request("continue", new { threadId = 2 }));

                // Late continued from A (epoch 10) arrives after B's response.
                facade.RaiseTargetContinued(
                    new BackendContinuedEventArgs(101, true, epoch: 10));
                Assert.Empty(recorder.Capture());

                // B's valid continued (epoch 11) still emits exactly once.
                facade.RaiseTargetContinued(
                    new BackendContinuedEventArgs(202, true, epoch: 11));
                var bEvents = recorder.Capture();
                var continued = Assert.Single(
                    bEvents,
                    item =>
                        item["type"]?.Value<string>() == "event" &&
                        item["event"]?.Value<string>() == "continued");
                Assert.Equal(
                    2,
                    continued.SelectToken("body.threadId")?.Value<int>());
            }
        }

        [Fact]
        public void Post_action_epoch_lower_bound_update_filters_outdated_deferred_continued_without_consuming_pending()
        {
            var workspace = FindWorkspace();
            var facade = new FakeSoftDebuggerSessionFacade
            {
                IsRunning = false,
                CurrentExecutionEpoch = 10,
            };
            facade.Threads.Add(new BackendThread(101, "Thread A"));
            facade.Threads.Add(new BackendThread(202, "Thread B"));

            facade.OnContinue = _ =>
            {
                // On Resume entry, minAcceptedContinuedEpoch is 11 (10 + 1).
                // An outdated continued at epoch 11 arrives while action is
                // still in flight and is deferred, then action finishes at
                // actual epoch 12 (updating minAcceptedContinuedEpoch to 12).
                facade.RaiseTargetContinued(
                    new BackendContinuedEventArgs(101, true, epoch: 11));
                facade.CurrentExecutionEpoch = 12;
            };

            var session = new UnityDebugSession(
                () => new MonoDebuggingBackend(() => facade));

            using (var recorder = new DapTestProtocol.Recorder(session))
            {
                recorder.Send(
                    Initialize(),
                    Attach(workspace),
                    DapTestProtocol.Request("threads", new { }));
                facade.RaiseTargetStopped(
                    new BackendStoppedEventArgs(
                        BackendStopReason.Breakpoint,
                        101,
                        null,
                        epoch: 10));
                recorder.Capture();

                var messages = recorder.Send(
                    DapTestProtocol.Request("continue", new { threadId = 2 }));
                Assert.True(DapTestProtocol.Required<bool>(
                    DapTestProtocol.Response(messages, "continue")["success"]));
                // The deferred epoch-11 continued must be dropped at Flush.
                Assert.Empty(DapTestProtocol.Events(messages, "continued"));

                // Because the dropped deferred continued did not consume
                // Pending, the valid epoch-12 continued still emits once.
                facade.RaiseTargetContinued(
                    new BackendContinuedEventArgs(202, true, epoch: 12));
                var validEvents = recorder.Capture();
                var continued = Assert.Single(
                    validEvents,
                    item =>
                        item["type"]?.Value<string>() == "event" &&
                        item["event"]?.Value<string>() == "continued");
                Assert.Equal(
                    2,
                    continued.SelectToken("body.threadId")?.Value<int>());
            }
        }

        [Fact]
        public void Older_generation_stopped_after_newer_stopped_is_dropped()
        {
            var workspace = FindWorkspace();
            var facade = new FakeSoftDebuggerSessionFacade
            {
                IsRunning = false,
                CurrentExecutionEpoch = 12,
            };
            facade.Threads.Add(new BackendThread(42, "Main Thread"));
            var session = new UnityDebugSession(
                () => new MonoDebuggingBackend(() => facade));

            using (var recorder = new DapTestProtocol.Recorder(session))
            {
                recorder.Send(
                    Initialize(),
                    Attach(workspace),
                    DapTestProtocol.Request("threads", new { }));

                // Newer stopped (epoch 12) arrives first.
                facade.RaiseTargetStopped(
                    new BackendStoppedEventArgs(
                        BackendStopReason.Step,
                        42,
                        null,
                        epoch: 12));
                var first = recorder.Capture();
                var stopped = Assert.Single(
                    first,
                    item =>
                        item["type"]?.Value<string>() == "event" &&
                        item["event"]?.Value<string>() == "stopped");
                Assert.Equal(
                    "step",
                    stopped.SelectToken("body.reason")?.Value<string>());

                // Older generation stopped (epoch 11) arrives late -> dropped.
                facade.RaiseTargetStopped(
                    new BackendStoppedEventArgs(
                        BackendStopReason.Pause,
                        42,
                        null,
                        epoch: 11));
                Assert.Empty(recorder.Capture());
            }
        }

        [Fact]
        public void Thread_static_active_enqueue_scope_restores_nested_contexts_and_isolates_sessions()
        {
            using (var facadeA = new SoftDebuggerSessionFacade())
            using (var facadeB = new SoftDebuggerSessionFacade())
            {
                var sessionA = GetSession(facadeA);
                var sessionB = GetSession(facadeB);

                var outerCtxA = new ResumeContext(
                    ResumeOrigin.UserControl,
                    threadId: 101,
                    epoch: 0);
                var innerCtxB = new ResumeContext(
                    ResumeOrigin.UserControl,
                    threadId: 202,
                    epoch: 0);
                var failingInnerCtxA = new ResumeContext(
                    ResumeOrigin.UserControl,
                    threadId: 303,
                    epoch: 0);

                sessionA.EnqueueContinueForTest(
                    outerCtxA,
                    () =>
                    {
                        // Nested enqueue on a distinct session B on the same
                        // thread must not cross-contaminate session A.
                        sessionB.EnqueueContinueForTest(
                            innerCtxB,
                            () =>
                            {
                                // Session A trying to bind while B is active
                                // on this thread must not modify B's context.
                                sessionA.BindActiveEnqueueEpoch(777);
                                Assert.Equal(0, innerCtxB.Epoch);
                                Assert.Equal(0, outerCtxA.Epoch);

                                sessionB.BindActiveEnqueueEpoch(20);
                            });

                        // Nested failing enqueue on A must restore outerCtxA
                        // via try/finally and remove only failingInnerCtxA.
                        Assert.Throws<InvalidOperationException>(() =>
                            sessionA.EnqueueStepLineForTest(
                                failingInnerCtxA,
                                () => throw new InvalidOperationException(
                                    "nested failure")));

                        // Outer scope on session A is restored and binds 10.
                        sessionA.BindActiveEnqueueEpoch(10);
                    });

                Assert.Equal(10, outerCtxA.Epoch);
                Assert.Equal(20, innerCtxB.Epoch);
                Assert.Equal(0, failingInnerCtxA.Epoch);

                // Verify outer scope was cleared after EnqueueAndDispatch exited.
                sessionA.BindActiveEnqueueEpoch(999);
                Assert.Equal(10, outerCtxA.Epoch);
            }
        }

        private static UnitySoftDebuggerSession GetSession(
            SoftDebuggerSessionFacade facade) =>
            (UnitySoftDebuggerSession)typeof(SoftDebuggerSessionFacade)
                .GetField(
                    "session",
                    BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(facade)!;

        private static void SetStopEpoch(
            SoftDebuggerSessionFacade facade,
            long value)
        {
            typeof(SoftDebuggerSessionFacade)
                .GetField(
                    "stopEpoch",
                    BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(facade, value);
        }

        private static async Task WaitSignalAsync(
            ManualResetEventSlim signal,
            TimeSpan timeout)
        {
            var waited = await Task.Run(() => signal.Wait(timeout));
            Assert.True(waited, "Timed out waiting for deterministic signal.");
        }

        private static int FindIndex(
            IReadOnlyList<JObject> messages,
            Func<JObject, bool> predicate)
        {
            for (var index = 0; index < messages.Count; index++)
            {
                if (predicate(messages[index]))
                    return index;
            }
            return -1;
        }

        private static string FindWorkspace()
        {
            var directory = new DirectoryInfo(
                AppDomain.CurrentDomain.BaseDirectory);
            while (directory != null)
            {
                if (File.Exists(
                    Path.Combine(directory.FullName, "UnityDebugger.sln")))
                {
                    return directory.FullName;
                }
                directory = directory.Parent;
            }
            throw new InvalidOperationException(
                "Could not locate test workspace.");
        }

        private static JObject Initialize() =>
            DapTestProtocol.Request(
                "initialize",
                new
                {
                    linesStartAt1 = true,
                    pathFormat = "path",
                });

        private static JObject Attach(string workspace) =>
            DapTestProtocol.Request(
                "attach",
                new
                {
                    __processId = 1234,
                    __host = "127.0.0.1",
                    __port = 56234,
                    __workspaceRoot = workspace,
                    __projectVersion = "2022.3.62t11",
                });
    }
}
