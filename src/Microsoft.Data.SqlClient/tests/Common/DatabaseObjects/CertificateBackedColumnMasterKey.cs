// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using Microsoft.Data.SqlClient.Tests.Common.Fixtures;

namespace Microsoft.Data.SqlClient.TestCommon.DatabaseObjects;

/// <summary>
/// A column master key backed by a certificate. Created at the start of its scope and dropped when disposed.
/// </summary>
public sealed class CertificateBackedColumnMasterKey : ColumnMasterKey
{
    /// <summary>
    /// Initializes a new instance of the CertificateBackedColumnMasterKey class using the specified
    /// SQL connection, name and a certificate.
    /// </summary>
    /// <remarks>
    /// <para>
    /// If a column master key with the specified name already exists, it will be dropped automatically
    /// before creation.
    /// </para>
    /// <para>
    /// This column master key will be backed by the <see cref="SqlColumnEncryptionCertificateStoreProvider"/>
    /// class.
    /// </para>
    /// </remarks>
    /// <param name="connection">The SQL connection used to interact with the database.</param>
    /// <param name="namePrefix">The column master key name.</param>
    /// <param name="cspCertificate">The certificate to wrap. Must contain a private key.</param>
    /// <param name="allowEnclaveComputations"><c>true</c> to enable enclave computations.</param>
    public CertificateBackedColumnMasterKey(
        SqlConnection connection,
        string namePrefix,
        CspCertificateFixture cspCertificate,
        bool allowEnclaveComputations)
        : base(
            connection,
            namePrefix,
            GenerateCreationParameters(cspCertificate.CspCertificatePath, allowEnclaveComputations))
    {
    }

    /// <summary>
    /// Initializes a new instance of the ColumnMasterKey class using the specified SQL connection,
    /// name and a certificate.
    /// </summary>
    /// <remarks>
    /// <para>
    /// If a column master key with the specified name already exists, it will be dropped automatically
    /// before creation.
    /// </para>
    /// <para>
    /// This column master key will be backed by the <see cref="SqlColumnEncryptionCertificateStoreProvider"/>
    /// class.
    /// </para>
    /// </remarks>
    /// <param name="connection">The SQL connection used to interact with the database.</param>
    /// <param name="namePrefix">The column master key name.</param>
    /// <param name="cmkCertificate">The certificate to wrap. Must contain a private key.</param>
    /// <param name="allowEnclaveComputations"><c>true</c> to enable enclave computations.</param>
    public CertificateBackedColumnMasterKey(
        SqlConnection connection,
        string namePrefix,
        ColumnMasterKeyCertificateFixture cmkCertificate,
        bool allowEnclaveComputations)
        : base(
            connection,
            namePrefix,
            GenerateCreationParameters(
                cmkCertificate.ColumnMasterKeyCertificatePath ?? throw new InvalidOperationException("Certificate has not been created."),
                allowEnclaveComputations))
    {
    }

    private static CreationParameters GenerateCreationParameters(string certificatePath, bool allowEnclaveComputations) =>
        new(provider: new SqlColumnEncryptionCertificateStoreProvider(),
            providerName: SqlColumnEncryptionCertificateStoreProvider.ProviderName,
            certificatePath,
            allowEnclaveComputations);
}
