using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace Loaf.Compare;

/// <summary>Says why there is nothing to compare or merge, when another program asked for a window.</summary>
public sealed class MessagePanel : IComparePanel
{
	private readonly Button mClose = new() { Content = "Close", Classes = { "accent" }, HorizontalAlignment = HorizontalAlignment.Center };

	public MessagePanel(string title, string text, int exit_code)
	{
		Title = $"{title} · Loaf";
		ExitCode = exit_code;
		mClose.Click += (_, _) => CloseRequested?.Invoke();
		View = new StackPanel
		{
			VerticalAlignment = VerticalAlignment.Center,
			HorizontalAlignment = HorizontalAlignment.Center,
			Spacing = 12,
			Margin = new Thickness(28),
			MaxWidth = 460,
			Children =
			{
				new TextBlock { Text = title, Classes = { "h3" }, HorizontalAlignment = HorizontalAlignment.Center },
				new SelectableTextBlock { Text = text, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center },
				mClose,
			},
		};
	}

	public Control View { get; }

	public string Title { get; }

	public int ExitCode { get; }

	public event Action? TitleChanged
	{
		add { }
		remove { }
	}

	public event Action? CloseRequested;

	public void OnShown() => mClose.Focus();

	public bool HandleKey(KeyEventArgs e)
	{
		if (e.Key != Key.Escape)
		{
			return false;
		}

		CloseRequested?.Invoke();
		return true;
	}

	public bool CanClose(Action close) => true;
}
