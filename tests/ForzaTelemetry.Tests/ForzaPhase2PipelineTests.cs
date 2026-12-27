using System.Buffers.Binary;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using ForzaTelemetry.Core;
using Homealo.Core;
using Homealo.Desktop.Hud;
using Homealo.Host.Core;
using Homealo.Networking;
using Homealo.UI.Controls.Forza;
using SkiaSharp;

namespace ForzaTelemetry.Tests;

public sealed class ForzaPhase2PipelineTests
{
    private static string CarsJsonPath => Path.Combine(CliOptions.ResolveAppRoot(), "data", "cars.json");

    private static byte[] MakeFh6Packet(uint tsMs, float speedMps, int ordinal, float posX = 100f, float posZ = 200f, byte throttle = 200, float yaw = 0.5f)
    {
        byte[] buf = new byte[324];
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(0, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), tsMs);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(8, 4), 9000f);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(12, 4), 1100f);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(16, 4), 7400f);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(20, 4), 9.81f); // 1G lat
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(28, 4), 4.905f); // 0.5G long
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(56, 4), yaw);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(212, 4), ordinal);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(216, 4), 6);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(220, 4), 968);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(244, 4), posX);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(252, 4), posZ);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(256, 4), speedMps);
        buf[315] = throttle;
        buf[319] = 4;
        return buf;
    }

    [Test]
    public async Task UnthrottledNativeConsumptionAndDynamicWsRateLimiting()
    {
        // Normalization contract: <=0 -> 0 (unlimited), 1..9 -> 10, >240 -> 240
        await Assert.That(ForzaTelemetryEngine.NormalizeWsTargetHz(0)).IsEqualTo(0);
        await Assert.That(ForzaTelemetryEngine.NormalizeWsTargetHz(-10)).IsEqualTo(0);
        await Assert.That(ForzaTelemetryEngine.NormalizeWsTargetHz(5)).IsEqualTo(10);
        await Assert.That(ForzaTelemetryEngine.NormalizeWsTargetHz(144)).IsEqualTo(144);
        await Assert.That(ForzaTelemetryEngine.NormalizeWsTargetHz(240)).IsEqualTo(240);
        await Assert.That(ForzaTelemetryEngine.NormalizeWsTargetHz(500)).IsEqualTo(240);

        string tmpDir = Directory.CreateTempSubdirectory("fh-p2-rate-").FullName;
        try
        {
            await using var engine = new ForzaTelemetryEngine(new TelemetryServerOptions
            {
                TargetHz = 60, // 16.67ms WS cap
                CarDb = new CarDatabase(CarsJsonPath, Path.Combine(tmpDir, "custom-cars.json")),
                DriverRegistry = new DriverRegistry(Path.Combine(tmpDir, "drivers.json")),
                Quiet = true
            });

            int liveCount = 0;
            int wsCount = 0;
            engine.LiveTelemetryReceived += (_, _, _) => Interlocked.Increment(ref liveCount);
            engine.TelemetryEmitted += (_, _, _) => Interlocked.Increment(ref wsCount);

            // Feed 60 packets at 250 Hz (every 4ms) with WS capped at 60 Hz:
            // Native LiveTelemetryReceived MUST receive all 60 frames (unthrottled),
            // while WS TelemetryEmitted is coalesced to ~15 frames.
            long baseMs = 1_760_000_000_000L;
            for (int i = 0; i < 60; i++)
                engine.HandleUdpDatagram(MakeFh6Packet((uint)(1000 + i * 4), 50f, 3781), "127.0.0.1", 50000, 5555, baseMs + i * 4);

            await Assert.That(liveCount).IsEqualTo(60);
            await Assert.That(wsCount).IsLessThanOrEqualTo(20);
            await Assert.That(wsCount).IsGreaterThanOrEqualTo(12);

            // Switch WS target to 240 Hz (4.167ms interval) at runtime -> feed 40 packets spaced 5ms apart (200Hz):
            // Every packet should emit immediately with zero 60Hz/120Hz ceiling!
            liveCount = 0;
            wsCount = 0;
            await Assert.That(engine.SetWsTargetHz(240)).IsEqualTo(240);
            long t2 = baseMs + 5000;
            for (int i = 0; i < 40; i++)
                engine.HandleUdpDatagram(MakeFh6Packet((uint)(5000 + i * 5), 60f, 3781), "127.0.0.1", 50000, 5555, t2 + i * 5);

            await Assert.That(liveCount).IsEqualTo(40);
            await Assert.That(wsCount).IsEqualTo(40);

            // Switch WS target to 0 (Unlimited) -> feed 50 packets at 1ms spacing (1000Hz burst):
            // Both Native and WS MUST pass through 100% of frames!
            liveCount = 0;
            wsCount = 0;
            await Assert.That(engine.SetWsTargetHz(0)).IsEqualTo(0);
            long t3 = t2 + 5000;
            for (int i = 0; i < 50; i++)
                engine.HandleUdpDatagram(MakeFh6Packet((uint)(10000 + i), 70f, 3781), "127.0.0.1", 50000, 5555, t3 + i);

            await Assert.That(liveCount).IsEqualTo(50);
            await Assert.That(wsCount).IsEqualTo(50);
        }
        finally
        {
            Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Test]
    public async Task HighRefreshDualDemoExceedsLegacy60HzCap()
    {
        string tmpDir = Directory.CreateTempSubdirectory("fh-p2-demo-").FullName;
        try
        {
            await using var engine = new ForzaTelemetryEngine(new TelemetryServerOptions
            {
                TargetHz = 0, // Unlimited WS
                DemoHz = 144,
                CarDb = new CarDatabase(CarsJsonPath, Path.Combine(tmpDir, "custom-cars.json")),
                DriverRegistry = new DriverRegistry(Path.Combine(tmpDir, "drivers.json")),
                Quiet = true
            });

            int countA = 0;
            int countB = 0;
            engine.LiveTelemetryReceived += (id, _, _) =>
            {
                if (id == "demo-1") Interlocked.Increment(ref countA);
                else if (id == "demo-2") Interlocked.Increment(ref countB);
            };

            engine.SetDemoMode(enabled: true, dual: true);
            await Task.Delay(350);
            engine.SetDemoMode(enabled: false, dual: false);

            // In 350ms at 144Hz we expect ~50 frames per car; assert strictly > 28 (>80 Hz) to prove no 60Hz cap
            await Assert.That(countA).IsGreaterThan(28);
            await Assert.That(countB).IsGreaterThan(28);
        }
        finally
        {
            Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Test]
    public async Task RemoteClientWebSocketConnectsUpdatesWsHzRunsDualPkAndPersistsMutations()
    {
        string tmpDir = Directory.CreateTempSubdirectory("fh-p2-remote-").FullName;
        try
        {
            var carDb = new CarDatabase(CarsJsonPath, Path.Combine(tmpDir, "custom-cars.json"));
            var driverReg = new DriverRegistry(Path.Combine(tmpDir, "drivers.json"));

            await using var host = new TelemetryServerHost(new TelemetryServerOptions
            {
                WebPort = 0,
                UdpPorts = [0],
                TargetHz = 0,
                DemoHz = 120,
                CarDb = carDb,
                DriverRegistry = driverReg,
                Quiet = true
            });
            StartedServerInfo started = await host.StartAsync();

            (Uri wsUri, Uri httpUri) = ForzaRemoteClient.NormalizeEndpoints($"http://127.0.0.1:{started.WebPort}");
            await Assert.That(wsUri.ToString()).IsEqualTo($"ws://127.0.0.1:{started.WebPort}/ws");
            await Assert.That(httpUri.ToString()).IsEqualTo($"http://127.0.0.1:{started.WebPort}/");

            var store = new TelemetryAnalyticsStore();
            await using var client = new ForzaRemoteClient();
            var connectedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var hz240Tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var hzUnlimitedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            client.ConnectionStateChanged += st =>
            {
                if (st.IsConnected) connectedTcs.TrySetResult();
            };
            client.ServerInfoReceived += info =>
            {
                if (info.TargetHz == 240) hz240Tcs.TrySetResult();
                else if (info.TargetHz == 0 && hz240Tcs.Task.IsCompleted) hzUnlimitedTcs.TrySetResult();
            };
            client.TelemetryReceived += payload => store.Ingest(payload);

            await client.ConnectAsync($"http://127.0.0.1:{started.WebPort}");
            await connectedTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));

            // Dynamic WS rate change to 240 Hz then back to 0 (Unlimited) via WS control message
            client.SendWsTargetHz(240);
            await hz240Tcs.Task.WaitAsync(TimeSpan.FromSeconds(3));

            client.SendWsTargetHz(0);
            await hzUnlimitedTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));

            // Also verify POST /api/hz REST endpoint
            using var http = new HttpClient { BaseAddress = httpUri };
            using HttpResponseMessage hzRes = await http.PostAsync("/api/hz", new StringContent("""{"targetHz":144}""", Encoding.UTF8, "application/json"));
            await Assert.That((int)hzRes.StatusCode).IsEqualTo(200);
            using JsonDocument hzDoc = JsonDocument.Parse(await hzRes.Content.ReadAsStringAsync());
            await Assert.That(hzDoc.RootElement.GetProperty("targetHz").GetInt32()).IsEqualTo(144);

            // Start Dual PK Demo and subscribe to both demo-1 & demo-2
            store.SetPkDrivers("demo-1", "demo-2");
            client.SendSubscribe(["demo-1", "demo-2"]);
            client.SendDemoToggle(enabled: true, dual: true);

            long deadline = Environment.TickCount64 + 3000;
            while (Environment.TickCount64 < deadline)
            {
                DualPkSnapshot pk = store.GetDualPkSnapshot();
                if (pk.PayloadA is not null && pk.PayloadB is not null)
                    break;
                await Task.Delay(15);
            }

            DualPkSnapshot finalPk = store.GetDualPkSnapshot();
            await Assert.That(finalPk.PayloadA).IsNotNull();
            await Assert.That(finalPk.PayloadB).IsNotNull();
            await Assert.That(finalPk.PayloadA!.DriverId).IsEqualTo("demo-1");
            await Assert.That(finalPk.PayloadB!.DriverId).IsEqualTo("demo-2");

            // Verify remote REST car name & driver alias persistence
            (bool carOk, _) = await client.SaveCustomCarAsync(88888, "2026 Homealo Test GT");
            await Assert.That(carOk).IsTrue();
            await Assert.That(carDb.Lookup(88888)?.Name).IsEqualTo("2026 Homealo Test GT");

            (bool aliasOk, _) = await client.SaveDriverAliasAsync("10.240.0.9", "测试好友");
            await Assert.That(aliasOk).IsTrue();
            await Assert.That(driverReg.ResolveName("10.240.0.9").Name).IsEqualTo("测试好友");

            client.SendDemoToggle(enabled: false, dual: false);
        }
        finally
        {
            Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Test]
    public async Task AnalyticsStoreComputesAccelTimerTeleportResetDualPkUnifiedBoundsAndCsvExport()
    {
        string tmpDir = Directory.CreateTempSubdirectory("fh-p2-store-").FullName;
        try
        {
            var store = new TelemetryAnalyticsStore();
            store.SelectSingleDriver("10.240.0.3", autoFollow: false);
            store.SetPkDrivers("10.240.0.3", "10.240.0.4");
            store.StartCsvRecording();

            static TelemetryPayloadDto MakeDto(string id, string name, double speedKph, double x, double z, double throttle = 1.0, double gLat = 0.8, double gLong = 0.6) => new()
            {
                DriverId = id,
                DriverName = name,
                IsRaceOn = true,
                Game = "FH6",
                Format = "FH4/FH5/FH6",
                Speed = speedKph,
                SpeedMph = speedKph * 0.621371,
                Rpm = 6500,
                MaxRpm = 9000,
                Gear = "3",
                Throttle = throttle,
                G = new GForceDto(gLat, gLong, 0),
                Pos = new PositionDto(x, 120, z, 0.3),
                CarOrdinal = 3781,
                CarName = "2023 Porsche, \"GT3 RS\"",
                CarClass = "R",
                CarPerformanceIndex = 968
            };

            long t0 = 1_760_000_000_000L;
            // 0-100 km/h launch sequence: standstill -> launch -> reach 102 km/h after 3.2s
            store.Ingest(MakeDto("10.240.0.3", "朋友A", 0.0, 0, 0, throttle: 0), t0);
            store.Ingest(MakeDto("10.240.0.3", "朋友A", 12.0, 5, 0, throttle: 1.0), t0 + 100);
            store.Ingest(MakeDto("10.240.0.3", "朋友A", 60.0, 20, 10, throttle: 1.0), t0 + 1500);
            store.Ingest(MakeDto("10.240.0.3", "朋友A", 102.0, 40, 20, throttle: 1.0), t0 + 3300);

            SingleDriverSnapshot s1 = store.GetSingleSnapshot(t0 + 3300);
            await Assert.That(s1.AccelPhase).IsEqualTo(AccelTimerPhase.Done);
            await Assert.That(s1.AccelResultSec).IsNotNull();
            await Assert.That(Math.Abs(s1.AccelResultSec!.Value - 3.2)).IsLessThan(0.05);
            await Assert.That(s1.TopSpeedKph).IsEqualTo(102.0);
            await Assert.That(s1.PeakG).IsGreaterThan(0.95);
            await Assert.That(s1.TrackPointCount).IsEqualTo(3);

            // Teleport (>250m jump) resets stale polyline
            store.Ingest(MakeDto("10.240.0.3", "朋友A", 150.0, 500, 500), t0 + 3400);
            await Assert.That(store.GetSingleSnapshot(t0 + 3400).TrackPointCount).IsEqualTo(1);

            // Second driver B at (530, 540) => spacing = hypot(30, 40) = 50m, speed 120 km/h => delta = +30 km/h
            store.Ingest(MakeDto("10.240.0.4", "朋友B", 120.0, 530, 540), t0 + 3450);

            DualPkSnapshot pk = store.GetDualPkSnapshot();
            await Assert.That(Math.Abs(pk.SpeedDeltaDisp - 30.0)).IsLessThan(0.01);
            await Assert.That(pk.CarSpacingMeters).IsNotNull();
            await Assert.That(Math.Abs(pk.CarSpacingMeters!.Value - 50.0)).IsLessThan(0.01);
            await Assert.That(pk.UnifiedBounds.Valid).IsTrue();
            await Assert.That(pk.UnifiedBounds.MinX).IsEqualTo(500f);
            await Assert.That(pk.UnifiedBounds.MaxX).IsEqualTo(530f);
            await Assert.That(pk.UnifiedBounds.MinZ).IsEqualTo(500f);
            await Assert.That(pk.UnifiedBounds.MaxZ).IsEqualTo(540f);

            // Export CSV and verify UTF-8 BOM + header + escaped car name
            (bool saved, string? csvPath, int rowCount) = store.StopCsvRecordingAndSave(tmpDir);
            await Assert.That(saved).IsTrue();
            await Assert.That(rowCount).IsEqualTo(5);
            await Assert.That(csvPath).IsNotNull();
            string csvText = await File.ReadAllTextAsync(csvPath!);
            await Assert.That(csvText).Contains("timestamp_ms,elapsed_s,driver_id");
            await Assert.That(csvText).Contains("\"2023 Porsche, \"\"GT3 RS\"\"\"");
        }
        finally
        {
            Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Test]
    public async Task WindowsHudInteropPreservesCompositionBitsAndTogglesClickThroughCorrectly()
    {
        // Simulate Avalonia DirectComposition window with WS_EX_NOREDIRECTIONBITMAP (0x0020_0000)
        const nint wsExNoRedirectionBitmap = 0x0020_0000;
        nint baseStyle = wsExNoRedirectionBitmap;

        // Locked: must add WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW while keeping composition flag
        nint locked = WindowsHudInterop.ComputeHudExStyle(baseStyle, clickThroughLocked: true);
        await Assert.That((locked & wsExNoRedirectionBitmap) != 0).IsTrue();
        await Assert.That((locked & WindowsHudInterop.WsExLayered) != 0).IsTrue();
        await Assert.That((locked & WindowsHudInterop.WsExTransparent) != 0).IsTrue();
        await Assert.That((locked & WindowsHudInterop.WsExNoActivate) != 0).IsTrue();
        await Assert.That((locked & WindowsHudInterop.WsExToolWindow) != 0).IsTrue();

        // Unlocked (interactive layout edit mode): clears WS_EX_TRANSPARENT & WS_EX_NOACTIVATE, preserves WS_EX_NOREDIRECTIONBITMAP & WS_EX_TOOLWINDOW
        nint unlocked = WindowsHudInterop.ComputeHudExStyle(locked, clickThroughLocked: false);
        await Assert.That((unlocked & wsExNoRedirectionBitmap) != 0).IsTrue();
        await Assert.That((unlocked & WindowsHudInterop.WsExTransparent) == 0).IsTrue();
        await Assert.That((unlocked & WindowsHudInterop.WsExNoActivate) == 0).IsTrue();
        await Assert.That((unlocked & WindowsHudInterop.WsExToolWindow) != 0).IsTrue();

        if (OperatingSystem.IsWindows())
        {
            // Verify global hotkey background Win32 thread starts & shuts down cleanly without leaking
            using var hotkeys = new WindowsGlobalHotkeyService();
            await Assert.That(string.IsNullOrWhiteSpace(hotkeys.StatusHint)).IsFalse();
        }
    }

    [Test]
    public async Task CoordinatorRunsLocalDirectAndSwitchesToRemoteWebSocketSeamlessly()
    {
        string tmpDir = Directory.CreateTempSubdirectory("fh-p2-coord-").FullName;
        try
        {
            var paths = new AppPaths(explicitDataDir: tmpDir);
            var settingsStore = new SettingsStore(paths.SettingsPath);
            settingsStore.Current.Network.ForzaUdpPorts = [0];
            settingsStore.Current.Network.SelectedBindIps = ["127.0.0.1"];
            settingsStore.Current.Forza.WsTargetHz = 0;
            settingsStore.Current.Forza.DemoHz = 120;
            settingsStore.Save(settingsStore.Current);

            using var netCoord = new NetworkCoordinator(
                new SystemNetworkAdapterProvider(),
                RouteServiceFactory.CreateDefault(),
                new ManagedRouteStore(paths.ManagedRoutesPath));

            await using var localEngine = new ForzaTelemetryEngine(new TelemetryServerOptions
            {
                UdpPorts = [0],
                TargetHz = 0,
                DemoHz = 120,
                CarDb = new CarDatabase(CarsJsonPath, Path.Combine(tmpDir, "custom-cars-local.json")),
                DriverRegistry = new DriverRegistry(Path.Combine(tmpDir, "drivers-local.json")),
                Quiet = true
            });

            await using var forzaCoord = new ForzaTelemetryCoordinator(settingsStore, netCoord, localEngine);
            await forzaCoord.InitializeAsync();
            await Assert.That(forzaCoord.SourceMode).IsEqualTo(ForzaSourceMode.LocalDirect);
            await Assert.That(localEngine.ActiveUdpPorts.Length).IsGreaterThanOrEqualTo(1);

            // Local direct UDP packet ingestion feeds Store unthrottled without WebSocket overhead
            localEngine.HandleUdpDatagram(MakeFh6Packet(2000, 62f, 3781, 10f, 20f), "127.0.0.1", 51000, localEngine.ActiveUdpPorts[0]);
            SingleDriverSnapshot localSnap = forzaCoord.Store.GetSingleSnapshot();
            await Assert.That(localSnap.Payload).IsNotNull();
            await Assert.That(localSnap.Payload!.CarOrdinal).IsEqualTo(3781);

            // Boot a separate remote host and switch coordinator to Remote WebSocket mode
            await using var remoteHost = new TelemetryServerHost(new TelemetryServerOptions
            {
                WebPort = 0,
                UdpPorts = [0],
                TargetHz = 240,
                CarDb = new CarDatabase(CarsJsonPath, Path.Combine(tmpDir, "custom-cars-remote.json")),
                DriverRegistry = new DriverRegistry(Path.Combine(tmpDir, "drivers-remote.json")),
                Quiet = true
            });
            StartedServerInfo remoteInfo = await remoteHost.StartAsync();

            await forzaCoord.SwitchToRemoteAsync($"http://127.0.0.1:{remoteInfo.WebPort}");
            long deadline = Environment.TickCount64 + 3000;
            while (!forzaCoord.IsRemoteConnected && Environment.TickCount64 < deadline)
                await Task.Delay(15);
            await Assert.That(forzaCoord.IsRemoteConnected).IsTrue();

            // Inject a distinct car on the remote host and verify it reaches Coordinator.Store
            remoteHost.HandleUdpDatagram(MakeFh6Packet(3000, 77f, 3672, 200f, 300f), "10.240.0.8", 52000, remoteInfo.UdpPorts[0]);
            long deadline2 = Environment.TickCount64 + 3000;
            while (Environment.TickCount64 < deadline2)
            {
                if (forzaCoord.Store.GetSingleSnapshot().Payload?.CarOrdinal == 3672)
                    break;
                await Task.Delay(15);
            }
            await Assert.That(forzaCoord.Store.GetSingleSnapshot().Payload?.CarOrdinal).IsEqualTo(3672);

            // Switch back to Local Direct cleanly
            await forzaCoord.SwitchToLocalAsync();
            await Assert.That(forzaCoord.SourceMode).IsEqualTo(ForzaSourceMode.LocalDirect);
            await Assert.That(forzaCoord.IsRemoteConnected).IsFalse();
        }
        finally
        {
            Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Test]
    public async Task AllSkiaTelemetryControlsAndHudLayoutsRenderCleanPixelsWithoutErrors()
    {
        var store = new TelemetryAnalyticsStore();
        store.SetPkDrivers("demo-1", "demo-2");

        var simA = new TelemetrySimulator("fh6", TelemetrySimulator.DefaultGt3Rs);
        var simB = new TelemetrySimulator("fh6", TelemetrySimulator.RivalHuracanSto);
        long t0 = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 6000;

        for (int i = 0; i < 40; i++)
        {
            ParsedTelemetry pa = ForzaParser.Parse(simA.Step(0.05), "fh6");
            ParsedTelemetry pb = ForzaParser.Parse(simB.Step(0.05), "fh6");
            store.Ingest(MakePayloadFromParsed(pa, "demo-1", "DEMO A"), t0 + i * 120);
            store.Ingest(MakePayloadFromParsed(pb, "demo-2", "DEMO B"), t0 + i * 120);
        }

        static int RenderAndCountNonZeroPixels(SkiaTelemetryControlBase control, TelemetryAnalyticsStore? s, int w, int h)
        {
            using SKSurface surface = SKSurface.Create(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Premul));
            SKCanvas canvas = surface.Canvas;
            canvas.Clear(SKColors.Transparent);
            control.RenderToCanvasForTest(canvas, new SKRect(0, 0, w, h), s);
            canvas.Flush();

            using SKImage img = surface.Snapshot();
            using SKPixmap pix = img.PeekPixels();
            ReadOnlySpan<byte> bytes = pix.GetPixelSpan();
            int nonZero = 0;
            for (int i = 3; i < bytes.Length; i += 4)
            {
                if (bytes[i] > 0) nonZero++;
            }
            return nonZero;
        }

        using var mainDash = new MainDashboardSkiaView();
        using var gMeter = new GMeterSkiaView();
        using var singleMap = new TrackMapSkiaView { IsDualPkMode = false };
        using var dualMap = new TrackMapSkiaView { IsDualPkMode = true };
        using var chart = new SpeedRpmChartSkiaView { WindowMs = 60_000 };
        using var proHorizon = new AttitudeHorizonSkiaView();
        using var dualPk = new DualPkSkiaView();
        using var hudStd = new HudSkiaView { LayoutMode = HudLayoutMode.Standard, ShowTrackMiniMap = true };
        using var hudCompact = new HudSkiaView { LayoutMode = HudLayoutMode.Compact };
        using var hudPk = new HudSkiaView { LayoutMode = HudLayoutMode.DualPk, ShowTrackMiniMap = true, IsEditMode = true };

        // Render both empty store (waiting state) and live populated store,
        // and verify off-thread render invocation never touches UI-thread AvaloniaProperty getters.
        await Assert.That(RenderAndCountNonZeroPixels(mainDash, null, 640, 480)).IsGreaterThan(1000);
        await Assert.That(RenderAndCountNonZeroPixels(mainDash, store, 640, 480)).IsGreaterThan(5000);
        await Assert.That(RenderAndCountNonZeroPixels(gMeter, store, 260, 460)).IsGreaterThan(2000);
        await Assert.That(RenderAndCountNonZeroPixels(singleMap, store, 420, 260)).IsGreaterThan(2000);
        await Assert.That(RenderAndCountNonZeroPixels(dualMap, store, 520, 420)).IsGreaterThan(3000);
        await Assert.That(RenderAndCountNonZeroPixels(chart, store, 420, 240)).IsGreaterThan(2000);
        await Assert.That(RenderAndCountNonZeroPixels(proHorizon, store, 420, 460)).IsGreaterThan(4000);
        await Assert.That(RenderAndCountNonZeroPixels(dualPk, store, 760, 480)).IsGreaterThan(5000);
        await Assert.That(RenderAndCountNonZeroPixels(hudStd, store, 560, 210)).IsGreaterThan(3000);
        await Assert.That(RenderAndCountNonZeroPixels(hudCompact, store, 540, 110)).IsGreaterThan(2000);
        await Assert.That(RenderAndCountNonZeroPixels(hudPk, store, 580, 210)).IsGreaterThan(3000);

        int offThreadPixels = await Task.Run(() =>
            RenderAndCountNonZeroPixels(dualMap, store, 520, 420)
            + RenderAndCountNonZeroPixels(chart, store, 420, 240)
            + RenderAndCountNonZeroPixels(hudPk, store, 580, 210));
        await Assert.That(offThreadPixels).IsGreaterThan(8000);
    }

    private static TelemetryPayloadDto MakePayloadFromParsed(ParsedTelemetry p, string id, string name) => new()
    {
        DriverId = id,
        DriverName = name,
        IsRaceOn = p.IsRaceOn,
        IsDemo = true,
        Game = "FH6 DEMO",
        Format = "DEMO",
        Hz = 144,
        TimeStampMS = p.TimeStampMs,
        Rpm = (int)Math.Round(p.CurrentEngineRpm),
        MaxRpm = (int)Math.Round(p.EngineMaxRpm),
        IdleRpm = (int)Math.Round(p.EngineIdleRpm),
        Speed = p.SpeedKph,
        SpeedMps = p.Speed,
        SpeedMph = p.SpeedMph,
        PowerKw = p.PowerKw,
        PowerHp = (int)Math.Round(p.PowerHp),
        Torque = (int)Math.Round(p.Torque),
        Boost = p.Boost,
        BoostBar = p.BoostBar,
        Fuel = p.Fuel * 100.0,
        DistanceTraveled = p.DistanceTraveled,
        BestLap = p.BestLap,
        LastLap = p.LastLap,
        CurrentLap = p.CurrentLap,
        LapNumber = p.LapNumber,
        RacePosition = p.RacePosition,
        Throttle = p.Throttle,
        Brake = p.Brake,
        Clutch = p.Clutch,
        Handbrake = p.Handbrake,
        Gear = p.GearText,
        GearRaw = p.GearRaw,
        Steer = p.Steer,
        G = new GForceDto(p.GForceLat, p.GForceLong, p.GForceVert),
        Driving = new DrivingDto(p.DriftAngleDeg, p.HandlingBalance, p.NormalizedDrivingLine, p.NormalizedAIBrakeDifference, p.AbsLock, p.WheelSpin),
        Attitude = new AttitudeDto(p.PitchDeg, p.RollDeg, p.IsAirborne),
        Surface = new SurfaceDto([p.WheelOnRumbleStripFrontLeft, p.WheelOnRumbleStripFrontRight, p.WheelOnRumbleStripRearLeft, p.WheelOnRumbleStripRearRight],
            [p.WheelInPuddleDepthFrontLeft, p.WheelInPuddleDepthFrontRight, p.WheelInPuddleDepthRearLeft, p.WheelInPuddleDepthRearRight],
            p.OnRumbleStrip, p.MaxPuddleDepth, [0, 0, 0, 0]),
        Tires = new TiresDto(
            [p.TireTempCFrontLeft, p.TireTempCFrontRight, p.TireTempCRearLeft, p.TireTempCRearRight],
            [p.TireTempFrontLeft, p.TireTempFrontRight, p.TireTempRearLeft, p.TireTempRearRight],
            [p.TireCombinedSlipFrontLeft, p.TireCombinedSlipFrontRight, p.TireCombinedSlipRearLeft, p.TireCombinedSlipRearRight],
            [p.TireSlipRatioFrontLeft, p.TireSlipRatioFrontRight, p.TireSlipRatioRearLeft, p.TireSlipRatioRearRight],
            [p.TireSlipAngleFrontLeft, p.TireSlipAngleFrontRight, p.TireSlipAngleRearLeft, p.TireSlipAngleRearRight],
            [p.WheelRotationSpeedFrontLeft, p.WheelRotationSpeedFrontRight, p.WheelRotationSpeedRearLeft, p.WheelRotationSpeedRearRight],
            [p.NormalizedSuspensionTravelFrontLeft, p.NormalizedSuspensionTravelFrontRight, p.NormalizedSuspensionTravelRearLeft, p.NormalizedSuspensionTravelRearRight],
            [0.12, 0.14, 0.21, 0.22]),
        Pos = new PositionDto(p.PositionX, p.PositionY, p.PositionZ, p.Yaw),
        CarOrdinal = p.Ordinal,
        CarName = id == "demo-1" ? "2023 Porsche 911 GT3 RS" : "2020 Lamborghini Huracan STO",
        CarClass = p.CarClassText,
        CarPerformanceIndex = p.CarPerformanceIndex,
        Drivetrain = ForzaParser.DrivetrainToText(p.DrivetrainType),
        NumOfCylinders = p.NumOfCylinders
    };
}
