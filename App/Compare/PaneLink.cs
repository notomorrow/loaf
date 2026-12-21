using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;

namespace Loaf.Compare;

/// <summary>A block on the left pane and the lines it answers to on the right one.</summary>
public readonly record struct Link(int Id, int LeftStart, int LeftCount, int RightStart, int RightCount, Tone Tone, bool Filled);

/// <summary>A button beside a block, on the left or right edge of the space between two panes.</summary>
public readonly record struct LinkButton(int Id, bool OnRight, string Icon, string Tip, bool IsOn, Tone Tone);

/// <summary>
/// The space between two panes. Bands join each block to its lines on the other side, however far apart they are, and
/// buttons on the bands move a block across.
/// </summary>
public sealed class PaneLink : Panel
{
	public const double kWidth = 44;

	private readonly CodePane mLeft;
	private readonly CodePane mRight;
	private readonly Bands mBands;
	private readonly Buttons mButtons;
	private IReadOnlyList<Link> mLinks = [];
	private int mCurrent = -1;

	public PaneLink(CodePane left, CodePane right)
	{
		mLeft = left;
		mRight = right;
		Width = kWidth;
		ClipToBounds = true;
		mBands = new Bands(this);
		mButtons = new Buttons(this);
		Children.Add(mBands);
		Children.Add(mButtons);
		left.Moved += OnMoved;
		right.Moved += OnMoved;
		ActualThemeVariantChanged += (_, _) => mButtons.Repaint();
		SizeChanged += (_, _) => OnMoved();
	}

	/// <summary>Raised with a block's id and side when its button is pressed.</summary>
	public event Action<int, bool>? Pressed;

	public void Set(IReadOnlyList<Link> links, IReadOnlyList<LinkButton> buttons, int current)
	{
		mLinks = links;
		mCurrent = current;
		mButtons.Set(buttons);
		OnMoved();
	}

	public void SetCurrent(int current)
	{
		mCurrent = current;
		mBands.InvalidateVisual();
	}

	private void OnMoved()
	{
		mBands.InvalidateVisual();
		mButtons.Follow();
	}

	private sealed class Bands(PaneLink link) : Control
	{
		public override void Render(DrawingContext context)
		{
			var width = Bounds.Width;
			var height = Bounds.Height;

			foreach (var item in link.mLinks)
			{
				var left_top = link.mLeft.YOf(item.LeftStart);
				var left_bottom = item.LeftCount == 0 ? left_top + 1 : link.mLeft.YOf(item.LeftStart + item.LeftCount);
				var right_top = link.mRight.YOf(item.RightStart);
				var right_bottom = item.RightCount == 0 ? right_top + 1 : link.mRight.YOf(item.RightStart + item.RightCount);

				if ((left_top > height && right_top > height) || (left_bottom < 0 && right_bottom < 0))
				{
					continue;
				}

				var current = item.Id == link.mCurrent;
				var shape = new StreamGeometry();

				using (var path = shape.Open())
				{
					path.BeginFigure(new Point(0, left_top), true);
					path.CubicBezierTo(new Point(width * 0.5, left_top), new Point(width * 0.5, right_top), new Point(width, right_top));
					path.LineTo(new Point(width, right_bottom));
					path.CubicBezierTo(new Point(width * 0.5, right_bottom), new Point(width * 0.5, left_bottom), new Point(0, left_bottom));
					path.EndFigure(true);
				}

				var pen = new Pen(item.Tone.Brush(this, current ? 0.75 : 0.35));
				context.DrawGeometry(item.Filled ? item.Tone.Brush(this, current ? 0.2 : 0.13) : null, pen, shape);
			}
		}
	}

	/// <summary>Real buttons, each kept beside its block while any of the block shows. Only those in sight exist, so a
	/// file with a thousand changes costs no more than one with ten.</summary>
	private sealed class Buttons(PaneLink link) : Panel
	{
		private const double kSize = 20;

		private readonly List<(LinkButton Item, double Y)> mShown = [];
		private readonly Dictionary<int, Link> mById = [];
		private IReadOnlyList<LinkButton> mItems = [];

		public void Set(IReadOnlyList<LinkButton> items)
		{
			mItems = items;
			mById.Clear();

			foreach (var block in link.mLinks)
			{
				mById[block.Id] = block;
			}
		}

		/// <summary>Finds the blocks in sight and gives each a button.</summary>
		public void Follow()
		{
			var height = link.Bounds.Height;
			mShown.Clear();

			foreach (var item in mItems)
			{
				var block = mById[item.Id];
				var pane = item.OnRight ? link.mRight : link.mLeft;
				var (start, count) = item.OnRight ? (block.RightStart, block.RightCount) : (block.LeftStart, block.LeftCount);
				var top = pane.YOf(start);

				if (top >= height)
				{
					break;
				}

				var bottom = count == 0 ? top + kSize : Math.Max(top + kSize, pane.YOf(start + count));

				if (bottom > 0)
				{
					// A block that starts above the pane keeps its button in sight until the block is gone.
					mShown.Add((item, Math.Round(Math.Min(Math.Max(top, 2), bottom - kSize))));
				}
			}

			while (Children.Count < mShown.Count)
			{
				var button = new Button { Width = kSize, Height = kSize, Classes = { "link" }, Focusable = false };
				var index = Children.Count;
				button.Content = new TextBlock { Classes = { "icon" }, FontSize = 11 };
				button.Click += (_, _) => link.Pressed?.Invoke(mShown[index].Item.Id, mShown[index].Item.OnRight);
				Children.Add(button);
			}

			if (Children.Count > mShown.Count)
			{
				Children.RemoveRange(mShown.Count, Children.Count - mShown.Count);
			}

			for (var index = 0; index < mShown.Count; index++)
			{
				var item = mShown[index].Item;
				var button = (Button)Children[index];

				if (button.Tag is LinkButton shown && shown == item)
				{
					continue;
				}

				button.Tag = item;
				((TextBlock)button.Content!).Text = item.Icon;
				ToolTip.SetTip(button, item.Tip);
				Paint(button, item);
			}

			InvalidateArrange();
		}

		/// <summary>Colours every button again, as when the theme changes.</summary>
		public void Repaint()
		{
			foreach (var child in Children)
			{
				if (child is Button { Tag: LinkButton item } button)
				{
					Paint(button, item);
				}
			}
		}

		private void Paint(Button button, LinkButton item)
		{
			button.Background = item.Tone.Brush(link, item.IsOn ? 0.95 : 0.22);
			button.Foreground = item.IsOn && link.TryFindResource("LoafWindow", link.ActualThemeVariant, out var found) && found is IBrush dark
				? dark
				: item.Tone.Brush(link);
		}

		protected override Size ArrangeOverride(Size size)
		{
			for (var index = 0; index < Children.Count; index++)
			{
				var (item, y) = mShown[index];
				Children[index].Arrange(new Rect(item.OnRight ? size.Width - kSize - 2 : 2, y, kSize, kSize));
			}

			return size;
		}
	}
}

/// <summary>A slim map of a whole text: where its blocks are, and which part shows. A click goes there.</summary>
public sealed class OverviewBar : Control
{
	private readonly CodePane mPane;

	public OverviewBar(CodePane pane)
	{
		mPane = pane;
		Width = 12;
		Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand);
		pane.Moved += InvalidateVisual;
	}

	/// <summary>Raised before a click scrolls the pane, so the others follow it.</summary>
	public event Action<CodePane>? Touched;

	public override void Render(DrawingContext context)
	{
		context.FillRectangle(Tone.Quiet.Brush(this, 0.08), new Rect(Bounds.Size));
		var total = Math.Max(mPane.View.DocumentHeight, mPane.ViewHeight);

		if (total <= 0)
		{
			return;
		}

		var scale = Bounds.Height / total;
		context.FillRectangle(Tone.Quiet.Brush(this, 0.22), new Rect(0, mPane.Offset * scale, Bounds.Width, Math.Max(8, mPane.ViewHeight * scale)));

		foreach (var block in mPane.Blocks)
		{
			var top = mPane.TopOf(block.Start) * scale;
			var height = Math.Max(3, (mPane.TopOf(block.End) - mPane.TopOf(block.Start)) * scale);
			context.FillRectangle(block.Tone.Brush(this, block.Filled ? 0.9 : 0.35), new Rect(3, Math.Min(top, Bounds.Height - 3), Bounds.Width - 5, height));
		}
	}

	protected override void OnPointerPressed(Avalonia.Input.PointerPressedEventArgs e)
	{
		base.OnPointerPressed(e);
		e.Pointer.Capture(this);
		Go(e.GetPosition(this).Y);
	}

	protected override void OnPointerMoved(Avalonia.Input.PointerEventArgs e)
	{
		base.OnPointerMoved(e);

		if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
		{
			Go(e.GetPosition(this).Y);
		}
	}

	private void Go(double y)
	{
		Touched?.Invoke(mPane);
		mPane.ScrollTo(y / Math.Max(1, Bounds.Height) * mPane.View.DocumentHeight - mPane.ViewHeight / 2);
	}
}
