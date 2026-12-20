using System.ComponentModel;
using Avalonia.Controls;
using Loaf.ViewModels;

namespace Loaf.Views;

public sealed partial class WorkspaceView : UserControl
{
	private const double kDefaultFilePaneWidth = 340;
	private WorkspaceViewModel? mModel;
	private double mFilePaneWidth = kDefaultFilePaneWidth;

	public WorkspaceView() => InitializeComponent();

	protected override void OnDataContextChanged(EventArgs e)
	{
		base.OnDataContextChanged(e);

		if (mModel is not null)
		{
			mModel.PropertyChanged -= OnModelChanged;
		}

		mModel = DataContext as WorkspaceViewModel;

		if (mModel is not null)
		{
			mModel.PropertyChanged += OnModelChanged;
			ApplyFilePane();
		}
	}

	private void OnModelChanged(object? sender, PropertyChangedEventArgs e)
	{
		if (e.PropertyName == nameof(WorkspaceViewModel.IsFilePaneOpen))
		{
			ApplyFilePane();
		}
	}

	/// <summary>Gives the file pane's column its width back when it opens, or none when it closes, keeping what the
	/// splitter last made it.</summary>
	private void ApplyFilePane()
	{
		if (this.FindControl<Grid>("Body") is not { } body || mModel is null)
		{
			return;
		}

		var column = body.ColumnDefinitions[0];

		if (mModel.IsFilePaneOpen)
		{
			column.Width = new GridLength(mFilePaneWidth);
		}
		else
		{
			if (column.Width.IsAbsolute && column.Width.Value > 0)
			{
				mFilePaneWidth = column.Width.Value;
			}

			column.Width = new GridLength(0);
		}
	}
}
