using Avalonia.Input;
using Loaf.Compare;
using Loaf.Diff;

namespace Loaf.Ui.Tests;

/// <summary>Draws each window in each view and theme, to look at with LOAF_SHOTS set.</summary>
public sealed class LookTests
{
	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public Task MergeDraws(bool dark) => Stage.Run(async () =>
	{
		Stage.UseTheme(dark);
		var theme = dark ? "dark" : "light";
		var window = Stage.Open(Samples.Merge());
		await Stage.Colored();
		window.Shot($"merge-split-{theme}");
		var panel = (MergePanel)window.Panel;
		panel.SetShowBase(true);
		window.Shot($"merge-base-{theme}");
		panel.SetShowBase(false);
		panel.Save();
		window.Shot($"merge-asks-{theme}");
		panel.Toggle(panel.Current, MergeSide.Yours);
		panel.Go(1, every: true);
		window.Shot($"merge-chosen-{theme}");
		panel.Go(-1);
		panel.Choose(panel.Current, Resolution.Unresolved);
		panel.SetUnified(true);
		await Stage.Colored();
		window.Shot($"merge-unified-{theme}");
		panel.CanClose(() => { });
		window.Shot($"merge-closing-{theme}");
	});

	/// <summary>The diff as Loaf's right-hand panel shows it, at the panel's usual width.</summary>
	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public Task PanelDraws(bool unified) => Stage.Run(async () =>
	{
		Stage.UseTheme(true);
		var panel = new DiffPanel(Samples.Diff(editable: false), new CompareSettings { PanelUnified = unified }, is_docked: true);
		var window = new Avalonia.Controls.Window { Width = 560, Height = 700, Content = panel };
		window.Show();
		await Stage.Colored();
		window.Shot($"panel-{(unified ? "unified" : "split")}");
		window.Close();
	});

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public Task DiffDraws(bool dark) => Stage.Run(async () =>
	{
		Stage.UseTheme(dark);
		var theme = dark ? "dark" : "light";
		var window = Stage.Open(Samples.Diff());
		await Stage.Colored();
		window.Shot($"diff-split-{theme}");
		((DiffPanel)window.Panel).SetUnified(true);
		await Stage.Colored();
		window.Shot($"diff-unified-{theme}");
		window.Close();
	});
}
