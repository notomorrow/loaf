using Avalonia;
using Velopack;

namespace Loaf;

internal static class Program
{
	[STAThread]
	public static void Main(string[] args)
	{
		// First, before any window: the setup and the updater run Loaf with their own arguments and expect it to exit,
		// and an update downloaded last time is put in place here.
		VelopackApp.Build().Run();

		BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
	}

	public static AppBuilder BuildAvaloniaApp() =>
		AppBuilder.Configure<App>()
			.UsePlatformDetect()
			.WithInterFont()
			.LogToTrace();
}
