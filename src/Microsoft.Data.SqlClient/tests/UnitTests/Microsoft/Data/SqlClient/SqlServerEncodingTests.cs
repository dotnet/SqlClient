// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Linq;
using System.Text;
using Microsoft.Data.SqlClient.Tests.Common;
using Xunit;

namespace Microsoft.Data.SqlClient.UnitTests;

/// <summary>
/// Verifies that <see cref="SqlServerEncoding"/> converts code pages as SQL Server does when the
/// UseSqlServerCodePageConversion switch is on, and as .NET does when it is off.
/// </summary>
[Collection(AppContextSwitchTestCollection.Name)]
public class SqlServerEncodingTests
{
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
    /// Double-byte input that contains a lead byte followed by 0x00.
    /// </summary>
    public static TheoryData<int, byte[], string> DbcsLeadNulData => new()
    {
        { 936, new byte[] { 0x81, 0x00 }, "?\0" },
        { 949, new byte[] { 0xFE, 0x00 }, "?\0" },
        { 950, new byte[] { 0x81, 0x00 }, "?\0" },
        { 932, new byte[] { 0x81, 0x00 }, "\u30FB\0" },
        { 936, new byte[] { 0x61, 0x81, 0x00, 0xD6, 0xD0, 0x62 }, "a?\0\u4E2Db" },
    };

    /// <summary>
    /// UTF-8 input with a lead byte followed by a continuation byte outside its allowed range.
    /// </summary>
    public static TheoryData<byte[], string> Utf8RestrictedPairData => new()
    {
        { new byte[] { 0xE0, 0x80, 0x80 }, "\uFFFD\uFFFD" },
        { new byte[] { 0xED, 0xA0, 0x61 }, "\uFFFDa" },
        { new byte[] { 0xF0, 0x8F, 0x80, 0x80 }, "\uFFFD\uFFFD\uFFFD" },
        { new byte[] { 0x61, 0xF4, 0x90, 0x62 }, "a\uFFFDb" },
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
    /// Verifies that a lead byte followed by 0x00 keeps the 0x00 as U+0000.
    /// </summary>
    [Theory]
    [MemberData(nameof(DbcsLeadNulData))]
    public void GetSqlServerEncoding_DbcsLeadNul_KeepsNul(
        int codePage, byte[] bytes, string expected)
    {
        // Arrange
        Encoding encoding = SqlServerEncoding.GetSqlServerEncoding(codePage);

        // Act
        string actual = encoding.GetString(bytes, 0, bytes.Length);
        int count = encoding.GetCharCount(bytes);

        // Assert
        Assert.Equal(expected, actual);
        Assert.Equal(expected.Length, count);
    }

    /// <summary>
    /// Verifies that a lead byte and a 0x00 split across decoder chunks decode as a pair.
    /// </summary>
    [Fact]
    public void GetDecoder_DbcsLeadNulSplitAcrossChunks_KeepsNul()
    {
        // Arrange
        Decoder decoder = SqlServerEncoding.GetSqlServerEncoding(936).GetDecoder();
        byte[] first = { 0x61, 0x81 };
        byte[] second = { 0x00, 0xD6 };
        byte[] third = { 0xD0, 0x62 };
        char[] chars = new char[16];

        // Act
        int count = decoder.GetChars(first, 0, first.Length, chars, 0, flush: false);
        count += decoder.GetChars(second, 0, second.Length, chars, count, flush: false);
        count += decoder.GetChars(third, 0, third.Length, chars, count, flush: true);

        // Assert
        Assert.Equal("a?\0\u4E2Db", new string(chars, 0, count));
    }

    /// <summary>
    /// Verifies that Decoder.Convert, used by sequential text readers, keeps the 0x00.
    /// </summary>
    [Fact]
    public void GetDecoder_DbcsLeadNulConvert_KeepsNul()
    {
        // Arrange
        Decoder decoder = SqlServerEncoding.GetSqlServerEncoding(932).GetDecoder();
        byte[] bytes = { 0x61, 0x81, 0x00, 0x62 };
        char[] chars = new char[16];

        // Act
        decoder.Convert(bytes, 0, 2, chars, 0, 16, false, out _, out int first, out _);
        decoder.Convert(bytes, 2, 2, chars, first, 16 - first, true, out _, out int second, out _);

        // Assert
        Assert.Equal("a\u30FB\0b", new string(chars, 0, first + second));
    }

    /// <summary>
    /// Verifies that sequential decoding retains the NUL when only one output slot is available.
    /// </summary>
    [Fact]
    public void DecodeChunk_DbcsLeadNulSplitAcrossChunks_RespectsOutputSlice()
    {
        // Arrange
        var decoder = Assert.IsAssignableFrom<SqlServerEncoding.SequentialDecoder>(
            SqlServerEncoding.GetSqlServerEncoding(936).GetDecoder());
        byte[] lead = { 0x81 };
        byte[] nul = { 0 };
        char[] chars = { 'x', 'x', 'x' };

        // Act: complete the split pair with only the middle slot available.
        int first = decoder.DecodeChunk(lead, 1, chars, 1, 1, flush: false);
        int second = decoder.DecodeChunk(nul, 1, chars, 1, 1, flush: true);
        string afterSecond = new(chars);

        // Read the surplus character after the last input byte.
        int buffered = decoder.ReadBufferedChars(chars, 2, 1);
        int end = decoder.ReadBufferedChars(chars, 0, 1);

        // Assert
        Assert.Equal(0, first);
        Assert.Equal(1, second);
        Assert.Equal("x?x", afterSecond);
        Assert.Equal(1, buffered);
        Assert.Equal("x?\0", new string(chars));
        Assert.Equal(0, end);
    }

    /// <summary>
    /// Verifies that one-character sequential reads make progress on multibyte input.
    /// </summary>
    [Theory]
    [InlineData(932, "82A061", "\u3042a")]
    [InlineData(65001, "C3A961", "\u00E9a")]
    [InlineData(65001, "F09F9880", "\uD83D\uDE00")]
    public void DecodeChunk_MultibyteTextInOneCharSlices_PreservesBothChars(
        int codePage, string hex, string expected)
    {
        // Arrange
        var decoder = Assert.IsAssignableFrom<SqlServerEncoding.SequentialDecoder>(
            SqlServerEncoding.GetSqlServerEncoding(codePage).GetDecoder());
        byte[] bytes = Enumerable.Range(0, hex.Length / 2)
            .Select(i => System.Convert.ToByte(hex.Substring(i * 2, 2), 16)).ToArray();
        char[] chars = new char[2];

        // Act
        int first = decoder.DecodeChunk(bytes, bytes.Length, chars, 0, 1, flush: true);
        int second = decoder.ReadBufferedChars(chars, 1, 1);

        // Assert
        Assert.Equal(1, first);
        Assert.Equal(1, second);
        Assert.Equal(expected, new string(chars));
        Assert.False(decoder.HasBufferedChars);
    }

    /// <summary>
    /// Verifies that a restricted UTF-8 pair decodes to one replacement character.
    /// </summary>
    [Theory]
    [MemberData(nameof(Utf8RestrictedPairData))]
    public void GetSqlServerEncoding_Utf8RestrictedPair_DecodesOneReplacement(
        byte[] bytes, string expected)
    {
        // Arrange
        Encoding encoding = SqlServerEncoding.GetSqlServerEncoding(65001);

        // Act
        string actual = encoding.GetString(bytes, 0, bytes.Length);
        int count = encoding.GetCharCount(bytes);

        // Assert
        Assert.Equal(expected, actual);
        Assert.Equal(expected.Length, count);
    }

    /// <summary>
    /// Verifies that a restricted UTF-8 pair split across decoder chunks decodes to one
    /// replacement character.
    /// </summary>
    [Fact]
    public void GetDecoder_Utf8RestrictedPairSplitAcrossChunks_DecodesOneReplacement()
    {
        // Arrange
        Decoder decoder = SqlServerEncoding.GetSqlServerEncoding(65001).GetDecoder();
        byte[] first = { 0x61, 0xED };
        byte[] second = { 0xA0, 0x62, 0xE2, 0x82 };
        byte[] third = { 0xAC };
        char[] chars = new char[16];

        // Act
        int count = decoder.GetChars(first, 0, first.Length, chars, 0, flush: false);
        count += decoder.GetChars(second, 0, second.Length, chars, count, flush: false);
        count += decoder.GetChars(third, 0, third.Length, chars, count, flush: true);

        // Assert
        Assert.Equal("a\uFFFDb\u20AC", new string(chars, 0, count));
    }

    /// <summary>
    /// Verifies that valid text round-trips unchanged through each SQL Server encoding.
    /// </summary>
    [Theory]
    [InlineData(1252, "Hello, world \u00E9\u20AC")]
    [InlineData(932, "\u3053\u3093\u306B\u3061\u306F")]
    [InlineData(936, "\u4E2D\u6587")]
    [InlineData(949, "\uD55C\uAD6D\uC5B4")]
    [InlineData(950, "\u4E2D\u6587")]
    [InlineData(65001, "\u00E9\u20AC\uD83D\uDE00")]
    public void GetSqlServerEncoding_ValidText_RoundTrips(int codePage, string value)
    {
        // Arrange
        Encoding encoding = SqlServerEncoding.GetSqlServerEncoding(codePage);

        // Act
        string actual = encoding.GetString(encoding.GetBytes(value));

        // Assert
        Assert.Equal(value, actual);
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
    /// Double-byte code pages and the character an invalid pair decodes to.
    /// </summary>
    public static TheoryData<int, string> DbcsCodePageData => new()
    {
        { 932, "\u30FB" },
        { 936, "?" },
        { 949, "?" },
        { 950, "?" },
    };

    /// <summary>
    /// Verifies, for every pair of bytes, that decoding matches .NET except that a lead byte
    /// followed by 0x00 decodes to the default character and U+0000.
    /// </summary>
    [Theory]
    [MemberData(nameof(DbcsCodePageData))]
    public void GetSqlServerEncoding_EveryDbcsBytePair_DecodesAsSqlServer(
        int codePage, string defaultChar)
    {
        // Arrange
        Encoding encoding = SqlServerEncoding.GetSqlServerEncoding(codePage);
        Encoding dotNet = Encoding.GetEncoding(codePage);
        byte[] bytes = new byte[2];

        for (int first = 0; first <= 0xFF; first++)
        {
            for (int second = 0; second <= 0xFF; second++)
            {
                bytes[0] = (byte)first;
                bytes[1] = (byte)second;
                string expected = IsLeadByte(codePage, bytes[0]) && second == 0
                    ? defaultChar + "\0"
                    : dotNet.GetString(bytes);

                // Act
                string actual = encoding.GetString(bytes);

                // Assert
                Assert.Equal(expected, actual);
                Assert.Equal(expected.Length, encoding.GetCharCount(bytes));
            }
        }
    }

    /// <summary>
    /// Verifies, for every pair of bytes followed by 0x00, that bytes stay aligned on character
    /// boundaries and that a decoder fed one byte at a time decodes the same text.
    /// </summary>
    [Theory]
    [MemberData(nameof(DbcsCodePageData))]
    public void GetDecoder_EveryDbcsBytePairThenNul_MatchesGetString(
        int codePage, string _)
    {
        // Arrange
        Encoding encoding = SqlServerEncoding.GetSqlServerEncoding(codePage);
        byte[] bytes = new byte[5];
        bytes[0] = 0x61;
        bytes[4] = 0x62;

        for (int first = 0; first <= 0xFF; first++)
        {
            for (int second = 0; second <= 0xFF; second++)
            {
                bytes[1] = (byte)first;
                bytes[2] = (byte)second;
                string head = IsLeadByte(codePage, bytes[1])
                    ? encoding.GetString(bytes, 1, 2) + "\0"
                    : encoding.GetString(bytes, 1, 1) + encoding.GetString(bytes, 2, 2);
                string expected = "a" + head + "b";

                // Act
                string actual = encoding.GetString(bytes);
                string streamed = DecodeByteAtATime(encoding, bytes);

                // Assert
                Assert.Equal(expected, actual);
                Assert.Equal(expected, streamed);
            }
        }
    }

    /// <summary>
    /// Verifies, for every UTF-8 byte from 0x80 followed by every byte and a continuation byte,
    /// that each restricted pair decodes to one replacement character, other input decodes as
    /// .NET does, and a decoder fed one byte at a time decodes the same text.
    /// </summary>
    [Fact]
    public void GetSqlServerEncoding_EveryUtf8BytePair_DecodesAsSqlServer()
    {
        // Arrange
        Encoding encoding = SqlServerEncoding.GetSqlServerEncoding(65001);
        Encoding dotNet = new UTF8Encoding(false);
        byte[] bytes = { 0x61, 0, 0, 0x80, 0x62 };

        for (int lead = 0x80; lead <= 0xFF; lead++)
        {
            for (int trail = 0; trail <= 0xFF; trail++)
            {
                bytes[1] = (byte)lead;
                bytes[2] = (byte)trail;
                string expected = dotNet.GetString(ReplaceRestrictedPairs(bytes));

                // Act
                string actual = encoding.GetString(bytes);
                string streamed = DecodeByteAtATime(encoding, bytes);

                // Assert
                Assert.Equal(expected, actual);
                Assert.Equal(expected.Length, encoding.GetCharCount(bytes));
                Assert.Equal(expected, streamed);
            }
        }
    }

    private static bool IsLeadByte(int codePage, byte value) =>
        codePage == 932
            ? value is >= 0x81 and <= 0x9F or >= 0xE0 and <= 0xFC
            : value is >= 0x81 and <= 0xFE;

    // Replaces, from left to right, each lead byte followed by a continuation byte outside the
    // range that lead allows with one 0xFF byte, as SQL Server decodes such a pair.
    private static byte[] ReplaceRestrictedPairs(byte[] bytes)
    {
        var result = new System.Collections.Generic.List<byte>(bytes.Length);
        for (int i = 0; i < bytes.Length; i++)
        {
            byte trail = i + 1 < bytes.Length ? bytes[i + 1] : (byte)0;
            bool restricted =
                bytes[i] == 0xE0 && trail is >= 0x80 and <= 0x9F ||
                bytes[i] == 0xED && trail is >= 0xA0 and <= 0xBF ||
                bytes[i] == 0xF0 && trail is >= 0x80 and <= 0x8F ||
                bytes[i] == 0xF4 && trail is >= 0x90 and <= 0xBF;
            result.Add(restricted ? (byte)0xFF : bytes[i]);
            if (restricted)
            {
                i++;
            }
        }
        return result.ToArray();
    }

    private static string DecodeByteAtATime(Encoding encoding, byte[] bytes)
    {
        Decoder decoder = encoding.GetDecoder();
        char[] chars = new char[bytes.Length * 2 + 2];
        int count = 0;
        for (int i = 0; i < bytes.Length; i++)
        {
            bool flush = i == bytes.Length - 1;
            count += decoder.GetChars(bytes, i, 1, chars, count, flush);
        }
        return new string(chars, 0, count);
    }

    /// <summary>
    /// Verifies that the .NET encodings are used when the switch is off.
    /// </summary>
    [Fact]
    public void GetEncoding_SwitchOff_UsesDotNetConversion()
    {
        // Arrange
        using LocalAppContextSwitchesHelper switches = new();
        switches.UseSqlServerCodePageConversion = false;
        byte[] malformedUtf8 = { 0xED, 0xA0, 0x61 };

        // Act
        byte[] bytes = SqlServerEncoding.GetEncoding(1252).GetBytes("\u2012");
        string text = SqlServerEncoding.Utf8.GetString(malformedUtf8);

        // Assert
        Assert.Equal(new byte[] { 0x3F }, bytes);
        Assert.Equal(new UTF8Encoding(false).GetString(malformedUtf8), text);
    }

    /// <summary>
    /// Verifies that the SQL Server encodings are used when the switch is on.
    /// </summary>
    [Fact]
    public void GetEncoding_SwitchOn_UsesSqlServerConversion()
    {
        // Arrange
        using LocalAppContextSwitchesHelper switches = new();
        switches.UseSqlServerCodePageConversion = true;

        // Act
        byte[] bytes = SqlServerEncoding.GetEncoding(1252).GetBytes("\u2012");
        string text = SqlServerEncoding.Utf8.GetString(new byte[] { 0xED, 0xA0, 0x61 });

        // Assert
        Assert.Equal(new byte[] { 0x2D }, bytes);
        Assert.Equal("\uFFFDa", text);
    }
}
