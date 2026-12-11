// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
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
        /// <summary>
        /// Ensures a stored procedure call accepts an iterator that yields no records. An iterator
        /// has no count, so the driver only learns that it is empty while writing the parameter.
        /// </summary>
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

        /// <summary>
        /// Ensures the asynchronous execution path sends an empty iterator as an empty table, the
        /// same as the synchronous path.
        /// </summary>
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

        /// <summary>
        /// Ensures a text command, which is sent through sp_executesql, accepts an empty list.
        /// </summary>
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

        /// <summary>
        /// Ensures a text command accepts an empty array, the value the driver itself uses for a
        /// default table-valued parameter.
        /// </summary>
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsNotAzureSynapse))]
        public void ExecuteScalar_EmptyArrayText_SendsEmptyTable()
        {
            // Arrange
            using SqlConnection connection = DataTestUtility.CreateConnection();
            connection.Open();
            using UserDefinedType tableType = new(connection, "EmptyTvp", "TABLE (c1 INT)");

            using SqlCommand command = new("SELECT COUNT(*) + @offset FROM @tvp", connection);
            SqlParameter tvp = command.Parameters.Add("@tvp", SqlDbType.Structured);
            tvp.TypeName = tableType.Name;
            tvp.Value = Array.Empty<SqlDataRecord>();
            command.Parameters.Add("@offset", SqlDbType.Int).Value = 1000;

            // Act
            object result = command.ExecuteScalar();

            // Assert
            Assert.Equal(1000, result);
        }

        /// <summary>
        /// Ensures empty and populated table-valued parameters can be mixed in one call: the
        /// parameters around an empty one still arrive with their own rows.
        /// </summary>
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsNotAzureSynapse))]
        public void ExecuteScalar_EmptyBetweenPopulatedParameters_SendsEachTable()
        {
            // Arrange
            using SqlConnection connection = DataTestUtility.CreateConnection();
            connection.Open();
            using UserDefinedType tableType = new(connection, "EmptyTvp", "TABLE (c1 INT)");

            // Each count lands in its own decimal digit, so the result shows which table had rows
            using SqlCommand command = new(
                "SELECT (SELECT COUNT(*) FROM @first) * 100 + (SELECT COUNT(*) FROM @second) * 10 + (SELECT COUNT(*) FROM @third)",
                connection);
            foreach ((string name, IEnumerable<SqlDataRecord> value) in new[]
            {
                ("@first", Records(2)),
                ("@second", EmptyIterator()),
                ("@third", Records(3))
            })
            {
                SqlParameter parameter = command.Parameters.Add(name, SqlDbType.Structured);
                parameter.TypeName = tableType.Name;
                parameter.Value = value;
            }

            // Act
            object result = command.ExecuteScalar();

            // Assert
            Assert.Equal(203, result);
        }

        /// <summary>
        /// Returns an iterator that yields no records. An iterator is not a collection, so the
        /// driver can only find out that it is empty by enumerating it.
        /// </summary>
        /// <returns>An empty sequence of records.</returns>
        private static IEnumerable<SqlDataRecord> EmptyIterator()
        {
            yield break;
        }

        /// <summary>Returns an iterator that yields single-column records.</summary>
        /// <param name="count">The number of records to yield.</param>
        /// <returns>A sequence of <paramref name="count"/> records.</returns>
        private static IEnumerable<SqlDataRecord> Records(int count)
        {
            for (int i = 0; i < count; i++)
            {
                SqlDataRecord record = new(new SqlMetaData("c1", SqlDbType.Int));
                record.SetInt32(0, i);
                yield return record;
            }
        }
    }
}
