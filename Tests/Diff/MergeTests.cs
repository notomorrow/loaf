using System.Diagnostics;
using System.Text;
using Xunit;

namespace Loaf.Diff.Tests;

public sealed class MergeTests
{
	private static MergeResult Merge(string @base, string yours, string theirs) => TextMerge.Merge(@base, yours, theirs);

	[Fact]
	public void EditsToNeighbouringLinesMerge()
	{
		var merge = Merge("a\nb\nc\n", "A\nb\nc\n", "a\nB\nc\n");
		Assert.Equal(0, merge.HardConflicts);
		Assert.Equal("A\nB\nc\n", merge.ToText());
	}

	[Fact]
	public void EditsToDifferentWordsOfOneLineMerge()
	{
		var merge = Merge("Draw(mesh, 1, false);\n", "Draw(skin, 1, false);\n", "Draw(mesh, 1, true);\n");
		Assert.Equal(0, merge.HardConflicts);
		Assert.Equal(1, merge.WordMerged);
		Assert.Equal("Draw(skin, 1, true);\n", merge.ToText());
		var chunk = Assert.Single(merge.Chunks);
		Assert.Equal(["skin/Yours", "true/Theirs"], chunk.WordOrigins.Select(word => $"{chunk.WordMerge!.Substring(word.Span.Start, word.Span.Length)}/{word.Side}"));
	}

	[Fact]
	public void AReindentMergesWithAnEdit()
	{
		var merge = Merge("Begin();\nRun(1);\nEnd();\n", "Begin();\nRun(2);\nEnd();\n", "\tBegin();\n\tRun(1);\n\tEnd();\n");
		Assert.Equal(0, merge.HardConflicts);
		Assert.Equal("\tBegin();\n\tRun(2);\n\tEnd();\n", merge.ToText());
	}

	[Theory]
	[InlineData("x = 1;\n", "x = 2;\n", "x = 3;\n")]
	[InlineData("count\n", "count2\n", "count + 1\n")]
	[InlineData("a\nb\n", "a\n", "a\nB\n")]
	[InlineData("a\n", "a\none\n", "a\ntwo\n")]
	public void RealConflictsStayConflicts(string @base, string yours, string theirs) =>
		Assert.Equal(1, Merge(@base, yours, theirs).HardConflicts);

	[Fact]
	public void SharedLinesLeaveAConflict()
	{
		var merge = Merge("start\nend\n", "start\nsame\nmine\nend\n", "start\nsame\nother\nend\n");
		var conflict = Assert.Single(merge.Chunks, chunk => chunk.Kind == ChunkKind.Conflict);
		Assert.Equal("mine\n", merge.Lines(conflict, MergeSide.Yours));
		Assert.Equal("other\n", merge.Lines(conflict, MergeSide.Theirs));
		Assert.Equal("start\nsame\n<<<<<<< yours\nmine\n||||||| base\n=======\nother\n>>>>>>> theirs\nend\n", merge.ToText());
	}

	[Fact]
	public void YoursLineEndingsWin()
	{
		var merge = Merge("a\nb\nc\n", "a\r\nb\r\nC\r\n", "A\nb\nc\n");
		Assert.Equal("A\r\nb\r\nC\r\n", merge.ToText());
	}

	/// <summary>Yours is the file being merged into, so its own lines keep whatever endings they have.</summary>
	[Fact]
	public void MixedLineEndingsStay() =>
		Assert.Equal("a\r\nb\nC\r\n", Merge("a\r\nb\nc\r\n", "a\r\nb\nc\r\n", "a\r\nb\nC\r\n").ToText());

	[Fact]
	public void AFileConvertedByOnlyTheirsIsConverted() =>
		Assert.Equal("A\nb\nc\n", Merge("a\r\nb\r\nc\r\n", "A\r\nb\r\nc\r\n", "a\nb\nc\n").ToText());

	/// <summary>Whether the last line has a line break is a change like any other.</summary>
	[Theory]
	[InlineData("a\nb\n", "a\nb", "x\nb\n", "x\nb")]
	[InlineData("a\nb", "x\nb", "a\nb\n", "x\nb\n")]
	[InlineData("a\nb", "x\nb", "a\nb", "x\nb")]
	[InlineData("a\nb\n", "a\nb\n", "a\nb\nc", "a\nb\nc")]
	public void TheLastLineBreakIsMerged(string @base, string yours, string theirs, string expected)
	{
		var merge = Merge(@base, yours, theirs);
		Assert.Equal(expected, merge.ToText());
		Assert.Equal(expected, new MergeDocument(merge).InitialText);
	}

	/// <summary>A line both sides put beside the same place goes in once, though only one of them also changed the line
	/// next to it, as when two people add the same include.</summary>
	[Theory]
	[InlineData("b\nz\n", "P\nb\nz\n", "P\nc\nz\n", "P\nc\nz\n")]
	[InlineData("b\nz\n", "P\nc\nz\n", "P\nb\nz\n", "P\nc\nz\n")]
	[InlineData("a\nz\n", "a\nZ\nz\n", "b\nZ\nz\n", "b\nZ\nz\n")]
	public void ALineBothSidesAddedGoesInOnce(string @base, string yours, string theirs, string expected)
	{
		var merge = Merge(@base, yours, theirs);
		Assert.DoesNotContain(merge.Chunks, chunk => chunk.Kind == ChunkKind.Conflict);
		Assert.Equal(expected, merge.ToText());
	}

	/// <summary>The same line on either side of a changed one is not plainly one change, so a person looks.</summary>
	[Fact]
	public void ARepeatedLineInDifferentPlacesConflicts() =>
		Assert.Contains(Merge("b\nz\n", "b\nP\nz\n", "P\nc\nz\n").Chunks, chunk => chunk.Kind == ChunkKind.Conflict);

	/// <summary>In a merge without conflicts, a line that isn't blank is never there more often than base and what each
	/// side added account for, and never twice because both sides added it at one place.</summary>
	[Fact]
	public void CleanMergesNeverRepeatALine()
	{
		var random = new Random(3);
		var clean = 0;

		for (var round = 0; round < 6000; round++)
		{
			var @base = Texts.Random(random, 3 + random.Next(10), 6);
			var merge = Merge(@base, Texts.Mutate(random, @base, 3), Texts.Mutate(random, @base, 3));

			if (merge.HardConflicts > 0 || merge.WordMerged > 0)
			{
				continue;
			}

			clean++;

			for (var index = 1; index < merge.Chunks.Count; index++)
			{
				var (first, second) = (merge.Chunks[index - 1], merge.Chunks[index]);

				if ((first.Kind, second.Kind) is not ((ChunkKind.Yours, ChunkKind.Theirs) or (ChunkKind.Theirs, ChunkKind.Yours)))
				{
					continue;
				}

				string[] Added(MergeChunk chunk)
				{
					var left = merge.Lines(chunk, MergeSide.Base).Split('\n').ToList();
					return [.. merge.Lines(chunk, chunk.Kind == ChunkKind.Yours ? MergeSide.Yours : MergeSide.Theirs).Split('\n').Where(line => line.Length > 0 && !left.Remove(line))];
				}

				Assert.Empty(Added(first).Intersect(Added(second)));
			}
		}

		Assert.True(clean > 100);
	}

	[Fact]
	public void AMissingLastLineBreakIsNotLostText() => Assert.Equal("a\nb\nc\nd", Merge("a\nb", "a\nb\nc\n", "a\nb").ToText() + "d");

	[Fact]
	public void MergeInvariants()
	{
		var random = new Random(5);

		for (var round = 0; round < 6000; round++)
		{
			var @base = Texts.Random(random, random.Next(25), 3 + random.Next(20));
			var yours = Texts.Mutate(random, @base, random.Next(6));
			var theirs = Texts.Mutate(random, @base, random.Next(6));
			Assert.Equal(yours, Merge(@base, yours, @base).ToText());
			Assert.Equal(theirs, Merge(@base, @base, theirs).ToText());
			Assert.Equal(yours, Merge(@base, yours, yours).ToText());

			var merge = Merge(@base, yours, theirs);
			var mirror = Merge(@base, theirs, yours);
			Assert.Equal(merge.HardConflicts, mirror.HardConflicts);

			if (merge.HardConflicts == 0)
			{
				Assert.Equal(merge.ToText(), mirror.ToText());
			}

			CheckCover(merge);
		}
	}

	/// <summary>The chunks cover all three texts end to end, and say truly what each side did.</summary>
	private static void CheckCover(MergeResult merge)
	{
		foreach (var side in Enum.GetValues<MergeSide>())
		{
			var line = 0;

			foreach (var chunk in merge.Chunks)
			{
				Assert.Equal(line, chunk.StartIn(side));
				line += chunk.CountIn(side);
			}

			Assert.Equal(merge.Text(side).Count, line);
		}

		foreach (var chunk in merge.Chunks)
		{
			var @base = merge.Lines(chunk, MergeSide.Base);
			var yours = merge.Lines(chunk, MergeSide.Yours);
			var theirs = merge.Lines(chunk, MergeSide.Theirs);

			switch (chunk.Kind)
			{
				case ChunkKind.Same:
					Assert.True(@base == yours && @base == theirs);
					break;
				case ChunkKind.Yours:
					Assert.True(@base == theirs && @base != yours);
					break;
				case ChunkKind.Theirs:
					Assert.True(@base == yours && @base != theirs);
					break;
				case ChunkKind.Both:
					Assert.Equal(yours, theirs);
					break;
				default:
					Assert.NotEqual(yours, theirs);
					break;
			}
		}
	}

	/// <summary>Where git merges cleanly, so does Loaf, to the same text. LOAF_FUZZ sets how many merges to try.</summary>
	[Fact]
	public void AgreesWithGit()
	{
		var rounds = int.TryParse(Environment.GetEnvironmentVariable("LOAF_FUZZ"), out var asked) ? asked : 40;
		var folder = Directory.CreateTempSubdirectory("loaf-merge");
		var clean = 0;
		var different = new System.Collections.Concurrent.ConcurrentBag<string>();

		try
		{
			// Starting git is the slow part, so the merges run side by side, each in its own folder and from its own seed.
			Parallel.For(0, rounds, new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 8) }, round =>
			{
				var random = new Random(23 + round);
				var @base = Texts.Random(random, 10 + random.Next(40), 200);
				var yours = Texts.Mutate(random, @base, 1 + random.Next(5));
				var theirs = Texts.Mutate(random, @base, 1 + random.Next(5));
				var own = folder.CreateSubdirectory(round.ToString()).FullName;
				File.WriteAllText(Path.Combine(own, "b"), @base);
				File.WriteAllText(Path.Combine(own, "y"), yours);
				File.WriteAllText(Path.Combine(own, "t"), theirs);

				if (Git(own) is not { } expected)
				{
					return;
				}

				Interlocked.Increment(ref clean);
				var actual = Merge(@base, yours, theirs).ToText();

				if (actual != expected)
				{
					different.Add($"--- base\n{@base}--- yours\n{yours}--- theirs\n{theirs}--- git\n{expected}--- loaf\n{actual}");
				}
			});
		}
		finally
		{
			folder.Delete(recursive: true);
		}

		Assert.True(clean > 0, "git never merged cleanly");
		Assert.True(different.IsEmpty, $"{different.Count} of {clean} differ, first:\n{different.FirstOrDefault()}");
	}

	private static string? Git(string folder)
	{
		var start = new ProcessStartInfo("git", ["merge-file", "-p", "y", "b", "t"])
		{
			WorkingDirectory = folder,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			StandardOutputEncoding = Encoding.UTF8,
			CreateNoWindow = true,
		};
		using var process = Process.Start(start)!;
		var output = process.StandardOutput.ReadToEnd();
		process.WaitForExit();
		return process.ExitCode == 0 ? output : null;
	}
}
