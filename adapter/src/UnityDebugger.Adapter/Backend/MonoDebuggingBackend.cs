using System;
using System.Collections.Generic;
using System.Threading;
using Mono.Debugger.Soft;

namespace UnityDebugger.Adapter.Backend
{
    internal sealed class MonoDebuggingBackend : IDebuggerBackend
    {
        private const int MaxConnectionAttempts = 10;
        private const int ConnectionAttemptIntervalMilliseconds = 500;
        private readonly Func<ISoftDebuggerSessionFacade> facadeFactory;
        private ISoftDebuggerSessionFacade? facade;
        private int faulted;
        private int faultedOutcome =
            (int)ForceDisconnectOutcome.AlreadyDisconnected;
        private bool disposed;
        private int terminatedRaised;

        public MonoDebuggingBackend(
            Func<ISoftDebuggerSessionFacade> facadeFactory)
        {
            this.facadeFactory = facadeFactory ??
                throw new ArgumentNullException(nameof(facadeFactory));
        }

        public event EventHandler<BackendStoppedEventArgs>? Stopped;
        public event EventHandler<BackendContinuedEventArgs>? Continued;
        public event EventHandler<BackendThreadEventArgs>? ThreadChanged;
        public event EventHandler<BackendModuleChangedEventArgs>?
            ModuleChanged;
        public event EventHandler<BackendBreakpointChangedEventArgs>?
            BreakpointChanged;
        public event EventHandler<BackendOutputEventArgs>? Output;
        public event EventHandler? Terminated;

        public bool IsAttached { get; private set; }
        public bool IsFaulted =>
            Volatile.Read(ref faulted) != 0 || (facade?.IsFaulted ?? false);
        public long CurrentExecutionEpoch =>
            facade?.CurrentExecutionEpoch ?? 0;

        public void Attach(AttachTarget target)
        {
            ThrowIfDisposed();
            if (IsFaulted)
            {
                throw new InvalidOperationException(
                    "Cannot reuse a faulted debugger backend.");
            }
            if (facade != null || IsAttached)
            {
                throw new InvalidOperationException(
                    "The debugger backend is already attached.");
            }

            var createdFacade = facadeFactory();
            facade = createdFacade;
            Subscribe(createdFacade);
            try
            {
                createdFacade.ConnectAsync(
                    target.Address,
                    target.Port,
                    MaxConnectionAttempts,
                    ConnectionAttemptIntervalMilliseconds,
                    CancellationToken.None)
                    .GetAwaiter()
                    .GetResult();
                IsAttached = true;
            }
            catch (VMMismatchException exception)
            {
                ReleaseFacade();
                throw new DebuggerBackendException(
                    "Editor uses an incompatible Mono Soft Debugger " +
                    "protocol.",
                    exception);
            }
            catch (BackendFaultedException exception)
            {
                RecordFaulted(exception);
                ReleaseFacade();
                throw;
            }
            catch (Exception exception)
            {
                ReleaseFacade();
                // The reference adapter reports an unreachable endpoint as
                // "Failed to attach debugger to <host>:<port>".
                throw new DebuggerBackendException(
                    $"Failed to attach debugger to " +
                    $"{target.Address}:{target.Port}",
                    exception);
            }
        }

        public void Disconnect()
        {
            ReleaseFacade();
        }

        public IReadOnlyList<BackendThread> GetThreads()
        {
            return ExecuteAttached("threads", active => active.GetThreads());
        }

        public IReadOnlyList<BackendStackFrame> GetStackTrace(
            long threadId,
            int startFrame,
            int levels,
            int timeoutMilliseconds,
            CancellationToken cancellationToken)
        {
            return ExecuteAttached(
                "stackTrace",
                active =>
                {
                    if (active.IsRunning || active.HasExited)
                        return Array.Empty<BackendStackFrame>();
                    return active.GetStackTrace(
                        threadId,
                        startFrame,
                        levels,
                        timeoutMilliseconds,
                        cancellationToken);
                });
        }

        public IReadOnlyList<BackendScope> GetScopes(
            long frameId,
            int timeoutMilliseconds,
            CancellationToken cancellationToken)
        {
            return ExecuteAttached(
                "scopes",
                active => active.GetScopes(
                    frameId,
                    timeoutMilliseconds,
                    cancellationToken));
        }

        public IReadOnlyList<BackendVariable> GetVariables(
            long variablesReference,
            int timeoutMilliseconds,
            CancellationToken cancellationToken)
        {
            return ExecuteAttached(
                "variables",
                active => active.GetVariables(
                    variablesReference,
                    timeoutMilliseconds,
                    cancellationToken));
        }

        public BackendEvaluationResult? Evaluate(
            long frameId,
            string expression,
            int timeoutMilliseconds,
            CancellationToken cancellationToken)
        {
            return ExecuteAttached(
                "evaluate",
                active => active.Evaluate(
                    frameId,
                    expression,
                    timeoutMilliseconds,
                    cancellationToken));
        }

        public BackendSetVariableResult? SetVariable(
            long variablesReference,
            string name,
            string expression,
            int timeoutMilliseconds,
            CancellationToken cancellationToken)
        {
            return ExecuteAttached(
                "setVariable",
                active => active.SetVariable(
                    variablesReference,
                    name,
                    expression,
                    timeoutMilliseconds,
                    cancellationToken));
        }

        public BackendBoundBreakpoint BindBreakpoint(
            LogicalBreakpoint breakpoint)
        {
            return ExecuteAttached(
                "setBreakpoints",
                active => active.BindBreakpoint(breakpoint));
        }

        public BackendBoundBreakpoint BindFunctionBreakpoint(
            LogicalFunctionBreakpoint breakpoint)
        {
            return ExecuteAttached(
                "setFunctionBreakpoints",
                active => active.BindFunctionBreakpoint(breakpoint));
        }

        public void RemoveBreakpoint(long backendBreakpointId)
        {
            if (IsFaulted)
                return;
            ExecuteAttached(
                "removeBreakpoint",
                active => active.RemoveBreakpoint(backendBreakpointId));
        }

        public IReadOnlyList<BackendStepInTarget> GetStepInTargets(
            long frameId)
        {
            return ExecuteAttached(
                "stepInTargets",
                active => active.GetStepInTargets(frameId));
        }

        public IReadOnlyList<BackendGotoTarget> GetGotoTargets(
            string sourcePath,
            int line,
            int column)
        {
            return ExecuteAttached(
                "gotoTargets",
                active => active.GetGotoTargets(
                    sourcePath,
                    line,
                    column));
        }

        public void Continue(long threadId)
        {
            ExecuteAttached("continue", active => active.Continue(threadId));
        }

        public void Pause(long threadId)
        {
            ExecuteAttached("pause", active => active.Pause());
        }

        public void StepIn(long threadId, long? targetId)
        {
            ExecuteAttached(
                "stepIn",
                active => active.StepIn(threadId, targetId));
        }

        public void StepOver(long threadId)
        {
            ExecuteAttached("next", active => active.StepOver(threadId));
        }

        public void StepOut(long threadId)
        {
            ExecuteAttached("stepOut", active => active.StepOut(threadId));
        }

        public void Goto(long threadId, long targetId)
        {
            ExecuteAttached("goto", active => active.Goto(threadId, targetId));
        }

        public void ConfigureExceptions(ExceptionBreakMode mode)
        {
            ExecuteAttached(
                "setExceptionBreakpoints",
                active => active.ConfigureExceptions(mode));
        }

        public void Dispose()
        {
            if (disposed)
                return;
            disposed = true;
            ReleaseFacade();
        }

        private void Subscribe(ISoftDebuggerSessionFacade value)
        {
            value.TargetExited += OnTargetExited;
            value.TargetStopped += OnTargetStopped;
            value.TargetContinued += OnTargetContinued;
            value.ThreadChanged += OnThreadChanged;
            value.ModuleChanged += OnModuleChanged;
            value.BreakpointChanged += OnBreakpointChanged;
            value.Output += OnOutput;
        }

        private void Unsubscribe(ISoftDebuggerSessionFacade value)
        {
            value.TargetExited -= OnTargetExited;
            value.TargetStopped -= OnTargetStopped;
            value.TargetContinued -= OnTargetContinued;
            value.ThreadChanged -= OnThreadChanged;
            value.ModuleChanged -= OnModuleChanged;
            value.BreakpointChanged -= OnBreakpointChanged;
            value.Output -= OnOutput;
        }

        private void ReleaseFacade()
        {
            var value = Interlocked.Exchange(ref facade, null);
            if (value == null)
                return;

            IsAttached = false;
            Unsubscribe(value);
            try
            {
                value.Detach();
            }
            finally
            {
                value.Dispose();
            }
        }

        private void OnTargetExited(object? sender, EventArgs arguments)
        {
            if (IsFaulted || facade == null)
                return;
            ReleaseFacade();
            RaiseTerminatedOnce();
        }

        private void OnTargetStopped(
            object? sender,
            BackendStoppedEventArgs arguments)
        {
            if (IsFaulted)
                return;
            Stopped?.Invoke(this, arguments);
        }

        private void OnTargetContinued(
            object? sender,
            BackendContinuedEventArgs arguments)
        {
            if (IsFaulted)
                return;
            Continued?.Invoke(this, arguments);
        }

        private void OnThreadChanged(
            object? sender,
            BackendThreadEventArgs arguments)
        {
            if (IsFaulted)
                return;
            ThreadChanged?.Invoke(this, arguments);
        }

        private void OnModuleChanged(
            object? sender,
            BackendModuleChangedEventArgs arguments)
        {
            if (IsFaulted)
                return;
            ModuleChanged?.Invoke(this, arguments);
        }

        private void OnBreakpointChanged(
            object? sender,
            BackendBreakpointChangedEventArgs arguments)
        {
            if (IsFaulted)
                return;
            BreakpointChanged?.Invoke(this, arguments);
        }

        private void OnOutput(
            object? sender,
            BackendOutputEventArgs arguments)
        {
            if (IsFaulted)
                return;
            Output?.Invoke(this, arguments);
        }

        private T ExecuteAttached<T>(
            string operation,
            Func<ISoftDebuggerSessionFacade, T> action)
        {
            var active = RequireAttached(operation);
            try
            {
                return action(active);
            }
            catch (BackendFaultedException exception)
            {
                RecordFaulted(exception);
                throw;
            }
        }

        private void ExecuteAttached(
            string operation,
            Action<ISoftDebuggerSessionFacade> action)
        {
            var active = RequireAttached(operation);
            try
            {
                action(active);
            }
            catch (BackendFaultedException exception)
            {
                RecordFaulted(exception);
                throw;
            }
        }

        private void RecordFaulted(BackendFaultedException exception)
        {
            Volatile.Write(
                ref faultedOutcome,
                (int)exception.DisconnectOutcome);
            Interlocked.Exchange(ref faulted, 1);
            IsAttached = false;
        }

        private ISoftDebuggerSessionFacade RequireAttached(string operation)
        {
            ThrowIfDisposed();
            if (IsFaulted)
            {
                throw new BackendFaultedException(
                    operation,
                    (ForceDisconnectOutcome)Volatile.Read(ref faultedOutcome),
                    triggeredIsolation: false);
            }
            var active = facade;
            if (!IsAttached || active == null)
            {
                throw new InvalidOperationException(
                    "The debugger backend is not attached.");
            }
            return active;
        }

        private void ThrowIfDisposed()
        {
            if (disposed)
            {
                throw new ObjectDisposedException(
                    nameof(MonoDebuggingBackend));
            }
        }

        private void RaiseTerminatedOnce()
        {
            if (Interlocked.Exchange(ref terminatedRaised, 1) != 0)
                return;
            Terminated?.Invoke(this, EventArgs.Empty);
        }
    }
}
