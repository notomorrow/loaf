using Avalonia.Controls;
using Avalonia.Input;
using Loaf.ViewModels;

namespace Loaf.Views;

public sealed partial class ShelvesView : UserControl
{
	private readonly ListAndDetail mLayout;

	public ShelvesView()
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
		if (DataContext is ShelvesViewModel model && (e.Source as Control)?.DataContext is ShelfFileItem file)
		{
			model.Workspace.InspectShelved(file);
		}
	}

	private void OnFilesDoubleTapped(object? sender, TappedEventArgs e)
	{
		if (DataContext is ShelvesViewModel model && (e.Source as Control)?.DataContext is ShelfFileItem file)
		{
			model.CompareCommand.Execute(file);
		}
	}
}
