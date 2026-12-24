using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text.Json;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Loaf.Bridge;
using Loaf.Services;

namespace Loaf.ViewModels;

/// <summary>One release stack in the stream.</summary>
public sealed class StackItem(StackDto stack, InstalledPancakeDto? installed = null, string installedFolder = "")
{
	public StackDto Stack { get; } = stack;
	public string Name { get; } = stack.Name;
	public string Stream { get; } = stack.Stream;
	public string TopVersion { get; } = stack.TopVersion;
	public ulong TopChange { get; } = stack.TopChange;
	public bool HasTop { get; } = stack.TopVersion.Length > 0;
	public string TopText { get; } = stack.TopVersion.Length > 0 ? $"{stack.TopVersion} · @{stack.TopChange}" : "No releases yet";
	public string Created { get; } = Fmt.Relative(stack.Created);
	public string CreatedFull { get; } = Fmt.Full(stack.Created);

	public InstalledPancakeDto? Installed { get; } = installed;
	public string InstalledFolder { get; } = installed is not null ? installedFolder : "";
	public bool HasInstalled { get; } = installed is not null;
	public bool IsUpToDate { get; } = installed is not null && stack.TopVersion.Length > 0
		&& string.Equals(installed.Version, stack.TopVersion, StringComparison.OrdinalIgnoreCase);
	public bool HasUpdate { get; } = installed is not null && stack.TopVersion.Length > 0
		&& !string.Equals(installed.Version, stack.TopVersion, StringComparison.OrdinalIgnoreCase);
	public bool CanLaunch { get; } = installed is { Run.Length: > 0 };
	public string InstalledSummary { get; } = installed is null ? ""
		: $"Installed {installed.Version} (@{installed.Change}) in {installedFolder}";
	public string InstallBadgeText { get; } = installed is null ? ""
		: stack.TopVersion.Length > 0 && !string.Equals(installed.Version, stack.TopVersion, StringComparison.OrdinalIgnoreCase)
			? $"UPDATE {installed.Version} → {stack.TopVersion}"
			: $"INSTALLED {installed.Version}";
	public string InstallBadgeKind { get; } = installed is not null && stack.TopVersion.Length > 0
		&& !string.Equals(installed.Version, stack.TopVersion, StringComparison.OrdinalIgnoreCase)
			? "warning"
			: "success";
	public string UpdateButtonText { get; } = stack.TopVersion.Length > 0 ? $"Update to {stack.TopVersion}" : "Update";
	public string Search { get; } = $"{stack.Name} {stack.TopVersion} {stack.Stream}".ToLowerInvariant();
}

/// <summary>One published release (pancake) on a stack.</summary>
public sealed class PancakeItem(PancakeDto pancake, bool isTop, bool isInstalled)
{
	public PancakeDto Pancake { get; } = pancake;
	public string Stack { get; } = pancake.Stack;
	public string Version { get; } = pancake.Version;
	public string Spec { get; } = $"{pancake.Stack}@{pancake.Version}";
	public uint Number { get; } = pancake.Number;
	public string NumberText { get; } = $"#{pancake.Number}";
	public ulong Change { get; } = pancake.Change;
	public string ChangeText { get; } = $"@{pancake.Change}";
	public string User { get; } = pancake.User;
	public string Initials { get; } = Fmt.Initials(pancake.User);
	public IBrush Avatar { get; } = Fmt.Avatar(pancake.User);
	public string When { get; } = Fmt.Relative(pancake.Time);
	public string WhenFull { get; } = Fmt.Full(pancake.Time);
	public bool Withdrawn { get; } = pancake.Withdrawn;
	public bool IsTop { get; } = isTop;
	public bool IsInstalled { get; } = isInstalled;
	public string Summary { get; } = Fmt.FirstLine(pancake.Notes) is { Length: > 0 } line ? line : "(no release notes)";
	public string Notes { get; } = pancake.Notes.Trim() is { Length: > 0 } text ? text : "(no release notes)";
	public string Detail { get; } = $"{Fmt.Full(pancake.Time)} · @{pancake.Change} · #{pancake.Number} · by {pancake.User}";
	public bool HasBadge { get; } = pancake.Withdrawn || isInstalled || isTop;
	public string BadgeText { get; } = pancake.Withdrawn ? "WITHDRAWN"
		: isInstalled ? "INSTALLED"
		: isTop ? "LATEST"
		: "";
	public string BadgeKind { get; } = pancake.Withdrawn ? "delete"
		: isInstalled ? "success"
		: isTop ? "accent"
		: "unchanged";
	public string WithdrawActionText { get; } = pancake.Withdrawn ? "Restore" : "Withdraw";
}

/// <summary>
/// The Stacks tab: pancake release stacks for this stream, each stack's published versions, and installing or updating
/// a chosen version onto this device.
/// </summary>
public sealed partial class StacksViewModel : ViewModelBase
{
	private static readonly TimeSpan sPatience = TimeSpan.FromMilliseconds(120);
	private static readonly TimeSpan sFresh = TimeSpan.FromSeconds(4);
	private static readonly TimeSpan sRest = TimeSpan.FromSeconds(60);
	private const int kMaxBuildOutputLines = 200;

	private List<StackItem> mAll = [];
	private CancellationTokenSource mLoad = new();
	private CancellationTokenSource mListPancakes = new();
	private CancellationTokenSource? mInstallCts;
	private DateTime mLoadedAt = DateTime.MinValue;
	private DateTime mFailedAt = DateTime.MinValue;
	private StackItem? mDescribed;
	private string? mWantedStack;
	private string? mWantedVersion;
	private bool mbArranging;

	public StacksViewModel(WorkspaceViewModel workspace)
	{
		Workspace = workspace;
	}

	public WorkspaceViewModel Workspace { get; }
	private MainViewModel Main => Workspace.Main;

	[ObservableProperty]
	public partial IReadOnlyList<StackItem> Stacks { get; set; } = [];

	[ObservableProperty]
	public partial string Filter { get; set; } = "";

	[ObservableProperty]
	public partial bool ShowWithdrawn { get; set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(HasNote))]
	public partial string Note { get; set; } = "";

	public bool HasNote => Note.Length > 0;

	[ObservableProperty]
	public partial bool IsLoaded { get; set; }

	[ObservableProperty]
	public partial bool IsLoading { get; set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(HasDetail), nameof(CanInstallSelected))]
	public partial StackItem? Selected { get; set; }

	public bool HasDetail => Selected is not null;

	[ObservableProperty]
	public partial IReadOnlyList<PancakeItem> Pancakes { get; set; } = [];

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(HasPancakesNote))]
	public partial string PancakesNote { get; set; } = "";

	public bool HasPancakesNote => PancakesNote.Length > 0;

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(HasSelectedPancake), nameof(CanInstallSelected), nameof(InstallButtonText))]
	public partial PancakeItem? SelectedPancake { get; set; }

	public bool HasSelectedPancake => SelectedPancake is not null;

	public bool CanInstallSelected => !IsInstalling && (SelectedPancake is not null || Selected is { HasTop: true });

	public string InstallButtonText => SelectedPancake is { } pancake
		? $"Install {pancake.Version}…"
		: Selected is { HasTop: true } stack
			? $"Install {stack.TopVersion}…"
			: "Install…";

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(CanInstallSelected), nameof(HasInstallPanel))]
	public partial bool IsInstalling { get; set; }

	[ObservableProperty]
	public partial string InstallTitle { get; set; } = "";

	[ObservableProperty]
	public partial string InstallStatus { get; set; } = "";

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(HasInstallError), nameof(HasInstallPanel))]
	public partial string InstallError { get; set; } = "";

	public bool HasInstallError => InstallError.Length > 0;

	public bool HasInstallPanel => IsInstalling || HasInstallError;

	public ObservableCollection<string> InstallOutput { get; } = [];

	public void Close()
	{
		mLoad.Cancel();
		mListPancakes.Cancel();
		mInstallCts?.Cancel();
	}

	public Task KeepUpAsync() => DateTime.UtcNow - mLoadedAt > sFresh ? FollowAsync() : Task.CompletedTask;

	public Task FollowAsync() => DateTime.UtcNow - mFailedAt > sRest ? LoadAsync(quiet: true) : Task.CompletedTask;

	public string InstallKey(string stack) => $"{Workspace.Server.Trim().ToLowerInvariant()}|{stack.Trim().ToLowerInvariant()}";

	public string? GetRememberedFolder(string stack)
	{
		var key = InstallKey(stack);

		foreach (var (savedKey, folder) in Main.Settings.Current.StackInstallFolders)
		{
			if (string.Equals(savedKey, key, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(folder))
			{
				return folder;
			}
		}

		return null;
	}

	public void RememberFolder(string stack, string folder)
	{
		var key = InstallKey(stack);
		var existingKey = Main.Settings.Current.StackInstallFolders.Keys
			.FirstOrDefault(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase));

		if (existingKey is not null && existingKey != key)
		{
			Main.Settings.Current.StackInstallFolders.Remove(existingKey);
		}

		Main.Settings.Current.StackInstallFolders[key] = folder;
		Main.Settings.Save();
	}

	public string SuggestInstallFolder(string stack)
	{
		if (GetRememberedFolder(stack) is { Length: > 0 } remembered)
		{
			return remembered;
		}

		return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Crumb", "Apps", stack);
	}

	public async Task LoadAsync(bool quiet = false)
	{
		mLoad.Cancel();
		var load = mLoad = new CancellationTokenSource();
		IsLoading = !quiet;

		try
		{
			var stacks = (await Workspace.Look<StacksDto>("depot", "ws.stacks", cancel: load.Token)).Stacks ?? [];

			if (load.IsCancellationRequested)
			{
				return;
			}

			var items = new List<StackItem>(stacks.Count);

			foreach (var stack in stacks)
			{
				var (installed, folder) = await InspectRememberedAsync(stack.Name, load.Token);

				if (load.IsCancellationRequested)
				{
					return;
				}

				items.Add(new StackItem(stack, installed, folder));
			}

			mAll = items;
			mLoadedAt = DateTime.UtcNow;
			mFailedAt = DateTime.MinValue;
			IsLoaded = true;
			Arrange();
		}
		catch (OperationCanceledException)
		{
			// Replaced by a newer load.
		}
		catch (CoreException exception)
		{
			if (!load.IsCancellationRequested)
			{
				mFailedAt = DateTime.UtcNow;
				Note = mAll.Count == 0 ? $"Couldn't read the stacks. {exception.Message}" : "";
			}
		}
		finally
		{
			if (ReferenceEquals(mLoad, load))
			{
				IsLoading = false;
			}
		}
	}

	private async Task<(InstalledPancakeDto? Installed, string Folder)> InspectRememberedAsync(string stack, CancellationToken cancel)
	{
		var folder = GetRememberedFolder(stack);

		if (string.IsNullOrWhiteSpace(folder))
		{
			return (null, "");
		}

		try
		{
			var result = await Main.Core.Call<InspectPancakeDto>(Sessions.App, "app.pancake.inspect", new { folder }, cancel: cancel);

			if (result.Installed is { } installed && string.Equals(installed.Stack, stack, StringComparison.OrdinalIgnoreCase))
			{
				return (installed, folder);
			}
		}
		catch (OperationCanceledException)
		{
			throw;
		}
		catch (CoreException)
		{
			// Folder disappeared or .pancake couldn't be read; treat as not installed.
		}

		return (null, "");
	}

	partial void OnFilterChanged(string value) => Arrange();

	partial void OnShowWithdrawnChanged(bool value)
	{
		if (Selected is { } stack)
		{
			_ = LoadPancakesAsync(stack, force: true);
		}
	}

	private void Arrange()
	{
		var words = Filter.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
		List<StackItem> shown = [.. mAll.Where(stack => words.Length == 0 || words.All(stack.Search.Contains))];
		var before = Selected?.Name;

		if (mWantedStack is { } wanted && shown.Any(s => string.Equals(s.Name, wanted, StringComparison.OrdinalIgnoreCase)))
		{
			before = wanted;
			mWantedStack = null;
		}

		mbArranging = true;

		if (!shown.SequenceEqual(Stacks))
		{
			Stacks = shown;
		}

		Selected = shown.FirstOrDefault(s => string.Equals(s.Name, before, StringComparison.OrdinalIgnoreCase)) ?? shown.FirstOrDefault();
		mbArranging = false;
		Note = shown.Count > 0 || !IsLoaded ? ""
			: words.Length > 0 && mAll.Count > 0 ? $"No stack here matches “{Filter.Trim()}”."
			: $"No pancake stacks belong to {Workspace.Stream} yet. Create a stack to publish versioned releases that teammates can build and install on their machines.";

		if (Workspace.IsStacksTab)
		{
			_ = LoadPancakesAsync(Selected, force: false);
		}
	}

	partial void OnSelectedChanged(StackItem? value)
	{
		OnPropertyChanged(nameof(InstallButtonText));

		if (!mbArranging)
		{
			_ = LoadPancakesAsync(value, force: false);
		}
	}

	private async Task LoadPancakesAsync(StackItem? item, bool force)
	{
		mListPancakes.Cancel();
		var load = mListPancakes = new CancellationTokenSource();
		var cancel = load.Token;

		if (item is null)
		{
			mDescribed = null;
			ShowPancakes([]);
			PancakesNote = "";
			return;
		}

		var same = !force && mDescribed is not null && string.Equals(mDescribed.Name, item.Name, StringComparison.OrdinalIgnoreCase);

		try
		{
			var reading = Workspace.Look<PancakesDto>("depot", "ws.pancakes", new
			{
				stack = item.Name,
				includeWithdrawn = ShowWithdrawn,
			}, cancel);

			if (!same && await Task.WhenAny(reading, Task.Delay(sPatience, cancel)) != reading && !cancel.IsCancellationRequested)
			{
				ShowPancakes([]);
			}

			var list = (await reading).Pancakes ?? [];

			if (cancel.IsCancellationRequested)
			{
				return;
			}

			mDescribed = item;
			var top = item.TopVersion;
			var installed = item.Installed?.Version ?? "";
			var rows = list.Select(p => new PancakeItem(
				p,
				isTop: !p.Withdrawn && top.Length > 0 && string.Equals(p.Version, top, StringComparison.OrdinalIgnoreCase),
				isInstalled: installed.Length > 0 && string.Equals(p.Version, installed, StringComparison.OrdinalIgnoreCase))).ToList();
			ShowPancakes(rows);
			PancakesNote = rows.Count > 0 ? ""
				: $"No versions published on {item.Name} yet. Publish a change from {item.Stream} to make the first pancake.";
		}
		catch (OperationCanceledException)
		{
			// Another stack was picked.
		}
		catch (CoreException exception)
		{
			if (!cancel.IsCancellationRequested && !same)
			{
				ShowPancakes([]);
				PancakesNote = $"Couldn't read releases for {item.Name}. {exception.Message}";
			}
		}
	}

	private void ShowPancakes(List<PancakeItem> items)
	{
		var previous = SelectedPancake?.Version;

		if (mWantedVersion is { } wanted && items.Any(p => string.Equals(p.Version, wanted, StringComparison.OrdinalIgnoreCase)))
		{
			previous = wanted;
			mWantedVersion = null;
		}

		Pancakes = items;
		SelectedPancake = items.FirstOrDefault(p => string.Equals(p.Version, previous, StringComparison.OrdinalIgnoreCase))
			?? items.FirstOrDefault(p => !p.Withdrawn)
			?? items.FirstOrDefault();
	}

	[RelayCommand]
	private Task Refresh() => LoadAsync();

	[RelayCommand]
	private void NewStack()
	{
		Main.ShowDialog(new CreateStackDialogViewModel(Main, Workspace, stackName =>
		{
			mWantedStack = stackName;
			_ = LoadAsync(quiet: true);
		}));
	}

	[RelayCommand]
	private void Publish()
	{
		if (Selected is not { } stack)
		{
			return;
		}

		Main.ShowDialog(new PublishPancakeDialogViewModel(Main, Workspace, stack.Name, version =>
		{
			mWantedStack = stack.Name;
			mWantedVersion = version;
			_ = LoadAsync(quiet: true);
		}));
	}

	[RelayCommand]
	private void InstallSelected()
	{
		if (Selected is not { } stack)
		{
			return;
		}

		if (SelectedPancake is { } pancake)
		{
			OpenInstallDialog(stack.Name, pancake.Version, pancake.Change);
		}
		else if (stack.HasTop)
		{
			OpenInstallDialog(stack.Name, stack.TopVersion, stack.TopChange);
		}
	}

	[RelayCommand]
	private void InstallVersion(PancakeItem? item)
	{
		var target = item ?? SelectedPancake;

		if (target is not null)
		{
			OpenInstallDialog(target.Stack, target.Version, target.Change);
		}
	}

	private void OpenInstallDialog(string stack, string version, ulong change)
	{
		if (IsInstalling)
		{
			Main.Toast("warning", "Another install is running", "Wait for it to finish or cancel it first.");
			return;
		}

		Main.ShowDialog(new InstallPancakeDialogViewModel(Main, this, stack, version, change));
	}

	[RelayCommand]
	private Task UpdateInstalled()
	{
		if (Selected is not { HasUpdate: true, InstalledFolder.Length: > 0 } stack)
		{
			return Task.CompletedTask;
		}

		return InstallAsync(stack.Name, stack.TopVersion, stack.InstalledFolder, rebuild: false, startAfter: false);
	}

	/// <summary>Builds (or reuses cache) and installs stack@version into folder on a dedicated lane so the workspace stays responsive.</summary>
	public async Task InstallAsync(string stack, string version, string folder, bool rebuild, bool startAfter)
	{
		if (IsInstalling)
		{
			return;
		}

		var spec = string.IsNullOrWhiteSpace(version) ? stack : $"{stack}@{version}";
		mInstallCts?.Cancel();
		var cts = mInstallCts = new CancellationTokenSource();
		IsInstalling = true;
		InstallTitle = $"Installing {spec}";
		InstallStatus = "Preparing…";
		InstallError = "";
		InstallOutput.Clear();

		void OnProgress(JsonElement progress)
		{
			var kind = progress.TryGetProperty("kind", out var k) ? k.GetString() ?? "" : "";
			var text = progress.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";

			if (text.Length == 0)
			{
				return;
			}

			Dispatcher.UIThread.Post(() =>
			{
				if (!ReferenceEquals(mInstallCts, cts))
				{
					return;
				}

				if (kind != "output")
				{
					InstallStatus = kind switch
					{
						"fetch" => $"Fetching {text}",
						"step" => $"Running {text}",
						"wait" => $"Waiting {text}",
						_ => text,
					};
				}

				InstallOutput.Add(kind == "step" ? $"> {text}" : text);

				while (InstallOutput.Count > kMaxBuildOutputLines)
				{
					InstallOutput.RemoveAt(0);
				}
			});
		}

		try
		{
			var result = await Main.Core.Call<InstallPancakeDto>(
				Sessions.Lane(Workspace.Root, "pancake"),
				"ws.pancake.install",
				new
				{
					stack,
					version,
					folder,
					rebuild,
					waitSeconds = 15,
				},
				OnProgress,
				cts.Token);

			var installedFolder = result.Folder.Length > 0 ? result.Folder : folder;
			RememberFolder(stack, installedFolder);
			var installedVersion = result.Installed?.Version is { Length: > 0 } v ? v : version;
			var detail = result.AlreadyBuilt
				? $"Installed in {installedFolder} (from cached build)"
				: $"Built and installed in {installedFolder}";
			Main.Toast("success", $"Installed {stack}@{installedVersion}", detail);

			if (startAfter && result.Installed is { Run.Length: > 0 } installed)
			{
				LaunchExecutable(installedFolder, installed.Run);
			}

			mWantedStack = stack;
			mWantedVersion = installedVersion;
			_ = LoadAsync(quiet: true);
		}
		catch (OperationCanceledException)
		{
			Main.Toast("info", $"Cancelled installing {spec}");
		}
		catch (CoreException exception)
		{
			InstallError = exception.Message;
			Main.Toast("error", $"Couldn't install {spec}", exception.Message);
		}
		finally
		{
			if (ReferenceEquals(mInstallCts, cts))
			{
				IsInstalling = false;
				InstallStatus = "";
			}
		}
	}

	[RelayCommand]
	private void CancelInstall() => mInstallCts?.Cancel();

	[RelayCommand]
	private void DismissInstallError()
	{
		InstallError = "";
		InstallOutput.Clear();
	}

	[RelayCommand]
	private void LaunchInstalled()
	{
		if (Selected is { CanLaunch: true, Installed: { } installed, InstalledFolder.Length: > 0 } stack)
		{
			LaunchExecutable(stack.InstalledFolder, installed.Run);
		}
	}

	[RelayCommand]
	private void RevealInstalled()
	{
		if (Selected is { HasInstalled: true, InstalledFolder.Length: > 0 } stack)
		{
			Main.Host?.Reveal(stack.InstalledFolder);
		}
	}

	private void LaunchExecutable(string folder, string relativeRun)
	{
		try
		{
			var fullPath = Path.Combine(folder, relativeRun);
			Process.Start(new ProcessStartInfo(fullPath)
			{
				WorkingDirectory = folder,
				UseShellExecute = true,
			});
		}
		catch (Exception exception)
		{
			Main.Toast("error", $"Couldn't start {relativeRun}", exception.Message);
		}
	}

	[RelayCommand]
	private void ToggleWithdraw(PancakeItem? item)
	{
		var target = item ?? SelectedPancake;

		if (target is null)
		{
			return;
		}

		var withdrawing = !target.Withdrawn;
		Main.ShowDialog(new ConfirmDialogViewModel(
			Main,
			withdrawing ? $"Withdraw {target.Spec}?" : $"Restore {target.Spec}?",
			withdrawing
				? $"Machines checking {target.Stack} will stop being offered {target.Version} and fall back to the newest non-withdrawn release."
				: $"{target.Spec} will be offered again on {target.Stack}.",
			withdrawing ? "Withdraw" : "Restore",
			danger: withdrawing,
			async () =>
			{
				await Workspace.Call<WithdrawPancakeDto>("ws.pancake.withdraw", new
				{
					stack = target.Stack,
					version = target.Version,
					withdrawn = withdrawing,
				});
				Main.Toast("success", withdrawing ? $"Withdrew {target.Spec}" : $"Restored {target.Spec}");
				mWantedStack = target.Stack;
				mWantedVersion = target.Version;
				_ = LoadAsync(quiet: true);
			}));
	}

	[RelayCommand]
	private void ShowChangeInHistory(PancakeItem? item)
	{
		var target = item ?? SelectedPancake;

		if (target is not null && target.Change > 0)
		{
			Workspace.History.ShowChange(target.Change);
		}
	}

	[RelayCommand]
	private async Task CopySpec(PancakeItem? item)
	{
		var text = (item ?? SelectedPancake)?.Spec ?? Selected?.Name;

		if (text is { Length: > 0 } && Main.Host is { } host)
		{
			await host.CopyAsync(text);
		}
	}
}
