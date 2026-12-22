using System.ComponentModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Loaf.ViewModels;
using Loaf.Compare;

namespace Loaf.Views;

public sealed partial class MainWindow : Window, IUiHost
{
	public MainWindow()
	{
		InitializeComponent();
		AddHandler(DragDrop.DropEvent, OnDrop);
		AddHandler(DragDrop.DragOverEvent, OnDragOver);
		Activated += (_, _) => _ = Model?.OnWindowActivatedAsync();
		Closing += (_, _) => SaveWindow();
	}

	private MainViewModel? Model => DataContext as MainViewModel;

	protected override void OnDataContextChanged(EventArgs e)
	{
		base.OnDataContextChanged(e);

		if (Model is { } model)
		{
			model.PropertyChanged += OnModelChanged;
			var settings = model.Settings.Current;
			Width = settings.Width;
			Height = settings.Height;

			if (settings.Maximized)
			{
				WindowState = WindowState.Maximized;
			}
		}
	}

	protected override void OnOpened(EventArgs e)
	{
		base.OnOpened(e);
		UpdateBackdrop();
	}

	protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
	{
		base.OnPropertyChanged(change);

		if (change.Property == ActualTransparencyLevelProperty)
		{
			UpdateBackdrop();
		}
	}

	/// <summary>Mica shows through the chrome when the system draws it; otherwise the window paints its own backdrop.</summary>
	private void UpdateBackdrop()
	{
		// The transparency level is first set while the window is still being built, before its names exist.
		if (NameScope.GetNameScope(this) is null)
		{
			return;
		}

		var backdrop = this.FindControl<Border>("Backdrop");

		if (backdrop is not null)
		{
			backdrop.IsVisible = ActualTransparencyLevel == WindowTransparencyLevel.None;
		}
	}

	private void OnModelChanged(object? sender, PropertyChangedEventArgs e)
	{
		if (e.PropertyName == nameof(MainViewModel.IsPaletteOpen) && Model?.IsPaletteOpen == true)
		{
			Dispatcher.UIThread.Post(() => this.FindControl<TextBox>("PaletteBox")?.Focus(), DispatcherPriority.Input);
		}
	}

	private void SaveWindow()
	{
		if (Model is not { } model)
		{
			return;
		}

		var settings = model.Settings.Current;
		settings.Maximized = WindowState == WindowState.Maximized;

		if (WindowState == WindowState.Normal)
		{
			settings.Width = Width;
			settings.Height = Height;
		}

		model.Settings.Save();
	}

	/// <summary>True when a press in the title bar is on its bare chrome, or its text, rather than on a button: the bar
	/// holds the workspace's own buttons, and only the rest of it moves the window.</summary>
	private static bool IsOnChrome(object? source) => source is not Visual visual || visual.FindAncestorOfType<Button>(includeSelf: true) is null;

	private void OnTitleBarPressed(object? sender, PointerPressedEventArgs e)
	{
		if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && IsOnChrome(e.Source))
		{
			BeginMoveDrag(e);
		}
	}

	private void OnTitleBarDoubleTapped(object? sender, TappedEventArgs e)
	{
		if (IsOnChrome(e.Source))
		{
			WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
		}
	}

	private void OnToastPressed(object? sender, PointerPressedEventArgs e)
	{
		if (sender is Control { DataContext: ToastViewModel toast })
		{
			Model?.DismissToastCommand.Execute(toast);
		}
	}

	private void OnPaletteScrimPressed(object? sender, PointerPressedEventArgs e) => Model!.IsPaletteOpen = false;

	private void OnDialogScrimPressed(object? sender, PointerPressedEventArgs e)
	{
		if (Model?.Dialog is { IsWorking: false } dialog)
		{
			dialog.CancelCommand.Execute(null);
		}
	}

	private void OnPaletteKeyDown(object? sender, KeyEventArgs e)
	{
		if (Model is not { } model)
		{
			return;
		}

		switch (e.Key)
		{
			case Key.Down:
				model.Palette.Move(1);
				ScrollPaletteToSelection();
				e.Handled = true;
				break;
			case Key.Up:
				model.Palette.Move(-1);
				ScrollPaletteToSelection();
				e.Handled = true;
				break;
			case Key.Enter:
				model.Palette.Execute(null);
				e.Handled = true;
				break;
			case Key.Escape:
				model.IsPaletteOpen = false;
				e.Handled = true;
				break;
		}
	}

	private void ScrollPaletteToSelection()
	{
		if (this.FindControl<ListBox>("PaletteList") is { } list && Model?.Palette.Selected is { } selected)
		{
			list.ScrollIntoView(selected);
		}
	}

	private void OnPaletteTapped(object? sender, TappedEventArgs e)
	{
		if (e.Source is Control { DataContext: PaletteItem item })
		{
			Model?.Palette.Execute(item);
		}
	}

	private void OnRemoveWorkspace(object? sender, RoutedEventArgs e)
	{
		if (sender is Control { DataContext: WorkspaceNode node })
		{
			Model?.RemoveWorkspace(node);
		}
	}

	private async void OnCopyLogLine(object? sender, RoutedEventArgs e)
	{
		if (sender is Control { DataContext: LogLineViewModel line } && Model?.Host is { } host)
		{
			await host.CopyAsync($"{line.Time}\t{line.State}\t{line.Path}\t{line.Detail}".TrimEnd());
		}
	}

#pragma warning disable CS0618 // DataTransfer replaces Data in Avalonia 12; 11.3 still routes drops through Data.
	private void OnDragOver(object? sender, DragEventArgs e)
	{
		e.DragEffects = e.Data.Contains(DataFormats.Files) ? DragDropEffects.Link : DragDropEffects.None;
	}

	private async void OnDrop(object? sender, DragEventArgs e)
	{
		var folder = e.Data.GetFiles()?.OfType<IStorageFolder>().FirstOrDefault();

		if (folder?.TryGetLocalPath() is { } path && Model is { } model)
		{
			await model.AddWorkspaceAsync(path);
		}
	}

#pragma warning restore CS0618

	public async Task<string?> PickFolderAsync(string title)
	{
		var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title, AllowMultiple = false });
		return folders.FirstOrDefault()?.TryGetLocalPath();
	}

	public async Task<string?> PickSaveFileAsync(string title, string suggestedName)
	{
		var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
		{
			Title = title,
			SuggestedFileName = suggestedName,
		});
		return file?.TryGetLocalPath();
	}

	public void OpenExternal(string path)
	{
		if (!Services.ExternalTools.LaunchEditor(Model?.Settings.Current.ExternalEditor ?? "", path, out var error) && error.Length > 0)
		{
			Model?.Toast("error", "Couldn't open file", error);
		}
	}

	public void OpenTerminal(string folder)
	{
		if (!Services.ExternalTools.OpenTerminal(folder, out var error) && error.Length > 0)
		{
			Model?.Toast("error", "Couldn't open terminal", error);
		}
	}

	public async Task CopyAsync(string text)
	{
		if (Clipboard is { } clipboard)
		{
			await clipboard.SetTextAsync(text);
			Model?.Toast("info", "Copied");
		}
	}

	public void Reveal(string path)
	{
		try
		{
			if (OperatingSystem.IsMacOS())
			{
				if (File.Exists(path) || Directory.Exists(path))
				{
					Process.Start("open", File.Exists(path) ? ["-R", path] : [path]);
				}

				return;
			}

			var native = path.Replace('/', '\\');

			if (File.Exists(native))
			{
				Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{native}\"") { UseShellExecute = true });
			}
			else if (Directory.Exists(native))
			{
				Process.Start(new ProcessStartInfo("explorer.exe", $"\"{native}\"") { UseShellExecute = true });
			}
		}
		catch (Exception exception) when (exception is Win32Exception or InvalidOperationException)
		{
			Model?.Toast("error", "Couldn't open the file manager", exception.Message);
		}
	}

	public void ApplyTheme(bool dark)
	{
		if (Application.Current is { } app)
		{
			app.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
		}
	}

	public void ShowDiff(DiffRequest request) => CompareWindow.ForDiff(request).Show();

	public async Task<MergeOutcome> ShowMergeAsync(MergeRequest request)
	{
		var window = CompareWindow.ForMerge(request);
		var closed = new TaskCompletionSource();
		window.Closed += (_, _) => closed.SetResult();
		window.Show();
		await closed.Task;
		return window.Outcome;
	}

	public void ShowInspectorWindow(WorkspaceViewModel workspace)
	{
		// Owned by this window, so it closes and minimises with it, and can still go to another screen.
		var window = new InspectorWindow { DataContext = workspace };
		window.Show(this);
	}

	public void Quit()
	{
		if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
		{
			// TryShutdown raises ShutdownRequested, which stops loafcore before the process ends.
			if (!desktop.TryShutdown())
			{
				desktop.Shutdown();
			}
		}
		else
		{
			Close();
		}
	}
}
