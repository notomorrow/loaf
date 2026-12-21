using System.Diagnostics;
using System.Text;
using Loaf.Bridge;
using Loaf.Compare;
using Loaf.ViewModels;
using Loaf.Views;
using Xunit.Abstractions;

namespace Loaf.Ui.Tests;

/// <summary>
/// Times what clicking around a large workspace takes, against a server as far away as LOAF_DELAY says. It runs only
/// when LOAF_SPEED is set, and prints rather than judges: set LOAF_DELAY=9 for a server 18 ms away and back.
/// </summary>
[Collection(Sandbox.kName)]
public sealed class SpeedTests(Sandbox sandbox, ITestOutputHelper output)
{
	private const int kFolders = 100;
	private const int kFilesPerFolder = 30;
	private const int kChanges = 8;

	[Fact]
	public Task ClickingAroundALargeWorkspace() => Stage.Run(async () =>
	{
		if (!sandbox.IsAvailable || Environment.GetEnvironmentVariable("LOAF_SPEED") is null) return;
		var making = Stopwatch.StartNew();
		MakeLarge();
		output.WriteLine($"make it: {making.ElapsedMilliseconds} ms");

		var scans = 0;
		CrumbCore.Instance.Finished += (op, _, _, _) => scans += op == "ws.status" ? 1 : 0;
		var root = Sandbox.Workspace("ada");
		File.WriteAllText(Path.Combine(Environment.GetEnvironmentVariable("CRUMB_CONFIG_FOLDER")!, "Loaf.json"),
			$$"""{ "workspaces": ["{{root}}"], "theme": "dark", "lastSelection": "ws:{{root}}" }""");
		var main = new MainViewModel();
		var window = new MainWindow { DataContext = main, Width = 1440, Height = 860 };
		window.Show();
		var opening = Stopwatch.StartNew();
		_ = main.InitializeAsync();
		await Until(() => main.Page is WorkspaceViewModel { IsLoaded: true, Files.IsLoaded: true });
		output.WriteLine($"open the workspace: {opening.ElapsedMilliseconds} ms");
		var page = (WorkspaceViewModel)main.Page!;

		var before = scans;
		var cpu = Process.GetCurrentProcess().TotalProcessorTime;
		var idle = Stopwatch.StartNew();
		while (idle.ElapsedMilliseconds < 4000) await Turn();
		output.WriteLine($"idle for 4 s: {scans - before} status scans, {(Process.GetCurrentProcess().TotalProcessorTime - cpu).TotalMilliseconds:0} ms of processor time");

		await Time("history of a file, first time", 6, index => page.History.ShowPath(Name(index, 3), folder: false),
			index => page.History is { IsLoading: false, IsLoaded: true } && page.History.DetailFiles.Any(file => file.Path == Name(index, 3)));
		await Time("history of a folder", 6, index => page.History.ShowPath($"Source/Part{index:000}", folder: true),
			index => page.History is { IsLoading: false, IsLoaded: true } && page.History.DetailFiles.Any(file => file.Path == Name(index, 3)));
		await Time("history of a file, again", 6, index => page.History.ShowPath(Name(index, 3), folder: false),
			index => page.History.IsLoaded && page.History.DetailFiles.Any(file => file.Path == Name(index, 3)));
		await Time("preview of a file on disk", 6, index => page.PreviewFile(Row(index * 5, 7), depot: false),
			index => page.Preview is { IsLoading: false, IsText: true } && page.Preview.FilePath == Name(index * 5, 7));
		await Time("preview of a file in the depot", 6, index => page.PreviewFile(Row(index * 5, 8), depot: true),
			index => page.Preview is { IsLoading: false, IsText: true } && page.Preview.FilePath == Name(index * 5, 8));
		await Time("diff of a submitted revision", 6, index => page.InspectRevision(new FileRecordDto(Name(index, 3), Edited(index), "edit")),
			index => page.Diff is { IsLoading: false, HasContent: true } && page.Diff.Content!.Right.Text.Contains($"change {index} "));

		// Where a diff's time goes: reading both revisions, finding the file in the tree, and the panel.
		Task<DiffRequest>? reading = null;
		await Time("  reading two revisions", 2, index => reading = page.Versions.CompareRevisionAsync(new FileRecordDto(Name(index + 6, 3), Edited(index + 6), "edit")),
			_ => reading!.IsCompleted);
		await Time("  selecting a file in the tree", 6, index => page.Files.Reveal(Name(index, 4)), _ => true);
		await Time("  the same diffs again", 6, index => page.InspectRevision(new FileRecordDto(Name(index, 3), Edited(index), "edit"), reveal: false),
			index => page.Diff is { IsLoading: false, HasContent: true } && page.Diff.Content!.Right.Text.Contains($"change {index} "));
	});

	private static TreeRow Row(int folder, int file) => new() { Name = $"File{file:00}.cpp", Path = Name(folder, file) };

	private static string Name(int folder, int file) => $"Source/Part{folder:000}/File{file:00}.cpp";

	private readonly Dictionary<int, ulong> mEdited = [];

	private ulong Edited(int folder) => mEdited[folder];

	/// <summary>Three thousand files, and changes by bob to one file of each of the first folders, which ada has.</summary>
	private void MakeLarge()
	{
		var text = new StringBuilder();
		for (var line = 0; line < 60; line++) text.Append($"static int Value{line}(int first, int second) {{ return first * {line} + second; }} // line {line}\n");

		// A virus scanner holds up the first read of a new file, so that happens here, many at once, and not inside crumb.
		Parallel.For(0, kFolders * kFilesPerFolder, new ParallelOptions { MaxDegreeOfParallelism = 16 }, index =>
		{
			Sandbox.Write("bob", Name(index / kFilesPerFolder, index % kFilesPerFolder), $"// {index}\n{text}");
			Sandbox.Read("bob", Name(index / kFilesPerFolder, index % kFilesPerFolder));
		});

		sandbox.Crumb("bob", "sync");
		sandbox.Crumb("bob", "add", "Source");
		sandbox.Crumb("bob", "submit", "-Description", "Everything");

		for (var change = 0; change < kChanges; change++)
		{
			sandbox.Crumb("bob", "checkout", Name(change, 3));
			Sandbox.Write("bob", Name(change, 3), $"// {change} 3, change {change} \n{text}");
			mEdited[change] = sandbox.Submit("bob", $"Change to part {change}");
		}

		sandbox.Crumb("ada", "sync");
	}

	private async Task Time(string what, int times, Action<int> act, Func<int, bool> done)
	{
		var taken = new List<double>();

		for (var index = 0; index < times; index++)
		{
			await Turn();
			var watch = Stopwatch.StartNew();
			act(index);
			await Until(() => done(index));
			taken.Add(watch.Elapsed.TotalMilliseconds);
			var pause = Stopwatch.StartNew();
			while (pause.ElapsedMilliseconds < 130) await Turn();
		}

		taken.Sort();
		output.WriteLine($"{what}: {taken[times / 2]:0} ms, {taken[0]:0} to {taken[^1]:0}");
	}

	private static async Task Until(Func<bool> done)
	{
		var watch = Stopwatch.StartNew();

		while (!done())
		{
			Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30), "It took more than 30 seconds.");
			await Turn();
		}
	}

	private static async Task Turn()
	{
		await Task.Delay(1);
		Stage.Settle();
	}
}
