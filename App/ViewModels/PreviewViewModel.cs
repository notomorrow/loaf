using System.ComponentModel;
using System.Diagnostics;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Loaf.Bridge;
using Loaf.Services;

namespace Loaf.ViewModels;

/// <summary>
/// The whole-file preview: a file from the workspace tree as it is on disk, or from the depot tree as the stream has it
/// at head, shown as highlighted code, a picture, what a model holds, a sound's waveform, or hex.
/// </summary>
public sealed partial class PreviewViewModel(WorkspaceViewModel workspace) : ViewModelBase
{
	/// <summary>Depot files past this size wait for a click before Loaf downloads them to look at.</summary>
	private const ulong kAskAboveBytes = 256ul << 20;

	private static readonly string sTempFolder = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "Loaf", "Preview");

	/// <summary>Up to this size a depot file is only held in memory, never written to a copy unless it's opened.</summary>
	private const ulong kMaxInMemory = 8ul << 20;

	/// <summary>How long the file shown before stays while the next is read, so a quick one doesn't flicker.</summary>
	private static readonly TimeSpan sPatience = TimeSpan.FromMilliseconds(120);

	private int mRequest;
	private CancellationTokenSource mWork = new();
	private string mPath = "";
	private ulong mChange;
	private bool mbDepot;
	private string? mStreamOverride;
	private string? mLocalFile;
	private string? mOpenFile;

	/// <summary>A depot revision's bytes, for a copy to be made when it's opened in its app.</summary>
	private byte[]? mBytes;
	private DateTime mWriteTime;
	private long mLength;

	public WorkspaceViewModel Workspace { get; } = workspace;

	[ObservableProperty]
	public partial string Title { get; set; } = "";

	[ObservableProperty]
	public partial string Subtitle { get; set; } = "";

	[ObservableProperty]
	public partial string Facts { get; set; } = "";

	[ObservableProperty]
	public partial string Kind { get; set; } = "";

	[ObservableProperty]
	public partial string Label { get; set; } = "";

	[ObservableProperty]
	public partial bool IsLoading { get; set; }

	/// <summary>text, image, model, audio or message, or empty while nothing is shown.</summary>
	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(IsText), nameof(IsImage), nameof(IsInfo), nameof(IsMessageOnly))]
	public partial string Mode { get; set; } = "";

	public bool IsText => Mode == "text";
	public bool IsImage => Mode == "image";
	public bool IsInfo => Mode is "model" or "audio";
	public bool IsMessageOnly => Mode == "message";

	[ObservableProperty]
	public partial string Text { get; set; } = "";

	/// <summary>The TextMate scope the code is coloured with, or empty.</summary>
	[ObservableProperty]
	public partial string Scope { get; set; } = "";

	[ObservableProperty]
	public partial bool IsTruncated { get; set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(IsSmallImage))]
	public partial Bitmap? Image { get; set; }

	/// <summary>A small picture fitted to the pane is blown up with sharp pixels; a large one is smoothed down.</summary>
	public bool IsSmallImage => Image is { PixelSize: { Width: <= 512, Height: <= 512 } };

	/// <summary>The picture fits the pane; otherwise it shows at its own size, scrolling.</summary>
	[ObservableProperty]
	public partial bool IsFit { get; set; } = true;

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(HasDetails))]
	public partial IReadOnlyList<PreviewFact> Details { get; set; } = [];

	public bool HasDetails => Details.Count > 0;

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(HasImages))]
	public partial IReadOnlyList<PreviewImage> Images { get; set; } = [];

	public bool HasImages => Images.Count > 0;

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(HasPeaks))]
	public partial float[]? Peaks { get; set; }

	public bool HasPeaks => Peaks is not null;

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(HasMessage))]
	public partial string Message { get; set; } = "";

	public bool HasMessage => Message.Length > 0;

	[ObservableProperty]
	public partial string MessageIcon { get; set; } = "\uE8A5";

	/// <summary>A large depot file waits for this before it downloads.</summary>
	[ObservableProperty]
	public partial bool CanLoadAnyway { get; set; }

	[ObservableProperty]
	public partial bool CanReveal { get; set; }

	[ObservableProperty]
	public partial bool CanOpen { get; set; }

	/// <summary>The workspace-relative path shown, or empty.</summary>
	public string FilePath => mPath;

	public bool IsDepot => mbDepot;

	public void Clear()
	{
		mRequest++;
		mWork.Cancel();
		mPath = "";
		mBytes = null;
		IsLoading = false;
		Show(new PreviewContent { Mode = "" });
	}

	/// <summary>Shows a file: from disk for the workspace tree, falling back to the depot when it is missing there, and
	/// the stream's newest revision for the depot tree, which change names.</summary>
	public async Task LoadAsync(string path, bool depot, string kind, string label, ulong size = 0, bool ask = true, ulong change = 0, string? streamOverride = null)
	{
		var request = ++mRequest;
		mWork.Cancel();
		var cancel = (mWork = new CancellationTokenSource()).Token;
		mChange = change;
		mPath = path;
		mbDepot = depot;
		mStreamOverride = streamOverride;
		Title = Fmt.FileName(path);
		var folder = Fmt.Folder(path);
		var streamName = string.IsNullOrEmpty(streamOverride) ? Workspace.Stream : streamOverride;
		Subtitle = depot ? $"{streamName}/{folder}" : folder.Length > 0 ? folder : "workspace root";
		Kind = kind;
		Label = label;
		mLocalFile = null;
		mOpenFile = null;
		mBytes = null;

		if (depot && ask && size > kAskAboveBytes)
		{
			Show(new PreviewContent
			{
				Facts = Fmt.Bytes(size),
				Message = $"This file is {Fmt.Bytes(size)}. Previewing it downloads all of it from the server.",
				MessageIcon = "\uE896",
			});
			CanLoadAnyway = true;
			return;
		}

		IsLoading = true;
		_ = ClearIfSlowAsync(request, depot ? "Fetching the newest revision…" : "Reading…");

		try
		{
			var local = depot ? null : System.IO.Path.Combine(Workspace.Root, path.Replace('/', System.IO.Path.DirectorySeparatorChar));
			PreviewContent content;

			if (local is not null && File.Exists(local))
			{
				var info = new FileInfo(local);
				mWriteTime = info.LastWriteTimeUtc;
				mLength = info.Length;
				mLocalFile = mOpenFile = local;
				content = await Task.Run(() => Read(local, path));
			}
			else
			{
				// The depot's copy: its newest revision for the depot tree, or the workspace's own revision of a file
				// that is missing from disk. A large one is saved to a file, which stays for Open to hand to an app.
				var to = size is > 0 and <= kMaxInMemory ? "" : await Task.Run(() => NewTempPath(path));
				var reply = await Workspace.Look<RevisionsDto>("files", "ws.read",
					new { stream = streamOverride ?? "", revisions = new[] { new { path, head = depot, change } }, to }, cancel);
				var revision = reply.Revisions?.FirstOrDefault() ?? new RevisionDto(Gone: true);

				if (request != mRequest)
				{
					return;
				}

				if (revision.Gone)
				{
					Show(new PreviewContent { Message = "The server has no content of this file: it was deleted, or only its newest revisions are kept.", MessageIcon = "\uE783" });
					return;
				}

				mBytes = revision.Bytes;
				mOpenFile = revision.Saved.Length > 0 ? revision.Saved : null;
				content = await Task.Run(() => revision.Bytes is { } bytes ? Previews.Decode(path, bytes, bytes.LongLength) : Read(revision.Saved, path));
			}

			if (request != mRequest)
			{
				content.Image?.Dispose();
				return;
			}

			Show(content);
		}
		catch (OperationCanceledException)
		{
			// Another file was asked for.
		}
		catch (Exception exception) when (exception is CoreException or IOException or UnauthorizedAccessException)
		{
			if (request == mRequest)
			{
				Show(new PreviewContent { Message = exception.Message, MessageIcon = "\uE783" });
			}
		}
		finally
		{
			if (request == mRequest)
			{
				IsLoading = false;
			}
		}
	}

	private async Task ClearIfSlowAsync(int request, string facts)
	{
		await Task.Delay(sPatience);

		if (request == mRequest && IsLoading)
		{
			Show(new PreviewContent { Mode = "", Facts = facts });
		}
	}

	/// <summary>Reads a file from disk again when it changed since it was shown; a watcher signal calls this.</summary>
	public async Task ReloadIfChangedAsync()
	{
		if (mbDepot || mPath.Length == 0 || IsLoading)
		{
			return;
		}

		var local = System.IO.Path.Combine(Workspace.Root, mPath.Replace('/', System.IO.Path.DirectorySeparatorChar));
		var info = new FileInfo(local);

		if (info.Exists == (mLocalFile is not null) && (!info.Exists || (info.LastWriteTimeUtc == mWriteTime && info.Length == mLength)))
		{
			return;
		}

		await LoadAsync(mPath, false, Kind, Label);
	}

	/// <summary>A path for a copy of a depot file, in a folder of its own so the copy can keep the file's name.</summary>
	private static string NewTempPath(string path)
	{
		try
		{
			// Copies from earlier previews go once they're an hour old; one an app still has open stays.
			if (Directory.Exists(sTempFolder))
			{
				foreach (var old in Directory.EnumerateDirectories(sTempFolder))
				{
					if (Directory.GetLastWriteTimeUtc(old) < DateTime.UtcNow.AddHours(-1))
					{
						try { Directory.Delete(old, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
					}
				}
			}
		}
		catch (IOException)
		{
		}

		var folder = System.IO.Path.Combine(sTempFolder, Guid.NewGuid().ToString("N")[..12]);
		Directory.CreateDirectory(folder);
		return System.IO.Path.Combine(folder, Fmt.FileName(path));
	}

	private static PreviewContent Read(string file, string name)
	{
		using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
		var total = stream.Length;
		var bytes = new byte[Math.Min(total, Previews.kMaxRead)];
		stream.ReadExactly(bytes);
		return Previews.Decode(name, bytes, total);
	}

	private void Show(PreviewContent content)
	{
		var old_image = Image;
		var old_images = Images;

		Mode = content.Mode.Length > 0 ? content.Mode : content.Message.Length > 0 ? "message" : "";
		Facts = content.Facts;
		Scope = content.Scope;
		Text = content.Text;
		IsTruncated = content.IsTruncated;
		Image = content.Image;
		IsFit = true;
		Details = content.Details;
		Images = content.Images;
		Peaks = content.Peaks;
		Message = content.Message;
		MessageIcon = content.MessageIcon;
		CanLoadAnyway = false;
		CanReveal = mLocalFile is not null;
		CanOpen = mOpenFile is not null || mBytes is not null;

		if (!ReferenceEquals(old_image, Image))
		{
			old_image?.Dispose();
		}

		foreach (var image in old_images)
		{
			image.Bitmap.Dispose();
		}
	}

	[RelayCommand]
	private Task LoadAnyway() => LoadAsync(mPath, mbDepot, Kind, Label, ask: false, change: mChange, streamOverride: mStreamOverride);

	[RelayCommand]
	private void ToggleFit() => IsFit = !IsFit;

	[RelayCommand]
	private void Open()
	{
		try
		{
			if (mOpenFile is null && mBytes is not null)
			{
				var copy = NewTempPath(mPath);
				File.WriteAllBytes(copy, mBytes);
				mOpenFile = copy;
			}

			if (mOpenFile is null)
			{
				return;
			}

			Process.Start(new ProcessStartInfo(mOpenFile) { UseShellExecute = true });
		}
		catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
		{
			Workspace.Main.Toast("error", "Couldn't open the file", exception.Message);
		}
	}

	[RelayCommand]
	private void Reveal()
	{
		if (mLocalFile is not null)
		{
			Workspace.Main.Host?.Reveal(mLocalFile);
		}
	}

	[RelayCommand]
	private void ShowHistory()
	{
		if (mPath.Length > 0)
		{
			Workspace.History.ShowPath(mPath, folder: false);
		}
	}

	[RelayCommand]
	private async Task CopyPath()
	{
		if (mPath.Length > 0 && Workspace.Main.Host is { } host)
		{
			await host.CopyAsync(mbDepot || mLocalFile is null ? $"{Workspace.Stream}/{mPath}" : mLocalFile);
		}
	}
}
