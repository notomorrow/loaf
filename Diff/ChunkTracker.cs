namespace Loaf.Diff;

/// <summary>
/// Keeps track of where each chunk of a merge result is while the result is edited. The chunks cover the text end to
/// end, in order, and any may be empty. Typing at the edge of two chunks goes to the one that starts there, since
/// chunks are whole lines and that is the line being typed on, unless the edge is in the middle of a line, which is then
/// the end of the one before. An empty chunk takes text only when it is the last.
/// </summary>
public sealed class ChunkTracker
{
	/// <summary>Where each chunk starts, and one more entry for the text's length.</summary>
	private readonly int[] mStarts;

	public ChunkTracker(IReadOnlyList<int> lengths)
	{
		mStarts = new int[lengths.Count + 1];

		for (var index = 0; index < lengths.Count; index++)
		{
			mStarts[index + 1] = mStarts[index] + lengths[index];
		}
	}

	public int Count => mStarts.Length - 1;

	public int TextLength => mStarts[^1];

	public int Start(int chunk) => mStarts[chunk];

	public int End(int chunk) => mStarts[chunk + 1];

	public int Length(int chunk) => mStarts[chunk + 1] - mStarts[chunk];

	/// <summary>The chunk offset is in, the first non-empty one starting there at an edge, and the last at the end.</summary>
	public int ChunkAt(int offset)
	{
		for (var chunk = 0; chunk < Count; chunk++)
		{
			if (offset < mStarts[chunk + 1])
			{
				return chunk;
			}
		}

		return Count - 1;
	}

	/// <summary>
	/// Follows an edit of the text: removed characters at offset replaced by inserted ones. Returns the first and last
	/// chunk the edit touched, whose text the caller should look at again.
	/// </summary>
	/// <param name="at_line_start">Whether offset is where a line starts.</param>
	public (int First, int Last) Change(int offset, int removed, int inserted, bool at_line_start = true)
	{
		if (Count == 0)
		{
			return (0, -1);
		}

		var delta = inserted - removed;
		var first = ChunkAt(offset);
		var last = removed == 0 ? first : ChunkAt(offset + removed - 1);

		if (removed == 0 && !at_line_start)
		{
			while (first > 0 && mStarts[first] == offset)
			{
				first--;
			}

			last = first;
		}

		// The chunks the edit removed text from, after the first, start where the inserted text ends.
		for (var chunk = first + 1; chunk <= last; chunk++)
		{
			mStarts[chunk] = offset + inserted;
		}

		for (var chunk = last + 1; chunk <= Count; chunk++)
		{
			mStarts[chunk] += delta;
		}

		return (first, last);
	}

	/// <summary>Moves where a chunk starts by delta characters, which the chunk before it gives or takes.</summary>
	public void MoveStart(int chunk, int delta) => mStarts[chunk] += delta;

	/// <summary>Sets a chunk's length after its text was replaced whole, moving the chunks after it.</summary>
	public void SetLength(int chunk, int length)
	{
		var delta = length - Length(chunk);

		for (var index = chunk + 1; index <= Count; index++)
		{
			mStarts[index] += delta;
		}
	}
}
