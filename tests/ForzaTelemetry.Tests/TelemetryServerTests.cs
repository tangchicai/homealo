using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using ForzaTelemetry.Core;
using Homealo.Host.Core;

namespace ForzaTelemetry.Tests;

public sealed class TelemetryServerTests
{
    private static string AppRoot => CliOptions.ResolveAppRoot();
    private static string CarsJsonPath => Path.Combine(AppRoot, "data", "cars.json");

    private static byte[] MakeFm23Packet(uint tsMs = 12345, float speedMps = 42.5f, int ordinal = 3781)
    {
        byte[] buf = new byte[331];
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(0, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), tsMs);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(8, 4), 8500f);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(12, 4), 1000f);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(16, 4), 6400f);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(84, 4), 0.15f);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(88, 4), 0.25f);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(92, 4), 0.35f);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(96, 4), 0.45f);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(100, 4), 55.5f);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(104, 4), 56.0f);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(108, 4), 57.2f);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(112, 4), 57.8f);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(148, 4), 0.8f);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(164, 4), 0.12f);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(212, 4), ordinal);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(216, 4), 5);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(220, 4), 910);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(232 + 12, 4), speedMps);
        buf[232 + 71] = 200;
        buf[232 + 75] = 4;
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(311, 4), 0.111f);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(315, 4), 0.222f);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(319, 4), 0.333f);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(323, 4), 0.444f);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(327, 4), 77);
        return buf;
    }

    private static byte[] MakeFh6Packet(uint tsMs, float speedMps, int ordinal, float posX = 100f, float posZ = 200f)
    {
        byte[] buf = new byte[324];
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(0, 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), tsMs);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(8, 4), 9000f);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(12, 4), 1100f);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(16, 4), 7200f);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(212, 4), ordinal);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(216, 4), 6);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(220, 4), 965);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(244, 4), posX);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(252, 4), posZ);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(256, 4), speedMps);
        buf[319] = 5;
        return buf;
    }

    private static async Task<JsonDocument> ReceiveWsJsonMatchingAsync(ClientWebSocket ws, Func<JsonElement, bool> predicate, TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        byte[] buffer = new byte[16384];
        using var ms = new MemoryStream();

        while (!cts.IsCancellationRequested)
        {
            WebSocketReceiveResult res = await ws.ReceiveAsync(buffer, cts.Token);
            if (res.MessageType == WebSocketMessageType.Close)
                throw new InvalidOperationException("WebSocket closed before matching message arrived");

            ms.Write(buffer, 0, res.Count);
            if (!res.EndOfMessage)
                continue;

            JsonDocument doc = JsonDocument.Parse(ms.ToArray());
            ms.SetLength(0);
            if (predicate(doc.RootElement))
                return doc;
            doc.Dispose();
        }
        throw new TimeoutException("Timed out waiting for matching WebSocket message");
    }

    private static async Task SendWsJsonAsync(ClientWebSocket ws, string json, CancellationToken ct = default)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(json);
        await ws.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, ct);
    }

    [Test]
    public async Task HelperChecksMatchExpectedSemantics()
    {
        await Assert.That(DriverRegistry.IsLoopbackAddress("127.0.0.1")).IsTrue();
        await Assert.That(DriverRegistry.IsLoopbackAddress("::ffff:127.0.0.1")).IsTrue();
        await Assert.That(DriverRegistry.IsLoopbackAddress("::1")).IsTrue();
        await Assert.That(DriverRegistry.IsLoopbackAddress("192.168.1.50")).IsFalse();
        await Assert.That(DriverRegistry.IsLoopbackAddress("::ffff:192.168.1.50")).IsFalse();
        await Assert.That(DriverRegistry.IsLoopbackAddress("")).IsFalse();

        await Assert.That(CliOptions.IsSameOrigin("127.0.0.1:3000", null)).IsTrue();
        await Assert.That(CliOptions.IsSameOrigin("127.0.0.1:3000", "http://127.0.0.1:3000")).IsTrue();
        await Assert.That(CliOptions.IsSameOrigin("127.0.0.1:3000", "https://evil.example")).IsFalse();
        await Assert.That(CliOptions.IsSameOrigin("127.0.0.1:3000", "not-a-url")).IsFalse();

        static string? NoEnv(string _) => null;
        await Assert.That(CliOptions.ParseRecordOption([], NoEnv)).IsNull();
        await Assert.That(CliOptions.ParseRecordOption(["--record"], NoEnv)).IsEqualTo(new RecordOption(true, null));
        await Assert.That(CliOptions.ParseRecordOption(["--record", "--demo"], NoEnv)).IsEqualTo(new RecordOption(true, null));
        await Assert.That(CliOptions.ParseRecordOption(["--record", "out.fudp"], NoEnv)).IsEqualTo(new RecordOption(true, "out.fudp"));
        await Assert.That(CliOptions.ParseRecordOption([], k => k == "RECORD_UDP" ? "1" : null)).IsEqualTo(new RecordOption(true, null));
        await Assert.That(CliOptions.ParseRecordOption([], k => k == "RECORD_UDP" ? "lap.fudp" : null)).IsEqualTo(new RecordOption(true, "lap.fudp"));

        await Assert.That(CliOptions.ParseUdpPorts([], NoEnv)).IsEquivalentTo([5555, 5300]);
        await Assert.That(CliOptions.ParseUdpPorts(["--udp-port", "6000"], NoEnv)).IsEquivalentTo([6000]);
        await Assert.That(CliOptions.ParseUdpPorts(["--udp-ports", "5555, 5300, 5555"], NoEnv)).IsEquivalentTo([5555, 5300]);
    }

    [Test]
    public async Task ServerEnforcesHostOnlyAndSameOriginAccessControl()
    {
        string tmpDir = Directory.CreateTempSubdirectory("fh-srv-acl-").FullName;
        var carDb = new CarDatabase(CarsJsonPath, Path.Combine(tmpDir, "custom-cars.json"));
        var driverReg = new DriverRegistry(Path.Combine(tmpDir, "drivers.json"));

        await using var srv = new TelemetryServerHost(new TelemetryServerOptions
        {
            WebPort = 0,
            UdpPorts = [0],
            AllowLanControl = false,
            RecordingsDir = Path.Combine(tmpDir, "recordings"),
            CarDb = carDb,
            DriverRegistry = driverReg,
            Quiet = true
        });

        try
        {
            StartedServerInfo started = await srv.StartAsync();
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{started.WebPort}") };

            // Loopback state change succeeds
            using HttpResponseMessage okProfile = await http.PostAsync("/api/profile", new StringContent("""{"profile":"fh6"}""", Encoding.UTF8, "application/json"));
            await Assert.That((int)okProfile.StatusCode).IsEqualTo(200);
            using JsonDocument okDoc = JsonDocument.Parse(await okProfile.Content.ReadAsStringAsync());
            await Assert.That(okDoc.RootElement.GetProperty("gameProfile").GetString()).IsEqualTo("fh6");

            // Cross-origin POST is rejected with 403
            using var badOriginReq = new HttpRequestMessage(HttpMethod.Post, "/api/profile")
            {
                Content = new StringContent("""{"profile":"fh5"}""", Encoding.UTF8, "application/json")
            };
            badOriginReq.Headers.Add("Origin", "https://evil.example");
            using HttpResponseMessage badOrigin = await http.SendAsync(badOriginReq);
            await Assert.That((int)badOrigin.StatusCode).IsEqualTo(403);

            // Cross-origin DELETE custom car is rejected with 403
            using var badDeleteReq = new HttpRequestMessage(HttpMethod.Delete, "/api/cars/custom/3781");
            badDeleteReq.Headers.Add("Origin", "https://evil.example");
            using HttpResponseMessage badDelete = await http.SendAsync(badDeleteReq);
            await Assert.That((int)badDelete.StatusCode).IsEqualTo(403);

            // Cross-origin driver alias change is rejected with 403
            using var badAliasReq = new HttpRequestMessage(HttpMethod.Post, "/api/drivers/alias")
            {
                Content = new StringContent("""{"id":"10.240.0.3","name":"Hacker"}""", Encoding.UTF8, "application/json")
            };
            badAliasReq.Headers.Add("Origin", "https://evil.example");
            using HttpResponseMessage badAlias = await http.SendAsync(badAliasReq);
            await Assert.That((int)badAlias.StatusCode).IsEqualTo(403);

            // Loopback driver alias works & persists
            using HttpResponseMessage okAlias = await http.PostAsync("/api/drivers/alias", new StringContent("""{"id":"10.240.0.3","name":"朋友A"}""", Encoding.UTF8, "application/json"));
            await Assert.That((int)okAlias.StatusCode).IsEqualTo(200);
            await Assert.That(driverReg.ResolveName("10.240.0.3").Name).IsEqualTo("朋友A");
        }
        finally
        {
            Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Test]
    public async Task ServerRecordsFm23UdpAndReplaysCleanlyEndToEnd()
    {
        string tmpDir = Directory.CreateTempSubdirectory("fh-srv-e2e-").FullName;
        string recordingsDir = Path.Combine(tmpDir, "recordings");
        var carDb = new CarDatabase(CarsJsonPath, Path.Combine(tmpDir, "custom-cars.json"));

        await using var srv1 = new TelemetryServerHost(new TelemetryServerOptions
        {
            WebPort = 0,
            UdpPorts = [0],
            RecordingsDir = recordingsDir,
            CarDb = carDb,
            DriverRegistry = new DriverRegistry(Path.Combine(tmpDir, "drivers1.json")),
            Quiet = true
        });
        await using var srv2 = new TelemetryServerHost(new TelemetryServerOptions
        {
            WebPort = 0,
            UdpPorts = [0],
            RecordingsDir = recordingsDir,
            CarDb = carDb,
            DriverRegistry = new DriverRegistry(Path.Combine(tmpDir, "drivers2.json")),
            Quiet = true
        });

        try
        {
            StartedServerInfo info1 = await srv1.StartAsync();
            int udpPort1 = info1.UdpPorts[0];
            using var http1 = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{info1.WebPort}") };

            using HttpResponseMessage startRes = await http1.PostAsync("/api/capture/start", new StringContent("""{"name":"../../fm23-run"}""", Encoding.UTF8, "application/json"));
            await Assert.That((int)startRes.StatusCode).IsEqualTo(200);
            using JsonDocument startDoc = JsonDocument.Parse(await startRes.Content.ReadAsStringAsync());
            await Assert.That(startDoc.RootElement.GetProperty("capture").GetProperty("fileName").GetString()).IsEqualTo("fm23-run.fudp");

            using var sender = new UdpClient(AddressFamily.InterNetwork);
            for (int i = 0; i < 3; i++)
            {
                byte[] pkt = MakeFm23Packet(tsMs: (uint)(12345 + i * 20));
                await sender.SendAsync(pkt, "127.0.0.1", udpPort1);
                await Task.Delay(15);
            }

            // Wait until srv1 ingests all 3 UDP packets
            long deadline = Environment.TickCount64 + 2000;
            while (srv1.UdpPacketsTotal < 3 && Environment.TickCount64 < deadline)
                await Task.Delay(10);

            TelemetryPayloadDto? latest = srv1.LatestPayload;
            await Assert.That(latest).IsNotNull();
            await Assert.That(latest!.Format).IsEqualTo("FM23");
            await Assert.That(latest.TrackOrdinal).IsEqualTo(77);
            await Assert.That(latest.Tires.Wear).IsEquivalentTo([0.111, 0.222, 0.333, 0.444]);
            await Assert.That(latest.Tires.SlipRatio).IsEquivalentTo([0.15, 0.25, 0.35, 0.45]);
            await Assert.That(latest.Tires.SlipAngle[0]).IsEqualTo(0.12);
            await Assert.That(latest.Tires.WheelSpeed[0]).IsEqualTo(55.5);
            await Assert.That(latest.Surface.RumbleIntensity[0]).IsEqualTo(0.8);

            using HttpResponseMessage stopRes = await http1.PostAsync("/api/capture/stop", new StringContent("{}", Encoding.UTF8, "application/json"));
            await Assert.That((int)stopRes.StatusCode).IsEqualTo(200);
            using JsonDocument stopDoc = JsonDocument.Parse(await stopRes.Content.ReadAsStringAsync());
            await Assert.That(stopDoc.RootElement.GetProperty("capture").GetProperty("packetCount").GetInt64()).IsEqualTo(3L);

            string savedFile = Path.Combine(recordingsDir, "fm23-run.fudp");
            await Assert.That(File.Exists(savedFile)).IsTrue();
            ParsedCapture cap = UdpRecorder.ReadCaptureFile(savedFile);
            await Assert.That(cap.Frames.Count).IsEqualTo(3);
            await Assert.That(cap.Frames[0].Port).IsEqualTo((ushort)udpPort1);

            StartedServerInfo info2 = await srv2.StartAsync();
            ReplayResult replayRes = await ReplayRunner.ReplayCaptureAsync(savedFile, new ReplayOptions { Host = "127.0.0.1", Port = info2.UdpPorts[0], Speed = 5 });
            await Assert.That(replayRes.Sent).IsEqualTo(3L);

            long deadline2 = Environment.TickCount64 + 2000;
            while (srv2.UdpPacketsTotal < 3 && Environment.TickCount64 < deadline2)
                await Task.Delay(10);

            await Assert.That(srv2.UdpPacketsTotal).IsEqualTo(3L);
            await Assert.That(srv2.LatestPayload?.TrackOrdinal).IsEqualTo(77);
            await Assert.That(srv2.LatestPayload?.Tires.Wear).IsEquivalentTo([0.111, 0.222, 0.333, 0.444]);
        }
        finally
        {
            Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Test]
    public async Task MultiDriverIsolationWebSocketSwitchingDualPkAndOfflineTimeout()
    {
        string tmpDir = Directory.CreateTempSubdirectory("fh-srv-mp-").FullName;
        var carDb = new CarDatabase(CarsJsonPath, Path.Combine(tmpDir, "custom-cars.json"));
        var driverReg = new DriverRegistry(Path.Combine(tmpDir, "drivers.json"));
        driverReg.SetAlias("10.240.0.3", "朋友A");
        driverReg.SetAlias("10.240.0.4", "朋友B");

        await using var srv = new TelemetryServerHost(new TelemetryServerOptions
        {
            WebPort = 0,
            UdpPorts = [0],
            CarDb = carDb,
            DriverRegistry = driverReg,
            DriverOfflineTimeoutMs = 5000,
            DriverEvictionTimeoutMs = 300_000,
            DriverHousekeepingIntervalMs = 60_000,
            Quiet = true
        });

        try
        {
            StartedServerInfo started = await srv.StartAsync();
            using var ws = new ClientWebSocket();
            await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{started.WebPort}/ws"), CancellationToken.None);

            // Consume initial server:info
            using JsonDocument initInfo = await ReceiveWsJsonMatchingAsync(ws, static el => el.GetProperty("type").GetString() == "server:info", TimeSpan.FromSeconds(3));

            long t0 = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            // Subscribe exclusively to 10.240.0.3
            await SendWsJsonAsync(ws, """{"type":"subscribe","drivers":["10.240.0.3"]}""");
            await Task.Delay(30);

            // Inject concurrent packets from two distinct WireGuard IPs (including IPv4-mapped IPv6 form)
            srv.HandleUdpDatagram(MakeFh6Packet(1000, 50f, 3781, 10f, 20f), "::ffff:10.240.0.3", 40001, 5555, t0);
            srv.HandleUdpDatagram(MakeFh6Packet(1000, 80f, 3672, 300f, 400f), "10.240.0.4", 40002, 5555, t0);

            // Verify buckets are strictly isolated (no data bleed)
            TelemetryPayloadDto? payA = srv.GetDriverLatestPayload("10.240.0.3");
            TelemetryPayloadDto? payB = srv.GetDriverLatestPayload("10.240.0.4");
            await Assert.That(payA).IsNotNull();
            await Assert.That(payB).IsNotNull();
            await Assert.That(payA!.DriverName).IsEqualTo("朋友A");
            await Assert.That(payA.CarOrdinal).IsEqualTo(3781);
            await Assert.That(payA.Speed).IsEqualTo(180.0);
            await Assert.That(payB!.DriverName).IsEqualTo("朋友B");
            await Assert.That(payB.CarOrdinal).IsEqualTo(3672);
            await Assert.That(payB.Speed).IsEqualTo(288.0);

            // Verify WS client subscribed to 10.240.0.3 receives 10.240.0.3 telemetry
            using JsonDocument msgA = await ReceiveWsJsonMatchingAsync(ws, static el => el.GetProperty("type").GetString() == "telemetry", TimeSpan.FromSeconds(3));
            await Assert.That(msgA.RootElement.GetProperty("data").GetProperty("driverId").GetString()).IsEqualTo("10.240.0.3");
            await Assert.That(msgA.RootElement.GetProperty("data").GetProperty("carOrdinal").GetInt32()).IsEqualTo(3781);

            // Switch subscription to 10.240.0.4 -> immediately receives snapshot for 10.240.0.4
            await SendWsJsonAsync(ws, """{"type":"subscribe","drivers":["10.240.0.4"]}""");
            using JsonDocument msgB = await ReceiveWsJsonMatchingAsync(ws, static el => el.GetProperty("type").GetString() == "telemetry" && el.GetProperty("data").GetProperty("driverId").GetString() == "10.240.0.4", TimeSpan.FromSeconds(3));
            await Assert.That(msgB.RootElement.GetProperty("data").GetProperty("carOrdinal").GetInt32()).IsEqualTo(3672);

            // Subscribe to BOTH drivers (Dual PK mode) -> receives both!
            await SendWsJsonAsync(ws, """{"type":"subscribe","drivers":["10.240.0.3","10.240.0.4"]}""");
            await Task.Delay(30);
            srv.HandleUdpDatagram(MakeFh6Packet(2000, 55f, 3781, 15f, 25f), "10.240.0.3", 40001, 5555, t0 + 100);
            srv.HandleUdpDatagram(MakeFh6Packet(2000, 85f, 3672, 310f, 410f), "10.240.0.4", 40002, 5555, t0 + 100);

            var seenInPk = new HashSet<string>(StringComparer.Ordinal);
            long pkDeadline = Environment.TickCount64 + 3000;
            while (seenInPk.Count < 2 && Environment.TickCount64 < pkDeadline)
            {
                using JsonDocument m = await ReceiveWsJsonMatchingAsync(ws, static el => el.GetProperty("type").GetString() == "telemetry", TimeSpan.FromSeconds(2));
                string? id = m.RootElement.GetProperty("data").GetProperty("driverId").GetString();
                if (id is not null) seenInPk.Add(id);
            }
            await Assert.That(seenInPk).Contains("10.240.0.3");
            await Assert.That(seenInPk).Contains("10.240.0.4");

            // Advance time by 6 seconds (past 5s offline timeout): 10.240.0.3 refreshes, 10.240.0.4 goes offline
            srv.HandleUdpDatagram(MakeFh6Packet(8000, 60f, 3781), "10.240.0.3", 40001, 5555, t0 + 6000);
            srv.RunHousekeepingNow(t0 + 6100);

            DriversListEventDto list = srv.GetDriversList(t0 + 6100);
            DriverSummaryDto? dA = list.Drivers.Find(static d => d.Id == "10.240.0.3");
            DriverSummaryDto? dB = list.Drivers.Find(static d => d.Id == "10.240.0.4");
            await Assert.That(dA?.Online).IsTrue();
            await Assert.That(dB?.Online).IsFalse();

            // Advance past 5 minutes eviction -> 10.240.0.4 is automatically cleaned up
            srv.RunHousekeepingNow(t0 + 310_000);
            DriversListEventDto listAfterEvict = srv.GetDriversList(t0 + 310_000);
            await Assert.That(listAfterEvict.Drivers.Count).IsEqualTo(0);
        }
        finally
        {
            Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Test]
    public async Task RealLoopbackDualUdpSourcesAndDualDemoAutoStopWork()
    {
        string tmpDir = Directory.CreateTempSubdirectory("fh-srv-dual-").FullName;
        var carDb = new CarDatabase(CarsJsonPath, Path.Combine(tmpDir, "custom-cars.json"));

        await using var srv = new TelemetryServerHost(new TelemetryServerOptions
        {
            WebPort = 0,
            UdpPorts = [0],
            StartWithDemo = true,
            StartWithDualDemo = true,
            CarDb = carDb,
            DriverRegistry = new DriverRegistry(Path.Combine(tmpDir, "drivers.json")),
            Quiet = true
        });

        try
        {
            StartedServerInfo started = await srv.StartAsync();
            await Assert.That(srv.DemoActive).IsTrue();
            await Assert.That(srv.DemoDual).IsTrue();

            DriversListEventDto demoList = srv.GetDriversList();
            await Assert.That(demoList.Drivers.Exists(static d => d.Id == "demo-1")).IsTrue();
            await Assert.That(demoList.Drivers.Exists(static d => d.Id == "demo-2")).IsTrue();

            // Send real UDP packets from two distinct loopback IPs (127.0.0.1 and 127.0.0.2)
            using var sockA = new UdpClient(new IPEndPoint(IPAddress.Parse("127.0.0.1"), 0));
            using var sockB = new UdpClient(new IPEndPoint(IPAddress.Parse("127.0.0.2"), 0));

            await sockA.SendAsync(MakeFh6Packet(500, 40f, 3781), "127.0.0.1", started.UdpPorts[0]);
            await sockB.SendAsync(MakeFh6Packet(500, 70f, 3672), "127.0.0.1", started.UdpPorts[0]);

            long deadline = Environment.TickCount64 + 2000;
            while ((srv.GetDriverLatestPayload("127.0.0.1") is null || srv.GetDriverLatestPayload("127.0.0.2") is null) && Environment.TickCount64 < deadline)
                await Task.Delay(15);

            // Real UDP automatically stops Demo mode and creates two isolated drivers!
            await Assert.That(srv.DemoActive).IsFalse();
            await Assert.That(srv.GetDriverLatestPayload("127.0.0.1")?.CarOrdinal).IsEqualTo(3781);
            await Assert.That(srv.GetDriverLatestPayload("127.0.0.2")?.CarOrdinal).IsEqualTo(3672);
        }
        finally
        {
            Directory.Delete(tmpDir, recursive: true);
        }
    }
}
