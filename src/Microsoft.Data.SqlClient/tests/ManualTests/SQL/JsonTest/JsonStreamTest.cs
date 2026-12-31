// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.IO;
using System.Data;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading.Tasks;
using Xunit;
using Xunit.Abstractions;
using Microsoft.Data.SqlClient.ManualTesting.Tests.SQL.JsonTest;
using Microsoft.Data.SqlClient.TestCommon;
using Microsoft.Data.SqlClient.Tests.Common.Fixtures.DatabaseObjects;


namespace Microsoft.Data.SqlClient.ManualTesting.Tests
{
    [Trait("Set", "3")]
    public class JsonRecord
    {
        public int Id { get; set; }
        public string Name { get; set; }
    }

    public  class JsonStreamTest
    {
        private readonly ITestOutputHelper _output;
        private static readonly string _jsonFile = NameUtilities.GenerateShortName("randomRecords") + ".json";
        private static readonly string _outputFile = NameUtilities.GenerateShortName("serverRecords") + ".json";

        public JsonStreamTest(ITestOutputHelper output)
        {
            _output = output;
        }

        private void GenerateJsonFile(int noOfRecords, string filename)
        {
            DeleteFile(filename);
            var random = new Random();
            var records = new List<JsonRecord>();
            int recordCount = noOfRecords;

            for (int i = 0; i < recordCount; i++)
            {
                records.Add(new JsonRecord
                {
                    Id = i + 1,
                    Name = "𩸽json" + random.Next(1, noOfRecords),
                });
            }

            string json = JsonSerializer.Serialize(records, new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
            File.WriteAllText(filename, json);
            Assert.True(File.Exists(filename));
            _output.WriteLine("Generated JSON file "+filename);
        }

        private void CompareJsonFiles()
        {
            using JsonDocument doc1 = JsonDocument.Parse(File.ReadAllText(_jsonFile));
            using JsonDocument doc2 = JsonDocument.Parse(File.ReadAllText(_outputFile));
            Assert.True(JsonTestHelper.JsonDeepEquals(doc1.RootElement, doc2.RootElement));
        }

        private void PrintJsonDataToFile(SqlConnection connection, string tableName)
        {
            DeleteFile(_outputFile);
            using (SqlCommand command = new SqlCommand($"SELECT [data] FROM {tableName}", connection))
            {
                using (SqlDataReader reader = command.ExecuteReader(CommandBehavior.SequentialAccess))
                {
                    using (StreamWriter sw = new StreamWriter(_outputFile))
                    {
                        while (reader.Read())
                        {
                            char[] buffer = new char[4096];
                            int charsRead = 0;

                            using (TextReader data = reader.GetTextReader(0))
                            {
                                do
                                {
                                    charsRead = data.Read(buffer, 0, buffer.Length);
                                    sw.Write(buffer, 0, charsRead);

                                } while (charsRead > 0);
                            }
                            _output.WriteLine("Output written to " + _outputFile);
                        }
                    }
                }
            }
        }

        private async Task PrintJsonDataToFileAsync(SqlConnection connection, string tableName)
        {
            DeleteFile(_outputFile);
            using (SqlCommand command = new SqlCommand($"SELECT [data] FROM {tableName}", connection))
            {
                using (SqlDataReader reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess))
                {
                    using (StreamWriter sw = new StreamWriter(_outputFile))
                    {
                        while (await reader.ReadAsync())
                        {
                            char[] buffer = new char[4096];
                            int charsRead = 0;

                            using (TextReader data = reader.GetTextReader(0))
                            {
                                do
                                {
                                    charsRead = await data.ReadAsync(buffer, 0, buffer.Length);
                                    await sw.WriteAsync(buffer, 0, charsRead);

                                } while (charsRead > 0);
                            }
                            _output.WriteLine("Output written to file " + _outputFile);
                        }
                    }
                }
            }
        }

        private void StreamJsonFileToServer(SqlConnection connection, string tableName)
        {
            using (SqlCommand cmd = new SqlCommand($"INSERT INTO {tableName} (data) VALUES (@jsondata)", connection))
            {
                using (StreamReader jsonFile = File.OpenText(_jsonFile))
                {
                    cmd.Parameters.Add("@jsondata", Microsoft.Data.SqlDbTypeExtensions.Json, -1).Value = jsonFile;
                    cmd.ExecuteNonQuery();
                }
            }
        }

        private async Task StreamJsonFileToServerAsync(SqlConnection connection, string tableName)
        {
            using (SqlCommand cmd = new SqlCommand($"INSERT INTO {tableName} (data) VALUES (@jsondata)", connection))
            {
                using (StreamReader jsonFile = File.OpenText(_jsonFile))
                {
                    cmd.Parameters.Add("@jsondata", Microsoft.Data.SqlDbTypeExtensions.Json, -1).Value = jsonFile;
                    await cmd.ExecuteNonQueryAsync();
                }
            }
        }

        private void DeleteFile(string filename)
        {
            if (File.Exists(filename))
            {
                File.Delete(filename);
            }
        }

        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsJsonSupported))]
        public void TestJsonStreaming()
        {
            try
            {
                GenerateJsonFile(1000, _jsonFile);
                using SqlConnection connection = DataTestUtility.CreateConnection();
                connection.Open();

                using Table jsonTable = new(connection, "jsonTab", "(data json)");

                StreamJsonFileToServer(connection, jsonTable.Name);
                PrintJsonDataToFile(connection, jsonTable.Name);
                CompareJsonFiles();
            }
            finally
            {
                DeleteFile(_jsonFile);
                DeleteFile(_outputFile);
            }
        }

        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsJsonSupported))]
        public async Task TestJsonStreamingAsync()
        {
            try
            {
                GenerateJsonFile(1000, _jsonFile);
                using SqlConnection connection = DataTestUtility.CreateConnection();
                await connection.OpenAsync();

                using Table jsonTable = new(connection, "jsonTab", "(data json)");

                await StreamJsonFileToServerAsync(connection, jsonTable.Name);
                await PrintJsonDataToFileAsync(connection, jsonTable.Name);
                CompareJsonFiles();
            }
            finally
            {
                DeleteFile(_jsonFile);
                DeleteFile(_outputFile);
            }
        }
    }
}

