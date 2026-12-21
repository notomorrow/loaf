namespace Loaf.Diff;

/// <summary>
/// Diffs text word by word, for the highlights inside a changed block and for merging two edits to the same lines. A
/// word is a run of letters, digits and underscores, a run of spaces and tabs, a line break, or any other character
/// alone.
/// </summary>
public static class WordDiff
{
	/// <summary>Past this many characters on a side, a block is shown changed whole.</summary>
	private const int kMaxBlockChars = 64 * 1024;

	/// <summary>
	/// The words that differ between a's lines a_start to a_start + a_count and b's, as character ranges in each
	/// whole text. Both are empty when either block is empty, or too big or too different for the highlights to help.
	/// </summary>
	public static (List<TextSpan> Left, List<TextSpan> Right) Compute(TextLines a, int a_start, int a_count, TextLines b, int b_start, int b_count)
	{
		var left = new List<TextSpan>();
		var right = new List<TextSpan>();

		if (a_count == 0 || b_count == 0)
		{
			return (left, right);
		}

		var a_offset = a.StartOf(a_start);
		var b_offset = b.StartOf(b_start);
		var a_text = a.Slice(a_start, a_count);
		var b_text = b.Slice(b_start, b_count);

		if (a_text.Length > kMaxBlockChars || b_text.Length > kMaxBlockChars)
		{
			return (left, right);
		}

		var interner = new Interner();
		var a_words = Tokenize(a_text, interner, normalize_breaks: true);
		var b_words = Tokenize(b_text, interner, normalize_breaks: true);
		var edits = SequenceDiff.Diff(a_words.Ids, b_words.Ids, interner.Count, DiffAlgorithm.Myers);
		Slide(edits, a_words, b_words, interner);
		edits = Tidy(edits, a_words, a_text);

		// Highlights are noise when almost nothing is the same: the block's colour says it all.
		var same = a_text.Length;

		foreach (var edit in edits)
		{
			same -= a_words.Starts[edit.AEnd] - a_words.Starts[edit.AStart];
		}

		if (same * 5 < Math.Max(a_text.Length, b_text.Length))
		{
			return (left, right);
		}

		foreach (var edit in edits)
		{
			AddSpan(left, a_words, edit.AStart, edit.AEnd, a_text, a_offset);
			AddSpan(right, b_words, edit.BStart, edit.BEnd, b_text, b_offset);
		}

		return (left, right);
	}

	/// <summary>Adds the words from start to end as a span, leaving out a line break at either edge.</summary>
	private static void AddSpan(List<TextSpan> spans, Words words, int start, int end, ReadOnlySpan<char> text, int offset)
	{
		var from = words.Starts[start];
		var to = words.Starts[end];

		while (from < to && text[from] is '\r' or '\n')
		{
			from++;
		}

		while (to > from && text[to - 1] is '\r' or '\n')
		{
			to--;
		}

		if (to > from)
		{
			spans.Add(new TextSpan(offset + from, to - from));
		}
	}

	/// <summary>
	/// Moves words that were only added or only removed to where someone would say they were: a whole line rather than
	/// the end of one and the start of the next, or a word with the space on its outside. The result is the same text.
	/// </summary>
	internal static void Slide(List<Edit> edits, Words a_words, Words b_words, Interner interner)
	{
		var line_break = interner.Id("\n");

		for (var index = 0; index < edits.Count; index++)
		{
			var edit = edits[index];

			if (edit.ACount > 0 == edit.BCount > 0)
			{
				continue;
			}

			var added = edit.ACount == 0;
			var ids = added ? b_words.Ids : a_words.Ids;
			var (start, count) = added ? (edit.BStart, edit.BCount) : (edit.AStart, edit.ACount);
			var low = index == 0 ? 0 : (added ? edits[index - 1].BEnd : edits[index - 1].AEnd) + 1;
			var high = index + 1 == edits.Count ? ids.Length : (added ? edits[index + 1].BStart : edits[index + 1].AStart) - 1;
			var best = start;
			var best_score = Score(ids, start, count, line_break);

			for (var at = start; at > low && ids[at - 1] == ids[at + count - 1]; at--)
			{
				Try(at - 1);
			}

			for (var at = start; at + count < high && ids[at] == ids[at + count]; at++)
			{
				Try(at + 1);
			}

			edits[index] = edit with { AStart = edit.AStart + best - start, BStart = edit.BStart + best - start };

			void Try(int at)
			{
				var score = Score(ids, at, count, line_break);

				if (score > best_score)
				{
					best = at;
					best_score = score;
				}
			}
		}
	}

	/// <summary>How well count words at start stand alone: 2 for whole lines, 1 for the rest of a line or its start.</summary>
	private static int Score(int[] ids, int start, int count, int line_break)
	{
		var end = start + count;
		var from_start = start == 0 || ids[start - 1] == line_break;
		var to_end = end == ids.Length || ids[end] == line_break;
		return from_start && ids[end - 1] == line_break || ids[start] == line_break && to_end ? 2 : from_start || to_end ? 1 : 0;
	}

	/// <summary>
	/// Joins changes that only a space or one punctuation mark keeps apart, so a rewritten phrase shows as one change
	/// rather than every other word.
	/// </summary>
	private static List<Edit> Tidy(List<Edit> edits, Words a_words, ReadOnlySpan<char> a_text)
	{
		if (edits.Count < 2)
		{
			return edits;
		}

		var tidy = new List<Edit>(edits.Count) { edits[0] };

		for (var index = 1; index < edits.Count; index++)
		{
			var last = tidy[^1];
			var edit = edits[index];
			var gap_start = last.AEnd;

			if (edit.AStart - gap_start == 1 && IsGlue(a_text[a_words.Starts[gap_start]..a_words.Starts[gap_start + 1]])
				&& last.ACount + last.BCount > 1 && edit.ACount + edit.BCount > 1)
			{
				tidy[^1] = new Edit(last.AStart, edit.AEnd - last.AStart, last.BStart, edit.BEnd - last.BStart);
			}
			else
			{
				tidy.Add(edit);
			}
		}

		return tidy;
	}

	private static bool IsGlue(ReadOnlySpan<char> word) =>
		word.Length > 0 && word[0] is not '\r' and not '\n' && (char.IsWhiteSpace(word[0]) || word.Length == 1 && !char.IsLetterOrDigit(word[0]));

	/// <summary>A text's words: their ids, and where each starts, with one more entry for the end.</summary>
	internal sealed class Words(int[] ids, int[] starts)
	{
		public int[] Ids { get; } = ids;

		public int[] Starts { get; } = starts;

		public int Count => Ids.Length;
	}

	/// <summary>Cuts text into words. With normalize_breaks, \r\n, \r and \n are the same word.</summary>
	internal static Words Tokenize(ReadOnlySpan<char> text, Interner interner, bool normalize_breaks)
	{
		var ids = new List<int>(text.Length / 3 + 1);
		var starts = new List<int>(text.Length / 3 + 2);
		var index = 0;

		while (index < text.Length)
		{
			var start = index;
			var c = text[index];

			if (c is '\r' or '\n')
			{
				index += c == '\r' && index + 1 < text.Length && text[index + 1] == '\n' ? 2 : 1;
				starts.Add(start);
				ids.Add(normalize_breaks ? interner.Id("\n") : interner.Id(text[start..index]));
				continue;
			}

			if (IsWordChar(c))
			{
				while (index < text.Length && IsWordChar(text[index]))
				{
					index++;
				}
			}
			else if (c is ' ' or '\t')
			{
				while (index < text.Length && text[index] is ' ' or '\t')
				{
					index++;
				}
			}
			else
			{
				index += char.IsHighSurrogate(c) && index + 1 < text.Length ? 2 : 1;
			}

			starts.Add(start);
			ids.Add(interner.Id(text[start..index]));
		}

		starts.Add(text.Length);
		return new Words([.. ids], [.. starts]);
	}

	private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_';
}
