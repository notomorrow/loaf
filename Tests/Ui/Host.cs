using Loaf.Compare;
using Loaf.ViewModels;
using Loaf.Views;

namespace Loaf.Ui.Tests;

/// <summary>Loaf's window as the view models see it, with the compare windows it opens kept to look at.</summary>
public sealed class Host(MainWindow window) : IUiHost
{
	public CompareWindow? Diff { get; private set; }

	/// <summary>What was last given to a compare window, and to a merge window.</summary>
	public DiffRequest? Compared { get; private set; }
	public MergeRequest? Merging { get; private set; }

	public Func<CompareWindow, Task>? OnMerge { get; set; }

	public Task<string?> PickFolderAsync(string title) => Task.FromResult<string?>(null);
	public Task CopyAsync(string text) => Task.CompletedTask;
	public void Reveal(string path) { }
	public void ApplyTheme(bool dark) => window.ApplyTheme(dark);
	public void Quit() { }
	public void ShowInspectorWindow(WorkspaceViewModel workspace) { }

	public void ShowDiff(DiffRequest request)
	{
		Compared = request;
		Diff = Stage.Open(request);
	}

	public async Task<MergeOutcome> ShowMergeAsync(MergeRequest request)
	{
		Merging = request;
		var merge = Stage.Open(request);
		await OnMerge!(merge);
		return merge.Outcome;
	}
}
