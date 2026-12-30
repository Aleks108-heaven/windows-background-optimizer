using System.Windows;
using System.Windows.Controls;

namespace BgOptimizer.Services;

/// <summary>
/// Where the side panel (the Processes tab's controls and the action log) goes. In a wide window it is a column on the
/// right, so the process list gets the whole height; in a narrow one there is no room beside the list, so it sits
/// underneath with the controls and the log next to each other.
/// </summary>
internal static class SideLayout
{
    public const double WideFrom = 1400;
    public const double SideWidth = 370;
    private const double BottomHeight = 230;
    private const double LogAtLeast = 170;

    public static bool IsWide(double windowWidth) => windowWidth >= WideFrom;

    /// <param name="side">The panel holding <paramref name="controls"/> and <paramref name="log"/>; a child of the window's grid.</param>
    public static void Arrange(Grid side, ScrollViewer controls, FrameworkElement log, bool wide)
    {
        Grid.SetRow(side, wide ? 1 : 2);
        Grid.SetColumn(side, wide ? 1 : 0);
        Grid.SetColumnSpan(side, wide ? 1 : 2);
        side.Width = wide ? SideWidth : double.NaN;
        side.Height = wide ? double.NaN : BottomHeight;
        side.Margin = wide ? new Thickness(10, 0, 0, 0) : new Thickness(0, 10, 0, 0);

        side.RowDefinitions.Clear();
        side.ColumnDefinitions.Clear();
        if (wide)
        {
            side.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            side.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star), MinHeight = LogAtLeast });
        }
        else
        {
            side.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            side.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        }
        Grid.SetRow(log, wide ? 1 : 0);
        Grid.SetColumn(log, wide ? 0 : 1);
        controls.Width = wide ? double.NaN : SideWidth;
        controls.Margin = wide ? new Thickness(0) : new Thickness(0, 0, 10, 0);
        controls.MaxHeight = double.PositiveInfinity;
    }

    /// <summary>In the column, the controls scroll rather than push the log out of the window.</summary>
    public static void Fit(Grid side, ScrollViewer controls, bool wide)
    {
        if (wide && side.ActualHeight > 0) controls.MaxHeight = Math.Max(120, side.ActualHeight - LogAtLeast);
    }
}
