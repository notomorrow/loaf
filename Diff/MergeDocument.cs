using System.Text;

namespace Loaf.Diff;

/// <summary>
/// How a chunk of the result stands, worked out from its text.
/// - Unresolved : a conflict still showing base, or its markers
/// - Base : base's lines, for a change undone or a conflict settled as base
/// - Yours, Theirs : that side's lines
/// - YoursThenTheirs, TheirsThenYours : both sides' lines, one after the other
/// - Words : the word merge
/// - Edited : anything else, written by hand
/// </summary>
public enum Resolution
{
	Unresolved,
	Base,
	Yours,
	Theirs,
	YoursThenTheirs,
	TheirsThenYours,
	Words,
	Edited,
}

/// <summary>What the three inputs are called, as conflict markers and the window show them.</summary>
public sealed record MergeLabels(string Base = "base", string Yours = "yours", string Theirs = "theirs");

/// <summary>
/// A merge result being resolved: the chunks, where each is in the result text, and how each stands. The result text
/// lives in an editor; it reports every edit to Changed, and asks TextFor for the text a choice puts in a chunk.
/// </summary>
public sealed class MergeDocument
{
	private static readonly Resolution[] sSameOrder = [Resolution.Base];
	private static readonly Resolution[] sYoursOrder = [Resolution.Yours, Resolution.Base];
	private static readonly Resolution[] sTheirsOrder = [Resolution.Theirs, Resolution.Base];

	/// <summary>The order a conflict's text is matched in: unresolved first, so base text there stays unresolved.</summary>
	private static readonly Resolution[] sConflictOrder =
	[
		Resolution.Unresolved, Resolution.Yours, Resolution.Theirs, Resolution.Words, Resolution.YoursThenTheirs,
		Resolution.TheirsThenYours, Resolution.Base,
	];

	private readonly Resolution[] mStates;
	private readonly bool[] mAccepted;

	/// <summary>Per chunk: it was edited by hand but still has conflict markers in it.</summary>
	private readonly bool[] mMarked;

	/// <summary>Per chunk: it is an open conflict with lines typed around it, its own lines as they were.</summary>
	private readonly bool[] mHeld;

	public MergeDocument(MergeResult merge, MergeLabels? labels = null, bool markers = false)
	{
		Merge = merge;
		Labels = labels ?? new MergeLabels();
		Markers = markers;
		mStates = new Resolution[merge.Chunks.Count];
		mAccepted = new bool[merge.Chunks.Count];
		mMarked = new bool[merge.Chunks.Count];
		mHeld = new bool[merge.Chunks.Count];
		var lengths = new int[merge.Chunks.Count];
		var text = new StringBuilder(merge.Yours.Text.Length + 256);

		for (var chunk = 0; chunk < merge.Chunks.Count; chunk++)
		{
			var state = InitialState(merge.Chunks[chunk]);
			var piece = TextFor(chunk, state);
			mStates[chunk] = state;
			lengths[chunk] = piece.Length;
			text.Append(piece);
		}

		InitialText = text.ToString();
		Tracker = new ChunkTracker(lengths);
	}

	public MergeResult Merge { get; }

	public MergeLabels Labels { get; }

	public IReadOnlyList<MergeChunk> Chunks => Merge.Chunks;

	public ChunkTracker Tracker { get; }

	/// <summary>The result text as the merge first fills it in.</summary>
	public string InitialText { get; }

	/// <summary>Whether an unresolved conflict shows as conflict markers, as the unified view has it, or as base.</summary>
	public bool Markers { get; private set; }

	public Resolution StateOf(int chunk) => mStates[chunk];

	/// <summary>Whether a person settled the chunk as it stands, though its text says otherwise.</summary>
	public bool IsAccepted(int chunk) => mAccepted[chunk];

	/// <summary>Whether nothing is left to decide: not an open conflict, and no conflict markers left behind. Changing a
	/// conflict's own lines by hand settles it; typing lines above or below them doesn't.</summary>
	public bool IsResolved(int chunk) => mAccepted[chunk] || !mMarked[chunk] && !mHeld[chunk] && (Chunks[chunk].Kind != ChunkKind.Conflict || mStates[chunk] != Resolution.Unresolved);

	/// <summary>Whether a chunk's text could be kept as it stands: a person has been at it and left no markers.</summary>
	public bool CanAccept(int chunk) => IsResolved(chunk) || mHeld[chunk] && !mMarked[chunk];

	/// <summary>Conflicts that still need a decision.</summary>
	public int Unresolved
	{
		get
		{
			var count = 0;

			for (var chunk = 0; chunk < mStates.Length; chunk++)
			{
				count += IsResolved(chunk) ? 0 : 1;
			}

			return count;
		}
	}

	/// <summary>Conflicts the word merge settled and no person has looked at since.</summary>
	public int WordMerged
	{
		get
		{
			var count = 0;

			for (var chunk = 0; chunk < mStates.Length; chunk++)
			{
				count += mStates[chunk] == Resolution.Words && !mAccepted[chunk] ? 1 : 0;
			}

			return count;
		}
	}

	public static Resolution InitialState(MergeChunk chunk) => chunk.Kind switch
	{
		ChunkKind.Same => Resolution.Base,
		ChunkKind.Yours or ChunkKind.Both => Resolution.Yours,
		ChunkKind.Theirs => Resolution.Theirs,
		_ => chunk.WordMerge is not null ? Resolution.Words : Resolution.Unresolved,
	};

	/// <summary>
	/// The text a resolution puts in a chunk, in the merge's line endings. Every chunk's text ends with a line break but
	/// the last one's, which ends as the merged file does.
	/// </summary>
	public string TextFor(int chunk, Resolution resolution)
	{
		var item = Chunks[chunk];
		var text = new StringBuilder();

		switch (resolution)
		{
			case Resolution.Unresolved:
				if (item.Kind != ChunkKind.Conflict)
				{
					goto case Resolution.Base;
				}

				if (Markers)
				{
					return Merge.Markers(item, Labels.Yours, Labels.Base, Labels.Theirs);
				}

				goto case Resolution.Base;
			case Resolution.Base:
				Merge.AppendLines(text, item, MergeSide.Base);
				break;
			case Resolution.Yours:
				Merge.AppendLines(text, item, MergeSide.Yours);
				break;
			case Resolution.Theirs:
				Merge.AppendLines(text, item, MergeSide.Theirs);
				break;
			case Resolution.YoursThenTheirs:
				Merge.AppendLines(text, item, MergeSide.Yours);
				Merge.AppendLines(text, item, MergeSide.Theirs);
				break;
			case Resolution.TheirsThenYours:
				Merge.AppendLines(text, item, MergeSide.Theirs);
				Merge.AppendLines(text, item, MergeSide.Yours);
				break;
			case Resolution.Words:
				Merge.Append(text, item.WordMerge ?? "");
				break;
			default:
				return "";
		}

		Merge.EndText(text, chunk < Chunks.Count - 1 || Merge.EndsWithNewline);
		return text.ToString();
	}

	/// <summary>
	/// Follows an edit of the result text, then looks again at each chunk it touched. Returns the touched chunks, or an
	/// empty range for none.
	/// </summary>
	/// <param name="read">Reads length characters of the result text, after the edit, from an offset.</param>
	public (int First, int Last) Changed(int offset, int removed, int inserted, Func<int, int, string> read)
	{
		var (first, last) = Tracker.Change(offset, removed, inserted, offset == 0 || EndsLine(read(offset - 1, 1)));

		for (var chunk = first; chunk <= last; chunk++)
		{
			Refresh(chunk, read);
		}

		return (first, last);
	}

	/// <summary>
	/// Settles a chunk with a resolution, and returns the edit that puts it in the result text, which the caller makes
	/// without reporting it to Changed. Lines typed above or below an open conflict stay: they join the chunks beside it.
	/// </summary>
	public (int Offset, int Removed, string Text) Put(int chunk, Resolution resolution, Func<int, int, string> read)
	{
		int before = 0, after = 0;

		if (mHeld[chunk] && OpenSpan(chunk, read) is { } span)
		{
			before = span.Start - Tracker.Start(chunk);
			after = Tracker.End(chunk) - span.End;

			if (before > 0 && chunk > 0)
			{
				Tracker.MoveStart(chunk, before);
				Refresh(chunk - 1, read);
				before = 0;
			}

			if (after > 0 && chunk < Tracker.Count - 1)
			{
				Tracker.MoveStart(chunk + 1, -after);
				Refresh(chunk + 1, read);
				after = 0;
			}
		}

		var text = TextFor(chunk, resolution);
		var offset = Tracker.Start(chunk) + before;
		var removed = Tracker.Length(chunk) - before - after;
		var has_more = before + after > 0;
		Tracker.SetLength(chunk, before + text.Length + after);
		mStates[chunk] = has_more ? Resolution.Edited : resolution;
		mHeld[chunk] = has_more && resolution == Resolution.Unresolved;
		mAccepted[chunk] = false;
		mMarked[chunk] = false;
		return (offset, removed, text);
	}

	/// <summary>Where an open conflict's own lines are in the result text, as base or between markers, or null when the
	/// chunk isn't open or they were changed by hand.</summary>
	public TextSpan? OpenSpan(int chunk, Func<int, int, string> read)
	{
		if (IsResolved(chunk) || Chunks[chunk].Kind != ChunkKind.Conflict)
		{
			return null;
		}

		var at = FindOpen(chunk, read(Tracker.Start(chunk), Tracker.Length(chunk)));
		return at < 0 ? null : new TextSpan(Tracker.Start(chunk) + at, TextFor(chunk, Resolution.Unresolved).Length);
	}

	/// <summary>Where a chunk's unresolved text is in its current text, as whole lines, or -1.</summary>
	private int FindOpen(int chunk, string current)
	{
		var open = TextFor(chunk, Resolution.Unresolved);

		if (open.Length == 0)
		{
			return current.Length == 0 || EndsLine(current) ? current.Length : 0;
		}

		for (var at = current.IndexOf(open, StringComparison.Ordinal); at >= 0; at = current.IndexOf(open, at + 1, StringComparison.Ordinal))
		{
			if ((at == 0 || EndsLine(current.AsSpan(0, at))) && (EndsLine(open) || at + open.Length == current.Length))
			{
				return at;
			}
		}

		return -1;
	}

	private static bool EndsLine(ReadOnlySpan<char> text) => text.Length > 0 && text[^1] is '\n' or '\r';

	/// <summary>How the merge stands in a run of chunks, to put back when an edit is undone.</summary>
	public sealed record Snapshot(int First, int[] Lengths, Resolution[] States, bool[] Accepted, bool[] Marked, bool[] Held, bool Markers)
	{
		/// <summary>Only the chunks from first to last, which is all that one edit changes.</summary>
		public Snapshot Slice(int first, int last)
		{
			var range = (first - First)..(last - First + 1);
			return new Snapshot(first, Lengths[range], States[range], Accepted[range], Marked[range], Held[range], Markers);
		}
	}

	public Snapshot Save() =>
		new(0, [.. Enumerable.Range(0, Tracker.Count).Select(Tracker.Length)], [.. mStates], [.. mAccepted], [.. mMarked], [.. mHeld], Markers);

	public void Restore(Snapshot snapshot)
	{
		for (var index = 0; index < snapshot.Lengths.Length; index++)
		{
			Tracker.SetLength(snapshot.First + index, snapshot.Lengths[index]);
		}

		Markers = snapshot.Markers;
		snapshot.States.CopyTo(mStates, snapshot.First);
		snapshot.Accepted.CopyTo(mAccepted, snapshot.First);
		snapshot.Marked.CopyTo(mMarked, snapshot.First);
		snapshot.Held.CopyTo(mHeld, snapshot.First);
	}

	/// <summary>Marks a chunk settled as it stands, or not.</summary>
	public void Accept(int chunk, bool accepted = true) => mAccepted[chunk] = accepted;

	/// <summary>Switches between showing open conflicts as markers and as base.</summary>
	/// <param name="replace">Makes an edit of the result text, at an offset, of a length, with a text, without reporting
	/// it to Changed.</param>
	public void SetMarkers(bool markers, Func<int, int, string> read, Action<int, int, string> replace)
	{
		if (Markers == markers)
		{
			return;
		}

		for (var chunk = 0; chunk < mStates.Length; chunk++)
		{
			Markers = !markers;

			if (OpenSpan(chunk, read) is not { } span)
			{
				continue;
			}

			Markers = markers;
			var text = TextFor(chunk, Resolution.Unresolved);
			replace(span.Start, span.Length, text);
			Tracker.SetLength(chunk, Tracker.Length(chunk) - span.Length + text.Length);
			mMarked[chunk] = mHeld[chunk] && markers;
		}

		Markers = markers;
	}

	/// <summary>Works out how a chunk stands from its text.</summary>
	public void Refresh(int chunk, Func<int, int, string> read)
	{
		var current = read(Tracker.Start(chunk), Tracker.Length(chunk));
		var state = Infer(chunk, current);
		var was_open = !IsResolved(chunk);
		mMarked[chunk] = state == Resolution.Edited && HasMarkers(current);
		mHeld[chunk] = state == Resolution.Edited && was_open && Chunks[chunk].Kind == ChunkKind.Conflict && FindOpen(chunk, current) >= 0;

		if (state != mStates[chunk])
		{
			mStates[chunk] = state;
			mAccepted[chunk] = false;
		}
	}

	/// <summary>Whether text has a line that opens a conflict and one that closes it.</summary>
	public static bool HasMarkers(string text)
	{
		var opened = false;

		for (var start = 0; start < text.Length;)
		{
			opened |= string.CompareOrdinal(text, start, "<<<<<<< ", 0, 8) == 0;

			if (string.CompareOrdinal(text, start, ">>>>>>> ", 0, 8) == 0)
			{
				return opened;
			}

			var end = text.IndexOf('\n', start);
			start = end < 0 ? text.Length : end + 1;
		}

		return false;
	}

	private Resolution Infer(int chunk, ReadOnlySpan<char> current)
	{
		var item = Chunks[chunk];
		var order = item.Kind switch
		{
			ChunkKind.Same => sSameOrder,
			ChunkKind.Yours or ChunkKind.Both => sYoursOrder,
			ChunkKind.Theirs => sTheirsOrder,
			_ => sConflictOrder,
		};

		foreach (var resolution in order)
		{
			if (resolution == Resolution.Words && item.WordMerge is null)
			{
				continue;
			}

			if (current.SequenceEqual(TextFor(chunk, resolution)))
			{
				return resolution;
			}
		}

		return Resolution.Edited;
	}
}
