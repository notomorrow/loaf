using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Loaf.Bridge;
using Loaf.Services;

namespace Loaf.ViewModels;

public sealed class TeamFile(OpenedRecordDto record, string changeDescription)
{
	public string Path { get; } = record.Path;
	public string FileName { get; } = Fmt.FileName(record.Path);
	public string Folder { get; } = Fmt.Folder(record.Path);
	public string Kind { get; } = Fmt.ActionKind(record.Action);
	public string Label { get; } = Fmt.ActionLabel(record.Action);
	public bool IsLocked { get; } = record.Locked;
	public string Change { get; } = record.Change;
	public string ChangeSummary { get; } = changeDescription.Length > 0 ? Fmt.FirstLine(changeDescription) : "";
	public string Tooltip { get; } = changeDescription.Length > 0
		? $"{record.Path}\n{record.Change}: {Fmt.FirstLine(changeDescription)}"
		: record.Path;
}

/// <summary>One person's workspace and what it has opened.</summary>
public sealed class TeamMember(string user, string workspace, bool is_me, List<TeamFile> files, string clSummary)
{
	public string User { get; } = user;
	public string Workspace { get; } = workspace;
	public string Initials { get; } = Fmt.Initials(user);
	public IBrush Avatar { get; } = Fmt.Avatar(user);
	public bool IsMe { get; } = is_me;
	public IReadOnlyList<TeamFile> Files { get; } = files;
	public int LockCount { get; } = files.Count(file => file.IsLocked);
	public string Summary { get; } = $"{files.Count} opened{(files.Count(file => file.IsLocked) is > 0 and var locks ? $" · {locks} locked" : "")}";
	public string PendingSummary { get; } = clSummary;
	public bool HasPendingSummary => PendingSummary.Length > 0;
}

/// <summary>The Team tab: who has what opened and locked in the stream, as opened -All shows it.</summary>
public sealed partial class TeamViewModel(WorkspaceViewModel workspace) : ViewModelBase
{
	private List<OpenedRecordDto> mAllFiles = [];
	private Dictionary<string, string> mChangeDescriptions = new(StringComparer.OrdinalIgnoreCase);

	public WorkspaceViewModel Workspace { get; } = workspace;

	[ObservableProperty]
	public partial IReadOnlyList<TeamMember> Members { get; set; } = [];

	[ObservableProperty]
	public partial string Filter { get; set; } = "";

	[ObservableProperty]
	public partial bool LockedOnly { get; set; }

	[ObservableProperty]
	public partial bool IsLoaded { get; set; }

	[ObservableProperty]
	public partial bool IsLoading { get; set; }

	[ObservableProperty]
	public partial string Summary { get; set; } = "";

	[ObservableProperty]
	public partial bool IsEmpty { get; set; }

	/// <summary>Marked when something changed while the tab was hidden, so it reloads when shown.</summary>
	public bool IsStale { get; set; }

	partial void OnFilterChanged(string value) => Rebuild();
	partial void OnLockedOnlyChanged(bool value) => Rebuild();

	public async Task LoadAsync(bool quiet = false)
	{
		IsLoading = !quiet;
		IsStale = false;

		try
		{
			await Workspace.QuietOrLoudAsync(quiet, "Asking who has what open", async () =>
			{
				var opened = await Workspace.Look<OpenedListDto>("depot", "ws.opened", new { all = true });
				Workspace.Files.ApplyOpened(opened);
				mAllFiles = opened.Files ?? [];
				mChangeDescriptions = (opened.Changes ?? [])
					.Where(c => c.Change.Length > 0 && c.Description.Length > 0)
					.GroupBy(c => $"{c.Workspace}:{c.Change}", StringComparer.OrdinalIgnoreCase)
					.ToDictionary(g => g.Key, g => g.First().Description, StringComparer.OrdinalIgnoreCase);
				IsLoaded = true;
				Rebuild();
			}, "Couldn't list opened files");
		}
		finally
		{
			IsLoading = false;
		}
	}

	private void Rebuild()
	{
		var query = Filter.Trim();
		var filtered = mAllFiles.Where(f =>
		{
			if (LockedOnly && !f.Locked)
			{
				return false;
			}

			if (query.Length == 0)
			{
				return true;
			}

			mChangeDescriptions.TryGetValue($"{f.Workspace}:{f.Change}", out var desc);
			return f.User.Contains(query, StringComparison.OrdinalIgnoreCase)
				|| f.Workspace.Contains(query, StringComparison.OrdinalIgnoreCase)
				|| f.Path.Contains(query, StringComparison.OrdinalIgnoreCase)
				|| f.Change.Contains(query, StringComparison.OrdinalIgnoreCase)
				|| (desc?.Contains(query, StringComparison.OrdinalIgnoreCase) == true);
		}).ToList();

		Members = filtered
			.GroupBy(file => (file.User, file.Workspace))
			.Select(group =>
			{
				var files = group
					.OrderBy(file => file.Path, StringComparer.OrdinalIgnoreCase)
					.Select(file =>
					{
						mChangeDescriptions.TryGetValue($"{file.Workspace}:{file.Change}", out var desc);
						return new TeamFile(file, desc ?? "");
					})
					.ToList();
				var distinctDescs = files
					.Where(f => f.ChangeSummary.Length > 0)
					.Select(f => $"{f.Change}: {f.ChangeSummary}")
					.Distinct()
					.Take(2)
					.ToList();
				return new TeamMember(
					group.Key.User,
					group.Key.Workspace,
					string.Equals(group.Key.Workspace, Workspace.Name, StringComparison.OrdinalIgnoreCase),
					files,
					string.Join(" · ", distinctDescs));
			})
			.OrderByDescending(member => member.IsMe)
			.ThenBy(member => member.User, StringComparer.OrdinalIgnoreCase)
			.ToList();

		var people = Members.Select(member => member.User).Distinct(StringComparer.OrdinalIgnoreCase).Count();
		Summary = $"{filtered.Count} file(s) opened by {people} {(people == 1 ? "person" : "people")} · {filtered.Count(file => file.Locked)} locked";
		IsEmpty = Members.Count == 0;
	}

	[RelayCommand]
	private Task Refresh() => LoadAsync();

	[RelayCommand]
	private void InspectFile(TeamFile? file)
	{
		if (file is null)
		{
			return;
		}

		Workspace.RevealInTree(file.Path);
		Workspace.History.ShowPath(file.Path, folder: false);
	}

	[RelayCommand]
	private void BreakLock(TeamFile? file)
	{
		if (file is not { IsLocked: true })
		{
			return;
		}

		Workspace.Main.ShowDialog(new ConfirmDialogViewModel(Workspace.Main,
			$"Break lock on {file.FileName}?",
			$"Force-unlock {file.Path}? The teammate currently holding the lock may lose exclusive edit protection.",
			"Break lock", danger: true, async () =>
			{
				await Workspace.RunFileOpAsync("ws.unlock", new { paths = new[] { file.Path }, force = true }, "break lock");
				await LoadAsync(quiet: true);
			}));
	}
}
