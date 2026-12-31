// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using Microsoft.Data.SqlClient.ManualTesting.Tests;
using Microsoft.Data.SqlClient.TestCommon;
using Microsoft.Data.SqlClient.TestCommon.DatabaseObjects;
using Xunit;

namespace Microsoft.Data.SqlClient.ManualTests.BulkCopy
{
    [Trait("Set", "2")]
    public class CopyWidenNullInexactNumerics
    {
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsNotAzureServer))]
        public void Test()
        {
            // this test copies float and real inexact numeric types into decimal targets using bulk copy to check that the widening of the type succeeds.
            using (var sourceConnection = new SqlConnection(DataTestUtility.TCPConnectionString))
            using (var destinationConnection = new SqlConnection(DataTestUtility.TCPConnectionString))
            {
                sourceConnection.Open();
                destinationConnection.Open();

                // - Create source table
                const string srcTableDefinition = "(floatVal FLOAT NULL, realVal REAL NULL)";
                using Table srcTable = new Table(sourceConnection, "bcp_copywidensrc", srcTableDefinition);

                string insertSrcSql =
                    $"INSERT INTO {srcTable.Name} (floatVal, realVal) " +
                    $"VALUES (1,1), (2,2), (null, null), (0.00000000000001,0.00000000000001)";
                DataTestUtility.RunNonQuery(sourceConnection, insertSrcSql);

                // - Create destination table
                const string dstTableDefinition = "(floatVal DECIMAL(18,10) NULL, realVal DECIMAL(18,10) NULL)";
                using Table dstTable = new Table(destinationConnection, "bcp_copywidendst", dstTableDefinition);

                Exception error = null;
                try
                {
                    using var bulkCopy = new SqlBulkCopy(destinationConnection, SqlBulkCopyOptions.Default, null);
                    bulkCopy.DestinationTableName = dstTable.Name;

                    using (var sourceCommand = new SqlCommand($"SELECT * FROM {srcTable.Name}", sourceConnection, null))
                    using (var sourceReader = sourceCommand.ExecuteReader())
                    {
                        bulkCopy.WriteToServer(sourceReader);
                    }
                }
                catch (Exception ex)
                {
                    error = ex;
                }

                Assert.Null(error);
            }
        }
    }
}
