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
    public class OrderHintMissingTargetColumn
    {
        private static readonly string sourceQueryTemplate = "SELECT CustomerID, CompanyName, ContactName FROM {0}";

        // Synapse: The order-hint source fixture uses an enforced primary key and a multi-row VALUES insert.
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsNotAzureSynapse))]
        public void Test()
        {
            string connStr = DataTestUtility.TCPConnectionString;

            using (SqlConnection dstConn = new SqlConnection(connStr))
            {
                dstConn.Open();
                using Table source = Helpers.CreateOrderHintSource(dstConn);
                string sourceQuery = string.Format(sourceQueryTemplate, source.Name);

                const string dstTableColumns = $"(" +
                                               $"  CustomerID NVARCHAR(50)," +
                                               $"  CompanyName NVARCHAR(50)," +
                                               $"  ContactName NVARCHAR(50)" +
                                               $")";
                using Table dstTable = new Table(dstConn, "bcp_orderhintmissingdst", dstTableColumns);

                using (SqlConnection srcConn = new SqlConnection(connStr))
                using (SqlCommand srcCmd = new SqlCommand(sourceQuery, srcConn))
                {
                    srcConn.Open();
                    using (DbDataReader reader = srcCmd.ExecuteReader())
                    {
                        using (SqlBulkCopy bulkcopy = new SqlBulkCopy(dstConn))
                        {
                            bulkcopy.DestinationTableName = dstTable.Name;
                            const string nonexistentColumn = "nonexistent column";
                            const string sourceColumn = "CustomerID";
                            const string destColumn = "ContactName";

                            // column does not exist in destination table
                            bulkcopy.ColumnOrderHints.Add(nonexistentColumn, SortOrder.Ascending);

                            string expectedErrorMsg = string.Format(
                                SystemDataResourceManager.Instance.SQL_BulkLoadOrderHintInvalidColumn, nonexistentColumn);
                            AssertUtilities.Throws<InvalidOperationException>(
                                () => bulkcopy.WriteToServer(reader),
                                expectedErrorMsg);

                            // column does not exist in destination table because of user-defined mapping
                            bulkcopy.ColumnMappings.Add(sourceColumn, destColumn);
                            bulkcopy.ColumnOrderHints.RemoveAt(0);
                            bulkcopy.ColumnOrderHints.Add(sourceColumn, SortOrder.Ascending);
                            Assert.True(bulkcopy.ColumnOrderHints.Count == 1, "Error adding a column order hint");

                            expectedErrorMsg = string.Format(
                                SystemDataResourceManager.Instance.SQL_BulkLoadOrderHintInvalidColumn, sourceColumn);
                            AssertUtilities.Throws<InvalidOperationException>(
                                () => bulkcopy.WriteToServer(reader),
                                expectedErrorMsg);
                        }
                    }
                }
            }
        }
    }
}
