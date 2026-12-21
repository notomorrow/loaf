using System.Text.Json;
using Loaf.Diff;
using Loaf.Services;

namespace Loaf.Compare;

/// <summary>
/// How the diff and merge windows were left. It has a file of its own beside Loaf.json: those windows also run on their
/// own as another program's tool, and must not write over what a running Loaf keeps in Loaf.json.
/// </summary>
public sealed class CompareSettings
{
	private static readonly JsonSerializerOptions sOptions = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

	public bool DiffUnified { get; set; }

	/// <summary>The same for the diff in Loaf's right-hand panel, which is narrower and so starts unified.</summary>
	public bool PanelUnified { get; set; } = true;

	public bool MergeUnified { get; set; }

	public bool ShowBase { get; set; }

	public WhitespaceMode Whitespace { get; set; }

	public double Width { get; set; } = 1440;

	public double Height { get; set; } = 900;

	public bool Maximized { get; set; }

	private static string FilePath => Path.Combine(SettingsStore.DefaultFolder(), "Loaf.compare.json");

	public static CompareSettings Load()
	{
		try
		{
			return File.Exists(FilePath) ? JsonSerializer.Deserialize<CompareSettings>(File.ReadAllText(FilePath), sOptions) ?? new() : new();
		}
		catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
		{
			return new CompareSettings();
		}
	}

	/// <summary>Changes some of the settings on disk and leaves the rest, which another window may have changed since.</summary>
	public static void Update(Action<CompareSettings> change)
	{
		try
		{
			var settings = Load();
			change(settings);
			Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
			File.WriteAllText(FilePath, JsonSerializer.Serialize(settings, sOptions));
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
		{
			// Only a convenience.
		}
	}
}
