// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Data.Common;
using Microsoft.Data.SqlClient.ManualTesting.Tests;
using Microsoft.Data.SqlClient.TestCommon;
using Microsoft.Data.SqlClient.TestCommon.DatabaseObjects;
using Xunit;

namespace Microsoft.Data.SqlClient.ManualTests.BulkCopy
{
    [Trait("Set", "2")]
    public class Transaction4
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

                using Table dstTable = new Table(dstConn, "SqlBulkCopyTest_Transaction4", "(col1 int, col2 nvarchar(20), col3 nvarchar(10))");

                using (SqlConnection srcConn = new SqlConnection(srcConstr))
                using (SqlCommand srcCmd = new SqlCommand($"select top 5 EmployeeID, LastName, FirstName from {employees.Name}", srcConn))
                {
                    srcConn.Open();

                    using (DbDataReader reader = srcCmd.ExecuteReader())
                    using (SqlConnection conn3 = new SqlConnection(srcConstr))
                    {
                        conn3.Open();
                        // Start a local transaction on the wrong connection.
                        using SqlTransaction myTrans = conn3.BeginTransaction();
                        string errorMsg = SystemDataResourceManager.Instance.SQL_BulkLoadConflictingTransactionOption;
                        AssertUtilities.Throws<ArgumentException>(
                            () => new SqlBulkCopy(dstConn, SqlBulkCopyOptions.UseInternalTransaction, myTrans),
                            exceptionMessage: errorMsg);
                    }
                }
            }
        }
    }
}
