using System.Net;
using System.Net.NetworkInformation;
using Homealo.Core;

namespace Homealo.Networking;

public sealed record NetworkDiagnosticsSnapshot(
    IReadOnlyList<NetworkAdapterInfo> Adapters,
    NetworkAdapterInfo? PrimaryPhysicalAdapter,
    NetworkAdapterInfo? PrimaryWireGuardAdapter,
    RouteBypassPlan BypassPlan,
    IReadOnlyList<RouteDiagnosisResult> Diagnoses,
    IReadOnlyList<ManagedRouteRecord> ManagedRoutes,
    bool HasProxyTunActive,
    bool AnyHijackedByProxyTun);

/// <summary>
/// High-level facade orchestrating adapter discovery, FakeIP-safe endpoint resolution,
/// live GetBestRoute2 diagnostics, route apply/cleanup, and network hot-plug monitoring.
/// </summary>
public sealed class NetworkCoordinator : IDisposable
{
    private readonly INetworkAdapterProvider _adapterProvider;
    private readonly IRouteManager _routeManager;
    private readonly ManagedRouteStore _managedRouteStore;
    private readonly Lock _debounceLock = new();
    private Timer? _debounceTimer;
    private bool _disposed;

    public IRouteManager RouteManager => _routeManager;
    public ManagedRouteStore ManagedRoutes => _managedRouteStore;

    public event Action? NetworkChanged;

    public NetworkCoordinator(INetworkAdapterProvider adapterProvider, IRouteManager routeManager, ManagedRouteStore managedRouteStore)
    {
        _adapterProvider = adapterProvider;
        _routeManager = routeManager;
        _managedRouteStore = managedRouteStore;

        NetworkChange.NetworkAddressChanged += OnSystemNetworkChanged;
        NetworkChange.NetworkAvailabilityChanged += OnSystemNetworkAvailabilityChanged;
    }

    public async Task<NetworkDiagnosticsSnapshot> InspectAsync(NetworkSettings settings, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<NetworkAdapterInfo> adapters = _adapterProvider.GetAdapters(settings);
        NetworkAdapterInfo? physical = NetworkAdapterClassifier.SelectPrimaryPhysicalAdapter(adapters, settings);
        NetworkAdapterInfo? wg = NetworkAdapterClassifier.SelectPrimaryWireGuardAdapter(adapters, settings);

        var resolvedPeers = new List<ResolvedPeerEndpoint>(settings.WgPeers.Count);
        foreach (WgPeerConfig peer in settings.WgPeers)
        {
            if (!peer.Enabled)
            {
                resolvedPeers.Add(new ResolvedPeerEndpoint(peer, null, null));
                continue;
            }

            if (string.IsNullOrWhiteSpace(peer.WgEndpointHost))
            {
                resolvedPeers.Add(new ResolvedPeerEndpoint(peer, null, null));
                continue;
            }

            EndpointResolutionResult res = await FakeIpSafeDnsResolver.ResolveUnderlayEndpointAsync(
                peer.WgEndpointHost, physical, settings.DirectDnsServers, cancellationToken);
            resolvedPeers.Add(new ResolvedPeerEndpoint(peer, res.ResolvedIp, res.Warning));
        }

        RouteBypassPlan plan = RouteBypassPlanner.BuildPlan(adapters, settings, resolvedPeers);
        var diagnoses = new List<RouteDiagnosisResult>();

        // 1. Diagnose every peer's outer WG endpoint (must exit PhysicalLan, NOT ProxyTun)
        foreach (ResolvedPeerEndpoint item in resolvedPeers)
        {
            if (!item.Peer.Enabled)
                continue;

            string name = string.IsNullOrWhiteSpace(item.Peer.Name) ? item.Peer.WgEndpointHost : item.Peer.Name;
            if (item.EndpointIp is not null)
            {
                diagnoses.Add(RouteDiagnosticsEvaluator.EvaluateTarget(
                    $"{name} · WG 外层 Endpoint",
                    item.EndpointIp,
                    RoutePurpose.WgUnderlayEndpoint,
                    adapters,
                    _routeManager));
            }

            // 2. Diagnose peer's inner WG tunnel IP (must exit WireGuardTun, NOT ProxyTun)
            if (!string.IsNullOrWhiteSpace(item.Peer.WgTunnelIp) &&
                IPAddress.TryParse(item.Peer.WgTunnelIp.Trim(), out IPAddress? wgIp))
            {
                diagnoses.Add(RouteDiagnosticsEvaluator.EvaluateTarget(
                    $"{name} · WG 内网 IP",
                    wgIp,
                    RoutePurpose.WgOverlaySubnet,
                    adapters,
                    _routeManager));
            }
        }

        // Also check each configured WG CIDR sample address if no peers configured yet
        if (diagnoses.Count == 0 && wg is not null)
        {
            diagnoses.Add(RouteDiagnosticsEvaluator.EvaluateTarget(
                $"本机 WG 网卡 ({wg.Name})",
                wg.IPv4Address,
                RoutePurpose.WgOverlaySubnet,
                adapters,
                _routeManager));
        }

        bool hasProxyTun = false;
        foreach (NetworkAdapterInfo a in adapters)
        {
            if (a.IsUp && a.Kind == NetworkAdapterKind.ProxyTun)
            {
                hasProxyTun = true;
                break;
            }
        }

        bool anyHijacked = false;
        foreach (RouteDiagnosisResult d in diagnoses)
        {
            if (d.Status == RouteDiagnosisStatus.HijackedByProxyTun)
            {
                anyHijacked = true;
                break;
            }
        }

        IReadOnlyList<ManagedRouteRecord> managed = _managedRouteStore.Load().Routes;
        return new NetworkDiagnosticsSnapshot(adapters, physical, wg, plan, diagnoses, managed, hasProxyTun, anyHijacked);
    }

    public async Task<RouteApplyResult> ApplyBypassPlanAsync(RouteBypassPlan plan, bool allowElevatedPrompt, CancellationToken cancellationToken = default)
    {
        if (plan.DesiredRoutes.Count == 0)
            return new RouteApplyResult(false, false, 0, 0, ["当前没有需要写入的旁路路由（请先添加好友 WG Endpoint 或确认物理网卡在线）。"]);

        if (_routeManager.CanModifyRoutesDirectly)
            return await _routeManager.ApplyRoutesAsync(plan.DesiredRoutes, _managedRouteStore, cancellationToken);

        if (allowElevatedPrompt && OperatingSystem.IsWindows())
            return await WindowsRouteService.InvokeElevatedHelperAsync("apply", plan.DesiredRoutes, _managedRouteStore, cancellationToken);

        return await _routeManager.ApplyRoutesAsync(plan.DesiredRoutes, _managedRouteStore, cancellationToken);
    }

    public async Task<RouteApplyResult> CleanupBypassRoutesAsync(bool allowElevatedPrompt, CancellationToken cancellationToken = default)
    {
        if (_routeManager.CanModifyRoutesDirectly)
            return await _routeManager.CleanupManagedRoutesAsync(_managedRouteStore, cancellationToken);

        if (allowElevatedPrompt && OperatingSystem.IsWindows())
            return await WindowsRouteService.InvokeElevatedHelperAsync("cleanup", [], _managedRouteStore, cancellationToken);

        return await _routeManager.CleanupManagedRoutesAsync(_managedRouteStore, cancellationToken);
    }

    private void OnSystemNetworkChanged(object? sender, EventArgs e) => ScheduleDebouncedChange();
    private void OnSystemNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e) => ScheduleDebouncedChange();

    private void ScheduleDebouncedChange()
    {
        lock (_debounceLock)
        {
            if (_disposed)
                return;
            _debounceTimer ??= new Timer(_ => NetworkChanged?.Invoke(), null, Timeout.Infinite, Timeout.Infinite);
            _debounceTimer.Change(500, Timeout.Infinite);
        }
    }

    public void Dispose()
    {
        lock (_debounceLock)
        {
            if (_disposed)
                return;
            _disposed = true;
            _debounceTimer?.Dispose();
            _debounceTimer = null;
        }
        NetworkChange.NetworkAddressChanged -= OnSystemNetworkChanged;
        NetworkChange.NetworkAvailabilityChanged -= OnSystemNetworkAvailabilityChanged;
    }
}
