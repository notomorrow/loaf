using Avalonia.Controls;
using Avalonia.Layout;

namespace Loaf.Views;

/// <summary>Lays out a list and what is picked in it: side by side or, when there is too little room for that, with what
/// is picked under the list.</summary>
/// <param name="layout">The grid that holds the list, the divider and the detail, in that order.</param>
internal sealed class ListAndDetail(Grid layout, GridSplitter divider, Control detail)
{
	/// <summary>Narrower than this, what is picked goes under the list rather than beside it.</summary>
	private const double kSideBySide = 640;

	private bool? mbStacked;

	public void Fit(double width)
	{
		var stacked = width < kSideBySide;

		if (mbStacked == stacked)
		{
			return;
		}

		mbStacked = stacked;
		layout.ColumnDefinitions.Clear();
		layout.RowDefinitions.Clear();

		if (stacked)
		{
			layout.RowDefinitions.Add(new RowDefinition(3, GridUnitType.Star) { MinHeight = 120 });
			layout.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
			layout.RowDefinitions.Add(new RowDefinition(2, GridUnitType.Star) { MinHeight = 120 });
		}
		else
		{
			layout.ColumnDefinitions.Add(new ColumnDefinition(2, GridUnitType.Star) { MinWidth = 240 });
			layout.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
			layout.ColumnDefinitions.Add(new ColumnDefinition(3, GridUnitType.Star) { MinWidth = 260 });
		}

		foreach (var (control, place) in new (Control, int)[] { (divider, 1), (detail, 2) })
		{
			Grid.SetRow(control, stacked ? place : 0);
			Grid.SetColumn(control, stacked ? 0 : place);
		}

		divider.ResizeDirection = stacked ? GridResizeDirection.Rows : GridResizeDirection.Columns;
		divider.Width = stacked ? double.NaN : 1;
		divider.Height = stacked ? 1 : double.NaN;
		divider.HorizontalAlignment = stacked ? HorizontalAlignment.Stretch : HorizontalAlignment.Center;
		divider.VerticalAlignment = stacked ? VerticalAlignment.Center : VerticalAlignment.Stretch;
	}
}
