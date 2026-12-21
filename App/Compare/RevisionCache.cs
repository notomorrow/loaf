namespace Loaf.Compare;

/// <summary>
/// Revisions read before, so going back to one doesn't ask the server again. A submitted revision never changes, so
/// nothing here goes out of date; the ones used longest ago go when there are too many bytes.
/// </summary>
public static class RevisionCache
{
	private const long kMaxBytes = 128L << 20;

	/// <summary>A larger one isn't kept, since it would push out many that are looked at more.</summary>
	private const long kMaxOne = kMaxBytes / 8;

	private static readonly Lock sLock = new();
	private static readonly Dictionary<string, LinkedListNode<(string Key, TextFile File)>> sFiles = [];
	private static readonly LinkedList<(string Key, TextFile File)> sByUse = [];
	private static long sBytes;

	private static string KeyOf(string root, string path, ulong change) => $"{root}|{path}@{change}".ToLowerInvariant();

	/// <summary>What a kept revision takes: its bytes, and its text at two a character.</summary>
	private static long SizeOf(TextFile file) => file.Bytes.LongLength + 2L * file.Text.Length;

	public static TextFile? Find(string root, string path, ulong change)
	{
		lock (sLock)
		{
			if (!sFiles.TryGetValue(KeyOf(root, path, change), out var node))
			{
				return null;
			}

			sByUse.Remove(node);
			sByUse.AddLast(node);
			return node.Value.File;
		}
	}

	public static void Keep(string root, string path, ulong change, TextFile file)
	{
		if (change == 0 || SizeOf(file) > kMaxOne)
		{
			return;
		}

		lock (sLock)
		{
			var key = KeyOf(root, path, change);

			if (sFiles.ContainsKey(key))
			{
				return;
			}

			sFiles[key] = sByUse.AddLast((key, file));
			sBytes += SizeOf(file);

			while (sBytes > kMaxBytes && sByUse.First is { } oldest)
			{
				sByUse.RemoveFirst();
				sFiles.Remove(oldest.Value.Key);
				sBytes -= SizeOf(oldest.Value.File);
			}
		}
	}
}
