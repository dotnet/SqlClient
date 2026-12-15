// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#if NET

using System;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient.ManagedSni;
using Xunit;

namespace Microsoft.Data.SqlClient.UnitTests.ManagedSni
{
    [Collection(SimulatedServerTestCollection.Name)]
    public sealed class SniHandleTests
    {
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AuthenticateAsClientAsync_SingleWorkerScheduler_CompletesCancellation(bool synchronousWait)
        {
            using TcpListener server = new(IPAddress.Loopback, 0);
            server.Start();
            using TcpClient client = new();
            Task connect = client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)server.LocalEndpoint).Port);
            using TcpClient peer = await server.AcceptTcpClientAsync();
            await connect;
            using SslStream sslStream = new(client.GetStream());
            using CancellationTokenSource cancellation = new();
            ConcurrentExclusiveSchedulerPair schedulerPair = new(
                TaskScheduler.Default, maxConcurrencyLevel: 1);
            MethodInfo method = typeof(SniHandle).GetMethod(
                "AuthenticateAsClientAsync", BindingFlags.Static | BindingFlags.NonPublic)
                ?? throw new MissingMethodException(typeof(SniHandle).FullName, "AuthenticateAsClientAsync");
            var authenticate = method.CreateDelegate<Func<SslStream, string, X509CertificateCollection, CancellationToken, Task>>();

            try
            {
                Task handshake = Task.Factory.StartNew(async () =>
                {
                    // The peer never answers ClientHello; cancellation must settle the wrapper
                    // even when a synchronous caller occupies the scheduler's only worker.
                    cancellation.CancelAfter(TimeSpan.FromSeconds(1));
                    Task authentication = authenticate(sslStream, "localhost", new(), cancellation.Token);
                    if (synchronousWait)
                    {
                        authentication.GetAwaiter().GetResult();
                    }
                    else
                    {
                        await authentication.ConfigureAwait(false);
                    }
                }, CancellationToken.None, TaskCreationOptions.None,
                    schedulerPair.ExclusiveScheduler).Unwrap();

                await Assert.ThrowsAnyAsync<OperationCanceledException>(
                    () => handshake.WaitAsync(TimeSpan.FromSeconds(10)));
            }
            finally
            {
                schedulerPair.Complete();
            }
        }
    }
}

#endif
