using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Loaf.Bridge;
using Loaf.Services;

namespace Loaf.ViewModels;

/// <summary>One submitted change in the history list.</summary>
public sealed class ChangeItem(ChangeDto change)
{
	public ChangeDto Change { get; } = change;
	public ulong Number { get; } = change.Change;
	public string NumberText { get; } = $"#{change.Change}";
	public string User { get; } = change.User;
	public string Initials { get; } = Fmt.Initials(change.User);
	public IBrush Avatar { get; } = Fmt.Avatar(change.User);
	public string Summary { get; } = Fmt.FirstLine(change.Description) is { Length: > 0 } line ? line : "(no description)";
	public string When { get; } = Fmt.Relative(change.Time);
	public string WhenFull { get; } = Fmt.Full(change.Time);
	public string Search { get; } = $"{change.Change} {change.User} {change.Workspace} {change.Description}".ToLowerInvariant();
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

/// <summary>The History tab: the stream's changes, newest first, and the one selected with its files and diffs.</summary>
public sealed partial class HistoryViewModel(WorkspaceViewModel workspace) : ViewModelBase
{
	private List<ChangeItem> mAll = [];
	private int mDescribeRequest;

	public WorkspaceViewModel Workspace { get; } = workspace;
	public DiffViewModel Diff { get; } = new();

	[ObservableProperty]
	public partial IReadOnlyList<ChangeItem> Changes { get; set; } = [];

	[ObservableProperty]
	public partial string Filter { get; set; } = "";

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(HasPathFilter), nameof(Heading))]
	public partial string PathFilter { get; set; } = "";

	public bool HasPathFilter => PathFilter.Length > 0;
	public string Heading => HasPathFilter ? $"History of {Fmt.FileName(PathFilter)}" : "History";

	[ObservableProperty]
	public partial bool IsLoaded { get; set; }

	[ObservableProperty]
	public partial bool IsLoading { get; set; }

	[ObservableProperty]
	public partial ChangeItem? Selected { get; set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(HasDetail))]
	public partial DescribeDto? Detail { get; set; }

	public bool HasDetail => Detail is not null;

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

	public async Task LoadAsync(bool quiet = false)
	{
		IsLoading = !quiet;
		IsStale = false;

		try
		{
			await Workspace.QuietOrLoudAsync(quiet, "Reading history", async () =>
			{
				var paths = HasPathFilter ? new[] { PathFilter } : [];
				var log = await Workspace.Call<LogDto>("ws.log", new { max = 1000, paths });
				mAll = [.. (log.Changes ?? []).Select(change => new ChangeItem(change))];
				ApplyFilter();
				IsLoaded = true;

				var keep = Selected?.Number;
				Selected = Changes.FirstOrDefault(change => change.Number == keep) ?? Changes.FirstOrDefault();
			}, "Couldn't read the history");
		}
		finally
		{
			IsLoading = false;
		}
	}

	partial void OnFilterChanged(string value) => ApplyFilter();

	private void ApplyFilter()
	{
		var words = Filter.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(word => word.TrimStart('#')).ToArray();
		Changes = words.Length == 0 ? mAll : mAll.Where(change => words.All(change.Search.Contains)).ToList();
	}

	partial void OnSelectedChanged(ChangeItem? value) => _ = DescribeAsync(value);

	private async Task DescribeAsync(ChangeItem? item)
	{
		var request = ++mDescribeRequest;

		if (item is null)
		{
			Detail = null;
			DetailFiles = [];
			Diff.Clear();
			return;
		}

		try
		{
			var detail = await Workspace.Call<DescribeDto>("ws.describe", new { change = item.Number });

			if (request != mDescribeRequest)
			{
				return;
			}

			Detail = detail;
			DetailWhen = $"{Fmt.Full(detail.Change?.Time ?? 0)} · {detail.Change?.Workspace}";
			DetailDescription = detail.Change?.Description.Trim() is { Length: > 0 } text ? text : "(no description)";
			DetailFiles = [.. (detail.Files ?? []).Select(file => new ChangeFileItem(file))];
			SelectedFile = (HasPathFilter ? DetailFiles.FirstOrDefault(file => file.Path == PathFilter) : null) ?? DetailFiles.FirstOrDefault();
		}
		catch (CoreException exception)
		{
			if (request == mDescribeRequest)
			{
				Workspace.Main.Toast("error", $"Couldn't describe #{item.Number}", exception.Message);
			}
		}
	}

	partial void OnSelectedFileChanged(ChangeFileItem? value)
	{
		if (value is null)
		{
			Diff.Clear();
		}
		else
		{
			_ = Diff.LoadRevisionAsync(Workspace, value.File);
		}
	}

	/// <summary>Shows only the changes that touched one file, on the History tab.</summary>
	public void ShowFile(string path)
	{
		PathFilter = path;
		Workspace.Tab = "history";
		_ = LoadAsync();
	}

	[RelayCommand]
	private Task ClearPathFilter()
	{
		PathFilter = "";
		return LoadAsync();
	}

	[RelayCommand]
	private Task Refresh() => LoadAsync();

	[RelayCommand]
	private async Task SyncToSelected()
	{
		if (Selected is { } change)
		{
			await Workspace.RunSyncAsync(change.Number, force: false);
		}
	}

	[RelayCommand]
	private async Task CopyNumber()
	{
		if (Selected is { } change && Workspace.Main.Host is { } host)
		{
			await host.CopyAsync(change.Number.ToString());
		}
	}
}
