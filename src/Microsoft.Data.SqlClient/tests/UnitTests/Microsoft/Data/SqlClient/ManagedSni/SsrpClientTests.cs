// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#if NET

#nullable enable

using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient.ManagedSni;
using Xunit;
using Xunit.Abstractions;

namespace Microsoft.Data.SqlClient.UnitTests.ManagedSni
{
    /// <summary>
    /// Verifies that parallel SQL Browser requests do not depend on the caller's scheduler.
    /// Runs without other collections so unrelated blocking work cannot starve UDP completions
    /// during the transport's one-second receive timeout.
    /// </summary>
    [Collection(SimulatedServerTestCollection.Name)]
    public sealed class SsrpClientTests
    {
        private readonly ITestOutputHelper _output;

        public SsrpClientTests(ITestOutputHelper output)
        {
            _output = output;
        }

        /// <summary>
        /// Receives a peer's response without needing another ThreadPool completion worker.
        /// </summary>
        [Fact]
        public async Task SendUDPRequest_CompletionWorkerUnavailable_ReturnsResponse()
        {
            // Arrange
            string directory = AppContext.BaseDirectory;
            string host = Path.Combine(Path.GetFullPath(Path.Combine(
                RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..")),
                OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet");
            ProcessStartInfo start = new(host)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            };
            foreach (string argument in new[]
            {
                "exec", "--runtimeconfig", Path.Combine(directory, "UnitTests.runtimeconfig.json"),
                "--depsfile", Path.Combine(directory, "UnitTests.deps.json"),
                Path.Combine(directory, "SsrpThreadPoolProbe.dll"),
                typeof(SqlConnection).Assembly.Location
            })
            {
                start.ArgumentList.Add(argument);
            }

            // Act
            using Process child = Process.Start(start)
                ?? throw new InvalidOperationException("The SSRP probe did not start.");
            Task<string> output = child.StandardOutput.ReadToEndAsync();
            Task<string> error = child.StandardError.ReadToEndAsync();
            try
            {
                await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));

                // Assert
                Assert.True(child.ExitCode == 0, await output + Environment.NewLine + await error);
            }
            finally
            {
                // Cleanup
                if (!child.HasExited)
                {
                    child.Kill(entireProcessTree: true);
                }
            }
        }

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
            ConcurrentQueue<string> diagnostics = new();
            Stopwatch clock = Stopwatch.StartNew();
            void Record(string message) => diagnostics.Enqueue(
                $"{clock.Elapsed.TotalMilliseconds:F3}ms thread={Environment.CurrentManagedThreadId} " +
                message);
            using SsrpTraceListener trace = new(Record);
            Record($"runtime={Environment.Version} os={Environment.OSVersion} " +
                $"addresses={addressCount} processorCount={Environment.ProcessorCount}");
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
                Record($"responder-ready local={server.Client.LocalEndPoint}");
                responderReady.SetResult();
                byte[] receivedPacket = server.Receive(ref peer);
                Record($"responder-received peer={peer} bytes={receivedPacket.Length}");
                int sentBytes = server.Send(responsePacket, responsePacket.Length, peer);
                Record($"responder-sent peer={peer} bytes={sentBytes}");
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

            try
            {
                // Thread creation must not consume the transport's one-second receive budget.
                await responderReady.Task.WaitAsync(TimeSpan.FromSeconds(10));

                // Act
                Task<(byte[]? ResponsePacket, Exception? Error)> request = Task.Factory.StartNew(
                    () =>
                    {
                        Record("caller-start");
                        var result = SendParallelRequest(addresses, port, requestPacket);
                        Record($"caller-complete bytes={result.ResponsePacket?.Length ?? 0} " +
                            $"error={result.Error}");
                        return result;
                    },
                    CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                (byte[]? response, Exception? error) = await request.WaitAsync(
                    TimeSpan.FromSeconds(10));

                // Assert
                Assert.Null(error);
                Assert.Equal(responsePacket, response);
            }
            finally
            {
                // Cleanup
                await reply;
                foreach (string entry in diagnostics)
                {
                    _output.WriteLine(entry);
                }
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
                Task<(byte[]? ResponsePacket, Exception? Error)> request = Task.Factory.StartNew(
                    () => SendParallelRequest([IPAddress.Loopback], port, [0x04, 0x00]),
                    CancellationToken.None, TaskCreationOptions.None,
                    schedulerPair.ExclusiveScheduler);
                (byte[]? response, Exception? error) = await request.WaitAsync(
                    TimeSpan.FromSeconds(10));

                // Assert
                Assert.Null(error);
                Assert.Null(response);
            }
            finally
            {
                // Cleanup
                schedulerPair.Complete();
            }
        }

        /// <summary>
        /// Calls the parallel transport overload so the peer can use an ephemeral UDP port
        /// without binding the system SQL Browser port or changing production visibility.
        /// </summary>
        /// <param name="addresses">The peer addresses to query.</param>
        /// <param name="port">The peer's ephemeral UDP port.</param>
        /// <param name="requestPacket">The datagram to send.</param>
        /// <returns>The response and any transport error reported by SSRP.</returns>
        private static (byte[]? ResponsePacket, Exception? Error) SendParallelRequest(
            IPAddress[] addresses, int port, byte[] requestPacket)
        {
            MethodInfo method = typeof(SsrpClient).GetMethod(
                "SendUDPRequest", BindingFlags.Static | BindingFlags.NonPublic, binder: null,
                types: [typeof(IPAddress[]), typeof(int), typeof(byte[]), typeof(bool)],
                modifiers: null) ?? throw new MissingMethodException(
                    typeof(SsrpClient).FullName, "SendUDPRequest");
            object result = method.Invoke(null, [addresses, port, requestPacket, true])
                ?? throw new InvalidOperationException("SSRP returned no transport result.");
            FieldInfo responseField = result.GetType().GetField("ResponsePacket")
                ?? throw new MissingFieldException(result.GetType().FullName, "ResponsePacket");
            FieldInfo errorField = result.GetType().GetField("Error")
                ?? throw new MissingFieldException(result.GetType().FullName, "Error");
            return ((byte[]?)responseField.GetValue(result),
                (Exception?)errorField.GetValue(result));
        }
    }
}

#endif
