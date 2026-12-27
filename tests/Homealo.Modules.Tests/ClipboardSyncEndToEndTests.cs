using System.Text;
using System.Text.Json;
using Homealo.Clipboard;
using Homealo.Core;
using Homealo.Host.Core;
using Homealo.Networking;
using Microsoft.Data.Sqlite;

namespace Homealo.Modules.Tests;

public sealed class ClipboardSyncEndToEndTests
{
    [Test]
    public async Task WebSocketClientsAndRestApiSynchronizeRealTimeAcrossDevices()
    {
        string tmpDir = Directory.CreateTempSubdirectory("homealo-clip-e2e-").FullName;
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

            var hostDb = new HomealoDatabase(paths.DatabasePath);
            await using var hostClipboard = new ClipboardService(new ClipboardRepository(hostDb));
            await using var host = new HomealoHostServer(paths, settingsStore, coordinator, sharedClipboardService: hostClipboard);

            EmbeddedHostStatus status = await host.StartAsync();
            string baseUrl = $"http://127.0.0.1:{status.HttpPort}";

            await using var clientA = new ClipboardSyncClient();
            await using var clientB = new ClipboardSyncClient();

            var clientAConnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var clientBConnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var clientBReceivedAdd = new TaskCompletionSource<ClipboardItem>(TaskCreationOptions.RunContinuationsAsynchronously);
            var clientAReceivedDelete = new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously);

            clientA.StateChanged += (s, _) => { if (s == ClipboardSyncState.Connected) clientAConnected.TrySetResult(); };
            clientB.StateChanged += (s, _) => { if (s == ClipboardSyncState.Connected) clientBConnected.TrySetResult(); };
            clientB.ItemUpserted += item => clientBReceivedAdd.TrySetResult(item);
            clientA.ItemsDeleted += ids => clientAReceivedDelete.TrySetResult(ids);

            await clientA.ConnectAsync(baseUrl);
            await clientB.ConnectAsync(baseUrl);
            await Task.WhenAll(clientAConnected.Task, clientBConnected.Task).WaitAsync(TimeSpan.FromSeconds(5));

            // 1. Client A pushes a Douyin live link over WS -> Client B receives it in real time!
            const string liveUrl = "https://pull-flv-f11.douyinliving.com/thirdgame/stream-999.flv?expire=1799999999";
            clientA.SendAdd(liveUrl, "今晚直播", "WinPC");

            ClipboardItem synced = await clientBReceivedAdd.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await Assert.That(synced.Text).IsEqualTo(liveUrl);
            await Assert.That(synced.Note).IsEqualTo("今晚直播");
            await Assert.That(synced.SourceDevice).IsEqualTo("WinPC");

            // 2. Client B deletes that item -> Client A receives deletion broadcast!
            clientB.SendDelete(synced.Id);
            string[] deletedIds = await clientAReceivedDelete.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await Assert.That(deletedIds).Contains(synced.Id);

            // 3. Verify REST API (no-store header, POST add, clean-expired)
            using var http = new HttpClient { BaseAddress = new Uri(baseUrl) };
            using HttpResponseMessage addRes = await http.PostAsync(
                "/api/clipboard",
                new StringContent("""{"text":"https://pull-flv-f11.douyinliving.com/thirdgame/old.flv?expire=1600000000","note":"过期链接"}""", Encoding.UTF8, "application/json"));
            await Assert.That((int)addRes.StatusCode).IsEqualTo(200);
            await Assert.That(addRes.Headers.CacheControl?.NoStore).IsTrue();

            using HttpResponseMessage cleanRes = await http.PostAsync("/api/clipboard/clean-expired", new StringContent("{}", Encoding.UTF8, "application/json"));
            await Assert.That((int)cleanRes.StatusCode).IsEqualTo(200);
            using JsonDocument cleanDoc = JsonDocument.Parse(await cleanRes.Content.ReadAsStringAsync());
            await Assert.That(cleanDoc.RootElement.GetProperty("affectedCount").GetInt32()).IsEqualTo(1);

            await host.StopAsync();
            hostDb.ClearConnectionPool();
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(tmpDir, recursive: true);
        }
    }
}
