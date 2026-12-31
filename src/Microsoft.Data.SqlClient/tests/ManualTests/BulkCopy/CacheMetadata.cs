// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Data;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient.ManualTesting.Tests;
using Microsoft.Data.SqlClient.TestCommon.DatabaseObjects;
using Xunit;

namespace Microsoft.Data.SqlClient.ManualTests.BulkCopy
{
    [Trait("Set", "2")]
    public class CacheMetadata
    {
        private static readonly string tableDefinition = "(col1 int, col2 nvarchar(20), col3 nvarchar(10))";
        private static readonly string sourceQueryTemplate = "select top 5 EmployeeID, LastName, FirstName from {0}";

        // Test that CacheMetadata option works for multiple WriteToServer calls to the same table.
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsNotAzureServer))]
        public void Test()
        {
            string srcConstr = DataTestUtility.TCPConnectionString;
            string dstConstr = DataTestUtility.TCPConnectionString;
            using SqlConnection dstConn = new(dstConstr);
            using SqlCommand dstCmd = dstConn.CreateCommand();
            dstConn.Open();
            using Table employees = Table.CreateNorthwindEmployees(dstConn);
            string sourceQuery = string.Format(sourceQueryTemplate, employees.Name);

            using Table dstTable = new(dstConn, "SqlBulkCopyTest_CacheMetadata", tableDefinition);

            using SqlBulkCopy bulkcopy = new(dstConn, SqlBulkCopyOptions.CacheMetadata, null);
            bulkcopy.DestinationTableName = dstTable.Name;

            // First WriteToServer: metadata is queried and cached.
            using (SqlConnection srcConn = new(srcConstr))
            {
                srcConn.Open();
                using SqlCommand srcCmd = new(sourceQuery, srcConn);
                using IDataReader reader = srcCmd.ExecuteReader();
                bulkcopy.WriteToServer(reader);
            }
            Helpers.VerifyResults(dstConn, dstTable.Name, 3, 5);

            // Second WriteToServer: should reuse cached metadata.
            using (SqlConnection srcConn = new(srcConstr))
            {
                srcConn.Open();
                using SqlCommand srcCmd = new(sourceQuery, srcConn);
                using IDataReader reader = srcCmd.ExecuteReader();
                bulkcopy.WriteToServer(reader);
            }
            Helpers.VerifyResults(dstConn, dstTable.Name, 3, 10);

            // Third WriteToServer: should still reuse cached metadata.
            using (SqlConnection srcConn = new(srcConstr))
            {
                srcConn.Open();
                using SqlCommand srcCmd = new(sourceQuery, srcConn);
                using IDataReader reader = srcCmd.ExecuteReader();
                bulkcopy.WriteToServer(reader);
            }
            Helpers.VerifyResults(dstConn, dstTable.Name, 3, 15);
        }
    }

    [Trait("Set", "2")]
    public class CacheMetadataInvalidate
    {
        private static readonly string tableDefinition = "(col1 int, col2 nvarchar(20), col3 nvarchar(10))";
        private static readonly string sourceQueryTemplate = "select top 5 EmployeeID, LastName, FirstName from {0}";

        // Test that ClearCachedMetadata forces a fresh metadata query.
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsNotAzureServer))]
        public void Test()
        {
            string srcConstr = DataTestUtility.TCPConnectionString;
            string dstConstr = DataTestUtility.TCPConnectionString;
            using SqlConnection dstConn = new(dstConstr);
            using SqlCommand dstCmd = dstConn.CreateCommand();
            dstConn.Open();
            using Table employees = Table.CreateNorthwindEmployees(dstConn);
            string sourceQuery = string.Format(sourceQueryTemplate, employees.Name);

            using Table dstTable = new(dstConn, "SqlBulkCopyTest_CacheMetadataInvalidate", tableDefinition);

            using SqlBulkCopy bulkcopy = new(dstConn, SqlBulkCopyOptions.CacheMetadata, null);
            bulkcopy.DestinationTableName = dstTable.Name;

            // First WriteToServer: metadata is queried and cached.
            using (SqlConnection srcConn = new(srcConstr))
            {
                srcConn.Open();
                using SqlCommand srcCmd = new(sourceQuery, srcConn);
                using IDataReader reader = srcCmd.ExecuteReader();
                bulkcopy.WriteToServer(reader);
            }
            Helpers.VerifyResults(dstConn, dstTable.Name, 3, 5);

            // Invalidate the cache and write again: should still succeed after re-querying metadata.
            bulkcopy.ClearCachedMetadata();

            using (SqlConnection srcConn = new(srcConstr))
            {
                srcConn.Open();
                using SqlCommand srcCmd = new(sourceQuery, srcConn);
                using IDataReader reader = srcCmd.ExecuteReader();
                bulkcopy.WriteToServer(reader);
            }
            Helpers.VerifyResults(dstConn, dstTable.Name, 3, 10);
        }
    }

    [Trait("Set", "2")]
    public class CacheMetadataDestinationChange
    {
        private static readonly string tableDefinition = "(col1 int, col2 nvarchar(20), col3 nvarchar(10))";
        private static readonly string sourceQueryTemplate = "select top 5 EmployeeID, LastName, FirstName from {0}";

        // Test that changing DestinationTableName invalidates the cache and works correctly with a new table.
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsNotAzureServer))]
        public void Test()
        {
            string srcConstr = DataTestUtility.TCPConnectionString;
            string dstConstr = DataTestUtility.TCPConnectionString;
            using SqlConnection dstConn = new(dstConstr);
            using SqlCommand dstCmd = dstConn.CreateCommand();
            dstConn.Open();
            using Table employees = Table.CreateNorthwindEmployees(dstConn);
            string sourceQuery = string.Format(sourceQueryTemplate, employees.Name);

            using Table dstTable1 = new(dstConn, "SqlBulkCopyTest_CacheMetadataDstChange0", tableDefinition);
            using Table dstTable2 = new(dstConn, "SqlBulkCopyTest_CacheMetadataDstChange1", tableDefinition);

            using SqlBulkCopy bulkcopy = new(dstConn, SqlBulkCopyOptions.CacheMetadata, null);

            // Write to first table.
            bulkcopy.DestinationTableName = dstTable1.Name;
            using (SqlConnection srcConn = new(srcConstr))
            {
                srcConn.Open();
                using SqlCommand srcCmd = new(sourceQuery, srcConn);
                using IDataReader reader = srcCmd.ExecuteReader();
                bulkcopy.WriteToServer(reader);
            }
            Helpers.VerifyResults(dstConn, dstTable1.Name, 3, 5);

            // Change destination table: cache should be invalidated automatically.
            bulkcopy.DestinationTableName = dstTable2.Name;
            using (SqlConnection srcConn = new(srcConstr))
            {
                srcConn.Open();
                using SqlCommand srcCmd = new(sourceQuery, srcConn);
                using IDataReader reader = srcCmd.ExecuteReader();
                bulkcopy.WriteToServer(reader);
            }
            Helpers.VerifyResults(dstConn, dstTable2.Name, 3, 5);
        }
    }

    [Trait("Set", "2")]
    public class CacheMetadataWithoutFlag
    {
        private static readonly string tableDefinition = "(col1 int, col2 nvarchar(20), col3 nvarchar(10))";
        private static readonly string sourceQueryTemplate = "select top 5 EmployeeID, LastName, FirstName from {0}";

        // Test that without the CacheMetadata flag, multiple writes still work (no regression).
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsNotAzureServer))]
        public void Test()
        {
            string srcConstr = DataTestUtility.TCPConnectionString;
            string dstConstr = DataTestUtility.TCPConnectionString;
            using SqlConnection dstConn = new(dstConstr);
            using SqlCommand dstCmd = dstConn.CreateCommand();
            dstConn.Open();
            using Table employees = Table.CreateNorthwindEmployees(dstConn);
            string sourceQuery = string.Format(sourceQueryTemplate, employees.Name);

            using Table dstTable = new(dstConn, "SqlBulkCopyTest_CacheMetadataNoFlag", tableDefinition);

            using SqlBulkCopy bulkcopy = new(dstConn);
            bulkcopy.DestinationTableName = dstTable.Name;

            // First WriteToServer without CacheMetadata.
            using (SqlConnection srcConn = new(srcConstr))
            {
                srcConn.Open();
                using SqlCommand srcCmd = new(sourceQuery, srcConn);
                using IDataReader reader = srcCmd.ExecuteReader();
                bulkcopy.WriteToServer(reader);
            }
            Helpers.VerifyResults(dstConn, dstTable.Name, 3, 5);

            // Second WriteToServer without CacheMetadata.
            using (SqlConnection srcConn = new(srcConstr))
            {
                srcConn.Open();
                using SqlCommand srcCmd = new(sourceQuery, srcConn);
                using IDataReader reader = srcCmd.ExecuteReader();
                bulkcopy.WriteToServer(reader);
            }
            Helpers.VerifyResults(dstConn, dstTable.Name, 3, 10);
        }
    }

    [Trait("Set", "2")]
    public class CacheMetadataWithDataTable
    {
        private static readonly string tableDefinition = "(col1 int, col2 nvarchar(50), col3 nvarchar(50))";

        // Test that CacheMetadata works with DataTable source as well as IDataReader.
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsNotAzureServer))]
        public void Test()
        {
            string dstConstr = DataTestUtility.TCPConnectionString;

            using DataTable sourceData = new();
            sourceData.Columns.Add("col1", typeof(int));
            sourceData.Columns.Add("col2", typeof(string));
            sourceData.Columns.Add("col3", typeof(string));
            sourceData.Rows.Add(1, "Alice", "Smith");
            sourceData.Rows.Add(2, "Bob", "Jones");
            sourceData.Rows.Add(3, "Charlie", "Brown");

            using SqlConnection dstConn = new(dstConstr);
            using SqlCommand dstCmd = dstConn.CreateCommand();
            dstConn.Open();

            using Table dstTable = new(dstConn, "SqlBulkCopyTest_CacheMetadataDT", tableDefinition);

            using SqlBulkCopy bulkcopy = new(dstConn, SqlBulkCopyOptions.CacheMetadata, null);
            bulkcopy.DestinationTableName = dstTable.Name;

            // First WriteToServer with DataTable: metadata is queried and cached.
            bulkcopy.WriteToServer(sourceData);
            Helpers.VerifyResults(dstConn, dstTable.Name, 3, 3);

            // Second WriteToServer with DataTable: should reuse cached metadata.
            bulkcopy.WriteToServer(sourceData);
            Helpers.VerifyResults(dstConn, dstTable.Name, 3, 6);
        }
    }

    [Trait("Set", "2")]
    public class CacheMetadataColumnMappingsChange
    {
        private static readonly string tableDefinition = "(col1 int, col2 nvarchar(50), col3 nvarchar(50))";

        // Test that changing ColumnMappings between WriteToServer calls works correctly with CacheMetadata.
        // The cached metadata describes the destination table schema, not the column mappings,
        // so modifying mappings between calls should work without cache invalidation.
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsNotAzureServer))]
        public void Test()
        {
            string dstConstr = DataTestUtility.TCPConnectionString;

            using DataTable sourceData = new DataTable();
            sourceData.Columns.Add("id", typeof(int));
            sourceData.Columns.Add("firstName", typeof(string));
            sourceData.Columns.Add("lastName", typeof(string));
            sourceData.Rows.Add(1, "Alice", "Smith");
            sourceData.Rows.Add(2, "Bob", "Jones");

            using SqlConnection dstConn = new(dstConstr);
            using SqlCommand dstCmd = dstConn.CreateCommand();
            dstConn.Open();

            using Table dstTable = new(dstConn, "SqlBulkCopyTest_CacheMetadataColMap", tableDefinition);

            using SqlBulkCopy bulkcopy = new(dstConn, SqlBulkCopyOptions.CacheMetadata, null);
            bulkcopy.DestinationTableName = dstTable.Name;

            // First write: map firstName -> col2, lastName -> col3.
            bulkcopy.ColumnMappings.Add("id", "col1");
            bulkcopy.ColumnMappings.Add("firstName", "col2");
            bulkcopy.ColumnMappings.Add("lastName", "col3");
            bulkcopy.WriteToServer(sourceData);
            Helpers.VerifyResults(dstConn, dstTable.Name, 3, 2);

            // Verify first mapping: col2 should contain firstName values.
            using (SqlCommand verifyCmd = new("select col2 from " + dstTable.Name + " where col1 = 1", dstConn))
            {
                object result = verifyCmd.ExecuteScalar();
                Assert.Equal("Alice", result);
            }

            // Change mappings: swap col2 and col3 targets.
            bulkcopy.ColumnMappings.Clear();
            bulkcopy.ColumnMappings.Add("id", "col1");
            bulkcopy.ColumnMappings.Add("firstName", "col3");
            bulkcopy.ColumnMappings.Add("lastName", "col2");
            bulkcopy.WriteToServer(sourceData);
            Helpers.VerifyResults(dstConn, dstTable.Name, 3, 4);

            // Verify second mapping: col3 should now contain firstName values for the new rows.
            using (SqlCommand verifyCmd = new("select col3 from " + dstTable.Name + " where col1 = 1 order by col2", dstConn))
            {
                using SqlDataReader reader = verifyCmd.ExecuteReader();

                // First row (from first write): col3 = "Smith" (lastName).
                Assert.True(reader.Read());
                Assert.Equal("Smith", reader.GetString(0));

                // Second row (from second write): col3 = "Alice" (firstName).
                Assert.True(reader.Read());
                Assert.Equal("Alice", reader.GetString(0));
            }
        }
    }

    [Trait("Set", "2")]
    public class CacheMetadataColumnSubsetChange
    {
        private static readonly string tableDefinition = "(col1 int, col2 nvarchar(50), col3 nvarchar(50))";

        // Test that mapping a subset of columns on the first call, then all columns on the
        // second call, works correctly with CacheMetadata. This verifies that null-pruning of
        // unmatched columns in AnalyzeTargetAndCreateUpdateBulkCommand does not mutate the
        // cached metadata, which would cause a NullReferenceException on the second call.
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsNotAzureServer))]
        public void Test()
        {
            string dstConstr = DataTestUtility.TCPConnectionString;

            using DataTable sourceData = new DataTable();
            sourceData.Columns.Add("id", typeof(int));
            sourceData.Columns.Add("firstName", typeof(string));
            sourceData.Columns.Add("lastName", typeof(string));
            sourceData.Rows.Add(1, "Alice", "Smith");
            sourceData.Rows.Add(2, "Bob", "Jones");

            using SqlConnection dstConn = new(dstConstr);
            using SqlCommand dstCmd = dstConn.CreateCommand();
            dstConn.Open();

            using Table dstTable = new(dstConn, "SqlBulkCopyTest_CacheMetadataSubset", tableDefinition);

            using SqlBulkCopy bulkcopy = new(dstConn, SqlBulkCopyOptions.CacheMetadata, null);
            bulkcopy.DestinationTableName = dstTable.Name;

            // First write: map only col1 and col2 (col3 is unmatched and will be pruned).
            bulkcopy.ColumnMappings.Add("id", "col1");
            bulkcopy.ColumnMappings.Add("firstName", "col2");
            bulkcopy.WriteToServer(sourceData);
            Helpers.VerifyResults(dstConn, dstTable.Name, 3, 2);

            // Second write: map all three columns including col3.
            // Without the clone fix, this would fail because col3 metadata was
            // permanently nulled in the cache during the first call.
            bulkcopy.ColumnMappings.Clear();
            bulkcopy.ColumnMappings.Add("id", "col1");
            bulkcopy.ColumnMappings.Add("firstName", "col2");
            bulkcopy.ColumnMappings.Add("lastName", "col3");
            bulkcopy.WriteToServer(sourceData);
            Helpers.VerifyResults(dstConn, dstTable.Name, 3, 4);

            // Verify col3 has the expected data from the second write.
            using (SqlCommand verifyCmd = new("select col3 from " + dstTable.Name + " where col1 = 1 and col3 is not null", dstConn))
            {
                object result = verifyCmd.ExecuteScalar();
                Assert.Equal("Smith", result);
            }
        }
    }

    [Trait("Set", "2")]
    public class CacheMetadataAsync
    {
        private static readonly string tableDefinition = "(col1 int, col2 nvarchar(20), col3 nvarchar(10))";
        private static readonly string sourceQueryTemplate = "select top 5 EmployeeID, LastName, FirstName from {0}";

        // Test that CacheMetadata works correctly with WriteToServerAsync.
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsNotAzureServer))]
        public void Test()
        {
            string srcConstr = DataTestUtility.TCPConnectionString;
            string dstConstr = DataTestUtility.TCPConnectionString;
            Task t = TestAsync(srcConstr, dstConstr);
            t.Wait();
            Assert.True(t.IsCompleted, "Task did not complete! Status: " + t.Status);
        }

        private static async Task TestAsync(string srcConstr, string dstConstr)
        {
            using SqlConnection dstConn = new(dstConstr);
            using SqlCommand dstCmd = dstConn.CreateCommand();
            dstConn.Open();
            using Table employees = Table.CreateNorthwindEmployees(dstConn);
            string sourceQuery = string.Format(sourceQueryTemplate, employees.Name);

            using Table dstTable = new(dstConn, "SqlBulkCopyTest_CacheMetadataAsync", tableDefinition);

            using SqlBulkCopy bulkcopy = new(dstConn, SqlBulkCopyOptions.CacheMetadata, null);
            bulkcopy.DestinationTableName = dstTable.Name;

            // First WriteToServerAsync: metadata is queried and cached.
            using (SqlConnection srcConn = new(srcConstr))
            {
                await srcConn.OpenAsync().ConfigureAwait(false);
                using SqlCommand srcCmd = new(sourceQuery, srcConn);
                using IDataReader reader = await srcCmd.ExecuteReaderAsync().ConfigureAwait(false);
                await bulkcopy.WriteToServerAsync(reader).ConfigureAwait(false);
            }
            Helpers.VerifyResults(dstConn, dstTable.Name, 3, 5);

            // Second WriteToServerAsync: should reuse cached metadata.
            using (SqlConnection srcConn = new(srcConstr))
            {
                await srcConn.OpenAsync().ConfigureAwait(false);
                using SqlCommand srcCmd = new(sourceQuery, srcConn);
                using IDataReader reader = await srcCmd.ExecuteReaderAsync().ConfigureAwait(false);
                await bulkcopy.WriteToServerAsync(reader).ConfigureAwait(false);
            }
            Helpers.VerifyResults(dstConn, dstTable.Name, 3, 10);

            // Third WriteToServerAsync: should still reuse cached metadata.
            using (SqlConnection srcConn = new(srcConstr))
            {
                await srcConn.OpenAsync().ConfigureAwait(false);
                using SqlCommand srcCmd = new(sourceQuery, srcConn);
                using IDataReader reader = await srcCmd.ExecuteReaderAsync().ConfigureAwait(false);
                await bulkcopy.WriteToServerAsync(reader).ConfigureAwait(false);
            }
            Helpers.VerifyResults(dstConn, dstTable.Name, 3, 15);
        }
    }

    [Trait("Set", "2")]
    public class CacheMetadataCombinedWithKeepNulls
    {
        private static readonly string tableDefinition = "(col1 int, col2 nvarchar(50) default 'DefaultVal', col3 nvarchar(50))";

        // Test that CacheMetadata works correctly when combined with other SqlBulkCopyOptions.
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsNotAzureServer))]
        public void Test()
        {
            string dstConstr = DataTestUtility.TCPConnectionString;

            using DataTable sourceData = new();
            sourceData.Columns.Add("col1", typeof(int));
            sourceData.Columns.Add("col2", typeof(string));
            sourceData.Columns.Add("col3", typeof(string));
            sourceData.Rows.Add(1, DBNull.Value, "Smith");
            sourceData.Rows.Add(2, "Bob", DBNull.Value);

            using SqlConnection dstConn = new(dstConstr);
            using SqlCommand dstCmd = dstConn.CreateCommand();
            dstConn.Open();

            using Table dstTable = new(dstConn, "SqlBulkCopyTest_CacheMetadataKeepNulls", tableDefinition);

            using SqlBulkCopy bulkcopy = new(dstConn, SqlBulkCopyOptions.CacheMetadata | SqlBulkCopyOptions.KeepNulls, null);
            bulkcopy.DestinationTableName = dstTable.Name;
            bulkcopy.ColumnMappings.Add("col1", "col1");
            bulkcopy.ColumnMappings.Add("col2", "col2");
            bulkcopy.ColumnMappings.Add("col3", "col3");

            // First write with CacheMetadata | KeepNulls.
            bulkcopy.WriteToServer(sourceData);
            Helpers.VerifyResults(dstConn, dstTable.Name, 3, 2);

            // Verify nulls were kept (not replaced by default values).
            using SqlCommand verifyCmd = new("select col2 from " + dstTable.Name + " where col1 = 1", dstConn);
            object result = verifyCmd.ExecuteScalar();
            Assert.Equal(System.DBNull.Value, result);

            // Second write should reuse cached metadata.
            bulkcopy.WriteToServer(sourceData);
            Helpers.VerifyResults(dstConn, dstTable.Name, 3, 4);
        }
    }
}
