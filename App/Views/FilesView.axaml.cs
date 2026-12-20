using Avalonia.Controls;
using Avalonia.Input;
using Loaf.ViewModels;

namespace Loaf.Views;

public sealed partial class FilesView : UserControl
{
	public FilesView() => InitializeComponent();

	/// <summary>Double-clicking a folder opens or closes it; a file shows its history.</summary>
	private void OnTreeDoubleTapped(object? sender, TappedEventArgs e)
	{
		if (DataContext is not FilesViewModel model || (e.Source as Control)?.DataContext is not TreeRow row)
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
