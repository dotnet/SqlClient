// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Collections.Generic;
using System.Data;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient.Server;
using Microsoft.Data.SqlClient.Tests.Common.Fixtures.DatabaseObjects;
using Xunit;

namespace Microsoft.Data.SqlClient.ManualTesting.Tests
{
    /// <summary>
    /// Tests that an empty <see cref="IEnumerable{SqlDataRecord}"/> table-valued parameter value is
    /// sent as an empty table, the same as a null value, instead of throwing.
    /// </summary>
    [Trait("Set", "3")]
    public sealed class TvpEmptyEnumerableTests
    {
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsNotAzureSynapse))]
        public void ExecuteScalar_EmptyIteratorStoredProcedure_SendsEmptyTable()
        {
            // Arrange
            using SqlConnection connection = DataTestUtility.CreateConnection();
            connection.Open();
            using UserDefinedType tableType = new(connection, "EmptyTvp", "TABLE (c1 INT)");
            using StoredProcedure procedure = new(connection, "EmptyTvp_Proc",
                $"(@tvp {tableType.Name} READONLY, @offset INT) AS SELECT COUNT(*) + @offset FROM @tvp");

            using SqlCommand command = new(procedure.Name, connection) { CommandType = CommandType.StoredProcedure };
            SqlParameter tvp = command.Parameters.Add("@tvp", SqlDbType.Structured);
            tvp.TypeName = tableType.Name;
            tvp.Value = EmptyIterator();
            command.Parameters.Add("@offset", SqlDbType.Int).Value = 1000;

            // Act
            object result = command.ExecuteScalar();

            // Assert
            Assert.Equal(1000, result);
        }

        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsNotAzureSynapse))]
        public async Task ExecuteScalarAsync_EmptyIteratorStoredProcedure_SendsEmptyTable()
        {
            // Arrange
            using SqlConnection connection = DataTestUtility.CreateConnection();
            await connection.OpenAsync();
            using UserDefinedType tableType = new(connection, "EmptyTvp", "TABLE (c1 INT)");
            using StoredProcedure procedure = new(connection, "EmptyTvp_Proc",
                $"(@tvp {tableType.Name} READONLY, @offset INT) AS SELECT COUNT(*) + @offset FROM @tvp");

            using SqlCommand command = new(procedure.Name, connection) { CommandType = CommandType.StoredProcedure };
            SqlParameter tvp = command.Parameters.Add("@tvp", SqlDbType.Structured);
            tvp.TypeName = tableType.Name;
            tvp.Value = EmptyIterator();
            command.Parameters.Add("@offset", SqlDbType.Int).Value = 1000;

            // Act
            object result = await command.ExecuteScalarAsync();

            // Assert
            Assert.Equal(1000, result);
        }

        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsNotAzureSynapse))]
        public void ExecuteScalar_EmptyListText_SendsEmptyTable()
        {
            // Arrange
            using SqlConnection connection = DataTestUtility.CreateConnection();
            connection.Open();
            using UserDefinedType tableType = new(connection, "EmptyTvp", "TABLE (c1 INT)");

            using SqlCommand command = new("SELECT COUNT(*) + @offset FROM @tvp", connection);
            SqlParameter tvp = command.Parameters.Add("@tvp", SqlDbType.Structured);
            tvp.TypeName = tableType.Name;
            tvp.Value = new List<SqlDataRecord>();
            command.Parameters.Add("@offset", SqlDbType.Int).Value = 1000;

            // Act
            object result = command.ExecuteScalar();

            // Assert
            Assert.Equal(1000, result);
        }

        // An iterator is not a collection, so the driver can only find out that it is empty by
        // enumerating it.
        private static IEnumerable<SqlDataRecord> EmptyIterator()
        {
            yield break;
        }
    }
}
