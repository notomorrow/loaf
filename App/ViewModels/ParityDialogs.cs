using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Loaf.Bridge;
using Loaf.Services;

namespace Loaf.ViewModels;

/// <summary>Rename or move a file or folder, optionally linking an already-moved pair on disk (-k).</summary>
public sealed partial class MoveDialogViewModel : DialogViewModel
{
	private readonly WorkspaceViewModel mWorkspace;

	public MoveDialogViewModel(MainViewModel main, WorkspaceViewModel workspace, string sourcePath, bool keepLocal = false, string? initialTarget = null)
		: base(main)
	{
		mWorkspace = workspace;
		Source = sourcePath;
		Target = initialTarget ?? sourcePath;
		KeepLocal = keepLocal;
		Choices = [.. workspace.Changes.Targets.Select(t => new ChangeChoice(t.Change, t.Title))];
		SelectedChange = Choices.FirstOrDefault(c => c.Change == workspace.LastOpenChange) ?? Choices.FirstOrDefault();
	}

	public override string Title => KeepLocal ? "Link moved file" : "Rename / Move";
	public override string Subtitle => KeepLocal
		? "Record that a file was moved outside Crumb without touching the files on disk."
		: "Moves the file on disk and opens a move-delete / move-add pair in the selected changelist.";
	public override string PrimaryText => KeepLocal ? "Link move" : "Move";
	public override double Width => 520;

	public string Source { get; }
	public List<ChangeChoice> Choices { get; }

	[ObservableProperty]
	public partial string Target { get; set; }

	[ObservableProperty]
	public partial ChangeChoice? SelectedChange { get; set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(Title), nameof(Subtitle), nameof(PrimaryText))]
	public partial bool KeepLocal { get; set; }

	protected override async Task<bool> RunAsync()
	{
		var target = Target.Trim().Replace('\\', '/');
		if (target.Length == 0)
		{
			Error = "Enter a destination path.";
			return false;
		}

		if (string.Equals(target, Source, StringComparison.Ordinal))
		{
			Error = "The destination path must be different from the source.";
			return false;
		}

		var change = SelectedChange?.Change ?? "default";
		mWorkspace.LastOpenChange = change;
		await mWorkspace.RunFileOpAsync("ws.move", new { source = Source, target, change, keepLocal = KeepLocal }, "move");
		return true;
	}
}

public sealed partial class ReconcileRowViewModel(ReconcilePlanDto plan) : ViewModelBase
{
	public ReconcilePlanDto Plan { get; } = plan;
	public string Path => Plan.Path;
	public string Action => Plan.Action;
	public string Label => Plan.Action switch
	{
		"edit" => "MODIFIED",
		"add" => "NEW",
		"delete" => "MISSING",
		"moveadd" => "MOVED",
		_ => Plan.Action.ToUpperInvariant(),
	};

	public string Kind => Plan.Action switch
	{
		"edit" => "hijacked",
		"add" => "add",
		"delete" => "delete",
		"moveadd" => "move",
		_ => "unchanged",
	};

	public string Detail => Plan.Action == "moveadd" && Plan.MoveSource.Length > 0
		? $"from {Plan.MoveSource}"
		: Plan.Type?.Name ?? "";

	[ObservableProperty]
	public partial bool IsChecked { get; set; } = true;
}

/// <summary>P4V-style Reconcile Offline Work dialog with preview, per-file checkboxes, ignore/delete/restore helpers.</summary>
public sealed partial class ReconcileDialogViewModel : DialogViewModel
{
	private readonly WorkspaceViewModel mWorkspace;
	private readonly string[]? mScopePaths;

	public ReconcileDialogViewModel(MainViewModel main, WorkspaceViewModel workspace, string[]? scopePaths = null, string? scopeLabel = null)
		: base(main)
	{
		mWorkspace = workspace;
		mScopePaths = scopePaths is { Length: > 0 } ? scopePaths : null;
		ScopeLabel = scopeLabel ?? "";
		Choices = [.. workspace.Changes.Targets.Select(t => new ChangeChoice(t.Change, t.Title)), new ChangeChoice("", "New pending change", IsNew: true)];
		SelectedChange = Choices.FirstOrDefault(c => c.Change == workspace.LastOpenChange) ?? Choices[0];
		_ = LoadPreviewAsync();
	}

	public override string Title => ScopeLabel.Length > 0 ? $"Reconcile {ScopeLabel}" : "Reconcile offline work";
	public override string Subtitle => "Select files changed outside Crumb to open in a pending changelist, or discard / ignore them.";
	public override string PrimaryText => "Reconcile selected";
	public override double Width => 660;

	public string ScopeLabel { get; }
	public ObservableCollection<ReconcileRowViewModel> Rows { get; } = [];
	public List<ChangeChoice> Choices { get; }

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(IsNewChange))]
	public partial ChangeChoice? SelectedChange { get; set; }

	[ObservableProperty]
	public partial string NewDescription { get; set; } = "";

	[ObservableProperty]
	public partial string Summary { get; set; } = "Scanning workspace…";

	[ObservableProperty]
	public partial bool HasRows { get; set; }

	public bool IsNewChange => SelectedChange?.IsNew == true;

	private async Task LoadPreviewAsync()
	{
		IsWorking = true;
		Error = "";

		try
		{
			var result = await mWorkspace.Call<ReconcileDto>("ws.reconcile", new { preview = true, paths = mScopePaths ?? [] });
			Rows.Clear();
			foreach (var item in result.Planned ?? [])
			{
				if (item.Action == "movedelete")
				{
					continue;
				}

				Rows.Add(new ReconcileRowViewModel(item));
			}

			HasRows = Rows.Count > 0;
			Summary = Rows.Count == 0
				? "Everything matches the depot. No offline changes found."
				: $"{Rows.Count(r => r.Action == "edit")} modified, {Rows.Count(r => r.Action == "add")} new, {Rows.Count(r => r.Action == "delete")} missing, {Rows.Count(r => r.Action == "moveadd")} moved";
		}
		catch (CoreException ex)
		{
			Error = ex.Message;
		}
		finally
		{
			IsWorking = false;
		}
	}

	[RelayCommand]
	private void SelectAll()
	{
		foreach (var row in Rows) row.IsChecked = true;
	}

	[RelayCommand]
	private void SelectNone()
	{
		foreach (var row in Rows) row.IsChecked = false;
	}

	[RelayCommand]
	private async Task IgnoreSelectedUntracked()
	{
		var untracked = Rows.Where(r => r.IsChecked && r.Action == "add").Select(r => r.Path).ToArray();
		if (untracked.Length == 0)
		{
			Error = "Select at least one new (untracked) file to add to .crumbignore.";
			return;
		}

		try
		{
			var ignorePath = System.IO.Path.Combine(mWorkspace.Root, ".crumbignore");
			var existing = File.Exists(ignorePath) ? await File.ReadAllTextAsync(ignorePath) : "";
			var prefix = existing.Length > 0 && !existing.EndsWith('\n') ? Environment.NewLine : "";
			await File.AppendAllTextAsync(ignorePath, prefix + string.Join(Environment.NewLine, untracked) + Environment.NewLine);
			Main.Toast("success", $"Added {untracked.Length} path(s) to .crumbignore");
			await LoadPreviewAsync();
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			Error = ex.Message;
		}
	}

	[RelayCommand]
	private async Task DeleteSelectedUntracked()
	{
		var untracked = Rows.Where(r => r.IsChecked && r.Action == "add").ToArray();
		if (untracked.Length == 0)
		{
			Error = "Select at least one new (untracked) file to delete from disk.";
			return;
		}

		try
		{
			foreach (var row in untracked)
			{
				var full = System.IO.Path.Combine(mWorkspace.Root, row.Path.Replace('/', System.IO.Path.DirectorySeparatorChar));
				if (File.Exists(full))
				{
					File.Delete(full);
				}
			}

			Main.Toast("success", $"Deleted {untracked.Length} untracked file(s)");
			await LoadPreviewAsync();
			await mWorkspace.AfterChangeAsync();
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			Error = ex.Message;
		}
	}

	[RelayCommand]
	private async Task RestoreSelectedHijacked()
	{
		var hijacked = Rows.Where(r => r.IsChecked && r.Action is "edit" or "delete").Select(r => r.Path).ToArray();
		if (hijacked.Length == 0)
		{
			Error = "Select at least one modified or missing file to restore from the depot.";
			return;
		}

		IsWorking = true;
		try
		{
			await mWorkspace.Call<SyncDto>("ws.sync", new { paths = hijacked, force = true });
			Main.Toast("success", $"Restored {hijacked.Length} file(s) from depot");
			await LoadPreviewAsync();
			await mWorkspace.AfterChangeAsync();
		}
		catch (CoreException ex)
		{
			Error = ex.Message;
		}
		finally
		{
			IsWorking = false;
		}
	}

	protected override async Task<bool> RunAsync()
	{
		var selected = Rows.Where(r => r.IsChecked).ToArray();
		if (selected.Length == 0)
		{
			return true;
		}

		var change = SelectedChange?.Change ?? "default";
		if (SelectedChange?.IsNew == true)
		{
			if (string.IsNullOrWhiteSpace(NewDescription))
			{
				Error = "Describe the new pending change.";
				return false;
			}

			var created = await mWorkspace.Call<PendingChangeDto>("ws.change.new", new { description = NewDescription.Trim() });
			change = created.Change;
		}

		mWorkspace.LastOpenChange = change;

		var paths = new List<string>();
		foreach (var row in selected)
		{
			paths.Add(row.Path);
			if (row.Action == "moveadd" && row.Plan.MoveSource.Length > 0)
			{
				paths.Add(row.Plan.MoveSource);
			}
		}

		var result = await mWorkspace.Call<ReconcileDto>("ws.reconcile", new { change, paths = paths.Distinct(StringComparer.OrdinalIgnoreCase).ToArray() });
		Main.Toast("success", $"Reconciled {result.Opened} file(s)",
			result.Refused is { Count: > 0 } refused ? refused[0].Detail : "");
		await mWorkspace.AfterChangeAsync();
		return true;
	}
}

/// <summary>Change filetype on one or more opened files (Text/Binary + Exclusive/Executable/Writable/KeepHead).</summary>
public sealed partial class FileTypeDialogViewModel : DialogViewModel
{
	private readonly WorkspaceViewModel mWorkspace;
	private readonly string[] mPaths;

	public FileTypeDialogViewModel(MainViewModel main, WorkspaceViewModel workspace, string[] paths, FileTypeDto? current)
		: base(main)
	{
		mWorkspace = workspace;
		mPaths = paths;
		IsBinary = current?.Binary == true;
		Exclusive = current?.Exclusive == true;
		Executable = current?.Executable == true;
		Writable = current?.Writable == true;
		KeepHead = current is { KeepHead: > 0 } ? current.KeepHead.ToString() : "0";
	}

	public override string Title => "Change file type";
	public override string Subtitle => mPaths.Length == 1 ? mPaths[0] : $"{mPaths.Length} opened files";
	public override string PrimaryText => "Apply type";
	public override double Width => 460;

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(IsText), nameof(TypePreview))]
	public partial bool IsBinary { get; set; }

	public bool IsText { get => !IsBinary; set => IsBinary = !value; }

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(TypePreview))]
	public partial bool Exclusive { get; set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(TypePreview))]
	public partial bool Executable { get; set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(TypePreview))]
	public partial bool Writable { get; set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(TypePreview))]
	public partial string KeepHead { get; set; } = "0";

	public string TypePreview
	{
		get
		{
			var parts = new List<string> { IsBinary ? "Binary" : "Text" };
			if (Exclusive) parts.Add("Exclusive");
			if (Executable) parts.Add("Executable");
			if (Writable) parts.Add("Writable");
			if (uint.TryParse(KeepHead.Trim(), out var keep) && keep > 0) parts.Add($"KeepHead({keep})");
			return string.Join('+', parts);
		}
	}

	protected override async Task<bool> RunAsync()
	{
		await mWorkspace.RunFileOpAsync("ws.reopen", new { paths = mPaths, type = TypePreview }, "change filetype");
		return true;
	}
}

/// <summary>Revert confirmation with P4V-style options (-w delete newly added files, -k keep local edits).</summary>
public sealed partial class RevertDialogViewModel : DialogViewModel
{
	private readonly Func<bool, bool, Task> mAction;

	public RevertDialogViewModel(MainViewModel main, string title, string message, bool hasAdds, bool hasEdits, Func<bool, bool, Task> action)
		: base(main)
	{
		Title = title;
		Message = message;
		HasAdds = hasAdds;
		HasEdits = hasEdits;
		mAction = action;
	}

	public override string Title { get; }
	public string Message { get; }
	public override string PrimaryText => "Revert";
	public override bool IsDanger => !KeepLocal;
	public bool HasAdds { get; }
	public bool HasEdits { get; }

	[ObservableProperty]
	public partial bool DeleteAdded { get; set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(IsDanger))]
	public partial bool KeepLocal { get; set; }

	protected override async Task<bool> RunAsync()
	{
		await mAction(KeepLocal, DeleteAdded);
		return true;
	}
}

/// <summary>Ctrl+G jump straight to any submitted changelist number.</summary>
public sealed partial class GoToChangeDialogViewModel(MainViewModel main, WorkspaceViewModel workspace) : DialogViewModel(main)
{
	public override string Title => "Go to changelist";
	public override string Subtitle => "Enter a submitted changelist number to inspect it in History.";
	public override string PrimaryText => "Go";
	public override double Width => 380;

	[ObservableProperty]
	public partial string ChangeText { get; set; } = "";

	protected override async Task<bool> RunAsync()
	{
		if (!ulong.TryParse(ChangeText.Trim().TrimStart('@', '#'), out var number) || number == 0)
		{
			Error = "Enter a valid positive changelist number, e.g. 1204.";
			return false;
		}

		await workspace.History.JumpToChangeAsync(number);
		return true;
	}
}

/// <summary>Roll back a submitted changelist (or specific files from it) into a pending changelist.</summary>
public sealed partial class RollbackDialogViewModel : DialogViewModel
{
	private readonly WorkspaceViewModel mWorkspace;
	private readonly ulong mChange;
	private readonly string[]? mPaths;

	public RollbackDialogViewModel(MainViewModel main, WorkspaceViewModel workspace, ulong change, string[]? paths = null)
		: base(main)
	{
		mWorkspace = workspace;
		mChange = change;
		mPaths = paths is { Length: > 0 } ? paths : null;
		Choices = [.. workspace.Changes.Targets.Select(t => new ChangeChoice(t.Change, t.Title)), new ChangeChoice("", "New pending change", IsNew: true)];
		SelectedChange = Choices.FirstOrDefault(c => c.Change == workspace.LastOpenChange) ?? Choices[0];
		NewDescription = $"Rollback @{change}";
	}

	public override string Title => $"Rollback @{mChange}";
	public override string Subtitle => mPaths is { Length: 1 }
		? $"Undo changes made to {mPaths[0]} in @{mChange} and stage the rollback in a pending changelist."
		: $"Undo all file changes from @{mChange} and stage the rollback in a pending changelist for review and submit.";
	public override string PrimaryText => "Rollback";
	public override bool IsDanger => true;
	public override double Width => 500;

	public List<ChangeChoice> Choices { get; }

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(IsNewChange))]
	public partial ChangeChoice? SelectedChange { get; set; }

	[ObservableProperty]
	public partial string NewDescription { get; set; } = "";

	public bool IsNewChange => SelectedChange?.IsNew == true;

	protected override async Task<bool> RunAsync()
	{
		var target = SelectedChange?.Change ?? "default";
		if (SelectedChange?.IsNew == true)
		{
			if (string.IsNullOrWhiteSpace(NewDescription))
			{
				Error = "Describe the new pending change.";
				return false;
			}

			var created = await mWorkspace.Call<PendingChangeDto>("ws.change.new", new { description = NewDescription.Trim() });
			target = created.Change;
		}

		mWorkspace.LastOpenChange = target;
		var result = await mWorkspace.Call<UndoDto>("ws.undo", new
		{
			change = mChange,
			paths = mPaths ?? [],
			targetChange = target,
		});
		var opened = result.Files?.Count(f => f.Opened) ?? 0;
		Main.Toast(opened > 0 ? "success" : "info", $"Rolled back @{mChange}", $"{opened} file(s) staged in {target}");
		await mWorkspace.AfterChangeAsync();
		mWorkspace.Tab = "changes";
		return true;
	}
}

/// <summary>Edit workspace View, LineEndings, manage cache & .crumbignore, verify integrity, or switch stream.</summary>
public sealed partial class WorkspaceSettingsDialogViewModel : DialogViewModel
{
	private readonly WorkspaceViewModel mWorkspace;

	public WorkspaceSettingsDialogViewModel(MainViewModel main, WorkspaceViewModel workspace) : base(main)
	{
		mWorkspace = workspace;
		_ = LoadAsync();
	}

	public override string Title => $"Workspace settings · {mWorkspace.Name}";
	public override string Subtitle => mWorkspace.Root;
	public override string PrimaryText => "Save settings";
	public override double Width => 620;

	public string[] LineEndingChoices { get; } = ["Native", "LF", "CRLF"];
	public ObservableCollection<string> AvailableStreams { get; } = [];
	public ObservableCollection<VerifyIssueDto> VerifyIssues { get; } = [];

	[ObservableProperty]
	public partial string ViewText { get; set; } = "...";

	[ObservableProperty]
	public partial string LineEndings { get; set; } = "Native";

	[ObservableProperty]
	public partial string SelectedStream { get; set; } = "";

	[ObservableProperty]
	public partial string CurrentStream { get; set; } = "";

	[ObservableProperty]
	public partial string CacheText { get; set; } = "Checking…";

	[ObservableProperty]
	public partial string VerifySummary { get; set; } = "";

	[ObservableProperty]
	public partial bool HasVerifyIssues { get; set; }

	private string mIgnorePath = "";

	private async Task LoadAsync()
	{
		IsWorking = true;
		try
		{
			var info = await mWorkspace.Call<WorkspaceInfoDto>("ws.info");
			ViewText = string.Join(Environment.NewLine, info.View is { Count: > 0 } ? info.View : ["..."]);
			LineEndings = info.LineEndings;
			CurrentStream = info.Stream;
			SelectedStream = info.Stream;
			mIgnorePath = info.IgnorePath;
			CacheText = Fmt.Bytes(info.CacheBytes);

			try
			{
				var list = await Main.Core.Call<StreamListDto>(Sessions.Server(mWorkspace.Server), "server.streams", new { includeClosed = false });
				AvailableStreams.Clear();
				foreach (var stream in list.Streams ?? [])
				{
					AvailableStreams.Add(stream.Root);
				}

				if (!AvailableStreams.Contains(CurrentStream) && CurrentStream.Length > 0)
				{
					AvailableStreams.Add(CurrentStream);
				}
			}
			catch (CoreException)
			{
				if (CurrentStream.Length > 0)
				{
					AvailableStreams.Add(CurrentStream);
				}
			}
		}
		catch (CoreException ex)
		{
			Error = ex.Message;
		}
		finally
		{
			IsWorking = false;
		}
	}

	[RelayCommand]
	private async Task ClearCache()
	{
		IsWorking = true;
		try
		{
			var cleared = await mWorkspace.Call<CacheClearDto>("ws.cache.clear");
			CacheText = "0 B";
			Main.Toast("success", "Chunk cache cleared", $"Freed {Fmt.Bytes(cleared.ClearedBytes)} ({cleared.RemovedFiles} files)");
		}
		catch (CoreException ex)
		{
			Error = ex.Message;
		}
		finally
		{
			IsWorking = false;
		}
	}

	[RelayCommand]
	private void OpenIgnoreFile()
	{
		if (mIgnorePath.Length == 0)
		{
			mIgnorePath = System.IO.Path.Combine(mWorkspace.Root, ".crumbignore");
		}

		try
		{
			if (!File.Exists(mIgnorePath))
			{
				File.WriteAllText(mIgnorePath, "# Patterns to ignore in this workspace\n");
			}

			if (!ExternalTools.LaunchEditor(Main.Settings.Current.ExternalEditor, mIgnorePath, out var err) && err.Length > 0)
			{
				Error = err;
			}
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			Error = ex.Message;
		}
	}

	[RelayCommand]
	private async Task VerifyWorkspace()
	{
		IsWorking = true;
		Error = "";
		VerifyIssues.Clear();
		HasVerifyIssues = false;

		try
		{
			var result = await mWorkspace.Call<VerifyDto>("ws.verify");
			foreach (var issue in result.Issues ?? [])
			{
				VerifyIssues.Add(issue);
			}

			HasVerifyIssues = VerifyIssues.Count > 0;
			VerifySummary = VerifyIssues.Count == 0
				? $"Verified {result.Checked:N0} file(s): all hashes match."
				: $"{VerifyIssues.Count:N0} issue(s) found across {result.Checked:N0} file(s).";
		}
		catch (CoreException ex)
		{
			Error = ex.Message;
		}
		finally
		{
			IsWorking = false;
		}
	}

	[RelayCommand]
	private async Task SwitchStream()
	{
		if (string.IsNullOrWhiteSpace(SelectedStream) || string.Equals(SelectedStream, CurrentStream, StringComparison.OrdinalIgnoreCase))
		{
			Error = "Choose a different stream to switch to.";
			return;
		}

		IsWorking = true;
		Error = "";
		try
		{
			var synced = await mWorkspace.Call<SyncDto>("ws.stream.switch", new { stream = SelectedStream });
			CurrentStream = SelectedStream;
			mWorkspace.Stream = SelectedStream;
			mWorkspace.Node.Stream = SelectedStream;
			Main.Toast("success", $"Switched to {SelectedStream}", $"Synced to @{synced.Target}");
			await mWorkspace.RefreshAllAsync();
			Main.CloseDialog(this);
		}
		catch (CoreException ex)
		{
			Error = ex.Message;
		}
		finally
		{
			IsWorking = false;
		}
	}

	protected override async Task<bool> RunAsync()
	{
		var lines = ViewText
			.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
			.Select(line => line.Trim())
			.Where(line => line.Length > 0)
			.ToArray();

		if (lines.Length == 0)
		{
			Error = "Workspace view needs at least one rule, such as '...'.";
			return false;
		}

		await mWorkspace.Call<WorkspaceRecordDto>("ws.workspace.update", new
		{
			view = lines,
			lineEndings = LineEndings,
		});
		Main.Toast("success", "Workspace settings saved", "Sync to apply view mapping changes.");
		await mWorkspace.AfterChangeAsync();
		return true;
	}
}

public sealed record SettingChoice(string Id, string Label)
{
	public override string ToString() => Label;
}

/// <summary>Application-wide preferences: external diff/merge/editor tools, changelist prompts, double-click behavior.</summary>
public sealed partial class PreferencesDialogViewModel : DialogViewModel
{
	public PreferencesDialogViewModel(MainViewModel main) : base(main)
	{
		var s = main.Settings.Current;
		ExternalDiffTool = s.ExternalDiffTool;
		ExternalMergeTool = s.ExternalMergeTool;
		ExternalEditor = s.ExternalEditor;
		ConfirmRevert = s.ConfirmRevert;
		SelectedPromptMode = PromptModes.FirstOrDefault(c => c.Id == s.PromptForChangeOnOpen) ?? PromptModes[0];
		SelectedDoubleClick = DoubleClickModes.FirstOrDefault(c => c.Id == s.DefaultTreeDoubleClick) ?? DoubleClickModes[0];
	}

	public override string Title => "Preferences";
	public override string Subtitle => "Configure external tools and workflow defaults.";
	public override string PrimaryText => "Save";
	public override double Width => 560;

	public SettingChoice[] PromptModes { get; } =
	[
		new("always", "Always ask which pending changelist to use"),
		new("when-numbered", "Only ask when numbered changelists exist"),
		new("never", "Never ask (always open in default changelist)"),
	];

	public SettingChoice[] DoubleClickModes { get; } =
	[
		new("preview", "Preview in Inspector"),
		new("open", "Open in external editor / default app"),
		new("diff", "Compare against depot"),
	];

	[ObservableProperty]
	public partial string ExternalDiffTool { get; set; } = "";

	[ObservableProperty]
	public partial string ExternalMergeTool { get; set; } = "";

	[ObservableProperty]
	public partial string ExternalEditor { get; set; } = "";

	[ObservableProperty]
	public partial SettingChoice SelectedPromptMode { get; set; }

	[ObservableProperty]
	public partial SettingChoice SelectedDoubleClick { get; set; }

	[ObservableProperty]
	public partial bool ConfirmRevert { get; set; } = true;

	[RelayCommand]
	private void OpenAiSettings() => Main.ShowDialog(new AiSettingsDialogViewModel(Main));

	protected override Task<bool> RunAsync()
	{
		var s = Main.Settings.Current;
		s.ExternalDiffTool = ExternalDiffTool.Trim();
		s.ExternalMergeTool = ExternalMergeTool.Trim();
		s.ExternalEditor = ExternalEditor.Trim();
		s.PromptForChangeOnOpen = SelectedPromptMode.Id;
		s.DefaultTreeDoubleClick = SelectedDoubleClick.Id;
		s.ConfirmRevert = ConfirmRevert;
		Main.Settings.Save();
		Main.Toast("success", "Preferences saved");
		return Task.FromResult(true);
	}
}

/// <summary>Create a new stream branched from an existing parent stream.</summary>
public sealed partial class CreateStreamDialogViewModel : DialogViewModel
{
	private readonly string mServer;
	private readonly Func<Task>? mAfterCreate;

	public CreateStreamDialogViewModel(MainViewModel main, string server, IEnumerable<string> parentStreams, Func<Task>? afterCreate = null)
		: base(main)
	{
		mServer = server;
		mAfterCreate = afterCreate;
		ParentStreams = [.. parentStreams];
		ParentStream = ParentStreams.FirstOrDefault() ?? "";
		NewStreamName = "";
	}

	public override string Title => "Create stream";
	public override string Subtitle => "Branch a new stream from an existing stream with zero-copy server metadata.";
	public override string PrimaryText => "Create stream";
	public override double Width => 500;

	public ObservableCollection<string> ParentStreams { get; }

	[ObservableProperty]
	public partial string ParentStream { get; set; }

	[ObservableProperty]
	public partial string NewStreamName { get; set; }

	[ObservableProperty]
	public partial string AtChangeText { get; set; } = "";

	[ObservableProperty]
	public partial string Description { get; set; } = "";

	protected override async Task<bool> RunAsync()
	{
		if (string.IsNullOrWhiteSpace(ParentStream) || string.IsNullOrWhiteSpace(NewStreamName))
		{
			Error = "Select a parent stream and enter a name for the new stream.";
			return false;
		}

		var trimmedName = NewStreamName.Trim();
		string root;
		if (trimmedName.StartsWith("//", StringComparison.Ordinal))
		{
			root = trimmedName;
		}
		else
		{
			var parts = ParentStream.TrimStart('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
			var depot = parts.Length > 0 ? parts[0] : "Depot";
			root = $"//{depot}/{trimmedName.TrimStart('/')}";
		}

		ulong atChange = 0;
		if (!string.IsNullOrWhiteSpace(AtChangeText))
		{
			if (!ulong.TryParse(AtChangeText.Trim().TrimStart('@'), out atChange) || atChange == 0)
			{
				Error = "At change must be a positive changelist number, or leave blank for head.";
				return false;
			}
		}

		var created = await Main.Core.Call<CreatedStreamDto>(Sessions.Server(mServer), "server.createStream", new
		{
			root,
			parent = ParentStream,
			atChange,
			description = Description.Trim(),
		});

		Main.Toast("success", $"Created stream {created.Stream?.Root ?? root}", $"Branched {created.FileCount:N0} file(s) at @{created.Change}");
		if (mAfterCreate is not null)
		{
			await mAfterCreate();
		}

		return true;
	}
}

/// <summary>Merge / integrate changes from another stream into the current workspace.</summary>
public sealed partial class MergeStreamDialogViewModel : DialogViewModel
{
	private readonly WorkspaceViewModel mWorkspace;

	public MergeStreamDialogViewModel(MainViewModel main, WorkspaceViewModel workspace) : base(main)
	{
		mWorkspace = workspace;
		Choices = [.. workspace.Changes.Targets.Select(t => new ChangeChoice(t.Change, t.Title)), new ChangeChoice("", "New pending change", IsNew: true)];
		SelectedChange = Choices.FirstOrDefault(c => c.Change == workspace.LastOpenChange) ?? Choices[0];
		_ = LoadStreamsAsync();
	}

	public override string Title => "Merge from stream";
	public override string Subtitle => $"Integrate changes from another stream into {mWorkspace.Stream}.";
	public override string PrimaryText => "Merge";
	public override double Width => 620;

	public ObservableCollection<string> SourceStreams { get; } = [];
	public ObservableCollection<StreamMergeEntryDto> PreviewEntries { get; } = [];
	public List<ChangeChoice> Choices { get; }

	[ObservableProperty]
	public partial string SelectedSource { get; set; } = "";

	[ObservableProperty]
	public partial string AtChangeText { get; set; } = "";

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(IsNewChange))]
	public partial ChangeChoice? SelectedChange { get; set; }

	[ObservableProperty]
	public partial string NewDescription { get; set; } = "";

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(HasPreview))]
	public partial string PreviewSummary { get; set; } = "";

	public bool IsNewChange => SelectedChange?.IsNew == true;
	public bool HasPreview => PreviewSummary.Length > 0;

	private async Task LoadStreamsAsync()
	{
		try
		{
			var list = await Main.Core.Call<StreamListDto>(Sessions.Server(mWorkspace.Server), "server.streams", new { includeClosed = false });
			SourceStreams.Clear();
			foreach (var stream in list.Streams ?? [])
			{
				if (!string.Equals(stream.Root, mWorkspace.Stream, StringComparison.OrdinalIgnoreCase))
				{
					SourceStreams.Add(stream.Root);
				}
			}

			SelectedSource = SourceStreams.FirstOrDefault() ?? "";
		}
		catch (CoreException ex)
		{
			Error = ex.Message;
		}
	}

	private ulong ParseAtChange()
	{
		if (string.IsNullOrWhiteSpace(AtChangeText))
		{
			return 0;
		}

		if (ulong.TryParse(AtChangeText.Trim().TrimStart('@'), out var change) && change > 0)
		{
			return change;
		}

		throw new CoreException("ws.merge", "At change must be a positive number or blank for head.", "None", [], []);
	}

	[RelayCommand]
	private async Task Preview()
	{
		if (string.IsNullOrWhiteSpace(SelectedSource))
		{
			Error = "Select a source stream.";
			return;
		}

		Error = "";
		IsWorking = true;
		try
		{
			var result = await mWorkspace.Call<StreamMergeDto>("ws.merge", new
			{
				source = SelectedSource,
				atChange = ParseAtChange(),
				preview = true,
			});
			PreviewEntries.Clear();
			foreach (var entry in (result.Entries ?? []).Take(500))
			{
				PreviewEntries.Add(entry);
			}

			PreviewSummary = PreviewEntries.Count == 0
				? $"Already up to date with {result.SourceStream}@{result.SourceChange}."
				: $"{PreviewEntries.Count} file(s) to merge from {result.SourceStream}@{result.SourceChange} ({PreviewEntries.Count(e => e.Conflict)} conflict(s))";
		}
		catch (CoreException ex)
		{
			Error = ex.Message;
		}
		finally
		{
			IsWorking = false;
		}
	}

	protected override async Task<bool> RunAsync()
	{
		if (string.IsNullOrWhiteSpace(SelectedSource))
		{
			Error = "Select a source stream.";
			return false;
		}

		var change = SelectedChange?.Change ?? "default";
		if (SelectedChange?.IsNew == true)
		{
			var desc = string.IsNullOrWhiteSpace(NewDescription) ? $"Merge {SelectedSource} into {mWorkspace.Stream}" : NewDescription.Trim();
			var created = await mWorkspace.Call<PendingChangeDto>("ws.change.new", new { description = desc });
			change = created.Change;
		}

		mWorkspace.LastOpenChange = change;
		var result = await mWorkspace.Call<StreamMergeDto>("ws.merge", new
		{
			source = SelectedSource,
			atChange = ParseAtChange(),
			change,
			preview = false,
		});
		var opened = result.Entries?.Count(e => e.Opened) ?? 0;
		var conflicts = result.Entries?.Count(e => e.Conflict) ?? 0;
		Main.Toast(conflicts > 0 ? "warning" : "success",
			$"Merged {opened} file(s) from {result.SourceStream}",
			conflicts > 0 ? $"{conflicts} file(s) have conflict markers — resolve before submitting." : $"Staged in {change}");
		await mWorkspace.AfterChangeAsync();
		mWorkspace.Tab = "changes";
		return true;
	}
}
