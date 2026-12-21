using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Threading;
using AvaloniaEdit.Document;
using AvaloniaEdit.Rendering;
using Loaf.Services;
using TextMateSharp.Grammars;
using TextMateSharp.Internal.Grammars;
using TmFontStyle = TextMateSharp.Themes.FontStyle;

namespace Loaf.Views;

/// <summary>
/// Colours the code view with a TextMate grammar. The whole text is tokenised on a worker, then each line is painted
/// from its tokens as the view draws it; until the tokens are in, the text shows plain.
/// </summary>
public sealed class TextMateColorizer(TextView view) : DocumentColorizingTransformer
{
	/// <summary>Past this many lines the rest stays plain: a preview, not an editor.</summary>
	private const int kMaxLines = 200_000;

	/// <summary>A line longer than this is left plain, as minified files have them.</summary>
	private const int kMaxLineLength = 20_000;

	private int[]?[]? mTokens;
	private IBrush?[] mBrushes = [];
	private CancellationTokenSource? mWork;

	/// <summary>Starts colouring text with the grammar for scope, in the dark or light theme; an empty scope leaves it
	/// plain. With keep, the colours from before stay until the new ones are in, as when text is typed.</summary>
	public void Apply(string text, string scope, bool dark, bool keep = false)
	{
		mWork?.Cancel();
		mWork = null;

		if (!keep)
		{
			mTokens = null;
			view.Redraw();
		}

		if (scope.Length == 0 || text.Length == 0)
		{
			return;
		}

		var work = mWork = new CancellationTokenSource();
		var cancel = work.Token;

		_ = Task.Run(() =>
		{
			var (tokens, brushes) = Tokenize(text, scope, dark, cancel);

			Dispatcher.UIThread.Post(() =>
			{
				if (!cancel.IsCancellationRequested && tokens is not null)
				{
					mTokens = tokens;
					mBrushes = brushes;
					view.Redraw();
				}
			});
		}, cancel);
	}

	/// <summary>Moves the colours below a line along with their lines when text with line breaks is taken out after it
	/// or put in, so they stay right until the new ones are in.</summary>
	public void Shift(int line, int removed, int inserted)
	{
		if (mTokens is not { } all || removed == inserted || line > all.Length)
		{
			return;
		}

		var rest = Math.Min(all.Length, line + removed);
		mTokens = [.. all.AsSpan(0, line), .. new int[]?[inserted], .. all.AsSpan(rest)];
	}

	private static (int[]?[]? Tokens, IBrush?[] Brushes) Tokenize(string text, string scope, bool dark, CancellationToken cancel)
	{
		var registry = Grammars.RegistryFor(dark);

		lock (registry)
		{
			var grammar = registry.LoadGrammar(scope);

			if (grammar is null)
			{
				return (null, []);
			}

			var lines = new List<int[]?>();
			IStateStack? state = null;
			var start = 0;
			var used_colors = 0;

			while (start <= text.Length && lines.Count < kMaxLines)
			{
				if (cancel.IsCancellationRequested)
				{
					return (null, []);
				}

				// Lines end as TextDocument ends them: at \r\n, \n or \r.
				var end = start;

				while (end < text.Length && text[end] != '\n' && text[end] != '\r')
				{
					end++;
				}

				var length = end - start;

				if (length <= kMaxLineLength)
				{
					var result = grammar.TokenizeLine2(text.AsMemory(start, length), state, TimeSpan.FromMilliseconds(250));
					state = result.RuleStack;
					lines.Add(result.Tokens);

					for (var index = 1; index < result.Tokens.Length; index += 2)
					{
						used_colors = Math.Max(used_colors, EncodedTokenAttributes.GetForeground(result.Tokens[index]) + 1);
					}
				}
				else
				{
					lines.Add(null);
				}

				if (end >= text.Length)
				{
					break;
				}

				start = end + (text[end] == '\r' && end + 1 < text.Length && text[end + 1] == '\n' ? 2 : 1);
			}

			// Colour 1 is the theme's own text colour: leave that to the view, which uses Loaf's.
			var theme = registry.GetTheme();
			var brushes = new IBrush?[used_colors];

			for (var id = 2; id < used_colors; id++)
			{
				if (theme.GetColor(id) is { Length: > 0 } color && Color.TryParse(color, out var parsed))
				{
					brushes[id] = new ImmutableSolidColorBrush(parsed);
				}
			}

			return ([.. lines], brushes);
		}
	}

	protected override void ColorizeLine(DocumentLine line)
	{
		if (mTokens is not { } all || line.LineNumber > all.Length || all[line.LineNumber - 1] is not { } tokens)
		{
			return;
		}

		for (var index = 0; index + 1 < tokens.Length; index += 2)
		{
			var start = Math.Min(tokens[index], line.Length);
			var end = Math.Min(index + 2 < tokens.Length ? tokens[index + 2] : line.Length, line.Length);

			if (end <= start)
			{
				continue;
			}

			var metadata = tokens[index + 1];
			var foreground = EncodedTokenAttributes.GetForeground(metadata);
			var style = EncodedTokenAttributes.GetFontStyle(metadata);
			var brush = foreground < mBrushes.Length ? mBrushes[foreground] : null;
			var bold = style != TmFontStyle.NotSet && style.HasFlag(TmFontStyle.Bold);
			var italic = style != TmFontStyle.NotSet && style.HasFlag(TmFontStyle.Italic);

			if (brush is null && !bold && !italic)
			{
				continue;
			}

			ChangeLinePart(line.Offset + start, line.Offset + end, element =>
			{
				if (brush is not null)
				{
					element.TextRunProperties.SetForegroundBrush(brush);
				}

				if (bold || italic)
				{
					var typeface = element.TextRunProperties.Typeface;
					element.TextRunProperties.SetTypeface(new Typeface(typeface.FontFamily,
						italic ? FontStyle.Italic : typeface.Style, bold ? FontWeight.Bold : typeface.Weight));
				}
			});
		}
	}
}
