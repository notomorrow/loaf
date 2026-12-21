namespace Loaf.Compare;

/// <summary>
/// Scrolls panes together. The pane last touched leads; the others follow so that the line at a point down its view
/// stands level with the same place in theirs. That point is the top of the view at the start of the text, the middle
/// in the middle and the bottom at the end, so every pane can reach both its ends.
/// </summary>
public sealed class ScrollSync
{
	private readonly CodePane[] mPanes;
	private readonly Func<int, int, double, double> mMap;
	private CodePane mLeader;
	private bool mbFollowing;

	/// <param name="map">Turns a line of one pane into the matching line of another, both by index.</param>
	public ScrollSync(CodePane[] panes, Func<int, int, double, double> map)
	{
		mPanes = panes;
		mMap = map;
		mLeader = panes[0];

		foreach (var pane in panes)
		{
			pane.Touched += Lead;
			pane.Moved += () => Follow(pane);
		}
	}

	public void Lead(CodePane pane) => mLeader = pane;

	/// <summary>Lines the other panes up with the leader again, as after the blocks change.</summary>
	public void Refresh() => Follow(mLeader);

	private void Follow(CodePane pane)
	{
		if (mbFollowing || !ReferenceEquals(pane, mLeader) || !pane.IsEffectivelyVisible || pane.ViewHeight <= 0)
		{
			return;
		}

		mbFollowing = true;

		try
		{
			var from = Array.IndexOf(mPanes, pane);
			var half = pane.ViewHeight / 2;
			var offset = pane.Offset;
			var left = pane.MaxOffset - offset;
			var anchor = pane.MaxOffset <= 0 ? 0
				: pane.MaxOffset < pane.ViewHeight ? offset / pane.MaxOffset * pane.ViewHeight
				: offset < half ? offset
				: left < half ? pane.ViewHeight - left
				: half;
			var line = pane.LineAt(offset + anchor);

			for (var to = 0; to < mPanes.Length; to++)
			{
				var other = mPanes[to];

				if (to != from && other.IsEffectivelyVisible)
				{
					other.Scroll(pane.View.HorizontalOffset, other.TopOf(mMap(from, to, line)) - anchor);
				}
			}
		}
		finally
		{
			mbFollowing = false;
		}
	}

	/// <summary>Maps a line through matching runs of lines, spreading a run evenly over its counterpart.</summary>
	public static double Map(IReadOnlyList<(int FromStart, int FromCount, int ToStart, int ToCount)> runs, double line)
	{
		foreach (var (from_start, from_count, to_start, to_count) in runs)
		{
			if (line < from_start + from_count)
			{
				return from_count == to_count
					? to_start + line - from_start
					: to_start + Math.Max(0, line - from_start) / from_count * to_count;
			}
		}

		return runs.Count == 0 ? line : line - (runs[^1].FromStart + runs[^1].FromCount) + runs[^1].ToStart + runs[^1].ToCount;
	}
}
