// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using Microsoft.Data.SqlClient.ManualTesting.Tests;
using Microsoft.Data.SqlClient.TestCommon.DatabaseObjects;
using Xunit;

namespace Microsoft.Data.SqlClient.ManualTests.BulkCopy
{
    /// <summary>
    /// Covers bulk copy into a table whose schema and table identifiers require SQL escaping.
    /// </summary>
    [Trait("Set", "2")]
    public class SpecialCharacterNames
    {
        /// <summary>
        /// Copies rows to a schema-qualified destination containing brackets and apostrophes.
        /// </summary>
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsNotAzureServer))]
        public void Test()
        {
            // Arrange
            // The destination table must be disposed before the schema that contains it.
            using SqlConnection dstConn = new(DataTestUtility.TCPConnectionString);
            dstConn.Open();
            using Schema schema = new(dstConn, "@bcp_specialchar_Schema'-]['']");
            using Table table = new(dstConn, "@bcp_specialchar_Table'-]['']",
                "(orderid int, customerid nchar(5))", schemaName: schema.UnescapedName);

            // Read the bulk-copy source from a separate connection.
            using SqlConnection srcConn = new(DataTestUtility.TCPConnectionString);
            srcConn.Open();

            using Table orders = Table.CreateNorthwindOrders(dstConn);

            using SqlCommand srcCmd = new($"SELECT TOP 2 orderid, customerid FROM {orders.Name}", srcConn);
            using SqlDataReader reader = srcCmd.ExecuteReader();

            // Act
            using SqlBulkCopy bulkCopy = new(dstConn) { DestinationTableName = table.Name };
            bulkCopy.WriteToServer(reader);

            // Assert
            // Check both the destination schema and the rows copied into it.
            using SqlCommand verifySchema = new("SELECT OBJECT_SCHEMA_NAME(OBJECT_ID(@name))", dstConn);
            verifySchema.Parameters.AddWithValue("@name", table.Name);
            Assert.Equal(schema.UnescapedName, Assert.IsType<string>(verifySchema.ExecuteScalar()));
            Helpers.VerifyResults(dstConn, table.Name, 2, 2);
        }
    }
}
