using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.VisualTree;

namespace Loaf.Views;

/// <summary>
/// The bar that slides while something loads. It only runs while it can be seen: Avalonia keeps an animation going in a
/// control that is hidden, which has the whole window drawn sixty times a second for nothing.
/// </summary>
public sealed class BusyBar : ProgressBar
{
	private readonly List<Visual> mWatched = [];

	protected override Type StyleKeyOverride => typeof(ProgressBar);

	protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
	{
		base.OnAttachedToVisualTree(e);

		// Hidden with any of these, a tab's page or the window say.
		foreach (var visual in this.GetSelfAndVisualAncestors())
		{
			visual.PropertyChanged += OnWatchedChanged;
			mWatched.Add(visual);
		}

		Update();
	}

	protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
	{
		base.OnDetachedFromVisualTree(e);

		foreach (var visual in mWatched)
		{
			visual.PropertyChanged -= OnWatchedChanged;
		}

		mWatched.Clear();
		Update();
	}

	private void OnWatchedChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
	{
		if (e.Property == IsVisibleProperty || e.Property == Window.WindowStateProperty)
		{
			Update();
		}
	}

	private void Update() =>
		IsIndeterminate = mWatched.Count > 0
			&& mWatched.All(visual => visual.IsVisible && visual is not Window { WindowState: WindowState.Minimized });
}
