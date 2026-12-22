using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Loaf.ViewModels;

namespace Loaf.Views;

public sealed partial class DepotView : UserControl
{
	private DepotViewModel? mModel;

	public DepotView() => InitializeComponent();

	protected override void OnDataContextChanged(EventArgs e)
	{
		base.OnDataContextChanged(e);

		if (mModel is not null)
		{
			mModel.Revealed -= OnRevealed;
		}

		mModel = DataContext as DepotViewModel;

		if (mModel is not null)
		{
			mModel.Revealed += OnRevealed;
		}
	}

	/// <summary>False while the view is being shown again, as on coming back to the page, when the list puts its
	/// selection back: that isn't someone picking a file.</summary>
	private bool mbSettled;

	protected override void OnAttachedToVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
	{
		base.OnAttachedToVisualTree(e);
		mbSettled = false;
		Dispatcher.UIThread.Post(() => mbSettled = true, DispatcherPriority.Background);
	}

	protected override void OnDetachedFromVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
	{
		mbSettled = false;
		base.OnDetachedFromVisualTree(e);
	}

	private void OnRevealed(TreeRow row) =>
		Dispatcher.UIThread.Post(() => this.FindControl<ListBox>("Tree")?.ScrollIntoView(row), DispatcherPriority.Background);

	/// <summary>Clicking a file or folder brings up its history, and a file whole in the panel, also when it was selected
	/// already.</summary>
	private void OnTreeTapped(object? sender, TappedEventArgs e)
	{
		if (mModel is not null && TreeClicks.PickedRow(e) is { } row)
		{
			if (mModel.IsWorkspaceStream)
			{
				mModel.Workspace.Pick(row, depot: true, clicked: true);
			}
			else
			{
				mModel.Workspace.PreviewFile(row, depot: true, row.Size, streamOverride: mModel.SelectedStream);
			}
		}
	}

	/// <summary>Picking one row, with the keys or a screen reader as well, shows it in the panel. The tree's own
	/// changes to its selection, on a refresh or a reveal, don't.</summary>
	private void OnTreeSelectionChanged(object? sender, SelectionChangedEventArgs e)
	{
		if (mbSettled && mModel is { IsSelecting: false } && sender is ListBox { SelectedItems.Count: 1, SelectedItem: TreeRow row })
		{
			if (mModel.IsWorkspaceStream)
			{
				mModel.Workspace.Pick(row, depot: true, clicked: false);
			}
			else
			{
				mModel.Workspace.PreviewFile(row, depot: true, row.Size, streamOverride: mModel.SelectedStream);
			}
		}
	}

	/// <summary>Double-clicking a folder opens or closes it; a file compares against workspace when preference is diff.</summary>
	private void OnTreeDoubleTapped(object? sender, TappedEventArgs e)
	{
		if (mModel is null || TreeClicks.PickedRow(e) is not { } row)
		{
			return;
		}

		if (row.IsFolder)
		{
			mModel.ToggleCommand.Execute(row);
		}
		else if (mModel.IsWorkspaceStream && mModel.Workspace.Main.Settings.Current.DefaultTreeDoubleClick == "diff")
		{
			mModel.CompareWithWorkspaceCommand.Execute(null);
		}
	}

	private void OnTreeKeyDown(object? sender, KeyEventArgs e)
	{
		if (mModel is null || sender is not ListBox { SelectedItem: TreeRow row })
		{
			return;
		}

		if (e.Key == Key.Right && row.IsFolder && !row.IsExpanded)
		{
			mModel.SetExpanded(row, expand: true);
			e.Handled = true;
		}
		else if (e.Key == Key.Left)
		{
			if (row.IsFolder && row.IsExpanded)
			{
				mModel.SetExpanded(row, expand: false);
				e.Handled = true;
			}
			else if (mModel.SelectParentOf(row) is not null)
			{
				e.Handled = true;
			}
		}
	}
}
