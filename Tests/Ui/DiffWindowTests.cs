using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using Loaf.Compare;
using Loaf.Diff;

namespace Loaf.Ui.Tests;

public sealed class DiffWindowTests
{
	private const string kLeft = "one\ntwo\nthree\nfour\nfive\n";
	private const string kRight = "one\ntwo changed\nthree\nfour\nadded\nfive\n";

	private static (CompareWindow Window, DiffPanel Panel) Open(string right = kRight, bool unified = false, bool editable = true, TextFile? file = null)
	{
		var window = Stage.Open(new DiffRequest("notes.txt", "left", Stage.File("l", kLeft), "right", file ?? Stage.File("r", right), editable), new CompareSettings { DiffUnified = unified });
		return (window, (DiffPanel)window.Panel);
	}

	[Fact]
	public Task ArrowsPutTheLeftSideBack() => Stage.Run(() =>
	{
		var (window, panel) = Open();
		Assert.Equal(2, panel.Diff.Edits.Count);
		window.Click(panel.LinkPane.GetVisualDescendants().OfType<Button>().First());
		Assert.Equal("one\ntwo\nthree\nfour\nadded\nfive\n", panel.RightText.Text);
		Assert.Single(panel.Diff.Edits);
		window.Click(panel.LinkPane.GetVisualDescendants().OfType<Button>().First());
		Assert.Equal(kLeft, panel.RightText.Text);
		Assert.Empty(panel.Diff.Edits);
	});

	[Fact]
	public Task TheUnifiedTextInterleavesBothSides() => Stage.Run(() =>
	{
		var (_, panel) = Open(unified: true);
		Assert.Equal("one\ntwo\ntwo changed\nthree\nfour\nadded\nfive\n", panel.UnifiedPane.Document.Text);
	});

	[Fact]
	public Task TypingInUnifiedEditsTheRightSide() => Stage.Run(() =>
	{
		var (window, panel) = Open(unified: true);
		var editor = panel.UnifiedPane.Editor;
		editor.TextArea.Focus();
		editor.TextArea.Caret.Offset = editor.Document.Text.IndexOf("four", StringComparison.Ordinal);
		window.Type("x");
		Assert.Equal("one\ntwo changed\nthree\nxfour\nadded\nfive\n", panel.RightText.Text);
		Assert.Equal("one\ntwo\ntwo changed\nthree\nfour\nxfour\nadded\nfive\n", editor.Document.Text);
		Assert.Equal("xfour", LineAtCaret(panel.UnifiedPane));

		window.Type("y");
		Assert.Equal("one\ntwo changed\nthree\nxyfour\nadded\nfive\n", panel.RightText.Text);

		// The removed line is locked.
		editor.TextArea.Caret.Offset = editor.Document.Text.IndexOf("two\n", StringComparison.Ordinal) + 1;
		window.Type("z");
		Assert.Equal("one\ntwo changed\nthree\nxyfour\nadded\nfive\n", panel.RightText.Text);

		window.Key(Key.Z, RawInputModifiers.Control);
		window.Key(Key.Z, RawInputModifiers.Control);
		Assert.Equal(kRight, panel.RightText.Text);
		Assert.Equal("one\ntwo\ntwo changed\nthree\nfour\nadded\nfive\n", editor.Document.Text);
	});

	private static string LineAtCaret(CodePane pane) => pane.Document.GetText(pane.Document.GetLineByOffset(pane.Editor.TextArea.Caret.Offset));

	/// <summary>Any edit anywhere in the unified text either changes the right side the same way or is refused.</summary>
	/// <summary>The first character makes the line differ, which pairs the lines up anew. The caret goes on where it was
	/// typing, not beside a removed line.</summary>
	[Fact]
	public Task TheCaretStaysInItsLineWhenTheLinesPairUpDifferently() => Stage.Run(() =>
	{
		var window = Stage.Open(new DiffRequest("n.txt", "l", Stage.File("l", "three\ntwo two\n"), "r", Stage.File("r", "three\n"), true), new CompareSettings { DiffUnified = true });
		var panel = (DiffPanel)window.Panel;
		panel.UnifiedPane.Editor.TextArea.Focus();
		panel.UnifiedPane.Editor.TextArea.Caret.Offset = 3;
		window.Type("x");
		window.Type("y");
		Assert.Equal("thrxyee\n", panel.RightText.Text);
		Assert.Equal("thrxyee", LineAtCaret(panel.UnifiedPane));

		// Undo goes to what it took back, and typing goes on there.
		panel.UnifiedPane.Editor.TextArea.Caret.Offset = 0;
		window.Key(Key.Z, RawInputModifiers.Control);
		window.Type("z");
		Assert.Equal("thrxzee\n", panel.RightText.Text);
	});

	[Fact]
	public Task RandomUnifiedEditsNeverDisagree() => Stage.Run(() =>
	{
		var random = new Random(11);
		string[] words = ["a", "b\n", "\n", "one\n", "two"];

		for (var round = 0; round < 25; round++)
		{
			string Make() => string.Concat(Enumerable.Range(0, random.Next(0, 9)).Select(_ => words[random.Next(words.Length)]));

			var left = Make();
			var window = Stage.Open(new DiffRequest("n.txt", "l", Stage.File("l", left), "r", Stage.File("r", Make()), true), new CompareSettings { DiffUnified = true });
			var panel = (DiffPanel)window.Panel;
			var editor = panel.UnifiedPane.Editor;
			editor.TextArea.Focus();

			for (var step = 0; step < 6; step++)
			{
				editor.TextArea.Caret.Offset = random.Next(editor.Document.TextLength + 1);

				switch (random.Next(3))
				{
					case 0: window.Key(Key.Back); break;
					case 1: window.Key(Key.Enter); break;
					default: window.Type("q"); break;
				}

				Stage.Settle();
				var right = new TextLines(panel.RightText.Text);
				var diff = LineDiff.Compute(new TextLines(left), right);
				var expected = Rebuild(diff);
				Assert.Equal(expected, editor.Document.Text);
			}
		}
	});

	/// <summary>The unified text worked out the slow way: context and added lines from the right, removed from the left.</summary>
	private static string Rebuild(LineDiff diff)
	{
		var lines = new List<string>();
		var at = 0;

		foreach (var edit in diff.Edits)
		{
			for (; at < edit.BStart; at++) lines.Add(diff.Right.SliceString(at, 1));
			for (var line = edit.AStart; line < edit.AEnd; line++) lines.Add(diff.Left.SliceString(line, 1));
			for (; at < edit.BEnd; at++) lines.Add(diff.Right.SliceString(at, 1));
		}

		for (; at < diff.Right.Count; at++) lines.Add(diff.Right.SliceString(at, 1));
		return string.Concat(lines.Select((line, index) => index + 1 < lines.Count && !line.EndsWith('\n') ? line + "\n" : line));
	}

	[Fact]
	public Task SavingWritesTheFileAndNoticesOthersWriting() => Stage.Run(() =>
	{
		var path = Path.Combine(Path.GetTempPath(), $"loaf-test-{Guid.NewGuid():N}.txt");

		try
		{
			File.WriteAllText(path, kRight.ReplaceLineEndings("\r\n"));
			var (window, panel) = Open(file: TextFile.Read(path));
			Assert.Equal(2, panel.Diff.Edits.Count);
			panel.PutBack(0);
			Stage.Settle();
			window.Key(Key.S, RawInputModifiers.Control);
			Assert.Equal("one\r\ntwo\r\nthree\r\nfour\r\nadded\r\nfive\r\n", File.ReadAllText(path));

			// Someone else writes it, so the next save asks.
			File.WriteAllText(path, "theirs\r\n");
			panel.PutBack(0);
			Stage.Settle();
			window.Key(Key.S, RawInputModifiers.Control);
			Assert.Equal("theirs\r\n", File.ReadAllText(path));
			window.Close();
			Stage.Settle();
			Assert.True(window.IsVisible);
		}
		finally
		{
			File.Delete(path);
		}
	});

	[Fact]
	public Task AReadOnlySideHasNoButtons() => Stage.Run(() =>
	{
		var (window, panel) = Open(editable: false);
		Assert.Empty(panel.LinkPane.GetVisualDescendants().OfType<Button>());
		panel.RightPane.Editor.TextArea.Focus();
		window.Type("x");
		Assert.Equal(kRight, panel.RightText.Text);
	});

	[Fact]
	public Task ViewsAndChangesSwitchByKey() => Stage.Run(() =>
	{
		var (window, panel) = Open();
		Assert.Equal(0, panel.CurrentBlock);
		window.Key(Key.F8);
		Assert.Equal(1, panel.CurrentBlock);
		window.Key(Key.F8);
		Assert.Equal(0, panel.CurrentBlock);
		window.Key(Key.OemPipe, RawInputModifiers.Control);
		Assert.True(panel.IsUnified);
		window.Key(Key.F8, RawInputModifiers.Shift);
		Assert.Equal(1, panel.CurrentBlock);
	});
}
