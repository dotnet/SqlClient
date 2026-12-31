// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Data.Common;
using Microsoft.Data.SqlClient.ManualTesting.Tests;
using Microsoft.Data.SqlClient.TestCommon.DatabaseObjects;
using Microsoft.Data.SqlClient.Tests.Common;
using Xunit;

namespace Microsoft.Data.SqlClient.ManualTests.BulkCopy
{
    [Trait("Set", "2")]
    public class HiddenTargetColumn
    {
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsNotAzureSynapse))]
        public void WriteToServer_CopyToHiddenTargetColumn_ThrowsSqlException()
        {
            // Hidden columns are only discoverable by the catalog-based metadata query.
            using LocalAppContextSwitchesHelper switches = new();
            switches.UseBulkCopyCatalogMetadataDiscovery = true;
            string connectionString = DataTestUtility.TCPConnectionString;

            using (SqlConnection dstConn = new SqlConnection(connectionString))
            {
                dstConn.Open();
                using Table employees = Table.CreateNorthwindEmployees(dstConn);

                // Drops the history table as well as the table itself, in the required order.
                using TemporalTable destinationTable = new(dstConn, "HiddenTargetColumn", "HiddenTargetColumn_History", """
(
    Column1 int primary key not null,
    Column2 nvarchar(10) not null,
    [Employee's First Name] varchar(max) null,
    ValidFrom datetime2 generated always as row start hidden not null,
    ValidTo datetime2 generated always as row end hidden not null,
    period for system_time (ValidFrom, ValidTo)
)
""");

                using (SqlConnection srcConn = new SqlConnection(connectionString))
                using (SqlCommand srcCmd = new SqlCommand($"select top 5 EmployeeID, FirstName, LastName, HireDate, sysdatetime() as CurrentDate from {employees.Name}", srcConn))
                {
                    srcConn.Open();

                    using (DbDataReader reader = srcCmd.ExecuteReader())
                    using (SqlBulkCopy bulkcopy = new SqlBulkCopy(dstConn))
                    {
                        bulkcopy.DestinationTableName = destinationTable.Name;
                        SqlBulkCopyColumnMappingCollection ColumnMappings = bulkcopy.ColumnMappings;

                        ColumnMappings.Add("EmployeeID", "Column1");
                        ColumnMappings.Add("LastName", "Column2");
                        ColumnMappings.Add("FirstName", "Employee's First Name");
                        ColumnMappings.Add("HireDate", "ValidFrom");
                        ColumnMappings.Add("CurrentDate", "ValidTo");

                        SqlException sqlEx = Assert.Throws<SqlException>(() => bulkcopy.WriteToServer(reader));

                        Assert.Equal(13536, sqlEx.Number);
                        Assert.StartsWith("Cannot insert an explicit value into a GENERATED ALWAYS column in table", sqlEx.Message);
                    }
                }
            }
        }
    }
}
