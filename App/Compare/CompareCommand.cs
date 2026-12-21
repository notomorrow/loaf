using System.Runtime.InteropServices;
using Loaf.Bridge;
using Loaf.Diff;

namespace Loaf.Compare;

/// <summary>
/// Loaf run as a tool by another program, such as an editor, crumb or git: one window for one diff or merge, and an exit
/// code that says how it went.
/// </summary>
public sealed class CompareCommand
{
	public const int kSaved = 0;
	public const int kNotSaved = 1;
	public const int kFailed = 2;

	public const string kUsage = """
		Loaf as a diff and merge tool:

		  Loaf diff <left> <right>                    compare two files; edits to the right one can be saved
		  Loaf diff <file>                            compare a workspace file with the revision it came from
		  Loaf merge <base> <theirs> <yours> <out>    merge, and write the result to <out>
		  Loaf resolve <file>                         merge a workspace file that needs resolve, and record it

		Options:
		  --name <path>          the file's real name, for the title and the code colours
		  --left-label <text>    what the left side of a diff is
		  --right-label <text>   what the right side of a diff is
		  --base-label <text>    what each version of a merge is
		  --theirs-label <text>
		  --yours-label <text>
		  --read-only            don't let a diff's right side be edited
		  --auto                 save a merge without a window when nothing in it needs a look
		  --split, --unified     which view to start in

		Exit codes of merge and resolve: 0 merged, 1 closed without saving or saved with conflict markers left in,
		2 something went wrong.

		As crumb's merge tool:  crumb resolve <file> -Tool -MergeTool "Loaf merge {Base} {Theirs} {Yours} {Out}"
		""";

	private static readonly string[] sValued = ["name", "left-label", "right-label", "base-label", "theirs-label", "yours-label", "base", "theirs", "yours", "out"];
	private static readonly string[] sFlags = ["read-only", "auto", "split", "unified"];

	private readonly Dictionary<string, string> mOptions = [];
	private readonly List<string> mFiles = [];

	private CompareCommand(string verb) => Verb = verb;

	/// <summary>diff, merge or resolve.</summary>
	public string Verb { get; }

	public IReadOnlyList<string> Files => mFiles;

	private string? Option(string name) => mOptions.GetValueOrDefault(name);

	private bool Has(string name) => mOptions.ContainsKey(name);

	/// <summary>Whether it needs a workspace, and so loafcore.</summary>
	public bool UsesCrumb => Verb == "resolve" || Verb == "diff" && mFiles.Count == 1;

	/// <summary>Reads Loaf's arguments.</summary>
	/// <param name="problem">What to print when they can't be run: a mistake, or the help that was asked for.</param>
	/// <returns>The command, or null when Loaf should open as itself or there is a problem.</returns>
	public static CompareCommand? Parse(string[] args, out string? problem, out bool is_help)
	{
		problem = null;
		is_help = false;

		if (args.Length == 0)
		{
			return null;
		}

		if (args[0] is "--help" or "-h" or "help" or "/?")
		{
			problem = kUsage;
			is_help = true;
			return null;
		}

		if (args[0] is not ("diff" or "merge" or "resolve"))
		{
			return null;
		}

		var command = new CompareCommand(args[0]);

		for (var index = 1; index < args.Length; index++)
		{
			var arg = args[index];

			if (!arg.StartsWith("--", StringComparison.Ordinal))
			{
				command.mFiles.Add(arg);
				continue;
			}

			var name = arg[2..];

			if (sFlags.Contains(name))
			{
				command.mOptions[name] = "";
			}
			else if (!sValued.Contains(name))
			{
				problem = $"Loaf {command.Verb} has no option {arg}.";
				return null;
			}
			else if (++index == args.Length)
			{
				problem = $"{arg} needs a value.";
				return null;
			}
			else
			{
				command.mOptions[name] = args[index];
			}
		}

		problem = command.Check();
		return problem is null ? command : null;
	}

	private string? Check()
	{
		if (Verb == "merge")
		{
			// Named versions take the place of the ones by position.
			string[] order = ["base", "theirs", "yours", "out"];
			var given = new Queue<string>(mFiles);

			foreach (var name in order)
			{
				if (!Has(name) && given.TryDequeue(out var file))
				{
					mOptions[name] = file;
				}
			}

			return given.Count > 0 || order.Any(name => !Has(name)) ? "Loaf merge needs four files: <base> <theirs> <yours> <out>." : null;
		}

		return Verb == "resolve" && mFiles.Count != 1 ? "Loaf resolve needs one file."
			: Verb == "diff" && mFiles.Count is < 1 or > 2 ? "Loaf diff needs two files, or one from a workspace."
			: null;
	}

	/// <summary>Does what can be done without a window: an --auto merge with nothing to look at.</summary>
	/// <returns>The exit code, or null when a window is needed.</returns>
	public int? RunWithoutWindow()
	{
		if (Verb != "merge" || !Has("auto"))
		{
			return null;
		}

		try
		{
			var (@base, theirs, yours) = ReadVersions();

			if (@base.IsBinary || theirs.IsBinary || yours.IsBinary)
			{
				return null;
			}

			var files = TextFile.Align(@base, yours, theirs);
			yours = files[1];
			var merge = TextMerge.Merge(files[0].Text, yours.Text, files[2].Text);

			if (merge.HardConflicts > 0 || merge.WordMerged > 0)
			{
				return null;
			}

			TextFile.Write(Option("out")!, yours.Encode(merge.ToText()));
			return kSaved;
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
		{
			Print(exception.Message);
			return kFailed;
		}
	}

	private (TextFile Base, TextFile Theirs, TextFile Yours) ReadVersions()
	{
		// Two people can add the same file, and then there is no base.
		var @base = Option("base")!;
		return (File.Exists(@base) || !TextFile.IsNullDevice(@base) && @base.Length > 0 ? TextFile.Read(@base) : TextFile.FromBytes(@base, []),
			TextFile.Read(Option("theirs")!), TextFile.Read(Option("yours")!));
	}

	/// <summary>Opens the command's window.</summary>
	/// <param name="exit">Called with the exit code when the window closes.</param>
	/// <returns>The window, once it is open.</returns>
	public async Task<CompareWindow> RunAsync(Action<int> exit)
	{
		MergeCopy? copy = null;

		CompareWindow Open(CompareWindow window)
		{
			window.Closed += (_, _) =>
			{
				if (copy is not null)
				{
					WorkspaceFiles.Discard(copy);
				}

				exit(window.Panel switch
				{
					DiffPanel => kSaved,
					MessagePanel message => message.ExitCode,
					_ => window.Outcome == MergeOutcome.Saved ? kSaved : kNotSaved,
				});
			};
			window.Show();
			window.Activate();
			return window;
		}

		var settings = CompareSettings.Load();

		if (Has("split") || Has("unified"))
		{
			settings.DiffUnified = settings.MergeUnified = Has("unified");
		}

		try
		{
			switch (Verb)
			{
				case "diff":
					return Open(CompareWindow.ForDiff(await ToDiffAsync(), settings));
				case "merge":
					return Open(CompareWindow.ForMerge(ToMerge(), settings));
				default:
					var files = OpenWorkspace();
					(copy, var problem) = await files.CopyOutAsync(files.ToStreamPath(mFiles[0]));

					return Open(copy is null
						? CompareWindow.ForMessage("Nothing to merge", problem, kNotSaved)
						: CompareWindow.ForMerge(await files.ToMergeAsync(copy), settings));
			}
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or CoreException or ArgumentException)
		{
			Print(exception.Message);
			return Open(CompareWindow.ForMessage($"Loaf couldn't {(Verb == "diff" ? "compare" : "merge")} this", exception.Message, kFailed));
		}
	}

	private WorkspaceFiles OpenWorkspace()
	{
		var root = WorkspaceFiles.FindRoot(mFiles[0]) ?? throw new IOException($"{mFiles[0]} isn't in a Crumb workspace.");
		return new WorkspaceFiles(CrumbCore.Instance, root);
	}

	private async Task<DiffRequest> ToDiffAsync()
	{
		if (mFiles.Count == 1)
		{
			var request = await OpenWorkspace().CompareLocalAsync(mFiles[0]);
			return Has("read-only") ? request with { Editable = false } : request;
		}

		var left = TextFile.Read(mFiles[0]);
		var right = TextFile.Read(mFiles[1]);
		return new DiffRequest(
			Option("name") ?? (TextFile.IsNullDevice(mFiles[1]) ? mFiles[0] : mFiles[1]),
			Option("left-label") ?? mFiles[0],
			left,
			Option("right-label") ?? mFiles[1],
			right,
			!Has("read-only") && right.IsWritable && !right.IsBinary);
	}

	private MergeRequest ToMerge()
	{
		var (@base, theirs, yours) = ReadVersions();
		var target = Option("out")!;
		return new MergeRequest(
			Option("name") ?? GuessName(target, Option("yours")!),
			@base,
			yours,
			theirs,
			new MergeLabels(Option("base-label") ?? "base", Option("yours-label") ?? "yours", Option("theirs-label") ?? "theirs"),
			async bytes =>
			{
				await Task.Run(() => TextFile.Write(target, bytes));
				return null;
			},
			"Saved with markers, the file still counts as not merged for whatever opened Loaf, which may put its own version back.");
	}

	/// <summary>The name with a known kind of code in it: tools often write to a temporary file with a name of its own.</summary>
	private static string GuessName(string target, string yours) => Services.Previews.ScopeFor(target).Length > 0 ? target : yours;

	/// <summary>Prints to the terminal Loaf was started from. A Windows app has none of its own.</summary>
	public static void Print(string text)
	{
		if (OperatingSystem.IsWindows() && !Console.IsOutputRedirected)
		{
			AttachConsole(-1);
		}

		Console.WriteLine(text);
	}

	[DllImport("kernel32.dll")]
	private static extern bool AttachConsole(int process);
}
