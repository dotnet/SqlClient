// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Linq;
using System.Text;
using Microsoft.Data.SqlClient.Tests.Common;
using Xunit;

namespace Microsoft.Data.SqlClient.UnitTests;

/// <summary>
/// Verifies that newer Windows best-fit mappings are opt-in and leave other writes unchanged.
/// </summary>
[Collection(AppContextSwitchTestCollection.Name)]
public class SqlServerEncodingTests
{
#if NET
    static SqlServerEncodingTests() =>
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
#endif

    /// <summary>
    /// Characters that SQL Server encodes with a best-fit mapping that .NET lacks.
    /// </summary>
    public static TheoryData<int, string, byte[]> BestFitData => new()
    {
        { 437, "\u2007", new byte[] { 0xFF } },
        { 437, "\u2033", new byte[] { 0x22 } },
        { 850, "\u2012", new byte[] { 0x2D } },
        { 874, "\u201A", new byte[] { 0x2C } },
        { 874, "\u2236", new byte[] { 0x3A } },
        { 1250, "\u202F", new byte[] { 0xA0 } },
        { 1251, "\u2010", new byte[] { 0x2D } },
        { 1252, "\u2007", new byte[] { 0xA0 } },
        { 1252, "\u2012", new byte[] { 0x2D } },
        { 1252, "\u2033", new byte[] { 0x22 } },
        { 1253, "\u20A4", new byte[] { 0xA3 } },
        { 1254, "\u2036", new byte[] { 0x22 } },
        { 1255, "\u2044", new byte[] { 0x2F } },
        { 1256, "\u2024", new byte[] { 0x2E } },
        { 1257, "\u2000", new byte[] { 0x20 } },
        { 1258, "\u2035", new byte[] { 0x27 } },
        { 932, "\u3099", new byte[] { 0x81, 0x4A } },
        { 932, "\u309A", new byte[] { 0x81, 0x4B } },
    };

    /// <summary>
    /// Characters that .NET and SQL Server encode the same way.
    /// </summary>
    public static TheoryData<int, string, byte[]> UnchangedEncodingData => new()
    {
        // An existing best fit.
        { 1252, "\u0100", new byte[] { 0x41 } },
        // A character without a best fit.
        { 1252, "\u4E00", new byte[] { 0x3F } },
        // A surrogate pair.
        { 1252, "\uD83D\uDE00", new byte[] { 0x3F, 0x3F } },
        // A mapped double-byte character.
        { 932, "\u2170", new byte[] { 0xFA, 0x40 } },
        // Ordinary text.
        { 1252, "abc\u00E9", new byte[] { 0x61, 0x62, 0x63, 0xE9 } },
    };

    /// <summary>
    /// Verifies that SQL Server's newer best-fit mappings are applied when encoding.
    /// </summary>
    [Theory]
    [MemberData(nameof(BestFitData))]
    public void GetSqlServerEncoding_BestFitCharacter_EncodesBestFit(
        int codePage, string value, byte[] expected)
    {
        // Act
        byte[] actual = SqlServerEncoding.GetSqlServerEncoding(codePage).GetBytes(value);

        // Assert
        Assert.Equal(expected, actual);
    }

    /// <summary>
    /// Verifies that encoding is unchanged for characters .NET already encodes as SQL Server does.
    /// </summary>
    [Theory]
    [MemberData(nameof(UnchangedEncodingData))]
    public void GetSqlServerEncoding_OtherCharacter_EncodesAsDotNet(
        int codePage, string value, byte[] expected)
    {
        // Act
        byte[] actual = SqlServerEncoding.GetSqlServerEncoding(codePage).GetBytes(value);

        // Assert
        Assert.Equal(expected, actual);
    }

    /// <summary>
    /// Verifies that the GetBytes overload used to write parameters applies best fits.
    /// </summary>
    [Fact]
    public void GetSqlServerEncoding_StringOffsetOverload_EncodesBestFit()
    {
        // Arrange
        Encoding encoding = SqlServerEncoding.GetSqlServerEncoding(932);
        byte[] buffer = new byte[encoding.GetMaxByteCount(3)];

        // Act
        int count = encoding.GetBytes("x\u3099y", 0, 3, buffer, 0);

        // Assert
        Assert.Equal(new byte[] { 0x78, 0x81, 0x4A, 0x79 }, buffer.Take(count));
    }

    /// <summary>
    /// Verifies byte limits preserve whole CP932 mappings and UTF-16 surrogate pairs.
    /// </summary>
    [Theory]
    [InlineData("\u3099", 20, 1)]
    [InlineData("\u309A", 2, 1)]
    [InlineData("\u3099", 1, 0)]
    [InlineData("a\u3099\u309A", 4, 2)]
    [InlineData("a\uD83D\uDE00", 2, 1)]
    [InlineData("\u3099\u309A", -1, 2)]
    public void GetCharCountForByteLimit_Cp932Value_ReturnsWholeCharacterPrefix(
        string value, int byteLimit, int expected)
    {
        // Arrange
        Encoding encoding = SqlServerEncoding.GetSqlServerEncoding(932);

        // Act
        int actual = SqlServerEncoding.GetCharCountForByteLimit(encoding, value, byteLimit);

        // Assert
        Assert.Equal(expected, actual);
    }

    /// <summary>
    /// Code pages and the number of BMP characters that SQL Server encodes with a best fit .NET
    /// lacks.
    /// </summary>
    public static TheoryData<int, int> BestFitCountData => new()
    {
        { 437, 11 },
        { 850, 11 },
        { 874, 27 },
        { 932, 2 },
        { 936, 0 },
        { 949, 0 },
        { 950, 0 },
        { 1250, 10 },
        { 1251, 25 },
        { 1252, 11 },
        { 1253, 25 },
        { 1254, 10 },
        { 1255, 26 },
        { 1256, 26 },
        { 1257, 26 },
        { 1258, 26 },
    };

    /// <summary>
    /// Verifies, for every BMP character, that encoding differs from .NET only where .NET emits
    /// "?" and SQL Server has a best fit, and that the number of such characters is as expected.
    /// </summary>
    [Theory]
    [MemberData(nameof(BestFitCountData))]
    public void GetSqlServerEncoding_EveryBmpCharacter_DiffersOnlyByBestFits(
        int codePage, int expectedCount)
    {
        // Arrange
        Encoding encoding = SqlServerEncoding.GetSqlServerEncoding(codePage);
        Encoding dotNet = Encoding.GetEncoding(codePage);
        int count = 0;

        for (int c = 0; c <= 0xFFFF; c++)
        {
            if (c is >= 0xD800 and <= 0xDFFF)
            {
                continue;
            }

            // Act
            string value = ((char)c).ToString();
            byte[] actual = encoding.GetBytes(value);
            byte[] expected = dotNet.GetBytes(value);

            // Assert
            Assert.Equal(actual.Length, encoding.GetByteCount(value));
            if (!actual.SequenceEqual(expected))
            {
                Assert.Equal(new byte[] { 0x3F }, expected);
                Assert.NotEqual(new byte[] { 0x3F }, actual);
                count++;
            }
        }

        Assert.Equal(expectedCount, count);
    }

    /// <summary>
    /// Verifies that the .NET encodings are used when the switch is off.
    /// </summary>
    [Fact]
    public void ForWrite_SwitchOff_PreservesOriginalEncoding()
    {
        // Arrange
        using LocalAppContextSwitchesHelper switches = new();
        switches.UseSqlServerCodePageConversion = false;
        Encoding original = Encoding.GetEncoding(1252);

        // Act
        Encoding actual = SqlServerEncoding.ForWrite(original);

        // Assert
        Assert.Same(original, actual);
    }

    /// <summary>
    /// Verifies that the SQL Server encodings are used when the switch is on.
    /// </summary>
    [Fact]
    public void ForWrite_SwitchOn_AppliesBestFit()
    {
        // Arrange
        using LocalAppContextSwitchesHelper switches = new();
        switches.UseSqlServerCodePageConversion = true;

        // Act
        byte[] bytes = SqlServerEncoding.ForWrite(Encoding.GetEncoding(1252)).GetBytes("\u2012");

        // Assert
        Assert.Equal(new byte[] { 0x2D }, bytes);
    }

    /// <summary>
    /// Verifies that enabling legacy best fits leaves the UTF-8 write encoding unchanged.
    /// </summary>
    [Fact]
    public void ForWrite_SwitchOnWithUtf8_PreservesOriginalEncoding()
    {
        // Arrange
        using LocalAppContextSwitchesHelper switches = new();
        switches.UseSqlServerCodePageConversion = true;
        Encoding original = new UTF8Encoding(false);

        // Act
        Encoding actual = SqlServerEncoding.ForWrite(original);

        // Assert
        Assert.Same(original, actual);
    }
}
