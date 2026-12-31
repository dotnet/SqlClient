// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient.TestCommon;
using Microsoft.Data.SqlClient.TestCommon.DatabaseObjects;
using Microsoft.Data.SqlClient.Tests.Common;
using Xunit;

namespace Microsoft.Data.SqlClient.ManualTesting.Tests
{
    [Trait("Set", "2")]
    public static class ExceptionTest
    {
        // data value and server consts
        private const string badServer = "NotAServer";
        private const string sqlsvrBadConn = "A network-related or instance-specific error occurred while establishing a connection to SQL Server. The server was not found or was not accessible. Verify that the instance name is correct and that SQL Server is configured to allow remote connections.";
        private const string logonFailedErrorMessage = "Login failed for user '{0}'.";
        private const string execReaderFailedMessage = "ExecuteReader requires an open and available Connection. The connection's current state is closed.";
        private const string warningNoiseMessage = "The full-text search condition contained noise word(s).";
        private const string warningInfoMessage = "Test of info messages";
        private const string probeQuery = "SELECT 1";

        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup))]
        public static void WarningTest()
        {
            Action<object, SqlInfoMessageEventArgs> warningCallback =
                (object sender, SqlInfoMessageEventArgs imevent) =>
                {
                    for (int i = 0; i < imevent.Errors.Count; i++)
                    {
                        Assert.True(imevent.Errors[i].Message.Contains(warningInfoMessage), "FAILED: WarningTest Callback did not contain correct message.");
                    }
                };

            SqlInfoMessageEventHandler handler = new SqlInfoMessageEventHandler(warningCallback);
            using (SqlConnection sqlConnection = DataTestUtility.CreateConnection((new SqlConnectionStringBuilder(DataTestUtility.TCPConnectionString) { Pooling = false }).ConnectionString))
            {
                sqlConnection.InfoMessage += handler;
                sqlConnection.Open();

                SqlCommand cmd = new SqlCommand(string.Format("PRINT N'{0}'", warningInfoMessage), sqlConnection);
                cmd.ExecuteNonQuery();

                sqlConnection.InfoMessage -= handler;
                cmd.ExecuteNonQuery();
            }
        }

        private static bool IsFullTextSearchAvailable()
        {
            // Test case not supported on Azure Synapse.
            if (DataTestUtility.TCPConnectionString == null || DataTestUtility.IsAzureSynapse)
            {
                return false;
            }

            using (SqlConnection conn = DataTestUtility.CreateConnection())
            using (SqlCommand cmd = conn.CreateCommand())
            {
                conn.Open();
                cmd.CommandText = "SELECT FULLTEXTSERVICEPROPERTY('IsFullTextInstalled')";

                return cmd.ExecuteScalar() is 1;
            }
        }

        // Synapse does not support full-text indexes.
        [ConditionalFact(nameof(IsFullTextSearchAvailable))]
        public static async Task WarningsBeforeRowsTest()
        {
            using SqlConnection sqlConnection = DataTestUtility.CreateConnection();
            sqlConnection.Open();
            using FullTextCatalog catalog = new(sqlConnection);
            using Table employees = Table.CreateNorthwindEmployees(sqlConnection);
            await CreateEmployeeFullTextIndexAsync(sqlConnection, employees, catalog);

            bool hitWarnings = false;

            int iteration = 0;
            Action<object, SqlInfoMessageEventArgs> warningCallback =
                (object sender, SqlInfoMessageEventArgs imevent) =>
                {
                    for (int i = 0; i < imevent.Errors.Count; i++)
                    {
                        Assert.True(imevent.Errors[i].Message.Contains(warningNoiseMessage), "FAILED: WarningsBeforeRowsTest Callback did not contain correct message. Failed in loop iteration: " + iteration);
                    }
                    hitWarnings = true;
                };

            SqlInfoMessageEventHandler handler = new SqlInfoMessageEventHandler(warningCallback);
            sqlConnection.InfoMessage += handler;
            foreach (string orderClause in new string[] { "", " order by FirstName" })
            {
                foreach (bool messagesOnErrors in new bool[] { true, false })
                {
                    iteration++;

                    sqlConnection.FireInfoMessageEventOnUserErrors = messagesOnErrors;

                    // These queries should return warnings because AND here is a noise word.
                    using SqlCommand cmd = new SqlCommand($"select FirstName from {employees.Name} where contains(FirstName, '\"Anne AND\"')" + orderClause, sqlConnection);
                    using (SqlDataReader reader = cmd.ExecuteReader())
                    {
                        Assert.True(reader.HasRows, "FAILED: SqlDataReader.HasRows is not correct (should be TRUE)");

                        bool receivedRows = false;
                        while (reader.Read())
                        {
                            receivedRows = true;
                        }
                        Assert.True(receivedRows, "FAILED: Should have received rows from this query.");
                        Assert.True(hitWarnings, "FAILED: Should have received warnings from this query");
                    }
                    hitWarnings = false;

                    cmd.CommandText = $"select FirstName from {employees.Name} where contains(FirstName, '\"NotARealPerson AND\"')" + orderClause;
                    using (SqlDataReader reader = cmd.ExecuteReader())
                    {
                        Assert.False(reader.HasRows, "FAILED: SqlDataReader.HasRows is not correct (should be FALSE)");

                        bool receivedRows = false;
                        while (reader.Read())
                        {
                            receivedRows = true;
                        }
                        Assert.False(receivedRows, "FAILED: Should have NOT received rows from this query.");
                        Assert.True(hitWarnings, "FAILED: Should have received warnings from this query");
                    }
                }
            }
            sqlConnection.InfoMessage -= handler;
        }

        private static async Task CreateEmployeeFullTextIndexAsync(
            SqlConnection connection, Table employees, FullTextCatalog catalog)
        {
            using SqlCommand command = connection.CreateCommand();
            command.CommandText =
                "SELECT QUOTENAME(name) FROM sys.indexes " +
                "WHERE object_id = OBJECT_ID(@tableName) AND is_primary_key = 1";
            command.Parameters.AddWithValue("@tableName", employees.Name);
            string keyIndex = (string)command.ExecuteScalar();
            command.Parameters.Clear();

            command.CommandText =
                $"CREATE FULLTEXT INDEX ON {employees.Name} (FirstName LANGUAGE 1033) " +
                $"KEY INDEX {keyIndex} ON {catalog.Name} WITH STOPLIST = SYSTEM";
            command.ExecuteNonQuery();

            // Population is asynchronous. Wait for all fixture rows to be indexed.
            command.CommandText =
                "SELECT CASE WHEN CONVERT(INT, OBJECTPROPERTYEX(OBJECT_ID(@tableName), " +
                $"'TableFulltextItemCount')) = (SELECT COUNT(*) FROM {employees.Name}) THEN 1 ELSE 0 END";
            command.Parameters.AddWithValue("@tableName", employees.Name);
            TimeSpan timeout = TimeSpan.FromSeconds(30);
            Stopwatch elapsed = Stopwatch.StartNew();
            while ((int)await command.ExecuteScalarAsync() == 0)
            {
                Assert.True(elapsed.Elapsed < timeout, "The employee full-text index did not populate.");
                await Task.Delay(100);
            }
        }

        private sealed class FullTextCatalog : DatabaseObject
        {
            public FullTextCatalog(SqlConnection connection)
                : base(connection, NameUtilities.GenerateShortName("EmployeeFullText"),
                    CreateCatalog, DropCatalog)
            {
            }

            private static void CreateCatalog(ConstructionState state)
            {
                using SqlCommand command = new($"CREATE FULLTEXT CATALOG {state.EscapedName}", state.Connection);
                command.ExecuteNonQuery();
            }

            private static void DropCatalog(ConstructionState state)
            {
                using SqlCommand command = new(
                    "IF EXISTS (SELECT 1 FROM sys.fulltext_catalogs WHERE name = @name) " +
                    $"DROP FULLTEXT CATALOG {state.EscapedName}", state.Connection);
                command.Parameters.AddWithValue("@name", state.UnescapedName);
                command.ExecuteNonQuery();
            }
        }

        [Theory]
        [InlineData(null)]
        [InlineData("same-value")]
        public static void CheckThatExceptionsAreDistinctButHaveSameData_MatchingDataValues_ReturnsTrue(string value)
        {
            var first = RetryLogicConfigHelper.CreateSqlException(1);
            var second = RetryLogicConfigHelper.CreateSqlException(1);
            first.Data.Clear();
            second.Data.Clear();
            first.Data.Add("shared-key", value);
            second.Data.Add("shared-key", value);

            var result = CheckThatExceptionsAreDistinctButHaveSameData(first, second);

            Assert.True(result);
        }

        [Theory]
        [InlineData("first-value", "second-value")]
        [InlineData(null, "value")]
        [InlineData("value", null)]
        public static void CheckThatExceptionsAreDistinctButHaveSameData_DifferentDataValues_Throws(string firstValue, string secondValue)
        {
            var first = RetryLogicConfigHelper.CreateSqlException(1);
            var second = RetryLogicConfigHelper.CreateSqlException(1);
            first.Data.Clear();
            second.Data.Clear();
            first.Data.Add("shared-key", firstValue);
            second.Data.Add("shared-key", secondValue);

            Action compare = () => CheckThatExceptionsAreDistinctButHaveSameData(first, second);

            var exception = Assert.Throws<Xunit.Sdk.TrueException>(compare);
            Assert.Contains("FAILED: exceptions do not contain the same data", exception.Message);
        }

        /// <summary>
        /// Equal boxed values compare by value rather than reference identity.
        /// </summary>
        [Fact]
        public static void CheckThatExceptionsAreDistinctButHaveSameData_BoxedValues_ReturnsTrue()
        {
            // Arrange
            SqlException first = RetryLogicConfigHelper.CreateSqlException(1);
            SqlException second = RetryLogicConfigHelper.CreateSqlException(1);
            first.Data.Clear();
            second.Data.Clear();
            first.Data.Add("shared-key", 42);
            second.Data.Add("shared-key", 42);

            // Act
            bool result = CheckThatExceptionsAreDistinctButHaveSameData(first, second);

            // Assert
            Assert.True(result);
        }

        /// <summary>
        /// Dictionary equality does not depend on insertion order or key reference identity.
        /// </summary>
        [Fact]
        public static void CheckThatExceptionsAreDistinctButHaveSameData_ReorderedEntries_ReturnsTrue()
        {
            // Arrange
            SqlException first = RetryLogicConfigHelper.CreateSqlException(1);
            SqlException second = RetryLogicConfigHelper.CreateSqlException(1);
            first.Data.Clear();
            second.Data.Clear();
            first.Data.Add("first-key", "first-value");
            first.Data.Add("second-key", null);
            second.Data.Add(new string("second-key".ToCharArray()), null);
            second.Data.Add(new string("first-key".ToCharArray()), "first-value");

            // Act
            bool result = CheckThatExceptionsAreDistinctButHaveSameData(first, second);

            // Assert
            Assert.True(result);
        }

        /// <summary>
        /// Missing entries must fail validation in either direction, including empty dictionaries.
        /// </summary>
        [Theory]
        [InlineData(0, 1)]
        [InlineData(1, 0)]
        [InlineData(1, 2)]
        [InlineData(2, 1)]
        public static void CheckThatExceptionsAreDistinctButHaveSameData_DifferentCounts_Throws(
            int firstCount, int secondCount)
        {
            // Arrange
            string[] keys = { "first-key", "second-key" };
            SqlException first = RetryLogicConfigHelper.CreateSqlException(1);
            SqlException second = RetryLogicConfigHelper.CreateSqlException(1);
            first.Data.Clear();
            second.Data.Clear();
            for (int i = 0; i < firstCount; i++)
            {
                first.Data.Add(keys[i], null);
            }
            for (int i = 0; i < secondCount; i++)
            {
                second.Data.Add(keys[i], null);
            }

            // Act
            Action compare = () => CheckThatExceptionsAreDistinctButHaveSameData(first, second);

            // Assert
            var exception = Assert.Throws<Xunit.Sdk.TrueException>(compare);
            Assert.Contains("FAILED: exceptions do not contain the same data", exception.Message);
        }

        /// <summary>
        /// A missing key is not equivalent to a present key whose value is null.
        /// </summary>
        [Fact]
        public static void CheckThatExceptionsAreDistinctButHaveSameData_DifferentKeys_Throws()
        {
            // Arrange
            SqlException first = RetryLogicConfigHelper.CreateSqlException(1);
            SqlException second = RetryLogicConfigHelper.CreateSqlException(1);
            first.Data.Clear();
            second.Data.Clear();
            first.Data.Add("first-key", null);
            second.Data.Add("second-key", null);

            // Act
            Action compare = () => CheckThatExceptionsAreDistinctButHaveSameData(first, second);

            // Assert
            var exception = Assert.Throws<Xunit.Sdk.TrueException>(compare);
            Assert.Contains("FAILED: exceptions do not contain the same data", exception.Message);
        }

        private static bool CheckThatExceptionsAreDistinctButHaveSameData(SqlException e1, SqlException e2)
        {
            Assert.True(e1 != e2, "FAILED: verification of exception cloning in subsequent connection attempts");
            Assert.False((e1 == null) || (e2 == null), "FAILED: One of exceptions is null, another is not");

            bool equal = (e1.Message == e2.Message) && (e1.HelpLink == e2.HelpLink) && (e1.InnerException == e2.InnerException)
                && (e1.Source == e2.Source) && (e1.Data.Count == e2.Data.Count) && (e1.Errors.Count == e2.Errors.Count);

            for (int i = 0; equal && i < e1.Errors.Count; i++)
            {
                equal = e1.Errors[i].Number == e2.Errors[i].Number
                    && e1.Errors[i].Message == e2.Errors[i].Message
                    && e1.Errors[i].LineNumber == e2.Errors[i].LineNumber
                    && e1.Errors[i].State == e2.Errors[i].State
                    && e1.Errors[i].Class == e2.Errors[i].Class
                    && e1.Errors[i].Server == e2.Errors[i].Server
                    && e1.Errors[i].Procedure == e2.Errors[i].Procedure
                    && e1.Errors[i].Source == e2.Errors[i].Source;
                if (!equal)
                {
                    break;
                }
            }

            IDictionaryEnumerator enum1 = e1.Data.GetEnumerator();
            while (equal && enum1.MoveNext())
            {
                equal = e2.Data.Contains(enum1.Key) && Equals(enum1.Value, e2.Data[enum1.Key]);
            }

            Assert.True(equal, string.Format("FAILED: exceptions do not contain the same data (besides call stack):\nFirst: {0}\nSecond: {1}\n", e1, e2));
            return true;
        }

        // Synapse: 110003;Invalid user or password
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsNotAzureServer))]
        public static void ExceptionTests()
        {
            // Added to avoid random failures of Pool exhaustion
            SqlConnection.ClearAllPools();

            SqlConnectionStringBuilder builder = new SqlConnectionStringBuilder(DataTestUtility.TCPConnectionString);

            // tests improper server name thrown from constructor of tdsparser
            SqlConnectionStringBuilder badBuilder = new SqlConnectionStringBuilder(builder.ConnectionString) { DataSource = badServer, ConnectTimeout = 1 };

            VerifyConnectionFailure<SqlException>(() => GenerateConnectionException(badBuilder.ConnectionString), sqlsvrBadConn, VerifyException);

            // tests incorrect password - thrown from the adapter
            badBuilder = new SqlConnectionStringBuilder(builder.ConnectionString) { Password = string.Empty, IntegratedSecurity = false };
            string errorMessage = string.Format(CultureInfo.InvariantCulture, logonFailedErrorMessage, badBuilder.UserID);
            VerifyConnectionFailure<SqlException>(() => GenerateConnectionException(badBuilder.ConnectionString), errorMessage, (ex) => VerifyException(ex, 1, 18456, 1, 14));

            // tests incorrect database name - exception thrown from adapter
            // (Forcing Pooling here, so that differing ClientConnectionId's in the exceptions won't make the test fail
            // in CheckThatExceptionsAreDistinctButHaveSameData)
            badBuilder = new SqlConnectionStringBuilder(builder.ConnectionString) { InitialCatalog = "NotADatabase", Pooling = true };
            errorMessage = string.Format(CultureInfo.InvariantCulture, "Cannot open database \"{0}\" requested by the login. The login failed.", badBuilder.InitialCatalog);
            SqlException firstAttemptException = VerifyConnectionFailure<SqlException>(() => GenerateConnectionException(badBuilder.ConnectionString), errorMessage, (ex) => VerifyException(ex, 2, 4060, 1, 11));

            // Verify that the same error results in a different instance of an exception, but with the same data
            VerifyConnectionFailure<SqlException>(() => GenerateConnectionException(badBuilder.ConnectionString), errorMessage, (ex) => CheckThatExceptionsAreDistinctButHaveSameData(firstAttemptException, ex));

            // tests incorrect user name - exception thrown from adapter
            badBuilder = new SqlConnectionStringBuilder(builder.ConnectionString) { UserID = "NotAUser", IntegratedSecurity = false };
            errorMessage = string.Format(CultureInfo.InvariantCulture, logonFailedErrorMessage, badBuilder.UserID);
            VerifyConnectionFailure<SqlException>(() => GenerateConnectionException(badBuilder.ConnectionString), errorMessage, (ex) => VerifyException(ex, 1, 18456, 1, 14));
        }

        // Synapse: 110003;Invalid user or password
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsNotAzureSynapse))]
        public static void VariousExceptionTests()
        {
            SqlConnectionStringBuilder builder = new(DataTestUtility.TCPConnectionString);
            // Strip the password in connection string if Authentication=Active Directory Managed Identity as it can not be used with a Password
            if (builder.Authentication == SqlAuthenticationMethod.ActiveDirectoryManagedIdentity)
            {
                string[] removeKeys = ["Password", "PWD"];
                string connStr = DataTestUtility.TCPConnectionString.RemoveKeysInConnStr(removeKeys);
                builder = new SqlConnectionStringBuilder(connStr);
            }

            // Test 1 - A
            SqlConnectionStringBuilder badBuilder = new(builder.ConnectionString) { DataSource = badServer, ConnectTimeout = 1 };
            using (var sqlConnection = new SqlConnection(badBuilder.ConnectionString))
            {
                using (SqlCommand command = sqlConnection.CreateCommand())
                {
                    command.CommandText = probeQuery;
                    VerifyConnectionFailure<InvalidOperationException>(() => command.ExecuteReader(), execReaderFailedMessage);
                }
            }

            // Test 1 - B
            if (DataTestUtility.IsNotAzureServer())
            {
                badBuilder = new SqlConnectionStringBuilder(builder.ConnectionString) { Password = string.Empty, IntegratedSecurity = false };
                using (var sqlConnection = new SqlConnection(badBuilder.ConnectionString))
                {
                    string errorMessage = string.Format(CultureInfo.InvariantCulture, logonFailedErrorMessage, badBuilder.UserID);
                    VerifyConnectionFailure<SqlException>(() => sqlConnection.Open(), errorMessage, (ex) => VerifyException(ex, 1, 18456, 1, 14));
                }
            }
        }

        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup))]
        public static void IndependentConnectionExceptionTest()
        {
            SqlConnectionStringBuilder builder = new SqlConnectionStringBuilder(DataTestUtility.TCPConnectionString);

            SqlConnectionStringBuilder badBuilder = new SqlConnectionStringBuilder(builder.ConnectionString) { DataSource = badServer, ConnectTimeout = 1 };
            using (var sqlConnection = new SqlConnection(badBuilder.ConnectionString))
            {
                // Test 1
                VerifyConnectionFailure<SqlException>(() => sqlConnection.Open(), sqlsvrBadConn, VerifyException);

                // Test 2
                using (SqlCommand command = new SqlCommand(probeQuery, sqlConnection))
                {
                    VerifyConnectionFailure<InvalidOperationException>(() => command.ExecuteReader(), execReaderFailedMessage);
                }
            }
        }

        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup))]
        public static void EnclavesConnectionExceptionTest()
        {
            string connectionStringWithAttestationProtocol = DataTestUtility.TCPConnectionString + ";Attestation Protocol = HGS;";
            string connectionStringWithAttestationURL = DataTestUtility.TCPConnectionString + ";Enclave Attestation URL = https://dummyURL;";
            string connectionStringWithEnclave = connectionStringWithAttestationURL + ";Attestation Protocol = HGS;";
            string connectionStringWithNoneAttestationProtocol = DataTestUtility.TCPConnectionString + ";Attestation Protocol = None;";

            InvalidOperationException e1 = Assert.Throws<InvalidOperationException>(() => new SqlConnection(connectionStringWithAttestationURL).Open());
            Assert.Contains("You have specified the enclave attestation URL in the connection string", e1.Message);

            InvalidOperationException e2 = Assert.Throws<InvalidOperationException>(() => new SqlConnection(connectionStringWithAttestationProtocol).Open());
            Assert.Contains("You have specified the attestation protocol in the connection string", e2.Message);

            InvalidOperationException e3 = Assert.Throws<InvalidOperationException>(() => new SqlConnection(connectionStringWithEnclave).Open());
            Assert.Contains("You have specified the enclave attestation URL and attestation protocol in the connection string", e3.Message);

            if (DataTestUtility.EnclaveEnabled)
            {
                // connection should work if attestation protocol is None but no attestation url is provided
                SqlConnection sqlConnection = new(connectionStringWithNoneAttestationProtocol);
                sqlConnection.Open();
                Assert.Equal(ConnectionState.Open, sqlConnection.State);
            }
        }

        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup))]
        public static async Task UnobservedTaskExceptionTest()
        {
            List<Exception> exceptionsSeen = new List<Exception>();
            Action<object, UnobservedTaskExceptionEventArgs> unobservedTaskCallback =
                (object sender, UnobservedTaskExceptionEventArgs e) =>
                {
                    Assert.False(exceptionsSeen.Contains(e.Exception.InnerException), "FAILED: This exception was already observed by awaiting: " + e.Exception.InnerException);
                };
            EventHandler<UnobservedTaskExceptionEventArgs> handler = new EventHandler<UnobservedTaskExceptionEventArgs>(unobservedTaskCallback);

            TaskScheduler.UnobservedTaskException += handler;

            using (var connection = DataTestUtility.CreateConnection())
            {
                await connection.OpenAsync();
                using (var command = new SqlCommand("select null; select * from dbo.NonexistentTable;", connection))
                {
                    try
                    {
                        using (var reader = await command.ExecuteReaderAsync())
                        {
                            do
                            {
                                while (await reader.ReadAsync())
                                {
                                }
                            } while (await reader.NextResultAsync());
                        }
                    }
                    catch (SqlException ex)
                    {
                        exceptionsSeen.Add(ex);
                    }
                }
            }
            GC.Collect();
            GC.WaitForPendingFinalizers();

            TaskScheduler.UnobservedTaskException -= handler;
        }

        private static void GenerateConnectionException(string connectionString)
        {
            using (SqlConnection sqlConnection = new SqlConnection(connectionString))
            {
                sqlConnection.Open();
                using (SqlCommand command = sqlConnection.CreateCommand())
                {
                    command.CommandText = probeQuery;
                    command.ExecuteReader();
                }
            }
        }

        private static TException VerifyConnectionFailure<TException>(Action connectAction, string expectedExceptionMessage, Func<TException, bool> exVerifier) where TException : Exception
        {
            TException ex = Assert.Throws<TException>(connectAction);
            Assert.True(ex.Message.Contains(expectedExceptionMessage), string.Format("FAILED: SqlException did not contain expected error message. Actual message: {0}", ex.Message));
            Assert.True(exVerifier(ex), "FAILED: Exception verifier failed on the exception.");

            return ex;
        }

        private static TException VerifyConnectionFailure<TException>(Action connectAction, string expectedExceptionMessage) where TException : Exception
        {
            return VerifyConnectionFailure<TException>(connectAction, expectedExceptionMessage, (ex) => true);
        }

        private static bool VerifyException(SqlException exception)
        {
            VerifyException(exception, 1);
            return true;
        }

        private static bool VerifyException(SqlException exception, int count, int? errorNumber = null, int? errorState = null, int? severity = null)
        {
            // Verify that there are the correct number of errors in the exception
            Assert.True(exception.Errors.Count == count, string.Format("FAILED: Incorrect number of errors. Expected: {0}. Actual: {1}.", count, exception.Errors.Count));

            // Ensure that all errors have an error-level severity
            for (int i = 0; i < count; i++)
            {
                Assert.True(exception.Errors[i].Class >= 10, "FAILED: verification of Exception!  Exception contains a warning!");
            }

            // Check the properties of the exception populated by the server are correct
            if (errorNumber.HasValue)
            {
                Assert.True(errorNumber.Value == exception.Number, string.Format("FAILED: Error number of exception is incorrect. Expected: {0}. Actual: {1}.", errorNumber.Value, exception.Number));
            }

            if (errorState.HasValue)
            {
                Assert.True(errorState.Value == exception.State, string.Format("FAILED: Error state of exception is incorrect. Expected: {0}. Actual: {1}.", errorState.Value, exception.State));
            }

            if (severity.HasValue)
            {
                Assert.True(severity.Value == exception.Class, string.Format("FAILED: Severity of exception is incorrect. Expected: {0}. Actual: {1}.", severity.Value, exception.Class));
            }

            if ((errorNumber.HasValue) && (errorState.HasValue) && (severity.HasValue))
            {
                string detailsText = string.Format("Error Number:{0},State:{1},Class:{2}", errorNumber.Value, errorState.Value, severity.Value);
                Assert.True(exception.ToString().Contains(detailsText), string.Format("FAILED: SqlException.ToString does not contain the error number, state and severity information"));
            }

            // verify that the this[] function on the collection works, as well as the All function
            SqlError[] errors = new SqlError[exception.Errors.Count];
            exception.Errors.CopyTo(errors, 0);
            Assert.True((errors[0].Message).Equals(exception.Errors[0].Message), string.Format("FAILED: verification of Exception! ErrorCollection indexer/CopyTo resulted in incorrect value."));

            return true;
        }
    }
}
