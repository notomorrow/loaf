using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Threading;
using AvaloniaEdit;
using AvaloniaEdit.Document;
using AvaloniaEdit.Editing;
using AvaloniaEdit.Rendering;
using AvaloniaEdit.Search;
using Loaf.Diff;
using Loaf.Services;
using Loaf.Views;

namespace Loaf.Compare;

/// <summary>
/// A run of lines a pane colours, zero-based. Count 0 is a place between lines, where the other side has some.
/// Filled blocks are in use; a hollow one is a change left out of the result.
/// </summary>
public readonly record struct PaneBlock(int Id, int Start, int Count, Tone Tone, bool Filled = true)
{
	public int End => Start + Count;
}

/// <summary>Characters a pane highlights inside its blocks.</summary>
public readonly record struct PaneWord(TextSpan Span, Tone Tone);

/// <summary>
/// One text of a comparison: a code editor that colours blocks of lines and words in them, with a strip down its left
/// edge in the blocks' colours.
/// </summary>
public sealed class CodePane : Panel
{
	private readonly TextMateColorizer mColorizer;
	private readonly DispatcherTimer mRecolor;
	private string mScope = "";
	private bool mDark;

	public CodePane()
	{
		ClipToBounds = true;
		Editor = new TextEditor
		{
			ShowLineNumbers = true,
			Background = Brushes.Transparent,
			FontSize = 12.5,
			HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
			// The overview bar beside the panes scrolls them all.
			VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
		};
		Editor[!TemplatedControl.FontFamilyProperty] = new DynamicResourceExtension("LoafMono");
		Editor[!TemplatedControl.ForegroundProperty] = new DynamicResourceExtension("LoafText");
		Editor[!TextEditor.LineNumbersForegroundProperty] = new DynamicResourceExtension("LoafTextFaint");
		Editor.Options.EnableHyperlinks = false;
		Editor.Options.EnableEmailHyperlinks = false;
		Editor.Options.AllowScrollBelowDocument = false;
		Editor.Options.ConvertTabsToSpaces = false;
		Editor.TextArea.SelectionBrush = new SolidColorBrush(Color.FromArgb(0x50, 0xE9, 0xA8, 0x56));
		Editor.TextArea.SelectionCornerRadius = 0;
		Editor.TextArea.LeftMargins.Insert(0, new Strip(this));
		Editor.TextArea.LeftMargins.Add(new Control { Width = 8 });
		mColorizer = new TextMateColorizer(View);
		View.LineTransformers.Add(mColorizer);
		View.BackgroundRenderers.Add(new Painter(this));
		View.BackgroundRenderers.Add(new ColumnCarets(this));
		View.ScrollOffsetChanged += (_, _) => Moved?.Invoke();
		View.VisualLinesChanged += (_, _) => Moved?.Invoke();
		mRecolor = new DispatcherTimer(TimeSpan.FromMilliseconds(180), DispatcherPriority.Background, (_, _) => Recolor());
		mRecolor.Stop();
		Children.Add(Editor);
		SearchPanel.Install(Editor);

		// The pane someone last touched leads, and the others scroll after it.
		AddHandler(PointerWheelChangedEvent, (_, _) => Touched?.Invoke(this), RoutingStrategies.Tunnel);
		AddHandler(PointerPressedEvent, (_, _) => Touched?.Invoke(this), RoutingStrategies.Tunnel);
		AddHandler(KeyDownEvent, (_, _) => Touched?.Invoke(this), RoutingStrategies.Tunnel);
		AddHandler(PointerPressedEvent, (_, e) => StartColumn(e), RoutingStrategies.Tunnel);
		AddHandler(PointerPressedEvent, OnPressed, RoutingStrategies.Bubble, handledEventsToo: true);
	}

	public TextEditor Editor { get; }

	public TextView View => Editor.TextArea.TextView;

	public TextDocument Document => Editor.Document;

	public IReadOnlyList<PaneBlock> Blocks { get; private set; } = [];

	private IReadOnlyList<PaneWord> mWords = [];

	/// <summary>The id of the block the window is on, drawn with edges, or -1.</summary>
	public int Current { get; private set; } = -1;

	/// <summary>Raised when the text has scrolled or its lines have moved.</summary>
	public event Action? Moved;

	/// <summary>Raised when the mouse or keyboard acts on the pane.</summary>
	public event Action<CodePane>? Touched;

	/// <summary>Raised with a block's id when one is clicked.</summary>
	public event Action<int>? BlockPressed;

	private void OnPressed(object? sender, PointerPressedEventArgs e)
	{
		var line = LineAt(e.GetPosition(View).Y + Offset);

		foreach (var block in Blocks)
		{
			if (line >= block.Start && line < block.Start + Math.Max(block.Count, 0.5))
			{
				BlockPressed?.Invoke(block.Id);
				return;
			}
		}
	}

	/// <summary>Shift+Alt and a click or a drag picks a column from the caret to the mouse, as in Visual Studio. The editor
	/// only stretches one that is there already, so it starts here.</summary>
	private void StartColumn(PointerPressedEventArgs e)
	{
		const KeyModifiers keys = KeyModifiers.Alt | KeyModifiers.Shift;
		var area = Editor.TextArea;

		if (e.KeyModifiers == keys && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && Document is not null && area.Selection is not RectangleSelection)
		{
			area.Selection = new RectangleSelection(area, area.Selection.IsEmpty ? area.Caret.Position : area.Selection.StartPosition, area.Caret.Position);
		}
	}

	/// <summary>Shows a document, coloured as the code scope names.</summary>
	public void Show(TextDocument document, string scope, bool read_only)
	{
		if (Editor.Document is { } old)
		{
			old.Changed -= OnEdited;
			old.TextChanged -= OnTextChanged;
			old.UpdateFinished -= OnUpdated;
		}

		Editor.Document = document;
		Editor.IsReadOnly = read_only;
		mScope = scope;
		mDark = this.IsDark();
		mColorizer.Apply(document.Text, scope, mDark);
		document.Changed += OnEdited;
		document.TextChanged += OnTextChanged;
		document.UpdateFinished += OnUpdated;
	}

	public void SetBlocks(IReadOnlyList<PaneBlock> blocks, IReadOnlyList<PaneWord> words, int current)
	{
		Blocks = blocks;
		mWords = words;
		Current = current;
		Repaint();
	}

	public void SetCurrent(int current)
	{
		if (Current != current)
		{
			Current = current;
			Repaint();
		}
	}

	private void Repaint()
	{
		View.InvalidateLayer(KnownLayer.Background);

		foreach (var margin in Editor.TextArea.LeftMargins)
		{
			margin.InvalidateVisual();
		}
	}

	private void OnEdited(object? sender, DocumentChangeEventArgs e) =>
		mColorizer.Shift(Document.GetLineByOffset(e.Offset).LineNumber, CountBreaks(e.RemovedText.Text), CountBreaks(e.InsertedText.Text));

	private static int CountBreaks(string text)
	{
		var count = 0;

		for (var index = 0; index < text.Length; index++)
		{
			count += text[index] == '\n' || text[index] == '\r' && (index + 1 == text.Length || text[index + 1] != '\n') ? 1 : 0;
		}

		return count;
	}

	/// <summary>Keeps the caret in the column being typed in. The editor puts it as many characters into the last line as
	/// it was into the first, which is another place when one is indented with tabs, and Backspace goes by the caret.</summary>
	private void OnUpdated(object? sender, EventArgs e)
	{
		if (Editor.TextArea.Selection is RectangleSelection column)
		{
			Editor.TextArea.Caret.Position = column.EndPosition;

			// Where the arrows would have gone on from before the text moved.
			Editor.TextArea.Caret.DesiredXPos = double.NaN;
		}
	}

	private void OnTextChanged(object? sender, EventArgs e)
	{
		mRecolor.Stop();
		mRecolor.Start();
	}

	private void Recolor()
	{
		mRecolor.Stop();
		mColorizer.Apply(Document.Text, mScope, mDark, keep: true);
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
		mRecolor.Stop();
		base.OnDetachedFromVisualTree(e);
	}

	private void OnThemeChanged(object? sender, EventArgs e)
	{
		if (mDark != this.IsDark() && Document is not null)
		{
			mDark = this.IsDark();
			mColorizer.Apply(Document.Text, mScope, mDark);
		}

		Repaint();
	}

	/// <summary>How tall the shown part is.</summary>
	public double ViewHeight => View.Bounds.Height;

	public double Offset => View.VerticalOffset;

	public double MaxOffset => Math.Max(0, View.DocumentHeight - ViewHeight);

	/// <summary>Where a zero-based line starts, from the top of the text. A fraction falls inside the line.</summary>
	public double TopOf(double line)
	{
		if (Document is null || line <= 0)
		{
			return 0;
		}

		var whole = (int)line;

		if (whole >= Document.LineCount)
		{
			return View.DocumentHeight;
		}

		var top = View.GetVisualTopByDocumentLine(whole + 1);
		return line == whole ? top : top + (line - whole) * View.DefaultLineHeight;
	}

	/// <summary>The zero-based line at a height in the text, with a fraction for how far into it.</summary>
	public double LineAt(double height)
	{
		if (Document is null || height <= 0)
		{
			return 0;
		}

		if (height >= View.DocumentHeight)
		{
			return Document.LineCount;
		}

		var line = View.GetDocumentLineByVisualTop(height).LineNumber;
		return line - 1 + Math.Clamp((height - View.GetVisualTopByDocumentLine(line)) / View.DefaultLineHeight, 0, 1);
	}

	/// <summary>Where a line shows in the pane now, which can be above or below it.</summary>
	public double YOf(double line) => TopOf(line) - Offset;

	public void ScrollTo(double offset) => Scroll(View.HorizontalOffset, offset);

	/// <summary>Scrolls both ways, as far as the text goes. The editor's own ScrollToVerticalOffset does nothing.</summary>
	public void Scroll(double x, double y)
	{
		var room = Math.Max(0, ((IScrollable)Editor.TextArea).Extent.Width - View.Bounds.Width);
		((IScrollable)Editor.TextArea).Offset = new Vector(Math.Clamp(x, 0, room), Math.Clamp(y, 0, MaxOffset));
	}

	/// <summary>Scrolls so a block sits a third of the way down, or its start at the top when it's taller than that.</summary>
	public void Reveal(int start, int count)
	{
		var top = TopOf(start);
		var height = TopOf(start + count) - top;
		var room = Math.Max(View.DefaultLineHeight * 2, (ViewHeight - height) / 3);
		ScrollTo(top - Math.Min(room, ViewHeight / 3));
	}

	/// <summary>A caret on every line of a column that typing would go to. The editor draws the one on the caret's own
	/// line, so without these a column with no width can't be seen.</summary>
	private sealed class ColumnCarets(CodePane pane) : IBackgroundRenderer
	{
		public KnownLayer Layer => KnownLayer.Selection;

		public void Draw(TextView view, DrawingContext context)
		{
			var area = pane.Editor.TextArea;

			if (area.Selection is not RectangleSelection column || pane.Editor.Foreground is not { } brush)
			{
				return;
			}

			var from_right = column.EndPosition.VisualColumn < column.StartPosition.VisualColumn;

			foreach (var segment in column.Segments)
			{
				var number = view.Document.GetLineByOffset(segment.StartOffset).LineNumber;

				if (number == area.Caret.Line || view.GetVisualLine(number) is not { } line || !area.ReadOnlySectionProvider.CanInsert(segment.StartOffset))
				{
					continue;
				}

				var at = line.GetVisualPosition(from_right ? segment.StartVisualColumn : segment.EndVisualColumn, VisualYPosition.LineTop) - view.ScrollOffset;
				context.FillRectangle(brush, new Rect(Math.Round(at.X), at.Y, 1, view.DefaultLineHeight));
			}
		}
	}

	/// <summary>Draws the blocks behind the text.</summary>
	private sealed class Painter(CodePane pane) : IBackgroundRenderer
	{
		public KnownLayer Layer => KnownLayer.Background;

		public void Draw(TextView view, DrawingContext context)
		{
			if (view.VisualLines.Count == 0)
			{
				return;
			}

			var width = view.Bounds.Width;
			var height = view.Bounds.Height;

			for (var index = 0; index < pane.Blocks.Count; index++)
			{
				var block = pane.Blocks[index];
				var top = pane.YOf(block.Start);

				if (top > height)
				{
					break;
				}

				var bottom = block.Count == 0 ? top : pane.YOf(block.End);

				if (bottom < 0)
				{
					continue;
				}

				var current = block.Id == pane.Current;

				if (block.Count == 0)
				{
					context.FillRectangle(block.Tone.Brush(pane, current ? 0.9 : 0.5), new Rect(0, Math.Round(top) - 1, width, 2));
					continue;
				}

				if (block.Filled)
				{
					context.FillRectangle(block.Tone.Brush(pane, current ? 0.2 : 0.13), new Rect(0, top, width, bottom - top));
				}

				if (current || !block.Filled)
				{
					var edge = block.Tone.Brush(pane, current ? 0.75 : 0.3);

					// One outline goes round all the parts of a block.
					if (index == 0 || pane.Blocks[index - 1].Id != block.Id || pane.Blocks[index - 1].End != block.Start)
					{
						context.FillRectangle(edge, new Rect(0, Math.Round(top), width, 1));
					}

					if (index + 1 == pane.Blocks.Count || pane.Blocks[index + 1].Id != block.Id || pane.Blocks[index + 1].Start != block.End)
					{
						context.FillRectangle(edge, new Rect(0, Math.Round(bottom) - 1, width, 1));
					}
				}
			}

			var first = view.VisualLines[0].FirstDocumentLine.Offset;
			var last = view.VisualLines[^1].LastDocumentLine.EndOffset;

			foreach (var word in pane.mWords)
			{
				if (word.Span.Start >= last)
				{
					break;
				}

				if (word.Span.End <= first)
				{
					continue;
				}

				var segment = new TextSegment { StartOffset = word.Span.Start, Length = word.Span.Length };

				foreach (var rect in BackgroundGeometryBuilder.GetRectsForSegment(view, segment))
				{
					context.DrawRectangle(word.Tone.Brush(pane, 0.32), null, rect, 2, 2);
				}
			}
		}
	}

	/// <summary>The strip in the blocks' colours at the pane's left edge.</summary>
	private sealed class Strip : AbstractMargin
	{
		private readonly CodePane mPane;

		public Strip(CodePane pane)
		{
			mPane = pane;
			Width = 4;
			Margin = new Thickness(0, 0, 6, 0);
		}

		protected override void OnTextViewChanged(TextView? old_view, TextView? new_view)
		{
			if (old_view is not null)
			{
				old_view.VisualLinesChanged -= OnLinesChanged;
			}

			base.OnTextViewChanged(old_view!, new_view!);

			if (new_view is not null)
			{
				new_view.VisualLinesChanged += OnLinesChanged;
			}
		}

		private void OnLinesChanged(object? sender, EventArgs e) => InvalidateVisual();

		public override void Render(DrawingContext context)
		{
			foreach (var block in mPane.Blocks)
			{
				var top = mPane.YOf(block.Start);
				var bottom = block.Count == 0 ? top + 2 : mPane.YOf(block.End);

				if (bottom >= 0 && top <= Bounds.Height)
				{
					context.FillRectangle(block.Tone.Brush(mPane, block.Filled ? 0.95 : 0.3), new Rect(0, top, Bounds.Width, bottom - top));
				}
			}
		}
	}
}
