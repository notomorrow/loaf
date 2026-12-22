using Avalonia.Controls;
using Avalonia.Interactivity;
using Loaf.ViewModels;

namespace Loaf.Views;

public sealed partial class WelcomeView : UserControl
{
	public WelcomeView() => InitializeComponent();

	private void OnRemoveWorkspace(object? sender, RoutedEventArgs e)
	{
		if (sender is Control { DataContext: WorkspaceNode node } && DataContext is WelcomeViewModel welcome)
		{
			welcome.Main.RemoveWorkspace(node);
		}
	}
}
