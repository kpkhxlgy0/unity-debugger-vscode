using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Serialization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Text;
using UnityDebugger.Adapter.Backend;
using Xunit;
using Xunit.Abstractions;

namespace UnityDebugger.Adapter.Tests.Backend
{
    public sealed class NestedTypeBreakpointTests
    {
        private readonly ITestOutputHelper output;

        public NestedTypeBreakpointTests(ITestOutputHelper output)
        {
            this.output = output;
        }

        [MonoFact]
        public void UnexecutedNestedTypeSourceBreakpointsBindImmediatelyAndHitOnce()
        {
            using (var probe = new NestedTypeMonoProbe())
            {
                var stop0 = probe.StartAndWaitFirstStop();
                Assert.Equal(probe.EntryLine, probe.GetTopSourceLine(stop0.ThreadId, probe.HostSourcePath));

                var innerBp = probe.BindSourceBreakpoint(10, probe.HostSourcePath, probe.InnerLine);
                var deepBp = probe.BindSourceBreakpoint(11, probe.HostSourcePath, probe.DeepLine);

                Assert.True(innerBp.Verified, $"Expected nested Inner breakpoint to bind immediately, got message: {innerBp.Message}");
                Assert.True(deepBp.Verified, $"Expected deeply nested Deep breakpoint to bind immediately, got message: {deepBp.Message}");
                Assert.Equal(1, probe.GetActiveRequestCount(innerBp.Id));
                Assert.Equal(1, probe.GetActiveRequestCount(deepBp.Id));

                var stop1 = probe.ContinueAndWaitStop();
                Assert.Equal(probe.InnerLine, probe.GetTopSourceLine(stop1.ThreadId, probe.HostSourcePath));
                Assert.Equal(new[] { innerBp.Id }, stop1.BreakpointIds);

                var stop2 = probe.ContinueAndWaitStop();
                Assert.Equal(probe.DeepLine, probe.GetTopSourceLine(stop2.ThreadId, probe.HostSourcePath));
                Assert.Equal(new[] { deepBp.Id }, stop2.BreakpointIds);

                // Even after TypeLoad events for Inner and Deep, no duplicate EventRequests may exist.
                Assert.Equal(1, probe.GetActiveRequestCount(innerBp.Id));
                Assert.Equal(1, probe.GetActiveRequestCount(deepBp.Id));

                var extraStop = probe.ContinueAndWaitStopOrExit();
                Assert.Null(extraStop);
            }
        }

        [MonoFact]
        public void PendingNestedAndOuterBreakpointsResolveOnTypeLoadAfterAttach()
        {
            using (var probe = new NestedTypeMonoProbe("plugin"))
            {
                var stop0 = probe.StartAndWaitFirstStop();
                Assert.Equal(probe.EntryLine, probe.GetTopSourceLine(stop0.ThreadId, probe.HostSourcePath));

                var pluginOuterBp = probe.BindSourceBreakpoint(20, probe.PluginSourcePath, probe.PluginOuterLine);
                var pluginInnerBp = probe.BindSourceBreakpoint(21, probe.PluginSourcePath, probe.PluginInnerLine);
                var pluginInnerFnBp = probe.BindFunctionBreakpoint(22, "DynamicPluginNs.PluginOuter.PluginInner.Execute");

                Assert.False(pluginOuterBp.Verified);
                Assert.False(pluginInnerBp.Verified);
                Assert.False(pluginInnerFnBp.Verified);

                var stop1 = probe.ContinueAndWaitStop();
                Assert.Equal(probe.PluginOuterLine, probe.GetTopSourceLine(stop1.ThreadId, probe.PluginSourcePath));
                Assert.True(probe.IsBreakpointVerified(pluginOuterBp.Id));
                Assert.Equal(1, probe.GetActiveRequestCount(pluginOuterBp.Id));

                var stop2 = probe.ContinueAndWaitStop();
                var line2 = probe.GetTopSourceLine(stop2.ThreadId, probe.PluginSourcePath);
                Assert.True(
                    line2 == probe.PluginInnerLine || line2 == probe.PluginInnerEntryLine,
                    $"Expected stop in PluginInner.Execute (line {probe.PluginInnerEntryLine} or {probe.PluginInnerLine}), got line {line2}.");
                Assert.True(probe.IsBreakpointVerified(pluginInnerBp.Id));
                Assert.True(probe.IsBreakpointVerified(pluginInnerFnBp.Id));
                Assert.Equal(1, probe.GetActiveRequestCount(pluginInnerBp.Id));
                Assert.Equal(1, probe.GetActiveRequestCount(pluginInnerFnBp.Id));

                if (line2 != probe.PluginInnerLine)
                {
                    var stop3 = probe.ContinueAndWaitStop();
                    Assert.Equal(probe.PluginInnerLine, probe.GetTopSourceLine(stop3.ThreadId, probe.PluginSourcePath));
                }

                var extraStop = probe.ContinueAndWaitStopOrExit();
                Assert.Null(extraStop);
            }
        }

        [MonoFact]
        public void AssemblyLoadFromBytesAndDynamicMethodCallHitNestedBreakpoint()
        {
            using (var probe = new NestedTypeMonoProbe("bytes-dyn"))
            {
                var stop0 = probe.StartAndWaitFirstStop();
                Assert.Equal(probe.EntryLine, probe.GetTopSourceLine(stop0.ThreadId, probe.HostSourcePath));

                var bytesInnerBp = probe.BindSourceBreakpoint(25, probe.PluginSourcePath, probe.PluginInnerLine);
                var bytesInnerFnBp = probe.BindFunctionBreakpoint(26, "DynamicPluginNs.PluginOuter.PluginInner.Execute");

                Assert.False(bytesInnerBp.Verified);
                Assert.False(bytesInnerFnBp.Verified);

                // DynamicPlugin.dll is loaded via Assembly.Load(byte[], byte[]) and invoked via DynamicMethod IL emit.
                var stop1 = probe.ContinueAndWaitStop();
                var line1 = probe.GetTopSourceLine(stop1.ThreadId, probe.PluginSourcePath);
                Assert.True(
                    line1 == probe.PluginInnerEntryLine || line1 == probe.PluginInnerLine,
                    $"Expected stop in PluginInner.Execute invoked by DynamicMethod, got line {line1}.");
                Assert.True(probe.IsBreakpointVerified(bytesInnerBp.Id));
                Assert.True(probe.IsBreakpointVerified(bytesInnerFnBp.Id));
                Assert.Equal(1, probe.GetActiveRequestCount(bytesInnerBp.Id));
                Assert.Equal(1, probe.GetActiveRequestCount(bytesInnerFnBp.Id));

                if (line1 != probe.PluginInnerLine)
                {
                    var stop2 = probe.ContinueAndWaitStop();
                    Assert.Equal(probe.PluginInnerLine, probe.GetTopSourceLine(stop2.ThreadId, probe.PluginSourcePath));
                }

                var extraStop = probe.ContinueAndWaitStopOrExit();
                Assert.Null(extraStop);
            }
        }

        [MonoFact]
        public void NestedTypeDefinedInDifferentSourceFileBindsAndHits()
        {
            using (var probe = new NestedTypeMonoProbe("split-file"))
            {
                var stop0 = probe.StartAndWaitFirstStop();
                Assert.Equal(probe.EntryLine, probe.GetTopSourceLine(stop0.ThreadId, probe.HostSourcePath));

                // SplitOuter is in HostFixture.cs; its nested SplitInner lives exclusively in SplitNested.cs.
                var splitInnerBp = probe.BindSourceBreakpoint(27, probe.SplitNestedSourcePath, probe.SplitNestedLine);
                Assert.True(splitInnerBp.Verified, $"Expected nested type in separate file to bind, got: {splitInnerBp.Message}");
                Assert.Equal(1, probe.GetActiveRequestCount(splitInnerBp.Id));

                var stop1 = probe.ContinueAndWaitStop();
                Assert.Equal(probe.SplitNestedLine, probe.GetTopSourceLine(stop1.ThreadId, probe.SplitNestedSourcePath));
                Assert.Equal(new[] { splitInnerBp.Id }, stop1.BreakpointIds);

                var extraStop = probe.ContinueAndWaitStopOrExit();
                Assert.Null(extraStop);
            }
        }

        [MonoFact]
        public void PreRegisteredTypeViaFunctionLookupStillResolvesPendingSourceBreakpoint()
        {
            using (var probe = new NestedTypeMonoProbe("plugin-preread"))
            {
                var stop0 = probe.StartAndWaitFirstStop();
                Assert.Equal(probe.EntryLine, probe.GetTopSourceLine(stop0.ThreadId, probe.HostSourcePath));

                // Register a pending source breakpoint for PluginInner before DynamicPlugin.dll is loaded.
                var pendingSourceBp = probe.BindSourceBreakpoint(28, probe.PluginSourcePath, probe.PluginInnerLine);
                Assert.False(pendingSourceBp.Verified);

                // Pause right after Assembly.LoadFrom(DynamicPlugin.dll) before PluginOuter/PluginInner execute.
                var afterLoadBp = probe.BindSourceBreakpoint(29, probe.HostSourcePath, probe.PluginLoadedMarkerLine);
                Assert.True(afterLoadBp.Verified);
                var loadedStop = probe.ContinueAndWaitStop();
                Assert.Equal(probe.PluginLoadedMarkerLine, probe.GetTopSourceLine(loadedStop.ThreadId, probe.HostSourcePath));

                // Trigger ProcessType(PluginOuter+PluginInner) via a FunctionBreakpoint lookup before TypeLoad runs.
                var fnLookupBp = probe.BindFunctionBreakpoint(30, "DynamicPluginNs.PluginOuter.PluginInner.Execute");
                Assert.True(fnLookupBp.Verified);

                // Remove the function breakpoint so only the previously pending source breakpoint can stop execution.
                probe.RemoveBreakpoint(fnLookupBp.Id);

                // Continuing loads/executes PluginInner; TypeLoad must NOT skip ResolveBreakpoints despite pre-registration.
                var hit = probe.ContinueAndWaitStop();
                Assert.Equal(probe.PluginInnerLine, probe.GetTopSourceLine(hit.ThreadId, probe.PluginSourcePath));
                Assert.True(probe.IsBreakpointVerified(pendingSourceBp.Id));
                Assert.Equal(1, probe.GetActiveRequestCount(pendingSourceBp.Id));
                Assert.Equal(new[] { pendingSourceBp.Id }, hit.BreakpointIds);

                var extraStop = probe.ContinueAndWaitStopOrExit();
                Assert.Null(extraStop);
            }
        }

        [MonoFact]
        public void FunctionBreakpointsOnNestedNormalOverloadedAndInvalidNamesWorkAccurately()
        {
            using (var probe = new NestedTypeMonoProbe("overload"))
            {
                var stop0 = probe.StartAndWaitFirstStop();
                Assert.Equal(probe.EntryLine, probe.GetTopSourceLine(stop0.ThreadId, probe.HostSourcePath));

                var normalFn = probe.BindFunctionBreakpoint(30, "NestedFixture.Outer.NormalAfterEntry");
                var dotNestedFn = probe.BindFunctionBreakpoint(31, "NestedFixture.Outer.Inner.Run");
                var plusDeepFn = probe.BindFunctionBreakpoint(32, "NestedFixture.Outer+Inner+Deep.DeepRun");
                var stringOverloadFn = probe.BindFunctionBreakpoint(33, "NestedFixture.Outer.Inner.Overloaded(System.String)");
                var missingFn = probe.BindFunctionBreakpoint(34, "NestedFixture.DoesNotExist.MissingMethod");
                var invalidFn = probe.BindFunctionBreakpoint(35, "NotATypeQualifiedName");

                Assert.True(normalFn.Verified, $"Normal function breakpoint lost Bound status: {normalFn.Message}");
                Assert.True(dotNestedFn.Verified, $"Dot-notation nested function breakpoint failed: {dotNestedFn.Message}");
                Assert.True(plusDeepFn.Verified, $"Plus-notation deep nested function breakpoint failed: {plusDeepFn.Message}");
                Assert.True(stringOverloadFn.Verified, $"Typed overload function breakpoint failed: {stringOverloadFn.Message}");
                Assert.Equal(1, probe.GetActiveRequestCount(stringOverloadFn.Id));
                Assert.False(missingFn.Verified);
                Assert.Equal("Function not yet found or type not loaded.", missingFn.Message);
                Assert.False(invalidFn.Verified);
                Assert.Equal("Invalid function breakpoint name.", invalidFn.Message);

                var stop1 = probe.ContinueAndWaitStop();
                Assert.Contains("NormalAfterEntry", probe.GetTopFrameName(stop1.ThreadId));

                // Overloaded(int) runs before Overloaded(string); only Overloaded(string) must hit.
                var stop2 = probe.ContinueAndWaitStop();
                var overloadFrame = probe.GetTopFrameName(stop2.ThreadId);
                Assert.Contains("Overloaded", overloadFrame);
                Assert.Contains("String", overloadFrame);
                Assert.Equal(new[] { stringOverloadFn.Id }, stop2.BreakpointIds);

                var stop3 = probe.ContinueAndWaitStop();
                Assert.Contains("Inner:Run", probe.GetTopFrameName(stop3.ThreadId));

                var stop4 = probe.ContinueAndWaitStop();
                Assert.Contains("Deep:DeepRun", probe.GetTopFrameName(stop4.ThreadId));

                var extraStop = probe.ContinueAndWaitStopOrExit();
                Assert.Null(extraStop);
            }
        }

        [MonoFact]
        public void MultiLocationDotFunctionBreakpointBindsBothMatchingTypesWhilePlusNotationLimitsToNested()
        {
            using (var probe = new NestedTypeMonoProbe("multi-both"))
            {
                var stop0 = probe.StartAndWaitFirstStop();
                Assert.Equal(probe.EntryLine, probe.GetTopSourceLine(stop0.ThreadId, probe.HostSourcePath));

                var readyBp = probe.BindSourceBreakpoint(49, probe.HostSourcePath, probe.MultiBothReadyLine);
                Assert.True(readyBp.Verified);
                var readyStop = probe.ContinueAndWaitStop();
                Assert.Equal(probe.MultiBothReadyLine, probe.GetTopSourceLine(readyStop.ThreadId, probe.HostSourcePath));

                // Both Amb.Outer.Inner (TopAmbPlugin.dll) and Amb.Outer+Inner (NestedAmbPlugin.dll) are loaded.
                var dotMultiBp = probe.BindFunctionBreakpoint(50, "Amb.Outer.Inner.Ping");
                Assert.True(dotMultiBp.Verified, $"Expected multi-location dot function BP to bind, got: {dotMultiBp.Message}");
                Assert.Equal(2, probe.GetActiveRequestCount(dotMultiBp.Id));

                // Explicit '+' restricts binding strictly to Amb.Outer+Inner.
                var plusNestedOnlyBp = probe.BindFunctionBreakpoint(51, "Amb.Outer+Inner.Ping");
                Assert.True(plusNestedOnlyBp.Verified, $"Expected explicit '+' BP to bind, got: {plusNestedOnlyBp.Message}");
                Assert.Equal(1, probe.GetActiveRequestCount(plusNestedOnlyBp.Id));

                // Remove plusNestedOnlyBp temporarily so we verify dotMultiBp alone hits BOTH locations with same ID.
                probe.RemoveBreakpoint(plusNestedOnlyBp.Id);
                Assert.Equal(0, probe.GetActiveRequestCount(plusNestedOnlyBp.Id));

                var hit1 = probe.ContinueAndWaitStop();
                Assert.Equal(new[] { dotMultiBp.Id }, hit1.BreakpointIds);
                Assert.Equal(probe.TopAmbPingEntryLine, probe.GetTopSourceLine(hit1.ThreadId, probe.TopAmbSourcePath));

                var hit2 = probe.ContinueAndWaitStop();
                Assert.Equal(new[] { dotMultiBp.Id }, hit2.BreakpointIds);
                Assert.Equal(probe.NestedAmbPingEntryLine, probe.GetTopSourceLine(hit2.ThreadId, probe.NestedAmbSourcePath));

                // Now remove dotMultiBp and verify all its requests are cleared, while explicit '+' hits only nested.
                probe.RemoveBreakpoint(dotMultiBp.Id);
                Assert.Equal(0, probe.GetActiveRequestCount(dotMultiBp.Id));

                var plusOnlyBp2 = probe.BindFunctionBreakpoint(52, "Amb.Outer+Inner.Ping");
                Assert.True(plusOnlyBp2.Verified);
                Assert.Equal(1, probe.GetActiveRequestCount(plusOnlyBp2.Id));

                // Second round calls TopAmb first (must NOT stop), then NestedAmb (must stop).
                var hit3 = probe.ContinueAndWaitStop();
                Assert.Equal(new[] { plusOnlyBp2.Id }, hit3.BreakpointIds);
                Assert.Equal(probe.NestedAmbPingEntryLine, probe.GetTopSourceLine(hit3.ThreadId, probe.NestedAmbSourcePath));

                var extraStop = probe.ContinueAndWaitStopOrExit();
                Assert.Null(extraStop);
            }
        }

        [MonoTheory]
        [InlineData(false)]
        [InlineData(true)]
        public void MultiLocationFunctionBreakpointBindsIncrementallyRegardlessOfTypeLoadOrder(bool nestedFirst)
        {
            using (var probe = new NestedTypeMonoProbe(nestedFirst ? "multi-seq-nested-first" : "multi-seq-top-first"))
            {
                var stop0 = probe.StartAndWaitFirstStop();
                Assert.Equal(probe.EntryLine, probe.GetTopSourceLine(stop0.ThreadId, probe.HostSourcePath));

                // Pause after ONLY the first matching assembly is loaded.
                var firstLoadedBp = probe.BindSourceBreakpoint(55, probe.HostSourcePath, probe.MultiSeqFirstLoadedLine);
                Assert.True(firstLoadedBp.Verified);
                var pause1 = probe.ContinueAndWaitStop();
                Assert.Equal(probe.MultiSeqFirstLoadedLine, probe.GetTopSourceLine(pause1.ThreadId, probe.HostSourcePath));

                // Register Amb.Outer.Inner.Ping while only one matching type exists -> 1 active request.
                var dotMultiBp = probe.BindFunctionBreakpoint(56, "Amb.Outer.Inner.Ping");
                Assert.True(dotMultiBp.Verified);
                Assert.Equal(1, probe.GetActiveRequestCount(dotMultiBp.Id));

                // First call hits the first loaded type.
                var hit1 = probe.ContinueAndWaitStop();
                Assert.Equal(new[] { dotMultiBp.Id }, hit1.BreakpointIds);
                var expectedFirstSource = nestedFirst ? probe.NestedAmbSourcePath : probe.TopAmbSourcePath;
                var expectedFirstLine = nestedFirst ? probe.NestedAmbPingEntryLine : probe.TopAmbPingEntryLine;
                Assert.Equal(expectedFirstLine, probe.GetTopSourceLine(hit1.ThreadId, expectedFirstSource));

                // Continuing loads the second matching assembly and calls its Ping -> must bind incrementally and hit!
                var hit2 = probe.ContinueAndWaitStop();
                Assert.Equal(new[] { dotMultiBp.Id }, hit2.BreakpointIds);
                var expectedSecondSource = nestedFirst ? probe.TopAmbSourcePath : probe.NestedAmbSourcePath;
                var expectedSecondLine = nestedFirst ? probe.TopAmbPingEntryLine : probe.NestedAmbPingEntryLine;
                Assert.Equal(expectedSecondLine, probe.GetTopSourceLine(hit2.ThreadId, expectedSecondSource));
                Assert.Equal(2, probe.GetActiveRequestCount(dotMultiBp.Id));

                var extraStop = probe.ContinueAndWaitStopOrExit();
                Assert.Null(extraStop);
            }
        }

        [MonoFact]
        public void DisabledMultiLocationFunctionBreakpointDoesNotHitNewlyLoadedMatchingTypes()
        {
            using (var probe = new NestedTypeMonoProbe("multi-seq-top-first"))
            {
                var stop0 = probe.StartAndWaitFirstStop();
                Assert.Equal(probe.EntryLine, probe.GetTopSourceLine(stop0.ThreadId, probe.HostSourcePath));

                var firstLoadedBp = probe.BindSourceBreakpoint(58, probe.HostSourcePath, probe.MultiSeqFirstLoadedLine);
                Assert.True(firstLoadedBp.Verified);
                var pause1 = probe.ContinueAndWaitStop();
                Assert.Equal(probe.MultiSeqFirstLoadedLine, probe.GetTopSourceLine(pause1.ThreadId, probe.HostSourcePath));

                var dotMultiBp = probe.BindFunctionBreakpoint(59, "Amb.Outer.Inner.Ping");
                Assert.True(dotMultiBp.Verified);
                Assert.Equal(1, probe.GetActiveRequestCount(dotMultiBp.Id));
                Assert.Equal(1, probe.GetEnabledRequestCount(dotMultiBp.Id));

                // Disable breakpoint before the first call and before the second matching assembly loads.
                probe.SetBreakpointEnabled(dotMultiBp.Id, false);
                probe.WaitUntil(() => probe.GetEnabledRequestCount(dotMultiBp.Id) == 0, TimeSpan.FromSeconds(5));

                // Neither the already-loaded type nor the newly-loaded second type may trigger a hit.
                var extraStop = probe.ContinueAndWaitStopOrExit();
                Assert.Null(extraStop);
            }
        }

        [MonoFact]
        public void MultiLocationPartialUnloadKeepsBoundUntilAllUnloadedThenRebindsOnReload()
        {
            using (var probe = new NestedTypeMonoProbe("multi-partial-unload"))
            {
                var stop0 = probe.StartAndWaitFirstStop();
                Assert.Equal(probe.EntryLine, probe.GetTopSourceLine(stop0.ThreadId, probe.HostSourcePath));

                // Same FullName (DynamicPluginNs.PluginOuter+PluginInner) loaded into TWO concurrent AppDomains.
                var multiDomainFnBp = probe.BindFunctionBreakpoint(62, "DynamicPluginNs.PluginOuter.PluginInner.Execute");
                Assert.False(multiDomainFnBp.Verified);

                var bothLoadedBp = probe.BindSourceBreakpoint(63, probe.HostSourcePath, probe.PartialUnloadBothLoadedLine);
                var afterFirstUnloadBp = probe.BindSourceBreakpoint(64, probe.HostSourcePath, probe.PartialUnloadFirstUnloadedLine);
                var afterBothUnloadedBp = probe.BindSourceBreakpoint(65, probe.HostSourcePath, probe.PartialUnloadAllUnloadedLine);
                Assert.True(bothLoadedBp.Verified);
                Assert.True(afterFirstUnloadBp.Verified);
                Assert.True(afterBothUnloadedBp.Verified);

                // Step 1: Both AppDomains load DynamicPlugin.dll -> 2 active bindings for the same FullName.
                var stopBoth = probe.ContinueAndWaitStop();
                Assert.Equal(probe.PartialUnloadBothLoadedLine, probe.GetTopSourceLine(stopBoth.ThreadId, probe.HostSourcePath));
                Assert.True(probe.IsBreakpointVerified(multiDomainFnBp.Id));
                Assert.Equal(2, probe.GetActiveRequestCount(multiDomainFnBp.Id));

                // Step 2: Unload ONLY Domain1 -> must stay Bound with 1 active request and still hit Domain2!
                var stopAfterFirstUnload = probe.ContinueAndWaitStop();
                Assert.Equal(probe.PartialUnloadFirstUnloadedLine, probe.GetTopSourceLine(stopAfterFirstUnload.ThreadId, probe.HostSourcePath));
                Assert.True(probe.IsBreakpointVerified(multiDomainFnBp.Id));
                Assert.Equal(1, probe.GetActiveRequestCount(multiDomainFnBp.Id));

                var hitInRemainingDomain = probe.ContinueAndWaitStop();
                Assert.Equal(new[] { multiDomainFnBp.Id }, hitInRemainingDomain.BreakpointIds);
                Assert.Equal(probe.PluginInnerEntryLine, probe.GetTopSourceLine(hitInRemainingDomain.ThreadId, probe.PluginSourcePath));

                // Step 3: Unload Domain2 as well -> all bindings gone -> must transition to Pending (NotBound, 0 requests).
                var stopAfterAllUnloaded = probe.ContinueAndWaitStop();
                Assert.Equal(probe.PartialUnloadAllUnloadedLine, probe.GetTopSourceLine(stopAfterAllUnloaded.ThreadId, probe.HostSourcePath));
                Assert.False(probe.IsBreakpointVerified(multiDomainFnBp.Id));
                Assert.Equal(0, probe.GetActiveRequestCount(multiDomainFnBp.Id));

                // Step 4: Load Domain3 -> must rebind automatically and hit once!
                var hitAfterReload = probe.ContinueAndWaitStop();
                Assert.Equal(new[] { multiDomainFnBp.Id }, hitAfterReload.BreakpointIds);
                Assert.Equal(probe.PluginInnerEntryLine, probe.GetTopSourceLine(hitAfterReload.ThreadId, probe.PluginSourcePath));
                Assert.True(probe.IsBreakpointVerified(multiDomainFnBp.Id));
                Assert.Equal(1, probe.GetActiveRequestCount(multiDomainFnBp.Id));

                var extraStop = probe.ContinueAndWaitStopOrExit();
                Assert.Null(extraStop);
            }
        }

        [MonoFact]
        public void AssemblyUnloadAndReloadRebindsNestedSourceAndFunctionBreakpoints()
        {
            using (var probe = new NestedTypeMonoProbe("reload"))
            {
                var stop0 = probe.StartAndWaitFirstStop();
                Assert.Equal(probe.EntryLine, probe.GetTopSourceLine(stop0.ThreadId, probe.HostSourcePath));

                var reloadSourceBp = probe.BindSourceBreakpoint(40, probe.PluginSourcePath, probe.PluginInnerLine);
                var reloadFnBp = probe.BindFunctionBreakpoint(41, "DynamicPluginNs.PluginOuter.PluginInner.Execute");

                Assert.False(reloadSourceBp.Verified);
                Assert.False(reloadFnBp.Verified);

                // First AppDomain load + hit.
                var hit1 = probe.ContinueAndWaitStop();
                var hit1Line = probe.GetTopSourceLine(hit1.ThreadId, probe.PluginSourcePath);
                Assert.True(hit1Line == probe.PluginInnerEntryLine || hit1Line == probe.PluginInnerLine);
                Assert.True(probe.IsBreakpointVerified(reloadSourceBp.Id));
                Assert.True(probe.IsBreakpointVerified(reloadFnBp.Id));
                if (hit1Line != probe.PluginInnerLine)
                {
                    var hit1Body = probe.ContinueAndWaitStop();
                    Assert.Equal(probe.PluginInnerLine, probe.GetTopSourceLine(hit1Body.ThreadId, probe.PluginSourcePath));
                }

                // Continue through AppDomain.Unload -> pause at BetweenReloadsLine -> verify unload happened and BPs became pending.
                var betweenBp = probe.BindSourceBreakpoint(42, probe.HostSourcePath, probe.BetweenReloadsLine);
                Assert.True(betweenBp.Verified);

                var betweenStop = probe.ContinueAndWaitStop();
                Assert.Equal(probe.BetweenReloadsLine, probe.GetTopSourceLine(betweenStop.ThreadId, probe.HostSourcePath));
                Assert.True(probe.AssemblyUnloadedCount >= 1, "Expected AssemblyUnloaded event after AppDomain.Unload.");
                Assert.False(probe.IsBreakpointVerified(reloadSourceBp.Id));
                Assert.False(probe.IsBreakpointVerified(reloadFnBp.Id));

                // Second AppDomain load + rebind + hit.
                var hit2 = probe.ContinueAndWaitStop();
                var hit2Line = probe.GetTopSourceLine(hit2.ThreadId, probe.PluginSourcePath);
                Assert.True(hit2Line == probe.PluginInnerEntryLine || hit2Line == probe.PluginInnerLine);
                Assert.True(probe.IsBreakpointVerified(reloadSourceBp.Id));
                Assert.True(probe.IsBreakpointVerified(reloadFnBp.Id));
                if (hit2Line != probe.PluginInnerLine)
                {
                    var hit2Body = probe.ContinueAndWaitStop();
                    Assert.Equal(probe.PluginInnerLine, probe.GetTopSourceLine(hit2Body.ThreadId, probe.PluginSourcePath));
                }

                var extraStop = probe.ContinueAndWaitStopOrExit();
                Assert.Null(extraStop);
            }
        }

        [MonoFact]
        public void NormalTypeBreakpointAndInvalidEmptyLineReportExpectedStates()
        {
            using (var probe = new NestedTypeMonoProbe())
            {
                var stop0 = probe.StartAndWaitFirstStop();
                Assert.Equal(probe.EntryLine, probe.GetTopSourceLine(stop0.ThreadId, probe.HostSourcePath));

                var normalBp = probe.BindSourceBreakpoint(60, probe.HostSourcePath, probe.NormalAfterEntryLine);
                var emptyLineBp = probe.BindSourceBreakpoint(61, probe.HostSourcePath, probe.EmptyLineInsideNormalMethod);

                Assert.True(normalBp.Verified);
                Assert.Null(normalBp.Message);
                Assert.False(emptyLineBp.Verified);
                Assert.Equal("No executable code is associated with this location.", emptyLineBp.Message);

                var hit = probe.ContinueAndWaitStop();
                Assert.Equal(probe.NormalAfterEntryLine, probe.GetTopSourceLine(hit.ThreadId, probe.HostSourcePath));

                var extraStop = probe.ContinueAndWaitStopOrExit();
                Assert.Null(extraStop);
            }
        }

        [MonoFact]
        public void NestedTypeBreakpointPreservesConditionHitCountLogpointDisableAndRemoval()
        {
            using (var probe = new NestedTypeMonoProbe("options"))
            {
                var stop0 = probe.StartAndWaitFirstStop();
                Assert.Equal(probe.EntryLine, probe.GetTopSourceLine(stop0.ThreadId, probe.HostSourcePath));

                // 1) Condition false on Inner.Run -> must not stop.
                var conditionalInner = probe.BindSourceBreakpoint(70, probe.HostSourcePath, probe.InnerLine, condition: "value == 999");
                // 2) HitCount = 2 on Inner.LoopStep -> must stop only on 2nd iteration (iteration == 2).
                var hitCountBp = probe.BindSourceBreakpoint(71, probe.HostSourcePath, probe.InnerLoopLine, hitCondition: "2");
                // 3) Logpoint on Deep.DeepRun -> must log without stopping.
                var logpointBp = probe.BindSourceBreakpoint(72, probe.HostSourcePath, probe.DeepLine, logMessage: "DEEP_LOG_MARKER");
                // 4) Removed breakpoint on NormalAfterEntry -> must not stop.
                var removedNormal = probe.BindSourceBreakpoint(73, probe.HostSourcePath, probe.NormalAfterEntryLine);

                Assert.True(conditionalInner.Verified);
                Assert.True(hitCountBp.Verified);
                Assert.True(logpointBp.Verified);
                Assert.True(removedNormal.Verified);

                probe.RemoveBreakpoint(removedNormal.Id);
                Assert.Equal(0, probe.GetActiveRequestCount(removedNormal.Id));

                // Only hitCountBp should stop (on the 2nd iteration of LoopStep).
                var hit = probe.ContinueAndWaitStop();
                Assert.Equal(probe.InnerLoopLine, probe.GetTopSourceLine(hit.ThreadId, probe.HostSourcePath));
                Assert.Equal(new[] { hitCountBp.Id }, hit.BreakpointIds);

                // Continuing runs iteration 3 (hitCount == 3 != 2 -> skip) and DeepRun (logpoint -> no stop).
                var extraStop = probe.ContinueAndWaitStopOrExit();
                Assert.Null(extraStop);

                Assert.Contains(probe.CapturedOutput, line => line.Contains("DEEP_LOG_MARKER"));
            }
        }

        [Fact]
        public void Exited_session_guards_breakpoint_resolution_and_cleans_up_reconciliation()
        {
            using (var session = new ExitableSoftDebuggerSession())
            {
                session.MarkExitedForTest();
                Assert.True(session.HasExited);

                var sessionType = typeof(Mono.Debugging.Soft.SoftDebuggerSession);
                var handleTypeLoad = sessionType.GetMethod(
                    "HandleTypeLoadEvents",
                    BindingFlags.Instance | BindingFlags.NonPublic)!;
                var resolveBreakpoints = sessionType.GetMethod(
                    "ResolveBreakpoints",
                    BindingFlags.Instance | BindingFlags.NonPublic)!;
                var processType = sessionType.GetMethod(
                    "ProcessType",
                    BindingFlags.Instance | BindingFlags.NonPublic)!;
                var expandWithNestedTypes = sessionType.GetMethod(
                    "ExpandWithNestedTypes",
                    BindingFlags.Instance | BindingFlags.NonPublic)!;
                var addFileToSourceMapping = sessionType.GetMethod(
                    "AddFileToSourceMapping",
                    BindingFlags.Instance | BindingFlags.NonPublic)!;
                var insertBreakpoint = sessionType.GetMethod(
                    "InsertBreakpoint",
                    BindingFlags.Instance | BindingFlags.NonPublic,
                    null,
                    new[]
                    {
                        typeof(Mono.Debugging.Client.Breakpoint),
                        sessionType.Assembly.GetType("Mono.Debugging.Soft.BreakInfo", throwOnError: true)!,
                        typeof(Mono.Debugger.Soft.MethodMirror),
                        typeof(int),
                    },
                    null)!;
                var insertCatchpoint = sessionType.GetMethod(
                    "InsertCatchpoint",
                    BindingFlags.Instance | BindingFlags.NonPublic)!;
                var reconcile = sessionType.GetMethod(
                    "ReconcileRequestLifecycle",
                    BindingFlags.Instance | BindingFlags.NonPublic)!;

                // All TypeLoad / resolution / insertion paths must exit promptly without touching VM when HasExited is true.
                handleTypeLoad.Invoke(session, new object?[] { Array.Empty<Mono.Debugger.Soft.TypeLoadEvent>() });
                resolveBreakpoints.Invoke(session, new object?[] { null });
                processType.Invoke(session, new object?[] { null });
                var expanded = (List<Mono.Debugger.Soft.TypeMirror>)expandWithNestedTypes.Invoke(
                    session,
                    new object?[] { Array.Empty<Mono.Debugger.Soft.TypeMirror>() })!;
                Assert.Empty(expanded);
                addFileToSourceMapping.Invoke(session, new object?[] { "Missing.cs" });

                var breakInfoType = sessionType.Assembly.GetType("Mono.Debugging.Soft.BreakInfo", throwOnError: true)!;
                var breakInfo = Activator.CreateInstance(breakInfoType, nonPublic: true)!;
                Assert.False((bool)insertBreakpoint.Invoke(session, new object?[] { null, breakInfo, null, 0 })!);
                Assert.False((bool)insertCatchpoint.Invoke(session, new object?[] { null, breakInfo, null })!);

                // Register a request + location key on BreakInfo and session.breakpoints,
                // then verify ReconcileRequestLifecycle cancels and cleans up all maps when HasExited is true.
                var dummyRequest = CreateDisconnectedBreakpointRequest(initialEnabled: true, failureException: null);
                var locationKey = RegisterRequestForReconcileTest(session, breakInfo, dummyRequest, desiredEnabled: true);

                var result = (bool)reconcile.Invoke(
                    session,
                    new object?[] { breakInfo, dummyRequest, null, locationKey, null })!;

                Assert.False(result);
                AssertRequestCleanedUp(session, breakInfo, dummyRequest);
            }
        }

        [Theory]
        [InlineData(true, false, "VMDisconnected")]
        [InlineData(false, true, "VMDisconnected")]
        [InlineData(false, true, "ErrUnloaded")]
        [InlineData(true, false, "ObjectCollected")]
        public async Task ReconcileRequestLifecycle_stops_and_cleans_up_when_enable_or_disable_fails_while_not_exited(
            bool initialEnabled,
            bool desiredEnabled,
            string failureKind)
        {
            Exception? failureException;
            switch (failureKind)
            {
                case "VMDisconnected":
                    failureException = null; // Connection.disconnected_check throws VMDisconnectedException when disconnected == true.
                    break;
                case "ErrUnloaded":
                    failureException = (Exception)Activator.CreateInstance(
                        typeof(Mono.Debugger.Soft.CommandException),
                        BindingFlags.Instance | BindingFlags.NonPublic,
                        null,
                        new object?[] { Mono.Debugger.Soft.ErrorCode.ERR_UNLOADED, "Assembly unloaded" },
                        null)!;
                    break;
                case "ObjectCollected":
                    failureException = new Mono.Debugger.Soft.ObjectCollectedException();
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(failureKind));
            }

            using (var session = new ExitableSoftDebuggerSession())
            {
                Assert.False(session.HasExited);

                var sessionType = typeof(Mono.Debugging.Soft.SoftDebuggerSession);
                var breakInfoType = sessionType.Assembly.GetType("Mono.Debugging.Soft.BreakInfo", throwOnError: true)!;
                var reconcile = sessionType.GetMethod(
                    "ReconcileRequestLifecycle",
                    BindingFlags.Instance | BindingFlags.NonPublic)!;

                var breakInfo = Activator.CreateInstance(breakInfoType, nonPublic: true)!;
                var request = CreateDisconnectedBreakpointRequest(initialEnabled, failureException);
                var locationKey = RegisterRequestForReconcileTest(session, breakInfo, request, desiredEnabled);

                // Run under a bounded timeout so an infinite reconciliation loop fails deterministically.
                var reconcileTask = Task.Run(() => (bool)reconcile.Invoke(
                    session,
                    new object?[] { breakInfo, request, null, locationKey, null })!);

                var completed = await Task.WhenAny(reconcileTask, Task.Delay(TimeSpan.FromSeconds(5)));
                Assert.Same(reconcileTask, completed);

                var result = await reconcileTask;
                Assert.False(result);
                AssertRequestCleanedUp(session, breakInfo, request);
            }
        }

        private static Mono.Debugger.Soft.BreakpointEventRequest CreateDisconnectedBreakpointRequest(
            bool initialEnabled,
            Exception? failureException)
        {
            var connection = new DisconnectedTestConnection(failureException);
            if (failureException == null)
            {
                typeof(Mono.Debugger.Soft.Connection)
                    .GetField("disconnected", BindingFlags.Instance | BindingFlags.NonPublic)!
                    .SetValue(connection, true);
            }

            var vm = (Mono.Debugger.Soft.VirtualMachine)FormatterServices.GetUninitializedObject(
                typeof(Mono.Debugger.Soft.VirtualMachine));
            typeof(Mono.Debugger.Soft.VirtualMachine)
                .GetField("conn", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(vm, connection);

            var method = (Mono.Debugger.Soft.MethodMirror)FormatterServices.GetUninitializedObject(
                typeof(Mono.Debugger.Soft.MethodMirror));
            typeof(Mono.Debugger.Soft.Mirror)
                .GetField("id", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(method, 1L);

            var request = (Mono.Debugger.Soft.BreakpointEventRequest)FormatterServices.GetUninitializedObject(
                typeof(Mono.Debugger.Soft.BreakpointEventRequest));
            typeof(Mono.Debugger.Soft.EventRequest)
                .GetField("vm", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(request, vm);
            typeof(Mono.Debugger.Soft.EventRequest)
                .GetField("etype", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(request, Mono.Debugger.Soft.EventType.Breakpoint);
            typeof(Mono.Debugger.Soft.EventRequest)
                .GetField("enabled", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(request, initialEnabled);
            typeof(Mono.Debugger.Soft.EventRequest)
                .GetField("id", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(request, 1);
            typeof(Mono.Debugger.Soft.BreakpointEventRequest)
                .GetField("method", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(request, method);
            typeof(Mono.Debugger.Soft.BreakpointEventRequest)
                .GetField("location", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(request, 0L);

            return request;
        }

        private static object RegisterRequestForReconcileTest(
            Mono.Debugging.Soft.SoftDebuggerSession session,
            object breakInfo,
            Mono.Debugger.Soft.EventRequest request,
            bool desiredEnabled)
        {
            var sessionType = typeof(Mono.Debugging.Soft.SoftDebuggerSession);
            var breakInfoType = breakInfo.GetType();
            var boundLocationKeyType = sessionType.Assembly.GetType(
                "Mono.Debugging.Soft.BoundLocationKey",
                throwOnError: true)!;
            var locationKey = Activator.CreateInstance(
                boundLocationKeyType,
                new object?[] { null, 0 })!;

            breakInfoType.GetField("DesiredEnabled", BindingFlags.Instance | BindingFlags.Public)!
                .SetValue(breakInfo, desiredEnabled);

            var requests = (IDictionary<Mono.Debugger.Soft.EventRequest, Mono.Debugger.Soft.AssemblyMirror?>)
                breakInfoType.GetField("Requests", BindingFlags.Instance | BindingFlags.Public)!
                    .GetValue(breakInfo)!;
            requests[request] = null;

            var requestLocationKeys = breakInfoType
                .GetField("RequestLocationKeys", BindingFlags.Instance | BindingFlags.Public)!
                .GetValue(breakInfo)!;
            requestLocationKeys.GetType().GetMethod("Add")!
                .Invoke(requestLocationKeys, new[] { request, locationKey });

            var boundLocations = breakInfoType
                .GetField("BoundLocations", BindingFlags.Instance | BindingFlags.Public)!
                .GetValue(breakInfo)!;
            boundLocations.GetType().GetMethod("Add")!
                .Invoke(boundLocations, new[] { locationKey });

            var sessionBreakpoints = sessionType
                .GetField("breakpoints", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(session)!;
            sessionBreakpoints.GetType().GetMethod("Add")!
                .Invoke(sessionBreakpoints, new[] { request, breakInfo });

            return locationKey;
        }

        private static void AssertRequestCleanedUp(
            Mono.Debugging.Soft.SoftDebuggerSession session,
            object breakInfo,
            Mono.Debugger.Soft.EventRequest request)
        {
            var sessionType = typeof(Mono.Debugging.Soft.SoftDebuggerSession);
            var breakInfoType = breakInfo.GetType();

            var requests = breakInfoType
                .GetField("Requests", BindingFlags.Instance | BindingFlags.Public)!
                .GetValue(breakInfo)!;
            var requestLocationKeys = breakInfoType
                .GetField("RequestLocationKeys", BindingFlags.Instance | BindingFlags.Public)!
                .GetValue(breakInfo)!;
            var boundLocations = breakInfoType
                .GetField("BoundLocations", BindingFlags.Instance | BindingFlags.Public)!
                .GetValue(breakInfo)!;
            var sessionBreakpoints = (System.Collections.IDictionary)sessionType
                .GetField("breakpoints", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(session)!;

            Assert.Equal(0, (int)requests.GetType().GetProperty("Count")!.GetValue(requests)!);
            Assert.Equal(0, (int)requestLocationKeys.GetType().GetProperty("Count")!.GetValue(requestLocationKeys)!);
            Assert.Equal(0, (int)boundLocations.GetType().GetProperty("Count")!.GetValue(boundLocations)!);
            Assert.False(sessionBreakpoints.Contains(request));
        }

        private sealed class ExitableSoftDebuggerSession : Mono.Debugging.Soft.SoftDebuggerSession
        {
            public void MarkExitedForTest()
            {
                HasExited = true;
            }
        }

        private sealed class DisconnectedTestConnection : Mono.Debugger.Soft.Connection
        {
            private readonly Exception? sendFailure;

            public DisconnectedTestConnection(Exception? sendFailure)
            {
                this.sendFailure = sendFailure;
            }

            protected override int TransportReceive(byte[] buf, int buf_offset, int len) => 0;

            protected override int TransportSend(byte[] buf, int buf_offset, int len)
            {
                if (sendFailure != null)
                    throw sendFailure;
                return 0;
            }

            protected override void TransportSetTimeouts(int send_timeout, int receive_timeout) { }
            protected override void TransportClose() { }
            protected override void TransportShutdown() { }
        }
    }

    internal sealed class NestedTypeMonoProbe : IDisposable
    {
        private readonly string directory = Path.Combine(
            Path.GetTempPath(),
            "unity-debugger-nested-" + Guid.NewGuid().ToString("N"));
        private readonly SoftDebuggerSessionFacade facade = new SoftDebuggerSessionFacade();
        private readonly object stateLock = new object();
        private readonly Dictionary<long, BackendBoundBreakpoint> latestBreakpointStates =
            new Dictionary<long, BackendBoundBreakpoint>();
        private readonly Dictionary<long, TaskCompletionSource<BackendBoundBreakpoint>> breakpointWaiters =
            new Dictionary<long, TaskCompletionSource<BackendBoundBreakpoint>>();
        private readonly Queue<BackendStoppedEventArgs> pendingStops =
            new Queue<BackendStoppedEventArgs>();
        private readonly List<string> capturedOutput = new List<string>();
        private TaskCompletionSource<BackendStoppedEventArgs>? stopWaiter;
        private readonly TaskCompletionSource<bool> exited =
            new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        private Process? process;
        private int assemblyUnloadedCount;
        private bool connected;

        public string HostSourcePath { get; }
        public string SplitNestedSourcePath { get; }
        public string PluginSourcePath { get; }
        public string TopAmbSourcePath { get; }
        public string NestedAmbSourcePath { get; }

        public int EntryLine { get; }
        public int NormalAfterEntryLine { get; }
        public int EmptyLineInsideNormalMethod { get; }
        public int InnerLine { get; }
        public int InnerLoopLine { get; }
        public int DeepLine { get; }
        public int BetweenReloadsLine { get; }
        public int PluginLoadedMarkerLine { get; }
        public int MultiBothReadyLine { get; }
        public int MultiSeqFirstLoadedLine { get; }
        public int PartialUnloadBothLoadedLine { get; }
        public int PartialUnloadFirstUnloadedLine { get; }
        public int PartialUnloadAllUnloadedLine { get; }
        public int SplitNestedLine { get; }
        public int PluginOuterLine { get; }
        public int PluginInnerEntryLine { get; }
        public int PluginInnerLine { get; }
        public int TopAmbPingEntryLine { get; }
        public int NestedAmbPingEntryLine { get; }
        public int AssemblyUnloadedCount => Volatile.Read(ref assemblyUnloadedCount);

        public IReadOnlyList<string> CapturedOutput
        {
            get
            {
                lock (stateLock)
                    return capturedOutput.ToArray();
            }
        }

        public NestedTypeMonoProbe(params string[] modeArgs)
        {
            HostSourcePath = Path.Combine(directory, "HostFixture.cs");
            SplitNestedSourcePath = Path.Combine(directory, "SplitNested.cs");
            PluginSourcePath = Path.Combine(directory, "DynamicPlugin.cs");
            TopAmbSourcePath = Path.Combine(directory, "TopAmbPlugin.cs");
            NestedAmbSourcePath = Path.Combine(directory, "NestedAmbPlugin.cs");

            EntryLine = FindLine(HostSource, "ENTRY_MARKER");
            NormalAfterEntryLine = FindLine(HostSource, "NORMAL_AFTER_ENTRY_MARKER");
            EmptyLineInsideNormalMethod = FindLine(HostSource, "// EMPTY_LINE_MARKER");
            InnerLine = FindLine(HostSource, "INNER_LINE_MARKER");
            InnerLoopLine = FindLine(HostSource, "INNER_LOOP_MARKER");
            DeepLine = FindLine(HostSource, "DEEP_LINE_MARKER");
            BetweenReloadsLine = FindLine(HostSource, "BETWEEN_RELOADS_MARKER");
            PluginLoadedMarkerLine = FindLine(HostSource, "PLUGIN_LOADED_MARKER");
            MultiBothReadyLine = FindLine(HostSource, "MULTI_BOTH_READY_MARKER");
            MultiSeqFirstLoadedLine = FindLine(HostSource, "MULTI_SEQ_FIRST_LOADED_MARKER");
            PartialUnloadBothLoadedLine = FindLine(HostSource, "PARTIAL_BOTH_LOADED_MARKER");
            PartialUnloadFirstUnloadedLine = FindLine(HostSource, "PARTIAL_FIRST_UNLOADED_MARKER");
            PartialUnloadAllUnloadedLine = FindLine(HostSource, "PARTIAL_ALL_UNLOADED_MARKER");
            SplitNestedLine = FindLine(SplitNestedSource, "SPLIT_NESTED_MARKER");
            PluginOuterLine = FindLine(PluginSource, "PLUGIN_OUTER_MARKER");
            PluginInnerEntryLine = FindLine(PluginSource, "public static int Execute(") + 1;
            PluginInnerLine = FindLine(PluginSource, "PLUGIN_INNER_MARKER");
            TopAmbPingEntryLine = FindLine(TopAmbSource, "public static int Ping(") + 1;
            NestedAmbPingEntryLine = FindLine(NestedAmbSource, "public static int Ping(") + 1;

            try
            {
                Directory.CreateDirectory(directory);
                File.WriteAllText(HostSourcePath, HostSource, Encoding.UTF8);
                File.WriteAllText(SplitNestedSourcePath, SplitNestedSource, Encoding.UTF8);
                File.WriteAllText(PluginSourcePath, PluginSource, Encoding.UTF8);
                File.WriteAllText(TopAmbSourcePath, TopAmbSource, Encoding.UTF8);
                File.WriteAllText(NestedAmbSourcePath, NestedAmbSource, Encoding.UTF8);

                var hostExe = Path.Combine(directory, "HostFixture.exe");
                var pluginDll = Path.Combine(directory, "DynamicPlugin.dll");
                var pluginCopyDll = Path.Combine(directory, "DynamicPluginCopy.dll");
                var topAmbDll = Path.Combine(directory, "TopAmbPlugin.dll");
                var nestedAmbDll = Path.Combine(directory, "NestedAmbPlugin.dll");

                CompileAssembly(
                    new[] { (HostSourcePath, HostSource), (SplitNestedSourcePath, SplitNestedSource) },
                    hostExe,
                    OutputKind.ConsoleApplication);
                CompileAssembly(new[] { (PluginSourcePath, PluginSource) }, pluginDll, OutputKind.DynamicallyLinkedLibrary);
                CompileAssembly(new[] { (PluginSourcePath, PluginSource) }, pluginCopyDll, OutputKind.DynamicallyLinkedLibrary);
                CompileAssembly(new[] { (TopAmbSourcePath, TopAmbSource) }, topAmbDll, OutputKind.DynamicallyLinkedLibrary);
                CompileAssembly(new[] { (NestedAmbSourcePath, NestedAmbSource) }, nestedAmbDll, OutputKind.DynamicallyLinkedLibrary);

                facade.TargetStopped += (_, args) => OnStopped(args);
                facade.TargetExited += (_, __) => exited.TrySetResult(true);
                facade.AssemblyUnloaded += (_, __) => Interlocked.Increment(ref assemblyUnloadedCount);
                facade.Output += (_, args) =>
                {
                    lock (stateLock)
                        capturedOutput.Add(args.Output);
                };
                facade.BreakpointChanged += (_, args) =>
                {
                    TaskCompletionSource<BackendBoundBreakpoint>? waiter = null;
                    lock (stateLock)
                    {
                        latestBreakpointStates[args.Breakpoint.Id] = args.Breakpoint;
                        if (breakpointWaiters.TryGetValue(args.Breakpoint.Id, out waiter))
                            breakpointWaiters.Remove(args.Breakpoint.Id);
                    }
                    waiter?.TrySetResult(args.Breakpoint);
                };

                var port = AllocateLoopbackPort();
                BindSourceBreakpoint(1, HostSourcePath, EntryLine);

                process = Process.Start(new ProcessStartInfo
                {
                    FileName = Environment.GetEnvironmentVariable("UNITY_DEBUGGER_TEST_MONO"),
                    Arguments = "--debug --debugger-agent=transport=dt_socket,address=127.0.0.1:" + port +
                        ",server=y,suspend=y \"" + hostExe + "\"" +
                        (modeArgs.Length > 0 ? " " + string.Join(" ", modeArgs) : string.Empty),
                    WorkingDirectory = directory,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                });
                process!.OutputDataReceived += (_, __) => { };
                process.ErrorDataReceived += (_, __) => { };
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();

                using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
                {
                    facade.ConnectAsync(IPAddress.Loopback, port, 30, 100, timeout.Token)
                        .GetAwaiter()
                        .GetResult();
                }
                connected = true;
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public BackendStoppedEventArgs StartAndWaitFirstStop() =>
            WaitForStop(TimeSpan.FromSeconds(15));

        public BackendBoundBreakpoint BindSourceBreakpoint(
            long id,
            string sourcePath,
            int line,
            string? condition = null,
            string? hitCondition = null,
            string? logMessage = null)
        {
            var bound = facade.BindBreakpoint(new LogicalBreakpoint(id, sourcePath, line, 1, condition, hitCondition, logMessage));
            return WaitForInitialBindResolution(bound);
        }

        public BackendBoundBreakpoint BindFunctionBreakpoint(
            long id,
            string functionName,
            string? condition = null,
            string? hitCondition = null)
        {
            var bound = facade.BindFunctionBreakpoint(new LogicalFunctionBreakpoint(id, functionName, condition, hitCondition));
            return WaitForInitialBindResolution(bound);
        }

        public void RemoveBreakpoint(long backendId)
        {
            facade.RemoveBreakpoint(backendId);
            WaitUntil(() => facade.GetActiveBreakpointRequestCount(backendId) == 0, TimeSpan.FromSeconds(5));
        }

        public void SetBreakpointEnabled(long backendId, bool enabled)
        {
            facade.SetBreakpointEnabled(backendId, enabled);
        }

        public int GetActiveRequestCount(long backendId) =>
            facade.GetActiveBreakpointRequestCount(backendId);

        public int GetEnabledRequestCount(long backendId) =>
            facade.GetEnabledBreakpointRequestCount(backendId);

        public void WaitUntil(Func<bool> condition, TimeSpan timeout)
        {
            var deadline = DateTime.UtcNow + timeout;
            while (!condition())
            {
                if (DateTime.UtcNow >= deadline)
                    throw new TimeoutException("Timed out waiting for condition.");
                Thread.Sleep(20);
            }
        }

        private BackendBoundBreakpoint WaitForInitialBindResolution(BackendBoundBreakpoint initial)
        {
            if (!connected || initial.Id == 0)
            {
                lock (stateLock)
                {
                    if (!latestBreakpointStates.ContainsKey(initial.Id))
                        latestBreakpointStates[initial.Id] = initial;
                }
                return initial;
            }

            TaskCompletionSource<BackendBoundBreakpoint>? waiter;
            lock (stateLock)
            {
                if (latestBreakpointStates.TryGetValue(initial.Id, out var alreadyChanged))
                    return alreadyChanged;

                waiter = new TaskCompletionSource<BackendBoundBreakpoint>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                breakpointWaiters[initial.Id] = waiter;
            }

            if (waiter.Task.Wait(TimeSpan.FromSeconds(5)))
                return waiter.Task.Result;

            lock (stateLock)
            {
                breakpointWaiters.Remove(initial.Id);
                return latestBreakpointStates.TryGetValue(initial.Id, out var state) ? state : initial;
            }
        }

        public bool IsBreakpointVerified(long backendId)
        {
            lock (stateLock)
            {
                return latestBreakpointStates.TryGetValue(backendId, out var state) && state.Verified;
            }
        }

        public BackendStoppedEventArgs ContinueAndWaitStop()
        {
            facade.Continue();
            return WaitForStop(TimeSpan.FromSeconds(15));
        }

        public BackendStoppedEventArgs? ContinueAndWaitStopOrExit()
        {
            facade.Continue();
            var stopTask = NextStopTask();
            var completed = Task.WhenAny(stopTask, exited.Task).Wait(TimeSpan.FromSeconds(15));
            Assert.True(completed, "Target neither stopped nor exited within timeout.");
            if (stopTask.IsCompleted)
                return stopTask.Result;
            return null;
        }

        public int GetTopSourceLine(long threadId, string expectedSourcePath)
        {
            var frames = facade.GetStackTrace(threadId, 0, 10, 20000, CancellationToken.None);
            var frame = frames.FirstOrDefault(
                f => string.Equals(f.SourcePath, expectedSourcePath, StringComparison.OrdinalIgnoreCase));
            Assert.NotNull(frame);
            return frame!.Line;
        }

        public string GetTopFrameName(long threadId)
        {
            var frames = facade.GetStackTrace(threadId, 0, 5, 20000, CancellationToken.None);
            Assert.NotEmpty(frames);
            return frames[0].Name;
        }

        private BackendStoppedEventArgs WaitForStop(TimeSpan timeout)
        {
            var stopTask = NextStopTask();
            var completed = Task.WhenAny(stopTask, exited.Task).Wait(timeout);
            Assert.True(completed, "Timed out waiting for target stop.");
            Assert.True(stopTask.IsCompleted, "Target exited before hitting expected breakpoint.");
            return stopTask.Result;
        }

        private Task<BackendStoppedEventArgs> NextStopTask()
        {
            lock (stateLock)
            {
                if (pendingStops.Count > 0)
                    return Task.FromResult(pendingStops.Dequeue());
                stopWaiter = new TaskCompletionSource<BackendStoppedEventArgs>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                return stopWaiter.Task;
            }
        }

        private void OnStopped(BackendStoppedEventArgs args)
        {
            TaskCompletionSource<BackendStoppedEventArgs>? waiter = null;
            lock (stateLock)
            {
                if (stopWaiter != null && !stopWaiter.Task.IsCompleted)
                {
                    waiter = stopWaiter;
                    stopWaiter = null;
                }
                else
                {
                    pendingStops.Enqueue(args);
                }
            }
            waiter?.TrySetResult(args);
        }

        public void Dispose()
        {
            try
            {
                if (process != null && !process.HasExited)
                {
                    process.Kill();
                    process.WaitForExit(5000);
                }
            }
            catch
            {
            }
            finally
            {
                facade.Dispose();
                process?.Dispose();
                var tempRoot = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar);
                if (Directory.Exists(directory) &&
                    string.Equals(Path.GetDirectoryName(Path.GetFullPath(directory)), tempRoot, StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        Directory.Delete(directory, true);
                    }
                    catch
                    {
                    }
                }
            }
        }

        private static int AllocateLoopbackPort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }

        private static void CompileAssembly(
            (string Path, string Text)[] sources,
            string outputPath,
            OutputKind outputKind)
        {
            var trees = sources
                .Select(s => CSharpSyntaxTree.ParseText(SourceText.From(s.Text, Encoding.UTF8), path: s.Path))
                .ToArray();
            var compilation = CSharpCompilation.Create(
                Path.GetFileNameWithoutExtension(outputPath),
                trees,
                new[]
                {
                    MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
                    MetadataReference.CreateFromFile(typeof(Enumerable).Assembly.Location),
                    MetadataReference.CreateFromFile(typeof(DynamicMethod).Assembly.Location),
                },
                new CSharpCompilationOptions(
                    outputKind,
                    optimizationLevel: OptimizationLevel.Debug));
            using (var pe = File.Create(outputPath))
            using (var pdb = File.Create(Path.ChangeExtension(outputPath, ".pdb")))
            {
                var result = compilation.Emit(
                    pe,
                    pdb,
                    options: new EmitOptions(debugInformationFormat: DebugInformationFormat.PortablePdb));
                Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
            }
        }

        private static int FindLine(string source, string marker)
        {
            var lines = source.Split('\n');
            var index = Array.FindIndex(lines, line => line.Contains(marker));
            if (index < 0)
                throw new InvalidOperationException("Marker not found: " + marker);
            return index + 1;
        }

        private const string HostSource = @"using System;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;

namespace NestedFixture
{
    public static partial class Outer
    {
        public static int Main(string[] args)
        {
            var total = 1; // ENTRY_MARKER
            total += NormalAfterEntry(total);

            if (Array.IndexOf(args, ""plugin"") >= 0)
            {
                var dll = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ""DynamicPlugin.dll"");
                var asm = Assembly.LoadFrom(dll);
                var entry = asm.GetType(""DynamicPluginNs.PluginOuter"");
                var method = entry.GetMethod(""Entry"");
                total += (int)method.Invoke(null, new object[] { total });
                return total;
            }

            if (Array.IndexOf(args, ""plugin-preread"") >= 0)
            {
                var dll = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ""DynamicPlugin.dll"");
                var asm = Assembly.LoadFrom(dll);
                GC.KeepAlive(asm); // PLUGIN_LOADED_MARKER
                var inner = asm.GetType(""DynamicPluginNs.PluginOuter+PluginInner"");
                var method = inner.GetMethod(""Execute"");
                total += (int)method.Invoke(null, new object[] { total });
                return total;
            }

            if (Array.IndexOf(args, ""bytes-dyn"") >= 0)
            {
                var dllPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ""DynamicPlugin.dll"");
                var pdbPath = Path.ChangeExtension(dllPath, "".pdb"");
                var asm = Assembly.Load(File.ReadAllBytes(dllPath), File.ReadAllBytes(pdbPath));
                var inner = asm.GetType(""DynamicPluginNs.PluginOuter+PluginInner"");
                var targetMethod = inner.GetMethod(""Execute"");
                var dyn = new DynamicMethod(""InvokeNested"", typeof(int), new[] { typeof(int) }, typeof(Outer).Module);
                var il = dyn.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Call, targetMethod);
                il.Emit(OpCodes.Ret);
                var del = (Func<int, int>)dyn.CreateDelegate(typeof(Func<int, int>));
                total += del(total);
                return total;
            }

            if (Array.IndexOf(args, ""split-file"") >= 0)
            {
                total += SplitInner.RunSplit(total);
                return total;
            }

            if (Array.IndexOf(args, ""reload"") >= 0)
            {
                var dll = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ""DynamicPlugin.dll"");
                total += RunInIsolatedDomain(""Cycle1"", dll, total);
                GC.KeepAlive(total); // BETWEEN_RELOADS_MARKER
                total += RunInIsolatedDomain(""Cycle2"", dll, total);
                return total;
            }

            if (Array.IndexOf(args, ""multi-both"") >= 0)
            {
                var topDll = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ""TopAmbPlugin.dll"");
                var nestedDll = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ""NestedAmbPlugin.dll"");
                var topAsm = Assembly.LoadFrom(topDll);
                var nestedAsm = Assembly.LoadFrom(nestedDll);
                var topPing = topAsm.GetType(""Amb.Outer.Inner"").GetMethod(""Ping"");
                var nestedPing = nestedAsm.GetType(""Amb.Outer+Inner"").GetMethod(""Ping"");
                GC.KeepAlive(nestedPing); // MULTI_BOTH_READY_MARKER
                total += (int)topPing.Invoke(null, new object[] { total });
                total += (int)nestedPing.Invoke(null, new object[] { total });
                total += (int)topPing.Invoke(null, new object[] { total });
                total += (int)nestedPing.Invoke(null, new object[] { total });
                return total;
            }

            if (Array.IndexOf(args, ""multi-seq-top-first"") >= 0 || Array.IndexOf(args, ""multi-seq-nested-first"") >= 0)
            {
                bool nestedFirst = Array.IndexOf(args, ""multi-seq-nested-first"") >= 0;
                var firstDll = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, nestedFirst ? ""NestedAmbPlugin.dll"" : ""TopAmbPlugin.dll"");
                var secondDll = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, nestedFirst ? ""TopAmbPlugin.dll"" : ""NestedAmbPlugin.dll"");
                var firstType = nestedFirst ? ""Amb.Outer+Inner"" : ""Amb.Outer.Inner"";
                var secondType = nestedFirst ? ""Amb.Outer.Inner"" : ""Amb.Outer+Inner"";
                var firstAsm = Assembly.LoadFrom(firstDll);
                var firstPing = firstAsm.GetType(firstType).GetMethod(""Ping"");
                GC.KeepAlive(firstPing); // MULTI_SEQ_FIRST_LOADED_MARKER
                total += (int)firstPing.Invoke(null, new object[] { total });
                var secondAsm = Assembly.LoadFrom(secondDll);
                var secondPing = secondAsm.GetType(secondType).GetMethod(""Ping"");
                total += (int)secondPing.Invoke(null, new object[] { total });
                return total;
            }

            if (Array.IndexOf(args, ""multi-partial-unload"") >= 0)
            {
                var dll1 = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ""DynamicPlugin.dll"");
                var dll2 = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ""DynamicPluginCopy.dll"");
                var setup = new AppDomainSetup { ApplicationBase = AppDomain.CurrentDomain.BaseDirectory };
                var d1 = AppDomain.CreateDomain(""Domain1"", null, setup);
                var d2 = AppDomain.CreateDomain(""Domain2"", null, setup);
                var r1 = (DomainRunner)d1.CreateInstanceAndUnwrap(typeof(DomainRunner).Assembly.FullName, typeof(DomainRunner).FullName);
                var r2 = (DomainRunner)d2.CreateInstanceAndUnwrap(typeof(DomainRunner).Assembly.FullName, typeof(DomainRunner).FullName);
                r1.LoadOnly(dll1);
                r2.LoadOnly(dll2);
                GC.KeepAlive(r2); // PARTIAL_BOTH_LOADED_MARKER
                AppDomain.Unload(d1);
                GC.KeepAlive(r2); // PARTIAL_FIRST_UNLOADED_MARKER
                total += r2.InvokeLoaded(total);
                AppDomain.Unload(d2);
                GC.KeepAlive(total); // PARTIAL_ALL_UNLOADED_MARKER
                total += RunInIsolatedDomain(""Domain3"", dll1, total);
                return total;
            }

            if (Array.IndexOf(args, ""overload"") >= 0)
            {
                total += Inner.Overloaded(total);
                total += Inner.Overloaded(""hello"");
                total += Inner.Run(total);
                total += Inner.Deep.DeepRun(total);
                return total;
            }

            if (Array.IndexOf(args, ""options"") >= 0)
            {
                total += Inner.Run(total);
                for (int i = 1; i <= 3; i++)
                    total += Inner.LoopStep(i);
                total += Inner.Deep.DeepRun(total);
                return total;
            }

            total += Inner.Run(total);
            total += Inner.Deep.DeepRun(total);
            return total;
        }

        public static int NormalAfterEntry(int value)
        {
            var local = value + 1; // NORMAL_AFTER_ENTRY_MARKER
            // EMPTY_LINE_MARKER
            return local;
        }

        private static int RunInIsolatedDomain(string name, string dllPath, int seed)
        {
            var setup = new AppDomainSetup
            {
                ApplicationBase = AppDomain.CurrentDomain.BaseDirectory,
            };
            var domain = AppDomain.CreateDomain(name, null, setup);
            try
            {
                var runner = (DomainRunner)domain.CreateInstanceAndUnwrap(
                    typeof(DomainRunner).Assembly.FullName,
                    typeof(DomainRunner).FullName);
                return runner.InvokePlugin(dllPath, seed);
            }
            finally
            {
                AppDomain.Unload(domain);
            }
        }

        public static class Inner
        {
            public static int Run(int value)
            {
                var next = value + 10; // INNER_LINE_MARKER
                return next;
            }

            public static int LoopStep(int iteration)
            {
                var stepped = iteration * 2; // INNER_LOOP_MARKER
                return stepped;
            }

            public static int Overloaded(int value)
            {
                var n = value + 1;
                return n;
            }

            public static int Overloaded(string text)
            {
                var len = text.Length;
                return len;
            }

            public static class Deep
            {
                public static int DeepRun(int value)
                {
                    var deepest = value + 100; // DEEP_LINE_MARKER
                    return deepest;
                }
            }
        }
    }

    public sealed class DomainRunner : MarshalByRefObject
    {
        private Assembly loaded;

        public void LoadOnly(string dllPath)
        {
            loaded = Assembly.LoadFrom(dllPath);
            var inner = loaded.GetType(""DynamicPluginNs.PluginOuter+PluginInner"");
            inner.GetMethod(""Touch"").Invoke(null, null);
        }

        public int InvokeLoaded(int seed)
        {
            var inner = loaded.GetType(""DynamicPluginNs.PluginOuter+PluginInner"");
            var method = inner.GetMethod(""Execute"");
            return (int)method.Invoke(null, new object[] { seed });
        }

        public int InvokePlugin(string dllPath, int seed)
        {
            var asm = Assembly.LoadFrom(dllPath);
            var inner = asm.GetType(""DynamicPluginNs.PluginOuter+PluginInner"");
            var method = inner.GetMethod(""Execute"");
            return (int)method.Invoke(null, new object[] { seed });
        }
    }
}
";

        private const string SplitNestedSource = @"namespace NestedFixture
{
    public static partial class Outer
    {
        public static class SplitInner
        {
            public static int RunSplit(int value)
            {
                var splitVal = value + 42; // SPLIT_NESTED_MARKER
                return splitVal;
            }
        }
    }
}
";

        private const string PluginSource = @"using System;

namespace DynamicPluginNs
{
    public static class PluginOuter
    {
        public static int Entry(int value)
        {
            var outerVal = value + 5; // PLUGIN_OUTER_MARKER
            return PluginInner.Execute(outerVal);
        }

        public static class PluginInner
        {
            public static int Touch()
            {
                return 1;
            }

            public static int Execute(int value)
            {
                var innerVal = value + 7; // PLUGIN_INNER_MARKER
                return innerVal;
            }
        }
    }
}
";

        private const string TopAmbSource = @"namespace Amb.Outer
{
    public static class Inner
    {
        public static int Ping(int value)
        {
            var top = value + 2;
            return top;
        }
    }
}
";

        private const string NestedAmbSource = @"namespace Amb
{
    public static class Outer
    {
        public static class Inner
        {
            public static int Ping(int value)
            {
                var nested = value + 3;
                return nested;
            }
        }
    }
}
";
    }
}
