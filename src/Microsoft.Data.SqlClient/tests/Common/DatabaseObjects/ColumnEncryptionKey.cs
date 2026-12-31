// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Data;
using System.Security.Cryptography;

namespace Microsoft.Data.SqlClient.TestCommon.DatabaseObjects;

/// <summary>
/// A column encryption key, created at the start of its scope and dropped when disposed.
/// </summary>
public sealed class ColumnEncryptionKey : DatabaseObject<ColumnMasterKey>
{
    private const int PlaintextKeyLength = 32;

    /// <summary>
    /// Initializes a new instance of the ColumnEncryptionKey class using the specified SQL connection,
    /// name and a column master key.
    /// </summary>
    /// <param name="connection">The SQL connection used to interact with the database.</param>
    /// <param name="namePrefix">The column encryption key name.</param>
    /// <param name="cmkOrigin">The column master key which backs this encryption key.</param>
    public ColumnEncryptionKey(SqlConnection connection, string namePrefix, ColumnMasterKey cmkOrigin)
        : base(
            connection,
            NameUtilities.GenerateLongName(namePrefix),
            CreateObject,
            DropObject,
            extendedState: cmkOrigin)
    {
    }

    /// <inheritdoc/>
    private static void CreateObject(ConstructionState baseState, ColumnMasterKey columnMasterKey)
    {
        string encryptedValue;
        using (RandomNumberGenerator rnd = RandomNumberGenerator.Create())
        {
            byte[] randomPlaintext = new byte[PlaintextKeyLength];

            rnd.GetBytes(randomPlaintext);
            byte[] encryptedPlaintext = columnMasterKey.Encrypt(randomPlaintext);

            #if NET
            encryptedValue = Convert.ToHexString(encryptedPlaintext);
            #else
            encryptedValue = BitConverter.ToString(encryptedPlaintext).Replace("-", "");
            #endif
        }

        using SqlCommand createCommand = baseState.Connection.CreateCommand();
        createCommand.CommandType = CommandType.Text;
        createCommand.CommandText =
            $"CREATE COLUMN ENCRYPTION KEY {baseState.EscapedName} " +
            $"WITH VALUES (" +
            $"  COLUMN_MASTER_KEY = {columnMasterKey.Name}," +
            $"  ALGORITHM = 'RSA_OAEP'," +
            $"  ENCRYPTED_VALUE = 0x{encryptedValue}" +
            $")";

        createCommand.ExecuteNonQuery();
    }

    private static void DropObject(ConstructionState baseState, ColumnMasterKey _)
    {
        using SqlCommand dropCommand = baseState.Connection.CreateCommand();
        dropCommand.CommandType = CommandType.Text;
        dropCommand.CommandText =
            $"IF EXISTS (" +
            $"  SELECT 1 " +
            $"  FROM sys.column_encryption_keys" +
            $"  WHERE name = @Name" +
            $") " +
            $"DROP COLUMN ENCRYPTION KEY {baseState.EscapedName}";
        dropCommand.Parameters.AddWithValue("@Name", baseState.UnescapedName);

        dropCommand.ExecuteNonQuery();
    }
}
