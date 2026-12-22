using System.Text;
using System.Text.RegularExpressions;
using Avalonia.VisualTree;
using Loaf.Bridge;
using Loaf.Compare;
using Loaf.Diff;
using Loaf.ViewModels;
using Loaf.Views;

namespace Loaf.Ui.Tests;

/// <summary>Comparing and resolving files of a real workspace, against a server of the tests' own.</summary>
[Collection(Sandbox.kName)]
public sealed class WorkspaceTests(Sandbox sandbox)
{
	static WorkspaceTests() => Environment.SetEnvironmentVariable("LOAF_EXE", Sandbox.LoafProgram);

	private static WorkspaceFiles Ada => new(CrumbCore.Instance, Sandbox.Workspace("ada"));

	private static async Task<FileStatusDto> StatusOf(string path)
	{
		var status = await CrumbCore.Instance.Call<StatusDto>(Sessions.Workspace(Sandbox.Workspace("ada")), "ws.status", new { local = false });
		return status.Files!.Single(file => file.Path == path);
	}

	private static async Task<bool> NeedsResolve(string path) => await StatusOf(path) is { NeedsResolve: true } or { Opened.NeedsResolve: true };

	private static async Task Until(Func<bool> done)
	{
		for (var tries = 0; !done() && tries < 150; tries++)
		{
			await Task.Delay(50);
			Stage.Settle();
		}

		Assert.True(done());
	}

	/// <summary>From Loaf's own window: a file's diff in the panel, the same in a window, and a merge from the list.</summary>
	[Fact]
	public Task FilesOpenFromLoafsOwnWindow() => Stage.Run(async () =>
	{
		if (!sandbox.IsAvailable) return;
		File.WriteAllText(Path.Combine(Environment.GetEnvironmentVariable("CRUMB_CONFIG_FOLDER")!, "Loaf.json"),
			$$"""{ "workspaces": ["{{Sandbox.Workspace("ada")}}"], "theme": "dark", "lastSelection": "ws:{{Sandbox.Workspace("ada")}}" }""");
		var main = new MainViewModel();
		var window = new MainWindow { DataContext = main, Width = 1440, Height = 860 };
		var host = new Host(window);
		main.Host = host;
		window.Show();
		_ = main.InitializeAsync();
		await Until(() => main.Page is WorkspaceViewModel { IsLoaded: true });
		var page = (WorkspaceViewModel)main.Page!;
		await Until(() => page.Changes.FindFile("Source/Menu.txt") is not null);
		var file = page.Changes.FindFile("Source/Menu.txt")!;
		page.Changes.FocusedRow = file;
		await Until(() => page.Diff.HasContent);
		await Stage.Colored();
		window.Shot("app-panel");
		Assert.Equal(Sandbox.kFirst, page.Diff.Content!.Left.Text.ReplaceLineEndings("\n"));

		// The panel follows an edit made elsewhere, in place.
		var shown = window.GetVisualDescendants().OfType<DiffPanel>().Single();
		Sandbox.Write("ada", "Source/Menu.txt", Sandbox.Ada + "six\n");
		await Until(() => shown.RightText.Text.EndsWith("six\n", StringComparison.Ordinal));
		Assert.Same(shown, window.GetVisualDescendants().OfType<DiffPanel>().Single());

		await page.OpenInspectedDiffCommand.ExecuteAsync(null);
		Assert.True(((DiffPanel)host.Diff!.Panel).RightPane.Editor is { IsReadOnly: false });

		host.OnMerge = async merge =>
		{
			var panel = (MergePanel)merge.Panel;
			await Stage.Colored();
			merge.Shot("app-merge");
			panel.Choose(panel.Current, Resolution.TheirsThenYours);
			merge.Key(Avalonia.Input.Key.S, Stage.Command);
			await Until(() => merge.Outcome != MergeOutcome.NotSaved || panel.NoticeText.Length > 0);
			Assert.Equal("", panel.NoticeText);
		};
		await page.Changes.OpenAsync(page.Changes.FindFile("Source/Menu.txt")!);
		Assert.Equal("one\ntwo bob\ntwo ada\nthree\nfour bob\nfive\nsix\n", Sandbox.Read("ada", "Source/Menu.txt"));
		Assert.False(await NeedsResolve("Source/Menu.txt"));
		window.Shot("app-after");
	});

	[Fact]
	public async Task AMergeGoesBackToCrumbOnlyWhenItIsSaved()
	{
		if (!sandbox.IsAvailable) return;
		var (copy, problem) = await Ada.CopyOutAsync("Source/Saved.txt");
		Assert.Equal("", problem);
		Assert.NotNull(copy);

		// Copying out records nothing and leaves the file alone.
		Assert.True(await NeedsResolve("Source/Saved.txt"));
		Assert.Equal(Sandbox.Ada, Sandbox.Read("ada", "Source/Saved.txt"));

		var request = await Ada.ToMergeAsync(copy);
		Assert.Matches("^Saved.txt@[0-9]+$", request.Labels.Theirs);
		var merge = TextMerge.Merge(request.Base.Text, request.Yours.Text, request.Theirs.Text);
		Assert.Equal(1, merge.HardConflicts);
		const string merged = "one\ntwo ada and bob\nthree\nfour bob\nfive\n";
		Assert.Null(await request.SaveAsync(Encoding.UTF8.GetBytes(merged)));
		Assert.False(await NeedsResolve("Source/Saved.txt"));
		Assert.Equal(merged, Sandbox.Read("ada", "Source/Saved.txt"));
		WorkspaceFiles.Discard(copy);
		Assert.False(Directory.Exists(copy.Folder));

		// Crumb is satisfied: the server takes it, and bob gets it.
		var change = Regex.Match(sandbox.Crumb("ada", "change", "new", "-Description", "Merge"), "p[0-9]+").Value;
		sandbox.Crumb("ada", "change", "move", "Source/Saved.txt", "-To", change);
		sandbox.Crumb("ada", "submit", "-Change", change);
		sandbox.Crumb("bob", "sync");
		Assert.Equal(merged, Sandbox.Read("bob", "Source/Saved.txt"));
	}

	/// <summary>crumb's own command line, with Loaf as the merge tool it runs, as an editor sets it up.</summary>
	[Fact]
	public void CrumbRunsLoafAsItsMergeTool()
	{
		if (!sandbox.IsAvailable) return;
		var tool = $"\"{Environment.GetEnvironmentVariable("LOAF_EXE")}\" merge {{Base}} {{Theirs}} {{Yours}} {{Out}} --auto";
		Sandbox.Write("ada", "Source/Tool file.txt", Sandbox.kFirst.Replace("one", "one ada"));
		sandbox.Crumb("ada", "resolve", "Source/Tool file.txt", "-Tool", $"-MergeTool={tool}");
		Assert.Equal("one ada\ntwo bob\nthree\nfour bob\nfive\n", Sandbox.Read("ada", "Source/Tool file.txt"));
		Assert.DoesNotContain("resolve", sandbox.Crumb("ada", "status", "Source/Tool file.txt"));
	}

	[Fact]
	public async Task AMergeOfAFileThatChangedSinceIsRefused()
	{
		if (!sandbox.IsAvailable) return;
		var (copy, _) = await Ada.CopyOutAsync("Source/Stale file.txt");
		var request = await Ada.ToMergeAsync(copy!);
		Sandbox.Write("ada", "Source/Stale file.txt", "typed since\n");
		var refused = await request.SaveAsync(Encoding.UTF8.GetBytes("merged\n"));
		Assert.Contains("changed on disk", refused);
		Assert.Equal("typed since\n", Sandbox.Read("ada", "Source/Stale file.txt"));
		Assert.True(await NeedsResolve("Source/Stale file.txt"));
		WorkspaceFiles.Discard(copy!);
	}

	[Fact]
	public async Task AFileWithNothingToResolveSaysSo()
	{
		if (!sandbox.IsAvailable) return;
		var (copy, problem) = await Ada.CopyOutAsync("Notes.txt");
		Assert.Null(copy);
		Assert.Contains("doesn't need resolve", problem);
	}

	[Fact]
	public async Task LocalFilesAndRevisionsCompare()
	{
		if (!sandbox.IsAvailable) return;
		var local = await Ada.CompareLocalAsync(Path.Combine(Sandbox.Workspace("ada"), "Notes.txt"));
		Assert.Equal((Sandbox.kFirst, Sandbox.Ada), (local.Left.Text.ReplaceLineEndings("\n"), local.Right.Text));
		Assert.True(local.Editable);
		Assert.Matches("^Notes.txt@[0-9]+$", local.LeftLabel);

		var synced = (await StatusOf("Source/Stale file.txt")).Have!.Change;
		var revision = await Ada.CompareRevisionAsync(new FileRecordDto("Source/Stale file.txt", synced, "edit"));
		Assert.Equal((Sandbox.kFirst, Sandbox.Bob), (revision.Left.Text, revision.Right.Text));
		Assert.False(revision.Editable);
		Assert.Equal(Sandbox.Workspace("ada"), WorkspaceFiles.FindRoot(Path.Combine(Sandbox.Workspace("ada"), "Deep/Down/File.txt")));
	}

	[Fact]
	public Task RememberedSubfolderDeduplicatesToItsWorkspaceRoot() => Stage.Run(async () =>
	{
		if (!sandbox.IsAvailable) return;
		var ada = Sandbox.Workspace("ada");
		var subfolder = $"{ada}/Source";
		var missing = $"{ada}/NoSuchFolder";
		var config_path = Path.Combine(Environment.GetEnvironmentVariable("CRUMB_CONFIG_FOLDER")!, "Loaf.json");
		File.WriteAllText(config_path,
			$$"""{ "workspaces": ["{{subfolder}}", "{{ada}}", "{{missing}}"], "theme": "dark", "lastSelection": "home" }""");

		var main = new MainViewModel();
		try
		{
			await main.InitializeAsync();

			var valid = main.Servers.Where(server => server.Address != "Unavailable").SelectMany(server => server.Workspaces).ToList();
			var only = Assert.Single(valid);
			Assert.Equal(ada, only.Root);

			var unavailable = Assert.Single(main.Servers, server => server.Address == "Unavailable");
			var gone = Assert.Single(unavailable.Workspaces);
			Assert.Equal(missing, gone.Root);
			Assert.False(gone.IsValid);

			Assert.Equal([ada, missing], main.Settings.Current.Workspaces);

			main.RemoveWorkspace(gone);
			Assert.DoesNotContain(main.Servers, server => server.Address == "Unavailable");
			Assert.Equal([ada], main.Settings.Current.Workspaces);
		}
		finally
		{
			main.Close();
		}
	});
}
