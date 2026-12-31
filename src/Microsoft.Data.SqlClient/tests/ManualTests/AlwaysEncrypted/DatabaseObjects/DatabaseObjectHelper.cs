// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using Microsoft.Data.SqlClient.ManualTesting.Tests;
using Microsoft.Data.SqlClient.TestCommon.DatabaseObjects;

namespace Microsoft.Data.SqlClient.ManualTests.AlwaysEncrypted.DatabaseObjects;

public static class DatabaseObjectHelper
{
    private const string ColumnEncryptionAlgorithmName = @"AEAD_AES_256_CBC_HMAC_SHA_256";

    public static Table GetAkvTestTable(
        SqlConnection conn,
        string namePrefix,
        ColumnEncryptionKey cek1,
        ColumnEncryptionKey cek2)
    {
        string tableDefinition =
            $"(" +
            $"  {GetEncryptedColumn("CustomerId", "INT", cek1, "DETERMINISTIC")}," +
            $"  {GetEncryptedColumnCollated("FirstName", "NVARCHAR(50)", cek2, "DETERMINISTIC")}," +
            $"  {GetEncryptedColumnCollated("LastName", "NVARCHAR(50)", cek2, "DETERMINISTIC")}" +
            $")";
        return new Table(conn, namePrefix, tableDefinition);
    }

    public static Table GetApiTestTable(
        SqlConnection conn,
        string namePrefix,
        ColumnEncryptionKey cek1,
        ColumnEncryptionKey cek2,
        bool useDeterministicEncryption)
    {
        string encryptionType = GetEncryptionType(useDeterministicEncryption);
        string tableDefinition =
            $"(" +
            $"  {GetEncryptedColumn("CustomerId", "INT", cek1, encryptionType)}," +
            $"  {GetEncryptedColumnCollated("FirstName", "NVARCHAR(50)", cek2, encryptionType)}," +
            $"  {GetEncryptedColumnCollated("LastName", "NVARCHAR(50)", cek2, encryptionType)}" +
            $")";
        return new Table(conn, namePrefix, tableDefinition);
    }

    public static Table GetBulkCopyAeErrorMessageTestTable(SqlConnection conn, string namePrefix, ColumnEncryptionKey cek)
    {
        string encryptionType = GetEncryptionType(false);
        string tableDefinition =
            $"(" +
            $"  {GetEncryptedColumn("c1", "INT", cek, encryptionType)}" +
            $")";
        return new Table(conn, namePrefix, tableDefinition);
    }

    public static Table GetBulkCopyAeTestTable(SqlConnection conn, string namePrefix, ColumnEncryptionKey cek)
    {
        string encryptionType = GetEncryptionType(false);
        string tableDefinition =
            $"(" +
            $"  {GetEncryptedColumnCollated("c1", "VARCHAR(2000)", cek, encryptionType)}" +
            $")";
        return new Table(conn, namePrefix, tableDefinition);
    }

    public static Table GetBulkCopyTruncationTable(
        SqlConnection conn,
        string namePrefix,
        ColumnEncryptionKey cek,
        string col2Type,
        bool isEncrypted,
        bool isCollated)
    {
        string col2Definition = isEncrypted
            ? isCollated
                ? GetEncryptedColumnCollated("col2", col2Type, cek, "RANDOMIZED")
                : GetEncryptedColumn("col2", col2Type, cek, "RANDOMIZED")
            : isCollated
                ? $"{col2Type} COLLATE Latin1_General_BIN2"
                : col2Type;

        string tableDefinition =
            $"(" +
            $"  [c1] INT PRIMARY KEY," +
            $"  {col2Definition}" +
            $")";
        return new Table(conn, namePrefix, tableDefinition);
    }

    public static Table GetColumnDecryptErrorTestTable(
        SqlConnection conn,
        string namePrefix,
        ColumnEncryptionKey cek1,
        ColumnEncryptionKey cek2,
        bool useDeterministicEncryption)
    {
        string encryptionType = GetEncryptionType(useDeterministicEncryption);
        string tableDefinition =
            $"(" +
            $"  {GetEncryptedColumn("CustomerId", "INT", cek1, encryptionType)}," +
            $"  {GetEncryptedColumnCollated("FirstName", "NVARCHAR(50)", cek2, "DETERMINISTIC")}," +
            $"  {GetEncryptedColumnCollated("LastName", "NVARCHAR(50)", cek2, "DETERMINISTIC")}" +
            $")";
        return new Table(conn, namePrefix, tableDefinition);
    }

    public static Table GetDateOnlyTestTable(
        SqlConnection conn,
        string namePrefix,
        ColumnEncryptionKey cek1,
        ColumnEncryptionKey cek2,
        bool useDeterministicEncryption)
    {
        string encryptionType = GetEncryptionType(useDeterministicEncryption);
        string tableDefinition =
            $"(" +
            $"  {GetEncryptedColumn("CustomerId", "INT", cek1, encryptionType)}," +
            $"  {GetEncryptedColumnCollated("FirstName", "NVARCHAR(50)", cek2, "DETERMINISTIC")}," +
            $"  {GetEncryptedColumnCollated("LastName", "NVARCHAR(50)", cek2, "DETERMINISTIC")}," +
            $"  {GetEncryptedColumn("TimeOfDay", "TIME", cek1, "RANDOMIZED")}," + // @TODO: Does that mean this only works with enclave?
            $"  {GetEncryptedColumn("DateOfBirth", "DATE", cek1, "RANDOMIZED")}" +
            $")";
        return new Table(conn, namePrefix, tableDefinition);
    }

    public static Table GetSqlNullValuesTable(SqlConnection conn, string namePrefix, ColumnEncryptionKey cek)
    {
        string tableDefinition =
            $"(" +
            $"  {GetEncryptedColumn("c1", "INT", cek, "RANDOMIZED")}," + // @TODO: So this only works on enclave?
            $"  [c2] INT IDENTITY(1,1)" +
            $")";
        return new Table(conn, namePrefix, tableDefinition);
    }

    public static Table GetSqlParameterPropertiesTable(SqlConnection conn, string namePrefix)
    {
        const string tableDefinition =
            "(" +
            "  [firstColumn] NCHAR(100) NULL," +
            "  [secondColumn] DECIMAL(38, 4) NULL," +
            "  [thirdColumn] TIME(5) NULL" +
            ")";
        return new Table(conn, namePrefix, tableDefinition);
    }

    private static string GetEncryptedColumn(string name, string type, ColumnEncryptionKey cek, string encryptionType)
    {
        return $"[{name}] {type} ENCRYPTED WITH (" +
               $"  COLUMN_ENCRYPTION_KEY = {cek.Name}," +
               $"  ENCRYPTION_TYPE = {encryptionType}," +
               $"  ALGORITHM = '{ColumnEncryptionAlgorithmName}'" +
               $")";
    }

    private static string GetEncryptedColumnCollated(string name, string type, ColumnEncryptionKey cek, string encryptionType)
    {
        return $"[{name}] {type} COLLATE Latin1_General_BIN2" +
               $"  ENCRYPTED WITH (" +
               $"    COLUMN_ENCRYPTION_KEY = {cek.Name}," +
               $"    ENCRYPTION_TYPE = {encryptionType}," +
               $"    ALGORITHM = '{ColumnEncryptionAlgorithmName}'" +
               $"  )";
    }

    private static string GetEncryptionType(bool useDeterministicEncryption)
    {
        // GOTCHA: Even if useDeterministicEncryption is false, it'll still be deterministic if
        // we're not running test on enclave.
        return useDeterministicEncryption
            ? "DETERMINISTIC"
            : DataTestUtility.EnclaveEnabled
                ? "RANDOMIZED"
                : "DETERMINISTIC";
    }
}
