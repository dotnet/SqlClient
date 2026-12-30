// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Data;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient.Parser;
using Microsoft.Data.SqlClient.Tests.Common;
using Microsoft.Data.SqlClient.UnitTests.Utilities;
using Microsoft.SqlServer.TDS;
using Microsoft.SqlServer.TDS.Done;
using Microsoft.SqlServer.TDS.Servers;
using Xunit;

namespace Microsoft.Data.SqlClient.UnitTests;

/// <summary>Checks buffered and streaming LOB reads across packet and value boundaries.</summary>
[Collection(SimulatedServerTestCollection.Name)]
public class SqlDataReaderTests
{
    /// <summary>Includes null, empty, packet-sized and large values for all three legacy LOB types.</summary>
    /// <returns>Wire type and character/byte count pairs.</returns>
    public static TheoryData<byte, int> LegacyValues()
    {
        TheoryData<byte, int> cases = new();
        foreach (byte type in new[] { TdsEnums.SQLIMAGE, TdsEnums.SQLTEXT, TdsEnums.SQLNTEXT })
        {
            foreach (int length in new[] { -1, 0, 1, 4088, 4089, 8193, 1048577 })
            {
                cases.Add(type, length);
            }
        }
        return cases;
    }

    /// <summary>Read buffers complete values rather than treating a packet boundary as a value limit.</summary>
    [Theory]
    [MemberData(nameof(LegacyValues))]
    public void Read_LegacyLobAcrossPackets_PreservesValue(byte type, int length)
    {
        // Arrange
        byte[]? payload = CreatePayload(type, length);
        using TdsServer server = CreateServer(type, payload);
        server.Start();
        using SqlConnection connection = CreateConnection(server);
        connection.Open();
        using SqlCommand command = new("SELECT payload", connection);

        // Act
        using (SqlDataReader reader = command.ExecuteReader())
        {
            Assert.True(reader.Read());

            // Assert
            AssertValue(reader, type, payload);
            Assert.Equal(42, reader.GetInt32(1));
            Assert.False(reader.Read());
            Assert.False(reader.NextResult());
        }
        command.CommandText = "SELECT 1";
        Assert.Equal(1, command.ExecuteScalar());
    }

    /// <summary>ReadAsync retains partial value buffers correctly when network reads pend and resume.</summary>
    [Theory]
    [MemberData(nameof(LegacyValues))]
    public async Task ReadAsync_LegacyLobAcrossPackets_PreservesValue(byte type, int length)
    {
        // Arrange
        byte[]? payload = CreatePayload(type, length);
        using TdsServer server = CreateServer(type, payload);
        server.Start();
        using SqlConnection connection = CreateConnection(server);
        await connection.OpenAsync();
        using SqlCommand command = new("SELECT payload", connection);

        // Act
        using (SqlDataReader reader = await command.ExecuteReaderAsync())
        {
            Assert.True(await reader.ReadAsync());

            // Assert
            AssertValue(reader, type, payload);
            Assert.Equal(42, reader.GetInt32(1));
            Assert.False(await reader.ReadAsync());
            Assert.False(await reader.NextResultAsync());
        }
        command.CommandText = "SELECT 1";
        Assert.Equal(1, await command.ExecuteScalarAsync());
    }

    /// <summary>
    /// A continuation must keep every chunk in a packet and exclude unused capacity, even
    /// when the next length or terminator straddles two packets.
    /// </summary>
    [Theory]
    [InlineData(12226UL, 4060, 4084)]
    [InlineData(TdsEnums.SQL_PLP_UNKNOWNLEN, 4060, 4084)]
    [InlineData(TdsEnums.SQL_PLP_UNKNOWNLEN, 4058, 4084)]
    [InlineData(TdsEnums.SQL_PLP_UNKNOWNLEN, 4060, 4082)]
    public async Task ReadAsync_PlpChunkBoundaries_PreservesBytes(
        ulong totalLength, int thirdChunk, int lastChunk)
    {
        // Arrange
        using LocalAppContextSwitchesHelper switches = new()
        {
            UseCompatibilityProcessSni = false,
            UseCompatibilityAsyncBehaviour = false
        };

        // Each 4096-byte packet holds 4088 bytes. Metadata and framing take 26 bytes in the
        // first. Two chunks share the second; shortening either packet splits a length.
        int[] chunks = { 4062, 20, thirdChunk, lastChunk };
        byte[] payload = new byte[4062 + 20 + thirdChunk + lastChunk];
        new Random(42).NextBytes(payload);
        using TdsServer server = new(new TdsServerArguments { PacketSize = 4096 });
        server.OnSQLBatchCompleted = response =>
        {
            response.Clear();
            response.Add(new PlpRowToken(totalLength, chunks, payload));
        };
        server.Start();
        using SqlConnection connection = CreateConnection(server);
        await connection.OpenAsync();
        using SqlCommand command = new("SELECT payload", connection);

        // Act
        using SqlDataReader reader = await command.ExecuteReaderAsync();
        bool hasRow = await reader.ReadAsync();

        // Assert
        Assert.True(hasRow);
        Assert.Equal(payload, reader.GetFieldValue<byte[]>(0));
        Assert.False(await reader.ReadAsync());
    }

    /// <summary>Controls PLP chunk boundaries independently of the TDS packet size.</summary>
    private sealed class PlpRowToken(ulong totalLength, int[] chunks, byte[] payload)
        : TDSPacketToken
    {
        /// <inheritdoc/>
        public override bool Inflate(Stream source) => throw new NotSupportedException();

        /// <inheritdoc/>
        public override void Deflate(Stream destination)
        {
            using BinaryWriter writer = new(destination, Encoding.UTF8, leaveOpen: true);
            // One unnamed, nullable varbinary(max) column.
            writer.Write(TdsEnums.SQLCOLMETADATA);
            writer.Write((ushort)1);
            writer.Write(0u);
            writer.Write((ushort)1);
            writer.Write((byte)TdsEnums.SQLBIGVARBINARY);
            writer.Write(ushort.MaxValue);
            writer.Write((byte)0);

            writer.Write(TdsEnums.SQLROW);
            writer.Write(totalLength);
            int offset = 0;
            foreach (int length in chunks)
            {
                writer.Write(length);
                writer.Write(payload, offset, length);
                offset += length;
            }
            writer.Write(TdsEnums.SQL_PLP_CHUNK_TERMINATOR);

            // Disposing the writer flushes the TDS stream and ends the message.
            new TDSDoneToken(TDSDoneTokenStatusType.Final, TDSDoneTokenCommandType.Select, 1)
                .Deflate(destination);
        }
    }

    /// <summary>A malformed negative image length is rejected instead of exposing an empty value.</summary>
    [Fact]
    public void Read_NegativeLegacyLobLength_ThrowsParsingError()
    {
        // Arrange
        using LocalAppContextSwitchesHelper switches = new()
        {
            UseCompatibilityProcessSni = false,
            UseCompatibilityAsyncBehaviour = false
        };
        using TdsServer server = CreateServer(TdsEnums.SQLIMAGE, Array.Empty<byte>(), declaredLength: -1);
        server.Start();
        using SqlConnection connection = CreateConnection(server);
        connection.Open();
        using SqlCommand command = new("SELECT payload", connection);
        using SqlDataReader reader = command.ExecuteReader();

        // Act
        Assert.True(reader.Read());
        InvalidOperationException exception = Assert.Throws<InvalidOperationException>(() => reader.GetValue(0));

        // Assert
        Assert.Contains("Error state: 18", exception.Message);
        Assert.Contains("Length: -1", exception.Message);
    }

    /// <summary>An asynchronous malformed image length is rejected by the same parser guard.</summary>
    [Fact]
    public async Task ReadAsync_NegativeLegacyLobLength_ThrowsParsingError()
    {
        // Arrange
        using LocalAppContextSwitchesHelper switches = new()
        {
            UseCompatibilityProcessSni = false,
            UseCompatibilityAsyncBehaviour = false
        };
        using TdsServer server = CreateServer(TdsEnums.SQLIMAGE, Array.Empty<byte>(), declaredLength: -1);
        server.Start();
        using SqlConnection connection = CreateConnection(server);
        await connection.OpenAsync();
        using SqlCommand command = new("SELECT payload", connection);
        using SqlDataReader reader = await command.ExecuteReaderAsync();

        // Act
        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(() => reader.ReadAsync());

        // Assert
        Assert.Contains("Error state: 18", exception.Message);
        Assert.Contains("Length: -1", exception.Message);
    }

    /// <summary>A pending asynchronous value read resumes from a retained, partially filled buffer.</summary>
    [Theory]
    [InlineData(TdsEnums.SQLIMAGE)]
    [InlineData(TdsEnums.SQLTEXT)]
    [InlineData(TdsEnums.SQLNTEXT)]
    // CI: The assertion waiting for the read to pend again returned false after three seconds.
    [Trait("category", "flaky")]
    public async Task ReadAsync_FragmentedLegacyLob_ResumesValue(byte type)
    {
        // Arrange
        using LocalAppContextSwitchesHelper switches = new()
        {
            UseCompatibilityProcessSni = false,
            UseCompatibilityAsyncBehaviour = false
        };
        byte[] payload = CreatePayload(type, 8193)!;
        using ManualResetEventSlim releasePrefix = new();
        using ManualResetEventSlim releaseRemainder = new();
        TaskCompletionSource<bool> prefixWritten = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> middleWritten = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using TdsServer server = CreateServer(type, payload, () =>
        {
            prefixWritten.TrySetResult(true);
            if (!releasePrefix.Wait(TimeSpan.FromSeconds(10)))
            {
                throw new TimeoutException("Payload gate was not released.");
            }
        }, () =>
        {
            middleWritten.TrySetResult(true);
            if (!releaseRemainder.Wait(TimeSpan.FromSeconds(10)))
            {
                throw new TimeoutException("Payload remainder gate was not released.");
            }
        });
        server.Start();
        using SqlConnection connection = CreateConnection(server);
        await connection.OpenAsync();
        using SqlCommand command = new("SELECT payload", connection);
        using SqlDataReader reader = await command.ExecuteReaderAsync();
        try
        {
            await prefixWritten.Task;

            // Act
            Task<bool> read = reader.ReadAsync();
            Assert.False(read.IsCompleted);
            TdsParserStateObject state = connection.Parser._physicalStateObj;
            TaskCompletionSource<object> firstPendingRead = state._networkPacketTaskSource;
            releasePrefix.Set();
            await middleWritten.Task;

            // Wait for replay to consume the second packet and pend again before allowing continuation.
            await WaitForReplayPendAsync(state, firstPendingRead, read);
            releaseRemainder.Set();

            // Assert
            Assert.True(await read);
            AssertValue(reader, type, payload);
            Assert.Equal(42, reader.GetInt32(1));
            Assert.False(await reader.ReadAsync());
            Assert.False(await reader.NextResultAsync());
        }
        finally
        {
            // Cleanup
            releasePrefix.Set();
            releaseRemainder.Set();
        }
    }

    /// <summary>A pre-cancelled read can be disposed without leaving buffered value data in the session.</summary>
    [Fact]
    public async Task ReadAsync_PreCancelledLegacyLob_AllowsNextCommand()
    {
        // Arrange
        byte[] payload = CreatePayload(TdsEnums.SQLIMAGE, 8193)!;
        using TdsServer server = CreateServer(TdsEnums.SQLIMAGE, payload);
        server.Start();
        using SqlConnection connection = CreateConnection(server);
        await connection.OpenAsync();
        using SqlCommand command = new("SELECT payload", connection);
        using CancellationTokenSource cancellation = new();
        using (SqlDataReader reader = await command.ExecuteReaderAsync())
        {
            // Act
            cancellation.Cancel();

            // Assert
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.ReadAsync(cancellation.Token));
        }
        command.CommandText = "SELECT 1";
        Assert.Equal(1, await command.ExecuteScalarAsync());
    }

    /// <summary>Sequential binary streaming remains independent of buffered materialization.</summary>
    [Fact]
    public void GetStream_LargeLegacyImage_PreservesValue()
    {
        // Arrange
        byte[] payload = CreatePayload(TdsEnums.SQLIMAGE, 1048577)!;
        using TdsServer server = CreateServer(TdsEnums.SQLIMAGE, payload);
        server.Start();
        using SqlConnection connection = CreateConnection(server);
        connection.Open();
        using SqlCommand command = new("SELECT payload", connection);
        using SqlDataReader reader = command.ExecuteReader(CommandBehavior.SequentialAccess);
        Assert.True(reader.Read());
        using MemoryStream output = new();

        // Act
        using (Stream stream = reader.GetStream(0))
        {
            stream.CopyTo(output);
        }

        // Assert
        Assert.Equal(payload, output.ToArray());
        Assert.Equal(42, reader.GetInt32(1));
        Assert.False(reader.Read());
    }

    /// <summary>Sequential async streaming still spans packets without buffering the declared value.</summary>
    [Fact]
    public async Task GetStream_LargeLegacyImage_PreservesValueAsync()
    {
        // Arrange
        byte[] payload = CreatePayload(TdsEnums.SQLIMAGE, 1048577)!;
        using TdsServer server = CreateServer(TdsEnums.SQLIMAGE, payload);
        server.Start();
        using SqlConnection connection = CreateConnection(server);
        await connection.OpenAsync();
        using SqlCommand command = new("SELECT payload", connection);
        using SqlDataReader reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess);
        Assert.True(await reader.ReadAsync());
        using MemoryStream output = new();

        // Act
        using (Stream stream = reader.GetStream(0))
        {
            await stream.CopyToAsync(output);
        }

        // Assert
        Assert.Equal(payload, output.ToArray());
        Assert.Equal(42, reader.GetInt32(1));
        Assert.False(await reader.ReadAsync());
    }

    /// <summary>Creates patterned binary or text data so split and repeated bytes are observable.</summary>
    /// <param name="type">Legacy LOB wire type.</param>
    /// <param name="length">Value length, or -1 for null.</param>
    /// <returns>The encoded value, or null.</returns>
    private static byte[]? CreatePayload(byte type, int length)
    {
        if (length < 0)
        {
            return null;
        }
        if (type == TdsEnums.SQLNTEXT)
        {
            return Encoding.Unicode.GetBytes(new string('\u6F22', length));
        }
        byte[] bytes = new byte[length];
        for (int i = 0; i < bytes.Length; i++)
        {
            bytes[i] = (byte)('A' + i % 26);
        }
        return bytes;
    }

    /// <summary>
    /// Waits for replay to consume the second packet and pend on a new network read. The replay
    /// runs as a thread-pool continuation, so the wait yields its worker instead of spinning.
    /// </summary>
    /// <param name="state">Session state of the pending reader.</param>
    /// <param name="firstPendingRead">Network read pended before the second packet arrived.</param>
    /// <param name="read">The pending read; an early completion or fault is reported.</param>
    /// <returns>A task that completes once replay has pended again.</returns>
    private static async Task WaitForReplayPendAsync(
        TdsParserStateObject state, TaskCompletionSource<object> firstPendingRead, Task<bool> read)
    {
        Stopwatch elapsed = Stopwatch.StartNew();
        while (!HasReplayPended(state, firstPendingRead))
        {
            if (read.IsCompleted)
            {
                // Rethrow a fault from the read rather than reporting only a missing pend.
                await read;
                Assert.Fail("The read completed before the payload remainder was released.");
            }
            Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(3),
                $"Replay did not pend on a new network read. Read status: {read.Status}.");
            await Task.Delay(10);
        }
    }

    /// <summary>Checks that continuable replay waits on a network read after the first.</summary>
    /// <param name="state">Session state of the pending reader.</param>
    /// <param name="firstPendingRead">Network read pended before the second packet arrived.</param>
    /// <returns>True once replay has pended on a later, incomplete network read.</returns>
    private static bool HasReplayPended(
        TdsParserStateObject state, TaskCompletionSource<object> firstPendingRead)
    {
        TaskCompletionSource<object> pendingRead = state._networkPacketTaskSource;
        return state.GetSnapshotStatuses().CanContinue &&
            pendingRead != null &&
            pendingRead != firstPendingRead &&
            !pendingRead.Task.IsCompleted;
    }

    /// <summary>Starts no resources; the caller starts and owns the returned simulator.</summary>
    /// <param name="type">Legacy LOB wire type.</param>
    /// <param name="payload">Encoded value.</param>
    /// <param name="onPrefixWritten">Optional gate after a payload prefix has reached the transport.</param>
    /// <param name="onMiddleWritten">Optional gate after a second payload packet has reached the transport.</param>
    /// <returns>The configured server.</returns>
    private static TdsServer CreateServer(byte type, byte[]? payload, Action? onPrefixWritten = null, Action? onMiddleWritten = null, int? declaredLength = null)
    {
        TdsServerArguments arguments = new() { PacketSize = 4096 };
        return new TdsServer(new ValueMaterializationServer(arguments, type, payload, onPrefixWritten, onMiddleWritten, declaredLength), arguments);
    }

    /// <summary>Uses an isolated, unpooled loopback session and bounded network timeouts.</summary>
    /// <param name="server">The running simulator.</param>
    /// <returns>An unopened connection owned by the caller.</returns>
    private static SqlConnection CreateConnection(TdsServer server) => new(new SqlConnectionStringBuilder
    {
        DataSource = $"127.0.0.1,{server.EndPoint.Port}",
        Encrypt = SqlConnectionEncryptOption.Optional,
        Pooling = false,
        ConnectTimeout = 5,
        CommandTimeout = 5,
        PacketSize = 4096
    }.ConnectionString);

    /// <summary>Checks the public CLR value, including null and both legacy text encodings.</summary>
    /// <param name="reader">Reader positioned on the row.</param>
    /// <param name="type">Legacy LOB wire type.</param>
    /// <param name="payload">Expected encoded value.</param>
    private static void AssertValue(SqlDataReader reader, byte type, byte[]? payload)
    {
        if (payload == null)
        {
            Assert.True(reader.IsDBNull(0));
            Assert.Equal(DBNull.Value, reader.GetValue(0));
        }
        else if (type == TdsEnums.SQLIMAGE)
        {
            Assert.Equal(payload, Assert.IsType<byte[]>(reader.GetValue(0)));
        }
        else
        {
            Encoding encoding = type == TdsEnums.SQLNTEXT ? Encoding.Unicode : Encoding.ASCII;
            Assert.Equal(encoding.GetString(payload), reader.GetString(0));
        }
    }
}
