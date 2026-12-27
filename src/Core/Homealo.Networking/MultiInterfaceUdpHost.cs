using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Homealo.Networking;

public static class SocketInterfaceBinding
{
    // Windows Winsock2 IP_UNICAST_IF (ws2ipdef.h)
    private const SocketOptionName WindowsIpUnicastIf = (SocketOptionName)31;
    // Linux SO_BINDTODEVICE (asm-generic/socket.h)
    private const SocketOptionName LinuxSoBindToDevice = (SocketOptionName)25;

    public static void BindToAdapter(Socket socket, IPAddress localIp, int port, int interfaceIndex, string? interfaceName = null)
    {
        ArgumentNullException.ThrowIfNull(socket);
        ArgumentNullException.ThrowIfNull(localIp);

        socket.Bind(new IPEndPoint(localIp, port));
        TryPinOutboundInterface(socket, localIp, interfaceIndex, interfaceName);
    }

    public static bool TryPinOutboundInterface(Socket socket, IPAddress localIp, int interfaceIndex, string? interfaceName = null)
    {
        if (IPAddress.IsLoopback(localIp) || localIp.Equals(IPAddress.Any))
            return false;

        try
        {
            if (OperatingSystem.IsWindows() && interfaceIndex > 0)
            {
                // IP_UNICAST_IF expects interface index in network byte order for IPv4
                int networkOrderIndex = IPAddress.HostToNetworkOrder(interfaceIndex);
                socket.SetSocketOption(SocketOptionLevel.IP, WindowsIpUnicastIf, networkOrderIndex);
                return true;
            }

            if (OperatingSystem.IsLinux() && !OperatingSystem.IsAndroid() && !string.IsNullOrWhiteSpace(interfaceName))
            {
                byte[] nameBytes = Encoding.ASCII.GetBytes(interfaceName + '\0');
                socket.SetSocketOption(SocketOptionLevel.Socket, LinuxSoBindToDevice, nameBytes);
                return true;
            }
        }
        catch
        {
            // Graceful fallback when running without CAP_NET_BIND_SERVICE/CAP_NET_RAW on Linux
        }

        return false;
    }
}

public readonly record struct BoundUdpEndpoint(IPAddress LocalAddress, int Port, int InterfaceIndex, string InterfaceName);

public readonly record struct UdpDatagramReceived(
    ReadOnlyMemory<byte> Payload,
    IPEndPoint RemoteEndPoint,
    BoundUdpEndpoint LocalEndpoint);

/// <summary>
/// Multi-homed UDP listener binding one explicit socket per (Local IPv4, Port) pair
/// so replies always exit through the exact receiving adapter and never leak into sing-box ProxyTun.
/// </summary>
public sealed class MultiInterfaceUdpHost : IAsyncDisposable
{
    private sealed class BoundSocketEntry(Socket socket, BoundUdpEndpoint endpoint)
    {
        public Socket Socket { get; } = socket;
        public BoundUdpEndpoint Endpoint { get; } = endpoint;
    }

    private readonly ConcurrentDictionary<(IPAddress Address, int Port), BoundSocketEntry> _sockets = new();
    private readonly List<Task> _receiveLoops = [];
    private CancellationTokenSource? _cts;
    private bool _disposed;

    public IReadOnlyList<BoundUdpEndpoint> ActiveEndpoints => [.. _sockets.Values.Select(static s => s.Endpoint)];

    public int Start(
        IReadOnlyList<NetworkAdapterInfo> bindAdapters,
        IReadOnlyList<int> ports,
        Action<UdpDatagramReceived> onDatagram,
        Action<string>? onWarning = null,
        int receiveBufferSize = 1024 * 1024,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(bindAdapters);
        ArgumentNullException.ThrowIfNull(ports);
        ArgumentNullException.ThrowIfNull(onDatagram);

        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var seenPairs = new HashSet<(IPAddress, int)>();
        int boundCount = 0;

        foreach (NetworkAdapterInfo adapter in bindAdapters)
        {
            // Never bind business UDP listeners onto a proxy TUN (sing-box / Clash)
            if (!adapter.IsUp || adapter.Kind == NetworkAdapterKind.ProxyTun)
                continue;

            foreach (int requestedPort in ports)
            {
                if (requestedPort != 0 && !seenPairs.Add((adapter.IPv4Address, requestedPort)))
                    continue;

                Socket? socket = null;
                try
                {
                    socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp)
                    {
                        ReceiveBufferSize = receiveBufferSize
                    };
                    SocketInterfaceBinding.BindToAdapter(socket, adapter.IPv4Address, requestedPort, adapter.InterfaceIndex, adapter.Name);

                    if (socket.LocalEndPoint is not IPEndPoint actualEp)
                    {
                        socket.Dispose();
                        continue;
                    }

                    var boundEp = new BoundUdpEndpoint(actualEp.Address, actualEp.Port, adapter.InterfaceIndex, adapter.Name);
                    var entry = new BoundSocketEntry(socket, boundEp);
                    _sockets[(boundEp.LocalAddress, boundEp.Port)] = entry;
                    _receiveLoops.Add(RunReceiveLoopAsync(entry, onDatagram, _cts.Token));
                    boundCount++;
                }
                catch (SocketException ex)
                {
                    onWarning?.Invoke($"UDP 绑定 {adapter.IPv4Address}:{requestedPort} ({adapter.Name}) 失败: {ex.SocketErrorCode}");
                    socket?.Dispose();
                }
                catch (Exception ex)
                {
                    onWarning?.Invoke($"UDP 绑定 {adapter.IPv4Address}:{requestedPort} 异常: {ex.Message}");
                    socket?.Dispose();
                }
            }
        }

        return boundCount;
    }

    public async ValueTask<bool> SendFromAsync(IPAddress localAddress, int localPort, IPEndPoint remoteEndPoint, ReadOnlyMemory<byte> payload, CancellationToken ct = default)
    {
        if (!_sockets.TryGetValue((localAddress, localPort), out BoundSocketEntry? entry))
            return false;

        await entry.Socket.SendToAsync(payload, SocketFlags.None, remoteEndPoint, ct);
        return true;
    }

    private static async Task RunReceiveLoopAsync(BoundSocketEntry entry, Action<UdpDatagramReceived> onDatagram, CancellationToken ct)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(65536);
        EndPoint anyRemote = new IPEndPoint(IPAddress.Any, 0);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                SocketReceiveFromResult res = await entry.Socket.ReceiveFromAsync(buffer.AsMemory(), SocketFlags.None, anyRemote, ct);
                if (res.ReceivedBytes <= 0 || res.RemoteEndPoint is not IPEndPoint remoteEp)
                    continue;

                onDatagram(new UdpDatagramReceived(buffer.AsMemory().Slice(0, res.ReceivedBytes), remoteEp, entry.Endpoint));
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (SocketException) { }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;
        _disposed = true;

        if (_cts is not null)
            await _cts.CancelAsync();

        foreach (BoundSocketEntry entry in _sockets.Values)
        {
            try { entry.Socket.Dispose(); } catch { }
        }
        _sockets.Clear();

        if (_receiveLoops.Count > 0)
        {
            try { await Task.WhenAll(_receiveLoops).WaitAsync(TimeSpan.FromSeconds(1)); } catch { }
            _receiveLoops.Clear();
        }

        _cts?.Dispose();
        _cts = null;
    }
}
