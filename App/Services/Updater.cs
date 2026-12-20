using System.Reflection;
using Velopack;
using Velopack.Sources;

namespace Loaf.Services;

/// <summary>
/// Keeps an installed Loaf up to date from its release feed. A copy run from a build folder isn't installed, so it
/// never looks for updates.
/// </summary>
/// <remarks>
/// The feed is the repository the build was made for (LoafUpdateFeed in Loaf.csproj), or LOAF_UPDATE_FEED when set: a
/// GitHub repository, a URL or a folder that vpk pack wrote to. A private repository's releases need a token with read
/// access in LOAF_UPDATE_TOKEN.
/// </remarks>
public sealed class Updater
{
	private readonly UpdateManager? mManager;
	private VelopackAsset? mDownloaded;

	public Updater()
	{
		Feed = Environment.GetEnvironmentVariable("LOAF_UPDATE_FEED") is { Length: > 0 } custom ? custom : BuiltInFeed();

		if (Feed.Length == 0)
		{
			return;
		}

		try
		{
			var manager = Feed.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase)
				? new UpdateManager(new GithubSource(Feed, Environment.GetEnvironmentVariable("LOAF_UPDATE_TOKEN") ?? "", false))
				: new UpdateManager(Feed);

			if (manager.IsInstalled)
			{
				mManager = manager;
				mDownloaded = manager.UpdatePendingRestart;
			}
		}
		catch (Exception)
		{
			// A feed that can't be read leaves Loaf as it is.
		}
	}

	/// <summary>Where updates come from.</summary>
	public string Feed { get; }

	/// <summary>Loaf was installed by its setup, so it can update itself.</summary>
	public bool IsInstalled => mManager is not null;

	/// <summary>This copy's version; a build folder's copy says so.</summary>
	public string Version => mManager?.CurrentVersion?.ToString()
		?? (typeof(Updater).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0") + " (dev)";

	/// <summary>The version downloaded and waiting for a restart, or null.</summary>
	public string? ReadyVersion => mDownloaded?.Version.ToString();

	/// <summary>Looks for a newer release and downloads it. Returns its version, or null when Loaf is up to date.</summary>
	public async Task<string?> DownloadNewerAsync(CancellationToken cancel = default)
	{
		if (mManager is null)
		{
			return null;
		}

		if (mDownloaded is not null)
		{
			return ReadyVersion;
		}

		var update = await mManager.CheckForUpdatesAsync().ConfigureAwait(false);

		if (update is null)
		{
			return null;
		}

		await mManager.DownloadUpdatesAsync(update, null, cancel).ConfigureAwait(false);
		mDownloaded = update.TargetFullRelease;
		return ReadyVersion;
	}

	/// <summary>
	/// Starts the updater, which waits up to a minute for Loaf to exit, puts the downloaded version in place and opens
	/// it again. The caller closes Loaf next. Returns false when nothing is downloaded.
	/// </summary>
	public bool ApplyAfterExit()
	{
		if (mManager is null || mDownloaded is null)
		{
			return false;
		}

		mManager.WaitExitThenApplyUpdates(mDownloaded, silent: false, restart: true);
		return true;
	}

	private static string BuiltInFeed() =>
		typeof(Updater).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
			.FirstOrDefault(attribute => attribute.Key == "LoafUpdateFeed")?.Value ?? "";
}
