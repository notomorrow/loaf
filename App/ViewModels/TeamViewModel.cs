using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Loaf.Bridge;
using Loaf.Services;

namespace Loaf.ViewModels;

public sealed class TeamFile(OpenedRecordDto record)
{
	public string Path { get; } = record.Path;
	public string FileName { get; } = Fmt.FileName(record.Path);
	public string Folder { get; } = Fmt.Folder(record.Path);
	public string Kind { get; } = Fmt.ActionKind(record.Action);
	public string Label { get; } = Fmt.ActionLabel(record.Action);
	public bool IsLocked { get; } = record.Locked;
	public string Change { get; } = record.Change;
}

/// <summary>One person's workspace and what it has opened.</summary>
public sealed class TeamMember(string user, string workspace, bool is_me, List<TeamFile> files)
{
	public string User { get; } = user;
	public string Workspace { get; } = workspace;
	public string Initials { get; } = Fmt.Initials(user);
	public IBrush Avatar { get; } = Fmt.Avatar(user);
	public bool IsMe { get; } = is_me;
	public IReadOnlyList<TeamFile> Files { get; } = files;
	public int LockCount { get; } = files.Count(file => file.IsLocked);
	public string Summary { get; } = $"{files.Count} opened{(files.Count(file => file.IsLocked) is > 0 and var locks ? $" · {locks} locked" : "")}";
}

/// <summary>The Team tab: who has what opened and locked in the stream, as opened -All shows it.</summary>
public sealed partial class TeamViewModel(WorkspaceViewModel workspace) : ViewModelBase
{
	public WorkspaceViewModel Workspace { get; } = workspace;

	[ObservableProperty]
	public partial IReadOnlyList<TeamMember> Members { get; set; } = [];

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

	public async Task LoadAsync(bool quiet = false)
	{
		IsLoading = !quiet;
		IsStale = false;

		try
		{
			await Workspace.QuietOrLoudAsync(quiet, "Asking who has what open", async () =>
			{
				var opened = await Workspace.Look<OpenedListDto>("depot", "ws.opened", new { all = true });
				var files = opened.Files ?? [];
				Members = files
					.GroupBy(file => (file.User, file.Workspace))
					.Select(group => new TeamMember(group.Key.User, group.Key.Workspace, group.Key.Workspace == Workspace.Name,
						[.. group.OrderBy(file => file.Path, StringComparer.OrdinalIgnoreCase).Select(file => new TeamFile(file))]))
					.OrderByDescending(member => member.IsMe)
					.ThenBy(member => member.User, StringComparer.OrdinalIgnoreCase)
					.ToList();
				var people = Members.Select(member => member.User).Distinct().Count();
				Summary = $"{files.Count} file(s) opened by {people} {(people == 1 ? "person" : "people")} · {files.Count(file => file.Locked)} locked";
				IsEmpty = files.Count == 0;
				IsLoaded = true;
			}, "Couldn't list opened files");
		}
		finally
		{
			IsLoading = false;
		}
	}

	[RelayCommand]
	private Task Refresh() => LoadAsync();
}
