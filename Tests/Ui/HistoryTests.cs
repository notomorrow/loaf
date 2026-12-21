using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Loaf.Bridge;
using Loaf.Compare;
using Loaf.ViewModels;
using Loaf.Views;

namespace Loaf.Ui.Tests;

/// <summary>History from Loaf's own window: what a click shows, what a file's history holds, and which changes are
/// greyed because the workspace doesn't have them. Bob submits, and ada looks from a second workspace.</summary>
[Collection(Sandbox.kName)]
public sealed class HistoryTests(Sandbox sandbox)
{
	private const string kWho = "ada2";

	private static readonly Lock sMaking = new();
	private static bool sbMade;

	private static string Root => Sandbox.Workspace(kWho);

	/// <summary>Loaf on ada's second workspace, synced to what the server has now.</summary>
	private async Task<(MainWindow Window, WorkspaceViewModel Page)> OpenAsync(bool sync = true)
	{
		lock (sMaking)
		{
			if (!sbMade)
			{
				sandbox.AddSecondWorkspace();
				sbMade = true;
			}
		}

		if (sync)
		{
			sandbox.Crumb(kWho, "sync");
		}

		File.WriteAllText(Path.Combine(Environment.GetEnvironmentVariable("CRUMB_CONFIG_FOLDER")!, "Loaf.json"),
			$$"""{ "workspaces": ["{{Root}}"], "theme": "dark", "lastSelection": "ws:{{Root}}" }""");
		var main = new MainViewModel();
		var window = new MainWindow { DataContext = main, Width = 1440, Height = 860 };
		window.Show();
		_ = main.InitializeAsync();
		await Until(() => main.Page is WorkspaceViewModel { IsLoaded: true, Files.IsLoaded: true });
		Stage.Settle();
		return (window, (WorkspaceViewModel)main.Page!);
	}

	/// <summary>Closes the window with nothing left running that would come back to it in the next test.</summary>
	private static async Task CloseAsync(MainWindow window)
	{
		((MainViewModel)window.DataContext!).Close();
		window.Close();
		await Wait(200);
	}

	private static async Task Until(Func<bool> done, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(done))] string what = "")
	{
		var watch = Stopwatch.StartNew();

		while (!done() && watch.Elapsed < TimeSpan.FromSeconds(15))
		{
			await Task.Delay(20);
			Stage.Settle();
		}

		Assert.True(done(), what);
	}

	private static async Task Wait(int milliseconds)
	{
		for (var watch = Stopwatch.StartNew(); watch.ElapsedMilliseconds < milliseconds;)
		{
			await Task.Delay(20);
			Stage.Settle();
		}
	}

	/// <summary>Submits files as bob, each with a text of its own.</summary>
	private ulong BobSubmits(string description, params string[] files)
	{
		foreach (var file in files)
		{
			var is_new = !File.Exists(Path.Combine(Sandbox.Workspace("bob"), file));

			if (!is_new)
			{
				sandbox.Crumb("bob", "checkout", file);
			}

			Sandbox.Write("bob", file, $"{file}\n{description}\n");

			if (is_new)
			{
				sandbox.Crumb("bob", "add", file);
			}
		}

		return sandbox.Submit("bob", description);
	}

	private static ListBoxItem? FindRow(MainWindow window, string path) =>
		window.GetVisualDescendants().OfType<FilesView>().Single().GetVisualDescendants().OfType<ListBoxItem>()
			.FirstOrDefault(item => item.IsEffectivelyVisible && item.DataContext is TreeRow row && row.Path == path);

	private static Control RowOf(MainWindow window, string path) =>
		FindRow(window, path)!.GetVisualDescendants().OfType<TextBlock>().First(text => text.Text == Path.GetFileName(path));

	/// <summary>Clicks a row once the tree has scrolled to it.</summary>
	private static async Task ClickAsync(MainWindow window, string path)
	{
		await Until(() => FindRow(window, path) is not null, $"a row for {path}");
		window.Click(RowOf(window, path));
	}

	private static string Said(WorkspaceViewModel page) =>
		$"{page.History.PathFilter}: {string.Join(", ", page.History.Changes.Select(change => $"{change.NumberText} {change.File?.Action} {change.File?.Path}"))} {page.History.Note}";

	private static bool Shows(WorkspaceViewModel page, string path, int changes) =>
		page.History is { IsLoaded: true, IsLoading: false } history && history.PathFilter == path && history.Changes.Count == changes;

	[Fact]
	public Task OneClickOnAFolderOrFileShowsItsHistory() => Stage.Run(async () =>
	{
		if (!sandbox.IsAvailable) return;
		BobSubmits("Both", "Click/First.txt", "Click/Second.txt");
		var second = BobSubmits("Second only", "Click/Second.txt");
		var (window, page) = await OpenAsync();
		Assert.False(page.IsHistoryTab);

		// The arrow opens the folder and does nothing else.
		window.Click(RowOf(window, "Click").FindAncestorOfType<ListBoxItem>()!.GetVisualDescendants().OfType<Button>().First());
		Assert.Contains(page.Files.Rows, row => row.Path == "Click/First.txt");
		Assert.False(page.IsHistoryTab);

		await ClickAsync(window, "Click");
		Assert.True(page.IsHistoryTab);
		await Until(() => Shows(page, "Click", 2));
		Assert.True(page.History.IsFolder);
		Assert.Equal("History of Click/", page.History.Heading);
		Assert.Contains(page.Files.Rows, row => row.Path == "Click/First.txt");
		window.Shot("history-folder");

		// Words typed to search one list don't hide the next.
		page.History.Filter = "matches nothing";
		Assert.Empty(page.History.Changes);
		Assert.Contains("matches nothing", page.History.Note);

		await ClickAsync(window, "Click/Second.txt");
		await Until(() => Shows(page, "Click/Second.txt", 2));
		Assert.Equal("", page.History.Filter);
		Assert.False(page.History.HasNote);
		await Until(() => page is { ShowsPreview: true, Preview.IsText: true });
		window.Shot("history-file");

		// In a file's history a change shows what it did to that file.
		page.History.Selected = page.History.Changes[1];
		page.History.Selected = page.History.Changes[0];
		await Until(() => page is { ShowsDiff: true, Diff: { IsLoading: false, HasContent: true } });
		Assert.EndsWith("Both\n", page.Diff.Content!.Left.Text);
		Assert.EndsWith("Second only\n", page.Diff.Content.Right.Text);
		Assert.Equal(second, page.History.Selected.Number);

		// The arrow keys keep the history to the file they are on.
		page.Files.Reveal("Click/First.txt");
		await ClickAsync(window, "Click/First.txt");
		await Until(() => Shows(page, "Click/First.txt", 1));

		// A right click picks a row for its menu, and leaves the tab alone.
		page.Tab = "changes";
		var at = RowOf(window, "Click/Second.txt").TranslatePoint(new Point(4, 4), window)!.Value;
		window.MouseDown(at, MouseButton.Right);
		window.MouseUp(at, MouseButton.Right);
		await Wait(100);
		Assert.True(page.IsChangesTab);
		await CloseAsync(window);
	});

	[Fact]
	public Task ARenamedFileKeepsItsHistory() => Stage.Run(async () =>
	{
		if (!sandbox.IsAvailable) return;
		var first = BobSubmits("As it was", "Named/Old.txt");
		sandbox.Crumb("bob", "move", "Named/Old.txt", "Named/New.txt");
		var moved = sandbox.Submit("bob", "Renamed");
		var last = BobSubmits("Edited since", "Named/New.txt");
		var (window, page) = await OpenAsync();
		page.History.ShowPath("Named/New.txt", folder: false);
		await Until(() => page.History is { IsLoaded: true, IsLoading: false });
		Assert.True(Shows(page, "Named/New.txt", 3), Said(page));
		Assert.Equal([last, moved, first], page.History.Changes.Select(change => change.Number));
		Assert.Equal(["", "", "Old.txt"], page.History.Changes.Select(change => change.OldName));
		window.Shot("history-renamed");

		// One renamed here and not submitted yet still has the history it had.
		sandbox.Crumb(kWho, "move", "Named/New.txt", "Named/Newer.txt");
		await Until(() => page.Files.Reveal("Named/Newer.txt") is { HistoryPath: "Named/New.txt" });
		await ClickAsync(window, "Named/Newer.txt");
		await Until(() => Shows(page, "Named/New.txt", 3));
		sandbox.Crumb(kWho, "revert", "Named/Newer.txt");
		await CloseAsync(window);
	});

	[Fact]
	public Task AnEmptyHistorySaysWhy() => Stage.Run(async () =>
	{
		if (!sandbox.IsAvailable) return;
		Sandbox.Write(kWho, "Fresh/New.txt", "mine\n");
		var (window, page) = await OpenAsync();
		await Until(() => page.Files.Reveal("Fresh/New.txt") is not null);
		await ClickAsync(window, "Fresh/New.txt");
		await Until(() => page.History is { IsLoaded: true, HasNote: true });
		Assert.Empty(page.History.Changes);
		Assert.Equal("This file hasn't been submitted yet, so it has no history.", page.History.Note);
		window.Shot("history-new");
		await ClickAsync(window, "Fresh");
		await Until(() => page.History is { IsFolder: true, IsLoaded: true, HasNote: true });
		Assert.Equal("Nothing in this folder has been submitted yet.", page.History.Note);
		File.Delete(Path.Combine(Root, "Fresh/New.txt"));
		await CloseAsync(window);
	});

	[Fact]
	public Task ChangesNotSyncedYetAreGrey() => Stage.Run(async () =>
	{
		if (!sandbox.IsAvailable) return;
		BobSubmits("Had from the start", "Grey/One.txt", "Grey/Two.txt");
		var (window, page) = await OpenAsync();
		page.History.ShowPath("", folder: true);
		await Until(() => page.History.IsLoaded && !page.History.IsLoading && page.History.Changes.Count > 0);
		await Until(() => page.History.Changes.All(change => change.IsHere));
		Assert.False(page.History.HasAway);

		// Somebody else submits while the window is open: coming back to it is enough to see that.
		var one = BobSubmits("One again", "Grey/One.txt");
		var two = BobSubmits("Two again", "Grey/Two.txt");
		await page.OnShownAsync(from_focus: true);
		await Until(() => page.History.Changes[0].Number == two);
		await Until(() => page.History.Changes.Count(change => change.IsAway) == 2);
		Assert.Equal("2 you don't have yet", page.History.AwayText);
		window.Shot("history-grey");
		var rows = window.GetVisualDescendants().OfType<HistoryView>().Single().GetVisualDescendants().OfType<Grid>()
			.Where(grid => grid.DataContext is ChangeItem && grid.Parent is not Grid && grid.Classes.Contains("away"));
		Assert.Equal(2, rows.Count());
		Assert.All(rows, row => Assert.True(row.Opacity < 0.5));

		// Getting only one of the files leaves the other change grey.
		await page.RunSyncAsync(null, force: false, ["Grey/One.txt"]);
		await Until(() => page.History.Changes.Single(change => change.Number == one).IsHere);
		Assert.True(page.History.Changes.Single(change => change.Number == two).IsAway);
		page.History.ShowPath("Grey/Two.txt", folder: false);
		await Until(() => Shows(page, "Grey/Two.txt", 2));
		await Until(() => page.History.Changes[0].IsAway && page.History.Changes[1].IsHere);

		await page.RunSyncAsync(null, force: false);
		await Until(() => page.History.Changes.All(change => change.IsHere));
		page.History.ShowPath("", folder: true);
		await Until(() => page.History is { IsLoading: false, HasAway: false } && page.History.Changes.All(change => change.IsHere));

		// What this workspace submits it has, though it hasn't synced to there.
		sandbox.Crumb(kWho, "checkout", "Grey/One.txt");
		Sandbox.Write(kWho, "Grey/One.txt", "mine\n");
		var own = sandbox.Submit(kWho, "My own");
		await page.OnShownAsync(from_focus: true);
		await Until(() => page.History.Changes[0].Number == own);
		await Wait(300);
		Assert.True(page.History.Changes[0].IsHere);
		await CloseAsync(window);
	});

	[Fact]
	public Task TheLastClickWins() => Stage.Run(async () =>
	{
		if (!sandbox.IsAvailable) return;
		string[] files = [.. Enumerable.Range(0, 6).Select(index => $"Quick/File{index}.txt")];
		BobSubmits("Quick files", files);
		BobSubmits("The last one", files[^1]);
		var (window, page) = await OpenAsync();

		foreach (var file in files)
		{
			page.History.ShowPath(file, folder: false);
			page.PreviewFile(new TreeRow { Name = Path.GetFileName(file), Path = file }, depot: true);
		}

		await Until(() => Shows(page, files[^1], 2));
		await Until(() => page.Preview is { IsLoading: false, IsText: true });
		await Wait(300);
		Assert.True(Shows(page, files[^1], 2));
		Assert.Equal(files[^1], page.Preview.FilePath);

		// Going back to one shows what it had before the server has answered.
		page.History.ShowPath(files[0], folder: false);
		await Until(() => Shows(page, files[0], 1));
		page.History.ShowPath(files[^1], folder: false);
		Assert.Equal(2, page.History.Changes.Count);
		await CloseAsync(window);
	});

	/// <summary>A refresh that wrote to the workspace's state would set off the next, and Loaf would never rest.</summary>
	[Fact]
	public Task AnIdleWorkspaceIsLeftAlone() => Stage.Run(async () =>
	{
		if (!sandbox.IsAvailable) return;
		BobSubmits("To check out", "Idle/Open.txt");
		sandbox.Crumb(kWho, "sync");
		sandbox.Crumb(kWho, "checkout", "Idle/Open.txt");
		var (window, page) = await OpenAsync(sync: false);
		Assert.Contains(page.Files.Rows, row => row.Path == "Idle");
		await Wait(1500);
		var scans = 0;
		void Count(string op, IReadOnlyList<CoreLine> lines, bool ok, string? error) => Interlocked.Add(ref scans, op == "ws.status" ? 1 : 0);
		CrumbCore.Instance.Finished += Count;
		await Wait(3000);
		Assert.InRange(scans, 0, 1);

		// It still sees a file change, in both lists.
		sandbox.Crumb(kWho, "revert", "Idle/Open.txt");
		await Until(() => page.Changes.FindFile("Idle/Open.txt") is null);
		CrumbCore.Instance.Finished -= Count;
		await CloseAsync(window);
	});

	[Fact]
	public async Task AVeryLargeRevisionIsReadThroughAFile()
	{
		if (!sandbox.IsAvailable) return;
		var bytes = new byte[9 << 20];
		new Random(7).NextBytes(bytes);
		var file = Path.Combine(Sandbox.Workspace("bob"), "Large/Noise.bin");
		Directory.CreateDirectory(Path.GetDirectoryName(file)!);
		File.WriteAllBytes(file, bytes);
		sandbox.Crumb("bob", "add", "Large/Noise.bin");
		var change = sandbox.Submit("bob", "Large");
		var bob = new WorkspaceFiles(CrumbCore.Instance, Sandbox.Workspace("ada"));
		var read = await bob.CompareRevisionAsync(new FileRecordDto("Large/Noise.bin", change, "add"));
		Assert.Empty(read.Left.Bytes);
		Assert.Equal(bytes, read.Right.Bytes);

		var gone = await Assert.ThrowsAsync<CoreException>(() => bob.CompareRevisionAsync(new FileRecordDto("Large/None.bin", change, "add")));
		Assert.Contains("Large/None.bin", gone.Message);
	}
}
