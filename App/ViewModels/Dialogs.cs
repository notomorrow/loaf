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
	public override string Subtitle => "Paste the token crumbd init or crumbd user token printed. It's stored in Crumb's credentials, never in Loaf.";
	public override string PrimaryText => "Connect";

	[ObservableProperty]
	public partial string Server { get; set; } = "localhost:2786";

	[ObservableProperty]
	public partial string Token { get; set; } = "";

	protected override async Task<bool> RunAsync()
	{
		if (string.IsNullOrWhiteSpace(Server) || string.IsNullOrWhiteSpace(Token))
		{
			Error = "Both the server and a token are needed.";
			return false;
		}

		var login = await Main.Core.Call<LoginDto>(Sessions.App, "app.login", new { server = Server.Trim(), token = Token.Trim() });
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
	private bool mbRootEdited;

	public NewWorkspaceDialogViewModel(MainViewModel main, string server, IEnumerable<string> streams) : base(main)
	{
		ServerAddress = server;
		Streams = [.. streams];
		Stream = Streams.FirstOrDefault() ?? "";
		Name = SuggestName();
	}

	public override string Title => "New workspace";
	public override string Subtitle => $"Registers a workspace on {ServerAddress} and makes its folder here.";
	public override string PrimaryText => "Create";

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

	private string SuggestName()
	{
		var stream = Fmt.FileName(Stream).ToLowerInvariant();
		var user = Environment.UserName.ToLowerInvariant().Replace(' ', '-');
		return stream.Length > 0 ? $"{user}-{stream}" : user;
	}

	partial void OnStreamChanged(string value) => Name = SuggestName();

	partial void OnNameChanged(string value)
	{
		if (!mbRootEdited)
		{
			Root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Crumb", value);
			mbRootEdited = false;
		}
	}

	partial void OnRootChanged(string value)
	{
		var suggested = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Crumb", Name);
		mbRootEdited = !string.Equals(value, suggested, StringComparison.OrdinalIgnoreCase);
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

		var created = await Main.Core.Call<CreatedWorkspaceDto>(Sessions.Server(ServerAddress), "server.createWorkspace", new
		{
			name = Name.Trim(),
			stream = Stream,
			root = Root.Trim(),
			lineEndings = LineEndings,
			host = Environment.MachineName,
		});

		Main.Toast("success", $"Workspace {Name} is ready", "Sync it to bring its files down.");
		await Main.AddWorkspaceAsync(created.Root);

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

public sealed partial class SyncDialogViewModel(MainViewModel main, WorkspaceViewModel workspace) : DialogViewModel(main)
{
	public WorkspaceViewModel Workspace { get; } = workspace;
	public override string Title => "Sync";
	public override string Subtitle => $"Bring {Workspace.Name} to the newest change of {Workspace.Stream}, or to an earlier one.";
	public override string PrimaryText => ToHead ? "Sync to head" : $"Sync to @{ChangeText.Trim().TrimStart('@')}";
	public override double Width => 560;

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(PrimaryText))]
	public partial bool ToHead { get; set; } = true;

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(PrimaryText))]
	public partial string ChangeText { get; set; } = "";

	[ObservableProperty]
	public partial bool Force { get; set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(HasPreview))]
	public partial string PreviewSummary { get; set; } = "";

	public bool HasPreview => PreviewSummary.Length > 0;

	public ObservableCollection<SyncPreviewRow> PreviewRows { get; } = [];

	private ulong? Target()
	{
		if (ToHead)
		{
			return null;
		}

		if (ulong.TryParse(ChangeText.Trim().TrimStart('@'), out var change) && change > 0)
		{
			return change;
		}

		throw new CoreException("ws.sync", "Type a change number, such as 1204.", "None", [], []);
	}

	[RelayCommand]
	private async Task Preview()
	{
		Error = "";
		IsWorking = true;

		try
		{
			var result = await Workspace.SyncAsync(Target(), Force, preview: true);
			PreviewRows.Clear();

			foreach (var file in (result.Files ?? []).Take(2000))
			{
				PreviewRows.Add(new SyncPreviewRow(file));
			}

			var files = result.Files ?? [];
			PreviewSummary = files.Count == 0
				? $"Already at @{result.Target}. Nothing to do."
				: $"{files.Count(file => file.Action == "added")} to add, {files.Count(file => file.Action == "updated")} to update, " +
				  $"{files.Count(file => file.Action == "deleted")} to delete, {files.Count(file => file.Action == "blocked")} blocked · target @{result.Target}";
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
		var target = Target();
		Main.CloseDialog();
		await Workspace.RunSyncAsync(target, Force);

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
/// reconciles: the default change, a numbered one, or a new one described here. It offers the change last picked first.
/// </summary>
public sealed partial class ChooseChangeDialogViewModel : DialogViewModel
{
	private readonly WorkspaceViewModel mWorkspace;
	private readonly Func<string, Task> mOpen;

	public ChooseChangeDialogViewModel(MainViewModel main, WorkspaceViewModel workspace, string title, string message, string primary,
		bool danger, Func<string, Task> open)
		: base(main)
	{
		mWorkspace = workspace;
		mOpen = open;
		Title = title;
		Subtitle = message;
		PrimaryText = primary;
		IsDanger = danger;
		Choices = [.. workspace.Changes.Targets.Select(target => new ChangeChoice(target.Change, target.Title)), new ChangeChoice("", "New pending change", IsNew: true)];
		Selected = Choices.FirstOrDefault(choice => choice.Change == workspace.LastOpenChange) ?? Choices[0];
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

public sealed partial class PromptDialogViewModel(MainViewModel main, string title, string label, string initial, string primary, Func<string, Task> action, bool multiline = false)
	: DialogViewModel(main)
{
	public override string Title { get; } = title;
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
