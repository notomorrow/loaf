using TextMateSharp.Grammars;

namespace Loaf.Services;

/// <summary>
/// The TextMate grammars the file preview colours code with: the ones TextMateSharp ships, and Loaf's own from the
/// Grammars folder beside the app, such as CDF. One registry per theme serves every preview; callers lock it while they
/// tokenise, since a grammar isn't safe on two threads at once.
/// </summary>
public static class Grammars
{
	private static readonly Lazy<RegistryOptions> sRegistry = new(Load);
	private static readonly Lazy<Dictionary<string, string>> sNames = new(LoadNames);
	private static readonly Lazy<TextMateSharp.Registry.Registry> sDark = new(() => MakeRegistry(ThemeName.DarkPlus));
	private static readonly Lazy<TextMateSharp.Registry.Registry> sLight = new(() => MakeRegistry(ThemeName.LightPlus));

	public static RegistryOptions Registry => sRegistry.Value;

	/// <summary>The grammars, with the theme whose colours their tokens carry.</summary>
	public static TextMateSharp.Registry.Registry RegistryFor(bool dark) => dark ? sDark.Value : sLight.Value;

	private static TextMateSharp.Registry.Registry MakeRegistry(ThemeName theme)
	{
		var registry = new TextMateSharp.Registry.Registry(Registry);
		registry.SetTheme(Registry.LoadTheme(theme));
		return registry;
	}

	public static string ScopeForExtension(string extension) =>
		extension.Length == 0 ? "" : Registry.GetScopeByExtension(extension) ?? "";

	public static string ScopeForLanguage(string language) => Registry.GetScopeByLanguageId(language) ?? "";

	/// <summary>What people call the language a scope colours, such as Lua for source.lua.</summary>
	public static string? LanguageName(string scope) =>
		scope.Length == 0 ? null : sNames.Value.TryGetValue(scope, out var name) ? name : null;

	/// <summary>Reads what the first file shown would otherwise wait for.</summary>
	public static void WarmUp(bool dark) => Task.Run(() => RegistryFor(dark));

	private static RegistryOptions Load()
	{
		var registry = new RegistryOptions(ThemeName.DarkPlus);
		var own = Path.Combine(AppContext.BaseDirectory, "Grammars");

		if (Directory.Exists(own))
		{
			try
			{
				registry.LoadFromLocalDir(own, false);
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
			{
				// Without Loaf's own grammars those files show as plain text.
			}
		}

		return registry;
	}

	private static Dictionary<string, string> LoadNames()
	{
		var names = new Dictionary<string, string>(StringComparer.Ordinal)
		{
			["source.cpp"] = "C++",
			["source.c"] = "C",
			["source.cs"] = "C#",
			["source.cdf"] = "CDF",
			["source.hlsl"] = "Shader",
			["source.ini"] = "Settings",
			["text.xml"] = "XML",
			["text.html.markdown"] = "Markdown",
			["source.json"] = "JSON",
			["source.lua"] = "Lua",
			["source.python"] = "Python",
			["source.powershell"] = "PowerShell",
			["source.shell"] = "Shell",
			["source.yaml"] = "YAML",
		};

		foreach (var language in Registry.GetAvailableLanguages())
		{
			var scope = Registry.GetScopeByLanguageId(language.Id);

			if (!string.IsNullOrEmpty(scope) && !names.ContainsKey(scope))
			{
				names[scope] = language.Aliases?.FirstOrDefault() ?? language.Id;
			}
		}

		return names;
	}
}
