// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using Microsoft.Data.SqlClient.Tests.Common.Fixtures;

namespace Microsoft.Data.SqlClient.TestCommon.DatabaseObjects;

/// <summary>
/// A column master key backed by a Cryptographic Service Provider. Created at the start of its
/// scope and dropped when disposed.
/// </summary>
public sealed class CspProviderBackedColumnMasterKey : ColumnMasterKey
{
    /// <summary>
    /// Initializes a new instance of the CspProviderBackedColumnMasterKey class using the specified
    /// SQL connection, name and a certificate containing a CSP-backed private key.
    /// </summary>
    /// <remarks>
    /// <para>
    /// If a column master key with the specified name already exists, it will be dropped automatically
    /// before creation.
    /// </para>
    /// <para>
    /// This column master key will be backed by the <see cref="SqlColumnEncryptionCspProvider"/> class.
    /// </para>
    /// </remarks>
    /// <param name="connection">The SQL connection used to interact with the database.</param>
    /// <param name="namePrefix">The column master key name.</param>
    /// <param name="cspProvider">The certificate to wrap. Must contain a CSP-backed private key.</param>
    /// <param name="allowEnclaveComputations"><c>true</c> to enable enclave computations.</param>
    public CspProviderBackedColumnMasterKey(
        SqlConnection connection,
        string namePrefix,
        CspCertificateFixture cspProvider,
        bool allowEnclaveComputations)
        : base(connection, namePrefix, GenerateCreationParameters(cspProvider, allowEnclaveComputations))
    {
    }

    private static CreationParameters GenerateCreationParameters(CspCertificateFixture cspProvider, bool allowEnclaveComputations) =>
        new(provider: new SqlColumnEncryptionCspProvider(),
            providerName: SqlColumnEncryptionCspProvider.ProviderName,
            cspProvider.CspKeyPath ?? throw new InvalidOperationException("Certificate lacks a CSP key."),
            allowEnclaveComputations);
}
