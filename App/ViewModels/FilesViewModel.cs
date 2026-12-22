using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Loaf.Bridge;
using Loaf.Services;

namespace Loaf.ViewModels;

/// <summary>One row of the files tree: a folder or a file, indented by its depth.</summary>
public sealed class TreeRow
{
	public required string Name { get; init; }
	public required string Path { get; init; }
	public int Depth { get; init; }
	public bool IsFolder { get; init; }
	public bool IsExpanded { get; init; }
	public string Kind { get; init; } = "";
	public string Label { get; init; } = "";
	public string Detail { get; init; } = "";
	public bool IsLocked { get; init; }
	public FileRow? File { get; init; }

	/// <summary>Who else has the file opened, for the depot tree.</summary>
	public string Owner { get; init; } = "";

	/// <summary>The size at head, for the depot tree, or 0.</summary>
	public ulong Size { get; init; }

	/// <summary>The change its newest revision is from, for the depot tree, or 0.</summary>
	public ulong Change { get; init; }

	/// <summary>True when showing a deleted file in the depot tree.</summary>
	public bool IsDeleted { get; init; }

	public double RowOpacity => IsDeleted ? 0.55 : 1.0;

	/// <summary>The path its history is under: the one it was moved from until the move is submitted.</summary>
	public string HistoryPath => File?.HistoryPath ?? Path;

	public bool HasOwner => Owner.Length > 0;

	public Avalonia.Thickness Indent => new(Depth * 14, 0, 0, 0);
	public string Glyph => IsFolder ? (IsExpanded ? "\uE838" : "\uE8B7") : "\uE8A5";
	public string Chevron => IsFolder ? (IsExpanded ? "\uE70D" : "\uE76C") : "";
	public bool HasLabel => Label.Length > 0;
}

/// <summary>The Files tab: every file the workspace has, as a tree, with what each is doing.</summary>
public sealed partial class FilesViewModel(WorkspaceViewModel workspace) : ViewModelBase
{
	private const int kMaxFilteredRows = 5000;

	private sealed class Folder(string name, string path)
	{
		public string Name { get; } = name;
		public string Path { get; } = path;
		public SortedDictionary<string, Folder> Folders { get; } = new(StringComparer.OrdinalIgnoreCase);
		public List<FileRow> Files { get; } = [];
		public int Changed { get; set; }
	}

	private readonly HashSet<string> mExpanded = new(StringComparer.OrdinalIgnoreCase) { "" };
	private Folder mRoot = new("", "");
	private List<FileRow> mAllFiles = [];
	private Dictionary<string, (string Owner, bool LockedByOther)> mOthers = new(StringComparer.OrdinalIgnoreCase);

	public WorkspaceViewModel Workspace { get; } = workspace;

	[ObservableProperty]
	public partial IReadOnlyList<TreeRow> Rows { get; set; } = [];

	public ObservableCollection<object> SelectedRows { get; } = [];

	[ObservableProperty]
	public partial string Filter { get; set; } = "";

	[ObservableProperty]
	public partial bool ChangedOnly { get; set; }

	[ObservableProperty]
	public partial bool IsLoaded { get; set; }

	[ObservableProperty]
	public partial string Summary { get; set; } = "";

	public IReadOnlyList<FileRow> AllFiles => mAllFiles;

	/// <summary>True while the tree changes its own selection, on a refresh or a reveal, which isn't someone picking a
	/// file to look at.</summary>
	public bool IsSelecting { get; private set; }

	/// <summary>Marked when something changed while the tab was hidden, so it reloads when shown.</summary>
	public bool IsStale { get; set; }

	/// <summary>Shows a status that lists every file.</summary>
	public async Task ApplyAsync(StatusDto status)
	{
		var (root, files) = await Task.Run(() => Build(status.Files ?? []));
		mRoot = root;
		mAllFiles = files;
		var changed = files.Count(file => file.Kind != "unchanged");
		Summary = $"{files.Count:N0} files · {changed:N0} changed";
		IsLoaded = true;
		Rebuild();
		RevealPending();
		_ = RefreshTeamBadgesAsync();
	}

	/// <summary>Updates teammate opened/locked badges shown beside workspace files.</summary>
	public void ApplyOpened(OpenedListDto opened)
	{
		var map = new Dictionary<string, (string Owner, bool LockedByOther)>(StringComparer.OrdinalIgnoreCase);
		foreach (var group in (opened.Files ?? [])
			.Where(r => !string.Equals(r.Workspace, Workspace.Name, StringComparison.OrdinalIgnoreCase))
			.GroupBy(r => r.Path, StringComparer.OrdinalIgnoreCase))
		{
			var list = group.ToList();
			var owner = list.Count == 1 ? list[0].User : $"{list[0].User} +{list.Count - 1}";
			map[group.Key] = (owner, list.Any(r => r.Locked));
		}

		mOthers = map;
		if (IsLoaded)
		{
			Rebuild();
		}
	}

	private async Task RefreshTeamBadgesAsync()
	{
		try
		{
			var opened = await Workspace.Look<OpenedListDto>("depot", "ws.opened", new { all = true });
			ApplyOpened(opened);
		}
		catch (CoreException)
		{
			// Offline or unavailable; leave existing badges as-is.
		}
	}

	private static (Folder, List<FileRow>) Build(List<FileStatusDto> statuses)
	{
		var root = new Folder("", "");
		var files = new List<FileRow>(statuses.Count);

		foreach (var status in statuses)
		{
			var row = new FileRow(status);
			files.Add(row);
			var folder = root;
			var changed = row.Kind != "unchanged";

			if (changed)
			{
				root.Changed++;
			}

			var parts = status.Path.Split('/');

			for (var index = 0; index < parts.Length - 1; index++)
			{
				var path = string.Join('/', parts, 0, index + 1);

				if (!folder.Folders.TryGetValue(parts[index], out var next))
				{
					next = new Folder(parts[index], path);
					folder.Folders[parts[index]] = next;
				}

				folder = next;

				if (changed)
				{
					folder.Changed++;
				}
			}

			folder.Files.Add(row);
		}

		return (root, files);
	}

	partial void OnFilterChanged(string value) => Rebuild();

	partial void OnChangedOnlyChanged(bool value) => Rebuild();

	private void Rebuild()
	{
		var selected = SelectedRows.OfType<TreeRow>().Select(row => row.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
		IsSelecting = true;

		try
		{
			RebuildRows();
			SelectedRows.Clear();

			if (selected.Count > 0)
			{
				foreach (var row in Rows.Where(row => selected.Contains(row.Path)))
				{
					SelectedRows.Add(row);
				}
			}
		}
		finally
		{
			IsSelecting = false;
		}
	}

	private void RebuildRows()
	{
		var rows = new List<TreeRow>();
		var words = Filter.Trim().ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);

		if (words.Length > 0)
		{
			foreach (var file in mAllFiles)
			{
				if ((ChangedOnly && file.Kind == "unchanged") || !words.All(word => file.Path.Contains(word, StringComparison.OrdinalIgnoreCase)))
				{
					continue;
				}

				rows.Add(MakeFileRow(file, 0, showFolder: true));

				if (rows.Count >= kMaxFilteredRows)
				{
					break;
				}
			}
		}
		else
		{
			AddFolder(rows, mRoot, 0);
		}

		Rows = rows;
	}

	private void AddFolder(List<TreeRow> rows, Folder folder, int depth)
	{
		foreach (var child in folder.Folders.Values)
		{
			if (ChangedOnly && child.Changed == 0)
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
				Detail = child.Changed > 0 ? $"{child.Changed} changed" : "",
				Kind = child.Changed > 0 ? "edit" : "",
			});

			if (expanded)
			{
				AddFolder(rows, child, depth + 1);
			}
		}

		foreach (var file in folder.Files.OrderBy(file => file.FileName, StringComparer.OrdinalIgnoreCase))
		{
			if (ChangedOnly && file.Kind == "unchanged")
			{
				continue;
			}

			rows.Add(MakeFileRow(file, depth, showFolder: false));
		}
	}

	private TreeRow MakeFileRow(FileRow file, int depth, bool showFolder)
	{
		mOthers.TryGetValue(file.Path, out var other);
		return new TreeRow
		{
			Name = showFolder ? file.Path : file.FileName,
			Path = file.Path,
			Depth = depth,
			Kind = file.Kind,
			Label = file.Label,
			Detail = file.Detail,
			IsLocked = file.IsLocked || other.LockedByOther,
			Owner = other.Owner ?? "",
			File = file,
		};
	}

	public void SetExpanded(TreeRow row, bool expand)
	{
		if (!row.IsFolder)
		{
			return;
		}

		var changed = expand ? mExpanded.Add(row.Path) : mExpanded.Remove(row.Path);
		if (changed)
		{
			Rebuild();
		}
	}

	public TreeRow? SelectParentOf(TreeRow row)
	{
		var slash = row.Path.LastIndexOf('/');
		if (slash <= 0)
		{
			return null;
		}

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
	private void ExpandChanged()
	{
		foreach (var file in mAllFiles.Where(file => file.Kind != "unchanged"))
		{
			var parts = file.Path.Split('/');

			for (var index = 1; index < parts.Length; index++)
			{
				mExpanded.Add(string.Join('/', parts, 0, index));
			}
		}

		Rebuild();
	}

	private string[] SelectedPaths(Func<FileRow, bool>? filter = null)
	{
		var paths = new List<string>();

		foreach (var row in SelectedRows.OfType<TreeRow>())
		{
			if (row.IsFolder)
			{
				paths.Add(row.Path + "/...");
			}
			else if (row.File is { } file && (filter?.Invoke(file) ?? true))
			{
				paths.Add(file.Path);
			}
		}

		return [.. paths];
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
	private void Revert()
	{
		var paths = SelectedPaths();
		if (paths.Length == 0)
		{
			return;
		}

		var rows = SelectedRows.OfType<TreeRow>().ToList();
		var hasAdds = rows.Any(r => r.IsFolder || r.File?.Kind == "add");
		var hasEdits = rows.Any(r => r.IsFolder || r.File?.Kind is "edit" or "move" or "delete");

		if (!Workspace.Main.Settings.Current.ConfirmRevert)
		{
			_ = Workspace.RunFileOpAsync("ws.revert", new { paths }, "revert");
			return;
		}

		Workspace.Main.ShowDialog(new RevertDialogViewModel(Workspace.Main,
			WorkspaceViewModel.NameFiles("Revert", paths),
			$"Revert {WorkspaceViewModel.NameFiles("selection", paths)}? Local edits will be replaced with the have revision.",
			hasAdds, hasEdits,
			(keep, deleteAdded) => Workspace.RunFileOpAsync("ws.revert", new { paths, keep, deleteAdded }, "revert")));
	}

	[RelayCommand]
	private Task RevertUnchanged()
	{
		var paths = SelectedPaths();
		return paths.Length > 0
			? Workspace.RunFileOpAsync("ws.revert", new { paths, unchanged = true }, "revert unchanged")
			: Task.CompletedTask;
	}

	[RelayCommand]
	private void Add()
	{
		var paths = SelectedPaths(file => file.State == "untracked");

		if (paths.Length > 0)
		{
			Workspace.ChooseChange(WorkspaceViewModel.NameFiles("Add", paths), "Add", change => Workspace.AddToChangeAsync(paths, change));
		}
	}

	[RelayCommand]
	private void RenameMove()
	{
		if (SelectedRows.OfType<TreeRow>().FirstOrDefault() is { } row)
		{
			Workspace.Main.ShowDialog(new MoveDialogViewModel(Workspace.Main, Workspace, row.Path));
		}
	}

	[RelayCommand]
	private void Delete()
	{
		var paths = SelectedPaths();

		if (paths.Length > 0)
		{
			Workspace.ChooseChange(WorkspaceViewModel.NameFiles("Delete", paths), "Delete",
				change => Workspace.RunFileOpAsync("ws.delete", new { paths, change }, "delete"),
				"They're removed from disk now and from the stream when you submit. Revert brings them back.", danger: true);
		}
	}

	[RelayCommand]
	private void ReconcileSelection()
	{
		var paths = SelectedPaths();
		if (paths.Length > 0)
		{
			var label = paths.Length == 1 ? paths[0] : $"{paths.Length} items";
			Workspace.ShowReconcileDialog(paths, label);
		}
	}

	[RelayCommand]
	private Task Lock() => Workspace.RunFileOpAsync("ws.lock", new { paths = SelectedPaths() }, "lock");

	[RelayCommand]
	private Task Unlock() => Workspace.RunFileOpAsync("ws.unlock", new { paths = SelectedPaths() }, "unlock");

	[RelayCommand]
	private void ForceUnlock()
	{
		var paths = SelectedPaths();
		if (paths.Length == 0)
		{
			return;
		}

		Workspace.Main.ShowDialog(new ConfirmDialogViewModel(Workspace.Main,
			"Break lock?",
			$"Force-unlock {WorkspaceViewModel.NameFiles("selection", paths)}? This breaks locks held by other workspaces.",
			"Break lock", danger: true,
			() => Workspace.RunFileOpAsync("ws.unlock", new { paths, force = true }, "break lock")));
	}

	[RelayCommand]
	private Task SyncSelection() => Workspace.RunSyncAsync(null, force: false, SelectedPaths());

	[RelayCommand]
	private void GetRevision()
	{
		var paths = SelectedPaths();
		if (paths.Length > 0)
		{
			Workspace.ShowSyncDialog(paths);
		}
	}

	[RelayCommand]
	private void RemoveFromWorkspace()
	{
		var paths = SelectedPaths();
		if (paths.Length == 0)
		{
			return;
		}

		Workspace.Main.ShowDialog(new ConfirmDialogViewModel(Workspace.Main,
			"Remove from workspace?",
			$"Remove {WorkspaceViewModel.NameFiles("selection", paths)} from disk (#none)? Depot history is untouched; Get latest brings them back.",
			"Remove", danger: true,
			() => Workspace.RunSyncAsync(null, force: false, paths, none: true)));
	}

	[RelayCommand]
	private void Annotate()
	{
		if (SelectedRows.OfType<TreeRow>().FirstOrDefault(r => !r.IsFolder) is { } row)
		{
			Workspace.InspectAnnotate(row.HistoryPath);
		}
	}

	[RelayCommand]
	private void OpenExternal()
	{
		if (SelectedRows.OfType<TreeRow>().FirstOrDefault(r => !r.IsFolder) is { } row)
		{
			Workspace.Main.Host?.OpenExternal(System.IO.Path.Combine(Workspace.Root, row.Path.Replace('/', System.IO.Path.DirectorySeparatorChar)));
		}
	}

	[RelayCommand]
	private void OpenTerminal()
	{
		var row = SelectedRows.OfType<TreeRow>().FirstOrDefault();
		var target = row is null
			? Workspace.Root
			: row.IsFolder
				? System.IO.Path.Combine(Workspace.Root, row.Path.Replace('/', System.IO.Path.DirectorySeparatorChar))
				: System.IO.Path.GetDirectoryName(System.IO.Path.Combine(Workspace.Root, row.Path.Replace('/', System.IO.Path.DirectorySeparatorChar))) ?? Workspace.Root;
		Workspace.Main.Host?.OpenTerminal(target);
	}

	[RelayCommand]
	private void Reveal()
	{
		if (SelectedRows.OfType<TreeRow>().FirstOrDefault() is { } row)
		{
			Workspace.Main.Host?.Reveal(System.IO.Path.Combine(Workspace.Root, row.Path));
		}
	}

	/// <summary>Opens the selected file against the revision it came from in a compare window.</summary>
	[RelayCommand]
	private Task Compare() => SelectedRows.OfType<TreeRow>().FirstOrDefault(row => !row.IsFolder) is { } row
		? Workspace.OpenDiffAsync(() => Workspace.Versions.CompareLocalAsync(System.IO.Path.Combine(Workspace.Root, row.Path)))
		: Task.CompletedTask;

	[RelayCommand]
	private void ShowHistory()
	{
		if (SelectedRows.OfType<TreeRow>().FirstOrDefault() is { } row)
		{
			Workspace.History.ShowPath(row.HistoryPath, row.IsFolder);
		}
	}

	[RelayCommand]
	private async Task CopyPath()
	{
		if (Workspace.Main.Host is { } host)
		{
			await host.CopyAsync(string.Join(Environment.NewLine, SelectedRows.OfType<TreeRow>().Select(row => row.Path)));
		}
	}

	[RelayCommand]
	private async Task CopyDepotPath()
	{
		if (Workspace.Main.Host is { } host)
		{
			await host.CopyAsync(string.Join(Environment.NewLine, SelectedRows.OfType<TreeRow>().Select(row => $"{Workspace.Stream}/{row.Path}")));
		}
	}

	[RelayCommand]
	private async Task CopyLocalPath()
	{
		if (Workspace.Main.Host is { } host)
		{
			await host.CopyAsync(string.Join(Environment.NewLine,
				SelectedRows.OfType<TreeRow>().Select(row => System.IO.Path.Combine(Workspace.Root, row.Path.Replace('/', System.IO.Path.DirectorySeparatorChar)))));
		}
	}

	[RelayCommand]
	private Task ExcludeFromView() => Workspace.ExcludeFromViewAsync(SelectedPaths());

	private string? mPendingReveal;

	/// <summary>Raised when Reveal selected a row, so the view scrolls to it.</summary>
	public event Action<TreeRow>? Revealed;

	/// <summary>
	/// Selects one file in the tree, opening the folders above it, and scrolls to it. A filter the user typed stays
	/// unless clear_filter says otherwise, so the file may not be there to select; a tree that hasn't loaded yet does
	/// this when it has. Returns the row, or null.
	/// </summary>
	public TreeRow? Reveal(string path, bool clear_filter = false)
	{
		if (!IsLoaded)
		{
			mPendingReveal = path;
			return null;
		}

		if (clear_filter)
		{
			Filter = "";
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
			RebuildRows();
			SelectedRows.Clear();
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

	private void RevealPending()
	{
		if (mPendingReveal is { } path)
		{
			mPendingReveal = null;
			Reveal(path);
		}
	}
}
