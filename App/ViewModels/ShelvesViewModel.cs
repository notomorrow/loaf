using System.Collections.ObjectModel;
using System.Text.Json;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Loaf.Bridge;
using Loaf.Services;

namespace Loaf.ViewModels;

/// <summary>One shelf in the list.</summary>
public sealed class ShelfItem(ShelfDto shelf)
{
	public ShelfDto Shelf { get; } = shelf;
	public string Change { get; } = shelf.Change;
	public string User { get; } = shelf.User;
	public string Initials { get; } = Fmt.Initials(shelf.User);
	public IBrush Avatar { get; } = Fmt.Avatar(shelf.User);
	public string Summary { get; } = Fmt.FirstLine(shelf.Description) is { Length: > 0 } line ? line : "(no description)";
	public string Description { get; } = shelf.Description.Trim() is { Length: > 0 } text ? text : "(no description)";
	public string Count { get; } = Fmt.Files(shelf.Count);
	public string When { get; } = Fmt.Relative(shelf.Time);
	public string WhenFull { get; } = Fmt.Full(shelf.Time);
	public string Detail { get; } = $"{Fmt.Full(shelf.Time)} · {shelf.Workspace} · {Fmt.Files(shelf.Count)}, {Fmt.Bytes(shelf.Bytes)}";
	public bool IsMine { get; } = shelf.Mine;
	public string Search { get; } = $"{shelf.Change} {shelf.User} {shelf.Workspace} {shelf.Description}".ToLowerInvariant();
}

/// <summary>A file on a shelf.</summary>
/// <param name="from">The change of the revision it was opened from, or 0 for a new file.</param>
public sealed class ShelfFileItem(ShelfDto shelf, ShelvedFileDto file, ulong from)
{
	public ShelfDto Shelf { get; } = shelf;
	public ShelvedFileDto File { get; } = file;
	public ulong From { get; } = from;
	public string Path { get; } = file.Path;
	public string FileName { get; } = Fmt.FileName(file.Path);
	public string Folder { get; } = Fmt.Folder(file.Path);
	public string Kind { get; } = Fmt.ActionKind(file.Action);
	public string Label { get; } = Fmt.ActionLabel(file.Action);
	public string Detail { get; } = file.MoveSource.Length > 0 ? $"from {file.MoveSource}"
		: file.MoveTarget.Length > 0 ? $"to {file.MoveTarget}"
		: file.Action == "delete" ? ""
		: $"{file.Type?.Name ?? "Text"} · {Fmt.Bytes(file.Size)}";

	/// <summary>The path its history is under, a moved file's being the one it was moved from.</summary>
	public string HistoryPath => File.MoveSource.Length > 0 ? File.MoveSource : Path;
}

/// <summary>
/// The Shelves tab: everyone's shelves in the stream, newest first, and the one selected with its files and diffs. A shelf
/// is a pending change's files kept on the server, to come back to, to move to another machine or to hand to someone.
/// </summary>
public sealed partial class ShelvesViewModel : ViewModelBase
{
	/// <summary>How long what was shown before stays while something new is read, so quick answers don't flicker.</summary>
	private static readonly TimeSpan sPatience = TimeSpan.FromMilliseconds(120);

	/// <summary>A list read within this long is new enough for a check nobody asked for.</summary>
	private static readonly TimeSpan sFresh = TimeSpan.FromSeconds(4);

	/// <summary>After a failure nothing reads the list by itself for this long: a server too old to have shelves hangs up on
	/// anyone who asks for them.</summary>
	private static readonly TimeSpan sRest = TimeSpan.FromSeconds(60);

	private List<ShelfItem> mAll = [];
	private CancellationTokenSource mLoad = new();
	private CancellationTokenSource mDescribe = new();
	private DateTime mLoadedAt = DateTime.MinValue;
	private DateTime mFailedAt = DateTime.MinValue;

	/// <summary>The shelf whose files are shown.</summary>
	private ShelfItem? mDescribed;

	/// <summary>A shelf to select once a list has it.</summary>
	private string? mWanted;

	/// <summary>True while the lists are given new items, which shouldn't count as someone picking one.</summary>
	private bool mbArranging;

	public ShelvesViewModel(WorkspaceViewModel workspace)
	{
		Workspace = workspace;
		SelectedFiles.CollectionChanged += (_, _) => HasFileSelection = SelectedFiles.Count > 0;
	}

	public WorkspaceViewModel Workspace { get; }
	private MainViewModel Main => Workspace.Main;

	public const string AllUsers = "All users";

	[ObservableProperty]
	public partial IReadOnlyList<ShelfItem> Shelves { get; set; } = [];

	[ObservableProperty]
	public partial IReadOnlyList<string> Users { get; set; } = [AllUsers];

	[ObservableProperty]
	public partial string SelectedUser { get; set; } = AllUsers;

	[ObservableProperty]
	public partial bool MineOnly { get; set; }

	[ObservableProperty]
	public partial string Filter { get; set; } = "";

	/// <summary>Why the list is empty, or what went wrong reading it.</summary>
	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(HasNote))]
	public partial string Note { get; set; } = "";

	public bool HasNote => Note.Length > 0;

	[ObservableProperty]
	public partial bool IsLoaded { get; set; }

	[ObservableProperty]
	public partial bool IsLoading { get; set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(HasDetail))]
	public partial ShelfItem? Selected { get; set; }

	public bool HasDetail => Selected is not null;

	[ObservableProperty]
	public partial IReadOnlyList<ShelfFileItem> DetailFiles { get; set; } = [];

	public ObservableCollection<object> SelectedFiles { get; } = [];

	[ObservableProperty]
	public partial object? FocusedFile { get; set; }

	[ObservableProperty]
	public partial bool HasFileSelection { get; set; }

	/// <summary>The shelf of one of this workspace's pending changes, or null when it has none.</summary>
	public ShelfDto? Of(string? change) => mAll.FirstOrDefault(item => item.Shelf.Here && item.Change == change)?.Shelf;

	/// <summary>Gives up on what is being read.</summary>
	public void Close()
	{
		mLoad.Cancel();
		mDescribe.Cancel();
	}

	/// <summary>Opens the tab with a shelf selected.</summary>
	public void Show(string change)
	{
		mWanted = change;
		Filter = "";

		if (Workspace.IsShelvesTab)
		{
			_ = LoadAsync(quiet: true);
		}
		else
		{
			Workspace.Tab = "shelves";
		}
	}

	/// <summary>Reads the list again for something other than the person asking, unless it was just read or can't be.</summary>
	public Task KeepUpAsync() => DateTime.UtcNow - mLoadedAt > sFresh ? FollowAsync() : Task.CompletedTask;

	/// <summary>Reads the list again after something that may have changed it, unless it can't be read.</summary>
	public Task FollowAsync() => DateTime.UtcNow - mFailedAt > sRest ? LoadAsync(quiet: true) : Task.CompletedTask;

	/// <summary>Reads the list. Asking again gives up on what was being read before.</summary>
	public async Task LoadAsync(bool quiet = false)
	{
		mLoad.Cancel();
		var load = mLoad = new CancellationTokenSource();
		IsLoading = !quiet;

		try
		{
			var shelves = (await Workspace.Look<ShelvesDto>("depot", "ws.shelves", cancel: load.Token)).Shelves ?? [];

			if (load.IsCancellationRequested)
			{
				return;
			}

			// The items there already are kept, so a refresh leaves the selection and the scroll position alone.
			var known = mAll.ToDictionary(item => item.Change);
			mAll = [.. shelves.Select(shelf => known.TryGetValue(shelf.Change, out var item) && item.Shelf == shelf ? item : new ShelfItem(shelf))];
			mLoadedAt = DateTime.UtcNow;
			mFailedAt = DateTime.MinValue;
			IsLoaded = true;
			Arrange();
			Workspace.Changes.ApplyShelves();

			if (mDescribed is { } described && mAll.All(item => item.Change != described.Change))
			{
				Workspace.RefreshShelved(described.Change, []);
			}
		}
		catch (OperationCanceledException)
		{
			// It was asked for again since.
		}
		catch (CoreException exception)
		{
			if (!load.IsCancellationRequested)
			{
				mFailedAt = DateTime.UtcNow;
				Note = mAll.Count == 0 ? $"Couldn't read the shelves. {exception.Message}" : "";
			}
		}
		finally
		{
			if (ReferenceEquals(mLoad, load))
			{
				IsLoading = false;
			}
		}
	}

	partial void OnFilterChanged(string value) => Arrange();
	partial void OnMineOnlyChanged(bool value) => Arrange();
	partial void OnSelectedUserChanged(string value)
	{
		if (!mbArranging) Arrange();
	}

	/// <summary>Puts what the words typed leave of the list on screen, with the shelf that was selected still so.</summary>
	private void Arrange()
	{
		var users = new List<string> { AllUsers };
		users.AddRange(mAll.Select(s => s.User).Where(u => !string.IsNullOrWhiteSpace(u)).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(u => u, StringComparer.OrdinalIgnoreCase));

		var words = Filter.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
		var byUser = !MineOnly && SelectedUser is { Length: > 0 } sel && !string.Equals(sel, AllUsers, StringComparison.OrdinalIgnoreCase) ? sel : null;

		List<ShelfItem> shown = [.. mAll.Where(shelf =>
			(!MineOnly || shelf.IsMine) &&
			(byUser is null || string.Equals(shelf.User, byUser, StringComparison.OrdinalIgnoreCase)) &&
			(words.Length == 0 || words.All(shelf.Search.Contains)))];
		var before = Selected?.Change;

		if (mWanted is { } wanted && shown.Any(shelf => shelf.Change == wanted))
		{
			before = wanted;
			mWanted = null;
		}

		mbArranging = true;

		if (!users.SequenceEqual(Users))
		{
			var keepUser = SelectedUser;
			Users = users;
			SelectedUser = users.FirstOrDefault(u => string.Equals(u, keepUser, StringComparison.OrdinalIgnoreCase)) ?? AllUsers;
		}

		if (!shown.SequenceEqual(Shelves))
		{
			Shelves = shown;
		}

		Selected = shown.FirstOrDefault(shelf => shelf.Change == before) ?? shown.FirstOrDefault();
		mbArranging = false;
		Note = shown.Count > 0 || !IsLoaded ? ""
			: words.Length > 0 && mAll.Count > 0 ? $"No shelf here matches “{Filter.Trim()}”."
			: "Nothing is shelved in this stream. Shelving keeps a pending change's files on the server, to come back to or to hand to someone.";

		// Only the tab shows a shelf's files, and opening it reads the list again.
		if (Workspace.IsShelvesTab)
		{
			_ = DescribeAsync(Selected);
		}
	}

	partial void OnSelectedChanged(ShelfItem? value)
	{
		if (!mbArranging)
		{
			_ = DescribeAsync(value);
		}
	}

	private async Task DescribeAsync(ShelfItem? item)
	{
		mDescribe.Cancel();
		var describe = mDescribe = new CancellationTokenSource();
		var cancel = describe.Token;

		if (item is null)
		{
			mDescribed = null;
			ShowFiles([]);
			return;
		}

		var is_shown = mDescribed?.Change == item.Change;

		try
		{
			var reading = ReadFilesAsync(item.Shelf, cancel);

			if (!is_shown && await Task.WhenAny(reading, Task.Delay(sPatience, cancel)) != reading && !cancel.IsCancellationRequested)
			{
				ShowFiles([]);
			}

			var files = await reading;

			if (cancel.IsCancellationRequested)
			{
				return;
			}

			var is_newer = is_shown && !ReferenceEquals(mDescribed, item);
			mDescribed = item;
			ShowFiles([.. files.Select(file => new ShelfFileItem(item.Shelf, file, FindBase(file, files)))]);

			if (is_newer)
			{
				Workspace.RefreshShelved(item.Change, DetailFiles);
			}
		}
		catch (OperationCanceledException)
		{
			// Another shelf was picked.
		}
		catch (CoreException exception)
		{
			if (!cancel.IsCancellationRequested && !is_shown)
			{
				ShowFiles([]);
				Main.Toast("error", $"Couldn't read shelf {item.Change}", exception.Message);
			}
		}
	}

	/// <summary>What is on a shelf now.</summary>
	public async Task<List<ShelvedFileDto>> ReadFilesAsync(ShelfDto shelf, CancellationToken cancel = default) =>
		(await Workspace.Look<ShelfFilesDto>("depot", "ws.shelf", new { shelf = shelf.Change }, cancel)).Files ?? [];

	/// <summary>The change a shelved file was opened from. A move keeps its on the half that deletes the old path.</summary>
	private static ulong FindBase(ShelvedFileDto file, List<ShelvedFileDto> files) => file.Base > 0 || file.MoveSource.Length == 0
		? file.Base
		: files.FirstOrDefault(other => string.Equals(other.Path, file.MoveSource, StringComparison.OrdinalIgnoreCase))?.Base ?? 0;

	/// <summary>Lists a shelf's files, with those selected before still so.</summary>
	private void ShowFiles(List<ShelfFileItem> files)
	{
		if (files.Select(item => (item.Shelf, item.File)).SequenceEqual(DetailFiles.Select(item => (item.Shelf, item.File))))
		{
			return;
		}

		var shelf = DetailFiles.FirstOrDefault()?.Shelf.Change;
		var is_same = files.FirstOrDefault()?.Shelf.Change == shelf;
		var selected = is_same ? SelectedFiles.OfType<ShelfFileItem>().Select(file => file.Path).ToHashSet() : [];
		var focused = is_same ? (FocusedFile as ShelfFileItem)?.Path : null;
		mbArranging = true;
		DetailFiles = files;
		SelectedFiles.Clear();

		foreach (var file in files.Where(file => selected.Contains(file.Path)))
		{
			SelectedFiles.Add(file);
		}

		FocusedFile = files.FirstOrDefault(file => file.Path == focused);
		mbArranging = false;
	}

	partial void OnFocusedFileChanged(object? value)
	{
		if (value is ShelfFileItem file && !mbArranging)
		{
			Workspace.InspectShelved(file);
		}
	}

	/// <summary>The files selected, each half of a move bringing the other along, since a shelf keeps them together.</summary>
	private string[] SelectedPaths()
	{
		var wanted = SelectedFiles.OfType<ShelfFileItem>()
			.SelectMany(file => new[] { file.Path, file.File.MoveSource, file.File.MoveTarget })
			.ToHashSet(StringComparer.OrdinalIgnoreCase);
		return [.. DetailFiles.Select(file => file.Path).Where(wanted.Contains)];
	}

	[RelayCommand]
	private Task Refresh() => LoadAsync();

	[RelayCommand]
	private void Unshelve()
	{
		if (Selected is { } item)
		{
			AskToUnshelve(item.Shelf);
		}
	}

	[RelayCommand]
	private void UnshelveFiles()
	{
		if (Selected is { } item && SelectedPaths() is { Length: > 0 } paths)
		{
			AskToUnshelve(item.Shelf, paths);
		}
	}

	[RelayCommand]
	private void Delete()
	{
		if (Selected is { IsMine: true } item)
		{
			AskToDelete(item.Shelf);
		}
	}

	[RelayCommand]
	private void DeleteFiles()
	{
		if (Selected is { IsMine: true } item && SelectedPaths() is { Length: > 0 } paths)
		{
			AskToDelete(item.Shelf, paths);
		}
	}

	/// <summary>Asks which pending change to open a shelf's files in, all of them or those named, and opens them there.</summary>
	public void AskToUnshelve(ShelfDto shelf, string[]? paths = null) => Workspace.ChooseChange(
		paths is null ? $"Unshelve {shelf.Change}" : WorkspaceViewModel.NameFiles("Unshelve", paths),
		"Unshelve",
		change => UnshelveAsync(shelf.Change, change, paths ?? []),
		$"Opens {(paths is null ? Fmt.Files(shelf.Count) : Fmt.Files(paths.Length))} here as {(shelf.Mine ? "you" : shelf.User)} shelved them. They stay on the shelf too.",
		prefer: shelf.Here ? shelf.Change : null);

	/// <summary>Opens a shelf's files in a change. What it would lose or leave out is asked about before it is tried again
	/// with overwrite, for files on disk nothing has opened, or force, for files that are opened or behind.</summary>
	private async Task UnshelveAsync(string shelf, string change, string[] paths, bool overwrite = false, bool force = false)
	{
		UnshelveDto? result = null;
		await Main.RunAsync("Unshelving", async () =>
			result = await Workspace.Call<UnshelveDto>("ws.unshelve", new { shelf, change, paths, overwrite, force }), $"Couldn't unshelve {shelf}");

		if (result is null)
		{
			return;
		}

		void Again(string title, string message, string primary, bool danger, string[] again, bool replace, bool insist) =>
			Main.ShowDialog(new ConfirmDialogViewModel(Main, title, message, primary, danger, () =>
			{
				_ = UnshelveAsync(shelf, change, again, replace, insist);
				return Task.CompletedTask;
			}));

		if (result.InTheWay is { Count: > 0 } in_the_way)
		{
			Again($"Replace {Fmt.Files(in_the_way.Count)} on disk?",
				$"{Fmt.Names(in_the_way)} changed here without being opened, or the depot doesn't have {(in_the_way.Count == 1 ? "it" : "them")}. " +
				"Unshelving puts the shelf's copy in place, and what is on disk now is lost. To keep it, cancel and reconcile first.",
				"Replace and unshelve", danger: true, paths, replace: true, insist: force);
			return;
		}

		var refused = result.Refused ?? [];
		var asking = refused.Where(file => !force && file.Force.Length > 0).ToList();
		var left = refused.Except(asking).ToList();

		if (result.Opened > 0)
		{
			Main.Toast(result.NeedsResolve > 0 ? "warning" : "success", $"Unshelved {Fmt.Files(result.Opened)} from {shelf}",
				result.NeedsResolve > 0 ? $"{Fmt.Files(result.NeedsResolve)} to resolve before you can submit." : "");
		}

		if (left.Count > 0)
		{
			Main.Toast("warning", $"{Fmt.Files(left.Count)} not unshelved", $"{left[0].Path}: {left[0].Detail}");
		}

		if (asking.Count > 0)
		{
			var merged = asking.Where(file => file.Force == "resolve").Select(file => file.Path).ToList();
			var replaced = asking.Where(file => file.Force == "replace").Select(file => file.Path).ToList();
			var discarding = asking.Where(file => file.Force == "discard").Select(file => file.Path).ToList();
			var message = new List<string>();

			if (merged.Count > 0)
			{
				message.Add($"You have {Fmt.Names(merged)} open. Your edits stay, and you merge the shelf's into them with Resolve.");
			}

			if (replaced.Count > 0)
			{
				message.Add($"You have {Fmt.Names(replaced)} open, which can't be merged. The shelf's copy takes the place of yours, and your edits are lost.");
			}

			if (discarding.Count > 0)
			{
				message.Add($"Someone has submitted {Fmt.Names(discarding)} since it was shelved. Submitting the shelf's copy undoes what they did.");
			}

			var is_safe = replaced.Count + discarding.Count == 0;
			Again(is_safe ? "Merge with what you have open?" : $"Unshelve over {Fmt.Files(asking.Count)}?", string.Join("\n\n", message),
				is_safe ? "Unshelve to merge" : "Unshelve anyway", danger: !is_safe, [.. asking.Select(file => file.Path)], overwrite, insist: true);
		}

		await Workspace.AfterChangeAsync();
	}

	/// <summary>Asks before deleting a shelf, or files from one.</summary>
	/// <param name="and_change">Also deletes the pending change it belongs to, which has no opened files.</param>
	public void AskToDelete(ShelfDto shelf, string[]? paths = null, bool and_change = false)
	{
		var count = paths?.Length ?? shelf.Count;
		Main.ShowDialog(new ConfirmDialogViewModel(Main,
			and_change ? $"Delete {shelf.Change} and its shelf" : paths is null ? $"Delete shelf {shelf.Change}" : $"Delete from shelf {shelf.Change}",
			$"{(paths is null ? $"The {Fmt.Files(count)} on the shelf" : Fmt.Names(paths))} will be deleted from the server, which can't be undone. " +
			$"Your workspace's files stay as they are{(and_change ? "" : ", and so does the pending change")}.",
			"Delete", danger: true, async () =>
			{
				var result = await Workspace.Call<DeleteShelfDto>("ws.shelf.delete", new { shelf = shelf.Change, paths = paths ?? [] });

				if (and_change)
				{
					await Workspace.Call<JsonElement>("ws.change.delete", new { change = shelf.Change });
				}

				Main.Toast("success", and_change ? $"Deleted {shelf.Change} and its shelf" : result.Deleted ? $"Deleted shelf {shelf.Change}" : $"Deleted {Fmt.Files(result.Removed)} from shelf {shelf.Change}");
				_ = and_change ? Workspace.AfterChangeAsync() : LoadAsync(quiet: true);
			}));
	}

	/// <summary>Submits a shelf as it is on the server. A change that still has files opened is submitted from those instead,
	/// since submitting its shelf would leave the workspace with edits the server no longer counts as opened.</summary>
	[RelayCommand]
	private async Task Submit()
	{
		if (Selected is not { IsMine: true, Shelf: { } shelf })
		{
			return;
		}

		var opened = -1;
		await Main.RunAsync("Checking the shelf", async () =>
			opened = (await Workspace.Look<OpenedListDto>("depot", "ws.opened", new { all = true })).Files?.Count(file => file.Change == shelf.Change) ?? 0);

		if (opened != 0)
		{
			if (opened > 0)
			{
				Main.Toast("warning", $"{shelf.Change} still has {Fmt.Files(opened)} opened in {shelf.Workspace}",
					$"Submit the change from {(shelf.Here ? "the Changes tab" : "that workspace")} instead, or shelve and revert its files first.");
			}

			return;
		}

		Main.ShowDialog(new PromptDialogViewModel(Main, $"Submit shelf {shelf.Change}", "Description", shelf.Description, "Submit", async description =>
		{
			var result = await Workspace.Call<SubmitShelfDto>("ws.shelf.submit", new { shelf = shelf.Change, description });
			Main.Toast("success", $"Submitted @{result.Change}", $"{Fmt.Files(result.Count)} from shelf {shelf.Change}. Get latest brings {(result.Count == 1 ? "it" : "them")} into your workspace.");
			_ = AfterSubmitAsync();
		}, multiline: true, $"Submits the {Fmt.Files(shelf.Count)} as they are on the shelf, whatever your workspace has. The shelf is gone once they are in."));
	}

	private async Task AfterSubmitAsync()
	{
		await Workspace.AfterChangeAsync();

		if (Workspace.History.IsLoaded)
		{
			await Workspace.History.LoadAsync(quiet: true);
		}
	}

	/// <summary>Opens a shelved file against its base in a compare window, the focused one unless another is given.</summary>
	[RelayCommand]
	private Task Compare(ShelfFileItem? file) => (file ?? SelectedFiles.OfType<ShelfFileItem>().FirstOrDefault()) is { } item
		? Workspace.OpenDiffAsync(() => Workspace.Versions.CompareShelvedAsync(item.Shelf.Change, item.File, item.From))
		: Task.CompletedTask;

	[RelayCommand]
	private Task CompareWithWorkspace() => SelectedFiles.OfType<ShelfFileItem>().FirstOrDefault() is { } item
		? Workspace.OpenDiffAsync(() => Workspace.Versions.CompareShelvedWithWorkspaceAsync(item.Shelf.Change, item.File))
		: Task.CompletedTask;

	[RelayCommand]
	private void ShowFileHistory()
	{
		if (SelectedFiles.OfType<ShelfFileItem>().FirstOrDefault() is { } file)
		{
			Workspace.History.ShowPath(file.HistoryPath, folder: false, open_newest: true);
		}
	}

	[RelayCommand]
	private async Task CopyNumber()
	{
		if (Selected is { } item && Main.Host is { } host)
		{
			await host.CopyAsync(item.Change);
		}
	}

	[RelayCommand]
	private async Task CopyPath()
	{
		if (Main.Host is { } host)
		{
			await host.CopyAsync(string.Join(Environment.NewLine, SelectedFiles.OfType<ShelfFileItem>().Select(file => file.Path)));
		}
	}
}
