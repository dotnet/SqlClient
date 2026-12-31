// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Data;
using System.Data.Common;
using Microsoft.Data.SqlClient.ManualTesting.Tests;
using Microsoft.Data.SqlClient.TestCommon.DatabaseObjects;
using Xunit;

namespace Microsoft.Data.SqlClient.ManualTests.BulkCopy
{
    public class Helpers
    {
        /// <summary>Creates three source rows for order-hint mapping and copy scenarios.</summary>
        internal static Table CreateOrderHintSource(SqlConnection connection)
        {
            Table table = new(connection, "OrderHintSource",
                "(CustomerID NCHAR(5) NOT NULL PRIMARY KEY, CompanyName NVARCHAR(40), ContactName NVARCHAR(30))");
            try
            {
                using SqlCommand command = new(
                    $"INSERT INTO {table.Name} VALUES " +
                    "(N'C0001', N'Company A', N'Casey'), (N'C0002', N'Company B', N'Blair'), " +
                    "(N'C0003', N'Company C', N'Alex')", connection);
                command.ExecuteNonQuery();
                return table;
            }
            catch
            {
                table.Dispose();
                throw;
            }
        }

        public static int TryExecute(DbCommand cmd, string strText)
        {
            cmd.CommandText = strText;
            return cmd.ExecuteNonQuery();
        }

        public static bool VerifyResults(DbConnection conn, string dstTable, int expectedColumns, int expectedRows)
        {
            using (DbCommand cmd = conn.CreateCommand())
            {
                cmd.CommandText = "select * from " + dstTable + "; select count(*) from " + dstTable;
                using (DbDataReader reader = cmd.ExecuteReader())
                {
                    int numColumns = reader.FieldCount;
                    reader.NextResult();
                    reader.Read();
                    int numRows = (int)reader[0];
                    reader.Close();

                    Assert.Equal(expectedColumns, numColumns);
                    Assert.Equal(expectedRows, numRows);
                }
            }
            return false;
        }

        public static bool CheckTableRows(DbConnection conn, string table, bool shouldHaveRows)
        {
            string query = "select * from " + table;
            using (DbCommand cmd = conn.CreateCommand())
            {
                cmd.CommandText = query;
                using (DbDataReader reader = cmd.ExecuteReader())
                {
                    Assert.Equal(shouldHaveRows, reader.HasRows);
                }
            }
            return false;
        }
    }
}
