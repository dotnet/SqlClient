// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Data.SqlClient.TestCommon.DatabaseObjects;
using Xunit;

namespace Microsoft.Data.SqlClient.ManualTesting.Tests
{
    [Trait("Set", "1")]
    public static class XmlReaderAsyncTest
    {
        // Synapse: Dedicated SQL pools do not support FOR XML AUTO, XMLDATA.
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsNotAzureSynapse))]
        public static void ExecuteTest()
        {
            using (SqlConnection connection = DataTestUtility.CreateConnection())
            {
                connection.Open();
                using Table customers = new(connection, "AsyncXmlCustomers", "(CustomerID NCHAR(5) PRIMARY KEY)");
                using (SqlCommand seed = new($"INSERT INTO {customers.Name} VALUES (N'C0001')", connection))
                {
                    seed.ExecuteNonQuery();
                }
                using SqlCommand command = new($"SELECT CustomerID FROM {customers.Name} AS Customer FOR XML AUTO, XMLDATA;", connection);

                IAsyncResult result = command.BeginExecuteXmlReader();
                while (!result.IsCompleted)
                {
                    System.Threading.Thread.Sleep(100);
                }

                using (XmlReader xmlReader = command.EndExecuteXmlReader(result))
                {
                    // Issue #781: Test failed here as xmlReader.Settings.Async was set to false
                    Assert.True(xmlReader.Settings.Async);
                    xmlReader.ReadToDescendant("Customer");
                    Assert.Equal("C0001", xmlReader["CustomerID"]);
                }
            }
        }

        // Synapse: Dedicated SQL pools do not support FOR XML AUTO, XMLDATA.
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsNotAzureSynapse))]
        public static void ExceptionTest()
        {
            using (SqlConnection connection = DataTestUtility.CreateConnection())
            {
                connection.Open();
                using Table customers = new(connection, "AsyncXmlCustomers", "(CustomerID NCHAR(5) PRIMARY KEY)");
                using (SqlCommand seed = new($"INSERT INTO {customers.Name} VALUES (N'C0001')", connection))
                {
                    seed.ExecuteNonQuery();
                }
                using SqlCommand command = new($"SELECT CustomerID FROM {customers.Name} AS Customer FOR XML AUTO, XMLDATA;", connection);

                //Try to execute a synchronous query on same command
                IAsyncResult result = command.BeginExecuteXmlReader();

                Assert.Throws<InvalidOperationException>(delegate
                { command.ExecuteXmlReader(); });

                while (!result.IsCompleted)
                {
                    System.Threading.Thread.Sleep(100);
                }

                using (XmlReader xmlReader = command.EndExecuteXmlReader(result))
                {
                    // Issue #781: Test failed here as xmlReader.Settings.Async was set to false
                    Assert.True(xmlReader.Settings.Async);
                    xmlReader.ReadToDescendant("Customer");
                    Assert.Equal("C0001", xmlReader["CustomerID"]);
                }
            }
        }

        // Synapse: Dedicated SQL pools do not support FOR XML AUTO, XMLDATA.
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsNotAzureSynapse))]
        public static async Task MoveToContentAsyncTest()
        {
            using (SqlConnection connection = DataTestUtility.CreateConnection())
            {
                connection.Open();
                using Table customers = new(connection, "AsyncXmlCustomers", "(CustomerID NCHAR(5) PRIMARY KEY)");
                using (SqlCommand seed = new($"INSERT INTO {customers.Name} VALUES (N'C0001')", connection))
                {
                    seed.ExecuteNonQuery();
                }
                using SqlCommand command = new($"SELECT CustomerID FROM {customers.Name} AS Customer FOR XML AUTO, XMLDATA;", connection);

                using (XmlReader xmlReader = await command.ExecuteXmlReaderAsync().ConfigureAwait(false))
                {
                    try
                    {
                        // Issue #781: Test failed here as xmlReader.Settings.Async was set to false
                        Assert.True(xmlReader.Settings.Async);
                        xmlReader.ReadToDescendant("Customer");
                        Assert.Equal("C0001", xmlReader["CustomerID"]);
                    }
                    catch (Exception ex)
                    {
                        Assert.Fail("Exception occurred: " + ex.Message);
                    }
                }
            }
        }
    }
}
