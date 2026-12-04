// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Data;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient.Server;
using Microsoft.Data.SqlClient.Tests.Common;
using Microsoft.Data.SqlClient.Tests.Common.Fixtures.DatabaseObjects;
using Xunit;

namespace Microsoft.Data.SqlClient.ManualTesting.Tests
{
    /// <summary>
    /// Validates opt-in best-fit encoding for varchar parameters.
    /// </summary>
    [Trait("Set", "3")]
    public sealed class SqlServerCodePageConversionTests
    {
        private const string Cp1252Column =
            "(Value varchar(20) COLLATE SQL_Latin1_General_CP1_CI_AS NOT NULL)";

        // U+2012 (figure dash) has a best fit of '-' in SQL Server but not in .NET.
        private const string FigureDash = "a\u2012b";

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
        /// Verifies varchar table-valued parameters use the same best fit as scalar parameters.
        /// </summary>
        [ConditionalFact(
            typeof(SqlServerCodePageConversionTests), nameof(CanTestCp1252TableValuedParameters))]
        public void ExecuteScalar_Cp1252TableValuedParameter_SendsBestFit()
        {
            // Arrange
            using LocalAppContextSwitchesHelper switches = new();
            switches.UseSqlServerCodePageConversion = true;
            using SqlConnection connection = CreateUnpooledConnection();
            connection.Open();
            using UserDefinedType type = new(connection, "CodePageBestFit", "TABLE " + Cp1252Column);
            SqlDataRecord record = new(new SqlMetaData("Value", SqlDbType.VarChar, 20));
            record.SetString(0, FigureDash);
            using SqlCommand command = new(
                "SELECT CONVERT(varbinary(20), Value) FROM @rows", connection);
            SqlParameter rows = command.Parameters.Add("@rows", SqlDbType.Structured);
            rows.TypeName = type.Name;
            rows.Value = new[] { record };

            // Act
            object result = command.ExecuteScalar();

            // Assert
            Assert.Equal(new byte[] { 0x61, 0x2D, 0x62 }, Assert.IsType<byte[]>(result));
        }

        /// <summary>
        /// Verifies a CP932 best fit above the varchar byte limit is sent as varchar(max).
        /// </summary>
        [ConditionalFact(typeof(SqlServerCodePageConversionTests), nameof(IsDatabaseCodePage932))]
        public void ExecuteScalar_Cp932ParameterExceedsByteLimit_PreservesBestFit()
        {
            // Arrange
            using LocalAppContextSwitchesHelper switches = new();
            switches.UseSqlServerCodePageConversion = true;
            using SqlConnection connection = CreateUnpooledConnection();
            connection.Open();
            using SqlCommand command = CreateCp932BoundaryCommand(connection);

            // Act
            object result = command.ExecuteScalar();

            // Assert
            AssertCp932BoundaryValue(result);
        }

        /// <summary>
        /// Verifies the async RPC writes the full CP932 varchar(max) payload.
        /// </summary>
        [ConditionalFact(typeof(SqlServerCodePageConversionTests), nameof(IsDatabaseCodePage932))]
        public async Task ExecuteScalarAsync_Cp932ParameterExceedsByteLimit_PreservesBestFit()
        {
            // Arrange
            using LocalAppContextSwitchesHelper switches = new();
            switches.UseSqlServerCodePageConversion = true;
            using SqlConnection connection = CreateUnpooledConnection();
            await connection.OpenAsync();
            using SqlCommand command = CreateCp932BoundaryCommand(connection);

            // Act
            object result = await command.ExecuteScalarAsync();

            // Assert
            AssertCp932BoundaryValue(result);
        }

        /// <summary>
        /// Verifies a prepared varchar declaration widens when only the encoded value grows.
        /// </summary>
        [ConditionalFact(typeof(SqlServerCodePageConversionTests), nameof(IsDatabaseCodePage932))]
        public void ExecuteScalar_PreparedCp932ParameterCrossesByteLimit_PreservesBestFit()
        {
            // Arrange
            using LocalAppContextSwitchesHelper switches = new();
            switches.UseSqlServerCodePageConversion = true;
            using SqlConnection connection = CreateUnpooledConnection();
            connection.Open();
            using SqlCommand command = CreateCp932BoundaryCommand(connection);

            // Prepare with a value that fits, then replace only the value.
            SqlParameter parameter = command.Parameters[0];
            object expandedValue = parameter.Value;
            parameter.Value = new string('a', 8000);
            command.Prepare();
            object initialResult = command.ExecuteScalar();
            parameter.Value = expandedValue;

            // Act
            object result = command.ExecuteScalar();

            // Assert
            Assert.Equal(8000, Assert.IsType<byte[]>(initialResult).Length);
            AssertCp932BoundaryValue(result);
        }

        /// <summary>
        /// Verifies async execution also widens a reused prepared varchar declaration.
        /// </summary>
        [ConditionalFact(typeof(SqlServerCodePageConversionTests), nameof(IsDatabaseCodePage932))]
        public async Task ExecuteScalarAsync_PreparedCp932ParameterCrossesByteLimit_PreservesBestFit()
        {
            // Arrange
            using LocalAppContextSwitchesHelper switches = new();
            switches.UseSqlServerCodePageConversion = true;
            using SqlConnection connection = CreateUnpooledConnection();
            await connection.OpenAsync();
            using SqlCommand command = CreateCp932BoundaryCommand(connection);

            // Prepare with a value that fits, then replace only the value.
            SqlParameter parameter = command.Parameters[0];
            object expandedValue = parameter.Value;
            parameter.Value = new string('a', 8000);
            command.Prepare();
            object initialResult = await command.ExecuteScalarAsync();
            parameter.Value = expandedValue;

            // Act
            object result = await command.ExecuteScalarAsync();

            // Assert
            Assert.Equal(8000, Assert.IsType<byte[]>(initialResult).Length);
            AssertCp932BoundaryValue(result);
        }

        /// <summary>Gets whether varchar parameters are encoded in CP932.</summary>
        public static bool IsDatabaseCodePage932 =>
            DataTestUtility.AreConnStringsSetup() && IsDatabaseCodePage(932);

        /// <summary>
        /// Gets whether the database default collation uses code page 1252. Varchar parameters
        /// are encoded with the database default code page.
        /// </summary>
        public static bool IsDatabaseCodePage1252 =>
            DataTestUtility.AreConnStringsSetup() && IsDatabaseCodePage(1252);

        /// <summary>Gets whether the test database supports CP1252 table-valued parameters.</summary>
        public static bool CanTestCp1252TableValuedParameters =>
            DataTestUtility.IsNotAzureSynapse() && IsDatabaseCodePage1252;

        /// <summary>Checks the default code page on the configured TCP test database.</summary>
        /// <param name="expectedCodePage">The required code page.</param>
        /// <returns>Whether the database default collation uses that code page.</returns>
        internal static bool IsDatabaseCodePage(int expectedCodePage)
        {
            using SqlConnection connection = DataTestUtility.CreateConnection();
            connection.Open();
            using SqlCommand command = new(
                "SELECT CONVERT(int, COLLATIONPROPERTY(CONVERT(sysname, " +
                "DATABASEPROPERTYEX(DB_NAME(), 'Collation')), 'CodePage'))",
                connection);
            return command.ExecuteScalar() is int codePage && codePage == expectedCodePage;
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

        /// <summary>Creates a command that returns the 8,001 encoded bytes unchanged.</summary>
        /// <param name="connection">The open CP932 connection.</param>
        /// <returns>The command with a varchar parameter at the character limit.</returns>
        private static SqlCommand CreateCp932BoundaryCommand(SqlConnection connection)
        {
            SqlCommand command = new("SELECT CONVERT(varbinary(max), @value)", connection);
            command.Parameters.Add("@value", SqlDbType.VarChar, 8000).Value =
                new string('a', 7999) + "\u3099";
            return command;
        }

        /// <summary>Checks that the last two bytes contain the intact CP932 best fit.</summary>
        /// <param name="result">The binary result from SQL Server.</param>
        private static void AssertCp932BoundaryValue(object result)
        {
            byte[] bytes = Assert.IsType<byte[]>(result);
            Assert.Equal(8001, bytes.Length);
            Assert.Equal(0x81, bytes[7999]);
            Assert.Equal(0x4A, bytes[8000]);
        }
    }
}
