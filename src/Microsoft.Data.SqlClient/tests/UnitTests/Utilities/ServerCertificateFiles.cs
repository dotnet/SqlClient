// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

#if NET

using System;
using System.IO;
using System.Security.Cryptography.X509Certificates;

namespace Microsoft.Data.SqlClient.UnitTests.Utilities;

/// <summary>
/// Provides untrusted TLS certificates and pin files without changing trust stores.
/// </summary>
public sealed class ServerCertificateFiles : IDisposable
{
    private readonly string _directory = Path.GetFullPath($"server-certificate-{Guid.NewGuid():N}");

    /// <summary>Creates matching, mismatching and malformed pin files beneath the working directory.</summary>
    public ServerCertificateFiles()
    {
        Directory.CreateDirectory(_directory);
        Certificate = TestServerCertificate.Create();
        using X509Certificate2 other = TestServerCertificate.Create();
        File.WriteAllBytes(GetPath("matching"), Certificate.Export(X509ContentType.Cert));
        File.WriteAllBytes(GetPath("mismatch"), other.Export(X509ContentType.Cert));
        File.WriteAllText(GetPath("invalid"), "Not a certificate");
    }

    /// <summary>Gets the certificate presented by the simulated server.</summary>
    public X509Certificate2 Certificate { get; }

    /// <summary>Returns a pin path; the missing-file input intentionally has no file.</summary>
    /// <param name="pin">The pin input name.</param>
    /// <returns>A path beneath the fixture's directory.</returns>
    public string GetPath(string pin) => Path.Combine(_directory, pin + ".cer");

    /// <summary>Removes the public pin files and disposes the private server certificate.</summary>
    public void Dispose()
    {
        Certificate.Dispose();
        Directory.Delete(_directory, recursive: true);
    }
}

#endif
