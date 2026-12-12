// <copyright file="ReadingOrder.cs" company="Wire Copy">
// Licensed under the MIT License. See LICENSE in the repository root.
// </copyright>

namespace WireCopy.Infrastructure.Documents;

/// <summary>
/// The order a person reads the pieces of a slide in, worked out from where each piece
/// sits. A slide is not a column of text: it has columns, cards, a strip of figures over
/// three lists. The rule is the one the eye uses — what sits close together belongs
/// together. The pieces are split along the WIDEST band of empty space first, then each
/// half the same way, so a column's heading stays with the text under it instead of being
/// read across with the headings of the other columns. Between two equally wide gaps,
/// rows win: a grid of cards reads across, then down.
/// </summary>
internal static class ReadingOrder
{
    /// <summary>A vertical gap must beat a horizontal one by this much to be cut first.</summary>
    private const double ColumnsOverRows = 1.1;

    /// <summary>Setting a band of rows aside must open the gap between the columns by this much to show the band was hiding it.</summary>
    private const double ClearlyWider = 1.5;

    /// <summary>
    /// Puts <paramref name="items"/> in reading order. A piece that states no place keeps
    /// the place of the piece before it.
    /// </summary>
    /// <param name="items">The pieces, in the order the file lists them.</param>
    /// <param name="boxOf">Where a piece sits; y grows DOWN the slide.</param>
    /// <param name="overlap">How far two pieces may overlap and still count as apart (frames are drawn looser than their text).</param>
    /// <param name="sameRow">Pieces whose tops are this close stand in one row when nothing else separates them.</param>
    public static List<T> Sort<T>(IReadOnlyList<T> items, Func<T, Box?> boxOf, double overlap, double sameRow)
    {
        var placed = new List<Placed<T>>(items.Count);
        var last = new Box(0, 0, 0, 0);
        for (var i = 0; i < items.Count; i++)
        {
            last = boxOf(items[i]) ?? last;
            placed.Add(new Placed<T>(items[i], last, i));
        }

        var result = new List<T>(items.Count);
        Arrange(placed, result, overlap, sameRow);
        return result;
    }

    private static void Arrange<T>(List<Placed<T>> set, List<T> result, double overlap, double sameRow)
    {
        if (set.Count <= 1)
        {
            result.AddRange(set.Select(p => p.Item));
            return;
        }

        var rows = Cuts(set, p => p.Box.Top, p => p.Box.Bottom, overlap);
        var columns = Cuts(set, p => p.Box.Left, p => p.Box.Right, overlap);
        if (rows.Gaps.Count == 0 && columns.Gaps.Count == 0)
        {
            // Pieces that overlap every way: fall back to rows by top edge, left to right.
            var remaining = set.OrderBy(p => p.Box.Top).ThenBy(p => p.Order).ToList();
            while (remaining.Count > 0)
            {
                var top = remaining[0].Box.Top;
                var row = remaining.Where(p => p.Box.Top - top < sameRow).OrderBy(p => p.Box.Left).ThenBy(p => p.Order).ToList();
                result.AddRange(row.Select(p => p.Item));
                remaining.RemoveAll(row.Contains);
            }

            return;
        }

        var widestRow = Widest(rows);
        var widestColumn = Widest(columns);
        var byColumn = widestColumn.At > 0 && (widestRow.At < 0 || widestColumn.Gap > widestRow.Gap * ColumnsOverRows);
        var sorted = byColumn ? columns.Sorted : rows.Sorted;
        var at = byColumn ? widestColumn.At : widestRow.At;
        if (!byColumn && AroundWidePiece(rows, widestColumn.Gap, overlap) is var around and > 0)
        {
            at = around;
        }

        Arrange(sorted[..at], result, overlap, sameRow);
        Arrange(sorted[at..], result, overlap, sameRow);
    }

    /// <summary>
    /// Columns are often interrupted by something that runs across them — a lead-in line
    /// above, a source line or a row of footnotes beneath. It hides the gap between the
    /// columns, and the widest gap left would cut ACROSS the columns, reading half of each.
    /// So each band of rows is tried in turn: if, with that band set aside, the rest stands
    /// in columns more clearly than in rows, the band is what interrupts them and is cut
    /// off first. Only asked when the slide would otherwise be cut into rows. Returns where
    /// to cut the rows for that, or -1 when no band does this.
    /// </summary>
    private static int AroundWidePiece<T>(CutList<T> rows, double columnGap, double overlap)
    {
        var starts = new List<int> { 0 };
        starts.AddRange(rows.Gaps.Select(g => g.At));
        starts.Add(rows.Sorted.Count);
        var bands = starts.Count - 1;

        // One band at a time, and the first and last together (a lead-in AND a source line).
        var trials = Enumerable.Range(0, bands).Select(i => (First: i, Second: -1)).ToList();
        if (bands >= 3)
        {
            trials.Add((0, bands - 1));
        }

        var best = -1;
        var bestGap = columnGap * ClearlyWider;
        foreach (var (first, second) in trials)
        {
            var rest = rows.Sorted.Where((_, i) => !InBand(i, first) && !InBand(i, second)).ToList();
            if (rest.Count < 2)
            {
                continue;
            }

            var restColumns = Widest(Cuts(rest, p => p.Box.Left, p => p.Box.Right, overlap));
            var restRows = Widest(Cuts(rest, p => p.Box.Top, p => p.Box.Bottom, overlap));
            if (restColumns.At > 0 && restColumns.Gap > bestGap && restColumns.Gap > restRows.Gap * ColumnsOverRows)
            {
                bestGap = restColumns.Gap;
                best = first == 0 ? starts[1] : starts[first];
            }
        }

        return best;

        bool InBand(int index, int band) => band >= 0 && index >= starts[band] && index < starts[band + 1];
    }

    private static (int At, double Gap) Widest<T>(CutList<T> cuts) =>
        cuts.Gaps.Count == 0 ? (-1, 0) : cuts.Gaps.MaxBy(g => g.Gap);

    /// <summary>
    /// Every empty band across the set along one axis: the pieces sorted along it, and for
    /// each band the index its far side starts at and how wide it is.
    /// </summary>
    private static CutList<T> Cuts<T>(List<Placed<T>> set, Func<Placed<T>, double> start, Func<Placed<T>, double> end, double overlap)
    {
        var sorted = set.OrderBy(start).ThenBy(p => p.Order).ToList();
        var gaps = new List<(int At, double Gap)>();
        var reach = end(sorted[0]);
        for (var i = 1; i < sorted.Count; i++)
        {
            var gap = start(sorted[i]) - reach;
            if (gap >= -overlap)
            {
                gaps.Add((i, Math.Max(gap, 0)));
            }

            reach = Math.Max(reach, end(sorted[i]));
        }

        return new CutList<T>(sorted, gaps);
    }

    /// <summary>Where a piece sits. Y grows down the slide.</summary>
    internal readonly record struct Box(double Left, double Top, double Right, double Bottom);

    private sealed record Placed<T>(T Item, Box Box, int Order);

    private sealed record CutList<T>(List<Placed<T>> Sorted, List<(int At, double Gap)> Gaps);
}
