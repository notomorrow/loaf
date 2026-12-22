using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Loaf.Bridge;
using Loaf.Services;

namespace Loaf.ViewModels;

public sealed class AnnotateLineRow(AnnotatedLineDto line, bool sameAsPrevious)
{
	public uint LineNumber { get; } = line.Line;
	public ulong Change { get; } = line.Change;
	public string ChangeLabel { get; } = sameAsPrevious ? "" : (line.Change > 0 ? $"@{line.Change}" : "");
	public string User { get; } = sameAsPrevious ? "" : line.User;
	public string Date { get; } = sameAsPrevious || line.Time == 0 ? "" : Fmt.Relative(line.Time);
	public string Text { get; } = line.Text;
	public string Tooltip { get; } = line.Change > 0
		? $"@{line.Change} · {line.User} · {Fmt.Full(line.Time)}\n{line.Summary}"
		: "";
	public bool SameAsPrevious { get; } = sameAsPrevious;
}

/// <summary>Line-by-line blame / time-lapse attribution for one file.</summary>
public sealed partial class AnnotateViewModel(WorkspaceViewModel workspace) : ViewModelBase
{
	private int mRequest;
	private List<AnnotateLineRow> mAll = [];

	public WorkspaceViewModel Workspace { get; } = workspace;

	public ObservableCollection<AnnotateLineRow> Lines { get; } = [];

	[ObservableProperty]
	public partial string FilePath { get; set; } = "";

	[ObservableProperty]
	public partial string Title { get; set; } = "";

	[ObservableProperty]
	public partial string Subtitle { get; set; } = "";

	[ObservableProperty]
	public partial string Query { get; set; } = "";

	[ObservableProperty]
	public partial bool IsLoading { get; set; }

	[ObservableProperty]
	[NotifyPropertyChangedFor(nameof(HasMessage))]
	public partial string Message { get; set; } = "";

	public bool HasMessage => Message.Length > 0;

	partial void OnQueryChanged(string value) => ApplyFilter();

	public void Clear()
	{
		mRequest++;
		mAll = [];
		Lines.Clear();
		FilePath = "";
		Title = "";
		Subtitle = "";
		Message = "";
		IsLoading = false;
	}

	public async Task LoadAsync(string path, ulong upTo = 0)
	{
		var request = ++mRequest;
		FilePath = path;
		Title = Fmt.FileName(path);
		Subtitle = upTo > 0 ? $"{path} at @{upTo}" : $"{path} at head";
		Message = "";
		IsLoading = true;
		Lines.Clear();
		mAll = [];

		try
		{
			var result = await Workspace.Look<AnnotateDto>("history", "ws.annotate", new { path, upTo });
			if (request != mRequest)
			{
				return;
			}

			if (result.Binary)
			{
				Message = "Binary files cannot be annotated line by line.";
				return;
			}

			var rows = new List<AnnotateLineRow>();
			ulong prevChange = 0;
			foreach (var line in result.Lines ?? [])
			{
				var same = line.Change == prevChange && line.Change != 0;
				rows.Add(new AnnotateLineRow(line, same));
				prevChange = line.Change;
			}

			mAll = rows;
			Subtitle = result.AtChange > 0
				? $"{result.Path} · @{result.AtChange} · {rows.Count:N0} lines"
				: $"{result.Path} · {rows.Count:N0} lines";
			ApplyFilter();
		}
		catch (CoreException ex)
		{
			if (request == mRequest)
			{
				Message = ex.Message;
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

	private void ApplyFilter()
	{
		Lines.Clear();
		var query = Query.Trim();
		foreach (var row in mAll)
		{
			if (query.Length == 0 ||
				row.Text.Contains(query, StringComparison.OrdinalIgnoreCase) ||
				row.User.Contains(query, StringComparison.OrdinalIgnoreCase) ||
				row.ChangeLabel.Contains(query, StringComparison.OrdinalIgnoreCase))
			{
				Lines.Add(row);
			}
		}
	}

	[RelayCommand]
	private void JumpToChange(AnnotateLineRow? row)
	{
		if (row is { Change: > 0 })
		{
			_ = Workspace.History.JumpToChangeAsync(row.Change);
		}
	}

	[RelayCommand]
	private void ShowHistory()
	{
		if (FilePath.Length > 0)
		{
			Workspace.History.ShowPath(FilePath, folder: false);
		}
	}
}
