using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Loaf.Ui.Tests;

/// <summary>
/// A Crumb server and two people's workspaces, made for a test run and gone after it. Everything is in a temporary
/// folder, the config folder with its credentials too, so the machine's own Crumb is never read or written.
/// </summary>
[CollectionDefinition(kName)]
public sealed class Sandbox : IDisposable, ICollectionFixture<Sandbox>
{
	/// <summary>The collection of the tests that use it: they share one, since loafcore starts once in a process.</summary>
	public const string kName = "Crumb";

	private static readonly string sRoot = Path.Combine(TemporaryFolder(), $"loaf-tests-{Environment.ProcessId}");
	private static readonly string sTools = FindTools();

	private readonly Process? mServer;
	private readonly string mAdasServer = "";

	/// <summary>A program's file name on this system.</summary>
	public static string Program(string name) => OperatingSystem.IsWindows() ? name + ".exe" : name;

	/// <summary>The Loaf beside the tests, built with them.</summary>
	public static string LoafProgram { get; } = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../App/bin/Release/net10.0", Program("Loaf")));

	/// <summary>The system's temporary folder, by the name crumb finds it under: a Mac's is behind a link.</summary>
	private static string TemporaryFolder()
	{
		var folder = Path.GetTempPath();
		return OperatingSystem.IsMacOS() && folder.StartsWith("/var/", StringComparison.Ordinal) ? "/private" + folder : folder;
	}

	/// <summary>The folder of the crumb and crumbd that build.ps1 -Tools built last.</summary>
	private static string FindTools()
	{
		var built = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../Build/Core/crumb"));
		string[] configs = ["Development", "Shipping", "Debug"];
		return configs.Select(config => Path.Combine(built, config))
			.OrderByDescending(folder => File.GetLastWriteTimeUtc(Path.Combine(folder, Program("crumbd"))))
			.First();
	}

	/// <summary>Points Crumb and Loaf at the tests' own config folder before anything reads it.</summary>
	[ModuleInitializer]
	internal static void UseOwnConfig()
	{
		var folder = Path.Combine(sRoot, "ada");
		Directory.CreateDirectory(folder);
		Environment.SetEnvironmentVariable("CRUMB_CONFIG_FOLDER", folder);
		AppDomain.CurrentDomain.ProcessExit += (_, _) => DeleteFolder();

		// loafcore asks the C runtime, which took its own copy of the environment when the process started.
		nint set;

		if (OperatingSystem.IsWindows())
		{
			SetWindowsVariable("CRUMB_CONFIG_FOLDER", folder);
			set = GetWindowsVariable("CRUMB_CONFIG_FOLDER");
		}
		else
		{
			SetUnixVariable("CRUMB_CONFIG_FOLDER", folder, 1);
			set = GetUnixVariable("CRUMB_CONFIG_FOLDER");
		}

		if (Marshal.PtrToStringAnsi(set) != folder)
		{
			throw new InvalidOperationException("The tests would read this machine's own Crumb config, so they stop here.");
		}
	}

	[DllImport("ucrtbase.dll", EntryPoint = "_putenv_s", CharSet = CharSet.Ansi)]
	private static extern int SetWindowsVariable(string name, string value);

	[DllImport("ucrtbase.dll", EntryPoint = "getenv", CharSet = CharSet.Ansi)]
	private static extern nint GetWindowsVariable(string name);

	[DllImport("libc", EntryPoint = "setenv", CharSet = CharSet.Ansi)]
	private static extern int SetUnixVariable(string name, string value, int overwrite);

	[DllImport("libc", EntryPoint = "getenv", CharSet = CharSet.Ansi)]
	private static extern nint GetUnixVariable(string name);

	public Sandbox()
	{
		// build.ps1 -Tools builds these; without them there is no server to test against.
		if (!File.Exists(Path.Combine(sTools, Program("crumbd"))) || !File.Exists(Path.Combine(sTools, Program("crumb"))))
		{
			return;
		}

		var server_port = FreePort();
		var far_port = Delay > TimeSpan.Zero ? FreePort() : server_port;

		var server = Path.Combine(sRoot, "server");
		var ada_token = LastLine(Run("crumbd", sRoot, "ada", "init", "-Root", server));
		Run("crumbd", sRoot, "ada", "depot", "create", "Game", "-Root", server);
		Run("crumbd", sRoot, "ada", "user", "create", "bob", "-Root", server);
		var bob_token = LastLine(Run("crumbd", sRoot, "ada", "user", "token", "bob", "-Root", server));
		mServer = Start("crumbd", sRoot, "ada", ["serve", "-Root", server, "-Port", $"{server_port}"]);

		// Its log is read and dropped. Left unread it fills the pipe, and the server waits on its next line for good.
		mServer.BeginOutputReadLine();
		mServer.BeginErrorReadLine();
		WaitForServer(server_port);

		mAdasServer = $"127.0.0.1:{far_port}";

		if (far_port != server_port)
		{
			mFarAway = new FarAway(far_port, server_port, Delay);
		}

		Task.WaitAll(Task.Run(() => SignIn("ada", ada_token, far_port)), Task.Run(() => SignIn("bob", bob_token, server_port)));
		MakeHistory();
	}

	public const string kFirst = "one\ntwo\nthree\nfour\nfive\n";
	public static readonly string Ada = kFirst.Replace("two", "two ada");
	public static readonly string Bob = kFirst.Replace("two", "two bob").Replace("four", "four bob");

	/// <summary>Five files ada has open. Bob has submitted a change to all but Notes.txt since, which ada has synced, so
	/// those need resolve.</summary>
	private void MakeHistory()
	{
		string[] files = ["Source/Saved.txt", "Source/Stale file.txt", "Source/Menu.txt", "Source/Tool file.txt", "Notes.txt"];

		foreach (var file in files)
		{
			Write("ada", file, kFirst);
		}

		Crumb("ada", ["add", .. files]);
		Crumb("ada", "submit", "-Description", "Start");
		Crumb("bob", "sync");
		Crumb("bob", ["checkout", .. files[..4]]);
		Write("bob", files[0], Bob);
		Write("bob", files[1], Bob);
		Write("bob", files[2], Bob);
		Write("bob", files[3], Bob);
		Crumb("bob", "submit", "-Description", "Bob's lines");
		Crumb("ada", ["checkout", .. files]);

		foreach (var file in files)
		{
			Write("ada", file, Ada);
		}

		Crumb("ada", "sync");
	}

	public bool IsAvailable => mServer is not null;

	/// <summary>How long bytes take each way between ada's workspace and the server, from LOAF_DELAY in milliseconds, to
	/// time things as they are with a server somewhere else.</summary>
	private static TimeSpan Delay { get; } =
		TimeSpan.FromMilliseconds(double.TryParse(Environment.GetEnvironmentVariable("LOAF_DELAY"), out var milliseconds) ? milliseconds : 0);

	private readonly FarAway? mFarAway;

	private static int FreePort()
	{
		using var probe = new TcpListener(IPAddress.Loopback, 0);
		probe.Start();
		return ((IPEndPoint)probe.LocalEndpoint).Port;
	}

	/// <summary>Where a person's workspace is.</summary>
	public static string Workspace(string who) => Path.Combine(sRoot, "work", who).Replace('\\', '/');

	private static void SignIn(string who, string token, int port)
	{
		Directory.CreateDirectory(Path.Combine(sRoot, who));
		Directory.CreateDirectory(Workspace(who));
		Run("crumb", Workspace(who), who, "login", "-Server", $"127.0.0.1:{port}", "-Token", token);
		Run("crumb", Workspace(who), who, "workspace", "create", $"{who}-main", "-Stream", "//Game/Main", "-Server", $"127.0.0.1:{port}");
	}

	private static void WaitForServer(int port)
	{
		for (var tries = 0; ; tries++)
		{
			try
			{
				using var client = new TcpClient();
				client.Connect(IPAddress.Loopback, port);
				return;
			}
			catch (SocketException) when (tries < 50)
			{
				Thread.Sleep(100);
			}
		}
	}

	/// <summary>Runs crumb in a person's workspace. "ada2" is ada's second one.</summary>
	public string Crumb(string who, params string[] args) => Run("crumb", Workspace(who), who.TrimEnd('2'), args);

	/// <summary>Submits what a person has open and returns the change's number.</summary>
	public ulong Submit(string who, string description) =>
		ulong.Parse(System.Text.RegularExpressions.Regex.Match(Crumb(who, "submit", "-Description", description), @"(?m)^change\s+@?(\d+)").Groups[1].Value);

	/// <summary>Makes ada's second workspace.</summary>
	public void AddSecondWorkspace()
	{
		Directory.CreateDirectory(Workspace("ada2"));
		Crumb("ada2", "workspace", "create", "ada-second", "-Stream", "//Game/Main", "-Server", mAdasServer);
	}

	public static void Write(string who, string path, string text)
	{
		var file = Path.Combine(Workspace(who), path);
		Directory.CreateDirectory(Path.GetDirectoryName(file)!);
		File.WriteAllText(file, text);
	}

	public static string Read(string who, string path) => File.ReadAllText(Path.Combine(Workspace(who), path)).ReplaceLineEndings("\n");

	private static string LastLine(string text) => text.Trim().Split('\n')[^1].Trim();

	private static Process Start(string tool, string folder, string who, string[] args)
	{
		var start = new ProcessStartInfo(Path.Combine(sTools, Program(tool)), args)
		{
			WorkingDirectory = folder,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			CreateNoWindow = true,
		};
		start.Environment["CRUMB_CONFIG_FOLDER"] = Path.Combine(sRoot, who);
		return Process.Start(start)!;
	}

	private static string Run(string tool, string folder, string who, params string[] args)
	{
		using var process = Start(tool, folder, who, args);
		var error = process.StandardError.ReadToEndAsync();
		var output = process.StandardOutput.ReadToEnd();
		process.WaitForExit();

		// A token stays out of the message.
		return process.ExitCode == 0 ? output : throw new InvalidOperationException($"{tool} {args[0]} failed: {output}{error.Result}");
	}

	public void Dispose()
	{
		// It keeps the workspace's state open.
		Loaf.Bridge.CrumbCore.Instance.Dispose();
		mFarAway?.Dispose();

		if (mServer is not null)
		{
			mServer.Kill();
			mServer.WaitForExit();
			mServer.Dispose();
		}

		DeleteFolder();
	}

	private static void DeleteFolder()
	{
		if (!Directory.Exists(sRoot))
		{
			return;
		}

		try
		{
			foreach (var file in Directory.EnumerateFiles(sRoot, "*", SearchOption.AllDirectories))
			{
				File.SetAttributes(file, FileAttributes.Normal);
			}

			Directory.Delete(sRoot, true);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
		{
			// The system clears it with the other temporary files.
		}
	}
}
