// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;

#nullable enable

namespace Microsoft.Data.SqlClient;

/// <summary>
/// Provides the encodings used to convert char, varchar and text values between Unicode and a
/// collation's code page.
/// </summary>
/// <remarks>
/// By default these are the .NET encodings. When the
/// <see cref="LocalAppContextSwitches.UseSqlServerCodePageConversion"/> switch is on, they
/// convert as SQL Server does instead:
/// <list type="bullet">
/// <item>Encoding applies the best-fit mappings of newer Windows versions, which .NET lacks and
/// encodes as '?'. Older SQL Server hosts also encode these characters as '?'.</item>
/// <item>Decoding a double-byte code page keeps a 0x00 byte that follows a lead byte, which .NET
/// drops.</item>
/// <item>Decoding UTF-8 turns a lead byte followed by a continuation byte outside of its allowed
/// range (an overlong form, a surrogate or a code point above U+10FFFF) into one replacement
/// character, where .NET produces two.</item>
/// </list>
/// </remarks>
internal static class SqlServerEncoding
{
    private const int Utf8CodePage = 65001;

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

    private static readonly Encoding s_utf8 =
        new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    private static readonly Encoding s_sqlServerUtf8 = new SqlServerUtf8Encoding(s_utf8);

    private static readonly ConcurrentDictionary<int, Encoding> s_encodings = new();

#if NET
    static SqlServerEncoding()
    {
        // Code pages other than UTF-8 and UTF-16 need the code pages provider on .NET.
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }
#endif

    /// <summary>
    /// Gets the encoding for UTF-8 collations, which does not emit a byte order mark.
    /// </summary>
    internal static Encoding Utf8 =>
        LocalAppContextSwitches.UseSqlServerCodePageConversion ? s_sqlServerUtf8 : s_utf8;

    /// <summary>
    /// Gets the encoding for a collation's code page.
    /// </summary>
    internal static Encoding GetEncoding(int codePage) =>
        LocalAppContextSwitches.UseSqlServerCodePageConversion
            ? GetSqlServerEncoding(codePage)
            : Encoding.GetEncoding(codePage);

    /// <summary>
    /// Gets the encoding that converts a code page as SQL Server does, regardless of the
    /// <see cref="LocalAppContextSwitches.UseSqlServerCodePageConversion"/> switch.
    /// </summary>
    internal static Encoding GetSqlServerEncoding(int codePage) =>
        codePage == Utf8CodePage
            ? s_sqlServerUtf8
            : s_encodings.GetOrAdd(codePage, static cp => CreateEncoding(cp));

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

        return DbcsEncoding.IsDbcsCodePage(codePage)
            ? new DbcsEncoding(encoding)
            : encoding;
    }

    #region Best fit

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

    #endregion

    #region Double-byte code pages

    /// <summary>
    /// Decodes a double-byte code page as SQL Server does, keeping a 0x00 byte that follows a lead
    /// byte as U+0000 after the character the pair decodes to. Encoding is unchanged.
    /// </summary>
    private sealed class DbcsEncoding : Encoding
    {
        private readonly Encoding _inner;
        private readonly bool _isShiftJis;
        private readonly string?[] _leadNulChars = new string?[256];

        internal DbcsEncoding(Encoding inner)
            : base(inner.CodePage, inner.EncoderFallback, inner.DecoderFallback)
        {
            _inner = inner;
            _isShiftJis = inner.CodePage == 932;
        }

        internal Encoding Inner => _inner;

        public override string EncodingName => _inner.EncodingName;

        public override string WebName => _inner.WebName;

        public override bool IsSingleByte => false;

        internal static bool IsDbcsCodePage(int codePage) =>
            codePage is 932 or 936 or 949 or 950;

        internal bool IsLeadByte(byte value) =>
            _isShiftJis
                ? value is >= 0x81 and <= 0x9F or >= 0xE0 and <= 0xFC
                : value is >= 0x81 and <= 0xFE;

        // The characters a lead byte followed by 0x00 decodes to.
        internal string GetLeadNulChars(byte lead)
        {
            string? chars = _leadNulChars[lead];
            if (chars == null)
            {
                chars = _inner.GetString(new[] { lead, (byte)0 });
                if (chars.Length == 0 || chars[chars.Length - 1] != '\0')
                {
                    chars += '\0';
                }
                _leadNulChars[lead] = chars;
            }
            return chars;
        }

        public override int GetByteCount(char[] chars, int index, int count) =>
            _inner.GetByteCount(chars, index, count);

        public override int GetByteCount(string s) => _inner.GetByteCount(s);

        public override unsafe int GetByteCount(char* chars, int count) =>
            _inner.GetByteCount(chars, count);

        public override int GetBytes(
            char[] chars, int charIndex, int charCount, byte[] bytes, int byteIndex) =>
            _inner.GetBytes(chars, charIndex, charCount, bytes, byteIndex);

        public override int GetBytes(
            string s, int charIndex, int charCount, byte[] bytes, int byteIndex) =>
            _inner.GetBytes(s, charIndex, charCount, bytes, byteIndex);

        public override unsafe int GetBytes(
            char* chars, int charCount, byte* bytes, int byteCount) =>
            _inner.GetBytes(chars, charCount, bytes, byteCount);

        public override Encoder GetEncoder() => _inner.GetEncoder();

        public override int GetMaxByteCount(int charCount) => _inner.GetMaxByteCount(charCount);

        public override int GetMaxCharCount(int byteCount) =>
            Math.Max(_inner.GetMaxCharCount(byteCount), byteCount + 1);

        public override int GetCharCount(byte[] bytes, int index, int count)
        {
            ValidateBytes(bytes, index, count);
            return Decode(bytes, index, count, null, 0);
        }

        public override int GetChars(
            byte[] bytes, int byteIndex, int byteCount, char[] chars, int charIndex)
        {
            ValidateBytes(bytes, byteIndex, byteCount);
            if (chars == null)
            {
                throw new ArgumentNullException(nameof(chars));
            }
            if (charIndex < 0 || charIndex > chars.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(charIndex));
            }
            return Decode(bytes, byteIndex, byteCount, chars, charIndex);
        }

        public override string GetString(byte[] bytes, int index, int count)
        {
            ValidateBytes(bytes, index, count);
            if (!HasLeadNul(bytes, index, count))
            {
                return _inner.GetString(bytes, index, count);
            }

            char[] chars = new char[Decode(bytes, index, count, null, 0)];
            Decode(bytes, index, count, chars, 0);
            return new string(chars);
        }

        public override Decoder GetDecoder() => new DbcsDecoder(this);

        private bool HasLeadNul(byte[] bytes, int index, int count)
        {
            int end = index + count;
            for (int i = index; i < end; i++)
            {
                if (IsLeadByte(bytes[i]))
                {
                    i++;
                    if (i < end && bytes[i] == 0)
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        // Decodes complete characters, or counts them when chars is null. A lead byte at the end
        // of the input is decoded on its own.
        internal int Decode(byte[] bytes, int index, int count, char[]? chars, int charIndex)
        {
            int end = index + count;
            int start = index;
            int produced = 0;
            int i = index;

            while (i < end)
            {
                if (!IsLeadByte(bytes[i]))
                {
                    i++;
                    continue;
                }

                if (i + 1 < end && bytes[i + 1] == 0)
                {
                    produced += DecodeSegment(bytes, start, i - start, chars, charIndex + produced);
                    produced += Append(GetLeadNulChars(bytes[i]), chars, charIndex + produced);
                    i += 2;
                    start = i;
                    continue;
                }

                i += 2;
            }

            produced += DecodeSegment(bytes, start, end - start, chars, charIndex + produced);
            return produced;
        }

        private int DecodeSegment(byte[] bytes, int index, int count, char[]? chars, int charIndex)
        {
            if (count == 0)
            {
                return 0;
            }

            return chars == null
                ? _inner.GetCharCount(bytes, index, count)
                : _inner.GetChars(bytes, index, count, chars, charIndex);
        }

        internal static int Append(string value, char[]? chars, int charIndex)
        {
            if (chars != null)
            {
                if (chars.Length - charIndex < value.Length)
                {
                    throw new ArgumentException(null, nameof(chars));
                }
                value.CopyTo(0, chars, charIndex, value.Length);
            }
            return value.Length;
        }
    }

    /// <summary>
    /// A stateful decoder for <see cref="DbcsEncoding"/> that keeps a lead byte at the end of a
    /// chunk until the next chunk, so that a pair split across chunks decodes as a whole.
    /// </summary>
    private sealed class DbcsDecoder : SequentialDecoder
    {
        private readonly DbcsEncoding _encoding;
        private readonly byte[] _pair = new byte[2];
        private int _pendingLead = -1;

        internal DbcsDecoder(DbcsEncoding encoding)
        {
            _encoding = encoding;
        }

        public override int GetCharCount(byte[] bytes, int index, int count) =>
            GetCharCount(bytes, index, count, flush: false);

        public override int GetCharCount(byte[] bytes, int index, int count, bool flush)
        {
            ValidateBytes(bytes, index, count);
            return Process(bytes, index, count, null, 0, flush, commit: false);
        }

        public override int GetChars(
            byte[] bytes, int byteIndex, int byteCount, char[] chars, int charIndex) =>
            GetChars(bytes, byteIndex, byteCount, chars, charIndex, flush: false);

        public override int GetChars(
            byte[] bytes, int byteIndex, int byteCount, char[] chars, int charIndex, bool flush)
        {
            ValidateBytes(bytes, byteIndex, byteCount);
            if (chars == null)
            {
                throw new ArgumentNullException(nameof(chars));
            }
            return Process(bytes, byteIndex, byteCount, chars, charIndex, flush, commit: true);
        }

        public override void Reset()
        {
            base.Reset();
            _pendingLead = -1;
        }

        private int Process(
            byte[] bytes,
            int index,
            int count,
            char[]? chars,
            int charIndex,
            bool flush,
            bool commit)
        {
            int produced = 0;

            // Complete the lead byte kept from the previous chunk.
            if (_pendingLead >= 0)
            {
                if (count == 0)
                {
                    if (!flush)
                    {
                        return 0;
                    }

                    _pair[0] = (byte)_pendingLead;
                    produced = DecodePair(1, chars, charIndex);
                    if (commit)
                    {
                        _pendingLead = -1;
                    }
                    return produced;
                }

                _pair[0] = (byte)_pendingLead;
                _pair[1] = bytes[index];
                produced = DecodePair(2, chars, charIndex);
                index++;
                count--;
            }

            // Keep a lead byte at the end of the chunk for the next one.
            int newPendingLead = -1;
            if (!flush && EndsWithLeadByte(bytes, index, count))
            {
                newPendingLead = bytes[index + count - 1];
                count--;
            }

            produced += _encoding.Decode(bytes, index, count, chars, charIndex + produced);

            if (commit)
            {
                _pendingLead = newPendingLead;
            }
            return produced;
        }

        private int DecodePair(int length, char[]? chars, int charIndex)
        {
            if (length == 2 && _pair[1] == 0)
            {
                return DbcsEncoding.Append(_encoding.GetLeadNulChars(_pair[0]), chars, charIndex);
            }

            return chars == null
                ? _encoding.Inner.GetCharCount(_pair, 0, length)
                : _encoding.Inner.GetChars(_pair, 0, length, chars, charIndex);
        }

        private bool EndsWithLeadByte(byte[] bytes, int index, int count)
        {
            int end = index + count;
            int i = index;
            while (i < end)
            {
                if (_encoding.IsLeadByte(bytes[i]))
                {
                    if (i + 1 == end)
                    {
                        return true;
                    }
                    i += 2;
                }
                else
                {
                    i++;
                }
            }
            return false;
        }
    }

    #endregion

    #region UTF-8

    /// <summary>
    /// Decodes UTF-8 as SQL Server does, turning a lead byte followed by a continuation byte
    /// outside of its allowed range into one replacement character. Encoding is unchanged.
    /// </summary>
    private sealed class SqlServerUtf8Encoding : Encoding
    {
        // Never valid in UTF-8, so it decodes to one replacement character.
        private const byte InvalidByte = 0xFF;

        private readonly Encoding _inner;

        internal SqlServerUtf8Encoding(Encoding inner)
            : base(Utf8CodePage, inner.EncoderFallback, inner.DecoderFallback)
        {
            _inner = inner;
        }

        internal Encoding Inner => _inner;

        public override string EncodingName => _inner.EncodingName;

        public override string WebName => _inner.WebName;

        public override bool IsSingleByte => false;

        // A lead byte that restricts the range of the continuation byte after it.
        internal static bool IsRestrictedLead(byte value) =>
            value is 0xE0 or 0xED or 0xF0 or 0xF4;

        // A lead byte followed by a continuation byte outside of the range it allows.
        internal static bool IsRestrictedPair(byte lead, byte trail) =>
            lead switch
            {
                0xE0 => trail is >= 0x80 and <= 0x9F,
                0xED => trail is >= 0xA0 and <= 0xBF,
                0xF0 => trail is >= 0x80 and <= 0x8F,
                0xF4 => trail is >= 0x90 and <= 0xBF,
                _ => false,
            };

        internal static bool HasRestrictedPair(byte[] bytes, int index, int count)
        {
            int end = index + count - 1;
            for (int i = index; i < end; i++)
            {
                if (IsRestrictedPair(bytes[i], bytes[i + 1]))
                {
                    return true;
                }
            }
            return false;
        }

        // Copies the bytes, replacing each restricted pair with one invalid byte.
        internal static byte[] ReplaceRestrictedPairs(
            byte[] bytes, int index, int count, out int length)
        {
            byte[] result = new byte[count];
            int end = index + count;
            length = 0;
            for (int i = index; i < end; i++)
            {
                if (i + 1 < end && IsRestrictedPair(bytes[i], bytes[i + 1]))
                {
                    result[length++] = InvalidByte;
                    i++;
                }
                else
                {
                    result[length++] = bytes[i];
                }
            }
            return result;
        }

        public override int GetByteCount(char[] chars, int index, int count) =>
            _inner.GetByteCount(chars, index, count);

        public override int GetByteCount(string s) => _inner.GetByteCount(s);

        public override unsafe int GetByteCount(char* chars, int count) =>
            _inner.GetByteCount(chars, count);

        public override int GetBytes(
            char[] chars, int charIndex, int charCount, byte[] bytes, int byteIndex) =>
            _inner.GetBytes(chars, charIndex, charCount, bytes, byteIndex);

        public override int GetBytes(
            string s, int charIndex, int charCount, byte[] bytes, int byteIndex) =>
            _inner.GetBytes(s, charIndex, charCount, bytes, byteIndex);

        public override unsafe int GetBytes(
            char* chars, int charCount, byte* bytes, int byteCount) =>
            _inner.GetBytes(chars, charCount, bytes, byteCount);

        public override Encoder GetEncoder() => _inner.GetEncoder();

        public override int GetMaxByteCount(int charCount) => _inner.GetMaxByteCount(charCount);

        public override int GetMaxCharCount(int byteCount) => _inner.GetMaxCharCount(byteCount);

        public override int GetCharCount(byte[] bytes, int index, int count)
        {
            ValidateBytes(bytes, index, count);
            if (!HasRestrictedPair(bytes, index, count))
            {
                return _inner.GetCharCount(bytes, index, count);
            }

            byte[] replaced = ReplaceRestrictedPairs(bytes, index, count, out int length);
            return _inner.GetCharCount(replaced, 0, length);
        }

        public override int GetChars(
            byte[] bytes, int byteIndex, int byteCount, char[] chars, int charIndex)
        {
            ValidateBytes(bytes, byteIndex, byteCount);
            if (!HasRestrictedPair(bytes, byteIndex, byteCount))
            {
                return _inner.GetChars(bytes, byteIndex, byteCount, chars, charIndex);
            }

            byte[] replaced = ReplaceRestrictedPairs(bytes, byteIndex, byteCount, out int length);
            return _inner.GetChars(replaced, 0, length, chars, charIndex);
        }

        public override string GetString(byte[] bytes, int index, int count)
        {
            ValidateBytes(bytes, index, count);
            if (!HasRestrictedPair(bytes, index, count))
            {
                return _inner.GetString(bytes, index, count);
            }

            byte[] replaced = ReplaceRestrictedPairs(bytes, index, count, out int length);
            return _inner.GetString(replaced, 0, length);
        }

        public override Decoder GetDecoder() => new SqlServerUtf8Decoder(_inner.GetDecoder());
    }

    /// <summary>
    /// A stateful decoder for <see cref="SqlServerUtf8Encoding"/> that keeps a restricting lead
    /// byte at the end of a chunk until the next chunk, so that a restricted pair split across
    /// chunks decodes to one replacement character.
    /// </summary>
    private sealed class SqlServerUtf8Decoder : SequentialDecoder
    {
        private readonly Decoder _inner;
        private int _pendingLead = -1;

        internal SqlServerUtf8Decoder(Decoder inner)
        {
            _inner = inner;
        }

        public override int GetCharCount(byte[] bytes, int index, int count) =>
            GetCharCount(bytes, index, count, flush: false);

        public override int GetCharCount(byte[] bytes, int index, int count, bool flush)
        {
            ValidateBytes(bytes, index, count);
            byte[] input =
                Prepare(bytes, index, count, flush, out int inputIndex, out int inputCount, out _);
            return _inner.GetCharCount(input, inputIndex, inputCount, flush);
        }

        public override int GetChars(
            byte[] bytes, int byteIndex, int byteCount, char[] chars, int charIndex) =>
            GetChars(bytes, byteIndex, byteCount, chars, charIndex, flush: false);

        public override int GetChars(
            byte[] bytes, int byteIndex, int byteCount, char[] chars, int charIndex, bool flush)
        {
            ValidateBytes(bytes, byteIndex, byteCount);
            byte[] input =
                Prepare(
                    bytes,
                    byteIndex,
                    byteCount,
                    flush,
                    out int inputIndex,
                    out int inputCount,
                    out int newPendingLead);
            int produced = _inner.GetChars(input, inputIndex, inputCount, chars, charIndex, flush);
            _pendingLead = newPendingLead;
            return produced;
        }

        public override void Reset()
        {
            base.Reset();
            _inner.Reset();
            _pendingLead = -1;
        }

        // Returns the bytes to pass to the inner decoder: the kept lead byte and this chunk, less
        // a restricting lead byte at its end, with each restricted pair replaced.
        private byte[] Prepare(
            byte[] bytes,
            int index,
            int count,
            bool flush,
            out int inputIndex,
            out int inputCount,
            out int newPendingLead)
        {
            newPendingLead = -1;
            int end = index + count;
            if (!flush && count > 0 && SqlServerUtf8Encoding.IsRestrictedLead(bytes[end - 1]))
            {
                newPendingLead = bytes[end - 1];
                count--;
            }
            else if (!flush && count == 0 && _pendingLead >= 0)
            {
                newPendingLead = _pendingLead;
                inputIndex = 0;
                inputCount = 0;
                return Array.Empty<byte>();
            }

            byte[] input = bytes;
            if (_pendingLead >= 0)
            {
                input = new byte[count + 1];
                input[0] = (byte)_pendingLead;
                Buffer.BlockCopy(bytes, index, input, 1, count);
                index = 0;
                count++;
            }

            if (SqlServerUtf8Encoding.HasRestrictedPair(input, index, count))
            {
                input =
                    SqlServerUtf8Encoding.ReplaceRestrictedPairs(input, index, count, out count);
                index = 0;
            }

            inputIndex = index;
            inputCount = count;
            return input;
        }
    }

    #endregion

    // Both sequential readers own the input chunk once it has been read from the wire.
    // Decode it once and retain any characters that do not fit in the caller's slice.
    internal abstract class SequentialDecoder : Decoder
    {
        private byte[] _inputBuffer = Array.Empty<byte>();
        private char[]? _bufferedChars;
        private int _bufferedOffset;

        internal bool HasBufferedChars => _bufferedChars != null;

        internal byte[] GetInputBuffer(int count)
        {
            if (_inputBuffer.Length < count)
            {
                _inputBuffer = new byte[count];
            }
            return _inputBuffer;
        }

        internal int ReadBufferedChars(char[]? chars, int index, int count)
        {
            if (_bufferedChars == null)
            {
                return 0;
            }

            int copied = Math.Min(count, _bufferedChars.Length - _bufferedOffset);
            if (chars != null)
            {
                Array.Copy(_bufferedChars, _bufferedOffset, chars, index, copied);
            }
            _bufferedOffset += copied;
            if (_bufferedOffset == _bufferedChars.Length)
            {
                _bufferedChars = null;
                _bufferedOffset = 0;
            }
            return copied;
        }

        internal int DecodeChunk(
            byte[] bytes, int byteCount, char[] chars, int index, int count, bool flush)
        {
            Debug.Assert(!HasBufferedChars);
            int needed = GetCharCount(bytes, 0, byteCount, flush);
            if (needed <= count)
            {
                return GetChars(bytes, 0, byteCount, chars, index, flush);
            }

            char[] decoded = new char[needed];
            GetChars(bytes, 0, byteCount, decoded, 0, flush);
            _bufferedChars = decoded;
            return ReadBufferedChars(chars, index, count);
        }

        public override void Reset()
        {
            _bufferedChars = null;
            _bufferedOffset = 0;
        }
    }

    private static void ValidateBytes(byte[] bytes, int index, int count)
    {
        if (bytes == null)
        {
            throw new ArgumentNullException(nameof(bytes));
        }
        if (index < 0 || count < 0 || bytes.Length - index < count)
        {
            throw new ArgumentOutOfRangeException(index < 0 ? nameof(index) : nameof(count));
        }
    }
}
