using System.Text.Json;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Loaf.Bridge;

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

	private readonly DispatcherTimer mSignalTimer;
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
		mSignalTimer = new DispatcherTimer(sSignalQuiet, DispatcherPriority.Background, (_, _) => _ = FlushSignalsAsync());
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

	public Task<T> Call<T>(string op, object? args = null, Action<JsonElement>? progress = null) =>
		Main.Core.Call<T>(Session, op, args, progress);

	public override async Task OnShownAsync(bool from_focus)
	{
		if (!IsLoaded)
		{
			await RefreshStatusAsync();
			await LoadTabAsync(force: false);
			return;
		}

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
			case "history" when force || !History.IsLoaded || History.IsStale:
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

		if (ShowsWorkspaceFiles && (force || !Files.IsLoaded || Files.IsStale))
		{
			await Files.LoadAsync(quiet: Files.IsLoaded && !force);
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

		if (now - mFirstSignal >= sSignalMaxWait)
		{
			_ = FlushSignalsAsync();
		}
		else
		{
			mSignalTimer.Start();
		}
	}

	private async Task FlushSignalsAsync()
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

			if (files && !changed && Changes.FocusedRow is FileRow focused)
			{
				_ = Changes.Diff.LoadLocalAsync(this, focused);
			}
		}

		if (own && Files.IsLoaded)
		{
			if (ShowsWorkspaceFiles) await Files.LoadAsync(quiet: true);
			else Files.IsStale = true;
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
			var status = await Call<StatusDto>("ws.status", new { local });
			mLastRefresh = DateTime.UtcNow;
			Name = status.Name;
			Stream = status.Stream;
			Server = status.Server;
			BaseChange = status.BaseChange;
			IsOffline = status.Offline;
			OfflineReason = status.OfflineReason;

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

	/// <summary>After an operation that changed files: status, and the files tab when it is loaded.</summary>
	public async Task AfterChangeAsync()
	{
		await RefreshStatusAsync(quiet: true);

		if (Files.IsLoaded)
		{
			await Files.LoadAsync(quiet: true);
		}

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

	public Task<SyncDto> SyncAsync(ulong? change, bool force, bool preview, IEnumerable<string>? paths = null) =>
		Call<SyncDto>("ws.sync", new { change = change ?? 0, force, preview, paths = paths?.ToArray() ?? [] }, OnSyncProgress);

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

	/// <summary>Syncs with the progress strip showing, then says what it did.</summary>
	public async Task RunSyncAsync(ulong? change, bool force, IEnumerable<string>? paths = null)
	{
		IsSyncing = true;
		SyncProgress = 0;
		SyncText = "Asking the server what changed…";

		try
		{
			await Main.RunAsync("Syncing", async () =>
			{
				var result = await SyncAsync(change, force, preview: false, paths);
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

	[RelayCommand]
	private Task SyncHead() => RunSyncAsync(null, force: false);

	[RelayCommand]
	private void Sync() => ShowSyncDialog();

	[RelayCommand]
	private async Task Reconcile()
	{
		await Main.RunAsync("Reconciling", async () =>
		{
			var result = await Call<ReconcileDto>("ws.reconcile");
			var planned = result.Planned?.Count ?? 0;
			Main.Toast(planned == 0 ? "info" : "success",
				planned == 0 ? "Nothing changed outside Crumb" : $"Opened {result.Opened} file(s) that changed outside Crumb",
				result.Refused is { Count: > 0 } refused ? refused[0].Detail : "");
		});
		await AfterChangeAsync();
	}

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

	/// <summary>Runs an operation on files, says what it did, and refreshes.</summary>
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
