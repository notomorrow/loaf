using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Loaf.Views;

/// <summary>Draws a sound's waveform from its peaks: a low and a high level from -1 to 1 for each column.</summary>
public sealed class WaveformView : Control
{
	public static readonly StyledProperty<float[]?> PeaksProperty =
		AvaloniaProperty.Register<WaveformView, float[]?>(nameof(Peaks));

	public static readonly StyledProperty<IBrush?> FillProperty =
		AvaloniaProperty.Register<WaveformView, IBrush?>(nameof(Fill), Brushes.Orange);

	public static readonly StyledProperty<IBrush?> AxisProperty =
		AvaloniaProperty.Register<WaveformView, IBrush?>(nameof(Axis), Brushes.Gray);

	static WaveformView() => AffectsRender<WaveformView>(PeaksProperty, FillProperty, AxisProperty);

	public float[]? Peaks
	{
		get => GetValue(PeaksProperty);
		set => SetValue(PeaksProperty, value);
	}

	public IBrush? Fill
	{
		get => GetValue(FillProperty);
		set => SetValue(FillProperty, value);
	}

	public IBrush? Axis
	{
		get => GetValue(AxisProperty);
		set => SetValue(AxisProperty, value);
	}

	public override void Render(DrawingContext context)
	{
		var width = Bounds.Width;
		var height = Bounds.Height;
		var middle = height / 2;

		if (Axis is { } axis)
		{
			context.DrawLine(new Pen(axis, 1), new Point(0, Math.Round(middle) + 0.5), new Point(width, Math.Round(middle) + 0.5));
		}

		if (Peaks is not { Length: >= 2 } peaks || width < 2)
		{
			return;
		}

		var columns = peaks.Length / 2;
		var pixels = (int)width;
		var lows = new double[pixels];
		var highs = new double[pixels];

		for (var x = 0; x < pixels; x++)
		{
			var first = x * columns / pixels;
			var last = Math.Max(first + 1, (x + 1) * columns / pixels);
			float low = 0, high = 0;

			for (var column = first; column < last && column < columns; column++)
			{
				low = Math.Min(low, peaks[column * 2]);
				high = Math.Max(high, peaks[column * 2 + 1]);
			}

			// Keep a hairline where it's silent, so the shape reads as one band.
			lows[x] = middle - Math.Min(low * middle, -0.5);
			highs[x] = middle - Math.Max(high * middle, 0.5);
		}

		var geometry = new StreamGeometry();

		using (var figure = geometry.Open())
		{
			figure.BeginFigure(new Point(0, highs[0]), isFilled: true);

			for (var x = 1; x < pixels; x++)
			{
				figure.LineTo(new Point(x, highs[x]));
			}

			for (var x = pixels - 1; x >= 0; x--)
			{
				figure.LineTo(new Point(x, lows[x]));
			}

			figure.EndFigure(isClosed: true);
		}

		context.DrawGeometry(Fill, null, geometry);
	}
}
