using System.Buffers;

namespace Loaf.Diff;

/// <summary>Diffs two sequences of interned numbers, lines or words.</summary>
internal static class SequenceDiff
{
	/// <summary>Returns the edits that turn a into b, in order, with at least one equal item between any two.</summary>
	/// <param name="id_count">One more than the largest number in either sequence.</param>
	public static List<Edit> Diff(int[] a, int[] b, int id_count, DiffAlgorithm algorithm)
	{
		var edits = new EditList();
		var start = 0;
		var a_end = a.Length;
		var b_end = b.Length;

		while (start < a_end && start < b_end && a[start] == b[start])
		{
			start++;
		}

		while (a_end > start && b_end > start && a[a_end - 1] == b[b_end - 1])
		{
			a_end--;
			b_end--;
		}

		if (start == a_end || start == b_end)
		{
			edits.Add(start, a_end - start, start, b_end - start);
		}
		else if (algorithm == DiffAlgorithm.Histogram)
		{
			new HistogramDiff(a, b, id_count, edits).Run(start, a_end, start, b_end);
		}
		else
		{
			new MyersDiff(a, b, edits).Run(start, a_end, start, b_end);
		}

		return edits.Items;
	}
}

/// <summary>Edits added in order, joining any two with nothing equal between them.</summary>
internal sealed class EditList
{
	public readonly List<Edit> Items = [];

	public void Add(int a_start, int a_count, int b_start, int b_count)
	{
		if (a_count == 0 && b_count == 0)
		{
			return;
		}

		if (Items.Count > 0 && Items[^1] is var last && last.AEnd == a_start && last.BEnd == b_start)
		{
			Items[^1] = last with { ACount = last.ACount + a_count, BCount = last.BCount + b_count };
			return;
		}

		Items.Add(new Edit(a_start, a_count, b_start, b_count));
	}
}

/// <summary>
/// git's histogram diff. It finds the longest run of equal lines built around the line that occurs least often in A,
/// keeps that run, and diffs what is before and after it the same way. Rare lines are the ones people recognise, so
/// blocks line up the way they were written instead of on stray braces and blank lines. Where every common line is
/// too common to anchor on, that part falls back to Myers.
/// </summary>
internal sealed class HistogramDiff
{
	private const int kMaxChain = 64;

	private readonly int[] mA;
	private readonly int[] mB;
	private readonly EditList mEdits;
	private readonly MyersDiff mFallback;

	/// <summary>Per id: how often it occurs in the part of A being diffed, and where first.</summary>
	private readonly int[] mCount;
	private readonly int[] mHead;

	/// <summary>Per position in A: the next position of the same line, or -1.</summary>
	private readonly int[] mNext;

	public HistogramDiff(int[] a, int[] b, int id_count, EditList edits)
	{
		mA = a;
		mB = b;
		mEdits = edits;
		mFallback = new MyersDiff(a, b, edits);
		mCount = new int[id_count];
		mHead = new int[id_count];
		mNext = new int[a.Length];
	}

	public void Run(int a0, int a1, int b0, int b1)
	{
		// Before and after each anchor are diffed in turn, earlier first, so edits come out in order. A stack in place of
		// recursion keeps a long file from running out of it.
		var stack = new Stack<(int A0, int A1, int B0, int B1)>();
		stack.Push((a0, a1, b0, b1));

		while (stack.Count > 0)
		{
			var (s0, s1, t0, t1) = stack.Pop();

			while (s0 < s1 && t0 < t1 && mA[s0] == mB[t0])
			{
				s0++;
				t0++;
			}

			while (s0 < s1 && t0 < t1 && mA[s1 - 1] == mB[t1 - 1])
			{
				s1--;
				t1--;
			}

			if (s0 == s1 || t0 == t1)
			{
				mEdits.Add(s0, s1 - s0, t0, t1 - t0);
				continue;
			}

			switch (FindAnchor(s0, s1, t0, t1, out var anchor))
			{
				case Anchor.Found:
					stack.Push((anchor.AEnd, s1, anchor.BEnd, t1));
					stack.Push((s0, anchor.AStart, t0, anchor.BStart));
					break;
				case Anchor.TooCommon:
					mFallback.Run(s0, s1, t0, t1);
					break;
				default:
					mEdits.Add(s0, s1 - s0, t0, t1 - t0);
					break;
			}
		}
	}

	private enum Anchor
	{
		Found,
		None,
		TooCommon,
	}

	private Anchor FindAnchor(int a0, int a1, int b0, int b1, out Edit anchor)
	{
		for (var index = a1 - 1; index >= a0; index--)
		{
			var id = mA[index];
			mNext[index] = mCount[id] == 0 ? -1 : mHead[id];
			mHead[id] = index;
			mCount[id]++;
		}

		var best_count = kMaxChain + 1;
		var has_common = false;
		var found = false;
		int best_a = 0, best_b = 0, best_length = 0;

		for (var b = b0; b < b1;)
		{
			var b_next = b + 1;
			var id = mB[b];
			var count = mCount[id];

			if (count > 0)
			{
				has_common = true;

				if (count <= best_count)
				{
					for (var a = mHead[id]; ;)
					{
						int as_ = a, bs = b, ae = a + 1, be = b + 1;
						var rarest = count;

						while (as_ > a0 && bs > b0 && mA[as_ - 1] == mB[bs - 1])
						{
							as_--;
							bs--;

							if (rarest > 1)
							{
								rarest = Math.Min(rarest, mCount[mA[as_]]);
							}
						}

						while (ae < a1 && be < b1 && mA[ae] == mB[be])
						{
							if (rarest > 1)
							{
								rarest = Math.Min(rarest, mCount[mA[ae]]);
							}

							ae++;
							be++;
						}

						if (b_next < be)
						{
							b_next = be;
						}

						if (!found || best_length < ae - as_ || rarest < best_count)
						{
							found = true;
							best_a = as_;
							best_b = bs;
							best_length = ae - as_;
							best_count = rarest;
						}

						// The next place the line occurs after this run.
						var next = mNext[a];

						while (next != -1 && next < ae)
						{
							next = mNext[next];
						}

						if (next == -1)
						{
							break;
						}

						a = next;
					}
				}
			}

			b = b_next;
		}

		for (var index = a0; index < a1; index++)
		{
			mCount[mA[index]] = 0;
		}

		anchor = new Edit(best_a, best_length, best_b, best_length);

		if (has_common && best_count > kMaxChain)
		{
			return Anchor.TooCommon;
		}

		return found ? Anchor.Found : Anchor.None;
	}
}

/// <summary>
/// Myers' O(ND) diff in linear space, the shortest edit list: the bisection from diff-match-patch, splitting where the
/// forward and backward searches meet. Past a cost that keeps it fast on pathological input, the part left is taken
/// as replaced whole.
/// </summary>
internal sealed class MyersDiff(int[] a, int[] b, EditList edits)
{
	/// <summary>Roughly how many steps one search may take before giving up.</summary>
	private const long kMaxWork = 200_000_000;

	public void Run(int a0, int a1, int b0, int b1)
	{
		var stack = new Stack<(int A0, int A1, int B0, int B1)>();
		stack.Push((a0, a1, b0, b1));

		while (stack.Count > 0)
		{
			var (s0, s1, t0, t1) = stack.Pop();

			while (s0 < s1 && t0 < t1 && a[s0] == b[t0])
			{
				s0++;
				t0++;
			}

			while (s0 < s1 && t0 < t1 && a[s1 - 1] == b[t1 - 1])
			{
				s1--;
				t1--;
			}

			if (s0 == s1 || t0 == t1 || !Bisect(s0, s1, t0, t1, out var x, out var y)
				|| (x == 0 && y == 0) || (x == s1 - s0 && y == t1 - t0))
			{
				edits.Add(s0, s1 - s0, t0, t1 - t0);
				continue;
			}

			stack.Push((s0 + x, s1, t0 + y, t1));
			stack.Push((s0, s0 + x, t0, t0 + y));
		}
	}

	private bool Bisect(int a0, int a1, int b0, int b1, out int split_x, out int split_y)
	{
		var n = a1 - a0;
		var m = b1 - b0;
		var max_d = (n + m + 1) / 2;
		var limit = (int)Math.Min(max_d, Math.Max(256, kMaxWork / Math.Max(1, n + m)));
		var v_offset = max_d;
		var v_length = 2 * max_d + 2;
		var v1 = ArrayPool<int>.Shared.Rent(v_length);
		var v2 = ArrayPool<int>.Shared.Rent(v_length);

		try
		{
			Array.Fill(v1, -1, 0, v_length);
			Array.Fill(v2, -1, 0, v_length);
			v1[v_offset + 1] = 0;
			v2[v_offset + 1] = 0;
			var delta = n - m;
			var front = (delta & 1) != 0;
			int k1_start = 0, k1_end = 0, k2_start = 0, k2_end = 0;

			for (var d = 0; d < limit; d++)
			{
				for (var k1 = -d + k1_start; k1 <= d - k1_end; k1 += 2)
				{
					var k1_offset = v_offset + k1;
					var x1 = k1 == -d || (k1 != d && v1[k1_offset - 1] < v1[k1_offset + 1])
						? v1[k1_offset + 1]
						: v1[k1_offset - 1] + 1;
					var y1 = x1 - k1;

					while (x1 < n && y1 < m && a[a0 + x1] == b[b0 + y1])
					{
						x1++;
						y1++;
					}

					v1[k1_offset] = x1;

					if (x1 > n)
					{
						k1_end += 2;
					}
					else if (y1 > m)
					{
						k1_start += 2;
					}
					else if (front)
					{
						var k2_offset = v_offset + delta - k1;

						if (k2_offset >= 0 && k2_offset < v_length && v2[k2_offset] != -1 && x1 >= n - v2[k2_offset])
						{
							split_x = x1;
							split_y = y1;
							return true;
						}
					}
				}

				for (var k2 = -d + k2_start; k2 <= d - k2_end; k2 += 2)
				{
					var k2_offset = v_offset + k2;
					var x2 = k2 == -d || (k2 != d && v2[k2_offset - 1] < v2[k2_offset + 1])
						? v2[k2_offset + 1]
						: v2[k2_offset - 1] + 1;
					var y2 = x2 - k2;

					while (x2 < n && y2 < m && a[a1 - 1 - x2] == b[b1 - 1 - y2])
					{
						x2++;
						y2++;
					}

					v2[k2_offset] = x2;

					if (x2 > n)
					{
						k2_end += 2;
					}
					else if (y2 > m)
					{
						k2_start += 2;
					}
					else if (!front)
					{
						var k1_offset = v_offset + delta - k2;

						if (k1_offset >= 0 && k1_offset < v_length && v1[k1_offset] != -1)
						{
							var x1 = v1[k1_offset];
							var y1 = v_offset + x1 - k1_offset;

							if (x1 >= n - x2)
							{
								split_x = x1;
								split_y = y1;
								return true;
							}
						}
					}
				}
			}
		}
		finally
		{
			ArrayPool<int>.Shared.Return(v1);
			ArrayPool<int>.Shared.Return(v2);
		}

		split_x = 0;
		split_y = 0;
		return false;
	}
}
