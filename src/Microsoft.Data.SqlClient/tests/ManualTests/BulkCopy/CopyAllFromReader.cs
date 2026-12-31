// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Collections;
using System.Data.Common;
using System.Diagnostics;
using Microsoft.Data.SqlClient.ManualTesting.Tests;
using Microsoft.Data.SqlClient.TestCommon;
using Microsoft.Data.SqlClient.Tests.Common.Fixtures.DatabaseObjects;
using Xunit;

namespace Microsoft.Data.SqlClient.ManualTests.BulkCopy
{
    /// <summary>Verifies reader bulk copy and its connection statistics.</summary>
    [Trait("Set", "2")]
    public class CopyAllFromReader
    {
        private static readonly string sourceTable = "employees";
        private const string TableDefinition = "(col1 int, col2 nvarchar(20), col3 nvarchar(10))";
        private static readonly string sourceQueryTemplate = "select top 5 EmployeeID, LastName, FirstName from {0}";
        /// <summary>Verifies default mappings omit the unused alias query on both server types.</summary>
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsNotAzureServer))]
        public void Test()
        {
            // Arrange
            string srcConstr = DataTestUtility.TCPConnectionString;
            string dstConstr = DataTestUtility.TCPConnectionString;
            Debug.Assert((int)SqlBulkCopyOptions.UseInternalTransaction == 1 << 5, "Compiler screwed up the options");

            string sourceQuery = string.Format(sourceQueryTemplate, sourceTable);

            using (SqlConnection dstConn = new SqlConnection(dstConstr))
            {
                dstConn.Open();
                using Table dstTable = new Table(dstConn, "SqlBulkCopyTest_CopyAllFromReader", TableDefinition);

                using (SqlConnection srcConn = new SqlConnection(srcConstr))
                using (SqlCommand srcCmd = new SqlCommand(sourceQuery, srcConn))
                {
                    srcConn.Open();

                    using (DbDataReader reader = srcCmd.ExecuteReader())
                    {
                        IDictionary stats;
                        // Synapse and SQL Server both omit the empty alias SELECT.
                        long expectedSelectCount = DataTestUtility.IsAzureSynapse ? 3 : 12;
                        long expectedSelectRows = DataTestUtility.IsAzureSynapse ? 4 : 15;
                        using (SqlBulkCopy bulkcopy = new SqlBulkCopy(dstConn))
                        {
                            bulkcopy.DestinationTableName = dstTable.Name;
                            dstConn.StatisticsEnabled = true;
                            // Act
                            bulkcopy.WriteToServer(reader);
                            dstConn.StatisticsEnabled = false;
                            stats = dstConn.RetrieveStatistics();
                        }
                        // Assert
                        Helpers.VerifyResults(dstConn, dstTable.Name, 3, 5);

                        Assert.True(0 < (long)stats["BytesReceived"], "BytesReceived is non-positive.");
                        Assert.True(0 < (long)stats["BytesSent"], "BytesSent is non-positive.");
                        Assert.Equal((long)0, (long)stats["UnpreparedExecs"]);
                        Assert.Equal((long)0, (long)stats["Prepares"]);
                        Assert.Equal((long)0, (long)stats["CursorOpens"]);
                        Assert.Equal((long)0, (long)stats["PreparedExecs"]);
                        Assert.Equal((long)0, (long)stats["IduRows"]);

                        Assert.Equal((long)3, stats["BuffersReceived"]);
                        Assert.Equal((long)3, stats["BuffersSent"]);
                        Assert.Equal((long)0, stats["IduCount"]);
                        Assert.Equal(expectedSelectCount, stats["SelectCount"]);
                        Assert.Equal((long)3, stats["ServerRoundtrips"]);
                        Assert.Equal(expectedSelectRows, stats["SelectRows"]);
                        Assert.Equal((long)2, stats["SumResultSets"]);
                        Assert.Equal((long)0, stats["Transactions"]);
                    }
                }
            }
        }
    }
}
