using Avalonia.Controls;

namespace Homealo.UI.Views;

internal static class ResponsiveLayoutHelper
{
    public const double CompactBreakpoint = 760.0;

    public static bool IsCompactWidth(double width) => width > 0 && width < CompactBreakpoint;

    public static void SetGridLayout(
        Grid grid,
        string columns,
        string rows,
        double columnSpacing,
        double rowSpacing,
        params ReadOnlySpan<(Control Control, int Row, int Column, int RowSpan, int ColumnSpan)> placements)
    {
        grid.ColumnDefinitions = ColumnDefinitions.Parse(columns);
        grid.RowDefinitions = RowDefinitions.Parse(rows);
        grid.ColumnSpacing = columnSpacing;
        grid.RowSpacing = rowSpacing;
        foreach ((Control control, int row, int column, int rowSpan, int columnSpan) in placements)
        {
            Grid.SetRow(control, row);
            Grid.SetColumn(control, column);
            Grid.SetRowSpan(control, rowSpan);
            Grid.SetColumnSpan(control, columnSpan);
        }
    }

    public static void ApplyTwoPaneOrStack(
        Grid grid,
        Control first,
        Control second,
        bool isCompact,
        string wideColumns,
        double wideColumnSpacing = 12,
        double compactRowSpacing = 10,
        string wideRows = "Auto")
    {
        if (isCompact)
        {
            SetGridLayout(
                grid,
                "*",
                "Auto,Auto",
                0,
                compactRowSpacing,
                (first, 0, 0, 1, 1),
                (second, 1, 0, 1, 1));
        }
        else
        {
            SetGridLayout(
                grid,
                wideColumns,
                wideRows,
                wideColumnSpacing,
                0,
                (first, 0, 0, 1, 1),
                (second, 0, 1, 1, 1));
        }
    }
}
