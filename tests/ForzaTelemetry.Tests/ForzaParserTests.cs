using System.Buffers.Binary;
using ForzaTelemetry.Core;
using Homealo.Host.Core;

namespace ForzaTelemetry.Tests;

public sealed class ForzaParserTests
{
    private const string CaptureIdleHex =
        "010000009ec48d40fbcf044677b6e6441eb7e6448a0102b9f1ea9438a27187387d854238d06ed0368cb5d73888ca1837189d08b3e2ebfbb8afe08a3f3aa5503c4b11f3390647ff3e88f0003ff324ef3e9373ec3eb67380bb519174bb47d8e1bae358acba00000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000271f123a91a312ba3f7f0eba5f45a0397ebe813bca4c773b20d1ec3a86f1b03a008d8fb900a63a3a00de843980dd37babf0b000004000000530300000200000004000000220000000000000000000000a1fab243c6a54043afdb8c4306fbec38166a46bdd86583b9d95d194322e21843dd821e43dd821e43636630c10000803f0000000000000000000000000000000099776a44000000000000000100000000";

    private const string CaptureLowSpeedHex =
        "01000000fb0d8e40fbcf044677b6e6449b987a45201bfb3cd5a720bdcc603cbf00901a3bb03ea0bd80ee24410bb34b3c094f17395e90c3bb24d48a3fdbef6e3c4fe9df3a960cd03e8b8ecb3ed973fc3eca5bfc3ed8881dbcb3ed21bcb6e6ccbc4875cabcc0ddff4112daff41fd40ff41a142ff41000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000e9fdf3ba8226f03aeb6653bb6fae723bb075203c00b0243c2199ce3cd8b7cc3ce8d694bca4c8a2bc28eda23b98d5a13bbf0b0000040000005303000002000000040000002200000000000000000000005d57ba436d614043c9bf9043b7ef244193892ec637ccd4c15df010434483104311e7154311e7154352bd2ec10000803f0000000000000000000000000000000017296f44000000000000000100000000";

    private const string CaptureAccelHex =
        "01000000f0508e40fbcf044677b6e6446f37c24516f7aa3ffd06783e2fe16940005981bdc2d3aabe42c5d7417da0d1bcae47333c1a4675bcc610813f4975233bfa0dad3a8421d63e3f8bca3e55290d3fdd97063f8303fd3d9b89043e9838493e9ac7543ec845ab42564fab425c49ad426f6fad42000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000000fb1e243c7ac5853ce2a1693c7f57cf3c15d8fd3d9396053e0cc0493e335a563e34f681bc80eda5bc18fd7e3cd8ac323cbf0b000004000000530300000200000004000000220000000000000000000000b183d543bb463f43e8fba143a3c9d741ed208248b7eecc43c0d625435c9c25432b2931432b293143a3fa56420000803f000000000000000000000000000000002d727344000000ff0000000300000000";

    private static string CarsJsonPath => Path.Combine(CliOptions.ResolveAppRoot(), "data", "cars.json");

    [Test]
    public async Task ParsesRealFh5IdleCaptureAccurately()
    {
        ParsedTelemetry p = ForzaParser.Parse(Convert.FromHexString(CaptureIdleHex));
        await Assert.That(p.Format).IsEqualTo("FH4/FH5/FH6");
        await Assert.That(p.IsRaceOn).IsTrue();
        await Assert.That((int)Math.Round(p.EngineMaxRpm)).IsEqualTo(8500);
        await Assert.That((int)Math.Round(p.CurrentEngineRpm)).IsEqualTo(1846);
        await Assert.That(p.SpeedKph).IsLessThan(0.1);
        await Assert.That(p.GearText).IsEqualTo("1");
        await Assert.That(p.Throttle).IsEqualTo(0.0);
        await Assert.That(p.Ordinal).IsEqualTo(3007);
        await Assert.That(p.CarClassText).IsEqualTo("S1");
        await Assert.That(p.CarPerformanceIndex).IsEqualTo(851);
        await Assert.That(ForzaParser.DrivetrainToText(p.DrivetrainType)).IsEqualTo("AWD");
        await Assert.That(p.NumOfCylinders).IsEqualTo(4);
        await Assert.That(p.CarGroup).IsEqualTo(34u);
        await Assert.That(p.TireTempFrontLeft).IsGreaterThan(150.0);
        await Assert.That(p.TireTempCFrontLeft).IsGreaterThan(65.0);
        await Assert.That(p.TireTempCFrontLeft).IsLessThan(72.0);
    }

    [Test]
    public async Task ParsesRealFh5LowSpeedAndAccelCapturesAccurately()
    {
        ParsedTelemetry low = ForzaParser.Parse(Convert.FromHexString(CaptureLowSpeedHex));
        await Assert.That((int)Math.Round(low.CurrentEngineRpm)).IsEqualTo(4010);
        await Assert.That(Math.Abs(low.SpeedKph - 37.1)).IsLessThan(0.2);
        await Assert.That(low.GearText).IsEqualTo("1");
        await Assert.That(low.PositionX).IsGreaterThan(370.0);
        await Assert.That(low.PositionZ).IsGreaterThan(285.0);

        ParsedTelemetry accel = ForzaParser.Parse(Convert.FromHexString(CaptureAccelHex));
        await Assert.That((int)Math.Round(accel.CurrentEngineRpm)).IsEqualTo(6215);
        await Assert.That(Math.Abs(accel.SpeedKph - 97.1)).IsLessThan(0.2);
        await Assert.That(accel.GearText).IsEqualTo("3");
        await Assert.That(accel.Throttle).IsEqualTo(1.0);
        await Assert.That(Math.Abs(accel.PowerKw - 266.5)).IsLessThan(0.2);
        await Assert.That(Math.Abs(accel.Torque - 409.9)).IsLessThan(0.2);
        await Assert.That(Math.Abs(accel.Boost - 53.74)).IsLessThan(0.1);
        await Assert.That(accel.BoostBar).IsGreaterThan(3.6);
        await Assert.That(accel.GForceLong).IsGreaterThan(0.3);
    }

    [Test]
    public async Task ParsesFh6RAndXClassesAndSmashableFields()
    {
        byte[] fh6R = new byte[324];
        BinaryPrimitives.WriteInt32LittleEndian(fh6R.AsSpan(0, 4), 1);
        BinaryPrimitives.WriteSingleLittleEndian(fh6R.AsSpan(8, 4), 9000f);
        BinaryPrimitives.WriteSingleLittleEndian(fh6R.AsSpan(16, 4), 7800f);
        BinaryPrimitives.WriteInt32LittleEndian(fh6R.AsSpan(212, 4), 4120);
        BinaryPrimitives.WriteInt32LittleEndian(fh6R.AsSpan(216, 4), 6);
        BinaryPrimitives.WriteInt32LittleEndian(fh6R.AsSpan(220, 4), 965);
        BinaryPrimitives.WriteInt32LittleEndian(fh6R.AsSpan(224, 4), 1);
        BinaryPrimitives.WriteInt32LittleEndian(fh6R.AsSpan(228, 4), 12);
        BinaryPrimitives.WriteUInt32LittleEndian(fh6R.AsSpan(232, 4), 52u);
        BinaryPrimitives.WriteSingleLittleEndian(fh6R.AsSpan(236, 4), 4.25f);
        BinaryPrimitives.WriteSingleLittleEndian(fh6R.AsSpan(240, 4), 18.5f);
        BinaryPrimitives.WriteSingleLittleEndian(fh6R.AsSpan(256, 4), 65f);
        fh6R[319] = 5;

        ParsedTelemetry autoP = ForzaParser.Parse(fh6R, "auto");
        await Assert.That(autoP.DetectedGame).IsEqualTo("FH6");
        await Assert.That(autoP.CarClassText).IsEqualTo("R");
        await Assert.That(autoP.CarGroup).IsEqualTo(52u);
        await Assert.That(Math.Abs(autoP.SmashableVelDiff - 4.25)).IsLessThan(0.01);
        await Assert.That(Math.Abs(autoP.SmashableMass - 18.5)).IsLessThan(0.01);
        await Assert.That((int)Math.Round(autoP.SpeedKph)).IsEqualTo(234);

        byte[] fh6X = [.. fh6R];
        BinaryPrimitives.WriteInt32LittleEndian(fh6X.AsSpan(216, 4), 7);
        BinaryPrimitives.WriteInt32LittleEndian(fh6X.AsSpan(220, 4), 999);
        ParsedTelemetry autoX = ForzaParser.Parse(fh6X, "auto");
        await Assert.That(autoX.DetectedGame).IsEqualTo("FH6");
        await Assert.That(autoX.CarClassText).IsEqualTo("X");

        await Assert.That(ForzaParser.CarClassToText(6, "fh6", 950)).IsEqualTo("R");
        await Assert.That(ForzaParser.CarClassToText(7, "fh6", 999)).IsEqualTo("X");
        await Assert.That(ForzaParser.CarClassToText(6, "fh5", 999)).IsEqualTo("X");
        await Assert.That(ForzaParser.CarClassToText(6, "auto", 999)).IsEqualTo("X");
        await Assert.That(ForzaParser.CarClassToText(6, "auto", 950)).IsEqualTo("R");
    }

    [Test]
    public async Task SupportsFm7Fm23SledAndSanitizesBadInputs()
    {
        await Assert.That(ForzaParser.DetectPacketFormat(232)?.Format).IsEqualTo("SLED");
        await Assert.That(ForzaParser.DetectPacketFormat(311)?.Format).IsEqualTo("FM7");
        await Assert.That(ForzaParser.DetectPacketFormat(324)?.Format).IsEqualTo("FH4/FH5/FH6");
        await Assert.That(ForzaParser.DetectPacketFormat(331)?.Format).IsEqualTo("FM23");

        byte[] fm7 = new byte[311];
        BinaryPrimitives.WriteInt32LittleEndian(fm7.AsSpan(0, 4), 1);
        BinaryPrimitives.WriteSingleLittleEndian(fm7.AsSpan(232 + 12, 4), 50f);
        fm7[232 + 71] = 255;
        fm7[232 + 75] = 4;
        ParsedTelemetry p7 = ForzaParser.Parse(fm7);
        await Assert.That(p7.Format).IsEqualTo("FM7");
        await Assert.That((int)Math.Round(p7.SpeedKph)).IsEqualTo(180);
        await Assert.That(p7.GearText).IsEqualTo("4");

        byte[] fm23 = new byte[331];
        BinaryPrimitives.WriteInt32LittleEndian(fm23.AsSpan(0, 4), 1);
        BinaryPrimitives.WriteSingleLittleEndian(fm23.AsSpan(311, 4), 0.25f);
        BinaryPrimitives.WriteInt32LittleEndian(fm23.AsSpan(327, 4), 42);
        ParsedTelemetry p23 = ForzaParser.Parse(fm23);
        await Assert.That(p23.Format).IsEqualTo("FM23");
        await Assert.That(p23.TireWearFrontLeft).IsEqualTo(0.25);
        await Assert.That(p23.TrackOrdinal).IsEqualTo(42);

        byte[] sled = new byte[232];
        BinaryPrimitives.WriteInt32LittleEndian(sled.AsSpan(0, 4), 1);
        BinaryPrimitives.WriteSingleLittleEndian(sled.AsSpan(40, 4), 30f);
        ParsedTelemetry ps = ForzaParser.Parse(sled);
        await Assert.That(ps.Format).IsEqualTo("SLED");
        await Assert.That((int)Math.Round(ps.SpeedKph)).IsEqualTo(108);

        await Assert.That(() => ForzaParser.Parse(new byte[100])).Throws<ArgumentOutOfRangeException>();

        byte[] nanBuf = new byte[324];
        BinaryPrimitives.WriteInt32LittleEndian(nanBuf.AsSpan(0, 4), 1);
        BinaryPrimitives.WriteSingleLittleEndian(nanBuf.AsSpan(16, 4), float.NaN);
        BinaryPrimitives.WriteSingleLittleEndian(nanBuf.AsSpan(256, 4), float.PositiveInfinity);
        ParsedTelemetry pn = ForzaParser.Parse(nanBuf);
        await Assert.That(pn.CurrentEngineRpm).IsEqualTo(0.0);
        await Assert.That(pn.Speed).IsEqualTo(0.0);
    }

    [Test]
    public async Task ComputesDerivedDynamicsAndSimulatorPackets()
    {
        byte[] buf = new byte[324];
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(0, 4), 1);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(256, 4), 25f);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(32, 4), 10f);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(40, 4), 17.3205f);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(60, 4), 0.174533f);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(64, 4), -0.261799f);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(72, 4), 0.01f);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(80, 4), 0.02f);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(164, 4), 0.2f);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(168, 4), 0.2f);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(172, 4), 0.9f);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(176, 4), 0.9f);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(84, 4), 1.3f);
        buf[316] = 200;
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(116, 4), 1);
        BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(136, 4), 0.45f);

        ParsedTelemetry p = ForzaParser.Parse(buf);
        await Assert.That(Math.Abs(p.DriftAngleDeg - 30.0)).IsLessThan(0.2);
        await Assert.That(p.HandlingBalance).IsGreaterThan(0.5);
        await Assert.That(Math.Abs(p.PitchDeg - 10.0)).IsLessThan(0.2);
        await Assert.That(Math.Abs(p.RollDeg + 15.0)).IsLessThan(0.2);
        await Assert.That(p.IsAirborne).IsTrue();
        await Assert.That(p.AbsLock).IsTrue();
        await Assert.That(p.OnRumbleStrip).IsTrue();
        await Assert.That(Math.Abs(p.MaxPuddleDepth - 0.45)).IsLessThan(0.01);

        var simFh6 = new TelemetrySimulator("fh6");
        double maxSpeed = 0;
        int maxGear = 0;
        bool sawBrake = false;
        for (int i = 0; i < 1200; i++)
        {
            byte[] pkt = simFh6.Step(1.0 / 60.0);
            ParsedTelemetry sp = ForzaParser.Parse(pkt, "auto");
            await Assert.That(sp.DetectedGame).IsEqualTo("FH6");
            await Assert.That(sp.CarClassText).IsEqualTo("R");
            await Assert.That(sp.CarPerformanceIndex).IsEqualTo(968);
            if (sp.SpeedKph > maxSpeed) maxSpeed = sp.SpeedKph;
            if (sp.GearRaw > maxGear) maxGear = sp.GearRaw;
            if (sp.Brake > 0.1) sawBrake = true;
        }
        await Assert.That(maxSpeed).IsGreaterThan(150.0);
        await Assert.That(maxGear).IsGreaterThanOrEqualTo(4);
        await Assert.That(sawBrake).IsTrue();

        var simRival = new TelemetrySimulator("fh6", TelemetrySimulator.RivalHuracanSto);
        ParsedTelemetry rivalP = ForzaParser.Parse(simRival.Step(1.0 / 60.0), "auto");
        await Assert.That(rivalP.Ordinal).IsEqualTo(3672);
    }

    [Test]
    public async Task CarDatabaseAndDriverRegistryPersistProperly()
    {
        string tmpDir = Directory.CreateTempSubdirectory("fh-db-test-").FullName;
        try
        {
            string customCars = Path.Combine(tmpDir, "custom-cars.json");
            var db = new CarDatabase(CarsJsonPath, customCars);
            await Assert.That(db.GetStats().BuiltinCount).IsGreaterThanOrEqualTo(1000);
            await Assert.That(db.Lookup(3007)?.Name).IsEqualTo("2017 Volkswagen Beetle GRC");
            await Assert.That(db.Lookup(3781)?.Name).IsEqualTo("2023 Porsche 911 GT3 RS");
            await Assert.That(db.Lookup(3672)?.Name).IsEqualTo("2020 Lamborghini Huracan STO");

            CarInfoDto saved = db.SetCustom(99999, "2026 Custom Drift Spec");
            await Assert.That(saved.IsCustom).IsTrue();
            var db2 = new CarDatabase(CarsJsonPath, customCars);
            await Assert.That(db2.Lookup(99999)?.Name).IsEqualTo("2026 Custom Drift Spec");
            db2.RemoveCustom(99999);
            await Assert.That(db2.Lookup(99999)).IsNull();

            // DriverRegistry IP normalization + persistence
            await Assert.That(DriverRegistry.NormalizeDriverId("::ffff:127.0.0.1")).IsEqualTo("127.0.0.1");
            await Assert.That(DriverRegistry.NormalizeDriverId("::1")).IsEqualTo("127.0.0.1");
            await Assert.That(DriverRegistry.NormalizeDriverId("::ffff:10.240.0.3")).IsEqualTo("10.240.0.3");

            string driversPath = Path.Combine(tmpDir, "drivers.json");
            var reg = new DriverRegistry(driversPath, "10.240.0.9=默认好友");
            await Assert.That(reg.ResolveName("10.240.0.9").Name).IsEqualTo("默认好友");

            reg.SetAlias("::ffff:10.240.0.3", "朋友A");
            var reg2 = new DriverRegistry(driversPath);
            (string name, bool hasCustom) = reg2.ResolveName("10.240.0.3");
            await Assert.That(name).IsEqualTo("朋友A");
            await Assert.That(hasCustom).IsTrue();

            reg2.RemoveAlias("10.240.0.3");
            await Assert.That(reg2.ResolveName("10.240.0.3").Name).IsEqualTo("10.240.0.3");
        }
        finally
        {
            Directory.Delete(tmpDir, recursive: true);
        }
    }
}
