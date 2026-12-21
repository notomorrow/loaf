using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;

namespace Loaf.Compare;

/// <summary>One line that says something and may ask what to do about it, shown above the panes until answered.</summary>
public sealed class NoticeBar : Border
{
	private readonly TextBlock mText = new() { VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
	private readonly StackPanel mButtons = new() { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };

	public NoticeBar()
	{
		IsVisible = false;
		Padding = new Thickness(12, 5, 8, 5);
		BorderThickness = new Thickness(0, 0, 0, 1);
		this[!BackgroundProperty] = new DynamicResourceExtension("LoafAccentSoft");
		this[!BorderBrushProperty] = new DynamicResourceExtension("LoafBorder");
		var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 12 };
		Grid.SetColumn(mButtons, 1);
		grid.Children.Add(mText);
		grid.Children.Add(mButtons);
		Child = grid;
	}

	public string Text => IsVisible ? mText.Text ?? "" : "";

	/// <summary>Shows text with a button that only puts the bar away, first and stressed, and one per other choice.</summary>
	public void Ask(string text, string stay, params (string Label, Action Act)[] choices)
	{
		mText.Text = text;
		mButtons.Children.Clear();
		Add(stay, "accent", () => { });

		foreach (var (label, act) in choices)
		{
			Add(label, "subtle", act);
		}

		IsVisible = true;
	}

	public void Hide() => IsVisible = false;

	private void Add(string label, string look, Action act)
	{
		var button = new Button { Content = label, Classes = { look }, Padding = new Thickness(10, 3) };
		button.Click += (_, _) =>
		{
			Hide();
			act();
		};
		mButtons.Children.Add(button);
	}
}
