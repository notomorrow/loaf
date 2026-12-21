using Xunit;

namespace Loaf.Diff.Tests;

public sealed class DocumentTests
{
	private const string kBase = "one\ntwo\nthree\nfour\nfive\nsix\nseven\n";
	private const string kYours = "ONE\ntwo\nthree\nmine\nfive\nsix\nseven\n";
	private const string kTheirs = "one\ntwo\nthree\nother\nfive\nsix\nSEVEN\n";

	/// <summary>A document with its text in a plain string, edited as the editor would.</summary>
	private sealed class Editor(MergeDocument document)
	{
		public string Text { get; private set; } = document.InitialText;

		public void Edit(int offset, int removed, string inserted)
		{
			Text = Text.Remove(offset, removed).Insert(offset, inserted);
			document.Changed(offset, removed, inserted.Length, Text.Substring);
		}

		public void Choose(int chunk, Resolution resolution)
		{
			var (offset, removed, text) = document.Put(chunk, resolution, Text.Substring);
			Replace(offset, removed, text);
		}

		public void SetMarkers(bool markers) => document.SetMarkers(markers, (offset, length) => Text.Substring(offset, length), Replace);

		private void Replace(int offset, int removed, string text) => Text = Text.Remove(offset, removed).Insert(offset, text);

		public string Of(int chunk) => Text.Substring(document.Tracker.Start(chunk), document.Tracker.Length(chunk));
	}

	private static (MergeDocument Document, Editor Editor, int Conflict) Open(bool markers = false)
	{
		var document = new MergeDocument(TextMerge.Merge(kBase, kYours, kTheirs), markers: markers);
		var conflict = document.Chunks.ToList().FindIndex(chunk => chunk.Kind == ChunkKind.Conflict);
		return (document, new Editor(document), conflict);
	}

	[Fact]
	public void ChangesGoInAndTheConflictWaits()
	{
		var (document, editor, conflict) = Open();
		Assert.Equal("ONE\ntwo\nthree\nfour\nfive\nsix\nSEVEN\n", editor.Text);
		Assert.Equal(1, document.Unresolved);
		Assert.Equal(Resolution.Unresolved, document.StateOf(conflict));
	}

	[Fact]
	public void ChoosingASideResolves()
	{
		var (document, editor, conflict) = Open();
		editor.Choose(conflict, Resolution.TheirsThenYours);
		Assert.Equal("ONE\ntwo\nthree\nother\nmine\nfive\nsix\nSEVEN\n", editor.Text);
		Assert.Equal(0, document.Unresolved);
	}

	[Fact]
	public void TypingResolvesAndUndoingItUnresolves()
	{
		var (document, editor, conflict) = Open();
		var at = document.Tracker.Start(conflict);
		editor.Edit(at, 4, "4");
		Assert.Equal(Resolution.Edited, document.StateOf(conflict));
		editor.Edit(at, 1, "four");
		Assert.Equal(Resolution.Unresolved, document.StateOf(conflict));
		editor.Edit(at, 4, "mine");
		Assert.Equal(Resolution.Yours, document.StateOf(conflict));
	}

	[Fact]
	public void KeepingBaseNeedsSayingSo()
	{
		var (document, _, conflict) = Open();
		document.Accept(conflict);
		Assert.Equal(0, document.Unresolved);
	}

	[Fact]
	public void MarkersSwitchBothWays()
	{
		var (document, editor, conflict) = Open();
		var before = editor.Text;

		foreach (var markers in new[] { true, false })
		{
			editor.SetMarkers(markers);
			Assert.Equal(markers, editor.Text.Contains("<<<<<<< yours\nmine\n||||||| base\nfour\n=======\nother\n>>>>>>> theirs\n"));
			Assert.Equal(1, document.Unresolved);
		}

		Assert.Equal(before, editor.Text);
	}

	[Fact]
	public void TypingAtAnEmptyConflictLeavesItOpen()
	{
		var document = new MergeDocument(TextMerge.Merge("a\nb\n", "a\nmine\nb\n", "a\nother\nb\n"));
		var editor = new Editor(document);
		var conflict = document.Chunks.ToList().FindIndex(chunk => chunk.Kind == ChunkKind.Conflict);
		Assert.Equal(0, document.Tracker.Length(conflict));
		editor.Edit(document.Tracker.Start(conflict), 0, "new\n");
		Assert.Equal(1, document.Unresolved);
		editor.Choose(conflict, Resolution.YoursThenTheirs);
		Assert.Equal("a\nmine\nother\nnew\nb\n", editor.Text);
		Assert.Equal(0, document.Unresolved);
	}

	/// <summary>Lines typed beside a conflict's own don't settle it, and stay when it is settled.</summary>
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void LinesTypedBesideAConflictStay(bool markers)
	{
		var (document, editor, conflict) = Open(markers);
		editor.Edit(document.Tracker.Start(conflict), 0, "above\n");
		Assert.Equal("above\n", editor.Of(conflict)[..6]);
		Assert.Equal(1, document.Unresolved);
		Assert.Equal(!markers, document.CanAccept(conflict));

		editor.SetMarkers(!markers);
		Assert.Equal(!markers, editor.Of(conflict).StartsWith("above\n<<<<<<< yours\nmine\n", StringComparison.Ordinal));
		Assert.Equal(1, document.Unresolved);

		editor.Choose(conflict, Resolution.Theirs);
		Assert.Equal("ONE\ntwo\nthree\nabove\nother\nfive\nsix\nSEVEN\n", editor.Text);
		Assert.Equal(Resolution.Theirs, document.StateOf(conflict));
	}

	/// <summary>A file that is one conflict from top to bottom has nowhere else to put what is typed.</summary>
	[Fact]
	public void LinesTypedInAFileThatIsAllConflictStay()
	{
		var document = new MergeDocument(TextMerge.Merge("", "mine\n", "other\n"));
		var editor = new Editor(document);
		editor.Edit(0, 0, "typed\n");
		Assert.Equal(1, document.Unresolved);
		editor.Choose(0, Resolution.Yours);
		Assert.Equal("typed\nmine\n", editor.Text);
		Assert.Equal(0, document.Unresolved);
	}

	/// <summary>A line break put back at the end of the line before a conflict goes back to that line.</summary>
	[Fact]
	public void TypingInTheMiddleOfALineStaysWithThatLine()
	{
		var (document, editor, conflict) = Open();
		var at = document.Tracker.Start(conflict);
		editor.Edit(at - 1, 1, "");
		editor.Edit(at - 1, 0, "\n");
		Assert.Equal(1, document.Unresolved);
		Assert.Equal(Resolution.Unresolved, document.StateOf(conflict));
		editor.Choose(conflict, Resolution.Yours);
		Assert.Equal("ONE\ntwo\nthree\nmine\nfive\nsix\nSEVEN\n", editor.Text);
	}

	[Fact]
	public void AnEditInsideMarkersIsStillAConflict()
	{
		var (document, editor, conflict) = Open(markers: true);
		var at = editor.Text.IndexOf("mine", StringComparison.Ordinal);
		editor.Edit(at, 4, "ours");
		Assert.Equal(Resolution.Edited, document.StateOf(conflict));
		Assert.Equal(1, document.Unresolved);
		editor.Edit(document.Tracker.Start(conflict), document.Tracker.Length(conflict), "ours\n");
		Assert.Equal(0, document.Unresolved);
	}

	[Fact]
	public void ASnapshotPutsEverythingBack()
	{
		var (document, editor, conflict) = Open();
		var before = document.Save();
		var text = editor.Text;
		editor.Choose(conflict, Resolution.YoursThenTheirs);
		document.Restore(before);
		Assert.Equal(1, document.Unresolved);
		Assert.Equal(text.Length, document.Tracker.TextLength);
	}

	/// <summary>Whatever is typed anywhere, and whichever way the conflicts are shown, a choice never drops typed lines.</summary>
	[Fact]
	public void ChoicesNeverDropWhatWasTyped()
	{
		var random = new Random(4);

		for (var round = 0; round < 3000; round++)
		{
			var @base = Texts.Random(random, 4 + random.Next(10), 12);
			var document = new MergeDocument(TextMerge.Merge(@base, Texts.Mutate(random, @base, 3), Texts.Mutate(random, @base, 3)), markers: random.Next(2) == 0);
			var editor = new Editor(document);
			var typed = new List<string>();

			for (var step = 0; step < 6; step++)
			{
				var chunk = random.Next(Math.Max(1, document.Chunks.Count));

				if (document.Chunks.Count == 0)
				{
					break;
				}

				if (random.Next(4) == 0)
				{
					editor.SetMarkers(!document.Markers);
				}
				else if (!document.IsResolved(chunk))
				{
					// Above an open conflict, then the conflict is settled.
					var line = $"typed {step}";
					editor.Edit(document.Tracker.Start(chunk), 0, line + "\n");
					typed.Add(line);
					Assert.False(document.IsResolved(chunk));
					editor.Choose(chunk, random.Next(2) == 0 ? Resolution.Yours : Resolution.Theirs);
				}

				Assert.All(typed, line => Assert.Contains(line, editor.Text));
				Assert.Equal(editor.Text, string.Concat(Enumerable.Range(0, document.Chunks.Count).Select(editor.Of)));
			}
		}
	}

	[Fact]
	public void ChunksKeepUpWithRandomEdits()
	{
		var random = new Random(9);

		for (var round = 0; round < 2000; round++)
		{
			var @base = Texts.Random(random, 5 + random.Next(15), 30);
			var document = new MergeDocument(TextMerge.Merge(@base, Texts.Mutate(random, @base, 3), Texts.Mutate(random, @base, 3)));
			var editor = new Editor(document);

			for (var edit = 0; edit < 12; edit++)
			{
				if (random.Next(3) == 0 && document.Chunks.Count > 0)
				{
					var chunk = random.Next(document.Chunks.Count);
					editor.Choose(chunk, random.Next(2) == 0 ? Resolution.Yours : Resolution.Theirs);
				}
				else
				{
					var offset = random.Next(editor.Text.Length + 1);
					var removed = random.Next(Math.Min(20, editor.Text.Length - offset) + 1);
					var before = Enumerable.Range(0, document.Chunks.Count).Select(editor.Of).ToList();
					editor.Edit(offset, removed, new string('x', random.Next(4)));
					Assert.Equal(before.Count, document.Chunks.Count);
				}

				Assert.Equal(editor.Text.Length, document.Tracker.TextLength);
				Assert.Equal(editor.Text, string.Concat(Enumerable.Range(0, document.Chunks.Count).Select(editor.Of)));
			}
		}
	}
}
