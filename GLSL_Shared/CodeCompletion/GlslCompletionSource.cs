using GLSLhelper;
using Microsoft.VisualStudio.Language.Intellisense;
using Microsoft.VisualStudio.Language.StandardClassification;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Classification;
using Microsoft.VisualStudio.Utilities;
using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.Linq;
using System.Windows.Media;

namespace DMS.GLSL.CodeCompletion
{
	[Export(typeof(ICompletionSourceProvider))]
	[ContentType("glslShader")]
	[Name("glslCompletion")]
	internal class GlslCompletionSourceProvider : ICompletionSourceProvider
	{
		[ImportingConstructor]
		public GlslCompletionSourceProvider(IClassifierAggregatorService classifierAggregatorService, IGlyphService glyphService)
		{
			if (glyphService is null)
				throw new ArgumentNullException(nameof(glyphService));

			this.classifierAggregatorService = classifierAggregatorService ?? throw new ArgumentNullException(nameof(classifierAggregatorService));
			identifier = glyphService.GetGlyph(StandardGlyphGroup.GlyphGroupVariable, StandardGlyphItem.GlyphItemFriend);
			fieldGlyph = glyphService.GetGlyph(StandardGlyphGroup.GlyphGroupField, StandardGlyphItem.GlyphItemPublic);

			var keyword = glyphService.GetGlyph(StandardGlyphGroup.GlyphKeyword, StandardGlyphItem.GlyphItemPublic);
			var function = glyphService.GetGlyph(StandardGlyphGroup.GlyphGroupMethod, StandardGlyphItem.GlyphItemPublic);
			var variable = glyphService.GetGlyph(StandardGlyphGroup.GlyphGroupVariable, StandardGlyphItem.GlyphItemPublic);
			ImageSource ConvertReservedType(TokenType type)
			{
				switch (type)
				{
					case TokenType.Keyword: return keyword;
					case TokenType.Function: return function;
					case TokenType.Variable: return variable;
					default: return identifier;
				}
			}
			foreach (var var in GlslSpecification.ReservedWords)
			{
				staticCompletions.Add(GlslCompletionSource.NewCompletion(var.Key, ConvertReservedType(var.Value)));
			}
			staticCompletions.Sort((a, b) => a.DisplayText.CompareTo(b.DisplayText));
		}

		public ICompletionSource TryCreateCompletionSource(ITextBuffer textBuffer)
		{
			var classifier = classifierAggregatorService.GetClassifier(textBuffer);
			return new GlslCompletionSource(textBuffer, staticCompletions, identifier, fieldGlyph, classifier);
		}

		private readonly IClassifierAggregatorService classifierAggregatorService;
		private readonly ImageSource identifier;
		private readonly ImageSource fieldGlyph;
		private readonly List<Completion> staticCompletions = new List<Completion>();
	}

	internal class GlslCompletionSource : ICompletionSource
	{
		private readonly ITextBuffer currentBuffer;
		private bool _disposed = false;
		private readonly IEnumerable<Completion> staticCompletions;
		private readonly Func<SnapshotSpan, IEnumerable<string>> queryIdentifiers;
		private readonly ImageSource imgIdentifier;
		private readonly ImageSource imgField;

		public GlslCompletionSource(ITextBuffer buffer, IEnumerable<Completion> staticCompletions, ImageSource identifier, ImageSource fieldGlyph, IClassifier classifier)
		{
			currentBuffer = buffer;
			this.staticCompletions = staticCompletions;
			imgIdentifier = identifier;
			imgField = fieldGlyph;

			queryIdentifiers = (snapshotSpan) =>
			{
				var tokens = classifier.GetClassificationSpans(snapshotSpan);
				var filtered = from token in tokens
							   where token.ClassificationType.IsOfType(PredefinedClassificationTypeNames.Identifier)
								&& !token.Span.Contains(snapshotSpan.End - 1)
							   let text = token.Span.GetText()
							   orderby text
							   select text;
				return filtered.Distinct();
			};
		}

		/// <summary>
		/// Build the completion set for the trigger point: struct/buffer members after '.', or
		/// identifiers plus symbols from #include'd files, deduped and sorted.
		/// </summary>
		public void AugmentCompletionSession(ICompletionSession session, IList<CompletionSet> completionSets)
		{
			if (_disposed) throw new ObjectDisposedException(nameof(GlslCompletionSource));

			var snapshot = currentBuffer.CurrentSnapshot;
			var triggerPoint = (SnapshotPoint)session.GetTriggerPoint(snapshot);
			if (triggerPoint == default) return;

			var start = NonIdentifierPositionBefore(triggerPoint);

			// If triggered after '.', ONLY show resolved members (return early so empty results dismiss the popup)
			if (start > snapshot.GetLineFromPosition(start).Start && (start - 1).GetChar() == '.')
			{
				var memberCompletions = GlslLayoutResolver.ResolveMembers(currentBuffer, snapshot, start - 1, imgField);
				if (memberCompletions != null && memberCompletions.Count > 0)
				{
					SortCompletions(memberCompletions);
					var memberApplicableTo = snapshot.CreateTrackingSpan(new SnapshotSpan(start, triggerPoint), SpanTrackingMode.EdgeInclusive);
					completionSets.Add(new CompletionSet("Members", "Members", memberApplicableTo, memberCompletions, Enumerable.Empty<Completion>()));
				}
				return;
			}

			var completions = new List<Completion>();
			var seen = new HashSet<string>(StringComparer.Ordinal);

			var startToPosition = new Span(0, triggerPoint.Position);
			foreach (var identifier in queryIdentifiers.Invoke(new SnapshotSpan(snapshot, startToPosition)))
			{
				if (seen.Add(identifier))
					completions.Add(NewCompletion(identifier, imgIdentifier));
			}

			var includeCompletions = GlslLayoutResolver.ResolveIncludeSymbols(currentBuffer, snapshot, imgField, imgIdentifier);
			if (includeCompletions != null)
			{
				foreach (var inc in includeCompletions)
				{
					if (seen.Add(inc.DisplayText))
						completions.Add(inc);
				}
			}

			foreach (var stat in staticCompletions)
			{
				if (seen.Add(stat.DisplayText))
					completions.Add(stat);
			}

			SortCompletions(completions);

			var applicableTo = snapshot.CreateTrackingSpan(new SnapshotSpan(start, triggerPoint), SpanTrackingMode.EdgeInclusive);
			completionSets.Add(new CompletionSet("All", "All", applicableTo, completions, Enumerable.Empty<Completion>()));
		}

		/// <summary>
		/// Sort with underscore-prefixed (layout) names first, then case-insensitively.
		/// </summary>
		private static void SortCompletions(List<Completion> items)
		{
			items.Sort((a, b) =>
			{
				bool aUnder = a.DisplayText.StartsWith("_", StringComparison.Ordinal);
				bool bUnder = b.DisplayText.StartsWith("_", StringComparison.Ordinal);
				if (aUnder != bUnder) return aUnder ? 1 : -1;
				return string.Compare(a.DisplayText, b.DisplayText, StringComparison.OrdinalIgnoreCase);
			});
		}


		public static Completion NewCompletion(string text, ImageSource image, string description = null)
		{
			return new Completion(text, text, description, image, null);
		}

		public void Dispose()
		{
			_disposed = true;
		}

		private static SnapshotPoint NonIdentifierPositionBefore(SnapshotPoint triggerPoint)
		{
			var line = triggerPoint.GetContainingLine();
			SnapshotPoint start = triggerPoint;
			while (start > line.Start && GlslSpecification.IsIdentifierChar((start - 1).GetChar()))
			{
				start -= 1;
			}
			return start;
		}
	}
}
