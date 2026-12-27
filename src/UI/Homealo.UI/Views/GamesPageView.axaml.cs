using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;

namespace Homealo.UI.Views;

public partial class GamesPageView : UserControl
{
    private bool? _lastCompact;

    public GamesPageView()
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

        RootScroll.VerticalScrollBarVisibility = isCompact ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
        RootGrid.Margin = isCompact ? new Thickness(10) : new Thickness(14);
        RootGrid.RowDefinitions = RowDefinitions.Parse(isCompact ? "Auto,Auto" : "Auto,*");
        PluginExtBadge.IsVisible = !isCompact;

        ResponsiveLayoutHelper.ApplyTwoPaneOrStack(HubHeaderGrid, GamesTilesPanel, ModeSelectPanel, isCompact, "*,Auto", 12, 8);
        ResponsiveLayoutHelper.ApplyTwoPaneOrStack(BottomPlayerGrid, BottomPlayerIdentity, BoardActionsPanel, isCompact, "*,Auto", 10, 8);

        if (isCompact)
        {
            ResponsiveLayoutHelper.SetGridLayout(
                SinglePlayerBarGrid,
                "*,Auto",
                "Auto,Auto,Auto",
                8,
                8,
                (HumanSideCombo, 0, 0, 1, 1),
                (OpponentLevelPanel, 0, 1, 1, 1),
                (OpponentSlider, 1, 0, 1, 2),
                (AssistLevelBadge, 2, 0, 1, 1),
                (AutoAssistCheck, 2, 1, 1, 1));
            HumanSideCombo.HorizontalAlignment = HorizontalAlignment.Stretch;

            ResponsiveLayoutHelper.SetGridLayout(
                OnlineBarGrid,
                "*,*",
                "Auto,Auto,Auto",
                8,
                8,
                (OnlineHostInput, 0, 0, 1, 2),
                (OnlineRoomInput, 1, 0, 1, 1),
                (OnlineNameInput, 1, 1, 1, 1),
                (OnlineRoleCombo, 2, 0, 1, 1),
                (OnlineConnectBtn, 2, 1, 1, 1));
            OnlineConnectBtn.HorizontalAlignment = HorizontalAlignment.Stretch;

            ResponsiveLayoutHelper.SetGridLayout(
                ArenaGrid,
                "*",
                "Auto,Auto",
                0,
                10,
                (BoardColumn, 0, 0, 1, 1),
                (RightTabsCard, 1, 0, 1, 1));
            BoardColumn.RowDefinitions = RowDefinitions.Parse("Auto,Auto,Auto");
            XiangqiBoard.Height = 385;
            RightTabsCard.Height = 460;
        }
        else
        {
            ResponsiveLayoutHelper.SetGridLayout(
                SinglePlayerBarGrid,
                "Auto,Auto,*,Auto,Auto",
                "Auto",
                10,
                0,
                (HumanSideCombo, 0, 0, 1, 1),
                (OpponentLevelPanel, 0, 1, 1, 1),
                (OpponentSlider, 0, 2, 1, 1),
                (AssistLevelBadge, 0, 3, 1, 1),
                (AutoAssistCheck, 0, 4, 1, 1));
            HumanSideCombo.HorizontalAlignment = HorizontalAlignment.Left;

            ResponsiveLayoutHelper.SetGridLayout(
                OnlineBarGrid,
                "*,140,120,105,Auto",
                "Auto",
                8,
                0,
                (OnlineHostInput, 0, 0, 1, 1),
                (OnlineRoomInput, 0, 1, 1, 1),
                (OnlineNameInput, 0, 2, 1, 1),
                (OnlineRoleCombo, 0, 3, 1, 1),
                (OnlineConnectBtn, 0, 4, 1, 1));
            OnlineConnectBtn.HorizontalAlignment = HorizontalAlignment.Left;

            ResponsiveLayoutHelper.SetGridLayout(
                ArenaGrid,
                "*,390",
                "*",
                12,
                0,
                (BoardColumn, 0, 0, 1, 1),
                (RightTabsCard, 0, 1, 1, 1));
            BoardColumn.RowDefinitions = RowDefinitions.Parse("Auto,*,Auto");
            XiangqiBoard.Height = double.NaN;
            RightTabsCard.Height = double.NaN;
        }
    }
}
