// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Reflection;
using Microsoft.Data.SqlClient.Parser;
using Microsoft.Data.SqlClient.Tests.Common;
using Xunit;

#if NET
using Microsoft.Data.SqlClient.Internal;
using Microsoft.Data.SqlClient.ManagedSni;
#endif

namespace Microsoft.Data.SqlClient.UnitTests;

/// <summary>
/// Verifies that every parser buffer is drained before the connection can upgrade to TLS.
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
    /// Plaintext retained outside the active buffer must also prevent TLS on every framework.
    /// </summary>
    [Fact]
    public void EnsureNoUnreadDataBeforeTls_PendingPartialPacket_ThrowsParsingError()
    {
        // Arrange
        using ParserFixture fixture = new();
        typeof(TdsParserStateObject).GetField("_partialPacket",
            BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(fixture.State, new Packet
            {
                Buffer = new byte[] { 0x04 },
                CurrentLength = 1
            });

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
    /// A controlled receive containing PRELOGIN and a partial header, incomplete payload, or
    /// complete trailing packet must be rejected in both packet-processing implementations.
    /// </summary>
    [Theory]
    [InlineData(true, 1)]
    [InlineData(true, 8)]
    [InlineData(true, 9)]
    [InlineData(false, 1)]
    [InlineData(false, 8)]
    [InlineData(false, 9)]
    public void EnsureNoUnreadDataBeforeTls_BufferedDataAfterPreLogin_ThrowsParsingError(
        bool useCompatibilityProcessSni, int trailingLength)
    {
        // Arrange
        using ParserFixture fixture = new();
        fixture.Switches.UseCompatibilityProcessSni = useCompatibilityProcessSni;
        fixture.ReceivePreLogin(trailingLength);

        // Act
        Action upgrade = fixture.State.EnsureNoUnreadDataBeforeTls;

        // Assert
        InvalidOperationException error = Assert.Throws<InvalidOperationException>(upgrade);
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
#endif

    /// <summary>
    /// Owns an unconnected parser and restores process-wide networking switches after each test.
    /// </summary>
    private sealed class ParserFixture : IDisposable
    {
        public LocalAppContextSwitchesHelper Switches { get; } = new();

        public TdsParserStateObject State { get; }

        public ParserFixture()
        {
            TdsParser parser = new(MARS: false, fAsynchronous: false);
#if NET
            // Controlled receives use managed packets, independent of OS-specific test constants.
            if (parser._physicalStateObj is not TdsParserStateObjectManaged)
            {
                parser._physicalStateObj.Dispose();
                parser._physicalStateObj = new TdsParserStateObjectManaged(parser);
            }
#endif
            State = parser._physicalStateObj;
        }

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

            SniPacket packet = new(owner: null, id: 1);
            packet.Allocate(headerLength: 0, dataLength: response.Length);
            try
            {
                packet.AppendData(response, response.Length);
                State.ProcessSniPacket(PacketHandle.FromManagedPacket(packet), TdsEnums.SNI_SUCCESS);
                byte[] payload = new byte[preLoginPayload.Length];
                Assert.Equal(TdsOperationStatus.Done,
                    State.TryReadByteArray(payload, payload.Length));
                Assert.Equal(preLoginPayload, payload);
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
