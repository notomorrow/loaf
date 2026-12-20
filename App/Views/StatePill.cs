using Avalonia;
using Avalonia.Controls.Primitives;

namespace Loaf.Views;

/// <summary>A small tinted label such as EDIT or LOCKED, coloured by the k-&lt;kind&gt; class Ui.Kind gives it.</summary>
public sealed class StatePill : TemplatedControl
{
	public static readonly StyledProperty<string?> TextProperty = AvaloniaProperty.Register<StatePill, string?>(nameof(Text));

	public string? Text
	{
		get => GetValue(TextProperty);
		set => SetValue(TextProperty, value);
	}
}
