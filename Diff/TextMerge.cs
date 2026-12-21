using System.Text;

namespace Loaf.Diff;

/// <summary>
/// What one block of a three-way merge is.
/// - Same : neither side changed these base lines
/// - Yours : only yours changed them
/// - Theirs : only theirs changed them
/// - Both : both sides made the same change
/// - Conflict : both sides changed them differently
/// </summary>
public enum ChunkKind
{
	Same,
	Yours,
	Theirs,
	Both,
	Conflict,
}

/// <summary>The three inputs of a merge.</summary>
public enum MergeSide
{
	Base,
	Yours,
	Theirs,
}

/// <summary>Words of a word merge that one side changed: where they are in the merged lines, and whose they are.</summary>
public readonly record struct WordOrigin(TextSpan Span, MergeSide Side);

/// <summary>One block of a three-way merge, as line ranges in base, yours and theirs.</summary>
public sealed class MergeChunk
{
	public ChunkKind Kind { get; init; }

	public int BaseStart { get; init; }

	public int BaseCount { get; init; }

	public int YoursStart { get; init; }

	public int YoursCount { get; init; }

	public int TheirsStart { get; init; }

	public int TheirsCount { get; init; }

	/// <summary>
	/// For a conflict whose two sides changed different words of the lines, the lines with both changes, in the
	/// merge's line endings; null when the words overlap too.
	/// </summary>
	public string? WordMerge { get; init; }

	/// <summary>Which words of WordMerge came from which side.</summary>
	public IReadOnlyList<WordOrigin> WordOrigins { get; init; } = [];

	public bool IsChange => Kind != ChunkKind.Same;

	public int StartIn(MergeSide side) => side switch
	{
		MergeSide.Base => BaseStart,
		MergeSide.Yours => YoursStart,
		_ => TheirsStart,
	};

	public int CountIn(MergeSide side) => side switch
	{
		MergeSide.Base => BaseCount,
		MergeSide.Yours => YoursCount,
		_ => TheirsCount,
	};

	/// <summary>Whether this side's lines differ from base here.</summary>
	public bool Changes(MergeSide side) => side switch
	{
		MergeSide.Yours => Kind is ChunkKind.Yours or ChunkKind.Both or ChunkKind.Conflict,
		MergeSide.Theirs => Kind is ChunkKind.Theirs or ChunkKind.Both or ChunkKind.Conflict,
		_ => false,
	};
}

/// <summary>How a three-way merge resolves what it can.</summary>
public sealed record MergeOptions
{
	public static readonly MergeOptions Default = new();

	public DiffAlgorithm Algorithm { get; init; } = DiffAlgorithm.Histogram;

	public bool IndentHeuristic { get; init; } = true;

	/// <summary>Takes lines both sides gave a conflict at its start or end out of it, as git's zdiff3 does.</summary>
	public bool TrimConflicts { get; init; } = true;

	/// <summary>Merges a conflict word by word when the two sides changed different words of the same lines.</summary>
	public bool MergeWords { get; init; } = true;
}

/// <summary>The result of a three-way merge: every block of the base, in order, and what each side did to it.</summary>
public sealed class MergeResult
{
	internal MergeResult(TextLines @base, TextLines yours, TextLines theirs, List<MergeChunk> chunks, string new_line)
	{
		// Each file's say on how the last line ends; an empty one has none.
		bool? base_ends = @base.Count == 0 ? null : @base.EndsWithNewline;
		bool? yours_ends = yours.Count == 0 ? null : yours.EndsWithNewline;
		bool? theirs_ends = theirs.Count == 0 ? null : theirs.EndsWithNewline;
		EndsWithNewline = yours_ends is null || yours_ends == base_ends ? theirs_ends ?? yours_ends ?? true : yours_ends.Value;
		Base = @base;
		Yours = yours;
		Theirs = theirs;
		Chunks = chunks;
		NewLine = new_line;
	}

	public TextLines Base { get; }

	public TextLines Yours { get; }

	public TextLines Theirs { get; }

	public IReadOnlyList<MergeChunk> Chunks { get; }

	/// <summary>The line ending lines from base and theirs are written with: yours', or theirs' when only theirs changed
	/// the whole file's endings or yours has none. Yours' own lines keep the endings they have.</summary>
	public string NewLine { get; }

	/// <summary>Whether the merged text ends with a line break, merged three ways as the lines are.</summary>
	public bool EndsWithNewline { get; }

	/// <summary>Whether yours' lines are written with new endings too, since theirs changed the whole file's.</summary>
	private bool ConvertsYours => Yours.HasLineBreaks && Yours.NewLine != NewLine;

	/// <summary>Conflicts that need a person: the word merge couldn't settle them.</summary>
	public int HardConflicts => Chunks.Count(chunk => chunk.Kind == ChunkKind.Conflict && chunk.WordMerge is null);

	/// <summary>Conflicts the word merge settled.</summary>
	public int WordMerged => Chunks.Count(chunk => chunk.Kind == ChunkKind.Conflict && chunk.WordMerge is not null);

	public TextLines Text(MergeSide side) => side switch
	{
		MergeSide.Base => Base,
		MergeSide.Yours => Yours,
		_ => Theirs,
	};

	/// <summary>A chunk's lines on one side, as they are in that text.</summary>
	public string Lines(MergeChunk chunk, MergeSide side) => Text(side).SliceString(chunk.StartIn(side), chunk.CountIn(side));

	/// <summary>
	/// The merged text: every change taken, word merges applied, and conflicts left between markers, yours first.
	/// </summary>
	public string ToText(string yours_label = "yours", string base_label = "base", string theirs_label = "theirs", bool show_base = true)
	{
		var text = new StringBuilder(Math.Max(Yours.Text.Length, Theirs.Text.Length) + 256);

		foreach (var chunk in Chunks)
		{
			switch (chunk.Kind)
			{
				case ChunkKind.Same:
				case ChunkKind.Yours:
				case ChunkKind.Both:
					AppendLines(text, chunk, MergeSide.Yours);
					break;
				case ChunkKind.Theirs:
					AppendLines(text, chunk, MergeSide.Theirs);
					break;
				default:
					Append(text, chunk.WordMerge ?? Markers(chunk, yours_label, base_label, theirs_label, show_base));
					break;
			}
		}

		if (Chunks.Count == 0 || Chunks[^1] is not { Kind: ChunkKind.Conflict, WordMerge: null })
		{
			EndText(text, EndsWithNewline);
		}

		return text.ToString();
	}

	/// <summary>Ends text with a line break, or without one.</summary>
	internal void EndText(StringBuilder text, bool with_break)
	{
		if (text.Length == 0 || (text[^1] is '\n' or '\r') == with_break)
		{
			return;
		}

		if (with_break)
		{
			text.Append(NewLine);
		}
		else
		{
			text.Length -= text.Length > 1 && text[^1] == '\n' && text[^2] == '\r' ? 2 : 1;
		}
	}

	/// <summary>Appends a chunk's lines from a side. Lines nobody changed come from yours, whose file this becomes, so
	/// that they keep their endings.</summary>
	internal void AppendLines(StringBuilder text, MergeChunk chunk, MergeSide side)
	{
		if (chunk.Kind == ChunkKind.Same)
		{
			side = MergeSide.Yours;
		}

		var piece = Lines(chunk, side);

		if (side != MergeSide.Yours || ConvertsYours)
		{
			Append(text, piece);
			return;
		}

		if (piece.Length > 0)
		{
			EndText(text, with_break: true);
			text.Append(piece);
		}
	}

	/// <summary>A conflict between "&lt;&lt;&lt;&lt;&lt;&lt;&lt;" and "&gt;&gt;&gt;&gt;&gt;&gt;&gt;" lines, in the merge's line endings.</summary>
	public string Markers(MergeChunk chunk, string yours_label = "yours", string base_label = "base", string theirs_label = "theirs", bool show_base = true)
	{
		var text = new StringBuilder();
		text.Append("<<<<<<< ").Append(yours_label).Append(NewLine);
		Append(text, Lines(chunk, MergeSide.Yours), close: true);

		if (show_base)
		{
			text.Append("||||||| ").Append(base_label).Append(NewLine);
			Append(text, Lines(chunk, MergeSide.Base), close: true);
		}

		text.Append("=======").Append(NewLine);
		Append(text, Lines(chunk, MergeSide.Theirs), close: true);
		text.Append(">>>>>>> ").Append(theirs_label).Append(NewLine);
		return text.ToString();
	}

	/// <summary>
	/// Appends lines in the merge's line endings. A piece that ends without a line break gets one when more follows,
	/// and with close, always.
	/// </summary>
	public void Append(StringBuilder text, string piece, bool close = false)
	{
		if (piece.Length == 0)
		{
			return;
		}

		if (text.Length > 0 && text[^1] is not '\n' and not '\r')
		{
			text.Append(NewLine);
		}

		TextMerge.AppendWithEndings(text, piece, NewLine);

		if (close && text[^1] is not '\n' and not '\r')
		{
			text.Append(NewLine);
		}
	}
}

/// <summary>
/// Loaf's three-way merge. Both sides are diffed against base with the histogram diff, and every block takes the side
/// that changed it. Two changes that only touch, with no base line in common, both go in, as Crumb's MergeText does;
/// two inserts at one place conflict unless they are the same, and so do two that touch and add the same line, which
/// would otherwise go in twice. A conflict then loses the lines both sides agree on at
/// its edges, and if what is left changed different words on each side, those words merge too, the way a person would.
/// </summary>
public static class TextMerge
{
	public static MergeResult Merge(string @base, string yours, string theirs, MergeOptions? options = null) =>
		Merge(new TextLines(@base), new TextLines(yours), new TextLines(theirs), options);

	public static MergeResult Merge(TextLines @base, TextLines yours, TextLines theirs, MergeOptions? options = null)
	{
		options ??= MergeOptions.Default;
		var converted = @base.HasLineBreaks && yours.HasLineBreaks && theirs.HasLineBreaks && !theirs.HasMixedBreaks
			&& yours.NewLine == @base.NewLine && theirs.NewLine != @base.NewLine;
		var new_line = yours.HasLineBreaks && !converted ? yours.NewLine : theirs.HasLineBreaks ? theirs.NewLine : @base.NewLine;
		var interner = new Interner();
		var base_ids = interner.Lines(@base);
		var yours_ids = interner.Lines(yours);
		var theirs_ids = interner.Lines(theirs);
		var yours_edits = SequenceDiff.Diff(base_ids, yours_ids, interner.Count, options.Algorithm);
		var theirs_edits = SequenceDiff.Diff(base_ids, theirs_ids, interner.Count, options.Algorithm);

		if (options.IndentHeuristic)
		{
			IndentHeuristic.Apply(yours_edits, base_ids, yours_ids, @base, yours);
			IndentHeuristic.Apply(theirs_edits, base_ids, theirs_ids, @base, theirs);
		}

		var blocks = Merge3.Blocks(yours_edits, theirs_edits, base_ids.Length, strict: false,
			(ys, yc, ts, tc) => yours_ids.AsSpan(ys, yc).SequenceEqual(theirs_ids.AsSpan(ts, tc)));
		blocks = JoinRepeats(blocks, base_ids, yours_ids, theirs_ids, yours);
		var chunks = new List<MergeChunk>(blocks.Count);

		foreach (var block in blocks)
		{
			if (block.Kind != ChunkKind.Conflict)
			{
				chunks.Add(block);
				continue;
			}

			var core = block;

			if (options.TrimConflicts)
			{
				var head = 0;

				while (head < core.YoursCount && head < core.TheirsCount && yours_ids[core.YoursStart + head] == theirs_ids[core.TheirsStart + head])
				{
					head++;
				}

				var tail = 0;

				while (tail < core.YoursCount - head && tail < core.TheirsCount - head
					&& yours_ids[core.YoursStart + core.YoursCount - 1 - tail] == theirs_ids[core.TheirsStart + core.TheirsCount - 1 - tail])
				{
					tail++;
				}

				if (head > 0)
				{
					chunks.Add(new MergeChunk
					{
						Kind = ChunkKind.Both,
						BaseStart = core.BaseStart,
						YoursStart = core.YoursStart,
						YoursCount = head,
						TheirsStart = core.TheirsStart,
						TheirsCount = head,
					});
				}

				core = new MergeChunk
				{
					Kind = ChunkKind.Conflict,
					BaseStart = core.BaseStart,
					BaseCount = core.BaseCount,
					YoursStart = core.YoursStart + head,
					YoursCount = core.YoursCount - head - tail,
					TheirsStart = core.TheirsStart + head,
					TheirsCount = core.TheirsCount - head - tail,
				};

				if (tail > 0)
				{
					AddConflict(chunks, core, @base, yours, theirs, new_line, options);
					chunks.Add(new MergeChunk
					{
						Kind = ChunkKind.Both,
						BaseStart = core.BaseStart + core.BaseCount,
						YoursStart = core.YoursStart + core.YoursCount,
						YoursCount = tail,
						TheirsStart = core.TheirsStart + core.TheirsCount,
						TheirsCount = tail,
					});
					continue;
				}
			}

			AddConflict(chunks, core, @base, yours, theirs, new_line, options);
		}

		return new MergeResult(@base, yours, theirs, chunks, new_line);
	}

	/// <summary>
	/// Joins changes of the two sides that touch and add the same line. Yours putting a line above one that theirs
	/// replaced with that line and another is one change made twice, not two.
	/// </summary>
	private static List<MergeChunk> JoinRepeats(List<MergeChunk> blocks, int[] base_ids, int[] yours_ids, int[] theirs_ids, TextLines yours)
	{
		var joined = new List<MergeChunk>(blocks.Count);

		HashSet<int> Added(MergeChunk block, MergeSide side)
		{
			if (!block.Changes(side))
			{
				return [];
			}

			var left = new List<int>(base_ids.AsSpan(block.BaseStart, block.BaseCount).ToArray());
			var ids = side == MergeSide.Yours ? yours_ids : theirs_ids;
			return [.. ids.AsSpan(block.StartIn(side), block.CountIn(side)).ToArray().Where(id => !left.Remove(id))];
		}

		bool Repeats(MergeChunk first, MergeChunk second)
		{
			if (!first.IsChange || !second.IsChange || first.Kind == ChunkKind.Both || second.Kind == ChunkKind.Both
				|| first.Kind == second.Kind && first.Kind != ChunkKind.Conflict)
			{
				return false;
			}

			var shared = Added(first, MergeSide.Yours);
			shared.IntersectWith(Added(second, MergeSide.Theirs));
			var other = Added(second, MergeSide.Yours);
			other.IntersectWith(Added(first, MergeSide.Theirs));
			shared.UnionWith(other);

			// Blank lines are the same everywhere and say nothing.
			return shared.Count > 0 && Enumerable.Range(first.YoursStart, first.YoursCount + second.YoursCount)
				.Any(line => shared.Contains(yours_ids[line]) && !yours.Line(line).IsWhiteSpace());
		}

		foreach (var block in blocks)
		{
			if (joined.Count == 0 || !Repeats(joined[^1], block))
			{
				joined.Add(block);
				continue;
			}

			var first = joined[^1];
			var yours_count = first.YoursCount + block.YoursCount;
			var theirs_count = first.TheirsCount + block.TheirsCount;
			joined[^1] = new MergeChunk
			{
				Kind = yours_ids.AsSpan(first.YoursStart, yours_count).SequenceEqual(theirs_ids.AsSpan(first.TheirsStart, theirs_count)) ? ChunkKind.Both : ChunkKind.Conflict,
				BaseStart = first.BaseStart,
				BaseCount = first.BaseCount + block.BaseCount,
				YoursStart = first.YoursStart,
				YoursCount = yours_count,
				TheirsStart = first.TheirsStart,
				TheirsCount = theirs_count,
			};
		}

		return joined;
	}

	/// <summary>Adds a conflict, with its word merge when there is one. With the lines both sides agree on taken out, what
	/// is left can turn out to be one side's change alone.</summary>
	private static void AddConflict(List<MergeChunk> chunks, MergeChunk core, TextLines @base, TextLines yours, TextLines theirs, string new_line, MergeOptions options)
	{
		var left_alone = core.BaseCount == 0 ? MergeSide.Base
			: SameLines(@base, core.BaseStart, core.BaseCount, yours, core.YoursStart, core.YoursCount) ? MergeSide.Yours
			: SameLines(@base, core.BaseStart, core.BaseCount, theirs, core.TheirsStart, core.TheirsCount) ? MergeSide.Theirs
			: MergeSide.Base;

		if (left_alone != MergeSide.Base)
		{
			chunks.Add(new MergeChunk
			{
				Kind = left_alone == MergeSide.Yours ? ChunkKind.Theirs : ChunkKind.Yours,
				BaseStart = core.BaseStart,
				BaseCount = core.BaseCount,
				YoursStart = core.YoursStart,
				YoursCount = core.YoursCount,
				TheirsStart = core.TheirsStart,
				TheirsCount = core.TheirsCount,
			});
			return;
		}

		var origins = new List<WordOrigin>();
		var word_merge = options.MergeWords
			? MergeWords(@base.Slice(core.BaseStart, core.BaseCount), yours.Slice(core.YoursStart, core.YoursCount), theirs.Slice(core.TheirsStart, core.TheirsCount), new_line, origins)
			: null;
		chunks.Add(new MergeChunk
		{
			Kind = ChunkKind.Conflict,
			BaseStart = core.BaseStart,
			BaseCount = core.BaseCount,
			YoursStart = core.YoursStart,
			YoursCount = core.YoursCount,
			TheirsStart = core.TheirsStart,
			TheirsCount = core.TheirsCount,
			WordMerge = word_merge,
			WordOrigins = origins,
		});
	}

	/// <summary>Whether two runs of lines are the same, whatever ends them.</summary>
	private static bool SameLines(TextLines first, int first_start, int first_count, TextLines second, int second_start, int second_count)
	{
		if (first_count != second_count)
		{
			return false;
		}

		for (var line = 0; line < first_count; line++)
		{
			if (!first.Line(first_start + line).SequenceEqual(second.Line(second_start + line)))
			{
				return false;
			}
		}

		return true;
	}

	/// <summary>
	/// Merges three versions of a block word by word, or returns null when the two sides' changes overlap or even touch.
	/// Touching words are left to a person: "count + 1" and "count2" from "count" could mean anything.
	/// </summary>
	internal static string? MergeWords(ReadOnlySpan<char> @base, ReadOnlySpan<char> yours, ReadOnlySpan<char> theirs, string new_line, List<WordOrigin> origins)
	{
		if (yours.Length + theirs.Length + @base.Length > 256 * 1024)
		{
			return null;
		}

		var interner = new Interner();
		var base_words = WordDiff.Tokenize(@base, interner, normalize_breaks: true);
		var yours_words = WordDiff.Tokenize(yours, interner, normalize_breaks: true);
		var theirs_words = WordDiff.Tokenize(theirs, interner, normalize_breaks: true);
		var yours_edits = SequenceDiff.Diff(base_words.Ids, yours_words.Ids, interner.Count, DiffAlgorithm.Myers);
		var theirs_edits = SequenceDiff.Diff(base_words.Ids, theirs_words.Ids, interner.Count, DiffAlgorithm.Myers);
		WordDiff.Slide(yours_edits, base_words, yours_words, interner);
		WordDiff.Slide(theirs_edits, base_words, theirs_words, interner);
		var blocks = Merge3.Blocks(yours_edits, theirs_edits, base_words.Count, strict: true,
			(ys, yc, ts, tc) => yours_words.Ids.AsSpan(ys, yc).SequenceEqual(theirs_words.Ids.AsSpan(ts, tc)));

		if (blocks.Any(block => block.Kind == ChunkKind.Conflict))
		{
			return null;
		}

		// Both sides must have changed something here, or the line merge wouldn't have called it a conflict; a word
		// merge that drops either side's change would be wrong.
		if (!blocks.Any(block => block.Kind is ChunkKind.Yours or ChunkKind.Both) || !blocks.Any(block => block.Kind is ChunkKind.Theirs or ChunkKind.Both))
		{
			return null;
		}

		var text = new StringBuilder(Math.Max(yours.Length, theirs.Length) + 16);

		foreach (var block in blocks)
		{
			var start = text.Length;

			switch (block.Kind)
			{
				case ChunkKind.Same:
					AppendWords(text, @base, base_words, block.BaseStart, block.BaseCount, new_line);
					break;
				case ChunkKind.Theirs:
					AppendWords(text, theirs, theirs_words, block.TheirsStart, block.TheirsCount, new_line);
					break;
				default:
					AppendWords(text, yours, yours_words, block.YoursStart, block.YoursCount, new_line);
					break;
			}

			if (block.Kind is ChunkKind.Yours or ChunkKind.Theirs && text.Length > start)
			{
				origins.Add(new WordOrigin(new TextSpan(start, text.Length - start), block.Kind == ChunkKind.Yours ? MergeSide.Yours : MergeSide.Theirs));
			}
		}

		return text.ToString();
	}

	private static void AppendWords(StringBuilder text, ReadOnlySpan<char> source, WordDiff.Words words, int start, int count, string new_line)
	{
		if (count > 0)
		{
			AppendWithEndings(text, source[words.Starts[start]..words.Starts[start + count]], new_line);
		}
	}

	/// <summary>Appends text with every line break written as new_line.</summary>
	public static void AppendWithEndings(StringBuilder text, ReadOnlySpan<char> piece, string new_line)
	{
		var start = 0;

		for (var index = 0; index < piece.Length; index++)
		{
			var c = piece[index];

			if (c is not '\r' and not '\n')
			{
				continue;
			}

			text.Append(piece[start..index]).Append(new_line);

			if (c == '\r' && index + 1 < piece.Length && piece[index + 1] == '\n')
			{
				index++;
			}

			start = index + 1;
		}

		text.Append(piece[start..]);
	}
}

/// <summary>Lines up two edit lists against the same base and sorts every stretch of base into a chunk.</summary>
internal static class Merge3
{
	/// <param name="strict">Whether changes that only touch conflict too, as the word merge wants.</param>
	/// <param name="same">Whether yours' items from ys, yc long, equal theirs' from ts, tc long.</param>
	public static List<MergeChunk> Blocks(List<Edit> yours, List<Edit> theirs, int base_count, bool strict, Func<int, int, int, int, bool> same)
	{
		var items = new List<(bool Yours, Edit Edit)>(yours.Count + theirs.Count);
		items.AddRange(yours.Select(edit => (true, edit)));
		items.AddRange(theirs.Select(edit => (false, edit)));

		// By base position; an insert sorts before a change at the same line, since it goes before that line.
		items.Sort((first, second) =>
			first.Edit.AStart != second.Edit.AStart
				? first.Edit.AStart.CompareTo(second.Edit.AStart)
				: (first.Edit.ACount > 0).CompareTo(second.Edit.ACount > 0));

		var chunks = new List<MergeChunk>(items.Count * 2 + 1);
		int base_position = 0, yours_shift = 0, theirs_shift = 0;
		var index = 0;

		while (index < items.Count)
		{
			var start = items[index].Edit.AStart;
			var end = items[index].Edit.AEnd;
			var last = index + 1;

			while (last < items.Count && Interacts(start, end, items[last].Edit, strict))
			{
				end = Math.Max(end, items[last].Edit.AEnd);
				last++;
			}

			if (start > base_position)
			{
				chunks.Add(SameChunk(base_position, start - base_position, yours_shift, theirs_shift));
			}

			int yours_delta = 0, theirs_delta = 0;
			bool has_yours = false, has_theirs = false;

			for (var item = index; item < last; item++)
			{
				var edit = items[item].Edit;

				if (items[item].Yours)
				{
					has_yours = true;
					yours_delta += edit.BCount - edit.ACount;
				}
				else
				{
					has_theirs = true;
					theirs_delta += edit.BCount - edit.ACount;
				}
			}

			var yours_start = start + yours_shift;
			var theirs_start = start + theirs_shift;
			var yours_count = end - start + yours_delta;
			var theirs_count = end - start + theirs_delta;
			var kind = has_yours && has_theirs
				? same(yours_start, yours_count, theirs_start, theirs_count) ? ChunkKind.Both : ChunkKind.Conflict
				: has_yours ? ChunkKind.Yours : ChunkKind.Theirs;

			chunks.Add(new MergeChunk
			{
				Kind = kind,
				BaseStart = start,
				BaseCount = end - start,
				YoursStart = yours_start,
				YoursCount = yours_count,
				TheirsStart = theirs_start,
				TheirsCount = theirs_count,
			});

			yours_shift += yours_delta;
			theirs_shift += theirs_delta;
			base_position = end;
			index = last;
		}

		if (base_position < base_count)
		{
			chunks.Add(SameChunk(base_position, base_count - base_position, yours_shift, theirs_shift));
		}

		return chunks;
	}

	private static MergeChunk SameChunk(int start, int count, int yours_shift, int theirs_shift) => new()
	{
		Kind = ChunkKind.Same,
		BaseStart = start,
		BaseCount = count,
		YoursStart = start + yours_shift,
		YoursCount = count,
		TheirsStart = start + theirs_shift,
		TheirsCount = count,
	};

	/// <summary>Whether a change belongs with the group of changes covering base from start to end.</summary>
	private static bool Interacts(int start, int end, Edit edit, bool strict)
	{
		if (strict)
		{
			return edit.AStart <= end;
		}

		if (start == end)
		{
			// The group is an insert: only another insert at the same place meets it.
			return edit.ACount == 0 && edit.AStart == start;
		}

		if (edit.ACount == 0)
		{
			// An insert meets a change only strictly inside it.
			return edit.AStart > start && edit.AStart < end;
		}

		return edit.AStart < end;
	}
}
