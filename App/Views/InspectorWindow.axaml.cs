using System.ComponentModel;
using Avalonia.Controls;
using Loaf.ViewModels;

namespace Loaf.Views;

/// <summary>The right-hand panel in a window of its own, to put on another screen. Docking it closes the window;
/// closing the window closes the panel.</summary>
public sealed partial class InspectorWindow : Window
{
	private WorkspaceViewModel? mModel;

	public InspectorWindow() => InitializeComponent();

	protected override void OnDataContextChanged(EventArgs e)
	{
		base.OnDataContextChanged(e);

		if (mModel is not null)
		{
			mModel.PropertyChanged -= OnModelChanged;
		}

		mModel = DataContext as WorkspaceViewModel;

		if (mModel is not null)
		{
			mModel.PropertyChanged += OnModelChanged;
		}
	}

	private void OnModelChanged(object? sender, PropertyChangedEventArgs e)
	{
		if (e.PropertyName == nameof(WorkspaceViewModel.IsInspectorPoppedOut) && mModel is { IsInspectorPoppedOut: false })
		{
			Close();
		}
	}

	protected override void OnClosed(EventArgs e)
	{
		if (mModel is not null)
		{
			mModel.PropertyChanged -= OnModelChanged;

			if (mModel.IsInspectorPoppedOut)
			{
				mModel.IsInspectorPoppedOut = false;
				mModel.CloseInspectorCommand.Execute(null);
			}
		}

		base.OnClosed(e);
	}
}
