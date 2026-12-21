using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Platform;
using Avalonia.Threading;

namespace Loaf.Compare;

/// <summary>A window with a diff or a merge in it, opened from Loaf or by another program through Loaf's command line.</summary>
public sealed class CompareWindow : Window
{
	private readonly IComparePanel mPanel;
	private readonly CompareSettings mSettings;
	private bool mbCloseNow;

	private CompareWindow(IComparePanel panel, CompareSettings settings)
	{
		mPanel = panel;
		mSettings = settings;
		Title = panel.Title;
		Icon = new WindowIcon(AssetLoader.Open(new Uri("avares://Loaf/Assets/Loaf.ico")));
		Width = settings.Width;
		Height = settings.Height;
		MinWidth = 640;
		MinHeight = 360;
		WindowState = settings.Maximized ? WindowState.Maximized : WindowState.Normal;
		WindowStartupLocation = WindowStartupLocation.CenterScreen;
		FontSize = 13;
		this[!BackgroundProperty] = new DynamicResourceExtension("LoafSurface");
		this[!ForegroundProperty] = new DynamicResourceExtension("LoafText");
		this[!FontFamilyProperty] = new DynamicResourceExtension("LoafFont");
		Content = panel.View;
		panel.TitleChanged += () => Title = panel.Title;
		panel.CloseRequested += Close;
		AddHandler(KeyDownEvent, OnKey, RoutingStrategies.Tunnel);

		if (panel is MergePanel merge)
		{
			merge.Saved += () =>
			{
				Outcome = merge.Outcome;
				CloseNow();
			};
		}
	}

	/// <summary>How a merge ended: NotSaved when it was closed and left as it was.</summary>
	public MergeOutcome Outcome { get; private set; }

	public IComparePanel Panel => mPanel;

	public static CompareWindow ForDiff(DiffRequest request, CompareSettings? settings = null)
	{
		settings ??= CompareSettings.Load();
		return new CompareWindow(new DiffPanel(request, settings), settings);
	}

	public static CompareWindow ForMerge(MergeRequest request, CompareSettings? settings = null)
	{
		settings ??= CompareSettings.Load();
		return new CompareWindow(new MergePanel(request, settings), settings);
	}

	/// <summary>A small window that says why there is no diff or merge to show.</summary>
	public static CompareWindow ForMessage(string title, string text, int exit_code) =>
		new(new MessagePanel(title, text, exit_code), new CompareSettings { Width = 520, Height = 240 }) { MinWidth = 320, MinHeight = 160 };

	private void OnKey(object? sender, KeyEventArgs e)
	{
		if (!e.Handled && mPanel.HandleKey(e))
		{
			e.Handled = true;
		}
	}

	protected override void OnOpened(EventArgs e)
	{
		base.OnOpened(e);
		Dispatcher.UIThread.Post(mPanel.OnShown, DispatcherPriority.Background);
	}

	private void CloseNow()
	{
		mbCloseNow = true;
		Close();
	}

	protected override void OnClosing(WindowClosingEventArgs e)
	{
		if (!mbCloseNow && !mPanel.CanClose(CloseNow))
		{
			e.Cancel = true;
		}

		base.OnClosing(e);

		if (!e.Cancel && mPanel is not MessagePanel)
		{
			CompareSettings.Update(settings =>
			{
				if (mPanel is MergePanel)
				{
					settings.MergeUnified = mSettings.MergeUnified;
					settings.ShowBase = mSettings.ShowBase;
				}
				else
				{
					settings.DiffUnified = mSettings.DiffUnified;
					settings.Whitespace = mSettings.Whitespace;
				}

				settings.Maximized = WindowState == WindowState.Maximized;

				if (WindowState == WindowState.Normal)
				{
					settings.Width = Width;
					settings.Height = Height;
				}
			});
		}
	}
}
