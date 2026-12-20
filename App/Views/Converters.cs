using Avalonia.Data.Converters;

namespace Loaf.Views;

/// <summary>Small converters the views share.</summary>
public static class Converters
{
	/// <summary>A workspace whose folder no longer holds one is shown greyed.</summary>
	public static readonly IValueConverter ValidOpacity = new FuncValueConverter<bool, double>(valid => valid ? 1.0 : 0.55);

	/// <summary>A multi-line prompt gets room for a paragraph.</summary>
	public static readonly IValueConverter MultilineHeight = new FuncValueConverter<bool, double>(multiline => multiline ? 110 : 0);
}
