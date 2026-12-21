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
	public partial bool IsLoading { get; set; }

	[ObservableProperty]
	public partial string Summary { get; set; } = "";

	public IReadOnlyList<FileRow> AllFiles => mAllFiles;

	/// <summary>True while the tree changes its own selection, on a refresh or a reveal, which isn't someone picking a
	/// file to look at.</summary>
	public bool IsSelecting { get; private set; }

	/// <summary>Marked when something changed while the tab was hidden, so it reloads when shown.</summary>
	public bool IsStale { get; set; }

	public async Task LoadAsync(bool quiet = false)
	{
		IsLoading = !quiet;
		IsStale = false;

		try
		{
			await Workspace.QuietOrLoudAsync(quiet, "Listing files", async () =>
			{
				var status = await Workspace.Call<StatusDto>("ws.status", new { all = true });
				var (root, files) = await Task.Run(() => Build(status.Files ?? []));
				mRoot = root;
				mAllFiles = files;
				var changed = files.Count(file => file.Kind != "unchanged");
				Summary = $"{files.Count:N0} files · {changed:N0} changed";
				IsLoaded = true;
				Rebuild();
				RevealPending();
			}, "Couldn't list the workspace's files");
		}
		finally
		{
			IsLoading = false;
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

	private static TreeRow MakeFileRow(FileRow file, int depth, bool showFolder) => new()
	{
		Name = showFolder ? file.Path : file.FileName,
		Path = file.Path,
		Depth = depth,
		Kind = file.Kind,
		Label = file.Label,
		Detail = file.Detail,
		IsLocked = file.IsLocked,
		File = file,
	};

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
				paths.Add(row.Path + "/");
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
				change => Workspace.RunFileOpAsync("ws.checkout", new { paths, change }, "check out"));
		}
	}

	[RelayCommand]
	private void CheckoutAndLock()
	{
		var paths = SelectedPaths();

		if (paths.Length > 0)
		{
			Workspace.ChooseChange(WorkspaceViewModel.NameFiles("Check out and lock", paths), "Check out", async change =>
			{
				await Workspace.RunFileOpAsync("ws.checkout", new { paths, change }, "check out", refresh: false);
				await Workspace.RunFileOpAsync("ws.lock", new { paths }, "lock");
			});
		}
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
	private Task Lock() => Workspace.RunFileOpAsync("ws.lock", new { paths = SelectedPaths() }, "lock");

	[RelayCommand]
	private Task SyncSelection() => Workspace.RunSyncAsync(null, force: false, SelectedPaths());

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
		if (SelectedRows.OfType<TreeRow>().FirstOrDefault(row => !row.IsFolder) is { } row)
		{
			Workspace.History.ShowFile(row.Path);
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
