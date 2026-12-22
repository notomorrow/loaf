using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using AvaloniaEdit;
using AvaloniaEdit.Document;
using AvaloniaEdit.Editing;
using Loaf.Diff;
using Loaf.Services;

namespace Loaf.Compare;

/// <summary>Two files to compare.</summary>
/// <param name="Name">The file's name or path, for the window's title and to colour the code.</param>
/// <param name="Editable">Whether the right side is a file of the person's that they may edit here.</param>
public sealed record DiffRequest(string Name, string LeftLabel, TextFile Left, string RightLabel, TextFile Right, bool Editable);

/// <summary>
/// Two versions of a file, side by side or as one text. The right side can be edited in either view: the unified text
/// is drawn from it, with the removed lines locked, and typing there goes straight to it.
/// </summary>
public sealed partial class DiffPanel : UserControl, IComparePanel
{
	/// <summary>Up to this many lines a keystroke is compared at once; past it, when typing pauses.</summary>
	private const int kInstantLines = 20_000;

	private DiffRequest mRequest;
	private readonly bool mbDocked;
	private readonly CompareSettings mSettings;
	private readonly CodePane mLeft = new();
	private readonly CodePane mRight = new();
	private readonly CodePane mOne = new();
	private readonly PaneLink mLink;
	private readonly ScrollSync mSync;
	private readonly TextLines mLeftLines;
	private readonly TextDocument mRightText;
	private readonly TextDocument mOneText = new();
	private readonly RemovedLines mLocked;
	private readonly NumberMargin mNumbers = new();
	private readonly DispatcherTimer mLater;
	private readonly string mScope;
	private byte[] mSavedBytes;
	private string mSavedText;
	private LineDiff mDiff;
	private int mCurrent = -1;
	private bool mbProjecting;
	private bool mbForwarding;

	/// <summary>True while the right side has changed by itself, as undo does, and the unified text hasn't followed yet.</summary>
	private bool mbBehind;

	/// <summary>Where the removed lines are in the unified text as last drawn.</summary>
	private List<TextSpan> mRemoved = [];
	private bool mbQueued;

	/// <param name="is_docked">In Loaf's right-hand panel rather than a window of its own.</param>
	public DiffPanel(DiffRequest request, CompareSettings settings, bool is_docked = false)
	{
		InitializeComponent();
		mbDocked = is_docked;
		mRequest = request = Align(request);
		mSettings = settings;
		mScope = Previews.ScopeFor(request.Name);
		mSavedBytes = request.Right.Bytes;
		mSavedText = request.Right.Text;
		mLeftLines = new TextLines(request.Left.Text);
		mRightText = new TextDocument(request.Right.Text);
		mDiff = LineDiff.Compute(mLeftLines, new TextLines(request.Right.Text), Options);

		mLeft.Show(new TextDocument(request.Left.Text), mScope, read_only: true);
		mRight.Show(mRightText, mScope, read_only: !request.Editable);
		mLink = new PaneLink(mLeft, mRight);
		var overview = new OverviewBar(mRight);
		Place(Split, mLeft, 0);
		Place(Split, mLink, 1);
		Place(Split, mRight, 2);
		Place(Split, overview, 3);
		mSync = new ScrollSync([mLeft, mRight], (from, _, line) => MapLine(line, from_left: from == 0));
		overview.Touched += mSync.Lead;

		mOneText.UndoStack.SizeLimit = 0;
		mLocked = new RemovedLines(mOneText);
		mOne.Editor.ShowLineNumbers = false;
		mOne.Editor.TextArea.LeftMargins.Insert(1, mNumbers);
		var one_overview = new OverviewBar(mOne);
		Place(Unified, mOne, 0);
		Place(Unified, one_overview, 1);

		LeftTitle.Text = request.LeftLabel;
		LeftTitle[ToolTip.TipProperty] = request.LeftLabel;
		RightTitle.Text = request.Editable || is_docked ? request.RightLabel : $"{request.RightLabel} · read-only";
		RightTitle[ToolTip.TipProperty] = request.RightLabel;
		SaveButton.IsVisible = request.Editable;
		WhitespaceBox.MinWidth = is_docked ? 0 : WhitespaceBox.MinWidth;
		WhitespaceBox.Width = is_docked ? 158 : double.NaN;
		WhitespaceBox.SelectedIndex = (int)settings.Whitespace;

		mLater = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background, (_, _) => Compare());
		mLater.Stop();
		mRightText.Changed += (_, _) => mbBehind |= !mbForwarding;
		mRightText.TextChanged += (_, _) => QueueCompare();
		mOneText.Changed += OnUnifiedEdited;
		mOneText.UpdateStarted += (_, _) => ForwardTogether();
		mOneText.UpdateFinished += (_, _) => EndForwarding();
		mOne.Editor.TextArea.TextEntering += (_, e) => e.Handled |= !SkipRemovedLines();
		mLink.Pressed += (block, _) => PutBack(block);
		mLeft.BlockPressed += SetCurrent;
		mRight.BlockPressed += SetCurrent;
		mOne.BlockPressed += SetCurrent;
		PreviousButton.Click += (_, _) => Go(-1);
		NextButton.Click += (_, _) => Go(1);
		SplitButton.Click += (_, _) => SetUnified(false);
		UnifiedButton.Click += (_, _) => SetUnified(true);
		SaveButton.Click += (_, _) => Save();
		WhitespaceBox.SelectionChanged += (_, _) =>
		{
			mSettings.Whitespace = (WhitespaceMode)Math.Max(0, WhitespaceBox.SelectedIndex);
			SaveSettings();
			Compare();
		};
		mOne.AddHandler(KeyDownEvent, OnUnifiedKey, RoutingStrategies.Tunnel);

		if (request.Left.IsBinary || request.Right.IsBinary)
		{
			var same = request.Left.Bytes.AsSpan().SequenceEqual(request.Right.Bytes);
			MessageText.Text = same
				? "These binary files are the same."
				: $"Binary files, {Fmt.Bytes((ulong)request.Left.Bytes.Length)} and {Fmt.Bytes((ulong)request.Right.Bytes.Length)}. They differ, but there are no lines to compare.";
			Message.IsVisible = true;
			SplitButton.IsEnabled = UnifiedButton.IsEnabled = SaveButton.IsVisible = WhitespaceBox.IsVisible = false;
		}
		else
		{
			// Built before the first look, so switching later only shows it.
			ProjectUnified();
			mOne.Show(mOneText, mScope, read_only: !request.Editable);
			mOne.Editor.TextArea.ReadOnlySectionProvider = request.Editable ? mLocked : mOne.Editor.TextArea.ReadOnlySectionProvider;
			mCurrent = mDiff.Edits.Count > 0 ? 0 : -1;
		}

		ApplyView();
	}

	protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
	{
		base.OnAttachedToVisualTree(e);
		ActualThemeVariantChanged += OnThemeChanged;
		OnThemeChanged(null, EventArgs.Empty);
	}

	protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
	{
		ActualThemeVariantChanged -= OnThemeChanged;
		mLater.Stop();
		base.OnDetachedFromVisualTree(e);
	}

	/// <summary>The colours come from the theme, so they are worked out again with it.</summary>
	private void OnThemeChanged(object? sender, EventArgs e)
	{
		if (!Message.IsVisible)
		{
			UpdateBlocks();
		}
	}

	public Control View => this;

	public string Title => $"{Fmt.FileName(mRequest.Name)}{(IsDirty ? " •" : "")} · diff · Loaf";

	public event Action? TitleChanged;

	public event Action? CloseRequested;

	public bool IsUnified => mbDocked ? mSettings.PanelUnified : mSettings.DiffUnified;

	public LineDiff Diff => mDiff;

	public CodePane LeftPane => mLeft;

	public CodePane RightPane => mRight;

	public CodePane UnifiedPane => mOne;

	public PaneLink LinkPane => mLink;

	public TextDocument RightText => mRightText;

	public int CurrentBlock => mCurrent;

	private bool IsDirty => mRequest.Editable && mRightText.Text != mSavedText;

	private DiffOptions Options => new() { Whitespace = mSettings.Whitespace };

	private static void Place(Grid grid, Control control, int column)
	{
		Grid.SetColumn(control, column);
		grid.Children.Add(control);
	}

	/// <summary>Shows the first change once the window has laid the text out.</summary>
	public void OnShown()
	{
		(IsUnified ? mOne : mRight).Editor.TextArea.Focus();
		RevealCurrent();
	}

	private void ApplyView()
	{
		var has_text = !Message.IsVisible;
		Split.IsVisible = has_text && !IsUnified;
		Unified.IsVisible = has_text && IsUnified;
		SplitButton.IsChecked = !IsUnified;
		UnifiedButton.IsChecked = IsUnified;
		Titles.IsVisible = !mbDocked || !IsUnified;
		LeftTitle.IsVisible = !IsUnified;
		Grid.SetColumn(RightTitle, IsUnified ? 0 : 2);
		Grid.SetColumnSpan(RightTitle, IsUnified ? 3 : 1);
	}

	public void SetUnified(bool unified)
	{
		// Both views stay on the same line of the file.
		var line = IsUnified ? RightLineOf(mOne.LineAt(mOne.Offset)) : mRight.LineAt(mRight.Offset);

		if (mbDocked)
		{
			mSettings.PanelUnified = unified;
		}
		else
		{
			mSettings.DiffUnified = unified;
		}

		SaveSettings();
		ApplyView();
		Dispatcher.UIThread.Post(() =>
		{
			if (unified)
			{
				mOne.ScrollTo(mOne.TopOf(UnifiedLineOf(line)));
				mOne.Editor.TextArea.Focus();
			}
			else
			{
				mSync.Lead(mRight);
				mRight.ScrollTo(mRight.TopOf(line));
				mSync.Refresh();
				mRight.Editor.TextArea.Focus();
			}
		}, DispatcherPriority.Background);
	}

	/// <summary>Keeps a choice made in the panel. A window keeps its own when it closes.</summary>
	private void SaveSettings()
	{
		if (mbDocked)
		{
			CompareSettings.Update(settings =>
			{
				settings.PanelUnified = mSettings.PanelUnified;
				settings.Whitespace = mSettings.Whitespace;
			});
		}
	}

	/// <summary>Both sides read so that text can go from one to the other.</summary>
	private static DiffRequest Align(DiffRequest request)
	{
		var files = TextFile.Align(request.Left, request.Right);
		return request with { Left = files[0], Right = files[1] };
	}

	/// <summary>Shows a new right side of the same file in place, with the scroll position and the current change kept.</summary>
	/// <returns>False when it is another file, comes from somewhere else or has another left side, which take a new panel.</returns>
	public bool TryUpdate(DiffRequest request)
	{
		request = Align(request);

		if (request.Name != mRequest.Name || request.LeftLabel != mRequest.LeftLabel || request.RightLabel != mRequest.RightLabel
			|| Message.IsVisible || request.Right.IsBinary
			|| request.Left.Text != mRequest.Left.Text)
		{
			return false;
		}

		mRequest = request;
		Put(mRightText, request.Right.Text);
		mSavedText = request.Right.Text;
		mSavedBytes = request.Right.Bytes;
		return true;
	}

	/// <summary>Turns a document's text into another, touching only the lines that differ.</summary>
	private static void Put(TextDocument document, string text)
	{
		if (document.Text == text)
		{
			return;
		}

		var changes = LineDiff.Compute(new TextLines(document.Text), new TextLines(text));

		using (document.RunUpdate())
		{
			for (var index = changes.Edits.Count - 1; index >= 0; index--)
			{
				var edit = changes.Edits[index];
				var start = changes.Left.StartOf(edit.AStart);
				document.Replace(start, changes.Left.StartOf(edit.AEnd) - start, changes.Right.SliceString(edit.BStart, edit.BCount));
			}
		}

		// Line endings don't count as a difference, but they have to match here.
		if (document.Text != text)
		{
			document.Text = text;
		}
	}

	private void QueueCompare()
	{
		TitleChanged?.Invoke();

		if (mbQueued)
		{
			return;
		}

		// Typing in a unified text that is behind the right side would go to the wrong place, so that one never waits.
		if (mRightText.LineCount + mLeftLines.Count > kInstantLines && !(IsUnified && mbBehind))
		{
			mLater.Stop();
			mLater.Start();
			return;
		}

		mbQueued = true;
		Dispatcher.UIThread.Post(() =>
		{
			if (mbQueued)
			{
				Compare();
			}
		}, DispatcherPriority.Render);
	}

	private void Compare()
	{
		mbQueued = false;
		mLater.Stop();

		if (Message.IsVisible)
		{
			return;
		}

		mDiff = LineDiff.Compute(mLeftLines, new TextLines(mRightText.Text), Options);
		mCurrent = Math.Clamp(mCurrent, mDiff.Edits.Count > 0 ? 0 : -1, mDiff.Edits.Count - 1);
		ProjectUnified();
		UpdateBlocks();
		mSync.Refresh();
		TitleChanged?.Invoke();
	}

	/// <summary>Per change: where its removed and added lines are in the unified text.</summary>
	private (int RemovedLine, int RemovedOffset, int AddedLine, int AddedOffset)[] mPlaces = [];

	/// <summary>
	/// Draws the unified text from the two sides. Only the lines that differ from what is shown are touched, so the caret
	/// and the scroll position stay where they are while someone types.
	/// </summary>
	private void ProjectUnified()
	{
		var right = mDiff.Right;
		var text = new StringBuilder(right.Text.Length + 256);
		var locked = new List<TextSpan>();
		var numbers = new List<(int Left, int Right)>(right.Count + 16);
		var places = new (int, int, int, int)[mDiff.Edits.Count];
		int left_line = 0, right_line = 0;

		void Context(int until)
		{
			for (; right_line < until; right_line++, left_line++)
			{
				numbers.Add((left_line + 1, right_line + 1));
				text.Append(right.Slice(right_line, 1));
			}
		}

		for (var index = 0; index < mDiff.Edits.Count; index++)
		{
			var edit = mDiff.Edits[index];
			Context(edit.BStart);
			var from = text.Length;

			// A line break the right side doesn't have is part of what is locked.
			if (edit.ACount > 0 && text.Length > 0 && text[^1] is not '\n' and not '\r')
			{
				text.Append('\n');
			}

			places[index].Item1 = numbers.Count;
			places[index].Item2 = text.Length;

			for (var line = edit.AStart; line < edit.AEnd; line++)
			{
				numbers.Add((line + 1, 0));
			}

			text.Append(mLeftLines.Slice(edit.AStart, edit.ACount));

			if (edit.ACount > 0 && text[^1] is not '\n' and not '\r' && edit.BEnd < right.Count + (edit.BCount > 0 ? 1 : 0))
			{
				text.Append('\n');
			}

			if (text.Length > from)
			{
				locked.Add(new TextSpan(from, text.Length - from));
			}

			left_line = edit.AEnd;
			places[index].Item3 = numbers.Count;
			places[index].Item4 = text.Length;

			for (; right_line < edit.BEnd; right_line++)
			{
				numbers.Add((0, right_line + 1));
				text.Append(right.Slice(right_line, 1));
			}
		}

		Context(right.Count);
		mPlaces = places;
		var whole = text.ToString();
		var restore = mOne.Document != mOneText || mOneText.Text == whole || mbBehind ? null : KeepPlace();
		mbProjecting = true;

		try
		{
			Put(mOneText, whole);
			mLocked.Segments.Clear();

			foreach (var span in locked)
			{
				mLocked.Segments.Add(new TextSegment { StartOffset = span.Start, Length = span.Length });
			}
		}
		finally
		{
			mbProjecting = false;
		}

		mRemoved = locked;
		mbBehind = false;
		mNumbers.Set(numbers);
		restore?.Invoke();
	}

	/// <summary>
	/// Remembers where the caret and a column are in the right side's text, and returns what puts them back there once the
	/// unified text is drawn anew. By themselves they stay beside whatever text is left in place, and that can be a
	/// removed line when an edit has the lines pair up differently, so the next character would go nowhere.
	/// </summary>
	private Action? KeepPlace()
	{
		var area = mOne.Editor.TextArea;

		TextViewPosition At(int right_offset, int visual_column) => new(mOneText.GetLocation(ToUnified(right_offset)), visual_column);

		if (area.Selection is RectangleSelection column)
		{
			var lines = column.Segments.Where(segment => mLocked.CanInsert(segment.StartOffset)).ToList();

			if (lines.Count == 0)
			{
				return null;
			}

			var (top, bottom) = (lines[0], lines[^1]);
			var (top_start, top_end) = (ToRight(top.StartOffset), ToRight(top.EndOffset));
			var (bottom_start, bottom_end) = (ToRight(bottom.StartOffset), ToRight(bottom.EndOffset));
			var down = column.StartPosition.Line <= column.EndPosition.Line;
			var forward = column.StartPosition.VisualColumn <= column.EndPosition.VisualColumn;
			return () =>
			{
				var first = forward == down ? At(top_start, top.StartVisualColumn) : At(top_end, top.EndVisualColumn);
				var last = forward == down ? At(bottom_end, bottom.EndVisualColumn) : At(bottom_start, bottom.StartVisualColumn);
				area.Selection = down ? new RectangleSelection(area, first, last) : new RectangleSelection(area, last, first);
				area.Caret.Position = down ? last : first;
			};
		}

		if (!area.Selection.IsEmpty || !mLocked.CanInsert(area.Caret.Offset))
		{
			return null;
		}

		var caret = ToRight(area.Caret.Offset);
		return () => area.Caret.Offset = ToUnified(caret);
	}

	/// <summary>An offset in the unified text, as one in the right side's.</summary>
	private int ToRight(int offset) => offset - mLocked.Segments.Where(segment => segment.EndOffset <= offset).Sum(segment => segment.Length);

	/// <summary>An offset in the right side's text, as one in the unified text. The start of a line comes after the lines
	/// removed before it, and the end of one before those removed after it.</summary>
	private int ToUnified(int offset)
	{
		var starts_line = offset == 0 || mRightText.GetCharAt(offset - 1) is '\n' or '\r';
		var removed = 0;

		foreach (var span in mRemoved)
		{
			var at = span.Start - removed;

			if (at > offset || (at == offset && !starts_line))
			{
				break;
			}

			removed += span.Length;
		}

		return offset + removed;
	}

	/// <summary>Typing in the unified text, sent on to the right side it is drawn from.</summary>
	private void OnUnifiedEdited(object? sender, DocumentChangeEventArgs e)
	{
		if (mbProjecting)
		{
			return;
		}

		mRightText.Replace(ToRight(e.Offset), e.RemovalLength, e.InsertedText.Text);
	}

	/// <summary>One edit in the unified text can change many lines, as one in a column does. Undo takes them back
	/// together.</summary>
	private void ForwardTogether()
	{
		if (!mbProjecting)
		{
			mbForwarding = true;
			mRightText.BeginUpdate();
		}
	}

	private void EndForwarding()
	{
		if (mbForwarding)
		{
			mRightText.EndUpdate();
			mbForwarding = false;
		}
	}

	/// <summary>Has a column in the unified text start at its first line that can be edited. The editor goes by the first
	/// line to tell where the next character goes, and nothing goes into a removed one.</summary>
	/// <returns>False for a column of removed lines only, which can't be edited.</returns>
	private bool SkipRemovedLines()
	{
		var area = mOne.Editor.TextArea;

		if (area.Selection is not RectangleSelection column)
		{
			return true;
		}

		var segments = column.Segments.ToList();
		var first = segments.FindIndex(segment => mLocked.CanInsert(segment.StartOffset));

		if (first > 0)
		{
			var (top, bottom) = (segments[first], segments[^1]);
			area.Selection = new RectangleSelection(area,
				new TextViewPosition(mOneText.GetLocation(top.StartOffset), top.StartVisualColumn),
				new TextViewPosition(mOneText.GetLocation(bottom.EndOffset), bottom.EndVisualColumn));
			area.Caret.Position = area.Selection.EndPosition;
		}

		return first >= 0;
	}

	/// <summary>The lines only the left side has, which the unified text shows and nothing can be typed into.</summary>
	private sealed class RemovedLines(TextDocument text) : TextSegmentReadOnlySectionProvider<TextSegment>(text)
	{
		/// <summary>The start of a removed line is as locked as the rest of it: text typed there would go to the line after
		/// the removed ones. The end of the line above is not, though the break after it can be part of what is locked.</summary>
		public override bool CanInsert(int offset) => base.CanInsert(offset)
			&& (offset > 0 && text.GetCharAt(offset - 1) is not '\n' and not '\r'
				|| !Segments.FindSegmentsContaining(offset).Any(segment => segment.StartOffset == offset && segment.Length > 0));
	}

	/// <summary>Undo in the unified text is the right side's, which its text is drawn from.</summary>
	private void OnUnifiedKey(object? sender, KeyEventArgs e)
	{
		var modifiers = e.Modifiers();

		if (e.Key is Key.Back or Key.Delete || (e.Key == Key.V && modifiers == KeyModifiers.Control))
		{
			e.Handled |= !SkipRemovedLines();
		}

		var undo = e.Key == Key.Z && modifiers == KeyModifiers.Control;
		var redo = (e.Key == Key.Y && modifiers == KeyModifiers.Control) || (e.Key == Key.Z && modifiers == (KeyModifiers.Control | KeyModifiers.Shift));

		if (undo && mRightText.UndoStack.CanUndo)
		{
			GoWhereItChanges(mRightText.UndoStack.Undo);
		}
		else if (redo && mRightText.UndoStack.CanRedo)
		{
			GoWhereItChanges(mRightText.UndoStack.Redo);
		}

		e.Handled |= undo || redo;
	}

	/// <summary>Undoes or redoes on the right side, and puts the unified text's caret where that changed it.</summary>
	private void GoWhereItChanges(Action act)
	{
		var at = 0;
		void Note(object? sender, DocumentChangeEventArgs e) => at = e.Offset + e.InsertionLength;

		mRightText.Changed += Note;
		act();
		mRightText.Changed -= Note;
		Compare();
		mOne.Editor.TextArea.ClearSelection();
		mOne.Editor.TextArea.Caret.Offset = ToUnified(Math.Min(at, mRightText.TextLength));
	}

	private void UpdateBlocks()
	{
		var left = new List<PaneBlock>();
		var right = new List<PaneBlock>();
		var one = new List<PaneBlock>();
		var left_words = new List<PaneWord>();
		var right_words = new List<PaneWord>();
		var one_words = new List<PaneWord>();
		var links = new List<Link>();
		var buttons = new List<LinkButton>();

		for (var index = 0; index < mDiff.Edits.Count; index++)
		{
			var edit = mDiff.Edits[index];
			var place = mPlaces[index];
			var tone = edit.ACount == 0 ? Tone.Added : edit.BCount == 0 ? Tone.Removed : Tone.Quiet;
			left.Add(new PaneBlock(index, edit.AStart, edit.ACount, edit.ACount == 0 ? Tone.Added : Tone.Removed));
			right.Add(new PaneBlock(index, edit.BStart, edit.BCount, edit.BCount == 0 ? Tone.Removed : Tone.Added));
			links.Add(new Link(index, edit.AStart, edit.ACount, edit.BStart, edit.BCount, tone, true));

			if (mRequest.Editable)
			{
				buttons.Add(new LinkButton(index, false, "\uE76C", edit.ACount == 0 ? "Take these lines out again" : "Put the left side's lines back", false, tone == Tone.Quiet ? Tone.Edited : tone));
			}

			if (edit.ACount > 0)
			{
				one.Add(new PaneBlock(index, place.RemovedLine, edit.ACount, Tone.Removed));
			}

			if (edit.BCount > 0)
			{
				one.Add(new PaneBlock(index, place.AddedLine, edit.BCount, Tone.Added));
			}

			var (left_spans, right_spans) = mDiff.WordsOf(edit);

			foreach (var span in left_spans)
			{
				left_words.Add(new PaneWord(span, Tone.Removed));
				one_words.Add(new PaneWord(span with { Start = span.Start - mDiff.Left.StartOf(edit.AStart) + place.RemovedOffset }, Tone.Removed));
			}

			foreach (var span in right_spans)
			{
				right_words.Add(new PaneWord(span, Tone.Added));
				one_words.Add(new PaneWord(span with { Start = span.Start - mDiff.Right.StartOf(edit.BStart) + place.AddedOffset }, Tone.Added));
			}
		}

		mLeft.SetBlocks(left, left_words, mCurrent);
		mRight.SetBlocks(right, right_words, mCurrent);
		mOne.SetBlocks(one, one_words, mCurrent);
		mLink.Set(links, buttons, mCurrent);
		UpdateStatus();
	}

	private void UpdateStatus()
	{
		var count = mDiff.Edits.Count;
		PositionText.Text = count == 0 ? "No differences" : $"{mCurrent + 1} of {count}";
		AddedText.Text = count == 0 ? "" : $"+{mDiff.Added}";
		RemovedText.Text = count == 0 ? "" : $"−{mDiff.Removed}";
		PreviousButton.IsEnabled = NextButton.IsEnabled = count > 0;
		SaveButton.IsEnabled = IsDirty;
	}

	private void SetCurrent(int block)
	{
		mCurrent = block;
		mLeft.SetCurrent(block);
		mRight.SetCurrent(block);
		mOne.SetCurrent(block);
		mLink.SetCurrent(block);
		UpdateStatus();
	}

	/// <summary>Goes to the next or previous change, round from the last to the first.</summary>
	public void Go(int step)
	{
		var count = mDiff.Edits.Count;

		if (count > 0)
		{
			SetCurrent((mCurrent + step + count) % count);
			RevealCurrent();
		}
	}

	public void RevealCurrent()
	{
		if (mCurrent < 0)
		{
			return;
		}

		var edit = mDiff.Edits[mCurrent];

		if (IsUnified)
		{
			mOne.Reveal(mPlaces[mCurrent].RemovedLine, edit.ACount + edit.BCount);
			return;
		}

		// The side with more lines leads, so all of them come into view.
		var pane = edit.ACount > edit.BCount ? mLeft : mRight;
		mSync.Lead(pane);
		pane.Reveal(pane == mLeft ? edit.AStart : edit.BStart, Math.Max(edit.ACount, edit.BCount));
		mSync.Refresh();
	}

	/// <summary>Undoes one change: the left side's lines go back in place of the right's.</summary>
	public void PutBack(int block)
	{
		if (!mRequest.Editable || block < 0 || block >= mDiff.Edits.Count)
		{
			return;
		}

		var edit = mDiff.Edits[block];
		var right = mDiff.Right;
		var start = right.StartOf(edit.BStart);
		var lines = new StringBuilder();
		TextMerge.AppendWithEndings(lines, mLeftLines.Slice(edit.AStart, edit.ACount), right.HasLineBreaks ? right.NewLine : mLeftLines.NewLine);

		if (lines.Length > 0 && start > 0 && right.Text[start - 1] is not '\n' and not '\r')
		{
			lines.Insert(0, right.NewLine);
		}

		if (lines.Length > 0 && edit.BEnd < right.Count && lines[^1] is not '\n' and not '\r')
		{
			lines.Append(right.NewLine);
		}

		mCurrent = block;
		mRightText.Replace(start, right.StartOf(edit.BEnd) - start, lines.ToString());
	}

	private double MapLine(double line, bool from_left)
	{
		var runs = new List<(int, int, int, int)>(mDiff.Edits.Count * 2 + 1);
		int left = 0, right = 0;

		void Add(int left_end, int right_end)
		{
			if (from_left ? left_end > left : right_end > right)
			{
				runs.Add(from_left ? (left, left_end - left, right, right_end - right) : (right, right_end - right, left, left_end - left));
			}

			left = left_end;
			right = right_end;
		}

		foreach (var edit in mDiff.Edits)
		{
			Add(edit.AStart, edit.BStart);
			Add(edit.AEnd, edit.BEnd);
		}

		Add(mDiff.Left.Count, mDiff.Right.Count);
		return ScrollSync.Map(runs, line);
	}

	private double UnifiedLineOf(double right_line)
	{
		var extra = 0;

		foreach (var edit in mDiff.Edits)
		{
			if (edit.BStart > right_line)
			{
				break;
			}

			extra += edit.ACount;
		}

		return right_line + extra;
	}

	private double RightLineOf(double unified_line)
	{
		var line = unified_line;

		for (var index = 0; index < mPlaces.Length && mPlaces[index].RemovedLine < unified_line; index++)
		{
			line -= Math.Min(mDiff.Edits[index].ACount, unified_line - mPlaces[index].RemovedLine);
		}

		return Math.Max(0, line);
	}

	public void Save() => Save(sure: false);

	private void Save(bool sure)
	{
		if (!IsDirty)
		{
			return;
		}

		var file = mRequest.Right;

		try
		{
			if (!sure && File.Exists(file.FilePath) && !File.ReadAllBytes(file.FilePath).AsSpan().SequenceEqual(mSavedBytes))
			{
				Notice.Ask("This file changed on disk since you opened it. Saving replaces what is there now.", "Don't save", ("Save anyway", () => Save(sure: true)));
				return;
			}

			var text = mRightText.Text;
			var bytes = file.Encode(text);
			TextFile.Write(file.FilePath, bytes);
			mSavedBytes = bytes;
			mSavedText = text;
			UpdateStatus();
			TitleChanged?.Invoke();
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
		{
			Notice.Ask($"Couldn't save: {exception.Message}", "OK");
		}
	}

	public bool HandleKey(KeyEventArgs e)
	{
		switch (e.Key, e.Modifiers())
		{
			case (Key.F8 or Key.F7, KeyModifiers.None) or (Key.Down, KeyModifiers.Alt):
				Go(1);
				return true;
			case (Key.F8 or Key.F7, KeyModifiers.Shift) or (Key.Up, KeyModifiers.Alt):
				Go(-1);
				return true;
			case (Key.OemPipe or Key.OemBackslash, KeyModifiers.Control):
				SetUnified(!IsUnified);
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

	public bool CanClose(Action close)
	{
		if (!IsDirty)
		{
			return true;
		}

		Notice.Ask("Your edits aren't saved.", "Keep editing", ("Save and close", () =>
		{
			Save();

			if (!IsDirty)
			{
				close();
			}
		}), ("Close without saving", close));
		return false;
	}
}
