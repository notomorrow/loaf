using System.Text;
using Xunit;

namespace Loaf.Diff.Tests;

public sealed class DiffTests
{
	[Fact]
	public void AnAddedLineIsHighlightedWhole()
	{
		var diff = LineDiff.Compute("\tLog(\"to {}\", target);\n", "\tLog(\"to {} degrees\", target);\n\tmSteam.Prime();\n");
		var (_, right) = diff.WordsOf(Assert.Single(diff.Edits));
		Assert.Equal([" degrees", "\tmSteam.Prime();"], right.Select(span => diff.Right.Text.Substring(span.Start, span.Length)));
	}

	[Theory]
	[InlineData("", 0, false)]
	[InlineData("a", 1, false)]
	[InlineData("a\n", 1, true)]
	[InlineData("a\r\nb\rc\n", 3, true)]
	[InlineData("\n\n", 2, true)]
	public void LinesKeepTheirEndings(string text, int count, bool ends)
	{
		var lines = new TextLines(text);
		Assert.Equal(count, lines.Count);
		Assert.Equal(ends, lines.EndsWithNewline);
		Assert.Equal(text, lines.SliceString(0, lines.Count));
	}

	[Theory]
	[InlineData(DiffAlgorithm.Histogram)]
	[InlineData(DiffAlgorithm.Myers)]
	public void EditsTurnLeftIntoRight(DiffAlgorithm algorithm)
	{
		var random = new Random(7);

		for (var round = 0; round < 4000; round++)
		{
			var left = Texts.Random(random, random.Next(30), 2 + random.Next(8));
			var right = random.Next(3) == 0 ? Texts.Random(random, random.Next(30), 5) : Texts.Mutate(random, left, random.Next(6));
			var diff = LineDiff.Compute(left, right, new DiffOptions { Algorithm = algorithm, IndentHeuristic = round % 2 == 0 });
			Assert.Equal(right, Apply(diff));
			CheckOrder(diff.Edits);
		}
	}

	[Fact]
	public void MyersFindsTheShortestEdits()
	{
		var random = new Random(11);

		for (var round = 0; round < 2000; round++)
		{
			var a = Enumerable.Range(0, random.Next(14)).Select(_ => random.Next(4)).ToArray();
			var b = Enumerable.Range(0, random.Next(14)).Select(_ => random.Next(4)).ToArray();
			var edits = SequenceDiff.Diff(a, b, 4, DiffAlgorithm.Myers);
			Assert.Equal(a.Length + b.Length - 2 * LongestCommon(a, b), edits.Sum(edit => edit.ACount + edit.BCount));
		}
	}

	[Fact]
	public void AnAddedFunctionShowsWhole()
	{
		const string before = "void A()\n{\n\tOne();\n}\n\nvoid C()\n{\n\tThree();\n}\n";
		const string after = "void A()\n{\n\tOne();\n}\n\nvoid B()\n{\n\tTwo();\n}\n\nvoid C()\n{\n\tThree();\n}\n";
		var diff = LineDiff.Compute(before, after);
		var edit = Assert.Single(diff.Edits);
		Assert.Equal("void B()\n{\n\tTwo();\n}\n\n", diff.Right.SliceString(edit.BStart, edit.BCount));
	}

	[Theory]
	[InlineData(WhitespaceMode.Exact, "a b", "a  b", false)]
	[InlineData(WhitespaceMode.IgnoreTrailing, "a b", "a b \t", true)]
	[InlineData(WhitespaceMode.IgnoreTrailing, "a b", " a b", false)]
	[InlineData(WhitespaceMode.IgnoreChanges, "\ta b", "    a   b ", true)]
	[InlineData(WhitespaceMode.IgnoreChanges, "ab", "a b", false)]
	[InlineData(WhitespaceMode.IgnoreAll, "ab", " a b ", true)]
	public void WhitespaceModes(WhitespaceMode mode, string left, string right, bool same) =>
		Assert.Equal(same, LineDiff.Compute(left + "\n", right + "\n", new DiffOptions { Whitespace = mode }).IsSame);

	[Fact]
	public void LineEndingsDoNotCount() => Assert.True(LineDiff.Compute("a\r\nb\r\n", "a\nb\n").IsSame);

	[Fact]
	public void WordsInsideALine()
	{
		var diff = LineDiff.Compute("int count = 1;\n", "int total = 1;\n");
		var (left, right) = diff.WordsOf(diff.Edits[0]);
		Assert.Equal("count", Cut(diff.Left, Assert.Single(left)));
		Assert.Equal("total", Cut(diff.Right, Assert.Single(right)));
	}

	[Fact]
	public void ABigFileOfRepeatsStaysFast()
	{
		var random = new Random(3);
		var left = Texts.Random(random, 40_000, 6);
		var right = Texts.Mutate(random, left, 2_000);
		var watch = System.Diagnostics.Stopwatch.StartNew();
		var diff = LineDiff.Compute(left, right);
		Assert.Equal(right, Apply(diff));
		Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"Took {watch.Elapsed}");
	}

	private static string Cut(TextLines text, TextSpan span) => text.Text.Substring(span.Start, span.Length);

	private static string Apply(LineDiff diff)
	{
		var text = new StringBuilder();
		var line = 0;

		foreach (var edit in diff.Edits)
		{
			text.Append(diff.Left.Slice(line, edit.AStart - line)).Append(diff.Right.Slice(edit.BStart, edit.BCount));
			line = edit.AEnd;
		}

		return text.Append(diff.Left.Slice(line, diff.Left.Count - line)).ToString();
	}

	private static void CheckOrder(IReadOnlyList<Edit> edits)
	{
		for (var index = 1; index < edits.Count; index++)
		{
			Assert.True(edits[index].AStart > edits[index - 1].AEnd);
			Assert.Equal(edits[index].AStart - edits[index - 1].AEnd, edits[index].BStart - edits[index - 1].BEnd);
		}
	}

	private static int LongestCommon(int[] a, int[] b)
	{
		var best = new int[a.Length + 1, b.Length + 1];

		for (var i = 1; i <= a.Length; i++)
		{
			for (var j = 1; j <= b.Length; j++)
			{
				best[i, j] = a[i - 1] == b[j - 1] ? best[i - 1, j - 1] + 1 : Math.Max(best[i - 1, j], best[i, j - 1]);
			}
		}

		return best[a.Length, b.Length];
	}
}

internal static class Texts
{
	/// <summary>count lines picked from kinds different ones, every line ended.</summary>
	public static string Random(Random random, int count, int kinds)
	{
		var text = new StringBuilder();

		for (var line = 0; line < count; line++)
		{
			text.Append(Line(random, kinds)).Append('\n');
		}

		return text.ToString();
	}

	/// <summary>text with edits random lines added, removed or changed.</summary>
	public static string Mutate(Random random, string text, int edits)
	{
		var lines = text.Split('\n')[..^1].ToList();

		for (var edit = 0; edit < edits; edit++)
		{
			var at = random.Next(lines.Count + 1);

			switch (random.Next(3))
			{
				case 0:
					lines.Insert(at, "new " + random.Next(50));
					break;
				case 1 when at < lines.Count:
					lines.RemoveAt(at);
					break;
				case 2 when at < lines.Count:
					lines[at] = "changed " + random.Next(50);
					break;
			}
		}

		return string.Concat(lines.Select(line => line + "\n"));
	}

	private static string Line(Random random, int kinds)
	{
		var kind = random.Next(kinds);
		return kind == 0 ? "" : new string('\t', kind % 3) + "line " + kind;
	}
}
