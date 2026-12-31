// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.using System;

using Microsoft.Data.SqlClient.AlwaysEncrypted.AzureKeyVaultProvider;
using Microsoft.Data.SqlClient.TestCommon.DatabaseObjects;

namespace Microsoft.Data.SqlClient.ManualTests.AlwaysEncrypted.DatabaseObjects;

// NOTE: This class exists in the ManualTests rather than the TestCommon database objects namespace
//    because this introduces dependencies on the AKV provider project to TestCommon. Which for now
//    I don't think we want.
public class AkvColumnMasterKey : ColumnMasterKey
{
    public AkvColumnMasterKey(
        SqlConnection connection,
        string namePrefix,
        SqlColumnEncryptionAzureKeyVaultProvider provider,
        string akvUrl,
        bool allowEnclaveComputations)
        : base(connection, namePrefix, GenerateCreationParameters(provider, akvUrl, allowEnclaveComputations))
    {
    }

    private static CreationParameters GenerateCreationParameters(
        SqlColumnEncryptionAzureKeyVaultProvider provider,
        string akvUrl,
        bool allowEnclaveComputations)
    {
        return new CreationParameters(
            provider,
            providerName: SqlColumnEncryptionAzureKeyVaultProvider.ProviderName,
            keyPath: akvUrl,
            allowEnclaveComputations);
    }
}
