using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Loaf.Bridge;
using Loaf.Services;

namespace Loaf.ViewModels;

/// <summary>A card floating over the window with a primary action. A failure stays in the card, so nothing typed is lost.</summary>
public abstract partial class DialogViewModel(MainViewModel main) : ViewModelBase
{
	public MainViewModel Main { get; } = main;
	public abstract string Title { get; }
	public virtual string Subtitle => "";
	public virtual string PrimaryText => "OK";
	public virtual bool IsDanger => false;
	public virtual double Width => 460;

	[ObservableProperty]
	public partial bool IsWorking { get; set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(HasError))]
	public partial string Error { get; set; } = "";

	public bool HasError => Error.Length > 0;

	[RelayCommand]
	private async Task Primary()
	{
		if (IsWorking)
		{
			return;
		}

		IsWorking = true;
		Error = "";

		try
		{
			if (await RunAsync())
			{
				Main.CloseDialog(this);
			}
		}
		catch (CoreException exception)
		{
			Error = exception.Message;
		}
		finally
		{
			IsWorking = false;
		}
	}

	[RelayCommand]
	private void Cancel() => Main.CloseDialog(this);

	/// <summary>Does the dialog's work. Returns false to keep it open.</summary>
	protected abstract Task<bool> RunAsync();
}

public sealed partial class ConnectDialogViewModel(MainViewModel main) : DialogViewModel(main)
{
	public override string Title => "Connect to a server";
	public override string Subtitle => UsePassword
		? "Sign in with your username and password. The issued token is stored in Crumb's credentials, never in Loaf."
		: "Paste the token crumbd init or crumbd user token printed. It's stored in Crumb's credentials, never in Loaf.";
	public override string PrimaryText => "Connect";

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(Subtitle), nameof(UseToken))]
	public partial bool UsePassword { get; set; }

	public bool UseToken
	{
		get => !UsePassword;
		set => UsePassword = !value;
	}

	[ObservableProperty]
	public partial string Server { get; set; } = "localhost:2786";

	[ObservableProperty]
	public partial string Token { get; set; } = "";

	[ObservableProperty]
	public partial string UserName { get; set; } = "";

	[ObservableProperty]
	public partial string Password { get; set; } = "";

	protected override async Task<bool> RunAsync()
	{
		if (string.IsNullOrWhiteSpace(Server))
		{
			Error = "A server address is needed.";
			return false;
		}

		LoginDto login;
		if (UsePassword)
		{
			if (string.IsNullOrWhiteSpace(UserName) || string.IsNullOrEmpty(Password))
			{
				Error = "Both username and password are needed.";
				return false;
			}

			login = await Main.Core.Call<LoginDto>(Sessions.App, "app.login", new
			{
				server = Server.Trim(),
				user = UserName.Trim(),
				password = Password,
			});
		}
		else
		{
			if (string.IsNullOrWhiteSpace(Token))
			{
				Error = "A token is needed.";
				return false;
			}

			login = await Main.Core.Call<LoginDto>(Sessions.App, "app.login", new
			{
				server = Server.Trim(),
				token = Token.Trim(),
			});
		}

		var node = Main.GetOrAddServer(login.Server);
		node.HasToken = true;
		node.User = login.User;
		node.IsConnected = true;
		Main.Toast("success", $"Signed in as {login.User}", login.Server);
		Main.Select(node);

		return true;
	}
}

public sealed partial class NewWorkspaceDialogViewModel : DialogViewModel
{
	private readonly string mDefaultParent;
	private bool mbNameEdited;
	private bool mbRootEdited;

	public NewWorkspaceDialogViewModel(MainViewModel main, string server, IEnumerable<string> streams) : base(main)
	{
		ServerAddress = server;
		mDefaultParent = PickDefaultParent(main, server);
		Streams = [.. streams];
		Stream = Streams.FirstOrDefault() ?? "";
		Name = SuggestName();
		Root = SuggestRoot(Name);
		mbNameEdited = false;
		mbRootEdited = false;
	}

	public override string Title => "New workspace";
	public override string Subtitle => $"Registers a workspace on {ServerAddress}, makes its folder here, and optionally syncs it.";
	public override string PrimaryText => SyncAfterCreate ? "Create & sync" : "Create";

	public string ServerAddress { get; }
	public ObservableCollection<string> Streams { get; }
	public string[] LineEndingChoices { get; } = ["Native", "LF", "CRLF"];

	[ObservableProperty]
	public partial string Name { get; set; } = "";

	[ObservableProperty]
	public partial string Stream { get; set; } = "";

	[ObservableProperty]
	public partial string Root { get; set; } = "";

	[ObservableProperty]
	public partial string LineEndings { get; set; } = "Native";

	[ObservableProperty]
	public partial string ViewText { get; set; } = "...";

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(PrimaryText))]
	public partial bool SyncAfterCreate { get; set; } = true;

	private static string PickDefaultParent(MainViewModel main, string server)
	{
		var existing = main.Servers
			.FirstOrDefault(node => string.Equals(node.Address, server, StringComparison.OrdinalIgnoreCase))
			?.Workspaces
			.Select(node => Path.GetDirectoryName(node.Root))
			.FirstOrDefault(parent => !string.IsNullOrWhiteSpace(parent));

		return existing ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Crumb");
	}

	private static (string Depot, string StreamLeaf) ParseStream(string stream)
	{
		var trimmed = stream.Trim().TrimStart('/');
		var parts = trimmed.Split('/', StringSplitOptions.RemoveEmptyEntries);
		return parts.Length switch
		{
			>= 2 => (parts[0], parts[1]),
			1 => (parts[0], ""),
			_ => ("", ""),
		};
	}

	private string SuggestName()
	{
		var (depot, leaf) = ParseStream(Stream);
		var user = Environment.UserName.ToLowerInvariant().Replace(' ', '-');

		if (depot.Length == 0)
		{
			return user;
		}

		var slug = string.Equals(leaf, "Main", StringComparison.OrdinalIgnoreCase) || leaf.Length == 0
			? depot.ToLowerInvariant()
			: $"{depot}-{leaf}".ToLowerInvariant();
		return $"{user}-{slug}";
	}

	private string SuggestRoot(string workspaceName)
	{
		var (depot, leaf) = ParseStream(Stream);
		var folder = depot.Length > 0 && (string.Equals(leaf, "Main", StringComparison.OrdinalIgnoreCase) || leaf.Length == 0)
			? depot
			: workspaceName;
		return Path.Combine(mDefaultParent, folder);
	}

	partial void OnStreamChanged(string value)
	{
		if (!mbNameEdited)
		{
			var suggested = SuggestName();
			Name = suggested;
			mbNameEdited = false;
		}

		if (!mbRootEdited)
		{
			Root = SuggestRoot(Name);
			mbRootEdited = false;
		}
	}

	partial void OnNameChanged(string value)
	{
		mbNameEdited = !string.Equals(value, SuggestName(), StringComparison.OrdinalIgnoreCase);

		if (!mbRootEdited)
		{
			Root = SuggestRoot(value);
			mbRootEdited = false;
		}
	}

	partial void OnRootChanged(string value)
	{
		mbRootEdited = !string.Equals(value, SuggestRoot(Name), StringComparison.OrdinalIgnoreCase);
	}

	[RelayCommand]
	private async Task Browse()
	{
		if (Main.Host is null)
		{
			return;
		}

		var folder = await Main.Host.PickFolderAsync("Where should the workspace live?");

		if (folder is not null)
		{
			Root = folder;
		}
	}

	protected override async Task<bool> RunAsync()
	{
		if (string.IsNullOrWhiteSpace(Name) || string.IsNullOrWhiteSpace(Stream) || string.IsNullOrWhiteSpace(Root))
		{
			Error = "A name, a stream and a folder are needed.";
			return false;
		}

		var viewLines = ViewText
			.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
			.Select(line => line.Trim())
			.Where(line => line.Length > 0)
			.ToArray();

		var created = await Main.Core.Call<CreatedWorkspaceDto>(Sessions.Server(ServerAddress), "server.createWorkspace", new
		{
			name = Name.Trim(),
			stream = Stream,
			root = Root.Trim(),
			lineEndings = LineEndings,
			view = viewLines.Length > 0 ? viewLines : ["..."],
			host = Environment.MachineName,
		});

		await Main.AddWorkspaceAsync(created.Root);

		if (SyncAfterCreate && Main.Page is WorkspaceViewModel workspace)
		{
			Main.Toast("info", $"Workspace {Name} created", "Syncing files from head…");
			_ = workspace.RunSyncAsync(null, force: false);
		}
		else
		{
			Main.Toast("success", $"Workspace {Name} is ready", "Sync it to bring its files down.");
		}

		return true;
	}
}

/// <summary>One row of a sync preview.</summary>
public sealed class SyncPreviewRow(SyncFileDto file)
{
	public string Path { get; } = file.Path;
	public string Action { get; } = file.Action;
	public string Label { get; } = file.Action.ToUpperInvariant();
	public string Detail { get; } = file.Reason.Length > 0 ? file.Reason : file.Change > 0 ? $"@{file.Change} · {Fmt.Bytes(file.Size)}" : "";

	public string Kind { get; } = file.Action switch
	{
		"added" => "add",
		"updated" or "refreshed" => "edit",
		"deleted" => "delete",
		"blocked" => "resolve",
		"skipped" => "hijacked",
		_ => "unchanged",
	};
}

public sealed partial class SyncDialogViewModel : DialogViewModel
{
	private readonly string[]? mScopePaths;
	private readonly string mScopeLabel;

	public SyncDialogViewModel(MainViewModel main, WorkspaceViewModel workspace, string[]? scopePaths = null, string? scopeLabel = null)
		: base(main)
	{
		Workspace = workspace;
		mScopePaths = scopePaths is { Length: > 0 } ? scopePaths : null;
		mScopeLabel = scopeLabel ?? (mScopePaths is { Length: 1 } ? mScopePaths[0] : mScopePaths is { Length: > 1 } ? $"{mScopePaths.Length} selected items" : "");
	}

	public WorkspaceViewModel Workspace { get; }
	public bool HasScope => mScopePaths is not null;
	public string ScopeLabel => mScopeLabel;
	public bool CanPickFileRevision => mScopePaths is { Length: 1 } && !mScopePaths[0].EndsWith("...", StringComparison.Ordinal);

	public override string Title => HasScope ? "Get revision" : "Sync";
	public override string Subtitle => HasScope
		? $"Sync {mScopeLabel} in {Workspace.Name} to head, a specific changelist, a file revision, or remove it from the workspace."
		: $"Bring {Workspace.Name} to the newest change of {Workspace.Stream}, or to an earlier one.";

	public override string PrimaryText => TargetMode switch
	{
		"none" => "Remove from workspace",
		"change" => $"Sync to @{ChangeText.Trim().TrimStart('@')}",
		"rev" => $"Get #{RevisionText.Trim().TrimStart('#')}",
		_ => KeepLocal ? "Flush to head" : "Sync to head",
	};

	public override bool IsDanger => TargetMode == "none" && !KeepLocal;
	public override double Width => 580;

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(PrimaryText), nameof(IsDanger), nameof(ToHead), nameof(ToChange), nameof(ToRevision), nameof(ToNone))]
	public partial string TargetMode { get; set; } = "head";

	public bool ToHead { get => TargetMode == "head"; set { if (value) TargetMode = "head"; } }
	public bool ToChange { get => TargetMode == "change"; set { if (value) TargetMode = "change"; } }
	public bool ToRevision { get => TargetMode == "rev"; set { if (value) TargetMode = "rev"; } }
	public bool ToNone { get => TargetMode == "none"; set { if (value) TargetMode = "none"; } }

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(PrimaryText))]
	public partial string ChangeText { get; set; } = "";

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(PrimaryText))]
	public partial string RevisionText { get; set; } = "";

	[ObservableProperty]
	public partial bool Force { get; set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(PrimaryText), nameof(IsDanger))]
	public partial bool KeepLocal { get; set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(HasPreview))]
	public partial string PreviewSummary { get; set; } = "";

	public bool HasPreview => PreviewSummary.Length > 0;

	public ObservableCollection<SyncPreviewRow> PreviewRows { get; } = [];

	private (ulong? Change, ulong? Revision, bool None) ResolveTarget()
	{
		switch (TargetMode)
		{
			case "none":
				return (null, null, true);
			case "change":
				if (ulong.TryParse(ChangeText.Trim().TrimStart('@'), out var change) && change > 0)
				{
					return (change, null, false);
				}

				throw new CoreException("ws.sync", "Type a change number, such as 1204.", "None", [], []);
			case "rev":
				if (ulong.TryParse(RevisionText.Trim().TrimStart('#'), out var rev) && rev > 0)
				{
					return (null, rev, false);
				}

				throw new CoreException("ws.sync", "Type a file revision number, such as 3.", "None", [], []);
			default:
				return (null, null, false);
		}
	}

	[RelayCommand]
	private async Task Preview()
	{
		Error = "";
		IsWorking = true;

		try
		{
			var (change, revision, none) = ResolveTarget();
			var result = await Workspace.SyncAsync(change, Force, preview: true, mScopePaths, allowMassDelete: false, none: none, keep: KeepLocal, revision: revision);
			PreviewRows.Clear();

			foreach (var file in (result.Files ?? []).Take(2000))
			{
				PreviewRows.Add(new SyncPreviewRow(file));
			}

			var files = result.Files ?? [];
			PreviewSummary = files.Count == 0
				? (none ? "Nothing to remove." : $"Already at @{result.Target}. Nothing to do.")
				: $"{files.Count(file => file.Action == "added")} to add, {files.Count(file => file.Action == "updated")} to update, " +
				  $"{files.Count(file => file.Action == "deleted")} to delete, {files.Count(file => file.Action == "blocked")} blocked" +
				  (none ? " · #none" : $" · target @{result.Target}");
		}
		catch (CoreException exception)
		{
			Error = exception.Message;
		}
		finally
		{
			IsWorking = false;
		}
	}

	protected override async Task<bool> RunAsync()
	{
		var (change, revision, none) = ResolveTarget();
		Main.CloseDialog();
		await Workspace.RunSyncAsync(change, Force, mScopePaths, confirmed: false, none: none, keep: KeepLocal, revision: revision);

		return true;
	}
}

public sealed class ConfirmDialogViewModel(MainViewModel main, string title, string message, string primary, bool danger, Func<Task> action)
	: DialogViewModel(main)
{
	public override string Title { get; } = title;
	public string Message { get; } = message;
	public override string PrimaryText { get; } = primary;
	public override bool IsDanger { get; } = danger;

	protected override async Task<bool> RunAsync()
	{
		await action();
		return true;
	}
}

/// <summary>A pending change the change picker offers, or the new change it can make.</summary>
public sealed record ChangeChoice(string Change, string Title, bool IsNew = false)
{
	public string Icon => IsNew ? "\uE710" : "\uE8F1";
}

/// <summary>
/// Asks which pending change files go into before they're opened, as P4V does when it checks out, adds, deletes or
/// reconciles: the default change, a numbered one, or a new one described here. It offers the change last picked first, or
/// the one the caller prefers.
/// </summary>
public sealed partial class ChooseChangeDialogViewModel : DialogViewModel
{
	private readonly WorkspaceViewModel mWorkspace;
	private readonly Func<string, Task> mOpen;

	public ChooseChangeDialogViewModel(MainViewModel main, WorkspaceViewModel workspace, string title, string message, string primary,
		bool danger, Func<string, Task> open, string? prefer = null)
		: base(main)
	{
		mWorkspace = workspace;
		mOpen = open;
		Title = title;
		Subtitle = message;
		PrimaryText = primary;
		IsDanger = danger;
		Choices = [.. workspace.Changes.Targets.Select(target => new ChangeChoice(target.Change, target.Title)), new ChangeChoice("", "New pending change", IsNew: true)];
		Selected = Choices.FirstOrDefault(choice => choice.Change == (prefer ?? workspace.LastOpenChange)) ?? Choices[0];
	}

	public override string Title { get; }
	public override string Subtitle { get; }
	public override string PrimaryText { get; }
	public override bool IsDanger { get; }

	public List<ChangeChoice> Choices { get; }

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(IsNew))]
	public partial ChangeChoice? Selected { get; set; }

	[ObservableProperty]
	public partial string NewDescription { get; set; } = "";

	public bool IsNew => Selected?.IsNew == true;

	protected override async Task<bool> RunAsync()
	{
		if (Selected is not { } selected)
		{
			Error = "Pick a change.";
			return false;
		}

		var change = selected.Change;

		if (selected.IsNew)
		{
			if (string.IsNullOrWhiteSpace(NewDescription))
			{
				Error = "Describe the new change.";
				return false;
			}

			var created = await mWorkspace.Call<PendingChangeDto>("ws.change.new", new { description = NewDescription.Trim() });
			change = created.Change;
		}

		mWorkspace.LastOpenChange = change;

		// The dialog closes as the work starts: the work shows its own progress and reports its own failures.
		_ = mOpen(change);
		return true;
	}
}

public sealed partial class PromptDialogViewModel(MainViewModel main, string title, string label, string initial, string primary, Func<string, Task> action, bool multiline = false, string subtitle = "")
	: DialogViewModel(main)
{
	public override string Title { get; } = title;
	public override string Subtitle { get; } = subtitle;
	public string Label { get; } = label;
	public override string PrimaryText { get; } = primary;
	public bool IsMultiline { get; } = multiline;

	[ObservableProperty]
	public partial string Text { get; set; } = initial;

	protected override async Task<bool> RunAsync()
	{
		if (string.IsNullOrWhiteSpace(Text))
		{
			Error = $"{Label} can't be empty.";
			return false;
		}

		await action(Text.Trim());
		return true;
	}
}

public sealed record AiProviderChoice(string Id, string Label)
{
	public override string ToString() => Label;
}

public sealed partial class AiSettingsDialogViewModel : DialogViewModel
{
	private readonly Action? mAfterSave;

	public AiSettingsDialogViewModel(MainViewModel main, Action? afterSave = null) : base(main)
	{
		mAfterSave = afterSave;
		var settings = main.Settings.Current;
		SelectedProvider = Providers.FirstOrDefault(choice => choice.Id == settings.AiProvider) ?? Providers[0];
		Model = string.IsNullOrWhiteSpace(settings.GeminiModel) ? DescriptionGenerator.DefaultModel : settings.GeminiModel;
		AgyPath = settings.AgyPath;
		RefreshStatus();
	}

	public override string Title => "CL description generator";
	public override string Subtitle => "Uses the Google AI API (fast, no extra install) or the Antigravity CLI (agy). The API key is encrypted beside Loaf.json, never inside it.";
	public override string PrimaryText => "Save";
	public override double Width => 500;

	public AiProviderChoice[] Providers { get; } =
	[
		new("auto", "Auto (API key, then agy CLI)"),
		new("gemini", "Google AI API (Gemini)"),
		new("agy", "Antigravity CLI (agy)"),
	];

	[ObservableProperty]
	public partial AiProviderChoice SelectedProvider { get; set; }

	[ObservableProperty]
	public partial string ApiKeyInput { get; set; } = "";

	[ObservableProperty]
	public partial string Model { get; set; } = DescriptionGenerator.DefaultModel;

	[ObservableProperty]
	public partial string AgyPath { get; set; } = "";

	[ObservableProperty]
	public partial string ApiKeyStatus { get; set; } = "";

	[ObservableProperty]
	public partial bool HasSavedApiKey { get; set; }

	[ObservableProperty]
	public partial string AgyStatus { get; set; } = "";

	partial void OnAgyPathChanged(string value) => UpdateAgyStatus(value);

	private void RefreshStatus()
	{
		HasSavedApiKey = Main.Settings.HasSavedApiKey;
		_ = Main.Settings.GetEffectiveApiKey(out var source);
		ApiKeyStatus = source switch
		{
			"saved" => "Key saved encrypted on this machine. Leave blank to keep it.",
			"GEMINI_API_KEY" => "Using GEMINI_API_KEY from the environment.",
			"GOOGLE_API_KEY" => "Using GOOGLE_API_KEY from the environment.",
			_ => "Not set. Paste a key from Google AI Studio or set GEMINI_API_KEY.",
		};
		UpdateAgyStatus(AgyPath);
	}

	private void UpdateAgyStatus(string customPath)
	{
		var found = DescriptionGenerator.FindAgy(customPath);
		AgyStatus = found is not null
			? $"Found: {found}"
			: string.IsNullOrWhiteSpace(customPath)
				? "Not found on PATH."
				: "No file found at that path.";
	}

	[RelayCommand]
	private void ClearApiKey()
	{
		Main.Settings.SaveApiKey(null);
		ApiKeyInput = "";
		RefreshStatus();
	}

	protected override Task<bool> RunAsync()
	{
		var settings = Main.Settings.Current;
		settings.AiProvider = SelectedProvider.Id;
		settings.GeminiModel = string.IsNullOrWhiteSpace(Model) ? DescriptionGenerator.DefaultModel : Model.Trim();
		settings.AgyPath = AgyPath.Trim();

		try
		{
			if (!string.IsNullOrWhiteSpace(ApiKeyInput))
			{
				Main.Settings.SaveApiKey(ApiKeyInput);
			}
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
		{
			Error = $"Couldn't save the API key: {exception.Message}";
			return Task.FromResult(false);
		}

		Main.Settings.Save();
		mAfterSave?.Invoke();
		return Task.FromResult(true);
	}
}

/// <summary>Creates a pancake release stack for the workspace's stream.</summary>
public sealed partial class CreateStackDialogViewModel(MainViewModel main, WorkspaceViewModel workspace, Action<string> afterCreate) : DialogViewModel(main)
{
	public override string Title => "New stack";
	public override string Subtitle => $"Creates a named line of releases for {workspace.Stream}.";
	public override string PrimaryText => "Create";

	[ObservableProperty]
	public partial string Name { get; set; } = "";

	protected override async Task<bool> RunAsync()
	{
		var name = Name.Trim();

		if (name.Length == 0)
		{
			Error = "Give the stack a name, such as game or loaf.";
			return false;
		}

		var result = await workspace.Call<CreateStackDto>("ws.stack.create", new { name });
		var createdName = result.Stack?.Name is { Length: > 0 } actual ? actual : name;
		Main.Toast("success", result.Created ? $"Created stack {createdName}" : $"Stack {createdName} already exists", workspace.Stream);
		afterCreate(createdName);
		return true;
	}
}

/// <summary>Tags a submitted change of the stream as a new pancake release version.</summary>
public sealed partial class PublishPancakeDialogViewModel(MainViewModel main, WorkspaceViewModel workspace, string stack, Action<string> afterPublish) : DialogViewModel(main)
{
	public override string Title => $"Publish on {stack}";
	public override string Subtitle => $"Tags a submitted change of {workspace.Stream} as a release version.";
	public override string PrimaryText => "Publish";
	public override double Width => 500;

	[ObservableProperty]
	public partial string Version { get; set; } = "";

	[ObservableProperty]
	public partial string ChangeText { get; set; } = "";

	[ObservableProperty]
	public partial string Notes { get; set; } = "";

	protected override async Task<bool> RunAsync()
	{
		var version = Version.Trim();

		if (version.Length == 0)
		{
			Error = "Enter a version name, such as 1.0.0.";
			return false;
		}

		ulong change = 0;
		var rawChange = ChangeText.Trim().TrimStart('@');

		if (rawChange.Length > 0 && (!ulong.TryParse(rawChange, out change) || change == 0))
		{
			Error = "Change must be a positive number, or left blank for the server's newest change.";
			return false;
		}

		var result = await workspace.Call<PublishPancakeDto>("ws.pancake.publish", new
		{
			stack,
			version,
			change,
			notes = Notes.Trim(),
		});

		var publishedVersion = result.Pancake?.Version is { Length: > 0 } actual ? actual : version;
		var publishedChange = result.Pancake?.Change ?? change;

		if (!result.HasRecipe)
		{
			Main.Toast("warning", $"Published {stack}@{publishedVersion} (@{publishedChange})", $"{workspace.Stream}@{publishedChange} has no Pancake.cdf at its root, so it can't be built yet.");
		}
		else
		{
			Main.Toast("success", $"Published {stack}@{publishedVersion}", $"Tagged @{publishedChange}.");
		}

		afterPublish(publishedVersion);
		return true;
	}
}

/// <summary>Chooses where on this device to install a stack's pancake version.</summary>
public sealed partial class InstallPancakeDialogViewModel : DialogViewModel
{
	private readonly StacksViewModel mStacks;
	private readonly string mStack;
	private readonly string mVersion;
	private readonly ulong mChange;

	public InstallPancakeDialogViewModel(MainViewModel main, StacksViewModel stacks, string stack, string version, ulong change) : base(main)
	{
		mStacks = stacks;
		mStack = stack;
		mVersion = version;
		mChange = change;
		Folder = stacks.SuggestInstallFolder(stack);
	}

	public override string Title => $"Install {mStack}@{mVersion}";
	public override string Subtitle => mChange > 0
		? $"Fetches sources at @{mChange}, runs Pancake.cdf on this device, and swaps the built output into the folder below."
		: "Fetches the release sources, runs Pancake.cdf on this device, and swaps the built output into the folder below.";
	public override string PrimaryText => "Install";
	public override double Width => 520;

	[ObservableProperty]
	public partial string Folder { get; set; } = "";

	[ObservableProperty]
	public partial bool Rebuild { get; set; }

	[ObservableProperty]
	public partial bool StartAfter { get; set; }

	[RelayCommand]
	private async Task Browse()
	{
		if (Main.Host is { } host && await host.PickFolderAsync($"Install {mStack}@{mVersion} into…") is { } chosen)
		{
			Folder = chosen;
		}
	}

	protected override Task<bool> RunAsync()
	{
		var folder = Folder.Trim();

		if (folder.Length == 0)
		{
			Error = "Choose a folder on this device to install into.";
			return Task.FromResult(false);
		}

		if (!Path.IsPathRooted(folder))
		{
			Error = "Enter an absolute folder path.";
			return Task.FromResult(false);
		}

		_ = mStacks.InstallAsync(mStack, mVersion, folder, Rebuild, StartAfter);
		return Task.FromResult(true);
	}
}
