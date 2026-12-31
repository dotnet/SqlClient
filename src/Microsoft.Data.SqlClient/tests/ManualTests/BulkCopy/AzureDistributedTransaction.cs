// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Transactions;
using Microsoft.Data.SqlClient.ManualTesting.Tests;
using Microsoft.Data.SqlClient.TestCommon.DatabaseObjects;
using Xunit;

namespace Microsoft.Data.SqlClient.ManualTests.BulkCopy
{
    [Trait("Set", "2")]
    public class AzureDistributedTransaction
    {
        private static readonly string s_sqlBulkCopyCmd = "SELECT * FROM(VALUES ('Fuller', 33), ('Davon', 49)) AS q (FirstName, Age)";
        private static readonly int s_commandTimeout = 30;

        // Synapse: Promote Transaction not supported by Azure Synapse
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsNotAzureSynapse), nameof(DataTestUtility.IsAzureServer))]
        public void Test()
        {
            // Arrange
            // - Set up connection
            string connectionString = DataTestUtility.TCPConnectionString;
            using SqlConnection connection = new SqlConnection(connectionString);
            connection.Open();

            // - Set up test table
            const string tableColumns = "([name] NVARCHAR(40), [age] INT)";
            using Table testTable = new Table(connection, "bulkcopy_azuredistributedtxn", tableColumns);

            // Act
            using TransactionScope txScope = new TransactionScope();
            BulkCopy(connectionString, testTable.Name);
            txScope.Complete();
        }

        static void BulkCopy(string connectionString, string tableName)
        {
            using (SqlConnection connectionSrc = new SqlConnection(connectionString))
            using (SqlConnection connectionDst = new SqlConnection(connectionString))
            using (SqlCommand commandSrc = new SqlCommand(s_sqlBulkCopyCmd, connectionSrc))
            using (SqlCommand commandDst = connectionDst.CreateCommand())
            {
                connectionSrc.Open();
                connectionDst.Open();

                commandSrc.CommandTimeout = s_commandTimeout;
                using (SqlDataReader reader = commandSrc.ExecuteReader())
                {
                    using (SqlBulkCopy sqlBulkCopy = new SqlBulkCopy(connectionDst))
                    {
                        sqlBulkCopy.DestinationTableName = tableName;
                        sqlBulkCopy.WriteToServer(reader);
                    }
                    reader.Close();
                }
            }
        }
    }
}
