namespace Loaf.Diff;

/// <summary>
/// Gives every distinct line or word a small number, so the diffs compare numbers. Lines that the whitespace and case
/// settings call equal get the same number.
/// </summary>
internal sealed class Interner
{
	private readonly Dictionary<string, int> mIds = new(StringComparer.Ordinal);
	private readonly Dictionary<string, int>.AlternateLookup<ReadOnlySpan<char>> mLookup;
	private readonly WhitespaceMode mWhitespace;
	private readonly bool mIgnoreCase;
	private char[] mBuffer = new char[256];

	public Interner(WhitespaceMode whitespace = WhitespaceMode.Exact, bool ignore_case = false)
	{
		mLookup = mIds.GetAlternateLookup<ReadOnlySpan<char>>();
		mWhitespace = whitespace;
		mIgnoreCase = ignore_case;
	}

	public Interner(DiffOptions options) : this(options.Whitespace, options.IgnoreCase)
	{
	}

	/// <summary>One more than the largest number given out.</summary>
	public int Count => mIds.Count;

	public int[] Lines(TextLines text)
	{
		var ids = new int[text.Count];

		for (var line = 0; line < ids.Length; line++)
		{
			ids[line] = Id(text.Line(line));
		}

		return ids;
	}

	public int Id(ReadOnlySpan<char> value)
	{
		var key = Normalize(value);

		if (mLookup.TryGetValue(key, out var id))
		{
			return id;
		}

		id = mIds.Count;
		mLookup.TryAdd(key, id);
		return id;
	}

	private ReadOnlySpan<char> Normalize(ReadOnlySpan<char> value)
	{
		if (mWhitespace == WhitespaceMode.Exact && !mIgnoreCase)
		{
			return value;
		}

		if (mBuffer.Length < value.Length)
		{
			mBuffer = new char[Math.Max(value.Length, mBuffer.Length * 2)];
		}

		var length = 0;

		if (mWhitespace is WhitespaceMode.IgnoreTrailing or WhitespaceMode.IgnoreChanges)
		{
			value = value.TrimEnd();
		}

		var in_space = false;

		foreach (var c in value)
		{
			if (char.IsWhiteSpace(c))
			{
				switch (mWhitespace)
				{
					case WhitespaceMode.IgnoreAll:
						continue;
					case WhitespaceMode.IgnoreChanges:
						if (!in_space)
						{
							mBuffer[length++] = ' ';
						}

						in_space = true;
						continue;
				}
			}

			in_space = false;
			mBuffer[length++] = mIgnoreCase ? char.ToLowerInvariant(c) : c;
		}

		return mBuffer.AsSpan(0, length);
	}
}
