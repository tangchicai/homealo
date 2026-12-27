using Avalonia;
using Avalonia.Controls;

namespace Homealo.UI.Views;

public partial class ClipboardPageView : UserControl
{
    private bool? _lastCompact;

    public ClipboardPageView()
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

        ResponsiveLayoutHelper.ApplyTwoPaneOrStack(HeaderGrid, HeaderTitlePanel, HeaderActionsPanel, isCompact, "*,Auto", 12, 8);
        ResponsiveLayoutHelper.ApplyTwoPaneOrStack(RemoteSyncGrid, RemoteHostInput, RemoteSyncActions, isCompact, "*,Auto", 10, 8);
        ResponsiveLayoutHelper.ApplyTwoPaneOrStack(ComposerFooterGrid, DraftCharCountLabel, ComposerButtonsPanel, isCompact, "*,Auto", 10, 8);
        ResponsiveLayoutHelper.ApplyTwoPaneOrStack(SearchFilterGrid, SearchInput, FilterControlsPanel, isCompact, "*,Auto", 10, 8);
    }
}
