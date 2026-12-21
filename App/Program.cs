using Avalonia;
using Loaf.Compare;
using Velopack;

namespace Loaf;

internal static class Program
{
	[STAThread]
	public static int Main(string[] args)
	{
		// Crumb runs Loaf this way for a moment to hand files over, so it comes before anything that takes time.
		if (WorkspaceFiles.RunAsTool(args) is { } tool_code)
		{
			return tool_code;
		}

		var command = CompareCommand.Parse(args, out var problem, out var is_help);

		// First, before any window: the setup and the updater run Loaf with their own arguments and expect it to exit,
		// and an update downloaded last time is put in place here. Not when another program is waiting for this one to
		// end, though: the restart an update takes would look like the end.
		VelopackApp.Build().SetAutoApplyOnStartup(command is null).Run();

		if (problem is not null)
		{
			CompareCommand.Print(problem);
			return is_help ? 0 : CompareCommand.kFailed;
		}

		if (command?.RunWithoutWindow() is { } code)
		{
			return code;
		}

		App.Command = command;
		return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
	}

	public static AppBuilder BuildAvaloniaApp() =>
		AppBuilder.Configure<App>()
			.UsePlatformDetect()
			.WithInterFont()
			.LogToTrace();
}
