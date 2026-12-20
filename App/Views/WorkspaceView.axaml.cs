using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Input;
using Loaf.ViewModels;

namespace Loaf.Views;

/// <summary>
/// Gives the workspace page's side columns their widths: the file trees on the left and the diff or preview panel on
/// the right each take the room the splitter last gave them while they show, and none while they're hidden.
/// </summary>
public sealed partial class WorkspaceView : UserControl
{
	private const double kDefaultFilePaneWidth = 340;
	private const double kMinInspectorWidth = 320;
	private const double kMinCenterWidth = 520;

	private WorkspaceViewModel? mModel;
	private double mFilePaneWidth = kDefaultFilePaneWidth;
	private double mInspectorWidth;

	public WorkspaceView()
	{
		InitializeComponent();

		if (this.FindControl<Grid>("Body") is { } body)
		{
			body.ColumnDefinitions[2].MinWidth = kMinCenterWidth;
		}
	}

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
			mInspectorWidth = Math.Max(kMinInspectorWidth, mModel.Main.Settings.Current.InspectorWidth);
			mModel.PropertyChanged += OnModelChanged;
			ApplyFilePane();
			ApplyInspector();
		}
	}

	private void OnModelChanged(object? sender, PropertyChangedEventArgs e)
	{
		if (e.PropertyName == nameof(WorkspaceViewModel.IsFilePaneOpen))
		{
			ApplyFilePane();
		}
		else if (e.PropertyName == nameof(WorkspaceViewModel.IsInspectorDocked))
		{
			ApplyInspector();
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

	/// <summary>The panel's column: its remembered width while it shows here, never so wide the lists can't fit, and
	/// nothing while it's closed or in its own window.</summary>
	private void ApplyInspector()
	{
		if (this.FindControl<Grid>("Body") is not { } body || mModel is null)
		{
			return;
		}

		var column = body.ColumnDefinitions[4];

		if (mModel.IsInspectorDocked)
		{
			var room = body.Bounds.Width - body.ColumnDefinitions[0].ActualWidth - kMinCenterWidth;
			var width = room > kMinInspectorWidth ? Math.Min(mInspectorWidth, room) : kMinInspectorWidth;
			column.MinWidth = kMinInspectorWidth;
			column.Width = new GridLength(width);
		}
		else
		{
			Remember(column);
			column.MinWidth = 0;
			column.Width = new GridLength(0);
		}
	}

	private void OnInspectorResized(object? sender, VectorEventArgs e)
	{
		if (this.FindControl<Grid>("Body") is { } body)
		{
			Remember(body.ColumnDefinitions[4]);
		}
	}

	private void Remember(ColumnDefinition column)
	{
		if (mModel is null || !column.Width.IsAbsolute || column.Width.Value < kMinInspectorWidth)
		{
			return;
		}

		mInspectorWidth = column.Width.Value;

		if (Math.Abs(mModel.Main.Settings.Current.InspectorWidth - mInspectorWidth) >= 1)
		{
			mModel.Main.Settings.Current.InspectorWidth = mInspectorWidth;
			mModel.Main.Settings.Save();
		}
	}
}
