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
    public class CopyMultipleReaders
    {
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsNotAzureServer))]
        public void Test()
        {
            string srcConstr = DataTestUtility.TCPConnectionString;
            string dstConstr = DataTestUtility.TCPConnectionString;
            using (SqlConnection dstConn = new SqlConnection(dstConstr))
            {
                dstConn.Open();
                using Table employees = Table.CreateNorthwindEmployees(dstConn);

                using Table dstTable = new Table(dstConn, "SqlBulkCopyTest_CopyMultipleReaders", "(col1 int, col2 nvarchar(20), col3 nvarchar(10))");

                using (SqlConnection srcConn = new SqlConnection(srcConstr))
                using (SqlCommand srcCmd = srcConn.CreateCommand())
                {
                    srcConn.Open();

                    using (SqlBulkCopy bulkcopy = new SqlBulkCopy(dstConn))
                    {
                        bulkcopy.DestinationTableName = dstTable.Name;
                        srcCmd.CommandText = $"select EmployeeID, LastName from {employees.Name} where LastName < 'E%'";
                        using (DbDataReader reader = srcCmd.ExecuteReader())
                        {
                            bulkcopy.WriteToServer(reader);
                        }
                        Assert.Empty(bulkcopy.ColumnMappings);

                        srcCmd.CommandText = $"select EmployeeID, LastName, FirstName from {employees.Name} where LastName > 'D%'";
                        using (DbDataReader reader = srcCmd.ExecuteReader())
                        {
                            bulkcopy.WriteToServer(reader);
                        }
                        Assert.Empty(bulkcopy.ColumnMappings);

                        srcCmd.CommandText = $"select EmployeeID, FirstName from {employees.Name} where LastName < 'E%'";
                        using (DbDataReader reader = srcCmd.ExecuteReader())
                        {
                            bulkcopy.WriteToServer(reader);
                        }
                        Assert.Empty(bulkcopy.ColumnMappings);

                        Helpers.VerifyResults(dstConn, dstTable.Name, 3, 15);
                    }
                }
            }
        }
    }
}
