using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;

namespace UnityDebugger.Adapter.Backend
{
    internal sealed class AttachTarget
    {
        public AttachTarget(
            int processId,
            IPAddress address,
            int port,
            string workspaceRoot,
            string projectVersion)
        {
            ProcessId = processId;
            Address = address;
            Port = port;
            WorkspaceRoot = workspaceRoot;
            ProjectVersion = projectVersion;
        }

        public int ProcessId { get; }
        public IPAddress Address { get; }
        public int Port { get; }
        public string WorkspaceRoot { get; }
        public string ProjectVersion { get; }
    }

    internal sealed class BackendThread
    {
        public BackendThread(long id, string name)
        {
            Id = id;
            Name = name;
        }

        public long Id { get; }
        public string Name { get; }
    }

    internal sealed class BackendStackFrame
    {
        public BackendStackFrame(
            long id,
            long threadId,
            string name,
            string sourcePath,
            int line,
            int column)
        {
            Id = id;
            ThreadId = threadId;
            Name = name;
            SourcePath = sourcePath;
            Line = line;
            Column = column;
        }

        public long Id { get; }
        public long ThreadId { get; }
        public string Name { get; }
        public string SourcePath { get; }
        public int Line { get; }
        public int Column { get; }
    }

    internal sealed class BackendScope
    {
        public BackendScope(
            string name,
            long variablesReference,
            bool expensive)
        {
            Name = name;
            VariablesReference = variablesReference;
            Expensive = expensive;
        }

        public string Name { get; }
        public long VariablesReference { get; }
        public bool Expensive { get; }
    }

    internal sealed class BackendVariable
    {
        public BackendVariable(
            string name,
            string displayValue,
            string typeName,
            long variablesReference)
        {
            Name = name;
            DisplayValue = displayValue;
            TypeName = typeName;
            VariablesReference = variablesReference;
        }

        public string Name { get; }
        public string DisplayValue { get; }
        public string TypeName { get; }
        public long VariablesReference { get; }
    }

    internal sealed class BackendEvaluationResult
    {
        public BackendEvaluationResult(
            string displayValue,
            string typeName,
            long variablesReference)
        {
            DisplayValue = displayValue;
            TypeName = typeName;
            VariablesReference = variablesReference;
        }

        public string DisplayValue { get; }
        public string TypeName { get; }
        public long VariablesReference { get; }
    }

    internal sealed class BackendSetVariableResult
    {
        public BackendSetVariableResult(
            string displayValue,
            string typeName,
            long variablesReference)
        {
            DisplayValue = displayValue;
            TypeName = typeName;
            VariablesReference = variablesReference;
        }

        public string DisplayValue { get; }
        public string TypeName { get; }
        public long VariablesReference { get; }
    }

    internal sealed class BackendStepInTarget
    {
        public BackendStepInTarget(long id, string label)
        {
            Id = id;
            Label = label;
        }

        public long Id { get; }
        public string Label { get; }
    }

    internal sealed class BackendGotoTarget
    {
        public BackendGotoTarget(
            long id,
            string label,
            int line,
            int column,
            int endLine,
            int endColumn)
        {
            Id = id;
            Label = label;
            Line = line;
            Column = column;
            EndLine = endLine;
            EndColumn = endColumn;
        }

        public long Id { get; }
        public string Label { get; }
        public int Line { get; }
        public int Column { get; }
        public int EndLine { get; }
        public int EndColumn { get; }
    }

    internal sealed class LogicalBreakpoint
    {
        public LogicalBreakpoint(
            long id,
            string sourcePath,
            int line,
            int column,
            string? condition,
            string? hitCondition,
            string? logMessage)
        {
            Id = id;
            SourcePath = sourcePath;
            Line = line;
            Column = column;
            Condition = condition;
            HitCondition = hitCondition;
            LogMessage = logMessage;
        }

        public long Id { get; }
        public string SourcePath { get; }
        public int Line { get; }
        public int Column { get; }
        public string? Condition { get; }
        public string? HitCondition { get; }
        public string? LogMessage { get; }
    }

    internal sealed class LogicalFunctionBreakpoint
    {
        public LogicalFunctionBreakpoint(
            long id,
            string functionName,
            string? condition,
            string? hitCondition)
        {
            Id = id;
            FunctionName = functionName;
            Condition = condition;
            HitCondition = hitCondition;
        }

        public long Id { get; }
        public string FunctionName { get; }
        public string? Condition { get; }
        public string? HitCondition { get; }
    }

    internal sealed class BackendBoundBreakpoint
    {
        public BackendBoundBreakpoint(
            long id,
            bool verified,
            int line,
            string? message)
        {
            Id = id;
            Verified = verified;
            Line = line;
            Message = message;
        }

        public long Id { get; }
        public bool Verified { get; }
        public int Line { get; }
        public string? Message { get; }
    }

    internal enum BackendStopReason
    {
        Breakpoint,
        Step,
        Pause,
        Exception,
        Entry,
        Goto,
    }

    internal sealed class BackendExceptionInfo
    {
        public BackendExceptionInfo(
            string exceptionId,
            string description,
            string breakMode,
            string? stackTrace)
        {
            ExceptionId = exceptionId;
            Description = description;
            BreakMode = breakMode;
            StackTrace = stackTrace;
        }

        public string ExceptionId { get; }
        public string Description { get; }
        public string BreakMode { get; }
        public string? StackTrace { get; }
    }

    internal enum ExceptionBreakMode
    {
        None,
        Uncaught,
        All,
    }

    internal sealed class BackendStoppedEventArgs : EventArgs
    {
        public BackendStoppedEventArgs(
            BackendStopReason reason,
            long threadId,
            string? description,
            long? breakpointId = null,
            BackendExceptionInfo? exceptionInfo = null,
            long? exceptionObjectId = null,
            int? exceptionRequestId = null,
            int? exceptionEventCount = null,
            long epoch = 0)
            : this(
                reason,
                threadId,
                description,
                breakpointId.HasValue
                    ? new[] { breakpointId.Value }
                    : Array.Empty<long>(),
                exceptionInfo,
                exceptionObjectId,
                exceptionRequestId,
                exceptionEventCount,
                epoch)
        {
        }

        public BackendStoppedEventArgs(
            BackendStopReason reason,
            long threadId,
            string? description,
            IReadOnlyList<long> breakpointIds,
            BackendExceptionInfo? exceptionInfo = null,
            long? exceptionObjectId = null,
            int? exceptionRequestId = null,
            int? exceptionEventCount = null,
            long epoch = 0)
        {
            Reason = reason;
            ThreadId = threadId;
            Description = description;
            BreakpointIds = breakpointIds ??
                throw new ArgumentNullException(nameof(breakpointIds));
            ExceptionInfo = exceptionInfo;
            ExceptionObjectId = exceptionObjectId;
            ExceptionRequestId = exceptionRequestId;
            ExceptionEventCount = exceptionEventCount;
            Epoch = epoch;
        }

        public BackendStopReason Reason { get; }
        public long ThreadId { get; }
        public string? Description { get; }
        public IReadOnlyList<long> BreakpointIds { get; }
        public BackendExceptionInfo? ExceptionInfo { get; }
        public long? ExceptionObjectId { get; }
        public int? ExceptionRequestId { get; }
        public int? ExceptionEventCount { get; }
        public long Epoch { get; }
    }

    internal sealed class BackendContinuedEventArgs : EventArgs
    {
        public BackendContinuedEventArgs(
            long threadId,
            bool allThreadsContinued = true,
            long epoch = 0)
        {
            ThreadId = threadId;
            AllThreadsContinued = allThreadsContinued;
            Epoch = epoch;
        }

        public long ThreadId { get; }
        public bool AllThreadsContinued { get; }
        public long Epoch { get; }
    }

    internal sealed class BackendThreadEventArgs : EventArgs
    {
        public BackendThreadEventArgs(long threadId, bool started)
        {
            ThreadId = threadId;
            Started = started;
        }

        public long ThreadId { get; }
        public bool Started { get; }
    }

    internal sealed class BackendModule
    {
        public BackendModule(
            string id,
            string name,
            string? path,
            bool hasSymbols)
        {
            Id = id;
            Name = name;
            Path = path;
            HasSymbols = hasSymbols;
        }

        public string Id { get; }
        public string Name { get; }
        public string? Path { get; }
        public bool HasSymbols { get; }
    }

    internal sealed class BackendModuleChangedEventArgs : EventArgs
    {
        public BackendModuleChangedEventArgs(
            BackendModule module,
            bool loaded)
        {
            Module = module;
            Loaded = loaded;
        }

        public BackendModule Module { get; }
        public bool Loaded { get; }
    }

    internal sealed class BackendOutputEventArgs : EventArgs
    {
        public BackendOutputEventArgs(string category, string output)
        {
            Category = category;
            Output = output;
        }

        public string Category { get; }
        public string Output { get; }
    }

    internal sealed class BackendBreakpointChangedEventArgs : EventArgs
    {
        public BackendBreakpointChangedEventArgs(
            BackendBoundBreakpoint breakpoint)
        {
            Breakpoint = breakpoint;
        }

        public BackendBoundBreakpoint Breakpoint { get; }
    }

    internal class DebuggerBackendException : Exception
    {
        public DebuggerBackendException(string message)
            : base(message)
        {
        }

        public DebuggerBackendException(
            string message,
            Exception? innerException)
            : base(message, innerException)
        {
        }
    }

    internal enum ForceDisconnectOutcome
    {
        Succeeded,
        AlreadyDisconnected,
        Failed,
        TimedOut,
    }

    internal sealed class BackendFaultedException : DebuggerBackendException
    {
        public BackendFaultedException(
            string operation,
            ForceDisconnectOutcome disconnectOutcome,
            bool triggeredIsolation,
            string? message = null,
            Exception? innerException = null)
            : base(
                message ??
                    $"Debugger backend faulted during {operation} ({disconnectOutcome}).",
                innerException)
        {
            Operation = operation ?? string.Empty;
            DisconnectOutcome = disconnectOutcome;
            TriggeredIsolation = triggeredIsolation;
        }

        public string Operation { get; }
        public ForceDisconnectOutcome DisconnectOutcome { get; }
        public bool TriggeredIsolation { get; }
    }

    internal readonly struct InspectionTimeoutBudget
    {
        public const int DefaultThreadsTimeoutMilliseconds = 6000;
        public const int DefaultInspectionTimeoutMilliseconds = 10000;
        public const int MaxEvaluationCancelGraceMilliseconds = 1500;
        public const int MaxForceDisconnectTimeoutMilliseconds = 750;
        public const int MaxFaultedCleanupTimeoutMilliseconds = 250;
        public const int DefaultUnityInvokeTimeoutMilliseconds = 2000;

        private readonly Stopwatch stopwatch;
        private readonly int operationTimeoutMilliseconds;
        private readonly int evaluationCancelGraceMilliseconds;
        private readonly int forceDisconnectTimeoutMilliseconds;
        private readonly int faultedCleanupTimeoutMilliseconds;
        private readonly int totalDeadlineMilliseconds;

        private InspectionTimeoutBudget(
            Stopwatch stopwatch,
            int operationTimeoutMilliseconds,
            int evaluationCancelGraceMilliseconds,
            int forceDisconnectTimeoutMilliseconds,
            int faultedCleanupTimeoutMilliseconds)
        {
            this.stopwatch = stopwatch;
            this.operationTimeoutMilliseconds =
                Math.Max(1, operationTimeoutMilliseconds);
            this.evaluationCancelGraceMilliseconds =
                Math.Max(0, evaluationCancelGraceMilliseconds);
            this.forceDisconnectTimeoutMilliseconds =
                Math.Max(1, forceDisconnectTimeoutMilliseconds);
            this.faultedCleanupTimeoutMilliseconds =
                Math.Max(0, faultedCleanupTimeoutMilliseconds);
            totalDeadlineMilliseconds =
                this.operationTimeoutMilliseconds +
                this.evaluationCancelGraceMilliseconds +
                this.forceDisconnectTimeoutMilliseconds +
                this.faultedCleanupTimeoutMilliseconds;
        }

        public int OperationTimeoutMilliseconds => operationTimeoutMilliseconds;
        public int TotalDeadlineMilliseconds => totalDeadlineMilliseconds;
        public int ElapsedMilliseconds =>
            (int)Math.Min(int.MaxValue, stopwatch.ElapsedMilliseconds);

        public int RemainingOperationMilliseconds =>
            Math.Max(0, operationTimeoutMilliseconds - ElapsedMilliseconds);

        public int RemainingTotalMilliseconds =>
            Math.Max(0, totalDeadlineMilliseconds - ElapsedMilliseconds);

        public int RemainingCancelGraceMilliseconds
        {
            get
            {
                if (evaluationCancelGraceMilliseconds <= 0)
                    return 0;
                var reserveForIsolation =
                    forceDisconnectTimeoutMilliseconds +
                    faultedCleanupTimeoutMilliseconds;
                var availableBeforeIsolation =
                    totalDeadlineMilliseconds -
                    reserveForIsolation -
                    ElapsedMilliseconds;
                if (availableBeforeIsolation <= 0)
                    return 0;
                return Math.Min(
                    evaluationCancelGraceMilliseconds,
                    availableBeforeIsolation);
            }
        }

        public int RemainingForceDisconnectMilliseconds
        {
            get
            {
                var available =
                    totalDeadlineMilliseconds -
                    faultedCleanupTimeoutMilliseconds -
                    ElapsedMilliseconds;
                if (available <= 0)
                    return Math.Min(
                        forceDisconnectTimeoutMilliseconds,
                        Math.Max(1, RemainingTotalMilliseconds));
                return Math.Min(
                    forceDisconnectTimeoutMilliseconds,
                    available);
            }
        }

        public int RemainingFaultedCleanupMilliseconds
        {
            get
            {
                if (faultedCleanupTimeoutMilliseconds <= 0)
                    return 0;
                return Math.Min(
                    faultedCleanupTimeoutMilliseconds,
                    RemainingTotalMilliseconds);
            }
        }

        public int GetNestedOperationTimeoutMilliseconds(int capMilliseconds)
        {
            var remaining = RemainingOperationMilliseconds;
            if (remaining <= 0)
                return 0;
            return Math.Min(Math.Max(1, capMilliseconds), remaining);
        }

        public static InspectionTimeoutBudget CreateForThreads(
            int? timeoutMilliseconds = null,
            int forceDisconnectTimeoutMilliseconds =
                MaxForceDisconnectTimeoutMilliseconds,
            int faultedCleanupTimeoutMilliseconds =
                MaxFaultedCleanupTimeoutMilliseconds)
        {
            var operationMs =
                timeoutMilliseconds.HasValue && timeoutMilliseconds.Value > 0
                    ? timeoutMilliseconds.Value
                    : DefaultThreadsTimeoutMilliseconds;
            return new InspectionTimeoutBudget(
                Stopwatch.StartNew(),
                operationMs,
                0,
                forceDisconnectTimeoutMilliseconds,
                faultedCleanupTimeoutMilliseconds);
        }

        public static InspectionTimeoutBudget CreateForInspection(
            int timeoutMilliseconds,
            int forceDisconnectTimeoutMilliseconds =
                MaxForceDisconnectTimeoutMilliseconds,
            int faultedCleanupTimeoutMilliseconds =
                MaxFaultedCleanupTimeoutMilliseconds)
        {
            var operationMs = timeoutMilliseconds > 0
                ? timeoutMilliseconds
                : DefaultInspectionTimeoutMilliseconds;
            return new InspectionTimeoutBudget(
                Stopwatch.StartNew(),
                operationMs,
                0,
                forceDisconnectTimeoutMilliseconds,
                faultedCleanupTimeoutMilliseconds);
        }

        public static InspectionTimeoutBudget CreateForEvaluation(
            int timeoutMilliseconds,
            int cancelGraceMilliseconds =
                MaxEvaluationCancelGraceMilliseconds,
            int forceDisconnectTimeoutMilliseconds =
                MaxForceDisconnectTimeoutMilliseconds,
            int faultedCleanupTimeoutMilliseconds =
                MaxFaultedCleanupTimeoutMilliseconds)
        {
            var operationMs = timeoutMilliseconds > 0
                ? timeoutMilliseconds
                : DefaultInspectionTimeoutMilliseconds;
            return new InspectionTimeoutBudget(
                Stopwatch.StartNew(),
                operationMs,
                cancelGraceMilliseconds,
                forceDisconnectTimeoutMilliseconds,
                faultedCleanupTimeoutMilliseconds);
        }
    }

    internal sealed class BackendEvaluationException : Exception
    {
        public BackendEvaluationException(
            string displayMessage,
            Exception? innerException = null)
            : base(displayMessage, innerException)
        {
            DisplayMessage = displayMessage;
        }

        public string DisplayMessage { get; }
    }
}
