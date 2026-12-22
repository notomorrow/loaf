using Avalonia.Input;
using AvaloniaEdit.Editing;

namespace Loaf.Compare;

/// <summary>The keys the compare windows go by. The editor in them takes Cmd on a Mac where it takes Ctrl elsewhere, so
/// they do too.</summary>
public static class Shortcuts
{
	/// <summary>What picks a column, with the arrows or the mouse: Shift+Alt, or Shift+Ctrl on a Mac.</summary>
	public static readonly KeyModifiers Column = HotkeyConfiguration.BoxSelectionModifiers | KeyModifiers.Shift;

	/// <summary>The modifiers held, with Cmd as Ctrl on a Mac.</summary>
	public static KeyModifiers Modifiers(this KeyEventArgs e) =>
		OperatingSystem.IsMacOS() && e.KeyModifiers.HasFlag(KeyModifiers.Meta)
			? e.KeyModifiers & ~KeyModifiers.Meta | KeyModifiers.Control
			: e.KeyModifiers;
}
