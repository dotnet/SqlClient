// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#if NET

#nullable enable

using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient.ManagedSni;
using Xunit;

namespace Microsoft.Data.SqlClient.UnitTests.ManagedSni
{
    /// <summary>
    /// Verifies parallel SQL Browser request scheduling, loopback responses, and silent peers.
    /// </summary>
    [Collection(SimulatedServerTestCollection.Name)]
    public sealed class SsrpClientTests
    {
        /// <summary>
        /// Parallel requests must return the peer's response when their caller occupies the
        /// only worker of an exclusive scheduler, for both single- and multiple-address queries.
        /// </summary>
        /// <param name="addressCount">The number of loopback addresses to query in parallel.</param>
        // CI Assert.Equal expected byte[] [5, 1, 0, 66], but the UDP response was null.
        [Trait("category", "flaky")]
        [Trait("category", "probation")]
        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        public async Task SendUDPRequest_SingleWorkerScheduler_ReturnsResponse(int addressCount)
        {
            // Arrange
            IPAddress[] addresses = new IPAddress[addressCount];
            Array.Fill(addresses, IPAddress.Loopback);
            byte[] requestPacket = [0x04, 0x00];
            byte[] responsePacket = [0x05, 0x01, 0x00, 0x42];
            ConcurrentExclusiveSchedulerPair schedulerPair = new(
                TaskScheduler.Default, maxConcurrencyLevel: 1);

            try
            {
                // Act
                Task<SsrpClient.SsrpResult> request = Task.Factory.StartNew(
                    () => SsrpClient.SendUDPRequest(addresses, 1434, requestPacket, true,
                        (endPoint, packet) =>
                        {
                            Assert.Equal(new IPEndPoint(IPAddress.Loopback, 1434), endPoint);
                            Assert.Same(requestPacket, packet);
                            Assert.Same(TaskScheduler.Default, TaskScheduler.Current);
                            return new SsrpClient.SsrpResult { ResponsePacket = responsePacket };
                        }),
                    CancellationToken.None, TaskCreationOptions.None,
                    schedulerPair.ExclusiveScheduler);
                SsrpClient.SsrpResult result = await request.WaitAsync(TimeSpan.FromSeconds(10));

                // Assert
                Assert.Null(result.Error);
                Assert.Equal(responsePacket, result.ResponsePacket);
            }
            finally
            {
                // Cleanup
                schedulerPair.Complete();
            }
        }

        /// <summary>
        /// Parallel requests must retain the real UDP response independently of scheduler coverage.
        /// </summary>
        /// <param name="addressCount">The number of loopback addresses to query in parallel.</param>
        [Trait("category", "flaky")]
        [Trait("category", "probation")]
        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        public async Task SendUDPRequest_LoopbackPeer_ReturnsResponse(int addressCount)
        {
            // Arrange
            using UdpClient server = new(new IPEndPoint(IPAddress.Loopback, 0));
            server.Client.ReceiveTimeout = 10000;
            int port = ((IPEndPoint)server.Client.LocalEndPoint!).Port;
            IPAddress[] addresses = new IPAddress[addressCount];
            Array.Fill(addresses, IPAddress.Loopback);
            byte[] requestPacket = [0x04, 0x00];
            byte[] responsePacket = [0x05, 0x01, 0x00, 0x42];

            // Keep the responder independent of the client's blocking thread-pool workers.
            TaskCompletionSource responderReady = new(
                TaskCreationOptions.RunContinuationsAsynchronously);
            Task reply = Task.Factory.StartNew(() =>
            {
                IPEndPoint peer = new(IPAddress.Any, 0);
                responderReady.SetResult();
                server.Receive(ref peer);
                server.Send(responsePacket, responsePacket.Length, peer);
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

            try
            {
                // Thread creation must not consume the transport's one-second receive budget.
                await responderReady.Task.WaitAsync(TimeSpan.FromSeconds(10));

                // Act
                Task<SsrpClient.SsrpResult> request = Task.Factory.StartNew(
                    () => SsrpClient.SendUDPRequest(addresses, port, requestPacket, true,
                        SsrpClient.SendUDPRequest),
                    CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                SsrpClient.SsrpResult result = await request.WaitAsync(TimeSpan.FromSeconds(10));

                // Assert
                Assert.Null(result.Error);
                Assert.Equal(responsePacket, result.ResponsePacket);
            }
            finally
            {
                // Cleanup
                await reply;
            }
        }

        /// <summary>
        /// A silent SQL Browser peer must let the request time out even when the caller occupies
        /// the only worker of an exclusive scheduler.
        /// </summary>
        [Fact]
        public async Task SendUDPRequest_SingleWorkerSchedulerSilentPeer_ReturnsNoResponse()
        {
            // Arrange
            using UdpClient server = new(new IPEndPoint(IPAddress.Loopback, 0));
            int port = ((IPEndPoint)server.Client.LocalEndPoint!).Port;
            ConcurrentExclusiveSchedulerPair schedulerPair = new(
                TaskScheduler.Default, maxConcurrencyLevel: 1);

            try
            {
                // Act
                Task<SsrpClient.SsrpResult> request = Task.Factory.StartNew(
                    () => SsrpClient.SendUDPRequest([IPAddress.Loopback], port, [0x04, 0x00],
                        true, SsrpClient.SendUDPRequest),
                    CancellationToken.None, TaskCreationOptions.None,
                    schedulerPair.ExclusiveScheduler);
                SsrpClient.SsrpResult result = await request.WaitAsync(TimeSpan.FromSeconds(10));

                // Assert
                Assert.Null(result.Error);
                Assert.Null(result.ResponsePacket);
            }
            finally
            {
                // Cleanup
                schedulerPair.Complete();
            }
        }
    }
}

#endif
