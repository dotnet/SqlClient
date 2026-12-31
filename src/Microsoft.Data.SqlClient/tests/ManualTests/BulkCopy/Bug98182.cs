// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Data.Common;
using Microsoft.Data.SqlClient.ManualTesting.Tests;
using Microsoft.Data.SqlClient.TestCommon.DatabaseObjects;
using Xunit;

namespace Microsoft.Data.SqlClient.ManualTests.BulkCopy
{
    [Trait("Set", "2")]
    public class Bug98182
    {
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsNotAzureServer))]
        public void Test()
        {
            string constr = DataTestUtility.TCPConnectionString;

            using (SqlConnection dstConn = new SqlConnection(constr))
            using (SqlCommand dstCmd = dstConn.CreateCommand())
            {
                dstConn.Open();

                using Table srcTableObject = new(dstConn, "@bcp_98182 src", "([col 1] int primary key, [col 2] text)");
                using Table dstTableObject = new(dstConn, "@bcp_98182", "([col 1] int primary key, [col 2] text)");

                Helpers.TryExecute(dstCmd, $"INSERT INTO {srcTableObject.Name} VALUES (33, 'Michael')");

                using (SqlConnection srcConn = new SqlConnection(constr))
                using (SqlCommand srcCmd = new SqlCommand($"SELECT * FROM {srcTableObject.Name}", srcConn))
                {
                    srcConn.Open();

                    using (DbDataReader reader = srcCmd.ExecuteReader())
                    {
                        using (SqlBulkCopy bulkcopy = new SqlBulkCopy(dstConn))
                        {
                            bulkcopy.DestinationTableName = dstTableObject.Name;

                            SqlBulkCopyColumnMappingCollection ColumnMappings = bulkcopy.ColumnMappings;
                            ColumnMappings.Add("[col 1]", "col 1");
                            ColumnMappings.Add("col 2", "[col 2]");

                            bulkcopy.WriteToServer(reader);

                            Assert.Equal(1, bulkcopy.RowsCopied);
                        }
                        Helpers.VerifyResults(dstConn, dstTableObject.Name, 2, 1);
                    }
                }
            }
        }
    }
}
