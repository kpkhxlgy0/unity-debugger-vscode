using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using Newtonsoft.Json.Linq;
using UnityDebugger.Adapter.Backend;
using UnityDebugger.Adapter.Breakpoints;
using UnityDebugger.Adapter.Diagnostics;
using UnityDebugger.Adapter.Source;
using UnityDebugger.Adapter.State;
using VSCodeDebug;

namespace UnityDebugger.Adapter.Dap
{
    internal sealed class UnityDebugSession : DebugSession
    {
        private const int DefaultInspectionTimeoutMilliseconds = 10000;
        private const string SupportedVersion = "2022.3.62t11";
        private const string SupportPolicyUrl =
            "https://marketplace.visualstudio.com/items?itemName=" +
            "kpk.unity-debugger-pure" +
            "#support-policy";
        private const string ExceptionConditionDescription =
            "List of exceptions ...";
        private readonly Func<IDebuggerBackend> backendFactory;
        private readonly IDiagnosticLog? diagnosticLog;
        private readonly ThreadIdMap threadIds = new ThreadIdMap();
        private readonly Dictionary<long, BackendExceptionInfo> exceptions =
            new Dictionary<long, BackendExceptionInfo>();
        private readonly object executionOrderLock = new object();
        private readonly List<DeferredLifecycleEvent> deferredLifecycleEvents =
            new List<DeferredLifecycleEvent>();
        private bool resumeInFlight;
        private bool hasPendingContinuedAfterResume;
        private bool faultedOrTerminated;
        private long lastEmittedStopEpoch;
        private long minAcceptedContinuedEpoch;
        private IDebuggerBackend? backend;
        private BreakpointManager? breakpointManager;
        private FunctionBreakpointManager? functionBreakpointManager;
        private SourceMapper? sourceMapper;
        private int terminatedSent;
        private int faultedNoticeSent;

        public UnityDebugSession(Func<IDebuggerBackend> backendFactory)
            : this(backendFactory, null)
        {
        }

        public UnityDebugSession(
            Func<IDebuggerBackend> backendFactory,
            IDiagnosticLog? diagnosticLog)
        {
            this.backendFactory = backendFactory ??
                throw new ArgumentNullException(nameof(backendFactory));
            this.diagnosticLog = diagnosticLog;
        }

        public override void Initialize(Response response, dynamic args)
        {
            SendResponse(
                response,
                new DapCapabilities(
                    Process.GetCurrentProcess().Id,
                    new[]
                    {
                        new DapExceptionBreakpointsFilter(
                            "all",
                            "All Exceptions",
                            "Break on all exceptions",
                            false,
                            true,
                            ExceptionConditionDescription),
                        new DapExceptionBreakpointsFilter(
                            "unhandled",
                            "User-Unhandled Exceptions",
                            "Break only on unhandled exceptions",
                            false,
                            true,
                            ExceptionConditionDescription),
                    }));
            SendEvent(new InitializedEvent());
        }

        public override void Launch(
            Response response,
            dynamic arguments)
        {
            SendErrorResponse(
                response,
                2001,
                "This debugger supports attach only.");
        }

        public override void Attach(
            Response response,
            dynamic arguments)
        {
            if (backend != null)
            {
                SendErrorResponse(
                    response,
                    2002,
                    "A debugger backend is already active.");
                return;
            }

            try
            {
                var json = (JObject)arguments;
                var target = AttachArguments.Parse(json);
                RedirectDiagnosticLog(AttachArguments.ParseLogFile(json));
                var createdBackend = backendFactory();
                lock (executionOrderLock)
                {
                    backend = createdBackend;
                    resumeInFlight = false;
                    hasPendingContinuedAfterResume = false;
                    faultedOrTerminated = false;
                    lastEmittedStopEpoch = 0;
                    minAcceptedContinuedEpoch = 0;
                    deferredLifecycleEvents.Clear();
                }
                Subscribe(createdBackend);
                var breakpointIds = new BreakpointIdAllocator();
                breakpointManager = new BreakpointManager(
                    createdBackend,
                    breakpointIds);
                breakpointManager.Changed += OnManagedBreakpointChanged;
                functionBreakpointManager = new FunctionBreakpointManager(
                    createdBackend,
                    breakpointIds);
                functionBreakpointManager.Changed +=
                    OnManagedFunctionBreakpointChanged;
                sourceMapper = new SourceMapper(
                    target.WorkspaceRoot,
                    File.Exists);
                createdBackend.Attach(target);
                SendResponse(response);

                if (!string.Equals(
                    target.ProjectVersion,
                    SupportedVersion,
                    StringComparison.Ordinal))
                {
                    SendEvent(new OutputEvent(
                        "console",
                        UnverifiedVersionWarning(target.ProjectVersion)));
                }
            }
            catch (AttachArgumentException exception)
            {
                ReleaseBackend();
                SendErrorResponse(response, 2003, exception.Message);
            }
            catch (BackendFaultedException faulted)
            {
                SendErrorResponse(response, 2004, faulted.Message);
                HandleFaultedBackend(faulted);
            }
            catch (DebuggerBackendException exception)
            {
                ReleaseBackend();
                SendErrorResponse(response, 2004, exception.Message);
            }
        }

        public override void Disconnect(
            Response response,
            dynamic arguments)
        {
            ReleaseBackend();
            SendResponse(response);
            SendTerminatedOnce();
        }

        public override void SetFunctionBreakpoints(
            Response response,
            dynamic arguments)
        {
            var request = arguments as JObject;
            var requested = new List<RequestedFunctionBreakpoint>();
            if (request?["breakpoints"] is JArray breakpointTokens)
            {
                foreach (var token in breakpointTokens.OfType<JObject>())
                {
                    var name = token["name"]?.Value<string>();
                    if (string.IsNullOrWhiteSpace(name))
                    {
                        SendErrorResponse(
                            response,
                            2014,
                            "Function breakpoint name is required.");
                        return;
                    }
                    requested.Add(
                        new RequestedFunctionBreakpoint(
                            name!,
                            token["condition"]?.Value<string>(),
                            token["hitCondition"]?.Value<string>()));
                }
            }

            if (functionBreakpointManager == null)
            {
                if (requested.Count == 0)
                {
                    SendResponse(
                        response,
                        new DapSetFunctionBreakpointsResponseBody(
                            Array.Empty<DapFunctionBreakpoint>()));
                    return;
                }
                SendErrorResponse(
                    response,
                    2013,
                    "Attach to an Editor before setting function breakpoints.");
                return;
            }

            try
            {
                var managed = functionBreakpointManager.Replace(requested);
                SendResponse(
                    response,
                    new DapSetFunctionBreakpointsResponseBody(
                        managed.Select(ToDapFunctionBreakpoint)));
            }
            catch (BackendFaultedException faulted)
            {
                SendErrorResponse(
                    response,
                    2013,
                    "Function breakpoint update failed.");
                HandleFaultedBackend(faulted);
            }
        }

        public override void StepInTargets(
            Response response,
            dynamic arguments)
        {
            if (!TryGetInspectionBackend(response, out var value))
                return;
            var request = arguments as JObject;
            var frameId = request?["frameId"]?.Value<int>() ?? 0;
            try
            {
                var targets = value.GetStepInTargets(frameId)
                    .Select(
                        target => new StepInTarget(
                            ToDapHandle(target.Id),
                            target.Label))
                    .Where(target => target.id > 0)
                    .ToArray();
                SendResponse(
                    response,
                    new StepInTargetsResponseBody(targets));
            }
            catch (BackendFaultedException faulted)
            {
                SendResponse(
                    response,
                    new StepInTargetsResponseBody(
                        Array.Empty<StepInTarget>()));
                HandleFaultedBackend(faulted);
            }
            catch (OperationCanceledException)
            {
                SendResponse(
                    response,
                    new StepInTargetsResponseBody(
                        Array.Empty<StepInTarget>()));
            }
            catch (Exception exception)
                when (IsInspectionFailure(exception))
            {
                SendResponse(
                    response,
                    new StepInTargetsResponseBody(
                        Array.Empty<StepInTarget>()));
            }
        }

        public override void GotoTargets(
            Response response,
            dynamic arguments)
        {
            if (!TryGetInspectionBackend(response, out var value))
                return;
            var request = arguments as JObject;
            var source = request?["source"] as JObject;
            var clientPath = source?["path"]?.Value<string>();
            var sourcePath = ConvertClientPathToDebugger(clientPath);
            if (string.IsNullOrEmpty(sourcePath))
            {
                SendResponse(
                    response,
                    new GotoTargetsResponseBody(
                        Array.Empty<GotoTarget>()));
                return;
            }
            var line = ConvertClientLineToDebugger(
                request?["line"]?.Value<int>() ?? 0);
            var column = Math.Max(
                1,
                request?["column"]?.Value<int>() ?? 1);
            try
            {
                var targets = value.GetGotoTargets(
                        sourcePath,
                        line,
                        column)
                    .Select(
                        target => new GotoTarget(
                            ToDapHandle(target.Id),
                            target.Label,
                            ConvertDebuggerLineToClient(target.Line),
                            Math.Max(1, target.Column),
                            ConvertDebuggerLineToClient(target.EndLine),
                            Math.Max(1, target.EndColumn)))
                    .Where(target => target.id > 0)
                    .ToArray();
                SendResponse(
                    response,
                    new GotoTargetsResponseBody(targets));
            }
            catch (BackendFaultedException faulted)
            {
                SendResponse(
                    response,
                    new GotoTargetsResponseBody(
                        Array.Empty<GotoTarget>()));
                HandleFaultedBackend(faulted);
            }
            catch (OperationCanceledException)
            {
                SendResponse(
                    response,
                    new GotoTargetsResponseBody(
                        Array.Empty<GotoTarget>()));
            }
            catch (Exception exception)
                when (IsInspectionFailure(exception))
            {
                SendResponse(
                    response,
                    new GotoTargetsResponseBody(
                        Array.Empty<GotoTarget>()));
            }
        }

        public override void Goto(
            Response response,
            dynamic arguments)
        {
            if (!TryResolveControlTarget(
                response,
                (object)arguments,
                out IDebuggerBackend value,
                out long threadId))
            {
                return;
            }
            var request = arguments as JObject;
            var targetId = request?["targetId"]?.Value<int>() ?? 0;
            try
            {
                value.Goto(threadId, targetId);
                SendResponse(response);
            }
            catch (NotSupportedException)
            {
                SendResponse(response);
            }
            catch (BackendFaultedException faulted)
            {
                SendErrorResponse(
                    response,
                    2034,
                    "Goto request failed.");
                HandleFaultedBackend(faulted);
            }
            catch (Exception exception)
                when (IsControlFailure(exception))
            {
                SendErrorResponse(
                    response,
                    2034,
                    "Goto request failed.");
            }
        }

        public override void ExceptionInfo(
            Response response,
            dynamic arguments)
        {
            var request = arguments as JObject;
            var dapThreadId = request?["threadId"]?.Value<int>() ?? 0;
            if (
                !threadIds.TryGetBackendId(
                    dapThreadId,
                    out var backendThreadId) ||
                !exceptions.TryGetValue(
                    backendThreadId,
                    out var exception))
            {
                SendResponse(response);
                return;
            }

            SendResponse(
                response,
                new DapExceptionInfoResponseBody(exception));
        }

        protected override void SetVariable(
            Response response,
            object args)
        {
            if (!TryGetInspectionBackend(response, out var value))
                return;
            var request = args as JObject;
            var reference =
                request?["variablesReference"]?.Value<int>() ?? 0;
            var name = request?["name"]?.Value<string>();
            var expression = request?["value"]?.Value<string>();
            if (
                reference <= 0 ||
                string.IsNullOrEmpty(name) ||
                string.IsNullOrWhiteSpace(expression))
            {
                SendErrorResponse(
                    response,
                    2027,
                    "A variable reference, name, and value are required.");
                return;
            }

            try
            {
                var result = value.SetVariable(
                    reference,
                    name!,
                    expression!,
                    GetTimeoutMilliseconds(request),
                    CancellationToken.None);
                if (result == null)
                {
                    SendResponse(response);
                    return;
                }
                SendResponse(
                    response,
                    new SetVariablesResponseBody(
                        result.DisplayValue,
                        result.TypeName,
                        ToDapHandle(result.VariablesReference)));
            }
            catch (BackendFaultedException faulted)
            {
                SendResponse(response);
                HandleFaultedBackend(faulted);
            }
            catch (OperationCanceledException)
            {
                SendResponse(response);
            }
            catch (BackendEvaluationException exception)
            {
                SendErrorResponse(
                    response,
                    2028,
                    exception.DisplayMessage);
            }
            catch (Exception exception)
                when (IsInspectionFailure(exception))
            {
                SendErrorResponse(
                    response,
                    2028,
                    "Set Variable failed.");
            }
        }

        public override void Source(
            Response response,
            dynamic arguments)
        {
            SendResponse(response, new ResponseBody());
        }

        public override void SetExceptionBreakpoints(
            Response response,
            dynamic arguments)
        {
            if (!TryGetInspectionBackend(response, out var value))
                return;
            var request = arguments as JObject;
            var filters = ExceptionFilterIds(request);
            var unknown = filters.FirstOrDefault(
                filter => !IsKnownExceptionFilter(filter));
            if (unknown != null)
            {
                SendErrorResponse(
                    response,
                    2030,
                    "Unknown exception breakpoint filter.");
                return;
            }

            var mode = ExceptionBreakMode.None;
            if (filters.Contains("all"))
            {
                mode = ExceptionBreakMode.All;
            }
            else if (
                filters.Contains("unhandled") ||
                filters.Contains("uncaught"))
            {
                mode = ExceptionBreakMode.Uncaught;
            }
            try
            {
                value.ConfigureExceptions(mode);
                SendResponse(response);
            }
            catch (BackendFaultedException faulted)
            {
                SendErrorResponse(
                    response,
                    2031,
                    "Could not configure exception breakpoints.");
                HandleFaultedBackend(faulted);
            }
            catch (Exception exception)
                when (IsInspectionFailure(exception))
            {
                SendErrorResponse(
                    response,
                    2031,
                    "Could not configure exception breakpoints.");
            }
        }

        public override void SetBreakpoints(
            Response response,
            dynamic arguments)
        {
            if (breakpointManager == null || sourceMapper == null)
            {
                SendErrorResponse(
                    response,
                    2010,
                    "Attach to an Editor before setting breakpoints.");
                return;
            }

            var request = arguments as JObject;
            var source = request?["source"] as JObject;
            var clientPath = source?["path"]?.Value<string>();
            var sourcePath = ConvertClientPathToDebugger(clientPath);
            if (
                string.IsNullOrWhiteSpace(sourcePath) ||
                !string.Equals(
                    Path.GetExtension(sourcePath),
                    ".cs",
                    StringComparison.OrdinalIgnoreCase))
            {
                SendErrorResponse(
                    response,
                    2011,
                    "Managed source breakpoints require a .cs file.");
                return;
            }

            var requested = new List<RequestedBreakpoint>();
            var sourceBreakpoints = request?["breakpoints"] as JArray;
            if (sourceBreakpoints != null)
            {
                foreach (var token in sourceBreakpoints.OfType<JObject>())
                {
                    var line = token["line"]?.Value<int>() ?? 0;
                    if (line <= 0)
                    {
                        SendErrorResponse(
                            response,
                            2012,
                            "Breakpoint line must be a positive integer.");
                        return;
                    }
                    requested.Add(new RequestedBreakpoint(
                        line,
                        token["condition"]?.Value<string>(),
                        token["hitCondition"]?.Value<string>(),
                        token["logMessage"]?.Value<string>()));
                }
            }

            try
            {
                var managed = breakpointManager.ReplaceForSource(
                    sourcePath,
                    requested);
                var dapSource = ToBreakpointSource(sourcePath);
                SendResponse(
                    response,
                    new DapSetBreakpointsResponseBody(
                        managed.Select(
                            item => ToDapBreakpoint(item, dapSource))));
            }
            catch (BackendFaultedException faulted)
            {
                SendErrorResponse(
                    response,
                    2010,
                    "Breakpoint update failed.");
                HandleFaultedBackend(faulted);
            }
        }

        public override void Continue(
            Response response,
            dynamic arguments) =>
            Resume(
                response,
                (object)arguments,
                "Continue",
                (value, threadId) => value.Continue(threadId),
                new ContinueResponseBody());

        public override void Next(
            Response response,
            dynamic arguments) =>
            Resume(
                response,
                (object)arguments,
                "Step over",
                (value, threadId) => value.StepOver(threadId));

        public override void StepIn(
            Response response,
            dynamic arguments)
        {
            var request = arguments as JObject;
            var targetId = request?["targetId"]?.Value<long?>();
            Resume(
                response,
                (object)arguments,
                "Step in",
                (value, threadId) => value.StepIn(threadId, targetId));
        }

        public override void StepOut(
            Response response,
            dynamic arguments) =>
            Resume(
                response,
                (object)arguments,
                "Step out",
                (value, threadId) => value.StepOut(threadId));

        public override void Pause(
            Response response,
            dynamic arguments)
        {
            if (!TryResolveControlTarget(
                response,
                (object)arguments,
                out IDebuggerBackend value,
                out long threadId))
            {
                return;
            }
            try
            {
                value.Pause(threadId);
                SendResponse(response);
            }
            catch (BackendFaultedException faulted)
            {
                SendErrorResponse(
                    response,
                    2032,
                    "Pause request failed.");
                HandleFaultedBackend(faulted);
            }
            catch (Exception exception)
                when (IsControlFailure(exception))
            {
                SendErrorResponse(
                    response,
                    2032,
                    "Pause request failed.");
            }
        }

        public override void StackTrace(
            Response response,
            dynamic arguments)
        {
            if (!TryGetInspectionBackend(response, out var value))
                return;
            var request = arguments as JObject;
            var dapThreadId = request?["threadId"]?.Value<int>() ?? 0;
            if (!threadIds.TryGetBackendId(
                dapThreadId,
                out var backendThreadId))
            {
                // This path answers without a stack at all, which would leave the Call Stack
                // panel empty and is therefore logged as its own outcome rather than inferred
                // from a missing entry later.
                SafeWriteDiagnostic(
                    "stackTrace.unavailable",
                    new Dictionary<string, object>
                    {
                        ["threadId"] = dapThreadId,
                        ["eventCount"] = 0,
                    });
                SendUnavailable(response, "Thread");
                return;
            }

            var startFrame = Math.Max(
                0,
                request?["startFrame"]?.Value<int>() ?? 0);
            var levels = request?["levels"]?.Value<int>() ?? 0;
            if (levels <= 0)
                levels = int.MaxValue;
            try
            {
                var frames = value.GetStackTrace(
                    backendThreadId,
                    startFrame,
                    levels,
                    GetTimeoutMilliseconds(request),
                    CancellationToken.None);
                var dapFrames = new List<DapStackFrame>();
                foreach (var frame in frames)
                {
                    var mapped = sourceMapper?.ToClientPath(
                        frame.SourcePath);
                    var source = ToDapSource(mapped);
                    dapFrames.Add(
                        new DapStackFrame(
                            ToDapHandle(frame.Id),
                            frame.Name,
                            source,
                            frame.Line,
                            Math.Max(1, frame.Column),
                            source == null ? "subtle" : "normal"));
                }
                // A real VS Code session showed an empty Call Stack while the same adapter
                // answered 14 frames to an equivalent request from a script, so the remaining
                // unknown is the request itself: which thread it asked about, and how many
                // frames came back. Both fit the existing allowlist - threadId and eventCount
                // are already permitted integers - so this needs no widening of that boundary.
                SafeWriteDiagnostic(
                    "stackTrace.result",
                    new Dictionary<string, object>
                    {
                        ["threadId"] = dapThreadId,
                        ["eventCount"] = dapFrames.Count,
                    });
                SendResponse(
                    response,
                    new DapStackTraceResponseBody(
                        dapFrames,
                        dapFrames.Count));
            }
            catch (BackendFaultedException faulted)
            {
                SendEmptyStackTrace(response);
                HandleFaultedBackend(faulted, dapThreadId);
            }
            catch (OperationCanceledException)
            {
                SafeWriteDiagnostic(
                    "stackTrace.timeout",
                    new Dictionary<string, object>
                    {
                        ["threadId"] = dapThreadId,
                        ["eventCount"] = 0,
                    });
                SendEmptyStackTrace(response);
            }
            catch (Exception exception)
                when (IsInspectionFailure(exception))
            {
                SafeWriteDiagnostic(
                    "stackTrace.failure",
                    new Dictionary<string, object>
                    {
                        ["threadId"] = dapThreadId,
                        ["eventCount"] = 0,
                    });
                SendInspectionFailure(response);
            }
        }

        public override void Scopes(
            Response response,
            dynamic arguments)
        {
            if (!TryGetInspectionBackend(response, out var value))
                return;
            var request = arguments as JObject;
            var frameHandle = request?["frameId"]?.Value<int>() ?? 0;

            try
            {
                var backendScopes = value.GetScopes(
                    frameHandle,
                    GetTimeoutMilliseconds(request),
                    CancellationToken.None).ToArray();
                var scopes = new List<Scope>();
                foreach (var scope in backendScopes)
                {
                    scopes.Add(
                        new Scope(
                            scope.Name,
                            ToDapHandle(scope.VariablesReference),
                            scope.Expensive));
                }
                SendResponse(response, new ScopesResponseBody(scopes));
            }
            catch (BackendFaultedException faulted)
            {
                SendEmptyScopes(response);
                HandleFaultedBackend(faulted);
            }
            catch (OperationCanceledException)
            {
                SendEmptyScopes(response);
            }
            catch (Exception exception)
                when (IsInspectionFailure(exception))
            {
                SendEmptyScopes(response);
            }
        }

        public override void Variables(
            Response response,
            dynamic arguments)
        {
            if (!TryGetInspectionBackend(response, out var value))
                return;
            var request = arguments as JObject;
            var reference =
                request?["variablesReference"]?.Value<int>() ?? 0;

            try
            {
                var dapVariables = new List<Variable>();
                var variables = value.GetVariables(
                    reference,
                    GetTimeoutMilliseconds(request),
                    CancellationToken.None);
                foreach (var variable in variables)
                {
                    dapVariables.Add(
                        new Variable(
                            variable.Name,
                            variable.DisplayValue,
                            variable.TypeName,
                            ToDapHandle(
                                variable.VariablesReference)));
                }
                SendResponse(
                    response,
                    new VariablesResponseBody(dapVariables));
            }
            catch (BackendFaultedException faulted)
            {
                SendEmptyVariables(response);
                HandleFaultedBackend(faulted);
            }
            catch (OperationCanceledException)
            {
                SendEmptyVariables(response);
            }
            catch (Exception exception)
                when (IsInspectionFailure(exception))
            {
                SendEmptyVariables(response);
            }
        }

        public override void Threads(
            Response response,
            dynamic arguments)
        {
            if (!TryGetInspectionBackend(response, out var value))
                return;
            try
            {
                var threads = value.GetThreads()
                    .Select(
                        item => new VSCodeDebug.Thread(
                            threadIds.GetOrCreate(item.Id),
                            item.Name))
                    .ToList();
                SendResponse(
                    response,
                    new ThreadsResponseBody(threads));
            }
            catch (BackendFaultedException faulted)
            {
                SendInspectionFailure(response);
                HandleFaultedBackend(faulted);
            }
            catch (OperationCanceledException)
            {
                SafeWriteDiagnostic(
                    "threads.timeout",
                    new Dictionary<string, object>
                    {
                        ["eventCount"] = 0,
                    });
                SendInspectionFailure(response);
            }
            catch (Exception exception)
                when (IsInspectionFailure(exception))
            {
                SendInspectionFailure(response);
            }
        }

        public override void Evaluate(
            Response response,
            dynamic arguments)
        {
            if (!TryGetInspectionBackend(response, out var value))
                return;
            var request = arguments as JObject;
            var context = request?["context"]?.Value<string>();
            if (
                !string.Equals(
                    context,
                    "hover",
                    StringComparison.Ordinal) &&
                !string.Equals(
                    context,
                    "watch",
                    StringComparison.Ordinal) &&
                !string.Equals(
                    context,
                    "repl",
                    StringComparison.Ordinal))
            {
                SendErrorResponse(
                    response,
                    2024,
                    "The requested evaluation context is not supported.");
                return;
            }

            var frameHandle = request?["frameId"]?.Value<int>() ?? 0;
            var expression = request?["expression"]?.Value<string>();

            try
            {
                var result = value.Evaluate(
                    frameHandle,
                    expression ?? string.Empty,
                    GetTimeoutMilliseconds(request),
                    CancellationToken.None);
                if (result == null)
                {
                    SendEmptyEvaluation(response);
                    return;
                }
                SendResponse(
                    response,
                    new EvaluateResponseBody(
                        result.DisplayValue,
                        ToDapHandle(result.VariablesReference)));
            }
            catch (BackendFaultedException faulted)
            {
                SendEmptyEvaluation(response);
                HandleFaultedBackend(faulted);
            }
            catch (OperationCanceledException)
            {
                SendEmptyEvaluation(response);
            }
            catch (BackendEvaluationException exception)
            {
                SendErrorResponse(
                    response,
                    2026,
                    exception.DisplayMessage,
                    user: false);
            }
            catch (Exception exception)
                when (IsInspectionFailure(exception))
            {
                SendErrorResponse(
                    response,
                    2026,
                    "Expression evaluation failed.",
                    user: false);
            }
        }

        private void Subscribe(IDebuggerBackend value)
        {
            value.Stopped += OnStopped;
            value.Continued += OnContinued;
            value.ThreadChanged += OnThreadChanged;
            value.ModuleChanged += OnModuleChanged;
            value.Output += OnOutput;
            value.Terminated += OnTerminated;
        }

        private void Unsubscribe(IDebuggerBackend value)
        {
            value.Stopped -= OnStopped;
            value.Continued -= OnContinued;
            value.ThreadChanged -= OnThreadChanged;
            value.ModuleChanged -= OnModuleChanged;
            value.Output -= OnOutput;
            value.Terminated -= OnTerminated;
        }

        private void ReleaseBackend()
        {
            IDebuggerBackend? value;
            lock (executionOrderLock)
            {
                value = backend;
                backend = null;
                resumeInFlight = false;
                hasPendingContinuedAfterResume = false;
                lastEmittedStopEpoch = 0;
                minAcceptedContinuedEpoch = 0;
                deferredLifecycleEvents.Clear();
            }

            threadIds.Reset();
            exceptions.Clear();
            if (breakpointManager != null)
            {
                breakpointManager.Changed -=
                    OnManagedBreakpointChanged;
                breakpointManager.Dispose();
                breakpointManager = null;
                sourceMapper = null;
            }
            if (functionBreakpointManager != null)
            {
                functionBreakpointManager.Changed -=
                    OnManagedFunctionBreakpointChanged;
                functionBreakpointManager.Dispose();
                functionBreakpointManager = null;
            }

            if (value == null)
                return;

            Unsubscribe(value);
            try
            {
                if (value.IsAttached)
                    value.Disconnect();
            }
            finally
            {
                value.Dispose();
            }
        }

        private void SendTerminatedOnce()
        {
            if (Interlocked.Exchange(ref terminatedSent, 1) != 0)
                return;
            SendEvent(new TerminatedEvent());
        }

        private void HandleFaultedBackend(
            BackendFaultedException faulted,
            int? dapThreadId = null)
        {
            lock (executionOrderLock)
            {
                faultedOrTerminated = true;
                resumeInFlight = false;
                hasPendingContinuedAfterResume = false;
                deferredLifecycleEvents.Clear();
            }

            var operation = string.IsNullOrWhiteSpace(faulted.Operation)
                ? "unknown"
                : faulted.Operation;
            var fields = new Dictionary<string, object>
            {
                ["exceptionType"] = faulted.DisconnectOutcome.ToString(),
                ["eventCount"] = 0,
            };
            if (dapThreadId.HasValue)
                fields["threadId"] = dapThreadId.Value;
            SafeWriteDiagnostic("inspection.faulted." + operation, fields);

            if (
                faulted.TriggeredIsolation &&
                Interlocked.Exchange(ref faultedNoticeSent, 1) == 0)
            {
                SendEvent(
                    new OutputEvent(
                        "stderr",
                        FormatFaultedNotice(operation, faulted.DisconnectOutcome)));
            }

            ReleaseBackend();
            SendTerminatedOnce();
        }

        private static string FormatFaultedNotice(
            string operation,
            ForceDisconnectOutcome outcome)
        {
            if (
                outcome == ForceDisconnectOutcome.Succeeded ||
                outcome == ForceDisconnectOutcome.AlreadyDisconnected)
            {
                return $"Debugger inspection ({operation}) timed out while " +
                    "the Mono backend remained blocked. The debugger " +
                    "connection was forcibly closed to keep the editor " +
                    "responsive. No process exit command was sent, but " +
                    "target process state and execution resume could not " +
                    "be verified. Check the Unity process and re-attach if " +
                    "it is still running." +
                    Environment.NewLine;
            }

            return $"Debugger inspection ({operation}) timed out and " +
                "forcing the Mono debugger connection closed did not " +
                $"complete ({outcome}). Ending this debug session to keep " +
                "the editor responsive; target process state could not be " +
                "verified." +
                Environment.NewLine;
        }

        private void OnStopped(
            object sender,
            BackendStoppedEventArgs arguments)
        {
            lock (executionOrderLock)
            {
                if (
                    !ReferenceEquals(sender, backend) ||
                    faultedOrTerminated ||
                    backend?.IsFaulted == true)
                {
                    return;
                }
                if (
                    arguments.Epoch > 0 &&
                    arguments.Epoch < lastEmittedStopEpoch)
                {
                    return;
                }
            }

            WriteExceptionStopDiagnostic(arguments);
            exceptions.Clear();
            if (arguments.ExceptionInfo != null)
            {
                exceptions[arguments.ThreadId] =
                    arguments.ExceptionInfo;
            }
            var dapThreadId =
                threadIds.GetOrCreate(arguments.ThreadId);
            long[]? hitBreakpointIds = null;
            if (
                arguments.Reason == BackendStopReason.Breakpoint &&
                arguments.BreakpointIds.Count > 0)
            {
                var logicalIds = new List<long>();
                foreach (var breakpointId in arguments.BreakpointIds)
                {
                    if (
                        breakpointManager != null &&
                        breakpointManager.TryGetLogicalId(
                            breakpointId,
                            out var logicalId))
                    {
                        logicalIds.Add(logicalId);
                        continue;
                    }
                    if (
                        functionBreakpointManager != null &&
                        functionBreakpointManager.TryGetLogicalId(
                            breakpointId,
                            out logicalId))
                    {
                        logicalIds.Add(logicalId);
                    }
                }
                if (logicalIds.Count > 0)
                    hitBreakpointIds = logicalIds.Distinct().ToArray();
            }

            var stopEvent = new Event(
                "stopped",
                new DapStoppedEventBody(
                    dapThreadId,
                    ToDapStopReason(arguments.Reason),
                    arguments.Description,
                    hitBreakpointIds));

            lock (executionOrderLock)
            {
                if (
                    !ReferenceEquals(sender, backend) ||
                    faultedOrTerminated ||
                    backend?.IsFaulted == true)
                {
                    return;
                }
                if (
                    arguments.Epoch > 0 &&
                    arguments.Epoch < lastEmittedStopEpoch)
                {
                    return;
                }
                if (arguments.Epoch > lastEmittedStopEpoch)
                    lastEmittedStopEpoch = arguments.Epoch;
                hasPendingContinuedAfterResume = false;
                if (resumeInFlight)
                {
                    deferredLifecycleEvents.Add(
                        DeferredLifecycleEvent.Stopped(
                            stopEvent,
                            arguments.Epoch));
                }
                else
                {
                    SendEvent(stopEvent);
                }
            }
        }

        private void OnContinued(
            object sender,
            BackendContinuedEventArgs arguments)
        {
            lock (executionOrderLock)
            {
                if (
                    !ReferenceEquals(sender, backend) ||
                    faultedOrTerminated ||
                    backend?.IsFaulted == true)
                {
                    return;
                }
                if (
                    arguments.Epoch > 0 &&
                    arguments.Epoch < minAcceptedContinuedEpoch)
                {
                    return;
                }
                if (
                    arguments.Epoch > 0 &&
                    arguments.Epoch <= lastEmittedStopEpoch)
                {
                    return;
                }
                if (!hasPendingContinuedAfterResume)
                    return;

                var dapThreadId =
                    threadIds.GetOrCreate(arguments.ThreadId);
                var continuedEvent = new Event(
                    "continued",
                    new DapContinuedEventBody(
                        dapThreadId,
                        arguments.AllThreadsContinued));
                if (resumeInFlight)
                {
                    // Defer Pending consumption until Flush re-validates
                    // against the post-action minAcceptedContinuedEpoch so
                    // an outdated deferred continued never consumes a valid
                    // subsequent continued.
                    deferredLifecycleEvents.Add(
                        DeferredLifecycleEvent.Continued(
                            continuedEvent,
                            arguments.Epoch));
                }
                else
                {
                    hasPendingContinuedAfterResume = false;
                    SendEvent(continuedEvent);
                }
            }
        }

        private void RedirectDiagnosticLog(string? path)
        {
            var log = diagnosticLog;
            if (log == null || path == null || path.Length == 0)
                return;
            try
            {
                // Program.Main creates the default log before the first
                // request is read, so attach is the earliest point at which
                // the requested logFile can receive lines.
                log.OpenSecondary(path);
            }
            catch (Exception exception)
            {
                SafeWriteDiagnostic(
                    "logFile.redirectFailed",
                    new Dictionary<string, object>
                    {
                        ["exceptionType"] = exception.GetType().Name,
                    });
                return;
            }
            SafeWriteDiagnostic(
                "logFile.redirect",
                new Dictionary<string, object>());
        }

        private void SafeWriteDiagnostic(
            string eventName,
            IReadOnlyDictionary<string, object> fields)
        {
            try
            {
                diagnosticLog?.Write(eventName, fields);
            }
            catch
            {
                // Diagnostics must never corrupt the DAP channel.
            }
        }

        private void WriteExceptionStopDiagnostic(
            BackendStoppedEventArgs arguments)
        {
            if (
                diagnosticLog == null ||
                arguments.Reason != BackendStopReason.Exception)
            {
                return;
            }
            var fields = new Dictionary<string, object>
            {
                ["threadId"] = arguments.ThreadId,
                ["stopKind"] =
                    arguments.ExceptionInfo?.BreakMode ?? "unknown",
            };
            if (arguments.ExceptionObjectId.HasValue)
            {
                fields["exceptionObjectId"] =
                    arguments.ExceptionObjectId.Value;
            }
            if (arguments.ExceptionRequestId.HasValue)
            {
                fields["exceptionRequestId"] =
                    arguments.ExceptionRequestId.Value;
            }
            if (arguments.ExceptionEventCount.HasValue)
            {
                fields["eventCount"] =
                    arguments.ExceptionEventCount.Value;
            }
            SafeWriteDiagnostic("debugger.exception.stop", fields);
        }

        private void OnThreadChanged(
            object sender,
            BackendThreadEventArgs arguments)
        {
            if (arguments.Started)
            {
                SendEvent(
                    new ThreadEvent(
                        "started",
                        threadIds.GetOrCreate(arguments.ThreadId)));
                return;
            }

            if (TryGetDapThreadId(arguments.ThreadId, out var dapId))
                SendEvent(new ThreadEvent("exited", dapId));
            threadIds.Remove(arguments.ThreadId);
        }

        private void OnModuleChanged(
            object sender,
            BackendModuleChangedEventArgs arguments)
        {
            var module = arguments.Module;
            SendEvent(
                new Event(
                    "module",
                    new
                    {
                        reason = arguments.Loaded ? "new" : "removed",
                        module = new
                        {
                            id = module.Id,
                            name = module.Name,
                            path = module.Path,
                            symbolStatus = module.HasSymbols
                                ? "Symbols loaded."
                                : "Symbols not loaded.",
                        },
                    }));
        }

        private void OnOutput(
            object sender,
            BackendOutputEventArgs arguments)
        {
            // A DAP client appends an output event's text verbatim, and Mono's log writer
            // hands over a line without its terminator. Forwarding that unchanged ran our own
            // version warning into the VM banner - a real VS Code session showed
            // "Protocol Version: 2.58Editor 2022.3.23f1 is unverified" as a single line.
            // Terminate here, once, so both sinks are covered and a message that already ends
            // with a break is not doubled. Approved by the user on 2026-10-19 as a deliberate
            // difference from the reference, whose behaviour on this path was not verified.
            var output = arguments.Output;
            if (output.Length > 0 &&
                !output.EndsWith("\n", StringComparison.Ordinal))
            {
                output += Environment.NewLine;
            }
            SendEvent(
                new OutputEvent(
                    arguments.Category,
                    output));
        }

        private void OnManagedBreakpointChanged(
            object? sender,
            ManagedBreakpointChangedEventArgs arguments)
        {
            var item = arguments.Breakpoint;
            var source = ToBreakpointSource(item.SourcePath);
            lock (executionOrderLock)
            {
                if (
                    faultedOrTerminated ||
                    backend == null ||
                    backend.IsFaulted ||
                    !ReferenceEquals(sender, breakpointManager))
                {
                    return;
                }
                InternalDebuggerLog.Write(
                    item.Verified
                        ? "unity-debugger.breakpoint.dap.status.bound"
                        : "unity-debugger.breakpoint.dap.status.pending");
                SendEvent(new Event(
                    "breakpoint",
                    new
                    {
                        reason = "changed",
                        breakpoint = ToDapBreakpoint(item, source),
                    }));
            }
        }

        private void OnManagedFunctionBreakpointChanged(
            object? sender,
            ManagedFunctionBreakpointChangedEventArgs arguments)
        {
            lock (executionOrderLock)
            {
                if (
                    faultedOrTerminated ||
                    backend == null ||
                    backend.IsFaulted ||
                    !ReferenceEquals(sender, functionBreakpointManager))
                {
                    return;
                }
                SendEvent(new Event(
                    "breakpoint",
                    new
                    {
                        reason = "changed",
                        breakpoint = ToDapFunctionBreakpoint(
                            arguments.Breakpoint),
                    }));
            }
        }

        private static DapBreakpoint ToDapBreakpoint(
            ManagedBreakpoint item,
            DapSource source) =>
            new DapBreakpoint(
                item.Id,
                item.Verified,
                item.Message,
                source,
                item.Line,
                1);

        private DapSource ToBreakpointSource(string sourcePath) =>
            new DapSource(
                Path.GetFileName(sourcePath),
                ConvertDebuggerPathToClient(sourcePath) ?? sourcePath,
                0);

        private static DapFunctionBreakpoint ToDapFunctionBreakpoint(
            ManagedFunctionBreakpoint item) =>
            new DapFunctionBreakpoint(
                item.Id,
                item.Verified,
                item.Message);

        private void OnTerminated(object sender, EventArgs arguments)
        {
            lock (executionOrderLock)
            {
                if (
                    !ReferenceEquals(sender, backend) ||
                    faultedOrTerminated ||
                    backend?.IsFaulted == true)
                {
                    return;
                }
                faultedOrTerminated = true;
                resumeInFlight = false;
                hasPendingContinuedAfterResume = false;
                deferredLifecycleEvents.Clear();
            }
            ReleaseBackend();
            SendTerminatedOnce();
        }

        private bool TryGetBackend(
            Response response,
            out IDebuggerBackend value)
        {
            value = backend!;
            if (value != null)
                return true;
            SendErrorResponse(
                response,
                2020,
                "Attach to an Editor before inspecting execution state.");
            return false;
        }

        private bool TryGetInspectionBackend(
            Response response,
            out IDebuggerBackend value) =>
            TryGetBackend(response, out value);

        private static bool IsInspectionFailure(Exception exception) =>
            !(exception is BackendFaultedException) &&
            (exception is InvalidOperationException ||
                exception is DebuggerBackendException ||
                exception is BackendEvaluationException);

        // The client moves the selected filters into filterOptions, with an
        // empty filters array, once supportsExceptionFilterOptions is
        // advertised; both shapes carry the same filter identifiers.
        private static string[] ExceptionFilterIds(JObject? request)
        {
            var ids = new List<string>();
            if (request?["filters"] is JArray declared)
            {
                ids.AddRange(declared.Values<string>().OfType<string>());
            }
            if (request?["filterOptions"] is JArray options)
            {
                ids.AddRange(
                    options
                        .Select(
                            item =>
                                (item as JObject)?["filterId"]?.Value<string>())
                        .OfType<string>());
            }
            return ids.ToArray();
        }

        private static bool IsKnownExceptionFilter(string? filter) =>
            string.Equals(filter, "all", StringComparison.Ordinal) ||
            string.Equals(filter, "unhandled", StringComparison.Ordinal) ||
            string.Equals(filter, "uncaught", StringComparison.Ordinal);

        private void SendUnavailable(Response response, string kind)
        {
            SendErrorResponse(
                response,
                2021,
                $"{kind} is no longer available. Refresh the debug view.");
        }

        private void SendInspectionFailure(Response response)
        {
            SendErrorResponse(
                response,
                2022,
                "Managed inspection failed. Pause again and retry.");
        }

        private DapSource? ToDapSource(
            MappedSource? mapped)
        {
            if (mapped == null || !mapped.Available)
                return null;
            return new DapSource(
                mapped.Name,
                ConvertDebuggerPathToClient(mapped.Path) ?? mapped.Path,
                mapped.SourceReference);
        }

        private void SendEmptyScopes(Response response) =>
            SendResponse(
                response,
                new ScopesResponseBody(new List<Scope>()));

        private void SendEmptyVariables(Response response) =>
            SendResponse(
                response,
                new VariablesResponseBody(new List<Variable>()));

        // The shape `Scopes` and `Variables` use when their bounded wait expires. A stack walk
        // that times out gets the same treatment for the same reason: the client asked a
        // question it is entitled to an answer to, and an empty frame list answers it, where
        // sending nothing left the Call Stack panel spinning with no diagnostic at all.
        private void SendEmptyStackTrace(Response response) =>
            SendResponse(
                response,
                new DapStackTraceResponseBody(
                    new List<DapStackFrame>(),
                    0));

        private void SendEmptyEvaluation(Response response) =>
            SendResponse(response);

        private static int GetTimeoutMilliseconds(JObject? request)
        {
            var timeout = request?["timeout"]?.Value<int>() ??
                DefaultInspectionTimeoutMilliseconds;
            return timeout > 0
                ? timeout
                : DefaultInspectionTimeoutMilliseconds;
        }

        private static int ToDapHandle(long handle) =>
            handle > 0 && handle <= int.MaxValue
                ? (int)handle
                : 0;

        private bool TryGetDapThreadId(
            long backendThreadId,
            out int dapThreadId) =>
            threadIds.TryGetDapId(backendThreadId, out dapThreadId);

        /// <summary>
        /// The one thing a user sees after an attach that succeeded on a
        /// version this build cannot confirm. A Player candidate and an
        /// explicit endPoint attach both send an empty version, and on those
        /// paths the extension surfaces no warning of its own, so this text is
        /// the entire account of the attach: it must not call the target an
        /// Editor and must not name a version it does not have.
        /// </summary>
        private static string UnverifiedVersionWarning(string projectVersion)
        {
            var warning =
                projectVersion.Length > 0
                    ? $"Editor {projectVersion} is unverified; "
                    : "The Unity version could not be determined; ";
            return warning +
                $"the supported baseline is {SupportedVersion}. " +
                $"Support policy: {SupportPolicyUrl}" +
                Environment.NewLine;
        }

        private static string ToDapStopReason(
            BackendStopReason reason)
        {
            switch (reason)
            {
                case BackendStopReason.Breakpoint:
                    return "breakpoint";
                case BackendStopReason.Step:
                    return "step";
                case BackendStopReason.Exception:
                    return "exception";
                case BackendStopReason.Entry:
                    return "entry";
                case BackendStopReason.Goto:
                    return "goto";
                default:
                    return "pause";
            }
        }

        private void Resume(
            Response response,
            object arguments,
            string operation,
            Action<IDebuggerBackend, long> action,
            ResponseBody? body = null)
        {
            if (!TryResolveControlTarget(
                response,
                arguments,
                out IDebuggerBackend value,
                out long threadId))
            {
                return;
            }
            var completed = false;
            lock (executionOrderLock)
            {
                if (
                    ReferenceEquals(value, backend) &&
                    !faultedOrTerminated &&
                    !value.IsFaulted)
                {
                    var epochBefore = value.CurrentExecutionEpoch;
                    resumeInFlight = true;
                    hasPendingContinuedAfterResume = true;
                    if (epochBefore > 0)
                    {
                        var candidateLowerBound = epochBefore + 1;
                        if (candidateLowerBound > minAcceptedContinuedEpoch)
                            minAcceptedContinuedEpoch = candidateLowerBound;
                    }
                }
            }

            try
            {
                action(value, threadId);
                var epochAfter = value.CurrentExecutionEpoch;
                lock (executionOrderLock)
                {
                    resumeInFlight = false;
                    completed = true;
                    // Update the lower bound to the actual post-action epoch
                    // only when no newer stopped event already advanced past it
                    // during action (e.g., fast synchronous StepIntoTarget
                    // emitting continued(N) + stopped(N+1) before return).
                    if (
                        epochAfter > minAcceptedContinuedEpoch &&
                        epochAfter > lastEmittedStopEpoch)
                    {
                        minAcceptedContinuedEpoch = epochAfter;
                    }
                    SendResponse(response, body);
                    FlushDeferredLifecycleEventsLocked(discardContinued: false);
                }
            }
            catch (BackendFaultedException faulted)
            {
                lock (executionOrderLock)
                {
                    resumeInFlight = false;
                    hasPendingContinuedAfterResume = false;
                    faultedOrTerminated = true;
                    deferredLifecycleEvents.Clear();
                    completed = true;
                    SendErrorResponse(
                        response,
                        2033,
                        "Execution control request failed.");
                }
                HandleFaultedBackend(faulted);
            }
            catch (Exception exception)
                when (IsControlFailure(exception))
            {
                lock (executionOrderLock)
                {
                    resumeInFlight = false;
                    hasPendingContinuedAfterResume = false;
                    completed = true;
                    SendErrorResponse(
                        response,
                        2033,
                        "Execution control request failed.");
                    FlushDeferredLifecycleEventsLocked(discardContinued: true);
                }
            }
            finally
            {
                if (!completed)
                {
                    lock (executionOrderLock)
                    {
                        if (resumeInFlight)
                        {
                            resumeInFlight = false;
                            hasPendingContinuedAfterResume = false;
                            FlushDeferredLifecycleEventsLocked(
                                discardContinued: true);
                        }
                    }
                }
            }
        }

        private void FlushDeferredLifecycleEventsLocked(bool discardContinued)
        {
            if (deferredLifecycleEvents.Count == 0)
                return;

            var events = deferredLifecycleEvents.ToArray();
            deferredLifecycleEvents.Clear();
            if (faultedOrTerminated || backend?.IsFaulted == true)
                return;

            var sawStopped = false;
            var emittedContinued = false;
            foreach (var item in events)
            {
                if (item.IsContinued)
                {
                    if (
                        discardContinued ||
                        sawStopped ||
                        emittedContinued ||
                        (item.Epoch > 0 &&
                            item.Epoch < minAcceptedContinuedEpoch))
                    {
                        continue;
                    }
                    emittedContinued = true;
                    hasPendingContinuedAfterResume = false;
                }
                else
                {
                    sawStopped = true;
                    hasPendingContinuedAfterResume = false;
                }
                SendEvent(item.DapEvent);
            }
        }

        private readonly struct DeferredLifecycleEvent
        {
            private DeferredLifecycleEvent(
                Event dapEvent,
                bool isContinued,
                long epoch)
            {
                DapEvent = dapEvent;
                IsContinued = isContinued;
                Epoch = epoch;
            }

            public Event DapEvent { get; }
            public bool IsContinued { get; }
            public long Epoch { get; }

            public static DeferredLifecycleEvent Continued(
                Event dapEvent,
                long epoch) =>
                new DeferredLifecycleEvent(
                    dapEvent,
                    isContinued: true,
                    epoch);

            public static DeferredLifecycleEvent Stopped(
                Event dapEvent,
                long epoch) =>
                new DeferredLifecycleEvent(
                    dapEvent,
                    isContinued: false,
                    epoch);
        }

        private bool TryResolveControlTarget(
            Response response,
            object arguments,
            out IDebuggerBackend value,
            out long threadId)
        {
            threadId = 0;
            if (!TryGetBackend(response, out value))
                return false;
            var request = arguments as JObject;
            var dapThreadId = request?["threadId"]?.Value<int>() ?? 0;
            if (!threadIds.TryGetBackendId(dapThreadId, out threadId))
            {
                SendUnavailable(response, "Thread");
                return false;
            }
            return true;
        }

        private static bool IsControlFailure(Exception exception) =>
            !(exception is BackendFaultedException) &&
            (exception is InvalidOperationException ||
                exception is DebuggerBackendException);
    }
}
