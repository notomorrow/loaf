using Avalonia.Controls;
using Avalonia.Input;

namespace Loaf.Compare;

/// <summary>What a compare window shows: a diff or a merge.</summary>
public interface IComparePanel
{
	Control View { get; }

	string Title { get; }

	event Action? TitleChanged;

	event Action? CloseRequested;

	/// <summary>Called once the window is up and its text laid out.</summary>
	void OnShown();

	bool HandleKey(KeyEventArgs e);

	/// <summary>Whether the window may close now. When not, the panel asks, and calls close if the answer allows it.</summary>
	bool CanClose(Action close);
}
