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

	[ObservableProperty]
	public partial int Count { get; set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(Chevron))]
	public partial bool IsExpanded { get; set; } = true;

	public string Chevron => IsExpanded ? "\uE70D" : "\uE76C";

	/// <summary>The pending change, default or p31, when the group is one.</summary>
	public string? Change { get; init; }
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
	public string State => Status.State;
	public string TypeName => Type.Name;
	public bool IsExclusive => Type.Exclusive;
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
	private readonly Dictionary<string, string> mDraftDescriptions = [];
	private List<PendingChangeDto> mPending = [];
	private CancellationTokenSource? mGenerateCts;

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

	public FileRow? FindFile(string path) => Rows.OfType<FileRow>().FirstOrDefault(row => row.Path == path);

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
		SubmitCount = Rows.OfType<FileRow>().Count(file => file.Change == change)
			+ (mCollapsed.Contains("change:" + change) ? CountCollapsed(change) : 0);
	}

	private List<FileStatusDto> mFiles = [];

	private int CountCollapsed(string change) => mFiles.Count(file => file.Opened?.Change == change);

	/// <summary>Rebuilds the list from a status, keeping the selection, the focus and what is collapsed.</summary>
	public void Apply(StatusDto status)
	{
		mFiles = status.Files ?? [];
		mPending = status.Changes ?? [];
		Rebuild();
	}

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

			AddGroup(rows, new GroupRow("change:" + change, title, "\uE8F1", "edit") { Change = change }, files,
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
		IsEmpty = mFiles.Count == 0;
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

		Workspace.RefreshInspector();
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

		group.Count = files.Count;
		group.Subtitle = subtitle;
		group.IsExpanded = !mCollapsed.Contains(group.Key);
		rows.Add(group);

		if (group.IsExpanded)
		{
			rows.AddRange(files.Select(file => new FileRow(file)));
		}
	}

	[RelayCommand]
	private void ToggleGroup(GroupRow group)
	{
		if (!mCollapsed.Remove(group.Key))
		{
			mCollapsed.Add(group.Key);
		}

		Rebuild();
	}

	[RelayCommand]
	private async Task Revert()
	{
		var paths = SelectedPaths(file => file.IsOpened);

		if (paths.Length == 0)
		{
			return;
		}

		var edits = SelectedFiles().Count(file => file.IsOpened && file.Kind is "edit" or "move");
		var message = edits > 0
			? $"Revert {paths.Length} file(s)? Local edits to {edits} of them will be replaced with their have revision. This can't be undone."
			: $"Revert {paths.Length} file(s)? Added files stay on disk, untracked.";

		Workspace.Main.ShowDialog(new ConfirmDialogViewModel(Workspace.Main, "Revert files", message, "Revert", danger: edits > 0,
			() => Workspace.RunFileOpAsync("ws.revert", new { paths }, "revert")));
	}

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

		await Workspace.Main.RunAsync("Deleting change", () => Workspace.Call<JsonElement>("ws.change.delete", new { change }));
		await Workspace.RefreshStatusAsync();
	}

	[RelayCommand(AllowConcurrentExecutions = true)]
	private async Task GenerateDescription()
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

		var change = SubmitTarget?.Change ?? "default";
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
		IsGenerating = true;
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

			if (!cts.IsCancellationRequested && (SubmitTarget?.Change ?? "default") == change)
			{
				Description = generated.Text;
				mDraftDescriptions[change] = generated.Text;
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

			IsGenerating = false;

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
	private async Task Submit()
	{
		if (!CanSubmit)
		{
			return;
		}

		var change = SubmitTarget?.Change ?? "default";
		IsSubmitting = true;
		SubmitProgress = 0.05;
		SubmitStage = "Chunking files…";
		var ok = false;

		try
		{
			ok = await Workspace.Main.RunAsync("Submitting", async () =>
			{
				var result = await Workspace.Call<SubmitDto>("ws.submit", new { change, description = Description.Trim() }, OnSubmitProgress);
				var upload = result.Upload ?? new UploadDto();
				Workspace.Main.Toast("success", $"Submitted change {result.Change}",
					$"{result.Files?.Count ?? 0} file(s) · {upload.Chunks} chunk(s), {Fmt.Bytes(upload.Wire)} uploaded");
			}, "Submit failed");
		}
		finally
		{
			IsSubmitting = false;
			SubmitStage = "";
		}

		if (ok)
		{
			mDraftDescriptions.Remove(change);
			Description = "";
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
