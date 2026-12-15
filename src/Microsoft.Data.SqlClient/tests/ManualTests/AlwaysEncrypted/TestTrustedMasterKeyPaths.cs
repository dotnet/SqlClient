// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;
using Xunit;

namespace Microsoft.Data.SqlClient.ManualTesting.Tests.AlwaysEncrypted
{
    /// <summary>Verifies that Always Encrypted enforces configured master key path restrictions.</summary>
    [Trait("Set", "AE")]
    public class TestTrustedMasterKeyPaths : IClassFixture<SQLSetupStrategyCertStoreProvider>
    {
        private readonly string dummyThumbprint;
        private readonly string tableName;
        private readonly string columnMasterKeyPath;

        public TestTrustedMasterKeyPaths(SQLSetupStrategyCertStoreProvider fixture)
        {
            dummyThumbprint = new string('F', fixture.ColumnMasterKeyCertificate.Thumbprint.Length);
            columnMasterKeyPath = fixture.ColumnMasterKeyPath;
            tableName = fixture.TrustedMasterKeyPathsTestTable.Name;
        }

        /// <summary>
        /// Validates that the results are the ones expected.
        /// </summary>
        /// <param name="sqlDataReader"></param>
        private void ValidateResultSet(SqlDataReader sqlDataReader)
        {
            // Validate the result set
            int rowsFound = 0;
            while (sqlDataReader.Read())
            {
                if (sqlDataReader.FieldCount == 3)
                {
                    Assert.True(sqlDataReader.GetInt32(0) == 45, "Employee id didn't match.");
                    Assert.True(sqlDataReader.GetString(1) == @"Microsoft", "Employee FirstName didn't match.");
                    Assert.True(sqlDataReader.GetString(2) == @"Corporation", "Employee LastName didn't match.");
                }
                else if (sqlDataReader.FieldCount == 1)
                {
                    Assert.True(sqlDataReader.GetString(0) == @"Microsoft" || sqlDataReader.GetString(0) == @"Corporation", "Employee FirstName didn't match.");
                }

                rowsFound++;
            }
            Assert.True(rowsFound == 1, "Incorrect number of rows returned in first execution.");
        }

        /// <summary>Configured Always Encrypted connections used for cached-key regression tests.</summary>
        public static TheoryData<string> AEConnectionStrings
        {
            get
            {
                TheoryData<string> data = new();
                foreach (string connectionString in DataTestUtility.AEConnStrings)
                {
                    data.Add(connectionString);
                }
                return data;
            }
        }

        /// <summary>
        /// A fresh result set must reject a revoked master key path even after a successful read caches its CEK.
        /// </summary>
        [PlatformSpecific(TestPlatforms.Windows)]
        [ConditionalTheory(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringSetupForAE))]
        [MemberData(nameof(AEConnectionStrings))]
        public void ExecuteReader_CachedKeyWithRevokedTrust_Throws(string connectionString)
        {
            // Arrange
            SqlConnectionStringBuilder builder = new(connectionString)
            {
                ColumnEncryptionSetting = SqlConnectionColumnEncryptionSetting.Enabled
            };
            using SqlConnection connection = new(builder.ConnectionString);
            bool hadPolicy = SqlConnection.ColumnEncryptionTrustedMasterKeyPaths.TryGetValue(
                builder.DataSource, out IList<string> originalPolicy);
            TimeSpan originalTtl = SqlConnection.ColumnEncryptionKeyCacheTtl;
            try
            {
                SqlConnection.ColumnEncryptionKeyCacheTtl = TimeSpan.FromHours(2);
                SqlConnection.ColumnEncryptionTrustedMasterKeyPaths[builder.DataSource] = new[] { columnMasterKeyPath };
                connection.Open();
                // No parameters: each execution receives fresh result metadata rather than cached parameter metadata.
                string query = $"SELECT FirstName FROM [{tableName}]";
                using (SqlCommand warmup = new(query, connection))
                using (SqlDataReader reader = warmup.ExecuteReader())
                {
                    Assert.True(reader.Read());
                    Assert.Equal("Microsoft", reader.GetString(0));
                }
                SqlConnection.ColumnEncryptionTrustedMasterKeyPaths[builder.DataSource] = Array.Empty<string>();

                // Act
                Action read = () =>
                {
                    using SqlCommand command = new(query, connection);
                    using SqlDataReader reader = command.ExecuteReader();
                    while (reader.Read())
                    {
                        reader.GetString(0);
                    }
                };

                // Assert
                SqlException exception = Assert.Throws<SqlException>(read);
                Assert.Contains("not a trusted key path", exception.Message);
            }
            finally
            {
                // Cleanup
                SqlConnection.ColumnEncryptionKeyCacheTtl = originalTtl;
                if (hadPolicy)
                {
                    SqlConnection.ColumnEncryptionTrustedMasterKeyPaths[builder.DataSource] = originalPolicy;
                }
                else
                {
                    SqlConnection.ColumnEncryptionTrustedMasterKeyPaths.Remove(builder.DataSource);
                }
            }
        }

        /// <summary>
        /// Async result processing must enforce revoked trust without clearing the warmed CEK cache.
        /// </summary>
        [PlatformSpecific(TestPlatforms.Windows)]
        [ConditionalTheory(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringSetupForAE))]
        [MemberData(nameof(AEConnectionStrings))]
        public async Task ExecuteReaderAsync_CachedKeyWithRevokedTrust_Throws(string connectionString)
        {
            // Arrange
            SqlConnectionStringBuilder builder = new(connectionString)
            {
                ColumnEncryptionSetting = SqlConnectionColumnEncryptionSetting.Enabled
            };
            using SqlConnection connection = new(builder.ConnectionString);
            bool hadPolicy = SqlConnection.ColumnEncryptionTrustedMasterKeyPaths.TryGetValue(
                builder.DataSource, out IList<string> originalPolicy);
            TimeSpan originalTtl = SqlConnection.ColumnEncryptionKeyCacheTtl;
            try
            {
                SqlConnection.ColumnEncryptionKeyCacheTtl = TimeSpan.FromHours(2);
                SqlConnection.ColumnEncryptionTrustedMasterKeyPaths[builder.DataSource] = new[] { columnMasterKeyPath };
                await connection.OpenAsync();
                // No parameters: each execution receives fresh result metadata rather than cached parameter metadata.
                string query = $"SELECT FirstName FROM [{tableName}]";
                using (SqlCommand warmup = new(query, connection))
                using (SqlDataReader reader = await warmup.ExecuteReaderAsync())
                {
                    Assert.True(await reader.ReadAsync());
                    Assert.Equal("Microsoft", reader.GetString(0));
                }
                SqlConnection.ColumnEncryptionTrustedMasterKeyPaths[builder.DataSource] = Array.Empty<string>();

                // Act
                Func<Task> read = async () =>
                {
                    using SqlCommand command = new(query, connection);
                    using SqlDataReader reader = await command.ExecuteReaderAsync();
                    while (await reader.ReadAsync())
                    {
                        reader.GetString(0);
                    }
                };

                // Assert
                SqlException exception = await Assert.ThrowsAsync<SqlException>(read);
                Assert.Contains("not a trusted key path", exception.Message);
            }
            finally
            {
                // Cleanup
                SqlConnection.ColumnEncryptionKeyCacheTtl = originalTtl;
                if (hadPolicy)
                {
                    SqlConnection.ColumnEncryptionTrustedMasterKeyPaths[builder.DataSource] = originalPolicy;
                }
                else
                {
                    SqlConnection.ColumnEncryptionTrustedMasterKeyPaths.Remove(builder.DataSource);
                }
            }
        }

        [PlatformSpecific(TestPlatforms.Windows)]
        [ConditionalTheory(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringSetupForAE))]
        [ClassData(typeof(AEConnectionStringProvider))]
        public void TestTrustedColumnEncryptionMasterKeyPathsWithNullDictionary(string connection)
        {
            SqlConnectionStringBuilder connBuilder = new SqlConnectionStringBuilder(connection);
            connBuilder.ConnectTimeout = 10000;
            string connStringNow = connBuilder.ToString();

            // 1. Default should succeed.
            if (SqlConnection.ColumnEncryptionTrustedMasterKeyPaths.Count != 0)
            {
                SqlConnection.ColumnEncryptionTrustedMasterKeyPaths.Clear();
            }

            using (SqlConnection sqlConnection = new SqlConnection(string.Concat(connStringNow, @";Column Encryption Setting = Enabled;")))
            {
                sqlConnection.Open();

                // Test INPUT parameter on an encrypted parameter
                using (SqlCommand sqlCommand = new SqlCommand(
                       $@"SELECT CustomerId, FirstName, LastName 
                          FROM [{tableName}] 
                          WHERE FirstName = @firstName",
                       sqlConnection))
                {
                    SqlParameter customerFirstParam = sqlCommand.Parameters.AddWithValue(@"firstName", @"Microsoft");
                    customerFirstParam.Direction = System.Data.ParameterDirection.Input;

                    using (SqlDataReader sqlDataReader = sqlCommand.ExecuteReader())
                    {
                        ValidateResultSet(sqlDataReader);
                    }
                }
            }
            // Clear out trusted key paths
            SqlConnection.ColumnEncryptionTrustedMasterKeyPaths.Clear();
        }

        [PlatformSpecific(TestPlatforms.Windows)]
        [ConditionalTheory(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringSetupForAE))]
        [ClassData(typeof(AEConnectionStringProvider))]
        public void TestTrustedColumnEncryptionMasterKeyPathsWithOneServer(string connection)
        {
            SqlConnectionStringBuilder connBuilder = new SqlConnectionStringBuilder(connection);
            connBuilder.ConnectTimeout = 10000;
            string connStringNow = connBuilder.ToString();

            // 2.. Test with valid key path
            //
            // Clear existing dictionary.
            if (SqlConnection.ColumnEncryptionTrustedMasterKeyPaths.Count != 0)
            {
                SqlConnection.ColumnEncryptionTrustedMasterKeyPaths.Clear();
            }

            // Add the keypath to the trusted keypaths
            List<string> trustedKeyPaths = new List<string>();
            trustedKeyPaths.Add(columnMasterKeyPath);
            SqlConnection.ColumnEncryptionTrustedMasterKeyPaths.Add(connBuilder.DataSource, trustedKeyPaths);

            using (SqlConnection sqlConnection = new SqlConnection(string.Concat(connStringNow, @";Column Encryption Setting = Enabled;")))
            {
                sqlConnection.Open();

                // Test INPUT parameter on an encrypted parameter
                using (SqlCommand sqlCommand = new SqlCommand(
                       $@"SELECT CustomerId, FirstName, LastName 
                          FROM [{tableName}] 
                          WHERE FirstName = @firstName",
                       sqlConnection))
                {
                    SqlParameter customerFirstParam = sqlCommand.Parameters.AddWithValue(@"firstName", @"Microsoft");
                    customerFirstParam.Direction = System.Data.ParameterDirection.Input;

                    using (SqlDataReader sqlDataReader = sqlCommand.ExecuteReader())
                    {
                        ValidateResultSet(sqlDataReader);
                    }
                }
            }
            // Clear out trusted key paths
            SqlConnection.ColumnEncryptionTrustedMasterKeyPaths.Clear();
        }

        [PlatformSpecific(TestPlatforms.Windows)]
        [ConditionalTheory(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringSetupForAE))]
        [ClassData(typeof(AEConnectionStringProvider))]
        public void TestTrustedColumnEncryptionMasterKeyPathsWithMultipleServers(string connection)
        {
            SqlConnectionStringBuilder connBuilder = new SqlConnectionStringBuilder(connection);
            connBuilder.ConnectTimeout = 10000;
            string connStringNow = connBuilder.ToString();

            // 3. Test with multiple servers with multiple key paths
            //
            // Clear existing dictionary.
            if (SqlConnection.ColumnEncryptionTrustedMasterKeyPaths.Count != 0)
            {
                SqlConnection.ColumnEncryptionTrustedMasterKeyPaths.Clear();
            }

            // Add entries for one server
            List<string> server1TrustedKeyPaths = new List<string>()
            {
                // Add some random key paths
                string.Format(@"{0}/my/{1}", StoreLocation.CurrentUser.ToString(), dummyThumbprint),
                string.Format(@"{0}/my/{1}", StoreLocation.CurrentUser.ToString(), dummyThumbprint),
                // Add the key path used by the test
                columnMasterKeyPath
            };

            // Add it to the dictionary
            SqlConnection.ColumnEncryptionTrustedMasterKeyPaths.Add(connBuilder.DataSource, server1TrustedKeyPaths);

            // Add entries for another server
            List<string> server2TrustedKeyPaths = new List<string>();
            server2TrustedKeyPaths.Add(@"https://balneetestkeyvault.vault.azure.net/keys/CryptoTest4/f4eb1dbbe6a9446599efe3c952614e70");
            SqlConnection.ColumnEncryptionTrustedMasterKeyPaths.Add(@"randomeserver", server2TrustedKeyPaths);

            using (SqlConnection sqlConnection = new SqlConnection(string.Concat(connStringNow, @";Column Encryption Setting = Enabled;")))
            {
                sqlConnection.Open();

                // Test INPUT parameter on an encrypted parameter
                using (SqlCommand sqlCommand = new SqlCommand(
                       $@"SELECT CustomerId, FirstName, LastName 
                          FROM [{tableName}] 
                          WHERE FirstName = @firstName",
                       sqlConnection))
                {
                    SqlParameter customerFirstParam = sqlCommand.Parameters.AddWithValue(@"firstName", @"Microsoft");
                    customerFirstParam.Direction = System.Data.ParameterDirection.Input;

                    using (SqlDataReader sqlDataReader = sqlCommand.ExecuteReader())
                    {
                        ValidateResultSet(sqlDataReader);
                    }
                }
            }
            // Clear out trusted key paths
            SqlConnection.ColumnEncryptionTrustedMasterKeyPaths.Clear();
        }

        [PlatformSpecific(TestPlatforms.Windows)]
        [ConditionalTheory(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringSetupForAE))]
        [ClassData(typeof(AEConnectionStringProvider))]
        public void TestTrustedColumnEncryptionMasterKeyPathsWithInvalidInputs(string connection)
        {
            SqlConnectionStringBuilder connBuilder = new SqlConnectionStringBuilder(connection);
            connBuilder.ConnectTimeout = 10000;
            string connStringNow = connBuilder.ToString();

            // 1. Test with null List
            //
            // Clear existing dictionary.
            if (SqlConnection.ColumnEncryptionTrustedMasterKeyPaths.Count != 0)
            {
                SqlConnection.ColumnEncryptionTrustedMasterKeyPaths.Clear();
            }

            // Clear any cache
            CertificateUtility.CleanSqlClientCache();

            // Prepare a dictionary with null list.
            SqlConnection.ColumnEncryptionTrustedMasterKeyPaths.Add(connBuilder.DataSource, (List<string>)null);

            using (SqlConnection sqlConnection = new SqlConnection(string.Concat(connStringNow, @";Column Encryption Setting = Enabled;")))
            {
                sqlConnection.Open();

                // Test INPUT parameter on an encrypted parameter
                using (SqlCommand sqlCommand = new SqlCommand(
                       $@"SELECT CustomerId, FirstName, LastName 
                          FROM [{tableName}] 
                          WHERE FirstName = @firstName",
                       sqlConnection))
                {
                    SqlParameter customerFirstParam = sqlCommand.Parameters.AddWithValue(@"firstName", @"Microsoft");
                    customerFirstParam.Direction = System.Data.ParameterDirection.Input;

                    string expectedErrorMessage = "not a trusted key path";
                    ArgumentException e = Assert.Throws<ArgumentException>(() => sqlCommand.ExecuteReader());
                    Assert.Contains(expectedErrorMessage, e.Message);
                }
            }

            // 2. Test with empty List
            //
            // Clear existing dictionary.
            if (SqlConnection.ColumnEncryptionTrustedMasterKeyPaths.Count != 0)
            {
                SqlConnection.ColumnEncryptionTrustedMasterKeyPaths.Clear();
            }

            // Prepare dictionary with an empty list
            List<string> emptyKeyPathList = new List<string>();
            SqlConnection.ColumnEncryptionTrustedMasterKeyPaths.Add(connBuilder.DataSource, emptyKeyPathList);

            using (SqlConnection sqlConnection = new SqlConnection(string.Concat(connStringNow, @";Column Encryption Setting = Enabled;")))
            {
                sqlConnection.Open();

                // Test INPUT parameter on an encrypted parameter
                using (SqlCommand sqlCommand = new SqlCommand(
                       $@"SELECT CustomerId, FirstName, LastName 
                          FROM [{tableName}] 
                          WHERE FirstName = @firstName",
                       sqlConnection))
                {
                    SqlParameter customerFirstParam = sqlCommand.Parameters.AddWithValue(@"firstName", @"Microsoft");
                    customerFirstParam.Direction = System.Data.ParameterDirection.Input;

                    string expectedErrorMessage = "not a trusted key path";
                    ArgumentException e = Assert.Throws<ArgumentException>(() => sqlCommand.ExecuteReader());
                    Assert.Contains(expectedErrorMessage, e.Message);
                }
            }

            // 3. Test with invalid key paths
            //
            // Clear existing dictionary.
            if (SqlConnection.ColumnEncryptionTrustedMasterKeyPaths.Count != 0)
            {
                SqlConnection.ColumnEncryptionTrustedMasterKeyPaths.Clear();
            }

            // Prepare dictionary with invalid key path
            List<string> invalidKeyPathList = new List<string>();
            string invalidKeyPath = string.Format(@"{0}/my/{1}", StoreLocation.CurrentUser.ToString(), dummyThumbprint);
            invalidKeyPathList.Add(invalidKeyPath);
            SqlConnection.ColumnEncryptionTrustedMasterKeyPaths.Add(connBuilder.DataSource, invalidKeyPathList);

            using (SqlConnection sqlConnection = new SqlConnection(string.Concat(connStringNow, @";Column Encryption Setting = Enabled;")))
            {
                sqlConnection.Open();

                // Test INPUT parameter on an encrypted parameter
                using (SqlCommand sqlCommand = new SqlCommand(
                       $@"SELECT CustomerId, FirstName, LastName 
                          FROM [{tableName}] 
                          WHERE FirstName = @firstName",
                       sqlConnection))
                {
                    SqlParameter customerFirstParam = sqlCommand.Parameters.AddWithValue(@"firstName", @"Microsoft");
                    customerFirstParam.Direction = System.Data.ParameterDirection.Input;
                    string expectedErrorMessage = "not a trusted key path";
                    ArgumentException e = Assert.Throws<ArgumentException>(() => sqlCommand.ExecuteReader());
                    Assert.Contains(expectedErrorMessage, e.Message);
                }
            }

            // Clear out trusted key paths
            SqlConnection.ColumnEncryptionTrustedMasterKeyPaths.Clear();
        }
    }
}
