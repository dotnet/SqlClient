// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Data.Common;
using Microsoft.Data.SqlClient.ManualTesting.Tests;
using Microsoft.Data.SqlClient.TestCommon;
using Microsoft.Data.SqlClient.TestCommon.DatabaseObjects;
using Xunit;

namespace Microsoft.Data.SqlClient.ManualTests.BulkCopy
{
    [Trait("Set", "2")]
    public class OrderHintDuplicateColumn
    {
        private static readonly string initialQueryTemplate = "create table {0} (CustomerID nvarchar(50), CompanyName nvarchar(50), ContactName nvarchar(50))";
        private static readonly string sourceQueryTemplate = "SELECT CustomerID, CompanyName, ContactName FROM {0}";
        private static readonly string getRowCountQueryTemplate = "SELECT COUNT(*) FROM {0}";

        // Synapse: The order-hint source fixture uses an enforced primary key and a multi-row VALUES insert.
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsNotAzureSynapse))]
        public void Test()
        {
            string connStr = DataTestUtility.TCPConnectionString;
            string dstTable = NameUtilities.GenerateShortName("SqlBulkCopyTest_OrderHintDuplicateColumn", escape: false);
            string initialQuery = string.Format(initialQueryTemplate, dstTable);

            using (SqlConnection dstConn = new SqlConnection(connStr))
            using (SqlCommand dstCmd = dstConn.CreateCommand())
            {
                dstConn.Open();
                using Table source = Helpers.CreateOrderHintSource(dstConn);
                string sourceQuery = string.Format(sourceQueryTemplate, source.Name);
                string getRowCountQuery = string.Format(getRowCountQueryTemplate, source.Name);
                Helpers.TryExecute(dstCmd, initialQuery);
                using (SqlConnection srcConn = new SqlConnection(connStr))
                using (SqlCommand srcCmd = new SqlCommand(getRowCountQuery, srcConn))
                {
                    srcConn.Open();
                    try
                    {
                        int nRowsInSource = Convert.ToInt32(srcCmd.ExecuteScalar());
                        srcCmd.CommandText = sourceQuery;
                        using (DbDataReader reader = srcCmd.ExecuteReader())
                        {
                            using (SqlBulkCopy bulkcopy = new SqlBulkCopy(dstConn))
                            {
                                bulkcopy.DestinationTableName = dstTable;
                                const string destColumn = "CompanyName";
                                const string destColumn2 = "ContactName";
                                bulkcopy.ColumnOrderHints.Add(destColumn, SortOrder.Ascending);

                                string expectedErrorMsg = string.Format(
                                    SystemDataResourceManager.Instance.SQL_BulkLoadOrderHintDuplicateColumn, destColumn);
                                AssertUtilities.Throws<InvalidOperationException>(
                                    () => bulkcopy.ColumnOrderHints.Add(destColumn, SortOrder.Ascending),
                                    expectedErrorMsg);

                                bulkcopy.ColumnOrderHints.Add(destColumn2, SortOrder.Ascending);
                                Assert.Equal(2, bulkcopy.ColumnOrderHints.Count);

                                bulkcopy.WriteToServer(reader);
                                Helpers.VerifyResults(dstConn, dstTable, 3, nRowsInSource);
                            }
                        }
                    }
                    finally
                    {
                        DataTestUtility.DropTable(dstConn, dstTable);
                    }
                }
            }
        }
    }
}
