using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Loaf.ViewModels;

/// <summary>Something the palette can do: a command, a place to go, a file or a change.</summary>
public sealed class PaletteItem(string title, string subtitle, string icon, string group, Action run, string shortcut = "")
{
	public string Title { get; } = title;
	public string Subtitle { get; } = subtitle;
	public string Icon { get; } = icon;
	public string Group { get; } = group;
	public string Shortcut { get; } = shortcut;
	public bool HasShortcut => Shortcut.Length > 0;
	public Action Run { get; } = run;
	public string Haystack { get; } = $"{title} {subtitle}".ToLowerInvariant();
	public int Score { get; set; }
}

/// <summary>Ctrl+K: type to find any command, workspace, file or change, and Enter to go.</summary>
public sealed partial class PaletteViewModel(MainViewModel main) : ViewModelBase
{
	private const int kMaxResults = 60;
	private List<PaletteItem> mItems = [];

	public MainViewModel Main { get; } = main;

	[ObservableProperty]
	public partial string Query { get; set; } = "";

	[ObservableProperty]
	public partial IReadOnlyList<PaletteItem> Results { get; set; } = [];

	[ObservableProperty]
	public partial PaletteItem? Selected { get; set; }

	public void Open()
	{
		mItems = BuildItems();
		Query = "";
		Filter();
	}

	partial void OnQueryChanged(string value) => Filter();

	private List<PaletteItem> BuildItems()
	{
		var items = new List<PaletteItem>();
		var workspace = Main.CurrentWorkspace;

		void Command(string title, string subtitle, string icon, Action run, string shortcut = "") =>
			items.Add(new PaletteItem(title, subtitle, icon, "Commands", run, shortcut));

		if (workspace is not null)
		{
			Command("Sync to head", "Bring the workspace to the stream's newest change", "\uE895", () => _ = workspace.RunSyncAsync(null, false));
			Command("Sync…", "Choose a change, file rev, #none, preview, flush, or force", "\uE895", () => workspace.ShowSyncDialog(), "Ctrl Shift S");
			Command("Go to changelist…", "Jump straight to any submitted changelist number", "\uE81C", () => Main.GoToChangeCommand.Execute(null), "Ctrl G");
			Command("Workspace settings & view…", "Edit view rules, line endings, verify files, or switch stream", "\uE713", () => workspace.OpenWorkspaceSettingsCommand.Execute(null));
			Command("Merge from stream…", "Integrate changes from another stream into this workspace", "\uE8AB", () => workspace.OpenMergeStreamCommand.Execute(null));
			Command("Refresh", "Read status again", "\uE72C", () => _ = workspace.RefreshAllAsync(), "F5");
			Command("Reconcile", "Open files changed outside Crumb", "\uE762", () => workspace.ReconcileCommand.Execute(null));
			Command("Submit", "Submit the selected pending change", "\uE898", () => workspace.Changes.SubmitCommand.Execute(null), "Ctrl Enter");
			Command("Generate description", "Write a changelist description from its diffs", "\uE945", () => workspace.Changes.GenerateDescriptionCommand.Execute(null));
			Command("New pending change", "Make a numbered change to group work", "\uE710", () => workspace.Changes.NewChangeCommand.Execute(null));
			Command("Shelve the change", "Keep the selected pending change's files on the server", "\uE8B7", () => workspace.Changes.ShelveTarget(revert: false));
			Command("Shelve and revert the change", "Set the selected pending change aside", "\uE8B7", () => workspace.Changes.ShelveTarget(revert: true));
			Command("Revert unchanged files", "Close opened files equal to their base", "\uE7A7", () => workspace.Changes.RevertUnchangedCommand.Execute(null));
			Command("Revert adds missing from disk", "Close files opened for add that aren't on disk", "\uE7A7", () => workspace.Changes.RevertMissingAddsCommand.Execute(null));
			Command("Show changes", "", "\uE8F1", () => workspace.Tab = "changes", "Ctrl 1");
			Command("Show history", "", "\uE81C", () => workspace.Tab = "history", "Ctrl 2");
			Command("Show team", "Who has what open", "\uE716", () => workspace.Tab = "team", "Ctrl 3");
			Command("Show shelves", "Changes kept on the server without submitting", "\uE8B7", () => workspace.Tab = "shelves", "Ctrl 6");
			Command("Show stacks", "Pancake release stacks and versions for this stream", "\uE7B8", () => workspace.Tab = "stacks", "Ctrl 7");
			Command("Show workspace files", "The files on this machine", "\uE80F", () => workspace.SelectTabCommand.Execute("workspace"), "Ctrl 4");
			Command("Show the depot", "The stream as the server has it", "\uE968", () => workspace.SelectTabCommand.Execute("depot"), "Ctrl 5");
			Command(workspace.IsFilePaneOpen ? "Hide the file trees" : "Show the file trees", "", "\uE8A0", () => workspace.ToggleFilePaneCommand.Execute(null), "Ctrl B");
			Command("Reveal workspace folder", workspace.Root, "\uE838", () => Main.Host?.Reveal(workspace.Root));
		}

		Command("Connect to a server", "Log in with a token or username & password", "\uE968", () => Main.ConnectCommand.Execute(null));
		Command("Preferences…", "External diff/merge/editor tools, changelist prompt, double-click", "\uE713", () => Main.OpenPreferencesCommand.Execute(null));
		Command("CL description generator settings…", "Google AI API key, model, or agy CLI", "\uE945", () => Main.OpenAiSettings());
		Command("Open a workspace", "Add a workspace folder from this machine", "\uE8B7", () => Main.OpenWorkspaceCommand.Execute(null));
		Command(Main.IsDark ? "Switch to the light theme" : "Switch to the dark theme", "Brioche or Sourdough", Main.IsDark ? "\uE706" : "\uE708", () => Main.ToggleThemeCommand.Execute(null), "Ctrl Shift L");
		Command("Toggle the activity log", "What each operation printed", "\uE81C", () => Main.ToggleLogCommand.Execute(null), "Ctrl `");
		Command("All workspaces", "The start screen", "\uE80F", () => Main.GoHomeCommand.Execute(null), "Alt Home");
		Command(Main.IsSidebarOpen ? "Hide the servers sidebar" : "Show the servers sidebar", "Servers and workspaces down the left", "\uE700",
			() => Main.ToggleSidebarCommand.Execute(null), "Ctrl Shift B");

		if (Main.HasUpdate)
		{
			Command($"Restart for Loaf {Main.UpdateVersion}", "It's downloaded; Loaf closes and opens again", "\uE777", () => Main.RestartToUpdateCommand.Execute(null));
		}

		Command("Check for updates", $"This is Loaf {Main.Updater.Version}", "\uE777", () => Main.CheckForUpdatesCommand.Execute(null));

		foreach (var server in Main.Servers)
		{
			items.Add(new PaletteItem(server.Address, server.HasToken ? "Server" : "Server · not logged in", "\uE968", "Go to", () => Main.Select(server)));

			foreach (var node in server.Workspaces)
			{
				items.Add(new PaletteItem(node.DisplayName, $"{node.Stream} · {node.Root}", "\uE80F", "Go to", () => Main.Select(node)));
			}
		}

		if (workspace is not null)
		{
			foreach (var change in workspace.History.StreamChanges.Take(400))
			{
				var item = change;
				items.Add(new PaletteItem($"{item.NumberText} {item.Summary}", $"{item.User} · {item.When}", "\uE81C", "Changes",
					() => workspace.History.ShowChange(item.Number)));
			}

			var files = workspace.Files.IsLoaded
				? workspace.Files.AllFiles
				: workspace.Changes.AllFiles.ToList();

			foreach (var file in files)
			{
				var row = file;
				items.Add(new PaletteItem(row.FileName, row.Folder, "\uE8A5", "Files", () =>
				{
					if (row.IsOpened || row.State != "unchanged")
					{
						workspace.Tab = "changes";
						workspace.Changes.Reveal(row.Path);
					}
					else
					{
						workspace.SelectTabCommand.Execute("workspace");

						if (workspace.Files.Reveal(row.Path, clear_filter: true) is { } tree)
						{
							workspace.PreviewFile(tree, depot: false);
						}
					}
				}));
			}
		}

		return items;
	}

	private void Filter()
	{
		var query = Query.Trim().ToLowerInvariant();

		if (query.Length == 0)
		{
			Results = mItems.Where(item => item.Group is "Commands" or "Go to").Take(kMaxResults).ToList();
		}
		else
		{
			var scored = new List<PaletteItem>();

			foreach (var item in mItems)
			{
				var score = Score(item.Haystack, query);

				if (score > 0)
				{
					item.Score = score + (item.Group == "Commands" ? 8 : 0);
					scored.Add(item);
				}
			}

			Results = scored.OrderByDescending(item => item.Score).ThenBy(item => item.Title.Length).Take(kMaxResults).ToList();
		}

		Selected = Results.FirstOrDefault();
	}

	/// <summary>A subsequence match, scored up for runs, word starts and an early first letter. 0 when it doesn't match.</summary>
	private static int Score(string haystack, string query)
	{
		var contains = haystack.IndexOf(query, StringComparison.Ordinal);

		if (contains >= 0)
		{
			return 1000 - contains + (contains == 0 || haystack[contains - 1] is ' ' or '/' or '.' or '#' or '@' ? 200 : 0);
		}

		var score = 0;
		var run = 0;
		var position = 0;

		foreach (var character in query)
		{
			if (character == ' ')
			{
				continue;
			}

			var found = haystack.IndexOf(character, position);

			if (found < 0)
			{
				return 0;
			}

			run = found == position ? run + 1 : 0;
			score += 10 + run * 6 + (found == 0 || haystack[found - 1] is ' ' or '/' or '.' or '_' or '-' ? 12 : 0);
			position = found + 1;
		}

		return score;
	}

	public void Move(int delta)
	{
		if (Results.Count == 0)
		{
			return;
		}

		var index = Selected is null ? -1 : IndexOf(Selected);
		index = Math.Clamp(index + delta, 0, Results.Count - 1);
		Selected = Results[index];
	}

	private int IndexOf(PaletteItem item)
	{
		for (var index = 0; index < Results.Count; index++)
		{
			if (ReferenceEquals(Results[index], item))
			{
				return index;
			}
		}

		return -1;
	}

	[RelayCommand]
	public void Execute(PaletteItem? item)
	{
		item ??= Selected;

		if (item is null)
		{
			return;
		}

		Main.IsPaletteOpen = false;
		item.Run();
	}
}
