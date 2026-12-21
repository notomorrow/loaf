namespace Loaf.Diff;

/// <summary>
/// A text cut into lines. A line ends at \r\n, \n or \r, as editors end them, and keeps its ending, so slices put back
/// together give the text back exactly. Only the last line can be without an ending.
/// </summary>
public sealed class TextLines
{
	public static readonly TextLines Empty = new("");

	/// <summary>Where each line starts, and one more entry for the text's length.</summary>
	private readonly int[] mStarts;

	public TextLines(string text)
	{
		Text = text;
		var starts = new List<int>(text.Length / 40 + 2) { 0 };
		int crlf = 0, lf = 0, cr = 0;

		for (var index = 0; index < text.Length; index++)
		{
			var c = text[index];

			if (c == '\n')
			{
				lf++;
				starts.Add(index + 1);
			}
			else if (c == '\r')
			{
				if (index + 1 < text.Length && text[index + 1] == '\n')
				{
					index++;
					crlf++;
				}
				else
				{
					cr++;
				}

				starts.Add(index + 1);
			}
		}

		if (starts[^1] != text.Length)
		{
			starts.Add(text.Length);
		}

		mStarts = [.. starts];
		HasLineBreaks = crlf + lf + cr > 0;
		HasMixedBreaks = Math.Max(crlf, Math.Max(lf, cr)) != crlf + lf + cr;
		NewLine = crlf >= lf && crlf >= cr && crlf > 0 ? "\r\n" : cr > lf ? "\r" : "\n";
	}

	public string Text { get; }

	public int Count => mStarts.Length - 1;

	/// <summary>The ending most of the lines have, \n when there are none.</summary>
	public string NewLine { get; }

	public bool HasLineBreaks { get; }

	/// <summary>Whether the lines don't all end the same way.</summary>
	public bool HasMixedBreaks { get; }

	public bool EndsWithNewline => Count > 0 && EndingLength(Count - 1) > 0;

	/// <summary>The offset line starts at; Count gives the text's length.</summary>
	public int StartOf(int line) => mStarts[line];

	/// <summary>The offset just past line's ending.</summary>
	public int EndOf(int line) => mStarts[line + 1];

	public int EndingLength(int line)
	{
		var end = mStarts[line + 1];

		if (end == mStarts[line])
		{
			return 0;
		}

		return Text[end - 1] switch
		{
			'\n' => end - 1 > mStarts[line] && Text[end - 2] == '\r' ? 2 : 1,
			'\r' => 1,
			_ => 0,
		};
	}

	/// <summary>The line's text without its ending.</summary>
	public ReadOnlySpan<char> Line(int line) => Text.AsSpan(mStarts[line], mStarts[line + 1] - mStarts[line] - EndingLength(line));

	public string LineString(int line) => Line(line).ToString();

	/// <summary>count lines from line, with their endings.</summary>
	public ReadOnlySpan<char> Slice(int line, int count) => Text.AsSpan(mStarts[line], mStarts[line + count] - mStarts[line]);

	public string SliceString(int line, int count) => count == 0 ? "" : Slice(line, count).ToString();

	/// <summary>The line offset falls in; the text's length falls in the last line.</summary>
	public int LineAt(int offset)
	{
		var index = Array.BinarySearch(mStarts, 0, mStarts.Length - 1, offset);
		return index >= 0 ? index : Math.Max(0, ~index - 1);
	}
}
