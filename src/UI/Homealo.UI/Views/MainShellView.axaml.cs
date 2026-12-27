using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Platform;
using Homealo.UI.ViewModels;

namespace Homealo.UI.Views;

public partial class MainShellView : UserControl
{
    private IInsetsManager? _insetsManager;
    private bool? _lastCompact;

    public MainShellView()
    {
        InitializeComponent();
        SizeChanged += OnShellSizeChanged;
        AttachedToVisualTree += OnAttachedToVisualTree;
        DetachedFromVisualTree += OnDetachedFromVisualTree;
        DataContextChanged += OnShellDataContextChanged;
    }

    private void OnAttachedToVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (TopLevel.GetTopLevel(this)?.InsetsManager is { } manager)
        {
            _insetsManager = manager;
            _insetsManager.SafeAreaChanged += OnSafeAreaChanged;
            ApplySafeArea(_insetsManager.SafeAreaPadding);
        }

        UpdateCompactLayout(Bounds.Width);
    }

    private void OnDetachedFromVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        if (_insetsManager is not null)
        {
            _insetsManager.SafeAreaChanged -= OnSafeAreaChanged;
            _insetsManager = null;
        }
    }

    private void OnSafeAreaChanged(object? sender, SafeAreaChangedArgs e) => ApplySafeArea(e.SafeAreaPadding);

    private void ApplySafeArea(Thickness padding) => SafeAreaRoot.Padding = padding;

    private void OnShellDataContextChanged(object? sender, EventArgs e)
    {
        if (DataContext is MainShellViewModel vm && _lastCompact is { } isCompact)
            vm.IsCompactLayout = isCompact;
    }

    private void OnShellSizeChanged(object? sender, SizeChangedEventArgs e) => UpdateCompactLayout(e.NewSize.Width);

    private void UpdateCompactLayout(double width)
    {
        if (width <= 0)
            return;

        bool isCompact = ResponsiveLayoutHelper.IsCompactWidth(width);
        if (_lastCompact == isCompact)
            return;

        _lastCompact = isCompact;
        Classes.Set("compact", isCompact);

        if (DataContext is MainShellViewModel vm)
            vm.IsCompactLayout = isCompact;

        if (isCompact)
        {
            BodyGrid.ColumnDefinitions = ColumnDefinitions.Parse("*");
            Grid.SetColumn(WorkspaceHost, 0);
        }
        else
        {
            BodyGrid.ColumnDefinitions = ColumnDefinitions.Parse("210,*");
            Grid.SetColumn(LeftRail, 0);
            Grid.SetColumn(WorkspaceHost, 1);
        }
    }
}
