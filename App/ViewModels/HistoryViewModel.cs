using System.Collections.ObjectModel;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Loaf.Bridge;
using Loaf.Services;

namespace Loaf.ViewModels;

/// <summary>One submitted change in the history list.</summary>
public sealed partial class ChangeItem(ChangeDto change) : ObservableObject
{
	public ChangeDto Change { get; private set; } = change;
	public ulong Number { get; } = change.Change;
	public string NumberText { get; } = $"@{change.Change}";
	public string User { get; } = change.User;
	public string Initials { get; } = Fmt.Initials(change.User);
	public IBrush Avatar { get; } = Fmt.Avatar(change.User);

	[ObservableProperty]
	public partial string Summary { get; set; } = Fmt.FirstLine(change.Description) is { Length: > 0 } line ? line : "(no description)";

	public string When { get; } = Fmt.Relative(change.Time);
	public string WhenFull { get; } = Fmt.Full(change.Time);
	public string Search { get; private set; } = $"{change.Change} {change.User} {change.Workspace} {change.Description}".ToLowerInvariant();

	public void UpdateDescription(string description)
	{
		Change = Change with { Description = description };
		Summary = Fmt.FirstLine(description) is { Length: > 0 } line ? line : "(no description)";
		Search = $"{Change.Change} {Change.User} {Change.Workspace} {description}".ToLowerInvariant();
	}

	/// <summary>In one file's history, what the change made of it; otherwise null.</summary>
	public FileRecordDto? File { get; } = change.File;

	/// <summary>In one file's history, the name it had then, when it has been renamed since.</summary>
	public string OldName { get; init; } = "";

	public bool HasOldName => OldName.Length > 0;

	/// <summary>False for a change that is on the server but that this workspace hasn't synced, which the list greys.</summary>
	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(IsAway), nameof(Tip))]
	public partial bool IsHere { get; set; } = change.Here;

	public bool IsAway => !IsHere;

	public string? Tip => IsAway ? "You don't have this change yet. Get latest brings it in." : null;
}

/// <summary>A file a change touched.</summary>
public sealed class ChangeFileItem(FileRecordDto file)
{
	public FileRecordDto File { get; } = file;
	public string Path { get; } = file.Path;
	public string FileName { get; } = Fmt.FileName(file.Path);
	public string Folder { get; } = Fmt.Folder(file.Path);
	public string Kind { get; } = Fmt.ActionKind(file.Action);
	public string Label { get; } = Fmt.ActionLabel(file.Action);
	public string Detail { get; } = file.Action is "delete" or "movedelete" ? "" : $"{file.Type?.Name ?? "Text"} · {Fmt.Bytes(file.Size)}";
}

/// <summary>
/// The History tab: the changes of the stream, or of one file or folder in it, newest first, and the one selected with
/// its files and diffs. It lists what the server has, so changes the workspace hasn't synced yet are there too, greyed.
/// </summary>
public sealed partial class HistoryViewModel(WorkspaceViewModel workspace) : ViewModelBase
{
	/// <summary>The changes read first, which fill the list, and the most it holds, read after them.</summary>
	private const int kFirstChanges = 80;
	private const int kMaxChanges = 1000;

	/// <summary>How many changes are checked for being here in one request, so a click between two needn't wait long.</summary>
	private const int kCheckAtOnce = 8;

	/// <summary>The files and folders whose lists are kept, to show at once when they are clicked again.</summary>
	private const int kMaxKept = 100;

	/// <summary>The changes whose files are kept. A submitted change never changes.</summary>
	private const int kMaxDescribed = 500;

	/// <summary>How long what was shown before stays while something new is read, so quick answers don't flicker.</summary>
	private static readonly TimeSpan sPatience = TimeSpan.FromMilliseconds(120);

	/// <summary>Clicking the same thing again within this long doesn't read it again.</summary>
	private static readonly TimeSpan sFresh = TimeSpan.FromSeconds(2);

	private readonly Dictionary<string, List<ChangeItem>> mKept = new(StringComparer.OrdinalIgnoreCase);
	private readonly Dictionary<ulong, List<ChangeFileItem>> mDescribed = [];
	private List<ChangeItem> mAll = [];
	private CancellationTokenSource mLoad = new();
	private CancellationTokenSource mDescribe = new();
	private DateTime mLoadedAt = DateTime.MinValue;
	private bool mbLoading;
	private bool mbArranging;
	private bool mbOpenNewest;

	public WorkspaceViewModel Workspace { get; } = workspace;

	/// <summary>Choice shown when the user filter includes every author.</summary>
	public const string AllUsers = "All users";

	[ObservableProperty]
	public partial IReadOnlyList<ChangeItem> Changes { get; set; } = [];

	[ObservableProperty]
	public partial IReadOnlyList<string> Users { get; set; } = [AllUsers];

	[ObservableProperty]
	public partial string SelectedUser { get; set; } = AllUsers;

	[ObservableProperty]
	public partial string Filter { get; set; } = "";

	/// <summary>The file or folder whose history is shown, or empty for the whole stream's.</summary>
	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(HasPathFilter), nameof(Heading), nameof(SyncButtonText), nameof(IsFileHistory))]
	public partial string PathFilter { get; set; } = "";

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(Heading), nameof(SyncButtonText), nameof(IsFileHistory))]
	public partial bool IsFolder { get; set; } = true;

	public bool HasPathFilter => PathFilter.Length > 0;
	public bool IsFileHistory => HasPathFilter && !IsFolder;
	public string Heading => HasPathFilter ? $"History of {Fmt.FileName(PathFilter)}{(IsFolder ? "/" : "")}" : "History";
	public string SyncButtonText => !HasPathFilter ? "Sync to this change" : IsFolder ? "Sync folder to this" : "Sync file to this";

	[ObservableProperty]
	public partial bool HasMore { get; set; }

	[ObservableProperty]
	public partial bool IsLoadingMore { get; set; }

	public ObservableCollection<object> SelectedChanges { get; } = [];

	public bool CanDiffTwoRevisions => IsFileHistory && SelectedChanges.OfType<ChangeItem>().Count() == 2;

	/// <summary>How many of the changes listed the workspace doesn't have yet, said beside the heading.</summary>
	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(HasAway))]
	public partial string AwayText { get; set; } = "";

	public bool HasAway => AwayText.Length > 0;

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
	public partial ChangeItem? Selected { get; set; }

	public bool HasDetail => Selected is not null;

	[ObservableProperty]
	public partial IReadOnlyList<ChangeFileItem> DetailFiles { get; set; } = [];

	[ObservableProperty]
	public partial ChangeFileItem? SelectedFile { get; set; }

	[ObservableProperty]
	public partial string DetailWhen { get; set; } = "";

	[ObservableProperty]
	public partial string DetailDescription { get; set; } = "";

	/// <summary>Marked when something changed while the tab was hidden, so it reloads when shown.</summary>
	public bool IsStale { get; set; }

	/// <summary>True when showing the tab should read the list, and nothing is reading it already.</summary>
	public bool NeedsLoad => (!IsLoaded || IsStale) && !mbLoading;

	/// <summary>The whole stream's changes as last read, whatever the list shows now.</summary>
	public IReadOnlyList<ChangeItem> StreamChanges => HasPathFilter ? mKept.GetValueOrDefault("", []) : mAll;

	private string Key => HasPathFilter && IsFolder ? PathFilter + "/" : PathFilter;

	/// <summary>Shows the changes to one file, or to anything under one folder, on the History tab.</summary>
	/// <param name="open_newest">Also opens what the newest change did to the file in the panel.</param>
	public void ShowPath(string path, bool folder, bool open_newest = false)
	{
		path = path.TrimEnd('/');
		folder |= path.Length == 0;
		mbOpenNewest = open_newest;

		if (path != PathFilter || folder != IsFolder)
		{
			Keep();
			IsFolder = folder;
			PathFilter = path;
			Note = "";

			// Words typed to search another list would hide this one's changes.
			mbArranging = true;
			Filter = "";
			mbArranging = false;

			IsLoaded = mKept.TryGetValue(Key, out var kept);

			if (kept is not null)
			{
				mAll = kept;
				Arrange();
			}

			_ = LoadAsync(quiet: kept is not null);
		}
		else if (!mbLoading && (IsStale || DateTime.UtcNow - mLoadedAt > sFresh))
		{
			_ = LoadAsync(quiet: IsLoaded);
		}
		else if (open_newest && !mbLoading)
		{
			OpenNewest();
		}

		Workspace.Tab = "history";
	}

	/// <summary>Gives up on what is being read.</summary>
	public void Close()
	{
		mLoad.Cancel();
		mDescribe.Cancel();
	}

	/// <summary>Shows the whole stream's changes with one of them selected.</summary>
	public void ShowChange(ulong number)
	{
		ShowPath("", folder: true);
		Selected = Changes.FirstOrDefault(change => change.Number == number) ?? Selected;
	}

	/// <summary>Jumps to any submitted changelist number, fetching it from the server if it isn't loaded yet.</summary>
	public async Task JumpToChangeAsync(ulong number)
	{
		Workspace.Tab = "history";
		var existing = mAll.FirstOrDefault(c => c.Number == number);
		if (existing is not null)
		{
			Filter = "";
			SelectedUser = AllUsers;
			Selected = existing;
			return;
		}

		var described = await Workspace.Look<DescribeDto>("history", "ws.describe", new { change = number });
		if (described.Change is null)
		{
			throw new CoreException("ws.describe", $"Changelist @{number} was not found.", "NotFound", [], []);
		}

		PathFilter = "";
		IsFolder = true;
		Filter = "";
		SelectedUser = AllUsers;
		var item = new ChangeItem(described.Change);
		mAll = [.. mAll.Append(item).OrderByDescending(c => c.Number)];
		mDescribed[number] = [.. (described.Files ?? []).Select(f => new ChangeFileItem(f))];
		IsLoaded = true;
		Arrange();
		Selected = Changes.FirstOrDefault(c => c.Number == number) ?? item;
	}

	private void Keep()
	{
		if (!IsLoaded)
		{
			return;
		}

		if (mKept.Count >= kMaxKept)
		{
			var stream = mKept.GetValueOrDefault("");
			mKept.Clear();

			if (stream is not null)
			{
				mKept[""] = stream;
			}
		}

		mKept[Key] = mAll;
	}

	/// <summary>Reads the list. Asking again gives up on what was being read before, so the last click wins.</summary>
	public async Task LoadAsync(bool quiet = false)
	{
		mLoad.Cancel();
		var load = mLoad = new CancellationTokenSource();
		var cancel = load.Token;
		var (path, folder) = (PathFilter, IsFolder);
		mbLoading = true;
		IsStale = false;
		IsLoading = !quiet;

		if (!quiet && !IsLoaded)
		{
			_ = ClearIfSlowAsync(cancel);
		}

		try
		{
			var first = await Workspace.Look<LogDto>("history", "ws.log", new { path, folder, max = kFirstChanges }, cancel);

			if (cancel.IsCancellationRequested)
			{
				return;
			}

			var changes = first.Changes ?? [];
			HasMore = first.More;
			Take(changes, path);
			IsLoaded = true;
			IsLoading = false;
			mLoadedAt = DateTime.UtcNow;
			Arrange();

			if (mbOpenNewest)
			{
				mbOpenNewest = false;
				OpenNewest();
			}

			if (first.More && changes[^1].Change > 1)
			{
				var rest = await Workspace.Look<LogDto>("history", "ws.log",
					new { path, folder, max = kMaxChanges - changes.Count, upTo = changes[^1].Change - 1 }, cancel);

				if (cancel.IsCancellationRequested)
				{
					return;
				}

				HasMore = rest.More;
				changes = [.. changes, .. rest.Changes ?? []];
				Take(changes, path);
				Arrange();
			}

			if (path.Length == 0)
			{
				Workspace.NoteNewest(changes.FirstOrDefault()?.Change ?? 0);
			}

			await CheckHereAsync(changes, path, cancel);
		}
		catch (OperationCanceledException)
		{
			// Something else was asked for since.
		}
		catch (CoreException exception)
		{
			if (!cancel.IsCancellationRequested)
			{
				mbOpenNewest = false;
				mAll = IsLoaded ? mAll : [];
				Arrange();
				Note = mAll.Count == 0 ? $"Couldn't read the history. {exception.Message}" : "";
			}
		}
		finally
		{
			if (ReferenceEquals(mLoad, load))
			{
				mbLoading = false;
				IsLoading = false;
			}
		}
	}

	/// <summary>Empties the list when its new changes take long enough that the old ones would mislead.</summary>
	private async Task ClearIfSlowAsync(CancellationToken cancel)
	{
		await Task.Delay(sPatience);

		if (!cancel.IsCancellationRequested && !IsLoaded)
		{
			mAll = [];
			Arrange();
		}
	}

	/// <summary>Takes a list as read, keeping the items there already, so a refresh leaves the selection and the scroll
	/// position alone.</summary>
	private void Take(List<ChangeDto> changes, string path)
	{
		var known = IsLoaded ? mAll.ToDictionary(item => item.Number) : [];
		mAll = [.. changes.Select(change =>
		{
			if (known.TryGetValue(change.Change, out var item))
			{
				// One that takes a closer look says what it said until that is done.
				item.IsHere = change.Unsure ? item.IsHere : change.Here;
				return item;
			}

			var old = change.File is { } file && !string.Equals(file.Path, path, StringComparison.OrdinalIgnoreCase);
			return new ChangeItem(change) { OldName = old ? Fmt.FileName(change.File!.Path) is var name && name == Fmt.FileName(path) ? change.File.Path : name : "" };
		})];
	}

	/// <summary>Finds out which of the changes that need a closer look the workspace has.</summary>
	private async Task CheckHereAsync(List<ChangeDto> changes, string path, CancellationToken cancel)
	{
		foreach (var part in changes.Where(change => change.Unsure).Select(change => change.Change).Chunk(kCheckAtOnce))
		{
			var here = (await Workspace.Look<HereDto>("history", "ws.have", new { path, changes = part }, cancel)).Here ?? [];

			if (cancel.IsCancellationRequested)
			{
				return;
			}

			foreach (var item in mAll.Where(item => part.Contains(item.Number)))
			{
				item.IsHere = here.Contains(item.Number);
			}

			CountAway();
		}
	}

	private void CountAway()
	{
		var away = mAll.Count(item => item.IsAway);
		AwayText = away == 0 ? "" : $"{away}{(away >= kMaxChanges ? "+" : "")} you don't have yet";

		if (Selected is { } selected)
		{
			ShowWhen(selected);
		}
	}

	partial void OnSelectedUserChanged(string value)
	{
		if (!mbArranging)
		{
			Arrange();
		}
	}

	partial void OnFilterChanged(string value)
	{
		if (!mbArranging)
		{
			Arrange();
		}
	}

	/// <summary>Puts what the words typed and the chosen user leave of the list on screen, with the change that was selected still so.</summary>
	private void Arrange()
	{
		var users = new List<string> { AllUsers };
		users.AddRange(mAll.Select(item => item.User)
			.Where(user => !string.IsNullOrWhiteSpace(user))
			.Distinct(StringComparer.OrdinalIgnoreCase)
			.OrderBy(user => user, StringComparer.OrdinalIgnoreCase));

		var words = Filter.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(word => word.TrimStart('#', '@')).ToArray();
		var byUser = SelectedUser is { Length: > 0 } selectedUser && !string.Equals(selectedUser, AllUsers, StringComparison.OrdinalIgnoreCase)
			? selectedUser
			: null;

		List<ChangeItem> shown = [.. mAll.Where(change =>
			(byUser is null || string.Equals(change.User, byUser, StringComparison.OrdinalIgnoreCase))
			&& (words.Length == 0 || words.All(change.Search.Contains)))];
		var before = Selected;
		var selected = shown.FirstOrDefault(change => change.Number == before?.Number) ?? shown.FirstOrDefault();

		// A list given new items drops its selection, which isn't someone picking a change.
		mbArranging = true;

		if (!users.SequenceEqual(Users))
		{
			var keepUser = SelectedUser;
			Users = users;
			SelectedUser = users.FirstOrDefault(user => string.Equals(user, keepUser, StringComparison.OrdinalIgnoreCase)) ?? AllUsers;
		}

		if (!shown.SequenceEqual(Changes))
		{
			Changes = shown;
		}

		Selected = selected;
		mbArranging = false;
		CountAway();
		Note = shown.Count > 0 || !IsLoaded ? ""
			: byUser is not null && words.Length > 0 && mAll.Count > 0 ? $"No change by {byUser} matches “{Filter.Trim()}”."
			: byUser is not null && mAll.Count > 0 ? $"No change by {byUser} here."
			: words.Length > 0 && mAll.Count > 0 ? $"No change here matches “{Filter.Trim()}”."
			: !HasPathFilter ? "Nothing has been submitted to this stream yet."
			: IsFolder ? "Nothing in this folder has been submitted yet."
			: "This file hasn't been submitted yet, so it has no history.";

		if (!ReferenceEquals(before, selected))
		{
			_ = DescribeAsync(selected);
		}
	}

	partial void OnSelectedChanged(ChangeItem? value)
	{
		if (mbArranging)
		{
			return;
		}

		_ = DescribeAsync(value);

		// In one file's history a change says what it did to that file.
		if (value?.File is { } file)
		{
			Workspace.InspectRevision(file, reveal: false);
		}
	}

	private void OpenNewest()
	{
		if (Changes.FirstOrDefault()?.File is { } file)
		{
			Workspace.InspectRevision(file, reveal: false);
		}
	}

	private void ShowWhen(ChangeItem item) =>
		DetailWhen = $"{item.WhenFull} · {item.Change.Workspace}{(item.IsAway ? " · not in your workspace yet" : "")}";

	private async Task DescribeAsync(ChangeItem? item)
	{
		mDescribe.Cancel();
		var describe = mDescribe = new CancellationTokenSource();
		var cancel = describe.Token;

		if (item is null)
		{
			DetailFiles = [];
			return;
		}

		// What the list knows about it shows at once; the files follow.
		ShowWhen(item);
		DetailDescription = item.Change.Description.Trim() is { Length: > 0 } text ? text : "(no description)";

		if (!mDescribed.TryGetValue(item.Number, out var files))
		{
			var reading = Workspace.Look<DescribeDto>("history", "ws.describe", new { change = item.Number }, cancel);

			try
			{
				if (await Task.WhenAny(reading, Task.Delay(sPatience, cancel)) != reading && !cancel.IsCancellationRequested)
				{
					DetailFiles = [];
				}

				files = [.. ((await reading).Files ?? []).Select(file => new ChangeFileItem(file))];
			}
			catch (OperationCanceledException)
			{
				return;
			}
			catch (CoreException exception)
			{
				if (!cancel.IsCancellationRequested)
				{
					DetailFiles = [];
					Workspace.Main.Toast("error", $"Couldn't describe @{item.Number}", exception.Message);
				}

				return;
			}

			if (mDescribed.Count >= kMaxDescribed)
			{
				mDescribed.Clear();
			}

			mDescribed[item.Number] = files;
		}

		if (cancel.IsCancellationRequested)
		{
			return;
		}

		// The files the list is about come before the change's others.
		DetailFiles = HasPathFilter ? [.. files.OrderByDescending(IsAsked)] : files;
		mbArranging = true;
		SelectedFile = item.File is { } asked ? DetailFiles.FirstOrDefault(file => file.Path == asked.Path) : null;
		mbArranging = false;
	}

	private bool IsAsked(ChangeFileItem file) => IsFolder
		? file.Path.StartsWith(PathFilter + "/", StringComparison.OrdinalIgnoreCase)
		: string.Equals(file.Path, PathFilter, StringComparison.OrdinalIgnoreCase);

	partial void OnSelectedFileChanged(ChangeFileItem? value)
	{
		if (value is not null && !mbArranging)
		{
			Workspace.InspectRevision(value.File);
		}
	}

	[RelayCommand]
	private void ClearPathFilter() => ShowPath("", folder: true);

	[RelayCommand]
	private Task Refresh() => LoadAsync();

	[RelayCommand]
	private void GoToChange() => Workspace.Main.ShowDialog(new GoToChangeDialogViewModel(Workspace.Main, Workspace));

	[RelayCommand]
	private async Task LoadMore()
	{
		if (IsLoadingMore || !HasMore || mAll.Count == 0)
		{
			return;
		}

		var oldest = mAll[^1].Number;
		if (oldest <= 1)
		{
			HasMore = false;
			return;
		}

		IsLoadingMore = true;
		try
		{
			var next = await Workspace.Look<LogDto>("history", "ws.log",
				new { path = PathFilter, folder = IsFolder, max = 250, upTo = oldest - 1 });
			HasMore = next.More;
			var combined = mAll.Select(c => c.Change).Concat(next.Changes ?? []).ToList();
			Take(combined, PathFilter);
			Arrange();
		}
		catch (CoreException ex)
		{
			Workspace.Main.Toast("error", "Couldn't load older changes", ex.Message);
		}
		finally
		{
			IsLoadingMore = false;
		}
	}

	[RelayCommand]
	private async Task SyncToSelected()
	{
		if (Selected is not { } change)
		{
			return;
		}

		var scope = HasPathFilter ? new[] { IsFolder ? PathFilter + "/..." : PathFilter } : null;
		await Workspace.RunSyncAsync(change.Number, force: false, scope);
	}

	[RelayCommand]
	private async Task SyncWorkspaceToSelected()
	{
		if (Selected is { } change)
		{
			await Workspace.RunSyncAsync(change.Number, force: false);
		}
	}

	[RelayCommand]
	private void RollbackSelected()
	{
		if (Selected is { } change)
		{
			var scope = HasPathFilter ? new[] { IsFolder ? PathFilter + "/..." : PathFilter } : null;
			Workspace.Main.ShowDialog(new RollbackDialogViewModel(Workspace.Main, Workspace, change.Number, scope));
		}
	}

	[RelayCommand]
	private void EditSelectedDescription()
	{
		if (Selected is not { } item)
		{
			return;
		}

		Workspace.Main.ShowDialog(new PromptDialogViewModel(Workspace.Main,
			$"Edit description of @{item.Number}", "Description", item.Change.Description, "Save",
			async description =>
			{
				var updated = await Workspace.Call<ChangeDto>("ws.change.editSubmitted", new { change = item.Number, description });
				item.UpdateDescription(updated.Description);
				DetailDescription = updated.Description.Trim() is { Length: > 0 } text ? text : "(no description)";
				Workspace.Main.Toast("success", $"Updated description of @{item.Number}");
			}, multiline: true));
	}

	[RelayCommand]
	private Task DiffTwoRevisions()
	{
		var pair = SelectedChanges.OfType<ChangeItem>().OrderBy(c => c.Number).ToList();
		if (pair.Count != 2)
		{
			return Task.CompletedTask;
		}

		var olderPath = pair[0].File?.Path ?? PathFilter;
		var newerPath = pair[1].File?.Path ?? PathFilter;
		return Workspace.OpenDiffAsync(() => Workspace.Versions.CompareTwoRevisionsAsync(olderPath, pair[0].Number, newerPath, pair[1].Number));
	}

	[RelayCommand]
	private async Task CopyNumber()
	{
		if (Selected is { } change && Workspace.Main.Host is { } host)
		{
			await host.CopyAsync($"@{change.Number}");
		}
	}

	[RelayCommand]
	private async Task CopyDescription()
	{
		if (Selected is { } change && Workspace.Main.Host is { } host)
		{
			await host.CopyAsync(change.Change.Description);
		}
	}

	[RelayCommand]
	private Task CompareSelectedFile() => SelectedFile is { } item
		? Workspace.OpenDiffAsync(() => Workspace.Versions.CompareRevisionAsync(item.File))
		: Task.CompletedTask;

	[RelayCommand]
	private Task CompareSelectedFileWithWorkspace() => SelectedFile is { } item
		? Workspace.OpenDiffAsync(() => Workspace.Versions.CompareRevisionWithWorkspaceAsync(item.File))
		: Task.CompletedTask;

	[RelayCommand]
	private Task GetSelectedFileRevision() => SelectedFile is { } item
		? Workspace.RunSyncAsync(item.File.Change, force: false, [item.Path])
		: Task.CompletedTask;

	[RelayCommand]
	private Task GetSelectedFilePreviousRevision() => SelectedFile is { File.Change: > 1 } item
		? Workspace.RunSyncAsync(item.File.Change - 1, force: false, [item.File.MoveSource.Length > 0 ? item.File.MoveSource : item.Path])
		: Task.CompletedTask;

	[RelayCommand]
	private void RollbackSelectedFile()
	{
		if (SelectedFile is { } item)
		{
			Workspace.Main.ShowDialog(new RollbackDialogViewModel(Workspace.Main, Workspace, item.File.Change, [item.Path]));
		}
	}

	[RelayCommand]
	private void ShowSelectedFileHistory()
	{
		if (SelectedFile is { } item)
		{
			ShowPath(item.Path, folder: false, open_newest: true);
		}
	}

	[RelayCommand]
	private void AnnotateSelectedFile()
	{
		if (SelectedFile is { } item)
		{
			Workspace.InspectAnnotate(item.Path, item.File.Change);
		}
	}

	[RelayCommand]
	private Task SaveSelectedFileAs() => SelectedFile is { } item
		? Workspace.SaveRevisionAsAsync(item.Path, item.File.Change)
		: Task.CompletedTask;

	[RelayCommand]
	private async Task CopySelectedFileDepotPath()
	{
		if (SelectedFile is { } item && Workspace.Main.Host is { } host)
		{
			await host.CopyAsync($"{Workspace.Stream}/{item.Path}@{item.File.Change}");
		}
	}
}
