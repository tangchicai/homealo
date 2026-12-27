using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;

namespace Homealo.UI.Views;

public partial class VideoPageView : UserControl
{
    private bool? _lastCompact;

    public VideoPageView()
    {
        InitializeComponent();
        SizeChanged += (_, e) => ApplyResponsive(e.NewSize.Width);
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
        RootScroll.Padding = isCompact ? new Thickness(12) : new Thickness(20);

        ResponsiveLayoutHelper.ApplyTwoPaneOrStack(HeaderGrid, HeaderTitlePanel, HeaderControlsPanel, isCompact, "*,Auto", 12, 10);
        ResponsiveLayoutHelper.ApplyTwoPaneOrStack(LocalSourceGrid, LocalFolderInput, LocalFolderActions, isCompact, "*,Auto", 8, 8);
        ResponsiveLayoutHelper.ApplyTwoPaneOrStack(RemoteSourceGrid, RemoteHostInput, RemoteConnectButton, isCompact, "*,Auto", 10, 8);
        ResponsiveLayoutHelper.ApplyTwoPaneOrStack(IisSourceGrid, IisUrlInput, IisActionsPanel, isCompact, "*,Auto", 10, 8);
        ResponsiveLayoutHelper.ApplyTwoPaneOrStack(FilterToolbarGrid, SearchInput, FilterControlsPanel, isCompact, "*,Auto", 10, 8);
        ResponsiveLayoutHelper.ApplyTwoPaneOrStack(FilterOptionsGrid, FilterChecksPanel, CountSummaryLabel, isCompact, "*,Auto", 10, 6);
        ResponsiveLayoutHelper.ApplyTwoPaneOrStack(SeriesHeaderGrid, SeriesTitleBar, SeriesHeaderActions, isCompact, "*,Auto", 12, 8);
        ResponsiveLayoutHelper.ApplyTwoPaneOrStack(SeriesInfoGrid, SeriesPosterBorder, SeriesMetaPanel, isCompact, "Auto,*", 14, 10);

        RemoteConnectButton.HorizontalAlignment = isCompact ? HorizontalAlignment.Stretch : HorizontalAlignment.Left;
        RemoteConnectButton.HorizontalContentAlignment = HorizontalAlignment.Center;
        SeriesPosterBorder.HorizontalAlignment = isCompact ? HorizontalAlignment.Center : HorizontalAlignment.Left;
    }
}
