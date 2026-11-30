using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Mono.Debugger.Soft;
using Mono.Debugging.Backend;
using Mono.Debugging.Client;
using Mono.Debugging.Soft;
using UnityDebugger.Adapter.Backend;
using Xunit;
using DebugStackFrame = Mono.Debugging.Client.StackFrame;

namespace UnityDebugger.Adapter.Tests.Backend
{
    public sealed class SoftDebuggerSessionFacadeInspectionTests
    {
        [Fact]
        public void ReferenceSessionOptionsFilterSourceLessExceptionStops()
        {
            var options =
                SoftDebuggerSessionFacade.CreateReferenceSessionOptions();

            Assert.True(options.ProjectAssembliesOnly);
            Assert.NotNull(options.EvaluationOptions);
        }

        [Fact]
        public void ScopesReturnWithoutWaitingForEvaluatingLocals()
        {
            using (var facade = new SoftDebuggerSessionFacade())
            {
                var session = (DebuggerSession)typeof(
                        SoftDebuggerSessionFacade)
                    .GetField(
                        "session",
                        BindingFlags.Instance | BindingFlags.NonPublic)!
                    .GetValue(facade)!;
                typeof(DebuggerSession).GetField(
                        "options",
                        BindingFlags.Instance | BindingFlags.NonPublic)!
                    .SetValue(
                        session,
                        new DebuggerSessionOptions
                        {
                            EvaluationOptions =
                                EvaluationOptions.DefaultOptions,
                        });
                var backtrace = new EvaluatingBacktrace();
                var frame = new DebugStackFrame(
                    1,
                    string.Empty,
                    new SourceLocation(
                        "Fixture.Method",
                        "Fixture.cs",
                        12,
                        1,
                        12,
                        1),
                    "C#",
                    false,
                    true,
                    string.Empty,
                    "Fixture");
                typeof(DebugStackFrame).GetField(
                        "sourceBacktrace",
                        BindingFlags.Instance | BindingFlags.NonPublic)!
                    .SetValue(frame, backtrace);
                typeof(DebugStackFrame).GetField(
                        "session",
                        BindingFlags.Instance | BindingFlags.NonPublic)!
                    .SetValue(frame, session);
                var store = (MonoObjectValueStore)typeof(
                        SoftDebuggerSessionFacade)
                    .GetField(
                        "objectValues",
                        BindingFlags.Instance | BindingFlags.NonPublic)!
                    .GetValue(facade)!;
                var frameId = store.RegisterFrame(frame);
                var stopwatch = Stopwatch.StartNew();

                var scopes = facade.GetScopes(
                    frameId,
                    4321,
                    CancellationToken.None);

                stopwatch.Stop();
                Assert.Single(scopes);
                Assert.True(
                    stopwatch.Elapsed < TimeSpan.FromMilliseconds(500),
                    $"Scopes blocked for {stopwatch.Elapsed}.");
                Assert.Equal(4321, backtrace.ObservedEvaluationTimeout);
                Assert.Equal(4321, backtrace.ObservedMemberTimeout);
            }
        }

        [Fact]
        public void ExceptionStopPreservesTheRuntimeTypeAndMessage()
        {
            using (var facade = new SoftDebuggerSessionFacade())
            {
                var session = SetSessionOptions(facade);
                var backtrace = new ExceptionBacktrace(
                    "System.Threading.Tasks.TaskCanceledException",
                    "A task was canceled.");
                var managedBacktrace = new Backtrace(backtrace);
                typeof(Backtrace).GetMethod(
                        "Attach",
                        BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(managedBacktrace, new object[] { session });
                var arguments = new TargetEventArgs(
                    TargetEventType.ExceptionThrown)
                {
                    ExceptionTypeName =
                        "System.Threading.Tasks.TaskCanceledException",
                    ExceptionMessage = "A task was canceled.",
                    Thread = new ThreadInfo(
                        1,
                        42,
                        "Worker",
                        string.Empty,
                        managedBacktrace),
                    Backtrace = managedBacktrace,
                };
                BackendStoppedEventArgs? stopped = null;
                facade.TargetStopped += (_, value) => stopped = value;

                typeof(SoftDebuggerSessionFacade).GetMethod(
                        "HandleStopped",
                        BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(
                        facade,
                        new object[]
                        {
                            arguments,
                            BackendStopReason.Exception,
                        });

                Assert.NotNull(stopped);
                Assert.NotNull(stopped!.ExceptionInfo);
                Assert.Equal(
                    "System.Threading.Tasks.TaskCanceledException",
                    stopped.ExceptionInfo!.ExceptionId);
                Assert.Equal(
                    "A task was canceled.",
                    stopped.ExceptionInfo.Description);
                Assert.Equal("always", stopped.ExceptionInfo.BreakMode);
                Assert.Equal(
                    "System.Threading.Tasks.TaskCanceledException: " +
                    "A task was canceled.",
                    stopped.Description);
                Assert.Equal(0, backtrace.GetExceptionCallCount);
            }
        }

        [Fact]
        public void ExceptionStopPreservesOpaqueRuntimeEventMetadata()
        {
            using (var facade = new SoftDebuggerSessionFacade())
            {
                var arguments = new TargetEventArgs(
                    TargetEventType.ExceptionThrown)
                {
                    ExceptionObjectId = 1001L,
                    ExceptionRequestId = 7,
                    ExceptionEventCount = 1,
                };
                BackendStoppedEventArgs? stopped = null;
                facade.TargetStopped += (_, value) => stopped = value;

                typeof(SoftDebuggerSessionFacade).GetMethod(
                        "HandleStopped",
                        BindingFlags.Instance | BindingFlags.NonPublic)!
                    .Invoke(
                        facade,
                        new object[]
                        {
                            arguments,
                            BackendStopReason.Exception,
                        });

                Assert.NotNull(stopped);
                Assert.Equal(1001L, stopped!.ExceptionObjectId);
                Assert.Equal(7, stopped.ExceptionRequestId);
                Assert.Equal(1, stopped.ExceptionEventCount);
            }
        }

        [Fact]
        public void StackTraceWhileRunningReturnsEmptyWithoutAcquiringSessionLock()
        {
            using (var facade = new SoftDebuggerSessionFacade())
            {
                var session = GetSession(facade);
                SetSessionProperty(session, "IsConnected", true);
                SetSessionProperty(session, "IsRunning", true);

                AssertEmptyWithoutAcquiringSessionLock(facade, session);
            }
        }

        [Fact]
        public void StackTraceWhileStepIntoTargetInFlightReturnsEmptyWithoutAcquiringSessionLock()
        {
            using (var facade = new SoftDebuggerSessionFacade())
            {
                var session = GetSession(facade);
                SetSessionProperty(session, "IsConnected", true);
                SetSessionProperty(session, "IsRunning", false);
                SetStepIntoTargetInFlight(facade, 1);

                Assert.True(facade.IsRunning);
                AssertEmptyWithoutAcquiringSessionLock(facade, session);
            }
        }

        [Fact]
        public void StepIntoTargetFailureClearsInFlightFlag()
        {
            using (var facade = new SoftDebuggerSessionFacade())
            {
                var session = GetSession(facade);
                SetSessionProperty(session, "IsConnected", false);
                SetSessionProperty(session, "IsRunning", false);
                var targetId = RegisterDummyStepInTarget(facade);

                Assert.Throws<NotSupportedException>(
                    () => facade.StepIn(42, targetId));

                Assert.False(facade.IsRunning);
                Assert.Equal(0, GetStepIntoTargetInFlight(facade));
            }
        }

        [Fact]
        public void StepIntoTargetInFlightIsClearedOnStopExitAndDetach()
        {
            using (var facade = new SoftDebuggerSessionFacade())
            {
                SetStepIntoTargetInFlight(facade, 1);
                InvokeHandleStopped(
                    facade,
                    new TargetEventArgs(TargetEventType.TargetStopped),
                    BackendStopReason.Step);
                Assert.Equal(0, GetStepIntoTargetInFlight(facade));

                SetStepIntoTargetInFlight(facade, 1);
                InvokeSessionEvent(
                    GetSession(facade),
                    "TargetExited",
                    new TargetEventArgs(TargetEventType.TargetExited));
                Assert.Equal(0, GetStepIntoTargetInFlight(facade));

                SetStepIntoTargetInFlight(facade, 1);
                facade.Detach();
                Assert.Equal(0, GetStepIntoTargetInFlight(facade));
            }
        }

        [Fact]
        public void StackTraceDiscardsStaleFramesWhenStopEpochChangesDuringWalk()
        {
            using (var facade = new SoftDebuggerSessionFacade())
            {
                var session = SetSessionOptions(facade);
                var frame = CreateManagedFrame("Fixture.Walked", "Fixture.cs", 22);
                var backtrace = AttachBacktrace(
                    new StaticBacktrace(new[] { frame }),
                    session);

                var frames = facade.GetStackTraceCore(
                    42,
                    0,
                    20,
                    5000,
                    CancellationToken.None,
                    () => true,
                    () => new object(),
                    _ =>
                    {
                        InvokeHandleStopped(
                            facade,
                            new TargetEventArgs(TargetEventType.TargetStopped),
                            BackendStopReason.Step);
                        return backtrace;
                    });

                Assert.Empty(frames);
                var store = GetObjectValueStore(facade);
                Assert.Throws<InvalidOperationException>(() => store.GetFrame(1));
            }
        }

        [Fact]
        public void StackTraceDiscardsStaleFramesWhenStopEpochChangesDuringMaterialization()
        {
            using (var facade = new SoftDebuggerSessionFacade())
            {
                var session = SetSessionOptions(facade);
                var firstFrame = CreateManagedFrame("Fixture.First", "Fixture.cs", 28);
                var secondFrame = CreateManagedFrame("Fixture.Late", "Fixture.cs", 30);
                var backtrace = AttachBacktrace(
                    new CallbackBacktrace(
                        new[] { firstFrame, secondFrame },
                        () => InvokeHandleStopped(
                            facade,
                            new TargetEventArgs(TargetEventType.TargetStopped),
                            BackendStopReason.Step)),
                    session);

                var frames = facade.GetStackTraceCore(
                    42,
                    0,
                    20,
                    5000,
                    CancellationToken.None,
                    () => true,
                    () => new object(),
                    _ => backtrace);

                Assert.Empty(frames);
                var store = GetObjectValueStore(facade);
                Assert.Throws<InvalidOperationException>(() => store.GetFrame(1));
            }
        }

        [Fact]
        public void StackTraceReturnsEmptyWhenVmResumesMidWalkWithVmNotSuspendedException()
        {
            using (var facade = new SoftDebuggerSessionFacade())
            {
                var frames = facade.GetStackTraceCore<object>(
                    42,
                    0,
                    20,
                    5000,
                    CancellationToken.None,
                    () => true,
                    () => new object(),
                    _ => throw new VMNotSuspendedException());

                Assert.Empty(frames);
            }
        }

        [Fact]
        public void StackTraceReturnsMappedFramesWhenStopSnapshotRemainsStable()
        {
            using (var facade = new SoftDebuggerSessionFacade())
            {
                var session = SetSessionOptions(facade);
                var frame = CreateManagedFrame("Fixture.Stopped", "Fixture.cs", 44);
                var backtrace = AttachBacktrace(
                    new StaticBacktrace(new[] { frame }),
                    session);

                var frames = facade.GetStackTraceCore(
                    42,
                    0,
                    20,
                    5000,
                    CancellationToken.None,
                    () => true,
                    () => new object(),
                    _ => backtrace);

                var returned = Assert.Single(frames);
                Assert.Equal(42, returned.ThreadId);
                Assert.Equal("Fixture.Stopped", returned.Name);
                Assert.Equal("Fixture.cs", returned.SourcePath);
                Assert.Equal(44, returned.Line);
                var store = GetObjectValueStore(facade);
                Assert.Same(frame, store.GetFrame(returned.Id));
            }
        }

        [Fact]
        public async Task StackTraceCommitPreventsStaleFramePollutionWhenStopArrivesBeforeCommitLock()
        {
            using (var facade = new SoftDebuggerSessionFacade())
            {
                var session = SetSessionOptions(facade);
                var staleFrame = CreateManagedFrame("Fixture.Stale", "Fixture.cs", 50);
                var freshFrame = CreateManagedFrame("Fixture.Fresh", "Fixture.cs", 60);
                var staleBacktrace = AttachBacktrace(
                    new StaticBacktrace(new[] { staleFrame }),
                    session);
                var freshBacktrace = AttachBacktrace(
                    new StaticBacktrace(new[] { freshFrame }),
                    session);

                using (var readyForStop = new ManualResetEventSlim(false))
                using (var stopCompleted = new ManualResetEventSlim(false))
                {
                    var stopTask = Task.Run(() =>
                    {
                        try
                        {
                            Assert.True(readyForStop.Wait(TimeSpan.FromSeconds(5)));
                            InvokeHandleStopped(
                                facade,
                                new TargetEventArgs(TargetEventType.TargetStopped),
                                BackendStopReason.Step);
                        }
                        finally
                        {
                            stopCompleted.Set();
                        }
                    });

                    try
                    {
                        var staleResult = facade.GetStackTraceCore(
                            42,
                            0,
                            20,
                            5000,
                            CancellationToken.None,
                            () => true,
                            () => new object(),
                            _ => staleBacktrace,
                            beforeCommit: () =>
                            {
                                readyForStop.Set();
                                Assert.True(
                                    stopCompleted.Wait(TimeSpan.FromSeconds(5)));
                            });

                        await AwaitWithTimeoutAsync(
                            stopTask,
                            TimeSpan.FromSeconds(5));
                        Assert.Empty(staleResult);

                        var store = GetObjectValueStore(facade);
                        Assert.Throws<InvalidOperationException>(
                            () => store.GetFrame(1));

                        var freshResult = facade.GetStackTraceCore(
                            42,
                            0,
                            20,
                            5000,
                            CancellationToken.None,
                            () => true,
                            () => new object(),
                            _ => freshBacktrace);

                        var returned = Assert.Single(freshResult);
                        Assert.Equal("Fixture.Fresh", returned.Name);
                        Assert.Same(freshFrame, store.GetFrame(returned.Id));
                    }
                    finally
                    {
                        readyForStop.Set();
                        if (!stopTask.IsCompleted)
                        {
                            await Task.WhenAny(
                                stopTask,
                                Task.Delay(TimeSpan.FromSeconds(5)));
                        }
                    }
                }
            }
        }

        [Fact]
        public async Task StopTransitionInvalidatesAlreadyReturnedFrameHandles()
        {
            using (var facade = new SoftDebuggerSessionFacade())
            {
                var session = SetSessionOptions(facade);
                var frame = CreateManagedFrame("Fixture.Committed", "Fixture.cs", 72);
                var backtrace = AttachBacktrace(
                    new StaticBacktrace(new[] { frame }),
                    session);

                var committed = facade.GetStackTraceCore(
                    42,
                    0,
                    20,
                    5000,
                    CancellationToken.None,
                    () => true,
                    () => new object(),
                    _ => backtrace);

                var returned = Assert.Single(committed);
                var store = GetObjectValueStore(facade);
                Assert.Same(frame, store.GetFrame(returned.Id));

                using (var transitionDone = new ManualResetEventSlim(false))
                {
                    var transitionTask = Task.Run(() =>
                    {
                        try
                        {
                            InvokeHandleStopped(
                                facade,
                                new TargetEventArgs(TargetEventType.TargetStopped),
                                BackendStopReason.Step);
                        }
                        finally
                        {
                            transitionDone.Set();
                        }
                    });

                    try
                    {
                        Assert.True(
                            transitionDone.Wait(TimeSpan.FromSeconds(5)));
                        await AwaitWithTimeoutAsync(
                            transitionTask,
                            TimeSpan.FromSeconds(5));
                    }
                    finally
                    {
                        if (!transitionTask.IsCompleted)
                        {
                            await Task.WhenAny(
                                transitionTask,
                                Task.Delay(TimeSpan.FromSeconds(5)));
                        }
                    }
                }

                Assert.Throws<InvalidOperationException>(
                    () => store.GetFrame(returned.Id));
            }
        }

        [Fact]
        public async Task ConcurrentCommitAndStopTransitionNeverLeaveStaleFramesInStore()
        {
            using (var facade = new SoftDebuggerSessionFacade())
            {
                var session = SetSessionOptions(facade);
                var frame = CreateManagedFrame("Fixture.Racing", "Fixture.cs", 84);
                var backtrace = AttachBacktrace(
                    new StaticBacktrace(new[] { frame }),
                    session);
                var frameStateLock = GetFrameStateLock(facade);

                using (var commitReady = new ManualResetEventSlim(false))
                using (var stopReady = new ManualResetEventSlim(false))
                using (var releaseGate = new ManualResetEventSlim(false))
                {
                    Task<IReadOnlyList<BackendStackFrame>>? commitTask = null;
                    Task? stopTask = null;

                    try
                    {
                        Monitor.Enter(frameStateLock);
                        try
                        {
                            commitTask = Task.Run(() => facade.GetStackTraceCore(
                                42,
                                0,
                                20,
                                5000,
                                CancellationToken.None,
                                () => true,
                                () => new object(),
                                _ => backtrace,
                                beforeCommit: () =>
                                {
                                    commitReady.Set();
                                    Assert.True(
                                        releaseGate.Wait(TimeSpan.FromSeconds(5)));
                                }));

                            stopTask = Task.Run(() =>
                            {
                                stopReady.Set();
                                Assert.True(
                                    releaseGate.Wait(TimeSpan.FromSeconds(5)));
                                InvokeHandleStopped(
                                    facade,
                                    new TargetEventArgs(TargetEventType.TargetStopped),
                                    BackendStopReason.Step);
                            });

                            Assert.True(
                                commitReady.Wait(TimeSpan.FromSeconds(5)));
                            Assert.True(
                                stopReady.Wait(TimeSpan.FromSeconds(5)));
                            releaseGate.Set();
                        }
                        finally
                        {
                            releaseGate.Set();
                            Monitor.Exit(frameStateLock);
                        }

                        await AwaitWithTimeoutAsync(
                            Task.WhenAll(commitTask, stopTask),
                            TimeSpan.FromSeconds(5));

                        var store = GetObjectValueStore(facade);
                        var returnedFrames = await commitTask;
                        if (returnedFrames.Count == 0)
                        {
                            Assert.Throws<InvalidOperationException>(
                                () => store.GetFrame(1));
                        }
                        else
                        {
                            foreach (var returned in returnedFrames)
                            {
                                Assert.Throws<InvalidOperationException>(
                                    () => store.GetFrame(returned.Id));
                            }
                        }
                    }
                    finally
                    {
                        releaseGate.Set();
                        var pending = new List<Task>();
                        if (commitTask != null && !commitTask.IsCompleted)
                            pending.Add(commitTask);
                        if (stopTask != null && !stopTask.IsCompleted)
                            pending.Add(stopTask);
                        if (pending.Count > 0)
                        {
                            await Task.WhenAny(
                                Task.WhenAll(pending),
                                Task.Delay(TimeSpan.FromSeconds(5)));
                        }
                    }
                }
            }
        }

        private static async Task AwaitWithTimeoutAsync(
            Task task,
            TimeSpan timeout)
        {
            using (var timeoutCts = new CancellationTokenSource())
            {
                var completed = await Task.WhenAny(
                    task,
                    Task.Delay(timeout, timeoutCts.Token));
                Assert.Same(task, completed);
                timeoutCts.Cancel();
                await task;
            }
        }

        private static void AssertEmptyWithoutAcquiringSessionLock(
            SoftDebuggerSessionFacade facade,
            DebuggerSession session)
        {
            var slock = typeof(DebuggerSession)
                .GetField(
                    "slock",
                    BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(session)!;
            using (var acquired = new ManualResetEventSlim(false))
            using (var release = new ManualResetEventSlim(false))
            {
                var holder = new Thread(() =>
                {
                    Monitor.Enter(slock);
                    try
                    {
                        acquired.Set();
                        release.Wait(TimeSpan.FromSeconds(5));
                    }
                    finally
                    {
                        Monitor.Exit(slock);
                    }
                })
                {
                    IsBackground = true,
                };
                holder.Start();
                try
                {
                    Assert.True(acquired.Wait(TimeSpan.FromSeconds(2)));
                    var stopwatch = Stopwatch.StartNew();

                    var frames = facade.GetStackTrace(
                        42,
                        0,
                        20,
                        5000,
                        CancellationToken.None);

                    stopwatch.Stop();
                    Assert.Empty(frames);
                    Assert.True(
                        stopwatch.Elapsed < TimeSpan.FromMilliseconds(500),
                        $"GetStackTrace blocked for {stopwatch.Elapsed}.");
                }
                finally
                {
                    release.Set();
                    holder.Join(TimeSpan.FromSeconds(2));
                }
            }
        }

        private static DebuggerSession GetSession(
            SoftDebuggerSessionFacade facade) =>
            (DebuggerSession)typeof(SoftDebuggerSessionFacade)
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

        private static object GetFrameStateLock(
            SoftDebuggerSessionFacade facade) =>
            typeof(SoftDebuggerSessionFacade)
                .GetField(
                    "frameStateLock",
                    BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(facade)!;

        private static void SetSessionProperty(
            DebuggerSession session,
            string propertyName,
            object value) =>
            typeof(DebuggerSession)
                .GetProperty(
                    propertyName,
                    BindingFlags.Instance |
                    BindingFlags.Public |
                    BindingFlags.NonPublic)!
                .SetValue(session, value);

        private static void SetStepIntoTargetInFlight(
            SoftDebuggerSessionFacade facade,
            int value) =>
            typeof(SoftDebuggerSessionFacade)
                .GetField(
                    "stepIntoTargetInFlight",
                    BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(facade, value);

        private static int GetStepIntoTargetInFlight(
            SoftDebuggerSessionFacade facade) =>
            (int)typeof(SoftDebuggerSessionFacade)
                .GetField(
                    "stepIntoTargetInFlight",
                    BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(facade)!;

        private static long RegisterDummyStepInTarget(
            SoftDebuggerSessionFacade facade)
        {
            var ctor = typeof(SoftStepInTarget)
                .GetConstructors(
                    BindingFlags.Instance | BindingFlags.NonPublic)[0];
            var target = (SoftStepInTarget)ctor.Invoke(
                new object?[] { "Fixture.StepTarget()", null });
            var register = typeof(SoftDebuggerSessionFacade)
                .GetMethod(
                    "RegisterStepInTarget",
                    BindingFlags.Instance | BindingFlags.NonPublic)!;
            var registered = (BackendStepInTarget)register.Invoke(
                facade,
                new object[] { target })!;
            return registered.Id;
        }

        private static void InvokeHandleStopped(
            SoftDebuggerSessionFacade facade,
            TargetEventArgs arguments,
            BackendStopReason reason) =>
            typeof(SoftDebuggerSessionFacade)
                .GetMethod(
                    "HandleStopped",
                    BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(facade, new object[] { arguments, reason });

        private static void InvokeSessionEvent(
            DebuggerSession session,
            string eventFieldName,
            TargetEventArgs arguments)
        {
            var handler = (Delegate?)typeof(DebuggerSession)
                .GetField(
                    eventFieldName,
                    BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(session);
            handler?.DynamicInvoke(session, arguments);
        }

        private static DebugStackFrame CreateManagedFrame(
            string methodName,
            string fileName,
            int line) =>
            new DebugStackFrame(
                1,
                string.Empty,
                new SourceLocation(
                    methodName,
                    fileName,
                    line,
                    1,
                    line,
                    1),
                "C#",
                false,
                true,
                string.Empty,
                "Fixture");

        private static Backtrace AttachBacktrace(
            IBacktrace implementation,
            DebuggerSession session)
        {
            var managed = new Backtrace(implementation);
            typeof(Backtrace).GetMethod(
                    "Attach",
                    BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(managed, new object[] { session });
            return managed;
        }

        private static DebuggerSession SetSessionOptions(
            SoftDebuggerSessionFacade facade)
        {
            var session = (DebuggerSession)typeof(
                    SoftDebuggerSessionFacade)
                .GetField(
                    "session",
                    BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(facade)!;
            typeof(DebuggerSession).GetField(
                    "options",
                    BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(
                    session,
                    new DebuggerSessionOptions
                    {
                        EvaluationOptions = EvaluationOptions.DefaultOptions,
                    });
            return session;
        }

        private sealed class EvaluatingBacktrace : IBacktrace
        {
            private readonly ObjectValue evaluating =
                ObjectValue.CreateEvaluating(
                    new IdleUpdater(),
                    new ObjectPath("pending"),
                    ObjectValueFlags.Field);

            public int ObservedEvaluationTimeout { get; private set; }
            public int ObservedMemberTimeout { get; private set; }
            public int FrameCount => 1;

            public DebugStackFrame[] GetStackFrames(
                int firstIndex,
                int lastIndex) => Array.Empty<DebugStackFrame>();

            public ObjectValue[] GetLocalVariables(
                int frameIndex,
                EvaluationOptions options)
            {
                ObservedEvaluationTimeout = options.EvaluationTimeout;
                ObservedMemberTimeout = options.MemberEvaluationTimeout;
                return new[] { evaluating };
            }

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

        private sealed class ExceptionBacktrace : IBacktrace
        {
            private readonly DebugStackFrame frame;
            private readonly ExceptionInfo exception;

            public ExceptionBacktrace(string typeName, string message)
            {
                frame = new DebugStackFrame(
                    1,
                    string.Empty,
                    new SourceLocation(
                        "Fixture.Method",
                        "Fixture.cs",
                        12,
                        1,
                        12,
                        1),
                    "C#",
                    false,
                    true,
                    string.Empty,
                    "Fixture");
                var messageValue = ObjectValue.CreatePrimitive(
                    null,
                    new ObjectPath("Message"),
                    "System.String",
                    new EvaluationResult(message),
                    ObjectValueFlags.Property);
                exception = new ExceptionInfo(
                    ObjectValue.CreateObject(
                        null,
                        new ObjectPath("$exception"),
                        typeName,
                        "{" + typeName + "}",
                        ObjectValueFlags.Variable,
                        new[] { messageValue }));
            }

            public int FrameCount => 1;
            public int GetExceptionCallCount { get; private set; }

            public DebugStackFrame[] GetStackFrames(
                int firstIndex,
                int lastIndex) => new[] { frame };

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
                EvaluationOptions options)
            {
                GetExceptionCallCount++;
                return exception;
            }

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

        private sealed class IdleUpdater : IObjectValueUpdater
        {
            public void RegisterUpdateCallbacks(UpdateCallback[] callbacks)
            {
            }
        }

        private class StaticBacktrace : IBacktrace
        {
            private readonly DebugStackFrame[] frames;

            public StaticBacktrace(DebugStackFrame[] frames)
            {
                this.frames = frames;
            }

            public int FrameCount => frames.Length;

            public virtual DebugStackFrame[] GetStackFrames(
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

        private sealed class CallbackBacktrace : StaticBacktrace
        {
            private readonly DebugStackFrame[] allFrames;
            private readonly Action onSecondChunk;

            public CallbackBacktrace(
                DebugStackFrame[] frames,
                Action onSecondChunk)
                : base(frames)
            {
                allFrames = frames;
                this.onSecondChunk = onSecondChunk;
            }

            public override DebugStackFrame[] GetStackFrames(
                int firstIndex,
                int lastIndex)
            {
                if (firstIndex == 0)
                    return new[] { allFrames[0] };
                onSecondChunk();
                var remaining = new DebugStackFrame[allFrames.Length - firstIndex];
                Array.Copy(
                    allFrames,
                    firstIndex,
                    remaining,
                    0,
                    remaining.Length);
                return remaining;
            }
        }
    }
}
