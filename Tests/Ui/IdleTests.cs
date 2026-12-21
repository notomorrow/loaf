using System.Reflection;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.VisualTree;
using Loaf.ViewModels;
using Loaf.Views;

namespace Loaf.Ui.Tests;

/// <summary>A window nobody touches draws nothing, so it costs neither the processor nor the graphics card.</summary>
[Collection(Sandbox.kName)]
public sealed class IdleTests(Sandbox sandbox)
{
	/// <summary>True while anything animates, which has a frame made sixty times a second whether it can be seen or not.
	/// Avalonia keeps this to itself.</summary>
	private static bool IsAnimating
	{
		get
		{
			const BindingFlags kAny = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
			var type = typeof(FormattedText).Assembly.GetType("Avalonia.Media.MediaContext", throwOnError: true)!;
			var clock = type.GetProperty("Clock", kAny)!.GetValue(type.GetProperty("Instance", kAny)!.GetValue(null))!;
			return (bool)clock.GetType().GetProperty("HasSubscriptions", kAny)!.GetValue(clock)!;
		}
	}

	private static async Task Until(Func<bool> done, string what)
	{
		for (var tries = 0; !done() && tries < 200; tries++)
		{
			await Task.Delay(25);
			Stage.Settle();
		}

		Assert.True(done(), what);
	}

	[Fact]
	public Task NothingAnimatesOnceAPageHasLoaded() => Stage.Run(async () =>
	{
		if (!sandbox.IsAvailable) return;
		File.WriteAllText(Path.Combine(Environment.GetEnvironmentVariable("CRUMB_CONFIG_FOLDER")!, "Loaf.json"),
			$$"""{ "workspaces": ["{{Sandbox.Workspace("ada")}}"], "theme": "dark", "lastSelection": "ws:{{Sandbox.Workspace("ada")}}" }""");
		var main = new MainViewModel();
		var window = new MainWindow { DataContext = main, Width = 1440, Height = 860 };
		window.Show();
		_ = main.InitializeAsync();
		await Until(() => main.Page is WorkspaceViewModel { IsLoaded: true, Files.IsLoaded: true }, "The workspace opens");
		await Until(() => !IsAnimating, "Nothing animates in a workspace that has loaded");

		var tabs = window.GetVisualDescendants().OfType<RadioButton>().Where(button => button.Classes.Contains("tab") && button.IsEffectivelyVisible).ToList();
		Assert.True(tabs.Count >= 5);

		foreach (var tab in tabs)
		{
			window.Click(tab);
			await Task.Delay(200);
			await Until(() => !IsAnimating, "Nothing animates after a tab was opened");
		}

		main.Close();
		window.Close();
	});

	[Fact]
	public Task ABusyBarRunsOnlyWhileItCanBeSeen() => Stage.Run(async () =>
	{
		var bar = new BusyBar { Width = 100, Height = 3 };
		var page = new Panel { Children = { bar } };
		var window = new Window { Width = 200, Height = 100, Content = page };
		window.Show();
		await Until(() => IsAnimating, "A bar on screen runs");

		bar.IsVisible = false;
		await Until(() => !IsAnimating, "A hidden bar stops");

		bar.IsVisible = true;
		await Until(() => IsAnimating, "It runs again when it is shown");

		page.IsVisible = false;
		await Until(() => !IsAnimating, "A bar on a hidden page stops");

		page.IsVisible = true;
		window.WindowState = WindowState.Minimized;
		await Until(() => !IsAnimating, "A bar in a minimised window stops");

		window.WindowState = WindowState.Normal;
		await Until(() => IsAnimating, "It runs again when the window is back");
		window.Close();
	});
}
