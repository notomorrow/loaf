namespace Loaf.Diff;

/// <summary>What changed from one text to another, line by line.</summary>
public sealed class LineDiff
{
	private LineDiff(TextLines left, TextLines right, List<Edit> edits)
	{
		Left = left;
		Right = right;
		Edits = edits;
		Removed = edits.Sum(edit => edit.ACount);
		Added = edits.Sum(edit => edit.BCount);
	}

	public TextLines Left { get; }

	public TextLines Right { get; }

	/// <summary>The changed blocks, in order, as line ranges: A is the left text and B the right.</summary>
	public IReadOnlyList<Edit> Edits { get; }

	public int Added { get; }

	public int Removed { get; }

	public bool IsSame => Edits.Count == 0;

	public static LineDiff Compute(TextLines left, TextLines right, DiffOptions? options = null)
	{
		options ??= DiffOptions.Default;
		var interner = new Interner(options);
		var left_ids = interner.Lines(left);
		var right_ids = interner.Lines(right);
		var edits = SequenceDiff.Diff(left_ids, right_ids, interner.Count, options.Algorithm);

		if (options.IndentHeuristic)
		{
			IndentHeuristic.Apply(edits, left_ids, right_ids, left, right);
		}

		return new LineDiff(left, right, edits);
	}

	public static LineDiff Compute(string left, string right, DiffOptions? options = null) =>
		Compute(new TextLines(left), new TextLines(right), options);

	/// <summary>The words that changed inside one block, as character ranges in each whole text.</summary>
	public (List<TextSpan> Left, List<TextSpan> Right) WordsOf(Edit edit) =>
		WordDiff.Compute(Left, edit.AStart, edit.ACount, Right, edit.BStart, edit.BCount);
}
