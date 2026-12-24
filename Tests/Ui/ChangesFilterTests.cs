using System.Text.RegularExpressions;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.VisualTree;
using Loaf.ViewModels;
using Loaf.Views;

namespace Loaf.Ui.Tests;

/// <summary>Finding files in the Changes list, and those opened for add that are gone from disk, against a server of the
/// tests' own.</summary>
[Collection(Sandbox.kName)]
public sealed class ChangesFilterTests(Sandbox sandbox)
{
	private static async Task Until(Func<bool> done, string what)
	{
		for (var tries = 0; !done() && tries < 300; tries++)
		{
			await Task.Delay(25);
			Stage.Settle();
		}

		Assert.True(done(), what);
	}

	/// <summary>Opens ada's workspace with two files added in the default change and two in a numbered one, runs a test on
	/// it, and puts the workspace back.</summary>
	private Task WithAdds(string folder, Func<ChangesViewModel, MainWindow, string, Task> test) => Stage.Run(async () =>
	{
		if (!sandbox.IsAvailable) return;
		string[] files = [$"{folder}/Kept.txt", $"{folder}/Gone.txt", $"{folder}/Numbered kept.txt", $"{folder}/Numbered gone.txt"];

		foreach (var file in files)
		{
			Sandbox.Write("ada", file, Sandbox.kFirst);
		}

		sandbox.Crumb("ada", ["add", .. files]);
		var change = Regex.Match(sandbox.Crumb("ada", "change", "new", "-Description", folder), "p[0-9]+").Value;
		sandbox.Crumb("ada", "change", "move", files[2], files[3], "-To", change);

		File.WriteAllText(Path.Combine(Environment.GetEnvironmentVariable("CRUMB_CONFIG_FOLDER")!, "Loaf.json"),
			$$"""{ "workspaces": ["{{Sandbox.Workspace("ada")}}"], "theme": "dark", "lastSelection": "ws:{{Sandbox.Workspace("ada")}}" }""");
		var main = new MainViewModel();
		var window = new MainWindow { DataContext = main, Width = 1440, Height = 860 };
		main.Host = new Host(window);
		window.Show();

		try
		{
			_ = main.InitializeAsync();
			await Until(() => main.Page is WorkspaceViewModel { IsLoaded: true, Shelves.IsLoaded: true }, "The workspace opens");
			var changes = ((WorkspaceViewModel)main.Page!).Changes;
			await Until(() => files.All(file => changes.FindFile(file) is { IsOpened: true }), "The files are opened");
			await test(changes, window, change);
		}
		finally
		{
			main.Close();
			window.Close();
			await Task.Delay(200);
			Stage.Settle();

			foreach (var file in files.Where(file => sandbox.Crumb("ada", "status").Contains(file)))
			{
				File.Delete(Path.Combine(Sandbox.Workspace("ada"), file));
				try { sandbox.Crumb("ada", "revert", file); } catch (InvalidOperationException) { }
			}

			sandbox.Crumb("ada", "change", "delete", change);
		}
	});

	private static string[] Listed(ChangesViewModel changes) => [.. changes.Rows.OfType<FileRow>().Select(file => file.Path)];

	private static GroupRow? Group(ChangesViewModel changes, string change) => changes.Rows.OfType<GroupRow>().SingleOrDefault(group => group.Change == change);

	private static void DeleteFromDisk(string file) => File.Delete(Path.Combine(Sandbox.Workspace("ada"), file));

	[Fact]
	public Task TheFilterListsFilesByPathInEveryChange() => WithAdds("Filtered", async (changes, window, change) =>
	{
		var all = Listed(changes);
		var total = Group(changes, "default")!.Count;
		Assert.True(total > 2);

		// Every word has to be there, in any case and any order.
		var box = window.GetVisualDescendants().OfType<TextBox>().Single(box => box.Name == "FilterBox");
		window.Click(box);
		window.Type("KEPT filtered/");
		Assert.Equal(["Filtered/Kept.txt", "Filtered/Numbered kept.txt"], Listed(changes));
		window.Shot("changes-filter");

		// A change is still submitted whole, so it counts all of its files.
		Assert.Equal((total, $"1 of {total}", $"Submit {total} files"), (Group(changes, "default")!.Count, Group(changes, "default")!.CountText, Group(changes, "default")!.SubmitText));
		Assert.Equal((2, "1 of 2"), (Group(changes, change)!.Count, Group(changes, change)!.CountText));
		changes.SubmitTarget = changes.Targets.Single(target => target.Change == change);
		Assert.Equal(2, changes.SubmitCount);

		// A file the filter hides isn't selected any more, so nothing is done to it unseen.
		changes.Filter = "";
		changes.SelectedRows.Add(changes.Rows.OfType<FileRow>().Single(file => file.Path == "Filtered/Gone.txt"));
		changes.Filter = "kept";
		Assert.Empty(changes.SelectedRows);
		Assert.False(changes.HasOpenedSelection);

		// Collapsing a group while looking for a file leaves the list as it was after.
		changes.ToggleGroupCommand.Execute(Group(changes, change));
		Assert.DoesNotContain("Filtered/Numbered kept.txt", Listed(changes));
		changes.ClearFilterCommand.Execute(null);
		Assert.Equal(all, Listed(changes));

		// A collapsed group opens for what the filter finds in it.
		changes.ToggleGroupCommand.Execute(Group(changes, change));
		changes.Filter = "numbered kept";
		Assert.Equal(["Filtered/Numbered kept.txt"], Listed(changes));
		changes.Reveal("Filtered/Numbered gone.txt");
		Assert.Equal(("", "Filtered/Numbered gone.txt"), (changes.Filter, (changes.FocusedRow as FileRow)?.Path));

		changes.Filter = "no such file";
		Assert.True(changes is { HasNoMatches: true, IsEmpty: false });
		window.Shot("changes-no-match");
		changes.ClearFilterCommand.Execute(null);
		Assert.False(changes.HasNoMatches);
		await Task.CompletedTask;
	});

	[Fact]
	public Task AddsMissingFromDiskAreShownAndReverted() => WithAdds("Missing", async (changes, window, change) =>
	{
		Assert.False(changes.HasMissingAdds);
		var total = Group(changes, "default")!.Count;

		// The list follows a file that goes while Loaf is open.
		DeleteFromDisk("Missing/Gone.txt");
		DeleteFromDisk("Missing/Numbered gone.txt");
		await Until(() => changes.MissingAdds == 2, "The missing files are noticed");
		Assert.True(changes.FindFile("Missing/Gone.txt") is { IsMissingAdd: true, IsOpenedMissing: true });
		Assert.True(changes.FindFile("Missing/Kept.txt") is { IsMissingAdd: false, IsOpenedMissing: false });
		Assert.Equal(1, Group(changes, change)!.MissingAdds);
		window.Shot("changes-missing");

		window.Click(window.GetVisualDescendants().OfType<ToggleButton>().Single(toggle => toggle.Name == "MissingAddsToggle"));
		Assert.Equal(["Missing/Gone.txt", "Missing/Numbered gone.txt"], Listed(changes));
		window.Shot("changes-missing-only");

		// One change's go without a question, and the other files stay opened.
		var banner = window.GetVisualDescendants().OfType<Border>().Single(border => border.Name == "MissingAddsBanner" && border.DataContext == Group(changes, change));
		window.Click(banner.GetVisualDescendants().OfType<Button>().Single());
		await Until(() => changes.FindFile("Missing/Numbered gone.txt") is null, "The numbered change's file is reverted");
		Assert.Null(changes.Workspace.Main.Dialog);
		Assert.Equal(["Missing/Gone.txt"], Listed(changes));

		// Reverting the last one from the selection brings the whole list back.
		changes.SelectedRows.Add(changes.Rows.OfType<FileRow>().Single());
		changes.RevertCommand.Execute(null);
		await Until(() => changes.FindFile("Missing/Gone.txt") is null, "The default change's file is reverted");
		Assert.False(changes.MissingAddsOnly);
		Assert.Equal(total - 1, Group(changes, "default")!.Count);
		Assert.True(changes.FindFile("Missing/Kept.txt") is { IsOpened: true });
		Assert.True(changes.FindFile("Missing/Numbered kept.txt") is { IsOpened: true });
		Assert.Equal(Sandbox.kFirst, Sandbox.Read("ada", "Missing/Kept.txt"));
	});

	[Fact]
	public Task AnEditMissingFromDiskIsMarkedButNotRevertedWithTheAdds() => WithAdds("Edits", async (changes, window, change) =>
	{
		// Reverting an edit brings its file back, which is for the person to choose.
		var text = Sandbox.Read("ada", "Notes.txt");

		try
		{
			DeleteFromDisk("Notes.txt");
			DeleteFromDisk("Edits/Gone.txt");
			await Until(() => changes.FindFile("Notes.txt") is { IsOpenedMissing: true } && changes.MissingAdds == 1, "The missing files are noticed");
			Assert.False(changes.FindFile("Notes.txt")!.IsMissingAdd);

			await changes.RevertMissingAddsCommand.ExecuteAsync(null);
			await Until(() => changes.FindFile("Edits/Gone.txt") is null, "The add is reverted");
			Assert.True(changes.FindFile("Notes.txt") is { IsOpened: true, IsOpenedMissing: true });
			Assert.False(File.Exists(Path.Combine(Sandbox.Workspace("ada"), "Notes.txt")));
		}
		finally
		{
			Sandbox.Write("ada", "Notes.txt", text);
		}

		await Until(() => changes.FindFile("Notes.txt") is { IsOpenedMissing: false }, "A file back on disk is no longer marked");
	});
}
