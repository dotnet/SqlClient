namespace SqlException_EncryptionInfo;

// SqlException.EncryptionInfo: Reads what the driver observed when opening a connection fails,
// with Open and with OpenAsync, including a server certificate validation failure.
//
// Highlights:
// - Forces certificate validation (TrustServerCertificate=false) so a failure can be reported
// - Reads the negotiated mode, protocol and cipher suite observed before the failure
// - Interprets SqlServerCertificateValidationErrors and the X509 chain status
// - Retrieves the presented leaf certificate for display and disposes it
//
// Requirements:
// - A Microsoft.Data.SqlClient build that includes SqlException.EncryptionInfo (targeted for
//   8.1.0-preview1; not available in earlier releases)
// - A connection string in the SQLCLIENT_SAMPLE_CONNECTION_STRING environment variable
//
// To produce a certificate validation failure, connect to a server whose certificate this
// machine does not trust (for example, a development instance with a self-signed certificate),
// or add HostNameInCertificate=<a name that the certificate does not contain> to the connection
// string. The sample sets TrustServerCertificate=false and, unless the string uses
// Encrypt=Strict, Encrypt=Mandatory so validation is enforced (Encrypt=Optional can negotiate
// login-only encryption, which does not validate the certificate without a pin or access token);
// it never installs a certificate, bypasses validation, or registers a callback.
// If the server's certificate validates, the open succeeds and the sample says so.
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
                "\"Server=<server>;Database=<db>;Integrated Security=true\".");
            return 2;
        }

        // Always validate the server certificate: a failure to report is the point of this
        // sample. Encrypt=Strict always validates and ignores TrustServerCertificate.
        SqlConnectionStringBuilder builder = new(connectionString)
        {
            TrustServerCertificate = false
        };
        if (builder.Encrypt != SqlConnectionEncryptOption.Strict)
        {
            builder.Encrypt = SqlConnectionEncryptOption.Mandatory;
        }

        Console.WriteLine("Open:");
        OpenAndReport(builder.ConnectionString);

        Console.WriteLine("OpenAsync:");
        await OpenAndReportAsync(builder.ConnectionString);
        return 0;
    }

    static void OpenAndReport(string connectionString)
    {
        try
        {
            using SqlConnection connection = new(connectionString);
            connection.Open();
            Console.WriteLine("  Open succeeded: there is no failure to report.");
        }
        catch (SqlException ex)
        {
            // Only an exception thrown while opening a connection carries encryption information.
            // The connection's own EncryptionInfo is empty because it never opened.
            WriteFailure(ex);
        }
    }

    static async Task OpenAndReportAsync(string connectionString)
    {
        try
        {
            using SqlConnection connection = new(connectionString);
            await connection.OpenAsync();
            Console.WriteLine("  OpenAsync succeeded: there is no failure to report.");
        }
        catch (SqlException ex)
        {
            WriteFailure(ex);
        }
    }

    static void WriteFailure(SqlException ex)
    {
        // SqlException.EncryptionInfo is never null. Its presence alone does not mean that the
        // failure was a certificate failure, and it is not added to the message.
        SqlConnectionEncryptionInfo info = ex.EncryptionInfo;
        Console.WriteLine($"  Open failed (error {ex.Number}): {ex.Message}");

        // Each value is the one observed before the failure, and is null if it was not known yet
        // or the network layer does not report it. A TLS failure can report the mode (selected
        // before the handshake) without a protocol or cipher suite.
        Console.WriteLine($"  Mode:     {info.NegotiatedEncryptionMode?.ToString() ?? "unavailable"}");
        Console.WriteLine($"  Protocol: {info.NegotiatedEncryptionProtocol?.ToString() ?? "unavailable"}");
        Console.WriteLine(info.NegotiatedCipherSuiteId is int cipherSuiteId
            ? $"  Cipher:   0x{cipherSuiteId:X4}"
            : "  Cipher:   unavailable");

        if (info.ValidationErrors is not { } errors)
        {
            // Validation did not run or its result was not captured, so this failure cannot be
            // classified as a certificate failure from the snapshot.
            Console.WriteLine("  No certificate validation result was captured.");
        }
        else if (errors == SqlServerCertificateValidationErrors.None)
        {
            Console.WriteLine("  Certificate validation ran and reported no error.");
        }
        else
        {
            // The errors are flags, and more than one can apply.
            if (errors.HasFlag(SqlServerCertificateValidationErrors.HostNameMismatch))
            {
                Console.WriteLine("  The certificate does not match the expected host name.");
            }

            if (errors.HasFlag(SqlServerCertificateValidationErrors.ChainError))
            {
                // ChainStatus supplies the chain detail, such as UntrustedRoot or NotTimeValid.
                Console.WriteLine($"  The certificate chain was rejected: {info.ChainStatus?.ToString() ?? "no chain status"}");
            }

            if (errors.HasFlag(SqlServerCertificateValidationErrors.PinnedCertificateMismatch))
            {
                Console.WriteLine("  The certificate does not match the one configured with ServerCertificate.");
            }

            if (errors.HasFlag(SqlServerCertificateValidationErrors.ServerCertificateMissing))
            {
                Console.WriteLine("  The server did not present a certificate.");
            }
        }

        // The caller owns the returned certificate and disposes it. It is the leaf only, never has
        // a private key, and is null when it was not captured (which does not mean that the server
        // presented none).
        using X509Certificate2 certificate = info.GetServerCertificate();
        if (certificate is null)
        {
            Console.WriteLine("  Server certificate: not captured");
            return;
        }

        // Show it to a person. Do not add it to a trust store, pass it to ServerCertificate, or
        // otherwise use it to bypass validation without verifying it out of band.
        Console.WriteLine($"  Server certificate subject: {certificate.Subject}");
        Console.WriteLine($"  Server certificate issuer:  {certificate.Issuer}");
        Console.WriteLine(
            "  Server certificate valid:   " +
            certificate.NotBefore.ToString("u", CultureInfo.InvariantCulture) + " to " +
            certificate.NotAfter.ToString("u", CultureInfo.InvariantCulture));
    }
}
// </Snippet1>
