using System.Text.Json;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Loaf.Bridge;
using Loaf.Compare;
using Loaf.Services;

namespace Loaf.ViewModels;

/// <summary>One open workspace: its status and the four tabs over it.</summary>
public sealed partial class WorkspaceViewModel : PageViewModel
{
	/// <summary>How old status may be before the window regaining focus refreshes it, as crumbui does.</summary>
	private static readonly TimeSpan sFocusRefreshAge = TimeSpan.FromSeconds(4);

	/// <summary>How long a burst of file system signals is gathered before one refresh, and the longest a refresh waits
	/// while signals keep coming, as they do during a long sync in a terminal.</summary>
	private static readonly TimeSpan sSignalQuiet = TimeSpan.FromMilliseconds(150);
	private static readonly TimeSpan sSignalMaxWait = TimeSpan.FromMilliseconds(900);

	/// <summary>While files keep changing, as in a build, refreshes keep to this share of the time: after one, the next
	/// waits this many times as long as it took, up to the most.</summary>
	private const int kRestAfterRefresh = 3;
	private static readonly TimeSpan sMaxRest = TimeSpan.FromSeconds(5);

	/// <summary>How often a workspace on screen asks whether anyone has submitted something.</summary>
	private static readonly TimeSpan sRemoteCheck = TimeSpan.FromSeconds(20);

	private readonly DispatcherTimer mSignalTimer;
	private readonly DispatcherTimer mRemoteTimer;
	private DateTime mLastRefresh = DateTime.MinValue;
	private DateTime mFirstSignal = DateTime.MaxValue;
	private bool mbRefreshing;
	private bool mbRefreshAgain;
	private bool mbAgainLocal = true;
	private bool mbPendingState;
	private bool mbPendingFiles;
	private bool mbPendingPeer;
	private bool mbStale;
	private string mStatusSignature = "";

	/// <summary>loafcore's mark of the status shown, and whether that one listed every file, so it only sends another when
	/// something changed.</summary>
	private string mStatusMark = "";
	private bool mbMarkIsOfAll;

	private DateTime mRestUntil = DateTime.MinValue;
	private ulong mNewestChange;
	private bool mbCheckingRemote;

	public WorkspaceViewModel(MainViewModel main, WorkspaceNode node) : base(main)
	{
		Node = node;
		Name = node.Name;
		Stream = node.Stream;
		Server = node.Server;
		Changes = new ChangesViewModel(this);
		History = new HistoryViewModel(this);
		Files = new FilesViewModel(this);
		Team = new TeamViewModel(this);
		Depot = new DepotViewModel(this);
		Preview = new PreviewViewModel(this);
		mSignalTimer = new DispatcherTimer(sSignalQuiet, DispatcherPriority.Background, (_, _) => _ = FlushSignalsAsync());
		mSignalTimer.Stop();
		mRemoteTimer = new DispatcherTimer(sRemoteCheck, DispatcherPriority.Background, (_, _) => _ = CheckRemoteAsync());
	}

	/// <summary>True while this workspace is the page on screen.</summary>
	public bool IsCurrent => ReferenceEquals(Main.Page, this);

	public WorkspaceNode Node { get; }
	public string Root => Node.Root;
	public string Session => Sessions.Workspace(Node.Root);

	public ChangesViewModel Changes { get; }
	public HistoryViewModel History { get; }
	public FilesViewModel Files { get; }
	public TeamViewModel Team { get; }
	public DepotViewModel Depot { get; }

	/// <summary>The right-hand panel's diff, for a file from Changes or History.</summary>
	public DiffViewModel Diff { get; } = new();

	/// <summary>The right-hand panel's whole-file preview, for a file from the Workspace or Depot tree.</summary>
	public PreviewViewModel Preview { get; }

	/// <summary>Gets versions of this workspace's files to compare and merge.</summary>
	public WorkspaceFiles Versions => new(Main.Core, Root);

	/// <summary>What the right-hand panel shows: diff or preview, or empty when it's closed and takes no room.</summary>
	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(IsInspectorOpen), nameof(IsInspectorDocked), nameof(ShowsDiff), nameof(ShowsPreview))]
	public partial string Inspecting { get; set; } = "";

	/// <summary>The panel is in a window of its own rather than beside the lists.</summary>
	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(IsInspectorDocked))]
	public partial bool IsInspectorPoppedOut { get; set; }

	public bool IsInspectorOpen => Inspecting.Length > 0;
	public bool IsInspectorDocked => IsInspectorOpen && !IsInspectorPoppedOut;
	public bool ShowsDiff => Inspecting == "diff";
	public bool ShowsPreview => Inspecting == "preview";

	/// <summary>Where the panel's file came from, said over it.</summary>
	[ObservableProperty]
	public partial string InspectorCaption { get; set; } = "";

	[ObservableProperty]
	public partial string InspectorIcon { get; set; } = "\uE8A5";

	/// <summary>changes, history, workspace or depot, and the path shown, so a second click on it does nothing.</summary>
	private string mInspectedFrom = "";
	private string mInspectedKey = "";

	/// <summary>Reads the file in the panel's diff again for a compare window, where it can be edited.</summary>
	private Func<Task<DiffRequest>>? mReadInspected;

	[ObservableProperty]
	public partial string Name { get; set; }

	[ObservableProperty]
	public partial string Stream { get; set; }

	[ObservableProperty]
	public partial string Server { get; set; }

	[ObservableProperty]
	public partial string User { get; set; } = "";

	[ObservableProperty]
	public partial ulong BaseChange { get; set; }

	[ObservableProperty]
	public partial bool IsOffline { get; set; }

	[ObservableProperty]
	public partial string OfflineReason { get; set; } = "";

	[ObservableProperty]
	public partial bool IsConnected { get; set; }

	[ObservableProperty]
	public partial bool IsLoading { get; set; }

	[ObservableProperty]
	public partial bool IsLoaded { get; set; }

	[ObservableProperty]
	public partial int OpenedCount { get; set; }

	[ObservableProperty]
	public partial int LocalCount { get; set; }

	[ObservableProperty]
	public partial bool IsSyncing { get; set; }

	[ObservableProperty]
	public partial double SyncProgress { get; set; }

	[ObservableProperty]
	public partial string SyncText { get; set; } = "";

	/// <summary>The main pane's tab: changes, history or team.</summary>
	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(IsChangesTab), nameof(IsHistoryTab), nameof(IsTeamTab))]
	public partial string Tab { get; set; } = "changes";

	public bool IsChangesTab { get => Tab == "changes"; set { if (value) Tab = "changes"; } }
	public bool IsHistoryTab { get => Tab == "history"; set { if (value) Tab = "history"; } }
	public bool IsTeamTab { get => Tab == "team"; set { if (value) Tab = "team"; } }

	/// <summary>The file pane's tab, as P4V splits them: workspace, the files on this machine, or depot, the stream as
	/// the server has it.</summary>
	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(IsWorkspaceFilesTab), nameof(IsDepotTab))]
	public partial string FileTab { get; set; } = "workspace";

	public bool IsWorkspaceFilesTab { get => FileTab == "workspace"; set { if (value) FileTab = "workspace"; } }
	public bool IsDepotTab { get => FileTab == "depot"; set { if (value) FileTab = "depot"; } }

	[ObservableProperty]
	public partial bool IsFilePaneOpen { get; set; } = true;

	private bool ShowsWorkspaceFiles => IsFilePaneOpen && IsWorkspaceFilesTab;
	private bool ShowsDepot => IsFilePaneOpen && IsDepotTab;

	public string HaveText => BaseChange > 0 ? $"@{BaseChange}" : "never synced";

	partial void OnBaseChangeChanged(ulong value) => OnPropertyChanged(nameof(HaveText));

	partial void OnTabChanged(string value) => _ = LoadTabAsync(force: false);

	partial void OnFileTabChanged(string value) => _ = LoadFileTabAsync(force: false);

	partial void OnIsFilePaneOpenChanged(bool value) => _ = LoadFileTabAsync(force: false);

	public Task<T> Call<T>(string op, object? args = null, Action<JsonElement>? progress = null, CancellationToken cancel = default) =>
		Main.Core.Call<T>(Session, op, args, progress, cancel);

	/// <summary>Reads something without waiting for the scans and syncs <see cref="Call"/> runs: a lane is another worker
	/// with a connection of its own, which runs what it's asked in order.</summary>
	public Task<T> Look<T>(string lane, string op, object? args = null, CancellationToken cancel = default) =>
		Main.Core.Call<T>(Sessions.Lane(Root, lane), op, args, cancel: cancel);

	/// <summary>Gives up on what the page is reading and stops its timers, for one that won't be shown again.</summary>
	public void Close()
	{
		mSignalTimer.Stop();
		mRemoteTimer.Stop();
		History.Close();
		Preview.Clear();
		Diff.Clear();
	}

	public override async Task OnShownAsync(bool from_focus)
	{
		if (!IsLoaded)
		{
			// The history is there when its tab is opened, and the first file clicked doesn't wait for a connection.
			_ = QuietOrLoudAsync(quiet: true, "", () => Look<JsonElement>("files", "ws.connect"), "");

			if (History.NeedsLoad)
			{
				_ = History.LoadAsync(quiet: true);
			}

			await RefreshStatusAsync();
			await LoadTabAsync(force: false);
			return;
		}

		_ = CheckRemoteAsync();

		if (mbStale && !from_focus)
		{
			mbStale = false;
			await RefreshStatusAsync(quiet: true, local: true);
			await LoadTabAsync(force: false);
		}

		if (from_focus && DateTime.UtcNow - mLastRefresh > sFocusRefreshAge)
		{
			await RefreshStatusAsync(quiet: true);
			await LoadTabAsync(force: false);
		}
	}

	private async Task LoadTabAsync(bool force)
	{
		switch (Tab)
		{
			case "history" when force || History.NeedsLoad:
				await History.LoadAsync(quiet: History.IsLoaded && !force);
				break;
			case "team" when force || !Team.IsLoaded || Team.IsStale:
				await Team.LoadAsync(quiet: Team.IsLoaded && !force);
				break;
		}

		await LoadFileTabAsync(force);
	}

	private async Task LoadFileTabAsync(bool force)
	{
		if (!IsLoaded && !force)
		{
			return;
		}

		// A refresh of the status brings this one along while it shows.
		if (ShowsWorkspaceFiles && (!Files.IsLoaded || Files.IsStale))
		{
			await RefreshStatusAsync(quiet: Files.IsLoaded, local: true);
		}
		else if (ShowsDepot && (force || !Depot.IsLoaded || Depot.IsStale))
		{
			await Depot.LoadAsync(quiet: Depot.IsLoaded && !force);
		}
	}

	/// <summary>
	/// Hears that the workspace changed outside Loaf: its state when a crumb command wrote it, its files when something
	/// touched them, or a peer's state when another workspace on the same stream changed, as a submit there does.
	/// Signals are gathered for a moment and then refresh what they can have changed, quietly. A page that isn't on
	/// screen only notes that it is stale and catches up when shown.
	/// </summary>
	public void OnSignal(Services.WorkspaceSignal signal, bool peer)
	{
		mbPendingState |= signal.State && !peer;
		mbPendingFiles |= signal.Files && !peer;
		mbPendingPeer |= peer;

		var now = DateTime.UtcNow;

		if (!mSignalTimer.IsEnabled)
		{
			mFirstSignal = now;
		}

		mSignalTimer.Stop();

		if (now - mFirstSignal >= sSignalMaxWait && now >= mRestUntil)
		{
			_ = FlushSignalsAsync();
		}
		else
		{
			mSignalTimer.Interval = mRestUntil - now is var rest && rest > sSignalQuiet ? rest : sSignalQuiet;
			mSignalTimer.Start();
		}
	}

	private async Task FlushSignalsAsync()
	{
		var started = DateTime.UtcNow;
		await RefreshSignalledAsync();
		var took = DateTime.UtcNow - started;
		var rest = took * kRestAfterRefresh;
		mRestUntil = started + took + (rest < sMaxRest ? rest : sMaxRest);
	}

	private async Task RefreshSignalledAsync()
	{
		mSignalTimer.Stop();
		var state = mbPendingState;
		var files = mbPendingFiles;
		var peer = mbPendingPeer;
		mbPendingState = mbPendingFiles = mbPendingPeer = false;

		if (!IsLoaded)
		{
			return;
		}

		var own = state || files;

		if (!IsCurrent)
		{
			// Off screen only the cheap part runs now, a local status for the sidebar's count; the tabs catch up when
			// the page is shown again.
			History.IsStale |= state || peer;
			Files.IsStale |= own;
			Depot.IsStale |= state || peer;
			Team.IsStale |= state || peer;

			if (own)
			{
				await RefreshStatusAsync(quiet: true, local: true);
			}

			return;
		}

		if (own)
		{
			var changed = await RefreshStatusAsync(quiet: true, local: true);

			// A status that changed refreshed the panel through the changes list; edits to the files alone do it here.
			if (files && !changed)
			{
				RefreshInspector();
			}
		}

		if ((state || peer) && Depot.IsLoaded)
		{
			if (ShowsDepot) await Depot.LoadAsync(quiet: true);
			else Depot.IsStale = true;
		}

		if ((state || peer) && History.IsLoaded)
		{
			if (IsHistoryTab) await History.LoadAsync(quiet: true);
			else History.IsStale = true;
		}

		if ((state || peer) && Team.IsLoaded)
		{
			if (IsTeamTab) await Team.LoadAsync(quiet: true);
			else Team.IsStale = true;
		}
	}

	/// <summary>
	/// Runs status and spreads it over the tabs. A request made while one runs is folded into one more run after it.
	/// With local the opened copy isn't refreshed from the server, so nothing is written to the workspace's state, which
	/// keeps a refresh made by watching that state from setting off another. Returns whether the files list changed.
	/// </summary>
	public async Task<bool> RefreshStatusAsync(bool quiet = false, bool local = false)
	{
		if (mbRefreshing)
		{
			mbRefreshAgain = true;
			mbAgainLocal &= local;
			return false;
		}

		mbRefreshing = true;
		IsLoading = !quiet;
		var changed = false;

		try
		{
			while (true)
			{
				mbRefreshAgain = false;
				mbAgainLocal = true;
				changed |= await RefreshStatusOnceAsync(quiet, local);

				if (!mbRefreshAgain)
				{
					break;
				}

				local = mbAgainLocal;
				quiet = true;
			}
		}
		finally
		{
			IsLoading = false;
			mbRefreshing = false;
		}

		return changed;
	}

	private async Task<bool> RefreshStatusOnceAsync(bool quiet, bool local)
	{
		var changed = false;

		await QuietOrLoudAsync(quiet, "Reading status", async () =>
		{
			// The tree of this machine's files lists every one, so while it shows, one scan serves it and Changes both.
			// It never asks the server for more than a refresh without it would: what that writes to the workspace's
			// state would set off the next refresh, and that the one after.
			var all = ShowsWorkspaceFiles;
			var seen = all == mbMarkIsOfAll && (!all || Files.IsLoaded) ? mStatusMark : "";
			var status = await Call<StatusDto>("ws.status", new { local, all, seen });
			mLastRefresh = DateTime.UtcNow;
			Name = status.Name;
			Stream = status.Stream;
			Server = status.Server;
			BaseChange = status.BaseChange;
			IsOffline = status.Offline;
			OfflineReason = status.OfflineReason;
			Files.IsStale &= !all;

			if (status.Same)
			{
				IsLoaded = true;
				return;
			}

			mStatusMark = status.Mark;
			mbMarkIsOfAll = all;

			if (all)
			{
				await Files.ApplyAsync(status);
				status = status with { Files = [.. (status.Files ?? []).Where(file => file.State != "unchanged")] };
			}
			else
			{
				Files.IsStale = true;
			}

			var signature = Signature(status);

			if (signature != mStatusSignature)
			{
				mStatusSignature = signature;
				Changes.Apply(status);
				changed = true;
			}

			var files = status.Files ?? [];
			OpenedCount = files.Count(file => file.Opened is not null);
			LocalCount = files.Count - OpenedCount;
			Node.OpenedCount = OpenedCount;
			IsLoaded = true;
		}, "Couldn't read the workspace's status");

		return changed;
	}

	/// <summary>Everything the changes list shows, so a refresh that finds nothing new leaves the screen alone.</summary>
	private static string Signature(StatusDto status)
	{
		var text = new System.Text.StringBuilder();
		text.Append(status.Offline).Append('|');

		foreach (var change in status.Changes ?? [])
		{
			text.Append(change.Change).Append(':').Append(change.Count).Append(':').Append(change.Description).Append('|');
		}

		foreach (var file in status.Files ?? [])
		{
			text.Append(file.Path).Append(':').Append(file.State).Append(':').Append(file.NeedsResolve).Append(':').Append(file.Have?.Change);

			if (file.Opened is { } opened)
			{
				text.Append(':').Append(opened.Action).Append(':').Append(opened.Change).Append(':').Append(opened.Locked)
					.Append(':').Append(opened.Base).Append(':').Append(opened.Head).Append(':').Append(opened.MoveSource);
			}

			text.Append('|');
		}

		return text.ToString();
	}

	/// <summary>Runs work with the busy indicator and an error toast, or, when quiet, silently: a refresh nobody asked
	/// for shouldn't shout when the server is away.</summary>
	public async Task QuietOrLoudAsync(bool quiet, string activity, Func<Task> work, string failure_title)
	{
		if (!quiet)
		{
			await Main.RunAsync(activity, work, failure_title);
			return;
		}

		try
		{
			await work();
		}
		catch (CoreException)
		{
			// The log has it; the next signal or refresh tries again.
		}
	}

	[RelayCommand]
	public async Task RefreshAllAsync()
	{
		await RefreshStatusAsync();
		await LoadTabAsync(force: true);
	}

	/// <summary>Takes note of the newest change on the server, as the history read it.</summary>
	public void NoteNewest(ulong change) => mNewestChange = Math.Max(mNewestChange, change);

	/// <summary>Asks for the server's newest change, which costs next to nothing, and when someone has submitted since,
	/// reads again what shows the stream as the server has it.</summary>
	private async Task CheckRemoteAsync()
	{
		if (mbCheckingRemote || !IsCurrent || !IsLoaded)
		{
			return;
		}

		mbCheckingRemote = true;

		try
		{
			var newest = (await Look<LogDto>("history", "ws.log", new { max = 1 })).Changes?.FirstOrDefault()?.Change ?? 0;

			var is_first = mNewestChange == 0;

			if (newest <= mNewestChange)
			{
				return;
			}

			mNewestChange = newest;

			if (is_first)
			{
				return;
			}

			History.IsStale = true;
			Depot.IsStale = true;

			if (IsHistoryTab && History.NeedsLoad)
			{
				await History.LoadAsync(quiet: true);
			}

			if (ShowsDepot && Depot.IsLoaded)
			{
				await Depot.LoadAsync(quiet: true);
			}
		}
		catch (CoreException)
		{
			// The server is away; the next check tries again.
		}
		finally
		{
			mbCheckingRemote = false;
		}
	}

	/// <summary>After an operation that changed files: status, with the file tree when it shows, and what else is on
	/// screen.</summary>
	public async Task AfterChangeAsync()
	{
		await RefreshStatusAsync(quiet: true);

		if (Depot.IsLoaded)
		{
			if (ShowsDepot) await Depot.LoadAsync(quiet: true);
			else Depot.IsStale = true;
		}

		if (Team.IsLoaded)
		{
			await Team.LoadAsync(quiet: true);
		}
	}

	public void ShowSyncDialog() => Main.ShowDialog(new SyncDialogViewModel(Main, this));

	/// <summary>Syncs, or with preview says what a sync would do. Crumb stops a sync that deletes a quarter or more of the
	/// workspace unless allowMassDelete says the person agreed to it.</summary>
	public Task<SyncDto> SyncAsync(ulong? change, bool force, bool preview, IEnumerable<string>? paths = null, bool allowMassDelete = false) =>
		Call<SyncDto>("ws.sync", new { change = change ?? 0, force, preview, allowMassDelete, paths = paths?.ToArray() ?? [] }, OnSyncProgress);

	private void OnSyncProgress(JsonElement progress)
	{
		var done = progress.GetProperty("done").GetDouble();
		var total = progress.GetProperty("total").GetDouble();
		var text = progress.GetProperty("text").GetString() ?? "";
		Dispatcher.UIThread.Post(() =>
		{
			SyncProgress = total > 0 ? done / total : 0;
			SyncText = text;
			Main.Activity = text;
		});
	}

	/// <summary>A sync that would delete at least this many files, and at least a quarter of the workspace, asks first.</summary>
	private const int kAskBeforeDeleting = 20;

	/// <summary>
	/// Syncs with the progress strip showing, then says what it did. Unless confirmed, it previews the sync first and,
	/// when that would delete a large share of the workspace, asks before going on: a server that stops listing files to
	/// you, as it does when it takes away your read permission, would otherwise have the sync empty the workspace.
	/// </summary>
	public async Task RunSyncAsync(ulong? change, bool force, IEnumerable<string>? paths = null, bool confirmed = false)
	{
		var scope = paths?.ToArray();
		IsSyncing = true;
		SyncProgress = 0;
		SyncText = "Checking what the sync would do…";

		if (!confirmed && await CheckDeletesAsync(change, force, scope) is { } warning)
		{
			IsSyncing = false;
			SyncText = "";
			Main.ShowDialog(new ConfirmDialogViewModel(Main, warning.Title, warning.Message, "Sync anyway", danger: true, () =>
			{
				_ = RunSyncAsync(change, force, scope, confirmed: true);
				return Task.CompletedTask;
			}));
			return;
		}

		SyncText = "Asking the server what changed…";

		try
		{
			await Main.RunAsync("Syncing", async () =>
			{
				var result = await SyncAsync(change, force, preview: false, scope, allowMassDelete: confirmed);
				var files = result.Files ?? [];
				var blocked = files.Count(file => file.Action == "blocked");
				var fetched = files.Count(file => file.Action is "added" or "updated");
				var deleted = files.Count(file => file.Action == "deleted");

				if (files.Count == 0)
				{
					Main.Toast("success", $"Already up to date at @{result.Target}");
				}
				else if (blocked > 0)
				{
					Main.Toast("warning", $"Sync stopped at {blocked} blocked file(s)", "Hijacked or untracked files are in the way. Reconcile them, or sync with Force.");
				}
				else
				{
					var download = result.Download ?? new DownloadDto();
					Main.Toast("success", $"Synced to @{result.Target}", $"{fetched} fetched, {deleted} deleted · {Services.Fmt.Bytes(download.Wire)} over the wire");
				}

				if (!string.IsNullOrEmpty(result.ScheduleError))
				{
					Main.Toast("warning", "Resolve wasn't scheduled", result.ScheduleError);
				}
			}, "Sync failed");
		}
		finally
		{
			IsSyncing = false;
			SyncText = "";
		}

		await AfterChangeAsync();

		if (History.IsLoaded)
		{
			await History.LoadAsync();
		}
	}

	/// <summary>Previews a sync and returns a warning when it would delete a large share of the workspace, or null. A
	/// preview that fails says nothing: the sync itself then reports the problem.</summary>
	private async Task<(string Title, string Message)?> CheckDeletesAsync(ulong? change, bool force, string[]? paths)
	{
		SyncDto plan;

		try
		{
			plan = await SyncAsync(change, force, preview: true, paths);
		}
		catch (CoreException)
		{
			return null;
		}

		var deletes = (ulong)(plan.Files ?? []).Count(file => file.Action == "deleted");

		if (deletes < kAskBeforeDeleting || deletes * 4 < plan.Had)
		{
			return null;
		}

		var target = change is { } number ? $"#{number}" : "the newest change";

		if (deletes * 10 >= plan.Had * 9)
		{
			return ("This sync would empty the workspace",
				$"It would delete {deletes:N0} of the {plan.Had:N0} files you have from disk, because the server no longer lists them to you. " +
				$"Either they were deleted from {Stream}, or, more often, the server has taken away your read permission there. " +
				"If you didn't expect this, ask its admin before you sync. Files you've opened or edited are kept either way.");
		}

		return ($"This sync deletes {deletes:N0} files",
			$"Syncing to {target} would delete {deletes:N0} of the {plan.Had:N0} files you have ({100.0 * deletes / plan.Had:0}%) from disk, " +
			"because they're no longer in the stream there. Files you've opened or edited are kept.");
	}

	[RelayCommand]
	private Task SyncHead() => RunSyncAsync(null, force: false);

	[RelayCommand]
	private void Sync() => ShowSyncDialog();

	[RelayCommand]
	private void Reconcile() => ChooseChange("Reconcile the workspace", "Reconcile", async change =>
	{
		await Main.RunAsync("Reconciling", async () =>
		{
			var result = await Call<ReconcileDto>("ws.reconcile", new { change });
			var planned = result.Planned?.Count ?? 0;
			Main.Toast(planned == 0 ? "info" : "success",
				planned == 0 ? "Nothing changed outside Crumb" : $"Opened {result.Opened} file(s) that changed outside Crumb",
				result.Refused is { Count: > 0 } refused ? refused[0].Detail : "");
		});
		await AfterChangeAsync();
	}, "Opens the edits, adds and deletes made outside Crumb in a pending change.");

	[RelayCommand]
	private void RevealRoot() => Main.Host?.Reveal(Root);

	[RelayCommand]
	private void SelectTab(string tab)
	{
		if (tab is "workspace" or "depot")
		{
			FileTab = tab;
			IsFilePaneOpen = true;
		}
		else
		{
			Tab = tab;
		}
	}

	[RelayCommand]
	private void ToggleFilePane() => IsFilePaneOpen = !IsFilePaneOpen;

	/// <summary>A file from Changes, in the panel against its base, and selected in the file tree.</summary>
	public void InspectLocal(FileRow file)
	{
		RevealInTree(file.Path);

		if (ShowsDiff && mInspectedFrom == "changes" && mInspectedKey == file.Path)
		{
			return;
		}

		Show("diff", "changes", file.Path, "Changes · against its base revision", "\uE8F1");
		mReadInspected = () => Versions.CompareLocalAsync(file.Status);
		_ = Diff.LoadLocalAsync(this, file);
	}

	/// <summary>A file from a submitted change, in the panel against the revision before it, and with reveal selected in the
	/// tree.</summary>
	public void InspectRevision(FileRecordDto file, bool reveal = true)
	{
		if (reveal)
		{
			RevealInTree(file.Path);
		}

		var key = $"{file.Path}@{file.Change}";

		if (ShowsDiff && mInspectedFrom == "history" && mInspectedKey == key)
		{
			return;
		}

		Show("diff", "history", key, $"History · #{file.Change} against the revision before", "\uE81C");
		mReadInspected = () => Versions.CompareRevisionAsync(file);
		_ = Diff.LoadRevisionAsync(this, file);
	}

	/// <summary>The panel's diff in a compare window.</summary>
	[RelayCommand]
	private Task OpenInspectedDiff() => mReadInspected is { } read ? OpenDiffAsync(read) : Task.CompletedTask;

	/// <summary>Opens two versions of a file in a compare window.</summary>
	public Task OpenDiffAsync(Func<Task<DiffRequest>> read) => Main.RunAsync("Comparing", async () => Main.Host?.ShowDiff(await read()));

	/// <summary>Merges files that need resolve, a window for each in turn. Closing one without saving stops there.</summary>
	public async Task MergeAsync(IReadOnlyList<string> paths)
	{
		var files = Versions;
		var saved = 0;
		var marked = new List<string>();

		foreach (var path in paths)
		{
			MergeCopy? copy = null;
			MergeRequest? request = null;
			var problem = "";

			await Main.RunAsync("Getting the versions to merge", async () =>
			{
				(copy, problem) = await files.CopyOutAsync(path);
				request = copy is null ? null : await files.ToMergeAsync(copy);
			});

			if (copy is null || request is null)
			{
				if (problem.Length > 0)
				{
					Main.Toast("warning", "Nothing to merge", problem);
				}

				continue;
			}

			var outcome = MergeOutcome.NotSaved;

			try
			{
				outcome = Main.Host is { } host ? await host.ShowMergeAsync(request) : outcome;
			}
			finally
			{
				WorkspaceFiles.Discard(copy);
			}

			if (outcome == MergeOutcome.NotSaved)
			{
				break;
			}

			saved++;

			if (outcome == MergeOutcome.SavedWithMarkers)
			{
				marked.Add(Fmt.FileName(path));
			}

			await AfterChangeAsync();
		}

		if (marked.Count > 0)
		{
			Main.Toast("warning", $"{string.Join(", ", marked)} still {(marked.Count == 1 ? "has" : "have")} conflict markers", "Crumb counts a file saved this way as resolved, so fix them before you submit.");
		}
		else if (saved > 0)
		{
			Main.Toast("success", saved == 1 ? $"Resolved {Fmt.FileName(paths[0])}" : $"Resolved {saved} files", saved < paths.Count ? $"{paths.Count - saved} still to do" : "");
		}
	}

	/// <summary>A file or folder picked in a tree. A click brings up its history, and picking it another way, as with the
	/// arrow keys, keeps the history to it when that is what's showing. A file is shown whole in the panel too.</summary>
	public void Pick(TreeRow row, bool depot, bool clicked)
	{
		PreviewFile(row, depot, row.Size);

		if (clicked || IsHistoryTab)
		{
			History.ShowPath(row.HistoryPath, row.IsFolder);
		}
	}

	/// <summary>A whole file from a tree: as it is on disk from the workspace tree, at head from the depot tree.</summary>
	public void PreviewFile(TreeRow row, bool depot, ulong size = 0)
	{
		if (row.IsFolder)
		{
			return;
		}

		var from = depot ? "depot" : "workspace";

		if (ShowsPreview && mInspectedFrom == from && mInspectedKey == row.Path)
		{
			return;
		}

		Show("preview", from, row.Path, depot ? $"Depot · the newest revision in {Stream}" : "Workspace · the file on disk", depot ? "\uE968" : "\uE80F");
		_ = Preview.LoadAsync(row.Path, depot, row.Kind, row.Label, size, change: row.Change);
	}

	private void Show(string what, string from, string key, string caption, string icon)
	{
		mInspectedFrom = from;
		mInspectedKey = key;
		InspectorCaption = caption;
		InspectorIcon = icon;
		Inspecting = what;
	}

	[RelayCommand]
	public void CloseInspector()
	{
		Inspecting = "";
		mInspectedFrom = "";
		mInspectedKey = "";
		Diff.Clear();
		Preview.Clear();
	}

	[RelayCommand]
	private void PopOutInspector()
	{
		if (!IsInspectorPoppedOut)
		{
			IsInspectorPoppedOut = true;
			Main.Host?.ShowInspectorWindow(this);
		}
	}

	[RelayCommand]
	private void DockInspector() => IsInspectorPoppedOut = false;

	/// <summary>Selects a file in the file pane's tree, the depot's when that tab is up and the workspace's otherwise, and
	/// scrolls to it, without previewing it.</summary>
	public void RevealInTree(string path)
	{
		if (IsDepotTab)
		{
			Depot.Reveal(path);
		}
		else
		{
			Files.Reveal(path);
		}
	}

	/// <summary>After a status refresh or edits on disk: the panel's diff of a local file follows the file, and a preview
	/// of a file on disk reads it again if it changed.</summary>
	public void RefreshInspector()
	{
		if (ShowsDiff && mInspectedFrom == "changes")
		{
			if (Changes.FindFile(mInspectedKey) is { } file)
			{
				_ = Diff.LoadLocalAsync(this, file);
			}
			else
			{
				Diff.ShowNote("Nothing about this file differs from the depot now.", "\uE73E");
			}
		}
		else if (ShowsPreview && mInspectedFrom == "workspace")
		{
			_ = Preview.ReloadIfChangedAsync();
		}
	}

	/// <summary>Runs an operation on files, says what it did, and refreshes.</summary>
	/// <summary>The pending change files were last opened in, which the change picker offers first.</summary>
	public string LastOpenChange { get; set; } = "default";

	/// <summary>Asks which pending change to open files in, then opens them there with open.</summary>
	public void ChooseChange(string title, string primary, Func<string, Task> open, string message = "", bool danger = false) =>
		Main.ShowDialog(new ChooseChangeDialogViewModel(Main, this, title, message, primary, danger, open));

	/// <summary>A dialog title for an action on paths: the file's name for one, a count for more.</summary>
	public static string NameFiles(string verb, string[] paths) =>
		paths.Length == 1 ? $"{verb} {Path.GetFileName(paths[0].TrimEnd('/', '\\'))}" : $"{verb} {paths.Length:N0} files";

	/// <summary>Opens new files for add in a change. Crumb adds into the default change, so files for another change move
	/// there once added.</summary>
	public async Task AddToChangeAsync(string[] paths, string change)
	{
		await Main.RunAsync("Add", async () =>
		{
			var data = await Main.Core.Call(Session, "ws.add", new { paths });

			if (change != "default")
			{
				await Main.Core.Call(Session, "ws.reopen", new { paths, change });
			}

			ReportOpening(data, "add");
		}, "Couldn't add");

		await AfterChangeAsync();
	}

	public async Task RunFileOpAsync(string op, object args, string verb, bool refresh = true)
	{
		await Main.RunAsync(char.ToUpperInvariant(verb[0]) + verb[1..], async () =>
		{
			var data = await Main.Core.Call(Session, op, args);
			ReportOpening(data, verb);
		}, $"Couldn't {verb}");

		if (refresh)
		{
			await AfterChangeAsync();
		}
	}

	private void ReportOpening(JsonElement data, string verb)
	{
		int Read(string name) => data.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetInt32() : 0;

		var refused = data.TryGetProperty("refused", out var list) && list.ValueKind == JsonValueKind.Array
			? list.Deserialize<List<OpenedRecordDto>>(CoreJson.Options) ?? []
			: [];
		var done = Read("opened") + Read("reverted") + Read("unlocked") + Read("broken");
		var skipped = Read("skipped");

		if (refused.Count > 0)
		{
			Main.Toast("warning", $"{refused.Count} file(s) refused", $"{refused[0].Path}: {refused[0].Detail}");
		}
		else if (done == 0 && skipped > 0)
		{
			Main.Toast("info", $"Nothing to {verb}", $"{skipped} file(s) skipped. The log says why.");
		}
		else
		{
			Main.Toast("success", $"{char.ToUpperInvariant(verb[0])}{verb[1..]}: {done} file(s)", skipped > 0 ? $"{skipped} skipped" : "");
		}
	}
}
