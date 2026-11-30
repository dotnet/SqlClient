// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#if NET

using System;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using Microsoft.Data.ProviderBase;
using Microsoft.Data.SqlClient.Connection;
using Microsoft.Data.SqlClient.ManagedSni;
using Microsoft.Data.SqlClient.Parser;
using Xunit;

namespace Microsoft.Data.SqlClient.UnitTests.ManagedSni
{
    /// <summary>
    /// Covers MARS sends that wait for the peer to open the SMUX send window when the physical
    /// connection is lost.
    /// </summary>
    public sealed class SniMarsHandleSendTests
    {
        // A new session may send sequence numbers below its initial highwater of 4, and the
        // SYN packet takes the first one.
        private const int InitialSendWindow = 3;
        private const int PacketsBeyondWindow = 2;
        private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(5);

        /// <summary>
        /// Asynchronous sends queued behind a full send window must complete when the connection
        /// is reset; otherwise the write task of the command that issued them never completes.
        /// </summary>
        [Fact]
        public async Task SendAsync_ConnectionResetWithQueuedSends_CompletesQueuedSends()
        {
            // Arrange
            using LocalConnection connection = new();
            SniMarsConnection mars = new(connection.Handle);
            TdsParser parser = new(MARS: true, fAsynchronous: true);
            TdsParserStateObjectManaged callback = new(parser) { TimeoutTime = long.MaxValue };
            SniPacket[] packets = new SniPacket[InitialSendWindow + PacketsBeyondWindow];
            try
            {
                Assert.Equal(TdsEnums.SNI_SUCCESS_IO_PENDING, mars.StartReceive());
                SniMarsHandle session = mars.CreateMarsSession(callback, async: true);
                // Rent every packet before sending: a completed send returns its packet to the
                // pool, and a later rent would hand the same instance out again.
                for (int i = 0; i < packets.Length; i++)
                {
                    packets[i] = RentDataPacket(session);
                }
                foreach (SniPacket packet in packets)
                {
                    Assert.Equal(TdsEnums.SNI_SUCCESS_IO_PENDING, session.SendAsync(packet));
                }
                SniPacket[] sent = packets[..InitialSendWindow];
                SniPacket[] queued = packets[InitialSendWindow..];
                Assert.True(
                    await WaitUntilAsync(() => Array.TrueForAll(sent, packet => packet.IsInvalid)));
                Assert.All(queued, packet => Assert.False(packet.IsInvalid));

                // Act
                parser.State = TdsParserState.Broken;
                connection.Reset();

                // Assert
                Assert.Equal(TdsEnums.SNI_ERROR, await ReceiveAsync(session));
                bool completed = await WaitUntilAsync(
                    () => Array.TrueForAll(queued, packet => packet.IsInvalid));
                Assert.True(completed, "Queued sends did not complete after the connection reset.");
            }
            finally
            {
                // Cleanup
                foreach (SniPacket? packet in packets)
                {
                    if (packet is not null && !packet.IsInvalid)
                    {
                        connection.Handle.ReturnPacket(packet);
                    }
                }
                callback.Dispose();
                parser._physicalStateObj.Dispose();
            }
        }

        /// <summary>
        /// A synchronous send blocked on a full send window must return an error when the
        /// connection is reset instead of waiting for an acknowledgment that can no longer arrive.
        /// </summary>
        [Fact]
        public async Task Send_ConnectionResetWhileBlockedOnSendWindow_ReturnsError()
        {
            // Arrange
            using LocalConnection connection = new();
            SniMarsConnection mars = new(connection.Handle);
            TdsParser parser = new(MARS: true, fAsynchronous: false);
            TdsParserStateObjectManaged callback = new(parser) { TimeoutTime = long.MaxValue };
            SniPacket? blocked = null;
            try
            {
                Assert.Equal(TdsEnums.SNI_SUCCESS_IO_PENDING, mars.StartReceive());
                SniMarsHandle session = mars.CreateMarsSession(callback, async: false);
                for (int i = 0; i < InitialSendWindow; i++)
                {
                    SniPacket packet = RentDataPacket(session);
                    Assert.Equal(TdsEnums.SNI_SUCCESS, session.Send(packet));
                    session.ReturnPacket(packet);
                }
                blocked = RentDataPacket(session);
                Task<uint> send = Task.Factory.StartNew(
                    () => session.Send(blocked), TaskCreationOptions.LongRunning);

                // Act
                parser.State = TdsParserState.Broken;
                connection.Reset();

                // Assert
                Assert.Equal(TdsEnums.SNI_ERROR, await ReceiveAsync(session));
                Assert.Same(send, await Task.WhenAny(send, Task.Delay(s_timeout)));
                Assert.Equal(TdsEnums.SNI_ERROR, await send);
            }
            finally
            {
                // Cleanup
                if (blocked is not null && !blocked.IsInvalid)
                {
                    connection.Handle.ReturnPacket(blocked);
                }
                callback.Dispose();
                parser._physicalStateObj.Dispose();
            }
        }

        private static SniPacket RentDataPacket(SniMarsHandle session)
        {
            SniPacket packet = session.RentPacket(SniSmuxHeader.HEADER_LENGTH, dataSize: 1);
            packet.AppendData(new byte[] { 42 }, 1);
            return packet;
        }

        private static Task<uint> ReceiveAsync(SniMarsHandle session) =>
            Task.Run(() => session.Receive(out _, (int)s_timeout.TotalMilliseconds));

        private static async Task<bool> WaitUntilAsync(Func<bool> condition)
        {
            Stopwatch elapsed = Stopwatch.StartNew();
            while (!condition())
            {
                if (elapsed.Elapsed > s_timeout)
                {
                    return false;
                }
                await Task.Delay(10);
            }
            return true;
        }

        /// <summary>
        /// A managed TCP handle connected to a local socket that never acknowledges SMUX packets.
        /// </summary>
        private sealed class LocalConnection : IDisposable
        {
            private readonly Socket _peer;

            public SniHandle Handle { get; }

            public LocalConnection()
            {
                using TcpListener listener = new(IPAddress.Loopback, 0);
                listener.Start();
                SQLDNSInfo? pendingDnsInfo = null;
                Handle = new SniTcpHandle(
                    IPAddress.Loopback.ToString(),
                    ((IPEndPoint)listener.LocalEndpoint).Port,
                    TimeoutTimer.StartNew(s_timeout),
                    parallel: false,
                    SqlConnectionIPAddressPreference.IPv4First,
                    cachedFQDN: nameof(SniMarsHandleSendTests),
                    ref pendingDnsInfo,
                    tlsFirst: false,
                    hostNameInCertificate: null,
                    serverCertificateFilename: null);
                _peer = listener.AcceptSocket();
                Assert.Equal(TdsEnums.SNI_SUCCESS, Handle.Status);
            }

            /// <summary>
            /// Closes the peer with a TCP reset, as a dropped connection does.
            /// </summary>
            public void Reset()
            {
                _peer.LingerState = new LingerOption(true, 0);
                _peer.Close();
            }

            public void Dispose()
            {
                Handle.Dispose();
                _peer.Dispose();
            }
        }
    }
}

#endif
