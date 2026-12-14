using Microsoft.VisualStudio.Language.Intellisense;
using Microsoft.VisualStudio.Text;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Media;

namespace DMS.GLSL.CodeCompletion
{
	internal static partial class GlslLayoutResolver
	{
		private sealed class FieldInfo
		{
			public string TypeName;
			public string Name;
		}

		private sealed class TypeDef
		{
			public string Name;
			public readonly List<FieldInfo> Fields = new List<FieldInfo>();
		}

		private static readonly Regex IncludeRegex = new Regex(@"^\s*#include\s+""([^""]+)""", RegexOptions.Multiline | RegexOptions.Compiled);
		private static readonly Regex DefineAliasRegex = new Regex(@"^\s*#define\s+([A-Za-z_]\w*)\s+([A-Za-z_]\w*)\s*$", RegexOptions.Multiline | RegexOptions.Compiled);
		private static readonly Regex DefineAnyRegex = new Regex(@"^\s*#define\s+([A-Za-z_]\w*)", RegexOptions.Multiline | RegexOptions.Compiled);
		private static readonly Regex BlockHeaderRegex = new Regex(@"\b(?:struct|buffer|uniform)\s+([A-Za-z_]\w*)\s*\{", RegexOptions.Compiled);
		private static readonly Regex InstanceRegex = new Regex(@"^\s*([A-Za-z_]\w*)\s*(?:\[[^\]]*\])?\s*;", RegexOptions.Compiled);
		private static readonly Regex TopLevelDeclRegex = new Regex(@"(?:^|\n)\s*(?:const\s+)?([A-Za-z_]\w*)\s+([A-Za-z_]\w*)\s*(?:\(|=|\[|;)", RegexOptions.Compiled);
		private static readonly Regex VecRegex = new Regex(@"^[biud]?vec([234])$", RegexOptions.Compiled);

		private static readonly HashSet<string> ControlKeywords = new HashSet<string>(StringComparer.Ordinal)
		{
			"if", "else", "for", "while", "do", "switch", "case", "return", "struct", "layout", "uniform", "buffer", "in", "out", "inout"
		};

		/// <summary>
		/// Resolve the field completions for the member chain ending at <paramref name="dotPoint"/>.
		/// Returns null when no fields apply (e.g. an int) so the caller can dismiss the popup.
		/// </summary>
		public static List<Completion> ResolveMembers(ITextBuffer buffer, ITextSnapshot snapshot, SnapshotPoint dotPoint, ImageSource fieldGlyph)
		{
			var chain = ExtractAccessChain(snapshot, dotPoint);
			if (chain.Count == 0) return null;

			string currentFilePath = null;
			if (buffer.Properties.TryGetProperty(typeof(ITextDocument), out ITextDocument doc))
				currentFilePath = doc.FilePath;

			string combinedCode = ExpandIncludes(snapshot.GetText(), currentFilePath, new HashSet<string>(StringComparer.OrdinalIgnoreCase), isRootFile: true);
			var aliases = ParseTypeAliases(combinedCode);
			string cleanCode = StripComments(combinedCode);

			var types = new Dictionary<string, TypeDef>(StringComparer.Ordinal);
			var globals = new Dictionary<string, string>(StringComparer.Ordinal);
			ParseBlocks(cleanCode, aliases, types, globals);

			string rootName = ResolveAlias(chain[0], aliases);
			string textBeforeCursor = StripComments(snapshot.GetText(0, dotPoint.Position));

			string currentType = types.ContainsKey(rootName) ? rootName
							  : FindVariableType(textBeforeCursor, chain[0], aliases, types)
							  ?? (globals.TryGetValue(chain[0], out var gType) ? gType : null);

			if (string.IsNullOrEmpty(currentType)) return null;
			currentType = ResolveAlias(currentType, aliases);

			for (int i = 1; i < chain.Count; i++)
			{
				if (!types.TryGetValue(currentType, out var td)) return null;
				var field = td.Fields.FirstOrDefault(f => f.Name == chain[i]);
				if (field == null) return null;
				currentType = ResolveAlias(field.TypeName, aliases);
			}

			if (types.TryGetValue(currentType, out var targetType))
			{
				return targetType.Fields
					.Select(f => GlslCompletionSource.NewCompletion(f.Name, fieldGlyph, $"{f.TypeName} {f.Name}"))
					.ToList();
			}

			var vecMatch = VecRegex.Match(currentType);
			if (vecMatch.Success)
			{
				int dim = int.Parse(vecMatch.Groups[1].Value);
				var sets = new[] { new[] { "x", "y", "z", "w" }, new[] { "r", "g", "b", "a" }, new[] { "s", "t", "p", "q" } };
				var list = new List<Completion>(dim * 3);
				foreach (var set in sets)
				{
					for (int c = 0; c < dim; c++)
						list.Add(GlslCompletionSource.NewCompletion(set[c], fieldGlyph, set[c]));
				}
				return list;
			}

			return null;
		}

		/// <summary>
		/// Return the struct/buffer types, globals and macros declared in the file's #include'd files.
		/// Returns null when the file includes nothing resolvable.
		/// </summary>
		public static List<Completion> ResolveIncludeSymbols(ITextBuffer buffer, ITextSnapshot snapshot, ImageSource typeGlyph, ImageSource symbolGlyph)
		{
			string currentFilePath = null;
			if (buffer.Properties.TryGetProperty(typeof(ITextDocument), out ITextDocument doc))
				currentFilePath = doc.FilePath;

			if (string.IsNullOrEmpty(currentFilePath)) return null;

			// Expand root file WITH PreprocessSpecialComments so '//!' and '//?' includes are rewritten first.
			string preprocessedRoot = PreprocessSpecialComments(snapshot.GetText(), isRootFile: true);
			var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Path.GetFullPath(currentFilePath) };
			string baseDir = Path.GetDirectoryName(currentFilePath);
			var sb = new StringBuilder();

			foreach (Match m in IncludeRegex.Matches(preprocessedRoot))
			{
				string relPath = m.Groups[1].Value.Replace('/', Path.DirectorySeparatorChar);
				string fullPath = Path.GetFullPath(Path.Combine(baseDir, relPath));
				if (File.Exists(fullPath) && !visited.Contains(fullPath))
					sb.AppendLine(ExpandIncludes(File.ReadAllText(fullPath), fullPath, visited, isRootFile: false));
			}

			if (sb.Length == 0) return null;

			string rawIncluded = sb.ToString();
			var aliases = ParseTypeAliases(rawIncluded);
			string cleanIncluded = StripComments(rawIncluded);

			var types = new Dictionary<string, TypeDef>(StringComparer.Ordinal);
			var globals = new Dictionary<string, string>(StringComparer.Ordinal);
			ParseBlocks(cleanIncluded, aliases, types, globals);

			var seen = new HashSet<string>(StringComparer.Ordinal);
			var list = new List<Completion>();

			foreach (var typeName in types.Keys)
			{
				if (seen.Add(typeName))
					list.Add(GlslCompletionSource.NewCompletion(typeName, typeGlyph, $"struct/buffer {typeName}"));
			}

			foreach (var kv in globals)
			{
				if (seen.Add(kv.Key))
					list.Add(GlslCompletionSource.NewCompletion(kv.Key, symbolGlyph, $"{kv.Value} {kv.Key}"));
			}

			foreach (Match dm in DefineAnyRegex.Matches(rawIncluded))
			{
				string name = dm.Groups[1].Value;
				if (seen.Add(name))
				{
					string desc = aliases.TryGetValue(name, out var target) ? $"#define {name} {target}" : "#define";
					list.Add(GlslCompletionSource.NewCompletion(name, symbolGlyph, desc));
				}
			}

			foreach (Match fm in TopLevelDeclRegex.Matches(cleanIncluded))
			{
				string retType = fm.Groups[1].Value;
				string name = fm.Groups[2].Value;
				if (!ControlKeywords.Contains(retType) && !ControlKeywords.Contains(name) && seen.Add(name))
					list.Add(GlslCompletionSource.NewCompletion(name, symbolGlyph, $"{retType} {name}"));
			}

			return list;
		}
	}
}
