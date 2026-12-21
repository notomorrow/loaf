using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Styling;

namespace Loaf.Compare;

/// <summary>
/// What a coloured block is. Yours is always blue and theirs always purple, on both sides and in the result, so the
/// colour of a line says where it came from.
/// </summary>
public enum Tone
{
	Added,
	Removed,
	Yours,
	Theirs,
	Both,
	Conflict,
	Words,
	Edited,
	Quiet,
}

/// <summary>The colours of the blocks, taken from Loaf's theme.</summary>
public static class Tones
{
	private static readonly Dictionary<(Color, double), IBrush> sBrushes = [];

	private static string KeyOf(Tone tone) => tone switch
	{
		Tone.Added => "StateAdd",
		Tone.Removed => "StateDelete",
		Tone.Yours => "StateEdit",
		Tone.Theirs => "StateMove",
		Tone.Both => "StateUntracked",
		Tone.Conflict => "StateResolve",
		Tone.Words => "StateLock",
		Tone.Edited => "LoafTextMuted",
		_ => "LoafTextFaint",
	};

	/// <summary>The tone's colour in the control's theme, at an opacity.</summary>
	public static IBrush Brush(this Tone tone, Control control, double opacity = 1)
	{
		var color = control.TryFindResource(KeyOf(tone), control.ActualThemeVariant, out var found) && found is ISolidColorBrush brush
			? brush.Color
			: Colors.Gray;

		if (!sBrushes.TryGetValue((color, opacity), out var made))
		{
			made = new ImmutableSolidColorBrush(color, opacity);
			sBrushes[(color, opacity)] = made;
		}

		return made;
	}

	/// <summary>Whether the control shows in the dark theme.</summary>
	public static bool IsDark(this Control control) => control.ActualThemeVariant != ThemeVariant.Light;
}
