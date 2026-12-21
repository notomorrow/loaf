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
		public bool IsBehind => Dto.Have > 0 && Dto.Have < Dto.Change;
		public bool IsMissing => Dto.Have == 0;
	}

	private readonly HashSet<string> mExpanded = new(StringComparer.OrdinalIgnoreCase) { "" };
	private Folder mRoot = new("", "");
	private List<DepotFile> mAll = [];

	public WorkspaceViewModel Workspace { get; } = workspace;

	[ObservableProperty]
	public partial IReadOnlyList<TreeRow> Rows { get; set; } = [];

	public ObservableCollection<object> SelectedRows { get; } = [];

	[ObservableProperty]
	public partial string Filter { get; set; } = "";

	[ObservableProperty]
	public partial bool BehindOnly { get; set; }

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

		try
		{
			await Workspace.QuietOrLoudAsync(quiet, "Listing the depot", async () =>
			{
				var listing = Workspace.Look<DepotListingDto>("depot", "ws.depot");
				var opened = Workspace.Look<OpenedListDto>("depot", "ws.opened", new { all = true });
				await Task.WhenAll(listing, opened);

				var (root, files) = await Task.Run(() => Build(listing.Result, opened.Result, Workspace.Name));
				mRoot = root;
				mAll = files;
				var behind = files.Count(file => file.IsBehind);
				var missing = files.Count(file => file.IsMissing);
				Summary = $"{files.Count:N0} files at @{listing.Result.Change}" +
					(behind > 0 ? $" · {behind:N0} behind" : "") + (missing > 0 ? $" · {missing:N0} not here" : "");
				IsHiddenByServer = files.Count == 0 && listing.Result.Had > 0;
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
		Kind = file.IsBehind ? "hijacked" : file.IsMissing ? "missing" : file.OpenedHere ? "edit" : "",
		Label = file.IsBehind ? "BEHIND" : file.IsMissing ? "NOT HERE" : "",
		Detail = file.IsBehind ? $"@{file.Dto.Have} → @{file.Dto.Change}" : $"@{file.Dto.Change} · {Fmt.Bytes(file.Dto.Size)}",
		IsLocked = file.LockedByOther,
		Owner = file.Owner,
		Size = file.Dto.Size,
		Change = file.Dto.Change,
	};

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
	private Task Lock() => Workspace.RunFileOpAsync("ws.lock", new { paths = SelectedPaths() }, "lock");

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
			await host.CopyAsync(string.Join(Environment.NewLine,
				SelectedRows.OfType<TreeRow>().Select(row => $"{Workspace.Stream}/{row.Path}")));
		}
	}
}
