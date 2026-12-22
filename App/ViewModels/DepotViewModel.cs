using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Loaf.Bridge;
using Loaf.Services;

namespace Loaf.ViewModels;

/// <summary>
/// The Depot tree: the stream as the server has it at head, as P4V's depot view shows it. Each file says whether this
/// workspace has it and at which change, and who else has it opened or locked.
/// </summary>
public sealed partial class DepotViewModel(WorkspaceViewModel workspace) : ViewModelBase
{
	private const int kMaxFilteredRows = 5000;

	private sealed class Folder(string name, string path)
	{
		public string Name { get; } = name;
		public string Path { get; } = path;
		public SortedDictionary<string, Folder> Folders { get; } = new(StringComparer.OrdinalIgnoreCase);
		public List<DepotFile> Files { get; } = [];
		public int Behind { get; set; }
		public int Missing { get; set; }
	}

	private sealed record DepotFile(DepotFileDto Dto, string Name, string Owner, bool LockedByOther, bool OpenedHere)
	{
		public bool IsDeleted => Dto.Action is "delete" or "movedelete";
		public bool IsBehind => !IsDeleted && Dto.Have > 0 && Dto.Have < Dto.Change;
		public bool IsMissing => !IsDeleted && Dto.Have == 0;
	}

	private readonly HashSet<string> mExpanded = new(StringComparer.OrdinalIgnoreCase) { "" };
	private Folder mRoot = new("", "");
	private List<DepotFile> mAll = [];

	public WorkspaceViewModel Workspace { get; } = workspace;

	[ObservableProperty]
	public partial IReadOnlyList<TreeRow> Rows { get; set; } = [];

	public ObservableCollection<object> SelectedRows { get; } = [];
	public ObservableCollection<string> Streams { get; } = [];

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(IsWorkspaceStream))]
	public partial string SelectedStream { get; set; } = "";

	public bool IsWorkspaceStream => string.IsNullOrEmpty(SelectedStream) ||
		string.Equals(SelectedStream, Workspace.Stream, StringComparison.OrdinalIgnoreCase);

	[ObservableProperty]
	public partial string Filter { get; set; } = "";

	[ObservableProperty]
	public partial bool BehindOnly { get; set; }

	[ObservableProperty]
	public partial bool ShowDeleted { get; set; }

	partial void OnShowDeletedChanged(bool value)
	{
		if (IsLoaded)
		{
			_ = LoadAsync(quiet: false);
		}
	}

	partial void OnSelectedStreamChanged(string value)
	{
		if (IsLoaded && !string.IsNullOrWhiteSpace(value))
		{
			_ = LoadAsync(quiet: false);
		}
	}

	[ObservableProperty]
	public partial bool IsLoaded { get; set; }

	[ObservableProperty]
	public partial bool IsLoading { get; set; }

	[ObservableProperty]
	public partial string Summary { get; set; } = "";

	/// <summary>The server listed no files at all while the workspace has some: almost always a permission it took away.</summary>
	[ObservableProperty]
	public partial bool IsHiddenByServer { get; set; }

	public bool IsStale { get; set; }

	/// <summary>True while the tree changes its own selection, on a refresh or a reveal, which isn't someone picking a
	/// file to look at.</summary>
	public bool IsSelecting { get; private set; }

	public async Task LoadAsync(bool quiet = false)
	{
		IsLoading = !quiet;
		IsStale = false;

		if (string.IsNullOrEmpty(SelectedStream))
		{
			SelectedStream = Workspace.Stream;
		}

		try
		{
			await Workspace.QuietOrLoudAsync(quiet, "Listing the depot", async () =>
			{
				var streamArg = IsWorkspaceStream ? "" : SelectedStream;
				var listing = Workspace.Look<DepotListingDto>("depot", "ws.depot", new { includeDeleted = ShowDeleted, stream = streamArg });
				var opened = Workspace.Look<OpenedListDto>("depot", "ws.opened", new { all = true });
				await Task.WhenAll(listing, opened);

				if (IsWorkspaceStream)
				{
					Workspace.Files.ApplyOpened(opened.Result);
				}

				_ = LoadStreamsListAsync();

				var (root, files) = await Task.Run(() => Build(listing.Result, IsWorkspaceStream ? opened.Result : new OpenedListDto(), Workspace.Name));
				mRoot = root;
				mAll = files;
				var behind = files.Count(file => file.IsBehind);
				var missing = files.Count(file => file.IsMissing);
				var deleted = files.Count(file => file.IsDeleted);
				Summary = $"{files.Count:N0} files at @{listing.Result.Change}" +
					(behind > 0 ? $" · {behind:N0} behind" : "") +
					(missing > 0 ? $" · {missing:N0} not here" : "") +
					(deleted > 0 ? $" · {deleted:N0} deleted" : "");
				IsHiddenByServer = IsWorkspaceStream && files.Count == 0 && listing.Result.Had > 0;
				IsLoaded = true;
				Rebuild();

				if (mPendingReveal is { } path)
				{
					mPendingReveal = null;
					Reveal(path);
				}
			}, "Couldn't list the depot");
		}
		finally
		{
			IsLoading = false;
		}
	}

	private async Task LoadStreamsListAsync()
	{
		try
		{
			var list = await Workspace.Main.Core.Call<StreamListDto>(Sessions.Server(Workspace.Server), "server.streams", new { includeClosed = false });
			var roots = (list.Streams ?? []).Select(s => s.Root).ToList();
			if (!roots.Contains(Workspace.Stream, StringComparer.OrdinalIgnoreCase) && Workspace.Stream.Length > 0)
			{
				roots.Insert(0, Workspace.Stream);
			}

			if (!Streams.SequenceEqual(roots))
			{
				Streams.Clear();
				foreach (var r in roots) Streams.Add(r);
			}
		}
		catch (CoreException)
		{
			if (Streams.Count == 0 && Workspace.Stream.Length > 0)
			{
				Streams.Add(Workspace.Stream);
			}
		}
	}

	private static (Folder, List<DepotFile>) Build(DepotListingDto listing, OpenedListDto opened, string workspace_name)
	{
		var openedByPath = (opened.Files ?? [])
			.GroupBy(record => record.Path, StringComparer.OrdinalIgnoreCase)
			.ToDictionary(group => group.Key, group => group.ToList(), StringComparer.OrdinalIgnoreCase);
		var root = new Folder("", "");
		var files = new List<DepotFile>();

		foreach (var dto in listing.Files ?? [])
		{
			openedByPath.TryGetValue(dto.Path, out var records);
			var others = records?.Where(record => record.Workspace != workspace_name).ToList() ?? [];
			var owner = others.Count switch
			{
				0 => "",
				1 => others[0].User,
				_ => $"{others[0].User} +{others.Count - 1}",
			};
			var file = new DepotFile(dto, Fmt.FileName(dto.Path), owner,
				others.Any(record => record.Locked),
				records?.Any(record => record.Workspace == workspace_name) == true);
			files.Add(file);

			var folder = root;
			var parts = dto.Path.Split('/');

			for (var index = 0; index < parts.Length - 1; index++)
			{
				if (!folder.Folders.TryGetValue(parts[index], out var next))
				{
					next = new Folder(parts[index], string.Join('/', parts, 0, index + 1));
					folder.Folders[parts[index]] = next;
				}

				folder = next;
				folder.Behind += file.IsBehind ? 1 : 0;
				folder.Missing += file.IsMissing ? 1 : 0;
			}

			folder.Files.Add(file);
		}

		return (root, files);
	}

	partial void OnFilterChanged(string value) => Rebuild();

	partial void OnBehindOnlyChanged(bool value) => Rebuild();

	private bool Shown(DepotFile file) => !BehindOnly || file.IsBehind || file.IsMissing;

	private void Rebuild()
	{
		var selected = SelectedRows.OfType<TreeRow>().Select(row => row.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
		var rows = new List<TreeRow>();
		var words = Filter.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);

		if (words.Length > 0)
		{
			foreach (var file in mAll)
			{
				if (Shown(file) && words.All(word => file.Dto.Path.Contains(word, StringComparison.OrdinalIgnoreCase)))
				{
					rows.Add(MakeFileRow(file, 0, file.Dto.Path));

					if (rows.Count >= kMaxFilteredRows)
					{
						break;
					}
				}
			}
		}
		else
		{
			AddFolder(rows, mRoot, 0);
		}

		var was_selecting = IsSelecting;
		IsSelecting = true;

		try
		{
			Rows = rows;
			SelectedRows.Clear();

			foreach (var row in rows.Where(row => selected.Contains(row.Path)))
			{
				SelectedRows.Add(row);
			}
		}
		finally
		{
			IsSelecting = was_selecting;
		}
	}

	private void AddFolder(List<TreeRow> rows, Folder folder, int depth)
	{
		foreach (var child in folder.Folders.Values)
		{
			if (BehindOnly && child.Behind + child.Missing == 0)
			{
				continue;
			}

			var expanded = mExpanded.Contains(child.Path);
			rows.Add(new TreeRow
			{
				Name = child.Name,
				Path = child.Path,
				Depth = depth,
				IsFolder = true,
				IsExpanded = expanded,
				Kind = child.Behind > 0 ? "hijacked" : "",
				Detail = child.Behind > 0 ? $"{child.Behind} behind" : child.Missing > 0 ? $"{child.Missing} not here" : "",
			});

			if (expanded)
			{
				AddFolder(rows, child, depth + 1);
			}
		}

		foreach (var file in folder.Files.OrderBy(file => file.Name, StringComparer.OrdinalIgnoreCase))
		{
			if (Shown(file))
			{
				rows.Add(MakeFileRow(file, depth, file.Name));
			}
		}
	}

	private static TreeRow MakeFileRow(DepotFile file, int depth, string name) => new()
	{
		Name = name,
		Path = file.Dto.Path,
		Depth = depth,
		Kind = file.IsDeleted ? "delete" : file.IsBehind ? "hijacked" : file.IsMissing ? "missing" : file.OpenedHere ? "edit" : "",
		Label = file.IsDeleted ? "DELETED" : file.IsBehind ? "BEHIND" : file.IsMissing ? "NOT HERE" : "",
		Detail = file.IsDeleted ? $"deleted at @{file.Dto.Change}"
			: file.IsBehind ? $"@{file.Dto.Have} → @{file.Dto.Change}"
			: $"@{file.Dto.Change} · {Fmt.Bytes(file.Dto.Size)}",
		IsLocked = file.LockedByOther,
		Owner = file.Owner,
		Size = file.Dto.Size,
		Change = file.Dto.Change,
		IsDeleted = file.IsDeleted,
	};

	public void SetExpanded(TreeRow row, bool expand)
	{
		if (!row.IsFolder) return;
		if (expand ? mExpanded.Add(row.Path) : mExpanded.Remove(row.Path))
		{
			Rebuild();
		}
	}

	public TreeRow? SelectParentOf(TreeRow row)
	{
		var slash = row.Path.LastIndexOf('/');
		if (slash <= 0) return null;
		var parentPath = row.Path[..slash];
		var parent = Rows.FirstOrDefault(r => r.IsFolder && string.Equals(r.Path, parentPath, StringComparison.OrdinalIgnoreCase));
		if (parent is not null)
		{
			IsSelecting = true;
			try
			{
				SelectedRows.Clear();
				SelectedRows.Add(parent);
			}
			finally
			{
				IsSelecting = false;
			}
			Revealed?.Invoke(parent);
		}
		return parent;
	}

	private string? mPendingReveal;

	/// <summary>Raised when Reveal selected a row, so the view scrolls to it.</summary>
	public event Action<TreeRow>? Revealed;

	/// <summary>Selects one file in the tree, opening the folders above it, and scrolls to it. A filter the user typed
	/// stays; a tree that hasn't loaded yet does this when it has.</summary>
	public TreeRow? Reveal(string path)
	{
		if (!IsLoaded)
		{
			mPendingReveal = path;
			return null;
		}

		if (Filter.Trim().Length == 0)
		{
			var parts = path.Split('/');

			for (var index = 1; index < parts.Length; index++)
			{
				mExpanded.Add(string.Join('/', parts, 0, index));
			}
		}

		TreeRow? found;
		IsSelecting = true;

		try
		{
			SelectedRows.Clear();
			Rebuild();
			found = Rows.FirstOrDefault(row => !row.IsFolder && string.Equals(row.Path, path, StringComparison.OrdinalIgnoreCase));

			if (found is not null)
			{
				SelectedRows.Add(found);
			}
		}
		finally
		{
			IsSelecting = false;
		}

		if (found is not null)
		{
			Revealed?.Invoke(found);
		}

		return found;
	}

	[RelayCommand]
	private void Toggle(TreeRow row)
	{
		if (!row.IsFolder)
		{
			return;
		}

		if (!mExpanded.Remove(row.Path))
		{
			mExpanded.Add(row.Path);
		}

		Rebuild();
	}

	[RelayCommand]
	private void CollapseAll()
	{
		mExpanded.Clear();
		Rebuild();
	}

	[RelayCommand]
	private void ExpandBehind()
	{
		foreach (var file in mAll.Where(file => file.IsBehind || file.IsMissing))
		{
			var parts = file.Dto.Path.Split('/');

			for (var index = 1; index < parts.Length; index++)
			{
				mExpanded.Add(string.Join('/', parts, 0, index));
			}
		}

		Rebuild();
	}

	private string[] SelectedPaths() =>
		[.. SelectedRows.OfType<TreeRow>().Select(row => row.IsFolder ? row.Path + "/..." : row.Path)];

	[RelayCommand]
	private Task GetLatest()
	{
		var paths = SelectedPaths();
		return Workspace.RunSyncAsync(null, force: false, paths.Length > 0 ? paths : null);
	}

	[RelayCommand]
	private void GetRevision()
	{
		var paths = SelectedPaths();
		Workspace.ShowSyncDialog(paths.Length > 0 ? paths : null);
	}

	[RelayCommand]
	private void RemoveFromWorkspace()
	{
		var paths = SelectedPaths();
		if (paths.Length == 0) return;

		Workspace.Main.ShowDialog(new ConfirmDialogViewModel(Workspace.Main,
			"Remove from workspace?",
			$"Remove {WorkspaceViewModel.NameFiles("selection", paths)} from disk (#none)?",
			"Remove", danger: true,
			() => Workspace.RunSyncAsync(null, force: false, paths, none: true)));
	}

	[RelayCommand]
	private void Checkout()
	{
		var paths = SelectedPaths();

		if (paths.Length > 0)
		{
			Workspace.ChooseChange(WorkspaceViewModel.NameFiles("Check out", paths), "Check out",
				change => Workspace.CheckoutFilesAsync(paths, change));
		}
	}

	[RelayCommand]
	private void CheckoutAndLock()
	{
		var paths = SelectedPaths();
		if (paths.Length > 0)
		{
			Workspace.ChooseChange(WorkspaceViewModel.NameFiles("Check out and lock", paths), "Check out",
				change => Workspace.CheckoutFilesAsync(paths, change, alsoLock: true));
		}
	}

	[RelayCommand]
	private void CheckoutAndSync()
	{
		var paths = SelectedPaths();
		if (paths.Length > 0)
		{
			Workspace.ChooseChange(WorkspaceViewModel.NameFiles("Get latest & check out", paths), "Sync & check out",
				change => Workspace.CheckoutFilesAsync(paths, change, syncFirst: true));
		}
	}

	[RelayCommand]
	private void MarkForDelete()
	{
		var paths = SelectedPaths();
		if (paths.Length > 0)
		{
			Workspace.ChooseChange(WorkspaceViewModel.NameFiles("Delete", paths), "Delete",
				change => Workspace.RunFileOpAsync("ws.delete", new { paths, change }, "delete"),
				"Marked for delete and removed from disk until reverted or submitted.", danger: true);
		}
	}

	[RelayCommand]
	private void Revert()
	{
		var paths = SelectedPaths();
		if (paths.Length == 0) return;
		Workspace.Main.ShowDialog(new RevertDialogViewModel(Workspace.Main,
			WorkspaceViewModel.NameFiles("Revert", paths),
			$"Revert {WorkspaceViewModel.NameFiles("selection", paths)}?",
			hasAdds: false, hasEdits: true,
			(keep, deleteAdded) => Workspace.RunFileOpAsync("ws.revert", new { paths, keep, deleteAdded }, "revert")));
	}

	[RelayCommand]
	private Task Lock() => Workspace.RunFileOpAsync("ws.lock", new { paths = SelectedPaths() }, "lock");

	[RelayCommand]
	private Task Unlock() => Workspace.RunFileOpAsync("ws.unlock", new { paths = SelectedPaths() }, "unlock");

	[RelayCommand]
	private void ForceUnlock()
	{
		var paths = SelectedPaths();
		if (paths.Length == 0) return;
		Workspace.Main.ShowDialog(new ConfirmDialogViewModel(Workspace.Main,
			"Break lock?",
			$"Force-unlock {WorkspaceViewModel.NameFiles("selection", paths)} held by another workspace?",
			"Break lock", danger: true,
			() => Workspace.RunFileOpAsync("ws.unlock", new { paths, force = true }, "break lock")));
	}

	[RelayCommand]
	private Task CompareWithWorkspace() => SelectedRows.OfType<TreeRow>().FirstOrDefault(r => !r.IsFolder) is { } row
		? Workspace.OpenDiffAsync(() => Workspace.Versions.CompareLocalAsync(System.IO.Path.Combine(Workspace.Root, row.Path)))
		: Task.CompletedTask;

	[RelayCommand]
	private void Annotate()
	{
		if (SelectedRows.OfType<TreeRow>().FirstOrDefault(r => !r.IsFolder) is { } row)
		{
			Workspace.InspectAnnotate(row.Path);
		}
	}

	[RelayCommand]
	private Task SaveRevisionAs() => SelectedRows.OfType<TreeRow>().FirstOrDefault(r => !r.IsFolder) is { } row
		? Workspace.SaveRevisionAsAsync(row.Path, change: row.Change, streamOverride: IsWorkspaceStream ? null : SelectedStream)
		: Task.CompletedTask;

	[RelayCommand]
	private Task ExcludeFromView() => Workspace.ExcludeFromViewAsync(SelectedPaths());

	[RelayCommand]
	private void ShowHistory()
	{
		if (SelectedRows.OfType<TreeRow>().FirstOrDefault() is { } row)
		{
			Workspace.History.ShowPath(row.Path, row.IsFolder);
		}
	}

	[RelayCommand]
	private async Task CopyDepotPath()
	{
		if (Workspace.Main.Host is { } host)
		{
			var stream = IsWorkspaceStream ? Workspace.Stream : SelectedStream;
			await host.CopyAsync(string.Join(Environment.NewLine,
				SelectedRows.OfType<TreeRow>().Select(row => $"{stream}/{row.Path}")));
		}
	}
}
