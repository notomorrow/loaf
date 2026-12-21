using Avalonia.Controls;
using Avalonia.Input;
using Loaf.ViewModels;

namespace Loaf.Views;

public sealed partial class ChangesView : UserControl
{
	public ChangesView() => InitializeComponent();

	/// <summary>A click on a file shows its diff even when it was already selected, so a closed panel opens again.</summary>
	private void OnListTapped(object? sender, TappedEventArgs e)
	{
		if (DataContext is ChangesViewModel model && (e.Source as Control)?.DataContext is FileRow file)
		{
			model.Workspace.InspectLocal(file);
		}
	}

	private void OnListDoubleTapped(object? sender, TappedEventArgs e)
	{
		if (DataContext is ChangesViewModel model && (e.Source as Control)?.DataContext is FileRow file)
		{
			_ = model.OpenAsync(file);
		}
	}
}
