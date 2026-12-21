namespace Loaf.Diff;

/// <summary>
/// git's indent heuristic. A block that was only added or only removed can often sit a few lines higher or lower with
/// the same result, as when a new function's closing brace matches the one before it. This picks the place whose edges
/// fall on blank lines and block boundaries, scored as git scores it, so the block shows as what was written.
/// </summary>
internal static class IndentHeuristic
{
	private const int kMaxIndent = 200;
	private const int kMaxBlanks = 20;
	private const int kMaxSliding = 100;

	private const int kStartOfFilePenalty = 1;
	private const int kEndOfFilePenalty = 21;
	private const int kTotalBlankWeight = -30;
	private const int kPostBlankWeight = 6;
	private const int kRelativeIndentPenalty = -4;
	private const int kRelativeIndentWithBlankPenalty = 10;
	private const int kRelativeOutdentPenalty = 24;
	private const int kRelativeOutdentWithBlankPenalty = 17;
	private const int kRelativeDedentPenalty = 23;
	private const int kRelativeDedentWithBlankPenalty = 17;
	private const int kIndentWeight = 60;

	/// <summary>Slides each pure insert or delete in edits to its best place, keeping an equal line between edits.</summary>
	public static void Apply(List<Edit> edits, int[] a_ids, int[] b_ids, TextLines a_text, TextLines b_text)
	{
		for (var index = 0; index < edits.Count; index++)
		{
			var edit = edits[index];
			var has_previous = index > 0;
			var has_next = index + 1 < edits.Count;

			if (edit.ACount == 0 && edit.BCount > 0)
			{
				var low = has_previous ? edits[index - 1].BEnd + 1 : 0;
				var high = has_next ? edits[index + 1].BStart - 1 : b_ids.Length;
				var shift = BestShift(b_ids, b_text, edit.BStart, edit.BCount, low, high);

				if (shift != 0)
				{
					edits[index] = edit with { AStart = edit.AStart + shift, BStart = edit.BStart + shift };
				}
			}
			else if (edit.BCount == 0 && edit.ACount > 0)
			{
				var low = has_previous ? edits[index - 1].AEnd + 1 : 0;
				var high = has_next ? edits[index + 1].AStart - 1 : a_ids.Length;
				var shift = BestShift(a_ids, a_text, edit.AStart, edit.ACount, low, high);

				if (shift != 0)
				{
					edits[index] = edit with { AStart = edit.AStart + shift, BStart = edit.BStart + shift };
				}
			}
		}
	}

	/// <summary>How far to move the block of count lines at start; it may cover lines from low up to high.</summary>
	private static int BestShift(int[] ids, TextLines text, int start, int count, int low, int high)
	{
		var earliest = start;

		while (earliest - 1 >= low && ids[earliest - 1] == ids[earliest + count - 1])
		{
			earliest--;
		}

		var latest = start;

		while (latest + count < high && ids[latest] == ids[latest + count])
		{
			latest++;
		}

		if (earliest == latest)
		{
			return 0;
		}

		var best = -1;
		var best_score = default(Score);

		for (var shift = Math.Max(earliest, latest - kMaxSliding); shift <= latest; shift++)
		{
			var score = default(Score);
			AddSplit(Measure(text, shift + count), ref score);
			AddSplit(Measure(text, shift), ref score);

			if (best == -1 || Compare(score, best_score) <= 0)
			{
				best = shift;
				best_score = score;
			}
		}

		return best - start;
	}

	private struct Score
	{
		public int EffectiveIndent;
		public int Penalty;
	}

	private struct Split
	{
		public bool EndOfFile;
		public int Indent;
		public int PreBlank;
		public int PreIndent;
		public int PostBlank;
		public int PostIndent;
	}

	private static int Compare(Score first, Score second)
	{
		var indents = (first.EffectiveIndent > second.EffectiveIndent ? 1 : 0) - (first.EffectiveIndent < second.EffectiveIndent ? 1 : 0);
		return kIndentWeight * indents + (first.Penalty - second.Penalty);
	}

	/// <summary>The indent of a line, counting a tab to the next multiple of 8, or -1 for a blank one.</summary>
	private static int Indent(ReadOnlySpan<char> line)
	{
		var indent = 0;

		foreach (var c in line)
		{
			if (!char.IsWhiteSpace(c))
			{
				return indent;
			}

			if (c == ' ')
			{
				indent++;
			}
			else if (c == '\t')
			{
				indent += 8 - indent % 8;
			}

			if (indent >= kMaxIndent)
			{
				return kMaxIndent;
			}
		}

		return -1;
	}

	/// <summary>What surrounds a split just before line split.</summary>
	private static Split Measure(TextLines text, int split)
	{
		var measure = new Split();

		if (split >= text.Count)
		{
			measure.EndOfFile = true;
			measure.Indent = -1;
		}
		else
		{
			measure.Indent = Indent(text.Line(split));
		}

		measure.PreIndent = -1;

		for (var line = split - 1; line >= 0; line--)
		{
			measure.PreIndent = Indent(text.Line(line));

			if (measure.PreIndent != -1)
			{
				break;
			}

			measure.PreBlank++;

			if (measure.PreBlank == kMaxBlanks)
			{
				measure.PreIndent = 0;
				break;
			}
		}

		measure.PostIndent = -1;

		for (var line = split + 1; line < text.Count; line++)
		{
			measure.PostIndent = Indent(text.Line(line));

			if (measure.PostIndent != -1)
			{
				break;
			}

			measure.PostBlank++;

			if (measure.PostBlank == kMaxBlanks)
			{
				measure.PostIndent = 0;
				break;
			}
		}

		return measure;
	}

	private static void AddSplit(Split measure, ref Score score)
	{
		if (measure.PreIndent == -1 && measure.PreBlank == 0)
		{
			score.Penalty += kStartOfFilePenalty;
		}

		if (measure.EndOfFile)
		{
			score.Penalty += kEndOfFilePenalty;
		}

		var post_blank = measure.Indent == -1 ? 1 + measure.PostBlank : 0;
		var total_blank = measure.PreBlank + post_blank;
		score.Penalty += kTotalBlankWeight * total_blank;
		score.Penalty += kPostBlankWeight * post_blank;
		var indent = measure.Indent != -1 ? measure.Indent : measure.PostIndent;
		var any_blanks = total_blank != 0;
		score.EffectiveIndent += indent;

		if (indent == -1 || measure.PreIndent == -1)
		{
			return;
		}

		if (indent > measure.PreIndent)
		{
			score.Penalty += any_blanks ? kRelativeIndentWithBlankPenalty : kRelativeIndentPenalty;
		}
		else if (indent < measure.PreIndent)
		{
			if (measure.PostIndent != -1 && measure.PostIndent > indent)
			{
				score.Penalty += any_blanks ? kRelativeOutdentWithBlankPenalty : kRelativeOutdentPenalty;
			}
			else
			{
				score.Penalty += any_blanks ? kRelativeDedentWithBlankPenalty : kRelativeDedentPenalty;
			}
		}
	}
}
