using System;
using System.Collections.Generic;
using Mono.Debugging.Client;

namespace Mono.Debugging.Soft
{
	public sealed class ParsedFunctionBreakpoint
	{
		internal ParsedFunctionBreakpoint (
			string rawFunctionName,
			string normalizedTypeName,
			string methodName,
			bool isGlobalQualified,
			bool hasExplicitNestedDelimiter,
			string[] inlineParamTypes,
			IReadOnlyList<string> typeNameCandidates,
			IReadOnlyList<string> typeLoadFilterNames)
		{
			RawFunctionName = rawFunctionName;
			NormalizedTypeName = normalizedTypeName;
			MethodName = methodName;
			IsGlobalQualified = isGlobalQualified;
			HasExplicitNestedDelimiter = hasExplicitNestedDelimiter;
			InlineParamTypes = inlineParamTypes;
			TypeNameCandidates = typeNameCandidates;
			TypeLoadFilterNames = typeLoadFilterNames;
		}

		public string RawFunctionName { get; }
		public string NormalizedTypeName { get; }
		public string MethodName { get; }
		public bool IsGlobalQualified { get; }
		public bool HasExplicitNestedDelimiter { get; }
		public string[] InlineParamTypes { get; }
		public IReadOnlyList<string> TypeNameCandidates { get; }
		public IReadOnlyList<string> TypeLoadFilterNames { get; }

		public bool MatchesTypeName (string loadedTypeFullName)
		{
			if (string.IsNullOrEmpty (loadedTypeFullName))
				return false;

			for (int i = 0; i < TypeNameCandidates.Count; i++) {
				if (FunctionBreakpointNameResolver.CheckTypeName (loadedTypeFullName, TypeNameCandidates[i], IsGlobalQualified))
					return true;
			}

			return false;
		}
	}

	public static class FunctionBreakpointNameResolver
	{
		const int MaxTypeSegments = 64;

		public static bool TryParse (string functionName, out ParsedFunctionBreakpoint parsed)
		{
			parsed = null;
			if (string.IsNullOrWhiteSpace (functionName))
				return false;

			var trimmed = functionName.Trim ();
			int openParen = FindTopLevelChar (trimmed, '(');
			string head;
			string[] inlineParamTypes = null;
			if (openParen >= 0) {
				if (trimmed[trimmed.Length - 1] != ')')
					return false;

				int closeParen = trimmed.Length - 1;
				if (closeParen <= openParen)
					return false;

				string paramSlice = trimmed.Substring (openParen + 1, closeParen - (openParen + 1)).Trim ();
				if (paramSlice.Length == 0) {
					inlineParamTypes = Array.Empty<string> ();
				} else if (!FunctionBreakpoint.TryParseParameters (trimmed, openParen + 1, closeParen, out inlineParamTypes)) {
					return false;
				} else {
					for (int i = 0; i < inlineParamTypes.Length; i++) {
						if (string.IsNullOrWhiteSpace (inlineParamTypes[i]))
							return false;
					}
				}

				head = trimmed.Substring (0, openParen).TrimEnd ();
			} else {
				if (FindTopLevelChar (trimmed, ')') >= 0)
					return false;
				head = trimmed;
			}

			if (head.Length == 0)
				return false;

			int methodDot = FindLastTopLevelDot (head);
			if (methodDot <= 0 || methodDot + 1 >= head.Length)
				return false;

			string rawTypePart = head.Substring (0, methodDot).Trim ();
			string methodName = head.Substring (methodDot + 1).Trim ();
			if (rawTypePart.Length == 0 || methodName.Length == 0)
				return false;

			if (methodName.IndexOf ('+') >= 0 || methodName.IndexOf ('.') >= 0)
				return false;

			bool isGlobalQualified = false;
			string normalizedType = rawTypePart;
			if (normalizedType.StartsWith ("global::", StringComparison.Ordinal)) {
				isGlobalQualified = true;
				normalizedType = normalizedType.Substring ("global::".Length).TrimStart ();
			} else if (normalizedType.StartsWith ("::", StringComparison.Ordinal)) {
				isGlobalQualified = true;
				normalizedType = normalizedType.Substring ("::".Length).TrimStart ();
			}

			if (!IsValidTypeSpec (normalizedType))
				return false;

			bool hasExplicitPlus = FindTopLevelChar (normalizedType, '+') >= 0;
			var candidates = BuildClrTypeNameCandidates (normalizedType);
			if (candidates.Count == 0)
				return false;

			var filterNames = BuildTypeLoadFilterNames (candidates);
			parsed = new ParsedFunctionBreakpoint (
				trimmed,
				normalizedType,
				methodName,
				isGlobalQualified,
				hasExplicitPlus,
				inlineParamTypes,
				candidates,
				filterNames);
			return true;
		}

		public static IReadOnlyList<string> BuildClrTypeNameCandidates (string normalizedTypeName)
		{
			var candidates = new List<string> ();
			if (!IsValidTypeSpec (normalizedTypeName))
				return candidates;

			int firstPlus = FindTopLevelChar (normalizedTypeName, '+');
			string outerPrefix;
			string nestedSuffix;
			if (firstPlus >= 0) {
				outerPrefix = normalizedTypeName.Substring (0, firstPlus);
				// Inside a nested type, '.' at top level can only be a nested type separator, never a namespace.
				nestedSuffix = "+" + ReplaceTopLevelDotsWithPlus (normalizedTypeName.Substring (firstPlus + 1));
			} else {
				outerPrefix = normalizedTypeName;
				nestedSuffix = string.Empty;
			}

			var dotIndices = FindTopLevelDotIndices (outerPrefix);
			if (dotIndices.Count + 1 > MaxTypeSegments)
				return candidates;

			// Every valid CLR split has namespaces on the left ('.') and nested types on the right ('+').
			// Preserve explicit '+' boundaries in nestedSuffix and never convert '+' back to '.'.
			var seen = new HashSet<string> (StringComparer.Ordinal);
			for (int convertedFromRight = 0; convertedFromRight <= dotIndices.Count; convertedFromRight++) {
				var chars = outerPrefix.ToCharArray ();
				for (int i = dotIndices.Count - convertedFromRight; i < dotIndices.Count; i++) {
					chars[dotIndices[i]] = '+';
				}
				string candidate = new string (chars) + nestedSuffix;
				if (seen.Add (candidate))
					candidates.Add (candidate);
			}

			return candidates;
		}

		public static IReadOnlyList<string> BuildTypeLoadFilterNames (IReadOnlyList<string> typeNameCandidates)
		{
			var result = new List<string> ();
			var seen = new HashSet<string> (StringComparer.Ordinal);
			if (typeNameCandidates == null)
				return result;

			for (int i = 0; i < typeNameCandidates.Count; i++) {
				string candidate = typeNameCandidates[i];
				if (string.IsNullOrEmpty (candidate))
					continue;

				if (seen.Add (candidate))
					result.Add (candidate);

				// Include enclosing outer types so loading Outer can immediately resolve unexecuted Outer+Inner.
				var plusIndices = FindTopLevelCharIndices (candidate, '+');
				if (plusIndices.Count > 0) {
					// Mono's SDB agent matches TypeLoad TypeNameFilter against mono_type_full_name(),
					// which uses '/' for nested types (e.g., "Ns.Outer/Inner").
					string monoSlashName = ReplaceTopLevelChar (candidate, '+', '/');
					if (seen.Add (monoSlashName))
						result.Add (monoSlashName);

					for (int p = 0; p < plusIndices.Count; p++) {
						string ancestor = candidate.Substring (0, plusIndices[p]);
						if (ancestor.Length > 0) {
							if (seen.Add (ancestor))
								result.Add (ancestor);
							if (ancestor.IndexOf ('+') >= 0) {
								string monoAncestor = ReplaceTopLevelChar (ancestor, '+', '/');
								if (seen.Add (monoAncestor))
									result.Add (monoAncestor);
							}
						}
					}
				}
			}

			return result;
		}

		public static string GetOutermostTypeName (string clrTypeName)
		{
			if (string.IsNullOrEmpty (clrTypeName))
				return clrTypeName;

			int firstPlus = FindTopLevelChar (clrTypeName, '+');
			return firstPlus > 0 ? clrTypeName.Substring (0, firstPlus) : clrTypeName;
		}

		public static bool CheckTypeName (string typeName, string name)
		{
			if (string.IsNullOrEmpty (name))
				return true;

			if (name.StartsWith ("global::", StringComparison.Ordinal))
				return CheckTypeName (typeName, name.Substring ("global::".Length), true);

			if (name.StartsWith ("::", StringComparison.Ordinal))
				return CheckTypeName (typeName, name.Substring ("::".Length), true);

			return CheckTypeName (typeName, name, false);
		}

		public static bool CheckTypeName (string typeName, string name, bool exactOnly)
		{
			if (string.IsNullOrEmpty (name))
				return true;

			if (string.IsNullOrEmpty (typeName))
				return false;

			if (exactOnly)
				return string.Equals (typeName, name, StringComparison.Ordinal);

			if (typeName.Length > name.Length) {
				if (!typeName.EndsWith (name, StringComparison.Ordinal))
					return false;

				char delim = typeName[typeName.Length - name.Length - 1];
				return delim == '.' || delim == '+';
			}

			return string.Equals (typeName, name, StringComparison.Ordinal);
		}

		static bool IsValidTypeSpec (string typeSpec)
		{
			if (string.IsNullOrEmpty (typeSpec))
				return false;

			if (typeSpec[0] == '.' || typeSpec[0] == '+' || typeSpec[typeSpec.Length - 1] == '.' || typeSpec[typeSpec.Length - 1] == '+')
				return false;

			int angleDepth = 0;
			int segmentCount = 1;
			char prev = '\0';
			for (int i = 0; i < typeSpec.Length; i++) {
				char ch = typeSpec[i];
				if (ch == '<') {
					angleDepth++;
				} else if (ch == '>') {
					angleDepth--;
					if (angleDepth < 0)
						return false;
				} else if (angleDepth == 0 && (ch == '.' || ch == '+')) {
					if (prev == '.' || prev == '+')
						return false;
					segmentCount++;
					if (segmentCount > MaxTypeSegments)
						return false;
				}
				prev = ch;
			}

			return angleDepth == 0;
		}

		static int FindTopLevelChar (string value, char target)
		{
			int angleDepth = 0;
			for (int i = 0; i < value.Length; i++) {
				char ch = value[i];
				if (ch == '<')
					angleDepth++;
				else if (ch == '>' && angleDepth > 0)
					angleDepth--;
				else if (angleDepth == 0 && ch == target)
					return i;
			}
			return -1;
		}

		static int FindLastTopLevelDot (string value)
		{
			int angleDepth = 0;
			for (int i = value.Length - 1; i >= 0; i--) {
				char ch = value[i];
				if (ch == '>')
					angleDepth++;
				else if (ch == '<' && angleDepth > 0)
					angleDepth--;
				else if (angleDepth == 0 && ch == '.')
					return i;
			}
			return -1;
		}

		static List<int> FindTopLevelDotIndices (string value)
		{
			return FindTopLevelCharIndices (value, '.');
		}

		static List<int> FindTopLevelCharIndices (string value, char target)
		{
			var indices = new List<int> ();
			int angleDepth = 0;
			for (int i = 0; i < value.Length; i++) {
				char ch = value[i];
				if (ch == '<')
					angleDepth++;
				else if (ch == '>' && angleDepth > 0)
					angleDepth--;
				else if (angleDepth == 0 && ch == target)
					indices.Add (i);
			}
			return indices;
		}

		static string ReplaceTopLevelDotsWithPlus (string value)
		{
			return ReplaceTopLevelChar (value, '.', '+');
		}

		static string ReplaceTopLevelChar (string value, char fromChar, char toChar)
		{
			var chars = value.ToCharArray ();
			int angleDepth = 0;
			for (int i = 0; i < chars.Length; i++) {
				char ch = chars[i];
				if (ch == '<')
					angleDepth++;
				else if (ch == '>' && angleDepth > 0)
					angleDepth--;
				else if (angleDepth == 0 && ch == fromChar)
					chars[i] = toChar;
			}
			return new string (chars);
		}
	}
}
