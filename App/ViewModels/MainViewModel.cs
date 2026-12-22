using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Loaf.Bridge;
using Loaf.Compare;
using Loaf.Services;

namespace Loaf.ViewModels;

/// <summary>What the window lends view models: pickers, the clipboard, the file manager and the theme.</summary>
public interface IUiHost
{
	Task<string?> PickFolderAsync(string title);
	Task CopyAsync(string text);
	void Reveal(string path);
	void ApplyTheme(bool dark);

	/// <summary>Closes Loaf as its close button does.</summary>
	void Quit();

	/// <summary>Opens two versions of a file in a compare window.</summary>
	void ShowDiff(DiffRequest request);

	/// <summary>Opens a merge in a window, and says once it closes whether it was saved.</summary>
	Task<MergeOutcome> ShowMergeAsync(MergeRequest request);

	/// <summary>Opens a workspace's right-hand panel in a window of its own.</summary>
	void ShowInspectorWindow(WorkspaceViewModel workspace);

	/// <summary>Asks where to save a file, returning the chosen path or null.</summary>
	Task<string?> PickSaveFileAsync(string title, string suggestedName) => Task.FromResult<string?>(null);

	/// <summary>Opens a file in the configured external editor or the OS default app.</summary>
	void OpenExternal(string path) { }

	/// <summary>Opens a terminal window rooted at a folder.</summary>
	void OpenTerminal(string folder) { }
}

/// <summary>The window's state: the sidebar of servers and workspaces, the page, and everything that floats above it.</summary>
public sealed partial class MainViewModel : ViewModelBase
{
	private const int kMaxLogLines = 4000;

	private readonly Dictionary<string, WorkspaceViewModel> mWorkspacePages = [];
	private readonly Dictionary<string, ServerViewModel> mServerPages = [];
	private readonly WelcomeViewModel mWelcome;
	private readonly Dictionary<string, WorkspaceWatcher> mWatchers = new(StringComparer.OrdinalIgnoreCase);

	public MainViewModel()
	{
		mWelcome = new WelcomeViewModel(this);
		Page = mWelcome;
		Settings.Load();
		Palette = new PaletteViewModel(this);
		Core.Finished += OnFinished;
		Core.ConnectionSeen += OnConnectionSeen;
	}

	public CrumbCore Core => CrumbCore.Instance;
	public SettingsStore Settings { get; } = new();
	public IUiHost? Host { get; set; }

	public ObservableCollection<ServerNode> Servers { get; } = [];
	public ObservableCollection<ToastViewModel> Toasts { get; } = [];
	public ObservableCollection<LogLineViewModel> Log { get; } = [];
	public ObservableCollection<LogLineViewModel> FilteredLog { get; } = [];
	public PaletteViewModel Palette { get; }

	[ObservableProperty]
	public partial bool LogErrorsOnly { get; set; }

	partial void OnLogErrorsOnlyChanged(bool value) => RebuildFilteredLog();

	public IEnumerable<WorkspaceNode> AllWorkspaces => Servers.SelectMany(s => s.Workspaces);

	[ObservableProperty]
	public partial PageViewModel? Page { get; set; }

	[ObservableProperty]
	public partial object? SelectedNode { get; set; }

	[ObservableProperty]
	public partial bool IsLogOpen { get; set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(HasDialog))]
	public partial DialogViewModel? Dialog { get; set; }

	public bool HasDialog => Dialog is not null;

	[ObservableProperty]
	public partial bool IsPaletteOpen { get; set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(IsBusy))]
	public partial int BusyCount { get; set; }

	public bool IsBusy => BusyCount > 0;

	[ObservableProperty]
	public partial string Activity { get; set; } = "Ready";

	[ObservableProperty]
	public partial bool IsDark { get; set; } = true;

	[ObservableProperty]
	public partial int ErrorCount { get; set; }

	public Updater Updater { get; } = new();

	/// <summary>A newer Loaf downloaded and waiting for a restart, or null.</summary>
	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(HasUpdate))]
	public partial string? UpdateVersion { get; set; }

	public bool HasUpdate => UpdateVersion is not null;

	private bool mIsCheckingForUpdates;

	public bool HasNoServers => Servers.Count == 0;

	/// <summary>The workspace page shown now, or null.</summary>
	public WorkspaceViewModel? CurrentWorkspace => Page as WorkspaceViewModel;

	partial void OnPageChanged(PageViewModel? value)
	{
		OnPropertyChanged(nameof(CurrentWorkspace));
		OnPropertyChanged(nameof(IsHome));
	}

	/// <summary>The start screen is showing: every server and workspace as cards.</summary>
	public bool IsHome => Page is WelcomeViewModel;

	/// <summary>The servers sidebar is showing. The start screen lists the same, so it can stay hidden.</summary>
	[ObservableProperty]
	public partial bool IsSidebarOpen { get; set; }

	[RelayCommand]
	private void ToggleSidebar()
	{
		IsSidebarOpen = !IsSidebarOpen;
		Settings.Current.SidebarOpen = IsSidebarOpen;
		Settings.Save();
	}

	/// <summary>Back to the start screen.</summary>
	[RelayCommand]
	public void GoHome()
	{
		foreach (var candidate in AllNodes())
		{
			switch (candidate)
			{
				case ServerNode server: server.IsSelectedNode = false; break;
				case WorkspaceNode workspace: workspace.IsSelectedNode = false; break;
			}
		}

		SelectedNode = null;
		Page = mWelcome;
		Settings.Current.LastSelection = kHomeKey;
		Settings.Save();
	}

	private const string kHomeKey = "home";

	public async Task InitializeAsync()
	{
		if (Core.IsAvailable)
		{
			try
			{
				var paths = await Core.Call<PathsDto>(Sessions.App, "app.paths");
				Settings.UseFolder(paths.Config);
			}
			catch (CoreException)
			{
				// The default folder will do.
			}
		}

		var settings = Settings.Load();
		IsDark = settings.Theme != "light";
		Grammars.WarmUp(IsDark);
		IsSidebarOpen = settings.SidebarOpen;
		Host?.ApplyTheme(IsDark);
		_ = WatchForUpdatesAsync();

		if (!Core.IsAvailable)
		{
			return;
		}

		await LoadSidebarAsync();

		var last = settings.LastSelection;

		if (last == kHomeKey)
		{
			return;
		}

		var node = AllNodes().FirstOrDefault(candidate => KeyOf(candidate) == last)
			?? (object?)Servers.SelectMany(server => server.Workspaces).FirstOrDefault(workspace => workspace.IsValid)
			?? Servers.FirstOrDefault();

		if (node is not null)
		{
			Select(node);
		}
	}

	private IEnumerable<object> AllNodes()
	{
		foreach (var server in Servers)
		{
			yield return server;

			foreach (var workspace in server.Workspaces)
			{
				yield return workspace;
			}
		}
	}

	private static string? KeyOf(object node) => node switch
	{
		ServerNode server => server.Key,
		WorkspaceNode workspace => workspace.Key,
		_ => null,
	};

	/// <summary>Builds the sidebar: servers from Crumb's credentials, then each remembered workspace under its server.</summary>
	private async Task LoadSidebarAsync()
	{
		try
		{
			var servers = await Core.Call<ServersDto>(Sessions.App, "app.servers");

			foreach (var address in servers.Servers ?? [])
			{
				GetOrAddServer(address).HasToken = true;
			}
		}
		catch (CoreException exception)
		{
			Toast("error", "Couldn't read Crumb's credentials", exception.Message);
		}

		var outcomes = await Task.WhenAll(Settings.Current.Workspaces.Select(ProbeSavedAsync));
		var cleaned = new List<string>(outcomes.Length);
		var changed = false;

		foreach (var outcome in outcomes)
		{
			if (outcome.Probe is { } probe)
			{
				if (!SamePath(probe.Root, outcome.Saved))
				{
					changed = true;

					if (Settings.Current.LastSelection is { } last
						&& string.Equals(last, Sessions.Workspace(outcome.Saved), StringComparison.OrdinalIgnoreCase))
					{
						Settings.Current.LastSelection = Sessions.Workspace(probe.Root);
					}
				}

				if (AllNodes().OfType<WorkspaceNode>().Any(existing => SamePath(existing.Root, probe.Root)))
				{
					changed = true;
					continue;
				}

				var node = new WorkspaceNode(probe.Root)
				{
					Name = probe.Name,
					Stream = probe.Stream,
					Server = probe.Server,
				};
				GetOrAddServer(probe.Server).Workspaces.Add(node);
				Watch(node);
				cleaned.Add(probe.Root);
			}
			else
			{
				if (AllNodes().OfType<WorkspaceNode>().Any(existing => SamePath(existing.Root, outcome.Saved)))
				{
					changed = true;
					continue;
				}

				var node = new WorkspaceNode(outcome.Saved) { Problem = outcome.Problem ?? "Unavailable" };
				GetOrAddServer("Unavailable").Workspaces.Add(node);
				cleaned.Add(outcome.Saved);
			}
		}

		if (changed)
		{
			Settings.Current.Workspaces = cleaned;
			Settings.Save();
		}

		OnPropertyChanged(nameof(HasNoServers));
	}

	private readonly record struct ProbeOutcome(string Saved, ProbeDto? Probe, string? Problem);

	private async Task<ProbeOutcome> ProbeSavedAsync(string saved)
	{
		if (!Directory.Exists(saved))
		{
			return new ProbeOutcome(saved, null, "Folder no longer exists.");
		}

		try
		{
			var probe = await Core.Call<ProbeDto>(Sessions.App, "app.probe", new { folder = saved });
			return new ProbeOutcome(saved, probe, null);
		}
		catch (CoreException exception)
		{
			return new ProbeOutcome(saved, null, exception.Message);
		}
	}

	public ServerNode GetOrAddServer(string address)
	{
		var server = Servers.FirstOrDefault(candidate => string.Equals(candidate.Address, address, StringComparison.OrdinalIgnoreCase));

		if (server is null)
		{
			server = new ServerNode(address);
			Servers.Add(server);
			OnPropertyChanged(nameof(HasNoServers));
		}

		return server;
	}

	[RelayCommand]
	public void Select(object? node)
	{
		if (node is null)
		{
			return;
		}

		foreach (var candidate in AllNodes())
		{
			switch (candidate)
			{
				case ServerNode server:
					server.IsSelectedNode = ReferenceEquals(server, node);
					break;
				case WorkspaceNode workspace:
					workspace.IsSelectedNode = ReferenceEquals(workspace, node);
					break;
			}
		}

		SelectedNode = node;
		PageViewModel page = node switch
		{
			WorkspaceNode { IsValid: true } workspace => GetWorkspacePage(workspace),
			ServerNode server when server.Address != "Unavailable" => GetServerPage(server),
			_ => mWelcome,
		};

		Page = page;
		Settings.Current.LastSelection = KeyOf(node);
		Settings.Save();
		_ = page.OnShownAsync(from_focus: false);
	}

	public WorkspaceViewModel GetWorkspacePage(WorkspaceNode node)
	{
		if (!mWorkspacePages.TryGetValue(node.Root, out var page))
		{
			page = new WorkspaceViewModel(this, node);
			mWorkspacePages[node.Root] = page;

			if (mWatchers.TryGetValue(node.Root, out var watcher))
			{
				watcher.WatchTree();
			}
		}

		return page;
	}

	private ServerViewModel GetServerPage(ServerNode node)
	{
		if (!mServerPages.TryGetValue(node.Address, out var page))
		{
			page = new ServerViewModel(this, node);
			mServerPages[node.Address] = page;
		}

		return page;
	}

	/// <summary>Remembers a workspace root, adds it to the sidebar and selects it.</summary>
	public async Task AddWorkspaceAsync(string folder)
	{
		ProbeDto probe;

		try
		{
			probe = await Core.Call<ProbeDto>(Sessions.App, "app.probe", new { folder });
		}
		catch (CoreException exception)
		{
			Toast("error", "That folder isn't in a workspace", exception.Message);
			return;
		}

		var existing = AllNodes().OfType<WorkspaceNode>().FirstOrDefault(node => SamePath(node.Root, probe.Root));

		if (existing is null)
		{
			existing = new WorkspaceNode(probe.Root) { Name = probe.Name, Stream = probe.Stream, Server = probe.Server };
			GetOrAddServer(probe.Server).Workspaces.Add(existing);
			Watch(existing);
			Settings.Current.Workspaces.Add(probe.Root);
			Settings.Save();
		}

		Select(existing);
	}

	public void RemoveWorkspace(WorkspaceNode node)
	{
		for (var index = Servers.Count - 1; index >= 0; index--)
		{
			var server = Servers[index];
			server.Workspaces.Remove(node);

			if (server.Address == "Unavailable" && server.Workspaces.Count == 0)
			{
				Servers.RemoveAt(index);
				OnPropertyChanged(nameof(HasNoServers));
			}
		}

		Settings.Current.Workspaces.RemoveAll(root => SamePath(root, node.Root));
		Settings.Save();

		if (mWorkspacePages.Remove(node.Root, out var page))
		{
			page.Close();
		}

		if (mWatchers.Remove(node.Root, out var watcher))
		{
			watcher.Dispose();
		}

		if (ReferenceEquals(SelectedNode, node))
		{
			Page = mWelcome;
			SelectedNode = null;
		}
	}

	/// <summary>Stops watching the workspaces and gives up on what their pages are reading, before the window goes.</summary>
	public void Close()
	{
		foreach (var watcher in mWatchers.Values)
		{
			watcher.Dispose();
		}

		mWatchers.Clear();

		foreach (var page in mWorkspacePages.Values)
		{
			page.Close();
		}
	}

	/// <summary>Starts watching a workspace's state, so a crumb command run anywhere on this machine shows up at once.</summary>
	private void Watch(WorkspaceNode node)
	{
		if (!node.IsValid || mWatchers.ContainsKey(node.Root))
		{
			return;
		}

		try
		{
			mWatchers[node.Root] = new WorkspaceWatcher(Core, node.Root, signal => Dispatcher.UIThread.Post(() => OnWorkspaceSignal(node, signal)));
		}
		catch (Exception exception) when (exception is IOException or ArgumentException or UnauthorizedAccessException)
		{
			// Without a watcher the workspace still refreshes on focus and after every operation.
		}
	}

	/// <summary>
	/// Routes a change under one workspace: to its own page, and, when its state changed, to every open workspace on the
	/// same stream, whose history and team views a submit or a checkout there changes, and to the server's page.
	/// </summary>
	private void OnWorkspaceSignal(WorkspaceNode node, WorkspaceSignal signal)
	{
		mWorkspacePages.TryGetValue(node.Root, out var page);
		page?.OnSignal(signal, peer: false);

		if (!signal.State)
		{
			return;
		}

		foreach (var other in mWorkspacePages.Values)
		{
			if (!ReferenceEquals(other, page)
				&& string.Equals(other.Server, node.Server, StringComparison.OrdinalIgnoreCase)
				&& string.Equals(other.Stream, node.Stream, StringComparison.OrdinalIgnoreCase))
			{
				other.OnSignal(signal, peer: true);
			}
		}

		if (Page is ServerViewModel server && string.Equals(server.Address, node.Server, StringComparison.OrdinalIgnoreCase))
		{
			server.OnSignal();
		}
	}

	private static bool SamePath(string a, string b) =>
		string.Equals(a.Replace('\\', '/').TrimEnd('/'), b.Replace('\\', '/').TrimEnd('/'), StringComparison.OrdinalIgnoreCase);

	/// <summary>Runs work with the busy indicator on, turning a failure into an error toast.</summary>
	public async Task<bool> RunAsync(string activity, Func<Task> work, string? failure_title = null)
	{
		BusyCount++;
		Activity = activity;

		try
		{
			await work();
			return true;
		}
		catch (CoreException exception)
		{
			Toast("error", failure_title ?? $"{activity} failed", exception.Message);
			return false;
		}
		finally
		{
			BusyCount--;

			if (BusyCount == 0)
			{
				Activity = "Ready";
			}
		}
	}

	public void Toast(string kind, string title, string message = "")
	{
		var toast = new ToastViewModel(kind, title, message);
		Toasts.Add(toast);

		while (Toasts.Count > 4)
		{
			Toasts.RemoveAt(0);
		}

		if (kind == "error")
		{
			ErrorCount++;
		}

		var lifetime = kind == "error" ? TimeSpan.FromSeconds(9) : TimeSpan.FromSeconds(4.5);
		DispatcherTimer.RunOnce(() => DismissToast(toast), lifetime);
	}

	[RelayCommand]
	private void DismissToast(ToastViewModel toast)
	{
		if (toast.IsLeaving || !Toasts.Contains(toast))
		{
			return;
		}

		toast.IsLeaving = true;
		DispatcherTimer.RunOnce(() => Toasts.Remove(toast), TimeSpan.FromMilliseconds(220));
	}

	private void OnFinished(string op, IReadOnlyList<CoreLine> lines, bool ok, string? error)
	{
		Dispatcher.UIThread.Post(() =>
		{
			var now = DateTime.Now;

			foreach (var line in lines)
			{
				AddLogLine(new LogLineViewModel(now, line.State, line.Path, line.Detail, LogLineViewModel.KindOf(line.State)));
			}

			if (!ok)
			{
				AddLogLine(new LogLineViewModel(now, "error", op, error ?? "", "resolve"));
			}

			while (Log.Count > kMaxLogLines)
			{
				var removed = Log[0];
				Log.RemoveAt(0);
				if (FilteredLog.Count > 0 && ReferenceEquals(FilteredLog[0], removed))
				{
					FilteredLog.RemoveAt(0);
				}
			}
		});
	}

	private void OnConnectionSeen(string session, bool connected, string user)
	{
		Dispatcher.UIThread.Post(() =>
		{
			string? address = null;

			if (session.StartsWith("server:", StringComparison.Ordinal))
			{
				address = session["server:".Length..];
			}
			else if (session.StartsWith("ws:", StringComparison.Ordinal))
			{
				var root = session["ws:".Length..];
				address = AllNodes().OfType<WorkspaceNode>().FirstOrDefault(node => node.Root == root)?.Server;

				if (mWorkspacePages.TryGetValue(root, out var page))
				{
					page.IsConnected = connected;

					if (user.Length > 0)
					{
						page.User = user;
					}
				}
			}

			if (address is null)
			{
				return;
			}

			var server = Servers.FirstOrDefault(candidate => candidate.Address == address);

			if (server is not null)
			{
				server.IsConnected = connected;

				if (user.Length > 0)
				{
					server.User = user;
				}
			}
		});
	}

	public void ShowDialog(DialogViewModel dialog)
	{
		IsPaletteOpen = false;
		Dialog = dialog;
	}

	public void CloseDialog()
	{
		Dialog = null;
	}

	/// <summary>Closes a dialog if it's still the one shown, so a dialog whose work opened another doesn't close that.</summary>
	public void CloseDialog(DialogViewModel dialog)
	{
		if (ReferenceEquals(Dialog, dialog))
		{
			Dialog = null;
		}
	}

	[RelayCommand]
	private void Connect() => ShowDialog(new ConnectDialogViewModel(this));

	public void OpenAiSettings(Action? afterSave = null) => ShowDialog(new AiSettingsDialogViewModel(this, afterSave));

	[RelayCommand]
	private async Task OpenWorkspace()
	{
		if (Host is null)
		{
			return;
		}

		var folder = await Host.PickFolderAsync("Open a Crumb workspace");

		if (folder is not null)
		{
			await AddWorkspaceAsync(folder);
		}
	}

	[RelayCommand]
	private void ToggleTheme()
	{
		IsDark = !IsDark;
		Host?.ApplyTheme(IsDark);
		Settings.Current.Theme = IsDark ? "dark" : "light";
		Settings.Save();
	}

	/// <summary>Downloads newer releases in the background while Loaf is open, until one is ready for a restart.</summary>
	private async Task WatchForUpdatesAsync()
	{
		if (!Updater.IsInstalled)
		{
			return;
		}

		UpdateVersion = Updater.ReadyVersion;

		// Let the workspace load first; nothing about an update is urgent.
		await Task.Delay(TimeSpan.FromSeconds(8));

		while (UpdateVersion is null)
		{
			await CheckForUpdatesAsync(quiet: true);

			if (UpdateVersion is null)
			{
				await Task.Delay(TimeSpan.FromHours(4));
			}
		}
	}

	private async Task CheckForUpdatesAsync(bool quiet)
	{
		if (mIsCheckingForUpdates)
		{
			return;
		}

		mIsCheckingForUpdates = true;

		try
		{
			var version = await Task.Run(() => Updater.DownloadNewerAsync());

			if (version is null)
			{
				if (!quiet)
				{
					Toast("success", "Loaf is up to date", $"This is version {Updater.Version}.");
				}
			}
			else if (version != UpdateVersion)
			{
				UpdateVersion = version;
				Toast("info", $"Loaf {version} is ready", "Restart from the status bar to use it, or it's put in place the next time Loaf opens.");
			}
		}
		catch (Exception exception)
		{
			// Offline or a feed that can't be read: say so in the log, and only out loud when asked.
			Log.Add(new LogLineViewModel(DateTime.Now, "error", "update", exception.Message, "resolve"));

			if (!quiet)
			{
				Toast("error", "Couldn't check for updates", exception.Message);
			}
		}
		finally
		{
			mIsCheckingForUpdates = false;
		}
	}

	[RelayCommand]
	private async Task CheckForUpdates()
	{
		if (!Updater.IsInstalled)
		{
			Toast("info", "This copy doesn't update itself", "Loaf installed from its setup does; this one runs from a build folder.");
			return;
		}

		await CheckForUpdatesAsync(quiet: false);
	}

	[RelayCommand]
	private void RestartToUpdate()
	{
		if (IsBusy)
		{
			Toast("warning", "Loaf is still working", "Restart once the current operation has finished.");
			return;
		}

		try
		{
			if (Updater.ApplyAfterExit())
			{
				Host?.Quit();
			}
		}
		catch (Exception exception)
		{
			Toast("error", "Couldn't start the update", exception.Message);
		}
	}

	[RelayCommand]
	private void ToggleLog()
	{
		IsLogOpen = !IsLogOpen;
		ErrorCount = 0;
	}

	private void AddLogLine(LogLineViewModel line)
	{
		Log.Add(line);
		if (!LogErrorsOnly || line.Kind == "resolve")
		{
			FilteredLog.Add(line);
		}
	}

	private void RebuildFilteredLog()
	{
		FilteredLog.Clear();
		foreach (var line in Log)
		{
			if (!LogErrorsOnly || line.Kind == "resolve")
			{
				FilteredLog.Add(line);
			}
		}
	}

	[RelayCommand]
	private void ClearLog()
	{
		Log.Clear();
		FilteredLog.Clear();
	}

	[RelayCommand]
	private async Task CopyAllLog()
	{
		if (Host is null || FilteredLog.Count == 0)
		{
			return;
		}

		var text = string.Join(Environment.NewLine, FilteredLog.Select(l => $"{l.Time}\t{l.State}\t{l.Path}\t{l.Detail}".TrimEnd()));
		await Host.CopyAsync(text);
	}

	[RelayCommand]
	private void OpenPreferences() => ShowDialog(new PreferencesDialogViewModel(this));

	[RelayCommand]
	private void GoToChange()
	{
		if (CurrentWorkspace is { } ws)
		{
			ShowDialog(new GoToChangeDialogViewModel(this, ws));
		}
	}

	[RelayCommand]
	private void OpenPalette()
	{
		if (Dialog is not null)
		{
			return;
		}

		Palette.Open();
		IsPaletteOpen = true;
	}

	[RelayCommand]
	private void ClosePalette() => IsPaletteOpen = false;

	[RelayCommand]
	private async Task Refresh()
	{
		switch (Page)
		{
			case WorkspaceViewModel workspace:
				await workspace.RefreshAllAsync();
				break;
			case ServerViewModel server:
				await server.RefreshAsync();
				break;
		}
	}

	[RelayCommand]
	private void Sync() => CurrentWorkspace?.ShowSyncDialog();

	/// <summary>Called when the window regains focus: refresh the page if its data is a few seconds old.</summary>
	public Task OnWindowActivatedAsync() => Page?.OnShownAsync(from_focus: true) ?? Task.CompletedTask;
}
