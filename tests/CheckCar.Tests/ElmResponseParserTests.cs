using CheckCar.Core.Elm327;

namespace CheckCar.Tests;

public class ElmResponseParserTests
{
    [Fact]
    public void Can11_SingleFrames_TwoEcus_WithSearchingAndPadding()
    {
        const string raw = "SEARCHING...\r7E8 06 41 00 BE 3F A8 13 00 \r7E9 06 41 00 98 18 80 01 00 \r\r";

        var r = ElmResponseParser.Parse("0100", raw, ObdProtocol.Iso15765_4Can11Bit500, headersOn: true);

        Assert.True(r.IsSuccess);
        Assert.Equal(2, r.Messages.Count);
        Assert.Equal("7E8", r.Messages[0].EcuId);
        Assert.Equal("4100BE3FA813", r.Messages[0].DataHex); // octet de bourrage retiré grâce à la longueur
        Assert.Equal("7E9", r.Messages[1].EcuId);
        Assert.Equal("4100981880 01".Replace(" ", ""), r.Messages[1].DataHex);
    }

    [Fact]
    public void Can11_MultiFrame_Vin_IsReassembled()
    {
        const string raw =
            "7E8 10 14 49 02 01 56 46 31\r" +
            "7E8 21 52 46 42 30 30 58 4A\r" +
            "7E8 22 31 32 33 34 35 36 37\r\r";

        var r = ElmResponseParser.Parse("0902", raw, ObdProtocol.Iso15765_4Can11Bit500, headersOn: true);

        var msg = Assert.Single(r.Messages);
        Assert.Equal(20, msg.Data.Length);
        Assert.Equal("VF1RFB00XJ1234567", System.Text.Encoding.ASCII.GetString(msg.Data, 3, 17));
    }

    [Fact]
    public void Can11_WithoutSpaces_IsParsed()
    {
        const string raw = "7E8064101820765040000\r\r";

        var r = ElmResponseParser.Parse("0101", raw, ObdProtocol.Iso15765_4Can11Bit500, headersOn: true);

        var msg = Assert.Single(r.Messages);
        Assert.Equal("7E8", msg.EcuId);
        Assert.Equal("410182076504", msg.DataHex);
    }

    [Fact]
    public void Can29_HeaderWithSpaces_IsParsed()
    {
        const string raw = "18 DA F1 10 06 41 00 BE 3F A8 13 00\r18 DA F1 18 06 41 00 98 18 80 01 00\r\r";

        var r = ElmResponseParser.Parse("0100", raw, ObdProtocol.Iso15765_4Can29Bit500, headersOn: true);

        Assert.Equal(2, r.Messages.Count);
        Assert.Equal("18DAF110", r.Messages[0].EcuId);
        Assert.Equal("4100BE3FA813", r.Messages[0].DataHex);
        Assert.Equal("18DAF118", r.Messages[1].EcuId);
    }

    [Fact]
    public void Iso9141_ChecksumIsRemoved_AndSourceIsEcuId()
    {
        const string raw = "BUS INIT: ...OK\r48 6B 10 41 00 BE 3E B8 11 CA\r\r";

        var r = ElmResponseParser.Parse("0100", raw, ObdProtocol.Iso9141_2, headersOn: true);

        var msg = Assert.Single(r.Messages);
        Assert.Equal("10", msg.EcuId);
        Assert.Equal("4100BE3EB811", msg.DataHex);
    }

    [Fact]
    public void HeadersOff_MultiFrameIndexedLines_AreConcatenated()
    {
        const string raw = "014\r0: 49 02 01 56 46 31\r1: 52 46 42 30 30 58 4A\r2: 31 32 33 34 35 36 37\r\r";

        var r = ElmResponseParser.Parse("0902", raw, ObdProtocol.Iso15765_4Can11Bit500, headersOn: false);

        var msg = Assert.Single(r.Messages);
        Assert.Equal(20, msg.Data.Length);
        Assert.Equal(0x49, msg.Data[0]);
    }

    [Fact]
    public void Echo_IsIgnored()
    {
        const string raw = "0105\r7E8 03 41 05 80 00 00 00 00\r\r";

        var r = ElmResponseParser.Parse("0105", raw, ObdProtocol.Iso15765_4Can11Bit500, headersOn: true);

        Assert.Equal("410580", Assert.Single(r.Messages).DataHex);
    }

    [Theory]
    [InlineData("NO DATA\r\r", ElmError.NoData)]
    [InlineData("SEARCHING...\rUNABLE TO CONNECT\r\r", ElmError.UnableToConnect)]
    [InlineData("CAN ERROR\r\r", ElmError.CanError)]
    [InlineData("BUS INIT: ...ERROR\r\r", ElmError.BusInitError)]
    [InlineData("?\r\r", ElmError.UnknownCommand)]
    [InlineData("\r\r", ElmError.NoData)]
    public void Errors_AreRecognised(string raw, ElmError expected)
    {
        var r = ElmResponseParser.Parse("0100", raw, ObdProtocol.Iso15765_4Can11Bit500, headersOn: true);

        Assert.False(r.IsSuccess);
        Assert.Equal(expected, r.Error);
    }

    [Theory]
    [InlineData("7E8 06 41 00 BE 3F A8 13 00", "7E8")]
    [InlineData("18 DA F1 10 06 41 00 BE 3F A8 13 00", "18DAF110")]
    [InlineData("48 6B 10 41 00 BE 3E B8 11 CA", "10")]
    public void UnknownProtocol_FramingIsGuessed(string line, string expectedEcu)
    {
        var r = ElmResponseParser.Parse("0100", line + "\r\r", ObdProtocol.Unknown, headersOn: true);

        var msg = Assert.Single(r.Messages);
        Assert.Equal(expectedEcu, msg.EcuId);
        Assert.Equal(0x41, msg.Data[0]);
    }

    [Theory]
    [InlineData("A6", ObdProtocol.Iso15765_4Can11Bit500)]
    [InlineData("3", ObdProtocol.Iso9141_2)]
    [InlineData("A7", ObdProtocol.Iso15765_4Can29Bit500)]
    [InlineData("0", ObdProtocol.Auto)]
    [InlineData("", ObdProtocol.Unknown)]
    [InlineData("?", ObdProtocol.Unknown)]
    public void ParseDpn(string response, ObdProtocol expected) =>
        Assert.Equal(expected, ObdProtocolExtensions.ParseDpn(response));

    [Theory]
    [InlineData("12.6V", 12.6)]
    [InlineData("14,1V", 14.1)]
    [InlineData(" 9.8V ", 9.8)]
    public void ParseVoltage(string line, double expected) =>
        Assert.Equal(expected, Elm327Client.ParseVoltage(line)!.Value, 3);
}
