// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Data.SqlTypes;
using System.Reflection;
using Microsoft.Data.SqlClient.Parser;
using Microsoft.Data.SqlClient.Parser.Tokens;
using Xunit;

namespace Microsoft.Data.SqlClient.UnitTests
{
    /// <summary>
    /// Guards the type identity and wire representation of bulk-copy variant values.
    /// </summary>
    public class SqlBulkCopyVariantTests : IDisposable
    {
        private readonly TdsParser _parser = new TdsParser(false, false);

        /// <summary>
        /// Releases the parser state after each wire-format test.
        /// </summary>
        public void Dispose() => _parser._physicalStateObj.Dispose();

        /// <summary>
        /// Money must retain its type through validation and use the signed, scaled money payload.
        /// </summary>
        [Theory]
        [InlineData(12300L)]
        [InlineData(-12345L)]
        [InlineData(0L)]
        [InlineData(1L)]
        [InlineData(long.MinValue)]
        [InlineData(long.MaxValue)]
        public void MoneyRetainsTypeAndPayload(long scaledValue)
        {
            // Money is a signed 64-bit integer scaled by 10,000. Validation must not flatten it
            // to decimal, since the writer would then choose the numeric variant token.
            SqlMoney money = new SqlMoney(scaledValue / 10000m);
            object value = ValidateVariant(money);
            Assert.Equal(money, Assert.IsType<SqlMoney>(value));

            TdsParserStateObject state = _parser._physicalStateObj;
            int start = state._outBytesUsed;
            Assert.Null(_parser.WriteSqlVariantDataRowValue(value, state));

            // Four-byte length, type token, zero property bytes, then eight payload bytes.
            // TDS money puts the high 32-bit word first; each word is little-endian.
            Assert.Equal(14, state._outBytesUsed - start);
            Assert.Equal(10, BitConverter.ToInt32(state._outBuff, start));
            Assert.Equal(TdsEnums.SQLMONEY, state._outBuff[start + 4]);
            Assert.Equal(0, state._outBuff[start + 5]);
            Assert.Equal(unchecked((int)(scaledValue >> 32)), BitConverter.ToInt32(state._outBuff, start + 6));
            Assert.Equal(unchecked((uint)scaledValue), BitConverter.ToUInt32(state._outBuff, start + 10));
        }

        /// <summary>
        /// Smallmoney retains its four-byte signed payload instead of widening the variant to money.
        /// </summary>
        [Theory]
        [InlineData(int.MinValue)]
        [InlineData(-12345)]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(int.MaxValue)]
        public void SmallMoneyRetainsTypeAndPayload(int scaledValue)
        {
            TdsParserStateObject state = _parser._physicalStateObj;
            int start = state._outBytesUsed;
            _parser.WriteSqlVariantMoney(new SqlMoney(scaledValue / 10000m), state, isSmallMoney: true);

            // Smallmoney has the same variant header but a single signed 32-bit scaled payload.
            Assert.Equal(10, state._outBytesUsed - start);
            Assert.Equal(6, BitConverter.ToInt32(state._outBuff, start));
            Assert.Equal(TdsEnums.SQLMONEY4, state._outBuff[start + 4]);
            Assert.Equal(0, state._outBuff[start + 5]);
            Assert.Equal(scaledValue, BitConverter.ToInt32(state._outBuff, start + 6));
        }

        /// <summary>
        /// Cloning preserves the money subtype while reusing a buffer does not leak it into later rows.
        /// </summary>
        [Fact]
        public void MoneyBufferPreservesAndClearsSmallMoneyMetadata()
        {
            SqlBuffer buffer = new SqlBuffer();
            buffer.SetToMoney(-12345, isSmallMoney: true);
            SqlBuffer clone = SqlBuffer.CloneBufferArray(new[] { buffer })[0];
            Assert.True(clone.IsSmallMoney);
            Assert.Equal(SqlBuffer.StorageType.Money, clone.VariantInternalStorageType);
            Assert.Equal(new SqlMoney(-1.2345m), clone.SqlMoney);

            // Reuse the original for money and null while the clone retains its smallmoney identity.
            buffer.Clear();
            Assert.False(buffer.IsSmallMoney);
            buffer.SetToMoney(12300);
            Assert.False(buffer.IsSmallMoney);
            Assert.Equal(new SqlMoney(1.23m), buffer.SqlMoney);
            Assert.True(clone.IsSmallMoney);

            buffer.Clear();
            buffer.SetToNullOfType(SqlBuffer.StorageType.Money);
            Assert.True(buffer.IsNull);
            Assert.False(buffer.IsSmallMoney);
        }

        /// <summary>
        /// Decrypted money values use their source type, not the normalized eight-byte payload length.
        /// </summary>
        [Theory]
        [InlineData(TdsEnums.SQLMONEY4, 4, true)]
        [InlineData(TdsEnums.SQLMONEYN, 4, true)]
        [InlineData(TdsEnums.SQLMONEY, 8, false)]
        [InlineData(TdsEnums.SQLMONEYN, 8, false)]
        public void DecryptedMoneyRetainsSourceType(int tdsType, int length, bool isSmallMoney)
        {
            SqlBuffer buffer = new SqlBuffer();
            TdsTypeInfo metadata = new TdsTypeInfo
            {
                BaseTypeInfo = new TdsTypeInfo { TdsType = (byte)tdsType, length = length }
            };
            // Always Encrypted normalizes both subtypes to eight bytes. This encodes -1.2345;
            // the original type/length, including nullable SQLMONEYN, must determine the subtype.
            byte[] normalized = { 0xff, 0xff, 0xff, 0xff, 0xc7, 0xcf, 0xff, 0xff };

            Assert.True(_parser.DeserializeUnencryptedValue(buffer, normalized, metadata, _parser._physicalStateObj, 0x01));
            Assert.Equal(isSmallMoney, buffer.IsSmallMoney);
            Assert.Equal(new SqlMoney(-1.2345m), buffer.SqlMoney);
        }

        /// <summary>
        /// CLR decimal and SqlDecimal remain numeric without losing fractional precision to money's scale.
        /// </summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void DecimalRemainsNumeric(bool sqlType)
        {
            const decimal Expected = 1.23456789m;
            object value = ValidateVariant(sqlType ? (object)new SqlDecimal(Expected) : Expected);
            Assert.Equal(Expected, Assert.IsType<decimal>(value));

            TdsParserStateObject state = _parser._physicalStateObj;
            int start = state._outBytesUsed;
            Assert.Null(_parser.WriteSqlVariantDataRowValue(value, state));

            // Numeric has two property bytes (precision and scale); eight fractional digits must survive.
            Assert.Equal(25, state._outBytesUsed - start);
            Assert.Equal(21, BitConverter.ToInt32(state._outBuff, start));
            Assert.Equal(TdsEnums.SQLNUMERICN, state._outBuff[start + 4]);
            Assert.Equal(2, state._outBuff[start + 5]);
            Assert.Equal(8, state._outBuff[start + 7]);
        }

        /// <summary>Supplies both memory types over the same slice.</summary>
        public static TheoryData<object> MemoryValues => new()
        {
            new Memory<byte>(new byte[] { 1, 2, 3, 4, 5 }, 1, 3),
            new ReadOnlyMemory<byte>(new byte[] { 1, 2, 3, 4, 5 }, 1, 3)
        };

        /// <summary>
        /// Memory in a variant column is written as varbinary and holds only the selected slice.
        /// </summary>
        /// <param name="input">The memory value.</param>
        [Theory]
        [MemberData(nameof(MemoryValues), DisableDiscoveryEnumeration = true)]
        public void WriteSqlVariantDataRowValue_Memory_WritesSlice(object input)
        {
            // Arrange
            object value = ValidateVariant(input);
            TdsParserStateObject state = _parser._physicalStateObj;
            int start = state._outBytesUsed;

            // Act
            Assert.Null(_parser.WriteSqlVariantDataRowValue(value, state));

            // Assert
            // Length, type token, two property bytes holding the maximum length, then the payload.
            Assert.Equal(11, state._outBytesUsed - start);
            Assert.Equal(7, BitConverter.ToInt32(state._outBuff, start));
            Assert.Equal(TdsEnums.SQLBIGVARBINARY, state._outBuff[start + 4]);
            Assert.Equal(3, BitConverter.ToInt16(state._outBuff, start + 6));
            Assert.Equal(
                new byte[] { 2, 3, 4 }, state._outBuff.AsSpan(start + 8, 3).ToArray());
        }

        /// <summary>
        /// An offset past the end of a slice must fail instead of sending the bytes that follow the
        /// slice in its backing array, which can belong to another user of a pooled buffer.
        /// </summary>
        [Fact]
        public void WriteSqlVariantValue_OffsetBeyondSlice_Throws()
        {
            // Arrange
            ReadOnlyMemory<byte> value = new(new byte[] { 1, 2, 3, 4, 5 }, 1, 3);
            TdsParserStateObject state = _parser._physicalStateObj;

            // Act
            Action action = () => _parser.WriteSqlVariantValue(value, 3, offset: 1, state);

            // Assert
            Assert.Throws<ArgumentOutOfRangeException>(action);
        }

        /// <summary>
        /// Supplies the null representations accepted by the bulk-copy variant writer.
        /// </summary>
        /// <returns>CLR null, database null, and typed SQL null inputs.</returns>
        public static IEnumerable<object?[]> NullValues()
        {
            yield return new object?[] { null };
            yield return new object?[] { DBNull.Value };
            yield return new object?[] { SqlMoney.Null };
        }

        /// <summary>
        /// Null money must be written as a null variant without reading SqlMoney.Value.
        /// </summary>
        [Theory]
        [MemberData(nameof(NullValues), DisableDiscoveryEnumeration = true)]
        public void NullWritesOnlyNullLength(object? value)
        {
            TdsParserStateObject state = _parser._physicalStateObj;
            int start = state._outBytesUsed;
            Assert.Null(_parser.WriteSqlVariantDataRowValue(value, state));

            // A null variant is only a zero length prefix: no type token or payload follows it.
            Assert.Equal(4, state._outBytesUsed - start);
            Assert.Equal(0, BitConverter.ToInt32(state._outBuff, start));
        }

        /// <summary>
        /// Runs the bulk-copy conversion step without requiring a server connection.
        /// </summary>
        /// <param name="value">A non-null variant value.</param>
        /// <returns>The value passed to the variant writer.</returns>
        private static object ValidateVariant(object value)
        {
            using SqlConnection connection = new SqlConnection();
            using SqlBulkCopy bulkCopy = new SqlBulkCopy(connection);
            return typeof(SqlBulkCopy)
                .GetMethod("ValidateBulkCopyVariant", BindingFlags.NonPublic | BindingFlags.Instance)!
                .Invoke(bulkCopy, new[] { value })!;
        }
    }
}
