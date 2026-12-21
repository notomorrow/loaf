using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using Loaf.Bridge;
using Loaf.Compare;
using Loaf.Services;
using Loaf.ViewModels;
using Loaf.Views;

namespace Loaf;

public sealed class App : Application
{
	public override void Initialize() => AvaloniaXamlLoader.Load(this);

	/// <summary>What another program started Loaf for, or null when Loaf opens as itself.</summary>
	public static CompareCommand? Command { get; set; }

	public override void OnFrameworkInitializationCompleted()
	{
		if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime tool && Command is { } command)
		{
			var settings = new SettingsStore();
			settings.Load();
			RequestedThemeVariant = settings.Current.Theme == "light" ? ThemeVariant.Light : ThemeVariant.Dark;

			if (command.UsesCrumb)
			{
				tool.Exit += (_, _) => CrumbCore.Instance.Dispose();
			}

			tool.ShutdownMode = ShutdownMode.OnExplicitShutdown;
			_ = command.RunAsync(code => tool.Shutdown(code));
		}
		else if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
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
