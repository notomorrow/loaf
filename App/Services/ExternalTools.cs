using System.ComponentModel;
using System.Diagnostics;

namespace Loaf.Services;

/// <summary>Launches configured external editors, diff tools, merge tools, or terminals.</summary>
public static class ExternalTools
{
	public static bool LaunchCommand(string template, IReadOnlyDictionary<string, string> variables, IReadOnlyList<string> fallbackArgs, out string error)
	{
		error = "";
		var trimmed = template.Trim();
		if (trimmed.Length == 0)
		{
			return false;
		}

		var expanded = trimmed;
		var substituted = false;
		foreach (var (key, value) in variables)
		{
			if (expanded.Contains(key, StringComparison.OrdinalIgnoreCase))
			{
				expanded = expanded.Replace(key, value, StringComparison.OrdinalIgnoreCase);
				substituted = true;
			}
		}

		var (exe, args) = SplitExecutableAndArgs(expanded);
		if (!substituted && fallbackArgs.Count > 0)
		{
			var suffix = string.Join(" ", fallbackArgs.Select(Quote));
			args = args.Length > 0 ? $"{args} {suffix}" : suffix;
		}

		try
		{
			Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = true });
			return true;
		}
		catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
		{
			error = ex.Message;
			return false;
		}
	}

	public static bool LaunchDiff(string template, string baseFile, string otherFile, out string error) =>
		LaunchCommand(
			template,
			new Dictionary<string, string>
			{
				["$base"] = baseFile,
				["$other"] = otherFile,
				["$left"] = baseFile,
				["$right"] = otherFile,
			},
			[baseFile, otherFile],
			out error);

	public static bool LaunchEditor(string template, string filePath, out string error)
	{
		if (string.IsNullOrWhiteSpace(template))
		{
			error = "";
			try
			{
				Process.Start(new ProcessStartInfo(filePath) { UseShellExecute = true });
				return true;
			}
			catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
			{
				error = ex.Message;
				return false;
			}
		}

		return LaunchCommand(template, new Dictionary<string, string> { ["$file"] = filePath }, [filePath], out error);
	}

	public static bool OpenTerminal(string folder, out string error)
	{
		error = "";
		var dir = Directory.Exists(folder) ? folder : Path.GetDirectoryName(folder) ?? folder;
		if (!Directory.Exists(dir))
		{
			error = $"Folder does not exist: {dir}";
			return false;
		}

		try
		{
			if (OperatingSystem.IsWindows())
			{
				Process.Start(new ProcessStartInfo("cmd.exe", $"/k cd /d \"{dir}\"") { UseShellExecute = true, WorkingDirectory = dir });
			}
			else if (OperatingSystem.IsMacOS())
			{
				Process.Start("open", ["-a", "Terminal", dir]);
			}
			else
			{
				Process.Start(new ProcessStartInfo("x-terminal-emulator") { WorkingDirectory = dir, UseShellExecute = true });
			}

			return true;
		}
		catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
		{
			error = ex.Message;
			return false;
		}
	}

	private static (string Exe, string Args) SplitExecutableAndArgs(string command)
	{
		var span = command.AsSpan().Trim();
		if (span.IsEmpty)
		{
			return ("", "");
		}

		if (span[0] == '"')
		{
			var end = span[1..].IndexOf('"');
			if (end >= 0)
			{
				var exe = span.Slice(1, end).ToString();
				var rest = span[(end + 2)..].Trim().ToString();
				return (exe, rest);
			}
		}

		var space = span.IndexOf(' ');
		if (space < 0)
		{
			return (span.ToString(), "");
		}

		return (span[..space].ToString(), span[(space + 1)..].Trim().ToString());
	}

	private static string Quote(string arg) => arg.Contains(' ') ? $"\"{arg}\"" : arg;
}
