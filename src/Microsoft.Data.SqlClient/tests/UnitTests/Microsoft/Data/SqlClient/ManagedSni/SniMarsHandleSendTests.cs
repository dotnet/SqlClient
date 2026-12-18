// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#if NET

using System;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading;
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
        /// A packet for a session that does not exist ends the connection and disposes the
        /// physical handle. Asynchronous sends queued behind a full send window must complete
        /// then too.
        /// </summary>
        [Fact]
        public async Task SendAsync_PacketForUnknownSessionWithQueuedSends_CompletesQueuedSends()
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
                connection.SendFromPeer(UnknownSessionHeader());

                // Assert
                Assert.Equal(TdsEnums.SNI_ERROR, await ReceiveAsync(session));
                bool completed = await WaitUntilAsync(
                    () => Array.TrueForAll(queued, packet => packet.IsInvalid));
                Assert.True(completed, "Queued sends did not complete after the connection ended.");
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
                uint sendResult = TdsEnums.SNI_SUCCESS;
                Thread send = new(() => sendResult = session.Send(blocked)) { IsBackground = true };
                send.Start();
                // The reset must find the send already waiting for the acknowledgment. A send
                // that starts after the reset returns the error without waiting, and would not
                // show that a waiting send is released.
                Assert.True(
                    await WaitUntilAsync(() => IsWaiting(send)),
                    "The send did not wait for the send window.");

                // Act
                parser.State = TdsParserState.Broken;
                connection.Reset();

                // Assert
                Assert.Equal(TdsEnums.SNI_ERROR, await ReceiveAsync(session));
                Assert.True(
                    send.Join(s_timeout),
                    "The waiting send was not released after the connection reset.");
                Assert.Equal(TdsEnums.SNI_ERROR, sendResult);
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

        /// <summary>
        /// A sender holds its session lock while it takes the demultiplexer lock, so handling a
        /// connection reset must not wait for a session lock while it holds the demultiplexer
        /// lock; otherwise the two threads deadlock.
        /// </summary>
        [Fact]
        public async Task ConnectionReset_SessionLockHeld_ReleasesDemuxerLock()
        {
            // Arrange
            using LocalConnection connection = new();
            SniMarsConnection mars = new(connection.Handle);
            TdsParser parser = new(MARS: true, fAsynchronous: true);
            TdsParserStateObjectManaged callback = new(parser) { TimeoutTime = long.MaxValue };
            try
            {
                Assert.Equal(TdsEnums.SNI_SUCCESS_IO_PENDING, mars.StartReceive());
                SniMarsHandle session = mars.CreateMarsSession(callback, async: true);
                parser.State = TdsParserState.Broken;

                // Act
                bool demuxerLockTaken = await Task.Run(() =>
                {
                    // The lock order of a sender: session first, then the demultiplexer.
                    lock (session)
                    {
                        connection.Reset();
                        // The error is visible once the reset is being handled.
                        Assert.Equal(
                            TdsEnums.SNI_ERROR,
                            session.Receive(out _, (int)s_timeout.TotalMilliseconds));

                        bool taken = Monitor.TryEnter(mars.DemuxerSync, s_timeout);
                        if (taken)
                        {
                            Monitor.Exit(mars.DemuxerSync);
                        }
                        return taken;
                    }
                });

                // Assert
                Assert.True(
                    demuxerLockTaken,
                    "The demultiplexer lock was held while waiting for the session lock.");
            }
            finally
            {
                // Cleanup
                callback.Dispose();
                parser._physicalStateObj.Dispose();
            }
        }

        /// <summary>
        /// A synchronous send issued after the connection has failed must return the error
        /// without writing, even when the send window is open.
        /// </summary>
        [Fact]
        public async Task Send_AfterConnectionError_ReturnsErrorWithoutWriting()
        {
            // Arrange
            using LocalConnection connection = new();
            SniMarsConnection mars = new(connection.Handle);
            TdsParser parser = new(MARS: true, fAsynchronous: false);
            TdsParserStateObjectManaged callback = new(parser) { TimeoutTime = long.MaxValue };
            SniPacket? packet = null;
            try
            {
                Assert.Equal(TdsEnums.SNI_SUCCESS_IO_PENDING, mars.StartReceive());
                SniMarsHandle session = mars.CreateMarsSession(callback, async: false);
                parser.State = TdsParserState.Broken;
                // The peer stops sending but still reads, so a write would succeed.
                connection.CloseFromPeer();
                Assert.Equal(TdsEnums.SNI_ERROR, await ReceiveAsync(session));
                packet = RentDataPacket(session);

                // Act
                uint result = session.Send(packet);

                // Assert
                Assert.Equal(TdsEnums.SNI_ERROR, result);
                // Closing the handle ends the stream, so the peer reads exactly what was written.
                connection.Handle.Dispose();
                Assert.Equal(SniSmuxHeader.HEADER_LENGTH, connection.ReceiveUntilCloseFromHandle());
            }
            finally
            {
                // Cleanup
                if (packet is not null && !packet.IsInvalid)
                {
                    connection.Handle.ReturnPacket(packet);
                }
                callback.Dispose();
                parser._physicalStateObj.Dispose();
            }
        }

        /// <summary>
        /// An asynchronous send issued after the connection has failed must complete with the
        /// error without writing, even when the send window is open.
        /// </summary>
        [Fact]
        public async Task SendAsync_AfterConnectionError_CompletesWithoutWriting()
        {
            // Arrange
            using LocalConnection connection = new();
            SniMarsConnection mars = new(connection.Handle);
            TdsParser parser = new(MARS: true, fAsynchronous: true);
            TdsParserStateObjectManaged callback = new(parser) { TimeoutTime = long.MaxValue };
            SniPacket? packet = null;
            try
            {
                Assert.Equal(TdsEnums.SNI_SUCCESS_IO_PENDING, mars.StartReceive());
                SniMarsHandle session = mars.CreateMarsSession(callback, async: true);
                parser.State = TdsParserState.Broken;
                // The peer stops sending but still reads, so a write would succeed.
                connection.CloseFromPeer();
                Assert.Equal(TdsEnums.SNI_ERROR, await ReceiveAsync(session));
                packet = RentDataPacket(session);

                // Act
                Assert.Equal(TdsEnums.SNI_SUCCESS_IO_PENDING, session.SendAsync(packet));

                // Assert
                SniPacket sent = packet;
                Assert.True(await WaitUntilAsync(() => sent.IsInvalid), "The send did not complete.");
                // Closing the handle ends the stream, so the peer reads exactly what was written.
                connection.Handle.Dispose();
                Assert.Equal(SniSmuxHeader.HEADER_LENGTH, connection.ReceiveUntilCloseFromHandle());
            }
            finally
            {
                // Cleanup
                if (packet is not null && !packet.IsInvalid)
                {
                    connection.Handle.ReturnPacket(packet);
                }
                callback.Dispose();
                parser._physicalStateObj.Dispose();
            }
        }

        /// <summary>
        /// A packet for a session that does not exist disposes the physical handle. A send after
        /// that must return the error, and its packet must still go back to the pool.
        /// </summary>
        [Fact]
        public void Send_AfterPacketForUnknownSession_ReturnsErrorAndPacket()
        {
            // Arrange
            using LocalConnection connection = new();
            SniMarsConnection mars = new(connection.Handle);
            TdsParser parser = new(MARS: true, fAsynchronous: false);
            TdsParserStateObjectManaged callback = new(parser) { TimeoutTime = long.MaxValue };
            SniPacket? packet = null;
            try
            {
                Assert.Equal(TdsEnums.SNI_SUCCESS_IO_PENDING, mars.StartReceive());
                SniMarsHandle session = mars.CreateMarsSession(callback, async: false);
                packet = RentDataPacket(session);
                parser.State = TdsParserState.Broken;
                connection.SendFromPeer(UnknownSessionHeader());
                Assert.True(connection.WaitForCloseFromHandle(), "The physical handle was not disposed.");

                // Act
                uint result = session.Send(packet);
                session.ReturnPacket(packet);

                // Assert
                Assert.Equal(TdsEnums.SNI_ERROR, result);
                Assert.True(packet.IsInvalid);
            }
            finally
            {
                // Cleanup
                if (packet is not null && !packet.IsInvalid)
                {
                    connection.Handle.ReturnPacket(packet);
                }
                callback.Dispose();
                parser._physicalStateObj.Dispose();
            }
        }

        private static bool IsWaiting(Thread thread) =>
            (thread.ThreadState & System.Threading.ThreadState.WaitSleepJoin) != 0;

        private static SniPacket RentDataPacket(SniMarsHandle session)
        {
            SniPacket packet = session.RentPacket(SniSmuxHeader.HEADER_LENGTH, dataSize: 1);
            packet.AppendData(new byte[] { 42 }, 1);
            return packet;
        }

        private static byte[] UnknownSessionHeader()
        {
            byte[] header = new byte[SniSmuxHeader.HEADER_LENGTH];
            new SniSmuxHeader
            {
                SMID = 83,
                flags = (byte)SniSmuxFlags.SMUX_ACK,
                sessionId = ushort.MaxValue,
                length = SniSmuxHeader.HEADER_LENGTH
            }.Write(header);
            return header;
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
                using CancellationTokenSource timeout = new(s_timeout);
                _peer = listener.AcceptSocketAsync(timeout.Token).AsTask().GetAwaiter().GetResult();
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

            public void SendFromPeer(byte[] bytes) => _peer.Send(bytes);

            /// <summary>
            /// Ends the peer's side of the stream; the peer still reads what the handle writes.
            /// </summary>
            public void CloseFromPeer() => _peer.Shutdown(SocketShutdown.Send);

            /// <summary>
            /// Reads what the handle writes until the handle is disposed, which ends the stream.
            /// Returns the number of bytes read, or -1 if the stream does not end in time.
            /// </summary>
            public int ReceiveUntilCloseFromHandle()
            {
                byte[] buffer = new byte[1024];
                int total = 0;
                while (_peer.Poll((int)s_timeout.TotalMicroseconds, SelectMode.SelectRead))
                {
                    int read = _peer.Receive(buffer);
                    if (read == 0)
                    {
                        return total;
                    }
                    total += read;
                }
                return -1;
            }

            public bool WaitForCloseFromHandle() => ReceiveUntilCloseFromHandle() >= 0;

            public void Dispose()
            {
                Handle.Dispose();
                _peer.Dispose();
            }
        }
    }
}

#endif
