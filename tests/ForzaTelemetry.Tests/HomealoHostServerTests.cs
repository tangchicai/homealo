using System.Text.Json;
using Homealo.Core;
using Homealo.Host.Core;
using Homealo.Networking;

namespace ForzaTelemetry.Tests;

public sealed class HomealoHostServerTests
{
    [Test]
    public async Task UnifiedHostServerStartsOnSelectedBindInterfacesAndServesHealthAndForzaStatus()
    {
        string tmpDir = Directory.CreateTempSubdirectory("homealo-host-e2e-").FullName;
        try
        {
            var paths = new AppPaths(explicitDataDir: tmpDir);
            var settingsStore = new SettingsStore(paths.SettingsPath);
            settingsStore.Current.Network.HostPort = 0;
            settingsStore.Current.Network.ForzaUdpPorts = [0];
            settingsStore.Current.Network.SelectedBindIps = ["127.0.0.1"];
            settingsStore.Save(settingsStore.Current);

            using var coordinator = new NetworkCoordinator(
                new SystemNetworkAdapterProvider(),
                RouteServiceFactory.CreateDefault(),
                new ManagedRouteStore(paths.ManagedRoutesPath));

            var host = new HomealoHostServer(paths, settingsStore, coordinator);
            await using var controller = new DesktopEmbeddedHostController(host);

            EmbeddedHostStatus started = await controller.StartAsync();
            await Assert.That(started.IsRunning).IsTrue();
            await Assert.That(started.HttpPort).IsGreaterThan(0);
            await Assert.That(started.ActiveForzaUdpPorts.Length).IsGreaterThanOrEqualTo(1);

            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{started.HttpPort}") };

            using HttpResponseMessage healthRes = await http.GetAsync("/api/health");
            await Assert.That((int)healthRes.StatusCode).IsEqualTo(200);
            using JsonDocument healthDoc = JsonDocument.Parse(await healthRes.Content.ReadAsStringAsync());
            await Assert.That(healthDoc.RootElement.GetProperty("service").GetString()).IsEqualTo("Homealo.Host");

            using HttpResponseMessage forzaRes = await http.GetAsync("/api/status");
            await Assert.That((int)forzaRes.StatusCode).IsEqualTo(200);
            using JsonDocument forzaDoc = JsonDocument.Parse(await forzaRes.Content.ReadAsStringAsync());
            await Assert.That(forzaDoc.RootElement.GetProperty("carDb").GetProperty("builtinCount").GetInt32()).IsGreaterThanOrEqualTo(1000);

            EmbeddedHostStatus stopped = await controller.StopAsync();
            await Assert.That(stopped.IsRunning).IsFalse();
        }
        finally
        {
            Directory.Delete(tmpDir, recursive: true);
        }
    }
}
