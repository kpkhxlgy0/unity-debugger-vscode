using Mono.Debugging.Client;
using Mono.Debugging.Soft;
using UnityDebugger.Adapter.Backend;
using Xunit;

namespace UnityDebugger.Adapter.Tests.Backend
{
    public sealed class FunctionBreakpointNameResolverTests
    {
        [Fact]
        public void DotNotationGeneratesLinearClrCandidatesAndAncestorFilters()
        {
            Assert.True(FunctionBreakpointNameResolver.TryParse("Ns.Outer.Inner.Deep.Run", out var parsed));
            Assert.Equal("Run", parsed.MethodName);
            Assert.False(parsed.IsGlobalQualified);
            Assert.False(parsed.HasExplicitNestedDelimiter);

            Assert.Equal(
                new[]
                {
                    "Ns.Outer.Inner.Deep",
                    "Ns.Outer.Inner+Deep",
                    "Ns.Outer+Inner+Deep",
                    "Ns+Outer+Inner+Deep",
                },
                parsed.TypeNameCandidates);

            Assert.Contains("Ns.Outer", parsed.TypeLoadFilterNames);
            Assert.Contains("Ns.Outer+Inner", parsed.TypeLoadFilterNames);
            Assert.Contains("Ns.Outer/Inner", parsed.TypeLoadFilterNames);
            Assert.Contains("Ns.Outer+Inner+Deep", parsed.TypeLoadFilterNames);
            Assert.Contains("Ns.Outer/Inner/Deep", parsed.TypeLoadFilterNames);
            Assert.Contains("Ns.Outer.Inner.Deep", parsed.TypeLoadFilterNames);
            Assert.True(parsed.MatchesTypeName("Ns.Outer+Inner+Deep"));
            Assert.True(parsed.MatchesTypeName("Ns.Outer.Inner.Deep"));
        }

        [Fact]
        public void ExplicitPlusNotationPreservesNestedBoundaryAndDoesNotMatchTopLevelType()
        {
            Assert.True(FunctionBreakpointNameResolver.TryParse("Amb.Outer+Inner.Ping", out var parsed));
            Assert.Equal("Ping", parsed.MethodName);
            Assert.True(parsed.HasExplicitNestedDelimiter);

            Assert.Equal(
                new[]
                {
                    "Amb.Outer+Inner",
                    "Amb+Outer+Inner",
                },
                parsed.TypeNameCandidates);

            Assert.True(parsed.MatchesTypeName("Amb.Outer+Inner"));
            Assert.False(parsed.MatchesTypeName("Amb.Outer.Inner"));
            Assert.Contains("Amb.Outer", parsed.TypeLoadFilterNames);
            Assert.Contains("Amb.Outer+Inner", parsed.TypeLoadFilterNames);
            Assert.Contains("Amb.Outer/Inner", parsed.TypeLoadFilterNames);
        }

        [Fact]
        public void MixedPlusAndDotNotationNormalizesInnerDotsToPlus()
        {
            Assert.True(FunctionBreakpointNameResolver.TryParse("Ns.Outer+Inner.Deep.Execute(System.Int32)", out var parsed));
            Assert.Equal("Execute", parsed.MethodName);
            Assert.Equal(new[] { "System.Int32" }, parsed.InlineParamTypes);
            Assert.Equal(
                new[]
                {
                    "Ns.Outer+Inner+Deep",
                    "Ns+Outer+Inner+Deep",
                },
                parsed.TypeNameCandidates);
            Assert.True(parsed.MatchesTypeName("Ns.Outer+Inner+Deep"));
        }

        [Fact]
        public void InlineParameterParsingDistinguishesUnspecifiedEmptyAndTypedSignatures()
        {
            Assert.True(FunctionBreakpointNameResolver.TryParse("Ns.Outer.Run", out var anyOverload));
            Assert.Null(anyOverload.InlineParamTypes);

            Assert.True(FunctionBreakpointNameResolver.TryParse("Ns.Outer.Run()", out var zeroArgs));
            Assert.NotNull(zeroArgs.InlineParamTypes);
            Assert.Empty(zeroArgs.InlineParamTypes);

            Assert.True(FunctionBreakpointNameResolver.TryParse("Ns.Outer.Run(int, System.String)", out var twoArgs));
            Assert.Equal(new[] { "int", "System.String" }, twoArgs.InlineParamTypes);
        }

        [Fact]
        public void GlobalPrefixEnforcesExactMatch()
        {
            Assert.True(FunctionBreakpointNameResolver.TryParse("global::Outer+Inner.Run", out var parsed));
            Assert.True(parsed.IsGlobalQualified);
            Assert.True(parsed.MatchesTypeName("Outer+Inner"));
            Assert.False(parsed.MatchesTypeName("OtherNs.Outer+Inner"));
        }

        [Fact]
        public void CheckTypeNameFixesOffByOneDelimiterCheck()
        {
            Assert.True(FunctionBreakpointNameResolver.CheckTypeName("System.Console", "Console"));
            Assert.True(FunctionBreakpointNameResolver.CheckTypeName("Ns.Outer+Inner", "Inner"));
            Assert.True(FunctionBreakpointNameResolver.CheckTypeName("Ns.Outer+Inner", "Outer+Inner"));
            Assert.False(FunctionBreakpointNameResolver.CheckTypeName("System.MyConsole", "Console"));
            Assert.False(FunctionBreakpointNameResolver.CheckTypeName("Ns.OtherOuter+Inner", "Outer+Inner"));
            Assert.True(FunctionBreakpointNameResolver.CheckTypeName("System.Console", "global::System.Console"));
            Assert.False(FunctionBreakpointNameResolver.CheckTypeName("My.System.Console", "global::System.Console"));
        }

        [Theory]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("MethodOnly")]
        [InlineData(".Run")]
        [InlineData("Outer.")]
        [InlineData("Outer..Inner.Run")]
        [InlineData("Outer++Inner.Run")]
        [InlineData("Outer.+Inner.Run")]
        [InlineData("Outer.Inner+Run")]
        [InlineData("Outer.Inner.Run(")]
        [InlineData("Outer.Inner.Run)")]
        [InlineData("Outer.Inner.Run(int, )")]
        public void InvalidFunctionBreakpointNamesAreRejected(string input)
        {
            Assert.False(FunctionBreakpointNameResolver.TryParse(input, out _));
        }

        [Fact]
        public void StatusMessageFormattingDistinguishesStatesAndPreservesSpecificMessages()
        {
            Assert.Null(SoftDebuggerSessionFacade.FormatBreakpointStatusMessage(BreakEventStatus.Bound, false, null));
            Assert.Equal(
                "Debugger is not connected.",
                SoftDebuggerSessionFacade.FormatBreakpointStatusMessage(BreakEventStatus.Disconnected, false, null));
            Assert.Equal(
                "Breakpoint is pending binding.",
                SoftDebuggerSessionFacade.FormatBreakpointStatusMessage(
                    BreakEventStatus.NotBound,
                    false,
                    "The breakpoint could not yet be bound to a valid location"));
            Assert.Equal(
                "Function not yet found or type not loaded.",
                SoftDebuggerSessionFacade.FormatBreakpointStatusMessage(
                    BreakEventStatus.NotBound,
                    true,
                    "The breakpoint could not yet be bound to a valid location"));
            Assert.Equal(
                "No executable code is associated with this location.",
                SoftDebuggerSessionFacade.FormatBreakpointStatusMessage(
                    BreakEventStatus.Invalid,
                    false,
                    "The breakpoint location is invalid. Perhaps the source line does not contain any statements, or the source does not correspond to the current binary"));
            Assert.Equal(
                "Function breakpoint is invalid.",
                SoftDebuggerSessionFacade.FormatBreakpointStatusMessage(BreakEventStatus.Invalid, true, null));
            Assert.Equal(
                "Breakpoint could not be bound.",
                SoftDebuggerSessionFacade.FormatBreakpointStatusMessage(BreakEventStatus.BindError, false, null));
            Assert.Equal(
                "Assembly unloaded",
                SoftDebuggerSessionFacade.FormatBreakpointStatusMessage(BreakEventStatus.NotBound, false, "Assembly unloaded"));
            Assert.Equal(
                "Function breakpoint 'Amb.Outer.Inner.Ping' is ambiguous across multiple types.",
                SoftDebuggerSessionFacade.FormatBreakpointStatusMessage(
                    BreakEventStatus.Invalid,
                    true,
                    "Function breakpoint 'Amb.Outer.Inner.Ping' is ambiguous across multiple types."));
        }
    }
}
