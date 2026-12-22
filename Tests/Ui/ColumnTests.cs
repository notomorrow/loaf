using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Loaf.Compare;

namespace Loaf.Ui.Tests;

/// <summary>Editing several lines at once: Shift+Alt, or Shift+Ctrl on a Mac, with the arrows or the mouse picks a column,
/// and typing goes to every line of it.</summary>
public sealed class ColumnTests
{
	private const string kLeft = "aaaa\nbbbb\ncccc\ndddd\neeee\n";
	private const string kRight = "aaaa\nbbbb\ncccc 2\ndddd\neeee\n";
	private static readonly RawInputModifiers sDrag = OperatingSystem.IsMacOS() ? RawInputModifiers.Control : RawInputModifiers.Alt;
	private static readonly RawInputModifiers sColumn = sDrag | RawInputModifiers.Shift;

	private static (CompareWindow Window, DiffPanel Panel, CodePane Pane) Open(bool unified)
	{
		var window = Stage.Open(new DiffRequest("n.txt", "l", Stage.File("l", kLeft), "r", Stage.File("r", kRight), true), new CompareSettings { DiffUnified = unified });
		var panel = (DiffPanel)window.Panel;
		var pane = unified ? panel.UnifiedPane : panel.RightPane;
		pane.Editor.TextArea.Focus();
		pane.Editor.TextArea.Caret.Offset = 0;
		return (window, panel, pane);
	}

	private static void Drag(TopLevel window, CodePane pane, (int Line, int Column) from, (int Line, int Column) to, RawInputModifiers modifiers)
	{
		Point At((int Line, int Column) place) =>
			pane.View.TranslatePoint(new Point(place.Column * pane.View.WideSpaceWidth + 1, pane.YOf(place.Line + 0.5)), window)!.Value;

		window.MouseMove(At(from), modifiers);
		window.MouseDown(At(from), MouseButton.Left, modifiers);
		window.MouseMove(At(to), modifiers | RawInputModifiers.LeftMouseButton);
		window.MouseUp(At(to), MouseButton.Left, modifiers);
		Stage.Settle();
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public Task ShiftAltAndArrowsTypeOnEveryLine(bool unified) => Stage.Run(() =>
	{
		var (window, panel, _) = Open(unified);
		window.Key(Key.Down, sColumn);
		window.Type("x");
		Assert.Equal("xaaaa\nxbbbb\ncccc 2\ndddd\neeee\n", panel.RightText.Text);
		window.Type("y");
		Assert.Equal("xyaaaa\nxybbbb\ncccc 2\ndddd\neeee\n", panel.RightText.Text);
		window.Key(Key.Back);
		Assert.Equal("xaaaa\nxbbbb\ncccc 2\ndddd\neeee\n", panel.RightText.Text);
		window.Key(Key.Delete);
		Assert.Equal("xaaa\nxbbb\ncccc 2\ndddd\neeee\n", panel.RightText.Text);
		window.Key(Key.Z, Stage.Command);
		window.Key(Key.Z, Stage.Command);
		window.Key(Key.Z, Stage.Command);
		window.Key(Key.Z, Stage.Command);
		Assert.Equal(kRight, panel.RightText.Text);
	});

	[Theory]
	[InlineData(false, false)]
	[InlineData(false, true)]
	[InlineData(true, false)]
	[InlineData(true, true)]
	public Task DraggingAColumnTypesOnEveryLine(bool unified, bool shift) => Stage.Run(() =>
	{
		var (window, panel, pane) = Open(unified);
		var last = pane.Document.LineCount - 2;
		pane.Editor.TextArea.Caret.Position = new AvaloniaEdit.TextViewPosition(last, 2);
		Drag(window, pane, (last - 1, 1), (last, 3), shift ? sColumn : sDrag);
		window.Type("-");
		Assert.Equal("aaaa\nbbbb\ncccc 2\nd-d\ne-e\n", panel.RightText.Text);
		window.Type("+");
		Assert.Equal("aaaa\nbbbb\ncccc 2\nd-+d\ne-+e\n", panel.RightText.Text);
	});

	/// <summary>Four columns are one character in a line indented with a tab and four in one indented with spaces.</summary>
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public Task AColumnIsStraightOverTabsAndSpaces(bool unified) => Stage.Run(() =>
	{
		var file = Stage.File("r", "\tone\n    two\n\tthree\n");
		var window = Stage.Open(new DiffRequest("n.txt", "l", file, "r", file, true), new CompareSettings { DiffUnified = unified });
		var panel = (DiffPanel)window.Panel;
		var area = (unified ? panel.UnifiedPane : panel.RightPane).Editor.TextArea;
		area.Focus();
		area.Caret.Offset = 1;
		window.Key(Key.Down, sColumn);
		window.Type("a");
		window.Type("b");
		Assert.Equal("\tabone\n    abtwo\n\tthree\n", panel.RightText.Text);
		window.Key(Key.Back);
		Assert.Equal("\taone\n    atwo\n\tthree\n", panel.RightText.Text);
		window.Key(Key.Down, sColumn);
		window.Type("c");
		Assert.Equal("\tacone\n    actwo\n\ttchree\n", panel.RightText.Text);
	});

	/// <summary>As in Visual Studio, the column goes from where the caret was to the click.</summary>
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public Task ShiftAltAndAClickPicksAColumnFromTheCaret(bool unified) => Stage.Run(() =>
	{
		var (window, panel, pane) = Open(unified);
		Drag(window, pane, (1, 0), (1, 0), sColumn);
		window.Shot(unified ? "column-unified" : "column-split");
		window.Type("// ");
		Assert.Equal("// aaaa\n// bbbb\ncccc 2\ndddd\neeee\n", panel.RightText.Text);
	});

	/// <summary>Columns anywhere in the unified text, over removed lines and past the ends of short ones, change the right
	/// side's lines and nothing else.</summary>
	[Fact]
	public Task RandomColumnsChangeOnlyTheLinesTheyCover() => Stage.Run(() =>
	{
		var random = new Random(5);
		string[] words = ["", "a", "bb", "one", "two two", "three"];

		var rounds = int.TryParse(Environment.GetEnvironmentVariable("LOAF_FUZZ"), out var asked) ? asked : 40;

		for (var round = 0; round < rounds; round++)
		{
			string Make() => string.Concat(Enumerable.Range(0, random.Next(1, 9)).Select(_ => words[random.Next(words.Length)] + "\n"));

			var before = Make();
			var window = Stage.Open(new DiffRequest("n.txt", "l", Stage.File("l", Make()), "r", Stage.File("r", before), true), new CompareSettings { DiffUnified = true });
			var panel = (DiffPanel)window.Panel;
			var pane = panel.UnifiedPane;
			var area = pane.Editor.TextArea;
			area.Focus();

			// Which line of the right side each line shown is, or -1.
			var next = 0;
			var rows = Enumerable.Range(0, pane.Document.LineCount)
				.Select(row => pane.Blocks.Any(block => block.Tone == Tone.Removed && row >= block.Start && row < block.End) ? -1 : next++).ToArray();
			var expected = before.Split('\n');
			Assert.Equal(expected.Length, next);
			int first = random.Next(rows.Length), last = random.Next(rows.Length), column = random.Next(6);
			var covered = rows[Math.Min(first, last)..(Math.Max(first, last) + 1)].Where(row => row >= 0).ToArray();
			var from = new AvaloniaEdit.TextViewPosition(first + 1, column + 1, column);
			var to = new AvaloniaEdit.TextViewPosition(last + 1, column + 1, column);
			area.Selection = new AvaloniaEdit.Editing.RectangleSelection(area, from, to);
			area.Caret.Position = to;
			Stage.Settle();

			// A line too short for the column is filled up to it, an empty one with tabs as indentation is.
			var places = covered.ToDictionary(row => row, _ => column);

			foreach (var row in covered)
			{
				var padding = expected[row].Length == 0 ? new string('\t', column / 4) + new string(' ', column % 4) : expected[row].PadRight(column);
				(expected[row], places[row]) = expected[row].Length < column ? (padding, padding.Length) : (expected[row], column);
			}

			foreach (var text in new[] { "x", "y" })
			{
				window.Type(text);

				foreach (var row in covered)
				{
					expected[row] = expected[row].Insert(places[row]++, text);
				}

				Assert.True(string.Join('\n', expected) == panel.RightText.Text, $"round {round}, {text}, lines {first} to {last}, column {column}: {panel.RightText.Text.ReplaceLineEndings("|")} for {string.Join('|', expected)}");
			}

			window.Key(Key.Back);

			foreach (var row in covered)
			{
				expected[row] = expected[row].Remove(places[row] - 1, 1);
			}

			Assert.True(string.Join('\n', expected) == panel.RightText.Text, $"round {round}, back, lines {first} to {last}, column {column}: {panel.RightText.Text.ReplaceLineEndings("|")} for {string.Join('|', expected)}");

			for (var undo = 0; undo < 3; undo++)
			{
				window.Key(Key.Z, Stage.Command);
			}

			Assert.Equal(before, panel.RightText.Text);
			window.Close();
		}
	});

	/// <summary>The lines the left side had are in the unified text, and stay as they are.</summary>
	[Fact]
	public Task AColumnPassesOverRemovedLines() => Stage.Run(() =>
	{
		var (window, panel, pane) = Open(unified: true);
		Assert.Equal("aaaa\nbbbb\ncccc\ncccc 2\ndddd\neeee\n", pane.Document.Text);

		for (var line = 0; line < 4; line++)
		{
			window.Key(Key.Down, sColumn);
		}

		window.Type("x");
		Assert.Equal("xaaaa\nxbbbb\nxcccc 2\nxdddd\neeee\n", panel.RightText.Text);
		window.Type("y");
		Assert.Equal("xyaaaa\nxybbbb\nxycccc 2\nxydddd\neeee\n", panel.RightText.Text);
		window.Key(Key.Back);
		window.Key(Key.Back);
		Assert.Equal(kRight, panel.RightText.Text);
	});

	[Fact]
	public Task AMergesResultTakesAColumn() => Stage.Run(() =>
	{
		var window = Stage.Open(Samples.Merge());
		var panel = (MergePanel)window.Panel;
		var editor = panel.ResultPane.Editor;
		var before = editor.Document.Text.Split('\n');
		editor.TextArea.Focus();
		editor.TextArea.Caret.Offset = 0;
		window.Key(Key.Down, sColumn);
		window.Type("x");
		window.Type("y");
		var after = editor.Document.Text.Split('\n');
		Assert.Equal("xy" + before[0], after[0]);
		Assert.Equal("xy" + before[1], after[1]);
		Assert.Equal(before[2..], after[2..]);
		window.Key(Key.Back);
		Assert.Equal("x" + before[1], editor.Document.Text.Split('\n')[1]);
	});
}
