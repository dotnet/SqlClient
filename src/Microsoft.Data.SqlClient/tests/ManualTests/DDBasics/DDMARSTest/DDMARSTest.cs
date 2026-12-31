// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using Microsoft.Data.SqlClient.TestCommon;
using Microsoft.Data.SqlClient.TestCommon.DatabaseObjects;
using Xunit;

namespace Microsoft.Data.SqlClient.ManualTesting.Tests
{
    [Trait("Set", "3")]
    public static class DDMARSTest
    {
        // Synapse: The Orders and customer fixtures use enforced primary keys. The customer fixture also
        // uses a multi-row VALUES insert.
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsNotAzureSynapse))]
        public static void TestMain()
        {
            string connstr = (new SqlConnectionStringBuilder(DataTestUtility.TCPConnectionString) { MultipleActiveResultSets = true }).ConnectionString;

            using (var conn = new SqlConnection(connstr))
            {
                conn.Open();
                const int OrderCount = 830;
                using Table orders = Table.CreateNorthwindOrders(conn, rowCount: OrderCount);
                using Table customers = new(conn, "MarsCustomers", "(CustomerID NCHAR(5) PRIMARY KEY)");
                using (SqlCommand seed = new($"INSERT INTO {customers.Name} VALUES (N'C0001'), (N'C0002'), (N'C0003')", conn))
                {
                    seed.ExecuteNonQuery();
                }
                string[] expectedCustomers = { "C0001", "C0002", "C0003" };
                string cmdText1 = $"SELECT * FROM {orders.Name} ORDER BY OrderID; SELECT COUNT(*) FROM {customers.Name}";
                string cmdText2 = $"SELECT CustomerID FROM {customers.Name} ORDER BY CustomerID; SELECT COUNT(*) FROM {orders.Name}";

                using (SqlTransaction tran = conn.BeginTransaction())
                {
                    SqlCommand cmd1 = conn.CreateCommand();
                    cmd1.Transaction = tran;
                    cmd1.CommandText = cmdText1;

                    using (SqlDataReader reader1 = cmd1.ExecuteReader())
                    {

                        SqlCommand cmd2 = conn.CreateCommand();
                        cmd2.Transaction = tran;
                        cmd2.CommandText = cmdText2;

                        using (SqlDataReader reader2 = cmd2.ExecuteReader())
                        {
                            int actualOrderCount = 0;
                            while (reader1.Read())
                            {
                                Assert.True(actualOrderCount < OrderCount, "FAILED: Received more results than expected");
                                AssertUtilities.Equals(
                                    10248 + actualOrderCount,
                                    reader1.GetValue(0),
                                    $"Received wrong value in order query at row {actualOrderCount}");

                                actualOrderCount++;
                            }
                            Assert.Equal(OrderCount, actualOrderCount);
                            reader1.NextResult();
                            reader1.Read();
                            int customerCount = (int)reader1.GetValue(0);

                            int actualCustomerCount = 0;
                            while (reader2.Read())
                            {
                                Assert.True(actualCustomerCount < expectedCustomers.Length, "FAILED: Received more results than expected");
                                AssertUtilities.Equals(
                                    expectedCustomers[actualCustomerCount],
                                    reader2.GetValue(0),
                                    $"Received wrong value in customer query at row {actualCustomerCount}");

                                actualCustomerCount++;
                            }
                            Assert.Equal(expectedCustomers.Length, actualCustomerCount);
                            reader2.NextResult();
                            reader2.Read();
                            int orderCount = (int)reader2.GetValue(0);

                            AssertUtilities.Equals(
                                expectedCustomers.Length,
                                customerCount,
                                "Count query returned incorrect Customer count");
                            AssertUtilities.Equals(
                                OrderCount,
                                orderCount,
                                "Count query returned incorrect Order count");
                        }
                    }

                    cmd1.CommandText = "select @@trancount";
                    int tranCount = (int)cmd1.ExecuteScalar();
                    Assert.True(tranCount == 1, "FAILED: Expected a transaction count of 1, but actually received " + tranCount);

                    tran.Commit();
                }
            }
        }
    }
}
