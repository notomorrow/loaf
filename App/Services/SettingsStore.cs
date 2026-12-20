using System.Text.Json;

namespace Loaf.Services;

/// <summary>What Loaf remembers between runs. Tokens are never here: they stay in Crumb's Credentials.txt.</summary>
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
}

/// <summary>Reads and writes Loaf.json beside Crumb's Credentials.txt, replacing it in one step.</summary>
public sealed class SettingsStore
{
	private static readonly JsonSerializerOptions sOptions = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
	private string mPath = DefaultPath();

	public LoafSettings Current { get; private set; } = new();

	private static string DefaultPath()
	{
		var folder = Environment.GetEnvironmentVariable("CRUMB_CONFIG_FOLDER");

		if (string.IsNullOrEmpty(folder))
		{
			folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Crumb");
		}

		return Path.Combine(folder, "Loaf.json");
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
}
