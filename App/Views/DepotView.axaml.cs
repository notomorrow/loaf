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

	/// <summary>Clicking a file again shows its newest revision in the panel.</summary>
	private void OnTreeTapped(object? sender, TappedEventArgs e)
	{
		if (mModel is not null && (e.Source as Control)?.DataContext is TreeRow { IsFolder: false } row)
		{
			mModel.Workspace.PreviewFile(row, depot: true, row.Size);
		}
	}

	/// <summary>Picking one file, with the mouse, the keys or a screen reader, shows it in the panel. The tree's own
	/// changes to its selection, on a refresh or a reveal, don't.</summary>
	private void OnTreeSelectionChanged(object? sender, SelectionChangedEventArgs e)
	{
		if (mbSettled && mModel is { IsSelecting: false } && sender is ListBox { SelectedItems.Count: 1, SelectedItem: TreeRow { IsFolder: false } row })
		{
			mModel.Workspace.PreviewFile(row, depot: true, row.Size);
		}
	}

	/// <summary>Double-clicking a folder opens or closes it; a file shows its history.</summary>
	private void OnTreeDoubleTapped(object? sender, TappedEventArgs e)
	{
		if (DataContext is not DepotViewModel model || (e.Source as Control)?.DataContext is not TreeRow row)
		{
			return;
		}

		if (row.IsFolder)
		{
			model.ToggleCommand.Execute(row);
		}
		else
		{
			model.Workspace.History.ShowFile(row.Path);
		}
	}
}
