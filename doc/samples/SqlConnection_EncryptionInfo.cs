namespace SqlConnection_EncryptionInfo;

// SqlConnection.EncryptionInfo: Reads the encryption that a successfully opened connection
// negotiated, with Open and with OpenAsync.
//
// Highlights:
// - Reads the negotiated encryption mode, TLS protocol and cipher suite
// - Distinguishes "not available" (null) from "validation ran and reported no errors" (None)
// - Retrieves the server-presented leaf certificate and disposes it
// - Writes only selected fields; do not log or serialize the whole snapshot (it has no ToString
//   that lists the values, and structured logging can read its public properties)
//
// Requirements:
// - A Microsoft.Data.SqlClient build that includes SqlConnection.EncryptionInfo (targeted for
//   8.1.0-preview1; not available in earlier releases)
// - A connection string in the SQLCLIENT_SAMPLE_CONNECTION_STRING environment variable. The
//   sample uses it as given and does not set TrustServerCertificate: use a server whose
//   certificate this machine trusts, with Encrypt=Mandatory or Encrypt=Strict, to see validation
//   results. Do not use TrustServerCertificate=true outside development; unless Encrypt=Strict
//   (which ignores it), ValidationErrors and ChainStatus are then null because the driver did not
//   evaluate the certificate. They are also null for login-only encryption (Encrypt=Optional
//   against a server that does not require encryption) without a ServerCertificate pin or an
//   access token.
//
// Not every value is available in every configuration. See the "Availability" section of
// doc/connection-encryption-info.md.
// <Snippet1>
using System;
using System.Globalization;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;

class Program
{
    const string ConnectionStringVariable = "SQLCLIENT_SAMPLE_CONNECTION_STRING";

    internal static async Task<int> Main()
    {
        string connectionString = Environment.GetEnvironmentVariable(ConnectionStringVariable);
        if (string.IsNullOrEmpty(connectionString))
        {
            Console.WriteLine(
                $"Set {ConnectionStringVariable} to a connection string, for example " +
                "\"Server=<server>;Database=<db>;Integrated Security=true;Encrypt=Mandatory\".");
            return 2;
        }

        try
        {
            ReadAfterOpen(connectionString);
            await ReadAfterOpenAsync(connectionString);
            return 0;
        }
        catch (SqlException ex)
        {
            // A failed open carries the same information on the exception. See the
            // SqlException.EncryptionInfo sample.
            Console.WriteLine($"Open failed (error {ex.Number}): {ex.Message}");
            return 1;
        }
    }

    static void ReadAfterOpen(string connectionString)
    {
        using SqlConnection connection = new(connectionString);

        // The snapshot is empty before Open: every property is null.
        Console.WriteLine($"Before Open, mode is {connection.EncryptionInfo.NegotiatedEncryptionMode?.ToString() ?? "null"}.");

        connection.Open();

        // After a successful open, the snapshot describes the physical connection in use. With
        // pooling, that can be a physical connection that was opened earlier.
        Console.WriteLine("Open:");
        WriteEncryptionInfo(connection.EncryptionInfo);
    }

    static async Task ReadAfterOpenAsync(string connectionString)
    {
        using SqlConnection connection = new(connectionString);

        await connection.OpenAsync();

        // Closing or disposing the connection resets its EncryptionInfo to an empty snapshot,
        // but a snapshot that was already obtained never changes.
        Console.WriteLine("OpenAsync:");
        WriteEncryptionInfo(connection.EncryptionInfo);
    }

    // Writes selected fields. Do not log the whole snapshot or use it to make a security
    // decision: the driver's own validation is authoritative.
    static void WriteEncryptionInfo(SqlConnectionEncryptionInfo info)
    {
        // null means "not available". It is neither success nor failure.
        Console.WriteLine($"  Mode:     {info.NegotiatedEncryptionMode?.ToString() ?? "unavailable"}");
        Console.WriteLine($"  Protocol: {info.NegotiatedEncryptionProtocol?.ToString() ?? "unavailable"}");

        // The IANA cipher suite identifier is available on every target framework.
        Console.WriteLine(info.NegotiatedCipherSuiteId is int cipherSuiteId
            ? $"  Cipher:   0x{cipherSuiteId:X4}"
            : "  Cipher:   unavailable");
#if NET
        // On .NET, the same value is also available as a TlsCipherSuite.
        if (info.NegotiatedCipherSuite is { } cipherSuite)
        {
            Console.WriteLine($"  Cipher name: {cipherSuite}");
        }
#endif

        // ValidationErrors is null when the driver did not evaluate the certificate, for example
        // when TrustServerCertificate=true bypasses validation (Encrypt=Strict ignores it) or when
        // login-only encryption has no ServerCertificate pin or access token, or when the network
        // layer does not report the result, so null does not mean validation succeeded.
        // SqlServerCertificateValidationErrors.None means validation ran and found no error.
        Console.WriteLine(info.ValidationErrors is { } validationErrors
            ? $"  Certificate validation: {validationErrors}"
            : "  Certificate validation: not evaluated or not available");

        // ChainStatus is null when no chain was consulted, for example when the certificate is
        // pinned with ServerCertificate.
        Console.WriteLine(info.ChainStatus is { } chainStatus
            ? $"  Chain status: {chainStatus}"
            : "  Chain status: not available");

        // GetServerCertificate returns a new instance on every call, or null when no certificate
        // was captured. null does not mean that the server presented none. The caller owns the
        // instance and disposes it, even though it never has a private key.
        using X509Certificate2 certificate = info.GetServerCertificate();
        if (certificate is null)
        {
            Console.WriteLine("  Server certificate: not captured");
            return;
        }

        // Subject and issuer can reveal host names, so treat them as environment information.
        Console.WriteLine($"  Server certificate subject: {certificate.Subject}");
        Console.WriteLine($"  Server certificate issuer:  {certificate.Issuer}");
        Console.WriteLine(
            "  Server certificate valid:   " +
            certificate.NotBefore.ToString("u", CultureInfo.InvariantCulture) + " to " +
            certificate.NotAfter.ToString("u", CultureInfo.InvariantCulture));
    }
}
// </Snippet1>
