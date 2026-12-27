using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Homealo.UI.ViewModels;

namespace Homealo.UI.Views;

public partial class ForzaPageView : UserControl
{
    private bool? _lastCompact;

    public ForzaPageView()
    {
        InitializeComponent();
        MainDashboardCanvas.RenderMetricsUpdated += OnRenderMetricsUpdated;
        DualPkCanvas.RenderMetricsUpdated += OnRenderMetricsUpdated;
        SizeChanged += (_, e) => ApplyResponsive(e.NewSize.Width);
    }

    private void OnRenderMetricsUpdated(double vsyncFps, double drawFps)
    {
        if (DataContext is ForzaPageViewModel vm)
            vm.UpdateRenderFps(vsyncFps, drawFps);
    }

    private void ApplyResponsive(double width)
    {
        if (width <= 0)
            return;

        bool isCompact = ResponsiveLayoutHelper.IsCompactWidth(width);
        if (_lastCompact == isCompact)
            return;

        _lastCompact = isCompact;
        Classes.Set("compact", isCompact);

        RootScroll.VerticalScrollBarVisibility = isCompact ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
        RootGrid.Margin = isCompact ? new Thickness(10, 8) : new Thickness(14, 12);
        RootGrid.RowDefinitions = RowDefinitions.Parse(isCompact ? "Auto,Auto,Auto,Auto,Auto" : "Auto,Auto,Auto,Auto,*");

        if (isCompact)
        {
            ResponsiveLayoutHelper.SetGridLayout(
                HeaderGrid,
                "*",
                "Auto,Auto,Auto",
                0,
                8,
                (CarIdentityPanel, 0, 0, 1, 1),
                (SessionStripBorder, 1, 0, 1, 1),
                (LiveStatusPanel, 2, 0, 1, 1));
            SessionStripBorder.HorizontalAlignment = HorizontalAlignment.Stretch;
            LiveStatusPanel.HorizontalAlignment = HorizontalAlignment.Left;

            ResponsiveLayoutHelper.SetGridLayout(
                DriverBarGrid,
                "*,Auto",
                "Auto,Auto",
                8,
                8,
                (ModeButtonsPanel, 0, 0, 1, 1),
                (DriverEditButton, 0, 1, 1, 1),
                (DriverSwitcherHost, 1, 0, 1, 2));

            ResponsiveLayoutHelper.SetGridLayout(
                SingleWorkspaceGrid,
                "*",
                "Auto,Auto,Auto",
                0,
                10,
                (MainDashboardCanvas, 0, 0, 1, 1),
                (GMeterView, 1, 0, 1, 1),
                (RightTelemetryPanel, 2, 0, 1, 1));
            MainDashboardCanvas.Height = 460;
            GMeterView.Height = 250;
            RightTelemetryPanel.Height = 400;

            ResponsiveLayoutHelper.SetGridLayout(
                DualPkWorkspaceGrid,
                "*",
                "Auto,Auto",
                0,
                10,
                (DualPkCanvas, 0, 0, 1, 1),
                (DualTrackMap, 1, 0, 1, 1));
            DualPkCanvas.Height = 360;
            DualTrackMap.Height = 280;
        }
        else
        {
            ResponsiveLayoutHelper.SetGridLayout(
                HeaderGrid,
                "*,Auto,Auto",
                "Auto",
                12,
                0,
                (CarIdentityPanel, 0, 0, 1, 1),
                (SessionStripBorder, 0, 1, 1, 1),
                (LiveStatusPanel, 0, 2, 1, 1));
            SessionStripBorder.HorizontalAlignment = HorizontalAlignment.Center;
            LiveStatusPanel.HorizontalAlignment = HorizontalAlignment.Right;

            ResponsiveLayoutHelper.SetGridLayout(
                DriverBarGrid,
                "Auto,*,Auto",
                "Auto",
                10,
                0,
                (ModeButtonsPanel, 0, 0, 1, 1),
                (DriverSwitcherHost, 0, 1, 1, 1),
                (DriverEditButton, 0, 2, 1, 1));

            ResponsiveLayoutHelper.SetGridLayout(
                SingleWorkspaceGrid,
                "248,1.38*,1.02*",
                "*",
                10,
                0,
                (GMeterView, 0, 0, 1, 1),
                (MainDashboardCanvas, 0, 1, 1, 1),
                (RightTelemetryPanel, 0, 2, 1, 1));
            MainDashboardCanvas.Height = double.NaN;
            GMeterView.Height = double.NaN;
            RightTelemetryPanel.Height = double.NaN;

            ResponsiveLayoutHelper.SetGridLayout(
                DualPkWorkspaceGrid,
                "1.35*,0.95*",
                "*",
                10,
                0,
                (DualPkCanvas, 0, 0, 1, 1),
                (DualTrackMap, 0, 1, 1, 1));
            DualPkCanvas.Height = double.NaN;
            DualTrackMap.Height = double.NaN;
        }

        ResponsiveLayoutHelper.ApplyTwoPaneOrStack(ConnectionGrid, RemoteConnectionPanel, HudControlsPanel, isCompact, "*,Auto", 10, 8);
    }
}
