using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Loaf.ViewModels;

namespace Loaf.Views;

public sealed partial class HistoryView : UserControl
{
	/// <summary>Narrower than this, the change picked goes under the list rather than beside it.</summary>
	private const double kSideBySide = 640;

	private bool? mbStacked;

	public HistoryView()
	{
		InitializeComponent();
		Arrange(stacked: false);
	}

	protected override void OnSizeChanged(SizeChangedEventArgs e)
	{
		base.OnSizeChanged(e);
		Arrange(e.NewSize.Width < kSideBySide);
	}

	private void Arrange(bool stacked)
	{
		if (mbStacked == stacked)
		{
			return;
		}

		mbStacked = stacked;
		Layout.ColumnDefinitions.Clear();
		Layout.RowDefinitions.Clear();

		if (stacked)
		{
			Layout.RowDefinitions.Add(new RowDefinition(3, GridUnitType.Star) { MinHeight = 120 });
			Layout.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
			Layout.RowDefinitions.Add(new RowDefinition(2, GridUnitType.Star) { MinHeight = 120 });
		}
		else
		{
			Layout.ColumnDefinitions.Add(new ColumnDefinition(2, GridUnitType.Star) { MinWidth = 240 });
			Layout.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
			Layout.ColumnDefinitions.Add(new ColumnDefinition(3, GridUnitType.Star) { MinWidth = 260 });
		}

		foreach (var (control, place) in new (Control, int)[] { (Divider, 1), (Detail, 2) })
		{
			Grid.SetRow(control, stacked ? place : 0);
			Grid.SetColumn(control, stacked ? 0 : place);
		}

		Divider.ResizeDirection = stacked ? GridResizeDirection.Rows : GridResizeDirection.Columns;
		Divider.Width = stacked ? double.NaN : 1;
		Divider.Height = stacked ? 1 : double.NaN;
		Divider.HorizontalAlignment = stacked ? HorizontalAlignment.Stretch : HorizontalAlignment.Center;
		Divider.VerticalAlignment = stacked ? VerticalAlignment.Center : VerticalAlignment.Stretch;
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
