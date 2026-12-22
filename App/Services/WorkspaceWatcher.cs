using Loaf.Bridge;

namespace Loaf.Services;

/// <summary>What changed under a workspace.</summary>
/// <param name="State">.crumb/State.db or Workspace.cdf was written: some crumb command changed the have list, the
/// opened copy or the config, as checkout, sync, submit, revert, lock and the rest do.</param>
/// <param name="Files">a working file was written, made, removed, renamed or had its read-only flag flipped. Files that
/// .crumbignore ignores don't count, unless the workspace has them.</param>
public readonly record struct WorkspaceSignal(bool State, bool Files);

/// <summary>
/// Watches one workspace so Loaf hears about changes made outside it, such as a person or an agent running crumb in a
/// terminal, the moment they land. The state folder is always watched, which is cheap. The working tree is watched
/// once the workspace is open in Loaf. Nothing here polls.
/// A build or an editor writes thousands of ignored files, and every signal has the workspace scanned, so loafcore is
/// asked about the paths first. It asks in a lane of its own, which no scan holds up.
/// </summary>
public sealed class WorkspaceWatcher : IDisposable
{
	/// <summary>The least time between two questions, in which the paths that change are gathered into the next one.</summary>
	private static readonly TimeSpan sAskEvery = TimeSpan.FromMilliseconds(50);

	/// <summary>More paths than this at once are taken to matter without asking.</summary>
	private const int kMaxPaths = 2000;

	private readonly CrumbCore mCore;
	private readonly string mLane;
	private readonly HashSet<string> mPaths = new(StringComparer.OrdinalIgnoreCase);
	private bool mbAsking;
	private volatile bool mbDisposed;
	private readonly string mRoot;
	private readonly Action<WorkspaceSignal> mOnSignal;
	private readonly FileSystemWatcher? mState;
	private FileSystemWatcher? mTree;

	public WorkspaceWatcher(CrumbCore core, string root, Action<WorkspaceSignal> on_signal)
	{
		mCore = core;
		mLane = Sessions.Lane(root, "watch");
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
		lock (mPaths)
		{
			Gather(e.Name ?? "");

			// A file moved out of an ignored folder, or into one, matters for its other name.
			if (e is RenamedEventArgs renamed)
			{
				Gather(renamed.OldName ?? "");
			}

			if (mbAsking || mPaths.Count == 0)
			{
				return;
			}

			mbAsking = true;
		}

		_ = AskAsync();
	}

	private void Gather(string relative)
	{
		// .crumb/ is the state watcher's: its cache and temp files are crumb's own business.
		var is_state = relative.StartsWith(".crumb", StringComparison.OrdinalIgnoreCase)
			&& (relative.Length == 6 || relative[6] is '\\' or '/');

		if (!is_state && mPaths.Count <= kMaxPaths)
		{
			mPaths.Add(relative.Replace('\\', '/'));
		}
	}

	/// <summary>Signals for the gathered paths when they matter, until no more have changed.</summary>
	private async Task AskAsync()
	{
		while (true)
		{
			string[] paths;

			lock (mPaths)
			{
				if (mbDisposed || mPaths.Count == 0)
				{
					mbAsking = false;
					return;
				}

				paths = [.. mPaths];
				mPaths.Clear();
			}

			if (await MatterAsync(paths).ConfigureAwait(false) && !mbDisposed)
			{
				mOnSignal(new WorkspaceSignal(false, true));
			}

			await Task.Delay(sAskEvery).ConfigureAwait(false);
		}
	}

	private async Task<bool> MatterAsync(string[] paths)
	{
		if (paths.Length > kMaxPaths)
		{
			return true;
		}

		try
		{
			var answer = await mCore.Call(mLane, "ws.touched", new { paths }).ConfigureAwait(false);
			return answer.GetProperty("touched").GetBoolean();
		}
		catch (Exception exception) when (exception is CoreException or OperationCanceledException)
		{
			// Without an answer a refresh too many is better than one too few.
			return true;
		}
	}

	public void Dispose()
	{
		mbDisposed = true;
		mState?.Dispose();
		mTree?.Dispose();
	}
}
