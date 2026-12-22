using CommunityToolkit.Mvvm.ComponentModel;
using Loaf.Bridge;
using Loaf.Compare;
using Loaf.Services;

namespace Loaf.ViewModels;

/// <summary>The diff pane of the right-hand panel: what changed in one file, or why there is nothing to show.</summary>
public sealed partial class DiffViewModel : ViewModelBase
{
	/// <summary>Past this many characters on both sides together, the panel says so rather than showing the text.</summary>
	private const int kMaxText = 48 << 20;

	private int mRequest;
	private CancellationTokenSource mWork = new();

	/// <summary>The two versions shown, or null when there is only a message.</summary>
	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(HasContent))]
	public partial DiffRequest? Content { get; set; }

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

	public bool HasContent => Content is not null;

	public bool HasMessage => Message.Length > 0;

	public void Clear()
	{
		mRequest++;
		mWork.Cancel();
		Content = null;
		Title = "";
		Subtitle = "";
		Label = "";
		Kind = "";
		IsLoading = false;
		MessageIcon = "\uE8A5";
		Message = "Select a file to see what changed.";
	}

	/// <summary>Keeps the file's name up and says something in place of its diff.</summary>
	public void ShowNote(string message, string icon) => ShowText(++mRequest, message, icon);

	/// <summary>The local file against its opened base or have revision.</summary>
	public Task LoadLocalAsync(WorkspaceViewModel workspace, FileRow file) =>
		LoadAsync(file.FileName, file.Folder.Length > 0 ? file.Folder : "workspace root", file.Kind, file.Label,
			cancel => workspace.Versions.CompareLocalAsync(file.Status, cancel), "No differences from the base revision.");

	/// <summary>A submitted revision against the one before it. A file the change made is shown whole as added, and one
	/// it deleted whole as removed, since there is no revision on the other side to compare.</summary>
	public Task LoadRevisionAsync(WorkspaceViewModel workspace, FileRecordDto file)
	{
		var folder = Fmt.Folder(file.Path);
		return LoadAsync(Fmt.FileName(file.Path), $"{(folder.Length > 0 ? folder : "root")} · @{file.Change}", Fmt.ActionKind(file.Action), Fmt.ActionLabel(file.Action),
			cancel => workspace.Versions.CompareRevisionAsync(file, cancel), "This change left the file's content as it was.");
	}

	/// <summary>A file on a shelf against the revision it was opened from.</summary>
	public Task LoadShelvedAsync(WorkspaceViewModel workspace, ShelfFileItem file) =>
		LoadAsync(file.FileName, $"{(file.Folder.Length > 0 ? file.Folder : "root")} · shelf {file.Shelf.Change}", file.Kind, file.Label,
			cancel => workspace.Versions.CompareShelvedAsync(file.Shelf.Change, file.File, file.From, cancel), "The shelf's copy is the same as its base revision.");

	private async Task LoadAsync(string title, string subtitle, string kind, string label, Func<CancellationToken, Task<DiffRequest>> read, string same)
	{
		var request = ++mRequest;

		// One that was asked for before and hasn't come yet isn't wanted any more, so it doesn't hold this one up.
		mWork.Cancel();
		mWork = new CancellationTokenSource();
		Title = title;
		Subtitle = subtitle;
		Kind = kind;
		Label = label;
		Message = "";
		IsLoading = true;

		try
		{
			var content = await read(mWork.Token);

			if (request != mRequest)
			{
				return;
			}

			var (left, right) = (content.Left, content.Right);

			if (left.IsBinary || right.IsBinary)
			{
				ShowText(request, left.Bytes.Length == 0 ? $"Binary file, {Fmt.Bytes((ulong)right.Bytes.Length)}."
					: right.Bytes.Length == 0 ? $"Binary file, {Fmt.Bytes((ulong)left.Bytes.Length)}, deleted."
					: $"Binary file. {Fmt.Bytes((ulong)left.Bytes.Length)} → {Fmt.Bytes((ulong)right.Bytes.Length)}{(left.Bytes.AsSpan().SequenceEqual(right.Bytes) ? ", identical" : "")}.", "\uE8A5");
			}
			else if (left.Text.Length + right.Text.Length > kMaxText)
			{
				ShowText(request, $"This file is too large to compare here: {Fmt.Bytes((ulong)right.Bytes.Length)}.", "\uE8A5");
			}
			else if (await Task.Run(() => left.Text.ReplaceLineEndings("\n") == right.Text.ReplaceLineEndings("\n")))
			{
				ShowText(request, same, "\uE73E");
			}
			else
			{
				if (request != mRequest)
				{
					return;
				}

				// The panel only shows it; a window of its own is for editing.
				Content = content with { Editable = false };
				IsLoading = false;
			}
		}
		catch (OperationCanceledException)
		{
			// Another file was asked for.
		}
		catch (Exception exception) when (exception is CoreException or IOException or UnauthorizedAccessException)
		{
			ShowText(request, exception.Message, "\uE783");
		}
	}

	private void ShowText(int request, string message, string icon)
	{
		if (request != mRequest)
		{
			return;
		}

		Content = null;
		IsLoading = false;
		MessageIcon = icon;
		Message = message;
	}
}
