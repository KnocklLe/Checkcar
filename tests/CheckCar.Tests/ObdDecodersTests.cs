using CheckCar.Core.Obd;

namespace CheckCar.Tests;

public class ObdDecodersTests
{
    [Fact]
    public void SupportedPids_AreDecodedFromBitmask()
    {
        var pids = ObdDecoders.DecodeSupportedPids(0x00, [0xBE, 0x3F, 0xB8, 0x13]).ToArray();

        byte[] expected =
            [0x01, 0x03, 0x04, 0x05, 0x06, 0x07, 0x0B, 0x0C, 0x0D, 0x0E, 0x0F, 0x10,
             0x11, 0x13, 0x14, 0x15, 0x1C, 0x1F, 0x20];
        Assert.Equal(expected, pids);
    }

    [Fact]
    public void SupportedPids_UseBaseOffset()
    {
        var pids = ObdDecoders.DecodeSupportedPids(0x20, [0x80, 0x00, 0x00, 0x01]).ToArray();

        Assert.Equal(new byte[] { 0x21, 0x40 }, pids);
    }

    [Fact]
    public void MonitorStatus_MilAndCount()
    {
        var s = ObdDecoders.DecodeMonitorStatus([0x83, 0x0F, 0x00, 0x00]);

        Assert.True(s.MilOn);
        Assert.Equal(3, s.DtcCount);
        Assert.True(s.IsCompressionIgnition);
    }

    [Fact]
    public void MonitorStatus_MilOff()
    {
        var s = ObdDecoders.DecodeMonitorStatus([0x00, 0x07, 0x65, 0x00]);

        Assert.False(s.MilOn);
        Assert.Equal(0, s.DtcCount);
        Assert.False(s.IsCompressionIgnition);
    }

    [Fact]
    public void Vin_FromCanMessage()
    {
        byte[] msg = [0x49, 0x02, 0x01, .. "WVWZZZ1KZAW000001"u8.ToArray()];

        Assert.Equal("WVWZZZ1KZAW000001", ObdDecoders.DecodeVin([msg]));
    }

    [Fact]
    public void Vin_FromFiveLegacyMessages_WithLeadingZeros()
    {
        var body = new byte[] { 0, 0, 0 }.Concat("VF1RFB00XJ1234567"u8.ToArray()).ToArray();
        var messages = Enumerable.Range(0, 5)
            .Select(i => new byte[] { 0x49, 0x02, (byte)(i + 1) }.Concat(body.Skip(i * 4).Take(4)).ToArray());

        Assert.Equal("VF1RFB00XJ1234567", ObdDecoders.DecodeVin(messages));
    }

    [Fact]
    public void Vin_TooShort_ReturnsNull() =>
        Assert.Null(ObdDecoders.DecodeVin([[0x49, 0x02, 0x01, 0x41, 0x42]]));

    [Theory]
    [InlineData("P0420", 0x04, 0x20)]
    [InlineData("P0133", 0x01, 0x33)]
    [InlineData("C0035", 0x40, 0x35)]
    [InlineData("B1234", 0x92, 0x34)]
    [InlineData("U0100", 0xC1, 0x00)]
    [InlineData("P2A0F", 0x2A, 0x0F)]
    public void Dtc_EncodeDecode(string code, byte a, byte b)
    {
        Assert.Equal((a, b), DtcCodec.Encode(code));
        Assert.Equal(code, DtcCodec.Decode(a, b));
    }

    [Theory]
    [InlineData("7E8", "Moteur (ECM)")]
    [InlineData("7E9", "Boîte de vitesses (TCM)")]
    [InlineData("18DAF110", "Moteur (ECM)")]
    [InlineData("10", "Moteur (ECM)")]
    public void EcuNames(string id, string expected) =>
        Assert.Equal(expected, ObdDecoders.DescribeEcu(id));

    [Theory]
    [InlineData(null, BatteryLevel.Unknown)]
    [InlineData(11.2, BatteryLevel.Low)]
    [InlineData(12.1, BatteryLevel.Weak)]
    [InlineData(12.6, BatteryLevel.Good)]
    [InlineData(14.1, BatteryLevel.Charging)]
    [InlineData(15.4, BatteryLevel.Overcharge)]
    public void Battery(double? volts, BatteryLevel expected) =>
        Assert.Equal(expected, BatteryAssessment.Assess(volts).Level);
}

public class VinDecoderTests
{
    [Fact]
    public void Renault_France_2018()
    {
        var info = VinDecoder.Decode("VF1RFB00XJ1234567");

        Assert.True(info.IsValidFormat);
        Assert.Equal("Renault", info.Manufacturer);
        Assert.Equal("France", info.Country);
        Assert.Equal(2018, info.ModelYear);
    }

    [Fact]
    public void Volkswagen_Germany()
    {
        var info = VinDecoder.Decode("WVWZZZ1KZAW000001");

        Assert.Equal("Volkswagen", info.Manufacturer);
        Assert.Equal("Allemagne", info.Country);
    }

    [Fact]
    public void ForbiddenLetters_AreInvalid() =>
        Assert.False(VinDecoder.Decode("VF1RFB00XO1234567").IsValidFormat);

    [Theory]
    [InlineData('A', 2026, 2010)]
    [InlineData('Y', 2026, 2000)]
    [InlineData('1', 2026, 2001)]
    [InlineData('T', 2026, 2026)]
    [InlineData('V', 2026, 2027)]
    [InlineData('W', 2026, 1998)]
    [InlineData('I', 2026, null)]
    public void ModelYear(char code, int currentYear, int? expected) =>
        Assert.Equal(expected, VinDecoder.DecodeModelYear(code, currentYear));
}
