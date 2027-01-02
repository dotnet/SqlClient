// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Buffers;
using System.Data;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient.Tests.Common.Fixtures.DatabaseObjects;
using Xunit;

#nullable enable

namespace Microsoft.Data.SqlClient.ManualTesting.Tests
{
    /// <summary>
    /// Verifies that Memory and ReadOnlyMemory of bytes reach the server as binary values, and that
    /// only the bytes inside the memory are sent.
    /// </summary>
    [Trait("Set", "3")]
    public class BinaryMemoryParameterTests
    {
        private const int Padding = 16;
        private const byte PaddingByte = 0xEE;

        /// <summary>
        /// Supplies lengths around the varbinary limit, and one that needs several packets.
        /// </summary>
        public static TheoryData<int> Lengths => new() { 0, 1, 8000, 8001, 100_000 };

        /// <summary>A slice is sent completely and without the bytes around it.</summary>
        /// <param name="length">The length of the slice.</param>
        [ConditionalTheory(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup))]
        [MemberData(nameof(Lengths))]
        public void ExecuteScalar_ReadOnlyMemory_ReturnsSlice(int length)
        {
            // Arrange
            byte[] expected = CreateData(length);
            ReadOnlyMemory<byte> value = CreatePaddedSlice(expected);
            using SqlConnection connection = OpenConnection();
            using SqlCommand command = new("SELECT @p", connection);
            command.Parameters.AddWithValue("@p", value);

            // Act
            object? result = command.ExecuteScalar();

            // Assert
            Assert.Equal(expected, Assert.IsType<byte[]>(result));
        }

        /// <summary>
        /// A slice is sent completely when its packets are written asynchronously, where a pending
        /// write continues from the middle of the slice.
        /// </summary>
        /// <param name="length">The length of the slice.</param>
        [ConditionalTheory(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup))]
        [MemberData(nameof(Lengths))]
        public async Task ExecuteScalarAsync_Memory_ReturnsSlice(int length)
        {
            // Arrange
            byte[] expected = CreateData(length);
            Memory<byte> value = CreatePaddedSlice(expected);
            using SqlConnection connection = OpenConnection();
            using SqlCommand command = new("SELECT @p", connection);
            command.Parameters.Add("@p", SqlDbType.VarBinary, -1).Value = value;

            // Act
            object? result = await command.ExecuteScalarAsync();

            // Assert
            Assert.Equal(expected, Assert.IsType<byte[]>(result));
        }

        /// <summary>Memory without a backing array is copied by the driver instead.</summary>
        /// <param name="length">The length of the memory.</param>
        [ConditionalTheory(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup))]
        [MemberData(nameof(Lengths))]
        public async Task ExecuteScalarAsync_MemoryWithoutArray_ReturnsData(int length)
        {
            // Arrange
            byte[] expected = CreateData(length);
            using NonArrayMemoryManager owner = new(expected);
            using SqlConnection connection = OpenConnection();
            using SqlCommand command = new("SELECT @p", connection);
            command.Parameters.AddWithValue("@p", owner.Memory);

            // Act
            object? result = await command.ExecuteScalarAsync();

            // Assert
            Assert.Equal(expected, Assert.IsType<byte[]>(result));
        }

        /// <summary>Memory can be stored through each parameter type for binary data.</summary>
        /// <param name="type">The parameter type.</param>
        [ConditionalTheory(typeof(DataTestUtility),
            nameof(DataTestUtility.AreConnStringsSetup),
            nameof(DataTestUtility.IsNotAzureSynapse))]
        [InlineData(SqlDbType.Binary)]
        [InlineData(SqlDbType.VarBinary)]
        [InlineData(SqlDbType.Image)]
        [InlineData(SqlDbType.Variant)]
        public void ExecuteScalar_MemoryForParameterType_ReturnsSlice(SqlDbType type)
        {
            // Arrange
            byte[] expected = CreateData(50);
            using SqlConnection connection = OpenConnection();
            using SqlCommand command = new("SELECT CAST(@p AS varbinary(50))", connection);
            command.Parameters.Add("@p", type).Value = CreatePaddedSlice(expected);

            // Act
            object? result = command.ExecuteScalar();

            // Assert
            Assert.Equal(expected, Assert.IsType<byte[]>(result));
        }

        /// <summary>Offset and Size select a range inside the memory.</summary>
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup))]
        public void ExecuteScalar_MemoryWithOffsetAndSize_ReturnsRange()
        {
            // Arrange
            using SqlConnection connection = OpenConnection();
            using SqlCommand command = new("SELECT @p", connection);
            SqlParameter parameter = command.Parameters.Add("@p", SqlDbType.VarBinary, 3);
            parameter.Value = CreatePaddedSlice(new byte[] { 1, 2, 3, 4, 5 });
            parameter.Offset = 1;

            // Act
            object? result = command.ExecuteScalar();

            // Assert
            Assert.Equal(new byte[] { 2, 3, 4 }, Assert.IsType<byte[]>(result));
        }

        /// <summary>
        /// A range that leaves the memory fails, although the backing array has enough bytes. Those
        /// bytes can belong to another user of a pooled array and must not be sent.
        /// </summary>
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup))]
        public void ExecuteScalar_MemoryRangeOutsideSlice_Throws()
        {
            // Arrange
            using SqlConnection connection = OpenConnection();
            using SqlCommand command = new("SELECT @p", connection);
            SqlParameter parameter = command.Parameters.Add("@p", SqlDbType.VarBinary, 5);
            parameter.Value = CreatePaddedSlice(new byte[] { 1, 2, 3, 4, 5 });
            parameter.Offset = 1;

            // Act
            Action action = () => command.ExecuteScalar();

            // Assert
            Assert.Throws<ArgumentOutOfRangeException>(action);
        }

        /// <summary>Bulk copy shares the conversion and accepts memory in binary columns.</summary>
        /// <param name="columnType">The type of the destination column.</param>
        /// <param name="length">The length of the slice.</param>
        [ConditionalTheory(typeof(DataTestUtility),
            nameof(DataTestUtility.AreConnStringsSetup),
            nameof(DataTestUtility.IsNotAzureSynapse))]
        [InlineData("binary(50)", 50)]
        [InlineData("varbinary(50)", 50)]
        [InlineData("varbinary(max)", 100_000)]
        [InlineData("image", 100_000)]
        [InlineData("sql_variant", 50)]
        public async Task WriteToServerAsync_Memory_StoresSlice(string columnType, int length)
        {
            // Arrange
            byte[] expected = CreateData(length);
            using SqlConnection connection = OpenConnection();
            using Table table = new(connection, "BinaryMemory", $"(Id int, Data {columnType})");

            using DataTable source = new();
            source.Columns.Add("Id", typeof(int));
            source.Columns.Add("Data", typeof(object));
            source.Rows.Add(1, (ReadOnlyMemory<byte>)CreatePaddedSlice(expected));
            source.Rows.Add(2, CreatePaddedSlice(expected));

            using SqlBulkCopy bulkCopy = new(connection) { DestinationTableName = table.Name };

            // Act
            await bulkCopy.WriteToServerAsync(source);

            // Assert
            using SqlCommand command = new($"SELECT Data FROM {table.Name} ORDER BY Id", connection);
            using SqlDataReader reader = command.ExecuteReader();
            Assert.True(reader.Read());
            Assert.Equal(expected, Assert.IsType<byte[]>(reader.GetValue(0)));
            Assert.True(reader.Read());
            Assert.Equal(expected, Assert.IsType<byte[]>(reader.GetValue(0)));
            Assert.False(reader.Read());
        }

        /// <summary>Opens a connection to the configured server.</summary>
        /// <returns>An open connection, owned by the caller.</returns>
        private static SqlConnection OpenConnection()
        {
            SqlConnection connection = new(DataTestUtility.TCPConnectionString);
            connection.Open();
            return connection;
        }

        /// <summary>Creates data in which a shifted or repeated packet is noticed.</summary>
        /// <param name="length">The number of bytes.</param>
        /// <returns>The data, which never contains the padding byte.</returns>
        private static byte[] CreateData(int length)
        {
            byte[] data = new byte[length];
            for (int i = 0; i < length; i++)
            {
                // 233 is prime, so the pattern does not line up with packet sizes.
                data[i] = (byte)(i % 233);
            }
            return data;
        }

        /// <summary>Copies data into the middle of a larger array.</summary>
        /// <param name="data">The data to copy.</param>
        /// <returns>The part of the larger array that holds the data.</returns>
        private static Memory<byte> CreatePaddedSlice(byte[] data)
        {
            byte[] array = new byte[data.Length + (2 * Padding)];
            array.AsSpan().Fill(PaddingByte);
            data.CopyTo(array, Padding);
            return array.AsMemory(Padding, data.Length);
        }

        /// <summary>
        /// Provides memory whose array cannot be retrieved, like memory over native buffers.
        /// </summary>
        private sealed class NonArrayMemoryManager : MemoryManager<byte>
        {
            private readonly byte[] _data;

            /// <summary>Creates a manager for the given data.</summary>
            /// <param name="data">The data to expose.</param>
            public NonArrayMemoryManager(byte[] data) => _data = data;

            /// <inheritdoc />
            public override Span<byte> GetSpan() => _data;

            /// <inheritdoc />
            public override MemoryHandle Pin(int elementIndex = 0) =>
                throw new NotSupportedException();

            /// <inheritdoc />
            public override void Unpin() => throw new NotSupportedException();

            /// <inheritdoc />
            protected override void Dispose(bool disposing)
            {
            }
        }
    }
}
