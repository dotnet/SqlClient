// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Data;
using Microsoft.Data.SqlClient.Tests.Common;

namespace Microsoft.Data.SqlClient.TestCommon.DatabaseObjects;

/// <summary>
/// A column master key, created at the start of its scope and dropped when disposed.
/// </summary>
public abstract class ColumnMasterKey : DatabaseObject<ColumnMasterKey.CreationParameters>
{
    private readonly string _keyPath;
    private readonly SqlColumnEncryptionKeyStoreProvider _provider;

    protected ColumnMasterKey(SqlConnection connection, string namePrefix, CreationParameters creationParameters)
        : base(
            connection,
            NameUtilities.GenerateLongName(namePrefix),
            CreateObject,
            DropObject,
            extendedState: creationParameters)
    {
        _keyPath = creationParameters.KeyPath;
        _provider = creationParameters.Provider;
    }

    public byte[] Encrypt(byte[] columnEncryptionKey) =>
        _provider.EncryptColumnEncryptionKey(_keyPath, "RSA_OAEP", columnEncryptionKey);

    public byte[] Decrypt(byte[] encryptedColumnEncryptionKey) =>
        _provider.DecryptColumnEncryptionKey(_keyPath, "RSA_OAEP", encryptedColumnEncryptionKey);

    private static void CreateObject(ConstructionState baseState, CreationParameters extendedState)
    {
        using SqlCommand createCommand = baseState.Connection.CreateCommand();
        createCommand.CommandType = CommandType.Text;
        createCommand.CommandText =
            $"CREATE COLUMN MASTER KEY {baseState.EscapedName} WITH (" +
            $"  KEY_STORE_PROVIDER_NAME = '{extendedState.ProviderName}', " +
            $"  KEY_PATH = '{extendedState.KeyPath}'";

        if (extendedState.AllowEnclaveComputations)
        {
            byte[] signature = extendedState.Provider.SignColumnMasterKeyMetadata(
                extendedState.KeyPath,
                extendedState.AllowEnclaveComputations);

            #if NET
            string signatureString = Convert.ToHexString(signature);
            #else
            string signatureString = BitConverter.ToString(signature).Replace("-", "");
            #endif

            createCommand.CommandText += $", ENCLAVE_COMPUTATIONS (SIGNATURE = 0x{signatureString})";
        }

        createCommand.CommandText += ")";

        createCommand.ExecuteNonQuery();
    }

    private static void DropObject(ConstructionState baseState, CreationParameters extendedState)
    {
        using SqlCommand dropCommand = baseState.Connection.CreateCommand();
        dropCommand.CommandType = CommandType.Text;
        dropCommand.CommandText =
            $"IF EXISTS (" +
            $"  SELECT 1" +
            $"  FROM sys.column_master_keys" +
            $"  WHERE name = @Name" +
            $")" +
            $"DROP COLUMN MASTER KEY {baseState.EscapedName}";
        dropCommand.Parameters.AddWithValue("@Name", baseState.UnescapedName);

        dropCommand.ExecuteNonQuery();
    }

    public sealed class CreationParameters
    {
        internal CreationParameters(
            SqlColumnEncryptionKeyStoreProvider provider,
            string providerName,
            string keyPath,
            bool allowEnclaveComputations)
        {
            AllowEnclaveComputations = allowEnclaveComputations;
            KeyPath = keyPath;
            Provider = provider;
            ProviderName = providerName;
        }

        public bool AllowEnclaveComputations { get; }

        public string KeyPath { get; }

        public SqlColumnEncryptionKeyStoreProvider Provider { get; }

        public string ProviderName { get; }
    }
}
