// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Data;
using Microsoft.Data.SqlClient.TestCommon;
using Xunit;

namespace Microsoft.Data.SqlClient.ManualTesting.Tests
{
    [Trait("Set", "3")]
    public static class SqlCommandCompletedTest
    {
        private static readonly string s_connStr = (new SqlConnectionStringBuilder(DataTestUtility.TCPConnectionString) { PacketSize = 512 }).ConnectionString;
        private static int completedHandlerExecuted = 0;

        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup))]
        public static void VerifyStatmentCompletedCalled()
        {
            using SqlConnection conn = new SqlConnection(s_connStr);
            conn.Open();

            using (var cmd = conn.CreateCommand())
            {
                cmd.StatementCompleted += StatementCompletedHandler;

                // - Create temp table
                //   This serves two purposes: 1) to create a test table to use for later
                //   statements, 2) to test that statement completed event does not get fired for a
                //   DDL statement. Because of the second point, this should not be converted to
                //   use DatabaseObjects.Table
                string tempTableName = NameUtilities.GenerateShortName("#scct_stmt");
                cmd.CommandText = $"CREATE TABLE {tempTableName} (c1 INT)";
                cmd.ExecuteNonQuery();

                cmd.CommandText = $"INSERT {tempTableName} VALUES(1)"; //DML (+1)
                cmd.ExecuteScalar();

                cmd.CommandText = $"UPDATE {tempTableName} SET c1=2"; //DML (+1)
                cmd.ExecuteScalar();

                cmd.CommandText = $"SELECT * FROM {tempTableName}"; //DQL (+1)
                cmd.ExecuteScalar();

                cmd.CommandText = $"DELETE FROM {tempTableName}"; //DML (+1)
                cmd.ExecuteScalar();
            }

            // DDL and DQL queries that return DoneRowCount are accounted here.
            Assert.Equal(4, completedHandlerExecuted);
        }

        private static void StatementCompletedHandler(object sender, StatementCompletedEventArgs args)
        {
            // Increment on event pass through
            completedHandlerExecuted++;
        }
    }
}
