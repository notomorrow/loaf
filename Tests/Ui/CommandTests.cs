using System.Diagnostics;
using Avalonia.Input;
using Loaf.Compare;

namespace Loaf.Ui.Tests;

/// <summary>Loaf started by other programs. Only what needs no window runs as a real process.</summary>
public sealed class CommandTests : IDisposable
{
	private readonly string mFolder = Directory.CreateTempSubdirectory("loaf command ").FullName;

	public void Dispose() => Directory.Delete(mFolder, true);

	private string Make(string name, string text)
	{
		var path = Path.Combine(mFolder, name);
		File.WriteAllText(path, text);
		return path;
	}

	private static (int Code, string Output) Loaf(params string[] args)
	{
		var exe = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../App/bin/Release/net10.0/Loaf.exe"));
		using var process = Process.Start(new ProcessStartInfo(exe, args) { RedirectStandardOutput = true, UseShellExecute = false })!;
		var output = process.StandardOutput.ReadToEnd();
		Assert.True(process.WaitForExit(20_000));
		return (process.ExitCode, output);
	}

	[Fact]
	public void AnAutomaticMergeNeedsNoWindow()
	{
		var @base = Make("base", "one\ntwo\nthree\nfour\n");
		var theirs = Make("theirs", "one\ntwo\nthree\nfour theirs\n");
		var yours = Make("yours", "one yours\ntwo\nthree\nfour\n");
		var target = Path.Combine(mFolder, "out file.txt");
		Assert.Equal(0, Loaf("merge", @base, theirs, yours, target, "--auto").Code);
		Assert.Equal("one yours\ntwo\nthree\nfour theirs\n", File.ReadAllText(target));

		// The same by name, over the file itself, with no base as for a file both added.
		Assert.Equal(0, Loaf("merge", "--base", "nul", "--theirs", yours, "--yours", yours, "--out", yours, "--auto").Code);
		Assert.Equal("one yours\ntwo\nthree\nfour\n", File.ReadAllText(yours));
	}

	[Fact]
	public void MistakesAreSaidAndHelpIsNot()
	{
		var (code, output) = Loaf("merge", "one", "two");
		Assert.Equal(2, code);
		Assert.Contains("four files", output);
		(code, output) = Loaf("--help");
		Assert.Equal(0, code);
		Assert.Contains("Loaf merge <base> <theirs> <yours> <out>", output);
	}

	private static async Task<(CompareWindow Window, Func<int?> Code)> OpenAsync(params string[] args)
	{
		int? code = null;
		var window = await CompareCommand.Parse(args, out _, out _)!.RunAsync(exit => code = exit);
		Stage.Settle();
		return (window, () => code);
	}

	[Fact]
	public Task AMergeWindowSaysHowItWent() => Stage.Run(async () =>
	{
		var @base = Make("base", "one\ntwo\n");
		var theirs = Make("theirs", "one\ntwo theirs\n");
		var yours = Make("Oven.cpp", "one\ntwo yours\n");
		var target = Path.Combine(mFolder, "a3f9.tmp");
		string[] line = ["merge", @base, theirs, yours, target, "--yours-label", "HEAD"];

		var (window, code) = await OpenAsync(line);
		Assert.Contains("Oven.cpp", window.Title);
		window.Key(Key.Escape);
		Assert.Equal(1, code());
		Assert.False(File.Exists(target));

		(window, code) = await OpenAsync(line);
		window.Key(Key.D2, RawInputModifiers.Alt);
		window.Key(Key.S, RawInputModifiers.Control);

		for (var tries = 0; code() is null && tries < 50; tries++)
		{
			await Task.Delay(20);
			Stage.Settle();
		}

		Assert.Equal(0, code());
		Assert.Equal("one\ntwo theirs\n", File.ReadAllText(target));
	});

	[Fact]
	public Task ADiffWindowEndsWellAndAMissingFileSaysSo() => Stage.Run(async () =>
	{
		var (window, code) = await OpenAsync("diff", Make("a.txt", "a\n"), Make("b.txt", "b\n"), "--unified", "--read-only");
		Assert.True(((DiffPanel)window.Panel).IsUnified);
		window.Key(Key.Escape);
		Assert.Equal(0, code());

		(window, code) = await OpenAsync("diff", Path.Combine(mFolder, "gone.txt"), Make("c.txt", ""));
		Assert.IsType<MessagePanel>(window.Panel);
		window.Shot("message");
		window.Key(Key.Escape);
		Assert.Equal(2, code());

		(window, code) = await OpenAsync("resolve", Make("loose.txt", ""));
		Assert.IsType<MessagePanel>(window.Panel);
		window.Close();
		Assert.Equal(2, code());
	});

	[Theory]
	[InlineData("", false, false)]
	[InlineData("diff a b", true, false)]
	[InlineData("diff a", true, true)]
	[InlineData("diff a b c", false, false)]
	[InlineData("resolve a --name b", true, true)]
	[InlineData("merge a b c d --unified --yours-label me", true, false)]
	[InlineData("merge a b c d --nonsense", false, false)]
	[InlineData("--veloapp-updated 1.0.0", false, false)]
	public void ArgumentsAreRead(string line, bool is_command, bool uses_crumb)
	{
		var command = CompareCommand.Parse(line.Split(' ', StringSplitOptions.RemoveEmptyEntries), out _, out _);
		Assert.Equal(is_command, command is not null);
		Assert.Equal(uses_crumb, command?.UsesCrumb ?? false);
	}
}
