using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Loaf.Bridge;
using Loaf.ViewModels;
using Loaf.Views;

namespace Loaf;

public sealed class App : Application
{
	public override void Initialize() => AvaloniaXamlLoader.Load(this);

	public override void OnFrameworkInitializationCompleted()
	{
		if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
		{
			var main = new MainViewModel();
			var window = new MainWindow { DataContext = main };
			main.Host = window;
			desktop.MainWindow = window;
			desktop.ShutdownRequested += (_, _) => CrumbCore.Instance.Dispose();
			_ = main.InitializeAsync();
		}

		base.OnFrameworkInitializationCompleted();
	}
}
