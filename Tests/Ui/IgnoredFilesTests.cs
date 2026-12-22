using Loaf.Bridge;
using Loaf.Services;
using Loaf.ViewModels;
using Loaf.Views;

namespace Loaf.Ui.Tests;

/// <summary>A build's files don't have the workspace scanned, and a dialog doesn't wait for a scan.</summary>
[Collection(Sandbox.kName)]
public sealed class IgnoredFilesTests(Sandbox sandbox) : IDisposable
{
	private static string Ada => Sandbox.Workspace("ada");

	private static async Task<bool> Touched(params string[] paths) =>
		(await CrumbCore.Instance.Call(Sessions.Lane(Ada, "watch"), "ws.touched", new { paths })).GetProperty("touched").GetBoolean();

	private static async Task Until(Func<bool> done, string what, Action? settle = null)
	{
		for (var tries = 0; !done() && tries < 200; tries++)
		{
			await Task.Delay(25);
			settle?.Invoke();
		}

		Assert.True(done(), what);
	}

	/// <summary>The rules, with a file ada has opened in one of the folders they ignore.</summary>
	private void IgnoreFolders()
	{
		Sandbox.Write("ada", "Held/Kept.txt", "kept\n");
		sandbox.Crumb("ada", "add", "Held/Kept.txt");
		Sandbox.Write("ada", ".crumbignore", "/Built/\n/Held/\n*.tmp\n");
	}

	public void Dispose()
	{
		if (!sandbox.IsAvailable) return;

		if (File.Exists(Path.Combine(Ada, "Held/Kept.txt")))
		{
			sandbox.Crumb("ada", "revert", "Held/Kept.txt");
		}

		File.Delete(Path.Combine(Ada, ".crumbignore"));

		foreach (var folder in new[] { "Built", "Held", "Fresh" })
		{
			if (Directory.Exists(Path.Combine(Ada, folder)))
			{
				Directory.Delete(Path.Combine(Ada, folder), true);
			}
		}
	}

	[Fact]
	public async Task OnlyPathsAStatusCanShowAreTouched()
	{
		if (!sandbox.IsAvailable) return;
		IgnoreFolders();

		Assert.False(await Touched("Built/Game.obj", "built/Deep/Game.pdb", "Built", "Source/Scratch.tmp"));
		Assert.False(await Touched("Held/Other.txt"));
		Assert.True(await Touched("Held/Kept.txt"));
		Assert.True(await Touched("Held"));
		Assert.True(await Touched("Built/Game.obj", "Source/New.txt"));
		Assert.True(await Touched(".crumbignore"));
	}

	[Fact]
	public async Task TheWatcherIsQuietAboutIgnoredFiles()
	{
		if (!sandbox.IsAvailable) return;
		IgnoreFolders();
		Directory.CreateDirectory(Path.Combine(Ada, "Built"));
		var signals = 0;
		using var watcher = new WorkspaceWatcher(CrumbCore.Instance, Ada, signal => Interlocked.Add(ref signals, signal.Files ? 1 : 0));
		watcher.WatchTree();

		for (var file = 0; file < 50; file++)
		{
			Sandbox.Write("ada", $"Built/Deep/{file}.obj", "built");
		}

		await Task.Delay(800);
		Assert.Equal(0, Volatile.Read(ref signals));

		// A file that leaves an ignored folder is new to status, and one the workspace has opened counts where it is.
		Directory.CreateDirectory(Path.Combine(Ada, "Fresh"));
		await Until(() => Volatile.Read(ref signals) > 0, "A new folder signals");
		await Task.Delay(300);
		var before = Volatile.Read(ref signals);
		File.Move(Path.Combine(Ada, "Built/Deep/0.obj"), Path.Combine(Ada, "Fresh/0.obj"));
		await Until(() => Volatile.Read(ref signals) > before, "A file moved out of an ignored folder signals");
		await Task.Delay(300);
		before = Volatile.Read(ref signals);
		Sandbox.Write("ada", "Held/Kept.txt", "edited\n");
		await Until(() => Volatile.Read(ref signals) > before, "An opened file in an ignored folder signals");
	}

	[Fact]
	public Task ANewChangeClosesItsDialogBeforeTheScan() => Stage.Run(async () =>
	{
		if (!sandbox.IsAvailable) return;
		Sandbox.Write("ada", "Fresh/Moved.txt", "fresh\n");
		sandbox.Crumb("ada", "add", "Fresh/Moved.txt");
		File.WriteAllText(Path.Combine(Environment.GetEnvironmentVariable("CRUMB_CONFIG_FOLDER")!, "Loaf.json"),
			$$"""{ "workspaces": ["{{Ada}}"], "theme": "dark", "lastSelection": "ws:{{Ada}}" }""");
		var main = new MainViewModel();
		var window = new MainWindow { DataContext = main, Width = 1440, Height = 860 };
		window.Show();
		_ = main.InitializeAsync();
		await Until(() => main.Page is WorkspaceViewModel { IsLoaded: true, IsLoading: false }, "The workspace opens", Stage.Settle);
		var page = (WorkspaceViewModel)main.Page!;
		var changes = page.Changes;
		await Until(() => changes.FindFile("Fresh/Moved.txt") is not null, "The added file is listed", Stage.Settle);
		changes.FocusedRow = changes.FindFile("Fresh/Moved.txt");
		var listed_before = changes.Targets.Count;

		changes.NewChangeCommand.Execute(null);
		var dialog = Assert.IsType<PromptDialogViewModel>(main.Dialog);
		dialog.Text = "Made by a test";
		int? listed_at_close = null;
		main.PropertyChanged += (_, e) =>
		{
			if (e.PropertyName == nameof(main.Dialog) && main.Dialog is null)
			{
				listed_at_close ??= changes.Targets.Count;
			}
		};
		dialog.PrimaryCommand.Execute(null);
		await Until(() => main.Dialog is null, "The dialog closes", Stage.Settle);
		Assert.Equal("", dialog.Error);
		Assert.Equal(listed_before, listed_at_close);

		// The list follows by itself: the change is there, with the file in it, and is the one to submit.
		await Until(() => changes.SubmitTarget?.Description == "Made by a test", "The new change is the one to submit", Stage.Settle);
		var made = changes.SubmitTarget!.Change;
		await Until(() => changes.FindFile("Fresh/Moved.txt")?.Change == made, "The file is in the new change", Stage.Settle);

		window.Close();
		main.Close();
		sandbox.Crumb("ada", "revert", "Fresh/Moved.txt");
		sandbox.Crumb("ada", "change", "delete", made);
	});
}
