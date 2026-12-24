using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Loaf.Services;

/// <summary>What Loaf remembers between runs. Tokens and API keys are never here: Crumb's stay in Credentials.txt,
/// and the Gemini API key is encrypted beside this file in Loaf.ai.key.</summary>
public sealed class LoafSettings
{
	/// <summary>Workspace roots on this machine, in the order they were added.</summary>
	public List<string> Workspaces { get; set; } = [];

	/// <summary>dark or light.</summary>
	public string Theme { get; set; } = "dark";

	/// <summary>The session key of the last selection, ws:root or server:address, or home for the start screen.</summary>
	public string? LastSelection { get; set; }

	/// <summary>Whether the servers sidebar shows. The start screen lists the same, so it starts hidden.</summary>
	public bool SidebarOpen { get; set; }

	/// <summary>The width of the right-hand panel that shows a diff or a preview, as the splitter last left it.</summary>
	public double InspectorWidth { get; set; } = 560;

	public double Width { get; set; } = 1360;
	public double Height { get; set; } = 860;
	public bool Maximized { get; set; }

	/// <summary>CL description generator backend: auto, gemini or agy.</summary>
	public string AiProvider { get; set; } = "auto";

	/// <summary>Gemini model ID for the Google AI API.</summary>
	public string GeminiModel { get; set; } = "gemini-flash-latest";

	/// <summary>Optional path to the Antigravity CLI executable (agy). Empty searches PATH.</summary>
	public string AgyPath { get; set; } = "";

	/// <summary>Optional external diff command template (supports $base and $other). Empty uses built-in compare window.</summary>
	public string ExternalDiffTool { get; set; } = "";

	/// <summary>Optional external 3-way merge command template (supports $base, $yours, $theirs, $merged). Empty uses built-in merge window.</summary>
	public string ExternalMergeTool { get; set; } = "";

	/// <summary>Optional external text editor command template (supports $file). Empty uses OS default app.</summary>
	public string ExternalEditor { get; set; } = "";

	/// <summary>When to show the pending changelist picker on checkout/add/delete: always, when-numbered, or never.</summary>
	public string PromptForChangeOnOpen { get; set; } = "always";

	/// <summary>What double-clicking a file in the Workspace or Depot tree does: preview, open, or diff.</summary>
	public string DefaultTreeDoubleClick { get; set; } = "preview";

	/// <summary>Whether reverting files prompts for confirmation and options.</summary>
	public bool ConfirmRevert { get; set; } = true;

	/// <summary>Remembered pancake install folders on this machine, keyed by "server|stack".</summary>
	public Dictionary<string, string> StackInstallFolders { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>Reads and writes Loaf.json beside Crumb's Credentials.txt, replacing it in one step.</summary>
public sealed class SettingsStore
{
	private static readonly JsonSerializerOptions sOptions = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
	private string mPath = DefaultPath();

	public LoafSettings Current { get; private set; } = new();

	private string ApiKeyPath => Path.Combine(Path.GetDirectoryName(mPath)!, "Loaf.ai.key");

	public bool HasSavedApiKey => File.Exists(ApiKeyPath);

	private static string DefaultPath() => Path.Combine(DefaultFolder(), "Loaf.json");

	/// <summary>Crumb's own config folder, or the one CRUMB_CONFIG_FOLDER names.</summary>
	public static string DefaultFolder()
	{
		var folder = Environment.GetEnvironmentVariable("CRUMB_CONFIG_FOLDER");

		return string.IsNullOrEmpty(folder)
			? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Crumb")
			: folder;
	}

	/// <summary>Uses the folder Crumb keeps its credentials in, once loafcore has said where that is.</summary>
	public void UseFolder(string folder)
	{
		if (!string.IsNullOrWhiteSpace(folder))
		{
			mPath = Path.Combine(folder, "Loaf.json");
		}
	}

	public LoafSettings Load()
	{
		try
		{
			if (File.Exists(mPath))
			{
				Current = JsonSerializer.Deserialize<LoafSettings>(File.ReadAllText(mPath), sOptions) ?? new LoafSettings();
			}
		}
		catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
		{
			Current = new LoafSettings();
		}

		return Current;
	}

	public void Save()
	{
		try
		{
			Directory.CreateDirectory(Path.GetDirectoryName(mPath)!);
			var temp = mPath + ".tmp";
			File.WriteAllText(temp, JsonSerializer.Serialize(Current, sOptions));
			File.Move(temp, mPath, overwrite: true);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
		{
			// Settings are a convenience; failing to keep them never stops the app.
		}
	}

	/// <summary>Returns the saved Gemini API key, or GEMINI_API_KEY / GOOGLE_API_KEY from the environment.</summary>
	public string? GetEffectiveApiKey(out string source)
	{
		var saved = ReadSavedApiKey();

		if (!string.IsNullOrWhiteSpace(saved))
		{
			source = "saved";
			return saved;
		}

		foreach (var variable in new[] { "GEMINI_API_KEY", "GOOGLE_API_KEY" })
		{
			var value = Environment.GetEnvironmentVariable(variable);

			if (!string.IsNullOrWhiteSpace(value))
			{
				source = variable;
				return value.Trim();
			}
		}

		source = "";
		return null;
	}

	public void SaveApiKey(string? apiKey)
	{
		var trimmed = apiKey?.Trim() ?? "";

		if (trimmed.Length == 0)
		{
			try
			{
				if (File.Exists(ApiKeyPath))
				{
					File.Delete(ApiKeyPath);
				}
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
			{
			}

			return;
		}

		Directory.CreateDirectory(Path.GetDirectoryName(ApiKeyPath)!);
		var plain = Encoding.UTF8.GetBytes(trimmed);
		var stored = OperatingSystem.IsWindows() ? Dpapi.Protect(plain) : plain;
		var temp = ApiKeyPath + ".tmp";
		File.WriteAllBytes(temp, stored);

		if (!OperatingSystem.IsWindows())
		{
			File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
		}

		File.Move(temp, ApiKeyPath, overwrite: true);
	}

	private string? ReadSavedApiKey()
	{
		try
		{
			if (!File.Exists(ApiKeyPath))
			{
				return null;
			}

			var stored = File.ReadAllBytes(ApiKeyPath);
			var plain = OperatingSystem.IsWindows() ? Dpapi.Unprotect(stored) : stored;
			return Encoding.UTF8.GetString(plain).Trim();
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
		{
			return null;
		}
	}

	/// <summary>Minimal Windows DPAPI wrapper (CurrentUser scope) so Loaf needs no extra package for secret storage.</summary>
	private static class Dpapi
	{
		private const uint kUiForbidden = 0x1;

		[StructLayout(LayoutKind.Sequential)]
		private struct DataBlob
		{
			public int Size;
			public nint Data;
		}

		[DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
		[return: MarshalAs(UnmanagedType.Bool)]
		private static extern bool CryptProtectData(ref DataBlob dataIn, string? description, nint entropy, nint reserved, nint prompt, uint flags, out DataBlob dataOut);

		[DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
		[return: MarshalAs(UnmanagedType.Bool)]
		private static extern bool CryptUnprotectData(ref DataBlob dataIn, nint description, nint entropy, nint reserved, nint prompt, uint flags, out DataBlob dataOut);

		[DllImport("kernel32.dll")]
		private static extern nint LocalFree(nint memory);

		public static byte[] Protect(byte[] plain) => Transform(plain, protect: true);

		public static byte[] Unprotect(byte[] cipher) => Transform(cipher, protect: false);

		private static unsafe byte[] Transform(byte[] input, bool protect)
		{
			fixed (byte* pointer = input)
			{
				var dataIn = new DataBlob { Size = input.Length, Data = (nint)pointer };
				var ok = protect
					? CryptProtectData(ref dataIn, "Loaf Gemini API key", 0, 0, 0, kUiForbidden, out var dataOut)
					: CryptUnprotectData(ref dataIn, 0, 0, 0, 0, kUiForbidden, out dataOut);

				if (!ok)
				{
					throw new InvalidOperationException($"DPAPI {(protect ? "protect" : "unprotect")} failed (error {Marshal.GetLastWin32Error()}).");
				}

				try
				{
					var result = new byte[dataOut.Size];
					Marshal.Copy(dataOut.Data, result, 0, dataOut.Size);
					return result;
				}
				finally
				{
					LocalFree(dataOut.Data);
				}
			}
		}
	}
}
