namespace Loaf.Services;

/// <summary>What changed under a workspace.</summary>
/// <param name="State">.crumb/State.db or Workspace.cdf was written: some crumb command changed the have list, the
/// opened copy or the config, as checkout, sync, submit, revert, lock and the rest do.</param>
/// <param name="Files">a working file was written, made, removed, renamed or had its read-only flag flipped.</param>
public readonly record struct WorkspaceSignal(bool State, bool Files);

/// <summary>
/// Watches one workspace so Loaf hears about changes made outside it, such as a person or an agent running crumb in a
/// terminal, the moment they land. The state folder is always watched, which is cheap. The working tree is watched
/// once the workspace is open in Loaf. Nothing here polls.
/// </summary>
public sealed class WorkspaceWatcher : IDisposable
{
	private readonly string mRoot;
	private readonly Action<WorkspaceSignal> mOnSignal;
	private readonly FileSystemWatcher? mState;
	private FileSystemWatcher? mTree;

	public WorkspaceWatcher(string root, Action<WorkspaceSignal> on_signal)
	{
		mRoot = Path.GetFullPath(root.Replace('/', Path.DirectorySeparatorChar));
		mOnSignal = on_signal;
		var state_folder = Path.Combine(mRoot, ".crumb");

		if (!Directory.Exists(state_folder))
		{
			return;
		}

		mState = new FileSystemWatcher(state_folder)
		{
			IncludeSubdirectories = false,
			NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
			InternalBufferSize = 16 * 1024,
		};
		mState.Changed += OnStateEvent;
		mState.Created += OnStateEvent;
		mState.Deleted += OnStateEvent;
		mState.Renamed += OnStateEvent;
		mState.Error += (_, _) => mOnSignal(new WorkspaceSignal(true, false));
		mState.EnableRaisingEvents = true;
	}

	/// <summary>Starts watching the working tree too.</summary>
	public void WatchTree()
	{
		if (mTree is not null || !Directory.Exists(mRoot))
		{
			return;
		}

		mTree = new FileSystemWatcher(mRoot)
		{
			IncludeSubdirectories = true,
			NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.Attributes,
			InternalBufferSize = 64 * 1024,
		};
		mTree.Changed += OnTreeEvent;
		mTree.Created += OnTreeEvent;
		mTree.Deleted += OnTreeEvent;
		mTree.Renamed += OnTreeEvent;

		// An overflow means too much changed to list, which is still a change.
		mTree.Error += (_, _) => mOnSignal(new WorkspaceSignal(false, true));
		mTree.EnableRaisingEvents = true;
	}

	private static bool IsStateFile(string name) =>
		name.StartsWith("State.db", StringComparison.OrdinalIgnoreCase) || name.Equals("Workspace.cdf", StringComparison.OrdinalIgnoreCase);

	private void OnStateEvent(object sender, FileSystemEventArgs e)
	{
		if (IsStateFile(e.Name ?? ""))
		{
			mOnSignal(new WorkspaceSignal(true, false));
		}
	}

	private void OnTreeEvent(object sender, FileSystemEventArgs e)
	{
		var relative = e.Name ?? "";

		// .crumb/ is the state watcher's: its cache and temp files are crumb's own business.
		if (relative.StartsWith(".crumb", StringComparison.OrdinalIgnoreCase)
			&& (relative.Length == 6 || relative[6] is '\\' or '/'))
		{
			return;
		}

		mOnSignal(new WorkspaceSignal(false, true));
	}

	public void Dispose()
	{
		mState?.Dispose();
		mTree?.Dispose();
	}
}
