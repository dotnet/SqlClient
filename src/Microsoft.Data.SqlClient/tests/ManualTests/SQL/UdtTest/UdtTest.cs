// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Data;
using System.Data.SqlTypes;
using Microsoft.Samples.SqlServer;
using Xunit;

namespace Microsoft.Data.SqlClient.ManualTesting.Tests
{
    [Trait("Set", "3")]
    public class UdtTest
    {
        private readonly string _connStr;

        public UdtTest()
        {
            _connStr = (new SqlConnectionStringBuilder(DataTestUtility.TCPConnectionString) { InitialCatalog = DataTestUtility.UdtTestDbName }).ConnectionString;
        }

        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.IsUdtTestDatabasePresent), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsNotAzureServer))]
        public void ReaderTest()
        {
            using (SqlConnection conn = new SqlConnection(_connStr))
            {
                conn.Open();

                using (SqlCommand com = new SqlCommand()
                {
                    Connection = conn,
                    CommandText = "select * from TestTable"
                })
                using (SqlDataReader reader = com.ExecuteReader())
                {

                    Utf8String[] expectedValues =
                        {
                        new Utf8String("a"),
                        new Utf8String("is"),
                        new Utf8String("test"),
                        new Utf8String("this")
                    };
                    int currentValue = 0;
                    do
                    {
                        while (reader.Read())
                        {
                            Assert.Equal(1, reader.FieldCount);
                            Assert.Equal(expectedValues[currentValue], reader.GetValue(0));
                            Assert.Equal(expectedValues[currentValue], reader.GetSqlValue(0));

                            currentValue++;
                        }
                    }
                    while (reader.NextResult());

                    Assert.Equal(expectedValues.Length, currentValue);
                }
            }
        }

        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.IsUdtTestDatabasePresent), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsNotAzureServer))]
        public void ExecuteScalarTest()
        {
            using (SqlConnection conn = new SqlConnection(_connStr))
            {
                conn.Open();
                using (SqlCommand com = new SqlCommand()
                {
                    Connection = conn,
                    CommandText = "select * from TestTable"
                })
                {
                    Assert.Equal(new Utf8String("a"), com.ExecuteScalar());
                }
            }
        }

        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.IsUdtTestDatabasePresent), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsNotAzureServer))]
        public void InputParameterTest()
        {
            using (SqlConnection conn = new SqlConnection(_connStr))
            {
                conn.Open();

                using (SqlCommand com = new SqlCommand()
                {
                    Connection = conn,
                    CommandText = "insert into TestTable values (@p);" +
                                  "SELECT * FROM TestTable"
                })
                {
                    SqlParameter p = com.Parameters.Add("@p", SqlDbType.Udt);
                    p.UdtTypeName = "Utf8String";
                    p.Value = new Utf8String("this is an input param test");

                    using (SqlTransaction trans = conn.BeginTransaction())
                    {
                        com.Transaction = trans;
                        using (SqlDataReader reader = com.ExecuteReader())
                        {

                            Utf8String[] expectedValues =
                            {
                                new Utf8String("a"),
                                new Utf8String("is"),
                                new Utf8String("test"),
                                new Utf8String("this"),
                                new Utf8String("this is an input param test")
                            };

                            int currentValue = 0;
                            do
                            {
                                while (reader.Read())
                                {
                                    Assert.Equal(1, reader.FieldCount);
                                    Assert.Equal(expectedValues[currentValue], reader.GetValue(0));
                                    currentValue++;
                                }
                            }
                            while (reader.NextResult());
                            Assert.Equal(expectedValues.Length, currentValue);
                        }
                    }
                }
            }
        }

        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.IsUdtTestDatabasePresent), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsNotAzureServer))]
        public void OutputParameterTest()
        {
            using (SqlConnection conn = new SqlConnection(_connStr))
            {
                conn.Open();

                using (SqlCommand com = new SqlCommand()
                {
                    Connection = conn,
                    CommandText = "UDTTest",
                    CommandType = CommandType.StoredProcedure
                })
                {
                    SqlParameter p = com.Parameters.Add("@value", SqlDbType.Udt);
                    p.UdtTypeName = "Utf8String";
                    p.Direction = ParameterDirection.Output;

                    using (SqlDataReader reader = com.ExecuteReader())
                    {
                        do
                        {
                            while (reader.Read())
                            {
                                Assert.Equal(0, reader.FieldCount);
                            }
                        }
                        while (reader.NextResult());
                    }
                    Assert.Equal(new Utf8String("this is an outparam test"), p.Value);
                }
            }
        }

        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.IsUdtTestDatabasePresent), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsNotAzureServer))]
        public void FillTest()
        {
            using (SqlConnection conn = new SqlConnection(_connStr))
            {
                conn.Open();
                DataSet ds = new DataSet();

                using (SqlDataAdapter adapter = new SqlDataAdapter("select * from TestTable", conn))
                {
                    adapter.Fill(ds);

                    Utf8String[] expectedValues =
                    {
                        new Utf8String("a"),
                        new Utf8String("is"),
                        new Utf8String("test"),
                        new Utf8String("this")
                    };
                    VerifyDataSet(ds, expectedValues);
                }
            }
        }

        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.IsUdtTestDatabasePresent), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsNotAzureServer))]
        public void UpdateTest()
        {
            using (SqlConnection conn = new SqlConnection(_connStr))
            {
                conn.Open();
                DataSet ds = new DataSet();

                using (SqlTransaction trans = conn.BeginTransaction())
                {
                    SqlDataAdapter adapter = new SqlDataAdapter("select * from TestTable", conn);
                    using (SqlCommandBuilder builder = new SqlCommandBuilder(adapter))
                    {
                        adapter.SelectCommand.Transaction = trans;

                        adapter.Fill(ds);

                        ds.Tables[0].Rows[0][0] = new Utf8String("updated");

                        adapter.Update(ds);

                        ds.Reset();

                        adapter.Fill(ds);
                    }
                }

                Utf8String[] expectedValues =
                {
                    new Utf8String("is"),
                    new Utf8String("test"),
                    new Utf8String("this"),
                    new Utf8String("updated")
                };
                VerifyDataSet(ds, expectedValues);
            }
        }

        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.IsUdtTestDatabasePresent), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsNotAzureServer))]
        public void NullTest()
        {
            using (SqlConnection conn = new SqlConnection(_connStr))
            {
                conn.Open();

                using (SqlCommand com = new SqlCommand()
                {
                    Connection = conn,
                    CommandText = "insert into TestTableNull values (@p);" +
                                  "SELECT * FROM TestTableNull"
                })
                {
                    SqlParameter p = com.Parameters.Add("@p", SqlDbType.Udt);
                    p.UdtTypeName = "Utf8String";
                    p.Value = DBNull.Value;

                    bool rerun = false;
                    do
                    {
                        try
                        {
                            using (SqlTransaction trans = conn.BeginTransaction())
                            {
                                com.Transaction = trans;
                                using (SqlDataReader reader = com.ExecuteReader())
                                {
                                    Utf8String[] expectedValues = {
                                        new Utf8String("this"),
                                        new Utf8String("is"),
                                        new Utf8String("a"),
                                        new Utf8String("test")
                                    };

                                    int currentValue = 0;
                                    do
                                    {
                                        while (reader.Read())
                                        {
                                            Assert.Equal(1, reader.FieldCount);
                                            if (currentValue < expectedValues.Length)
                                            {
                                                Assert.Equal(expectedValues[currentValue], reader.GetValue(0));
                                                Assert.Equal(expectedValues[currentValue], reader.GetSqlValue(0));
                                            }
                                            else
                                            {
                                                Assert.Equal(DBNull.Value, reader.GetValue(0));

                                                Utf8String sqlValue = (Utf8String)reader.GetSqlValue(0);
                                                INullable iface = sqlValue as INullable;
                                                Assert.True(iface != null, "Expected interface cast to return a non-null value.");
                                                Assert.True(iface.IsNull, "Expected interface cast to have IsNull==true.");
                                            }

                                            currentValue++;
                                            Assert.True(currentValue <= expectedValues.Length + 1, "Expected to only hit one extra result.");
                                        }
                                    }
                                    while (reader.NextResult());
                                    Assert.Equal(expectedValues.Length + 1, currentValue);
                                    rerun = false;
                                }
                            }
                        }
                        catch (SqlException e)
                        {
                            if (e.Message.Contains("Rerun the transaction"))
                            {
                                rerun = true;
                            }
                            else
                            {
                                throw;
                            }
                        }
                    }
                    while (rerun);
                }
            }
        }

        private void VerifyDataSet(DataSet ds, Utf8String[] expectedValues)
        {
            Assert.Single(ds.Tables);
            Assert.Equal(expectedValues.Length, ds.Tables[0].Rows.Count);
            for (int i = 0; i < ds.Tables[0].Rows.Count; i++)
            {
                Assert.Single(ds.Tables[0].Columns);
                Assert.Equal(expectedValues[i], ds.Tables[0].Rows[i][0]);
            }
        }
    }
}
