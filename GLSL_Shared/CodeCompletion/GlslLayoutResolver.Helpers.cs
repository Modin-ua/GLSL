using Microsoft.VisualStudio.Text;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace DMS.GLSL.CodeCompletion
{
	internal static partial class GlslLayoutResolver
	{
		private enum CommentState { Normal, Line, Block, String }

		/// <summary>
		/// Read <c>#define A B</c> pairs into a lookup.
		/// </summary>
		private static Dictionary<string, string> ParseTypeAliases(string code)
		{
			var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
			foreach (Match m in DefineAliasRegex.Matches(code))
			{
				aliases[m.Groups[1].Value] = m.Groups[2].Value;
			}
			return aliases;
		}

		/// <summary>
		/// Follow an alias chain, stopping at a cycle or after 8 hops.
		/// </summary>
		private static string ResolveAlias(string name, Dictionary<string, string> aliases)
		{
			int guard = 0;
			while (aliases.TryGetValue(name, out var next) && guard++ < 8)
				name = next;
			return name;
		}

		/// <summary>
		/// Extract struct/buffer field declarations and instance globals.
		/// </summary>
		private static void ParseBlocks(string code, Dictionary<string, string> aliases, Dictionary<string, TypeDef> types, Dictionary<string, string> globals)
		{
			foreach (Match m in BlockHeaderRegex.Matches(code))
			{
				string typeName = m.Groups[1].Value;
				int braceOpen = m.Index + m.Length - 1;
				int braceClose = FindMatchingBrace(code, braceOpen);
				if (braceClose < 0) continue;

				string body = code.Substring(braceOpen + 1, braceClose - braceOpen - 1);
				var td = new TypeDef { Name = typeName };

				foreach (string rawStmt in body.Split(';'))
				{
					string stmt = StripBalancedParens(rawStmt);
					stmt = Regex.Replace(stmt, @"\[[^\]]*\]", " ");
					var words = Regex.Matches(stmt, @"\b[A-Za-z_]\w*\b");
					if (words.Count >= 2)
					{
						string fieldType = ResolveAlias(words[words.Count - 2].Value, aliases);
						string fieldName = words[words.Count - 1].Value;
						td.Fields.Add(new FieldInfo { TypeName = fieldType, Name = fieldName });
					}
				}
				types[typeName] = td;

				string tail = code.Substring(braceClose + 1, Math.Min(128, code.Length - braceClose - 1));
				var instMatch = InstanceRegex.Match(tail);
				if (instMatch.Success)
					globals[instMatch.Groups[1].Value] = typeName;
			}
		}

		/// <summary>
		/// Drop a balanced (...) expression, leaving the rest of the token line.
		/// </summary>
		private static string StripBalancedParens(string text)
		{
			var sb = new StringBuilder(text.Length);
			int depth = 0;
			foreach (char c in text)
			{
				if (c == '(') depth++;
				else if (c == ')') { if (depth > 0) depth--; }
				else if (depth == 0) sb.Append(c);
			}
			return sb.ToString();
		}

		/// <summary>
		/// Find the declared type of <paramref name="varName"/> from the text before the caret.
		/// </summary>
		private static string FindVariableType(string codeBeforeCursor, string varName, Dictionary<string, string> aliases, Dictionary<string, TypeDef> types)
		{
			var declRegex = new Regex($@"\b([A-Za-z_]\w*)\s+{Regex.Escape(varName)}\b\s*(?:\[[^\]]*\])?\s*(?:=|;|,|\))", RegexOptions.Compiled);
			var matches = declRegex.Matches(codeBeforeCursor);
			for (int i = matches.Count - 1; i >= 0; i--)
			{
				string candidateType = ResolveAlias(matches[i].Groups[1].Value, aliases);
				if (types.ContainsKey(candidateType) || VecRegex.IsMatch(candidateType))
					return candidateType;
			}
			return null;
		}

		/// <summary>
		/// Walk back from the dot to collect the identifiers of the member access chain.
		/// </summary>
		private static List<string> ExtractAccessChain(ITextSnapshot snapshot, SnapshotPoint dotPoint)
		{
			var line = dotPoint.GetContainingLine();
			string prefix = snapshot.GetText(line.Start.Position, dotPoint.Position - line.Start.Position);

			var parts = new List<string>();
			int i = prefix.Length - 1;

			while (i >= 0)
			{
				while (i >= 0 && char.IsWhiteSpace(prefix[i])) i--;

				while (i >= 0 && (prefix[i] == ']' || prefix[i] == ')'))
				{
					char closeChar = prefix[i];
					char openChar = closeChar == ']' ? '[' : '(';
					int depth = 1;
					i--;
					while (i >= 0 && depth > 0)
					{
						if (prefix[i] == closeChar) depth++;
						else if (prefix[i] == openChar) depth--;
						i--;
					}
					while (i >= 0 && char.IsWhiteSpace(prefix[i])) i--;
				}

				int end = i;
				while (i >= 0 && (char.IsLetterOrDigit(prefix[i]) || prefix[i] == '_')) i--;
				if (end == i) break;

				parts.Insert(0, prefix.Substring(i + 1, end - i));

				while (i >= 0 && char.IsWhiteSpace(prefix[i])) i--;
				if (i >= 0 && prefix[i] == '.')
				{
					i--;
					continue;
				}
				break;
			}

			return parts;
		}

		/// <summary>
		/// Rewrite VS include hints so includes resolve: replace <c>//!</c> and <c>//?</c> lines with
		/// their trailing content. <paramref name="isRootFile"/> gates <c>//?</c> expansion to the root
		/// file and to <c>#include</c> hints inside headers.
		/// </summary>
		/// <param name="code"></param>
		/// <param name="isRootFile"></param>
		/// <returns></returns>
		private static string PreprocessSpecialComments(string code, bool isRootFile)
		{
			var lines = code.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
			for (int i = 0; i < lines.Length; i++)
			{
				string line = lines[i];

				// '//!' always replaces everything before it on the line.
				int bangIdx = line.IndexOf("//!", StringComparison.Ordinal);
				if (bangIdx >= 0)
				{
					lines[i] = line.Substring(bangIdx + 3);
					continue;
				}

				// '//?' is expanded in the root file, or on '#include' lines in headers (deduped by visited).
				int qIdx = line.IndexOf("//?", StringComparison.Ordinal);
				if (qIdx >= 0 && string.IsNullOrWhiteSpace(line.Substring(0, qIdx)))
				{
					string afterQ = line.Substring(qIdx + 3);
					if (isRootFile || afterQ.TrimStart().StartsWith("#include", StringComparison.Ordinal))
						lines[i] = afterQ;
				}
			}
			return string.Join("\n", lines);
		}

		/// <summary>
		/// Recursively expand #include'd files, guarding against include cycles via <paramref name="visited"/>.
		/// Rewrites <c>//!</c>/<c>//?</c> hints first; <paramref name="isRootFile"/> gates <c>//?</c> expansion to
		/// the root file and to <c>#include</c> lines inside headers.
		/// </summary>
		private static string ExpandIncludes(string code, string filePath, HashSet<string> visited, bool isRootFile = true)
		{
			if (!string.IsNullOrEmpty(filePath))
				visited.Add(Path.GetFullPath(filePath));

			code = PreprocessSpecialComments(code, isRootFile);
			string baseDir = !string.IsNullOrEmpty(filePath) ? Path.GetDirectoryName(filePath) : null;

			return IncludeRegex.Replace(code, match =>
			{
				if (string.IsNullOrEmpty(baseDir)) return string.Empty;
				string relPath = match.Groups[1].Value.Replace('/', Path.DirectorySeparatorChar);
				string fullPath = Path.GetFullPath(Path.Combine(baseDir, relPath));
				if (!File.Exists(fullPath) || visited.Contains(fullPath)) return string.Empty;

				string incText = File.ReadAllText(fullPath);
				return ExpandIncludes(incText, fullPath, visited, isRootFile: false);
			});
		}

		/// <summary>
		/// Remove comments while keeping string literals intact.
		/// </summary>
		private static string StripComments(string code)
		{
			var sb = new StringBuilder(code.Length);
			var state = CommentState.Normal;

			for (int i = 0; i < code.Length; )
			{
				char c = code[i++];
				switch (state)
				{
					case CommentState.Normal:
						if (c == '/' && i < code.Length && code[i] == '/') { state = CommentState.Line; break; }
						if (c == '/' && i < code.Length && code[i] == '*') { state = CommentState.Block; break; }
						if (c == '"') { sb.Append('"'); state = CommentState.String; break; }
						sb.Append(c);
						break;

					case CommentState.Line:
						if (c == '\n') { sb.Append('\n'); state = CommentState.Normal; }
						break;

					case CommentState.Block:
						if (c == '*' && i < code.Length && code[i] == '/') { sb.Append(' '); state = CommentState.Normal; i++; }
						else if (c == '\n') { sb.Append('\n'); }
						break;

					case CommentState.String:
						sb.Append(c);
						if (c == '\\' && i < code.Length) { sb.Append(code[i]); }
						else if (c == '"') { state = CommentState.Normal; }
						break;
				}
			}

			return sb.ToString();
		}


		/// <summary>
		/// Return the index of the } matching an opening {, or -1 if unbalanced.
		/// </summary>
		private static int FindMatchingBrace(string text, int openIndex)
		{
			int depth = 1;
			for (int i = openIndex + 1; i < text.Length; i++)
			{
				if (text[i] == '{') depth++;
				else if (text[i] == '}')
				{
					depth--;
					if (depth == 0) return i;
				}
			}
			return -1;
		}
	}
}
