// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#nullable enable

using System;
using System.Reflection;
using Microsoft.Data.SqlClient.Parser;
using Xunit;

#if NET
using Microsoft.Data.SqlClient.ManagedSni;
using Microsoft.Data.SqlClient.Parser.Login;
#endif

namespace Microsoft.Data.SqlClient.UnitTests;

/// <summary>Verifies TLS receive-buffer boundaries and non-PLP value length bounds.</summary>
[Collection(AppContextSwitchTestCollection.Name)]
public class TdsParserStateObjectTests
{
    /// <summary>
    /// Unconsumed plaintext in the active receive buffer must prevent a TLS upgrade.
    /// </summary>
    [Fact]
    public void EnsureNoUnreadDataBeforeTls_UnreadBuffer_ThrowsParsingError()
    {
        using ParserFixture fixture = new();
        fixture.State.SetBuffer(new byte[1], 0, 1);

        InvalidOperationException error =
            Assert.Throws<InvalidOperationException>(fixture.State.EnsureNoUnreadDataBeforeTls);

        Assert.Contains("Error state: 18", error.Message);
    }

    /// <summary>
    /// An incomplete packet payload must prevent TLS even when the receive buffer is drained.
    /// </summary>
    [Fact]
    public void EnsureNoUnreadDataBeforeTls_IncompletePayload_ThrowsParsingError()
    {
        using ParserFixture fixture = new();
        fixture.State._inBytesPacket = 1;

        InvalidOperationException error =
            Assert.Throws<InvalidOperationException>(fixture.State.EnsureNoUnreadDataBeforeTls);

        Assert.Contains("Error state: 18", error.Message);
    }

    /// <summary>
    /// A partially consumed header must prevent TLS even when no active buffer bytes remain.
    /// </summary>
    [Fact]
    public void EnsureNoUnreadDataBeforeTls_IncompleteHeader_ThrowsParsingError()
    {
        using ParserFixture fixture = new();
        fixture.State._partialHeaderBytesRead = 1;

        InvalidOperationException error =
            Assert.Throws<InvalidOperationException>(fixture.State.EnsureNoUnreadDataBeforeTls);

        Assert.Contains("Error state: 18", error.Message);
    }

    /// <summary>
    /// Empty and fully consumed receive buffers must not block a valid TLS upgrade.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void EnsureNoUnreadDataBeforeTls_DrainedBuffers_DoesNotThrow(int consumedBytes)
    {
        using ParserFixture fixture = new();
        fixture.State.SetBuffer(new byte[consumedBytes], consumedBytes, consumedBytes);

        Exception? error = Record.Exception(fixture.State.EnsureNoUnreadDataBeforeTls);

        Assert.Null(error);
    }

#if NET
    /// <summary>
    /// The PRELOGIN handshake must reject trailing plaintext before attempting to enable TLS.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    [InlineData(9)]
    public void ConsumePreLoginHandshake_BufferedData_ThrowsBeforeTls(int trailingLength)
    {
        using ParserFixture fixture = new(useManagedNetworking: true);
        fixture.Parser.EncryptionOptions = EncryptionOptions.ON;
        fixture.ReceivePreLogin(trailingLength, replayForHandshake: true);
        MethodInfo handshake = typeof(TdsParser).GetMethod("ConsumePreLoginHandshake",
            BindingFlags.Instance | BindingFlags.NonPublic)!;

        TargetInvocationException invocation = Assert.Throws<TargetInvocationException>(() =>
            handshake.Invoke(fixture.Parser, new object?[]
            {
                SqlConnectionEncryptOption.Mandatory, false, false, false, false, false, null
            }));

        InvalidOperationException error = Assert.IsType<InvalidOperationException>(
            invocation.InnerException);
        Assert.Contains("Error state: 18", error.Message);
        Assert.Equal(trailingLength, fixture.State._inBytesRead - fixture.State._inBytesUsed);
        Assert.Equal(0, fixture.State._inBytesPacket);
    }

    /// <summary>
    /// A controlled receive containing PRELOGIN and a partial header, incomplete payload, or
    /// complete trailing packet must be rejected independently of TCP read boundaries.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    [InlineData(9)]
    public void EnsureNoUnreadDataBeforeTls_BufferedDataAfterPreLogin_ThrowsParsingError(
        int trailingLength)
    {
        using ParserFixture fixture = new(useManagedNetworking: true);
        fixture.ReceivePreLogin(trailingLength);

        InvalidOperationException error =
            Assert.Throws<InvalidOperationException>(fixture.State.EnsureNoUnreadDataBeforeTls);

        Assert.Contains("Error state: 18", error.Message);
    }

    /// <summary>
    /// Consuming exactly PRELOGIN must leave the receive path ready for TLS.
    /// </summary>
    [Fact]
    public void EnsureNoUnreadDataBeforeTls_ConsumedPreLogin_DoesNotThrow()
    {
        using ParserFixture fixture = new(useManagedNetworking: true);
        fixture.ReceivePreLogin(trailingLength: 0);

        Exception? error = Record.Exception(fixture.State.EnsureNoUnreadDataBeforeTls);

        Assert.Null(error);
    }
#endif

    /// <summary>
    /// Owns an unconnected parser and restores the networking switch after each test.
    /// </summary>
    private sealed class ParserFixture : IDisposable
    {
#if NET
        private const string ManagedNetworkingSwitch =
            "Switch.Microsoft.Data.SqlClient.UseManagedNetworkingOnWindows";
        private readonly bool _originalManagedNetworking;
#endif

        public TdsParser Parser { get; }

        public TdsParserStateObject State => Parser._physicalStateObj;

        public ParserFixture(bool useManagedNetworking = false)
        {
#if NET
            AppContext.TryGetSwitch(ManagedNetworkingSwitch, out _originalManagedNetworking);
            AppContext.SetSwitch(ManagedNetworkingSwitch, useManagedNetworking);
#endif
            Parser = new TdsParser(MARS: false, fAsynchronous: false);
        }

#if NET
        /// <summary>
        /// Processes one exact receive and consumes PRELOGIN without involving TCP.
        /// </summary>
        public void ReceivePreLogin(int trailingLength, bool replayForHandshake = false)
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

            if (replayForHandshake)
            {
                // Replay one controlled receive through the handshake's network-read entry point.
                State.SetBuffer(new byte[TdsEnums.HEADER_LEN], TdsEnums.HEADER_LEN,
                    TdsEnums.HEADER_LEN);
                State.SetSnapshot();
                State.SetBuffer(new byte[response.Length], 0, 0);
            }

            SniPacket packet = new();
            packet.Allocate(headerLength: 0, dataLength: response.Length);
            try
            {
                packet.AppendData(response, response.Length);
                State.ProcessSniPacket(PacketHandle.FromManagedPacket(packet), TdsEnums.SNI_SUCCESS);
                if (replayForHandshake)
                {
                    State.PrepareReplaySnapshot();
                    return;
                }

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
#if NET
            AppContext.SetSwitch(ManagedNetworkingSwitch, _originalManagedNetworking);
#endif
        }
    }

#if NET
    /// <summary>A negative non-PLP length is malformed TDS data and cannot represent an empty value.</summary>
    [Fact]
    public void TryReadStringWithEncoding_NegativeLength_ThrowsParsingError()
    {
        // Arrange
        TdsParserStateObject state = new TdsParser(false, false)._physicalStateObj;

        // Act
        Exception? error = Record.Exception(() => state.TryReadStringWithEncoding(-1, System.Text.Encoding.Unicode, false, out _));
        state.Dispose();

        // Assert
        InvalidOperationException exception = Assert.IsType<InvalidOperationException>(error);
        Assert.Contains("Error state: 18", exception.Message);
        Assert.Contains("Length: -1", exception.Message);
    }

#endif
}
