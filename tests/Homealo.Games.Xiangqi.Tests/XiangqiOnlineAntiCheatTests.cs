using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Homealo.Core;
using Homealo.Games.Core;
using Homealo.Games.Xiangqi;
using Homealo.Host.Core;
using Homealo.Networking;
using Microsoft.Data.Sqlite;

namespace Homealo.Games.Xiangqi.Tests;

public sealed class XiangqiOnlineAntiCheatTests
{
    [Test]
    public async Task AuthoritativeHostSanitizesBlindTruthValidatesMovesSupportsUndoNegotiationAndReconnect()
    {
        string tmpDir = Directory.CreateTempSubdirectory("homealo-xq-online-").FullName;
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

            await using var host = new HomealoHostServer(paths, settingsStore, coordinator);
            EmbeddedHostStatus status = await host.StartAsync();
            string baseUrl = $"http://127.0.0.1:{status.HttpPort}";

            // 1. Verify plugin catalog endpoint exposes Xiangqi module
            using var http = new HttpClient { BaseAddress = new Uri(baseUrl) };
            string catalogJson = await http.GetStringAsync("/api/games/catalog");
            GamesCatalogResponseDto? catalog = JsonSerializer.Deserialize(catalogJson, GamesCoreJsonContext.Default.GamesCatalogResponseDto);
            await Assert.That(catalog).IsNotNull();
            await Assert.That(catalog!.Games.Any(static g => g.Id == "xiangqi" && g.SupportsAuthoritativeMultiplayer)).IsTrue();

            // 2. Wire-level anti-cheat audit using raw ClientWebSocket in FullBlind mode
            using (var rawWs = new ClientWebSocket())
            {
                await rawWs.ConnectAsync(new Uri($"ws://127.0.0.1:{status.HttpPort}/ws/games/xiangqi?room=audit-room&name=Auditor&mode=full&role=red"), CancellationToken.None);
                byte[] buf = new byte[16_384];
                WebSocketReceiveResult r = await rawWs.ReceiveAsync(buf, CancellationToken.None);
                string rawFrame = Encoding.UTF8.GetString(buf, 0, r.Count);

                // CRITICAL ANTI-CHEAT ASSERTION: Wire payload must NEVER contain "truth"!
                await Assert.That(rawFrame.Contains("\"truth\"", StringComparison.OrdinalIgnoreCase)).IsFalse();
                await Assert.That(rawFrame).Contains("\"yourRole\":\"Red\"");
                await rawWs.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
            }

            // 3. Connect Red, Black, and Spectator via XiangqiOnlineClient in FullBlind mode
            await using var redClient = new XiangqiOnlineClient();
            await using var blackClient = new XiangqiOnlineClient();
            await using var spectatorClient = new XiangqiOnlineClient();

            XiangqiPublicStateDto? redState = null;
            XiangqiPublicStateDto? blackState = null;
            XiangqiPublicStateDto? specState = null;
            var redReady = new TaskCompletionSource<XiangqiPublicStateDto>(TaskCreationOptions.RunContinuationsAsynchronously);
            var blackReady = new TaskCompletionSource<XiangqiPublicStateDto>(TaskCreationOptions.RunContinuationsAsynchronously);
            var specReady = new TaskCompletionSource<XiangqiPublicStateDto>(TaskCreationOptions.RunContinuationsAsynchronously);
            var blackOutOfTurnError = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var specMoveError = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var redIllegalError = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var moveBroadcastToBlack = new TaskCompletionSource<XiangqiPublicStateDto>(TaskCreationOptions.RunContinuationsAsynchronously);
            var moveBroadcastToSpec = new TaskCompletionSource<XiangqiPublicStateDto>(TaskCreationOptions.RunContinuationsAsynchronously);
            var undoReqToBlack = new TaskCompletionSource<XiangqiPublicStateDto>(TaskCreationOptions.RunContinuationsAsynchronously);
            var undoDoneToRed = new TaskCompletionSource<XiangqiPublicStateDto>(TaskCreationOptions.RunContinuationsAsynchronously);

            redClient.PublicStateReceived += s =>
            {
                redState = s;
                redReady.TrySetResult(s);
                if (moveBroadcastToBlack.Task.IsCompleted && s.MoveHistory.Count == 0 && s.PendingUndoFromSide == 0)
                    undoDoneToRed.TrySetResult(s);
            };
            redClient.ErrorReceived += err => redIllegalError.TrySetResult(err);

            blackClient.PublicStateReceived += s =>
            {
                blackState = s;
                blackReady.TrySetResult(s);
                if (s.MoveHistory.Count == 1)
                    moveBroadcastToBlack.TrySetResult(s);
                if (s.PendingUndoFromSide == XiangqiConst.Red)
                    undoReqToBlack.TrySetResult(s);
            };
            blackClient.ErrorReceived += err => blackOutOfTurnError.TrySetResult(err);

            spectatorClient.PublicStateReceived += s =>
            {
                specState = s;
                specReady.TrySetResult(s);
                if (s.MoveHistory.Count == 1)
                    moveBroadcastToSpec.TrySetResult(s);
            };
            spectatorClient.ErrorReceived += err => specMoveError.TrySetResult(err);

            await redClient.ConnectAsync(baseUrl, "wg-match-1", "Alice", XiangqiMode.FullBlind, "red");
            XiangqiPublicStateDto initRed = await redReady.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.That(initRed.YourRole).IsEqualTo(XiangqiSeatRole.Red);
            await Assert.That(initRed.YourToken).IsNotNull();

            await blackClient.ConnectAsync(baseUrl, "wg-match-1", "Bob", XiangqiMode.FullBlind, "black");
            XiangqiPublicStateDto initBlack = await blackReady.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.That(initBlack.YourRole).IsEqualTo(XiangqiSeatRole.Black);

            await spectatorClient.ConnectAsync(baseUrl, "wg-match-1", "Watcher", XiangqiMode.FullBlind, "auto");
            XiangqiPublicStateDto initSpec = await specReady.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.That(initSpec.YourRole).IsEqualTo(XiangqiSeatRole.Spectator);

            // 4. Verify authoritative rejections: out-of-turn Black, Spectator move, and illegal Red move
            blackClient.SendMove(0, 9);
            await Assert.That(await blackOutOfTurnError.Task.WaitAsync(TimeSpan.FromSeconds(3))).Contains("还没轮到");

            spectatorClient.SendMove(6 * 9 + 0, 5 * 9 + 0);
            await Assert.That(await specMoveError.Task.WaitAsync(TimeSpan.FromSeconds(3))).Contains("观战");

            redClient.SendMove(9 * 9 + 4, 0 * 9 + 0); // Illegal teleport!
            await Assert.That(await redIllegalError.Task.WaitAsync(TimeSpan.FromSeconds(3))).Contains("非法");

            // 5. Red makes a legal blind move -> Host reveals only that piece and broadcasts to Black & Spectator!
            List<int> redLegal = XiangqiRules.GetLegalMoves(initRed.Board, XiangqiConst.Red, XiangqiMode.FullBlind);
            int firstMove = redLegal.First(m => XiangqiRules.IsHidden(initRed.Board[XiangqiRules.MoveFrom(m)]));
            redClient.SendMove(XiangqiRules.MoveFrom(firstMove), XiangqiRules.MoveTo(firstMove));

            XiangqiPublicStateDto afterMoveBlack = await moveBroadcastToBlack.Task.WaitAsync(TimeSpan.FromSeconds(3));
            XiangqiPublicStateDto afterMoveSpec = await moveBroadcastToSpec.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await Assert.That(afterMoveBlack.SideToMove).IsEqualTo(XiangqiConst.Black);
            await Assert.That(afterMoveBlack.LastMove!.WasHidden).IsTrue();
            await Assert.That(afterMoveBlack.LastMove.RevealedType).IsGreaterThanOrEqualTo(2);
            await Assert.That(afterMoveSpec.MoveHistory.Count).IsEqualTo(1);

            // 6. Undo negotiation: Red requests -> Black accepts -> board rolls back to ply 0!
            redClient.SendUndoRequest();
            XiangqiPublicStateDto pendingUndo = await undoReqToBlack.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await Assert.That(pendingUndo.PendingUndoFromSide).IsEqualTo(XiangqiConst.Red);

            blackClient.SendUndoResponse(accept: true);
            XiangqiPublicStateDto afterUndoRed = await undoDoneToRed.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await Assert.That(afterUndoRed.MoveHistory.Count).IsEqualTo(0);
            await Assert.That(afterUndoRed.SideToMove).IsEqualTo(XiangqiConst.Red);

            // 7. Disconnect & Reconnect seat reclaim using saved seat token!
            string savedRedToken = redClient.SeatToken!;
            await redClient.DisconnectAsync(clearToken: false);

            await using var reclaimedRed = new XiangqiOnlineClient();
            var reclaimedTcs = new TaskCompletionSource<XiangqiPublicStateDto>(TaskCreationOptions.RunContinuationsAsynchronously);
            reclaimedRed.PublicStateReceived += s => reclaimedTcs.TrySetResult(s);

            await reclaimedRed.ConnectAsync(baseUrl, "wg-match-1", "Alice", XiangqiMode.FullBlind, "auto", explicitToken: savedRedToken);
            XiangqiPublicStateDto reclaimedState = await reclaimedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.That(reclaimedState.YourRole).IsEqualTo(XiangqiSeatRole.Red);
            await Assert.That(reclaimedState.YourToken).IsEqualTo(savedRedToken);

            await host.StopAsync();
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(tmpDir, recursive: true);
        }
    }
}
