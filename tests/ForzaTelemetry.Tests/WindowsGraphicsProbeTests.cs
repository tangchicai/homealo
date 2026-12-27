using Avalonia;
using Homealo.Desktop;

namespace ForzaTelemetry.Tests;

public sealed class WindowsGraphicsProbeTests
{
    [Test]
    public async Task AutoModeUsesSoftwareRedirectionOnVirtualAndSoftwareAdapters()
    {
        DisplayAdapterSummary vmware = new("VMware SVGA 3D", 0x15AD, 0x0405, 4UL * 1024 * 1024, 0);
        Win32RenderDecision vmwareDecision = WindowsGraphicsProbe.Decide(RenderBackendOverride.Auto, isRemoteSession: false, vmware);
        await Assert.That(vmwareDecision.UseSoftwareRedirection).IsTrue();
        await Assert.That(vmwareDecision.RenderingMode).IsEquivalentTo([Win32RenderingMode.Software]);
        await Assert.That(vmwareDecision.CompositionMode).IsEquivalentTo([Win32CompositionMode.RedirectionSurface]);

        DisplayAdapterSummary warp = new("Microsoft Basic Render Driver", 0x1414, 0x008C, 0, 0x2);
        Win32RenderDecision warpDecision = WindowsGraphicsProbe.Decide(RenderBackendOverride.Auto, isRemoteSession: false, warp);
        await Assert.That(warpDecision.UseSoftwareRedirection).IsTrue();

        DisplayAdapterSummary vbox = new("VirtualBox Graphics Adapter (WDDM)", 0x80EE, 0xBEEF, 128UL * 1024 * 1024, 0);
        Win32RenderDecision vboxDecision = WindowsGraphicsProbe.Decide(RenderBackendOverride.Auto, isRemoteSession: false, vbox);
        await Assert.That(vboxDecision.UseSoftwareRedirection).IsTrue();

        DisplayAdapterSummary missing = new("NVIDIA GeForce RTX 4090", 0x10DE, 0x2684, 24UL * 1024 * 1024 * 1024, 0);
        Win32RenderDecision rdpDecision = WindowsGraphicsProbe.Decide(RenderBackendOverride.Auto, isRemoteSession: true, missing);
        await Assert.That(rdpDecision.UseSoftwareRedirection).IsTrue();
    }

    [Test]
    public async Task AutoModePreservesHardwareAccelerationOnPhysicalGpus()
    {
        DisplayAdapterSummary nvidia = new("NVIDIA GeForce RTX 4080", 0x10DE, 0x2704, 16UL * 1024 * 1024 * 1024, 0);
        Win32RenderDecision nvidiaDecision = WindowsGraphicsProbe.Decide(RenderBackendOverride.Auto, isRemoteSession: false, nvidia);
        await Assert.That(nvidiaDecision.UseSoftwareRedirection).IsFalse();
        await Assert.That(nvidiaDecision.RenderingMode[0]).IsEqualTo(Win32RenderingMode.AngleEgl);
        await Assert.That(nvidiaDecision.CompositionMode[0]).IsEqualTo(Win32CompositionMode.WinUIComposition);

        DisplayAdapterSummary amd = new("AMD Radeon RX 7900 XTX", 0x1002, 0x744C, 24UL * 1024 * 1024 * 1024, 0);
        Win32RenderDecision amdDecision = WindowsGraphicsProbe.Decide(RenderBackendOverride.Auto, isRemoteSession: false, amd);
        await Assert.That(amdDecision.UseSoftwareRedirection).IsFalse();

        DisplayAdapterSummary intel = new("Intel(R) Arc(TM) A770 Graphics", 0x8086, 0x56A0, 16UL * 1024 * 1024 * 1024, 0);
        Win32RenderDecision intelDecision = WindowsGraphicsProbe.Decide(RenderBackendOverride.Auto, isRemoteSession: false, intel);
        await Assert.That(intelDecision.UseSoftwareRedirection).IsFalse();
    }

    [Test]
    public async Task ExplicitCliAndEnvOverridesTakePrecedenceOverAutoDetection()
    {
        DisplayAdapterSummary vmware = new("VMware SVGA 3D", 0x15AD, 0x0405, 4UL * 1024 * 1024, 0);

        await Assert.That(WindowsGraphicsProbe.ParseOverride(["--render-mode=gpu"], "software")).IsEqualTo(RenderBackendOverride.Gpu);
        await Assert.That(WindowsGraphicsProbe.ParseOverride(["--render-mode", "redir"], null)).IsEqualTo(RenderBackendOverride.Redirection);
        await Assert.That(WindowsGraphicsProbe.ParseOverride([], "software")).IsEqualTo(RenderBackendOverride.Software);
        await Assert.That(WindowsGraphicsProbe.ParseOverride([], null)).IsEqualTo(RenderBackendOverride.Auto);

        Win32RenderDecision forcedGpu = WindowsGraphicsProbe.Decide(RenderBackendOverride.Gpu, isRemoteSession: false, vmware);
        await Assert.That(forcedGpu.UseSoftwareRedirection).IsFalse();
        await Assert.That(forcedGpu.RenderingMode[0]).IsEqualTo(Win32RenderingMode.AngleEgl);
        await Assert.That(forcedGpu.CompositionMode[0]).IsEqualTo(Win32CompositionMode.WinUIComposition);

        Win32RenderDecision forcedRedir = WindowsGraphicsProbe.Decide(RenderBackendOverride.Redirection, isRemoteSession: false, vmware);
        await Assert.That(forcedRedir.RenderingMode[0]).IsEqualTo(Win32RenderingMode.AngleEgl);
        await Assert.That(forcedRedir.CompositionMode).IsEquivalentTo([Win32CompositionMode.RedirectionSurface]);
    }
}
