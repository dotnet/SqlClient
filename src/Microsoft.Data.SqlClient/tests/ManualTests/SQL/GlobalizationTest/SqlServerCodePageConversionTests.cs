// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Data;
using System.IO;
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

        private const string DbcsLeadNulPlpQuery =
            "SELECT CONVERT(varchar(max), 0x8100) COLLATE Chinese_PRC_CI_AS";

        /// <summary>
        /// Verifies that sequential GetChars honors the destination slice and retains the NUL.
        /// </summary>
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup))]
        public void GetChars_DbcsLeadNulInOneCharSlices_PreservesBothChars()
        {
            // Arrange
            using LocalAppContextSwitchesHelper switches = new();
            switches.UseSqlServerCodePageConversion = true;
            using SqlConnection connection = CreateUnpooledConnection();
            connection.Open();
            using SqlCommand command = new(DbcsLeadNulPlpQuery, connection);
            using SqlDataReader reader = command.ExecuteReader(CommandBehavior.SequentialAccess);
            Assert.True(reader.Read());
            char[] chars = { 'x', 'x', 'x' };

            // Act: capture the buffer immediately after the first read to detect over-writes.
            long first = reader.GetChars(0, 0, chars, 1, 1);
            string afterFirst = new(chars);

            // Read the buffered NUL after the PLP terminator and then check EOF.
            long second = reader.GetChars(0, 1, chars, 2, 1);
            long end = reader.GetChars(0, 2, chars, 0, 1);

            // Assert
            Assert.Equal(1L, first);
            Assert.Equal("x?x", afterFirst);
            Assert.Equal(1L, second);
            Assert.Equal("x?\0", new string(chars));
            Assert.Equal(0L, end);
        }

        /// <summary>
        /// Verifies that skipping past buffered characters at EOF leaves the next column intact.
        /// </summary>
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup))]
        public void GetChars_SkipPastBufferedNulAtEnd_LeavesNextColumnIntact()
        {
            // Arrange
            using LocalAppContextSwitchesHelper switches = new();
            switches.UseSqlServerCodePageConversion = true;
            using SqlConnection connection = CreateUnpooledConnection();
            connection.Open();
            using SqlCommand command = new(DbcsLeadNulPlpQuery + ", 42", connection);
            using SqlDataReader reader = command.ExecuteReader(CommandBehavior.SequentialAccess);
            Assert.True(reader.Read());
            char[] chars = new char[1];

            // Act: leave one decoded character buffered, then skip past the column's end.
            long first = reader.GetChars(0, 0, chars, 0, 1);
            long pastEnd = reader.GetChars(0, 3, chars, 0, 1);
            int nextColumn = reader.GetInt32(1);

            // Assert
            Assert.Equal(1L, first);
            Assert.Equal('?', chars[0]);
            Assert.Equal(0L, pastEnd);
            Assert.Equal(42, nextColumn);
        }

        /// <summary>
        /// Verifies that sequential UTF-8 reads preserve payload near a TDS packet boundary.
        /// </summary>
        [ConditionalFact(
            typeof(DataTestUtility),
            nameof(DataTestUtility.AreConnStringsSetup),
            nameof(DataTestUtility.IsUTF8Supported))]
        public void GetChars_Utf8PayloadNearPacketBoundary_PreservesText()
        {
            // Arrange
            using LocalAppContextSwitchesHelper switches = new();
            switches.UseSqlServerCodePageConversion = true;
            SqlConnectionStringBuilder builder = new(DataTestUtility.TCPConnectionString)
            {
                Pooling = false,
                PacketSize = 512
            };
            using SqlConnection connection = DataTestUtility.CreateConnection(builder.ConnectionString);
            connection.Open();
            using SqlCommand command = new(
                "SELECT CONVERT(varchar(max), (REPLICATE(N'a', @length) + N'\u00E9') " +
                "COLLATE Latin1_General_100_CI_AS_SC_UTF8)", connection);
            SqlParameter length = command.Parameters.Add("@length", SqlDbType.Int);
            char[] chars = new char[546];

            // Move the PLP terminator through the packet boundary in one-byte steps.
            for (int prefix = 480; prefix <= 544; prefix++)
            {
                length.Value = prefix;
                using SqlDataReader reader = command.ExecuteReader(CommandBehavior.SequentialAccess);
                Assert.True(reader.Read());

                // Act
                long count = reader.GetChars(0, 0, chars, 0, chars.Length);

                // Assert
                Assert.Equal(prefix + 1L, count);
                Assert.Equal(new string('a', prefix) + "\u00E9", new string(chars, 0, (int)count));
            }
        }

        /// <summary>
        /// Verifies that a one-character sequential read does not signal EOF on a DBCS pair.
        /// </summary>
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup))]
        public void GetTextReader_DbcsPairInOneCharReads_PreservesBothChars()
        {
            // Arrange
            using LocalAppContextSwitchesHelper switches = new();
            switches.UseSqlServerCodePageConversion = true;
            using SqlConnection connection = CreateUnpooledConnection();
            connection.Open();
            using SqlCommand command = new(
                "SELECT CONVERT(varchar(max), 0x82A061) COLLATE Japanese_CI_AS", connection);
            using SqlDataReader reader = command.ExecuteReader(CommandBehavior.SequentialAccess);
            Assert.True(reader.Read());
            using TextReader text = reader.GetTextReader(0);

            // Act
            int first = text.Read();
            int second = text.Read();
            int end = text.Read();

            // Assert
            Assert.Equal((int)'\u3042', first);
            Assert.Equal((int)'a', second);
            Assert.Equal(-1, end);
        }

        /// <summary>
        /// Verifies that async one-character reads preserve UTF-8 text across calls.
        /// </summary>
        [ConditionalFact(
            typeof(DataTestUtility),
            nameof(DataTestUtility.AreConnStringsSetup),
            nameof(DataTestUtility.IsUTF8Supported))]
        public async Task GetTextReader_Utf8PairInOneCharAsyncReads_PreservesBothChars()
        {
            // Arrange
            using LocalAppContextSwitchesHelper switches = new();
            switches.UseSqlServerCodePageConversion = true;
            using SqlConnection connection = CreateUnpooledConnection();
            await connection.OpenAsync();
            using SqlCommand command = new(
                "SELECT CONVERT(varchar(max), " +
                "N'\u00E9a' COLLATE Latin1_General_100_CI_AS_SC_UTF8)", connection);
            using SqlDataReader reader =
                await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess);
            Assert.True(await reader.ReadAsync());
            using TextReader text = reader.GetTextReader(0);
            char[] chars = new char[2];

            // Act
            int first = await text.ReadAsync(chars, 0, 1);
            int second = await text.ReadAsync(chars, 1, 1);
            int end = await text.ReadAsync(chars, 0, 1);

            // Assert
            Assert.Equal(1, first);
            Assert.Equal(1, second);
            Assert.Equal("\u00E9a", new string(chars));
            Assert.Equal(0, end);
        }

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

                using SqlConnection connection = DataTestUtility.CreateConnection();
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
            return DataTestUtility.CreateConnection(builder.ConnectionString);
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
