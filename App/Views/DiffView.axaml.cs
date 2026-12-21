using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Loaf.Compare;
using Loaf.ViewModels;

namespace Loaf.Views;

public sealed partial class DiffView : UserControl
{
	private DiffViewModel? mModel;

	public DiffView()
	{
		InitializeComponent();
		AddHandler(KeyDownEvent, OnKey, RoutingStrategies.Tunnel);
	}

	protected override void OnDataContextChanged(EventArgs e)
	{
		base.OnDataContextChanged(e);

		if (mModel is not null)
		{
			mModel.PropertyChanged -= OnModelChanged;
		}

		mModel = DataContext as DiffViewModel;

		if (mModel is not null)
		{
			mModel.PropertyChanged += OnModelChanged;
		}

		ShowContent();
	}

	private void OnModelChanged(object? sender, PropertyChangedEventArgs e)
	{
		if (e.PropertyName == nameof(DiffViewModel.Content))
		{
			ShowContent();
		}
	}

	private void ShowContent()
	{
		if (mModel?.Content is not { } content)
		{
			Body.Content = null;
			return;
		}

		// The same file with a new right side, as when it's edited elsewhere, changes in place.
		if (Body.Content is DiffPanel shown && shown.TryUpdate(content))
		{
			return;
		}

		var panel = new DiffPanel(content, CompareSettings.Load(), is_docked: true);
		Body.Content = panel;
		Dispatcher.UIThread.Post(panel.RevealCurrent, DispatcherPriority.Background);
	}

	/// <summary>The compare window's keys work here too, but Esc still closes the panel.</summary>
	private void OnKey(object? sender, KeyEventArgs e)
	{
		if (e.Key != Key.Escape && Body.Content is DiffPanel panel && panel.HandleKey(e))
		{
			e.Handled = true;
		}
	}
}
