using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Threading;
using AvaloniaEdit.Document;
using Loaf.Diff;
using Loaf.Services;

namespace Loaf.Compare;

/// <summary>A three-way merge to settle.</summary>
/// <param name="Name">The file's name or path, for the window's title and to colour the code.</param>
/// <param name="Labels">What the three versions are, such as a change number each.</param>
/// <param name="SaveAsync">Puts the merged bytes where they go. Returns what went wrong, or null.</param>
/// <param name="MarkersNote">What happens to a file saved with conflict markers in it, to say before it is.</param>
public sealed record MergeRequest(string Name, TextFile Base, TextFile Yours, TextFile Theirs, MergeLabels Labels, Func<byte[], Task<string?>> SaveAsync, string MarkersNote = "");

/// <summary>How a merge window ended.</summary>
public enum MergeOutcome
{
	NotSaved,
	Saved,

	/// <summary>Written with conflict markers around what is still open, so the file isn't merged yet.</summary>
	SavedWithMarkers,
}

/// <summary>
/// A three-way merge: yours on the left, theirs on the right and the result between them, a real editor. Each block on
/// a side has a tick that says whether it is in the result, and a line's colour in the result is the side it came from.
/// The unified view is the result alone, with open conflicts between markers.
/// </summary>
public sealed partial class MergePanel : UserControl, IComparePanel
{
	private const int kYours = 0;
	private const int kResult = 1;
	private const int kTheirs = 2;
	private const int kBase = 3;

	private readonly MergeRequest mRequest;
	private readonly CompareSettings mSettings;
	private readonly CodePane[] mPanes = [new(), new(), new(), new()];
	private readonly PaneLink mYoursLink;
	private readonly PaneLink mTheirsLink;
	private readonly LensLayer mLenses;
	private readonly ScrollSync mSync;
	private readonly MergeDocument mMerge;
	private readonly TextDocument mText;

	/// <summary>Per pane, each chunk's lines. The result's are worked out again after every edit.</summary>
	private readonly (int Start, int Count)[][] mLines;

	/// <summary>The words each side changed, which never change themselves.</summary>
	private readonly List<PaneWord> mYoursWords = [];
	private readonly List<PaneWord> mTheirsWords = [];

	private int mCurrent = -1;
	private bool mbOwnEdit;
	private bool mbQueued;

	/// <summary>The notice is about conflicts still open, and goes when the last one is settled.</summary>
	private bool mbAskedAboutOpen;

	public MergePanel(MergeRequest request, CompareSettings settings)
	{
		InitializeComponent();
		var files = TextFile.Align(request.Base, request.Yours, request.Theirs);
		mRequest = request = request with { Base = files[0], Yours = files[1], Theirs = files[2] };
		mSettings = settings;
		IsBinary = request.Base.IsBinary || request.Yours.IsBinary || request.Theirs.IsBinary;
		var merge = IsBinary ? TextMerge.Merge("", "", "") : TextMerge.Merge(request.Base.Text, request.Yours.Text, request.Theirs.Text);
		mMerge = new MergeDocument(merge, request.Labels, settings.MergeUnified);
		mText = new TextDocument(mMerge.InitialText);
		mText.UndoStack.ClearAll();
		var chunks = mMerge.Chunks;
		mLines =
		[
			[.. chunks.Select(chunk => (chunk.YoursStart, chunk.YoursCount))],
			new (int, int)[chunks.Count],
			[.. chunks.Select(chunk => (chunk.TheirsStart, chunk.TheirsCount))],
			[.. chunks.Select(chunk => (chunk.BaseStart, chunk.BaseCount))],
		];

		var scope = Previews.ScopeFor(request.Name);
		YoursPane.Show(new TextDocument(request.Yours.Text), scope, read_only: true);
		ResultPane.Show(mText, scope, read_only: false);
		TheirsPane.Show(new TextDocument(request.Theirs.Text), scope, read_only: true);
		BasePane.Show(new TextDocument(request.Base.Text), scope, read_only: true);
		mYoursLink = new PaneLink(YoursPane, ResultPane);
		mTheirsLink = new PaneLink(ResultPane, TheirsPane);
		mLenses = new LensLayer(ResultPane);
		var overview = new OverviewBar(ResultPane);
		Control[] columns = [YoursPane, mYoursLink, ResultPane, mTheirsLink, TheirsPane, overview];

		for (var column = 0; column < columns.Length; column++)
		{
			Grid.SetColumn(columns[column], column);
			Panes.Children.Add(columns[column]);
		}

		Grid.SetColumn(mLenses, 2);
		Panes.Children.Add(mLenses);
		Grid.SetColumn(YoursTitle, 0);
		Grid.SetColumn(ResultTitle, 2);
		Grid.SetColumn(TheirsTitle, 4);
		Grid.SetRow(BasePane, 1);
		BaseGrid.Children.Add(BasePane);
		mSync = new ScrollSync(mPanes, MapLine);
		overview.Touched += mSync.Lead;
		CollectWords();

		YoursText.Text = request.Labels.Yours == "yours" ? "" : request.Labels.Yours;
		TheirsText.Text = request.Labels.Theirs == "theirs" ? "" : request.Labels.Theirs;
		BaseText.Text = request.Labels.Base == "base" ? "what both sides started from" : request.Labels.Base;
		ResultText.Text = "edit it as you like";

		mText.Changed += OnTextEdited;
		mText.TextChanged += (_, _) => QueueUpdate();
		mYoursLink.Pressed += (chunk, _) => Toggle(chunk, MergeSide.Yours);
		mTheirsLink.Pressed += (chunk, _) => Toggle(chunk, MergeSide.Theirs);

		foreach (var pane in mPanes)
		{
			pane.BlockPressed += SetCurrent;
		}

		PreviousButton.Click += (_, _) => Go(-1);
		NextButton.Click += (_, _) => Go(1);
		AllYours.Click += (_, _) => ChooseAll(Resolution.Yours);
		AllTheirs.Click += (_, _) => ChooseAll(Resolution.Theirs);
		BaseButton.Click += (_, _) => SetShowBase(BaseButton.IsChecked == true);
		SplitButton.Click += (_, _) => SetUnified(false);
		UnifiedButton.Click += (_, _) => SetUnified(true);
		SaveButton.Click += (_, _) => Save();
		KeepYours.Click += (_, _) => _ = FinishAsync(request.Yours.Bytes, MergeOutcome.Saved);
		TakeTheirs.Click += (_, _) => _ = FinishAsync(request.Theirs.Bytes, MergeOutcome.Saved);

		if (IsBinary)
		{
			BinaryText.Text = $"This is a binary file, so there are no lines to merge. Yours is {Fmt.Bytes((ulong)request.Yours.Bytes.Length)} and theirs is {Fmt.Bytes((ulong)request.Theirs.Bytes.Length)}. Pick the one to keep.";
			Binary.IsVisible = true;
			Panes.IsVisible = Decision.IsVisible = Titles.IsVisible = SaveButton.IsVisible = AllButton.IsVisible = BaseButton.IsVisible = false;
			SplitButton.IsEnabled = UnifiedButton.IsEnabled = PreviousButton.IsEnabled = NextButton.IsEnabled = false;
		}

		mCurrent = FirstToLookAt();
		ApplyView();
	}

	protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
	{
		base.OnAttachedToVisualTree(e);
		ActualThemeVariantChanged += OnThemeChanged;
		Update();
	}

	protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
	{
		ActualThemeVariantChanged -= OnThemeChanged;
		base.OnDetachedFromVisualTree(e);
	}

	/// <summary>The colours come from the theme, so they are worked out again with it.</summary>
	private void OnThemeChanged(object? sender, EventArgs e) => Update();

	public Control View => this;

	public string Title => $"{Fmt.FileName(mRequest.Name)} · merge · Loaf";

	public event Action? TitleChanged
	{
		add { }
		remove { }
	}

	public event Action? CloseRequested;

	/// <summary>Raised once the merge is saved.</summary>
	public event Action? Saved;

	/// <summary>How the merge ended, NotSaved until it is saved.</summary>
	public MergeOutcome Outcome { get; private set; }

	public bool IsBinary { get; }

	public bool IsUnified => mMerge.Markers;

	public MergeDocument Merge => mMerge;

	public TextDocument ResultDocument => mText;

	public CodePane YoursPane => mPanes[kYours];

	public CodePane ResultPane => mPanes[kResult];

	public CodePane TheirsPane => mPanes[kTheirs];

	public CodePane BasePane => mPanes[kBase];

	public PaneLink YoursLink => mYoursLink;

	public PaneLink TheirsLink => mTheirsLink;

	public LensLayer Lenses => mLenses;

	/// <summary>The chunk the window is on, or -1.</summary>
	public int Current => mCurrent;

	private IReadOnlyList<MergeChunk> Chunks => mMerge.Chunks;

	/// <summary>Whether a chunk still wants a person: an open conflict, or a word merge nobody has checked.</summary>
	private bool WantsLook(int chunk) => !mMerge.IsResolved(chunk) || (mMerge.StateOf(chunk) == Resolution.Words && !mMerge.IsAccepted(chunk));

	private int FirstToLookAt()
	{
		var all = Enumerable.Range(0, Chunks.Count).ToList();
		return all.Cast<int?>().FirstOrDefault(chunk => !mMerge.IsResolved(chunk!.Value))
			?? all.Cast<int?>().FirstOrDefault(chunk => WantsLook(chunk!.Value))
			?? all.Cast<int?>().FirstOrDefault(chunk => Chunks[chunk!.Value].IsChange)
			?? -1;
	}

	public void OnShown()
	{
		if (!IsBinary)
		{
			ResultPane.Editor.TextArea.Focus();
			RevealCurrent();
		}
	}

	/// <summary>Whose lines a chunk's text in the result has.</summary>
	private (bool Yours, bool Theirs) SidesIn(int chunk) => mMerge.StateOf(chunk) switch
	{
		Resolution.Yours => (true, Chunks[chunk].Kind == ChunkKind.Both),
		Resolution.Theirs => (false, true),
		Resolution.YoursThenTheirs or Resolution.TheirsThenYours or Resolution.Words => (true, true),
		_ => (false, false),
	};

	private void CollectWords()
	{
		foreach (var chunk in Chunks)
		{
			foreach (var (side, words) in new[] { (MergeSide.Yours, mYoursWords), (MergeSide.Theirs, mTheirsWords) })
			{
				if (!chunk.Changes(side))
				{
					continue;
				}

				var (_, changed) = WordDiff.Compute(mMerge.Merge.Base, chunk.BaseStart, chunk.BaseCount, mMerge.Merge.Text(side), chunk.StartIn(side), chunk.CountIn(side));
				var tone = chunk.Kind == ChunkKind.Both ? Tone.Both : side == MergeSide.Yours ? Tone.Yours : Tone.Theirs;
				words.AddRange(changed.Select(span => new PaneWord(span, tone)));
			}
		}
	}

	// ---- Edits

	/// <summary>Follows typing in the result.</summary>
	private void OnTextEdited(object? sender, DocumentChangeEventArgs e)
	{
		// Undoing and redoing put the merge back as it was with the marks below. The text alone can't say which chunk
		// each piece of it came from.
		if (mbOwnEdit || !mText.UndoStack.AcceptChanges)
		{
			return;
		}

		var before = mMerge.Save();
		var (first, last) = mMerge.Changed(e.Offset, e.RemovalLength, e.InsertionLength, mText.GetText);

		if (first <= last)
		{
			mText.UndoStack.Push(new Mark(mMerge, before.Slice(first, last), mMerge.Save().Slice(first, last)));
		}
	}

	/// <summary>Puts how the merge stood back when an edit is undone, and forward when it is done again.</summary>
	private sealed class Mark(MergeDocument merge, MergeDocument.Snapshot? before, MergeDocument.Snapshot? after) : IUndoableOperation
	{
		public void Undo()
		{
			if (before is not null)
			{
				merge.Restore(before);
			}
		}

		public void Redo()
		{
			if (after is not null)
			{
				merge.Restore(after);
			}
		}
	}

	/// <summary>Runs edits of whole chunks as one step to undo.</summary>
	private void EditChunks(Action edit)
	{
		mbOwnEdit = true;

		try
		{
			using (mText.RunUpdate())
			{
				mText.UndoStack.Push(new Mark(mMerge, mMerge.Save(), null));
				edit();
				mText.UndoStack.Push(new Mark(mMerge, null, mMerge.Save()));
			}
		}
		finally
		{
			mbOwnEdit = false;
		}

		Update();
	}

	private void Put(int chunk, Resolution resolution)
	{
		var (offset, removed, text) = mMerge.Put(chunk, resolution, mText.GetText);
		mText.Replace(offset, removed, text);
	}

	/// <summary>Puts one choice in the result for a chunk.</summary>
	public void Choose(int chunk, Resolution resolution)
	{
		if (chunk >= 0)
		{
			mCurrent = chunk;
			EditChunks(() => Put(chunk, resolution));
		}
	}

	private void ChooseAll(Resolution resolution)
	{
		EditChunks(() =>
		{
			for (var chunk = 0; chunk < Chunks.Count; chunk++)
			{
				if (!mMerge.IsResolved(chunk))
				{
					Put(chunk, resolution);
				}
			}
		});
	}

	/// <summary>
	/// Takes a side's lines into the result for a chunk, or out of it. With the other side's already in, both are: merged
	/// by word where they can be, or else in the order they were taken.
	/// </summary>
	public void Toggle(int chunk, MergeSide side)
	{
		var item = Chunks[chunk];
		var (yours, theirs) = SidesIn(chunk);
		var is_in = side == MergeSide.Yours ? yours : theirs;
		var other_in = side == MergeSide.Yours ? theirs : yours;
		var own = side == MergeSide.Yours ? Resolution.Yours : Resolution.Theirs;
		var other = side == MergeSide.Yours ? Resolution.Theirs : Resolution.Yours;

		if (item.Kind != ChunkKind.Conflict)
		{
			Choose(chunk, is_in ? Resolution.Base : item.Kind == ChunkKind.Theirs ? Resolution.Theirs : Resolution.Yours);
		}
		else if (is_in)
		{
			Choose(chunk, other_in ? other : Resolution.Unresolved);
		}
		else if (other_in)
		{
			Choose(chunk, item.WordMerge is not null ? Resolution.Words : side == MergeSide.Yours ? Resolution.TheirsThenYours : Resolution.YoursThenTheirs);
		}
		else
		{
			Choose(chunk, own);
		}
	}

	/// <summary>Marks what the window is on as checked, a word merge or lines typed by hand, and goes on to the next thing
	/// to look at.</summary>
	public void AcceptCurrent()
	{
		if (mCurrent >= 0 && mMerge.CanAccept(mCurrent))
		{
			mMerge.Accept(mCurrent);
			Update();
		}

		var next = Enumerable.Range(1, Chunks.Count).Select(step => (mCurrent + step) % Chunks.Count).Cast<int?>().FirstOrDefault(chunk => WantsLook(chunk!.Value));

		if (next is { } chunk)
		{
			SetCurrent(chunk);
			RevealCurrent();
		}
	}

	// ---- Views

	public void SetUnified(bool unified)
	{
		if (unified != mMerge.Markers)
		{
			mSettings.MergeUnified = unified;
			EditChunks(() => mMerge.SetMarkers(unified, mText.GetText, mText.Replace));
		}

		ApplyView();
		Dispatcher.UIThread.Post(RevealCurrent, DispatcherPriority.Background);
	}

	public void SetShowBase(bool show)
	{
		mSettings.ShowBase = show;
		ApplyView();
		Dispatcher.UIThread.Post(mSync.Refresh, DispatcherPriority.Background);
	}

	private void ApplyView()
	{
		var unified = IsUnified;
		SplitButton.IsChecked = !unified;
		UnifiedButton.IsChecked = unified;
		BaseButton.IsChecked = mSettings.ShowBase;
		BaseHost.IsVisible = mSettings.ShowBase && !IsBinary;
		var link = $"{(int)PaneLink.kWidth}";
		var columns = unified ? "0,0,*,0,0,12" : $"*,{link},*,{link},*,12";
		Panes.ColumnDefinitions = new ColumnDefinitions(columns);
		Titles.ColumnDefinitions = new ColumnDefinitions(columns);
		mLenses.IsVisible = unified;

		foreach (var control in new Control[] { YoursPane, TheirsPane, mYoursLink, mTheirsLink, YoursTitle, TheirsTitle })
		{
			control.IsVisible = !unified;
		}
	}

	private void QueueUpdate()
	{
		if (!mbQueued && !mbOwnEdit)
		{
			mbQueued = true;
			Dispatcher.UIThread.Post(() =>
			{
				mbQueued = false;

				// Undoing past a switch of views switches back.
				if (UnifiedButton.IsChecked != IsUnified)
				{
					mSettings.MergeUnified = IsUnified;
					ApplyView();
				}

				Update();
			}, DispatcherPriority.Render);
		}
	}

	/// <summary>The lines a chunk's text covers in the result.</summary>
	private (int Start, int Count) ResultLines(int chunk)
	{
		var start = mMerge.Tracker.Start(chunk);
		var end = mMerge.Tracker.End(chunk);
		var first = mText.GetLineByOffset(start).LineNumber - 1;
		return (first, end == start ? 0 : mText.GetLineByOffset(end - 1).LineNumber - first);
	}

	/// <summary>Works out every colour, band and button again.</summary>
	private void Update()
	{
		if (IsBinary)
		{
			return;
		}

		var blocks = new[] { new List<PaneBlock>(), new List<PaneBlock>(), new List<PaneBlock>(), new List<PaneBlock>() };
		var result_words = new List<PaneWord>();
		var yours_links = new List<Link>();
		var theirs_links = new List<Link>();
		var yours_buttons = new List<LinkButton>();
		var theirs_buttons = new List<LinkButton>();
		var lenses = new List<Lens>();

		for (var chunk = 0; chunk < Chunks.Count; chunk++)
		{
			var item = Chunks[chunk];
			var state = mMerge.StateOf(chunk);
			var lines = mLines[kResult][chunk] = ResultLines(chunk);

			if (!item.IsChange)
			{
				if (state == Resolution.Edited)
				{
					AddHandEdits(chunk, lines.Start, blocks[kResult]);
				}

				continue;
			}

			var open = !mMerge.IsResolved(chunk);
			AddResultBlocks(chunk, lines, blocks[kResult], result_words);
			blocks[kBase].Add(new PaneBlock(chunk, item.BaseStart, item.BaseCount, open ? Tone.Conflict : Tone.Quiet));
			var (yours_in, theirs_in) = SidesIn(chunk);

			if (item.Changes(MergeSide.Yours))
			{
				var tone = open ? Tone.Conflict : item.Kind == ChunkKind.Both ? Tone.Both : Tone.Yours;
				blocks[kYours].Add(new PaneBlock(chunk, item.YoursStart, item.YoursCount, tone, open || yours_in));
				yours_links.Add(new Link(chunk, item.YoursStart, item.YoursCount, lines.Start, lines.Count, tone, open || yours_in));
				yours_buttons.Add(new LinkButton(chunk, false, yours_in ? "\uE73E" : "\uE76C", TipFor(item, MergeSide.Yours, yours_in, theirs_in), yours_in, item.Kind == ChunkKind.Both ? Tone.Both : Tone.Yours));
			}

			if (item.Changes(MergeSide.Theirs))
			{
				var tone = open ? Tone.Conflict : item.Kind == ChunkKind.Both ? Tone.Both : Tone.Theirs;
				blocks[kTheirs].Add(new PaneBlock(chunk, item.TheirsStart, item.TheirsCount, tone, open || theirs_in));
				theirs_links.Add(new Link(chunk, lines.Start, lines.Count, item.TheirsStart, item.TheirsCount, tone, open || theirs_in));
				theirs_buttons.Add(new LinkButton(chunk, true, theirs_in ? "\uE73E" : "\uE76B", TipFor(item, MergeSide.Theirs, theirs_in, yours_in), theirs_in, item.Kind == ChunkKind.Both ? Tone.Both : Tone.Theirs));
			}

			if (IsUnified && WantsLook(chunk))
			{
				lenses.Add(LensFor(chunk, lines.Start));
			}
		}

		YoursPane.SetBlocks(blocks[kYours], mYoursWords, mCurrent);
		ResultPane.SetBlocks(blocks[kResult], result_words, mCurrent);
		TheirsPane.SetBlocks(blocks[kTheirs], mTheirsWords, mCurrent);
		BasePane.SetBlocks(blocks[kBase], [], mCurrent);
		mYoursLink.Set(yours_links, yours_buttons, mCurrent);
		mTheirsLink.Set(theirs_links, theirs_buttons, mCurrent);
		mLenses.Set(lenses);
		UpdateStatus();
		mSync.Refresh();
	}

	private static string TipFor(MergeChunk chunk, MergeSide side, bool is_in, bool other_in)
	{
		var name = chunk.Kind == ChunkKind.Both ? "this change, which both sides made" : side == MergeSide.Yours ? "yours" : "theirs";
		return is_in ? $"In the result. Click to leave out {name}."
			: other_in && chunk.Kind == ChunkKind.Conflict ? $"Take {name} as well"
			: $"Take {name}";
	}

	private Lens LensFor(int chunk, int line)
	{
		var actions = new List<(string, Action)>();

		if (mMerge.CanAccept(chunk))
		{
			actions.Add(("Looks right", () =>
			{
				SetCurrent(chunk);
				AcceptCurrent();
			}));
		}

		actions.Add(("Yours", () => Choose(chunk, Resolution.Yours)));
		actions.Add(("Theirs", () => Choose(chunk, Resolution.Theirs)));
		actions.Add(("Both", () => Choose(chunk, Resolution.YoursThenTheirs)));
		actions.Add(("Base", () => Choose(chunk, Resolution.Base)));
		return new Lens(chunk, line, actions);
	}

	/// <summary>Colours a chunk's lines in the result by the side each came from.</summary>
	private void AddResultBlocks(int chunk, (int Start, int Count) lines, List<PaneBlock> blocks, List<PaneWord> words)
	{
		var item = Chunks[chunk];
		var state = mMerge.StateOf(chunk);
		var start = lines.Start;

		void Add(int count, Tone tone, bool filled = true)
		{
			blocks.Add(new PaneBlock(chunk, start, count, tone, filled));
			start += count;
		}

		switch (state)
		{
			case Resolution.Unresolved or Resolution.Edited when !mMerge.CanAccept(chunk) && lines.Count > 0 && (IsUnified || state == Resolution.Edited):
				AddMarkerBlocks(chunk, lines, blocks);
				break;
			case Resolution.Unresolved or Resolution.Edited when !mMerge.IsResolved(chunk):
				Add(lines.Count, Tone.Conflict);
				break;
			case Resolution.Yours:
				Add(lines.Count, item.Kind == ChunkKind.Both ? Tone.Both : Tone.Yours);
				break;
			case Resolution.Theirs:
				Add(lines.Count, Tone.Theirs);
				break;
			case Resolution.YoursThenTheirs:
				Add(item.YoursCount, Tone.Yours);
				Add(item.TheirsCount, Tone.Theirs);
				break;
			case Resolution.TheirsThenYours:
				Add(item.TheirsCount, Tone.Theirs);
				Add(item.YoursCount, Tone.Yours);
				break;
			case Resolution.Words:
				Add(lines.Count, Tone.Words, filled: !mMerge.IsAccepted(chunk));
				var offset = mMerge.Tracker.Start(chunk);
				words.AddRange(item.WordOrigins.Select(word => new PaneWord(word.Span with { Start = word.Span.Start + offset }, word.Side == MergeSide.Yours ? Tone.Yours : Tone.Theirs)));
				break;
			case Resolution.Base:
				Add(lines.Count, Tone.Quiet, filled: false);
				break;
			default:
				Add(lines.Count, Tone.Edited);
				break;
		}
	}

	/// <summary>Colours what is between a conflict's markers: yours, base and theirs.</summary>
	private void AddMarkerBlocks(int chunk, (int Start, int Count) lines, List<PaneBlock> blocks)
	{
		var tone = Tone.Edited;
		var start = lines.Start;

		void Close(int line)
		{
			if (line > start)
			{
				blocks.Add(new PaneBlock(chunk, start, line - start, tone));
			}

			start = line;
		}

		for (var line = lines.Start; line < lines.Start + lines.Count; line++)
		{
			var text = mText.GetText(mText.GetLineByNumber(line + 1));
			Tone? next = text.StartsWith("<<<<<<< ", StringComparison.Ordinal) ? Tone.Yours
				: text.StartsWith("||||||| ", StringComparison.Ordinal) ? Tone.Quiet
				: text == "=======" ? Tone.Theirs
				: text.StartsWith(">>>>>>> ", StringComparison.Ordinal) ? Tone.Edited
				: null;

			if (next is not { } inside)
			{
				continue;
			}

			Close(line);
			blocks.Add(new PaneBlock(chunk, line, 1, Tone.Conflict));
			start = line + 1;
			tone = inside;
		}

		Close(lines.Start + lines.Count);
	}

	/// <summary>Colours the lines someone typed where neither side changed anything.</summary>
	private void AddHandEdits(int chunk, int start, List<PaneBlock> blocks)
	{
		var before = mMerge.TextFor(chunk, Resolution.Base);
		var after = mText.GetText(mMerge.Tracker.Start(chunk), mMerge.Tracker.Length(chunk));

		foreach (var edit in LineDiff.Compute(before, after).Edits)
		{
			blocks.Add(new PaneBlock(chunk, start + edit.BStart, edit.BCount, Tone.Edited));
		}
	}

	private void UpdateStatus()
	{
		var open = mMerge.Unresolved;
		var words = mMerge.WordMerged;

		if (open == 0 && mbAskedAboutOpen)
		{
			mbAskedAboutOpen = false;
			Notice.Hide();
		}

		var clean = Chunks.Count(chunk => chunk.Kind is ChunkKind.Yours or ChunkKind.Theirs or ChunkKind.Both);
		OpenText.Text = open == 0 ? "Everything is settled" : $"{open} {(open == 1 ? "conflict" : "conflicts")} left";
		OpenText.Foreground = (open == 0 ? Tone.Added : Tone.Conflict).Brush(this);
		WordsText.Text = words == 0 ? "" : $"{words} merged by word, to check";
		WordsText.Foreground = Tone.Words.Brush(this);
		CleanText.Text = clean == 0 ? "" : $"{clean} {(clean == 1 ? "change" : "changes")} merged";
		AllButton.IsEnabled = open > 0;
		PreviousButton.IsEnabled = NextButton.IsEnabled = Chunks.Any(chunk => chunk.IsChange);
		UpdateDecision();
	}

	private void UpdateDecision()
	{
		Choices.Children.Clear();

		if (mCurrent < 0 || !Chunks[mCurrent].IsChange)
		{
			DecisionTitle.Text = "";
			DecisionText.Text = Chunks.Any(chunk => chunk.IsChange) ? "Click a coloured block to see what it is." : "The three versions are the same.";
			return;
		}

		var chunk = Chunks[mCurrent];
		var state = mMerge.StateOf(mCurrent);
		var conflict = chunk.Kind == ChunkKind.Conflict;
		var same_kind = Enumerable.Range(0, Chunks.Count).Where(index => Chunks[index].IsChange && Chunks[index].Kind == ChunkKind.Conflict == conflict).ToList();
		DecisionTitle.Text = $"{(conflict ? "Conflict" : "Change")} {same_kind.IndexOf(mCurrent) + 1} of {same_kind.Count}";
		DecisionText.Text = !mMerge.IsResolved(mCurrent)
			? mMerge.CanAccept(mCurrent) ? "You typed beside this conflict, which is still open. Pick what goes in, or keep it as it reads."
				: state == Resolution.Edited ? "There are still conflict markers in here."
				: "Both sides changed these lines. Pick what goes in, or type it."
			: state switch
			{
				Resolution.Words when !mMerge.IsAccepted(mCurrent) => "The sides changed different words, so both are in. Check that it reads right.",
				Resolution.Words => "Both sides' words are in.",
				Resolution.Edited => "Edited by hand.",
				Resolution.Base when !conflict => "Left out: the result has the lines as they were.",
				Resolution.Base => "Neither side: the result has the lines as they were.",
				_ => chunk.Kind switch
				{
					ChunkKind.Yours => "Only yours changed this.",
					ChunkKind.Theirs => "Only theirs changed this.",
					ChunkKind.Both => "Both sides made this same change.",
					_ => "",
				},
			};

		if (WantsLook(mCurrent) && mMerge.CanAccept(mCurrent))
		{
			var accept = new Button { Content = "Looks right", Classes = { "accent" }, Padding = new Thickness(10, 3), Margin = new Thickness(0, 0, 8, 0) };
			ToolTip.SetTip(accept, "Mark it checked and go to the next (Alt+Enter)");
			accept.Click += (_, _) => AcceptCurrent();
			Choices.Children.Add(accept);
		}

		foreach (var (label, resolution, key) in ChoicesFor(chunk))
		{
			var button = new ToggleButton { Content = label, Classes = { "seg" }, IsChecked = state == resolution };
			ToolTip.SetTip(button, $"Alt+{key}");
			button.Click += (_, _) => Choose(mCurrent, resolution);
			Choices.Children.Add(button);
		}
	}

	private static IEnumerable<(string Label, Resolution Resolution, int Key)> ChoicesFor(MergeChunk chunk)
	{
		if (chunk.Kind != ChunkKind.Theirs)
		{
			yield return (chunk.Kind == ChunkKind.Both ? "Both sides' change" : "Yours", Resolution.Yours, 1);
		}

		if (chunk.Kind is ChunkKind.Theirs or ChunkKind.Conflict)
		{
			yield return ("Theirs", Resolution.Theirs, 2);
		}

		if (chunk.Kind == ChunkKind.Conflict)
		{
			yield return ("Yours, then theirs", Resolution.YoursThenTheirs, 3);
			yield return ("Theirs, then yours", Resolution.TheirsThenYours, 4);

			if (chunk.WordMerge is not null)
			{
				yield return ("By word", Resolution.Words, 5);
			}
		}

		yield return ("Base", Resolution.Base, 0);
	}

	// ---- Getting around

	private void SetCurrent(int chunk)
	{
		if (chunk == mCurrent)
		{
			return;
		}

		mCurrent = chunk;

		foreach (var pane in mPanes)
		{
			pane.SetCurrent(chunk);
		}

		mYoursLink.SetCurrent(chunk);
		mTheirsLink.SetCurrent(chunk);
		UpdateDecision();
	}

	/// <summary>Goes to the next or previous conflict, or with every, change. Where nothing conflicts, every change
	/// counts.</summary>
	public void Go(int step, bool every = false)
	{
		every |= Chunks.All(chunk => chunk.Kind != ChunkKind.Conflict);
		var count = Chunks.Count;
		var from = mCurrent < 0 ? (step > 0 ? -1 : 0) : mCurrent;

		for (var tried = 1; tried <= count; tried++)
		{
			var chunk = ((from + step * tried) % count + count) % count;

			if (every ? Chunks[chunk].IsChange : Chunks[chunk].Kind == ChunkKind.Conflict)
			{
				SetCurrent(chunk);
				RevealCurrent();
				return;
			}
		}
	}

	private void RevealCurrent()
	{
		if (mCurrent < 0 || IsBinary)
		{
			return;
		}

		// The pane with the most lines here leads, so all of them come into view.
		var lead = IsUnified ? kResult : new[] { kResult, kYours, kTheirs }.MaxBy(pane => mLines[pane][mCurrent].Count);
		var (start, lines) = mLines[lead][mCurrent];
		mSync.Lead(mPanes[lead]);
		mPanes[lead].Reveal(start, lines);
		mSync.Refresh();
	}

	private double MapLine(int from, int to, double line)
	{
		var source = mLines[from];
		var target = mLines[to];
		var runs = new List<(int, int, int, int)>(source.Length);

		for (var chunk = 0; chunk < source.Length; chunk++)
		{
			if (source[chunk].Count > 0)
			{
				runs.Add((source[chunk].Start, source[chunk].Count, target[chunk].Start, target[chunk].Count));
			}
		}

		return ScrollSync.Map(runs, line);
	}

	// ---- Saving

	public string NoticeText => Notice.Text;

	public void Save()
	{
		if (IsBinary)
		{
			return;
		}

		var open = mMerge.Unresolved;

		if (open == 0)
		{
			_ = FinishAsync(mRequest.Yours.Encode(mText.Text), MergeOutcome.Saved);
			return;
		}

		var first = Enumerable.Range(0, Chunks.Count).First(chunk => !mMerge.IsResolved(chunk));
		SetCurrent(first);
		RevealCurrent();
		mbAskedAboutOpen = true;
		Notice.Ask($"{open} {(open == 1 ? "conflict still needs" : "conflicts still need")} a decision. {mRequest.MarkersNote}".TrimEnd(),
			"Keep merging",
			("Save with conflict markers", () => _ = FinishAsync(mRequest.Yours.Encode(TextWithMarkers()), MergeOutcome.SavedWithMarkers)));
	}

	/// <summary>The result with every open conflict between markers, so a merge saved early never loses a side.</summary>
	public string TextWithMarkers()
	{
		var text = new StringBuilder(mText.Text);

		for (var chunk = Chunks.Count - 1; chunk >= 0; chunk--)
		{
			if (mMerge.OpenSpan(chunk, mText.GetText) is { } span)
			{
				var labels = mMerge.Labels;
				text.Remove(span.Start, span.Length);
				text.Insert(span.Start, mMerge.Merge.Markers(Chunks[chunk], labels.Yours, labels.Base, labels.Theirs));
			}
		}

		return text.ToString();
	}

	private async Task FinishAsync(byte[] bytes, MergeOutcome outcome)
	{
		SaveButton.IsEnabled = KeepYours.IsEnabled = TakeTheirs.IsEnabled = false;

		try
		{
			if (await mRequest.SaveAsync(bytes) is { } problem)
			{
				ShowProblem(problem);
				return;
			}

			Outcome = outcome;
			Saved?.Invoke();
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
		{
			ShowProblem($"Couldn't save: {exception.Message}");
		}
		finally
		{
			SaveButton.IsEnabled = KeepYours.IsEnabled = TakeTheirs.IsEnabled = true;
		}
	}

	/// <summary>Says why a merge couldn't be saved. The work in it can still be copied out.</summary>
	private void ShowProblem(string problem)
	{
		if (IsBinary)
		{
			Notice.Ask(problem, "OK");
			return;
		}

		Notice.Ask(problem, "OK", ("Copy the merged text", () => _ = TopLevel.GetTopLevel(this)?.Clipboard?.SetTextAsync(TextWithMarkers())));
	}

	public bool CanClose(Action close)
	{
		if (!mText.UndoStack.CanUndo)
		{
			return true;
		}

		mbAskedAboutOpen = false;
		Notice.Ask("This merge isn't saved.", "Keep merging", ("Close without saving", close));
		return false;
	}

	public bool HandleKey(KeyEventArgs e)
	{
		switch (e.Key, e.KeyModifiers)
		{
			case (Key.F8 or Key.F7, KeyModifiers.None):
				Go(1);
				return true;
			case (Key.F8 or Key.F7, KeyModifiers.Shift):
				Go(-1);
				return true;
			case (Key.Down, KeyModifiers.Alt):
				Go(1, every: true);
				return true;
			case (Key.Up, KeyModifiers.Alt):
				Go(-1, every: true);
				return true;
			case (>= Key.D0 and <= Key.D5, KeyModifiers.Alt) when mCurrent >= 0:
				var choice = ChoicesFor(Chunks[mCurrent]).FirstOrDefault(choice => choice.Key == e.Key - Key.D0);

				if (choice.Label is not null)
				{
					Choose(mCurrent, choice.Resolution);
				}

				return true;
			case (Key.Enter, KeyModifiers.Alt):
				AcceptCurrent();
				return true;
			case (Key.OemPipe or Key.OemBackslash, KeyModifiers.Control):
				SetUnified(!IsUnified);
				return true;
			case (Key.B, KeyModifiers.Control):
				SetShowBase(!mSettings.ShowBase);
				return true;
			case (Key.S, KeyModifiers.Control):
				Save();
				return true;
			case (Key.Escape, KeyModifiers.None):
				CloseRequested?.Invoke();
				return true;
			default:
				return false;
		}
	}
}
