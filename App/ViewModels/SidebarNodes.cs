using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Loaf.ViewModels;

/// <summary>A server in the sidebar, with the workspaces on this machine that belong to it.</summary>
public sealed partial class ServerNode(string address) : ViewModelBase
{
	public string Address { get; } = address;

	/// <summary>crumb login stored a token for it.</summary>
	[ObservableProperty]
	public partial bool HasToken { get; set; }

	[ObservableProperty]
	public partial bool IsConnected { get; set; }

	[ObservableProperty]
	public partial string User { get; set; } = "";

	[ObservableProperty]
	public partial bool IsSelectedNode { get; set; }

	public ObservableCollection<WorkspaceNode> Workspaces { get; } = [];

	public string Key => Bridge.Sessions.Server(Address);
}

/// <summary>A workspace root Loaf knows, valid or not.</summary>
public sealed partial class WorkspaceNode(string root) : ViewModelBase
{
	public string Root { get; } = root;

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(DisplayName))]
	public partial string Name { get; set; } = "";

	[ObservableProperty]
	public partial string Stream { get; set; } = "";

	[ObservableProperty]
	public partial string Server { get; set; } = "";

	/// <summary>Why the root no longer holds a workspace, shown greyed with a Remove action.</summary>
	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(IsValid))]
	public partial string Problem { get; set; } = "";

	/// <summary>How many files are opened, for the sidebar badge.</summary>
	[ObservableProperty]
	public partial int OpenedCount { get; set; }

	[ObservableProperty]
	public partial bool IsSelectedNode { get; set; }

	public bool IsValid => Problem.Length == 0;

	public string Key => Bridge.Sessions.Workspace(Root);

	public string DisplayName => Name.Length > 0 ? Name : Services.Fmt.FileName(Root.Replace('\\', '/'));
}
