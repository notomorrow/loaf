using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Loaf.Bridge;

/// <summary>One line the matching crumb command would print, <c>&lt;state&gt; &lt;path&gt; &lt;detail&gt;</c>.</summary>
public sealed record CoreLine(string State, string Path, string Detail);

/// <summary>A request loafcore failed, with the server's error code when the server sent one.</summary>
public sealed class CoreException(string op, string message, string code, IReadOnlyList<string> paths, IReadOnlyList<CoreLine> lines)
	: Exception(message)
{
	public string Op { get; } = op;
	public string Code { get; } = code;
	public IReadOnlyList<string> Paths { get; } = paths;
	public IReadOnlyList<CoreLine> Lines { get; } = lines;
	public bool IsFromServer => Code != "None";
}

/// <summary>
/// The front end's one door to Crumb: requests go to loafcore as JSON, run on the worker of their session, and come
/// back as events that a pump thread hands to the waiting task. Nothing here blocks the UI thread.
/// </summary>
public sealed unsafe class CrumbCore : IDisposable
{
	private sealed class Pending(TaskCompletionSource<JsonElement> completion, Action<JsonElement>? progress)
	{
		public TaskCompletionSource<JsonElement> Completion { get; } = completion;
		public Action<JsonElement>? Progress { get; } = progress;
		public CancellationTokenRegistration CancelRegistration { get; set; }
	}

	private static readonly SemaphoreSlim sWake = new(0, int.MaxValue);
	private readonly ConcurrentDictionary<ulong, Pending> mPending = new();
	private readonly Thread? mPump;
	private volatile bool mbStopping;
	private long mNextId;

	public static CrumbCore Instance { get; } = new();

	/// <summary>True when loafcore.dll loaded and started.</summary>
	public bool IsAvailable { get; }

	/// <summary>Why loafcore isn't available, for the welcome page.</summary>
	public string? UnavailableReason { get; }

	/// <summary>Raised on the pump thread for every finished request, with the lines its crumb command would print.</summary>
	public event Action<string, IReadOnlyList<CoreLine>, bool, string?>? Finished;

	/// <summary>Raised on the pump thread when a session's connection is seen to open or close.</summary>
	public event Action<string, bool, string>? ConnectionSeen;

	private CrumbCore()
	{
		try
		{
			IsAvailable = Native.LoafStart(&OnWake, 0) == 0;
		}
		catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
		{
			UnavailableReason = $"loafcore.dll could not be loaded: {exception.Message}";
			return;
		}

		mPump = new Thread(Pump) { IsBackground = true, Name = "LoafCore pump" };
		mPump.Start();
	}

	[UnmanagedCallersOnly]
	private static void OnWake(nint user) => sWake.Release();

	/// <summary>Sends op to the session and returns its data, or throws a <see cref="CoreException"/>.</summary>
	public Task<JsonElement> Call(string session, string op, object? args = null, Action<JsonElement>? progress = null, CancellationToken cancel = default)
	{
		if (!IsAvailable)
		{
			return Task.FromException<JsonElement>(new CoreException(op, UnavailableReason ?? "loafcore is not running", "None", [], []));
		}

		if (cancel.IsCancellationRequested)
		{
			return Task.FromCanceled<JsonElement>(cancel);
		}

		var id = (ulong)Interlocked.Increment(ref mNextId);
		var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
		var pending = new Pending(completion, progress);
		mPending[id] = pending;

		var request = new JsonObject
		{
			["id"] = id,
			["session"] = session,
			["op"] = op,
			["args"] = args is null ? new JsonObject() : JsonSerializer.SerializeToNode(args, args.GetType(), CoreJson.Options),
		};
		var bytes = Encoding.UTF8.GetBytes(request.ToJsonString());

		fixed (byte* pointer = bytes)
		{
			Native.LoafSend(pointer, (nuint)bytes.Length);
		}

		if (cancel.CanBeCanceled)
		{
			pending.CancelRegistration = cancel.Register(() =>
			{
				Native.LoafCancel(id);

				if (mPending.TryRemove(id, out var removed))
				{
					removed.Completion.TrySetCanceled(cancel);
				}
			});
		}

		return completion.Task;
	}

	/// <summary>Sends op and reads its data as T.</summary>
	public async Task<T> Call<T>(string session, string op, object? args = null, Action<JsonElement>? progress = null, CancellationToken cancel = default)
	{
		var data = await Call(session, op, args, progress, cancel).ConfigureAwait(false);
		return data.Deserialize<T>(CoreJson.Options)!;
	}

	private void Pump()
	{
		while (!mbStopping)
		{
			sWake.Wait(250);

			while (true)
			{
				var text = PollOne();

				if (text is null)
				{
					break;
				}

				Dispatch(text);
			}
		}
	}

	private static string? PollOne()
	{
		var pointer = Native.LoafPoll();

		if (pointer == null)
		{
			return null;
		}

		try
		{
			return Marshal.PtrToStringUTF8((nint)pointer);
		}
		finally
		{
			Native.LoafFree(pointer);
		}
	}

	private void Dispatch(string text)
	{
		using var document = JsonDocument.Parse(text);
		var root = document.RootElement;
		var id = root.TryGetProperty("id", out var idElement) ? idElement.GetUInt64() : 0;
		var op = root.TryGetProperty("op", out var opElement) ? opElement.GetString() ?? "" : "";

		if (root.TryGetProperty("progress", out var progress))
		{
			if (mPending.TryGetValue(id, out var waiting))
			{
				waiting.Progress?.Invoke(progress.Clone());
			}

			return;
		}

		if (!mPending.TryRemove(id, out var pending))
		{
			return;
		}

		pending.CancelRegistration.Dispose();

		var lines = ReadLines(root);
		var ok = root.TryGetProperty("ok", out var okElement) && okElement.GetBoolean();

		if (root.TryGetProperty("connected", out var connected) && root.TryGetProperty("session", out var session))
		{
			var user = root.TryGetProperty("user", out var userElement) ? userElement.GetString() ?? "" : "";
			ConnectionSeen?.Invoke(session.GetString() ?? "", connected.GetBoolean(), user);
		}

		var error = ok ? null : root.TryGetProperty("error", out var errorElement) ? errorElement.GetString() : null;
		Finished?.Invoke(op, lines, ok, error);

		if (ok)
		{
			pending.Completion.TrySetResult(root.GetProperty("data").Clone());
			return;
		}

		var paths = root.TryGetProperty("paths", out var pathsElement)
			? pathsElement.EnumerateArray().Select(path => path.GetString() ?? "").ToList()
			: [];
		pending.Completion.TrySetException(new CoreException(
			op,
			root.GetProperty("error").GetString() ?? "Unknown error",
			root.TryGetProperty("code", out var code) ? code.GetString() ?? "None" : "None",
			paths,
			lines));
	}

	private static List<CoreLine> ReadLines(JsonElement root)
	{
		if (!root.TryGetProperty("lines", out var lines) || lines.ValueKind != JsonValueKind.Array)
		{
			return [];
		}

		return lines.EnumerateArray()
			.Select(line => new CoreLine(
				line.GetProperty("state").GetString() ?? "",
				line.GetProperty("path").GetString() ?? "",
				line.GetProperty("detail").GetString() ?? ""))
			.ToList();
	}

	public void Dispose()
	{
		mbStopping = true;
		sWake.Release();

		if (IsAvailable)
		{
			Native.LoafStop();
		}

		foreach (var pending in mPending.Values)
		{
			pending.CancelRegistration.Dispose();
			pending.Completion.TrySetCanceled();
		}
	}
}

/// <summary>The JSON settings both directions use: camelCase names, as loafcore writes them.</summary>
public static class CoreJson
{
	public static JsonSerializerOptions Options { get; } = new()
	{
		PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
		PropertyNameCaseInsensitive = true,
		DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
	};
}

/// <summary>Session keys, as LoafCore.h names them.</summary>
public static class Sessions
{
	public const string App = "app";
	public static string Server(string address) => $"server:{address}";
	public static string Workspace(string root) => $"ws:{root}";

	/// <summary>Another session over a workspace, with its own worker and connection, for reading what shouldn't wait for
	/// the scans and syncs in the first one.</summary>
	public static string Lane(string root, string lane) => $"ws+{lane}:{root}";
}
