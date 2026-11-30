// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Data;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient.Tests.Common;
using Microsoft.Data.SqlClient.Tests.Common.Fixtures.DatabaseObjects;
using Xunit;

namespace Microsoft.Data.SqlClient.ManualTesting.Tests
{
    /// <summary>
    /// Validates that varchar values are converted as SQL Server converts them when the
    /// UseSqlServerCodePageConversion switch is on.
    /// </summary>
    [Trait("Set", "3")]
    public sealed class SqlServerCodePageConversionTests
    {
        private const string Cp1252Column =
            "(Value varchar(20) COLLATE SQL_Latin1_General_CP1_CI_AS NOT NULL)";

        // U+2012 (figure dash) has a best fit of '-' in SQL Server but not in .NET.
        private const string FigureDash = "a\u2012b";

        private const string RestrictedUtf8Query =
            "SELECT CONVERT(varchar(10), 0xE08080) COLLATE Latin1_General_100_CI_AS_SC_UTF8";

        private const string DbcsLeadNulQuery =
            "SELECT CONVERT(varchar(10), 0x8100) COLLATE Chinese_PRC_CI_AS";

        /// <summary>
        /// Verifies a CP1252 varchar parameter stores the SQL Server best fit on the sync path.
        /// </summary>
        [ConditionalFact(typeof(SqlServerCodePageConversionTests), nameof(IsDatabaseCodePage1252))]
        public void ExecuteNonQuery_Cp1252BestFitParameter_StoresSqlServerBestFit()
        {
            // Arrange
            using LocalAppContextSwitchesHelper switches = new();
            switches.UseSqlServerCodePageConversion = true;
            using SqlConnection connection = CreateUnpooledConnection();
            connection.Open();
            using Table table = new(connection, "CodePageBestFitSync", Cp1252Column);
            using SqlCommand insert = CreateInsert(connection, table.Name);

            // Act
            insert.ExecuteNonQuery();

            // Assert
            using SqlCommand select = new(
                $"SELECT CONVERT(varbinary(20), Value) FROM {table.Name}", connection);
            Assert.Equal(new byte[] { 0x61, 0x2D, 0x62 }, (byte[])select.ExecuteScalar());
        }

        /// <summary>
        /// Verifies a CP1252 varchar parameter stores the SQL Server best fit on the async path.
        /// </summary>
        [ConditionalFact(typeof(SqlServerCodePageConversionTests), nameof(IsDatabaseCodePage1252))]
        public async Task ExecuteNonQueryAsync_Cp1252BestFitParameter_StoresSqlServerBestFit()
        {
            // Arrange
            using LocalAppContextSwitchesHelper switches = new();
            switches.UseSqlServerCodePageConversion = true;
            using SqlConnection connection = CreateUnpooledConnection();
            await connection.OpenAsync();
            using Table table = new(connection, "CodePageBestFitAsync", Cp1252Column);
            using SqlCommand insert = CreateInsert(connection, table.Name);

            // Act
            await insert.ExecuteNonQueryAsync();

            // Assert
            using SqlCommand select = new(
                $"SELECT CONVERT(varbinary(20), Value) FROM {table.Name}", connection);
            Assert.Equal(
                new byte[] { 0x61, 0x2D, 0x62 }, (byte[])await select.ExecuteScalarAsync());
        }

        /// <summary>
        /// Verifies an invalid UTF-8 restricted pair decodes as SQL Server decodes it on the
        /// sync path.
        /// </summary>
        [ConditionalFact(
            typeof(DataTestUtility),
            nameof(DataTestUtility.AreConnStringsSetup),
            nameof(DataTestUtility.IsUTF8Supported))]
        public void ExecuteScalar_Utf8RestrictedPair_ReturnsSqlServerReplacement()
        {
            // Arrange
            using LocalAppContextSwitchesHelper switches = new();
            switches.UseSqlServerCodePageConversion = true;
            using SqlConnection connection = CreateUnpooledConnection();
            connection.Open();
            using SqlCommand select = new(RestrictedUtf8Query, connection);

            // Act
            string value = (string)select.ExecuteScalar();

            // Assert
            Assert.Equal("\uFFFD\uFFFD", value);
        }

        /// <summary>
        /// Verifies an invalid UTF-8 restricted pair decodes as SQL Server decodes it on the
        /// async path.
        /// </summary>
        [ConditionalFact(
            typeof(DataTestUtility),
            nameof(DataTestUtility.AreConnStringsSetup),
            nameof(DataTestUtility.IsUTF8Supported))]
        public async Task ExecuteScalarAsync_Utf8RestrictedPair_ReturnsSqlServerReplacement()
        {
            // Arrange
            using LocalAppContextSwitchesHelper switches = new();
            switches.UseSqlServerCodePageConversion = true;
            using SqlConnection connection = CreateUnpooledConnection();
            await connection.OpenAsync();
            using SqlCommand select = new(RestrictedUtf8Query, connection);

            // Act
            string value = (string)await select.ExecuteScalarAsync();

            // Assert
            Assert.Equal("\uFFFD\uFFFD", value);
        }

        /// <summary>
        /// Verifies a CP936 lead byte followed by 0x00 keeps the NUL on the sync path.
        /// </summary>
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup))]
        public void ExecuteScalar_DbcsLeadByteNul_KeepsNul()
        {
            // Arrange
            using LocalAppContextSwitchesHelper switches = new();
            switches.UseSqlServerCodePageConversion = true;
            using SqlConnection connection = CreateUnpooledConnection();
            connection.Open();
            using SqlCommand select = new(DbcsLeadNulQuery, connection);

            // Act
            string value = (string)select.ExecuteScalar();

            // Assert
            Assert.Equal("?\0", value);
        }

        /// <summary>
        /// Verifies a CP936 lead byte followed by 0x00 keeps the NUL on the async path.
        /// </summary>
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup))]
        public async Task ExecuteScalarAsync_DbcsLeadByteNul_KeepsNul()
        {
            // Arrange
            using LocalAppContextSwitchesHelper switches = new();
            switches.UseSqlServerCodePageConversion = true;
            using SqlConnection connection = CreateUnpooledConnection();
            await connection.OpenAsync();
            using SqlCommand select = new(DbcsLeadNulQuery, connection);

            // Act
            string value = (string)await select.ExecuteScalarAsync();

            // Assert
            Assert.Equal("?\0", value);
        }

        /// <summary>
        /// Gets whether the database default collation uses code page 1252. Varchar parameters
        /// are encoded with the database default code page.
        /// </summary>
        public static bool IsDatabaseCodePage1252
        {
            get
            {
                if (!DataTestUtility.AreConnStringsSetup())
                {
                    return false;
                }

                using SqlConnection connection = new(DataTestUtility.TCPConnectionString);
                connection.Open();
                using SqlCommand command = new(
                    "SELECT CONVERT(int, COLLATIONPROPERTY(CONVERT(sysname, " +
                    "DATABASEPROPERTYEX(DB_NAME(), 'Collation')), 'CodePage'))",
                    connection);
                return command.ExecuteScalar() is int codePage && codePage == 1252;
            }
        }

        // Encodings are resolved at login, so each test needs a fresh physical connection.
        private static SqlConnection CreateUnpooledConnection()
        {
            SqlConnectionStringBuilder builder = new(DataTestUtility.TCPConnectionString)
            {
                Pooling = false
            };
            return new SqlConnection(builder.ConnectionString);
        }

        private static SqlCommand CreateInsert(SqlConnection connection, string tableName)
        {
            SqlCommand insert = new($"INSERT INTO {tableName} (Value) VALUES (@value)", connection);
            insert.Parameters.Add(new SqlParameter("@value", SqlDbType.VarChar, 20)
            {
                Value = FigureDash
            });
            return insert;
        }
    }
}
