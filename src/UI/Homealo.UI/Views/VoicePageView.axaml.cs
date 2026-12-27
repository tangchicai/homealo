using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Homealo.UI.ViewModels;

namespace Homealo.UI.Views;

public partial class VoicePageView : UserControl
{
    private bool? _lastCompact;

    public VoicePageView()
    {
        InitializeComponent();
        BtnHoldPtt.AddHandler(PointerPressedEvent, OnPttPointerPressed, RoutingStrategies.Tunnel);
        BtnHoldPtt.AddHandler(PointerReleasedEvent, OnPttPointerReleased, RoutingStrategies.Tunnel);
        BtnHoldPtt.AddHandler(PointerCaptureLostEvent, OnPttCaptureLost, RoutingStrategies.Tunnel);
        SizeChanged += (_, e) => ApplyResponsive(e.NewSize.Width);
    }

    private void OnPttPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is VoicePageViewModel vm)
            vm.SetHoldPtt(true);
    }

    private void OnPttPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (DataContext is VoicePageViewModel vm)
            vm.SetHoldPtt(false);
    }

    private void OnPttCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (DataContext is VoicePageViewModel vm)
            vm.SetHoldPtt(false);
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
        RootScroll.Padding = isCompact ? new Thickness(12) : new Thickness(18);

        ResponsiveLayoutHelper.ApplyTwoPaneOrStack(HeaderGrid, HeaderTitlePanel, HeaderRoutePanel, isCompact, "*,Auto", 10, 8);
        ResponsiveLayoutHelper.ApplyTwoPaneOrStack(SlidersGrid, VadSliderPanel, MasterVolPanel, isCompact, "*,*", 20, 10);

        if (isCompact)
        {
            ResponsiveLayoutHelper.SetGridLayout(
                JoinFormGrid,
                "*,*",
                "Auto,Auto,Auto,Auto",
                8,
                8,
                (SignalingUrlInput, 0, 0, 1, 2),
                (RoomNameInput, 1, 0, 1, 1),
                (DisplayNameInput, 1, 1, 1, 1),
                (RoomPskInput, 2, 0, 1, 2),
                (RefreshRoomsButton, 3, 0, 1, 1),
                (JoinLeaveButton, 3, 1, 1, 1));
            RefreshRoomsButton.HorizontalAlignment = HorizontalAlignment.Stretch;
            JoinLeaveButton.HorizontalAlignment = HorizontalAlignment.Stretch;

            ResponsiveLayoutHelper.SetGridLayout(
                AudioDevicesGrid,
                "*",
                "Auto,Auto,Auto",
                0,
                8,
                (CaptureDevicePanel, 0, 0, 1, 1),
                (PlaybackDevicePanel, 1, 0, 1, 1),
                (RefreshDevicesButton, 2, 0, 1, 1));
            RefreshDevicesButton.HorizontalAlignment = HorizontalAlignment.Left;
        }
        else
        {
            ResponsiveLayoutHelper.SetGridLayout(
                JoinFormGrid,
                "1.4*,0.9*,0.8*,0.8*,Auto,Auto",
                "Auto",
                8,
                0,
                (SignalingUrlInput, 0, 0, 1, 1),
                (RoomNameInput, 0, 1, 1, 1),
                (DisplayNameInput, 0, 2, 1, 1),
                (RoomPskInput, 0, 3, 1, 1),
                (RefreshRoomsButton, 0, 4, 1, 1),
                (JoinLeaveButton, 0, 5, 1, 1));
            RefreshRoomsButton.HorizontalAlignment = HorizontalAlignment.Left;
            JoinLeaveButton.HorizontalAlignment = HorizontalAlignment.Left;

            ResponsiveLayoutHelper.SetGridLayout(
                AudioDevicesGrid,
                "*,*,Auto",
                "Auto",
                10,
                0,
                (CaptureDevicePanel, 0, 0, 1, 1),
                (PlaybackDevicePanel, 0, 1, 1, 1),
                (RefreshDevicesButton, 0, 2, 1, 1));
        }
    }
}
