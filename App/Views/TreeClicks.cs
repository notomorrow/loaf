using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using Loaf.ViewModels;

namespace Loaf.Views;

/// <summary>What a click in one of the file trees was on.</summary>
public static class TreeClicks
{
	/// <summary>The row a plain click picked, or null for one on the row's arrow, which opens and closes it, or with a key
	/// held to select several.</summary>
	public static TreeRow? PickedRow(TappedEventArgs e) =>
		(e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Shift | KeyModifiers.Meta)) == 0
			&& e.Source is Control control && control.FindAncestorOfType<Button>(includeSelf: true) is null
			? control.DataContext as TreeRow
			: null;
}
