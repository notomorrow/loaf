using Avalonia.Controls;
using Avalonia.Input;
using Loaf.ViewModels;

namespace Loaf.Views;

public sealed partial class StacksView : UserControl
{
	private readonly ListAndDetail mLayout;

	public StacksView()
	{
		InitializeComponent();
		mLayout = new ListAndDetail(Layout, Divider, Detail);
		mLayout.Fit(double.PositiveInfinity);
	}

	protected override void OnSizeChanged(SizeChangedEventArgs e)
	{
		base.OnSizeChanged(e);
		mLayout.Fit(e.NewSize.Width);
	}

	private void OnPancakesDoubleTapped(object? sender, TappedEventArgs e)
	{
		if (DataContext is StacksViewModel model && (e.Source as Control)?.DataContext is PancakeItem pancake)
		{
			model.InstallVersionCommand.Execute(pancake);
		}
	}
}
