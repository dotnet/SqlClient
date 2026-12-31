// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using Microsoft.Data.SqlClient.TestCommon;
using Microsoft.Data.SqlClient.TestCommon.DatabaseObjects;
using Xunit;

namespace Microsoft.Data.SqlClient.ManualTesting.Tests
{
    [Trait("Set", "3")]
    public static class ParallelTransactionsTest
    {
        #region <<Basic Parallel Test>>
        // Synapse: The Employees fixture uses IMAGE and NTEXT, which dedicated SQL pools do not support.
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsNotAzureSynapse))]
        public static void BasicParallelTest_shouldThrowsUnsupported()
        {
            string connectionString = DataTestUtility.TCPConnectionString;
            string expectedErrorMessage = SystemDataResourceManager.Instance.ADP_ParallelTransactionsNotSupported(typeof(SqlConnection).Name);
            using SqlConnection connection = new(connectionString);
            connection.Open();
            using Table employees = Table.CreateNorthwindEmployees(connection);

            AssertUtilities.Throws<InvalidOperationException>(
                () => BasicParallelTest(connectionString, employees.Name),
                expectedErrorMessage);
        }

        private static void BasicParallelTest(string connectionString, string tempTableName)
        {
            using (var connection = new SqlConnection(connectionString))
            {
                connection.Open();
                SqlTransaction trans1 = connection.BeginTransaction();
                SqlTransaction trans2 = connection.BeginTransaction();
                SqlTransaction trans3 = connection.BeginTransaction();

                using SqlCommand com1 = new SqlCommand("select top 1 EmployeeID from " + tempTableName, connection);
                com1.Transaction = trans1;
                com1.ExecuteNonQuery();

                using SqlCommand com2 = new SqlCommand("select top 1 EmployeeID from " + tempTableName, connection);
                com2.Transaction = trans2;
                com2.ExecuteNonQuery();

                using SqlCommand com3 = new SqlCommand("select top 1 EmployeeID from " + tempTableName, connection);
                com3.Transaction = trans3;
                com3.ExecuteNonQuery();

                trans1.Rollback();
                trans2.Rollback();
                trans3.Rollback();
            }
        }

        #endregion

        #region <<MultipleExecutesInSameTransactionTest>>
        // Synapse: The Employees fixture uses IMAGE and NTEXT, which dedicated SQL pools do not support.
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsNotAzureSynapse))]
        public static void MultipleExecutesInSameTransactionTest_shouldThrowsUnsupported()
        {
            string connectionString = DataTestUtility.TCPConnectionString;
            string expectedErrorMessage = SystemDataResourceManager.Instance.ADP_ParallelTransactionsNotSupported(typeof(SqlConnection).Name);
            using SqlConnection connection = new(connectionString);
            connection.Open();
            using Table employees = Table.CreateNorthwindEmployees(connection);

            AssertUtilities.Throws<InvalidOperationException>(
                () => MultipleExecutesInSameTransactionTest(connectionString, employees.Name),
                expectedErrorMessage);
        }

        private static void MultipleExecutesInSameTransactionTest(string connectionString, string tempTableName)
        {
            using (var connection = new SqlConnection(connectionString))
            {
                connection.Open();
                SqlTransaction trans1 = connection.BeginTransaction();
                SqlTransaction trans2 = connection.BeginTransaction();
                SqlTransaction trans3 = connection.BeginTransaction();

                using SqlCommand com1 = new SqlCommand("select top 1 EmployeeID from " + tempTableName, connection);
                com1.Transaction = trans1;
                com1.ExecuteNonQuery();

                using SqlCommand com2 = new SqlCommand("select top 1 EmployeeID from " + tempTableName, connection);
                com2.Transaction = trans2;
                com2.ExecuteNonQuery();

                using SqlCommand com3 = new SqlCommand("select top 1 EmployeeID from " + tempTableName, connection);
                com3.Transaction = trans3;
                com3.ExecuteNonQuery();

                trans1.Rollback();
                trans2.Rollback();
                trans3.Rollback();

                using SqlCommand com4 = new SqlCommand("select top 1 EmployeeID from " + tempTableName, connection);
                com4.Transaction = trans1;
                using (SqlDataReader reader4 = com4.ExecuteReader())
                {
                    // Scoped deliberately: MARS is off here, so the reader must be closed before
                    // the rollback below, which would otherwise fail on a connection that still
                    // has an open reader.
                }

                trans1.Rollback();
            }
        }
        #endregion
    }
}
