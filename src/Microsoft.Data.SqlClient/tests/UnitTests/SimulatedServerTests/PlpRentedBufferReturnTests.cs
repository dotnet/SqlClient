// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Buffers;
using System.Diagnostics.Tracing;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient.Tests.Common;
using Microsoft.SqlServer.TDS;
using Microsoft.SqlServer.TDS.Done;
using Microsoft.SqlServer.TDS.EndPoint;
using Microsoft.SqlServer.TDS.Servers;
using Microsoft.SqlServer.TDS.SQLBatch;
using Xunit;

namespace Microsoft.Data.SqlClient.UnitTests.SimulatedServerTests;

/// <summary>
/// Reads an <c>nvarchar(max)</c> value that spans many TDS packets and checks that every buffer the
/// read rents from <see cref="ArrayPool{T}.Shared"/> is returned to it
/// (https://github.com/dotnet/SqlClient/issues/5165).
/// <para>
/// With the compatibility async behaviour, an async read that runs out of data inside the value is
/// replayed from the start of the value when the next packet arrives, and each replay rents a
/// buffer for the full value. A buffer that is not returned when the read has to wait is a new
/// allocation of the full value size for every packet of the value.
/// </para>
/// </summary>
[Collection(SimulatedServerTestCollection.Name)]
public sealed class PlpRentedBufferReturnTests
{
    private const string CommandText = "SELECT value";
    private const int PacketSize = 8000;

    /// <summary>
    /// Number of characters in the value. The read rents a buffer of at least this many characters,
    /// which the pool rounds up to <see cref="RentedBufferLength"/>. The size is large so that no
    /// other test is likely to rent a buffer of the same length while this test listens.
    /// </summary>
    private const int ValueLength = 600_000;

    /// <summary>
    /// The length of the pooled buffer that holds <see cref="ValueLength"/> characters.
    /// </summary>
    private const int RentedBufferLength = 1_048_576;

    /// <summary>
    /// Number of bytes of token data that fit in one packet after its header.
    /// </summary>
    private const int PacketDataSize = PacketSize - 8;

    /// <summary>
    /// Ensures an async read that is replayed for every packet of the value returns every buffer it
    /// rents.
    /// </summary>
    [Fact]
    public async Task ReadAsync_ValueSpansPackets_ReturnsRentedBuffers()
    {
        // Arrange
        // The compatibility behaviour replays the value from its start for every packet.
        using LocalAppContextSwitchesHelper switches = new()
        {
            UseCompatibilityProcessSni = true,
            UseCompatibilityAsyncBehaviour = true,
        };
        string expected = CreateValue();
        using TdsServer server = CreateServer(expected);
        server.Start();
        using SqlConnection connection = CreateConnection(server);
        await connection.OpenAsync();
        using SqlCommand command = new(CommandText, connection);
        using CharPoolListener listener = new(RentedBufferLength);

        // Act
        bool hasRow;
        string? actual = null;
        listener.Start();
        using (SqlDataReader reader = await command.ExecuteReaderAsync())
        {
            hasRow = await reader.ReadAsync();
            if (hasRow)
            {
                actual = reader.GetString(0);
            }
        }
        listener.Stop();

        // Assert
        Assert.True(hasRow);
        Assert.Equal(expected, actual);
        // More than one rental shows that the read was replayed, so the test covers the wait.
        Assert.True(listener.Rented > 1, $"The read was not replayed, rented {listener.Rented}.");
        Assert.Equal(listener.Rented, listener.Returned);
    }

    /// <summary>
    /// Ensures a sync read of the same response returns the buffer it rents. The sync path never
    /// replays a value, so it guards the test's response and its listener rather than the defect.
    /// </summary>
    [Fact]
    public void Read_ValueSpansPackets_ReturnsRentedBuffer()
    {
        // Arrange
        using LocalAppContextSwitchesHelper switches = new()
        {
            UseCompatibilityProcessSni = true,
            UseCompatibilityAsyncBehaviour = true,
        };
        string expected = CreateValue();
        using TdsServer server = CreateServer(expected);
        server.Start();
        using SqlConnection connection = CreateConnection(server);
        connection.Open();
        using SqlCommand command = new(CommandText, connection);
        using CharPoolListener listener = new(RentedBufferLength);

        // Act
        bool hasRow;
        string? actual = null;
        listener.Start();
        using (SqlDataReader reader = command.ExecuteReader())
        {
            hasRow = reader.Read();
            if (hasRow)
            {
                actual = reader.GetString(0);
            }
        }
        listener.Stop();

        // Assert
        Assert.True(hasRow);
        Assert.Equal(expected, actual);
        Assert.Equal(1, listener.Rented);
        Assert.Equal(1, listener.Returned);
    }

    /// <summary>
    /// Creates the value. Characters differ by position, so a shifted or repeated part is detected.
    /// </summary>
    /// <returns>The value of <see cref="ValueLength"/> characters.</returns>
    private static string CreateValue()
    {
        StringBuilder builder = new(ValueLength);
        for (int i = 0; i < ValueLength; i++)
        {
            builder.Append((char)('A' + (i % 26)));
        }
        return builder.ToString();
    }

    /// <summary>
    /// Creates a server that answers <see cref="CommandText"/> with one row holding the value.
    /// </summary>
    /// <param name="value">The value of the only column.</param>
    /// <returns>The server to start and dispose within the test.</returns>
    private static TdsServer CreateServer(string value)
    {
        TdsServerArguments arguments = new() { PacketSize = PacketSize };
        return new TdsServer(new ValueQueryEngine(arguments, value), arguments);
    }

    /// <summary>
    /// Creates an unopened connection to <paramref name="server"/>.
    /// </summary>
    /// <param name="server">The running server for this test.</param>
    /// <returns>The connection to open and dispose within the test.</returns>
    private static SqlConnection CreateConnection(TdsServer server)
    {
        SqlConnectionStringBuilder builder = new()
        {
            DataSource = $"localhost,{server.EndPoint.Port}",
            Encrypt = SqlConnectionEncryptOption.Optional,
            Pooling = false,
            ConnectTimeout = 5,
            PacketSize = PacketSize,
        };
        return new SqlConnection(builder.ConnectionString);
    }

    /// <summary>
    /// Answers <see cref="CommandText"/> with the row and its DONE token.
    /// </summary>
    private sealed class ValueQueryEngine : QueryEngine
    {
        private readonly string _value;

        internal ValueQueryEngine(TdsServerArguments arguments, string value)
            : base(arguments)
        {
            _value = value;
        }

        /// <inheritdoc/>
        protected override TDSMessageCollection CreateQueryResponse(
            ITDSServerSession session,
            TDSSQLBatchToken batchRequest)
        {
            if (batchRequest.Text != CommandText)
            {
                return base.CreateQueryResponse(session, batchRequest);
            }

            TDSDoneToken done = new(
                TDSDoneTokenStatusType.Final | TDSDoneTokenStatusType.Count,
                TDSDoneTokenCommandType.Select,
                1);
            return new TDSMessageCollection(
                new TDSMessage(TDSMessageType.Response, new ValueRowToken(_value), done));
        }
    }

    /// <summary>
    /// Writes the column metadata and one row with one <c>nvarchar(max)</c> column as raw bytes.
    /// The token must be the first one of its message, because it derives the packet boundaries
    /// from the number of bytes it has written.
    /// <para>
    /// Like SQL Server, it ends every PLP chunk at or before the end of a packet. The driver reads
    /// the characters of a chunk in blocks from its receive buffer without looking at the packet
    /// boundary, so a chunk that continues in the next packet is read through that packet's header
    /// when one receive holds more than one packet, as it regularly does on Linux.
    /// </para>
    /// </summary>
    private sealed class ValueRowToken : TDSPacketToken
    {
        private readonly string _value;

        internal ValueRowToken(string value)
        {
            _value = value;
        }

        /// <inheritdoc/>
        public override bool Inflate(Stream source) => throw new NotSupportedException();

        /// <inheritdoc/>
        public override void Deflate(Stream destination)
        {
            byte[] valueBytes = Encoding.Unicode.GetBytes(_value);

            // The start of the message is buffered, so that its length is known.
            using MemoryStream head = new();

            // COLMETADATA for one nullable nvarchar(max) column named "value".
            head.WriteByte(0x81);
            WriteUShort(head, 1);
            WriteUInt(head, 0); // user type
            WriteUShort(head, 0x0009); // flags: nullable, updatable unknown
            head.WriteByte(0xE7); // NVARCHAR
            WriteUShort(head, 0xFFFF); // max
            head.Write(new byte[] { 0x09, 0x04, 0xD0, 0x00, 0x34 }, 0, 5); // collation
            byte[] nameBytes = Encoding.Unicode.GetBytes("value");
            head.WriteByte((byte)(nameBytes.Length / 2));
            head.Write(nameBytes, 0, nameBytes.Length);

            // ROW with the value as PLP data: total length, chunks, terminator.
            head.WriteByte(0xD1);
            WriteUInt(head, (uint)valueBytes.Length);
            WriteUInt(head, 0);
            head.WriteTo(destination);

            // Each chunk holds the whole characters that fit in the packet in which its data
            // starts, after the length of the chunk.
            long written = head.Length;
            int offset = 0;
            while (offset < valueBytes.Length)
            {
                int dataStart = (int)((written + sizeof(uint)) % PacketDataSize);
                int room = (PacketDataSize - dataStart) & ~1;
                int count = Math.Min(room, valueBytes.Length - offset);
                WriteUInt(destination, (uint)count);
                destination.Write(valueBytes, offset, count);
                written += sizeof(uint) + count;
                offset += count;
            }
            WriteUInt(destination, 0);
        }

        /// <summary>
        /// Writes a 16-bit value in little-endian byte order, as TDS requires.
        /// </summary>
        /// <param name="destination">The stream to write to.</param>
        /// <param name="value">The value to write.</param>
        private static void WriteUShort(Stream destination, ushort value)
        {
            destination.WriteByte((byte)value);
            destination.WriteByte((byte)(value >> 8));
        }

        /// <summary>
        /// Writes a 32-bit value in little-endian byte order, as TDS requires.
        /// </summary>
        /// <param name="destination">The stream to write to.</param>
        /// <param name="value">The value to write.</param>
        private static void WriteUInt(Stream destination, uint value)
        {
            WriteUShort(destination, (ushort)value);
            WriteUShort(destination, (ushort)(value >> 16));
        }
    }

    /// <summary>
    /// Counts the buffers of one length that are rented from and returned to the shared
    /// <see cref="char"/> array pool between <see cref="Start"/> and <see cref="Stop"/>.
    /// </summary>
    private sealed class CharPoolListener : EventListener
    {
        private const string ArrayPoolEventSourceName = "System.Buffers.ArrayPoolEventSource";
        private const int BufferRentedEventId = 1;
        private const int BufferReturnedEventId = 3;

        private readonly int _bufferLength;
        private readonly int _poolId = ArrayPool<char>.Shared.GetHashCode();
        private int _rented;
        private int _returned;
        private volatile bool _listening;

        internal CharPoolListener(int bufferLength)
        {
            _bufferLength = bufferLength;
        }

        /// <summary>
        /// Number of buffers rented while listening.
        /// </summary>
        internal int Rented => Volatile.Read(ref _rented);

        /// <summary>
        /// Number of buffers returned while listening.
        /// </summary>
        internal int Returned => Volatile.Read(ref _returned);

        /// <summary>
        /// Starts counting. Events before this call are ignored, so that opening the connection
        /// and creating the command do not affect the counts.
        /// </summary>
        internal void Start() => _listening = true;

        /// <summary>
        /// Stops counting. Events after this call are ignored.
        /// </summary>
        internal void Stop() => _listening = false;

        /// <inheritdoc/>
        protected override void OnEventSourceCreated(EventSource eventSource)
        {
            if (eventSource.Name == ArrayPoolEventSourceName)
            {
                EnableEvents(eventSource, EventLevel.Verbose);
            }
        }

        /// <inheritdoc/>
        protected override void OnEventWritten(EventWrittenEventArgs eventData)
        {
            bool isRent = eventData.EventId == BufferRentedEventId;
            if (!_listening
                || (!isRent && eventData.EventId != BufferReturnedEventId)
                || eventData.Payload is null
                || eventData.PayloadNames is null)
            {
                return;
            }

            int sizeIndex = eventData.PayloadNames.IndexOf("bufferSize");
            int poolIndex = eventData.PayloadNames.IndexOf("poolId");
            if (sizeIndex < 0
                || poolIndex < 0
                || eventData.Payload[sizeIndex] is not int bufferSize
                || eventData.Payload[poolIndex] is not int poolId
                || bufferSize != _bufferLength
                || poolId != _poolId)
            {
                return;
            }

            if (isRent)
            {
                Interlocked.Increment(ref _rented);
            }
            else
            {
                Interlocked.Increment(ref _returned);
            }
        }
    }
}
