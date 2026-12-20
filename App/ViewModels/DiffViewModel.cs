using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Loaf.Bridge;
using Loaf.Services;

namespace Loaf.ViewModels;

/// <summary>One line of a rendered unified diff.</summary>
public sealed class DiffLine(string kind, string old_number, string new_number, string marker, string text)
{
	/// <summary>add, remove, context, hunk or meta.</summary>
	public string Kind { get; } = kind;
	public string OldNumber { get; } = old_number;
	public string NewNumber { get; } = new_number;
	public string Marker { get; } = marker;
	public string Text { get; } = text;
}

/// <summary>The diff or content pane: what changed in one file, with line numbers on both sides.</summary>
public sealed partial class DiffViewModel : ViewModelBase
{
	private int mRequest;

	[ObservableProperty]
	public partial IReadOnlyList<DiffLine> Lines { get; set; } = [];

	[ObservableProperty]
	public partial string Title { get; set; } = "";

	[ObservableProperty]
	public partial string Subtitle { get; set; } = "";

	[ObservableProperty]
	public partial string Kind { get; set; } = "";

	[ObservableProperty]
	public partial string Label { get; set; } = "";

	[ObservableProperty]
	public partial bool IsLoading { get; set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(HasMessage))]
	public partial string Message { get; set; } = "";

	[ObservableProperty]
	public partial string MessageIcon { get; set; } = "\uE8A5";

	[ObservableProperty]
	public partial int Added { get; set; }

	[ObservableProperty]
	public partial int Removed { get; set; }

	[ObservableProperty]
	public partial bool HasContent { get; set; }

	[ObservableProperty]
	public partial bool HasStats { get; set; }

	public bool HasMessage => Message.Length > 0;

	public void Clear()
	{
		mRequest++;
		Lines = [];
		Title = "";
		Subtitle = "";
		Label = "";
		Kind = "";
		HasContent = false;
		HasStats = false;
		IsLoading = false;
		MessageIcon = "\uE8A5";
		Message = "Select a file to see what changed.";
	}

	/// <summary>Keeps the file's name up and says something in place of its diff.</summary>
	public void ShowNote(string message, string icon) => ShowText(++mRequest, message, icon);

	public void ShowGroup(GroupRow group)
	{
		Clear();
		Title = group.Title;
		Subtitle = group.Subtitle;
		MessageIcon = group.Icon;
		Message = group.Count == 0 ? "No files here yet." : $"{group.Count} file(s). Select one to see its diff.";
	}

	/// <summary>The local file against its opened base or have revision.</summary>
	public Task LoadLocalAsync(WorkspaceViewModel workspace, FileRow file)
	{
		var subtitle = file.Folder.Length > 0 ? file.Folder : "workspace root";
		return LoadAsync(workspace, file.FileName, subtitle, file.Kind, file.Label, file.Path, 0, file);
	}

	/// <summary>A submitted revision against the one before it. A file the change made or moved in is shown whole as
	/// added, and one it deleted whole as removed, since there is no revision on the other side to compare.</summary>
	public Task LoadRevisionAsync(WorkspaceViewModel workspace, FileRecordDto file)
	{
		var folder = Fmt.Folder(file.Path);
		var title = Fmt.FileName(file.Path);
		var subtitle = $"{(folder.Length > 0 ? folder : "root")} · @{file.Change}";
		var kind = Fmt.ActionKind(file.Action);
		var label = Fmt.ActionLabel(file.Action);

		if (file.Action is "add" or "branch" or "moveadd" || file.Change <= 1)
		{
			return LoadWholeAsync(workspace, title, subtitle, kind, label, file, file.Change, added: true);
		}

		if (file.Action is "delete" or "movedelete")
		{
			return LoadWholeAsync(workspace, title, subtitle, kind, label, file, file.Change - 1, added: false);
		}

		return LoadAsync(workspace, title, subtitle, kind, label, file.Path, file.Change, null);
	}

	private async Task LoadWholeAsync(WorkspaceViewModel workspace, string title, string subtitle, string kind, string label, FileRecordDto file, ulong change, bool added)
	{
		var request = ++mRequest;
		Title = title;
		Subtitle = subtitle;
		Kind = kind;
		Label = label;
		Message = "";
		IsLoading = true;

		if (file.Type is { Binary: true })
		{
			ShowText(request, $"Binary file, {Fmt.Bytes(file.Size)}{(added ? ", added in this change" : ", deleted in this change")}.", "\uE8A5");
			return;
		}

		try
		{
			var printed = await workspace.Call<PrintDto>("ws.print", new { path = file.Path, change });

			if (request != mRequest)
			{
				return;
			}

			if (printed.Binary)
			{
				ShowText(request, $"Binary file, {Fmt.Bytes(printed.Size)}.", "\uE8A5");
				return;
			}

			var text = printed.Text.EndsWith('\n') ? printed.Text[..^1] : printed.Text;
			var source = text.Split('\n');
			var lines = new List<DiffLine>(source.Length + 2)
			{
				new("hunk", "", "", "", added ? $"@@ -0,0 +1,{source.Length} @@" : $"@@ -1,{source.Length} +0,0 @@"),
			};

			for (var index = 0; index < source.Length; index++)
			{
				var number = (index + 1).ToString();
				lines.Add(added
					? new DiffLine("add", "", number, "+", source[index].TrimEnd('\r'))
					: new DiffLine("remove", number, "", "−", source[index].TrimEnd('\r')));
			}

			if (printed.Truncated)
			{
				lines.Add(new DiffLine("meta", "", "", "", "… the rest of this file is too large to show."));
			}

			Lines = lines;
			Added = added ? source.Length : 0;
			Removed = added ? 0 : source.Length;
			HasStats = true;
			HasContent = true;
			IsLoading = false;
		}
		catch (CoreException exception)
		{
			if (request == mRequest)
			{
				ShowText(request, exception.Message, "\uE783");
			}
		}
	}

	private async Task LoadAsync(WorkspaceViewModel workspace, string title, string subtitle, string kind, string label, string path, ulong change, FileRow? local)
	{
		var request = ++mRequest;
		Title = title;
		Subtitle = subtitle;
		Kind = kind;
		Label = label;
		Message = "";
		IsLoading = true;

		if (local is { State: "untracked" })
		{
			ShowText(request, "A new file Crumb doesn't know yet. Add it to see it here as a diff.", "\uE710");
			return;
		}

		if (local is { State: "missing" } || local?.Status.Opened?.Action == "delete")
		{
			ShowText(request, "This file is gone from disk. Submitting deletes it from the stream.", "\uE74D");
			return;
		}

		try
		{
			var diff = await workspace.Call<DiffDto>("ws.diff", new { path, change, context = 4 });

			if (request != mRequest)
			{
				return;
			}

			var file = diff.Files?.FirstOrDefault();

			if (file is { Binary: true })
			{
				ShowText(request, $"Binary file. {Fmt.Bytes(file.BaseSize)} → {Fmt.Bytes(file.OtherSize)}{(file.Differs ? "" : ", identical")}.", "\uE8A5");
				return;
			}

			if (file is { Differs: false } || diff.Text.Length == 0)
			{
				ShowText(request, "No differences from the base revision.", "\uE73E");
				return;
			}

			var lines = await Task.Run(() => Parse(diff.Text));

			if (request != mRequest)
			{
				return;
			}

			if (diff.Truncated)
			{
				lines.Add(new DiffLine("meta", "", "", "", "… the rest of this diff is too large to show."));
			}

			Lines = lines;

			Added = lines.Count(line => line.Kind == "add");
			Removed = lines.Count(line => line.Kind == "remove");
			HasStats = true;
			HasContent = true;
			IsLoading = false;
		}
		catch (CoreException exception)
		{
			if (request == mRequest)
			{
				ShowText(request, exception.Message, "\uE783");
			}
		}
	}

	private void ShowText(int request, string message, string icon)
	{
		if (request != mRequest)
		{
			return;
		}

		Lines = [];
		HasContent = false;
		HasStats = false;
		IsLoading = false;
		MessageIcon = icon;
		Message = message;
	}

	/// <summary>Reads diff -u output into lines with old and new line numbers.</summary>
	public static List<DiffLine> Parse(string text)
	{
		var lines = new List<DiffLine>();
		int old_line = 0, new_line = 0;

		foreach (var raw in text.Split('\n'))
		{
			var line = raw.TrimEnd('\r');

			if (line.StartsWith("--- ", StringComparison.Ordinal) || line.StartsWith("+++ ", StringComparison.Ordinal))
			{
				continue;
			}

			if (line.StartsWith("@@", StringComparison.Ordinal))
			{
				ReadHunk(line, out old_line, out new_line);
				lines.Add(new DiffLine("hunk", "", "", "", line));
			}
			else if (line.StartsWith('+'))
			{
				lines.Add(new DiffLine("add", "", (new_line++).ToString(), "+", line[1..]));
			}
			else if (line.StartsWith('-'))
			{
				lines.Add(new DiffLine("remove", (old_line++).ToString(), "", "−", line[1..]));
			}
			else if (line.StartsWith(' '))
			{
				lines.Add(new DiffLine("context", (old_line++).ToString(), (new_line++).ToString(), "", line[1..]));
			}
			else if (line.StartsWith('\\'))
			{
				lines.Add(new DiffLine("meta", "", "", "", line));
			}
			else if (line.Length > 0)
			{
				lines.Add(new DiffLine("meta", "", "", "", line));
			}
		}

		return lines;
	}

	private static void ReadHunk(string header, out int old_start, out int new_start)
	{
		old_start = 1;
		new_start = 1;
		var parts = header.Split(' ', StringSplitOptions.RemoveEmptyEntries);

		foreach (var part in parts)
		{
			if (part.StartsWith('-') && part.Length > 1)
			{
				int.TryParse(part[1..].Split(',')[0], out old_start);
			}
			else if (part.StartsWith('+') && part.Length > 1)
			{
				int.TryParse(part[1..].Split(',')[0], out new_start);
			}
		}
	}
}
