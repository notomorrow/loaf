namespace Loaf.Diff;

/// <summary>
/// Which whitespace two lines may differ in and still count as the same line. Line endings never count.
/// - Exact : every space and tab counts
/// - IgnoreTrailing : whitespace at the end of a line doesn't count
/// - IgnoreChanges : any run of whitespace equals any other, and trailing whitespace doesn't count, as git diff -b
/// - IgnoreAll : no whitespace counts, as git diff -w
/// </summary>
public enum WhitespaceMode
{
	Exact,
	IgnoreTrailing,
	IgnoreChanges,
	IgnoreAll,
}

/// <summary>
/// How lines are matched up.
/// - Histogram : git's histogram diff, which anchors on the rarest lines, so blocks line up the way people wrote them
/// - Myers : the shortest edit list, the classic diff
/// </summary>
public enum DiffAlgorithm
{
	Histogram,
	Myers,
}

/// <summary>How a line diff compares and lines up two texts.</summary>
public sealed record DiffOptions
{
	public static readonly DiffOptions Default = new();

	public WhitespaceMode Whitespace { get; init; } = WhitespaceMode.Exact;

	public bool IgnoreCase { get; init; }

	public DiffAlgorithm Algorithm { get; init; } = DiffAlgorithm.Histogram;

	/// <summary>Slides an added or removed block up or down to where its edges fall on blank lines and block ends, as
	/// git's indent heuristic does, so a new function shows as that function rather than the end of the one before.</summary>
	public bool IndentHeuristic { get; init; } = true;
}

/// <summary>One difference between two sequences: ACount items from AStart in A became BCount items from BStart in B.
/// An insert has ACount 0 and goes before item AStart; a delete has BCount 0.</summary>
public readonly record struct Edit(int AStart, int ACount, int BStart, int BCount)
{
	public int AEnd => AStart + ACount;

	public int BEnd => BStart + BCount;
}

/// <summary>A run of characters in a text.</summary>
public readonly record struct TextSpan(int Start, int Length)
{
	public int End => Start + Length;
}
