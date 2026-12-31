// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Data;
using System.Data.SqlTypes;
using Microsoft.Data.SqlClient.ManualTesting.Tests;
using Microsoft.Data.SqlClient.TestCommon.DatabaseObjects;
using Microsoft.Data.SqlClient.Tests.Common;
using Xunit;

namespace Microsoft.Data.SqlClient.ManualTests.BulkCopy
{
    [Trait("Set", "2")]
    public static class AdjustPrecScaleForBulkCopy
    {
        // @TODO: Split into separate tests.
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup))]
        public static void RunTest()
        {
            using LocalAppContextSwitchesHelper appContextSwitches = new();
            SqlDecimal value = BulkCopySqlDecimalToTable(new SqlDecimal(0), 1, 0, 2, 2);
            Assert.Equal("0.00", value.ToString());

            value = BulkCopySqlDecimalToTable(new SqlDecimal(10.0), 10, 1, 4, 2);
            Assert.Equal("10.00", value.ToString());

            value = BulkCopySqlDecimalToTable(new SqlDecimal(10.00), 7, 2, 2, 0);
            Assert.Equal("10", value.ToString());

            value = BulkCopySqlDecimalToTable(new SqlDecimal(12.345), 5, 3, 3, 1);
            Assert.Equal("12.3", value.ToString());

            value = BulkCopySqlDecimalToTable(new SqlDecimal(123.45), 10, 2, 4, 1);

            bool? truncate = appContextSwitches.TruncateScaledDecimal;
            if (truncate.HasValue && truncate.Value)
            {
                Assert.Equal("123.4", value.ToString());
            }
            else
            {
                Assert.Equal("123.5", value.ToString());
            }

            Assert.Throws<InvalidOperationException>(() => BulkCopySqlDecimalToTable(new SqlDecimal(111.00), 7, 2, 2, 0));
        }

        private static SqlDecimal BulkCopySqlDecimalToTable(
            SqlDecimal decimalValue,
            int sourcePrecision,
            int sourceScale,
            int targetPrecision,
            int targetScale)
        {
            // Arrange
            // - Open connection for creating test table
            string connectionString = DataTestUtility.TCPConnectionString;
            using SqlConnection connection = new SqlConnection(connectionString);
            connection.Open();

            // - Create test table
            string tableColumns = $"(target_column DECIMAL({targetPrecision}, {targetScale}))";
            using Table targetTable = new Table(connection, "bulkcopy_decimaltest", tableColumns);

            SqlDecimal inputValue = SqlDecimal.ConvertToPrecScale(decimalValue, sourcePrecision, sourceScale);

            // - Setup data table to copy to database
            DataTable dt = new DataTable();
            dt.Clear();
            dt.Columns.Add("source_column", typeof(SqlDecimal));

            DataRow row = dt.NewRow();
            row["source_column"] = inputValue;
            dt.Rows.Add(row);

            // Act
            // - Copy data from datatable to database
            using (SqlBulkCopy sbc = new SqlBulkCopy(connectionString, SqlBulkCopyOptions.KeepIdentity))
            {
                sbc.DestinationTableName = targetTable.Name;
                sbc.ColumnMappings.Add("source_column", "target_column");
                sbc.WriteToServer(dt);
            }

            // - Retrieve data from database to verify value
            DataTable resultTable = DataTestUtility.RunQuery(connection, $"select * from {targetTable.Name}");
            return new SqlDecimal((decimal)resultTable.Rows[0][0]);
        }
    }
}
