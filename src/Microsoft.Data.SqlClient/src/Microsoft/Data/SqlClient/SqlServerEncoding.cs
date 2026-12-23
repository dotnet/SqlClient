// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text;

#nullable enable

namespace Microsoft.Data.SqlClient;

/// <summary>
/// Supplies newer Windows best-fit mappings for non-Unicode SQL writes.
/// </summary>
internal static class SqlServerEncoding
{

    // Best-fit mappings that Windows applies when encoding, and that .NET does not, as
    // "unit:bytes" pairs. Derived from the WCTABLE sections of Microsoft's WindowsBestFit tables
    // (https://www.unicode.org/Public/MAPPINGS/VENDORS/MICSFT/WindowsBestFit/).
    private const string WesternBestFits =
        "2008:20 2009:20 200A:20 2012:2D 2015:2D 201B:27 201F:22 2036:22";

    private const string ExtendedBestFits =
        "2000:20 2001:20 2002:20 2003:20 2004:20 2005:20 2006:20 2007:A0 2008:20 2009:20 " +
        "200A:20 2010:2D 2011:2D 2012:2D 201B:27 201F:22 2024:2E 202F:A0 2032:27 2033:22 " +
        "2035:27 2036:22 2044:2F 2236:3A";

    private static readonly Dictionary<int, string> s_bestFits = new()
    {
        [437] = WesternBestFits + " 2007:FF 202F:FF 2033:22",
        [850] = WesternBestFits + " 2007:FF 202F:FF 2033:22",
        [874] = ExtendedBestFits + " 2015:2D 201A:2C 201E:22",
        [932] = "3099:814A 309A:814B",
        [1250] = WesternBestFits + " 2007:A0 202F:A0",
        [1251] = ExtendedBestFits + " 2015:2D",
        [1252] = WesternBestFits + " 2007:A0 202F:A0 2033:22",
        [1253] = ExtendedBestFits + " 20A4:A3",
        [1254] = WesternBestFits + " 2007:A0 202F:A0",
        [1255] = ExtendedBestFits + " 2015:2D 20A4:A3",
        [1256] = ExtendedBestFits + " 2015:2D 20A4:A3",
        [1257] = ExtendedBestFits + " 2015:2D 20A4:A3",
        [1258] = ExtendedBestFits + " 2015:2D 20A4:A3",
    };

    private static readonly ConcurrentDictionary<int, Encoding> s_encodings = new();

    /// <summary>
    /// Gets the opt-in write encoding, preserving the original instance for all other cases.
    /// </summary>
    internal static Encoding ForWrite(Encoding encoding) =>
        LocalAppContextSwitches.UseSqlServerCodePageConversion &&
        s_bestFits.ContainsKey(encoding.CodePage)
            ? GetSqlServerEncoding(encoding.CodePage)
            : encoding;

    /// <summary>
    /// Gets the encoding with newer best-fit mappings, regardless of the
    /// <see cref="LocalAppContextSwitches.UseSqlServerCodePageConversion"/> switch.
    /// </summary>
    internal static Encoding GetSqlServerEncoding(int codePage) =>
        s_encodings.GetOrAdd(codePage, static cp => CreateEncoding(cp));

    /// <summary>
    /// Finds the longest character prefix that fits the byte limit of a legacy code page.
    /// </summary>
    internal static int GetCharCountForByteLimit(Encoding encoding, string value, int byteLimit)
    {
        if (byteLimit <= 0 || encoding.GetByteCount(value) <= byteLimit)
        {
            return value.Length;
        }

        int low = 0;
        int high = value.Length - 1;
        while (low < high)
        {
            int middle = low + (high - low + 1) / 2;
            if (encoding.GetByteCount(value, 0, middle) <= byteLimit)
            {
                low = middle;
            }
            else
            {
                high = middle - 1;
            }
        }

        return low > 0 && char.IsSurrogatePair(value[low - 1], value[low]) ? low - 1 : low;
    }

    private static Encoding CreateEncoding(int codePage)
    {
        Encoding encoding = Encoding.GetEncoding(codePage);

        if (s_bestFits.TryGetValue(codePage, out string? bestFits))
        {
            encoding = Encoding.GetEncoding(
                codePage,
                new BestFitEncoderFallback(encoding, bestFits),
                encoding.DecoderFallback);
        }

        return encoding;
    }

    /// <summary>
    /// Encodes the characters in a best-fit table as the character that the code page encodes to
    /// the table's bytes, and leaves any other character to the encoding's own fallback.
    /// </summary>
    private sealed class BestFitEncoderFallback : EncoderFallback
    {
        private readonly EncoderFallback _inner;

        internal BestFitEncoderFallback(Encoding encoding, string bestFits)
        {
            _inner = encoding.EncoderFallback;
            Replacements = new Dictionary<char, char>();

            foreach (string pair in bestFits.Split(' '))
            {
                int separator = pair.IndexOf(':');
                char unit = (char)Convert.ToInt32(pair.Substring(0, separator), 16);
                string hex = pair.Substring(separator + 1);
                byte[] bytes = new byte[hex.Length / 2];
                for (int i = 0; i < bytes.Length; i++)
                {
                    bytes[i] = Convert.ToByte(hex.Substring(i * 2, 2), 16);
                }

                string decoded = encoding.GetString(bytes);
                if (decoded.Length == 1)
                {
                    Replacements[unit] = decoded[0];
                }
            }
        }

        internal Dictionary<char, char> Replacements { get; }

        public override int MaxCharCount => Math.Max(_inner.MaxCharCount, 1);

        public override EncoderFallbackBuffer CreateFallbackBuffer() =>
            new Buffer(this, _inner.CreateFallbackBuffer());

        public override bool Equals(object? obj) => ReferenceEquals(this, obj);

        public override int GetHashCode() => _inner.GetHashCode();

        private sealed class Buffer : EncoderFallbackBuffer
        {
            private readonly BestFitEncoderFallback _fallback;
            private readonly EncoderFallbackBuffer _inner;
            private bool _useInner;
            private char _replacement;
            private int _remaining;

            internal Buffer(BestFitEncoderFallback fallback, EncoderFallbackBuffer inner)
            {
                _fallback = fallback;
                _inner = inner;
            }

            public override int Remaining => _useInner ? _inner.Remaining : _remaining;

            public override bool Fallback(char charUnknown, int index)
            {
                if (_fallback.Replacements.TryGetValue(charUnknown, out char replacement))
                {
                    _useInner = false;
                    _replacement = replacement;
                    _remaining = 1;
                    return true;
                }

                _useInner = true;
                return _inner.Fallback(charUnknown, index);
            }

            public override bool Fallback(char charUnknownHigh, char charUnknownLow, int index)
            {
                _useInner = true;
                return _inner.Fallback(charUnknownHigh, charUnknownLow, index);
            }

            public override char GetNextChar()
            {
                if (_useInner)
                {
                    return _inner.GetNextChar();
                }

                if (_remaining > 0)
                {
                    _remaining--;
                    return _replacement;
                }

                return '\0';
            }

            public override bool MovePrevious()
            {
                if (_useInner)
                {
                    return _inner.MovePrevious();
                }

                if (_remaining == 0 && _replacement != '\0')
                {
                    _remaining = 1;
                    return true;
                }

                return false;
            }

            public override void Reset()
            {
                _inner.Reset();
                _useInner = false;
                _replacement = '\0';
                _remaining = 0;
            }
        }
    }

}
