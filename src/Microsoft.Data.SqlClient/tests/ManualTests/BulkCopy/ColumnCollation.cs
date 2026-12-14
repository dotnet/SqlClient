// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Data;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient.ManualTesting.Tests;
using Microsoft.Data.SqlClient.Tests.Common.Fixtures.DatabaseObjects;
using Xunit;

namespace Microsoft.Data.SqlClient.ManualTests.BulkCopy
{
    /// <summary>Verifies bulk copy uses each destination column's text encoding.</summary>
    [Trait("Set", "2")]
    public class ColumnCollation
    {
        /// <summary>
        /// Covers different locales sharing a code page, Unicode destinations, and
        /// streamed ANSI-to-Unicode conversion across packet boundaries.
        /// </summary>
        public static TheoryData<string, string, string, string, string, bool> CrossCollationInputs =>
            new()
            {
                {
                    "varchar(79)", "French_100_BIN", "varchar(79)",
                    "SQL_Latin1_General_CP1_CI_AS", "Caf\u00e9", false
                },
                {
                    "varchar(79)", "French_100_BIN", "varchar(79)",
                    "SQL_Latin1_General_CP1_CI_AS", "Caf\u00e9", true
                },
                {
                    "varchar(100)", "Cyrillic_General_CI_AS", "nvarchar(100)",
                    "Japanese_CI_AS", "\u0416\u0430", false
                },
                {
                    "varchar(100)", "Cyrillic_General_CI_AS", "nvarchar(100)",
                    "Japanese_CI_AS", "\u0416\u0430", true
                },
                {
                    "varchar(max)", "Japanese_CI_AS", "nvarchar(max)",
                    "SQL_Latin1_General_CP1_CI_AS", new string('\u65e5', 5000), false
                },
                {
                    "varchar(max)", "Japanese_CI_AS", "nvarchar(max)",
                    "SQL_Latin1_General_CP1_CI_AS", new string('\u65e5', 5000), true
                }
            };

        /// <summary>
        /// Copies decoded SQL reader text between collations without rejecting differing locales
        /// or sending the source code page's bytes as destination text.
        /// </summary>
        [ConditionalTheory(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup))]
        [MemberData(nameof(CrossCollationInputs))]
        public void WriteToServer_DifferentCollations_PreservesTextAndDestinationBytes(
            string sourceType, string sourceCollation, string destinationType,
            string destinationCollation, string value, bool enableStreaming)
        {
            // Arrange
            using SqlConnection source = DataTestUtility.CreateConnection();
            using SqlConnection destination = DataTestUtility.CreateConnection();
            source.Open();
            destination.Open();
            using Table sourceTable = new(source, "CollationSource",
                $"(Id int NOT NULL, Value {sourceType} COLLATE {sourceCollation} NULL)");
            using Table destinationTable = new(destination, "CollationDestination",
                $"(Id int NOT NULL, Value {destinationType} COLLATE {destinationCollation} NULL)");
            InsertSourceRows(source, sourceTable.Name, value);
            using SqlCommand select = new($"SELECT Id, Value FROM {sourceTable.Name}", source);
            using SqlDataReader reader = select.ExecuteReader(CommandBehavior.SequentialAccess);
            using SqlBulkCopy copy = new(destination)
            {
                DestinationTableName = destinationTable.Name,
                EnableStreaming = enableStreaming
            };
            copy.ColumnMappings.Add("Value", "Value");
            copy.ColumnMappings.Add("Id", "Id");

            // Act
            copy.WriteToServer(reader);

            // Assert
            using SqlCommand verify = CreateVerificationCommand(
                destination, destinationTable.Name, destinationType, destinationCollation, value);
            using SqlDataReader actual = verify.ExecuteReader();
            Assert.True(actual.Read());
            Assert.Equal(value, actual.GetString(0));
            Assert.Equal(actual.GetFieldValue<byte[]>(2), actual.GetFieldValue<byte[]>(1));
            Assert.True(actual.Read());
            Assert.True(actual.IsDBNull(0));
            Assert.False(actual.Read());
        }

        /// <summary>
        /// Preserves cross-collation text and nulls through asynchronous bulk copy, including
        /// sequential text streaming.
        /// </summary>
        [ConditionalTheory(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup))]
        [MemberData(nameof(CrossCollationInputs))]
        public async Task WriteToServerAsync_DifferentCollations_PreservesTextAndDestinationBytes(
            string sourceType, string sourceCollation, string destinationType,
            string destinationCollation, string value, bool enableStreaming)
        {
            // Arrange
            using SqlConnection source = DataTestUtility.CreateConnection();
            using SqlConnection destination = DataTestUtility.CreateConnection();
            await source.OpenAsync();
            await destination.OpenAsync();
            using Table sourceTable = new(source, "CollationSource",
                $"(Id int NOT NULL, Value {sourceType} COLLATE {sourceCollation} NULL)");
            using Table destinationTable = new(destination, "CollationDestination",
                $"(Id int NOT NULL, Value {destinationType} COLLATE {destinationCollation} NULL)");
            InsertSourceRows(source, sourceTable.Name, value);
            using SqlCommand select = new($"SELECT Id, Value FROM {sourceTable.Name}", source);
            using SqlDataReader reader = await select.ExecuteReaderAsync(
                CommandBehavior.SequentialAccess);
            using SqlBulkCopy copy = new(destination)
            {
                DestinationTableName = destinationTable.Name,
                EnableStreaming = enableStreaming
            };
            copy.ColumnMappings.Add("Value", "Value");
            copy.ColumnMappings.Add("Id", "Id");

            // Act
            await copy.WriteToServerAsync(reader);

            // Assert
            using SqlCommand verify = CreateVerificationCommand(
                destination, destinationTable.Name, destinationType, destinationCollation, value);
            using SqlDataReader actual = await verify.ExecuteReaderAsync();
            Assert.True(await actual.ReadAsync());
            Assert.Equal(value, actual.GetString(0));
            Assert.Equal(actual.GetFieldValue<byte[]>(2), actual.GetFieldValue<byte[]>(1));
            Assert.True(await actual.ReadAsync());
            Assert.True(actual.IsDBNull(0));
            Assert.False(await actual.ReadAsync());
        }

        /// <summary>Rejects Japanese text before a Western code page can replace it.</summary>
        [ConditionalTheory(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup))]
        [InlineData("varchar(20)")]
        [InlineData("nvarchar(20)")]
        public void WriteToServer_IncompatibleLocales_WritesNoRows(string sourceType)
        {
            // Arrange
            using SqlConnection source = DataTestUtility.CreateConnection();
            using SqlConnection destination = DataTestUtility.CreateConnection();
            source.Open();
            destination.Open();
            using Table target = new(destination, "CollationTarget",
                "(Value varchar(20) COLLATE SQL_Latin1_General_CP1_CI_AS)");
            using SqlCommand select = new(
                $"SELECT CAST(N'\u6771\u4eac' COLLATE Japanese_CI_AS AS {sourceType}) AS Value", source);
            using SqlDataReader reader = select.ExecuteReader();
            using SqlBulkCopy copy = new(destination) { DestinationTableName = target.Name };

            // Act
            Exception error = Record.Exception(() => copy.WriteToServer(reader));

            // Assert
            Assert.Contains("locale id", Assert.IsType<InvalidOperationException>(error).Message);
            using SqlCommand count = new($"SELECT COUNT(*) FROM {target.Name}", destination);
            Assert.Equal(0, count.ExecuteScalar());
        }

        /// <summary>Streaming must not bypass the locale check for a legacy destination.</summary>
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup))]
        public async Task WriteToServerAsync_IncompatibleLocales_WritesNoRows()
        {
            // Arrange
            using SqlConnection source = DataTestUtility.CreateConnection();
            using SqlConnection destination = DataTestUtility.CreateConnection();
            await source.OpenAsync();
            await destination.OpenAsync();
            using Table target = new(destination, "CollationTarget",
                "(Value varchar(max) COLLATE SQL_Latin1_General_CP1_CI_AS)");
            using SqlCommand select = new(
                "SELECT CAST(N'\u6771\u4eac' COLLATE Japanese_CI_AS AS varchar(max)) AS Value", source);
            using SqlDataReader reader = await select.ExecuteReaderAsync(CommandBehavior.SequentialAccess);
            using SqlBulkCopy copy = new(destination)
            {
                DestinationTableName = target.Name,
                EnableStreaming = true
            };

            // Act
            Exception error = await Record.ExceptionAsync(() => copy.WriteToServerAsync(reader));

            // Assert
            Assert.Contains("locale id", Assert.IsType<InvalidOperationException>(error).Message);
            using SqlCommand count = new($"SELECT COUNT(*) FROM {target.Name}", destination);
            Assert.Equal(0, await count.ExecuteScalarAsync());
        }

        /// <summary>Populates the source with a Unicode parameter and a null row.</summary>
        /// <param name="connection">The open source connection.</param>
        /// <param name="tableName">The source table's escaped name.</param>
        /// <param name="value">Text representable in the source column's code page.</param>
        private static void InsertSourceRows(
            SqlConnection connection, string tableName, string value)
        {
            using SqlCommand insert = new(
                $"INSERT INTO {tableName} VALUES (1, @value), (2, NULL)", connection);
            insert.Parameters.Add("@value", SqlDbType.NVarChar, -1).Value = value;
            insert.ExecuteNonQuery();
        }

        /// <summary>Compares stored bytes with SQL Server's destination-collation conversion.</summary>
        /// <param name="connection">The open destination connection.</param>
        /// <param name="tableName">The destination table's escaped name.</param>
        /// <param name="type">The destination SQL text type.</param>
        /// <param name="collation">The destination column's collation.</param>
        /// <param name="value">The expected text.</param>
        /// <returns>A command returning actual text, actual bytes, and server-converted bytes.</returns>
        private static SqlCommand CreateVerificationCommand(
            SqlConnection connection, string tableName, string type, string collation, string value)
        {
            SqlCommand command = new($@"
SELECT Value, CONVERT(varbinary(max), Value),
    CONVERT(varbinary(max), CONVERT({type}, @value COLLATE {collation}))
FROM {tableName} ORDER BY Id", connection);
            command.Parameters.Add("@value", SqlDbType.NVarChar, -1).Value = value;
            return command;
        }

        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsNotAzureServer))]
        public void Test()
        {
            string dstConstr = DataTestUtility.TCPConnectionString;
            using (SqlConnection dstConn = new SqlConnection(dstConstr))
            {
                dstConn.Open();

                using Table dstTable = new Table(dstConn, "SqlBulkCopyTest_ColumnCollation",
                    "(name_jp varchar(20) collate Japanese_CI_AS, name_ru varchar(20) collate Cyrillic_General_CI_AS)");

                string s_jp = "江戸糸あやつり人形";
                string s_ru = "проверка";

                DataTable table = new DataTable();
                table.Columns.Add("name_jp", typeof(string));
                table.Columns.Add("name_ru", typeof(string));
                DataRow row = table.NewRow();
                row["name_jp"] = s_jp;
                row["name_ru"] = s_ru;
                table.Rows.Add(row);

                using (SqlBulkCopy bcp = new SqlBulkCopy(dstConn))
                {
                    bcp.DestinationTableName = dstTable.Name;
                    bcp.WriteToServer(table);
                }

                using (SqlDataReader reader = (new SqlCommand("select * from  " + dstTable.Name, dstConn)).ExecuteReader())
                {
                    while (reader.Read())
                    {
                        DataTestUtility.AssertEqualsWithDescription(
                            0, string.CompareOrdinal(s_jp, reader["name_jp"] as string),
                            "Unexpected value: " + reader["name_jp"]);

                        DataTestUtility.AssertEqualsWithDescription(
                            0, string.CompareOrdinal(s_ru, reader["name_ru"] as string),
                            "Unexpected value: " + reader["name_ru"]);
                    }
                }
            }
        }
    }
}
