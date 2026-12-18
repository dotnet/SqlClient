// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using Microsoft.Data.SqlClient.Parser;
using Microsoft.Data.SqlClient.Tests.Common;
using Xunit;

#if NET
using System.Linq;
using Microsoft.Data.SqlClient.ManagedSni;
using Microsoft.Data.SqlClient.UnitTests.Utilities;
#endif

namespace Microsoft.Data.SqlClient.UnitTests;

/// <summary>
/// Verifies parser receive buffering, snapshot replay, and TLS transition checks.
/// </summary>
[Collection(AppContextSwitchTestCollection.Name)]
public sealed class TdsParserStateObjectTests
{
    /// <summary>
    /// Unconsumed plaintext in the active receive buffer must prevent a TLS upgrade.
    /// </summary>
    [Fact]
    public void EnsureNoUnreadDataBeforeTls_UnreadBuffer_ThrowsParsingError()
    {
        // Arrange
        using ParserFixture fixture = new();
        fixture.State.SetBuffer(new byte[1], 0, 1);

        // Act
        Action upgrade = fixture.State.EnsureNoUnreadDataBeforeTls;

        // Assert
        InvalidOperationException error = Assert.Throws<InvalidOperationException>(upgrade);
        Assert.Contains("Error state: 18", error.Message);
    }

    /// <summary>
    /// An incomplete packet payload must prevent TLS even when the receive buffer is drained.
    /// </summary>
    [Fact]
    public void EnsureNoUnreadDataBeforeTls_IncompletePayload_ThrowsParsingError()
    {
        // Arrange
        using ParserFixture fixture = new();
        fixture.State._inBytesPacket = 1;

        // Act
        Action upgrade = fixture.State.EnsureNoUnreadDataBeforeTls;

        // Assert
        InvalidOperationException error = Assert.Throws<InvalidOperationException>(upgrade);
        Assert.Contains("Error state: 18", error.Message);
    }

    /// <summary>
    /// A partially consumed header must prevent TLS even when no active buffer bytes remain.
    /// </summary>
    [Fact]
    public void EnsureNoUnreadDataBeforeTls_IncompleteHeader_ThrowsParsingError()
    {
        // Arrange
        using ParserFixture fixture = new();
        fixture.State._partialHeaderBytesRead = 1;

        // Act
        Action upgrade = fixture.State.EnsureNoUnreadDataBeforeTls;

        // Assert
        InvalidOperationException error = Assert.Throws<InvalidOperationException>(upgrade);
        Assert.Contains("Error state: 18", error.Message);
    }

    /// <summary>
    /// An empty parser must not block an otherwise valid TLS upgrade.
    /// </summary>
    [Fact]
    public void EnsureNoUnreadDataBeforeTls_EmptyBuffers_DoesNotThrow()
    {
        // Arrange
        using ParserFixture fixture = new();

        // Act
        Exception? error = Record.Exception(fixture.State.EnsureNoUnreadDataBeforeTls);

        // Assert
        Assert.Null(error);
    }

#if NET
    /// <summary>
    /// Trailing data in the compatibility receive buffer must prevent TLS after PRELOGIN is consumed.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(TdsEnums.HEADER_LEN)]
    [InlineData(TdsEnums.HEADER_LEN + 1)]
    public void EnsureNoUnreadDataBeforeTls_BufferedDataAfterPreLogin_ThrowsParsingError(int trailingLength)
    {
        // Arrange
        using ParserFixture fixture = new();
        fixture.Switches.UseCompatibilityProcessSni = true;
        fixture.ReceivePreLogin(trailingLength);

        // Act
        InvalidOperationException error = Assert.Throws<InvalidOperationException>(
            fixture.State.EnsureNoUnreadDataBeforeTls);

        // Assert
        Assert.Contains("Error state: 18", error.Message);
    }

    /// <summary>
    /// The multiplexer can retain a partial header, an incomplete payload, or a complete packet
    /// after the parser consumes PRELOGIN. Any of these must prevent the TLS upgrade.
    /// </summary>
    [Theory]
    [InlineData(1)]                       // PartialPacket holds the first byte of the header.
    [InlineData(TdsEnums.HEADER_LEN)]     // PartialPacket holds the full header and still awaits the payload.
    [InlineData(TdsEnums.HEADER_LEN + 1)] // PartialPacket holds the complete trailing packet.
    public void EnsureNoUnreadDataBeforeTls_PendingPartialPacket_ThrowsParsingError(int trailingLength)
    {
        // Arrange
        using ParserFixture fixture = new();
        fixture.Switches.UseCompatibilityProcessSni = false;
        fixture.ReceivePreLogin(trailingLength);

        // Act
        InvalidOperationException error = Assert.Throws<InvalidOperationException>(
            fixture.State.EnsureNoUnreadDataBeforeTls);

        // Assert
        Assert.Contains("Error state: 18", error.Message);
    }

    /// <summary>
    /// Consuming exactly PRELOGIN must leave both processing implementations ready for TLS.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EnsureNoUnreadDataBeforeTls_ConsumedPreLogin_DoesNotThrow(
        bool useCompatibilityProcessSni)
    {
        // Arrange
        using ParserFixture fixture = new();
        fixture.Switches.UseCompatibilityProcessSni = useCompatibilityProcessSni;
        fixture.ReceivePreLogin(trailingLength: 0);

        // Act
        Exception? error = Record.Exception(fixture.State.EnsureNoUnreadDataBeforeTls);

        // Assert
        Assert.Null(error);
    }

    /// <summary>Snapshot replay delivers both packets from a coalesced receive exactly once and in wire order.</summary>
    [Fact]
    public void ProcessSniPacket_CoalescedSnapshotReceive_ReplaysEachPacketOnce()
    {
        // Arrange
        using ParserFixture fixture = new();
        fixture.Switches.UseCompatibilityProcessSni = false;
        byte[] second = TdsPacketTestData.CreateResponse(new byte[] { 0x21 }, packetId: 2, status: 0);
        byte[] third = TdsPacketTestData.CreateResponse(new byte[] { 0x31 }, packetId: 3);

        // Start the snapshot at the first packet so replay crosses the later receive boundary.
        fixture.Receive(TdsPacketTestData.CreateResponse(new byte[] { 0x11 }, status: 0));
        fixture.State.SetSnapshot();

        // Act
        fixture.Receive(second.Concat(third).ToArray());

        // The next read can drain the queued packet without a new SNI receive.
        Assert.True(fixture.State.MultiplexerHasCompletePacket);
        fixture.State.ProcessSniPacket(default, TdsEnums.SNI_SUCCESS);

        // A distinct later packet makes any duplicated coalesced packet observable in replay.
        fixture.Receive(TdsPacketTestData.CreateResponse(new byte[] { 0x41 }));
        fixture.State.PrepareReplaySnapshot();
        byte[] actual = new byte[4];
        TdsOperationStatus status = fixture.State.TryReadByteArray(actual, actual.Length);

        // Assert
        Assert.Equal(TdsOperationStatus.Done, status);
        Assert.Equal(new byte[] { 0x11, 0x21, 0x31, 0x41 }, actual);
    }

    /// <summary>An attention acknowledgement stays readable in the active buffer and is also available on replay.</summary>
    [Fact]
    public void ProcessSniPacket_AttentionDuringSnapshot_RetainsActiveAndReplayData()
    {
        // Arrange
        using ParserFixture fixture = new();
        fixture.Switches.UseCompatibilityProcessSni = false;
        fixture.Receive(TdsPacketTestData.CreateResponse(new byte[] { 0x11 }));
        fixture.State.SetSnapshot();
        byte[] attentionPayload = { TdsEnums.SQLDONE, TdsEnums.DONE_ATTN, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };
        byte[] attention = TdsPacketTestData.CreateResponse(attentionPayload, status: TdsEnums.ST_EOM | TdsEnums.ST_AACK);

        // Act
        fixture.Receive(attention);
        byte[] active = new byte[attentionPayload.Length];
        TdsOperationStatus activeStatus = fixture.State.TryReadByteArray(active, active.Length);

        // Append a later response so replay detects a duplicated acknowledgement.
        fixture.Receive(TdsPacketTestData.CreateResponse(new byte[] { 0x31 }));
        fixture.State.PrepareReplaySnapshot();
        byte[] replay = new byte[attentionPayload.Length + 2];
        TdsOperationStatus replayStatus = fixture.State.TryReadByteArray(replay, replay.Length);

        // Assert
        Assert.Equal(TdsOperationStatus.Done, activeStatus);
        Assert.Equal(attentionPayload, active);
        Assert.Equal(TdsOperationStatus.Done, replayStatus);
        Assert.Equal(new byte[] { 0x11 }.Concat(attentionPayload).Append((byte)0x31), replay);
    }
#endif

    /// <summary>
    /// Owns an unconnected parser and restores process-wide networking switches after each test.
    /// </summary>
    private sealed class ParserFixture : IDisposable
    {
        public LocalAppContextSwitchesHelper Switches { get; } = new()
        {
#if NET
            UseManagedNetworking = true
#endif
        };

        public TdsParserStateObject State { get; } =
            new TdsParser(MARS: false, fAsynchronous: false)._physicalStateObj;

#if NET
        /// <summary>
        /// Processes one exact receive and consumes PRELOGIN without involving TCP read boundaries.
        /// </summary>
        /// <param name="trailingLength">Number of bytes from the next packet in the same receive.</param>
        public void ReceivePreLogin(int trailingLength)
        {
            byte[] preLoginPayload =
            {
                0x00, 0x00, 0x0B, 0x00, 0x06,
                0x01, 0x00, 0x11, 0x00, 0x01,
                0xFF,
                0x10, 0x00, 0x00, 0x00, 0x00, 0x00,
                0x01
            };
            byte[] trailingPacket = { 0x04, 0x01, 0x00, 0x09, 0x00, 0x00, 0x01, 0x00, 0xFD };
            int preLoginLength = TdsEnums.HEADER_LEN + preLoginPayload.Length;
            byte[] response = new byte[preLoginLength + trailingLength];
            response[0] = 0x12;
            response[1] = 0x01;
            response[3] = (byte)preLoginLength;
            Buffer.BlockCopy(preLoginPayload, 0, response, TdsEnums.HEADER_LEN,
                preLoginPayload.Length);
            Buffer.BlockCopy(trailingPacket, 0, response, preLoginLength, trailingLength);

            Receive(response);
            byte[] payload = new byte[preLoginPayload.Length];
            Assert.Equal(TdsOperationStatus.Done, State.TryReadByteArray(payload, payload.Length));
            Assert.Equal(preLoginPayload, payload);
        }

        /// <summary>Feeds one receive into the managed SNI packet-processing path without a network read.</summary>
        /// <param name="response">The bytes received together.</param>
        public void Receive(byte[] response)
        {
            SniPacket packet = new(owner: null, id: 1);
            packet.Allocate(headerLength: 0, dataLength: response.Length);
            try
            {
                packet.AppendData(response, response.Length);
                State.ProcessSniPacket(PacketHandle.FromManagedPacket(packet), TdsEnums.SNI_SUCCESS);
            }
            finally
            {
                packet.Release();
            }
        }
#endif

        public void Dispose()
        {
            State.Dispose();
            Switches.Dispose();
        }
    }

#if NET
    /// <summary>Valid non-PLP lengths produce one exact-sized value buffer.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(4096)]
    public void TryReadByteArrayWithContinue_ValidLength_ReturnsExactSizedBuffer(int length)
    {
        // Arrange
        TdsParserStateObject state = new TdsParser(false, false)._physicalStateObj;
        byte[] payload = new byte[length];
        state.SetBuffer(payload, 0, payload.Length);
        state._inBytesPacket = payload.Length;

        // Act
        TdsOperationStatus result;
        byte[]? value = null;
        try
        {
            result = state.TryReadByteArrayWithContinue(length, false, out value);
        }
        finally
        {
            state.Dispose();
        }

        // Assert
        Assert.Equal(TdsOperationStatus.Done, result);
        Assert.Equal(length, Assert.IsType<byte[]>(value).Length);
    }

    /// <summary>A negative non-PLP length is malformed TDS data and cannot represent an empty value.</summary>
    [Fact]
    public void TryReadByteArrayWithContinue_NegativeLength_ThrowsParsingError()
    {
        // Arrange
        TdsParserStateObject state = new TdsParser(false, false)._physicalStateObj;

        // Act
        Exception? error = Record.Exception(() => state.TryReadByteArrayWithContinue(-1, false, out _));
        state.Dispose();

        // Assert
        InvalidOperationException exception = Assert.IsType<InvalidOperationException>(error);
        Assert.Contains("Error state: 18", exception.Message);
        Assert.Contains("Length: -1", exception.Message);
    }

#endif
}
