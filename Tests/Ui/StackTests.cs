using System.Runtime.InteropServices;
using Loaf.ViewModels;
using Loaf.Views;

namespace Loaf.Ui.Tests;

/// <summary>Creating a pancake stack, publishing versions, installing to a folder on this device, updating, and withdrawing from Loaf's Stacks tab.</summary>
[Collection(Sandbox.kName)]
public sealed class StackTests(Sandbox sandbox)
{
	private sealed record Stand(MainViewModel Main, MainWindow Window, Host Host, WorkspaceViewModel Page)
	{
		public StacksViewModel Stacks => Page.Stacks;

		public async Task<T> Dialog<T>(string what) where T : DialogViewModel
		{
			await Until(() => Main.Dialog is not null, what);
			return Assert.IsType<T>(Main.Dialog);
		}

		public async Task Accept(DialogViewModel dialog)
		{
			dialog.PrimaryCommand.Execute(null);
			await Until(() => !ReferenceEquals(Main.Dialog, dialog), $"“{dialog.Title}” closes: {dialog.Error}");
		}

		public async Task Close()
		{
			Main.Close();
			Window.Close();
			await Task.Delay(200);
			Stage.Settle();
		}
	}

	[DllImport("ucrtbase.dll", EntryPoint = "_putenv_s", CharSet = CharSet.Ansi)]
	private static extern int SetWindowsVariable(string name, string value);

	[DllImport("libc", EntryPoint = "setenv", CharSet = CharSet.Ansi)]
	private static extern int SetUnixVariable(string name, string value, int overwrite);

	private static void SetNativeEnv(string name, string value)
	{
		Environment.SetEnvironmentVariable(name, value);

		if (OperatingSystem.IsWindows())
		{
			SetWindowsVariable(name, value);
		}
		else
		{
			SetUnixVariable(name, value, 1);
		}
	}

	private static async Task Until(Func<bool> done, string what, int maxTries = 600)
	{
		for (var tries = 0; !done() && tries < maxTries; tries++)
		{
			await Task.Delay(25);
			Stage.Settle();
		}

		Assert.True(done(), what);
	}

	private static async Task<Stand> OpenAsync()
	{
		File.WriteAllText(Path.Combine(Environment.GetEnvironmentVariable("CRUMB_CONFIG_FOLDER")!, "Loaf.json"),
			$$"""{ "workspaces": ["{{Sandbox.Workspace("ada")}}"], "theme": "dark", "lastSelection": "ws:{{Sandbox.Workspace("ada")}}" }""");
		var main = new MainViewModel();
		var window = new MainWindow { DataContext = main, Width = 1440, Height = 860 };
		var host = new Host(window);
		main.Host = host;
		window.Show();
		_ = main.InitializeAsync();
		await Until(() => main.Page is WorkspaceViewModel { IsLoaded: true }, "The workspace opens");
		return new Stand(main, window, host, (WorkspaceViewModel)main.Page!);
	}

	[Fact]
	public Task CreatePublishInstallUpdateAndWithdrawStack() => Stage.Run(async () =>
	{
		if (!sandbox.IsAvailable) return;

		var tempRoot = Path.Combine(Path.GetTempPath(), $"loaf-stack-test-{Guid.NewGuid():N}");
		var workFolder = Path.Combine(tempRoot, "Work");
		var installFolder = Path.Combine(tempRoot, "InstalledApp");
		Directory.CreateDirectory(workFolder);
		SetNativeEnv("CRUMB_PANCAKE_FOLDER", workFolder);

		try
		{
			// Submit a tiny buildable Pancake.cdf + script on //Game/Main via bob.
			Sandbox.Write("bob", "Pancake.cdf", """
				Pancake {
					Build = {
						Steps = ["sh BuildApp.sh {Version}"]
						Output = "Out"
					}
					Windows = {
						Steps = ["powershell -NoProfile -ExecutionPolicy Bypass -File BuildApp.ps1 -Version {Version}"]
						Output = "Out"
					}
				}
				""");
			Sandbox.Write("bob", "BuildApp.ps1", """
				param([string]$Version)
				if (Test-Path Out) { Remove-Item Out -Recurse -Force }
				New-Item -ItemType Directory -Force Out | Out-Null
				Set-Content -Path Out/version.txt -Value $Version -NoNewline
				Copy-Item AppData.txt Out/AppData.txt
				""");
			Sandbox.Write("bob", "BuildApp.sh", """
				#!/bin/sh
				set -e
				rm -rf Out
				mkdir -p Out
				printf '%s' "$1" > Out/version.txt
				cp AppData.txt Out/AppData.txt
				""");
			Sandbox.Write("bob", "AppData.txt", "release one\n");
			sandbox.Crumb("bob", ["add", "Pancake.cdf", "BuildApp.ps1", "BuildApp.sh", "AppData.txt"]);
			sandbox.Submit("bob", "Add pancake recipe and v1 data");

			var stand = await OpenAsync();

			try
			{
				var (page, stacks) = (stand.Page, stand.Stacks);
				page.Tab = "stacks";
				await Until(() => page.IsStacksTab && stacks.IsLoaded, "The Stacks tab loads");

				// Create a new stack for this stream.
				stacks.NewStackCommand.Execute(null);
				var createDialog = await stand.Dialog<CreateStackDialogViewModel>("Create stack dialog opens");
				createDialog.Name = "game";
				await stand.Accept(createDialog);
				await Until(() => stacks.Selected?.Name == "game", "The new stack is listed and selected");

				// Publish version 1.0.0.
				stacks.PublishCommand.Execute(null);
				var publishDialog = await stand.Dialog<PublishPancakeDialogViewModel>("Publish dialog opens");
				publishDialog.Version = "1.0.0";
				publishDialog.Notes = "First release\n\nIncludes initial app data.";
				await stand.Accept(publishDialog);
				await Until(() => stacks.Pancakes.Any(p => p.Version == "1.0.0" && p.IsTop), "Version 1.0.0 is listed as latest");
				Assert.Equal("1.0.0", stacks.SelectedPancake?.Version);
				Assert.Equal("LATEST", stacks.SelectedPancake?.BadgeText);

				// Install 1.0.0 to a folder on this device.
				stacks.InstallSelectedCommand.Execute(null);
				var installDialog = await stand.Dialog<InstallPancakeDialogViewModel>("Install dialog opens");
				installDialog.Folder = installFolder;
				await stand.Accept(installDialog);

				await Until(() => !stacks.IsInstalling && stacks.Selected is { HasInstalled: true, Installed.Version: "1.0.0" },
					$"1.0.0 installs cleanly (error: {stacks.InstallError})", maxTries: 1200);
				Assert.Equal("1.0.0", File.ReadAllText(Path.Combine(installFolder, "version.txt")));
				Assert.Equal("release one\n", File.ReadAllText(Path.Combine(installFolder, "AppData.txt")).ReplaceLineEndings("\n"));
				Assert.True(File.Exists(Path.Combine(installFolder, ".pancake")));
				await Until(() => stacks.Pancakes.Any(p => p.Version == "1.0.0" && p.IsInstalled && p.BadgeText == "INSTALLED"),
					"Installed version badge updates");

				// Submit v2 data and publish 2.0.0, then update the installed copy in one click.
				sandbox.Crumb("bob", ["checkout", "AppData.txt"]);
				Sandbox.Write("bob", "AppData.txt", "release two\n");
				sandbox.Submit("bob", "Update app data for v2");

				stacks.PublishCommand.Execute(null);
				var publishV2 = await stand.Dialog<PublishPancakeDialogViewModel>("Publish v2 dialog opens");
				publishV2.Version = "2.0.0";
				publishV2.Notes = "Second release";
				await stand.Accept(publishV2);
				await Until(() => stacks.Selected is { HasUpdate: true, TopVersion: "2.0.0" } && stacks.Pancakes.Any(p => p.Version == "2.0.0"),
					"Update from 1.0.0 to 2.0.0 is detected");

				stacks.UpdateInstalledCommand.Execute(null);
				await Until(() => !stacks.IsInstalling && stacks.Selected is { IsUpToDate: true, Installed.Version: "2.0.0" },
					$"2.0.0 updates cleanly (error: {stacks.InstallError})", maxTries: 1200);
				Assert.Equal("2.0.0", File.ReadAllText(Path.Combine(installFolder, "version.txt")));
				Assert.Equal("release two\n", File.ReadAllText(Path.Combine(installFolder, "AppData.txt")).ReplaceLineEndings("\n"));

				// Withdraw 2.0.0 and verify top rolls back to 1.0.0 and ShowWithdrawn reveals it.
				stacks.SelectedPancake = stacks.Pancakes.Single(p => p.Version == "2.0.0");
				stacks.ToggleWithdrawCommand.Execute(null);
				var confirmWithdraw = await stand.Dialog<ConfirmDialogViewModel>("Withdraw confirm dialog opens");
				await stand.Accept(confirmWithdraw);
				await Until(() => stacks.Selected?.TopVersion == "1.0.0" && stacks.Pancakes.All(p => p.Version != "2.0.0"),
					"Withdrawn version is hidden and top falls back to 1.0.0");

				stacks.ShowWithdrawn = true;
				await Until(() => stacks.Pancakes.Any(p => p.Version == "2.0.0" && p.Withdrawn && p.BadgeText == "WITHDRAWN"),
					"Show withdrawn reveals 2.0.0");
			}
			finally
			{
				await stand.Close();
			}
		}
		finally
		{
			if (Directory.Exists(tempRoot))
			{
				try { Directory.Delete(tempRoot, recursive: true); } catch { }
			}
		}
	});
}
