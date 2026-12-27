using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia;

namespace Homealo.Desktop;

internal enum RenderBackendOverride
{
    Auto,
    Software,
    Redirection,
    DirectComposition,
    Gpu
}

internal readonly record struct DisplayAdapterSummary(
    string Description,
    uint VendorId,
    uint DeviceId,
    ulong DedicatedVideoMemoryBytes,
    uint Flags);

internal readonly record struct Win32RenderDecision(
    bool UseSoftwareRedirection,
    string Reason,
    Win32RenderingMode[] RenderingMode,
    Win32CompositionMode[] CompositionMode);

/// <summary>
/// Probes the primary Windows DXGI adapter and RDP session state so virtualized/software GPUs
/// (such as VMware SVGA 3D, VirtualBox, QEMU, or Microsoft Basic Render Driver) automatically
/// avoid unstable WinUIComposition / WS_EX_NOREDIRECTIONBITMAP + ANGLE D3D11 paths that flash
/// transparent/black, while bare-metal physical GPUs keep full hardware-accelerated VSync.
/// </summary>
internal static partial class WindowsGraphicsProbe
{
    private const int SmRemoteSession = 0x1000;
    private const uint DxgiAdapterFlagSoftware = 0x0000_0002;

    // PCI Vendor IDs of known virtualized / software display adapters
    private const uint VendorMicrosoft = 0x1414;
    private const uint VendorVmware = 0x15AD;
    private const uint VendorVirtualBox = 0x80EE;
    private const uint VendorParallels = 0x1AB8;
    private const uint VendorVirtIo = 0x1AF4;
    private const uint VendorQemuBochs = 0x1234;
    private const uint VendorXenCitrix = 0x5853;

    private static readonly Guid IidDxgiFactory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");

    public static RenderBackendOverride ParseOverride(string[] args, string? envValue)
    {
        string? raw = null;
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg.StartsWith("--render-mode=", StringComparison.OrdinalIgnoreCase))
            {
                raw = arg["--render-mode=".Length..];
                break;
            }
            if (string.Equals(arg, "--render-mode", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                raw = args[i + 1];
                break;
            }
        }

        raw ??= envValue;
        if (string.IsNullOrWhiteSpace(raw))
            return RenderBackendOverride.Auto;

        return raw.Trim().ToLowerInvariant() switch
        {
            "software" or "sw" or "cpu" => RenderBackendOverride.Software,
            "redirection" or "redir" => RenderBackendOverride.Redirection,
            "dcomp" or "directcomposition" => RenderBackendOverride.DirectComposition,
            "gpu" or "angle" or "winui" or "hw" => RenderBackendOverride.Gpu,
            _ => RenderBackendOverride.Auto
        };
    }

    public static Win32RenderDecision Decide(
        RenderBackendOverride backendOverride,
        bool isRemoteSession,
        DisplayAdapterSummary? primaryAdapter)
    {
        switch (backendOverride)
        {
            case RenderBackendOverride.Software:
                return new(
                    true,
                    "forced software via override",
                    [Win32RenderingMode.Software],
                    [Win32CompositionMode.RedirectionSurface]);

            case RenderBackendOverride.Redirection:
                return new(
                    false,
                    "forced AngleEgl + RedirectionSurface via override",
                    [Win32RenderingMode.AngleEgl, Win32RenderingMode.Software],
                    [Win32CompositionMode.RedirectionSurface]);

            case RenderBackendOverride.DirectComposition:
                return new(
                    false,
                    "forced AngleEgl + DirectComposition via override",
                    [Win32RenderingMode.AngleEgl, Win32RenderingMode.Software],
                    [Win32CompositionMode.DirectComposition, Win32CompositionMode.RedirectionSurface]);

            case RenderBackendOverride.Gpu:
                return new(
                    false,
                    "forced hardware AngleEgl + WinUIComposition via override",
                    [Win32RenderingMode.AngleEgl, Win32RenderingMode.Software],
                    [Win32CompositionMode.WinUIComposition, Win32CompositionMode.DirectComposition, Win32CompositionMode.RedirectionSurface]);

            default:
                break;
        }

        if (isRemoteSession)
        {
            return new(
                true,
                "RDP/remote session detected",
                [Win32RenderingMode.Software],
                [Win32CompositionMode.RedirectionSurface]);
        }

        if (primaryAdapter is null)
        {
            return new(
                true,
                "no DXGI hardware adapter detected",
                [Win32RenderingMode.Software],
                [Win32CompositionMode.RedirectionSurface]);
        }

        if (IsVirtualOrSoftwareAdapter(primaryAdapter.Value))
        {
            return new(
                true,
                $"virtual/software GPU detected ({primaryAdapter.Value.Description}, 0x{primaryAdapter.Value.VendorId:X4})",
                [Win32RenderingMode.Software],
                [Win32CompositionMode.RedirectionSurface]);
        }

        return new(
            false,
            $"hardware GPU detected ({primaryAdapter.Value.Description}, 0x{primaryAdapter.Value.VendorId:X4})",
            [Win32RenderingMode.AngleEgl, Win32RenderingMode.Software],
            [Win32CompositionMode.WinUIComposition, Win32CompositionMode.DirectComposition, Win32CompositionMode.RedirectionSurface]);
    }

    public static bool IsVirtualOrSoftwareAdapter(DisplayAdapterSummary adapter)
    {
        if ((adapter.Flags & DxgiAdapterFlagSoftware) != 0)
            return true;

        if (adapter.VendorId is VendorVmware or VendorMicrosoft or VendorVirtualBox or VendorParallels or VendorVirtIo or VendorQemuBochs or VendorXenCitrix)
            return true;

        string desc = adapter.Description ?? string.Empty;
        return desc.Contains("VMware", StringComparison.OrdinalIgnoreCase)
            || desc.Contains("SVGA", StringComparison.OrdinalIgnoreCase)
            || desc.Contains("VirtualBox", StringComparison.OrdinalIgnoreCase)
            || desc.Contains("Microsoft Basic Render", StringComparison.OrdinalIgnoreCase)
            || desc.Contains("Parallels", StringComparison.OrdinalIgnoreCase)
            || desc.Contains("VirtIO", StringComparison.OrdinalIgnoreCase)
            || desc.Contains("QXL", StringComparison.OrdinalIgnoreCase)
            || desc.Contains("Citrix", StringComparison.OrdinalIgnoreCase)
            || desc.Contains("Remote Display", StringComparison.OrdinalIgnoreCase);
    }

    public static Win32PlatformOptions CreateWin32Options(string[] args)
    {
        RenderBackendOverride backendOverride = ParseOverride(args, Environment.GetEnvironmentVariable("HOMEALO_RENDER_MODE"));

        bool isRemote = OperatingSystem.IsWindows() && GetSystemMetrics(SmRemoteSession) != 0;
        DisplayAdapterSummary? primary = OperatingSystem.IsWindows() ? TryQueryPrimaryAdapter() : null;

        Win32RenderDecision decision = Decide(backendOverride, isRemote, primary);
        return new Win32PlatformOptions
        {
            RenderingMode = decision.RenderingMode,
            CompositionMode = decision.CompositionMode
        };
    }

    [SupportedOSPlatform("windows")]
    private static unsafe DisplayAdapterSummary? TryQueryPrimaryAdapter()
    {
        nint factory = 0;
        nint adapter = 0;
        try
        {
            Guid iid = IidDxgiFactory1;
            int hr = CreateDXGIFactory1(ref iid, out factory);
            if (hr != 0 || factory == 0)
                return null;

            // IDXGIFactory1 vtable: IUnknown(0..2), IDXGIObject(3..6), IDXGIFactory(7..11), EnumAdapters1 = slot 12
            nint* factoryVtbl = *(nint**)factory;
            var enumAdapters1 = (delegate* unmanaged[Stdcall]<nint, uint, out nint, int>)factoryVtbl[12];
            if (enumAdapters1(factory, 0, out adapter) != 0 || adapter == 0)
                return null;

            // IDXGIAdapter1 vtable: IUnknown(0..2), IDXGIObject(3..6), IDXGIAdapter(7..9), GetDesc1 = slot 10
            nint* adapterVtbl = *(nint**)adapter;
            var getDesc1 = (delegate* unmanaged[Stdcall]<nint, out DxgiAdapterDesc1, int>)adapterVtbl[10];
            if (getDesc1(adapter, out DxgiAdapterDesc1 desc) != 0)
                return null;

            string description = ExtractFixedString(desc.Description, 128);
            return new DisplayAdapterSummary(
                description,
                desc.VendorId,
                desc.DeviceId,
                desc.DedicatedVideoMemory,
                desc.Flags);
        }
        catch
        {
            return null;
        }
        finally
        {
            if (adapter != 0)
            {
                nint* vtbl = *(nint**)adapter;
                ((delegate* unmanaged[Stdcall]<nint, uint>)vtbl[2])(adapter);
            }
            if (factory != 0)
            {
                nint* vtbl = *(nint**)factory;
                ((delegate* unmanaged[Stdcall]<nint, uint>)vtbl[2])(factory);
            }
        }
    }

    private static unsafe string ExtractFixedString(char* buffer, int maxChars)
    {
        int len = 0;
        while (len < maxChars && buffer[len] != '\0')
            len++;
        return new string(buffer, 0, len);
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct DxgiAdapterDesc1
    {
        public fixed char Description[128];
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public nuint DedicatedVideoMemory;
        public nuint DedicatedSystemMemory;
        public nuint SharedSystemMemory;
        public long AdapterLuid;
        public uint Flags;
    }

    [LibraryImport("dxgi.dll")]
    private static partial int CreateDXGIFactory1(ref Guid riid, out nint ppFactory);

    [LibraryImport("user32.dll")]
    private static partial int GetSystemMetrics(int nIndex);
}
