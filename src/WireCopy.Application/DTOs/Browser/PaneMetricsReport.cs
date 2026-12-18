// Licensed under the MIT License. See LICENSE in the repository root.

namespace WireCopy.Application.DTOs.Browser;

/// <summary>
/// What an HTML pane measured on itself after painting (workspace-knw9x.1). The app counts
/// rows from these numbers, so a size changed in the stylesheet is followed without touching
/// the app. Every length is in the pane's own px, so only their ratios matter.
/// </summary>
public sealed record PaneMetricsReport
{
    /// <summary>"launcher" (also every tile screen) or "linktree".</summary>
    public required string Pane { get; init; }

    /// <summary>Echo of <see cref="PaneGeometryEcho.Key"/> from the state the pane painted.</summary>
    public string Key { get; init; } = string.Empty;

    /// <summary>Terminal columns of the state the pane painted.</summary>
    public int Cols { get; init; }

    /// <summary>Terminal rows of the state the pane painted.</summary>
    public int Rows { get; init; }

    /// <summary>Height the grid has when no paging mark is showing.</summary>
    public double GridPx { get; init; }

    /// <summary>What the "more above" mark takes from the grid when it shows.</summary>
    public double MarkTopPx { get; init; }

    /// <summary>What the "more below" mark takes from the grid when it shows.</summary>
    public double MarkBottomPx { get; init; }

    /// <summary>The shortest a row may be drawn.</summary>
    public double RowMinPx { get; init; }

    /// <summary>The tallest a row may be drawn.</summary>
    public double RowMaxPx { get; init; }

    /// <summary>What a section header takes (story list); 0 where there are none.</summary>
    public double SectionPx { get; init; }
}

/// <summary>
/// Sent with a pane's state and echoed back in its <see cref="PaneMetricsReport"/>, so a
/// report is matched to the screen and window size it was measured for.
/// </summary>
public sealed record PaneGeometryEcho
{
    /// <summary>Names what shapes the page around the grid: the screen, its bar, its hint row, the row kind.</summary>
    public required string Key { get; init; }

    public int Cols { get; init; }

    public int Rows { get; init; }
}
