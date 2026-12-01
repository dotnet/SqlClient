// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient.Tests.Common;
using Xunit;

namespace Microsoft.Data.SqlClient.UnitTests.SimulatedServerTests;

/// <summary>
/// Verifies that unread TDS data is rejected at the transition from pre-login to TLS.
/// </summary>
[Collection(SimulatedServerTestCollection.Name)]
public sealed class PreLoginTlsBoundaryTests
{
    #if NET
    /// <summary>
    /// With managed SNI, a response packet followed by extra buffered data is rejected before the
    /// client starts TLS, for both packet processing implementations.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Open_ManagedSniBufferedDataAfterPreLoginResponse_RejectsBeforeTls(
        bool useCompatibilityProcessSni)
    {
        // Arrange
        using LocalAppContextSwitchesHelper switches = new()
        {
            UseManagedNetworking = true,
            UseCompatibilityProcessSni = useCompatibilityProcessSni
        };
        using PreLoginBoundaryServer server = new();
        using SqlConnection connection = CreateConnection(server);

        // Act
        InvalidOperationException error = Assert.Throws<InvalidOperationException>(connection.Open);

        // Assert
        Assert.Contains("Error state: 18", error.Message);
        Assert.False(server.ClientSentDataAfterPreLogin.GetAwaiter().GetResult());
    }

    /// <summary>
    /// With managed SNI, an async response packet followed by extra buffered data is rejected
    /// before the client starts TLS, for both packet processing implementations.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OpenAsync_ManagedSniBufferedDataAfterPreLoginResponse_RejectsBeforeTls(
        bool useCompatibilityProcessSni)
    {
        // Arrange
        using LocalAppContextSwitchesHelper switches = new()
        {
            UseManagedNetworking = true,
            UseCompatibilityProcessSni = useCompatibilityProcessSni
        };
        using PreLoginBoundaryServer server = new();
        using SqlConnection connection = CreateConnection(server);

        // Act
        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => connection.OpenAsync());

        // Assert
        Assert.Contains("Error state: 18", error.Message);
        Assert.False(await server.ClientSentDataAfterPreLogin);
    }
    #endif

    /// <summary>
    /// With native SNI, a response packet followed by extra buffered data is rejected before the
    /// client starts TLS, for both packet processing implementations.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [PlatformSpecific(TestPlatforms.Windows)]
    public void Open_NativeSniBufferedDataAfterPreLoginResponse_RejectsBeforeTls(
        bool useCompatibilityProcessSni)
    {
        // Arrange
        using LocalAppContextSwitchesHelper switches = new()
        {
            #if NET
            UseManagedNetworking = false,
            #endif
            UseCompatibilityProcessSni = useCompatibilityProcessSni
        };
        using PreLoginBoundaryServer server = new();
        using SqlConnection connection = CreateConnection(server);

        // Act
        InvalidOperationException error = Assert.Throws<InvalidOperationException>(connection.Open);

        // Assert
        Assert.Contains("Error state: 18", error.Message);
        Assert.False(server.ClientSentDataAfterPreLogin.GetAwaiter().GetResult());
    }

    /// <summary>
    /// With native SNI, an async response packet followed by extra buffered data is rejected
    /// before the client starts TLS, for both packet processing implementations.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [PlatformSpecific(TestPlatforms.Windows)]
    public async Task OpenAsync_NativeSniBufferedDataAfterPreLoginResponse_RejectsBeforeTls(
        bool useCompatibilityProcessSni)
    {
        // Arrange
        using LocalAppContextSwitchesHelper switches = new()
        {
            #if NET
            UseManagedNetworking = false,
            #endif
            UseCompatibilityProcessSni = useCompatibilityProcessSni
        };
        using PreLoginBoundaryServer server = new();
        using SqlConnection connection = CreateConnection(server);

        // Act
        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => connection.OpenAsync());

        // Assert
        Assert.Contains("Error state: 18", error.Message);
        Assert.False(await server.ClientSentDataAfterPreLogin);
    }

    private static SqlConnection CreateConnection(PreLoginBoundaryServer server)
    {
        SqlConnectionStringBuilder builder = new()
        {
            DataSource = $"127.0.0.1,{server.Port}",
            Encrypt = SqlConnectionEncryptOption.Mandatory,
            TrustServerCertificate = true,
            ConnectRetryCount = 0,
            ConnectTimeout = 3,
            Pooling = false
        };
        return new SqlConnection(builder.ConnectionString);
    }

    private sealed class PreLoginBoundaryServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);

        public PreLoginBoundaryServer()
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            ClientSentDataAfterPreLogin = Task.Run(Respond);
        }

        public int Port { get; }

        public Task<bool> ClientSentDataAfterPreLogin { get; }

        public void Dispose() => _listener.Stop();

        private bool Respond()
        {
            using TcpClient client = _listener.AcceptTcpClient();
            using NetworkStream stream = client.GetStream();
            byte[] requestHeader = ReadExactly(stream, 8);
            int requestLength = (requestHeader[2] << 8) | requestHeader[3];
            ReadExactly(stream, requestLength - requestHeader.Length);

            byte[] preLoginPayload =
            {
                0x00, 0x00, 0x0B, 0x00, 0x06,
                0x01, 0x00, 0x11, 0x00, 0x01,
                0xFF,
                0x10, 0x00, 0x00, 0x00, 0x00, 0x00,
                0x01
            };
            byte[] response = new byte[8 + preLoginPayload.Length + 9];
            response[0] = 0x12;
            response[1] = 0x01;
            response[2] = (byte)((8 + preLoginPayload.Length) >> 8);
            response[3] = (byte)(8 + preLoginPayload.Length);
            Buffer.BlockCopy(preLoginPayload, 0, response, 8, preLoginPayload.Length);

            int extraPacketOffset = 8 + preLoginPayload.Length;
            response[extraPacketOffset] = 0x04;
            response[extraPacketOffset + 1] = 0x01;
            response[extraPacketOffset + 3] = 0x09;
            response[extraPacketOffset + 6] = 0x01;
            response[extraPacketOffset + 8] = 0xFD;
            stream.Write(response, 0, response.Length);

            byte[] clientData = new byte[1];
            return stream.Read(clientData, 0, clientData.Length) != 0;
        }

        private static byte[] ReadExactly(Stream stream, int length)
        {
            byte[] buffer = new byte[length];
            int offset = 0;
            while (offset < buffer.Length)
            {
                int bytesRead = stream.Read(buffer, offset, buffer.Length - offset);
                if (bytesRead == 0)
                {
                    throw new EndOfStreamException(
                        "Client closed before sending the full pre-login request.");
                }

                offset += bytesRead;
            }

            return buffer;
        }
    }
}
