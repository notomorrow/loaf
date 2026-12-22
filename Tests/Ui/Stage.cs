using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.Threading;
using Loaf.Compare;
using Loaf.Diff;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace Loaf.Ui.Tests;

/// <summary>Runs Loaf's windows offscreen, and saves what they look like when LOAF_SHOTS names a folder.</summary>
public static class Stage
{
	private static readonly HeadlessUnitTestSession sSession = HeadlessUnitTestSession.StartNew(typeof(Stage));

	/// <summary>What most shortcuts start with: Cmd on a Mac, Ctrl elsewhere.</summary>
	public static readonly RawInputModifiers Command = OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control;

	public static AppBuilder BuildAvaloniaApp() =>
		AppBuilder.Configure<App>()
			.UseSkia()
			.WithInterFont()
			.UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });

	public static Task Run(Action test) => Run(() =>
	{
		test();
		return Task.CompletedTask;
	});

	public static Task Run(Func<Task> test) => sSession.Dispatch(async () =>
	{
		try
		{
			await test();
		}
		finally
		{
			// What is still queued would run once this test's application is gone, and break the fonts of the next one's.
			Settle();

			// A worker can queue more after that, such as a text's colours. If that throws without the fonts, the clean-up
			// stops halfway, and the next test waits for this one's dispatcher.
			Dispatcher.UIThread.UnhandledException += (_, e) => e.Handled = true;
		}

		return 0;
	}, CancellationToken.None);

	public static CompareWindow Open(MergeRequest request, CompareSettings? settings = null) => Show(CompareWindow.ForMerge(request, settings ?? new()));

	public static CompareWindow Open(DiffRequest request, CompareSettings? settings = null) => Show(CompareWindow.ForDiff(request, settings ?? new()));

	private static CompareWindow Show(CompareWindow window)
	{
		window.Show();
		Settle();
		return window;
	}

	/// <summary>Runs everything queued, including what waits for a frame to be drawn.</summary>
	public static void Settle()
	{
		for (var round = 0; round < 4; round++)
		{
			Dispatcher.UIThread.RunJobs();
			AvaloniaHeadlessPlatform.ForceRenderTimerTick();
		}
	}

	/// <summary>Waits for the code's colours, which a worker thread works out.</summary>
	public static async Task Colored()
	{
		await Task.Delay(700);
		Settle();
	}

	public static void Shot(this TopLevel window, string name)
	{
		Settle();

		if (Environment.GetEnvironmentVariable("LOAF_SHOTS") is { Length: > 0 } folder)
		{
			Directory.CreateDirectory(folder);
			window.CaptureRenderedFrame()?.Save(Path.Combine(folder, name + ".png"));
		}
	}

	public static void Key(this TopLevel window, Key key, RawInputModifiers modifiers = RawInputModifiers.None)
	{
		// Nothing listens for the release, and the key may have closed the window by then.
		window.KeyPress(key, modifiers, PhysicalKey.None, null);
		Settle();
	}

	public static void Type(this TopLevel window, string text)
	{
		window.KeyTextInput(text);
		Settle();
	}

	public static void Click(this TopLevel window, Control control)
	{
		var at = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
		window.MouseMove(at);
		window.MouseDown(at, MouseButton.Left);
		window.MouseUp(at, MouseButton.Left);
		Settle();
	}

	public static void UseTheme(bool dark) => Application.Current!.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;

	public static TextFile File(string name, string text) => TextFile.FromBytes(name, System.Text.Encoding.UTF8.GetBytes(text));
}
