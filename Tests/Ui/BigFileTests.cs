using System.Diagnostics;
using System.Text;
using Avalonia.Input;
using Loaf.Compare;
using Loaf.Diff;
using Xunit.Abstractions;

namespace Loaf.Ui.Tests;

/// <summary>A file of 40,000 lines with hundreds of changes on each side still opens and types quickly.</summary>
public sealed class BigFileTests(ITestOutputHelper output)
{
	private const int kLines = 40_000;

	/// <summary>A build server is slower than a desk, and busier.</summary>
	private static readonly double sSlack = Environment.GetEnvironmentVariable("CI") is null ? 1 : 4;

	private static string Make(int seed, string mark)
	{
		var random = new Random(seed);
		var text = new StringBuilder();

		for (var line = 0; line < kLines; line++)
		{
			text.Append(line % 7 == 0 ? "\n" : $"\tconst auto value{line} = Compute({line}, mInput[{line % 13}]);\n");

			if (mark.Length > 0 && random.Next(100) == 0)
			{
				text.Append($"\t{mark}({line});\n");
			}
		}

		return text.ToString();
	}

	private double Time(string what, Action act)
	{
		var watch = Stopwatch.StartNew();
		act();
		output.WriteLine($"{what}: {watch.Elapsed.TotalMilliseconds:0} ms");
		return watch.Elapsed.TotalMilliseconds;
	}

	[Fact]
	public Task AMergeStaysQuick() => Stage.Run(() =>
	{
		CompareWindow? window = null;
		var open = Time("open", () => window = Stage.Open(new MergeRequest("Big.cpp", Stage.File("b", Make(0, "")), Stage.File("y", Make(1, "Mine")), Stage.File("t", Make(2, "Theirs")),
			new MergeLabels("base", "yours", "theirs"), _ => Task.FromResult<string?>(null))));
		var panel = (MergePanel)window!.Panel;
		output.WriteLine($"{panel.Merge.Chunks.Count(chunk => chunk.IsChange)} changes");
		panel.ResultPane.Editor.TextArea.Caret.Offset = panel.ResultDocument.TextLength / 2;
		panel.ResultPane.Editor.TextArea.Focus();
		window!.Type("a");
		var type = Enumerable.Range(0, 5).Min(_ => Time("type", () => window!.Type("b")));
		var wheel = Enumerable.Range(0, 5).Min(_ => Time("next change", () => window!.Key(Key.Down, RawInputModifiers.Alt)));
		Assert.InRange(open, 0, 6000 * sSlack);
		Assert.InRange(type, 0, 250 * sSlack);
		Assert.InRange(wheel, 0, 250 * sSlack);
	});

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public Task ADiffStaysQuick(bool unified) => Stage.Run(() =>
	{
		CompareWindow? window = null;
		var open = Time("open", () => window = Stage.Open(new DiffRequest("Big.cpp", "l", Stage.File("l", Make(1, "Mine")), "r", Stage.File("r", Make(2, "Theirs")), true), new CompareSettings { DiffUnified = unified }));
		var panel = (DiffPanel)window!.Panel;
		output.WriteLine($"{panel.Diff.Edits.Count} changes");
		var pane = unified ? panel.UnifiedPane : panel.RightPane;
		pane.Editor.TextArea.Focus();
		pane.Editor.TextArea.Caret.Offset = pane.Document.GetLineByNumber(20_003).EndOffset;
		window!.Type("a");
		var type = Enumerable.Range(0, 5).Min(_ => Time("type", () => window!.Type("b")));
		var next = Enumerable.Range(0, 5).Min(_ => Time("next change", () => window!.Key(Key.F8)));
		Assert.InRange(open, 0, 6000 * sSlack);
		Assert.InRange(type, 0, 250 * sSlack);
		Assert.InRange(next, 0, 250 * sSlack);
	});
}
