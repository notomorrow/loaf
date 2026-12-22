using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using Loaf.ViewModels;

namespace Loaf.Views;

public sealed partial class ChangesView : UserControl
{
	private const string kDragFormat = "loaf/opened-files";
	private Point? mDragStart;
	private string[]? mDragPaths;

	public ChangesView()
	{
		InitializeComponent();
		AddHandler(DragDrop.DragOverEvent, OnDragOver);
		AddHandler(DragDrop.DropEvent, OnDrop);
	}

	/// <summary>A click on a file shows its diff even when it was already selected, so a closed panel opens again.</summary>
	private void OnListTapped(object? sender, TappedEventArgs e)
	{
		if (DataContext is ChangesViewModel model && (e.Source as Control)?.DataContext is FileRow file)
		{
			model.Workspace.InspectLocal(file);
		}
	}

	private void OnListDoubleTapped(object? sender, TappedEventArgs e)
	{
		if (DataContext is ChangesViewModel model && (e.Source as Control)?.DataContext is FileRow file)
		{
			_ = model.OpenAsync(file);
		}
	}

	private void OnListPointerPressed(object? sender, PointerPressedEventArgs e)
	{
		mDragStart = null;
		mDragPaths = null;

		if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || DataContext is not ChangesViewModel model)
		{
			return;
		}

		if ((e.Source as Control)?.DataContext is FileRow { IsOpened: true } pressed)
		{
			mDragStart = e.GetPosition(this);
			var selected = model.SelectedRows.OfType<FileRow>().Where(f => f.IsOpened).Select(f => f.Path).ToList();
			if (!selected.Contains(pressed.Path))
			{
				selected = [pressed.Path];
			}

			mDragPaths = [.. selected];
		}
	}

	private async void OnListPointerMoved(object? sender, PointerEventArgs e)
	{
		if (mDragStart is not { } start || mDragPaths is not { Length: > 0 } paths)
		{
			return;
		}

		if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
		{
			mDragStart = null;
			mDragPaths = null;
			return;
		}

		var delta = e.GetPosition(this) - start;
		if (Math.Abs(delta.X) < 6 && Math.Abs(delta.Y) < 6)
		{
			return;
		}

		mDragStart = null;
		mDragPaths = null;

#pragma warning disable CS0618
		var data = new DataObject();
		data.Set(kDragFormat, paths);
		await DragDrop.DoDragDrop(e, data, DragDropEffects.Move);
#pragma warning restore CS0618
	}

	private static GroupRow? FindTargetGroup(object? source)
	{
		if (source is not Visual visual)
		{
			return null;
		}

		var item = visual.FindAncestorOfType<ListBoxItem>(includeSelf: true);
		return item?.DataContext switch
		{
			GroupRow { Change: not null } group => group,
			FileRow { Change: { } change } when visual.FindAncestorOfType<ChangesView>()?.DataContext is ChangesViewModel vm =>
				vm.Rows.OfType<GroupRow>().FirstOrDefault(g => g.Change == change),
			_ => null,
		};
	}

#pragma warning disable CS0618
	private void OnDragOver(object? sender, DragEventArgs e)
	{
		if (e.Data.Contains(kDragFormat) && FindTargetGroup(e.Source) is not null)
		{
			e.DragEffects = DragDropEffects.Move;
			e.Handled = true;
		}
	}

	private async void OnDrop(object? sender, DragEventArgs e)
	{
		if (DataContext is not ChangesViewModel model ||
			e.Data.Get(kDragFormat) is not string[] paths ||
			FindTargetGroup(e.Source) is not { Change: { } targetChange })
		{
			return;
		}

		e.Handled = true;
		await model.MoveFilesToChangeAsync(paths, targetChange);
	}
#pragma warning restore CS0618
}
