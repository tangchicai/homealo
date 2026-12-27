using System.Diagnostics;
using System.Net;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using Homealo.Core;

namespace Homealo.Networking;

public sealed record BestRouteLookup(bool Success, int InterfaceIndex, string? InterfaceName, IPAddress? NextHop, string? Error);

public interface IRouteInspector
{
    bool SupportsRouteDiagnostics { get; }
    BestRouteLookup QueryBestRoute(IPAddress destination, IReadOnlyList<NetworkAdapterInfo> knownAdapters);
}

public interface IRouteManager : IRouteInspector
{
    bool CanModifyRoutesDirectly { get; }
    bool SupportsElevatedHelper { get; }
    Task<RouteApplyResult> ApplyRoutesAsync(IReadOnlyList<DesiredRouteEntry> desiredRoutes, ManagedRouteStore store, CancellationToken cancellationToken = default);
    Task<RouteApplyResult> CleanupManagedRoutesAsync(ManagedRouteStore store, CancellationToken cancellationToken = default);
}

public sealed class ManagedRouteStore
{
    private readonly string _filePath;
    private readonly Lock _gate = new();

    public string FilePath => _filePath;

    public ManagedRouteStore(string filePath)
    {
        _filePath = filePath;
    }

    public ManagedRouteState Load()
    {
        lock (_gate)
        {
            return AtomicJsonFileStore.LoadOrDefault(_filePath, NetworkingJsonContext.Default.ManagedRouteState, static () => new ManagedRouteState());
        }
    }

    public void Save(ManagedRouteState state)
    {
        lock (_gate)
        {
            AtomicJsonFileStore.Save(_filePath, state, NetworkingJsonContext.Default.ManagedRouteState);
        }
    }
}

public static class RouteDiagnosticsEvaluator
{
    public static RouteDiagnosisResult EvaluateTarget(
        string targetLabel,
        IPAddress targetIp,
        RoutePurpose purpose,
        IReadOnlyList<NetworkAdapterInfo> adapters,
        IRouteInspector inspector)
    {
        NetworkAdapterKind expectedKind = purpose == RoutePurpose.WgUnderlayEndpoint
            ? NetworkAdapterKind.PhysicalLan
            : NetworkAdapterKind.WireGuardTun;

        if (!inspector.SupportsRouteDiagnostics)
        {
            return new RouteDiagnosisResult(
                targetLabel, targetIp.ToString(), purpose, expectedKind,
                0, "不支持", NetworkAdapterKind.Other, "-",
                RouteDiagnosisStatus.Unknown,
                "当前平台不支持直接查询内核路由表，请参考下方 sing-box 排除配置。");
        }

        BestRouteLookup lookup = inspector.QueryBestRoute(targetIp, adapters);
        if (!lookup.Success)
        {
            return new RouteDiagnosisResult(
                targetLabel, targetIp.ToString(), purpose, expectedKind,
                0, "-", NetworkAdapterKind.Other, "-",
                RouteDiagnosisStatus.Unreachable,
                lookup.Error ?? "系统无可达路由");
        }

        NetworkAdapterInfo? matched = null;
        foreach (NetworkAdapterInfo a in adapters)
        {
            if (a.InterfaceIndex > 0 && a.InterfaceIndex == lookup.InterfaceIndex)
            {
                matched = a;
                break;
            }
            if (!string.IsNullOrWhiteSpace(lookup.InterfaceName) &&
                string.Equals(a.Name, lookup.InterfaceName, StringComparison.OrdinalIgnoreCase))
            {
                matched = a;
                break;
            }
        }

        NetworkAdapterKind actualKind = matched?.Kind ?? NetworkAdapterKind.Other;
        string actualName = matched?.Name ?? lookup.InterfaceName ?? $"If#{lookup.InterfaceIndex}";
        string nextHopText = lookup.NextHop?.ToString() ?? "0.0.0.0";

        if (actualKind == NetworkAdapterKind.ProxyTun)
        {
            return new RouteDiagnosisResult(
                targetLabel, targetIp.ToString(), purpose, expectedKind,
                lookup.InterfaceIndex, actualName, actualKind, nextHopText,
                RouteDiagnosisStatus.HijackedByProxyTun,
                $"警告：当前流量命中代理 TUN '{actualName}'，建议一键添加旁路路由！");
        }

        if (actualKind == expectedKind)
        {
            string okText = purpose == RoutePurpose.WgUnderlayEndpoint
                ? $"正常：经物理网卡 '{actualName}' (GW {nextHopText}) 直出，已绕过 sing-box"
                : $"正常：经 WireGuard 网卡 '{actualName}' 直通内网";
            return new RouteDiagnosisResult(
                targetLabel, targetIp.ToString(), purpose, expectedKind,
                lookup.InterfaceIndex, actualName, actualKind, nextHopText,
                RouteDiagnosisStatus.Healthy, okText);
        }

        return new RouteDiagnosisResult(
            targetLabel, targetIp.ToString(), purpose, expectedKind,
            lookup.InterfaceIndex, actualName, actualKind, nextHopText,
            RouteDiagnosisStatus.WrongInterface,
            $"提示：当前命中的是 '{actualName}' ({actualKind})，预期应走 {expectedKind}。");
    }
}

[SupportedOSPlatform("windows")]
public sealed class WindowsRouteService : IRouteManager
{
    public bool SupportsRouteDiagnostics => true;
    public bool CanModifyRoutesDirectly => WindowsIpHelperInterop.IsCurrentProcessElevated();
    public bool SupportsElevatedHelper => true;

    public BestRouteLookup QueryBestRoute(IPAddress destination, IReadOnlyList<NetworkAdapterInfo> knownAdapters)
    {
        WindowsIpHelperInterop.SockAddrInet dst = WindowsIpHelperInterop.SockAddrInet.FromIPv4(destination);
        uint err = WindowsIpHelperInterop.GetBestRoute2(0, 0, 0, in dst, 0, out WindowsIpHelperInterop.MibIpForwardRow2 route, out _);
        if (err != WindowsIpHelperInterop.NoError)
            return new BestRouteLookup(false, 0, null, null, $"GetBestRoute2 错误码: {err}");

        int ifIndex = unchecked((int)route.InterfaceIndex);
        string? name = null;
        foreach (NetworkAdapterInfo a in knownAdapters)
        {
            if (a.InterfaceIndex == ifIndex)
            {
                name = a.Name;
                break;
            }
        }

        return new BestRouteLookup(true, ifIndex, name, route.NextHop.ToIPv4(), null);
    }

    public Task<RouteApplyResult> ApplyRoutesAsync(IReadOnlyList<DesiredRouteEntry> desiredRoutes, ManagedRouteStore store, CancellationToken cancellationToken = default)
    {
        if (!CanModifyRoutesDirectly)
            return Task.FromResult(new RouteApplyResult(false, true, 0, 0, ["修改 Windows 路由表需要管理员权限（可点击提权应用）。"]));

        var messages = new List<string>();
        ManagedRouteState existingState = store.Load();
        var nextRecords = new List<ManagedRouteRecord>();
        int applied = 0;
        int removed = 0;

        var desiredKeySet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (DesiredRouteEntry d in desiredRoutes)
            desiredKeySet.Add($"{d.DestinationIp}/{d.PrefixLength}|{d.NextHop}|{d.InterfaceIndex}");

        // Remove stale managed routes no longer in the desired plan (e.g., friend DDNS IP changed)
        foreach (ManagedRouteRecord old in existingState.Routes)
        {
            string key = $"{old.DestinationIp}/{old.PrefixLength}|{old.NextHop}|{old.InterfaceIndex}";
            if (desiredKeySet.Contains(key))
                continue;

            WindowsIpHelperInterop.MibIpForwardRow2 oldRow = WindowsIpHelperInterop.BuildForwardRow(new DesiredRouteEntry(
                old.DestinationIp, old.PrefixLength, old.NextHop, old.InterfaceIndex, old.InterfaceName, old.Metric, old.Purpose, old.Label));
            uint delErr = WindowsIpHelperInterop.DeleteIpForwardEntry2(in oldRow);
            if (delErr is WindowsIpHelperInterop.NoError or WindowsIpHelperInterop.ErrorNotFound)
            {
                removed++;
                messages.Add($"已移除旧旁路路由 {old.DestinationIp}/{old.PrefixLength}");
            }
        }

        // Apply all desired routes idempotently
        foreach (DesiredRouteEntry entry in desiredRoutes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            WindowsIpHelperInterop.MibIpForwardRow2 row = WindowsIpHelperInterop.BuildForwardRow(entry);
            uint err = WindowsIpHelperInterop.CreateIpForwardEntry2(in row);
            if (err == WindowsIpHelperInterop.ErrorObjectAlreadyExists)
                err = WindowsIpHelperInterop.SetIpForwardEntry2(in row);

            if (err == WindowsIpHelperInterop.NoError)
            {
                applied++;
                nextRecords.Add(new ManagedRouteRecord(
                    entry.DestinationIp, entry.PrefixLength, entry.NextHop,
                    entry.InterfaceIndex, entry.InterfaceName, entry.Metric,
                    entry.Purpose, entry.Label, DateTimeOffset.UtcNow));
                messages.Add($"已写入路由 {entry.DestinationCidr} -> {entry.NextHop} ({entry.InterfaceName}, Metric {entry.Metric})");
            }
            else
            {
                messages.Add($"写入路由 {entry.DestinationCidr} 失败 (Win32 错误码 {err})");
            }
        }

        store.Save(new ManagedRouteState { Routes = nextRecords });
        return Task.FromResult(new RouteApplyResult(applied == desiredRoutes.Count, false, applied, removed, messages));
    }

    public Task<RouteApplyResult> CleanupManagedRoutesAsync(ManagedRouteStore store, CancellationToken cancellationToken = default)
    {
        if (!CanModifyRoutesDirectly)
            return Task.FromResult(new RouteApplyResult(false, true, 0, 0, ["清理 Windows 路由表需要管理员权限（可点击提权清理）。"]));

        ManagedRouteState state = store.Load();
        var messages = new List<string>();
        var remaining = new List<ManagedRouteRecord>();
        int removed = 0;

        foreach (ManagedRouteRecord rec in state.Routes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            WindowsIpHelperInterop.MibIpForwardRow2 row = WindowsIpHelperInterop.BuildForwardRow(new DesiredRouteEntry(
                rec.DestinationIp, rec.PrefixLength, rec.NextHop, rec.InterfaceIndex, rec.InterfaceName, rec.Metric, rec.Purpose, rec.Label));
            uint err = WindowsIpHelperInterop.DeleteIpForwardEntry2(in row);
            if (err is WindowsIpHelperInterop.NoError or WindowsIpHelperInterop.ErrorNotFound)
            {
                removed++;
                messages.Add($"已清理路由 {rec.DestinationIp}/{rec.PrefixLength} ({rec.Label})");
            }
            else
            {
                remaining.Add(rec);
                messages.Add($"清理路由 {rec.DestinationIp}/{rec.PrefixLength} 失败 (Win32 错误码 {err})");
            }
        }

        store.Save(new ManagedRouteState { Routes = remaining });
        if (state.Routes.Count == 0)
            messages.Add("当前没有由 Homealo 写入的托管路由。");

        return Task.FromResult(new RouteApplyResult(remaining.Count == 0, false, 0, removed, messages));
    }

    /// <summary>
    /// Runs the current executable with UAC ("runas") and --route-op to apply/cleanup routes on demand
    /// without running the whole GUI app permanently elevated.
    /// </summary>
    public static async Task<RouteApplyResult> InvokeElevatedHelperAsync(
        string action,
        IReadOnlyList<DesiredRouteEntry> routes,
        ManagedRouteStore store,
        CancellationToken cancellationToken = default)
    {
        string? exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
            return new RouteApplyResult(false, true, 0, 0, ["无法定位当前可执行文件路径以发起提权操作。"]);

        string tempFile = Path.Combine(Path.GetTempPath(), $"homealo-route-op-{Guid.NewGuid():N}.json");
        var payload = new RouteOperationFilePayload
        {
            Action = action,
            ManagedRoutesPath = store.FilePath,
            Routes = [.. routes]
        };
        AtomicJsonFileStore.Save(tempFile, payload, NetworkingJsonContext.Default.RouteOperationFilePayload);

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = $"--route-op \"{tempFile}\"",
                UseShellExecute = true,
                Verb = "runas"
            };

            using Process? proc = Process.Start(psi);
            if (proc is null)
                return new RouteApplyResult(false, true, 0, 0, ["未能拉起提权路由助手进程。"]);

            await proc.WaitForExitAsync(cancellationToken);
            bool ok = proc.ExitCode == 0;
            return new RouteApplyResult(
                ok,
                false,
                ok && action == "apply" ? routes.Count : 0,
                ok && action == "cleanup" ? 1 : 0,
                [ok ? "已通过 UAC 提权助手完成路由操作。" : $"提权路由助手退出码: {proc.ExitCode}"]);
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return new RouteApplyResult(false, true, 0, 0, ["用户取消了 UAC 管理员授权。"]);
        }
        catch (Exception ex)
        {
            return new RouteApplyResult(false, true, 0, 0, [$"提权路由操作失败: {ex.Message}"]);
        }
        finally
        {
            try { File.Delete(tempFile); } catch { }
        }
    }

    public static async Task<int> ExecuteRouteOpPayloadAsync(string payloadFilePath)
    {
        RouteOperationFilePayload? payload = AtomicJsonFileStore.LoadOrDefault(
            payloadFilePath,
            NetworkingJsonContext.Default.RouteOperationFilePayload,
            static () => new RouteOperationFilePayload());

        if (string.IsNullOrWhiteSpace(payload.ManagedRoutesPath))
            return 2;

        var service = new WindowsRouteService();
        var store = new ManagedRouteStore(payload.ManagedRoutesPath);
        RouteApplyResult result = payload.Action.Equals("cleanup", StringComparison.OrdinalIgnoreCase)
            ? await service.CleanupManagedRoutesAsync(store)
            : await service.ApplyRoutesAsync(payload.Routes, store);
        return result.Success ? 0 : 1;
    }
}

[SupportedOSPlatform("linux")]
public sealed partial class LinuxRouteService : IRouteManager
{
    [GeneratedRegex(@"\bdev\s+(?<dev>\S+)", RegexOptions.CultureInvariant)]
    private static partial Regex DevRegex();

    [GeneratedRegex(@"\bvia\s+(?<via>\d+\.\d+\.\d+\.\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex ViaRegex();

    public bool SupportsRouteDiagnostics => true;
    public bool CanModifyRoutesDirectly => Environment.IsPrivilegedProcess;
    public bool SupportsElevatedHelper => true;

    public BestRouteLookup QueryBestRoute(IPAddress destination, IReadOnlyList<NetworkAdapterInfo> knownAdapters)
    {
        try
        {
            var psi = new ProcessStartInfo("ip", $"route get {destination}")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            using Process? proc = Process.Start(psi);
            if (proc is null)
                return new BestRouteLookup(false, 0, null, null, "无法启动 ip 命令");

            string output = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(1500);
            if (proc.ExitCode != 0)
                return new BestRouteLookup(false, 0, null, null, proc.StandardError.ReadToEnd().Trim());

            Match devMatch = DevRegex().Match(output);
            Match viaMatch = ViaRegex().Match(output);
            string? devName = devMatch.Success ? devMatch.Groups["dev"].Value : null;
            IPAddress? via = viaMatch.Success && IPAddress.TryParse(viaMatch.Groups["via"].Value, out IPAddress? parsedVia) ? parsedVia : IPAddress.Any;

            int ifIndex = 0;
            if (!string.IsNullOrWhiteSpace(devName))
            {
                foreach (NetworkAdapterInfo a in knownAdapters)
                {
                    if (string.Equals(a.Name, devName, StringComparison.OrdinalIgnoreCase))
                    {
                        ifIndex = a.InterfaceIndex;
                        break;
                    }
                }
            }

            return new BestRouteLookup(true, ifIndex, devName, via, null);
        }
        catch (Exception ex)
        {
            return new BestRouteLookup(false, 0, null, null, ex.Message);
        }
    }

    public async Task<RouteApplyResult> ApplyRoutesAsync(IReadOnlyList<DesiredRouteEntry> desiredRoutes, ManagedRouteStore store, CancellationToken cancellationToken = default)
    {
        var messages = new List<string>();
        var appliedRecords = new List<ManagedRouteRecord>();
        int applied = 0;

        foreach (DesiredRouteEntry entry in desiredRoutes)
        {
            string args = entry.NextHop == "0.0.0.0"
                ? $"route replace {entry.DestinationCidr} dev {entry.InterfaceName} metric {entry.Metric}"
                : $"route replace {entry.DestinationCidr} via {entry.NextHop} dev {entry.InterfaceName} metric {entry.Metric}";

            (bool ok, string err) = await RunIpAsync(args, cancellationToken);
            if (ok)
            {
                applied++;
                appliedRecords.Add(new ManagedRouteRecord(
                    entry.DestinationIp, entry.PrefixLength, entry.NextHop,
                    entry.InterfaceIndex, entry.InterfaceName, entry.Metric,
                    entry.Purpose, entry.Label, DateTimeOffset.UtcNow));
                messages.Add($"已应用 Linux 路由: {args}");
            }
            else
            {
                messages.Add($"Linux 路由失败 ({args}): {err}");
            }
        }

        store.Save(new ManagedRouteState { Routes = appliedRecords });
        return new RouteApplyResult(applied == desiredRoutes.Count, !CanModifyRoutesDirectly && applied == 0, applied, 0, messages);
    }

    public async Task<RouteApplyResult> CleanupManagedRoutesAsync(ManagedRouteStore store, CancellationToken cancellationToken = default)
    {
        ManagedRouteState state = store.Load();
        var messages = new List<string>();
        var remaining = new List<ManagedRouteRecord>();
        int removed = 0;

        foreach (ManagedRouteRecord rec in state.Routes)
        {
            string args = $"route del {rec.DestinationIp}/{rec.PrefixLength} dev {rec.InterfaceName}";
            (bool ok, string err) = await RunIpAsync(args, cancellationToken);
            if (ok || err.Contains("No such process", StringComparison.OrdinalIgnoreCase))
            {
                removed++;
                messages.Add($"已清理 Linux 路由 {rec.DestinationIp}/{rec.PrefixLength}");
            }
            else
            {
                remaining.Add(rec);
                messages.Add($"清理失败: {err}");
            }
        }

        store.Save(new ManagedRouteState { Routes = remaining });
        return new RouteApplyResult(remaining.Count == 0, false, 0, removed, messages);
    }

    private async Task<(bool Ok, string Error)> RunIpAsync(string ipArgs, CancellationToken ct)
    {
        string file = CanModifyRoutesDirectly ? "ip" : "pkexec";
        string args = CanModifyRoutesDirectly ? ipArgs : $"ip {ipArgs}";
        try
        {
            var psi = new ProcessStartInfo(file, args)
            {
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                UseShellExecute = false
            };
            using Process? proc = Process.Start(psi);
            if (proc is null)
                return (false, $"无法启动 {file}");
            string stderr = await proc.StandardError.ReadToEndAsync(ct);
            await proc.WaitForExitAsync(ct);
            return (proc.ExitCode == 0, stderr.Trim());
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }
}

public sealed class FallbackRouteService : IRouteManager
{
    public bool SupportsRouteDiagnostics => false;
    public bool CanModifyRoutesDirectly => false;
    public bool SupportsElevatedHelper => false;

    public BestRouteLookup QueryBestRoute(IPAddress destination, IReadOnlyList<NetworkAdapterInfo> knownAdapters) =>
        new(false, 0, null, null, "当前平台不支持系统路由查询");

    public Task<RouteApplyResult> ApplyRoutesAsync(IReadOnlyList<DesiredRouteEntry> desiredRoutes, ManagedRouteStore store, CancellationToken cancellationToken = default) =>
        Task.FromResult(new RouteApplyResult(false, false, 0, 0, ["Android / 非桌面平台请使用下方 sing-box 排除规则与分应用代理绕过。"]));

    public Task<RouteApplyResult> CleanupManagedRoutesAsync(ManagedRouteStore store, CancellationToken cancellationToken = default) =>
        Task.FromResult(new RouteApplyResult(true, false, 0, 0, ["无需清理系统路由。"]));
}

public static class RouteServiceFactory
{
    public static IRouteManager CreateDefault()
    {
        if (OperatingSystem.IsWindows())
            return new WindowsRouteService();
        if (OperatingSystem.IsLinux() && !OperatingSystem.IsAndroid())
            return new LinuxRouteService();
        return new FallbackRouteService();
    }
}
