using System.Collections.ObjectModel;
using System.Text.Json;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Loaf.Bridge;
using Loaf.Services;

namespace Loaf.ViewModels;

/// <summary>A heading in the changes list: a pending change, or a kind of local change nothing has opened.</summary>
public sealed partial class GroupRow(string key, string title, string icon, string kind) : ViewModelBase
{
	public string Key { get; } = key;
	public string Title { get; } = title;
	public string Icon { get; } = icon;
	public string Kind { get; } = kind;

	[ObservableProperty]
	public partial string Subtitle { get; set; } = "";

	/// <summary>All of its files, which is what its actions take, whatever the filter shows of them.</summary>
	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(HasFiles), nameof(CountText))]
	public partial int Count { get; set; }

	/// <summary>How many of its files the filter lets through, or null when nothing is filtered.</summary>
	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(CountText))]
	public partial int? Matching { get; set; }

	public string CountText => Matching is { } matching ? $"{matching} of {Count}" : $"{Count}";

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(Chevron))]
	public partial bool IsExpanded { get; set; } = true;

	public string Chevron => IsExpanded ? "\uE70D" : "\uE76C";

	/// <summary>The pending change, default or p31, when the group is one.</summary>
	public string? Change { get; init; }

	/// <summary>A pending change with a number, which can have a shelf, a description of its own and an end.</summary>
	public bool IsNumbered => Change is not null and not "default";

	public bool HasFiles => Count > 0;
	public bool CanOpenComposer => Change is not null && HasFiles;

	/// <summary>The pending change's files on the server, when it has a shelf.</summary>
	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(HasShelf), nameof(ShelfText), nameof(ShelfTip))]
	public partial ShelfDto? Shelf { get; set; }

	public bool HasShelf => Shelf is not null;
	public string ShelfText => Shelf is { } shelf ? $"{shelf.Count:N0} shelved" : "";
	public string ShelfTip => Shelf is { } shelf ? $"{Fmt.Files(shelf.Count)} on its shelf since {Fmt.Full(shelf.Time)}. Click to see them." : "";

	/// <summary>Callback supplied by ChangesViewModel so typing in the inline box persists across rebuilds.</summary>
	public Action<string, string>? OnDescriptionEdited { get; init; }

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(CanSubmit), nameof(CanGenerate), nameof(SubmitText))]
	public partial string Description { get; set; } = "";

	[ObservableProperty]
	public partial bool IsComposerOpen { get; set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(CanSubmit), nameof(CanGenerate))]
	public partial bool IsSubmitting { get; set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(CanSubmit), nameof(CanGenerate), nameof(GenerateTooltip))]
	public partial bool IsGenerating { get; set; }

	[ObservableProperty]
	public partial double SubmitProgress { get; set; }

	[ObservableProperty]
	public partial string SubmitStage { get; set; } = "";

	[ObservableProperty]
	public partial bool KeepUnchanged { get; set; }

	[ObservableProperty]
	public partial bool ReopenAfterSubmit { get; set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(HasResolve), nameof(ResolveText))]
	public partial int ResolveCount { get; set; }

	public bool HasResolve => ResolveCount > 0;
	public string ResolveText => ResolveCount == 1 ? "1 file needs resolve before submit" : $"{ResolveCount} files need resolve before submit";

	/// <summary>Files opened for add that aren't on disk, which stop the change from being submitted.</summary>
	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(HasMissingAdds), nameof(MissingAddsText))]
	public partial int MissingAdds { get; set; }

	public bool HasMissingAdds => MissingAdds > 0;
	public string MissingAddsText => MissingAdds == 1 ? "1 file opened for add is missing from disk" : $"{MissingAdds} files opened for add are missing from disk";

	public bool CanSubmit => Change is not null && !IsSubmitting && !IsGenerating && Count > 0 && Description.Trim().Length > 0;
	public bool CanGenerate => Change is not null && !IsSubmitting && Count > 0;
	public string GenerateTooltip => IsGenerating ? "Cancel generating description" : "Generate a description from this change's diffs";
	public string SubmitText => Count == 1 ? "Submit 1 file" : $"Submit {Count} files";

	partial void OnDescriptionChanged(string value)
	{
		if (Change is { } change)
		{
			OnDescriptionEdited?.Invoke(change, value);
		}
	}
}

/// <summary>One file in the changes list or the files tab.</summary>
public sealed class FileRow
{
	public FileRow(FileStatusDto file)
	{
		Status = file;
		Path = file.Path;
		FileName = Fmt.FileName(file.Path);
		Folder = Fmt.Folder(file.Path);

		if (file.Opened is { } opened)
		{
			Kind = Fmt.ActionKind(opened.Action);
			Label = Fmt.ActionLabel(opened.Action);
			Change = opened.Change;
			IsLocked = opened.Locked;
			NeedsResolve = file.NeedsResolve || opened.NeedsResolve;
			Type = opened.Type ?? new FileTypeDto();
			IsOutOfDate = opened.Head > 0 && opened.Base > 0 && opened.Head > opened.Base;
			Detail = opened.MoveSource.Length > 0 ? $"from {opened.MoveSource}"
				: opened.MoveTarget.Length > 0 ? $"to {opened.MoveTarget}"
				: IsOutOfDate ? $"@{opened.Base}, head is @{opened.Head}"
				: opened.Base > 0 ? $"@{opened.Base}" : "new";
		}
		else if (file.MoveSource.Length > 0 || file.MoveTarget.Length > 0)
		{
			// Status paired a missing file with the untracked file it was moved to; reconcile opens the pair as a move.
			Kind = "move";
			Label = "MOVED";
			Type = file.Have?.Type ?? new FileTypeDto("Text");
			Detail = file.MoveSource.Length > 0 ? $"from {file.MoveSource} · {Fmt.Bytes(file.Size)}" : $"to {file.MoveTarget}";
		}
		else
		{
			Kind = file.State switch { "unchanged" => "unchanged", _ => file.State };
			Label = file.State == "unchanged" ? "" : file.State.ToUpperInvariant();
			Type = file.Have?.Type ?? new FileTypeDto(file.BadName ? "Text" : "Text");
			Detail = file.Have is { } have ? $"@{have.Change} · {Fmt.Bytes(have.Size)}"
				: file.BadName ? "a name the depot refuses"
				: Fmt.Bytes(file.Size);
		}
	}

	/// <summary>The path its history is under: the one it was moved from until the move is submitted.</summary>
	public string HistoryPath => Status.Opened is { MoveSource.Length: > 0 } opened ? opened.MoveSource
		: Status.MoveSource.Length > 0 ? Status.MoveSource
		: Path;

	/// <summary>A file moved outside Crumb and not yet reconciled: either half of a pair status found.</summary>
	public static bool IsMovedOnDisk(FileStatusDto file) =>
		file.Opened is null && (file.MoveSource.Length > 0 || file.MoveTarget.Length > 0);

	/// <summary>A file opened for add that isn't on disk, so there is nothing to submit and nothing reverting it would lose.</summary>
	public static bool IsAddMissing(FileStatusDto file) => file is { Opened.Action: "add", OnDisk: false };

	public FileStatusDto Status { get; }
	public string Path { get; }
	public string FileName { get; }
	public string Folder { get; }
	public string Kind { get; }
	public string Label { get; }
	public string Detail { get; }
	public string? Change { get; }
	public bool IsLocked { get; }
	public bool NeedsResolve { get; }
	public bool IsOutOfDate { get; }
	public FileTypeDto Type { get; }
	public bool IsOpened => Status.Opened is not null;
	public bool IsMoved => IsMovedOnDisk(Status);
	public bool IsMissingAdd => IsAddMissing(Status);

	/// <summary>An opened file that isn't on disk and should be, as all but deleted and moved away ones should.</summary>
	public bool IsOpenedMissing => Status is { OnDisk: false, Opened.Action: not ("delete" or "movedelete") };
	public string State => Status.State;
	public string TypeName => Type.Name;
	public bool IsExclusive => Type.Exclusive;
	public bool IsUnchangedEdit => IsOpened && Kind == "edit" && !Status.Differs;
	public string TypeBadge
	{
		get
		{
			var flags = (Type.Exclusive ? "L" : "") + (Type.Executable ? "X" : "") + (Type.Writable ? "W" : "");
			if (!Type.Binary && flags.Length == 0)
			{
				return "";
			}

			var b = Type.Binary ? "Bin" : "Text";
			return flags.Length > 0 ? $"{b}+{flags}" : b;
		}
	}

	public bool HasTypeBadge => TypeBadge.Length > 0;
}

/// <summary>A pending change files can be submitted from or moved to.</summary>
public sealed record ChangeTarget(string Change, string Title, string Description)
{
	public override string ToString() => Title;
}

/// <summary>The Changes tab: pending changes with their opened files, local changes nothing has opened, the diff of the
/// focused file, and the submit box.</summary>
public sealed partial class ChangesViewModel : ViewModelBase
{
	private readonly HashSet<string> mCollapsed = [];

	/// <summary>The groups collapsed since the filter last changed. A new filter opens every group, to show what it found.</summary>
	private readonly HashSet<string> mCollapsedInFilter = [];
	private readonly HashSet<string> mOpenComposers = [];
	private readonly Dictionary<string, string> mDraftDescriptions = [];
	private readonly Dictionary<string, CancellationTokenSource> mDescriptionSaveTimers = [];
	private List<PendingChangeDto> mPending = [];
	private CancellationTokenSource? mGenerateCts;
	private CancellationTokenSource? mSubmitCts;
	private string? mGeneratingChange;
	private string? mSubmittingChange;

	/// <summary>A change just made, to submit from once a status lists it.</summary>
	private string? mNewTarget;

	public ChangesViewModel(WorkspaceViewModel workspace)
	{
		Workspace = workspace;
		SelectedRows.CollectionChanged += (_, _) => OnSelectionChanged();
	}

	/// <summary>True while a refresh puts the selection back, which shouldn't count as picking a file.</summary>
	private bool mbRebuilding;

	public WorkspaceViewModel Workspace { get; }
	public ObservableCollection<object> Rows { get; } = [];
	public ObservableCollection<object> SelectedRows { get; } = [];
	public ObservableCollection<ChangeTarget> Targets { get; } = [];

	[ObservableProperty]
	public partial object? FocusedRow { get; set; }

	[ObservableProperty]
	public partial ChangeTarget? SubmitTarget { get; set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(CanSubmit))]
	public partial string Description { get; set; } = "";

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(CanSubmit), nameof(CanGenerate))]
	public partial bool IsSubmitting { get; set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(CanSubmit), nameof(CanGenerate), nameof(GenerateTooltip))]
	public partial bool IsGenerating { get; set; }

	[ObservableProperty]
	public partial double SubmitProgress { get; set; }

	[ObservableProperty]
	public partial string SubmitStage { get; set; } = "";

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(CanSubmit), nameof(CanGenerate), nameof(SubmitText))]
	public partial int SubmitCount { get; set; }

	[ObservableProperty]
	public partial bool IsEmpty { get; set; } = true;

	/// <summary>Words a file's path has to have, all of them, to be listed.</summary>
	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(HasFilter), nameof(IsFiltering))]
	public partial string Filter { get; set; } = "";

	/// <summary>Lists only the files opened for add that aren't on disk.</summary>
	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(IsFiltering))]
	public partial bool MissingAddsOnly { get; set; }

	/// <summary>Files opened for add that aren't on disk, in every pending change.</summary>
	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(HasMissingAdds), nameof(MissingAddsText))]
	public partial int MissingAdds { get; set; }

	/// <summary>There are files, but the filter lets none through.</summary>
	[ObservableProperty]
	public partial bool HasNoMatches { get; set; }

	public bool HasFilter => Filter.Length > 0;
	public bool IsFiltering => MissingAddsOnly || Filter.Trim().Length > 0;
	public bool HasMissingAdds => MissingAdds > 0;
	public string MissingAddsText => $"Missing adds · {MissingAdds:N0}";

	[ObservableProperty]
	public partial string SelectionSummary { get; set; } = "";

	[ObservableProperty]
	public partial bool HasOpenedSelection { get; set; }

	[ObservableProperty]
	public partial bool HasLocalSelection { get; set; }

	/// <summary>The selection has new files, the only ones Add takes: hijacked, missing and moved files open by
	/// reconciling, which keeps a moved file's history.</summary>
	[ObservableProperty]
	public partial bool HasUntrackedSelection { get; set; }

	[ObservableProperty]
	public partial bool HasResolveSelection { get; set; }

	public bool CanSubmit => !IsSubmitting && !IsGenerating && SubmitCount > 0 && Description.Trim().Length > 0;
	public bool CanGenerate => !IsSubmitting && SubmitCount > 0;
	public string GenerateTooltip => IsGenerating ? "Cancel generating description" : "Generate a description from this change's diffs";
	public string SubmitText => SubmitCount == 1 ? "Submit 1 file" : $"Submit {SubmitCount} files";

	private IEnumerable<FileRow> SelectedFiles()
	{
		var files = SelectedRows.OfType<FileRow>().ToList();

		if (files.Count == 0 && FocusedRow is FileRow focused)
		{
			files.Add(focused);
		}

		return files;
	}

	private string[] SelectedPaths(Func<FileRow, bool>? filter = null) =>
		SelectedFiles().Where(file => filter?.Invoke(file) ?? true).Select(file => file.Path).Distinct().ToArray();

	private void OnSelectionChanged()
	{
		var files = SelectedFiles().ToList();
		HasOpenedSelection = files.Any(file => file.IsOpened);
		HasLocalSelection = files.Any(file => !file.IsOpened);
		HasUntrackedSelection = files.Any(file => file.State == "untracked" && !file.IsMoved);
		HasResolveSelection = files.Any(file => file.NeedsResolve);
		SelectionSummary = files.Count switch
		{
			0 => "",
			1 => files[0].FileName,
			_ => $"{files.Count} files",
		};
	}

	partial void OnFocusedRowChanged(object? value)
	{
		OnSelectionChanged();

		if (value is FileRow file && !mbRebuilding)
		{
			Workspace.InspectLocal(file);
		}
	}

	/// <summary>A file of the list, also when the filter or a collapsed group hides it.</summary>
	public FileRow? FindFile(string path) => Rows.OfType<FileRow>().FirstOrDefault(row => row.Path == path)
		?? (mFiles.FirstOrDefault(file => file.Path == path) is { } hidden ? new FileRow(hidden) : null);

	/// <summary>Every file of the list, those the filter or a collapsed group hides too.</summary>
	public IEnumerable<FileRow> AllFiles => mFiles.Where(file => file.State != "missing" || !FileRow.IsMovedOnDisk(file)).Select(file => new FileRow(file));

	/// <summary>Focuses a file, clearing the filter and opening its group when they hide it.</summary>
	public void Reveal(string path)
	{
		FileRow? Listed() => Rows.OfType<FileRow>().FirstOrDefault(row => row.Path == path);

		if (Listed() is null)
		{
			ClearFilter();
		}

		if (Listed() is null && mCollapsed.Count > 0)
		{
			mCollapsed.Clear();
			Rebuild();
		}

		FocusedRow = Listed();
	}

	partial void OnSubmitTargetChanged(ChangeTarget? oldValue, ChangeTarget? newValue)
	{
		if (oldValue is not null)
		{
			mDraftDescriptions[oldValue.Change] = Description;
		}

		if (newValue is not null)
		{
			Description = mDraftDescriptions.TryGetValue(newValue.Change, out var draft) ? draft : newValue.Description;
		}

		if (IsGenerating && oldValue?.Change != newValue?.Change)
		{
			mGenerateCts?.Cancel();
		}

		UpdateSubmitCount();
	}

	private void UpdateSubmitCount()
	{
		var change = SubmitTarget?.Change ?? "default";
		SubmitCount = mFiles.Count(file => file.Opened?.Change == change);
	}

	private List<FileStatusDto> mFiles = [];

	/// <summary>Rebuilds the list from a status, keeping the selection, the focus, the filter and what is collapsed.</summary>
	public void Apply(StatusDto status)
	{
		mFiles = status.Files ?? [];
		mPending = status.Changes ?? [];
		MissingAdds = mFiles.Count(FileRow.IsAddMissing);

		if (MissingAddsOnly && !HasMissingAdds)
		{
			// The last one was reverted or is back on disk, and its button goes with it. This rebuilds the list.
			MissingAddsOnly = false;
		}
		else
		{
			Rebuild();
		}

		Workspace.RefreshInspector();
	}

	partial void OnFilterChanged(string value) => ApplyFilter();

	partial void OnMissingAddsOnlyChanged(bool value) => ApplyFilter();

	private void ApplyFilter()
	{
		mCollapsedInFilter.Clear();
		Rebuild();
	}

	[RelayCommand]
	private void ClearFilter()
	{
		Filter = "";
		MissingAddsOnly = false;
	}

	/// <summary>The groups collapsed now: a filter has its own, so looking for a file leaves the list as it was.</summary>
	private HashSet<string> Collapsed => IsFiltering ? mCollapsedInFilter : mCollapsed;

	private void Rebuild()
	{
		var selected = SelectedRows.OfType<FileRow>().Select(file => file.Path).ToHashSet();
		var focused = FocusedRow switch { FileRow file => "f:" + file.Path, GroupRow group => "g:" + group.Key, _ => null };

		var opened = mFiles.Where(file => file.Opened is not null).ToList();
		var changeKeys = new List<string> { "default" };
		changeKeys.AddRange(mPending.Select(change => change.Change));
		changeKeys.AddRange(opened.Select(file => file.Opened!.Change).Where(change => !changeKeys.Contains(change)).Distinct());

		var rows = new List<object>();
		var targets = new List<ChangeTarget>();

		var nonEmptyChanges = changeKeys.Count(change => opened.Any(file => file.Opened!.Change == change));

		foreach (var change in changeKeys)
		{
			var pending = mPending.FirstOrDefault(candidate => candidate.Change == change);
			var files = opened.Where(file => file.Opened!.Change == change).OrderBy(file => file.Path, StringComparer.OrdinalIgnoreCase).ToList();
			var description = pending?.Description ?? "";
			var title = change == "default" ? "Default change" : $"{change} · {(description.Length > 0 ? Fmt.FirstLine(description) : "no description")}";
			targets.Add(new ChangeTarget(change, change == "default" ? "Default change" : $"{change} · {Fmt.FirstLine(description)}", description));

			if (change == "default" && files.Count == 0 && mPending.Count > 0)
			{
				continue;
			}

			var draft = mDraftDescriptions.TryGetValue(change, out var saved) ? saved : description;
			var isOpen = mOpenComposers.Contains(change)
				|| mSubmittingChange == change
				|| mGeneratingChange == change
				|| (files.Count > 0 && nonEmptyChanges == 1);
			var group = new GroupRow("change:" + change, title, "\uE8F1", "edit")
			{
				Change = change,
				Shelf = Workspace.Shelves.Of(change),
				Description = draft,
				IsComposerOpen = isOpen,
				IsSubmitting = mSubmittingChange == change,
				IsGenerating = mGeneratingChange == change,
				SubmitProgress = mSubmittingChange == change ? SubmitProgress : 0,
				SubmitStage = mSubmittingChange == change ? SubmitStage : "",
				ResolveCount = files.Count(f => f.NeedsResolve || f.Opened?.NeedsResolve == true),
				MissingAdds = files.Count(FileRow.IsAddMissing),
				OnDescriptionEdited = OnGroupDescriptionEdited,
			};
			AddGroup(rows, group, files,
				files.Count == 0 ? "nothing opened" : $"{files.Count} opened");
		}

		AddGroup(rows, new GroupRow("local:hijacked", "Edited without checkout", "\uE7BA", "hijacked"),
			mFiles.Where(file => file.State == "hijacked").ToList(), "reconcile to open them");
		// A moved file shows once, at its new path; the missing half it pairs with is left out of Missing from disk.
		AddGroup(rows, new GroupRow("local:moved", "Moved on disk", "\uE8DE", "move"),
			mFiles.Where(file => file.State == "untracked" && FileRow.IsMovedOnDisk(file)).ToList(), "reconcile to record the moves");
		AddGroup(rows, new GroupRow("local:missing", "Missing from disk", "\uE74D", "missing"),
			mFiles.Where(file => file.State == "missing" && !FileRow.IsMovedOnDisk(file)).ToList(), "reconcile to delete them");
		AddGroup(rows, new GroupRow("local:untracked", "New files", "\uE710", "untracked"),
			mFiles.Where(file => file.State == "untracked" && !FileRow.IsMovedOnDisk(file)).ToList(), "add them to the depot");

		Rows.Clear();

		foreach (var row in rows)
		{
			Rows.Add(row);
		}

		if (!Targets.SequenceEqual(targets))
		{
			var keepTarget = SubmitTarget?.Change;
			Targets.Clear();

			foreach (var target in targets)
			{
				Targets.Add(target);
			}

			SubmitTarget = Targets.FirstOrDefault(target => target.Change == keepTarget) ?? Targets.FirstOrDefault();
			TakeNewTarget();
		}

		UpdateIsEmpty();
		UpdateSubmitCount();

		mbRebuilding = true;

		try
		{
			SelectedRows.Clear();

			foreach (var row in Rows.OfType<FileRow>().Where(file => selected.Contains(file.Path)))
			{
				SelectedRows.Add(row);
			}

			FocusedRow = Rows.FirstOrDefault(row => row switch
			{
				FileRow file => "f:" + file.Path == focused,
				GroupRow group => "g:" + group.Key == focused,
				_ => false,
			});
		}
		finally
		{
			mbRebuilding = false;
		}
	}

	/// <summary>Marks the pending changes that have a shelf, once the shelves were read.</summary>
	public void ApplyShelves()
	{
		foreach (var group in Rows.OfType<GroupRow>())
		{
			group.Shelf = Workspace.Shelves.Of(group.Change);
		}

		UpdateIsEmpty();
	}

	/// <summary>A change set aside on its shelf keeps the list up even when nothing is opened.</summary>
	private void UpdateIsEmpty()
	{
		IsEmpty = mFiles.Count == 0 && !mPending.Any(change => Workspace.Shelves.Of(change.Change) is not null);
		HasNoMatches = !IsEmpty && IsFiltering && Rows.Count == 0;
	}

	private void TakeNewTarget()
	{
		if (mNewTarget is not null && Targets.FirstOrDefault(target => target.Change == mNewTarget) is { } listed)
		{
			mNewTarget = null;
			SubmitTarget = listed;
		}
	}

	private void AddGroup(List<object> rows, GroupRow group, List<FileStatusDto> files, string subtitle)
	{
		if (files.Count == 0 && group.Change is null)
		{
			return;
		}

		var shown = files;

		if (IsFiltering)
		{
			var words = Filter.Split(' ', StringSplitOptions.RemoveEmptyEntries);
			shown = files.Where(file => (!MissingAddsOnly || FileRow.IsAddMissing(file))
				&& words.All(word => file.Path.Contains(word, StringComparison.OrdinalIgnoreCase))).ToList();

			if (shown.Count == 0)
			{
				return;
			}

			group.Matching = shown.Count;
		}

		group.Count = files.Count;
		group.Subtitle = subtitle;
		group.IsExpanded = !Collapsed.Contains(group.Key);
		rows.Add(group);

		if (group.IsExpanded)
		{
			rows.AddRange(shown.Select(file => new FileRow(file)));
		}
	}

	[RelayCommand]
	private void ToggleGroup(GroupRow group)
	{
		if (!Collapsed.Remove(group.Key))
		{
			Collapsed.Add(group.Key);
		}

		Rebuild();
	}

	[RelayCommand]
	private void ToggleComposer(GroupRow group)
	{
		if (group.Change is not { } change)
		{
			return;
		}

		if (!mOpenComposers.Remove(change))
		{
			mOpenComposers.Add(change);
			group.IsComposerOpen = true;
			SubmitTarget = Targets.FirstOrDefault(target => target.Change == change) ?? SubmitTarget;
		}
		else
		{
			group.IsComposerOpen = false;
		}
	}

	private void OnGroupDescriptionEdited(string change, string text)
	{
		mDraftDescriptions[change] = text;

		if ((SubmitTarget?.Change ?? "default") == change && Description != text)
		{
			Description = text;
		}

		if (change != "default")
		{
			SchedulePersistDescription(change, text);
		}
	}

	private void SchedulePersistDescription(string change, string text)
	{
		if (mDescriptionSaveTimers.TryGetValue(change, out var existing))
		{
			existing.Cancel();
			existing.Dispose();
		}

		var cts = new CancellationTokenSource();
		mDescriptionSaveTimers[change] = cts;
		_ = PersistDescriptionAfterDelayAsync(change, text, cts);
	}

	private async Task PersistDescriptionAfterDelayAsync(string change, string text, CancellationTokenSource cts)
	{
		try
		{
			await Task.Delay(600, cts.Token);
			var current = mPending.FirstOrDefault(p => p.Change == change)?.Description ?? "";
			if (string.Equals(current, text, StringComparison.Ordinal))
			{
				return;
			}

			await Workspace.Call<PendingChangeDto>("ws.change.edit", new { change, description = text }, cancel: cts.Token);
			for (var i = 0; i < mPending.Count; i++)
			{
				if (mPending[i].Change == change)
				{
					mPending[i] = mPending[i] with { Description = text };
				}
			}
		}
		catch (OperationCanceledException)
		{
		}
		catch (CoreException)
		{
		}
	}

	private async Task FlushPendingDescriptionAsync(string change)
	{
		if (change == "default" || !mDraftDescriptions.TryGetValue(change, out var draft))
		{
			return;
		}

		if (mDescriptionSaveTimers.Remove(change, out var cts))
		{
			cts.Cancel();
			cts.Dispose();
		}

		var current = mPending.FirstOrDefault(p => p.Change == change)?.Description ?? "";
		if (!string.Equals(current, draft, StringComparison.Ordinal))
		{
			try
			{
				await Workspace.Call<PendingChangeDto>("ws.change.edit", new { change, description = draft });
			}
			catch (CoreException)
			{
			}
		}
	}

	/// <summary>Moves opened files into another pending change (used by drag-and-drop and Move to menu).</summary>
	public Task MoveFilesToChangeAsync(string[] paths, string targetChange) =>
		paths.Length > 0
			? Workspace.RunFileOpAsync("ws.reopen", new { paths, change = targetChange }, $"move to {targetChange}")
			: Task.CompletedTask;

	private GroupRow? FindChangeGroup(string change) => Rows.OfType<GroupRow>().FirstOrDefault(group => group.Change == change);

	[RelayCommand]
	private void DeleteUntracked()
	{
		var paths = SelectedPaths(file => file.State == "untracked" && !file.IsMoved);

		if (paths.Length == 0)
		{
			return;
		}

		var message = paths.Length == 1
			? $"Delete {paths[0]} from disk? This can't be undone."
			: $"Delete {paths.Length} untracked files from disk? This can't be undone.";

		Workspace.Main.ShowDialog(new ConfirmDialogViewModel(Workspace.Main, "Delete untracked files", message, "Delete", danger: true, async () =>
		{
			var deleted = 0;

			await Workspace.Main.RunAsync("Deleting files", () =>
			{
				foreach (var relative in paths)
				{
					var full = System.IO.Path.Combine(Workspace.Root, relative);

					if (File.Exists(full))
					{
						File.Delete(full);
						deleted++;
					}
				}

				Workspace.Main.Toast("success", $"Deleted {deleted} file(s)");
				return Task.CompletedTask;
			}, "Couldn't delete files");

			await Workspace.AfterChangeAsync();
		}));
	}

	[RelayCommand]
	private Task Revert()
	{
		var selected = SelectedFiles().Where(file => file.IsOpened).ToList();
		var paths = selected.Select(file => file.Path).Distinct().ToArray();

		if (paths.Length == 0)
		{
			return Task.CompletedTask;
		}

		// With nothing on disk to lose or to keep, there is nothing to ask.
		if (!Workspace.Main.Settings.Current.ConfirmRevert || selected.All(file => file.IsMissingAdd))
		{
			return Workspace.RunFileOpAsync("ws.revert", new { paths }, "revert");
		}

		var hasAdds = selected.Any(file => file.Kind == "add" && !file.IsMissingAdd);
		var edits = selected.Count(file => file.Kind is "edit" or "move" or "delete");
		var message = edits > 0
			? $"Revert {paths.Length} file(s)? Local edits to {edits} of them will be replaced with their have revision. This can't be undone."
			: $"Revert {paths.Length} file(s)? Added files stay on disk unless you check Delete newly added files.";

		Workspace.Main.ShowDialog(new RevertDialogViewModel(Workspace.Main, "Revert files", message, hasAdds, edits > 0,
			(keep, deleteAdded) => Workspace.RunFileOpAsync("ws.revert", new { paths, keep, deleteAdded }, "revert")));
		return Task.CompletedTask;
	}

	[RelayCommand]
	private Task RevertGroup(GroupRow group)
	{
		if (group.Change is not { } change)
		{
			return Task.CompletedTask;
		}

		var files = mFiles.Where(f => f.Opened?.Change == change).ToList();
		if (files.Count == 0)
		{
			return Task.CompletedTask;
		}

		var hasAdds = files.Any(f => f.Opened?.Action == "add");
		var hasEdits = files.Any(f => f.Opened?.Action is not "add");
		Workspace.Main.ShowDialog(new RevertDialogViewModel(Workspace.Main,
			$"Revert all in {change}",
			$"Revert all {files.Count} file(s) in {change}?",
			hasAdds, hasEdits,
			(keep, deleteAdded) => Workspace.RunFileOpAsync("ws.revert", new { change, keep, deleteAdded }, "revert")));
		return Task.CompletedTask;
	}

	[RelayCommand]
	private Task RevertUnchangedGroup(GroupRow group) =>
		group.Change is { } change
			? Workspace.RunFileOpAsync("ws.revert", new { change, unchanged = true }, "revert unchanged")
			: Task.CompletedTask;

	/// <summary>Closes the files opened for add that aren't on disk, in one pending change or, with no group, in all.</summary>
	[RelayCommand]
	private Task RevertMissingAdds(GroupRow? group)
	{
		var paths = mFiles.Where(file => FileRow.IsAddMissing(file) && (group is null || file.Opened!.Change == group.Change))
			.Select(file => file.Path)
			.ToArray();

		if (paths.Length == 0)
		{
			Workspace.Main.Toast("info", "Nothing to revert", "Every file opened for add is on disk.");
			return Task.CompletedTask;
		}

		return Workspace.RunFileOpAsync("ws.revert", new { paths }, "revert");
	}

	[RelayCommand]
	private Task ResolveGroup(GroupRow group)
	{
		if (group.Change is not { } change)
		{
			return Task.CompletedTask;
		}

		var paths = mFiles.Where(f => f.Opened?.Change == change && (f.NeedsResolve || f.Opened?.NeedsResolve == true))
			.Select(f => f.Path)
			.ToArray();
		return paths.Length > 0 ? Workspace.MergeAsync(paths) : Task.CompletedTask;
	}

	[RelayCommand]
	private void ChangeFileType()
	{
		var selected = SelectedFiles().Where(f => f.IsOpened).ToList();
		if (selected.Count == 0)
		{
			return;
		}

		var paths = selected.Select(f => f.Path).Distinct().ToArray();
		Workspace.Main.ShowDialog(new FileTypeDialogViewModel(Workspace.Main, Workspace, paths, selected[0].Type));
	}

	[RelayCommand]
	private void RenameMove()
	{
		if (SelectedFiles().FirstOrDefault() is { } file)
		{
			Workspace.Main.ShowDialog(new MoveDialogViewModel(Workspace.Main, Workspace, file.Path, keepLocal: false));
		}
	}

	[RelayCommand]
	private void LinkAsMove()
	{
		var files = SelectedFiles().ToList();
		var missing = files.FirstOrDefault(f => f.State == "missing");
		var untracked = files.FirstOrDefault(f => f.State == "untracked");
		var source = missing?.Path ?? files.FirstOrDefault()?.Path ?? "";
		if (source.Length == 0)
		{
			return;
		}

		Workspace.Main.ShowDialog(new MoveDialogViewModel(Workspace.Main, Workspace, source, keepLocal: true, initialTarget: untracked?.Path));
	}

	[RelayCommand]
	private void Annotate()
	{
		if (SelectedFiles().FirstOrDefault() is { } file)
		{
			Workspace.InspectAnnotate(file.HistoryPath);
		}
	}

	[RelayCommand]
	private void OpenExternal()
	{
		if (SelectedFiles().FirstOrDefault() is { } file)
		{
			Workspace.Main.Host?.OpenExternal(System.IO.Path.Combine(Workspace.Root, file.Path.Replace('/', System.IO.Path.DirectorySeparatorChar)));
		}
	}

	[RelayCommand]
	private async Task CopyDepotPath()
	{
		if (Workspace.Main.Host is { } host)
		{
			await host.CopyAsync(string.Join(Environment.NewLine, SelectedPaths().Select(p => $"{Workspace.Stream}/{p}")));
		}
	}

	[RelayCommand]
	private async Task CopyLocalPath()
	{
		if (Workspace.Main.Host is { } host)
		{
			await host.CopyAsync(string.Join(Environment.NewLine,
				SelectedPaths().Select(p => System.IO.Path.Combine(Workspace.Root, p.Replace('/', System.IO.Path.DirectorySeparatorChar)))));
		}
	}

	[RelayCommand]
	private void CancelSubmit() => mSubmitCts?.Cancel();

	[RelayCommand]
	private Task RevertUnchanged() => Workspace.RunFileOpAsync("ws.revert", new { paths = Array.Empty<string>(), unchanged = true }, "revert unchanged");

	[RelayCommand]
	private Task Lock() => Workspace.RunFileOpAsync("ws.lock", new { paths = SelectedPaths(file => file.IsOpened) }, "lock");

	[RelayCommand]
	private Task Unlock() => Workspace.RunFileOpAsync("ws.unlock", new { paths = SelectedPaths(file => file.IsOpened) }, "unlock");

	[RelayCommand]
	private async Task Resolve(string mode)
	{
		var paths = SelectedPaths(file => file.NeedsResolve);
		string[] conflicts = [];

		await Workspace.Main.RunAsync("Resolving", async () =>
		{
			var result = await Workspace.Call<ResolveDto>("ws.resolve", new { paths, mode });
			var files = result.Files ?? [];
			var resolved = files.Count(file => file.Outcome == "resolved");
			conflicts = [.. files.Where(file => file.Outcome == "conflicts").Select(file => file.Path)];
			var other = files.FirstOrDefault(file => file.Outcome is not ("resolved" or "conflicts"));

			// Files with conflicts open to be merged, which says enough.
			if (other is not null || conflicts.Length == 0 || resolved > 0)
			{
				Workspace.Main.Toast(other is null ? "success" : "warning",
					files.Count == 0 ? "Nothing needed resolving" : $"Resolved {resolved} of {files.Count} file(s)",
					other is null ? "" : $"{other.Path}: {other.Detail}");
			}
		});
		await Workspace.AfterChangeAsync();
		await Workspace.MergeAsync(conflicts);
	}

	/// <summary>Merges the selected files that need resolve in a window.</summary>
	[RelayCommand]
	private Task Merge() => Workspace.MergeAsync(SelectedPaths(file => file.NeedsResolve));

	/// <summary>Opens the focused file against its base in a compare window.</summary>
	[RelayCommand]
	private Task Compare() => SelectedFiles().FirstOrDefault() is { } file ? OpenAsync(file, merge: false) : Task.CompletedTask;

	/// <summary>What a double-click does: merges a file that needs resolve, and compares any other with its base.</summary>
	public Task OpenAsync(FileRow file, bool merge = true) => merge && file.NeedsResolve
		? Workspace.MergeAsync([file.Path])
		: Workspace.OpenDiffAsync(() => Workspace.Versions.CompareLocalAsync(file.Status));

	[RelayCommand]
	private void Add()
	{
		var paths = SelectedPaths(file => file.State == "untracked" && !file.IsMoved);

		if (paths.Length > 0)
		{
			Workspace.ChooseChange(WorkspaceViewModel.NameFiles("Add", paths), "Add", change => Workspace.AddToChangeAsync(paths, change));
		}
	}

	[RelayCommand]
	private void ReconcileSelection()
	{
		var shown = SelectedPaths(file => !file.IsOpened);

		if (shown.Length == 0)
		{
			return;
		}

		// Reconcile pairs a move only when both its paths are given, and the list shows just the new one.
		var paths = SelectedFiles()
			.Where(file => !file.IsOpened)
			.SelectMany(file => new[] { file.Path, file.Status.MoveSource, file.Status.MoveTarget })
			.Where(path => path.Length > 0)
			.Distinct()
			.ToArray();

		Workspace.ChooseChange(WorkspaceViewModel.NameFiles("Reconcile", shown), "Reconcile", async change =>
		{
			await Workspace.Main.RunAsync("Reconciling", async () =>
			{
				var result = await Workspace.Call<ReconcileDto>("ws.reconcile", new { paths, change });
				Workspace.Main.Toast("success", $"Opened {result.Opened} file(s)",
					result.Refused is { Count: > 0 } refused ? $"{refused.Count} refused: {refused[0].Detail}" : "");
			});
			await Workspace.AfterChangeAsync();
		});
	}

	[RelayCommand]
	private Task MoveTo(ChangeTarget target) =>
		Workspace.RunFileOpAsync("ws.reopen", new { paths = SelectedPaths(file => file.IsOpened), change = target.Change }, $"move to {target.Change}");

	[RelayCommand]
	private void NewChange()
	{
		var paths = SelectedPaths(file => file.IsOpened);
		Workspace.Main.ShowDialog(new PromptDialogViewModel(Workspace.Main, "New pending change", "Description", "", "Create",
			async description =>
			{
				var created = await Workspace.Call<PendingChangeDto>("ws.change.new", new { description });

				if (paths.Length > 0)
				{
					await Workspace.Call<OpeningDto>("ws.reopen", new { paths, change = created.Change });
				}

				Workspace.Main.Toast("success", $"Made {created.Change}", paths.Length > 0 ? $"Moved {paths.Length} file(s) into it" : "");
				mNewTarget = created.Change;
				TakeNewTarget();

				// The change is made, so the dialog closes without waiting for the workspace to be scanned.
				_ = Workspace.RefreshStatusAsync();
			}, multiline: true));
	}

	[RelayCommand]
	private void EditChange(GroupRow group)
	{
		if (group.Change is not { } change || change == "default")
		{
			return;
		}

		var current = mPending.FirstOrDefault(pending => pending.Change == change)?.Description ?? "";
		Workspace.Main.ShowDialog(new PromptDialogViewModel(Workspace.Main, $"Describe {change}", "Description", current, "Save",
			async description =>
			{
				await Workspace.Call<PendingChangeDto>("ws.change.edit", new { change, description });
				mDraftDescriptions.Remove(change);
				_ = Workspace.RefreshStatusAsync();
			}, multiline: true));
	}

	/// <summary>Opened files to shelve from one pending change.</summary>
	private sealed record ShelveWork(string Change, string[] Paths);

	[RelayCommand]
	private void Shelve() => ShelveSelection(revert: false);

	[RelayCommand]
	private void ShelveAndRevert() => ShelveSelection(revert: true);

	[RelayCommand]
	private void ShelveGroup(GroupRow group) => ShelveChange(group.Change, revert: false);

	[RelayCommand]
	private void ShelveAndRevertGroup(GroupRow group) => ShelveChange(group.Change, revert: true);

	/// <summary>Shelves the files of the change the submit box is on.</summary>
	public void ShelveTarget(bool revert) => ShelveChange(SubmitTarget?.Change, revert);

	private void ShelveSelection(bool revert) => AskToShelve([.. SelectedFiles()
		.Where(file => file.IsOpened)
		.GroupBy(file => file.Change!)
		.Select(group => new ShelveWork(group.Key, [.. group.SelectMany(WithOtherHalf).Distinct()]))], revert);

	private void ShelveChange(string? change, bool revert)
	{
		var paths = mFiles.Where(file => file.Opened?.Change == change).Select(file => file.Path).ToArray();

		if (change is null || paths.Length == 0)
		{
			Workspace.Main.Toast("info", "Nothing to shelve", "Open files in the change first.");
			return;
		}

		AskToShelve([new ShelveWork(change, paths)], revert);
	}

	/// <summary>A file's path and, for an opened move, that of its other half, which a shelf keeps with it.</summary>
	private static IEnumerable<string> WithOtherHalf(FileRow file) =>
		new[] { file.Path, file.Status.Opened?.MoveSource ?? "", file.Status.Opened?.MoveTarget ?? "" }.Where(path => path.Length > 0);

	/// <summary>Shelves files, after asking for a description when some are in the default change, which has no shelf: they
	/// move to a new change first.</summary>
	private void AskToShelve(List<ShelveWork> work, bool revert)
	{
		if (work.FirstOrDefault(one => one.Change == "default") is not { } unnamed)
		{
			_ = ShelveAsync(work, "", revert);
			return;
		}

		var draft = SubmitTarget?.Change == "default" ? Description : mDraftDescriptions.GetValueOrDefault("default", "");
		Workspace.Main.ShowDialog(new PromptDialogViewModel(Workspace.Main,
			$"{WorkspaceViewModel.NameFiles("Shelve", unnamed.Paths)}{(revert ? " and revert" : "")}", "Description", draft, revert ? "Shelve and revert" : "Shelve",
			description =>
			{
				_ = ShelveAsync(work, description, revert);
				return Task.CompletedTask;
			}, multiline: true, "A shelf belongs to a numbered pending change, so files in the default change move into a new one with this description."));
	}

	private async Task ShelveAsync(List<ShelveWork> work, string description, bool revert)
	{
		foreach (var (change, paths) in work)
		{
			await FlushPendingDescriptionAsync(change);
			await Workspace.Main.RunAsync("Shelving", async () =>
			{
				var result = await Workspace.Call<ShelveDto>("ws.shelve", new { change, paths, description, revert });
				var upload = result.Upload ?? new UploadDto();
				Workspace.Main.Toast("success", $"Shelved {Fmt.Files(result.Shelved)} on {result.Shelf}",
					result.Reverted > 0 ? $"Reverted here. Unshelve {result.Shelf} to get {(result.Reverted == 1 ? "it" : "them")} back."
						: $"{upload.Chunks} chunk(s), {Fmt.Bytes(upload.Wire)} uploaded");

				if (result.Created && !revert)
				{
					// The files are in the new change now, so that is the one to submit.
					mNewTarget = result.Shelf;
				}
			}, "Couldn't shelve");
		}

		await Workspace.AfterChangeAsync();
	}

	[RelayCommand]
	private void ShowShelf(GroupRow group)
	{
		if (group.Shelf is { } shelf)
		{
			Workspace.Shelves.Show(shelf.Change);
		}
	}

	[RelayCommand]
	private void UnshelveGroup(GroupRow group)
	{
		if (group.Shelf is { } shelf)
		{
			Workspace.Shelves.AskToUnshelve(shelf);
		}
	}

	[RelayCommand]
	private void DeleteShelf(GroupRow group)
	{
		if (group.Shelf is { } shelf)
		{
			Workspace.Shelves.AskToDelete(shelf);
		}
	}

	[RelayCommand]
	private async Task DeleteChange(GroupRow group)
	{
		if (group.Change is not { } change || change == "default")
		{
			return;
		}

		if (group.Count > 0)
		{
			Workspace.Main.Toast("info", $"{change} still has files", "Move or revert them first.");
			return;
		}

		if (group.Shelf is { } shelf)
		{
			Workspace.Shelves.AskToDelete(shelf, and_change: true);
			return;
		}

		await Workspace.Main.RunAsync("Deleting change", () => Workspace.Call<JsonElement>("ws.change.delete", new { change }));
		await Workspace.RefreshStatusAsync();
	}

	[RelayCommand(AllowConcurrentExecutions = true)]
	private Task GenerateDescription() => GenerateDescriptionForChangeAsync(SubmitTarget?.Change ?? "default");

	[RelayCommand(AllowConcurrentExecutions = true)]
	private Task GenerateDescriptionFor(GroupRow group) =>
		group.Change is { } change ? GenerateDescriptionForChangeAsync(change) : Task.CompletedTask;

	private async Task GenerateDescriptionForChangeAsync(string change)
	{
		if (IsGenerating)
		{
			mGenerateCts?.Cancel();
			return;
		}

		if (IsSubmitting)
		{
			return;
		}

		mOpenComposers.Add(change);
		var files = mFiles
			.Where(file => file.Opened?.Change == change)
			.OrderBy(file => file.Path, StringComparer.OrdinalIgnoreCase)
			.ToList();

		if (files.Count == 0)
		{
			Workspace.Main.Toast("info", "Nothing to describe", "Open or add files in this change first.");
			return;
		}

		var apiKey = Workspace.Main.Settings.GetEffectiveApiKey(out _);

		if (DescriptionGenerator.ResolveBackend(Workspace.Main.Settings.Current, apiKey, out _) is null)
		{
			PromptForAiSetup();
			return;
		}

		using var cts = new CancellationTokenSource();
		mGenerateCts = cts;
		mGeneratingChange = change;
		IsGenerating = true;

		if (FindChangeGroup(change) is { } startingGroup)
		{
			startingGroup.IsComposerOpen = true;
			startingGroup.IsGenerating = true;
		}

		var previousActivity = Workspace.Main.Activity;
		Workspace.Main.Activity = "Generating description…";

		try
		{
			var recent = Workspace.History.StreamChanges.Select(item => item.Summary).Where(summary => summary.Length > 0).Take(5).ToList();
			var context = await DescriptionGenerator.BuildContextAsync(
				Workspace.Root,
				Workspace.Stream,
				files,
				recent,
				async (path, cancel) =>
				{
					try
					{
						return await Workspace.Call<DiffDto>("ws.diff", new { path, change = 0, context = 3 }, cancel: cancel);
					}
					catch (CoreException) when (!cancel.IsCancellationRequested)
					{
						return null;
					}
				},
				cts.Token);

			var generated = await DescriptionGenerator.GenerateAsync(Workspace.Main.Settings, context, cts.Token);

			if (!cts.IsCancellationRequested)
			{
				mDraftDescriptions[change] = generated.Text;

				if ((SubmitTarget?.Change ?? "default") == change)
				{
					Description = generated.Text;
				}

				if (FindChangeGroup(change) is { } finishedGroup)
				{
					finishedGroup.Description = generated.Text;
				}

				Workspace.Main.Toast("success", "Generated description", $"with {generated.Backend}");
			}
		}
		catch (OperationCanceledException)
		{
			// User canceled or switched target; leave Description untouched.
		}
		catch (DescriptionGenerationException exception)
		{
			if (exception.NeedsSetup)
			{
				PromptForAiSetup();
			}
			else
			{
				Workspace.Main.Toast("error", "Couldn't generate description", exception.Message);
			}
		}
		catch (Exception exception)
		{
			Workspace.Main.Toast("error", "Couldn't generate description", exception.Message);
		}
		finally
		{
			if (ReferenceEquals(mGenerateCts, cts))
			{
				mGenerateCts = null;
			}

			mGeneratingChange = null;
			IsGenerating = false;

			if (FindChangeGroup(change) is { } doneGroup)
			{
				doneGroup.IsGenerating = false;
			}

			if (Workspace.Main.BusyCount == 0 && Workspace.Main.Activity == "Generating description…")
			{
				Workspace.Main.Activity = previousActivity == "Generating description…" ? "Ready" : previousActivity;
			}
		}
	}

	private void PromptForAiSetup() => Workspace.Main.OpenAiSettings(() =>
	{
		var key = Workspace.Main.Settings.GetEffectiveApiKey(out _);

		if (DescriptionGenerator.ResolveBackend(Workspace.Main.Settings.Current, key, out _) is not null)
		{
			_ = GenerateDescription();
		}
	});

	[RelayCommand]
	private void OpenAiSettings() => Workspace.Main.OpenAiSettings();

	[RelayCommand]
	private Task Submit() => CanSubmit ? SubmitForChangeAsync(SubmitTarget?.Change ?? "default", Description.Trim(), keepUnchanged: false, reopenAfter: false) : Task.CompletedTask;

	[RelayCommand]
	private Task SubmitGroup(GroupRow group) =>
		group.Change is { } change && group.CanSubmit ? SubmitForChangeAsync(change, group.Description.Trim(), group.KeepUnchanged, group.ReopenAfterSubmit) : Task.CompletedTask;

	private async Task SubmitForChangeAsync(string change, string description, bool keepUnchanged, bool reopenAfter)
	{
		if (IsSubmitting || description.Length == 0)
		{
			return;
		}

		IReadOnlyList<string> lost = [];

		if (!await Workspace.Main.RunAsync("Checking the shelf", async () => lost = await FindOnlyShelvedAsync(change), "Couldn't check the change's shelf"))
		{
			return;
		}

		if (lost.Count == 0)
		{
			await SubmitChangeAsync(change, description, keepUnchanged, reopenAfter);
			return;
		}

		Workspace.Main.ShowDialog(new ConfirmDialogViewModel(Workspace.Main, $"Submit {change} without all of its shelf?",
			$"Submitting {change} deletes its shelf, and {Fmt.Names(lost)} {(lost.Count == 1 ? "is" : "are")} only there, not opened in the change. " +
			"To keep what is on the shelf, cancel and unshelve first.",
			"Submit anyway", danger: true, () =>
			{
				_ = SubmitChangeAsync(change, description, keepUnchanged, reopenAfter);
				return Task.CompletedTask;
			}));
	}

	/// <summary>The files on a pending change's shelf that aren't opened in it, which submitting the change would lose.</summary>
	private async Task<IReadOnlyList<string>> FindOnlyShelvedAsync(string change)
	{
		if (Workspace.Shelves.Of(change) is not { } shelf)
		{
			return [];
		}

		try
		{
			var opened = mFiles.Where(file => file.Opened?.Change == change).Select(file => file.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
			return [.. (await Workspace.Shelves.ReadFilesAsync(shelf)).Select(file => file.Path).Where(path => !opened.Contains(path))];
		}
		catch (CoreException exception) when (exception.Code == "NotFound")
		{
			// The shelf was deleted since the list was read.
			return [];
		}
	}

	private async Task SubmitChangeAsync(string change, string description, bool keepUnchanged, bool reopenAfter)
	{
		if (IsSubmitting)
		{
			return;
		}

		mSubmitCts?.Cancel();
		using var cts = new CancellationTokenSource();
		mSubmitCts = cts;
		mSubmittingChange = change;
		IsSubmitting = true;
		SubmitProgress = 0.05;
		SubmitStage = "Chunking files…";

		if (FindChangeGroup(change) is { } startingGroup)
		{
			startingGroup.IsSubmitting = true;
			startingGroup.SubmitProgress = SubmitProgress;
			startingGroup.SubmitStage = SubmitStage;
		}

		var ok = false;
		string[] reopenPaths = [];

		try
		{
			ok = await Workspace.Main.RunAsync("Submitting", async () =>
			{
				var result = await Workspace.Call<SubmitDto>("ws.submit", new { change, description, keepUnchanged }, OnSubmitProgress, cts.Token);
				var upload = result.Upload ?? new UploadDto();
				if (reopenAfter)
				{
					reopenPaths = [.. (result.Files ?? []).Where(f => f.Action is not ("delete" or "movedelete")).Select(f => f.Path)];
				}
				Workspace.Main.Toast("success", $"Submitted @{result.Change}",
					$"{result.Files?.Count ?? 0} file(s) · {upload.Chunks} chunk(s), {Fmt.Bytes(upload.Wire)} uploaded");
			}, "Submit failed");
		}
		catch (OperationCanceledException)
		{
			Workspace.Main.Toast("info", "Submit cancelled");
		}
		finally
		{
			if (ReferenceEquals(mSubmitCts, cts))
			{
				mSubmitCts = null;
			}
			if (FindChangeGroup(change) is { } doneGroup)
			{
				doneGroup.IsSubmitting = false;
				doneGroup.SubmitStage = "";
			}

			mSubmittingChange = null;
			IsSubmitting = false;
			SubmitStage = "";
		}

		if (ok)
		{
			mDraftDescriptions.Remove(change);
			mOpenComposers.Remove(change);

			if ((SubmitTarget?.Change ?? "default") == change)
			{
				Description = "";
			}

			if (reopenPaths.Length > 0)
			{
				await Workspace.CheckoutFilesAsync(reopenPaths, "default");
			}
		}

		await Workspace.AfterChangeAsync();

		if (Workspace.History.IsLoaded)
		{
			await Workspace.History.LoadAsync();
		}
	}

	private void OnSubmitProgress(JsonElement progress)
	{
		var stage = progress.GetProperty("stage").GetString();
		var files = progress.GetProperty("files").GetInt32();
		var missing = progress.GetProperty("missing").GetInt64();
		Dispatcher.UIThread.Post(() =>
		{
			(SubmitProgress, SubmitStage) = stage switch
			{
				"chunked" => (0.35, $"Chunked {files} file(s); asking what the server lacks…"),
				"begun" => (0.5, missing == 0 ? "The server has every chunk" : $"Uploading {missing} chunk(s)…"),
				"uploaded" => (0.85, "Committing…"),
				"committed" => (1.0, "Committed"),
				_ => (SubmitProgress, SubmitStage),
			};

			if (mSubmittingChange is { } change && FindChangeGroup(change) is { } group)
			{
				group.SubmitProgress = SubmitProgress;
				group.SubmitStage = SubmitStage;
			}

			Workspace.Main.Activity = SubmitStage;
		});
	}

	[RelayCommand]
	private async Task CopyPath()
	{
		if (Workspace.Main.Host is { } host)
		{
			await host.CopyAsync(string.Join(Environment.NewLine, SelectedPaths()));
		}
	}

	[RelayCommand]
	private void Reveal()
	{
		if (SelectedFiles().FirstOrDefault() is { } file)
		{
			Workspace.Main.Host?.Reveal(System.IO.Path.Combine(Workspace.Root, file.Path));
		}
	}

	[RelayCommand]
	private void ShowFileHistory()
	{
		if (SelectedFiles().FirstOrDefault() is { } file)
		{
			Workspace.History.ShowPath(file.HistoryPath, folder: false, open_newest: true);
		}
	}
}
