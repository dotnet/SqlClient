// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#if NET

using System;
using System.Data;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient.Tests.Common;
using Xunit;

namespace Microsoft.Data.SqlClient.UnitTests.SimulatedServerTests;

/// <summary>
/// Verifies that public connection opening rejects buffered plaintext before sending TLS data.
/// </summary>
[Collection(SimulatedServerTestCollection.Name)]
public sealed class PreLoginTlsBoundaryTests
{
    /// <summary>
    /// Both open APIs reject trailing plaintext before either packet processor enables TLS.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Open_TrailingPlaintext_ThrowsBeforeTlsOutput(
        bool useAsync, bool useCompatibilityProcessSni)
    {
        (Exception? error, int firstOutputByte) = await OpenWithPreLoginResponse(
            useAsync, useCompatibilityProcessSni, trailingPlaintext: true);

        InvalidOperationException parsingError = Assert.IsType<InvalidOperationException>(error);
        Assert.Contains("Error state: 18", parsingError.Message);
        Assert.Equal(-1, firstOutputByte);
    }

    /// <summary>
    /// A clean PRELOGIN boundary reaches TLS output, proving the server can observe an upgrade.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Open_CleanPreLoginBoundary_SendsTlsOutput(
        bool useAsync, bool useCompatibilityProcessSni)
    {
        (Exception? error, int firstOutputByte) = await OpenWithPreLoginResponse(
            useAsync, useCompatibilityProcessSni, trailingPlaintext: false);

        // The server closes instead of completing TLS after observing its first output byte.
        Assert.IsType<SqlException>(error);
        Assert.Equal(0x12, firstOutputByte);
    }

    private static async Task<(Exception? Error, int FirstOutputByte)> OpenWithPreLoginResponse(
        bool useAsync, bool useCompatibilityProcessSni, bool trailingPlaintext)
    {
        using LocalAppContextSwitchesHelper switches = new()
        {
            UseCompatibilityProcessSni = useCompatibilityProcessSni
        };
        // Test projects do not always define _WINDOWS, even when the driver targets Windows.
        FieldInfo? managedNetworking = typeof(LocalAppContextSwitches).GetField(
            "s_useManagedNetworking", BindingFlags.Static | BindingFlags.NonPublic);
        object? originalNetworking = managedNetworking?.GetValue(null);
        try
        {
            managedNetworking?.SetValue(null, Enum.Parse(managedNetworking.FieldType, "True"));
            Assert.True(LocalAppContextSwitches.UseManagedNetworking);

            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(10));
            using TcpListener listener = new(IPAddress.Loopback, 0);
            listener.Start();
            Task<int> server = RespondToPreLogin(listener, trailingPlaintext, timeout.Token);
            SqlConnectionStringBuilder builder = new()
            {
                DataSource = $"tcp:127.0.0.1,{((IPEndPoint)listener.LocalEndpoint).Port}",
                Encrypt = SqlConnectionEncryptOption.Mandatory,
                TrustServerCertificate = true,
                Pooling = false,
                ConnectRetryCount = 0,
                ConnectTimeout = 5
            };
            using SqlConnection connection = new(builder.ConnectionString);
            Exception? error = useAsync
                ? await Record.ExceptionAsync(() => connection.OpenAsync(timeout.Token))
                : Record.Exception(connection.Open);
            int firstOutputByte = await server;

            Assert.Equal(ConnectionState.Closed, connection.State);
            return (error, firstOutputByte);
        }
        finally
        {
            managedNetworking?.SetValue(null, originalNetworking);
        }
    }

    private static async Task<int> RespondToPreLogin(
        TcpListener listener, bool trailingPlaintext, CancellationToken cancellationToken)
    {
        using TcpClient peer = await listener.AcceptTcpClientAsync(cancellationToken);
        using NetworkStream stream = peer.GetStream();
        byte[] header = new byte[8];
        await stream.ReadExactlyAsync(header, cancellationToken);
        Assert.Equal(0x12, header[0]);
        int payloadLength = (header[2] << 8 | header[3]) - header.Length;
        Assert.InRange(payloadLength, 1, ushort.MaxValue - header.Length);
        await stream.ReadExactlyAsync(new byte[payloadLength], cancellationToken);

        byte[] preLogin =
        {
            0x04, 0x01, 0x00, 0x1A, 0x00, 0x00, 0x01, 0x00,
            0x00, 0x00, 0x0B, 0x00, 0x06,
            0x01, 0x00, 0x11, 0x00, 0x01,
            0xFF,
            0x10, 0x00, 0x00, 0x00, 0x00, 0x00,
            0x01
        };
        byte[] trailingPacket = { 0x04, 0x01, 0x00, 0x09, 0x00, 0x00, 0x01, 0x00, 0xFD };
        byte[] response =
            new byte[preLogin.Length + (trailingPlaintext ? trailingPacket.Length : 0)];
        preLogin.CopyTo(response, 0);
        if (trailingPlaintext)
        {
            trailingPacket.CopyTo(response, preLogin.Length);
        }

        // Supplement the deterministic buffer tests with a single-write loopback exchange.
        await stream.WriteAsync(response, cancellationToken);
        byte[] nextByte = new byte[1];
        return await stream.ReadAsync(nextByte, cancellationToken) == 0 ? -1 : nextByte[0];
    }
}

#endif
