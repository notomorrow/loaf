using System.Text.RegularExpressions;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Loaf.Bridge;
using Loaf.Compare;
using Loaf.Diff;
using Loaf.ViewModels;
using Loaf.Views;

namespace Loaf.Ui.Tests;

/// <summary>Shelving from Loaf's window, and taking files off a shelf again, against a server of the tests' own.</summary>
[Collection(Sandbox.kName)]
public sealed class ShelfTests(Sandbox sandbox)
{
	// Crumb runs Loaf as its merge tool.
	static ShelfTests() => Environment.SetEnvironmentVariable("LOAF_EXE", Sandbox.LoafProgram);

	private const string kEdited = "one\ntwo shelved\nthree\nfour\nfive\n";

	private sealed record Stand(MainViewModel Main, MainWindow Window, Host Host, WorkspaceViewModel Page)
	{
		public ShelvesViewModel Shelves => Page.Shelves;
		public ChangesViewModel Changes => Page.Changes;

		/// <summary>Waits for a dialog and checks it is of a kind.</summary>
		public async Task<T> Dialog<T>(string what) where T : DialogViewModel
		{
			await Until(() => Main.Dialog is not null, what);
			return Assert.IsType<T>(Main.Dialog);
		}

		/// <summary>Presses a dialog's button and waits for it to go.</summary>
		public async Task Accept(DialogViewModel dialog)
		{
			dialog.PrimaryCommand.Execute(null);
			await Until(() => !ReferenceEquals(Main.Dialog, dialog), $"“{dialog.Title}” closes: {dialog.Error}");
		}

		/// <summary>Lets go of the window with nothing left running that would come back to it in the next test.</summary>
		public async Task Close()
		{
			Main.Close();
			Window.Close();
			await Task.Delay(200);
			Stage.Settle();
		}
	}

	private static async Task Until(Func<bool> done, string what)
	{
		for (var tries = 0; !done() && tries < 300; tries++)
		{
			await Task.Delay(25);
			Stage.Settle();
		}

		Assert.True(done(), what);
	}

	private static async Task<Stand> OpenAsync()
	{
		File.WriteAllText(Path.Combine(Environment.GetEnvironmentVariable("CRUMB_CONFIG_FOLDER")!, "Loaf.json"),
			$$"""{ "workspaces": ["{{Sandbox.Workspace("ada")}}"], "theme": "dark", "lastSelection": "ws:{{Sandbox.Workspace("ada")}}" }""");
		var main = new MainViewModel();
		var window = new MainWindow { DataContext = main, Width = 1440, Height = 860 };
		var host = new Host(window);
		main.Host = host;
		window.Show();
		_ = main.InitializeAsync();
		await Until(() => main.Page is WorkspaceViewModel { IsLoaded: true, Shelves.IsLoaded: true }, "The workspace opens");
		return new Stand(main, window, host, (WorkspaceViewModel)main.Page!);
	}

	/// <summary>Has bob submit new files, which ada then gets.</summary>
	private void BobSubmits(params string[] files)
	{
		foreach (var file in files)
		{
			Sandbox.Write("bob", file, Sandbox.kFirst);
		}

		sandbox.Crumb("bob", ["add", .. files]);
		sandbox.Submit("bob", "For the shelf tests");
		sandbox.Crumb("ada", "sync");
	}

	/// <summary>Runs crumb and returns the first pending change it names.</summary>
	private string CrumbNaming(string who, params string[] args) => Regex.Match(sandbox.Crumb(who, args), "p[0-9]+").Value;

	private string NewChange(string who, string description) => CrumbNaming(who, "change", "new", "-Description", description);

	/// <summary>Writes a file though crumb has made it read-only, as an editor that insists would.</summary>
	private static void WriteAnyway(string path, string text)
	{
		var file = Path.Combine(Sandbox.Workspace("ada"), path);

		if (File.Exists(file))
		{
			File.SetAttributes(file, FileAttributes.Normal);
		}

		Sandbox.Write("ada", path, text);
	}

	private static bool Exists(string path) => File.Exists(Path.Combine(Sandbox.Workspace("ada"), path));

	private static string Text(TextFile file) => file.Text.ReplaceLineEndings("\n");

	/// <summary>Sets every kind of opened file aside from the Changes tab, looks at them on the shelf, and gets them back.</summary>
	[Fact]
	public Task FilesGoOnAShelfAndComeBack() => Stage.Run(async () =>
	{
		if (!sandbox.IsAvailable) return;
		BobSubmits("Aside/Edited.txt", "Aside/Old.txt", "Aside/Gone.txt");
		sandbox.Crumb("ada", "checkout", "Aside/Edited.txt");
		Sandbox.Write("ada", "Aside/Edited.txt", kEdited);
		sandbox.Crumb("ada", "move", "Aside/Old.txt", "Aside/New.txt");
		Sandbox.Write("ada", "Aside/New.txt", kEdited);
		sandbox.Crumb("ada", "delete", "Aside/Gone.txt");
		Sandbox.Write("ada", "Aside/Fresh.txt", "fresh\n");
		sandbox.Crumb("ada", "add", "Aside/Fresh.txt");
		var stand = await OpenAsync();
		var (page, changes, shelves) = (stand.Page, stand.Changes, stand.Shelves);
		await Until(() => changes.FindFile("Aside/Fresh.txt") is not null, "The opened files are listed");

		// Only one half of the move is picked; the other goes along.
		changes.SelectedRows.Clear();

		foreach (var path in new[] { "Aside/Edited.txt", "Aside/New.txt", "Aside/Gone.txt", "Aside/Fresh.txt" })
		{
			changes.SelectedRows.Add(changes.FindFile(path)!);
		}

		// The default change has no shelf, so its files need a change of their own, with a description.
		changes.ShelveAndRevertCommand.Execute(null);
		var describe = await stand.Dialog<PromptDialogViewModel>("It asks for a description");
		stand.Window.Shot("shelve-dialog");
		describe.Text = "Set aside by a test";
		await stand.Accept(describe);
		await Until(() => changes.Rows.OfType<GroupRow>().Any(group => group.Shelf?.Description == "Set aside by a test"), "The new change shows its shelf");
		var group = changes.Rows.OfType<GroupRow>().Single(group => group.Shelf?.Description == "Set aside by a test");
		var change = group.Change!;
		Assert.Equal(5, group.Shelf!.Count);
		Assert.True(group.Shelf is { Mine: true, Here: true });
		await Until(() => changes.FindFile("Aside/Edited.txt") is null, "The files are closed");
		Assert.Equal(Sandbox.kFirst, Sandbox.Read("ada", "Aside/Edited.txt"));
		Assert.Equal(Sandbox.kFirst, Sandbox.Read("ada", "Aside/Old.txt"));
		Assert.True(Exists("Aside/Gone.txt"));
		Assert.False(Exists("Aside/New.txt"));
		Assert.False(Exists("Aside/Fresh.txt"));
		Assert.NotNull(changes.FindFile("Notes.txt"));
		stand.Window.Shot("shelf-in-changes");

		// The chip opens the shelf's tab on it.
		stand.Window.Click(stand.Window.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "ShelfChip" && button.IsEffectivelyVisible && button.DataContext == group));
		await Until(() => page.IsShelvesTab && shelves.Selected?.Change == change && shelves.DetailFiles.Count == 5, "The shelf's files are listed");

		async Task Look(string path, string left, string right)
		{
			shelves.FocusedFile = shelves.DetailFiles.Single(file => file.Path == path);
			await Until(() => page.Diff.Title == Path.GetFileName(path) && page.Diff.HasContent && !page.Diff.IsLoading, $"{path} has a diff: {page.Diff.Message}");
			Assert.Equal(left, Text(page.Diff.Content!.Left));
			Assert.Equal(right, Text(page.Diff.Content!.Right));
		}

		await Look("Aside/New.txt", Sandbox.kFirst, kEdited);
		await Look("Aside/Old.txt", Sandbox.kFirst, "");
		await Look("Aside/Gone.txt", Sandbox.kFirst, "");
		await Look("Aside/Fresh.txt", "", "fresh\n");
		await Look("Aside/Edited.txt", Sandbox.kFirst, kEdited);
		await Stage.Colored();
		stand.Window.Shot("shelves-dark");
		Stage.UseTheme(dark: false);
		stand.Window.Shot("shelves-light");
		Stage.UseTheme(dark: true);

		// A window shows the same, with nothing to edit: a shelf isn't a file on this machine.
		await page.OpenInspectedDiffCommand.ExecuteAsync(null);
		Assert.Equal($"Aside/Edited.txt on shelf {change}", stand.Host.Compared!.RightLabel);
		Assert.False(stand.Host.Compared.Editable);
		stand.Host.Diff!.Close();

		// Unshelving offers the shelf's own change first.
		shelves.UnshelveCommand.Execute(null);
		var choose = await stand.Dialog<ChooseChangeDialogViewModel>("It asks which change");
		Assert.Equal(change, choose.Selected?.Change);
		stand.Window.Shot("unshelve-dialog");
		await stand.Accept(choose);
		await Until(() => changes.FindFile("Aside/New.txt")?.Change == change, "The files are opened again");
		Assert.Null(stand.Main.Dialog);
		Assert.Equal(kEdited, Sandbox.Read("ada", "Aside/Edited.txt"));
		Assert.Equal(kEdited, Sandbox.Read("ada", "Aside/New.txt"));
		Assert.Equal("fresh\n", Sandbox.Read("ada", "Aside/Fresh.txt"));
		Assert.False(Exists("Aside/Gone.txt"));
		Assert.False(Exists("Aside/Old.txt"));

		// The local file and the shelf's copy have the same base, and the panel says which it shows.
		string RightTitle() => stand.Window.GetVisualDescendants().OfType<DiffPanel>().Single().FindControl<TextBlock>("RightTitle")!.Text!;
		Sandbox.Write("ada", "Aside/Edited.txt", kEdited + "six\n");
		await Until(() => changes.FindFile("Aside/Edited.txt") is not null, "The file is still opened");
		page.InspectLocal(changes.FindFile("Aside/Edited.txt")!);
		await Until(() => page.Diff.HasContent && Text(page.Diff.Content!.Right) == kEdited + "six\n", "The panel shows the local file");
		Assert.DoesNotContain("on shelf", RightTitle());
		page.InspectShelved(shelves.DetailFiles.Single(file => file.Path == "Aside/Edited.txt"));
		await Until(() => page.Diff.HasContent && Text(page.Diff.Content!.Right) == kEdited, "The panel shows the shelf's copy");
		Stage.Settle();
		Assert.Contains($"on shelf {change}", RightTitle());

		// Shelving again replaces what is there, and the panel follows.
		changes.ShelveGroupCommand.Execute(changes.Rows.OfType<GroupRow>().Single(row => row.Change == change));
		await Until(() => page.Diff.HasContent && Text(page.Diff.Content!.Right) == kEdited + "six\n", "The panel shows what was shelved now");

		// Some files come off it, and then the rest.
		shelves.SelectedFiles.Clear();
		shelves.SelectedFiles.Add(shelves.DetailFiles.Single(file => file.Path == "Aside/Old.txt"));
		shelves.DeleteFilesCommand.Execute(null);
		await stand.Accept(await stand.Dialog<ConfirmDialogViewModel>("It asks before deleting files"));
		await Until(() => shelves.DetailFiles.Count == 3, "Both halves of the move are off the shelf");
		shelves.DeleteCommand.Execute(null);
		await stand.Accept(await stand.Dialog<ConfirmDialogViewModel>("It asks before deleting the shelf"));
		await Until(() => shelves.Of(change) is null, "The shelf is gone");
		await Until(() => !changes.Rows.OfType<GroupRow>().Any(row => row.HasShelf && row.Change == change), "The chip is gone");
		Assert.Equal(kEdited + "six\n", Sandbox.Read("ada", "Aside/Edited.txt"));
		await stand.Close();
		sandbox.Crumb("ada", "submit", "-Change", change);
	});

	[Fact]
	public Task SomeoneElsesShelfIsMergedWithWhatIsOpen() => Stage.Run(async () =>
	{
		if (!sandbox.IsAvailable) return;
		BobSubmits("Handed/Text.txt");
		sandbox.Crumb("bob", "checkout", "Handed/Text.txt");
		Sandbox.Write("bob", "Handed/Text.txt", Sandbox.Bob);
		var shelf = CrumbNaming("bob", "shelve", "Handed/Text.txt", "-Revert", "-Description", "Over to ada");
		var mine = NewChange("ada", "Takes bob's lines");
		sandbox.Crumb("ada", "checkout", "Handed/Text.txt", "-Change", mine);
		Sandbox.Write("ada", "Handed/Text.txt", Sandbox.Ada);
		var stand = await OpenAsync();
		var (page, shelves) = (stand.Page, stand.Shelves);
		page.Tab = "shelves";
		await Until(() => shelves.Shelves.Any(item => item.Change == shelf), "Bob's shelf is listed");
		shelves.Selected = shelves.Shelves.Single(item => item.Change == shelf);
		await Until(() => shelves.DetailFiles.Count == 1 && shelves.DetailFiles[0].Shelf.Change == shelf, "Its file is listed");

		// It is bob's, so ada can't delete or submit it.
		Assert.False(shelves.Selected.IsMine);
		Assert.DoesNotContain(stand.Window.GetVisualDescendants().OfType<Button>(), button => button.Name is "DeleteShelf" or "SubmitShelf" && button.IsEffectivelyVisible);

		shelves.UnshelveCommand.Execute(null);
		var choose = await stand.Dialog<ChooseChangeDialogViewModel>("It asks which change");
		choose.Selected = choose.Choices.Single(choice => choice.Change == mine);
		await stand.Accept(choose);

		// Ada has it open, so nothing happens to it until she says so.
		var merge = await stand.Dialog<ConfirmDialogViewModel>("It asks about the opened file");
		Assert.False(merge.IsDanger);
		Assert.Contains("Text.txt", merge.Message);
		Assert.Equal(Sandbox.Ada, Sandbox.Read("ada", "Handed/Text.txt"));
		stand.Window.Shot("unshelve-merge");
		await stand.Accept(merge);
		await Until(() => stand.Changes.FindFile("Handed/Text.txt") is { NeedsResolve: true }, "The file needs resolve");
		Assert.Equal(Sandbox.Ada, Sandbox.Read("ada", "Handed/Text.txt"));

		stand.Host.OnMerge = async window =>
		{
			var panel = (MergePanel)window.Panel;
			Assert.Equal($"Text.txt on shelf {shelf}", stand.Host.Merging!.Labels.Theirs);
			panel.Choose(panel.Current, Resolution.TheirsThenYours);
			window.Key(Avalonia.Input.Key.S, Stage.Command);
			await Until(() => window.Outcome != MergeOutcome.NotSaved || panel.NoticeText.Length > 0, "The merge is saved");
		};
		await stand.Changes.OpenAsync(stand.Changes.FindFile("Handed/Text.txt")!);
		Assert.Equal("one\ntwo bob\ntwo ada\nthree\nfour bob\nfive\n", Sandbox.Read("ada", "Handed/Text.txt"));
		Assert.False(stand.Changes.FindFile("Handed/Text.txt")!.NeedsResolve);
		await stand.Close();
		sandbox.Crumb("ada", "submit", "-Change", mine);
		sandbox.Crumb("bob", "shelve", "-Delete", shelf);
	});

	/// <summary>Crumb replaces a file nothing has opened without a word, so Loaf has to ask.</summary>
	[Fact]
	public Task UnshelvingAsksBeforeItReplacesFilesOnDisk() => Stage.Run(async () =>
	{
		if (!sandbox.IsAvailable) return;
		BobSubmits("InTheWay/Edited.txt");
		sandbox.Crumb("ada", "checkout", "InTheWay/Edited.txt");
		Sandbox.Write("ada", "InTheWay/Edited.txt", kEdited);
		Sandbox.Write("ada", "InTheWay/Same.txt", "same\n");
		Sandbox.Write("ada", "InTheWay/Added.txt", "added\n");
		sandbox.Crumb("ada", "add", "InTheWay/Same.txt", "InTheWay/Added.txt");
		var shelf = CrumbNaming("ada", "shelve", "InTheWay/Edited.txt", "InTheWay/Same.txt", "InTheWay/Added.txt", "-Description", "In the way");

		// A plain revert leaves added files on disk. One of them then becomes something else, as does the edited one.
		sandbox.Crumb("ada", "revert", "InTheWay/Edited.txt", "InTheWay/Same.txt", "InTheWay/Added.txt");
		WriteAnyway("InTheWay/Edited.txt", "mine\n");
		WriteAnyway("InTheWay/Added.txt", "mine too\n");
		var stand = await OpenAsync();

		async Task<ConfirmDialogViewModel> Unshelve()
		{
			stand.Shelves.AskToUnshelve(stand.Shelves.Of(shelf)!);
			await stand.Accept(await stand.Dialog<ChooseChangeDialogViewModel>("It asks which change"));
			return await stand.Dialog<ConfirmDialogViewModel>("It asks before replacing files");
		}

		var replace = await Unshelve();
		Assert.True(replace.IsDanger);
		Assert.Contains("Edited.txt", replace.Message);
		Assert.Contains("Added.txt", replace.Message);
		Assert.DoesNotContain("Same.txt", replace.Message);
		await Stage.Colored();
		stand.Window.Shot("unshelve-replace");
		replace.CancelCommand.Execute(null);
		await Task.Delay(300);
		Stage.Settle();
		Assert.Equal("mine\n", Sandbox.Read("ada", "InTheWay/Edited.txt"));
		Assert.Equal("mine too\n", Sandbox.Read("ada", "InTheWay/Added.txt"));

		await stand.Accept(await Unshelve());
		await Until(() => stand.Changes.FindFile("InTheWay/Added.txt")?.Change == shelf, "The files are opened");
		Assert.Equal(kEdited, Sandbox.Read("ada", "InTheWay/Edited.txt"));
		Assert.Equal("added\n", Sandbox.Read("ada", "InTheWay/Added.txt"));
		await stand.Close();
		sandbox.Crumb("ada", "submit", "-Change", shelf);
	});

	/// <summary>Loaf says what forcing a refused file would do before anyone agrees to it, so that has to be what the server
	/// then does.</summary>
	[Fact]
	public async Task ForcingAFileDoesWhatLoafSaysItWill()
	{
		if (!sandbox.IsAvailable) return;
		string[] text = ["Force/Text.txt", "Force/Deleted.txt"];
		string[] binary = ["Force/Picture.bin"];
		string[] exclusive = ["Force/Model.bin"];

		foreach (var file in (string[])[.. text, .. binary, .. exclusive])
		{
			Sandbox.Write("bob", file, Sandbox.kFirst);
		}

		sandbox.Crumb("bob", ["add", .. text]);
		sandbox.Crumb("bob", ["add", .. binary, "-Type", "Binary"]);
		sandbox.Crumb("bob", ["add", .. exclusive, "-Type", "Binary+Exclusive"]);
		sandbox.Submit("bob", "To force");
		sandbox.Crumb("ada", "sync");

		var change = NewChange("ada", "To force");
		string[] all = [.. text, .. binary, .. exclusive];
		sandbox.Crumb("ada", ["checkout", .. all, "-Change", change]);

		foreach (var file in all)
		{
			Sandbox.Write("ada", file, kEdited);
		}

		Sandbox.Write("ada", "Force/Both.txt", "ada's\n");
		sandbox.Crumb("ada", "add", "Force/Both.txt");
		sandbox.Crumb("ada", "change", "move", "Force/Both.txt", "-To", change);
		sandbox.Crumb("ada", "shelve", "-Change", change, "-Revert");

		// Bob goes past the exclusive file, and submits a file of the added one's name, which ada then edits.
		sandbox.Crumb("bob", "checkout", "Force/Model.bin");
		Sandbox.Write("bob", "Force/Model.bin", "bob's\n");
		Sandbox.Write("bob", "Force/Both.txt", "bob's\n");
		sandbox.Crumb("bob", "add", "Force/Both.txt");
		sandbox.Submit("bob", "In the meantime");
		sandbox.Crumb("ada", "sync");
		sandbox.Crumb("ada", "checkout", "Force/Text.txt", "Force/Picture.bin", "Force/Both.txt", "-Change", change);
		sandbox.Crumb("ada", "delete", "Force/Deleted.txt", "-Change", change);
		Sandbox.Write("ada", "Force/Text.txt", Sandbox.Ada);
		Sandbox.Write("ada", "Force/Picture.bin", "mine\n");

		Task<UnshelveDto> Unshelve(string[] paths, bool force) => CrumbCore.Instance.Call<UnshelveDto>(
			Sessions.Workspace(Sandbox.Workspace("ada")), "ws.unshelve", new { shelf = change, change, paths, force });

		var asked = await Unshelve([], force: false);
		Assert.Null(asked.InTheWay);
		Assert.Equal(0, asked.Opened);
		Assert.Equal(
			["Force/Both.txt: ", "Force/Deleted.txt: replace", "Force/Model.bin: discard", "Force/Picture.bin: replace", "Force/Text.txt: resolve"],
			asked.Refused!.OrderBy(file => file.Path, StringComparer.Ordinal).Select(file => $"{file.Path}: {file.Force}"));
		Assert.All(asked.Refused!, file => Assert.NotEqual("", file.Detail));

		var forced = await Unshelve([.. asked.Refused!.Where(file => file.Force.Length > 0).Select(file => file.Path)], force: true);
		Assert.Equal((4, 1), (forced.Opened, forced.NeedsResolve));
		Assert.Empty(forced.Refused!);
		Assert.Equal(Sandbox.Ada, Sandbox.Read("ada", "Force/Text.txt"));
		Assert.Equal(kEdited, Sandbox.Read("ada", "Force/Picture.bin"));
		Assert.Equal(kEdited, Sandbox.Read("ada", "Force/Deleted.txt"));
		Assert.Equal(kEdited, Sandbox.Read("ada", "Force/Model.bin"));

		// And the one it says can't be forced can't be.
		Assert.Single((await Unshelve(["Force/Both.txt"], force: true)).Refused!);
		Assert.Equal("bob's\n", Sandbox.Read("ada", "Force/Both.txt"));

		sandbox.Crumb("ada", ["revert", .. all, "Force/Both.txt"]);
		sandbox.Crumb("ada", "shelve", "-Delete", change);
		sandbox.Crumb("ada", "change", "delete", change);
	}

	/// <summary>Submitting a change deletes its shelf, with what is only there.</summary>
	[Fact]
	public Task SubmittingAChangeSaysWhatItsShelfWouldLose() => Stage.Run(async () =>
	{
		if (!sandbox.IsAvailable) return;
		BobSubmits("Lost/One.txt", "Lost/Two.txt");
		var change = NewChange("ada", "Half on the shelf");
		sandbox.Crumb("ada", "checkout", "Lost/One.txt", "Lost/Two.txt", "-Change", change);
		Sandbox.Write("ada", "Lost/One.txt", kEdited);
		Sandbox.Write("ada", "Lost/Two.txt", kEdited);
		sandbox.Crumb("ada", "shelve", "-Change", change);
		sandbox.Crumb("ada", "revert", "Lost/Two.txt");
		var stand = await OpenAsync();
		var changes = stand.Changes;
		await Until(() => changes.Targets.Any(target => target.Change == change) && stand.Shelves.Of(change) is not null, "The change and its shelf are listed");
		changes.SubmitTarget = changes.Targets.Single(target => target.Change == change);
		await Until(() => changes.CanSubmit, "It can be submitted");
		changes.SubmitCommand.Execute(null);
		var warning = await stand.Dialog<ConfirmDialogViewModel>("It warns about the shelf");
		Assert.True(warning.IsDanger);
		Assert.Contains("Two.txt", warning.Message);
		Assert.DoesNotContain("One.txt", warning.Message);
		stand.Window.Shot("submit-warning");
		await stand.Accept(warning);
		await Until(() => !changes.IsSubmitting && changes.Targets.All(target => target.Change != change), "The change is submitted");
		await Until(() => stand.Shelves.Of(change) is null, "Its shelf is gone");
		sandbox.Crumb("bob", "sync");
		Assert.Equal(kEdited, Sandbox.Read("bob", "Lost/One.txt"));
		Assert.Equal(Sandbox.kFirst, Sandbox.Read("bob", "Lost/Two.txt"));
		await stand.Close();
	});

	[Fact]
	public Task AShelfIsSubmittedFromTheServer() => Stage.Run(async () =>
	{
		if (!sandbox.IsAvailable) return;
		BobSubmits("Reviewed/Text.txt");
		var change = NewChange("ada", "Reviewed");
		sandbox.Crumb("ada", "checkout", "Reviewed/Text.txt", "-Change", change);
		Sandbox.Write("ada", "Reviewed/Text.txt", kEdited);
		sandbox.Crumb("ada", "shelve", "-Change", change);
		var stand = await OpenAsync();
		var shelves = stand.Shelves;
		await Until(() => shelves.Of(change) is not null, "The shelf is listed");
		shelves.Show(change);
		await Until(() => shelves.Selected?.Change == change, "The shelf is selected");

		// While its change has the file open, submitting that is the way.
		await shelves.SubmitCommand.ExecuteAsync(null);
		Assert.Null(stand.Main.Dialog);
		Assert.Contains(stand.Main.Toasts, toast => toast.Title.Contains("still has 1 file opened", StringComparison.Ordinal));

		sandbox.Crumb("ada", "revert", "Reviewed/Text.txt");
		await shelves.SubmitCommand.ExecuteAsync(null);
		var submit = await stand.Dialog<PromptDialogViewModel>("It asks for a description");
		Assert.Equal("Reviewed", submit.Text);
		submit.Text = "Reviewed and in";
		await stand.Accept(submit);
		await Until(() => shelves.Of(change) is null, "The shelf is gone");
		Assert.Equal(Sandbox.kFirst, Sandbox.Read("ada", "Reviewed/Text.txt"));
		sandbox.Crumb("bob", "sync");
		Assert.Equal(kEdited, Sandbox.Read("bob", "Reviewed/Text.txt"));
		await stand.Close();
		sandbox.Crumb("ada", "sync");
	});

	/// <summary>The server refuses to delete a change that has a shelf, so Loaf deletes both, once it is told to.</summary>
	[Fact]
	public Task DeletingAChangeTakesItsShelfAlong() => Stage.Run(async () =>
	{
		if (!sandbox.IsAvailable) return;
		var change = NewChange("ada", "Never mind");
		Sandbox.Write("ada", "Never/Mind.txt", "never\n");
		sandbox.Crumb("ada", "add", "Never/Mind.txt");
		sandbox.Crumb("ada", "change", "move", "Never/Mind.txt", "-To", change);
		sandbox.Crumb("ada", "shelve", "-Change", change, "-Revert");
		var stand = await OpenAsync();
		await Until(() => stand.Changes.Rows.OfType<GroupRow>().Any(group => group.Change == change && group.HasShelf), "The change shows its shelf");
		stand.Changes.DeleteChangeCommand.Execute(stand.Changes.Rows.OfType<GroupRow>().Single(group => group.Change == change));
		var delete = await stand.Dialog<ConfirmDialogViewModel>("It asks first");
		Assert.True(delete.IsDanger);
		await stand.Accept(delete);
		await Until(() => stand.Changes.Targets.All(target => target.Change != change) && stand.Shelves.Of(change) is null, "Both are gone");
		await stand.Close();
		Assert.DoesNotContain(change + " ", sandbox.Crumb("ada", "shelves"));
	});
}
