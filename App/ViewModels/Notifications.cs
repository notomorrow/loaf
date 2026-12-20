using CommunityToolkit.Mvvm.ComponentModel;

namespace Loaf.ViewModels;

/// <summary>A toast in the corner: what just happened, or why it didn't.</summary>
public sealed partial class ToastViewModel(string kind, string title, string message) : ViewModelBase
{
	/// <summary>success, error, warning or info.</summary>
	public string Kind { get; } = kind;
	public string Title { get; } = title;
	public string Message { get; } = message;
	public bool HasMessage => Message.Length > 0;

	public string Icon => Kind switch
	{
		"success" => "\uE73E",
		"error" => "\uE783",
		"warning" => "\uE7BA",
		_ => "\uE946",
	};

	[ObservableProperty]
	public partial bool IsLeaving { get; set; }
}

/// <summary>One line of the activity log, as the crumb command would print it.</summary>
public sealed class LogLineViewModel(DateTime time, string state, string path, string detail, string kind)
{
	public string Time { get; } = time.ToString("HH:mm:ss");
	public string State { get; } = state;
	public string Path { get; } = path;
	public string Detail { get; } = detail;

	/// <summary>The colour class: an action kind, error, or plain.</summary>
	public string Kind { get; } = kind;

	public static string KindOf(string state) => state switch
	{
		"edit" or "opened" or "checkout" or "updated" or "refreshed" or "integrate" => "edit",
		"add" or "added" or "created" or "submitted" or "resolved" or "login" or "locked" => "add",
		"delete" or "deleted" or "reverted" or "unlocked" or "logout" => "delete",
		"moveadd" or "movedelete" or "moved" => "move",
		"hijacked" or "blocked" or "skipped" or "needs-resolve" or "conflicts" => "hijacked",
		"missing" => "missing",
		"untracked" => "untracked",
		"refused" or "error" or "failed" => "resolve",
		_ => "",
	};
}
