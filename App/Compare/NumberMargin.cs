using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using AvaloniaEdit.Editing;
using AvaloniaEdit.Rendering;

namespace Loaf.Compare;

/// <summary>The unified view's line numbers: the left side's and the right side's, with a sign for a changed line.</summary>
public sealed class NumberMargin : AbstractMargin
{
	private const double kSize = 11.5;

	private IReadOnlyList<(int Left, int Right)> mNumbers = [];
	private double mDigits = 1;

	/// <summary>Sets each line's numbers, 0 for the side that doesn't have it.</summary>
	public void Set(IReadOnlyList<(int Left, int Right)> numbers)
	{
		mNumbers = numbers;
		var digits = Math.Max(3, numbers.Count == 0 ? 0 : numbers.Max(pair => Math.Max(pair.Left, pair.Right)).ToString(CultureInfo.InvariantCulture).Length);

		if (digits != mDigits)
		{
			mDigits = digits;
			InvalidateMeasure();
		}

		InvalidateVisual();
	}

	private FormattedText Format(string text, IBrush brush) =>
		new(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface(GetValue(TextElementFont)), kSize, brush);

	private static readonly AttachedProperty<FontFamily> TextElementFont = Avalonia.Controls.Documents.TextElement.FontFamilyProperty;

	protected override Size MeasureOverride(Size available)
	{
		var digit = Format("0", Brushes.Gray).Width;
		return new Size(digit * (mDigits * 2 + 4), 0);
	}

	protected override void OnTextViewChanged(TextView? old_view, TextView? new_view)
	{
		if (old_view is not null)
		{
			old_view.VisualLinesChanged -= OnLinesChanged;
		}

		base.OnTextViewChanged(old_view!, new_view!);

		if (new_view is not null)
		{
			new_view.VisualLinesChanged += OnLinesChanged;
		}
	}

	private void OnLinesChanged(object? sender, EventArgs e) => InvalidateVisual();

	public override void Render(DrawingContext context)
	{
		if (TextView is not { VisualLinesValid: true } view)
		{
			return;
		}

		var digit = Format("0", Brushes.Gray).Width;
		var faint = Tone.Quiet.Brush(this);

		foreach (var line in view.VisualLines)
		{
			var index = line.FirstDocumentLine.LineNumber - 1;

			if (index >= mNumbers.Count)
			{
				break;
			}

			var (left, right) = mNumbers[index];
			var y = line.VisualTop - view.VerticalOffset + 1.5;

			if (left > 0)
			{
				var text = Format(left.ToString(CultureInfo.InvariantCulture), faint);
				context.DrawText(text, new Point(digit * mDigits - text.Width, y));
			}

			if (right > 0)
			{
				var text = Format(right.ToString(CultureInfo.InvariantCulture), faint);
				context.DrawText(text, new Point(digit * (mDigits * 2 + 1) - text.Width, y));
			}

			if (left == 0 || right == 0)
			{
				context.DrawText(Format(left == 0 ? "+" : "−", (left == 0 ? Tone.Added : Tone.Removed).Brush(this)), new Point(digit * (mDigits * 2 + 2), y));
			}
		}
	}
}
