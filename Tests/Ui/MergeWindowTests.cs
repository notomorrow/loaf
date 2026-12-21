using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Loaf.Compare;
using Loaf.Diff;

namespace Loaf.Ui.Tests;

public sealed class MergeWindowTests
{
	private const string kBase = "one\ntwo\nthree\nfour\nfive\nsix\nseven\n";
	private const string kYours = "one\ntwo mine\nthree\nfour\nfive\nsix\nseven mine\n";
	private const string kTheirs = "one\ntwo other\nthree\nfour theirs\nfive\nsix\nseven\n";

	private static MergeRequest Request(Func<byte[], Task<string?>>? save = null, string yours = kYours) => new(
		"notes.txt", Stage.File("b", kBase), Stage.File("y", yours), Stage.File("t", kTheirs), new MergeLabels("base", "yours", "theirs"),
		save ?? (_ => Task.FromResult<string?>(null)));

	private static (CompareWindow Window, MergePanel Panel) Open(MergeRequest? request = null, CompareSettings? settings = null)
	{
		var window = Stage.Open(request ?? Request(), settings);
		return (window, (MergePanel)window.Panel);
	}

	/// <summary>The button beside a chunk, in either gap.</summary>
	private static Button Tick(PaneLink link, int index) => link.GetVisualDescendants().OfType<Button>().ElementAt(index);

	[Fact]
	public Task StartsOnTheConflictWithCleanChangesIn() => Stage.Run(() =>
	{
		var (_, panel) = Open();
		Assert.Equal("one\ntwo\nthree\nfour theirs\nfive\nsix\nseven mine\n", panel.ResultDocument.Text);
		Assert.Equal(1, panel.Merge.Unresolved);
		Assert.Equal(ChunkKind.Conflict, panel.Merge.Chunks[panel.Current].Kind);
	});

	[Fact]
	public Task TicksTakeOneSideBothAndNeither() => Stage.Run(() =>
	{
		var (window, panel) = Open();
		window.Click(Tick(panel.YoursLink, 0));
		Assert.StartsWith("one\ntwo mine\nthree\n", panel.ResultDocument.Text);
		Assert.Equal(0, panel.Merge.Unresolved);
		window.Click(Tick(panel.TheirsLink, 0));
		Assert.StartsWith("one\ntwo mine\ntwo other\nthree\n", panel.ResultDocument.Text);
		window.Click(Tick(panel.YoursLink, 0));
		Assert.StartsWith("one\ntwo other\nthree\n", panel.ResultDocument.Text);
		window.Click(Tick(panel.TheirsLink, 0));
		Assert.StartsWith("one\ntwo\nthree\n", panel.ResultDocument.Text);
		Assert.Equal(1, panel.Merge.Unresolved);

		// A clean change of theirs can be left out, and put back.
		window.Click(Tick(panel.TheirsLink, 1));
		Assert.Contains("\nfour\n", panel.ResultDocument.Text);
		window.Click(Tick(panel.TheirsLink, 1));
		Assert.Contains("\nfour theirs\n", panel.ResultDocument.Text);
	});

	[Fact]
	public Task KeysChooseAndUndoPutsItBack() => Stage.Run(() =>
	{
		var (window, panel) = Open();
		var before = panel.ResultDocument.Text;
		window.Key(Key.D2, RawInputModifiers.Alt);
		Assert.Contains("two other", panel.ResultDocument.Text);
		Assert.Equal(0, panel.Merge.Unresolved);
		window.Key(Key.D4, RawInputModifiers.Alt);
		Assert.Contains("two other\ntwo mine\n", panel.ResultDocument.Text);
		window.Key(Key.Z, RawInputModifiers.Control);
		window.Key(Key.Z, RawInputModifiers.Control);
		Assert.Equal(before, panel.ResultDocument.Text);
		Assert.Equal(1, panel.Merge.Unresolved);
		window.Key(Key.Y, RawInputModifiers.Control);
		Assert.Contains("two other", panel.ResultDocument.Text);
		Assert.Equal(0, panel.Merge.Unresolved);
	});

	[Fact]
	public Task TypingInAConflictSettlesIt() => Stage.Run(() =>
	{
		var (window, panel) = Open();
		panel.ResultPane.Editor.TextArea.Caret.Offset = "one\ntwo".Length;
		window.Type(" by hand");
		Assert.StartsWith("one\ntwo by hand\nthree\n", panel.ResultDocument.Text);
		Assert.Equal(0, panel.Merge.Unresolved);
		Assert.Contains(panel.ResultPane.Blocks, block => block.Tone == Tone.Edited && block.Start == 1);

		// Typing where nobody changed anything is marked as typed too.
		panel.ResultPane.Editor.TextArea.Caret.Offset = panel.ResultDocument.Text.IndexOf("six", StringComparison.Ordinal);
		window.Type("my ");
		Assert.Contains(panel.ResultPane.Blocks, block => block.Tone == Tone.Edited && block.Start == 5 && block.Count == 1);
		window.Key(Key.Z, RawInputModifiers.Control);
		window.Key(Key.Z, RawInputModifiers.Control);
		Assert.Equal(1, panel.Merge.Unresolved);
	});

	/// <summary>Undo puts back which conflict each line belongs to, not only the text, so later choices go where they
	/// should.</summary>
	[Theory]
	[InlineData("typed")]
	[InlineData("backspace")]
	[InlineData("everything")]
	public Task UndoingAnEditPutsTheMergeBack(string edit) => Stage.Run(() =>
	{
		var (window, panel) = Open();
		var before = panel.ResultDocument.Text;
		var area = panel.ResultPane.Editor.TextArea;
		area.Focus();
		area.Caret.Offset = "one\n".Length;

		switch (edit)
		{
			case "typed":
				window.Type("x");
				break;
			case "backspace":
				window.Key(Key.Back);
				break;
			default:
				window.Key(Key.A, RawInputModifiers.Control);
				window.Key(Key.Delete);
				Assert.Equal("", panel.ResultDocument.Text);
				break;
		}

		Assert.NotEqual(before, panel.ResultDocument.Text);
		window.Key(Key.Z, RawInputModifiers.Control);
		Assert.Equal(before, panel.ResultDocument.Text);
		Assert.Equal(1, panel.Merge.Unresolved);
		window.Key(Key.Y, RawInputModifiers.Control);
		window.Key(Key.Z, RawInputModifiers.Control);
		Assert.Equal(1, panel.Merge.Unresolved);
		panel.Choose(panel.Merge.Chunks.ToList().FindIndex(chunk => chunk.Kind == ChunkKind.Conflict), Resolution.YoursThenTheirs);
		Assert.Equal("one\ntwo mine\ntwo other\nthree\nfour theirs\nfive\nsix\nseven mine\n", panel.ResultDocument.Text);
	});

	/// <summary>Any mix of typing, choices and switched views can be undone back to the start and done again, with every
	/// chunk where it was at each step.</summary>
	[Fact]
	public Task UndoAndRedoRetraceEveryStep() => Stage.Run(() =>
	{
		var random = new Random(11);

		static string Describe(MergePanel panel)
		{
			var merge = panel.Merge;
			var chunks = Enumerable.Range(0, merge.Chunks.Count).Select(chunk => $"{merge.Tracker.Start(chunk)}+{merge.Tracker.Length(chunk)} {merge.StateOf(chunk)} {merge.IsResolved(chunk)}");
			return $"{merge.Markers}\n{string.Join('\n', chunks)}\n{panel.ResultDocument.Text}";
		}

		for (var round = 0; round < 12; round++)
		{
			var (window, panel) = Open();
			var document = panel.ResultDocument;
			var steps = new List<string> { Describe(panel) };

			for (var step = 0; step < 25; step++)
			{
				switch (random.Next(5))
				{
					case 0:
						panel.Choose(random.Next(panel.Merge.Chunks.Count), new[] { Resolution.Base, Resolution.Yours, Resolution.Theirs, Resolution.YoursThenTheirs }[random.Next(4)]);
						break;
					case 1:
						panel.SetUnified(!panel.IsUnified);
						break;
					default:
						var offset = random.Next(document.TextLength + 1);
						var removed = random.Next(Math.Min(15, document.TextLength - offset) + 1);
						document.Replace(offset, removed, new[] { "", "x", "typed\n", "\n" }[random.Next(4)]);
						break;
				}

				Assert.Equal(document.TextLength, panel.Merge.Tracker.TextLength);

				if (Describe(panel) != steps[^1])
				{
					steps.Add(Describe(panel));
				}
			}

			var seen = new List<string> { Describe(panel) };

			while (document.UndoStack.CanUndo)
			{
				document.UndoStack.Undo();
				seen.Add(Describe(panel));
			}

			Assert.Equal(steps[0], seen[^1]);
			Assert.All(steps, step => Assert.Contains(step, seen));

			while (document.UndoStack.CanRedo)
			{
				document.UndoStack.Redo();
			}

			Assert.Equal(steps[^1], Describe(panel));
			Stage.Settle();
		}
	});

	/// <summary>Where both sides only added lines, there is nothing in the result to type over, so typing there is a new
	/// line and the conflict waits.</summary>
	[Fact]
	public Task TypingBesideAConflictLeavesItOpen() => Stage.Run(() =>
	{
		var (window, panel) = Open(new MergeRequest("notes.txt", Stage.File("b", "a\nb\n"), Stage.File("y", "a\nmine\nb\n"), Stage.File("t", "a\nother\nb\n"),
			new MergeLabels("base", "yours", "theirs"), _ => Task.FromResult<string?>(null)));
		panel.ResultPane.Editor.TextArea.Focus();
		panel.ResultPane.Editor.TextArea.Caret.Offset = 2;
		window.Type("note");
		window.Key(Key.Enter);
		Assert.Equal(1, panel.Merge.Unresolved);
		window.Key(Key.D3, RawInputModifiers.Alt);
		Assert.Equal("a\nmine\nother\nnote\nb\n", panel.ResultDocument.Text);
		Assert.Equal(0, panel.Merge.Unresolved);
	});

	[Fact]
	public Task SwitchingViewsKeepsEveryDecision() => Stage.Run(() =>
	{
		var (window, panel) = Open(Request(yours: kYours.Replace("five", "five mine")));
		var split = panel.ResultDocument.Text;
		window.Key(Key.OemPipe, RawInputModifiers.Control);
		Assert.True(panel.IsUnified);
		Assert.False(panel.YoursPane.IsVisible);
		Assert.StartsWith("one\n<<<<<<< yours\ntwo mine\n||||||| base\ntwo\n=======\ntwo other\n>>>>>>> theirs\nthree\n", panel.ResultDocument.Text);
		Assert.Equal(1, panel.Merge.Unresolved);
		var lens = Assert.Single(panel.Lenses.Items);
		Assert.Equal(1, lens.Line);

		// Its buttons settle it in place.
		var buttons = panel.Lenses.GetVisualDescendants().OfType<Button>().ToList();
		window.Click(buttons.Single(button => (string?)button.Content == "Theirs"));
		Assert.StartsWith("one\ntwo other\nthree\n", panel.ResultDocument.Text);
		Assert.Empty(panel.Lenses.Items);
		window.Key(Key.Z, RawInputModifiers.Control);
		Assert.Equal(1, panel.Merge.Unresolved);
		window.Key(Key.OemPipe, RawInputModifiers.Control);
		Assert.Equal(split, panel.ResultDocument.Text);

		// Undoing the switches goes back through them.
		window.Key(Key.Z, RawInputModifiers.Control);
		Assert.True(panel.IsUnified);
		Assert.False(panel.YoursPane.IsVisible);
	});

	[Fact]
	public Task SavingWithOpenConflictsAsksFirst() => Stage.Run(async () =>
	{
		byte[]? saved = null;
		var (window, panel) = Open(Request(bytes =>
		{
			saved = bytes;
			return Task.FromResult<string?>(null);
		}));
		window.Key(Key.S, RawInputModifiers.Control);
		Assert.Null(saved);
		Assert.Contains("1 conflict still needs", panel.NoticeText);
		Assert.Contains("<<<<<<< yours\ntwo mine\n", panel.TextWithMarkers());
		window.Key(Key.D1, RawInputModifiers.Alt);
		Assert.Equal("", panel.NoticeText);
		window.Key(Key.S, RawInputModifiers.Control);
		await Task.Yield();
		Stage.Settle();
		Assert.Equal("one\ntwo mine\nthree\nfour theirs\nfive\nsix\nseven mine\n", Encoding.UTF8.GetString(saved!));
		Assert.Equal(MergeOutcome.Saved, window.Outcome);
		Assert.False(window.IsVisible);
	});

	[Fact]
	public Task AFailedSaveKeepsTheWindow() => Stage.Run(async () =>
	{
		var (window, panel) = Open(Request(_ => Task.FromResult<string?>("The file changed.")));
		window.Key(Key.D1, RawInputModifiers.Alt);
		window.Key(Key.S, RawInputModifiers.Control);
		await Task.Yield();
		Stage.Settle();
		Assert.Equal("The file changed.", panel.NoticeText);
		Assert.True(window.IsVisible);
		Assert.Equal(MergeOutcome.NotSaved, window.Outcome);
	});

	[Fact]
	public Task ClosingWithDecisionsMadeAsksFirst() => Stage.Run(() =>
	{
		var (window, panel) = Open();
		window.Key(Key.D1, RawInputModifiers.Alt);
		window.Close();
		Stage.Settle();
		Assert.True(window.IsVisible);
		Assert.Contains("isn't saved", panel.NoticeText);

		var (untouched, _) = Open();
		untouched.Key(Key.Escape);
		Assert.False(untouched.IsVisible);
	});

	[Fact]
	public Task LineEndingsAndTheByteOrderMarkSurvive() => Stage.Run(async () =>
	{
		byte[]? saved = null;
		byte[] mark = [0xEF, 0xBB, 0xBF];
		var yours = TextFile.FromBytes("y", [.. mark, .. Encoding.UTF8.GetBytes(kYours.ReplaceLineEndings("\r\n"))]);
		var (window, _) = Open(Request(bytes =>
		{
			saved = bytes;
			return Task.FromResult<string?>(null);
		}) with { Yours = yours });
		window.Key(Key.D3, RawInputModifiers.Alt);
		window.Key(Key.S, RawInputModifiers.Control);
		await Task.Yield();
		Stage.Settle();
		Assert.Equal([.. mark, .. Encoding.UTF8.GetBytes("one\r\ntwo mine\r\ntwo other\r\nthree\r\nfour theirs\r\nfive\r\nsix\r\nseven mine\r\n")], saved!);
	});

	/// <summary>A stray byte in one version must not change how the others' text is written.</summary>
	[Fact]
	public Task AStrayByteIsKeptAndNothingIsEncodedTwice() => Stage.Run(async () =>
	{
		byte[]? saved = null;
		byte[] stray = [(byte)'x', 0xE9, (byte)'\n'];
		var (window, _) = Open(new MergeRequest("notes.txt",
			TextFile.FromBytes("b", [.. stray, .. "a\nb\n"u8]), TextFile.FromBytes("y", [.. stray, .. "a\nb\n"u8]), TextFile.FromBytes("t", "x\na\ncaf\u00e9 \u65e5\n"u8.ToArray()),
			new MergeLabels("base", "yours", "theirs"),
			bytes =>
			{
				saved = bytes;
				return Task.FromResult<string?>(null);
			}));
		window.Key(Key.S, RawInputModifiers.Control);
		await Task.Yield();
		Stage.Settle();
		Assert.Equal("x\na\ncaf\u00e9 \u65e5\n"u8.ToArray(), saved!);
	});

	[Fact]
	public Task SavingWithMarkersIsNotMerged() => Stage.Run(async () =>
	{
		byte[]? saved = null;
		var (window, panel) = Open(Request(bytes =>
		{
			saved = bytes;
			return Task.FromResult<string?>(null);
		}) with { MarkersNote = "Fix them later." });
		window.Key(Key.S, RawInputModifiers.Control);
		Assert.EndsWith("Fix them later.", panel.NoticeText);
		window.Click(panel.GetVisualDescendants().OfType<Button>().Single(button => button.Content as string == "Save with conflict markers"));
		await Task.Yield();
		Stage.Settle();
		Assert.Contains("<<<<<<< yours\ntwo mine\n", Encoding.UTF8.GetString(saved!));
		Assert.Equal(MergeOutcome.SavedWithMarkers, window.Outcome);
	});

	[Fact]
	public Task ABinaryFileIsAChoiceOfTwo() => Stage.Run(async () =>
	{
		byte[]? saved = null;
		byte[] theirs = [1, 0, 3];
		var (window, panel) = Open(Request(bytes =>
		{
			saved = bytes;
			return Task.FromResult<string?>(null);
		}) with { Theirs = TextFile.FromBytes("t", theirs) });
		Assert.True(panel.IsBinary);
		window.Click(panel.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "TakeTheirs"));
		await Task.Yield();
		Stage.Settle();
		Assert.Equal(theirs, saved);
	});

	[Fact]
	public Task PanesScrollTogetherAndReachBothEnds() => Stage.Run(() =>
	{
		var (window, panel) = Open(Samples.Merge());
		CodePane[] panes = [panel.YoursPane, panel.ResultPane, panel.TheirsPane];
		var over = panel.TheirsPane.TranslatePoint(new(200, 300), window)!.Value;

		for (var tick = 0; tick < 200; tick++)
		{
			window.MouseWheel(over, new(0, -1));
		}

		Stage.Settle();
		Assert.All(panes, pane => Assert.InRange(pane.Offset, pane.MaxOffset - 2, pane.MaxOffset + 2));

		// Halfway, the line in the middle of one is the same line in the others.
		for (var tick = 0; tick < 12; tick++)
		{
			window.MouseWheel(over, new(0, 1));
		}

		Stage.Settle();
		var middles = panes.Select(pane => pane.Document.GetText(pane.Document.GetLineByNumber((int)pane.LineAt(pane.Offset + pane.ViewHeight / 2) + 1))).ToList();
		Assert.All(middles, line => Assert.Equal(middles[0], line));

		for (var tick = 0; tick < 200; tick++)
		{
			window.MouseWheel(over, new(0, 1));
		}

		Stage.Settle();
		Assert.All(panes, pane => Assert.Equal(0, pane.Offset));
	});
}
