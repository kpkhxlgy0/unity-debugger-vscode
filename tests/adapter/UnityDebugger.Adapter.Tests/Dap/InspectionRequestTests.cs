using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityDebugger.Adapter.Backend;
using UnityDebugger.Adapter.Dap;
using UnityDebugger.Adapter.Diagnostics;
using UnityDebugger.Adapter.Tests.Backend;
using UnityDebugger.Adapter.Tests.Fakes;
using Xunit;

namespace UnityDebugger.Adapter.Tests.Dap
{
    public sealed class InspectionRequestTests
    {
        [Fact]
        public void Inspection_requests_return_stable_safe_dap_models()
        {
            var fixture = Fixture();
            AttachAndStop(fixture);
            var threadMessages = Run(
                fixture.Session,
                Request("threads", new { }),
                Request("threads", new { }));
            var stackMessages = Run(
                fixture.Session,
                Request(
                    "stackTrace",
                    new { threadId = 1, startFrame = 0, levels = 20 }));
            var frameId = Required<int>(
                Response(stackMessages, "stackTrace")
                    .SelectToken("body.stackFrames[0].id"));
            var scopeMessages = Run(
                fixture.Session,
                Request("scopes", new { frameId }));
            var scopeReference = Required<int>(
                Response(scopeMessages, "scopes")
                    .SelectToken("body.scopes[0].variablesReference"));
            var variableMessages = Run(
                fixture.Session,
                Request(
                    "variables",
                    new { variablesReference = scopeReference }));
            var evaluationMessages = Run(
                fixture.Session,
                Request(
                    "evaluate",
                    new
                    {
                        frameId,
                        expression = "player.Health",
                        context = "watch",
                    }));
            var messages = threadMessages
                .Concat(stackMessages)
                .Concat(scopeMessages)
                .Concat(variableMessages)
                .Concat(evaluationMessages)
                .ToArray();

            var threadResponses = Responses(messages, "threads");
            Assert.Equal(2, threadResponses.Count);
            Assert.Equal(
                Required<int>(
                    threadResponses[0].SelectToken("body.threads[1].id")),
                Required<int>(
                    threadResponses[1].SelectToken("body.threads[1].id")));
            Assert.Equal(
                "Worker",
                Required<string>(
                    threadResponses[0].SelectToken(
                        "body.threads[1].name")));

            var frame = Response(messages, "stackTrace")
                .SelectToken("body.stackFrames[0]")!;
            Assert.Equal(27, Required<int>(frame["line"]));
            Assert.Equal(
                Path.GetFullPath(fixture.SourcePath),
                Path.GetFullPath(Required<string>(
                    frame.SelectToken("source.path"))),
                ignoreCase: true);

            Assert.True(scopeReference > 0);

            var variables = (JArray)Response(messages, "variables")
                .SelectToken("body.variables")!;
            Assert.Equal(102, variables.Count);
            Assert.DoesNotContain(
                variables,
                variable => OptionalText(variable["name"]) == "...");
            Assert.True(Required<int>(
                variables[1]["variablesReference"]) > 0);

            var evaluation = Response(messages, "evaluate");
            Assert.True(Required<bool>(evaluation["success"]));
            Assert.Equal(
                "42",
                Required<string>(
                    evaluation.SelectToken("body.result")));
            Assert.True(Required<int>(
                evaluation.SelectToken(
                    "body.variablesReference")) > 0);
            Assert.Equal(1, fixture.Backend.EvaluateCount);
            Assert.Equal("player.Health", fixture.Backend.LastExpression);
        }

        [Fact]
        public void Inspection_handles_are_resolved_by_the_backend()
        {
            var fixture = Fixture();
            AttachAndStop(fixture);
            var messages = Run(
                fixture.Session,
                Request(
                    "stackTrace",
                    new { threadId = 999, startFrame = 0, levels = 20 }),
                Request("scopes", new { frameId = 999 }),
                Request(
                    "variables",
                    new { variablesReference = 999 }));

            Assert.False(Required<bool>(
                Response(messages, "stackTrace")["success"]));
            var scopes = Response(messages, "scopes");
            Assert.True(Required<bool>(scopes["success"]));
            Assert.Single((JArray)scopes.SelectToken("body.scopes")!);
            var variables = Response(messages, "variables");
            Assert.True(Required<bool>(variables["success"]));
            Assert.Empty((JArray)variables.SelectToken("body.variables")!);
            Assert.Equal(0, fixture.Backend.StackTraceCount);
            Assert.Equal(1, fixture.Backend.ScopesCount);
            Assert.Equal(1, fixture.Backend.VariablesCount);
        }

        // `stackTrace` used to be the one inspection handler with no bounded wait. On a real
        // Editor its backend call never returned, so the request was never answered at all -
        // not a wrong answer, no answer - and the Call Stack panel spun with no diagnostic.
        // These two tests pin the two halves of the fix: the handler must pass the inspection
        // timeout down, and a walk that does not finish must still produce a response.
        [Fact]
        public void Stack_trace_passes_the_inspection_timeout_down()
        {
            var fixture = Fixture();
            AttachAndStop(fixture);

            Run(
                fixture.Session,
                Request(
                    "stackTrace",
                    new { threadId = 1, startFrame = 0, levels = 20 }));

            Assert.Equal(
                10000,
                fixture.Backend.LastStackTraceTimeoutMilliseconds);
        }

        [Fact]
        public void Stack_trace_honours_a_client_supplied_timeout()
        {
            var fixture = Fixture();
            AttachAndStop(fixture);

            Run(
                fixture.Session,
                Request(
                    "stackTrace",
                    new
                    {
                        threadId = 1,
                        startFrame = 0,
                        levels = 20,
                        timeout = 2500,
                    }));

            Assert.Equal(
                2500,
                fixture.Backend.LastStackTraceTimeoutMilliseconds);
        }

        [Fact]
        public void Stack_trace_answers_with_an_empty_stack_when_the_walk_expires()
        {
            var fixture = Fixture();
            AttachAndStop(fixture);
            fixture.Backend.StackTraceException =
                new OperationCanceledException("the walk did not finish");

            var messages = Run(
                fixture.Session,
                Request(
                    "stackTrace",
                    new { threadId = 1, startFrame = 0, levels = 20 }));

            // The point is that a response exists at all. Before the fix this request had no
            // path that answered, so a client waited forever; an empty frame list is the
            // answer the sibling handlers already give in the same situation.
            var response = Response(messages, "stackTrace");
            Assert.True(Required<bool>(response["success"]));
            Assert.Empty((JArray)response.SelectToken("body.stackFrames")!);
        }

        [Fact]
        public async System.Threading.Tasks.Task In_flight_variables_are_not_discarded_by_dap_state()
        {
            var fixture = Fixture();
            AttachAndStop(fixture);
            Run(fixture.Session, Request("threads", new { }));
            var stackTrace = Run(
                fixture.Session,
                Request(
                    "stackTrace",
                    new { threadId = 1, startFrame = 0, levels = 20 }));
            var frameId = Required<int>(
                Response(stackTrace, "stackTrace")
                    .SelectToken("body.stackFrames[0].id"));
            var scopes = Run(
                fixture.Session,
                Request("scopes", new { frameId }));
            var variablesReference = Required<int>(
                Response(scopes, "scopes")
                    .SelectToken("body.scopes[0].variablesReference"));
            fixture.Backend.VariablesEnteredSignal =
                new System.Threading.ManualResetEventSlim();
            fixture.Backend.ContinueVariablesSignal =
                new System.Threading.ManualResetEventSlim();
            var request = System.Threading.Tasks.Task.Run(
                () => Run(
                    fixture.Session,
                    Request(
                        "variables",
                        new { variablesReference })));
            try
            {
                Assert.True(
                    fixture.Backend.VariablesEnteredSignal.Wait(
                        TimeSpan.FromSeconds(1)));
                fixture.Backend.RaiseThreadChanged(
                    new BackendThreadEventArgs(2, true));
                fixture.Backend.RaiseModuleChanged(
                    new BackendModuleChangedEventArgs(
                        new BackendModule(
                            "Assembly-CSharp.dll",
                            "Assembly-CSharp.dll",
                            null,
                            false),
                        true));
                fixture.Backend.RaiseStopped(
                    new BackendStoppedEventArgs(
                        BackendStopReason.Breakpoint,
                        42,
                        null));
            }
            finally
            {
                fixture.Backend.ContinueVariablesSignal.Set();
            }

            var messages = await request;
            var response = Response(messages, "variables");
            Assert.True(Required<bool>(response["success"]));
            Assert.NotEmpty((JArray)response.SelectToken("body.variables")!);
        }

        [Fact]
        public void Scopes_and_parent_variables_are_loaded_lazily()
        {
            var fixture = Fixture();
            AttachAndStop(fixture);
            Run(
                fixture.Session,
                Request("threads", new { }));
            var stackTrace = Run(
                fixture.Session,
                Request(
                    "stackTrace",
                    new { threadId = 1, startFrame = 0, levels = 20 }));
            var frameId = Required<int>(
                Response(stackTrace, "stackTrace")
                    .SelectToken("body.stackFrames[0].id"));

            var scopes = Run(
                fixture.Session,
                Request("scopes", new { frameId }));

            Assert.Equal(0, fixture.Backend.VariablesCount);
            var localsReference = Required<int>(
                Response(scopes, "scopes")
                    .SelectToken("body.scopes[0].variablesReference"));

            var variables = Run(
                fixture.Session,
                Request(
                    "variables",
                    new { variablesReference = localsReference }));

            Assert.Equal(1, fixture.Backend.VariablesCount);
            var playerReference = Required<int>(
                Response(variables, "variables")
                    .SelectToken("body.variables[1].variablesReference"));
            Assert.True(playerReference > 0);
            Assert.Equal(1, fixture.Backend.VariablesCount);

            Run(
                fixture.Session,
                Request(
                    "variables",
                    new { variablesReference = playerReference }));

            Assert.Equal(2, fixture.Backend.VariablesCount);
        }

        [Fact]
        public async System.Threading.Tasks.Task Inspection_requests_follow_protocol_order()
        {
            var fixture = Fixture();
            AttachAndStop(fixture);
            Run(fixture.Session, Request("threads", new { }));
            var stackTrace = Run(
                fixture.Session,
                Request(
                    "stackTrace",
                    new { threadId = 1, startFrame = 0, levels = 20 }));
            var frameId = Required<int>(
                Response(stackTrace, "stackTrace")
                    .SelectToken("body.stackFrames[0].id"));
            fixture.Backend.EvaluateEnteredSignal =
                new System.Threading.ManualResetEventSlim();
            fixture.Backend.ContinueEvaluateSignal =
                new System.Threading.ManualResetEventSlim();
            System.Threading.Tasks.Task<IReadOnlyList<JObject>> run =
                System.Threading.Tasks.Task.Run(
                    () => Run(
                        fixture.Session,
                        Request(
                            "evaluate",
                            new
                            {
                                frameId,
                                expression = "slow.Getter",
                                context = "hover",
                            }),
                        Request("next", new { threadId = 1 })));
            try
            {
                Assert.Equal(0, fixture.Backend.StepOverCount);
            }
            finally
            {
                fixture.Backend.ContinueEvaluateSignal.Set();
            }

            var messages = await run;
            Assert.True(Required<bool>(
                Response(messages, "next")["success"]));
            Assert.Equal(1, fixture.Backend.StepOverCount);
        }

        [Fact]
        public void Stack_trace_omits_source_for_unavailable_frame()
        {
            var fixture = Fixture();
            fixture.Backend.Frames.Insert(
                0,
                new BackendStackFrame(
                    3000,
                    42,
                    "UnityEngine.PlayerLoop",
                    string.Empty,
                    0,
                    1));

            AttachAndStop(fixture);
            var messages = Run(
                fixture.Session,
                Request("threads", new { }),
                Request(
                    "stackTrace",
                    new { threadId = 1, startFrame = 0, levels = 20 }));

            var frames = (JArray)Response(messages, "stackTrace")
                .SelectToken("body.stackFrames")!;
            var unavailable = frames[0]!;
            Assert.Equal(
                "UnityEngine.PlayerLoop",
                Required<string>(unavailable["name"]));
            Assert.Equal(
                "subtle",
                Required<string>(unavailable["presentationHint"]));
            Assert.Null(unavailable["source"]);
            Assert.Equal(
                Path.GetFullPath(fixture.SourcePath),
                Path.GetFullPath(Required<string>(
                    frames[1]!.SelectToken("source.path"))),
                ignoreCase: true);
        }

        [Theory]
        [InlineData("hover")]
        [InlineData("watch")]
        [InlineData("repl")]
        public void Supported_evaluation_context_reaches_backend(
            string context)
        {
            var fixture = Fixture();
            AttachAndStop(fixture);
            var messages = Run(
                fixture.Session,
                Request("threads", new { }),
                Request(
                    "stackTrace",
                    new { threadId = 1, startFrame = 0, levels = 20 }),
                Request(
                    "evaluate",
                    new
                    {
                        frameId = 1,
                        expression = "player.Health",
                        context,
                    }));

            Assert.True(Required<bool>(
                Response(messages, "evaluate")["success"]));
            Assert.Equal(1, fixture.Backend.EvaluateCount);
            Assert.Equal("player.Health", fixture.Backend.LastExpression);
        }

        [Fact]
        public void Legacy_attach_flag_does_not_change_built_in_evaluation()
        {
            var fixture = Fixture();
            AttachAndStop(fixture, false);
            var messages = Run(
                fixture.Session,
                Request("threads", new { }),
                Request(
                    "stackTrace",
                    new { threadId = 1, startFrame = 0, levels = 20 }),
                Request("scopes", new { frameId = 1 }),
                Request("variables", new { variablesReference = 1 }),
                Request(
                    "evaluate",
                    new
                    {
                        frameId = 1,
                        expression = "player.Health",
                        context = "hover",
                    }));

            Assert.True(Required<bool>(
                Response(messages, "evaluate")["success"]));
            Assert.Equal(1, fixture.Backend.ScopesCount);
            Assert.Equal(1, fixture.Backend.VariablesCount);
            Assert.Equal(1, fixture.Backend.EvaluateCount);

            var watch = Run(
                fixture.Session,
                Request(
                    "evaluate",
                    new
                    {
                        frameId = 1,
                        expression = "player.Health",
                        context = "watch",
                    }));

            Assert.True(Required<bool>(
                Response(watch, "evaluate")["success"]));
            Assert.Equal(2, fixture.Backend.EvaluateCount);
        }

        [Fact]
        public void Unknown_evaluation_context_is_rejected_without_backend_call()
        {
            var fixture = Fixture();
            AttachAndStop(fixture);
            var messages = Run(
                fixture.Session,
                Request("threads", new { }),
                Request(
                    "stackTrace",
                    new { threadId = 1, startFrame = 0, levels = 20 }),
                Request(
                    "evaluate",
                    new
                    {
                        frameId = 1,
                        expression = "SECRET_EXPRESSION",
                        context = "clipboard",
                    }));

            var response = Response(messages, "evaluate");
            Assert.False(Required<bool>(response["success"]));
            Assert.Contains(
                "not supported",
                Required<string>(response["message"]));
            Assert.DoesNotContain(
                "SECRET_EXPRESSION",
                Required<string>(response["message"]));
            Assert.Equal(0, fixture.Backend.EvaluateCount);
        }

        [Fact]
        public void Dap_does_not_own_backend_handle_lifetime()
        {
            var fixture = Fixture();
            AttachAndStop(fixture);
            Run(
                fixture.Session,
                Request("threads", new { }),
                Request(
                    "stackTrace",
                    new { threadId = 1, startFrame = 0, levels = 20 }));

            Run(
                fixture.Session,
                Request("continue", new { threadId = 1 }));
            fixture.Backend.RaiseContinued();
            var afterContinue = Run(
                fixture.Session,
                Request("scopes", new { frameId = 1 }));
            Assert.True(Required<bool>(
                Response(afterContinue, "scopes")["success"]));

            var scopesBeforeNextStop = fixture.Backend.ScopesCount;
            fixture.Backend.RaiseStopped(
                new BackendStoppedEventArgs(
                    BackendStopReason.Breakpoint,
                    42,
                    null));
            var afterNextStop = Run(
                fixture.Session,
                Request("scopes", new { frameId = 1 }));
            var response = Response(afterNextStop, "scopes");
            Assert.True(Required<bool>(response["success"]));
            Assert.NotEmpty(response["body"]!["scopes"]!);
            Assert.Equal(
                scopesBeforeNextStop + 1,
                fixture.Backend.ScopesCount);
        }

        [Fact]
        public void Inspection_requests_after_resume_are_not_dap_state_gated()
        {
            var fixture = Fixture();
            AttachAndStop(fixture);
            Run(
                fixture.Session,
                Request("threads", new { }),
                Request(
                    "stackTrace",
                    new { threadId = 1, startFrame = 0, levels = 20 }),
                Request("scopes", new { frameId = 1 }));
            var stackTraceCount = fixture.Backend.StackTraceCount;
            var scopesCount = fixture.Backend.ScopesCount;
            var variablesCount = fixture.Backend.VariablesCount;
            var evaluateCount = fixture.Backend.EvaluateCount;

            var messages = Run(
                fixture.Session,
                Request("stepIn", new { threadId = 1 }),
                Request(
                    "stackTrace",
                    new { threadId = 1, startFrame = 0, levels = 20 }),
                Request("scopes", new { frameId = 1 }),
                Request("variables", new { variablesReference = 1 }),
                Request(
                    "evaluate",
                    new
                    {
                        frameId = 1,
                        expression = "player.Health",
                        context = "hover",
                    }));

            Assert.True(Required<bool>(
                Response(messages, "stepIn")["success"]));
            Assert.All(
                new[] { "stackTrace", "scopes", "variables", "evaluate" },
                command =>
                {
                    var response = Response(messages, command);
                    Assert.True(Required<bool>(response["success"]));
                });
            Assert.True(fixture.Backend.StackTraceCount > stackTraceCount);
            Assert.True(fixture.Backend.ScopesCount > scopesCount);
            Assert.True(fixture.Backend.VariablesCount > variablesCount);
            Assert.True(fixture.Backend.EvaluateCount > evaluateCount);
        }

        [Fact]
        public void Running_mono_backend_stack_trace_returns_empty_frames_and_keeps_unknown_thread_error()
        {
            var workspace = FindWorkspace();
            var sourcePath = Path.Combine(
                workspace,
                "adapter",
                "src",
                "UnityDebugger.Adapter",
                "Program.cs");
            var facade = new FakeSoftDebuggerSessionFacade
            {
                IsRunning = true,
            };
            facade.Threads.Add(new BackendThread(42, "Main Thread"));
            facade.Frames.Add(
                new BackendStackFrame(
                    3001,
                    42,
                    "Player.Update()",
                    sourcePath.Replace('\\', '/'),
                    27,
                    3));
            var session = new UnityDebugSession(
                () => new MonoDebuggingBackend(() => facade));

            Run(
                session,
                Initialize(),
                Attach(workspace),
                Request("threads", new { }));

            var runningMessages = Run(
                session,
                Request(
                    "stackTrace",
                    new { threadId = 1, startFrame = 0, levels = 20 }));
            var runningResponse = Response(runningMessages, "stackTrace");
            Assert.True(Required<bool>(runningResponse["success"]));
            Assert.Empty((JArray)runningResponse.SelectToken("body.stackFrames")!);
            Assert.Equal(
                0,
                Required<int>(runningResponse.SelectToken("body.totalFrames")));
            Assert.Equal(0, facade.GetStackTraceCount);

            var unknownThreadMessages = Run(
                session,
                Request(
                    "stackTrace",
                    new { threadId = 999, startFrame = 0, levels = 20 }));
            Assert.False(Required<bool>(
                Response(unknownThreadMessages, "stackTrace")["success"]));
            Assert.Equal(0, facade.GetStackTraceCount);

            facade.IsRunning = false;
            var stoppedMessages = Run(
                session,
                Request(
                    "stackTrace",
                    new { threadId = 1, startFrame = 0, levels = 20 }));
            var stoppedResponse = Response(stoppedMessages, "stackTrace");
            Assert.True(Required<bool>(stoppedResponse["success"]));
            Assert.Single((JArray)stoppedResponse.SelectToken("body.stackFrames")!);
            Assert.Equal(
                1,
                Required<int>(stoppedResponse.SelectToken("body.totalFrames")));
            Assert.Equal(1, facade.GetStackTraceCount);
        }

        [Fact]
        public async Task Faulted_stack_trace_emits_response_then_stderr_notice_then_single_terminated_even_with_async_target_exited()
        {
            var workspace = FindWorkspace();
            var facade = new FakeSoftDebuggerSessionFacade();
            facade.Threads.Add(new BackendThread(42, "Main Thread"));
            facade.OnGetStackTrace = () =>
            {
                facade.IsFaulted = true;
                // Simulate async TargetExited arriving during ForceDisconnect.
                facade.RaiseTargetExited();
                throw new BackendFaultedException(
                    "stackTrace",
                    ForceDisconnectOutcome.Succeeded,
                    triggeredIsolation: true,
                    "Stack trace timed out.");
            };

            using (var logWriter = new StringWriter())
            using (var diagnosticLog = new DiagnosticLog(
                logWriter,
                new PathRedactor(null, workspace)))
            {
                var session = new UnityDebugSession(
                    () => new MonoDebuggingBackend(() => facade),
                    diagnosticLog);

                await RunAsync(session, Initialize(), Attach(workspace));
                facade.IsRunning = false;
                facade.RaiseTargetStopped(
                    new BackendStoppedEventArgs(
                        BackendStopReason.Breakpoint,
                        42,
                        null));
                await RunAsync(session, Request("threads", new { }));

                var messages = await RunAsync(
                    session,
                    items => items.Any(
                        item =>
                            OptionalText(item["type"]) == "event" &&
                            OptionalText(item["event"]) == "terminated"),
                    Request(
                        "stackTrace",
                        new { threadId = 1, startFrame = 0, levels = 20 }));

                var responseIndex = FindMessageIndex(
                    messages,
                    item =>
                        OptionalText(item["type"]) == "response" &&
                        OptionalText(item["command"]) == "stackTrace");
                var outputIndex = FindMessageIndex(
                    messages,
                    item =>
                        OptionalText(item["type"]) == "event" &&
                        OptionalText(item["event"]) == "output" &&
                        OptionalText(item.SelectToken("body.category")) ==
                            "stderr");
                var terminatedIndex = FindMessageIndex(
                    messages,
                    item =>
                        OptionalText(item["type"]) == "event" &&
                        OptionalText(item["event"]) == "terminated");

                Assert.Equal(1, facade.GetStackTraceCount);
                Assert.True(responseIndex >= 0);
                Assert.True(outputIndex > responseIndex);
                Assert.True(terminatedIndex > outputIndex);

                var stackResponse = messages[responseIndex];
                Assert.True(Required<bool>(stackResponse["success"]));
                Assert.Empty(
                    (JArray)stackResponse.SelectToken("body.stackFrames")!);

                var outputText = Required<string>(
                    messages[outputIndex].SelectToken("body.output"));
                Assert.Contains("stackTrace", outputText);
                Assert.Contains("No process exit command was sent", outputText);
                Assert.Contains("could not be verified", outputText);

                Assert.Single(
                    messages,
                    item =>
                        OptionalText(item["type"]) == "event" &&
                        OptionalText(item["event"]) == "terminated");

                var disconnectMessages = await RunAsync(
                    session,
                    Request("disconnect", new { }));
                Assert.DoesNotContain(
                    disconnectMessages,
                    item =>
                        OptionalText(item["type"]) == "event" &&
                        OptionalText(item["event"]) == "terminated");

                var diagnostics = logWriter.ToString();
                Assert.Contains("inspection.faulted.stackTrace", diagnostics);
                Assert.Contains("Succeeded", diagnostics);
                Assert.DoesNotContain("stackTrace.result", diagnostics);
            }
        }

        [Fact]
        public async Task Faulted_threads_with_timed_out_force_disconnect_orders_response_output_terminated()
        {
            var workspace = FindWorkspace();
            var facade = new FakeSoftDebuggerSessionFacade();
            facade.OnGetThreads = () =>
            {
                facade.IsFaulted = true;
                throw new BackendFaultedException(
                    "threads",
                    ForceDisconnectOutcome.TimedOut,
                    triggeredIsolation: true,
                    "Threads timed out.");
            };

            using (var logWriter = new StringWriter())
            using (var diagnosticLog = new DiagnosticLog(
                logWriter,
                new PathRedactor(null, workspace)))
            {
                var session = new UnityDebugSession(
                    () => new MonoDebuggingBackend(() => facade),
                    diagnosticLog);

                await RunAsync(session, Initialize(), Attach(workspace));

                var messages = await RunAsync(
                    session,
                    items => items.Any(
                        item =>
                            OptionalText(item["type"]) == "event" &&
                            OptionalText(item["event"]) == "terminated"),
                    Request("threads", new { }));

                var responseIndex = FindMessageIndex(
                    messages,
                    item =>
                        OptionalText(item["type"]) == "response" &&
                        OptionalText(item["command"]) == "threads");
                var outputIndex = FindMessageIndex(
                    messages,
                    item =>
                        OptionalText(item["type"]) == "event" &&
                        OptionalText(item["event"]) == "output" &&
                        OptionalText(item.SelectToken("body.category")) ==
                            "stderr");
                var terminatedIndex = FindMessageIndex(
                    messages,
                    item =>
                        OptionalText(item["type"]) == "event" &&
                        OptionalText(item["event"]) == "terminated");

                Assert.True(responseIndex >= 0);
                Assert.True(outputIndex > responseIndex);
                Assert.True(terminatedIndex > outputIndex);
                Assert.False(Required<bool>(messages[responseIndex]["success"]));

                var outputText = Required<string>(
                    messages[outputIndex].SelectToken("body.output"));
                Assert.Contains("threads", outputText);
                Assert.Contains("TimedOut", outputText);
                Assert.Contains("could not be verified", outputText);

                var diagnostics = logWriter.ToString();
                Assert.Contains("inspection.faulted.threads", diagnostics);
                Assert.Contains("TimedOut", diagnostics);
            }
        }

        [Fact]
        public async Task Normal_empty_stack_trace_while_running_is_distinguished_from_faulted_isolation()
        {
            var workspace = FindWorkspace();
            var facade = new FakeSoftDebuggerSessionFacade
            {
                IsRunning = true,
            };
            facade.Threads.Add(new BackendThread(42, "Main Thread"));

            using (var logWriter = new StringWriter())
            using (var diagnosticLog = new DiagnosticLog(
                logWriter,
                new PathRedactor(null, workspace)))
            {
                var session = new UnityDebugSession(
                    () => new MonoDebuggingBackend(() => facade),
                    diagnosticLog);

                await RunAsync(session, Initialize(), Attach(workspace));
                await RunAsync(session, Request("threads", new { }));

                var messages = await RunAsync(
                    session,
                    Request(
                        "stackTrace",
                        new { threadId = 1, startFrame = 0, levels = 20 }));

                var response = Response(messages, "stackTrace");
                Assert.True(Required<bool>(response["success"]));
                Assert.Empty((JArray)response.SelectToken("body.stackFrames")!);
                Assert.DoesNotContain(
                    messages,
                    item =>
                        OptionalText(item["type"]) == "event" &&
                        OptionalText(item["event"]) == "terminated");
                Assert.DoesNotContain(
                    messages,
                    item =>
                        OptionalText(item["type"]) == "event" &&
                        OptionalText(item["event"]) == "output" &&
                        OptionalText(item.SelectToken("body.category")) ==
                            "stderr");

                var diagnostics = logWriter.ToString();
                Assert.Contains("stackTrace.result", diagnostics);
                Assert.DoesNotContain("inspection.faulted.", diagnostics);
            }
        }

        [Fact]
        public async Task Late_breakpoint_status_events_after_fault_are_suppressed()
        {
            var fixture = Fixture();
            fixture.Backend.BindAsPending = true;
            fixture.Backend.StackTraceException = new BackendFaultedException(
                "stackTrace",
                ForceDisconnectOutcome.Succeeded,
                triggeredIsolation: true);

            AttachAndStop(fixture);

            var setupMessages = Run(
                fixture.Session,
                Request("threads", new { }),
                Request(
                    "setBreakpoints",
                    new
                    {
                        source = new { path = fixture.SourcePath },
                        breakpoints = new[] { new { line = 27 } },
                    }),
                Request(
                    "setFunctionBreakpoints",
                    new
                    {
                        breakpoints = new[] { new { name = "Player.Update" } },
                    }));

            Assert.True(Required<bool>(
                Response(setupMessages, "setBreakpoints")["success"]));
            Assert.True(Required<bool>(
                Response(setupMessages, "setFunctionBreakpoints")["success"]));

            var breakpointManagerField = typeof(UnityDebugSession).GetField(
                "breakpointManager",
                System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.NonPublic)!;
            var functionBreakpointManagerField = typeof(UnityDebugSession).GetField(
                "functionBreakpointManager",
                System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.NonPublic)!;
            var onManagedBpChanged = typeof(UnityDebugSession).GetMethod(
                "OnManagedBreakpointChanged",
                System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.NonPublic)!;
            var onManagedFnBpChanged = typeof(UnityDebugSession).GetMethod(
                "OnManagedFunctionBreakpointChanged",
                System.Reflection.BindingFlags.Instance |
                System.Reflection.BindingFlags.NonPublic)!;

            var capturedBpManager = breakpointManagerField.GetValue(fixture.Session);
            var capturedFnBpManager = functionBreakpointManagerField.GetValue(fixture.Session);

            // Trigger inspection fault which transitions session to faulted/terminated.
            using (var input = new MemoryStream())
            using (var output = new SynchronizedMemoryStream())
            {
                var request = Request(
                    "stackTrace",
                    new { threadId = 1, startFrame = 0, levels = 20 });
                var json = request.ToString(Formatting.None);
                var body = Encoding.UTF8.GetBytes(json);
                var header = Encoding.ASCII.GetBytes(
                    $"Content-Length: {body.Length}\r\n\r\n");
                input.Write(header, 0, header.Length);
                input.Write(body, 0, body.Length);
                input.Position = 0;

                await fixture.Session.Start(input, output);

                // Simulate late status callbacks arriving right after fault/termination
                // (e.g., from a thread that had already exited BreakpointManager.bindingLock).
                fixture.Backend.RaiseBreakpointChanged(
                    new BackendBreakpointChangedEventArgs(
                        new BackendBoundBreakpoint(1, true, 27, null)));
                onManagedBpChanged.Invoke(
                    fixture.Session,
                    new object?[]
                    {
                        capturedBpManager,
                        new UnityDebugger.Adapter.Breakpoints.ManagedBreakpointChangedEventArgs(
                            new UnityDebugger.Adapter.Breakpoints.ManagedBreakpoint(
                                1,
                                fixture.SourcePath,
                                27,
                                null,
                                null,
                                null,
                                1,
                                true,
                                null)),
                    });
                onManagedFnBpChanged.Invoke(
                    fixture.Session,
                    new object?[]
                    {
                        capturedFnBpManager,
                        new UnityDebugger.Adapter.Breakpoints.ManagedFunctionBreakpointChangedEventArgs(
                            new UnityDebugger.Adapter.Breakpoints.ManagedFunctionBreakpoint(
                                2,
                                "Player.Update",
                                true,
                                null)),
                    });

                var messages = ParseMessages(output.Snapshot());
                Assert.Contains(
                    messages,
                    item =>
                        OptionalText(item["type"]) == "event" &&
                        OptionalText(item["event"]) == "terminated");
                Assert.DoesNotContain(
                    messages,
                    item =>
                        OptionalText(item["type"]) == "event" &&
                        OptionalText(item["event"]) == "breakpoint");
            }
        }

        private static InspectionFixture Fixture()
        {
            var workspace = FindWorkspace();
            var sourcePath = Path.Combine(
                workspace,
                "adapter",
                "src",
                "UnityDebugger.Adapter",
                "Program.cs");
            var backend = new FakeDebuggerBackend();
            backend.Threads.Add(new BackendThread(42, "Main Thread"));
            backend.Threads.Add(
                new BackendThread((long)int.MaxValue + 200L, "Worker"));
            backend.Frames.Add(
                new BackendStackFrame(
                    3001,
                    42,
                    "Player.Update()",
                    sourcePath.Replace('\\', '/'),
                    27,
                    3));
            backend.Scopes.Add(
                new BackendScope("Locals", 9001, false));

            var variables = new List<BackendVariable>
            {
                new BackendVariable("health", "42", "System.Int32", 0),
                new BackendVariable("player", "{Player}", "Player", 9002),
            };
            for (var index = 0; index < 100; index++)
            {
                variables.Add(
                    new BackendVariable(
                        "extra" + index,
                        index.ToString(),
                        "System.Int32",
                        0));
            }
            backend.VariablesByReference[9001] = variables;
            backend.VariablesByReference[9002] = new[]
            {
                new BackendVariable(
                    "Name",
                    "\"Hero\"",
                    "System.String",
                    0),
            };
            backend.VariablesByReference[9003] = new[]
            {
                new BackendVariable(
                    "Value",
                    "42",
                    "System.Int32",
                    0),
            };
            backend.EvaluationResult =
                new BackendEvaluationResult("42", "System.Int32", 9003);
            return new InspectionFixture(
                backend,
                new UnityDebugSession(() => backend),
                workspace,
                sourcePath);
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
            Request(
                "initialize",
                new
                {
                    linesStartAt1 = true,
                    pathFormat = "path",
                });

        private static JObject Attach(
            string workspace,
            bool? enableImplicitEvaluation = null)
        {
            var request = Request(
                "attach",
                new
                {
                    __processId = 1234,
                    __host = "127.0.0.1",
                    __port = 56234,
                    __workspaceRoot = workspace,
                    __projectVersion = "2022.3.62t11",
                });
            if (enableImplicitEvaluation.HasValue)
            {
                request["arguments"]!["__enableImplicitEvaluation"] =
                    enableImplicitEvaluation.Value;
            }
            return request;
        }

        private static void AttachAndStop(
            InspectionFixture fixture,
            bool? enableImplicitEvaluation = null)
        {
            Run(
                fixture.Session,
                Initialize(),
                Attach(fixture.Workspace, enableImplicitEvaluation));
            fixture.Backend.RaiseStopped(
                new BackendStoppedEventArgs(
                    BackendStopReason.Breakpoint,
                    42,
                    null));
        }

        private static JObject Request(string command, object arguments) =>
            JObject.FromObject(
                new
                {
                    seq = 1,
                    type = "request",
                    command,
                    arguments,
                });

        private static JObject Response(
            IReadOnlyList<JObject> messages,
            string command) =>
            Responses(messages, command).Single();

        private static IReadOnlyList<JObject> Responses(
            IReadOnlyList<JObject> messages,
            string command) =>
            messages.Where(
                item =>
                    OptionalText(item["type"]) == "response" &&
                    OptionalText(item["command"]) == command)
                .ToArray();

        private static string? OptionalText(JToken? token) =>
            token?.Value<string>();

        private static T Required<T>(JToken? token)
        {
            if (token == null)
                throw new InvalidDataException("Required DAP field missing.");
            return token.Value<T>()!;
        }

        private static int FindMessageIndex(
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

        private static Task<IReadOnlyList<JObject>> RunAsync(
            UnityDebugSession session,
            params JObject[] requests) =>
            RunAsync(session, (Func<IReadOnlyList<JObject>, bool>?)null, requests);

        private static async Task<IReadOnlyList<JObject>> RunAsync(
            UnityDebugSession session,
            Func<IReadOnlyList<JObject>, bool>? until,
            params JObject[] requests)
        {
            using (var input = new MemoryStream())
            using (var output = new SynchronizedMemoryStream())
            {
                foreach (var request in requests)
                {
                    var json = request.ToString(Formatting.None);
                    var body = Encoding.UTF8.GetBytes(json);
                    var header = Encoding.ASCII.GetBytes(
                        $"Content-Length: {body.Length}\r\n\r\n");
                    input.Write(header, 0, header.Length);
                    input.Write(body, 0, body.Length);
                }
                input.Position = 0;
                await session.Start(input, output).ConfigureAwait(false);
                var deadline = DateTime.UtcNow.AddSeconds(10);
                while (true)
                {
                    var snapshot = ParseMessages(output.Snapshot());
                    var hasResponses = snapshot.Count(
                        message =>
                            OptionalText(message["type"]) == "response") >=
                        requests.Length;
                    if (hasResponses && (until == null || until(snapshot)))
                        return snapshot;
                    Assert.True(
                        DateTime.UtcNow < deadline,
                        "Timed out waiting for asynchronous DAP responses. " +
                        "Received: [" +
                        string.Join(
                            ", ",
                            snapshot.Select(FormatMessageSummary)) +
                        "]");
                    await Task.Yield();
                }
            }
        }

        private static string FormatMessageSummary(JObject message)
        {
            var type = OptionalText(message["type"]) ?? "?";
            var name = OptionalText(message["command"]) ??
                OptionalText(message["event"]) ??
                "?";
            var success = message["success"];
            return success == null
                ? $"{type}:{name}"
                : $"{type}:{name}(success={success})";
        }

        private static IReadOnlyList<JObject> Run(
            UnityDebugSession session,
            params JObject[] requests)
        {
            using (var input = new MemoryStream())
            using (var output = new SynchronizedMemoryStream())
            {
                foreach (var request in requests)
                {
                    var json = request.ToString(Formatting.None);
                    var body = Encoding.UTF8.GetBytes(json);
                    var header = Encoding.ASCII.GetBytes(
                        $"Content-Length: {body.Length}\r\n\r\n");
                    input.Write(header, 0, header.Length);
                    input.Write(body, 0, body.Length);
                }
                input.Position = 0;
                session.Start(input, output).GetAwaiter().GetResult();
                Assert.True(
                    System.Threading.SpinWait.SpinUntil(
                        () => ParseMessages(output.Snapshot()).Count(
                            message =>
                                OptionalText(message["type"]) ==
                                "response") >= requests.Length,
                        TimeSpan.FromSeconds(10)),
                    "Timed out waiting for asynchronous DAP responses.");
                return ParseMessages(output.Snapshot());
            }
        }

        private static IReadOnlyList<JObject> ParseMessages(byte[] bytes)
        {
            var messages = new List<JObject>();
            var offset = 0;
            while (offset < bytes.Length)
            {
                var headerEnd = FindHeaderEnd(bytes, offset);
                var header = Encoding.ASCII.GetString(
                    bytes,
                    offset,
                    headerEnd - offset);
                var length = int.Parse(
                    header.Substring("Content-Length: ".Length));
                var bodyStart = headerEnd + 4;
                messages.Add(
                    JObject.Parse(
                        Encoding.UTF8.GetString(
                            bytes,
                            bodyStart,
                            length)));
                offset = bodyStart + length;
            }
            return messages;
        }

        private static int FindHeaderEnd(byte[] bytes, int start)
        {
            for (var index = start; index <= bytes.Length - 4; index++)
            {
                if (
                    bytes[index] == '\r' &&
                    bytes[index + 1] == '\n' &&
                    bytes[index + 2] == '\r' &&
                    bytes[index + 3] == '\n')
                {
                    return index;
                }
            }
            throw new InvalidDataException("DAP header terminator missing.");
        }

        private sealed class InspectionFixture
        {
            public InspectionFixture(
                FakeDebuggerBackend backend,
                UnityDebugSession session,
                string workspace,
                string sourcePath)
            {
                Backend = backend;
                Session = session;
                Workspace = workspace;
                SourcePath = sourcePath;
            }

            public FakeDebuggerBackend Backend { get; }
            public UnityDebugSession Session { get; }
            public string Workspace { get; }
            public string SourcePath { get; }
        }

        private sealed class SynchronizedMemoryStream : MemoryStream
        {
            private readonly object sync = new object();

            public override void Write(byte[] buffer, int offset, int count)
            {
                lock (sync)
                {
                    base.Write(buffer, offset, count);
                }
            }

            public byte[] Snapshot()
            {
                lock (sync)
                {
                    return base.ToArray();
                }
            }
        }
    }
}
