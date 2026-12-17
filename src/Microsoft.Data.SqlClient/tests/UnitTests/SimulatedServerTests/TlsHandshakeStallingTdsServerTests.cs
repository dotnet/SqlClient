// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#if NET

using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using Microsoft.SqlServer.TDS.EndPoint;
using Microsoft.SqlServer.TDS.Servers;
using Xunit;

namespace Microsoft.Data.SqlClient.UnitTests.SimulatedServerTests;

/// <summary>
/// Verifies that releasing a stalled handshake ends transport processing.
/// </summary>
[Collection(SimulatedServerTestCollection.Name)]
public sealed class TlsHandshakeStallingTdsServerTests
{
    /// <summary>
    /// A worker released during disposal must not probe the aborted stream for another byte.
    /// </summary>
    [Fact]
    public void Dispose_HandshakeStalled_LeavesRemainingBytesUnread()
    {
        // Arrange
        using MemoryStream handshake = new(new byte[] { 0x16, 0x03 });
        using BufferedHandshakeServer server = new(handshake);
        server.Start();
        using TcpClient peer = new();
        peer.Connect(IPAddress.Loopback, server.EndPoint.Port);
        peer.GetStream().WriteByte(0x16);
        Assert.True(server.HandshakeStalled.Wait(TimeSpan.FromSeconds(30)));

        // Act
        server.Dispose();

        // Assert
        Assert.Equal(1, handshake.Position);
    }

    /// <summary>
    /// Keeps the hook's input readable across socket closure so a late read is observable
    /// regardless of how the OS reports a concurrent close.
    /// </summary>
    private sealed class BufferedHandshakeServer(Stream handshake)
        : TlsHandshakeStallingTdsServer(new TdsServerArguments { TlsFirst = true })
    {
        public override bool OnTlsHandshakeStarting(ITDSServerSession session, Stream transport) =>
            base.OnTlsHandshakeStarting(session, handshake);
    }
}

#endif
