using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace Loaf.Views;

/// <summary>The Loaf mark: a golden loaf with three scores across its crust, drawn so it is sharp at any size.</summary>
public sealed class LoafLogo : Control
{
	private static readonly Geometry sLoaf = Geometry.Parse(
		"M 3,17 C 3,9.5 8.5,5 16,5 C 23.5,5 29,9.5 29,17 L 29,22.5 C 29,24.5 27.5,26 25.5,26 L 6.5,26 C 4.5,26 3,24.5 3,22.5 Z");

	private static readonly Geometry sCrumb = Geometry.Parse(
		"M 5.5,18 C 5.5,12 10,8 16,8 C 22,8 26.5,12 26.5,18 L 26.5,22 C 26.5,23 25.8,23.6 24.8,23.6 L 7.2,23.6 C 6.2,23.6 5.5,23 5.5,22 Z");

	private static readonly Geometry sScores = Geometry.Parse("M 9.5,13.5 L 12.5,10 M 14.5,13.5 L 17.5,10 M 19.5,13.5 L 22.5,10");

	private static readonly IBrush sCrust = new LinearGradientBrush
	{
		StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
		EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
		GradientStops = { new GradientStop(Color.Parse("#F4BF6E"), 0), new GradientStop(Color.Parse("#C8782D"), 1) },
	};

	private static readonly IBrush sInner = new SolidColorBrush(Color.Parse("#40FFF3DC"));
	private static readonly IPen sScorePen = new Pen(new SolidColorBrush(Color.Parse("#FFF3DC")), 1.8, lineCap: PenLineCap.Round);

	public override void Render(DrawingContext context)
	{
		var scale = Math.Min(Bounds.Width, Bounds.Height) / 32.0;

		using (context.PushTransform(Matrix.CreateScale(scale, scale)))
		{
			Draw(context);
		}
	}

	private static void Draw(DrawingContext context)
	{
		context.DrawGeometry(sCrust, null, sLoaf);
		context.DrawGeometry(sInner, null, sCrumb);
		context.DrawGeometry(null, sScorePen, sScores);
	}

	/// <summary>The mark as a bitmap, for the window icon.</summary>
	public static Bitmap Render(int size)
	{
		var bitmap = new RenderTargetBitmap(new PixelSize(size, size), new Vector(96, 96));

		using (var context = bitmap.CreateDrawingContext())
		using (context.PushTransform(Matrix.CreateScale(size / 32.0, size / 32.0)))
		{
			Draw(context);
		}

		return bitmap;
	}
}
