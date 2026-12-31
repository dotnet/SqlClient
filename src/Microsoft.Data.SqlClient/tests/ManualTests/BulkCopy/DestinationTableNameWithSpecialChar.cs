// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Data.Common;
using Microsoft.Data.SqlClient.ManualTesting.Tests;
using Microsoft.Data.SqlClient.TestCommon;
using Microsoft.Data.SqlClient.TestCommon.DatabaseObjects;
using Xunit;

namespace Microsoft.Data.SqlClient.ManualTests.BulkCopy
{
    [Trait("Set", "2")]
    public class DestinationTableNameWithSpecialChar
    {
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup))]
        public void Test()
        {
            string constr = DataTestUtility.TCPConnectionString;
            using (SqlConnection dstConn = new SqlConnection(constr))
            using (SqlCommand dstCmd = dstConn.CreateCommand())
            {
                dstConn.Open();

                using Table srcTableObject = new(dstConn, "bcp_specialchar_src", "([col1] int)");
                // Control the characters in the unquoted forms passed to SqlBulkCopy.
                string dstName = NameUtilities.GenerateShortName("@bcp_specialchar", escape: false);
                using Table dstTableObject = Table.WithName(dstConn, dstName, "([col1] int)", schemaName: "dbo");
                using SqlCommandBuilder identifier = new();
                string[] dstTableCombo =
                [
                    dstTableObject.UnescapedName,
                    identifier.QuoteIdentifier(dstTableObject.UnescapedName),
                    $"dbo.{dstTableObject.UnescapedName}",
                    dstTableObject.Name
                ];

                Helpers.TryExecute(dstCmd, $"INSERT INTO {srcTableObject.Name} VALUES (33)");

                using (SqlConnection srcConn = new SqlConnection(constr))
                using (SqlCommand srcCmd = new SqlCommand($"SELECT * FROM {srcTableObject.Name}", srcConn))
                {
                    srcConn.Open();

                    int expRows = 1;
                    foreach (string dsttablename in dstTableCombo)
                    {
                        using (DbDataReader reader = srcCmd.ExecuteReader())
                        {
                            using (SqlBulkCopy bulkcopy = new SqlBulkCopy(dstConn))
                            {
                                bulkcopy.DestinationTableName = dsttablename;
                                bulkcopy.WriteToServer(reader);
                            }
                            Helpers.VerifyResults(dstConn, dstTableObject.Name, 1, expRows);
                        }
                        expRows++;
                    }
                }
            }
        }
    }
}
