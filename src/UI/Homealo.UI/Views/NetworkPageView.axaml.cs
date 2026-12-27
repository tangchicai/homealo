using Avalonia;
using Avalonia.Controls;

namespace Homealo.UI.Views;

public partial class NetworkPageView : UserControl
{
    private bool? _lastCompact;

    public NetworkPageView()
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

        ResponsiveLayoutHelper.ApplyTwoPaneOrStack(BannerHeaderGrid, BannerTitlePanel, BannerActionsPanel, isCompact, "*,Auto", 12, 10);
        ResponsiveLayoutHelper.ApplyTwoPaneOrStack(BannerStatusGrid, BannerStatusText, BannerManagedCountText, isCompact, "*,Auto", 10, 4);
        ResponsiveLayoutHelper.ApplyTwoPaneOrStack(BottomSettingsGrid, SingBoxCard, GlobalSwitchesCard, isCompact, "1.3*,1*", 14, 14);

        if (isCompact)
        {
            ResponsiveLayoutHelper.SetGridLayout(
                PeerFormGrid,
                "*,Auto",
                "Auto,Auto,Auto,Auto",
                8,
                8,
                (PeerNameInput, 0, 0, 1, 2),
                (PeerTunnelIpInput, 1, 0, 1, 2),
                (PeerEndpointInput, 2, 0, 1, 2),
                (PeerBypassCheck, 3, 0, 1, 1),
                (PeerAddButton, 3, 1, 1, 1));
        }
        else
        {
            ResponsiveLayoutHelper.SetGridLayout(
                PeerFormGrid,
                "1.1*,1.2*,1.8*,Auto,Auto",
                "Auto",
                8,
                0,
                (PeerNameInput, 0, 0, 1, 1),
                (PeerTunnelIpInput, 0, 1, 1, 1),
                (PeerEndpointInput, 0, 2, 1, 1),
                (PeerBypassCheck, 0, 3, 1, 1),
                (PeerAddButton, 0, 4, 1, 1));
        }
    }
}
