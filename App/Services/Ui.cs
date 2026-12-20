using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace Loaf.Services;

/// <summary>
/// Attached helpers for views. <c>Ui.Kind</c> puts a <c>k-&lt;kind&gt;</c> class on a control, so styles can colour it from
/// the theme's state brushes and follow a theme switch, which a converter returning a brush can't.
/// </summary>
public sealed class Ui : AvaloniaObject
{
	public static readonly AttachedProperty<string?> KindProperty =
		AvaloniaProperty.RegisterAttached<Ui, Control, string?>("Kind");

	static Ui()
	{
		KindProperty.Changed.AddClassHandler<Control>((control, change) =>
		{
			if (change.OldValue is string old && old.Length > 0)
			{
				control.Classes.Remove("k-" + old);
			}

			if (change.NewValue is string kind && kind.Length > 0)
			{
				control.Classes.Add("k-" + kind);
			}
		});
		DiffKindProperty.Changed.AddClassHandler<Control>((control, change) => SwapClass(control, "d-", change));
		RevealProperty.Changed.AddClassHandler<Control>(OnRevealChanged);
		FollowTailProperty.Changed.AddClassHandler<ListBox>(OnFollowTailChanged);
	}

	public static string? GetKind(Control control) => control.GetValue(KindProperty);
	public static void SetKind(Control control, string? value) => control.SetValue(KindProperty, value);

	/// <summary>Puts a <c>d-&lt;kind&gt;</c> class on a diff line: add, remove, context, hunk or meta.</summary>
	public static readonly AttachedProperty<string?> DiffKindProperty =
		AvaloniaProperty.RegisterAttached<Ui, Control, string?>("DiffKind");

	public static string? GetDiffKind(Control control) => control.GetValue(DiffKindProperty);
	public static void SetDiffKind(Control control, string? value) => control.SetValue(DiffKindProperty, value);

	private static void SwapClass(Control control, string prefix, AvaloniaPropertyChangedEventArgs change)
	{
		if (change.OldValue is string old && old.Length > 0)
		{
			control.Classes.Remove(prefix + old);
		}

		if (change.NewValue is string kind && kind.Length > 0)
		{
			control.Classes.Add(prefix + kind);
		}
	}

	/// <summary>Adds "reveal" now and "shown" a frame after the control arrives, so its entrance animates.</summary>
	public static readonly AttachedProperty<bool> RevealProperty =
		AvaloniaProperty.RegisterAttached<Ui, Control, bool>("Reveal");

	public static bool GetReveal(Control control) => control.GetValue(RevealProperty);
	public static void SetReveal(Control control, bool value) => control.SetValue(RevealProperty, value);

	private static void OnRevealChanged(Control control, AvaloniaPropertyChangedEventArgs change)
	{
		if (change.NewValue is not true)
		{
			return;
		}

		control.Classes.Add("reveal");
		control.AttachedToVisualTree += (_, _) =>
		{
			control.Classes.Remove("shown");
			Avalonia.Threading.DispatcherTimer.RunOnce(() => control.Classes.Add("shown"), TimeSpan.FromMilliseconds(16));
		};
		control.DetachedFromVisualTree += (_, _) => control.Classes.Remove("shown");

		if (control.IsAttachedToVisualTree())
		{
			Avalonia.Threading.DispatcherTimer.RunOnce(() => control.Classes.Add("shown"), TimeSpan.FromMilliseconds(16));
		}
	}

	/// <summary>Scrolls a list to its last item whenever one is added, unless the user has scrolled up.</summary>
	public static readonly AttachedProperty<bool> FollowTailProperty =
		AvaloniaProperty.RegisterAttached<Ui, ListBox, bool>("FollowTail");

	public static bool GetFollowTail(ListBox list) => list.GetValue(FollowTailProperty);
	public static void SetFollowTail(ListBox list, bool value) => list.SetValue(FollowTailProperty, value);

	private static void OnFollowTailChanged(ListBox list, AvaloniaPropertyChangedEventArgs change)
	{
		if (change.NewValue is not true)
		{
			return;
		}

		list.Items.CollectionChanged += (_, _) =>
		{
			if (list.ItemCount > 0)
			{
				Avalonia.Threading.Dispatcher.UIThread.Post(() => list.ScrollIntoView(list.ItemCount - 1), Avalonia.Threading.DispatcherPriority.Background);
			}
		};
	}

}

/// <summary>Formatting shared by view models.</summary>
public static class Fmt
{
	public static string Bytes(ulong bytes) => bytes switch
	{
		< 1024 => $"{bytes} B",
		< 1024 * 1024 => $"{bytes / 1024.0:0.#} KiB",
		< 1024UL * 1024 * 1024 => $"{bytes / (1024.0 * 1024):0.#} MiB",
		_ => $"{bytes / (1024.0 * 1024 * 1024):0.##} GiB",
	};

	public static DateTimeOffset FromUnix(ulong seconds) => DateTimeOffset.FromUnixTimeSeconds((long)seconds).ToLocalTime();

	public static string Relative(ulong seconds)
	{
		if (seconds == 0)
		{
			return "";
		}

		var span = DateTimeOffset.UtcNow - DateTimeOffset.FromUnixTimeSeconds((long)seconds);

		return span.TotalSeconds switch
		{
			< 45 => "just now",
			< 90 => "a minute ago",
			< 3600 => $"{(int)span.TotalMinutes} min ago",
			< 7200 => "an hour ago",
			< 86400 => $"{(int)span.TotalHours} h ago",
			< 172800 => "yesterday",
			< 604800 => $"{(int)span.TotalDays} days ago",
			_ => FromUnix(seconds).ToString("d MMM yyyy", CultureInfo.CurrentCulture),
		};
	}

	public static string Full(ulong seconds) => seconds == 0 ? "" : FromUnix(seconds).ToString("ddd d MMM yyyy, HH:mm", CultureInfo.CurrentCulture);

	public static string FirstLine(string text)
	{
		var end = text.IndexOf('\n');
		return (end < 0 ? text : text[..end]).Trim();
	}

	public static string FileName(string path)
	{
		var slash = path.LastIndexOf('/');
		return slash < 0 ? path : path[(slash + 1)..];
	}

	public static string Folder(string path)
	{
		var slash = path.LastIndexOf('/');
		return slash < 0 ? "" : path[..slash];
	}

	public static string Initials(string name)
	{
		if (string.IsNullOrWhiteSpace(name))
		{
			return "?";
		}

		var parts = name.Split([' ', '.', '-', '_'], StringSplitOptions.RemoveEmptyEntries);
		return parts.Length >= 2
			? $"{char.ToUpperInvariant(parts[0][0])}{char.ToUpperInvariant(parts[1][0])}"
			: name[..Math.Min(2, name.Length)].ToUpperInvariant();
	}

	/// <summary>A pleasant colour for a person, the same every time for the same name.</summary>
	public static IBrush Avatar(string name)
	{
		var hash = 17u;

		foreach (var character in name)
		{
			hash = hash * 31 + character;
		}

		var hue = hash % 360 / 360.0;
		return new SolidColorBrush(FromHsl(hue, 0.42, 0.56));
	}

	private static Color FromHsl(double h, double s, double l)
	{
		static double Channel(double p, double q, double t)
		{
			if (t < 0) t += 1;
			if (t > 1) t -= 1;
			if (t < 1.0 / 6) return p + (q - p) * 6 * t;
			if (t < 0.5) return q;
			if (t < 2.0 / 3) return p + (q - p) * (2.0 / 3 - t) * 6;
			return p;
		}

		var q = l < 0.5 ? l * (1 + s) : l + s - l * s;
		var p = 2 * l - q;
		return Color.FromRgb(
			(byte)(Channel(p, q, h + 1.0 / 3) * 255),
			(byte)(Channel(p, q, h) * 255),
			(byte)(Channel(p, q, h - 1.0 / 3) * 255));
	}

	/// <summary>The kind a file action is coloured as.</summary>
	public static string ActionKind(string action) => action switch
	{
		"edit" => "edit",
		"add" or "branch" => "add",
		"delete" => "delete",
		"moveadd" or "movedelete" => "move",
		"integrate" => "edit",
		_ => "unchanged",
	};

	/// <summary>The short upper-case word a pill shows for an action or a state.</summary>
	public static string ActionLabel(string action) => action switch
	{
		"moveadd" => "MOVE",
		"movedelete" => "MOVED",
		"" => "",
		_ => action.ToUpperInvariant(),
	};
}

/// <summary>True when the value is not null and not an empty string or zero.</summary>
public sealed class IsSetConverter : IValueConverter
{
	public static readonly IsSetConverter Instance = new();

	public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value switch
	{
		null => false,
		string text => text.Length > 0,
		int number => number != 0,
		ulong number => number != 0,
		bool flag => flag,
		_ => true,
	};

	public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}
