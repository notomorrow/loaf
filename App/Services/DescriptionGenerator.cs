using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Loaf.Bridge;

namespace Loaf.Services;

/// <summary>The result of generating a changelist description.</summary>
public sealed record GeneratedDescription(string Text, string Backend);

/// <summary>Raised when a changelist description couldn't be generated.</summary>
public sealed class DescriptionGenerationException(string message, bool needsSetup = false) : Exception(message)
{
	/// <summary>True when no API key or agy CLI is configured, so the UI can open AI settings.</summary>
	public bool NeedsSetup { get; } = needsSetup;
}

/// <summary>
/// Builds a prompt from a pending change's files and diffs, then calls either the Google AI API (Gemini REST) or
/// the Antigravity CLI (<c>agy -p</c>). No extra NuGet packages are needed.
/// </summary>
public static class DescriptionGenerator
{
	public const string DefaultModel = "gemini-flash-latest";
	private const int kMaxFileDiffChars = 4500;
	private const int kMaxAddedFileChars = 3000;
	private const int kMaxTotalPromptChars = 24000;

	private enum ThinkingStrategy
	{
		MinimalLevel,
		LowLevel,
		ZeroBudget,
		LowBudget,
		None,
	}

	private static readonly ConcurrentDictionary<string, ThinkingStrategy> sThinkingStrategies = new(StringComparer.OrdinalIgnoreCase);

	private const string kSystemInstruction = """
		You write concise, accurate changelist descriptions for a version control client.
		Output ONLY the plain text changelist description—no markdown fences, no surrounding quotes, no preamble, no explanations.
		Format:
		- First line: a short summary in imperative or past-tense style (match the recent descriptions if provided), at most 72 characters, no trailing period.
		- For small or single-purpose changes, a single line is enough.
		- For larger or multi-file changes, add a blank line followed by 1 to 4 concise lines explaining the key changes and why they matter.
		Never invent ticket numbers, benchmarks, or details not supported by the provided diff.
		""";

	private const string kAgyPrompt =
		"Based only on the changelist context piped on stdin, write a concise changelist description. " +
		"Do not run tools or inspect files. Output ONLY the plain text description: first line is a short summary " +
		"(<=72 chars, no trailing period), optionally followed by a blank line and 1-4 concise detail lines. " +
		"No markdown fences, quotes, or preamble.";

	private static readonly HttpClient sHttp = new() { Timeout = TimeSpan.FromSeconds(45) };

	/// <summary>Resolves which backend to use given the current settings and API key.</summary>
	public static string? ResolveBackend(LoafSettings settings, string? apiKey, out string? agyExecutable)
	{
		agyExecutable = FindAgy(settings.AgyPath);
		var provider = (settings.AiProvider ?? "auto").Trim().ToLowerInvariant();

		return provider switch
		{
			"gemini" => string.IsNullOrWhiteSpace(apiKey) ? null : "gemini",
			"agy" => agyExecutable is null ? null : "agy",
			_ => !string.IsNullOrWhiteSpace(apiKey) ? "gemini"
				: agyExecutable is not null ? "agy"
				: null,
		};
	}

	/// <summary>Locates the Antigravity CLI executable from an explicit path or PATH.</summary>
	public static string? FindAgy(string? customPath)
	{
		if (!string.IsNullOrWhiteSpace(customPath))
		{
			var expanded = Environment.ExpandEnvironmentVariables(customPath.Trim().Trim('"'));
			return File.Exists(expanded) ? expanded : null;
		}

		var pathEnv = Environment.GetEnvironmentVariable("PATH");

		if (string.IsNullOrWhiteSpace(pathEnv))
		{
			return null;
		}

		var names = OperatingSystem.IsWindows()
			? new[] { "agy.exe", "agy.cmd", "agy.bat", "agy" }
			: new[] { "agy" };

		foreach (var directory in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
		{
			foreach (var name in names)
			{
				try
				{
					var candidate = Path.Combine(directory, name);

					if (File.Exists(candidate))
					{
						return candidate;
					}
				}
				catch (ArgumentException)
				{
					// Ignore malformed PATH entries.
				}
			}
		}

		return null;
	}

	/// <summary>Builds the text context describing the files and diffs in a pending change.</summary>
	public static async Task<string> BuildContextAsync(
		string workspaceRoot,
		string stream,
		IReadOnlyList<FileStatusDto> files,
		IReadOnlyList<string> recentSummaries,
		Func<string, CancellationToken, Task<DiffDto?>> fetchDiff,
		CancellationToken cancel)
	{
		var text = new StringBuilder();
		text.AppendLine($"Stream: {stream}");
		text.AppendLine($"Files ({files.Count}):");

		foreach (var file in files)
		{
			var opened = file.Opened!;
			var action = Fmt.ActionLabel(opened.Action);
			var details = new List<string>();

			if (opened.MoveSource.Length > 0) details.Add($"from {opened.MoveSource}");
			if (opened.MoveTarget.Length > 0) details.Add($"to {opened.MoveTarget}");
			if (opened.Type is { Binary: true } type) details.Add($"binary {type.Name}, {Fmt.Bytes(file.Size)}");
			else if (opened.Action == "delete") details.Add("deleted");

			text.Append("- ").Append(action).Append(' ').Append(file.Path);

			if (details.Count > 0)
			{
				text.Append(" (").Append(string.Join(", ", details)).Append(')');
			}

			text.AppendLine();
		}

		if (recentSummaries.Count > 0)
		{
			text.AppendLine();
			text.AppendLine("Recent submitted descriptions (for style reference only):");

			foreach (var summary in recentSummaries.Take(5))
			{
				text.Append("- ").AppendLine(summary);
			}
		}

		var candidates = files
			.Where(file => file.Opened is { } opened
				&& opened.Type is not { Binary: true }
				&& opened.Action is not ("delete" or "movedelete"))
			.ToList();

		if (candidates.Count == 0)
		{
			return text.ToString();
		}

		var remaining = kMaxTotalPromptChars - text.Length;

		if (remaining <= 400)
		{
			return text.ToString();
		}

		// Fetch diffs on demand and stop as soon as the prompt budget is filled, since loafcore runs workspace ops
		// sequentially on one session connection.
		var wroteHeader = false;

		for (var index = 0; index < candidates.Count; index++)
		{
			cancel.ThrowIfCancellationRequested();

			var (path, heading, content) = await ReadFilePatchAsync(workspaceRoot, candidates[index], fetchDiff, cancel).ConfigureAwait(false);

			if (string.IsNullOrWhiteSpace(content))
			{
				continue;
			}

			if (!wroteHeader)
			{
				text.AppendLine();
				text.AppendLine("Changes:");
				remaining -= 10;
				wroteHeader = true;
			}

			var section = $"\n### {heading} {path}\n{content.TrimEnd()}\n";

			if (section.Length > remaining)
			{
				if (remaining > 400)
				{
					text.Append(section[..remaining]).AppendLine("\n… (truncated)");
				}
				else
				{
					text.AppendLine("\n… (remaining diffs omitted for length)");
				}

				break;
			}

			text.Append(section);
			remaining -= section.Length;

			if (remaining <= 400 && index + 1 < candidates.Count)
			{
				text.AppendLine("\n… (remaining diffs omitted for length)");
				break;
			}
		}

		return text.ToString();
	}

	private static async Task<(string Path, string Heading, string Content)> ReadFilePatchAsync(
		string workspaceRoot,
		FileStatusDto file,
		Func<string, CancellationToken, Task<DiffDto?>> fetchDiff,
		CancellationToken cancel)
	{
		var action = file.Opened!.Action;

		if (action is "add" or "branch" or "moveadd")
		{
			var local = await ReadAddedFileAsync(Path.Combine(workspaceRoot, file.Path), cancel).ConfigureAwait(false);
			return (file.Path, "ADDED", local);
		}

		var diff = await fetchDiff(file.Path, cancel).ConfigureAwait(false);

		if (diff is null || diff.Files?.FirstOrDefault() is { Binary: true } || string.IsNullOrWhiteSpace(diff.Text))
		{
			return (file.Path, "DIFF", "");
		}

		var content = diff.Text.Length > kMaxFileDiffChars
			? diff.Text[..kMaxFileDiffChars] + "\n… (file diff truncated)"
			: diff.Text;
		return (file.Path, "DIFF", content);
	}

	private static async Task<string> ReadAddedFileAsync(string fullPath, CancellationToken cancel)
	{
		try
		{
			if (!File.Exists(fullPath))
			{
				return "";
			}

			var buffer = new byte[kMaxAddedFileChars * 2];
			await using var stream = File.OpenRead(fullPath);
			var read = await stream.ReadAsync(buffer, cancel).ConfigureAwait(false);

			if (read == 0 || buffer.AsSpan(0, read).Contains((byte)0))
			{
				return "(binary file)";
			}

			var text = Encoding.UTF8.GetString(buffer, 0, read);

			if (text.Length > kMaxAddedFileChars)
			{
				text = text[..kMaxAddedFileChars] + "\n… (file truncated)";
			}
			else if (stream.Length > read)
			{
				text += "\n… (file truncated)";
			}

			return text;
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
		{
			return "";
		}
	}

	public static async Task<GeneratedDescription> GenerateAsync(
		SettingsStore settingsStore,
		string context,
		CancellationToken cancel)
	{
		var settings = settingsStore.Current;
		var apiKey = settingsStore.GetEffectiveApiKey(out _);
		var backend = ResolveBackend(settings, apiKey, out var agyExecutable);

		if (backend is null)
		{
			var provider = (settings.AiProvider ?? "auto").Trim().ToLowerInvariant();
			var message = provider switch
			{
				"gemini" => "No Google AI API key is configured. Add one in AI settings or set GEMINI_API_KEY.",
				"agy" => string.IsNullOrWhiteSpace(settings.AgyPath)
					? "Antigravity CLI (agy) wasn't found on PATH. Install it or switch to the Google AI API."
					: $"Antigravity CLI wasn't found at {settings.AgyPath}.",
				_ => "Add a Google AI API key (or install the agy CLI) to generate changelist descriptions.",
			};
			throw new DescriptionGenerationException(message, needsSetup: true);
		}

		if (backend == "gemini")
		{
			var model = string.IsNullOrWhiteSpace(settings.GeminiModel) ? DefaultModel : settings.GeminiModel.Trim();
			var result = await GenerateWithGeminiAsync(apiKey!, model, context, cancel).ConfigureAwait(false);
			return new GeneratedDescription(result, $"Gemini ({model})");
		}

		var cliResult = await GenerateWithAgyAsync(agyExecutable!, context, cancel).ConfigureAwait(false);
		return new GeneratedDescription(cliResult, "agy CLI");
	}

	private static ThinkingStrategy InitialThinkingStrategy(string model)
	{
		if (sThinkingStrategies.TryGetValue(model, out var cached))
		{
			return cached;
		}

		var lower = model.ToLowerInvariant();

		if (lower.Contains("1.5") || lower.Contains("2.0"))
		{
			return ThinkingStrategy.None;
		}

		if (lower.Contains("2.5") && lower.Contains("pro"))
		{
			return ThinkingStrategy.LowBudget;
		}

		if (lower.Contains("2.5") || lower == "gemini-flash-latest")
		{
			return ThinkingStrategy.ZeroBudget;
		}

		return ThinkingStrategy.MinimalLevel;
	}

	private static ThinkingStrategy? FallbackThinkingStrategy(ThinkingStrategy current) => current switch
	{
		ThinkingStrategy.MinimalLevel => ThinkingStrategy.LowLevel,
		ThinkingStrategy.LowLevel => ThinkingStrategy.ZeroBudget,
		ThinkingStrategy.ZeroBudget => ThinkingStrategy.None,
		ThinkingStrategy.LowBudget => ThinkingStrategy.None,
		_ => null,
	};

	private static JsonObject BuildGeminiPayload(string context, ThinkingStrategy strategy)
	{
		var generationConfig = new JsonObject
		{
			["temperature"] = 0.2,
			["maxOutputTokens"] = strategy == ThinkingStrategy.None ? 2048 : 512,
		};

		switch (strategy)
		{
			case ThinkingStrategy.MinimalLevel:
				generationConfig["thinkingConfig"] = new JsonObject { ["thinkingLevel"] = "minimal" };
				break;
			case ThinkingStrategy.LowLevel:
				generationConfig["thinkingConfig"] = new JsonObject { ["thinkingLevel"] = "low" };
				break;
			case ThinkingStrategy.ZeroBudget:
				generationConfig["thinkingConfig"] = new JsonObject { ["thinkingBudget"] = 0 };
				break;
			case ThinkingStrategy.LowBudget:
				generationConfig["thinkingConfig"] = new JsonObject { ["thinkingBudget"] = 128 };
				break;
		}

		return new JsonObject
		{
			["system_instruction"] = new JsonObject
			{
				["parts"] = new JsonArray { new JsonObject { ["text"] = kSystemInstruction } },
			},
			["contents"] = new JsonArray
			{
				new JsonObject
				{
					["role"] = "user",
					["parts"] = new JsonArray { new JsonObject { ["text"] = context } },
				},
			},
			["generationConfig"] = generationConfig,
		};
	}

	private static async Task<string> GenerateWithGeminiAsync(string apiKey, string model, string context, CancellationToken cancel)
	{
		var url = $"https://generativelanguage.googleapis.com/v1beta/models/{Uri.EscapeDataString(model)}:generateContent";
		var strategy = InitialThinkingStrategy(model);

		HttpResponseMessage response;
		string body;

		while (true)
		{
			var payload = BuildGeminiPayload(context, strategy);
			using var request = new HttpRequestMessage(HttpMethod.Post, url)
			{
				Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"),
			};
			request.Headers.Add("X-goog-api-key", apiKey);
			request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

			try
			{
				response = await sHttp.SendAsync(request, cancel).ConfigureAwait(false);
				body = await response.Content.ReadAsStringAsync(cancel).ConfigureAwait(false);
			}
			catch (TaskCanceledException) when (!cancel.IsCancellationRequested)
			{
				throw new DescriptionGenerationException("Google AI API timed out after 45 seconds.");
			}
			catch (HttpRequestException exception)
			{
				throw new DescriptionGenerationException($"Couldn't reach the Google AI API: {exception.Message}");
			}

			if ((int)response.StatusCode == 400 && FallbackThinkingStrategy(strategy) is { } fallback)
			{
				response.Dispose();
				strategy = fallback;
				continue;
			}

			break;
		}

		using var _ = response;

		if (!response.IsSuccessStatusCode)
		{
			throw new DescriptionGenerationException(ReadApiError(body, (int)response.StatusCode));
		}

		sThinkingStrategies[model] = strategy;

		try
		{
			using var document = JsonDocument.Parse(body);
			var root = document.RootElement;

			if (!root.TryGetProperty("candidates", out var candidates) || candidates.GetArrayLength() == 0)
			{
				throw new DescriptionGenerationException("Google AI API returned no description.");
			}

			var candidate = candidates[0];

			if (!candidate.TryGetProperty("content", out var content)
				|| !content.TryGetProperty("parts", out var parts))
			{
				var reason = candidate.TryGetProperty("finishReason", out var finish) ? finish.GetString() : "empty response";
				throw new DescriptionGenerationException($"Google AI API returned no text ({reason}).");
			}

			var output = new StringBuilder();

			foreach (var part in parts.EnumerateArray())
			{
				// Skip internal thinking parts emitted by reasoning-capable Gemini models.
				if (part.TryGetProperty("thought", out var thought) && thought.ValueKind == JsonValueKind.True)
				{
					continue;
				}

				if (part.TryGetProperty("text", out var partText) && partText.ValueKind == JsonValueKind.String)
				{
					output.Append(partText.GetString());
				}
			}

			var cleaned = CleanDescription(output.ToString());

			if (cleaned.Length == 0)
			{
				throw new DescriptionGenerationException("Google AI API returned an empty description.");
			}

			return cleaned;
		}
		catch (JsonException exception)
		{
			throw new DescriptionGenerationException($"Couldn't read the Google AI API response: {exception.Message}");
		}
	}

	private static string ReadApiError(string body, int statusCode)
	{
		try
		{
			using var document = JsonDocument.Parse(body);

			if (document.RootElement.TryGetProperty("error", out var error)
				&& error.TryGetProperty("message", out var message)
				&& message.ValueKind == JsonValueKind.String)
			{
				return $"Google AI API ({statusCode}): {message.GetString()}";
			}
		}
		catch (JsonException)
		{
		}

		return $"Google AI API returned HTTP {statusCode}.";
	}

	private static async Task<string> GenerateWithAgyAsync(string executable, string context, CancellationToken cancel)
	{
		var info = CreateAgyStartInfo(executable);

		using var process = new Process { StartInfo = info };

		try
		{
			if (!process.Start())
			{
				throw new DescriptionGenerationException($"Couldn't start {executable}.");
			}
		}
		catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
		{
			throw new DescriptionGenerationException($"Couldn't start {executable}: {exception.Message}");
		}

		using var registration = cancel.Register(() =>
		{
			try
			{
				if (!process.HasExited)
				{
					process.Kill(entireProcessTree: true);
				}
			}
			catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
			{
			}
		});

		var stdoutTask = process.StandardOutput.ReadToEndAsync(cancel);
		var stderrTask = process.StandardError.ReadToEndAsync(cancel);

		try
		{
			await process.StandardInput.WriteAsync(context.AsMemory(), cancel).ConfigureAwait(false);
			process.StandardInput.Close();
		}
		catch (IOException)
		{
			// The process exited before reading all of stdin; report its exit status and stderr below.
		}

		try
		{
			await process.WaitForExitAsync(cancel).ConfigureAwait(false);
		}
		catch (OperationCanceledException)
		{
			throw;
		}

		var stdout = await stdoutTask.ConfigureAwait(false);
		var stderr = await stderrTask.ConfigureAwait(false);

		if (process.ExitCode != 0)
		{
			var detail = stderr.Trim();

			if (detail.Length > 320)
			{
				detail = detail[..320] + "…";
			}

			throw new DescriptionGenerationException(detail.Length > 0
				? $"agy CLI failed ({process.ExitCode}): {detail}"
				: $"agy CLI exited with code {process.ExitCode}.");
		}

		var cleaned = CleanDescription(stdout);

		if (cleaned.Length == 0)
		{
			throw new DescriptionGenerationException("agy CLI returned an empty description.");
		}

		return cleaned;
	}

	private static ProcessStartInfo CreateAgyStartInfo(string executable)
	{
		var info = new ProcessStartInfo
		{
			UseShellExecute = false,
			CreateNoWindow = true,
			RedirectStandardInput = true,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
			StandardOutputEncoding = Encoding.UTF8,
			StandardErrorEncoding = Encoding.UTF8,
		};

		var extension = Path.GetExtension(executable);

		if (OperatingSystem.IsWindows() && (extension.Equals(".cmd", StringComparison.OrdinalIgnoreCase) || extension.Equals(".bat", StringComparison.OrdinalIgnoreCase)))
		{
			info.FileName = Environment.GetEnvironmentVariable("COMSPEC") ?? "cmd.exe";
			info.ArgumentList.Add("/d");
			info.ArgumentList.Add("/s");
			info.ArgumentList.Add("/c");
			info.ArgumentList.Add(executable);
		}
		else
		{
			info.FileName = executable;
		}

		info.ArgumentList.Add("-p");
		info.ArgumentList.Add(kAgyPrompt);
		info.ArgumentList.Add("--disable-slash-commands");
		info.ArgumentList.Add("--output-format");
		info.ArgumentList.Add("text");
		info.ArgumentList.Add("--print-timeout");
		info.ArgumentList.Add("60s");
		return info;
	}

	/// <summary>Strips accidental markdown fences, wrapping quotes and trailing blank lines.</summary>
	public static string CleanDescription(string raw)
	{
		var text = raw.Replace("\r\n", "\n").Replace('\r', '\n').Trim();

		if (text.StartsWith("```", StringComparison.Ordinal) && text.EndsWith("```", StringComparison.Ordinal))
		{
			var firstBreak = text.IndexOf('\n');

			if (firstBreak >= 0 && text.Length - 3 > firstBreak + 1)
			{
				text = text[(firstBreak + 1)..^3].Trim();
			}
		}

		if (text.Length >= 2 && text[0] == '"' && text[^1] == '"' && !text[1..^1].Contains('\n'))
		{
			text = text[1..^1].Trim();
		}

		return text;
	}
}
