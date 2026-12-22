using Avalonia.Controls;
using Avalonia.Input;
using Loaf.ViewModels;

namespace Loaf.Views;

public sealed partial class HistoryView : UserControl
{
	private readonly ListAndDetail mLayout;

	public HistoryView()
	{
		InitializeComponent();
		mLayout = new ListAndDetail(Layout, Divider, Detail);
		mLayout.Fit(double.PositiveInfinity);
	}

	protected override void OnSizeChanged(SizeChangedEventArgs e)
	{
		base.OnSizeChanged(e);
		mLayout.Fit(e.NewSize.Width);
	}

	/// <summary>A click on a file shows its diff even when it was already selected, so a closed panel opens again.</summary>
	private void OnFilesTapped(object? sender, TappedEventArgs e)
	{
		if (DataContext is HistoryViewModel model && (e.Source as Control)?.DataContext is ChangeFileItem item)
		{
			model.Workspace.InspectRevision(item.File);
		}
	}

	private void OnFilesDoubleTapped(object? sender, TappedEventArgs e)
	{
		if (DataContext is HistoryViewModel model && (e.Source as Control)?.DataContext is ChangeFileItem item)
		{
			_ = model.Workspace.OpenDiffAsync(() => model.Workspace.Versions.CompareRevisionAsync(item.File));
		}
	}
}
