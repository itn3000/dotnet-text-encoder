using System.IO;
using System.Linq;
using System.Text;
using dotnet_text_encoder;
using Xunit;

namespace Dotnet.Text.Encoder.Test;

public class NewlineTest
{
    [Theory]
    [InlineData("cr", Newline.Cr)]
    [InlineData("CR", Newline.Cr)]
    [InlineData("Lf", Newline.Lf)]
    [InlineData("crlf", Newline.Crlf)]
    public void ParseEol(string value, Newline expected)
    {
        Assert.Equal(expected, TextConverter.ParseNewline(value));
    }

    [Theory]
    [InlineData("a\r\nb\nc\rd", Newline.Lf, "a\nb\nc\nd")]
    [InlineData("\r\r\n\nx\r", Newline.Crlf, "\r\n\r\n\r\nx\r\n")]
    [InlineData("\r\n\n\r", Newline.Cr, "\r\r\r")]
    [InlineData("", Newline.Lf, "")]
    [InlineData("no newline", Newline.Crlf, "no newline")]
    public void ReplacesOnlyExistingLineEndings(string input, Newline nl, string expected)
    {
        Assert.Equal(Encoding.UTF8.GetBytes(expected), Replace(Encoding.UTF8.GetBytes(input), nl));
    }

    [Fact]
    public void PreservesNonUtf8BytesAndHandlesCrLfAcrossBuffers()
    {
        var prefix = Enumerable.Repeat((byte)0x81, 4095).ToArray();
        var data = prefix.Concat(new byte[] { 13, 10, 0xff }).ToArray();
        Assert.Equal(prefix.Concat(new byte[] { 10, 0xff }), Replace(data, Newline.Lf));
    }

    [Theory]
    [InlineData(65001)]
    [InlineData(1200)]
    [InlineData(1201)]
    [InlineData(12000)]
    [InlineData(12001)]
    public void PreservesBomAndOnlyMatchesWholeCodeUnits(int codePage)
    {
        var encoding = Encoding.GetEncoding(codePage);
        var bom = encoding.GetPreamble();
        // These characters contain 0x0d and 0x0a in UTF-16 and UTF-32.
        var input = encoding.GetBytes("\u410d\u0a41\r\n例\n");
        var expected = encoding.GetBytes("\u410d\u0a41\r例\r");

        Assert.Equal(bom.Concat(expected), Replace(bom.Concat(input).ToArray(), Newline.Cr));
        Assert.Equal(expected, Replace(input, Newline.Cr, encoding));
    }

    [Fact]
    public void CommandRejectsInvalidEolAndSameFileBeforeWriting()
    {
        var input = Path.GetTempFileName();
        var output = Path.GetTempFileName();
        try
        {
            var commands = new Commands();
            File.WriteAllText(input, "a\r\nb");
            File.WriteAllText(output, "original");
            Assert.NotEqual(0, commands.ReplaceNewlines("invalid", input, output));
            Assert.Equal("original", File.ReadAllText(output));
            Assert.NotEqual(0, commands.ReplaceNewlines("lf", input, input));
            Assert.Equal("a\r\nb", File.ReadAllText(input));
        }
        finally
        {
            File.Delete(input);
            File.Delete(output);
        }
    }

    static byte[] Replace(byte[] data, Newline nl, Encoding encoding = null)
    {
        using var input = new MemoryStream(data);
        using var output = new MemoryStream();
        TextConverter.ReplaceNewlines(input, output, nl, encoding ?? Encoding.UTF8);
        return output.ToArray();
    }
}
