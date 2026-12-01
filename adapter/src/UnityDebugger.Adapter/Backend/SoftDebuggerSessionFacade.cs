using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Mono.Debugger.Soft;
using Mono.Debugging.Client;
using Mono.Debugging.Evaluation;
using Mono.Debugging.Soft;

namespace UnityDebugger.Adapter.Backend
{
    internal sealed class SoftDebuggerSessionFacade :
        ISoftDebuggerSessionFacade
    {
        private readonly UnitySoftDebuggerSession session;
        private readonly object breakpointLock = new object();
        private readonly Dictionary<long, BreakEvent> breakpoints =
            new Dictionary<long, BreakEvent>();
        private readonly Dictionary<BreakEvent, long> breakpointIds =
            new Dictionary<BreakEvent, long>();
        private readonly object evaluationResolverLock = new object();
        private readonly object controlTargetLock = new object();
        private readonly object frameStateLock = new object();
        private readonly Dictionary<long, SoftStepInTarget> stepInTargets =
            new Dictionary<long, SoftStepInTarget>();
        private readonly Dictionary<long, SoftGotoTarget> gotoTargets =
            new Dictionary<long, SoftGotoTarget>();
        private readonly MonoObjectValueStore objectValues =
            new MonoObjectValueStore();
        private long nextBreakpointId = 1;
        private long nextControlTargetId = 1;
        private ExceptionBreakMode exceptionMode;
        private BackendStopReason? expectedStopReason;
        private int stepIntoTargetInFlight;
        private long stopEpoch;
        private int faulted;
        private int faultedOutcome =
            (int)ForceDisconnectOutcome.AlreadyDisconnected;
        private int inFlightUnityInvokes;
        private int detachCompleted;
        private int disposed;

        public SoftDebuggerSessionFacade()
        {
            session = new UnitySoftDebuggerSession();
            session.TargetReady += (_, __) =>
            {
                if (IsFaulted)
                    return;
                TargetReady?.Invoke(this, EventArgs.Empty);
            };
            session.TargetStarted += (_, __) =>
            {
                var epoch = MarkExecutionTransition(
                    resetStepIntoTarget: true,
                    clearFrames: true);
                session.BindActiveEnqueueEpoch(epoch);
                if (IsFaulted)
                    return;
                TargetStarted?.Invoke(this, EventArgs.Empty);
            };
            session.Resumed += context => HandleSessionResumed(context);
            session.TargetExited += (_, __) =>
            {
                MarkExecutionTransition(
                    resetStepIntoTarget: true,
                    clearFrames: true);
                if (IsFaulted)
                    return;
                TargetExited?.Invoke(this, EventArgs.Empty);
            };
            session.TargetStopped += (_, arguments) =>
            {
                if (IsFaulted)
                    return;
                HandleStopped(
                    arguments,
                    expectedStopReason ?? BackendStopReason.Pause);
            };
            session.TargetInterrupted += (_, arguments) =>
            {
                if (IsFaulted)
                    return;
                HandleStopped(arguments, BackendStopReason.Pause);
            };
            session.TargetHitBreakpoint += (_, arguments) =>
            {
                if (IsFaulted)
                    return;
                HandleStopped(arguments, BackendStopReason.Breakpoint);
            };
            session.TargetExceptionThrown += (_, arguments) =>
            {
                if (IsFaulted)
                    return;
                HandleExceptionEvent(arguments);
            };
            session.TargetUnhandledException += (_, arguments) =>
            {
                if (IsFaulted)
                    return;
                HandleExceptionEvent(arguments);
            };
            session.TargetThreadStarted += (_, arguments) =>
            {
                if (IsFaulted)
                    return;
                RaiseThread(arguments, true);
            };
            session.TargetThreadStopped += (_, arguments) =>
            {
                if (IsFaulted)
                    return;
                RaiseThread(arguments, false);
            };
            session.AssemblyLoaded += (_, arguments) =>
            {
                if (IsFaulted)
                    return;
                RaiseAssembly(arguments);
            };
            session.AssemblyUnloaded += (_, __) =>
            {
                if (IsFaulted)
                    return;
                AssemblyUnloaded?.Invoke(this, EventArgs.Empty);
            };
            session.Breakpoints.BreakEventStatusChanged +=
                OnBreakEventStatusChanged;
            session.OutputWriter = (isError, value) =>
            {
                if (IsFaulted)
                    return;
                Output?.Invoke(
                    this,
                    new BackendOutputEventArgs(
                        isError ? "stderr" : "stdout",
                        value));
            };
            session.LogWriter = (_, value) =>
            {
                if (IsFaulted)
                    return;
                Output?.Invoke(
                    this,
                    new BackendOutputEventArgs("console", value));
            };
        }

        public event EventHandler? TargetReady;
        public event EventHandler? TargetStarted;
        public event EventHandler? TargetExited;
        public event EventHandler<BackendStoppedEventArgs>? TargetStopped;
        public event EventHandler<BackendContinuedEventArgs>? TargetContinued;
        public event EventHandler<BackendThreadEventArgs>? ThreadChanged;
        public event EventHandler<BackendModuleChangedEventArgs>?
            ModuleChanged;
        public event EventHandler<BackendBreakpointChangedEventArgs>?
            BreakpointChanged;
        public event EventHandler<BackendOutputEventArgs>? Output;
        public event EventHandler? AssemblyUnloaded;
        public event EventHandler? AssemblyLoaded;

        public bool IsRunning =>
            session.IsRunning ||
            Volatile.Read(ref stepIntoTargetInFlight) != 0;
        public bool HasExited => session.HasExited;
        public bool IsFaulted =>
            Volatile.Read(ref faulted) != 0 || session.IsFaulted;
        public long CurrentExecutionEpoch => Volatile.Read(ref stopEpoch);
        private bool IsDisposed => Volatile.Read(ref disposed) != 0;
        private bool IsDetached => Volatile.Read(ref detachCompleted) != 0;

        public async Task ConnectAsync(
            IPAddress address,
            int port,
            int maxConnectionAttempts,
            int connectionAttemptIntervalMilliseconds,
            CancellationToken cancellationToken)
        {
            ThrowIfDisposed();
            if (IsFaulted)
            {
                throw new InvalidOperationException(
                    "Cannot reuse a faulted debugger session facade.");
            }
            MarkExecutionTransition(resetStepIntoTarget: true);
            var completion = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            EventHandler<TargetEventArgs>? readyHandler = null;
            EventHandler<TargetEventArgs>? exitHandler = null;
            readyHandler = (_, __) => completion.TrySetResult(true);
            exitHandler = (_, __) => completion.TrySetException(
                new InvalidOperationException(
                    "Editor exited before debugger attach completed."));
            session.TargetReady += readyHandler;
            session.TargetExited += exitHandler;
            session.ExceptionHandler = exception =>
            {
                completion.TrySetException(exception);
                return true;
            };

            using (cancellationToken.Register(
                () => completion.TrySetCanceled()))
            {
                try
                {
                    var connectArgs = new SoftDebuggerConnectArgs(
                        string.Empty,
                        address,
                        port)
                    {
                        MaxConnectionAttempts = maxConnectionAttempts,
                        TimeBetweenConnectionAttempts =
                            connectionAttemptIntervalMilliseconds,
                    };
                    var options = CreateReferenceSessionOptions();
                    session.SetOutputOptions(new OutputOptions());
                    session.Run(
                        new SoftDebuggerStartInfo(connectArgs),
                        options);
                    await completion.Task.ConfigureAwait(false);
                }
                finally
                {
                    session.TargetReady -= readyHandler;
                    session.TargetExited -= exitHandler;
                    session.ExceptionHandler = null;
                }
            }
        }

        public void Detach()
        {
            if (Interlocked.Exchange(ref detachCompleted, 1) != 0)
                return;
            session.Breakpoints.BreakEventStatusChanged -=
                OnBreakEventStatusChanged;
            MarkExecutionTransition(
                resetStepIntoTarget: true,
                clearFrames: true);
            if (IsFaulted)
            {
                // Never call session.Continue() or session.Detach() on a
                // faulted session because both acquire DebuggerSession.slock.
                var outcome =
                    (ForceDisconnectOutcome)Volatile.Read(ref faultedOutcome);
                var cleanupTimeout =
                    outcome == ForceDisconnectOutcome.Succeeded ||
                    outcome == ForceDisconnectOutcome.AlreadyDisconnected
                        ? InspectionTimeoutBudget
                            .MaxFaultedCleanupTimeoutMilliseconds
                        : 0;
                session.TryDisposeBounded(cleanupTimeout);
                return;
            }
            try
            {
                if (session.IsConnected)
                {
                    if (!session.IsRunning && !session.HasExited)
                    {
                        session.ContinueWithContext(
                            new ResumeContext(
                                ResumeOrigin.InternalDetach,
                                0,
                                0));
                    }
                    session.Detach();
                }
            }
            finally
            {
                session.Dispose();
            }
        }

        public void Continue(long threadId = 0)
        {
            ThrowIfDisposedOrFaulted("continue");
            expectedStopReason = null;
            session.ContinueWithContext(
                new ResumeContext(
                    ResumeOrigin.UserControl,
                    threadId,
                    0));
        }

        public void Pause()
        {
            ThrowIfDisposedOrFaulted("pause");
            expectedStopReason = BackendStopReason.Pause;
            session.Stop();
        }

        public void StepIn(long threadId, long? targetId)
        {
            ThrowIfDisposedOrFaulted("stepIn");
            expectedStopReason = BackendStopReason.Step;
            if (targetId.HasValue)
            {
                SoftStepInTarget target;
                lock (controlTargetLock)
                {
                    if (!stepInTargets.TryGetValue(
                        targetId.Value,
                        out target))
                    {
                        throw new DebuggerBackendException(
                            "The requested step target is unavailable.");
                    }
                }
                // SoftDebuggerSession.StepIntoTarget resumes the VM directly
                // without calling DebuggerSession.OnRunning(), leaving
                // session.IsRunning false until the next stop event. Mark it
                // in-flight before resuming so a fast stop clears the flag
                // rather than being overwritten after return.
                long epoch;
                lock (frameStateLock)
                {
                    Interlocked.Exchange(ref stepIntoTargetInFlight, 1);
                    epoch = Interlocked.Increment(ref stopEpoch);
                }
                try
                {
                    session.StepIntoTargetWithContext(
                        threadId,
                        target,
                        new ResumeContext(
                            ResumeOrigin.UserControl,
                            threadId,
                            epoch));
                }
                catch
                {
                    lock (frameStateLock)
                    {
                        Interlocked.Exchange(ref stepIntoTargetInFlight, 0);
                    }
                    throw;
                }
                return;
            }
            session.StepLineWithContext(
                new ResumeContext(
                    ResumeOrigin.UserControl,
                    threadId,
                    0));
        }

        public void StepOver(long threadId = 0)
        {
            ThrowIfDisposedOrFaulted("next");
            expectedStopReason = BackendStopReason.Step;
            session.NextLineWithContext(
                new ResumeContext(
                    ResumeOrigin.UserControl,
                    threadId,
                    0));
        }

        public void StepOut(long threadId = 0)
        {
            ThrowIfDisposedOrFaulted("stepOut");
            expectedStopReason = BackendStopReason.Step;
            session.FinishWithContext(
                new ResumeContext(
                    ResumeOrigin.UserControl,
                    threadId,
                    0));
        }

        public void ConfigureExceptions(ExceptionBreakMode mode)
        {
            ThrowIfDisposedOrFaulted("setExceptionBreakpoints");
            exceptionMode = mode;
        }

        public IReadOnlyList<BackendThread> GetThreads()
        {
            ThrowIfDisposedOrFaulted("threads");
            var budget = InspectionTimeoutBudget.CreateForThreads();
            return RunBoundedInspectionCore(
                "threads",
                budget,
                CancellationToken.None,
                () => session.GetProcesses()
                    .SelectMany(process => process.GetThreads())
                    .Select(thread => new BackendThread(
                        thread.Id,
                        thread.Name ?? string.Empty))
                    .ToArray());
        }

        public IReadOnlyList<BackendStackFrame> GetStackTrace(
            long threadId,
            int startFrame,
            int levels,
            int timeoutMilliseconds,
            CancellationToken cancellationToken)
        {
            ThrowIfDisposedOrFaulted("stackTrace");
            return GetStackTraceCore(
                threadId,
                startFrame,
                levels,
                timeoutMilliseconds,
                cancellationToken,
                CanInspectStackTrace,
                () => session.GetProcesses()
                    .SelectMany(process => process.GetThreads())
                    .FirstOrDefault(item => item.Id == threadId),
                thread => thread.Backtrace);
        }

        internal IReadOnlyList<BackendStackFrame> GetStackTraceCore<TThread>(
            long threadId,
            int startFrame,
            int levels,
            int timeoutMilliseconds,
            CancellationToken cancellationToken,
            Func<bool> canInspect,
            Func<TThread?> resolveThread,
            Func<TThread, Backtrace?> walkBacktrace,
            Action? beforeCommit = null,
            Func<int, ForceDisconnectOutcome>? forceDisconnectOverride = null,
            Action<int>? disposeOverride = null)
            where TThread : class
        {
            ThrowIfDisposedOrFaulted("stackTrace");
            var epochBeforeQuery = Volatile.Read(ref stopEpoch);
            if (!canInspect())
                return Array.Empty<BackendStackFrame>();

            var budget = InspectionTimeoutBudget.CreateForInspection(
                timeoutMilliseconds);

            try
            {
                // Pre-lookup (`GetProcesses`/`GetThreads`), `thread.Backtrace`,
                // and frame materialization (`GetFrame`/`SourceLocation`) can
                // each block inside Mono SDB. Run the entire walk under a
                // single worker and timeout budget so an unrecoverable hang
                // cannot stall the single-threaded DAP loop.
                var collectTask = Task.Run(() => CollectStackFrames(
                    startFrame,
                    levels,
                    epochBeforeQuery,
                    canInspect,
                    resolveThread,
                    walkBacktrace));
                var waitMilliseconds = budget.RemainingOperationMilliseconds;
                if (
                    waitMilliseconds <= 0 ||
                    !collectTask.Wait(waitMilliseconds, cancellationToken))
                {
                    UnitySoftDebuggerSession.ObserveLateFault(collectTask);
                    throw EnterFaulted(
                        "stackTrace",
                        budget,
                        forceDisconnectOverride,
                        disposeOverride);
                }

                var collected = collectTask.Result;
                if (collected == null || collected.Count == 0)
                    return Array.Empty<BackendStackFrame>();

                if (!IsSameStopSnapshot(epochBeforeQuery, canInspect))
                    return Array.Empty<BackendStackFrame>();

                beforeCommit?.Invoke();

                // Lock order: frameStateLock -> storeLock (MonoObjectValueStore).
                // Never perform SDB/Mono queries or raise external events while
                // holding frameStateLock.
                lock (frameStateLock)
                {
                    if (
                        IsFaulted ||
                        !IsSameStopSnapshot(epochBeforeQuery, canInspect))
                    {
                        return Array.Empty<BackendStackFrame>();
                    }

                    var result = new List<BackendStackFrame>(collected.Count);
                    foreach (var entry in collected)
                    {
                        result.Add(new BackendStackFrame(
                            RegisterFrame(entry.Frame),
                            threadId,
                            entry.MethodName,
                            entry.FileName,
                            entry.Line,
                            entry.Column));
                    }
                    return result;
                }
            }
            catch (BackendFaultedException)
            {
                throw;
            }
            catch (AggregateException exception)
            {
                var flattened = exception.Flatten();
                var inner = flattened.InnerExceptions.Count == 1
                    ? flattened.InnerExceptions[0]
                    : exception.InnerException ?? exception;
                if (inner is BackendFaultedException)
                    ExceptionDispatchInfo.Capture(inner).Throw();
                if (inner is OperationCanceledException)
                    ExceptionDispatchInfo.Capture(inner).Throw();
                if (IsRunningTransitionException(
                    inner,
                    epochBeforeQuery,
                    canInspect))
                {
                    return Array.Empty<BackendStackFrame>();
                }
                ExceptionDispatchInfo.Capture(inner).Throw();
                throw;
            }
            catch (Exception exception)
                when (IsRunningTransitionException(
                    exception,
                    epochBeforeQuery,
                    canInspect))
            {
                return Array.Empty<BackendStackFrame>();
            }
        }

        private List<CollectedStackFrame>? CollectStackFrames<TThread>(
            int startFrame,
            int levels,
            long epochBeforeQuery,
            Func<bool> canInspect,
            Func<TThread?> resolveThread,
            Func<TThread, Backtrace?> walkBacktrace)
            where TThread : class
        {
            var thread = resolveThread();
            if (IsFaulted || !IsSameStopSnapshot(epochBeforeQuery, canInspect))
                return null;
            if (thread == null)
            {
                throw new InvalidOperationException(
                    "The requested debugger thread is unavailable.");
            }

            var backtrace = walkBacktrace(thread);
            if (IsFaulted || !IsSameStopSnapshot(epochBeforeQuery, canInspect))
                return null;

            if (backtrace == null || startFrame >= backtrace.FrameCount)
                return null;
            var first = Math.Max(0, startFrame);
            var count = Math.Min(
                Math.Max(0, levels),
                backtrace.FrameCount - first);
            var collected = new List<CollectedStackFrame>(count);
            for (var index = first; index < first + count; index++)
            {
                if (
                    IsFaulted ||
                    !IsSameStopSnapshot(epochBeforeQuery, canInspect))
                {
                    return null;
                }
                var frame = backtrace.GetFrame(index);
                if (frame == null)
                    continue;
                var location = frame.SourceLocation;
                collected.Add(new CollectedStackFrame(
                    frame,
                    location?.MethodName ?? "Managed frame",
                    location?.FileName ?? string.Empty,
                    Math.Max(0, location?.Line ?? 0),
                    Math.Max(1, location?.Column ?? 1)));
            }
            return collected;
        }

        public IReadOnlyList<BackendScope> GetScopes(
            long frameId,
            int timeoutMilliseconds,
            CancellationToken cancellationToken)
        {
            ThrowIfDisposedOrFaulted("scopes");
            var frame = objectValues.GetFrame(frameId);
            var budget = InspectionTimeoutBudget.CreateForEvaluation(
                timeoutMilliseconds);
            return RunBoundedEvaluationCore(
                "scopes",
                budget,
                cancellationToken,
                (activeBudget, token) =>
                {
                    var options = CreateReferenceVariableOptions(
                        session.EvaluationOptions,
                        activeBudget.OperationTimeoutMilliseconds);
                    var thisReference = frame.GetThisReference(options);
                    var localVariables = frame.GetLocalVariables(options);
                    var parameters = frame.GetParameters(options);
                    var isUnityMainThread = false;
                    ObjectValue? activeScene = null;
                    ObjectValue? thisGameObject = null;
                    TryGetUnityFrameValues(
                        frame,
                        options,
                        activeBudget,
                        token,
                        out isUnityMainThread,
                        out activeScene,
                        out thisGameObject);
                    if (activeScene != null)
                        frame.ConnectObjectValue(activeScene);
                    if (thisGameObject != null)
                        frame.ConnectObjectValue(thisGameObject);
                    var values = ComposeFrameLocals(
                        isUnityMainThread,
                        activeScene,
                        thisReference,
                        thisGameObject,
                        localVariables,
                        parameters);
                    return ObjectValue.CreateObject(
                        null,
                        new ObjectPath("Locals"),
                        string.Empty,
                        string.Empty,
                        ObjectValueFlags.Group | ObjectValueFlags.ReadOnly,
                        values.ToArray());
                },
                locals =>
                {
                    var mapped = objectValues.Map(locals);
                    return (IReadOnlyList<BackendScope>)new[]
                    {
                        new BackendScope(
                            "Locals",
                            mapped.VariablesReference,
                            false),
                    };
                });
        }

        internal static ObjectValue[] ComposeFrameLocals(
            bool isUnityMainThread,
            ObjectValue? activeScene,
            ObjectValue? thisReference,
            ObjectValue? thisGameObject,
            IReadOnlyList<ObjectValue> localVariables,
            IReadOnlyList<ObjectValue> parameters)
        {
            var values = new List<ObjectValue>();
            if (isUnityMainThread && activeScene != null)
            {
                activeScene.Name = "Active scene";
                values.Add(activeScene);
            }
            if (thisReference != null)
            {
                thisReference.Name = "this";
                values.Add(thisReference);
            }
            if (isUnityMainThread && thisGameObject != null)
            {
                thisGameObject.Name = "this.gameObject";
                values.Add(thisGameObject);
            }
            values.AddRange(localVariables);
            values.AddRange(parameters);
            return values.ToArray();
        }

        internal static DebuggerSessionOptions CreateReferenceSessionOptions()
        {
            return new DebuggerSessionOptions
            {
                EvaluationOptions = EvaluationOptions.DefaultOptions,
                ProjectAssembliesOnly = true,
            };
        }

        internal static EvaluationOptions CreateReferenceVariableOptions(
            EvaluationOptions sessionOptions)
            => CreateReferenceVariableOptions(
                sessionOptions,
                sessionOptions.EvaluationTimeout);

        internal static EvaluationOptions CreateReferenceVariableOptions(
            EvaluationOptions sessionOptions,
            int timeoutMilliseconds)
        {
            if (sessionOptions == null)
                throw new ArgumentNullException(nameof(sessionOptions));
            var options = sessionOptions.Clone();
            options.FlattenHierarchy = false;
            options.GroupPrivateMembers = false;
            options.EvaluationTimeout = timeoutMilliseconds;
            options.MemberEvaluationTimeout = timeoutMilliseconds;
            return options;
        }

        public IReadOnlyList<BackendVariable> GetVariables(
            long variablesReference,
            int timeoutMilliseconds,
            CancellationToken cancellationToken)
        {
            ThrowIfDisposedOrFaulted("variables");
            var budget = InspectionTimeoutBudget.CreateForEvaluation(
                timeoutMilliseconds);
            return RunBoundedEvaluationCore(
                "variables",
                budget,
                cancellationToken,
                (activeBudget, token) => objectValues.CollectChildren(
                    variablesReference,
                    CreateReferenceVariableOptions(
                        session.EvaluationOptions,
                        activeBudget.OperationTimeoutMilliseconds),
                    token),
                children =>
                {
                    if (children.Length == 0)
                        return Array.Empty<BackendVariable>();
                    var result = new List<BackendVariable>(children.Length);
                    foreach (var child in children)
                        result.Add(objectValues.Map(child));
                    return (IReadOnlyList<BackendVariable>)result;
                });
        }

        public BackendEvaluationResult? Evaluate(
            long frameId,
            string expression,
            int timeoutMilliseconds,
            CancellationToken cancellationToken)
        {
            ThrowIfDisposedOrFaulted("evaluate");
            var frame = objectValues.GetFrame(frameId);
            var budget = InspectionTimeoutBudget.CreateForEvaluation(
                timeoutMilliseconds);
            return RunBoundedEvaluationCore(
                "evaluate",
                budget,
                cancellationToken,
                (activeBudget, token) =>
                {
                    var options = CreateRequestEvaluationOptions(
                        session.EvaluationOptions,
                        activeBudget.OperationTimeoutMilliseconds);
                    try
                    {
                        var resolvedExpression = ResolveExpression(
                            frame,
                            expression,
                            options);
                        var value = frame.GetExpressionValue(
                            resolvedExpression,
                            options);
                        MonoObjectValueStore.WaitForValue(
                            value,
                            options,
                            token);
                        ThrowIfEvaluationFailed(value);
                        return value;
                    }
                    catch (BackendFaultedException)
                    {
                        throw;
                    }
                    catch (BackendEvaluationException)
                    {
                        throw;
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception exception)
                    {
                        throw new BackendEvaluationException(
                            NormalizeEvaluationError(exception.Message),
                            exception);
                    }
                },
                value =>
                {
                    var mapped = objectValues.Map(value);
                    return new BackendEvaluationResult(
                        mapped.DisplayValue,
                        mapped.TypeName,
                        mapped.VariablesReference);
                });
        }

        internal static string? ResolveIdentifierInFrameNamespace(
            string? namespaceName,
            string identifier,
            Func<string, bool> loadedTypeExists,
            Func<string, bool> frameAssemblyTypeExists)
        {
            if (loadedTypeExists(identifier) || frameAssemblyTypeExists(identifier))
                return identifier;
            if (string.IsNullOrWhiteSpace(namespaceName))
                return null;
            var candidate = namespaceName + "." + identifier;
            return loadedTypeExists(candidate) || frameAssemblyTypeExists(candidate)
                ? candidate
                : null;
        }

        internal static string NormalizeEvaluationError(string? message)
        {
            const string unknownIdentifierPrefix = "Unknown identifier: ";
            if (message == null || message.Trim().Length == 0)
                return "Expression evaluation failed.";
            if (
                message.StartsWith(
                    unknownIdentifierPrefix,
                    StringComparison.Ordinal))
            {
                var identifier = message.Substring(
                    unknownIdentifierPrefix.Length);
                if (!string.IsNullOrWhiteSpace(identifier))
                {
                    return "The identifier `" + identifier +
                        "` is not in the scope";
                }
            }
            return message;
        }

        public BackendSetVariableResult? SetVariable(
            long variablesReference,
            string name,
            string expression,
            int timeoutMilliseconds,
            CancellationToken cancellationToken)
        {
            ThrowIfDisposedOrFaulted("setVariable");
            var budget = InspectionTimeoutBudget.CreateForEvaluation(
                timeoutMilliseconds);
            return RunBoundedEvaluationCore(
                "setVariable",
                budget,
                cancellationToken,
                (activeBudget, token) => objectValues.PerformSetVariable(
                    variablesReference,
                    name,
                    expression,
                    CreateReferenceVariableOptions(
                        session.EvaluationOptions,
                        activeBudget.OperationTimeoutMilliseconds),
                    token),
                child =>
                {
                    var mapped = objectValues.Map(child);
                    return new BackendSetVariableResult(
                        mapped.DisplayValue,
                        mapped.TypeName,
                        mapped.VariablesReference);
                });
        }

        private static EvaluationOptions CreateRequestEvaluationOptions(
            EvaluationOptions sessionOptions,
            int timeoutMilliseconds)
        {
            if (sessionOptions == null)
                throw new ArgumentNullException(nameof(sessionOptions));
            var options = sessionOptions.Clone();
            options.EvaluationTimeout = timeoutMilliseconds;
            options.MemberEvaluationTimeout = timeoutMilliseconds;
            return options;
        }

        public BackendBoundBreakpoint BindBreakpoint(
            LogicalBreakpoint breakpoint)
        {
            ThrowIfDisposedOrFaulted("setBreakpoints");
            var value = session.Breakpoints.Add(
                breakpoint.SourcePath,
                breakpoint.Line,
                Math.Max(1, breakpoint.Column));
            if (value == null)
            {
                return new BackendBoundBreakpoint(
                    0,
                    false,
                    breakpoint.Line,
                    "Symbols are not loaded.");
            }
            ApplyBreakpointOptions(
                value,
                breakpoint.Condition,
                breakpoint.HitCondition,
                breakpoint.LogMessage);
            return RegisterBreakpoint(value, breakpoint.Line);
        }

        public BackendBoundBreakpoint BindFunctionBreakpoint(
            LogicalFunctionBreakpoint breakpoint)
        {
            ThrowIfDisposedOrFaulted("setFunctionBreakpoints");
            var value = new FunctionBreakpoint(
                breakpoint.FunctionName,
                "C#");
            ApplyBreakpointOptions(
                value,
                breakpoint.Condition,
                breakpoint.HitCondition,
                null);
            if (!session.Breakpoints.Add(value))
            {
                return new BackendBoundBreakpoint(
                    0,
                    false,
                    0,
                    "Symbols are not loaded.");
            }
            return RegisterBreakpoint(value, 0);
        }

        public void RemoveBreakpoint(long backendBreakpointId)
        {
            BreakEvent? value;
            lock (breakpointLock)
            {
                if (!breakpoints.TryGetValue(
                    backendBreakpointId,
                    out value))
                {
                    return;
                }
                breakpoints.Remove(backendBreakpointId);
                breakpointIds.Remove(value);
            }
            if (IsFaulted || IsDisposed)
                return;
            session.Breakpoints.Remove(value);
        }

        public IReadOnlyList<BackendStepInTarget> GetStepInTargets(
            long frameId)
        {
            ThrowIfDisposedOrFaulted("stepInTargets");
            var frame = objectValues.GetFrame(frameId);
            var epochBeforeQuery = Volatile.Read(ref stopEpoch);
            var budget = InspectionTimeoutBudget.CreateForInspection(
                InspectionTimeoutBudget.DefaultInspectionTimeoutMilliseconds);
            var targets = RunBoundedInspectionCore(
                "stepInTargets",
                budget,
                CancellationToken.None,
                () => session.GetStepInTargets(frame).ToArray());
            lock (frameStateLock)
            {
                if (IsFaulted || Volatile.Read(ref stopEpoch) != epochBeforeQuery)
                    return Array.Empty<BackendStepInTarget>();
                return targets.Select(RegisterStepInTarget).ToArray();
            }
        }

        public IReadOnlyList<BackendGotoTarget> GetGotoTargets(
            string sourcePath,
            int line,
            int column)
        {
            ThrowIfDisposedOrFaulted("gotoTargets");
            if (
                !session.CanSetNextStatement ||
                string.IsNullOrEmpty(sourcePath) ||
                line < 1)
            {
                return Array.Empty<BackendGotoTarget>();
            }
            var epochBeforeQuery = Volatile.Read(ref stopEpoch);
            var budget = InspectionTimeoutBudget.CreateForInspection(
                InspectionTimeoutBudget.DefaultInspectionTimeoutMilliseconds);
            var targets = RunBoundedInspectionCore(
                "gotoTargets",
                budget,
                CancellationToken.None,
                () => session.GetGotoTargets(
                        sourcePath,
                        line,
                        Math.Max(1, column))
                    .ToArray());
            lock (frameStateLock)
            {
                if (IsFaulted || Volatile.Read(ref stopEpoch) != epochBeforeQuery)
                    return Array.Empty<BackendGotoTarget>();
                return targets
                    .Select(
                        target => new BackendGotoTarget(
                            RegisterGotoTarget(target),
                            $"line {target.Line}",
                            target.Line,
                            Math.Max(1, target.Column),
                            target.EndLine,
                            Math.Max(1, target.EndColumn)))
                    .ToArray();
            }
        }

        public void Goto(long threadId, long targetId)
        {
            ThrowIfDisposedOrFaulted("goto");
            SoftGotoTarget target;
            lock (controlTargetLock)
            {
                if (!gotoTargets.TryGetValue(targetId, out target))
                {
                    throw new DebuggerBackendException(
                        "The requested goto target is unavailable.");
                }
            }
            session.GotoWithContext(
                threadId,
                target,
                new ResumeContext(
                    ResumeOrigin.InternalGoto,
                    threadId,
                    0));
            var gotoEpoch = MarkExecutionTransition(
                resetStepIntoTarget: true,
                clearFrames: true);
            TargetStopped?.Invoke(
                this,
                new BackendStoppedEventArgs(
                    BackendStopReason.Goto,
                    threadId,
                    null,
                    epoch: gotoEpoch));
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
                return;
            session.Breakpoints.BreakEventStatusChanged -=
                OnBreakEventStatusChanged;
            MarkExecutionTransition(
                resetStepIntoTarget: true,
                clearFrames: true);
            Detach();
        }

        internal static void ApplyBreakpointOptions(
            BreakEvent value,
            string? condition,
            string? hitCondition,
            string? logMessage)
        {
            value.ConditionExpression = condition;
            if (
                int.TryParse(
                    hitCondition,
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out var hitCount) &&
                hitCount > 0)
            {
                value.HitCountMode = HitCountMode.EqualTo;
                value.HitCount = hitCount;
            }
            if (!string.IsNullOrEmpty(logMessage))
            {
                value.HitAction = HitAction.PrintExpression;
                value.TraceExpression = logMessage;
            }
            value.CommitChanges();
        }

        private BackendBoundBreakpoint RegisterBreakpoint(
            BreakEvent value,
            int line)
        {
            long id;
            lock (breakpointLock)
            {
                id = nextBreakpointId++;
                breakpoints.Add(id, value);
                breakpointIds.Add(value, id);
            }
            return ToBackendBreakpoint(id, value, line);
        }

        private BackendBoundBreakpoint ToBackendBreakpoint(
            long id,
            BreakEvent value,
            int line,
            BreakEventStatus? observedStatus = null)
        {
            var status = observedStatus ?? value.GetStatus(session);
            var verified = status == BreakEventStatus.Bound;
            return new BackendBoundBreakpoint(
                id,
                verified,
                line,
                verified
                    ? null
                    : status == BreakEventStatus.NotBound ||
                      status == BreakEventStatus.Disconnected
                        ? "Symbols are not loaded."
                        : "Breakpoint could not be bound.");
        }

        private void OnBreakEventStatusChanged(
            object? sender,
            BreakEventArgs arguments)
        {
            if (IsFaulted || IsDisposed || IsDetached)
                return;
            var value = arguments.BreakEvent;
            long id;
            lock (breakpointLock)
            {
                if (!breakpointIds.TryGetValue(value, out id))
                    return;
            }
            var line = value is Breakpoint source ? source.Line : 0;
            BreakpointChanged?.Invoke(
                this,
                new BackendBreakpointChangedEventArgs(
                    ToBackendBreakpoint(
                        id,
                        value,
                        line,
                        value.GetStatus(session))));
        }

        private void HandleStopped(
            TargetEventArgs arguments,
            BackendStopReason reason)
        {
            expectedStopReason = null;
            var stoppedEpoch = MarkExecutionTransition(
                resetStepIntoTarget: true,
                clearFrames: true);
            long? breakpointId = null;
            if (arguments.BreakEvent != null)
            {
                lock (breakpointLock)
                {
                    if (breakpointIds.TryGetValue(
                        arguments.BreakEvent,
                        out var value))
                    {
                        breakpointId = value;
                    }
                }
            }
            var exception = reason == BackendStopReason.Exception
                ? CreateExceptionInfo(arguments)
                : null;
            var description = exception == null
                ? null
                : exception.ExceptionId + ": " + exception.Description;
            TargetStopped?.Invoke(
                this,
                new BackendStoppedEventArgs(
                    reason,
                    arguments.Thread?.Id ?? 0,
                    description,
                    breakpointId,
                    exception,
                    arguments.ExceptionObjectId,
                    arguments.ExceptionRequestId,
                    arguments.ExceptionEventCount,
                    epoch: stoppedEpoch));
        }

        internal void HandleSessionResumed(
            ResumeContext context,
            Action? beforeEmit = null)
        {
            if (
                IsFaulted ||
                IsDisposed ||
                context.Origin != ResumeOrigin.UserControl)
            {
                return;
            }
            var contextEpoch = context.Epoch;
            if (
                contextEpoch <= 0 ||
                Volatile.Read(ref stopEpoch) != contextEpoch)
            {
                return;
            }
            if (!context.TryMarkEmitted())
                return;

            // Emit outside frameStateLock (A lock invariant). The epoch is
            // carried into UnityDebugSession where executionOrderLock performs
            // the atomic stopped/continued ordering check against TOCTOU races.
            beforeEmit?.Invoke();
            TargetContinued?.Invoke(
                this,
                new BackendContinuedEventArgs(
                    context.ThreadId,
                    allThreadsContinued: true,
                    epoch: contextEpoch));
        }

        private void HandleExceptionEvent(TargetEventArgs arguments)
        {
            if (ReferenceExceptionStopPolicy.ShouldStop(
                exceptionMode,
                arguments.Type))
            {
                HandleStopped(arguments, BackendStopReason.Exception);
                return;
            }
            if (!session.HasExited && !IsFaulted)
            {
                session.ContinueWithContext(
                    new ResumeContext(
                        ResumeOrigin.AutoException,
                        arguments.Thread?.Id ?? 0,
                        0));
            }
        }

        private BackendExceptionInfo CreateExceptionInfo(
            TargetEventArgs arguments)
        {
            var breakMode =
                arguments.Type == TargetEventType.UnhandledException
                    ? "unhandled"
                    : "always";
            return new BackendExceptionInfo(
                string.IsNullOrWhiteSpace(arguments.ExceptionTypeName)
                    ? "System.Exception"
                    : arguments.ExceptionTypeName,
                string.IsNullOrWhiteSpace(arguments.ExceptionMessage)
                    ? "Exception has occurred."
                    : arguments.ExceptionMessage,
                breakMode,
                null);
        }

        private void RaiseThread(TargetEventArgs arguments, bool started)
        {
            ThreadChanged?.Invoke(
                this,
                new BackendThreadEventArgs(
                    arguments.Thread?.Id ?? 0,
                    started));
        }

        private void RaiseAssembly(AssemblyEventArgs arguments)
        {
            var location = arguments.Location ?? string.Empty;
            var module = new BackendModule(
                location,
                Path.GetFileName(location),
                string.IsNullOrEmpty(location) ? null : location,
                !string.IsNullOrEmpty(location) &&
                File.Exists(Path.ChangeExtension(location, ".pdb")));
            ModuleChanged?.Invoke(
                this,
                new BackendModuleChangedEventArgs(module, true));
            AssemblyLoaded?.Invoke(this, EventArgs.Empty);
        }

        private long RegisterFrame(Mono.Debugging.Client.StackFrame frame)
            => objectValues.RegisterFrame(frame);

        private BackendStepInTarget RegisterStepInTarget(
            SoftStepInTarget target)
        {
            lock (controlTargetLock)
            {
                var id = NextControlTargetId();
                stepInTargets.Add(id, target);
                return new BackendStepInTarget(id, target.Label);
            }
        }

        private long RegisterGotoTarget(SoftGotoTarget target)
        {
            lock (controlTargetLock)
            {
                var id = NextControlTargetId();
                gotoTargets.Add(id, target);
                return id;
            }
        }

        private long NextControlTargetId()
        {
            if (nextControlTargetId == long.MaxValue)
            {
                throw new InvalidOperationException(
                    "Debugger control target handle space is exhausted.");
            }
            return nextControlTargetId++;
        }

        private bool CanInspectStackTrace() =>
            !IsDisposed &&
            !IsDetached &&
            !IsFaulted &&
            session.IsConnected &&
            !session.HasExited &&
            !IsRunning;

        internal T RunBoundedInspectionCore<T>(
            string operation,
            InspectionTimeoutBudget budget,
            CancellationToken cancellationToken,
            Func<T> work,
            Func<int, ForceDisconnectOutcome>? forceDisconnectOverride = null,
            Action<int>? disposeOverride = null)
        {
            ThrowIfDisposedOrFaulted(operation);
            var workTask = Task.Run(work);
            var waitMilliseconds = budget.RemainingOperationMilliseconds;
            try
            {
                if (
                    waitMilliseconds <= 0 ||
                    !workTask.Wait(waitMilliseconds, cancellationToken))
                {
                    UnitySoftDebuggerSession.ObserveLateFault(workTask);
                    throw EnterFaulted(
                        operation,
                        budget,
                        forceDisconnectOverride,
                        disposeOverride);
                }
                return workTask.Result;
            }
            catch (BackendFaultedException)
            {
                throw;
            }
            catch (AggregateException exception)
            {
                var inner = UnwrapSingleException(exception);
                ExceptionDispatchInfo.Capture(inner).Throw();
                throw;
            }
        }

        internal TResult RunBoundedEvaluationCore<TWork, TResult>(
            string operation,
            InspectionTimeoutBudget budget,
            CancellationToken cancellationToken,
            Func<InspectionTimeoutBudget, CancellationToken, TWork> work,
            Func<TWork, TResult> commitLocked,
            Action? cancelEvaluations = null,
            Func<bool>? hasRemainingEvaluations = null,
            Func<int, ForceDisconnectOutcome>? forceDisconnectOverride = null,
            Action<int>? disposeOverride = null,
            Action? beforeCommit = null)
        {
            ThrowIfDisposedOrFaulted(operation);
            var epochBeforeQuery = Volatile.Read(ref stopEpoch);
            var cancelAction = cancelEvaluations ??
                (() => session.CancelAsyncEvaluationsSynchronously());
            var remainingCheck = hasRemainingEvaluations ??
                (() => session.CanCancelAsyncEvaluations);

            using (var linkedCts =
                CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken))
            {
                var workTask = Task.Run(() => work(budget, linkedCts.Token));
                var waitMilliseconds = budget.RemainingOperationMilliseconds;
                Exception? timeoutException = null;
                var timedOut = false;

                try
                {
                    if (
                        waitMilliseconds <= 0 ||
                        !workTask.Wait(waitMilliseconds, cancellationToken))
                    {
                        timedOut = true;
                    }
                    else
                    {
                        var workResult = workTask.Result;
                        beforeCommit?.Invoke();
                        lock (frameStateLock)
                        {
                            if (IsFaulted)
                            {
                                throw CreateFaultedException(
                                    operation,
                                    triggeredIsolation: false);
                            }
                            if (Volatile.Read(ref stopEpoch) != epochBeforeQuery)
                            {
                                throw new OperationCanceledException(
                                    $"The {operation} result became stale before commit.");
                            }
                            return commitLocked(workResult);
                        }
                    }
                }
                catch (BackendFaultedException)
                {
                    throw;
                }
                catch (OperationCanceledException exception)
                {
                    timedOut = true;
                    timeoutException = exception;
                }
                catch (AggregateException exception)
                {
                    var inner = UnwrapSingleException(exception);
                    if (inner is BackendFaultedException)
                        ExceptionDispatchInfo.Capture(inner).Throw();
                    if (IsEvaluationTimeoutException(inner))
                    {
                        timedOut = true;
                        timeoutException = inner;
                    }
                    else
                    {
                        if (Volatile.Read(ref inFlightUnityInvokes) > 0)
                        {
                            throw EnterFaulted(
                                operation,
                                budget,
                                forceDisconnectOverride,
                                disposeOverride);
                        }
                        ExceptionDispatchInfo.Capture(inner).Throw();
                        throw;
                    }
                }

                if (!timedOut)
                {
                    throw EnterFaulted(
                        operation,
                        budget,
                        forceDisconnectOverride,
                        disposeOverride);
                }

                linkedCts.Cancel();
                return RecoverOrFaultEvaluation<TResult>(
                    operation,
                    budget,
                    workTask,
                    timeoutException,
                    cancelAction,
                    remainingCheck,
                    forceDisconnectOverride,
                    disposeOverride);
            }
        }

        private TResult RecoverOrFaultEvaluation<TResult>(
            string operation,
            InspectionTimeoutBudget budget,
            Task workTask,
            Exception? timeoutException,
            Action cancelAction,
            Func<bool> hasRemainingEvaluations,
            Func<int, ForceDisconnectOutcome>? forceDisconnectOverride,
            Action<int>? disposeOverride)
        {
            Task? cancelTask = null;
            var cancelCompleted = false;
            var cancelGraceMilliseconds =
                budget.RemainingCancelGraceMilliseconds;
            if (cancelGraceMilliseconds > 0)
            {
                cancelTask = Task.Run(cancelAction);
                try
                {
                    cancelCompleted =
                        cancelTask.Wait(cancelGraceMilliseconds) &&
                        !cancelTask.IsFaulted &&
                        !cancelTask.IsCanceled;
                }
                catch
                {
                    cancelCompleted = false;
                }
            }

            var workerEnded = workTask.IsCompleted;
            if (!workerEnded)
            {
                var remainingForWorker =
                    budget.RemainingCancelGraceMilliseconds;
                if (remainingForWorker > 0)
                {
                    try
                    {
                        workerEnded = workTask.Wait(remainingForWorker);
                    }
                    catch
                    {
                        workerEnded = workTask.IsCompleted;
                    }
                }
            }

            var noRemainingAsyncEvaluations = false;
            if (cancelCompleted && workerEnded)
            {
                try
                {
                    noRemainingAsyncEvaluations = !hasRemainingEvaluations();
                }
                catch
                {
                    noRemainingAsyncEvaluations = false;
                }
            }

            var noRemainingUnityInvokes =
                Volatile.Read(ref inFlightUnityInvokes) == 0;

            if (
                cancelCompleted &&
                workerEnded &&
                noRemainingAsyncEvaluations &&
                noRemainingUnityInvokes)
            {
                if (workTask.IsFaulted)
                    UnitySoftDebuggerSession.ObserveLateFault(workTask);
                if (timeoutException is BackendEvaluationException evalTimeout)
                    ExceptionDispatchInfo.Capture(evalTimeout).Throw();
                if (timeoutException is OperationCanceledException canceled)
                    ExceptionDispatchInfo.Capture(canceled).Throw();
                throw new OperationCanceledException(
                    $"The {operation} operation timed out and recovered cleanly.");
            }

            UnitySoftDebuggerSession.ObserveLateFault(workTask);
            if (cancelTask != null)
                UnitySoftDebuggerSession.ObserveLateFault(cancelTask);
            throw EnterFaulted(
                operation,
                budget,
                forceDisconnectOverride,
                disposeOverride);
        }

        internal BackendFaultedException EnterFaulted(
            string operation,
            InspectionTimeoutBudget budget,
            Func<int, ForceDisconnectOutcome>? forceDisconnectOverride = null,
            Action<int>? disposeOverride = null)
        {
            var triggered = Interlocked.CompareExchange(ref faulted, 1, 0) == 0;
            if (!triggered)
            {
                return CreateFaultedException(
                    operation,
                    triggeredIsolation: false);
            }

            MarkExecutionTransition(
                resetStepIntoTarget: true,
                clearFrames: true);
            session.MarkFaulted();

            var forceTimeout = budget.RemainingForceDisconnectMilliseconds;
            ForceDisconnectOutcome outcome;
            try
            {
                outcome = forceDisconnectOverride != null
                    ? forceDisconnectOverride(forceTimeout)
                    : session.MarkFaultedAndForceDisconnect(forceTimeout);
            }
            catch
            {
                outcome = ForceDisconnectOutcome.Failed;
            }

            Volatile.Write(ref faultedOutcome, (int)outcome);

            var cleanupTimeout =
                outcome == ForceDisconnectOutcome.Succeeded ||
                outcome == ForceDisconnectOutcome.AlreadyDisconnected
                    ? budget.RemainingFaultedCleanupMilliseconds
                    : 0;
            if (disposeOverride != null)
            {
                session.TryDisposeBounded(
                    cleanupTimeout,
                    () => disposeOverride(cleanupTimeout));
            }
            else
            {
                session.TryDisposeBounded(cleanupTimeout);
            }

            return new BackendFaultedException(
                operation,
                outcome,
                triggeredIsolation: true);
        }

        private BackendFaultedException CreateFaultedException(
            string operation,
            bool triggeredIsolation) =>
            new BackendFaultedException(
                operation,
                (ForceDisconnectOutcome)Volatile.Read(ref faultedOutcome),
                triggeredIsolation);

        private void ThrowIfDisposedOrFaulted(string operation)
        {
            ThrowIfDisposed();
            if (IsFaulted)
            {
                throw CreateFaultedException(
                    operation,
                    triggeredIsolation: false);
            }
        }

        private static bool IsEvaluationTimeoutException(Exception exception)
        {
            if (exception is OperationCanceledException)
                return true;
            if (exception is BackendEvaluationException evaluation)
            {
                return string.Equals(
                    evaluation.DisplayMessage,
                    "Evaluation timed out.",
                    StringComparison.Ordinal);
            }
            return false;
        }

        private static Exception UnwrapSingleException(
            AggregateException exception)
        {
            var flattened = exception.Flatten();
            return flattened.InnerExceptions.Count == 1
                ? flattened.InnerExceptions[0]
                : exception.InnerException ?? exception;
        }

        private long MarkExecutionTransition(
            bool resetStepIntoTarget,
            bool clearFrames = false)
        {
            // Lock order: frameStateLock -> storeLock / controlTargetLock.
            // Both nested locks are pure leaf memory locks.
            lock (frameStateLock)
            {
                if (resetStepIntoTarget)
                    Interlocked.Exchange(ref stepIntoTargetInFlight, 0);
                var nextEpoch = Interlocked.Increment(ref stopEpoch);
                if (clearFrames)
                    ClearFramesLocked();
                return nextEpoch;
            }
        }

        private bool IsSameStopSnapshot(
            long epochBeforeQuery,
            Func<bool> canInspect) =>
            Volatile.Read(ref stopEpoch) == epochBeforeQuery &&
            canInspect();

        private bool IsRunningTransitionException(
            Exception exception,
            long epochBeforeQuery,
            Func<bool> canInspect)
        {
            if (exception is OperationCanceledException)
                return false;
            if (
                exception is VMNotSuspendedException ||
                exception is VMDisconnectedException)
            {
                return true;
            }
            return !IsSameStopSnapshot(epochBeforeQuery, canInspect);
        }

        private readonly struct CollectedStackFrame
        {
            public CollectedStackFrame(
                Mono.Debugging.Client.StackFrame frame,
                string methodName,
                string fileName,
                int line,
                int column)
            {
                Frame = frame;
                MethodName = methodName;
                FileName = fileName;
                Line = line;
                Column = column;
            }

            public Mono.Debugging.Client.StackFrame Frame { get; }
            public string MethodName { get; }
            public string FileName { get; }
            public int Line { get; }
            public int Column { get; }
        }

        private void ClearFramesLocked()
        {
            objectValues.Clear();
            lock (controlTargetLock)
            {
                stepInTargets.Clear();
                gotoTargets.Clear();
            }
        }

        private void ThrowIfDisposed()
        {
            if (IsDisposed)
            {
                throw new ObjectDisposedException(
                    nameof(SoftDebuggerSessionFacade));
            }
        }

        private static void ThrowIfEvaluationFailed(ObjectValue value)
        {
            if (
                !value.IsError &&
                !value.IsUnknown &&
                !value.IsNotSupported &&
                !value.IsImplicitNotSupported)
            {
                return;
            }
            var message = value.DisplayValue;
            throw new BackendEvaluationException(
                NormalizeEvaluationError(message));
        }

        private void TryGetUnityFrameValues(
            Mono.Debugging.Client.StackFrame frame,
            EvaluationOptions options,
            InspectionTimeoutBudget budget,
            CancellationToken cancellationToken,
            out bool isUnityMainThread,
            out ObjectValue? activeScene,
            out ObjectValue? thisGameObject)
        {
            isUnityMainThread = false;
            activeScene = null;
            thisGameObject = null;
            try
            {
                var context = session.CreateEvaluationContext(
                    frame,
                    options);
                var unityObjectType = context.Adapter.GetType(
                    context,
                    "UnityEngine.Object") as TypeMirror;
                if (unityObjectType == null)
                    return;
                var mainThreadMethod = unityObjectType.GetMethod(
                    "CurrentThreadIsMainThread");
                if (mainThreadMethod == null)
                    return;
                var mainThreadValue = InvokeUnityMethod(
                    context,
                    unityObjectType,
                    null,
                    mainThreadMethod,
                    budget,
                    cancellationToken) as PrimitiveValue;
                if (
                    mainThreadValue == null ||
                    !Convert.ToBoolean(
                        mainThreadValue.Value,
                        CultureInfo.InvariantCulture))
                {
                    return;
                }

                isUnityMainThread = true;
                activeScene = TryGetActiveScene(
                    context,
                    options,
                    budget,
                    cancellationToken);
                thisGameObject = TryGetThisGameObject(
                    context,
                    options,
                    budget,
                    cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                isUnityMainThread = false;
                activeScene = null;
                thisGameObject = null;
            }
        }

        private ObjectValue? TryGetActiveScene(
            SoftEvaluationContext context,
            EvaluationOptions options,
            InspectionTimeoutBudget budget,
            CancellationToken cancellationToken)
        {
            try
            {
                var sceneManagerType = context.Adapter.GetType(
                    context,
                    "UnityEngine.SceneManagement.SceneManager") as TypeMirror;
                var method = sceneManagerType?.GetMethod("GetActiveScene");
                if (sceneManagerType == null || method == null)
                    return null;
                var value = InvokeUnityMethod(
                    context,
                    sceneManagerType,
                    null,
                    method,
                    budget,
                    cancellationToken);
                return CreateLiteralObjectValue(
                    context,
                    options,
                    "Active scene",
                    value);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return null;
            }
        }

        private ObjectValue? TryGetThisGameObject(
            SoftEvaluationContext context,
            EvaluationOptions options,
            InspectionTimeoutBudget budget,
            CancellationToken cancellationToken)
        {
            try
            {
                var componentType = context.Adapter.GetType(
                    context,
                    "UnityEngine.Component") as TypeMirror;
                var thisReference = context.Adapter.GetThisReference(context);
                if (
                    componentType == null ||
                    thisReference == null ||
                    !(thisReference.Type is TypeMirror thisType) ||
                    !componentType.IsAssignableFrom(thisType) ||
                    !(thisReference.Value is ObjectMirror thisValue))
                {
                    return null;
                }
                var property = GetPropertyInHierarchy(thisType, "gameObject");
                var getter = property?.GetGetMethod(true);
                if (getter == null)
                    return null;
                var value = InvokeUnityMethod(
                    context,
                    getter.DeclaringType,
                    thisValue,
                    getter,
                    budget,
                    cancellationToken);
                return CreateLiteralObjectValue(
                    context,
                    options,
                    "this.gameObject",
                    value);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return null;
            }
        }

        private static PropertyInfoMirror? GetPropertyInHierarchy(
            TypeMirror? type,
            string name)
        {
            while (type != null)
            {
                var property = type.GetProperties().FirstOrDefault(
                    candidate => candidate.Name == name);
                if (property != null)
                    return property;
                type = type.BaseType;
            }
            return null;
        }

        private Value? InvokeUnityMethod(
            SoftEvaluationContext context,
            TypeMirror type,
            ObjectMirror? instance,
            MethodMirror method,
            InspectionTimeoutBudget budget,
            CancellationToken cancellationToken)
        {
            var invokeOptions = InvokeOptions.DisableBreakpoints |
                InvokeOptions.SingleThreaded;
            return InvokeUnityMethodCore(
                budget,
                cancellationToken,
                callback => instance == null
                    ? type.BeginInvokeMethod(
                        context.Thread,
                        method,
                        Array.Empty<Value>(),
                        invokeOptions,
                        callback,
                        null)
                    : instance.BeginInvokeMethod(
                        context.Thread,
                        method,
                        Array.Empty<Value>(),
                        invokeOptions,
                        callback,
                        null),
                result => instance == null
                    ? type.EndInvokeMethod(result)
                    : instance.EndInvokeMethod(result));
        }

        internal Value? InvokeUnityMethodCore(
            InspectionTimeoutBudget budget,
            CancellationToken cancellationToken,
            Func<AsyncCallback, IAsyncResult> beginInvoke,
            Func<IAsyncResult, Value?> endInvoke)
        {
            var waitMilliseconds = budget.GetNestedOperationTimeoutMilliseconds(
                InspectionTimeoutBudget.DefaultUnityInvokeTimeoutMilliseconds);
            if (waitMilliseconds <= 0)
            {
                throw new OperationCanceledException(
                    "No timeout budget remained for Unity method invocation.");
            }

            var completedFlag = 0;
            void MarkCompleted()
            {
                if (Interlocked.Exchange(ref completedFlag, 1) == 0)
                    Interlocked.Decrement(ref inFlightUnityInvokes);
            }

            Interlocked.Increment(ref inFlightUnityInvokes);
            IAsyncResult asyncResult;
            try
            {
                asyncResult = beginInvoke(_ => MarkCompleted());
            }
            catch
            {
                MarkCompleted();
                return null;
            }

            try
            {
                var signaled = WaitHandle.WaitAny(
                    new[]
                    {
                        asyncResult.AsyncWaitHandle,
                        cancellationToken.WaitHandle,
                    },
                    waitMilliseconds);
                if (signaled == 0)
                {
                    MarkCompleted();
                    try
                    {
                        return endInvoke(asyncResult);
                    }
                    catch
                    {
                        return null;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                if (asyncResult.IsCompleted)
                {
                    MarkCompleted();
                    return null;
                }
            }

            var abortCompleted = false;
            var abortGraceMilliseconds =
                budget.RemainingCancelGraceMilliseconds;
            if (
                asyncResult is IInvokeAsyncResult abortable &&
                abortGraceMilliseconds > 0)
            {
                Interlocked.Increment(ref inFlightUnityInvokes);
                var abortTask = Task.Run(() =>
                {
                    try
                    {
                        abortable.Abort();
                    }
                    finally
                    {
                        Interlocked.Decrement(ref inFlightUnityInvokes);
                    }
                });
                try
                {
                    abortCompleted =
                        abortTask.Wait(abortGraceMilliseconds) &&
                        !abortTask.IsFaulted &&
                        !abortTask.IsCanceled;
                }
                catch
                {
                    abortCompleted = false;
                }
                if (!abortCompleted)
                    UnitySoftDebuggerSession.ObserveLateFault(abortTask);
            }

            if (abortCompleted)
            {
                var remainingWaitForInvoke =
                    budget.RemainingCancelGraceMilliseconds;
                if (
                    asyncResult.IsCompleted ||
                    (remainingWaitForInvoke > 0 &&
                        asyncResult.AsyncWaitHandle.WaitOne(
                            remainingWaitForInvoke)))
                {
                    MarkCompleted();
                    return null;
                }
            }

            throw new OperationCanceledException(
                "Unity method invocation did not complete or abort within the timeout budget.");
        }

        private static ObjectValue? CreateLiteralObjectValue(
            SoftEvaluationContext context,
            EvaluationOptions options,
            string name,
            Value? value)
        {
            if (value == null)
                return null;
            return LiteralValueReference.CreateTargetObjectLiteral(
                    context,
                    name,
                    value)
                .CreateObjectValue(true, options);
        }

        private string ResolveExpression(
            Mono.Debugging.Client.StackFrame frame,
            string expression,
            EvaluationOptions options)
        {
            if (!options.UseExternalTypeResolver)
                return expression;
            lock (evaluationResolverLock)
            {
                var sourceResolver = SourceTypeResolver.FromLocation(frame.SourceLocation);
                var frameType = session.GetType(frame.FullTypeName);
                var previousResolver = session.TypeResolverHandler;
                session.TypeResolverHandler = (identifier, _) =>
                {
                    return sourceResolver.Resolve(
                        frameType?.Namespace,
                        identifier,
                        candidate => session.GetType(candidate) != null || frameType?.Assembly.GetType(
                            candidate,
                            false,
                            false) != null);
                };
                try
                {
                    var resolved = frame.ResolveExpression(expression);
                    options.UseExternalTypeResolver = false;
                    return resolved;
                }
                finally
                {
                    session.TypeResolverHandler = previousResolver;
                }
            }
        }

    }
}
