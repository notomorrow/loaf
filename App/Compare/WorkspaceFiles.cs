using Loaf.Bridge;
using Loaf.Diff;
using Loaf.Services;

namespace Loaf.Compare;

/// <summary>A file of a workspace that needs resolve, copied out of Crumb to be merged.</summary>
/// <param name="Folder">Where the three versions are, as base, theirs and yours.</param>
/// <param name="Path">The opened file's path in the stream.</param>
/// <param name="Shelf">The shelf theirs is from, or empty when it is the revision Theirs.</param>
public sealed record MergeCopy(string Folder, string Path, string LocalPath, ulong Base, ulong Theirs, string Shelf = "");

/// <summary>
/// The versions of a workspace's files to compare or merge, and the way a finished merge goes back to Crumb.
///
/// Crumb resolves a file with a merge tool by running the tool and waiting for it, which would hold up everything else
/// in the workspace for as long as someone takes to merge. So Loaf runs that twice, with itself as a tool that ends at
/// once: first one that copies the versions out and says it failed, so nothing is recorded, and after the merge one
/// that hands the result in, once it has checked that nothing it was made from has changed.
/// </summary>
public sealed class WorkspaceFiles(CrumbCore core, string root)
{
	/// <summary>Loaf's own first arguments when Crumb runs it as those tools.</summary>
	public const string kCopyOut = "__copy-out";
	public const string kHandIn = "__hand-in";

	private const int kChanged = 3;

	private readonly string mSession = Sessions.Workspace(root);
	private readonly string mReading = Sessions.Lane(root, "files");

	public string Root => root;

	/// <summary>The root of the workspace a file is in, or null.</summary>
	public static string? FindRoot(string file)
	{
		for (var folder = Path.GetDirectoryName(Path.GetFullPath(file)); folder is not null; folder = Path.GetDirectoryName(folder))
		{
			if (File.Exists(Path.Combine(folder, ".crumb", "Workspace.cdf")))
			{
				return folder.Replace('\\', '/');
			}
		}

		return null;
	}

	/// <summary>A local file's path in the stream.</summary>
	public string ToStreamPath(string file) => Path.GetRelativePath(root, Path.GetFullPath(file)).Replace('\\', '/');

	private string ToLocalPath(string path) => Path.GetFullPath(Path.Combine(root, path));

	/// <summary>A revision to read: the one in effect at a change, with 0 the one the workspace has, or the copy on a
	/// shelf.</summary>
	private readonly record struct Wanted(string Path, ulong Change, string? Shelf = null);

	/// <summary>Reads revisions. The ones that weren't read before come from the server together. A shelf's copy is always
	/// read, since shelving again replaces it.</summary>
	private async Task<TextFile[]> ReadAsync(CancellationToken cancel, params Wanted[] wanted)
	{
		var files = Array.ConvertAll(wanted, one => one.Change > 0 && one.Shelf is null ? RevisionCache.Find(root, one.Path, one.Change) : null);
		var missing = Enumerable.Range(0, wanted.Length).Where(index => files[index] is null).ToArray();

		if (missing.Length == 0)
		{
			return files!;
		}

		var to = Path.Combine(Path.GetTempPath(), $"loaf-{Guid.NewGuid():N}");
		var saved = new List<string>();

		try
		{
			var reply = await core.Call<RevisionsDto>(mReading, "ws.read",
				new { revisions = missing.Select(index => new { path = wanted[index].Path, change = wanted[index].Change, shelf = wanted[index].Shelf }), to }, cancel: cancel);
			var revisions = reply.Revisions ?? [];
			saved.AddRange(revisions.Select(revision => revision.Saved).Where(file => file.Length > 0));

			await Task.Run(() =>
			{
				foreach (var (index, revision) in missing.Zip(revisions))
				{
					var (path, change, shelf) = wanted[index];

					if (revision.Gone)
					{
						throw new CoreException("ws.read", $"The server has no content of {path} at @{change}: it was deleted, or only its newest revisions are kept.", "NotFound", [path], []);
					}

					files[index] = TextFile.FromBytes(path, revision.Bytes ?? File.ReadAllBytes(revision.Saved));

					if (shelf is null)
					{
						RevisionCache.Keep(root, path, change, files[index]!);
					}
				}
			}, CancellationToken.None);
			return files!;
		}
		finally
		{
			saved.ForEach(File.Delete);
		}
	}

	private static TextFile Nothing(string path) => TextFile.FromBytes(path, []);

	/// <summary>A local file against the revision it is opened from, or the one the workspace has.</summary>
	public async Task<DiffRequest> CompareLocalAsync(string file)
	{
		var path = ToStreamPath(file);
		var status = await core.Call<StatusDto>(mSession, "ws.status", new { local = true });
		return await CompareLocalAsync(status.Files?.FirstOrDefault(entry => string.Equals(entry.Path, path, StringComparison.OrdinalIgnoreCase))
			?? new FileStatusDto(path, "unchanged", Have: new HaveDto()));
	}

	public async Task<DiffRequest> CompareLocalAsync(FileStatusDto file, CancellationToken cancel = default)
	{
		var opened = file.Opened;
		var local = ToLocalPath(opened is { MoveTarget.Length: > 0 } ? opened.MoveTarget : file.Path);
		var from = opened is { MoveSource.Length: > 0 } ? opened.MoveSource : file.MoveSource.Length > 0 ? file.MoveSource : file.Path;
		var is_new = opened is null ? file.Have is null && file.MoveSource.Length == 0 : opened.Base == 0;
		var left = is_new ? Nothing(from) : (await ReadAsync(cancel, new Wanted(from, opened?.Base ?? (from == file.Path ? file.Have?.Change ?? 0 : 0))))[0];
		var exists = File.Exists(local);
		var right = exists ? await Task.Run(() => TextFile.Read(local)) : Nothing(local);
		var have = opened?.Base ?? file.Have?.Change ?? 0;
		return new DiffRequest(
			file.Path,
			is_new ? "Not in the depot yet" : have > 0 ? $"{from}@{have}" : $"{from}, the revision you have",
			left,
			exists ? $"{file.Path} on this machine" : "Gone from this machine",
			right,
			right.IsWritable && !right.IsBinary);
	}

	/// <summary>A file as a submitted change left it against how it was before (following MoveSource for renames).</summary>
	public async Task<DiffRequest> CompareRevisionAsync(FileRecordDto file, CancellationToken cancel = default)
	{
		var has_move_source = file.Action == "moveadd" && file.MoveSource.Length > 0 && file.Change > 1;
		var is_new = (!has_move_source && file.Action is "add" or "branch" or "moveadd") || file.Change <= 1;
		var is_gone = file.Action is "delete" or "movedelete";
		var old_path = has_move_source ? file.MoveSource : file.Path;
		var (old, now) = (new Wanted(old_path, file.Change - 1), new Wanted(file.Path, file.Change));
		Wanted[] wanted = (is_new, is_gone) switch
		{
			(true, true) => [],
			(true, false) => [now],
			(false, true) => [old],
			_ => [old, now],
		};
		var read = wanted.Length == 0 ? [] : await ReadAsync(cancel, wanted);
		return new DiffRequest(
			file.Path,
			is_new ? "Not there before" : $"{old_path} before @{file.Change}",
			is_new ? Nothing(old_path) : read[0],
			is_gone ? $"Deleted in @{file.Change}" : $"{file.Path}@{file.Change}",
			is_gone ? Nothing(file.Path) : read[^1],
			false);
	}

	/// <summary>Compares any two submitted revisions (older on the left, newer on the right).</summary>
	public async Task<DiffRequest> CompareTwoRevisionsAsync(string olderPath, ulong olderChange, string newerPath, ulong newerChange, CancellationToken cancel = default)
	{
		var read = await ReadAsync(cancel, new Wanted(olderPath, olderChange), new Wanted(newerPath, newerChange));
		return new DiffRequest(
			newerPath,
			$"{olderPath}@{olderChange}",
			read[0],
			$"{newerPath}@{newerChange}",
			read[1],
			false);
	}

	/// <summary>Compares a submitted depot revision against the current local file in the workspace.</summary>
	public async Task<DiffRequest> CompareRevisionWithWorkspaceAsync(FileRecordDto file, CancellationToken cancel = default)
	{
		var is_gone = file.Action is "delete" or "movedelete";
		var left = is_gone ? Nothing(file.Path) : (await ReadAsync(cancel, new Wanted(file.Path, file.Change)))[0];
		var local = ToLocalPath(file.Path);
		var exists = File.Exists(local);
		var right = exists ? await Task.Run(() => TextFile.Read(local)) : Nothing(local);
		return new DiffRequest(
			file.Path,
			is_gone ? $"Deleted in @{file.Change}" : $"{file.Path}@{file.Change}",
			left,
			exists ? $"{file.Path} on this machine" : "Gone from this machine",
			right,
			right.IsWritable && !right.IsBinary);
	}

	/// <summary>Compares a shelved file against the current local file in the workspace.</summary>
	public async Task<DiffRequest> CompareShelvedWithWorkspaceAsync(string shelf, ShelvedFileDto file, CancellationToken cancel = default)
	{
		var is_gone = file.Action is "delete" or "movedelete";
		var left = is_gone ? Nothing(file.Path) : (await ReadAsync(cancel, new Wanted(file.Path, 0, shelf)))[0];
		var local = ToLocalPath(file.Path);
		var exists = File.Exists(local);
		var right = exists ? await Task.Run(() => TextFile.Read(local)) : Nothing(local);
		return new DiffRequest(
			file.Path,
			is_gone ? $"Deleted on shelf {shelf}" : $"{file.Path} on shelf {shelf}",
			left,
			exists ? $"{file.Path} on this machine" : "Gone from this machine",
			right,
			right.IsWritable && !right.IsBinary);
	}

	/// <summary>A file as it is on a shelf against the revision it was opened from.</summary>
	/// <param name="from">That revision's change, a move's being its source's, or 0 for a new file.</param>
	public async Task<DiffRequest> CompareShelvedAsync(string shelf, ShelvedFileDto file, ulong from, CancellationToken cancel = default)
	{
		var source = file.MoveSource.Length > 0 ? file.MoveSource : file.Path;
		var is_new = file.Action == "add" || from == 0;
		var is_gone = file.Action is "delete" or "movedelete";
		var (old, now) = (new Wanted(source, from), new Wanted(file.Path, 0, shelf));
		Wanted[] wanted = (is_new, is_gone) switch
		{
			(true, true) => [],
			(true, false) => [now],
			(false, true) => [old],
			_ => [old, now],
		};
		var read = wanted.Length == 0 ? [] : await ReadAsync(cancel, wanted);
		return new DiffRequest(
			file.Path,
			is_new ? "Not in the depot yet" : $"{source}@{from}",
			is_new ? Nothing(source) : read[0],
			is_gone ? $"Deleted on shelf {shelf}" : $"{file.Path} on shelf {shelf}",
			is_gone ? Nothing(file.Path) : read[^1],
			false);
	}

	/// <summary>A tool command for Crumb: Loaf itself with a hidden argument and a folder.</summary>
	private static string ToolCommand(string verb, string folder)
	{
		var exe = Environment.GetEnvironmentVariable("LOAF_EXE") is { Length: > 0 } named ? named : Environment.ProcessPath;
		return $"\"{exe}\" {verb} \"{folder}\" {{Base}} {{Theirs}} {{Yours}} {{Out}}";
	}

	/// <summary>Copies the three versions of a file that needs resolve out of Crumb.</summary>
	/// <returns>The copy, or null and why there is nothing to merge.</returns>
	public async Task<(MergeCopy? Copy, string Problem)> CopyOutAsync(string path)
	{
		var folder = Directory.CreateTempSubdirectory("loaf-merge-").FullName;
		ResolveDto result;

		try
		{
			result = await core.Call<ResolveDto>(mSession, "ws.resolve", new { paths = new[] { path }, mode = "tool", mergeTool = ToolCommand(kCopyOut, folder) });
		}
		catch
		{
			Directory.Delete(folder, true);
			throw;
		}

		if (result.Files?.FirstOrDefault() is not { } file)
		{
			Directory.Delete(folder, true);
			return (null, $"{path} doesn't need resolve.");
		}

		if (!File.Exists(Path.Combine(folder, "yours")))
		{
			Directory.Delete(folder, true);
			return (null, file.Detail.Length > 0 ? file.Detail : $"Crumb couldn't hand {path} over to merge ({file.Outcome}).");
		}

		return (new MergeCopy(folder, file.Path, file.LocalPath.Length > 0 ? file.LocalPath : file.Path, file.Base, file.Theirs, file.Shelf), "");
	}

	/// <summary>The merge to show for a copy. Saving it resolves the file with Crumb.</summary>
	public async Task<MergeRequest> ToMergeAsync(MergeCopy copy)
	{
		var name = Fmt.FileName(copy.LocalPath);

		Task<TextFile> Read(string version) => Task.Run(() => TextFile.Read(Path.Combine(copy.Folder, version)));

		return new MergeRequest(
			copy.LocalPath,
			await Read("base"),
			await Read("yours"),
			await Read("theirs"),
			new MergeLabels(copy.Base > 0 ? $"{name}@{copy.Base}" : "no common version", "your open file", copy.Shelf.Length > 0 ? $"{name} on shelf {copy.Shelf}" : $"{name}@{copy.Theirs}"),
			bytes => HandInAsync(copy, bytes),
			"Saved with markers, the file still counts as resolved in Crumb, so fix them before you submit.");
	}

	/// <summary>Gives Crumb a merged file, which writes it to the workspace and records it. Returns what went wrong.</summary>
	private async Task<string?> HandInAsync(MergeCopy copy, byte[] bytes)
	{
		try
		{
			await File.WriteAllBytesAsync(Path.Combine(copy.Folder, "result"), bytes);
			var result = await core.Call<ResolveDto>(mSession, "ws.resolve", new { paths = new[] { copy.Path }, mode = "tool", mergeTool = ToolCommand(kHandIn, copy.Folder) });
			var file = result.Files?.FirstOrDefault();

			if (file is null)
			{
				return $"{copy.Path} was resolved somewhere else while you were merging, so this merge wasn't saved.";
			}

			return file.Outcome == "resolved" ? null : $"Crumb didn't take the merge: {file.Detail}";
		}
		catch (CoreException exception)
		{
			return $"Crumb didn't take the merge: {exception.Message}";
		}
	}

	/// <summary>Drops a copy's files once its window has closed.</summary>
	public static void Discard(MergeCopy copy)
	{
		try
		{
			Directory.Delete(copy.Folder, true);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
		{
			// Left for the system to clear with the other temporary files.
		}
	}

	/// <summary>Runs Loaf as one of the two tools above, when that is what its arguments say.</summary>
	/// <returns>The exit code, or null when they say something else.</returns>
	public static int? RunAsTool(string[] args)
	{
		if (args.Length != 6 || args[0] is not (kCopyOut or kHandIn))
		{
			return null;
		}

		var folder = args[1];
		(string Name, string File)[] versions = [("base", args[2]), ("theirs", args[3]), ("yours", args[4])];

		try
		{
			if (args[0] == kCopyOut)
			{
				foreach (var (name, file) in versions)
				{
					File.WriteAllBytes(Path.Combine(folder, name), File.ReadAllBytes(file));
				}

				// Not a merge yet, so Crumb must record nothing.
				return 1;
			}

			foreach (var (name, file) in versions)
			{
				if (!File.ReadAllBytes(file).AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(folder, name))))
				{
					Console.WriteLine(name == "yours" ? "the file changed on disk while it was being merged" : "the workspace synced while the file was being merged");
					return kChanged;
				}
			}

			File.Copy(Path.Combine(folder, "result"), args[5], overwrite: true);
			return 0;
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
		{
			Console.WriteLine(exception.Message);
			return 2;
		}
	}
}
