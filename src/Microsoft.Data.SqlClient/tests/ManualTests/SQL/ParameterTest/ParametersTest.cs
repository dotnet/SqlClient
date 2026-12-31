// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlTypes;
using System.Threading;
using System.Threading.Tasks;
using Xunit;
using System.Globalization;
using Microsoft.Data.SqlClient.TestCommon;
using Microsoft.Data.SqlClient.Tests.Common;
using Microsoft.Data.SqlClient.TestCommon.DatabaseObjects;



#if !NETFRAMEWORK
using Microsoft.SqlServer.Types;
using Microsoft.Data.SqlClient.Server;
#endif

namespace Microsoft.Data.SqlClient.ManualTesting.Tests
{
    [Trait("Set", "3")]
    public static class ParametersTest
    {
        private static readonly string s_connString = DataTestUtility.TCPConnectionString;

        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup))]
        public static void CodeCoverageSqlClient()
        {
            SqlParameterCollection opc = new SqlCommand().Parameters;

            Assert.True(opc.Count == 0, string.Format("FAILED: Expected count: {0}. Actual count: {1}.", 0, opc.Count));
            Assert.False(((IList)opc).IsReadOnly, "FAILED: Expected collection to NOT be read only.");
            Assert.False(((IList)opc).IsFixedSize, "FAILED: Expected collection to NOT be fixed size.");
            Assert.False(((IList)opc).IsSynchronized, "FAILED: Expected collection to NOT be synchronized.");
            string expectedValue1 = "Object";
            string expectedValue2 = "List`1";
            string actualValue = ((IList)opc).SyncRoot.GetType().Name;
            var msg = string.Format("{0}\nExpected: {1} or {2}\nActual: {3}", "FAILED: Incorrect SyncRoot Name", expectedValue1, expectedValue2, actualValue);
            Assert.True(actualValue.Equals(expectedValue1) || actualValue.Equals(expectedValue2));

            AssertUtilities.Throws<IndexOutOfRangeException>(
                () => _ = opc[0].ParameterName,
                "Invalid index 0 for this SqlParameterCollection with Count=0.");

            AssertUtilities.Throws<IndexOutOfRangeException>(
                () => _ = opc["@p1"].ParameterName,
                "A SqlParameter with ParameterName '@p1' is not contained by this SqlParameterCollection.");

            AssertUtilities.Throws<IndexOutOfRangeException>(
                () => opc["@p1"] = null,
                "A SqlParameter with ParameterName '@p1' is not contained by this SqlParameterCollection.");

            AssertUtilities.Throws<ArgumentNullException>(
                () => opc.Add(null),
                "The SqlParameterCollection only accepts non-null SqlParameter type objects.");

            opc.Add((object)new SqlParameter());
            IEnumerator enm = opc.GetEnumerator();
            Assert.True(enm.MoveNext(), "FAILED: Expected MoveNext to be true");
            Assert.Equal("Parameter1", ((SqlParameter)enm.Current).ParameterName);

            opc.Add(new SqlParameter());
            Assert.Equal("Parameter2", opc[1].ParameterName);

            opc.Add(new SqlParameter(null, null));
            opc.Add(null, SqlDbType.Int, 0, null);
            Assert.Equal("Parameter4", opc["Parameter4"].ParameterName);

            opc.Add(new SqlParameter("Parameter5", SqlDbType.NVarChar, 20));
            opc.Add(new SqlParameter(null, SqlDbType.NVarChar, 20, "a"));
            opc.RemoveAt(opc[3].ParameterName);
            Assert.Equal(-1, opc.IndexOf(null));

            SqlParameter p = opc[0];

            AssertUtilities.Throws<ArgumentException>(
                () => opc.Add((object)p),
                "The SqlParameter is already contained by another SqlParameterCollection.");

            AssertUtilities.Throws<ArgumentException>(
                () => new SqlCommand().Parameters.Add(p),
                "The SqlParameter is already contained by another SqlParameterCollection.");

            AssertUtilities.Throws<ArgumentNullException>(
                () => opc.Remove(null),
                "The SqlParameterCollection only accepts non-null SqlParameter type objects.");

            string pname = p.ParameterName;
            p.ParameterName = pname;
            p.ParameterName = pname.ToUpper();
            p.ParameterName = pname.ToLower();
            p.ParameterName = "@p1";
            p.ParameterName = pname;

            opc.Clear();
            opc.Add(p);

            opc.Clear();
            opc.AddWithValue("@p1", null);

            Assert.Equal(-1, opc.IndexOf(p.ParameterName));

            opc[0] = p;
            Assert.Equal(0, opc.IndexOf(p.ParameterName));

            Assert.True(opc.Contains(p.ParameterName), "FAILED: Expected collection to contain provided parameter.");
            Assert.True(opc.Contains(opc[0]), "FAILED: Expected collection to contain provided parameter.");

            opc[0] = p;
            opc[p.ParameterName] = new SqlParameter(p.ParameterName, null);
            opc[p.ParameterName] = new SqlParameter();
            opc.RemoveAt(0);

            new SqlCommand().Parameters.Clear();
            new SqlCommand().Parameters.CopyTo(new object[0], 0);
            Assert.False(new SqlCommand().Parameters.GetEnumerator().MoveNext(), "FAILED: Expected MoveNext to be false");

            AssertUtilities.Throws<InvalidCastException>(
                () => new SqlCommand().Parameters.Add(0),
                "The SqlParameterCollection only accepts non-null Microsoft.Data.SqlClient.SqlParameter type objects, not System.Int32 objects.");

            AssertUtilities.Throws<InvalidCastException>(
                () => new SqlCommand().Parameters.Insert(0, 0),
                "The SqlParameterCollection only accepts non-null Microsoft.Data.SqlClient.SqlParameter type objects, not System.Int32 objects.");

            AssertUtilities.Throws<InvalidCastException>(
                () => new SqlCommand().Parameters.Remove(0),
                "The SqlParameterCollection only accepts non-null Microsoft.Data.SqlClient.SqlParameter type objects, not System.Int32 objects.");

            AssertUtilities.Throws<ArgumentException>(
                () => new SqlCommand().Parameters.Remove(new SqlParameter()),
                "Attempted to remove an SqlParameter that is not contained by this SqlParameterCollection.");
        }

        // TODO Synapse: Parse error at line: 1, column: 12: Incorrect syntax near 'IF'.
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsNotAzureSynapse))]
        public static void Test_Copy_SqlParameter()
        {
            using var conn = new SqlConnection(s_connString);
            conn.Open();

            using Table binTable = new(conn, "#tmp", "(BinValue binary(16) null)");

            using var dt = new DataTable("SourceDataTable");
            dt.Columns.Add("SourceBinValue", typeof(byte[]));

            dt.Rows.Add(Guid.NewGuid().ToByteArray());
            dt.Rows.Add(DBNull.Value);

            using var cmdInsert = new SqlCommand
            {
                UpdatedRowSource = UpdateRowSource.None,
                Connection = conn,

                CommandText = $"INSERT {binTable.Name} (BinValue) VALUES (@BinValue)"
            };
            cmdInsert.Parameters.Add("@BinValue", SqlDbType.Binary, 16, "SourceBinValue");

            using var da = new SqlDataAdapter
            {
                InsertCommand = cmdInsert,
                UpdateBatchSize = 2,
                AcceptChangesDuringUpdate = false
            };
            da.Update(dt);
        }

        // Synapse: The customer fixture uses an enforced primary key and a multi-row VALUES insert.
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsNotAzureSynapse))]
        public static void Test_SqlParameter_Constructor()
        {
            using var conn = new SqlConnection(s_connString);
            conn.Open();
            using Table customers = new(conn, "ParameterCustomers", "(CustomerID NCHAR(5) PRIMARY KEY, ContactTitle NVARCHAR(30))");
            using (SqlCommand seed = new($"INSERT INTO {customers.Name} VALUES (N'C0001', N'Owner'), (N'C0002', N'Buyer')", conn))
            {
                seed.ExecuteNonQuery();
            }
            using var dataTable = new DataTable();
            using var adapter = new SqlDataAdapter
            {
                SelectCommand = new SqlCommand($"SELECT CustomerID, ContactTitle FROM {customers.Name} WHERE ContactTitle = @ContactTitle", conn)
            };
            var selectParam = new SqlParameter("@ContactTitle", SqlDbType.NVarChar, 30, ParameterDirection.Input, true, 0, 0, "ContactTitle", DataRowVersion.Current, "Owner");
            adapter.SelectCommand.Parameters.Add(selectParam);

            adapter.UpdateCommand = new SqlCommand($"UPDATE {customers.Name} SET ContactTitle = @ContactTitle WHERE CustomerID = @CustomerID", conn);
            var titleParam = new SqlParameter("@ContactTitle", SqlDbType.NVarChar, 30, ParameterDirection.Input, true, 0, 0, "ContactTitle", DataRowVersion.Current, null);
            var idParam = new SqlParameter("@CustomerID", SqlDbType.NChar, 5, ParameterDirection.Input, false, 0, 0, "CustomerID", DataRowVersion.Current, null);
            adapter.UpdateCommand.Parameters.Add(titleParam);
            adapter.UpdateCommand.Parameters.Add(idParam);

            adapter.Fill(dataTable);
            object titleData = dataTable.Rows[0]["ContactTitle"];
            Assert.Equal("Owner", (string)titleData);

            dataTable.Rows[0]["ContactTitle"] = "Test Data";
            Assert.Equal(1, adapter.Update(dataTable));
            dataTable.Clear();
            selectParam.Value = "Test Data";
            adapter.Fill(dataTable);
            Assert.Single(dataTable.Rows);
            Assert.Equal("C0001", dataTable.Rows[0]["CustomerID"]);
            Assert.Equal("Test Data", dataTable.Rows[0]["ContactTitle"]);
        }

        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup))]
        public static void Test_WithEnumValue_ShouldInferToUnderlyingType()
        {
            using var conn = new SqlConnection(s_connString);
            conn.Open();
            using var cmd = new SqlCommand("select @input", conn);
            cmd.Parameters.AddWithValue("@input", MyEnum.B);
            object value = cmd.ExecuteScalar();
            Assert.Equal(MyEnum.B, (MyEnum)value);
        }

        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup))]
        public static void Test_WithOutputEnumParameter_ShouldReturnEnum()
        {
            using var conn = new SqlConnection(s_connString);
            conn.Open();
            using var cmd = new SqlCommand("set @output = @input", conn);
            cmd.Parameters.AddWithValue("@input", MyEnum.B);
            SqlParameter outputParam = cmd.CreateParameter();
            outputParam.ParameterName = "@output";
            outputParam.DbType = DbType.Int32;
            outputParam.Direction = ParameterDirection.Output;
            cmd.Parameters.Add(outputParam);
            cmd.ExecuteNonQuery();
            Assert.Equal(MyEnum.B, (MyEnum)outputParam.Value);
        }

        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup))]
        public static void Test_WithDecimalValue_ShouldReturnDecimal()
        {
            using var conn = new SqlConnection(s_connString);
            conn.Open();
            using var cmd = new SqlCommand("select @foo", conn);
            cmd.Parameters.AddWithValue("@foo", new SqlDecimal(0.5));
            var result = (decimal)cmd.ExecuteScalar();
            Assert.Equal((decimal)0.5, result);
        }

        // Synapse: Unsupported parameter type found while parsing RPC request. The request has been terminated.
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsNotAzureSynapse))]
        public static void Test_WithGuidValue_ShouldReturnGuid()
        {
            using var conn = new SqlConnection(s_connString);
            conn.Open();
            var expectedGuid = Guid.NewGuid();
            using var cmd = new SqlCommand("select @input", conn);
            cmd.Parameters.AddWithValue("@input", expectedGuid);

            var result = cmd.ExecuteScalar();
            Assert.Equal(expectedGuid, (Guid)result);

            cmd.Parameters[0].Value = new SqlGuid(expectedGuid);
            result = cmd.ExecuteScalar();
            Assert.Equal(expectedGuid, (Guid)result);

            cmd.Parameters[0].Value = SqlGuid.Null;
            result = cmd.ExecuteScalar();
            Assert.Equal(DBNull.Value, result);
        }

        // Synapse: Parse error at line: 1, column: 8: Incorrect syntax near 'TYPE'.
        [Trait("category", "flaky")]
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsNotAzureSynapse))]
        public static void TestParametersWithDatatablesTVPInsert()
        {
            int x = 4, y = 5;

            using DataTable table = new()
            {
                Columns = { { "x", typeof(int) }, { "y", typeof(int) } },
                Rows = { { x, y } }
            };

            using SqlConnection connection = DataTestUtility.CreateConnection();
            connection.Open();

            using UserDefinedType udtCoordPair = new(connection, "Type", "TABLE (x INT, y INT)");
            using Table tableCoordPair = new(connection, "Table", "(x INT, y INT)");
            using StoredProcedure spInsertCoordPair = new(connection, "Proc", $"@TVP {udtCoordPair.Name} READONLY AS " +
                $"SET NOCOUNT ON INSERT INTO {tableCoordPair.Name}(x, y) SELECT * FROM @TVP");

            using SqlCommand cmd = connection.CreateCommand();
            // Update Data Using TVPs
            cmd.CommandText = spInsertCoordPair.Name;
            cmd.CommandType = CommandType.StoredProcedure;

            SqlParameter parameter = cmd.Parameters.AddWithValue("@TVP", table);
            parameter.TypeName = udtCoordPair.Name;

            cmd.ExecuteNonQuery();

            // Verify if the data was updated
            cmd.CommandText = $"select * from {tableCoordPair.Name}";
            cmd.CommandType = CommandType.Text;
            using SqlDataReader reader = cmd.ExecuteReader();
            using DataTable dbData = new();
            dbData.Load(reader);
            Assert.Equal(1, dbData.Rows.Count);
            Assert.Equal(x, dbData.Rows[0][0]);
            Assert.Equal(y, dbData.Rows[0][1]);
        }

#if !NETFRAMEWORK
        // Synapse: Parse error at line: 1, column: 8: Incorrect syntax near 'TYPE'.
        [Trait("category", "flaky")]
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsNotAzureSynapse))]
        public static void TestParametersWithSqlRecordsTVPInsert()
        {
            SqlGeography geog = SqlGeography.Point(43, -81, 4326);

            SqlMetaData[] metadata = new SqlMetaData[]
            {
                new SqlMetaData("Id", SqlDbType.UniqueIdentifier),
                new SqlMetaData("geom", SqlDbType.Udt, typeof(SqlGeography), "Geography")
            };

            SqlDataRecord record1 = new SqlDataRecord(metadata);
            record1.SetValues(Guid.NewGuid(), geog);

            SqlDataRecord record2 = new SqlDataRecord(metadata);
            record2.SetValues(Guid.NewGuid(), geog);

            IList<SqlDataRecord> featureInserts = new List<SqlDataRecord>
            {
                record1,
                record2,
            };

            using SqlConnection connection = DataTestUtility.CreateConnection();
            connection.Open();

            using UserDefinedType udtGeographyTable = new(connection, "Type", "TABLE ([Id] [uniqueidentifier] NULL, [geom] [geography] NULL)");
            using StoredProcedure spSelectFromTvp = new(connection, "Proc", $"@newRoads as {udtGeographyTable.Name} READONLY AS SELECT * FROM @newRoads");

            using SqlCommand cmd = connection.CreateCommand();

            // Update Data Using TVPs
            cmd.CommandText = spSelectFromTvp.Name;
            cmd.CommandType = CommandType.StoredProcedure;

            SqlParameter param = new SqlParameter("@newRoads", SqlDbType.Structured);
            param.Value = featureInserts;
            param.TypeName = udtGeographyTable.Name;

            cmd.Parameters.Add(param);

            using var reader = cmd.ExecuteReader();

            Assert.True(reader.HasRows);

            int count = 0;
            while (reader.Read())
            {
                Assert.NotNull(reader[0]);
                Assert.NotNull(reader[1]);
                count++;
            }

            Assert.Equal(2, count);
        }

        [Trait("category", "flaky")]
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsNotAzureSynapse))]
        public static void TestDateOnlyTVPDataTable_CommandSP()
        {
            using SqlConnection connection = new(s_connString);

            connection.Open();

            using UserDefinedType udtTableType = new(connection, "UDTTTestDateOnlyTVP", "TABLE ([DateColumn] date NULL, [TimeColumn] time NULL)");
            using StoredProcedure storedProcedure = new(connection, "spTestDateOnlyTVP", $"(@dates {udtTableType.Name} READONLY) AS SELECT COUNT(*) FROM @dates");
            using SqlCommand cmd = connection.CreateCommand();

            cmd.CommandText = storedProcedure.Name;
            cmd.CommandType = CommandType.StoredProcedure;

            DataTable dtTest = new();
            dtTest.Columns.Add(new DataColumn("DateColumn", typeof(DateOnly)));
            dtTest.Columns.Add(new DataColumn("TimeColumn", typeof(TimeOnly)));

            DataRow dataRow = dtTest.NewRow();
            dataRow["DateColumn"] = new DateOnly(2023, 11, 15);
            dataRow["TimeColumn"] = new TimeOnly(12, 30, 45);
            dtTest.Rows.Add(dataRow);

            cmd.Parameters.Add(new SqlParameter
            {
                ParameterName = "@dates",
                SqlDbType = SqlDbType.Structured,
                TypeName = udtTableType.Name,
                Value = dtTest,
            });

            cmd.ExecuteNonQuery();
        }

        [Trait("category", "flaky")]
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsNotAzureSynapse))]
        public static void TestDateOnlyTVPSqlDataRecord_CommandSP()
        {
            using SqlConnection connection = new(s_connString);

            connection.Open();

            using UserDefinedType udtTableType = new(connection, "UDTTTestDateOnlySqlDataRecordTVP", "TABLE ([DateColumn] date NULL, [TimeColumn] time NULL)");
            using StoredProcedure storedProcedure = new(connection, "spTestDateOnlySqlDataRecordTVP", $"(@dates {udtTableType.Name} READONLY) AS SELECT COUNT(*) FROM @dates");
            using SqlCommand cmd = connection.CreateCommand();

            cmd.CommandText = storedProcedure.Name;
            cmd.CommandType = CommandType.StoredProcedure;

            SqlMetaData[] metadata = new SqlMetaData[]
            {
                    new SqlMetaData("DateColumn", SqlDbType.Date),
                    new SqlMetaData("TimeColumn", SqlDbType.Time)
            };

            SqlDataRecord record1 = new SqlDataRecord(metadata);
            record1.SetValues(new DateOnly(2023, 11, 15), new TimeOnly(12, 30, 45));

            SqlDataRecord record2 = new SqlDataRecord(metadata);
            record2.SetValues(new DateOnly(2025, 11, 15), new TimeOnly(13, 31, 46));

            IList<SqlDataRecord> featureInserts = new List<SqlDataRecord>
                    {
                        record1,
                        record2,
                    };

            cmd.Parameters.Add(new SqlParameter
            {
                ParameterName = "@dates",
                SqlDbType = SqlDbType.Structured,
                TypeName = udtTableType.Name,
                Value = featureInserts,
            });

            using var reader = cmd.ExecuteReader();

            Assert.True(reader.HasRows);

            int count = 0;
            while (reader.Read())
            {
                Assert.NotNull(reader[0]);
                count++;
            }

            Assert.Equal(1, count);
        }
#endif

        #region Scaled Decimal Parameter & TVP Test
        [ConditionalTheory(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup))]
        [InlineData("CAST(1.0 as decimal(38, 37))", "1.0000000000000000000000000000")]
        [InlineData("CAST(7.1234567890123456789012345678 as decimal(38, 35))", "7.1234567890123456789012345678")]
        [InlineData("CAST(-7.1234567890123456789012345678 as decimal(38, 35))", "-7.1234567890123456789012345678")]
        [InlineData("CAST(-0.1234567890123456789012345678 as decimal(38, 35))", "-0.1234567890123456789012345678")]
        [InlineData("CAST(4210862852.86 as decimal(38, 20))", "4210862852.860000000000000000")]
        [InlineData("CAST(0 as decimal(38, 36))", "0.0000000000000000000000000000")]
        [InlineData("CAST(79228162514264337593543950335 as decimal(38, 9))", "79228162514264337593543950335")]
        [InlineData("CAST(-79228162514264337593543950335 as decimal(38, 9))", "-79228162514264337593543950335")]
        [InlineData("CAST(0.4210862852 as decimal(38, 38))", "0.4210862852000000000000000000")]
        [InlineData("CAST(0.1234567890123456789012345678 as decimal(38, 38))", "0.1234567890123456789012345678")]
        [InlineData("CAST(249454727.14678312032280248320 as decimal(38, 20))", "249454727.14678312032280248320")]
        [InlineData("CAST(3961408124790879675.7769715711 as decimal(38, 10))", "3961408124790879675.7769715711")]
        [InlineData("CAST(3961408124790879675776971571.1 as decimal(38, 1))", "3961408124790879675776971571.1")]
        [InlineData("CAST(79228162514264337593543950335 as decimal(38, 0))", "79228162514264337593543950335")]
        [InlineData("CAST(-79228162514264337593543950335 as decimal(38, 0))", "-79228162514264337593543950335")]
        [InlineData("CAST(0.0000000000000000000000000001 as decimal(38, 38))", "0.0000000000000000000000000001")]
        [InlineData("CAST(-0.0000000000000000000000000001 as decimal(38, 38))", "-0.0000000000000000000000000001")]
        public static void SqlDecimalConvertToDecimal_TestInRange(string sqlDecimalValue, string expectedDecimalValue)
        {
            using SqlConnection cnn = new(s_connString);
            cnn.Open();
            using SqlCommand cmd = new($"SELECT {sqlDecimalValue} val");
            cmd.Connection = cnn;
            using SqlDataReader rdr = cmd.ExecuteReader();
            Assert.True(rdr.Read(), "SqlDataReader must have a value");
            decimal returnValue = rdr.GetDecimal(0);
            Assert.Equal(expectedDecimalValue, returnValue.ToString(CultureInfo.InvariantCulture));
        }

        [ConditionalTheory(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup))]
        [InlineData("CAST(7.9999999999999999999999999999 as decimal(38, 35))")]
        [InlineData("CAST(8.1234567890123456789012345678 as decimal(38, 35))")]
        [InlineData("CAST(-8.1234567890123456789012345678 as decimal(38, 35))")]
        [InlineData("CAST(123456789012345678901234567890 as decimal(38, 0))")]
        [InlineData("CAST(7922816251426433759354395.9999 as decimal(38, 8))")]
        [InlineData("CAST(-7922816251426433759354395.9999 as decimal(38, 8))")]
        [InlineData("CAST(0.123456789012345678901234567890 as decimal(38, 36))")]
        public static void SqlDecimalConvertToDecimal_TestOutOfRange(string sqlDecimalValue)
        {
            using SqlConnection cnn = new(s_connString);
            cnn.Open();
            using SqlCommand cmd = new($"SELECT {sqlDecimalValue} val");
            cmd.Connection = cnn;
            using SqlDataReader rdr = cmd.ExecuteReader();
            Assert.True(rdr.Read(), "SqlDataReader must have a value");
            Assert.Throws<OverflowException>(() => rdr.GetDecimal(0));
        }

        public static TheoryData<string, bool> TestScaledDecimalParameter_Data
        {
            get
            {
                TheoryData<string, bool> result = new();
                foreach (string connectionString in DataTestUtility.ConnectionStrings)
                {
                    result.Add(connectionString, false); // Truncate scaled decimal disabled
                    result.Add(connectionString, true);  // Truncate scaled decimal enabled
                }

                return result;
            }
        }

        // Enumeration is disabled to prevent generating empty test set when connection strings are not setup.
        [ConditionalTheory(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup))]
        [MemberData(nameof(TestScaledDecimalParameter_Data), DisableDiscoveryEnumeration = true)]
        public static void TestScaledDecimalParameter_CommandInsert(string connectionString, bool truncateScaledDecimal)
        {
            using LocalAppContextSwitchesHelper appContextSwitchesHelper = new();

            using SqlConnection connection = new(connectionString);
            connection.Open();

            using Table decimalTable = new(connection, "TestDecimalParameterCMD", "(Id INT, Value Decimal(38, 2))");

            using (SqlCommand cmd = connection.CreateCommand())
            {
                appContextSwitchesHelper.TruncateScaledDecimal = truncateScaledDecimal;

                var p = new SqlParameter("@Value", null)
                {
                    Precision = 18,
                    Scale = 2
                };
                cmd.Parameters.Add(p);
                for (int i = 0; i < s_testValues.Length; i++)
                {
                    p.Value = s_testValues[i];
                    cmd.CommandText = $"INSERT INTO {decimalTable.Name} (Id, [Value]) VALUES({i}, @Value)";
                    cmd.ExecuteNonQuery();
                }
            }
            Assert.True(ValidateInsertedValues(connection, decimalTable.Name, truncateScaledDecimal), $"Invalid test happened with connection string [{connection.ConnectionString}]");
        }

        /// <summary>
        /// CLR and SQL zero values with different representations must round-trip into decimal(p,p) columns.
        /// One async case covers command execution parity; scale boundaries use the shared synchronous conversion.
        /// </summary>
        [ConditionalTheory(typeof(DataTestUtility), nameof(DataTestUtility.IsTCPConnStringSetup))]
        [InlineData(1, false)]
        [InlineData(2, false)]
        [InlineData(3, false)]
        [InlineData(3, true)]
        [InlineData(28, false)]
        [InlineData(29, false)]
        [InlineData(38, false)]
        public static async Task ZeroDecimalParameter_CommandInsert(byte scale, bool useAsync)
        {
            using SqlConnection connection = DataTestUtility.CreateConnection();
            if (useAsync)
            {
                await connection.OpenAsync();
            }
            else
            {
                connection.Open();
            }

            using Table table = new(connection, "ZeroDecimalParameter", $"([Value] decimal({scale},{scale}))");
            using SqlCommand command = new(
                $"INSERT INTO {table.Name} ([Value]) OUTPUT INSERTED.[Value] VALUES (@Value)", connection);
            SqlParameter parameter = command.Parameters.Add("@Value", SqlDbType.Decimal);
            parameter.Precision = scale;
            parameter.Scale = scale;

            foreach (object value in new object[]
            {
                0m, 0.0m, 0.000m, new decimal(0, 0, 0, true, 0),
                new SqlDecimal(0m), new SqlDecimal(0.000m),
                new SqlDecimal(new decimal(0, 0, 0, true, 0)),
                new SqlDecimal(38, scale, true, 0, 0, 0, 0),
                new SqlDecimal(38, scale, false, 0, 0, 0, 0)
            })
            {
                parameter.Value = value;
                using SqlDataReader reader = useAsync
                    ? await command.ExecuteReaderAsync()
                    : command.ExecuteReader();
                Assert.True(useAsync ? await reader.ReadAsync() : reader.Read());
                SqlDecimal actual = reader.GetSqlDecimal(0);
                Assert.Equal(scale, actual.Precision);
                Assert.Equal(scale, actual.Scale);
                Assert.Equal(0, actual.CompareTo(new SqlDecimal(0)));
            }
        }

        /// <summary>
        /// Correcting zero precision must not allow nonzero values that exceed the parameter precision.
        /// Both command APIs must surface the same exception, including when the async result is awaited.
        /// </summary>
        [ConditionalTheory(typeof(DataTestUtility), nameof(DataTestUtility.IsTCPConnStringSetup))]
        [InlineData(false)]
        [InlineData(true)]
        public static async Task DecimalParameter_RejectsInsufficientPrecision(bool useAsync)
        {
            using SqlConnection connection = DataTestUtility.CreateConnection();
            if (useAsync)
            {
                await connection.OpenAsync();
            }
            else
            {
                connection.Open();
            }

            using SqlCommand command = new("SELECT @Value", connection);
            SqlParameter parameter = command.Parameters.Add("@Value", SqlDbType.Decimal);
            parameter.Precision = 3;
            parameter.Scale = 3;
            foreach (object value in new object[] { 1m, -1m, new SqlDecimal(1m), new SqlDecimal(-1m) })
            {
                parameter.Value = value;
                if (useAsync)
                {
                    await Assert.ThrowsAsync<ArgumentException>(() => command.ExecuteNonQueryAsync());
                }
                else
                {
                    Assert.Throws<ArgumentException>(() => command.ExecuteNonQuery());
                }
            }
        }

        /// <summary>
        /// Large decimal values must still round-trip after rescaling beyond the CLR decimal capacity.
        /// </summary>
        [ConditionalTheory(typeof(DataTestUtility), nameof(DataTestUtility.IsTCPConnStringSetup))]
        [InlineData(false)]
        [InlineData(true)]
        public static async Task TestOutOfRangeDecimalParameter_CommandSelect(bool useAsync)
        {
            using SqlConnection connection = DataTestUtility.CreateConnection();
            if (useAsync)
            {
                await connection.OpenAsync();
            }
            else
            {
                connection.Open();
            }
            using SqlCommand cmd = new("SELECT @Value", connection);
            // A System.Decimal value has a maximum precision of 29 digits. We specify a Precision of 38 and a Scale of 2 in order
            // to prove that the client can change the scale and precision of the decimal value in ways which System.Decimal doesn't
            // intrinsically support.
            SqlParameter p = new("@Value", decimal.MaxValue)
            {
                Precision = 38,
                Scale = 2
            };

            cmd.Parameters.Add(p);

            using SqlDataReader reader = useAsync
                ? await cmd.ExecuteReaderAsync()
                : cmd.ExecuteReader();

            Assert.True(useAsync ? await reader.ReadAsync() : reader.Read());
            // Read the original value back as a SqlDecimal, with matching scale and precision.
            SqlDecimal roundtrippedDecimal = reader.GetSqlDecimal(0);

            Assert.Equal(38, roundtrippedDecimal.Precision);
            Assert.Equal(2, roundtrippedDecimal.Scale);
            Assert.Throws<OverflowException>(() => roundtrippedDecimal.Value);
            Assert.Equal($"{decimal.MaxValue}.00", roundtrippedDecimal.ToString());
        }

        // Enumeration is disabled to prevent generating empty test set when connection strings are not setup.
        [ConditionalTheory(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup))]
        [MemberData(nameof(TestScaledDecimalParameter_Data), DisableDiscoveryEnumeration = true)]
        public static void TestScaledDecimalParameter_BulkCopy(string connectionString, bool truncateScaledDecimal)
        {
            using LocalAppContextSwitchesHelper appContextSwitchesHelper = new();

            using SqlConnection connection = new(connectionString);
            connection.Open();

            using Table decimalTable = new(connection, "TestDecimalParameterCMD", "(Id INT, Value Decimal(38, 2))");

            using (SqlBulkCopy bulkCopy = new(connection))
            {
                using DataTable table = new(decimalTable.Name);
                table.Columns.Add("Id", typeof(int));
                table.Columns.Add("Value", typeof(decimal));
                for (int i = 0; i < s_testValues.Length; i++)
                {
                    DataRow newRow = table.NewRow();
                    newRow["Id"] = i;
                    newRow["Value"] = s_testValues[i];
                    table.Rows.Add(newRow);
                }

                bulkCopy.DestinationTableName = decimalTable.Name;
                appContextSwitchesHelper.TruncateScaledDecimal = truncateScaledDecimal;
                bulkCopy.WriteToServer(table);
            }
            Assert.True(ValidateInsertedValues(connection, decimalTable.Name, truncateScaledDecimal), $"Invalid test happened with connection string [{connection.ConnectionString}]");
        }

        // Synapse: Parse error at line: 2, column: 8: Incorrect syntax near 'TYPE'.
        // Enumeration is disabled to prevent generating empty test set when connection strings are not setup.
        [Trait("category", "flaky")]
        [ConditionalTheory(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsNotAzureSynapse))]
        [MemberData(nameof(TestScaledDecimalParameter_Data), DisableDiscoveryEnumeration = true)]
        public static void TestScaledDecimalTVP_CommandSP(string connectionString, bool truncateScaledDecimal)
        {
            using LocalAppContextSwitchesHelper appContextSwitchesHelper = new();

            using SqlConnection connection = new(connectionString);
            connection.Open();

            using Table decimalTable = new(connection, "TestDecimalParameterBC", "(Id INT, Value Decimal(38, 2))");
            using UserDefinedType udtDecimal = new(connection, "UDTTTestDecimalParameterBC", "TABLE (Id INT, Value Decimal(38, 2))");
            using StoredProcedure insertDecimalSp = new(connection, "spTestDecimalParameterBC",
                $"(@tvp {udtDecimal.Name} READONLY) AS \n INSERT INTO {decimalTable.Name} (Id, Value) SELECT * FROM @tvp ORDER BY Id");

            using (SqlCommand cmd = connection.CreateCommand())
            {
                var p = new SqlParameter("@tvp", SqlDbType.Structured)
                {
                    TypeName = udtDecimal.Name
                };
                cmd.CommandText = insertDecimalSp.Name;
                cmd.CommandType = CommandType.StoredProcedure;
                cmd.Parameters.Add(p);

                DataTable table = new(decimalTable.Name);
                table.Columns.Add("Id", typeof(int));
                table.Columns.Add("Value", typeof(decimal));
                for (int i = 0; i < s_testValues.Length; i++)
                {
                    DataRow newRow = table.NewRow();
                    newRow["Id"] = i;
                    newRow["Value"] = s_testValues[i];
                    table.Rows.Add(newRow);
                }
                p.Value = table;
                appContextSwitchesHelper.TruncateScaledDecimal = truncateScaledDecimal;
                cmd.ExecuteNonQuery();
            }
            // TVP always rounds data without attention to the configuration.
            Assert.True(ValidateInsertedValues(connection, decimalTable.Name, false && truncateScaledDecimal), $"Invalid test happened with connection string [{connection.ConnectionString}]");
        }

        #region Decimal parameter test setup
        private static readonly decimal[] s_testValues = new[] { 4210862852.8600000000_0000000000m, 19.1560m, 19.1550m, 19.1549m };
        private static readonly decimal[] s_expectedRoundedValues = new[] { 4210862852.86m, 19.16m, 19.16m, 19.15m };
        private static readonly decimal[] s_expectedTruncatedValues = new[] { 4210862852.86m, 19.15m, 19.15m, 19.15m };
        private const string TruncateDecimalSwitch = "Switch.Microsoft.Data.SqlClient.TruncateScaledDecimal";

        private static bool ValidateInsertedValues(SqlConnection connection, string tableName, bool truncateScaledDecimal)
        {
            bool exceptionHit;
            decimal[] expectedValues = truncateScaledDecimal ? s_expectedTruncatedValues : s_expectedRoundedValues;

            try
            {
                using (SqlCommand cmd = connection.CreateCommand())
                {
                    // Verify if the data was as same as our expectation.
                    cmd.CommandText = $"SELECT [Value] FROM {tableName} ORDER BY Id ASC";
                    cmd.CommandType = CommandType.Text;
                    using SqlDataReader reader = cmd.ExecuteReader();
                    using DataTable dbData = new();
                    dbData.Load(reader);
                    Assert.Equal(expectedValues.Length, dbData.Rows.Count);
                    for (int i = 0; i < expectedValues.Length; i++)
                    {
                        Assert.Equal(expectedValues[i], dbData.Rows[i][0]);
                    }
                }
                exceptionHit = false;
            }
            catch
            {
                exceptionHit = true;
            }
            return !exceptionHit;
        }

        #endregion
        #endregion

        private enum MyEnum
        {
            A = 1,
            B = 2
        }

        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup))]
        private static void EnableOptimizedParameterBinding_ParametersAreUsedByName()
        {
            int firstInput = 1;
            int secondInput = 2;
            using var connection = DataTestUtility.CreateConnection();
            connection.Open();

            using var command = new SqlCommand("SELECT @Second, @First", connection);
            command.EnableOptimizedParameterBinding = true;
            command.Parameters.AddWithValue("@First", firstInput);
            command.Parameters.AddWithValue("@Second", secondInput);

            using SqlDataReader reader = command.ExecuteReader();
            reader.Read();

            int firstOutput = reader.GetInt32(0);
            int secondOutput = reader.GetInt32(1);

            Assert.Equal(firstInput, secondOutput);
            Assert.Equal(secondInput, firstOutput);
        }

        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup))]
        private static void EnableOptimizedParameterBinding_NamesMustMatch()
        {
            using var connection = DataTestUtility.CreateConnection();
            connection.Open();

            using var command = new SqlCommand("SELECT @DoesNotExist", connection);
            command.EnableOptimizedParameterBinding = true;
            command.Parameters.AddWithValue("@Exists", 1);

            SqlException sqlException = null;
            try
            {
                command.ExecuteNonQuery();
            }
            catch (SqlException sqlEx)
            {
                sqlException = sqlEx;
            }

            Assert.NotNull(sqlException);
            Assert.Contains("Must declare the scalar variable", sqlException.Message);
            Assert.Contains("@DoesNotExist", sqlException.Message);
        }

        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup))]
        private static void EnableOptimizedParameterBinding_AllNamesMustBeDeclared()
        {
            using var connection = DataTestUtility.CreateConnection();
            connection.Open();

            using var command = new SqlCommand("SELECT @Exists, @DoesNotExist", connection);
            command.EnableOptimizedParameterBinding = true;
            command.Parameters.AddWithValue("@Exists", 1);

            SqlException sqlException = null;
            try
            {
                command.ExecuteNonQuery();
            }
            catch (SqlException sqlEx)
            {
                sqlException = sqlEx;
            }

            Assert.NotNull(sqlException);
            Assert.Contains("Must declare the scalar variable", sqlException.Message);
            Assert.Contains("@DoesNotExist", sqlException.Message);
        }

        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup))]
        private static void EnableOptimizedParameterBinding_NamesCanBeReUsed()
        {
            int firstInput = 1;
            int secondInput = 2;
            int thirdInput = 3;

            using var connection = DataTestUtility.CreateConnection();
            connection.Open();

            using var command = new SqlCommand("SELECT @First, @Second, @First", connection);
            command.EnableOptimizedParameterBinding = true;
            command.Parameters.AddWithValue("@First", firstInput);
            command.Parameters.AddWithValue("@Second", secondInput);
            command.Parameters.AddWithValue("@Third", thirdInput);

            using SqlDataReader reader = command.ExecuteReader();
            reader.Read();

            int firstOutput = reader.GetInt32(0);
            int secondOutput = reader.GetInt32(1);
            int thirdOutput = reader.GetInt32(2);

            Assert.Equal(firstInput, firstOutput);
            Assert.Equal(secondInput, secondOutput);
            Assert.Equal(firstInput, thirdOutput);
        }

        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup))]
        private static void EnableOptimizedParameterBinding_InputOutputFails()
        {
            int firstInput = 1;
            int secondInput = 2;
            int thirdInput = 3;

            using var connection = DataTestUtility.CreateConnection();
            connection.Open();

            using var command = new SqlCommand("SELECT @Third = (@Third + @First + @Second)", connection);
            command.EnableOptimizedParameterBinding = true;
            command.Parameters.AddWithValue("@First", firstInput);
            command.Parameters.AddWithValue("@Second", secondInput);
            SqlParameter thirdParameter = command.Parameters.AddWithValue("@Third", thirdInput);
            thirdParameter.Direction = ParameterDirection.InputOutput;

            InvalidOperationException exception = Assert.Throws<InvalidOperationException>(() => command.ExecuteNonQuery());

            Assert.Contains("OptimizedParameterBinding", exception.Message);
        }

        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup))]
        private static void EnableOptimizedParameterBinding_OutputFails()
        {
            int firstInput = 1;
            int secondInput = 2;
            int thirdInput = 3;

            using var connection = DataTestUtility.CreateConnection();
            connection.Open();

            using var command = new SqlCommand("SELECT @Third = (@Third + @First + @Second)", connection);
            command.EnableOptimizedParameterBinding = true;
            command.Parameters.AddWithValue("@First", firstInput);
            command.Parameters.AddWithValue("@Second", secondInput);
            SqlParameter thirdParameter = command.Parameters.AddWithValue("@Third", thirdInput);
            thirdParameter.Direction = ParameterDirection.Output;

            InvalidOperationException exception = Assert.Throws<InvalidOperationException>(() => command.ExecuteNonQuery());

            Assert.Contains("OptimizedParameterBinding", exception.Message);
        }

        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsNotAzureSynapse))]
        private static void EnableOptimizedParameterBinding_ReturnSucceeds()
        {
            int firstInput = 12;

            using var connection = DataTestUtility.CreateConnection();
            connection.Open();

            using StoredProcedure sproc = new(connection, "P", "@in int AS RETURN(@in)");

            using var command = new SqlCommand(sproc.Name, connection) { CommandType = CommandType.StoredProcedure };
            command.EnableOptimizedParameterBinding = true;
            command.Parameters.AddWithValue("@in", firstInput);
            SqlParameter returnParameter = command.Parameters.AddWithValue("@retval", 0);
            returnParameter.Direction = ParameterDirection.ReturnValue;

            command.ExecuteNonQuery();

            Assert.Equal(firstInput, Convert.ToInt32(returnParameter.Value));
        }

        [SkipOnPlatform(TestPlatforms.OSX, "Flaky on macOS: https://sqlclientdrivers.visualstudio.com/ADO.Net/_workitems/edit/42351")]
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup))]
        public static void ClosedConnection_SqlParameterValueTest()
        {
            var tasks = new Task[100];
            for (int i = 0; i < tasks.Length; i++)
            {
                var t = Task.Factory.StartNew(() =>
                {
                    for (int j = 0; j < 1000; j++)
                    {
                        RunParameterTest();
                    }
                }, TaskCreationOptions.LongRunning);
                tasks[i] = t;
            }
            Task.WaitAll(tasks);
        }

        private static void RunParameterTest()
        {
            using var cancellationToken = new CancellationTokenSource(50);
            var expectedGuid = Guid.NewGuid();

            using var connection = DataTestUtility.CreateConnection();
            connection.Open();
            using SqlCommand cm = connection.CreateCommand();
            cm.CommandType = CommandType.Text;
            cm.CommandText = "select @id2 = @id;";
            cm.CommandTimeout = 2;
            cm.Parameters.Add(new SqlParameter("@id", SqlDbType.UniqueIdentifier) { Value = expectedGuid });
            cm.Parameters.Add(new SqlParameter("@id2", SqlDbType.UniqueIdentifier) { Direction = ParameterDirection.Output });
            try
            {
                Task<int> task = cm.ExecuteNonQueryAsync(cancellationToken.Token);
                task.Wait();
            }
            catch (Exception)
            {
                //ignore cancellations
            }
            finally
            {
                connection.Close();
            }
            if (cm.Parameters["@id2"].Value == null)
            {
                return;
            }
            else if ((Guid)cm.Parameters["@id2"].Value != expectedGuid)
            {
                Assert.Fail("CRITICAL : Unexpected data found in SqlCommand parameters, this is a MAJOR issue.");
            }
        }
    }
}
