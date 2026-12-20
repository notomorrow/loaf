using CommunityToolkit.Mvvm.ComponentModel;

namespace Loaf.ViewModels;

public abstract class ViewModelBase : ObservableObject;

/// <summary>What the main area shows: a workspace, a server, or the welcome page.</summary>
public abstract partial class PageViewModel : ViewModelBase
{
	protected PageViewModel(MainViewModel main) => Main = main;

	public MainViewModel Main { get; }

	/// <summary>Called when the page is shown, and when the window regains focus while it is.</summary>
	public virtual Task OnShownAsync(bool from_focus) => Task.CompletedTask;
}
