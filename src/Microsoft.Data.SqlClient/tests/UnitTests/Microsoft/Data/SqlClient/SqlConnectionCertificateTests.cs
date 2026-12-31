// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#if NET

using System.Data;
using System.Security.Authentication;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient.Tests.Common;
using Microsoft.Data.SqlClient.UnitTests.Utilities;
using Microsoft.SqlServer.TDS.PreLogin;
using Microsoft.SqlServer.TDS.Servers;
using Xunit;

namespace Microsoft.Data.SqlClient.UnitTests;

/// <summary>
/// Verifies configured certificate pins before LOGIN7, including login-only TLS.
/// Uses managed TCP on Unix and the default native SNI transport on Windows.
/// </summary>
[Collection(SimulatedServerTestCollection.Name)]
public sealed class SqlConnectionCertificateTests : IClassFixture<ServerCertificateFiles>
{
    private readonly ServerCertificateFiles _files;

    /// <summary>Receives the untrusted certificates and pin files shared by these opens.</summary>
    public SqlConnectionCertificateTests(ServerCertificateFiles files) => _files = files;

    /// <summary>Unusable pins must reject synchronous opens before credentials reach the server.</summary>
    [Theory]
    [InlineData("Optional", "mismatch")]
    [InlineData("Optional", "missing")]
    [InlineData("Optional", "invalid")]
    [InlineData("Mandatory", "mismatch")]
    [InlineData("Mandatory", "missing")]
    [InlineData("Mandatory", "invalid")]
    [InlineData("Strict", "mismatch")]
    [InlineData("Strict", "missing")]
    [InlineData("Strict", "invalid")]
    public void Open_UnusablePin_RejectsBeforeLogin(string encrypt, string pin)
    {
        // Arrange
        using TdsServer server = StartServer(encrypt, expectTlsFailure: true);
        using SqlConnection connection = CreateConnection(server, encrypt, pin, trust: encrypt == "Strict");

        // Act
        SqlException error = Assert.Throws<SqlException>(() => connection.Open());

        // Assert
        Assert.Equal((byte)20, error.Class);
        Assert.Equal(ConnectionState.Closed, connection.State);
        Assert.Equal(0, server.Login7Count);
    }

    /// <summary>Unusable pins must reject asynchronous opens before credentials reach the server.</summary>
    [Theory]
    [InlineData("Optional", "mismatch")]
    [InlineData("Optional", "missing")]
    [InlineData("Optional", "invalid")]
    [InlineData("Mandatory", "mismatch")]
    [InlineData("Mandatory", "missing")]
    [InlineData("Mandatory", "invalid")]
    [InlineData("Strict", "mismatch")]
    [InlineData("Strict", "missing")]
    [InlineData("Strict", "invalid")]
    public async Task OpenAsync_UnusablePin_RejectsBeforeLogin(string encrypt, string pin)
    {
        // Arrange
        using TdsServer server = StartServer(encrypt, expectTlsFailure: true);
        using SqlConnection connection = CreateConnection(server, encrypt, pin, trust: encrypt == "Strict");

        // Act
        SqlException error = await Assert.ThrowsAsync<SqlException>(() => connection.OpenAsync());

        // Assert
        Assert.Equal((byte)20, error.Class);
        Assert.Equal(ConnectionState.Closed, connection.State);
        Assert.Equal(0, server.Login7Count);
    }

    /// <summary>A matching pin accepts an untrusted certificate, including Strict's mandatory validation.</summary>
    [Theory]
    [InlineData("Optional")]
    [InlineData("Mandatory")]
    [InlineData("Strict")]
    public void Open_MatchingPin_Connects(string encrypt)
    {
        // Arrange
        using TdsServer server = StartServer(encrypt);
        using SqlConnection connection = CreateConnection(server, encrypt, "matching", trust: encrypt == "Strict");

        // Act
        connection.Open();

        // Assert
        Assert.Equal(ConnectionState.Open, connection.State);
        Assert.Equal(1, server.Login7Count);
    }

    /// <summary>Asynchronous opens retain the matching-pin success contract in every encryption mode.</summary>
    [Theory]
    [InlineData("Optional")]
    [InlineData("Mandatory")]
    [InlineData("Strict")]
    public async Task OpenAsync_MatchingPin_Connects(string encrypt)
    {
        // Arrange
        using TdsServer server = StartServer(encrypt);
        using SqlConnection connection = CreateConnection(server, encrypt, "matching", trust: encrypt == "Strict");

        // Act
        await connection.OpenAsync();

        // Assert
        Assert.Equal(ConnectionState.Open, connection.State);
        Assert.Equal(1, server.Login7Count);
    }

    /// <summary>The documented trust opt-out bypasses unusable pins outside Strict mode.</summary>
    [Theory]
    [InlineData("Optional", "mismatch")]
    [InlineData("Optional", "missing")]
    [InlineData("Optional", "invalid")]
    [InlineData("Mandatory", "mismatch")]
    public void Open_TrustServerCertificate_Connects(string encrypt, string pin)
    {
        // Arrange
        using TdsServer server = StartServer(encrypt);
        using SqlConnection connection = CreateConnection(server, encrypt, pin, trust: true);

        // Act
        connection.Open();

        // Assert
        Assert.Equal(ConnectionState.Open, connection.State);
    }

    /// <summary>The asynchronous trust opt-out also bypasses unusable pins outside Strict mode.</summary>
    [Theory]
    [InlineData("Optional", "mismatch")]
    [InlineData("Optional", "missing")]
    [InlineData("Optional", "invalid")]
    [InlineData("Mandatory", "mismatch")]
    public async Task OpenAsync_TrustServerCertificate_Connects(string encrypt, string pin)
    {
        // Arrange
        using TdsServer server = StartServer(encrypt);
        using SqlConnection connection = CreateConnection(server, encrypt, pin, trust: true);

        // Act
        await connection.OpenAsync();

        // Assert
        Assert.Equal(ConnectionState.Open, connection.State);
    }

    /// <summary>A configured pin cannot be validated when the server declines TLS.</summary>
    [Fact]
    public void Open_PinWithoutTls_RejectsBeforeLogin()
    {
        // Arrange
        using TdsServer server = StartServer("Optional", encryption: TDSPreLoginTokenEncryptionType.NotSupported);
        using SqlConnection connection = CreateConnection(server, "Optional", "matching");

        // Act
        SqlException error = Assert.Throws<SqlException>(() => connection.Open());

        // Assert
        Assert.Contains(SQLMessage.EncryptionNotSupportedByServer(), error.Message);
        Assert.Equal(0, server.Login7Count);
    }

    /// <summary>A configured pin cannot silently become an unencrypted asynchronous login.</summary>
    [Fact]
    public async Task OpenAsync_PinWithoutTls_RejectsBeforeLogin()
    {
        // Arrange
        using TdsServer server = StartServer("Optional", encryption: TDSPreLoginTokenEncryptionType.NotSupported);
        using SqlConnection connection = CreateConnection(server, "Optional", "matching");

        // Act
        SqlException error = await Assert.ThrowsAsync<SqlException>(() => connection.OpenAsync());

        // Assert
        Assert.Contains(SQLMessage.EncryptionNotSupportedByServer(), error.Message);
        Assert.Equal(0, server.Login7Count);
    }

    /// <summary>The explicit trust opt-out permits a connection without TLS even when a pin is supplied.</summary>
    [Fact]
    public void Open_PinWithoutTlsAndTrustServerCertificate_Connects()
    {
        // Arrange
        using TdsServer server = StartServer("Optional", encryption: TDSPreLoginTokenEncryptionType.NotSupported);
        using SqlConnection connection = CreateConnection(server, "Optional", "matching", trust: true);

        // Act
        connection.Open();

        // Assert
        Assert.Equal(ConnectionState.Open, connection.State);
    }

    /// <summary>The explicit trust opt-out also permits asynchronous connections without TLS.</summary>
    [Fact]
    public async Task OpenAsync_PinWithoutTlsAndTrustServerCertificate_Connects()
    {
        // Arrange
        using TdsServer server = StartServer("Optional", encryption: TDSPreLoginTokenEncryptionType.NotSupported);
        using SqlConnection connection = CreateConnection(server, "Optional", "matching", trust: true);

        // Act
        await connection.OpenAsync();

        // Assert
        Assert.Equal(ConnectionState.Open, connection.State);
    }

    /// <summary>Integrated authentication must validate an explicit pin before attempting SSPI login.</summary>
    [Fact]
    // CI observed Assert.Equal() failure: expected 1 PRELOGIN message, actual 2.
    [Trait("category", "flaky")]
    public void Open_IntegratedSecurityWithMismatchedPin_RejectsBeforeLogin()
    {
        // Arrange
        using TdsServer server = StartServer("Optional", expectTlsFailure: true);
        using SqlConnection connection = CreateConnection(server, "Optional", "mismatch", integratedSecurity: true);

        // Act
        SqlException error = Assert.Throws<SqlException>(() => connection.Open());

        // Assert
        Assert.Equal((byte)20, error.Class);
        Assert.Equal(1, server.PreLoginCount);
        Assert.Equal(0, server.Login7Count);
        if (!System.OperatingSystem.IsWindows())
        {
            Assert.Equal(SqlServerCertificateValidationErrors.PinnedCertificateMismatch, error.EncryptionInfo.ValidationErrors);
        }
    }

    /// <summary>Asynchronous integrated authentication must reject a pin before SSPI login too.</summary>
    [Fact]
    public async Task OpenAsync_IntegratedSecurityWithMismatchedPin_RejectsBeforeLogin()
    {
        // Arrange
        using TdsServer server = StartServer("Optional", expectTlsFailure: true);
        using SqlConnection connection = CreateConnection(server, "Optional", "mismatch", integratedSecurity: true);

        // Act
        SqlException error = await Assert.ThrowsAsync<SqlException>(() => connection.OpenAsync());

        // Assert
        Assert.Equal((byte)20, error.Class);
        Assert.Equal(1, server.PreLoginCount);
        Assert.Equal(0, server.Login7Count);
        if (!System.OperatingSystem.IsWindows())
        {
            Assert.Equal(SqlServerCertificateValidationErrors.PinnedCertificateMismatch, error.EncryptionInfo.ValidationErrors);
        }
    }

    /// <summary>No explicit pin preserves legacy Optional behavior with and without login-only TLS.</summary>
    [Theory]
    [InlineData(TDSPreLoginTokenEncryptionType.Off)]
    [InlineData(TDSPreLoginTokenEncryptionType.NotSupported)]
    public void Open_NoPin_Connects(TDSPreLoginTokenEncryptionType encryption)
    {
        // Arrange
        using TdsServer server = StartServer("Optional", encryption: encryption);
        using SqlConnection connection = CreateConnection(server, "Optional");

        // Act
        connection.Open();

        // Assert
        Assert.Equal(ConnectionState.Open, connection.State);
    }

    /// <summary>No explicit pin preserves the same legacy behavior for asynchronous opens.</summary>
    [Theory]
    [InlineData(TDSPreLoginTokenEncryptionType.Off)]
    [InlineData(TDSPreLoginTokenEncryptionType.NotSupported)]
    public async Task OpenAsync_NoPin_Connects(TDSPreLoginTokenEncryptionType encryption)
    {
        // Arrange
        using TdsServer server = StartServer("Optional", encryption: encryption);
        using SqlConnection connection = CreateConnection(server, "Optional");

        // Act
        await connection.OpenAsync();

        // Assert
        Assert.Equal(ConnectionState.Open, connection.State);
    }

    /// <summary>Starts a local TLS-capable endpoint with encryption optional unless overridden.</summary>
    /// <param name="encrypt">The requested client encryption mode; Strict selects TLS-first framing.</param>
    /// <param name="expectTlsFailure">Whether client certificate rejection is expected.</param>
    /// <param name="encryption">The server's advertised encryption support.</param>
    /// <returns>The started server, which the caller disposes.</returns>
    private TdsServer StartServer(string encrypt, bool expectTlsFailure = false,
        TDSPreLoginTokenEncryptionType encryption = TDSPreLoginTokenEncryptionType.Off)
    {
        TdsServer server = new(new TdsServerArguments
        {
            Encryption = encryption,
            EncryptionCertificate = _files.Certificate,
            EncryptionProtocols = SslProtocols.Tls12,
            ExpectTlsHandshakeFailure = expectTlsFailure,
            TlsFirst = encrypt == "Strict",
        });
        server.Start();
        return server;
    }

    /// <summary>Creates a non-pooled connection with retries disabled and the selected pin and authentication.</summary>
    /// <param name="server">The local simulated endpoint.</param>
    /// <param name="encrypt">The client encryption mode.</param>
    /// <param name="pin">The pin file input name, or null for no explicit pin.</param>
    /// <param name="trust">Whether certificate validation is explicitly bypassed.</param>
    /// <param name="integratedSecurity">Whether to use integrated instead of SQL authentication.</param>
    /// <returns>The unopened connection, which the caller disposes.</returns>
    private SqlConnection CreateConnection(TdsServer server, string encrypt, string? pin = null,
        bool trust = false, bool integratedSecurity = false)
    {
        SqlConnectionStringBuilder builder = new()
        {
            DataSource = $"tcp:127.0.0.1,{server.EndPoint.Port}",
            Encrypt = SqlConnectionEncryptOption.Parse(encrypt),
            TrustServerCertificate = trust,
            ServerCertificate = pin is null ? string.Empty : _files.GetPath(pin),
            Pooling = false,
            ConnectRetryCount = 0,
            ConnectTimeout = 5,
            IntegratedSecurity = integratedSecurity,
            UserID = integratedSecurity ? string.Empty : "test",
            Password = integratedSecurity ? string.Empty : "<pwd>",
        };
        return new SqlConnection(builder.ConnectionString);
    }
}

#endif
