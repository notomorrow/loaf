using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;

namespace Loaf.Compare;

/// <summary>Buttons over the first line of an open block in the unified merge.</summary>
public readonly record struct Lens(int Id, int Line, IReadOnlyList<(string Label, Action Act)> Actions);

/// <summary>Keeps each open block's buttons at the right end of its first line while the text scrolls.</summary>
public sealed class LensLayer : Panel
{
	private readonly CodePane mPane;
	private readonly List<Lens> mShown = [];
	private IReadOnlyList<Lens> mItems = [];

	public LensLayer(CodePane pane)
	{
		mPane = pane;
		ClipToBounds = true;
		pane.Moved += () => Follow(is_new: false);
		SizeChanged += (_, _) => Follow(is_new: false);
	}

	public IReadOnlyList<Lens> Items => mItems;

	public void Set(IReadOnlyList<Lens> items)
	{
		mItems = items;
		Follow(is_new: true);
	}

	/// <summary>Makes the buttons of the blocks in sight. The rest don't exist until they are scrolled to.</summary>
	private void Follow(bool is_new)
	{
		var shown = mItems.Where(item => mPane.YOf(item.Line) is > -20 and var y && y < Bounds.Height).ToList();

		if (is_new || !shown.SequenceEqual(mShown))
		{
			mShown.Clear();
			mShown.AddRange(shown);
			Children.Clear();
			Children.AddRange(shown.Select(Make));
		}

		InvalidateArrange();
	}

	private static Border Make(Lens item)
	{
		var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 1 };

		foreach (var (label, act) in item.Actions)
		{
			var button = new Button { Content = label, Classes = { "tool" }, Padding = new Thickness(7, 0), FontSize = 11.5, Focusable = false };
			button.Click += (_, _) => act();
			row.Children.Add(button);
		}

		var host = new Border { Child = row, CornerRadius = new CornerRadius(3), VerticalAlignment = VerticalAlignment.Top };
		host[!Border.BackgroundProperty] = new DynamicResourceExtension("LoafRaised");
		return host;
	}

	protected override Size ArrangeOverride(Size size)
	{
		for (var index = 0; index < Children.Count; index++)
		{
			var child = Children[index];
			child.Arrange(new Rect(Math.Max(0, size.Width - child.DesiredSize.Width - 20), mPane.YOf(mShown[index].Line), child.DesiredSize.Width, mPane.View.DefaultLineHeight));
		}

		return size;
	}
}
