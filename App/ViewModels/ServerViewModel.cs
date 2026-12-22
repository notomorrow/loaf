using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Loaf.Bridge;
using Loaf.Services;

namespace Loaf.ViewModels;

public sealed class StreamItem(StreamDto stream)
{
	public StreamDto Stream { get; } = stream;
	public string Root => Stream.Root;
	public string Parent => Stream.Parent;
	public string Detail => Stream.Parent.Length > 0 ? $"from {Stream.Parent}@{Stream.CreatedChange}" : "root stream";
	public bool CanClose => !Stream.Closed && !string.Equals(Stream.Name, "Main", StringComparison.OrdinalIgnoreCase);
	public bool IsClosed => Stream.Closed;
}

public sealed class DepotItem(DepotDto depot)
{
	public string Name { get; } = depot.Name;
	public string Root { get; } = $"//{depot.Name}";
	public IReadOnlyList<string> Streams { get; } = depot.Streams ?? [];
}

public sealed class ServerWorkspaceItem(WorkspaceRecordDto record)
{
	public WorkspaceRecordDto Record { get; } = record;
	public string Name { get; } = record.Name;
	public string Stream { get; } = record.Stream;
	public string Root { get; } = record.Root;
	public string Host { get; } = record.Host;
	public string Owner { get; } = record.Owner;
	public bool IsLocal { get; } = record.Local;
	public string Created { get; } = Fmt.Relative(record.Created);
	public string Initials { get; } = Fmt.Initials(record.Name);
	public Avalonia.Media.IBrush Avatar { get; } = Fmt.Avatar(record.Stream);
}

/// <summary>A server page: who you are there, its depots and streams, and your workspaces on it.</summary>
public sealed partial class ServerViewModel(MainViewModel main, ServerNode node) : PageViewModel(main)
{
	public ServerNode Node { get; } = node;
	public string Address => Node.Address;
	private string Session => Sessions.Server(Node.Address);

	[ObservableProperty]
	public partial ServerInfoDto? Info { get; set; }

	[ObservableProperty]
	public partial IReadOnlyList<DepotItem> Depots { get; set; } = [];

	[ObservableProperty]
	public partial IReadOnlyList<StreamItem> Streams { get; set; } = [];

	[ObservableProperty]
	public partial IReadOnlyList<ServerWorkspaceItem> Workspaces { get; set; } = [];

	[ObservableProperty]
	public partial bool IsLoading { get; set; }

	[ObservableProperty]
	public partial bool IsLoaded { get; set; }

	[ObservableProperty]
	public partial bool ShowAllWorkspaces { get; set; }

	[ObservableProperty]
	public partial string Version { get; set; } = "";

	[ObservableProperty]
	public partial string LatestChange { get; set; } = "";

	[ObservableProperty]
	public partial string StreamCount { get; set; } = "";

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(HasProblem))]
	public partial string Problem { get; set; } = "";

	public bool HasProblem => Problem.Length > 0;

	public override Task OnShownAsync(bool from_focus) => IsLoaded && from_focus ? Task.CompletedTask : RefreshAsync();

	private Avalonia.Threading.DispatcherTimer? mSignalTimer;

	/// <summary>A workspace on this server changed its state, maybe by submitting: refresh once the burst settles.</summary>
	public void OnSignal()
	{
		mSignalTimer ??= new Avalonia.Threading.DispatcherTimer(TimeSpan.FromMilliseconds(300), Avalonia.Threading.DispatcherPriority.Background, (_, _) =>
		{
			mSignalTimer!.Stop();
			_ = RefreshAsync();
		});
		mSignalTimer.Stop();
		mSignalTimer.Start();
	}

	partial void OnShowAllWorkspacesChanged(bool value) => _ = LoadWorkspacesAsync();

	[RelayCommand]
	public async Task RefreshAsync()
	{
		IsLoading = true;

		try
		{
			var info = await Main.Core.Call<ServerInfoDto>(Session, "server.info");
			Info = info;
			Problem = "";
			Version = $"Crumb {info.Version} · protocol {info.Protocol}";
			LatestChange = info.LatestChange > 0 ? $"@{info.LatestChange}" : "none yet";
			Depots = (info.Depots ?? []).Select(depot => new DepotItem(depot)).ToList();
			StreamCount = $"{Depots.Sum(depot => depot.Streams.Count)}";
			Node.User = info.User;
			Node.IsConnected = true;
			await Task.WhenAll(LoadWorkspacesAsync(), LoadStreamsAsync());
			IsLoaded = true;
		}
		catch (CoreException exception)
		{
			Problem = exception.Message;
			Node.IsConnected = false;
		}
		finally
		{
			IsLoading = false;
		}
	}

	private async Task LoadWorkspacesAsync()
	{
		try
		{
			var list = await Main.Core.Call<WorkspaceListDto>(Session, "server.workspaces", new { mine = !ShowAllWorkspaces });
			Workspaces = (list.Workspaces ?? []).Select(record => new ServerWorkspaceItem(record)).ToList();
		}
		catch (CoreException exception)
		{
			Main.Toast("error", "Couldn't list workspaces", exception.Message);
		}
	}

	private IEnumerable<string> AllStreams() => Depots.SelectMany(depot => depot.Streams);

	[RelayCommand]
	private void NewWorkspace()
	{
		if (!AllStreams().Any())
		{
			Main.Toast("info", "This server has no streams yet", "Create a depot first: it comes with a Main stream.");
			return;
		}

		Main.ShowDialog(new NewWorkspaceDialogViewModel(Main, Address, AllStreams()));
	}

	[RelayCommand]
	private void NewWorkspaceOn(string stream)
	{
		var streams = AllStreams().ToList();
		streams.Remove(stream);
		streams.Insert(0, stream);
		Main.ShowDialog(new NewWorkspaceDialogViewModel(Main, Address, streams));
	}

	private async Task LoadStreamsAsync()
	{
		try
		{
			var list = await Main.Core.Call<StreamListDto>(Session, "server.streams", new { includeClosed = false });
			Streams = (list.Streams ?? []).Select(s => new StreamItem(s)).ToList();
		}
		catch (CoreException)
		{
			Streams = [];
		}
	}

	[RelayCommand]
	private void NewStream()
	{
		var streams = AllStreams().ToList();
		if (streams.Count == 0)
		{
			Main.Toast("info", "Create a depot first", "A depot provides a Main stream to branch from.");
			return;
		}

		Main.ShowDialog(new CreateStreamDialogViewModel(Main, Address, streams, RefreshAsync));
	}

	[RelayCommand]
	private void CloseStream(StreamItem? item)
	{
		if (item is not { CanClose: true })
		{
			return;
		}

		Main.ShowDialog(new ConfirmDialogViewModel(Main, $"Close stream {item.Root}?",
			"Closed streams no longer accept new submits. Existing history stays readable.",
			"Close stream", danger: true, async () =>
			{
				await Main.Core.Call<JsonElement>(Session, "server.closeStream", new { root = item.Root });
				Main.Toast("success", $"Closed stream {item.Root}");
				await RefreshAsync();
			}));
	}

	[RelayCommand]
	private void NewDepot() => Main.ShowDialog(new PromptDialogViewModel(Main, "New depot", "Name", "", "Create depot",
		async name =>
		{
			var created = await Main.Core.Call<CreatedDepotDto>(Session, "server.createDepot", new { name });
			Main.Toast("success", created.Created ? $"Created {created.MainStream}" : $"{created.MainStream} already existed");
			await RefreshAsync();
		}));

	[RelayCommand]
	private void NewUser() => Main.ShowDialog(new PromptDialogViewModel(Main, "New user", "Name", "", "Create user",
		async name =>
		{
			await Main.Core.Call<JsonElement>(Session, "server.createUser", new { name });
			Main.Toast("success", $"Created {name}", "Give them a token with: crumbd user token " + name);
		}));

	[RelayCommand]
	private async Task Open(ServerWorkspaceItem item)
	{
		if (!item.IsLocal)
		{
			Main.Toast("info", $"{item.Name} isn't on this machine", $"Its root is {item.Root} on {item.Host}.");
			return;
		}

		await Main.AddWorkspaceAsync(item.Root);
	}

	[RelayCommand]
	private void Delete(ServerWorkspaceItem item) => Main.ShowDialog(new ConfirmDialogViewModel(Main, $"Delete {item.Name}?",
		$"The workspace and its pending changes go from {Address}. Its folder at {item.Root} stays on disk. If it has opened files they're reverted on the server.",
		"Delete workspace", danger: true,
		async () =>
		{
			await Main.Core.Call<JsonElement>(Session, "server.deleteWorkspace", new { name = item.Name, force = true });
			Main.Toast("success", $"Deleted {item.Name}");
			await LoadWorkspacesAsync();
		}));

	[RelayCommand]
	private void Logout() => Main.ShowDialog(new ConfirmDialogViewModel(Main, $"Log out of {Address}?",
		"The token stored for this server is dropped. You'll need a token to connect again.", "Log out", danger: true,
		async () =>
		{
			await Main.Core.Call<JsonElement>(Sessions.App, "app.logout", new { server = Address });
			Node.HasToken = false;
			Node.IsConnected = false;
			Main.Toast("success", $"Logged out of {Address}");
		}));
}

/// <summary>The page shown with nothing selected: what Loaf is and how to start.</summary>
public sealed class WelcomeViewModel(MainViewModel main) : PageViewModel(main)
{
	public bool IsCoreMissing => !Main.Core.IsAvailable;
	public string CoreProblem => Main.Core.UnavailableReason ?? "";
}
