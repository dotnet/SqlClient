// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Data.Common;
using Microsoft.Data.SqlClient.ManualTesting.Tests;
using Microsoft.Data.SqlClient.TestCommon.DatabaseObjects;
using Xunit;

namespace Microsoft.Data.SqlClient.ManualTests.BulkCopy
{
    [Trait("Set", "2")]
    public class OrderHintIdentityColumn
    {
        private static readonly string sourceQueryTemplate = "SELECT CustomerID, CompanyName, ContactName FROM {0}";
        private static readonly string getRowCountQueryTemplate = "SELECT COUNT(*) FROM {0}";

        // Synapse: The order-hint source fixture uses an enforced primary key and a multi-row VALUES insert.
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsNotAzureSynapse))]
        [ActiveIssue("12219")]
        public void Test()
        {
            string connStr = DataTestUtility.TCPConnectionString;


            using (SqlConnection dstConn = new SqlConnection(connStr))
            {
                dstConn.Open();
                using Table source = Helpers.CreateOrderHintSource(dstConn);
                string sourceQuery = string.Format(sourceQueryTemplate, source.Name);
                string getRowCountQuery = string.Format(getRowCountQueryTemplate, source.Name);

                const string dstTableColumns = $"(" +
                                               $"  CustomerID INT IDENTITY NOT NULL," +
                                               $"  CompanyName NVARCHAR(50)," +
                                               $"  ContactName NVARCHAR(50)" +
                                               $")";
                using Table dstTable = new Table(dstConn, "bcp_orderhintdst", dstTableColumns);


                using (SqlConnection srcConn = new SqlConnection(connStr))
                using (SqlCommand srcCmd = new SqlCommand(getRowCountQuery, srcConn))
                {
                    srcConn.Open();

                    int nRowsInSource = Convert.ToInt32(srcCmd.ExecuteScalar());
                    srcCmd.CommandText = sourceQuery;
                    using (SqlBulkCopy bulkcopy = new SqlBulkCopy(dstConn))
                    {
                        bulkcopy.DestinationTableName = dstTable.Name;

                        // no mapping
                        using (DbDataReader reader = srcCmd.ExecuteReader())
                        {
                            bulkcopy.ColumnOrderHints.Add("CustomerID", SortOrder.Ascending);
                            bulkcopy.WriteToServer(reader);
                            Helpers.VerifyResults(dstConn, dstTable.Name, 3, nRowsInSource);
                        }

                        // with mapping
                        using (DbDataReader reader = srcCmd.ExecuteReader())
                        {
                            bulkcopy.ColumnMappings.Add(0, 1);
                            bulkcopy.WriteToServer(reader);
                            Helpers.VerifyResults(dstConn, dstTable.Name, 3, nRowsInSource);
                        }
                    }

                }
            }
        }
    }
}
