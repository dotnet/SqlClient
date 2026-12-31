// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Data.Common;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient.ManualTesting.Tests;
using Microsoft.Data.SqlClient.TestCommon;
using Microsoft.Data.SqlClient.TestCommon.DatabaseObjects;
using Xunit;

namespace Microsoft.Data.SqlClient.ManualTests.BulkCopy
{
    [Trait("Set", "2")]
    public class OrderHintAsync
    {
        private static readonly string initialQueryTemplate = "create table {0} (CustomerID nvarchar(50), CompanyName nvarchar(50), ContactName nvarchar(50)); CREATE CLUSTERED INDEX IX_Test_Table_Customer_ID ON {0} (CustomerID DESC)";
        private static readonly string initialQueryTemplate2 = "create table {0} (LastName nvarchar(50), FirstName nvarchar(50))";
        private static readonly string sourceQueryTemplate = "SELECT CustomerID, CompanyName, ContactName FROM {0}";
        private static readonly string sourceQueryTemplate2 = "SELECT LastName, FirstName FROM {0}";
        private static readonly string getRowCountQueryTemplate = "SELECT COUNT(*) FROM {0}";
        // Synapse: Cannot create more than one clustered index on table '<table_name>'.
        // Drop the existing clustered index 'ClusteredIndex_fe3d8c967ac142468ec4f81ff1faaa50' before creating another.
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsNotAzureSynapse))]
        public void Test()
        {
            string srcConstr = DataTestUtility.TCPConnectionString;
            string dstTable = NameUtilities.GenerateShortName("SqlBulkCopyTest_OrderHintAsync", escape: false);
            string dstTable2 = NameUtilities.GenerateShortName("SqlBulkCopyTest_OrderHintAsync2", escape: false);
            Task t = TestAsync(srcConstr, dstTable, dstTable2);
            t.Wait();
            Assert.True(t.IsCompleted, "Task did not complete! Status: " + t.Status);
        }

        public static async Task TestAsync(string connStr, string dstTable, string dstTable2)
        {
            string initialQuery = string.Format(initialQueryTemplate, dstTable);
            string initialQuery2 = string.Format(initialQueryTemplate2, dstTable2);

            using (SqlConnection dstConn = new SqlConnection(connStr))
            using (SqlCommand dstCmd = dstConn.CreateCommand())
            {
                await dstConn.OpenAsync();
                using Table source = Helpers.CreateOrderHintSource(dstConn);
                string sourceQuery = string.Format(sourceQueryTemplate, source.Name);
                string getRowCountQuery = string.Format(getRowCountQueryTemplate, source.Name);
                using Table employees = Table.CreateNorthwindEmployees(dstConn);
                string sourceQuery2 = string.Format(sourceQueryTemplate2, employees.Name);
                string getRowCountQuery2 = string.Format(getRowCountQueryTemplate, employees.Name);

                Helpers.TryExecute(dstCmd, initialQuery);
                Helpers.TryExecute(dstCmd, initialQuery2);
                using (SqlConnection srcConn = new SqlConnection(connStr))
                using (SqlCommand srcCmd = new SqlCommand(getRowCountQuery, srcConn))
                {
                    await srcConn.OpenAsync();
                    try
                    {
                        int nRowsInSource = Convert.ToInt32(await srcCmd.ExecuteScalarAsync());
                        srcCmd.CommandText = getRowCountQuery2;
                        int nRowsInSource2 = Convert.ToInt32(await srcCmd.ExecuteScalarAsync());
                        srcCmd.CommandText = sourceQuery;
                        using (SqlBulkCopy bulkCopy = new SqlBulkCopy(dstConn))
                        {
                            bulkCopy.DestinationTableName = dstTable;

                            // no hints
                            using (DbDataReader reader = await srcCmd.ExecuteReaderAsync())
                            {
                                await bulkCopy.WriteToServerAsync(reader);
                            }

                            // hint for 1 of 3 columns
                            using (DbDataReader reader = await srcCmd.ExecuteReaderAsync())
                            {
                                bulkCopy.ColumnOrderHints.Add("CustomerID", SortOrder.Ascending);
                                await bulkCopy.WriteToServerAsync(reader);
                            }

                            // hints for all 3 columns
                            // order of hints is not the same as column order in table
                            using (DbDataReader reader = await srcCmd.ExecuteReaderAsync())
                            {
                                bulkCopy.ColumnOrderHints.Add("ContactName", SortOrder.Descending);
                                bulkCopy.ColumnOrderHints.Add("CompanyName", SortOrder.Ascending);
                                await bulkCopy.WriteToServerAsync(reader);
                            }

                            // add column mappings
                            using (DbDataReader reader = await srcCmd.ExecuteReaderAsync())
                            {
                                bulkCopy.ColumnMappings.Add(0, 1);
                                bulkCopy.ColumnMappings.Add(1, 2);
                                bulkCopy.ColumnMappings.Add(2, 0);
                                await bulkCopy.WriteToServerAsync(reader);
                            }
                        }

                        // add copy options
                        SqlBulkCopyOptions copyOptions = SqlBulkCopyOptions.AllowEncryptedValueModifications
                            | SqlBulkCopyOptions.FireTriggers
                            | SqlBulkCopyOptions.KeepNulls;
                        using (SqlBulkCopy bulkcopy = new SqlBulkCopy(dstConn, copyOptions, null))
                        {
                            bulkcopy.DestinationTableName = dstTable;
                            bulkcopy.ColumnOrderHints.Add("CustomerID", SortOrder.Ascending);
                            bulkcopy.ColumnOrderHints.Add("CompanyName", SortOrder.Ascending);
                            bulkcopy.ColumnOrderHints.Add("ContactName", SortOrder.Descending);
                            using (DbDataReader reader = await srcCmd.ExecuteReaderAsync())
                            {
                                await bulkcopy.WriteToServerAsync(reader);
                            }

                            const int nWriteToServerCalls = 5;
                            Helpers.VerifyResults(dstConn, dstTable, 3, nRowsInSource * nWriteToServerCalls);

                            // different tables
                            srcCmd.CommandText = sourceQuery2;
                            using (DbDataReader reader = await srcCmd.ExecuteReaderAsync())
                            {
                                bulkcopy.DestinationTableName = dstTable2;
                                bulkcopy.ColumnOrderHints.Clear();
                                bulkcopy.ColumnOrderHints.Add("LastName", SortOrder.Descending);
                                await bulkcopy.WriteToServerAsync(reader);
                                Helpers.VerifyResults(dstConn, dstTable2, 2, nRowsInSource2);
                            }
                        }
                    }
                    finally
                    {
                        DataTestUtility.DropTable(dstConn, dstTable);
                        DataTestUtility.DropTable(dstConn, dstTable2);
                    }
                }
            }
        }
    }
}
